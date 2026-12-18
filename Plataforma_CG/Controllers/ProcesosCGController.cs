using ClosedXML.Excel;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Plataforma_CG.Data;
using Plataforma_CG.Filters;
using Plataforma_CG.Models;
using Plataforma_CG.Services;
using Plataforma_CG.ViewModels;
using Plataforma_CG.ViewModels.ComparativaCosteo;
using QRCoder;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using RVM = Plataforma_CG.ViewModels;
using System.Net;
using System.Net.Mail;
using System.Text.Encodings.Web;

namespace Plataforma_CG.Controllers
{
    [Route("ProcesosCG")]
    public class ProcesosCgController : Controller
    {
        private readonly PrintRestClient _print;
        private readonly ILogger<ProcesosCgController> _logger;

        private const string BASE_URL = "http://10.1.1.2/PrintRestService/PrintRestService.svc";

        // Evita dobles autocompletados simultáneos para la misma entrega.
        private static readonly ConcurrentDictionary<string, SemaphoreSlim>
            AutocompletarSapGates = new(StringComparer.OrdinalIgnoreCase);


        // =======================================================
        // AJUSTE DE COMPARATIVA EN SEGUNDO PLANO
        // =======================================================
        // La ejecución se desacopla de la petición HTTP para que el usuario
        // pueda cerrar el modal, cambiar de pestaña o navegar por la aplicación.
        // El estado se conserva en memoria mientras la aplicación permanezca activa.
        private const int TamanoLoteAjusteComparativaPredeterminado = 2000;
        private const int TamanoLoteAjusteComparativaMaximo = 2000;
        private const int MaximoCodigosAjusteComparativa = 250000;
        private const int PausaEntreLotesAjusteMs = 200;

        private sealed class AjusteComparativaTrabajo
        {
            public string JobId { get; set; } = "";
            public string Usuario { get; set; } = "";
            public int CodigosSolicitados { get; set; }
            public int CodigosProcesados { get; set; }
            public int TamanoLote { get; set; } = TamanoLoteAjusteComparativaPredeterminado;
            public int LoteActual { get; set; }
            public int TotalLotes { get; set; }
            public string Estado { get; set; } = "PENDIENTE";
            public string Mensaje { get; set; } = "Trabajo pendiente de iniciar.";
            public string Detalle { get; set; } = "";
            public DateTime FechaCreacion { get; set; } = DateTime.Now;
            public DateTime? FechaInicio { get; set; }
            public DateTime? FechaFin { get; set; }
            public long? DuracionMs { get; set; }
            public object SyncRoot { get; } = new();
        }

        private static readonly ConcurrentDictionary<string, AjusteComparativaTrabajo>
            AjustesComparativaTrabajos = new(StringComparer.OrdinalIgnoreCase);

        private static readonly object AjustesComparativaTrabajosLock = new();

        private readonly IEntregasSapService _data;
        private readonly ISapServiceLayerClient _sap;
        private readonly IConfiguration _configuration;
        private readonly AppDbContext _db;
        private readonly IAutoSapSettingsStore _autoStore;

        public ProcesosCgController(
            PrintRestClient print,
            IEntregasSapService data,
            ISapServiceLayerClient sap,
            IConfiguration configuration,
            AppDbContext db,
            IAutoSapSettingsStore autoStore,
            ILogger<ProcesosCgController> logger)
        {
            _print = print;
            _data = data;
            _sap = sap;
            _configuration = configuration;
            _db = db;
            _logger = logger;
            _autoStore = autoStore;
        }

        // =======================================================
        // SAP SERVICE LAYER SQLQUERIES
        // Reemplazo de consultas directas ODBC/HANA.
        // Estas consultas deben existir en SAP Business One Service Layer.
        // Endpoint de ejecución: SQLQueries('<SqlCode>')/List
        // =======================================================
        private const string SAP_SQL_INV_LOTE_DISPONIBLE = "CG_INV_LOTE_DISPONIBLE";
        private const string SAP_SQL_DEV_APLICADAS_PEDIDO = "CG_DEV_APLICADAS_PEDIDO";
        private const string SAP_SQL_CONCILIACION_INVENTARIO = "CG_CONCILIACION_INVENTARIO";
        private const string SAP_SQL_CONCILIACION_INVENTARIO_P1 = "CG_CONCILIACION_INVENTARIO_P1";
        private const string SAP_SQL_CONCILIACION_INVENTARIO_TIF = "CG_CONCILIACION_INVENTARIO_TIF";

        private sealed class SapSqlQueryDefinitionVM
        {
            public string SqlCode { get; set; } = "";
            public string SqlName { get; set; } = "";
            public string ParamList { get; set; } = "";
            public string SqlText { get; set; } = "";
        }

        [HttpGet("SapSqlQueriesRequeridas")]
        [RevisarPermiso("ENTREGAS_SAP", "LEER")]
        public IActionResult SapSqlQueriesRequeridas()
        {
            return Ok(new
            {
                ok = true,
                msg = "Crea estas SQLQueries en SAP Business One Service Layer para reemplazar la conexión ODBC/HANA.",
                queries = GetSapSqlQueriesRequeridas()
            });
        }

        private static List<SapSqlQueryDefinitionVM> GetSapSqlQueriesRequeridas()
        {
            return new List<SapSqlQueryDefinitionVM>
            {
                new SapSqlQueryDefinitionVM
                {
                    SqlCode = SAP_SQL_INV_LOTE_DISPONIBLE,
                    SqlName = "CG - Inventario lote disponible",
                    ParamList = "itemCode,whsCode,lote",
                    SqlText = @"SELECT
    T0.""ItemCode"" AS ""Articulo"",
    T0.""WhsCode"" AS ""Almacen"",
    T1.""DistNumber"" AS ""Lote"",
    SUM(T0.""Quantity"") AS ""CantidadSap"",
    SUM(T0.""CommitQty"") AS ""ComprometidoSap""
FROM ""OBTQ"" T0
INNER JOIN ""OBTN"" T1
    ON T0.""ItemCode"" = T1.""ItemCode""
   AND T0.""SysNumber"" = T1.""SysNumber""
WHERE
    T0.""ItemCode"" = :itemCode
    AND T0.""WhsCode"" = :whsCode
    AND T1.""DistNumber"" = :lote
GROUP BY
    T0.""ItemCode"",
    T0.""WhsCode"",
    T1.""DistNumber"""
                },
                new SapSqlQueryDefinitionVM
                {
                    SqlCode = SAP_SQL_DEV_APLICADAS_PEDIDO,
                    SqlName = "CG - Devoluciones aplicadas por pedido",
                    ParamList = "pedidoSap",
                    SqlText = @"WITH P AS (
    SELECT :pedidoSap AS ""PedidoSap"" FROM DUMMY
),
Entrega AS (
    SELECT
        T0.""DocEntry"",
        T0.""DocNum"",
        T0.""DocDate"",
        T0.""CardCode"",
        T0.""CardName"",
        T0.""NumAtCard""
    FROM ODLN T0, P
    WHERE
        T0.""NumAtCard"" = P.""PedidoSap""
        OR T0.""Comments"" LIKE '%' || P.""PedidoSap"" || '%'
),
Factura AS (
    SELECT
        T0.""DocEntry"",
        T0.""DocNum"",
        T0.""DocDate"",
        T0.""CardCode"",
        T0.""CardName"",
        T0.""NumAtCard""
    FROM OINV T0, P
    WHERE
        T0.""NumAtCard"" = P.""PedidoSap""
        OR T0.""Comments"" LIKE '%' || P.""PedidoSap"" || '%'
),
DetalleSap AS (
    SELECT
        'ORDN/RDN1' AS ""TipoAplicacion"",
        E.""NumAtCard"" AS ""PedidoSap"",
        E.""DocNum"" AS ""DocNumOriginal"",
        E.""DocEntry"" AS ""DocEntryOriginal"",
        D0.""DocEntry"" AS ""DocEntryDevolucion"",
        D0.""DocNum"" AS ""DocNumDevolucion"",
        D0.""DocDate"" AS ""FechaDevolucion"",
        D1.""ItemCode"",
        BTN.""DistNumber"" AS ""Lote"",
        ABS(IFNULL(TLD.""Quantity"", D1.""Quantity"")) AS ""CantidadDevuelta""
    FROM Entrega E
    INNER JOIN RDN1 D1
        ON D1.""BaseType"" = 15
        AND D1.""BaseEntry"" = E.""DocEntry""
    INNER JOIN ORDN D0
        ON D0.""DocEntry"" = D1.""DocEntry""
    LEFT JOIN OITL TL
        ON TL.""DocType"" = 16
        AND TL.""DocEntry"" = D0.""DocEntry""
        AND TL.""DocLine"" = D1.""LineNum""
        AND TL.""ItemCode"" = D1.""ItemCode""
    LEFT JOIN ITL1 TLD
        ON TLD.""LogEntry"" = TL.""LogEntry""
    LEFT JOIN OBTN BTN
        ON BTN.""AbsEntry"" = TLD.""MdAbsEntry""
    WHERE
        D0.""CANCELED"" = 'N'

    UNION ALL

    SELECT
        'ORIN/RIN1' AS ""TipoAplicacion"",
        F.""NumAtCard"" AS ""PedidoSap"",
        F.""DocNum"" AS ""DocNumOriginal"",
        F.""DocEntry"" AS ""DocEntryOriginal"",
        NC0.""DocEntry"" AS ""DocEntryDevolucion"",
        NC0.""DocNum"" AS ""DocNumDevolucion"",
        NC0.""DocDate"" AS ""FechaDevolucion"",
        NC1.""ItemCode"",
        BTN.""DistNumber"" AS ""Lote"",
        ABS(IFNULL(TLD.""Quantity"", NC1.""Quantity"")) AS ""CantidadDevuelta""
    FROM Factura F
    INNER JOIN RIN1 NC1
        ON NC1.""BaseType"" = 13
        AND NC1.""BaseEntry"" = F.""DocEntry""
    INNER JOIN ORIN NC0
        ON NC0.""DocEntry"" = NC1.""DocEntry""
    LEFT JOIN OITL TL
        ON TL.""DocType"" = 14
        AND TL.""DocEntry"" = NC0.""DocEntry""
        AND TL.""DocLine"" = NC1.""LineNum""
        AND TL.""ItemCode"" = NC1.""ItemCode""
    LEFT JOIN ITL1 TLD
        ON TLD.""LogEntry"" = TL.""LogEntry""
    LEFT JOIN OBTN BTN
        ON BTN.""AbsEntry"" = TLD.""MdAbsEntry""
    WHERE
        NC0.""CANCELED"" = 'N'
)
SELECT
    UPPER(TRIM(""PedidoSap"")) AS ""PedidoSap"",
    UPPER(TRIM(""ItemCode"")) AS ""Articulo"",
    UPPER(TRIM(IFNULL(""Lote"", 'SIN_LOTE'))) AS ""Lote"",
    SUM(""CantidadDevuelta"") AS ""KgDevueltosSap"",
    MAX(""DocNumDevolucion"") AS ""DocNumDevolucion"",
    MAX(""DocEntryDevolucion"") AS ""DocEntryDevolucion"",
    MAX(""FechaDevolucion"") AS ""FechaDevolucionSap"",
    STRING_AGG(""TipoAplicacion"", ', ') AS ""TipoAplicacion""
FROM DetalleSap
GROUP BY
    UPPER(TRIM(""PedidoSap"")),
    UPPER(TRIM(""ItemCode"")),
    UPPER(TRIM(IFNULL(""Lote"", 'SIN_LOTE')))
ORDER BY
    ""Articulo"",
    ""Lote"""
                },
                new SapSqlQueryDefinitionVM
                {
                    SqlCode = SAP_SQL_CONCILIACION_INVENTARIO_P1,
                    SqlName = "CG - Conciliacion inventario SAP P1",
                    ParamList = "",
                    SqlText = @"SELECT
    T0.ItemCode AS ProductoCodigo,
    T0.WhsCode AS Sucursal,
    T0.Quantity AS CantidadSap,
    T0.CommitQty AS ComprometidoSap,
    T1.ItemName AS DescripcionSap,
    T2.DistNumber AS Lote
FROM OBTQ T0
INNER JOIN OITM T1
    ON T1.ItemCode = T0.ItemCode
INNER JOIN OBTN T2
    ON T2.ItemCode = T0.ItemCode
   AND T2.SysNumber = T0.SysNumber
WHERE
    T0.Quantity > 0
    AND T0.WhsCode = 'PLAP1GEN'
ORDER BY
    T0.WhsCode,
    T0.ItemCode,
    T2.DistNumber"
                },
                new SapSqlQueryDefinitionVM
                {
                    SqlCode = SAP_SQL_CONCILIACION_INVENTARIO_TIF,
                    SqlName = "CG - Conciliacion inventario SAP TIF",
                    ParamList = "",
                    SqlText = @"SELECT
    T0.ItemCode AS ProductoCodigo,
    T0.WhsCode AS Sucursal,
    T0.Quantity AS CantidadSap,
    T0.CommitQty AS ComprometidoSap,
    T1.ItemName AS DescripcionSap,
    T2.DistNumber AS Lote
FROM OBTQ T0
INNER JOIN OITM T1
    ON T1.ItemCode = T0.ItemCode
INNER JOIN OBTN T2
    ON T2.ItemCode = T0.ItemCode
   AND T2.SysNumber = T0.SysNumber
WHERE
    T0.Quantity > 0
    AND T0.WhsCode = 'PLATIFGE'
ORDER BY
    T0.WhsCode,
    T0.ItemCode,
    T2.DistNumber"
                }            };
        }
        [HttpGet]
        public async Task<IActionResult> ObtenerPermisosVistaEntregas()
        {
            var login = (User?.Identity?.Name ?? "").Trim();

            // Delegado en el resolver unico: el permiso del usuario sobrescribe al perfil.
            var (puedeLeer, puedeEscribir, puedeEliminar) =
                await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, login, "ENTREGAS_SAP");

            return Json(new
            {
                puedeLeer = puedeLeer,
                puedeEscribir = puedeEscribir,
                puedeEliminar = puedeEliminar
            });
        }
        // ========================= ENTREGAS SAP =========================

        [HttpGet("EntregasSap")]
        [RevisarPermiso("ENTREGAS_SAP", "LEER")]
        public async Task<IActionResult> EntregasSap(DateTime? desde, DateTime? hasta, string source = "P1", string cliente = "")
        {
            var d1 = (desde ?? DateTime.Today).Date;
            var d2 = (hasta ?? DateTime.Today).Date.AddDays(1);

            var rows = await _data.ListarAsync(d1, d2, source);

            if (!string.IsNullOrWhiteSpace(cliente))
            {
                rows = rows
                    .Where(x => !string.IsNullOrWhiteSpace(x.Cliente) &&
                                x.Cliente.Contains(cliente, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            ViewBag.Source = source;
            ViewBag.Desde = d1;
            ViewBag.Hasta = d2.AddDays(-1);
            ViewBag.Cliente = cliente ?? "";

            return View(rows);
        }

        [HttpGet("EntregaJson")]
        [RevisarPermiso("ENTREGAS_SAP", "ESCRIBIR")]
        public async Task<IActionResult> EntregaJson(string referencia, string source = "P1")
        {
            var json = await _data.BuildJsonAsync(referencia, source);
            json = NormalizarCantidadesEntregaDosDecimales(json);
            return Content(json, "application/json");
        }



        // =======================================================
        // ENTREGA SAP: NORMALIZAR SOLO EL JSON A 2 DECIMALES
        // No actualiza registros SQL ni altera los demás procesos.
        // La cantidad de la línea se recalcula como suma de lotes
        // redondeados, para evitar diferencias de 0.01 en SAP.
        // =======================================================
        private static string NormalizarCantidadesEntregaDosDecimales(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidOperationException("SAP: JSON de entrega vacío.");

            var root = JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidOperationException("SAP: JSON de entrega inválido.");
            var lines = root["DocumentLines"] as JsonArray
                ?? throw new InvalidOperationException("SAP: JSON sin DocumentLines.");

            foreach (var lineNode in lines)
            {
                if (lineNode is not JsonObject line)
                    throw new InvalidOperationException("SAP: línea inválida.");

                var item = line["ItemCode"]?.GetValue<string>() ?? "SIN SKU";
                var cantidadOriginal = line["Quantity"]?.GetValue<decimal>()
                    ?? throw new InvalidOperationException($"SAP: falta Quantity en {item}.");

                if (cantidadOriginal <= 0m)
                    throw new InvalidOperationException($"SAP: Quantity no positiva en {item}.");

                if (line["BatchNumbers"] is JsonArray lotes)
                {
                    if (lotes.Count == 0)
                        throw new InvalidOperationException($"SAP: {item} tiene BatchNumbers vacío.");

                    decimal sumaOriginal = 0m;
                    decimal sumaRedondeada = 0m;
                    foreach (var loteNode in lotes)
                    {
                        if (loteNode is not JsonObject lote)
                            throw new InvalidOperationException($"SAP: lote inválido en {item}.");

                        var kg = lote["Quantity"]?.GetValue<decimal>()
                            ?? throw new InvalidOperationException($"SAP: lote sin Quantity en {item}.");
                        if (kg <= 0m)
                            throw new InvalidOperationException($"SAP: lote con cantidad no positiva en {item}.");

                        var kgDosDecimales = decimal.Round(kg, 2, MidpointRounding.AwayFromZero);
                        if (kgDosDecimales <= 0m)
                            throw new InvalidOperationException($"SAP: lote de {item} queda en cero al redondear.");

                        sumaOriginal += kg;
                        sumaRedondeada += kgDosDecimales;
                        lote["Quantity"] = kgDosDecimales;
                    }

                    // Un desajuste preexistente NO debe ocultarse mediante redondeos.
                    if (cantidadOriginal != sumaOriginal)
                        throw new InvalidOperationException(
                            $"SAP: {item} no concilia antes del redondeo. " +
                            $"Línea={cantidadOriginal}, lotes={sumaOriginal}.");

                    line["Quantity"] = sumaRedondeada;
                }
                else
                {
                    line["Quantity"] = decimal.Round(
                        cantidadOriginal, 2, MidpointRounding.AwayFromZero);
                }
            }

            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }

        [HttpPost("EnviarEntrega")]
        [RevisarPermiso("ENTREGAS_SAP", "ESCRIBIR")]
        public async Task<IActionResult> EnviarEntrega([FromForm] string referencia, [FromForm] string source = "P1")
        {
            var sapEndpoint = "DeliveryNotes";

            try
            {
                var json = await _data.BuildJsonAsync(referencia, source);
                json = NormalizarCantidadesEntregaDosDecimales(json);

                string? uDocMeat = null;
                string? numAtCard = null;

                try
                {
                    using var jd = JsonDocument.Parse(json);
                    var root = jd.RootElement;

                    if (root.TryGetProperty("U_DocMeat", out var p1) && p1.ValueKind == JsonValueKind.String)
                        uDocMeat = p1.GetString();

                    if (root.TryGetProperty("NumAtCard", out var p2) && p2.ValueKind == JsonValueKind.String)
                        numAtCard = p2.GetString();
                }
                catch { }

                var (found, docEntryExist, docNumExist) = await BuscarEntregaEnSapAsync(uDocMeat ?? "", numAtCard ?? "");

                if (found)
                {
                    await UpsertEntregaSapLogAsync(referencia, source, true, "Ya está en SAP.", docEntryExist, docNumExist);

                    return Ok(new
                    {
                        ok = true,
                        yaExiste = true,
                        msg = "Ya está en SAP.",
                        referencia,
                        docEntry = docEntryExist,
                        docNum = docNumExist
                    });
                }

                // Validación previa: no cambiar automáticamente cantidades comerciales.
                ValidarCantidadesEntregaSap(json);
                var r = await _sap.PostJsonAsync(sapEndpoint, json);

                if (!r.ok)
                {
                    await UpsertEntregaSapLogAsync(referencia, source, false, r.error ?? "No se pudo enviar a SAP.");

                    return BadRequest(new
                    {
                        ok = false,
                        msg = "No se pudo enviar a SAP.",
                        referencia,
                        error = r.error,
                        detalle = r.response
                    });
                }

                int? docEntry = null;
                int? docNum = null;

                try
                {
                    using var doc = JsonDocument.Parse(r.response);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("DocEntry", out var a) && a.ValueKind == JsonValueKind.Number)
                        docEntry = a.GetInt32();

                    if (root.TryGetProperty("DocNum", out var b) && b.ValueKind == JsonValueKind.Number)
                        docNum = b.GetInt32();
                }
                catch { }

                await UpsertEntregaSapLogAsync(referencia, source, true, "Enviado con éxito.", docEntry, docNum);

                return Ok(new
                {
                    ok = true,
                    yaExiste = false,
                    msg = "Entrega enviada con éxito a SAP.",
                    referencia,
                    docEntry,
                    docNum
                });
            }
            catch (Exception ex)
            {
                await UpsertEntregaSapLogAsync(referencia, source, false, ex.Message);

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error interno al enviar.",
                    referencia,
                    error = ex.Message
                });
            }
        }

        [HttpPost("EnviarEntregas")]
        [RevisarPermiso("ENTREGAS_SAP", "ESCRIBIR")]
        public async Task<IActionResult> EnviarEntregas([FromBody] string[] referencias, [FromQuery] string source = "P1")
        {
            var sapEndpoint = "DeliveryNotes";
            var results = new List<object>();

            foreach (var refx in referencias ?? Array.Empty<string>())
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(refx))
                    {
                        results.Add(new
                        {
                            referencia = refx,
                            ok = false,
                            msg = "Referencia vacía."
                        });

                        continue;
                    }

                    var json = await _data.BuildJsonAsync(refx, source);

                    if (string.IsNullOrWhiteSpace(json))
                    {
                        await UpsertEntregaSapLogAsync(refx, source, false, "No se pudo construir el JSON.");

                        results.Add(new
                        {
                            referencia = refx,
                            ok = false,
                            msg = "No se pudo construir el JSON."
                        });

                        continue;
                    }

                    // Cantidades SAP a dos decimales, conciliadas por lote.
                    json = NormalizarCantidadesEntregaDosDecimales(json);
                    ValidarCantidadesEntregaSap(json);
                    var r = await _sap.PostJsonAsync(sapEndpoint, json);

                    if (!r.ok)
                    {
                        await UpsertEntregaSapLogAsync(refx, source, false, r.error ?? "No se pudo enviar a SAP.");

                        results.Add(new
                        {
                            referencia = refx,
                            ok = false,
                            msg = "No se pudo enviar.",
                            error = r.error,
                            detalle = r.response
                        });

                        continue;
                    }

                    int? docEntry = null;
                    int? docNum = null;

                    try
                    {
                        using var doc = JsonDocument.Parse(r.response);
                        var root = doc.RootElement;

                        if (root.TryGetProperty("DocEntry", out var p1) && p1.ValueKind == JsonValueKind.Number)
                            docEntry = p1.GetInt32();

                        if (root.TryGetProperty("DocNum", out var p2) && p2.ValueKind == JsonValueKind.Number)
                            docNum = p2.GetInt32();
                    }
                    catch { }

                    await UpsertEntregaSapLogAsync(refx, source, true, "Enviado con éxito.", docEntry, docNum);

                    results.Add(new
                    {
                        referencia = refx,
                        ok = true,
                        msg = "Enviado con éxito.",
                        docEntry,
                        docNum
                    });
                }
                catch (Exception ex)
                {
                    await UpsertEntregaSapLogAsync(refx, source, false, ex.Message);

                    results.Add(new
                    {
                        referencia = refx,
                        ok = false,
                        msg = "Error interno.",
                        error = ex.Message
                    });
                }
            }

            var okCount = results.Count(x =>
            {
                var prop = x.GetType().GetProperty("ok");
                return prop != null && prop.GetValue(x) is bool ok && ok;
            });

            var failCount = results.Count - okCount;

            return Ok(new
            {
                ok = true,
                total = results.Count,
                enviados = okCount,
                fallidos = failCount,
                results
            });
        }

        [HttpGet("ValidarTrazabilidadEntrega")]
        [RevisarPermiso("ENTREGAS_SAP", "LEER")]
        public async Task<IActionResult> ValidarTrazabilidadEntrega([FromQuery] string referencia, [FromQuery] string source = "P1")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(referencia))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "Referencia vacía.",
                        detalle = new List<object>(),
                        devoluciones = new List<object>(),
                        devolucionError = ""
                    });
                }

                var json = await _data.BuildJsonAsync(referencia, source);

                source = NormalizeSource(source);

                var resultado = await ValidarTrazabilidadDesdeJsonAsync(json, source)
                                ?? new List<TrazabilidadSapVM>();

                var hayErrorTrazabilidad = resultado.Any(x =>
                    x.Estatus == "NO EXISTE LOTE EN SAP" ||
                    x.Estatus == "SIN DISPONIBLE" ||
                    x.Estatus == "FALTAN KG" ||
                    x.Estatus == "JSON SIN LOTES" ||
                    x.Estatus == "JSON VACÍO" ||
                    x.Estatus == "SIN DETALLE DE TRAZABILIDAD");

                var devoluciones = new List<DevolucionComparativoVM>();
                string devolucionError = "";

                try
                {
                    devoluciones = await ValidarDevolucionesAplicadasDesdeJsonAsync(json, source, referencia)
                                   ?? new List<DevolucionComparativoVM>();
                }
                catch (Exception exDev)
                {
                    devolucionError = exDev.Message;

                    _logger.LogWarning(exDev,
                        "Error al validar devoluciones Meat vs SAP. Ref={Referencia} Source={Source}",
                        referencia,
                        source);
                }

                var hayErrorDevolucion = devoluciones.Any(x =>
                    x.Estatus == "PENDIENTE SAP" ||
                    x.Estatus == "DIFERENCIA KG" ||
                    x.Estatus == "FALTA LOTE SAP");

                string msg;

                if (hayErrorTrazabilidad && hayErrorDevolucion)
                {
                    msg = "La entrega tiene diferencias de trazabilidad y devoluciones pendientes en SAP.";
                }
                else if (hayErrorTrazabilidad)
                {
                    msg = "La entrega tiene diferencias de trazabilidad. Revisa lotes y kg.";
                }
                else if (hayErrorDevolucion)
                {
                    msg = "La entrega tiene devoluciones pendientes o diferencias contra SAP.";
                }
                else if (!string.IsNullOrWhiteSpace(devolucionError))
                {
                    msg = "Trazabilidad correcta. No se pudo consultar devoluciones Meat vs SAP.";
                }
                else
                {
                    msg = "Trazabilidad correcta. Todos los lotes tienen kg disponibles.";
                }

                return Ok(new
                {
                    ok = !hayErrorTrazabilidad && !hayErrorDevolucion,
                    msg,
                    detalle = resultado,
                    devoluciones,
                    devolucionError
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al validar trazabilidad.",
                    error = ex.Message,
                    detalle = new List<object>(),
                    devoluciones = new List<object>(),
                    devolucionError = ""
                });
            }
        }

        // =======================================================
        // TRAZABILIDAD PROGRESIVA
        // =======================================================
        // Este endpoint entrega primero únicamente la validación de lotes.
        // Las devoluciones se consultan por separado para que el modal abra
        // inmediatamente y la pantalla se complete de forma progresiva.
        [HttpGet("ValidarTrazabilidadRapida")]
        [RevisarPermiso("ENTREGAS_SAP", "LEER")]
        public async Task<IActionResult> ValidarTrazabilidadRapida(
            [FromQuery] string referencia,
            [FromQuery] string source = "P1")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(referencia))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "Referencia vacía.",
                        detalle = new List<object>()
                    });
                }

                source = NormalizeSource(source);

                var json = await _data.BuildJsonAsync(referencia, source);
                var detalle = await ValidarTrazabilidadDesdeJsonAsync(json, source)
                              ?? new List<TrazabilidadSapVM>();

                var hayError = TieneErrorTrazabilidad(detalle);

                return Ok(new
                {
                    ok = !hayError,
                    msg = hayError
                        ? "La entrega tiene diferencias de trazabilidad. Revisa lotes y kg."
                        : "Trazabilidad correcta. Todos los lotes tienen kg disponibles.",
                    detalle
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error en trazabilidad rápida. Ref={Referencia} Source={Source}",
                    referencia,
                    source);

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al validar trazabilidad.",
                    error = ex.Message,
                    detalle = new List<object>()
                });
            }
        }

        // Este endpoint consulta solamente devoluciones Meat vs SAP.
        // Lo usan el modal progresivo y la validación automática de devoluciones,
        // evitando ejecutar nuevamente toda la trazabilidad de inventario.
        [HttpGet("ValidarDevolucionesEntrega")]
        [RevisarPermiso("ENTREGAS_SAP", "LEER")]
        public async Task<IActionResult> ValidarDevolucionesEntrega(
            [FromQuery] string referencia,
            [FromQuery] string source = "P1")
        {
            if (string.IsNullOrWhiteSpace(referencia))
            {
                return BadRequest(new
                {
                    ok = false,
                    msg = "Referencia vacía.",
                    devoluciones = new List<object>(),
                    devolucionError = "Referencia vacía."
                });
            }

            source = NormalizeSource(source);

            try
            {
                var json = await _data.BuildJsonAsync(referencia, source);

                var devoluciones =
                    await ValidarDevolucionesAplicadasDesdeJsonAsync(
                        json,
                        source,
                        referencia)
                    ?? new List<DevolucionComparativoVM>();

                var hayError = TieneErrorDevolucion(devoluciones);

                return Ok(new
                {
                    ok = !hayError,
                    msg = hayError
                        ? "La entrega tiene devoluciones pendientes o diferencias contra SAP."
                        : "Devoluciones correctas.",
                    devoluciones,
                    devolucionError = ""
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Error al validar devoluciones Meat vs SAP. Ref={Referencia} Source={Source}",
                    referencia,
                    source);

                // Se devuelve HTTP 200 para que el modal pueda conservar y mostrar
                // la trazabilidad ya cargada, aun cuando falle esta segunda fase.
                return Ok(new
                {
                    ok = false,
                    msg = "No se pudo consultar devoluciones Meat vs SAP.",
                    devoluciones = new List<object>(),
                    devolucionError = ex.Message
                });
            }
        }

        private static bool TieneErrorTrazabilidad(
            IEnumerable<TrazabilidadSapVM>? detalle)
        {
            return (detalle ?? Enumerable.Empty<TrazabilidadSapVM>())
                .Any(x =>
                    x.Estatus == "NO EXISTE LOTE EN SAP" ||
                    x.Estatus == "SIN DISPONIBLE" ||
                    x.Estatus == "FALTAN KG" ||
                    x.Estatus == "JSON SIN LOTES" ||
                    x.Estatus == "JSON VACÍO" ||
                    x.Estatus == "SIN DETALLE DE TRAZABILIDAD");
        }

        private static bool TieneErrorDevolucion(
            IEnumerable<DevolucionComparativoVM>? devoluciones)
        {
            return (devoluciones ?? Enumerable.Empty<DevolucionComparativoVM>())
                .Any(x =>
                    x.Estatus == "PENDIENTE SAP" ||
                    x.Estatus == "DIFERENCIA KG" ||
                    x.Estatus == "FALTA LOTE SAP" ||
                    x.Estatus == "SOBRANTE SAP");
        }

        private sealed class DevolucionMeatSapRow
        {
            public string PedidoSap { get; set; } = "";
            public string RemisionMeat { get; set; } = "";
            public string CodigoSap { get; set; } = "";
            public string Cliente { get; set; } = "";
            public string Articulo { get; set; } = "";
            public string Lote { get; set; } = "";
            public int CajasDevueltas { get; set; }
            public decimal KgDevueltosMeat { get; set; }
            public DateTime? PrimeraFechaDevolucion { get; set; }
            public DateTime? UltimaFechaDevolucion { get; set; }
        }

        private sealed class DevolucionSapAplicadaRow
        {
            public string PedidoSap { get; set; } = "";
            public string Articulo { get; set; } = "";
            public string Lote { get; set; } = "";
            public decimal KgDevueltosSap { get; set; }
            public int? DocNumDevolucion { get; set; }
            public int? DocEntryDevolucion { get; set; }
            public DateTime? FechaDevolucionSap { get; set; }
            public string TipoAplicacion { get; set; } = "";
        }

        private sealed class DevolucionComparativoVM
        {
            public string PedidoSap { get; set; } = "";
            public string RemisionMeat { get; set; } = "";
            public string CodigoSap { get; set; } = "";
            public string Cliente { get; set; } = "";
            public string Articulo { get; set; } = "";
            public string Lote { get; set; } = "";
            public int CajasDevueltas { get; set; }
            public decimal KgDevueltosMeat { get; set; }
            public decimal KgDevueltosSap { get; set; }
            public decimal DiferenciaKg { get; set; }
            public int? DocNumDevolucion { get; set; }
            public int? DocEntryDevolucion { get; set; }
            public DateTime? FechaDevolucionSap { get; set; }
            public string TipoAplicacion { get; set; } = "";
            public string Estatus { get; set; } = "";
        }

        private async Task<List<DevolucionComparativoVM>> ValidarDevolucionesAplicadasDesdeJsonAsync(string json, string source, string referencia)
        {
            var pedidoSapJson = ExtraerNumAtCardDesdeJson(json);

            /*
              Primero obtenemos Meat/SIGO. Si esto trae registros, los vamos a mostrar
              aunque falle la consulta SAP. Así el modal ya no se queda vacío cuando
              SAP/HANA marca error.
            */
            var meat = await ObtenerDevolucionesMeatAsync(pedidoSapJson, referencia, source);

            var sap = new List<DevolucionSapAplicadaRow>();

            var pedidosSap = meat
                .Select(x => x.PedidoSap)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!pedidosSap.Any() && !string.IsNullOrWhiteSpace(pedidoSapJson))
                pedidosSap.Add(pedidoSapJson);

            foreach (var pedido in pedidosSap)
            {
                try
                {
                    var sapPedido = await ObtenerDevolucionesAplicadasSapAsync(pedido);
                    sap.AddRange(sapPedido);
                }
                catch (Exception exSap)
                {
                    _logger.LogWarning(exSap,
                        "No se pudo consultar devolución aplicada en SAP. PedidoSap={PedidoSap} Referencia={Referencia} Source={Source}",
                        pedido,
                        referencia,
                        source);
                }
            }

            const decimal toleranciaKg = 0.10m;

            var meatDict = meat.ToDictionary(
                x => KeyDevolucion(x.PedidoSap, x.Articulo, x.Lote),
                x => x
            );

            var sapDict = sap.ToDictionary(
                x => KeyDevolucion(x.PedidoSap, x.Articulo, x.Lote),
                x => x
            );

            var keys = meatDict.Keys
                .Union(sapDict.Keys)
                .Distinct()
                .OrderBy(x => x)
                .ToList();

            var resultado = new List<DevolucionComparativoVM>();

            foreach (var key in keys)
            {
                meatDict.TryGetValue(key, out var m);
                sapDict.TryGetValue(key, out var s);

                var kgMeat = m?.KgDevueltosMeat ?? 0m;
                var kgSap = s?.KgDevueltosSap ?? 0m;
                var diferencia = kgMeat - kgSap;

                string estatus;

                if (kgMeat > 0 && kgSap <= 0)
                    estatus = "PENDIENTE SAP";
                else if (kgMeat <= 0 && kgSap > 0)
                    estatus = "SOBRANTE SAP";
                else if (string.IsNullOrWhiteSpace(s?.Lote) || (s?.Lote ?? "") == "SIN_LOTE")
                    estatus = "FALTA LOTE SAP";
                else if (Math.Abs(diferencia) <= toleranciaKg)
                    estatus = "APLICADA SAP";
                else
                    estatus = "DIFERENCIA KG";

                resultado.Add(new DevolucionComparativoVM
                {
                    PedidoSap = m?.PedidoSap ?? s?.PedidoSap ?? "",
                    RemisionMeat = m?.RemisionMeat ?? "",
                    CodigoSap = m?.CodigoSap ?? "",
                    Cliente = m?.Cliente ?? "",
                    Articulo = m?.Articulo ?? s?.Articulo ?? "",
                    Lote = m?.Lote ?? s?.Lote ?? "",
                    CajasDevueltas = m?.CajasDevueltas ?? 0,
                    KgDevueltosMeat = kgMeat,
                    KgDevueltosSap = kgSap,
                    DiferenciaKg = diferencia,
                    DocNumDevolucion = s?.DocNumDevolucion,
                    DocEntryDevolucion = s?.DocEntryDevolucion,
                    FechaDevolucionSap = s?.FechaDevolucionSap,
                    TipoAplicacion = s?.TipoAplicacion ?? "",
                    Estatus = estatus
                });
            }

            return resultado;
        }

        private async Task<List<DevolucionMeatSapRow>> ObtenerDevolucionesMeatAsync(string pedidoSap, string referencia, string source)
        {
            /*
              DevolucionMeat y SurtidoEncabezado están en la base SIGO.
              En appsettings esta conexión es DefaultConnection.
              No usar CadenaMeatP1 ni CadenaMeatTIF para esta consulta.
            */
            var cs = _configuration.GetConnectionString("DefaultConnection");

            if (string.IsNullOrWhiteSpace(cs))
                throw new Exception("No existe la cadena de conexión 'DefaultConnection' para consultar SIGO.");

            const string sql = @"
SELECT
    UPPER(LTRIM(RTRIM(a.Pedido))) AS PedidoSap,
    MAX(b.Remision) AS RemisionMeat,
    RIGHT(a.Pedido, 8) AS FolioPedidoSap,
    UPPER(LTRIM(RTRIM(b.CodigoSap))) AS CodigoSap,
    MAX(b.Cliente) AS Cliente,
    UPPER(LTRIM(RTRIM(b.Articulo))) AS Articulo,
    UPPER(LTRIM(RTRIM(b.Lote))) AS Lote,
    COUNT(DISTINCT b.CodigoEtiqueta) AS CajasDevueltas,
    CAST(SUM(ISNULL(b.Peso, 0)) AS DECIMAL(18,3)) AS KgDevueltosMeat,
    MIN(b.FechaDevolucion) AS PrimeraFechaDevolucion,
    MAX(b.FechaDevolucion) AS UltimaFechaDevolucion
FROM dbo.SurtidoEncabezado a
INNER JOIN dbo.DevolucionMeat b
    ON UPPER(LTRIM(RTRIM(a.Remision))) = UPPER(LTRIM(RTRIM(b.Remision)))
WHERE
    UPPER(LTRIM(RTRIM(a.Pedido))) = UPPER(LTRIM(RTRIM(@PedidoSap)))
    OR UPPER(LTRIM(RTRIM(a.Remision))) = UPPER(LTRIM(RTRIM(@Referencia)))
    OR UPPER(LTRIM(RTRIM(b.Remision))) = UPPER(LTRIM(RTRIM(@Referencia)))
GROUP BY
    UPPER(LTRIM(RTRIM(a.Pedido))),
    RIGHT(a.Pedido, 8),
    UPPER(LTRIM(RTRIM(b.CodigoSap))),
    UPPER(LTRIM(RTRIM(b.Articulo))),
    UPPER(LTRIM(RTRIM(b.Lote)))
ORDER BY
    Articulo,
    Lote;";

            using var cn = new SqlConnection(cs);
            var rows = await cn.QueryAsync<DevolucionMeatSapRow>(sql, new
            {
                PedidoSap = pedidoSap,
                Referencia = referencia
            });

            return rows.ToList();
        }

        private async Task<List<DevolucionSapAplicadaRow>> ObtenerDevolucionesAplicadasSapAsync(string pedidoSap)
        {
            pedidoSap = (pedidoSap ?? "").Trim();

            if (string.IsNullOrWhiteSpace(pedidoSap))
                return new List<DevolucionSapAplicadaRow>();

            var rows = await EjecutarSapSqlQueryListAsync(
                SAP_SQL_DEV_APLICADAS_PEDIDO,
                new Dictionary<string, string>
                {
                    ["pedidoSap"] = pedidoSap
                }
            );

            return rows.Select(x => new DevolucionSapAplicadaRow
            {
                PedidoSap = JsonStr(x, "PedidoSap"),
                Articulo = JsonStr(x, "Articulo"),
                Lote = JsonStr(x, "Lote"),
                KgDevueltosSap = JsonDecimal(x, "KgDevueltosSap"),
                DocNumDevolucion = JsonIntNullable(x, "DocNumDevolucion"),
                DocEntryDevolucion = JsonIntNullable(x, "DocEntryDevolucion"),
                FechaDevolucionSap = JsonDateNullable(x, "FechaDevolucionSap"),
                TipoAplicacion = JsonStr(x, "TipoAplicacion")
            }).ToList();
        }

        private static string ExtraerNumAtCardDesdeJson(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("NumAtCard", out var p) &&
                    p.ValueKind == JsonValueKind.String)
                {
                    return p.GetString() ?? "";
                }
            }
            catch { }

            return "";
        }

        private static string KeyDevolucion(string pedidoSap, string articulo, string lote)
        {
            return $"{NormalizeKey(pedidoSap)}|{NormalizeKey(articulo)}|{NormalizeKey(lote)}";
        }

        private static string NormalizeKey(string value)
        {
            return (value ?? "").Trim().ToUpperInvariant();
        }

        private async Task<List<TrazabilidadSapVM>> ValidarTrazabilidadDesdeJsonAsync(
            string json,
            string source)
        {
            var relojTotal = Stopwatch.StartNew();

            if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
            {
                return new List<TrazabilidadSapVM>
                {
                    new TrazabilidadSapVM
                    {
                        Estatus = "JSON VACÍO"
                    }
                };
            }

            var lotesReq = new List<(string ItemCode, string WhsCode, string Lote, decimal Kg)>();

            using (var doc = JsonDocument.Parse(json))
            {
                var root = doc.RootElement;

                if (!root.TryGetProperty("DocumentLines", out var lines) ||
                    lines.ValueKind != JsonValueKind.Array)
                {
                    return new List<TrazabilidadSapVM>
                    {
                        new TrazabilidadSapVM
                        {
                            Estatus = "JSON SIN LOTES"
                        }
                    };
                }

                foreach (var line in lines.EnumerateArray())
                {
                    var itemCode = line.TryGetProperty("ItemCode", out var pItem)
                        ? pItem.GetString() ?? ""
                        : "";

                    var whsCode = line.TryGetProperty("WarehouseCode", out var pWhs)
                        ? pWhs.GetString() ?? ""
                        : "";

                    if (!line.TryGetProperty("BatchNumbers", out var batches) ||
                        batches.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var batch in batches.EnumerateArray())
                    {
                        var lote = batch.TryGetProperty("BatchNumber", out var pLote)
                            ? pLote.GetString() ?? ""
                            : "";

                        decimal kg = 0;

                        if (batch.TryGetProperty("Quantity", out var pQty) &&
                            pQty.ValueKind == JsonValueKind.Number)
                        {
                            kg = pQty.GetDecimal();
                        }

                        if (!string.IsNullOrWhiteSpace(itemCode) &&
                            !string.IsNullOrWhiteSpace(whsCode) &&
                            !string.IsNullOrWhiteSpace(lote) &&
                            kg > 0)
                        {
                            lotesReq.Add((itemCode.Trim(), whsCode.Trim(), lote.Trim(), kg));
                        }
                    }
                }
            }

            var agrupado = lotesReq
                .GroupBy(x => new
                {
                    ItemCode = NormalizeKey(x.ItemCode),
                    WhsCode = NormalizeKey(x.WhsCode),
                    Lote = NormalizeKey(x.Lote)
                })
                .Select(g => new
                {
                    ItemCode = g.First().ItemCode,
                    WhsCode = g.First().WhsCode,
                    Lote = g.First().Lote,
                    Kg = g.Sum(x => x.Kg)
                })
                .ToList();

            if (!agrupado.Any())
            {
                return new List<TrazabilidadSapVM>
                {
                    new TrazabilidadSapVM
                    {
                        Estatus = "JSON SIN LOTES"
                    }
                };
            }

            /*
             * OPTIMIZACIÓN IMPORTANTE
             * -----------------------
             * Antes se descargaba TODO el inventario positivo del almacén
             * PLAP1GEN o PLATIFGE y después se filtraba en memoria. En almacenes
             * grandes esto obliga a recorrer muchas páginas de Service Layer.
             *
             * Ahora se utiliza CG_INV_LOTE_DISPONIBLE para consultar únicamente
             * cada combinación exacta Artículo + Almacén + Lote requerida por la
             * entrega. Las consultas se ejecutan con concurrencia limitada para
             * acelerar el modal sin saturar SAP Service Layer.
             */
            var maxParalelas = Math.Clamp(
                _configuration.GetValue<int?>(
                    "SapServiceLayer:MaxConsultasTrazabilidadParalelas") ?? 4,
                1,
                8);

            using var limiteSap = new SemaphoreSlim(maxParalelas, maxParalelas);

            var tareaFechas = ObtenerFechasProduccionMeatAsync(
                source,
                agrupado.Select(x => x.Lote));

            var tareasSap = agrupado.Select(async x =>
            {
                await limiteSap.WaitAsync();

                try
                {
                    var sap = await ObtenerInventarioSapLoteExactoAsync(
                        x.ItemCode,
                        x.WhsCode,
                        x.Lote);

                    return new
                    {
                        x.ItemCode,
                        x.WhsCode,
                        x.Lote,
                        x.Kg,
                        Sap = sap
                    };
                }
                finally
                {
                    limiteSap.Release();
                }
            }).ToArray();

            var consultasSap = await Task.WhenAll(tareasSap);
            var fechasProduccionMeat = await tareaFechas;

            var resultado = new List<TrazabilidadSapVM>(consultasSap.Length);

            foreach (var x in consultasSap)
            {
                var sap = x.Sap;

                decimal cantidadSap = sap?.CantidadSap ?? 0m;
                decimal comprometidoSap = sap?.ComprometidoSap ?? 0m;
                decimal disponibleSap = sap?.DisponibleSap ?? 0m;

                decimal kgFaltantes = 0m;
                decimal kgSobrantes = 0m;
                string estatus;

                if (sap == null)
                {
                    kgFaltantes = x.Kg;
                    estatus = "NO EXISTE LOTE EN SAP";
                }
                else if (disponibleSap <= 0)
                {
                    kgFaltantes = x.Kg;
                    estatus = "SIN DISPONIBLE";
                }
                else if (disponibleSap + 0.01m < x.Kg)
                {
                    kgFaltantes = x.Kg - disponibleSap;
                    estatus = "FALTAN KG";
                }
                else if (Math.Abs(disponibleSap - x.Kg) <= 0.01m)
                {
                    estatus = "OK EXACTO";
                }
                else if (disponibleSap > x.Kg)
                {
                    kgSobrantes = disponibleSap - x.Kg;
                    estatus = "OK CON SOBRANTE";
                }
                else
                {
                    estatus = "REVISAR";
                }

                fechasProduccionMeat.TryGetValue(
                    NormLoteInv(x.Lote),
                    out var fechaProduccion);

                resultado.Add(new TrazabilidadSapVM
                {
                    Articulo = sap?.ProductoCodigo ?? x.ItemCode,
                    Almacen = sap?.Sucursal ?? x.WhsCode,
                    Lote = sap?.Lote ?? x.Lote,
                    FechaProduccion = fechaProduccion,
                    KgSolicitadosJson = x.Kg,
                    CantidadSap = cantidadSap,
                    ComprometidoSap = comprometidoSap,
                    DisponibleSap = disponibleSap,
                    KgFaltantes = kgFaltantes,
                    KgSobrantes = kgSobrantes,
                    Estatus = estatus
                });
            }

            relojTotal.Stop();

            _logger.LogInformation(
                "Trazabilidad SAP exacta terminada. Source={Source} Partidas={Partidas} Paralelas={Paralelas} DuracionMs={DuracionMs}",
                source,
                agrupado.Count,
                maxParalelas,
                relojTotal.ElapsedMilliseconds);

            return resultado
                .OrderBy(x => x.Articulo)
                .ThenBy(x => x.Lote)
                .ToList();
        }

        private async Task<InventarioSapConciliacionRow?> ObtenerInventarioSapLoteExactoAsync(
            string articulo,
            string almacen,
            string lote)
        {
            articulo = (articulo ?? "").Trim();
            almacen = (almacen ?? "").Trim();
            lote = (lote ?? "").Trim();

            if (string.IsNullOrWhiteSpace(articulo) ||
                string.IsNullOrWhiteSpace(almacen) ||
                string.IsNullOrWhiteSpace(lote))
            {
                return null;
            }

            var rows = await EjecutarSapSqlQueryListAsync(
                SAP_SQL_INV_LOTE_DISPONIBLE,
                new Dictionary<string, string>
                {
                    ["itemCode"] = articulo,
                    ["whsCode"] = almacen,
                    ["lote"] = lote
                });

            var inventario = rows
                .Select(x =>
                {
                    var cantidad = JsonDecimal(x, "CantidadSap");
                    var comprometido = JsonDecimal(x, "ComprometidoSap");
                    // CG_INV_LOTE_DISPONIBLE devuelve CantidadSap y ComprometidoSap.
                    // El disponible se calcula localmente porque SAP Service Layer rechazó
                    // la expresión SUM(IFNULL(Quantity,0) - IFNULL(CommitQty,0)).
                    var disponible = cantidad - comprometido;

                    return new InventarioSapConciliacionRow
                    {
                        Sucursal = JsonStr(x, "Almacen"),
                        ProductoCodigo = JsonStr(x, "Articulo"),
                        DescripcionSap = "",
                        Lote = JsonStr(x, "Lote"),
                        CantidadSap = cantidad,
                        ComprometidoSap = comprometido,
                        DisponibleSap = disponible
                    };
                })
                .Where(x =>
                    NormalizeKey(x.ProductoCodigo) == NormalizeKey(articulo) &&
                    NormalizeKey(x.Sucursal) == NormalizeKey(almacen) &&
                    NormLoteInv(x.Lote) == NormLoteInv(lote))
                .ToList();

            if (inventario.Count == 0)
                return null;

            return new InventarioSapConciliacionRow
            {
                Sucursal = inventario[0].Sucursal,
                ProductoCodigo = inventario[0].ProductoCodigo,
                DescripcionSap = inventario[0].DescripcionSap,
                Lote = inventario[0].Lote,
                CantidadSap = inventario.Sum(x => x.CantidadSap),
                ComprometidoSap = inventario.Sum(x => x.ComprometidoSap),
                DisponibleSap = inventario.Sum(x => x.DisponibleSap)
            };
        }

        private static string SqlText(string value)
        {
            return (value ?? "").Replace("'", "''");
        }

        private async Task<List<JsonElement>> EjecutarSapSqlQueryListAsync(
            string sqlCode,
            Dictionary<string, string>? parameters = null)
        {
            if (string.IsNullOrWhiteSpace(sqlCode))
                throw new Exception("Código de SQLQuery SAP vacío.");

            parameters ??= new Dictionary<string, string>();

            var endpoint = $"SQLQueries('{ODataEscape(sqlCode)}')/List";
            var rows = new List<JsonElement>();

            (bool ok, string? response, string? error) r;

            // Para SQLQueries sin parámetros, usar GET.
            // Esto evita errores de "Parameter error" en Service Layer cuando el body va vacío.
            if (parameters.Count == 0)
            {
                var g = await _sap.GetAsync(endpoint);
                r = (g.ok, g.response, g.error);
            }
            else
            {
                // SAP Service Layer exige separar parámetros con &.
                // Los parámetros de texto deben enviarse entre comillas simples:
                // itemCode='N057'&whsCode='PLATIFGE'&lote='DEST00002676'
                var paramList = string.Join("&", parameters.Select(x =>
                    $"{x.Key}={SapSqlStringParamValue(x.Value)}"));

                var body = JsonSerializer.Serialize(new { ParamList = paramList });
                var p = await _sap.PostJsonAsync(endpoint, body);
                r = (p.ok, p.response, p.error);
            }

            if (!r.ok)
            {
                throw new Exception(
                    $"No se pudo ejecutar SQLQuery SAP '{sqlCode}'. " +
                    $"Verifica que exista en Service Layer y que el usuario tenga permisos. " +
                    $"Error: {r.error}. Respuesta: {r.response}");
            }

            string? nextLink = LeerRowsSqlQueryResponse(r.response, rows);

            var guard = 0;
            while (!string.IsNullOrWhiteSpace(nextLink) && guard < 200)
            {
                guard++;

                var nextEndpoint = NormalizarSapEndpoint(nextLink);
                var next = await _sap.GetAsync(nextEndpoint);

                if (!next.ok)
                {
                    throw new Exception(
                        $"No se pudo leer la siguiente página de SQLQuery SAP '{sqlCode}'. " +
                        $"Error: {next.error}. Respuesta: {next.response}");
                }

                nextLink = LeerRowsSqlQueryResponse(next.response, rows);
            }

            return rows;
        }

        private static string? LeerRowsSqlQueryResponse(string? response, List<JsonElement> rows)
        {
            if (string.IsNullOrWhiteSpace(response))
                return null;

            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                    rows.Add(item.Clone());

                return null;
            }

            if (root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                    rows.Add(item.Clone());
            }

            if (root.TryGetProperty("@odata.nextLink", out var next1) && next1.ValueKind == JsonValueKind.String)
                return next1.GetString();

            if (root.TryGetProperty("odata.nextLink", out var next2) && next2.ValueKind == JsonValueKind.String)
                return next2.GetString();

            return null;
        }

        private static string NormalizarSapEndpoint(string endpointOrUrl)
        {
            var s = (endpointOrUrl ?? "").Trim();

            if (string.IsNullOrWhiteSpace(s))
                return s;

            var idx = s.IndexOf("/b1s/v1/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                return s.Substring(idx + "/b1s/v1/".Length);

            idx = s.IndexOf("/b1s/v2/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                return s.Substring(idx + "/b1s/v2/".Length);

            return s.TrimStart('/');
        }

        //PARA VER QUERYS REQUERIDAS
        //http://localhost:5019/ProcesosCG/SapSqlQueriesRequeridas


        //pra enviar los endpoint o querys a service layer
        //POST https://TU_SERVIDOR:50000/b1s/v2/SQLQueries

        //BODY
        //        {
        //  "SqlCode": "CG_CONCILIACION_INVENTARIO",
        //  "SqlName": "CG - Conciliacion inventario SAP",
        //  "ParamList": "sucursal,articulo,lote",
        //  "SqlText": "SELECT T0."WhsCode" AS "Sucursal", T0."ItemCode" AS "ProductoCodigo", IFNULL(T1."ItemName", '') AS "DescripcionSap", IFNULL(NULLIF(T2."DistNumber", ''), '-') AS "Lote", SUM(IFNULL(T0."Quantity", 0)) AS "CantidadSap", SUM(IFNULL(T0."CommitQty", 0)) AS "ComprometidoSap", SUM(IFNULL(T0."Quantity", 0) - IFNULL(T0."CommitQty", 0)) AS "DisponibleSap" FROM OBTQ T0 INNER JOIN OITM T1 ON T1."ItemCode" = T0."ItemCode" INNER JOIN OBTN T2 ON T2."ItemCode" = T0."ItemCode" AND T2."SysNumber" = T0."SysNumber" WHERE T0."Quantity" > 0 AND (:sucursal = '' OR T0."WhsCode" = :sucursal) AND (:articulo = '' OR UPPER(T0."ItemCode") LIKE '%' || UPPER(:articulo) || '%') AND (:lote = '' OR UPPER(T2."DistNumber") LIKE '%' || UPPER(:lote) || '%') GROUP BY T0."WhsCode", T0."ItemCode", T1."ItemName", T2."DistNumber" ORDER BY T0."WhsCode", T0."ItemCode", T2."DistNumber""
        //}
        private static string SapSqlStringParamValue(string value)
        {
            // Escapa comillas simples para mantener un valor de texto válido
            // dentro de ParamList y elimina saltos de línea.
            var limpio = (value ?? string.Empty)
                .Trim()
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace("'", "''");

            return $"'{limpio}'";
        }

        private static bool TryGetJsonProperty(JsonElement row, string name, out JsonElement value)
        {
            if (row.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in row.EnumerateObject())
                {
                    if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = p.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        private static string JsonStr(JsonElement row, string name)
        {
            if (!TryGetJsonProperty(row, name, out var value))
                return "";

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.ToString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => value.ToString() ?? ""
            };
        }

        private static decimal JsonDecimal(JsonElement row, string name)
        {
            if (!TryGetJsonProperty(row, name, out var value))
                return 0m;

            try
            {
                if (value.ValueKind == JsonValueKind.Number)
                    return value.GetDecimal();

                if (value.ValueKind == JsonValueKind.String &&
                    decimal.TryParse(value.GetString(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var d))
                    return d;
            }
            catch { }

            return 0m;
        }

        private static int? JsonIntNullable(JsonElement row, string name)
        {
            if (!TryGetJsonProperty(row, name, out var value))
                return null;

            try
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n))
                    return n;

                if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var s))
                    return s;
            }
            catch { }

            return null;
        }

        private static DateTime? JsonDateNullable(JsonElement row, string name)
        {
            if (!TryGetJsonProperty(row, name, out var value))
                return null;

            if (value.ValueKind == JsonValueKind.String)
            {
                var s = value.GetString() ?? "";

                if (DateTime.TryParse(s, out var d))
                    return d;
            }

            return null;
        }

        private static decimal ToDecimalSafe(object value)
        {
            if (value == null || value == DBNull.Value)
                return 0;

            return Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        private static int? ToIntSafe(object value)
        {
            if (value == null || value == DBNull.Value)
                return null;

            try
            {
                return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                if (int.TryParse(value.ToString(), out var n))
                    return n;

                return null;
            }
        }

        private static DateTime? ToDateTimeSafe(object value)
        {
            if (value == null || value == DBNull.Value)
                return null;

            if (value is DateTime d)
                return d;

            if (DateTime.TryParse(value.ToString(), out var parsed))
                return parsed;

            return null;
        }

        private async Task UpsertEntregaSapLogAsync(
            string referencia,
            string source,
            bool estatus,
            string? mensaje = null,
            int? docEntry = null,
            int? docNum = null)
        {
            var usuario = User?.Identity?.Name;

            var row = await _db.EntregaSapLogs
                .FirstOrDefaultAsync(x => x.Referencia == referencia && x.Source == source);

            if (row == null)
            {
                row = new EntregaSapLog { Referencia = referencia, Source = source };
                _db.EntregaSapLogs.Add(row);
            }

            row.Estatus = estatus;
            row.Mensaje = (mensaje ?? (estatus ? "Enviado con éxito." : "No se pudo enviar."));
            if (row.Mensaje.Length > 300) row.Mensaje = row.Mensaje.Substring(0, 300);

            row.DocEntry = docEntry;
            row.DocNum = docNum;
            row.FechaIntento = DateTime.Now;
            row.Usuario = usuario;

            await _db.SaveChangesAsync();
        }

        private static string ODataEscape(string s) => (s ?? "").Replace("'", "''");

        private async Task<(bool found, int? docEntry, int? docNum)> BuscarEntregaEnSapAsync(string uDocMeat, string numAtCard)
        {
            var filters = new List<string>();

            if (!string.IsNullOrWhiteSpace(uDocMeat))
                filters.Add($"U_DocMeat eq '{ODataEscape(uDocMeat)}'");

            if (!string.IsNullOrWhiteSpace(numAtCard))
                filters.Add($"NumAtCard eq '{ODataEscape(numAtCard)}'");

            if (filters.Count == 0) return (false, null, null);

            var filter = string.Join(" or ", filters);

            var endpoint =
                $"DeliveryNotes?$select=DocEntry,DocNum&$top=1&$filter={Uri.EscapeDataString(filter)}";

            var g = await _sap.GetAsync(endpoint);
            if (!g.ok || string.IsNullOrWhiteSpace(g.response)) return (false, null, null);

            try
            {
                using var doc = JsonDocument.Parse(g.response);
                var root = doc.RootElement;

                if (root.TryGetProperty("value", out var val) &&
                    val.ValueKind == JsonValueKind.Array &&
                    val.GetArrayLength() > 0)
                {
                    var first = val[0];

                    int? docEntry = null;
                    int? docNum = null;

                    if (first.TryGetProperty("DocEntry", out var p1) && p1.ValueKind == JsonValueKind.Number)
                        docEntry = p1.GetInt32();

                    if (first.TryGetProperty("DocNum", out var p2) && p2.ValueKind == JsonValueKind.Number)
                        docNum = p2.GetInt32();

                    return (true, docEntry, docNum);
                }
            }
            catch { }

            return (false, null, null);
        }


        private async Task<(bool found, int? docEntry, int? docNum)> BuscarFacturaEnSapAsync(string uDocMeat, string numAtCard)
        {
            var filters = new List<string>();

            if (!string.IsNullOrWhiteSpace(uDocMeat))
                filters.Add($"U_DocMeat eq '{ODataEscape(uDocMeat)}'");

            if (!string.IsNullOrWhiteSpace(numAtCard))
                filters.Add($"NumAtCard eq '{ODataEscape(numAtCard)}'");

            if (filters.Count == 0) return (false, null, null);

            var filter = string.Join(" or ", filters);

            // Invoices = OINV (facturas)
            var endpoint =
                $"Invoices?$select=DocEntry,DocNum&$top=1&$filter={Uri.EscapeDataString(filter)}";

            var g = await _sap.GetAsync(endpoint);
            if (!g.ok || string.IsNullOrWhiteSpace(g.response)) return (false, null, null);

            try
            {
                using var doc = JsonDocument.Parse(g.response);
                var root = doc.RootElement;

                if (root.TryGetProperty("value", out var val) &&
                    val.ValueKind == JsonValueKind.Array &&
                    val.GetArrayLength() > 0)
                {
                    var first = val[0];

                    int? docEntry = null;
                    int? docNum = null;

                    if (first.TryGetProperty("DocEntry", out var p1) && p1.ValueKind == JsonValueKind.Number)
                        docEntry = p1.GetInt32();

                    if (first.TryGetProperty("DocNum", out var p2) && p2.ValueKind == JsonValueKind.Number)
                        docNum = p2.GetInt32();

                    return (true, docEntry, docNum);
                }
            }
            catch { }

            return (false, null, null);
        }


        // =======================================================
        // CONCILIACIÓN INVENTARIO LOCAL VS SAP
        // =======================================================

        [HttpGet("ConciliacionInventarioJson")]
        [RevisarPermiso("ENTREGAS_SAP", "LEER")]
        public async Task<IActionResult> ConciliacionInventarioJson(
            string sucursal = "",
            string articulo = "",
            string lote = "",
            string estatus = "")
        {
            try
            {
                var rows = await ObtenerConciliacionInventarioAsync(
                    sucursal,
                    articulo,
                    lote,
                    estatus
                );

                return Ok(new
                {
                    ok = true,
                    total = rows.Count,
                    rows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error en ConciliacionInventarioJson");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al consultar conciliación de inventario.",
                    error = ex.GetBaseException().Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        private async Task<List<ConciliacionInventarioRowVM>> ObtenerConciliacionInventarioAsync(
            string sucursal,
            string articulo,
            string lote,
            string estatus)
        {
            sucursal = (sucursal ?? "").Trim();
            articulo = (articulo ?? "").Trim();
            lote = (lote ?? "").Trim();
            estatus = (estatus ?? "").Trim();

            var local = await ObtenerInventarioLocalConciliacionAsync(sucursal, articulo, lote);
            var sap = await ObtenerInventarioSapConciliacionAsync(sucursal, articulo, lote);

            var localDict = local
                .GroupBy(x => KeyInv(x.Sucursal, x.ProductoCodigo, x.Lote))
                .ToDictionary(
                    g => g.Key,
                    g => new InventarioLocalConciliacionRow
                    {
                        Sucursal = g.First().Sucursal,
                        ProductoCodigo = g.First().ProductoCodigo,
                        Lote = g.First().Lote,
                        KgLocal = g.Sum(x => x.KgLocal)
                    }
                );

            var sapDict = sap
                .GroupBy(x => KeyInv(x.Sucursal, x.ProductoCodigo, x.Lote))
                .ToDictionary(
                    g => g.Key,
                    g => new InventarioSapConciliacionRow
                    {
                        Sucursal = g.First().Sucursal,
                        ProductoCodigo = g.First().ProductoCodigo,
                        DescripcionSap = g.First().DescripcionSap,
                        Lote = g.First().Lote,
                        CantidadSap = g.Sum(x => x.CantidadSap),
                        ComprometidoSap = g.Sum(x => x.ComprometidoSap),
                        DisponibleSap = g.Sum(x => x.DisponibleSap)
                    }
                );

            var keys = localDict.Keys
                .Union(sapDict.Keys)
                .Distinct()
                .OrderBy(x => x)
                .ToList();

            // Separamos los lotes por planta para consultar FechaProduccion
            // en la base Meat correcta, nunca desde SAP.
            var lotesP1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lotesTif = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var key in keys)
            {
                localDict.TryGetValue(key, out var localRow);
                sapDict.TryGetValue(key, out var sapRow);

                var sucursalRow = localRow?.Sucursal ?? sapRow?.Sucursal ?? "";
                var loteRow = localRow?.Lote ?? sapRow?.Lote ?? "";
                var loteNormalizado = NormLoteInv(loteRow);

                if (loteNormalizado == "-")
                    continue;

                var sourceMeat = SourceMeatDesdeSucursal(sucursalRow);

                if (sourceMeat == "TIF")
                    lotesTif.Add(loteNormalizado);
                else if (sourceMeat == "P1")
                    lotesP1.Add(loteNormalizado);
            }

            var fechasP1 = await ObtenerFechasProduccionMeatAsync("P1", lotesP1);
            var fechasTif = await ObtenerFechasProduccionMeatAsync("TIF", lotesTif);

            var resultado = new List<ConciliacionInventarioRowVM>();

            foreach (var key in keys)
            {
                localDict.TryGetValue(key, out var l);
                sapDict.TryGetValue(key, out var s);

                var sucursalResultado = l?.Sucursal ?? s?.Sucursal ?? "";
                var loteResultado = l?.Lote ?? s?.Lote ?? "";
                var sourceMeat = SourceMeatDesdeSucursal(sucursalResultado);

                DateTime? fechaProduccion = null;
                var loteNormalizado = NormLoteInv(loteResultado);

                if (sourceMeat == "TIF")
                    fechasTif.TryGetValue(loteNormalizado, out fechaProduccion);
                else if (sourceMeat == "P1")
                    fechasP1.TryGetValue(loteNormalizado, out fechaProduccion);

                var kgLocal = l?.KgLocal ?? 0;
                var kgSap = s?.CantidadSap ?? 0;
                var diferencia = kgLocal - kgSap;

                string estatusCalc;

                if (l == null && s != null)
                {
                    estatusCalc = "FALTA LOCAL";
                }
                else if (l != null && s == null)
                {
                    estatusCalc = "FALTA SAP";
                }
                else if (Math.Abs(diferencia) <= 0.01m)
                {
                    estatusCalc = "OK";
                }
                else
                {
                    estatusCalc = "DIFERENCIA KG";
                }

                resultado.Add(new ConciliacionInventarioRowVM
                {
                    Sucursal = sucursalResultado,
                    ProductoCodigo = l?.ProductoCodigo ?? s?.ProductoCodigo ?? "",
                    DescripcionSap = s?.DescripcionSap ?? "",
                    Lote = loteResultado,
                    FechaProduccion = fechaProduccion,

                    KgLocal = kgLocal,
                    CantidadSap = kgSap,
                    ComprometidoSap = s?.ComprometidoSap ?? 0,
                    DisponibleSap = s?.DisponibleSap ?? 0,

                    DiferenciaKg = diferencia,
                    DiferenciaAbs = Math.Abs(diferencia),
                    Estatus = estatusCalc
                });
            }

            if (!string.IsNullOrWhiteSpace(estatus))
            {
                resultado = resultado
                    .Where(x => x.Estatus.Equals(estatus, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            return resultado
                .OrderBy(x => x.Sucursal)
                .ThenBy(x => x.ProductoCodigo)
                .ThenBy(x => x.Lote)
                .ToList();
        }

        private async Task<List<InventarioLocalConciliacionRow>> ObtenerInventarioLocalConciliacionAsync(
            string sucursal,
            string articulo,
            string lote)
        {
            const string sql = @"
WITH LocalInv AS
(
    SELECT 
        CASE 
            WHEN Sucursal = 'PLANTA 1' THEN 'PLAP1GEN'
            WHEN Sucursal = 'TIF' THEN 'PLATIFGE'
            ELSE Sucursal
        END AS Sucursal,

        LTRIM(RTRIM(ProductoCodigo)) AS ProductoCodigo,

        ISNULL(NULLIF(LTRIM(RTRIM(Lote)), ''), '-') AS Lote,

        SUM(ISNULL(Kg, 0)) AS KgLocal
    FROM dbo.InventarioSigo
    GROUP BY 
        CASE 
            WHEN Sucursal = 'PLANTA 1' THEN 'PLAP1GEN'
            WHEN Sucursal = 'TIF' THEN 'PLATIFGE'
            ELSE Sucursal
        END,
        LTRIM(RTRIM(ProductoCodigo)),
        ISNULL(NULLIF(LTRIM(RTRIM(Lote)), ''), '-')
)
SELECT
    Sucursal,
    ProductoCodigo,
    Lote,
    KgLocal
FROM LocalInv
WHERE (@Sucursal = '' OR Sucursal = @Sucursal)
  AND (@Articulo = '' OR ProductoCodigo LIKE '%' + @Articulo + '%')
  AND (@Lote = '' OR Lote LIKE '%' + @Lote + '%')
ORDER BY
    Sucursal,
    ProductoCodigo,
    Lote;
";

            var cn = _db.Database.GetDbConnection();
            var shouldClose = cn.State == ConnectionState.Closed;

            if (shouldClose)
                await cn.OpenAsync();

            try
            {
                var rows = await cn.QueryAsync<InventarioLocalConciliacionRow>(sql, new
                {
                    Sucursal = sucursal ?? "",
                    Articulo = articulo ?? "",
                    Lote = lote ?? ""
                });

                return rows.ToList();
            }
            finally
            {
                if (shouldClose)
                    await cn.CloseAsync();
            }
        }

        private async Task<List<InventarioSapConciliacionRow>> ObtenerInventarioSapConciliacionAsync(
            string sucursal,
            string articulo,
            string lote)
        {
            sucursal = (sucursal ?? "").Trim().ToUpperInvariant();
            articulo = (articulo ?? "").Trim().ToUpperInvariant();
            lote = (lote ?? "").Trim().ToUpperInvariant();

            var sqlCodes = new List<string>();

            if (string.IsNullOrWhiteSpace(sucursal))
            {
                // Cuando la pantalla está en "Todos", consultamos las dos SQLQueries fijas
                // para evitar parámetros string en Service Layer.
                sqlCodes.Add(SAP_SQL_CONCILIACION_INVENTARIO_P1);
                sqlCodes.Add(SAP_SQL_CONCILIACION_INVENTARIO_TIF);
            }
            else if (sucursal == "PLAP1GEN")
            {
                sqlCodes.Add(SAP_SQL_CONCILIACION_INVENTARIO_P1);
            }
            else if (sucursal == "PLATIFGE")
            {
                sqlCodes.Add(SAP_SQL_CONCILIACION_INVENTARIO_TIF);
            }
            else
            {
                return new List<InventarioSapConciliacionRow>();
            }

            var salida = new List<InventarioSapConciliacionRow>();

            foreach (var sqlCode in sqlCodes)
            {
                // Estas consultas ya tienen el almacén fijo dentro del SQLText,
                // por eso no mandamos ParamList.
                var rows = await EjecutarSapSqlQueryListAsync(sqlCode);

                foreach (var x in rows)
                {
                    var item = JsonStr(x, "ProductoCodigo").Trim();
                    var loteSap = JsonStr(x, "Lote").Trim();

                    if (!string.IsNullOrWhiteSpace(articulo) &&
                        !item.ToUpperInvariant().Contains(articulo))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(lote) &&
                        !loteSap.ToUpperInvariant().Contains(lote))
                    {
                        continue;
                    }

                    var cantidad = JsonDecimal(x, "CantidadSap");
                    var comprometido = JsonDecimal(x, "ComprometidoSap");

                    salida.Add(new InventarioSapConciliacionRow
                    {
                        Sucursal = JsonStr(x, "Sucursal"),
                        ProductoCodigo = item,
                        DescripcionSap = JsonStr(x, "DescripcionSap"),
                        Lote = string.IsNullOrWhiteSpace(loteSap) ? "-" : loteSap,
                        CantidadSap = cantidad,
                        ComprometidoSap = comprometido,
                        DisponibleSap = cantidad - comprometido
                    });
                }
            }

            return salida;
        }

        private static string KeyInv(string sucursal, string producto, string lote)
        {
            return $"{NormInv(sucursal)}|{NormInv(producto)}|{NormLoteInv(lote)}";
        }

        private static string NormInv(string value)
        {
            return (value ?? "").Trim().ToUpperInvariant();
        }

        private static string NormLoteInv(string value)
        {
            var v = (value ?? "").Trim();

            if (string.IsNullOrWhiteSpace(v))
                return "-";

            return v.ToUpperInvariant();
        }

        private static string SqlTextInv(string value)
        {
            return (value ?? "").Replace("'", "''");
        }

        // =======================================================
        // FECHA DE PRODUCCIÓN DESDE MEAT P1 / TIF
        // =======================================================

        private static string SourceMeatDesdeSucursal(string sucursal)
        {
            var s = NormInv(sucursal);

            if (s == "PLATIFGE" || s == "TIF" || s == "PLANTA TIF")
                return "TIF";

            if (s == "PLAP1GEN" || s == "P1" || s == "PLANTA 1")
                return "P1";

            return "";
        }

        private async Task<Dictionary<string, DateTime?>> ObtenerFechasProduccionMeatAsync(
            string source,
            IEnumerable<string> lotes)
        {
            source = NormalizeSource(source);

            var lotesNormalizados = (lotes ?? Enumerable.Empty<string>())
                .Select(NormLoteInv)
                .Where(x => !string.IsNullOrWhiteSpace(x) && x != "-")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var resultado = new Dictionary<string, DateTime?>(
                StringComparer.OrdinalIgnoreCase);

            if (lotesNormalizados.Count == 0)
                return resultado;

            var cs = GetMeatConnectionString(source);

            if (string.IsNullOrWhiteSpace(cs))
            {
                var key = source == "TIF" ? "CadenaMeatTIF" : "CadenaMeatP1";
                throw new Exception(
                    $"No existe la cadena de conexión '{key}' para consultar FechaProduccion en Meat.");
            }

            const string sql = @"
SELECT
    UPPER(LTRIM(RTRIM(CONVERT(nvarchar(200), Nombre)))) AS Lote,
    MAX(CONVERT(date, FechaProduccion)) AS FechaProduccion
FROM dbo.Lote
WHERE UPPER(LTRIM(RTRIM(CONVERT(nvarchar(200), Nombre)))) IN @Lotes
GROUP BY
    UPPER(LTRIM(RTRIM(CONVERT(nvarchar(200), Nombre))));";

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();

            // SQL Server acepta como máximo 2,100 parámetros. Se procesan bloques
            // para soportar conciliaciones con muchos lotes.
            const int tamanoBloque = 1000;

            for (var i = 0; i < lotesNormalizados.Count; i += tamanoBloque)
            {
                var bloque = lotesNormalizados
                    .Skip(i)
                    .Take(tamanoBloque)
                    .ToArray();

                var rows = await cn.QueryAsync<LoteFechaProduccionMeatRow>(
                    sql,
                    new { Lotes = bloque });

                foreach (var row in rows)
                {
                    var loteNormalizado = NormLoteInv(row.Lote);

                    if (loteNormalizado == "-")
                        continue;

                    resultado[loteNormalizado] = row.FechaProduccion;
                }
            }

            return resultado;
        }

        private sealed class LoteFechaProduccionMeatRow
        {
            public string Lote { get; set; } = "";
            public DateTime? FechaProduccion { get; set; }
        }

        // Se deja dentro del controller para que el endpoint de trazabilidad
        // sea autocontenido y serialice FechaProduccion en el JSON.
        private sealed class TrazabilidadSapVM
        {
            public string Articulo { get; set; } = "";
            public string Almacen { get; set; } = "";
            public string Lote { get; set; } = "";
            public DateTime? FechaProduccion { get; set; }
            public bool EsProduccionHoy =>
                FechaProduccion.HasValue &&
                FechaProduccion.Value.Date == DateTime.Today;

            public decimal KgSolicitadosJson { get; set; }
            public decimal CantidadSap { get; set; }
            public decimal ComprometidoSap { get; set; }
            public decimal DisponibleSap { get; set; }
            public decimal KgFaltantes { get; set; }
            public decimal KgSobrantes { get; set; }
            public string Estatus { get; set; } = "";
        }

        private static decimal ToDecimalInv(object value)
        {
            if (value == null || value == DBNull.Value)
                return 0;

            return Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        public class ConciliacionInventarioRowVM
        {
            public string Sucursal { get; set; } = "";
            public string ProductoCodigo { get; set; } = "";
            public string DescripcionSap { get; set; } = "";
            public string Lote { get; set; } = "";
            public DateTime? FechaProduccion { get; set; }
            public bool EsProduccionHoy =>
                FechaProduccion.HasValue &&
                FechaProduccion.Value.Date == DateTime.Today;

            public decimal KgLocal { get; set; }
            public decimal CantidadSap { get; set; }
            public decimal ComprometidoSap { get; set; }
            public decimal DisponibleSap { get; set; }

            public decimal DiferenciaKg { get; set; }
            public decimal DiferenciaAbs { get; set; }

            public string Estatus { get; set; } = "";
        }

        private class InventarioLocalConciliacionRow
        {
            public string Sucursal { get; set; } = "";
            public string ProductoCodigo { get; set; } = "";
            public string Lote { get; set; } = "";
            public decimal KgLocal { get; set; }
        }

        private class InventarioSapConciliacionRow
        {
            public string Sucursal { get; set; } = "";
            public string ProductoCodigo { get; set; } = "";
            public string DescripcionSap { get; set; } = "";
            public string Lote { get; set; } = "";

            public decimal CantidadSap { get; set; }
            public decimal ComprometidoSap { get; set; }
            public decimal DisponibleSap { get; set; }
        }

        [HttpGet("ConciliacionInventarioExcel")]
        [RevisarPermiso("ENTREGAS_SAP", "LEER")]
        public async Task<IActionResult> ConciliacionInventarioExcel(
            string sucursal = "",
            string articulo = "",
            string lote = "",
            string estatus = "")
        {
            try
            {
                var rows = await ObtenerConciliacionInventarioAsync(
                    sucursal,
                    articulo,
                    lote,
                    estatus
                );

                using var wb = new XLWorkbook();
                var ws = wb.Worksheets.Add("Conciliacion");

                ws.Cell(1, 1).Value = "Sucursal";
                ws.Cell(1, 2).Value = "Artículo";
                ws.Cell(1, 3).Value = "Descripción SAP";
                ws.Cell(1, 4).Value = "Lote";
                ws.Cell(1, 5).Value = "Fecha producción";
                ws.Cell(1, 6).Value = "Kg Local";
                ws.Cell(1, 7).Value = "Cantidad SAP";
                ws.Cell(1, 8).Value = "Comprometido SAP";
                ws.Cell(1, 9).Value = "Disponible SAP";
                ws.Cell(1, 10).Value = "Diferencia Kg";
                ws.Cell(1, 11).Value = "Estatus";

                var header = ws.Range(1, 1, 1, 11);
                header.Style.Font.Bold = true;
                header.Style.Fill.BackgroundColor = XLColor.DarkRed;
                header.Style.Font.FontColor = XLColor.White;
                header.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                for (int i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    var row = i + 2;

                    ws.Cell(row, 1).Value = r.Sucursal;
                    ws.Cell(row, 2).Value = r.ProductoCodigo;
                    ws.Cell(row, 3).Value = r.DescripcionSap;
                    ws.Cell(row, 4).Value = r.Lote;

                    if (r.FechaProduccion.HasValue)
                    {
                        ws.Cell(row, 5).Value = r.FechaProduccion.Value;
                        ws.Cell(row, 5).Style.DateFormat.Format = "dd/MM/yyyy";

                        if (r.EsProduccionHoy)
                        {
                            ws.Cell(row, 5).Style.Fill.BackgroundColor = XLColor.DarkRed;
                            ws.Cell(row, 5).Style.Font.FontColor = XLColor.White;
                            ws.Cell(row, 5).Style.Font.Bold = true;
                        }
                    }

                    ws.Cell(row, 6).Value = r.KgLocal;
                    ws.Cell(row, 7).Value = r.CantidadSap;
                    ws.Cell(row, 8).Value = r.ComprometidoSap;
                    ws.Cell(row, 9).Value = r.DisponibleSap;
                    ws.Cell(row, 10).Value = r.DiferenciaKg;
                    ws.Cell(row, 11).Value = r.Estatus;

                    if (r.Estatus == "OK")
                    {
                        ws.Cell(row, 11).Style.Fill.BackgroundColor = XLColor.LightGreen;
                    }
                    else
                    {
                        ws.Cell(row, 11).Style.Fill.BackgroundColor = XLColor.LightPink;
                    }
                }

                ws.Columns().AdjustToContents();

                ws.Column(6).Style.NumberFormat.Format = "#,##0.00";
                ws.Column(7).Style.NumberFormat.Format = "#,##0.00";
                ws.Column(8).Style.NumberFormat.Format = "#,##0.00";
                ws.Column(9).Style.NumberFormat.Format = "#,##0.00";
                ws.Column(10).Style.NumberFormat.Format = "#,##0.00";

                ws.SheetView.FreezeRows(1);
                ws.RangeUsed()?.SetAutoFilter();

                using var ms = new MemoryStream();
                wb.SaveAs(ms);
                ms.Position = 0;

                var fileName = $"ConciliacionInventario_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";

                return File(
                    ms.ToArray(),
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    fileName
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error en ConciliacionInventarioExcel");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al generar Excel de conciliación.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }



















        // ========================= PESO LOTE / AUDITORIA =========================

        [HttpGet("AuditoriaPesoManual")]
        public IActionResult AuditoriaPesoManual()
        {
            return View("~/Views/ProcesosCG/AuditoriaPesoManual.cshtml");
        }

        [HttpGet("PesoLote")]
        public async Task<IActionResult> PesoLote([FromQuery] PesoLoteFiltroVm model)
        {
            var cs = _configuration.GetConnectionString("CadenaMeatTIF");

            var hoy = DateTime.Today;
            model.Desde ??= hoy.AddDays(-1);
            model.Hasta ??= hoy;

            var desde = model.Desde.Value.Date;
            var hastaExclusivo = model.Hasta.Value.Date.AddDays(1);

            var tipo = (model.TipoPeso ?? "").Trim().ToUpper();
            if (tipo != "MANUAL" && tipo != "AUTOMATICO") tipo = "";

            using var cn = new SqlConnection(cs);

            // ✅ UNA SOLA consulta a la vista con tabla temporal
            const string sqlTodo = @"
SELECT *
INTO #TempPesoLote
FROM dbo.vw_PesoLote_Encabezado
WHERE FechaProduccionMin >= @Desde
  AND FechaProduccionMin <  @Hasta
  AND ( @Tipo = '' OR Tipo = @Tipo );

SELECT DISTINCT
    CAST(LoteId AS varchar(20)) + '|' + ISNULL(NombreLote, '') AS KeyText
FROM #TempPesoLote
ORDER BY KeyText;

SELECT *
FROM #TempPesoLote
ORDER BY LoteId, Desde;

DROP TABLE #TempPesoLote;";

            using var multi = await cn.QueryMultipleAsync(
     new CommandDefinition(
         sqlTodo,
         new
         {
             Desde = desde,
             Hasta = hastaExclusivo,
             Tipo = tipo
         },
         commandTimeout: 120
     )
 );

            var lotesRaw = (await multi.ReadAsync<string>()).ToList();
            var rows = (await multi.ReadAsync<PesoLoteEncRow>()).ToList();

            model.Lotes = lotesRaw
                .Select(x =>
                {
                    var parts = (x ?? "").Split('|');
                    var nom = parts.Length > 1 ? parts[1] : "";
                    return string.IsNullOrWhiteSpace(nom) ? "-" : nom.Trim();
                })
                .ToList();

            var ids = (model.LotesSeleccionados ?? new List<int>()).Distinct().ToList();

            model.Resultados = ids.Count == 0
                ? rows
                : rows.Where(r => ids.Contains(r.LoteId)).ToList();

            return View("~/Views/ProcesosCG/AuditoriaPesoManual.cshtml", model);
        }



        [HttpGet("PesoLoteDetalleApi")]
        public async Task<IActionResult> PesoLoteDetalleApi(int loteId, DateTime desde, DateTime hasta)
        {
            var cs = _configuration.GetConnectionString("CadenaMeatTIF");

            const string sql = @"
SELECT *
FROM dbo.vw_PesoLote_Detallado
WHERE LoteId = @LoteId
  AND (
        (FechaSolicitud IS NOT NULL AND FechaSolicitud >= @Desde AND FechaSolicitud <= @Hasta)
        OR
        (FechaSolicitud IS NULL AND FechaProduccion >= @Desde AND FechaProduccion <= @Hasta)
      )
ORDER BY FechaProduccion, FechaSolicitud;";

            using var cn = new SqlConnection(cs);
            var rows = await cn.QueryAsync(sql, new { LoteId = loteId, Desde = desde, Hasta = hasta });

            return Json(new { ok = true, rows });
        }

        [HttpGet("PesoLoteExcel")]
        public async Task<IActionResult> PesoLoteExcel(DateTime? desde, DateTime? hasta, int? loteId)
        {
            var cs = _configuration.GetConnectionString("CadenaMeatTIF");

            var hoy = DateTime.Today;
            desde ??= hoy.AddDays(-1);
            hasta ??= hoy;

            var d1 = desde.Value.Date;
            var d2 = hasta.Value.Date.AddDays(1);

            const string sqlEnc = @"
SELECT *
FROM dbo.vw_PesoLote_Encabezado
WHERE (@LoteId IS NULL OR LoteId = @LoteId)
  AND FechaProduccionMin >= @Desde
  AND FechaProduccionMin <  @Hasta
ORDER BY LoteId, Desde;";

            using var cn = new SqlConnection(cs);
            var rows = (await cn.QueryAsync<PesoLoteEncRow>(sqlEnc, new { LoteId = loteId, Desde = d1, Hasta = d2 })).ToList();

            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Encabezado");

            ws.Cell(1, 1).Value = "LoteId";
            ws.Cell(1, 2).Value = "NombreLote";
            ws.Cell(1, 3).Value = "Tipo";
            ws.Cell(1, 4).Value = "Desde";
            ws.Cell(1, 5).Value = "Hasta";
            ws.Cell(1, 6).Value = "Proceso";
            ws.Cell(1, 7).Value = "Solicitante";
            ws.Cell(1, 8).Value = "Autoriza";
            ws.Cell(1, 9).Value = "Estacion";
            ws.Cell(1, 10).Value = "Accion";

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                ws.Cell(i + 2, 1).Value = r.LoteId;
                ws.Cell(i + 2, 2).Value = r.NombreLote;
                ws.Cell(i + 2, 3).Value = r.Tipo;
                ws.Cell(i + 2, 4).Value = r.Desde;
                ws.Cell(i + 2, 5).Value = r.Hasta;
                ws.Cell(i + 2, 6).Value = r.Proceso;
                ws.Cell(i + 2, 7).Value = r.Solicitante;
                ws.Cell(i + 2, 8).Value = r.Autoriza;
                ws.Cell(i + 2, 9).Value = r.Estacion;
                ws.Cell(i + 2, 10).Value = r.Accion;
            }

            ws.Columns().AdjustToContents();

            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            ms.Position = 0;

            var fileName = $"PesoLote_Encabezado_{d1:yyyyMMdd}_{hasta.Value:yyyyMMdd}.xlsx";
            return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
        }

        [HttpGet("PesoLoteDetalleExcel")]
        public async Task<IActionResult> PesoLoteDetalleExcel(int loteId, DateTime desde, DateTime hasta)
        {
            var cs = _configuration.GetConnectionString("CadenaMeatTIF");

            const string sql = @"
SELECT *
FROM dbo.vw_PesoLote_Detallado
WHERE LoteId = @LoteId
  AND (
        (FechaSolicitud IS NOT NULL AND FechaSolicitud >= @Desde AND FechaSolicitud <= @Hasta)
        OR
        (FechaSolicitud IS NULL AND FechaProduccion >= @Desde AND FechaProduccion <= @Hasta)
      )
ORDER BY FechaProduccion, FechaSolicitud;";

            using var cn = new SqlConnection(cs);
            var rows = (await cn.QueryAsync<PesoLoteDetRow>(sql, new { LoteId = loteId, Desde = desde, Hasta = hasta })).ToList();

            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Detalle");

            ws.Cell(1, 1).Value = "ProduccionId";
            ws.Cell(1, 2).Value = "Articulo";
            ws.Cell(1, 3).Value = "NombreArticulo";
            ws.Cell(1, 4).Value = "TipoPeso";
            ws.Cell(1, 5).Value = "FechaProduccion";
            ws.Cell(1, 6).Value = "FechaSolicitud";
            ws.Cell(1, 7).Value = "Solicitante";
            ws.Cell(1, 8).Value = "Autoriza";
            ws.Cell(1, 9).Value = "Estacion";
            ws.Cell(1, 10).Value = "Accion";
            ws.Cell(1, 11).Value = "ValorAnterior";
            ws.Cell(1, 12).Value = "ValorActual";

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                ws.Cell(i + 2, 1).Value = r.ProduccionId;
                ws.Cell(i + 2, 2).Value = r.Articulo;
                ws.Cell(i + 2, 3).Value = r.NombreArticulo;
                ws.Cell(i + 2, 4).Value = r.TipoPeso;
                ws.Cell(i + 2, 5).Value = r.FechaProduccion;
                ws.Cell(i + 2, 6).Value = r.FechaSolicitud;
                ws.Cell(i + 2, 7).Value = r.Solicitante;
                ws.Cell(i + 2, 8).Value = r.Autoriza;
                ws.Cell(i + 2, 9).Value = r.Estacion;
                ws.Cell(i + 2, 10).Value = r.Accion;
                ws.Cell(i + 2, 11).Value = r.ValorAnterior;
                ws.Cell(i + 2, 12).Value = r.ValorActual;
            }

            ws.Columns().AdjustToContents();

            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            ms.Position = 0;

            var fileName = $"PesoLote_Detalle_Lote{loteId}_{desde:yyyyMMdd}_{hasta:yyyyMMdd}.xlsx";
            return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
        }



        private sealed class ReimpresionAuditoriaInsertVM
        {
            public Guid OperacionId { get; set; }
            public string Usuario { get; set; } = "";
            public string Planta { get; set; } = "";
            public string PrinterName { get; set; } = "";
            public string CodigoEtiqueta { get; set; } = "";
            public int? ProduccionId { get; set; }
            public int CantidadSolicitada { get; set; }
            public int CantidadImpresa { get; set; }
            public string ClaveReporte { get; set; } = "";
            public int TipoImpresion { get; set; }
            public string EmpresaEysId { get; set; } = "";
            public bool Exitoso { get; set; }
            public string Mensaje { get; set; } = "";
            public string Ip { get; set; } = "";
            public string UserAgent { get; set; } = "";
            public string DatosSolicitud { get; set; } = "";
        }

        private sealed class ReimpresionAuditoriaRowVM
        {
            public long AuditoriaId { get; set; }
            public Guid OperacionId { get; set; }
            public DateTime FechaHora { get; set; }
            public string Usuario { get; set; } = "";
            public string Planta { get; set; } = "";
            public string PrinterName { get; set; } = "";
            public string CodigoEtiqueta { get; set; } = "";
            public int? ProduccionId { get; set; }
            public int CantidadSolicitada { get; set; }
            public int CantidadImpresa { get; set; }
            public string ClaveReporte { get; set; } = "";
            public int? TipoImpresion { get; set; }
            public string EmpresaEysId { get; set; } = "";
            public bool Exitoso { get; set; }
            public string Mensaje { get; set; } = "";
            public string Ip { get; set; } = "";
            public string UserAgent { get; set; } = "";
            public string DatosSolicitud { get; set; } = "";
        }

        private sealed class ReimpresionAuditoriaResumenVM
        {
            public long Total { get; set; }
            public long Exitosos { get; set; }
            public long Fallidos { get; set; }
            public long CantidadSolicitada { get; set; }
            public long CantidadImpresa { get; set; }
            public int Usuarios { get; set; }
        }

        // ========================= REIMPRESION ETIQUETAS =========================

        public sealed class ReimpresionConFechasItemVM
        {
            public string CodigoEtiqueta { get; set; } = "";
            public int Cantidad { get; set; } = 1;
            public string ClaveReporte { get; set; } = "";
        }

        public sealed class ReimpresionConFechasRequestVM
        {
            public string Source { get; set; } = "P1";
            public string PrinterName { get; set; } = "";
            public string ClaveReporte { get; set; } = "";
            public string EmpresaEysId { get; set; } = "CARNG";
            public int TipoImpresion { get; set; } = 3;

            public bool UsarFechasManuales { get; set; }
            public DateTime? FechaSacrificio { get; set; }
            public DateTime? FechaProduccion { get; set; }
            public DateTime? FechaCaducidad { get; set; }

            public List<ReimpresionConFechasItemVM> Items { get; set; } = new();
        }

        /*
         * Evita que dos usuarios pisen temporalmente las fechas
         * del mismo ProduccionId mientras PrintRest está leyendo el reporte.
         */
        private static readonly ConcurrentDictionary<string, SemaphoreSlim>
            ReimpresionFechaGates = new(StringComparer.OrdinalIgnoreCase);


        [HttpGet("Reimpresion")]
        public IActionResult Reimpresion(string source = "TIF")
        {
            source = NormalizeSource(source);

            var vm = new RVM.ReimpresionEtiquetaVM
            {
                Source = source,
                PrinterName = DefaultPrinterForSource(source),
                ClaveReporte = "3",
                EmpresaEysId = "CARNG",
                TipoImpresion = 3
            };

            return View("~/Views/ProcesosCG/Reimpresion.cshtml", vm);
        }

        // ✅ GET /ProcesosCG/InstalledPrinters?source=P1  ó  ?source=TIF
        [HttpGet("InstalledPrinters")]
        public async Task<IActionResult> InstalledPrinters(string source = "P1")
        {
            source = NormalizeSource(source);

            _logger.LogInformation(">>> HIT InstalledPrinters. User={User} source={Source}", User?.Identity?.Name, source);
            Response.Headers["X-ENDPOINT-HIT"] = "InstalledPrinters";

            try
            {
                // ✅ URL por planta
                var baseUrl = GetPrintBaseUrl(source);

                // Nota: según tu cliente, puede regresar List<string> / IEnumerable<string> / string[]
                var printersRaw = await _print.InstalledPrintersAsync(baseUrl);

                // Normaliza a lista para evitar temas de tipo
                var printers = printersRaw?.ToList() ?? new List<string>();

                // ✅ Filtrado por planta (si allow está vacío, regresa todas)
                var filtered = FilterPrintersBySource(printers, source);

                return Ok(new { ok = true, source, printers = filtered });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "InstalledPrinters ERROR");
                return StatusCode(500, new { ok = false, msg = ex.Message });
            }
        }

        [HttpPost("Imprimir")]
        [Produces("application/json")]
        public async Task<IActionResult> ReimpresionImprimir(
            [FromBody] ReimpresionConFechasRequestVM req)
        {
            _logger.LogInformation(
                ">>> HIT Imprimir. User={User}",
                User?.Identity?.Name);

            Response.Headers["X-ENDPOINT-HIT"] = "Imprimir";

            if (req is null)
                return BadRequest(new { ok = false, msg = "Request vacío" });

            req.Source = NormalizeSource(req.Source);

            if (req.TipoImpresion <= 0)
                req.TipoImpresion = 3;

            if (string.IsNullOrWhiteSpace(req.EmpresaEysId))
                req.EmpresaEysId = "CARNG";

            if (string.IsNullOrWhiteSpace(req.PrinterName))
                return BadRequest(new { ok = false, msg = "Selecciona impresora" });

            if (req.Items == null || req.Items.Count == 0)
                return BadRequest(new { ok = false, msg = "Agrega al menos una etiqueta" });

            if (req.UsarFechasManuales)
            {
                if (!req.FechaSacrificio.HasValue)
                    return BadRequest(new { ok = false, msg = "Captura Fecha de sacrificio." });

                if (!req.FechaProduccion.HasValue)
                    return BadRequest(new { ok = false, msg = "Captura Fecha de producción." });

                if (!req.FechaCaducidad.HasValue)
                    return BadRequest(new { ok = false, msg = "Captura Fecha de caducidad." });

                var fs = req.FechaSacrificio.Value.Date;
                var fp = req.FechaProduccion.Value.Date;
                var fc = req.FechaCaducidad.Value.Date;

                if (fs > fp)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "La Fecha de sacrificio no puede ser posterior a la Fecha de producción."
                    });
                }

                if (fc < fp)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "La Fecha de caducidad no puede ser anterior a la Fecha de producción."
                    });
                }

                req.FechaSacrificio = fs;
                req.FechaProduccion = fp;
                req.FechaCaducidad = fc;
            }

            var cs = GetMeatConnectionString(req.Source);

            if (string.IsNullOrWhiteSpace(cs))
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        msg =
                            $"No existe cadena de conexión para source={req.Source} " +
                            "(CadenaMeatP1/CadenaMeatTIF)"
                    });
            }

            var operacionId = Guid.NewGuid();
            var usuario = (User?.Identity?.Name ?? "SISTEMA").Trim();

            var ip =
                HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";

            var userAgent =
                Request.Headers["User-Agent"].ToString();

            if (userAgent.Length > 500)
                userAgent = userAgent[..500];

            var auditoria = new List<ReimpresionAuditoriaInsertVM>();
            var results = new List<RVM.ReimpresionRowResultVM>();

            try
            {
                var baseUrl = GetPrintBaseUrl(req.Source);

                const string sqlFindProduccion = @"
SELECT TOP 1 ProduccionId
FROM Produccion
WHERE CodigoEtiqueta = @CodigoEtiqueta
ORDER BY ProduccionId DESC;";

                using var cn = new SqlConnection(cs);
                await cn.OpenAsync();

                /*
                 * Limpieza preventiva.
                 * Si una ejecución anterior se interrumpió, el override
                 * caduca solo y aquí se elimina físicamente.
                 */
                await LimpiarOverridesFechasExpiradosAsync(cn);

                async Task<int?> ResolveProduccionIdAsync(string code)
                {
                    if (int.TryParse(code, out var prodId))
                        return prodId;

                    return await cn.ExecuteScalarAsync<int?>(
                        sqlFindProduccion,
                        new { CodigoEtiqueta = code },
                        commandTimeout: 60);
                }

                foreach (var it in req.Items)
                {
                    var code = (it.CodigoEtiqueta ?? "").Trim();
                    var qty = it.Cantidad <= 0 ? 0 : it.Cantidad;

                    var clave = (it.ClaveReporte ?? "").Trim();

                    if (string.IsNullOrWhiteSpace(clave))
                        clave = (req.ClaveReporte ?? "").Trim();

                    var auditRow = new ReimpresionAuditoriaInsertVM
                    {
                        OperacionId = operacionId,
                        Usuario = usuario,
                        Planta = req.Source,
                        PrinterName = req.PrinterName ?? "",
                        CodigoEtiqueta = code,
                        CantidadSolicitada = qty,
                        CantidadImpresa = 0,
                        ClaveReporte = clave,
                        TipoImpresion = req.TipoImpresion,
                        EmpresaEysId = req.EmpresaEysId ?? "",
                        Exitoso = false,
                        Ip = ip,
                        UserAgent = userAgent,
                        DatosSolicitud = JsonSerializer.Serialize(new
                        {
                            req.Source,
                            req.PrinterName,
                            req.TipoImpresion,
                            req.EmpresaEysId,
                            CodigoEtiqueta = code,
                            Cantidad = qty,
                            ClaveReporte = clave,
                            req.UsarFechasManuales,
                            FechaSacrificio = req.FechaSacrificio?.ToString("yyyy-MM-dd"),
                            FechaProduccion = req.FechaProduccion?.ToString("yyyy-MM-dd"),
                            FechaCaducidad = req.FechaCaducidad?.ToString("yyyy-MM-dd")
                        })
                    };

                    if (string.IsNullOrWhiteSpace(code) || qty <= 0)
                    {
                        const string msg =
                            "Código vacío o cantidad inválida";

                        auditRow.Mensaje = msg;
                        auditoria.Add(auditRow);

                        results.Add(new RVM.ReimpresionRowResultVM
                        {
                            CodigoEtiqueta = code,
                            Cantidad = it.Cantidad,
                            Ok = false,
                            Msg = msg
                        });

                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(clave))
                    {
                        const string msg =
                            "Selecciona Etiquetación (ColectorId)";

                        auditRow.Mensaje = msg;
                        auditoria.Add(auditRow);

                        results.Add(new RVM.ReimpresionRowResultVM
                        {
                            CodigoEtiqueta = code,
                            Cantidad = qty,
                            Ok = false,
                            Msg = msg
                        });

                        continue;
                    }

                    var produccionId =
                        await ResolveProduccionIdAsync(code);

                    auditRow.ProduccionId = produccionId;

                    if (produccionId == null)
                    {
                        var msg =
                            $"No se encontró ProduccionId para '{code}' " +
                            $"en source={req.Source}";

                        auditRow.Mensaje = msg;
                        auditoria.Add(auditRow);

                        results.Add(new RVM.ReimpresionRowResultVM
                        {
                            CodigoEtiqueta = code,
                            Cantidad = qty,
                            Ok = false,
                            Msg = msg
                        });

                        continue;
                    }

                    bool okAll = true;
                    string lastMsg = "";
                    int impresas = 0;

                    SemaphoreSlim? fechaGate = null;
                    var fechaGateKey =
                        $"{req.Source}:{produccionId.Value}";

                    try
                    {
                        /*
                         * Si son fechas manuales:
                         * 1) Bloqueamos ese ProduccionId.
                         * 2) Guardamos el override temporal.
                         * 3) PrintRest genera/imprime la etiqueta.
                         * 4) Eliminamos el override en finally.
                         */
                        /*
                         * Todas las impresiones del mismo ProduccionId pasan
                         * por el mismo gate para evitar que una impresión
                         * original borre el override de otra impresión manual.
                         */
                        fechaGate =
                            ReimpresionFechaGates.GetOrAdd(
                                fechaGateKey,
                                _ => new SemaphoreSlim(1, 1));

                        await fechaGate.WaitAsync();

                        if (req.UsarFechasManuales)
                        {
                            /*
                             * Guardamos el override ANTES de llamar a PrintRest.
                             * IMPORTANTE V2:
                             * NO se elimina al terminar PrintAsync.
                             * Se deja activo hasta Expira para permitir que
                             * PrintRest / DevExpress lo lea aunque procese la
                             * impresión de manera asíncrona.
                             */
                            await GuardarOverrideFechasImpresionAsync(
                                cn,
                                produccionId.Value,
                                req.FechaSacrificio!.Value,
                                req.FechaProduccion!.Value,
                                req.FechaCaducidad!.Value,
                                usuario,
                                operacionId);

                            var overrideOk =
                                await ValidarOverrideFechasImpresionAsync(
                                    cn,
                                    produccionId.Value,
                                    operacionId);

                            if (!overrideOk)
                            {
                                throw new InvalidOperationException(
                                    $"No se pudo confirmar el override de fechas para ProduccionId={produccionId.Value}.");
                            }

                            _logger.LogInformation(
                                "Override de fechas ACTIVO. Source={Source} ProduccionId={ProduccionId} Operacion={OperacionId} Sacrificio={Sacrificio:yyyy-MM-dd} Produccion={Produccion:yyyy-MM-dd} Caducidad={Caducidad:yyyy-MM-dd}",
                                req.Source,
                                produccionId.Value,
                                operacionId,
                                req.FechaSacrificio.Value,
                                req.FechaProduccion.Value,
                                req.FechaCaducidad.Value);
                        }
                        else
                        {
                            /*
                             * Fechas vacías = impresión ORIGINAL.
                             * Eliminamos cualquier override anterior de este
                             * ProduccionId antes de imprimir.
                             */
                            await EliminarOverridesFechasProduccionAsync(
                                cn,
                                produccionId.Value);

                            _logger.LogInformation(
                                "Impresión ORIGINAL. Override limpiado para Source={Source} ProduccionId={ProduccionId}",
                                req.Source,
                                produccionId.Value);
                        }

                        for (int i = 0; i < qty; i++)
                        {
                            var innerObj = new
                            {
                                TipoImpresion = req.TipoImpresion,
                                EmpresaEysId = req.EmpresaEysId,
                                IdBusqueda = produccionId.Value.ToString(),
                                ClaveReporte = clave,
                                PrinterName = req.PrinterName
                            };

                            var innerJson =
                                JsonSerializer.Serialize(innerObj);

                            var pr =
                                await _print.PrintAsync(
                                    baseUrl,
                                    innerJson);

                            lastMsg = pr?.Mensaje ?? "";

                            if (pr == null || pr.Estado != 0)
                            {
                                okAll = false;

                                if (string.IsNullOrWhiteSpace(lastMsg))
                                    lastMsg = "Error al imprimir";

                                break;
                            }

                            impresas++;
                        }
                    }
                    finally
                    {
                        /*
                         * V2:
                         * El override manual NO se elimina aquí.
                         *
                         * Motivo:
                         * PrintRest puede devolver respuesta antes de que
                         * DevExpress termine de consultar/generar el reporte.
                         * Si se borra inmediatamente, el reporte alcanza a leer
                         * las fechas originales.
                         *
                         * El registro expira automáticamente y se limpia en la
                         * siguiente ejecución por LimpiarOverridesFechasExpiradosAsync.
                         */
                        if (fechaGate != null)
                        {
                            fechaGate.Release();
                        }
                    }

                    auditRow.CantidadImpresa = impresas;
                    auditRow.Exitoso = okAll;
                    auditRow.Mensaje =
                        okAll ? "OK" : lastMsg;

                    auditoria.Add(auditRow);

                    results.Add(new RVM.ReimpresionRowResultVM
                    {
                        CodigoEtiqueta = code,
                        Cantidad = qty,
                        Ok = okAll,
                        Msg = okAll ? "OK" : lastMsg
                    });
                }

                await RegistrarAuditoriaReimpresionAsync(auditoria);

                return Ok(new
                {
                    ok = true,
                    operacionId,
                    auditoriaRegistrada = auditoria.Count > 0,
                    fechasManuales = req.UsarFechasManuales,
                    overridePersistenteMinutos = req.UsarFechasManuales ? 15 : 0,
                    fechaSacrificio = req.FechaSacrificio,
                    fechaProduccion = req.FechaProduccion,
                    fechaCaducidad = req.FechaCaducidad,
                    total = results.Count,
                    okCount = results.Count(x => x.Ok),
                    failCount = results.Count(x => !x.Ok),
                    rows = results
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Imprimir ERROR. Operacion={OperacionId}",
                    operacionId);

                if (auditoria.Count > 0)
                {
                    try
                    {
                        await RegistrarAuditoriaReimpresionAsync(auditoria);
                    }
                    catch (Exception auditEx)
                    {
                        _logger.LogWarning(
                            auditEx,
                            "No se pudo guardar auditoría parcial de reimpresión. Operacion={OperacionId}",
                            operacionId);
                    }
                }

                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        operacionId,
                        msg = ex.GetBaseException().Message
                    });
            }
        }


        private static async Task LimpiarOverridesFechasExpiradosAsync(
            SqlConnection cn)
        {
            const string sql = @"
IF OBJECT_ID('dbo.EtiquetaImpresionFechaOverride', 'U') IS NOT NULL
BEGIN
    DELETE FROM dbo.EtiquetaImpresionFechaOverride
    WHERE Expira <= SYSDATETIME();
END;";

            await cn.ExecuteAsync(
                sql,
                commandTimeout: 30);
        }


        private static async Task GuardarOverrideFechasImpresionAsync(
            SqlConnection cn,
            int produccionId,
            DateTime fechaSacrificio,
            DateTime fechaProduccion,
            DateTime fechaCaducidad,
            string usuario,
            Guid operacionId)
        {
            const string sql = @"
IF OBJECT_ID('dbo.EtiquetaImpresionFechaOverride', 'U') IS NULL
BEGIN
    THROW 51000,
          'Falta dbo.EtiquetaImpresionFechaOverride. Ejecuta el SQL de instalación en la base Meat de esta planta.',
          1;
END;

UPDATE dbo.EtiquetaImpresionFechaOverride
SET
    FechaSacrificio = @FechaSacrificio,
    FechaProduccion = @FechaProduccion,
    FechaCaducidad = @FechaCaducidad,
    Usuario = @Usuario,
    OperacionId = @OperacionId,
    FechaHora = SYSDATETIME(),
    Expira = DATEADD(MINUTE, 15, SYSDATETIME())
WHERE ProduccionId = @ProduccionId;

IF @@ROWCOUNT = 0
BEGIN
    INSERT INTO dbo.EtiquetaImpresionFechaOverride
    (
        ProduccionId,
        FechaSacrificio,
        FechaProduccion,
        FechaCaducidad,
        Usuario,
        OperacionId,
        FechaHora,
        Expira
    )
    VALUES
    (
        @ProduccionId,
        @FechaSacrificio,
        @FechaProduccion,
        @FechaCaducidad,
        @Usuario,
        @OperacionId,
        SYSDATETIME(),
        DATEADD(MINUTE, 15, SYSDATETIME())
    );
END;";

            await cn.ExecuteAsync(
                sql,
                new
                {
                    ProduccionId = produccionId,
                    FechaSacrificio = fechaSacrificio.Date,
                    FechaProduccion = fechaProduccion.Date,
                    FechaCaducidad = fechaCaducidad.Date,
                    Usuario = usuario ?? "",
                    OperacionId = operacionId
                },
                commandTimeout: 30);
        }


        private static async Task<bool> ValidarOverrideFechasImpresionAsync(
            SqlConnection cn,
            int produccionId,
            Guid operacionId)
        {
            const string sql = @"
SELECT COUNT_BIG(1)
FROM dbo.EtiquetaImpresionFechaOverride
WHERE ProduccionId = @ProduccionId
  AND OperacionId = @OperacionId
  AND Expira > SYSDATETIME();";

            var count = await cn.ExecuteScalarAsync<long>(
                sql,
                new
                {
                    ProduccionId = produccionId,
                    OperacionId = operacionId
                },
                commandTimeout: 30);

            return count > 0;
        }


        private static async Task EliminarOverridesFechasProduccionAsync(
            SqlConnection cn,
            int produccionId)
        {
            const string sql = @"
IF OBJECT_ID('dbo.EtiquetaImpresionFechaOverride', 'U') IS NOT NULL
BEGIN
    DELETE FROM dbo.EtiquetaImpresionFechaOverride
    WHERE ProduccionId = @ProduccionId;
END;";

            await cn.ExecuteAsync(
                sql,
                new
                {
                    ProduccionId = produccionId
                },
                commandTimeout: 30);
        }


        private async Task RegistrarAuditoriaReimpresionAsync(
            IReadOnlyCollection<ReimpresionAuditoriaInsertVM> rows)
        {
            if (rows == null || rows.Count == 0)
                return;

            var cs =
                _configuration.GetConnectionString(
                    "DefaultConnection");

            if (string.IsNullOrWhiteSpace(cs))
            {
                _logger.LogWarning(
                    "No se registró auditoría de reimpresión: falta DefaultConnection.");

                return;
            }

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();

            var existe = await cn.ExecuteScalarAsync<int>(@"
SELECT CASE
    WHEN OBJECT_ID('dbo.ReimpresionEtiquetaAuditoria', 'U') IS NULL
    THEN 0
    ELSE 1
END;",
                commandTimeout: 30);

            if (existe == 0)
            {
                _logger.LogWarning(
                    "No se registró auditoría de reimpresión porque dbo.ReimpresionEtiquetaAuditoria no existe.");

                return;
            }

            const string sql = @"
INSERT INTO dbo.ReimpresionEtiquetaAuditoria
(
    OperacionId,
    Usuario,
    Planta,
    PrinterName,
    CodigoEtiqueta,
    ProduccionId,
    CantidadSolicitada,
    CantidadImpresa,
    ClaveReporte,
    TipoImpresion,
    EmpresaEysId,
    Exitoso,
    Mensaje,
    Ip,
    UserAgent,
    DatosSolicitud
)
VALUES
(
    @OperacionId,
    @Usuario,
    @Planta,
    @PrinterName,
    @CodigoEtiqueta,
    @ProduccionId,
    @CantidadSolicitada,
    @CantidadImpresa,
    @ClaveReporte,
    @TipoImpresion,
    @EmpresaEysId,
    @Exitoso,
    @Mensaje,
    @Ip,
    @UserAgent,
    @DatosSolicitud
);";

            await cn.ExecuteAsync(
                sql,
                rows,
                commandTimeout: 60);
        }


        private async Task<(bool Disponible,
                      ReimpresionAuditoriaResumenVM Resumen,
                      List<ReimpresionAuditoriaRowVM> Rows)>
      ConsultarAuditoriaReimpresionAsync(
          DateTime? desde,
          DateTime? hasta,
          string planta,
          string usuario,
          string codigo,
          string impresora,
          string resultado,
          int top)
        {
            var cs = _configuration.GetConnectionString("DefaultConnection");

            if (string.IsNullOrWhiteSpace(cs))
            {
                return (
                    false,
                    new ReimpresionAuditoriaResumenVM(),
                    new List<ReimpresionAuditoriaRowVM>());
            }

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();

            var existe = await cn.ExecuteScalarAsync<int>(@"
SELECT CASE
    WHEN OBJECT_ID('dbo.ReimpresionEtiquetaAuditoria', 'U') IS NULL
    THEN 0
    ELSE 1
END;",
                commandTimeout: 30);

            if (existe == 0)
            {
                return (
                    false,
                    new ReimpresionAuditoriaResumenVM(),
                    new List<ReimpresionAuditoriaRowVM>());
            }

            planta = (planta ?? "").Trim().ToUpperInvariant();
            usuario = (usuario ?? "").Trim();
            codigo = (codigo ?? "").Trim();
            impresora = (impresora ?? "").Trim();
            resultado = (resultado ?? "").Trim().ToUpperInvariant();

            if (planta != "P1" && planta != "TIF")
                planta = "";

            bool? exitoso = resultado switch
            {
                "OK" => true,
                "ERROR" => false,
                _ => null
            };

            var desdeReal = desde?.Date;
            var hastaExclusivo = hasta?.Date.AddDays(1);

            var usuarioLike =
                string.IsNullOrWhiteSpace(usuario)
                    ? ""
                    : $"%{usuario}%";

            var codigoLike =
                string.IsNullOrWhiteSpace(codigo)
                    ? ""
                    : $"%{codigo}%";

            var impresoraLike =
                string.IsNullOrWhiteSpace(impresora)
                    ? ""
                    : $"%{impresora}%";

            top = Math.Clamp(top, 1, 100000);

            const string sql = @"
SET NOCOUNT ON;

IF OBJECT_ID('tempdb..#F') IS NOT NULL
    DROP TABLE #F;

SELECT
    a.AuditoriaId,
    a.OperacionId,
    a.FechaHora,
    a.Usuario,
    a.Planta,
    a.PrinterName,
    a.CodigoEtiqueta,
    a.ProduccionId,
    a.CantidadSolicitada,
    a.CantidadImpresa,
    a.ClaveReporte,
    a.TipoImpresion,
    a.EmpresaEysId,
    a.Exitoso,
    a.Mensaje,
    a.Ip,
    a.UserAgent,
    a.DatosSolicitud
INTO #F
FROM dbo.ReimpresionEtiquetaAuditoria a WITH (NOLOCK)
WHERE
    (@Desde IS NULL OR a.FechaHora >= @Desde)
    AND (@HastaExclusivo IS NULL OR a.FechaHora < @HastaExclusivo)
    AND (NULLIF(@Planta, '') IS NULL OR a.Planta = @Planta)
    AND (NULLIF(@Usuario, '') IS NULL OR ISNULL(a.Usuario, '') LIKE @Usuario)
    AND (NULLIF(@Codigo, '') IS NULL OR ISNULL(a.CodigoEtiqueta, '') LIKE @Codigo)
    AND (NULLIF(@Impresora, '') IS NULL OR ISNULL(a.PrinterName, '') LIKE @Impresora)
    AND (@Exitoso IS NULL OR a.Exitoso = @Exitoso);

SELECT
    Total = COUNT_BIG(1),

    Exitosos =
        ISNULL(
            SUM(
                CASE
                    WHEN Exitoso = 1
                    THEN CONVERT(bigint, 1)
                    ELSE CONVERT(bigint, 0)
                END
            ),
            0
        ),

    Fallidos =
        ISNULL(
            SUM(
                CASE
                    WHEN Exitoso = 0
                    THEN CONVERT(bigint, 1)
                    ELSE CONVERT(bigint, 0)
                END
            ),
            0
        ),

    CantidadSolicitada =
        ISNULL(
            SUM(
                CONVERT(
                    bigint,
                    ISNULL(CantidadSolicitada, 0)
                )
            ),
            0
        ),

    CantidadImpresa =
        ISNULL(
            SUM(
                CONVERT(
                    bigint,
                    ISNULL(CantidadImpresa, 0)
                )
            ),
            0
        ),

    Usuarios =
        COUNT(
            DISTINCT NULLIF(
                LTRIM(RTRIM(ISNULL(Usuario, ''))),
                ''
            )
        )
FROM #F;

SELECT TOP (@Top)
    AuditoriaId,
    OperacionId,
    FechaHora,
    Usuario,
    Planta,
    PrinterName,
    CodigoEtiqueta,
    ProduccionId,
    CantidadSolicitada,
    CantidadImpresa,
    ClaveReporte,
    TipoImpresion,
    EmpresaEysId,
    Exitoso,
    Mensaje,
    Ip,
    UserAgent,
    DatosSolicitud
FROM #F
ORDER BY
    FechaHora DESC,
    AuditoriaId DESC;

DROP TABLE #F;
";

            using var multi = await cn.QueryMultipleAsync(
                sql,
                new
                {
                    Desde = desdeReal,
                    HastaExclusivo = hastaExclusivo,
                    Planta = planta,
                    Usuario = usuarioLike,
                    Codigo = codigoLike,
                    Impresora = impresoraLike,
                    Exitoso = exitoso,
                    Top = top
                },
                commandTimeout: 120);

            var resumen =
                await multi.ReadFirstOrDefaultAsync<ReimpresionAuditoriaResumenVM>()
                ?? new ReimpresionAuditoriaResumenVM();

            var rows =
                (await multi.ReadAsync<ReimpresionAuditoriaRowVM>())
                .ToList();

            return (true, resumen, rows);
        }

        [HttpGet("AuditoriaReimpresiones")]
        [Produces("application/json")]
        public async Task<IActionResult> AuditoriaReimpresiones(
      DateTime? desde = null,
      DateTime? hasta = null,
      string planta = "",
      string usuario = "",
      string codigo = "",
      string impresora = "",
      string resultado = "",
      int top = 5000)
        {
            try
            {
                var cs = _configuration.GetConnectionString("DefaultConnection");

                await using var cnDebug = new SqlConnection(cs);
                await cnDebug.OpenAsync();

                var debug = await cnDebug.QueryFirstAsync(@"
SELECT
    Servidor = @@SERVERNAME,
    BaseDatos = DB_NAME(),
    TotalTabla = (
        SELECT COUNT(*)
        FROM dbo.ReimpresionEtiquetaAuditoria
    ),
    FechaMinima = (
        SELECT MIN(FechaHora)
        FROM dbo.ReimpresionEtiquetaAuditoria
    ),
    FechaMaxima = (
        SELECT MAX(FechaHora)
        FROM dbo.ReimpresionEtiquetaAuditoria
    );");

                var consulta =
                    await ConsultarAuditoriaReimpresionAsync(
                        desde,
                        hasta,
                        planta,
                        usuario,
                        codigo,
                        impresora,
                        resultado,
                        top);

                return Ok(new
                {
                    ok = true,

                    debug = new
                    {
                        servidor = debug.Servidor,
                        baseDatos = debug.BaseDatos,
                        totalTabla = debug.TotalTabla,
                        fechaMinima = debug.FechaMinima,
                        fechaMaxima = debug.FechaMaxima
                    },

                    filtros = new
                    {
                        desde,
                        hasta,
                        planta,
                        usuario,
                        codigo,
                        impresora,
                        resultado
                    },

                    auditoriaDisponible = consulta.Disponible,
                    resumen = consulta.Resumen,
                    mostrados = consulta.Rows.Count,
                    truncado =
                        consulta.Disponible &&
                        consulta.Rows.Count < consulta.Resumen.Total,
                    data = consulta.Rows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error consultando auditoría de reimpresiones.");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo consultar la auditoría de reimpresiones.",
                    error = ex.GetBaseException().Message
                });
            }
        }


        [HttpGet("AuditoriaReimpresionesExcel")]
        public async Task<IActionResult> AuditoriaReimpresionesExcel(
            DateTime? desde = null,
            DateTime? hasta = null,
            string planta = "",
            string usuario = "",
            string codigo = "",
            string impresora = "",
            string resultado = "")
        {
            try
            {
                const int maxExcel = 100000;

                var consulta =
                    await ConsultarAuditoriaReimpresionAsync(
                        desde,
                        hasta,
                        planta,
                        usuario,
                        codigo,
                        impresora,
                        resultado,
                        maxExcel);

                if (!consulta.Disponible)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg =
                            "La tabla dbo.ReimpresionEtiquetaAuditoria no existe. " +
                            "Ejecuta primero el SQL de instalación."
                    });
                }

                using var wb = new XLWorkbook();
                var ws = wb.Worksheets.Add("Reimpresiones");

                var headers = new[]
                {
                    "Fecha hora",
                    "Usuario",
                    "Planta",
                    "Impresora",
                    "Código etiqueta",
                    "ProduccionId",
                    "Cantidad solicitada",
                    "Cantidad impresa",
                    "Clave reporte",
                    "Tipo impresión",
                    "Empresa",
                    "Resultado",
                    "Mensaje",
                    "Operación ID",
                    "IP",
                    "User Agent",
                    "Solicitud JSON"
                };

                for (var c = 0; c < headers.Length; c++)
                    ws.Cell(1, c + 1).Value = headers[c];

                var r = 2;

                foreach (var row in consulta.Rows)
                {
                    ws.Cell(r, 1).Value = row.FechaHora;
                    ws.Cell(r, 2).Value = row.Usuario;
                    ws.Cell(r, 3).Value = row.Planta;
                    ws.Cell(r, 4).Value = row.PrinterName;
                    ws.Cell(r, 5).Value = row.CodigoEtiqueta;

                    if (row.ProduccionId.HasValue)
                        ws.Cell(r, 6).Value = row.ProduccionId.Value;

                    ws.Cell(r, 7).Value = row.CantidadSolicitada;
                    ws.Cell(r, 8).Value = row.CantidadImpresa;
                    ws.Cell(r, 9).Value = row.ClaveReporte;

                    if (row.TipoImpresion.HasValue)
                        ws.Cell(r, 10).Value = row.TipoImpresion.Value;

                    ws.Cell(r, 11).Value = row.EmpresaEysId;
                    ws.Cell(r, 12).Value = row.Exitoso ? "OK" : "ERROR";
                    ws.Cell(r, 13).Value = row.Mensaje;
                    ws.Cell(r, 14).Value = row.OperacionId.ToString();
                    ws.Cell(r, 15).Value = row.Ip;
                    ws.Cell(r, 16).Value = row.UserAgent;
                    ws.Cell(r, 17).Value = row.DatosSolicitud;
                    r++;
                }

                var header =
                    ws.Range(1, 1, 1, headers.Length);

                header.Style.Font.Bold = true;
                header.Style.Font.FontColor = XLColor.White;
                header.Style.Fill.BackgroundColor = XLColor.DarkRed;

                ws.SheetView.FreezeRows(1);
                ws.RangeUsed()?.SetAutoFilter();

                ws.Column(1).Style.DateFormat.Format =
                    "dd/MM/yyyy HH:mm:ss";

                ws.Columns(1, 16).AdjustToContents();

                ws.Column(4).Width =
                    Math.Min(ws.Column(4).Width, 35);

                ws.Column(5).Width =
                    Math.Min(ws.Column(5).Width, 35);

                ws.Column(13).Width = 55;
                ws.Column(16).Width = 65;
                ws.Column(17).Width = 70;

                ws.Columns(13, 13)
                    .Style.Alignment.WrapText = true;

                ws.Columns(16, 17)
                    .Style.Alignment.WrapText = true;

                using var ms = new MemoryStream();
                wb.SaveAs(ms);
                ms.Position = 0;

                var fileName =
                    $"Auditoria_Reimpresiones_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";

                return File(
                    ms.ToArray(),
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    fileName);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error generando Excel de auditoría de reimpresiones.");

                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        msg = "No se pudo generar el Excel de auditoría.",
                        error = ex.GetBaseException().Message
                    });
            }
        }


        // ✅ GET /ProcesosCG/Etiquetaciones?source=P1  ó  ?source=TIF
        [HttpGet("Etiquetaciones")]
        [Produces("application/json")]
        public async Task<IActionResult> Etiquetaciones(string source = "TIF")
        {
            try
            {
                source = NormalizeSource(source);

                var cs = GetMeatConnectionString(source);
                if (string.IsNullOrWhiteSpace(cs))
                    return StatusCode(500, new { ok = false, msg = "No existe connection string para source." });

                // ✅ Cambia el DB según planta
                // TIF  -> TIF_CommerciaNET
                // P1   -> CommerciaNET
                var db = (source == "TIF") ? "TIF_CommerciaNET" : "CommerciaNET";

                var sql = $@"
                     SELECT
                         ColectorId,
                         Nombre AS Etiquetacion,
                         DiasVida = TRY_CONVERT(
                             int,
                             NULLIF(
                                 LTRIM(RTRIM(CONVERT(nvarchar(50), Interface))),
                                 ''
                             )
                         )
                     FROM {db}.dbo.COLECTOR
                     WHERE SistemaId = 'eti'
                     ORDER BY Nombre;";

                using var cn = new SqlConnection(cs);
                var rows = (await cn.QueryAsync(sql)).ToList();

                return Ok(new { ok = true, source, rows });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Etiquetaciones ERROR");
                return StatusCode(500, new { ok = false, msg = ex.Message });
            }
        }


        // ========================= Helpers =========================

        private static string NormalizeSource(string source)
        {
            var s = (source ?? "P1").Trim().ToUpper();
            return (s == "TIF") ? "TIF" : "P1";
        }

        private string GetMeatConnectionString(string source)
        {
            var s = NormalizeSource(source);
            var key = (s == "TIF") ? "CadenaMeatTIF" : "CadenaMeatP1";
            return _configuration.GetConnectionString(key);
        }

        private static string DefaultPrinterForSource(string source)
        {
            var s = NormalizeSource(source);

            // ⚠️ Ajusta nombres reales
            return (s == "TIF") ? "ZD JAIME_TIF" : "ZD JAIME_P1";
        }

        private static List<string> FilterPrintersBySource(IEnumerable<string> printers, string source)
        {
            var s = NormalizeSource(source);

            // ⚠️ Agrega nombres EXACTOS como los regresa InstalledPrintersAsync
            // Si lo dejas vacío, NO filtra (regresa todas).
            var allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (s == "P1")
            {
                allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // "ZD JAIME_P1",
                    // "ZEBRA_P1_02",
                };
            }
            else // TIF
            {
                allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // "ZD JAIME_TIF",
                    // "ZEBRA_TIF_02",
                };
            }

            var list = (printers ?? Array.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p)
                .ToList();

            if (allow.Count == 0) return list;

            return list.Where(p => allow.Contains(p)).ToList();
        }

        private string GetPrintBaseUrl(string source)
        {
            var s = NormalizeSource(source);

            // appsettings.json recomendado:
            // "PrintRestService": {
            //   "BaseUrlP1":  "http://x.x.x.x/PrintRestService/PrintRestService.svc",
            //   "BaseUrlTIF": "http://10.1.1.2/PrintRestService/PrintRestService.svc"
            // }

            var urlP1 = _configuration["PrintRestService:BaseUrlP1"];
            var urlTif = _configuration["PrintRestService:BaseUrlTIF"];

            // fallback a BaseUrl (si solo existe uno)
            if (string.IsNullOrWhiteSpace(urlP1))
                urlP1 = _configuration["PrintRestService:BaseUrl"];

            if (string.IsNullOrWhiteSpace(urlTif))
                urlTif = _configuration["PrintRestService:BaseUrl"];

            return (s == "TIF") ? urlTif : urlP1;
        }


        [HttpGet("AutoSapStatus")]
        public IActionResult AutoSapStatus([FromQuery] string source = "P1")
        {
            // si piden ALL, regresamos ambos
            if ((source ?? "").Trim().ToUpper() == "ALL")
            {
                var all = _autoStore.GetAll();
                return Json(new { ok = true, all });
            }

            var s = _autoStore.Get(source);
            return Json(new { ok = true, enabled = s.Enabled, source = s.Source, intervalMs = s.IntervalMs });
        }

        [HttpPost("AutoSapSet")]
        public IActionResult AutoSapSet([FromForm] bool enabled, [FromForm] string source, [FromForm] int intervalMs)
        {
            var src = (source ?? "P1").Trim().ToUpper();

            if (src == "ALL")
            {
                _autoStore.Set(new AutoSapSettings { Enabled = enabled, Source = "P1", IntervalMs = intervalMs });
                _autoStore.Set(new AutoSapSettings { Enabled = enabled, Source = "TIF", IntervalMs = intervalMs });

                return Json(new { ok = true, msg = enabled ? "Auto SAP activado (P1+TIF)" : "Auto SAP desactivado (P1+TIF)" });
            }

            _autoStore.Set(new AutoSapSettings
            {
                Enabled = enabled,
                Source = src == "TIF" ? "TIF" : "P1",
                IntervalMs = intervalMs <= 0 ? 5000 : intervalMs
            });

            return Json(new { ok = true, msg = enabled ? $"Auto SAP activado ({src})" : $"Auto SAP desactivado ({src})" });
        }


        [HttpPost("EnviarFacturaReserva")]
        public async Task<IActionResult> EnviarFacturaReserva([FromForm] string referencia, [FromForm] string source = "P1")
        {
            var sapEndpoint = "Invoices";

            try
            {
                _logger.LogInformation("Reserva: INICIO. Ref={Ref} Source={Source}", referencia, source);

                // 1) Construir JSON
                _logger.LogInformation("Reserva: construyendo JSON. Ref={Ref}", referencia);
                var json = await _data.BuildReserveInvoiceJsonAsync(referencia, source);

                if (string.IsNullOrWhiteSpace(json))
                    return BadRequest(new { ok = false, msg = "No se pudo construir el JSON de factura de reserva.", referencia });

                // 2) Extraer U_DocMeat / NumAtCard
                string? uDocMeat = null;
                string? numAtCard = null;

                try
                {
                    using var jd = JsonDocument.Parse(json);
                    var root = jd.RootElement;

                    if (root.TryGetProperty("U_DocMeat", out var p1) && p1.ValueKind == JsonValueKind.String)
                        uDocMeat = p1.GetString();

                    if (root.TryGetProperty("NumAtCard", out var p2) && p2.ValueKind == JsonValueKind.String)
                        numAtCard = p2.GetString();
                }
                catch (Exception exParse)
                {
                    _logger.LogWarning(exParse, "Reserva: no se pudo parsear JSON para U_DocMeat/NumAtCard. Ref={Ref}", referencia);
                }

                _logger.LogInformation("Reserva: U_DocMeat={U} NumAtCard={N} Ref={Ref}", uDocMeat, numAtCard, referencia);

                // 3) Anti-duplicado en SAP
                _logger.LogInformation("Reserva: buscando factura en SAP. Ref={Ref}", referencia);
                var (found, docEntryExist, docNumExist) = await BuscarFacturaEnSapAsync(uDocMeat ?? "", numAtCard ?? "");

                if (found)
                {
                    await UpsertEntregaSapLogAsync(referencia, source, true, "Factura de reserva ya existe en SAP.", docEntryExist, docNumExist);

                    return Ok(new
                    {
                        ok = true,
                        yaExiste = true,
                        msg = "Factura de reserva ya existe en SAP.",
                        referencia,
                        docEntry = docEntryExist,
                        docNum = docNumExist
                    });
                }

                // 4) POST a SAP
                _logger.LogInformation("Reserva: POST a SAP endpoint={Endpoint}. Ref={Ref}", sapEndpoint, referencia);
                var r = await _sap.PostJsonAsync(sapEndpoint, json);

                _logger.LogInformation("Reserva: respuesta SAP ok={Ok}. Ref={Ref}", r.ok, referencia);

                if (!r.ok)
                {
                    await UpsertEntregaSapLogAsync(referencia, source, false, r.error ?? "No se pudo enviar factura de reserva a SAP.");

                    return BadRequest(new
                    {
                        ok = false,
                        msg = "No se pudo enviar la Factura de Reserva a SAP.",
                        referencia,
                        error = r.error,
                        detalle = r.response
                    });
                }

                // 5) Parse DocEntry/DocNum
                int? docEntry = null;
                int? docNum = null;

                try
                {
                    using var doc = JsonDocument.Parse(r.response);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("DocEntry", out var a) && a.ValueKind == JsonValueKind.Number) docEntry = a.GetInt32();
                    if (root.TryGetProperty("DocNum", out var b) && b.ValueKind == JsonValueKind.Number) docNum = b.GetInt32();
                }
                catch (Exception exParseResp)
                {
                    _logger.LogWarning(exParseResp, "Reserva: no se pudo parsear respuesta SAP (DocEntry/DocNum). Ref={Ref} Resp={Resp}", referencia, r.response);
                }

                _logger.LogInformation("Reserva: guardando log OK. Ref={Ref} DocEntry={DocEntry} DocNum={DocNum}", referencia, docEntry, docNum);
                await UpsertEntregaSapLogAsync(referencia, source, true, "Factura de reserva enviada con éxito.", docEntry, docNum);

                return Ok(new
                {
                    ok = true,
                    yaExiste = false,
                    msg = "Factura de reserva enviada con éxito a SAP.",
                    referencia,
                    docEntry,
                    docNum
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Reserva: ERROR. Ref={Ref} Source={Source}", referencia, source);

                // intenta guardar log, pero que NO tape el error real si también falla el log
                try
                {
                    await UpsertEntregaSapLogAsync(referencia, source, false, ex.Message);
                }
                catch (Exception exLog)
                {
                    _logger.LogError(exLog, "Reserva: falló UpsertEntregaSapLogAsync. Ref={Ref}", referencia);
                }

                // DEBUG: regresa detalle
                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error interno al enviar factura de reserva.",
                    referencia,
                    error = ex.Message,
                    inner = ex.InnerException?.Message,
                    stack = ex.StackTrace
                });
            }
        }

        [HttpPost]
        public async Task<IActionResult> EnviarFacturaReservaKg([FromBody] ReservaKgVM vm)
        {
            if (vm == null || vm.Kg <= 0)
                return Json(new { ok = false, msg = "KG inválido" });

            try
            {
                // 1️⃣ Generar factura de reserva BASE (YA EXISTE EN TU SERVICE)
                var json = await _data.BuildReserveInvoiceJsonAsync(
                    vm.Referencia,
                    vm.Source
                );

                if (string.IsNullOrWhiteSpace(json) || json == "{}")
                    return Json(new { ok = false, msg = "No se pudo generar la factura base" });

                // 2️⃣ Parsear JSON
                var doc = JsonNode.Parse(json)?.AsObject();
                if (doc == null)
                    return Json(new { ok = false, msg = "JSON inválido" });

                var lines = doc["DocumentLines"]?.AsArray();
                if (lines == null || lines.Count == 0)
                    return Json(new { ok = false, msg = "Factura sin líneas" });

                // 3️⃣ Calcular KG disponibles
                decimal kgDisponible = 0m;
                foreach (var l in lines.OfType<JsonObject>())
                {
                    if (l["Quantity"] != null)
                        kgDisponible += l["Quantity"]!.GetValue<decimal>();
                }

                if (vm.Kg > kgDisponible)
                {
                    return Json(new
                    {
                        ok = false,
                        msg = $"KG excede el disponible ({kgDisponible:N2})"
                    });
                }

                // 4️⃣ Prorratear SOLO KG
                decimal restante = vm.Kg;

                foreach (var l in lines.OfType<JsonObject>())
                {
                    if (restante <= 0)
                    {
                        l["Quantity"] = 0;
                        continue;
                    }

                    var original = l["Quantity"]!.GetValue<decimal>();
                    var usar = Math.Min(original, restante);

                    l["Quantity"] = usar;
                    restante -= usar;
                }

                // 5️⃣ Comentarios de auditoría
                doc["Comments"] =
                    $"FACTURA DE RESERVA MANUAL POR KG\n" +
                    $"Referencia: {vm.Referencia}\n" +
                    $"KG: {vm.Kg:N2}\n" +
                    $"Usuario: {User.Identity?.Name}\n" +
                    $"Fecha: {DateTime.Now:dd/MM/yyyy HH:mm:ss}";

                // 6️⃣ Enviar a SAP (MISMO CLIENTE QUE YA USAS)
                var result = await _sap.PostJsonAsync(
                       "Invoices",
                       doc.ToJsonString()
                   );

                if (!result.ok)
                {
                    _logger.LogError(
                        "Error SAP Reserva Manual | Ref {ref} | {err}",
                        vm.Referencia,
                        result.error
                    );

                    return Json(new
                    {
                        ok = false,
                        msg = "Error al enviar factura de reserva manual",
                        error = result.error,
                        response = result.response
                    });
                }

                return Json(new
                {
                    ok = true,
                    msg = "Factura de reserva MANUAL enviada correctamente"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error Reserva Manual KG");
                return Json(new { ok = false, msg = ex.Message });
            }
        }



        [HttpGet("GetReservaManualLines")]
        public async Task<IActionResult> GetReservaManualLines(string referencia, string source)
        {
            // 🔥 USAS LA ENTREGA ORIGINAL, NO SAP
            var json = await _data.BuildJsonAsync(referencia, source);

            if (string.IsNullOrWhiteSpace(json))
                return Ok(Array.Empty<object>());

            var obj = JsonNode.Parse(json) as JsonObject;
            var lines = obj?["DocumentLines"] as JsonArray;

            if (lines == null)
                return Ok(Array.Empty<object>());

            var result = lines.Select(l => new
            {
                ItemCode = l!["ItemCode"]!.GetValue<string>(),
                BaseLine = l["LineNum"]?.GetValue<int>() ?? 0,
                QuantityOriginal = l["Quantity"]!.GetValue<decimal>(),
                Quantity = 0m   // 👈 el usuario solo toca esto
            });

            return Ok(result);
        }


        [HttpGet("GetEntregaLines")]
        [RevisarPermiso("ENTREGAS_SAP", "ESCRIBIR")]
        public async Task<IActionResult> GetEntregaLines(string referencia, string source)
        {
            // 🔥 USAR ENTREGA JSON (NO SAP)
            var json = await _data.BuildJsonAsync(referencia, source);

            if (string.IsNullOrWhiteSpace(json))
                return Ok(Array.Empty<object>());

            var root = JsonNode.Parse(json) as JsonObject;
            var lines = root?["DocumentLines"] as JsonArray;

            if (lines == null || lines.Count == 0)
                return Ok(Array.Empty<object>());

            var result = lines.Select(l => new
            {
                baseLine = l!["BaseLine"]?.GetValue<int>()
                           ?? l["LineNum"]?.GetValue<int>()
                           ?? 0,

                itemCode = l["ItemCode"]!.GetValue<string>(),

                openQuantity = l["Quantity"]!.GetValue<decimal>()
            });

            return Ok(result);
        }


        [HttpPost("EnviarFacturaReservaManual")]
        public async Task<IActionResult> EnviarFacturaReservaManual(
            [FromBody] ReservaManualRequest req)
        {
            var json = await _data.BuildReserveInvoiceJsonManualAsync(
                    req.Referencia,
                    req.Source,
                    req.Lineas);

            var login = await _sap.EnsureLoginAsync();
            if (!login.ok)
                return StatusCode(500, login.error);

            var resp = await _sap.PostJsonAsync("/Invoices", json);
            if (!resp.ok)
                return StatusCode(500, resp.error);

            return Ok(resp.response);
        }





        // =========================================================
        // AUTOCOMPLETAR INVENTARIO SAP Y ENVIAR ENTREGA
        // =========================================================

        /// <summary>
        /// Devuelve los permisos del módulo independiente AUTOCOMPLETAR_SAP.
        /// LEER controla visibilidad, ESCRIBIR ejecuta el autocompletado y
        /// ELIMINAR queda disponible para una futura anulación controlada.
        /// </summary>
        [HttpGet("ObtenerPermisosAutocompletarSap")]
        public async Task<IActionResult> ObtenerPermisosAutocompletarSap()
        {
            var login = (User?.Identity?.Name ?? "").Trim();

            if (string.IsNullOrWhiteSpace(login))
            {
                return Json(new
                {
                    puedeLeer = false,
                    puedeEscribir = false,
                    puedeEliminar = false
                });
            }

            var (puedeLeer, puedeEscribir, puedeEliminar) =
                await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, login, "AUTOCOMPLETAR_SAP");

            return Json(new
            {
                puedeLeer = puedeLeer,
                puedeEscribir = puedeEscribir,
                puedeEliminar = puedeEliminar
            });
        }


        /// <summary>
        /// Genera una vista previa del JSON exacto que se enviaría a
        /// PurchaseDeliveryNotes para cubrir los faltantes de la entrega.
        /// Este endpoint NO crea documentos ni modifica información en SAP.
        /// </summary>
        [HttpGet("AutocompletarSapJson")]
        [Produces("application/json")]
        [RevisarPermiso("AUTOCOMPLETAR_SAP", "LEER")]
        public async Task<IActionResult> AutocompletarSapJson(
            [FromQuery] string referencia,
            [FromQuery] string source = "P1")
        {
            try
            {
                if (string.IsNullOrWhiteSpace(referencia))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "La referencia es obligatoria."
                    });
                }

                referencia = referencia.Trim();
                source = NormalizeSource(source);

                // 1) Reconstruir la entrega en el servidor.
                var jsonEntrega = await _data.BuildJsonAsync(
                    referencia,
                    source);

                if (string.IsNullOrWhiteSpace(jsonEntrega) ||
                    jsonEntrega.Trim() == "{}")
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "No se pudo construir el JSON de la entrega."
                    });
                }

                // 2) Recalcular los faltantes reales contra SAP.
                var trazabilidad =
                    await ValidarTrazabilidadDesdeJsonAsync(
                        jsonEntrega,
                        source)
                    ?? new List<TrazabilidadSapVM>();

                var faltantes = trazabilidad
                    .Where(x =>
                        x.KgFaltantes > 0.01m &&
                        !string.IsNullOrWhiteSpace(x.Articulo) &&
                        !string.IsNullOrWhiteSpace(x.Almacen) &&
                        !string.IsNullOrWhiteSpace(x.Lote) &&
                        x.Lote != "-")
                    .GroupBy(x => new
                    {
                        Articulo = NormalizeKey(x.Articulo),
                        Almacen = NormalizeKey(x.Almacen),
                        Lote = NormalizeKey(x.Lote)
                    })
                    .Select(g => new AutocompletarSapLinea
                    {
                        Articulo = g.First().Articulo.Trim(),
                        Almacen = g.First().Almacen.Trim(),
                        Lote = g.First().Lote.Trim(),
                        Kg = decimal.Round(
                            g.Sum(x => x.KgFaltantes),
                            3,
                            MidpointRounding.AwayFromZero)
                    })
                    .Where(x => x.Kg > 0.01m)
                    .OrderBy(x => x.Articulo)
                    .ThenBy(x => x.Almacen)
                    .ThenBy(x => x.Lote)
                    .ToList();

                // No se permite generar una vista previa con datos incompletos,
                // porque tampoco sería seguro enviar esa entrada a SAP.
                var erroresSinLinea = trazabilidad
                    .Where(x =>
                        x.Estatus == "JSON SIN LOTES" ||
                        x.Estatus == "JSON VACÍO" ||
                        x.Estatus == "SIN DETALLE DE TRAZABILIDAD" ||
                        (x.KgFaltantes > 0.01m &&
                         (string.IsNullOrWhiteSpace(x.Articulo) ||
                          string.IsNullOrWhiteSpace(x.Almacen) ||
                          string.IsNullOrWhiteSpace(x.Lote) ||
                          x.Lote == "-")))
                    .ToList();

                if (erroresSinLinea.Count > 0)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg =
                            "Existen partidas incompletas. No es seguro " +
                            "generar el JSON automático.",
                        detalle = erroresSinLinea
                    });
                }

                if (faltantes.Count == 0)
                {
                    return NotFound(new
                    {
                        ok = false,
                        msg =
                            "No existen kilos faltantes para generar " +
                            "una entrada automática.",
                        referencia,
                        source
                    });
                }

                var kgTotal = faltantes.Sum(x => x.Kg);

                var maxKg = _configuration.GetValue<decimal?>(
                    "AutocompletarSap:MaxKgPorOperacion") ?? 100000m;

                if (kgTotal > maxKg)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg =
                            $"Los {kgTotal} KG faltantes superan " +
                            $"el máximo permitido de {maxKg} KG."
                    });
                }

                // 3) Leer exactamente la misma configuración del envío real.
                var precio = _configuration.GetValue<decimal?>(
                    "AutocompletarSap:Precio") ?? 0.01m;

                if (precio <= 0)
                    precio = 0.01m;

                var cardCode =
                    _configuration[
                        $"AutocompletarSap:CardCode{source}"] ??
                    _configuration[
                        "AutocompletarSap:CardCode"] ??
                    "P000092";

                var endpoint =
                    _configuration[
                        "AutocompletarSap:EndpointEntrada"] ??
                    "PurchaseDeliveryNotes";

                // 4) Generar los mismos identificadores antiduplicado.
                var firma = CrearFirmaAutocompletar(
                    referencia,
                    source,
                    faltantes);

                var uDocMeatEntrada =
                    $"ACSP.{source}.{firma}";

                var numAtCardEntrada =
                    $"AUTO-{source}-{firma}";

                // 5) Construir exactamente el JSON del POST real.
                var json = ConstruirJsonEntradaAutocompletar(
                    referencia,
                    source,
                    cardCode,
                    precio,
                    uDocMeatEntrada,
                    numAtCardEntrada,
                    faltantes);

                // 6) Validar sintaxis y formatearlo para lectura humana.
                using var validacion = JsonDocument.Parse(json);

                var jsonFormateado = JsonSerializer.Serialize(
                    validacion.RootElement,
                    new JsonSerializerOptions
                    {
                        WriteIndented = true
                    });

                Response.Headers["X-Json-Valido"] = "true";
                Response.Headers["X-Sap-Endpoint"] = endpoint;
                Response.Headers["X-Kg-Totales"] =
                    kgTotal.ToString(
                        "0.000",
                        System.Globalization.CultureInfo.InvariantCulture);

                return Content(
                    jsonFormateado,
                    "application/json; charset=utf-8");
            }
            catch (JsonException ex)
            {
                return StatusCode(500, new
                {
                    ok = false,
                    msg =
                        "El JSON generado no tiene una estructura válida.",
                    error = ex.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error generando vista previa de Autocompletar SAP. " +
                    "Ref={Referencia} Source={Source}",
                    referencia,
                    source);

                return StatusCode(500, new
                {
                    ok = false,
                    msg =
                        "No se pudo generar la vista previa del JSON.",
                    error = ex.GetBaseException().Message
                });
            }
        }



        /// <summary>
        /// Completa únicamente los SKU/lotes faltantes, confirma que SAP ya
        /// reflejó los KG y después envía la entrega. Si SAP creó el documento
        /// pero falla una operación posterior —por ejemplo la bitácora local—,
        /// se vuelve a consultar SAP antes de responder error.
        /// </summary>
        [HttpPost("AutocompletarYEnviarEntregaSap")]
        [RevisarPermiso("AUTOCOMPLETAR_SAP", "ESCRIBIR")]
        public async Task<IActionResult> AutocompletarYEnviarEntregaSap(
            [FromBody] AutocompletarSapRequest request)
        {
            if (request == null ||
                string.IsNullOrWhiteSpace(request.Referencia))
            {
                return BadRequest(new
                {
                    ok = false,
                    fase = "VALIDACION_SOLICITUD",
                    msg = "La referencia de la entrega es obligatoria."
                });
            }

            var referencia = request.Referencia.Trim();
            var source = NormalizeSource(request.Source);
            var gateKey = $"{source}|{referencia}";
            var gate = AutocompletarSapGates.GetOrAdd(
                gateKey,
                _ => new SemaphoreSlim(1, 1));

            if (!await gate.WaitAsync(0))
            {
                return StatusCode(409, new
                {
                    ok = false,
                    fase = "BLOQUEO_CONCURRENCIA",
                    msg = "Esta entrega ya tiene un autocompletado en proceso."
                });
            }

            string faseActual = "INICIO";
            string jsonEntrega = "";
            string jsonEntrada = "";
            string? respuestaEntrada = null;
            string? respuestaEntrega = null;
            string uDocMeatEntrada = "";
            int? entradaDocEntry = null;
            int? entradaDocNum = null;
            int? entregaDocEntry = null;
            int? entregaDocNum = null;
            decimal kgAutocompletados = 0m;
            int lineasAutocompletadas = 0;
            bool entradaCreada = false;
            bool entradaYaExistia = false;

            try
            {
                faseActual = "CONSTRUIR_ENTREGA";

                jsonEntrega = await _data.BuildJsonAsync(
                    referencia,
                    source);

                if (string.IsNullOrWhiteSpace(jsonEntrega) ||
                    jsonEntrega.Trim() == "{}")
                {
                    return BadRequest(new
                    {
                        ok = false,
                        fase = faseActual,
                        msg = "No se pudo construir el JSON de la entrega."
                    });
                }

                faseActual = "VALIDAR_DEVOLUCIONES_INICIALES";

                var devolucionesIniciales =
                    await ValidarDevolucionesAplicadasDesdeJsonAsync(
                        jsonEntrega,
                        source,
                        referencia)
                    ?? new List<DevolucionComparativoVM>();

                if (TieneErrorDevolucion(devolucionesIniciales))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        fase = faseActual,
                        msg =
                            "No se creó la entrada porque la entrega tiene " +
                            "devoluciones pendientes o diferencias contra SAP.",
                        devoluciones = devolucionesIniciales
                    });
                }

                faseActual = "CALCULAR_FALTANTES";

                var trazabilidadInicial =
                    await ValidarTrazabilidadDesdeJsonAsync(
                        jsonEntrega,
                        source)
                    ?? new List<TrazabilidadSapVM>();

                var faltantes = trazabilidadInicial
                    .Where(x =>
                        x.KgFaltantes > 0.01m &&
                        !string.IsNullOrWhiteSpace(x.Articulo) &&
                        !string.IsNullOrWhiteSpace(x.Almacen) &&
                        !string.IsNullOrWhiteSpace(x.Lote) &&
                        x.Lote != "-")
                    .GroupBy(x => new
                    {
                        Articulo = NormalizeKey(x.Articulo),
                        Almacen = NormalizeKey(x.Almacen),
                        Lote = NormalizeKey(x.Lote)
                    })
                    .Select(g => new AutocompletarSapLinea
                    {
                        Articulo = g.First().Articulo.Trim(),
                        Almacen = g.First().Almacen.Trim(),
                        Lote = g.First().Lote.Trim(),
                        Kg = decimal.Round(
                            g.Sum(x => x.KgFaltantes),
                            3,
                            MidpointRounding.AwayFromZero)
                    })
                    .Where(x => x.Kg > 0.01m)
                    .OrderBy(x => x.Articulo)
                    .ThenBy(x => x.Almacen)
                    .ThenBy(x => x.Lote)
                    .ToList();

                var erroresSinLinea = trazabilidadInicial
                    .Where(x =>
                        x.Estatus == "JSON SIN LOTES" ||
                        x.Estatus == "JSON VACÍO" ||
                        x.Estatus == "SIN DETALLE DE TRAZABILIDAD" ||
                        (x.KgFaltantes > 0.01m &&
                         (string.IsNullOrWhiteSpace(x.Articulo) ||
                          string.IsNullOrWhiteSpace(x.Almacen) ||
                          string.IsNullOrWhiteSpace(x.Lote) ||
                          x.Lote == "-")))
                    .ToList();

                if (erroresSinLinea.Count > 0)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        fase = faseActual,
                        msg =
                            "La trazabilidad contiene partidas incompletas. " +
                            "No es seguro generar la entrada automática.",
                        detalle = erroresSinLinea
                    });
                }

                kgAutocompletados = faltantes.Sum(x => x.Kg);
                lineasAutocompletadas = faltantes.Count;

                var maxKg = _configuration.GetValue<decimal?>(
                    "AutocompletarSap:MaxKgPorOperacion") ?? 100000m;

                if (kgAutocompletados > maxKg)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        fase = faseActual,
                        msg =
                            $"El faltante de {kgAutocompletados} KG supera " +
                            $"el máximo permitido de {maxKg} KG."
                    });
                }

                if (faltantes.Count > 0)
                {
                    faseActual = "CREAR_ENTRADA_INVENTARIO";

                    var precio = _configuration.GetValue<decimal?>(
                        "AutocompletarSap:Precio") ?? 0.01m;

                    if (precio <= 0)
                        precio = 0.01m;

                    var cardCode =
                        _configuration[
                            $"AutocompletarSap:CardCode{source}"] ??
                        _configuration[
                            "AutocompletarSap:CardCode"] ??
                        "P000092";

                    var firma = CrearFirmaAutocompletar(
                        referencia,
                        source,
                        faltantes);

                    uDocMeatEntrada = $"ACSP.{source}.{firma}";
                    var numAtCardEntrada = $"AUTO-{source}-{firma}";

                    var existenteEntrada =
                        await BuscarPurchaseDeliveryNoteEnSapAsync(
                            uDocMeatEntrada,
                            numAtCardEntrada);

                    if (existenteEntrada.found)
                    {
                        entradaYaExistia = true;
                        entradaDocEntry = existenteEntrada.docEntry;
                        entradaDocNum = existenteEntrada.docNum;
                        respuestaEntrada = existenteEntrada.response;
                    }
                    else
                    {
                        jsonEntrada = ConstruirJsonEntradaAutocompletar(
                            referencia,
                            source,
                            cardCode,
                            precio,
                            uDocMeatEntrada,
                            numAtCardEntrada,
                            faltantes);

                        var endpointEntrada =
                            _configuration[
                                "AutocompletarSap:EndpointEntrada"] ??
                            "PurchaseDeliveryNotes";

                        var postEntrada = await _sap.PostJsonAsync(
                            endpointEntrada,
                            jsonEntrada);

                        respuestaEntrada = postEntrada.response;

                        if (!postEntrada.ok)
                        {
                            var existenteDespuesError =
                                await ConfirmarPurchaseDeliveryNoteConReintentosAsync(
                                    uDocMeatEntrada,
                                    numAtCardEntrada);

                            if (!existenteDespuesError.found)
                            {
                                await RegistrarAutocompletarSapLogAsync(
                                    referencia,
                                    source,
                                    false,
                                    "SAP rechazó la entrada automática.",
                                    uDocMeatEntrada,
                                    null,
                                    null,
                                    null,
                                    null,
                                    kgAutocompletados,
                                    lineasAutocompletadas,
                                    jsonEntrada,
                                    postEntrada.response,
                                    null);

                                return BadRequest(new
                                {
                                    ok = false,
                                    fase = faseActual,
                                    msg =
                                        "SAP rechazó la entrada automática. " +
                                        "La entrega no fue enviada.",
                                    error = postEntrada.error,
                                    detalle = postEntrada.response,
                                    faltantes
                                });
                            }

                            entradaYaExistia = true;
                            entradaDocEntry =
                                existenteDespuesError.docEntry;
                            entradaDocNum =
                                existenteDespuesError.docNum;
                            respuestaEntrada =
                                postEntrada.response ??
                                existenteDespuesError.response;
                        }
                        else
                        {
                            entradaCreada = true;
                            (entradaDocEntry, entradaDocNum) =
                                LeerDocEntryDocNumSap(
                                    postEntrada.response);

                            if (!entradaDocEntry.HasValue ||
                                !entradaDocNum.HasValue)
                            {
                                var confirmacionEntrada =
                                    await ConfirmarPurchaseDeliveryNoteConReintentosAsync(
                                        uDocMeatEntrada,
                                        numAtCardEntrada);

                                if (confirmacionEntrada.found)
                                {
                                    entradaDocEntry ??=
                                        confirmacionEntrada.docEntry;
                                    entradaDocNum ??=
                                        confirmacionEntrada.docNum;
                                }
                            }
                        }
                    }

                    faseActual = "REVALIDAR_KG_EN_SAP";

                    var intentos = Math.Clamp(
                        _configuration.GetValue<int?>(
                            "AutocompletarSap:IntentosRevalidacion") ?? 8,
                        1,
                        20);

                    var esperaMs = Math.Clamp(
                        _configuration.GetValue<int?>(
                            "AutocompletarSap:EsperaRevalidacionMs") ?? 900,
                        200,
                        10000);

                    List<TrazabilidadSapVM> trazabilidadFinal =
                        trazabilidadInicial;

                    for (var intento = 1; intento <= intentos; intento++)
                    {
                        if (intento > 1)
                            await Task.Delay(esperaMs);

                        jsonEntrega = await _data.BuildJsonAsync(
                            referencia,
                            source);

                        trazabilidadFinal =
                            await ValidarTrazabilidadDesdeJsonAsync(
                                jsonEntrega,
                                source)
                            ?? new List<TrazabilidadSapVM>();

                        if (!TieneErrorTrazabilidad(trazabilidadFinal))
                            break;
                    }

                    if (TieneErrorTrazabilidad(trazabilidadFinal))
                    {
                        await RegistrarAutocompletarSapLogAsync(
                            referencia,
                            source,
                            false,
                            "La entrada fue procesada, pero SAP todavía reporta faltantes.",
                            uDocMeatEntrada,
                            entradaDocEntry,
                            entradaDocNum,
                            null,
                            null,
                            kgAutocompletados,
                            lineasAutocompletadas,
                            jsonEntrada,
                            respuestaEntrada,
                            null);

                        return StatusCode(409, new
                        {
                            ok = false,
                            fase = faseActual,
                            entradaCreada,
                            entradaYaExistia,
                            entradaDocEntry,
                            entradaDocNum,
                            kgAutocompletados,
                            lineasAutocompletadas,
                            msg =
                                "La entrada fue procesada, pero SAP todavía " +
                                "reporta faltantes. La entrega no fue enviada.",
                            detalle = trazabilidadFinal
                        });
                    }
                }

                faseActual = "VALIDACION_FINAL_ANTES_ENVIO";

                jsonEntrega = await _data.BuildJsonAsync(
                    referencia,
                    source);

                var trazabilidadConfirmada =
                    await ValidarTrazabilidadDesdeJsonAsync(
                        jsonEntrega,
                        source)
                    ?? new List<TrazabilidadSapVM>();

                if (TieneErrorTrazabilidad(trazabilidadConfirmada))
                {
                    return StatusCode(409, new
                    {
                        ok = false,
                        fase = faseActual,
                        entradaCreada,
                        entradaYaExistia,
                        entradaDocEntry,
                        entradaDocNum,
                        kgAutocompletados,
                        lineasAutocompletadas,
                        msg =
                            "La trazabilidad cambió antes del envío. " +
                            "No se envió la entrega.",
                        detalle = trazabilidadConfirmada
                    });
                }

                faseActual = "VALIDAR_DEVOLUCIONES_FINALES";

                var devolucionesFinales =
                    await ValidarDevolucionesAplicadasDesdeJsonAsync(
                        jsonEntrega,
                        source,
                        referencia)
                    ?? new List<DevolucionComparativoVM>();

                if (TieneErrorDevolucion(devolucionesFinales))
                {
                    return StatusCode(409, new
                    {
                        ok = false,
                        fase = faseActual,
                        entradaCreada,
                        entradaYaExistia,
                        entradaDocEntry,
                        entradaDocNum,
                        kgAutocompletados,
                        lineasAutocompletadas,
                        msg =
                            "La entrada quedó aplicada, pero las devoluciones " +
                            "ya no están conciliadas. No se envió la entrega.",
                        devoluciones = devolucionesFinales,
                        detalle = trazabilidadConfirmada
                    });
                }

                faseActual = "ENVIAR_ENTREGA";

                var envioEntrega =
                    await EnviarEntregaAutocompletadaAsync(
                        referencia,
                        source,
                        jsonEntrega);

                respuestaEntrega = envioEntrega.Respuesta;
                entregaDocEntry = envioEntrega.DocEntry;
                entregaDocNum = envioEntrega.DocNum;

                await RegistrarAutocompletarSapLogAsync(
                    referencia,
                    source,
                    envioEntrega.Ok,
                    envioEntrega.Mensaje,
                    uDocMeatEntrada,
                    entradaDocEntry,
                    entradaDocNum,
                    entregaDocEntry,
                    entregaDocNum,
                    kgAutocompletados,
                    lineasAutocompletadas,
                    jsonEntrada,
                    respuestaEntrada,
                    respuestaEntrega);

                if (!envioEntrega.Ok)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        fase = faseActual,
                        entradaCreada,
                        entradaYaExistia,
                        entradaDocEntry,
                        entradaDocNum,
                        kgAutocompletados,
                        lineasAutocompletadas,
                        entregaConfirmadaSap =
                            envioEntrega.ConfirmadaEnSap,
                        msg =
                            "El inventario quedó completado, pero no fue " +
                            "posible confirmar la entrega en SAP.",
                        error = envioEntrega.Error,
                        detalle = envioEntrega.Respuesta,
                        trazabilidadAntesEnvio =
                            trazabilidadConfirmada
                    });
                }

                faseActual = "COMPLETADO";

                return Ok(new
                {
                    ok = true,
                    fase = faseActual,
                    msg = envioEntrega.RecuperadoTrasError
                        ? "SAP creó la entrega. Se confirmó después de una respuesta o proceso posterior con error."
                        : faltantes.Count > 0
                            ? "Se completó el inventario faltante, se validaron los lotes con KG y se envió la entrega."
                            : envioEntrega.YaExistia
                                ? "La trazabilidad estaba completa y la entrega ya existía en SAP."
                                : "La trazabilidad ya estaba completa y se envió la entrega.",
                    referencia,
                    source,
                    entradaCreada,
                    entradaYaExistia,
                    entradaDocEntry,
                    entradaDocNum,
                    kgAutocompletados,
                    lineasAutocompletadas,
                    lotesValidados = trazabilidadConfirmada.Count,
                    kgDisponiblesValidados =
                        trazabilidadConfirmada.Sum(x => x.DisponibleSap),
                    trazabilidadAntesEnvio =
                        trazabilidadConfirmada,
                    entregaYaExistia = envioEntrega.YaExistia,
                    entregaConfirmadaSap =
                        envioEntrega.ConfirmadaEnSap,
                    recuperadoTrasError =
                        envioEntrega.RecuperadoTrasError,
                    advertencia = envioEntrega.RecuperadoTrasError
                        ? envioEntrega.Error
                        : null,
                    entregaDocEntry,
                    entregaDocNum
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error en autocompletado SAP. Fase={Fase} Ref={Referencia} Source={Source}",
                    faseActual,
                    referencia,
                    source);

                // Última salvaguarda: antes de responder 500, se consulta SAP.
                // Esto evita decir "no se envió" cuando SAP sí alcanzó a crear
                // la DeliveryNote y el error ocurrió al guardar una bitácora,
                // interpretar la respuesta o ejecutar otra tarea posterior.
                try
                {
                    var (uDocMeat, numAtCard) =
                        ExtraerClavesDocumentoSap(jsonEntrega);

                    var confirmacion =
                        await ConfirmarEntregaSapConReintentosAsync(
                            uDocMeat,
                            numAtCard,
                            4,
                            600);

                    if (confirmacion.found)
                    {
                        entregaDocEntry = confirmacion.docEntry;
                        entregaDocNum = confirmacion.docNum;

                        await TryUpsertEntregaSapLogAsync(
                            referencia,
                            source,
                            true,
                            "Entrega confirmada en SAP después de un error posterior.",
                            entregaDocEntry,
                            entregaDocNum);

                        await RegistrarAutocompletarSapLogAsync(
                            referencia,
                            source,
                            true,
                            "Entrega confirmada en SAP después de un error posterior: " +
                            ex.GetBaseException().Message,
                            uDocMeatEntrada,
                            entradaDocEntry,
                            entradaDocNum,
                            entregaDocEntry,
                            entregaDocNum,
                            kgAutocompletados,
                            lineasAutocompletadas,
                            jsonEntrada,
                            respuestaEntrada,
                            respuestaEntrega);

                        return Ok(new
                        {
                            ok = true,
                            fase = "CONFIRMADA_TRAS_ERROR",
                            msg =
                                "La entrega sí quedó creada en SAP. " +
                                "Ocurrió un error posterior y se confirmó el documento antes de responder.",
                            referencia,
                            source,
                            entradaCreada,
                            entradaYaExistia,
                            entradaDocEntry,
                            entradaDocNum,
                            kgAutocompletados,
                            lineasAutocompletadas,
                            entregaYaExistia = true,
                            entregaConfirmadaSap = true,
                            recuperadoTrasError = true,
                            advertencia =
                                ex.GetBaseException().Message,
                            entregaDocEntry,
                            entregaDocNum
                        });
                    }
                }
                catch (Exception exConfirmacion)
                {
                    _logger.LogWarning(
                        exConfirmacion,
                        "No se pudo confirmar en SAP después del error. Ref={Referencia} Source={Source}",
                        referencia,
                        source);
                }

                await RegistrarAutocompletarSapLogAsync(
                    referencia,
                    source,
                    false,
                    $"Fase {faseActual}: {ex.GetBaseException().Message}",
                    uDocMeatEntrada,
                    entradaDocEntry,
                    entradaDocNum,
                    entregaDocEntry,
                    entregaDocNum,
                    kgAutocompletados,
                    lineasAutocompletadas,
                    jsonEntrada,
                    respuestaEntrada,
                    respuestaEntrega);

                return StatusCode(500, new
                {
                    ok = false,
                    fase = faseActual,
                    msg =
                        "No se pudo completar el proceso. " +
                        "Se verificó SAP y no fue posible confirmar la entrega.",
                    referencia,
                    source,
                    entradaCreada,
                    entradaYaExistia,
                    entradaDocEntry,
                    entradaDocNum,
                    entregaDocEntry,
                    entregaDocNum,
                    kgAutocompletados,
                    lineasAutocompletadas,
                    error = ex.GetBaseException().Message,
                    inner = ex.InnerException?.Message
                });
            }
            finally
            {
                gate.Release();
            }
        }


        private static string CrearFirmaAutocompletar(
            string referencia,
            string source,
            IEnumerable<AutocompletarSapLinea> lineas)
        {
            var canonico = string.Join(
                "|",
                lineas
                    .OrderBy(x => x.Articulo)
                    .ThenBy(x => x.Almacen)
                    .ThenBy(x => x.Lote)
                    .Select(x =>
                        $"{NormalizeKey(x.Articulo)};" +
                        $"{NormalizeKey(x.Almacen)};" +
                        $"{NormalizeKey(x.Lote)};" +
                        $"{x.Kg:0.000}"));

            canonico =
                $"{NormalizeKey(source)}|" +
                $"{NormalizeKey(referencia)}|" +
                canonico;

            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(
                Encoding.UTF8.GetBytes(canonico));

            return BitConverter
                .ToString(bytes)
                .Replace("-", "")
                .Substring(0, 12);
        }

        // =======================================================
        // VALIDACION DE PRECISION SAP - SOLO LECTURA DEL JSON
        // No altera pesos, lotes, precios ni documentos base.
        // Rechaza cantidades con más de 2 decimales y diferencias
        // entre la línea y la suma de sus BatchNumbers.
        // =======================================================
        private static void ValidarCantidadesEntregaSap(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidOperationException("SAP: JSON de entrega vacío.");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("DocumentLines", out var lines) ||
                lines.ValueKind != JsonValueKind.Array ||
                lines.GetArrayLength() == 0)
                throw new InvalidOperationException("SAP: la entrega no contiene DocumentLines.");

            int numeroLinea = 0;
            foreach (var line in lines.EnumerateArray())
            {
                numeroLinea++;
                var item = line.TryGetProperty("ItemCode", out var itemProp)
                    ? itemProp.ToString() : "SIN SKU";

                if (!line.TryGetProperty("Quantity", out var cantidadProp) ||
                    cantidadProp.ValueKind != JsonValueKind.Number ||
                    !cantidadProp.TryGetDecimal(out decimal cantidad) ||
                    cantidad <= 0m)
                    throw new InvalidOperationException(
                        $"SAP: Quantity inválida en línea {numeroLinea}, SKU {item}.");

                if (cantidad != decimal.Round(cantidad, 2, MidpointRounding.AwayFromZero))
                    throw new InvalidOperationException(
                        $"SAP: línea {numeroLinea}, SKU {item}, Quantity={cantidad} " +
                        "contiene más de dos decimales.");

                // No se obliga a tener lotes a artículos que no los usen.
                if (!line.TryGetProperty("BatchNumbers", out var batches))
                    continue;
                if (batches.ValueKind != JsonValueKind.Array ||
                    batches.GetArrayLength() == 0)
                    throw new InvalidOperationException(
                        $"SAP: BatchNumbers vacío o inválido en línea {numeroLinea}, SKU {item}.");

                decimal sumaLotes = 0m;
                foreach (var batch in batches.EnumerateArray())
                {
                    var lote = batch.TryGetProperty("BatchNumber", out var loteProp)
                        ? loteProp.ToString() : "SIN LOTE";
                    if (!batch.TryGetProperty("Quantity", out var loteQtyProp) ||
                        loteQtyProp.ValueKind != JsonValueKind.Number ||
                        !loteQtyProp.TryGetDecimal(out decimal kgLote) ||
                        kgLote <= 0m)
                        throw new InvalidOperationException(
                            $"SAP: cantidad inválida en línea {numeroLinea}, lote {lote}.");
                    if (kgLote != decimal.Round(kgLote, 2, MidpointRounding.AwayFromZero))
                        throw new InvalidOperationException(
                            $"SAP: línea {numeroLinea}, lote {lote}, Quantity={kgLote} " +
                            "contiene más de dos decimales.");
                    sumaLotes += kgLote;
                }
                if (cantidad != sumaLotes)
                    throw new InvalidOperationException(
                        $"SAP: diferencia de cantidades en línea {numeroLinea}, SKU {item}. " +
                        $"Quantity={cantidad}; suma de lotes={sumaLotes}. " +
                        "Se bloqueó el envío sin modificar los pesos.");
            }
        }

        private static string ConstruirJsonEntradaAutocompletar(
            string referencia,
            string source,
            string cardCode,
            decimal precio,
            string uDocMeat,
            string numAtCard,
            IReadOnlyCollection<AutocompletarSapLinea> faltantes)
        {
            var documentLines = new JsonArray();

            var grupos = faltantes
                .GroupBy(x => new
                {
                    Articulo = NormalizeKey(x.Articulo),
                    Almacen = NormalizeKey(x.Almacen)
                })
                .OrderBy(g => g.Key.Articulo)
                .ThenBy(g => g.Key.Almacen);

            foreach (var grupo in grupos)
            {
                var batches = new JsonArray();
                decimal cantidadLinea = 0m;

                foreach (var lote in grupo
                    .GroupBy(x => NormalizeKey(x.Lote))
                    .OrderBy(g => g.Key))
                {
                    var cantidadLote = decimal.Round(
                        lote.Sum(x => x.Kg),
                        2,
                        MidpointRounding.AwayFromZero); //DECIMALES 2 SOLAMENTE

                    if (cantidadLote <= 0m)
                        throw new InvalidOperationException(
                            $"Autocompletado SAP: el lote {lote.Key} tiene cantidad " +
                            "cero o negativa después del redondeo a dos decimales.");

                    // La línea suma exactamente los lotes que se enviarán a SAP.
                    cantidadLinea += cantidadLote;
                    batches.Add(new JsonObject
                    {
                        ["BatchNumber"] = lote.First().Lote,
                        ["Quantity"] = cantidadLote
                    });
                }

                // Enviar precio unitario neto explícito a SAP.
                var precioUnitario = decimal.Round(
                    precio,
                    2,
                    MidpointRounding.AwayFromZero);

                if (precioUnitario <= 0m)
                {
                    throw new InvalidOperationException(
                        $"Autocompletado SAP: precio unitario inválido " +
                        $"para el SKU {grupo.First().Articulo}.");
                }

                documentLines.Add(new JsonObject
                {
                    ["ItemCode"] = grupo.First().Articulo,
                    ["Quantity"] = cantidadLinea,
                    ["WarehouseCode"] = grupo.First().Almacen,
                    ["UnitPrice"] = precioUnitario,
                    ["DiscountPercent"] = 0m,
                    ["BatchNumbers"] = batches
                });
            }

            var comentario =
                $"AUTOCOMPLETADO SAP PARA ENTREGA {referencia}. " +
                $"PLANTA {source}. GENERADO {DateTime.Now:dd/MM/yyyy HH:mm:ss}.";

            if (comentario.Length > 250)
                comentario = comentario.Substring(0, 250);

            var root = new JsonObject
            {
                ["CardCode"] = cardCode,
                ["DocDate"] = DateTime.Today.ToString("yyyy-MM-dd"),
                ["DocDueDate"] = DateTime.Today.ToString("yyyy-MM-dd"),
                ["TaxDate"] = DateTime.Today.ToString("yyyy-MM-dd"),
                ["NumAtCard"] = numAtCard,
                ["Comments"] = comentario,
                ["U_DocMeat"] = uDocMeat,
                ["DocumentLines"] = documentLines
            };

            return root.ToJsonString(
                new JsonSerializerOptions
                {
                    WriteIndented = false
                });
        }

        private async Task<(
            bool found,
            int? docEntry,
            int? docNum,
            string? response)>
            BuscarPurchaseDeliveryNoteEnSapAsync(
                string uDocMeat,
                string numAtCard)
        {
            var filters = new List<string>();

            if (!string.IsNullOrWhiteSpace(uDocMeat))
            {
                filters.Add(
                    $"U_DocMeat eq '{ODataEscape(uDocMeat)}'");
            }

            if (!string.IsNullOrWhiteSpace(numAtCard))
            {
                filters.Add(
                    $"NumAtCard eq '{ODataEscape(numAtCard)}'");
            }

            if (filters.Count == 0)
                return (false, null, null, null);

            var filter = string.Join(" or ", filters);
            var endpoint =
                "PurchaseDeliveryNotes" +
                "?$select=DocEntry,DocNum,U_DocMeat,NumAtCard" +
                "&$top=1" +
                $"&$filter={Uri.EscapeDataString(filter)}";

            var response = await _sap.GetAsync(endpoint);

            if (!response.ok ||
                string.IsNullOrWhiteSpace(response.response))
            {
                return (false, null, null, response.response);
            }

            try
            {
                using var doc = JsonDocument.Parse(
                    response.response);

                var root = doc.RootElement;

                if (root.TryGetProperty("value", out var value) &&
                    value.ValueKind == JsonValueKind.Array &&
                    value.GetArrayLength() > 0)
                {
                    var first = value[0];
                    var docEntry = first.TryGetProperty(
                        "DocEntry",
                        out var de) &&
                        de.ValueKind == JsonValueKind.Number
                            ? de.GetInt32()
                            : (int?)null;

                    var docNum = first.TryGetProperty(
                        "DocNum",
                        out var dn) &&
                        dn.ValueKind == JsonValueKind.Number
                            ? dn.GetInt32()
                            : (int?)null;

                    return (
                        true,
                        docEntry,
                        docNum,
                        response.response);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "No se pudo interpretar búsqueda de PurchaseDeliveryNotes.");
            }

            return (false, null, null, response.response);
        }


        private async Task<AutocompletarEnvioEntregaResultado>
            EnviarEntregaAutocompletadaAsync(
                string referencia,
                string source,
                string jsonEntrega)
        {
            var (uDocMeat, numAtCard) =
                ExtraerClavesDocumentoSap(jsonEntrega);

            if (string.IsNullOrWhiteSpace(uDocMeat) &&
                string.IsNullOrWhiteSpace(numAtCard))
            {
                return new AutocompletarEnvioEntregaResultado
                {
                    Ok = false,
                    ConfirmadaEnSap = false,
                    Mensaje =
                        "El JSON no contiene U_DocMeat ni NumAtCard; " +
                        "no se puede confirmar de forma segura el documento."
                };
            }

            try
            {
                var existente = await BuscarEntregaEnSapAsync(
                    uDocMeat,
                    numAtCard);

                if (existente.found)
                {
                    var mensaje =
                        "La entrega ya existía en SAP. No se volvió a crear.";

                    await TryUpsertEntregaSapLogAsync(
                        referencia,
                        source,
                        true,
                        mensaje,
                        existente.docEntry,
                        existente.docNum);

                    return new AutocompletarEnvioEntregaResultado
                    {
                        Ok = true,
                        YaExistia = true,
                        ConfirmadaEnSap = true,
                        Mensaje = mensaje,
                        DocEntry = existente.docEntry,
                        DocNum = existente.docNum
                    };
                }

                // Impide remisiones con cantidades >2 decimales o lotes descuadrados.
                ValidarCantidadesEntregaSap(jsonEntrega);

                var post = await _sap.PostJsonAsync(
                    "DeliveryNotes",
                    jsonEntrega);

                if (!post.ok)
                {
                    var existenteDespuesError =
                        await ConfirmarEntregaSapConReintentosAsync(
                            uDocMeat,
                            numAtCard);

                    if (existenteDespuesError.found)
                    {
                        var mensaje =
                            "SAP devolvió error o perdió la respuesta, " +
                            "pero la entrega fue confirmada en SAP.";

                        await TryUpsertEntregaSapLogAsync(
                            referencia,
                            source,
                            true,
                            mensaje,
                            existenteDespuesError.docEntry,
                            existenteDespuesError.docNum);

                        return new AutocompletarEnvioEntregaResultado
                        {
                            Ok = true,
                            YaExistia = true,
                            ConfirmadaEnSap = true,
                            RecuperadoTrasError = true,
                            Mensaje = mensaje,
                            DocEntry =
                                existenteDespuesError.docEntry,
                            DocNum =
                                existenteDespuesError.docNum,
                            Error = post.error,
                            Respuesta = post.response
                        };
                    }

                    await TryUpsertEntregaSapLogAsync(
                        referencia,
                        source,
                        false,
                        post.error ?? "SAP rechazó la entrega.");

                    return new AutocompletarEnvioEntregaResultado
                    {
                        Ok = false,
                        ConfirmadaEnSap = false,
                        Mensaje =
                            "SAP rechazó la entrega y no se encontró " +
                            "el documento en la consulta de confirmación.",
                        Error = post.error,
                        Respuesta = post.response
                    };
                }

                var (docEntry, docNum) =
                    LeerDocEntryDocNumSap(post.response);

                // Aunque el POST fue OK, se consulta nuevamente cuando la
                // respuesta no contiene los identificadores esperados.
                if (!docEntry.HasValue || !docNum.HasValue)
                {
                    var confirmacion =
                        await ConfirmarEntregaSapConReintentosAsync(
                            uDocMeat,
                            numAtCard);

                    if (confirmacion.found)
                    {
                        docEntry ??= confirmacion.docEntry;
                        docNum ??= confirmacion.docNum;
                    }
                }

                await TryUpsertEntregaSapLogAsync(
                    referencia,
                    source,
                    true,
                    "Entrega enviada después del autocompletado.",
                    docEntry,
                    docNum);

                return new AutocompletarEnvioEntregaResultado
                {
                    Ok = true,
                    ConfirmadaEnSap = true,
                    Mensaje =
                        "Entrega enviada después del autocompletado.",
                    DocEntry = docEntry,
                    DocNum = docNum,
                    Respuesta = post.response
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Excepción al enviar entrega autocompletada. Se verificará SAP. Ref={Referencia} Source={Source}",
                    referencia,
                    source);

                try
                {
                    var confirmacion =
                        await ConfirmarEntregaSapConReintentosAsync(
                            uDocMeat,
                            numAtCard);

                    if (confirmacion.found)
                    {
                        var mensaje =
                            "La entrega fue confirmada en SAP después " +
                            "de una excepción local o de comunicación.";

                        await TryUpsertEntregaSapLogAsync(
                            referencia,
                            source,
                            true,
                            mensaje,
                            confirmacion.docEntry,
                            confirmacion.docNum);

                        return new AutocompletarEnvioEntregaResultado
                        {
                            Ok = true,
                            YaExistia = true,
                            ConfirmadaEnSap = true,
                            RecuperadoTrasError = true,
                            Mensaje = mensaje,
                            Error = ex.GetBaseException().Message,
                            DocEntry = confirmacion.docEntry,
                            DocNum = confirmacion.docNum
                        };
                    }
                }
                catch (Exception exConfirmacion)
                {
                    _logger.LogWarning(
                        exConfirmacion,
                        "Falló la confirmación posterior de la entrega. Ref={Referencia}",
                        referencia);
                }

                await TryUpsertEntregaSapLogAsync(
                    referencia,
                    source,
                    false,
                    ex.GetBaseException().Message);

                return new AutocompletarEnvioEntregaResultado
                {
                    Ok = false,
                    ConfirmadaEnSap = false,
                    Mensaje =
                        "Ocurrió una excepción y no se pudo confirmar " +
                        "la entrega en SAP.",
                    Error = ex.GetBaseException().Message
                };
            }
        }

        private async Task<(bool found, int? docEntry, int? docNum)>
            ConfirmarEntregaSapConReintentosAsync(
                string uDocMeat,
                string numAtCard,
                int intentos = 6,
                int esperaMs = 650)
        {
            intentos = Math.Clamp(intentos, 1, 12);
            esperaMs = Math.Clamp(esperaMs, 100, 5000);

            for (var intento = 1; intento <= intentos; intento++)
            {
                var resultado =
                    await BuscarEntregaEnSapAsync(
                        uDocMeat,
                        numAtCard);

                if (resultado.found)
                    return resultado;

                if (intento < intentos)
                    await Task.Delay(esperaMs);
            }

            return (false, null, null);
        }

        private async Task<(
            bool found,
            int? docEntry,
            int? docNum,
            string? response)>
            ConfirmarPurchaseDeliveryNoteConReintentosAsync(
                string uDocMeat,
                string numAtCard,
                int intentos = 6,
                int esperaMs = 650)
        {
            intentos = Math.Clamp(intentos, 1, 12);
            esperaMs = Math.Clamp(esperaMs, 100, 5000);

            for (var intento = 1; intento <= intentos; intento++)
            {
                var resultado =
                    await BuscarPurchaseDeliveryNoteEnSapAsync(
                        uDocMeat,
                        numAtCard);

                if (resultado.found)
                    return resultado;

                if (intento < intentos)
                    await Task.Delay(esperaMs);
            }

            return (false, null, null, null);
        }

        private async Task TryUpsertEntregaSapLogAsync(
            string referencia,
            string source,
            bool estatus,
            string? mensaje = null,
            int? docEntry = null,
            int? docNum = null)
        {
            try
            {
                await UpsertEntregaSapLogAsync(
                    referencia,
                    source,
                    estatus,
                    mensaje,
                    docEntry,
                    docNum);
            }
            catch (Exception ex)
            {
                // Una falla en SQL local no puede convertir un documento
                // ya creado en SAP en un falso "no enviado".
                _logger.LogWarning(
                    ex,
                    "SAP respondió, pero no se pudo actualizar EntregaSapLog. Ref={Referencia} Source={Source} DocEntry={DocEntry} DocNum={DocNum}",
                    referencia,
                    source,
                    docEntry,
                    docNum);
            }
        }


        private static (string uDocMeat, string numAtCard)
            ExtraerClavesDocumentoSap(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return ("", "");

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                var uDocMeat =
                    root.TryGetProperty(
                        "U_DocMeat",
                        out var u) &&
                    u.ValueKind == JsonValueKind.String
                        ? u.GetString() ?? ""
                        : "";

                var numAtCard =
                    root.TryGetProperty(
                        "NumAtCard",
                        out var n) &&
                    n.ValueKind == JsonValueKind.String
                        ? n.GetString() ?? ""
                        : "";

                return (uDocMeat, numAtCard);
            }
            catch
            {
                return ("", "");
            }
        }

        private static (int? docEntry, int? docNum)
            LeerDocEntryDocNumSap(string? response)
        {
            if (string.IsNullOrWhiteSpace(response))
                return (null, null);

            try
            {
                using var doc = JsonDocument.Parse(response);
                var root = doc.RootElement;

                var docEntry =
                    root.TryGetProperty(
                        "DocEntry",
                        out var de) &&
                    de.ValueKind == JsonValueKind.Number
                        ? de.GetInt32()
                        : (int?)null;

                var docNum =
                    root.TryGetProperty(
                        "DocNum",
                        out var dn) &&
                    dn.ValueKind == JsonValueKind.Number
                        ? dn.GetInt32()
                        : (int?)null;

                return (docEntry, docNum);
            }
            catch
            {
                return (null, null);
            }
        }

        private async Task RegistrarAutocompletarSapLogAsync(
            string referencia,
            string source,
            bool exitoso,
            string mensaje,
            string uDocMeatEntrada,
            int? entradaDocEntry,
            int? entradaDocNum,
            int? entregaDocEntry,
            int? entregaDocNum,
            decimal kgAutocompletados,
            int lineasAutocompletadas,
            string? jsonEntrada,
            string? respuestaEntrada,
            string? respuestaEntrega)
        {
            try
            {
                var connectionString =
                    _configuration.GetConnectionString(
                        "DefaultConnection");

                if (string.IsNullOrWhiteSpace(connectionString))
                    return;

                const string sqlCreate = @"
IF OBJECT_ID('dbo.AutocompletarSapLog', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.AutocompletarSapLog
    (
        Id                    BIGINT IDENTITY(1,1) NOT NULL
                              CONSTRAINT PK_AutocompletarSapLog PRIMARY KEY,
        Referencia            NVARCHAR(200) NOT NULL,
        Source                VARCHAR(10) NOT NULL,
        Exitoso               BIT NOT NULL,
        Mensaje               NVARCHAR(1000) NULL,
        UDocMeatEntrada       NVARCHAR(100) NULL,
        EntradaDocEntry       INT NULL,
        EntradaDocNum         INT NULL,
        EntregaDocEntry       INT NULL,
        EntregaDocNum         INT NULL,
        KgAutocompletados     DECIMAL(20,3) NOT NULL
                              CONSTRAINT DF_AutocompletarSapLog_Kg DEFAULT(0),
        LineasAutocompletadas INT NOT NULL
                              CONSTRAINT DF_AutocompletarSapLog_Lineas DEFAULT(0),
        JsonEntrada           NVARCHAR(MAX) NULL,
        RespuestaEntrada      NVARCHAR(MAX) NULL,
        RespuestaEntrega      NVARCHAR(MAX) NULL,
        Usuario               NVARCHAR(200) NULL,
        FechaHora             DATETIME2(0) NOT NULL
                              CONSTRAINT DF_AutocompletarSapLog_Fecha DEFAULT(SYSDATETIME())
    );

    CREATE INDEX IX_AutocompletarSapLog_Referencia
        ON dbo.AutocompletarSapLog(Source, Referencia, FechaHora DESC);
END;";

                const string sqlInsert = @"
INSERT INTO dbo.AutocompletarSapLog
(
    Referencia,
    Source,
    Exitoso,
    Mensaje,
    UDocMeatEntrada,
    EntradaDocEntry,
    EntradaDocNum,
    EntregaDocEntry,
    EntregaDocNum,
    KgAutocompletados,
    LineasAutocompletadas,
    JsonEntrada,
    RespuestaEntrada,
    RespuestaEntrega,
    Usuario,
    FechaHora
)
VALUES
(
    @Referencia,
    @Source,
    @Exitoso,
    @Mensaje,
    @UDocMeatEntrada,
    @EntradaDocEntry,
    @EntradaDocNum,
    @EntregaDocEntry,
    @EntregaDocNum,
    @KgAutocompletados,
    @LineasAutocompletadas,
    @JsonEntrada,
    @RespuestaEntrada,
    @RespuestaEntrega,
    @Usuario,
    SYSDATETIME()
);";

                await using var cn =
                    new SqlConnection(connectionString);

                await cn.OpenAsync();
                await cn.ExecuteAsync(sqlCreate);

                await cn.ExecuteAsync(
                    sqlInsert,
                    new
                    {
                        Referencia = referencia,
                        Source = source,
                        Exitoso = exitoso,
                        Mensaje = mensaje?.Length > 1000
                            ? mensaje.Substring(0, 1000)
                            : mensaje,
                        UDocMeatEntrada = uDocMeatEntrada,
                        EntradaDocEntry = entradaDocEntry,
                        EntradaDocNum = entradaDocNum,
                        EntregaDocEntry = entregaDocEntry,
                        EntregaDocNum = entregaDocNum,
                        KgAutocompletados = kgAutocompletados,
                        LineasAutocompletadas =
                            lineasAutocompletadas,
                        JsonEntrada = jsonEntrada,
                        RespuestaEntrada = respuestaEntrada,
                        RespuestaEntrega = respuestaEntrega,
                        Usuario =
                            User?.Identity?.Name ?? "SISTEMA"
                    });
            }
            catch (Exception ex)
            {
                // El fallo de bitácora no debe ocultar el resultado real de SAP.
                _logger.LogWarning(
                    ex,
                    "No se pudo guardar AutocompletarSapLog. Ref={Referencia}",
                    referencia);
            }
        }

        public sealed class AutocompletarSapRequest
        {
            public string Referencia { get; set; } = "";
            public string Source { get; set; } = "P1";
        }

        private sealed class AutocompletarSapLinea
        {
            public string Articulo { get; set; } = "";
            public string Almacen { get; set; } = "";
            public string Lote { get; set; } = "";
            public decimal Kg { get; set; }
        }

        private sealed class AutocompletarEnvioEntregaResultado
        {
            public bool Ok { get; set; }
            public bool YaExistia { get; set; }
            public bool ConfirmadaEnSap { get; set; }
            public bool RecuperadoTrasError { get; set; }
            public string Mensaje { get; set; } = "";
            public string? Error { get; set; }
            public string? Respuesta { get; set; }
            public int? DocEntry { get; set; }
            public int? DocNum { get; set; }
        }


        // ========================= COSTEO =========================

        [HttpGet("Costeos")]
        public IActionResult Costeos()
        {
            return View("~/Views/ProcesosCG/Costeos.cshtml");
        }

        [HttpGet("Costeo")]
        public async Task<IActionResult> Costeo([FromQuery] CosteoFiltroVM model)
        {
            model ??= new CosteoFiltroVM();

            model.Source = string.IsNullOrWhiteSpace(model.Source) ? "P1" : NormalizeSource(model.Source);
            model.TipoProceso = string.IsNullOrWhiteSpace(model.TipoProceso) ? "CAJAS" : model.TipoProceso.Trim().ToUpper();
            model.Modo = string.IsNullOrWhiteSpace(model.Modo) ? "DIA" : model.Modo.Trim().ToUpper();

            if (model.FechaInicial == default) model.FechaInicial = DateTime.Today;
            if (model.FechaFinal == default) model.FechaFinal = model.FechaInicial;

            using var cn = new SqlConnection(_configuration.GetConnectionString("CadenaMeatTIF"));

            var bitacora = (await cn.QueryAsync<Plataforma_CG.ViewModels.CosteoBitacoraRowVM>(@"
SELECT TOP 100
    Id,
    FechaEjecucion,
    FechaInicioReal,
    FechaFinReal,
    Source,
    TipoProceso,
    SpEjecutado,
    FechaInicial,
    FechaFinal,
    LoteId,
    TipoCosteoId,
    CONVERT(varchar(5), HoraProgramada, 108) AS HoraProgramada,
    EsAutomatico,
    BrincarSinCosto,
    ContinuarConError,
    Ok,
    Mensaje,
    Usuario,
    ISNULL(Parametros,
        CONCAT(
            'FI=', ISNULL(CONVERT(varchar(10), FechaInicial, 23), 'NULL'),
            ', FF=', ISNULL(CONVERT(varchar(10), FechaFinal, 23), 'NULL'),
            ', LoteId=', ISNULL(CONVERT(varchar(20), LoteId), 'NULL'),
            ', HoraProgramada=', ISNULL(CONVERT(varchar(5), HoraProgramada, 108), 'NULL'),
            ', EsAutomatico=', ISNULL(CONVERT(varchar(5), EsAutomatico), 'NULL'),
            ', BrincarSinCosto=', ISNULL(CONVERT(varchar(5), BrincarSinCosto), 'NULL'),
            ', ContinuarConError=', ISNULL(CONVERT(varchar(5), ContinuarConError), 'NULL')
        )
    ) AS Parametros
FROM dbo.meat_CosteoBitacora
ORDER BY FechaEjecucion DESC, Id DESC;")).ToList();

            model.Resultados = bitacora;

            return View("~/Views/ProcesosCG/Costeo.cshtml", model);
        }


        //Modal ComparativaCosteo 


        public sealed class ComparativaCosteoConsultaRequest
        {
            public string TipoPeriodo { get; set; } = "MES";
            public DateTime FechaBase { get; set; }
            public decimal Tolerancia { get; set; }
            public string EstadoCosto { get; set; } = "PENDIENTES";
            public int Pagina { get; set; } = 1;
            public int TamanoPagina { get; set; } = 200;
        }

        private sealed class ComparativaCosteoResumenDbRow
        {
            public long TotalGeneral { get; set; }
            public long TotalFiltrado { get; set; }
            public long MismoCosto { get; set; }
            public long CostoDiferente { get; set; }
            public long SinCostoTIF { get; set; }
            public long SinCostoP1 { get; set; }
            public long SinCostoAmbos { get; set; }
            public long TotalAjustables { get; set; }
            public long TotalSinCostoTIF { get; set; }
        }

        private sealed class ComparativaCosteoPaginaResultado
        {
            public List<ComparativaCosteoRowVM> Datos { get; set; } = new();
            public List<string> CodigosAjustables { get; set; } = new();
            public long TotalGeneral { get; set; }
            public long TotalFiltrado { get; set; }
            public long MismoCosto { get; set; }
            public long CostoDiferente { get; set; }
            public long SinCostoTIF { get; set; }
            public long SinCostoP1 { get; set; }
            public long SinCostoAmbos { get; set; }
            public long TotalAjustables { get; set; }
            public long TotalSinCostoTIF { get; set; }
            public int Pagina { get; set; }
            public int TamanoPagina { get; set; }
            public int TotalPaginas { get; set; }
            public bool LimiteAjustablesExcedido { get; set; }
        }

        [HttpPost("ConsultarComparativaCosteo")]
        public async Task<IActionResult> ConsultarComparativaCosteo(
            [FromBody] ComparativaCosteoConsultaRequest filtro)
        {
            try
            {
                var resultado = await ObtenerComparativaCosteoPaginadaAsync(filtro);

                return Json(new
                {
                    ok = true,
                    total = resultado.TotalFiltrado,
                    totalGeneral = resultado.TotalGeneral,
                    pagina = resultado.Pagina,
                    tamanoPagina = resultado.TamanoPagina,
                    totalPaginas = resultado.TotalPaginas,
                    datos = resultado.Datos,
                    codigosAjustables = resultado.CodigosAjustables,
                    limiteAjustablesExcedido = resultado.LimiteAjustablesExcedido,
                    resumen = new
                    {
                        totalGeneral = resultado.TotalGeneral,
                        totalFiltrado = resultado.TotalFiltrado,
                        mismoCosto = resultado.MismoCosto,
                        costoDiferente = resultado.CostoDiferente,
                        sinCostoTIF = resultado.SinCostoTIF,
                        sinCostoP1 = resultado.SinCostoP1,
                        sinCostoAmbos = resultado.SinCostoAmbos,
                        totalAjustables = resultado.TotalAjustables,
                        totalSinCostoTIF = resultado.TotalSinCostoTIF
                    }
                });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje = ex.Message,
                    detalle = ex.Message,
                    tipoError = ex.GetType().FullName
                });
            }
            catch (SqlException ex)
            {
                _logger.LogError(
                    ex,
                    "Error SQL al consultar comparativa. Número={Numero}, Línea={Linea}, Procedimiento={Procedimiento}, Servidor={Servidor}",
                    ex.Number,
                    ex.LineNumber,
                    ex.Procedure,
                    ex.Server);

                var esTimeout = ex.Number == -2;

                return StatusCode(esTimeout ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status500InternalServerError,
                    new
                    {
                        ok = false,
                        mensaje = esTimeout
                            ? "La consulta de comparativa excedió el tiempo permitido."
                            : "Ocurrió un error SQL al consultar la comparativa de costeo.",
                        detalle = ex.Message,
                        numeroSql = ex.Number,
                        lineaSql = ex.LineNumber,
                        procedimiento = ex.Procedure,
                        servidor = ex.Server,
                        tipoError = ex.GetType().FullName
                    });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar comparativa de costeo");

                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    ok = false,
                    mensaje = "No se pudo consultar la comparativa de costeo.",
                    detalle = ex.Message,
                    tipoError = ex.GetType().FullName
                });
            }
        }

        [HttpPost("ExportarComparativaCosteoExcel")]
        public async Task<IActionResult> ExportarComparativaCosteoExcel(
            [FromBody] ComparativaCosteoFiltroVM filtro)
        {
            try
            {
                var resultadoConsulta = await ObtenerComparativaCosteoPaginadaAsync(
                    new ComparativaCosteoConsultaRequest
                    {
                        TipoPeriodo = filtro.TipoPeriodo,
                        FechaBase = filtro.FechaBase,
                        Tolerancia = filtro.Tolerancia,
                        EstadoCosto = filtro.EstadoCosto ?? "",
                        Pagina = 1,
                        TamanoPagina = 1000000
                    },
                    exportarTodo: true);

                var datos = resultadoConsulta.Datos;

                using var workbook = new XLWorkbook();
                var ws = workbook.Worksheets.Add("Comparativa costeo");

                ws.Cell(1, 1).Value = "Comparativa de Costeo TIF vs P1";
                ws.Range(1, 1, 1, 6).Merge();
                ws.Cell(1, 1).Style.Font.Bold = true;
                ws.Cell(1, 1).Style.Font.FontSize = 16;
                ws.Cell(1, 1).Style.Font.FontColor = XLColor.White;
                ws.Cell(1, 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#8B0000");
                ws.Cell(1, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                var tipoPeriodo = (filtro.TipoPeriodo ?? "").Trim().ToUpperInvariant();
                var estadoCosto = string.IsNullOrWhiteSpace(filtro.EstadoCosto)
                    ? "Todos"
                    : filtro.EstadoCosto.Trim();

                ws.Cell(3, 1).Value = "Periodo";
                ws.Cell(3, 2).Value = tipoPeriodo;
                ws.Cell(3, 3).Value = "Fecha base";
                ws.Cell(3, 4).Value = filtro.FechaBase;
                ws.Cell(3, 4).Style.DateFormat.Format = "dd/MM/yyyy";
                ws.Cell(4, 1).Value = "Tolerancia";
                ws.Cell(4, 2).Value = filtro.Tolerancia;
                ws.Cell(4, 3).Value = "Estado";
                ws.Cell(4, 4).Value = estadoCosto;
                ws.Cell(5, 1).Value = "Registros";
                ws.Cell(5, 2).Value = datos.Count;
                ws.Cell(5, 3).Value = "Generado";
                ws.Cell(5, 4).Value = DateTime.Now;
                ws.Cell(5, 4).Style.DateFormat.Format = "dd/MM/yyyy HH:mm";

                ws.Range(3, 1, 5, 1).Style.Font.Bold = true;
                ws.Range(3, 3, 5, 3).Style.Font.Bold = true;
                ws.Range(3, 1, 5, 4).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                ws.Range(3, 1, 5, 4).Style.Border.InsideBorder = XLBorderStyleValues.Thin;

                var propiedades = typeof(ComparativaCosteoRowVM)
                    .GetProperties()
                    .Where(p => p.CanRead)
                    .ToArray();

                const int filaEncabezado = 7;

                for (var columna = 0; columna < propiedades.Length; columna++)
                {
                    var celda = ws.Cell(filaEncabezado, columna + 1);
                    celda.Value = propiedades[columna].Name;
                    celda.Style.Font.Bold = true;
                    celda.Style.Font.FontColor = XLColor.White;
                    celda.Style.Fill.BackgroundColor = XLColor.FromHtml("#8B0000");
                    celda.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                }

                for (var i = 0; i < datos.Count; i++)
                {
                    for (var columna = 0; columna < propiedades.Length; columna++)
                    {
                        var valor = propiedades[columna].GetValue(datos[i]);
                        var celda = ws.Cell(filaEncabezado + i + 1, columna + 1);

                        switch (valor)
                        {
                            case null:
                                celda.Value = "";
                                break;
                            case DateTime fecha:
                                celda.Value = fecha;
                                celda.Style.DateFormat.Format = "dd/MM/yyyy";
                                break;
                            case decimal numeroDecimal:
                                celda.Value = numeroDecimal;
                                celda.Style.NumberFormat.Format = "#,##0.00";
                                break;
                            case double numeroDouble:
                                celda.Value = numeroDouble;
                                celda.Style.NumberFormat.Format = "#,##0.00";
                                break;
                            case float numeroFloat:
                                celda.Value = numeroFloat;
                                celda.Style.NumberFormat.Format = "#,##0.00";
                                break;
                            case int numeroEntero:
                                celda.Value = numeroEntero;
                                break;
                            case long numeroLargo:
                                celda.Value = numeroLargo;
                                break;
                            case bool valorBool:
                                celda.Value = valorBool ? "Sí" : "No";
                                break;
                            default:
                                celda.Value = Convert.ToString(valor) ?? "";
                                break;
                        }
                    }
                }

                var ultimaFila = Math.Max(filaEncabezado, filaEncabezado + datos.Count);
                var ultimaColumna = Math.Max(1, propiedades.Length);
                var rangoDatos = ws.Range(filaEncabezado, 1, ultimaFila, ultimaColumna);
                rangoDatos.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                rangoDatos.Style.Border.InsideBorder = XLBorderStyleValues.Hair;
                rangoDatos.SetAutoFilter();

                ws.SheetView.FreezeRows(filaEncabezado);
                ws.Columns(1, ultimaColumna).AdjustToContents();

                foreach (var columna in ws.Columns(1, ultimaColumna))
                {
                    if (columna.Width > 38)
                        columna.Width = 38;
                }

                using var stream = new MemoryStream();
                workbook.SaveAs(stream);

                var nombre = $"Comparativa_Costeo_{tipoPeriodo}_{filtro.FechaBase:yyyyMMdd}.xlsx";

                return File(
                    stream.ToArray(),
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    nombre);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje = ex.Message,
                    detalle = ex.Message,
                    tipoError = ex.GetType().FullName
                });
            }
            catch (SqlException ex)
            {
                _logger.LogError(
                    ex,
                    "Error SQL al exportar comparativa. Número={Numero}, Línea={Linea}, Procedimiento={Procedimiento}, Servidor={Servidor}",
                    ex.Number,
                    ex.LineNumber,
                    ex.Procedure,
                    ex.Server);

                var esTimeout = ex.Number == -2;

                return StatusCode(esTimeout ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status500InternalServerError,
                    new
                    {
                        ok = false,
                        mensaje = esTimeout
                            ? "La consulta para generar el Excel excedió el tiempo permitido."
                            : "Ocurrió un error SQL al generar el archivo de Excel.",
                        detalle = ex.Message,
                        numeroSql = ex.Number,
                        lineaSql = ex.LineNumber,
                        procedimiento = ex.Procedure,
                        servidor = ex.Server,
                        tipoError = ex.GetType().FullName
                    });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al exportar comparativa de costeo a Excel");

                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    ok = false,
                    mensaje = "No se pudo generar el archivo de Excel.",
                    detalle = ex.Message,
                    tipoError = ex.GetType().FullName
                });
            }
        }


        public sealed class AjustarComparativaCosteoRequest
        {
            public List<string> CodigosEtiqueta { get; set; } = new();
            public int TamanoLote { get; set; } = TamanoLoteAjusteComparativaPredeterminado;
        }

        private static int ObtenerTamanoLoteAjusteComparativa(
            AjustarComparativaCosteoRequest? request)
        {
            var solicitado = request?.TamanoLote ?? TamanoLoteAjusteComparativaPredeterminado;

            if (solicitado <= 0)
                solicitado = TamanoLoteAjusteComparativaPredeterminado;

            return Math.Clamp(
                solicitado,
                100,
                TamanoLoteAjusteComparativaMaximo);
        }

        private static List<string> NormalizarCodigosAjusteComparativa(
            AjustarComparativaCosteoRequest? request)
        {
            var codigos = (request?.CodigosEtiqueta ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (codigos.Count == 0)
                throw new ArgumentException(
                    "No hay códigos de etiqueta pendientes para ajustar.");

            if (codigos.Count > MaximoCodigosAjusteComparativa)
                throw new ArgumentException(
                    $"Por seguridad, solamente se pueden recibir hasta {MaximoCodigosAjusteComparativa:N0} etiquetas por trabajo.");

            var codigoInvalido = codigos.FirstOrDefault(x =>
                x.Length > 100 ||
                x.Contains(',') ||
                x.Contains(';') ||
                x.Any(char.IsControl));

            if (codigoInvalido != null)
            {
                throw new ArgumentException(
                    $"El código de etiqueta '{codigoInvalido}' contiene caracteres no permitidos o excede 100 caracteres.");
            }

            return codigos;
        }

        private static void LimpiarAjustesComparativaAntiguos()
        {
            var limite = DateTime.Now.AddHours(-24);

            foreach (var item in AjustesComparativaTrabajos.ToArray())
            {
                var trabajo = item.Value;
                bool terminado;
                DateTime fechaReferencia;

                lock (trabajo.SyncRoot)
                {
                    terminado = trabajo.Estado == "COMPLETADO" || trabajo.Estado == "ERROR";
                    fechaReferencia = trabajo.FechaFin ?? trabajo.FechaCreacion;
                }

                if (terminado && fechaReferencia < limite)
                    AjustesComparativaTrabajos.TryRemove(item.Key, out _);
            }
        }

        private static async Task EjecutarLoteAjusteComparativaSqlAsync(
            string cadenaP1,
            IReadOnlyList<string> codigosLote,
            CancellationToken cancellationToken)
        {
            if (codigosLote == null || codigosLote.Count == 0)
                return;

            var codigosParametro = string.Join(",", codigosLote);

            using var cn = new SqlConnection(cadenaP1);
            await cn.OpenAsync(cancellationToken);

            if (!string.Equals(cn.Database, "Meat", StringComparison.OrdinalIgnoreCase))
                cn.ChangeDatabase("Meat");

            var comando = new CommandDefinition(
                commandText: "dbo.meat_CostoTIF",
                parameters: new
                {
                    FechaDesde = (DateTime?)null,
                    FechaHasta = (DateTime?)null,
                    CodigosEtiqueta = codigosParametro
                },
                commandType: CommandType.StoredProcedure,
                commandTimeout: 0,
                cancellationToken: cancellationToken);

            await cn.ExecuteAsync(comando);
        }

        private static async Task EjecutarAjusteComparativaSegundoPlanoAsync(
            AjusteComparativaTrabajo trabajo,
            string cadenaP1,
            IReadOnlyList<string> codigos,
            int tamanoLote,
            ILogger<ProcesosCgController> logger)
        {
            var reloj = Stopwatch.StartNew();
            var totalLotes = (int)Math.Ceiling(codigos.Count / (double)tamanoLote);

            lock (trabajo.SyncRoot)
            {
                trabajo.Estado = "EJECUTANDO";
                trabajo.CodigosProcesados = 0;
                trabajo.TamanoLote = tamanoLote;
                trabajo.LoteActual = 0;
                trabajo.TotalLotes = totalLotes;
                trabajo.Mensaje =
                    $"Preparando {totalLotes:N0} lote(s) secuencial(es) de hasta {tamanoLote:N0} etiquetas.";
                trabajo.FechaInicio = DateTime.Now;
            }

            try
            {
                logger.LogWarning(
                    "Inicio de ajuste por lotes. JobId={JobId}, Usuario={Usuario}, Etiquetas={Cantidad}, TamanoLote={TamanoLote}, TotalLotes={TotalLotes}",
                    trabajo.JobId,
                    trabajo.Usuario,
                    trabajo.CodigosSolicitados,
                    tamanoLote,
                    totalLotes);

                for (var indiceLote = 0; indiceLote < totalLotes; indiceLote++)
                {
                    var lote = codigos
                        .Skip(indiceLote * tamanoLote)
                        .Take(tamanoLote)
                        .ToArray();

                    lock (trabajo.SyncRoot)
                    {
                        trabajo.LoteActual = indiceLote + 1;
                        trabajo.Mensaje =
                            $"Procesando lote {trabajo.LoteActual:N0} de {totalLotes:N0}: " +
                            $"{lote.Length:N0} etiqueta(s). " +
                            $"Avance confirmado: {trabajo.CodigosProcesados:N0} de {trabajo.CodigosSolicitados:N0}.";
                    }

                    logger.LogInformation(
                        "Ajuste comparativa. JobId={JobId}, Lote={LoteActual}/{TotalLotes}, EtiquetasLote={EtiquetasLote}, ProcesadasAntes={ProcesadasAntes}",
                        trabajo.JobId,
                        indiceLote + 1,
                        totalLotes,
                        lote.Length,
                        indiceLote * tamanoLote);

                    await EjecutarLoteAjusteComparativaSqlAsync(
                        cadenaP1,
                        lote,
                        CancellationToken.None);

                    lock (trabajo.SyncRoot)
                    {
                        trabajo.CodigosProcesados =
                            Math.Min(
                                trabajo.CodigosSolicitados,
                                trabajo.CodigosProcesados + lote.Length);

                        trabajo.Mensaje =
                            $"Lote {trabajo.LoteActual:N0} de {totalLotes:N0} terminado. " +
                            $"Procesadas {trabajo.CodigosProcesados:N0} de {trabajo.CodigosSolicitados:N0} etiquetas.";
                    }

                    if (indiceLote + 1 < totalLotes && PausaEntreLotesAjusteMs > 0)
                    {
                        await Task.Delay(
                            PausaEntreLotesAjusteMs,
                            CancellationToken.None);
                    }
                }

                reloj.Stop();

                lock (trabajo.SyncRoot)
                {
                    trabajo.Estado = "COMPLETADO";
                    trabajo.CodigosProcesados = trabajo.CodigosSolicitados;
                    trabajo.LoteActual = totalLotes;
                    trabajo.Mensaje =
                        $"El ajuste terminó correctamente en {totalLotes:N0} lote(s) de hasta {tamanoLote:N0} etiquetas.";
                    trabajo.Detalle = "";
                    trabajo.FechaFin = DateTime.Now;
                    trabajo.DuracionMs = reloj.ElapsedMilliseconds;
                }

                logger.LogWarning(
                    "Fin de ajuste por lotes. JobId={JobId}, Usuario={Usuario}, Etiquetas={Cantidad}, TotalLotes={TotalLotes}, DuracionMs={DuracionMs}",
                    trabajo.JobId,
                    trabajo.Usuario,
                    trabajo.CodigosSolicitados,
                    totalLotes,
                    reloj.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                reloj.Stop();

                int loteError;
                int procesados;

                lock (trabajo.SyncRoot)
                {
                    loteError = trabajo.LoteActual;
                    procesados = trabajo.CodigosProcesados;
                    trabajo.Estado = "ERROR";
                    trabajo.Mensaje = ex is SqlException
                        ? $"Ocurrió un error SQL en el lote {loteError:N0} de {totalLotes:N0}."
                        : $"No se pudo ajustar la comparativa en el lote {loteError:N0} de {totalLotes:N0}.";
                    trabajo.Detalle =
                        $"{ex.Message} Procesadas antes del error: {procesados:N0} de {trabajo.CodigosSolicitados:N0}.";
                    trabajo.FechaFin = DateTime.Now;
                    trabajo.DuracionMs = reloj.ElapsedMilliseconds;
                }

                logger.LogError(
                    ex,
                    "Error de ajuste por lotes. JobId={JobId}, Usuario={Usuario}, Lote={LoteActual}/{TotalLotes}, Procesadas={Procesadas}, Etiquetas={Cantidad}",
                    trabajo.JobId,
                    trabajo.Usuario,
                    loteError,
                    totalLotes,
                    procesados,
                    trabajo.CodigosSolicitados);
            }
        }

        [HttpPost("IniciarAjusteComparativaCosteo")]
        public IActionResult IniciarAjusteComparativaCosteo(
            [FromBody] AjustarComparativaCosteoRequest request)
        {
            try
            {
                var codigos = NormalizarCodigosAjusteComparativa(request);
                var tamanoLote = ObtenerTamanoLoteAjusteComparativa(request);
                var totalLotes = (int)Math.Ceiling(codigos.Count / (double)tamanoLote);
                var cadenaP1 = _configuration.GetConnectionString("CadenaMeatP1");

                if (string.IsNullOrWhiteSpace(cadenaP1))
                {
                    throw new InvalidOperationException(
                        "No está configurada la cadena de conexión 'CadenaMeatP1'.");
                }

                LimpiarAjustesComparativaAntiguos();

                var usuario = User?.Identity?.Name ?? "sistema";
                AjusteComparativaTrabajo trabajo;

                lock (AjustesComparativaTrabajosLock)
                {
                    var activo = AjustesComparativaTrabajos.Values.FirstOrDefault(x =>
                    {
                        lock (x.SyncRoot)
                        {
                            return string.Equals(
                                       x.Usuario,
                                       usuario,
                                       StringComparison.OrdinalIgnoreCase) &&
                                   (x.Estado == "PENDIENTE" || x.Estado == "EJECUTANDO");
                        }
                    });

                    if (activo != null)
                    {
                        return StatusCode(StatusCodes.Status409Conflict, new
                        {
                            ok = false,
                            yaExiste = true,
                            jobId = activo.JobId,
                            estado = activo.Estado,
                            codigosSolicitados = activo.CodigosSolicitados,
                            codigosProcesados = activo.CodigosProcesados,
                            tamanoLote = activo.TamanoLote,
                            loteActual = activo.LoteActual,
                            totalLotes = activo.TotalLotes,
                            mensaje = "Ya existe un ajuste de comparativa en proceso para este usuario."
                        });
                    }

                    trabajo = new AjusteComparativaTrabajo
                    {
                        JobId = Guid.NewGuid().ToString("N"),
                        Usuario = usuario,
                        CodigosSolicitados = codigos.Count,
                        CodigosProcesados = 0,
                        TamanoLote = tamanoLote,
                        LoteActual = 0,
                        TotalLotes = totalLotes,
                        Estado = "PENDIENTE",
                        Mensaje =
                            $"El ajuste fue recibido: {totalLotes:N0} lote(s) secuencial(es) de hasta {tamanoLote:N0} etiquetas.",
                        FechaCreacion = DateTime.Now
                    };

                    AjustesComparativaTrabajos[trabajo.JobId] = trabajo;
                }

                var logger = _logger;
                var codigosTrabajo = codigos.ToArray();

                _ = Task.Run(() => EjecutarAjusteComparativaSegundoPlanoAsync(
                    trabajo,
                    cadenaP1,
                    codigosTrabajo,
                    tamanoLote,
                    logger));

                return Accepted(new
                {
                    ok = true,
                    jobId = trabajo.JobId,
                    estado = trabajo.Estado,
                    codigosSolicitados = trabajo.CodigosSolicitados,
                    codigosProcesados = trabajo.CodigosProcesados,
                    tamanoLote = trabajo.TamanoLote,
                    loteActual = trabajo.LoteActual,
                    totalLotes = trabajo.TotalLotes,
                    mensaje =
                        $"El ajuste inició en segundo plano en {trabajo.TotalLotes:N0} lote(s) de hasta {trabajo.TamanoLote:N0} etiquetas. " +
                        "Puedes cerrar el modal o cambiar de pestaña."
                });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { ok = false, mensaje = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "No se pudo iniciar el ajuste de comparativa en segundo plano");

                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    ok = false,
                    mensaje = "No se pudo iniciar el ajuste de la comparativa.",
                    detalle = ex.Message
                });
            }
        }

        [HttpGet("EstadoAjusteComparativaCosteo")]
        public IActionResult EstadoAjusteComparativaCosteo([FromQuery] string jobId)
        {
            LimpiarAjustesComparativaAntiguos();

            jobId = (jobId ?? "").Trim();

            if (string.IsNullOrWhiteSpace(jobId) ||
                !AjustesComparativaTrabajos.TryGetValue(jobId, out var trabajo))
            {
                return NotFound(new
                {
                    ok = false,
                    mensaje = "No se encontró el trabajo de ajuste solicitado. Es posible que la aplicación se haya reiniciado."
                });
            }

            var usuario = User?.Identity?.Name ?? "sistema";

            lock (trabajo.SyncRoot)
            {
                if (!string.Equals(
                        trabajo.Usuario,
                        usuario,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return NotFound(new
                    {
                        ok = false,
                        mensaje = "No se encontró el trabajo de ajuste solicitado."
                    });
                }

                var terminado = trabajo.Estado == "COMPLETADO" || trabajo.Estado == "ERROR";

                return Ok(new
                {
                    ok = true,
                    jobId = trabajo.JobId,
                    estado = trabajo.Estado,
                    terminado,
                    exito = trabajo.Estado == "COMPLETADO",
                    mensaje = trabajo.Mensaje,
                    detalle = trabajo.Detalle,
                    codigosSolicitados = trabajo.CodigosSolicitados,
                    codigosProcesados = trabajo.CodigosProcesados,
                    tamanoLote = trabajo.TamanoLote,
                    loteActual = trabajo.LoteActual,
                    totalLotes = trabajo.TotalLotes,
                    porcentaje = trabajo.CodigosSolicitados <= 0
                        ? 0
                        : Math.Round(
                            trabajo.CodigosProcesados * 100.0 /
                            trabajo.CodigosSolicitados,
                            2),
                    fechaCreacion = trabajo.FechaCreacion,
                    fechaInicio = trabajo.FechaInicio,
                    fechaFin = trabajo.FechaFin,
                    duracionMs = trabajo.DuracionMs
                });
            }
        }


        [HttpPost("AjustarComparativaCosteo")]
        public async Task<IActionResult> AjustarComparativaCosteo(
            [FromBody] AjustarComparativaCosteoRequest request)
        {
            var reloj = Stopwatch.StartNew();

            try
            {
                var codigos = NormalizarCodigosAjusteComparativa(request);
                var tamanoLote = ObtenerTamanoLoteAjusteComparativa(request);
                var totalLotes = (int)Math.Ceiling(codigos.Count / (double)tamanoLote);

                var cadenaP1 = _configuration.GetConnectionString("CadenaMeatP1");

                if (string.IsNullOrWhiteSpace(cadenaP1))
                {
                    throw new InvalidOperationException(
                        "No está configurada la cadena de conexión 'CadenaMeatP1'.");
                }

                var usuario = User?.Identity?.Name ?? "sistema";

                _logger.LogWarning(
                    "Inicio de ajuste síncrono por lotes. Usuario={Usuario}, Etiquetas={Cantidad}, TamanoLote={TamanoLote}, TotalLotes={TotalLotes}",
                    usuario,
                    codigos.Count,
                    tamanoLote,
                    totalLotes);

                for (var indiceLote = 0; indiceLote < totalLotes; indiceLote++)
                {
                    var lote = codigos
                        .Skip(indiceLote * tamanoLote)
                        .Take(tamanoLote)
                        .ToArray();

                    await EjecutarLoteAjusteComparativaSqlAsync(
                        cadenaP1,
                        lote,
                        HttpContext.RequestAborted);

                    if (indiceLote + 1 < totalLotes && PausaEntreLotesAjusteMs > 0)
                    {
                        await Task.Delay(
                            PausaEntreLotesAjusteMs,
                            HttpContext.RequestAborted);
                    }
                }

                reloj.Stop();

                _logger.LogWarning(
                    "Fin de ajuste síncrono por lotes. Usuario={Usuario}, Etiquetas={Cantidad}, TotalLotes={TotalLotes}, DuracionMs={DuracionMs}",
                    usuario,
                    codigos.Count,
                    totalLotes,
                    reloj.ElapsedMilliseconds);

                return Ok(new
                {
                    ok = true,
                    mensaje =
                        $"El procedimiento terminó correctamente en {totalLotes:N0} lote(s) de hasta {tamanoLote:N0} etiquetas.",
                    codigosSolicitados = codigos.Count,
                    codigosProcesados = codigos.Count,
                    tamanoLote,
                    totalLotes,
                    duracionMs = reloj.ElapsedMilliseconds
                });
            }
            catch (SqlException ex)
            {
                reloj.Stop();

                _logger.LogError(
                    ex,
                    "Error SQL al ajustar comparativa. Número={Numero}, Línea={Linea}, Procedimiento={Procedimiento}, Servidor={Servidor}",
                    ex.Number,
                    ex.LineNumber,
                    ex.Procedure,
                    ex.Server);

                var esTimeout = ex.Number == -2;

                return StatusCode(
                    esTimeout
                        ? StatusCodes.Status504GatewayTimeout
                        : StatusCodes.Status500InternalServerError,
                    new
                    {
                        ok = false,
                        mensaje = esTimeout
                            ? "El ajuste de la comparativa excedió el tiempo permitido."
                            : "Ocurrió un error SQL al ajustar la comparativa.",
                        detalle = ex.Message,
                        numeroSql = ex.Number,
                        lineaSql = ex.LineNumber,
                        procedimiento = ex.Procedure,
                        servidor = ex.Server,
                        tipoError = ex.GetType().FullName
                    });
            }
            catch (Exception ex)
            {
                reloj.Stop();

                _logger.LogError(ex, "Error al ajustar comparativa de costeo");

                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    ok = false,
                    mensaje = "No se pudo ajustar la comparativa de costeo.",
                    detalle = ex.Message,
                    tipoError = ex.GetType().FullName
                });
            }
        }

        private async Task<ComparativaCosteoPaginaResultado> ObtenerComparativaCosteoPaginadaAsync(
            ComparativaCosteoConsultaRequest filtro,
            bool exportarTodo = false)
        {
            if (filtro == null)
                throw new ArgumentException("Captura los filtros de la comparativa.");

            var tipoPeriodo = (filtro.TipoPeriodo ?? "").Trim().ToUpperInvariant();

            if (tipoPeriodo != "DIA" && tipoPeriodo != "SEMANA" && tipoPeriodo != "MES")
                throw new ArgumentException("El periodo debe ser Día, Semana o Mes.");

            if (filtro.FechaBase == default)
                throw new ArgumentException("Captura la fecha base de la comparativa.");

            if (filtro.Tolerancia < 0)
                throw new ArgumentException("La tolerancia no puede ser negativa.");

            var estadoCosto = (filtro.EstadoCosto ?? "").Trim().ToUpperInvariant();

            var estadosPermitidos = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "",
                "PENDIENTES",
                "100% MISMO COSTO",
                "COSTO DIFERENTE",
                "SIN COSTO EN TIF",
                "SIN COSTO EN P1",
                "SIN COSTO EN TIF Y P1"
            };

            if (!estadosPermitidos.Contains(estadoCosto))
                throw new ArgumentException("El estado seleccionado no es válido.");

            var pagina = exportarTodo ? 1 : Math.Max(1, filtro.Pagina);
            var tamanoPagina = exportarTodo
                ? 1000000
                : Math.Clamp(filtro.TamanoPagina <= 0 ? 200 : filtro.TamanoPagina, 50, 1000);

            var offset = exportarTodo ? 0 : (pagina - 1) * tamanoPagina;

            var cadenaP1 = _configuration.GetConnectionString("CadenaMeatP1");

            if (string.IsNullOrWhiteSpace(cadenaP1))
                throw new InvalidOperationException(
                    "No está configurada la cadena de conexión 'CadenaMeatP1'.");

            using var cn = new SqlConnection(cadenaP1);

            var sql = @"SET NOCOUNT ON;
 
/*==============================================================
  PARÁMETROS
==============================================================*/
 

DECLARE @FechaInicio date;
DECLARE @FechaFin date;
 
SET @TipoPeriodo = UPPER(LTRIM(RTRIM(@TipoPeriodo)));
 
IF @TipoPeriodo NOT IN ('DIA', 'SEMANA', 'MES')
BEGIN
    THROW 50001, 'El periodo debe ser DIA, SEMANA o MES.', 1;
END;
 
 
/*==============================================================
  CALCULAR RANGO DE FECHAS
==============================================================*/
 
SET @FechaInicio =
    CASE
        WHEN @TipoPeriodo = 'DIA'
            THEN @FechaBase
 
        WHEN @TipoPeriodo = 'SEMANA'
            THEN DATEADD
            (
                DAY,
                -(DATEDIFF(DAY, '19000101', @FechaBase) % 7),
                @FechaBase
            )
 
        WHEN @TipoPeriodo = 'MES'
            THEN DATEFROMPARTS
            (
                YEAR(@FechaBase),
                MONTH(@FechaBase),
                1
            )
    END;
 
SET @FechaFin =
    CASE
        WHEN @TipoPeriodo = 'DIA'
            THEN DATEADD(DAY, 1, @FechaInicio)
 
        WHEN @TipoPeriodo = 'SEMANA'
            THEN DATEADD(DAY, 7, @FechaInicio)
 
        WHEN @TipoPeriodo = 'MES'
            THEN DATEADD(MONTH, 1, @FechaInicio)
    END;
 
 
/*==============================================================
  TABLA TEMPORAL CON DATOS TIF
==============================================================*/
 
DROP TABLE IF EXISTS #TIF;
 
CREATE TABLE #TIF
(
    CodigoEtiqueta varchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
    Lote varchar(250) COLLATE DATABASE_DEFAULT NULL,
    SKU varchar(50) COLLATE DATABASE_DEFAULT NULL,
    Producto varchar(250) COLLATE DATABASE_DEFAULT NULL,
    FechaProduccion date NULL,
    PesoTIF decimal(18,2) NULL,
    CostoTIF decimal(18,2) NULL,
    TieneCostoTIF bit NOT NULL,
    ProduccionIdTIF bigint NULL
);
 
 
/*==============================================================
  CONSULTA REMOTA
 
  OPENQUERY hace que el filtro y los cálculos se ejecuten
  directamente en SERVERTIF.
==============================================================*/
 
DECLARE @ConsultaRemota nvarchar(max);
DECLARE @SQL nvarchar(max);
 
SET @ConsultaRemota = N'
SELECT
    CONVERT(varchar(100), p.CodigoEtiqueta) AS CodigoEtiqueta,
    CONVERT(varchar(250), l.Nombre) AS Lote,
    CONVERT(varchar(50), p.Articulo) AS SKU,
    CONVERT(varchar(250), art.Nombre) AS Producto,
    CONVERT(date, l.FechaProduccion) AS FechaProduccion,
 
    CONVERT
    (
        decimal(18,2),
        ISNULL(p.PesoNeto, 0)
    ) AS PesoTIF,
 
    CONVERT
    (
        decimal(18,2),
        ISNULL
        (
            ROUND
            (
                CASE
                    WHEN c.ProduccionId IS NOT NULL
                        THEN c.CostoUnitario * pc.FactorUnidad
                    ELSE pc.CostoCanal
                END,
                2
            ),
            ISNULL(pcc.Costo, 0)
        )
    ) AS CostoTIF,
 
    CASE
        WHEN pc.ProduccionId IS NULL
             AND pcc.ProduccionId IS NULL
            THEN 0
        ELSE 1
    END AS TieneCostoTIF,
 
    p.ProduccionId AS ProduccionIdTIF
 
FROM TIF_meat.dbo.Produccion p
 
INNER JOIN TIF_meat.dbo.Lote l
    ON p.LoteId = l.LoteId
 
LEFT JOIN TIF_CommerciaNet.dbo.Articulo art
    ON p.Articulo = art.ArticuloId
 
OUTER APPLY
(
    SELECT TOP (1)
        pc1.ProduccionId,
        pc1.FactorUnidad,
        pc1.CostoCanal,
        pc1.FechaHora
    FROM TIF_meat.dbo.ProduccionCosteo pc1
    WHERE pc1.ProduccionId = p.ProduccionId
    ORDER BY pc1.FechaHora DESC
) pc
 
OUTER APPLY
(
    SELECT TOP (1)
        c1.ProduccionId,
        c1.CostoUnitario
    FROM TIF_meat.dbo.Costeo c1
    WHERE c1.ProduccionId = p.ProduccionId
) c
 
OUTER APPLY
(
    SELECT TOP (1)
        pcc1.ProduccionId,
        pcc1.Costo,
        pcc1.FechaHora
    FROM TIF_meat.dbo.ProduccionCosto pcc1
    WHERE pcc1.ProduccionId = p.ProduccionId
      AND pcc1.TipoCostoID = 0
    ORDER BY pcc1.FechaHora DESC
) pcc
 
WHERE
    p.CodigoEtiqueta IS NOT NULL
    AND p.UltimoProcesoId <> 29
    AND l.FechaProduccion >= ''' +
        CONVERT(char(8), @FechaInicio, 112) + N'''
    AND l.FechaProduccion < ''' +
        CONVERT(char(8), @FechaFin, 112) + N'''
';
 
 
/* Insertar resultado remoto en tabla temporal local */
 
SET @SQL = N'
INSERT INTO #TIF
(
    CodigoEtiqueta,
    Lote,
    SKU,
    Producto,
    FechaProduccion,
    PesoTIF,
    CostoTIF,
    TieneCostoTIF,
    ProduccionIdTIF
)
SELECT
    CodigoEtiqueta,
    Lote,
    SKU,
    Producto,
    FechaProduccion,
    PesoTIF,
    CostoTIF,
    TieneCostoTIF,
    ProduccionIdTIF
FROM OPENQUERY
(
    [SERVERTIF],
    ''' + REPLACE(@ConsultaRemota, '''', '''''') + N'''
);';
 
EXEC sys.sp_executesql @SQL;
 
 
/*==============================================================
  ÍNDICE TEMPORAL PARA ACELERAR EL CRUCE CON P1
==============================================================*/
 
CREATE CLUSTERED INDEX IX_TIF_CodigoEtiqueta
    ON #TIF(CodigoEtiqueta);
 
 
/*==============================================================
  COMPARACIÓN TIF CONTRA P1
 
  El INNER JOIN significa:
  solamente devuelve etiquetas que existen en ambos sistemas.
 
  La unión es exclusivamente:
  TIF.CodigoEtiqueta = P1.CodigoEtiqueta
==============================================================*/
 
;WITH Comparacion AS
(
    SELECT
        tif.CodigoEtiqueta,
 
        tif.FechaProduccion AS FechaTIF,
        CONVERT(date, lp1.FechaProduccion) AS FechaP1,
 
        tif.Lote AS LoteTIF,
        CONVERT(varchar(250), lp1.Nombre)
            COLLATE DATABASE_DEFAULT AS LoteP1,
 
        tif.SKU AS SKUTIF,
        CONVERT(varchar(50), p1.Articulo)
            COLLATE DATABASE_DEFAULT AS SKUP1,
 
        tif.Producto AS ProductoTIF,
        CONVERT(varchar(250), artp1.Nombre)
            COLLATE DATABASE_DEFAULT AS ProductoP1,
 
        tif.PesoTIF,
 
        CAST
        (
            ISNULL(p1.PesoNeto, 0)
            AS decimal(18,2)
        ) AS PesoP1,
 
        tif.CostoTIF,
 
        CAST
        (
            ISNULL
            (
                ROUND
                (
                    CASE
                        WHEN cp1.ProduccionId IS NOT NULL
                            THEN cp1.CostoUnitario *
                                 pcp1.FactorUnidad
                        ELSE pcp1.CostoCanal
                    END,
                    2
                ),
                ISNULL(pccp1.Costo, 0)
            )
            AS decimal(18,2)
        ) AS CostoP1,
 
        tif.TieneCostoTIF,
 
        CASE
            WHEN pcp1.ProduccionId IS NULL
                 AND pccp1.ProduccionId IS NULL
                THEN 0
            ELSE 1
        END AS TieneCostoP1,
 
        tif.ProduccionIdTIF,
        p1.ProduccionId AS ProduccionIdP1,
 
        ROW_NUMBER() OVER
        (
            PARTITION BY tif.CodigoEtiqueta
            ORDER BY p1.ProduccionId DESC
        ) AS NumeroRegistro
 
    FROM #TIF tif
 
    INNER JOIN meat.dbo.Produccion p1
        ON p1.CodigoEtiqueta = tif.CodigoEtiqueta
 
    INNER JOIN meat.dbo.Lote lp1
        ON p1.LoteId = lp1.LoteId
 
    LEFT JOIN CommerciaNet.dbo.Articulo artp1
        ON p1.Articulo = artp1.ArticuloId
 
    OUTER APPLY
    (
        SELECT TOP (1)
            pc.ProduccionId,
            pc.FactorUnidad,
            pc.CostoCanal,
            pc.FechaHora
        FROM meat.dbo.ProduccionCosteo pc
        WHERE pc.ProduccionId = p1.ProduccionId
        ORDER BY pc.FechaHora DESC
    ) pcp1
 
    OUTER APPLY
    (
        SELECT TOP (1)
            c.ProduccionId,
            c.CostoUnitario
        FROM meat.dbo.Costeo c
        WHERE c.ProduccionId = p1.ProduccionId
    ) cp1
 
    OUTER APPLY
    (
        SELECT TOP (1)
            pcc.ProduccionId,
            pcc.Costo,
            pcc.FechaHora
        FROM meat.dbo.ProduccionCosto pcc
        WHERE pcc.ProduccionId = p1.ProduccionId
          AND pcc.TipoCostoID = 0
        ORDER BY pcc.FechaHora DESC
    ) pccp1
),
Resultado AS
( 
    SELECT
        
 
        CodigoEtiqueta,
 
        LoteTIF,
        LoteP1,
 
        SKUTIF,
        SKUP1,
 
        ProductoTIF,
        ProductoP1,
 
        PesoTIF,
        PesoP1,
 
        CAST
        (
            PesoP1 - PesoTIF
            AS decimal(18,2)
        ) AS DiferenciaPeso,
 
        CostoTIF,
        CostoP1,
 
        CAST
        (
            CostoP1 - CostoTIF
            AS decimal(18,2)
        ) AS DiferenciaCosto,
 
        CASE
            /* Un costo nulo, cero o negativo NO se considera un costo válido,
               aunque ya exista un registro físico en Costeo/ProduccionCosteo. */
            WHEN ISNULL(CostoTIF, 0) <= 0
                 AND ISNULL(CostoP1, 0) <= 0
                THEN 'SIN COSTO EN TIF Y P1'

            WHEN ISNULL(CostoTIF, 0) <= 0
                THEN 'SIN COSTO EN TIF'

            WHEN ISNULL(CostoP1, 0) <= 0
                THEN 'SIN COSTO EN P1'

            WHEN ABS(CostoP1 - CostoTIF) <= @Tolerancia
                THEN '100% MISMO COSTO'

            ELSE 'COSTO DIFERENTE'
        END AS EstadoCosto,
 
        ProduccionIdTIF,
        ProduccionIdP1,

        FechaTIF
 
FROM Comparacion
 
WHERE NumeroRegistro = 1

)

SELECT *
INTO #Resultado
FROM Resultado;

CREATE CLUSTERED INDEX IX_Resultado_Orden
    ON #Resultado(FechaTIF DESC, CodigoEtiqueta);

CREATE NONCLUSTERED INDEX IX_Resultado_Estado
    ON #Resultado(EstadoCosto)
    INCLUDE (CostoTIF, CostoP1);

DECLARE @EstadoFiltro varchar(50) =
    UPPER(LTRIM(RTRIM(ISNULL(@EstadoCosto, ''))));

/*==============================================================
  1) RESUMEN COMPLETO DEL PERIODO Y DEL FILTRO
==============================================================*/
SELECT
    COUNT_BIG(*) AS TotalGeneral,

    COALESCE(SUM(CONVERT(bigint,
        CASE WHEN EstadoCosto = '100% MISMO COSTO' THEN 1 ELSE 0 END)), 0)
        AS MismoCosto,

    COALESCE(SUM(CONVERT(bigint,
        CASE WHEN EstadoCosto = 'COSTO DIFERENTE' THEN 1 ELSE 0 END)), 0)
        AS CostoDiferente,

    COALESCE(SUM(CONVERT(bigint,
        CASE WHEN EstadoCosto = 'SIN COSTO EN TIF' THEN 1 ELSE 0 END)), 0)
        AS SinCostoTIF,

    COALESCE(SUM(CONVERT(bigint,
        CASE WHEN EstadoCosto = 'SIN COSTO EN P1' THEN 1 ELSE 0 END)), 0)
        AS SinCostoP1,

    COALESCE(SUM(CONVERT(bigint,
        CASE WHEN EstadoCosto = 'SIN COSTO EN TIF Y P1' THEN 1 ELSE 0 END)), 0)
        AS SinCostoAmbos,

    (
        SELECT COUNT_BIG(*)
        FROM #Resultado AS rf
        WHERE
        (
            @EstadoFiltro = ''
            OR
            (
                @EstadoFiltro = 'PENDIENTES'
                AND rf.EstadoCosto <> '100% MISMO COSTO'
            )
            OR
            (
                @EstadoFiltro <> 'PENDIENTES'
                AND rf.EstadoCosto = @EstadoFiltro
            )
        )
    ) AS TotalFiltrado,

    (
        SELECT COUNT_BIG(*)
        FROM
        (
            SELECT DISTINCT ra.CodigoEtiqueta
            FROM #Resultado AS ra
            WHERE
            (
                @EstadoFiltro = ''
                OR
                (
                    @EstadoFiltro = 'PENDIENTES'
                    AND ra.EstadoCosto <> '100% MISMO COSTO'
                )
                OR
                (
                    @EstadoFiltro <> 'PENDIENTES'
                    AND ra.EstadoCosto = @EstadoFiltro
                )
            )
            AND ISNULL(ra.CostoTIF, 0) > 0
            AND
            (
                ISNULL(ra.CostoP1, 0) <= 0
                OR ra.EstadoCosto = 'COSTO DIFERENTE'
            )
        ) AS Ajustables
    ) AS TotalAjustables,

    (
        SELECT COUNT_BIG(*)
        FROM
        (
            SELECT DISTINCT rst.CodigoEtiqueta
            FROM #Resultado AS rst
            WHERE
            (
                @EstadoFiltro = ''
                OR
                (
                    @EstadoFiltro = 'PENDIENTES'
                    AND rst.EstadoCosto <> '100% MISMO COSTO'
                )
                OR
                (
                    @EstadoFiltro <> 'PENDIENTES'
                    AND rst.EstadoCosto = @EstadoFiltro
                )
            )
            AND ISNULL(rst.CostoTIF, 0) <= 0
        ) AS SinCostoOrigen
    ) AS TotalSinCostoTIF
FROM #Resultado;

/*==============================================================
  2) SOLAMENTE LA PÁGINA SOLICITADA
==============================================================*/
SELECT
    CodigoEtiqueta,
    LoteTIF,
    LoteP1,
    SKUTIF,
    SKUP1,
    ProductoTIF,
    ProductoP1,
    PesoTIF,
    PesoP1,
    DiferenciaPeso,
    CostoTIF,
    CostoP1,
    DiferenciaCosto,
    EstadoCosto,
    ProduccionIdTIF,
    ProduccionIdP1,
    FechaTIF
FROM #Resultado
WHERE
(
    @EstadoFiltro = ''
    OR
    (
        @EstadoFiltro = 'PENDIENTES'
        AND EstadoCosto <> '100% MISMO COSTO'
    )
    OR
    (
        @EstadoFiltro <> 'PENDIENTES'
        AND EstadoCosto = @EstadoFiltro
    )
)
ORDER BY
    FechaTIF DESC,
    CodigoEtiqueta
OFFSET @Offset ROWS
FETCH NEXT @TamanoPagina ROWS ONLY
OPTION (RECOMPILE);

/*==============================================================
  3) CÓDIGOS AJUSTABLES DEL FILTRO COMPLETO
     No depende de la página visible.
==============================================================*/
SELECT DISTINCT
    CodigoEtiqueta
FROM #Resultado
WHERE
(
    @EstadoFiltro = ''
    OR
    (
        @EstadoFiltro = 'PENDIENTES'
        AND EstadoCosto <> '100% MISMO COSTO'
    )
    OR
    (
        @EstadoFiltro <> 'PENDIENTES'
        AND EstadoCosto = @EstadoFiltro
    )
)
AND ISNULL(CostoTIF, 0) > 0
AND
(
    ISNULL(CostoP1, 0) <= 0
    OR EstadoCosto = 'COSTO DIFERENTE'
)
ORDER BY CodigoEtiqueta;
";

            var parametros = new
            {
                TipoPeriodo = tipoPeriodo,
                FechaBase = filtro.FechaBase.Date,
                Tolerancia = filtro.Tolerancia,
                EstadoCosto = estadoCosto,
                Offset = offset,
                TamanoPagina = tamanoPagina
            };

            using var multi = await cn.QueryMultipleAsync(
                sql,
                parametros,
                commandTimeout: exportarTodo ? 600 : 300);

            var resumen = await multi.ReadFirstOrDefaultAsync<ComparativaCosteoResumenDbRow>()
                ?? new ComparativaCosteoResumenDbRow();

            var datos = (await multi.ReadAsync<ComparativaCosteoRowVM>()).ToList();
            var codigosAjustables = (await multi.ReadAsync<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var totalPaginas = exportarTodo || resumen.TotalFiltrado <= 0
                ? (resumen.TotalFiltrado > 0 ? 1 : 0)
                : (int)Math.Ceiling(resumen.TotalFiltrado / (double)tamanoPagina);

            if (!exportarTodo && totalPaginas > 0 && pagina > totalPaginas)
            {
                pagina = totalPaginas;
            }

            return new ComparativaCosteoPaginaResultado
            {
                Datos = datos,
                CodigosAjustables = codigosAjustables,
                TotalGeneral = resumen.TotalGeneral,
                TotalFiltrado = resumen.TotalFiltrado,
                MismoCosto = resumen.MismoCosto,
                CostoDiferente = resumen.CostoDiferente,
                SinCostoTIF = resumen.SinCostoTIF,
                SinCostoP1 = resumen.SinCostoP1,
                SinCostoAmbos = resumen.SinCostoAmbos,
                TotalAjustables = resumen.TotalAjustables,
                TotalSinCostoTIF = resumen.TotalSinCostoTIF,
                Pagina = pagina,
                TamanoPagina = tamanoPagina,
                TotalPaginas = totalPaginas,
                LimiteAjustablesExcedido = resumen.TotalAjustables > codigosAjustables.Count
            };
        }


        [HttpPost("EjecutarCosteo")]
        public async Task<IActionResult> EjecutarCosteo(
     [FromBody] Plataforma_CG.ViewModels.CosteoFiltroVM model,
     [FromServices] Plataforma_CG.Services.ICosteoRunnerService runner)
        {
            try
            {
                if (model == null)
                    return BadRequest(new { ok = false, msg = "Modelo vacío." });

                var results = await runner.EjecutarAsync(model, model.Automatico);

                return Ok(new
                {
                    ok = true,
                    total = results.Count,
                    results
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al ejecutar costeo");
                return StatusCode(500, new { ok = false, msg = ex.Message });
            }
        }

        [HttpGet("CosteoBitacora")]
        public async Task<IActionResult> CosteoBitacora(
      int top = 100,
      string source = null,
      string tipoProceso = null,
      DateTime? fechaDesde = null,
      DateTime? fechaHasta = null,
      bool? soloErrores = null,
      bool? soloAutomatico = null)
        {
            try
            {
                using var cn = new SqlConnection(_configuration.GetConnectionString("CadenaMeatTIF"));

                var sql = @"
SELECT TOP (@Top)
    Id,
    FechaEjecucion,
    FechaInicioReal,
    FechaFinReal,
    Source,
    TipoProceso,
    SpEjecutado,
    FechaInicial,
    FechaFinal,
    LoteId,
    TipoCosteoId,
    CONVERT(varchar(5), HoraProgramada, 108) AS HoraProgramada,
    EsAutomatico,
    BrincarSinCosto,
    ContinuarConError,
    Ok,
    Mensaje,
    Usuario,
    ISNULL(Parametros,
        CONCAT(
            'FI=', ISNULL(CONVERT(varchar(10), FechaInicial, 23), 'NULL'),
            ', FF=', ISNULL(CONVERT(varchar(10), FechaFinal, 23), 'NULL'),
            ', LoteId=', ISNULL(CONVERT(varchar(20), LoteId), 'NULL'),
            ', HoraProgramada=', ISNULL(CONVERT(varchar(5), HoraProgramada, 108), 'NULL'),
            ', EsAutomatico=', ISNULL(CONVERT(varchar(5), EsAutomatico), 'NULL'),
            ', BrincarSinCosto=', ISNULL(CONVERT(varchar(5), BrincarSinCosto), 'NULL'),
            ', ContinuarConError=', ISNULL(CONVERT(varchar(5), ContinuarConError), 'NULL')
        )
    ) AS Parametros
FROM dbo.meat_CosteoBitacora
WHERE 1 = 1
  AND (@Source IS NULL OR Source = @Source)
  AND (@TipoProceso IS NULL OR TipoProceso = @TipoProceso)
  AND (@FechaDesde IS NULL OR FechaEjecucion >= @FechaDesde)
  AND (@FechaHasta IS NULL OR FechaEjecucion < DATEADD(DAY, 1, @FechaHasta))
  AND (@SoloErrores IS NULL OR (@SoloErrores = 1 AND Ok = 0) OR (@SoloErrores = 0))
  AND (@SoloAutomatico IS NULL OR (@SoloAutomatico = 1 AND EsAutomatico = 1) OR (@SoloAutomatico = 0))
ORDER BY FechaEjecucion DESC, Id DESC;";

                var rows = await cn.QueryAsync(sql, new
                {
                    Top = top <= 0 ? 100 : top,
                    Source = string.IsNullOrWhiteSpace(source) || source == "ALL" ? null : source.Trim().ToUpper(),
                    TipoProceso = string.IsNullOrWhiteSpace(tipoProceso) || tipoProceso == "AMBOS" ? null : tipoProceso.Trim().ToUpper(),
                    FechaDesde = fechaDesde,
                    FechaHasta = fechaHasta,
                    SoloErrores = soloErrores,
                    SoloAutomatico = soloAutomatico
                });

                return Json(new { ok = true, rows });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar bitácora de costeo");
                return StatusCode(500, new { ok = false, msg = ex.Message });
            }
        }
        [HttpGet("CosteoAutoStatus")]
        public async Task<IActionResult> CosteoAutoStatus()
        {
            try
            {
                using var cn = new SqlConnection(_configuration.GetConnectionString("CadenaMeatTIF"));

                var rows = await cn.QueryAsync(@"
SELECT
    Id,
    Source,
    TipoProceso,
    TipoCosteoId,
    CONVERT(varchar(5), HoraProgramada, 108) AS HoraProgramada,
    BrincarSinCosto,
    ContinuarConError,
    Activo,
    UsuarioAlta,
    FechaAlta
FROM dbo.meat_CosteoProgramado
ORDER BY Source, TipoProceso, FechaAlta DESC, Id DESC;");

                return Json(new { ok = true, rows });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar configuración automática de costeo");
                return StatusCode(500, new { ok = false, msg = ex.Message });
            }
        }

        [HttpPost("CosteoAutoSet")]
        public async Task<IActionResult> CosteoAutoSet(
            [FromForm] string source,
            [FromForm] string tipoProceso,
            [FromForm] int tipoCosteoId,
            [FromForm] string horaProgramada,
            [FromForm] bool brincarSinCosto,
            [FromForm] bool continuarConError,
            [FromForm] bool activo)
        {
            try
            {
                var src = (source ?? "P1").Trim().ToUpper();
                var proc = (tipoProceso ?? "CAJAS").Trim().ToUpper();
                var user = User?.Identity?.Name ?? "sistema";

                using var cn = new SqlConnection(_configuration.GetConnectionString("CadenaMeatTIF"));

                await cn.ExecuteAsync(@"
IF EXISTS (
    SELECT 1
    FROM dbo.meat_CosteoProgramado
    WHERE Source = @Source
      AND TipoProceso = @TipoProceso
)
BEGIN
    UPDATE dbo.meat_CosteoProgramado
       SET TipoCosteoId = @TipoCosteoId,
           HoraProgramada = CAST(@HoraProgramada AS time),
           BrincarSinCosto = @BrincarSinCosto,
           ContinuarConError = @ContinuarConError,
           Activo = @Activo,
           UsuarioModifica = @UsuarioModifica,
           FechaModifica = GETDATE()
     WHERE Source = @Source
       AND TipoProceso = @TipoProceso;
END
ELSE
BEGIN
    INSERT INTO dbo.meat_CosteoProgramado
    (
        Source,
        TipoProceso,
        TipoCosteoId,
        HoraProgramada,
        BrincarSinCosto,
        ContinuarConError,
        Activo,
        UsuarioAlta,
        FechaAlta
    )
    VALUES
    (
        @Source,
        @TipoProceso,
        @TipoCosteoId,
        CAST(@HoraProgramada AS time),
        @BrincarSinCosto,
        @ContinuarConError,
        @Activo,
        @UsuarioAlta,
        GETDATE()
    );
END
", new
                {
                    Source = src,
                    TipoProceso = proc,
                    TipoCosteoId = tipoCosteoId,
                    HoraProgramada = string.IsNullOrWhiteSpace(horaProgramada) ? "18:00" : horaProgramada,
                    BrincarSinCosto = brincarSinCosto,
                    ContinuarConError = continuarConError,
                    Activo = activo,
                    UsuarioAlta = user,
                    UsuarioModifica = user
                });

                return Json(new { ok = true, msg = "Configuración guardada correctamente." });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al guardar programación automática de costeo");
                return StatusCode(500, new { ok = false, msg = ex.Message });
            }
        }

        private async Task<object> EjecutarSpCosteoInterno(
            SqlConnection cn,
            string source,
            string tipoProceso,
            string spName,
            Plataforma_CG.ViewModels.CosteoFiltroVM model,
            bool esAutomatico = false,
            string horaProgramada = null)
        {
            var inicio = DateTime.Now;
            var ok = true;
            var msg = "OK";

            try
            {
                await cn.ExecuteAsync(
                    spName,
                    new
                    {
                        FechaInicial = model.FechaInicial.Date,
                        FechaFinal = model.FechaFinal.Date,
                        TipoCosteoId = model.TipoCosteoId,
                        LoteId = model.LoteId,
                        BrincarSinCosto = model.BrincarSinCosto,
                        ContinuarConError = model.ContinuarConError
                    },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: 0
                );
            }
            catch (Exception ex)
            {
                ok = false;
                msg = ex.Message;
            }

            var fin = DateTime.Now;

            await GuardarBitacoraCosteoAsync(
                source,
                tipoProceso,
                spName,
                model,
                ok,
                msg,
                inicio,
                fin,
                esAutomatico,
                horaProgramada
            );

            return new
            {
                source,
                tipoProceso,
                spEjecutado = spName,
                fechaInicial = model.FechaInicial.ToString("yyyy-MM-dd"),
                fechaFinal = model.FechaFinal.ToString("yyyy-MM-dd"),
                loteId = model.LoteId,
                tipoCosteoId = model.TipoCosteoId,
                horaProgramada,
                esAutomatico,
                brincarSinCosto = model.BrincarSinCosto,
                continuarConError = model.ContinuarConError,
                ok,
                msg,
                inicio,
                fin
            };
        }

        private async Task GuardarBitacoraCosteoAsync(
            string source,
            string tipoProceso,
            string spEjecutado,
            Plataforma_CG.ViewModels.CosteoFiltroVM model,
            bool ok,
            string mensaje,
            DateTime? fechaInicioReal,
            DateTime? fechaFinReal,
            bool esAutomatico,
            string horaProgramada)
        {
            try
            {
                using var cn = new SqlConnection(_configuration.GetConnectionString("CadenaMeatTIF"));

                var usuario = esAutomatico
                    ? "SISTEMA"
                    : (User?.Identity?.Name ?? "sistema");

                var msgFinal = mensaje ?? "";
                if (msgFinal.Length > 2000)
                    msgFinal = msgFinal.Substring(0, 2000);

                await cn.ExecuteAsync(@"
INSERT INTO dbo.meat_CosteoBitacora
(
    FechaEjecucion,
    FechaInicioReal,
    FechaFinReal,
    Source,
    TipoProceso,
    SpEjecutado,
    FechaInicial,
    FechaFinal,
    LoteId,
    TipoCosteoId,
    HoraProgramada,
    EsAutomatico,
    BrincarSinCosto,
    ContinuarConError,
    Ok,
    Mensaje,
    Usuario,
    Parametros
)
VALUES
(
    GETDATE(),
    @FechaInicioReal,
    @FechaFinReal,
    @Source,
    @TipoProceso,
    @SpEjecutado,
    @FechaInicial,
    @FechaFinal,
    @LoteId,
    @TipoCosteoId,
    CAST(@HoraProgramada AS time),
    @EsAutomatico,
    @BrincarSinCosto,
    @ContinuarConError,
    @Ok,
    @Mensaje,
    @Usuario,
    @Parametros
);",
                new
                {
                    FechaInicioReal = fechaInicioReal,
                    FechaFinReal = fechaFinReal,
                    Source = source,
                    TipoProceso = tipoProceso,
                    SpEjecutado = spEjecutado,
                    FechaInicial = model.FechaInicial == default ? (DateTime?)null : model.FechaInicial.Date,
                    FechaFinal = model.FechaFinal == default ? (DateTime?)null : model.FechaFinal.Date,
                    LoteId = model.LoteId,
                    TipoCosteoId = model.TipoCosteoId,
                    HoraProgramada = string.IsNullOrWhiteSpace(horaProgramada) ? null : horaProgramada,
                    EsAutomatico = esAutomatico,
                    BrincarSinCosto = model.BrincarSinCosto,
                    ContinuarConError = model.ContinuarConError,
                    Ok = ok,
                    Mensaje = msgFinal,
                    Usuario = usuario,
                    Parametros =
                        $"FI={model.FechaInicial:yyyy-MM-dd}, " +
                        $"FF={model.FechaFinal:yyyy-MM-dd}, " +
                        $"LoteId={(model.LoteId?.ToString() ?? "NULL")}, " +
                        $"TipoCosteoId={model.TipoCosteoId}, " +
                        $"HoraProgramada={horaProgramada}, " +
                        $"Automatico={esAutomatico}, " +
                        $"BrincarSinCosto={model.BrincarSinCosto}, " +
                        $"ContinuarConError={model.ContinuarConError}"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "No se pudo guardar bitácora de costeo");
            }
        }

        [HttpGet("CamarasInventario")]
        public IActionResult CamarasInventario()
        {
            return View("~/Views/ProcesosCG/CamarasInventario.cshtml");
        }


        // Consulta de avance físico: no modifica FechaInventario ni existencias.
        [HttpGet("AvanceInventarioCamaras")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<IActionResult> AvanceInventarioCamaras(
            string planta = "P1", [FromQuery] string[]? camaras = null,
            DateTime? desde = null, DateTime? hasta = null,
            CancellationToken ct = default)
        {
            if (planta != "P1" && planta != "TIF")
                return BadRequest(new { ok = false, mensaje = "Planta inválida." });
            var seleccion = (camaras ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (seleccion.Length == 0 || seleccion.Length > 200)
                return BadRequest(new { ok = false, mensaje = "Selecciona entre 1 y 200 cámaras." });
            var inicio = (desde ?? DateTime.Today).Date;
            var fin = (hasta ?? inicio).Date;
            if (inicio < new DateTime(2002, 1, 1) || fin < inicio || fin > DateTime.Today)
                return BadRequest(new { ok = false, mensaje = "Rango de fechas inválido." });
            var cs = GetMeatConnectionString(planta);
            if (string.IsNullOrWhiteSpace(cs))
                return StatusCode(500, new { ok = false, mensaje = "No existe conexión para la planta." });
            var dbCommercia = planta == "TIF" ? "TIF_CommerciaNet" : "CommerciaNet";
            var sql = $@"
SELECT p.ProduccionId, p.CodigoEtiqueta, p.Articulo AS Sku,
       p.Almacen AS AlmacenId, a.Nombre AS Almacen,
       p.PesoNeto AS Kg, p.FechaInventario,
       CAST(CASE WHEN p.FechaInventario >= @Inicio
                  AND p.FechaInventario < @FinExclusivo
                 THEN 1 ELSE 0 END AS bit) AS Inventariado
FROM dbo.Produccion p
INNER JOIN {dbCommercia}.dbo.Almacen a ON a.AlmacenId = p.Almacen
WHERE p.Estatus = 1 AND a.Calle <> '.' AND a.Nombre IN @Camaras
ORDER BY a.Nombre, p.Articulo, p.CodigoEtiqueta;";
            try
            {
                using var cn = new SqlConnection(cs);
                var rows = (await cn.QueryAsync(new CommandDefinition(sql,
                    new { Inicio = inicio, FinExclusivo = fin.AddDays(1), Camaras = seleccion },
                    commandTimeout: 60, cancellationToken: ct))).ToList();
                return Json(new { ok = true, rows });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error consultando avance inventario {Planta}", planta);
                return StatusCode(500, new { ok = false, mensaje = "No se pudo consultar el avance de inventario." });
            }
        }

        [HttpGet("ObtenerCamaras")]
        public async Task<IActionResult> ObtenerCamaras(string planta = "P1")
        {
            planta = NormalizeSource(planta);

            var cs = GetMeatConnectionString(planta);

            if (string.IsNullOrWhiteSpace(cs))
                return StatusCode(500, new { ok = false, mensaje = $"No existe cadena para planta {planta}" });

            var dbCommercia = planta == "TIF"
                ? "TIF_CommerciaNet"
                : "CommerciaNet";

            var sql = $@"
SELECT Nombre
FROM {dbCommercia}.dbo.Almacen
WHERE Calle <> '.'
ORDER BY Nombre;";

            using var cn = new SqlConnection(cs);

            var camaras = (await cn.QueryAsync<string>(sql)).ToList();

            return Json(new
            {
                ok = true,
                planta,
                camaras
            });
        }




        // ============================================================
        // INVENTARIO / ETIQUETACION DE ORIGEN TIF
        // ============================================================

        private sealed class EtiquetacionOrigenTifRow
        {
            public string CodigoEtiqueta { get; set; } = "";
            public int? EtiquetacionId { get; set; }
            public string Etiquetacion { get; set; } = "";
        }

        private sealed class InventarioCamaraBaseRow
        {
            public string CodigoEtiqueta { get; set; } = "";
            public string Almacen { get; set; } = "";
            public string Sku { get; set; } = "";
            public string Nombre { get; set; } = "";
            public decimal Kg { get; set; }
            public string LineaId { get; set; } = "";
            public string Estatus { get; set; } = "";
        }

        private sealed class DetalleCamaraInventarioRow
        {
            public long ProduccionId { get; set; }
            public DateTime? Fecha { get; set; }
            public string CodigoEtiqueta { get; set; } = "";
            public string Sku { get; set; } = "";
            public string Producto { get; set; } = "";
            public int? EtiquetacionId { get; set; }
            public string? Etiquetacion { get; set; }
            public decimal Kg { get; set; }
            public string Nombre { get; set; } = "";
            public string Lote { get; set; } = "";
            public string Empaque { get; set; } = "";
            public string Cantidad { get; set; } = "";
            public string Tar { get; set; } = "";
            public string ActTar { get; set; } = "";
            public string Ubic { get; set; } = "";
            public DateTime? FechaIngresoCamara { get; set; }
            public string Reclasificacion { get; set; } = "";
            public DateTime? Fechas_Caducidad { get; set; }
        }

        /// <summary>
        /// Para PLANTA 1 la etiquetación se toma EXCLUSIVAMENTE del origen TIF.
        /// La relación es por CodigoEtiqueta.
        ///
        /// No consulta caja por caja:
        /// - recibe solamente los códigos necesarios de la cámara/SKU actual;
        /// - los consulta por lotes de 1000;
        /// - regresa un diccionario en memoria para cruzarlos rápidamente.
        ///
        /// Si el CodigoEtiqueta no existe en ProduccionEtiquetacionLog de TIF,
        /// no se devuelve etiquetación y NO se usa la etiquetación de P1 como fallback.
        /// </summary>
        private async Task<Dictionary<string, EtiquetacionOrigenTifRow>>
            ObtenerEtiquetacionesOrigenTifAsync(IEnumerable<string> codigos)
        {
            var resultado = new Dictionary<string, EtiquetacionOrigenTifRow>(
                StringComparer.OrdinalIgnoreCase);

            var lista = (codigos ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!lista.Any())
                return resultado;

            var csTif = GetMeatConnectionString("TIF");

            if (string.IsNullOrWhiteSpace(csTif))
                return resultado;

            const string sql = @"
;WITH UltimaEtiquetacion AS
(
    SELECT
        CodigoEtiqueta = LTRIM(RTRIM(pel.CodigoEtiqueta)),
        pel.EtiquetacionId,
        pel.Etiquetacion,
        pel.FechaHoraEvento,
        pel.LogId,
        rn = ROW_NUMBER() OVER
        (
            PARTITION BY pel.CodigoEtiqueta
            ORDER BY
                pel.FechaHoraEvento DESC,
                pel.LogId DESC
        )
    FROM dbo.ProduccionEtiquetacionLog pel
    WHERE pel.CodigoEtiqueta IN @Codigos
)
SELECT
    u.CodigoEtiqueta,
    u.EtiquetacionId,
    Etiquetacion =
        COALESCE
        (
            NULLIF(LTRIM(RTRIM(c.Nombre)), ''),
            NULLIF(LTRIM(RTRIM(u.Etiquetacion)), '')
        )
FROM UltimaEtiquetacion u
LEFT JOIN TIF_CommerciaNet.dbo.COLECTOR c
    ON c.ColectorId = u.EtiquetacionId
   AND c.SistemaId = 'eti'
WHERE
    u.rn = 1
    AND u.EtiquetacionId IS NOT NULL;";

            using var cnTif = new SqlConnection(csTif);
            await cnTif.OpenAsync();

            const int tamanoLote = 1000;

            for (var i = 0; i < lista.Count; i += tamanoLote)
            {
                var lote = lista
                    .Skip(i)
                    .Take(tamanoLote)
                    .ToList();

                var rows = await cnTif.QueryAsync<EtiquetacionOrigenTifRow>(
                    new CommandDefinition(
                        sql,
                        new { Codigos = lote },
                        commandTimeout: 60, cancellationToken: HttpContext.RequestAborted
                    )
                );

                foreach (var row in rows)
                {
                    var codigo = (row.CodigoEtiqueta ?? "").Trim();

                    if (string.IsNullOrWhiteSpace(codigo))
                        continue;

                    // En caso de que por datos históricos hubiera duplicado,
                    // la CTE ya eligió la última etiquetación.
                    resultado[codigo] = row;
                }
            }

            return resultado;
        }


        /// <summary>
        /// Devuelve únicamente los CodigoEtiqueta cuya ULTIMA etiquetación en TIF
        /// corresponde al EtiquetacionId solicitado.
        ///
        /// Se usa para poder buscar una etiquetación en TODAS las cámaras sin
        /// recorrer primero todo el inventario de P1/TIF.
        /// </summary>
        private async Task<HashSet<string>>
            ObtenerCodigosPorEtiquetacionTifAsync(int etiquetacionId)
        {
            var resultado = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            var csTif = GetMeatConnectionString("TIF");

            if (string.IsNullOrWhiteSpace(csTif))
                return resultado;

            const string sql = @"
;WITH Candidatos AS
(
    SELECT
        pel.CodigoEtiqueta
    FROM dbo.ProduccionEtiquetacionLog pel
    WHERE
        pel.EtiquetacionId = @EtiquetacionId
        AND pel.CodigoEtiqueta IS NOT NULL
        AND pel.CodigoEtiqueta <> ''
    GROUP BY
        pel.CodigoEtiqueta
)
SELECT
    CodigoEtiqueta = LTRIM(RTRIM(c.CodigoEtiqueta))
FROM Candidatos c
CROSS APPLY
(
    SELECT TOP (1)
        p2.EtiquetacionId
    FROM dbo.ProduccionEtiquetacionLog p2
    WHERE p2.CodigoEtiqueta = c.CodigoEtiqueta
    ORDER BY
        p2.FechaHoraEvento DESC,
        p2.LogId DESC
) ultimo
WHERE
    ultimo.EtiquetacionId = @EtiquetacionId;";

            using var cnTif = new SqlConnection(csTif);

            var codigos = await cnTif.QueryAsync<string>(
                new CommandDefinition(sql,
                new { EtiquetacionId = etiquetacionId },
                commandTimeout: 120, cancellationToken: HttpContext.RequestAborted));

            foreach (var codigo in codigos)
            {
                var valor = (codigo ?? "").Trim();

                if (!string.IsNullOrWhiteSpace(valor))
                    resultado.Add(valor);
            }

            return resultado;
        }

        private async Task AplicarEtiquetacionOrigenTifAsync(
            IEnumerable<DetalleCamaraInventarioRow> rows)
        {
            var lista = (rows ?? Enumerable.Empty<DetalleCamaraInventarioRow>())
                .ToList();

            if (!lista.Any())
                return;

            var mapa = await ObtenerEtiquetacionesOrigenTifAsync(
                lista.Select(x => x.CodigoEtiqueta));

            foreach (var row in lista)
            {
                var codigo = (row.CodigoEtiqueta ?? "").Trim();

                if (!string.IsNullOrWhiteSpace(codigo) &&
                    mapa.TryGetValue(codigo, out var origen))
                {
                    row.EtiquetacionId = origen.EtiquetacionId;
                    row.Etiquetacion = string.IsNullOrWhiteSpace(origen.Etiquetacion)
                        ? null
                        : origen.Etiquetacion.Trim();
                }
                else
                {
                    // IMPORTANTE:
                    // No existe en TIF => no mostrar etiquetación.
                    // No usar P1 como destino/fallback.
                    row.EtiquetacionId = null;
                    row.Etiquetacion = null;
                }
            }
        }

        [HttpGet("InventarioCamaras")]
        public async Task<IActionResult> InventarioCamaras(
            string planta = "P1",
            string camara = "",
            int? etiquetacionId = null, [FromQuery] string[]? camaras = null)
        {
            try
            {
                planta = NormalizeSource(planta);

                var cs = GetMeatConnectionString(planta);

                if (string.IsNullOrWhiteSpace(cs))
                {
                    return StatusCode(500, new
                    {
                        ok = false,
                        mensaje = $"No existe cadena para planta {planta}"
                    });
                }

                camara = (camara ?? "").Trim();
                var seleccion = (camaras ?? Array.Empty<string>())
                    .Concat(new[] { camara }).Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (seleccion.Length > 200)
                    return BadRequest(new { ok = false, mensaje = "Demasiadas cámaras." });

                /*
                 * REGLA:
                 *
                 * 1) Si hay cámara:
                 *      consulta únicamente esa cámara.
                 *
                 * 2) Si NO hay cámara pero SÍ hay etiquetación:
                 *      busca primero en TIF los CodigoEtiqueta cuya ÚLTIMA
                 *      etiquetación corresponde al filtro y después cruza
                 *      únicamente esos códigos contra el inventario de la planta.
                 *
                 * 3) Si no hay cámara ni etiquetación:
                 *      no hace consulta global pesada.
                 */
                if (seleccion.Length == 0 &&
                    !etiquetacionId.HasValue)
                {
                    return Json(new
                    {
                        ok = true,
                        planta,
                        camara = "",
                        camaraLen = 0,
                        etiquetacionId,
                        busquedaGlobalEtiquetacion = false,
                        total = 0,
                        rows = Array.Empty<object>()
                    });
                }

                var dbCommercia = planta == "TIF"
                    ? "TIF_CommerciaNet"
                    : "CommerciaNet";

                var dbMeat = planta == "TIF"
                    ? "TIF_Meat"
                    : "Meat";

                var prefijoCanal = planta == "TIF"
                    ? "SACT"
                    : "SACC";

                var sqlBase = $@"
SELECT
    Prod.CodigoEtiqueta,
    alm.Nombre AS Almacen,

    CASE
        WHEN SUBSTRING(Prod.CodigoEtiqueta,1,4) = @PrefijoCanal
            THEN ISNULL(MAX(a2.ArticuloId), Prod.Articulo)
        ELSE Prod.Articulo
    END AS Sku,

    CASE
        WHEN SUBSTRING(Prod.CodigoEtiqueta,1,4) = @PrefijoCanal
            THEN ISNULL(MAX(a2.Nombre), a.Nombre)
        ELSE a.Nombre
    END AS Nombre,

    ISNULL(Prod.PesoNeto,0) AS Kg,
    a.LineaId,

    CASE
        WHEN Prod.Estatus = 1 THEN 'Activo'
        ELSE 'No activo'
    END AS Estatus

FROM Produccion Prod

INNER JOIN {dbCommercia}.dbo.Articulo a
    ON Prod.Articulo = a.ArticuloId

INNER JOIN {dbCommercia}.dbo.Almacen alm
    ON Prod.Almacen = alm.AlmacenId

LEFT JOIN {dbMeat}.dbo.CanalDetalle cd
    ON Prod.ProduccionId = cd.ProduccionId

LEFT JOIN {dbCommercia}.dbo.Articulo a2
    ON cd.ClasificacionId = a2.Clasifica1

WHERE
    Prod.Estatus = 1

    {{FILTRO}}

GROUP BY
    Prod.ProduccionId,
    Prod.CodigoEtiqueta,
    Prod.Articulo,
    Prod.PesoNeto,
    alm.Nombre,
    a.Nombre,
    a.LineaId,
    Prod.Estatus;";

                using var cn = new SqlConnection(cs);
                await cn.OpenAsync(HttpContext.RequestAborted);

                var cajas = new List<InventarioCamaraBaseRow>();
                if (!etiquetacionId.HasValue || (planta == "TIF" && seleccion.Length > 0))
                {
                    var baseFiltrada = sqlBase.Replace("{FILTRO}", "AND alm.Nombre IN @Camaras").TrimEnd().TrimEnd(';');
                    var filtroEtqSql = etiquetacionId.HasValue ? @"
                        CROSS APPLY (SELECT TOP (1) pel.EtiquetacionId
                            FROM dbo.ProduccionEtiquetacionLog pel
                            WHERE pel.CodigoEtiqueta = q.CodigoEtiqueta
                            ORDER BY pel.FechaHoraEvento DESC, pel.LogId DESC) e
                        WHERE e.EtiquetacionId = @EtiquetacionId" : "";
                    var sqlResumen = $@"SELECT Almacen, Sku, Nombre, LineaId, Estatus,
                        COUNT(*) AS Cajas, SUM(Kg) AS Kg,
                        CAST(ROUND(AVG(CAST(Kg AS decimal(28,6))),2) AS decimal(28,2)) AS Prom,
                        '-' AS Fecha, '-' AS Ubic, @EtiquetacionId AS EtiquetacionId
                        FROM ({baseFiltrada}) q
                        {filtroEtqSql}
                        GROUP BY Almacen, Sku, Nombre, LineaId, Estatus
                        ORDER BY Almacen, Nombre;";
                    var resumen = (await cn.QueryAsync(new CommandDefinition(sqlResumen,
                        new { Camaras = seleccion, PrefijoCanal = prefijoCanal, EtiquetacionId = etiquetacionId },
                        commandTimeout: 120, cancellationToken: HttpContext.RequestAborted))).ToList();
                    return Json(new { ok = true, servidor = cn.DataSource, bd = cn.Database, planta, camara, camaras = seleccion, camaraLen = camara.Length, etiquetacionId, origenEtiquetacion = "TIF", busquedaGlobalEtiquetacion = false, total = resumen.Count, rows = resumen });
                }

                // ============================================================
                // CASO A: una o varias llamadas por cámara concreta.
                // No se toca ProduccionEtiquetacionLog aquí.
                // ============================================================
                if (seleccion.Length > 0)
                {
                    var sqlCamara = sqlBase.Replace(
                        "{FILTRO}",
                        "AND alm.Nombre IN @Camaras");

                    var rowsCamara =
                        await cn.QueryAsync<InventarioCamaraBaseRow>(
                            new CommandDefinition(sqlCamara,
                            new
                            {
                                Camaras = seleccion,
                                PrefijoCanal = prefijoCanal
                            },
                            commandTimeout: 120, cancellationToken: HttpContext.RequestAborted));

                    cajas.AddRange(rowsCamara);
                }
                // ============================================================
                // CASO B: sin cámara + etiquetación seleccionada.
                // Primero obtenemos SOLO los códigos de esa etiquetación TIF.
                // Después consultamos la planta en lotes para no superar el
                // límite de parámetros de SQL Server.
                // ============================================================
                else if (etiquetacionId.HasValue)
                {
                    var codigosFiltro =
                        await ObtenerCodigosPorEtiquetacionTifAsync(
                            etiquetacionId.Value);

                    if (!codigosFiltro.Any())
                    {
                        return Json(new
                        {
                            ok = true,
                            servidor = cn.DataSource,
                            bd = cn.Database,
                            planta,
                            camara = "",
                            etiquetacionId,
                            origenEtiquetacion = "TIF",
                            busquedaGlobalEtiquetacion = true,
                            total = 0,
                            rows = Array.Empty<object>()
                        });
                    }

                    var sqlCodigos = sqlBase.Replace(
                        "{FILTRO}",
                        "AND Prod.CodigoEtiqueta IN @Codigos");

                    const int tamanoLote = 1000;
                    var listaCodigos = codigosFiltro.ToList();

                    for (var i = 0; i < listaCodigos.Count; i += tamanoLote)
                    {
                        var lote = listaCodigos
                            .Skip(i)
                            .Take(tamanoLote)
                            .ToList();

                        var rowsLote =
                            await cn.QueryAsync<InventarioCamaraBaseRow>(
                                new CommandDefinition(sqlCodigos,
                                new
                                {
                                    Codigos = lote,
                                    PrefijoCanal = prefijoCanal
                                },
                                commandTimeout: 120, cancellationToken: HttpContext.RequestAborted));

                        cajas.AddRange(rowsLote);
                    }
                }

                if (!cajas.Any())
                {
                    return Json(new
                    {
                        ok = true,
                        servidor = cn.DataSource,
                        bd = cn.Database,
                        planta,
                        camara,
                        etiquetacionId,
                        origenEtiquetacion = "TIF",
                        busquedaGlobalEtiquetacion =
                            seleccion.Length == 0 &&
                            etiquetacionId.HasValue,
                        total = 0,
                        rows = Array.Empty<object>()
                    });
                }

                // ============================================================
                // Etiquetación SIEMPRE desde el ORIGEN TIF por CodigoEtiqueta.
                // No usamos la etiquetación destino de P1.
                // ============================================================
                var mapaTif =
                    await ObtenerEtiquetacionesOrigenTifAsync(
                        cajas.Select(x => x.CodigoEtiqueta));

                var cajasConOrigen = cajas
                    .Select(x =>
                    {
                        mapaTif.TryGetValue(
                            (x.CodigoEtiqueta ?? "").Trim(),
                            out var etqTif);

                        return new
                        {
                            Caja = x,
                            Etiquetacion = etqTif
                        };
                    });

                // Si el usuario seleccionó una etiquetación,
                // dejamos únicamente cajas cuya ÚLTIMA etiquetación TIF
                // coincide exactamente con ella.
                if (etiquetacionId.HasValue)
                {
                    cajasConOrigen = cajasConOrigen
                        .Where(x =>
                            x.Etiquetacion?.EtiquetacionId ==
                            etiquetacionId.Value);
                }

                var rows = cajasConOrigen
                    .GroupBy(x => new
                    {
                        x.Caja.Almacen,
                        x.Caja.Sku,
                        x.Caja.Nombre,
                        x.Caja.LineaId,
                        x.Caja.Estatus
                    })
                    .Select(g =>
                    {
                        var etq = etiquetacionId.HasValue
                            ? g.Select(x => x.Etiquetacion)
                                .FirstOrDefault(x => x != null)
                            : null;

                        var kg = g.Sum(x => x.Caja.Kg);
                        var cajasGrupo = g.Count();

                        return new
                        {
                            Fecha = "-",
                            g.Key.Almacen,
                            g.Key.Sku,
                            g.Key.Nombre,

                            EtiquetacionId =
                                etq?.EtiquetacionId,

                            Etiquetacion =
                                etq?.Etiquetacion,

                            Cajas = cajasGrupo,
                            Kg = kg,

                            Prom = cajasGrupo > 0
                                ? Math.Round(kg / cajasGrupo, 2)
                                : 0,

                            g.Key.LineaId,
                            g.Key.Estatus,
                            Ubic = "-"
                        };
                    })
                    .OrderBy(x => x.Almacen)
                    .ThenBy(x => x.Nombre)
                    .ToList();

                return Json(new
                {
                    ok = true,
                    servidor = cn.DataSource,
                    bd = cn.Database,
                    planta,
                    camara,
                    camaraLen = camara.Length,
                    etiquetacionId,
                    origenEtiquetacion = "TIF",

                    // true cuando el usuario no seleccionó cámara y buscó
                    // directamente por etiquetación en toda la planta.
                    busquedaGlobalEtiquetacion =
                        seleccion.Length == 0 &&
                        etiquetacionId.HasValue,

                    total = rows.Count,
                    rows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "InventarioCamaras ERROR. Planta={Planta}, Camara={Camara}, EtiquetacionId={EtiquetacionId}",
                    planta,
                    camara,
                    etiquetacionId);

                return StatusCode(500, new
                {
                    ok = false,
                    mensaje = "Error al consultar inventario por cámara y etiquetación.",
                    error = ex.GetBaseException().Message
                });
            }
        }


        [HttpGet("TrazabilidadCamara")]
        public async Task<IActionResult> TrazabilidadCamara(
            string planta = "P1",
            string sku = "",
            string camara = "")
        {
            try
            {
                planta = NormalizeSource(planta);

                var cs = GetMeatConnectionString(planta);

                if (string.IsNullOrWhiteSpace(cs))
                    return StatusCode(500, new
                    {
                        ok = false,
                        mensaje = $"No existe cadena para planta {planta}"
                    });

                sku = (sku ?? "").Trim();
                camara = (camara ?? "").Trim();

                if (string.IsNullOrWhiteSpace(sku) ||
                    string.IsNullOrWhiteSpace(camara))
                {
                    return Json(new
                    {
                        ok = false,
                        mensaje = "Falta SKU o cámara."
                    });
                }

                var dbCommercia = planta == "TIF"
                    ? "TIF_CommerciaNet"
                    : "CommerciaNet";

                var dbMeat = planta == "TIF"
                    ? "TIF_Meat"
                    : "Meat";

                var prefijoCanal = planta == "TIF"
                    ? "SACT"
                    : "SACC";

                var usaReclasificacion = planta == "TIF";

                var selectReclasificacion = usaReclasificacion
                    ? "ISNULL(logp.ClasificacionPesoCaliente,'-') AS Reclasificacion,"
                    : "'-' AS Reclasificacion,";

                var joinReclasificacion = usaReclasificacion
                    ? @"
LEFT JOIN LogPesoCalienteReclasificacion logp
    ON Prod.ProduccionId = logp.ProduccionId"
                    : "";

                var groupByReclasificacion = usaReclasificacion
                    ? @",
    logp.ClasificacionPesoCaliente"
                    : "";

                // En P1 NO se lee ProduccionEtiquetacionLog de P1.
                // Se deja NULL y después se cruza en lote contra TIF por CodigoEtiqueta.
                var selectEtiquetacion = planta == "TIF"
                    ? @"
    MAX(etq.EtiquetacionId) AS EtiquetacionId,

    MAX(
        NULLIF(
            LTRIM(RTRIM(etq.Etiquetacion)),
            ''
        )
    ) AS Etiquetacion,"
                    : @"
    CAST(NULL AS int) AS EtiquetacionId,
    CAST(NULL AS varchar(250)) AS Etiquetacion,";

                var applyEtiquetacion = planta == "TIF"
                    ? $@"
OUTER APPLY
(
    SELECT TOP (1)
        pel.EtiquetacionId,

        COALESCE(
            NULLIF(LTRIM(RTRIM(col.Nombre)),''),
            NULLIF(LTRIM(RTRIM(pel.Etiquetacion)),''),
            CONVERT(varchar(20),pel.EtiquetacionId)
        ) AS Etiquetacion

    FROM {dbMeat}.dbo.ProduccionEtiquetacionLog pel

    LEFT JOIN {dbCommercia}.dbo.COLECTOR col
        ON col.ColectorId = pel.EtiquetacionId
       AND col.SistemaId = 'eti'

    WHERE pel.CodigoEtiqueta = Prod.CodigoEtiqueta

    ORDER BY
        pel.FechaHoraEvento DESC,
        pel.LogId DESC
) etq"
                    : "";

                var sql = $@"
SELECT
    Prod.ProduccionId AS ProduccionId,
    CONVERT(date, Prod.FechaProduccion) AS Fecha,
    Prod.CodigoEtiqueta,

    CASE
        WHEN SUBSTRING(Prod.CodigoEtiqueta,1,4) = @PrefijoCanal
            THEN ISNULL(artt.ArticuloId, Prod.Articulo)
        ELSE Prod.Articulo
    END AS Sku,

    CASE
        WHEN SUBSTRING(Prod.CodigoEtiqueta,1,4) = @PrefijoCanal
            THEN ISNULL(cn.Nombre, a.Nombre)
        ELSE a.Nombre
    END AS Producto,

    {selectEtiquetacion}

    Prod.PesoNeto AS Kg,
    alm.Nombre,
    lot.Nombre AS Lote,

    ISNULL(STRING_AGG(emp.Nombre,' - '),'-') AS Empaque,

    ISNULL(
        STRING_AGG(
            CONVERT(varchar(50),ct.Cantidad),
            ' - '
        ),
        '-'
    ) AS Cantidad,

    ISNULL(STRING_AGG(tar.Nombre,' - '),'-') AS Tar,

    ISNULL(
        STRING_AGG(
            CONVERT(varchar(50),tar.Estatus),
            ' - '
        ),
        '-'
    ) AS ActTar,

    ISNULL(PR.Referencia,'-') AS Ubic,

    MIN(logIngreso.FechaIngresoCamara) AS FechaIngresoCamara,

    {selectReclasificacion}

    CASE
        WHEN alm.Nombre = 'TIF CAMARA FRESCO'
            THEN DATEADD(
                DAY,
                30,
                CONVERT(date,Prod.FechaProduccion)
            )
        ELSE DATEADD(
            DAY,
            365,
            CONVERT(date,Prod.FechaProduccion)
        )
    END AS Fechas_Caducidad

FROM Produccion Prod

INNER JOIN {dbCommercia}.dbo.Articulo a
    ON Prod.Articulo = a.ArticuloId

INNER JOIN {dbCommercia}.dbo.Almacen alm
    ON Prod.Almacen = alm.AlmacenId

INNER JOIN Lote lot
    ON Prod.LoteId = lot.LoteId

LEFT JOIN {dbMeat}.dbo.CanalDetalle cd
    ON Prod.ProduccionId = cd.ProduccionId

LEFT JOIN {dbMeat}.dbo.Clasificacion cn
    ON cd.ClasificacionId = cn.ClasificacionId

LEFT JOIN {dbCommercia}.dbo.Articulo artt
    ON cn.ClasificacionId = artt.Clasifica1

LEFT JOIN TarimaDetalle tarD
    ON tarD.ProduccionId = Prod.ProduccionId

LEFT JOIN Tarima tar
    ON tar.TarimaId = tarD.TarimaId

-- LEFT JOIN:
-- una caja sin referencia tipo 16 NO debe desaparecer del detalle.
LEFT JOIN ProduccionReferencia PR
    ON PR.ProduccionId = Prod.ProduccionId
   AND PR.TipoReferenciaId = 16

LEFT JOIN {dbMeat}.dbo.CajaTara CT
    ON CT.ProduccionId = Prod.ProduccionId

LEFT JOIN {dbMeat}.dbo.Empaque emp
    ON emp.EmpaqueId = CT.EmpaqueId

OUTER APPLY
(
    SELECT TOP (1)
        pl.FechaHora AS FechaIngresoCamara

    FROM {dbMeat}.dbo.ProduccionLog pl

    WHERE
        pl.ProduccionId = Prod.ProduccionId
        AND pl.CodigoEtiqueta = Prod.CodigoEtiqueta
        AND
        (
            LTRIM(RTRIM(pl.Almacen)) =
                LTRIM(RTRIM(alm.AlmacenId))
            OR
            LTRIM(RTRIM(pl.Almacen)) =
                LTRIM(RTRIM(alm.Nombre))
        )

    ORDER BY
        pl.FechaHora ASC,
        pl.ProduccionLogId ASC
) logIngreso

{applyEtiquetacion}

{joinReclasificacion}

WHERE
    Prod.Estatus = 1

    AND
    (
        CASE
            WHEN SUBSTRING(
                Prod.CodigoEtiqueta,
                1,
                4
            ) = @PrefijoCanal
                THEN ISNULL(
                    artt.ArticuloId,
                    Prod.Articulo
                )
            ELSE Prod.Articulo
        END
    ) = @Sku

    AND alm.Nombre = @Camara

GROUP BY
    Prod.ProduccionId,
    Prod.CodigoEtiqueta,
    Prod.FechaProduccion,
    Prod.Articulo,
    a.Nombre,
    Prod.PesoNeto,
    alm.Nombre,
    alm.AlmacenId,
    lot.Nombre,
    PR.Referencia,
    cn.Nombre,
    artt.ArticuloId
    {groupByReclasificacion}

ORDER BY
    Prod.FechaProduccion DESC,
    Prod.CodigoEtiqueta;";

                using var cnSql = new SqlConnection(cs);

                var rows = (
                    await cnSql.QueryAsync<DetalleCamaraInventarioRow>(
                        sql,
                        new
                        {
                            Sku = sku,
                            Camara = camara,
                            PrefijoCanal = prefijoCanal
                        },
                        commandTimeout: 120
                    )
                ).ToList();

                // P1: sobrescribir EXCLUSIVAMENTE con la etiquetación origen TIF.
                if (planta == "P1")
                {
                    await AplicarEtiquetacionOrigenTifAsync(rows);
                }

                return Json(new
                {
                    ok = true,
                    planta,
                    sku,
                    camara,
                    prefijoCanal,
                    origenEtiquetacion = "TIF",
                    total = rows.Count,
                    rows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "TrazabilidadCamara ERROR. Planta={Planta}, SKU={Sku}, Camara={Camara}",
                    planta,
                    sku,
                    camara);

                return StatusCode(500, new
                {
                    ok = false,
                    mensaje = "Error al consultar trazabilidad.",
                    error = ex.GetBaseException().Message
                });
            }
        }


        [HttpGet("LayoutRackTif")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<IActionResult> LayoutRackTif(string camara = "", string planta = "TIF", CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(camara))
                return BadRequest(new { ok = false, mensaje = "Selecciona una cámara." });
            planta = NormalizeSource(planta);
            var dbCommercia = planta == "TIF" ? "TIF_CommerciaNet" : "CommerciaNet";
            var cs = GetMeatConnectionString(planta);
            var csSigo = _configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(cs) || string.IsNullOrWhiteSpace(csSigo))
                return StatusCode(500, new { ok = false, mensaje = "Falta conexión MEAT o SIGO." });
            try
            {
                using var cn = new SqlConnection(cs);
                var almacenes = (await cn.QueryAsync<string>(new CommandDefinition($@"
SELECT AlmacenId FROM {dbCommercia}.dbo.Almacen WHERE Nombre = @Camara;",
                    new { Camara = camara.Trim() }, cancellationToken: ct))).ToList();
                if (almacenes.Count != 1)
                    return BadRequest(new { ok = false, mensaje = "La cámara no identifica un almacén único en CommerciaNET." });
                var almacen = almacenes[0].Trim();
                // P1 puede no disponer de UbicacionDetalle. El catálogo base sigue siendo la fuente oficial.
                var existeCatalogo = await cn.ExecuteScalarAsync<int>(new CommandDefinition($@"
SELECT CASE WHEN OBJECT_ID(N'{dbCommercia}.dbo.Ubicacion', 'U') IS NOT NULL THEN 1 ELSE 0 END;", cancellationToken: ct));
                var existeDetalle = await cn.ExecuteScalarAsync<int>(new CommandDefinition($@"
SELECT CASE WHEN OBJECT_ID(N'{dbCommercia}.dbo.UbicacionDetalle', 'U') IS NOT NULL THEN 1 ELSE 0 END;", cancellationToken: ct));
                var rows = new List<dynamic>();
                if (existeCatalogo == 1)
                {
                    var sqlCatalogo = existeDetalle == 1 && planta == "TIF" ? $@"
SELECT DISTINCT u.UbicacionId, u.Nombre, u.AlmacenId,
       d.TipoUbicacion, d.ColorCodigo, d.ColorNombre, d.Rack,
       d.Pasillo, d.Posicion, d.Altura, d.Placa, d.LadoFisico
FROM {dbCommercia}.dbo.Ubicacion u
LEFT JOIN {dbCommercia}.dbo.UbicacionDetalle d ON d.UbicacionId = u.UbicacionId
WHERE u.AlmacenId = @Almacen ORDER BY u.UbicacionId;" : $@"
SELECT DISTINCT u.UbicacionId, u.Nombre, u.AlmacenId
FROM {dbCommercia}.dbo.Ubicacion u
WHERE u.AlmacenId = @Almacen ORDER BY u.UbicacionId;";
                    rows = (await cn.QueryAsync(new CommandDefinition(sqlCatalogo,
                        new { Almacen = almacen }, commandTimeout: 30, cancellationToken: ct))).ToList();
                }
                // Alias exclusivamente gráfico: el inventario y catálogo conservan su almacén real.
                // TPT utiliza EXP-TIF de TIFCED. Retirar el alias si son cámaras físicas distintas.
                var almacenLayout = planta == "TIF" && almacen.Equals("TPT", StringComparison.OrdinalIgnoreCase) ? "TIFCED" : almacen;
                using var cnSigo = new SqlConnection(csSigo);
                var layouts = (await cnSigo.QueryAsync<int>(new CommandDefinition(@"
SELECT Id FROM dbo.SurtidoLayoutAlmacen
WHERE CodigoAlmacen = @Almacen AND Activo = 1 AND EsOperativo = 1;",
                    new { Almacen = almacenLayout }, cancellationToken: ct))).ToList();
                if (layouts.Count > 1)
                    return Conflict(new { ok = false, mensaje = "Hay más de un layout operativo para este almacén." });
                if (layouts.Count == 0)
                    return Json(new { ok = true, rows, almacen, almacenLayout, personalizado = false, racks = Array.Empty<object>(), mapa = Array.Empty<object>() });
                using var multi = await cnSigo.QueryMultipleAsync(new CommandDefinition(@"
SELECT Id, CodigoRack, PosX, PosZ, Ancho, Alto, Profundidad, RotacionY, Niveles, PosicionesPorNivel, Orden
FROM dbo.SurtidoRackAlmacen
WHERE LayoutId = @LayoutId AND CodigoAlmacen = @Almacen AND Activo = 1 ORDER BY Orden, Id;
SELECT u.CodigoUbicacion, u.CodigoMapa3D, u.RackId, c.HexColor
FROM dbo.SurtidoUbicacionCatalogo u
INNER JOIN dbo.SurtidoRackAlmacen r ON r.Id = u.RackId AND r.LayoutId = u.LayoutId AND r.CodigoAlmacen = u.CodigoAlmacen AND r.Activo = 1
LEFT JOIN dbo.SurtidoColorAlmacen c ON c.Id = u.ColorAlmacenId AND c.LayoutId = u.LayoutId AND c.CodigoAlmacen = u.CodigoAlmacen AND c.Activo = 1
WHERE u.LayoutId = @LayoutId AND u.CodigoAlmacen = @Almacen AND u.Activo = 1;",
                    new { LayoutId = layouts[0], Almacen = almacenLayout }, commandTimeout: 30, cancellationToken: ct));
                var racks = (await multi.ReadAsync()).ToList();
                var mapa = (await multi.ReadAsync()).ToList();
                return Json(new { ok = true, rows, almacen, almacenLayout, personalizado = true, racks, mapa });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error layout de almacén {Camara}", camara);
                return StatusCode(500, new { ok = false, mensaje = "No se pudo consultar el catálogo CommerciaNET o la geometría de SIGO." });
            }
        }

        [HttpGet("DetalleCamaraCompleta")]
        public async Task<IActionResult> DetalleCamaraCompleta(
            string planta = "P1",
            string camara = "", [FromQuery] string[]? camaras = null, int? etiquetacionId = null)
        {
            try
            {
                planta = NormalizeSource(planta);

                var cs = GetMeatConnectionString(planta);

                if (string.IsNullOrWhiteSpace(cs))
                    return StatusCode(500, new
                    {
                        ok = false,
                        mensaje = $"No existe cadena para planta {planta}"
                    });

                camara = (camara ?? "").Trim();

                var seleccion = (camaras ?? Array.Empty<string>()).Concat(new[] { camara })
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (seleccion.Length > 200)
                    return BadRequest(new { ok = false, mensaje = "Demasiadas cámaras." });
                if (seleccion.Length == 0)
                    return Json(new
                    {
                        ok = false,
                        mensaje = "Falta cámara/almacén."
                    });

                var dbCommercia = planta == "TIF"
                    ? "TIF_CommerciaNet"
                    : "CommerciaNet";

                var dbMeat = planta == "TIF"
                    ? "TIF_Meat"
                    : "Meat";

                var prefijoCanal = planta == "TIF"
                    ? "SACT"
                    : "SACC";

                // En P1 no consultar etiquetación destino.
                var selectEtiquetacion = planta == "TIF"
                    ? @"
    MAX(etq.EtiquetacionId) AS EtiquetacionId,

    MAX(
        NULLIF(
            LTRIM(RTRIM(etq.Etiquetacion)),
            ''
        )
    ) AS Etiquetacion,"
                    : @"
    CAST(NULL AS int) AS EtiquetacionId,
    CAST(NULL AS varchar(250)) AS Etiquetacion,";

                var applyEtiquetacion = planta == "TIF"
                    ? $@"
OUTER APPLY
(
    SELECT TOP (1)
        pel.EtiquetacionId,

        COALESCE(
            NULLIF(LTRIM(RTRIM(col.Nombre)),''),
            NULLIF(LTRIM(RTRIM(pel.Etiquetacion)),''),
            CONVERT(varchar(20),pel.EtiquetacionId)
        ) AS Etiquetacion

    FROM {dbMeat}.dbo.ProduccionEtiquetacionLog pel

    LEFT JOIN {dbCommercia}.dbo.COLECTOR col
        ON col.ColectorId = pel.EtiquetacionId
       AND col.SistemaId = 'eti'

    WHERE pel.CodigoEtiqueta = Prod.CodigoEtiqueta

    ORDER BY
        pel.FechaHoraEvento DESC,
        pel.LogId DESC
) etq"
                    : "";

                var sql = $@"
SELECT
    Prod.ProduccionId AS ProduccionId,
    CONVERT(date, Prod.FechaProduccion) AS Fecha,
    Prod.CodigoEtiqueta,

    CASE
        WHEN SUBSTRING(Prod.CodigoEtiqueta,1,4) = @PrefijoCanal
            THEN ISNULL(artt.ArticuloId, Prod.Articulo)
        ELSE Prod.Articulo
    END AS Sku,

    CASE
        WHEN SUBSTRING(Prod.CodigoEtiqueta,1,4) = @PrefijoCanal
            THEN ISNULL(cn.Nombre, a.Nombre)
        ELSE a.Nombre
    END AS Producto,

    {selectEtiquetacion}

    Prod.PesoNeto AS Kg,
    alm.Nombre,
    lot.Nombre AS Lote,

    ISNULL(STRING_AGG(emp.Nombre,' - '),'-') AS Empaque,

    ISNULL(
        STRING_AGG(
            CONVERT(varchar(50),ct.Cantidad),
            ' - '
        ),
        '-'
    ) AS Cantidad,

    ISNULL(STRING_AGG(tar.Nombre,' - '),'-') AS Tar,

    ISNULL(
        STRING_AGG(
            CONVERT(varchar(50),tar.Estatus),
            ' - '
        ),
        '-'
    ) AS ActTar,

    ISNULL(PR.Referencia,'-') AS Ubic,

    MIN(logIngreso.FechaIngresoCamara) AS FechaIngresoCamara,

    '-' AS Reclasificacion,

    CASE
        WHEN alm.Nombre = 'TIF CAMARA FRESCO'
            THEN DATEADD(
                DAY,
                30,
                CONVERT(date,Prod.FechaProduccion)
            )
        ELSE DATEADD(
            DAY,
            365,
            CONVERT(date,Prod.FechaProduccion)
        )
    END AS Fechas_Caducidad

FROM Produccion Prod

INNER JOIN {dbCommercia}.dbo.Articulo a
    ON Prod.Articulo = a.ArticuloId

INNER JOIN {dbCommercia}.dbo.Almacen alm
    ON Prod.Almacen = alm.AlmacenId

INNER JOIN Lote lot
    ON Prod.LoteId = lot.LoteId

LEFT JOIN {dbMeat}.dbo.CanalDetalle cd
    ON Prod.ProduccionId = cd.ProduccionId

LEFT JOIN {dbMeat}.dbo.Clasificacion cn
    ON cd.ClasificacionId = cn.ClasificacionId

LEFT JOIN {dbCommercia}.dbo.Articulo artt
    ON cn.ClasificacionId = artt.Clasifica1

LEFT JOIN TarimaDetalle tarD
    ON tarD.ProduccionId = Prod.ProduccionId

LEFT JOIN Tarima tar
    ON tar.TarimaId = tarD.TarimaId

LEFT JOIN ProduccionReferencia PR
    ON PR.ProduccionId = Prod.ProduccionId
   AND PR.TipoReferenciaId = 16

LEFT JOIN {dbMeat}.dbo.CajaTara CT
    ON CT.ProduccionId = Prod.ProduccionId

LEFT JOIN {dbMeat}.dbo.Empaque emp
    ON emp.EmpaqueId = CT.EmpaqueId

OUTER APPLY
(
    SELECT TOP (1)
        pl.FechaHora AS FechaIngresoCamara

    FROM {dbMeat}.dbo.ProduccionLog pl

    WHERE
        pl.ProduccionId = Prod.ProduccionId
        AND pl.CodigoEtiqueta = Prod.CodigoEtiqueta
        AND
        (
            LTRIM(RTRIM(pl.Almacen)) =
                LTRIM(RTRIM(alm.AlmacenId))
            OR
            LTRIM(RTRIM(pl.Almacen)) =
                LTRIM(RTRIM(alm.Nombre))
        )

    ORDER BY
        pl.FechaHora ASC,
        pl.ProduccionLogId ASC
) logIngreso

{applyEtiquetacion}

WHERE
    Prod.Estatus = 1
    AND alm.Nombre IN @Camaras
    {(planta == "TIF" && etiquetacionId.HasValue ? "AND etq.EtiquetacionId = @EtiquetacionId" : "")}

GROUP BY
    Prod.ProduccionId,
    Prod.CodigoEtiqueta,
    Prod.FechaProduccion,
    Prod.Articulo,
    a.Nombre,
    Prod.PesoNeto,
    alm.Nombre,
    alm.AlmacenId,
    lot.Nombre,
    PR.Referencia,
    cn.Nombre,
    artt.ArticuloId

ORDER BY
    PR.Referencia,
    Producto,
    Prod.FechaProduccion DESC;";

                using var cnSql = new SqlConnection(cs);

                var rows = (
                    await cnSql.QueryAsync<DetalleCamaraInventarioRow>(
                        new CommandDefinition(sql,
                        new
                        {
                            Camaras = seleccion,
                            EtiquetacionId = etiquetacionId,
                            PrefijoCanal = prefijoCanal
                        },
                        commandTimeout: 120, cancellationToken: HttpContext.RequestAborted)
                    )
                ).ToList();

                // P1: tomar exclusivamente la etiquetación original de TIF.
                if (planta == "P1")
                {
                    await AplicarEtiquetacionOrigenTifAsync(rows);
                }

                if (etiquetacionId.HasValue)
                    rows = rows.Where(x => x.EtiquetacionId == etiquetacionId.Value).ToList();

                return Json(new
                {
                    ok = true,
                    planta,
                    camara,
                    camaras = seleccion,
                    origenEtiquetacion = "TIF",
                    total = rows.Count,
                    rows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "DetalleCamaraCompleta ERROR. Planta={Planta}, Camara={Camara}",
                    planta,
                    camara);

                return StatusCode(500, new
                {
                    ok = false,
                    mensaje = "Error al consultar detalle completo de la cámara.",
                    error = ex.GetBaseException().Message
                });
            }
        }


        // ========================= AVISOS MOVILIZACION SENASICA =========================
        // Fuente oficial: ConnectionStrings:CadenaMeatTIF
        // Requiere la vista SQL: dbo.vw_AvisosMovilizacion_TIF

        public sealed class AvisosMovilizacionSenasicaRequest
        {
            public string Source { get; set; } = "TIF";
            public string CorreoMedico { get; set; } = "";
            public string Comentarios { get; set; } = "";
            public List<string> Solicitudes { get; set; } = new();
            public List<string> Referencias { get; set; } = new();
        }

        public sealed class AvisoMovilizacionTifRow
        {
            public string Planta { get; set; } = "";
            public string Solicitud_Surtido_Id { get; set; } = "";
            public string Venta { get; set; } = "";
            public string Cliente { get; set; } = "";
            public DateTime? Fecha_Venta { get; set; }
            public string Sku { get; set; } = "";
            public string Producto { get; set; } = "";
            public string Lote { get; set; } = "";
            public DateTime? Fecha_Sacrificio { get; set; }
            public DateTime? Fecha_Produccion { get; set; }
            public DateTime? Fecha_Caducidad { get; set; }
            public int Cuenta_De_Etiqueta { get; set; }
            public decimal Suma_De_Kg { get; set; }

            public string FechaVentaTxt => Fecha_Venta?.ToString("dd/MM/yyyy") ?? "";
            public string FechaSacrificioTxt => Fecha_Sacrificio?.ToString("dd/MM/yyyy") ?? "";
            public string FechaProduccionTxt => Fecha_Produccion?.ToString("dd/MM/yyyy") ?? "";
            public string FechaCaducidadTxt => Fecha_Caducidad?.ToString("dd/MM/yyyy") ?? "";
        }

        public sealed class AvisosMovilizacionPdfVM
        {
            public DateTime FechaGeneracion { get; set; } = DateTime.Now;
            public string Comentarios { get; set; } = "";
            public string Usuario { get; set; } = "";
            public List<AvisoMovilizacionTifRow> Rows { get; set; } = new();

            public int TotalSolicitudes => Rows.Select(x => x.Solicitud_Surtido_Id).Distinct().Count();
            public int TotalCajas => Rows.Sum(x => x.Cuenta_De_Etiqueta);
            public decimal TotalKg => Rows.Sum(x => x.Suma_De_Kg);
        }


        [HttpGet("AvisosMovilizacionPdf")]
        [RevisarPermiso("AVISOS_PDF", "LEER")]
        public async Task<IActionResult> AvisosMovilizacionPdf(
            [FromQuery] string ids,
            [FromQuery] string comentarios = "",
            [FromQuery] DateTime? desde = null,
            [FromQuery] DateTime? hasta = null,
            [FromQuery] string cliente = "",
            [FromQuery] string venta = "",
            [FromQuery] string lote = "",
            [FromQuery] string source = "TIF",
            [FromQuery] string planta = "",
            [FromQuery] string origen = "")
        {
            source = ResolveAvisosSource(source, planta, origen);

            try
            {
                var solicitudes = ParseSolicitudesAvisos(ids);

                if (!solicitudes.Any())
                    return BadRequest("No se recibieron solicitudes válidas para generar el aviso.");

                if (solicitudes.Count > 50)
                    return BadRequest("Selecciona máximo 50 solicitudes por PDF para evitar tiempo de espera.");

                var rowsRaw = await ObtenerDetalleAvisosMovilizacionAsync(
                    solicitudes,
                    source,
                    desde,
                    hasta,
                    cliente,
                    venta,
                    lote
                );

                if (rowsRaw == null || !rowsRaw.Any())
                    return NotFound($"No se encontró información para las solicitudes seleccionadas en {GetAvisosSourceLabel(source)}.");

                /*
                 * P1 puede devolver una fila por etiqueta/caja.
                 * Antes de construir el PDF se consolida por:
                 * solicitud + SKU + producto + lote + fechas.
                 *
                 * Esto hace que P1 tenga exactamente el mismo comportamiento
                 * visual que TIF: una partida consolidada con cajas y kg sumados.
                 */
                var rows = AgruparDetalleAvisosParaPdf(rowsRaw);

                var vm = new Plataforma_CG.ViewModels.AvisosMovilizacionPdfVM
                {
                    FechaGeneracion = DateTime.Now,
                    Comentarios = comentarios ?? "",
                    Usuario = User?.Identity?.Name ?? "",
                    Rows = rows
                };

                ViewBag.Source = source;
                ViewBag.Planta = GetAvisosSourceLabel(source);

                return View("~/Views/ProcesosCG/AvisosMovilizacionPdf.cshtml", vm);
            }
            catch (SqlException ex) when (ex.Number == -2)
            {
                _logger.LogError(ex, "Timeout SQL al generar AvisosMovilizacionPdf. Ids={Ids} Source={Source}", ids, source);

                return StatusCode(504,
                    $"Timeout SQL al consultar avisos de movilización para {GetAvisosSourceLabel(source)}.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al generar AvisosMovilizacionPdf. Ids={Ids} Source={Source}", ids, source);
                return StatusCode(500, "Error al generar el aviso de movilización: " + ex.Message);
            }
        }


        private static List<AvisoMovilizacionDetalleVM> AgruparDetalleAvisosParaPdf(
            IEnumerable<AvisoMovilizacionDetalleVM> source)
        {
            static string Normalizar(string value)
                => (value ?? "").Trim().ToUpperInvariant();

            return (source ?? Enumerable.Empty<AvisoMovilizacionDetalleVM>())
                .GroupBy(x => new
                {
                    Planta = Normalizar(x.Planta),
                    Solicitud = Normalizar(x.SolicitudSurtidoId),
                    Venta = Normalizar(x.Venta),
                    Cliente = Normalizar(x.Cliente),
                    FechaVenta = x.FechaVenta?.Date,

                    Sku = Normalizar(x.Sku),
                    Producto = Normalizar(x.Producto),
                    Lote = Normalizar(x.Lote),

                    FechaSacrificio = x.FechaSacrificio?.Date,
                    FechaProduccion = x.FechaProduccion?.Date,
                    FechaCaducidad = x.FechaCaducidad?.Date
                })
                .Select(g =>
                {
                    var primero = g.First();

                    return new AvisoMovilizacionDetalleVM
                    {
                        Planta = (primero.Planta ?? "").Trim(),
                        SolicitudSurtidoId = (primero.SolicitudSurtidoId ?? "").Trim(),
                        Venta = (primero.Venta ?? "").Trim(),
                        Cliente = (primero.Cliente ?? "").Trim(),
                        FechaVenta = g.Key.FechaVenta,

                        Sku = (primero.Sku ?? "").Trim(),
                        Producto = (primero.Producto ?? "").Trim(),
                        Lote = (primero.Lote ?? "").Trim(),

                        FechaSacrificio = g.Key.FechaSacrificio,
                        FechaProduccion = g.Key.FechaProduccion,
                        FechaCaducidad = g.Key.FechaCaducidad,

                        CuentaDeEtiqueta = g.Sum(x => x.CuentaDeEtiqueta),
                        SumaDeKg = g.Sum(x => x.SumaDeKg)
                    };
                })
                .OrderBy(x => x.FechaVenta)
                .ThenBy(x => x.SolicitudSurtidoId)
                .ThenBy(x => x.Sku)
                .ThenBy(x => x.Producto)
                .ThenBy(x => x.Lote)
                .ThenBy(x => x.FechaProduccion)
                .ThenBy(x => x.FechaCaducidad)
                .ToList();
        }


        private static List<string> ParseSolicitudesAviso(string ids)
        {
            return (ids ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async Task<List<AvisoMovilizacionTifRow>> ObtenerAvisosMovilizacionTifAsync(IEnumerable<int> solicitudes)
        {
            var ids = (solicitudes ?? Array.Empty<int>())
                .Where(x => x > 0)
                .Distinct()
                .ToList();

            if (!ids.Any())
                return new List<AvisoMovilizacionTifRow>();

            var cs = _configuration.GetConnectionString("CadenaMeatTIF");

            if (string.IsNullOrWhiteSpace(cs))
                throw new Exception("No existe la cadena de conexión 'CadenaMeatTIF' en appsettings.");

            const string sql = @"
SELECT
    planta AS Planta,
    CONVERT(nvarchar(50), solicitud_surtido_id) AS Solicitud_Surtido_Id,
    venta AS Venta,
    cliente AS Cliente,
    fecha_venta AS Fecha_Venta,
    sku AS Sku,
    producto AS Producto,
    lote AS Lote,
    fecha_sacrificio AS Fecha_Sacrificio,
    fecha_produccion AS Fecha_Produccion,
    fecha_caducidad AS Fecha_Caducidad,
    cuenta_de_etiqueta AS Cuenta_De_Etiqueta,
    suma_de_kg AS Suma_De_Kg
FROM dbo.vw_AvisosMovilizacion_TIF
WHERE solicitud_surtido_id IN @Solicitudes
ORDER BY
    fecha_venta,
    venta,
    cliente,
    sku,
    producto,
    lote,
    fecha_produccion,
    fecha_caducidad
OPTION (RECOMPILE);";

            using var cn = new SqlConnection(cs);

            var rows = await cn.QueryAsync<AvisoMovilizacionTifRow>(
                new CommandDefinition(
                    sql,
                    new { Solicitudes = ids },
                    commandTimeout: 180
                )
            );

            return rows.ToList();
        }

        private static string BuildAvisosMovilizacionHtml(
            List<AvisoMovilizacionTifRow> rows,
            string comentarios,
            string usuario)
        {
            static string H(string value)
                => System.Net.WebUtility.HtmlEncode(value ?? "");

            var totalSolicitudes = rows.Select(x => x.Solicitud_Surtido_Id).Distinct().Count();
            var totalCajas = rows.Sum(x => x.Cuenta_De_Etiqueta);
            var totalKg = rows.Sum(x => x.Suma_De_Kg);
            var plantaTitulo = rows.FirstOrDefault()?.Planta ?? "Planta TIF";

            var sb = new System.Text.StringBuilder();

            sb.Append($@"
<html>
<head>
<meta charset=""utf-8"">
<style>
    body {{ font-family: Arial, Helvetica, sans-serif; color:#222; font-size:12px; }}
    h2 {{ color:#8b0000; margin-bottom:4px; }}
    .muted {{ color:#666; }}
    .summary {{ margin:12px 0; padding:10px; background:#f7eeee; border:1px solid #c99; }}
    table {{ border-collapse:collapse; width:100%; }}
    th {{ background:#8b0000; color:#fff; padding:6px; border:1px solid #6b0000; }}
    td {{ padding:5px; border:1px solid #ddd; }}
    .right {{ text-align:right; }}
</style>
</head>
<body>
    <h2>Avisos de movilización {H(plantaTitulo)}</h2>
    <div class=""muted"">Generado: {DateTime.Now:dd/MM/yyyy HH:mm} | Usuario: {H(usuario)}</div>

    <div class=""summary"">
        <strong>Total solicitudes:</strong> {totalSolicitudes}<br>
        <strong>Total cajas:</strong> {totalCajas:N0}<br>
        <strong>Total kg:</strong> {totalKg}
    </div>");

            if (!string.IsNullOrWhiteSpace(comentarios))
            {
                sb.Append($@"
    <div class=""summary"">
        <strong>Comentarios:</strong><br>
        {H(comentarios)}
    </div>");
            }

            sb.Append(@"
    <table>
        <thead>
            <tr>
                <th>Solicitud</th>
                <th>Venta</th>
                <th>Cliente</th>
                <th>Fecha venta</th>
                <th>SKU</th>
                <th>Producto</th>
                <th>Lote</th>
                <th>F. sacrificio</th>
                <th>F. producción</th>
                <th>F. caducidad</th>
                <th>Cajas</th>
                <th>Kg</th>
            </tr>
        </thead>
        <tbody>");

            foreach (var r in rows)
            {
                sb.Append($@"
            <tr>
                <td>{H(r.Solicitud_Surtido_Id)}</td>
                <td>{H(r.Venta)}</td>
                <td>{H(r.Cliente)}</td>
                <td>{H(r.FechaVentaTxt)}</td>
                <td>{H(r.Sku)}</td>
                <td>{H(r.Producto)}</td>
                <td>{H(r.Lote)}</td>
                <td>{H(r.FechaSacrificioTxt)}</td>
                <td>{H(r.FechaProduccionTxt)}</td>
                <td>{H(r.FechaCaducidadTxt)}</td>
                <td class=""right"">{r.Cuenta_De_Etiqueta:N0}</td>
                <td class=""right"">{r.Suma_De_Kg}</td>
            </tr>");
            }

            sb.Append(@"
        </tbody>
    </table>
</body>
</html>");

            return sb.ToString();
        }

        private static byte[] CrearExcelAvisosMovilizacion(List<AvisoMovilizacionTifRow> rows)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Avisos");

            var headers = new[]
            {
                "Planta",
                "Solicitud",
                "Venta",
                "Cliente",
                "Fecha venta",
                "SKU",
                "Producto",
                "Lote",
                "Fecha sacrificio",
                "Fecha producción",
                "Fecha caducidad",
                "Cajas",
                "Kg"
            };

            for (int c = 0; c < headers.Length; c++)
            {
                ws.Cell(1, c + 1).Value = headers[c];
                ws.Cell(1, c + 1).Style.Font.Bold = true;
            }

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var row = i + 2;

                ws.Cell(row, 1).Value = r.Planta;
                ws.Cell(row, 2).Value = r.Solicitud_Surtido_Id;
                ws.Cell(row, 3).Value = r.Venta;
                ws.Cell(row, 4).Value = r.Cliente;
                ws.Cell(row, 5).Value = r.Fecha_Venta;
                ws.Cell(row, 6).Value = r.Sku;
                ws.Cell(row, 7).Value = r.Producto;
                ws.Cell(row, 8).Value = r.Lote;
                ws.Cell(row, 9).Value = r.Fecha_Sacrificio;
                ws.Cell(row, 10).Value = r.Fecha_Produccion;
                ws.Cell(row, 11).Value = r.Fecha_Caducidad;
                ws.Cell(row, 12).Value = r.Cuenta_De_Etiqueta;
                ws.Cell(row, 13).Value = r.Suma_De_Kg;
            }

            ws.Columns().AdjustToContents();

            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            return ms.ToArray();
        }

        private async Task EnviarCorreoAvisosSenasicaAsync(
            string destinatarios,
            string asunto,
            string html,
            byte[] attachmentBytes,
            string attachmentFileName)
        {
            var host = (_configuration["Smtp:Host"] ?? "").Trim();

            if (string.IsNullOrWhiteSpace(host))
                throw new Exception("No existe configuración Smtp:Host en appsettings.");

            var from = (_configuration["Smtp:From"] ?? "").Trim();
            var user = (_configuration["Smtp:User"] ?? "").Trim();
            var password = _configuration["Smtp:Password"] ?? "";

            if (string.IsNullOrWhiteSpace(from))
                from = user;

            if (string.IsNullOrWhiteSpace(from))
                throw new Exception("No existe configuración Smtp:From o Smtp:User en appsettings.");

            var port = 587;
            if (int.TryParse(_configuration["Smtp:Port"], out var p))
                port = p;

            var enableSsl = true;
            if (bool.TryParse(_configuration["Smtp:EnableSsl"], out var ssl))
                enableSsl = ssl;

            using var msg = new System.Net.Mail.MailMessage();
            msg.From = new System.Net.Mail.MailAddress(from);
            msg.Subject = asunto;
            msg.Body = html;
            msg.IsBodyHtml = true;

            foreach (var email in SplitEmails(destinatarios))
                msg.To.Add(email);

            if (msg.To.Count == 0)
                throw new Exception("No hay destinatarios válidos para enviar el aviso.");

            using var ms = new MemoryStream(attachmentBytes ?? Array.Empty<byte>());
            using var att = new System.Net.Mail.Attachment(
                ms,
                attachmentFileName,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            );

            msg.Attachments.Add(att);

            using var smtp = new System.Net.Mail.SmtpClient(host, port);
            smtp.EnableSsl = enableSsl;

            if (!string.IsNullOrWhiteSpace(user))
            {
                smtp.Credentials = new System.Net.NetworkCredential(user, password);
            }

            await smtp.SendMailAsync(msg);
        }

        private static IEnumerable<string> SplitEmails(string raw)
        {
            return (raw ?? "")
                .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(x => !string.IsNullOrWhiteSpace(x));
        }


        // =======================================================
        // PDF ORDEN DE VENTA / REMISION
        // INDIVIDUAL + CONSOLIDADO POR CLIENTE
        // =======================================================

        public sealed class OrdenVentaPdfAgrupadoRequest
        {
            public string Source { get; set; } = "P1";
            public string OrigenDatos { get; set; } = "remision";
            public string Comentarios { get; set; } = "";
            public List<OrdenVentaPdfAgrupadoItemRequest> Registros { get; set; } = new();
        }

        public sealed class OrdenVentaPdfAgrupadoItemRequest
        {
            public string SolicitudId { get; set; } = "";
            public string Referencia { get; set; } = "";
            public string Cliente { get; set; } = "";
        }

        // =======================================================
        // PDF INDIVIDUAL
        // Conserva el comportamiento anterior.
        // =======================================================
        [HttpGet("OrdenVentaPdf")]
        public async Task<IActionResult> OrdenVentaPdf(
            string id,
            string referencia,
            string source = "P1",
            string origenDatos = "remision",
            string comentarios = "")
        {
            origenDatos = (origenDatos ?? "remision").Trim().ToLowerInvariant();

            try
            {
                OrdenVentaPdfVm? header;

                if (origenDatos == "remision")
                {
                    header = await ConstruirOrdenVentaPdfDesdeJsonRemisionAsync(
                        id,
                        referencia,
                        source,
                        comentarios
                    );
                }
                else
                {
                    header = await ConstruirOrdenVentaPdfDesdeOrdenVentaAsync(
                        id,
                        source,
                        comentarios
                    );
                }

                if (header == null)
                    return NotFound("No se encontró información para generar el PDF.");

                return View("OrdenVentaPdf", header);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return NotFound(ex.Message);
            }
        }

        // =======================================================
        // PDF CONSOLIDADO DE UN SOLO CLIENTE
        // =======================================================
        [HttpPost("OrdenVentaPdfAgrupadoCliente")]
        public async Task<IActionResult> OrdenVentaPdfAgrupadoCliente(
            [FromBody] OrdenVentaPdfAgrupadoRequest request)
        {
            try
            {
                if (request == null)
                    return BadRequest("No se recibió la solicitud.");

                if (request.Registros == null || request.Registros.Count == 0)
                    return BadRequest("No se recibieron registros para consolidar.");

                var source = string.IsNullOrWhiteSpace(request.Source)
                    ? "P1"
                    : request.Source.Trim();

                var origenDatos = string.IsNullOrWhiteSpace(request.OrigenDatos)
                    ? "remision"
                    : request.OrigenDatos.Trim().ToLowerInvariant();

                var documentos = new List<OrdenVentaPdfVm>();

                foreach (var item in request.Registros)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Referencia))
                        continue;

                    OrdenVentaPdfVm? documento;

                    if (origenDatos == "remision")
                    {
                        documento = await ConstruirOrdenVentaPdfDesdeJsonRemisionAsync(
                            item.SolicitudId,
                            item.Referencia,
                            source,
                            request.Comentarios
                        );
                    }
                    else
                    {
                        documento = await ConstruirOrdenVentaPdfDesdeOrdenVentaAsync(
                            item.SolicitudId,
                            source,
                            request.Comentarios
                        );
                    }

                    if (documento != null)
                        documentos.Add(documento);
                }

                if (!documentos.Any())
                    return NotFound("No se encontró información para los registros seleccionados.");

                // Validar en servidor que todo el grupo corresponda al mismo cliente.
                var clientesReales = documentos
                    .Select(x => (x.Cliente ?? "").Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (clientesReales.Count > 1)
                {
                    return BadRequest(
                        "Los registros recibidos pertenecen a diferentes clientes. " +
                        "Cada cliente debe consolidarse por separado."
                    );
                }

                var primero = documentos.First();

                var todasLasLineas = documentos
                    .Where(x => x.Lineas != null)
                    .SelectMany(x => x.Lineas)
                    .ToList();

                if (!todasLasLineas.Any())
                    return NotFound("Los registros seleccionados no contienen partidas.");

                /*
                 * Consolida mismo SKU + mismo precio.
                 * Si el precio es distinto, se conserva una línea separada.
                 */
                var lineasConsolidadas = todasLasLineas
                    .GroupBy(x => new
                    {
                        ProductoCodigo = (x.ProductoCodigo ?? "").Trim().ToUpperInvariant(),
                        Precio = x.Precio
                    })
                    .Select(grupo =>
                    {
                        var primeraLinea = grupo.First();

                        return new OrdenVentaPdfLineaVm
                        {
                            ProductoCodigo = primeraLinea.ProductoCodigo,
                            ProductoNombre = primeraLinea.ProductoNombre,
                            Peso = grupo.Sum(x => x.Peso),
                            Kg = grupo.Sum(x => x.Kg),
                            Cajas = grupo.Sum(x => x.Cajas),
                            Precio = primeraLinea.Precio,
                            Importe = grupo.Sum(x => x.Importe)
                        };
                    })
                    .OrderBy(x => x.ProductoCodigo)
                    .ThenBy(x => x.Precio)
                    .ToList();

                var kgTotal = lineasConsolidadas.Sum(x => x.Kg);
                var importeTotal = lineasConsolidadas.Sum(x => x.Importe);

                var documentosSap = documentos
                    .Select(x => x.DocumentoSAP)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var subFolios = documentos
                    .Select(x => x.SubFolio)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var consolidado = new OrdenVentaPdfVm
                {
                    Id = primero.Id,
                    Consecutivo = documentos.Count == 1
                        ? primero.Consecutivo
                        : "CONSOLIDADO",
                    FechaRegistro = DateTime.Now,
                    FechaEntrega = documentos.Max(x => x.FechaEntrega),
                    Cliente = (primero.Cliente ?? "").Trim(),
                    ClienteNombre = (primero.ClienteNombre ?? "").Trim(),
                    DireccionCliente = primero.DireccionCliente,
                    Vendedor = primero.Vendedor,
                    Serie = documentos.Count == 1
                        ? primero.Serie
                        : "CONSOLIDADO",
                    Estatus = primero.Estatus,
                    KgTotales = kgTotal,
                    Importe = importeTotal,
                    Observacion = !string.IsNullOrWhiteSpace(request.Comentarios)
                        ? request.Comentarios
                        : (documentos.Count > 1
                            ? $"Documento consolidado de {documentos.Count} entregas."
                            : primero.Observacion),
                    DocumentoSAP = string.Join(", ", documentosSap),
                    SubFolio = string.Join(", ", subFolios),
                    Almacen = source,
                    TotalPesoSap = kgTotal,
                    TotalImporteSap = importeTotal,
                    Lineas = lineasConsolidadas,
                    Subtotal = importeTotal,
                    Total = importeTotal
                };

                // Reutiliza exactamente la misma plantilla actual.
                return View("OrdenVentaPdf", consolidado);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return NotFound(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al generar PDF consolidado por cliente.");
                return StatusCode(
                    500,
                    "Error al generar el PDF consolidado: " + ex.Message
                );
            }
        }

        // =======================================================
        // CONSTRUCTOR DESDE ORDEN DE VENTA
        // =======================================================
        private async Task<OrdenVentaPdfVm?> ConstruirOrdenVentaPdfDesdeOrdenVentaAsync(
            string id,
            string source = "P1",
            string comentarios = "")
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Id requerido.");

            // id = Subpedido.U_DocMeat
            // Subpedido.OrdenVentaId = OrdenVenta.Id
            var sub = await _db.Subpedidos
                .AsNoTracking()
                .Where(s => s.U_DocMeat == id)
                .OrderByDescending(s => s.OrdenVentaId)
                .FirstOrDefaultAsync();

            if (sub == null)
                throw new InvalidOperationException("No se encontró relación con la orden de venta.");

            var ordenVentaId = sub.OrdenVentaId;

            var header = await _db.VOrdenesVentaPorVendedor
                .AsNoTracking()
                .Where(x => x.Id == ordenVentaId)
                .Select(x => new OrdenVentaPdfVm
                {
                    Id = x.Id,
                    Consecutivo = x.Consecutivo,
                    FechaRegistro = x.FechaRegistro,
                    FechaEntrega = x.FechaEntrega,
                    Cliente = x.Cliente,
                    ClienteNombre = x.ClienteNombre,
                    Vendedor = x.Vendedor,
                    Serie = x.Serie,
                    Estatus = x.Estatus,
                    KgTotales = x.KgTotales,
                    Importe = x.Importe,
                    Observacion = x.Observacion
                })
                .FirstOrDefaultAsync();

            if (header == null)
                throw new InvalidOperationException("No se encontró la orden.");

            if (!string.IsNullOrWhiteSpace(comentarios))
                header.Observacion = comentarios;

            var clienteSap = await _db.ClienteSap
                .AsNoTracking()
                .Where(c => c.Cliente == header.Cliente)
                .FirstOrDefaultAsync();

            if (clienteSap != null)
                header.ClienteNombre = clienteSap.Nombrecliente;

            var direccion = await _db.DireccionesCliente
                .AsNoTracking()
                .Where(d => d.Cliente == header.Cliente && d.EsPrincipal == true)
                .OrderByDescending(d => d.Id)
                .FirstOrDefaultAsync();

            if (direccion != null)
            {
                header.DireccionCliente =
                    $"{direccion.Calle} {direccion.Colonia} {direccion.Ciudad} " +
                    $"{direccion.Estado} {direccion.CodigoPostal}";
            }

            header.SubpedidoId = sub.Id;
            header.DocumentoSAP = sub.DocumentoSAP.ToString();
            header.SubFolio = sub.SubFolio;
            header.Almacen = sub.Almacen;
            header.TotalPesoSap = sub.TotalPeso;
            header.TotalImporteSap = sub.TotalImporte;

            header.Lineas = await _db.OrdenVentaProducto
                .AsNoTracking()
                .Where(l => l.PedidoId == ordenVentaId)
                .OrderBy(l => l.Id)
                .Select(l => new OrdenVentaPdfLineaVm
                {
                    ProductoCodigo = l.ProductoCodigo,
                    ProductoNombre = l.ProductoNombre,
                    Peso = l.Peso,
                    Cajas = l.Cajas,
                    Precio = l.Precio,
                    Kg = l.Peso,
                    Importe = l.Importe
                })
                .ToListAsync();

            header.KgTotales = header.Lineas.Sum(x => x.Kg);
            header.TotalPesoSap = header.KgTotales;
            header.Subtotal = header.Lineas.Sum(x => x.Importe);
            header.Total = header.Subtotal;
            header.Importe = header.Subtotal;
            header.TotalImporteSap = header.Total;

            return header;
        }

        // =======================================================
        // CONSTRUCTOR DESDE JSON / REMISION
        // KG = JSON REAL, PRECIO = ORDEN, IMPORTE = KG * PRECIO
        // =======================================================
        private async Task<OrdenVentaPdfVm?> ConstruirOrdenVentaPdfDesdeJsonRemisionAsync(
            string id,
            string referencia,
            string source,
            string comentarios)
        {
            if (string.IsNullOrWhiteSpace(referencia))
                throw new ArgumentException("Referencia de remisión requerida.");

            var json = await _data.BuildJsonAsync(referencia, source);

            if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
            {
                throw new InvalidOperationException(
                    "No se encontró JSON para la remisión: " + referencia
                );
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var cardCode = GetJsonString(root, "CardCode");
            var numAtCard = GetJsonString(root, "NumAtCard");
            var commentsJson = GetJsonString(root, "Comments");
            var uDocMeat = GetJsonString(root, "U_DocMeat");

            if (string.IsNullOrWhiteSpace(uDocMeat))
                uDocMeat = referencia;

            if (!root.TryGetProperty("DocumentLines", out var documentLines) ||
                documentLines.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("El JSON no contiene DocumentLines.");
            }

            var partidasJson = new List<(
                string ItemCode,
                string WarehouseCode,
                string Lote,
                decimal Kg)>();

            foreach (var line in documentLines.EnumerateArray())
            {
                var itemCode = GetJsonString(line, "ItemCode");
                var warehouseCode = GetJsonString(line, "WarehouseCode");
                var quantityLine = GetJsonDecimal(line, "Quantity");

                if (string.IsNullOrWhiteSpace(itemCode))
                    continue;

                if (line.TryGetProperty("BatchNumbers", out var batches) &&
                    batches.ValueKind == JsonValueKind.Array &&
                    batches.GetArrayLength() > 0)
                {
                    foreach (var batch in batches.EnumerateArray())
                    {
                        var lote = GetJsonString(batch, "BatchNumber");
                        var kgBatch = GetJsonDecimal(batch, "Quantity");

                        partidasJson.Add((
                            ItemCode: itemCode.Trim(),
                            WarehouseCode: warehouseCode.Trim(),
                            Lote: lote.Trim(),
                            Kg: kgBatch
                        ));
                    }
                }
                else
                {
                    partidasJson.Add((
                        ItemCode: itemCode.Trim(),
                        WarehouseCode: warehouseCode.Trim(),
                        Lote: "",
                        Kg: quantityLine
                    ));
                }
            }

            if (!partidasJson.Any())
            {
                throw new InvalidOperationException(
                    "El JSON no contiene partidas válidas para generar el PDF."
                );
            }

            var clavesBusqueda = new[]
            {
                id,
                referencia,
                uDocMeat,
                numAtCard
            }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

            var sub = await _db.Subpedidos
                .AsNoTracking()
                .Where(s =>
                    clavesBusqueda.Contains(s.U_DocMeat) ||
                    clavesBusqueda.Contains(s.SubFolio))
                .OrderByDescending(s => s.OrdenVentaId)
                .FirstOrDefaultAsync();

            int? ordenVentaId = sub?.OrdenVentaId;

            var headerOrden = ordenVentaId.HasValue
                ? await _db.VOrdenesVentaPorVendedor
                    .AsNoTracking()
                    .Where(x => x.Id == ordenVentaId.Value)
                    .Select(x => new
                    {
                        x.Id,
                        x.Consecutivo,
                        x.FechaRegistro,
                        x.FechaEntrega,
                        x.Cliente,
                        x.ClienteNombre,
                        x.Vendedor,
                        x.Serie,
                        x.Estatus,
                        x.Observacion
                    })
                    .FirstOrDefaultAsync()
                : null;

            var itemCodes = partidasJson
                .Select(x => x.ItemCode)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var productosRows = ordenVentaId.HasValue
                ? await _db.OrdenVentaProducto
                    .AsNoTracking()
                    .Where(x => x.PedidoId == ordenVentaId.Value)
                    .Where(x => itemCodes.Contains(x.ProductoCodigo))
                    .Select(x => new
                    {
                        x.Id,
                        x.ProductoCodigo,
                        x.ProductoNombre,
                        x.Precio
                    })
                    .ToListAsync()
                : new List<object>()
                    .Select(x => new
                    {
                        Id = 0,
                        ProductoCodigo = "",
                        ProductoNombre = "",
                        Precio = 0m
                    })
                    .ToList();

            // Fallback: último nombre/precio conocido por SKU.
            if (!productosRows.Any())
            {
                productosRows = await _db.OrdenVentaProducto
                    .AsNoTracking()
                    .Where(x => itemCodes.Contains(x.ProductoCodigo))
                    .Select(x => new
                    {
                        x.Id,
                        x.ProductoCodigo,
                        x.ProductoNombre,
                        x.Precio
                    })
                    .ToListAsync();
            }

            var productosInfo = productosRows
                .Where(x => !string.IsNullOrWhiteSpace(x.ProductoCodigo))
                .GroupBy(x => x.ProductoCodigo.Trim().ToUpperInvariant())
                .ToDictionary(
                    g => g.Key,
                    g =>
                    {
                        var r = g
                            .OrderByDescending(x => x.Id)
                            .FirstOrDefault();

                        return new
                        {
                            ProductoNombre = r?.ProductoNombre ?? "",
                            Precio = r?.Precio ?? 0m
                        };
                    }
                );

            var lineas = partidasJson
                .Select(x =>
                {
                    var key = (x.ItemCode ?? "").Trim().ToUpperInvariant();
                    var productoNombre = x.ItemCode;
                    var precio = 0m;

                    if (productosInfo.TryGetValue(key, out var info))
                    {
                        if (!string.IsNullOrWhiteSpace(info.ProductoNombre))
                            productoNombre = info.ProductoNombre;

                        precio = info.Precio;
                    }

                    var importe = Math.Round(x.Kg * precio, 2);

                    return new OrdenVentaPdfLineaVm
                    {
                        ProductoCodigo = x.ItemCode,
                        ProductoNombre = productoNombre,
                        Peso = x.Kg,
                        Kg = x.Kg,
                        Cajas = 0,
                        Precio = precio,
                        Importe = importe
                    };
                })
                .ToList();

            var kgTotal = lineas.Sum(x => x.Kg);
            var importeTotal = lineas.Sum(x => x.Importe);

            var header = new OrdenVentaPdfVm
            {
                Id = headerOrden?.Id ?? 0,
                Consecutivo = headerOrden?.Consecutivo ?? numAtCard ?? "",
                FechaRegistro = headerOrden?.FechaRegistro ?? DateTime.Now,
                FechaEntrega = headerOrden?.FechaEntrega ?? DateTime.Now,
                Cliente = cardCode,
                ClienteNombre = !string.IsNullOrWhiteSpace(headerOrden?.ClienteNombre)
                    ? headerOrden.ClienteNombre
                    : cardCode,
                Vendedor = headerOrden?.Vendedor ?? "",
                Serie = "JSON",
                Estatus = headerOrden?.Estatus ?? 0,
                KgTotales = kgTotal,
                Importe = importeTotal,
                Observacion = !string.IsNullOrWhiteSpace(comentarios)
                    ? comentarios
                    : commentsJson,
                DocumentoSAP = uDocMeat,
                SubFolio = numAtCard,
                Almacen = source,
                TotalPesoSap = kgTotal,
                TotalImporteSap = importeTotal,
                Lineas = lineas,
                Subtotal = importeTotal,
                Total = importeTotal
            };

            if (sub != null)
            {
                header.SubpedidoId = sub.Id;

                if (sub.DocumentoSAP != null)
                    header.DocumentoSAP = sub.DocumentoSAP.ToString();

                if (!string.IsNullOrWhiteSpace(sub.SubFolio))
                    header.SubFolio = sub.SubFolio;

                if (!string.IsNullOrWhiteSpace(sub.Almacen))
                    header.Almacen = sub.Almacen;
            }

            var clienteSap = await _db.ClienteSap
                .AsNoTracking()
                .Where(c => c.Cliente == cardCode)
                .FirstOrDefaultAsync();

            if (clienteSap != null)
                header.ClienteNombre = clienteSap.Nombrecliente;

            var direccion = await _db.DireccionesCliente
                .AsNoTracking()
                .Where(d => d.Cliente == cardCode && d.EsPrincipal == true)
                .OrderByDescending(d => d.Id)
                .FirstOrDefaultAsync();

            if (direccion != null)
            {
                header.DireccionCliente =
                    $"{direccion.Calle} {direccion.Colonia} {direccion.Ciudad} " +
                    $"{direccion.Estado} {direccion.CodigoPostal}";
            }

            return header;
        }

        private static string GetJsonString(JsonElement element, string propertyName)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return "";

            if (!element.TryGetProperty(propertyName, out var prop))
                return "";

            if (prop.ValueKind == JsonValueKind.String)
                return prop.GetString() ?? "";

            if (prop.ValueKind == JsonValueKind.Number ||
                prop.ValueKind == JsonValueKind.True ||
                prop.ValueKind == JsonValueKind.False)
            {
                return prop.ToString();
            }

            return "";
        }

        private static decimal GetJsonDecimal(JsonElement element, string propertyName)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return 0m;

            if (!element.TryGetProperty(propertyName, out var prop))
                return 0m;

            if (prop.ValueKind == JsonValueKind.Number)
                return prop.GetDecimal();

            if (prop.ValueKind == JsonValueKind.String &&
                decimal.TryParse(
                    prop.GetString(),
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var value))
            {
                return value;
            }

            return 0m;
        }

        private static string BuildProductoNombreJson(string itemCode, string warehouseCode, string lote)
        {
            var partes = new List<string>();

            if (!string.IsNullOrWhiteSpace(itemCode))
                partes.Add(itemCode);

            if (!string.IsNullOrWhiteSpace(lote))
                partes.Add("Lote: " + lote);

            if (!string.IsNullOrWhiteSpace(warehouseCode))
                partes.Add("Alm: " + warehouseCode);

            return string.Join(" | ", partes);
        }

        // =======================================================
        // MÉTODOS PARA EL MÓDULO AUTOARTICULOS 
        // =======================================================
        // Metodo para cargar la pagina principal
        [HttpGet("AutoArticulos")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public IActionResult AutoArticulos()
        {
            return View("~/Views/ProcesosCG/AutoArticulos.cshtml");
        }

        [HttpGet("ObtenerDatosBase")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public async Task<IActionResult> ObtenerDatosBase()
        {
            try
            {
                // El Select crea un objeto anónimo limpio para evitar que el JSON explote
                var usuarios = await _db.UsuariosAutoArticulos
                    .Select(u => new {
                        id = u.Id,
                        nombre = u.Nombre,
                        departamento = u.Departamento,
                        tokenGafete = u.TokenGafete
                    }).ToListAsync();

                var categorias = await _db.CategoriasAutoArticulos
                    .Select(c => new {
                        id = c.Id,
                        nombre = c.Nombre,
                        criticidad = c.Criticidad
                    }).ToListAsync();

                return Json(new { ok = true, usuarios, categorias });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }
        [HttpGet("ObtenerTablaPermisos")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public async Task<IActionResult> ObtenerTablaPermisos()
        {
            try
            {
                // 1. Traemos todos los usuarios a memoria
                var usuarios = await _db.UsuariosAutoArticulos.ToListAsync();

                // 2. Traemos todos los permisos incluyendo la información de la categoría
                var permisos = await _db.PermisosAutoArticulos
                                        .Include(p => p.Categoria)
                                        .ToListAsync();

                // 3. Cruzamos los datos en memoria (Esto ya no falla en EF Core)
                var datos = usuarios.Select(u => new
                {
                    UsuarioId = u.Id,
                    Nombre = u.Nombre,
                    Departamento = u.Departamento,
                    TokenGafete = u.TokenGafete,
                    Categorias = permisos.Where(p => p.UsuarioId == u.Id)
                                         .Select(p => p.Categoria)
                                         .ToList()
                }).ToList();

                return Json(new { ok = true, datos });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpGet("ObtenerPermisosUsuario")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public async Task<IActionResult> ObtenerPermisosUsuario(int usuarioId)
        {
            try
            {
                var permisos = await _db.PermisosAutoArticulos
                    .Where(p => p.UsuarioId == usuarioId)
                    .Select(p => p.CategoriaId)
                    .ToListAsync();

                return Json(new { ok = true, permisos });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpGet("ValidarEscaneo")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public async Task<IActionResult> ValidarEscaneo(string token)
        {
            try
            {
                var usuario = await _db.UsuariosAutoArticulos
                    .FirstOrDefaultAsync(u => u.TokenGafete == token);

                if (usuario == null)
                    return Json(new { concedido = false, mensaje = "Gafete no registrado." });

                var categorias = await _db.PermisosAutoArticulos
                    .Where(p => p.UsuarioId == usuario.Id)
                    .Select(p => p.Categoria)
                    .ToListAsync();

                return Json(new { concedido = true, usuario, categorias });
            }
            catch (Exception ex)
            {
                return Json(new { concedido = false, mensaje = ex.Message });
            }
        }

        [HttpGet("GenerarQrGafete")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public IActionResult GenerarQrGafete(string token)
        {
            using (QRCodeGenerator qrGenerator = new QRCodeGenerator())
            using (QRCodeData qrCodeData = qrGenerator.CreateQrCode(token, QRCodeGenerator.ECCLevel.Q))
            using (PngByteQRCode qrCode = new PngByteQRCode(qrCodeData))
            {
                return File(qrCode.GetGraphic(10), "image/png");
            }
        }

        [HttpGet("ObtenerBitacoraExcepciones")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public async Task<IActionResult> ObtenerBitacoraExcepciones()
        {
            try
            {
                var logs = await _db.LogsExcepcionesArticulos
                    .Include(l => l.Usuario)
                    .Include(l => l.Categoria)
                    .OrderByDescending(l => l.Fecha)
                    .Take(100)
                    .Select(l => new
                    {
                        l.Id,
                        Fecha = l.Fecha.ToString("dd/MM/yyyy HH:mm:ss"),
                        Colaborador = l.Usuario.Nombre,
                        Departamento = l.Usuario.Departamento,
                        Articulo = l.ArticuloIngresado,
                        Categoria = l.Categoria.Nombre,
                        Criticidad = l.Categoria.Criticidad,
                        Supervisor = l.Supervisor
                    })
                    .ToListAsync();

                return Json(new { ok = true, logs });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        // Acciones de Escritura
        [HttpPost("GuardarPermisos")]
        [RevisarPermiso("AUTO_ARTICULOS", "ESCRIBIR")]
        public async Task<IActionResult> GuardarPermisos([FromBody] GuardarPermisosDto dto)
        {
            using var transaction = await _db.Database.BeginTransactionAsync();
            try
            {
                // Borrar permisos anteriores
                var permisosActuales = await _db.PermisosAutoArticulos
                    .Where(p => p.UsuarioId == dto.UsuarioId).ToListAsync();
                _db.PermisosAutoArticulos.RemoveRange(permisosActuales);

                // Insertar nuevos permisos
                if (dto.CategoriasIds != null && dto.CategoriasIds.Any())
                {
                    var nuevosPermisos = dto.CategoriasIds.Select(catId => new PermisoModel
                    {
                        UsuarioId = dto.UsuarioId,
                        CategoriaId = catId
                    });
                    await _db.PermisosAutoArticulos.AddRangeAsync(nuevosPermisos);
                }

                await _db.SaveChangesAsync();
                await transaction.CommitAsync();

                return Json(new { ok = true, mensaje = "Permisos guardados." });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpPost("GuardarUsuario")]
        [RevisarPermiso("AUTO_ARTICULOS", "ESCRIBIR")]
        public async Task<IActionResult> GuardarUsuario([FromBody] UsuarioModel nuevoUsuario)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(nuevoUsuario.TokenGafete))
                    return Json(new { ok = false, mensaje = "El código es obligatorio." });

                bool existe = await _db.UsuariosAutoArticulos.AnyAsync(u => u.TokenGafete == nuevoUsuario.TokenGafete);
                if (existe)
                    return Json(new { ok = false, mensaje = "Este código ya está asignado." });

                _db.UsuariosAutoArticulos.Add(nuevoUsuario);
                await _db.SaveChangesAsync();

                return Json(new { ok = true, mensaje = "Registrado correctamente.", usuario = nuevoUsuario });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpPost("EditarUsuario")]
        [RevisarPermiso("AUTO_ARTICULOS", "ESCRIBIR")]
        public async Task<IActionResult> EditarUsuario([FromBody] UsuarioModel usuario)
        {
            try
            {
                var existente = await _db.UsuariosAutoArticulos.FindAsync(usuario.Id);
                if (existente == null)
                    return Json(new { ok = false, mensaje = "Usuario no encontrado." });

                if (!string.IsNullOrWhiteSpace(usuario.TokenGafete) && existente.TokenGafete != usuario.TokenGafete)
                {
                    bool duplicado = await _db.UsuariosAutoArticulos.AnyAsync(u => u.TokenGafete == usuario.TokenGafete && u.Id != usuario.Id);
                    if (duplicado)
                        return Json(new { ok = false, mensaje = "Este código ya está asignado a otro usuario." });
                    existente.TokenGafete = usuario.TokenGafete;
                }

                existente.Nombre = usuario.Nombre;
                existente.Departamento = usuario.Departamento;
                await _db.SaveChangesAsync();

                return Json(new { ok = true, mensaje = "Usuario actualizado correctamente." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpPost("EliminarUsuario")]
        [RevisarPermiso("AUTO_ARTICULOS", "ESCRIBIR")]
        public async Task<IActionResult> EliminarUsuario([FromBody] EliminarUsuarioDto body)
        {
            try
            {
                var usuario = await _db.UsuariosAutoArticulos.FindAsync(body.Id);
                if (usuario == null)
                    return Json(new { ok = false, mensaje = "Usuario no encontrado." });

                var permisos = _db.PermisosAutoArticulos.Where(p => p.UsuarioId == body.Id);
                _db.PermisosAutoArticulos.RemoveRange(permisos);

                var excepciones = _db.LogsExcepcionesArticulos.Where(e => e.UsuarioId == body.Id);
                _db.LogsExcepcionesArticulos.RemoveRange(excepciones);

                _db.UsuariosAutoArticulos.Remove(usuario);
                await _db.SaveChangesAsync();

                return Json(new { ok = true, mensaje = "Usuario eliminado correctamente." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpPost("ValidarPinSupervisor")]
        [RevisarPermiso("AUTO_ARTICULOS", "ESCRIBIR")]
        public IActionResult ValidarPinSupervisor([FromForm] string pin)
        {
            string pinMaestro = ObtenerPinSupervisor();

            if (pin == pinMaestro)
            {
                return Json(new { ok = true });
            }

            return Json(new { ok = false, mensaje = "PIN de supervisor incorrecto." });
        }

        [HttpPost("AutorizarExcepcion")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public async Task<IActionResult> AutorizarExcepcion(string pin, int usuarioId, string motivo, int categoriaId)
        {
            string pinMaestro = ObtenerPinSupervisor();

            if (pin != pinMaestro)
                return Json(new { ok = false, mensaje = "PIN de supervisor incorrecto." });

            try
            {
                var supervisorLogueado = User?.Identity?.Name ?? "SISTEMA";

                var log = new LogExcepcionModel
                {
                    UsuarioId = usuarioId,
                    ArticuloIngresado = motivo,
                    CategoriaId = categoriaId,
                    Supervisor = supervisorLogueado,
                    Fecha = DateTime.Now
                };

                _db.LogsExcepcionesArticulos.Add(log);
                await _db.SaveChangesAsync();

                return Json(new { ok = true, mensaje = "Acceso autorizado y registrado en bitácora." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = "Error al guardar bitácora: " + ex.Message });
            }
        }

        [HttpPost("CambiarPinSupervisor")]
        [RevisarPermiso("AUTO_ARTICULOS", "ESCRIBIR")]
        public IActionResult CambiarPinSupervisor([FromForm] string pinActual, [FromForm] string pinNuevo)
        {
            string pinGuardado = ObtenerPinSupervisor();

            if (pinActual != pinGuardado)
                return Json(new { ok = false, mensaje = "El PIN actual es incorrecto." });

            if (string.IsNullOrWhiteSpace(pinNuevo) || pinNuevo.Length < 4)
                return Json(new { ok = false, mensaje = "El nuevo PIN debe tener al menos 4 caracteres." });

            GuardarPinSupervisor(pinNuevo);

            return Json(new { ok = true, mensaje = "PIN actualizado correctamente." });
        }

        [HttpPost("GuardarNuevaCategoriaArticulo")]
        [RevisarPermiso("AUTO_ARTICULOS", "ESCRIBIR")]
        public async Task<IActionResult> GuardarNuevaCategoriaArticulo([FromBody] CategoriaModel nuevaCategoria)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(nuevaCategoria.Nombre))
                    return Json(new { ok = false, mensaje = "El nombre de la categoría es obligatorio." });

                bool existe = await _db.CategoriasAutoArticulos.AnyAsync(c => c.Nombre.ToLower() == nuevaCategoria.Nombre.ToLower());

                if (existe)
                    return Json(new { ok = false, mensaje = "Esta categoría o artículo ya existe." });

                _db.CategoriasAutoArticulos.Add(nuevaCategoria);
                await _db.SaveChangesAsync();

                return Json(new { ok = true, mensaje = "Registrado correctamente." });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }
        [HttpPost("GuardarReporteDano")]
        [RevisarPermiso("AUTO_ARTICULOS", "ESCRIBIR")]
        public async Task<IActionResult> GuardarReporteDano([FromForm] string Equipo, [FromForm] string UsuarioResponsable, [FromForm] string TipoHallazgo, [FromForm] string Detalle, [FromForm] IFormFile Foto)
        {
            try
            {
                var usuarioActivo = User?.Identity?.Name ?? "SISTEMA";
                string fotoBase64 = null;

                if (Foto != null && Foto.Length > 0)
                {
                    using (var ms = new MemoryStream())
                    {
                        await Foto.CopyToAsync(ms);
                        var fileBytes = ms.ToArray();
                        string base64String = Convert.ToBase64String(fileBytes);

                        fotoBase64 = $"data:{Foto.ContentType};base64,{base64String}";
                    }
                }

                var nuevoReporte = new LogDanoEquipoModel
                {
                    Equipo = Equipo,
                    UsuarioResponsable = UsuarioResponsable,
                    TipoHallazgo = TipoHallazgo,
                    Detalle = Detalle,
                    RutaFoto = fotoBase64,
                    UsuarioRegistro = usuarioActivo,
                    FechaHora = DateTime.Now
                };

                _db.LogsDanosEquipos.Add(nuevoReporte);
                await _db.SaveChangesAsync();

                return Json(new { ok = true, mensaje = "Guardado con éxito" });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpGet("ObtenerReportesDanos")]
        [RevisarPermiso("AUTO_ARTICULOS", "LEER")]
        public async Task<IActionResult> ObtenerReportesDanos()
        {
            try
            {
                var reportes = await _db.LogsDanosEquipos
                    .OrderByDescending(r => r.FechaHora)
                    .Take(100)
                    .Select(r => new {
                        id = r.Id,
                        fecha = r.FechaHora.ToString("dd/MM/yyyy HH:mm"),
                        equipo = r.Equipo,
                        responsable = r.UsuarioResponsable ?? "",
                        tipoHallazgo = r.TipoHallazgo,
                        detalle = r.Detalle,
                        tieneFoto = !string.IsNullOrEmpty(r.RutaFoto),
                        usuarioRegistro = r.UsuarioRegistro
                    })
                    .ToListAsync();

                return Json(new { ok = true, reportes });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpGet("ObtenerFotoDano")]
        public async Task<IActionResult> ObtenerFotoDano(int id)
        {
            try
            {
                var reporte = await _db.LogsDanosEquipos.FindAsync(id);
                if (reporte != null && !string.IsNullOrEmpty(reporte.RutaFoto))
                {
                    return Json(new { ok = true, fotoBase64 = reporte.RutaFoto });
                }
                return Json(new { ok = false, mensaje = "Sin foto" });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        private string ObtenerPinSupervisor()
        {
            var config = _db.PinArticulos.FirstOrDefault(c => c.Clave == "PIN_SUPERVISOR");

            if (config != null && !string.IsNullOrWhiteSpace(config.Valor))
            {
                return config.Valor;
            }

            // Si no existe, lo creamos por defecto
            _db.PinArticulos.Add(new PinArticulosModel
            {
                Clave = "PIN_SUPERVISOR",
                Valor = "3911",
                Descripcion = "PIN de autorización para módulo AutoArticulos"
            });
            _db.SaveChanges();

            return "3911";
        }

        private void GuardarPinSupervisor(string nuevoPin)
        {
            var config = _db.PinArticulos.FirstOrDefault(c => c.Clave == "PIN_SUPERVISOR");

            if (config != null)
            {
                config.Valor = nuevoPin;
            }
            else
            {
                _db.PinArticulos.Add(new PinArticulosModel
                {
                    Clave = "PIN_SUPERVISOR",
                    Valor = nuevoPin,
                    Descripcion = "PIN de autorización para módulo AutoArticulos"
                });
            }

            _db.SaveChanges();
        }

        // Metodo para que la vista JS consulte los permisos
        [HttpGet("ObtenerPermisosVistaAutoArticulos")]
        public async Task<IActionResult> ObtenerPermisosVistaAutoArticulos()
        {
            var login = (User?.Identity?.Name ?? "").Trim();

            // Delegado en el resolver unico: el permiso del usuario sobrescribe al perfil.
            var (puedeLeer, puedeEscribir, puedeEliminar) =
                await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, login, "AUTO_ARTICULOS");

            return Json(new
            {
                puedeLeer = puedeLeer,
                puedeEscribir = puedeEscribir,
                puedeEliminar = puedeEliminar
            });
        }
        //========================================================================================================================
        // ========================= EMPAQUE POR SKU =========================
        [HttpGet("EmpaqueArticulos")]
        [RevisarPermiso("EMPAQUES_ARTICULOS", "LEER")]

        public async Task<IActionResult> EmpaqueArticulos(string planta = "TIF")
        {
            try
            {
                planta = string.IsNullOrWhiteSpace(planta) ? "TIF" : planta.ToUpper();
                ViewBag.PlantaActual = planta;

                string nombreCadena = (planta == "P1") ? "CadenaMeatP1" : "CadenaMeatTIF";
                string dbCatalogo = (planta == "P1") ? "CommerciaNet" : "TIF_CommerciaNet";
                string cs = _configuration.GetConnectionString(nombreCadena);

                // Ejecutar ambas consultas en paralelo
                var tareaCatalogos = Task.Run(async () =>
                {
                    using var cn2 = new Microsoft.Data.SqlClient.SqlConnection(cs);
                    await cn2.OpenAsync();
                    return (await cn2.QueryAsync<dynamic>(@"
         SELECT e.EmpaqueId as Id, e.Nombre as Descripcion, t.Tipo 
         FROM Empaque e 
         INNER JOIN TipoEmpaque t ON e.TipoEmpaqueId = t.TipoEmpaqueId")).ToList();
                });

                using var cn = new Microsoft.Data.SqlClient.SqlConnection(cs);
                await cn.OpenAsync();

                var rawData = (await cn.QueryAsync<dynamic>($@"
     SELECT 
         art.ArticuloId AS Sku,
         art.Nombre AS Descripcion,
         e.EmpaqueId,
         e.Nombre AS NombreEmpaque,
         t.Tipo AS TipoEmpaque,
         ea.PiezaMinima, ea.PiezaDefault, ea.PiezaMaxima,
         ea.PesoMinimo, ea.PesoMaximo,
         ea.FechaHora
     FROM [{dbCatalogo}].dbo.Articulo art
     LEFT JOIN EmpaqueArticulo ea ON LTRIM(RTRIM(art.ArticuloId)) = LTRIM(RTRIM(ea.Articulo))
     LEFT JOIN Empaque e ON ea.EmpaqueId = e.EmpaqueId
     LEFT JOIN TipoEmpaque t ON e.TipoEmpaqueId = t.TipoEmpaqueId
 ")).ToList();

                var catalogos = await tareaCatalogos;

                ViewBag.EmpaquesInternos = catalogos.Where(x => x.Tipo.ToString().Contains("BOLSA") || x.Tipo.ToString().Contains("VACIO")).ToList();
                ViewBag.EmpaquesExternos = catalogos.Where(x => x.Tipo.ToString().Contains("CAJA") || x.Tipo.ToString().Contains("CARRO")).ToList();

                var listaFinal = new List<Plataforma_CG.Models.EmpaqueRowVM>();
                var agrupadoPorSku = rawData.GroupBy(x => x.Sku.ToString());

                foreach (var grupo in agrupadoPorSku)
                {
                    var primerRegistro = grupo.First();

                    var internos = grupo.Where(x => x.TipoEmpaque != null && (x.TipoEmpaque.ToString().Contains("BOLSA") || x.TipoEmpaque.ToString().Contains("VACIO")))
                                        .GroupBy(x => x.EmpaqueId).Select(g => g.First()).ToList();

                    var externos = grupo.Where(x => x.TipoEmpaque != null && (x.TipoEmpaque.ToString().Contains("CAJA") || x.TipoEmpaque.ToString().Contains("CARRO")))
                                        .GroupBy(x => x.EmpaqueId).Select(g => g.First()).ToList();

                    int maxFilas = Math.Max(1, Math.Max(internos.Count, externos.Count));

                    for (int i = 0; i < maxFilas; i++)
                    {
                        var row = new Plataforma_CG.Models.EmpaqueRowVM
                        {
                            Sku = grupo.Key,
                            Descripcion = primerRegistro.Descripcion ?? ("Art. " + grupo.Key)
                        };

                        if (i < internos.Count)
                        {
                            row.EmpaqueInt = internos[i].EmpaqueId.ToString();
                            row.EmpaqueIntDesc = internos[i].NombreEmpaque;
                            row.PzMin = (int)internos[i].PiezaMinima;
                            row.PzDef = (int)internos[i].PiezaDefault;
                            row.PzMax = (int)internos[i].PiezaMaxima;
                            row.PesoMin = (decimal)internos[i].PesoMinimo;
                            row.PesoMax = (decimal)internos[i].PesoMaximo;
                        }

                        if (i < externos.Count)
                        {
                            row.EmpaqueExt = externos[i].EmpaqueId.ToString();
                            row.EmpaqueExtDesc = externos[i].NombreEmpaque;
                            row.BolsaMin = (int)externos[i].PiezaMinima;
                            row.BolsaDef = (int)externos[i].PiezaDefault;
                            row.BolsaMax = (int)externos[i].PiezaMaxima;
                            row.PesoExtMin = (decimal)externos[i].PesoMinimo;
                            row.PesoExtMax = (decimal)externos[i].PesoMaximo;
                        }

                        listaFinal.Add(row);
                    }
                }

                return View("~/Views/ProcesosCG/EmpaqueArticulos.cshtml", listaFinal);
            }
            catch (Exception ex)
            {
                ViewBag.Error = ex.Message;
                return View("~/Views/ProcesosCG/EmpaqueArticulos.cshtml", new List<Plataforma_CG.Models.EmpaqueRowVM>());
            }
        }

        [HttpGet("ObtenerHistorialEmpaque")]
        public async Task<IActionResult> ObtenerHistorialEmpaque(string planta = "TIF", string sku = null)
        {
            try
            {
                planta = string.IsNullOrWhiteSpace(planta) ? "TIF" : planta.ToUpper();

                // El log de auditoría vive en SIGO (DefaultConnection). En productivo SIGO
                // está en un servidor distinto al de Meat, así que no se puede usar SIGO.dbo
                // sobre la conexión Meat.
                var csSigo = _configuration.GetConnectionString("DefaultConnection");
                using var cn = new Microsoft.Data.SqlClient.SqlConnection(csSigo);
                await cn.OpenAsync();

                // Consulta base
                string sql = $@"
    SELECT TOP 200 l.*
    FROM EmpaqueArticuloLog l
    WHERE l.Planta = @Planta ";

                // Filtro condicional
                if (!string.IsNullOrEmpty(sku))
                {
                    sql += " AND LTRIM(RTRIM(l.Sku)) = LTRIM(RTRIM(@Sku)) ";
                }

                sql += " ORDER BY l.FechaHora DESC";

                // Ejecutar consulta
                var historial = (await cn.QueryAsync<EmpaqueArticuloLogVM>(sql, new { Planta = planta, Sku = sku })).ToList();

                // Nombres de empaque: la tabla Empaque vive en la BD Meat de la planta,
                // así que se carga por separado y se cruza en memoria.
                if (historial.Any())
                {
                    string nombreCadena = (planta == "P1") ? "CadenaMeatP1" : "CadenaMeatTIF";
                    string csMeat = _configuration.GetConnectionString(nombreCadena);
                    string dbEmpaque = (planta == "P1") ? "Meat" : "TIF_Meat";
                    using var cnMeat = new Microsoft.Data.SqlClient.SqlConnection(csMeat);
                    await cnMeat.OpenAsync();

                    var empaques = await cnMeat.QueryAsync<(int EmpaqueId, string Nombre)>($"SELECT EmpaqueId, Nombre FROM [{dbEmpaque}].dbo.Empaque");
                    var mapa = empaques.ToDictionary(x => x.EmpaqueId, x => x.Nombre);
                    foreach (var r in historial)
                    {
                        if (r.EmpaqueId.HasValue && mapa.TryGetValue(r.EmpaqueId.Value, out var nom))
                            r.NombreEmpaque = nom;
                    }
                }

                return Json(new { ok = true, data = historial });
            }
            catch (Exception ex)
            {
                // Retorno estructurado para errores
                return Json(new { ok = false, mensaje = ex.Message });
            }
        }

        [HttpPost("GuardarConfiguracionEmpaque")]
        [RevisarPermiso("EMPAQUES_ARTICULOS", "ESCRIBIR")]
        public async Task<IActionResult> GuardarConfiguracionEmpaque([FromBody] Plataforma_CG.Models.EmpaqueRequestVm payload, [FromQuery] string planta = "TIF")
        {
            // Validar planta actual
            planta = string.IsNullOrWhiteSpace(planta) ? "TIF" : planta.ToUpper();
            string nombreCadena = (planta == "P1") ? "CadenaMeatP1" : "CadenaMeatTIF";
            string cs = _configuration.GetConnectionString(nombreCadena);

            using var cn = new Microsoft.Data.SqlClient.SqlConnection(cs);
            await cn.OpenAsync();

            var csSigo = _configuration.GetConnectionString("DefaultConnection");
            using var cnSigo = new Microsoft.Data.SqlClient.SqlConnection(csSigo);
            await cnSigo.OpenAsync();

            using var tx = cn.BeginTransaction();

            try
            {
                // Validar datos de entrada
                if (payload == null || payload.Skus == null || !payload.Skus.Any())
                    return Json(new { ok = false, mensaje = "Datos invalidos." });

                int? idInt = string.IsNullOrEmpty(payload.EmpaqueInterno) ? null : int.Parse(payload.EmpaqueInterno);
                int? idExt = string.IsNullOrEmpty(payload.EmpaqueExterno) ? null : int.Parse(payload.EmpaqueExterno);
                var usuario = User?.Identity?.Name ?? "Sistema";

                foreach (var sku in payload.Skus)
                {
                    // Alta en catalogo maestro
                    if (payload.ModoAlta)
                    {
                        var existeArticulo = await cn.QueryFirstOrDefaultAsync<int>(@"
             SELECT COUNT(1) FROM TIF_CommerciaNet.dbo.Articulo WHERE ArticuloId = @Sku", new { Sku = sku }, tx);

                        if (existeArticulo == 0)
                        {
                            await cn.ExecuteAsync(@"
                 INSERT INTO TIF_CommerciaNet.dbo.Articulo (ArticuloId, Nombre) 
                 VALUES (@Sku, @Desc)",
                                new { Sku = sku, Desc = payload.NuevoSkuDesc }, tx);
                        }
                    }

                    // Guardar empaque interno
                    if (idInt.HasValue)
                    {
                        var existeInt = await cn.QueryFirstOrDefaultAsync<int>(
                            "SELECT COUNT(1) FROM EmpaqueArticulo WHERE Articulo = @Sku AND EmpaqueId = @EmpId",
                            new { Sku = sku, EmpId = idInt.Value }, tx);

                        if (existeInt > 0)
                        {
                            // Actualizar registro existente
                            await cn.ExecuteAsync(@"
                 UPDATE EmpaqueArticulo SET 
                 PiezaMinima = @PzMin, PiezaDefault = @PzDef, PiezaMaxima = @PzMax, 
                 PesoMinimo = @PesoMin, PesoMaximo = @PesoMax, FechaHora = GETDATE()
                 WHERE Articulo = @Sku AND EmpaqueId = @EmpId",
                                new
                                {
                                    EmpId = idInt.Value,
                                    Sku = sku,
                                    PzMin = payload.PzaMin ?? 0,
                                    PzDef = payload.PzaDef ?? 0,
                                    PzMax = payload.PzaMax ?? 0,
                                    PesoMin = payload.PesoMin ?? 0,
                                    PesoMax = payload.PesoMax ?? 0
                                }, tx);

                            await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'UPDATE', '', @Nuevos, @Usuario)",
                                new
                                {
                                    Planta = planta,
                                    Sku = sku,
                                    EmpId = idInt.Value,
                                    Nuevos = JsonSerializer.Serialize(new { payload.PzaMin, payload.PzaDef, payload.PzaMax, payload.PesoMin, payload.PesoMax }),
                                    Usuario = usuario
                                });
                        }
                        else
                        {
                            // Insertar nuevo registro
                            await cn.ExecuteAsync(@"
                 INSERT INTO EmpaqueArticulo 
                 (EmpaqueId, Articulo, PiezaMinima, PiezaDefault, PiezaMaxima, PesoMinimo, PesoMaximo, FechaHora)
                 VALUES 
                 (@EmpId, @Sku, @PzMin, @PzDef, @PzMax, @PesoMin, @PesoMax, GETDATE())",
                                new
                                {
                                    EmpId = idInt.Value,
                                    Sku = sku,
                                    PzMin = payload.PzaMin ?? 0,
                                    PzDef = payload.PzaDef ?? 0,
                                    PzMax = payload.PzaMax ?? 0,
                                    PesoMin = payload.PesoMin ?? 0,
                                    PesoMax = payload.PesoMax ?? 0
                                }, tx);

                            await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'INSERT', '', @Nuevos, @Usuario)",
                                new
                                {
                                    Planta = planta,
                                    Sku = sku,
                                    EmpId = idInt.Value,
                                    Nuevos = JsonSerializer.Serialize(new { payload.PzaMin, payload.PzaDef, payload.PzaMax, payload.PesoMin, payload.PesoMax }),
                                    Usuario = usuario
                                });
                        }
                    }

                    // Guardar empaque externo
                    if (idExt.HasValue)
                    {
                        var existeExt = await cn.QueryFirstOrDefaultAsync<int>(
                            "SELECT COUNT(1) FROM EmpaqueArticulo WHERE Articulo = @Sku AND EmpaqueId = @EmpId",
                            new { Sku = sku, EmpId = idExt.Value }, tx);

                        if (existeExt > 0)
                        {
                            // Actualizar registro existente
                            await cn.ExecuteAsync(@"
                 UPDATE EmpaqueArticulo SET 
                 PiezaMinima = @PzMin, PiezaDefault = @PzDef, PiezaMaxima = @PzMax, 
                 PesoMinimo = @PesoMin, PesoMaximo = @PesoMax, FechaHora = GETDATE()
                 WHERE Articulo = @Sku AND EmpaqueId = @EmpId",
                                new
                                {
                                    EmpId = idExt.Value,
                                    Sku = sku,
                                    PzMin = payload.BolsaMin ?? 0,
                                    PzDef = payload.BolsaDef ?? 0,
                                    PzMax = payload.BolsaMax ?? 0,
                                    PesoMin = payload.PesoExtMin ?? 0,
                                    PesoMax = payload.PesoExtMax ?? 0
                                }, tx);

                            await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'UPDATE', '', @Nuevos, @Usuario)",
                                new
                                {
                                    Planta = planta,
                                    Sku = sku,
                                    EmpId = idExt.Value,
                                    Nuevos = JsonSerializer.Serialize(new { payload.BolsaMin, payload.BolsaDef, payload.BolsaMax, payload.PesoExtMin, payload.PesoExtMax }),
                                    Usuario = usuario
                                });
                        }
                        else
                        {
                            // Insertar nuevo registro
                            await cn.ExecuteAsync(@"
                 INSERT INTO EmpaqueArticulo 
                 (EmpaqueId, Articulo, PiezaMinima, PiezaDefault, PiezaMaxima, PesoMinimo, PesoMaximo, FechaHora)
                 VALUES 
                 (@EmpId, @Sku, @PzMin, @PzDef, @PzMax, @PesoMin, @PesoMax, GETDATE())",
                                new
                                {
                                    EmpId = idExt.Value,
                                    Sku = sku,
                                    PzMin = payload.BolsaMin ?? 0,
                                    PzDef = payload.BolsaDef ?? 0,
                                    PzMax = payload.BolsaMax ?? 0,
                                    PesoMin = payload.PesoExtMin ?? 0,
                                    PesoMax = payload.PesoExtMax ?? 0
                                }, tx);

                            await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'INSERT', '', @Nuevos, @Usuario)",
                                new
                                {
                                    Planta = planta,
                                    Sku = sku,
                                    EmpId = idExt.Value,
                                    Nuevos = JsonSerializer.Serialize(new { payload.BolsaMin, payload.BolsaDef, payload.BolsaMax, payload.PesoExtMin, payload.PesoExtMax }),
                                    Usuario = usuario
                                });
                        }
                    }
                }

                tx.Commit();
                return Json(new { ok = true, mensaje = "Guardado correctamente." });
            }
            catch (Exception ex)
            {
                tx.Rollback();
                return Json(new { ok = false, mensaje = "Error BD: " + ex.Message });
            }
        }


        [HttpPost("EliminarConfiguracionEmpaque")]
        [RevisarPermiso("EMPAQUES_ARTICULOS", "ELIMINAR")]
        public async Task<IActionResult> EliminarConfiguracionEmpaque([FromBody] Plataforma_CG.Models.EmpaqueRequestVm payload, [FromQuery] string planta = "TIF")
        {
            planta = string.IsNullOrWhiteSpace(planta) ? "TIF" : planta.ToUpper();
            string nombreCadena = (planta == "P1") ? "CadenaMeatP1" : "CadenaMeatTIF";
            string cs = _configuration.GetConnectionString(nombreCadena);

            using var cn = new Microsoft.Data.SqlClient.SqlConnection(cs);
            await cn.OpenAsync();

            var csSigo = _configuration.GetConnectionString("DefaultConnection");
            using var cnSigo = new Microsoft.Data.SqlClient.SqlConnection(csSigo);
            await cnSigo.OpenAsync();

            using var tx = cn.BeginTransaction();

            try
            {
                if (payload == null || payload.Skus == null || !payload.Skus.Any())
                    return Json(new { ok = false, mensaje = "Datos invalidos." });

                int? idInt = string.IsNullOrEmpty(payload.EmpaqueInterno) ? null : int.Parse(payload.EmpaqueInterno);
                int? idExt = string.IsNullOrEmpty(payload.EmpaqueExterno) ? null : int.Parse(payload.EmpaqueExterno);
                var usuario = User?.Identity?.Name ?? "Sistema";

                foreach (var sku in payload.Skus)
                {
                    // Borra la bolsa si fue seleccionada
                    if (idInt.HasValue)
                    {
                        await cn.ExecuteAsync("DELETE FROM EmpaqueArticulo WHERE Articulo = @Sku AND EmpaqueId = @EmpId",
                            new { Sku = sku, EmpId = idInt.Value }, tx);

                        await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'DELETE', '', '', @Usuario)",
                            new { Planta = planta, Sku = sku, EmpId = idInt.Value, Usuario = usuario });
                    }

                    // Borra la caja si fue seleccionada
                    if (idExt.HasValue)
                    {
                        await cn.ExecuteAsync("DELETE FROM EmpaqueArticulo WHERE Articulo = @Sku AND EmpaqueId = @EmpId",
                            new { Sku = sku, EmpId = idExt.Value }, tx);

                        await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'DELETE', '', '', @Usuario)",
                            new { Planta = planta, Sku = sku, EmpId = idExt.Value, Usuario = usuario });
                    }
                }

                tx.Commit();
                return Json(new { ok = true, mensaje = "Empaque(s) desvinculado(s) correctamente." });
            }
            catch (Exception ex)
            {
                tx.Rollback();
                return Json(new { ok = false, mensaje = "Error BD: " + ex.Message });
            }
        }
        [HttpPost("CargarMasivoEmpaques")]
        [RevisarPermiso("EMPAQUES_ARTICULOS", "ESCRIBIR")]
        public async Task<IActionResult> CargarMasivoEmpaques([FromForm] IFormFile archivo, [FromQuery] string planta = "TIF")
        {
            if (archivo == null || archivo.Length == 0)
                return Json(new { ok = false, mensaje = "El archivo está vacío o es inválido." });

            planta = string.IsNullOrWhiteSpace(planta) ? "TIF" : planta.ToUpper();
            string nombreCadena = (planta == "P1") ? "CadenaMeatP1" : "CadenaMeatTIF";
            string dbCatalogo = (planta == "P1") ? "CommerciaNet" : "TIF_CommerciaNet";
            string cs = _configuration.GetConnectionString(nombreCadena);

            using var cn = new Microsoft.Data.SqlClient.SqlConnection(cs);
            await cn.OpenAsync();

            var csSigo = _configuration.GetConnectionString("DefaultConnection");
            using var cnSigo = new Microsoft.Data.SqlClient.SqlConnection(csSigo);
            await cnSigo.OpenAsync();

            using var tx = cn.BeginTransaction();

            try
            {
                using var reader = new System.IO.StreamReader(archivo.OpenReadStream());
                string content = await reader.ReadToEndAsync();
                var lineas = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

                if (lineas.Length <= 1)
                    return Json(new { ok = false, mensaje = "El archivo no contiene registros." });

                int procesados = 0;
                int noEncontrados = 0;
                List<string> errores = new List<string>();

                char separador = lineas[0].Contains(";") ? ';' : ',';
                string CleanCsv(string val) => (val ?? "").Replace("\"", "").Trim();
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                var usuario = User?.Identity?.Name ?? "Sistema";

                for (int i = 1; i < lineas.Length; i++)
                {
                    var cols = lineas[i].Split(separador);
                    if (cols.Length < 14) continue;

                    string sku = CleanCsv(cols[0]);
                    string desc = CleanCsv(cols[1]);

                    string empIntStr = CleanCsv(cols[2]);
                    decimal.TryParse(CleanCsv(cols[3]), System.Globalization.NumberStyles.Any, culture, out decimal pzMin);
                    decimal.TryParse(CleanCsv(cols[4]), System.Globalization.NumberStyles.Any, culture, out decimal pzDef);
                    decimal.TryParse(CleanCsv(cols[5]), System.Globalization.NumberStyles.Any, culture, out decimal pzMax);
                    decimal.TryParse(CleanCsv(cols[6]), System.Globalization.NumberStyles.Any, culture, out decimal pesoMin);
                    decimal.TryParse(CleanCsv(cols[7]), System.Globalization.NumberStyles.Any, culture, out decimal pesoMax);

                    string empExtStr = CleanCsv(cols[8]);
                    decimal.TryParse(CleanCsv(cols[9]), System.Globalization.NumberStyles.Any, culture, out decimal bsMin);
                    decimal.TryParse(CleanCsv(cols[10]), System.Globalization.NumberStyles.Any, culture, out decimal bsDef);
                    decimal.TryParse(CleanCsv(cols[11]), System.Globalization.NumberStyles.Any, culture, out decimal bsMax);
                    decimal.TryParse(CleanCsv(cols[12]), System.Globalization.NumberStyles.Any, culture, out decimal pesoExtMin);
                    decimal.TryParse(CleanCsv(cols[13]), System.Globalization.NumberStyles.Any, culture, out decimal pesoExtMax);

                    if (string.IsNullOrEmpty(sku)) continue;

                    var existeArt = await cn.QueryFirstOrDefaultAsync<int>($"SELECT COUNT(1) FROM [{dbCatalogo}].dbo.Articulo WHERE LTRIM(RTRIM(ArticuloId)) = @Sku", new { Sku = sku }, tx);
                    if (existeArt == 0)
                    {
                        await cn.ExecuteAsync($"INSERT INTO [{dbCatalogo}].dbo.Articulo (ArticuloId, Nombre) VALUES (@Sku, @Desc)", new { Sku = sku, Desc = desc }, tx);
                    }

                    // Buscador inteligente protegido
                    async Task<int?> ObtenerIdEmpaque(string valor)
                    {
                        if (string.IsNullOrEmpty(valor) || valor.ToUpper() == "SIN ASIGNAR" || valor == "-") return null;

                        // Si mandan un número, validamos que exista en la tabla Empaque primero
                        if (int.TryParse(valor, out int id))
                        {
                            var existe = await cn.QueryFirstOrDefaultAsync<int>("SELECT COUNT(1) FROM Empaque WHERE EmpaqueId = @Id", new { Id = id }, tx);
                            if (existe > 0) return id;
                        }

                        return await cn.QueryFirstOrDefaultAsync<int?>(@"
             SELECT TOP 1 EmpaqueId 
             FROM Empaque 
             WHERE UPPER(LTRIM(RTRIM(Nombre))) = UPPER(@Nom) 
                OR Nombre LIKE '%' + @Nom + '%'",
                            new { Nom = valor }, tx);
                    }

                    int? idInt = await ObtenerIdEmpaque(empIntStr);
                    int? idExt = await ObtenerIdEmpaque(empExtStr);

                    if (!idInt.HasValue && !idExt.HasValue && (!string.IsNullOrEmpty(empIntStr) || !string.IsNullOrEmpty(empExtStr)))
                    {
                        errores.Add($"SKU {sku}: No halló '{empIntStr}' ni '{empExtStr}'");
                        noEncontrados++;
                        continue;
                    }

                    // Guardar BOLSA
                    if (idInt.HasValue)
                    {
                        var existe = await cn.QueryFirstOrDefaultAsync<int>("SELECT COUNT(1) FROM EmpaqueArticulo WHERE LTRIM(RTRIM(Articulo)) = @Sku AND EmpaqueId = @EmpId", new { Sku = sku, EmpId = idInt.Value }, tx);
                        if (existe > 0)
                        {
                            await cn.ExecuteAsync(@"UPDATE EmpaqueArticulo SET PiezaMinima=@PzMin, PiezaDefault=@PzDef, PiezaMaxima=@PzMax, PesoMinimo=@PesoMin, PesoMaximo=@PesoMax, FechaHora=GETDATE() WHERE LTRIM(RTRIM(Articulo))=@Sku AND EmpaqueId=@EmpId",
                                new { Sku = sku, EmpId = idInt.Value, PzMin = pzMin, PzDef = pzDef, PzMax = pzMax, PesoMin = pesoMin, PesoMax = pesoMax }, tx);

                            await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'UPDATE', '', @Nuevos, @Usuario)",
                                new { Planta = planta, Sku = sku, EmpId = idInt.Value, Nuevos = JsonSerializer.Serialize(new { pzMin, pzDef, pzMax, pesoMin, pesoMax }), Usuario = usuario });
                        }
                        else
                        {
                            await cn.ExecuteAsync(@"INSERT INTO EmpaqueArticulo (EmpaqueId, Articulo, PiezaMinima, PiezaDefault, PiezaMaxima, PesoMinimo, PesoMaximo, FechaHora) VALUES (@EmpId, @Sku, @PzMin, @PzDef, @PzMax, @PesoMin, @PesoMax, GETDATE())",
                                new { Sku = sku, EmpId = idInt.Value, PzMin = pzMin, PzDef = pzDef, PzMax = pzMax, PesoMin = pesoMin, PesoMax = pesoMax }, tx);

                            await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'INSERT', '', @Nuevos, @Usuario)",
                                new { Planta = planta, Sku = sku, EmpId = idInt.Value, Nuevos = JsonSerializer.Serialize(new { pzMin, pzDef, pzMax, pesoMin, pesoMax }), Usuario = usuario });
                        }
                    }

                    // Guardar CAJA
                    if (idExt.HasValue)
                    {
                        var existe = await cn.QueryFirstOrDefaultAsync<int>("SELECT COUNT(1) FROM EmpaqueArticulo WHERE LTRIM(RTRIM(Articulo)) = @Sku AND EmpaqueId = @EmpId", new { Sku = sku, EmpId = idExt.Value }, tx);
                        if (existe > 0)
                        {
                            await cn.ExecuteAsync(@"UPDATE EmpaqueArticulo SET PiezaMinima=@BsMin, PiezaDefault=@BsDef, PiezaMaxima=@BsMax, PesoMinimo=@PesoExtMin, PesoMaximo=@PesoExtMax, FechaHora=GETDATE() WHERE LTRIM(RTRIM(Articulo))=@Sku AND EmpaqueId=@EmpId",
                                new { Sku = sku, EmpId = idExt.Value, BsMin = bsMin, BsDef = bsDef, BsMax = bsMax, PesoExtMin = pesoExtMin, PesoExtMax = pesoExtMax }, tx);

                            await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'UPDATE', '', @Nuevos, @Usuario)",
                                new { Planta = planta, Sku = sku, EmpId = idExt.Value, Nuevos = JsonSerializer.Serialize(new { bsMin, bsDef, bsMax, pesoExtMin, pesoExtMax }), Usuario = usuario });
                        }
                        else
                        {
                            await cn.ExecuteAsync(@"INSERT INTO EmpaqueArticulo (EmpaqueId, Articulo, PiezaMinima, PiezaDefault, PiezaMaxima, PesoMinimo, PesoMaximo, FechaHora) VALUES (@EmpId, @Sku, @BsMin, @BsDef, @BsMax, @PesoExtMin, @PesoExtMax, GETDATE())",
                                new { Sku = sku, EmpId = idExt.Value, BsMin = bsMin, BsDef = bsDef, BsMax = bsMax, PesoExtMin = pesoExtMin, PesoExtMax = pesoExtMax }, tx);

                            await cnSigo.ExecuteAsync("INSERT INTO EmpaqueArticuloLog (Planta, Sku, EmpaqueId, Operacion, ValoresAnteriores, ValoresNuevos, Usuario) VALUES (@Planta, @Sku, @EmpId, 'INSERT', '', @Nuevos, @Usuario)",
                                new { Planta = planta, Sku = sku, EmpId = idExt.Value, Nuevos = JsonSerializer.Serialize(new { bsMin, bsDef, bsMax, pesoExtMin, pesoExtMax }), Usuario = usuario });
                        }
                    }
                    procesados++;
                }

                tx.Commit();

                string mensajeFinal = $"Carga terminada. {procesados} SKUs actualizados.";
                if (errores.Any())
                {
                    mensajeFinal += $"\n\nSe ignoraron {noEncontrados} filas porque no se halló el nombre del empaque en el catálogo. Errores:\n" + string.Join("\n", errores.Take(5));
                }

                return Json(new { ok = true, mensaje = mensajeFinal });
            }
            catch (Exception ex)
            {
                tx.Rollback();
                return Json(new { ok = false, mensaje = "Error al procesar archivo: " + ex.Message });
            }
        }


        public class EtiquetacionActualRequest
        {
            public string? Source { get; set; }
            public List<string> Codigos { get; set; } = new();
        }

        [HttpPost("EtiquetacionActualEtiquetas")]
        [Produces("application/json")]
        public async Task<IActionResult> EtiquetacionActualEtiquetas([FromBody] EtiquetacionActualRequest req)
        {
            try
            {
                var codigos = (req?.Codigos ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim().ToUpper())
                    .Distinct()
                    .ToList();

                if (!codigos.Any())
                    return Ok(new { ok = true, rows = Array.Empty<object>() });

                var source = NormalizeSource(req?.Source ?? "P1");

                var cs = GetMeatConnectionString(source);

                if (string.IsNullOrWhiteSpace(cs))
                    return StatusCode(500, new
                    {
                        ok = false,
                        msg = $"No existe cadena de conexión para source={source}."
                    });

                var dbColector = source == "TIF"
                    ? "TIF_CommerciaNET"
                    : "CommerciaNET";

                var sql = $@"
;WITH UltimoLog AS
(
    SELECT
        CodigoEtiqueta = UPPER(LTRIM(RTRIM(a.CodigoEtiqueta))),
        b.EtiquetacionId,
        rn = ROW_NUMBER() OVER (
            PARTITION BY UPPER(LTRIM(RTRIM(a.CodigoEtiqueta)))
            ORDER BY b.FechaHoraEvento DESC
        )
    FROM dbo.Produccion a
    INNER JOIN dbo.ProduccionEtiquetacionLog b
        ON a.ProduccionId = b.ProduccionId
    WHERE UPPER(LTRIM(RTRIM(a.CodigoEtiqueta))) IN @Codigos
)
SELECT
    u.CodigoEtiqueta,
    ColectorId = CONVERT(varchar(20), u.EtiquetacionId),
    Etiquetacion = ISNULL(c.Nombre, CONVERT(varchar(20), u.EtiquetacionId))
FROM UltimoLog u
LEFT JOIN {dbColector}.dbo.COLECTOR c
    ON c.ColectorId = u.EtiquetacionId
   AND c.SistemaId = 'eti'
WHERE u.rn = 1
ORDER BY u.CodigoEtiqueta;
";

                using var cn = new SqlConnection(cs);

                var rows = (await cn.QueryAsync(sql, new { Codigos = codigos })).ToList();

                return Ok(new
                {
                    ok = true,
                    source,
                    rows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "EtiquetacionActualEtiquetas ERROR");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = ex.Message
                });
            }
        }
        // ========================= AVISOS DE MOVILIZACION SENASICA =========================
        // Modulo independiente de Entregas SAP.
        // Fuente oficial: ConnectionStrings:CadenaMeatTIF
        // Requiere: dbo.vw_AvisosMovilizacion_TIF

        [HttpGet("AvisosMovilizacion")]
        [RevisarPermiso("AVISOS_MOVILIZACION", "LEER")]
        public IActionResult AvisosMovilizacion(
            DateTime? desde,
            DateTime? hasta,
            string cliente = "",
            string venta = "",
            string lote = "",
            string source = "TIF",
            string planta = "",
            string origen = "")
        {
            source = ResolveAvisosSource(source, planta, origen);

            var d1 = (desde ?? DateTime.Today).Date;
            var d2Visible = (hasta ?? DateTime.Today).Date;

            var vm = new AvisosMovilizacionPageVM
            {
                Desde = d1,
                Hasta = d2Visible,
                Cliente = cliente ?? "",
                Venta = venta ?? "",
                Lote = lote ?? "",

                // Importante: aquí NO se cargan datos pesados.
                // La vista se abre rápido y después llama AvisosMovilizacionData por AJAX.
                Rows = new List<AvisoMovilizacionResumenVM>()
            };

            ViewBag.Source = source;
            ViewBag.Planta = GetAvisosSourceLabel(source);

            return View("~/Views/ProcesosCG/AvisosMovilizacion.cshtml", vm);
        }

        [HttpGet("AvisosMovilizacionData")]
        [RevisarPermiso("AVISOS_MOVILIZACION", "LEER")]
        public async Task<IActionResult> AvisosMovilizacionData(
            DateTime? desde,
            DateTime? hasta,
            string cliente = "",
            string venta = "",
            string lote = "",
            string source = "TIF",
            string planta = "",
            string origen = "",
            bool cargarTif = false,
            int tamanoLote = 200,
            CancellationToken ct = default)
        {
            source = ResolveAvisosSource(source, planta, origen);
            tamanoLote = Math.Clamp(tamanoLote, 1, 500);

            try
            {
                var d1 = (desde ?? DateTime.Today).Date;
                var d2Visible = (hasta ?? DateTime.Today).Date;
                var d2Exclusive = d2Visible.AddDays(1);

                List<AvisoMovilizacionResumenVM> rows;

                if (source == "P1")
                {
                    /*
                     * P1 se consulta en dos etapas:
                     *   cargarTif = false -> devuelve inmediatamente la información local.
                     *   cargarTif = true  -> consulta SERVERTIF y devuelve la información completa.
                     */
                    rows = await ObtenerResumenAvisosMovilizacionP1SpAsync(
                        d1,
                        d2Exclusive,
                        cliente ?? "",
                        venta ?? "",
                        lote ?? "",
                        cargarTif,
                        tamanoLote,
                        ct
                    );
                }
                else
                {
                    // Planta TIF conserva exactamente su flujo original.
                    rows = await ObtenerResumenAvisosMovilizacionTifAsync(
                        d1,
                        d2Exclusive,
                        cliente ?? "",
                        venta ?? "",
                        lote ?? "",
                        ct
                    );
                }

                return Ok(new
                {
                    ok = true,
                    source,
                    planta = GetAvisosSourceLabel(source),

                    // La vista utiliza estos campos para mostrar el progreso.
                    etapa = source == "P1"
                        ? (cargarTif ? "TIF" : "LOCAL")
                        : "COMPLETA",

                    tifCompletado = source != "P1" || cargarTif,

                    desde = d1.ToString("yyyy-MM-dd"),
                    hasta = d2Visible.ToString("yyyy-MM-dd"),
                    totalSolicitudes = rows.Count,
                    totalCajas = rows.Sum(x => x.TotalCajas),
                    totalKg = rows.Sum(x => x.TotalKg),
                    rows
                });
            }
            catch (OperationCanceledException)
            {
                return StatusCode(499, new
                {
                    ok = false,
                    source,
                    etapa = source == "P1" && cargarTif ? "TIF" : "LOCAL",
                    msg = "Consulta cancelada por cambio de filtro."
                });
            }
            catch (SqlException ex) when (ex.Number == -2)
            {
                _logger.LogError(
                    ex,
                    "Timeout SQL en AvisosMovilizacionData. Source={Source} CargarTif={CargarTif}",
                    source,
                    cargarTif
                );

                return StatusCode(504, new
                {
                    ok = false,
                    source,
                    etapa = source == "P1" && cargarTif ? "TIF" : "LOCAL",
                    msg = source == "P1" && cargarTif
                        ? "La información local ya fue cargada, pero la consulta TIF tardó demasiado."
                        : $"Timeout SQL al cargar avisos de movilización para {GetAvisosSourceLabel(source)}.",
                    error = ex.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error en AvisosMovilizacionData. Source={Source} CargarTif={CargarTif}",
                    source,
                    cargarTif
                );

                return StatusCode(500, new
                {
                    ok = false,
                    source,
                    etapa = source == "P1" && cargarTif ? "TIF" : "LOCAL",
                    msg = source == "P1" && cargarTif
                        ? "La información local permanece visible, pero no fue posible completar la consulta TIF."
                        : $"Error al cargar avisos de movilización para {GetAvisosSourceLabel(source)}.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        [HttpGet("AvisosMovilizacionDetalle")]
        [RevisarPermiso("AVISOS_MOVILIZACION", "LEER")]
        public async Task<IActionResult> AvisosMovilizacionDetalle(
            [FromQuery] string id,
            [FromQuery] DateTime? desde = null,
            [FromQuery] DateTime? hasta = null,
            [FromQuery] string cliente = "",
            [FromQuery] string venta = "",
            [FromQuery] string lote = "",
            [FromQuery] string source = "TIF",
            [FromQuery] string planta = "",
            [FromQuery] string origen = "",
            [FromQuery] bool cargarTif = false,
            [FromQuery] int tamanoLote = 50,
            CancellationToken ct = default)
        {
            source = ResolveAvisosSource(source, planta, origen);
            tamanoLote = Math.Clamp(tamanoLote, 1, 200);

            try
            {
                var ids = ParseSolicitudesAvisos(id);

                if (!ids.Any())
                    return BadRequest(new { ok = false, msg = "Solicitud requerida." });

                List<AvisoMovilizacionDetalleApiRow> rowsApi;

                if (source == "P1")
                {
                    var d1 = (desde ?? DateTime.Today).Date;
                    var d2Visible = (hasta ?? DateTime.Today).Date;
                    var d2Exclusive = d2Visible.AddDays(1);

                    /*
                     * cargarTif=false:
                     *   Devuelve inmediatamente toda la información local.
                     *
                     * cargarTif=true:
                     *   La vista lo invoca después, un lote a la vez, para actualizar
                     *   únicamente las fechas TIF sin bloquear la carga local.
                     */
                    var spRows = await ConsultarAvisosMovilizacionP1SpRowsAsync(
                        d1,
                        d2Exclusive,
                        cliente ?? "",
                        venta ?? "",
                        lote ?? "",
                        cargarTif,
                        tamanoLote,
                        ct
                    );

                    var set = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);

                    rowsApi = spRows
                        .Where(x => set.Contains((x.solicitud_surtido_id ?? "").Trim()))
                        .Select(MapAvisoMovilizacionP1ApiRow)
                        .ToList();
                }
                else
                {
                    var rows = await ObtenerDetalleAvisosMovilizacionTifAsync(ids);

                    rowsApi = rows
                        .Select((x, index) => MapAvisoMovilizacionDetalleApiRow(x, index))
                        .ToList();
                }

                return Ok(new
                {
                    ok = true,
                    source,
                    planta = GetAvisosSourceLabel(source),
                    etapa = source == "P1"
                        ? (cargarTif ? "TIF" : "LOCAL")
                        : "COMPLETA",
                    tifCompletado = source != "P1" || cargarTif,
                    solicitud = ids.FirstOrDefault() ?? "",
                    totalPartidas = rowsApi.Count,
                    totalCajas = rowsApi.Sum(x => x.CuentaDeEtiqueta),
                    totalKg = rowsApi.Sum(x => x.SumaDeKg),
                    rows = rowsApi
                });
            }
            catch (OperationCanceledException)
            {
                return StatusCode(499, new
                {
                    ok = false,
                    source,
                    etapa = source == "P1" && cargarTif ? "TIF" : "LOCAL",
                    msg = "Consulta de detalle cancelada."
                });
            }
            catch (SqlException ex) when (ex.Number == -2)
            {
                _logger.LogError(
                    ex,
                    "Timeout en detalle de aviso. Id={Id} Source={Source} CargarTif={CargarTif} Lote={Lote}",
                    id,
                    source,
                    cargarTif,
                    lote
                );

                return StatusCode(504, new
                {
                    ok = false,
                    source,
                    etapa = source == "P1" && cargarTif ? "TIF" : "LOCAL",
                    msg = source == "P1" && cargarTif
                        ? $"El lote {lote} tardó demasiado al consultar TIF. Los datos locales permanecen visibles."
                        : $"La información local del detalle tardó demasiado para {GetAvisosSourceLabel(source)}.",
                    error = ex.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error al consultar detalle de aviso. Id={Id} Source={Source} CargarTif={CargarTif} Lote={Lote}",
                    id,
                    source,
                    cargarTif,
                    lote
                );

                return StatusCode(500, new
                {
                    ok = false,
                    source,
                    etapa = source == "P1" && cargarTif ? "TIF" : "LOCAL",
                    msg = source == "P1" && cargarTif
                        ? $"No fue posible completar las fechas TIF del lote {lote}. Los datos locales permanecen visibles."
                        : $"Error al consultar detalle para {GetAvisosSourceLabel(source)}.",
                    error = ex.Message
                });
            }
        }

        [HttpGet("AvisosMovilizacionExcel")]
        [RevisarPermiso("AVISOS_MOVILIZACION", "LEER")]
        public async Task<IActionResult> AvisosMovilizacionExcel(
            [FromQuery] string ids = "",
            [FromQuery] string solicitudes = "",
            [FromQuery] DateTime? desde = null,
            [FromQuery] DateTime? hasta = null,
            [FromQuery] string cliente = "",
            [FromQuery] string venta = "",
            [FromQuery] string lote = "",
            [FromQuery] string source = "TIF",
            [FromQuery] string planta = "",
            [FromQuery] string origen = "")
        {
            source = ResolveAvisosSource(source, planta, origen);

            try
            {
                var rawIds = !string.IsNullOrWhiteSpace(ids) ? ids : solicitudes;
                var solicitudesList = ParseSolicitudesAvisos(rawIds);

                if (!solicitudesList.Any())
                    return BadRequest("Selecciona al menos una solicitud para generar el Aviso de Movilización.");

                if (solicitudesList.Count > 250)
                    return BadRequest("Selecciona máximo 250 solicitudes por Excel para evitar tiempo de espera.");

                var rows = await ObtenerDetalleAvisosMovilizacionAsync(solicitudesList, source, desde, hasta, cliente, venta, lote);

                if (rows == null || !rows.Any())
                    return NotFound($"No se encontró información para las solicitudes seleccionadas en {GetAvisosSourceLabel(source)}.");

                var excelBytes = CrearExcelAvisosMovilizacion(rows);
                var fileName = $"Avisos_Movilizacion_{source}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";

                return File(
                    excelBytes,
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    fileName
                );
            }
            catch (SqlException ex) when (ex.Number == -2)
            {
                _logger.LogError(ex, "Timeout SQL al generar AvisosMovilizacionExcel. Source={Source} Ids={Ids}", source, ids);
                return StatusCode(504, "Timeout SQL al consultar avisos de movilización.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al generar AvisosMovilizacionExcel. Source={Source} Ids={Ids}", source, ids);
                return StatusCode(500, "Error al generar Excel de avisos de movilización: " + ex.Message);
            }
        }

        [HttpPost("EnviarAvisosMovilizacionSenasica")]
        [RevisarPermiso("AVISOS_MOVILIZACION", "ESCRIBIR")]
        public async Task<IActionResult> EnviarAvisosMovilizacionSenasica(
            [FromBody] EnviarAvisosMovilizacionRequest req,
            [FromQuery] DateTime? desde = null,
            [FromQuery] DateTime? hasta = null,
            [FromQuery] string cliente = "",
            [FromQuery] string venta = "",
            [FromQuery] string lote = "",
            [FromQuery] string source = "TIF",
            [FromQuery] string planta = "",
            [FromQuery] string origen = "")
        {
            source = ResolveAvisosSource(source, planta, origen);

            try
            {
                if (req == null)
                    return BadRequest(new { ok = false, msg = "Solicitud vacía." });

                var solicitudes = (req.Solicitudes ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (!solicitudes.Any())
                    return BadRequest(new { ok = false, msg = "No se recibieron solicitudes para enviar." });

                var correoMedico = (req.CorreoMedico ?? "").Trim();

                if (string.IsNullOrWhiteSpace(correoMedico))
                    correoMedico = (_configuration["Senasica:CorreoMedicoDefault"] ?? "").Trim();

                if (string.IsNullOrWhiteSpace(correoMedico))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "Captura el correo del médico SENASICA o configura Senasica:CorreoMedicoDefault en appsettings."
                    });
                }

                var rows = await ObtenerDetalleAvisosMovilizacionAsync(solicitudes, source, desde, hasta, cliente, venta, lote);

                if (!rows.Any())
                {
                    return NotFound(new
                    {
                        ok = false,
                        source,
                        msg = $"No se encontró información para las solicitudes seleccionadas en {GetAvisosSourceLabel(source)}."
                    });
                }

                var usuario = User?.Identity?.Name ?? "";
                var asunto = string.Format("Avisos de movilización {0} - {1:dd/MM/yyyy HH:mm}", GetAvisosSourceLabel(source), DateTime.Now);
                var html = BuildAvisosMovilizacionHtml(rows, req.Comentarios ?? "", usuario);
                var excelBytes = CrearExcelAvisosMovilizacion(rows);
                var excelName = string.Format("Avisos_Movilizacion_{0}_{1:yyyyMMdd_HHmm}.xlsx", source, DateTime.Now);

                await EnviarCorreoAvisosMovilizacionAsync(
                    correoMedico,
                    asunto,
                    html,
                    excelBytes,
                    excelName
                );

                return Ok(new
                {
                    ok = true,
                    source,
                    planta = GetAvisosSourceLabel(source),
                    msg = $"Aviso(s) de movilización enviados al médico SENASICA para {GetAvisosSourceLabel(source)}.",
                    totalSolicitudes = rows.Select(x => x.SolicitudSurtidoId).Distinct().Count(),
                    totalPartidas = rows.Count,
                    totalCajas = rows.Sum(x => x.CuentaDeEtiqueta),
                    totalKg = rows.Sum(x => x.SumaDeKg),
                    correoMedico
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al enviar avisos de movilización SENASICA. Source={Source}", source);

                return StatusCode(500, new
                {
                    ok = false,
                    source,
                    msg = "Error interno al enviar avisos de movilización SENASICA.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message,
                    detalle = ex.ToString()
                });
            }
        }

        private static string ResolveAvisosSource(string source, string planta = "", string origen = "")
        {
            var raw = !string.IsNullOrWhiteSpace(source)
                ? source
                : (!string.IsNullOrWhiteSpace(planta) ? planta : origen);

            return NormalizeSource(raw);
        }

        private static string GetAvisosSourceLabel(string source)
        {
            return NormalizeSource(source) == "P1" ? "Planta 1" : "Planta TIF";
        }

        private string GetAvisosMovilizacionConnectionString(string source)
        {
            source = NormalizeSource(source);
            var key = source == "P1" ? "CadenaMeatP1" : "CadenaMeatTIF";
            var cs = _configuration.GetConnectionString(key);

            if (string.IsNullOrWhiteSpace(cs))
                throw new Exception($"No existe la cadena de conexión '{key}' en appsettings.");

            return cs;
        }

        private static string GetAvisosMovilizacionViewName(string source)
        {
            // Solo TIF usa vista. Planta 1 se resuelve desde Transferencias + Meat_P1.
            return "dbo.vw_AvisosMovilizacion_TIF";
        }


        private sealed class AvisoMovilizacionP1SpRow
        {
            public string planta { get; set; } = "";
            public string solicitud_surtido_id { get; set; } = "";
            public string venta { get; set; } = "";
            public string cliente { get; set; } = "";
            public DateTime? fecha_venta { get; set; }
            public string fecha_venta_txt { get; set; } = "";
            public string sku { get; set; } = "";
            public string producto { get; set; } = "";
            public string lote { get; set; } = "";
            public DateTime? fecha_sacrificio { get; set; }
            public string fecha_sacrificio_txt { get; set; } = "";
            public DateTime? fecha_produccion { get; set; }
            public string fecha_produccion_txt { get; set; } = "";
            public DateTime? fecha_caducidad { get; set; }
            public string fecha_caducidad_txt { get; set; } = "";
            public int cuenta_de_etiqueta { get; set; }
            public decimal suma_de_kg { get; set; }

            // Columnas adicionales del procedimiento en dos etapas.
            public string registro_key { get; set; } = "";
            public bool requiere_tif { get; set; }
            public string estado_tif { get; set; } = "";
            public string mensaje_tif { get; set; } = "";
        }


        private sealed class AvisoMovilizacionDetalleApiRow
        {
            public string DetalleKey { get; set; } = "";
            public string Planta { get; set; } = "";
            public string SolicitudSurtidoId { get; set; } = "";
            public string Venta { get; set; } = "";
            public string Cliente { get; set; } = "";
            public DateTime? FechaVenta { get; set; }
            public string FechaVentaTxt { get; set; } = "";
            public string Sku { get; set; } = "";
            public string Producto { get; set; } = "";
            public string Lote { get; set; } = "";
            public DateTime? FechaSacrificio { get; set; }
            public string FechaSacrificioTxt { get; set; } = "";
            public DateTime? FechaProduccion { get; set; }
            public string FechaProduccionTxt { get; set; } = "";
            public DateTime? FechaCaducidad { get; set; }
            public string FechaCaducidadTxt { get; set; } = "";
            public int CuentaDeEtiqueta { get; set; }
            public decimal SumaDeKg { get; set; }
            public bool RequiereTif { get; set; }
            public string EstadoTif { get; set; } = "";
            public string MensajeTif { get; set; } = "";
        }

        private static AvisoMovilizacionDetalleApiRow MapAvisoMovilizacionP1ApiRow(
            AvisoMovilizacionP1SpRow x)
        {
            return new AvisoMovilizacionDetalleApiRow
            {
                DetalleKey = (x.registro_key ?? "").Trim(),
                Planta = "Planta 1",
                SolicitudSurtidoId = (x.solicitud_surtido_id ?? "").Trim(),
                Venta = x.venta ?? "",
                Cliente = x.cliente ?? "",
                FechaVenta = x.fecha_venta,
                FechaVentaTxt = x.fecha_venta_txt ?? "",
                Sku = x.sku ?? "",
                Producto = x.producto ?? "",
                Lote = x.lote ?? "",
                FechaSacrificio = x.fecha_sacrificio,
                FechaSacrificioTxt = x.fecha_sacrificio_txt ?? "",
                FechaProduccion = x.fecha_produccion,
                FechaProduccionTxt = x.fecha_produccion_txt ?? "",
                FechaCaducidad = x.fecha_caducidad,
                FechaCaducidadTxt = x.fecha_caducidad_txt ?? "",
                CuentaDeEtiqueta = x.cuenta_de_etiqueta,
                SumaDeKg = x.suma_de_kg,
                RequiereTif = x.requiere_tif,
                EstadoTif = x.estado_tif ?? "",
                MensajeTif = x.mensaje_tif ?? ""
            };
        }

        private static AvisoMovilizacionDetalleApiRow MapAvisoMovilizacionDetalleApiRow(
            AvisoMovilizacionDetalleVM x,
            int index)
        {
            var solicitud = (x.SolicitudSurtidoId ?? "").Trim();
            var sku = (x.Sku ?? "").Trim();
            var lote = (x.Lote ?? "").Trim();
            var fecha = x.FechaProduccion?.ToString("yyyyMMdd") ?? "SINFECHA";

            return new AvisoMovilizacionDetalleApiRow
            {
                DetalleKey = $"{solicitud}|{sku}|{lote}|{fecha}|{index}",
                Planta = x.Planta ?? "",
                SolicitudSurtidoId = solicitud,
                Venta = x.Venta ?? "",
                Cliente = x.Cliente ?? "",
                FechaVenta = x.FechaVenta,
                FechaVentaTxt = x.FechaVenta?.ToString("dd/MM/yyyy") ?? "",
                Sku = x.Sku ?? "",
                Producto = x.Producto ?? "",
                Lote = x.Lote ?? "",
                FechaSacrificio = x.FechaSacrificio,
                FechaSacrificioTxt = x.FechaSacrificio?.ToString("dd/MM/yyyy") ?? "",
                FechaProduccion = x.FechaProduccion,
                FechaProduccionTxt = x.FechaProduccion?.ToString("dd/MM/yyyy") ?? "",
                FechaCaducidad = x.FechaCaducidad,
                FechaCaducidadTxt = x.FechaCaducidad?.ToString("dd/MM/yyyy") ?? "",
                CuentaDeEtiqueta = x.CuentaDeEtiqueta,
                SumaDeKg = x.SumaDeKg,
                RequiereTif = false,
                EstadoTif = "NO APLICA",
                MensajeTif = "La información corresponde directamente a Planta TIF."
            };
        }

        private static DateTime? MinDateOrNull(IEnumerable<DateTime?> values)
        {
            var list = values
                .Where(x => x.HasValue)
                .Select(x => x.Value)
                .ToList();

            return list.Any() ? list.Min() : null;
        }

        private static DateTime? MaxDateOrNull(IEnumerable<DateTime?> values)
        {
            var list = values
                .Where(x => x.HasValue)
                .Select(x => x.Value)
                .ToList();

            return list.Any() ? list.Max() : null;
        }

        private async Task<List<AvisoMovilizacionP1SpRow>> ConsultarAvisosMovilizacionP1SpRowsAsync(
            DateTime desde,
            DateTime hasta,
            string cliente,
            string venta,
            string lote,
            bool cargarTif,
            int tamanoLote = 200,
            CancellationToken ct = default)
        {
            var cs = _configuration.GetConnectionString("CadenaMeatP1");

            if (string.IsNullOrWhiteSpace(cs))
                throw new Exception("No existe la cadena de conexión 'CadenaMeatP1' en appsettings.");

            tamanoLote = Math.Clamp(tamanoLote, 1, 500);

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);

            var rows = await cn.QueryAsync<AvisoMovilizacionP1SpRow>(
                new CommandDefinition(
                    "dbo.sp_AvisosMovilizacion_P1",
                    new
                    {
                        Desde = desde,
                        Hasta = hasta,
                        Cliente = (cliente ?? "").Trim(),
                        Venta = (venta ?? "").Trim(),
                        Lote = (lote ?? "").Trim(),
                        CargarTIF = cargarTif,
                        TamanoLote = tamanoLote
                    },
                    commandType: CommandType.StoredProcedure,
                    commandTimeout: cargarTif ? 180 : 60,
                    cancellationToken: ct
                )
            );

            return rows.ToList();
        }

        private async Task<List<AvisoMovilizacionDetalleVM>> ObtenerDetalleAvisosMovilizacionP1SpAsync(
            DateTime desde,
            DateTime hasta,
            string cliente,
            string venta,
            string lote,
            bool cargarTif,
            int tamanoLote = 200,
            CancellationToken ct = default)
        {
            var rows = await ConsultarAvisosMovilizacionP1SpRowsAsync(
                desde,
                hasta,
                cliente,
                venta,
                lote,
                cargarTif,
                tamanoLote,
                ct
            );

            return rows.Select(x => new AvisoMovilizacionDetalleVM
            {
                Planta = "Planta 1",
                SolicitudSurtidoId = (x.solicitud_surtido_id ?? "").Trim(),
                Venta = x.venta ?? "",
                Cliente = x.cliente ?? "",
                FechaVenta = x.fecha_venta,
                Sku = x.sku ?? "",
                Producto = x.producto ?? "",
                Lote = x.lote ?? "",
                FechaSacrificio = x.fecha_sacrificio,
                FechaProduccion = x.fecha_produccion,
                FechaCaducidad = x.fecha_caducidad,
                CuentaDeEtiqueta = x.cuenta_de_etiqueta,
                SumaDeKg = x.suma_de_kg
            }).ToList();
        }

        private async Task<List<AvisoMovilizacionResumenVM>> ObtenerResumenAvisosMovilizacionP1SpAsync(
            DateTime desde,
            DateTime hasta,
            string cliente,
            string venta,
            string lote,
            bool cargarTif,
            int tamanoLote = 200,
            CancellationToken ct = default)
        {
            var detalle = await ObtenerDetalleAvisosMovilizacionP1SpAsync(
                desde,
                hasta,
                cliente,
                venta,
                lote,
                cargarTif,
                tamanoLote,
                ct
            );

            return detalle
                .GroupBy(x => new
                {
                    x.SolicitudSurtidoId,
                    FechaVenta = x.FechaVenta?.Date
                })
                .Select(g => new AvisoMovilizacionResumenVM
                {
                    SolicitudSurtidoId = g.Key.SolicitudSurtidoId,
                    Venta = g.Select(x => x.Venta)
                        .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "",
                    Cliente = g.Select(x => x.Cliente)
                        .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "",
                    FechaVenta = g.Key.FechaVenta,

                    Lotes = string.Join(", ",
                        g.Select(x => x.Lote)
                         .Where(x => !string.IsNullOrWhiteSpace(x))
                         .Distinct()
                         .OrderBy(x => x)
                    ),

                    TotalPartidas = g.Count(),
                    TotalCajas = g.Sum(x => x.CuentaDeEtiqueta),
                    TotalKg = g.Sum(x => x.SumaDeKg),

                    FechaSacrificioMin = MinDateOrNull(g.Select(x => x.FechaSacrificio)),
                    FechaSacrificioMax = MaxDateOrNull(g.Select(x => x.FechaSacrificio)),

                    FechaProduccionMin = MinDateOrNull(g.Select(x => x.FechaProduccion)),
                    FechaProduccionMax = MaxDateOrNull(g.Select(x => x.FechaProduccion)),

                    FechaCaducidadMin = MinDateOrNull(g.Select(x => x.FechaCaducidad)),
                    FechaCaducidadMax = MaxDateOrNull(g.Select(x => x.FechaCaducidad))
                })
                .OrderByDescending(x => x.FechaVenta)
                .ThenByDescending(x => x.SolicitudSurtidoId)
                .ThenBy(x => x.Venta)
                .ThenBy(x => x.Cliente)
                .ToList();
        }


        private async Task<List<AvisoMovilizacionResumenVM>> ObtenerResumenAvisosMovilizacionP1RapidoAsync(
            DateTime desde,
            DateTime hasta,
            string cliente,
            string venta,
            string lote,
            CancellationToken ct)
        {
            const string sql = @"
;WITH Base AS
(
    SELECT
        TransferenciaId = a.TransferenciaId,
        Pedido = LTRIM(RTRIM(CONVERT(nvarchar(50), a.Pedido))) COLLATE Modern_Spanish_CI_AS,
        Destino = CONVERT(nvarchar(200), ISNULL(a.Destino, N'')) COLLATE Modern_Spanish_CI_AS,
        FechaVenta = CONVERT(date, a.Fecha),
        ProductoCodigo = CONVERT(nvarchar(50), ISNULL(a.ProductoCodigo, N'')) COLLATE Modern_Spanish_CI_AS,
        Cajas = ISNULL(a.Cajas, 0),
        Peso = CAST(ISNULL(a.Peso, 0) AS decimal(18,3))
    FROM dbo.RomaneoTransferencias a
    WHERE a.Fecha >= @Desde
      AND a.Fecha <  @Hasta
      AND (@Cliente = '' OR CONVERT(nvarchar(200), ISNULL(a.Destino, N'')) LIKE '%' + @Cliente + '%')
      AND (@Venta   = '' OR LTRIM(RTRIM(CONVERT(nvarchar(50), a.Pedido))) LIKE '%' + @Venta + '%')
      AND
      (
            @Lote = ''
         OR EXISTS
            (
                SELECT 1
                FROM dbo.TransferenciaScanEtiqueta te
                WHERE te.TransferenciaId = a.TransferenciaId
                  AND
                  (
                        CONVERT(nvarchar(200), ISNULL(te.CodigoEtiqueta, N'')) LIKE '%' + @Lote + '%'
                     OR CONVERT(nvarchar(50),  ISNULL(te.Sku, N''))            LIKE '%' + @Lote + '%'
                  )
            )
      )
)
SELECT TOP (500)
    SolicitudSurtidoId = Pedido,
    Venta = Pedido,
    Cliente = MAX(Destino),
    FechaVenta = FechaVenta,
    Lotes = CONVERT(nvarchar(max), N''),
    TotalPartidas = COUNT(DISTINCT NULLIF(ProductoCodigo, N'')),
    TotalCajas = SUM(Cajas),
    TotalKg = CAST(SUM(Peso) AS decimal(18,3)),
    FechaSacrificioMin = CONVERT(date, NULL),
    FechaSacrificioMax = CONVERT(date, NULL),
    FechaProduccionMin = CONVERT(date, NULL),
    FechaProduccionMax = CONVERT(date, NULL),
    FechaCaducidadMin = CONVERT(date, NULL),
    FechaCaducidadMax = CONVERT(date, NULL)
FROM Base
WHERE Pedido <> N''
GROUP BY
    Pedido,
    FechaVenta
ORDER BY
    FechaVenta DESC,
    Pedido DESC
OPTION (RECOMPILE);";

            var cn = _db.Database.GetDbConnection();
            var shouldClose = cn.State == ConnectionState.Closed;

            if (shouldClose)
                await cn.OpenAsync(ct);

            try
            {
                var rows = await cn.QueryAsync<AvisoMovilizacionResumenVM>(
                    new CommandDefinition(
                        sql,
                        new
                        {
                            Desde = desde,
                            Hasta = hasta,
                            Cliente = (cliente ?? "").Trim(),
                            Venta = (venta ?? "").Trim(),
                            Lote = (lote ?? "").Trim()
                        },
                        cancellationToken: ct,
                        commandTimeout: 30
                    )
                );

                return rows.ToList();
            }
            finally
            {
                if (shouldClose)
                    await cn.CloseAsync();
            }
        }

        private async Task<List<AvisoMovilizacionDetalleVM>> ObtenerDetalleAvisosMovilizacionAsync(
            IEnumerable<string> solicitudes,
            string source,
            DateTime? desde = null,
            DateTime? hasta = null,
            string cliente = "",
            string venta = "",
            string lote = "",
            bool cargarTif = true,
            int tamanoLote = 200,
            CancellationToken ct = default)
        {
            source = ResolveAvisosSource(source);

            if (source != "P1")
                return await ObtenerDetalleAvisosMovilizacionTifAsync(solicitudes);

            var ids = (solicitudes ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!ids.Any())
                return new List<AvisoMovilizacionDetalleVM>();

            var d1 = (desde ?? DateTime.Today).Date;
            var d2Visible = (hasta ?? DateTime.Today).Date;
            var d2Exclusive = d2Visible.AddDays(1);

            /*
             * Por defecto, PDF, Excel y envío SENASICA continúan utilizando
             * cargarTif=true. El modal de detalle puede solicitar primero
             * cargarTif=false y después enriquecer cada lote.
             */
            var rows = await ObtenerDetalleAvisosMovilizacionP1SpAsync(
                d1,
                d2Exclusive,
                cliente ?? "",
                venta ?? "",
                lote ?? "",
                cargarTif,
                tamanoLote,
                ct
            );

            var set = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);

            return rows
                .Where(x => set.Contains((x.SolicitudSurtidoId ?? "").Trim()))
                .ToList();
        }

        private async Task<List<AvisoMovilizacionDetalleVM>> ObtenerDetalleAvisosMovilizacionP1Async(IEnumerable<string> solicitudes)
        {
            var pedidos = (solicitudes ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!pedidos.Any())
                return new List<AvisoMovilizacionDetalleVM>();

            const string sql = @"
/* ============================================================
   AVISO DE MOVILIZACION PLANTA 1
   Basado en la misma lógica del Excel de Transferencias.
   ============================================================ */
;WITH BaseEtiquetas AS (
    SELECT
        a.TransferenciaId,
        Pedido = LTRIM(RTRIM(CONVERT(nvarchar(50), a.Consecutivo))) COLLATE Modern_Spanish_CI_AS,
        Destino = CONVERT(nvarchar(200), ISNULL(a.Destino, N'')) COLLATE Modern_Spanish_CI_AS,
        FechaSolicitud = CONVERT(date, a.FechaSolicitud),
        ProductoCodigo = CONVERT(nvarchar(50), ISNULL(d.ProductoCodigo, c.Sku)) COLLATE Modern_Spanish_CI_AS,
        ProductoNombre = CONVERT(nvarchar(200), ISNULL(d.ProductoNombre, c.Sku)) COLLATE Modern_Spanish_CI_AS,
        Sku = CONVERT(nvarchar(50), c.Sku) COLLATE Modern_Spanish_CI_AS,
        CodigoEtiqueta = CONVERT(nvarchar(200), LTRIM(RTRIM(c.CodigoEtiqueta))) COLLATE Modern_Spanish_CI_AS,
        Kg = CAST(COALESCE(c.Kg, 0) AS decimal(18,4))
    FROM dbo.PedidosTransferencia a
    INNER JOIN dbo.TransferenciaScanEtiqueta c
        ON a.TransferenciaId = c.TransferenciaId
    LEFT JOIN dbo.ArticuloSap d
        ON c.Sku = d.ProductoCodigo
    WHERE
        LTRIM(RTRIM(CONVERT(nvarchar(50), a.Consecutivo))) IN @Solicitudes
        OR LTRIM(RTRIM(CONVERT(nvarchar(50), a.TransferenciaId))) IN @Solicitudes
),

EtiquetasPedido AS (
    SELECT DISTINCT CodigoEtiqueta
    FROM BaseEtiquetas
),

LogP1 AS (
    SELECT
        CodigoEtiqueta,
        ProduccionId,
        EtiquetacionId,
        FechaHoraEvento,
        rn = ROW_NUMBER() OVER (PARTITION BY CodigoEtiqueta ORDER BY FechaHoraEvento DESC)
    FROM (
        SELECT
            CodigoEtiqueta = CONVERT(nvarchar(200), LTRIM(RTRIM(pel.CodigoEtiqueta))) COLLATE Modern_Spanish_CI_AS,
            pel.ProduccionId,
            pel.EtiquetacionId,
            pel.FechaHoraEvento
        FROM [Meat_P1].Meat.dbo.ProduccionEtiquetacionLog pel
        INNER JOIN EtiquetasPedido ep
            ON CONVERT(nvarchar(200), LTRIM(RTRIM(pel.CodigoEtiqueta))) COLLATE Modern_Spanish_CI_AS
             = ep.CodigoEtiqueta
    ) x
),

ConLog AS (
    SELECT
        b.Pedido,
        b.Destino,
        b.FechaSolicitud,
        b.ProductoCodigo,
        b.ProductoNombre,
        b.Sku,
        b.CodigoEtiqueta,
        b.Kg,
        ProduccionId = lp.ProduccionId,
        EtiquetacionId = lp.EtiquetacionId
    FROM BaseEtiquetas b
    LEFT JOIN LogP1 lp
        ON lp.CodigoEtiqueta = b.CodigoEtiqueta
       AND lp.rn = 1
),

ProdP1 AS (
    SELECT
        pr.ProduccionId,
        SKU = CONVERT(nvarchar(50), pr.Articulo) COLLATE Modern_Spanish_CI_AS,
        FechaProduccion = CONVERT(date, pr.FechaProduccion),
        PesoKg = CAST(pr.PesoNeto AS decimal(18,4)),
        pr.LoteId
    FROM [Meat_P1].Meat.dbo.Produccion pr
),

LoteP1 AS (
    SELECT
        l.LoteId,
        Lote = CONVERT(nvarchar(200), LTRIM(RTRIM(l.Nombre))) COLLATE Modern_Spanish_CI_AS
    FROM [Meat_P1].Meat.dbo.Lote l
),

ColP1 AS (
    SELECT
        ColectorId,
        DiasVida = TRY_CONVERT(int, Interface)
    FROM [Meat_P1].CommerciaNet.dbo.colector
    WHERE SistemaId = 'ETI'
),

Detalle AS (
    SELECT
        c.Pedido,
        c.Destino,
        c.FechaSolicitud,
        c.CodigoEtiqueta,

        SKU = COALESCE(
            NULLIF(c.Sku, N''),
            NULLIF(c.ProductoCodigo, N''),
            N'SIN SKU'
        ) COLLATE Modern_Spanish_CI_AS,

        Producto = COALESCE(
            NULLIF(c.ProductoNombre, N''),
            N'SIN PRODUCTO'
        ) COLLATE Modern_Spanish_CI_AS,

        Lote = COALESCE(
            lp.Lote,
            N'SIN LOTE'
        ) COLLATE Modern_Spanish_CI_AS,

        FechaProduccion = pp.FechaProduccion,

        PesoKg = COALESCE(
            pp.PesoKg,
            c.Kg,
            CAST(0 AS decimal(18,4))
        ),

        DiasVida = COALESCE(cp.DiasVida, 0),

        FechaCaducidad = CASE
            WHEN pp.FechaProduccion IS NULL THEN NULL
            ELSE DATEADD(day, COALESCE(cp.DiasVida, 0), pp.FechaProduccion)
        END,

        FechaSacrificio = TRY_CONVERT(date, sr.Referencia, 103)
    FROM ConLog c
    LEFT JOIN ProdP1 pp
        ON pp.ProduccionId = c.ProduccionId
    LEFT JOIN LoteP1 lp
        ON lp.LoteId = pp.LoteId
    LEFT JOIN ColP1 cp
        ON cp.ColectorId = c.EtiquetacionId
    LEFT JOIN [Meat_TIF].TIF_MEAT.dbo.LOTE ltf
        ON CONVERT(nvarchar(200), LTRIM(RTRIM(ltf.nombre))) COLLATE Modern_Spanish_CI_AS
         = COALESCE(lp.Lote, N'') COLLATE Modern_Spanish_CI_AS
    LEFT JOIN [Meat_TIF].TIF_MEAT.dbo.SolicitudReferencia sr
        ON sr.solicitudProduccionid = ltf.loteid
       AND sr.tiporeferenciaId = 47
)

SELECT
    Planta = N'Planta 1',
    SolicitudSurtidoId = d.Pedido,
    Venta = d.Pedido,
    Cliente = MAX(d.Destino),
    FechaVenta = MAX(d.FechaSolicitud),
    Sku = d.SKU,
    Producto = d.Producto,
    Lote = d.Lote,
    FechaSacrificio = d.FechaSacrificio,
    FechaProduccion = d.FechaProduccion,
    FechaCaducidad = d.FechaCaducidad,
    CuentaDeEtiqueta = COUNT(1),
    SumaDeKg = CAST(SUM(d.PesoKg) AS decimal(18,3))
FROM Detalle d
GROUP BY
    d.Pedido,
    d.SKU,
    d.Producto,
    d.Lote,
    d.FechaSacrificio,
    d.FechaProduccion,
    d.FechaCaducidad
ORDER BY
    d.Pedido,
    d.SKU,
    d.Producto,
    d.Lote,
    d.FechaProduccion,
    d.FechaCaducidad
OPTION (RECOMPILE);";

            var cn = _db.Database.GetDbConnection();
            var shouldClose = cn.State == ConnectionState.Closed;

            if (shouldClose)
                await cn.OpenAsync();

            try
            {
                var rows = await cn.QueryAsync<AvisoMovilizacionDetalleVM>(
                    new CommandDefinition(
                        sql,
                        new { Solicitudes = pedidos },
                        commandTimeout: 180
                    )
                );

                return rows.ToList();
            }
            finally
            {
                if (shouldClose)
                    await cn.CloseAsync();
            }
        }

        private async Task<List<AvisoMovilizacionResumenVM>> ObtenerResumenAvisosMovilizacionTifAsync(
            DateTime desde,
            DateTime hasta,
            string cliente,
            string venta,
            string lote,
            CancellationToken ct = default)
        {
            var cs = _configuration.GetConnectionString("CadenaMeatTIF");

            if (string.IsNullOrWhiteSpace(cs))
                throw new Exception("No existe la cadena de conexión 'CadenaMeatTIF' en appsettings.");

            desde = desde.Date;
            hasta = hasta.Date;

            if (hasta <= desde)
                hasta = desde.AddDays(1);

            /*
             * Primero obtenemos solamente las solicitudes del rango directamente
             * desde SolicitudSurtido. Esto evita pedirle a la vista pesada que recorra
             * todo el histórico antes de aplicar el filtro de fecha.
             */
            const string sqlSolicitudes = @"
SELECT DISTINCT
    ss.SolicitudSurtidoId
FROM TIF_MEAT.dbo.SolicitudSurtido ss
INNER JOIN TIF_MEAT.dbo.SalidaEmbarque se
    ON se.SolicitudSurtidoId = ss.SolicitudSurtidoId
WHERE ss.FechaSurtido >= @Desde
  AND ss.FechaSurtido <  @Hasta
ORDER BY ss.SolicitudSurtidoId
OPTION (RECOMPILE);";

            /*
             * La vista se consulta en bloques pequeños y el resultado se materializa
             * una sola vez en #Base. Así la concatenación de lotes ya no vuelve a
             * ejecutar la vista completa por cada solicitud.
             */
            const string sqlResumen = @"
SET NOCOUNT ON;

SELECT
    solicitud_surtido_id,
    venta,
    cliente,
    fecha_venta,
    sku,
    producto,
    lote,
    fecha_sacrificio,
    fecha_produccion,
    fecha_caducidad,
    cuenta_de_etiqueta,
    suma_de_kg
INTO #Base
FROM dbo.vw_AvisosMovilizacion_TIF
WHERE solicitud_surtido_id IN @Solicitudes
  AND fecha_venta >= @Desde
  AND fecha_venta <  @Hasta
  AND (@Cliente = N'' OR cliente LIKE N'%' + @Cliente + N'%')
  AND (@Venta   = N'' OR venta   LIKE N'%' + @Venta   + N'%')
  AND (@Lote    = N'' OR lote    LIKE N'%' + @Lote    + N'%')
OPTION (RECOMPILE);

CREATE CLUSTERED INDEX IX_Base_Solicitud_Fecha
    ON #Base (solicitud_surtido_id, fecha_venta);

SELECT
    CONVERT(nvarchar(50), b.solicitud_surtido_id) AS SolicitudSurtidoId,
    MAX(b.venta) AS Venta,
    MAX(b.cliente) AS Cliente,
    b.fecha_venta AS FechaVenta,
    ISNULL(lx.Lotes, N'') AS Lotes,
    COUNT(1) AS TotalPartidas,
    SUM(ISNULL(b.cuenta_de_etiqueta, 0)) AS TotalCajas,
    CAST(SUM(ISNULL(b.suma_de_kg, 0)) AS decimal(18,3)) AS TotalKg,
    MIN(b.fecha_sacrificio) AS FechaSacrificioMin,
    MAX(b.fecha_sacrificio) AS FechaSacrificioMax,
    MIN(b.fecha_produccion) AS FechaProduccionMin,
    MAX(b.fecha_produccion) AS FechaProduccionMax,
    MIN(b.fecha_caducidad) AS FechaCaducidadMin,
    MAX(b.fecha_caducidad) AS FechaCaducidadMax
FROM #Base b
OUTER APPLY
(
    SELECT Lotes = STUFF
    (
        (
            SELECT N', ' + x.Lote
            FROM
            (
                SELECT DISTINCT
                    Lote = NULLIF(LTRIM(RTRIM(b2.lote)), N'')
                FROM #Base b2
                WHERE b2.solicitud_surtido_id = b.solicitud_surtido_id
            ) x
            WHERE x.Lote IS NOT NULL
            ORDER BY x.Lote
            FOR XML PATH(''), TYPE
        ).value('.', 'nvarchar(max)'),
        1,
        2,
        N''
    )
) lx
GROUP BY
    b.solicitud_surtido_id,
    b.fecha_venta,
    lx.Lotes
ORDER BY
    b.fecha_venta,
    MAX(b.venta),
    MAX(b.cliente),
    b.solicitud_surtido_id
OPTION (RECOMPILE);";

            using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);

            var solicitudes = (
                await cn.QueryAsync<int>(
                    new CommandDefinition(
                        sqlSolicitudes,
                        new
                        {
                            Desde = desde,
                            Hasta = hasta
                        },
                        commandTimeout: 60,
                        cancellationToken: ct
                    )
                )
            )
            .Where(x => x > 0)
            .Distinct()
            .ToList();

            if (!solicitudes.Any())
                return new List<AvisoMovilizacionResumenVM>();

            var resultado = new List<AvisoMovilizacionResumenVM>();

            const int tamanoBloque = 300;

            for (var i = 0; i < solicitudes.Count; i += tamanoBloque)
            {
                ct.ThrowIfCancellationRequested();

                var bloque = solicitudes
                    .Skip(i)
                    .Take(tamanoBloque)
                    .ToArray();

                var filas = await cn.QueryAsync<AvisoMovilizacionResumenVM>(
                    new CommandDefinition(
                        sqlResumen,
                        new
                        {
                            Solicitudes = bloque,
                            Desde = desde,
                            Hasta = hasta,
                            Cliente = (cliente ?? "").Trim(),
                            Venta = (venta ?? "").Trim(),
                            Lote = (lote ?? "").Trim()
                        },
                        commandTimeout: 180,
                        cancellationToken: ct
                    )
                );

                resultado.AddRange(filas);
            }

            return resultado
                .OrderBy(x => x.FechaVenta)
                .ThenBy(x => x.Venta)
                .ThenBy(x => x.Cliente)
                .ThenBy(x => x.SolicitudSurtidoId)
                .ToList();
        }

        private static List<int> ParseSolicitudesAvisosInt(IEnumerable<string> solicitudes)
        {
            if (solicitudes == null)
                return new List<int>();

            return solicitudes
                .SelectMany(x => (x ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries))
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => int.TryParse(x, out var n) ? n : 0)
                .Where(x => x > 0)
                .Distinct()
                .ToList();
        }

        private static List<int> ParseSolicitudesAvisoInt(string ids)
        {
            if (string.IsNullOrWhiteSpace(ids))
                return new List<int>();

            return ids
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => int.TryParse(x, out var n) ? n : 0)
                .Where(x => x > 0)
                .Distinct()
                .ToList();
        }

        private async Task<List<AvisoMovilizacionDetalleVM>> ObtenerDetalleAvisosMovilizacionTifAsync(IEnumerable<string> solicitudes)
        {
            var ids = ParseSolicitudesAvisosInt(solicitudes);

            if (!ids.Any())
                return new List<AvisoMovilizacionDetalleVM>();

            var cs = _configuration.GetConnectionString("CadenaMeatTIF");

            if (string.IsNullOrWhiteSpace(cs))
                throw new Exception("No existe la cadena de conexión 'CadenaMeatTIF' en appsettings.");

            const string sql = @"
SELECT
    planta AS Planta,
    CONVERT(nvarchar(50), solicitud_surtido_id) AS SolicitudSurtidoId,
    venta AS Venta,
    cliente AS Cliente,
    fecha_venta AS FechaVenta,
    sku AS Sku,
    producto AS Producto,
    lote AS Lote,
    fecha_sacrificio AS FechaSacrificio,
    fecha_produccion AS FechaProduccion,
    fecha_caducidad AS FechaCaducidad,
    cuenta_de_etiqueta AS CuentaDeEtiqueta,
    suma_de_kg AS SumaDeKg
FROM dbo.vw_AvisosMovilizacion_TIF
WHERE solicitud_surtido_id IN @Solicitudes
ORDER BY
    fecha_venta,
    venta,
    cliente,
    sku,
    producto,
    lote,
    fecha_produccion,
    fecha_caducidad
OPTION (RECOMPILE);";

            using var cn = new SqlConnection(cs);

            var rows = await cn.QueryAsync<AvisoMovilizacionDetalleVM>(sql, new
            {
                Solicitudes = ids
            });

            return rows.ToList();
        }

        private static List<string> ParseSolicitudesAvisos(string ids)
        {
            return (ids ?? "")
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string BuildAvisosMovilizacionHtml(
            List<AvisoMovilizacionDetalleVM> rows,
            string comentarios,
            string usuario)
        {
            string H(string value)
            {
                return System.Net.WebUtility.HtmlEncode(value ?? "");
            }

            var totalSolicitudes = rows.Select(x => x.SolicitudSurtidoId).Distinct().Count();
            var totalCajas = rows.Sum(x => x.CuentaDeEtiqueta);
            var totalKg = rows.Sum(x => x.SumaDeKg);
            var plantaTitulo = rows.FirstOrDefault()?.Planta ?? "Planta TIF";

            var sb = new System.Text.StringBuilder();

            sb.Append($@"
<html>
<head>
<meta charset=""utf-8"">
<style>
    body {{ font-family: Arial, Helvetica, sans-serif; color:#222; font-size:12px; }}
    h2 {{ color:#8b0000; margin-bottom:4px; }}
    .muted {{ color:#666; }}
    .summary {{ margin:12px 0; padding:10px; background:#f7eeee; border:1px solid #c99; }}
    table {{ border-collapse:collapse; width:100%; }}
    th {{ background:#8b0000; color:#fff; padding:6px; border:1px solid #6b0000; }}
    td {{ padding:5px; border:1px solid #ddd; }}
    .right {{ text-align:right; }}
</style>
</head>
<body>
    <h2>Avisos de movilización {H(plantaTitulo)}</h2>
    <div class=""muted"">Generado: {DateTime.Now:dd/MM/yyyy HH:mm} | Usuario: {H(usuario)}</div>

    <div class=""summary"">
        <strong>Total solicitudes:</strong> {totalSolicitudes}<br>
        <strong>Total cajas:</strong> {totalCajas:N0}<br>
        <strong>Total kg:</strong> {totalKg}
    </div>");

            if (!string.IsNullOrWhiteSpace(comentarios))
            {
                sb.Append($@"
    <div class=""summary"">
        <strong>Comentarios:</strong><br>
        {H(comentarios)}
    </div>");
            }

            sb.Append(@"
    <table>
        <thead>
            <tr>
                <th>Solicitud</th>
                <th>Venta</th>
                <th>Cliente</th>
                <th>Fecha venta</th>
                <th>SKU</th>
                <th>Producto</th>
                <th>Lote</th>
                <th>F. sacrificio</th>
                <th>F. producción</th>
                <th>F. caducidad</th>
                <th>Cajas</th>
                <th>Kg</th>
            </tr>
        </thead>
        <tbody>");

            foreach (var r in rows)
            {
                sb.Append($@"
            <tr>
                <td>{H(r.SolicitudSurtidoId)}</td>
                <td>{H(r.Venta)}</td>
                <td>{H(r.Cliente)}</td>
                <td>{H(r.FechaVentaTxt)}</td>
                <td>{H(r.Sku)}</td>
                <td>{H(r.Producto)}</td>
                <td>{H(r.Lote)}</td>
                <td>{H(r.FechaSacrificioTxt)}</td>
                <td>{H(r.FechaProduccionTxt)}</td>
                <td>{H(r.FechaCaducidadTxt)}</td>
                <td class=""right"">{r.CuentaDeEtiqueta:N0}</td>
                <td class=""right"">{r.SumaDeKg}</td>
            </tr>");
            }

            sb.Append(@"
        </tbody>
    </table>
</body>
</html>");

            return sb.ToString();
        }

        private static byte[] CrearExcelAvisosMovilizacion(List<AvisoMovilizacionDetalleVM> rows)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Avisos");

            var headers = new[]
            {
        "Planta",
        "Solicitud",
        "Venta",
        "Cliente",
        "Fecha venta",
        "SKU",
        "Producto",
        "Lote",
        "Fecha sacrificio",
        "Fecha producción",
        "Fecha caducidad",
        "Cajas",
        "Kg"
    };

            for (int c = 0; c < headers.Length; c++)
            {
                ws.Cell(1, c + 1).Value = headers[c];
                ws.Cell(1, c + 1).Style.Font.Bold = true;
            }

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var row = i + 2;

                ws.Cell(row, 1).Value = r.Planta;
                ws.Cell(row, 2).Value = r.SolicitudSurtidoId;
                ws.Cell(row, 3).Value = r.Venta;
                ws.Cell(row, 4).Value = r.Cliente;
                ws.Cell(row, 5).Value = r.FechaVenta;
                ws.Cell(row, 6).Value = r.Sku;
                ws.Cell(row, 7).Value = r.Producto;
                ws.Cell(row, 8).Value = r.Lote;
                ws.Cell(row, 9).Value = r.FechaSacrificio;
                ws.Cell(row, 10).Value = r.FechaProduccion;
                ws.Cell(row, 11).Value = r.FechaCaducidad;
                ws.Cell(row, 12).Value = r.CuentaDeEtiqueta;
                ws.Cell(row, 13).Value = r.SumaDeKg;
            }

            ws.Columns().AdjustToContents();

            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            return ms.ToArray();
        }

        private async Task EnviarCorreoAvisosMovilizacionAsync(
            string destinatarios,
            string asunto,
            string html,
            byte[] attachmentBytes,
            string attachmentFileName)
        {
            var host = (_configuration["Smtp:Host"] ?? "").Trim();

            if (string.IsNullOrWhiteSpace(host))
                throw new Exception("No existe configuración Smtp:Host en appsettings.");

            var from = (_configuration["Smtp:From"] ?? "").Trim();
            var user = (_configuration["Smtp:User"] ?? "").Trim();
            var password = _configuration["Smtp:Password"] ?? "";

            if (string.IsNullOrWhiteSpace(from))
                from = user;

            if (string.IsNullOrWhiteSpace(from))
                throw new Exception("No existe configuración Smtp:From o Smtp:User en appsettings.");

            var port = 587;

            if (int.TryParse(_configuration["Smtp:Port"], out var p))
                port = p;

            var enableSsl = true;

            if (bool.TryParse(_configuration["Smtp:EnableSsl"], out var ssl))
                enableSsl = ssl;

            using var msg = new System.Net.Mail.MailMessage();
            msg.From = new System.Net.Mail.MailAddress(from);
            msg.Subject = asunto;
            msg.Body = html;
            msg.IsBodyHtml = true;

            foreach (var email in SplitEmailsAvisos(destinatarios))
                msg.To.Add(email);

            if (msg.To.Count == 0)
                throw new Exception("No hay destinatarios válidos para enviar el aviso.");

            using var ms = new MemoryStream(attachmentBytes ?? new byte[0]);
            using var att = new System.Net.Mail.Attachment(
                ms,
                attachmentFileName,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            );

            msg.Attachments.Add(att);

            using var smtp = new System.Net.Mail.SmtpClient(host, port);
            smtp.EnableSsl = enableSsl;

            if (!string.IsNullOrWhiteSpace(user))
                smtp.Credentials = new System.Net.NetworkCredential(user, password);

            await smtp.SendMailAsync(msg);
        }

        private static IEnumerable<string> SplitEmailsAvisos(string raw)
        {
            return (raw ?? "")
                .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x));
        }





        // ========================= INVENTARIO INICIAL / DIRECCIÓN GENERAL =========================

        [HttpGet("InventarioInicial")]
        public IActionResult InventarioInicial()
        {
            return View("~/Views/ProcesosCG/InventarioInicial.cshtml");
        }

        private sealed class InventarioInicialMasterFiltroVM
        {
            public string MasterProducto { get; set; } = "";
            public int TotalSkus { get; set; }
        }

        private sealed class InventarioInicialSkuFiltroVM
        {
            public string Sku { get; set; } = "";
            public string Articulo { get; set; } = "";
            public string MasterProducto { get; set; } = "";
        }

        private sealed class InventarioInicialClasificacionSkuVM
        {
            public string Sku { get; set; } = "";
            public string Clasificacion { get; set; } = "";
        }

        private sealed class InventarioInicialAlmacenFiltroVM
        {
            public string Almacen { get; set; } = "";
            public int DiasRafaga { get; set; }
            public bool EsRafaga { get; set; }
            public bool Activo { get; set; }
            public bool SeleccionadoPredeterminado { get; set; }
            public decimal TotalCajas { get; set; }
            public decimal TotalKg { get; set; }
            public DateTime? FechaInventario { get; set; }
        }

        private sealed class InventarioInicialPrerequisitosVM
        {
            public int TablaConfigExiste { get; set; }
            public int ColumnaAlmacenExiste { get; set; }
            public int ColumnaSkuNormExiste { get; set; }
            public int ColumnaAlmacenNormExiste { get; set; }
            public int ColumnaCodigoEtiquetaNormExiste { get; set; }
            public int TablaArticuloSapExiste { get; set; }
            public int TablaClasificacionProduccionExiste { get; set; }
            public int ParametroAlmacenesExiste { get; set; }
            public int ParametroClasificacionesExiste { get; set; }
        }

        private sealed class InventarioInicialDisponibleVM
        {
            public DateTime? Fecha { get; set; }

            public string Sku { get; set; } = "";
            public string MasterProducto { get; set; } = "";
            public string Articulo { get; set; } = "";

            public int TotalSkus { get; set; }
            public int TotalMasters { get; set; }

            public decimal CajasInventario { get; set; }
            public decimal KgInventario { get; set; }
            public decimal KgPromedioCaja { get; set; }

            public decimal CajasPedido { get; set; }
            public decimal KgPedido { get; set; }
            public decimal ImportePedido { get; set; }

            public decimal CajasProduccion { get; set; }
            public decimal KgProduccion { get; set; }

            public decimal CajasLiberacionRafaga { get; set; }
            public decimal KgLiberacionRafaga { get; set; }

            public decimal CajasDisponible { get; set; }

            public decimal? KgPedidoEstimado { get; set; }
            public decimal? KgDisponibleEstimado { get; set; }

            public decimal KgDisponible { get; set; }

            public DateTime? PrimeraFechaEntrega { get; set; }
            public DateTime? UltimaFechaEntrega { get; set; }

            public string EstatusDisponible { get; set; } = "";
            public bool InventarioCapturado { get; set; }
        }

        [HttpGet("InventarioInicialFiltros")]
        public async Task<IActionResult> InventarioInicialFiltros(
            DateTime? fechaInicio = null,
            DateTime? fechaFin = null,
            DateTime? fechaInventarioInicial = null,
            int dias = 23,
            bool soloSkuMovimiento = true)
        {
            var cronometroTotal = Stopwatch.StartNew();

            try
            {
                var fechaInicioReal = (fechaInicio ?? DateTime.Today).Date;
                var fechaFinReal = (fechaFin ?? fechaInicioReal.AddDays(dias)).Date;
                var fechaInventarioReal =
                    (fechaInventarioInicial ?? fechaInicioReal.AddDays(-1)).Date;

                if (fechaFinReal < fechaInicioReal)
                {
                    var temp = fechaInicioReal;
                    fechaInicioReal = fechaFinReal;
                    fechaFinReal = temp;
                }

                /*
                 * ============================================================
                 * PRERREQUISITOS
                 * ============================================================
                 */
                const string sqlPrerequisitos = @"
SELECT
    TablaConfigExiste =
        CASE WHEN OBJECT_ID('dbo.InventarioInicialAlmacenConfig', 'U') IS NULL
             THEN 0 ELSE 1 END,

    ColumnaAlmacenExiste =
        CASE WHEN COL_LENGTH('dbo.InventarioAlmacenado_Meat', 'Almacen') IS NULL
             THEN 0 ELSE 1 END,

    ColumnaSkuNormExiste =
        CASE WHEN COL_LENGTH('dbo.InventarioAlmacenado_Meat', 'SkuNorm') IS NULL
             THEN 0 ELSE 1 END,

    ColumnaAlmacenNormExiste =
        CASE WHEN COL_LENGTH('dbo.InventarioAlmacenado_Meat', 'AlmacenNorm') IS NULL
             THEN 0 ELSE 1 END,

    ColumnaCodigoEtiquetaNormExiste =
        CASE WHEN COL_LENGTH('dbo.InventarioAlmacenado_Meat', 'CodigoEtiquetaNorm') IS NULL
             THEN 0 ELSE 1 END,

    TablaArticuloSapExiste =
        CASE WHEN OBJECT_ID('dbo.ArticuloSap', 'U') IS NULL THEN 0 ELSE 1 END,

    TablaClasificacionProduccionExiste =
        CASE WHEN OBJECT_ID('dbo.ClasificacionProduccion', 'U') IS NULL THEN 0 ELSE 1 END,

    ParametroAlmacenesExiste =
        CASE WHEN EXISTS
        (
            SELECT 1
            FROM sys.parameters
            WHERE object_id = OBJECT_ID('dbo.sp_InventarioInicial')
              AND name = '@AlmacenesCsv'
        ) THEN 1 ELSE 0 END,

    ParametroClasificacionesExiste =
        CASE WHEN EXISTS
        (
            SELECT 1
            FROM sys.parameters
            WHERE object_id = OBJECT_ID('dbo.sp_InventarioInicial')
              AND name = '@ClasificacionesCsv'
        ) THEN 1 ELSE 0 END;";

                /*
                 * ============================================================
                 * SKU: CATÁLOGO COMPLETO
                 * ============================================================
                 *
                 * La vista normalmente solicita soloSkuMovimiento = false
                 * al cargar los combos.
                 *
                 * Antes, incluso en ese caso, el SQL incluía el CTE
                 * SkusMovimiento y podía consultar InventarioAlmacenado_Meat.
                 *
                 * Esta consulta NO toca la tabla histórica.
                 */
                const string sqlSkusTodos = @"
SELECT
    UPPER(LTRIM(RTRIM(c.Sku))) AS Sku,
    c.Articulo,
    CASE
        WHEN NULLIF(LTRIM(RTRIM(c.MasterProducto)), '') IS NULL
            THEN 'SIN MASTER'
        ELSE UPPER(LTRIM(RTRIM(c.MasterProducto)))
    END AS MasterProducto
FROM dbo.InventarioInicialCatalogo c WITH (NOLOCK)
WHERE
    c.Activo = 1
    AND NULLIF(LTRIM(RTRIM(c.Sku)), '') IS NOT NULL
ORDER BY
    CASE
        WHEN NULLIF(LTRIM(RTRIM(c.MasterProducto)), '') IS NULL
            THEN 'SIN MASTER'
        ELSE UPPER(LTRIM(RTRIM(c.MasterProducto)))
    END,
    UPPER(LTRIM(RTRIM(c.Sku)));";

                /*
                 * ============================================================
                 * SKU CON MOVIMIENTO - SIN CONFIGURACIÓN DE ALMACENES
                 * ============================================================
                 *
                 * Solo consulta la fotografía seleccionada y la producción
                 * dentro del rango.
                 */
                const string sqlSkusMovimientoSinConfig = @"
;WITH SkusMovimiento AS
(
    SELECT
        i.SkuNorm AS Sku
    FROM dbo.InventarioAlmacenado_Meat i WITH (NOLOCK)
    WHERE
        NULLIF(i.SkuNorm, '') IS NOT NULL
        AND i.FechaInventario >= @FechaInventarioInicial
        AND i.FechaInventario < DATEADD(DAY, 1, @FechaInventarioInicial)
        AND ISNULL(i.PesoNeto, 0) > 0
    GROUP BY
        i.SkuNorm

    UNION

    SELECT
        b.ProductoCodigoConvertidoNorm AS Sku
    FROM dbo.PlaneacionProduccion a WITH (NOLOCK)
    INNER JOIN dbo.PlanDiario b WITH (NOLOCK)
        ON b.PlaneacionId = a.PlaneacionId
    WHERE
        NULLIF(b.ProductoCodigoConvertidoNorm, '') IS NOT NULL
        AND a.FechaPlan >= @FechaInicio
        AND a.FechaPlan < DATEADD(DAY, 1, @FechaFin)
        AND ISNULL(b.KgInyeccion, 0) > 0
    GROUP BY
        b.ProductoCodigoConvertidoNorm
)
SELECT
    UPPER(LTRIM(RTRIM(c.Sku))) AS Sku,
    c.Articulo,
    CASE
        WHEN NULLIF(LTRIM(RTRIM(c.MasterProducto)), '') IS NULL
            THEN 'SIN MASTER'
        ELSE UPPER(LTRIM(RTRIM(c.MasterProducto)))
    END AS MasterProducto
FROM dbo.InventarioInicialCatalogo c WITH (NOLOCK)
WHERE
    c.Activo = 1
    AND NULLIF(LTRIM(RTRIM(c.Sku)), '') IS NOT NULL
    AND EXISTS
    (
        SELECT 1
        FROM SkusMovimiento sm
        WHERE sm.Sku COLLATE DATABASE_DEFAULT =
              UPPER(LTRIM(RTRIM(c.Sku))) COLLATE DATABASE_DEFAULT
    )
ORDER BY
    CASE
        WHEN NULLIF(LTRIM(RTRIM(c.MasterProducto)), '') IS NULL
            THEN 'SIN MASTER'
        ELSE UPPER(LTRIM(RTRIM(c.MasterProducto)))
    END,
    UPPER(LTRIM(RTRIM(c.Sku)))
OPTION (RECOMPILE);";

                /*
                 * ============================================================
                 * SKU CON MOVIMIENTO - CON CONFIGURACIÓN DE ALMACENES
                 * ============================================================
                 *
                 * Se usa AlmacenNorm directamente.
                 * Se evita UPPER/LTRIM/RTRIM/CONVERT sobre 14M de filas.
                 */
                const string sqlSkusMovimientoConConfig = @"
;WITH SkusMovimiento AS
(
    SELECT
        i.SkuNorm AS Sku
    FROM dbo.InventarioAlmacenado_Meat i WITH (NOLOCK)
    LEFT JOIN dbo.InventarioInicialAlmacenConfig cfg WITH (NOLOCK)
        ON cfg.Almacen COLLATE DATABASE_DEFAULT =
           i.AlmacenNorm COLLATE DATABASE_DEFAULT
    WHERE
        NULLIF(i.SkuNorm, '') IS NOT NULL
        AND i.FechaInventario >= @FechaInventarioInicial
        AND i.FechaInventario < DATEADD(DAY, 1, @FechaInventarioInicial)
        AND ISNULL(i.PesoNeto, 0) > 0
        AND ISNULL(cfg.Activo, 1) = 1
    GROUP BY
        i.SkuNorm

    UNION

    SELECT
        b.ProductoCodigoConvertidoNorm AS Sku
    FROM dbo.PlaneacionProduccion a WITH (NOLOCK)
    INNER JOIN dbo.PlanDiario b WITH (NOLOCK)
        ON b.PlaneacionId = a.PlaneacionId
    WHERE
        NULLIF(b.ProductoCodigoConvertidoNorm, '') IS NOT NULL
        AND a.FechaPlan >= @FechaInicio
        AND a.FechaPlan < DATEADD(DAY, 1, @FechaFin)
        AND ISNULL(b.KgInyeccion, 0) > 0
    GROUP BY
        b.ProductoCodigoConvertidoNorm
)
SELECT
    UPPER(LTRIM(RTRIM(c.Sku))) AS Sku,
    c.Articulo,
    CASE
        WHEN NULLIF(LTRIM(RTRIM(c.MasterProducto)), '') IS NULL
            THEN 'SIN MASTER'
        ELSE UPPER(LTRIM(RTRIM(c.MasterProducto)))
    END AS MasterProducto
FROM dbo.InventarioInicialCatalogo c WITH (NOLOCK)
WHERE
    c.Activo = 1
    AND NULLIF(LTRIM(RTRIM(c.Sku)), '') IS NOT NULL
    AND EXISTS
    (
        SELECT 1
        FROM SkusMovimiento sm
        WHERE sm.Sku COLLATE DATABASE_DEFAULT =
              UPPER(LTRIM(RTRIM(c.Sku))) COLLATE DATABASE_DEFAULT
    )
ORDER BY
    CASE
        WHEN NULLIF(LTRIM(RTRIM(c.MasterProducto)), '') IS NULL
            THEN 'SIN MASTER'
        ELSE UPPER(LTRIM(RTRIM(c.MasterProducto)))
    END,
    UPPER(LTRIM(RTRIM(c.Sku)))
OPTION (RECOMPILE);";

                /*
                 * ============================================================
                 * ALMACENES SIN TABLA DE CONFIGURACIÓN
                 * ============================================================
                 *
                 * Solo fotografía del día.
                 */
                const string sqlAlmacenesSinConfig = @"
SELECT
    Almacen = i.AlmacenNorm COLLATE DATABASE_DEFAULT,
    DiasRafaga = CAST(0 AS INT),
    EsRafaga = CAST(0 AS BIT),
    Activo = CAST(1 AS BIT),
    SeleccionadoPredeterminado = CAST(1 AS BIT),
    TotalCajas = CAST(COUNT_BIG(*) AS DECIMAL(18,3)),
    TotalKg = CAST(ISNULL(SUM(ISNULL(i.PesoNeto, 0)), 0) AS DECIMAL(18,3)),
    FechaInventario = @FechaInventarioInicial
FROM dbo.InventarioAlmacenado_Meat i WITH (NOLOCK)
WHERE
    NULLIF(i.AlmacenNorm, '') IS NOT NULL
    AND i.FechaInventario >= @FechaInventarioInicial
    AND i.FechaInventario < DATEADD(DAY, 1, @FechaInventarioInicial)
    AND ISNULL(i.PesoNeto, 0) > 0
GROUP BY
    i.AlmacenNorm
ORDER BY
    i.AlmacenNorm
OPTION (RECOMPILE);";

                /*
                 * ============================================================
                 * ALMACENES CON CONFIGURACIÓN - OPTIMIZADO
                 * ============================================================
                 *
                 * ANTES:
                 *   AlmacenesBase hacía SELECT DISTINCT sobre TODO el histórico
                 *   de InventarioAlmacenado_Meat (~14 millones de registros).
                 *
                 * AHORA:
                 *   1. Lee los almacenes configurados desde la tabla pequeña.
                 *   2. Lee InventarioAlmacenado_Meat SOLO para la fotografía.
                 *   3. Une ambos conjuntos.
                 *
                 * En la validación realizada:
                 *   versión anterior ≈ 20 segundos
                 *   versión optimizada ≈ 1 segundo
                 */
                const string sqlAlmacenesConConfig = @"
;WITH InventarioFecha AS
(
    SELECT
        i.AlmacenNorm AS Almacen,
        CAST(COUNT_BIG(*) AS DECIMAL(18,3)) AS TotalCajas,
        CAST(ISNULL(SUM(ISNULL(i.PesoNeto, 0)), 0) AS DECIMAL(18,3)) AS TotalKg
    FROM dbo.InventarioAlmacenado_Meat i WITH (NOLOCK)
    WHERE
        NULLIF(i.AlmacenNorm, '') IS NOT NULL
        AND i.FechaInventario >= @FechaInventarioInicial
        AND i.FechaInventario < DATEADD(DAY, 1, @FechaInventarioInicial)
        AND ISNULL(i.PesoNeto, 0) > 0
    GROUP BY
        i.AlmacenNorm
),
AlmacenesBase AS
(
    SELECT
        UPPER(LTRIM(RTRIM(cfg.Almacen))) COLLATE DATABASE_DEFAULT AS Almacen
    FROM dbo.InventarioInicialAlmacenConfig cfg WITH (NOLOCK)
    WHERE
        NULLIF(LTRIM(RTRIM(cfg.Almacen)), '') IS NOT NULL

    UNION

    SELECT
        inv.Almacen COLLATE DATABASE_DEFAULT
    FROM InventarioFecha inv
)
SELECT
    b.Almacen,
    ISNULL(cfg.DiasRafaga, 0) AS DiasRafaga,
    CAST(CASE WHEN ISNULL(cfg.DiasRafaga, 0) > 0 THEN 1 ELSE 0 END AS BIT) AS EsRafaga,
    CAST(ISNULL(cfg.Activo, 1) AS BIT) AS Activo,
    CAST(ISNULL(cfg.SeleccionadoPredeterminado, 1) AS BIT) AS SeleccionadoPredeterminado,
    ISNULL(inv.TotalCajas, 0) AS TotalCajas,
    ISNULL(inv.TotalKg, 0) AS TotalKg,
    @FechaInventarioInicial AS FechaInventario
FROM AlmacenesBase b
LEFT JOIN dbo.InventarioInicialAlmacenConfig cfg WITH (NOLOCK)
    ON UPPER(LTRIM(RTRIM(cfg.Almacen))) COLLATE DATABASE_DEFAULT =
       b.Almacen COLLATE DATABASE_DEFAULT
LEFT JOIN InventarioFecha inv
    ON inv.Almacen COLLATE DATABASE_DEFAULT =
       b.Almacen COLLATE DATABASE_DEFAULT
WHERE
    ISNULL(cfg.Activo, 1) = 1
ORDER BY
    CASE WHEN ISNULL(cfg.DiasRafaga, 0) = 0 THEN 0 ELSE 1 END,
    ISNULL(cfg.DiasRafaga, 0),
    b.Almacen
OPTION (RECOMPILE);";

                /*
                 * ============================================================
                 * CLASIFICACIÓN POR SKU
                 * ============================================================
                 */
                const string sqlClasificacionesSku = @"
;WITH ClasificacionBase AS
(
    SELECT
        Sku =
            UPPER(LTRIM(RTRIM(CONVERT(NVARCHAR(100), a.ProductoCodigo))))
            COLLATE DATABASE_DEFAULT,

        Clasificacion =
            CASE
                WHEN NULLIF(
                    LTRIM(RTRIM(CONVERT(NVARCHAR(200), b.Nombre))),
                    ''
                ) IS NULL
                    THEN N'SIN CLASIFICACIÓN'
                ELSE
                    UPPER(LTRIM(RTRIM(CONVERT(NVARCHAR(200), b.Nombre))))
            END
    FROM dbo.ArticuloSap a WITH (NOLOCK)
    LEFT JOIN dbo.ClasificacionProduccion b WITH (NOLOCK)
        ON a.U_Clas_Prod = b.ClasificacionId
    WHERE
        NULLIF(
            LTRIM(RTRIM(CONVERT(NVARCHAR(100), a.ProductoCodigo))),
            ''
        ) IS NOT NULL
)
SELECT
    Sku,
    Clasificacion = MAX(Clasificacion)
FROM ClasificacionBase
GROUP BY
    Sku;";

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    /*
                     * --------------------------------------------------------
                     * 1. Prerrequisitos
                     * --------------------------------------------------------
                     */
                    var prerequisitos =
                        await cn.QuerySingleAsync<InventarioInicialPrerequisitosVM>(
                            sqlPrerequisitos,
                            commandTimeout: 60
                        );

                    if (prerequisitos.ColumnaAlmacenExiste == 0)
                    {
                        return StatusCode(500, new
                        {
                            ok = false,
                            msg = "Falta la columna Almacen en dbo.InventarioAlmacenado_Meat.",
                            error =
                                "Ejecuta primero el script SQL de almacenes y ráfagas " +
                                "o ajusta la fuente al nombre real de la columna de almacén."
                        });
                    }

                    if (prerequisitos.ColumnaSkuNormExiste == 0)
                    {
                        return StatusCode(500, new
                        {
                            ok = false,
                            msg = "Falta la columna SkuNorm en dbo.InventarioAlmacenado_Meat.",
                            error =
                                "Ejecuta el script de normalización utilizado por " +
                                "Inventario Inicial antes de abrir la vista."
                        });
                    }

                    if (prerequisitos.ColumnaAlmacenNormExiste == 0)
                    {
                        return StatusCode(500, new
                        {
                            ok = false,
                            msg = "Falta la columna AlmacenNorm en dbo.InventarioAlmacenado_Meat.",
                            error =
                                "La versión optimizada del filtro utiliza AlmacenNorm " +
                                "para aprovechar los índices existentes."
                        });
                    }

                    if (prerequisitos.TablaArticuloSapExiste == 0 ||
                        prerequisitos.TablaClasificacionProduccionExiste == 0)
                    {
                        return StatusCode(500, new
                        {
                            ok = false,
                            msg = "No se puede cargar el filtro de clasificación.",
                            error =
                                "Deben existir dbo.ArticuloSap y dbo.ClasificacionProduccion."
                        });
                    }

                    var parametros = new
                    {
                        FechaInicio = fechaInicioReal,
                        FechaFin = fechaFinReal,
                        FechaInventarioInicial = fechaInventarioReal
                    };

                    /*
                     * --------------------------------------------------------
                     * 2. SKU
                     * --------------------------------------------------------
                     *
                     * Cuando soloSkuMovimiento = false, NO se consulta
                     * InventarioAlmacenado_Meat para construir el catálogo SKU.
                     */
                    string sqlSkus;

                    if (!soloSkuMovimiento)
                    {
                        sqlSkus = sqlSkusTodos;
                    }
                    else if (prerequisitos.TablaConfigExiste == 1)
                    {
                        sqlSkus = sqlSkusMovimientoConConfig;
                    }
                    else
                    {
                        sqlSkus = sqlSkusMovimientoSinConfig;
                    }

                    var cronoSkus = Stopwatch.StartNew();

                    var skusRaw =
                        (await cn.QueryAsync<InventarioInicialSkuFiltroVM>(
                            sqlSkus,
                            parametros,
                            commandTimeout: 120
                        )).ToList();

                    cronoSkus.Stop();

                    /*
                     * --------------------------------------------------------
                     * 3. Clasificación
                     * --------------------------------------------------------
                     */
                    var cronoClasificaciones = Stopwatch.StartNew();

                    var clasificacionesSkuRaw =
                        (await cn.QueryAsync<InventarioInicialClasificacionSkuVM>(
                            sqlClasificacionesSku,
                            commandTimeout: 60
                        )).ToList();

                    cronoClasificaciones.Stop();

                    var clasificacionPorSku = clasificacionesSkuRaw
                        .Where(x => !string.IsNullOrWhiteSpace(x.Sku))
                        .GroupBy(x => x.Sku.Trim().ToUpperInvariant())
                        .ToDictionary(
                            g => g.Key,
                            g => string.IsNullOrWhiteSpace(g.First().Clasificacion)
                                ? "SIN CLASIFICACIÓN"
                                : g.First().Clasificacion.Trim().ToUpperInvariant()
                        );

                    /*
                     * --------------------------------------------------------
                     * 4. Almacenes
                     * --------------------------------------------------------
                     */
                    var cronoAlmacenes = Stopwatch.StartNew();

                    var almacenesRaw =
                        (await cn.QueryAsync<InventarioInicialAlmacenFiltroVM>(
                            prerequisitos.TablaConfigExiste == 1
                                ? sqlAlmacenesConConfig
                                : sqlAlmacenesSinConfig,
                            new
                            {
                                FechaInventarioInicial = fechaInventarioReal
                            },
                            commandTimeout: 120
                        )).ToList();

                    cronoAlmacenes.Stop();

                    /*
                     * --------------------------------------------------------
                     * 5. Transformación para la vista
                     * --------------------------------------------------------
                     */
                    var skus = skusRaw
                        .Select(x => new
                        {
                            value = (x.Sku ?? "").Trim().ToUpperInvariant(),

                            text = string.IsNullOrWhiteSpace(x.Articulo)
                                ? (x.Sku ?? "").Trim().ToUpperInvariant()
                                : $"{(x.Sku ?? "").Trim().ToUpperInvariant()} - {x.Articulo.Trim()}",

                            articulo = x.Articulo ?? "",

                            master = string.IsNullOrWhiteSpace(x.MasterProducto)
                                ? "SIN MASTER"
                                : x.MasterProducto.Trim().ToUpperInvariant(),

                            clasificacion = clasificacionPorSku.TryGetValue(
                                (x.Sku ?? "").Trim().ToUpperInvariant(),
                                out var clasificacionSku
                            )
                                ? clasificacionSku
                                : "SIN CLASIFICACIÓN"
                        })
                        .Where(x => !string.IsNullOrWhiteSpace(x.value))
                        .OrderBy(x => x.master == "SIN MASTER" ? 1 : 0)
                        .ThenBy(x => x.master)
                        .ThenBy(x => x.value)
                        .ToList();

                    var masters = skus
                        .GroupBy(x => x.master)
                        .Select(g => new
                        {
                            value = g.Key,
                            text = g.Key,
                            totalSkus = g.Select(x => x.value).Distinct().Count()
                        })
                        .OrderBy(x => x.text == "SIN MASTER" ? 1 : 0)
                        .ThenBy(x => x.text)
                        .ToList();

                    var clasificaciones = skus
                        .GroupBy(x => x.clasificacion)
                        .Select(g => new
                        {
                            value = g.Key,
                            text = g.Key,
                            totalSkus = g.Select(x => x.value).Distinct().Count()
                        })
                        .OrderBy(x => x.text == "SIN CLASIFICACIÓN" ? 1 : 0)
                        .ThenBy(x => x.text)
                        .ToList();

                    var almacenes = almacenesRaw
                        .Select(x => new
                        {
                            value = (x.Almacen ?? "").Trim().ToUpperInvariant(),
                            text = (x.Almacen ?? "").Trim(),
                            diasRafaga = x.DiasRafaga,
                            esRafaga = x.EsRafaga,
                            activo = x.Activo,
                            seleccionadoPredeterminado = x.SeleccionadoPredeterminado,
                            totalCajas = x.TotalCajas,
                            totalKg = x.TotalKg,
                            fechaInventario = x.FechaInventario
                        })
                        .Where(x => !string.IsNullOrWhiteSpace(x.value))
                        .ToList();

                    cronometroTotal.Stop();

                    return Ok(new
                    {
                        ok = true,

                        totalMasters = masters.Count,
                        totalClasificaciones = clasificaciones.Count,
                        totalSkus = skus.Count,
                        totalAlmacenes = almacenes.Count,

                        fechaInicio = fechaInicioReal,
                        fechaFin = fechaFinReal,
                        fechaInventarioInicial = fechaInventarioReal,

                        configuracionRafagaDisponible =
                            prerequisitos.TablaConfigExiste == 1,

                        advertencia =
                            prerequisitos.TablaConfigExiste == 1
                                ? ""
                                : "No existe dbo.InventarioInicialAlmacenConfig. " +
                                  "Los almacenes se muestran temporalmente con 0 días de ráfaga; " +
                                  "ejecuta el SQL de instalación para habilitar la liberación.",

                        criterio =
                            soloSkuMovimiento
                                ? "SKU con inventario > 0 OR producción > 0"
                                : "Todos los SKU activos del catálogo",

                        /*
                         * Métricas de diagnóstico.
                         * No afectan a la vista actual y permiten verificar
                         * desde Network/JSON dónde se consume el tiempo.
                         */
                        duracionMs = cronometroTotal.ElapsedMilliseconds,
                        duracionSkusMs = cronoSkus.ElapsedMilliseconds,
                        duracionClasificacionesMs =
                            cronoClasificaciones.ElapsedMilliseconds,
                        duracionAlmacenesMs = cronoAlmacenes.ElapsedMilliseconds,

                        optimizacionAlmacenes =
                            "La lista de almacenes ya no recorre todo el histórico. " +
                            "Usa configuración + fotografía del inventario seleccionado.",

                        masters,
                        clasificaciones,
                        skus,
                        almacenes
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                cronometroTotal.Stop();

                _logger.LogError(
                    ex,
                    "Error al consultar InventarioInicialFiltros"
                );

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al consultar filtros de inventario inicial.",
                    error = ex.GetBaseException().Message,
                    inner = ex.InnerException?.Message,
                    duracionMs = cronometroTotal.ElapsedMilliseconds
                });
            }
        }


        [HttpGet("InventarioInicialDatos")]
        public async Task<IActionResult> InventarioInicialDatos(
            string sku = "",
            string skusCsv = "",
            string mastersCsv = "",
            string clasificacionesCsv = "",
            string almacenesCsv = "",
            DateTime? fechaInicio = null,
            DateTime? fechaFin = null,
            DateTime? fechaInventarioInicial = null,
            int dias = 23,
            bool soloSkuMovimiento = true)
        {
            try
            {
                sku = (sku ?? "").Trim().ToUpper();
                skusCsv = (skusCsv ?? "").Trim().ToUpper();
                mastersCsv = (mastersCsv ?? "").Trim().ToUpper();
                clasificacionesCsv = (clasificacionesCsv ?? "").Trim().ToUpper();
                almacenesCsv = (almacenesCsv ?? "").Trim().ToUpper();

                var fechaInicioReal = (fechaInicio ?? DateTime.Today).Date;
                var fechaFinReal = (fechaFin ?? fechaInicioReal.AddDays(dias)).Date;

                if (fechaFinReal < fechaInicioReal)
                {
                    var temp = fechaInicioReal;
                    fechaInicioReal = fechaFinReal;
                    fechaFinReal = temp;
                }

                // La planeación comienza con la fotografía/cierre del día anterior.
                var fechaInventarioReal =
                    (fechaInventarioInicial ?? fechaInicioReal.AddDays(-1)).Date;

                const string sql = @"
EXEC dbo.sp_InventarioInicial
    @Sku = @Sku,
    @SkusCsv = @SkusCsv,
    @MastersCsv = @MastersCsv,
    @ClasificacionesCsv = @ClasificacionesCsv,
    @AlmacenesCsv = @AlmacenesCsv,
    @FechaInicio = @FechaInicio,
    @FechaFin = @FechaFin,
    @FechaInventarioInicial = @FechaInventarioInicial,
    @Dias = @Dias,
    @SoloSkuMovimiento = @SoloSkuMovimiento;
";

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    const string sqlPrerequisitosDatos = @"
SELECT
    TablaConfigExiste =
        CASE WHEN OBJECT_ID('dbo.InventarioInicialAlmacenConfig', 'U') IS NULL
             THEN 0 ELSE 1 END,
    ColumnaAlmacenExiste =
        CASE WHEN COL_LENGTH('dbo.InventarioAlmacenado_Meat', 'Almacen') IS NULL
             THEN 0 ELSE 1 END,
    ColumnaSkuNormExiste =
        CASE WHEN COL_LENGTH('dbo.InventarioAlmacenado_Meat', 'SkuNorm') IS NULL
             THEN 0 ELSE 1 END,
    ColumnaAlmacenNormExiste =
        CASE WHEN COL_LENGTH('dbo.InventarioAlmacenado_Meat', 'AlmacenNorm') IS NULL
             THEN 0 ELSE 1 END,
    ColumnaCodigoEtiquetaNormExiste =
        CASE WHEN COL_LENGTH('dbo.InventarioAlmacenado_Meat', 'CodigoEtiquetaNorm') IS NULL
             THEN 0 ELSE 1 END,
    TablaArticuloSapExiste =
        CASE WHEN OBJECT_ID('dbo.ArticuloSap', 'U') IS NULL THEN 0 ELSE 1 END,
    TablaClasificacionProduccionExiste =
        CASE WHEN OBJECT_ID('dbo.ClasificacionProduccion', 'U') IS NULL THEN 0 ELSE 1 END,
    ParametroAlmacenesExiste =
        CASE WHEN EXISTS
        (
            SELECT 1
            FROM sys.parameters
            WHERE object_id = OBJECT_ID('dbo.sp_InventarioInicial')
              AND name = '@AlmacenesCsv'
        ) THEN 1 ELSE 0 END,
    ParametroClasificacionesExiste =
        CASE WHEN EXISTS
        (
            SELECT 1
            FROM sys.parameters
            WHERE object_id = OBJECT_ID('dbo.sp_InventarioInicial')
              AND name = '@ClasificacionesCsv'
        ) THEN 1 ELSE 0 END;";

                    var prerequisitos =
                        await cn.QuerySingleAsync<InventarioInicialPrerequisitosVM>(
                            sqlPrerequisitosDatos,
                            commandTimeout: 60
                        );

                    if (prerequisitos.TablaConfigExiste == 0 ||
                        prerequisitos.TablaArticuloSapExiste == 0 ||
                        prerequisitos.TablaClasificacionProduccionExiste == 0 ||
                        prerequisitos.ParametroAlmacenesExiste == 0 ||
                        prerequisitos.ParametroClasificacionesExiste == 0 ||
                        prerequisitos.ColumnaAlmacenNormExiste == 0 ||
                        prerequisitos.ColumnaCodigoEtiquetaNormExiste == 0)
                    {
                        return StatusCode(500, new
                        {
                            ok = false,
                            msg = "Falta ejecutar el parche SQL V3.4 de clasificación y ráfagas.",
                            error =
                                "Deben existir dbo.InventarioInicialAlmacenConfig, dbo.ArticuloSap, " +
                                "dbo.ClasificacionProduccion, las columnas AlmacenNorm y CodigoEtiquetaNorm, y " +
                                "dbo.sp_InventarioInicial debe incluir @AlmacenesCsv y @ClasificacionesCsv."
                        });
                    }

                    var cronometroConsulta = Stopwatch.StartNew();

                    var rows = (await cn.QueryAsync<InventarioInicialDisponibleVM>(
                        sql,
                        new
                        {
                            Sku = string.IsNullOrWhiteSpace(sku) ? null : sku,
                            SkusCsv = string.IsNullOrWhiteSpace(skusCsv) ? null : skusCsv,
                            MastersCsv = string.IsNullOrWhiteSpace(mastersCsv) ? null : mastersCsv,
                            ClasificacionesCsv = string.IsNullOrWhiteSpace(clasificacionesCsv) ? null : clasificacionesCsv,
                            AlmacenesCsv = string.IsNullOrWhiteSpace(almacenesCsv) ? null : almacenesCsv,
                            FechaInicio = fechaInicioReal,
                            FechaFin = fechaFinReal,
                            FechaInventarioInicial = fechaInventarioReal,
                            Dias = dias,
                            SoloSkuMovimiento = soloSkuMovimiento
                        },
                        commandTimeout: 240
                    )).ToList();

                    cronometroConsulta.Stop();

                    return Ok(new
                    {
                        ok = true,
                        total = rows.Count,
                        duracionMs = cronometroConsulta.ElapsedMilliseconds,
                        fechaInicio = fechaInicioReal,
                        fechaFin = fechaFinReal,
                        fechaInventarioInicial = fechaInventarioReal,
                        clasificacionesCsv,
                        almacenesCsv,
                        criterioRafaga =
                            "Los almacenes con 0 días son disponibles inmediatos. " +
                            "Los almacenes con ráfaga se incorporan una sola vez en su fecha de liberación.",
                        data = rows
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar InventarioInicialDatos");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al consultar inventario inicial.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        // ========================= INVENTARIO MIN Y MAX / DIRECCIÓN GENERAL =========================

        [HttpGet("Min_Max")]
        public IActionResult Min_Max()
        {
            return View("~/Views/ProcesosCG/Min_Max.cshtml");
        }

        private sealed class InventarioActualMinMaxRowVM
        {
            public string Sku { get; set; } = "";
            public string Producto { get; set; } = "";
            public decimal KgActual { get; set; }
            public int CajasActuales { get; set; }
            public int Lotes { get; set; }
            public DateTime? FechaActualizacion { get; set; }
        }

        /*
         * Endpoint conservado para compatibilidad con vistas anteriores.
         */
        [HttpGet("InventarioActualMinMax")]
        public async Task<IActionResult> InventarioActualMinMax(
            string sucursal = "",
            string almacen = "")
        {
            try
            {
                sucursal = (sucursal ?? "").Trim();
                almacen = (almacen ?? "").Trim();

                const string sql = @"
DECLARE @FechaUltima DATETIME;

SELECT
    @FechaUltima = MAX(FechaActualizacion)
FROM dbo.InventarioSigo WITH (NOLOCK)
WHERE
    ISNULL(Kg, 0) <> 0
    AND (@Sucursal = '' OR UPPER(LTRIM(RTRIM(Sucursal))) = UPPER(LTRIM(RTRIM(@Sucursal))))
    AND (@Almacen = '' OR UPPER(LTRIM(RTRIM(Almacen))) = UPPER(LTRIM(RTRIM(@Almacen))));

SELECT
    UPPER(LTRIM(RTRIM(ProductoCodigo))) AS Sku,
    MAX(LTRIM(RTRIM(ProductoNombre))) AS Producto,
    SUM(ISNULL(Kg, 0)) AS KgActual,
    SUM(ISNULL(Cajas, 0)) AS CajasActuales,
    COUNT(
        DISTINCT ISNULL(
            NULLIF(LTRIM(RTRIM(Lote)), ''),
            '-'
        )
    ) AS Lotes,
    MAX(FechaActualizacion) AS FechaActualizacion
FROM dbo.InventarioSigo WITH (NOLOCK)
WHERE
    FechaActualizacion = @FechaUltima
    AND ISNULL(Kg, 0) <> 0
    AND (@Sucursal = '' OR UPPER(LTRIM(RTRIM(Sucursal))) = UPPER(LTRIM(RTRIM(@Sucursal))))
    AND (@Almacen = '' OR UPPER(LTRIM(RTRIM(Almacen))) = UPPER(LTRIM(RTRIM(@Almacen))))
GROUP BY
    UPPER(LTRIM(RTRIM(ProductoCodigo)))
ORDER BY
    Sku;";

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    var rows = (await cn.QueryAsync<InventarioActualMinMaxRowVM>(
                        sql,
                        new
                        {
                            Sucursal = sucursal,
                            Almacen = almacen
                        },
                        commandTimeout: 180
                    )).ToList();

                    return Ok(new
                    {
                        ok = true,
                        total = rows.Count,
                        data = rows,
                        fuente = "dbo.InventarioSigo",
                        criterio =
                            "Última FechaActualizacion disponible dentro de los filtros; suma de Kg por ProductoCodigo."
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar InventarioActualMinMax");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al consultar inventario actual min/max.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        private sealed class InventarioMinMaxRowVM
        {
            public string Clasificacion { get; set; } = "";
            public int ClasificacionOrden { get; set; }
            public string Master { get; set; } = "";
            public string Sku { get; set; } = "";
            public string Producto { get; set; } = "";

            public decimal KgProduccionMes { get; set; }
            public decimal KgProducidoReal { get; set; }
            public decimal KgFaltaProducir { get; set; }
            public decimal KgInventarioInicial { get; set; }
            public decimal KgBaseCalculo { get; set; }
            public decimal KgActual { get; set; }
            public decimal KgFaltaMasInventario { get; set; }
            public decimal KgPedidosMes { get; set; }

            public int CajasActuales { get; set; }
            public int Lotes { get; set; }

            public decimal DiasMinimo { get; set; }
            public decimal DiasIdeal { get; set; }
            public decimal DiasMaximo { get; set; }

            public decimal Minimo { get; set; }
            public decimal Ideal { get; set; }
            public decimal Maximo { get; set; }
            public decimal GapIdeal { get; set; }

            public decimal ConsumoDiario { get; set; }
            public decimal DiasActual { get; set; }
            public decimal PorcentajeMaximo { get; set; }

            public string Estatus { get; set; } = "";
            public DateTime? FechaActualizacion { get; set; }
            public DateTime? FechaInventarioInicial { get; set; }
        }

        private sealed class InventarioMinMaxPedidoDetalleVM
        {
            public int OrdenVentaId { get; set; }
            public string OrdenVenta { get; set; } = "";
            public string ClienteCodigo { get; set; } = "";
            public string ClienteNombre { get; set; } = "";
            public string Vendedor { get; set; } = "";
            public string Canal { get; set; } = "";
            public string Serie { get; set; } = "";
            public DateTime? FechaRegistro { get; set; }
            public DateTime? FechaEntrega { get; set; }
            public int EstatusId { get; set; }
            public string Estatus { get; set; } = "";
            public decimal KgPedido { get; set; }
            public decimal KgSurtido { get; set; }
            public decimal KgCerrado { get; set; }
            public decimal KgPendiente { get; set; }
        }

        private sealed class InventarioMinMaxClasificacionVM
        {
            public int ClasificacionId { get; set; }
            public string Clasificacion { get; set; } = "";
            public decimal DiasMinimo { get; set; }
            public decimal DiasIdeal { get; set; }
            public decimal DiasMaximo { get; set; }
            public int Orden { get; set; }
            public bool Activo { get; set; }
            public DateTime? FechaActualizacion { get; set; }
        }

        private sealed class InventarioMinMaxSkuCatalogoVM
        {
            public string Sku { get; set; } = "";
            public string Producto { get; set; } = "";
            public string Master { get; set; } = "";
            public string Clasificacion { get; set; } = "";
            public bool Configurado { get; set; }
        }

        public sealed class InventarioMinMaxClasificacionRequest
        {
            public string Clasificacion { get; set; } = "";
            public decimal DiasMinimo { get; set; }
            public decimal DiasIdeal { get; set; }
            public decimal DiasMaximo { get; set; }
            public int Orden { get; set; } = 999;
            public bool Activo { get; set; } = true;
        }

        public sealed class InventarioMinMaxSkuClasificacionRequest
        {
            public string Sku { get; set; } = "";
            public string Clasificacion { get; set; } = "";
        }

        public sealed class InventarioMinMaxEliminarClasificacionRequest
        {
            public int ClasificacionId { get; set; }
        }

        /*
         * Fuentes:
         *   - ArticuloSap.U_Clas_Prod -> ClasificacionProduccion.ClasificacionId
         *   - ClasificacionProduccion contiene DiasMinimo, DiasIdeal y DiasMaximo.
         *   - PlaneacionProduccion + PlanDiario: producción del mes.
         *   - InventarioAlmacenado_Meat: inventario al cierre anterior.
         *   - InventarioSigo: inventario actual.
         */
        [HttpGet("InventarioMinMaxDatos")]
        public async Task<IActionResult> InventarioMinMaxDatos(
                  DateTime? mes = null,
                  string sucursal = "",
                  string almacen = "")
        {
            try
            {
                var mesBase = mes ?? DateTime.Today;
                var fechaDesde = new DateTime(mesBase.Year, mesBase.Month, 1);
                var fechaHasta = fechaDesde.AddMonths(1);
                var fechaInventarioObjetivo = fechaDesde.AddDays(-1);

                sucursal = (sucursal ?? "").Trim();
                almacen = (almacen ?? "").Trim();

                const string sql = @"
DECLARE @FechaActualizacion DATETIME;
DECLARE @FechaInventarioReal DATE;

/*
 * INVENTARIO ACTUAL
 * Se toma la última actualización disponible para los filtros solicitados.
 * No se filtra Kg aquí para evitar caer en una fotografía anterior
 * únicamente porque la última tenga artículos en cero.
 */
SELECT
    @FechaActualizacion = MAX(s.FechaActualizacion)
FROM dbo.InventarioSigo s WITH (NOLOCK)
WHERE
    (@Sucursal = '' OR UPPER(LTRIM(RTRIM(s.Sucursal))) = UPPER(LTRIM(RTRIM(@Sucursal))))
    AND (@Almacen = '' OR UPPER(LTRIM(RTRIM(s.Almacen))) = UPPER(LTRIM(RTRIM(@Almacen))));

/*
 * INVENTARIO INICIAL
 * Último inventario almacenado disponible al cierre anterior al mes.
 */
SELECT
    @FechaInventarioReal = MAX(i.FechaInventario)
FROM dbo.InventarioAlmacenado_Meat i WITH (NOLOCK)
WHERE
    i.FechaInventario <= @FechaInventarioObjetivo;


/* SIGO MIN/MAX OPTIMIZADO: materializacion por etapas.
   Todas las tablas temporales pertenecen exclusivamente a esta peticion. */
SET NOCOUNT ON;

;WITH Etapa AS
(
/*
     * PLAN MENSUAL
     * La producción objetivo del mes se toma de PlanDetalle.
     *
     * Mes  = mes seleccionado en la pantalla
     * Año  = año seleccionado en la pantalla
     * SKU  = ProductoCodigo
     * Kg   = Peso
     */
    SELECT
        UPPER(LTRIM(RTRIM(pd.ProductoCodigo))) AS Sku,

        CAST(
            SUM(ISNULL(pd.Peso, 0))
            AS DECIMAL(18,3)
        ) AS KgProduccionMes

    FROM dbo.PlanDetalle pd WITH (NOLOCK)

    WHERE
        pd.Mes = MONTH(@FechaDesde)
        AND pd.[Anio] = YEAR(@FechaDesde)

        AND NULLIF(
            LTRIM(RTRIM(pd.ProductoCodigo)),
            ''
        ) IS NOT NULL

        AND ISNULL(pd.Peso, 0) <> 0

    GROUP BY
        UPPER(LTRIM(RTRIM(pd.ProductoCodigo)))

    HAVING
        SUM(ISNULL(pd.Peso, 0)) > 0
)
SELECT * INTO #MM_Produccion FROM Etapa OPTION (RECOMPILE);

;WITH Etapa AS
(
/*
     * ÓRDENES ACTIVAS DEL MES.
     * Solamente órdenes pertenecientes a la sucursal MATRIZ,
     * según el catálogo dbo.Series.
     */
    SELECT
        o.Id
    FROM dbo.OrdenVenta o WITH (NOLOCK)
    WHERE
        o.Estatus <> 0
        AND o.FechaEntrega >= @FechaDesde
        AND o.FechaEntrega < @FechaHasta

        AND EXISTS
        (
            SELECT 1
            FROM dbo.Series sr WITH (NOLOCK)
            WHERE
                UPPER(LTRIM(RTRIM(ISNULL(sr.NombreSerie, '')))) =
                UPPER(LTRIM(RTRIM(ISNULL(o.Serie, ''))))

                AND UPPER(LTRIM(RTRIM(ISNULL(sr.Sucursal, '')))) = 'MATRIZ'
        )
)
SELECT * INTO #MM_OVMes FROM Etapa OPTION (RECOMPILE);

/* Consolidar solo las solicitudes surtidas de las OV del mes. */
SELECT
    se.SolicitudSurtidoId,
    MAX(CASE
          WHEN se.FechaValidacion IS NOT NULL
            OR NULLIF(LTRIM(RTRIM(ISNULL(se.Remision, ''))), '') IS NOT NULL
          THEN 1 ELSE 0 END) AS EsCerrado
INTO #MM_EstadoSurtido
FROM dbo.SurtidoEncabezado se WITH (NOLOCK)
INNER JOIN
(
    SELECT DISTINCT TRY_CONVERT(INT, NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')) AS SolicitudSurtidoId
    FROM dbo.Subpedido sp WITH (NOLOCK)
    INNER JOIN #MM_OVMes ov ON ov.Id = sp.OrdenVentaId
    WHERE TRY_CONVERT(INT, NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')) IS NOT NULL
) refs ON refs.SolicitudSurtidoId = se.SolicitudSurtidoId
GROUP BY se.SolicitudSurtidoId OPTION (RECOMPILE);

;WITH Etapa AS
(
SELECT
        UPPER(LTRIM(RTRIM(i.SkuNorm))) AS Sku,
        SUM(ISNULL(i.PesoNeto, 0)) AS KgInventarioInicial
    FROM dbo.InventarioAlmacenado_Meat i WITH (NOLOCK)
    WHERE
        @FechaInventarioReal IS NOT NULL
        AND i.FechaInventario = @FechaInventarioReal
        AND NULLIF(LTRIM(RTRIM(i.SkuNorm)), '') IS NOT NULL
        AND ISNULL(i.PesoNeto, 0) <> 0
    GROUP BY
        UPPER(LTRIM(RTRIM(i.SkuNorm)))
    HAVING
        SUM(ISNULL(i.PesoNeto, 0)) > 0
)
SELECT * INTO #MM_InventarioInicial FROM Etapa OPTION (RECOMPILE);

;WITH Etapa AS
(
SELECT
        UPPER(LTRIM(RTRIM(s.ProductoCodigo))) AS Sku,
        MAX(NULLIF(LTRIM(RTRIM(s.ProductoNombre)), '')) AS Producto,
        SUM(ISNULL(s.Kg, 0)) AS KgActual,
        SUM(ISNULL(s.Cajas, 0)) AS CajasActuales,
        COUNT(
            DISTINCT ISNULL(
                NULLIF(LTRIM(RTRIM(s.Lote)), ''),
                '-'
            )
        ) AS Lotes
    FROM dbo.InventarioSigo s WITH (NOLOCK)
    WHERE
        @FechaActualizacion IS NOT NULL
        AND s.FechaActualizacion = @FechaActualizacion
        AND ISNULL(s.Kg, 0) <> 0
        AND (@Sucursal = '' OR UPPER(LTRIM(RTRIM(s.Sucursal))) = UPPER(LTRIM(RTRIM(@Sucursal))))
        AND (@Almacen = '' OR UPPER(LTRIM(RTRIM(s.Almacen))) = UPPER(LTRIM(RTRIM(@Almacen))))
        AND NULLIF(LTRIM(RTRIM(s.ProductoCodigo)), '') IS NOT NULL
    GROUP BY
        UPPER(LTRIM(RTRIM(s.ProductoCodigo)))
    HAVING
        SUM(ISNULL(s.Kg, 0)) > 0
)
SELECT * INTO #MM_InventarioActual FROM Etapa OPTION (RECOMPILE);



;WITH Articulos AS
(
    SELECT
        UPPER(LTRIM(RTRIM(a.ProductoCodigo))) AS Sku,
        MAX(NULLIF(LTRIM(RTRIM(a.ProductoNombre)), '')) AS Producto,
        MAX(a.U_Clas_Prod) AS ClasificacionId
    FROM dbo.ArticuloSap a WITH (NOLOCK)
    WHERE
        NULLIF(LTRIM(RTRIM(a.ProductoCodigo)), '') IS NOT NULL
    GROUP BY
        UPPER(LTRIM(RTRIM(a.ProductoCodigo)))
),
CatalogoMaster AS
(
    SELECT
        UPPER(LTRIM(RTRIM(c.Sku))) AS Sku,
        MAX(NULLIF(LTRIM(RTRIM(c.Articulo)), '')) AS Producto,
        MAX(
            CASE
                WHEN NULLIF(LTRIM(RTRIM(c.MasterProducto)), '') IS NULL
                    THEN 'SIN MASTER'
                ELSE UPPER(LTRIM(RTRIM(c.MasterProducto)))
            END
        ) AS Master
    FROM dbo.InventarioInicialCatalogo c WITH (NOLOCK)
    WHERE
        c.Activo = 1
        AND NULLIF(LTRIM(RTRIM(c.Sku)), '') IS NOT NULL
    GROUP BY
        UPPER(LTRIM(RTRIM(c.Sku)))
),
Produccion AS
(
    SELECT * FROM #MM_Produccion
),
ProduccionReal AS
(
    /*
     * PRODUCCIÓN REAL DEL MES
     * Misma fuente utilizada en ComercialController para comparar
     * el plan mensual contra lo realmente producido.
     */
    SELECT
        UPPER(LTRIM(RTRIM(p.ArticuloCodigo))) AS Sku,
        CAST(
            SUM(ISNULL(p.KgProducidos, 0))
            AS DECIMAL(18,3)
        ) AS KgProducidoReal
    FROM dbo.ProduccionSigo p WITH (NOLOCK)
    WHERE
        p.FechaProduccion IS NOT NULL
        AND p.FechaProduccion >= @FechaDesde
        AND p.FechaProduccion < @FechaHasta
        AND NULLIF(LTRIM(RTRIM(p.ArticuloCodigo)), '') IS NOT NULL
    GROUP BY
        UPPER(LTRIM(RTRIM(p.ArticuloCodigo)))
),
OVMes AS
(
    SELECT * FROM #MM_OVMes
),
OVPesoMes AS
(
    /* Kg originalmente pedidos por OV + SKU. */
    SELECT
        op.PedidoId,
        UPPER(LTRIM(RTRIM(op.ProductoCodigo))) AS Sku,
        CAST(SUM(ISNULL(op.Peso, 0)) AS DECIMAL(18,3)) AS KgPedido
    FROM dbo.OrdenVentaProducto op WITH (NOLOCK)
    INNER JOIN OVMes ov
        ON ov.Id = op.PedidoId
    WHERE
        (op.Eliminado IS NULL OR op.Eliminado = 0)
        AND NULLIF(LTRIM(RTRIM(op.ProductoCodigo)), '') IS NOT NULL
    GROUP BY
        op.PedidoId,
        UPPER(LTRIM(RTRIM(op.ProductoCodigo)))
),
OVValidacionMes AS
(
    /*
     * Una OV queda cerrada únicamente cuando TODOS sus subpedidos están
     * cerrados. Cerrado = FechaValidacion o Remision/VREM.
     */
    SELECT
        sp.OrdenVentaId AS PedidoId,
        CAST(
            CASE
                WHEN COUNT_BIG(*) > 0
                 AND SUM(CASE WHEN ISNULL(sev.EsCerrado, 0) = 1 THEN 1 ELSE 0 END) = COUNT_BIG(*)
                    THEN 1
                ELSE 0
            END
            AS BIT
        ) AS PedidoCerrado
    FROM dbo.Subpedido sp WITH (NOLOCK)
    INNER JOIN OVMes ov
        ON ov.Id = sp.OrdenVentaId
    LEFT JOIN #MM_EstadoSurtido sev
        ON sev.SolicitudSurtidoId = TRY_CONVERT(
            INT,
            NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
        )
    GROUP BY sp.OrdenVentaId
),
OVCerradoSkuMes AS
(
    /*
     * Kg pertenecientes a subpedidos que ya fueron cerrados.
     * Si una solicitud cerró con menos surtido físico, la diferencia
     * queda liberada y no vuelve a aparecer como pendiente.
     */
    SELECT
        sp.OrdenVentaId AS PedidoId,
        UPPER(LTRIM(RTRIM(spp.ProductoCodigo))) AS Sku,
        CAST(SUM(ISNULL(spp.KilosCaja, 0)) AS DECIMAL(18,3)) AS KgCerrado
    FROM dbo.Subpedido sp WITH (NOLOCK)
    INNER JOIN OVMes ov
        ON ov.Id = sp.OrdenVentaId
    INNER JOIN dbo.SubpedidoProductos spp WITH (NOLOCK)
        ON spp.SubpedidoId = sp.Id
    WHERE
        NULLIF(LTRIM(RTRIM(ISNULL(spp.ProductoCodigo, ''))), '') IS NOT NULL
        AND EXISTS
        (
            SELECT 1
            FROM #MM_EstadoSurtido se
            WHERE se.SolicitudSurtidoId = TRY_CONVERT(
                      INT,
                      NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
                  )
              AND se.EsCerrado = 1
        )
    GROUP BY
        sp.OrdenVentaId,
        UPPER(LTRIM(RTRIM(spp.ProductoCodigo)))
),
OVPendienteSkuMes AS
(
    /*
     * Pendiente real, usando la misma regla operativa de Comercial:
     * - OV completamente cerrada => 0.
     * - OV parcialmente cerrada => pedido original - kg de subpedidos cerrados.
     */
    SELECT
        p.Sku,
        CAST(
            CASE
                WHEN ISNULL(v.PedidoCerrado, 0) = 1 THEN 0
                WHEN ISNULL(p.KgPedido, 0) - ISNULL(c.KgCerrado, 0) <= 0 THEN 0
                ELSE ISNULL(p.KgPedido, 0) - ISNULL(c.KgCerrado, 0)
            END
            AS DECIMAL(18,3)
        ) AS KgPendiente
    FROM OVPesoMes p
    LEFT JOIN OVValidacionMes v
        ON v.PedidoId = p.PedidoId
    LEFT JOIN OVCerradoSkuMes c
        ON c.PedidoId = p.PedidoId
       AND c.Sku = p.Sku
),
PedidosMes AS
(
    /* La cifra visible en la tabla ahora es el pendiente real por SKU. */
    SELECT
        Sku,
        CAST(SUM(KgPendiente) AS DECIMAL(18,3)) AS KgPedidosMes
    FROM OVPendienteSkuMes
    WHERE KgPendiente > 0
    GROUP BY Sku
),
InventarioInicial AS
(
    SELECT * FROM #MM_InventarioInicial
),
InventarioActual AS
(
    SELECT * FROM #MM_InventarioActual
),
Skus AS
(
    /*
     * UNIVERSO OPERATIVO:
     * Solamente entran SKUs con PRODUCCIÓN DEL MES > 0.
     *
     * El inventario inicial y el inventario actual siguen utilizándose
     * para calcular la base, cobertura, mínimo, ideal, máximo y gap,
     * pero ya NO hacen que un SKU aparezca por sí solos.
     *
     * ArticuloSap y CatalogoMaster se conservan únicamente para obtener
     * descripción, master y clasificación.
     */
    SELECT Sku
    FROM Produccion
),
Base AS
(
    SELECT
        s.Sku,
        COALESCE(a.Producto, cm.Producto, ia.Producto, '') AS Producto,
        COALESCE(cm.Master, 'SIN MASTER') AS Master,

        UPPER(LTRIM(RTRIM(ISNULL(cp.Nombre, '')))) AS Clasificacion,
        ISNULL(cp.OrdenMinMax, 999) AS ClasificacionOrden,

        CAST(ISNULL(p.KgProduccionMes, 0) AS DECIMAL(18,3)) AS KgProduccionMes,
        CAST(ISNULL(pr.KgProducidoReal, 0) AS DECIMAL(18,3)) AS KgProducidoReal,

        CAST(
            CASE
                WHEN ISNULL(p.KgProduccionMes, 0) - ISNULL(pr.KgProducidoReal, 0) > 0
                    THEN ISNULL(p.KgProduccionMes, 0) - ISNULL(pr.KgProducidoReal, 0)
                ELSE 0
            END
            AS DECIMAL(18,3)
        ) AS KgFaltaProducir,

        CAST(ISNULL(ii.KgInventarioInicial, 0) AS DECIMAL(18,3)) AS KgInventarioInicial,

        CAST(
            ISNULL(p.KgProduccionMes, 0) +
            ISNULL(ii.KgInventarioInicial, 0)
            AS DECIMAL(18,3)
        ) AS KgBaseCalculo,

        CAST(ISNULL(ia.KgActual, 0) AS DECIMAL(18,3)) AS KgActual,

        CAST(
            ISNULL(ia.KgActual, 0) +
            CASE
                WHEN ISNULL(p.KgProduccionMes, 0) - ISNULL(pr.KgProducidoReal, 0) > 0
                    THEN ISNULL(p.KgProduccionMes, 0) - ISNULL(pr.KgProducidoReal, 0)
                ELSE 0
            END
            AS DECIMAL(18,3)
        ) AS KgFaltaMasInventario,

        CAST(ISNULL(pm.KgPedidosMes, 0) AS DECIMAL(18,3)) AS KgPedidosMes,

        ISNULL(ia.CajasActuales, 0) AS CajasActuales,
        ISNULL(ia.Lotes, 0) AS Lotes,

        CAST(
            CASE
                WHEN ISNULL(cp.ActivoMinMax, 0) = 1
                    THEN ISNULL(cp.DiasMinimo, 0)
                ELSE 0
            END
            AS DECIMAL(10,2)
        ) AS DiasMinimo,

        CAST(
            CASE
                WHEN ISNULL(cp.ActivoMinMax, 0) = 1
                    THEN ISNULL(cp.DiasIdeal, 0)
                ELSE 0
            END
            AS DECIMAL(10,2)
        ) AS DiasIdeal,

        CAST(
            CASE
                WHEN ISNULL(cp.ActivoMinMax, 0) = 1
                    THEN ISNULL(cp.DiasMaximo, 0)
                ELSE 0
            END
            AS DECIMAL(10,2)
        ) AS DiasMaximo,

        CAST(ISNULL(cp.ActivoMinMax, 0) AS BIT) AS ReglaActiva
    FROM Skus s
    LEFT JOIN Articulos a
        ON a.Sku = s.Sku
    LEFT JOIN CatalogoMaster cm
        ON cm.Sku = s.Sku
    LEFT JOIN Produccion p
        ON p.Sku = s.Sku
    LEFT JOIN ProduccionReal pr
        ON pr.Sku = s.Sku
    LEFT JOIN InventarioInicial ii
        ON ii.Sku = s.Sku
    LEFT JOIN InventarioActual ia
        ON ia.Sku = s.Sku
    LEFT JOIN PedidosMes pm
        ON pm.Sku = s.Sku
    LEFT JOIN dbo.ClasificacionProduccion cp WITH (NOLOCK)
        ON cp.ClasificacionId = a.ClasificacionId
),
Umbrales AS
(
    SELECT
        b.*,

        CAST(
            CASE
                WHEN b.KgBaseCalculo > 0
                    THEN b.KgBaseCalculo / CAST(DAY(EOMONTH(@FechaDesde)) AS DECIMAL(10,2))
                ELSE 0
            END
            AS DECIMAL(18,6)
        ) AS ConsumoDiario,

        CAST(
            (b.KgBaseCalculo / CAST(DAY(EOMONTH(@FechaDesde)) AS DECIMAL(10,2))) * b.DiasMinimo
            AS DECIMAL(18,3)
        ) AS Minimo,

        CAST(
            (b.KgBaseCalculo / CAST(DAY(EOMONTH(@FechaDesde)) AS DECIMAL(10,2))) * b.DiasIdeal
            AS DECIMAL(18,3)
        ) AS Ideal,

        CAST(
            (b.KgBaseCalculo / CAST(DAY(EOMONTH(@FechaDesde)) AS DECIMAL(10,2))) * b.DiasMaximo
            AS DECIMAL(18,3)
        ) AS Maximo
    FROM Base b
)
SELECT
    u.Clasificacion,
    u.ClasificacionOrden,
    u.Master,
    u.Sku,
    u.Producto,

    u.KgProduccionMes,
    u.KgProducidoReal,
    u.KgFaltaProducir,
    u.KgInventarioInicial,
    u.KgBaseCalculo,
    u.KgActual,
    u.KgFaltaMasInventario,
    u.KgPedidosMes,

    u.CajasActuales,
    u.Lotes,

    u.DiasMinimo,
    u.DiasIdeal,
    u.DiasMaximo,

    u.Minimo,
    u.Ideal,
    u.Maximo,

    CAST(u.KgActual - u.Ideal AS DECIMAL(18,3)) AS GapIdeal,
    u.ConsumoDiario,

    CAST(
        CASE
            WHEN u.ConsumoDiario > 0
                THEN u.KgActual / u.ConsumoDiario
            ELSE 0
        END
        AS DECIMAL(18,2)
    ) AS DiasActual,

    CAST(
        CASE
            WHEN u.Maximo > 0
                THEN ((u.KgActual / u.Maximo) - 1) * 100
            ELSE 0
        END
        AS DECIMAL(18,2)
    ) AS PorcentajeMaximo,

    CASE
        WHEN u.Clasificacion = 'NO PRODUCIR'
            THEN 'NOPROD'

        WHEN NULLIF(u.Clasificacion, '') IS NULL
            THEN 'SIN'

        WHEN u.Clasificacion = 'POR DEFINIR'
            THEN 'SIN'

        WHEN u.ReglaActiva = 0
            THEN 'SIN'

        WHEN u.KgBaseCalculo <= 0
            THEN 'SIN'

        WHEN u.DiasMinimo = 0
             AND u.DiasIdeal = 0
             AND u.DiasMaximo = 0
            THEN 'SIN'

        WHEN u.KgActual < u.Minimo
            THEN 'BAJO'

        WHEN u.KgActual < u.Ideal
            THEN 'MIN'

        WHEN u.KgActual <= u.Maximo
            THEN 'OK'

        ELSE 'SOBRE'
    END AS Estatus,

    @FechaActualizacion AS FechaActualizacion,
    @FechaInventarioReal AS FechaInventarioInicial

FROM Umbrales u

/*
 * Protección final:
 * solamente devolver SKUs con producción mensual mayor a cero.
 */
WHERE
    u.KgProduccionMes > 0

ORDER BY
    u.ClasificacionOrden,
    u.Master,
    u.Sku
OPTION (RECOMPILE);";

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    // Parámetros tipados explícitamente para el indicador Min/Max.
                    // No modifica el SQL, los cálculos ni la respuesta del endpoint.
                    var parametros = new DynamicParameters();
                    parametros.Add("@FechaDesde", fechaDesde, DbType.Date);
                    parametros.Add("@FechaHasta", fechaHasta, DbType.Date);
                    parametros.Add("@FechaInventarioObjetivo", fechaInventarioObjetivo, DbType.Date);
                    parametros.Add("@Sucursal", sucursal, DbType.String, size: 100);
                    parametros.Add("@Almacen", almacen, DbType.String, size: 100);

                    var rows = (await cn.QueryAsync<InventarioMinMaxRowVM>(
                        sql,
                        parametros,
                        commandTimeout: 180
                    )).ToList();

                    var fechaActualizacion = rows
                        .Where(x => x.FechaActualizacion.HasValue)
                        .Select(x => x.FechaActualizacion!.Value)
                        .DefaultIfEmpty()
                        .Max();

                    var fechaInventarioInicial = rows
                        .Where(x => x.FechaInventarioInicial.HasValue)
                        .Select(x => x.FechaInventarioInicial!.Value)
                        .DefaultIfEmpty()
                        .Max();

                    return Ok(new
                    {
                        ok = true,
                        total = rows.Count,
                        mes = fechaDesde.ToString("yyyy-MM"),
                        fechaDesde,
                        fechaHasta = fechaHasta.AddDays(-1),

                        fechaInventarioInicial =
                            fechaInventarioInicial == default
                                ? (DateTime?)null
                                : fechaInventarioInicial,

                        fechaActualizacion =
                            fechaActualizacion == default
                                ? (DateTime?)null
                                : fechaActualizacion,

                        denominadorDias = DateTime.DaysInMonth(fechaDesde.Year, fechaDesde.Month),

                        criterio =
                            "Solo se muestran SKUs con producción mensual > 0. " +
                            "El inventario inicial y actual se usan para el análisis, pero no hacen visible un SKU si no tiene producción en el mes. " +
                            "Base = producción planeada del mes + último inventario almacenado disponible al cierre anterior. " +
                            "Falta prod. + Inv. = MAX(plan mensual - producido real, 0) + inventario actual. " +
                            "Pedidos pendientes = kilos de OV aún comprometidos por surtir en el mes; excluye canceladas, líneas eliminadas y libera subpedidos ya cerrados. " +
                            "Mínimo, ideal y máximo = Base / días reales del mes seleccionado × días definidos en ClasificacionProduccion.",

                        data = rows
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar InventarioMinMaxDatos");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al consultar el indicador de inventario mínimo y máximo.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }


        // =========================================================
        // DETALLE DE PEDIDOS PENDIENTES POR SKU / MES
        //
        // La cifra regresada aquí debe cuadrar con KgPedidosMes de
        // InventarioMinMaxDatos. La regla de pendiente replica la
        // utilizada en ComercialController:
        //   - OV cancelada (Estatus 0) no entra.
        //   - Línea eliminada no entra.
        //   - Si todos los subpedidos cerraron, pendiente = 0.
        //   - Si hay subpedidos abiertos, pendiente = pedido original
        //     menos los kg pertenecientes a subpedidos ya cerrados.
        // =========================================================
        [HttpGet("InventarioMinMaxPedidosDetalle")]
        public async Task<IActionResult> InventarioMinMaxPedidosDetalle(
            string sku,
            DateTime? mes = null)
        {
            try
            {
                sku = (sku ?? "").Trim().ToUpperInvariant();

                if (string.IsNullOrWhiteSpace(sku))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "Se requiere el SKU para consultar los pedidos pendientes."
                    });
                }

                var mesBase = mes ?? DateTime.Today;
                var fechaDesde = new DateTime(mesBase.Year, mesBase.Month, 1);
                var fechaHasta = fechaDesde.AddMonths(1);

                const string sql = @"
;WITH OV AS
(
    SELECT
        o.Id,
        OrdenVenta = ISNULL(o.Consecutivo, ''),
        ClienteCodigo = UPPER(LTRIM(RTRIM(ISNULL(o.Cliente, '')))),
        ClienteNombre = COALESCE(
            NULLIF(LTRIM(RTRIM(cs.Nombrecliente)), ''),
            NULLIF(LTRIM(RTRIM(o.Cliente)), ''),
            ''
        ),
        Vendedor = COALESCE(
            NULLIF(LTRIM(RTRIM(o.Vendedor)), ''),
            NULLIF(LTRIM(RTRIM(cs.VendedorNombre)), ''),
            ''
        ),
        Canal = ISNULL(LTRIM(RTRIM(cs.U_CANAL)), ''),
        Serie = ISNULL(LTRIM(RTRIM(o.Serie)), ''),
        o.FechaRegistro,
        FechaEntrega = TRY_CONVERT(DATETIME, o.FechaEntrega),
        EstatusId = o.Estatus
    FROM dbo.OrdenVenta o WITH (NOLOCK)

    LEFT JOIN dbo.ClienteSap cs WITH (NOLOCK)
        ON UPPER(LTRIM(RTRIM(ISNULL(cs.Cliente, '')))) =
           UPPER(LTRIM(RTRIM(ISNULL(o.Cliente, ''))))

    WHERE
        o.Estatus <> 0
        AND o.FechaEntrega >= @FechaDesde
        AND o.FechaEntrega < @FechaHasta

        AND EXISTS
        (
            SELECT 1
            FROM dbo.Series sr WITH (NOLOCK)
            WHERE
                UPPER(LTRIM(RTRIM(ISNULL(sr.NombreSerie, '')))) =
                UPPER(LTRIM(RTRIM(ISNULL(o.Serie, ''))))

                AND UPPER(LTRIM(RTRIM(ISNULL(sr.Sucursal, '')))) = 'MATRIZ'
        )
),
PedidoSku AS
(
    SELECT
        op.PedidoId,
        Sku = UPPER(LTRIM(RTRIM(op.ProductoCodigo))),
        KgPedido = CAST(SUM(ISNULL(op.Peso, 0)) AS DECIMAL(18,3))
    FROM dbo.OrdenVentaProducto op WITH (NOLOCK)
    INNER JOIN OV o
        ON o.Id = op.PedidoId
    WHERE
        (op.Eliminado IS NULL OR op.Eliminado = 0)
        AND UPPER(LTRIM(RTRIM(ISNULL(op.ProductoCodigo, '')))) = @Sku
    GROUP BY
        op.PedidoId,
        UPPER(LTRIM(RTRIM(op.ProductoCodigo)))
),
ValidacionOV AS
(
    SELECT
        sp.OrdenVentaId AS PedidoId,
        TotalSubpedidos = COUNT_BIG(*),
        SubpedidosCerrados = SUM(
            CASE WHEN ISNULL(sev.EsCerrado, 0) = 1 THEN 1 ELSE 0 END
        ),
        PedidoCerrado = CAST(
            CASE
                WHEN COUNT_BIG(*) > 0
                 AND SUM(CASE WHEN ISNULL(sev.EsCerrado, 0) = 1 THEN 1 ELSE 0 END) = COUNT_BIG(*)
                    THEN 1
                ELSE 0
            END AS BIT
        )
    FROM dbo.Subpedido sp WITH (NOLOCK)
    INNER JOIN OV o
        ON o.Id = sp.OrdenVentaId
    LEFT JOIN
    (
        SELECT
            se.SolicitudSurtidoId,
            EsCerrado = MAX(
                CASE
                    WHEN se.FechaValidacion IS NOT NULL
                      OR NULLIF(LTRIM(RTRIM(ISNULL(se.Remision, ''))), '') IS NOT NULL
                        THEN 1
                    ELSE 0
                END
            )
        FROM dbo.SurtidoEncabezado se WITH (NOLOCK)
        GROUP BY se.SolicitudSurtidoId
    ) sev
        ON sev.SolicitudSurtidoId = TRY_CONVERT(
            INT,
            NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
        )
    GROUP BY sp.OrdenVentaId
),
CerradoSku AS
(
    SELECT
        sp.OrdenVentaId AS PedidoId,
        Sku = UPPER(LTRIM(RTRIM(spp.ProductoCodigo))),
        KgCerrado = CAST(SUM(ISNULL(spp.KilosCaja, 0)) AS DECIMAL(18,3))
    FROM dbo.Subpedido sp WITH (NOLOCK)
    INNER JOIN OV o
        ON o.Id = sp.OrdenVentaId
    INNER JOIN dbo.SubpedidoProductos spp WITH (NOLOCK)
        ON spp.SubpedidoId = sp.Id
    WHERE
        UPPER(LTRIM(RTRIM(ISNULL(spp.ProductoCodigo, '')))) = @Sku
        AND EXISTS
        (
            SELECT 1
            FROM dbo.SurtidoEncabezado se WITH (NOLOCK)
            WHERE se.SolicitudSurtidoId = TRY_CONVERT(
                      INT,
                      NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
                  )
              AND
              (
                  se.FechaValidacion IS NOT NULL
                  OR NULLIF(LTRIM(RTRIM(ISNULL(se.Remision, ''))), '') IS NOT NULL
              )
        )
    GROUP BY
        sp.OrdenVentaId,
        UPPER(LTRIM(RTRIM(spp.ProductoCodigo)))
),
SurtidoSku AS
(
    SELECT
        sp.OrdenVentaId AS PedidoId,
        Sku = UPPER(LTRIM(RTRIM(sd.Articulo))),
        KgSurtido = CAST(SUM(ISNULL(sd.Kg, 0)) AS DECIMAL(18,3))
    FROM dbo.Subpedido sp WITH (NOLOCK)
    INNER JOIN OV o
        ON o.Id = sp.OrdenVentaId
    INNER JOIN dbo.SurtidoEncabezado se WITH (NOLOCK)
        ON se.SolicitudSurtidoId = TRY_CONVERT(
            INT,
            NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
        )
    INNER JOIN dbo.SurtidoDetalle sd WITH (NOLOCK)
        ON sd.SolicitudSurtidoId = se.SolicitudSurtidoId
    WHERE
        UPPER(LTRIM(RTRIM(ISNULL(sd.Articulo, '')))) = @Sku
        AND
        (
            se.FechaValidacion IS NOT NULL
            OR NULLIF(LTRIM(RTRIM(ISNULL(se.Remision, ''))), '') IS NOT NULL
        )
    GROUP BY
        sp.OrdenVentaId,
        UPPER(LTRIM(RTRIM(sd.Articulo)))
),
Detalle AS
(
    SELECT
        OrdenVentaId = o.Id,
        o.OrdenVenta,
        o.ClienteCodigo,
        o.ClienteNombre,
        o.Vendedor,
        o.Canal,
        o.Serie,
        o.FechaRegistro,
        o.FechaEntrega,
        o.EstatusId,
        Estatus = CASE
            WHEN o.EstatusId IN (1, 3) THEN 'Pendiente'
            WHEN o.EstatusId = 2 THEN 'Autorización'
            WHEN o.EstatusId = 4 THEN 'Validado'
            WHEN o.EstatusId = 5 THEN 'Enviado a SAP'
            WHEN o.EstatusId = 6 THEN 'Logística'
            ELSE CONCAT('Estatus ', o.EstatusId)
        END,
        KgPedido = CAST(ISNULL(p.KgPedido, 0) AS DECIMAL(18,3)),
        KgSurtido = CAST(ISNULL(s.KgSurtido, 0) AS DECIMAL(18,3)),
        KgCerrado = CAST(ISNULL(c.KgCerrado, 0) AS DECIMAL(18,3)),
        KgPendiente = CAST(
            CASE
                WHEN ISNULL(v.PedidoCerrado, 0) = 1 THEN 0
                WHEN ISNULL(p.KgPedido, 0) - ISNULL(c.KgCerrado, 0) <= 0 THEN 0
                ELSE ISNULL(p.KgPedido, 0) - ISNULL(c.KgCerrado, 0)
            END
            AS DECIMAL(18,3)
        )
    FROM OV o
    INNER JOIN PedidoSku p
        ON p.PedidoId = o.Id
    LEFT JOIN ValidacionOV v
        ON v.PedidoId = o.Id
    LEFT JOIN CerradoSku c
        ON c.PedidoId = o.Id
       AND c.Sku = p.Sku
    LEFT JOIN SurtidoSku s
        ON s.PedidoId = o.Id
       AND s.Sku = p.Sku
)
SELECT
    OrdenVentaId,
    OrdenVenta,
    ClienteCodigo,
    ClienteNombre,
    Vendedor,
    Canal,
    Serie,
    FechaRegistro,
    FechaEntrega,
    EstatusId,
    Estatus,
    KgPedido,
    KgSurtido,
    KgCerrado,
    KgPendiente
FROM Detalle
WHERE KgPendiente > 0
ORDER BY
    FechaEntrega,
    OrdenVentaId;";

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    var rows = (await cn.QueryAsync<InventarioMinMaxPedidoDetalleVM>(
                        sql,
                        new
                        {
                            Sku = sku,
                            FechaDesde = fechaDesde,
                            FechaHasta = fechaHasta
                        },
                        commandTimeout: 180
                    )).ToList();

                    return Ok(new
                    {
                        ok = true,
                        sku,
                        mes = fechaDesde.ToString("yyyy-MM"),
                        totalPedidos = rows.Count,
                        kgPedido = rows.Sum(x => x.KgPedido),
                        kgSurtido = rows.Sum(x => x.KgSurtido),
                        kgCerrado = rows.Sum(x => x.KgCerrado),
                        kgPendiente = rows.Sum(x => x.KgPendiente),
                        data = rows
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error al consultar pedidos pendientes MinMax. SKU={Sku} Mes={Mes}",
                    sku,
                    mes);

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al consultar el detalle de pedidos pendientes.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }


        [HttpGet("InventarioMinMaxCatalogo")]
        public async Task<IActionResult> InventarioMinMaxCatalogo()
        {
            try
            {
                const string sql = @"
SELECT
    c.ClasificacionId,
    UPPER(LTRIM(RTRIM(c.Nombre))) AS Clasificacion,
    CAST(ISNULL(c.DiasMinimo, 0) AS DECIMAL(10,2)) AS DiasMinimo,
    CAST(ISNULL(c.DiasIdeal, 0) AS DECIMAL(10,2)) AS DiasIdeal,
    CAST(ISNULL(c.DiasMaximo, 0) AS DECIMAL(10,2)) AS DiasMaximo,
    ISNULL(c.OrdenMinMax, 999) AS Orden,
    CAST(ISNULL(c.ActivoMinMax, 0) AS BIT) AS Activo,
    c.FechaMinMaxActualizacion AS FechaActualizacion
FROM dbo.ClasificacionProduccion c WITH (NOLOCK)
WHERE
    NULLIF(LTRIM(RTRIM(c.Nombre)), '') IS NOT NULL
ORDER BY
    ISNULL(c.OrdenMinMax, 999),
    c.ClasificacionId;

;WITH Masters AS
(
    SELECT
        UPPER(LTRIM(RTRIM(c.Sku))) AS Sku,
        MAX(
            CASE
                WHEN NULLIF(LTRIM(RTRIM(c.MasterProducto)), '') IS NULL
                    THEN 'SIN MASTER'
                ELSE UPPER(LTRIM(RTRIM(c.MasterProducto)))
            END
        ) AS Master
    FROM dbo.InventarioInicialCatalogo c WITH (NOLOCK)
    WHERE
        c.Activo = 1
        AND NULLIF(LTRIM(RTRIM(c.Sku)), '') IS NOT NULL
    GROUP BY
        UPPER(LTRIM(RTRIM(c.Sku)))
),
Articulos AS
(
    SELECT
        UPPER(LTRIM(RTRIM(a.ProductoCodigo))) AS Sku,
        MAX(NULLIF(LTRIM(RTRIM(a.ProductoNombre)), '')) AS Producto,
        MAX(a.U_Clas_Prod) AS ClasificacionId
    FROM dbo.ArticuloSap a WITH (NOLOCK)
    WHERE
        NULLIF(LTRIM(RTRIM(a.ProductoCodigo)), '') IS NOT NULL
        AND TRY_CONVERT(INT, a.U_TipoporSKU) IN (1, 2)
    GROUP BY
        UPPER(LTRIM(RTRIM(a.ProductoCodigo)))
)
SELECT
    a.Sku,
    ISNULL(a.Producto, '') AS Producto,
    ISNULL(m.Master, 'SIN MASTER') AS Master,
    UPPER(LTRIM(RTRIM(ISNULL(cp.Nombre, '')))) AS Clasificacion,
    CAST(
        CASE
            WHEN cp.ClasificacionId IS NULL
                 OR UPPER(LTRIM(RTRIM(ISNULL(cp.Nombre, '')))) = 'POR DEFINIR'
                THEN 0
            ELSE 1
        END
        AS BIT
    ) AS Configurado
FROM Articulos a
LEFT JOIN Masters m
    ON m.Sku = a.Sku
LEFT JOIN dbo.ClasificacionProduccion cp WITH (NOLOCK)
    ON cp.ClasificacionId = a.ClasificacionId
ORDER BY
    ISNULL(m.Master, 'SIN MASTER'),
    a.Sku;";

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    using var multiple = await cn.QueryMultipleAsync(
                        sql,
                        commandTimeout: 120
                    );

                    var clasificaciones =
                        (await multiple.ReadAsync<InventarioMinMaxClasificacionVM>())
                        .ToList();

                    var skus =
                        (await multiple.ReadAsync<InventarioMinMaxSkuCatalogoVM>())
                        .ToList();

                    return Ok(new
                    {
                        ok = true,
                        clasificaciones,
                        skus
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar InventarioMinMaxCatalogo");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo consultar el catálogo de inventario mínimo y máximo.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        [HttpPost("CrearInventarioMinMaxClasificacion")]
        public async Task<IActionResult> CrearInventarioMinMaxClasificacion(
            [FromBody] InventarioMinMaxClasificacionRequest request)
        {
            try
            {
                if (request == null)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "No se recibió la nueva clasificación."
                    });
                }

                var clasificacion = (request.Clasificacion ?? "")
                    .Trim()
                    .ToUpperInvariant();

                if (string.IsNullOrWhiteSpace(clasificacion))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "El nombre de la clasificación es obligatorio."
                    });
                }

                if (clasificacion.Length > 100)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "El nombre de la clasificación es demasiado largo."
                    });
                }

                if (request.DiasMinimo < 0 ||
                    request.DiasIdeal < request.DiasMinimo ||
                    request.DiasMaximo < request.DiasIdeal)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "La regla debe cumplir: mínimo >= 0, ideal >= mínimo y máximo >= ideal."
                    });
                }

                const string sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRAN;

IF EXISTS
(
    SELECT 1
    FROM dbo.ClasificacionProduccion WITH (UPDLOCK, HOLDLOCK)
    WHERE UPPER(LTRIM(RTRIM(Nombre))) = @Clasificacion
)
BEGIN
    ROLLBACK TRAN;
    SELECT CAST(-1 AS INT);
    RETURN;
END;

DECLARE @OrdenNuevo INT =
(
    SELECT ISNULL(MAX(ISNULL(OrdenMinMax, 0)), 0) + 1
    FROM dbo.ClasificacionProduccion WITH (UPDLOCK, HOLDLOCK)
);

DECLARE @EsIdentity INT =
    ISNULL(COLUMNPROPERTY(
        OBJECT_ID('dbo.ClasificacionProduccion'),
        'ClasificacionId',
        'IsIdentity'
    ), 0);

DECLARE @NuevoId INT;

IF @EsIdentity = 1
BEGIN
    INSERT INTO dbo.ClasificacionProduccion
    (
        Nombre,
        DiasMinimo,
        DiasIdeal,
        DiasMaximo,
        OrdenMinMax,
        ActivoMinMax,
        UsuarioMinMaxActualizacion,
        FechaMinMaxActualizacion
    )
    VALUES
    (
        @Clasificacion,
        @DiasMinimo,
        @DiasIdeal,
        @DiasMaximo,
        @OrdenNuevo,
        1,
        @Usuario,
        SYSDATETIME()
    );

    SET @NuevoId = CONVERT(INT, SCOPE_IDENTITY());
END
ELSE
BEGIN
    SELECT @NuevoId = ISNULL(MAX(ClasificacionId), 0) + 1
    FROM dbo.ClasificacionProduccion WITH (UPDLOCK, HOLDLOCK);

    INSERT INTO dbo.ClasificacionProduccion
    (
        ClasificacionId,
        Nombre,
        DiasMinimo,
        DiasIdeal,
        DiasMaximo,
        OrdenMinMax,
        ActivoMinMax,
        UsuarioMinMaxActualizacion,
        FechaMinMaxActualizacion
    )
    VALUES
    (
        @NuevoId,
        @Clasificacion,
        @DiasMinimo,
        @DiasIdeal,
        @DiasMaximo,
        @OrdenNuevo,
        1,
        @Usuario,
        SYSDATETIME()
    );
END;

COMMIT TRAN;
SELECT @NuevoId;";

                var usuario = (User?.Identity?.Name ?? "SISTEMA").Trim();

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    var nuevoId = await cn.ExecuteScalarAsync<int>(
                        sql,
                        new
                        {
                            Clasificacion = clasificacion,
                            request.DiasMinimo,
                            request.DiasIdeal,
                            request.DiasMaximo,
                            Usuario = usuario
                        },
                        commandTimeout: 60
                    );

                    if (nuevoId == -1)
                    {
                        return Conflict(new
                        {
                            ok = false,
                            msg = "Ya existe una clasificación con ese nombre."
                        });
                    }

                    return Ok(new
                    {
                        ok = true,
                        clasificacionId = nuevoId,
                        msg = "Clasificación agregada correctamente."
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error al crear clasificación de inventario min/max"
                );

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo agregar la clasificación.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        [HttpPost("EliminarInventarioMinMaxClasificacion")]
        public async Task<IActionResult> EliminarInventarioMinMaxClasificacion(
            [FromBody] InventarioMinMaxEliminarClasificacionRequest request)
        {
            try
            {
                if (request == null || request.ClasificacionId <= 0)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "La clasificación a eliminar es inválida."
                    });
                }

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    var clasificacion = await cn.ExecuteScalarAsync<string?>(
                        @"SELECT TOP (1) Nombre
                          FROM dbo.ClasificacionProduccion WITH (NOLOCK)
                          WHERE ClasificacionId = @ClasificacionId;",
                        new { request.ClasificacionId },
                        commandTimeout: 60
                    );

                    if (string.IsNullOrWhiteSpace(clasificacion))
                    {
                        return NotFound(new
                        {
                            ok = false,
                            msg = "La clasificación ya no existe."
                        });
                    }

                    var skusAsignados = await cn.ExecuteScalarAsync<int>(
                        @"SELECT COUNT(1)
                          FROM dbo.ArticuloSap WITH (NOLOCK)
                          WHERE TRY_CONVERT(INT, U_Clas_Prod) = @ClasificacionId;",
                        new { request.ClasificacionId },
                        commandTimeout: 60
                    );

                    if (skusAsignados > 0)
                    {
                        return Conflict(new
                        {
                            ok = false,
                            msg = $"No se puede eliminar '{clasificacion.Trim()}' porque está asignada a {skusAsignados:N0} SKU(s). Reasigna esos SKU primero."
                        });
                    }

                    var affected = await cn.ExecuteAsync(
                        @"DELETE FROM dbo.ClasificacionProduccion
                          WHERE ClasificacionId = @ClasificacionId;",
                        new { request.ClasificacionId },
                        commandTimeout: 60
                    );

                    if (affected <= 0)
                    {
                        return NotFound(new
                        {
                            ok = false,
                            msg = "La clasificación ya no existe."
                        });
                    }

                    return Ok(new
                    {
                        ok = true,
                        msg = "Clasificación eliminada correctamente."
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error al eliminar clasificación de inventario min/max"
                );

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo eliminar la clasificación. Puede estar relacionada con información existente.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        [HttpPost("GuardarInventarioMinMaxClasificacion")]
        public async Task<IActionResult> GuardarInventarioMinMaxClasificacion(
            [FromBody] InventarioMinMaxClasificacionRequest request)
        {
            try
            {
                if (request == null)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "No se recibió la configuración de clasificación."
                    });
                }

                var clasificacion = (request.Clasificacion ?? "")
                    .Trim()
                    .ToUpperInvariant();

                if (string.IsNullOrWhiteSpace(clasificacion))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "La clasificación es obligatoria."
                    });
                }

                if (request.DiasMinimo < 0 ||
                    request.DiasIdeal < request.DiasMinimo ||
                    request.DiasMaximo < request.DiasIdeal)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "La regla debe cumplir: mínimo >= 0, ideal >= mínimo y máximo >= ideal."
                    });
                }

                const string sql = @"
UPDATE dbo.ClasificacionProduccion
SET
    DiasMinimo = @DiasMinimo,
    DiasIdeal = @DiasIdeal,
    DiasMaximo = @DiasMaximo,
    OrdenMinMax = @Orden,
    ActivoMinMax = @Activo,
    UsuarioMinMaxActualizacion = @Usuario,
    FechaMinMaxActualizacion = SYSDATETIME()
WHERE
    UPPER(LTRIM(RTRIM(Nombre))) = @Clasificacion;";

                var usuario = (User?.Identity?.Name ?? "SISTEMA").Trim();

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    var affected = await cn.ExecuteAsync(
                        sql,
                        new
                        {
                            Clasificacion = clasificacion,
                            request.DiasMinimo,
                            request.DiasIdeal,
                            request.DiasMaximo,
                            Orden = request.Orden <= 0 ? 999 : request.Orden,
                            request.Activo,
                            Usuario = usuario
                        },
                        commandTimeout: 60
                    );

                    if (affected <= 0)
                    {
                        return NotFound(new
                        {
                            ok = false,
                            msg = "La clasificación no existe en ClasificacionProduccion."
                        });
                    }
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }

                return Ok(new
                {
                    ok = true,
                    msg = "Clasificación guardada correctamente."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error al guardar clasificación de inventario min/max"
                );

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo guardar la clasificación.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        [HttpPost("GuardarInventarioMinMaxSkuClasificacion")]
        public async Task<IActionResult> GuardarInventarioMinMaxSkuClasificacion(
            [FromBody] InventarioMinMaxSkuClasificacionRequest request)
        {
            try
            {
                if (request == null)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "No se recibió la asignación del SKU."
                    });
                }

                var sku = (request.Sku ?? "")
                    .Trim()
                    .ToUpperInvariant();

                var clasificacion = (request.Clasificacion ?? "")
                    .Trim()
                    .ToUpperInvariant();

                if (string.IsNullOrWhiteSpace(sku))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "El SKU es obligatorio."
                    });
                }

                var usuario = (User?.Identity?.Name ?? "SISTEMA").Trim();

                var cn = _db.Database.GetDbConnection();
                var shouldClose = cn.State == ConnectionState.Closed;

                if (shouldClose)
                    await cn.OpenAsync();

                try
                {
                    var existeSku = await cn.ExecuteScalarAsync<int>(
                        @"SELECT COUNT(1)
                          FROM dbo.ArticuloSap WITH (NOLOCK)
                          WHERE UPPER(LTRIM(RTRIM(ProductoCodigo))) = @Sku
                            AND TRY_CONVERT(INT, U_TipoporSKU) IN (1, 2);",
                        new { Sku = sku },
                        commandTimeout: 60
                    );

                    if (existeSku <= 0)
                    {
                        return NotFound(new
                        {
                            ok = false,
                            msg = "El SKU no existe en ArticuloSap o no es tipo Primario/Secundario (U_TipoporSKU 1 o 2)."
                        });
                    }

                    int? clasificacionId = null;

                    if (!string.IsNullOrWhiteSpace(clasificacion))
                    {
                        clasificacionId = await cn.ExecuteScalarAsync<int?>(
                            @"SELECT TOP (1) ClasificacionId
                              FROM dbo.ClasificacionProduccion WITH (NOLOCK)
                              WHERE
                                  UPPER(LTRIM(RTRIM(Nombre))) = @Clasificacion
                                  AND ISNULL(ActivoMinMax, 0) = 1
                              ORDER BY ClasificacionId;",
                            new { Clasificacion = clasificacion },
                            commandTimeout: 60
                        );

                        if (!clasificacionId.HasValue)
                        {
                            return BadRequest(new
                            {
                                ok = false,
                                msg = "La clasificación seleccionada no existe o está inactiva."
                            });
                        }
                    }

                    var affected = await cn.ExecuteAsync(
                        @"UPDATE dbo.ArticuloSap
                          SET U_Clas_Prod = @ClasificacionId
                          WHERE UPPER(LTRIM(RTRIM(ProductoCodigo))) = @Sku;",
                        new
                        {
                            Sku = sku,
                            ClasificacionId = clasificacionId
                        },
                        commandTimeout: 60
                    );

                    if (affected <= 0)
                    {
                        return NotFound(new
                        {
                            ok = false,
                            msg = "No se encontró el SKU para actualizar."
                        });
                    }

                    return Ok(new
                    {
                        ok = true,
                        msg = string.IsNullOrWhiteSpace(clasificacion)
                            ? "Clasificación retirada del SKU."
                            : "Clasificación del SKU guardada correctamente.",
                        usuario
                    });
                }
                finally
                {
                    if (shouldClose)
                        await cn.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error al guardar clasificación del SKU para inventario min/max"
                );

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo guardar la clasificación del SKU.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }



















        // ========================= AJUSTE CONTROLADO DE ETIQUETAS =========================

        private const int AJUSTE_ETIQUETA_PROCESO_ELIMINACION = 29;
        private const decimal AJUSTE_ETIQUETA_PESO_ELIMINACION = 0.01m;
        private const int AJUSTE_ETIQUETA_PROCESO_ACTIVACION = 20;
        private const string AJUSTE_ETIQUETA_DEVICE_ID = "Sistema SIGO";

        // Estos procesos representan operaciones que ya avanzaron a retrabajo o embarque.
        // Por seguridad operativa, una etiqueta inactiva no puede regresar al proceso 20.
        private static readonly HashSet<int> AJUSTE_ETIQUETA_PROCESOS_BLOQUEADOS_ACTIVACION = new HashSet<int>
        {
            14, // Retrabajo
            16, // Embarque Canales
            17, // Embarque
            37  // Embarque de Pieles
        };

        private static bool EsProcesoBloqueadoParaActivacion(int? procesoId)
        {
            return procesoId.HasValue
                   && AJUSTE_ETIQUETA_PROCESOS_BLOQUEADOS_ACTIVACION.Contains(procesoId.Value);
        }

        private static string ObtenerNombreProcesoBloqueadoActivacion(int? procesoId)
        {
            return procesoId switch
            {
                14 => "Retrabajo",
                16 => "Embarque Canales",
                17 => "Embarque",
                37 => "Embarque de Pieles",
                _ => ""
            };
        }

        public sealed class AjusteEtiquetaRequestVM
        {
            public Guid OperacionId { get; set; }
            public string Source { get; set; } = "P1";
            public int ProduccionId { get; set; }
            public string Accion { get; set; } = "";
            public decimal? PesoNuevo { get; set; }
            public string Motivo { get; set; } = "";
            public string Confirmacion { get; set; } = "";
            public string AutorizacionHistorica { get; set; } = "";
        }

        private sealed class AjusteEtiquetaPermisoVM
        {
            public bool PuedeLeer { get; set; }
            public bool PuedeEscribir { get; set; }
            public bool PuedeEliminar { get; set; }
        }

        private sealed class AjusteEtiquetaProduccionVM
        {
            public int ProduccionId { get; set; }
            public string CodigoEtiqueta { get; set; } = "";
            public DateTime? FechaProduccion { get; set; }
            public DateTime? FechaProduccionDia { get; set; }
            public string Articulo { get; set; } = "";
            public string Producto { get; set; } = "";
            public string Almacen { get; set; } = "";
            public string AlmacenNombre { get; set; } = "";
            public string AlmacenColonia { get; set; } = "";
            public bool EliminacionBloqueadaAlmacen { get; set; }
            public int? LoteId { get; set; }
            public string Lote { get; set; } = "";
            public int Estatus { get; set; }
            public decimal PesoNeto { get; set; }
            public int? UltimoProcesoId { get; set; }
            public string ProcesoActual { get; set; } = "";
            public DateTime FechaServidor { get; set; }
        }


        private sealed class AjusteEtiquetaLogColumnVM
        {
            public string Name { get; set; } = "";
            public bool IsIdentity { get; set; }
            public bool IsNullable { get; set; }
            public bool HasDefault { get; set; }
            public bool IsComputed { get; set; }
            public string TypeName { get; set; } = "";
        }

        private sealed class AjusteEtiquetaAuditoriaGlobalRowVM
        {
            public long AjusteId { get; set; }
            public Guid OperacionId { get; set; }
            public string Planta { get; set; } = "";
            public int ProduccionId { get; set; }
            public string CodigoEtiqueta { get; set; } = "";
            public string Accion { get; set; } = "";
            public DateTime? FechaProduccion { get; set; }
            public bool EsHistorico { get; set; }
            public string AutorizacionTipo { get; set; } = "";
            public string UsuarioSolicita { get; set; } = "";
            public string UsuarioAutoriza { get; set; } = "";
            public string Motivo { get; set; } = "";
            public int? ProcesoAnterior { get; set; }
            public int? ProcesoNuevo { get; set; }
            public int? EstatusAnterior { get; set; }
            public int? EstatusNuevo { get; set; }
            public decimal? PesoAnterior { get; set; }
            public decimal? PesoNuevo { get; set; }
            public string DatosAntes { get; set; } = "";
            public string DatosDespues { get; set; } = "";
            public DateTime FechaHora { get; set; }
        }

        private sealed class AjusteEtiquetaAuditoriaConsultaVM
        {
            public long Total { get; set; }
            public bool Disponible { get; set; }
            public List<AjusteEtiquetaAuditoriaGlobalRowVM> Rows { get; set; } = new();
        }


        [HttpGet("AjusteEtiquetas")]
        [RevisarPermiso("AJUSTE_ETIQUETAS", "LEER")]
        public IActionResult AjusteEtiquetas(string source = "P1")
        {
            ViewBag.Source = NormalizeSource(source);
            return View("~/Views/ProcesosCG/AjusteEtiquetas.cshtml");
        }

        [HttpGet("AjusteEtiquetaPermisos")]
        [RevisarPermiso("AJUSTE_ETIQUETAS", "LEER")]
        public async Task<IActionResult> AjusteEtiquetaPermisos()
        {
            var permiso = await ObtenerPermisoAjusteEtiquetasAsync();

            return Ok(new
            {
                ok = true,
                puedeLeer = permiso.PuedeLeer,
                puedeEscribir = permiso.PuedeEscribir,
                puedeEliminar = permiso.PuedeEliminar,
                regla = "Eliminar del día requiere ESCRIBIR. Eliminar histórico y activar requieren además ELIMINAR y confirmación explícita. No se permite activar etiquetas en procesos 14, 16, 17 o 37."
            });
        }

        [HttpGet("BuscarEtiquetaAjuste")]
        [RevisarPermiso("AJUSTE_ETIQUETAS", "LEER")]
        public async Task<IActionResult> BuscarEtiquetaAjuste(string valor, string source = "P1")
        {
            source = NormalizeSource(source);
            valor = (valor ?? "").Trim();

            if (string.IsNullOrWhiteSpace(valor))
                return BadRequest(new { ok = false, msg = "Captura un ProduccionId o código de etiqueta." });

            var cs = GetMeatConnectionString(source);
            if (string.IsNullOrWhiteSpace(cs))
                return StatusCode(500, new { ok = false, msg = $"No existe la cadena Meat para {source}." });

            var dbCommercia = source == "TIF" ? "TIF_CommerciaNet" : "CommerciaNet";
            int? produccionId = int.TryParse(valor, out var id) ? id : null;
            var codigo = valor.ToUpperInvariant();

            var sql = $@"
SELECT TOP (1)
    p.ProduccionId,
    CONVERT(nvarchar(200), ISNULL(p.CodigoEtiqueta, '')) AS CodigoEtiqueta,
    p.FechaProduccion,
    TRY_CONVERT(date, p.FechaProduccion) AS FechaProduccionDia,
    CONVERT(nvarchar(100), ISNULL(p.Articulo, '')) AS Articulo,
    CONVERT(nvarchar(250), ISNULL(a.Nombre, '')) AS Producto,
    CONVERT(nvarchar(100), ISNULL(p.Almacen, '')) AS Almacen,
    CONVERT(nvarchar(250), ISNULL(alm.Nombre, '')) AS AlmacenNombre,
    CONVERT(nvarchar(250), ISNULL(alm.Colonia, '')) AS AlmacenColonia,
    CONVERT(bit,
        CASE
            WHEN UPPER(ISNULL(alm.Colonia, '')) LIKE '%VENTA%'
              OR UPPER(LTRIM(RTRIM(CONVERT(nvarchar(100), alm.AlmacenId))))
                 IN ('TIFCA1','TIFCA2','TIFCA3','TIFCA4','TIFCA5','TIFCA6','MTR')
                THEN 1
            ELSE 0
        END
    ) AS EliminacionBloqueadaAlmacen,
    p.LoteId,
    CONVERT(nvarchar(200), ISNULL(l.Nombre, '')) AS Lote,
    CONVERT(int, ISNULL(p.Estatus, 0)) AS Estatus,
    CONVERT(decimal(18,3), ISNULL(p.PesoNeto, 0)) AS PesoNeto,
    CONVERT(int, p.UltimoProcesoId) AS UltimoProcesoId,
    CONVERT(date, GETDATE()) AS FechaServidor
FROM dbo.Produccion p WITH (NOLOCK)
LEFT JOIN {dbCommercia}.dbo.Articulo a WITH (NOLOCK)
    ON a.ArticuloId = p.Articulo
LEFT JOIN {dbCommercia}.dbo.Almacen alm WITH (NOLOCK)
    ON alm.AlmacenId = p.Almacen
LEFT JOIN dbo.Lote l WITH (NOLOCK)
    ON l.LoteId = p.LoteId
WHERE
    (@ProduccionId IS NOT NULL AND p.ProduccionId = @ProduccionId)
    OR UPPER(LTRIM(RTRIM(CONVERT(nvarchar(200), p.CodigoEtiqueta)))) = @CodigoEtiqueta
ORDER BY p.ProduccionId DESC;";

            try
            {
                await using var cn = new SqlConnection(cs);
                await cn.OpenAsync();

                var row = await cn.QueryFirstOrDefaultAsync<AjusteEtiquetaProduccionVM>(
                    sql,
                    new { ProduccionId = produccionId, CodigoEtiqueta = codigo },
                    commandTimeout: 60);

                if (row == null)
                    return NotFound(new { ok = false, msg = $"No se encontró la etiqueta en {source}." });

                row.ProcesoActual = await ObtenerNombreProcesoAjusteAsync(cn, row.UltimoProcesoId);

                var permiso = await ObtenerPermisoAjusteEtiquetasAsync();

                // La comparación se realiza con fechas convertidas por SQL Server en la misma
                // conexión de Meat. Un valor NULL o no convertible se trata como histórico.
                var esHoy = row.FechaProduccionDia.HasValue
                            && row.FechaProduccionDia.Value.Date == row.FechaServidor.Date;
                var esHistorico = !esHoy;
                var activa = row.Estatus == 1;

                var bloqueadaPorAlmacen = row.EliminacionBloqueadaAlmacen;

                var puedeEliminarHoy = activa && esHoy
                                        && !bloqueadaPorAlmacen
                                        && permiso.PuedeEscribir;
                var puedeEliminarHistorico = activa && esHistorico
                                              && !bloqueadaPorAlmacen
                                              && permiso.PuedeEscribir
                                              && permiso.PuedeEliminar;
                var activacionBloqueadaProceso = EsProcesoBloqueadoParaActivacion(row.UltimoProcesoId);
                var procesoBloqueadoActivacionNombre =
                    ObtenerNombreProcesoBloqueadoActivacion(row.UltimoProcesoId);

                var puedeActivar = !activa
                                   && !activacionBloqueadaProceso
                                   && permiso.PuedeEscribir
                                   && permiso.PuedeEliminar;

                string regla;
                if (activa && bloqueadaPorAlmacen)
                {
                    regla = $"Eliminación bloqueada: el almacén {row.Almacen} - {row.AlmacenNombre} está protegido por política operativa. No puede eliminarse aunque el usuario tenga autorización histórica.";
                }
                else if (!activa)
                {
                    if (activacionBloqueadaProceso)
                    {
                        regla =
                            $"Activación bloqueada: la etiqueta está en el ProcesoId {row.UltimoProcesoId} - " +
                            $"{procesoBloqueadoActivacionNombre}. Los procesos 14, 16, 17 y 37 no pueden reactivarse.";
                    }
                    else
                    {
                        regla = puedeActivar
                            ? "Etiqueta inactiva: puede activarse con permisos ESCRIBIR + ELIMINAR, peso nuevo y confirmación ACTIVAR."
                            : "Etiqueta inactiva: activarla requiere permisos ESCRIBIR + ELIMINAR.";
                    }
                }
                else if (esHoy)
                {
                    regla = puedeEliminarHoy
                        ? "Etiqueta del día: puede eliminarse con permiso ESCRIBIR."
                        : "Etiqueta del día bloqueada: requiere permiso ESCRIBIR.";
                }
                else
                {
                    regla = puedeEliminarHistorico
                        ? "Etiqueta histórica: requiere permiso ELIMINAR y escribir AUTORIZAR antes de eliminar."
                        : "Etiqueta histórica bloqueada: requiere permiso ELIMINAR.";
                }

                return Ok(new
                {
                    ok = true,
                    source,
                    etiqueta = row,
                    esHoy,
                    esHistorico,
                    requiereAutorizacion = activa && esHistorico && !bloqueadaPorAlmacen,
                    eliminacionBloqueadaAlmacen = bloqueadaPorAlmacen,
                    puedeEliminarHoy,
                    puedeEliminarHistorico,
                    puedeActivar,
                    activacionBloqueadaProceso,
                    procesoBloqueadoActivacionId = activacionBloqueadaProceso
                        ? row.UltimoProcesoId
                        : null,
                    procesoBloqueadoActivacionNombre,
                    puedeEscribir = permiso.PuedeEscribir,
                    puedeAutorizarHistorico = permiso.PuedeEliminar,
                    regla
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al buscar etiqueta de ajuste. Source={Source} Valor={Valor}", source, valor);
                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo consultar la etiqueta.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        [HttpGet("HistorialEtiquetaAjuste")]
        [RevisarPermiso("AJUSTE_ETIQUETAS", "LEER")]
        public async Task<IActionResult> HistorialEtiquetaAjuste(int produccionId, string source = "P1")
        {
            source = NormalizeSource(source);

            if (produccionId <= 0)
                return BadRequest(new { ok = false, msg = "ProduccionId inválido." });

            var cs = GetMeatConnectionString(source);
            if (string.IsNullOrWhiteSpace(cs))
                return StatusCode(500, new { ok = false, msg = $"No existe la cadena Meat para {source}." });

            try
            {
                await using var cn = new SqlConnection(cs);
                await cn.OpenAsync();

                var produccionLog = await ConsultarProduccionLogAjusteAsync(cn, produccionId);

                var auditoria = new List<dynamic>();
                var auditoriaExiste = await cn.ExecuteScalarAsync<int>(@"
SELECT CASE WHEN OBJECT_ID('dbo.AjusteEtiquetaAuditoria', 'U') IS NULL THEN 0 ELSE 1 END;", commandTimeout: 30);

                if (auditoriaExiste == 1)
                {
                    auditoria = (await cn.QueryAsync(@"
SELECT TOP (100)
    AjusteId,
    OperacionId,
    Planta,
    ProduccionId,
    CodigoEtiqueta,
    Accion,
    FechaProduccion,
    EsHistorico,
    AutorizacionTipo,
    UsuarioSolicita,
    UsuarioAutoriza,
    Motivo,
    ProcesoAnterior,
    ProcesoNuevo,
    EstatusAnterior,
    EstatusNuevo,
    PesoAnterior,
    PesoNuevo,
    FechaHora
FROM dbo.AjusteEtiquetaAuditoria WITH (NOLOCK)
WHERE ProduccionId = @ProduccionId
ORDER BY FechaHora DESC, AjusteId DESC;",
                        new { ProduccionId = produccionId },
                        commandTimeout: 60)).ToList();
                }

                return Ok(new
                {
                    ok = true,
                    source,
                    produccionId,
                    produccionLog,
                    auditoria,
                    auditoriaDisponible = auditoriaExiste == 1
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar historial de ajuste. Source={Source} ProduccionId={ProduccionId}", source, produccionId);
                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo consultar el historial.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }


        // =======================================================
        // AUDITORÍA GLOBAL DE AJUSTES DE ETIQUETAS
        // =======================================================

        private async Task<AjusteEtiquetaAuditoriaConsultaVM>
            ConsultarAuditoriaAjustesFuenteAsync(
                string source,
                DateTime? desde,
                DateTime? hasta,
                string usuario,
                string accion,
                string texto,
                bool? esHistorico,
                int top)
        {
            source = NormalizeSource(source);

            var resultado = new AjusteEtiquetaAuditoriaConsultaVM();

            var cs = GetMeatConnectionString(source);
            if (string.IsNullOrWhiteSpace(cs))
                return resultado;

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();

            var existe = await cn.ExecuteScalarAsync<int>(
                @"SELECT CASE
                    WHEN OBJECT_ID('dbo.AjusteEtiquetaAuditoria', 'U') IS NULL
                    THEN 0 ELSE 1 END;",
                commandTimeout: 30);

            resultado.Disponible = existe == 1;

            if (existe == 0)
                return resultado;

            usuario = (usuario ?? "").Trim();
            accion = (accion ?? "").Trim().ToUpperInvariant();
            texto = (texto ?? "").Trim();

            if (accion != "ELIMINAR" && accion != "ACTIVAR")
                accion = "";

            var desdeReal = desde?.Date;
            var hastaExclusivo = hasta?.Date.AddDays(1);

            var q = string.IsNullOrWhiteSpace(texto)
                ? ""
                : $"%{texto}%";

            var usuarioLike = string.IsNullOrWhiteSpace(usuario)
                ? ""
                : $"%{usuario}%";

            top = Math.Clamp(top, 1, 100000);

            const string sql = @"
DECLARE @TieneDesde bit = CASE WHEN @Desde IS NULL THEN 0 ELSE 1 END;
DECLARE @TieneHasta bit = CASE WHEN @HastaExclusivo IS NULL THEN 0 ELSE 1 END;
DECLARE @TieneUsuario bit = CASE WHEN NULLIF(@Usuario, '') IS NULL THEN 0 ELSE 1 END;
DECLARE @TieneAccion bit = CASE WHEN NULLIF(@Accion, '') IS NULL THEN 0 ELSE 1 END;
DECLARE @TieneTexto bit = CASE WHEN NULLIF(@Q, '') IS NULL THEN 0 ELSE 1 END;

SELECT COUNT_BIG(1)
FROM dbo.AjusteEtiquetaAuditoria a WITH (NOLOCK)
WHERE
    (@TieneDesde = 0 OR a.FechaHora >= @Desde)
    AND (@TieneHasta = 0 OR a.FechaHora < @HastaExclusivo)
    AND (
        @TieneUsuario = 0
        OR ISNULL(a.UsuarioSolicita, '') LIKE @Usuario
        OR ISNULL(a.UsuarioAutoriza, '') LIKE @Usuario
    )
    AND (@TieneAccion = 0 OR UPPER(ISNULL(a.Accion, '')) = @Accion)
    AND (@EsHistorico IS NULL OR a.EsHistorico = @EsHistorico)
    AND (
        @TieneTexto = 0
        OR ISNULL(a.CodigoEtiqueta, '') LIKE @Q
        OR CONVERT(nvarchar(30), a.ProduccionId) LIKE @Q
        OR ISNULL(a.Motivo, '') LIKE @Q
        OR CONVERT(nvarchar(50), a.OperacionId) LIKE @Q
        OR ISNULL(a.AutorizacionTipo, '') LIKE @Q
    );

SELECT TOP (@Top)
    a.AjusteId,
    a.OperacionId,
    Planta = COALESCE(NULLIF(a.Planta, ''), @Source),
    a.ProduccionId,
    a.CodigoEtiqueta,
    a.Accion,
    a.FechaProduccion,
    a.EsHistorico,
    a.AutorizacionTipo,
    a.UsuarioSolicita,
    a.UsuarioAutoriza,
    a.Motivo,
    a.ProcesoAnterior,
    a.ProcesoNuevo,
    a.EstatusAnterior,
    a.EstatusNuevo,
    a.PesoAnterior,
    a.PesoNuevo,
    a.DatosAntes,
    a.DatosDespues,
    a.FechaHora
FROM dbo.AjusteEtiquetaAuditoria a WITH (NOLOCK)
WHERE
    (@TieneDesde = 0 OR a.FechaHora >= @Desde)
    AND (@TieneHasta = 0 OR a.FechaHora < @HastaExclusivo)
    AND (
        @TieneUsuario = 0
        OR ISNULL(a.UsuarioSolicita, '') LIKE @Usuario
        OR ISNULL(a.UsuarioAutoriza, '') LIKE @Usuario
    )
    AND (@TieneAccion = 0 OR UPPER(ISNULL(a.Accion, '')) = @Accion)
    AND (@EsHistorico IS NULL OR a.EsHistorico = @EsHistorico)
    AND (
        @TieneTexto = 0
        OR ISNULL(a.CodigoEtiqueta, '') LIKE @Q
        OR CONVERT(nvarchar(30), a.ProduccionId) LIKE @Q
        OR ISNULL(a.Motivo, '') LIKE @Q
        OR CONVERT(nvarchar(50), a.OperacionId) LIKE @Q
        OR ISNULL(a.AutorizacionTipo, '') LIKE @Q
    )
ORDER BY
    a.FechaHora DESC,
    a.AjusteId DESC
OPTION (RECOMPILE);";

            using var multi = await cn.QueryMultipleAsync(
                sql,
                new
                {
                    Source = source,
                    Desde = desdeReal,
                    HastaExclusivo = hastaExclusivo,
                    Usuario = usuarioLike,
                    Accion = accion,
                    Q = q,
                    EsHistorico = esHistorico,
                    Top = top
                },
                commandTimeout: 120);

            resultado.Total = await multi.ReadFirstAsync<long>();
            resultado.Rows = (await multi
                .ReadAsync<AjusteEtiquetaAuditoriaGlobalRowVM>())
                .ToList();

            return resultado;
        }


        [HttpGet("AuditoriaAjustesEtiquetas")]
        [RevisarPermiso("AJUSTE_ETIQUETAS", "LEER")]
        public async Task<IActionResult> AuditoriaAjustesEtiquetas(
            DateTime? desde = null,
            DateTime? hasta = null,
            string planta = "TODOS",
            string usuario = "",
            string accion = "",
            string texto = "",
            string historico = "",
            int top = 2000)
        {
            try
            {
                planta = (planta ?? "TODOS").Trim().ToUpperInvariant();

                bool? esHistorico = (historico ?? "").Trim().ToUpperInvariant() switch
                {
                    "SI" => true,
                    "NO" => false,
                    _ => null
                };

                var fuentes = planta switch
                {
                    "P1" => new[] { "P1" },
                    "TIF" => new[] { "TIF" },
                    _ => new[] { "P1", "TIF" }
                };

                var consultas = await Task.WhenAll(
                    fuentes.Select(source =>
                        ConsultarAuditoriaAjustesFuenteAsync(
                            source,
                            desde,
                            hasta,
                            usuario,
                            accion,
                            texto,
                            esHistorico,
                            top)));

                var rows = consultas
                    .SelectMany(x => x.Rows)
                    .OrderByDescending(x => x.FechaHora)
                    .ThenByDescending(x => x.AjusteId)
                    .Take(Math.Clamp(top, 1, 100000))
                    .ToList();

                var total = consultas.Sum(x => x.Total);

                var usuarios = rows
                    .SelectMany(x => new[]
                    {
                        x.UsuarioSolicita,
                        x.UsuarioAutoriza
                    })
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x)
                    .ToList();

                return Ok(new
                {
                    ok = true,
                    total,
                    mostrados = rows.Count,
                    truncado = rows.Count < total,
                    fuentes = fuentes.Select((x, i) => new
                    {
                        source = x,
                        disponible = consultas[i].Disponible,
                        total = consultas[i].Total
                    }),
                    resumen = new
                    {
                        eliminaciones = rows.Count(x =>
                            string.Equals(
                                x.Accion,
                                "ELIMINAR",
                                StringComparison.OrdinalIgnoreCase)),
                        activaciones = rows.Count(x =>
                            string.Equals(
                                x.Accion,
                                "ACTIVAR",
                                StringComparison.OrdinalIgnoreCase)),
                        historicas = rows.Count(x => x.EsHistorico),
                        usuarios = usuarios.Count
                    },
                    usuarios,
                    data = rows
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error consultando auditoría global de ajustes de etiquetas.");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo consultar la auditoría de ajustes.",
                    error = ex.GetBaseException().Message
                });
            }
        }


        [HttpGet("AuditoriaAjustesEtiquetasExcel")]
        [RevisarPermiso("AJUSTE_ETIQUETAS", "LEER")]
        public async Task<IActionResult> AuditoriaAjustesEtiquetasExcel(
            DateTime? desde = null,
            DateTime? hasta = null,
            string planta = "TODOS",
            string usuario = "",
            string accion = "",
            string texto = "",
            string historico = "")
        {
            try
            {
                planta = (planta ?? "TODOS").Trim().ToUpperInvariant();

                bool? esHistorico = (historico ?? "").Trim().ToUpperInvariant() switch
                {
                    "SI" => true,
                    "NO" => false,
                    _ => null
                };

                var fuentes = planta switch
                {
                    "P1" => new[] { "P1" },
                    "TIF" => new[] { "TIF" },
                    _ => new[] { "P1", "TIF" }
                };

                const int maxExcel = 100000;

                var consultas = await Task.WhenAll(
                    fuentes.Select(source =>
                        ConsultarAuditoriaAjustesFuenteAsync(
                            source,
                            desde,
                            hasta,
                            usuario,
                            accion,
                            texto,
                            esHistorico,
                            maxExcel)));

                var rows = consultas
                    .SelectMany(x => x.Rows)
                    .OrderByDescending(x => x.FechaHora)
                    .ThenByDescending(x => x.AjusteId)
                    .Take(maxExcel)
                    .ToList();

                using var wb = new XLWorkbook();
                var ws = wb.Worksheets.Add("Auditoria");

                var headers = new[]
                {
                    "Fecha hora",
                    "Planta",
                    "Ajuste ID",
                    "Operación ID",
                    "ProduccionId",
                    "Código etiqueta",
                    "Fecha producción",
                    "Acción",
                    "Es histórico",
                    "Tipo autorización",
                    "Usuario solicita",
                    "Usuario autoriza",
                    "Motivo",
                    "Proceso anterior",
                    "Proceso nuevo",
                    "Estatus anterior",
                    "Estatus nuevo",
                    "Peso anterior",
                    "Peso nuevo",
                    "Datos antes (JSON)",
                    "Datos después (JSON)"
                };

                for (var c = 0; c < headers.Length; c++)
                    ws.Cell(1, c + 1).Value = headers[c];

                var r = 2;

                foreach (var row in rows)
                {
                    ws.Cell(r, 1).Value = row.FechaHora;
                    ws.Cell(r, 2).Value = row.Planta;
                    ws.Cell(r, 3).Value = row.AjusteId;
                    ws.Cell(r, 4).Value = row.OperacionId.ToString();
                    ws.Cell(r, 5).Value = row.ProduccionId;
                    ws.Cell(r, 6).Value = row.CodigoEtiqueta;
                    if (row.FechaProduccion.HasValue)
                        ws.Cell(r, 7).Value = row.FechaProduccion.Value;
                    ws.Cell(r, 8).Value = row.Accion;
                    ws.Cell(r, 9).Value = row.EsHistorico ? "SÍ" : "NO";
                    ws.Cell(r, 10).Value = row.AutorizacionTipo;
                    ws.Cell(r, 11).Value = row.UsuarioSolicita;
                    ws.Cell(r, 12).Value = row.UsuarioAutoriza;
                    ws.Cell(r, 13).Value = row.Motivo;
                    if (row.ProcesoAnterior.HasValue)
                        ws.Cell(r, 14).Value = row.ProcesoAnterior.Value;
                    if (row.ProcesoNuevo.HasValue)
                        ws.Cell(r, 15).Value = row.ProcesoNuevo.Value;
                    if (row.EstatusAnterior.HasValue)
                        ws.Cell(r, 16).Value = row.EstatusAnterior.Value;
                    if (row.EstatusNuevo.HasValue)
                        ws.Cell(r, 17).Value = row.EstatusNuevo.Value;
                    if (row.PesoAnterior.HasValue)
                        ws.Cell(r, 18).Value = row.PesoAnterior.Value;
                    if (row.PesoNuevo.HasValue)
                        ws.Cell(r, 19).Value = row.PesoNuevo.Value;
                    ws.Cell(r, 20).Value = row.DatosAntes ?? "";
                    ws.Cell(r, 21).Value = row.DatosDespues ?? "";
                    r++;
                }

                var header = ws.Range(1, 1, 1, headers.Length);
                header.Style.Font.Bold = true;
                header.Style.Font.FontColor = XLColor.White;
                header.Style.Fill.BackgroundColor = XLColor.DarkRed;
                header.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                ws.SheetView.FreezeRows(1);
                ws.RangeUsed()?.SetAutoFilter();

                ws.Column(1).Style.DateFormat.Format = "dd/MM/yyyy HH:mm:ss";
                ws.Column(7).Style.DateFormat.Format = "dd/MM/yyyy HH:mm:ss";
                ws.Columns(18, 19).Style.NumberFormat.Format = "General";

                ws.Columns(1, 19).AdjustToContents();

                ws.Column(6).Width = Math.Min(ws.Column(6).Width, 32);
                ws.Column(10).Width = Math.Min(ws.Column(10).Width, 25);
                ws.Column(11).Width = Math.Min(ws.Column(11).Width, 28);
                ws.Column(12).Width = Math.Min(ws.Column(12).Width, 28);
                ws.Column(13).Width = 50;
                ws.Column(20).Width = 70;
                ws.Column(21).Width = 70;

                ws.Columns(13, 13).Style.Alignment.WrapText = true;
                ws.Columns(20, 21).Style.Alignment.WrapText = true;

                using var ms = new MemoryStream();
                wb.SaveAs(ms);
                ms.Position = 0;

                var fileName =
                    $"Auditoria_Ajustes_Etiquetas_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";

                return File(
                    ms.ToArray(),
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    fileName);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error generando Excel de auditoría de ajustes de etiquetas.");

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "No se pudo generar el Excel de auditoría.",
                    error = ex.GetBaseException().Message
                });
            }
        }


        [HttpPost("AplicarAjusteEtiqueta")]
        [ValidateAntiForgeryToken]
        [RevisarPermiso("AJUSTE_ETIQUETAS", "ESCRIBIR")]
        public async Task<IActionResult> AplicarAjusteEtiqueta([FromBody] AjusteEtiquetaRequestVM req)
        {
            if (req == null)
                return BadRequest(new { ok = false, msg = "Solicitud vacía." });

            req.Source = NormalizeSource(req.Source);
            req.Accion = (req.Accion ?? "").Trim().ToUpperInvariant();
            req.Motivo = (req.Motivo ?? "").Trim();
            req.Confirmacion = (req.Confirmacion ?? "").Trim().ToUpperInvariant();
            req.AutorizacionHistorica = (req.AutorizacionHistorica ?? "").Trim().ToUpperInvariant();

            if (req.ProduccionId <= 0)
                return BadRequest(new { ok = false, msg = "ProduccionId inválido." });

            if (req.Accion != "ELIMINAR" && req.Accion != "ACTIVAR")
                return BadRequest(new { ok = false, msg = "Acción no permitida. Solo se permite ELIMINAR o ACTIVAR." });

            if (req.Motivo.Length < 10)
                return BadRequest(new { ok = false, msg = "Captura un motivo de al menos 10 caracteres." });

            if (req.Accion == "ELIMINAR" && req.Confirmacion != "ELIMINAR")
                return BadRequest(new { ok = false, msg = "Escribe ELIMINAR para confirmar la baja de la etiqueta." });

            if (req.Accion == "ACTIVAR")
            {
                if (req.Confirmacion != "ACTIVAR")
                    return BadRequest(new { ok = false, msg = "Escribe ACTIVAR para confirmar la reactivación." });

                if (!req.PesoNuevo.HasValue || req.PesoNuevo.Value <= 0)
                    return BadRequest(new { ok = false, msg = "Captura el peso neto correcto para activar la etiqueta." });
            }

            var permiso = await ObtenerPermisoAjusteEtiquetasAsync();
            if (!permiso.PuedeEscribir)
                return StatusCode(403, new { ok = false, msg = "No tienes permiso ESCRIBIR para ajustar etiquetas." });

            var cs = GetMeatConnectionString(req.Source);
            if (string.IsNullOrWhiteSpace(cs))
                return StatusCode(500, new { ok = false, msg = $"No existe la cadena Meat para {req.Source}." });

            var dbCommercia = req.Source == "TIF" ? "TIF_CommerciaNet" : "CommerciaNet";
            var operacionId = req.OperacionId == Guid.Empty ? Guid.NewGuid() : req.OperacionId;
            var usuario = (User?.Identity?.Name ?? "SISTEMA").Trim();

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable);

            try
            {
                var auditoriaExiste = await cn.ExecuteScalarAsync<int>(@"
SELECT CASE WHEN OBJECT_ID('dbo.AjusteEtiquetaAuditoria', 'U') IS NULL THEN 0 ELSE 1 END;",
                    transaction: tx,
                    commandTimeout: 30);

                if (auditoriaExiste == 0)
                    throw new InvalidOperationException("Falta ejecutar el SQL de instalación: dbo.AjusteEtiquetaAuditoria no existe.");

                var operacionRepetida = await cn.ExecuteScalarAsync<int>(@"
SELECT CASE WHEN EXISTS
(
    SELECT 1
    FROM dbo.AjusteEtiquetaAuditoria WITH (UPDLOCK, HOLDLOCK)
    WHERE OperacionId = @OperacionId
) THEN 1 ELSE 0 END;",
                    new { OperacionId = operacionId },
                    tx,
                    commandTimeout: 30);

                if (operacionRepetida == 1)
                {
                    await tx.RollbackAsync();
                    return Conflict(new { ok = false, msg = "Esta operación ya fue procesada. Actualiza la pantalla." });
                }

                var actual = await cn.QueryFirstOrDefaultAsync<AjusteEtiquetaProduccionVM>($@"
SELECT TOP (1)
    p.ProduccionId,
    CONVERT(nvarchar(200), ISNULL(p.CodigoEtiqueta, '')) AS CodigoEtiqueta,
    p.FechaProduccion,
    TRY_CONVERT(date, p.FechaProduccion) AS FechaProduccionDia,
    CONVERT(nvarchar(100), ISNULL(p.Articulo, '')) AS Articulo,
    CONVERT(nvarchar(100), ISNULL(p.Almacen, '')) AS Almacen,
    CONVERT(nvarchar(250), ISNULL(alm.Nombre, '')) AS AlmacenNombre,
    CONVERT(nvarchar(250), ISNULL(alm.Colonia, '')) AS AlmacenColonia,
    CONVERT(bit,
        CASE
            WHEN UPPER(ISNULL(alm.Colonia, '')) LIKE '%VENTA%'
              OR UPPER(LTRIM(RTRIM(CONVERT(nvarchar(100), alm.AlmacenId))))
                 IN ('TIFCA1','TIFCA2','TIFCA3','TIFCA4','TIFCA5','TIFCA6','MTR')
                THEN 1
            ELSE 0
        END
    ) AS EliminacionBloqueadaAlmacen,
    p.LoteId,
    CONVERT(int, ISNULL(p.Estatus, 0)) AS Estatus,
    CONVERT(decimal(18,3), ISNULL(p.PesoNeto, 0)) AS PesoNeto,
    CONVERT(int, p.UltimoProcesoId) AS UltimoProcesoId,
    CONVERT(date, GETDATE()) AS FechaServidor
FROM dbo.Produccion p WITH (UPDLOCK, HOLDLOCK)
LEFT JOIN {dbCommercia}.dbo.Almacen alm
    ON alm.AlmacenId = p.Almacen
WHERE p.ProduccionId = @ProduccionId;",
                    new { req.ProduccionId },
                    tx,
                    commandTimeout: 60);

                if (actual == null)
                    throw new KeyNotFoundException("No se encontró el ProduccionId solicitado.");

                // Validación definitiva de fecha dentro de la transacción.
                // La fecha del navegador nunca se utiliza para autorizar el movimiento.
                var esHoy = actual.FechaProduccionDia.HasValue
                            && actual.FechaProduccionDia.Value.Date == actual.FechaServidor.Date;
                var esHistorico = !esHoy;

                int procesoLog;
                int estatusNuevo;
                decimal pesoNuevo;
                int? procesoProduccionNuevo;
                int estatusLog;
                decimal pesoLog;
                string autorizacionTipo;
                string? usuarioAutoriza;

                if (req.Accion == "ELIMINAR")
                {
                    if (actual.Estatus != 1)
                        throw new InvalidOperationException("La etiqueta ya está inactiva. Para recuperarla utiliza Activar etiqueta.");

                    if (actual.EliminacionBloqueadaAlmacen)
                    {
                        await tx.RollbackAsync();
                        return Conflict(new
                        {
                            ok = false,
                            eliminacionBloqueadaAlmacen = true,
                            almacen = actual.Almacen,
                            almacenNombre = actual.AlmacenNombre,
                            colonia = actual.AlmacenColonia,
                            msg = $"No se permite eliminar la etiqueta porque está en el almacén protegido {actual.Almacen} - {actual.AlmacenNombre}. Revisa el almacén donde se encuentra la etiqueta."
                        });
                    }

                    if (esHistorico)
                    {
                        if (!permiso.PuedeEliminar)
                        {
                            await tx.RollbackAsync();
                            return StatusCode(403, new
                            {
                                ok = false,
                                requiereAutorizacion = true,
                                msg = $"No se puede eliminar. FechaProduccion={actual.FechaProduccionDia:yyyy-MM-dd}; FechaServidor={actual.FechaServidor:yyyy-MM-dd}. Requiere permiso ELIMINAR."
                            });
                        }

                        if (req.AutorizacionHistorica != "AUTORIZAR")
                        {
                            await tx.RollbackAsync();
                            return BadRequest(new
                            {
                                ok = false,
                                requiereAutorizacion = true,
                                msg = $"La etiqueta no es de hoy. FechaProduccion={actual.FechaProduccionDia:yyyy-MM-dd}; FechaServidor={actual.FechaServidor:yyyy-MM-dd}. Escribe AUTORIZAR para continuar."
                            });
                        }
                    }

                    procesoLog = AJUSTE_ETIQUETA_PROCESO_ELIMINACION;
                    procesoProduccionNuevo = AJUSTE_ETIQUETA_PROCESO_ELIMINACION;
                    estatusNuevo = 0;
                    pesoNuevo = AJUSTE_ETIQUETA_PESO_ELIMINACION;

                    // ProduccionLog conserva el estado y peso que tenía la etiqueta antes
                    // de la eliminación, siguiendo el ejemplo operativo proporcionado.
                    estatusLog = actual.Estatus;
                    pesoLog = actual.PesoNeto;
                    autorizacionTipo = esHistorico ? "PERMISO_ELIMINAR_HISTORICO" : "MISMO_DIA";
                    usuarioAutoriza = esHistorico ? usuario : null;
                }
                else
                {
                    if (actual.Estatus != 0)
                        throw new InvalidOperationException("La etiqueta ya está activa. No requiere reactivación.");

                    if (EsProcesoBloqueadoParaActivacion(actual.UltimoProcesoId))
                    {
                        var nombreProcesoBloqueado =
                            ObtenerNombreProcesoBloqueadoActivacion(actual.UltimoProcesoId);

                        await tx.RollbackAsync();

                        return Conflict(new
                        {
                            ok = false,
                            activacionBloqueadaProceso = true,
                            procesoId = actual.UltimoProcesoId,
                            proceso = nombreProcesoBloqueado,
                            msg =
                                $"No se permite activar la etiqueta porque está en el ProcesoId " +
                                $"{actual.UltimoProcesoId} - {nombreProcesoBloqueado}. " +
                                "Los procesos 14, 16, 17 y 37 están protegidos contra reactivación."
                        });
                    }

                    if (!permiso.PuedeEliminar)
                    {
                        await tx.RollbackAsync();
                        return StatusCode(403, new
                        {
                            ok = false,
                            msg = "Activar una etiqueta requiere permisos ESCRIBIR + ELIMINAR."
                        });
                    }

                    procesoLog = AJUSTE_ETIQUETA_PROCESO_ACTIVACION;
                    procesoProduccionNuevo = AJUSTE_ETIQUETA_PROCESO_ACTIVACION;
                    estatusNuevo = 1;
                    pesoNuevo = decimal.Round(req.PesoNuevo!.Value, 2, MidpointRounding.AwayFromZero);
                    estatusLog = 1;
                    pesoLog = pesoNuevo;
                    autorizacionTipo = "PERMISO_ELIMINAR_ACTIVACION";
                    usuarioAutoriza = usuario;
                }

                int filas;
                if (req.Accion == "ELIMINAR")
                {
                    var autorizaHistorico = esHistorico
                                            && permiso.PuedeEliminar
                                            && req.AutorizacionHistorica == "AUTORIZAR";

                    filas = await cn.ExecuteAsync($@"
UPDATE p
SET
    p.Estatus = 0,
    p.UltimoProcesoId = @ProcesoNuevo,
    p.PesoNeto = @PesoNuevo
FROM dbo.Produccion p
WHERE p.ProduccionId = @ProduccionId
  AND p.Estatus = 1
  AND
  (
      TRY_CONVERT(date, p.FechaProduccion) = CONVERT(date, GETDATE())
      OR @AutorizaHistorico = 1
  )
  AND NOT EXISTS
  (
      SELECT 1
      FROM {dbCommercia}.dbo.Almacen alm
      WHERE alm.AlmacenId = p.Almacen
        AND
        (
            UPPER(ISNULL(alm.Colonia, '')) LIKE '%VENTA%'
            OR UPPER(LTRIM(RTRIM(CONVERT(nvarchar(100), alm.AlmacenId))))
               IN ('TIFCA1','TIFCA2','TIFCA3','TIFCA4','TIFCA5','TIFCA6','MTR')
        )
  );",
                        new
                        {
                            ProduccionId = actual.ProduccionId,
                            ProcesoNuevo = AJUSTE_ETIQUETA_PROCESO_ELIMINACION,
                            PesoNuevo = AJUSTE_ETIQUETA_PESO_ELIMINACION,
                            AutorizaHistorico = autorizaHistorico
                        },
                        tx,
                        commandTimeout: 60);
                }
                else
                {
                    filas = await cn.ExecuteAsync(@"
UPDATE dbo.Produccion
SET
    Estatus = 1,
    UltimoProcesoId = @ProcesoNuevo,
    PesoNeto = @PesoNuevo
WHERE ProduccionId = @ProduccionId
  AND Estatus = 0
  AND
  (
      UltimoProcesoId IS NULL
      OR UltimoProcesoId NOT IN (14, 16, 17, 37)
  );",
                        new
                        {
                            ProduccionId = actual.ProduccionId,
                            ProcesoNuevo = AJUSTE_ETIQUETA_PROCESO_ACTIVACION,
                            PesoNuevo = pesoNuevo
                        },
                        tx,
                        commandTimeout: 60);
                }

                if (filas != 1)
                {
                    if (req.Accion == "ELIMINAR")
                        throw new DBConcurrencyException("No se realizó la eliminación. La etiqueta cambió, la fecha no fue autorizada o el almacén está protegido. Actualiza y vuelve a consultar.");

                    throw new DBConcurrencyException(
                        "No se realizó la activación. La etiqueta cambió o actualmente pertenece a un proceso protegido (14, 16, 17 o 37). Actualiza y vuelve a consultar.");
                }

                var accionTexto = req.Accion == "ELIMINAR" ? "ELIMINACIÓN" : "ACTIVACIÓN";
                var motivoLog = $"{accionTexto} EN SIGO | {req.Motivo} | Usuario: {usuario}";

                await InsertarProduccionLogAjusteAsync(
                    cn,
                    tx,
                    actual,
                    procesoLog,
                    estatusLog,
                    pesoLog,
                    motivoLog,
                    usuario,
                    AJUSTE_ETIQUETA_DEVICE_ID);

                var despues = new
                {
                    actual.ProduccionId,
                    actual.CodigoEtiqueta,
                    actual.FechaProduccion,
                    actual.Articulo,
                    actual.Almacen,
                    actual.LoteId,
                    Estatus = estatusNuevo,
                    PesoNeto = pesoNuevo,
                    UltimoProcesoId = procesoProduccionNuevo,
                    ProcesoProduccionModificado = true,
                    ProcesoProduccionLog = procesoLog,
                    DeviceId = AJUSTE_ETIQUETA_DEVICE_ID
                };

                var antesJson = JsonSerializer.Serialize(new
                {
                    actual.ProduccionId,
                    actual.CodigoEtiqueta,
                    actual.FechaProduccion,
                    actual.Articulo,
                    actual.Almacen,
                    actual.LoteId,
                    actual.Estatus,
                    actual.PesoNeto,
                    actual.UltimoProcesoId
                });

                var despuesJson = JsonSerializer.Serialize(despues);

                await cn.ExecuteAsync(@"
INSERT INTO dbo.AjusteEtiquetaAuditoria
(
    OperacionId,
    Planta,
    ProduccionId,
    CodigoEtiqueta,
    Accion,
    FechaProduccion,
    EsHistorico,
    AutorizacionTipo,
    UsuarioSolicita,
    UsuarioAutoriza,
    Motivo,
    ProcesoAnterior,
    ProcesoNuevo,
    EstatusAnterior,
    EstatusNuevo,
    PesoAnterior,
    PesoNuevo,
    DatosAntes,
    DatosDespues,
    FechaHora
)
VALUES
(
    @OperacionId,
    @Planta,
    @ProduccionId,
    @CodigoEtiqueta,
    @Accion,
    @FechaProduccion,
    @EsHistorico,
    @AutorizacionTipo,
    @UsuarioSolicita,
    @UsuarioAutoriza,
    @Motivo,
    @ProcesoAnterior,
    @ProcesoNuevo,
    @EstatusAnterior,
    @EstatusNuevo,
    @PesoAnterior,
    @PesoNuevo,
    @DatosAntes,
    @DatosDespues,
    SYSDATETIME()
);",
                    new
                    {
                        OperacionId = operacionId,
                        Planta = req.Source,
                        actual.ProduccionId,
                        actual.CodigoEtiqueta,
                        Accion = req.Accion,
                        actual.FechaProduccion,
                        EsHistorico = esHistorico,
                        AutorizacionTipo = autorizacionTipo,
                        UsuarioSolicita = usuario,
                        UsuarioAutoriza = usuarioAutoriza,
                        Motivo = req.Motivo,
                        ProcesoAnterior = actual.UltimoProcesoId,
                        ProcesoNuevo = procesoProduccionNuevo,
                        EstatusAnterior = actual.Estatus,
                        EstatusNuevo = estatusNuevo,
                        PesoAnterior = actual.PesoNeto,
                        PesoNuevo = pesoNuevo,
                        DatosAntes = antesJson,
                        DatosDespues = despuesJson
                    },
                    tx,
                    commandTimeout: 60);

                await tx.CommitAsync();

                _logger.LogWarning(
                    "Ajuste de etiqueta aplicado. Operacion={OperacionId} Source={Source} ProduccionId={ProduccionId} Accion={Accion} Usuario={Usuario} EsHoy={EsHoy} Historico={Historico}",
                    operacionId,
                    req.Source,
                    actual.ProduccionId,
                    req.Accion,
                    usuario,
                    esHoy,
                    esHistorico);

                return Ok(new
                {
                    ok = true,
                    operacionId,
                    source = req.Source,
                    produccionId = actual.ProduccionId,
                    codigoEtiqueta = actual.CodigoEtiqueta,
                    accion = req.Accion,
                    esHoy,
                    esHistorico,
                    fechaProduccion = actual.FechaProduccionDia,
                    fechaServidor = actual.FechaServidor,
                    autorizacion = autorizacionTipo,
                    msg = req.Accion == "ELIMINAR"
                        ? "Etiqueta eliminada correctamente. Se actualizó Produccion y se guardó ProduccionLog."
                        : "Etiqueta activada correctamente con el peso indicado. ProduccionLog se guardó con ProcesoId 20 y DeviceId Sistema SIGO."
                });
            }
            catch (Exception ex)
            {
                try { await tx.RollbackAsync(); } catch { }

                _logger.LogError(
                    ex,
                    "Error al aplicar ajuste de etiqueta. Source={Source} ProduccionId={ProduccionId} Accion={Accion}",
                    req.Source,
                    req.ProduccionId,
                    req.Accion);

                var status = ex is KeyNotFoundException ? 404
                           : ex is InvalidOperationException ? 400
                           : 500;

                return StatusCode(status, new
                {
                    ok = false,
                    msg = "No se pudo aplicar el ajuste. No se guardó ningún cambio.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        private async Task<AjusteEtiquetaPermisoVM> ObtenerPermisoAjusteEtiquetasAsync()
        {
            var login = (User?.Identity?.Name ?? "").Trim();

            // Delegado en el resolver unico: el permiso del usuario sobrescribe al perfil.
            var (puedeLeer, puedeEscribir, puedeEliminar) =
                await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, login, "AJUSTE_ETIQUETAS");

            return new AjusteEtiquetaPermisoVM
            {
                PuedeLeer = puedeLeer,
                PuedeEscribir = puedeEscribir,
                PuedeEliminar = puedeEliminar
            };
        }

        private static string AjusteEtiquetaSqlIdentifier(string name)
        {
            return $"[{(name ?? "").Replace("]", "]]")}]";
        }

        private static string? AjusteEtiquetaBuscarColumna(
            IEnumerable<AjusteEtiquetaLogColumnVM> columnas,
            params string[] candidatas)
        {
            var set = columnas.ToDictionary(x => x.Name, x => x, StringComparer.OrdinalIgnoreCase);
            return candidatas.FirstOrDefault(set.ContainsKey);
        }

        private async Task<string> ObtenerNombreProcesoAjusteAsync(SqlConnection cn, int? procesoId)
        {
            if (!procesoId.HasValue)
                return "SIN PROCESO";

            var columnas = (await cn.QueryAsync<string>(@"
SELECT c.name
FROM sys.columns c
WHERE c.object_id = OBJECT_ID('dbo.Proceso');", commandTimeout: 30)).ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (!columnas.Contains("ProcesoId"))
                return $"Proceso {procesoId.Value}";

            var nombreColumna = new[] { "Nombre", "Descripcion", "Proceso", "Clave" }
                .FirstOrDefault(columnas.Contains);

            if (nombreColumna == null)
                return $"Proceso {procesoId.Value}";

            var sql = $@"
SELECT TOP (1) CONVERT(nvarchar(250), {AjusteEtiquetaSqlIdentifier(nombreColumna)})
FROM dbo.Proceso WITH (NOLOCK)
WHERE ProcesoId = @ProcesoId;";

            return await cn.ExecuteScalarAsync<string>(sql, new { ProcesoId = procesoId.Value }, commandTimeout: 30)
                   ?? $"Proceso {procesoId.Value}";
        }

        private async Task<List<dynamic>> ConsultarProduccionLogAjusteAsync(SqlConnection cn, int produccionId)
        {
            var columnas = (await cn.QueryAsync<AjusteEtiquetaLogColumnVM>(@"
SELECT
    c.name AS Name,
    CONVERT(bit, c.is_identity) AS IsIdentity,
    CONVERT(bit, c.is_nullable) AS IsNullable,
    CONVERT(bit, CASE WHEN dc.object_id IS NULL THEN 0 ELSE 1 END) AS HasDefault,
    CONVERT(bit, c.is_computed) AS IsComputed,
    t.name AS TypeName
FROM sys.columns c
INNER JOIN sys.types t ON t.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
WHERE c.object_id = OBJECT_ID('dbo.ProduccionLog');", commandTimeout: 30)).ToList();

            if (columnas.Count == 0)
                return new List<dynamic>();

            string Expr(string alias, params string[] candidatas)
            {
                var col = AjusteEtiquetaBuscarColumna(columnas, candidatas);
                return col == null
                    ? $"NULL AS {AjusteEtiquetaSqlIdentifier(alias)}"
                    : $"{AjusteEtiquetaSqlIdentifier(col)} AS {AjusteEtiquetaSqlIdentifier(alias)}";
            }

            var idCol = AjusteEtiquetaBuscarColumna(columnas, "ProduccionLogId", "Id");
            var fechaCol = AjusteEtiquetaBuscarColumna(columnas, "FechaHora", "FechaRegistro", "FechaCreacion", "Fecha");

            var orderBy = string.Join(", ", new[]
            {
                fechaCol == null ? null : $"{AjusteEtiquetaSqlIdentifier(fechaCol)} DESC",
                idCol == null ? null : $"{AjusteEtiquetaSqlIdentifier(idCol)} DESC"
            }.Where(x => !string.IsNullOrWhiteSpace(x)));

            if (string.IsNullOrWhiteSpace(orderBy))
                orderBy = "(SELECT 0)";

            var sql = $@"
SELECT TOP (100)
    {Expr("ProduccionLogId", "ProduccionLogId", "Id")},
    {Expr("ProduccionId", "ProduccionId")},
    {Expr("ProcesoId", "ProcesoId", "UltimoProcesoId")},
    {Expr("CodigoEtiqueta", "CodigoEtiqueta")},
    {Expr("Almacen", "Almacen")},
    {Expr("Articulo", "Articulo", "Sku")},
    {Expr("Estatus", "Estatus")},
    {Expr("PesoNeto", "PesoNeto", "Peso")},
    {Expr("Usuario", "Usuario", "UsuarioNombre", "UsuarioId")},
    {Expr("DeviceId", "DeviceId")},
    {Expr("Motivo", "Observacion", "Observaciones", "Comentario", "Comentarios", "Motivo", "Descripcion")},
    {Expr("FechaHora", "FechaHora", "FechaRegistro", "FechaCreacion", "Fecha")}
FROM dbo.ProduccionLog WITH (NOLOCK)
WHERE ProduccionId = @ProduccionId
ORDER BY {orderBy};";

            return (await cn.QueryAsync(sql, new { ProduccionId = produccionId }, commandTimeout: 60)).ToList();
        }

        private async Task InsertarProduccionLogAjusteAsync(
            SqlConnection cn,
            SqlTransaction tx,
            AjusteEtiquetaProduccionVM actual,
            int procesoNuevo,
            int estatusNuevo,
            decimal pesoNuevo,
            string motivo,
            string usuario,
            string deviceId)
        {
            var columnas = (await cn.QueryAsync<AjusteEtiquetaLogColumnVM>(@"
SELECT
    c.name AS Name,
    CONVERT(bit, c.is_identity) AS IsIdentity,
    CONVERT(bit, c.is_nullable) AS IsNullable,
    CONVERT(bit, CASE WHEN dc.object_id IS NULL THEN 0 ELSE 1 END) AS HasDefault,
    CONVERT(bit, c.is_computed) AS IsComputed,
    t.name AS TypeName
FROM sys.columns c
INNER JOIN sys.types t ON t.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
WHERE c.object_id = OBJECT_ID('dbo.ProduccionLog');",
                transaction: tx,
                commandTimeout: 30)).ToList();

            if (columnas.Count == 0)
                throw new InvalidOperationException("No existe dbo.ProduccionLog en la base Meat seleccionada.");

            var porNombre = columnas.ToDictionary(x => x.Name, x => x, StringComparer.OrdinalIgnoreCase);
            var insertCols = new List<string>();
            var insertVals = new List<string>();
            var parametros = new DynamicParameters();

            void Add(string? col, string parametro, object? value)
            {
                if (string.IsNullOrWhiteSpace(col) || insertCols.Contains(col, StringComparer.OrdinalIgnoreCase))
                    return;

                insertCols.Add(col);
                insertVals.Add(parametro);
                parametros.Add(parametro, value);
            }

            var logIdCol = AjusteEtiquetaBuscarColumna(columnas, "ProduccionLogId", "Id");
            if (logIdCol != null && porNombre.TryGetValue(logIdCol, out var logIdMeta) && !logIdMeta.IsIdentity)
            {
                var nextId = await cn.ExecuteScalarAsync<long>($@"
SELECT ISNULL(MAX(CONVERT(bigint, {AjusteEtiquetaSqlIdentifier(logIdCol)})), 0) + 1
FROM dbo.ProduccionLog WITH (TABLOCKX, HOLDLOCK);",
                    transaction: tx,
                    commandTimeout: 60);

                Add(logIdCol, "@ProduccionLogId", nextId);
            }

            var procesoIdCol = AjusteEtiquetaBuscarColumna(columnas, "ProcesoId", "UltimoProcesoId");
            var deviceIdCol = AjusteEtiquetaBuscarColumna(columnas, "DeviceId");

            if (procesoIdCol == null)
                throw new InvalidOperationException("ProduccionLog no contiene ProcesoId/UltimoProcesoId.");

            if (deviceIdCol == null)
                throw new InvalidOperationException("ProduccionLog no contiene la columna DeviceId requerida para registrar Sistema SIGO.");

            Add(AjusteEtiquetaBuscarColumna(columnas, "ProduccionId"), "@ProduccionId", actual.ProduccionId);
            Add(procesoIdCol, "@ProcesoId", procesoNuevo);
            Add(AjusteEtiquetaBuscarColumna(columnas, "CodigoEtiqueta"), "@CodigoEtiqueta", actual.CodigoEtiqueta);
            Add(AjusteEtiquetaBuscarColumna(columnas, "Almacen"), "@Almacen", actual.Almacen);
            Add(AjusteEtiquetaBuscarColumna(columnas, "Articulo", "Sku"), "@Articulo", actual.Articulo);
            Add(AjusteEtiquetaBuscarColumna(columnas, "Estatus"), "@Estatus", estatusNuevo);
            Add(AjusteEtiquetaBuscarColumna(columnas, "PesoNeto", "Peso"), "@PesoNeto", pesoNuevo);

            var usuarioMeatIdRaw = _configuration["AjusteEtiquetas:UsuarioMeatId"];
            var usuarioMeatId = int.TryParse(usuarioMeatIdRaw, out var usuarioIdCfg) ? usuarioIdCfg : 1000;

            Add(AjusteEtiquetaBuscarColumna(columnas, "UsuarioId"), "@UsuarioId", usuarioMeatId);
            Add(AjusteEtiquetaBuscarColumna(columnas, "Usuario", "UsuarioNombre"), "@Usuario", usuario);
            Add(deviceIdCol, "@DeviceId", deviceId);
            Add(AjusteEtiquetaBuscarColumna(columnas, "Observacion", "Observaciones", "Comentario", "Comentarios", "Motivo", "Descripcion"), "@Motivo", motivo);

            foreach (var fecha in new[]
            {
                "FechaHora", "FechaRegistro", "FechaCreacion", "FechaActualizacion", "FechaModificacion", "FechaSistema", "Fecha"
            })
            {
                if (porNombre.ContainsKey(fecha))
                    Add(fecha, $"@{fecha}", DateTime.Now);
            }

            var columnasIncluidas = insertCols.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var faltantes = columnas
                .Where(x => !x.IsIdentity && !x.IsComputed && !x.IsNullable && !x.HasDefault)
                .Where(x => !columnasIncluidas.Contains(x.Name))
                .Where(x => !string.Equals(x.TypeName, "timestamp", StringComparison.OrdinalIgnoreCase)
                         && !string.Equals(x.TypeName, "rowversion", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Name)
                .ToList();

            if (faltantes.Count > 0)
            {
                throw new InvalidOperationException(
                    "ProduccionLog contiene columnas obligatorias sin mapeo: " + string.Join(", ", faltantes) +
                    ". Ajusta el mapeo antes de permitir modificaciones.");
            }

            if (!columnasIncluidas.Contains("ProduccionId") || !columnasIncluidas.Contains("CodigoEtiqueta"))
                throw new InvalidOperationException("ProduccionLog no contiene las columnas mínimas ProduccionId y CodigoEtiqueta.");

            var sql = $@"
INSERT INTO dbo.ProduccionLog
(
    {string.Join(",\n    ", insertCols.Select(AjusteEtiquetaSqlIdentifier))}
)
VALUES
(
    {string.Join(",\n    ", insertVals)}
);";

            await cn.ExecuteAsync(sql, parametros, tx, commandTimeout: 60);
        }





        // =======================================================
        // CIERRE DE LOTES / COSTEO CONTROLADO
        // =======================================================

        private sealed class CierreLotePermisoVM
        {
            public bool PuedeLeer { get; set; }
            public bool PuedeEscribir { get; set; }
            public bool PuedeEliminar { get; set; }
        }


        // =======================================================
        // APERTURA CONTROLADA DE LOTES CERRADOS
        // EstatusId 3 (cerrado) -> EstatusId 1 (abierto)
        // =======================================================

        public sealed class CierreLoteConfigBloqueosRequestVM
        {
            public string Source { get; set; } = "TIF";
            public int TipoLoteId { get; set; }
            public bool RequiereEntradasLogistica { get; set; }
            public bool ValidarCompatibilidad { get; set; }
            public decimal VariacionAdvertenciaPct { get; set; }
            public decimal VariacionBloqueoPct { get; set; }
            public int AprobacionesRequeridas { get; set; } = 1;
            public bool ValidarPesoEntrada { get; set; }
            public decimal PesoMinimoEntrada { get; set; }
            public bool ValidarPesoSalida { get; set; }
            public decimal PesoMinimoSalida { get; set; }
            public bool ValidarRelacionSalidaEntrada { get; set; }
            public decimal RelacionMaximaSalidaEntrada { get; set; }
            public bool BloquearEntradaDuplicada { get; set; }
            public bool BloquearEntradaCompartida { get; set; }
        }


        private sealed class CierreLoteGridReglasVM
        {
            public int TipoLoteId { get; set; }
            public bool ValidarPesoEntrada { get; set; }
            public decimal PesoMinimoEntrada { get; set; }
            public bool ValidarPesoSalida { get; set; }
            public decimal PesoMinimoSalida { get; set; }
            public bool ValidarRelacionSalidaEntrada { get; set; }
            public decimal RelacionMaximaSalidaEntrada { get; set; }
        }


        public sealed class CierreLoteAperturaSolicitudRequestVM
        {
            public string Source { get; set; } = "TIF";
            public int LoteId { get; set; }
            public string Motivo { get; set; } = "";
        }

        public sealed class CierreLoteAperturaDecisionRequestVM
        {
            public string Source { get; set; } = "TIF";
            public long SolicitudId { get; set; }
            public string Motivo { get; set; } = "";
        }

        private sealed class CierreLoteAperturaSolicitudDbRow
        {
            public long SolicitudId { get; set; }
            public string Source { get; set; } = "";
            public int LoteId { get; set; }
            public string LoteNombre { get; set; } = "";
            public int? TipoLoteId { get; set; }
            public int EstatusAnterior { get; set; }
            public int EstatusSolicitado { get; set; }
            public string MotivoSolicitud { get; set; } = "";
            public string UsuarioSolicita { get; set; } = "";
            public DateTime FechaSolicitud { get; set; }
            public string Estado { get; set; } = "";
            public string UsuarioDecision { get; set; } = "";
            public DateTime? FechaDecision { get; set; }
            public string MotivoDecision { get; set; } = "";
        }

        [HttpGet("CierreLotes")]
        [RevisarPermiso("CIERRE_LOTES", "LEER")]
        public IActionResult CierreLotes(string source = "TIF")
        {
            ViewBag.Source = NormalizeSource(source);
            return View("~/Views/ProcesosCG/CierreLotes.cshtml");
        }

        [HttpGet("CierreLotePermisos")]
        [RevisarPermiso("CIERRE_LOTES", "LEER")]
        public async Task<IActionResult> CierreLotePermisos(string source = "TIF")
        {
            source = NormalizeSource(source);

            var permisoModulo =
                await ObtenerPermisoCierreLotesAsync();

            var permisosTipo =
                await ObtenerPermisosTiposLoteUsuarioAsync(source);

            return Ok(new
            {
                ok = true,

                // Permiso general existente del módulo.
                puedeLeer = permisoModulo.PuedeLeer,
                puedeEscribir = permisoModulo.PuedeEscribir,
                puedeAutorizar = permisoModulo.PuedeEliminar,

                // Resumen de la nueva matriz por Perfil + Planta + TipoLote.
                puedeConsultarTipos =
                    permisoModulo.PuedeLeer &&
                    permisosTipo.Any(x => x.PuedeConsultar),

                puedeCerrarTipos =
                    permisoModulo.PuedeEscribir &&
                    permisosTipo.Any(x => x.PuedeCerrar),

                puedeAutorizarTipos =
                    permisoModulo.PuedeEliminar &&
                    permisosTipo.Any(x => x.PuedeAutorizar),

                puedeReabrirTipos =
                    permisoModulo.PuedeEscribir &&
                    permisosTipo.Any(x => x.PuedeReabrir),

                source,

                regla =
                    "El permiso general CIERRE_LOTES sigue vigente y además se valida " +
                    "Perfil + Planta + TipoLote para Consultar, Cerrar, Autorizar y Reabrir."
            });
        }

        [HttpGet("CierreLotesBuscar")]
        [RevisarPermiso("CIERRE_LOTES", "LEER")]
        public async Task<IActionResult> CierreLotesBuscar(
            [FromServices] ICierreLotesService cierre,
            string source = "TIF",
            DateTime? desde = null,
            DateTime? hasta = null,
            string estado = "ABIERTOS")
        {
            try
            {
                source = NormalizeSource(source);
                var d1 = (desde ?? DateTime.Today).Date;
                var d2 = (hasta ?? DateTime.Today).Date;

                var rows =
                    await cierre.ListarLotesAsync(
                        source,
                        d1,
                        d2,
                        estado
                    );

                // ====================================================
                // SEGURIDAD POR PERFIL + PLANTA + TIPO DE LOTE
                // El usuario sólo ve tipos con PuedeConsultar = 1.
                // ====================================================
                var permisoModulo =
                    await ObtenerPermisoCierreLotesAsync();

                var permisosTipo =
                    await ObtenerPermisosTiposLoteUsuarioAsync(source);

                var tiposConsultables =
                    permisosTipo
                        .Where(x => x.PuedeConsultar)
                        .Select(x => x.TipoLoteId)
                        .ToHashSet();

                if (!permisoModulo.PuedeLeer ||
                    tiposConsultables.Count == 0)
                {
                    rows = rows
                        .Where(_ => false)
                        .ToList();
                }
                else
                {
                    rows = rows
                        .Where(x =>
                            tiposConsultables.Contains(x.TipoLoteId)
                        )
                        .ToList();
                }

                var permisosPorTipo =
                    permisosTipo
                        .GroupBy(x => x.TipoLoteId)
                        .ToDictionary(
                            g => g.Key,
                            g => g.First()
                        );

                // ====================================================
                // PLANTA 1:
                // TipoLoteId = 11 NO pertenece al flujo de cierre
                // mostrado en esta pantalla, por lo que no debe salir
                // ni afectar conteos/KPIs.
                //
                // TIF no cambia.
                // ====================================================
                if (string.Equals(
                        source,
                        "P1",
                        StringComparison.OrdinalIgnoreCase))
                {
                    rows =
                        rows
                            .Where(x =>
                                x.TipoLoteId != 11
                            )
                            .ToList();
                }

                // ====================================================
                // ENRIQUECIMIENTO PARA LA VISTA:
                // - mostrar el NOMBRE DEL PROCESO en lugar del TipoLoteId
                // - semáforo usando LOS MISMOS límites configurados para cierre
                // ====================================================
                var configsPorTipo =
                    new Dictionary<int, CierreLoteTipoConfigVM?>();

                foreach (var tipoId in
                    rows
                        .Select(x => x.TipoLoteId)
                        .Distinct())
                {
                    configsPorTipo[tipoId] =
                        await cierre.ObtenerTipoConfigAsync(
                            source,
                            tipoId
                        );
                }

                // ====================================================
                // REGLAS OPERATIVAS PARA EL SEMÁFORO DEL GRID
                // No se fuerza VERDE por estar cerrado: se evalúan los
                // datos del lote con la configuración actual.
                // ====================================================
                var reglasGridPorTipo =
                    new Dictionary<int, CierreLoteGridReglasVM>();

                var csReglasGrid =
                    _configuration.GetConnectionString(
                        source == "TIF"
                            ? "CadenaMeatTIF"
                            : "CadenaMeatP1"
                    );

                if (!string.IsNullOrWhiteSpace(csReglasGrid))
                {
                    await using var cnReglasGrid =
                        new SqlConnection(csReglasGrid);

                    var reglasGrid =
                        (await cnReglasGrid.QueryAsync<CierreLoteGridReglasVM>(
                            @"
SELECT
    TipoLoteId,
    CONVERT(bit, ISNULL(ValidarPesoEntrada,1)) AS ValidarPesoEntrada,
    CONVERT(decimal(18,3), ISNULL(PesoMinimoEntrada,0.010)) AS PesoMinimoEntrada,
    CONVERT(bit, ISNULL(ValidarPesoSalida,1)) AS ValidarPesoSalida,
    CONVERT(decimal(18,3), ISNULL(PesoMinimoSalida,0.010)) AS PesoMinimoSalida,
    CONVERT(bit, ISNULL(ValidarRelacionSalidaEntrada,1)) AS ValidarRelacionSalidaEntrada,
    CONVERT(decimal(18,4), ISNULL(RelacionMaximaSalidaEntrada,2.0000)) AS RelacionMaximaSalidaEntrada
FROM dbo.meat_CierreLoteTipoConfig
WHERE ISNULL(Activo,1)=1;",
                            commandTimeout: 60
                        )).ToList();

                    reglasGridPorTipo =
                        reglasGrid
                            .GroupBy(x => x.TipoLoteId)
                            .ToDictionary(
                                g => g.Key,
                                g => g.First()
                            );
                }

                var rowsVista =
                    rows
                        .Select(x =>
                        {
                            configsPorTipo.TryGetValue(
                                x.TipoLoteId,
                                out var config
                            );

                            var tipoProceso =
                                (config?.TipoProceso ?? "")
                                    .Trim()
                                    .ToUpperInvariant();

                            if (string.IsNullOrWhiteSpace(tipoProceso))
                            {
                                tipoProceso = "SIN CONFIG";
                            }

                            var kgEntrada =
                                Convert.ToDecimal(x.KgEntrada);

                            var kgSalida =
                                Convert.ToDecimal(x.KgSalida);

                            var variacionPct =
                                kgEntrada <= 0
                                    ? 0m
                                    : decimal.Round(
                                        Math.Abs(
                                            kgEntrada - kgSalida
                                        )
                                        / kgEntrada
                                        * 100m,
                                        2
                                    );

                            string cumplimiento;
                            string cumplimientoTexto;

                            reglasGridPorTipo.TryGetValue(
                                x.TipoLoteId,
                                out var reglasGrid
                            );

                            // Un lote cerrado NO se considera verde
                            // automáticamente. Se conserva el estado CERRADO,
                            // pero el semáforo refleja la integridad de sus datos.
                            if (config == null)
                            {
                                cumplimiento = "ROJO";
                                cumplimientoTexto =
                                    "Tipo de lote sin configuración activa de cierre.";
                            }
                            else if (
                                config.RequiereEntradasLogistica &&
                                x.Entradas <= 0)
                            {
                                cumplimiento = "ROJO";
                                cumplimientoTexto =
                                    "El proceso requiere entradas y no existen entradas logísticas.";
                            }
                            else if (x.Salidas <= 0)
                            {
                                cumplimiento = "ROJO";
                                cumplimientoTexto =
                                    "El lote no tiene salidas activas.";
                            }
                            else if (
                                config.RequiereEntradasLogistica &&
                                reglasGrid != null &&
                                reglasGrid.ValidarPesoEntrada &&
                                x.Entradas > 0 &&
                                kgEntrada <= reglasGrid.PesoMinimoEntrada)
                            {
                                cumplimiento = "ROJO";
                                cumplimientoTexto =
                                    $"ENTRADA_KG_INSUFICIENTE: entrada={kgEntrada} kg; mínimo configurado={reglasGrid.PesoMinimoEntrada} kg.";
                            }
                            else if (
                                reglasGrid != null &&
                                reglasGrid.ValidarPesoSalida &&
                                x.Salidas > 0 &&
                                kgSalida <= reglasGrid.PesoMinimoSalida)
                            {
                                cumplimiento = "ROJO";
                                cumplimientoTexto =
                                    $"SALIDA_PESO_INVALIDO: salida={kgSalida} kg; mínimo configurado={reglasGrid.PesoMinimoSalida} kg.";
                            }
                            else if (
                                config.RequiereEntradasLogistica &&
                                reglasGrid != null &&
                                reglasGrid.ValidarRelacionSalidaEntrada &&
                                kgEntrada > reglasGrid.PesoMinimoEntrada &&
                                kgSalida > 0 &&
                                reglasGrid.RelacionMaximaSalidaEntrada > 0 &&
                                (kgSalida / kgEntrada) >=
                                    reglasGrid.RelacionMaximaSalidaEntrada)
                            {
                                var relacionGrid =
                                    kgSalida / kgEntrada;

                                cumplimiento = "ROJO";
                                cumplimientoTexto =
                                    $"SALIDA_DESPROPORCIONADA: relación salida/entrada={relacionGrid:N2}; máximo configurado={reglasGrid.RelacionMaximaSalidaEntrada:N2}.";
                            }
                            else if (
                                config.RequiereEntradasLogistica &&
                                kgEntrada > 0 &&
                                kgSalida > 0 &&
                                config.VariacionBloqueoPct > 0 &&
                                variacionPct >=
                                    config.VariacionBloqueoPct)
                            {
                                cumplimiento = "ROJO";
                                cumplimientoTexto =
                                    $"Variación {variacionPct:N2}% >= límite de bloqueo {config.VariacionBloqueoPct:N2}%.";
                            }
                            else if (
                                config.RequiereEntradasLogistica &&
                                kgEntrada > 0 &&
                                kgSalida > 0 &&
                                config.VariacionAdvertenciaPct > 0 &&
                                variacionPct >=
                                    config.VariacionAdvertenciaPct)
                            {
                                cumplimiento = "AMARILLO";
                                cumplimientoTexto =
                                    $"Variación {variacionPct:N2}% >= límite de advertencia {config.VariacionAdvertenciaPct:N2}%. Requiere revisión/autorización.";
                            }
                            else
                            {
                                cumplimiento = "VERDE";

                                cumplimientoTexto =
                                    config.RequiereEntradasLogistica
                                        ? $"Variación {variacionPct:N2}% dentro de tolerancia."
                                        : "Cumplimiento operativo sin comparación de kg de entrada.";
                            }

                            permisosPorTipo.TryGetValue(
                                x.TipoLoteId,
                                out var permisoTipo
                            );

                            return new
                            {
                                x.LoteId,
                                x.Nombre,
                                x.TipoLoteId,
                                TipoProceso = tipoProceso,

                                PuedeConsultar =
                                    permisoModulo.PuedeLeer &&
                                    (permisoTipo?.PuedeConsultar ?? false),

                                PuedeCerrar =
                                    permisoModulo.PuedeEscribir &&
                                    (permisoTipo?.PuedeCerrar ?? false),

                                PuedeAutorizar =
                                    permisoModulo.PuedeEliminar &&
                                    (permisoTipo?.PuedeAutorizar ?? false),

                                PuedeReabrir =
                                    permisoModulo.PuedeEscribir &&
                                    (permisoTipo?.PuedeReabrir ?? false),
                                x.EstatusId,
                                x.FechaProduccion,
                                x.Entradas,
                                x.KgEntrada,
                                x.Salidas,
                                x.KgSalida,
                                x.DiferenciaKg,
                                x.RendimientoPct,

                                VariacionPct = variacionPct,

                                VariacionAdvertenciaPct =
                                    config?.VariacionAdvertenciaPct ?? 0m,

                                VariacionBloqueoPct =
                                    config?.VariacionBloqueoPct ?? 0m,

                                RequiereEntradasLogistica =
                                    config?.RequiereEntradasLogistica ?? false,

                                Cumplimiento = cumplimiento,
                                CumplimientoTexto = cumplimientoTexto,
                                EsCerrado = x.EstatusId == 3
                            };
                        })
                        .ToList();

                return Ok(
                    new
                    {
                        ok = true,
                        source,
                        desde = d1,
                        hasta = d2,
                        rows = rowsVista
                    }
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error consultando lotes para cierre.");
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }

        [HttpGet("CierreLoteDiagnostico")]
        [RevisarPermiso("CIERRE_LOTES", "LEER")]
        public async Task<IActionResult> CierreLoteDiagnostico(
    [FromServices] ICierreLotesService cierre,
    string source,
    int? loteId)
        {
            try
            {
                source = NormalizeSource(source);

                if (!loteId.HasValue || loteId.Value <= 0)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = $"LoteId inválido o no recibido. Valor recibido: {loteId?.ToString() ?? "NULL"}"
                    });
                }

                var d = await cierre.DiagnosticarAsync(
                    source,
                    loteId.Value,
                    validarCosteo: false
                );

                var permisoModulo =
                    await ObtenerPermisoCierreLotesAsync();

                var permisoTipo =
                    await ObtenerPermisoTipoLoteUsuarioAsync(
                        source,
                        d.TipoLoteId
                    );

                if (!permisoModulo.PuedeLeer ||
                    permisoTipo == null ||
                    !permisoTipo.PuedeConsultar)
                {
                    return StatusCode(403, new
                    {
                        ok = false,
                        msg =
                            "Tu perfil no tiene permiso para consultar este tipo de lote."
                    });
                }

                var auth = d.RequiereAutorizacion
                    ? await cierre.ObtenerAutorizacionEstadoAsync(
                        source,
                        loteId.Value,
                        d.DiagnosticoHash
                    )
                    : new CierreLoteAutorizacionEstadoVM();

                object? cierreRegistrado = null;

                if (d.EstatusId == 3)
                {
                    var csCierre =
                        _configuration.GetConnectionString(
                            source == "TIF"
                                ? "CadenaMeatTIF"
                                : "CadenaMeatP1"
                        );

                    if (!string.IsNullOrWhiteSpace(csCierre))
                    {
                        await using var cnCierre =
                            new SqlConnection(csCierre);

                        cierreRegistrado =
                            await cnCierre.QueryFirstOrDefaultAsync(
                                @"
SELECT TOP (1)
    FechaHora,
    Usuario,
    SolicitudId,
    Detalle
FROM dbo.meat_CierreLoteBitacora
WHERE
    Source = @Source
    AND LoteId = @LoteId
    AND Accion = 'CERRAR_LOTE'
    AND Ok = 1
ORDER BY FechaHora DESC;",
                                new
                                {
                                    Source = source,
                                    LoteId = loteId.Value
                                },
                                commandTimeout: 60
                            );
                    }
                }

                return Ok(new
                {
                    ok = true,
                    diagnostico = d,
                    autorizacion = auth,
                    cierreRegistrado,

                    permisoTipo = new
                    {
                        puedeConsultar =
                            permisoModulo.PuedeLeer &&
                            permisoTipo.PuedeConsultar,

                        puedeCerrar =
                            permisoModulo.PuedeEscribir &&
                            permisoTipo.PuedeCerrar,

                        puedeAutorizar =
                            permisoModulo.PuedeEliminar &&
                            permisoTipo.PuedeAutorizar,

                        puedeReabrir =
                            permisoModulo.PuedeEscribir &&
                            permisoTipo.PuedeReabrir
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error diagnosticando cierre de lote. Source={Source}, LoteId={LoteId}",
                    source,
                    loteId
                );

                return StatusCode(500, new
                {
                    ok = false,
                    msg = ex.GetBaseException().Message
                });
            }
        }

        [HttpPost("CierreLoteSolicitarAutorizacion")]
        [RevisarPermiso("CIERRE_LOTES", "ESCRIBIR")]
        public async Task<IActionResult> CierreLoteSolicitarAutorizacion(
            [FromServices] ICierreLotesService cierre,
            [FromBody] CierreLoteSolicitudRequestVM req)
        {
            try
            {
                req.Source = NormalizeSource(req.Source);
                var usuario = (User?.Identity?.Name ?? "sistema").Trim();
                var diagnostico = await cierre.DiagnosticarAsync(req.Source, req.LoteId, validarCosteo: false);

                var permisoModulo =
                    await ObtenerPermisoCierreLotesAsync();

                var permisoTipo =
                    await ObtenerPermisoTipoLoteUsuarioAsync(
                        req.Source,
                        diagnostico.TipoLoteId
                    );

                if (!permisoModulo.PuedeEscribir ||
                    permisoTipo == null ||
                    !permisoTipo.PuedeCerrar)
                {
                    return StatusCode(403, new
                    {
                        ok = false,
                        msg =
                            "Tu perfil no tiene permiso para cerrar este tipo de lote."
                    });
                }

                var solicitudId = await cierre.CrearSolicitudAsync(
                    req.Source,
                    req.LoteId,
                    usuario,
                    req.Motivo,
                    HttpContext.Connection.RemoteIpAddress?.ToString() ?? "",
                    Request.Headers.UserAgent.ToString(),
                    diagnostico);

                string avisoCorreo = "";
                try
                {
                    await EnviarCorreoSolicitudCierreAsync(solicitudId, diagnostico, usuario, req.Motivo);
                }
                catch (Exception exMail)
                {
                    avisoCorreo = " La solicitud quedó registrada, pero falló el correo: " + exMail.GetBaseException().Message;
                    _logger.LogWarning(exMail, "No se pudo enviar correo de solicitud de cierre. Solicitud={SolicitudId}", solicitudId);
                }

                return Ok(new
                {
                    ok = true,
                    solicitudId,
                    msg = $"Solicitud #{solicitudId} registrada. Queda pendiente de autorización.{avisoCorreo}"
                });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { ok = false, msg = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { ok = false, msg = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error solicitando autorización de cierre.");
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }

        [HttpGet("CierreLotePendientesAutorizacion")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLotePendientesAutorizacion(
            [FromServices] ICierreLotesService cierre,
            string source = "TIF")
        {
            try
            {
                source = NormalizeSource(source);

                var permisoModulo =
                    await ObtenerPermisoCierreLotesAsync();

                var permisosTipo =
                    await ObtenerPermisosTiposLoteUsuarioAsync(source);

                var tiposAutorizables =
                    permisosTipo
                        .Where(x => x.PuedeAutorizar)
                        .Select(x => x.TipoLoteId)
                        .ToHashSet();

                if (!permisoModulo.PuedeEliminar ||
                    tiposAutorizables.Count == 0)
                {
                    return Ok(new
                    {
                        ok = true,
                        source,
                        rows = Array.Empty<object>()
                    });
                }

                var rows =
                    await cierre.ObtenerSolicitudesPendientesAsync(source);

                rows =
                    rows
                        .Where(x =>
                            tiposAutorizables.Contains(x.TipoLoteId)
                        )
                        .ToList();

                return Ok(new { ok = true, source, rows });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }

        [HttpPost("CierreLoteAutorizar")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteAutorizar(
            [FromServices] ICierreLotesService cierre,
            [FromBody] CierreLoteDecisionRequestVM req)
            => await RegistrarDecisionCierreAsync(cierre, req, "APROBAR");

        [HttpPost("CierreLoteRechazar")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteRechazar(
            [FromServices] ICierreLotesService cierre,
            [FromBody] CierreLoteDecisionRequestVM req)
            => await RegistrarDecisionCierreAsync(cierre, req, "RECHAZAR");

        private async Task<IActionResult> RegistrarDecisionCierreAsync(
            ICierreLotesService cierre,
            CierreLoteDecisionRequestVM req,
            string decision)
        {
            try
            {
                req.Source = NormalizeSource(req.Source);
                var usuario = (User?.Identity?.Name ?? "sistema").Trim();

                var permisoModulo =
                    await ObtenerPermisoCierreLotesAsync();

                var solicitudPendiente =
                    (await cierre.ObtenerSolicitudesPendientesAsync(req.Source))
                        .FirstOrDefault(x =>
                            x.SolicitudId == req.SolicitudId
                        );

                if (solicitudPendiente == null)
                {
                    return Conflict(new
                    {
                        ok = false,
                        msg =
                            "La solicitud ya no está pendiente o no existe."
                    });
                }

                var permisoTipo =
                    await ObtenerPermisoTipoLoteUsuarioAsync(
                        req.Source,
                        solicitudPendiente.TipoLoteId
                    );

                if (!permisoModulo.PuedeEliminar ||
                    permisoTipo == null ||
                    !permisoTipo.PuedeAutorizar)
                {
                    return StatusCode(403, new
                    {
                        ok = false,
                        msg =
                            "Tu perfil no tiene permiso para autorizar este tipo de lote."
                    });
                }

                var estado = await cierre.RegistrarDecisionAsync(
                    req.Source,
                    req.SolicitudId,
                    usuario,
                    decision,
                    req.Motivo,
                    HttpContext.Connection.RemoteIpAddress?.ToString() ?? "",
                    Request.Headers.UserAgent.ToString());

                try
                {
                    await EnviarCorreoDecisionCierreAsync(req.Source, req.SolicitudId, usuario, decision, req.Motivo, estado);
                }
                catch (Exception exMail)
                {
                    _logger.LogWarning(exMail, "No se pudo enviar correo de decisión de cierre. Solicitud={SolicitudId}", req.SolicitudId);
                }

                return Ok(new
                {
                    ok = true,
                    decision,
                    estado,
                    msg = decision == "APROBAR"
                        ? $"Autorización registrada por {usuario}. {estado.AprobacionesActuales}/{estado.AprobacionesRequeridas} aprobación(es)."
                        : $"Rechazo registrado por {usuario}. La solicitud queda rechazada."
                });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { ok = false, msg = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { ok = false, msg = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error registrando decisión de cierre.");
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }

        [HttpPost("CierreLoteCerrar")]
        [RevisarPermiso("CIERRE_LOTES", "ESCRIBIR")]
        public async Task<IActionResult> CierreLoteCerrar(
            [FromServices] ICierreLotesService cierre,
            [FromServices] ICosteoRunnerService runner,
            [FromBody] CierreLoteCerrarRequestVM req)
        {
            req.Source = NormalizeSource(req.Source);
            var usuario = (User?.Identity?.Name ?? "sistema").Trim();

            try
            {
                // 1) Diagnóstico operacional inmediatamente antes del costeo.
                var pre = await cierre.DiagnosticarAsync(req.Source, req.LoteId, validarCosteo: false);

                var permisoModulo =
                    await ObtenerPermisoCierreLotesAsync();

                var permisoTipo =
                    await ObtenerPermisoTipoLoteUsuarioAsync(
                        req.Source,
                        pre.TipoLoteId
                    );

                if (!permisoModulo.PuedeEscribir ||
                    permisoTipo == null ||
                    !permisoTipo.PuedeCerrar)
                {
                    return StatusCode(403, new
                    {
                        ok = false,
                        etapa = "PERMISO_TIPO_LOTE",
                        msg =
                            "Tu perfil no tiene permiso para cerrar este tipo de lote."
                    });
                }

                if (pre.TieneBloqueos)
                {
                    return Conflict(new
                    {
                        ok = false,
                        etapa = "VALIDACION",
                        msg = "El lote tiene bloqueos técnicos. No puede costearse/cerrarse hasta corregirlos.",
                        diagnostico = pre
                    });
                }

                long? solicitudId = null;
                CierreLoteAutorizacionEstadoVM? auth = null;

                if (pre.RequiereAutorizacion)
                {
                    auth = await cierre.ObtenerAutorizacionEstadoAsync(req.Source, req.LoteId, pre.DiagnosticoHash);
                    if (!auth.Aprobada)
                    {
                        return Conflict(new
                        {
                            ok = false,
                            etapa = "AUTORIZACION",
                            requiereAutorizacion = true,
                            msg = auth.ExisteSolicitud
                                ? $"La solicitud aún no está aprobada. Aprobaciones {auth.AprobacionesActuales}/{auth.AprobacionesRequeridas}."
                                : "El lote tiene anomalías autorizables. Primero debe solicitar autorización.",
                            diagnostico = pre,
                            autorizacion = auth
                        });
                    }
                    solicitudId = auth.SolicitudId;
                }

                // 2) Configuración del tipo de lote. Solo se habilitan tipos con ruta de costeo por lote confirmada.
                var tipoConfig = await cierre.ObtenerTipoConfigAsync(req.Source, pre.TipoLoteId);
                if (tipoConfig == null || string.IsNullOrWhiteSpace(tipoConfig.TipoProceso))
                {
                    return Conflict(new
                    {
                        ok = false,
                        etapa = "CONFIGURACION",
                        msg = $"TipoLoteId={pre.TipoLoteId} no tiene una ruta de costeo por lote configurada. No se cerrará a ciegas."
                    });
                }

                var fecha = (pre.FechaProduccion ?? DateTime.Today).Date;
                var model = new CosteoFiltroVM
                {
                    Source = req.Source,
                    TipoProceso = tipoConfig.TipoProceso,
                    Modo = "LOTE",
                    FechaInicial = fecha,
                    FechaFinal = fecha,
                    TipoCosteoId = 1,
                    LoteId = req.LoteId,
                    BrincarSinCosto = tipoConfig.BrincarSinCosto,
                    ContinuarConError = false,
                    Automatico = false,
                    HoraProgramada = DateTime.Now.ToString("HH:mm")
                };

                // 3) Ejecutar el MISMO runner que ya usa la pantalla de Costeo.
                var results = await runner.EjecutarAsync(model, false);
                var resultList = results?.Cast<object>().ToList() ?? new List<object>();
                var errores = resultList.Where(x => !ResultadoCosteoOk(x)).ToList();

                var detalleCosteoJson = JsonSerializer.Serialize(resultList);

                if (resultList.Count == 0 || errores.Count > 0)
                {
                    await cierre.RegistrarBitacoraAsync(
                        req.Source,
                        req.LoteId,
                        solicitudId,
                        "COSTEO_FALLIDO",
                        usuario,
                        detalleCosteoJson,
                        false);

                    return Conflict(new
                    {
                        ok = false,
                        etapa = "COSTEO",
                        msg = resultList.Count == 0
                            ? "El runner no generó ninguna etapa de costeo. El lote permanece abierto."
                            : $"El costeo terminó con {errores.Count} error(es). El lote permanece abierto.",
                        results = resultList
                    });
                }

                // 4) Validación posterior: el costo ya debe estar escrito y cuadrado.
                var post = await cierre.DiagnosticarAsync(req.Source, req.LoteId, validarCosteo: true);

                if (!string.Equals(pre.MovimientoHash, post.MovimientoHash, StringComparison.OrdinalIgnoreCase))
                {
                    return Conflict(new
                    {
                        ok = false,
                        etapa = "REVALIDACION",
                        msg = "El lote tuvo movimientos o cambios de kg/artículo mientras se costeaba. Se invalida el cierre y debe revalidarse.",
                        diagnostico = post
                    });
                }

                if (post.TieneBloqueos)
                {
                    await cierre.RegistrarBitacoraAsync(
                        req.Source,
                        req.LoteId,
                        solicitudId,
                        "VALIDACION_COSTEO_FALLIDA",
                        usuario,
                        JsonSerializer.Serialize(post.Anomalias),
                        false);

                    return Conflict(new
                    {
                        ok = false,
                        etapa = "VALIDACION_COSTEO",
                        msg = "El costeo terminó, pero la validación posterior detectó inconsistencias. El lote permanece abierto.",
                        diagnostico = post
                    });
                }

                // 5) La autorización debe seguir correspondiendo a la MISMA fotografía operacional.
                if (post.RequiereAutorizacion)
                {
                    var authPost = await cierre.ObtenerAutorizacionEstadoAsync(req.Source, req.LoteId, post.DiagnosticoHash);
                    if (!authPost.Aprobada)
                    {
                        return Conflict(new
                        {
                            ok = false,
                            etapa = "AUTORIZACION_INVALIDADA",
                            msg = "Las anomalías autorizables cambiaron respecto a lo aprobado. Se requiere una nueva autorización.",
                            diagnostico = post,
                            autorizacion = authPost
                        });
                    }
                    solicitudId = authPost.SolicitudId;
                }

                // 6) Cierre final protegido con sp_getapplock y verificación del hash de movimientos.
                await cierre.CerrarLoteAsync(
                    req.Source,
                    req.LoteId,
                    usuario,
                    post.MovimientoHash,
                    post.DiagnosticoHash,
                    solicitudId,
                    detalleCosteoJson);

                return Ok(new
                {
                    ok = true,
                    loteId = req.LoteId,
                    lote = post.LoteNombre,
                    source = req.Source,
                    estatusId = 3,
                    solicitudId,
                    autorizadores = auth?.Autorizadores ?? "",
                    msg = "Costeo validado y lote cerrado correctamente con EstatusId=3.",
                    diagnostico = post,
                    results = resultList
                });
            }
            catch (InvalidOperationException ex)
            {
                await cierre.RegistrarBitacoraAsync(req.Source, req.LoteId, null, "CIERRE_ERROR", usuario, ex.Message, false);
                return Conflict(new { ok = false, msg = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error cerrando lote. Source={Source} LoteId={LoteId}", req.Source, req.LoteId);
                try
                {
                    await cierre.RegistrarBitacoraAsync(req.Source, req.LoteId, null, "CIERRE_ERROR", usuario, ex.GetBaseException().Message, false);
                }
                catch { }
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }


        // =======================================================
        // SOLICITAR APERTURA DE LOTE CERRADO
        //
        // Flujo:
        // 1) ESCRIBIR solicita y justifica.
        // 2) ELIMINAR autoriza/rechaza.
        // 3) Sólo al AUTORIZAR cambia Lote.EstatusId 3 -> 1.
        // 4) Solicitud, decisión y apertura quedan auditadas.
        // =======================================================

        [HttpPost("CierreLoteSolicitarApertura")]
        [RevisarPermiso("CIERRE_LOTES", "ESCRIBIR")]
        public async Task<IActionResult> CierreLoteSolicitarApertura(
            [FromBody] CierreLoteAperturaSolicitudRequestVM req)
        {
            try
            {
                if (req == null)
                    return BadRequest(new { ok = false, msg = "Solicitud inválida." });

                req.Source = NormalizeSource(req.Source);

                if (req.LoteId <= 0)
                    return BadRequest(new { ok = false, msg = "LoteId inválido." });

                var motivo =
                    (req.Motivo ?? "")
                    .Trim();

                if (motivo.Length < 10)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "Captura un motivo de apertura de al menos 10 caracteres."
                    });
                }

                if (motivo.Length > 1000)
                    motivo = motivo[..1000];

                var cs = GetMeatConnectionString(req.Source);

                if (string.IsNullOrWhiteSpace(cs))
                {
                    return StatusCode(500, new
                    {
                        ok = false,
                        msg = $"No existe cadena Meat para source={req.Source}."
                    });
                }

                var usuario =
                    (User?.Identity?.Name ?? "sistema")
                    .Trim();

                var ip =
                    HttpContext.Connection.RemoteIpAddress?.ToString()
                    ?? "";

                var userAgent =
                    Request.Headers.UserAgent.ToString();

                if (userAgent.Length > 500)
                    userAgent = userAgent[..500];

                await using var cn =
                    new SqlConnection(cs);

                await cn.OpenAsync();

                await using var tx =
                    (SqlTransaction)await cn.BeginTransactionAsync(
                        IsolationLevel.Serializable
                    );

                try
                {
                    var tablasOk =
                        await cn.ExecuteScalarAsync<int>(
                            @"
SELECT CASE
    WHEN OBJECT_ID('dbo.meat_CierreLoteAperturaSolicitud', 'U') IS NOT NULL
     AND OBJECT_ID('dbo.meat_CierreLoteAperturaLog', 'U') IS NOT NULL
    THEN 1 ELSE 0
END;",
                            transaction: tx,
                            commandTimeout: 30
                        );

                    if (tablasOk != 1)
                    {
                        throw new InvalidOperationException(
                            "Falta ejecutar el SQL de instalación de apertura de lotes " +
                            "(dbo.meat_CierreLoteAperturaSolicitud y dbo.meat_CierreLoteAperturaLog)."
                        );
                    }

                    var lote =
                        await cn.QuerySingleOrDefaultAsync<dynamic>(
                            @"
SELECT TOP (1)
    LoteId,
    CONVERT(nvarchar(200), ISNULL(Nombre, '')) AS LoteNombre,
    TRY_CONVERT(int, TipoLoteId) AS TipoLoteId,
    TRY_CONVERT(int, EstatusId) AS EstatusId,
    TRY_CONVERT(date, FechaProduccion) AS FechaProduccion,
    CONVERT(date, GETDATE()) AS FechaServidor
FROM dbo.Lote WITH (UPDLOCK, HOLDLOCK)
WHERE LoteId = @LoteId;",
                            new
                            {
                                req.LoteId
                            },
                            transaction: tx,
                            commandTimeout: 30
                        );

                    if (lote == null)
                        throw new InvalidOperationException("El lote no existe.");

                    var tipoLoteId =
                        lote.TipoLoteId == null
                            ? 0
                            : Convert.ToInt32(lote.TipoLoteId);

                    var permisoModulo =
                        await ObtenerPermisoCierreLotesAsync();

                    var permisoTipo =
                        await ObtenerPermisoTipoLoteUsuarioAsync(
                            req.Source,
                            tipoLoteId
                        );

                    if (!permisoModulo.PuedeEscribir ||
                        permisoTipo == null ||
                        !permisoTipo.PuedeReabrir)
                    {
                        return StatusCode(403, new
                        {
                            ok = false,
                            msg =
                                "Tu perfil no tiene permiso para reabrir este tipo de lote."
                        });
                    }

                    int estatusActual =
                        Convert.ToInt32(lote.EstatusId ?? 0);

                    if (estatusActual != 3)
                    {
                        throw new InvalidOperationException(
                            $"El lote no está cerrado. EstatusId actual={estatusActual}. " +
                            "Sólo se puede solicitar apertura para lotes con EstatusId=3."
                        );
                    }

                    DateTime? fechaProduccion =
                        lote.FechaProduccion == null
                            ? (DateTime?)null
                            : Convert.ToDateTime(lote.FechaProduccion);

                    DateTime fechaServidor =
                        Convert.ToDateTime(lote.FechaServidor).Date;

                    bool esLoteDelDia =
                        fechaProduccion.HasValue &&
                        fechaProduccion.Value.Date == fechaServidor;

                    var pendiente =
                        await cn.QuerySingleOrDefaultAsync<long?>(
                            @"
SELECT TOP (1)
    SolicitudId
FROM dbo.meat_CierreLoteAperturaSolicitud WITH (UPDLOCK, HOLDLOCK)
WHERE
    Source = @Source
    AND LoteId = @LoteId
    AND Estado = 'PENDIENTE'
ORDER BY SolicitudId DESC;",
                            new
                            {
                                Source = req.Source,
                                req.LoteId
                            },
                            transaction: tx,
                            commandTimeout: 30
                        );

                    if (pendiente.HasValue)
                    {
                        throw new InvalidOperationException(
                            $"El lote ya tiene la solicitud de apertura #{pendiente.Value} pendiente de autorización."
                        );
                    }

                    // ===================================================
                    // REGLA DE FECHA
                    //
                    // Lote del día:
                    // - justificación obligatoria
                    // - NO requiere autorización
                    // - abre inmediatamente 3 -> 1
                    // - queda solicitud APROBADA + log
                    //
                    // Lote de otra fecha:
                    // - justificación obligatoria
                    // - queda PENDIENTE
                    // - requiere autorización ELIMINAR
                    // ===================================================

                    if (esLoteDelDia)
                    {
                        var solicitudId =
                            await cn.ExecuteScalarAsync<long>(
                                @"
INSERT INTO dbo.meat_CierreLoteAperturaSolicitud
(
    Source,
    LoteId,
    LoteNombre,
    TipoLoteId,
    EstatusAnterior,
    EstatusSolicitado,
    MotivoSolicitud,
    UsuarioSolicita,
    FechaSolicitud,
    IpSolicita,
    UserAgentSolicita,
    Estado,
    UsuarioDecision,
    FechaDecision,
    MotivoDecision,
    UsuarioApertura,
    FechaApertura
)
VALUES
(
    @Source,
    @LoteId,
    @LoteNombre,
    @TipoLoteId,
    3,
    1,
    @Motivo,
    @Usuario,
    SYSDATETIME(),
    @Ip,
    @UserAgent,
    'APROBADA',
    @Usuario,
    SYSDATETIME(),
    @Motivo,
    @Usuario,
    SYSDATETIME()
);

SELECT CONVERT(bigint, SCOPE_IDENTITY());",
                                new
                                {
                                    Source = req.Source,
                                    req.LoteId,
                                    LoteNombre =
                                        Convert.ToString(lote.LoteNombre) ?? "",
                                    TipoLoteId =
                                        lote.TipoLoteId == null
                                            ? (int?)null
                                            : Convert.ToInt32(lote.TipoLoteId),
                                    Motivo = motivo,
                                    Usuario = usuario,
                                    Ip = ip,
                                    UserAgent = userAgent
                                },
                                transaction: tx,
                                commandTimeout: 30
                            );

                        var filasApertura =
                            await cn.ExecuteAsync(
                                @"
UPDATE dbo.Lote
SET
    EstatusId = 1
WHERE
    LoteId = @LoteId
    AND EstatusId = 3;",
                                new
                                {
                                    req.LoteId
                                },
                                transaction: tx,
                                commandTimeout: 30
                            );

                        if (filasApertura != 1)
                        {
                            throw new InvalidOperationException(
                                "No fue posible abrir el lote del día. " +
                                "El lote cambió de estado durante la operación."
                            );
                        }

                        await cn.ExecuteAsync(
                            @"
INSERT INTO dbo.meat_CierreLoteAperturaLog
(
    SolicitudId,
    Source,
    LoteId,
    LoteNombre,
    Accion,
    EstatusAntes,
    EstatusDespues,
    Usuario,
    Motivo,
    FechaHora,
    Ip,
    UserAgent,
    Detalle
)
VALUES
(
    @SolicitudId,
    @Source,
    @LoteId,
    @LoteNombre,
    'APERTURA_DIRECTA_DIA',
    3,
    1,
    @Usuario,
    @Motivo,
    SYSDATETIME(),
    @Ip,
    @UserAgent,
    @Detalle
);",
                            new
                            {
                                SolicitudId = solicitudId,
                                Source = req.Source,
                                req.LoteId,
                                LoteNombre =
                                    Convert.ToString(lote.LoteNombre) ?? "",
                                Usuario = usuario,
                                Motivo = motivo,
                                Ip = ip,
                                UserAgent = userAgent,
                                Detalle =
                                    $"Apertura directa de lote del día. " +
                                    $"FechaProduccion={fechaProduccion:yyyy-MM-dd}; " +
                                    $"FechaServidor={fechaServidor:yyyy-MM-dd}. " +
                                    "No requirió autorización; justificación registrada."
                            },
                            transaction: tx,
                            commandTimeout: 30
                        );

                        await tx.CommitAsync();

                        return Ok(new
                        {
                            ok = true,
                            solicitudId,
                            loteId = req.LoteId,
                            lote =
                                Convert.ToString(lote.LoteNombre) ?? "",
                            source = req.Source,
                            fechaProduccion =
                                fechaProduccion?.ToString("yyyy-MM-dd"),
                            fechaServidor =
                                fechaServidor.ToString("yyyy-MM-dd"),
                            requiereAutorizacion = false,
                            aperturaDirecta = true,
                            estatusId = 1,
                            msg =
                                $"Lote del día abierto correctamente. " +
                                $"Cambió de EstatusId=3 a EstatusId=1. " +
                                $"La justificación quedó registrada en el log."
                        });
                    }
                    else
                    {
                        var solicitudId =
                            await cn.ExecuteScalarAsync<long>(
                                @"
INSERT INTO dbo.meat_CierreLoteAperturaSolicitud
(
    Source,
    LoteId,
    LoteNombre,
    TipoLoteId,
    EstatusAnterior,
    EstatusSolicitado,
    MotivoSolicitud,
    UsuarioSolicita,
    FechaSolicitud,
    IpSolicita,
    UserAgentSolicita,
    Estado
)
VALUES
(
    @Source,
    @LoteId,
    @LoteNombre,
    @TipoLoteId,
    3,
    1,
    @Motivo,
    @Usuario,
    SYSDATETIME(),
    @Ip,
    @UserAgent,
    'PENDIENTE'
);

SELECT CONVERT(bigint, SCOPE_IDENTITY());",
                                new
                                {
                                    Source = req.Source,
                                    req.LoteId,
                                    LoteNombre =
                                        Convert.ToString(lote.LoteNombre) ?? "",
                                    TipoLoteId =
                                        lote.TipoLoteId == null
                                            ? (int?)null
                                            : Convert.ToInt32(lote.TipoLoteId),
                                    Motivo = motivo,
                                    Usuario = usuario,
                                    Ip = ip,
                                    UserAgent = userAgent
                                },
                                transaction: tx,
                                commandTimeout: 30
                            );

                        await cn.ExecuteAsync(
                            @"
INSERT INTO dbo.meat_CierreLoteAperturaLog
(
    SolicitudId,
    Source,
    LoteId,
    LoteNombre,
    Accion,
    EstatusAntes,
    EstatusDespues,
    Usuario,
    Motivo,
    FechaHora,
    Ip,
    UserAgent,
    Detalle
)
VALUES
(
    @SolicitudId,
    @Source,
    @LoteId,
    @LoteNombre,
    'SOLICITUD_APERTURA',
    3,
    3,
    @Usuario,
    @Motivo,
    SYSDATETIME(),
    @Ip,
    @UserAgent,
    @Detalle
);",
                            new
                            {
                                SolicitudId = solicitudId,
                                Source = req.Source,
                                req.LoteId,
                                LoteNombre =
                                    Convert.ToString(lote.LoteNombre) ?? "",
                                Usuario = usuario,
                                Motivo = motivo,
                                Ip = ip,
                                UserAgent = userAgent,
                                Detalle =
                                    fechaProduccion.HasValue
                                        ? $"Solicitud de apertura para lote de otra fecha. " +
                                          $"FechaProduccion={fechaProduccion:yyyy-MM-dd}; " +
                                          $"FechaServidor={fechaServidor:yyyy-MM-dd}. " +
                                          "El lote permanece cerrado hasta autorización."
                                        : $"Solicitud de apertura con FechaProduccion no disponible. " +
                                          $"FechaServidor={fechaServidor:yyyy-MM-dd}. " +
                                          "Por seguridad requiere autorización y permanece cerrado."
                            },
                            transaction: tx,
                            commandTimeout: 30
                        );

                        await tx.CommitAsync();

                        return Ok(new
                        {
                            ok = true,
                            solicitudId,
                            loteId = req.LoteId,
                            lote =
                                Convert.ToString(lote.LoteNombre) ?? "",
                            source = req.Source,
                            fechaProduccion =
                                fechaProduccion?.ToString("yyyy-MM-dd"),
                            fechaServidor =
                                fechaServidor.ToString("yyyy-MM-dd"),
                            requiereAutorizacion = true,
                            aperturaDirecta = false,
                            estatusId = 3,
                            msg =
                                $"Solicitud de apertura #{solicitudId} registrada. " +
                                "Como el lote no es del día, requiere autorización. " +
                                "El lote seguirá cerrado con EstatusId=3 hasta que sea aprobado."
                        });
                    }
                }
                catch
                {
                    await tx.RollbackAsync();
                    throw;
                }
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new
                {
                    ok = false,
                    msg = ex.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error solicitando apertura de lote. Source={Source} LoteId={LoteId}",
                    req?.Source,
                    req?.LoteId
                );

                return StatusCode(500, new
                {
                    ok = false,
                    msg = ex.GetBaseException().Message
                });
            }
        }


        [HttpGet("CierreLoteAperturasPendientes")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteAperturasPendientes(
            string source = "TIF")
        {
            try
            {
                source =
                    NormalizeSource(source);

                var cs =
                    GetMeatConnectionString(source);

                if (string.IsNullOrWhiteSpace(cs))
                    return StatusCode(500, new { ok = false, msg = "No existe cadena Meat." });

                await using var cn =
                    new SqlConnection(cs);

                await cn.OpenAsync();

                var existe =
                    await cn.ExecuteScalarAsync<int>(
                        @"
SELECT CASE
    WHEN OBJECT_ID('dbo.meat_CierreLoteAperturaSolicitud', 'U') IS NOT NULL
    THEN 1 ELSE 0
END;"
                    );

                if (existe != 1)
                {
                    return Ok(new
                    {
                        ok = true,
                        source,
                        rows = Array.Empty<object>()
                    });
                }

                var permisoModulo =
                    await ObtenerPermisoCierreLotesAsync();

                var permisosTipo =
                    await ObtenerPermisosTiposLoteUsuarioAsync(source);

                var tiposReabribles =
                    permisosTipo
                        .Where(x => x.PuedeReabrir)
                        .Select(x => x.TipoLoteId)
                        .ToHashSet();

                if (!permisoModulo.PuedeEliminar ||
                    tiposReabribles.Count == 0)
                {
                    return Ok(new
                    {
                        ok = true,
                        source,
                        rows = Array.Empty<object>()
                    });
                }

                var rows =
                    (await cn.QueryAsync(
                        @"
SELECT
    solicitudId = SolicitudId,
    source = Source,
    loteId = LoteId,
    loteNombre = LoteNombre,
    tipoLoteId = TipoLoteId,
    estatusAnterior = EstatusAnterior,
    estatusSolicitado = EstatusSolicitado,
    motivoSolicitud = MotivoSolicitud,
    usuarioSolicita = UsuarioSolicita,
    fechaSolicitud = FechaSolicitud,
    estado = Estado
FROM dbo.meat_CierreLoteAperturaSolicitud
WHERE
    Source = @Source
    AND Estado = 'PENDIENTE'
ORDER BY
    FechaSolicitud,
    SolicitudId;"
                        ,
                        new
                        {
                            Source = source
                        }
                    ))
                    .Where(x =>
                    {
                        var tipo =
                            Convert.ToInt32(
                                x.TipoLoteId ?? 0
                            );

                        return tiposReabribles.Contains(tipo);
                    })
                    .ToList();

                return Ok(new
                {
                    ok = true,
                    source,
                    rows
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    ok = false,
                    msg = ex.GetBaseException().Message
                });
            }
        }


        [HttpPost("CierreLoteAperturaAutorizar")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteAperturaAutorizar(
            [FromBody] CierreLoteAperturaDecisionRequestVM req)
            => await RegistrarDecisionAperturaLoteAsync(
                req,
                aprobar: true
            );


        [HttpPost("CierreLoteAperturaRechazar")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteAperturaRechazar(
            [FromBody] CierreLoteAperturaDecisionRequestVM req)
            => await RegistrarDecisionAperturaLoteAsync(
                req,
                aprobar: false
            );


        private async Task<IActionResult> RegistrarDecisionAperturaLoteAsync(
            CierreLoteAperturaDecisionRequestVM req,
            bool aprobar)
        {
            try
            {
                if (req == null)
                    return BadRequest(new { ok = false, msg = "Solicitud inválida." });

                req.Source =
                    NormalizeSource(req.Source);

                if (req.SolicitudId <= 0)
                    return BadRequest(new { ok = false, msg = "SolicitudId inválido." });

                var motivo =
                    (req.Motivo ?? "")
                    .Trim();

                if (motivo.Length < 5)
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "Captura una justificación de decisión de al menos 5 caracteres."
                    });
                }

                if (motivo.Length > 1000)
                    motivo = motivo[..1000];

                var usuario =
                    (User?.Identity?.Name ?? "sistema")
                    .Trim();

                var ip =
                    HttpContext.Connection.RemoteIpAddress?.ToString()
                    ?? "";

                var userAgent =
                    Request.Headers.UserAgent.ToString();

                if (userAgent.Length > 500)
                    userAgent = userAgent[..500];

                var cs =
                    GetMeatConnectionString(req.Source);

                if (string.IsNullOrWhiteSpace(cs))
                    return StatusCode(500, new { ok = false, msg = "No existe cadena Meat." });

                await using var cn =
                    new SqlConnection(cs);

                await cn.OpenAsync();

                await using var tx =
                    (SqlTransaction)await cn.BeginTransactionAsync(
                        IsolationLevel.Serializable
                    );

                try
                {
                    var solicitud =
                        await cn.QuerySingleOrDefaultAsync<CierreLoteAperturaSolicitudDbRow>(
                            @"
SELECT TOP (1)
    SolicitudId,
    Source,
    LoteId,
    LoteNombre,
    TipoLoteId,
    EstatusAnterior,
    EstatusSolicitado,
    MotivoSolicitud,
    UsuarioSolicita,
    FechaSolicitud,
    Estado,
    ISNULL(UsuarioDecision, '') AS UsuarioDecision,
    FechaDecision,
    ISNULL(MotivoDecision, '') AS MotivoDecision
FROM dbo.meat_CierreLoteAperturaSolicitud WITH (UPDLOCK, HOLDLOCK)
WHERE
    SolicitudId = @SolicitudId
    AND Source = @Source;",
                            new
                            {
                                req.SolicitudId,
                                Source = req.Source
                            },
                            transaction: tx,
                            commandTimeout: 30
                        );

                    if (solicitud == null)
                        throw new InvalidOperationException("La solicitud de apertura no existe.");

                    var permisoModulo =
                        await ObtenerPermisoCierreLotesAsync();

                    var permisoTipo =
                        await ObtenerPermisoTipoLoteUsuarioAsync(
                            req.Source,
                            solicitud.TipoLoteId ?? 0
                        );

                    if (!permisoModulo.PuedeEliminar ||
                        permisoTipo == null ||
                        !permisoTipo.PuedeReabrir)
                    {
                        return StatusCode(403, new
                        {
                            ok = false,
                            msg =
                                "Tu perfil no tiene permiso para reabrir este tipo de lote."
                        });
                    }

                    if (!string.Equals(
                        solicitud.Estado,
                        "PENDIENTE",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"La solicitud ya fue procesada. Estado={solicitud.Estado}."
                        );
                    }

                    if (string.Equals(
                        (solicitud.UsuarioSolicita ?? "").Trim(),
                        usuario,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "El solicitante no puede autorizar ni rechazar su propia solicitud de apertura."
                        );
                    }

                    var estatusActual =
                        await cn.ExecuteScalarAsync<int?>(
                            @"
SELECT TOP (1)
    TRY_CONVERT(int, EstatusId)
FROM dbo.Lote WITH (UPDLOCK, HOLDLOCK)
WHERE LoteId = @LoteId;",
                            new
                            {
                                solicitud.LoteId
                            },
                            transaction: tx,
                            commandTimeout: 30
                        );

                    if (!estatusActual.HasValue)
                        throw new InvalidOperationException("El lote ya no existe.");

                    var accion =
                        aprobar
                            ? "APERTURA_AUTORIZADA"
                            : "APERTURA_RECHAZADA";

                    int estatusDespues =
                        estatusActual.Value;

                    if (aprobar)
                    {
                        if (estatusActual.Value != 3)
                        {
                            throw new InvalidOperationException(
                                $"No se puede autorizar la apertura porque el lote ya no está cerrado. " +
                                $"EstatusId actual={estatusActual.Value}."
                            );
                        }

                        var filas =
                            await cn.ExecuteAsync(
                                @"
UPDATE dbo.Lote
SET
    EstatusId = 1
WHERE
    LoteId = @LoteId
    AND EstatusId = 3;",
                                new
                                {
                                    solicitud.LoteId
                                },
                                transaction: tx,
                                commandTimeout: 30
                            );

                        if (filas != 1)
                        {
                            throw new InvalidOperationException(
                                "No fue posible cambiar el lote de EstatusId=3 a EstatusId=1."
                            );
                        }

                        estatusDespues = 1;
                    }

                    var estadoSolicitud =
                        aprobar
                            ? "APROBADA"
                            : "RECHAZADA";

                    await cn.ExecuteAsync(
                        @"
UPDATE dbo.meat_CierreLoteAperturaSolicitud
SET
    Estado = @Estado,
    UsuarioDecision = @Usuario,
    FechaDecision = SYSDATETIME(),
    MotivoDecision = @Motivo,
    UsuarioApertura =
        CASE WHEN @Aprobar = 1
             THEN @Usuario
             ELSE NULL
        END,
    FechaApertura =
        CASE WHEN @Aprobar = 1
             THEN SYSDATETIME()
             ELSE NULL
        END
WHERE
    SolicitudId = @SolicitudId
    AND Estado = 'PENDIENTE';",
                        new
                        {
                            Estado = estadoSolicitud,
                            Usuario = usuario,
                            Motivo = motivo,
                            Aprobar = aprobar,
                            req.SolicitudId
                        },
                        transaction: tx,
                        commandTimeout: 30
                    );

                    await cn.ExecuteAsync(
                        @"
INSERT INTO dbo.meat_CierreLoteAperturaLog
(
    SolicitudId,
    Source,
    LoteId,
    LoteNombre,
    Accion,
    EstatusAntes,
    EstatusDespues,
    Usuario,
    Motivo,
    FechaHora,
    Ip,
    UserAgent,
    Detalle
)
VALUES
(
    @SolicitudId,
    @Source,
    @LoteId,
    @LoteNombre,
    @Accion,
    @EstatusAntes,
    @EstatusDespues,
    @Usuario,
    @Motivo,
    SYSDATETIME(),
    @Ip,
    @UserAgent,
    @Detalle
);",
                        new
                        {
                            req.SolicitudId,
                            Source = req.Source,
                            solicitud.LoteId,
                            solicitud.LoteNombre,
                            Accion = accion,
                            EstatusAntes = estatusActual.Value,
                            EstatusDespues = estatusDespues,
                            Usuario = usuario,
                            Motivo = motivo,
                            Ip = ip,
                            UserAgent = userAgent,
                            Detalle =
                                aprobar
                                    ? "Apertura autorizada: dbo.Lote.EstatusId cambió de 3 a 1."
                                    : "Apertura rechazada: el lote conserva su estatus."
                        },
                        transaction: tx,
                        commandTimeout: 30
                    );

                    await tx.CommitAsync();

                    return Ok(new
                    {
                        ok = true,
                        decision =
                            aprobar
                                ? "APROBAR"
                                : "RECHAZAR",
                        solicitudId =
                            req.SolicitudId,
                        loteId =
                            solicitud.LoteId,
                        lote =
                            solicitud.LoteNombre,
                        estatusId =
                            estatusDespues,
                        msg =
                            aprobar
                                ? $"Apertura autorizada por {usuario}. " +
                                  $"El lote {solicitud.LoteNombre} cambió de EstatusId=3 a EstatusId=1."
                                : $"Solicitud de apertura rechazada por {usuario}. " +
                                  "El lote permanece cerrado."
                    });
                }
                catch
                {
                    await tx.RollbackAsync();
                    throw;
                }
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new
                {
                    ok = false,
                    msg = ex.Message
                });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new
                {
                    ok = false,
                    msg = ex.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error procesando decisión de apertura. Source={Source} SolicitudId={SolicitudId}",
                    req?.Source,
                    req?.SolicitudId
                );

                return StatusCode(500, new
                {
                    ok = false,
                    msg = ex.GetBaseException().Message
                });
            }
        }


        [HttpGet("CierreLoteAperturaHistorial")]
        [RevisarPermiso("CIERRE_LOTES", "LEER")]
        public async Task<IActionResult> CierreLoteAperturaHistorial(
            string source = "TIF",
            int? loteId = null,
            int top = 200)
        {
            try
            {
                source =
                    NormalizeSource(source);

                top =
                    Math.Clamp(
                        top,
                        1,
                        1000
                    );

                var cs =
                    GetMeatConnectionString(source);

                if (string.IsNullOrWhiteSpace(cs))
                    return StatusCode(500, new { ok = false, msg = "No existe cadena Meat." });

                await using var cn =
                    new SqlConnection(cs);

                await cn.OpenAsync();

                var existe =
                    await cn.ExecuteScalarAsync<int>(
                        @"
SELECT CASE
    WHEN OBJECT_ID('dbo.meat_CierreLoteAperturaLog', 'U') IS NOT NULL
    THEN 1 ELSE 0
END;"
                    );

                if (existe != 1)
                {
                    return Ok(new
                    {
                        ok = true,
                        source,
                        rows = Array.Empty<object>()
                    });
                }

                var rows =
                    (await cn.QueryAsync(
                        @"
SELECT TOP (@Top)
    aperturaLogId = AperturaLogId,
    solicitudId = SolicitudId,
    source = Source,
    loteId = LoteId,
    loteNombre = LoteNombre,
    accion = Accion,
    estatusAntes = EstatusAntes,
    estatusDespues = EstatusDespues,
    usuario = Usuario,
    motivo = Motivo,
    fechaHora = FechaHora,
    ip = Ip,
    detalle = Detalle
FROM dbo.meat_CierreLoteAperturaLog
WHERE
    Source = @Source
    AND
    (
        @LoteId IS NULL
        OR LoteId = @LoteId
    )
ORDER BY
    FechaHora DESC,
    AperturaLogId DESC;",
                        new
                        {
                            Top = top,
                            Source = source,
                            LoteId = loteId
                        }
                    ))
                    .ToList();

                return Ok(new
                {
                    ok = true,
                    source,
                    rows
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    ok = false,
                    msg = ex.GetBaseException().Message
                });
            }
        }


        // =======================================================
        // CONFIGURACION OPERATIVA DE BLOQUEOS POR TIPO DE LOTE
        // Requiere ELIMINAR en CIERRE_LOTES para evitar que cualquier
        // operador pueda relajar controles de cierre.
        // =======================================================
        [HttpGet("CierreLoteConfiguracionBloqueos")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteConfiguracionBloqueos(
            string source = "TIF")
        {
            try
            {
                source = NormalizeSource(source);
                var cs = _configuration.GetConnectionString(
                    source == "TIF" ? "CadenaMeatTIF" : "CadenaMeatP1")
                    ?? throw new InvalidOperationException("No existe la cadena de conexión de la planta.");

                const string sql = @"
SELECT
    TipoLoteId,
    CONVERT(nvarchar(100), ISNULL(TipoProceso,'')) AS TipoProceso,
    CONVERT(bit, ISNULL(RequiereEntradasLogistica,0)) AS RequiereEntradasLogistica,
    CONVERT(bit, ISNULL(ValidarCompatibilidad,0)) AS ValidarCompatibilidad,
    CONVERT(decimal(18,3), ISNULL(VariacionAdvertenciaPct,0)) AS VariacionAdvertenciaPct,
    CONVERT(decimal(18,3), ISNULL(VariacionBloqueoPct,0)) AS VariacionBloqueoPct,
    CONVERT(int, ISNULL(AprobacionesRequeridas,1)) AS AprobacionesRequeridas,
    CONVERT(bit, ISNULL(ValidarPesoEntrada,1)) AS ValidarPesoEntrada,
    CONVERT(decimal(18,3), ISNULL(PesoMinimoEntrada,0.010)) AS PesoMinimoEntrada,
    CONVERT(bit, ISNULL(ValidarPesoSalida,1)) AS ValidarPesoSalida,
    CONVERT(decimal(18,3), ISNULL(PesoMinimoSalida,0.010)) AS PesoMinimoSalida,
    CONVERT(bit, ISNULL(ValidarRelacionSalidaEntrada,1)) AS ValidarRelacionSalidaEntrada,
    CONVERT(decimal(18,4), ISNULL(RelacionMaximaSalidaEntrada,2.0000)) AS RelacionMaximaSalidaEntrada,
    CONVERT(bit, ISNULL(BloquearEntradaDuplicada,1)) AS BloquearEntradaDuplicada,
    CONVERT(bit, ISNULL(BloquearEntradaCompartida,1)) AS BloquearEntradaCompartida,
    CONVERT(bit, ISNULL(Activo,1)) AS Activo
FROM dbo.meat_CierreLoteTipoConfig
WHERE ISNULL(Activo,1)=1
ORDER BY TipoLoteId;";

                await using var cn = new SqlConnection(cs);
                var rows = (await cn.QueryAsync(sql, commandTimeout: 60)).ToList();

                return Ok(new { ok = true, source, rows });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error consultando configuración de bloqueos de cierre.");
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }

        [HttpPost("CierreLoteConfiguracionBloqueosGuardar")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteConfiguracionBloqueosGuardar(
            [FromBody] CierreLoteConfigBloqueosRequestVM req)
        {
            try
            {
                req.Source = NormalizeSource(req.Source);

                if (req.TipoLoteId <= 0)
                    return BadRequest(new { ok = false, msg = "TipoLoteId inválido." });

                if (req.PesoMinimoEntrada < 0 || req.PesoMinimoSalida < 0)
                    return BadRequest(new { ok = false, msg = "Los pesos mínimos no pueden ser negativos." });

                if (req.VariacionAdvertenciaPct < 0 || req.VariacionBloqueoPct < 0)
                    return BadRequest(new { ok = false, msg = "Los porcentajes de variación no pueden ser negativos." });

                if (req.RelacionMaximaSalidaEntrada < 0)
                    return BadRequest(new { ok = false, msg = "La relación máxima no puede ser negativa." });

                if (req.AprobacionesRequeridas < 1)
                    req.AprobacionesRequeridas = 1;

                var cs = _configuration.GetConnectionString(
                    req.Source == "TIF" ? "CadenaMeatTIF" : "CadenaMeatP1")
                    ?? throw new InvalidOperationException("No existe la cadena de conexión de la planta.");

                var usuario = (User?.Identity?.Name ?? "sistema").Trim();

                const string sql = @"
UPDATE dbo.meat_CierreLoteTipoConfig
SET
    RequiereEntradasLogistica = @RequiereEntradasLogistica,
    ValidarCompatibilidad = @ValidarCompatibilidad,
    VariacionAdvertenciaPct = @VariacionAdvertenciaPct,
    VariacionBloqueoPct = @VariacionBloqueoPct,
    AprobacionesRequeridas = @AprobacionesRequeridas,
    ValidarPesoEntrada = @ValidarPesoEntrada,
    PesoMinimoEntrada = @PesoMinimoEntrada,
    ValidarPesoSalida = @ValidarPesoSalida,
    PesoMinimoSalida = @PesoMinimoSalida,
    ValidarRelacionSalidaEntrada = @ValidarRelacionSalidaEntrada,
    RelacionMaximaSalidaEntrada = @RelacionMaximaSalidaEntrada,
    BloquearEntradaDuplicada = @BloquearEntradaDuplicada,
    BloquearEntradaCompartida = @BloquearEntradaCompartida,
    UsuarioModifica = @Usuario,
    FechaModifica = GETDATE()
WHERE TipoLoteId = @TipoLoteId
  AND Activo = 1;

SELECT @@ROWCOUNT;";

                await using var cn = new SqlConnection(cs);
                var afectadas = await cn.ExecuteScalarAsync<int>(sql, new
                {
                    req.TipoLoteId,
                    req.RequiereEntradasLogistica,
                    req.ValidarCompatibilidad,
                    req.VariacionAdvertenciaPct,
                    req.VariacionBloqueoPct,
                    req.AprobacionesRequeridas,
                    req.ValidarPesoEntrada,
                    req.PesoMinimoEntrada,
                    req.ValidarPesoSalida,
                    req.PesoMinimoSalida,
                    req.ValidarRelacionSalidaEntrada,
                    req.RelacionMaximaSalidaEntrada,
                    req.BloquearEntradaDuplicada,
                    req.BloquearEntradaCompartida,
                    Usuario = usuario
                }, commandTimeout: 60);

                if (afectadas <= 0)
                    return NotFound(new { ok = false, msg = "No se encontró configuración activa para ese TipoLoteId." });

                _logger.LogInformation(
                    "Configuración cierre actualizada. Source={Source}, TipoLoteId={TipoLoteId}, Usuario={Usuario}",
                    req.Source, req.TipoLoteId, usuario);

                return Ok(new
                {
                    ok = true,
                    msg = $"Configuración de TipoLoteId={req.TipoLoteId} guardada correctamente."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error guardando configuración de bloqueos de cierre.");
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }


        [HttpGet("CierreLoteCompatibilidad")]
        [RevisarPermiso("CIERRE_LOTES", "LEER")]
        public async Task<IActionResult> CierreLoteCompatibilidad(
            [FromServices] ICierreLotesService cierre,
            string source = "TIF",
            string texto = "")
        {
            try
            {
                source = NormalizeSource(source);
                var rows = await cierre.ListarCompatibilidadAsync(source, texto);
                return Ok(new { ok = true, rows });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }

        [HttpPost("CierreLoteCompatibilidadGuardar")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteCompatibilidadGuardar(
            [FromServices] ICierreLotesService cierre,
            [FromBody] CierreLoteCompatibilidadRequestVM req)
        {
            try
            {
                var usuario = (User?.Identity?.Name ?? "sistema").Trim();
                await cierre.GuardarCompatibilidadAsync(req, usuario);
                return Ok(new { ok = true, msg = "Regla de compatibilidad guardada." });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { ok = false, msg = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }

        [HttpPost("CierreLoteCompatibilidadEliminar")]
        [RevisarPermiso("CIERRE_LOTES", "ELIMINAR")]
        public async Task<IActionResult> CierreLoteCompatibilidadEliminar(
            [FromServices] ICierreLotesService cierre,
            [FromQuery] string source,
            [FromQuery] long id)
        {
            try
            {
                source = NormalizeSource(source);
                var usuario = (User?.Identity?.Name ?? "sistema").Trim();
                await cierre.EliminarCompatibilidadAsync(source, id, usuario);
                return Ok(new { ok = true, msg = "Regla desactivada." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { ok = false, msg = ex.GetBaseException().Message });
            }
        }

        private sealed class CierreLoteTipoPermisoUsuarioVM
        {
            public int PerfilId { get; set; }
            public string Source { get; set; } = "";
            public int TipoLoteId { get; set; }
            public bool PuedeConsultar { get; set; }
            public bool PuedeCerrar { get; set; }
            public bool PuedeAutorizar { get; set; }
            public bool PuedeReabrir { get; set; }
        }


        private async Task<int?> ObtenerPerfilIdUsuarioActualAsync()
        {
            var login =
                (User?.Identity?.Name ?? "")
                .Trim();

            if (string.IsNullOrWhiteSpace(login))
                return null;

            return await _db.UsuarioSQL
                .Where(x =>
                    x.Usuario == login ||
                    x.Nombre == login
                )
                .Select(x => (int?)x.PerfilId)
                .FirstOrDefaultAsync();
        }


        private async Task<List<CierreLoteTipoPermisoUsuarioVM>>
            ObtenerPermisosTiposLoteUsuarioAsync(string source)
        {
            source =
                NormalizeSource(source);

            var perfilId =
                await ObtenerPerfilIdUsuarioActualAsync();

            if (!perfilId.HasValue ||
                perfilId.Value <= 0)
            {
                return new List<CierreLoteTipoPermisoUsuarioVM>();
            }

            var cn =
                _db.Database.GetDbConnection();

            var cerrarConexion =
                cn.State != ConnectionState.Open;

            if (cerrarConexion)
                await cn.OpenAsync();

            try
            {
                var existe =
                    await cn.ExecuteScalarAsync<int>(
                        @"
SELECT CASE
    WHEN OBJECT_ID('dbo.CierreLotePerfilTipoPermiso', 'U') IS NOT NULL
    THEN 1 ELSE 0
END;"
                    );

                if (existe != 1)
                    return new List<CierreLoteTipoPermisoUsuarioVM>();

                var rows =
                    await cn.QueryAsync<CierreLoteTipoPermisoUsuarioVM>(
                        @"
SELECT
    PerfilId,
    Source,
    TipoLoteId,
    PuedeConsultar,
    PuedeCerrar,
    PuedeAutorizar,
    PuedeReabrir
FROM dbo.CierreLotePerfilTipoPermiso
WHERE
    PerfilId = @PerfilId
    AND UPPER(LTRIM(RTRIM(Source))) = @Source
    AND Activo = 1;",
                        new
                        {
                            PerfilId = perfilId.Value,
                            Source = source
                        },
                        commandTimeout: 30
                    );

                return rows.ToList();
            }
            finally
            {
                if (cerrarConexion)
                    await cn.CloseAsync();
            }
        }


        private async Task<CierreLoteTipoPermisoUsuarioVM?>
            ObtenerPermisoTipoLoteUsuarioAsync(
                string source,
                int tipoLoteId)
        {
            if (tipoLoteId <= 0)
                return null;

            var permisos =
                await ObtenerPermisosTiposLoteUsuarioAsync(source);

            return permisos.FirstOrDefault(
                x => x.TipoLoteId == tipoLoteId
            );
        }


        private async Task<CierreLotePermisoVM> ObtenerPermisoCierreLotesAsync()
        {
            var login = (User?.Identity?.Name ?? "").Trim();
            if (string.IsNullOrWhiteSpace(login))
                return new CierreLotePermisoVM();

            // Delegado en el resolver unico: el permiso del usuario sobrescribe al perfil.
            var (puedeLeer, puedeEscribir, puedeEliminar) =
                await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, login, "CIERRE_LOTES");

            return new CierreLotePermisoVM
            {
                PuedeLeer = puedeLeer,
                PuedeEscribir = puedeEscribir,
                PuedeEliminar = puedeEliminar
            };
        }

        // =======================================================
        // VALIDACION ADICIONAL DE INTEGRIDAD DE KG PARA CIERRE
        // No modifica las reglas existentes de variacion/autorizacion.
        // Solo agrega bloqueos tecnicos para relaciones imposibles de
        // entrada/salida antes de permitir costear o cerrar un lote.
        // =======================================================
        private static (bool Bloqueado, string Codigo, string Mensaje)
            ValidarIntegridadKgCierre(
                decimal kgEntrada,
                decimal kgSalida,
                bool requiereEntradasLogistica)
        {
            // Si el tipo de proceso no requiere entradas logisticas,
            // conservamos exactamente el comportamiento existente.
            if (!requiereEntradasLogistica)
                return (false, "", "");

            const decimal entradaMinimaTecnica = 0.010m;
            const decimal relacionMaximaSeguridad = 2.00m;

            // Entrada en cero o practicamente cero con salida real.
            if (kgSalida > entradaMinimaTecnica &&
                kgEntrada <= entradaMinimaTecnica)
            {
                return (
                    true,
                    "ENTRADA_KG_INSUFICIENTE",
                    $"El lote tiene {kgEntrada} kg de entrada y {kgSalida} kg de salida. " +
                    "La entrada es cero o practicamente cero. No esta permitido cerrar el lote; " +
                    "deben revisarse los movimientos."
                );
            }

            // Entrada positiva, pero salida exageradamente superior.
            if (kgEntrada > entradaMinimaTecnica &&
                kgSalida > 0)
            {
                var relacionSalidaEntrada = kgSalida / kgEntrada;

                if (relacionSalidaEntrada >= relacionMaximaSeguridad)
                {
                    return (
                        true,
                        "SALIDA_DESPROPORCIONADA",
                        $"El lote tiene {kgEntrada} kg de entrada y {kgSalida} kg de salida. " +
                        $"La salida representa {relacionSalidaEntrada:N2} veces la entrada. " +
                        "La relacion es operativamente inconsistente. No esta permitido cerrar " +
                        "el lote hasta revisar los movimientos."
                    );
                }
            }

            return (false, "", "");
        }

        private static bool ResultadoCosteoOk(object? item)
        {
            if (item == null) return false;
            var t = item.GetType();
            var p = t.GetProperty("ok") ?? t.GetProperty("Ok");
            if (p == null) return true; // Si el runner devuelve un objeto sin bandera, no inventamos un error.
            var v = p.GetValue(item);
            return v is bool b && b;
        }

        private async Task EnviarCorreoSolicitudCierreAsync(
            long solicitudId,
            CierreLoteDiagnosticoVM d,
            string usuario,
            string motivo)
        {
            var to = (_configuration["CierreLotes:CorreosAutorizadores"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(to))
                return;

            var enc = HtmlEncoder.Default;
            var sb = new StringBuilder();
            sb.Append("<html><body style='font-family:Arial,sans-serif;font-size:13px'>");
            sb.Append($"<h2 style='color:#8b0000'>Solicitud de autorización de cierre #{solicitudId}</h2>");
            sb.Append("<table cellpadding='5' cellspacing='0' border='1' style='border-collapse:collapse'>");
            sb.Append($"<tr><td><b>Planta</b></td><td>{enc.Encode(d.Source == "TIF" ? "TIF 776" : "Planta 1")}</td></tr>");
            sb.Append($"<tr><td><b>Lote</b></td><td>{enc.Encode(d.LoteNombre)} ({d.LoteId})</td></tr>");
            sb.Append($"<tr><td><b>Solicita</b></td><td>{enc.Encode(usuario)}</td></tr>");
            sb.Append($"<tr><td><b>Motivo</b></td><td>{enc.Encode(motivo ?? "")}</td></tr>");
            sb.Append($"<tr><td><b>Entradas</b></td><td>{d.Entradas:N0} / {d.KgEntrada} kg</td></tr>");
            sb.Append($"<tr><td><b>Salidas</b></td><td>{d.Salidas:N0} / {d.KgSalida} kg</td></tr>");
            sb.Append($"<tr><td><b>Variación</b></td><td>{d.VariacionPct:N2}%</td></tr>");
            sb.Append($"<tr><td><b>Aprobaciones requeridas</b></td><td>{d.AprobacionesRequeridas}</td></tr>");
            sb.Append("</table><h3>Anomalías que requieren revisión</h3><ul>");
            foreach (var a in d.Anomalias.Where(x => x.Nivel == "AUTORIZACION" || x.Nivel == "BLOQUEO"))
                sb.Append($"<li><b>{enc.Encode(a.Codigo)}</b> - {enc.Encode(a.Titulo)}: {enc.Encode(a.Detalle)}</li>");
            sb.Append("</ul><p>Ingrese al módulo <b>Cierre de lotes</b> para autorizar o rechazar. Cada autorización queda registrada con usuario, fecha y motivo.</p>");
            sb.Append("</body></html>");

            await EnviarCorreoCierreLotesAsync(to, $"Cierre de lote pendiente #{solicitudId} - {d.LoteNombre}", sb.ToString());
        }

        private async Task EnviarCorreoDecisionCierreAsync(
            string source,
            long solicitudId,
            string usuario,
            string decision,
            string motivo,
            CierreLoteAutorizacionEstadoVM estado)
        {
            var to = (_configuration["CierreLotes:CorreosAutorizadores"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(to))
                return;

            var enc = HtmlEncoder.Default;
            var html = $@"
<html><body style='font-family:Arial,sans-serif;font-size:13px'>
<h2 style='color:#8b0000'>Decisión sobre cierre #{solicitudId}</h2>
<p><b>Planta:</b> {enc.Encode(source == "TIF" ? "TIF 776" : "Planta 1")}</p>
<p><b>Decisión:</b> {enc.Encode(decision)}</p>
<p><b>Usuario:</b> {enc.Encode(usuario)}</p>
<p><b>Justificación:</b> {enc.Encode(motivo ?? "")}</p>
<p><b>Estado:</b> {enc.Encode(estado.Estado)} · Aprobaciones {estado.AprobacionesActuales}/{estado.AprobacionesRequeridas}</p>
<p><b>Autorizadores registrados:</b> {enc.Encode(estado.Autorizadores ?? "")}</p>
</body></html>";

            await EnviarCorreoCierreLotesAsync(to, $"{decision} cierre #{solicitudId}", html);
        }

        private async Task EnviarCorreoCierreLotesAsync(string destinatarios, string asunto, string html)
        {
            var host = (_configuration["Smtp:Host"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(host))
                throw new Exception("No existe configuración Smtp:Host en appsettings.");

            var from = (_configuration["Smtp:From"] ?? "").Trim();
            var user = (_configuration["Smtp:User"] ?? "").Trim();
            var password = _configuration["Smtp:Password"] ?? "";
            if (string.IsNullOrWhiteSpace(from)) from = user;
            if (string.IsNullOrWhiteSpace(from))
                throw new Exception("No existe configuración Smtp:From o Smtp:User.");

            var port = int.TryParse(_configuration["Smtp:Port"], out var p) ? p : 587;
            var ssl = !bool.TryParse(_configuration["Smtp:EnableSsl"], out var s) || s;

            using var msg = new MailMessage
            {
                From = new MailAddress(from),
                Subject = asunto,
                Body = html,
                IsBodyHtml = true
            };

            foreach (var email in SplitEmailsCierre(destinatarios))
                msg.To.Add(email);

            if (msg.To.Count == 0)
                throw new Exception("No hay correos válidos en CierreLotes:CorreosAutorizadores.");

            using var smtp = new SmtpClient(host, port) { EnableSsl = ssl };
            if (!string.IsNullOrWhiteSpace(user))
                smtp.Credentials = new NetworkCredential(user, password);

            await smtp.SendMailAsync(msg);
        }

        private static IEnumerable<string> SplitEmailsCierre(string raw)
            => (raw ?? "")
                .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(x => !string.IsNullOrWhiteSpace(x));

        // ASOCIACIÓN Y DESASOCIACIÓN DE ETIQUETAS — P1 / TIF
        private async Task<SqlConnection> AbrirAsociacionEtiquetasAsync(string source)
        {
            source = ValidarPlantaAsociacionEtiquetas(source);
            var cs = GetMeatConnectionString(source);
            if (string.IsNullOrWhiteSpace(cs))
                throw new InvalidOperationException("Falta la cadena Meat de la planta seleccionada.");
            var cn = new SqlConnection(cs);
            try
            {
                await cn.OpenAsync(HttpContext.RequestAborted);
                if (!string.Equals(cn.Database, source == "TIF" ? "TIF_Meat" : "Meat", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("La conexion no apunta a la base de la planta seleccionada.");
                return cn;
            }
            catch { await cn.DisposeAsync(); throw; }
        }

        [HttpGet("AsociarDesasociarEtiquetas")]
        [RevisarPermiso("PRODUCCION_ETIQUETAS", "LEER")]
        public async Task<IActionResult> AsociarDesasociarEtiquetas(string source = "P1")
        {
            if (!EsPlantaAsociacionValida(source)) return BadRequest("Planta no válida.");
            var login = (User?.Identity?.Name ?? "").Trim();
            var permiso = await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, login, "PRODUCCION_ETIQUETAS");
            ViewBag.Source = ValidarPlantaAsociacionEtiquetas(source);
            ViewBag.PuedeEscribir = permiso.Item2;
            return View("~/Views/ProcesosCG/AsociarDesasociarEtiquetas.cshtml");
        }

        private static bool EsPlantaAsociacionValida(string source)
            => string.Equals(source, "P1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, "TIF", StringComparison.OrdinalIgnoreCase);

        private static string ValidarPlantaAsociacionEtiquetas(string source)
        {
            if (!EsPlantaAsociacionValida(source)) throw new ArgumentException("Planta no válida.");
            return source.ToUpperInvariant();
        }

        [HttpGet("ConsultarAsociacionEtiqueta")]
        [RevisarPermiso("PRODUCCION_ETIQUETAS", "LEER")]
        public async Task<IActionResult> ConsultarAsociacionEtiqueta(string codigo, int? solicitudId, string source)
        {
            if (!EsPlantaAsociacionValida(source)) return BadRequest(new { ok = false, msg = "Planta no válida." });
            codigo = (codigo ?? "").Trim();
            if (codigo.Length == 0 || codigo.Length > 50 || (solicitudId.HasValue && solicitudId.Value <= 0))
                return BadRequest(new { ok = false, msg = "Revise la etiqueta y solicitud." });
            try
            {
                await using var cn = await AbrirAsociacionEtiquetasAsync(source);
                const string sql = @"
SELECT ProduccionId,LoteId,CodigoEtiqueta,Articulo,Almacen,Estatus,PesoNeto,Unidades,UltimoProcesoId
FROM dbo.Produccion WHERE CodigoEtiqueta=@Codigo;
SELECT l.SolicitudProduccionId,l.FechaHora,s.EstatusId,s.ProcesoId,p.Nombre AS Proceso,
       CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.SIGO_EtiquetasProduccionPermitidos x WHERE x.ProcesoId=s.ProcesoId AND x.EstatusId=s.EstatusId) THEN 1 ELSE 0 END AS bit) AS Permitida,
       CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.ProduccionLog g WHERE g.ProduccionId=l.ProduccionId AND g.FechaHora>=l.FechaHora) THEN 1 ELSE 0 END AS bit) AS TieneMovimientos
FROM dbo.ProduccionLogistica l JOIN dbo.Produccion a ON a.ProduccionId=l.ProduccionId
JOIN dbo.SolicitudProduccion s ON s.SolicitudProduccionId=l.SolicitudProduccionId
JOIN dbo.Proceso p ON p.ProcesoId=s.ProcesoId
WHERE a.CodigoEtiqueta=@Codigo ORDER BY l.FechaHora DESC;
SELECT s.SolicitudProduccionId,s.EstatusId,s.ProcesoId,p.Nombre AS Proceso,s.Articulo,
    CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.SIGO_EtiquetasProduccionPermitidos x WHERE x.ProcesoId=s.ProcesoId AND x.EstatusId=s.EstatusId) THEN 1 ELSE 0 END AS bit) AS Permitida
FROM dbo.SolicitudProduccion s JOIN dbo.Proceso p ON p.ProcesoId=s.ProcesoId
WHERE s.SolicitudProduccionId=@SolicitudId;
SELECT ISNULL((SELECT Habilitado FROM dbo.SIGO_EtiquetasProduccionConfig WHERE Id=1),0) AS Habilitado;";
                using var grid = await cn.QueryMultipleAsync(new CommandDefinition(sql,
                    new { Codigo = new DbString { Value = codigo, IsAnsi = true, Length = 50 }, SolicitudId = solicitudId },
                    commandTimeout: 30, cancellationToken: HttpContext.RequestAborted));
                var etiqueta = await grid.ReadSingleOrDefaultAsync<AsociacionEtiquetaDto>();
                var relaciones = (await grid.ReadAsync<AsociacionSolicitudDto>()).ToList();
                var solicitud = await grid.ReadSingleOrDefaultAsync<AsociacionSolicitudDto>();
                var habilitado = await grid.ReadSingleAsync<bool>();
                if (etiqueta == null) return NotFound(new { ok = false, msg = "Etiqueta no encontrada." });
                if (solicitudId.HasValue && solicitud == null)
                    return NotFound(new { ok = false, msg = "Solicitud no encontrada." });
                return Ok(new { ok = true, source = ValidarPlantaAsociacionEtiquetas(source), etiqueta, relaciones, solicitud, habilitado });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error consultando etiquetas de produccion");
                return StatusCode(500, new { ok = false, msg = "No fue posible consultar. Revise instalación y conexión Meat de la planta." });
            }
        }

        [HttpPost("MoverAsociacionEtiqueta")]
        [ValidateAntiForgeryToken]
        [RevisarPermiso("PRODUCCION_ETIQUETAS", "ESCRIBIR")]
        public async Task<IActionResult> MoverAsociacionEtiqueta([FromForm] string source, [FromForm] string accion, [FromForm] string codigo,
            [FromForm] int solicitudId, [FromForm] string motivo)
        {
            if (!EsPlantaAsociacionValida(source)) return BadRequest(new { ok = false, msg = "Planta no válida." });
            accion = (accion ?? "").Trim().ToUpperInvariant();
            codigo = (codigo ?? "").Trim();
            motivo = (motivo ?? "").Trim();
            var usuario = User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(usuario) || usuario.Length > 256)
                return StatusCode(403, new { ok = false, msg = "No se pudo identificar al usuario de la sesion." });
            if ((accion != "ASOCIAR" && accion != "DESASOCIAR") || solicitudId <= 0 ||
                codigo.Length == 0 || codigo.Length > 50 || motivo.Length == 0 || motivo.Length > 500)
                return BadRequest(new { ok = false, msg = "Complete los datos y el motivo." });
            var (_, puedeEscribir, _) = await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, usuario, "PRODUCCION_ETIQUETAS");
            if (!puedeEscribir) return StatusCode(403, new { ok = false, msg = "Sin permiso ESCRIBIR." });
            try
            {
                await using var cn = await AbrirAsociacionEtiquetasAsync(source);
                await cn.ExecuteAsync(new CommandDefinition("dbo.SIGO_EtiquetasProduccionMover",
                    new
                    {
                        Accion = new DbString { Value = accion, IsAnsi = true, Length = 12 },
                        CodigoEtiqueta = new DbString { Value = codigo, IsAnsi = true, Length = 50 },
                        SolicitudProduccionId = solicitudId,
                        Usuario = usuario,
                        Motivo = motivo
                    }, commandType: CommandType.StoredProcedure, commandTimeout: 30,
                    cancellationToken: HttpContext.RequestAborted));
                return Ok(new
                {
                    ok = true,
                    msg = accion == "ASOCIAR"
                    ? "Etiqueta asociada. Inventario desactivado."
                    : "Etiqueta desasociada. Inventario activado."
                });
            }
            catch (SqlException ex) when (ex.Number >= 51000 && ex.Number <= 51018)
            {
                return Conflict(new { ok = false, msg = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error moviendo etiqueta de produccion");
                return StatusCode(500, new { ok = false, msg = "No se pudo confirmar el movimiento. Consulte nuevamente antes de reintentar." });
            }
        }

        private sealed class AsociacionEtiquetaDto
        {
            public int ProduccionId { get; set; }
            public int LoteId { get; set; }
            public string CodigoEtiqueta { get; set; } = "";
            public string Articulo { get; set; } = "";
            public string Almacen { get; set; } = "";
            public bool Estatus { get; set; }
            public double PesoNeto { get; set; }
            public int Unidades { get; set; }
            public int UltimoProcesoId { get; set; }
        }
        private sealed class AsociacionSolicitudDto
        {
            public int SolicitudProduccionId { get; set; }
            public int EstatusId { get; set; }
            public int ProcesoId { get; set; }
            public string Proceso { get; set; } = "";
            public string Articulo { get; set; } = "";
            public DateTime? FechaHora { get; set; }
            public bool Permitida { get; set; }
            public bool TieneMovimientos { get; set; }
        }

        [HttpGet("HistorialAsociacionEtiquetas")]
        [RevisarPermiso("PRODUCCION_ETIQUETAS", "LEER")]
        public async Task<IActionResult> HistorialAsociacionEtiquetas(string source, string codigo = "", int? solicitudId = null)
        {
            if (!EsPlantaAsociacionValida(source)) return BadRequest(new { ok = false, msg = "Planta no válida." });
            codigo = (codigo ?? "").Trim();
            if (codigo.Length > 50 || (solicitudId.HasValue && solicitudId.Value <= 0))
                return BadRequest(new { ok = false, msg = "Filtro no válido." });
            try
            {
                await using var cn = await AbrirAsociacionEtiquetasAsync(source);
                const string sql = @"SELECT TOP (100) Id, Planta, FechaHora, Accion, Usuario, CodigoEtiqueta,
                    ProduccionId, SolicitudProduccionId, Articulo, Almacen, PesoNeto, EstatusAnterior, EstatusNuevo, Motivo
                    FROM dbo.SIGO_EtiquetasProduccionAuditoria
                    WHERE (@Codigo='' OR CodigoEtiqueta=@Codigo)
                      AND (@SolicitudId IS NULL OR SolicitudProduccionId=@SolicitudId)
                    ORDER BY Id DESC;";
                var rows = await cn.QueryAsync<AsociacionAuditoriaDto>(new CommandDefinition(sql,
                    new { Codigo = new DbString { Value = codigo, IsAnsi = true, Length = 50 }, SolicitudId = solicitudId },
                    commandTimeout: 30, cancellationToken: HttpContext.RequestAborted));
                return Ok(new { ok = true, source = ValidarPlantaAsociacionEtiquetas(source), rows });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error consultando historial de asociación de etiquetas");
                return StatusCode(500, new { ok = false, msg = "No fue posible consultar la auditoría de la planta." });
            }
        }

        private sealed class AsociacionAuditoriaDto
        {
            public long Id { get; set; }
            public string Planta { get; set; } = "";
            public DateTime FechaHora { get; set; }
            public string Accion { get; set; } = "";
            public string Usuario { get; set; } = "";
            public string CodigoEtiqueta { get; set; } = "";
            public int ProduccionId { get; set; }
            public int SolicitudProduccionId { get; set; }
            public string Articulo { get; set; } = "";
            public string Almacen { get; set; } = "";
            public double PesoNeto { get; set; }
            public bool EstatusAnterior { get; set; }
            public bool EstatusNuevo { get; set; }
            public string Motivo { get; set; } = "";
        }


    }
}




