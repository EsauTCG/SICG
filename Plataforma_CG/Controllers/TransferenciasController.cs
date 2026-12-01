// Controllers/TransferenciasController.cs
using ClosedXML.Excel;
using Dapper;
using DocumentFormat.OpenXml.InkML;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Plataforma_CG.Data;
using Plataforma_CG.Models;
using Plataforma_CG.Services;
using Plataforma_CG.ViewModels;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static QuestPDF.Helpers.Colors;


namespace Plataforma_CG.Controllers
{
    public class TransferenciasController : Controller
    {
        private readonly AppDbContext _context;
        private readonly SapServiceLayerClient _sap;
        private readonly IConfiguration _cfg;

        // ⬅️ Inyecta también SapServiceLayerClient
        public TransferenciasController(AppDbContext context, SapServiceLayerClient sap, IConfiguration cfg)
        {
            _context = context;
            _sap = sap;
            _cfg = cfg;
        }




        public IActionResult TransferenciasSucursal()
        {
            // Aquí se indica la vista, usando ruta completa si está en otra carpeta
            return View("~/Views/Transferencias/TransferenciasSucursal.cshtml");
        }

        public IActionResult OTransferencia()
        {
            // Aquí se indica la vista, usando ruta completa si está en otra carpeta
            return View("~/Views/Transferencias/OTransferencia.cshtml");
        }

        public IActionResult RomaneoTransferencia()
        {
            // Aquí se indica la vista, usando ruta completa si está en otra carpeta
            return View("~/Views/Transferencias/RomaneoTransferencia.cshtml");
        }

        public IActionResult Calendario()
        {
            // Aquí se indica la vista, usando ruta completa si está en otra carpeta
            return View("~/Views/Transferencias/Calendario.cshtml");
        }


        private async Task<string> GenerarConsecutivoAsync()
        {
            // Buscar el último consecutivo guardado
            var ultimo = await _context.Transferencias
                .OrderByDescending(t => t.Id)
                .Select(t => t.Consecutivo)
                .FirstOrDefaultAsync();

            if (string.IsNullOrEmpty(ultimo))
                return "TRANSF-0000001";

            // Extraer el número después del guión
            var numeroStr = ultimo.Replace("TRANSF-", "");
            if (!int.TryParse(numeroStr, out int numero))
                numero = 0;

            return $"TRANSF-{(numero + 1).ToString("D7")}";
        }



        // Series de captura: solo sucursales asignadas al usuario autenticado.
        // Sin asignaciones, no se muestran sucursales ni se permite guardar.
        private async Task<List<SelectListItem>> CargarSeriesCapturaTransferenciaAsync(
            CancellationToken ct = default)
        {
            ViewBag.SucursalesSinPresupuesto = Array.Empty<string>();
            if (User?.Identity?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(User.Identity.Name))
                return new List<SelectListItem>();

            var asignadas = await ObtenerSeriesTransferenciasUsuarioActualAsync(ct);
            var permitidas = asignadas
                .Select(x => (x.Sucursal ?? "").Trim().ToUpperInvariant())
                .Where(x => x.Length > 0 && x != "MATRIZ" && x != "LAGOS")
                .Distinct()
                .ToList();

            if (permitidas.Count == 0)
                return new List<SelectListItem>();

            var filas = await _context.Series.AsNoTracking()
                .Where(x => x.Sucursal != null &&
                            permitidas.Contains(x.Sucursal.Trim().ToUpper()))
                .Select(x => new { x.Sucursal, x.SerieId })
                .ToListAsync(ct);

            // Mantener el valor Sucursal que consumen los endpoints existentes.
            // No confundir Series.Id (PK de permisos) con Series.SerieId.
            var sucursales = filas
                .Where(x => !string.IsNullOrWhiteSpace(x.Sucursal))
                .GroupBy(x => x.Sucursal.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Select(x => x.SerieId).Distinct().Count() == 1)
                .OrderBy(g => g.Key)
                .ToList();

            ViewBag.SucursalesSinPresupuesto = sucursales
                .Where(g => g.First().SerieId == 0 || g.First().SerieId == 1)
                .Select(g => g.Key.Trim().ToUpperInvariant()).ToArray();

            return sucursales
                .Select(g => new SelectListItem { Value = g.Key, Text = g.Key })
                .ToList();
        }

        // GET: /Transferencias/TransferenciasCedis
        // GET: /Transferencias/TransferenciasCedis
        [HttpGet]
        public async Task<IActionResult> TransferenciasCedis()
        {
            // Calcula folio como en tu ejemplo (OV)
            int ultimoId = await _context.Transferencias.AnyAsync()
                ? await _context.Transferencias.MaxAsync(t => t.Id)
                : 0;

            string consecutivo = $"TRANSF-{(ultimoId + 1).ToString("D7")}";

            var vm = new SolicitudTransferenciaViewModel
            {
                Consecutivo = consecutivo,
                Sucursal = "",
                FechaSolicitud = DateTime.Today,
                SeriesDisponibles = await CargarSeriesCapturaTransferenciaAsync(HttpContext.RequestAborted),
                Productos = new List<SolicitudTransferenciaProductoVM> { new() }
            };

            return View("~/Views/Transferencias/TransferenciasCedis.cshtml", vm);
        }


        // GET: /Transferencias/Nueva
        [HttpGet]
        public async Task<IActionResult> Nueva()
        {
            var vm = new SolicitudTransferenciaViewModel
            {
                SeriesDisponibles = await CargarSeriesCapturaTransferenciaAsync(HttpContext.RequestAborted),
                Productos = new List<SolicitudTransferenciaProductoVM> { new() }
            };
            return View("NuevaSolicitudTransferencia", vm);
        }




        [HttpGet("Transferencias/ExistenTransferenciasEstatus4")]
        public async Task<IActionResult> ExistenTransferenciasEstatus4()
        {
            var existen = await _context.Transferencias
                .AsNoTracking()
                .AnyAsync(t => t.Estatus == 4);

            return Json(new { existen });
        }
        [HttpGet("Transferencias/EstatusTransferencias")]
        public async Task<IActionResult> EstatusTransferencias()
        {
            const int MINUTOS_ATORADO = 2;
            int minutosAtoradoNeg = -MINUTOS_ATORADO;

            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            var jobs = (await conn.QueryAsync(@"
        SELECT 
            j.JobId,
            j.TransferenciaId,
            j.Estado,
            j.Procesadas,
            j.TotalEtiquetas,
            j.Exitosas,
            j.Fallidas,
            Atorado =
                CASE 
                    WHEN EXISTS (
                        SELECT 1
                        FROM dbo.TransferenciaSyncDetalle d
                        WHERE d.JobId = j.JobId
                          AND d.Estado = 'EnProceso'
                          AND ISNULL(d.Intentos, 0) < 5
                          AND (
                                d.FechaUltimoIntento IS NULL
                                OR d.FechaUltimoIntento < DATEADD(MINUTE, @MinutosAtoradoNeg, GETDATE())
                              )
                    )
                    THEN CAST(1 AS bit)
                    ELSE CAST(0 AS bit)
                END
        FROM dbo.TransferenciaSyncJob j
        INNER JOIN (
            SELECT TransferenciaId, MAX(JobId) AS JobId
            FROM dbo.TransferenciaSyncJob
            GROUP BY TransferenciaId
        ) ult ON ult.JobId = j.JobId
        WHERE j.TransferenciaId IN (
            SELECT Id FROM dbo.Transferencias WHERE Estatus = 4
        );
    ", new { MinutosAtoradoNeg = minutosAtoradoNeg })).ToList();

            var result = jobs.Select(j => new
            {
                transferenciaId = (int)j.TransferenciaId,
                estado = (string)j.Estado,
                procesadas = (int)j.Procesadas,
                total = (int)j.TotalEtiquetas,
                exitosas = (int)j.Exitosas,
                fallidas = (int)j.Fallidas,
                atorado = (bool)j.Atorado
            });

            return Json(new { existen = jobs.Any(), jobs = result });
        }


        //// ============================
        //// GUARDAR TRANSFERENCIA
        //// ============================
        //[HttpPost]
        //[ValidateAntiForgeryToken]
        //public async Task<IActionResult> Guardar(SolicitudTransferenciaViewModel model, string accion)
        //{
        //    static bool IsAjax(HttpRequest req) =>
        //        string.Equals(req.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

        //    // Normalizar acción
        //    if (string.IsNullOrWhiteSpace(accion)) accion = "salir";
        //    try { model.Accion = accion; } catch { }
        //    ModelState.Remove("accion");
        //    ModelState.Remove("Accion");

        //    // FIX Nota requerida (permitir vacía)
        //    if (model.Productos != null)
        //    {
        //        for (int i = 0; i < model.Productos.Count; i++)
        //        {
        //            model.Productos[i].Nota ??= "";
        //            ModelState.Remove($"Productos[{i}].Nota");
        //        }
        //    }

        //    // ============================
        //    // Validaciones mínimas
        //    // ============================
        //    if (string.IsNullOrWhiteSpace(model.Sucursal))
        //        ModelState.AddModelError(nameof(model.Sucursal), "Selecciona una sucursal.");

        //    bool tieneAlMenosUnaLineaValida = false;

        //    if (model.Productos == null || model.Productos.Count == 0)
        //    {
        //        ModelState.AddModelError("", "Debes capturar al menos un artículo con cantidad y cajas.");
        //    }
        //    else
        //    {
        //        for (int i = 0; i < model.Productos.Count; i++)
        //        {
        //            var p = model.Productos[i];

        //            // Sólo validamos si hay SKU
        //            if (!string.IsNullOrWhiteSpace(p.ProductoCodigo))
        //            {
        //                if (p.CantidadKg <= 0)
        //                {
        //                    ModelState.AddModelError($"Productos[{i}].CantidadKg", "La cantidad (kg) debe ser mayor a 0.");
        //                }

        //                if (p.Cajas <= 0)
        //                {
        //                    ModelState.AddModelError($"Productos[{i}].Cajas", "Las cajas deben ser mayores a 0.");
        //                }

        //                if (p.CantidadKg > 0 && p.Cajas > 0)
        //                {
        //                    tieneAlMenosUnaLineaValida = true;
        //                }
        //            }
        //        }

        //        if (!tieneAlMenosUnaLineaValida)
        //        {
        //            ModelState.AddModelError("", "Debes capturar al menos un artículo con cantidad y cajas mayores a 0.");
        //        }
        //    }

        //    if (!ModelState.IsValid)
        //    {
        //        if (IsAjax(Request))
        //        {
        //            var errsDict = ModelState
        //                .Where(x => x.Value.Errors.Any())
        //                .ToDictionary(
        //                    k => k.Key,
        //                    v => v.Value.Errors.Select(e => e.ErrorMessage).ToArray()
        //                );

        //            var resumen = string.Join("\n", errsDict.Select(kvp =>
        //                string.IsNullOrEmpty(kvp.Key)
        //                    ? string.Join(", ", kvp.Value)
        //                    : $"{kvp.Key}: {string.Join(", ", kvp.Value)}"));

        //            return BadRequest(new
        //            {
        //                ok = false,
        //                errors = errsDict,
        //                message = string.IsNullOrWhiteSpace(resumen)
        //                    ? "Validación incompleta."
        //                    : resumen
        //            });
        //        }

        //        model.SeriesDisponibles = await _context.Series
        //            .Where(s => s.Sucursal != "Matriz" && s.Sucursal != "Lagos")
        //            .OrderBy(s => s.Sucursal)
        //            .Select(s => new SelectListItem { Value = s.Sucursal, Text = s.Sucursal })
        //            .ToListAsync();

        //        TempData["Error"] = "Revisa la captura de la solicitud.";
        //        return View("~/Views/Transferencias/TransferenciasCedis.cshtml", model);
        //    }
        //    // ==================================================
        //    // Armado de DETALLE + marca de sobre-presupuesto
        //    // ==================================================
        //    var skusSobrePresupuesto = new List<string>();
        //    var detalles = new List<TransferenciaDetalle>();

        //    // ✅ DECLARAR AQUÍ (ANTES DEL FOREACH)
        //    bool requiereAutorizacionPresupuesto = false;

        //    if (model.Productos != null)
        //    {
        //        foreach (var p in model.Productos
        //                     .Where(p => !string.IsNullOrWhiteSpace(p.ProductoCodigo)
        //                              && p.CantidadKg > 0
        //                              && p.Cajas > 0))
        //        {
        //            var sku = (p.ProductoCodigo ?? "").Trim().ToUpper();

        //            // Regla de autorización de presupuesto
        //            decimal presupuesto = Convert.ToDecimal(p.Presupuesto);
        //            bool lineaSobrePresupuesto =
        //                   presupuesto <= 0m
        //                || p.CantidadKg > presupuesto;

        //            // ✅ SOLO para cabecera / aviso
        //            if (lineaSobrePresupuesto)
        //            {
        //                skusSobrePresupuesto.Add(sku);
        //                requiereAutorizacionPresupuesto = true;
        //            }

        //            var det = new TransferenciaDetalle
        //            {
        //                ProductoCodigo = sku,
        //                ProductoNombre = SoloNombreProducto(p.ProductoNombre, sku).ToUpper(),
        //                CantidadKg = p.CantidadKg,
        //                Nota = p.Nota ?? "",
        //                Cajas = Math.Max(1, (int)Math.Ceiling(p.Cajas)),

        //                // ✅ SIEMPRE 0 AL GUARDAR
        //                AutorizacionPresupuestoLinea = false
        //            };

        //            detalles.Add(det);
        //        }
        //    }


        //    if (detalles.Count == 0)
        //    {
        //        if (IsAjax(Request))
        //            return BadRequest(new { ok = false, message = "No hay líneas válidas para guardar." });

        //        ModelState.AddModelError("", "No hay líneas válidas para guardar.");
        //        model.SeriesDisponibles = await _context.Series
        //            .Where(s => s.Sucursal != "Matriz" && s.Sucursal != "Lagos")
        //            .OrderBy(s => s.Sucursal)
        //            .Select(s => new SelectListItem { Value = s.Sucursal, Text = s.Sucursal })
        //            .ToListAsync();
        //        return View("~/Views/Transferencias/TransferenciasCedis.cshtml", model);
        //    }

        //    // 🔴 Aquí definimos si la TRANSFERENCIA requiere autorización


        //    await using var tx = await _context.Database.BeginTransactionAsync();
        //    try
        //    {
        //        // ============================
        //        // 1) Cabecera con consecutivo TEMPORAL
        //        // ============================
        //        // 36 caracteres -> recortamos a 20 para que quepa en NVARCHAR(20)
        //        string consecutivoTemporal = $"TMP-{Guid.NewGuid():N}".Substring(0, 20);

        //        // Estatus de la transferencia:
        //        // 1 = normal, 2 = requiere autorización de presupuesto
        //        int estatusTransferencia = requiereAutorizacionPresupuesto ? 2 : 1;

        //        var ent = new Transferencia
        //        {
        //            Consecutivo = consecutivoTemporal,
        //            Sucursal = model.Sucursal,
        //            FechaSolicitud = model.FechaSolicitud,
        //            Observacion = model.Observacion,
        //            FechaCreacion = DateTime.Now,
        //            Estatus = estatusTransferencia,
        //            UsuarioSolicita = User?.Identity?.Name ?? "",
        //            Detalles = detalles,

        //            // Si tienes este campo:
        //            // AutorizacionPresupuesto = !requiereAutorizacionPresupuesto
        //        };

        //        _context.Transferencias.Add(ent);
        //        await _context.SaveChangesAsync();      // 🔹 Aquí ya tenemos ent.Id

        //        // ============================
        //        // 2) Folio definitivo con el Id
        //        // ============================
        //        ent.Consecutivo = $"TRANSF-{ent.Id:D7}";

        //        const int maxIntentos = 2;
        //        for (int intento = 1; intento <= maxIntentos; intento++)
        //        {
        //            try
        //            {
        //                _context.Transferencias.Update(ent);
        //                await _context.SaveChangesAsync();
        //                break;  // salió bien, rompemos el for
        //            }
        //            catch (DbUpdateException ex) when (EsDuplicadoConsecutivo(ex))
        //            {
        //                // Extremadamente raro, pero por si acaso
        //                ent.Consecutivo = $"TRANSF-{ent.Id:D7}-{intento}";
        //                if (intento == maxIntentos) throw;
        //            }
        //        }

        //        await tx.CommitAsync();

        //        var redirect = accion == "nuevo"
        //            ? Url.Action(nameof(TransferenciasCedis))
        //            : Url.Action("Inicio", "Home");

        //        // Respuesta AJAX: mandamos también los SKUs sobre presupuesto
        //        if (IsAjax(Request))
        //            return Ok(new
        //            {
        //                ok = true,
        //                folio = ent.Consecutivo,
        //                redirect,
        //                sobrePresupuesto = requiereAutorizacionPresupuesto,
        //                skusSobrePresupuesto
        //            });

        //        // Mensajes para vista normal
        //        if (requiereAutorizacionPresupuesto && skusSobrePresupuesto.Any())
        //        {
        //            TempData["Warning"] =
        //                $"Transferencia guardada con folio {ent.Consecutivo}, " +
        //                $"pero se superó el presupuesto o no existe en: {string.Join(", ", skusSobrePresupuesto)}. " +
        //                "Queda en estatus 2 (pendiente de autorización).";
        //        }
        //        else
        //        {
        //            TempData["Success"] = $"Transferencia guardada con folio {ent.Consecutivo}.";
        //        }

        //        return Redirect(redirect!);
        //    }
        //    catch (DbUpdateException ex)
        //    {
        //        await tx.RollbackAsync();

        //        var detalle = ex.InnerException?.Message ?? ex.Message;

        //        if (IsAjax(Request))
        //            return StatusCode(500, new
        //            {
        //                ok = false,
        //                message = $"Error BD al guardar la transferencia: {detalle}"
        //            });

        //        ModelState.AddModelError("", $"Error BD al guardar la transferencia: {detalle}");
        //    }
        //    catch (Exception)
        //    {
        //        await tx.RollbackAsync();

        //        if (IsAjax(Request))
        //            return StatusCode(500, new { ok = false, message = "Error inesperado al guardar la transferencia." });

        //        ModelState.AddModelError("", "Error inesperado al guardar la transferencia.");
        //    }

        //    // Si llega aquí es porque algo tronó y devolvemos la vista con el modelo
        //    model.SeriesDisponibles = await _context.Series
        //        .Where(s => s.Sucursal != "Matriz" && s.Sucursal != "Lagos")
        //        .OrderBy(s => s.Sucursal)
        //        .Select(s => new SelectListItem { Value = s.Sucursal, Text = s.Sucursal })
        //        .ToListAsync();

        //    return View("~/Views/Transferencias/TransferenciasCedis.cshtml", model);
        //}


        private async Task<PresupuestoConsumoDto?> ObtenerPresupuestoDetalleAsync(
         string sucursal,              // (no se usa en este SQL; si luego lo ocupas, lo metemos)
         string sku,
         DateTime fechaSolicitud,
         int? vendedorId,
         bool esCanalCedis,
         string? canalCliente,
         CancellationToken ct)
        {
            const string sql = @"
DECLARE 
    @Canal NVARCHAR(100),
    @Mes   INT,
    @Anio  INT,
    @SkuN  NVARCHAR(50),
    @VendedorId INT;

SET @SkuN = UPPER(LTRIM(RTRIM(@Sku)));
SET @Mes  = MONTH(@FechaSolicitud);
SET @Anio = YEAR(@FechaSolicitud);
SET @VendedorId = @VendedorIdParam;

-- CANAL (solo si es CEDIS)
IF (@EsCanalCedis = 1)
BEGIN
    SET @Canal = UPPER(LTRIM(RTRIM(@CanalParam)));
END
ELSE
BEGIN
    SET @Canal = NULL;
END;

;WITH
productos AS (
    SELECT
        SKU = UPPER(LTRIM(RTRIM(a.ProductoCodigo))),
        ProductoNombre = COALESCE(NULLIF(LTRIM(RTRIM(a.ProductoNombre)), ''), a.ProductoCodigo)
    FROM dbo.ArticuloSap a
),
clientes AS (
    SELECT
        Cliente        = UPPER(LTRIM(RTRIM(cs.Cliente))),
        NombreCliente  = COALESCE(NULLIF(LTRIM(RTRIM(cs.NombreCliente)), ''), cs.Cliente),
        VendedorId     = cs.VendedorId,
        VendedorNombre = LTRIM(RTRIM(cs.VendedorNombre)),
        U_CANAL        = UPPER(LTRIM(RTRIM(cs.U_CANAL)))
    FROM dbo.ClienteSap cs
),
vendedores AS (
    SELECT DISTINCT VendedorId, VendedorNombre
    FROM clientes
    WHERE VendedorId IS NOT NULL
),

canal_vendedores AS (
    SELECT DISTINCT
        Canal      = UPPER(LTRIM(RTRIM(c.U_CANAL))),
        VendedorId = c.VendedorId
    FROM dbo.ClienteSap c
    WHERE c.VendedorId IS NOT NULL
      AND UPPER(LTRIM(RTRIM(c.U_CANAL))) LIKE 'CEDIS%'
),

ov AS (
    SELECT
        o.Id,
        o.Cliente,
        o.VendedorId,
        o.Estatus,
        o.Serie,
        FechaDate = TRY_CONVERT(date, o.FechaEntrega)
    FROM dbo.OrdenVenta o
    INNER JOIN dbo.Series ser ON o.Serie = ser.NombreSerie
    WHERE o.FechaEntrega IS NOT NULL
      AND o.Estatus BETWEEN 1 AND 6
      AND ser.Sucursal = 'MATRIZ'
),

/* Pedido original por OV + SKU */
ov_peso_agg AS (
    SELECT
        PedidoId = op.PedidoId,
        SKU = UPPER(LTRIM(RTRIM(op.ProductoCodigo))),
        KgPedido = SUM(CAST(ISNULL(op.Peso, 0) AS DECIMAL(18,4)))
    FROM dbo.OrdenVentaProducto op
    INNER JOIN ov
        ON ov.Id = op.PedidoId
    WHERE ISNULL(op.Eliminado, 0) = 0
    GROUP BY
        op.PedidoId,
        UPPER(LTRIM(RTRIM(op.ProductoCodigo)))
),

/* Estado operativo de cada SolicitudSurtido */
solicitud_estado AS (
    SELECT
        se.SolicitudSurtidoId,
        EsCerrado =
            MAX(
                CASE
                    WHEN se.FechaValidacion IS NOT NULL
                      OR NULLIF(LTRIM(RTRIM(ISNULL(se.Remision, ''))), '') IS NOT NULL
                        THEN 1
                    ELSE 0
                END
            )
    FROM dbo.SurtidoEncabezado se
    GROUP BY
        se.SolicitudSurtidoId
),

/*
   Cierre total de la OV.
   Si todos sus subpedidos ya están cerrados, ya no existe
   compromiso pendiente aunque el surtido físico haya sido menor.
*/
ov_estado_cierre AS (
    SELECT
        PedidoId = sp.OrdenVentaId,
        TotalSubpedidos = COUNT_BIG(*),
        SubpedidosCerrados =
            SUM(
                CASE
                    WHEN ISNULL(se.EsCerrado, 0) = 1 THEN 1
                    ELSE 0
                END
            )
    FROM dbo.Subpedido sp
    INNER JOIN ov
        ON ov.Id = sp.OrdenVentaId
    LEFT JOIN solicitud_estado se
        ON se.SolicitudSurtidoId =
           TRY_CONVERT(
               INT,
               NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
           )
    GROUP BY
        sp.OrdenVentaId
),

/*
   Kilos de subpedidos que ya quedaron cerrados.
   Esto permite manejar correctamente una OV con varios subpedidos:
   sólo queda comprometida la parte que todavía sigue abierta.
*/
ov_cerrado_sku AS (
    SELECT
        PedidoId = sp.OrdenVentaId,
        SKU = UPPER(LTRIM(RTRIM(ISNULL(spp.ProductoCodigo, '')))),
        KgCerrado =
            SUM(
                CAST(
                    ISNULL(spp.KilosCaja, 0)
                    AS DECIMAL(18,4)
                )
            )
    FROM dbo.Subpedido sp
    INNER JOIN ov
        ON ov.Id = sp.OrdenVentaId
    INNER JOIN dbo.SubpedidoProductos spp
        ON spp.SubpedidoId = sp.Id
    INNER JOIN solicitud_estado se
        ON se.SolicitudSurtidoId =
           TRY_CONVERT(
               INT,
               NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
           )
       AND se.EsCerrado = 1
    WHERE
        NULLIF(LTRIM(RTRIM(ISNULL(spp.ProductoCodigo, ''))), '') IS NOT NULL
    GROUP BY
        sp.OrdenVentaId,
        UPPER(LTRIM(RTRIM(ISNULL(spp.ProductoCodigo, ''))))
),

/*
   Pendiente contractual real:
   - OV totalmente cerrada = 0
   - OV parcialmente cerrada = Pedido original menos kilos cerrados
   - el surtido físico se conserva por separado como surtido real
*/
ov_pendiente_sku AS (
    SELECT
        ov.Id,
        ov.Cliente,
        ov.VendedorId,
        ov.Estatus,
        ov.FechaDate,
        p.SKU,

        KgPendiente =
            CAST(
                CASE
                    WHEN
                        ISNULL(ec.TotalSubpedidos, 0) > 0
                        AND ISNULL(ec.SubpedidosCerrados, 0)
                            = ISNULL(ec.TotalSubpedidos, 0)
                        THEN 0

                    WHEN
                        (
                            ISNULL(p.KgPedido, 0)
                            - ISNULL(cs.KgCerrado, 0)
                        ) <= 0
                        THEN 0

                    ELSE
                        (
                            ISNULL(p.KgPedido, 0)
                            - ISNULL(cs.KgCerrado, 0)
                        )
                END
                AS DECIMAL(18,4)
            )

    FROM ov
    INNER JOIN ov_peso_agg p
        ON p.PedidoId = ov.Id
    LEFT JOIN ov_estado_cierre ec
        ON ec.PedidoId = ov.Id
    LEFT JOIN ov_cerrado_sku cs
        ON cs.PedidoId = ov.Id
       AND cs.SKU = p.SKU
),

presupuestos_cedis AS (
    SELECT
        Canal = UPPER(LTRIM(RTRIM(pc.Canal))),
        SKU   = UPPER(LTRIM(RTRIM(pc.ProductoCodigo))),
        Mes   = pc.Mes,
        Anio  = pc.Anio,
        Presupuesto = SUM(pc.PresupuestoAsignado)
    FROM dbo.PresupuestoCedis pc
    GROUP BY
        UPPER(LTRIM(RTRIM(pc.Canal))),
        UPPER(LTRIM(RTRIM(pc.ProductoCodigo))),
        pc.Mes, pc.Anio
),

consumo_cedis_base AS (
    SELECT Canal, SKU, Mes, Anio, SUM(Kg) Kg
    FROM (
        -- OV CEDIS: sólo kilos que siguen pendientes
        SELECT
            Canal = UPPER(LTRIM(RTRIM(cli.U_CANAL))),
            SKU   = ovp.SKU,
            Mes   = MONTH(ovp.FechaDate),
            Anio  = YEAR(ovp.FechaDate),
            Kg    = SUM(CAST(ISNULL(ovp.KgPendiente, 0) AS DECIMAL(18,4)))
        FROM ov_pendiente_sku ovp
        JOIN dbo.ClienteSap cli
            ON cli.Cliente = ovp.Cliente
        WHERE UPPER(LTRIM(RTRIM(cli.U_CANAL))) LIKE 'CEDIS%'
        GROUP BY
            UPPER(LTRIM(RTRIM(cli.U_CANAL))),
            ovp.SKU,
            MONTH(ovp.FechaDate),
            YEAR(ovp.FechaDate)

        UNION ALL

        -- Transferencias
        SELECT
            Canal = UPPER(LTRIM(RTRIM(s.Canal))),
            SKU   = UPPER(td.ProductoCodigo),
            Mes   = MONTH(TRY_CONVERT(date, t.FechaSolicitud)),
            Anio  = YEAR(TRY_CONVERT(date, t.FechaSolicitud)),
            Kg    = SUM(CAST(td.CantidadKg AS DECIMAL(18,4)))
        FROM dbo.Transferencias t
        JOIN dbo.TransferenciaDetalles td ON td.TransferenciaId = t.Id
        JOIN dbo.Series s                 ON s.Sucursal = t.Sucursal
        WHERE t.FechaSolicitud IS NOT NULL
          AND t.Estatus BETWEEN 1 AND 4
          AND UPPER(LTRIM(RTRIM(s.Canal))) LIKE 'CEDIS%'
        GROUP BY
            UPPER(LTRIM(RTRIM(s.Canal))),
            UPPER(td.ProductoCodigo),
            MONTH(TRY_CONVERT(date, t.FechaSolicitud)),
            YEAR(TRY_CONVERT(date, t.FechaSolicitud))
    ) X
    GROUP BY Canal, SKU, Mes, Anio
),

todo_cedis AS (
    SELECT
        'CEDIS' AS Origen,
        pc.Mes,
        pc.Anio,
        CAST(NULL AS NVARCHAR(50)) AS Cliente,
        pc.Canal,
        CAST(NULL AS INT) AS VendedorId,
        pc.SKU,
        pc.Presupuesto,
        ISNULL(cc.Kg,0) AS Kg
    FROM presupuestos_cedis pc
    LEFT JOIN consumo_cedis_base cc
        ON cc.Canal = pc.Canal
       AND cc.SKU   = pc.SKU
       AND cc.Mes   = pc.Mes
       AND cc.Anio  = pc.Anio
),

presupuestos_vendedor AS (
    SELECT
        VendedorId,
        SKU = UPPER(pv.ProductoCodigo),
        Mes = pv.Mes,
        Anio = pv.Anio,
        Presupuesto = SUM(pv.PresupuestoAsignado)
    FROM dbo.PresupuestoVendedor pv
    GROUP BY
        pv.VendedorId,
        UPPER(pv.ProductoCodigo),
        pv.Mes,
        pv.Anio
),

pres_vendedor_x_canal AS (
    SELECT
        cv.Canal,
        pv.SKU,
        pv.Mes,
        pv.Anio,
        PresTotalCanal = SUM(CAST(pv.Presupuesto AS DECIMAL(18,4)))
    FROM presupuestos_vendedor pv
    JOIN canal_vendedores cv
        ON cv.VendedorId = pv.VendedorId
    GROUP BY
        cv.Canal, pv.SKU, pv.Mes, pv.Anio
),

consumo_vendedor_normal AS (
    SELECT
        ovp.VendedorId,
        SKU  = ovp.SKU,
        Mes  = MONTH(ovp.FechaDate),
        Anio = YEAR(ovp.FechaDate),
        Kg   = SUM(CAST(ISNULL(ovp.KgPendiente, 0) AS DECIMAL(18,4)))
    FROM ov_pendiente_sku ovp
    JOIN dbo.ClienteSap c
        ON c.Cliente = ovp.Cliente
       AND ISNULL(UPPER(c.U_CANAL),'') NOT LIKE 'CEDIS%'
    WHERE ovp.VendedorId IS NOT NULL
    GROUP BY
        ovp.VendedorId,
        ovp.SKU,
        MONTH(ovp.FechaDate),
        YEAR(ovp.FechaDate)
),

consumo_vendedor_desde_cedis AS (
    SELECT
        VendedorId = pv.VendedorId,
        SKU        = pv.SKU,
        Mes        = pv.Mes,
        Anio       = pv.Anio,
        Kg = SUM(
            CASE
                WHEN ISNULL(pxc.PresTotalCanal,0) <= 0 THEN 0
                ELSE (cb.Kg * (CAST(pv.Presupuesto AS DECIMAL(18,4)) / pxc.PresTotalCanal))
            END
        )
    FROM presupuestos_vendedor pv
    JOIN canal_vendedores cv
        ON cv.VendedorId = pv.VendedorId
    JOIN pres_vendedor_x_canal pxc
        ON pxc.Canal = cv.Canal
       AND pxc.SKU   = pv.SKU
       AND pxc.Mes   = pv.Mes
       AND pxc.Anio  = pv.Anio
    JOIN consumo_cedis_base cb
        ON cb.Canal = cv.Canal
       AND cb.SKU   = pv.SKU
       AND cb.Mes   = pv.Mes
       AND cb.Anio  = pv.Anio
    GROUP BY
        pv.VendedorId, pv.SKU, pv.Mes, pv.Anio
),

consumo_vendedor_total AS (
    SELECT VendedorId, SKU, Mes, Anio, SUM(Kg) Kg
    FROM (
        SELECT * FROM consumo_vendedor_normal
        UNION ALL
        SELECT * FROM consumo_vendedor_desde_cedis
    ) x
    GROUP BY VendedorId, SKU, Mes, Anio
),

todo_vendedor AS (
    SELECT
        'VENDEDOR' AS Origen,
        pv.Mes,
        pv.Anio,
        CAST(NULL AS NVARCHAR(50)) AS Cliente,
        CAST(NULL AS NVARCHAR(100)) AS Canal,
        pv.VendedorId,
        pv.SKU,
        pv.Presupuesto,
        ISNULL(cv.Kg,0) AS Kg
    FROM presupuestos_vendedor pv
    LEFT JOIN consumo_vendedor_total cv
        ON cv.VendedorId = pv.VendedorId
       AND cv.SKU = pv.SKU
       AND cv.Mes = pv.Mes
       AND cv.Anio = pv.Anio
),

-- ======= surtido (tu lógica) =======
surtido_ov_cedis AS (
    SELECT
        Canal = UPPER(LTRIM(RTRIM(cli.U_CANAL))),
        SKU   = UPPER(sd.Articulo),
        Mes   = MONTH(se.FechaValidacion),
        Anio  = YEAR(se.FechaValidacion),
        KgSurtido = SUM(CAST(sd.Kg AS DECIMAL(18,4)))
    FROM dbo.OrdenVenta o
    JOIN dbo.Subpedido sp           ON sp.OrdenVentaId = o.Id
    JOIN dbo.SurtidoEncabezado se   ON se.SolicitudSurtidoId = sp.U_DocMeat
    JOIN dbo.SurtidoDetalle sd      ON sd.SolicitudSurtidoId = se.SolicitudSurtidoId
    JOIN dbo.ClienteSap cli         ON cli.Cliente = o.Cliente
    WHERE o.Estatus <> 0
      AND se.FechaValidacion IS NOT NULL
      AND UPPER(LTRIM(RTRIM(cli.U_CANAL))) LIKE 'CEDIS%'
    GROUP BY
        UPPER(LTRIM(RTRIM(cli.U_CANAL))),
        UPPER(sd.Articulo),
        MONTH(se.FechaValidacion),
        YEAR(se.FechaValidacion)
),
surtido_transferencias_cedis AS (
    SELECT
        Canal = UPPER(LTRIM(RTRIM(s.Canal))),
        SKU   = UPPER(LTRIM(RTRIM(ts.Sku))),
        Mes   = MONTH(TRY_CONVERT(date, t.FechaSolicitud)),
        Anio  = YEAR(TRY_CONVERT(date, t.FechaSolicitud)),
        KgSurtido = SUM(CAST(ts.KgSurtido AS DECIMAL(18,4)))
    FROM dbo.TransferenciaSurtido ts
    JOIN dbo.Transferencias t ON t.Id = ts.TransferenciaId
    JOIN dbo.Series s         ON s.Sucursal = t.Sucursal
    WHERE t.FechaSolicitud IS NOT NULL
      AND t.Estatus >= 5
      AND ts.KgSurtido > 0
      AND UPPER(LTRIM(RTRIM(s.Canal))) LIKE 'CEDIS%'
    GROUP BY
        UPPER(LTRIM(RTRIM(s.Canal))),
        UPPER(LTRIM(RTRIM(ts.Sku))),
        MONTH(TRY_CONVERT(date, t.FechaSolicitud)),
        YEAR(TRY_CONVERT(date, t.FechaSolicitud))
),
surtido_cedis_base AS (
    SELECT Canal, SKU, Mes, Anio, SUM(KgSurtido) AS KgSurtido
    FROM (
        SELECT Canal, SKU, Mes, Anio, KgSurtido FROM surtido_ov_cedis
        UNION ALL
        SELECT Canal, SKU, Mes, Anio, KgSurtido FROM surtido_transferencias_cedis
    ) x
    GROUP BY Canal, SKU, Mes, Anio
),
surtido_vendedor_desde_cedis AS (
    SELECT
        VendedorId = pv.VendedorId,
        SKU        = pv.SKU,
        Mes        = pv.Mes,
        Anio       = pv.Anio,
        KgSurtido  = SUM(
            CASE
                WHEN ISNULL(pxc.PresTotalCanal,0) <= 0 THEN 0
                ELSE (sb.KgSurtido * (CAST(pv.Presupuesto AS DECIMAL(18,4)) / pxc.PresTotalCanal))
            END
        )
    FROM presupuestos_vendedor pv
    JOIN canal_vendedores cv
        ON cv.VendedorId = pv.VendedorId
    JOIN pres_vendedor_x_canal pxc
        ON pxc.Canal = cv.Canal
       AND pxc.SKU   = pv.SKU
       AND pxc.Mes   = pv.Mes
       AND pxc.Anio  = pv.Anio
    JOIN surtido_cedis_base sb
        ON sb.Canal = cv.Canal
       AND sb.SKU   = pv.SKU
       AND sb.Mes   = pv.Mes
       AND sb.Anio  = pv.Anio
    GROUP BY
        pv.VendedorId, pv.SKU, pv.Mes, pv.Anio
),
surtido_vendedor_total AS (
    SELECT VendedorId, SKU, Mes, Anio, SUM(KgSurtido) KgSurtido
    FROM (
        SELECT * FROM surtido_vendedor_desde_cedis
    ) x
    GROUP BY VendedorId, SKU, Mes, Anio
),
surtido_real AS (
    SELECT
        'CEDIS' AS Origen,
        CAST(NULL AS NVARCHAR(50)) AS Cliente,
        Canal,
        CAST(NULL AS INT) AS VendedorId,
        SKU, Mes, Anio,
        SUM(KgSurtido) AS KgSurtido
    FROM surtido_cedis_base
    GROUP BY Canal, SKU, Mes, Anio

    UNION ALL

    SELECT
        'VENDEDOR',
        CAST(NULL AS NVARCHAR(50)),
        CAST(NULL AS NVARCHAR(100)),
        VendedorId,
        SKU, Mes, Anio,
        SUM(KgSurtido)
    FROM surtido_vendedor_total
    GROUP BY VendedorId, SKU, Mes, Anio
)

SELECT
    t.Origen,
    t.Mes AS MesConsulta,
    t.Anio AS AnioConsulta,
    t.VendedorId,
    t.Canal,
    t.SKU AS ProductoCodigo,
    CAST(t.Presupuesto AS DECIMAL(18,4)) AS PresupuestoAsignado,
    CAST(t.Kg AS DECIMAL(18,4)) AS KgPedidosMes,
    CAST(ISNULL(sr.KgSurtido,0) AS DECIMAL(18,4)) AS KgSurtidoReal,
    CAST(
        CASE
            WHEN t.Presupuesto - ISNULL(t.Kg,0) - ISNULL(sr.KgSurtido,0) < 0 THEN 0
            ELSE t.Presupuesto - ISNULL(t.Kg,0) - ISNULL(sr.KgSurtido,0)
        END
    AS DECIMAL(18,4)) AS DisponibleVenta
FROM (
    -- CEDIS
    SELECT * FROM todo_cedis
    WHERE @EsCanalCedis = 1
      AND Canal = @Canal AND Mes = @Mes AND Anio = @Anio AND SKU = @SkuN

    UNION ALL

    -- VENDEDOR
    SELECT * FROM todo_vendedor
    WHERE @EsCanalCedis = 0
      AND Mes = @Mes AND Anio = @Anio AND SKU = @SkuN
      AND (@VendedorId IS NULL OR VendedorId = @VendedorId)
) t
LEFT JOIN surtido_real sr
    ON sr.Origen = t.Origen
   AND sr.SKU    = t.SKU
   AND sr.Mes    = t.Mes
   AND sr.Anio   = t.Anio
   AND (
        (t.Origen = 'CEDIS'    AND sr.Canal      = t.Canal)
     OR (t.Origen = 'VENDEDOR' AND sr.VendedorId = t.VendedorId)
   )
ORDER BY Origen;";

            var conn = _context.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync(ct);

            var rows = (await conn.QueryAsync<PresupuestoConsumoDto>(
                new CommandDefinition(
                    sql,
                    new
                    {
                        Sku = sku,
                        FechaSolicitud = fechaSolicitud,
                        VendedorIdParam = vendedorId,
                        EsCanalCedis = esCanalCedis ? 1 : 0,
                        CanalParam = (canalCliente ?? "")
                    },
                    cancellationToken: ct
                ))).ToList();

            // ✅ Selección correcta
            if (esCanalCedis)
            {
                var canalUp = (canalCliente ?? "").Trim().ToUpperInvariant();
                return rows.FirstOrDefault(r =>
                    (r.Origen ?? "") == "CEDIS" &&
                    ((r.Canal ?? "").Trim().ToUpperInvariant() == canalUp));
            }

            if (vendedorId.HasValue)
                return rows.FirstOrDefault(r => (r.Origen ?? "") == "VENDEDOR" && r.VendedorId == vendedorId.Value);

            return rows.FirstOrDefault(r => (r.Origen ?? "") == "VENDEDOR");
        }




        // ============================================================
        // FOLIOS DE LOGÍSTICA DISPONIBLES PARA TRANSFERENCIAS
        //
        // La transferencia puede ligarse al mismo folio que ya contiene
        // una o varias OV, siempre que exista capacidad disponible.
        // ============================================================
        [HttpGet("Transferencias/FoliosLogisticaDisponiblesTransferencia")]
        public async Task<IActionResult> FoliosLogisticaDisponiblesTransferencia(
            DateTime fechaSolicitud,
            CancellationToken ct = default)
        {
            if (fechaSolicitud == default)
                return Json(Array.Empty<object>());

            // =========================================================
            // USUARIO ACTUAL
            //
            // En Transferencias NO filtramos por VendedorId.
            // Cada usuario sólo ve los folios de transporte que él mismo
            // creó (LogisticaFolio.UsuarioRegistro).
            // =========================================================
            var usuarioActual =
                (User?.Identity?.Name ?? "")
                .Trim();

            if (string.IsNullOrWhiteSpace(usuarioActual))
            {
                return Unauthorized(new
                {
                    ok = false,
                    mensaje = "No se pudo identificar al usuario actual."
                });
            }

            var usuarioCorto =
                usuarioActual.Contains("\\")
                    ? usuarioActual.Split('\\').Last().Trim()
                    : usuarioActual;

            if (usuarioCorto.Contains("@"))
            {
                usuarioCorto =
                    usuarioCorto.Split('@')[0].Trim();
            }

            var usuarioEmail =
                usuarioActual.Contains("@")
                    ? usuarioActual
                    : $"{usuarioCorto}@carnesg.net";

            var cs =
                _cfg.GetConnectionString(
                    "DefaultConnection"
                );

            if (string.IsNullOrWhiteSpace(cs))
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        mensaje = "No existe DefaultConnection."
                    }
                );
            }

