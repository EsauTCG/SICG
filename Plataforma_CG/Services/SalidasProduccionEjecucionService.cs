using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using Plataforma_CG.Models;

namespace Plataforma_CG.Services;

public sealed class SalidasProduccionEjecucionService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SalidasProduccionEjecucionService> _logger;

    public SalidasProduccionEjecucionService(IServiceScopeFactory scopes, ILogger<SalidasProduccionEjecucionService> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public async Task<EjecucionSalidasProduccion?> EjecutarAsync(
        DateOnly fecha, string origen, string clave, string? usuario, CancellationToken cancellationToken)
    {
        var registro = new EjecucionSalidasProduccion
        {
            Clave = clave, FechaDatos = fecha, Origen = origen, Usuario = usuario?.Length > 150 ? usuario[..150] : usuario,
            Estado = "En curso", InicioUtc = DateTime.UtcNow
        };
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.EjecucionesSalidasProduccion.Add(registro);
            try { await db.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateException) when (origen == "Automática")
            {
                // Otra instancia pudo haber reservado esta ejecución.
                if (await db.EjecucionesSalidasProduccion.AsNoTracking().AnyAsync(x => x.Clave == clave, cancellationToken))
                    return null;
                throw;
            }
        }

        try
        {
            using var scope = _scopes.CreateScope();
            var importador = scope.ServiceProvider.GetRequiredService<SalidasProduccionImportador>();
            var (lineas, foliosPendientes) = await importador.ImportarAsync(fecha, cancellationToken);
            registro.Lineas = lineas;
            registro.Estado = "Correcta";
            registro.Mensaje = foliosPendientes > 0
                ? $"Salidas guardadas en SIGO. Folios sin importe en el diario: {foliosPendientes}."
                : "Salidas del día guardadas en SIGO.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Falló la importación de salidas {Fecha}, origen {Origen}.", fecha, origen);
            registro.Estado = "Fallida";
            var mensaje = ex.GetBaseException().Message;
            registro.Mensaje = mensaje.Length > 2000 ? mensaje[..2000] : mensaje;
        }
        registro.FinUtc = DateTime.UtcNow;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.EjecucionesSalidasProduccion
                .Where(x => x.Id == registro.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, registro.Estado)
                    .SetProperty(x => x.Mensaje, registro.Mensaje)
                    .SetProperty(x => x.Lineas, registro.Lineas)
                    .SetProperty(x => x.FinUtc, registro.FinUtc), CancellationToken.None);
        }
        return registro;
    }
}
