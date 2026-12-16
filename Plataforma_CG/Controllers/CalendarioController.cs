using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Plataforma_CG.Data;
using Plataforma_CG.Models;
using Plataforma_CG.Filters;
using System.Data;
using ClosedXML.Excel;

namespace Plataforma_CG.Controllers
{
    public class CalendarioController : Controller
    {
        private readonly AppDbContext _db;
        private readonly string _connString;

        // ================= PUNTUALIDAD: módulo adicional, sólo lectura periódica =================
        private async Task<UsuarioLogisticaActualVM?> ObtenerUsuarioPuntualidadAsync(CancellationToken ct)
        {
            var login = (User?.Identity?.Name ?? "").Trim();
            if (User?.Identity?.IsAuthenticated != true || login.Length == 0) return null;
            var username = login.Contains("\\") ? login.Split('\\').Last() : login;
            var email = username.Contains("@") ? username : $"{username}@carnesg.net";
            var usuarios = await _db.UsuarioSQL.AsNoTracking()
                .Where(u => u.Activo && (u.Usuario == login || u.Usuario == username || u.Usuario == email || u.Nombre == login || u.Nombre == username))
                .Select(u => new UsuarioLogisticaActualVM { Usuario = u.Usuario ?? "", Nombre = u.Nombre ?? "", VendedorId = (int?)u.VendedorId })
                .Take(2).ToListAsync(ct);
            return usuarios.Count == 1 ? usuarios[0] : null;
        }

        [Authorize]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ObtenerPuntualidad(DateTime fechaInicio, DateTime fechaFin, CancellationToken ct = default)
        {
            if (fechaInicio == default || fechaFin < fechaInicio || (fechaFin.Date-fechaInicio.Date).TotalDays > 31 || fechaFin.Year >= 9999)
                return BadRequest(new { ok = false, mensaje = "Rango de fechas inválido." });
            var usuario = await ObtenerUsuarioPuntualidadAsync(ct);
            if (usuario == null) return Forbid();
            var ids = await LogisticaIdentidadVendedor.ResolverIdsAsync(_db, usuario.VendedorId, ct);
            if (ids == null) return Forbid();
            const string sql = @"
SELECT v.* FROM dbo.vw_LogisticaFolioPuntualidad v
WHERE v.FechaEmbarque>=@Desde AND v.FechaEmbarque<DATEADD(DAY,1,@Hasta)
AND (@Ids IS NULL OR v.VendedorId IN (SELECT TRY_CONVERT(int,value) FROM STRING_SPLIT(@Ids,','))
 OR EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId=v.FolioId AND fc.Activo=1 AND fc.VendedorId IN (SELECT TRY_CONVERT(int,value) FROM STRING_SPLIT(@Ids,','))));";
            await using var cn = new SqlConnection(_connString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, cn);
            cmd.Parameters.Add("@Desde",SqlDbType.Date).Value=fechaInicio.Date;
            cmd.Parameters.Add("@Hasta",SqlDbType.Date).Value=fechaFin.Date;
            cmd.Parameters.Add("@Ids",SqlDbType.NVarChar,200).Value=ids.Count==0 ? (object)DBNull.Value : string.Join(",",ids);
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            var lista=new List<object>();
            while(await rd.ReadAsync(ct))
            {
                var fila=new Dictionary<string,object?>();
                for(int i=0;i<rd.FieldCount;i++)
                {
                    var nombre=rd.GetName(i);
                    var valor=rd.GetValue(i);
                    fila[char.ToLowerInvariant(nombre[0])+nombre.Substring(1)]=valor==DBNull.Value ? null : valor;
                }
                lista.Add(fila);
            }
            return Json(new { ok=true, items=lista });
        }

        public sealed class PuntualidadRequest
        {
            public int FolioId { get; set; }
            public string? PlantaOrigen { get; set; }
            public DateTime? FechaEntregaComprometida { get; set; }
            public int MinutosTraslado { get; set; }
            public int MinutosEsperaAnden { get; set; }
            public int MinutosCarga { get; set; }
            public int MinutosValidacion { get; set; }
            public int MinutosLiberacion { get; set; }
            public int MinutosAlerta { get; set; }
        }

        [Authorize]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> GuardarPuntualidad([FromBody] PuntualidadRequest model, CancellationToken ct = default)
        {
            var usuario = await ObtenerUsuarioPuntualidadAsync(ct);
            // Misma regla de edición existente: usuario activo sin vendedor asignado.
            if (usuario == null || usuario.VendedorId.GetValueOrDefault()!=0) return Forbid();
            if (model==null || !ModelState.IsValid || model.FolioId<=0 || !model.FechaEntregaComprometida.HasValue ||
                model.FechaEntregaComprometida.Value.Year<2000 || model.FechaEntregaComprometida.Value.Year>2099 ||
                (model.PlantaOrigen!="PLANTA 1" && model.PlantaOrigen!="TIF 776") ||
                model.MinutosTraslado<=0 || model.MinutosTraslado>43200 ||
                new[]{model.MinutosEsperaAnden,model.MinutosCarga,model.MinutosValidacion,model.MinutosLiberacion,model.MinutosAlerta}.Any(x=>x<0 || x>10080))
                return BadRequest(new {ok=false,mensaje="Revisa planta, compromiso y minutos de operación."});
            const string sql=@"
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRAN;
 IF NOT EXISTS (SELECT 1 FROM dbo.LogisticaFolio WITH (UPDLOCK,HOLDLOCK) WHERE Id=@Id AND ISNULL(Cancelado,0)=0 AND ISNULL(CanceladoFletera,0)=0)
     THROW 51001,'Folio inexistente o cancelado.',1;
 IF EXISTS (SELECT 1 FROM dbo.LogisticaFolioPuntualidad WITH (UPDLOCK,HOLDLOCK) WHERE LogisticaFolioId=@Id AND FechaEntregaReal IS NOT NULL)
     THROW 51002,'No se puede modificar el compromiso de una entrega confirmada.',1;
 IF EXISTS (SELECT 1 FROM dbo.LogisticaPaseAcceso WITH (UPDLOCK,HOLDLOCK) WHERE LogisticaFolioId=@Id AND Estatus<>'CANCELADO' AND PlantaIngreso<>@Planta)
     THROW 51003,'Hay pases de otra planta. Este ajuste sólo admite una planta de carga.',1;
 IF EXISTS (SELECT 1 FROM dbo.LogisticaFolioPuntualidad WHERE LogisticaFolioId=@Id) AND EXISTS (SELECT 1 FROM dbo.LogisticaPaseAcceso WHERE LogisticaFolioId=@Id AND Estatus<>'CANCELADO' AND FechaSalida IS NOT NULL)
     THROW 51004,'El transporte ya salió. Se conserva el compromiso histórico.',1;
 UPDATE dbo.LogisticaFolioPuntualidad SET PlantaOrigen=@Planta,FechaEntregaComprometida=@Entrega,MinutosTraslado=@Traslado,MinutosEsperaAnden=@Espera,MinutosCarga=@Carga,MinutosValidacion=@Validacion,MinutosLiberacion=@Liberacion,MinutosAlerta=@Alerta,FechaModificacion=SYSDATETIME(),UsuarioModificacion=@Usuario WHERE LogisticaFolioId=@Id;
 IF @@ROWCOUNT=0
 INSERT INTO dbo.LogisticaFolioPuntualidad (LogisticaFolioId,PlantaOrigen,FechaEntregaComprometida,MinutosTraslado,MinutosEsperaAnden,MinutosCarga,MinutosValidacion,MinutosLiberacion,MinutosAlerta,UsuarioRegistro) VALUES (@Id,@Planta,@Entrega,@Traslado,@Espera,@Carga,@Validacion,@Liberacion,@Alerta,@Usuario);
 COMMIT;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK;
 THROW;
END CATCH;";
            try
            {
                await using var cn=new SqlConnection(_connString);
                await cn.OpenAsync(ct);
                await using var cmd=new SqlCommand(sql,cn);
                cmd.Parameters.Add("@Id",SqlDbType.Int).Value=model.FolioId;
                cmd.Parameters.Add("@Planta",SqlDbType.NVarChar,20).Value=model.PlantaOrigen!;
                cmd.Parameters.Add("@Entrega",SqlDbType.DateTime2).Value=model.FechaEntregaComprometida.Value;
                cmd.Parameters.Add("@Traslado",SqlDbType.Int).Value=model.MinutosTraslado;
                cmd.Parameters.Add("@Espera",SqlDbType.Int).Value=model.MinutosEsperaAnden;
                cmd.Parameters.Add("@Carga",SqlDbType.Int).Value=model.MinutosCarga;
                cmd.Parameters.Add("@Validacion",SqlDbType.Int).Value=model.MinutosValidacion;
                cmd.Parameters.Add("@Liberacion",SqlDbType.Int).Value=model.MinutosLiberacion;
                cmd.Parameters.Add("@Alerta",SqlDbType.Int).Value=model.MinutosAlerta;
                cmd.Parameters.Add("@Usuario",SqlDbType.NVarChar,150).Value=usuario.Usuario;
                await cmd.ExecuteNonQueryAsync(ct);
                return Json(new {ok=true,mensaje="Compromiso de entrega guardado."});
            }
            catch(SqlException ex) when(ex.Number>=51001 && ex.Number<=51004)
            { return BadRequest(new {ok=false,mensaje=ex.Message}); }
        }

        // ================= CATÁLOGO DE TIEMPOS POR RUTA Y PLANTA =================
        private async Task<(bool Leer, bool Escribir)> PermisosTiemposRutaAsync(CancellationToken ct)
        {
            var usuario = await ObtenerUsuarioPuntualidadAsync(ct);
            if (usuario == null) return (false, false);
            var login = (User?.Identity?.Name ?? "").Trim();
            var username = login.Split('\\').Last();
            var email = username.Contains("@") ? username : username + "@carnesg.net";
            var (leer, escribir, eliminar) = await PermisosHelper.ObtenerPermisoEfectivoAsync(
                _db, new[] { login, username, email }, "LOGISTICA_RUTAS");
            return (leer, leer && escribir);
        }

        public sealed class TiempoRutaRequest
        {
            public int RutaId { get; set; }
            public string? PlantaOrigen { get; set; }
            public int MinutosTraslado { get; set; }
            public int MinutosEsperaAnden { get; set; }
            public int MinutosCarga { get; set; }
            public int MinutosValidacion { get; set; }
            public int MinutosLiberacion { get; set; }
            public int MinutosAlerta { get; set; }
            public bool Activo { get; set; } = true;
        }

        private static bool PlantaTiempoValida(string? planta) => planta == "PLANTA 1" || planta == "TIF 776";

        private static async Task<List<Dictionary<string, object?>>> LeerTiemposRutaAsync(SqlCommand cmd, CancellationToken ct)
        {
            var filas = new List<Dictionary<string, object?>>();
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var fila = new Dictionary<string, object?>();
                for (int i = 0; i < rd.FieldCount; i++)
                    fila[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
                filas.Add(fila);
            }
            return filas;
        }

        [Authorize]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> CatalogoTiemposRuta(CancellationToken ct = default)
        {
            var permiso = await PermisosTiemposRutaAsync(ct);
            if (!permiso.Leer) return Forbid();
            const string sql = @"
SELECT r.Id AS rutaId, r.Nombre AS nombre, pl.PlantaOrigen AS plantaOrigen,
       t.MinutosTraslado AS minutosTraslado, t.MinutosEsperaAnden AS minutosEsperaAnden,
       t.MinutosCarga AS minutosCarga, t.MinutosValidacion AS minutosValidacion,
       t.MinutosLiberacion AS minutosLiberacion, t.MinutosAlerta AS minutosAlerta,
       t.Activo AS activo, t.FechaActualizacion AS fechaActualizacion,
       t.UsuarioActualizacion AS usuarioActualizacion
FROM dbo.LogisticaRuta r
CROSS JOIN (VALUES (N'PLANTA 1'),(N'TIF 776')) pl(PlantaOrigen)
LEFT JOIN dbo.LogisticaRutaTiempo t ON t.RutaId=r.Id AND t.PlantaOrigen=pl.PlantaOrigen
WHERE r.Activo=1 ORDER BY r.Nombre, pl.PlantaOrigen;";
            await using var cn = new SqlConnection(_connString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, cn);
            var filas = await LeerTiemposRutaAsync(cmd, ct);
            return Json(new { ok = true, puedeEscribir = permiso.Escribir, items = filas });
        }

