using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;

namespace Plataforma_CG.Services
{
    public class TransferenciaSyncService
    {
        private readonly AppDbContext _context;
        private readonly IConfiguration _cfg;
        private readonly ILogger<TransferenciaSyncService> _logger;

        private const int BatchSize = 50;
        private const int MaxIntentos = 5;
        private const int Cmd = 600;

        private const string AlmacenSalidaTif = "TCTCP1";
        private const int UsuarioId = 1000;
        private const string DeviceId = "TRANSFERENCIA_WEB_SIGO";

        public TransferenciaSyncService(
            AppDbContext context,
            IConfiguration cfg,
            ILogger<TransferenciaSyncService> logger)
        {
            _context = context;
            _cfg = cfg;
            _logger = logger;
        }

        private sealed class SyncJobRow
        {
            public int JobId { get; set; }
            public int TransferenciaId { get; set; }
            public string Estado { get; set; } = "";
        }

        private sealed class SyncDetRow
        {
            public int SyncDetalleId { get; set; }
            public int JobId { get; set; }
            public string CodigoEtiqueta { get; set; } = "";
            public string Estado { get; set; } = "";
            public int Intentos { get; set; }
        }

        private sealed class TransferenciaDestinoRow
        {
            public int TransferenciaId { get; set; }
            public int? SerieId { get; set; }
            public string Sucursal { get; set; } = "";
            public string DestinoAlmacen { get; set; } = "";
        }

        private sealed class EtiquetaActivaRow
        {
            public string CodigoEtiqueta { get; set; } = "";
            public int ProduccionId { get; set; }
        }

        private sealed class ProduccionEstadoTransferenciaRow
        {
            public int ProduccionId { get; set; }
            public string Articulo { get; set; } = "";
            public decimal PesoNeto { get; set; }
            public string Almacen { get; set; } = "";
            public bool Estatus { get; set; }
        }

        // La direccion depende de SerieId, no del nombre ni de un prefijo.
        private bool EsDestinoTif(TransferenciaDestinoRow t)
        {
            return t.SerieId == 1;
        }

        private static string NormalizarEtiqueta(string? value) =>
            (value ?? "").Trim().ToUpperInvariant();

        /// <summary>
        /// NUEVO:
        /// Llamar esto justo después de crear el Job/Detalle.
        /// Resuelve de inmediato las etiquetas que YA viven en P1.
        /// Lo que no esté en P1 se queda pendiente para el worker/TIF.
        /// </summary>
        public async Task<int> ProcesarPendientesP1DirectoAsync(int jobId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync(ct);

            var job = await conn.QueryFirstOrDefaultAsync<SyncJobRow>(@"
SELECT TOP 1
    j.JobId,
    j.TransferenciaId,
    j.Estado
FROM dbo.TransferenciaSyncJob j
WHERE j.JobId = @JobId;",
                new { JobId = jobId });

            if (job == null)
                return 0;

            TransferenciaDestinoRow? t;
            try
            {
                t = await conn.QuerySingleOrDefaultAsync<TransferenciaDestinoRow>(@"
SELECT DISTINCT
    t.Id AS TransferenciaId,
    s.SerieId AS SerieId,
    UPPER(LTRIM(RTRIM(t.Sucursal))) AS Sucursal,
    LTRIM(RTRIM(s.AlmacenTransitoId)) AS DestinoAlmacen
FROM dbo.Transferencias t
LEFT JOIN dbo.series s
    ON UPPER(LTRIM(RTRIM(s.Sucursal))) = UPPER(LTRIM(RTRIM(t.Sucursal)))
WHERE t.Id = @TransferenciaId;",
                new { job.TransferenciaId });
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Job {JobId}: configuracion de Series ambigua.", jobId);
                return 0;
            }

            if (t == null || !t.SerieId.HasValue || string.IsNullOrWhiteSpace(t.DestinoAlmacen))
            {
                _logger.LogWarning("Job {JobId}: no se encontro SerieId o almacen destino.", jobId);
                return 0;
            }

            var csP1 = _cfg.GetConnectionString("CadenaMeatP1");
            if (string.IsNullOrWhiteSpace(csP1))
                return 0;

            // Los regresos entre servidores siempre pasan por la cola durable.
            if (EsDestinoTif(t))
            {
                _logger.LogInformation("Job {JobId}: SerieId 1, regreso a TIF pendiente del worker.", jobId);
                return 0;
            }

            var procesadas = await ResolverPendientesLocalesEnP1Async(
                conn,
                job.JobId,
                job.TransferenciaId,
                t.DestinoAlmacen,
                csP1,
                ct);

            await RecalcularEstadoJobAsync(conn, job.JobId, job.TransferenciaId);
            return procesadas;
        }

        public async Task ProcesarSiguienteLoteAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync(ct);

            var job = await conn.QueryFirstOrDefaultAsync<SyncJobRow>(@"
SELECT TOP 1
    j.JobId,
    j.TransferenciaId,
    j.Estado
FROM dbo.TransferenciaSyncJob j
WHERE j.Estado IN ('Pendiente', 'EnProceso', 'ErrorParcial')
  AND EXISTS
  (
      SELECT 1
      FROM dbo.TransferenciaSyncDetalle d
      WHERE d.JobId = j.JobId
        AND (d.Estado = 'EnProceso' OR (d.Estado = 'Pendiente' AND d.Intentos < @MaxIntentos))
  )
ORDER BY
    CASE j.Estado
        WHEN 'Pendiente' THEN 0
        WHEN 'EnProceso' THEN 1
        ELSE 2
    END,
    j.JobId;",
                new { MaxIntentos });

            if (job == null)
                return;

            _logger.LogInformation("Worker transferencias: procesando Job {JobId}, transferencia {TransferenciaId}.",
                job.JobId, job.TransferenciaId);

            await conn.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncJob
   SET Estado = 'EnProceso',
       Intentos = ISNULL(Intentos, 0) + 1,
       FechaInicio = ISNULL(FechaInicio, GETDATE())
 WHERE JobId = @JobId;",
                new { job.JobId });

            TransferenciaDestinoRow? t;
            try
            {
                t = await conn.QuerySingleOrDefaultAsync<TransferenciaDestinoRow>(@"
SELECT DISTINCT
    t.Id AS TransferenciaId,
    s.SerieId AS SerieId,
    UPPER(LTRIM(RTRIM(t.Sucursal))) AS Sucursal,
    LTRIM(RTRIM(s.AlmacenTransitoId)) AS DestinoAlmacen
FROM dbo.Transferencias t
LEFT JOIN dbo.series s
    ON UPPER(LTRIM(RTRIM(s.Sucursal))) = UPPER(LTRIM(RTRIM(t.Sucursal)))
WHERE t.Id = @TransferenciaId;",
                new { job.TransferenciaId });
            }
            catch (InvalidOperationException)
            {
                await conn.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncJob SET Estado = 'Error',
 UltimoError = 'Sucursal con varios almacenes de transito distintos. Corregir Series.', FechaFin = GETDATE()
WHERE JobId = @JobId;", new { job.JobId });
                return;
            }

