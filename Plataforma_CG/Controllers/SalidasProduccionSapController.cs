using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using Plataforma_CG.Models;
using Plataforma_CG.Services;

namespace Plataforma_CG.Controllers;

[Authorize]
public sealed class SalidasProduccionSapController : Controller
{
    private const string CuentaWip = "11110500";
    private readonly AppDbContext _db;
    private readonly SalidasProduccionEjecucionService _ejecuciones;
    private readonly ILogger<SalidasProduccionSapController> _logger;

    public SalidasProduccionSapController(AppDbContext db, SalidasProduccionEjecucionService ejecuciones, ILogger<SalidasProduccionSapController> logger)
    {
        _db = db;
        _ejecuciones = ejecuciones;
        _logger = logger;
    }

    [HttpGet("/Operaciones/SalidasProduccionSap")]
    public IActionResult Index()
    {
        Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
        return View("~/Views/Operaciones/SalidasProduccionSap.cshtml");
    }

    [HttpPost("/Operaciones/SalidasProduccionSap/Consultar")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Consultar(DateOnly? fecha, CancellationToken cancellationToken)
    {
        if (!fecha.HasValue) return BadRequest(new { ok = false, mensaje = "Selecciona el día a consultar." });
        try
        {
            var registro = await _ejecuciones.EjecutarAsync(fecha.Value, "Manual", "MANUAL:" + Guid.NewGuid().ToString("N"), User.Identity?.Name, cancellationToken);
            if (registro?.Estado != "Correcta")
                return StatusCode(502, new { ok = false, mensaje = "No se pudo importar el día.", detalle = registro?.Mensaje });
            return Json(new { ok = true, lineas = registro.Lineas });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "No se pudo registrar la ejecución manual.");
            return StatusCode(500, new { ok = false, mensaje = "No se pudo registrar la ejecución en SIGO." });
        }
    }

    [HttpGet("/Operaciones/SalidasProduccionSap/Programacion")]
    public async Task<IActionResult> Programacion(CancellationToken ct)
    {
        var p = await _db.ProgramacionSalidasProduccion.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct)
            ?? new ProgramacionSalidasProduccion { Id = 1 };
        return Json(new { ok = true, activa = p.Activa, hora = p.Hora.ToString("HH:mm"), consultarDiaAnterior = p.ConsultarDiaAnterior });
    }

    public sealed record ProgramacionSolicitud(bool Activa, string Hora, bool ConsultarDiaAnterior);

    [HttpPost("/Operaciones/SalidasProduccionSap/Programacion")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> GuardarProgramacion([FromBody] ProgramacionSolicitud solicitud, CancellationToken ct)
    {
        if (!TimeOnly.TryParseExact(solicitud.Hora, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var hora))
            return BadRequest(new { ok = false, mensaje = "Hora inválida." });
        var p = await _db.ProgramacionSalidasProduccion.SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (p == null) { p = new ProgramacionSalidasProduccion { Id = 1 }; _db.ProgramacionSalidasProduccion.Add(p); }
        if (p.Activa != solicitud.Activa || p.Hora != hora || p.ConsultarDiaAnterior != solicitud.ConsultarDiaAnterior || !p.ModificadoUtc.HasValue)
        {
            p.Activa = solicitud.Activa; p.Hora = hora; p.ConsultarDiaAnterior = solicitud.ConsultarDiaAnterior;
            p.ModificadoPor = User.Identity?.Name; p.ModificadoUtc = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return Json(new { ok = true });
    }

    [HttpGet("/Operaciones/SalidasProduccionSap/Bitacora")]
    public async Task<IActionResult> Bitacora(CancellationToken ct)
    {
        var filas = await _db.EjecucionesSalidasProduccion.AsNoTracking()
            .OrderByDescending(x => x.InicioUtc).Take(100).ToListAsync(ct);
        return Json(new { ok = true, filas });
    }

    [HttpGet("/Operaciones/SalidasProduccionSap/Historial")]
    public async Task<IActionResult> Historial(DateOnly fecha, CancellationToken cancellationToken)
    {
        try
        {
            var filas = await _db.SalidasProduccionDiarias.AsNoTracking()
                .Where(x => x.Cuenta == CuentaWip && x.Fecha == fecha)
                .OrderByDescending(x => x.Documento).ThenBy(x => x.Linea)
                .Select(x => new { fecha = x.Fecha, documentoSap = x.Documento, docEntry = x.DocEntry, linea = x.Linea,
                    sku = x.Sku, descripcion = x.Descripcion, planta = x.Planta, dimension3 = x.Area, almacen = x.Almacen,
                    cantidad = x.Cantidad, precioSap = x.PrecioSap, totalLineaSap = x.TotalLineaSap,
                    costoInventarioSap = x.CostoInventarioSap, unidadMedida = x.UnidadMedida })
                .ToListAsync(cancellationToken);
            return Json(new { ok = true, filas });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "No se pudo consultar el historial diario WIP.");
            return StatusCode(500, new { ok = false, mensaje = "No se pudo leer el historial diario de SIGO." });
        }
    }

    [HttpGet("/Operaciones/SalidasProduccionSap/ReportePdf")]
    public async Task<IActionResult> ReportePdf(DateOnly fecha, string? planta, [FromServices] IWebHostEnvironment entorno, CancellationToken ct)
    {
        var consulta = _db.SalidasProduccionDiarias.AsNoTracking().Where(x => x.Cuenta == CuentaWip && x.Fecha == fecha);
        if (!string.IsNullOrWhiteSpace(planta)) consulta = consulta.Where(x => x.Planta == planta);
        var filas = await consulta.OrderBy(x => x.Planta).ThenBy(x => x.Area).ThenBy(x => x.Almacen)
            .ThenByDescending(x => x.Documento).ThenBy(x => x.Linea).ToListAsync(ct);
        if (filas.Count == 0) return NotFound("No hay salidas guardadas para la selección.");
        var rutaLogo = Path.Combine(entorno.WebRootPath, "images", "logoCubo.png");
        var logo = System.IO.File.Exists(rutaLogo) ? await System.IO.File.ReadAllBytesAsync(rutaLogo, ct) : null;
        var pdf = SalidasProduccionPdf.Generar(fecha, filas, logo);
        return File(pdf, "application/pdf", $"Salidas-produccion-{fecha:yyyy-MM-dd}.pdf");
    }

}