        [Authorize]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> GuardarTiempoRuta([FromBody] TiempoRutaRequest model, CancellationToken ct = default)
        {
            var permiso = await PermisosTiemposRutaAsync(ct);
            if (!permiso.Escribir) return Forbid();
            var usuario = await ObtenerUsuarioPuntualidadAsync(ct);
            if (usuario == null) return Forbid();
            if (model == null || !ModelState.IsValid || model.RutaId <= 0 || !PlantaTiempoValida(model.PlantaOrigen) ||
                model.MinutosTraslado <= 0 || model.MinutosTraslado > 43200 ||
                new[] { model.MinutosEsperaAnden, model.MinutosCarga, model.MinutosValidacion, model.MinutosLiberacion, model.MinutosAlerta }.Any(x => x < 0 || x > 10080))
                return BadRequest(new { ok = false, mensaje = "Revisa ruta, planta y tiempos." });
            const string sql = @"
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRAN;
 IF NOT EXISTS (SELECT 1 FROM dbo.LogisticaRuta WITH (UPDLOCK,HOLDLOCK) WHERE Id=@RutaId AND Activo=1)
     THROW 51031,'La ruta no existe o está inactiva.',1;
 UPDATE dbo.LogisticaRutaTiempo WITH (UPDLOCK,HOLDLOCK)
 SET MinutosTraslado=@Traslado,MinutosEsperaAnden=@Espera,MinutosCarga=@Carga,
     MinutosValidacion=@Validacion,MinutosLiberacion=@Liberacion,MinutosAlerta=@Alerta,
     Activo=@Activo,FechaActualizacion=SYSDATETIME(),UsuarioActualizacion=@Usuario
 WHERE RutaId=@RutaId AND PlantaOrigen=@Planta;
 IF @@ROWCOUNT=0
     INSERT dbo.LogisticaRutaTiempo (RutaId,PlantaOrigen,MinutosTraslado,MinutosEsperaAnden,MinutosCarga,MinutosValidacion,MinutosLiberacion,MinutosAlerta,Activo,UsuarioActualizacion)
     VALUES (@RutaId,@Planta,@Traslado,@Espera,@Carga,@Validacion,@Liberacion,@Alerta,@Activo,@Usuario);
 COMMIT;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK;
 THROW;
END CATCH;";
            try
            {
                await using var cn = new SqlConnection(_connString);
                await cn.OpenAsync(ct);
                await using var cmd = new SqlCommand(sql, cn);
                cmd.Parameters.Add("@RutaId", SqlDbType.Int).Value = model.RutaId;
                cmd.Parameters.Add("@Planta", SqlDbType.NVarChar, 20).Value = model.PlantaOrigen!;
                cmd.Parameters.Add("@Traslado", SqlDbType.Int).Value = model.MinutosTraslado;
                cmd.Parameters.Add("@Espera", SqlDbType.Int).Value = model.MinutosEsperaAnden;
                cmd.Parameters.Add("@Carga", SqlDbType.Int).Value = model.MinutosCarga;
                cmd.Parameters.Add("@Validacion", SqlDbType.Int).Value = model.MinutosValidacion;
                cmd.Parameters.Add("@Liberacion", SqlDbType.Int).Value = model.MinutosLiberacion;
                cmd.Parameters.Add("@Alerta", SqlDbType.Int).Value = model.MinutosAlerta;
                cmd.Parameters.Add("@Activo", SqlDbType.Bit).Value = model.Activo;
                cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 150).Value = usuario.Usuario;
                await cmd.ExecuteNonQueryAsync(ct);
                return Json(new { ok = true, mensaje = "Tiempos guardados. No se modificaron compromisos existentes." });
            }
            catch (SqlException ex) when (ex.Number == 51031)
            { return BadRequest(new { ok = false, mensaje = ex.Message }); }
        }

        // El personal que edita el compromiso puede usar el estándar sin permiso de modificar el catálogo.
        [Authorize]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ObtenerTiempoRutaFolio(int folioId, string plantaOrigen, CancellationToken ct = default)
        {
            var usuario = await ObtenerUsuarioPuntualidadAsync(ct);
            if (usuario == null || usuario.VendedorId.GetValueOrDefault() != 0) return Forbid();
            if (folioId <= 0 || !PlantaTiempoValida(plantaOrigen))
                return BadRequest(new { ok = false, mensaje = "Selecciona folio y planta." });
            const string sql = @"
SELECT f.RutaId AS rutaId, r.Nombre AS nombre, t.MinutosTraslado AS minutosTraslado,
       t.MinutosEsperaAnden AS minutosEsperaAnden, t.MinutosCarga AS minutosCarga,
       t.MinutosValidacion AS minutosValidacion, t.MinutosLiberacion AS minutosLiberacion,
       t.MinutosAlerta AS minutosAlerta
FROM dbo.LogisticaFolio f
LEFT JOIN dbo.LogisticaRuta r ON r.Id=f.RutaId AND r.Activo=1
LEFT JOIN dbo.LogisticaRutaTiempo t ON t.RutaId=r.Id AND t.PlantaOrigen=@Planta AND t.Activo=1
WHERE f.Id=@Id AND ISNULL(f.Cancelado,0)=0 AND ISNULL(f.CanceladoFletera,0)=0;";
            await using var cn = new SqlConnection(_connString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, cn);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = folioId;
            cmd.Parameters.Add("@Planta", SqlDbType.NVarChar, 20).Value = plantaOrigen;
            var filas = await LeerTiemposRutaAsync(cmd, ct);
            if (filas.Count == 0) return NotFound(new { ok = false, mensaje = "Folio no disponible." });
            return Json(new { ok = true, configurado = filas[0]["minutosTraslado"] != null, item = filas[0] });
        }

        private sealed class LogisticaTransportesPermisoVM
        {
            public bool PuedeLeer { get; set; }
            public bool PuedeEscribir { get; set; }
            public bool PuedeEliminar { get; set; }
        }

        private sealed class UsuarioLogisticaActualVM
        {
            public string Usuario { get; set; } = "";
            public string Nombre { get; set; } = "";
            public int? VendedorId { get; set; }
        }

        public sealed class TransporteCatalogoGuardarRequest
        {
            public int Id { get; set; }
            public string? Nombre { get; set; }
            public decimal CapacidadNominalKg { get; set; }
            public decimal CapacidadMaximaKg { get; set; }
        }

        public sealed class TransporteCatalogoEstatusRequest
        {
            public int Id { get; set; }
            public bool Activo { get; set; }
        }

        public CalendarioController(AppDbContext db, IConfiguration config)
        {
            _db = db;
            _connString = config.GetConnectionString("DefaultConnection") ?? "";
        }

        public IActionResult Index()
        {
            return View("~/Views/Calendario/Index.cshtml");
        }


        // ============================================================
        // PERMISOS DEL USUARIO PARA EL CALENDARIO DE LOGÍSTICA
        //
        // REGLA:
        // - UsuarioSQL.VendedorId > 0  => vendedor:
        //      * puede solicitar transporte
        //      * NO puede modificar fletera/tarimas/hora/observación/etc.
        //
        // - UsuarioSQL.VendedorId NULL / 0 => logística:
        //      * puede ver todos los vendedores
        //      * puede modificar los campos de logística
        //      * puede solicitar transporte seleccionando el vendedor responsable
        // ============================================================
        [Authorize]
        [HttpGet]
        public async Task<IActionResult> ObtenerPermisosLogisticaActual(
            CancellationToken ct = default)
        {
            var login =
                (User?.Identity?.Name ?? "")
                .Trim();

            if (string.IsNullOrWhiteSpace(login))
            {
                return Unauthorized(
                    new
                    {
                        ok = false,
                        mensaje = "No se pudo identificar el usuario actual."
                    }
                );
            }

            var username =
                login.Contains("\\")
                    ? login.Split("\\").Last()
                    : login;

            var usernameEmail =
                username.Contains("@")
                    ? username
                    : $"{username}@carnesg.net";

            var usuariosSql =
                await _db.UsuarioSQL
                    .AsNoTracking()
                    .Where(u =>
                        u.Activo &&
                        (
                            u.Usuario == login ||
                            u.Usuario == username ||
                            u.Usuario == usernameEmail ||
                            u.Nombre == login ||
                            u.Nombre == username
                        )
                    )
                    .Select(u => new
                    {
                        u.Usuario,
                        u.Nombre,
                        VendedorId = (int?)u.VendedorId
                    })
                    .Take(2).ToListAsync(ct);

            var usuarioSql = usuariosSql.Count == 1 ? usuariosSql[0] : null;

            if (usuarioSql == null)
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "El usuario actual no está configurado como usuario activo en UsuarioSQL."
                    }
                );
            }

            var vendedorIds = await LogisticaIdentidadVendedor.ResolverIdsAsync(_db, usuarioSql.VendedorId, ct);
            if (vendedorIds == null)
                return BadRequest(new { ok = false, mensaje = "VendedorId inválido o ambiguo en UsuarioSQL." });

            bool tieneVendedorId =
                usuarioSql.VendedorId.HasValue &&
                usuarioSql.VendedorId.Value > 0;

            var permisoTransportes =
                await ObtenerPermisoTransportesAsync(ct);

            bool esLogistica =
                !tieneVendedorId;

            var (puedeLeerPases, puedeEscribirPases, puedeEliminarPases) =
                await PermisosHelper.ObtenerPermisoEfectivoAsync(
                    _db,
                    new[] { login, username, usernameEmail },
                    "LOGISTICA_PASES");

            return Json(
                new
                {
                    ok = true,

                    usuario =
                        usuarioSql.Usuario,

                    nombre =
                        usuarioSql.Nombre,

                    vendedorId =
                        vendedorIds.Count == 1
                            ? (int?)vendedorIds[0]
                            : null,

                    vendedorIds,

                    esVendedor =
                        tieneVendedorId,

                    esLogistica =
                        !tieneVendedorId,

                    puedeSolicitarTransporte =
                        true, // usuario activo; la selección se valida al crear el folio.

                    puedeEditarLogistica =
                        !tieneVendedorId,

                    puedeLeerPases = esLogistica && puedeLeerPases,
                    puedeEscribirPases = esLogistica && puedeEscribirPases,
                    puedeEliminarPases = esLogistica && puedeEliminarPases,

                    puedeLeerCatalogoTransportes =
                        esLogistica &&
                        permisoTransportes.PuedeLeer,

                    puedeEscribirCatalogoTransportes =
                        esLogistica &&
                        permisoTransportes.PuedeEscribir,

                    puedeEliminarCatalogoTransportes =
                        esLogistica &&
                        permisoTransportes.PuedeEliminar
                }
            );
        }


        // ============================================================
        // CATÁLOGO DE TIPOS DE TRANSPORTE
        //
        // REGLA DE SEGURIDAD:
        // 1) El usuario debe NO tener VendedorId.
        // 2) Debe contar con permiso LOGISTICA_TRANSPORTES.
        //
        // LEER      = consultar catálogo.
        // ESCRIBIR  = alta y edición.
        // ELIMINAR  = inactivar / reactivar.
        //
        // NO se elimina físicamente porque puede existir historial
        // relacionado en LogisticaFolio.
        // ============================================================

        [Authorize]
        [HttpGet]
        [RevisarPermiso("LOGISTICA_TRANSPORTES", "LEER")]
        public async Task<IActionResult> TransporteCatalogoPermisos(
            CancellationToken ct = default)
        {
            var usuario =
                await ObtenerUsuarioLogisticaActualAsync(ct);

            if (usuario == null)
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "El usuario actual no está configurado como usuario activo en UsuarioSQL."
                    }
                );
            }

            bool esLogistica =
                !usuario.VendedorId.HasValue ||
                usuario.VendedorId.Value <= 0;

            var permiso =
                await ObtenerPermisoTransportesAsync(ct);

            return Ok(new
            {
                ok = true,

                esLogistica,

                puedeLeer =
                    esLogistica &&
                    permiso.PuedeLeer,

                puedeEscribir =
                    esLogistica &&
                    permiso.PuedeEscribir,

                puedeEliminar =
                    esLogistica &&
                    permiso.PuedeEliminar,

                regla =
                    "LEER consulta; ESCRIBIR crea/edita; ELIMINAR inactiva o reactiva. " +
                    "Sólo usuarios sin VendedorId pueden administrar el catálogo."
            });
        }


        [Authorize]
        [HttpGet]
        [RevisarPermiso("LOGISTICA_TRANSPORTES", "LEER")]
        public async Task<IActionResult> TransportesCatalogo(
            CancellationToken ct = default)
        {
            var usuario =
                await ObtenerUsuarioLogisticaActualAsync(ct);

            if (usuario == null)
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "El usuario actual no está configurado como usuario activo en UsuarioSQL."
                    }
                );
            }

            if (
                usuario.VendedorId.HasValue &&
                usuario.VendedorId.Value > 0
            )
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "Los vendedores no pueden administrar el catálogo de transportes."
                    }
                );
            }

            if (string.IsNullOrWhiteSpace(_connString))
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        mensaje =
                            "No hay ConnectionString configurado: DefaultConnection."
                    }
                );
            }

            const string sql = @"
SELECT
    Id,
    Nombre,
    CapacidadNominalKg,
    CapacidadMaximaKg,
    Activo,
    FechaRegistro
