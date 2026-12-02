using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Plataforma_CG.Middleware;
using Plataforma_CG.Models.Operaciones.Planeacion.Diaria;
using Plataforma_CG.Services;

namespace Plataforma_CG.Controllers;

[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlaneadorDestinosDiariosController(PlaneadorPlanDiarioDestinosPublicacionService service,
    PlaneadorDestinosAgregadosJsonService agregados,
    ILogger<PlaneadorDestinosDiariosController> logger) : Controller
{
    [Authorize]
    [HttpGet("Operaciones/DestinosDiarios")]
    public IActionResult Index(string? fecha, string? tipoPlan)
    {
        ViewData["Fecha"] = fecha;
        ViewData["TipoPlan"] = tipoPlan?.ToUpperInvariant() == "NOV" ? "NOV" : "VG";
        return View("~/Views/Operaciones/Planeacion/DestinosDiarios.cshtml");
    }

    [Authorize]
    [HttpGet("Operaciones/DestinosDiarios/Maquila")]
    public IActionResult Maquila(string? fecha)
    {
        ViewData["Fecha"] = fecha;
        ViewData["TipoPlan"] = PlanDiarioDestinosTipoPlan.Maquila;
        return View("~/Views/Operaciones/Planeacion/DestinosDiarios.cshtml");
    }

    [Authorize]
    [HttpGet("Operaciones/DestinosDiarios/VistaPrevia")]
    public Task<IActionResult> VistaPrevia(string? fecha, string? tipoPlan, CancellationToken ct) => EjecutarAsync(async () =>
    {
        var (dia, tipo) = PlaneadorPlanDiarioDestinosPublicacionService.ValidarDia(fecha, tipoPlan);
        return Json(await service.VistaPreviaAsync(dia, tipo, ct));
    });

    [Authorize]
    [HttpPost("Operaciones/DestinosDiarios/Publicar")]
    public Task<IActionResult> Publicar([FromBody] PlanDiarioDestinosPublicar? input, CancellationToken ct) => EjecutarAsync(async () =>
    {
        if (input is null || !ModelState.IsValid) return BadRequest(new { mensaje = "Genera una vista previa antes de publicar." });
        return Json(await service.PublicarAsync(input, User.Identity?.Name ?? "", ct));
    });

    [Authorize]
    [HttpGet("Operaciones/DestinosDiarios/AgregadosJson")]
    public Task<IActionResult> AgregadosJson(CancellationToken ct, [FromQuery] string? tipoPlan = null)
        => EjecutarAsync(async () => Json(await agregados.ListarAsync(ct, EsCatalogoMaquila(tipoPlan))));

    [Authorize]
    [HttpPost("Operaciones/DestinosDiarios/GuardarAgregadoJson")]
    public Task<IActionResult> GuardarAgregadoJson([FromBody] PlanDiarioAgregadoJsonGuardar? input, CancellationToken ct,
        [FromQuery] string? tipoPlan = null) => EjecutarAsync(async () =>
    {
        if (input is null || !ModelState.IsValid) return BadRequest(new { mensaje = "Revisa los datos del agregado." });
        await agregados.GuardarAsync(input, User.Identity?.Name ?? "", ct, EsCatalogoMaquila(tipoPlan));
        return Json(new { mensaje = "Agregado guardado para las próximas publicaciones." });
    });

    [Authorize]
    [HttpPost("Operaciones/DestinosDiarios/GuardarAgregadosJson")]
    public Task<IActionResult> GuardarAgregadosJson([FromBody] PlanDiarioAgregadosJsonGuardar? input, CancellationToken ct,
        [FromQuery] string? tipoPlan = null) => EjecutarAsync(async () =>
    {
        if (input is null || !ModelState.IsValid) return BadRequest(new { mensaje = "Revisa los datos de los SKU seleccionados." });
        await agregados.GuardarNuevosAsync(input.Agregados, User.Identity?.Name ?? "", ct, EsCatalogoMaquila(tipoPlan));
        return Json(new { mensaje = $"Se guardaron {input.Agregados.Count} SKU para las próximas publicaciones." });
    });

    [Authorize]
    [HttpPost("Operaciones/DestinosDiarios/EliminarAgregadoJson")]
    public Task<IActionResult> EliminarAgregadoJson([FromBody] PlanDiarioAgregadoJsonEliminar? input, CancellationToken ct,
        [FromQuery] string? tipoPlan = null) => EjecutarAsync(async () =>
    {
        if (input is null || !ModelState.IsValid) return BadRequest(new { mensaje = "Selecciona el agregado que quieres eliminar." });
        await agregados.EliminarAsync(input, User.Identity?.Name ?? "", ct, EsCatalogoMaquila(tipoPlan));
        return Json(new { mensaje = "Agregado eliminado de las próximas publicaciones." });
    });

    [Authorize]
    [HttpPost("Operaciones/DestinosDiarios/EliminarAgregadosJson")]
    public Task<IActionResult> EliminarAgregadosJson([FromBody] PlanDiarioAgregadosJsonEliminar? input, CancellationToken ct,
        [FromQuery] string? tipoPlan = null) => EjecutarAsync(async () =>
    {
        if (input is null || !ModelState.IsValid) return BadRequest(new { mensaje = "Selecciona los SKU que quieres eliminar." });
        await agregados.EliminarSeleccionAsync(input.Agregados, User.Identity?.Name ?? "", ct, EsCatalogoMaquila(tipoPlan));
        var cantidad = input.Agregados.Count;
        return Json(new { mensaje = cantidad == 1 ? "Se eliminó 1 SKU de las próximas publicaciones."
            : $"Se eliminaron {cantidad} SKU de las próximas publicaciones." });
    });

    private static bool EsCatalogoMaquila(string? tipoPlan)
        => tipoPlan is not null && PlaneadorPlanDiarioDestinosPublicacionService.NormalizarTipo(tipoPlan) == PlanDiarioDestinosTipoPlan.Maquila;

    [Authorize(AuthenticationSchemes = DestinosDiariosLecturaHandler.Consulta)]
    [HttpGet("api/planeador/destinos-diarios")]
    public Task<IActionResult> Consultar(string? fecha, string? tipoPlan, int? revision, CancellationToken ct) => EjecutarAsync(async () =>
    {
        if (!ModelState.IsValid) return BadRequest(new { mensaje = "Revisa los parámetros de la consulta." });
        var (dia, tipo) = PlaneadorPlanDiarioDestinosPublicacionService.ValidarDia(fecha, tipoPlan);
        var json = await service.ConsultarAsync(dia, tipo, revision, ct);
        return json is null
            ? NotFound(new { mensaje = "Todavía no hay una publicación para esa fecha, tipo de plan y revisión." })
            : Content(json, "application/json; charset=utf-8");
    });

    private async Task<IActionResult> EjecutarAsync(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (ArgumentException ex) { return BadRequest(new { mensaje = ex.Message }); }
        catch (PlanDiarioCatalogoValidacionException ex) { return BadRequest(new { mensaje = ex.Message }); }
        catch (PlanDiarioCatalogoConflictoException ex) { return Conflict(new { mensaje = ex.Message }); }
        catch (PlanDiarioDestinosPublicacionNoInstaladaException ex) { return StatusCode(503, new { mensaje = ex.Message }); }
        catch (PlanDiarioDestinosReplicaException ex)
        {
            logger.LogError(ex, "Error al replicar la publicación de destinos diarios.");
            return StatusCode(503, new { mensaje = ex.Message });
        }
        catch (KeyNotFoundException ex) { return NotFound(new { mensaje = ex.Message }); }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { return StatusCode(499); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error en la publicación de destinos diarios.");
            return StatusCode(503, new { mensaje = "No se pudo consultar o publicar los destinos del día. Intenta nuevamente." });
        }
    }
}
