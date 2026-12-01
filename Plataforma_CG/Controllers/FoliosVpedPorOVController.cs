using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Plataforma_CG.Controllers
{
    // Endpoint exclusivo de lectura para la columna "Folio VPED"
    // de la vista de Ordenes de venta. No realiza operaciones en SAP.
    [Authorize]
    [Route("Comercial")]
    public sealed class FoliosVpedPorOVController : Controller
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger<FoliosVpedPorOVController> _logger;

        public FoliosVpedPorOVController(
            IConfiguration configuration,
            ILogger<FoliosVpedPorOVController> logger)
        {
            _configuration = configuration;
            _logger = logger;
        }

        public sealed class FolioVpedResult
        {
            public string PedidoVPED { get; set; } = "";
        }

        [HttpGet("FoliosVpedPorOV")]
        public async Task<IActionResult> FoliosVpedPorOV([FromQuery] string consecutivoOV)
        {
            if (string.IsNullOrWhiteSpace(consecutivoOV))
                return BadRequest(new { ok = false, msg = "Falta consecutivoOV." });

            var cs = _configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(cs))
                return StatusCode(500, new { ok = false, msg = "No está configurada la conexión SQL de SIGO." });

            const string sql = @"
SELECT DISTINCT
    LTRIM(RTRIM(SE.Pedido)) AS PedidoVPED
FROM dbo.Subpedido SP
INNER JOIN dbo.SurtidoEncabezado SE
    ON TRY_CONVERT(BIGINT, NULLIF(LTRIM(RTRIM(SP.U_DocMeat)), '')) = SE.SolicitudSurtidoId
   AND UPPER(LTRIM(RTRIM(SP.Cliente))) = UPPER(LTRIM(RTRIM(SE.CodigoSap)))
WHERE UPPER(LTRIM(RTRIM(SP.ConsecutivoOV))) = UPPER(LTRIM(RTRIM(@ConsecutivoOV)))
  AND SE.Pedido IS NOT NULL
  AND LTRIM(RTRIM(SE.Pedido)) <> ''
ORDER BY PedidoVPED;";

            try
            {
                using var cn = new SqlConnection(cs);
                var rows = await cn.QueryAsync<FolioVpedResult>(sql,
                    new { ConsecutivoOV = consecutivoOV.Trim() });
                return Ok(rows.ToList());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error consultando VPED para ConsecutivoOV={ConsecutivoOV}", consecutivoOV);
                return StatusCode(500, new { ok = false, msg = "No se pudo recuperar el folio VPED." });
            }
        }
    }
}