FROM dbo.LogisticaTipoTransporte
ORDER BY
    Activo DESC,
    CapacidadNominalKg,
    Nombre;";

            var lista =
                new List<object>();

            await using var cn =
                new SqlConnection(_connString);

            await cn.OpenAsync(ct);

            await using var cmd =
                new SqlCommand(sql, cn);

            await using var rd =
                await cmd.ExecuteReaderAsync(ct);

            while (await rd.ReadAsync(ct))
            {
                lista.Add(new
                {
                    id =
                        rd.GetInt32(
                            rd.GetOrdinal("Id")
                        ),

                    nombre =
                        rd["Nombre"]?.ToString() ?? "",

                    capacidadNominalKg =
                        Convert.ToDecimal(
                            rd["CapacidadNominalKg"]
                        ),

                    capacidadMaximaKg =
                        Convert.ToDecimal(
                            rd["CapacidadMaximaKg"]
                        ),

                    activo =
                        Convert.ToBoolean(
                            rd["Activo"]
                        ),

                    fechaRegistro =
                        Convert.ToDateTime(
                            rd["FechaRegistro"]
                        )
                });
            }

            return Ok(new
            {
                ok = true,
                transportes = lista
            });
        }


        [Authorize]
        [HttpPost]
        [ValidateAntiForgeryToken]
        [RevisarPermiso("LOGISTICA_TRANSPORTES", "ESCRIBIR")]
        public async Task<IActionResult> TransporteGuardar(
            [FromBody] TransporteCatalogoGuardarRequest model,
            CancellationToken ct = default)
        {
            var usuario =
                await ObtenerUsuarioLogisticaActualAsync(ct);

            if (usuario == null)
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "El usuario actual no está configurado como usuario activo en UsuarioSQL."
                    }
                );
            }

            if (
                usuario.VendedorId.HasValue &&
                usuario.VendedorId.Value > 0
            )
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "Sólo usuarios de Logística pueden administrar transportes."
                    }
                );
            }

            var nombre =
                (model.Nombre ?? "")
                .Trim()
                .ToUpperInvariant();

            if (string.IsNullOrWhiteSpace(nombre))
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje =
                        "Captura el nombre del transporte."
                });
            }

            if (nombre.Length > 100)
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje =
                        "El nombre del transporte no puede exceder 100 caracteres."
                });
            }

            if (model.CapacidadNominalKg <= 0m)
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje =
                        "La capacidad nominal debe ser mayor a cero."
                });
            }

            if (
                model.CapacidadMaximaKg <
                model.CapacidadNominalKg
            )
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje =
                        "La capacidad máxima no puede ser menor que la capacidad nominal."
                });
            }

            if (string.IsNullOrWhiteSpace(_connString))
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        mensaje =
                            "No hay ConnectionString configurado: DefaultConnection."
                    }
                );
            }

            await using var cn =
                new SqlConnection(_connString);

            await cn.OpenAsync(ct);

            await using var tx =
                (SqlTransaction)await cn.BeginTransactionAsync(ct);

            try
            {
                const string sqlDuplicado = @"
SELECT COUNT(1)
FROM dbo.LogisticaTipoTransporte
WHERE
    UPPER(LTRIM(RTRIM(Nombre))) =
        UPPER(LTRIM(RTRIM(@Nombre)))
    AND Id <> @Id;";

                await using (
                    var cmdDuplicado =
                        new SqlCommand(
                            sqlDuplicado,
                            cn,
                            tx
                        )
                )
                {
                    cmdDuplicado.Parameters
                        .Add(
                            "@Nombre",
                            SqlDbType.NVarChar,
                            100
                        )
                        .Value =
                            nombre;

                    cmdDuplicado.Parameters
                        .Add(
                            "@Id",
                            SqlDbType.Int
                        )
                        .Value =
                            model.Id;

                    int existe =
                        Convert.ToInt32(
                            await cmdDuplicado
                                .ExecuteScalarAsync(ct)
                        );

                    if (existe > 0)
                    {
                        await tx.RollbackAsync(ct);

                        return BadRequest(new
                        {
                            ok = false,
                            mensaje =
                                "Ya existe un transporte con ese nombre."
                        });
                    }
                }

                int idFinal;

                if (model.Id <= 0)
                {
                    const string sqlInsert = @"
INSERT INTO dbo.LogisticaTipoTransporte
(
    Nombre,
    CapacidadNominalKg,
    CapacidadMaximaKg,
    Activo,
    FechaRegistro
)
OUTPUT INSERTED.Id
VALUES
(
    @Nombre,
    @CapacidadNominalKg,
    @CapacidadMaximaKg,
    1,
    SYSDATETIME()
);";

                    await using var cmdInsert =
                        new SqlCommand(
                            sqlInsert,
                            cn,
                            tx
                        );

                    cmdInsert.Parameters
                        .Add(
                            "@Nombre",
                            SqlDbType.NVarChar,
                            100
                        )
                        .Value =
                            nombre;

                    var pNominal =
                        cmdInsert.Parameters
                            .Add(
                                "@CapacidadNominalKg",
                                SqlDbType.Decimal
                            );

                    pNominal.Precision = 18;
                    pNominal.Scale = 2;
                    pNominal.Value =
                        model.CapacidadNominalKg;

                    var pMaxima =
                        cmdInsert.Parameters
                            .Add(
                                "@CapacidadMaximaKg",
                                SqlDbType.Decimal
                            );

                    pMaxima.Precision = 18;
                    pMaxima.Scale = 2;
                    pMaxima.Value =
                        model.CapacidadMaximaKg;

                    idFinal =
                        Convert.ToInt32(
                            await cmdInsert
                                .ExecuteScalarAsync(ct)
                        );
                }
                else
                {
                    const string sqlUpdate = @"
UPDATE dbo.LogisticaTipoTransporte
SET
    Nombre = @Nombre,
    CapacidadNominalKg = @CapacidadNominalKg,
    CapacidadMaximaKg = @CapacidadMaximaKg
WHERE
    Id = @Id;

SELECT @@ROWCOUNT;";

                    await using var cmdUpdate =
                        new SqlCommand(
                            sqlUpdate,
                            cn,
                            tx
                        );

                    cmdUpdate.Parameters
                        .Add(
                            "@Id",
                            SqlDbType.Int
                        )
                        .Value =
                            model.Id;

                    cmdUpdate.Parameters
                        .Add(
                            "@Nombre",
                            SqlDbType.NVarChar,
                            100
                        )
                        .Value =
                            nombre;

                    var pNominal =
                        cmdUpdate.Parameters
                            .Add(
                                "@CapacidadNominalKg",
                                SqlDbType.Decimal
                            );

                    pNominal.Precision = 18;
                    pNominal.Scale = 2;
                    pNominal.Value =
                        model.CapacidadNominalKg;

                    var pMaxima =
                        cmdUpdate.Parameters
                            .Add(
                                "@CapacidadMaximaKg",
                                SqlDbType.Decimal
                            );

                    pMaxima.Precision = 18;
                    pMaxima.Scale = 2;
                    pMaxima.Value =
                        model.CapacidadMaximaKg;

                    int afectados =
                        Convert.ToInt32(
                            await cmdUpdate
                                .ExecuteScalarAsync(ct)
                        );

                    if (afectados <= 0)
                    {
                        await tx.RollbackAsync(ct);

                        return NotFound(new
                        {
                            ok = false,
                            mensaje =
                                "No se encontró el transporte a editar."
                        });
                    }

                    idFinal =
                        model.Id;
                }

                await tx.CommitAsync(ct);

                return Ok(new
                {
                    ok = true,
                    id = idFinal,
                    mensaje =
                        model.Id <= 0
                            ? "Transporte creado correctamente."
                            : "Transporte actualizado correctamente."
                });
            }
            catch
            {
                try
                {
                    await tx.RollbackAsync(ct);
                }
                catch
                {
                }

                throw;
            }
        }


        [Authorize]
        [HttpPost]
        [ValidateAntiForgeryToken]
        [RevisarPermiso("LOGISTICA_TRANSPORTES", "ELIMINAR")]
        public async Task<IActionResult> TransporteCambiarEstatus(
            [FromBody] TransporteCatalogoEstatusRequest model,
            CancellationToken ct = default)
        {
            var usuario =
                await ObtenerUsuarioLogisticaActualAsync(ct);

            if (usuario == null)
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "El usuario actual no está configurado como usuario activo en UsuarioSQL."
                    }
                );
            }

            if (
                usuario.VendedorId.HasValue &&
                usuario.VendedorId.Value > 0
            )
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "Sólo usuarios de Logística pueden administrar transportes."
                    }
                );
            }

            if (model.Id <= 0)
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje =
                        "Transporte inválido."
                });
            }

            if (string.IsNullOrWhiteSpace(_connString))
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        mensaje =
                            "No hay ConnectionString configurado: DefaultConnection."
                    }
                );
            }

            const string sql = @"
UPDATE dbo.LogisticaTipoTransporte
SET
    Activo = @Activo
WHERE
    Id = @Id;

SELECT @@ROWCOUNT;";

            await using var cn =
                new SqlConnection(_connString);

            await cn.OpenAsync(ct);

            await using var cmd =
                new SqlCommand(sql, cn);

            cmd.Parameters
                .Add(
                    "@Id",
                    SqlDbType.Int
                )
                .Value =
                    model.Id;

            cmd.Parameters
                .Add(
                    "@Activo",
                    SqlDbType.Bit
                )
                .Value =
                    model.Activo;

            int afectados =
                Convert.ToInt32(
                    await cmd.ExecuteScalarAsync(ct)
                );

            if (afectados <= 0)
            {
                return NotFound(new
                {
                    ok = false,
                    mensaje =
                        "No se encontró el transporte."
                });
            }

            return Ok(new
            {
                ok = true,
                mensaje =
                    model.Activo
                        ? "Transporte reactivado correctamente."
                        : "Transporte inactivado correctamente."
            });
        }


        private async Task<UsuarioLogisticaActualVM?> ObtenerUsuarioLogisticaActualAsync(
            CancellationToken ct = default)
        {
            var login =
                (User?.Identity?.Name ?? "")
                .Trim();

            if (string.IsNullOrWhiteSpace(login))
                return null;

            var username =
                login.Contains("\\")
                    ? login.Split("\\").Last()
                    : login;

            var usernameEmail =
                username.Contains("@")
                    ? username
                    : $"{username}@carnesg.net";

            return await _db.UsuarioSQL
                .AsNoTracking()
                .Where(u =>
                    u.Activo &&
                    (
                        u.Usuario == login ||
                        u.Usuario == username ||
                        u.Usuario == usernameEmail ||
                        u.Nombre == login ||
                        u.Nombre == username
                    )
                )
                .Select(u =>
                    new UsuarioLogisticaActualVM
                    {
                        Usuario =
                            u.Usuario ?? "",

                        Nombre =
                            u.Nombre ?? "",

                        VendedorId =
                            (int?)u.VendedorId
                    }
                )
                .FirstOrDefaultAsync(ct);
        }


        private async Task<LogisticaTransportesPermisoVM> ObtenerPermisoTransportesAsync(
            CancellationToken ct = default)
        {
            var login =
                (User?.Identity?.Name ?? "")
                .Trim();

            if (string.IsNullOrWhiteSpace(login))
                return new LogisticaTransportesPermisoVM();

            var username =
                login.Contains("\\")
                    ? login.Split("\\").Last()
                    : login;

            var usernameEmail =
                username.Contains("@")
                    ? username
                    : $"{username}@carnesg.net";

            // Delegado en el resolver unico: el permiso del usuario sobrescribe al perfil.
            // Se pasan todas las formas del login porque aqui el dominio y el correo
            // pueden venir dentro o fuera de la cadena de conexion.
            var (puedeLeer, puedeEscribir, puedeEliminar) =
                await PermisosHelper.ObtenerPermisoEfectivoAsync(
                    _db,
                    new[] { login, username, usernameEmail },
                    "LOGISTICA_TRANSPORTES");

            return new LogisticaTransportesPermisoVM
            {
                PuedeLeer = puedeLeer,
                PuedeEscribir = puedeEscribir,
                PuedeEliminar = puedeEliminar
            };
        }


        // ============================================================
        // CALENDARIO DE LOGÍSTICA
        //
        // CAMBIO DE FLUJO:
        // Antes:
        //      OrdenVenta -> LogisticaOrdenVenta
        //
        // Ahora:
        //      LogisticaFolio -> OrdenVenta opcional
        //
        // El folio puede existir ANTES de que exista la OV.
        // ============================================================

        [Authorize]
        [HttpGet]
        public async Task<IActionResult> GetPedidosLogistica(
            DateTime fechaInicio,
            DateTime fechaFin,
            CancellationToken ct = default)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_connString))
                {
                    return StatusCode(500, new
                    {
                        ok = false,
                        mensaje = "No hay ConnectionString configurado: DefaultConnection."
                    });
                }


                // ============================================================
                // 1) IDENTIFICAR USUARIO ACTUAL
                // ============================================================

                var login =
                    (User?.Identity?.Name ?? "")
                    .Trim();


                var username =
                    login.Contains("\\")
                        ? login.Split("\\").Last()
                        : login;


                var usernameEmail =
                    username.Contains("@")
                        ? username
                        : $"{username}@carnesg.net";


                // ============================================================
                // 2) FILTRO DE VENDEDOR DESDE UsuarioSQL
                // ============================================================

                var usuariosSql =
                    await _db.UsuarioSQL
                        .AsNoTracking()
                        .Where(u =>
                            u.Activo &&
                            (
                                u.Usuario == login ||
                                u.Usuario == username ||
                                u.Usuario == usernameEmail ||
                                u.Nombre == login ||
                                u.Nombre == username
                            )
                        )
                        .Select(u => new
                        {
                            VendedorId =
                                (int?)u.VendedorId
                        })
                        .Take(2).ToListAsync(ct);

                var usuarioSql = usuariosSql.Count == 1 ? usuariosSql[0] : null;


                if (usuarioSql == null) return Forbid();

                var vendedorIds = await LogisticaIdentidadVendedor.ResolverIdsAsync(_db, usuarioSql.VendedorId, ct);
                if (vendedorIds == null) return BadRequest(new { ok = false, mensaje = "VendedorId inválido o ambiguo en UsuarioSQL." });
                string? vendedorFiltro = vendedorIds.Count == 0 ? null : string.Join(",", vendedorIds);


                // ============================================================
                // 3) CONSULTAR CALENDARIO MULTI-OV
                //
                // IMPORTANTE:
                // - Un folio puede tener varias OV.
                // - LogisticaFolioDocumento es la fuente de los documentos.
                // - Una OV cancelada solamente se desactiva del folio.
                // - NO se cancela todo el transporte por una sola OV.
                // ============================================================

                var lista =
                    new List<object>();


                const string sql = @"
SET NOCOUNT ON;

