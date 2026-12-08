using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using Plataforma_CG.Filters;
using Plataforma_CG.Models;
using System.Data;

namespace Plataforma_CG.Controllers
{
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class CasetaEntradaController : Controller
    {
        private readonly AppDbContext _db;
        private readonly string _conn;
        public CasetaEntradaController(AppDbContext db, IConfiguration config)
        {
            _db = db;
            _conn = config.GetConnectionString("DefaultConnection") ?? "";
        }

        public sealed class EntradaRequest
        {
            public Guid CodigoAcceso { get; set; }
            public bool DatosVerificados { get; set; }
        }

        private async Task<int?> UsuarioAsync(CancellationToken ct)
        {
            var login = (User.Identity?.Name ?? "").Trim();
            if (login.Length == 0) return null;
            var corto = login.Contains("\\") ? login.Split('\\').Last().Trim() : login;
            var correo = corto.Contains("@") ? corto : corto + "@carnesg.net";
            var claves = new[] { login, corto, correo };
            var ids = await _db.UsuarioSQL.AsNoTracking()
                .Where(u => u.Activo && (claves.Contains(u.Usuario.Trim()) || claves.Contains(u.Nombre.Trim())))
                .Select(u => u.Id).Take(2).ToListAsync(ct);
            return ids.Count == 1 ? ids[0] : null;
        }

        private IActionResult Error(string mensaje, int status = 400)
            => StatusCode(status, new { ok = false, mensaje });

        // Se exige una sola planta activa por usuario. Nunca se toma la planta del QR
        // como autorización de la caseta.
        private static async Task<string?> PlantaAsync(SqlConnection cn, int usuario, CancellationToken ct)
        {
            using var cmd = new SqlCommand(@"SELECT TOP (2) Planta
FROM dbo.LogisticaCasetaUsuario WHERE UsuarioId=@Usuario AND Activo=1", cn);
            cmd.Parameters.Add("@Usuario", SqlDbType.Int).Value = usuario;
            using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return null;
            var planta = rd.GetString(0);
            return await rd.ReadAsync(ct) ? null : planta;
        }

        private async Task<IActionResult> FichaAsync(SqlConnection cn, Guid codigo, string planta, CancellationToken ct)
        {
            using var cmd = new SqlCommand(@"
SELECT p.Id, f.Folio, p.Fletera, p.PlantaIngreso, p.Operador, p.PlacasTracto,
p.NumeroEconomico, p.NumeroCaja, p.PlacasCaja, p.FechaProgramada,
p.VigenciaHasta, p.Observaciones, p.Estatus, p.FechaEntrada,
CASE
 WHEN p.Estatus <> 'GENERADO' THEN 'Pase ya utilizado o cancelado.'
 WHEN f.Cancelado=1 OR f.CanceladoFletera=1 THEN 'Transporte cancelado.'
 WHEN ISNULL(f.TipoViaje,'') <> 'CONFIRMADO' THEN 'Viaje no confirmado.'
 WHEN NULLIF(LTRIM(RTRIM(f.Fletera)),'') IS NULL
   OR LTRIM(RTRIM(f.Fletera)) <> LTRIM(RTRIM(p.Fletera)) THEN 'Fletera modificada.'
 WHEN p.VigenciaHasta < SYSDATETIME() THEN 'Pase vencido.'
 WHEN DATEADD(HOUR,-4,p.FechaProgramada) > SYSDATETIME() THEN 'Fuera del horario permitido.'
 ELSE '' END AS Bloqueo
FROM dbo.LogisticaPaseAcceso p
JOIN dbo.LogisticaFolio f ON f.Id=p.LogisticaFolioId
WHERE p.CodigoAcceso=@Codigo AND p.PlantaIngreso=@Planta;",cn);
            cmd.Parameters.Add("@Codigo",SqlDbType.UniqueIdentifier).Value=codigo;
            cmd.Parameters.Add("@Planta",SqlDbType.NVarChar,20).Value=planta;
            using var rd=await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return Error("Pase no encontrado o corresponde a otra planta.",404);
            string Texto(string col) => rd[col]?.ToString() ?? "";
            string Fecha(string col) => rd[col] == DBNull.Value ? "" : Convert.ToDateTime(rd[col]).ToString("dd/MM/yyyy HH:mm");
            var bloqueo=Texto("Bloqueo");
            return Ok(new {
                ok=true, folioAcceso=$"ACC-{Convert.ToInt32(rd["Id"]):D8}",
                folioTransporte=Texto("Folio"), fletera=Texto("Fletera"), planta=Texto("PlantaIngreso"),
                operador=Texto("Operador"), placasTracto=Texto("PlacasTracto"), numeroEconomico=Texto("NumeroEconomico"),
                numeroCaja=Texto("NumeroCaja"), placasCaja=Texto("PlacasCaja"),
                fechaProgramada=Fecha("FechaProgramada"), vigenciaHasta=Fecha("VigenciaHasta"),
                observaciones=Texto("Observaciones"), estatus=Texto("Estatus"), fechaEntrada=Fecha("FechaEntrada"),
                puedeEntrar=bloqueo.Length==0, mensaje=bloqueo.Length==0 ? "Verifique los datos antes de autorizar." : (Texto("Estatus")=="EN_PATIO" ? "Entrada ya registrada." : bloqueo)
            });
        }

        [HttpGet]
        [RevisarPermiso("LOGISTICA_CASETA","LEER")]
        public async Task<IActionResult> Consultar(string token, CancellationToken ct)
        {
            if (!Guid.TryParseExact(token,"D",out var codigo)) return Error("Código de entrada inválido.");
            var usuario=await UsuarioAsync(ct);
            if (!usuario.HasValue) return Error("Usuario no identificado.",403);
            await using var cn=new SqlConnection(_conn);
            await cn.OpenAsync(ct);
            var planta=await PlantaAsync(cn,usuario.Value,ct);
            if (planta==null) return Error("Configure una sola planta activa para este usuario de caseta.",403);
            return await FichaAsync(cn,codigo,planta,ct);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RevisarPermiso("LOGISTICA_CASETA","ESCRIBIR")]
        public async Task<IActionResult> Registrar([FromBody] EntradaRequest model,CancellationToken ct)
        {
            if (model==null || model.CodigoAcceso==Guid.Empty || !model.DatosVerificados)
                return Error("Confirme los datos físicos de la unidad.");
            var usuario=await UsuarioAsync(ct);
            if (!usuario.HasValue) return Error("Usuario no identificado.",403);
            await using var cn=new SqlConnection(_conn);
            await cn.OpenAsync(ct);
            var planta=await PlantaAsync(cn,usuario.Value,ct);
            if (planta==null) return Error("Configure una sola planta activa para este usuario de caseta.",403);
            try
            {
                // Bloqueo del folio y validación de viaje confirmado en la misma transacción
                // que el SP existente. El SP revalida usuario, planta, vigencia y estado.
                using var cmd=new SqlCommand(@"
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @FolioId int;
 SELECT @FolioId=LogisticaFolioId FROM dbo.LogisticaPaseAcceso WHERE CodigoAcceso=@Codigo;
 IF NOT EXISTS (SELECT 1 FROM dbo.LogisticaFolio WITH (UPDLOCK,HOLDLOCK)
 WHERE Id=@FolioId AND TipoViaje='CONFIRMADO')
 THROW 51012,'El viaje no está confirmado.',1;
 EXEC dbo.Logistica_RegistrarEntradaPatio @CodigoAcceso=@Codigo,
 @UsuarioId=@Usuario,@Planta=@Planta,@Observaciones=N'Datos físicos verificados en caseta';
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;",cn);
                cmd.Parameters.Add("@Codigo",SqlDbType.UniqueIdentifier).Value=model.CodigoAcceso;
                cmd.Parameters.Add("@Usuario",SqlDbType.Int).Value=usuario.Value;
                cmd.Parameters.Add("@Planta",SqlDbType.NVarChar,20).Value=planta;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch(SqlException ex) when(ex.Number>=51001 && ex.Number<=51012)
            {
                return Error(ex.Message,409);
            }
            return await FichaAsync(cn,model.CodigoAcceso,planta,ct);
        }
    }
}
