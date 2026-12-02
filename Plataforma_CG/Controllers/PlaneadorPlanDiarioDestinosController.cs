using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Plataforma_CG.Models.Operaciones.Planeacion.Catalogos;
using Plataforma_CG.Services;

namespace Plataforma_CG.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("Operaciones/PlanDiarioDestinos")]
public sealed class PlaneadorPlanDiarioDestinosController(PlaneadorPlanDiarioDestinosService service,
    PlaneadorPlanDiarioCatalogoService catalogo, ILogger<PlaneadorPlanDiarioDestinosController> logger) : Controller
{
    [HttpGet("")]
    public IActionResult Index() => View("~/Views/Operaciones/Planeacion/PlanDiarioDestinos.cshtml");

    [HttpGet("Listado")]
    public Task<IActionResult> Listado(CancellationToken ct) => EjecutarAsync(async () =>
    {
        var datos = await service.ListarAsync(ct);
        return Json(new { datos.Registros, datos.Instalada, datos.AlmacenesInstalados, datos.Almacenes, datos.Mapa,
            enviosP1 = PlanDiarioDestinosConfiguracion.EnviosP1, destinos = PlanDiarioDestinosConfiguracion.Destinos });
    });

    [HttpGet("Articulos")]
    public Task<IActionResult> Articulos(string? busqueda, CancellationToken ct)
        => EjecutarAsync(async () => Json(await catalogo.ArticulosAsync(busqueda, ct)));

    [HttpPost("Guardar")]
    public Task<IActionResult> Guardar([FromBody] PlanDiarioDestino? input, CancellationToken ct)
    {
        if (input is null || !ModelState.IsValid) return Task.FromResult<IActionResult>(BadRequest(new { mensaje = "Revisa los datos del destino por SKU." }));
        return EjecutarAsync(async () =>
        {
            await service.GuardarAsync(input, User.Identity?.Name ?? "", ct);
            return Json(new { mensaje = "Destino guardado globalmente. Las siguientes descargas de NOV y VG usarán este cambio." });
        });
    }

    [HttpGet("Historial")]
    public Task<IActionResult> Historial(int pagina = 1, CancellationToken ct = default)
        => EjecutarAsync(async () => Json(await service.HistorialAsync(pagina, ct)));

    [HttpPost("GuardarMapa")]
    public Task<IActionResult> GuardarMapa([FromBody] PlanDiarioMapaAlmacenes? input, CancellationToken ct)
    {
        if (input is null || !ModelState.IsValid)
            return Task.FromResult<IActionResult>(BadRequest(new { mensaje = "Revisa los almacenes permitidos por lugar." }));
        return EjecutarAsync(async () =>
        {
            await service.GuardarMapaAsync(input, User.Identity?.Name ?? "", ct);
            return Json(new { mensaje = "Almacenes permitidos guardados para todo el Planeador." });
        });
    }

    private async Task<IActionResult> EjecutarAsync(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (ArgumentException ex) { return BadRequest(new { mensaje = ex.Message }); }
        catch (PlanDiarioCatalogoValidacionException ex) { return BadRequest(new { mensaje = ex.Message }); }
        catch (PlanDiarioCatalogoConflictoException ex) { return Conflict(new { mensaje = ex.Message }); }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { return StatusCode(499); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error en los destinos globales del Excel diario.");
            return StatusCode(503, new { mensaje = "No se pudo consultar o guardar el catálogo de destinos. Revisa la conexión SIGO y su instalación manual." });
        }
    }
}