/* ============================================================
   MULTI-OV: DESACTIVAR ÚNICAMENTE LAS OV CANCELADAS

   Antes se cancelaba TODO el folio cuando la OV guardada en
   LogisticaFolio.OrdenVentaId estaba cancelada.

   Ahora un folio puede contener varias OV, por lo que únicamente
   liberamos el documento cancelado.
   ============================================================ */
UPDATE d
SET
    d.Activo = 0
FROM dbo.LogisticaFolioDocumento d
INNER JOIN dbo.OrdenVenta ovCancelada
    ON ovCancelada.Id = d.DocumentoId
WHERE
    d.TipoDocumento = 'OV'
    AND d.Activo = 1
    AND ovCancelada.Estatus = 0;


/* ============================================================
   SINCRONIZAR KG ACUMULADOS DEL FOLIO
   ============================================================ */
UPDATE f
SET
    f.KgOrdenVenta =
        ISNULL(docTotal.KgCargados, 0)
FROM dbo.LogisticaFolio f
OUTER APPLY
(
    SELECT
        SUM(
            CAST(
                ISNULL(d.Kg, 0)
                AS DECIMAL(18,4)
            )
        ) AS KgCargados
    FROM dbo.LogisticaFolioDocumento d
    WHERE
        d.LogisticaFolioId = f.Id
        AND d.Activo = 1
) docTotal
WHERE
    f.FechaEmbarque >= @FechaInicio
    AND f.FechaEmbarque < DATEADD(DAY, 1, @FechaFin);


SELECT
    f.Id AS FolioLogisticaId,
    CAST(CASE WHEN @VendedorId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId=f.Id) THEN 1 ELSE 0 END AS bit) AS OcultarCabeceraComercial,
    f.Folio,
    ISNULL(f.RutaId, 0) AS RutaId,
    f.FechaRegistro AS FechaSolicitudTransporte,
    f.UsuarioRegistro AS UsuarioSolicitudTransporte,
    f.FechaAsignacionFletera,
    f.UsuarioAsignacionFletera,
    f.FechaReasignacionFletera,
    f.UsuarioReasignacionFletera,
    DATEDIFF(SECOND, f.FechaRegistro, f.FechaAsignacionFletera) AS SegundosRespuesta,

    /* Primera OV activa únicamente para conservar compatibilidad
       con la vista actual. El total real está en los campos
       CantidadDocumentos / KgCargados. */
    ISNULL(
        ov.Id,
        0
    ) AS OrdenVentaId,

    COALESCE(
        NULLIF(
            LTRIM(
                RTRIM(
                    docPrincipal.DocumentoConsecutivo
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    ov.Consecutivo
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    f.OrdenVentaConsecutivo
                )
            ),
            ''
        ),
        ''
    ) AS Consecutivo,

    ISNULL(
        ov.Serie,
        ''
    ) AS Serie,

    ISNULL(
        s.NombreSerie,
        ''
    ) AS NombreSerie,

    ISNULL(
        s.Sucursal,
        ''
    ) AS Sucursal,

    ISNULL(
        CONVERT(
            VARCHAR(50),
            s.sucursalId
        ),
        ''
    ) AS SucursalId,

    CAST(
        f.FechaEmbarque
        AS DATETIME
    ) AS FechaEntrega,

    CAST(
        f.FechaEmbarque
        AS DATETIME
    ) AS FechaEmbarque,

    ISNULL(
        CONVERT(
            VARCHAR(5),
            ov.HoraEmbarque,
            108
        ),
        ''
    ) AS HoraEmbarque,

    COALESCE(
        NULLIF(
            LTRIM(
                RTRIM(
                    docPrincipal.ClienteCodigo
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    ov.Cliente
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    f.ClienteCodigo
                )
            ),
            ''
        ),
        ''
    ) AS ClienteCodigo,

    COALESCE(
        NULLIF(
            LTRIM(
                RTRIM(
                    docPrincipal.ClienteNombre
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    cs.Nombrecliente
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    ov.Cliente
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    f.ClienteNombre
                )
            ),
            ''
        ),
        'SIN OV LIGADA'
    ) AS ClienteNombre,

    ISNULL(
        f.VendedorId,
        0
    ) AS VendedorId,

    COALESCE(
        NULLIF(
            LTRIM(
                RTRIM(
                    f.Vendedor
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    ov.Vendedor
                )
            ),
            ''
        ),
        ''
    ) AS Vendedor,

    ISNULL(
        f.Destino,
        ''
    ) AS Destino,

    ISNULL(
        NULLIF(
            LTRIM(
                RTRIM(
                    f.TipoViaje
                )
            ),
            ''
        ),
        'SIN DEFINIR'
    ) AS TipoViaje,

    COALESCE(
        NULLIF(
            LTRIM(
                RTRIM(
                    docPrincipal.Ruta
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    ov.Ruta
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    f.Ruta
                )
            ),
            ''
        ),
        ''
    ) AS Ruta,

    COALESCE(
        NULLIF(
            LTRIM(
                RTRIM(
                    docPrincipal.Presentacion
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    ov.Presentacion
                )
            ),
            ''
        ),
        NULLIF(
            LTRIM(
                RTRIM(
                    f.Presentacion
                )
            ),
            ''
        ),
        ''
    ) AS Presentacion,

    ISNULL(
        ov.Observacion,
        ''
    ) AS Observacion,

    /* ========================================================
       CAPACIDAD / TRANSPORTE
       ======================================================== */

    ISNULL(
        f.CargaSolicitadaKg,
        0
    ) AS CargaSolicitadaKg,

    ISNULL(
        t.Id,
        0
    ) AS TipoTransporteId,

    ISNULL(
        t.Nombre,
        'SIN TIPO DE TRANSPORTE'
    ) AS TipoTransporte,

    CAST(
        ISNULL(
            f.CapacidadNominalKg,
            ISNULL(
                t.CapacidadNominalKg,
                ISNULL(
                    f.CargaSolicitadaKg,
                    0
                )
            )
        )
        AS DECIMAL(18,2)
    ) AS CapacidadNominalKg,

    CAST(
        ISNULL(
            f.CapacidadMaximaKg,
            ISNULL(
                t.CapacidadMaximaKg,
                ISNULL(
                    f.CargaSolicitadaKg,
                    0
                )
            )
        )
        AS DECIMAL(18,2)
    ) AS CapacidadMaximaKg,

    CAST(
        ISNULL(
            docTotal.KgCargados,
            0
        )
        AS DECIMAL(18,2)
    ) AS KgCargados,

    CAST(
        CASE
            WHEN
                ISNULL(
                    f.CapacidadMaximaKg,
                    ISNULL(
                        t.CapacidadMaximaKg,
                        ISNULL(
                            f.CargaSolicitadaKg,
                            0
                        )
                    )
                )
                -
                ISNULL(
                    docTotal.KgCargados,
                    0
                )
                > 0
            THEN
                ISNULL(
                    f.CapacidadMaximaKg,
                    ISNULL(
                        t.CapacidadMaximaKg,
                        ISNULL(
                            f.CargaSolicitadaKg,
                            0
                        )
                    )
                )
                -
                ISNULL(
                    docTotal.KgCargados,
                    0
                )
            ELSE 0
        END
        AS DECIMAL(18,2)
    ) AS KgDisponible,

    ISNULL(
        docTotal.CantidadDocumentos,
        0
    ) AS CantidadDocumentos,

    /* ========================================================
       TODOS LOS DOCUMENTOS LIGADOS AL FOLIO

       Regresamos JSON para que la vista pueda mostrar TODAS
       las OV y TRANSFERENCIAS del mismo transporte.
       ======================================================== */
    ISNULL(
        (
            SELECT
                TipoDocumento =
                    ISNULL(d.TipoDocumento, ''),

                DocumentoId =
                    d.DocumentoId,

                DocumentoConsecutivo =
                    ISNULL(d.DocumentoConsecutivo, ''),

                Kg =
                    CAST(
                        ISNULL(d.Kg, 0)
                        AS DECIMAL(18,2)
                    ),

                ClienteCodigo =
                    ISNULL(d.ClienteCodigo, ''),

                ClienteNombre =
                    ISNULL(d.ClienteNombre, ''),

                Ruta =
                    ISNULL(d.Ruta, ''),

                Presentacion =
                    ISNULL(d.Presentacion, '')

            FROM dbo.LogisticaFolioDocumento d

            WHERE
                d.LogisticaFolioId = f.Id
                AND d.Activo = 1
                AND (@VendedorId IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId=f.Id)
                     OR (d.TipoDocumento='OV' AND EXISTS (SELECT 1 FROM dbo.OrdenVenta ovPropia WHERE ovPropia.Id=d.DocumentoId AND ovPropia.VendedorId IN (SELECT TRY_CONVERT(int, value) FROM STRING_SPLIT(@VendedorId, ',')))))

            ORDER BY
                d.Id

            FOR JSON PATH
        ),
        '[]'
    ) AS DocumentosJson,

    /* Compatibilidad: KgOrdenVenta ahora representa el total
       activo acumulado del folio. */
    CAST(
        ISNULL(
            docTotal.KgCargados,
            ISNULL(
                f.KgOrdenVenta,
                0
            )
        )
        AS DECIMAL(18,2)
    ) AS KgOrdenVenta,

    /* La vista existente usa Saldo como kilos en algunas partes.
       Conservamos el campo, pero ahora refleja el total cargado;
       si todavía no hay documentos refleja la carga solicitada. */
    CAST(
        CASE
            WHEN ISNULL(docTotal.CantidadDocumentos, 0) = 0
                THEN ISNULL(f.CargaSolicitadaKg, 0)
            ELSE ISNULL(docTotal.KgCargados, 0)
        END
        AS DECIMAL(18,2)
    ) AS Saldo,

    ISNULL(
        ov.OtrosPedidos,
        0
    ) AS OtrosPedidos,

    ISNULL(
        ov.Credito,
        0
    ) AS Credito,

    ISNULL(
        f.Fletera,
        ''
    ) AS Fletera,

    ISNULL(
        f.EspacioTarimas,
        0
    ) AS EspacioTarimas,

    ISNULL(
        CONVERT(
            VARCHAR(5),
            f.HoraLlegadaUnidad,
            108
        ),
        ''
    ) AS HoraLlegadaUnidad,

    ISNULL(
        NULLIF(
            LTRIM(
                RTRIM(
                    f.EstatusLogistico
                )
            ),
            ''
        ),
        CASE
            WHEN ISNULL(docTotal.CantidadDocumentos, 0) = 0
                THEN 'RESERVADO VENTA'
            ELSE 'PENDIENTE FLETERA'
        END
    ) AS EstatusLogistico,

    ISNULL(
        f.ObservacionLogistica,
        ''
    ) AS ObservacionLogistica,

    ISNULL(
        f.MotivoCancelacion,
        ''
    ) AS MotivoCancelacion,

    ISNULL(
        f.MotivoCancelacionFletera,
        ''
    ) AS MotivoCancelacionFletera,

    CAST(
        ISNULL(
            f.Cancelado,
            0
        )
        AS BIT
    ) AS Cancelado,

    CAST(
        ISNULL(
            f.CanceladoFletera,
            0
        )
        AS BIT
    ) AS CanceladoFletera

FROM dbo.LogisticaFolio f

LEFT JOIN dbo.LogisticaTipoTransporte t
    ON t.Id = f.TipoTransporteId

/* ============================================================
   PRIMERA OV ACTIVA PARA COMPATIBILIDAD VISUAL
   ============================================================ */
OUTER APPLY
(
    SELECT TOP (1)
        d.DocumentoId,
        d.DocumentoConsecutivo,
        d.ClienteCodigo,
        d.ClienteNombre,
        d.Ruta,
        d.Presentacion,
        d.Kg
    FROM dbo.LogisticaFolioDocumento d
    WHERE
        d.LogisticaFolioId = f.Id
        AND d.TipoDocumento = 'OV'
        AND d.Activo = 1
    ORDER BY
        d.Id
) docPrincipal

/* ============================================================
   TOTAL REAL DEL CAMIÓN / FOLIO
   Incluye cualquier documento activo: OV, TRANSFERENCIA, etc.
   ============================================================ */
OUTER APPLY
(
    SELECT
        KgCargados =
            SUM(
                CAST(
                    ISNULL(d.Kg, 0)
                    AS DECIMAL(18,4)
                )
            ),

        CantidadDocumentos =
            COUNT(*)

    FROM dbo.LogisticaFolioDocumento d
    WHERE
        d.LogisticaFolioId = f.Id
        AND d.Activo = 1
) docTotal

/* Saber si el folio ya usa el esquema nuevo, incluso cuando todos
   sus documentos históricos estén inactivos. */
OUTER APPLY
(
    SELECT
        COUNT(*) AS CantidadHistorica
    FROM dbo.LogisticaFolioDocumento d
    WHERE
        d.LogisticaFolioId = f.Id
) docHistorico

LEFT JOIN dbo.OrdenVenta ov
    ON ov.Id =
       CASE
           WHEN ISNULL(docHistorico.CantidadHistorica, 0) > 0
               THEN docPrincipal.DocumentoId
           ELSE f.OrdenVentaId
       END

LEFT JOIN dbo.series s
    ON UPPER(
        LTRIM(
            RTRIM(
                s.NombreSerie
            )
        )
    ) =
       UPPER(
           LTRIM(
               RTRIM(
                   ov.Serie
               )
           )
       )

LEFT JOIN dbo.ClienteSap cs
    ON UPPER(
        LTRIM(
            RTRIM(
                cs.Cliente
            )
        )
    ) =
       UPPER(
           LTRIM(
               RTRIM(
                   COALESCE(
                       NULLIF(
                           docPrincipal.ClienteCodigo,
                           ''
                       ),
                       NULLIF(
                           f.ClienteCodigo,
                           ''
                       ),
                       ov.Cliente
                   )
               )
           )
       )

