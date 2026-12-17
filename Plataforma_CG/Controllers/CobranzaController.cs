using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Plataforma_CG.Data;
using Plataforma_CG.Filters;
using Plataforma_CG.Models;
using Plataforma_CG.Services;
using Plataforma_CG.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Plataforma_CG.Controllers
{
    [Authorize]
    public class CobranzaController : Controller
    {
        private readonly AppDbContext _context;
        private readonly CobranzaSapSyncService _sync;
        private readonly ILogger<CobranzaController> _logger;

        public CobranzaController(
            AppDbContext context,
            CobranzaSapSyncService sync,
            ILogger<CobranzaController> logger)
        {
            _context = context;
            _sync = sync;
            _logger = logger;
        }

        // =========================================================
        // REPORTE PRINCIPAL
        // GET /Cobranza/Compromisos
        // =========================================================
        [HttpGet]
        public async Task<IActionResult> Compromisos(
            string? estatus = null,
            string? cliente = null,
            DateTime? desde = null,
            DateTime? hasta = null,
            CancellationToken ct = default,
            string? modo = null)
        {
            var query =
                _context.CobranzaCompromisos
                    .AsNoTracking()
                    .AsQueryable();

            if (!string.IsNullOrWhiteSpace(estatus) &&
                !estatus.Equals(
                    "TODOS",
                    StringComparison.OrdinalIgnoreCase))
            {
                var e =
                    estatus.Trim().ToUpper();

                query =
                    query.Where(x =>
                        x.Estatus == e);
            }

            if (!string.IsNullOrWhiteSpace(cliente))
            {
                var c =
                    cliente.Trim();

                query =
                    query.Where(x =>
                        x.ClienteCodigo.Contains(c)
                        ||
                        (x.ClienteNombre ?? "").Contains(c)
                        ||
                        x.OrdenVentaConsecutivo.Contains(c));
            }

            modo = NormalizarModoCobranza(modo);
            var hoyFiltro = DateTime.Today;
            var finFiltro = hoyFiltro.AddDays(8);
            if (modo == "ENTREGA7")
                query = query.Where(x => _context.OrdenVenta.Any(o =>
                    o.Id == x.OrdenVentaId && o.FechaEntrega >= hoyFiltro && o.FechaEntrega < finFiltro)
                    && _context.CobranzaCompromisoFacturas.Any(f => f.CobranzaCompromisoId == x.Id && !f.Pagada && f.PendienteActual > 0.01m));
            else if (modo == "VENCE7")
                query = query.Where(x => _context.CobranzaCompromisoFacturas.Any(f =>
                    f.CobranzaCompromisoId == x.Id && !f.Pagada && f.PendienteActual > 0.01m
                    && f.FechaVencimiento >= hoyFiltro && f.FechaVencimiento < finFiltro));
            else if (modo == "VENCE_ENTREGA7")
                query = query.Where(x => _context.OrdenVenta.Any(o => o.Id == x.OrdenVentaId
                    && o.FechaEntrega >= hoyFiltro && o.FechaEntrega < finFiltro
                    && _context.CobranzaCompromisoFacturas.Any(f => f.CobranzaCompromisoId == x.Id
                        && !f.Pagada && f.PendienteActual > 0.01m
                        && EF.Functions.DateDiffDay(o.FechaEntrega, f.FechaVencimiento) >= 0
                        && EF.Functions.DateDiffDay(o.FechaEntrega, f.FechaVencimiento) <= 7)));
            else if (modo == "AUTORIZADOS")
                query = query.Where(x => _context.CobranzaCompromisoHistoricos.Any(h =>
                    h.CobranzaCompromisoId == x.Id && h.TipoEvento == EventoReprogramacion));

            // Los modos especiales tienen su propio periodo (o todo el histórico).
            if (modo == "TODOS" && desde.HasValue)
            {
                var inicio =
                    desde.Value.Date;

                query =
                    query.Where(x =>
                        x.FechaCompromiso >= inicio);
            }

            if (modo == "TODOS" && hasta.HasValue)
            {
                var fin =
                    hasta.Value.Date.AddDays(1);

                query =
                    query.Where(x =>
                        x.FechaCompromiso < fin);
            }

            var registros =
                await query
                    .OrderBy(x =>
                        x.FechaCompromiso)
                    .ThenByDescending(x =>
                        x.FechaRegistro)
                    .ToListAsync(ct);

            var ids =
                registros
                    .Select(x => x.Id)
                    .ToList();

            var documentos = await _context.CobranzaCompromisoFacturas.AsNoTracking()
                .Where(f => ids.Contains(f.CobranzaCompromisoId))
                .OrderBy(f => f.FechaVencimiento).ThenBy(f => f.Id)
                .Select(f => new
                {
                    f.CobranzaCompromisoId,
                    Factura = new CobranzaFacturaDetalleViewModel
                    {
                        Id = f.Id,
                        SapDocEntry = f.SapDocEntry,
                        SapDocNum = f.SapDocNum,
                        FechaFactura = f.FechaFactura,
                        FechaVencimiento = f.FechaVencimiento,
                        Moneda = f.Moneda,
                        Importe = f.Importe,
                        PendienteActual = f.PendienteActual,
                        Pagada = f.Pagada
                    }
                }).ToListAsync(ct);
            var documentosPorCompromiso = documentos.GroupBy(f => f.CobranzaCompromisoId)
                .ToDictionary(g => g.Key, g => g.Select(f => f.Factura).ToList());
            var autorizacionesPorCompromiso = await _context.CobranzaCompromisoHistoricos.AsNoTracking()
                .Where(h => ids.Contains(h.CobranzaCompromisoId) && h.TipoEvento == EventoReprogramacion)
                .GroupBy(h => h.CobranzaCompromisoId)
                .Select(g => new { Id = g.Key, Cantidad = g.Count() })
                .ToDictionaryAsync(x => x.Id, x => x.Cantidad, ct);
            ViewBag.DocumentosPorCompromiso = documentosPorCompromiso;
            ViewBag.AutorizacionesPorCompromiso = autorizacionesPorCompromiso;
            ViewBag.ModoCobranza = modo;

            var facturasPorCompromiso =
                ids.Count == 0
                    ? new Dictionary<int, int>()
                    : await _context
                        .CobranzaCompromisoFacturas
                        .AsNoTracking()
                        .Where(x =>
                            ids.Contains(
                                x.CobranzaCompromisoId))
                        .GroupBy(x =>
                            x.CobranzaCompromisoId)
                        .Select(g => new
                        {
                            Id = g.Key,
                            Cantidad = g.Count()
                        })
                        .ToDictionaryAsync(
                            x => x.Id,
                            x => x.Cantidad,
                            ct);

            var ultimoPagoPorCompromiso =
                ids.Count == 0
                    ? new Dictionary<int, DateTime?>()
                    : await _context
                        .CobranzaCompromisoPagosSap
                        .AsNoTracking()
                        .Where(x =>
                            ids.Contains(
                                x.CobranzaCompromisoId))
                        .GroupBy(x =>
                            x.CobranzaCompromisoId)
                        .Select(g => new
                        {
                            Id = g.Key,
                            Fecha =
                                g.Max(x =>
                                    x.FechaPagoSap)
                        })
                        .ToDictionaryAsync(
                            x => x.Id,
                            x => x.Fecha,
                            ct);

            // =========================================================
            // FECHA DE ENTREGA Y MONTO TOTAL POR ORDEN DE VENTA
            //
            // FECHA ENTREGA = OrdenVenta.FechaEntrega
            // MONTO OV      = SUM(Peso * Precio)
            //
            // La fecha se toma directamente de la cabecera OrdenVenta.
            // El monto se calcula desde OrdenVentaProducto.
            // =========================================================
            var ordenVentaIds =
                registros
                    .Select(x =>
                        x.OrdenVentaId)
                    .Distinct()
                    .ToList();

            // =========================================================
            // FECHA DE ENTREGA DE LA OV
            // =========================================================
            var fechaEntregaPorOrdenVenta =
                ordenVentaIds.Count == 0
                    ? new Dictionary<int, DateTime?>()
                    : await _context
                        .OrdenVenta
                        .AsNoTracking()
                        .Where(x =>
                            ordenVentaIds.Contains(
                                x.Id))
                        .Select(x => new
                        {
                            OrdenVentaId =
                                x.Id,

                            FechaEntrega =
                                (DateTime?)x.FechaEntrega
                        })
                        .ToDictionaryAsync(
                            x =>
                                x.OrdenVentaId,
                            x =>
                                x.FechaEntrega,
                            ct);

            // =========================================================
            // MONTO OV
            // =========================================================
            var montoPorOrdenVenta =
                ordenVentaIds.Count == 0
                    ? new Dictionary<int, decimal>()
                    : await _context
                        .OrdenVentaProducto
                        .AsNoTracking()
                        .Where(x =>
                            ordenVentaIds.Contains(
                                x.PedidoId)
                            &&
                            (
                                x.Eliminado == false
                                ||
                                x.Eliminado == null
                            ))
                        .GroupBy(x =>
                            x.PedidoId)
                        .Select(g => new
                        {
                            OrdenVentaId =
                                g.Key,

                            MontoTotal =
                                g.Sum(x =>
                                    (decimal?)(
                                        x.Peso * x.Precio))
                                ?? 0m
                        })
                        .ToDictionaryAsync(
                            x =>
                                x.OrdenVentaId,
                            x =>
                                x.MontoTotal,
                            ct);

            // =========================================================
            // DICCIONARIOS POR COMPROMISO
            // =========================================================
            var fechaEntregaPorCompromiso =
                registros
                    .ToDictionary(
                        x => x.Id,
                        x =>
                            fechaEntregaPorOrdenVenta
                                .TryGetValue(
                                    x.OrdenVentaId,
                                    out var fechaEntrega)
                                ? fechaEntrega
                                : null);

            var montoPorCompromiso =
                registros
                    .ToDictionary(
                        x => x.Id,
                        x =>
                            montoPorOrdenVenta
                                .TryGetValue(
                                    x.OrdenVentaId,
                                    out var monto)
                                ? monto
                                : 0m);

            var permisoFecha = await DiagnosticarPermisoFechaAsync();
            ViewBag.PuedeReprogramar = permisoFecha.Permitido;
            ViewBag.MotivoPermisoFecha = permisoFecha.Motivo;
            ViewBag.VersionFechas = VersionFechas;

            ViewBag.FechaEntregaPorCompromiso =
                fechaEntregaPorCompromiso;

            ViewBag.MontoPorCompromiso =
                montoPorCompromiso;


            var vm =
                new CobranzaReporteViewModel
                {
                    Estatus =
                        estatus,

                    Cliente =
                        cliente,

                    Desde =
                        desde,

                    Hasta =
                        hasta,

                    Total =
                        registros.Count,

                    Pendientes =
                        registros.Count(x =>
                            x.Estatus == "PENDIENTE"
                            ||
                            x.Estatus == "VENCE_HOY"),

                    Incumplidos =
                        registros.Count(x =>
                            x.Estatus == "INCUMPLIDO"),

                    Parciales =
                        registros.Count(x =>
                            x.Estatus == "PARCIAL"),

                    Cumplidos =
                        registros.Count(x =>
                            x.Estatus == "CUMPLIDO"),

                    Revisar =
                        registros.Count(x =>
                            x.Estatus == "REVISAR"),

                    SaldoPendiente =
                        registros.Sum(x =>
                            x.SaldoPendienteActual),

                    Items =
                        registros
                            .OrderBy(x =>
                                OrdenEstatus(
                                    x.Estatus))
                            .ThenBy(x =>
                                x.FechaCompromiso)
                            .ThenByDescending(x =>
                                x.FechaRegistro)
                            .Select(x =>
                                new CobranzaReporteItemViewModel
                                {
                                    Id =
                                        x.Id,

                                    OrdenVentaConsecutivo =
                                        x.OrdenVentaConsecutivo,

                                    ClienteCodigo =
                                        x.ClienteCodigo,

                                    ClienteNombre =
                                        x.ClienteNombre ?? "",

                                    SaldoVencidoInicial =
                                        x.SaldoVencidoInicial,

                                    SaldoPendienteActual =
                                        x.SaldoPendienteActual,

                                    FechaCompromiso =
                                        x.FechaCompromiso,

                                    Estatus =
                                        x.Estatus,

                                    UsuarioRegistro =
                                        x.UsuarioRegistro,

                                    FechaRegistro =
                                        x.FechaRegistro,

                                    FechaUltimaValidacion =
                                        x.FechaUltimaValidacion,

                                    Facturas =
                                        facturasPorCompromiso
                                            .TryGetValue(
                                                x.Id,
                                                out var cantidad)
                                            ? cantidad
                                            : 0,

                                    UltimoPagoSap =
                                        ultimoPagoPorCompromiso
                                            .TryGetValue(
                                                x.Id,
                                                out var fecha)
                                            ? fecha
                                            : null
                                })
                            .ToList()
                };

            return View(
                "~/Views/Cobranza/Compromisos.cshtml",
                vm);
        }

        // =========================================================
        // DETALLE
        // GET /Cobranza/Detalle/15
        // =========================================================
        [HttpGet]
        public async Task<IActionResult> Detalle(
            int id,
            CancellationToken ct = default)
        {
            var c =
                await _context.CobranzaCompromisos
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        x => x.Id == id,
                        ct);

            if (c == null)
                return NotFound();

            var facturas =
                await _context
                    .CobranzaCompromisoFacturas
                    .AsNoTracking()
                    .Where(x =>
                        x.CobranzaCompromisoId == id)
                    .OrderBy(x =>
                        x.FechaVencimiento)
                    .ToListAsync(ct);

            var facturaIds =
                facturas
                    .Select(x => x.Id)
                    .ToList();

            var pagos =
                facturaIds.Count == 0
                    ? new List<CobranzaCompromisoPagoSap>()
                    : await _context
                        .CobranzaCompromisoPagosSap
                        .AsNoTracking()
                        .Where(x =>
                            facturaIds.Contains(
                                x.CobranzaCompromisoFacturaId))
                        .OrderByDescending(x =>
                            x.FechaPagoSap)
                        .ThenByDescending(x =>
                            x.FechaDeteccion)
                        .ToListAsync(ct);

            var archivos =
                await _context
                    .CobranzaCompromisoArchivos
                    .AsNoTracking()
                    .Where(x =>
                        x.CobranzaCompromisoId == id)
                    .OrderByDescending(x =>
                        x.FechaRegistro)
                    .ToListAsync(ct);

            var historico =
                await _context
                    .CobranzaCompromisoHistoricos
                    .AsNoTracking()
                    .Where(x =>
                        x.CobranzaCompromisoId == id)
                    .OrderByDescending(x =>
                        x.FechaEvento)
                    .ToListAsync(ct);

            var vm =
                new CobranzaDetalleViewModel
                {
                    Id =
                        c.Id,

                    OrdenVentaId =
                        c.OrdenVentaId,

                    OrdenVentaConsecutivo =
                        c.OrdenVentaConsecutivo,

                    ClienteCodigo =
                        c.ClienteCodigo,

                    ClienteNombre =
                        c.ClienteNombre ?? "",

                    SaldoVencidoInicial =
                        c.SaldoVencidoInicial,

                    SaldoPendienteActual =
                        c.SaldoPendienteActual,

                    FechaCompromiso =
                        c.FechaCompromiso,

                    Motivo =
                        c.Motivo,

                    Estatus =
                        c.Estatus,

                    UsuarioRegistro =
                        c.UsuarioRegistro,

                    FechaRegistro =
                        c.FechaRegistro,

                    UsuarioUltimaValidacion =
                        c.UsuarioUltimaValidacion,

                    FechaUltimaValidacion =
                        c.FechaUltimaValidacion,

                    ObservacionCobranza =
                        c.ObservacionCobranza,

                    Facturas =
                        facturas.Select(f =>
                            new CobranzaFacturaDetalleViewModel
                            {
                                Id =
                                    f.Id,

                                SapDocEntry =
                                    f.SapDocEntry,

                                SapDocNum =
                                    f.SapDocNum,

                                FechaFactura =
                                    f.FechaFactura,

                                FechaVencimiento =
                                    f.FechaVencimiento,

                                Moneda =
                                    f.Moneda,

                                Importe =
                                    f.Importe,

                                PagadoInicial =
                                    f.PagadoInicial,

                                PendienteInicial =
                                    f.PendienteInicial,

                                PendienteActual =
                                    f.PendienteActual,

                                Pagada =
                                    f.Pagada,

                                FechaUltimaValidacion =
                                    f.FechaUltimaValidacion,

                                Pagos =
                                    pagos
                                        .Where(p =>
                                            p.CobranzaCompromisoFacturaId ==
                                            f.Id)
                                        .Select(p =>
                                            new CobranzaPagoSapDetalleViewModel
                                            {
                                                Id =
                                                    p.Id,

                                                SapPagoDocEntry =
                                                    p.SapPagoDocEntry,

                                                SapPagoDocNum =
                                                    p.SapPagoDocNum,

                                                FechaPagoSap =
                                                    p.FechaPagoSap,

                                                MontoAplicado =
                                                    p.MontoAplicado,

                                                Referencia =
                                                    p.Referencia,

                                                Comentario =
                                                    p.Comentario,

                                                FechaDeteccion =
                                                    p.FechaDeteccion
                                            })
                                        .ToList()
                            })
                        .ToList(),

                    Archivos =
                        archivos.Select(a =>
                            new CobranzaArchivoDetalleViewModel
                            {
                                Id =
                                    a.Id,

                                NombreOriginal =
                                    a.NombreOriginal,

                                TipoContenido =
                                    a.TipoContenido,

                                Extension =
                                    a.Extension,

                                TamanoBytes =
                                    a.TamanoBytes,

                                FechaRegistro =
                                    a.FechaRegistro
                            })
                        .ToList(),

                    Historico =
                        historico.Select(h =>
                            new CobranzaHistoricoDetalleViewModel
                            {
                                Id =
                                    h.Id,

                                CobranzaCompromisoFacturaId =
                                    h.CobranzaCompromisoFacturaId,

                                TipoEvento =
                                    h.TipoEvento,

                                EstatusAnterior =
                                    h.EstatusAnterior,

                                EstatusNuevo =
                                    h.EstatusNuevo,

                                PendienteAnterior =
                                    h.PendienteAnterior,

                                PendienteNuevo =
                                    h.PendienteNuevo,

                                FechaEvento =
                                    h.FechaEvento,

                                UsuarioProceso =
                                    h.UsuarioProceso,

                                Detalle =
                                    h.Detalle
                            })
                        .ToList()
                };

            return View(
                "~/Views/Cobranza/Detalle.cshtml",
                vm);
        }

        // =========================================================
        // VALIDACION MANUAL
        // =========================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ValidarAhora(
            int id,
            CancellationToken ct = default)
        {
            var usuario =
                User.Identity?.Name
                ??
                User.FindFirst(
                    System.Security.Claims.ClaimTypes.Email)?.Value
                ??
                "COBRANZA";

            try
            {
                var ok =
                    await _sync.SincronizarCompromisoAsync(
                        id,
                        usuario,
                        ct);

                TempData[ok ? "Success" : "Error"] =
                    ok
                        ? "Compromiso validado correctamente contra SAP."
                        : "Validación SAP incompleta: compromiso sin facturas, factura no localizada, cancelada o error consultando saldos/pagos. Revisa el detalle y el log de SIGO.";
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error validando compromiso {Id} contra SAP",
                    id);

                TempData["Error"] =
                    "No fue posible validar contra SAP: " +
                    ex.GetBaseException().Message;
            }

            return RedirectToAction(
                nameof(Detalle),
                new { id });
        }

        // =========================================================
        // OBSERVACION DE COBRANZA
        // =========================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> GuardarObservacion(
            int id,
            string? observacionCobranza,
            CancellationToken ct = default)
        {
            var c =
                await _context.CobranzaCompromisos
                    .FirstOrDefaultAsync(
                        x => x.Id == id,
                        ct);

            if (c == null)
                return NotFound();

            var nuevaObservacion =
                string.IsNullOrWhiteSpace(
                    observacionCobranza)
                    ? null
                    : observacionCobranza
                        .Trim();

            if (nuevaObservacion != null &&
                nuevaObservacion.Length > 1000)
            {
                nuevaObservacion =
                    nuevaObservacion[..1000];
            }

            c.ObservacionCobranza =
                nuevaObservacion;

            _context.CobranzaCompromisoHistoricos.Add(
                new CobranzaCompromisoHistorico
                {
                    CobranzaCompromisoId =
                        c.Id,

                    TipoEvento =
                        "OBSERVACION_COBRANZA",

                    FechaEvento =
                        DateTime.Now,

                    UsuarioProceso =
                        User.Identity?.Name ??
                        "COBRANZA",

                    Detalle =
                        nuevaObservacion ??
                        "Observación eliminada."
                });

            await _context.SaveChangesAsync(ct);

            TempData["Success"] =
                "Observación de cobranza guardada.";

            return RedirectToAction(
                nameof(Detalle),
                new { id });
        }

        // =========================================================
        // REPROGRAMACION AUTORIZADA + HISTORICO
        // =========================================================
        private const string EventoReprogramacion = "CAMBIO_FECHA_COMPROMISO";

        private const string PermisoAutorizarFecha = "COBRANZA_AUTORIZAR_FECHA";

        private const string VersionFechas = "COBRANZA_FECHAS_V5";

        private async Task<(bool Permitido, string Motivo)> DiagnosticarPermisoFechaAsync()
        {
            var login = (User?.Identity?.Name ?? "").Trim();
            if (User?.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(login))
                return (false, "No se pudo identificar al usuario en sesión.");

            if (!await _context.ModulosSistema.AsNoTracking()
                    .AnyAsync(m => m.Clave == PermisoAutorizarFecha && m.Activo))
                return (false, "El módulo COBRANZA_AUTORIZAR_FECHA no existe o está inactivo.");

            var (_, puedeEscribir, _) = await PermisosHelper.ObtenerPermisoEfectivoAsync(
                _context, login, PermisoAutorizarFecha);
            return puedeEscribir
                ? (true, "Permiso de escritura autorizado.")
                : (false, "El permiso efectivo COBRANZA_AUTORIZAR_FECHA no tiene PuedeEscribir habilitado. Revisa el perfil y las excepciones individuales.");
        }

        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> DiagnosticoReprogramacion(int id, CancellationToken ct = default)
        {
            var permiso = await DiagnosticarPermisoFechaAsync();
            var compromiso = await _context.CobranzaCompromisos.AsNoTracking()
                .Where(x => x.Id == id)
                .Select(x => new { x.Id, x.Estatus, x.SaldoPendienteActual, x.FechaCompromiso })
                .FirstOrDefaultAsync(ct);
            if (compromiso == null) return NotFound();
            var abierto = EstatusReprogramable(compromiso.Estatus) && compromiso.SaldoPendienteActual > 0;
            return Content(System.Text.Json.JsonSerializer.Serialize(new
            {
                version = VersionFechas,
                usuario = User.Identity?.Name,
                permiso = PermisoAutorizarFecha,
                puedeEscribir = permiso.Permitido,
                motivoPermiso = permiso.Motivo,
                compromisoId = compromiso.Id,
                estatus = compromiso.Estatus,
                saldoPendiente = compromiso.SaldoPendienteActual,
                fechaCompromiso = compromiso.FechaCompromiso.ToString("yyyy-MM-dd"),
                compromisoReprogramable = abierto,
                puedeReprogramar = permiso.Permitido && abierto
            }), "application/json");
        }

        private static bool EstatusReprogramable(string? estatus) =>
            (estatus ?? "").Trim().ToUpperInvariant() is "PENDIENTE" or "VENCE_HOY" or "INCUMPLIDO" or "PARCIAL" or "REVISAR";

        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> HistorialFechas(int id, CancellationToken ct = default)
        {
            if (!await _context.CobranzaCompromisos.AsNoTracking().AnyAsync(x => x.Id == id, ct))
                return NotFound();

            var eventos = await _context.CobranzaCompromisoHistoricos.AsNoTracking()
                .Where(x => x.CobranzaCompromisoId == id && x.TipoEvento == EventoReprogramacion)
                .OrderByDescending(x => x.FechaEvento).ThenByDescending(x => x.Id)
                .Select(x => new { x.FechaEvento, x.UsuarioProceso, x.Detalle, x.EstatusAnterior, x.PendienteAnterior })
                .ToListAsync(ct);
            return Json(eventos.Select(x => new {
                fecha = x.FechaEvento.ToString("dd/MM/yyyy HH:mm:ss"),
                autorizo = x.UsuarioProceso,
                estatusAnterior = x.EstatusAnterior,
                saldoAnterior = x.PendienteAnterior,
                detalle = x.Detalle
            }));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ReprogramarCompromiso(
            int id, DateTime? fechaActual, DateTime? nuevaFecha,
            string? solicitante, string? motivo, CancellationToken ct = default)
        {
            var permisoFecha = await DiagnosticarPermisoFechaAsync();
            if (!permisoFecha.Permitido)
                return StatusCode(403, new { msg = permisoFecha.Motivo });

            var autorizo = User.Identity!.Name!.Trim();
            solicitante = solicitante?.Trim();
            motivo = motivo?.Trim();
            if (!ModelState.IsValid || id <= 0 || !fechaActual.HasValue || !nuevaFecha.HasValue)
                return BadRequest(new { msg = "Selecciona una fecha válida." });
            if (nuevaFecha.Value.Date < DateTime.Today || nuevaFecha.Value.Date >= DateTime.MaxValue.Date)
                return BadRequest(new { msg = "La nueva fecha debe ser hoy o una fecha futura válida." });
            if (string.IsNullOrWhiteSpace(solicitante) || solicitante.Length > 100 ||
                string.IsNullOrWhiteSpace(motivo) || motivo.Length > 400)
                return BadRequest(new { msg = "Indica el vendedor (máx. 100) y el motivo (máx. 400 caracteres)." });

            var fechaNueva = nuevaFecha.Value.Date;
            string? ov = null;
            try
            {
                // Serializa lectura y escritura; fecha esperada evita sobrescribir una edición concurrente.
                // La estrategia permite instalaciones SQL Server con EnableRetryOnFailure.
                var estrategia = _context.Database.CreateExecutionStrategy();
                var error = await estrategia.ExecuteAsync(async () =>
                {
                    _context.ChangeTracker.Clear();
                    await using var tx = await _context.Database.BeginTransactionAsync(
                        System.Data.IsolationLevel.Serializable, ct);
                    var compromiso = await _context.CobranzaCompromisos
                        .FirstOrDefaultAsync(x => x.Id == id, ct);
                    if (compromiso == null) return (IActionResult?)NotFound(new { msg = "Compromiso no encontrado." });
                    if (!EstatusReprogramable(compromiso.Estatus) || compromiso.SaldoPendienteActual <= 0)
                        return Conflict(new { msg = "El compromiso no está abierto para reprogramación." });
                    if (compromiso.FechaCompromiso.Date != fechaActual.Value.Date)
                        return Conflict(new { msg = "La fecha cambió desde que abriste la ventana. Cierra y actualiza la lista." });
                    if (compromiso.FechaCompromiso.Date == fechaNueva)
                        return BadRequest(new { msg = "La nueva fecha debe ser distinta de la actual." });

                    var fechaAnterior = compromiso.FechaCompromiso.Date;
                    var detalle = $"Fecha anterior: {fechaAnterior:dd/MM/yyyy}\n" +
                        $"Fecha nueva: {fechaNueva:dd/MM/yyyy}\n" +
                        $"Solicitó (declarado): {solicitante}\n" +
                        $"Motivo: {motivo}\n" +
                        $"Fecha anterior vencida: {(fechaAnterior < DateTime.Today ? "SÍ" : "NO")}";

                    var evento = new CobranzaCompromisoHistorico
                    {
                        CobranzaCompromisoId = compromiso.Id,
                        TipoEvento = EventoReprogramacion,
                        EstatusAnterior = compromiso.Estatus,
                        EstatusNuevo = compromiso.Estatus, // El servicio SAP determina el estatus posterior.
                        PendienteAnterior = compromiso.SaldoPendienteActual,
                        PendienteNuevo = compromiso.SaldoPendienteActual,
                        FechaEvento = DateTime.Now,
                        UsuarioProceso = autorizo,
                        Detalle = detalle
                    };
                    var meta = _context.Entry(evento).Metadata;
                    foreach (var campo in new[] { nameof(evento.Detalle), nameof(evento.UsuarioProceso), nameof(evento.TipoEvento) })
                    {
                        var max = meta.FindProperty(campo)?.GetMaxLength();
                        var valor = _context.Entry(evento).Property(campo).CurrentValue as string;
                        if (max.HasValue && valor != null && valor.Length > max.Value)
                            return BadRequest(new { msg = "El histórico no admite la longitud requerida. Revisa la configuración de la columna " + campo + "." });
                    }
                    compromiso.FechaCompromiso = fechaNueva;
                    _context.CobranzaCompromisoHistoricos.Add(evento);
                    ov = compromiso.OrdenVentaConsecutivo;
                    await _context.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return (IActionResult?)null;
                });
                if (error != null) return error;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.LogError(ex, "Error reprogramando compromiso {Id}", id);
                return StatusCode(500, new { msg = "No se pudo confirmar el guardado. Actualiza la lista y revisa el histórico antes de reintentar." });
            }

            // Fuera de la transacción: no se revierte una autorización si SAP no responde.
            try
            {
                _context.ChangeTracker.Clear();
                var ok = await _sync.SincronizarCompromisoAsync(id, autorizo, ct);
                TempData[ok ? "Success" : "Error"] = ok
                    ? "Fecha de compromiso modificada, con autorización registrada y validación SAP realizada."
                    : "Fecha guardada e histórico registrado. La validación SAP quedó pendiente; ejecuta Validar ahora en el detalle.";
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.LogError(ex, "Fecha guardada; validación SAP pendiente para {Id}", id);
                TempData["Error"] = "Fecha guardada e histórico registrado. No se pudo validar contra SAP; ejecuta Validar ahora en el detalle.";
            }
            return Json(new
            {
                ok = true,
                url = Url.Action(nameof(Compromisos), new
                {
                    estatus = "TODOS",
                    cliente = ov,
                    desde = fechaNueva.ToString("yyyy-MM-dd"),
                    hasta = fechaNueva.ToString("yyyy-MM-dd")
                })
            });
        }

        // =========================================================
        // VER / DESCARGAR EVIDENCIA ADJUNTA POR VENDEDOR
        // =========================================================
        [HttpGet]
        public async Task<IActionResult> Archivo(
            int id,
            bool descargar = false,
            CancellationToken ct = default)
        {
            var archivo =
                await _context
                    .CobranzaCompromisoArchivos
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        x => x.Id == id,
                        ct);

            if (archivo == null)
                return NotFound();

            var tipo =
                string.IsNullOrWhiteSpace(
                    archivo.TipoContenido)
                    ? "application/octet-stream"
                    : archivo.TipoContenido;

            if (descargar)
            {
                return File(
                    archivo.Contenido,
                    tipo,
                    archivo.NombreOriginal);
            }

            // Sin fileDownloadName: el navegador intenta mostrar
            // JPG/PNG/PDF en lugar de forzar descarga.
            return File(
                archivo.Contenido,
                tipo);
        }

        // =========================================================
        // EXPORTACION CSV (ABRE EN EXCEL)
        // =========================================================
        [HttpGet]
        public async Task<IActionResult> ExportarCsv(
            string? estatus = null,
            string? cliente = null,
            DateTime? desde = null,
            DateTime? hasta = null,
            CancellationToken ct = default,
            string? modo = null)
        {
            var query =
                _context.CobranzaCompromisos
                    .AsNoTracking()
                    .AsQueryable();

            if (!string.IsNullOrWhiteSpace(estatus) &&
                !estatus.Equals(
                    "TODOS",
                    StringComparison.OrdinalIgnoreCase))
            {
                var e =
                    estatus.Trim().ToUpper();

                query =
                    query.Where(x =>
                        x.Estatus == e);
            }

            if (!string.IsNullOrWhiteSpace(cliente))
            {
                var c =
                    cliente.Trim();

                query =
                    query.Where(x =>
                        x.ClienteCodigo.Contains(c)
                        ||
                        (x.ClienteNombre ?? "").Contains(c)
                        ||
                        x.OrdenVentaConsecutivo.Contains(c));
            }

            modo = NormalizarModoCobranza(modo);
            var hoyFiltro = DateTime.Today;
            var finFiltro = hoyFiltro.AddDays(8);
            if (modo == "ENTREGA7")
                query = query.Where(x => _context.OrdenVenta.Any(o =>
                    o.Id == x.OrdenVentaId && o.FechaEntrega >= hoyFiltro && o.FechaEntrega < finFiltro)
                    && _context.CobranzaCompromisoFacturas.Any(f => f.CobranzaCompromisoId == x.Id && !f.Pagada && f.PendienteActual > 0.01m));
            else if (modo == "VENCE7")
                query = query.Where(x => _context.CobranzaCompromisoFacturas.Any(f =>
                    f.CobranzaCompromisoId == x.Id && !f.Pagada && f.PendienteActual > 0.01m
                    && f.FechaVencimiento >= hoyFiltro && f.FechaVencimiento < finFiltro));
            else if (modo == "VENCE_ENTREGA7")
                query = query.Where(x => _context.OrdenVenta.Any(o => o.Id == x.OrdenVentaId
                    && o.FechaEntrega >= hoyFiltro && o.FechaEntrega < finFiltro
                    && _context.CobranzaCompromisoFacturas.Any(f => f.CobranzaCompromisoId == x.Id
                        && !f.Pagada && f.PendienteActual > 0.01m
                        && EF.Functions.DateDiffDay(o.FechaEntrega, f.FechaVencimiento) >= 0
                        && EF.Functions.DateDiffDay(o.FechaEntrega, f.FechaVencimiento) <= 7)));
            else if (modo == "AUTORIZADOS")
                query = query.Where(x => _context.CobranzaCompromisoHistoricos.Any(h =>
                    h.CobranzaCompromisoId == x.Id && h.TipoEvento == EventoReprogramacion));

            // Los modos especiales tienen su propio periodo (o todo el histórico).
            if (modo == "TODOS" && desde.HasValue)
            {
                var inicio =
                    desde.Value.Date;

                query =
                    query.Where(x =>
                        x.FechaCompromiso >= inicio);
            }

            if (modo == "TODOS" && hasta.HasValue)
            {
                var fin =
                    hasta.Value.Date.AddDays(1);

                query =
                    query.Where(x =>
                        x.FechaCompromiso < fin);
            }

            var rows =
                await query
                    .OrderByDescending(x =>
                        x.FechaRegistro)
                    .ToListAsync(ct);

            var ids = rows.Select(x => x.Id).ToList();
            var documentos = await _context.CobranzaCompromisoFacturas.AsNoTracking()
                .Where(f => ids.Contains(f.CobranzaCompromisoId))
                .OrderBy(f => f.FechaVencimiento).ThenBy(f => f.Id)
                .Select(f => new
                {
                    f.CobranzaCompromisoId,
                    Factura = new CobranzaFacturaDetalleViewModel
                    {
                        Id = f.Id,
                        SapDocEntry = f.SapDocEntry,
                        SapDocNum = f.SapDocNum,
                        FechaFactura = f.FechaFactura,
                        FechaVencimiento = f.FechaVencimiento,
                        Moneda = f.Moneda,
                        Importe = f.Importe,
                        PendienteActual = f.PendienteActual,
                        Pagada = f.Pagada
                    }
                }).ToListAsync(ct);
            var documentosPorCompromiso = documentos.GroupBy(f => f.CobranzaCompromisoId)
                .ToDictionary(g => g.Key, g => g.Select(f => f.Factura).ToList());
            var autorizacionesPorCompromiso = await _context.CobranzaCompromisoHistoricos.AsNoTracking()
                .Where(h => ids.Contains(h.CobranzaCompromisoId) && h.TipoEvento == EventoReprogramacion)
                .GroupBy(h => h.CobranzaCompromisoId)
                .Select(g => new { Id = g.Key, Cantidad = g.Count() })
                .ToDictionaryAsync(x => x.Id, x => x.Cantidad, ct);
            var ordenIds = rows.Select(x => x.OrdenVentaId).Distinct().ToList();
            var entregas = await _context.OrdenVenta.AsNoTracking()
                .Where(o => ordenIds.Contains(o.Id))
                .Select(o => new { o.Id, Fecha = (DateTime?)o.FechaEntrega })
                .ToDictionaryAsync(o => o.Id, o => o.Fecha, ct);

            static string Csv(string? s) =>
                "\"" +
                (s ?? "")
                    .Replace("\"", "\"\"")
                + "\"";

            var sb =
                new StringBuilder();

            sb.AppendLine(
                "Id,OV,ClienteCodigo,ClienteNombre," +
                "SaldoInicial,SaldoActual,FechaCompromiso," +
                "Estatus,UsuarioRegistro,FechaRegistro,UltimaValidacion,EntregaOV,DocumentosSAP,VencimientosSAP,Reprogramaciones");

            foreach (var x in rows)
            {
                var docs = documentosPorCompromiso.TryGetValue(x.Id, out var d) ? d : new List<CobranzaFacturaDetalleViewModel>();
                var fechaEntrega = entregas.TryGetValue(x.OrdenVentaId, out var e) ? e : null;
                var autorizaciones = autorizacionesPorCompromiso.TryGetValue(x.Id, out var a) ? a : 0;
                sb.AppendLine(
                    string.Join(
                        ",",
                        x.Id,
                        Csv(x.OrdenVentaConsecutivo),
                        Csv(x.ClienteCodigo),
                        Csv(x.ClienteNombre),
                        x.SaldoVencidoInicial.ToString(
                            "0.00",
                            System.Globalization.CultureInfo.InvariantCulture),
                        x.SaldoPendienteActual.ToString(
                            "0.00",
                            System.Globalization.CultureInfo.InvariantCulture),
                        x.FechaCompromiso.ToString("yyyy-MM-dd"),
                        Csv(x.Estatus),
                        Csv(x.UsuarioRegistro),
                        x.FechaRegistro.ToString(
                            "yyyy-MM-dd HH:mm:ss"),
                        x.FechaUltimaValidacion?.ToString(
                            "yyyy-MM-dd HH:mm:ss") ?? "",
                        fechaEntrega?.ToString("yyyy-MM-dd") ?? "",
                        Csv(string.Join("; ", docs.Select(f => f.SapDocNum?.ToString() ?? "Sin folio"))),
                        Csv(string.Join("; ", docs.Select(f => ((DateTime?)f.FechaVencimiento)?.ToString("yyyy-MM-dd") ?? "Sin fecha"))),
                        autorizaciones
                    ));
            }

            var bytes =
                Encoding.UTF8
                    .GetPreamble()
                    .Concat(
                        Encoding.UTF8.GetBytes(
                            sb.ToString()))
                    .ToArray();

            return File(
                bytes,
                "text/csv; charset=utf-8",
                $"Cobranza_{DateTime.Now:yyyyMMdd_HHmm}.csv");
        }

        private static string NormalizarModoCobranza(string? modo) =>
            (modo ?? "").Trim().ToUpperInvariant() switch
            {
                "ENTREGA7" => "ENTREGA7",
                "VENCE7" => "VENCE7",
                "VENCE_ENTREGA7" => "VENCE_ENTREGA7",
                "AUTORIZADOS" => "AUTORIZADOS",
                _ => "TODOS"
            };

        private static int OrdenEstatus(
            string? estatus)
        {
            return (estatus ?? "")
                .ToUpperInvariant() switch
            {
                "INCUMPLIDO" => 0,
                "VENCE_HOY" => 1,
                "PARCIAL" => 2,
                "PENDIENTE" => 3,
                "REVISAR" => 4,
                "CUMPLIDO" => 5,
                _ => 6
            };
        }
    }
}