using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;

namespace Plataforma_CG.Services;

public sealed class SalidasProduccionProgramadasWorker : BackgroundService
{
    private static readonly TimeSpan EsperaReintento = TimeSpan.FromMinutes(5);
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SalidasProduccionProgramadasWorker> _logger;

    public SalidasProduccionProgramadasWorker(IServiceScopeFactory scopes, ILogger<SalidasProduccionProgramadasWorker> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var zona = TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var ajuste = await db.ProgramacionSalidasProduccion.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, stoppingToken);
                if (ajuste?.Activa == true)
                {
                    var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zona);
                    var hoy = DateOnly.FromDateTime(local);
                    if (TimeOnly.FromDateTime(local) >= ajuste.Hora)
                    {
                        var claveDia = $"AUTO:{hoy:yyyy-MM-dd}";
                        var intentos = await db.EjecucionesSalidasProduccion.AsNoTracking()
                            .Where(x => x.Clave == claveDia || x.Clave.StartsWith(claveDia + ":"))
                            .OrderByDescending(x => x.Id).ToListAsync(stoppingToken);
                        var ultimo = intentos.FirstOrDefault();
                        var ahoraUtc = DateTime.UtcNow;
                        var cambioDeHora = ultimo != null && ajuste.ModificadoUtc.HasValue &&
                            DateTime.SpecifyKind(ajuste.ModificadoUtc.Value, DateTimeKind.Utc) > DateTime.SpecifyKind(ultimo.InicioUtc, DateTimeKind.Utc);
                        var reintentoDisponible = ultimo?.Estado == "Fallida" &&
                            (cambioDeHora || (ultimo.FinUtc.HasValue && ahoraUtc >= DateTime.SpecifyKind(ultimo.FinUtc.Value, DateTimeKind.Utc) + EsperaReintento));
                        if (ultimo == null || reintentoDisponible)
                        {
                            var clave = ultimo == null ? claveDia : $"{claveDia}:{intentos.Count + 1}";
                            var servicio = scope.ServiceProvider.GetRequiredService<SalidasProduccionEjecucionService>();
                            var fecha = ajuste.ConsultarDiaAnterior ? hoy.AddDays(-1) : hoy;
                            await servicio.EjecutarAsync(fecha, "Automática", clave, null, stoppingToken);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Error revisando la programación de salidas de producción."); }

            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