WHERE
    f.FechaEmbarque >= @FechaInicio

    AND f.FechaEmbarque <
        DATEADD(
            DAY,
            1,
            @FechaFin
        )

    AND
    (
        @VendedorId IS NULL
        OR
        f.VendedorId IN (SELECT TRY_CONVERT(int, value) FROM STRING_SPLIT(@VendedorId, ','))
        OR EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId = f.Id AND fc.VendedorId IN (SELECT TRY_CONVERT(int, value) FROM STRING_SPLIT(@VendedorId, ',')) AND fc.Activo = 1)
    )

ORDER BY
    f.FechaEmbarque,
    f.Vendedor,
    f.Folio;
";


                // ============================================================
                // 4) EJECUTAR
                // ============================================================

                await using var cn =
                    new SqlConnection(
                        _connString
                    );


                await cn.OpenAsync(ct);


                await using var cmd =
                    new SqlCommand(
                        sql,
                        cn
                    );


                cmd.CommandTimeout =
                    60;


                cmd.Parameters
                    .Add(
                        "@FechaInicio",
                        SqlDbType.Date
                    )
                    .Value =
                        fechaInicio.Date;


                cmd.Parameters
                    .Add(
                        "@FechaFin",
                        SqlDbType.Date
                    )
                    .Value =
                        fechaFin.Date;


                cmd.Parameters
                    .Add(
                        "@VendedorId",
                        SqlDbType.NVarChar, 200
                    )
                    .Value =
                        (object?)vendedorFiltro ?? DBNull.Value;


                await using var rd =
                    await cmd.ExecuteReaderAsync(ct);


                // ============================================================
                // 5) RESPUESTA
                // ============================================================

                while (
                    await rd.ReadAsync(ct)
                )
                {
                    bool ocultarCabecera = GetBool(rd, "OcultarCabeceraComercial");
                    lista.Add(
                        new
                        {
                            Id =
                                GetInt(
                                    rd,
                                    "FolioLogisticaId"
                                ),

                            FolioLogisticaId =
                                GetInt(
                                    rd,
                                    "FolioLogisticaId"
                                ),
                            RutaId = GetInt(rd, "RutaId"),
                            FechaSolicitudTransporte = (DateTime?)Convert.ToDateTime(rd["FechaSolicitudTransporte"]),
                            UsuarioSolicitudTransporte = GetString(rd, "UsuarioSolicitudTransporte"),
                            FechaAsignacionFletera = rd["FechaAsignacionFletera"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(rd["FechaAsignacionFletera"]),
                            UsuarioAsignacionFletera = GetString(rd, "UsuarioAsignacionFletera"),
                            FechaReasignacionFletera = rd["FechaReasignacionFletera"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(rd["FechaReasignacionFletera"]),
                            UsuarioReasignacionFletera = GetString(rd, "UsuarioReasignacionFletera"),
                            SegundosRespuesta = rd["SegundosRespuesta"] == DBNull.Value ? (int?)null : Convert.ToInt32(rd["SegundosRespuesta"]),

                            Folio =
                                GetString(
                                    rd,
                                    "Folio"
                                ),

                            OrdenVentaId =
                                ocultarCabecera ? 0 : GetInt(
                                    rd,
                                    "OrdenVentaId"
                                ),

                            Consecutivo =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "Consecutivo"
                                ),

                            Serie =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "Serie"
                                ),

                            NombreSerie =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "NombreSerie"
                                ),

                            Sucursal =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "Sucursal"
                                ),

                            SucursalId =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "SucursalId"
                                ),

                            FechaEntrega =
                                GetDateTime(
                                    rd,
                                    "FechaEntrega"
                                ),

                            FechaEmbarque =
                                GetNullableDateTime(
                                    rd,
                                    "FechaEmbarque"
                                ),

                            HoraEmbarque =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "HoraEmbarque"
                                ),

                            Cliente =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "ClienteNombre"
                                ),

                            ClienteCodigo =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "ClienteCodigo"
                                ),

                            ClienteNombre =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "ClienteNombre"
                                ),

                            VendedorId =
                                GetInt(
                                    rd,
                                    "VendedorId"
                                ),

                            Vendedor =
                                GetString(
                                    rd,
                                    "Vendedor"
                                ),

                            Destino =
                                GetString(
                                    rd,
                                    "Destino"
                                ),

                            TipoViaje =
                                GetString(
                                    rd,
                                    "TipoViaje"
                                ),

                            Ruta =
                                ocultarCabecera ? GetString(rd, "Destino") : GetString(
                                    rd,
                                    "Ruta"
                                ),

                            Presentacion =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "Presentacion"
                                ),

                            Observacion =
                                ocultarCabecera ? "" : GetString(
                                    rd,
                                    "Observacion"
                                ),

                            CargaSolicitadaKg =
                                GetDecimal(
                                    rd,
                                    "CargaSolicitadaKg"
                                ),

                            TipoTransporteId =
                                GetInt(
                                    rd,
                                    "TipoTransporteId"
                                ),

                            TipoTransporte =
                                GetString(
                                    rd,
                                    "TipoTransporte"
                                ),

                            CapacidadNominalKg =
                                GetDecimal(
                                    rd,
                                    "CapacidadNominalKg"
                                ),

                            CapacidadMaximaKg =
                                GetDecimal(
                                    rd,
                                    "CapacidadMaximaKg"
                                ),

                            KgCargados =
                                GetDecimal(
                                    rd,
                                    "KgCargados"
                                ),

                            KgDisponible =
                                GetDecimal(
                                    rd,
                                    "KgDisponible"
                                ),

                            CantidadDocumentos =
                                GetInt(
                                    rd,
                                    "CantidadDocumentos"
                                ),

                            DocumentosJson =
                                GetString(
                                    rd,
                                    "DocumentosJson"
                                ),

                            KgOrdenVenta =
                                GetDecimal(
                                    rd,
                                    "KgOrdenVenta"
                                ),

                            Saldo =
                                GetDecimal(
                                    rd,
                                    "Saldo"
                                ),

                            OtrosPedidos =
                                ocultarCabecera ? 0m : GetDecimal(
                                    rd,
                                    "OtrosPedidos"
                                ),

                            Credito =
                                ocultarCabecera ? 0m : GetDecimal(
                                    rd,
                                    "Credito"
                                ),

                            Fletera =
                                GetString(
                                    rd,
                                    "Fletera"
                                ),

                            EspacioTarimas =
                                GetInt(
                                    rd,
                                    "EspacioTarimas"
                                ),

                            HoraLlegadaUnidad =
                                GetString(
                                    rd,
                                    "HoraLlegadaUnidad"
                                ),

                            EstatusLogistico =
                                GetString(
                                    rd,
                                    "EstatusLogistico"
                                ),

                            ObservacionLogistica =
                                GetString(
                                    rd,
                                    "ObservacionLogistica"
                                ),

                            MotivoCancelacion =
                                GetString(
                                    rd,
                                    "MotivoCancelacion"
                                ),

                            MotivoCancelacionFletera =
                                GetString(
                                    rd,
                                    "MotivoCancelacionFletera"
                                ),

                            Cancelado =
                                GetBool(
                                    rd,
                                    "Cancelado"
                                ),

                            CanceladoFletera =
                                GetBool(
                                    rd,
                                    "CanceladoFletera"
                                )
                        }
                    );
                }


                return Json(lista);
            }
            catch (Exception ex)
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,

                        mensaje =
                            "Error en GetPedidosLogistica.",

                        error =
                            ex.Message,

                        inner =
                            ex.InnerException?.Message
                    }
                );
            }
        }


        // ============================================================
        // LOGÍSTICA COMPLETA SOLAMENTE LOS DATOS QUE LE CORRESPONDEN
        //
        // El folio puede existir SIN OV o contener VARIAS OV.
        //
        // Compatibilidad temporal:
        // - Preferido: FolioLogisticaId.
        // - Si la vista vieja todavía manda OrdenVentaId,
        //   se busca primero en LogisticaFolioDocumento.
        // ============================================================
        [Authorize]
        [HttpPost]
        public async Task<IActionResult> GuardarLogistica(
            [FromBody] GuardarLogisticaFolioDto model,
            CancellationToken ct = default)
        {
            if (model == null)
            {
                return BadRequest(
                    new
                    {
                        ok = false,
                        mensaje =
                            "Solicitud de logística inválida."
                    }
                );
            }

            if (
                model.FolioLogisticaId <= 0
                &&
                model.OrdenVentaId <= 0
            )
            {
                return BadRequest(
                    new
                    {
                        ok = false,
                        mensaje =
                            "Falta el folio de logística."
                    }
                );
            }

            if (string.IsNullOrWhiteSpace(_connString))
            {
                return StatusCode(
                    500,
                    new
                    {
                        ok = false,
                        mensaje =
                            "No hay ConnectionString configurado: DefaultConnection."
                    }
                );
            }


            // ============================================================
            // SEGURIDAD REAL DEL LADO DEL SERVIDOR
            //
            // Sólo un usuario ACTIVO de UsuarioSQL SIN VendedorId
            // puede modificar campos de logística.
            // ============================================================

            var loginPermiso =
                (User?.Identity?.Name ?? "")
                .Trim();

            var usernamePermiso =
                loginPermiso.Contains("\\")
                    ? loginPermiso.Split("\\").Last()
                    : loginPermiso;

            var usernameEmailPermiso =
                usernamePermiso.Contains("@")
                    ? usernamePermiso
                    : $"{usernamePermiso}@carnesg.net";

            var usuarioSqlPermiso =
                await _db.UsuarioSQL
                    .AsNoTracking()
                    .Where(u =>
                        u.Activo &&
                        (
                            u.Usuario == loginPermiso ||
                            u.Usuario == usernamePermiso ||
                            u.Usuario == usernameEmailPermiso ||
                            u.Nombre == loginPermiso ||
                            u.Nombre == usernamePermiso
                        )
                    )
                    .Select(u => new
                    {
                        VendedorId =
                            (int?)u.VendedorId
                    })
                    .FirstOrDefaultAsync(ct);

            if (usuarioSqlPermiso == null)
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "Tu usuario no está configurado en UsuarioSQL. " +
                            "No tienes permiso para modificar logística."
                    }
                );
            }

            bool usuarioEsVendedor =
                usuarioSqlPermiso.VendedorId.HasValue &&
                usuarioSqlPermiso.VendedorId.Value > 0;

            if (usuarioEsVendedor)
            {
                return StatusCode(
                    403,
                    new
                    {
                        ok = false,
                        mensaje =
                            "Los usuarios con VendedorId sólo pueden consultar su logística. " +
                            "Fletera, destino, tipo de viaje, tarimas, hora de llegada y observaciones " +
                            "sólo pueden ser modificados por Logística."
                    }
                );
            }


            var usuario =
                User?.Identity?.Name
                ?? "Sistema";


            TimeSpan? horaLlegada = null;

            if (
                !string.IsNullOrWhiteSpace(
                    model.HoraLlegadaUnidad
                )
                &&
                TimeSpan.TryParse(
                    model.HoraLlegadaUnidad,
                    out var hora
                )
            )
            {
                horaLlegada = hora;
            }


            var fletera =
                (model.Fletera ?? "")
                    .Trim()
                    .ToUpperInvariant();

            var destino =
                (model.Destino ?? "")
                    .Trim()
                    .ToUpperInvariant();

            var tipoViajeTexto =
                (model.TipoViaje ?? "")
                    .Trim()
                    .ToUpperInvariant();


            // Registros anteriores pueden venir SIN DEFINIR.
            // En ese caso NO pisamos el valor existente en SQL.
            string? tipoViaje =
                tipoViajeTexto == "CONFIRMADO"
                    ? "CONFIRMADO"
                    : tipoViajeTexto == "TENTATIVO"
                        ? "TENTATIVO"
                        : null;


            string estatusFinal;

            if (model.Cancelado)
            {
                estatusFinal =
                    "CANCELADO";
            }
            else if (model.CanceladoFletera)
            {
                estatusFinal =
                    "FLETERA CANCELADA";
            }
            else if (
                !string.IsNullOrWhiteSpace(
                    fletera
                )
            )
            {
                estatusFinal =
                    "ASIGNADO";
            }
            else
            {
                estatusFinal =
                    "PENDIENTE FLETERA";
            }


            // ============================================================
            // MULTI-OV
            //
            // Ya NO se cancela el folio porque una sola OV esté cancelada.
            // Si la vista vieja manda OrdenVentaId, primero buscamos el folio
            // en LogisticaFolioDocumento y luego usamos el campo antiguo como
            // compatibilidad.
            // ============================================================

            const string sql = @"
SET NOCOUNT ON;

DECLARE @FolioId INT =
    NULLIF(
        @FolioLogisticaId,
        0
    );


/* ============================================================
   COMPATIBILIDAD CON LLAMADAS QUE TODAVÍA MANDAN OrdenVentaId
   ============================================================ */
IF @FolioId IS NULL AND @OrdenVentaId > 0
BEGIN

    SELECT TOP (1)
        @FolioId =
            d.LogisticaFolioId
    FROM dbo.LogisticaFolioDocumento d
    WHERE
        d.TipoDocumento = 'OV'
        AND d.DocumentoId = @OrdenVentaId
        AND d.Activo = 1
    ORDER BY
        d.Id DESC;

END;