            const string sql = @"
SET NOCOUNT ON;

SELECT
    f.Id,
    f.Folio,
    f.FechaEmbarque,

    ISNULL(
        t.Nombre,
        'TRANSPORTE'
    ) AS TipoTransporte,

    ISNULL(
        f.CapacidadNominalKg,
        ISNULL(
            t.CapacidadNominalKg,
            ISNULL(
                f.CargaSolicitadaKg,
                0
            )
        )
    ) AS CapacidadNominalKg,

    ISNULL(
        f.CapacidadMaximaKg,
        ISNULL(
            t.CapacidadMaximaKg,
            ISNULL(
                f.CargaSolicitadaKg,
                0
            )
        )
    ) AS CapacidadMaximaKg,

    ISNULL(
        doc.KgCargados,
        0
    ) AS KgCargados,

    (
        ISNULL(
            f.CapacidadMaximaKg,
            ISNULL(
                t.CapacidadMaximaKg,
                ISNULL(
                    f.CargaSolicitadaKg,
                    0
                )
            )
        )
        -
        ISNULL(
            doc.KgCargados,
            0
        )
    ) AS KgDisponible,

    ISNULL(
        doc.CantidadDocumentos,
        0
    ) AS CantidadDocumentos,

    ISNULL(
        f.Destino,
        ''
    ) AS Destino,

    ISNULL(
        f.Vendedor,
        ''
    ) AS Vendedor,

    ISNULL(
        f.EstatusLogistico,
        'RESERVADO VENTA'
    ) AS EstatusLogistico

FROM dbo.LogisticaFolio f

LEFT JOIN dbo.LogisticaTipoTransporte t
    ON t.Id =
       f.TipoTransporteId

OUTER APPLY
(
    SELECT
        KgCargados =
            SUM(
                ISNULL(
                    d.Kg,
                    0
                )
            ),

        CantidadDocumentos =
            COUNT(*)

    FROM dbo.LogisticaFolioDocumento d

    WHERE
        d.LogisticaFolioId =
            f.Id

        AND d.Activo =
            1
) doc

WHERE
    CAST(
        f.FechaEmbarque
        AS DATE
    ) =
        @FechaSolicitud

    /* =========================================================
       SEGURIDAD TRANSFERENCIAS:
       SOLO FOLIOS CREADOS POR EL USUARIO ACTUAL

       Se contemplan formatos comunes de autenticación:
       DOMINIO\\usuario, usuario y usuario@carnesg.net.
       ========================================================= */
    AND
    (
        UPPER(
            LTRIM(
                RTRIM(
                    ISNULL(
                        f.UsuarioRegistro,
                        ''
                    )
                )
            )
        ) =
        UPPER(
            LTRIM(
                RTRIM(
                    @UsuarioActual
                )
            )
        )

        OR

        UPPER(
            LTRIM(
                RTRIM(
                    ISNULL(
                        f.UsuarioRegistro,
                        ''
                    )
                )
            )
        ) =
        UPPER(
            LTRIM(
                RTRIM(
                    @UsuarioCorto
                )
            )
        )

        OR

        UPPER(
            LTRIM(
                RTRIM(
                    ISNULL(
                        f.UsuarioRegistro,
                        ''
                    )
                )
            )
        ) =
        UPPER(
            LTRIM(
                RTRIM(
                    @UsuarioEmail
                )
            )
        )

        OR

        UPPER(
            LTRIM(
                RTRIM(
                    ISNULL(
                        f.UsuarioRegistro,
                        ''
                    )
                )
            )
        ) LIKE
            '%\' +
            UPPER(
                LTRIM(
                    RTRIM(
                        @UsuarioCorto
                    )
                )
            )
    )

    AND ISNULL(
        f.Cancelado,
        0
    ) = 0

    AND ISNULL(
        f.CanceladoFletera,
        0
    ) = 0

    AND ISNULL(
        f.EstatusLogistico,
        ''
    ) NOT IN
    (
        'CANCELADO',
        'FLETERA CANCELADA'
    )

    /* Debe quedar capacidad disponible. */
    AND
    (
        ISNULL(
            f.CapacidadMaximaKg,
            ISNULL(
                t.CapacidadMaximaKg,
                ISNULL(
                    f.CargaSolicitadaKg,
                    0
                )
            )
        )
        -
        ISNULL(
            doc.KgCargados,
            0
        )
    ) > 0

ORDER BY
    f.Folio;
";

            var result =
                new List<object>();

            await using var cn =
                new SqlConnection(cs);

            await cn.OpenAsync(ct);

            await using var cmd =
                new SqlCommand(
                    sql,
                    cn
                );

            cmd.Parameters
                .Add(
                    "@FechaSolicitud",
                    SqlDbType.Date
                )
                .Value =
                    fechaSolicitud.Date;

            cmd.Parameters
                .Add(
                    "@UsuarioActual",
                    SqlDbType.NVarChar,
                    150
                )
                .Value =
                    usuarioActual;

            cmd.Parameters
                .Add(
                    "@UsuarioCorto",
                    SqlDbType.NVarChar,
                    150
                )
                .Value =
                    usuarioCorto;

            cmd.Parameters
                .Add(
                    "@UsuarioEmail",
                    SqlDbType.NVarChar,
                    150
                )
                .Value =
                    usuarioEmail;

            await using var rd =
                await cmd.ExecuteReaderAsync(ct);

            while (await rd.ReadAsync(ct))
            {
                result.Add(new
                {
                    id =
                        rd.GetInt32(
                            rd.GetOrdinal("Id")
                        ),

                    folio =
                        rd["Folio"]?.ToString()
                        ?? "",

                    fecha =
                        Convert
                            .ToDateTime(
                                rd["FechaEmbarque"]
                            )
                            .ToString(
                                "yyyy-MM-dd"
                            ),

                    tipoTransporte =
                        rd["TipoTransporte"]?.ToString()
                        ?? "TRANSPORTE",

                    capacidadNominalKg =
                        Convert.ToDecimal(
                            rd["CapacidadNominalKg"]
                        ),

                    capacidadMaximaKg =
                        Convert.ToDecimal(
                            rd["CapacidadMaximaKg"]
                        ),

                    kgCargados =
                        Convert.ToDecimal(
                            rd["KgCargados"]
                        ),

                    kgDisponible =
                        Convert.ToDecimal(
                            rd["KgDisponible"]
                        ),

                    cantidadDocumentos =
                        Convert.ToInt32(
                            rd["CantidadDocumentos"]
                        ),

                    destino =
                        rd["Destino"]?.ToString()
                        ?? "",

                    vendedor =
                        rd["Vendedor"]?.ToString()
                        ?? "",

                    estatus =
                        rd["EstatusLogistico"]?.ToString()
                        ?? ""
                });
            }

            return Json(result);
        }



        // ============================
        // GUARDAR TRANSFERENCIA
        // ============================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Guardar(SolicitudTransferenciaViewModel model, string accion)
        {
            static bool IsAjax(HttpRequest req) =>
                string.Equals(req.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

            // Normalizar acción
            if (string.IsNullOrWhiteSpace(accion)) accion = "salir";
            try { model.Accion = accion; } catch { }
            ModelState.Remove("accion");
            ModelState.Remove("Accion");

            // ==================================================
            // FOLIO DE LOGÍSTICA OPCIONAL
            //
            // Se toma directo del formulario para NO obligarte a
            // modificar SolicitudTransferenciaViewModel.
            // ==================================================
            int? logisticaFolioId = null;

            var logisticaFolioRaw =
                Request.Form["LogisticaFolioId"]
                    .FirstOrDefault();

            if (
                int.TryParse(
                    logisticaFolioRaw,
                    out var logisticaFolioParsed
                )
                &&
                logisticaFolioParsed > 0
            )
            {
                logisticaFolioId =
                    logisticaFolioParsed;
            }

            // FIX Nota requerida (permitir vacía)
            if (model.Productos != null)
            {
                for (int i = 0; i < model.Productos.Count; i++)
                {
                    model.Productos[i].Nota ??= "";
                    ModelState.Remove($"Productos[{i}].Nota");
                }
            }

            // ============================
            // Validaciones mínimas
            // ============================
            var seriesPermitidas = await CargarSeriesCapturaTransferenciaAsync(
                HttpContext.RequestAborted);

            // La lista enviada por el navegador no es una fuente de permisos.
            model.SeriesDisponibles = seriesPermitidas;
            ModelState.Remove(nameof(model.SeriesDisponibles));

            if (string.IsNullOrWhiteSpace(model.Sucursal))
                ModelState.AddModelError(nameof(model.Sucursal), "Selecciona una sucursal.");
            else
            {
                var autorizada = seriesPermitidas.FirstOrDefault(x =>
                    string.Equals(x.Value, model.Sucursal.Trim(),
                        StringComparison.OrdinalIgnoreCase));

                if (autorizada == null)
                    ModelState.AddModelError(nameof(model.Sucursal),
                        "No tienes permiso para solicitar transferencias a esta sucursal.");
                else
                    model.Sucursal = autorizada.Value;
            }

            if (seriesPermitidas.Count == 0)
                ModelState.AddModelError(nameof(model.Sucursal),
                    "No tienes series asignadas para solicitar transferencias.");

            bool tieneAlMenosUnaLineaValida = false;

            if (model.Productos == null || model.Productos.Count == 0)
            {
                ModelState.AddModelError("", "Debes capturar al menos un artículo con cantidad y cajas.");
            }
            else
            {
                for (int i = 0; i < model.Productos.Count; i++)
                {
                    var p = model.Productos[i];

                    // Sólo validamos si hay SKU
                    if (!string.IsNullOrWhiteSpace(p.ProductoCodigo))
                    {
                        if (p.CantidadKg <= 0)
                            ModelState.AddModelError($"Productos[{i}].CantidadKg", "La cantidad (kg) debe ser mayor a 0.");

                        if (p.Cajas <= 0)
                            ModelState.AddModelError($"Productos[{i}].Cajas", "Las cajas deben ser mayores a 0.");

                        if (p.CantidadKg > 0 && p.Cajas > 0)
                            tieneAlMenosUnaLineaValida = true;
                    }
                }

                if (!tieneAlMenosUnaLineaValida)
                    ModelState.AddModelError("", "Debes capturar al menos un artículo con cantidad y cajas mayores a 0.");
            }

            if (!ModelState.IsValid)
            {
                if (IsAjax(Request))
                {
                    var errsDict = ModelState
                        .Where(x => x.Value.Errors.Any())
                        .ToDictionary(
                            k => k.Key,
                            v => v.Value.Errors.Select(e => e.ErrorMessage).ToArray()
                        );

                    var resumen = string.Join("\n", errsDict.Select(kvp =>
                        string.IsNullOrEmpty(kvp.Key)
                            ? string.Join(", ", kvp.Value)
                            : $"{kvp.Key}: {string.Join(", ", kvp.Value)}"));

                    return BadRequest(new
                    {
                        ok = false,
                        errors = errsDict,
                        message = string.IsNullOrWhiteSpace(resumen)
                            ? "Validación incompleta."
                            : resumen
                    });
                }

                model.SeriesDisponibles = await CargarSeriesCapturaTransferenciaAsync(HttpContext.RequestAborted);

                TempData["Error"] = "Revisa la captura de la solicitud.";
                return View("~/Views/Transferencias/TransferenciasCedis.cshtml", model);
            }

            // ==================================================
            // Presupuesto (igual que OV): validar contra DisponibleVenta (SQL)
            // ==================================================
            const decimal TOL = 0.01m;
            var skusSobrePresupuestoSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // ✅ bandera cabecera
            bool requiereAutorizacionPresupuesto = false;

            // Datos de sucursal/canal para el SQL
            string sucursalUp = (model.Sucursal ?? "").Trim().ToUpperInvariant();

            var serieSucursal = await _context.Series
              .AsNoTracking()
              .Where(s => s.Sucursal != null && s.Sucursal.Trim().ToUpper() == sucursalUp)
              .Select(s => new { s.Canal, s.SerieId })
              .FirstOrDefaultAsync(HttpContext.RequestAborted);

            string canalSucursalUp = (serieSucursal?.Canal ?? "").Trim().ToUpperInvariant();
            bool esCanalCedis = canalSucursalUp.StartsWith("CEDIS");

            // Transferencias: normalmente solo validas en modo CEDIS (porque el SQL requiere CanalParam)
            bool sinPresupuesto = serieSucursal != null &&
                (serieSucursal.SerieId == 0 || serieSucursal.SerieId == 1);
            bool aplicarValidacionPresupuesto = !sinPresupuesto && esCanalCedis;

            // En transferencias no hay vendedorId (tu SQL en modo CEDIS lo ignora)
            int? vendedorId = null;

            // Kilos por SKU (por si se repite SKU en la captura)
            var productos = model.Productos ?? new List<SolicitudTransferenciaProductoVM>();

            var kilosPorSku = productos
                .Where(x => !string.IsNullOrWhiteSpace(x.ProductoCodigo) && x.CantidadKg > 0 && x.Cajas > 0)
                .GroupBy(x => (x.ProductoCodigo ?? "").Trim().ToUpperInvariant())
                .ToDictionary(g => g.Key, g => g.Sum(z => z.CantidadKg));

            if (aplicarValidacionPresupuesto && kilosPorSku.Count > 0)
            {
                foreach (var kvp in kilosPorSku)
                {
                    var sku = kvp.Key;
                    var kgPedidoSku = kvp.Value;
                    if (kgPedidoSku <= 0m) continue;

                    var detPres = await ObtenerPresupuestoDetalleAsync(
                        sucursal: model.Sucursal,                 // tu SQL no usa sucursal, pero lo pasas
                        sku: sku,
                        fechaSolicitud: model.FechaSolicitud,
                        vendedorId: vendedorId,                   // null
                        esCanalCedis: true,                       // modo CEDIS
                        canalCliente: canalSucursalUp,            // ✅ CANAL de la sucursal (Series.Canal)
                        ct: HttpContext.RequestAborted
                    );

                    // ✅ Igual que OV: si no hay fila/presupuesto -> FAIL-OPEN (no autorizar)
                    if (detPres == null || detPres.DisponibleVenta == null)
                        continue;

                    var disp = detPres.DisponibleVenta.Value;

                    if (disp <= 0m || kgPedidoSku > (disp + TOL))
                    {
                        requiereAutorizacionPresupuesto = true;
                        skusSobrePresupuestoSet.Add(sku);


                    }
                }
            }

            var skusSobrePresupuesto = skusSobrePresupuestoSet.ToList();

            // ==================================================
            // Armado de DETALLE (sin usar p.Presupuesto del grid)
            // ==================================================
            var detalles = new List<TransferenciaDetalle>();

            if (model.Productos != null)
            {
                foreach (var p in model.Productos
                             .Where(p => !string.IsNullOrWhiteSpace(p.ProductoCodigo)
                                      && p.CantidadKg > 0
                                      && p.Cajas > 0))
                {
                    var sku = (p.ProductoCodigo ?? "").Trim().ToUpperInvariant();

                    var det = new TransferenciaDetalle
                    {
                        ProductoCodigo = sku,
                        ProductoNombre = SoloNombreProducto(p.ProductoNombre, sku).ToUpperInvariant(),
                        CantidadKg = p.CantidadKg,
                        Nota = p.Nota ?? "",
                        Cajas = Math.Max(1, (int)Math.Ceiling(p.Cajas)),

                        // ✅ SIEMPRE false AL GUARDAR (tu regla actual)
                        //AutorizacionPresupuestoLinea = false
                        AutorizacionPresupuestoLinea = true
                    };

                    detalles.Add(det);
                }
            }

            if (detalles.Count == 0)
            {
                if (IsAjax(Request))
                    return BadRequest(new { ok = false, message = "No hay líneas válidas para guardar." });

                ModelState.AddModelError("", "No hay líneas válidas para guardar.");
                model.SeriesDisponibles = await CargarSeriesCapturaTransferenciaAsync(HttpContext.RequestAborted);
                return View("~/Views/Transferencias/TransferenciasCedis.cshtml", model);
            }

            decimal totalKgTransferencia =
                detalles.Sum(x => x.CantidadKg);

            await using var tx = await _context.Database.BeginTransactionAsync();
            try
            {
                // ============================
                // 1) Cabecera con consecutivo TEMPORAL
                // ============================
                // 36 caracteres -> recortamos a 20 para que quepa en NVARCHAR(20)
                string consecutivoTemporal = $"TMP-{Guid.NewGuid():N}".Substring(0, 20);

                // Estatus:
                // 1 = normal, 2 = requiere autorización de presupuesto

                //int estatusTransferencia = requiereAutorizacionPresupuesto ? 2 : 1;
                int estatusTransferencia = 1;

                var ent = new Transferencia
                {
                    Consecutivo = consecutivoTemporal,
                    Sucursal = model.Sucursal,
                    FechaSolicitud = model.FechaSolicitud,
                    Observacion = model.Observacion,
                    FechaCreacion = DateTime.Now,
                    Estatus = estatusTransferencia,
                    UsuarioSolicita = User?.Identity?.Name ?? "",
                    Detalles = detalles,

                    // Si tienes este campo y lo usas:
                    // AutorizacionPresupuesto = !requiereAutorizacionPresupuesto
                };

                _context.Transferencias.Add(ent);
                await _context.SaveChangesAsync(); // ya tenemos ent.Id

                // ============================
                // 2) Folio definitivo con el Id
                // ============================
                ent.Consecutivo = $"TRANSF-{ent.Id:D7}";

                const int maxIntentos = 2;
                for (int intento = 1; intento <= maxIntentos; intento++)
                {
                    try
                    {
                        _context.Transferencias.Update(ent);
                        await _context.SaveChangesAsync();
                        break;
                    }
                    catch (DbUpdateException ex) when (EsDuplicadoConsecutivo(ex))
                    {
                        ent.Consecutivo = $"TRANSF-{ent.Id:D7}-{intento}";
                        if (intento == maxIntentos) throw;
                    }
                }

                // ==================================================
                // 3) LIGAR TRANSFERENCIA AL FOLIO DE TRANSPORTE
                //
                // Es opcional para NO romper tu flujo actual.
                // Si el usuario seleccionó un folio, se valida de nuevo
                // en SQL con bloqueo para evitar sobrecargar el camión.
                // ==================================================
                if (
                    logisticaFolioId.HasValue &&
                    logisticaFolioId.Value > 0
                )
                {
                    var usuarioLogistica =
                        (User?.Identity?.Name ?? "")
                        .Trim();

                    if (string.IsNullOrWhiteSpace(usuarioLogistica))
                    {
                        throw new InvalidOperationException(
                            "No se pudo identificar al usuario actual para validar el folio de transporte."
                        );
                    }

                    var usuarioLogisticaCorto =
                        usuarioLogistica.Contains("\\")
                            ? usuarioLogistica.Split('\\').Last().Trim()
                            : usuarioLogistica;

                    if (usuarioLogisticaCorto.Contains("@"))
                    {
                        usuarioLogisticaCorto =
                            usuarioLogisticaCorto.Split('@')[0].Trim();
                    }

                    var usuarioLogisticaEmail =
                        usuarioLogistica.Contains("@")
                            ? usuarioLogistica
                            : $"{usuarioLogisticaCorto}@carnesg.net";

                    _ =
                        await _context.Database
                            .ExecuteSqlInterpolatedAsync(
                                $@"
SET NOCOUNT ON;

DECLARE @Existe BIT = 0;
DECLARE @CapacidadMaximaKg DECIMAL(18,2) = 0;
DECLARE @KgCargados DECIMAL(18,2) = 0;


/* =========================================================
   BLOQUEAR FOLIO PARA EVITAR SOBRECARGA CONCURRENTE
   ========================================================= */

SELECT
    @Existe = 1,

    @CapacidadMaximaKg =
        ISNULL(
            f.CapacidadMaximaKg,
            ISNULL(
                t.CapacidadMaximaKg,
                ISNULL(
                    f.CargaSolicitadaKg,
                    0
                )
            )
        )

FROM dbo.LogisticaFolio f
WITH
(
    UPDLOCK,
    HOLDLOCK
)

LEFT JOIN dbo.LogisticaTipoTransporte t
    ON t.Id =
       f.TipoTransporteId

WHERE
    f.Id =
        {logisticaFolioId.Value}

    AND CAST(
        f.FechaEmbarque
        AS DATE
    ) =
        {model.FechaSolicitud.Date}

    /* =========================================================
       SEGURIDAD:
       EL FOLIO DEBE HABER SIDO CREADO POR EL USUARIO ACTUAL
       ========================================================= */
    AND
    (
        UPPER(LTRIM(RTRIM(ISNULL(f.UsuarioRegistro, '')))) =
            UPPER(LTRIM(RTRIM({usuarioLogistica})))

        OR

        UPPER(LTRIM(RTRIM(ISNULL(f.UsuarioRegistro, '')))) =
            UPPER(LTRIM(RTRIM({usuarioLogisticaCorto})))

        OR

        UPPER(LTRIM(RTRIM(ISNULL(f.UsuarioRegistro, '')))) =
            UPPER(LTRIM(RTRIM({usuarioLogisticaEmail})))

        OR

        UPPER(LTRIM(RTRIM(ISNULL(f.UsuarioRegistro, '')))) LIKE
            '%\' + UPPER(LTRIM(RTRIM({usuarioLogisticaCorto})))
    )

    AND ISNULL(
        f.Cancelado,
        0
    ) = 0

    AND ISNULL(
        f.CanceladoFletera,
        0
    ) = 0

    AND ISNULL(
        f.EstatusLogistico,
        ''
    ) NOT IN
    (
        'CANCELADO',
        'FLETERA CANCELADA'
    );


IF @Existe = 0
BEGIN
    THROW 50011,
        'El folio de transporte no existe, no fue creado por tu usuario, está cancelado o no corresponde a la fecha de la transferencia.',
        1;
END;


IF @CapacidadMaximaKg <= 0
BEGIN
    THROW 50012,
        'El folio de transporte no tiene una capacidad máxima válida.',
        1;
END;


/* =========================================================
   EVITAR DUPLICAR LA MISMA TRANSFERENCIA
   ========================================================= */

IF EXISTS
(
    SELECT 1
    FROM dbo.LogisticaFolioDocumento
    WHERE
        TipoDocumento =
            'TRANSFERENCIA'

        AND DocumentoId =
            {ent.Id}

        AND Activo =
            1
)
BEGIN
    THROW 50013,
        'La transferencia ya está ligada a un folio de transporte.',
        1;
END;


/* =========================================================
   KG YA CARGADOS
   ========================================================= */

SELECT
    @KgCargados =
        ISNULL(
            SUM(
                ISNULL(
                    d.Kg,
                    0
                )
            ),
            0
        )
FROM dbo.LogisticaFolioDocumento d
WHERE
    d.LogisticaFolioId =
        {logisticaFolioId.Value}

    AND d.Activo =
        1;


/* =========================================================
   VALIDACIÓN DE CAPACIDAD
   ========================================================= */

IF
(
    @KgCargados
    +
    {totalKgTransferencia}
)
>
@CapacidadMaximaKg
BEGIN
    DECLARE @Mensaje NVARCHAR(2048);

    SET @Mensaje =
        CONCAT(
            'No se puede ligar la transferencia porque excede la capacidad del transporte. ',
            'Capacidad máxima: ',
            CONVERT(
                VARCHAR(30),
                CAST(
                    @CapacidadMaximaKg
                    AS DECIMAL(18,2)
                )
            ),
            ' kg. Ya cargados: ',
            CONVERT(
                VARCHAR(30),
                CAST(
                    @KgCargados
                    AS DECIMAL(18,2)
                )
            ),
            ' kg. Disponible: ',
            CONVERT(
                VARCHAR(30),
                CAST(
                    @CapacidadMaximaKg
                    -
                    @KgCargados
                    AS DECIMAL(18,2)
                )
            ),
            ' kg. Transferencia: ',
            CONVERT(
                VARCHAR(30),
                CAST(
                    {totalKgTransferencia}
                    AS DECIMAL(18,2)
                )
            ),
            ' kg.'
        );

    THROW 50014,
        @Mensaje,
        1;
END;


/* =========================================================
   INSERTAR LA TRANSFERENCIA EN EL FOLIO
   ========================================================= */

INSERT INTO dbo.LogisticaFolioDocumento
(
    LogisticaFolioId,
    TipoDocumento,
    DocumentoId,
    DocumentoConsecutivo,
    Kg,
    ClienteCodigo,
    ClienteNombre,
    Ruta,
    Presentacion,
    Activo,
    UsuarioRegistro,
    FechaRegistro
)
VALUES
(
    {logisticaFolioId.Value},
    'TRANSFERENCIA',
    {ent.Id},
    {ent.Consecutivo ?? $"TRANSF-{ent.Id:D7}"},
    {totalKgTransferencia},
    {"TRANSFERENCIA"},
    {model.Sucursal ?? ""},
    {model.Sucursal ?? ""},
    {"TRANSFERENCIA"},
    1,
    {usuarioLogistica},
    SYSDATETIME()
);


/* =========================================================
   ACTUALIZAR TOTAL ACUMULADO DEL FOLIO
   ========================================================= */

UPDATE dbo.LogisticaFolio
SET
    KgOrdenVenta =
        @KgCargados
        +
        {totalKgTransferencia},

    EstatusLogistico =
        CASE
            WHEN NULLIF(
                LTRIM(
                    RTRIM(
                        ISNULL(
                            Fletera,
                            ''
                        )
                    )
                ),
                ''
            ) IS NOT NULL
                THEN 'ASIGNADO'
            ELSE 'PENDIENTE FLETERA'
        END,

    UsuarioModificacion =
        {usuarioLogistica},

    FechaModificacion =
        SYSDATETIME()

WHERE
    Id =
        {logisticaFolioId.Value};
",
                                HttpContext.RequestAborted
                            );
                }


                await tx.CommitAsync();

                var redirect = accion == "nuevo"
                    ? Url.Action(nameof(TransferenciasCedis))
                    : Url.Action("Inicio", "Home");

                // Respuesta AJAX: mandamos SKUs sobre presupuesto
                if (IsAjax(Request))
                    //return Ok(new
                    //{
                    //    ok = true,
                    //    folio = ent.Consecutivo,
                    //    redirect,
                    //    sobrePresupuesto = requiereAutorizacionPresupuesto,
                    //    skusSobrePresupuesto
                    //});
                    return Ok(new
                    {
                        ok = true,
                        folio = ent.Consecutivo,
                        redirect,
                        sobrePresupuesto = false,
                        skusSobrePresupuesto = new List<string>(),
                        logisticaFolioId = logisticaFolioId
                    });

                // Mensajes para vista normal
                if (requiereAutorizacionPresupuesto && skusSobrePresupuesto.Any())
                {
                    TempData["Warning"] =
                        $"Transferencia guardada con folio {ent.Consecutivo}, " +
                        $"pero se superó el disponible o no existe en: {string.Join(", ", skusSobrePresupuesto)}. " +
                        "Queda en estatus 2 (pendiente de autorización).";
                }
                else
                {
                    TempData["Success"] = $"Transferencia guardada con folio {ent.Consecutivo}.";
                }

                return Redirect(redirect!);
            }
            catch (DbUpdateException ex)
            {
                await tx.RollbackAsync();

                var detalle = ex.InnerException?.Message ?? ex.Message;

                if (IsAjax(Request))
                    return StatusCode(500, new
                    {
                        ok = false,
                        message = $"Error BD al guardar la transferencia: {detalle}"
                    });

                ModelState.AddModelError("", $"Error BD al guardar la transferencia: {detalle}");
            }
            catch (SqlException ex)
                when (
                    ex.Number >= 50011 &&
                    ex.Number <= 50014
                )
            {
                await tx.RollbackAsync();

                if (IsAjax(Request))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        message = ex.Message
                    });
                }

