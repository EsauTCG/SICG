using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Plataforma_CG.Filters;
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace Plataforma_CG.Controllers
{
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class CasetaAndenesController : Controller
    {
        private readonly string _connection;
        public CasetaAndenesController(IConfiguration config) => _connection = config.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Falta DefaultConnection.");
        public sealed class MovimientoRequest
        {
            public int PaseAccesoId { get; set; }
            public int AndenId { get; set; }
            public string Accion { get; set; } = "";
        }
        private async Task<int?> UsuarioAsync(SqlConnection cn, CancellationToken ct)
        {
            var login = (User.Identity?.Name ?? "").Trim();
            if (login.Length == 0) return null;
            using var cmd = new SqlCommand(@"SELECT TOP (2) Id FROM dbo.UsuarioSQL WHERE Activo=1 AND (LTRIM(RTRIM(Usuario))=@Login OR LTRIM(RTRIM(Nombre))=@Login);", cn);
            cmd.Parameters.Add("@Login", SqlDbType.NVarChar, 200).Value = login;
            using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return null;
            int id = rd.GetInt32(0);
            return await rd.ReadAsync(ct) ? null : id;
        }
        private IActionResult Error(string msg, int status=400) => StatusCode(status,new {ok=false,mensaje=msg});

        [HttpGet]
        [RevisarPermiso("LOGISTICA_ANDENES", "LEER")]
        public async Task<IActionResult> Datos(CancellationToken ct)
        {
            await using var cn = new SqlConnection(_connection); await cn.OpenAsync(ct);
            var usuario = await UsuarioAsync(cn,ct);
            if (!usuario.HasValue) return Error("Usuario no identificado.",403);
            const string sql = @"
SELECT DISTINCT Planta FROM dbo.LogisticaCasetaUsuario WHERE UsuarioId=@Usuario AND Activo=1 ORDER BY Planta;
SELECT a.Id,a.Planta,a.Codigo,a.Nombre,p.Id AS Ocupante
FROM dbo.LogisticaAnden a
LEFT JOIN dbo.LogisticaPaseAcceso p ON p.AndenId=a.Id AND p.FechaSalida IS NULL
WHERE a.Activo=1 AND EXISTS(SELECT 1 FROM dbo.LogisticaCasetaUsuario c WHERE c.UsuarioId=@Usuario AND c.Activo=1 AND c.Planta=a.Planta)
ORDER BY a.Planta,a.Orden,a.Codigo;
SELECT p.Id,p.PlantaIngreso,p.Fletera,p.Operador,p.PlacasTracto,p.Estatus,p.AndenId,a.Codigo,f.Folio,p.FechaEntrada,p.FechaColocacionAnden
FROM dbo.LogisticaPaseAcceso p JOIN dbo.LogisticaFolio f ON f.Id=p.LogisticaFolioId
LEFT JOIN dbo.LogisticaAnden a ON a.Id=p.AndenId
WHERE p.FechaEntrada IS NOT NULL AND p.FechaSalida IS NULL AND p.Estatus IN ('EN_PATIO','ANDEN_ASIGNADO','EN_ANDEN','EN_CARGA','CARGA_TERMINADA','SALIDA_AUTORIZADA')
AND EXISTS(SELECT 1 FROM dbo.LogisticaCasetaUsuario c WHERE c.UsuarioId=@Usuario AND c.Activo=1 AND c.Planta=p.PlantaIngreso)
ORDER BY p.FechaEntrada,p.Id;";
            using var cmd = new SqlCommand(sql,cn); cmd.Parameters.Add("@Usuario",SqlDbType.Int).Value=usuario.Value;
            var plantas=new List<string>(); var andenes=new List<object>(); var unidades=new List<object>();
            using var rd=await cmd.ExecuteReaderAsync(ct);
            while(await rd.ReadAsync(ct)) plantas.Add(rd.GetString(0));
            if(plantas.Count==0) return Error("No tiene plantas de Caseta asignadas.",403);
            await rd.NextResultAsync(ct);
            while(await rd.ReadAsync(ct)) andenes.Add(new {id=rd.GetInt32(0),planta=rd.GetString(1),codigo=rd.GetString(2),nombre=rd.GetString(3),ocupante=rd.IsDBNull(4)?(int?)null:rd.GetInt32(4)});
            await rd.NextResultAsync(ct);
            while(await rd.ReadAsync(ct)) unidades.Add(new {id=rd.GetInt32(0),planta=rd.GetString(1),fletera=rd.GetString(2),operador=rd.GetString(3),placas=rd.GetString(4),estatus=rd.GetString(5),andenId=rd.IsDBNull(6)?(int?)null:rd.GetInt32(6),anden=rd.IsDBNull(7)?"":rd.GetString(7),folio=rd.GetString(8),entrada=rd.GetDateTime(9),colocacion=rd.IsDBNull(10)?(DateTime?)null:rd.GetDateTime(10)});
            return Json(new {ok=true,plantas,andenes,unidades});
        }
        [HttpPost]
        [ValidateAntiForgeryToken]
        [RevisarPermiso("LOGISTICA_ANDENES", "ESCRIBIR")]
        public async Task<IActionResult> Registrar([FromBody] MovimientoRequest model,CancellationToken ct)
        {
            if(model==null || model.PaseAccesoId<=0 || model.AndenId<=0 || (model.Accion!="ASIGNAR" && model.Accion!="CONFIRMAR")) return Error("Movimiento inválido.");
            await using var cn=new SqlConnection(_connection); await cn.OpenAsync(ct);
            var usuario=await UsuarioAsync(cn,ct); if(!usuario.HasValue) return Error("Usuario no identificado.",403);
            try
            {
                using var cmd=new SqlCommand("dbo.Logistica_GestionarAnden",cn){CommandType=CommandType.StoredProcedure};
                cmd.Parameters.Add("@PaseAccesoId",SqlDbType.Int).Value=model.PaseAccesoId;
                cmd.Parameters.Add("@AndenId",SqlDbType.Int).Value=model.AndenId;
                cmd.Parameters.Add("@UsuarioId",SqlDbType.Int).Value=usuario.Value;
                cmd.Parameters.Add("@Accion",SqlDbType.VarChar,20).Value=model.Accion;
                using var rd=await cmd.ExecuteReaderAsync(ct);
                if(!await rd.ReadAsync(ct) || !Convert.ToBoolean(rd["Ok"])) return Error("Movimiento no confirmado.",409);
                return Ok(new {ok=true,mensaje=Convert.ToString(rd["Mensaje"])});
            }
            catch(SqlException ex) when(ex.Number>=51221 && ex.Number<=51231) {return Error(ex.Message,409);}
            catch(SqlException ex) when(ex.Number==2601 || ex.Number==2627 || ex.Number==1205) {return Error("El andén cambió de disponibilidad. Actualice y vuelva a intentar.",409);}
        }
    }
}
