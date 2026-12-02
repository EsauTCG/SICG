using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Plataforma_CG.Filters;
using Plataforma_CG.Services;

namespace Plataforma_CG.Controllers;

[Route("CartaPorteCatalogos")]
public sealed class CpSapCatalogController : Controller
{
    private readonly CpSapCatalogService _catalogos;
    public CpSapCatalogController(CpSapCatalogService catalogos) => _catalogos = catalogos;

    // Solo lectura; el trabajador automatico realiza la sincronizacion internamente.
    [HttpGet("Buscar")]
    [RevisarPermiso("ENTREGAS_SAP", "LEER")]
    public async Task<IActionResult> Buscar(
        string empresa, string tipo, string q = "", int pagina = 1,
        int tamanoPagina = 50, string ubicacion = "")
    {
        try
        {
            var json = await _catalogos.BuscarJsonAsync(
                empresa, tipo, q, HttpContext.RequestAborted,
                pagina, tamanoPagina, ubicacion);
            return Content(json, "application/json");
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