            if (t == null)
            {
                await conn.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncJob
   SET Estado = 'Error',
       UltimoError = 'No se encontró la transferencia origen.',
       FechaFin = GETDATE()
 WHERE JobId = @JobId;",
                    new { job.JobId });
                return;
            }

            if (!t.SerieId.HasValue || string.IsNullOrWhiteSpace(t.DestinoAlmacen))
            {
                await conn.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncJob
   SET Estado = 'Error',
       UltimoError = 'No se encontró SerieId o AlmacenTransitoId para la sucursal.',
       FechaFin = GETDATE()
 WHERE JobId = @JobId;",
                    new { job.JobId });
                return;
            }

            var csP1 = _cfg.GetConnectionString("CadenaMeatP1");
            if (string.IsNullOrWhiteSpace(csP1))
            {
                await conn.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncJob
   SET Estado = 'Error',
       UltimoError = 'Falta connection string de P1.',
       FechaFin = GETDATE()
 WHERE JobId = @JobId;",
                    new { job.JobId });
                return;
            }

            var detalles = (await conn.QueryAsync<SyncDetRow>(@"
SELECT TOP (@BatchSize)
    d.SyncDetalleId,
    d.JobId,
    d.CodigoEtiqueta,
    d.Estado,
    d.Intentos
FROM dbo.TransferenciaSyncDetalle d
WHERE d.JobId = @JobId
  AND (d.Estado = 'EnProceso' OR (d.Estado = 'Pendiente' AND d.Intentos < @MaxIntentos))
ORDER BY d.SyncDetalleId;",
                new
                {
                    job.JobId,
                    BatchSize,
                    MaxIntentos
                })).ToList();

            if (detalles.Count == 0)
            {
                await RecalcularEstadoJobAsync(conn, job.JobId, job.TransferenciaId);
                return;
            }

            var csTif = _cfg.GetConnectionString("CadenaMeatTIF");
            if (string.IsNullOrWhiteSpace(csTif))
            {
                await conn.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncJob
   SET Estado = 'ErrorParcial',
       UltimoError = 'Falta connection string de TIF para las etiquetas no localizadas en P1.',
       FechaFin = GETDATE()
 WHERE JobId = @JobId;",
                    new { job.JobId });
                return;
            }

            foreach (var d in detalles)
            {
                ct.ThrowIfCancellationRequested();
                await ProcesarDetalleAsync(
                    conn,
                    d,
                    t.DestinoAlmacen,
                    csP1,
                    csTif,
                    EsDestinoTif(t));
            }

            await RecalcularEstadoJobAsync(conn, job.JobId, job.TransferenciaId);
        }

        /// <summary>
        /// Resuelve las etiquetas ya activas en P1 mediante el mismo flujo
        /// seguro del worker. Nunca omite la comprobacion del origen TIF.
        /// </summary>
        private async Task<int> ResolverPendientesLocalesEnP1Async(
            IDbConnection connMain, int jobId, int transferenciaId,
            string destinoAlmacen, string csP1, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var csTif = _cfg.GetConnectionString("CadenaMeatTIF");
            if (string.IsNullOrWhiteSpace(csTif))
                return 0; // No declarar Ok sin poder comprobar TIF.

            var detalles = (await connMain.QueryAsync<SyncDetRow>(@"
SELECT SyncDetalleId, JobId, CodigoEtiqueta, Estado, Intentos
FROM dbo.TransferenciaSyncDetalle
WHERE JobId = @JobId AND Estado = 'Pendiente'
  AND Intentos < @MaxIntentos
ORDER BY SyncDetalleId;", new { JobId = jobId, MaxIntentos })).ToList();

            int procesadas = 0;
            // Bloques pequenos para evitar el limite de parametros de SQL Server.
            for (int i = 0; i < detalles.Count; i += BatchSize)
            {
                ct.ThrowIfCancellationRequested();
                var bloque = detalles.Skip(i).Take(BatchSize).ToList();
                var mapaP1 = await BuscarEtiquetasActivasConProduccionIdEnDbAsync(
                    csP1, bloque.Select(x => x.CodigoEtiqueta));
                foreach (var d in bloque)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!mapaP1.ContainsKey(NormalizarEtiqueta(d.CodigoEtiqueta))) continue;
                    await ProcesarDetalleAsync(connMain, d, destinoAlmacen, csP1, csTif);
                    var estado = await connMain.ExecuteScalarAsync<string>(@"
SELECT Estado FROM dbo.TransferenciaSyncDetalle
WHERE SyncDetalleId = @SyncDetalleId;", new { d.SyncDetalleId });
                    if (estado == "Ok") procesadas++;
                }
            }
            return procesadas;
        }

        /// <summary>
        /// NUEVO:
        /// Devuelve etiqueta + ProduccionId de todo lo activo en P1.
        /// Esto evita consultas individuales por cada etiqueta local.
        /// </summary>
        private async Task<Dictionary<string, int>> BuscarEtiquetasActivasConProduccionIdEnDbAsync(
            string cs,
            IEnumerable<string> etiquetas)
        {
            var etqs = (etiquetas ?? Enumerable.Empty<string>())
                .Select(NormalizarEtiqueta)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (etqs.Count == 0 || string.IsNullOrWhiteSpace(cs))
                return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();

            var rows = (await cn.QueryAsync<EtiquetaActivaRow>(@"
SELECT
    UPPER(LTRIM(RTRIM(P.CodigoEtiqueta))) AS CodigoEtiqueta,
    MAX(P.ProduccionId) AS ProduccionId
FROM dbo.Produccion P
WHERE UPPER(LTRIM(RTRIM(P.CodigoEtiqueta))) IN @Etiquetas
  AND P.Estatus = 1
GROUP BY UPPER(LTRIM(RTRIM(P.CodigoEtiqueta)));",
                new { Etiquetas = etqs },
                commandTimeout: Cmd)).ToList();

            return rows.ToDictionary(
                x => NormalizarEtiqueta(x.CodigoEtiqueta),
                x => x.ProduccionId,
                StringComparer.OrdinalIgnoreCase);
        }

        private async Task ValidarBasesDistintasAsync(string csP1, string csTif)
        {
            await using var p1 = new SqlConnection(csP1);
            await using var tif = new SqlConnection(csTif);
            await p1.OpenAsync();
            await tif.OpenAsync();
            const string sql = "SELECT CONCAT(CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), '|', DB_NAME());";
            var a = await p1.ExecuteScalarAsync<string>(sql);
            var b = await tif.ExecuteScalarAsync<string>(sql);
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                throw new Exception("P1 y TIF apuntan a la misma base.");
        }

        private async Task<List<ProduccionEstadoTransferenciaRow>> LeerProduccionAsync(
            string cs, string etiqueta)
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            return (await cn.QueryAsync<ProduccionEstadoTransferenciaRow>(@"
SELECT ProduccionId, Articulo, PesoNeto, Almacen, Estatus
FROM dbo.Produccion
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @Etiqueta;",
                new { Etiqueta = etiqueta }, commandTimeout: Cmd)).ToList();
        }

        private static bool CoincideProduccion(ProduccionEstadoTransferenciaRow a,
            ProduccionEstadoTransferenciaRow b) =>
            !string.IsNullOrWhiteSpace(a.Articulo) &&
            string.Equals(a.Articulo.Trim(), b.Articulo?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            Math.Abs(a.PesoNeto - b.PesoNeto) <= 0.01m;

        private async Task ProcesarDetalleAsync(
            IDbConnection connMain, SyncDetRow d, string destinoAlmacen,
            string csP1, string csTif, bool destinoTif = false)
        {
            var etq = NormalizarEtiqueta(d.CodigoEtiqueta);
            // Serializa el procesamiento de una etiqueta entre el flujo directo
            // y los workers que utilicen esta misma base SIGO.
            var recurso = "SIGO:Transferencia:" + etq;
            var bloqueo = await connMain.ExecuteScalarAsync<int>(@"
DECLARE @r int;
EXEC @r = sys.sp_getapplock @Resource = @Recurso,
    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
SELECT @r;", new { Recurso = recurso }, commandTimeout: Cmd);
            if (bloqueo < 0)
            {
                _logger.LogWarning("Job {JobId}, detalle {DetalleId}, etiqueta {Etiqueta}: sp_getapplock devolvio {Codigo}.",
                    d.JobId, d.SyncDetalleId, etq, bloqueo);
                return;
            }

            try
            {
                var intento = await connMain.ExecuteScalarAsync<int?>(@"
UPDATE dbo.TransferenciaSyncDetalle
SET Estado = 'EnProceso', Intentos = ISNULL(Intentos,0)+1,
    FechaUltimoIntento = GETDATE(), UltimoError = NULL
WHERE SyncDetalleId = @SyncDetalleId AND Estado IN ('Pendiente','EnProceso')
  AND ISNULL(Intentos,0) < @MaxIntentos;
IF @@ROWCOUNT = 1
    SELECT Intentos FROM dbo.TransferenciaSyncDetalle WHERE SyncDetalleId = @SyncDetalleId;",
                    new { d.SyncDetalleId, MaxIntentos }, commandTimeout: Cmd);
                if (!intento.HasValue)
                {
                    await connMain.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncDetalle SET Estado = 'Error',
 UltimoError = 'Intentos agotados. Verificar P1 y TIF antes de reintentar.'
WHERE SyncDetalleId = @SyncDetalleId AND Estado IN ('Pendiente','EnProceso')
 AND ISNULL(Intentos,0) >= @MaxIntentos;", new { d.SyncDetalleId, MaxIntentos });
                    return;
                }

                try
                {
                    if (string.IsNullOrWhiteSpace(etq))
                        throw new Exception("Codigo de etiqueta vacio.");
                    if (string.IsNullOrWhiteSpace(csTif))
                        throw new Exception("Falta conexion a TIF; no se puede confirmar el origen.");

                    await ValidarBasesDistintasAsync(csP1, csTif);

                    // Siempre comprobar ambas bases, incluso si P1 ya contiene la etiqueta.
                    var p1 = await LeerProduccionAsync(csP1, etq);
                    var tif = await LeerProduccionAsync(csTif, etq);
                    if (p1.Count > 1 || tif.Count > 1)
                        throw new Exception($"Etiqueta {etq} duplicada dentro de una base. Requiere revision.");
                    // Las devoluciones reutilizan ambos registros; nunca insertan Produccion.
                    // Una P1 inactiva solo se reactiva si existe una salida inversa comprobable.
                    if (destinoTif || (p1.Count == 1 && !p1[0].Estatus))
                    {
                        int idP1 = await MoverProduccionExistenteAsync(
                            csP1, csTif, etq, destinoAlmacen, destinoTif, d.SyncDetalleId);
                        await connMain.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncDetalle
SET Estado = 'Ok', UltimoError = NULL, ProduccionIdP1 = @ProduccionIdP1
WHERE SyncDetalleId = @SyncDetalleId;",
                            new { d.SyncDetalleId, ProduccionIdP1 = idP1 }, commandTimeout: Cmd);
                        return;
                    }
                    // Un reintento de una reactivacion hacia P1 puede encontrar P1 ya activa.
                    // Si existe su marca, confirmar el mismo movimiento sin repetir el log.
                    if (p1.Count == 1 && tif.Count == 1 &&
                        (await ExisteMarcaMovimientoAsync(csP1, p1[0].ProduccionId,
                            MarcaMovimiento(false, d.SyncDetalleId)) ||
                         await ExisteMarcaMovimientoAsync(csTif, tif[0].ProduccionId,
                            MarcaMovimiento(true, d.SyncDetalleId))))
                    {
                        int idP1 = await MoverProduccionExistenteAsync(
                            csP1, csTif, etq, destinoAlmacen, false, d.SyncDetalleId);
                        await connMain.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncDetalle
SET Estado = 'Ok', UltimoError = NULL, ProduccionIdP1 = @ProduccionIdP1
WHERE SyncDetalleId = @SyncDetalleId;",
                            new { d.SyncDetalleId, ProduccionIdP1 = idP1 }, commandTimeout: Cmd);
                        return;
                    }

                    bool origenTifActivo = tif.Count == 1 && tif[0].Estatus;
                    if (origenTifActivo && p1.Count == 1 && !CoincideProduccion(tif[0], p1[0]))
                        throw new Exception($"Etiqueta {etq} no coincide en articulo o peso entre TIF y P1.");

                    if (p1.Count == 0 && origenTifActivo)
                    {
                        await CopiarEtiquetasTifAP1Async(csTif, csP1, new[] { etq });
                        p1 = await LeerProduccionAsync(csP1, etq);
                    }
                    if (p1.Count != 1 || !p1[0].Estatus)
                        throw new Exception($"No se confirmo una produccion activa unica en P1 para {etq}.");
                    if (origenTifActivo && !CoincideProduccion(tif[0], p1[0]))
                        throw new Exception($"La copia de {etq} no coincide con su origen TIF.");

                    // Mantener el flujo de P1: log, referencias y almacen destino.
                    // Si ya esta en destino, un reintento no repite ese movimiento.
                    if (intento.Value == 1 || !string.Equals(p1[0].Almacen?.Trim(), destinoAlmacen?.Trim(),
                        StringComparison.OrdinalIgnoreCase))
                    {
                        var r = await UpdateEnDb(csP1, new List<string> { etq }, destinoAlmacen);
                        if (r.prodActualizadas == 0)
                            throw new Exception($"No se actualizo la produccion P1 de {etq}.");
                    }

                    // Verifica destino y origen incluso cuando NO se copio en este intento.
                    int produccionIdP1 = await ConfirmarTransferenciaYDesactivarTifAsync(
                        csP1, csTif, etq, destinoAlmacen, origenTifActivo);

                    await connMain.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncDetalle
SET Estado = 'Ok', UltimoError = NULL, ProduccionIdP1 = @ProduccionIdP1
WHERE SyncDetalleId = @SyncDetalleId;",
                        new { d.SyncDetalleId, ProduccionIdP1 = produccionIdP1 }, commandTimeout: Cmd);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error procesando etiqueta {Etiqueta}", etq);
                    var estadoError = intento.Value >= MaxIntentos ? "Error" : "Pendiente";
                    await connMain.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncDetalle SET Estado = @Estado, UltimoError = @UltimoError
WHERE SyncDetalleId = @SyncDetalleId AND Estado <> 'Ok';",
                        new { d.SyncDetalleId, Estado = estadoError, UltimoError = ex.Message },
                        commandTimeout: Cmd);
                }
            }
            finally
            {
                await connMain.ExecuteAsync(@"
EXEC sys.sp_releaseapplock @Resource = @Recurso, @LockOwner = 'Session';",
                    new { Recurso = recurso }, commandTimeout: Cmd);
            }
        }

        // Marcas persistentes por detalle. Longitud maxima 21 caracteres (INT positivo),
        // menor que TRANSFERENCIA_WEB_SIGO. Cada marca se confirma junto con su UPDATE.
        private static string MarcaMovimiento(bool salida, int detalleId) =>
            $"SIGO_X{(salida ? "S" : "D")}_{detalleId}";

        private async Task<bool> ExisteMarcaMovimientoAsync(string cs, int id, string marca)
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            return await cn.ExecuteScalarAsync<int>(@"
SELECT COUNT(*) FROM dbo.ProduccionLog
WHERE ProduccionId = @Id AND ProcesoId = 19 AND DeviceId = @Marca;",
                new { Id = id, Marca = marca }, commandTimeout: Cmd) > 0;
        }

        private async Task<List<ProduccionEstadoTransferenciaRow>> LeerBloqueadoAsync(
            SqlConnection cn, IDbTransaction tx, string etiqueta) =>
            (await cn.QueryAsync<ProduccionEstadoTransferenciaRow>(@"
SELECT ProduccionId, Articulo, PesoNeto, Almacen, Estatus
FROM dbo.Produccion WITH (UPDLOCK, HOLDLOCK)
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @Etiqueta;",
                new { Etiqueta = etiqueta }, transaction: tx, commandTimeout: Cmd)).ToList();

        private async Task<string?> UltimaMarcaAsync(SqlConnection cn, IDbTransaction tx, int id) =>
            await cn.ExecuteScalarAsync<string?>(@"
SELECT TOP (1) DeviceId FROM dbo.ProduccionLog WITH (UPDLOCK, HOLDLOCK)
WHERE ProduccionId = @Id ORDER BY ProduccionLogId DESC;",
                new { Id = id }, transaction: tx, commandTimeout: Cmd);

        private async Task<bool> ExisteMarcaEnTxAsync(SqlConnection cn, IDbTransaction tx, int id, string marca) =>
            await cn.ExecuteScalarAsync<int>(@"
SELECT COUNT(*) FROM dbo.ProduccionLog WHERE ProduccionId = @Id AND ProcesoId = 19 AND DeviceId = @Marca;",
                new { Id = id, Marca = marca }, transaction: tx, commandTimeout: Cmd) > 0;

        private async Task CambiarEstadoConLogAsync(SqlConnection cn, IDbTransaction tx,
            ProduccionEstadoTransferenciaRow p, bool activo, string almacen, string marca)
        {
            await cn.ExecuteAsync(@"
UPDATE dbo.Produccion SET Estatus = @Activo, Almacen = @Almacen
WHERE ProduccionId = @Id AND Estatus = @Anterior;
IF @@ROWCOUNT <> 1 THROW 50001, 'No se actualizo la produccion esperada.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.Produccion WHERE ProduccionId = @Id
    AND Estatus = @Activo AND Almacen = @Almacen)
    THROW 50002, 'El estado o almacen final no coincide.', 1;
DECLARE @LogId INT;
SELECT @LogId = ISNULL(MAX(ProduccionLogId),0)+1
FROM dbo.ProduccionLog WITH (UPDLOCK,HOLDLOCK);
INSERT INTO dbo.ProduccionLog
(ProduccionLogId, ProduccionId, ProcesoId, CodigoEtiqueta, Almacen, Articulo,
 Unidades, Peso, UsuarioId, DeviceId, FechaHora, FechaHoraServer)
SELECT @LogId, ProduccionId, 19, CodigoEtiqueta, Almacen, Articulo,
 ISNULL(Unidades,0), ISNULL(PesoNeto,0), @UsuarioId, @Marca, GETDATE(), GETDATE()
FROM dbo.Produccion WHERE ProduccionId = @Id;
IF @@ROWCOUNT <> 1 THROW 50003, 'No se registro el movimiento.', 1;",
                new
                {
                    Id = p.ProduccionId,
                    Anterior = p.Estatus,
                    Activo = activo,
                    Almacen = almacen,
                    Marca = marca,
                    UsuarioId
                },
                transaction: tx, commandTimeout: Cmd);
        }

        private async Task<int> MoverProduccionExistenteAsync(string csP1, string csTif,
            string etiqueta, string almacenDestino, bool destinoTif, int detalleId)
        {
            await using var cnP1 = new SqlConnection(csP1);
            await using var cnTif = new SqlConnection(csTif);
            await cnP1.OpenAsync();
            await cnTif.OpenAsync();
            // Mismo orden de bloqueo en ambos sentidos: P1 y despues TIF.
            await using var txP1 = await cnP1.BeginTransactionAsync(IsolationLevel.Serializable);
            await using var txTif = await cnTif.BeginTransactionAsync(IsolationLevel.Serializable);
            var p1 = await LeerBloqueadoAsync(cnP1, txP1, etiqueta);
            var tif = await LeerBloqueadoAsync(cnTif, txTif, etiqueta);
            if (p1.Count != 1 || tif.Count != 1)
                throw new Exception($"{etiqueta}: se requiere un registro existente unico en ambas plantas. No se copiara ni reactivara una etiqueta inexistente.");
            if (!CoincideProduccion(p1[0], tif[0]))
                throw new Exception($"{etiqueta}: articulo o peso distinto entre plantas.");

            var origen = destinoTif ? p1[0] : tif[0];
            var destino = destinoTif ? tif[0] : p1[0];
            var cnOrigen = destinoTif ? cnP1 : cnTif;
            var cnDestino = destinoTif ? cnTif : cnP1;
            var txOrigen = destinoTif ? txP1 : txTif;
            var txDestino = destinoTif ? txTif : txP1;
            var marcaSalida = MarcaMovimiento(true, detalleId);
            var marcaEntrada = MarcaMovimiento(false, detalleId);
            var ultimaSalida = await UltimaMarcaAsync(cnOrigen, txOrigen, origen.ProduccionId);
            var ultimaEntrada = await UltimaMarcaAsync(cnDestino, txDestino, destino.ProduccionId);
            bool salidaConfirmada = string.Equals(ultimaSalida, marcaSalida, StringComparison.Ordinal);
            bool entradaConfirmada = string.Equals(ultimaEntrada, marcaEntrada, StringComparison.Ordinal);
            if ((!salidaConfirmada && await ExisteMarcaEnTxAsync(cnOrigen, txOrigen, origen.ProduccionId, marcaSalida)) ||
                (!entradaConfirmada && await ExisteMarcaEnTxAsync(cnDestino, txDestino, destino.ProduccionId, marcaEntrada)))
                throw new Exception($"{etiqueta}: existe un movimiento posterior a este detalle; no se repetira.");
            // Si se guardo la salida, solo el mismo detalle puede terminarla.
            if (entradaConfirmada)
            {
                if (!salidaConfirmada || origen.Estatus || !destino.Estatus ||
                    !string.Equals(destino.Almacen?.Trim(), almacenDestino?.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"{etiqueta}: el movimiento previo no coincide con el estado actual.");
                await txOrigen.CommitAsync();
                await txDestino.CommitAsync();
                return p1[0].ProduccionId;
            }
            if (destino.Estatus)
                throw new Exception($"{etiqueta}: destino ya activo sin evidencia de este detalle. Revisar antes de mover.");
            if (!origen.Estatus && !salidaConfirmada)
                throw new Exception($"{etiqueta}: origen inactivo sin salida comprobada de este detalle.");
            if (origen.Estatus && salidaConfirmada)
                throw new Exception($"{etiqueta}: origen reactivado despues de una salida de este detalle.");
            // TIF historico: TCTCP1 identifica el registro que salio hacia P1.
            // P1: solo reactivar cuando su ultima operacion acredita una salida inversa.
            if (destinoTif)
            {
                if (!string.Equals(destino.Almacen?.Trim(), AlmacenSalidaTif, StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"{etiqueta}: TIF inactivo fuera de {AlmacenSalidaTif}; no se reactivara.");
            }
            else if (ultimaEntrada == null || !ultimaEntrada.StartsWith("SIGO_XS_", StringComparison.Ordinal))
                throw new Exception($"{etiqueta}: P1 inactiva sin evidencia de salida inversa.");

            // P1 conserva su almacen al salir; TIF conserva la regla TCTCP1.
            var almacenSalida = destinoTif ? origen.Almacen : AlmacenSalidaTif;
            if (string.IsNullOrWhiteSpace(almacenSalida) || string.IsNullOrWhiteSpace(almacenDestino))
                throw new Exception("Almacen origen/destino vacio.");
            if (!salidaConfirmada)
                await CambiarEstadoConLogAsync(cnOrigen, txOrigen, origen, false, almacenSalida, marcaSalida);
            // Primero confirmar la baja: evita doble inventario por este flujo.
            // Si falla la entrada, el marcador persistente permite reintentar.
            // Preparar tambien la entrada antes de confirmar la salida; si un trigger
            // o restriccion rechaza la entrada, ambas transacciones se revierten.
            await CambiarEstadoConLogAsync(cnDestino, txDestino, destino, true, almacenDestino, marcaEntrada);
            await txOrigen.CommitAsync();
            await txDestino.CommitAsync();
            // Comprobar ambos estados ya comprometidos antes de declarar Ok en SIGO.
            var finalP1 = await LeerProduccionAsync(csP1, etiqueta);
            var finalTif = await LeerProduccionAsync(csTif, etiqueta);
            if (finalP1.Count != 1 || finalTif.Count != 1 ||
                finalP1[0].Estatus == destinoTif || finalTif[0].Estatus != destinoTif ||
                !CoincideProduccion(finalP1[0], finalTif[0]) ||
                !string.Equals((destinoTif ? finalTif[0] : finalP1[0]).Almacen?.Trim(),
                    almacenDestino?.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new Exception($"{etiqueta}: no se confirmo el estado final en ambas bases.");
            return p1[0].ProduccionId;
        }

        /// <summary>
        /// Confirma P1 y deja el origen TIF en Estatus=0, Almacen=TCTCP1.
        /// No modifica registros inactivos historicos ajenos a esta salida.
        /// </summary>
        private async Task<int> ConfirmarTransferenciaYDesactivarTifAsync(
            string csP1, string csTif, string codigoEtiqueta, string destinoAlmacen,
            bool origenTifActivo)
        {
            var etq = NormalizarEtiqueta(codigoEtiqueta);
            await using var cnP1 = new SqlConnection(csP1);
            await using var cnTif = new SqlConnection(csTif);
            await cnP1.OpenAsync();
            await cnTif.OpenAsync();
            // Evita desactivar P1 si las cadenas apuntan accidentalmente a la misma base.
            const string sqlIdentidad = "SELECT CONCAT(CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), '|', DB_NAME());";
            var identidadP1 = await cnP1.ExecuteScalarAsync<string>(sqlIdentidad);
            var identidadTif = await cnTif.ExecuteScalarAsync<string>(sqlIdentidad);
            if (string.Equals(identidadP1, identidadTif, StringComparison.OrdinalIgnoreCase))
                throw new Exception("P1 y TIF apuntan a la misma base. Operacion bloqueada.");

            // Mantener el destino bloqueado mientras se confirma la baja en TIF.
            await using var txP1 = await cnP1.BeginTransactionAsync(IsolationLevel.Serializable);
            var destino = (await cnP1.QueryAsync<ProduccionEstadoTransferenciaRow>(@"
SELECT ProduccionId, Articulo, PesoNeto, Almacen, Estatus
FROM dbo.Produccion WITH (UPDLOCK, HOLDLOCK)
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @Etiqueta;",
                new { Etiqueta = etq }, transaction: txP1, commandTimeout: Cmd)).ToList();
            if (destino.Count != 1 || !destino[0].Estatus ||
                !string.Equals(destino[0].Almacen?.Trim(), destinoAlmacen?.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new Exception($"No se confirmo {etq} activa en el almacen destino de P1.");

            await using var txTif = await cnTif.BeginTransactionAsync(IsolationLevel.Serializable);
            var origen = (await cnTif.QueryAsync<ProduccionEstadoTransferenciaRow>(@"
SELECT ProduccionId, Articulo, PesoNeto, Almacen, Estatus
FROM dbo.Produccion WITH (UPDLOCK, HOLDLOCK)
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @Etiqueta;",
                new { Etiqueta = etq }, transaction: txTif, commandTimeout: Cmd)).ToList();
            if (origen.Count > 1 || (origenTifActivo && origen.Count != 1))
                throw new Exception($"No se confirmo un origen unico en TIF para {etq}.");

            if (origen.Count == 1 && (origenTifActivo || origen[0].Estatus ||
                string.Equals(origen[0].Almacen?.Trim(), AlmacenSalidaTif, StringComparison.OrdinalIgnoreCase)))
            {
                var tif = origen[0];
                if (!CoincideProduccion(tif, destino[0]))
                    throw new Exception($"Etiqueta {etq}: articulo o peso distinto entre TIF y P1.");
                if (tif.Estatus || !string.Equals(tif.Almacen?.Trim(), AlmacenSalidaTif, StringComparison.OrdinalIgnoreCase))
                {
                    await cnTif.ExecuteAsync(@"
UPDATE dbo.Produccion
SET Estatus = 0, Almacen = @AlmacenSalida
WHERE ProduccionId = @ProduccionId;",
                        new { tif.ProduccionId, AlmacenSalida = AlmacenSalidaTif },
                        transaction: txTif, commandTimeout: Cmd);

                    // Registrar la salida en TIF solo cuando cambia el estado/almacen.
                    // El UPDATE y el log se confirman juntos en txTif.
                    // Un reintento posterior al COMMIT no repite este registro.
                    await cnTif.ExecuteAsync(@"
DECLARE @LogId INT;
SELECT @LogId = ISNULL(MAX(ProduccionLogId), 0) + 1
FROM dbo.ProduccionLog WITH (UPDLOCK, HOLDLOCK);

INSERT INTO dbo.ProduccionLog
(
    ProduccionLogId, ProduccionId, ProcesoId, CodigoEtiqueta,
    Almacen, Articulo, Unidades, Peso, UsuarioId, DeviceId,
    FechaHora, FechaHoraServer
)
SELECT
    @LogId, P.ProduccionId, 19, P.CodigoEtiqueta,
    @AlmacenSalida, P.Articulo, ISNULL(P.Unidades, 0),
    ISNULL(P.PesoNeto, 0), @UsuarioId, @DeviceId,
    GETDATE(), GETDATE()
FROM dbo.Produccion P
WHERE P.ProduccionId = @ProduccionId
  AND P.Estatus = 0 AND P.Almacen = @AlmacenSalida;

IF @@ROWCOUNT <> 1
    THROW 50001, 'No se registro la salida en ProduccionLog de TIF.', 1;",
                        new
                        {
                            tif.ProduccionId,
                            AlmacenSalida = AlmacenSalidaTif,
                            UsuarioId,
                            DeviceId
                        }, transaction: txTif, commandTimeout: Cmd);
                }
                var confirmado = await cnTif.ExecuteScalarAsync<int>(@"
SELECT COUNT(*) FROM dbo.Produccion
WHERE ProduccionId = @ProduccionId AND Estatus = 0
  AND Almacen = @AlmacenSalida;",
                    new { tif.ProduccionId, AlmacenSalida = AlmacenSalidaTif },
                    transaction: txTif, commandTimeout: Cmd);
                if (confirmado != 1)
                    throw new Exception($"TIF no quedo en Estatus 0 / TCTCP1 para {etq}.");
            }
            // No existe ninguna etiqueta activa en TIF antes de declarar Ok.
            var activos = await cnTif.ExecuteScalarAsync<int>(@"
SELECT COUNT(*) FROM dbo.Produccion
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @Etiqueta AND Estatus = 1;",
                new { Etiqueta = etq }, transaction: txTif, commandTimeout: Cmd);
            if (activos != 0)
                throw new Exception($"La etiqueta {etq} sigue activa en TIF.");
            await txTif.CommitAsync();
            await txP1.CommitAsync();
            return destino[0].ProduccionId;
        }

        private async Task RecalcularEstadoJobAsync(IDbConnection conn, int jobId, int transferenciaId)
        {
            var resumen = await conn.QueryFirstAsync(@"
SELECT
    Total      = COUNT(1),
    Pendientes = SUM(CASE WHEN Estado = 'Pendiente' THEN 1 ELSE 0 END),
    EnProceso  = SUM(CASE WHEN Estado = 'EnProceso' THEN 1 ELSE 0 END),
    OkCount    = SUM(CASE WHEN Estado = 'Ok' THEN 1 ELSE 0 END),
    ErrCount   = SUM(CASE WHEN Estado = 'Error' THEN 1 ELSE 0 END)
FROM dbo.TransferenciaSyncDetalle
WHERE JobId = @JobId;",
                new { JobId = jobId });

            int total = resumen.Total;
            int pendientes = resumen.Pendientes;
            int enProceso = resumen.EnProceso;
            int okCount = resumen.OkCount;
            int errCount = resumen.ErrCount;

            int procesadas = okCount + errCount;

            string estadoFinal;
            if (okCount == total)
                estadoFinal = "Completado";
            else if (pendientes > 0 || enProceso > 0)
                estadoFinal = "EnProceso";
            else if (okCount > 0 && errCount > 0)
                estadoFinal = "ErrorParcial";
            else
                estadoFinal = "Error";

            await conn.ExecuteAsync(@"
UPDATE dbo.TransferenciaSyncJob
   SET Estado = @Estado,
       Procesadas = @Procesadas,
       Exitosas = @Exitosas,
       Fallidas = @Fallidas,
       FechaFin = CASE WHEN @Estado IN ('Completado','ErrorParcial','Error') THEN GETDATE() ELSE NULL END
 WHERE JobId = @JobId;",
                new
                {
                    JobId = jobId,
                    Estado = estadoFinal,
                    Procesadas = procesadas,
                    Exitosas = okCount,
                    Fallidas = errCount
                });

            if (estadoFinal == "Completado")
            {
                await conn.ExecuteAsync(@"
UPDATE dbo.Transferencias
   SET Estatus = 5
 WHERE Id = @TransferenciaId;",
                    new { TransferenciaId = transferenciaId });
            }
        }

        private async Task<int?> ObtenerProduccionIdP1Async(string csP1, string codigoEtiqueta)
        {
            await using var cn = new SqlConnection(csP1);
            await cn.OpenAsync();

            return await cn.ExecuteScalarAsync<int?>(@"
SELECT TOP 1 ProduccionId
FROM dbo.Produccion
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @CodigoEtiqueta;",
                new { CodigoEtiqueta = codigoEtiqueta });
        }

        private async Task<List<string>> BuscarEtiquetasActivasEnDb(string cs, IEnumerable<string> etiquetas)
        {
            var etqs = (etiquetas ?? Enumerable.Empty<string>())
                .Select(x => (x ?? "").Trim().ToUpper())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList();

            if (etqs.Count == 0 || string.IsNullOrWhiteSpace(cs))
                return new List<string>();

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();

            var found = (await cn.QueryAsync<string>(@"
SELECT DISTINCT UPPER(LTRIM(RTRIM(P.CodigoEtiqueta)))
FROM dbo.Produccion P
WHERE UPPER(LTRIM(RTRIM(P.CodigoEtiqueta))) IN @Etiquetas
  AND P.Estatus = 1;",
                new { Etiquetas = etqs },
                commandTimeout: Cmd)).ToList();

            return found;
        }

        private async Task<(int refsEliminadas, int prodActualizadas, int logsInsertados, List<string> etiquetasEncontradas)>
            UpdateEnDb(string cs, List<string> etqs, string destinoAlmacen)
        {
            if (etqs == null || etqs.Count == 0)
                return (0, 0, 0, new List<string>());

            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            await using var tx = await cn.BeginTransactionAsync();

            try
            {
                var etiquetasEncontradas = (await cn.QueryAsync<string>(@"
SELECT DISTINCT UPPER(LTRIM(RTRIM(P.CodigoEtiqueta)))
FROM dbo.Produccion P WITH (UPDLOCK, HOLDLOCK)
WHERE UPPER(LTRIM(RTRIM(P.CodigoEtiqueta))) IN @Etiquetas
  AND P.Estatus = 1;",
                    new { Etiquetas = etqs },
                    transaction: tx,
                    commandTimeout: Cmd)).ToList();

                if (etiquetasEncontradas.Count == 0)
                {
                    await tx.CommitAsync();
                    return (0, 0, 0, new List<string>());
                }

                var logsInsertados = await cn.ExecuteAsync(@"
INSERT INTO dbo.ProduccionLog
(
    ProduccionLogId,
    ProduccionId,
    ProcesoId,
    CodigoEtiqueta,
    Almacen,
    Articulo,
    Unidades,
    Peso,
    UsuarioId,
    DeviceId,
    FechaHora,
    FechaHoraServer
)
SELECT
    ISNULL((SELECT MAX(L.ProduccionLogId) FROM dbo.ProduccionLog L WITH (UPDLOCK, HOLDLOCK)), 0)
        + ROW_NUMBER() OVER (ORDER BY P.ProduccionId),
    P.ProduccionId,
    19,
    P.CodigoEtiqueta,
    @DestinoAlmacen,
    P.Articulo,
    ISNULL(P.Unidades, 0),
    ISNULL(P.PesoNeto, 0),
    @UsuarioId,
    @DeviceId,
    GETDATE(),
    GETDATE()
FROM dbo.Produccion P
WHERE UPPER(LTRIM(RTRIM(P.CodigoEtiqueta))) IN @Etiquetas
  AND P.Estatus = 1;",
                    new
                    {
                        Etiquetas = etiquetasEncontradas,
                        DestinoAlmacen = destinoAlmacen,
                        UsuarioId,
                        DeviceId
                    },
                    transaction: tx,
                    commandTimeout: Cmd);

                var refsEliminadas = await cn.ExecuteAsync(@"
DELETE PR
FROM dbo.ProduccionReferencia PR
INNER JOIN dbo.Produccion P
    ON P.ProduccionId = PR.ProduccionId
WHERE UPPER(LTRIM(RTRIM(P.CodigoEtiqueta))) IN @Etiquetas
  AND P.Estatus = 1;",
                    new { Etiquetas = etiquetasEncontradas },
                    transaction: tx,
                    commandTimeout: Cmd);

                var prodActualizadas = await cn.ExecuteAsync(@"
UPDATE P
   SET P.Almacen = @DestinoAlmacen
FROM dbo.Produccion P
WHERE UPPER(LTRIM(RTRIM(P.CodigoEtiqueta))) IN @Etiquetas
  AND P.Estatus = 1;",
                    new
                    {
                        DestinoAlmacen = destinoAlmacen,
                        Etiquetas = etiquetasEncontradas
                    },
                    transaction: tx,
                    commandTimeout: Cmd);

                await tx.CommitAsync();
                return (refsEliminadas, prodActualizadas, logsInsertados, etiquetasEncontradas);
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }

        private async Task<List<string>> CopiarEtiquetasTifAP1Async(string csTif, string csP1, IEnumerable<string> etiquetas)
        {
            var etqs = (etiquetas ?? Enumerable.Empty<string>())
                .Select(x => (x ?? "").Trim().ToUpper())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList();

            if (etqs.Count == 0) return new List<string>();

            static int? ToIntN(object? v) =>
                v == null || v is DBNull ? null : Convert.ToInt32(v);

            static decimal? ToDecN(object? v) =>
                v == null || v is DBNull ? null : Convert.ToDecimal(v);

            static DateTime? ToDateN(object? v) =>
                v == null || v is DBNull ? null : Convert.ToDateTime(v);

            static bool? ToBoolN(object? v) =>
                v == null || v is DBNull ? null : Convert.ToBoolean(v);

            static string? ToStr(object? v) =>
                v == null || v is DBNull ? null : Convert.ToString(v);

            var copiadas = new List<string>();

            await using var cnTif = new SqlConnection(csTif);
            await using var cnP1 = new SqlConnection(csP1);

            await cnTif.OpenAsync();
            await cnP1.OpenAsync();

            await using var tx = await cnP1.BeginTransactionAsync(IsolationLevel.Serializable);

            try
            {
                foreach (var etq in etqs)
                {
                    var p = await cnTif.QueryFirstOrDefaultAsync(@"
SELECT
    ProduccionId,
    LoteId,
    CodigoEtiqueta,
    CantidadImpresiones,
    Consecutivo,
    Articulo,
    Unidades,
    CalidadId,
    TipoEtiquetaId,
    Almacen,
    Estatus,
    PesoNeto,
    UltimoProcesoId,
    FechaProduccion,
    FechaInventario,
    FechaHora,
    FechaHoraServer
FROM dbo.Produccion
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @Etq
  AND Estatus = 1;",
                        new { Etq = etq },
                        commandTimeout: Cmd);

                    if (p == null)
                        continue;

                    var codigoEtiqueta = ToStr(p.CodigoEtiqueta)?.Trim().ToUpper();
                    if (string.IsNullOrWhiteSpace(codigoEtiqueta))
                        continue;

                    var existeP1 = await cnP1.ExecuteScalarAsync<int>(@"
SELECT COUNT(1)
FROM dbo.Produccion
WHERE UPPER(LTRIM(RTRIM(CodigoEtiqueta))) = @Etq;",
                        new { Etq = codigoEtiqueta },
                        transaction: tx,
                        commandTimeout: Cmd);

                    if (existeP1 > 0)
                        continue;

                    var tifProduccionId = ToIntN(p.ProduccionId);
                    var tifLoteId = ToIntN(p.LoteId);

                    if (!tifProduccionId.HasValue || !tifLoteId.HasValue)
                        continue;

                    // 1) TIF: obtener el nombre REAL del lote de origen.
                    //    El LoteId de TIF NO identifica el lote en P1.
                    var lote = await cnTif.QueryFirstOrDefaultAsync(@"
SELECT LoteId, Nombre, PesoTotal, Unidad, Maquila, TipoLoteId,
       EstatusId, FechaProduccion, FechaHora, FechaHoraServer
FROM dbo.Lote
WHERE LoteId = @LoteId;",
                        new { LoteId = tifLoteId.Value }, commandTimeout: Cmd);

                    if (lote == null)
                        throw new Exception($"No existe Lote {tifLoteId.Value} en TIF para {codigoEtiqueta}.");

                    var nombreLote = (ToStr(lote.Nombre) ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(nombreLote))
                        throw new Exception($"El lote TIF {tifLoteId.Value} no tiene nombre.");

                    // 2) P1: identificar lote por NOMBRE, nunca por ID de TIF.
                    //    Con dos nombres iguales NO se puede decidir un ID de forma segura.
                    //    La transacción SERIALIZABLE y UPDLOCK/HOLDLOCK coordinan
                    //    accesos concurrentes (recomendable índice UNIQUE por Nombre
                    //    después de depurar duplicados existentes).
                    var loteIdsP1 = (await cnP1.QueryAsync<int>(@"
SELECT LoteId
FROM dbo.Lote WITH (UPDLOCK, HOLDLOCK)
WHERE UPPER(LTRIM(RTRIM(Nombre))) = UPPER(@Nombre);",
                        new { Nombre = nombreLote }, transaction: tx,
                        commandTimeout: Cmd)).ToList();

                    if (loteIdsP1.Count > 1)
                        throw new Exception(
                            $"Lote duplicado en P1: '{nombreLote}', IDs: {string.Join(", ", loteIdsP1)}. " +
                            "Debe resolverse el duplicado antes de transferir; no se elegirá uno arbitrariamente.");

                    int loteIdP1;
                    if (loteIdsP1.Count == 1)
                    {
                        // Lote existente: usar SU identificador P1.
                        // No crear SolicitudProduccion ni Lote nuevos.
                        loteIdP1 = loteIdsP1[0];
                    }
                    else
                    {
                        // Lote NO existe en P1: crear solicitud con ID local
                        // y crear Lote con ese mismo ID, respetando la FK.
                        var sp = await cnTif.QueryFirstOrDefaultAsync(@"
SELECT SolicitudProduccionId, Articulo, Cantidad, ProcesoId,
       EstatusId, FechaProduccion, FechaProgramada, FechaHora,
       FechaHoraServer, TipoSolicitudProduccionId
FROM dbo.SolicitudProduccion
WHERE SolicitudProduccionId = @SolicitudProduccionId;",
                            new { SolicitudProduccionId = tifLoteId.Value },
                            commandTimeout: Cmd);

                        if (sp == null)
                            throw new Exception($"No existe SolicitudProduccion {tifLoteId.Value} en TIF.");

                        loteIdP1 = await cnP1.ExecuteScalarAsync<int>(@"
INSERT INTO dbo.SolicitudProduccion
(
    Articulo, Cantidad, ProcesoId, EstatusId, FechaProduccion,
    FechaProgramada, FechaHora, FechaHoraServer,
    TipoSolicitudProduccionId
)
VALUES
(
    @Articulo, @Cantidad, @ProcesoId, @EstatusId, @FechaProduccion,
    @FechaProgramada, @FechaHora, @FechaHoraServer,
    @TipoSolicitudProduccionId
);
SELECT CAST(SCOPE_IDENTITY() AS INT);",
                            new
                            {
                                Articulo = ToStr(sp.Articulo),
                                Cantidad = ToIntN(sp.Cantidad),
                                ProcesoId = ToIntN(sp.ProcesoId),
                                EstatusId = ToIntN(sp.EstatusId),
                                FechaProduccion = ToDateN(sp.FechaProduccion),
                                FechaProgramada = ToDateN(sp.FechaProgramada),
                                FechaHora = ToDateN(sp.FechaHora),
                                FechaHoraServer = ToDateN(sp.FechaHoraServer),
                                TipoSolicitudProduccionId = ToIntN(sp.TipoSolicitudProduccionId)
                            }, transaction: tx, commandTimeout: Cmd);

                        if (loteIdP1 <= 0)
                            throw new Exception($"No se generó SolicitudProduccionId en P1 para '{nombreLote}'.");

                        await cnP1.ExecuteAsync(@"
INSERT INTO dbo.Lote
(
    LoteId, Nombre, PesoTotal, Unidad, Maquila, TipoLoteId,
    EstatusId, FechaProduccion, FechaHora, FechaHoraServer
)
VALUES
(
    @LoteId, @Nombre, @PesoTotal, @Unidad, @Maquila, @TipoLoteId,
    @EstatusId, @FechaProduccion, @FechaHora, @FechaHoraServer
);",
                            new
                            {
                                LoteId = loteIdP1,
                                Nombre = nombreLote,
                                PesoTotal = ToDecN(lote.PesoTotal),
                                Unidad = ToIntN(lote.Unidad),
                                Maquila = ToBoolN(lote.Maquila),
                                TipoLoteId = 11, // Regla original de esta transferencia
                                EstatusId = ToIntN(lote.EstatusId),
                                FechaProduccion = ToDateN(lote.FechaProduccion),
                                FechaHora = ToDateN(lote.FechaHora),
                                FechaHoraServer = ToDateN(lote.FechaHoraServer)
                            }, transaction: tx, commandTimeout: Cmd);
                    }

                    var nuevaProduccionId = await cnP1.ExecuteScalarAsync<int>(@"
INSERT INTO dbo.Produccion
(
    LoteId,
    CodigoEtiqueta,
    CantidadImpresiones,
    Consecutivo,
    Articulo,
    Unidades,
    CalidadId,
    TipoEtiquetaId,
    Almacen,
    Estatus,
    PesoNeto,
    UltimoProcesoId,
    FechaProduccion,
    FechaInventario,
    FechaHora,
    FechaHoraServer
)
VALUES
(
    @LoteId,
    @CodigoEtiqueta,
    @CantidadImpresiones,
    @Consecutivo,
    @Articulo,
    @Unidades,
    @CalidadId,
    @TipoEtiquetaId,
    @Almacen,
    @Estatus,
    @PesoNeto,
    @UltimoProcesoId,
    @FechaProduccion,
    @FechaInventario,
    @FechaHora,
    @FechaHoraServer
);

SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        new
                        {
                            LoteId = loteIdP1,
                            CodigoEtiqueta = codigoEtiqueta,
                            CantidadImpresiones = ToIntN(p.CantidadImpresiones),
                            Consecutivo = ToIntN(p.Consecutivo),
                            Articulo = ToStr(p.Articulo),
                            Unidades = ToDecN(p.Unidades),
                            CalidadId = ToIntN(p.CalidadId),
                            TipoEtiquetaId = ToIntN(p.TipoEtiquetaId),
                            Almacen = ToStr(p.Almacen),
                            Estatus = ToBoolN(p.Estatus),
                            PesoNeto = ToDecN(p.PesoNeto),
                            UltimoProcesoId = ToIntN(p.UltimoProcesoId),
                            FechaProduccion = ToDateN(p.FechaProduccion),
                            FechaInventario = ToDateN(p.FechaInventario),
                            FechaHora = ToDateN(p.FechaHora),
                            FechaHoraServer = ToDateN(p.FechaHoraServer)
                        },
                        transaction: tx,
                        commandTimeout: Cmd);

                    var pesos = (await cnTif.QueryAsync(@"
SELECT
    ProduccionId,
    TipoPesoId,
    Peso,
    FechaHora,
    FechaHoraServer
FROM dbo.PesoProducto
WHERE ProduccionId = @ProduccionId;",
                        new { ProduccionId = tifProduccionId.Value },
                        commandTimeout: Cmd)).ToList();

                    foreach (var x in pesos)
                    {
                        await cnP1.ExecuteAsync(@"
INSERT INTO dbo.PesoProducto
(
    ProduccionId,
    TipoPesoId,
    Peso,
    FechaHora,
    FechaHoraServer
)
VALUES
(
    @ProduccionId,
    @TipoPesoId,
    @Peso,
    @FechaHora,
    @FechaHoraServer
);",
                            new
                            {
                                ProduccionId = nuevaProduccionId,
                                TipoPesoId = ToIntN(x.TipoPesoId),
                                Peso = ToDecN(x.Peso),
                                FechaHora = ToDateN(x.FechaHora),
                                FechaHoraServer = ToDateN(x.FechaHoraServer)
                            },
                            transaction: tx,
                            commandTimeout: Cmd);
                    }

                    var costeo = (await cnTif.QueryAsync(@"
SELECT
    LoteId,
    ProduccionId,
    ProcesoId,
    Articulo,
    TipoCosteoId,
    Precio,
    FactorPrecio,
    FactorContribucion,
    CostoUnitario,
    MargenContribucion,
    PorcentajeMargenContribucion,
    CostoLote,
    PrecioLote,
    FechaHora
FROM dbo.Costeo
WHERE ProduccionId = @ProduccionId;",
                        new { ProduccionId = tifProduccionId.Value },
                        commandTimeout: Cmd)).ToList();

                    foreach (var x in costeo)
                    {
                        await cnP1.ExecuteAsync(@"
INSERT INTO dbo.Costeo
(
    LoteId,
    ProduccionId,
    ProcesoId,
    Articulo,
    TipoCosteoId,
    Precio,
    FactorPrecio,
    FactorContribucion,
    CostoUnitario,
    MargenContribucion,
    PorcentajeMargenContribucion,
    CostoLote,
    PrecioLote,
    FechaHora
)
VALUES
(
    @LoteId,
    @ProduccionId,
    @ProcesoId,
    @Articulo,
    @TipoCosteoId,
    @Precio,
    @FactorPrecio,
    @FactorContribucion,
    @CostoUnitario,
    @MargenContribucion,
    @PorcentajeMargenContribucion,
    @CostoLote,
    @PrecioLote,
    @FechaHora
);",
                            new
                            {
                                LoteId = loteIdP1,
                                ProduccionId = nuevaProduccionId,
                                ProcesoId = ToIntN(x.ProcesoId),
                                Articulo = ToStr(x.Articulo),
                                TipoCosteoId = ToIntN(x.TipoCosteoId),
                                Precio = ToDecN(x.Precio),
                                FactorPrecio = ToDecN(x.FactorPrecio),
                                FactorContribucion = ToDecN(x.FactorContribucion),
                                CostoUnitario = ToDecN(x.CostoUnitario),
                                MargenContribucion = ToDecN(x.MargenContribucion),
                                PorcentajeMargenContribucion = ToDecN(x.PorcentajeMargenContribucion),
                                CostoLote = ToDecN(x.CostoLote),
                                PrecioLote = ToDecN(x.PrecioLote),
                                FechaHora = ToDateN(x.FechaHora)
                            },
                            transaction: tx,
                            commandTimeout: Cmd);
                    }

                    var prodCosteo = (await cnTif.QueryAsync(@"
SELECT
    LoteId,
    ProduccionId,
    ProcesoId,
    Articulo,
    CodigoEtiqueta,
    FactorUnidad,
    CostoCanal,
    FechaProduccion,
    FechaHora,
    FechaHoraServer
FROM dbo.ProduccionCosteo
WHERE ProduccionId = @ProduccionId;",
                        new { ProduccionId = tifProduccionId.Value },
                        commandTimeout: Cmd)).ToList();

                    foreach (var x in prodCosteo)
                    {
                        await cnP1.ExecuteAsync(@"
INSERT INTO dbo.ProduccionCosteo
(
    LoteId,
    ProduccionId,
    ProcesoId,
    Articulo,
    CodigoEtiqueta,
    FactorUnidad,
    CostoCanal,
    FechaProduccion,
    FechaHora,
    FechaHoraServer
)
VALUES
(
    @LoteId,
    @ProduccionId,
    @ProcesoId,
    @Articulo,
    @CodigoEtiqueta,
    @FactorUnidad,
    @CostoCanal,
    @FechaProduccion,
    @FechaHora,
    @FechaHoraServer
);",
                            new
                            {
                                LoteId = loteIdP1,
                                ProduccionId = nuevaProduccionId,
                                ProcesoId = ToIntN(x.ProcesoId),
                                Articulo = ToStr(x.Articulo),
                                CodigoEtiqueta = ToStr(x.CodigoEtiqueta),
                                FactorUnidad = ToDecN(x.FactorUnidad),
                                CostoCanal = ToDecN(x.CostoCanal),
                                FechaProduccion = ToDateN(x.FechaProduccion),
                                FechaHora = ToDateN(x.FechaHora),
                                FechaHoraServer = ToDateN(x.FechaHoraServer)
                            },
                            transaction: tx,
                            commandTimeout: Cmd);
                    }

                    copiadas.Add(codigoEtiqueta);
                }

                await tx.CommitAsync();
                return copiadas;
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }
    }
}