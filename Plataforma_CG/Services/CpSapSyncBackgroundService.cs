using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Plataforma_CG.Services;

public sealed class CpSapSyncBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<CpSapSyncBackgroundService> _log;
    public CpSapSyncBackgroundService(IServiceScopeFactory scopes, ILogger<CpSapSyncBackgroundService> log)
    { _scopes = scopes; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // No impedir inicio de SIGO ante caidas de SAP.
        await RunOnce(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await RunOnce(stoppingToken);
    }

    private async Task RunOnce(CancellationToken ct)
    {
        foreach (var tipo in new[] { "UBICACION", "TRANSPORTE", "FIGURA" })
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                using var scope = _scopes.CreateScope();
                var svc = scope.ServiceProvider.GetRequiredService<CpSapCatalogService>();
                var r = await svc.SincronizarAsync("CARNES_G", tipo, ct);
                _log.LogInformation("CP SAP {Tipo}: leidos={Leidos}, nuevos={Nuevos}, actualizados={Actualizados}",
                    tipo, r.leidos, r.nuevos, r.actualizados);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogError(ex, "Fallo sincronizacion CP {Tipo}", tipo); }
        }
    }
}
