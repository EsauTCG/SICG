using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Plataforma_CG.Data;
using Plataforma_CG.Filters;
using Plataforma_CG.Models;

namespace Plataforma_CG.Controllers
{
    [Authorize]
    public class LogisticaNotificacionesController : Controller
    {
        private readonly AppDbContext _db;
        private readonly string _conn;
        public LogisticaNotificacionesController(AppDbContext db, IConfiguration config)
        {
            _db = db;
            _conn = config.GetConnectionString("DefaultConnection") ?? "";
        }

        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> Recientes(CancellationToken ct)
        {
            var login = (User.Identity?.Name ?? "").Trim();
            if (login.Length == 0) return Unauthorized();
            var username = login.Split('\\').Last();
            var email = username.Contains("@") ? username : username + "@carnesg.net";
            var usuarios = await _db.UsuarioSQL.AsNoTracking()
                .Where(u => u.Activo && (u.Usuario == login || u.Usuario == username || u.Usuario == email || u.Nombre == login || u.Nombre == username))
                .Select(u => u.Id).Take(2).ToListAsync(ct);
            if (usuarios.Count != 1) return StatusCode(403);
            var (leer, _, _) = await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, new[] { login, username, email }, "LOGISTICA_NOTIFICACIONES");
            if (!leer) return StatusCode(403);
            // Solo lectura. No modifica folios, documentos ni SAP.
            const string sql = @"
DECLARE @Desde datetime2 = DATEADD(HOUR,-24,SYSDATETIME());
WITH Eventos AS (
 SELECT CONCAT('SOL-',f.Id) AS clave, 'SOLICITUD' AS tipo,
        f.FechaRegistro AS fecha, f.Id AS folioId, f.Folio AS folio,
        f.Destino AS destino, f.Vendedor AS vendedor,
        f.CargaSolicitadaKg AS kg, f.FechaEmbarque AS embarque,
        f.TipoViaje AS detalle, f.UsuarioRegistro AS usuario
 FROM dbo.LogisticaFolio f WHERE f.FechaRegistro >= @Desde
 UNION ALL
 SELECT CONCAT('DOC-',d.Id), CASE WHEN d.TipoDocumento='OV' THEN 'PEDIDO' ELSE 'DOCUMENTO' END,
        d.FechaRegistro, f.Id,f.Folio,f.Destino,f.Vendedor,d.Kg,f.FechaEmbarque,
        CONCAT(d.TipoDocumento, ' ', d.DocumentoConsecutivo), d.UsuarioRegistro
 FROM dbo.LogisticaFolioDocumento d JOIN dbo.LogisticaFolio f ON f.Id=d.LogisticaFolioId
 WHERE d.FechaRegistro >= @Desde AND d.Activo=1
 UNION ALL
 SELECT CONCAT('FLE-',f.Id), 'FLETERA', f.FechaAsignacionFletera,
        f.Id,f.Folio,f.Destino,f.Vendedor,CAST(NULL AS decimal(18,2)),f.FechaEmbarque,
        f.Fletera,f.UsuarioAsignacionFletera
 FROM dbo.LogisticaFolio f WHERE f.FechaAsignacionFletera >= @Desde
 AND f.Cancelado=0 AND f.CanceladoFletera=0 AND NULLIF(LTRIM(RTRIM(f.Fletera)),'') IS NOT NULL
)
SELECT TOP (200) clave,tipo,CONVERT(varchar(19),fecha,126) AS fecha,folioId,folio,destino,vendedor,kg,
 CONVERT(varchar(10),embarque,23) AS embarque,detalle,usuario
FROM Eventos ORDER BY fecha DESC,clave DESC;";
            await using var cn = new SqlConnection(_conn);
            await cn.OpenAsync(ct);
            var eventos = (await cn.QueryAsync(new CommandDefinition(sql, cancellationToken: ct))).ToList();
            return Json(new { ok = true, eventos });
        }
    }
}