/* Compatibilidad adicional con folios antiguos. */
IF @FolioId IS NULL AND @OrdenVentaId > 0
BEGIN

    SELECT TOP (1)
        @FolioId =
            f.Id
    FROM dbo.LogisticaFolio f
    WHERE
        f.OrdenVentaId = @OrdenVentaId
    ORDER BY
        f.Id DESC;

END;


IF @FolioId IS NULL
BEGIN

    SELECT CAST(0 AS INT);
    RETURN;

END;


/* ============================================================
   ACTUALIZAR SOLAMENTE DATOS DEL VIAJE / TRANSPORTE
   ============================================================ */
SET XACT_ABORT ON;
BEGIN TRAN;
DECLARE @Ahora DATETIME2(0) = SYSDATETIME();
DECLARE @Anterior NVARCHAR(150), @Primera DATETIME2(0), @AntesCancelada BIT, @AntesCancelado BIT;
SELECT @Anterior = Fletera, @Primera = FechaAsignacionFletera,
       @AntesCancelada = CanceladoFletera, @AntesCancelado = Cancelado
FROM dbo.LogisticaFolio WITH (UPDLOCK, HOLDLOCK) WHERE Id = @FolioId;
DECLARE @Cambio BIT = CASE WHEN @Cancelado = 0 AND @CanceladoFletera = 0
    AND NULLIF(LTRIM(RTRIM(@Fletera)), '') IS NOT NULL
    AND (ISNULL(@Anterior, '') <> @Fletera OR @AntesCancelada = 1 OR @AntesCancelado = 1)
    THEN 1 ELSE 0 END;
-- No inventar primera asignación de folios históricos que ya tenían fletera.
DECLARE @EsPrimera BIT = CASE WHEN @Cambio = 1 AND @Primera IS NULL
    AND NULLIF(LTRIM(RTRIM(@Anterior)), '') IS NULL
    AND ISNULL(@AntesCancelada, 0) = 0 AND ISNULL(@AntesCancelado, 0) = 0
    AND NOT EXISTS (SELECT 1 FROM dbo.LogisticaFolioHistorial WHERE LogisticaFolioId = @FolioId AND Movimiento IN ('ASIGNACION','REASIGNACION','CANCELACION_FLETERA'))
    THEN 1 ELSE 0 END;
UPDATE dbo.LogisticaFolio
SET
    Destino = CASE WHEN RutaId IS NOT NULL THEN COALESCE(DestinoSolicitado, Destino)
                   ELSE COALESCE(NULLIF(@Destino, ''), Destino) END,
    TipoViaje = CASE WHEN RutaId IS NOT NULL THEN COALESCE(TipoViajeSolicitado, TipoViaje)
                     ELSE COALESCE(@TipoViaje, TipoViaje) END,
    FechaAsignacionFletera = CASE WHEN @EsPrimera = 1 THEN @Ahora ELSE FechaAsignacionFletera END,
    UsuarioAsignacionFletera = CASE WHEN @EsPrimera = 1 THEN @Usuario ELSE UsuarioAsignacionFletera END,
    FechaReasignacionFletera = CASE WHEN @Cambio = 1 AND @EsPrimera = 0 THEN @Ahora ELSE FechaReasignacionFletera END,
    UsuarioReasignacionFletera = CASE WHEN @Cambio = 1 AND @EsPrimera = 0 THEN @Usuario ELSE UsuarioReasignacionFletera END,

    Fletera =
        @Fletera,

    EspacioTarimas =
        @EspacioTarimas,

    HoraLlegadaUnidad =
        @HoraLlegadaUnidad,

    EstatusLogistico =
        @EstatusLogistico,

    ObservacionLogistica =
        @ObservacionLogistica,

    MotivoCancelacion =
        @MotivoCancelacion,

    MotivoCancelacionFletera =
        @MotivoCancelacionFletera,

    Cancelado =
        @Cancelado,

    CanceladoFletera =
        @CanceladoFletera,

    UsuarioModificacion =
        @Usuario,

    FechaModificacion =
        SYSDATETIME()

WHERE
    Id = @FolioId;


DECLARE @Afectados INT = @@ROWCOUNT;
IF @Afectados = 1 AND (@Cambio = 1 OR (@Cancelado = 1 AND ISNULL(@AntesCancelado, 0) = 0)
    OR (@CanceladoFletera = 1 AND ISNULL(@AntesCancelada, 0) = 0)
    OR (NULLIF(@Anterior, '') IS NOT NULL AND NULLIF(@Fletera, '') IS NULL))
BEGIN
    INSERT INTO dbo.LogisticaFolioHistorial
        (LogisticaFolioId, Movimiento, ValorAnterior, ValorNuevo, Observacion, Usuario, FechaHora)
    VALUES (@FolioId, CASE WHEN @Cancelado = 1 THEN 'CANCELACION'
        WHEN @CanceladoFletera = 1 THEN 'CANCELACION_FLETERA'
        WHEN @EsPrimera = 1 THEN 'ASIGNACION'
        WHEN @Cambio = 1 THEN 'REASIGNACION' ELSE 'RETIRO_FLETERA' END,
        @Anterior, @Fletera, COALESCE(NULLIF(@MotivoCancelacion, ''), NULLIF(@MotivoCancelacionFletera, ''), @ObservacionLogistica), @Usuario, @Ahora);
END;
COMMIT;
SELECT @Afectados;
";


            await using var cn =
                new SqlConnection(_connString);

            await cn.OpenAsync(ct);

            await using var cmd =
                new SqlCommand(sql, cn);


            cmd.Parameters
                .Add(
                    "@FolioLogisticaId",
                    SqlDbType.Int
                )
                .Value =
                    model.FolioLogisticaId;

            cmd.Parameters
                .Add(
                    "@OrdenVentaId",
                    SqlDbType.Int
                )
                .Value =
                    model.OrdenVentaId;

            cmd.Parameters
                .Add(
                    "@Destino",
                    SqlDbType.NVarChar,
                    200
                )
                .Value =
                    destino;

            cmd.Parameters
                .Add(
                    "@TipoViaje",
                    SqlDbType.VarChar,
                    20
                )
                .Value =
                    tipoViaje != null
                        ? tipoViaje
                        : DBNull.Value;

            cmd.Parameters
                .Add(
                    "@Fletera",
                    SqlDbType.NVarChar,
                    150
                )
                .Value =
                    ToDb(fletera);

            cmd.Parameters
                .Add(
                    "@EspacioTarimas",
                    SqlDbType.Int
                )
                .Value =
                    model.EspacioTarimas;

            cmd.Parameters
                .Add(
                    "@HoraLlegadaUnidad",
                    SqlDbType.Time
                )
                .Value =
                    horaLlegada.HasValue
                        ? horaLlegada.Value
                        : DBNull.Value;

            cmd.Parameters
                .Add(
                    "@EstatusLogistico",
                    SqlDbType.VarChar,
                    50
                )
                .Value =
                    estatusFinal;

            cmd.Parameters
                .Add(
                    "@ObservacionLogistica",
                    SqlDbType.NVarChar,
                    1000
                )
                .Value =
                    ToDb(
                        model.ObservacionLogistica
                    );

            cmd.Parameters
                .Add(
                    "@MotivoCancelacion",
                    SqlDbType.NVarChar,
                    1000
                )
                .Value =
                    ToDb(
                        model.MotivoCancelacion
                    );

            cmd.Parameters
                .Add(
                    "@MotivoCancelacionFletera",
                    SqlDbType.NVarChar,
                    1000
                )
                .Value =
                    ToDb(
                        model.MotivoCancelacionFletera
                    );

            cmd.Parameters
                .Add(
                    "@Cancelado",
                    SqlDbType.Bit
                )
                .Value =
                    model.Cancelado;

            cmd.Parameters
                .Add(
                    "@CanceladoFletera",
                    SqlDbType.Bit
                )
                .Value =
                    model.CanceladoFletera;

            cmd.Parameters
                .Add(
                    "@Usuario",
                    SqlDbType.NVarChar,
                    150
                )
                .Value =
                    usuario;


            var actualizados =
                Convert.ToInt32(
                    await cmd.ExecuteScalarAsync(ct)
                );


            if (actualizados != 1)
            {
                return BadRequest(
                    new
                    {
                        ok = false,
                        mensaje =
                            "No se encontró el folio de logística."
                    }
                );
            }


            return Json(
                new
                {
                    ok = true,
                    mensaje =
                        "Logística guardada correctamente.",
                    estatus =
                        estatusFinal
                }
            );
        }


        // ============================================================
        // DTO LOCAL.
        // Lo dejamos dentro de este controller para que NO tengas que
        // modificar Models únicamente por este cambio.
        // ============================================================
        public sealed class GuardarLogisticaFolioDto
        {
            public int FolioLogisticaId { get; set; }

            // Compatibilidad temporal con la vista vieja.
            public int OrdenVentaId { get; set; }

            public string? Destino { get; set; }
            public string? TipoViaje { get; set; }

            public string? Fletera { get; set; }
            public int EspacioTarimas { get; set; }
            public string? HoraLlegadaUnidad { get; set; }

            public string? EstatusLogistico { get; set; }
            public string? ObservacionLogistica { get; set; }

            public string? MotivoCancelacion { get; set; }
            public string? MotivoCancelacionFletera { get; set; }

            public bool Cancelado { get; set; }
            public bool CanceladoFletera { get; set; }
        }


        private static object ToDb(object? value)
        {
            if (value == null)
                return DBNull.Value;

            if (
                value is string s
                &&
                string.IsNullOrWhiteSpace(s)
            )
            {
                return DBNull.Value;
            }

            return value;
        }


        private static string GetString(
            SqlDataReader rd,
            string column)
        {
            var i =
                rd.GetOrdinal(column);

            return rd.IsDBNull(i)
                ? ""
                : Convert.ToString(
                    rd.GetValue(i)
                ) ?? "";
        }


        private static int GetInt(
            SqlDataReader rd,
            string column)
        {
            var i =
                rd.GetOrdinal(column);

            return rd.IsDBNull(i)
                ? 0
                : Convert.ToInt32(
                    rd.GetValue(i)
                );
        }


        private static decimal GetDecimal(
            SqlDataReader rd,
            string column)
        {
            var i =
                rd.GetOrdinal(column);

            return rd.IsDBNull(i)
                ? 0m
                : Convert.ToDecimal(
                    rd.GetValue(i)
                );
        }


        private static bool GetBool(
            SqlDataReader rd,
            string column)
        {
            var i =
                rd.GetOrdinal(column);

            return
                !rd.IsDBNull(i)
                &&
                Convert.ToBoolean(
                    rd.GetValue(i)
                );
        }


        private static DateTime GetDateTime(
            SqlDataReader rd,
            string column)
        {
            var i =
                rd.GetOrdinal(column);

            return rd.IsDBNull(i)
                ? DateTime.MinValue
                : Convert.ToDateTime(
                    rd.GetValue(i)
                );
        }


        private static DateTime? GetNullableDateTime(
            SqlDataReader rd,
            string column)
        {
            var i =
                rd.GetOrdinal(column);

            return rd.IsDBNull(i)
                ? null
                : Convert.ToDateTime(
                    rd.GetValue(i)
                );
        }

        // ============================================================
        // AGREGAR ARRIBA DEL CalendarioController.cs
        // ============================================================
        //
        // using ClosedXML.Excel;
        // using Microsoft.EntityFrameworkCore;
        // using System.Globalization;
        //
        // ClosedXML ya está utilizado en tu proyecto, por lo que no necesitas
        // instalar otro paquete si el proyecto compila actualmente con ClosedXML.
        // ============================================================


        // ============================================================
        // DTO PRIVADO PARA EL EXCEL
        // PEGAR DENTRO DE LA CLASE CalendarioController
        // ============================================================

        private sealed class ExcelLogisticaRow
        {
            public DateTime FechaEmbarque { get; set; }
            public string Folio { get; set; } = "";
            public string OrdenVenta { get; set; } = "";
            public string Cliente { get; set; } = "";
            public string Destino { get; set; } = "";
            public string TipoViaje { get; set; } = "";
            public string Vendedor { get; set; } = "";
            public decimal CargaSolicitadaKg { get; set; }
            public decimal KgOrdenVenta { get; set; }
            public string Estatus { get; set; } = "";
            public string Fletera { get; set; } = "";
            public int Tarimas { get; set; }
            public string HoraLlegada { get; set; } = "";
            public string Ruta { get; set; } = "";
            public string Presentacion { get; set; } = "";
            public string ObservacionLogistica { get; set; } = "";
        }


        // ============================================================
        // EXCEL EJECUTIVO DE PLANEACIÓN DE TRANSPORTE
        //
        // REGLA DE VISIBILIDAD:
        // UsuarioSQL.VendedorId > 0  -> sólo sus registros.
        // UsuarioSQL.VendedorId NULL/0 -> todos.
        //
        // Además respeta los filtros visibles de:
        // - fecha
        // - vendedor (cuando el usuario puede ver todos)
        // - estatus
        // ============================================================

        [Authorize]
        [HttpGet]
        public async Task<IActionResult> ExportarExcelLogistica(
            DateTime fechaInicio,
            DateTime fechaFin,
            string? vendedor = null,
            string? estatus = null)
        {
            if (string.IsNullOrWhiteSpace(_connString))
            {
                return StatusCode(
                    500,
                    "No hay ConnectionString configurado: DefaultConnection."
                );
            }


            if (fechaInicio == default)
                fechaInicio = DateTime.Today;

            if (fechaFin == default)
                fechaFin = fechaInicio;

            if (fechaFin.Date < fechaInicio.Date)
            {
                var tmp = fechaInicio;
                fechaInicio = fechaFin;
                fechaFin = tmp;
            }


            // ========================================================
            // 1) USUARIO / VENDEDOR ACTUAL
            // ========================================================

            var login =
                (User?.Identity?.Name ?? "")
                .Trim();

            var username =
                login.Contains("\\")
                    ? login.Split("\\").Last()
                    : login;

            var usernameEmail =
                username.Contains("@")
                    ? username
                    : $"{username}@carnesg.net";


            var usuariosSql =
                await _db.UsuarioSQL
                    .AsNoTracking()
                    .Where(u =>
                        u.Activo &&
                        (
                            u.Usuario == login ||
                            u.Usuario == username ||
                            u.Usuario == usernameEmail ||
                            u.Nombre == login ||
                            u.Nombre == username
                        )
                    )
                    .Select(u => new
                    {
                        u.Nombre,
                        VendedorId =
                            (int?)u.VendedorId
                    })
                    .Take(2).ToListAsync(HttpContext.RequestAborted);

            var usuarioSql = usuariosSql.Count == 1 ? usuariosSql[0] : null;


            if (usuarioSql == null) return Forbid();

            var vendedorIds = await LogisticaIdentidadVendedor.ResolverIdsAsync(_db, usuarioSql.VendedorId, HttpContext.RequestAborted);
            if (vendedorIds == null) return BadRequest(new { ok = false, mensaje = "VendedorId inválido o ambiguo en UsuarioSQL." });
            string? vendedorFiltro = vendedorIds.Count == 0 ? null : string.Join(",", vendedorIds);


            // Si el usuario tiene VendedorId, NO permitimos que el querystring
            // cambie el vendedor de su exportación.
            string? vendedorNombreFiltro =
                vendedorFiltro != null
                    ? null
                    : (
                        string.IsNullOrWhiteSpace(vendedor)
                            ? null
                            : vendedor.Trim()
                      );


            string? estatusFiltro =
                string.IsNullOrWhiteSpace(estatus)
                    ? null
                    : estatus.Trim().ToUpperInvariant();


            // ========================================================
            // 2) CONSULTA
            // ========================================================

            const string sql = @"
SELECT
    FechaEmbarque =
        CAST(f.FechaEmbarque AS DATE),

    Folio =
        ISNULL(f.Folio, ''),

    OrdenVenta =
        CASE WHEN @VendedorId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId=f.Id) THEN '' ELSE COALESCE(
            NULLIF(LTRIM(RTRIM(f.OrdenVentaConsecutivo)), ''),
            NULLIF(LTRIM(RTRIM(ov.Consecutivo)), ''),
            ''
        ) END,

    Cliente =
        CASE WHEN @VendedorId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId=f.Id) THEN '' ELSE COALESCE(
            NULLIF(LTRIM(RTRIM(f.ClienteNombre)), ''),
            NULLIF(LTRIM(RTRIM(cs.Nombrecliente)), ''),
            NULLIF(LTRIM(RTRIM(ov.Cliente)), ''),
            'SIN OV LIGADA'
        ) END,

    Vendedor =
        COALESCE(
            NULLIF(LTRIM(RTRIM(f.Vendedor)), ''),
            NULLIF(LTRIM(RTRIM(ov.Vendedor)), ''),
            ''
        ),

    Destino =
        ISNULL(
            f.Destino,
            ''
        ),

    TipoViaje =
        ISNULL(
            NULLIF(
                LTRIM(RTRIM(f.TipoViaje)),
                ''
            ),
            'SIN DEFINIR'
        ),

    CargaSolicitadaKg =
        CAST(
            ISNULL(f.CargaSolicitadaKg, 0)
            AS DECIMAL(18,2)
        ),

    KgOrdenVenta =
        CAST(
            ISNULL(
                f.KgOrdenVenta,
                ISNULL(kg.KgProgramados, 0)
            )
            AS DECIMAL(18,2)
        ),

    Estatus =
        ISNULL(
            NULLIF(LTRIM(RTRIM(f.EstatusLogistico)), ''),
            CASE
                WHEN f.OrdenVentaId IS NULL
                    THEN 'RESERVADO VENTA'
                ELSE 'PENDIENTE FLETERA'
            END
        ),

    Fletera =
        ISNULL(f.Fletera, ''),

    Tarimas =
        ISNULL(f.EspacioTarimas, 0),

    HoraLlegada =
        ISNULL(
            CONVERT(
                VARCHAR(5),
                f.HoraLlegadaUnidad,
                108
            ),
            ''
        ),

    Ruta =
        CASE WHEN @VendedorId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId=f.Id) THEN ISNULL(f.Destino, '') ELSE COALESCE(
            NULLIF(LTRIM(RTRIM(f.Ruta)), ''),
            NULLIF(LTRIM(RTRIM(ov.Ruta)), ''),
            ''
        ) END,

    Presentacion =
        CASE WHEN @VendedorId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId=f.Id) THEN '' ELSE COALESCE(
            NULLIF(LTRIM(RTRIM(f.Presentacion)), ''),
            NULLIF(LTRIM(RTRIM(ov.Presentacion)), ''),
            ''
        ) END,

    ObservacionLogistica =
        ISNULL(f.ObservacionLogistica, '')

