using System;
using System.Linq;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Dapper;

namespace Plataforma_CG.Controllers
{
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class LogisticaCompartidosController : Controller
    {
        private readonly string _cs;
        public LogisticaCompartidosController(IConfiguration config) =>
            _cs = config.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Falta DefaultConnection.");

        private sealed class UsuarioActual
        {
            public int VendedorId { get; set; }
            public string Usuario { get; set; } = "";
        }
        public sealed class CompartirRequest
        {
            public int FolioId { get; set; }
            public int[]? VendedorIds { get; set; }
        }
        private async Task<UsuarioActual?> ResolverAsync(SqlConnection cn, SqlTransaction tx, CancellationToken ct)
        {
            var login = (User.Identity?.Name ?? "").Trim();
            if (login.Length == 0) return null;
            var corto = login.Split('\\').Last();
            var correo = corto.Contains('@') ? corto : corto + "@carnesg.net";
            var rows = (await cn.QueryAsync<UsuarioActual>(new CommandDefinition(@"
SELECT TOP (2) Usuario, ISNULL(VendedorId,0) VendedorId
FROM dbo.UsuarioSQL WHERE Activo=1 AND
(Usuario IN (@login,@corto,@correo) OR LTRIM(RTRIM(Nombre))=@login);",
                new { login,corto,correo },tx,cancellationToken:ct))).ToList();
            return rows.Count == 1 && rows[0].VendedorId > 0 ? rows[0] : null;
        }
        private static Task<int> BloquearFolioAsync(SqlConnection cn, SqlTransaction tx, int folioId, int vendedorId, CancellationToken ct) =>
            cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(*) FROM dbo.LogisticaFolio WITH (UPDLOCK,HOLDLOCK)
WHERE Id=@folioId AND VendedorId=@vendedorId AND Cancelado=0 AND CanceladoFletera=0
AND EstatusLogistico NOT IN ('CANCELADO','FLETERA CANCELADA');",new {folioId,vendedorId},tx,cancellationToken:ct));

        [HttpGet]
        public async Task<IActionResult> Consultar(int folioId, CancellationToken ct)
        {
            if(folioId <= 0) return BadRequest(new {ok=false,mensaje="Folio inválido."});
            await using var cn = new SqlConnection(_cs);
            await cn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
            var u = await ResolverAsync(cn,tx,ct);
            if(u == null || await BloquearFolioAsync(cn,tx,folioId,u.VendedorId,ct)!=1) return StatusCode(403,new {ok=false,mensaje="Solo el vendedor propietario puede compartir este folio activo."});
            var vendedores = await cn.QueryAsync(new CommandDefinition(@"
WITH v AS (
 SELECT VendedorId, MAX(NULLIF(LTRIM(RTRIM(Nombre)),'')) Nombre
 FROM dbo.UsuarioSQL WHERE Activo=1 AND VendedorId>0 AND VendedorId<>@propietario GROUP BY VendedorId
), c AS (
 SELECT VendedorId, MAX(NULLIF(LTRIM(RTRIM(VendedorNombre)),'')) Nombre
 FROM dbo.ClienteSap WHERE VendedorId>0 GROUP BY VendedorId
)
SELECT v.VendedorId AS id, COALESCE(c.Nombre,v.Nombre,CONCAT('Vendedor ',v.VendedorId)) AS nombre,
 CAST(ISNULL(fc.Activo,0) AS bit) AS activo
FROM v LEFT JOIN c ON c.VendedorId=v.VendedorId
LEFT JOIN dbo.LogisticaFolioCompartido fc ON fc.LogisticaFolioId=@folioId AND fc.VendedorId=v.VendedorId
ORDER BY nombre;",new {folioId,propietario=u.VendedorId},tx,cancellationToken:ct));
            await tx.CommitAsync(ct);
            return Json(new {ok=true,vendedores});
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Guardar([FromBody] CompartirRequest model, CancellationToken ct)
        {
            if(model == null || model.FolioId<=0 || model.VendedorIds==null || model.VendedorIds.Length>500 || model.VendedorIds.Any(x=>x<=0))
                return BadRequest(new {ok=false,mensaje="Solicitud inválida."});
            var ids=model.VendedorIds.Distinct().ToArray();
            await using var cn=new SqlConnection(_cs);
            await cn.OpenAsync(ct);
            await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(ct);
            var u=await ResolverAsync(cn,tx,ct);
            if(u==null || await BloquearFolioAsync(cn,tx,model.FolioId,u.VendedorId,ct)!=1)
                return StatusCode(403,new {ok=false,mensaje="Solo el vendedor propietario puede compartir este folio activo."});
            if(ids.Contains(u.VendedorId)) return BadRequest(new {ok=false,mensaje="No puedes invitar al propietario."});
            if(ids.Length>0)
            {
                var validos=await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"SELECT COUNT(DISTINCT VendedorId) FROM dbo.UsuarioSQL WHERE Activo=1 AND VendedorId IN @ids;",new {ids},tx,cancellationToken:ct));
                if(validos!=ids.Length) return BadRequest(new {ok=false,mensaje="Hay vendedores sin usuario activo. Actualiza la lista."});
            }
            var args=new {folioId=model.FolioId,ids,usuario=u.Usuario};
            // El bloqueo del folio serializa estos cambios con el guardado de pedidos.
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.LogisticaFolioCompartido SET Activo=0, UsuarioRevoca=@usuario,FechaRevocacion=SYSDATETIME()
WHERE LogisticaFolioId=@folioId AND Activo=1"+(ids.Length>0?" AND VendedorId NOT IN @ids;":";"),args,tx,cancellationToken:ct));
            foreach(var id in ids)
                await cn.ExecuteAsync(new CommandDefinition(@"
IF EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido WHERE LogisticaFolioId=@folioId AND VendedorId=@id)
BEGIN
 UPDATE dbo.LogisticaFolioCompartido SET Activo=1,UsuarioInvita=@usuario,FechaInvitacion=SYSDATETIME(),UsuarioRevoca=NULL,FechaRevocacion=NULL
 WHERE LogisticaFolioId=@folioId AND VendedorId=@id AND Activo=0;
END
ELSE INSERT dbo.LogisticaFolioCompartido(LogisticaFolioId,VendedorId,UsuarioInvita) VALUES(@folioId,@id,@usuario);",new {folioId=model.FolioId,id,usuario=u.Usuario},tx,cancellationToken:ct));
            await tx.CommitAsync(ct);
            return Json(new {ok=true,mensaje="Invitados actualizados."});
        }
    }
}
