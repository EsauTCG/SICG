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
    [RevisarPermiso("LOGISTICA_PATIO", "LEER")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class Patio3DController : Controller
    {
        private readonly string _connection;
        public Patio3DController(IConfiguration config) => _connection = config.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Falta DefaultConnection.");
        [HttpGet] public IActionResult Index() => View();
        [HttpGet]
        public async Task<IActionResult> Datos(CancellationToken ct)
        {
            const string sql = @"
DECLARE @Ahora datetime2(0) = SYSDATETIME();
DECLARE @Hoy date = CONVERT(date,@Ahora);
SELECT v.PaseAccesoId,v.FolioTransporte,v.Planta,v.Fletera,v.Operador,v.PlacasTracto,v.NumeroEconomico,v.NumeroCaja,
 v.Destino,v.FechaProgramada,v.FechaEntrada,v.FechaSalida,a.Codigo AS Anden,p.AndenId,p.FechaAsignacionAnden,p.FechaColocacionAnden,
 v.Estatus,v.MinutosPermanencia,v.MinutosRetraso,v.Cancelado,v.CanceladoFletera
FROM dbo.vw_LogisticaPatio v JOIN dbo.LogisticaFolio f ON f.Id=v.LogisticaFolioId
JOIN dbo.LogisticaPaseAcceso p ON p.Id=v.PaseAccesoId
LEFT JOIN dbo.LogisticaAnden a ON a.Id=p.AndenId AND a.Planta=p.PlantaIngreso
WHERE v.Planta IN ('PLANTA 1','TIF 776') AND (
 (v.FechaEntrada IS NOT NULL AND v.FechaSalida IS NULL AND v.Estatus IN ('EN_PATIO','ANDEN_ASIGNADO','EN_ANDEN','EN_CARGA','CARGA_TERMINADA','SALIDA_AUTORIZADA'))
 OR (v.Estatus='GENERADO' AND v.FechaEntrada IS NULL AND v.FechaSalida IS NULL AND v.Cancelado=0 AND v.CanceladoFletera=0 AND f.TipoViaje='CONFIRMADO' AND LTRIM(RTRIM(f.Fletera))=LTRIM(RTRIM(v.Fletera)) AND v.VigenciaHasta>=@Ahora AND v.FechaProgramada<DATEADD(day,1,@Hoy))
 OR (v.Estatus='SALIDA' AND v.FechaSalida>=@Hoy AND v.FechaSalida<DATEADD(day,1,@Hoy)))
ORDER BY v.FechaProgramada,v.PaseAccesoId;
SELECT a.Id,a.Planta,a.Codigo,a.Nombre,p.Id AS Ocupante,p.Estatus AS EstadoOcupante FROM dbo.LogisticaAnden a LEFT JOIN dbo.LogisticaPaseAcceso p ON p.AndenId=a.Id AND p.FechaSalida IS NULL WHERE a.Activo=1 ORDER BY a.Planta,a.Orden,a.Codigo;
SELECT @Ahora;";
            var unidades=new List<object>(); var andenes=new List<object>();
            await using var cn=new SqlConnection(_connection); await cn.OpenAsync(ct);
            await using var cmd=new SqlCommand(sql,cn){CommandTimeout=10};
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            while(await rd.ReadAsync(ct))
            {
                string S(string k)=>rd[k]==DBNull.Value?"":Convert.ToString(rd[k])??"";
                DateTime? D(string k)=>rd[k]==DBNull.Value?null:(DateTime?)Convert.ToDateTime(rd[k]);
                int? N(string k)=>rd[k]==DBNull.Value?null:(int?)Convert.ToInt32(rd[k]);
                unidades.Add(new {id=Convert.ToInt32(rd["PaseAccesoId"]),folio=S("FolioTransporte"),planta=S("Planta"),fletera=S("Fletera"),operador=S("Operador"),placas=S("PlacasTracto"),economico=S("NumeroEconomico"),caja=S("NumeroCaja"),destino=S("Destino"),programada=D("FechaProgramada"),entrada=D("FechaEntrada"),salida=D("FechaSalida"),anden=S("Anden"),andenId=N("AndenId"),asignacion=D("FechaAsignacionAnden"),colocacion=D("FechaColocacionAnden"),estatus=S("Estatus"),permanencia=N("MinutosPermanencia"),retraso=N("MinutosRetraso"),incidencia=Convert.ToBoolean(rd["Cancelado"])||Convert.ToBoolean(rd["CanceladoFletera"])});
            }
            await rd.NextResultAsync(ct);
            while(await rd.ReadAsync(ct)) andenes.Add(new {id=rd.GetInt32(0),planta=rd.GetString(1),codigo=rd.GetString(2),nombre=rd.GetString(3),ocupante=rd.IsDBNull(4)?(int?)null:rd.GetInt32(4),estado=rd.IsDBNull(5)?"":rd.GetString(5)});
            await rd.NextResultAsync(ct); await rd.ReadAsync(ct);
            return Json(new {ok=true,ahora=rd.GetDateTime(0),unidades,andenes});
        }
    }
}