FROM dbo.LogisticaFolio f

LEFT JOIN dbo.OrdenVenta ov
    ON ov.Id = f.OrdenVentaId

LEFT JOIN dbo.ClienteSap cs
    ON UPPER(LTRIM(RTRIM(cs.Cliente))) =
       UPPER(
           LTRIM(
               RTRIM(
                   ISNULL(
                       NULLIF(f.ClienteCodigo, ''),
                       ov.Cliente
                   )
               )
           )
       )

OUTER APPLY
(
    SELECT
        KgProgramados =
            SUM(
                CAST(
                    ISNULL(op.Peso, 0)
                    AS DECIMAL(18,4)
                )
            )
    FROM dbo.OrdenVentaProducto op
    WHERE
        op.PedidoId = ov.Id
        AND ISNULL(op.Eliminado, 0) = 0
) kg

WHERE
    f.FechaEmbarque >= @FechaInicio
    AND f.FechaEmbarque < DATEADD(DAY, 1, @FechaFin)

    AND
    (
        @VendedorId IS NULL
        OR f.VendedorId IN (SELECT TRY_CONVERT(int, value) FROM STRING_SPLIT(@VendedorId, ','))
        OR EXISTS (SELECT 1 FROM dbo.LogisticaFolioCompartido fc WHERE fc.LogisticaFolioId = f.Id AND fc.VendedorId IN (SELECT TRY_CONVERT(int, value) FROM STRING_SPLIT(@VendedorId, ',')) AND fc.Activo = 1)
    )

    AND
    (
        @VendedorNombre IS NULL
        OR
        COALESCE(
            NULLIF(LTRIM(RTRIM(f.Vendedor)), ''),
            NULLIF(LTRIM(RTRIM(ov.Vendedor)), ''),
            ''
        ) = @VendedorNombre
    )

    AND
    (
        @Estatus IS NULL
        OR
        UPPER(
            ISNULL(
                NULLIF(LTRIM(RTRIM(f.EstatusLogistico)), ''),
                CASE
                    WHEN f.OrdenVentaId IS NULL
                        THEN 'RESERVADO VENTA'
                    ELSE 'PENDIENTE FLETERA'
                END
            )
        ) = @Estatus
    )

ORDER BY
    f.FechaEmbarque,
    Vendedor,
    f.Folio;
