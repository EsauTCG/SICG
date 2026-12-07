using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Plataforma_CG.Filters;
using Plataforma_CG.Models;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Plataforma_CG.Controllers
{
    using ClosedXML.Excel;
    public class CalidadController : Controller
    {
        private readonly IConfiguration _configuration;
        private readonly IWebHostEnvironment _environment;

        public sealed class PlanAuditoriaDiaRequest
        {
            public string Fecha { get; set; }
            public int TotalCanales { get; set; }
            public List<MuestraAuditoriaDia> Muestras { get; set; } = new List<MuestraAuditoriaDia>();
        }

        public sealed class MuestraAuditoriaDia
        {
            public int Bloque { get; set; }
            public int Inicio { get; set; }
            public int Fin { get; set; }
            public int NumeroAleatorio { get; set; }
            public int NumeroSeleccionado { get; set; }
            public bool Auditada { get; set; }
        }

        public sealed class LiberarPendientesRequest
        {
            public List<CanalPendienteRequest> Canales { get; set; } = new List<CanalPendienteRequest>();
        }

        public sealed class CanalPendienteRequest
        {
            public string CanalId { get; set; }
            public string Arete { get; set; }
        }

        // Inyectamos la configuración para leer la cadena de conexión del appsettings.json
        public CalidadController(IConfiguration configuration, IWebHostEnvironment environment)
        {
            _configuration = configuration;
            _environment = environment;
        }

        public IActionResult Cuadrantes()
        {
            var listaCanales = new List<CanalViewModel>();
            string connectionStringTif = _configuration.GetConnectionString("CadenaMeatTIF");
            string connectionStringSigo = _configuration.GetConnectionString("DefaultConnection");

            string query = @"
    SELECT 
        a.Arete,
        a.ConsecutivoDia,
        c.Nombre as Lote,
        d.Referencia as Proveedor
    FROM Canal a
    INNER JOIN Produccion b ON a.ProduccionId = b.ProduccionId
    INNER JOIN Lote c ON b.LoteId = c.LoteId
    INNER JOIN SolicitudReferencia d ON c.LoteId = d.SolicitudProduccionId AND d.TipoReferenciaId = '3'
    WHERE CONVERT(Date, c.FechaProduccion) = CONVERT(Date, GETDATE())
    ORDER BY a.ConsecutivoDia ASC";

            using (SqlConnection connection = new SqlConnection(connectionStringTif))
            {
                SqlCommand command = new SqlCommand(query, connection);
                try
                {
                    connection.Open();
                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string consecutivo = reader["ConsecutivoDia"]?.ToString() ?? "0";

                            // Toma la fecha actual
                            string fechaFormato = DateTime.Today.ToString("yyyyMMdd");

                            var canal = new CanalViewModel
                            {
                                Id = $"{consecutivo}-{fechaFormato}",
                                Arete = reader["Arete"]?.ToString() ?? "",
                                Provider = reader["Proveedor"]?.ToString() ?? "Sin Proveedor",
                                Status = "Pendiente",

                                // Toma la fecha actual
                                Date = DateTime.Today.ToString("dd/MM/yyyy"),

                                Shift = "Mañana",
                                Lot = reader["Lote"]?.ToString() ?? "Sin Lote",
                                Records = new List<RegistroViewModel>()
                            };

                            listaCanales.Add(canal);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ModelState.AddModelError("", "Error al conectar con TIF_Meat: " + ex.Message);
                }
            }

            if (!listaCanales.Any())
                return View(listaCanales);

            try
            {
                using (var conn = new SqlConnection(connectionStringSigo))
                {
                    conn.Open();

                    var estatusMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    using (var cmd = new SqlCommand("SELECT CanalId, Estatus FROM PCC1B_Estatus", conn))
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            string key = rdr["CanalId"]?.ToString()?.Trim() ?? "";
                            string val = rdr["Estatus"]?.ToString() ?? "";
                            if (!string.IsNullOrEmpty(key))
                                estatusMap[key] = val;
                        }
                    }

                    using (var cmd = new SqlCommand(@"SELECT CanalId, Arete, Vista, Hallazgos, Cuadrantes, 
                        CuadrantesVerdes, CuadrantesAmarillos, CuadrantesRojos,
                        AccionCorrectiva, Reinspeccion, VerificacionC, VerificacionCumple, 
                        Observaciones, Inspector, FechaCaptura 
                        FROM PCC1B_Registros", conn))
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            string canalIdDb = rdr["CanalId"]?.ToString()?.Trim() ?? "";
                            var canal = listaCanales.FirstOrDefault(c => c.Id == canalIdDb);
                            if (canal == null) continue;

                            string hallazgos = rdr["Hallazgos"]?.ToString() ?? "";
                            string cuadrantes = rdr["Cuadrantes"]?.ToString() ?? "";
                            string verdes = rdr["CuadrantesVerdes"]?.ToString() ?? "";
                            string amarillos = rdr["CuadrantesAmarillos"]?.ToString() ?? "";
                            string rojos = rdr["CuadrantesRojos"]?.ToString() ?? "";

                            canal.Records.Add(new RegistroViewModel
                            {
                                Id = Guid.NewGuid().ToString(),
                                Side = rdr["Vista"]?.ToString() ?? "",
                                Findings = string.IsNullOrEmpty(hallazgos)
                                    ? new List<string>()
                                    : hallazgos.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(),
                                Quadrants = string.IsNullOrEmpty(cuadrantes)
                                    ? new List<int>()
                                    : cuadrantes.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                        .Select(int.Parse).ToList(),

                                CuadrantesVerdes = string.IsNullOrEmpty(verdes) ? new List<int>() : verdes.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList(),
                                CuadrantesAmarillos = string.IsNullOrEmpty(amarillos) ? new List<int>() : amarillos.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList(),
                                CuadrantesRojos = string.IsNullOrEmpty(rojos) ? new List<int>() : rojos.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList(),

                                CorrectiveAction = rdr["AccionCorrectiva"]?.ToString() ?? "",
                                Reinspection = rdr["Reinspeccion"]?.ToString() ?? "",
                                VerificationChannel = rdr["VerificacionC"]?.ToString() ?? "",
                                VerificationComplies = rdr["VerificacionCumple"] != DBNull.Value && (bool)rdr["VerificacionCumple"],
                                Observation = rdr["Observaciones"]?.ToString() ?? "",
                                Inspector = rdr["Inspector"]?.ToString() ?? "",
                                Datetime = rdr["FechaCaptura"] != DBNull.Value
                                    ? ((DateTime)rdr["FechaCaptura"]).ToString("dd/MM/yyyy hh:mm tt") : ""
                            });
                        }
                    }

                    var fotosMap = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        using (var cmd = new SqlCommand("SELECT CanalId, Vista, RutaArchivo FROM PCC1B_Fotos", conn))
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                string key = rdr["CanalId"]?.ToString()?.Trim() ?? "";
                                string vista = rdr["Vista"]?.ToString()?.Trim().ToUpperInvariant() ?? "";
                                string ruta = rdr["RutaArchivo"]?.ToString() ?? "";
                                if (string.IsNullOrEmpty(key)) continue;
                                if (!fotosMap.TryGetValue(key, out var dic)) { dic = new Dictionary<string, string>(); fotosMap[key] = dic; }
                                dic[vista] = ruta;
                            }
                        }
                    }
                    catch { /* PCC1B_Fotos aún no existe */ }

                    foreach (var canal in listaCanales)
                    {
                        string key = canal.Id?.Trim() ?? "";
                        if (estatusMap.TryGetValue(key, out string estatus))
                            canal.Status = estatus;

                        if (fotosMap.TryGetValue(key, out var fotos))
                        {
                            canal.FotoRealEXT = fotos.TryGetValue("EXT", out var fe) ? fe : "";
                            canal.FotoRealINT = fotos.TryGetValue("INT", out var fi) ? fi : "";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModelState.AddModelError("", "Error al cargar estatus desde SIGO: " + ex.Message);
            }

            return View(listaCanales);
        }

        [HttpPost]
        public async Task<IActionResult> SubirFotoCanal(IFormFile archivo, string canalId, string vista)
        {
            try
            {
                if (archivo == null || archivo.Length == 0)
                    return Json(new { success = false, message = "Archivo vacío." });

                string carpetaDestino = Path.Combine(_environment.WebRootPath, "uploads", "calidad");
                if (!Directory.Exists(carpetaDestino))
                    Directory.CreateDirectory(carpetaDestino);

                string extension = Path.GetExtension(archivo.FileName);
                if (string.IsNullOrEmpty(extension))
                    extension = ".jpg";

                string nombreSeguro = string.Join("_", canalId.Split(Path.GetInvalidFileNameChars()));
                string nombreArchivo = $"canal_{nombreSeguro}_{(vista ?? "EXT").Trim().ToUpperInvariant()}_{DateTime.Now:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}{extension}";
                string rutaFisica = Path.Combine(carpetaDestino, nombreArchivo);

                using (var stream = new FileStream(rutaFisica, FileMode.Create))
                {
                    await archivo.CopyToAsync(stream);
                }

                string ruta = $"/uploads/calidad/{nombreArchivo}";

                string connectionString = _configuration.GetConnectionString("DefaultConnection");
                using (SqlConnection conn = new SqlConnection(connectionString))
                {
                    string sqlMerge = @"
                IF EXISTS (SELECT 1 FROM PCC1B_Fotos WHERE CanalId = @CanalId AND Vista = @Vista)
                    UPDATE PCC1B_Fotos SET RutaArchivo = @Ruta, Inspector = @Inspector, Fecha = GETDATE() WHERE CanalId = @CanalId AND Vista = @Vista
                ELSE
                    INSERT INTO PCC1B_Fotos (CanalId, Vista, RutaArchivo, Inspector, Fecha) VALUES (@CanalId, @Vista, @Ruta, @Inspector, GETDATE())";

                    var parametros = new DynamicParameters();
                    parametros.Add("CanalId", canalId ?? "");
                    parametros.Add("Vista", (vista ?? "EXT").Trim().ToUpperInvariant());
                    parametros.Add("Ruta", ruta);
                    parametros.Add("Inspector", User.Identity?.Name ?? "Sistema");
                    conn.Execute(sqlMerge, parametros);
                }

                return Json(new { success = true, ruta = ruta, canalId = canalId ?? "", vista = (vista ?? "EXT").Trim().ToUpperInvariant() });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public IActionResult GuardarMonitoreo([FromBody] RegistroViewModel modelo, string canalId, string arete, string estatusGeneral, string verdes = "", string amarillos = "", string rojos = "")
        {
            try
            {
                string connectionString = _configuration.GetConnectionString("DefaultConnection");

                using (SqlConnection conn = new SqlConnection(connectionString))
                {
                    string sqlMerge = @"
                IF EXISTS (SELECT 1 FROM PCC1B_Registros WHERE CanalId = @CanalId AND Vista = @Side)
                BEGIN
                    UPDATE PCC1B_Registros 
                    SET Hallazgos = @FindingsStr, 
                        Cuadrantes = @QuadrantsStr, 
                        CuadrantesVerdes = @Verdes,
                        CuadrantesAmarillos = @Amarillos,
                        CuadrantesRojos = @Rojos,
                        AccionCorrectiva = @CorrectiveAction, 
                        Reinspeccion = @Reinspection, 
                        VerificacionC = @VerificationChannel, 
                        VerificacionCumple = @VerificationComplies, 
                        Observaciones = @Observation, 
                        Inspector = @Inspector, 
                        FechaCaptura = GETDATE()
                    WHERE CanalId = @CanalId AND Vista = @Side
                END
                ELSE
                BEGIN
                    INSERT INTO PCC1B_Registros 
                    (CanalId, Arete, Vista, Hallazgos, Cuadrantes, CuadrantesVerdes, CuadrantesAmarillos, CuadrantesRojos, AccionCorrectiva, Reinspeccion, VerificacionC, VerificacionCumple, Observaciones, Inspector, FechaCaptura) 
                    VALUES 
                    (@CanalId, @Arete, @Side, @FindingsStr, @QuadrantsStr, @Verdes, @Amarillos, @Rojos, @CorrectiveAction, @Reinspection, @VerificationChannel, @VerificationComplies, @Observation, @Inspector, GETDATE())
                END";

                    var parametros = new DynamicParameters();
                    parametros.Add("CanalId", canalId ?? "");
                    parametros.Add("Arete", arete ?? "");
                    parametros.Add("Side", modelo.Side ?? "");
                    parametros.Add("FindingsStr", string.Join(",", modelo.Findings ?? new List<string>()));
                    parametros.Add("QuadrantsStr", string.Join(",", modelo.Quadrants ?? new List<int>()));
                    parametros.Add("Verdes", verdes ?? "");
                    parametros.Add("Amarillos", amarillos ?? "");
                    parametros.Add("Rojos", rojos ?? "");
                    parametros.Add("CorrectiveAction", modelo.CorrectiveAction ?? "");
                    parametros.Add("Reinspection", modelo.Reinspection ?? "");
                    parametros.Add("VerificationChannel", modelo.VerificationChannel ?? "");
                    parametros.Add("VerificationComplies", modelo.VerificationComplies);
                    parametros.Add("Observation", modelo.Observation ?? "");
                    parametros.Add("Inspector", User.Identity?.Name ?? "Sistema");

                    conn.Execute(sqlMerge, parametros);

                    string mergeEstatus = @"
                IF EXISTS (SELECT 1 FROM PCC1B_Estatus WHERE CanalId = @CanalId)
                    UPDATE PCC1B_Estatus SET Estatus = @Estatus, FechaActualizacion = GETDATE() WHERE CanalId = @CanalId
                ELSE
                    INSERT INTO PCC1B_Estatus (CanalId, Estatus, FechaActualizacion) VALUES (@CanalId, @Estatus, GETDATE())";

                    conn.Execute(mergeEstatus, new { CanalId = canalId ?? "", Estatus = estatusGeneral ?? "En inspección" });
                }

                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public IActionResult ActualizarEstatusCanal(string canalId, string estatusGeneral)
        {
            try
            {
                string connectionString = _configuration.GetConnectionString("DefaultConnection");
                using (SqlConnection conn = new SqlConnection(connectionString))
                {
                    string mergeEstatus = @"
                IF EXISTS (SELECT 1 FROM PCC1B_Estatus WHERE CanalId = @CanalId)
                    UPDATE PCC1B_Estatus SET Estatus = @Estatus, FechaActualizacion = GETDATE() WHERE CanalId = @CanalId
                ELSE
                    INSERT INTO PCC1B_Estatus (CanalId, Estatus, FechaActualizacion) VALUES (@CanalId, @Estatus, GETDATE())";

                    var paramEstatus = new DynamicParameters();
                    paramEstatus.Add("CanalId", canalId ?? "");
                    paramEstatus.Add("Estatus", estatusGeneral ?? "");
                    conn.Execute(mergeEstatus, paramEstatus);
                }
                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public IActionResult GuardarRevisionAleatoria(string canalId, bool revisionCorrecta, string hallazgos, string cuadrantes, string observaciones)
        {
            try
            {
                string connectionString = _configuration.GetConnectionString("DefaultConnection");
                using (SqlConnection conn = new SqlConnection(connectionString))
                {
                    string sql = @"
IF EXISTS (SELECT 1 FROM PCC1B_Estatus WHERE CanalId = @CanalId)
BEGIN
    UPDATE PCC1B_Estatus
    SET Estatus = 'Revisión',
        RevisionRealizada = 1,
        RevisionCorrecta = @RevisionCorrecta,
        RevisionHallazgos = @Hallazgos,
        RevisionCuadrantes = @Cuadrantes,
        RevisionObservaciones = @Observaciones,
        RevisionInspector = @Inspector,
        RevisionFecha = GETDATE(),
        FechaActualizacion = GETDATE()
    WHERE CanalId = @CanalId;
END
ELSE
BEGIN
    INSERT INTO PCC1B_Estatus
        (CanalId, Estatus, RevisionRealizada, RevisionCorrecta, RevisionHallazgos,
         RevisionCuadrantes, RevisionObservaciones, RevisionInspector, RevisionFecha, FechaActualizacion)
    VALUES
        (@CanalId, 'Revisión', 1, @RevisionCorrecta, @Hallazgos,
         @Cuadrantes, @Observaciones, @Inspector, GETDATE(), GETDATE());
END";

                    var parametros = new
                    {
                        CanalId = canalId ?? "",
                        RevisionCorrecta = revisionCorrecta,
                        Hallazgos = hallazgos ?? "",
                        Cuadrantes = cuadrantes ?? "",
                        Observaciones = observaciones ?? "",
                        Inspector = User.Identity?.Name ?? "Auditor"
                    };

                    int guardado = conn.ExecuteScalar<int>(sql + "\nSELECT 1;", parametros);
                    if (guardado != 1)
                        return Json(new { success = false, message = "No se pudo registrar la auditoría para la canal." });
                }
                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public IActionResult LiberarPendientesSinHallazgos([FromBody] LiberarPendientesRequest modelo)
        {
            if (modelo?.Canales == null || modelo.Canales.Count == 0)
                return Json(new { success = false, message = "No hay canales pendientes para procesar." });
            if (modelo.Canales.Count > 1000)
                return Json(new { success = false, message = "El lote supera el máximo de 1,000 canales." });

            var canales = modelo.Canales
                .Where(c => !string.IsNullOrWhiteSpace(c?.CanalId))
                .GroupBy(c => c.CanalId.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            if (canales.Count == 0)
                return Json(new { success = false, message = "No se recibieron identificadores de canal válidos." });

            var liberadas = new List<string>();
            var omitidas = new List<string>();
            var todos = string.Join(",", new[] { 1, 2, 3, 4, 5, 6 });
            var inspector = User.Identity?.Name ?? "Sistema";
            const string guardarVista = @"
IF EXISTS (SELECT 1 FROM PCC1B_Registros WHERE CanalId = @CanalId AND Vista = @Vista)
BEGIN
    UPDATE PCC1B_Registros
    SET Hallazgos = '', Cuadrantes = @Cuadrantes, CuadrantesVerdes = @Verdes,
        CuadrantesAmarillos = '', CuadrantesRojos = '', AccionCorrectiva = 'N/A',
        Reinspeccion = 'SC', VerificacionC = @CanalId, VerificacionCumple = 1,
        Observaciones = @Observaciones, Inspector = @Inspector, FechaCaptura = GETDATE()
    WHERE CanalId = @CanalId AND Vista = @Vista;
END
ELSE
BEGIN
    INSERT INTO PCC1B_Registros
        (CanalId, Arete, Vista, Hallazgos, Cuadrantes, CuadrantesVerdes, CuadrantesAmarillos,
         CuadrantesRojos, AccionCorrectiva, Reinspeccion, VerificacionC, VerificacionCumple,
         Observaciones, Inspector, FechaCaptura)
    VALUES
        (@CanalId, @Arete, @Vista, '', @Cuadrantes, @Verdes, '', '', 'N/A', 'SC',
         @CanalId, 1, @Observaciones, @Inspector, GETDATE());
END";

            try
            {
                using var conn = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                conn.Open();
                using var tx = conn.BeginTransaction(IsolationLevel.Serializable);
                try
                {
                    foreach (var canal in canales)
                    {
                        var id = canal.CanalId.Trim();
                        var parametros = new
                        {
                            CanalId = id,
                            Arete = canal.Arete ?? "",
                            Cuadrantes = todos,
                            Verdes = todos,
                            Observaciones = "Canal liberada sin hallazgos (cierre diario).",
                            Inspector = inspector
                        };

                        int registrosExistentes = conn.ExecuteScalar<int>(
                            "SELECT COUNT(1) FROM PCC1B_Registros WITH (UPDLOCK, HOLDLOCK) WHERE CanalId = @CanalId",
                            new { CanalId = id }, tx);
                        string estatus = conn.QueryFirstOrDefault<string>(
                            "SELECT Estatus FROM PCC1B_Estatus WITH (UPDLOCK, HOLDLOCK) WHERE CanalId = @CanalId",
                            new { CanalId = id }, tx);
                        int auditoriaExistente = conn.ExecuteScalar<int>(
                            "SELECT COUNT(1) FROM PCC1B_Estatus WITH (UPDLOCK, HOLDLOCK) WHERE CanalId = @CanalId AND RevisionRealizada = 1",
                            new { CanalId = id }, tx);

                        if (registrosExistentes > 0 || auditoriaExistente > 0 || (!string.IsNullOrWhiteSpace(estatus) && !string.Equals(estatus, "Pendiente", StringComparison.OrdinalIgnoreCase)))
                        {
                            omitidas.Add(id);
                            continue;
                        }

                        foreach (var vista in new[] { "EXT", "INT" })
                            conn.Execute(guardarVista, new { parametros.CanalId, parametros.Arete, Vista = vista, parametros.Cuadrantes, parametros.Verdes, parametros.Observaciones, parametros.Inspector }, tx);

                        conn.Execute(@"
IF EXISTS (SELECT 1 FROM PCC1B_Estatus WHERE CanalId = @CanalId)
    UPDATE PCC1B_Estatus SET Estatus = 'Conforme', FechaActualizacion = GETDATE() WHERE CanalId = @CanalId
ELSE
    INSERT INTO PCC1B_Estatus (CanalId, Estatus, FechaActualizacion) VALUES (@CanalId, 'Conforme', GETDATE())",
                            new { CanalId = id }, tx);
                        liberadas.Add(id);
                    }

                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }

                return Json(new { success = true, liberadas, omitidas });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public IActionResult ObtenerPlanAuditoriaDia(string fecha)
        {
            if (!DateTime.TryParse(fecha, out var fechaPlan))
                return Json(new { success = false, message = "Indica una fecha válida." });

            try
            {
                using var conn = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                conn.Open();
                var row = conn.QueryFirstOrDefault<dynamic>(@"
SELECT PlanJson, Inspector, FechaActualizacion
FROM dbo.PCC1B_AuditoriaTurno
WHERE Fecha = @Fecha", new { Fecha = fechaPlan.Date });
                return Json(new { success = true, plan = row == null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>((string)row.PlanJson), inspector = row?.Inspector, actualizado = row?.FechaActualizacion });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public IActionResult GuardarPlanAuditoriaDia([FromBody] PlanAuditoriaDiaRequest modelo)
        {
            if (modelo == null || !DateTime.TryParse(modelo.Fecha, out var fechaPlan))
                return Json(new { success = false, message = "Indica una fecha válida." });
            if (modelo.TotalCanales < 1 || modelo.TotalCanales > 100000)
                return Json(new { success = false, message = "El aproximado debe estar entre 1 y 100,000 canales." });

            int bloques = (modelo.TotalCanales + 39) / 40;
            if (modelo.Muestras == null || modelo.Muestras.Count != bloques)
                return Json(new { success = false, message = "El plan debe incluir una muestra por cada bloque de hasta 40 canales." });
            for (int i = 0; i < bloques; i++)
            {
                var muestra = modelo.Muestras[i];
                int inicio = i * 40 + 1, fin = Math.Min((i + 1) * 40, modelo.TotalCanales);
                if (muestra.Bloque != i + 1 || muestra.Inicio != inicio || muestra.Fin != fin ||
                    muestra.NumeroAleatorio < inicio || muestra.NumeroAleatorio > fin ||
                    muestra.NumeroSeleccionado < Math.Max(inicio, muestra.NumeroAleatorio - 2) ||
                    muestra.NumeroSeleccionado > Math.Min(fin, muestra.NumeroAleatorio + 2))
                    return Json(new { success = false, message = "Una muestra tiene un número fuera del rango permitido." });
            }

            try
            {
                modelo.Fecha = fechaPlan.ToString("yyyy-MM-dd");
                var planJson = JsonSerializer.Serialize(modelo);
                using var conn = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                conn.Open();
                conn.Execute(@"
IF EXISTS (SELECT 1 FROM dbo.PCC1B_AuditoriaTurno WHERE Fecha = @Fecha)
    UPDATE dbo.PCC1B_AuditoriaTurno
    SET TotalCanales = @TotalCanales, PlanJson = @PlanJson, Inspector = @Inspector, FechaActualizacion = GETDATE()
    WHERE Fecha = @Fecha
ELSE
    INSERT INTO dbo.PCC1B_AuditoriaTurno (Fecha, TotalCanales, PlanJson, Inspector, FechaActualizacion)
    VALUES (@Fecha, @TotalCanales, @PlanJson, @Inspector, GETDATE())",
                    new { Fecha = fechaPlan.Date, modelo.TotalCanales, PlanJson = planJson, Inspector = User.Identity?.Name ?? "Auditor" });
                return Json(new { success = true, plan = modelo });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public IActionResult ReporteCumplimiento(string periodo = "dia", DateTime? fecha = null, bool excel = false)
        {
            DateTime referencia = (fecha ?? DateTime.Today).Date;
            periodo = (periodo ?? "dia").Trim().ToLowerInvariant();
            if (periodo is not ("dia" or "semana" or "mes")) periodo = "dia";

            DateTime inicio;
            DateTime finExclusivo;
            if (periodo == "semana")
            {
                int diasDesdeLunes = ((int)referencia.DayOfWeek + 6) % 7;
                inicio = referencia.AddDays(-diasDesdeLunes);
                finExclusivo = inicio.AddDays(7);
            }
            else if (periodo == "mes")
            {
                inicio = new DateTime(referencia.Year, referencia.Month, 1);
                finExclusivo = inicio.AddMonths(1);
            }
            else
            {
                inicio = referencia;
                finExclusivo = inicio.AddDays(1);
            }

            var modelo = new ReporteCumplimientoCalidadViewModel
            {
                Periodo = periodo,
                PeriodoNombre = periodo == "semana" ? "Semanal" : periodo == "mes" ? "Mensual" : "Diario",
                FechaReferencia = referencia,
                FechaInicio = inicio,
                FechaFin = finExclusivo.AddDays(-1)
            };

            try
            {
                var canales = new List<(string Id, DateTime Fecha)>();
                using (var connTif = new SqlConnection(_configuration.GetConnectionString("CadenaMeatTIF")))
                {
                    connTif.Open();
                    const string queryCanales = @"
SELECT a.ConsecutivoDia, CAST(c.FechaProduccion AS date) AS FechaProduccion
FROM Canal a
INNER JOIN Produccion b ON a.ProduccionId = b.ProduccionId
INNER JOIN Lote c ON b.LoteId = c.LoteId
INNER JOIN SolicitudReferencia d ON c.LoteId = d.SolicitudProduccionId AND d.TipoReferenciaId = '3'
WHERE c.FechaProduccion >= @Inicio AND c.FechaProduccion < @FinExclusivo
ORDER BY c.FechaProduccion, a.ConsecutivoDia";
                    var filas = connTif.Query(queryCanales, new { Inicio = inicio, FinExclusivo = finExclusivo }).ToList();
                    foreach (var fila in filas)
                    {
                        DateTime dia = Convert.ToDateTime(fila.FechaProduccion).Date;
                        string consecutivo = fila.ConsecutivoDia?.ToString() ?? "0";
                        canales.Add(($"{consecutivo}-{dia:yyyyMMdd}", dia));
                    }
                }

                canales = canales.GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
                var estatusPorCanal = new Dictionary<string, (string Estatus, bool Auditada)>(StringComparer.OrdinalIgnoreCase);
                var hallazgosPorCanal = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                var cuadrantesConHallazgosPorCanal = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
                List<int> LeerCuadrantes(string valor) => (valor ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(v => int.TryParse(v.Trim(), out var numero) ? numero : 0)
                    .Where(numero => numero >= 1 && numero <= 6)
                    .Distinct()
                    .ToList();
                using (var connSigo = new SqlConnection(_configuration.GetConnectionString("DefaultConnection")))
                {
                    connSigo.Open();
                    foreach (var loteIds in canales.Select(c => c.Id).Chunk(1000))
                    {
                        var estatusRows = connSigo.Query(@"
SELECT CanalId, Estatus, RevisionRealizada
FROM PCC1B_Estatus
WHERE CanalId IN @Ids", new { Ids = loteIds }).ToList();
                        foreach (var fila in estatusRows)
                        {
                            string id = (string)fila.CanalId;
                            estatusPorCanal[id] = (fila.Estatus?.ToString() ?? "Pendiente", fila.RevisionRealizada != null && (bool)fila.RevisionRealizada);
                        }

                        var registros = connSigo.Query(@"
SELECT CanalId, Hallazgos, Cuadrantes, CuadrantesAmarillos, CuadrantesRojos
FROM PCC1B_Registros
WHERE CanalId IN @Ids", new { Ids = loteIds }).ToList();
                        foreach (var fila in registros)
                        {
                            string id = (string)fila.CanalId;
                            if (!hallazgosPorCanal.TryGetValue(id, out var conjunto))
                                hallazgosPorCanal[id] = conjunto = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            string hallazgos = fila.Hallazgos?.ToString() ?? "";
                            var listaHallazgos = hallazgos.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(h => h.Trim()).Where(h => h.Length > 0).ToList();
                            foreach (var hallazgo in listaHallazgos)
                                conjunto.Add(hallazgo);

                            if (listaHallazgos.Count > 0)
                            {
                                var afectaciones = LeerCuadrantes(fila.CuadrantesAmarillos?.ToString())
                                    .Concat(LeerCuadrantes(fila.CuadrantesRojos?.ToString()))
                                    .Distinct()
                                    .ToList();
                                if (afectaciones.Count == 0)
                                    afectaciones = LeerCuadrantes(fila.Cuadrantes?.ToString());
                                if (!cuadrantesConHallazgosPorCanal.TryGetValue(id, out var cuadrantesCanal))
                                    cuadrantesConHallazgosPorCanal[id] = cuadrantesCanal = new HashSet<int>();
                                foreach (int cuadrante in afectaciones)
                                    cuadrantesCanal.Add(cuadrante);
                            }
                        }
                    }
                }

                bool EsAlimento(string h) => h.Equals("A", StringComparison.OrdinalIgnoreCase) || h.Contains("alimento", StringComparison.OrdinalIgnoreCase) || h.Contains("ingesta", StringComparison.OrdinalIgnoreCase);
                bool EsMateriaFecal(string h) => h.Equals("MF", StringComparison.OrdinalIgnoreCase) || h.Contains("materia fecal", StringComparison.OrdinalIgnoreCase);
                bool EsLeche(string h) => h.Equals("L", StringComparison.OrdinalIgnoreCase) || h.Contains("leche", StringComparison.OrdinalIgnoreCase);

                for (var dia = inicio; dia < finExclusivo; dia = dia.AddDays(1))
                {
                    var canalesDia = canales.Where(c => c.Fecha == dia).ToList();
                    var resumen = new ReporteCumplimientoCalidadDiaViewModel
                    {
                        Fecha = dia,
                        TotalCanales = canalesDia.Count,
                        Conformes = canalesDia.Count(c => estatusPorCanal.TryGetValue(c.Id, out var est) && est.Estatus == "Conforme"),
                        NoConformes = canalesDia.Count(c => estatusPorCanal.TryGetValue(c.Id, out var est) && est.Estatus == "No conforme"),
                        Auditadas = canalesDia.Count(c => estatusPorCanal.TryGetValue(c.Id, out var est) && est.Auditada),
                        ConHallazgos = canalesDia.Count(c => hallazgosPorCanal.TryGetValue(c.Id, out var hs) && hs.Count > 0),
                        MateriaFecal = canalesDia.Count(c => hallazgosPorCanal.TryGetValue(c.Id, out var hs) && hs.Any(EsMateriaFecal)),
                        Alimento = canalesDia.Count(c => hallazgosPorCanal.TryGetValue(c.Id, out var hs) && hs.Any(EsAlimento)),
                        Leche = canalesDia.Count(c => hallazgosPorCanal.TryGetValue(c.Id, out var hs) && hs.Any(EsLeche)),
                        OtrosHallazgos = canalesDia.Count(c => hallazgosPorCanal.TryGetValue(c.Id, out var hs) && hs.Any(h => !EsMateriaFecal(h) && !EsAlimento(h) && !EsLeche(h)))
                    };
                    for (int cuadrante = 1; cuadrante <= 6; cuadrante++)
                        resumen.CanalesConHallazgosPorCuadrante[cuadrante - 1] = canalesDia.Count(c => cuadrantesConHallazgosPorCanal.TryGetValue(c.Id, out var qs) && qs.Contains(cuadrante));
                    modelo.Dias.Add(resumen);
                }
            }
            catch (Exception ex)
            {
                modelo.Error = "No se pudo generar el reporte: " + ex.Message;
            }

            if (excel)
            {
                if (!string.IsNullOrEmpty(modelo.Error)) return BadRequest(modelo.Error);
                return ExportarReporteCumplimientoExcel(modelo);
            }
            return View("ReporteCumplimiento", modelo);
        }

        private IActionResult ExportarReporteCumplimientoExcel(ReporteCumplimientoCalidadViewModel modelo)
        {
            using var libro = new XLWorkbook();
            var resumen = libro.Worksheets.Add("Resumen");
            resumen.Cell("A1").Value = "REPORTE DE CUMPLIMIENTO PCC1B";
            resumen.Range("A1:C1").Merge();
            resumen.Cell("A1").Style.Font.Bold = true;
            resumen.Cell("A1").Style.Font.FontSize = 16;
            resumen.Cell("A1").Style.Font.FontColor = XLColor.White;
            resumen.Range("A1:C1").Style.Fill.BackgroundColor = XLColor.FromHtml("#7A303B");
            resumen.Cell("A2").Value = "Periodo";
            resumen.Cell("B2").Value = modelo.PeriodoNombre;
            resumen.Cell("A3").Value = "Fechas";
            resumen.Cell("B3").Value = modelo.FechaInicio == modelo.FechaFin
                ? modelo.FechaInicio.ToString("dd/MM/yyyy")
                : $"{modelo.FechaInicio:dd/MM/yyyy} al {modelo.FechaFin:dd/MM/yyyy}";
            resumen.Cell("A5").Value = "Indicador";
            resumen.Cell("B5").Value = "Canales";
            resumen.Cell("C5").Value = "% del total";
            resumen.Range("A5:C5").Style.Font.Bold = true;
            resumen.Range("A5:C5").Style.Fill.BackgroundColor = XLColor.FromHtml("#EADDE0");

            var indicadores = new (string Nombre, int Cantidad, double Porcentaje)[]
            {
                ("Total de canales", modelo.TotalCanales, modelo.TotalCanales > 0 ? 100 : 0),
                ("Conformes / cumplimiento", modelo.Conformes, modelo.PorcentajeCumplimiento),
                ("No conformes", modelo.NoConformes, modelo.TotalCanales > 0 ? modelo.NoConformes * 100.0 / modelo.TotalCanales : 0),
                ("Auditadas", modelo.Auditadas, modelo.TotalCanales > 0 ? modelo.Auditadas * 100.0 / modelo.TotalCanales : 0),
                ("Canales con hallazgos", modelo.ConHallazgos, modelo.PorcentajeHallazgos),
                ("Materia fecal", modelo.MateriaFecal, modelo.PorcentajeMateriaFecal),
                ("Alimento / ingesta", modelo.Alimento, modelo.PorcentajeAlimento),
                ("Leche", modelo.Leche, modelo.PorcentajeLeche),
                ("Otros hallazgos", modelo.OtrosHallazgos, modelo.PorcentajeOtrosHallazgos)
            };
            int fila = 6;
            foreach (var indicador in indicadores)
            {
                resumen.Cell(fila, 1).Value = indicador.Nombre;
                resumen.Cell(fila, 2).Value = indicador.Cantidad;
                resumen.Cell(fila, 3).Value = indicador.Porcentaje / 100.0;
                resumen.Cell(fila, 3).Style.NumberFormat.Format = "0.0%";
                fila++;
            }
            resumen.Range(5, 1, fila - 1, 3).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            resumen.Range(5, 1, fila - 1, 3).Style.Border.InsideBorder = XLBorderStyleValues.Hair;
            resumen.Column(1).Width = 34;
            resumen.Column(2).Width = 16;
            resumen.Column(3).Width = 18;
            resumen.SheetView.FreezeRows(5);

            int filaCuadrantes = fila + 2;
            resumen.Cell(filaCuadrantes, 1).Value = "Hallazgos por cuadrante";
            resumen.Range(filaCuadrantes, 1, filaCuadrantes, 3).Merge();
            resumen.Range(filaCuadrantes, 1, filaCuadrantes, 3).Style.Font.Bold = true;
            resumen.Range(filaCuadrantes, 1, filaCuadrantes, 3).Style.Fill.BackgroundColor = XLColor.FromHtml("#EADDE0");
            resumen.Cell(filaCuadrantes + 1, 1).Value = "Cuadrante";
            resumen.Cell(filaCuadrantes + 1, 2).Value = "Canales con hallazgo";
            resumen.Cell(filaCuadrantes + 1, 3).Value = "% de canales del periodo";
            resumen.Range(filaCuadrantes + 1, 1, filaCuadrantes + 1, 3).Style.Font.Bold = true;
            for (int q = 1; q <= 6; q++)
            {
                int row = filaCuadrantes + 1 + q;
                int cantidad = modelo.CanalesConHallazgosPorCuadrante[q - 1];
                resumen.Cell(row, 1).Value = $"Cuadrante {q}";
                resumen.Cell(row, 2).Value = cantidad;
                resumen.Cell(row, 3).Value = modelo.TotalCanales > 0 ? cantidad * 1.0 / modelo.TotalCanales : 0;
                resumen.Cell(row, 3).Style.NumberFormat.Format = "0.0%";
            }
            resumen.Range(filaCuadrantes + 1, 1, filaCuadrantes + 7, 3).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            resumen.Range(filaCuadrantes + 1, 1, filaCuadrantes + 7, 3).Style.Border.InsideBorder = XLBorderStyleValues.Hair;

            var detalle = libro.Worksheets.Add("Detalle diario");
            string[] encabezados = { "FECHA", "CANALES", "CONFORMES", "% CUMPLIMIENTO", "NO CONFORMES", "AUDITADAS", "CON HALLAZGOS", "% CON HALLAZGOS", "MATERIA FECAL", "% MATERIA FECAL", "ALIMENTO / INGESTA", "% ALIMENTO", "LECHE", "% LECHE", "OTROS", "% OTROS" };
            for (int i = 0; i < encabezados.Length; i++) detalle.Cell(1, i + 1).Value = encabezados[i];
            detalle.Range("A1:P1").Style.Font.Bold = true;
            detalle.Range("A1:P1").Style.Font.FontColor = XLColor.White;
            detalle.Range("A1:P1").Style.Fill.BackgroundColor = XLColor.FromHtml("#7A303B");
            int filaDia = 2;
            foreach (var dia in modelo.Dias)
            {
                detalle.Cell(filaDia, 1).Value = dia.Fecha;
                detalle.Cell(filaDia, 1).Style.DateFormat.Format = "dd/mm/yyyy";
                detalle.Cell(filaDia, 2).Value = dia.TotalCanales;
                detalle.Cell(filaDia, 3).Value = dia.Conformes;
                detalle.Cell(filaDia, 4).Value = dia.PorcentajeCumplimiento / 100.0;
                detalle.Cell(filaDia, 4).Style.NumberFormat.Format = "0.0%";
                detalle.Cell(filaDia, 5).Value = dia.NoConformes;
                detalle.Cell(filaDia, 6).Value = dia.Auditadas;
                detalle.Cell(filaDia, 7).Value = dia.ConHallazgos;
                detalle.Cell(filaDia, 8).Value = dia.PorcentajeHallazgos / 100.0;
                detalle.Cell(filaDia, 8).Style.NumberFormat.Format = "0.0%";
                detalle.Cell(filaDia, 9).Value = dia.MateriaFecal;
                detalle.Cell(filaDia, 10).Value = dia.TotalCanales > 0 ? dia.MateriaFecal * 1.0 / dia.TotalCanales : 0;
                detalle.Cell(filaDia, 10).Style.NumberFormat.Format = "0.0%";
                detalle.Cell(filaDia, 11).Value = dia.Alimento;
                detalle.Cell(filaDia, 12).Value = dia.TotalCanales > 0 ? dia.Alimento * 1.0 / dia.TotalCanales : 0;
                detalle.Cell(filaDia, 12).Style.NumberFormat.Format = "0.0%";
                detalle.Cell(filaDia, 13).Value = dia.Leche;
                detalle.Cell(filaDia, 14).Value = dia.TotalCanales > 0 ? dia.Leche * 1.0 / dia.TotalCanales : 0;
                detalle.Cell(filaDia, 14).Style.NumberFormat.Format = "0.0%";
                detalle.Cell(filaDia, 15).Value = dia.OtrosHallazgos;
                detalle.Cell(filaDia, 16).Value = dia.TotalCanales > 0 ? dia.OtrosHallazgos * 1.0 / dia.TotalCanales : 0;
                detalle.Cell(filaDia, 16).Style.NumberFormat.Format = "0.0%";
                filaDia++;
            }
            if (filaDia > 2) detalle.Range(1, 1, filaDia - 1, 16).CreateTable("DetalleCumplimiento");
            detalle.Columns(1, 16).AdjustToContents();
            detalle.SheetView.FreezeRows(1);
            detalle.PageSetup.PageOrientation = XLPageOrientation.Landscape;
            detalle.PageSetup.FitToPages(1, 0);
            detalle.PageSetup.SetRowsToRepeatAtTop(1, 1);

            var detalleCuadrantes = libro.Worksheets.Add("Cuadrantes diarios");
            detalleCuadrantes.Cell(1, 1).Value = "FECHA";
            detalleCuadrantes.Cell(1, 2).Value = "CANALES";
            for (int q = 1; q <= 6; q++)
            {
                detalleCuadrantes.Cell(1, 2 + q * 2 - 1).Value = $"CUADRANTE {q}";
                detalleCuadrantes.Cell(1, 2 + q * 2).Value = $"% CUADRANTE {q}";
            }
            detalleCuadrantes.Range("A1:N1").Style.Font.Bold = true;
            detalleCuadrantes.Range("A1:N1").Style.Font.FontColor = XLColor.White;
            detalleCuadrantes.Range("A1:N1").Style.Fill.BackgroundColor = XLColor.FromHtml("#7A303B");
            int filaCuadranteDia = 2;
            foreach (var dia in modelo.Dias)
            {
                detalleCuadrantes.Cell(filaCuadranteDia, 1).Value = dia.Fecha;
                detalleCuadrantes.Cell(filaCuadranteDia, 1).Style.DateFormat.Format = "dd/mm/yyyy";
                detalleCuadrantes.Cell(filaCuadranteDia, 2).Value = dia.TotalCanales;
                for (int q = 1; q <= 6; q++)
                {
                    int cantidad = dia.CanalesConHallazgosPorCuadrante[q - 1];
                    int countCol = 2 + q * 2 - 1;
                    int pctCol = countCol + 1;
                    detalleCuadrantes.Cell(filaCuadranteDia, countCol).Value = cantidad;
                    detalleCuadrantes.Cell(filaCuadranteDia, pctCol).Value = dia.TotalCanales > 0 ? cantidad * 1.0 / dia.TotalCanales : 0;
                    detalleCuadrantes.Cell(filaCuadranteDia, pctCol).Style.NumberFormat.Format = "0.0%";
                }
                filaCuadranteDia++;
            }
            if (filaCuadranteDia > 2) detalleCuadrantes.Range(1, 1, filaCuadranteDia - 1, 14).CreateTable("HallazgosCuadrantesDiarios");
            detalleCuadrantes.Columns(1, 14).AdjustToContents();
            detalleCuadrantes.SheetView.FreezeRows(1);

            using var stream = new MemoryStream();
            libro.SaveAs(stream);
            string sufijo = modelo.Periodo == "dia" ? modelo.FechaInicio.ToString("yyyyMMdd") : $"{modelo.FechaInicio:yyyyMMdd}_{modelo.FechaFin:yyyyMMdd}";
            return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"Cumplimiento_PCC1B_{modelo.Periodo}_{sufijo}.xlsx");
        }

        [HttpGet]
        public IActionResult Historico(DateTime? fecha, int pagina = 1, bool soloAuditoriasDia = false, string filtroDia = "")
        {
            int registrosPorPagina = 100;
            pagina = Math.Max(1, pagina);
            int offset = (pagina - 1) * registrosPorPagina;

            // Si no se recibe fecha, asigna la fecha actual
            DateTime fechaFiltro = fecha ?? DateTime.Today;

            ViewBag.FechaSeleccionada = fechaFiltro.ToString("yyyy-MM-dd");
            ViewBag.PaginaActual = pagina;

            string fechaId = fechaFiltro.ToString("yyyyMMdd");
            var listaCanales = new List<CanalViewModel>();

            try
            {
                string connectionStringTif = _configuration.GetConnectionString("CadenaMeatTIF");
                string connectionStringSigo = _configuration.GetConnectionString("DefaultConnection");

                using (var connTif = new SqlConnection(connectionStringTif))
                {
                    connTif.Open();
                    string queryCanales = @"
                    SELECT 
                        a.Arete,
                        a.ConsecutivoDia,
                        c.Nombre as Lote,
                        d.Referencia as Proveedor
                    FROM Canal a
                    INNER JOIN Produccion b ON a.ProduccionId = b.ProduccionId
                    INNER JOIN Lote c ON b.LoteId = c.LoteId
                    INNER JOIN SolicitudReferencia d ON c.LoteId = d.SolicitudProduccionId AND d.TipoReferenciaId = '3'
                    WHERE CONVERT(Date, c.FechaProduccion) = CONVERT(Date, @FechaFiltro)
                    ORDER BY a.ConsecutivoDia ASC
                    ";

                    var canalesRaw = connTif.Query(queryCanales, new { FechaFiltro = fechaFiltro.Date }).ToList();

                    foreach (var row in canalesRaw)
                    {
                        string consecutivo = row.ConsecutivoDia?.ToString() ?? "0";
                        listaCanales.Add(new CanalViewModel
                        {
                            Id = $"{consecutivo}-{fechaId}",
                            Arete = row.Arete?.ToString() ?? "",
                            Provider = row.Proveedor?.ToString() ?? "Sin Proveedor",
                            Status = "Pendiente",
                            Date = fechaFiltro.ToString("dd/MM/yyyy"),
                            Lot = row.Lote?.ToString() ?? "Sin Lote",
                            Records = new List<RegistroViewModel>()
                        });
                    }
                }

                var idsPagina = listaCanales.Select(c => c.Id).ToList();

                if (idsPagina.Any())
                {
                    using (var connSigo = new SqlConnection(connectionStringSigo))
                    {
                        connSigo.Open();

                        string queryEstatus = "SELECT CanalId, Estatus, RevisionRealizada, RevisionCorrecta, RevisionHallazgos, RevisionCuadrantes, RevisionObservaciones, RevisionInspector FROM PCC1B_Estatus WHERE CanalId IN @IdsPagina";
                        var estatusRows = connSigo.Query(queryEstatus, new { IdsPagina = idsPagina }).ToList();
                        var estatusDict = estatusRows.ToDictionary(e => (string)e.CanalId, e => e);

                        string queryRegistros = @"
                        SELECT CanalId, Arete, Vista, Hallazgos, Cuadrantes, 
                            CuadrantesVerdes, CuadrantesAmarillos, CuadrantesRojos,
                            AccionCorrectiva, Reinspeccion, VerificacionC, VerificacionCumple, 
                            Observaciones, Inspector, FechaCaptura 
                        FROM PCC1B_Registros
                        WHERE CanalId IN @IdsPagina";

                        var registrosRows = connSigo.Query(queryRegistros, new { IdsPagina = idsPagina })
                            .GroupBy(r => (string)r.CanalId)
                            .ToDictionary(g => g.Key, g => g.ToList());

                        foreach (var canal in listaCanales)
                        {
                            if (estatusDict.TryGetValue(canal.Id, out var est))
                            {
                                canal.Status = est.Estatus?.ToString() ?? "Pendiente";
                                canal.RevisionRealizada = est.RevisionRealizada != null && (bool)est.RevisionRealizada;
                                canal.RevisionCorrecta = est.RevisionCorrecta != null ? (bool?)est.RevisionCorrecta : null;
                                canal.RevisionHallazgos = est.RevisionHallazgos?.ToString() ?? "";
                                canal.RevisionCuadrantes = est.RevisionCuadrantes?.ToString() ?? "";
                                canal.RevisionObservaciones = est.RevisionObservaciones?.ToString() ?? "";
                                canal.RevisionInspector = est.RevisionInspector?.ToString() ?? "";
                            }

                            if (registrosRows.TryGetValue(canal.Id, out var registrosCanal))
                            {
                                foreach (var reg in registrosCanal)
                                {
                                    string hallazgos = (string)(reg.Hallazgos ?? "");
                                    string cuadrantes = (string)(reg.Cuadrantes ?? "");
                                    string verdes = (string)(reg.CuadrantesVerdes ?? "");
                                    string amarillos = (string)(reg.CuadrantesAmarillos ?? "");
                                    string rojos = (string)(reg.CuadrantesRojos ?? "");

                                    canal.Records.Add(new RegistroViewModel
                                    {
                                        Id = Guid.NewGuid().ToString(),
                                        Side = (string)(reg.Vista ?? ""),
                                        Findings = string.IsNullOrEmpty(hallazgos) ? new List<string>() : hallazgos.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(),
                                        Quadrants = string.IsNullOrEmpty(cuadrantes) ? new List<int>() : cuadrantes.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList(),
                                        CuadrantesVerdes = string.IsNullOrEmpty(verdes) ? new List<int>() : verdes.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList(),
                                        CuadrantesAmarillos = string.IsNullOrEmpty(amarillos) ? new List<int>() : amarillos.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList(),
                                        CuadrantesRojos = string.IsNullOrEmpty(rojos) ? new List<int>() : rojos.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList(),
                                        CorrectiveAction = (string)(reg.AccionCorrectiva ?? ""),
                                        Reinspection = (string)(reg.Reinspeccion ?? ""),
                                        VerificationChannel = (string)(reg.VerificacionC ?? ""),
                                        VerificationComplies = reg.VerificacionCumple != null && (bool)reg.VerificacionCumple,
                                        Observation = (string)(reg.Observaciones ?? ""),
                                        Inspector = (string)(reg.Inspector ?? ""),
                                        Datetime = reg.FechaCaptura != null ? ((DateTime)reg.FechaCaptura).ToString("dd/MM/yyyy hh:mm tt") : ""
                                    });
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModelState.AddModelError("", "Error al cargar historico: " + ex.Message);
            }

            ViewBag.TotalCanalesDia = listaCanales.Count;
            ViewBag.ConformesDia = listaCanales.Count(c => c.Status == "Conforme");
            ViewBag.NoConformesDia = listaCanales.Count(c => c.Status == "No conforme");
            ViewBag.AuditadasDia = listaCanales.Count(c => c.RevisionRealizada);
            ViewBag.AuditOkDia = listaCanales.Count(c => c.RevisionRealizada && c.RevisionCorrecta == true);
            ViewBag.ConHallazgosDia = listaCanales.Count(c => c.Records != null && c.Records.Any(r => r.Findings != null && r.Findings.Any()));
            bool TieneTipoHallazgo(CanalViewModel canal, Func<string, bool> coincide) =>
                canal.Records != null && canal.Records.Any(r => r.Findings != null && r.Findings.Any(f => coincide((f ?? "").Trim())));
            bool EsAlimento(string f) => f.Equals("A", StringComparison.OrdinalIgnoreCase) || f.Contains("alimento", StringComparison.OrdinalIgnoreCase) || f.Contains("ingesta", StringComparison.OrdinalIgnoreCase);
            bool EsMateriaFecal(string f) => f.Equals("MF", StringComparison.OrdinalIgnoreCase) || f.Contains("materia fecal", StringComparison.OrdinalIgnoreCase);
            bool EsLeche(string f) => f.Equals("L", StringComparison.OrdinalIgnoreCase) || f.Contains("leche", StringComparison.OrdinalIgnoreCase);
            int canalesConAlimento = listaCanales.Count(c => TieneTipoHallazgo(c, EsAlimento));
            int canalesConMateriaFecal = listaCanales.Count(c => TieneTipoHallazgo(c, EsMateriaFecal));
            int canalesConLeche = listaCanales.Count(c => TieneTipoHallazgo(c, EsLeche));
            int canalesConOtrosHallazgos = listaCanales.Count(c => TieneTipoHallazgo(c, f => !EsAlimento(f) && !EsMateriaFecal(f) && !EsLeche(f)));
            ViewBag.CanalesConAlimentoDia = canalesConAlimento;
            ViewBag.CanalesConMateriaFecalDia = canalesConMateriaFecal;
            ViewBag.CanalesConLecheDia = canalesConLeche;
            ViewBag.CanalesConOtrosHallazgosDia = canalesConOtrosHallazgos;
            filtroDia = (filtroDia ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(filtroDia) && soloAuditoriasDia) filtroDia = "auditada";
            if (filtroDia is not ("conforme" or "no-conforme" or "hallazgos" or "auditada")) filtroDia = "";
            ViewBag.FiltroDia = filtroDia;
            ViewBag.SoloAuditoriasDia = filtroDia == "auditada";
            var canalesParaMostrar = filtroDia switch
            {
                "conforme" => listaCanales.Where(c => c.Status == "Conforme").ToList(),
                "no-conforme" => listaCanales.Where(c => c.Status == "No conforme").ToList(),
                "hallazgos" => listaCanales.Where(c => c.Records != null && c.Records.Any(r => r.Findings != null && r.Findings.Any())).ToList(),
                "auditada" => listaCanales.Where(c => c.RevisionRealizada).ToList(),
                _ => listaCanales
            };
            int totalPaginas = Math.Max(1, (int)Math.Ceiling(canalesParaMostrar.Count / (double)registrosPorPagina));
            pagina = Math.Min(pagina, totalPaginas);
            offset = (pagina - 1) * registrosPorPagina;
            ViewBag.PaginaActual = pagina;
            ViewBag.TieneMasPaginas = pagina < totalPaginas;
            ViewBag.TotalPaginas = totalPaginas;

            var canalesPagina = canalesParaMostrar.Skip(offset).Take(registrosPorPagina).ToList();
            return View(canalesPagina);
        }

        [HttpGet]
        public IActionResult CuadrantesData()
        {
            var listaCanales = new List<CanalViewModel>();
            try
            {
                string connectionStringTif = _configuration.GetConnectionString("CadenaMeatTIF");
                string connectionStringSigo = _configuration.GetConnectionString("DefaultConnection");

                string query = @"
                SELECT 
                    a.Arete,
                    a.ConsecutivoDia,
                    c.Nombre as Lote,
                    d.Referencia as Proveedor
                FROM Canal a
                INNER JOIN Produccion b ON a.ProduccionId = b.ProduccionId
                INNER JOIN Lote c ON b.LoteId = c.LoteId
                INNER JOIN SolicitudReferencia d ON c.LoteId = d.SolicitudProduccionId AND d.TipoReferenciaId = '3'
                WHERE CONVERT(Date, c.FechaProduccion) = CONVERT(Date, GETDATE())
                ORDER BY a.ConsecutivoDia ASC";

                using (SqlConnection connection = new SqlConnection(connectionStringTif))
                {
                    SqlCommand command = new SqlCommand(query, connection);
                    connection.Open();
                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string consecutivo = reader["ConsecutivoDia"]?.ToString() ?? "0";
                            string fechaFormato = DateTime.Today.ToString("yyyyMMdd");

                            listaCanales.Add(new CanalViewModel
                            {
                                Id = $"{consecutivo}-{fechaFormato}",
                                Arete = reader["Arete"]?.ToString() ?? "",
                                Provider = reader["Proveedor"]?.ToString() ?? "Sin Proveedor",
                                Status = "Pendiente",
                                Date = DateTime.Today.ToString("dd/MM/yyyy"),
                                Shift = "Mañana",
                                Lot = reader["Lote"]?.ToString() ?? "Sin Lote",
                                Records = new List<RegistroViewModel>()
                            });
                        }
                    }
                }

                using (var conn = new SqlConnection(connectionStringSigo))
                {
                    conn.Open();

                    var estatusMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    using (var cmd = new SqlCommand("SELECT CanalId, Estatus FROM PCC1B_Estatus", conn))
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            string key = rdr["CanalId"]?.ToString()?.Trim() ?? "";
                            if (!string.IsNullOrEmpty(key)) estatusMap[key] = rdr["Estatus"]?.ToString() ?? "";
                        }
                    }

                    using (var cmd = new SqlCommand(@"SELECT Id, CanalId, Arete, Vista, Hallazgos, Cuadrantes, 
                        CuadrantesVerdes, CuadrantesAmarillos, CuadrantesRojos, 
                        AccionCorrectiva, Reinspeccion, VerificacionC, VerificacionCumple, 
                        Observaciones, Inspector, FechaCaptura 
                        FROM PCC1B_Registros", conn))
                    using (var rdr = cmd.ExecuteReader())
                    {
                        while (rdr.Read())
                        {
                            try
                            {
                                string canalIdDb = rdr["CanalId"]?.ToString()?.Trim() ?? "";
                                var canal = listaCanales.FirstOrDefault(c => c.Id == canalIdDb);
                                if (canal == null) continue;

                                string hallazgos = rdr["Hallazgos"]?.ToString() ?? "";
                                string cuadrantes = rdr["Cuadrantes"]?.ToString() ?? "";
                                string verdes = rdr["CuadrantesVerdes"]?.ToString() ?? "";
                                string amarillos = rdr["CuadrantesAmarillos"]?.ToString() ?? "";
                                string rojos = rdr["CuadrantesRojos"]?.ToString() ?? "";

                                bool verificationComplies = false;
                                var vcVal = rdr["VerificacionCumple"];
                                if (vcVal != DBNull.Value && vcVal != null)
                                {
                                    string vcStr = vcVal.ToString().Trim().ToLower();
                                    verificationComplies = (vcStr == "1" || vcStr == "true");
                                }

                                canal.Records.Add(new RegistroViewModel
                                {
                                    Id = rdr["Id"]?.ToString() ?? Guid.NewGuid().ToString(),
                                    Side = rdr["Vista"]?.ToString() ?? "",
                                    Findings = string.IsNullOrEmpty(hallazgos) ? new List<string>() : hallazgos.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList(),
                                    Quadrants = string.IsNullOrEmpty(cuadrantes) ? new List<int>() : cuadrantes.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => { int.TryParse(s.Trim(), out int v); return v; }).Where(v => v > 0).ToList(),
                                    CuadrantesVerdes = string.IsNullOrEmpty(verdes) ? new List<int>() : verdes.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => { int.TryParse(s.Trim(), out int v); return v; }).Where(v => v > 0).ToList(),
                                    CuadrantesAmarillos = string.IsNullOrEmpty(amarillos) ? new List<int>() : amarillos.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => { int.TryParse(s.Trim(), out int v); return v; }).Where(v => v > 0).ToList(),
                                    CuadrantesRojos = string.IsNullOrEmpty(rojos) ? new List<int>() : rojos.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => { int.TryParse(s.Trim(), out int v); return v; }).Where(v => v > 0).ToList(),
                                    CorrectiveAction = rdr["AccionCorrectiva"]?.ToString() ?? "",
                                    Reinspection = rdr["Reinspeccion"]?.ToString() ?? "",
                                    VerificationChannel = rdr["VerificacionC"]?.ToString() ?? "",
                                    VerificationComplies = verificationComplies,
                                    Observation = rdr["Observaciones"]?.ToString() ?? "",
                                    Inspector = rdr["Inspector"]?.ToString() ?? "",
                                    Datetime = rdr["FechaCaptura"] != DBNull.Value ? Convert.ToDateTime(rdr["FechaCaptura"]).ToString("dd/MM/yyyy hh:mm tt") : ""
                                });
                            }
                            catch { continue; }
                        }
                    }

                    var fotosMap = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        using (var cmd = new SqlCommand("SELECT CanalId, Vista, RutaArchivo FROM PCC1B_Fotos", conn))
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                string key = rdr["CanalId"]?.ToString()?.Trim() ?? "";
                                string vista = rdr["Vista"]?.ToString()?.Trim().ToUpperInvariant() ?? "";
                                string ruta = rdr["RutaArchivo"]?.ToString() ?? "";
                                if (string.IsNullOrEmpty(key)) continue;
                                if (!fotosMap.TryGetValue(key, out var dic)) { dic = new Dictionary<string, string>(); fotosMap[key] = dic; }
                                dic[vista] = ruta;
                            }
                        }
                    }
                    catch { /* PCC1B_Fotos aún no existe */ }

                    foreach (var canal in listaCanales)
                    {
                        if (estatusMap.TryGetValue(canal.Id, out string estatus))
                            canal.Status = estatus;
                        if (fotosMap.TryGetValue(canal.Id, out var fotos))
                        {
                            canal.FotoRealEXT = fotos.TryGetValue("EXT", out var fe) ? fe : "";
                            canal.FotoRealINT = fotos.TryGetValue("INT", out var fi) ? fi : "";
                        }
                    }
                }

                return Json(listaCanales);
            }
            catch (Exception ex)
            {
                return Json(new { error = ex.Message });
            }
        }
    }
}
