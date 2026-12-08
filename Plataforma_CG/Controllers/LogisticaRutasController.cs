using System;
using System.Data;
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
    public class LogisticaRutasController : Controller
    {
        private readonly AppDbContext _db;
        private readonly string _conn;
        public LogisticaRutasController(AppDbContext db, IConfiguration config)
        {
            _db = db;
            _conn = config.GetConnectionString("DefaultConnection") ?? "";
        }

        // Permiso independiente, resuelto mediante el mecanismo de perfiles de SIGO.
        private async Task<(bool Leer, bool Escribir, bool Eliminar)> Permisos(CancellationToken ct)
        {
            var login = (User.Identity?.Name ?? "").Trim();
            if (login.Length == 0) return (false, false, false);
            var username = login.Split('\\').Last();
            var email = username.Contains("@") ? username : username + "@carnesg.net";
            var usuarios = await _db.UsuarioSQL.AsNoTracking()
                .Where(u => u.Activo && (u.Usuario == login || u.Usuario == username || u.Usuario == email || u.Nombre == login || u.Nombre == username))
                .Select(u => u.Id).Take(2).ToListAsync(ct);
            if (usuarios.Count != 1) return (false, false, false);
            var (leer, escribir, eliminar) = await PermisosHelper.ObtenerPermisoEfectivoAsync(_db, new[] { login, username, email }, "LOGISTICA_RUTAS");
            return (leer, escribir, eliminar);
        }
        private IActionResult Denegado() => StatusCode(403, new { ok = false, mensaje = "No tienes permiso para esta operación." });
        private IActionResult Error(string mensaje) => BadRequest(new { ok = false, mensaje });

        [HttpGet]
        public async Task<IActionResult> ObtenerPermisos(CancellationToken ct)
        {
            var p = await Permisos(ct);
            return Json(new { ok = true, puedeLeer = p.Leer,
                puedeEscribir = p.Leer && p.Escribir,
                puedeEliminar = p.Leer && p.Eliminar });
        }

        [HttpGet]
        public async Task<IActionResult> Catalogo(CancellationToken ct)
        {
            var p = await Permisos(ct);
            if (!p.Leer) return Denegado();
            await using var cn = new SqlConnection(_conn);
            await cn.OpenAsync(ct);
            var vendedores = (await cn.QueryAsync(new CommandDefinition(@"
SELECT v.VendedorId AS vendedorId, COALESCE(MAX(NULLIF(LTRIM(RTRIM(c.VendedorNombre)),'')), CONCAT('Vendedor ',v.VendedorId)) AS nombre
FROM (SELECT VendedorId FROM dbo.ClienteSap WHERE VendedorId > 0 UNION SELECT VendedorId FROM dbo.LogisticaRutaAsignacion WHERE Tipo='VENDEDOR' AND VendedorId > 0) v
LEFT JOIN dbo.ClienteSap c ON c.VendedorId=v.VendedorId GROUP BY v.VendedorId ORDER BY nombre;", cancellationToken:ct))).ToList();
            var rutas = (await cn.QueryAsync(new CommandDefinition("SELECT Id AS rutaId, Nombre AS nombre FROM dbo.LogisticaRuta WHERE Activo=1 ORDER BY Nombre", cancellationToken:ct))).ToList();
            var asignaciones = (await cn.QueryAsync(new CommandDefinition(@"
SELECT a.Id AS id, a.VendedorId AS vendedorId, r.Id AS rutaId, r.Nombre AS nombre, a.Activo AS activo, r.Activo AS rutaActiva
FROM dbo.LogisticaRutaAsignacion a JOIN dbo.LogisticaRuta r ON r.Id=a.RutaId WHERE a.Tipo='VENDEDOR' ORDER BY r.Nombre;", cancellationToken:ct))).ToList();
            return Json(new { ok=true, vendedores, rutas, asignaciones, puedeEscribir=p.Escribir, puedeEliminar=p.Eliminar });
        }

        public sealed class GuardarRequest
        {
            public int Id { get; set; }
            public int VendedorId { get; set; }
            public string? Nombre { get; set; }
        }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Guardar([FromBody] GuardarRequest model, CancellationToken ct)
        {
            var p = await Permisos(ct);
            if (!p.Leer || !p.Escribir) return Denegado();
            if (model == null || model.Id < 0 || model.VendedorId <= 0) return Error("Selecciona un vendedor válido.");
            var nombre = (model.Nombre ?? "").Trim().ToUpperInvariant();
            if (nombre.Length == 0 || nombre.Length > 200) return Error("Captura una ruta de 1 a 200 caracteres.");
            await using var cn = new SqlConnection(_conn);
            await cn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            CommandDefinition Cmd(string sql, object args) => new CommandDefinition(sql,args,tx,cancellationToken:ct);
            var args = new { model.Id, model.VendedorId, Nombre=nombre };
            if (await cn.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM dbo.ClienteSap WHERE VendedorId=@VendedorId",args)) == 0)
                return Error("El vendedor no existe en ClienteSap.");
            int? anterior = null;
            if (model.Id > 0)
            {
                anterior = await cn.QuerySingleOrDefaultAsync<int?>(Cmd("SELECT RutaId FROM dbo.LogisticaRutaAsignacion WITH (UPDLOCK,HOLDLOCK) WHERE Id=@Id AND Tipo='VENDEDOR' AND VendedorId=@VendedorId AND Activo=1",args));
                if (!anterior.HasValue) return Error("La asignación cambió. Actualiza el catálogo.");
            }
            var ruta = await cn.QuerySingleOrDefaultAsync<int?>(Cmd("SELECT Id FROM dbo.LogisticaRuta WITH (UPDLOCK,HOLDLOCK) WHERE Nombre=@Nombre",args));
            if (ruta.HasValue && await cn.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM dbo.LogisticaRuta WHERE Id=@RutaId AND Activo=1",new { RutaId=ruta.Value })) == 0)
                return Error("La ruta general está inactiva. No se reactivará automáticamente.");
            if (anterior.HasValue && anterior != ruta && !p.Eliminar) return Denegado();
            if (!ruta.HasValue)
                ruta = await cn.ExecuteScalarAsync<int>(Cmd("INSERT dbo.LogisticaRuta(Nombre,Activo) OUTPUT INSERTED.Id VALUES(@Nombre,1)",args));
            var rel = new { model.Id, model.VendedorId, RutaId=ruta.Value };
            if (!p.Eliminar && await cn.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM dbo.LogisticaRutaAsignacion WHERE Tipo='VENDEDOR' AND VendedorId=@VendedorId AND RutaId=@RutaId AND Activo=0",rel)) > 0)
                return Denegado();
            // Reutilizar una asignación inactiva sin duplicar el catálogo.
            await cn.ExecuteAsync(Cmd(@"
IF EXISTS (SELECT 1 FROM dbo.LogisticaRutaAsignacion WITH (UPDLOCK,HOLDLOCK) WHERE Tipo='VENDEDOR' AND VendedorId=@VendedorId AND RutaId=@RutaId)
 UPDATE dbo.LogisticaRutaAsignacion SET Activo=1 WHERE Tipo='VENDEDOR' AND VendedorId=@VendedorId AND RutaId=@RutaId;
ELSE
 INSERT dbo.LogisticaRutaAsignacion(RutaId,Tipo,VendedorId,Canal,Activo) VALUES(@RutaId,'VENDEDOR',@VendedorId,NULL,1);
IF @Id>0 UPDATE dbo.LogisticaRutaAsignacion SET Activo=0 WHERE Id=@Id AND Tipo='VENDEDOR' AND VendedorId=@VendedorId AND RutaId<>@RutaId;",rel));
            await tx.CommitAsync(ct);
            return Json(new { ok=true, mensaje="Ruta guardada." });
        }

        public sealed class EstadoRequest { public int Id {get;set;} public bool Activo {get;set;} }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> CambiarEstado([FromBody] EstadoRequest model, CancellationToken ct)
        {
            var p = await Permisos(ct);
            if (!p.Leer || !p.Eliminar || (model?.Activo == true && !p.Escribir)) return Denegado();
            if (model == null || model.Id <= 0) return Error("Asignación inválida.");
            await using var cn = new SqlConnection(_conn);
            await cn.OpenAsync(ct);
            var n = await cn.ExecuteAsync(new CommandDefinition(@"UPDATE a SET Activo=@Activo FROM dbo.LogisticaRutaAsignacion a JOIN dbo.LogisticaRuta r ON r.Id=a.RutaId WHERE a.Id=@Id AND a.Tipo='VENDEDOR' AND (@Activo=0 OR r.Activo=1);",model,cancellationToken:ct));
            if(n==0) return Error("Asignación no encontrada o ruta general inactiva.");
            return Json(new {ok=true,mensaje=model.Activo?"Ruta reactivada.":"Ruta retirada del vendedor."});
        }
    }
}