";


            var registros =
                new List<ExcelLogisticaRow>();


            await using (
                var cn =
                    new SqlConnection(_connString)
            )
            {
                await cn.OpenAsync();


                await using var cmd =
                    new SqlCommand(sql, cn);

                cmd.CommandTimeout = 90;


                cmd.Parameters
                    .Add(
                        "@FechaInicio",
                        SqlDbType.Date
                    )
                    .Value =
                        fechaInicio.Date;


                cmd.Parameters
                    .Add(
                        "@FechaFin",
                        SqlDbType.Date
                    )
                    .Value =
                        fechaFin.Date;


                cmd.Parameters
                    .Add(
                        "@VendedorId",
                        SqlDbType.NVarChar, 200
                    )
                    .Value =
                        (object?)vendedorFiltro ?? DBNull.Value;


                cmd.Parameters
                    .Add(
                        "@VendedorNombre",
                        SqlDbType.NVarChar,
                        150
                    )
                    .Value =
                        vendedorNombreFiltro != null
                            ? vendedorNombreFiltro
                            : DBNull.Value;


                cmd.Parameters
                    .Add(
                        "@Estatus",
                        SqlDbType.NVarChar,
                        50
                    )
                    .Value =
                        estatusFiltro != null
                            ? estatusFiltro
                            : DBNull.Value;


                await using var rd =
                    await cmd.ExecuteReaderAsync();


                while (await rd.ReadAsync())
                {
                    registros.Add(
                        new ExcelLogisticaRow
                        {
                            FechaEmbarque =
                                rd.GetDateTime(
                                    rd.GetOrdinal(
                                        "FechaEmbarque"
                                    )
                                ),

                            Folio =
                                rd["Folio"]?.ToString()
                                ?? "",

                            OrdenVenta =
                                rd["OrdenVenta"]?.ToString()
                                ?? "",

                            Cliente =
                                rd["Cliente"]?.ToString()
                                ?? "",

                            Vendedor =
                                rd["Vendedor"]?.ToString()
                                ?? "",

                            Destino =
                                rd["Destino"]?.ToString()
                                ?? "",

                            TipoViaje =
                                rd["TipoViaje"]?.ToString()
                                ?? "SIN DEFINIR",

                            CargaSolicitadaKg =
                                rd["CargaSolicitadaKg"] == DBNull.Value
                                    ? 0m
                                    : Convert.ToDecimal(
                                        rd["CargaSolicitadaKg"]
                                      ),

                            KgOrdenVenta =
                                rd["KgOrdenVenta"] == DBNull.Value
                                    ? 0m
                                    : Convert.ToDecimal(
                                        rd["KgOrdenVenta"]
                                      ),

                            Estatus =
                                rd["Estatus"]?.ToString()
                                ?? "",

                            Fletera =
                                rd["Fletera"]?.ToString()
                                ?? "",

                            Tarimas =
                                rd["Tarimas"] == DBNull.Value
                                    ? 0
                                    : Convert.ToInt32(
                                        rd["Tarimas"]
                                      ),

                            HoraLlegada =
                                rd["HoraLlegada"]?.ToString()
                                ?? "",

                            Ruta =
                                rd["Ruta"]?.ToString()
                                ?? "",

                            Presentacion =
                                rd["Presentacion"]?.ToString()
                                ?? "",

                            ObservacionLogistica =
                                rd["ObservacionLogistica"]?.ToString()
                                ?? ""
                        }
                    );
                }
            }


            // ========================================================
            // 3) KPIs
            // ========================================================

            int totalFolios =
                registros.Count;

            decimal totalCarga =
                registros.Sum(x =>
                    x.CargaSolicitadaKg
                );

            decimal totalKgOv =
                registros.Sum(x =>
                    x.KgOrdenVenta
                );

            int totalPendientes =
                registros.Count(x =>
                    x.Estatus.Equals(
                        "PENDIENTE FLETERA",
                        StringComparison.OrdinalIgnoreCase
                    )
                );

            int totalAsignados =
                registros.Count(x =>
                    x.Estatus.Equals(
                        "ASIGNADO",
                        StringComparison.OrdinalIgnoreCase
                    )
                );


            // ========================================================
            // 4) CREAR EXCEL EJECUTIVO
            // ========================================================

            using var wb =
                new XLWorkbook();


            var ws =
                wb.Worksheets.Add(
                    "Planeación"
                );


            // Colores estilo SIGO / ejecutivo.
            var vino =
                XLColor.FromHtml(
                    "#65131A"
                );

            var vinoOscuro =
                XLColor.FromHtml(
                    "#4D0E14"
                );

            var verde =
                XLColor.FromHtml(
                    "#198754"
                );

            var amarillo =
                XLColor.FromHtml(
                    "#D39E00"
                );

            var grisAzul =
                XLColor.FromHtml(
                    "#DCE5EA"
                );

            var grisClaro =
                XLColor.FromHtml(
                    "#F5F7F8"
                );


            // ========================================================
            // TÍTULO
            // ========================================================

            ws.Range("A1:P1")
                .Merge();

            ws.Cell("A1").Value =
                "PLANEACIÓN DE TRANSPORTE / LOGÍSTICA";

            ws.Cell("A1")
                .Style
                .Font
                .Bold = true;

            ws.Cell("A1")
                .Style
                .Font
                .FontSize = 18;

            ws.Cell("A1")
                .Style
                .Font
                .FontColor =
                    XLColor.White;

            ws.Cell("A1")
                .Style
                .Fill
                .BackgroundColor =
                    vinoOscuro;

            ws.Cell("A1")
                .Style
                .Alignment
                .Horizontal =
                    XLAlignmentHorizontalValues.Left;

            ws.Row(1).Height =
                28;


            // ========================================================
            // INFORMACIÓN DEL REPORTE
            // ========================================================

            ws.Range("A2:P2")
                .Merge();

            string alcanceVendedor =
                vendedorFiltro != null
                    ? $"VendedorId {vendedorFiltro}"
                    : (
                        vendedorNombreFiltro != null
                            ? vendedorNombreFiltro
                            : "Todos los vendedores"
                      );

            ws.Cell("A2").Value =
                $"Periodo: {fechaInicio:dd/MM/yyyy} al {fechaFin:dd/MM/yyyy}   |   " +
                $"Alcance: {alcanceVendedor}   |   " +
                $"Generado por: {login}   |   " +
                $"Fecha de generación: {DateTime.Now:dd/MM/yyyy HH:mm}";

            ws.Cell("A2")
                .Style
                .Font
                .FontSize = 9;

            ws.Cell("A2")
                .Style
                .Font
                .FontColor =
                    XLColor.FromHtml(
                        "#475569"
                    );

            ws.Cell("A2")
                .Style
                .Fill
                .BackgroundColor =
                    grisClaro;


            // ========================================================
            // KPIs
            // ========================================================

            void PintarKpi(
                string rangoTitulo,
                string rangoValor,
                string titulo,
                object valor,
                XLColor color)
            {
                ws.Range(rangoTitulo)
                    .Merge();

                ws.Range(rangoValor)
                    .Merge();

                var tituloCell =
                    ws.Range(rangoTitulo)
                        .FirstCell();

                var valorCell =
                    ws.Range(rangoValor)
                        .FirstCell();

                tituloCell.Value =
                    titulo;

                if (valor is int valorInt)
                {
                    valorCell.Value = valorInt;
                }
                else if (valor is decimal valorDecimal)
                {
                    valorCell.Value = valorDecimal;
                }
                else if (valor is double valorDouble)
                {
                    valorCell.Value = valorDouble;
                }
                else
                {
                    valorCell.Value =
                        Convert.ToString(valor)
                        ?? "";
                }

                ws.Range(rangoTitulo)
                    .Style
                    .Fill
                    .BackgroundColor =
                        color;

                ws.Range(rangoTitulo)
                    .Style
                    .Font
                    .FontColor =
                        XLColor.White;

                ws.Range(rangoTitulo)
                    .Style
                    .Font
                    .Bold = true;

                ws.Range(rangoTitulo)
                    .Style
                    .Alignment
                    .Horizontal =
                        XLAlignmentHorizontalValues.Center;

                ws.Range(rangoValor)
                    .Style
                    .Fill
                    .BackgroundColor =
                        XLColor.White;

                ws.Range(rangoValor)
                    .Style
                    .Font
                    .Bold = true;

                ws.Range(rangoValor)
                    .Style
                    .Font
                    .FontSize = 14;

                ws.Range(rangoValor)
                    .Style
                    .Alignment
                    .Horizontal =
                        XLAlignmentHorizontalValues.Center;

                ws.Range(rangoTitulo)
                    .Style
                    .Border
                    .OutsideBorder =
                        XLBorderStyleValues.Thin;

                ws.Range(rangoValor)
                    .Style
                    .Border
                    .OutsideBorder =
                        XLBorderStyleValues.Thin;

                ws.Range(rangoTitulo)
                    .Style
                    .Border
                    .OutsideBorderColor =
                        XLColor.FromHtml(
                            "#CBD5E1"
                        );

                ws.Range(rangoValor)
                    .Style
                    .Border
                    .OutsideBorderColor =
                        XLColor.FromHtml(
                            "#CBD5E1"
                        );
            }


            PintarKpi(
                "A4:B4",
                "A5:B5",
                "FOLIOS / EMBARQUES",
                totalFolios,
                vino
            );

            PintarKpi(
                "C4:E4",
                "C5:E5",
                "CARGA SOLICITADA KG",
                totalCarga,
                XLColor.FromHtml("#3D647A")
            );

            PintarKpi(
                "F4:H4",
                "F5:H5",
                "KG ORDEN DE VENTA",
                totalKgOv,
                XLColor.FromHtml("#287D8E")
            );

            PintarKpi(
                "I4:K4",
                "I5:K5",
                "PENDIENTE FLETERA",
                totalPendientes,
                amarillo
            );

            PintarKpi(
                "L4:N4",
                "L5:N5",
                "CON FLETERA",
                totalAsignados,
                verde
            );


            ws.Cell("C5")
                .Style
                .NumberFormat
                .Format =
                    "#,##0.00";

            ws.Cell("F5")
                .Style
                .NumberFormat
                .Format =
                    "#,##0.00";


            // ========================================================
            // TABLA
            // ========================================================

            int filaEncabezado =
                8;

            string[] headers =
            {
                "FECHA EMBARQUE",
                "FOLIO",
                "ORDEN DE VENTA",
                "CLIENTE",
                "DESTINO",
                "TIPO DE VIAJE",
                "VENDEDOR",
                "CARGA SOLICITADA KG",
                "KG OV",
                "ESTATUS",
                "FLETERA",
                "TARIMAS",
                "LLEGADA UNIDAD",
                "RUTA",
                "PRESENTACIÓN",
                "OBSERVACIÓN LOGÍSTICA"
            };


            for (
                int i = 0;
                i < headers.Length;
                i++
            )
            {
                var c =
                    ws.Cell(
                        filaEncabezado,
                        i + 1
                    );

                c.Value =
                    headers[i];

                c.Style
                    .Fill
                    .BackgroundColor =
                        vino;

                c.Style
                    .Font
                    .FontColor =
                        XLColor.White;

                c.Style
                    .Font
                    .Bold =
                        true;

                c.Style
                    .Alignment
                    .Horizontal =
                        XLAlignmentHorizontalValues.Center;

                c.Style
                    .Alignment
                    .Vertical =
                        XLAlignmentVerticalValues.Center;
            }


            ws.Row(filaEncabezado)
                .Height =
                    24;


            int fila =
                filaEncabezado + 1;


            foreach (
                var x in registros
            )
            {
                ws.Cell(fila, 1).Value =
                    x.FechaEmbarque;

                ws.Cell(fila, 2).Value =
                    x.Folio;

                ws.Cell(fila, 3).Value =
                    x.OrdenVenta;

                ws.Cell(fila, 4).Value =
                    x.Cliente;

                ws.Cell(fila, 5).Value =
                    x.Destino;

                ws.Cell(fila, 6).Value =
                    x.TipoViaje;

                ws.Cell(fila, 7).Value =
                    x.Vendedor;

                ws.Cell(fila, 8).Value =
                    x.CargaSolicitadaKg;

                ws.Cell(fila, 9).Value =
                    x.KgOrdenVenta;

                ws.Cell(fila, 10).Value =
                    x.Estatus;

                ws.Cell(fila, 11).Value =
                    x.Fletera;

                ws.Cell(fila, 12).Value =
                    x.Tarimas;

                ws.Cell(fila, 13).Value =
                    x.HoraLlegada;

                ws.Cell(fila, 14).Value =
                    x.Ruta;

                ws.Cell(fila, 15).Value =
                    x.Presentacion;

                ws.Cell(fila, 16).Value =
                    x.ObservacionLogistica;


                ws.Cell(fila, 1)
                    .Style
                    .NumberFormat
                    .Format =
                        "dd/MM/yyyy";

                ws.Cell(fila, 8)
                    .Style
                    .NumberFormat
                    .Format =
                        "#,##0.00";

                ws.Cell(fila, 9)
                    .Style
                    .NumberFormat
                    .Format =
                        "#,##0.00";


                if (
                    fila % 2 == 0
                )
                {
                    ws.Range(
                        fila,
                        1,
                        fila,
                        16
                    )
                    .Style
                    .Fill
                    .BackgroundColor =
                        grisClaro;
                }


                // Color ejecutivo del estatus.
                // Semáforo del tipo de viaje.
                var tipoViajeCell =
                    ws.Cell(
                        fila,
                        6
                    );

                switch (
                    (x.TipoViaje ?? "")
                        .Trim()
                        .ToUpperInvariant()
                )
                {
                    case "CONFIRMADO":
                        tipoViajeCell.Style.Fill.BackgroundColor =
                            XLColor.FromHtml("#D1FAE5");
                        tipoViajeCell.Style.Font.FontColor =
                            XLColor.FromHtml("#065F46");
                        break;

                    case "TENTATIVO":
                        tipoViajeCell.Style.Fill.BackgroundColor =
                            XLColor.FromHtml("#FEF3C7");
                        tipoViajeCell.Style.Font.FontColor =
                            XLColor.FromHtml("#92400E");
                        break;

                    default:
                        tipoViajeCell.Style.Fill.BackgroundColor =
                            grisAzul;
                        tipoViajeCell.Style.Font.FontColor =
                            XLColor.FromHtml("#475569");
                        break;
                }

                tipoViajeCell.Style.Font.Bold = true;

                // Color ejecutivo del estatus logístico.
                var estatusCell =
                    ws.Cell(
                        fila,
                        10
                    );

                switch (
                    x.Estatus
                        .Trim()
                        .ToUpperInvariant()
                )
                {
                    case "ASIGNADO":
                        estatusCell
                            .Style
                            .Fill
                            .BackgroundColor =
                                XLColor.FromHtml(
                                    "#D1FAE5"
                                );

                        estatusCell
                            .Style
                            .Font
                            .FontColor =
                                XLColor.FromHtml(
                                    "#065F46"
                                );
                        break;

                    case "PENDIENTE FLETERA":
                        estatusCell
                            .Style
                            .Fill
                            .BackgroundColor =
                                XLColor.FromHtml(
                                    "#FEF3C7"
                                );

                        estatusCell
                            .Style
                            .Font
                            .FontColor =
                                XLColor.FromHtml(
                                    "#92400E"
                                );
                        break;

                    case "CANCELADO":
                    case "FLETERA CANCELADA":
                        estatusCell
                            .Style
                            .Fill
                            .BackgroundColor =
                                XLColor.FromHtml(
                                    "#FEE2E2"
                                );

                        estatusCell
                            .Style
                            .Font
                            .FontColor =
                                XLColor.FromHtml(
                                    "#991B1B"
                                );
                        break;

                    default:
                        estatusCell
                            .Style
                            .Fill
                            .BackgroundColor =
                                grisAzul;
                        break;
                }


                estatusCell
                    .Style
                    .Font
                    .Bold =
                        true;


                fila++;
            }


            if (
                registros.Count == 0
            )
            {
                ws.Range(
                    fila,
                    1,
                    fila,
                    16
                )
                .Merge();

                ws.Cell(
                    fila,
                    1
                ).Value =
                    "Sin registros para los filtros seleccionados.";

                ws.Cell(
                    fila,
                    1
                )
                .Style
                .Alignment
                .Horizontal =
                    XLAlignmentHorizontalValues.Center;

                ws.Cell(
                    fila,
                    1
                )
                .Style
                .Font
                .Italic =
                    true;

                fila++;
            }


            int ultimaFila =
                Math.Max(
                    filaEncabezado,
                    fila - 1
                );


            // Bordes y ajuste visual.
            var rangoDatos =
                ws.Range(
                    filaEncabezado,
                    1,
                    ultimaFila,
                    16
                );

            rangoDatos
                .Style
                .Border
                .InsideBorder =
                    XLBorderStyleValues.Hair;

            rangoDatos
                .Style
                .Border
                .InsideBorderColor =
                    XLColor.FromHtml(
                        "#D5DDE2"
                    );

            rangoDatos
                .Style
                .Border
                .OutsideBorder =
                    XLBorderStyleValues.Thin;

            rangoDatos
                .Style
                .Border
                .OutsideBorderColor =
                    XLColor.FromHtml(
                        "#AAB7C0"
                    );


            // Autofiltro sin convertir todo a estilo de tabla.
            if (
                registros.Count > 0
            )
            {
                ws.Range(
                    filaEncabezado,
                    1,
                    ultimaFila,
                    16
                )
                .SetAutoFilter();
            }


            // Congelar encabezados.
            ws.SheetView
                .FreezeRows(
                    filaEncabezado
                );


            // Anchos.
            ws.Column(1).Width = 15;
            ws.Column(2).Width = 25;
            ws.Column(3).Width = 18;
            ws.Column(4).Width = 34;
            ws.Column(5).Width = 30;
            ws.Column(6).Width = 17;
            ws.Column(7).Width = 27;
            ws.Column(8).Width = 20;
            ws.Column(9).Width = 15;
            ws.Column(10).Width = 22;
            ws.Column(11).Width = 25;
            ws.Column(12).Width = 12;
            ws.Column(13).Width = 16;
            ws.Column(14).Width = 35;
            ws.Column(15).Width = 21;
            ws.Column(16).Width = 45;


            ws.Range(
                filaEncabezado + 1,
                1,
                ultimaFila,
                16
            )
            .Style
            .Alignment
            .Vertical =
                XLAlignmentVerticalValues.Top;


            ws.Columns(4, 7)
                .Style
                .Alignment
                .WrapText =
                    true;

            ws.Columns(10, 11)
                .Style
                .Alignment
                .WrapText =
                    true;

            ws.Columns(14, 16)
                .Style
                .Alignment
                .WrapText =
                    true;


            // Configuración de impresión.
            ws.PageSetup
                .PageOrientation =
                    XLPageOrientation.Landscape;

            ws.PageSetup
                .FitToPages(
                    1,
                    0
                );

            ws.PageSetup
                .Margins
                .Top =
                    0.4;

            ws.PageSetup
                .Margins
                .Bottom =
                    0.4;

            ws.PageSetup
                .Margins
                .Left =
                    0.3;

            ws.PageSetup
                .Margins
                .Right =
                    0.3;


            // ========================================================
            // 5) DESCARGA
            // ========================================================

            using var stream =
                new MemoryStream();

            wb.SaveAs(
                stream
            );


            string nombreArchivo =
                $"Planeacion_Logistica_{fechaInicio:yyyyMMdd}_{fechaFin:yyyyMMdd}.xlsx";


            return File(
                stream.ToArray(),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                nombreArchivo
            );
        }


    }
}