                ModelState.AddModelError(
                    "",
                    ex.Message
                );
            }
            catch (Exception)
            {
                await tx.RollbackAsync();

                if (IsAjax(Request))
                    return StatusCode(500, new { ok = false, message = "Error inesperado al guardar la transferencia." });

                ModelState.AddModelError("", "Error inesperado al guardar la transferencia.");
            }

            // Si llega aquí es porque algo tronó y devolvemos la vista con el modelo
            model.SeriesDisponibles = await CargarSeriesCapturaTransferenciaAsync(HttpContext.RequestAborted);

            return View("~/Views/Transferencias/TransferenciasCedis.cshtml", model);
        }












        // Igualito al de OV
        private static bool EsDuplicadoConsecutivo(DbUpdateException ex)
        {
            return ex.InnerException is SqlException sqlEx
                && (sqlEx.Number == 2601 || sqlEx.Number == 2627);
        }








        // Autocomplete de productos (TRANSFERENCIAS)
        [HttpGet]
        public async Task<IActionResult> BuscarProductosAutocomplete(string term)
        {
            term = (term ?? "").Trim();
            if (term.Length == 0)
                return Json(Array.Empty<object>());

            var productos = await _sap.BuscarProductosAsync(term)
                            ?? new List<ProductoViewModel>();

            var resultado = productos.Select(p => new
            {
                // Lo que ve el usuario en el autocomplete
                label = $"{(p.ItemCode ?? "").ToUpper()} ({(p.ItemName ?? "").ToUpper()})",

                // Lo que usamos como SKU
                value = (p.ItemCode ?? "").ToUpper(),

                // 👇 Muy importante: promedio de kg por caja (U_KilosCaja mapeado a KilosCaja)
                kilosCaja = p.KilosCaja
            });

            return Json(resultado);
        }


        [HttpGet("Transferencias/PresupuestoDisponible")]
        public async Task<IActionResult> PresupuestoDisponible(
            string sucursal,
            string sku,
            DateTime fechaSolicitud,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(sucursal) ||
                string.IsNullOrWhiteSpace(sku))
            {
                return BadRequest("Sucursal y SKU son requeridos.");
            }

            var permitidas = await CargarSeriesCapturaTransferenciaAsync(ct);
            if (!permitidas.Any(x => string.Equals(x.Value, sucursal.Trim(),
                    StringComparison.OrdinalIgnoreCase)))
                return StatusCode(403, new { message = "Sucursal no autorizada." });

            var excepciones = ViewBag.SucursalesSinPresupuesto as string[] ?? Array.Empty<string>();
            if (excepciones.Contains(sucursal.Trim().ToUpperInvariant()))
                return Json(new
                {
                    presupuesto = 0m,
                    disponible = 0m,
                    factorCaja = 0m,
                    aplicaPresupuesto = false
                });

            const string sql = @"
        SET NOCOUNT ON;

        DECLARE
            @Canal       NVARCHAR(100),
            @Mes         INT,
            @Anio        INT,
            @SkuN        NVARCHAR(100),
            @FechaInicio DATE,
            @FechaFin    DATE;

        SET @SkuN = UPPER(LTRIM(RTRIM(@Sku)));

        SET @Mes = MONTH(@FechaSolicitud);
        SET @Anio = YEAR(@FechaSolicitud);

        SET @FechaInicio = DATEFROMPARTS(@Anio, @Mes, 1);
        SET @FechaFin = DATEADD(MONTH, 1, @FechaInicio);


        /* ============================================================
           1. CANAL DE LA SUCURSAL
           ============================================================ */
        SELECT TOP (1)
            @Canal = UPPER(LTRIM(RTRIM(ISNULL(s.Canal, ''))))
        FROM dbo.Series s WITH (NOLOCK)
        WHERE
               UPPER(LTRIM(RTRIM(ISNULL(s.Sucursal, ''))))
                   = UPPER(LTRIM(RTRIM(@Sucursal)))
            OR UPPER(LTRIM(RTRIM(ISNULL(s.NombreSerie, ''))))
                   = UPPER(LTRIM(RTRIM(@Sucursal)))
        ORDER BY
            CASE
                WHEN UPPER(LTRIM(RTRIM(ISNULL(s.Sucursal, ''))))
                     = UPPER(LTRIM(RTRIM(@Sucursal)))
                    THEN 0
                ELSE 1
            END,
            UPPER(LTRIM(RTRIM(ISNULL(s.Canal, ''))));


        /*
         * Si la sucursal no tiene canal, regresamos ceros.
         */
        IF NULLIF(@Canal, '') IS NULL
        BEGIN
            SELECT
                CAST(0 AS DECIMAL(18,4)) AS PresupuestoAsignado,
                CAST(0 AS DECIMAL(18,4)) AS KgPedidosMes,
                CAST(0 AS DECIMAL(18,4)) AS KgSurtidoReal,
                CAST(0 AS DECIMAL(18,4)) AS KgDevoluciones,
                CAST(0 AS DECIMAL(18,4)) AS DisponibleVenta,
                CAST(NULL AS NVARCHAR(100)) AS Canal;

            RETURN;
        END;


        /* ============================================================
           2. PRESUPUESTO DEL CANAL
           ============================================================

           Regla:
           1) Si existe PresupuestoCedis para CANAL + SKU + MES + AÑO,
              ese es el presupuesto que manda.
           2) Si NO existe presupuesto CEDIS para ese SKU, hacemos fallback
              al total de PresupuestoVendedor de los vendedores ligados
              a ese mismo canal.

           Esto replica la lógica de prioriza CEDIS / fallback vendedor
           que ya utilizas en el disponible comercial.
           ============================================================ */
        DECLARE @PresupuestoCedis DECIMAL(18,4) = 0;
        DECLARE @PresupuestoVendedoresCanal DECIMAL(18,4) = 0;
        DECLARE @Presupuesto DECIMAL(18,4) = 0;
        DECLARE @OrigenPresupuesto NVARCHAR(30) = 'SIN PRESUPUESTO';

        SELECT
            @PresupuestoCedis =
                ISNULL(
                    SUM(
                        CAST(
                            ISNULL(pc.PresupuestoAsignado, 0)
                            AS DECIMAL(18,4)
                        )
                    ),
                    0
                )
        FROM dbo.PresupuestoCedis pc WITH (NOLOCK)
        WHERE
            UPPER(LTRIM(RTRIM(ISNULL(pc.Canal, '')))) = @Canal
            AND UPPER(LTRIM(RTRIM(ISNULL(pc.ProductoCodigo, '')))) = @SkuN
            AND pc.Mes = @Mes
            AND pc.Anio = @Anio;


        /*
         * Fallback:
         * sumar UNA sola vez cada vendedor perteneciente al canal.
         * Se usa DISTINCT para que un vendedor con varios clientes
         * no duplique su presupuesto.
         */
        ;WITH VendedoresCanal AS
        (
            SELECT DISTINCT
                c.VendedorId
            FROM dbo.ClienteSap c WITH (NOLOCK)
            WHERE
                c.VendedorId IS NOT NULL
                AND UPPER(LTRIM(RTRIM(ISNULL(c.U_CANAL, '')))) = @Canal
        )
        SELECT
            @PresupuestoVendedoresCanal =
                ISNULL(
                    SUM(
                        CAST(
                            ISNULL(pv.PresupuestoAsignado, 0)
                            AS DECIMAL(18,4)
                        )
                    ),
                    0
                )
        FROM dbo.PresupuestoVendedor pv WITH (NOLOCK)
        INNER JOIN VendedoresCanal vc
            ON vc.VendedorId = pv.VendedorId
        WHERE
            pv.Mes = @Mes
            AND pv.Anio = @Anio
            AND UPPER(LTRIM(RTRIM(ISNULL(pv.ProductoCodigo, '')))) = @SkuN;


        /*
         * Prioridad CEDIS.
         */
        IF @PresupuestoCedis > 0
        BEGIN
            SET @Presupuesto = @PresupuestoCedis;
            SET @OrigenPresupuesto = 'CEDIS';
        END
        ELSE IF @PresupuestoVendedoresCanal > 0
        BEGIN
            SET @Presupuesto = @PresupuestoVendedoresCanal;
            SET @OrigenPresupuesto = 'VENDEDORES CANAL';
        END;


        /* ============================================================
           3. ÓRDENES DE VENTA DEL MES / CANAL / SKU
           ============================================================ */
        ;WITH
        ClientesCanal AS
        (
            SELECT DISTINCT
                Cliente =
                    UPPER(LTRIM(RTRIM(ISNULL(c.Cliente, ''))))
            FROM dbo.ClienteSap c WITH (NOLOCK)
            WHERE
                UPPER(LTRIM(RTRIM(ISNULL(c.U_CANAL, '')))) = @Canal
        ),

        OV AS
        (
            SELECT
                o.Id,
                o.Estatus,
                Cliente =
                    UPPER(LTRIM(RTRIM(ISNULL(o.Cliente, ''))))
            FROM dbo.OrdenVenta o WITH (NOLOCK)
            INNER JOIN dbo.Series ser WITH (NOLOCK)
                ON ser.NombreSerie = o.Serie
            INNER JOIN ClientesCanal cc
                ON cc.Cliente =
                   UPPER(LTRIM(RTRIM(ISNULL(o.Cliente, ''))))
            WHERE
                o.FechaEntrega >= @FechaInicio
                AND o.FechaEntrega < @FechaFin

                /*
                 * Se incluyen 1..6.
                 * El pendiente se determina por el estado real de cierre
                 * de las solicitudes, no por la diferencia física surtida.
                 */
                AND o.Estatus BETWEEN 1 AND 6

                /*
                 * La disponibilidad comercial que estás usando como referencia
                 * corresponde a las OV de MATRIZ.
                 */
                AND ser.Sucursal = 'MATRIZ'
        ),

        OVPeso AS
        (
            SELECT
                op.PedidoId,

                KgPedido =
                    SUM(
                        CAST(
                            ISNULL(op.Peso, 0)
                            AS DECIMAL(18,4)
                        )
                    )
            FROM dbo.OrdenVentaProducto op WITH (NOLOCK)
            INNER JOIN OV o
                ON o.Id = op.PedidoId
            WHERE
                UPPER(LTRIM(RTRIM(ISNULL(op.ProductoCodigo, '')))) = @SkuN

                /*
                 * IMPORTANTE:
                 * productos eliminados de la OV no consumen disponible.
                 */
                AND ISNULL(op.Eliminado, 0) = 0
            GROUP BY
                op.PedidoId
        ),

        SolicitudEstado AS
        (
            SELECT
                se.SolicitudSurtidoId,

                EsCerrado =
                    MAX(
                        CASE
                            WHEN se.FechaValidacion IS NOT NULL
                              OR NULLIF(LTRIM(RTRIM(ISNULL(se.Remision, ''))), '') IS NOT NULL
                                THEN 1
                            ELSE 0
                        END
                    )

            FROM dbo.SurtidoEncabezado se WITH (NOLOCK)

            GROUP BY
                se.SolicitudSurtidoId
        ),

        EstadoOV AS
        (
            SELECT
                PedidoId = sp.OrdenVentaId,
                TotalSubpedidos = COUNT_BIG(*),

                SubpedidosCerrados =
                    SUM(
                        CASE
                            WHEN ISNULL(se.EsCerrado, 0) = 1 THEN 1
                            ELSE 0
                        END
                    )

            FROM dbo.Subpedido sp WITH (NOLOCK)

            INNER JOIN OV o
                ON o.Id = sp.OrdenVentaId

            LEFT JOIN SolicitudEstado se
                ON se.SolicitudSurtidoId =
                   TRY_CONVERT(
                       INT,
                       NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
                   )

            GROUP BY
                sp.OrdenVentaId
        ),

        CerradoSku AS
        (
            SELECT
                PedidoId = sp.OrdenVentaId,

                KgCerrado =
                    SUM(
                        CAST(
                            ISNULL(spp.KilosCaja, 0)
                            AS DECIMAL(18,4)
                        )
                    )

            FROM dbo.Subpedido sp WITH (NOLOCK)

            INNER JOIN OV o
                ON o.Id = sp.OrdenVentaId

            INNER JOIN dbo.SubpedidoProductos spp WITH (NOLOCK)
                ON spp.SubpedidoId = sp.Id

            INNER JOIN SolicitudEstado se
                ON se.SolicitudSurtidoId =
                   TRY_CONVERT(
                       INT,
                       NULLIF(LTRIM(RTRIM(sp.U_DocMeat)), '')
                   )
               AND se.EsCerrado = 1

            WHERE
                UPPER(LTRIM(RTRIM(ISNULL(spp.ProductoCodigo, '')))) = @SkuN

            GROUP BY
                sp.OrdenVentaId
        ),

        OVPendiente AS
        (
            SELECT
                o.Id,

                KgPendiente =
                    CAST(
                        CASE
                            WHEN
                                ISNULL(e.TotalSubpedidos, 0) > 0
                                AND ISNULL(e.SubpedidosCerrados, 0)
                                    = ISNULL(e.TotalSubpedidos, 0)
                                THEN 0

                            WHEN
                                (
                                    ISNULL(p.KgPedido, 0)
                                    - ISNULL(c.KgCerrado, 0)
                                ) <= 0
                                THEN 0

                            ELSE
                                (
                                    ISNULL(p.KgPedido, 0)
                                    - ISNULL(c.KgCerrado, 0)
                                )
                        END
                        AS DECIMAL(18,4)
                    )

            FROM OV o

            INNER JOIN OVPeso p
                ON p.PedidoId = o.Id

            LEFT JOIN EstadoOV e
                ON e.PedidoId = o.Id

            LEFT JOIN CerradoSku c
                ON c.PedidoId = o.Id
        ),

        /* ============================================================
           4. SURTIDO DE TRANSFERENCIAS AGRUPADO
           ============================================================ */
        TransferenciaSurtidoAgg AS
        (
            SELECT
                ts.TransferenciaId,

                KgSurtido =
                    SUM(
                        CAST(
                            ISNULL(ts.KgSurtido, 0)
                            AS DECIMAL(18,4)
                        )
                    )
            FROM dbo.TransferenciaSurtido ts WITH (NOLOCK)
            WHERE
                UPPER(LTRIM(RTRIM(ISNULL(ts.Sku, '')))) = @SkuN
            GROUP BY
                ts.TransferenciaId
        ),

        /* ============================================================
           5. TRANSFERENCIAS PENDIENTES
           ============================================================ */
        TransferenciasPendientes AS
        (
            SELECT
                t.Id,

                KgPendiente =
                    SUM(
                        CAST(
                            CASE
                                WHEN
                                    (
                                        ISNULL(td.CantidadKg, 0)
                                        - ISNULL(tsa.KgSurtido, 0)
                                    ) < 0
                                    THEN 0
                                ELSE
                                    (
                                        ISNULL(td.CantidadKg, 0)
                                        - ISNULL(tsa.KgSurtido, 0)
                                    )
                            END
                            AS DECIMAL(18,4)
                        )
                    )
            FROM dbo.Transferencias t WITH (NOLOCK)
            INNER JOIN dbo.TransferenciaDetalles td WITH (NOLOCK)
                ON td.TransferenciaId = t.Id
            INNER JOIN dbo.Series s WITH (NOLOCK)
                ON s.Sucursal = t.Sucursal
            LEFT JOIN TransferenciaSurtidoAgg tsa
                ON tsa.TransferenciaId = t.Id
            WHERE
                t.FechaSolicitud >= @FechaInicio
                AND t.FechaSolicitud < @FechaFin
                AND t.Estatus BETWEEN 1 AND 4
                AND UPPER(LTRIM(RTRIM(ISNULL(s.Canal, '')))) = @Canal
                AND UPPER(LTRIM(RTRIM(ISNULL(td.ProductoCodigo, '')))) = @SkuN
            GROUP BY
                t.Id
        ),

        /* ============================================================
           6. SURTIDO REAL OV
              Se imputa por MES DE VALIDACIÓN.
           ============================================================ */
        SurtidoRealOV AS
        (
            SELECT
                KgSurtido =
                    SUM(
                        CAST(
                            ISNULL(sd.Kg, 0)
                            AS DECIMAL(18,4)
                        )
                    )
            FROM dbo.OrdenVenta o WITH (NOLOCK)
            INNER JOIN dbo.Series ser WITH (NOLOCK)
                ON ser.NombreSerie = o.Serie
            INNER JOIN dbo.ClienteSap cli WITH (NOLOCK)
                ON UPPER(LTRIM(RTRIM(ISNULL(cli.Cliente, ''))))
                 = UPPER(LTRIM(RTRIM(ISNULL(o.Cliente, ''))))
            INNER JOIN dbo.Subpedido sp WITH (NOLOCK)
                ON sp.OrdenVentaId = o.Id
            INNER JOIN dbo.SurtidoEncabezado se WITH (NOLOCK)
                ON se.SolicitudSurtidoId = sp.U_DocMeat
            INNER JOIN dbo.SurtidoDetalle sd WITH (NOLOCK)
                ON sd.SolicitudSurtidoId = se.SolicitudSurtidoId
            WHERE
                o.Estatus <> 0
                AND se.FechaValidacion >= @FechaInicio
                AND se.FechaValidacion < @FechaFin
                AND ser.Sucursal = 'MATRIZ'
                AND UPPER(LTRIM(RTRIM(ISNULL(cli.U_CANAL, '')))) = @Canal
                AND UPPER(LTRIM(RTRIM(ISNULL(sd.Articulo, '')))) = @SkuN
        ),

        /* ============================================================
           7. SURTIDO REAL DE TRANSFERENCIAS
              Se mantiene la misma regla del reporte:
              transferencias en estatus >= 5.
           ============================================================ */
        SurtidoRealTransferencias AS
        (
            SELECT
                KgSurtido =
                    SUM(
                        CAST(
                            ISNULL(ts.KgSurtido, 0)
                            AS DECIMAL(18,4)
                        )
                    )
            FROM dbo.TransferenciaSurtido ts WITH (NOLOCK)
            INNER JOIN dbo.Transferencias t WITH (NOLOCK)
                ON t.Id = ts.TransferenciaId
            INNER JOIN dbo.Series s WITH (NOLOCK)
                ON s.Sucursal = t.Sucursal
            WHERE
                t.FechaSolicitud >= @FechaInicio
                AND t.FechaSolicitud < @FechaFin
                AND t.Estatus >= 5
                AND ISNULL(ts.KgSurtido, 0) > 0
                AND UPPER(LTRIM(RTRIM(ISNULL(s.Canal, '')))) = @Canal
                AND UPPER(LTRIM(RTRIM(ISNULL(ts.Sku, '')))) = @SkuN
        ),

        /* ============================================================
           8. DEVOLUCIONES
              Se suman nuevamente al disponible.
           ============================================================ */
        Devoluciones AS
        (
            SELECT
                KgDevolucion =
                    SUM(
                        CAST(
                            ISNULL(d.Peso, 0)
                            AS DECIMAL(18,4)
                        )
                    )
            FROM dbo.DevolucionMeat d WITH (NOLOCK)
            INNER JOIN dbo.ClienteSap cli WITH (NOLOCK)
                ON UPPER(LTRIM(RTRIM(ISNULL(cli.Cliente, ''))))
                 = UPPER(LTRIM(RTRIM(ISNULL(d.CodigoSap, ''))))
            WHERE
                d.FechaDevolucion >= @FechaInicio
                AND d.FechaDevolucion < @FechaFin
                AND UPPER(LTRIM(RTRIM(ISNULL(cli.U_CANAL, '')))) = @Canal
                AND UPPER(LTRIM(RTRIM(ISNULL(d.Articulo, '')))) = @SkuN
                AND EXISTS
                (
                    SELECT 1
                    FROM dbo.Subpedido sp WITH (NOLOCK)
                    WHERE sp.U_DocMeat = d.SolicitudSurtidoId
                )
        ),

        /* ============================================================
           9. TOTALES
           ============================================================ */
        Totales AS
        (
            SELECT
                KgPedidosOV =
                    ISNULL(
                        (
                            SELECT SUM(ISNULL(x.KgPendiente, 0))
                            FROM OVPendiente x
                        ),
                        0
                    ),

                KgPedidosTransferencias =
                    ISNULL(
                        (
                            SELECT SUM(ISNULL(x.KgPendiente, 0))
                            FROM TransferenciasPendientes x
                        ),
                        0
                    ),

                KgSurtidoOV =
                    ISNULL(
                        (
                            SELECT TOP (1) ISNULL(x.KgSurtido, 0)
                            FROM SurtidoRealOV x
                        ),
                        0
                    ),

                KgSurtidoTransferencias =
                    ISNULL(
                        (
                            SELECT TOP (1) ISNULL(x.KgSurtido, 0)
                            FROM SurtidoRealTransferencias x
                        ),
                        0
                    ),

                KgDevoluciones =
                    ISNULL(
                        (
                            SELECT TOP (1) ISNULL(x.KgDevolucion, 0)
                            FROM Devoluciones x
                        ),
                        0
                    )
        )

        SELECT
            PresupuestoAsignado =
                CAST(@Presupuesto AS DECIMAL(18,4)),

            KgPedidosMes =
                CAST(
                    t.KgPedidosOV
                    + t.KgPedidosTransferencias
                    AS DECIMAL(18,4)
                ),

            KgSurtidoReal =
                CAST(
                    t.KgSurtidoOV
                    + t.KgSurtidoTransferencias
                    AS DECIMAL(18,4)
                ),

            KgDevoluciones =
                CAST(
                    t.KgDevoluciones
                    AS DECIMAL(18,4)
                ),

            DisponibleVenta =
                CAST(
                    CASE
                        WHEN
                            (
                                @Presupuesto

                                - (
                                    t.KgPedidosOV
                                    + t.KgPedidosTransferencias
                                  )

                                - (
                                    t.KgSurtidoOV
                                    + t.KgSurtidoTransferencias
                                  )

                                + t.KgDevoluciones
                            ) < 0
                            THEN 0

                        ELSE
                            (
                                @Presupuesto

                                - (
                                    t.KgPedidosOV
                                    + t.KgPedidosTransferencias
                                  )

                                - (
                                    t.KgSurtidoOV
                                    + t.KgSurtidoTransferencias
                                  )

                                + t.KgDevoluciones
                            )
                    END
                    AS DECIMAL(18,4)
                ),

            Canal =
                @Canal,

            PresupuestoCedis =
                CAST(@PresupuestoCedis AS DECIMAL(18,4)),

            PresupuestoVendedoresCanal =
                CAST(@PresupuestoVendedoresCanal AS DECIMAL(18,4)),

            OrigenPresupuesto =
                @OrigenPresupuesto
        FROM Totales t

        OPTION (RECOMPILE);
        ";

            var conn = _context.Database.GetDbConnection();
            var shouldClose =
                conn.State == System.Data.ConnectionState.Closed;

            try
            {
                if (shouldClose)
                    await conn.OpenAsync(ct);

                /*
                 * Usamos dynamic para que este método sea reemplazable sin obligarte
                 * a modificar PresupuestoConsumoDto si todavía no tiene alguno de
                 * los campos de diagnóstico.
                 */
                dynamic row = await conn.QuerySingleAsync(
                    new CommandDefinition(
                        sql,
                        new
                        {
                            Sucursal = sucursal.Trim(),
                            Sku = sku.Trim(),
                            FechaSolicitud = fechaSolicitud.Date
                        },
                        commandTimeout: 120,
                        cancellationToken: ct
                    )
                );

                decimal presupuesto =
                    Convert.ToDecimal(row.PresupuestoAsignado ?? 0m);

                decimal pedidosMes =
                    Convert.ToDecimal(row.KgPedidosMes ?? 0m);

                decimal surtidoReal =
                    Convert.ToDecimal(row.KgSurtidoReal ?? 0m);

                decimal devoluciones =
                    Convert.ToDecimal(row.KgDevoluciones ?? 0m);

                decimal disponible =
                    Convert.ToDecimal(row.DisponibleVenta ?? 0m);

                decimal presupuestoCedis =
                    Convert.ToDecimal(row.PresupuestoCedis ?? 0m);

                decimal presupuestoVendedoresCanal =
                    Convert.ToDecimal(row.PresupuestoVendedoresCanal ?? 0m);

                string origenPresupuesto =
                    Convert.ToString(row.OrigenPresupuesto ?? "") ?? "";

                string canal =
                    Convert.ToString(row.Canal ?? "") ?? "";

                /*
                 * La vista ya espera:
                 *   data.presupuesto
                 *   data.disponible
                 *   data.factorCaja (opcional)
                 *
                 * factorCaja queda en 0 aquí porque la propia vista ya conserva
                 * kilosCaja/factorCaja desde el autocomplete del producto.
                 */
                return Ok(new
                {
                    presupuesto,
                    disponible,

                    /*
                     * Diagnóstico: permite comparar rápidamente contra el reporte.
                     * No rompe la vista; JavaScript ignora campos adicionales.
                     */
                    pedidosMes,
                    surtidoReal,
                    devoluciones,

                    /*
                     * Diagnóstico para comprobar de dónde salió el presupuesto.
                     */
                    canal,
                    presupuestoCedis,
                    presupuestoVendedoresCanal,
                    origenPresupuesto,

                    enPresupuesto = presupuesto > 0m,
                    factorCaja = 0m
                });
            }
            finally
            {
                if (shouldClose &&
                    conn.State != System.Data.ConnectionState.Closed)
                {
                    await conn.CloseAsync();
                }
            }
        }

        private static (string raw, string username, string usernameEmail) NormalizeLoginTr(string? identityName)
        {
            var raw = (identityName ?? string.Empty).Trim();
            var username = raw.Contains("\\") ? raw.Split("\\").Last() : raw;
            var usernameEmail = username.Contains("@") ? username : $"{username}@carnesg.net";

            return (raw, username, usernameEmail);
        }

        private async Task<(bool IgnoraFiltroSerieTransferencias, List<string> Sucursales)> ObtenerPermisoSucursalesTransferenciasAsync(CancellationToken ct = default)
        {
            var (raw, username, usernameEmail) = NormalizeLoginTr(User?.Identity?.Name);

            var usuario = await _context.UsuarioSQL
                .AsNoTracking()
                .Where(u => u.Activo
                    && (
                        u.Usuario == raw ||
                        u.Usuario == username ||
                        u.Usuario == usernameEmail ||
                        u.Nombre == raw ||
                        u.Nombre == username
                    ))
                .Select(u => new
                {
                    u.Id,
                    u.IgnoraFiltroSerieTransferencias
                })
                .FirstOrDefaultAsync(ct);

            // Se respeta tu comportamiento actual:
            // si no encuentra usuario SQL, no restringe por serie.
            if (usuario == null)
                return (false, new List<string>());

            // ✅ Privilegio especial:
            // si está activo, regresamos sin sucursales para que NO aplique filtro.
            if (usuario.IgnoraFiltroSerieTransferencias)
                return (true, new List<string>());

            var sucursalesDb = await (
                from us in _context.UsuarioSeries.AsNoTracking()
                join s in _context.Series.AsNoTracking()
                    on us.SerieId equals s.Id
                where us.UsuarioId == usuario.Id
                   && s.Sucursal != null
                   && s.Sucursal != ""
                select s.Sucursal
            )
            .Distinct()
            .ToListAsync(ct);

            var sucursales = sucursalesDb
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim().ToUpper())
                .Distinct()
                .ToList();

            return (false, sucursales);
        }


        [HttpGet("Transferencias/TransferenciasSucursal")]
        public async Task<IActionResult> TransferenciasSucursal(TransferenciasFiltroVM filtro, string Export)
        {
            // Base query
            IQueryable<Transferencia> q = _context.Transferencias
                .AsNoTracking()
                .Include(t => t.Detalles);

            // =====================================================
            // SEGURIDAD POR SERIES ASIGNADAS AL USUARIO
            // UsuarioSerie -> Series -> Sucursal
            // Si el usuario tiene series configuradas, solo ve esas sucursales.
            // Si no tiene series configuradas, ve todo.
            // =====================================================
            var permisoSeriesTransferencias = await ObtenerPermisoSucursalesTransferenciasAsync(HttpContext.RequestAborted);
            var sucursalesPermitidasUsuario = permisoSeriesTransferencias.Sucursales;

            if (!permisoSeriesTransferencias.IgnoraFiltroSerieTransferencias && sucursalesPermitidasUsuario.Any())
            {
                q = q.Where(t =>
                    t.Sucursal != null &&
                    sucursalesPermitidasUsuario.Contains(t.Sucursal.Trim().ToUpper())
                );
            }

            // ===== Filtros por fecha (usando FechaSolicitud) =====
            if (filtro.Desde.HasValue)
            {
                var desde = filtro.Desde.Value.Date;
                q = q.Where(t => t.FechaSolicitud >= desde);
            }

            if (filtro.Hasta.HasValue)
            {
                var hasta = filtro.Hasta.Value.Date.AddDays(1); // incluye todo el día
                q = q.Where(t => t.FechaSolicitud < hasta);
            }


            // ===== Filtro sucursal MULTI desde tabla Series =====
            // El filtro usa Series.Sucursal: MONTERREY, MERIDA, CANCUN, etc.
            // También soporta si alguna transferencia trae guardado el NombreSerie: Mty, Merida, CANCUN, etc.
            if (filtro.SucursalesSeleccionadas != null && filtro.SucursalesSeleccionadas.Any())
            {
                var sucs = filtro.SucursalesSeleccionadas
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim().ToUpper())
                    .Distinct()
                    .ToList();

                var seriesRelacionadas = await _context.Series
                    .AsNoTracking()
                    .Where(s => s.Sucursal != null && sucs.Contains(s.Sucursal.Trim().ToUpper()))
                    .Select(s => s.NombreSerie.Trim().ToUpper())
                    .Distinct()
                    .ToListAsync();

                q = q.Where(t =>
                    sucs.Contains((t.Sucursal ?? "").Trim().ToUpper()) ||
                    seriesRelacionadas.Contains((t.Sucursal ?? "").Trim().ToUpper())
                );
            }
            else if (!string.IsNullOrWhiteSpace(filtro.Sucursal))
            {
                var suc = filtro.Sucursal.Trim().ToUpper();

                var seriesRelacionadas = await _context.Series
                    .AsNoTracking()
                    .Where(s => s.Sucursal != null && s.Sucursal.Trim().ToUpper() == suc)
                    .Select(s => s.NombreSerie.Trim().ToUpper())
                    .Distinct()
                    .ToListAsync();

                q = q.Where(t =>
                    (t.Sucursal ?? "").Trim().ToUpper() == suc ||
                    seriesRelacionadas.Contains((t.Sucursal ?? "").Trim().ToUpper())
                );
            }

            // ===== Filtro estatus MULTI =====
            if (filtro.EstatusSeleccionados != null && filtro.EstatusSeleccionados.Any())
            {
                q = q.Where(t => filtro.EstatusSeleccionados.Contains(t.Estatus));
            }
            else if (filtro.Estatus.HasValue)
            {
                var est = filtro.Estatus.Value;
                q = q.Where(t => t.Estatus == est);
            }

            // ===== Filtro buscar (Consecutivo / SKU / Observacion) =====
            if (!string.IsNullOrWhiteSpace(filtro.Buscar))
            {
                var term = filtro.Buscar.Trim().ToUpper();

                q = q.Where(t =>
                    t.Consecutivo.ToUpper().Contains(term) ||
                    (t.Observacion ?? "").ToUpper().Contains(term) ||
                    t.Detalles.Any(d =>
                        d.ProductoCodigo.ToUpper().Contains(term) ||
                        (d.ProductoNombre ?? "").ToUpper().Contains(term)
                    )
                );
            }

            // Proyección al VM
            var queryListado = q
      .OrderBy(t => t.Consecutivo)
      .Select(t => new TransferenciaListadoVM
      {
          Id = t.Id,
          Consecutivo = t.Consecutivo,
          FechaSolicitud = t.FechaSolicitud,
          FechaCreacion = t.FechaCreacion,
          SucursalCodigo = t.Sucursal,
          SucursalNombre = t.Sucursal,
          // NUEVO: PLANTA DE SURTIDO
          PlantaSurtido = t.PlantaSurtido,
          Observacion = t.Observacion ?? "",

          TotalCajas = t.Detalles.Sum(d => d.Cajas),
          TotalKg = t.Detalles.Sum(d => d.CantidadKg),

          Estatus = t.Estatus,
          UsuarioSolicita = t.UsuarioSolicita
      });

            var resultados = await queryListado.ToListAsync();



            // ============================================================
            //  EXPORTAR A EXCEL / CSV SI EXPORT != null
            // ============================================================
            if (!string.IsNullOrWhiteSpace(Export))
            {
                var datos = resultados
                    .Where(t => t.Estatus != 0)   // ✅ OMITIR CANCELADAS
                    .ToList();

                var ids = datos.Select(d => d.Id).ToList();

                var detalles = await (
                    from d in _context.TransferenciaDetalles.AsNoTracking()
                    join art in _context.ArticuloSap.AsNoTracking()
                        on d.ProductoCodigo equals art.ProductoCodigo
                    where ids.Contains(d.TransferenciaId)
                    select new
                    {
                        d.TransferenciaId,
                        d.ProductoCodigo,
                        d.ProductoNombre,
                        d.CantidadKg,
                        Cajas = d.Cajas == 0 ? 0m : d.Cajas,
                        d.Nota,
                        Master = art.U_MASTER
                    }
                ).ToListAsync();

                var detPorTr = detalles
                    .GroupBy(d => d.TransferenciaId)
                    .ToDictionary(g => g.Key, g => g.ToList());

                // ============================================================
                //  XLSX
                // ============================================================
                if (Export.Equals("xlsx", StringComparison.OrdinalIgnoreCase))
                {
                    using var wb = new ClosedXML.Excel.XLWorkbook();
                    var ws = wb.Worksheets.Add("Transferencias");

                    int row = 1;

                    // Headers (como tu screenshot)
                    ws.Cell(row, 1).Value = "FechaDocumento";
                    ws.Cell(row, 2).Value = "Pedido";
                    ws.Cell(row, 3).Value = "Realizado Por";
                    ws.Cell(row, 4).Value = "Sucursal";
                    ws.Cell(row, 5).Value = "Sku";
                    ws.Cell(row, 6).Value = "Producto";
                    ws.Cell(row, 7).Value = "Master";
                    ws.Cell(row, 8).Value = "CajasSolicitadas";
                    ws.Cell(row, 9).Value = "KgSolicitados";
                    ws.Cell(row, 10).Value = "Precio";
                    ws.Cell(row, 11).Value = "FechaSolicitud";
                    ws.Cell(row, 12).Value = "Sucursal2";
                    ws.Cell(row, 13).Value = "Comentario";

                    ws.Range(row, 1, row, 13).Style.Font.Bold = true;
                    row++;

                    foreach (var t in datos)
                    {
                        // ✅ Tus reglas:
                        // Cliente = Sucursal  -> columna 4
                        // Ruta = Sucursal     -> columna 12
                        // FechaSolicitud      -> columna 11
                        var fechaDocumento = t.FechaCreacion;                  // Ajusta si tienes otro campo
                        var pedido = t.Consecutivo ?? "";
                        var realizadoPor = t.UsuarioSolicita ?? "";
                        var sucursal = t.SucursalNombre ?? t.SucursalNombre ?? ""; // usa el que exista en tu VM
                        var fechaSolicitud = t.FechaSolicitud;                 // <-- IMPORTANTE (la “de solicitud”)

                        // Si no tiene detalles, fila “cabecera”
                        if (!detPorTr.TryGetValue(t.Id, out var listaDet) || listaDet.Count == 0)
                        {
                            ws.Cell(row, 1).Value = fechaDocumento;
                            ws.Cell(row, 2).Value = pedido;
                            ws.Cell(row, 3).Value = realizadoPor;
                            ws.Cell(row, 4).Value = sucursal;
                            // 5-10 vacías
                            ws.Cell(row, 11).Value = fechaSolicitud;
                            ws.Cell(row, 12).Value = sucursal; // Sucursal2 = sucursal
                            ws.Cell(row, 13).Value = t.Observacion ?? "";
                            row++;
                            continue;
                        }

                        // Una fila por detalle
                        foreach (var d in listaDet)
                        {
                            ws.Cell(row, 1).Value = fechaDocumento;
                            ws.Cell(row, 2).Value = pedido;
                            ws.Cell(row, 3).Value = realizadoPor;
                            ws.Cell(row, 4).Value = sucursal;
                            ws.Cell(row, 5).Value = d.ProductoCodigo ?? "";
                            ws.Cell(row, 6).Value = SoloNombreProducto(d.ProductoNombre, d.ProductoCodigo);
                            ws.Cell(row, 7).Value = d.Master;
                            ws.Cell(row, 8).Value = d.Cajas;       // entero
                            ws.Cell(row, 9).Value = d.CantidadKg;  // decimal

                            // Precio (si no aplica aún, vacío)
                            ws.Cell(row, 10).Value = "";

                            // FechaSolicitud (en lugar de FechaEmbarcar)
                            ws.Cell(row, 11).Value = fechaSolicitud;

                            // Ruta = Sucursal (Sucursal2)
                            ws.Cell(row, 12).Value = sucursal;

                            // Comentario
                            ws.Cell(row, 13).Value = d.Nota ?? "";

                            ws.Cell(row, 8).Style.NumberFormat.Format = "0";
                            ws.Cell(row, 9).Style.NumberFormat.Format = "0.00";

                            row++;
                        }
                    }

                    ws.Columns().AdjustToContents();

                    using var stream = new MemoryStream();
                    wb.SaveAs(stream);
                    var bytes = stream.ToArray();
                    var fileName = $"Transferencias_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";

                    return File(
                        fileContents: bytes,
                        contentType: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                        fileDownloadName: fileName
                    );
                }

                // ============================================================
                //  CSV
                // ============================================================
                if (Export.Equals("csv", StringComparison.OrdinalIgnoreCase))
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("FechaDocumento;Pedido;Realizado Por;Sucursal;Sku;Producto;Master;CajasSolicitadas;KgSolicitados;Precio;FechaSolicitud;Sucursal2;Comentario");

                    foreach (var t in datos)
                    {
                        var fechaDocumento = t.FechaCreacion?.ToString("dd/MM/yyyy HH:mm") ?? "";
                        var pedido = t.Consecutivo ?? "";
                        var realizadoPor = (t.UsuarioSolicita ?? "").Replace(";", ",");
                        var sucursal = ((t.SucursalNombre ?? t.SucursalCodigo) ?? "").Replace(";", ",");
                        var fechaSolicitud = t.FechaSolicitud?.ToString("dd/MM/yyyy HH:mm") ?? "";

                        if (!detPorTr.TryGetValue(t.Id, out var listaDet) || listaDet.Count == 0)
                        {
                            sb.AppendLine(string.Join(";", new[]
                            {
                    fechaDocumento,
                    pedido,
                    realizadoPor,
                    sucursal,
                    "", "", "", "", "", "",                 // 5-10 vacías
                    fechaSolicitud,
                    sucursal,                               // Sucursal2
                    (t.Observacion ?? "").Replace(";", ",")
                }));
                            continue;
                        }

                        foreach (var d in listaDet)
                        {
                            var sku = (d.ProductoCodigo ?? "").Replace(";", ",");
                            var producto = SoloNombreProducto(d.ProductoNombre, d.ProductoCodigo).Replace(";", ",");
                            var master = (Convert.ToString(d.Master) ?? "").Replace(";", ",");
                            var cajas = d.Cajas.ToString("0");
                            var kg = d.CantidadKg.ToString("0.00");
                            var precio = ""; // si aplica después
                            var comentario = (d.Nota ?? "").Replace(";", ",");

                            sb.AppendLine(string.Join(";", new[]
                            {
                    fechaDocumento,
                    pedido,
                    realizadoPor,
                    sucursal,
                    sku,
                    producto,
                    master,
                    cajas,
                    kg,
                    precio,
                    fechaSolicitud,
                    sucursal,      // Sucursal2
                    comentario
                }));
                        }
                    }

                    var bytes = Encoding.UTF8.GetBytes(sb.ToString());
                    var fileName = $"Transferencias_{DateTime.Now:yyyyMMdd_HHmm}.csv";
                    return File(bytes, "text/csv", fileName);
                }
            }













            // ============================================================
            //  SI NO ES EXPORT, RENDERIZAMOS LA VISTA NORMAL
            // ============================================================
            var querySucursales = _context.Series
         .AsNoTracking()
         .Where(s => s.Sucursal != null && s.Sucursal.Trim() != "");

            if (!permisoSeriesTransferencias.IgnoraFiltroSerieTransferencias && sucursalesPermitidasUsuario.Any())
            {
                querySucursales = querySucursales
                    .Where(s => sucursalesPermitidasUsuario.Contains(s.Sucursal.Trim().ToUpper()));
            }

            var sucursales = await querySucursales
                .Select(s => s.Sucursal.Trim())
                .Distinct()
                .OrderBy(s => s)
                .Select(s => new SucursalVM
                {
                    Codigo = s,
                    Nombre = s
                })
                .ToListAsync();

            filtro.Sucursales = sucursales;
            filtro.Resultados = resultados;

            return View(filtro);


        }


        private async Task<bool> PuedeCambiarPlantaSurtidoAsync(int id, string? sucursal, CancellationToken ct)
        {
            if (User.Identity?.IsAuthenticated != true) return false;
            var permiso = await ObtenerPermisoSucursalesTransferenciasAsync(ct);
            if (!permiso.IgnoraFiltroSerieTransferencias &&
                !permiso.Sucursales.Contains((sucursal ?? "").Trim().ToUpperInvariant())) return false;

            var cn = _context.Database.GetDbConnection();
            if (cn.State != ConnectionState.Open) await cn.OpenAsync(ct);
            return await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(*) FROM dbo.Transferencias t
WHERE t.Id = @id AND t.Estatus IN (1,2,3)
AND (SELECT COUNT(*) FROM dbo.Series s WHERE UPPER(LTRIM(RTRIM(s.Sucursal))) = UPPER(LTRIM(RTRIM(t.Sucursal)))) = 1
AND NOT EXISTS (SELECT 1 FROM dbo.TransferenciaScanEtiqueta d WHERE d.TransferenciaId = t.Id)
AND NOT EXISTS (SELECT 1 FROM dbo.TransferenciaSyncJob j WHERE j.TransferenciaId = t.Id)
AND NOT EXISTS (SELECT 1 FROM dbo.TransferenciaSurtido d WHERE d.TransferenciaId = t.Id AND (ISNULL(d.KgSurtido,0) <> 0 OR ISNULL(d.CajasSurtidas,0) <> 0))
AND NOT EXISTS (SELECT 1 FROM dbo.LogisticaFolioDocumento d WHERE d.DocumentoId = t.Id AND d.TipoDocumento = 'TRANSFERENCIA' AND d.Activo = 1)
AND NOT EXISTS (SELECT 1 FROM dbo.Series s WHERE UPPER(LTRIM(RTRIM(s.Sucursal))) = UPPER(LTRIM(RTRIM(t.Sucursal))) AND s.SerieId IN (0,1));",
                new { id }, transaction: _context.Database.CurrentTransaction?.GetDbTransaction(), cancellationToken: ct)) == 1;
        }

        public sealed class CambiarPlantaSurtidoReq
        {
            public int TransferenciaId { get; set; }
            public string? PlantaSurtido { get; set; }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ActualizarPlantaSurtido([FromBody] CambiarPlantaSurtidoReq req, CancellationToken ct)
        {
            if (req == null || req.TransferenciaId <= 0)
                return BadRequest(new { ok = false, msg = "Solicitud invalida." });
            var planta = (req.PlantaSurtido ?? "").Trim().ToUpperInvariant();
            if (planta != "P1" && planta != "TIF")
                return BadRequest(new { ok = false, msg = "Selecciona PLANTA 1 o TIF." });
            await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var cn = _context.Database.GetDbConnection();
            var tr = await cn.QuerySingleOrDefaultAsync<Transferencia>(new CommandDefinition(@"
SELECT Id, Sucursal, Estatus, PlantaSurtido FROM dbo.Transferencias WITH (UPDLOCK,HOLDLOCK) WHERE Id = @id;",
                new { id = req.TransferenciaId }, transaction: tx.GetDbTransaction(), cancellationToken: ct));
            if (tr == null) return NotFound(new { ok = false, msg = "Transferencia no encontrada." });
            if (!await PuedeCambiarPlantaSurtidoAsync(tr.Id, tr.Sucursal, ct))
                return Conflict(new { ok = false, msg = "Cambio bloqueado: revisa permisos, estatus, etiquetas, Job, transporte o direccion entre plantas." });
            var filas = await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Transferencias SET PlantaSurtido = @planta WHERE Id = @id;",
                new { planta, id = tr.Id }, transaction: tx.GetDbTransaction(), cancellationToken: ct));
            if (filas != 1) return Conflict(new { ok = false, msg = "No se actualizo la transferencia." });
            await tx.CommitAsync(ct);
            return Ok(new { ok = true, plantaSurtido = planta });
        }

        // GET: /Transferencias/DetalleApi?id=22
        [HttpGet]
        public async Task<IActionResult> DetalleApi(int id)
        {
            var t = await _context.Transferencias
                .AsNoTracking()
                .Include(x => x.Detalles)
                .FirstOrDefaultAsync(x => x.Id == id);

            if (t == null)
                return NotFound();

            var puedeCambiarPlanta = await PuedeCambiarPlantaSurtidoAsync(t.Id, t.Sucursal, HttpContext.RequestAborted);

            var header = new
            {
                plantaSurtido = t.PlantaSurtido,
                puedeCambiarPlanta,
                id = t.Id,
                consecutivo = t.Consecutivo ?? "",
                sucursal = t.Sucursal ?? "",
                sucursalNombre = t.Sucursal ?? "",
                fechaSolicitud = t.FechaSolicitud,
                usuarioSolicita = t.UsuarioSolicita ?? "",
                estatus = t.Estatus,
                observacion = t.Observacion ?? ""
            };

            var conn = _context.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            // ===== 1) Confirmado real desde PedidosTransferenciaDetalle =====
            var confirmados = (await conn.QueryAsync<(int DetalleIdOriginal, decimal KgConf, int CajasConf)>(@"
        SELECT b.TransferenciaDetalleIdOriginal,
               ISNULL(SUM(b.CantidadKg), 0) AS KgConf,
               ISNULL(SUM(b.Cajas),      0) AS CajasConf
        FROM dbo.PedidosTransferencia a
        INNER JOIN dbo.PedidosTransferenciaDetalle b ON a.Id = b.PedidoTransferenciaId
        WHERE a.TransferenciaId = @id
        GROUP BY b.TransferenciaDetalleIdOriginal;",
                new { id })).ToList();

            var confPorDetalleId = confirmados.ToDictionary(x => x.DetalleIdOriginal, x => x);

            // ===== 2) Líneas pedido + confirmado =====
            var lineas = t.Detalles
                .OrderBy(d => d.Id)
                .Select(d =>
                {
                    confPorDetalleId.TryGetValue(d.Id, out var conf);
                    return new
                    {
                        productoCodigo = (d.ProductoCodigo ?? "").Trim().ToUpper(),
                        productoNombre = d.ProductoNombre ?? "",
                        cantidadKg = d.CantidadKg,
                        cajas = d.Cajas,
                        kgConfirmadas = conf.KgConf,     // viene de PedidosTransferenciaDetalle
                        cajasConfirmadas = conf.CajasConf,  // viene de PedidosTransferenciaDetalle
                        presupuesto = 0m,
                        disponible = 0m,
                        nota = d.Nota ?? ""
                    };
                })
                .ToList();

            // ===== 3) Surtido real =====
            var surt = (await conn.QueryAsync<(string Sku, decimal KgSurtido, int CajasSurtidas)>(@"
        SELECT UPPER(LTRIM(RTRIM(Sku))) AS Sku,
               ISNULL(KgSurtido,   0)  AS KgSurtido,
               ISNULL(CajasSurtidas,0) AS CajasSurtidas
        FROM dbo.TransferenciaSurtido
        WHERE TransferenciaId = @id;",
                new { id })).ToList();

            // ===== 4) Escaneo =====
            var scans = (await conn.QueryAsync<(string Sku, int Etiquetas, decimal KgEscaneado)>(@"
        SELECT UPPER(LTRIM(RTRIM(Sku))) AS Sku,
               COUNT(1)                        AS Etiquetas,
               ISNULL(SUM(ISNULL(Kg, 0)), 0)  AS KgEscaneado
        FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = @id
        GROUP BY UPPER(LTRIM(RTRIM(Sku)));",
                new { id })).ToList();

            // ===== 5) Pedido / Confirmado agrupado por SKU =====
            var pedidoPorSku = lineas
                .GroupBy(x => x.productoCodigo)
                .ToDictionary(g => g.Key, g => new
                {
                    KgPedido = g.Sum(z => z.cantidadKg),
                    CajasPedido = g.Sum(z => z.cajas),
                    KgConfirmadas = g.Sum(z => z.kgConfirmadas),
                    CajasConfirmadas = g.Sum(z => z.cajasConfirmadas)
                });

            var surtPorSku = surt.ToDictionary(x => x.Sku, x => x);
            var scanPorSku = scans.ToDictionary(x => x.Sku, x => x);

            var allSkus = new HashSet<string>(pedidoPorSku.Keys);
            foreach (var x in surtPorSku.Keys) allSkus.Add(x);
            foreach (var x in scanPorSku.Keys) allSkus.Add(x);

            // ===== 6) Comparativo por SKU =====
            var surtido = allSkus
                .OrderBy(x => x)
                .Select(sku =>
                {
                    pedidoPorSku.TryGetValue(sku, out var ped);
                    surtPorSku.TryGetValue(sku, out var sur);
                    scanPorSku.TryGetValue(sku, out var sc);

                    return new
                    {
                        sku,
                        kgPedido = ped?.KgPedido ?? 0m,
                        cajasPedido = ped?.CajasPedido ?? 0m,
                        kgConfirmadas = ped?.KgConfirmadas ?? 0m,
                        cajasConfirmadas = ped?.CajasConfirmadas ?? 0m,
                        kgSurtido = sur.KgSurtido,
                        cajasSurtidas = sur.CajasSurtidas,
                        etiquetas = sc.Etiquetas,
                        kgEscaneado = sc.KgEscaneado
                    };
                })
                .ToList();

            return Ok(new
            {
                header,
                lineas,
                surtido
            });
        }


        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ActualizarFechaSolicitud([FromBody] ActualizarFechaSolicitudReq req)
        {
            if (req == null || req.transferenciaId <= 0)
                return BadRequest(new { ok = false, msg = "Solicitud inválida." });

            if (string.IsNullOrWhiteSpace(req.fechaSolicitud))
                return BadRequest(new { ok = false, msg = "Fecha inválida." });

            // Parse estricto yyyy-MM-dd (input type="date")
            if (!DateTime.TryParseExact(req.fechaSolicitud, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                        DateTimeStyles.None, out var fecha))
                return BadRequest(new { ok = false, msg = "Formato de fecha inválido. Usa yyyy-MM-dd." });

            // Traer transferencia
            var tr = await _context.Transferencias.FirstOrDefaultAsync(x => x.Id == req.transferenciaId);
            if (tr == null)
                return NotFound(new { ok = false, msg = "Transferencia no encontrada." });

            // ✅ Regla negocio: solo Pendiente (1). Ajusta si quieres permitir otros.
            if (tr.Estatus != 1 && tr.Estatus != 2)
                return Ok(new { ok = false, msg = "No permitido en este estatus." });

            // =========================================================
            // SI YA ESTÁ LIGADA A TRANSPORTE, LA FECHA DEBE COINCIDIR
            // =========================================================
            var connLogistica =
                _context.Database
                    .GetDbConnection();

            if (connLogistica.State != ConnectionState.Open)
            {
                await connLogistica.OpenAsync(
                    HttpContext.RequestAborted
                );
            }

            var fechaFolioLogistica =
                await connLogistica
                    .QueryFirstOrDefaultAsync<DateTime?>(
                        new CommandDefinition(
                            @"
SELECT TOP (1)
    CAST(
        f.FechaEmbarque
        AS DATE
    )
FROM dbo.LogisticaFolioDocumento d
INNER JOIN dbo.LogisticaFolio f
    ON f.Id =
       d.LogisticaFolioId
WHERE
    d.TipoDocumento =
        'TRANSFERENCIA'
    AND d.DocumentoId =
        @TransferenciaId
    AND d.Activo =
        1;
",
                            new
                            {
                                TransferenciaId =
                                    tr.Id
                            },
                            cancellationToken:
                                HttpContext.RequestAborted
                        )
                    );

            if (
                fechaFolioLogistica.HasValue &&
                fechaFolioLogistica.Value.Date != fecha.Date
            )
            {
                return BadRequest(new
                {
                    ok = false,
                    msg =
                        $"La transferencia está ligada a un transporte con fecha " +
                        $"{fechaFolioLogistica.Value:dd/MM/yyyy}. " +
                        "Primero debes quitar o cambiar el folio de transporte."
                });
            }

            // Guardar (si tu campo es DateTime? ajusta según tu entidad)
            tr.FechaSolicitud = fecha;

            await _context.SaveChangesAsync();

            return Ok(new { ok = true, msg = "Fecha actualizada." });
        }








        // GET https://localhost:7171/Transferencias/OTransferencia?id=1000
        [HttpGet("Transferencias/OTransferencia")]
        public async Task<IActionResult> OTransferencia(int id)
        {
            // id aquí sigue siendo TransferenciaId (como en tu URL)
            var pedido = await _context.PedidosTransferencia
                .AsNoTracking()
                .Include(p => p.Detalles)
                .FirstOrDefaultAsync(p => p.TransferenciaId == id && p.Estatus != 4);

            if (pedido == null)
                return NotFound("PedidoTransferencia no encontrado.");

            // Conexión BD principal (Dapper)
            var conn = _context.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            // ==========================================================
            // 1) Acumulados por SKU (TransferenciaSurtido)
            // ==========================================================
            var surtidosRaw = (await conn.QueryAsync<(string Sku, decimal KgSurtido, int CajasSurtidas)>(@"
        SELECT
            Sku = UPPER(LTRIM(RTRIM(Sku))),
            KgSurtido = CAST(ISNULL(KgSurtido,0) AS DECIMAL(18,4)),
            CajasSurtidas = ISNULL(CajasSurtidas,0)
        FROM dbo.TransferenciaSurtido
        WHERE TransferenciaId = @id;",
                new { id }
            )).ToList();

            var dicSurtido = surtidosRaw
                .GroupBy(x => (x.Sku ?? "").Trim().ToUpper())
                .ToDictionary(
                    g => g.Key,
                    g => new
                    {
                        KgSurtido = g.Sum(x => x.KgSurtido),
                        CajasSurtidas = g.Sum(x => x.CajasSurtidas)
                    }
                );

            // ==========================================================
            // 2) Etiquetas recientes (vista previa)
            // ==========================================================
            var etiquetas = (await conn.QueryAsync<TransferenciaEtiquetaVM>(@"
        SELECT TOP 15
            Id             = Id,
            CodigoEtiqueta = CodigoEtiqueta,
            Sku            = UPPER(LTRIM(RTRIM(Sku))),
            Kg             = CAST(ISNULL(Kg,0) AS DECIMAL(18,4)),
            Fecha          = Fecha,
            Usuario        = ISNULL(Usuario,'')
        FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = @id
        ORDER BY Fecha DESC;",
                new { id }
            )).ToList();

            // ==========================================================
            // 3) Traer nombres de producto desde ArticuloSap
            //    (SIN ToUpperInvariant en LINQ para evitar error EF)
            // ==========================================================
            var skusPedido = (pedido.Detalles ?? new List<PedidoTransferenciaDetalle>())
                .Select(d => (d.ProductoCodigo ?? "").Trim().ToUpper())  // ✅ OK
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .ToList();

            // Si no hay SKUs, dic vacío
            Dictionary<string, string> nombresPorSku = new();

            if (skusPedido.Count > 0)
            {
                // ✅ Query sin funciones sobre la columna (mejor para índices y evita traducciones raras)
                var articulos = await _context.ArticuloSap
                    .AsNoTracking()
                    .Where(a => skusPedido.Contains(a.ProductoCodigo))
                    .Select(a => new
                    {
                        Sku = a.ProductoCodigo,
                        Nombre = a.ProductoNombre
                    })
                    .ToListAsync();

                // Normalizamos clave en memoria
                nombresPorSku = articulos
                    .GroupBy(x => (x.Sku ?? "").Trim().ToUpper())
                    .ToDictionary(
                        g => g.Key,
                        g => (g.FirstOrDefault()?.Nombre ?? "").Trim()
                    );
            }

            // ==========================================================
            // 4) Armar VM desde PedidoTransferencia*
            // ==========================================================
            var vm = new TransferenciaCargaVM
            {
                TransferenciaId = pedido.TransferenciaId,
                Consecutivo = pedido.Consecutivo ?? "",
                AlmacenOrigen = "CEDIS",
                AlmacenDestino = pedido.Destino ?? "",
                UsuarioSolicita = pedido.UsuarioSolicita ?? "",
                FechaSolicitud = pedido.FechaSolicitud,
                Observacion = pedido.Observacion ?? "",
                Etiquetas = etiquetas,

                Items = (pedido.Detalles ?? new List<PedidoTransferenciaDetalle>())
                    .OrderBy(d => d.Orden)
                    .Select(d =>
                    {
                        var sku = (d.ProductoCodigo ?? "").Trim().ToUpper();

                        decimal kgSurtido = 0m;
                        int cajasSurt = 0;

                        if (dicSurtido.TryGetValue(sku, out var sur))
                        {
                            kgSurtido = sur.KgSurtido;
                            cajasSurt = sur.CajasSurtidas;
                        }

                        var nombre = nombresPorSku.TryGetValue(sku, out var n) ? n : "";

                        return new TransferenciaCargaItemVM
                        {
                            Sku = sku,
                            Producto = nombre,          // ✅ nombre desde ArticuloSap
                            Pedido = d.CantidadKg,      // PedidoTransferenciaDetalle
                            Surtido = kgSurtido,
                            CajasPedido = d.Cajas,
                            CajasSurtido = cajasSurt
                        };
                    })
                    .ToList()
            };

            return View("~/Views/Transferencias/OTransferencia.cshtml", vm);
        }





        // GET https://localhost:7171/Transferencias/SeleccionarParaSurtir
        [HttpGet("Transferencias/SeleccionarParaSurtir")]
        public async Task<IActionResult> SeleccionarParaSurtir(string buscar = "")
        {
            var q = _context.Transferencias
     .AsNoTracking()
     .Where(t => t.Estatus == 4); // SOLO registradas



            if (!string.IsNullOrWhiteSpace(buscar))
            {
                var term = buscar.Trim().ToUpper();
                q = q.Where(t =>
                    (t.Consecutivo ?? "").ToUpper().Contains(term) ||
                    (t.Sucursal ?? "").ToUpper().Contains(term) ||
                    (t.Observacion ?? "").ToUpper().Contains(term)
                );
            }

            var resultados = await q
                .OrderByDescending(t => t.Id)
                .Take(200)
                .Select(t => new TransferenciaListadoVM
                {
                    Id = t.Id,
                    Consecutivo = t.Consecutivo,
                    FechaSolicitud = t.FechaSolicitud,
                    FechaCreacion = t.FechaCreacion,
                    SucursalCodigo = t.Sucursal,
                    SucursalNombre = t.Sucursal,
                    Observacion = t.Observacion ?? "",
                    PlantaSurtido = t.PlantaSurtido,
                    Estatus = t.Estatus,
                    UsuarioSolicita = t.UsuarioSolicita
                })
                .ToListAsync();

            var vm = new SeleccionarTransferenciaVM
            {
                Buscar = buscar ?? "",
                Resultados = resultados
            };

            return View("~/Views/Transferencias/SeleccionarParaSurtir.cshtml", vm);
        }





        private async Task<(string Sku, decimal Kg)?> BuscarEtiquetaAsync(string cs, string etiqueta)
        {
            if (string.IsNullOrWhiteSpace(cs))
                return null;

            try
            {
                await using var cn = new SqlConnection(cs);
                await cn.OpenAsync();

                const string sql = @"
SELECT TOP 1
    Sku = UPPER(LTRIM(RTRIM(Articulo))),
    Kg  = CAST(PesoNeto AS DECIMAL(18,4))
FROM dbo.Produccion
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @etiqueta
  AND Estatus = 1;
";

                var info = await cn.QueryFirstOrDefaultAsync<(string Sku, decimal Kg)>(sql, new
                {
                    etiqueta = (etiqueta ?? "").Trim().ToUpper()
                });

                if (string.IsNullOrWhiteSpace(info.Sku))
                    return null;

                return info;
            }
            catch
            {
                return null;
            }
        }



        public record ScanEtiquetaReq(int transferenciaId, string codigoEtiqueta, bool forzarAgregar = false);

        [HttpPost("Transferencias/ScanEtiqueta")]
        public async Task<IActionResult> ScanEtiqueta([FromBody] ScanEtiquetaReq req)
        {
            try
            {
                var codigo = (req.codigoEtiqueta ?? "").Trim().ToUpper();

                if (req.transferenciaId <= 0 || string.IsNullOrWhiteSpace(codigo))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        msg = "TransferenciaId y códigoEtiqueta son requeridos."
                    });
                }

                // ==========================================================
                // 1) INTENTAR COMO ETIQUETA NORMAL
                // ==========================================================
                var r1 = await ProcesarEtiquetaNormalAsync(
                    req.transferenciaId,
                    codigo,
                    null,
                    req.forzarAgregar
                );

                var r1Msg = r1.msg ?? "";

                var r1EsOtraTransferencia = r1Msg.StartsWith("YA_ESCANEADA_OTRA_TRANSFERENCIA|");
                var r1FolioOtra = r1EsOtraTransferencia
                    ? r1Msg.Replace("YA_ESCANEADA_OTRA_TRANSFERENCIA|", "")
                    : "";

                // Si fue OK, duplicada, SKU no solicitado o ya escaneada en otra transferencia,
                // regresamos tal cual. Si no fue encontrada, entonces intentamos como tarima.
                if (r1.ok || r1.duplicada || r1EsOtraTransferencia || (!r1.ok && !string.IsNullOrWhiteSpace(r1.sku)))
                {
                    return Ok(new
                    {
                        ok = r1.ok,
                        sku = r1.sku,
                        kg = r1.kg,
                        codigoEtiqueta = codigo,
                        origen = r1.origen,
                        duplicada = r1.duplicada,

                        skuNoSolicitado =
                            !r1.ok
                            && !string.IsNullOrWhiteSpace(r1.sku)
                            && !r1.duplicada
                            && !r1EsOtraTransferencia,

                        yaEscaneadaEnOtraTransferencia = r1EsOtraTransferencia,
                        transferencia = r1FolioOtra,

                        msg = r1EsOtraTransferencia
                            ? $"Esta etiqueta ya fue escaneada en la transferencia {r1FolioOtra}."
                            : r1.msg
                    });
                }

                // ==========================================================
                // 2) INTENTAR COMO TARIMA
                // ==========================================================
                var csP1 = _cfg.GetConnectionString("CadenaMeatP1");
                var csTif = _cfg.GetConnectionString("CadenaMeatTIF");

                var erroresTarima = new List<string>();

                var rP1 = await BuscarTarimaEtiquetasAsync(csP1, codigo, "CadenaMeatP1");
                var etqs = rP1.Etiquetas;
                var origenTarima = "P1";

                if (!string.IsNullOrWhiteSpace(rP1.Error))
                    erroresTarima.Add(rP1.Error);

                if (etqs.Count == 0)
                {
                    var rTif = await BuscarTarimaEtiquetasAsync(csTif, codigo, "CadenaMeatTIF");
                    etqs = rTif.Etiquetas;
                    origenTarima = "TIF";

                    if (!string.IsNullOrWhiteSpace(rTif.Error))
                        erroresTarima.Add(rTif.Error);
                }

                if (etqs.Count == 0)
                {
                    if (erroresTarima.Any())
                    {
                        return StatusCode(500, new
                        {
                            ok = false,
                            msg = "No se pudo consultar la tarima en Meat.",
                            tarima = codigo,
                            errores = erroresTarima
                        });
                    }

                    return Ok(new
                    {
                        ok = false,
                        msg = $"No se encontró etiqueta ni tarima: {codigo}"
                    });
                }

                var etiquetasTarima = etqs
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim().ToUpperInvariant())
                    .Distinct()
                    .ToList();

                if (etiquetasTarima.Count == 0)
                {
                    return Ok(new
                    {
                        ok = false,
                        msg = $"La tarima {codigo} no tiene etiquetas válidas."
                    });
                }

                // ==========================================================
                // 3) VALIDAR TODA LA TARIMA ANTES DE INSERTAR
                // ==========================================================
                var tr = await _context.Transferencias
                    .AsNoTracking()
                    .Include(t => t.Detalles)
                    .FirstOrDefaultAsync(t => t.Id == req.transferenciaId);

                if (tr == null)
                {
                    return Ok(new
                    {
                        ok = false,
                        msg = "Transferencia no encontrada."
                    });
                }

                var skusSolicitados = tr.Detalles
                    .Select(d => (d.ProductoCodigo ?? "").Trim().ToUpperInvariant())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct()
                    .ToHashSet();

                if (skusSolicitados.Count == 0)
                {
                    return Ok(new
                    {
                        ok = false,
                        esTarima = true,
                        tarima = codigo,
                        origen = origenTarima,
                        msg = "La transferencia no tiene SKU solicitados."
                    });
                }

                var csTarima = origenTarima == "P1" ? csP1 : csTif;

                if (string.IsNullOrWhiteSpace(csTarima))
                {
                    return StatusCode(500, new
                    {
                        ok = false,
                        msg = $"La tarima se detectó en {origenTarima}, pero no existe cadena de conexión configurada.",
                        tarima = codigo,
                        origen = origenTarima
                    });
                }

                var skusNoSolicitados = new List<string>();
                var etiquetasNoEncontradas = new List<string>();
                var skusTarima = new List<string>();

                foreach (var etiquetaTarima in etiquetasTarima)
                {
                    var infoEtiqueta = await BuscarEtiquetaAsync(csTarima, etiquetaTarima);

                    if (infoEtiqueta == null || string.IsNullOrWhiteSpace(infoEtiqueta.Value.Sku))
                    {
                        etiquetasNoEncontradas.Add(etiquetaTarima);
                        continue;
                    }

                    var skuEtiqueta = (infoEtiqueta.Value.Sku ?? "").Trim().ToUpperInvariant();
                    skusTarima.Add(skuEtiqueta);

                    if (!skusSolicitados.Contains(skuEtiqueta))
                        skusNoSolicitados.Add(skuEtiqueta);
                }

                etiquetasNoEncontradas = etiquetasNoEncontradas
                    .Distinct()
                    .ToList();

                skusNoSolicitados = skusNoSolicitados
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct()
                    .ToList();

                if (etiquetasNoEncontradas.Any())
                {
                    return Ok(new
                    {
                        ok = false,
                        esTarima = true,
                        tarima = codigo,
                        origen = origenTarima,
                        totalEtiquetas = etiquetasTarima.Count,
                        etiquetasNoEncontradas,
                        msg =
                            $"La tarima {codigo} contiene etiquetas que no se pudieron validar:\n" +
                            $"{string.Join(", ", etiquetasNoEncontradas)}\n\n" +
                            "No se permite ingresarla."
                    });
                }

                if (skusNoSolicitados.Any())
                {
                    return Ok(new
                    {
                        ok = false,
                        esTarima = true,
                        tarima = codigo,
                        origen = origenTarima,
                        totalEtiquetas = etiquetasTarima.Count,
                        skuNoSolicitado = true,
                        skusSolicitados = skusSolicitados.OrderBy(x => x).ToList(),
                        skusTarima = skusTarima.Distinct().OrderBy(x => x).ToList(),
                        skusNoSolicitados,
                        msg =
                            $"La tarima {codigo} contiene SKU(s) que NO están solicitados en esta transferencia:\n" +
                            $"{string.Join(", ", skusNoSolicitados)}\n\n" +
                            $"SKU(s) solicitados:\n{string.Join(", ", skusSolicitados.OrderBy(x => x))}\n\n" +
                            "No se permite ingresarla."
                    });
                }

                // ==========================================================
                // 4) VALIDAR SI ALGUNA ETIQUETA DE LA TARIMA ESTÁ EN OTRA TRANSFERENCIA
                // ==========================================================
                if (!req.forzarAgregar)
                {
                    var conn = _context.Database.GetDbConnection();

                    if (conn.State != ConnectionState.Open)
                        await conn.OpenAsync();

                    var escaneadaEnOtra = await conn.QueryFirstOrDefaultAsync<EtiquetaEnOtraTransferenciaDto>(@"
SELECT TOP 1
    s.TransferenciaId,
    ISNULL(t.Consecutivo, CAST(s.TransferenciaId AS varchar(20))) AS Folio
FROM dbo.TransferenciaScanEtiqueta s
LEFT JOIN dbo.Transferencias t 
    ON t.Id = s.TransferenciaId
WHERE UPPER(LTRIM(RTRIM(s.CodigoEtiqueta))) IN @Etiquetas
  AND s.TransferenciaId <> @TransferenciaId
ORDER BY s.TransferenciaId DESC;
", new
                    {
                        Etiquetas = etiquetasTarima,
                        TransferenciaId = req.transferenciaId
                    });

                    if (escaneadaEnOtra != null)
                    {
                        return Ok(new
                        {
                            ok = false,
                            esTarima = true,
                            tarima = codigo,
                            origen = origenTarima,
                            totalEtiquetas = etiquetasTarima.Count,
                            yaEscaneadaEnOtraTransferencia = true,
                            transferencia = escaneadaEnOtra.Folio,
                            msg = $"Una o más etiquetas de la tarima ya fueron escaneadas en la transferencia {escaneadaEnOtra.Folio}."
                        });
                    }
                }

                // ==========================================================
                // 5) YA VALIDADA TODA LA TARIMA, PROCESAR ETIQUETAS
                // ==========================================================
                int okCount = 0;
                int dupCount = 0;
                int failCount = 0;
                int otraTransferenciaCount = 0;

                decimal kgTotal = 0m;

                string folioOtraTransferencia = "";

                foreach (var e in etiquetasTarima)
                {
                    var rr = await ProcesarEtiquetaNormalAsync(
                        req.transferenciaId,
                        e,
                        codigo,
                        req.forzarAgregar
                    );

                    var rrMsg = rr.msg ?? "";

                    var rrEsOtraTransferencia = rrMsg.StartsWith("YA_ESCANEADA_OTRA_TRANSFERENCIA|");

                    if (rrEsOtraTransferencia)
                    {
                        otraTransferenciaCount++;

                        if (string.IsNullOrWhiteSpace(folioOtraTransferencia))
                            folioOtraTransferencia = rrMsg.Replace("YA_ESCANEADA_OTRA_TRANSFERENCIA|", "");

                        continue;
                    }

                    if (rr.ok)
                    {
                        okCount++;
                        kgTotal += rr.kg;
                    }
                    else if (rr.duplicada)
                    {
                        dupCount++;
                    }
                    else
                    {
                        failCount++;
                    }
                }

                if (otraTransferenciaCount > 0 && !req.forzarAgregar)
                {
                    return Ok(new
                    {
                        ok = false,
                        esTarima = true,
                        tarima = codigo,
                        origen = origenTarima,
                        totalEtiquetas = etiquetasTarima.Count,
                        okCount,
                        dupCount,
                        failCount,
                        otraTransferenciaCount,
                        yaEscaneadaEnOtraTransferencia = true,
                        transferencia = folioOtraTransferencia,
                        msg = $"Una o más etiquetas de la tarima ya fueron escaneadas en la transferencia {folioOtraTransferencia}."
                    });
                }

                return Ok(new
                {
                    ok = true,
                    esTarima = true,
                    tarima = codigo,
                    origen = origenTarima,
                    totalEtiquetas = etiquetasTarima.Count,
                    okCount,
                    dupCount,
                    failCount,
                    kgTotal,
                    msg = $"TARIMA [{origenTarima}] {codigo}: OK={okCount}, Dup={dupCount}, Fail={failCount}, Kg={kgTotal:N2}"
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error interno al escanear etiqueta / tarima.",
                    error = ex.Message,
                    detail = ex.InnerException?.Message
                });
            }
        }




        public record DeleteEtiquetaReq(int transferenciaId, string codigoEtiqueta);

        [HttpPost("Transferencias/DeleteEtiqueta")]
        public async Task<IActionResult> DeleteEtiqueta([FromBody] DeleteEtiquetaReq req)
        {
            var etiqueta = (req.codigoEtiqueta ?? "").Trim().ToUpper();
            if (req.transferenciaId <= 0 || string.IsNullOrWhiteSpace(etiqueta))
                return BadRequest(new { ok = false, msg = "transferenciaId y codigoEtiqueta requeridos." });

            // Traer la etiqueta (para saber sku y kg)
            var conn = _context.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            var row = await conn.QueryFirstOrDefaultAsync<(string Sku, decimal Kg)>(@"
        SELECT TOP 1
            Sku = UPPER(LTRIM(RTRIM(Sku))),
            Kg
        FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = @transferenciaId
          AND UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @etiqueta
    ", new { req.transferenciaId, etiqueta });

            if (string.IsNullOrWhiteSpace(row.Sku))
                return Ok(new { ok = false, msg = "Etiqueta no encontrada (quizá ya se eliminó)." });

            // 1) Borrar scan
            await _context.Database.ExecuteSqlInterpolatedAsync($@"
        DELETE FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = {req.transferenciaId}
          AND UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = {etiqueta};
    ");

            // 2) Restar acumulado (kg y 1 caja)
            await _context.Database.ExecuteSqlInterpolatedAsync($@"
        UPDATE dbo.TransferenciaSurtido
           SET KgSurtido = CASE WHEN KgSurtido - {row.Kg} < 0 THEN 0 ELSE KgSurtido - {row.Kg} END,
               CajasSurtidas = CASE WHEN CajasSurtidas - 1 < 0 THEN 0 ELSE CajasSurtidas - 1 END
         WHERE TransferenciaId = {req.transferenciaId}
           AND UPPER(LTRIM(RTRIM(Sku))) = {row.Sku};
    ");

            return Ok(new { ok = true, msg = $"Eliminada {etiqueta} (-1 caja, -{row.Kg:N2} kg)", sku = row.Sku, kg = row.Kg });
        }

        public record DeleteAllEtiquetasSkuReq(int transferenciaId, string sku);

        [HttpPost("Transferencias/DeleteAllEtiquetasPorSku")]
        public async Task<IActionResult> DeleteAllEtiquetasPorSku([FromBody] DeleteAllEtiquetasSkuReq req)
        {
            var sku = (req.sku ?? "").Trim().ToUpperInvariant();
            if (req.transferenciaId <= 0 || string.IsNullOrWhiteSpace(sku))
                return BadRequest(new { ok = false, msg = "transferenciaId y sku son requeridos." });

            var conn = _context.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            // 1) Traer etiquetas a borrar (para saber cuántas y cuánto kg)
            var etiquetas = (await conn.QueryAsync<(string CodigoEtiqueta, decimal Kg)>(@"
        SELECT
            CodigoEtiqueta = UPPER(LTRIM(RTRIM(CodigoEtiqueta))),
            Kg = CAST(ISNULL(Kg,0) AS DECIMAL(18,4))
        FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = @transferenciaId
          AND UPPER(LTRIM(RTRIM(Sku))) = @sku;",
                new { transferenciaId = req.transferenciaId, sku }
            )).ToList();

            if (etiquetas.Count == 0)
                return Ok(new { ok = true, msg = "No había etiquetas para eliminar.", total = 0 });

            var totalKg = etiquetas.Sum(x => x.Kg);
            var totalCajas = etiquetas.Count;

            // 2) Borrar todas las etiquetas de ese SKU
            await _context.Database.ExecuteSqlInterpolatedAsync($@"
        DELETE FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = {req.transferenciaId}
          AND UPPER(LTRIM(RTRIM(Sku))) = {sku};
    ");

            // 3) Ajustar acumulado en TransferenciaSurtido (resta kg y cajas)
            await _context.Database.ExecuteSqlInterpolatedAsync($@"
        UPDATE dbo.TransferenciaSurtido
           SET KgSurtido = CASE WHEN KgSurtido - {totalKg} < 0 THEN 0 ELSE KgSurtido - {totalKg} END,
               CajasSurtidas = CASE WHEN CajasSurtidas - {totalCajas} < 0 THEN 0 ELSE CajasSurtidas - {totalCajas} END
         WHERE TransferenciaId = {req.transferenciaId}
           AND UPPER(LTRIM(RTRIM(Sku))) = {sku};
    ");

            return Ok(new
            {
                ok = true,
                msg = $"Eliminadas {totalCajas} etiquetas de {sku} (-{totalKg:N2} kg).",
                total = totalCajas,
                kg = totalKg
            });
        }


        public record DeleteTarimaReq(int transferenciaId, string tarima);

        [HttpPost("Transferencias/DeleteTarima")]
        public async Task<IActionResult> DeleteTarima([FromBody] DeleteTarimaReq req)
        {
            var tarima = (req.tarima ?? "").Trim().ToUpperInvariant();
            if (req.transferenciaId <= 0 || string.IsNullOrWhiteSpace(tarima))
                return BadRequest(new { ok = false, msg = "transferenciaId y tarima requeridos." });

            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            // 1) Totales antes de borrar
            var rows = (await conn.QueryAsync<(string Sku, decimal Kg)>(@"
        SELECT
            Sku = UPPER(LTRIM(RTRIM(Sku))),
            Kg  = CAST(ISNULL(Kg,0) AS DECIMAL(18,4))
        FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = @transferenciaId
          AND UPPER(LTRIM(RTRIM(TarimaCodigo))) = @tarima;",
                new { req.transferenciaId, tarima }
            )).ToList();

            if (rows.Count == 0)
                return Ok(new { ok = true, msg = "No había etiquetas para esa tarima.", total = 0, kg = 0m });

            var totalCajas = rows.Count;
            var totalKg = rows.Sum(x => x.Kg);

            // 2) Borrar scans de esa tarima
            await _context.Database.ExecuteSqlInterpolatedAsync($@"
        DELETE FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = {req.transferenciaId}
          AND UPPER(LTRIM(RTRIM(TarimaCodigo))) = {tarima};
    ");

            // 3) Ajustar acumulados por SKU
            //    (resta kg y cajas agrupado por sku)
            var porSku = rows
                .GroupBy(x => x.Sku)
                .Select(g => new { Sku = g.Key, Kg = g.Sum(z => z.Kg), Cajas = g.Count() })
                .ToList();

            foreach (var g in porSku)
            {
                await _context.Database.ExecuteSqlInterpolatedAsync($@"
            UPDATE dbo.TransferenciaSurtido
               SET KgSurtido = CASE WHEN KgSurtido - {g.Kg} < 0 THEN 0 ELSE KgSurtido - {g.Kg} END,
                   CajasSurtidas = CASE WHEN CajasSurtidas - {g.Cajas} < 0 THEN 0 ELSE CajasSurtidas - {g.Cajas} END
             WHERE TransferenciaId = {req.transferenciaId}
               AND UPPER(LTRIM(RTRIM(Sku))) = {g.Sku};
        ");
            }

            return Ok(new
            {
                ok = true,
                msg = $"Eliminada tarima {tarima}: -{totalCajas} etiquetas, -{totalKg:N2} kg",
                total = totalCajas,
                kg = totalKg
            });
        }







        public record EtiquetasPorSkuReq(int transferenciaId, string sku);

        [HttpPost("Transferencias/EtiquetasPorSku")]
        public async Task<IActionResult> EtiquetasPorSku([FromBody] EtiquetasPorSkuReq req)
        {
            var sku = (req.sku ?? "").Trim().ToUpper();
            if (req.transferenciaId <= 0 || string.IsNullOrWhiteSpace(sku))
                return BadRequest(new { ok = false, msg = "transferenciaId y sku son requeridos." });

            var conn = _context.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();
            var etiquetas = (await conn.QueryAsync<TransferenciaEtiquetaVM>(@"
    SELECT 
        Id             = Id,
        CodigoEtiqueta = CodigoEtiqueta,
        Sku            = UPPER(LTRIM(RTRIM(Sku))),
        Kg             = CAST(ISNULL(Kg,0) AS DECIMAL(18,4)),
        Fecha          = Fecha,
        Usuario        = ISNULL(Usuario,''),
        TarimaCodigo   = NULLIF(UPPER(LTRIM(RTRIM(ISNULL(TarimaCodigo,'')))),'')
    FROM dbo.TransferenciaScanEtiqueta
    WHERE TransferenciaId = @transferenciaId
      AND UPPER(LTRIM(RTRIM(Sku))) = @sku
    ORDER BY Fecha DESC;
", new { transferenciaId = req.transferenciaId, sku })).ToList();

            return Ok(new { ok = true, sku, etiquetas });
        }


        public record TransferirReq(int transferenciaId);

        [HttpPost("Transferencias/Transferir")]
        public async Task<IActionResult> Transferir([FromBody] TransferirReq req)
        {
            const int MAX_INTENTOS = 5;
            const int MINUTOS_ATORADO = 2;
            int minutosAtoradoNeg = -MINUTOS_ATORADO;

            if (req.transferenciaId <= 0)
                return BadRequest(new { ok = false, msg = "transferenciaId requerido." });

            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            var etiquetas = (await conn.QueryAsync<string>(@"
        SELECT DISTINCT UPPER(LTRIM(RTRIM(CodigoEtiqueta)))
        FROM dbo.TransferenciaScanEtiqueta
        WHERE TransferenciaId = @id;",
                new { id = req.transferenciaId }))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim().ToUpper())
                .Distinct()
                .ToList();

            if (etiquetas.Count == 0)
                return Ok(new { ok = false, msg = "No hay etiquetas escaneadas para transferir." });

            using var tx = await _context.Database.BeginTransactionAsync();
            var dbtx = tx.GetDbTransaction();

            try
            {
                var jobIdExistente = await conn.ExecuteScalarAsync<int?>(@"
            SELECT TOP 1 JobId
            FROM dbo.TransferenciaSyncJob
            WHERE TransferenciaId = @TransferenciaId
              AND Estado IN ('Pendiente', 'EnProceso', 'Error', 'ErrorParcial')
            ORDER BY JobId DESC;",
                    new { TransferenciaId = req.transferenciaId },
                    transaction: dbtx);

                int jobId;

                if (jobIdExistente.HasValue)
                {
                    jobId = jobIdExistente.Value;

                    // 1) Lo que quedó EnProceso viejo o Error recuperable se vuelve a intentar
                    await conn.ExecuteAsync(@"
                UPDATE dbo.TransferenciaSyncDetalle
                SET 
                    Estado = 'Pendiente',
                    UltimoError = NULL
                WHERE JobId = @JobId
                  AND Estado IN ('EnProceso', 'Error', 'ErrorParcial')
                  AND ISNULL(Intentos, 0) < @MaxIntentos
                  AND (
                        Estado <> 'EnProceso'
                        OR FechaUltimoIntento IS NULL
                        OR FechaUltimoIntento < DATEADD(MINUTE, @MinutosAtoradoNeg, GETDATE())
                      )
                  AND (
                        ProduccionIdP1 IS NULL 
                        OR ProduccionIdP1 = 0
                      );",
                        new
                        {
                            JobId = jobId,
                            MaxIntentos = MAX_INTENTOS,
                            MinutosAtoradoNeg = minutosAtoradoNeg
                        },
                        transaction: dbtx);

                    // 2) Los que ya pasaron intentos quedan como Error definitivo
                    await conn.ExecuteAsync(@"
                UPDATE dbo.TransferenciaSyncDetalle
                SET 
                    Estado = 'Error',
                    UltimoError = ISNULL(UltimoError, 'Máximo de intentos alcanzado')
                WHERE JobId = @JobId
                  AND Estado <> 'Ok'
                  AND ISNULL(Intentos, 0) >= @MaxIntentos;",
                        new { JobId = jobId, MaxIntentos = MAX_INTENTOS },
                        transaction: dbtx);
                }
                else
                {
                    jobId = await conn.ExecuteScalarAsync<int>(@"
                INSERT INTO dbo.TransferenciaSyncJob
                (
                    TransferenciaId, Estado, TotalEtiquetas, Procesadas, Exitosas, Fallidas, Intentos, FechaCreacion
                )
                VALUES
                (
                    @TransferenciaId, 'Pendiente', @TotalEtiquetas, 0, 0, 0, 0, GETDATE()
                );

                SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        new
                        {
                            TransferenciaId = req.transferenciaId,
                            TotalEtiquetas = etiquetas.Count
                        },
                        transaction: dbtx);
                }

                // 3) Insertar solo etiquetas que no existan en ese job
                foreach (var etq in etiquetas)
                {
                    await conn.ExecuteAsync(@"
                IF NOT EXISTS (
                    SELECT 1
                    FROM dbo.TransferenciaSyncDetalle
                    WHERE JobId = @JobId
                      AND CodigoEtiqueta = @CodigoEtiqueta
                )
                BEGIN
                    INSERT INTO dbo.TransferenciaSyncDetalle
                    (
                        JobId, CodigoEtiqueta, Estado, Intentos
                    )
                    VALUES
                    (
                        @JobId, @CodigoEtiqueta, 'Pendiente', 0
                    );
                END;",
                        new { JobId = jobId, CodigoEtiqueta = etq },
                        transaction: dbtx);
                }

                // 4) Recalcular avance del job
                await conn.ExecuteAsync(@"
            ;WITH x AS (
                SELECT
                    Total = COUNT(1),
                    Exitosas = SUM(CASE WHEN Estado = 'Ok' THEN 1 ELSE 0 END),
                    Fallidas = SUM(CASE WHEN Estado = 'Error' THEN 1 ELSE 0 END),
                    Pendientes = SUM(CASE WHEN Estado = 'Pendiente' THEN 1 ELSE 0 END),
                    EnProceso = SUM(CASE WHEN Estado = 'EnProceso' THEN 1 ELSE 0 END)
                FROM dbo.TransferenciaSyncDetalle
                WHERE JobId = @JobId
            )
            UPDATE j
            SET
                TotalEtiquetas = x.Total,
                Exitosas = x.Exitosas,
                Fallidas = x.Fallidas,
                Procesadas = x.Exitosas + x.Fallidas,
                Intentos = ISNULL(j.Intentos, 0) + 1,
                Estado =
                    CASE
                        WHEN x.Pendientes > 0 THEN 'Pendiente'
                        WHEN x.EnProceso > 0 THEN 'EnProceso'
                        WHEN x.Fallidas > 0 THEN 'ErrorParcial'
                        ELSE 'Completado'
                    END,
                FechaInicio = ISNULL(j.FechaInicio, GETDATE()),
                FechaFin =
                    CASE
                        WHEN x.Pendientes = 0 AND x.EnProceso = 0 THEN GETDATE()
                        ELSE NULL
                    END
            FROM dbo.TransferenciaSyncJob j
            CROSS JOIN x
            WHERE j.JobId = @JobId;",
                    new { JobId = jobId },
                    transaction: dbtx);

                await tx.CommitAsync();

                return Ok(new
                {
                    ok = true,
                    msg = "Transferencia enviada/reintentada correctamente.",
                    jobId
                });
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();

                return StatusCode(500, new
                {
                    ok = false,
                    msg = "Error al enviar/reintentar transferencia.",
                    error = ex.Message
                });
            }
        }





        // ============================================================
        // LIBERAR CAPACIDAD DEL TRANSPORTE AL CANCELAR TRANSFERENCIA
        // ============================================================
        private async Task LiberarCapacidadLogisticaTransferenciaAsync(
            int transferenciaId,
            CancellationToken ct = default)
        {
            _ =
                await _context.Database
                    .ExecuteSqlInterpolatedAsync(
                        $@"
SET NOCOUNT ON;

DECLARE @Folios TABLE
(
    Id INT PRIMARY KEY
);

UPDATE d
SET
    Activo = 0
OUTPUT
    inserted.LogisticaFolioId
INTO
    @Folios(Id)
FROM dbo.LogisticaFolioDocumento d
WHERE
    d.TipoDocumento = 'TRANSFERENCIA'
    AND d.DocumentoId = {transferenciaId}
    AND d.Activo = 1;


UPDATE f
SET
    KgOrdenVenta =
        ISNULL(
            (
                SELECT
                    SUM(
                        ISNULL(
                            d2.Kg,
                            0
                        )
                    )
                FROM dbo.LogisticaFolioDocumento d2
                WHERE
                    d2.LogisticaFolioId = f.Id
                    AND d2.Activo = 1
            ),
            0
        ),

    EstatusLogistico =
        CASE
            WHEN NULLIF(
                LTRIM(
                    RTRIM(
                        ISNULL(
                            f.Fletera,
                            ''
                        )
                    )
                ),
                ''
            ) IS NOT NULL
                THEN 'ASIGNADO'

            WHEN NOT EXISTS
            (
                SELECT 1
                FROM dbo.LogisticaFolioDocumento d3
                WHERE
                    d3.LogisticaFolioId = f.Id
                    AND d3.Activo = 1
            )
                THEN 'RESERVADO VENTA'

            ELSE 'PENDIENTE FLETERA'
        END,

    UsuarioModificacion = 'SISTEMA',

    FechaModificacion =
        SYSDATETIME()

FROM dbo.LogisticaFolio f
INNER JOIN @Folios x
    ON x.Id = f.Id;
",
                        ct
                    );
        }


        public record CancelarReq(int transferenciaId);

        [HttpPost("Transferencias/Cancelar")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Cancelar(
            [FromBody] CancelarReq req,
            CancellationToken ct = default)
        {
            if (req == null || req.transferenciaId <= 0)
                return BadRequest(new { ok = false, msg = "Transferencia inválida." });

            await using var tx =
                await _context.Database
                    .BeginTransactionAsync(ct);

            try
            {
                var t =
                    await _context.Transferencias
                        .FirstOrDefaultAsync(
                            x =>
                                x.Id ==
                                req.transferenciaId,
                            ct
                        );

                if (t == null)
                {
                    await tx.RollbackAsync(ct);

                    return NotFound(new
                    {
                        ok = false,
                        msg = "Transferencia no encontrada."
                    });
                }

                if (t.Estatus == 0)
                {
                    // Aun si ya estaba cancelada, limpiamos cualquier vínculo
                    // de logística que pudiera haber quedado activo.
                    await LiberarCapacidadLogisticaTransferenciaAsync(
                        t.Id,
                        ct
                    );

                    await tx.CommitAsync(ct);

                    return Ok(new
                    {
                        ok = true,
                        msg = "La transferencia ya estaba cancelada.",
                        estatus = t.Estatus
                    });
                }

                t.Estatus = 0;

                await _context.SaveChangesAsync(ct);

                await LiberarCapacidadLogisticaTransferenciaAsync(
                    t.Id,
                    ct
                );

                await tx.CommitAsync(ct);

                return Ok(new
                {
                    ok = true,
                    msg =
                        "Transferencia cancelada correctamente. " +
                        "La capacidad del transporte fue liberada.",
                    estatus = t.Estatus
                });
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);

                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        msg =
                            "No se pudo cancelar la transferencia.",
                        error =
                            ex.GetBaseException().Message
                    }
                );
            }
        }


        private async Task<(List<string> Etiquetas, string Error)> BuscarTarimaEtiquetasAsync(
            string connectionString,
            string tarimaCodigo,
            string origen)
        {
            var list = new List<string>();

            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return (list, $"No existe la cadena de conexión {origen}.");
            }

            try
            {
                await using var cn = new SqlConnection(connectionString);
                await cn.OpenAsync();

                const string sql = @"
SELECT 
    p.CodigoEtiqueta
FROM Tarima t
INNER JOIN TarimaDetalle td 
    ON td.TarimaId = t.TarimaId
INNER JOIN Produccion p 
    ON p.ProduccionId = td.ProduccionId
WHERE t.Estatus = 1
  AND p.Estatus = 1
  AND UPPER(LTRIM(RTRIM(t.Nombre))) = @TarimaCodigo;
";

                await using var cmd = new SqlCommand(sql, cn);
                cmd.CommandTimeout = 90;

                cmd.Parameters.Add(new SqlParameter("@TarimaCodigo", SqlDbType.VarChar, 100)
                {
                    Value = (tarimaCodigo ?? "").Trim().ToUpper()
                });

                await using var rd = await cmd.ExecuteReaderAsync();

                while (await rd.ReadAsync())
                {
                    var etq = (rd["CodigoEtiqueta"]?.ToString() ?? "").Trim().ToUpper();

                    if (!string.IsNullOrWhiteSpace(etq))
                        list.Add(etq);
                }

                return (list.Distinct().ToList(), "");
            }
            catch (Exception ex)
            {
                return (list, $"Error consultando tarima en {origen}: {ex.Message}");
            }
        }




        private class EtiquetaEnOtraTransferenciaDto
        {
            public int TransferenciaId { get; set; }
            public string Folio { get; set; } = "";
        }



        private async Task<(bool ok, string msg, string sku, decimal kg, bool duplicada, string origen)>
        ProcesarEtiquetaNormalAsync(
            int transferenciaId,
            string etiqueta,
            string? tarimaCodigo = null,
            bool forzarAgregar = false)
        {
            (string Sku, decimal Kg)? info = null;
            string origen = "";

            var tr = await _context.Transferencias
                .AsNoTracking()
                .Include(t => t.Detalles)
                .FirstOrDefaultAsync(t => t.Id == transferenciaId);

            if (tr == null)
                return (false, "Transferencia no encontrada.", "", 0m, false, "");

            var csP1 = _cfg.GetConnectionString("CadenaMeatP1");
            var csTif = _cfg.GetConnectionString("CadenaMeatTIF");

            // Buscar etiqueta individual en P1
            if (!string.IsNullOrWhiteSpace(csP1))
            {
                info = await BuscarEtiquetaAsync(csP1, etiqueta);

                if (info != null)
                    origen = "P1";
            }

            // Si no se encontró en P1, buscar en TIF
            if (info == null && !string.IsNullOrWhiteSpace(csTif))
            {
                info = await BuscarEtiquetaAsync(csTif, etiqueta);

                if (info != null)
                    origen = "TIF";
            }

            if (info == null || string.IsNullOrWhiteSpace(info.Value.Sku))
                return (false, $"Etiqueta no encontrada: {etiqueta}", "", 0m, false, "");

            var skuMeat = (info.Value.Sku ?? "").Trim().ToUpperInvariant();

            var skuSolicitado = tr.Detalles.Any(d =>
                ((d.ProductoCodigo ?? "").Trim().ToUpperInvariant()) == skuMeat
            );

            if (!skuSolicitado)
            {
                return (
                    false,
                    $"El SKU {skuMeat} no está en la transferencia.",
                    skuMeat,
                    info.Value.Kg,
                    false,
                    origen
                );
            }

            var tar = string.IsNullOrWhiteSpace(tarimaCodigo)
                ? null
                : tarimaCodigo.Trim().ToUpperInvariant();

            // Validar si ya fue escaneada en otra transferencia
            if (!forzarAgregar)
            {
                var conn = _context.Database.GetDbConnection();

                if (conn.State != ConnectionState.Open)
                    await conn.OpenAsync();

                var escaneadaEnOtra = await conn.QueryFirstOrDefaultAsync<EtiquetaEnOtraTransferenciaDto>(@"
SELECT TOP 1
    s.TransferenciaId,
    ISNULL(t.Consecutivo, CAST(s.TransferenciaId AS varchar(20))) AS Folio
FROM dbo.TransferenciaScanEtiqueta s
LEFT JOIN dbo.Transferencias t 
    ON t.Id = s.TransferenciaId
WHERE UPPER(LTRIM(RTRIM(s.CodigoEtiqueta))) = @CodigoEtiqueta
  AND s.TransferenciaId <> @TransferenciaId
ORDER BY s.TransferenciaId DESC;
", new
                {
                    CodigoEtiqueta = etiqueta,
                    TransferenciaId = transferenciaId
                });

                if (escaneadaEnOtra != null)
                {
                    return (
                        false,
                        $"YA_ESCANEADA_OTRA_TRANSFERENCIA|{escaneadaEnOtra.Folio}",
                        skuMeat,
                        info.Value.Kg,
                        false,
                        origen
                    );
                }
            }

            // Insertar escaneo
            try
            {
                await _context.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO dbo.TransferenciaScanEtiqueta
    (TransferenciaId, Sku, CodigoEtiqueta, Kg, Usuario, TarimaCodigo)
VALUES
    ({transferenciaId}, {skuMeat}, {etiqueta}, {info.Value.Kg}, {User?.Identity?.Name ?? ""}, {tar});
");
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                return (
                    false,
                    $"Etiqueta ya escaneada: {etiqueta}",
                    skuMeat,
                    info.Value.Kg,
                    true,
                    origen
                );
            }

            // Acumular surtido
            await _context.Database.ExecuteSqlInterpolatedAsync($@"
MERGE dbo.TransferenciaSurtido AS T
USING (
    SELECT {transferenciaId} AS TransferenciaId, {skuMeat} AS Sku
) AS S
ON (
    T.TransferenciaId = S.TransferenciaId 
    AND T.Sku = S.Sku
)
WHEN MATCHED THEN
    UPDATE SET 
        KgSurtido = T.KgSurtido + {info.Value.Kg},
        CajasSurtidas = T.CajasSurtidas + 1
WHEN NOT MATCHED THEN
    INSERT (TransferenciaId, Sku, KgSurtido, CajasSurtidas)
    VALUES ({transferenciaId}, {skuMeat}, {info.Value.Kg}, 1);
");

            return (
                true,
                $"OK [{origen}]: {skuMeat} (+1 caja, +{info.Value.Kg:N2} kg){(tar != null ? $" [Tarima {tar}]" : "")}",
                skuMeat,
                info.Value.Kg,
                false,
                origen
            );
        }




        //HELPER
        private static string SoloNombreProducto(string nombre, string sku)
        {
            nombre = (nombre ?? "").Trim();
            sku = (sku ?? "").Trim();

            if (string.IsNullOrWhiteSpace(nombre)) return "";

            if (!string.IsNullOrWhiteSpace(sku))
            {
                // "SKU (NOMBRE)" => "NOMBRE"
                var m = Regex.Match(nombre, $"^{Regex.Escape(sku)}\\s*\\((.*)\\)\\s*$", RegexOptions.IgnoreCase);
                if (m.Success) return (m.Groups[1].Value ?? "").Trim();

                // "SKU - NOMBRE" / "SKU NOMBRE" => quitar prefijo
                nombre = Regex.Replace(nombre, $"^{Regex.Escape(sku)}\\s*[-–—:]?\\s*", "", RegexOptions.IgnoreCase).Trim();
            }

            // "(NOMBRE)" => "NOMBRE"
            var m2 = Regex.Match(nombre, "^\\((.*)\\)$");
            if (m2.Success) return (m2.Groups[1].Value ?? "").Trim();

            return nombre;
        }

        public record EstadoItemsReq(int transferenciaId);

        [HttpPost("Transferencias/EstadoItems")]
        public async Task<IActionResult> EstadoItems([FromBody] EstadoItemsReq req)
        {
            if (req == null || req.transferenciaId <= 0)
                return BadRequest(new { ok = false, msg = "transferenciaId requerido." });

            // 1) SKUs de la transferencia (los que se muestran en la lista)
            var skus = await _context.TransferenciaDetalles
                .AsNoTracking()
                .Where(d => d.TransferenciaId == req.transferenciaId)
                .Select(d => (d.ProductoCodigo ?? "").Trim().ToUpper())
                .ToListAsync();

            skus = skus.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();

            // 2) Acumulados actuales (lo que cambió con scan/delete)
            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            var surtidos = (await conn.QueryAsync<(string Sku, decimal KgSurtido, int CajasSurtidas)>(@"
        SELECT
            Sku = UPPER(LTRIM(RTRIM(Sku))),
            KgSurtido = CAST(ISNULL(KgSurtido,0) AS DECIMAL(18,4)),
            CajasSurtidas = ISNULL(CajasSurtidas,0)
        FROM dbo.TransferenciaSurtido
        WHERE TransferenciaId = @id;",
                new { id = req.transferenciaId }
            )).ToList();

            var dic = surtidos
                .GroupBy(x => (x.Sku ?? "").Trim().ToUpper())
                .ToDictionary(g => g.Key, g => new
                {
                    KgSurtido = g.Sum(z => z.KgSurtido),
                    CajasSurtidas = g.Sum(z => z.CajasSurtidas)
                });

            // 3) Respuesta por SKU (incluye ceros si no existe fila en TransferenciaSurtido)
            var items = skus.Select(sku =>
            {
                if (dic.TryGetValue(sku, out var s))
                {
                    return new { sku, surtido = s.KgSurtido, cajasSurtido = s.CajasSurtidas };
                }
                return new { sku, surtido = 0m, cajasSurtido = 0 };
            }).ToList();

            var hayRegistrado = items.Any(x => x.surtido > 0m || x.cajasSurtido > 0);

            return Ok(new { ok = true, items, hayRegistrado });
        }

        private async Task<List<SerieTransferenciaPermisoDto>> ObtenerSeriesTransferenciasUsuarioActualAsync(CancellationToken ct = default)
        {
            var raw = (User?.Identity?.Name ?? "").Trim();
            var username = raw.Contains("\\") ? raw.Split("\\").Last() : raw;
            var usernameEmail = username.Contains("@") ? username : $"{username}@carnesg.net";

            var data = await (
                from u in _context.UsuarioSQL.AsNoTracking()
                join us in _context.UsuarioSeries.AsNoTracking()
                    on u.Id equals us.UsuarioId
                join s in _context.Series.AsNoTracking()
                    on us.SerieId equals s.Id
                where u.Activo
                   && (
                        u.Usuario == raw ||
                        u.Usuario == username ||
                        u.Usuario == usernameEmail ||
                        u.Nombre == raw ||
                        u.Nombre == username
                      )
                select new SerieTransferenciaPermisoDto
                {
                    Serie = s.NombreSerie ?? "",
                    Sucursal = s.Sucursal ?? ""
                }
            )
            .ToListAsync(ct);

            return data
                .Where(x => !string.IsNullOrWhiteSpace(x.Serie) || !string.IsNullOrWhiteSpace(x.Sucursal))
                .Select(x => new SerieTransferenciaPermisoDto
                {
                    Serie = (x.Serie ?? "").Trim().ToUpper(),
                    Sucursal = (x.Sucursal ?? "").Trim().ToUpper()
                })
                .DistinctBy(x => $"{x.Serie}|{x.Sucursal}")
                .ToList();
        }

        private class SerieTransferenciaPermisoDto
        {
            public string Serie { get; set; } = "";
            public string Sucursal { get; set; } = "";
        }


        // ==========================================================
        // GET: /Almacen/GetTransferencias
        // Lista principal (tabla)
        // ==========================================================
        [HttpGet]
        public async Task<IActionResult> GetTransferencias(CancellationToken ct = default)
        {
            var transferencias = await _context.Transferencias
                .AsNoTracking()
                .Where(t => t.Estatus == 1 || t.Estatus == 3)
                .OrderByDescending(t => t.Id)
                .Select(t => new
                {
                    id = t.Id,
                    consecutivo = t.Consecutivo,

                    // Se deja vacío para no depender de serie en transferencias
                    serie = "",

                    sucursal = t.Sucursal,
                    fechaSolicitud = t.FechaSolicitud.HasValue
                        ? t.FechaSolicitud.Value.ToString("yyyy-MM-dd")
                        : "",
                    mes = t.FechaSolicitud.HasValue ? t.FechaSolicitud.Value.Month : (int?)null,
                    anio = t.FechaSolicitud.HasValue ? t.FechaSolicitud.Value.Year : (int?)null,
                    observacion = t.Observacion,
                    plantaSurtido = t.PlantaSurtido,
                    estatus = t.Estatus,
                    usuarioSolicita = t.UsuarioSolicita,
                    fechaCreacion = t.FechaCreacion.ToString("yyyy-MM-dd HH:mm:ss")
                })
                .ToListAsync(ct);

            return Json(transferencias);
        }

        // ==========================================================
        // GET: /Almacen/GetTransferenciaDetalle?id=123
        // Header + detalles para el modal
        // Incluye Cajas + KgPorCaja (ArticuloSap.U_CAJAS)
        // ==========================================================
        [HttpGet]
        public async Task<IActionResult> GetTransferenciaDetalle([FromQuery] int id)
        {
            var tr = await _context.Transferencias
                .AsNoTracking()
                .Where(t => t.Id == id && (t.Estatus == 1 || t.Estatus == 3))
                .Select(t => new
                {
                    id = t.Id,
                    consecutivo = t.Consecutivo,
                    sucursal = t.Sucursal,
                    fechaSolicitud = t.FechaSolicitud.HasValue
                        ? t.FechaSolicitud.Value.ToString("yyyy-MM-dd")
                        : "",
                    observacion = t.Observacion,
                    plantaSurtido = t.PlantaSurtido,
                    estatus = t.Estatus,
                    usuarioSolicita = t.UsuarioSolicita,
                    fechaCreacion = t.FechaCreacion.ToString("yyyy-MM-dd HH:mm:ss"),

                    items = t.Detalles
                        .OrderBy(d => d.Id)
                        .Select(d => new
                        {
                            detalleId = d.Id,
                            sku = d.ProductoCodigo,
                            producto = d.ProductoNombre,

                            // ✅ Campos para edición en UI
                            cajas = d.Cajas,          // <- asegúrate que exista en tu entidad
                            kg = d.CantidadKg,        // ya lo tenías

                            // ✅ Factor de conversión (promedio) por SKU desde ArticuloSap.U_CAJAS
                            kgPorCaja = _context.ArticuloSap
                                .Where(a => a.ProductoCodigo == d.ProductoCodigo)
                                .Select(a => (decimal?)a.U_KilosCaja) // por si viene null
                                .FirstOrDefault() ?? 0m
                        })
                        .ToList()
                })
                .FirstOrDefaultAsync();

            if (tr == null)
                return NotFound("Transferencia no encontrada.");

            return Json(tr);
        }

        // ==========================================================
        // POST: /Transferencias/GuardarTransferencia
        // Guarda SKU, KG y Cajas por renglón
        // ==========================================================
        [HttpPost]
        [IgnoreAntiforgeryToken]
        [Consumes("application/json")]
        public async Task<IActionResult> GuardarTransferencia([FromBody] GuardarTransferenciaRequest req)
        {
            var trace = new List<string>();

            try
            {
                trace.Add("START GuardarTransferencia");

                trace.Add($"REQ null? {req is null}");
                if (req == null) return BadRequest(new { ok = false, trace, msg = "req null" });

                var planta = (req.PlantaSurtido ?? "").Trim().ToUpperInvariant();
                if (planta != "P1" && planta != "TIF")
                    return BadRequest(new { ok = false, msg = "Selecciona PLANTA 1 o TIF." });

                trace.Add($"REQ.Id={req.Id}");
                if (req.Id <= 0) return BadRequest(new { ok = false, trace, msg = "Id inválido" });

                trace.Add($"Items null? {req.Items is null} Count={(req.Items?.Count ?? 0)}");
                if (req.Items == null || req.Items.Count == 0)
                    return BadRequest(new { ok = false, trace, msg = "No hay renglones" });

                // dump del payload (por si algo llega raro)
                trace.Add("Payload JSON: " + JsonSerializer.Serialize(req));

                // Validación
                for (int i = 0; i < req.Items.Count; i++)
                {
                    var it = req.Items[i];
                    trace.Add($"Validando item {i + 1}: sku='{it?.Sku}', kg={it?.Kg}, cajas={it?.Cajas}");

                    if (string.IsNullOrWhiteSpace(it?.Sku))
                        return BadRequest(new { ok = false, trace, msg = $"SKU vacío en renglón {i + 1}" });
                    if (it.Kg < 0)
                        return BadRequest(new { ok = false, trace, msg = $"KG negativo en renglón {i + 1}" });
                    if (it.Cajas is < 0)
                        return BadRequest(new { ok = false, trace, msg = $"Cajas negativo en renglón {i + 1}" });
                }

                await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                trace.Add("Buscando Transferencia base...");
                var trBase = await _context.Transferencias.FirstOrDefaultAsync(t => t.Id == req.Id);

                trace.Add($"Transferencia encontrada? {trBase != null}");
                if (trBase == null)
                    return NotFound(new { ok = false, trace, msg = "Transferencia no encontrada" });

                if (trBase.Estatus != 1 && trBase.Estatus != 3)
                    return Conflict(new { ok = false, msg = "La transferencia ya no está disponible para editar." });

                trBase.PlantaSurtido = planta;
                trace.Add("BEGIN TRANSACTION");

                trace.Add("Buscando PedidoTransferencia...");
                var pedido = await _context.PedidosTransferencia
                    .FirstOrDefaultAsync(p => p.TransferenciaId == req.Id && p.Estatus != 4);

                trace.Add($"Pedido existe? {pedido != null}");

                if (pedido == null)
                {
                    trace.Add("Creando nuevo PedidoTransferencia...");
                    pedido = new PedidoTransferencia
                    {
                        TransferenciaId = trBase.Id,
                        Consecutivo = trBase.Consecutivo,
                        Destino = trBase.Sucursal,
                        FechaSolicitud = trBase.FechaSolicitud,
                        Observacion = trBase.Observacion ?? string.Empty,
                        Estatus = 0,
                        UsuarioSolicita = trBase.UsuarioSolicita ?? string.Empty
                    };

                    _context.PedidosTransferencia.Add(pedido);
                    trace.Add("SaveChanges #1 (insert pedido)...");
                    await _context.SaveChangesAsync();
                    trace.Add($"Pedido insertado. pedido.Id={pedido.Id}");
                }
                else
                {
                    trace.Add($"Actualizando pedido.Id={pedido.Id}...");
                    pedido.Destino = trBase.Sucursal;
                    pedido.FechaSolicitud = trBase.FechaSolicitud;
                    pedido.Observacion = trBase.Observacion ?? pedido.Observacion;

                    trace.Add("Cargando detalles existentes...");
                    var existentes = await _context.PedidosTransferenciaDetalle
                        .Where(d => d.PedidoTransferenciaId == pedido.Id)
                        .ToListAsync();

                    trace.Add($"Detalles existentes: {existentes.Count}");

                    if (existentes.Count > 0)
                    {
                        _context.PedidosTransferenciaDetalle.RemoveRange(existentes);
                        trace.Add("SaveChanges #1 (delete detalles)...");
                        await _context.SaveChangesAsync();
                        trace.Add("Detalles eliminados OK");
                    }
                }

                // Insertar nuevos detalles
                trace.Add("Insertando nuevos detalles...");
                var nuevos = new List<PedidoTransferenciaDetalle>(req.Items.Count);

                for (int i = 0; i < req.Items.Count; i++)
                {
                    var it = req.Items[i];
                    var sku = (it.Sku ?? "").Trim().ToUpperInvariant();

                    nuevos.Add(new PedidoTransferenciaDetalle
                    {
                        TransferenciaDetalleIdOriginal = it.DetalleId,
                        ProductoCodigo = sku,
                        CantidadKg = decimal.Round(it.Kg, 4, MidpointRounding.AwayFromZero),
                        Cajas = it.Cajas.HasValue ? (int)it.Cajas.Value : 0,
                        Orden = i + 1,
                        PedidoTransferenciaId = pedido.Id
                    });

                    trace.Add($"Detalle {i + 1} OK sku={sku} kg={it.Kg} cajas={it.Cajas ?? 0} pedidoId={pedido.Id}");
                }

                _context.PedidosTransferenciaDetalle.AddRange(nuevos);

                trBase.Estatus = 4;
                trace.Add("Set trBase.Estatus=4");

                trace.Add("SaveChanges #2 (insert detalles + update transferencia)...");
                var affected = await _context.SaveChangesAsync();
                trace.Add($"SaveChanges #2 OK affected={affected}");

                await tx.CommitAsync();
                trace.Add("COMMIT OK");

                return Ok(new { ok = true, pedidoId = pedido.Id, affected, trace });
            }
            catch (DbUpdateException dbex)
            {
                trace.Add("CATCH DbUpdateException");
                trace.Add("BaseException: " + dbex.GetBaseException().Message);
                trace.Add("Exception: " + dbex.Message);

                // Esto a veces trae el error interno más claro:
                if (dbex.InnerException != null)
                    trace.Add("Inner: " + dbex.InnerException.Message);

                return StatusCode(500, new { ok = false, message = "DbUpdateException", detail = dbex.GetBaseException().Message, trace });
            }
            catch (Exception ex)
            {
                trace.Add("CATCH Exception");
                trace.Add("BaseException: " + ex.GetBaseException().Message);
                trace.Add("Exception: " + ex.Message);

                if (ex.InnerException != null)
                    trace.Add("Inner: " + ex.InnerException.Message);

                return StatusCode(500, new { ok = false, message = "Exception", detail = ex.GetBaseException().Message, trace });
            }

        }

        private const string SqlCaducidadTransferencias = @"
SET NOCOUNT ON;

/* ============================================================
   CADUCIDAD POR TRANSFERENCIA (TIF -> P1)
   - MISMA SALIDA DEL DTO
   - COLLATION UNIFICADA
   - BÚSQUEDA DE LOG OPTIMIZADA
   ============================================================ */

DECLARE @Pedido nvarchar(30) = @pPedido;

;WITH BaseEtiquetas AS
(
    SELECT
        a.TransferenciaId,

        Pedido =
            LTRIM(RTRIM(CONVERT(nvarchar(30), a.Consecutivo)))
            COLLATE Modern_Spanish_CI_AS,

        ProductoCodigo =
            CONVERT(nvarchar(50), d.ProductoCodigo)
            COLLATE Modern_Spanish_CI_AS,

        ProductoNombre =
            CONVERT(nvarchar(200), d.ProductoNombre)
            COLLATE Modern_Spanish_CI_AS,

        Sku =
            CONVERT(nvarchar(50), c.Sku)
            COLLATE Modern_Spanish_CI_AS,

        CodigoEtiqueta =
            CONVERT(
                nvarchar(200),
                LTRIM(RTRIM(c.CodigoEtiqueta))
            )
            COLLATE Modern_Spanish_CI_AS,

        Kg =
            CAST(
                COALESCE(c.Kg, 0)
                AS decimal(18,4)
            )

    FROM dbo.PedidosTransferencia a

    INNER JOIN dbo.TransferenciaScanEtiqueta c
        ON a.TransferenciaId = c.TransferenciaId

    INNER JOIN dbo.ArticuloSap d
        ON c.Sku = d.ProductoCodigo

    WHERE
        LTRIM(RTRIM(CONVERT(nvarchar(30), a.Consecutivo)))
            COLLATE Modern_Spanish_CI_AS
        =
        LTRIM(RTRIM(@Pedido))
            COLLATE Modern_Spanish_CI_AS
),

/* ============================================================
   ETIQUETAS ÚNICAS DEL PEDIDO
   ============================================================ */

EtiquetasPedido AS
(
    SELECT DISTINCT

        CodigoEtiqueta =
            CodigoEtiqueta
            COLLATE Modern_Spanish_CI_AS

    FROM BaseEtiquetas

    WHERE
        NULLIF(
            CodigoEtiqueta COLLATE Modern_Spanish_CI_AS,
            N''
        ) IS NOT NULL
),

/* ============================================================
   CON LOG

   En vez de recorrer toda ProduccionEtiquetacionLog con
   ROW_NUMBER(), buscamos TOP 1 solamente para las etiquetas
   que pertenecen a esta transferencia.
   ============================================================ */

ConLog AS
(
    SELECT

        b.Pedido,
        b.ProductoCodigo,
        b.ProductoNombre,
        b.Sku,
        b.CodigoEtiqueta,
        b.Kg,

        Planta =
            CONVERT(
                nvarchar(10),

                CASE
                    WHEN lt.ProduccionId IS NOT NULL
                        THEN N'TIF'

                    WHEN lp.ProduccionId IS NOT NULL
                        THEN N'P1'

                    ELSE N'SIN LOG'
                END
            )
            COLLATE Modern_Spanish_CI_AS,

        ProduccionId =
            COALESCE(
                lt.ProduccionId,
                lp.ProduccionId
            ),

        EtiquetacionId =
            COALESCE(
                lt.EtiquetacionId,
                lp.EtiquetacionId
            )

    FROM BaseEtiquetas b

    OUTER APPLY
    (
        SELECT TOP (1)

            pel.ProduccionId,
            pel.EtiquetacionId,
            pel.FechaHoraEvento

        FROM [Meat_TIF].TIF_MEAT.dbo.ProduccionEtiquetacionLog pel

        WHERE
            CONVERT(
                nvarchar(200),
                LTRIM(RTRIM(pel.CodigoEtiqueta))
            )
            COLLATE Modern_Spanish_CI_AS
            =
            b.CodigoEtiqueta
            COLLATE Modern_Spanish_CI_AS

        ORDER BY
            pel.FechaHoraEvento DESC

    ) lt

    OUTER APPLY
    (
        SELECT TOP (1)

            pel.ProduccionId,
            pel.EtiquetacionId,
            pel.FechaHoraEvento

        FROM [Meat_P1].Meat.dbo.ProduccionEtiquetacionLog pel

        WHERE
            lt.ProduccionId IS NULL

            AND CONVERT(
                    nvarchar(200),
                    LTRIM(RTRIM(pel.CodigoEtiqueta))
                )
                COLLATE Modern_Spanish_CI_AS
                =
                b.CodigoEtiqueta
                COLLATE Modern_Spanish_CI_AS

        ORDER BY
            pel.FechaHoraEvento DESC

    ) lp
),

/* ============================================================
   PRODUCCIÓN TIF
   ============================================================ */

ProdTIF AS
(
    SELECT

        pr.ProduccionId,

        SKU =
            CONVERT(nvarchar(50), pr.Articulo)
            COLLATE Modern_Spanish_CI_AS,

        FechaProduccion =
            CONVERT(date, pr.FechaProduccion),

        PesoKg =
            CAST(
                pr.PesoNeto
                AS decimal(18,4)
            ),

        pr.LoteId

    FROM [Meat_TIF].TIF_MEAT.dbo.Produccion pr
),

/* ============================================================
   PRODUCCIÓN P1
   ============================================================ */

ProdP1 AS
(
    SELECT

        pr.ProduccionId,

        SKU =
            CONVERT(nvarchar(50), pr.Articulo)
            COLLATE Modern_Spanish_CI_AS,

        FechaProduccion =
            CONVERT(date, pr.FechaProduccion),

        PesoKg =
            CAST(
                pr.PesoNeto
                AS decimal(18,4)
            ),

        pr.LoteId

    FROM [Meat_P1].Meat.dbo.Produccion pr
),

/* ============================================================
   LOTES TIF
   ============================================================ */

LoteTIF AS
(
    SELECT

        l.LoteId,

        Lote =
            CONVERT(
                nvarchar(200),
                LTRIM(RTRIM(l.Nombre))
            )
            COLLATE Modern_Spanish_CI_AS

    FROM [Meat_TIF].TIF_MEAT.dbo.Lote l
),

/* ============================================================
   LOTES P1
   ============================================================ */

LoteP1 AS
(
    SELECT

        l.LoteId,

        Lote =
            CONVERT(
                nvarchar(200),
                LTRIM(RTRIM(l.Nombre))
            )
            COLLATE Modern_Spanish_CI_AS

    FROM [Meat_P1].Meat.dbo.Lote l
),

/* ============================================================
   VIDA ÚTIL TIF
   ============================================================ */

ColTIF AS
(
    SELECT

        ColectorId,

        DiasVida =
            TRY_CONVERT(int, Interface)

    FROM [Meat_TIF].tif_CommerciaNet.dbo.colector

    WHERE
        SistemaId COLLATE Modern_Spanish_CI_AS
        =
        N'ETI' COLLATE Modern_Spanish_CI_AS
),

/* ============================================================
   VIDA ÚTIL P1
   ============================================================ */

ColP1 AS
(
    SELECT

        ColectorId,

        DiasVida =
            TRY_CONVERT(int, Interface)

    FROM [Meat_P1].CommerciaNet.dbo.colector

    WHERE
        SistemaId COLLATE Modern_Spanish_CI_AS
        =
        N'ETI' COLLATE Modern_Spanish_CI_AS
),

/* ============================================================
   DETALLE
   ============================================================ */

Detalle AS
(
    SELECT

        c.CodigoEtiqueta
            COLLATE Modern_Spanish_CI_AS
            AS CodigoEtiqueta,

        c.Planta
            COLLATE Modern_Spanish_CI_AS
            AS Planta,

        SKU =
            COALESCE
            (
                NULLIF(
                    c.Sku
                        COLLATE Modern_Spanish_CI_AS,
                    N''
                ),

                NULLIF(
                    c.ProductoCodigo
                        COLLATE Modern_Spanish_CI_AS,
                    N''
                ),

                N'SIN SKU'
                    COLLATE Modern_Spanish_CI_AS
            )
            COLLATE Modern_Spanish_CI_AS,

        Producto =
            COALESCE
            (
                NULLIF(
                    c.ProductoNombre
                        COLLATE Modern_Spanish_CI_AS,
                    N''
                ),

                N'SIN PRODUCTO'
                    COLLATE Modern_Spanish_CI_AS
            )
            COLLATE Modern_Spanish_CI_AS,

        Lote =
            COALESCE
            (
                lt.Lote
                    COLLATE Modern_Spanish_CI_AS,

                lp.Lote
                    COLLATE Modern_Spanish_CI_AS,

                N'SIN LOTE'
                    COLLATE Modern_Spanish_CI_AS
            )
            COLLATE Modern_Spanish_CI_AS,

        FechaProduccion =
            COALESCE(
                pt.FechaProduccion,
                pp.FechaProduccion
            ),

        PesoKg =
            COALESCE
            (
                pt.PesoKg,
                pp.PesoKg,
                c.Kg,
                CAST(0 AS decimal(18,4))
            ),

        DiasVida =
            COALESCE(
                ct.DiasVida,
                cp.DiasVida,
                0
            ),

        FechaCaducidad =
            CASE

                WHEN COALESCE(
                    pt.FechaProduccion,
                    pp.FechaProduccion
                ) IS NULL

                THEN NULL

                ELSE DATEADD
                (
                    DAY,

                    COALESCE(
                        ct.DiasVida,
                        cp.DiasVida,
                        0
                    ),

                    COALESCE(
                        pt.FechaProduccion,
                        pp.FechaProduccion
                    )
                )

            END,

        FechaSacrificio =
            sacrificio.FechaSacrificio

    FROM ConLog c

    /* ========================================================
       PRODUCCIÓN
       ======================================================== */

    LEFT JOIN ProdTIF pt

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'TIF'
                COLLATE Modern_Spanish_CI_AS

       AND pt.ProduccionId =
           c.ProduccionId


    LEFT JOIN ProdP1 pp

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'P1'
                COLLATE Modern_Spanish_CI_AS

       AND pp.ProduccionId =
           c.ProduccionId


    /* ========================================================
       LOTES
       ======================================================== */

    LEFT JOIN LoteTIF lt

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'TIF'
                COLLATE Modern_Spanish_CI_AS

       AND lt.LoteId =
           pt.LoteId


    LEFT JOIN LoteP1 lp

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'P1'
                COLLATE Modern_Spanish_CI_AS

       AND lp.LoteId =
           pp.LoteId


    /* ========================================================
       DÍAS DE VIDA
       ======================================================== */

    LEFT JOIN ColTIF ct

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'TIF'
                COLLATE Modern_Spanish_CI_AS

       AND ct.ColectorId =
           c.EtiquetacionId


    LEFT JOIN ColP1 cp

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'P1'
                COLLATE Modern_Spanish_CI_AS

       AND cp.ColectorId =
           c.EtiquetacionId


    /* ========================================================
       LOTE TIF PARA FECHA DE SACRIFICIO

       Si ya viene de TIF usamos directamente el LoteId de TIF.
       Si viene de P1 buscamos el lote equivalente en TIF.
       ======================================================== */

    OUTER APPLY
    (
        SELECT TOP (1)

            LoteIdTIF =
                CASE

                    WHEN c.Planta
                            COLLATE Modern_Spanish_CI_AS
                         =
                         N'TIF'
                            COLLATE Modern_Spanish_CI_AS

                    THEN pt.LoteId

                    ELSE ltf.LoteId

                END

        FROM
        (
            SELECT
                Dummy = 1
        ) d

        LEFT JOIN [Meat_TIF].TIF_MEAT.dbo.Lote ltf

            ON c.Planta
                    COLLATE Modern_Spanish_CI_AS
               =
               N'P1'
                    COLLATE Modern_Spanish_CI_AS

           AND CONVERT(
                    nvarchar(200),
                    LTRIM(RTRIM(ltf.Nombre))
               )
               COLLATE Modern_Spanish_CI_AS
               =
               lp.Lote
               COLLATE Modern_Spanish_CI_AS

        ORDER BY
            ltf.LoteId DESC

    ) loteRef


    /* ========================================================
       FECHA DE SACRIFICIO

       MAX evita que varias SolicitudReferencia dupliquen
       cajas, kilos o etiquetas.
       ======================================================== */

    OUTER APPLY
    (
        SELECT

            FechaSacrificio =
                MAX
                (
                    TRY_CONVERT(
                        date,
                        sr.Referencia,
                        103
                    )
                )

        FROM [Meat_TIF].TIF_MEAT.dbo.SolicitudReferencia sr

        WHERE
            sr.solicitudProduccionid =
            loteRef.LoteIdTIF

            AND sr.tiporeferenciaId = 47

    ) sacrificio
),

/* ============================================================
   NORMALIZADO
   ============================================================ */

Normalizado AS
(
    SELECT

        Planta =
            Planta
            COLLATE Modern_Spanish_CI_AS,

        SKU =
            SKU
            COLLATE Modern_Spanish_CI_AS,

        Producto =
            Producto
            COLLATE Modern_Spanish_CI_AS,

        Lote =
            Lote
            COLLATE Modern_Spanish_CI_AS,

        FechaSacrificio,

        FechaProduccion,

        FechaCaducidad,

        PesoKg

    FROM Detalle
)

/* ============================================================
   RESULTADO FINAL
   ============================================================ */

SELECT

    planta =
        n.Planta
        COLLATE Modern_Spanish_CI_AS,

    sku =
        n.SKU
        COLLATE Modern_Spanish_CI_AS,

    producto =
        n.Producto
        COLLATE Modern_Spanish_CI_AS,

    lote =
        n.Lote
        COLLATE Modern_Spanish_CI_AS,

    fecha_sacrificio =
        CONVERT(
            varchar(10),
            n.FechaSacrificio,
            103
        ),

    fecha_produccion =
        CONVERT(
            varchar(10),
            n.FechaProduccion,
            103
        ),

    fecha_caducidad =
        CONVERT(
            varchar(10),
            n.FechaCaducidad,
            103
        ),

    Cuenta_de_etiqueta =
        COUNT(1),

    Suma_de_kg =
        CAST(
            SUM(n.PesoKg)
            AS decimal(18,3)
        )

FROM Normalizado n

GROUP BY

    n.Planta
        COLLATE Modern_Spanish_CI_AS,

    n.SKU
        COLLATE Modern_Spanish_CI_AS,

    n.Producto
        COLLATE Modern_Spanish_CI_AS,

    n.Lote
        COLLATE Modern_Spanish_CI_AS,

    n.FechaSacrificio,

    n.FechaProduccion,

    n.FechaCaducidad

ORDER BY

    n.Planta
        COLLATE Modern_Spanish_CI_AS,

    n.SKU
        COLLATE Modern_Spanish_CI_AS,

    n.Producto
        COLLATE Modern_Spanish_CI_AS,

    n.Lote
        COLLATE Modern_Spanish_CI_AS,

    n.FechaProduccion,

    n.FechaCaducidad

OPTION (RECOMPILE);
";

        private const string SqlCaducidadTransferenciasSinSacrificio = @"
SET NOCOUNT ON;

/* ============================================================
   CADUCIDAD POR TRANSFERENCIA (TIF -> P1)
   - MISMA SALIDA DEL DTO
   - COLLATION UNIFICADA
   - BÚSQUEDA DE LOG OPTIMIZADA
   ============================================================ */

DECLARE @Pedido nvarchar(30) = @pPedido;

;WITH BaseEtiquetas AS
(
    SELECT
        a.TransferenciaId,

        Pedido =
            LTRIM(RTRIM(CONVERT(nvarchar(30), a.Consecutivo)))
            COLLATE Modern_Spanish_CI_AS,

        ProductoCodigo =
            CONVERT(nvarchar(50), d.ProductoCodigo)
            COLLATE Modern_Spanish_CI_AS,

        ProductoNombre =
            CONVERT(nvarchar(200), d.ProductoNombre)
            COLLATE Modern_Spanish_CI_AS,

        Sku =
            CONVERT(nvarchar(50), c.Sku)
            COLLATE Modern_Spanish_CI_AS,

        CodigoEtiqueta =
            CONVERT(
                nvarchar(200),
                LTRIM(RTRIM(c.CodigoEtiqueta))
            )
            COLLATE Modern_Spanish_CI_AS,

        Kg =
            CAST(
                COALESCE(c.Kg, 0)
                AS decimal(18,4)
            )

    FROM dbo.PedidosTransferencia a

    INNER JOIN dbo.TransferenciaScanEtiqueta c
        ON a.TransferenciaId = c.TransferenciaId

    INNER JOIN dbo.ArticuloSap d
        ON c.Sku = d.ProductoCodigo

    WHERE
        LTRIM(RTRIM(CONVERT(nvarchar(30), a.Consecutivo)))
            COLLATE Modern_Spanish_CI_AS
        =
        LTRIM(RTRIM(@Pedido))
            COLLATE Modern_Spanish_CI_AS
),

/* ============================================================
   ETIQUETAS ÚNICAS DEL PEDIDO
   ============================================================ */

EtiquetasPedido AS
(
    SELECT DISTINCT

        CodigoEtiqueta =
            CodigoEtiqueta
            COLLATE Modern_Spanish_CI_AS

    FROM BaseEtiquetas

    WHERE
        NULLIF(
            CodigoEtiqueta COLLATE Modern_Spanish_CI_AS,
            N''
        ) IS NOT NULL
),

/* ============================================================
   CON LOG

   En vez de recorrer toda ProduccionEtiquetacionLog con
   ROW_NUMBER(), buscamos TOP 1 solamente para las etiquetas
   que pertenecen a esta transferencia.
   ============================================================ */

ConLog AS
(
    SELECT

        b.Pedido,
        b.ProductoCodigo,
        b.ProductoNombre,
        b.Sku,
        b.CodigoEtiqueta,
        b.Kg,

        Planta =
            CONVERT(
                nvarchar(10),

                CASE
                    WHEN lt.ProduccionId IS NOT NULL
                        THEN N'TIF'

                    WHEN lp.ProduccionId IS NOT NULL
                        THEN N'P1'

                    ELSE N'SIN LOG'
                END
            )
            COLLATE Modern_Spanish_CI_AS,

        ProduccionId =
            COALESCE(
                lt.ProduccionId,
                lp.ProduccionId
            ),

        EtiquetacionId =
            COALESCE(
                lt.EtiquetacionId,
                lp.EtiquetacionId
            )

    FROM BaseEtiquetas b

    OUTER APPLY
    (
        SELECT TOP (1)

            pel.ProduccionId,
            pel.EtiquetacionId,
            pel.FechaHoraEvento

        FROM [Meat_TIF].TIF_MEAT.dbo.ProduccionEtiquetacionLog pel

        WHERE
            CONVERT(
                nvarchar(200),
                LTRIM(RTRIM(pel.CodigoEtiqueta))
            )
            COLLATE Modern_Spanish_CI_AS
            =
            b.CodigoEtiqueta
            COLLATE Modern_Spanish_CI_AS

        ORDER BY
            pel.FechaHoraEvento DESC

    ) lt

    OUTER APPLY
    (
        SELECT TOP (1)

            pel.ProduccionId,
            pel.EtiquetacionId,
            pel.FechaHoraEvento

        FROM [Meat_P1].Meat.dbo.ProduccionEtiquetacionLog pel

        WHERE
            lt.ProduccionId IS NULL

            AND CONVERT(
                    nvarchar(200),
                    LTRIM(RTRIM(pel.CodigoEtiqueta))
                )
                COLLATE Modern_Spanish_CI_AS
                =
                b.CodigoEtiqueta
                COLLATE Modern_Spanish_CI_AS

        ORDER BY
            pel.FechaHoraEvento DESC

    ) lp
),

/* ============================================================
   PRODUCCIÓN TIF
   ============================================================ */

ProdTIF AS
(
    SELECT

        pr.ProduccionId,

        SKU =
            CONVERT(nvarchar(50), pr.Articulo)
            COLLATE Modern_Spanish_CI_AS,

        FechaProduccion =
            CONVERT(date, pr.FechaProduccion),

        PesoKg =
            CAST(
                pr.PesoNeto
                AS decimal(18,4)
            ),

        pr.LoteId

    FROM [Meat_TIF].TIF_MEAT.dbo.Produccion pr
),

/* ============================================================
   PRODUCCIÓN P1
   ============================================================ */

ProdP1 AS
(
    SELECT

        pr.ProduccionId,

        SKU =
            CONVERT(nvarchar(50), pr.Articulo)
            COLLATE Modern_Spanish_CI_AS,

        FechaProduccion =
            CONVERT(date, pr.FechaProduccion),

        PesoKg =
            CAST(
                pr.PesoNeto
                AS decimal(18,4)
            ),

        pr.LoteId

    FROM [Meat_P1].Meat.dbo.Produccion pr
),

/* ============================================================
   LOTES TIF
   ============================================================ */

LoteTIF AS
(
    SELECT

        l.LoteId,

        Lote =
            CONVERT(
                nvarchar(200),
                LTRIM(RTRIM(l.Nombre))
            )
            COLLATE Modern_Spanish_CI_AS

    FROM [Meat_TIF].TIF_MEAT.dbo.Lote l
),

/* ============================================================
   LOTES P1
   ============================================================ */

LoteP1 AS
(
    SELECT

        l.LoteId,

        Lote =
            CONVERT(
                nvarchar(200),
                LTRIM(RTRIM(l.Nombre))
            )
            COLLATE Modern_Spanish_CI_AS

    FROM [Meat_P1].Meat.dbo.Lote l
),

/* ============================================================
   VIDA ÚTIL TIF
   ============================================================ */

ColTIF AS
(
    SELECT

        ColectorId,

        DiasVida =
            TRY_CONVERT(int, Interface)

    FROM [Meat_TIF].tif_CommerciaNet.dbo.colector

    WHERE
        SistemaId COLLATE Modern_Spanish_CI_AS
        =
        N'ETI' COLLATE Modern_Spanish_CI_AS
),

/* ============================================================
   VIDA ÚTIL P1
   ============================================================ */

ColP1 AS
(
    SELECT

        ColectorId,

        DiasVida =
            TRY_CONVERT(int, Interface)

    FROM [Meat_P1].CommerciaNet.dbo.colector

    WHERE
        SistemaId COLLATE Modern_Spanish_CI_AS
        =
        N'ETI' COLLATE Modern_Spanish_CI_AS
),

/* ============================================================
   DETALLE
   ============================================================ */

Detalle AS
(
    SELECT

        c.CodigoEtiqueta
            COLLATE Modern_Spanish_CI_AS
            AS CodigoEtiqueta,

        c.Planta
            COLLATE Modern_Spanish_CI_AS
            AS Planta,

        SKU =
            COALESCE
            (
                NULLIF(
                    c.Sku
                        COLLATE Modern_Spanish_CI_AS,
                    N''
                ),

                NULLIF(
                    c.ProductoCodigo
                        COLLATE Modern_Spanish_CI_AS,
                    N''
                ),

                N'SIN SKU'
                    COLLATE Modern_Spanish_CI_AS
            )
            COLLATE Modern_Spanish_CI_AS,

        Producto =
            COALESCE
            (
                NULLIF(
                    c.ProductoNombre
                        COLLATE Modern_Spanish_CI_AS,
                    N''
                ),

                N'SIN PRODUCTO'
                    COLLATE Modern_Spanish_CI_AS
            )
            COLLATE Modern_Spanish_CI_AS,

        Lote =
            COALESCE
            (
                lt.Lote
                    COLLATE Modern_Spanish_CI_AS,

                lp.Lote
                    COLLATE Modern_Spanish_CI_AS,

                N'SIN LOTE'
                    COLLATE Modern_Spanish_CI_AS
            )
            COLLATE Modern_Spanish_CI_AS,

        FechaProduccion =
            COALESCE(
                pt.FechaProduccion,
                pp.FechaProduccion
            ),

        PesoKg =
            COALESCE
            (
                pt.PesoKg,
                pp.PesoKg,
                c.Kg,
                CAST(0 AS decimal(18,4))
            ),

        DiasVida =
            COALESCE(
                ct.DiasVida,
                cp.DiasVida,
                0
            ),

        FechaCaducidad =
            CASE

                WHEN COALESCE(
                    pt.FechaProduccion,
                    pp.FechaProduccion
                ) IS NULL

                THEN NULL

                ELSE DATEADD
                (
                    DAY,

                    COALESCE(
                        ct.DiasVida,
                        cp.DiasVida,
                        0
                    ),

                    COALESCE(
                        pt.FechaProduccion,
                        pp.FechaProduccion
                    )
                )

            END

    FROM ConLog c

    /* ========================================================
       PRODUCCIÓN
       ======================================================== */

    LEFT JOIN ProdTIF pt

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'TIF'
                COLLATE Modern_Spanish_CI_AS

       AND pt.ProduccionId =
           c.ProduccionId


    LEFT JOIN ProdP1 pp

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'P1'
                COLLATE Modern_Spanish_CI_AS

       AND pp.ProduccionId =
           c.ProduccionId


    /* ========================================================
       LOTES
       ======================================================== */

    LEFT JOIN LoteTIF lt

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'TIF'
                COLLATE Modern_Spanish_CI_AS

       AND lt.LoteId =
           pt.LoteId


    LEFT JOIN LoteP1 lp

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'P1'
                COLLATE Modern_Spanish_CI_AS

       AND lp.LoteId =
           pp.LoteId


    /* ========================================================
       DÍAS DE VIDA
       ======================================================== */

    LEFT JOIN ColTIF ct

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'TIF'
                COLLATE Modern_Spanish_CI_AS

       AND ct.ColectorId =
           c.EtiquetacionId


    LEFT JOIN ColP1 cp

        ON c.Planta
                COLLATE Modern_Spanish_CI_AS
            =
           N'P1'
                COLLATE Modern_Spanish_CI_AS

       AND cp.ColectorId =
           c.EtiquetacionId


),

/* ============================================================
   NORMALIZADO
   ============================================================ */

Normalizado AS
(
    SELECT

        Planta =
            Planta
            COLLATE Modern_Spanish_CI_AS,

        SKU =
            SKU
            COLLATE Modern_Spanish_CI_AS,

        Producto =
            Producto
            COLLATE Modern_Spanish_CI_AS,

        Lote =
            Lote
            COLLATE Modern_Spanish_CI_AS,

        FechaProduccion,

        FechaCaducidad,

        PesoKg

    FROM Detalle
)

/* ============================================================
   RESULTADO FINAL
   ============================================================ */

SELECT

    planta =
        n.Planta
        COLLATE Modern_Spanish_CI_AS,

    sku =
        n.SKU
        COLLATE Modern_Spanish_CI_AS,

    producto =
        n.Producto
        COLLATE Modern_Spanish_CI_AS,

    lote =
        n.Lote
        COLLATE Modern_Spanish_CI_AS,

    fecha_sacrificio =
        CAST(N'' AS varchar(10)),

    fecha_produccion =
        CONVERT(
            varchar(10),
            n.FechaProduccion,
            103
        ),

    fecha_caducidad =
        CONVERT(
            varchar(10),
            n.FechaCaducidad,
            103
        ),

    Cuenta_de_etiqueta =
        COUNT(1),

    Suma_de_kg =
        CAST(
            SUM(n.PesoKg)
            AS decimal(18,3)
        )

FROM Normalizado n

GROUP BY

    n.Planta
        COLLATE Modern_Spanish_CI_AS,

    n.SKU
        COLLATE Modern_Spanish_CI_AS,

    n.Producto
        COLLATE Modern_Spanish_CI_AS,

    n.Lote
        COLLATE Modern_Spanish_CI_AS,

    n.FechaProduccion,

    n.FechaCaducidad

ORDER BY

    n.Planta
        COLLATE Modern_Spanish_CI_AS,

    n.SKU
        COLLATE Modern_Spanish_CI_AS,

    n.Producto
        COLLATE Modern_Spanish_CI_AS,

    n.Lote
        COLLATE Modern_Spanish_CI_AS,

    n.FechaProduccion,

    n.FechaCaducidad

OPTION (RECOMPILE);
";

        private async Task<List<AvisoMovilizacionDTO>> ObtenerAvisoMovilizacionTransferenciaAsync(
            string pedido,
            CancellationToken ct)
        {
            pedido = (pedido ?? "").Trim();

            if (string.IsNullOrWhiteSpace(pedido))
                return new List<AvisoMovilizacionDTO>();

            var conn = _context.Database.GetDbConnection();

            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync(ct);

            var cmd = new CommandDefinition(
                SqlCaducidadTransferencias,
                new { pPedido = pedido },
                cancellationToken: ct,
                commandTimeout: 600
            );

            return (await conn.QueryAsync<AvisoMovilizacionDTO>(cmd)).ToList();
        }


        // ============================================================
        // AVISOS DE MOVILIZACIÓN - TRANSFERENCIAS
        // Se consumen desde la misma pantalla de ProcesosCG/AvisosMovilizacion.
        // Listado: dbo.RomaneoTransferencias
        // Detalle sanitario: misma consulta usada por ExportCaducidadTransferencias.
        // ============================================================

        [HttpGet("Transferencias/AvisosMovilizacionData")]
        public async Task<IActionResult> AvisosMovilizacionDataTransferencias(
            DateTime? desde,
            DateTime? hasta,
            string? cliente = "",
            string? venta = "",
            string? lote = "",
            CancellationToken ct = default)
        {
            try
            {
                var hoy = DateTime.Today;
                var d1 = (desde ?? hoy.AddDays(-7)).Date;
                var d2 = (hasta ?? hoy).Date;

                if (d2 < d1)
                    (d1, d2) = (d2, d1);

                var raw = await _context.Set<RomaneoTransferenciasRowVM>()
                    .FromSqlRaw("SELECT * FROM dbo.RomaneoTransferencias")
                    .AsNoTracking()
                    .Where(x => x.Fecha >= d1 && x.Fecha < d2.AddDays(1))
                    .OrderBy(x => x.Fecha)
                    .ThenBy(x => x.Pedido)
                    .ThenBy(x => x.Tarima)
                    .ThenBy(x => x.ProductoCodigo)
                    .ToListAsync(ct);

                var filtroDestino = (cliente ?? "").Trim();
                var filtroPedido = (venta ?? "").Trim();
                var filtroLote = (lote ?? "").Trim();

                if (!string.IsNullOrWhiteSpace(filtroDestino))
                {
                    raw = raw
                        .Where(x => (x.Destino ?? "")
                            .Contains(filtroDestino, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                if (!string.IsNullOrWhiteSpace(filtroPedido))
                {
                    raw = raw
                        .Where(x => (x.Pedido ?? "")
                            .Contains(filtroPedido, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                var grupos = raw
                    .Where(x => !string.IsNullOrWhiteSpace(x.Pedido))
                    .GroupBy(x => new
                    {
                        Pedido = (x.Pedido ?? "").Trim(),
                        Fecha = x.Fecha.Date,
                        Destino = (x.Destino ?? "").Trim()
                    })
                    .OrderBy(g => g.Key.Fecha)
                    .ThenBy(g => g.Key.Pedido)
                    .ToList();

                // El lote no existe directamente en RomaneoTransferencias.
                // Sólo si el usuario captura lote consultamos el detalle sanitario
                // de cada transferencia y conservamos las que sí tengan coincidencia.
                if (!string.IsNullOrWhiteSpace(filtroLote))
                {
                    var pedidosConLote = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var pedido in grupos.Select(g => g.Key.Pedido).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        ct.ThrowIfCancellationRequested();

                        var detalle = await ObtenerAvisoMovilizacionTransferenciaAsync(pedido, ct);

                        if (detalle.Any(x =>
                            (x.lote ?? "").Contains(filtroLote, StringComparison.OrdinalIgnoreCase)))
                        {
                            pedidosConLote.Add(pedido);
                        }
                    }

                    grupos = grupos
                        .Where(g => pedidosConLote.Contains(g.Key.Pedido))
                        .ToList();
                }

                var rows = grupos.Select(g => new
                {
                    planta = "TRANSFER",
                    origen = "Transferencias",
                    solicitudSurtidoId = g.Key.Pedido,
                    fechaVentaTxt = g.Key.Fecha.ToString("dd/MM/yyyy"),
                    venta = g.Key.Pedido,
                    cliente = g.Key.Destino,
                    totalPartidas = g
                        .Select(x => (x.ProductoCodigo ?? "").Trim())
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count(),
                    totalCajas = g.Sum(x => x.Cajas),
                    totalKg = g.Sum(x => x.Peso)
                }).ToList();

                return Ok(new
                {
                    ok = true,
                    source = "TRANSFER",
                    planta = "Transferencias",
                    desde = d1.ToString("yyyy-MM-dd"),
                    hasta = d2.ToString("yyyy-MM-dd"),
                    totalSolicitudes = rows.Count,
                    totalCajas = rows.Sum(x => x.totalCajas),
                    totalKg = rows.Sum(x => x.totalKg),
                    rows
                });
            }
            catch (OperationCanceledException)
            {
                return StatusCode(499, new
                {
                    ok = false,
                    source = "TRANSFER",
                    msg = "Consulta cancelada por cambio de filtro."
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    ok = false,
                    source = "TRANSFER",
                    msg = "No se pudieron cargar los avisos de movilización de transferencias.",
                    error = ex.Message,
                    inner = ex.InnerException?.Message
                });
            }
        }

        [HttpGet("Transferencias/AvisosMovilizacionDetalle")]
        public async Task<IActionResult> AvisosMovilizacionDetalleTransferencias(
            string id,
            CancellationToken ct = default)
        {
            try
            {
                id = (id ?? "").Trim();

                if (string.IsNullOrWhiteSpace(id))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        source = "TRANSFER",
                        msg = "Transferencia requerida."
                    });
                }

                /*
                 * PRIMERA ETAPA: DETALLE BÁSICO RÁPIDO
                 *
                 * Aquí NO consultamos:
                 * - ProduccionEtiquetacionLog
                 * - Produccion
                 * - Lote
                 * - Colector
                 * - SolicitudReferencia
                 *
                 * Sólo regresamos SKU, producto, cajas y kg para que
                 * el modal muestre información inmediatamente.
                 */
                const string sql = @"
SET NOCOUNT ON;

DECLARE @Pedido nvarchar(30) = @pPedido;

;WITH Base AS
(
    SELECT
        Sku =
            CONVERT(nvarchar(50), c.Sku)
            COLLATE Modern_Spanish_CI_AS,

        Producto =
            COALESCE(
                NULLIF(
                    CONVERT(nvarchar(200), d.ProductoNombre)
                    COLLATE Modern_Spanish_CI_AS,
                    N''
                ),
                CONVERT(nvarchar(50), c.Sku)
                COLLATE Modern_Spanish_CI_AS
            )
            COLLATE Modern_Spanish_CI_AS,

        Kg =
            CAST(
                COALESCE(c.Kg, 0)
                AS decimal(18,4)
            )

    FROM dbo.PedidosTransferencia a

    INNER JOIN dbo.TransferenciaScanEtiqueta c
        ON c.TransferenciaId = a.TransferenciaId

    LEFT JOIN dbo.ArticuloSap d
        ON CONVERT(nvarchar(50), d.ProductoCodigo)
               COLLATE Modern_Spanish_CI_AS
         =
           CONVERT(nvarchar(50), c.Sku)
               COLLATE Modern_Spanish_CI_AS

    WHERE
        LTRIM(RTRIM(CONVERT(nvarchar(30), a.Consecutivo)))
            COLLATE Modern_Spanish_CI_AS
        =
        LTRIM(RTRIM(@Pedido))
            COLLATE Modern_Spanish_CI_AS
)

SELECT
    planta =
        N'TRANSFER'
        COLLATE Modern_Spanish_CI_AS,

    sku =
        b.Sku
        COLLATE Modern_Spanish_CI_AS,

    producto =
        b.Producto
        COLLATE Modern_Spanish_CI_AS,

    lote =
        N''
        COLLATE Modern_Spanish_CI_AS,

    fecha_sacrificio =
        N'',

    fecha_produccion =
        N'',

    fecha_caducidad =
        N'',

    Cuenta_de_etiqueta =
        COUNT(1),

    Suma_de_kg =
        CAST(
            SUM(b.Kg)
            AS decimal(18,3)
        )

FROM Base b

GROUP BY
    b.Sku
        COLLATE Modern_Spanish_CI_AS,

    b.Producto
        COLLATE Modern_Spanish_CI_AS

ORDER BY
    b.Sku
        COLLATE Modern_Spanish_CI_AS;
";

                var conn = _context.Database.GetDbConnection();

                if (conn.State != ConnectionState.Open)
                    await conn.OpenAsync(ct);

                var cmd = new CommandDefinition(
                    sql,
                    new
                    {
                        pPedido = id
                    },
                    cancellationToken: ct,
                    commandTimeout: 30
                );

                var data = (
                    await conn.QueryAsync<AvisoMovilizacionDTO>(cmd)
                ).ToList();

                var rows = data
                    .Select((x, index) => new
                    {
                        detalleKey =
                            $"{id}|BASICO|{x.sku}|{index}",

                        solicitudSurtidoId =
                            id,

                        sku =
                            x.sku ?? "",

                        producto =
                            x.producto ?? "",

                        /*
                         * El navegador sustituirá estos textos cuando
                         * termine la segunda consulta sanitaria.
                         */
                        lote =
                            "Consultando...",

                        fechaSacrificioTxt =
                            "Consultando...",

                        fechaProduccionTxt =
                            "Consultando...",

                        fechaCaducidadTxt =
                            "Consultando...",

                        cuentaDeEtiqueta =
                            x.Cuenta_de_etiqueta,

                        sumaDeKg =
                            x.Suma_de_kg,

                        requiereTif =
                            true,

                        estadoTif =
                            "PENDIENTE",

                        mensajeTif =
                            "Consultando lote y fechas..."
                    })
                    .ToList();

                return Ok(new
                {
                    ok = true,
                    source = "TRANSFER",
                    planta = "Transferencias",
                    solicitud = id,
                    etapa = "BASICO",
                    sanitarioPendiente = true,
                    totalPartidas = rows.Count,
                    totalCajas = rows.Sum(x => x.cuentaDeEtiqueta),
                    totalKg = rows.Sum(x => x.sumaDeKg),
                    rows
                });
            }
            catch (OperationCanceledException)
            {
                return StatusCode(
                    499,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "BASICO_CANCELADO",
                        msg = "Consulta básica cancelada."
                    }
                );
            }
            catch (SqlException ex)
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "BASICO_SQL",
                        msg = "No se pudo cargar el detalle básico de la transferencia.",
                        sqlErrorNumber = ex.Number,
                        error = ex.Message,
                        inner = ex.InnerException?.Message
                    }
                );
            }
            catch (Exception ex)
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "BASICO_ERROR",
                        msg = "No se pudo cargar el detalle básico de la transferencia.",
                        error = ex.Message,
                        inner = ex.InnerException?.Message
                    }
                );
            }
        }


        /*
         * SEGUNDA ETAPA:
         * lote + fecha sacrificio + producción + caducidad.
         *
         * Conserva SqlCaducidadTransferencias y
         * ObtenerAvisoMovilizacionTransferenciaAsync tal como están.
         * Este endpoint se ejecuta DESPUÉS de que el navegador ya mostró
         * SKU / producto / cajas / kg.
         */
        [HttpGet("Transferencias/AvisosMovilizacionDetalleSanitario")]
        public async Task<IActionResult> AvisosMovilizacionDetalleSanitarioTransferencias(
            string id,
            CancellationToken ct = default)
        {
            var inicio = DateTime.UtcNow;

            try
            {
                id = (id ?? "").Trim();

                if (string.IsNullOrWhiteSpace(id))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "VALIDACION",
                        msg = "Transferencia requerida."
                    });
                }

                /*
                 * ==========================================================
                 * OPTIMIZACIÓN REAL
                 *
                 * Antes:
                 *   - OUTER APPLY por cada etiqueta.
                 *   - CONVERT/LTRIM/RTRIM sobre pel.CodigoEtiqueta.
                 *   - 964 etiquetas podían provocar cientos de búsquedas
                 *     contra ProduccionEtiquetacionLog.
                 *
                 * Ahora:
                 *   1) Sacamos las etiquetas de la transferencia.
                 *   2) Buscamos TODAS las etiquetas de una sola vez en TIF.
                 *   3) Sólo las faltantes se buscan en P1.
                 *   4) Producción/lote se consultan por ProduccionId.
                 *   5) Vida útil se consulta por EtiquetacionId.
                 *
                 * NO se usa linked-server para recorrer los logs.
                 * NO se aplica LTRIM/RTRIM/CONVERT a CodigoEtiqueta del log,
                 * por lo que SQL Server puede aprovechar un índice sobre
                 * CodigoEtiqueta si existe.
                 * ==========================================================
                 */

                // ----------------------------------------------------------
                // 1. ETIQUETAS BASE DE LA TRANSFERENCIA
                // ----------------------------------------------------------
                const string sqlBase = @"
