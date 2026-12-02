using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using System.Data;

namespace Plataforma_CG.Services
{
    public class TransferenciaSyncWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<TransferenciaSyncWorker> _logger;

        public TransferenciaSyncWorker(
            IServiceScopeFactory scopeFactory,
            ILogger<TransferenciaSyncWorker> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(
            CancellationToken stoppingToken)
        {
            _logger.LogWarning(
                "[TRANSFERENCIAS] WORKER INICIADO");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();

                    var context = scope.ServiceProvider
                        .GetRequiredService<AppDbContext>();

                    var svc = scope.ServiceProvider
                        .GetRequiredService<TransferenciaSyncService>();

                    var cn = context.Database.GetDbConnection();

                    if (cn.State != ConnectionState.Open)
                        await cn.OpenAsync(stoppingToken);

                    var diagnostico = await cn.QueryFirstAsync(@"
                        SELECT
                            @@SERVERNAME AS Servidor,
                            DB_NAME() AS BaseDatos,
                            GETDATE() AS FechaServidor,
                            (
                                SELECT COUNT(*)
                                FROM dbo.TransferenciaSyncJob
                                WHERE Estado IN
                                (
                                    'Pendiente',
                                    'EnProceso',
                                    'ErrorParcial'
                                )
                            ) AS JobsActivos;",
                        commandTimeout: 15);

                    _logger.LogWarning(
                        "[TRANSFERENCIAS] Servidor: {Servidor} | " +
                        "Base: {BaseDatos} | Jobs activos: {Jobs} | " +
                        "Fecha: {Fecha}",
                        (string)diagnostico.Servidor,
                        (string)diagnostico.BaseDatos,
                        (int)diagnostico.JobsActivos,
                        (DateTime)diagnostico.FechaServidor);

                    _logger.LogWarning(
                        "[TRANSFERENCIAS] INICIANDO PROCESAMIENTO");

                    await svc.ProcesarSiguienteLoteAsync(
                        stoppingToken);

                    _logger.LogWarning(
                        "[TRANSFERENCIAS] CICLO FINALIZADO");
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "[TRANSFERENCIAS] ERROR REAL DEL WORKER");
                }

                try
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(3),
                        stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            _logger.LogWarning(
                "[TRANSFERENCIAS] WORKER DETENIDO");
        }
    }
}