SET NOCOUNT ON;

SELECT
    CodigoEtiqueta =
        LTRIM(RTRIM(CONVERT(nvarchar(200), c.CodigoEtiqueta))),

    Sku =
        LTRIM(RTRIM(CONVERT(nvarchar(50), c.Sku))),

    Producto =
        COALESCE(
            NULLIF(
                LTRIM(RTRIM(CONVERT(nvarchar(200), aSap.ProductoNombre))),
                N''
            ),
            LTRIM(RTRIM(CONVERT(nvarchar(50), c.Sku)))
        ),

    Kg =
        CAST(
            COALESCE(c.Kg, 0)
            AS decimal(18,4)
        )

FROM dbo.PedidosTransferencia t

INNER JOIN dbo.TransferenciaScanEtiqueta c
    ON c.TransferenciaId = t.TransferenciaId

OUTER APPLY
(
    SELECT TOP (1)
        a.ProductoNombre
    FROM dbo.ArticuloSap a
    WHERE a.ProductoCodigo = c.Sku
) aSap

WHERE
    t.Consecutivo = @Pedido

    AND NULLIF(
        LTRIM(RTRIM(CONVERT(nvarchar(200), c.CodigoEtiqueta))),
        N''
    ) IS NOT NULL;
";

                var connLocal = _context.Database.GetDbConnection();

                if (connLocal.State != ConnectionState.Open)
                    await connLocal.OpenAsync(ct);

                var baseRows = (
                    await connLocal.QueryAsync(
                        new CommandDefinition(
                            sqlBase,
                            new
                            {
                                Pedido = id
                            },
                            cancellationToken: ct,
                            commandTimeout: 30
                        )
                    )
                ).ToList();

                if (baseRows.Count == 0)
                {
                    return Ok(new
                    {
                        ok = true,
                        source = "TRANSFER",
                        planta = "Transferencias",
                        solicitud = id,
                        etapa = "PRODUCCION",
                        sacrificioPendiente = false,
                        tiempoSegundos = Math.Round(
                            (DateTime.UtcNow - inicio).TotalSeconds,
                            2
                        ),
                        totalPartidas = 0,
                        totalCajas = 0,
                        totalKg = 0m,
                        rows = Array.Empty<object>()
                    });
                }

                var codigos = baseRows
                    .Select(x => Convert.ToString((object)x.CodigoEtiqueta) ?? string.Empty)
                    .Select(x => x.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // ----------------------------------------------------------
                // Helpers locales
                // ----------------------------------------------------------
                async Task<Dictionary<string, (int ProduccionId, int EtiquetacionId)>>
                    BuscarLogsAsync(
                        string connectionString,
                        IEnumerable<string> etiquetas)
                {
                    var resultado =
                        new Dictionary<
                            string,
                            (int ProduccionId, int EtiquetacionId)
                        >(StringComparer.OrdinalIgnoreCase);

                    var lista = etiquetas
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (lista.Count == 0)
                        return resultado;

                    await using var cn = new SqlConnection(connectionString);
                    await cn.OpenAsync(ct);

                    // 1500 mantiene margen respecto al límite de parámetros.
                    const int tamanoLote = 1500;

                    for (int i = 0; i < lista.Count; i += tamanoLote)
                    {
                        ct.ThrowIfCancellationRequested();

                        var bloque = lista
                            .Skip(i)
                            .Take(tamanoLote)
                            .ToArray();

                        const string sql = @"
SET NOCOUNT ON;

;WITH X AS
(
    SELECT
        pel.CodigoEtiqueta,
        pel.ProduccionId,
        pel.EtiquetacionId,

        rn =
            ROW_NUMBER() OVER
            (
                PARTITION BY pel.CodigoEtiqueta
                ORDER BY pel.FechaHoraEvento DESC
            )

    FROM dbo.ProduccionEtiquetacionLog pel

    WHERE
        pel.CodigoEtiqueta IN @Codigos
)

SELECT
    CodigoEtiqueta,
    ProduccionId,
    EtiquetacionId

FROM X

WHERE rn = 1;
";

                        var filas = (
                            await cn.QueryAsync(
                                new CommandDefinition(
                                    sql,
                                    new
                                    {
                                        Codigos = bloque
                                    },
                                    cancellationToken: ct,
                                    commandTimeout: 90
                                )
                            )
                        ).ToList();

                        foreach (var x in filas)
                        {
                            var codigo =
                                (Convert.ToString(x.CodigoEtiqueta) ?? "").Trim();

                            if (string.IsNullOrWhiteSpace(codigo))
                                continue;

                            int produccionId =
                                x.ProduccionId == null
                                    ? 0
                                    : Convert.ToInt32(x.ProduccionId);

                            int etiquetacionId =
                                x.EtiquetacionId == null
                                    ? 0
                                    : Convert.ToInt32(x.EtiquetacionId);

                            resultado[codigo] =
                                (
                                    produccionId,
                                    etiquetacionId
                                );
                        }
                    }

                    return resultado;
                }


                async Task<Dictionary<int, (
                    DateTime? FechaProduccion,
                    decimal? PesoKg,
                    int? LoteId,
                    string Lote)>>
                    BuscarProduccionAsync(
                        string connectionString,
                        IEnumerable<int> producciones)
                {
                    var resultado =
                        new Dictionary<
                            int,
                            (
                                DateTime? FechaProduccion,
                                decimal? PesoKg,
                                int? LoteId,
                                string Lote
                            )
                        >();

                    var ids = producciones
                        .Where(x => x > 0)
                        .Distinct()
                        .ToList();

                    if (ids.Count == 0)
                        return resultado;

                    await using var cn = new SqlConnection(connectionString);
                    await cn.OpenAsync(ct);

                    const int tamanoLote = 1500;

                    for (int i = 0; i < ids.Count; i += tamanoLote)
                    {
                        ct.ThrowIfCancellationRequested();

                        var bloque = ids
                            .Skip(i)
                            .Take(tamanoLote)
                            .ToArray();

                        const string sql = @"
SET NOCOUNT ON;

SELECT
    p.ProduccionId,

    FechaProduccion =
        CONVERT(date, p.FechaProduccion),

    PesoKg =
        CAST(
            p.PesoNeto
            AS decimal(18,4)
        ),

    p.LoteId,

    Lote =
        LTRIM(RTRIM(CONVERT(nvarchar(200), l.Nombre)))

FROM dbo.Produccion p

LEFT JOIN dbo.Lote l
    ON l.LoteId = p.LoteId

WHERE
    p.ProduccionId IN @Ids;
";

                        var filas = (
                            await cn.QueryAsync(
                                new CommandDefinition(
                                    sql,
                                    new
                                    {
                                        Ids = bloque
                                    },
                                    cancellationToken: ct,
                                    commandTimeout: 60
                                )
                            )
                        ).ToList();

                        foreach (var x in filas)
                        {
                            int produccionId =
                                Convert.ToInt32(x.ProduccionId);

                            DateTime? fechaProduccion = null;

                            if (x.FechaProduccion != null)
                                fechaProduccion =
                                    Convert.ToDateTime(x.FechaProduccion);

                            decimal? peso = null;

                            if (x.PesoKg != null)
                                peso =
                                    Convert.ToDecimal(x.PesoKg);

                            int? loteId = null;

                            if (x.LoteId != null)
                                loteId =
                                    Convert.ToInt32(x.LoteId);

                            string lote =
                                (Convert.ToString(x.Lote) ?? "").Trim();

                            resultado[produccionId] =
                                (
                                    fechaProduccion,
                                    peso,
                                    loteId,
                                    lote
                                );
                        }
                    }

                    return resultado;
                }


                async Task<Dictionary<int, int>>
                    BuscarVidaUtilAsync(
                        string connectionString,
                        string baseCommerciaNet,
                        IEnumerable<int> etiquetaciones)
                {
                    var resultado =
                        new Dictionary<int, int>();

                    var ids = etiquetaciones
                        .Where(x => x > 0)
                        .Distinct()
                        .ToList();

                    if (ids.Count == 0)
                        return resultado;

                    await using var cn = new SqlConnection(connectionString);
                    await cn.OpenAsync(ct);

                    const int tamanoLote = 1500;

                    for (int i = 0; i < ids.Count; i += tamanoLote)
                    {
                        ct.ThrowIfCancellationRequested();

                        var bloque = ids
                            .Skip(i)
                            .Take(tamanoLote)
                            .ToArray();

                        var sql = $@"
SET NOCOUNT ON;

SELECT
    ColectorId,

    DiasVida =
        TRY_CONVERT(
            int,
            Interface
        )

FROM [{baseCommerciaNet}].dbo.colector

WHERE
    ColectorId IN @Ids

    AND SistemaId = 'ETI';
";

                        var filas = (
                            await cn.QueryAsync(
                                new CommandDefinition(
                                    sql,
                                    new
                                    {
                                        Ids = bloque
                                    },
                                    cancellationToken: ct,
                                    commandTimeout: 60
                                )
                            )
                        ).ToList();

                        foreach (var x in filas)
                        {
                            int colectorId =
                                Convert.ToInt32(x.ColectorId);

                            int dias =
                                x.DiasVida == null
                                    ? 0
                                    : Convert.ToInt32(x.DiasVida);

                            resultado[colectorId] = dias;
                        }
                    }

                    return resultado;
                }


                // ----------------------------------------------------------
                // 2. BUSCAR LOGS EN BLOQUE
                // ----------------------------------------------------------
                var csTif =
                    _cfg.GetConnectionString("CadenaMeatTIF");

                var csP1 =
                    _cfg.GetConnectionString("CadenaMeatP1");

                if (string.IsNullOrWhiteSpace(csTif))
                {
                    throw new InvalidOperationException(
                        "No está configurada la conexión CadenaMeatTIF."
                    );
                }

                if (string.IsNullOrWhiteSpace(csP1))
                {
                    throw new InvalidOperationException(
                        "No está configurada la conexión CadenaMeatP1."
                    );
                }

                var logsTif =
                    await BuscarLogsAsync(
                        csTif,
                        codigos
                    );

                var faltantesP1 = codigos
                    .Where(x => !logsTif.ContainsKey(x))
                    .ToList();

                var logsP1 =
                    await BuscarLogsAsync(
                        csP1,
                        faltantesP1
                    );

                // ----------------------------------------------------------
                // 3. PRODUCCIÓN / LOTE POR IDs
                // ----------------------------------------------------------
                var prodTif =
                    await BuscarProduccionAsync(
                        csTif,
                        logsTif.Values
                            .Select(x => x.ProduccionId)
                    );

                var prodP1 =
                    await BuscarProduccionAsync(
                        csP1,
                        logsP1.Values
                            .Select(x => x.ProduccionId)
                    );

                // ----------------------------------------------------------
                // 4. VIDA ÚTIL POR ETIQUETACIONID
                // ----------------------------------------------------------
                var vidaTif =
                    await BuscarVidaUtilAsync(
                        csTif,
                        "tif_CommerciaNet",
                        logsTif.Values
                            .Select(x => x.EtiquetacionId)
                    );

                var vidaP1 =
                    await BuscarVidaUtilAsync(
                        csP1,
                        "CommerciaNet",
                        logsP1.Values
                            .Select(x => x.EtiquetacionId)
                    );

                // ----------------------------------------------------------
                // 5. ARMAR DETALLE POR ETIQUETA
                // ----------------------------------------------------------
                var detalle = new List<(
                    string Planta,
                    string Sku,
                    string Producto,
                    string Lote,
                    DateTime? FechaProduccion,
                    DateTime? FechaCaducidad,
                    decimal PesoKg
                )>();

                foreach (var b in baseRows)
                {
                    ct.ThrowIfCancellationRequested();

                    string codigo =
                        (Convert.ToString(b.CodigoEtiqueta) ?? "").Trim();

                    string sku =
                        (Convert.ToString(b.Sku) ?? "").Trim();

                    string producto =
                        (Convert.ToString(b.Producto) ?? "").Trim();

                    decimal kgBase =
                        b.Kg == null
                            ? 0m
                            : Convert.ToDecimal(b.Kg);

                    string planta = "SIN LOG";
                    string lote = "SIN LOTE";

                    DateTime? fechaProduccion = null;
                    DateTime? fechaCaducidad = null;

                    decimal pesoKg = kgBase;

                    if (logsTif.TryGetValue(
                        codigo,
                        out var logTif))
                    {
                        planta = "TIF";

                        if (prodTif.TryGetValue(
                            logTif.ProduccionId,
                            out var prod))
                        {
                            lote =
                                string.IsNullOrWhiteSpace(prod.Lote)
                                    ? "SIN LOTE"
                                    : prod.Lote;

                            fechaProduccion =
                                prod.FechaProduccion;

                            pesoKg =
                                prod.PesoKg
                                ?? kgBase;
                        }

                        vidaTif.TryGetValue(
                            logTif.EtiquetacionId,
                            out var diasVida
                        );

                        if (fechaProduccion.HasValue)
                        {
                            fechaCaducidad =
                                fechaProduccion.Value.AddDays(
                                    diasVida
                                );
                        }
                    }
                    else if (logsP1.TryGetValue(
                        codigo,
                        out var logP1))
                    {
                        planta = "P1";

                        if (prodP1.TryGetValue(
                            logP1.ProduccionId,
                            out var prod))
                        {
                            lote =
                                string.IsNullOrWhiteSpace(prod.Lote)
                                    ? "SIN LOTE"
                                    : prod.Lote;

                            fechaProduccion =
                                prod.FechaProduccion;

                            pesoKg =
                                prod.PesoKg
                                ?? kgBase;
                        }

                        vidaP1.TryGetValue(
                            logP1.EtiquetacionId,
                            out var diasVida
                        );

                        if (fechaProduccion.HasValue)
                        {
                            fechaCaducidad =
                                fechaProduccion.Value.AddDays(
                                    diasVida
                                );
                        }
                    }

                    detalle.Add(
                        (
                            planta,
                            sku,
                            producto,
                            lote,
                            fechaProduccion,
                            fechaCaducidad,
                            pesoKg
                        )
                    );
                }

                // ----------------------------------------------------------
                // 6. AGRUPAR EXACTAMENTE PARA LA TABLA DEL MODAL
                // ----------------------------------------------------------
                var rows = detalle
                    .GroupBy(
                        x => new
                        {
                            x.Planta,
                            x.Sku,
                            x.Producto,
                            x.Lote,
                            x.FechaProduccion,
                            x.FechaCaducidad
                        }
                    )
                    .OrderBy(x => x.Key.Planta)
                    .ThenBy(x => x.Key.Sku)
                    .ThenBy(x => x.Key.Lote)
                    .Select(
                        (g, index) => new
                        {
                            detalleKey =
                                $"{id}|{g.Key.Sku}|{g.Key.Lote}|{g.Key.FechaProduccion:yyyy-MM-dd}|{index}",

                            solicitudSurtidoId =
                                id,

                            sku =
                                g.Key.Sku,

                            producto =
                                g.Key.Producto,

                            lote =
                                g.Key.Lote,

                            fechaSacrificioTxt =
                                "Consultando...",

                            fechaProduccionTxt =
                                g.Key.FechaProduccion.HasValue
                                    ? g.Key.FechaProduccion.Value.ToString("dd/MM/yyyy")
                                    : "",

                            fechaCaducidadTxt =
                                g.Key.FechaCaducidad.HasValue
                                    ? g.Key.FechaCaducidad.Value.ToString("dd/MM/yyyy")
                                    : "",

                            cuentaDeEtiqueta =
                                g.Count(),

                            sumaDeKg =
                                Math.Round(
                                    g.Sum(x => x.PesoKg),
                                    3
                                ),

                            requiereTif =
                                true,

                            estadoTif =
                                "PENDIENTE_SACRIFICIO",

                            mensajeTif =
                                "Consultando fecha de sacrificio..."
                        }
                    )
                    .ToList();

                var tiempoMs =
                    (DateTime.UtcNow - inicio)
                    .TotalMilliseconds;

                return Ok(new
                {
                    ok = true,
                    source = "TRANSFER",
                    planta = "Transferencias",
                    solicitud = id,
                    etapa = "PRODUCCION_BATCH",
                    estrategia = "BUSQUEDA_POR_LOTES",
                    sacrificioPendiente = true,

                    etiquetasTransferencia =
                        baseRows.Count,

                    etiquetasConLogTif =
                        logsTif.Count,

                    etiquetasConLogP1 =
                        logsP1.Count,

                    etiquetasSinLog =
                        codigos.Count
                        - logsTif.Count
                        - logsP1.Count,

                    tiempoSegundos =
                        Math.Round(
                            tiempoMs / 1000d,
                            2
                        ),

                    totalPartidas =
                        rows.Count,

                    totalCajas =
                        rows.Sum(
                            x => x.cuentaDeEtiqueta
                        ),

                    totalKg =
                        rows.Sum(
                            x => x.sumaDeKg
                        ),

                    rows
                });
            }
            catch (SqlException ex) when (ex.Number == -2)
            {
                var tiempoMs =
                    (DateTime.UtcNow - inicio)
                    .TotalMilliseconds;

                return StatusCode(
                    504,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "PRODUCCION_BATCH_TIMEOUT",
                        solicitud = id,
                        msg =
                            "La búsqueda por lotes de etiquetas excedió el tiempo permitido.",
                        tiempoSegundos =
                            Math.Round(
                                tiempoMs / 1000d,
                                2
                            ),
                        sqlErrorNumber = ex.Number,
                        error = ex.Message,
                        inner = ex.InnerException?.Message
                    }
                );
            }
            catch (OperationCanceledException)
            {
                return StatusCode(
                    499,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "PRODUCCION_BATCH_CANCELADO",
                        solicitud = id,
                        msg = "La consulta fue cancelada."
                    }
                );
            }
            catch (Exception ex)
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "PRODUCCION_BATCH_ERROR",
                        solicitud = id,
                        msg =
                            "No fue posible obtener lote, producción y caducidad.",
                        tipoError =
                            ex.GetType().FullName,
                        error =
                            ex.Message,
                        inner =
                            ex.InnerException?.Message,
                        errorBase =
                            ex.GetBaseException().Message
                    }
                );
            }
        }


        [HttpGet("Transferencias/AvisosMovilizacionDetalleSacrificio")]
        public async Task<IActionResult> AvisosMovilizacionDetalleSacrificioTransferencias(
            string id,
            [FromQuery] List<string>? lotes,
            CancellationToken ct = default)
        {
            var inicio = DateTime.UtcNow;

            try
            {
                id = (id ?? "").Trim();

                if (string.IsNullOrWhiteSpace(id))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "VALIDACION",
                        msg = "Transferencia requerida."
                    });
                }

                var lotesSolicitados =
                    (lotes ?? new List<string>())
                    .Select(x => (x ?? "").Trim())
                    .Where(x =>
                        !string.IsNullOrWhiteSpace(x)
                        && !x.Equals(
                            "SIN LOTE",
                            StringComparison.OrdinalIgnoreCase
                        )
                        && !x.Equals(
                            "Consultando...",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(200)
                    .ToList();

                if (lotesSolicitados.Count == 0)
                {
                    return Ok(new
                    {
                        ok = true,
                        source = "TRANSFER",
                        solicitud = id,
                        etapa = "SACRIFICIO",
                        totalLotes = 0,
                        encontrados = 0,
                        rows = Array.Empty<object>()
                    });
                }

                var csTif =
                    _cfg.GetConnectionString("CadenaMeatTIF");

                if (string.IsNullOrWhiteSpace(csTif))
                {
                    throw new InvalidOperationException(
                        "No está configurada la conexión CadenaMeatTIF."
                    );
                }

                /*
                 * Consulta DIRECTA a TIF_MEAT.
                 * Ya no usamos linked-server ni aplicamos funciones
                 * sobre sr.solicitudProduccionid.
                 */
                const string sql = @"
SET NOCOUNT ON;

;WITH Lotes AS
(
    SELECT
        l.LoteId,
        Lote =
            LTRIM(RTRIM(CONVERT(nvarchar(200), l.Nombre)))

    FROM dbo.Lote l

    WHERE
        l.Nombre IN @Lotes
)

SELECT
    l.Lote,

    FechaSacrificio =
        MAX(
            TRY_CONVERT(
                date,
                sr.Referencia,
                103
            )
        )

FROM Lotes l

LEFT JOIN dbo.SolicitudReferencia sr
    ON sr.solicitudProduccionid = l.LoteId
   AND sr.tiporeferenciaId = 47

GROUP BY
    l.Lote;
";

                await using var cn =
                    new SqlConnection(csTif);

                await cn.OpenAsync(ct);

                var datos = (
                    await cn.QueryAsync(
                        new CommandDefinition(
                            sql,
                            new
                            {
                                Lotes = lotesSolicitados
                            },
                            cancellationToken: ct,
                            commandTimeout: 60
                        )
                    )
                ).ToList();

                var fechas =
                    new Dictionary<string, DateTime?>(
                        StringComparer.OrdinalIgnoreCase
                    );

                foreach (var x in datos)
                {
                    string lote =
                        (Convert.ToString(x.Lote) ?? "").Trim();

                    DateTime? fecha = null;

                    if (x.FechaSacrificio != null)
                    {
                        fecha =
                            Convert.ToDateTime(
                                x.FechaSacrificio
                            );
                    }

                    if (!string.IsNullOrWhiteSpace(lote))
                        fechas[lote] = fecha;
                }

                var rows =
                    lotesSolicitados
                    .Select(lote =>
                    {
                        fechas.TryGetValue(
                            lote,
                            out var fecha
                        );

                        return new
                        {
                            lote,

                            fechaSacrificioTxt =
                                fecha.HasValue
                                    ? fecha.Value.ToString("dd/MM/yyyy")
                                    : "",

                            encontrado =
                                fecha.HasValue,

                            mensaje =
                                fecha.HasValue
                                    ? ""
                                    : "No se encontró fecha de sacrificio para este lote."
                        };
                    })
                    .ToList();

                var tiempoMs =
                    (DateTime.UtcNow - inicio)
                    .TotalMilliseconds;

                return Ok(new
                {
                    ok = true,
                    source = "TRANSFER",
                    solicitud = id,
                    etapa = "SACRIFICIO_DIRECTO",
                    tiempoSegundos =
                        Math.Round(
                            tiempoMs / 1000d,
                            2
                        ),
                    totalLotes =
                        rows.Count,
                    encontrados =
                        rows.Count(x => x.encontrado),
                    rows
                });
            }
            catch (SqlException ex) when (ex.Number == -2)
            {
                return StatusCode(
                    504,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "SACRIFICIO_TIMEOUT",
                        solicitud = id,
                        msg =
                            "Lote, producción y caducidad ya están visibles, pero sacrificio excedió el tiempo permitido.",
                        sqlErrorNumber = ex.Number,
                        error = ex.Message,
                        inner = ex.InnerException?.Message
                    }
                );
            }
            catch (OperationCanceledException)
            {
                return StatusCode(
                    499,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "SACRIFICIO_CANCELADO",
                        solicitud = id,
                        msg =
                            "La consulta de sacrificio fue cancelada."
                    }
                );
            }
            catch (Exception ex)
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        source = "TRANSFER",
                        etapa = "SACRIFICIO_ERROR",
                        solicitud = id,
                        msg =
                            "No fue posible obtener la fecha de sacrificio.",
                        error =
                            ex.Message,
                        inner =
                            ex.InnerException?.Message,
                        errorBase =
                            ex.GetBaseException().Message
                    }
                );
            }
        }


        [HttpGet]
        public async Task<IActionResult> RomaneoTransferencia(
    DateTime? desde,
    DateTime? hasta,
    List<string> destinosSel,
    List<string> pedidosSel,
    List<string> tarimasSel,
    string? codigoEtiqueta
)
        {
            var hoy = DateTime.Today;
            var d1 = (desde ?? hoy).Date;
            var d2 = (hasta ?? hoy).Date;

            codigoEtiqueta = (codigoEtiqueta ?? "").Trim();

            var baseQ = _context.Set<RomaneoTransferenciasRowVM>()
                .FromSqlRaw("SELECT * FROM dbo.RomaneoTransferencias")
                .AsNoTracking();

            // Solo filtra por fecha si no hay código de etiqueta
            if (string.IsNullOrWhiteSpace(codigoEtiqueta))
            {
                baseQ = baseQ.Where(x => x.Fecha >= d1 && x.Fecha <= d2);
            }

            destinosSel = (destinosSel ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .ToList();

            pedidosSel = (pedidosSel ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .ToList();

            tarimasSel = (tarimasSel ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .ToList();

            var destinos = await baseQ
                .Select(x => x.Destino)
                .Where(x => x != null && x != "")
                .Distinct()
                .OrderBy(x => x)
                .ToListAsync();

            var qCombos = baseQ;

            if (destinosSel.Any())
                qCombos = qCombos.Where(x => destinosSel.Contains(x.Destino));

            var pedidos = await qCombos
                .Select(x => x.Pedido)
                .Where(x => x != null && x != "")
                .Distinct()
                .OrderByDescending(x => x)
                .ToListAsync();

            if (pedidosSel.Any())
                qCombos = qCombos.Where(x => pedidosSel.Contains(x.Pedido));

            var tarimas = await qCombos
                .Select(x => x.Tarima)
                .Where(x => x != null && x != "")
                .Distinct()
                .OrderBy(x => x)
                .ToListAsync();

            var q = qCombos;

            if (tarimasSel.Any())
                q = q.Where(x => tarimasSel.Contains(x.Tarima));

            var rows = await q
                .OrderBy(x => x.Fecha)
                .ThenBy(x => x.Pedido)
                .ThenBy(x => x.Tarima)
                .ThenBy(x => x.ProductoCodigo)
                .ToListAsync();

            var transferenciaIds = rows
                .Select(x => x.TransferenciaId)
                .Distinct()
                .ToList();

            var detalleEtiquetas = new List<TransferenciaScanEtiquetaDetalleVM>();

            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            if (!string.IsNullOrWhiteSpace(codigoEtiqueta))
            {
                // Buscar por código de etiqueta sin restricción de fecha
                detalleEtiquetas = (await conn.QueryAsync<TransferenciaScanEtiquetaDetalleVM>(@"
            SELECT
                TransferenciaId,
                Sku,
                CodigoEtiqueta,
                Kg,
                Fecha,
                Usuario,
                ISNULL(NULLIF(LTRIM(RTRIM(TarimaCodigo)), ''), 'Sin Tarima') AS TarimaCodigo
            FROM dbo.TransferenciaScanEtiqueta
            WHERE CodigoEtiqueta LIKE '%' + @codigo + '%'
            ORDER BY TransferenciaId, TarimaCodigo, Fecha
        ", new { codigo = codigoEtiqueta.Trim() })).ToList();

                // Obtener los TransferenciaIds que matchean
                var idsMatch = detalleEtiquetas
                    .Select(x => x.TransferenciaId)
                    .Distinct()
                    .ToList();

                if (idsMatch.Any())
                {
                    // Obtener solo los pares TransferenciaId+Tarima que tienen la etiqueta
                    var paresMatch = detalleEtiquetas
                        .Select(x => new {
                            x.TransferenciaId,
                            Tarima = string.IsNullOrWhiteSpace(x.TarimaCodigo) ? "Sin Tarima" : x.TarimaCodigo.Trim()
                        })
                        .Distinct()
                        .ToList();

                    var todasRows = await _context.Set<RomaneoTransferenciasRowVM>()
                        .FromSqlRaw("SELECT * FROM dbo.RomaneoTransferencias")
                        .AsNoTracking()
                        .Where(x => idsMatch.Contains(x.TransferenciaId))
                        .OrderBy(x => x.Fecha)
                        .ThenBy(x => x.Pedido)
                        .ThenBy(x => x.Tarima)
                        .ThenBy(x => x.ProductoCodigo)
                        .ToListAsync();

                    // Filtrar solo las rows cuya tarima tiene la etiqueta buscada
                    rows = todasRows
                        .Where(r => paresMatch.Any(m =>
                            m.TransferenciaId == r.TransferenciaId &&
                            string.Equals(
                                m.Tarima,
                                string.IsNullOrWhiteSpace(r.Tarima) ? "Sin Tarima" : r.Tarima.Trim(),
                                StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                }
                else
                {
                    rows = new List<RomaneoTransferenciasRowVM>();
                }

                // Recalcular combos en base al resultado filtrado
                destinos = rows
                    .Select(x => x.Destino)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                pedidos = rows
                    .Select(x => x.Pedido)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct()
                    .OrderByDescending(x => x)
                    .ToList();

                tarimas = rows
                    .Select(x => x.Tarima)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();
            }
            else if (transferenciaIds.Any())
            {
                detalleEtiquetas = (await conn.QueryAsync<TransferenciaScanEtiquetaDetalleVM>(@"
            SELECT
                TransferenciaId,
                Sku,
                CodigoEtiqueta,
                Kg,
                Fecha,
                Usuario,
                ISNULL(NULLIF(LTRIM(RTRIM(TarimaCodigo)), ''), 'Sin Tarima') AS TarimaCodigo
            FROM dbo.TransferenciaScanEtiqueta
            WHERE TransferenciaId IN @ids
            ORDER BY TransferenciaId, TarimaCodigo, Fecha
        ", new { ids = transferenciaIds })).ToList();
            }

            var vm = new RomaneoTransferenciasVM
            {
                Desde = d1,
                Hasta = d2,
                Destinos = destinos,
                Pedidos = pedidos,
                Tarimas = tarimas,
                DestinosSeleccionados = destinosSel,
                PedidosSeleccionados = pedidosSel,
                TarimasSeleccionadas = tarimasSel,
                CodigoEtiqueta = codigoEtiqueta ?? "",
                Rows = rows,
                DetalleEtiquetas = detalleEtiquetas
            };

            return View("RomaneoTransferencia", vm);
        }



        [HttpGet]
        public async Task<IActionResult> ExportCaducidadTransferencias(
            DateTime? desde,
            DateTime? hasta,
            List<string> destinosSel,
            List<string> pedidosSel,
            List<string> tarimasSel,
            CancellationToken ct)
        {
            try
            {
                var fDesde = (desde ?? DateTime.Today).Date;
                var fHasta = (hasta ?? DateTime.Today).Date;

                // =========================================================
                // 1) RESOLVER PEDIDOS A EXPORTAR
                // =========================================================
                List<string> pedidosAExportar;

                if (pedidosSel != null && pedidosSel.Count > 0)
                {
                    pedidosAExportar = pedidosSel
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                else
                {
                    const string sqlPedidos = @"
SET NOCOUNT ON;

SELECT DISTINCT
    Pedido = CONVERT(varchar(30), a.Pedido)

FROM dbo.RomaneoTransferencias a

WHERE
    CONVERT(date, a.Fecha) >= @Desde
    AND CONVERT(date, a.Fecha) <= @Hasta

    AND (
        @DestCount = 0
        OR a.Destino IN @Destinos
    )

    AND (
        @TarCount = 0
        OR a.Tarima IN @Tarimas
    )

ORDER BY Pedido;
";

                    var conn0 = _context.Database.GetDbConnection();

                    if (conn0.State != ConnectionState.Open)
                        await conn0.OpenAsync(ct);

                    pedidosAExportar = (
                        await conn0.QueryAsync<string>(
                            new CommandDefinition(
                                sqlPedidos,
                                new
                                {
                                    Desde = fDesde,
                                    Hasta = fHasta,
                                    DestCount = destinosSel?.Count ?? 0,
                                    TarCount = tarimasSel?.Count ?? 0,
                                    Destinos = destinosSel ?? new List<string>(),
                                    Tarimas = tarimasSel ?? new List<string>()
                                },
                                cancellationToken: ct,
                                commandTimeout: 60
                            )
                        )
                    )
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                }

                if (pedidosAExportar.Count == 0)
                {
                    return BadRequest(
                        "No hay pedidos para exportar con esos filtros."
                    );
                }

                // =========================================================
                // CONEXIONES DIRECTAS
                // =========================================================
                var csTif =
                    _cfg.GetConnectionString("CadenaMeatTIF");

                var csP1 =
                    _cfg.GetConnectionString("CadenaMeatP1");

                if (string.IsNullOrWhiteSpace(csTif))
                {
                    return StatusCode(
                        500,
                        "No está configurada la conexión CadenaMeatTIF."
                    );
                }

                if (string.IsNullOrWhiteSpace(csP1))
                {
                    return StatusCode(
                        500,
                        "No está configurada la conexión CadenaMeatP1."
                    );
                }

                // =========================================================
                // HELPERS LOCALES OPTIMIZADOS
                // =========================================================

                async Task<
                    Dictionary<
                        string,
                        (int ProduccionId, int EtiquetacionId)
                    >
                > BuscarLogsAsync(
                    string connectionString,
                    IEnumerable<string> etiquetas)
                {
                    var resultado =
                        new Dictionary<
                            string,
                            (int ProduccionId, int EtiquetacionId)
                        >(StringComparer.OrdinalIgnoreCase);

                    var lista = etiquetas
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (lista.Count == 0)
                        return resultado;

                    await using var cn =
                        new SqlConnection(connectionString);

                    await cn.OpenAsync(ct);

                    const int tamanoLote = 1500;

                    for (
                        int i = 0;
                        i < lista.Count;
                        i += tamanoLote
                    )
                    {
                        ct.ThrowIfCancellationRequested();

                        var bloque = lista
                            .Skip(i)
                            .Take(tamanoLote)
                            .ToArray();

                        const string sql = @"
SET NOCOUNT ON;

;WITH X AS
(
    SELECT
        pel.CodigoEtiqueta,
        pel.ProduccionId,
        pel.EtiquetacionId,

        rn =
            ROW_NUMBER() OVER
            (
                PARTITION BY pel.CodigoEtiqueta
                ORDER BY pel.FechaHoraEvento DESC
            )

    FROM dbo.ProduccionEtiquetacionLog pel

    WHERE
        pel.CodigoEtiqueta IN @Codigos
)

SELECT
    CodigoEtiqueta,
    ProduccionId,
    EtiquetacionId

FROM X

WHERE rn = 1;
";

                        var filas = (
                            await cn.QueryAsync(
                                new CommandDefinition(
                                    sql,
                                    new
                                    {
                                        Codigos = bloque
                                    },
                                    cancellationToken: ct,
                                    commandTimeout: 90
                                )
                            )
                        ).ToList();

                        foreach (var x in filas)
                        {
                            var codigo =
                                (
                                    Convert.ToString(
                                        (object)x.CodigoEtiqueta
                                    )
                                    ?? string.Empty
                                ).Trim();

                            if (
                                string.IsNullOrWhiteSpace(
                                    codigo
                                )
                            )
                            {
                                continue;
                            }

                            int produccionId =
                                x.ProduccionId == null
                                    ? 0
                                    : Convert.ToInt32(
                                        x.ProduccionId
                                    );

                            int etiquetacionId =
                                x.EtiquetacionId == null
                                    ? 0
                                    : Convert.ToInt32(
                                        x.EtiquetacionId
                                    );

                            resultado[codigo] =
                                (
                                    produccionId,
                                    etiquetacionId
                                );
                        }
                    }

                    return resultado;
                }


                async Task<
                    Dictionary<
                        int,
                        (
                            DateTime? FechaProduccion,
                            decimal? PesoKg,
                            int? LoteId,
                            string Lote
                        )
                    >
                > BuscarProduccionAsync(
                    string connectionString,
                    IEnumerable<int> producciones)
                {
                    var resultado =
                        new Dictionary<
                            int,
                            (
                                DateTime? FechaProduccion,
                                decimal? PesoKg,
                                int? LoteId,
                                string Lote
                            )
                        >();

                    var ids = producciones
                        .Where(x => x > 0)
                        .Distinct()
                        .ToList();

                    if (ids.Count == 0)
                        return resultado;

                    await using var cn =
                        new SqlConnection(connectionString);

                    await cn.OpenAsync(ct);

                    const int tamanoLote = 1500;

                    for (
                        int i = 0;
                        i < ids.Count;
                        i += tamanoLote
                    )
                    {
                        ct.ThrowIfCancellationRequested();

                        var bloque = ids
                            .Skip(i)
                            .Take(tamanoLote)
                            .ToArray();

                        const string sql = @"
SET NOCOUNT ON;

SELECT
    p.ProduccionId,

    FechaProduccion =
        CONVERT(
            date,
            p.FechaProduccion
        ),

    PesoKg =
        CAST(
            p.PesoNeto
            AS decimal(18,4)
        ),

    p.LoteId,

    Lote =
        LTRIM(
            RTRIM(
                CONVERT(
                    nvarchar(200),
                    l.Nombre
                )
            )
        )

FROM dbo.Produccion p

LEFT JOIN dbo.Lote l
    ON l.LoteId = p.LoteId

WHERE
    p.ProduccionId IN @Ids;
";

                        var filas = (
                            await cn.QueryAsync(
                                new CommandDefinition(
                                    sql,
                                    new
                                    {
                                        Ids = bloque
                                    },
                                    cancellationToken: ct,
                                    commandTimeout: 60
                                )
                            )
                        ).ToList();

                        foreach (var x in filas)
                        {
                            int produccionId =
                                Convert.ToInt32(
                                    x.ProduccionId
                                );

                            DateTime? fechaProduccion =
                                null;

                            if (x.FechaProduccion != null)
                            {
                                fechaProduccion =
                                    Convert.ToDateTime(
                                        x.FechaProduccion
                                    );
                            }

                            decimal? pesoKg = null;

                            if (x.PesoKg != null)
                            {
                                pesoKg =
                                    Convert.ToDecimal(
                                        x.PesoKg
                                    );
                            }

                            int? loteId = null;

                            if (x.LoteId != null)
                            {
                                loteId =
                                    Convert.ToInt32(
                                        x.LoteId
                                    );
                            }

                            string lote =
                                (
                                    Convert.ToString(
                                        x.Lote
                                    )
                                    ?? string.Empty
                                ).Trim();

                            resultado[produccionId] =
                                (
                                    fechaProduccion,
                                    pesoKg,
                                    loteId,
                                    lote
                                );
                        }
                    }

                    return resultado;
                }


                async Task<Dictionary<int, int>>
                    BuscarVidaUtilAsync(
                        string connectionString,
                        string baseCommerciaNet,
                        IEnumerable<int> etiquetaciones)
                {
                    var resultado =
                        new Dictionary<int, int>();

                    var ids = etiquetaciones
                        .Where(x => x > 0)
                        .Distinct()
                        .ToList();

                    if (ids.Count == 0)
                        return resultado;

                    await using var cn =
                        new SqlConnection(connectionString);

                    await cn.OpenAsync(ct);

                    const int tamanoLote = 1500;

                    for (
                        int i = 0;
                        i < ids.Count;
                        i += tamanoLote
                    )
                    {
                        ct.ThrowIfCancellationRequested();

                        var bloque = ids
                            .Skip(i)
                            .Take(tamanoLote)
                            .ToArray();

                        var sql = $@"
SET NOCOUNT ON;

SELECT
    ColectorId,

    DiasVida =
        TRY_CONVERT(
            int,
            Interface
        )

FROM [{baseCommerciaNet}].dbo.colector

WHERE
    ColectorId IN @Ids

    AND SistemaId = 'ETI';
";

                        var filas = (
                            await cn.QueryAsync(
                                new CommandDefinition(
                                    sql,
                                    new
                                    {
                                        Ids = bloque
                                    },
                                    cancellationToken: ct,
                                    commandTimeout: 60
                                )
                            )
                        ).ToList();

                        foreach (var x in filas)
                        {
                            int colectorId =
                                Convert.ToInt32(
                                    x.ColectorId
                                );

                            int diasVida =
                                x.DiasVida == null
                                    ? 0
                                    : Convert.ToInt32(
                                        x.DiasVida
                                    );

                            resultado[colectorId] =
                                diasVida;
                        }
                    }

                    return resultado;
                }


                async Task<
                    Dictionary<string, DateTime?>
                > BuscarSacrificioAsync(
                    IEnumerable<string> lotes)
                {
                    var resultado =
                        new Dictionary<
                            string,
                            DateTime?
                        >(
                            StringComparer.OrdinalIgnoreCase
                        );

                    var lista = lotes
                        .Where(x =>
                            !string.IsNullOrWhiteSpace(x)
                            && !x.Equals(
                                "SIN LOTE",
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        .Select(x => x.Trim())
                        .Distinct(
                            StringComparer.OrdinalIgnoreCase
                        )
                        .ToList();

                    if (lista.Count == 0)
                        return resultado;

                    await using var cn =
                        new SqlConnection(csTif);

                    await cn.OpenAsync(ct);

                    const string sql = @"
SET NOCOUNT ON;

;WITH Lotes AS
(
    SELECT
        l.LoteId,

        Lote =
            LTRIM(
                RTRIM(
                    CONVERT(
                        nvarchar(200),
                        l.Nombre
                    )
                )
            )

    FROM dbo.Lote l

    WHERE
        l.Nombre IN @Lotes
)

SELECT
    l.Lote,

    FechaSacrificio =
        MAX(
            TRY_CONVERT(
                date,
                sr.Referencia,
                103
            )
        )

FROM Lotes l

LEFT JOIN dbo.SolicitudReferencia sr
    ON sr.solicitudProduccionid =
       l.LoteId

   AND sr.tiporeferenciaId = 47

GROUP BY
    l.Lote;
";

                    var filas = (
                        await cn.QueryAsync(
                            new CommandDefinition(
                                sql,
                                new
                                {
                                    Lotes = lista
                                },
                                cancellationToken: ct,
                                commandTimeout: 60
                            )
                        )
                    ).ToList();

                    foreach (var x in filas)
                    {
                        var lote =
                            (
                                Convert.ToString(
                                    x.Lote
                                )
                                ?? string.Empty
                            ).Trim();

                        DateTime? fecha = null;

                        if (
                            x.FechaSacrificio != null
                        )
                        {
                            fecha =
                                Convert.ToDateTime(
                                    x.FechaSacrificio
                                );
                        }

                        if (
                            !string.IsNullOrWhiteSpace(
                                lote
                            )
                        )
                        {
                            resultado[lote] = fecha;
                        }
                    }

                    return resultado;
                }


                async Task<
                    List<
                        (
                            string Sku,
                            string Producto,
                            string Lote,
                            DateTime? FechaSacrificio,
                            DateTime? FechaProduccion,
                            DateTime? FechaCaducidad,
                            int Cajas,
                            decimal Kg
                        )
                    >
                > ObtenerPedidoOptimizadoAsync(
                    string pedido)
                {
                    // -----------------------------------------------------
                    // A) BASE DE ETIQUETAS DEL PEDIDO
                    // -----------------------------------------------------
                    const string sqlBase = @"
SET NOCOUNT ON;

SELECT
    CodigoEtiqueta =
        LTRIM(
            RTRIM(
                CONVERT(
                    nvarchar(200),
                    c.CodigoEtiqueta
                )
            )
        ),

    Sku =
        LTRIM(
            RTRIM(
                CONVERT(
                    nvarchar(50),
                    c.Sku
                )
            )
        ),

    Producto =
        COALESCE(
            NULLIF(
                LTRIM(
                    RTRIM(
                        CONVERT(
                            nvarchar(200),
                            aSap.ProductoNombre
                        )
                    )
                ),
                N''
            ),

            LTRIM(
                RTRIM(
                    CONVERT(
                        nvarchar(50),
                        c.Sku
                    )
                )
            )
        ),

    Kg =
        CAST(
            COALESCE(
                c.Kg,
                0
            )
            AS decimal(18,4)
        )

FROM dbo.PedidosTransferencia t

INNER JOIN dbo.TransferenciaScanEtiqueta c
    ON c.TransferenciaId =
       t.TransferenciaId

OUTER APPLY
(
    SELECT TOP (1)
        a.ProductoNombre

    FROM dbo.ArticuloSap a

    WHERE
        a.ProductoCodigo =
        c.Sku
) aSap

WHERE
    t.Consecutivo = @Pedido

    AND NULLIF(
        LTRIM(
            RTRIM(
                CONVERT(
                    nvarchar(200),
                    c.CodigoEtiqueta
                )
            )
        ),
        N''
    ) IS NOT NULL;
";

                    var connLocal =
                        _context.Database.GetDbConnection();

                    if (
                        connLocal.State
                        != ConnectionState.Open
                    )
                    {
                        await connLocal.OpenAsync(ct);
                    }

                    var baseRows = (
                        await connLocal.QueryAsync(
                            new CommandDefinition(
                                sqlBase,
                                new
                                {
                                    Pedido = pedido
                                },
                                cancellationToken: ct,
                                commandTimeout: 30
                            )
                        )
                    ).ToList();

                    if (baseRows.Count == 0)
                    {
                        return new List<
                            (
                                string Sku,
                                string Producto,
                                string Lote,
                                DateTime? FechaSacrificio,
                                DateTime? FechaProduccion,
                                DateTime? FechaCaducidad,
                                int Cajas,
                                decimal Kg
                            )
                        >();
                    }

                    var codigos = baseRows
                        .Select(
                            x =>
                                Convert.ToString(
                                    (object)x.CodigoEtiqueta
                                )
                                ?? string.Empty
                        )
                        .Select(x => x.Trim())
                        .Where(
                            x =>
                                !string.IsNullOrWhiteSpace(
                                    x
                                )
                        )
                        .Distinct(
                            StringComparer.OrdinalIgnoreCase
                        )
                        .ToList();

                    // -----------------------------------------------------
                    // B) LOGS TIF / P1 EN BLOQUE
                    // -----------------------------------------------------
                    var logsTif =
                        await BuscarLogsAsync(
                            csTif,
                            codigos
                        );

                    var faltantesP1 = codigos
                        .Where(
                            x =>
                                !logsTif.ContainsKey(
                                    x
                                )
                        )
                        .ToList();

                    var logsP1 =
                        await BuscarLogsAsync(
                            csP1,
                            faltantesP1
                        );

                    // -----------------------------------------------------
                    // C) PRODUCCION / LOTE
                    // -----------------------------------------------------
                    var prodTif =
                        await BuscarProduccionAsync(
                            csTif,
                            logsTif.Values
                                .Select(
                                    x =>
                                        x.ProduccionId
                                )
                        );

                    var prodP1 =
                        await BuscarProduccionAsync(
                            csP1,
                            logsP1.Values
                                .Select(
                                    x =>
                                        x.ProduccionId
                                )
                        );

                    // -----------------------------------------------------
                    // D) VIDA ÚTIL
                    // -----------------------------------------------------
                    var vidaTif =
                        await BuscarVidaUtilAsync(
                            csTif,
                            "tif_CommerciaNet",
                            logsTif.Values
                                .Select(
                                    x =>
                                        x.EtiquetacionId
                                )
                        );

                    var vidaP1 =
                        await BuscarVidaUtilAsync(
                            csP1,
                            "CommerciaNet",
                            logsP1.Values
                                .Select(
                                    x =>
                                        x.EtiquetacionId
                                )
                        );

                    // -----------------------------------------------------
                    // E) DETALLE POR ETIQUETA
                    // -----------------------------------------------------
                    var detalle = new List<
                        (
                            string Sku,
                            string Producto,
                            string Lote,
                            DateTime? FechaProduccion,
                            DateTime? FechaCaducidad,
                            decimal Kg
                        )
                    >();

                    foreach (var b in baseRows)
                    {
                        ct.ThrowIfCancellationRequested();

                        string codigo =
                            (
                                Convert.ToString(
                                    (object)b.CodigoEtiqueta
                                )
                                ?? string.Empty
                            ).Trim();

                        string sku =
                            (
                                Convert.ToString(
                                    (object)b.Sku
                                )
                                ?? string.Empty
                            ).Trim();

                        string producto =
                            (
                                Convert.ToString(
                                    (object)b.Producto
                                )
                                ?? string.Empty
                            ).Trim();

                        decimal kgBase =
                            b.Kg == null
                                ? 0m
                                : Convert.ToDecimal(
                                    b.Kg
                                );

                        string lote = "SIN LOTE";

                        DateTime? fechaProduccion =
                            null;

                        DateTime? fechaCaducidad =
                            null;

                        decimal kg =
                            kgBase;

                        if (
                            logsTif.TryGetValue(
                                codigo,
                                out var logTif
                            )
                        )
                        {
                            if (
                                prodTif.TryGetValue(
                                    logTif.ProduccionId,
                                    out var prod
                                )
                            )
                            {
                                lote =
                                    string.IsNullOrWhiteSpace(
                                        prod.Lote
                                    )
                                        ? "SIN LOTE"
                                        : prod.Lote;

                                fechaProduccion =
                                    prod.FechaProduccion;

                                kg =
                                    prod.PesoKg
                                    ?? kgBase;
                            }

                            vidaTif.TryGetValue(
                                logTif.EtiquetacionId,
                                out var diasVida
                            );

                            if (
                                fechaProduccion.HasValue
                            )
                            {
                                fechaCaducidad =
                                    fechaProduccion.Value
                                        .AddDays(
                                            diasVida
                                        );
                            }
                        }
                        else if (
                            logsP1.TryGetValue(
                                codigo,
                                out var logP1
                            )
                        )
                        {
                            if (
                                prodP1.TryGetValue(
                                    logP1.ProduccionId,
                                    out var prod
                                )
                            )
                            {
                                lote =
                                    string.IsNullOrWhiteSpace(
                                        prod.Lote
                                    )
                                        ? "SIN LOTE"
                                        : prod.Lote;

                                fechaProduccion =
                                    prod.FechaProduccion;

                                kg =
                                    prod.PesoKg
                                    ?? kgBase;
                            }

                            vidaP1.TryGetValue(
                                logP1.EtiquetacionId,
                                out var diasVida
                            );

                            if (
                                fechaProduccion.HasValue
                            )
                            {
                                fechaCaducidad =
                                    fechaProduccion.Value
                                        .AddDays(
                                            diasVida
                                        );
                            }
                        }

                        detalle.Add(
                            (
                                sku,
                                producto,
                                lote,
                                fechaProduccion,
                                fechaCaducidad,
                                kg
                            )
                        );
                    }

                    // -----------------------------------------------------
                    // F) SACRIFICIO SÓLO POR LOTES ÚNICOS
                    // -----------------------------------------------------
                    var sacrificios =
                        await BuscarSacrificioAsync(
                            detalle
                                .Select(
                                    x =>
                                        x.Lote
                                )
                        );

                    // -----------------------------------------------------
                    // G) AGRUPAR PARA EXCEL
                    // -----------------------------------------------------
                    return detalle
                        .GroupBy(
                            x => new
                            {
                                x.Sku,
                                x.Producto,
                                x.Lote,
                                x.FechaProduccion,
                                x.FechaCaducidad
                            }
                        )
                        .OrderBy(
                            g =>
                                g.Key.Sku
                        )
                        .ThenBy(
                            g =>
                                g.Key.Lote
                        )
                        .Select(
                            g =>
                            {
                                sacrificios.TryGetValue(
                                    g.Key.Lote,
                                    out var fechaSacrificio
                                );

                                return
                                (
                                    Sku:
                                        g.Key.Sku,

                                    Producto:
                                        g.Key.Producto,

                                    Lote:
                                        g.Key.Lote,

                                    FechaSacrificio:
                                        fechaSacrificio,

                                    FechaProduccion:
                                        g.Key.FechaProduccion,

                                    FechaCaducidad:
                                        g.Key.FechaCaducidad,

                                    Cajas:
                                        g.Count(),

                                    Kg:
                                        Math.Round(
                                            g.Sum(
                                                x =>
                                                    x.Kg
                                            ),
                                            3
                                        )
                                );
                            }
                        )
                        .ToList();
                }


                // =========================================================
                // 2) GENERAR EXCEL
                // =========================================================
                using var wb =
                    new XLWorkbook();

                var ws =
                    wb.Worksheets.Add(
                        "AvisoMovilizacion"
                    );

                ws.Cell(1, 1).Value = "pedido";
                ws.Cell(1, 2).Value = "sku";
                ws.Cell(1, 3).Value = "producto";
                ws.Cell(1, 4).Value = "lote";
                ws.Cell(1, 5).Value = "fecha sacrificio";
                ws.Cell(1, 6).Value = "fecha produccion";
                ws.Cell(1, 7).Value = "fecha caducidad";
                ws.Cell(1, 8).Value = "Cuenta de etiqueta";
                ws.Cell(1, 9).Value = "Suma de kg";

                ws.Range(
                    1,
                    1,
                    1,
                    9
                ).Style.Font.Bold = true;

                var row = 2;

                foreach (
                    var pedido
                    in pedidosAExportar
                )
                {
                    ct.ThrowIfCancellationRequested();

                    var data =
                        await ObtenerPedidoOptimizadoAsync(
                            pedido
                        );

                    foreach (var r in data)
                    {
                        ws.Cell(row, 1).Value =
                            pedido;

                        ws.Cell(row, 2).Value =
                            r.Sku;

                        ws.Cell(row, 3).Value =
                            r.Producto;

                        ws.Cell(row, 4).Value =
                            r.Lote;

                        ws.Cell(row, 5).Value =
                            r.FechaSacrificio.HasValue
                                ? r.FechaSacrificio.Value
                                : "";

                        ws.Cell(row, 6).Value =
                            r.FechaProduccion.HasValue
                                ? r.FechaProduccion.Value
                                : "";

                        ws.Cell(row, 7).Value =
                            r.FechaCaducidad.HasValue
                                ? r.FechaCaducidad.Value
                                : "";

                        ws.Cell(row, 8).Value =
                            r.Cajas;

                        ws.Cell(row, 9).Value =
                            r.Kg;

                        row++;
                    }
                }

                if (row == 2)
                {
                    return BadRequest(
                        "No se encontraron partidas para generar el archivo."
                    );
                }

                // Formato de fechas.
                ws.Column(5).Style.DateFormat.Format =
                    "dd/MM/yyyy";

                ws.Column(6).Style.DateFormat.Format =
                    "dd/MM/yyyy";

                ws.Column(7).Style.DateFormat.Format =
                    "dd/MM/yyyy";

                ws.Column(9).Style.NumberFormat.Format =
                    "#,##0.000";

                ws.SheetView.FreezeRows(1);

                ws.RangeUsed()
                    .SetAutoFilter();

                ws.Columns()
                    .AdjustToContents();

                using var ms =
                    new MemoryStream();

                wb.SaveAs(ms);

                var fileName =
                    $"AvisoMovilizacion_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";

                return File(
                    ms.ToArray(),
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    fileName
                );
            }
            catch (OperationCanceledException)
            {
                return StatusCode(
                    499,
                    "La generación del Excel fue cancelada."
                );
            }
            catch (SqlException ex)
            {
                return StatusCode(
                    500,
                    $"Error SQL al generar el Excel. Número {ex.Number}: {ex.Message}"
                );
            }
            catch (Exception ex)
            {
                return StatusCode(
                    500,
                    "No se pudo generar el Excel: "
                    + ex.GetBaseException().Message
                );
            }
        }


        public record CancelarTransferenciaReq(int Id);

        [HttpPost("Transferencias/CancelarTransferencia")]
        public async Task<IActionResult> CancelarTransferencia(
            [FromBody] CancelarTransferenciaReq req,
            CancellationToken ct = default)
        {
            if (req == null || req.Id <= 0)
                return BadRequest(new { ok = false, msg = "Id inválido." });

            await using var tx =
                await _context.Database
                    .BeginTransactionAsync(ct);

            try
            {
                var tr =
                    await _context.Transferencias
                        .FirstOrDefaultAsync(
                            x => x.Id == req.Id,
                            ct
                        );

                if (tr == null)
                {
                    await tx.RollbackAsync(ct);

                    return NotFound(new
                    {
                        ok = false,
                        msg = "Transferencia no encontrada."
                    });
                }

                tr.Estatus = 0;

                await _context.SaveChangesAsync(ct);

                await LiberarCapacidadLogisticaTransferenciaAsync(
                    tr.Id,
                    ct
                );

                await tx.CommitAsync(ct);

                return Ok(new
                {
                    ok = true,
                    msg =
                        $"La transferencia {tr.Consecutivo ?? tr.Id.ToString()} " +
                        "fue cancelada correctamente. " +
                        "La capacidad del transporte fue liberada."
                });
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);

                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        msg = "No se pudo cancelar la transferencia.",
                        error = ex.GetBaseException().Message
                    }
                );
            }
        }


        private async Task<List<string>> BuscarEtiquetasActivasEnDb(string cs, IEnumerable<string> etiquetas)
        {
            var etqs = (etiquetas ?? Enumerable.Empty<string>())
                .Select(x => (x ?? "").Trim().ToUpper())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList();

            if (etqs.Count == 0 || string.IsNullOrWhiteSpace(cs))
                return new List<string>();

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();

            var found = (await cn.QueryAsync<string>(@"
        SELECT DISTINCT UPPER(LTRIM(RTRIM(P.CodigoEtiqueta)))
        FROM dbo.Produccion P
        WHERE UPPER(LTRIM(RTRIM(P.CodigoEtiqueta))) IN @etiquetas
          AND P.Estatus = 1;",
                new { etiquetas = etqs }))
                .ToList();

            return found;
        }


        [HttpGet]
        public async Task<IActionResult> EstadoImpresionRomaneo(int id)
        {
            var conn = _context.Database.GetDbConnection();

            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync();

            var resultado = await conn.QueryFirstOrDefaultAsync(@"
        SELECT
            T.Id,
            T.Consecutivo,
            T.Estatus,
            J.JobId,
            J.Estado AS EstadoJob,
            ISNULL(J.TotalEtiquetas, 0) AS TotalEtiquetas,
            ISNULL(J.Procesadas, 0) AS Procesadas,
            ISNULL(J.Fallidas, 0) AS Fallidas,
            ISNULL(D.TotalDetalles, 0) AS TotalDetalles,
            ISNULL(D.DetallesError, 0) AS DetallesError

        FROM dbo.Transferencias T

        OUTER APPLY
        (
            SELECT TOP (1)
                SJ.JobId,
                SJ.Estado,
                SJ.TotalEtiquetas,
                SJ.Procesadas,
                SJ.Fallidas
            FROM dbo.TransferenciaSyncJob SJ
            WHERE SJ.TransferenciaId = T.Id
            ORDER BY SJ.JobId DESC
        ) J

        OUTER APPLY
        (
            SELECT
                COUNT(*) AS TotalDetalles,
                SUM(
                    CASE
                        WHEN SD.Estado IN ('Error', 'ErrorParcial')
                            THEN 1
                        ELSE 0
                    END
                ) AS DetallesError
            FROM dbo.TransferenciaSyncDetalle SD
            WHERE SD.JobId = J.JobId
        ) D

        WHERE T.Id = @Id;",
                new { Id = id },
                commandTimeout: 15);

            if (resultado == null)
                return NotFound();

            int estatus = Convert.ToInt32(resultado.Estatus);

            string estadoJob =
                Convert.ToString(resultado.EstadoJob) ?? "";

            int totalEtiquetas =
                Convert.ToInt32(resultado.TotalEtiquetas);

            int totalDetalles =
                Convert.ToInt32(resultado.TotalDetalles);

            int procesadas =
                Convert.ToInt32(resultado.Procesadas);

            int fallidas =
                Convert.ToInt32(resultado.Fallidas);

            int detallesError =
                Convert.ToInt32(resultado.DetallesError);

            // Validar que realmente se haya registrado el envío.

            bool tieneJobValido =
                resultado.JobId != null &&
                totalEtiquetas > 0 &&
                totalDetalles == totalEtiquetas &&
                fallidas == 0 &&
                detallesError == 0;

            // No esperar a que el worker termine.

            bool enviadaASincronizacion =
                estatus == 4 &&
                tieneJobValido &&
                (
                    estadoJob == "Pendiente" ||
                    estadoJob == "EnProceso" ||
                    estadoJob == "Completado"
                );

            bool surtida = estatus == 5;

            bool permitido =
                surtida || enviadaASincronizacion;

            return Json(new
            {
                header = new
                {
                    id = id,
                    consecutivo = Convert.ToString(
                        resultado.Consecutivo),

                    estatus,
                    permitido,

                    sincronizando =
                        enviadaASincronizacion &&
                        estadoJob != "Completado",

                    estadoJob,
                    totalEtiquetas,
                    procesadas,
                    fallidas
                }
            });
        }

        private async Task<List<string>> CopiarEtiquetasTifAP1Async(string csTif, string csP1, IEnumerable<string> etiquetas)
        {
            var etqs = (etiquetas ?? Enumerable.Empty<string>())
                .Select(x => (x ?? "").Trim().ToUpper())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList();

            if (etqs.Count == 0) return new List<string>();

            const int CMD = 180;

            static int? ToIntN(object? v) =>
                v == null || v is DBNull ? null : Convert.ToInt32(v);

            static decimal? ToDecN(object? v) =>
                v == null || v is DBNull ? null : Convert.ToDecimal(v);

            static DateTime? ToDateN(object? v) =>
                v == null || v is DBNull ? null : Convert.ToDateTime(v);

            static bool? ToBoolN(object? v) =>
                v == null || v is DBNull ? null : Convert.ToBoolean(v);

            static string? ToStr(object? v) =>
                v == null || v is DBNull ? null : Convert.ToString(v);

            var copiadas = new List<string>();

            await using var cnTif = new SqlConnection(csTif);
            await using var cnP1 = new SqlConnection(csP1);

            await cnTif.OpenAsync();
            await cnP1.OpenAsync();

            await using var tx = await cnP1.BeginTransactionAsync();

            try
            {
                foreach (var etq in etqs)
                {
                    // =========================
                    // 1) Producción origen en TIF
                    // =========================
                    var p = await cnTif.QueryFirstOrDefaultAsync(@"
                SELECT
                    ProduccionId,
                    LoteId,
                    CodigoEtiqueta,
                    CantidadImpresiones,
                    Consecutivo,
                    Articulo,
                    Unidades,
                    CalidadId,
                    TipoEtiquetaId,
                    Almacen,
                    Estatus,
                    PesoNeto,
                    UltimoProcesoId,
                    FechaProduccion,
                    FechaInventario,
                    FechaHora,
                    FechaHoraServer
                FROM dbo.Produccion
                WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @etq
                  AND Estatus = 1;",
                        new { etq },
                        commandTimeout: CMD);

                    if (p == null)
                        continue;

                    var codigoEtiqueta = ToStr(p.CodigoEtiqueta)?.Trim().ToUpper();
                    if (string.IsNullOrWhiteSpace(codigoEtiqueta))
                        continue;

                    // Si ya existe en P1, no lo volvemos a copiar
                    var existeP1 = await cnP1.ExecuteScalarAsync<int>(@"
                SELECT COUNT(1)
                FROM dbo.Produccion
                WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @etq;",
                        new { etq = codigoEtiqueta },
                        transaction: tx,
                        commandTimeout: CMD);

                    if (existeP1 > 0)
                        continue;

                    var tifProduccionId = ToIntN(p.ProduccionId);
                    var tifLoteId = ToIntN(p.LoteId);

                    if (!tifProduccionId.HasValue || !tifLoteId.HasValue)
                        continue;

                    // =========================
                    // 2) SolicitudProduccion en TIF
                    //    En tu modelo real:
                    //    Lote.LoteId -> SolicitudProduccion.SolicitudProduccionId
                    // =========================
                    var sp = await cnTif.QueryFirstOrDefaultAsync(@"
                SELECT
                    SolicitudProduccionId,
                    Articulo,
                    Cantidad,
                    ProcesoId,
                    EstatusId,
                    FechaProduccion,
                    FechaProgramada,
                    FechaHora,
                    FechaHoraServer,
                    TipoSolicitudProduccionId
                FROM dbo.SolicitudProduccion
                WHERE SolicitudProduccionId = @SolicitudProduccionId;",
                        new { SolicitudProduccionId = tifLoteId.Value },
                        commandTimeout: CMD);

                    if (sp == null)
                        throw new Exception($"No existe SolicitudProduccion {tifLoteId.Value} en TIF para la etiqueta {codigoEtiqueta}.");

                    var existeSpP1 = await cnP1.ExecuteScalarAsync<int>(@"
                SELECT COUNT(1)
                FROM dbo.SolicitudProduccion
                WHERE SolicitudProduccionId = @SolicitudProduccionId;",
                        new { SolicitudProduccionId = tifLoteId.Value },
                        transaction: tx,
                        commandTimeout: CMD);

                    if (existeSpP1 == 0)
                    {
                        await cnP1.ExecuteAsync(
                            "SET IDENTITY_INSERT dbo.SolicitudProduccion ON;",
                            transaction: tx,
                            commandTimeout: CMD);

                        await cnP1.ExecuteAsync(@"
                    INSERT INTO dbo.SolicitudProduccion
                    (
                        SolicitudProduccionId,
                        Articulo,
                        Cantidad,
                        ProcesoId,
                        EstatusId,
                        FechaProduccion,
                        FechaProgramada,
                        FechaHora,
                        FechaHoraServer,
                        TipoSolicitudProduccionId
                    )
                    VALUES
                    (
                        @SolicitudProduccionId,
                        @Articulo,
                        @Cantidad,
                        @ProcesoId,
                        @EstatusId,
                        @FechaProduccion,
                        @FechaProgramada,
                        @FechaHora,
                        @FechaHoraServer,
                        @TipoSolicitudProduccionId
                    );",
                            new
                            {
                                SolicitudProduccionId = ToIntN(sp.SolicitudProduccionId),
                                Articulo = ToStr(sp.Articulo),
                                Cantidad = ToIntN(sp.Cantidad),
                                ProcesoId = ToIntN(sp.ProcesoId),
                                EstatusId = ToIntN(sp.EstatusId),
                                FechaProduccion = ToDateN(sp.FechaProduccion),
                                FechaProgramada = ToDateN(sp.FechaProgramada),
                                FechaHora = ToDateN(sp.FechaHora),
                                FechaHoraServer = ToDateN(sp.FechaHoraServer),
                                TipoSolicitudProduccionId = ToIntN(sp.TipoSolicitudProduccionId)
                            },
                            transaction: tx,
                            commandTimeout: CMD);

                        await cnP1.ExecuteAsync(
                            "SET IDENTITY_INSERT dbo.SolicitudProduccion OFF;",
                            transaction: tx,
                            commandTimeout: CMD);
                    }

                    // =========================
                    // 3) Lote en TIF
                    //    LoteId NO es identity y debe coincidir con SolicitudProduccionId
                    // =========================
                    var lote = await cnTif.QueryFirstOrDefaultAsync(@"
                SELECT
                    LoteId,
                    Nombre,
                    PesoTotal,
                    Unidad,
                    Maquila,
                    TipoLoteId,
                    EstatusId,
                    FechaProduccion,
                    FechaHora,
                    FechaHoraServer
                FROM dbo.Lote
                WHERE LoteId = @LoteId;",
                        new { LoteId = tifLoteId.Value },
                        commandTimeout: CMD);

                    if (lote == null)
                        throw new Exception($"No existe Lote {tifLoteId.Value} en TIF para la etiqueta {codigoEtiqueta}.");

                    var existeLoteP1 = await cnP1.ExecuteScalarAsync<int>(@"
                SELECT COUNT(1)
                FROM dbo.Lote
                WHERE LoteId = @LoteId;",
                        new { LoteId = tifLoteId.Value },
                        transaction: tx,
                        commandTimeout: CMD);

                    if (existeLoteP1 == 0)
                    {
                        await cnP1.ExecuteAsync(@"
                    INSERT INTO dbo.Lote
                    (
                        LoteId,
                        Nombre,
                        PesoTotal,
                        Unidad,
                        Maquila,
                        TipoLoteId,
                        EstatusId,
                        FechaProduccion,
                        FechaHora,
                        FechaHoraServer
                    )
                    VALUES
                    (
                        @LoteId,
                        @Nombre,
                        @PesoTotal,
                        @Unidad,
                        @Maquila,
                        @TipoLoteId,
                        @EstatusId,
                        @FechaProduccion,
                        @FechaHora,
                        @FechaHoraServer
                    );",
                            new
                            {
                                LoteId = ToIntN(lote.LoteId),
                                Nombre = ToStr(lote.Nombre),
                                PesoTotal = ToDecN(lote.PesoTotal),
                                Unidad = ToIntN(lote.Unidad),
                                Maquila = ToBoolN(lote.Maquila),
                                TipoLoteId = ToIntN(lote.TipoLoteId),
                                EstatusId = ToIntN(lote.EstatusId),
                                FechaProduccion = ToDateN(lote.FechaProduccion),
                                FechaHora = ToDateN(lote.FechaHora),
                                FechaHoraServer = ToDateN(lote.FechaHoraServer)
                            },
                            transaction: tx,
                            commandTimeout: CMD);
                    }

                    // =========================
                    // 4) Produccion en P1
                    //    ProduccionId SÍ es identity, por eso no se manda explícito
                    // =========================
                    var nuevaProduccionId = await cnP1.ExecuteScalarAsync<int>(@"
                INSERT INTO dbo.Produccion
                (
                    LoteId,
                    CodigoEtiqueta,
                    CantidadImpresiones,
                    Consecutivo,
                    Articulo,
                    Unidades,
                    CalidadId,
                    TipoEtiquetaId,
                    Almacen,
                    Estatus,
                    PesoNeto,
                    UltimoProcesoId,
                    FechaProduccion,
                    FechaInventario,
                    FechaHora,
                    FechaHoraServer
                )
                VALUES
                (
                    @LoteId,
                    @CodigoEtiqueta,
                    @CantidadImpresiones,
                    @Consecutivo,
                    @Articulo,
                    @Unidades,
                    @CalidadId,
                    @TipoEtiquetaId,
                    @Almacen,
                    @Estatus,
                    @PesoNeto,
                    @UltimoProcesoId,
                    @FechaProduccion,
                    @FechaInventario,
                    @FechaHora,
                    @FechaHoraServer
                );

                SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        new
                        {
                            LoteId = tifLoteId.Value,
                            CodigoEtiqueta = codigoEtiqueta,
                            CantidadImpresiones = ToIntN(p.CantidadImpresiones),
                            Consecutivo = ToIntN(p.Consecutivo),
                            Articulo = ToStr(p.Articulo),
                            Unidades = ToDecN(p.Unidades),
                            CalidadId = ToIntN(p.CalidadId),
                            TipoEtiquetaId = ToIntN(p.TipoEtiquetaId),
                            Almacen = ToStr(p.Almacen),
                            Estatus = ToBoolN(p.Estatus),
                            PesoNeto = ToDecN(p.PesoNeto),
                            UltimoProcesoId = ToIntN(p.UltimoProcesoId),
                            FechaProduccion = ToDateN(p.FechaProduccion),
                            FechaInventario = ToDateN(p.FechaInventario),
                            FechaHora = ToDateN(p.FechaHora),
                            FechaHoraServer = ToDateN(p.FechaHoraServer)
                        },
                        transaction: tx,
                        commandTimeout: CMD);

                    // =========================
                    // 5) PesoProducto
                    // =========================
                    var pesos = (await cnTif.QueryAsync(@"
                SELECT
                    ProduccionId,
                    TipoPesoId,
                    Peso,
                    FechaHora,
                    FechaHoraServer
                FROM dbo.PesoProducto
                WHERE ProduccionId = @ProduccionId;",
                        new { ProduccionId = tifProduccionId.Value },
                        commandTimeout: CMD)).ToList();

                    foreach (var x in pesos)
                    {
                        await cnP1.ExecuteAsync(@"
                    INSERT INTO dbo.PesoProducto
                    (
                        ProduccionId,
                        TipoPesoId,
                        Peso,
                        FechaHora,
                        FechaHoraServer
                    )
                    VALUES
                    (
                        @ProduccionId,
                        @TipoPesoId,
                        @Peso,
                        @FechaHora,
                        @FechaHoraServer
                    );",
                            new
                            {
                                ProduccionId = nuevaProduccionId,
                                TipoPesoId = ToIntN(x.TipoPesoId),
                                Peso = ToDecN(x.Peso),
                                FechaHora = ToDateN(x.FechaHora),
                                FechaHoraServer = ToDateN(x.FechaHoraServer)
                            },
                            transaction: tx,
                            commandTimeout: CMD);
                    }

                    // =========================
                    // 6) Costeo
                    // =========================
                    var costeo = (await cnTif.QueryAsync(@"
                SELECT
                    LoteId,
                    ProduccionId,
                    ProcesoId,
                    Articulo,
                    TipoCosteoId,
                    Precio,
                    FactorPrecio,
                    FactorContribucion,
                    CostoUnitario,
                    MargenContribucion,
                    PorcentajeMargenContribucion,
                    CostoLote,
                    PrecioLote,
                    FechaHora
                FROM dbo.Costeo
                WHERE ProduccionId = @ProduccionId;",
                        new { ProduccionId = tifProduccionId.Value },
                        commandTimeout: CMD)).ToList();

                    foreach (var x in costeo)
                    {
                        await cnP1.ExecuteAsync(@"
                    INSERT INTO dbo.Costeo
                    (
                        LoteId,
                        ProduccionId,
                        ProcesoId,
                        Articulo,
                        TipoCosteoId,
                        Precio,
                        FactorPrecio,
                        FactorContribucion,
                        CostoUnitario,
                        MargenContribucion,
                        PorcentajeMargenContribucion,
                        CostoLote,
                        PrecioLote,
                        FechaHora
                    )
                    VALUES
                    (
                        @LoteId,
                        @ProduccionId,
                        @ProcesoId,
                        @Articulo,
                        @TipoCosteoId,
                        @Precio,
                        @FactorPrecio,
                        @FactorContribucion,
                        @CostoUnitario,
                        @MargenContribucion,
                        @PorcentajeMargenContribucion,
                        @CostoLote,
                        @PrecioLote,
                        @FechaHora
                    );",
                            new
                            {
                                LoteId = tifLoteId.Value,
                                ProduccionId = nuevaProduccionId,
                                ProcesoId = ToIntN(x.ProcesoId),
                                Articulo = ToStr(x.Articulo),
                                TipoCosteoId = ToIntN(x.TipoCosteoId),
                                Precio = ToDecN(x.Precio),
                                FactorPrecio = ToDecN(x.FactorPrecio),
                                FactorContribucion = ToDecN(x.FactorContribucion),
                                CostoUnitario = ToDecN(x.CostoUnitario),
                                MargenContribucion = ToDecN(x.MargenContribucion),
                                PorcentajeMargenContribucion = ToDecN(x.PorcentajeMargenContribucion),
                                CostoLote = ToDecN(x.CostoLote),
                                PrecioLote = ToDecN(x.PrecioLote),
                                FechaHora = ToDateN(x.FechaHora)
                            },
                            transaction: tx,
                            commandTimeout: CMD);
                    }

                    // =========================
                    // 7) ProduccionCosteo
                    // =========================
                    var prodCosteo = (await cnTif.QueryAsync(@"
                SELECT
                    LoteId,
                    ProduccionId,
                    ProcesoId,
                    Articulo,
                    CodigoEtiqueta,
                    FactorUnidad,
                    CostoCanal,
                    FechaProduccion,
                    FechaHora,
                    FechaHoraServer
                FROM dbo.ProduccionCosteo
                WHERE ProduccionId = @ProduccionId;",
                        new { ProduccionId = tifProduccionId.Value },
                        commandTimeout: CMD)).ToList();

                    foreach (var x in prodCosteo)
                    {
                        await cnP1.ExecuteAsync(@"
                    INSERT INTO dbo.ProduccionCosteo
                    (
                        LoteId,
                        ProduccionId,
                        ProcesoId,
                        Articulo,
                        CodigoEtiqueta,
                        FactorUnidad,
                        CostoCanal,
                        FechaProduccion,
                        FechaHora,
                        FechaHoraServer
                    )
                    VALUES
                    (
                        @LoteId,
                        @ProduccionId,
                        @ProcesoId,
                        @Articulo,
                        @CodigoEtiqueta,
                        @FactorUnidad,
                        @CostoCanal,
                        @FechaProduccion,
                        @FechaHora,
                        @FechaHoraServer
                    );",
                            new
                            {
                                LoteId = tifLoteId.Value,
                                ProduccionId = nuevaProduccionId,
                                ProcesoId = ToIntN(x.ProcesoId),
                                Articulo = ToStr(x.Articulo),
                                CodigoEtiqueta = ToStr(x.CodigoEtiqueta),
                                FactorUnidad = ToDecN(x.FactorUnidad),
                                CostoCanal = ToDecN(x.CostoCanal),
                                FechaProduccion = ToDateN(x.FechaProduccion),
                                FechaHora = ToDateN(x.FechaHora),
                                FechaHoraServer = ToDateN(x.FechaHoraServer)
                            },
                            transaction: tx,
                            commandTimeout: CMD);
                    }

                    // =========================
                    // 8) Tarima / TarimaDetalle
                    //    Aquí sigo usando TarimaId explícito.
                    //    Si luego Tarima truena por identity, lo ajustamos igual que Produccion.
                    // =========================
                    var tarimas = (await cnTif.QueryAsync(@"
                SELECT
                    TD.TarimaId,
                    TD.ProduccionId,
                    TD.FechaHora,
                    TD.FechaHoraServer,
                    T.Nombre,
                    T.Estatus
                FROM dbo.TarimaDetalle TD
                INNER JOIN dbo.Tarima T
                    ON T.TarimaId = TD.TarimaId
                WHERE TD.ProduccionId = @ProduccionId;",
                        new { ProduccionId = tifProduccionId.Value },
                        commandTimeout: CMD)).ToList();

                    foreach (var x in tarimas)
                    {
                        var tarimaId = ToIntN(x.TarimaId);
                        if (!tarimaId.HasValue)
                            continue;

                        var existeTarimaP1 = await cnP1.ExecuteScalarAsync<int>(@"
                    SELECT COUNT(1)
                    FROM dbo.Tarima
                    WHERE TarimaId = @TarimaId;",
                            new { TarimaId = tarimaId.Value },
                            transaction: tx,
                            commandTimeout: CMD);

                        if (existeTarimaP1 == 0)
                        {
                            await cnP1.ExecuteAsync(@"
                        INSERT INTO dbo.Tarima
                        (
                            TarimaId,
                            Nombre,
                            Estatus,
                            FechaHora,
                            FechaHoraServer
                        )
                        VALUES
                        (
                            @TarimaId,
                            @Nombre,
                            @Estatus,
                            @FechaHora,
                            @FechaHoraServer
                        );",
                                new
                                {
                                    TarimaId = tarimaId.Value,
                                    Nombre = ToStr(x.Nombre),
                                    Estatus = ToBoolN(x.Estatus),
                                    FechaHora = ToDateN(x.FechaHora),
                                    FechaHoraServer = ToDateN(x.FechaHoraServer)
                                },
                                transaction: tx,
                                commandTimeout: CMD);
                        }

                        var existeTarimaDetalle = await cnP1.ExecuteScalarAsync<int>(@"
                    SELECT COUNT(1)
                    FROM dbo.TarimaDetalle
                    WHERE TarimaId = @TarimaId
                      AND ProduccionId = @ProduccionId;",
                            new
                            {
                                TarimaId = tarimaId.Value,
                                ProduccionId = nuevaProduccionId
                            },
                            transaction: tx,
                            commandTimeout: CMD);

                        if (existeTarimaDetalle == 0)
                        {
                            await cnP1.ExecuteAsync(@"
                        INSERT INTO dbo.TarimaDetalle
                        (
                            TarimaId,
                            ProduccionId,
                            FechaHora,
                            FechaHoraServer
                        )
                        VALUES
                        (
                            @TarimaId,
                            @ProduccionId,
                            @FechaHora,
                            @FechaHoraServer
                        );",
                                new
                                {
                                    TarimaId = tarimaId.Value,
                                    ProduccionId = nuevaProduccionId,
                                    FechaHora = ToDateN(x.FechaHora),
                                    FechaHoraServer = ToDateN(x.FechaHoraServer)
                                },
                                transaction: tx,
                                commandTimeout: CMD);
                        }
                    }

                    copiadas.Add(codigoEtiqueta);
                }

                await tx.CommitAsync();
                return copiadas;
            }
            catch
            {
                try
                {
                    await cnP1.ExecuteAsync(
                        "SET IDENTITY_INSERT dbo.SolicitudProduccion OFF;",
                        transaction: tx,
                        commandTimeout: CMD);
                }
                catch
                {
                }

                await tx.RollbackAsync();
                throw;
            }



        }



    }


}