using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using Plataforma_CG.Models;

namespace Plataforma_CG.Controllers;

[Authorize]
[Route("CalidadTemperatura")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CalidadTemperaturaController(
    AppDbContextUsuarios usuarios,
    IConfiguration configuration,
    ILogger<CalidadTemperaturaController> logger) : Controller
{
    private const string RutaModulo = "/CalidadTemperatura";
    private const int TamanoPagina = 25;
    private static readonly TimeZoneInfo HoraPlanta = TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time (Mexico)");
    private static readonly TemperaturaTipo[] Tipos =
    [
        new("area", "Área / proceso", "building", ["Aire ambiente", "Superficie"]),
        new("producto", "Producto", "box-seam", ["Penetración", "Superficie"]),
        new("canal", "Canal", "tag", ["Penetración", "Superficie"]),
        new("almacen", "Almacén", "boxes", ["Aire ambiente", "Superficie"])
    ];

    private const string ConsultaFiltrada = """
        FROM dbo.CalidadTemperaturaMedicion
        WHERE RegistradaUtc >= @Desde AND RegistradaUtc < @Hasta
          AND (@Planta IS NULL OR Planta = @Planta)
          AND (@Tipo IS NULL OR Tipo = @Tipo)
          AND (@Evaluacion IS NULL OR Evaluacion = @Evaluacion)
          AND (@Referencia IS NULL OR CHARINDEX(@Referencia, Referencia) > 0 OR CHARINDEX(@Referencia, Lote) > 0)
        """;
    private const string Columnas = """
        Id, RegistradaUtc, UsuarioNombre, Planta, Zona, Tipo, Metodo, Temperatura, Origen, Equipo,
        Referencia, Lote, Punto, Observacion, Minimo, Maximo, Evaluacion
        """;

    private string Cuenta => User.FindFirst("Correo")?.Value.Trim() ?? User.Identity?.Name?.Trim() ?? "";
    private string Nombre => User.Identity?.Name?.Trim() ?? Cuenta;
    private static DateOnly Hoy => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, HoraPlanta).DateTime);

    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (string.IsNullOrEmpty(Cuenta) || !int.TryParse(User.FindFirst("PerfilId")?.Value, out var perfilId)
            || perfilId <= 0 || User.HasClaim("ModoLimitado", "true")
            || !await usuarios.SidebarPermisos.AnyAsync(p => p.PerfilId == perfilId
                && p.Modulo.Activo && p.Modulo.Url == RutaModulo,
                HttpContext.RequestAborted))
        {
            context.Result = Forbid();
            return;
        }

        await next();
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        try
        {
            await using var cn = Conexion();
            const string sql = """
                SELECT Id, Planta, Zona FROM dbo.CalidadTemperaturaUbicacion WHERE Activa = 1 ORDER BY Planta, Zona;
                SELECT r.UbicacionId, r.Tipo, r.Metodo, r.Minimo, r.Maximo
                FROM dbo.CalidadTemperaturaRango r
                JOIN dbo.CalidadTemperaturaUbicacion u ON u.Id = r.UbicacionId AND u.Activa = 1;
                """;
            using var resultados = await cn.QueryMultipleAsync(new CommandDefinition(sql, cancellationToken: ct));
            var ubicaciones = (await resultados.ReadAsync<TemperaturaUbicacion>()).AsList();
            var rangos = (await resultados.ReadAsync<TemperaturaRango>()).AsList();
            return View(new CalidadTemperaturaPagina(Hoy, true, ubicaciones, rangos, Tipos));
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "No se pudo cargar el catálogo de temperaturas de Calidad.");
            return View(new CalidadTemperaturaPagina(Hoy, false, [], [], Tipos));
        }
    }

    [HttpPost("Mediciones")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Guardar([FromBody] TemperaturaCaptura? captura, CancellationToken ct)
    {
        if (!ModelState.IsValid || captura is null || captura.SolicitudId == Guid.Empty
            || captura.Temperatura is not decimal temperatura || decimal.Round(temperatura, 2) != temperatura)
            return BadRequest(new { mensaje = "Revisa los datos y captura una temperatura entre −100 y 300 °C con hasta dos decimales." });

        var tipo = Tipos.SingleOrDefault(t => t.Clave == captura.Tipo);
        if (tipo is null || !tipo.Metodos.Contains(captura.Metodo))
            return BadRequest(new { mensaje = "Selecciona un tipo y un método válidos." });

        var referencia = Limpiar(captura.Referencia);
        var lote = Limpiar(captura.Lote);
        var equipo = captura.Origen == "Bluetooth" ? Limpiar(captura.Equipo) : null;
        var observacion = Limpiar(captura.Observacion);
        if ((tipo.Clave is "producto" or "canal") && referencia is null && lote is null)
            return BadRequest(new { mensaje = "Ingresa la etiqueta o el lote para identificar el producto o canal." });
        if (captura.Origen == "Bluetooth" && equipo is null)
            return BadRequest(new { mensaje = "Vuelve a tomar la lectura para identificar el termómetro Bluetooth." });

        try
        {
            await using var cn = Conexion();
            const string buscarSolicitud = """
                SELECT Id FROM dbo.CalidadTemperaturaMedicion WHERE UsuarioCuenta = @Cuenta AND SolicitudId = @SolicitudId;
                """;
            var cuenta = Cuenta;
            var idExistente = await cn.ExecuteScalarAsync<long?>(new CommandDefinition(buscarSolicitud,
                new { Cuenta = cuenta, captura.SolicitudId }, cancellationToken: ct));
            if (idExistente.HasValue)
                return Ok(new { id = idExistente.Value });

            const string consultarUbicacion = """
                SELECT u.Planta, u.Zona, r.Minimo, r.Maximo
                FROM dbo.CalidadTemperaturaUbicacion u
                LEFT JOIN dbo.CalidadTemperaturaRango r ON r.UbicacionId = u.Id AND r.Tipo = @Tipo AND r.Metodo = @Metodo
                WHERE u.Id = @UbicacionId AND u.Activa = 1;
                """;
            var contexto = await cn.QuerySingleOrDefaultAsync<ContextoCaptura>(new CommandDefinition(consultarUbicacion,
                new { captura.UbicacionId, captura.Tipo, captura.Metodo }, cancellationToken: ct));
            if (contexto is null)
                return BadRequest(new { mensaje = "La ubicación ya no está disponible. Actualiza el módulo." });

            var evaluacion = "sin-rango";
            if (contexto.Minimo.HasValue && contexto.Maximo.HasValue)
                evaluacion = temperatura >= contexto.Minimo.Value && temperatura <= contexto.Maximo.Value
                    ? "dentro" : "fuera";
            if (evaluacion == "fuera" && observacion is null)
                return BadRequest(new { mensaje = "Agrega una observación para guardar una lectura fuera del rango de referencia." });

            const string insertar = """
                INSERT INTO dbo.CalidadTemperaturaMedicion
                    (SolicitudId, UsuarioCuenta, UsuarioNombre, UbicacionId, Planta, Zona, Tipo, Metodo,
                     Temperatura, Origen, Equipo, Referencia, Lote, Punto, Observacion, Minimo, Maximo, Evaluacion)
                SELECT @SolicitudId, @Cuenta, @Nombre, @UbicacionId, @Planta, @Zona, @Tipo, @Metodo,
                       @Temperatura, @Origen, @Equipo, @Referencia, @Lote, @Punto, @Observacion, @Minimo, @Maximo, @Evaluacion
                WHERE NOT EXISTS (
                    SELECT 1 FROM dbo.CalidadTemperaturaMedicion WITH (UPDLOCK, HOLDLOCK)
                    WHERE UsuarioCuenta = @Cuenta AND SolicitudId = @SolicitudId
                );
                """;
            var id = await cn.ExecuteScalarAsync<long>(new CommandDefinition(insertar + "\n" + buscarSolicitud, new
            {
                captura.SolicitudId, Cuenta = cuenta, Nombre, captura.UbicacionId, contexto.Planta, contexto.Zona,
                captura.Tipo, captura.Metodo, Temperatura = temperatura, captura.Origen, Equipo = equipo,
                Referencia = referencia, Lote = lote, Punto = Limpiar(captura.Punto), Observacion = observacion,
                contexto.Minimo, contexto.Maximo, Evaluacion = evaluacion
            }, cancellationToken: ct));
            return Ok(new { id });
        }
        catch (SqlException ex)
        {
            return BitacoraNoDisponible(ex);
        }
    }

    [HttpGet("Mediciones")]
    public async Task<IActionResult> Mediciones([FromQuery] TemperaturaFiltro filtro, CancellationToken ct)
    {
        if (!ModelState.IsValid || !PeriodoValido(filtro))
            return BadRequest(new { mensaje = "Selecciona un periodo válido de hasta 31 días." });

        var sql = $"""
            SELECT COUNT_BIG(*) Total,
                COUNT_BIG(CASE WHEN Evaluacion = 'fuera' THEN 1 END) Fuera,
                COUNT_BIG(CASE WHEN Origen = 'Bluetooth' THEN 1 END) Bluetooth
            {ConsultaFiltrada};
            SELECT {Columnas} {ConsultaFiltrada}
            ORDER BY RegistradaUtc DESC, Id DESC OFFSET @Omitir ROWS FETCH NEXT @Limite ROWS ONLY;
            """;
        try
        {
            await using var cn = Conexion();
            using var resultados = await cn.QueryMultipleAsync(new CommandDefinition(sql, Parametros(filtro), cancellationToken: ct));
            var resumen = await resultados.ReadSingleAsync<ResumenMediciones>();
            var registros = (await resultados.ReadAsync<Medicion>()).AsList();
            return Ok(new { registros, resumen, pagina = filtro.Pagina, tamanoPagina = TamanoPagina });
        }
        catch (SqlException ex)
        {
            return BitacoraNoDisponible(ex);
        }
    }

    [HttpGet("Exportar")]
    public async Task<IActionResult> Exportar([FromQuery] TemperaturaFiltro filtro, CancellationToken ct)
    {
        if (!ModelState.IsValid || !PeriodoValido(filtro))
            return BadRequest("Selecciona un periodo válido de hasta 31 días.");

        try
        {
            await using var cn = Conexion();
            var registros = await cn.QueryAsync<Medicion>(new CommandDefinition(
                $"SELECT {Columnas} {ConsultaFiltrada} ORDER BY RegistradaUtc DESC, Id DESC;",
                Parametros(filtro), cancellationToken: ct));
            var csv = new StringBuilder("\uFEFFFecha (hora de planta),Usuario,Planta,Zona,Tipo,Método,Temperatura (°C),Origen,Equipo,Etiqueta o arete,Lote,Punto,Observación,Mínimo,Máximo,Evaluación\r\n");
            foreach (var registro in registros)
            {
                var fecha = TimeZoneInfo.ConvertTime(registro.RegistradaUtc, HoraPlanta);
                csv.AppendJoin(",", new[]
                {
                    fecha.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    Celda(registro.UsuarioNombre), Celda(registro.Planta), Celda(registro.Zona),
                    Celda(Tipos.SingleOrDefault(t => t.Clave == registro.Tipo)?.Nombre ?? registro.Tipo),
                    Celda(registro.Metodo), Numero(registro.Temperatura), Celda(registro.Origen), Celda(registro.Equipo),
                    Celda(registro.Referencia), Celda(registro.Lote), Celda(registro.Punto), Celda(registro.Observacion),
                    Numero(registro.Minimo), Numero(registro.Maximo), Celda(registro.Evaluacion switch
                    {
                        "dentro" => "Dentro de rango",
                        "fuera" => "Fuera de rango",
                        _ => "Sin rango"
                    })
                }).Append("\r\n");
            }

            return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", $"temperaturas-calidad-{Hoy:yyyy-MM-dd}.csv");
        }
        catch (SqlException ex)
        {
            return BitacoraNoDisponible(ex);
        }
    }

    private SqlConnection Conexion() => new(configuration.GetConnectionString("CadenaSQLSIGO"));

    private ObjectResult BitacoraNoDisponible(SqlException ex)
    {
        logger.LogWarning(ex, "No se pudo acceder a la bitácora de temperaturas de Calidad.");
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { mensaje = "La bitácora de temperaturas no está disponible. Intenta de nuevo." });
    }

    private static bool PeriodoValido(TemperaturaFiltro filtro)
    {
        var hoy = Hoy;
        var desde = filtro.Desde ?? hoy;
        var hasta = filtro.Hasta ?? hoy;
        return desde >= new DateOnly(2000, 1, 1) && hasta <= hoy && hasta.DayNumber - desde.DayNumber is >= 0 and < 31;
    }

    private static object Parametros(TemperaturaFiltro filtro)
    {
        var hoy = Hoy;
        DateTimeOffset Utc(DateOnly dia) => TimeZoneInfo.ConvertTimeToUtc(dia.ToDateTime(TimeOnly.MinValue), HoraPlanta);
        return new
        {
            Desde = Utc(filtro.Desde ?? hoy), Hasta = Utc((filtro.Hasta ?? hoy).AddDays(1)),
            Planta = Limpiar(filtro.Planta), Tipo = Limpiar(filtro.Tipo), Evaluacion = Limpiar(filtro.Evaluacion),
            Referencia = Limpiar(filtro.Referencia), Omitir = (filtro.Pagina - 1L) * TamanoPagina, Limite = TamanoPagina
        };
    }

    private static string? Limpiar(string? texto) => string.IsNullOrWhiteSpace(texto) ? null : texto.Trim();
    private static string Numero(decimal? numero) => numero?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";

    private static string Celda(string? texto)
    {
        if (string.IsNullOrEmpty(texto))
            return "";

        if (texto.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' || texto[0] is '\t' or '\r' or '\n')
            texto = "'" + texto;
        return "\"" + texto.Replace("\"", "\"\"") + "\"";
    }

    private sealed record ContextoCaptura(string Planta, string Zona, decimal? Minimo, decimal? Maximo);
    private sealed record ResumenMediciones(long Total, long Fuera, long Bluetooth);
    private sealed record Medicion(
        long Id, DateTimeOffset RegistradaUtc, string UsuarioNombre, string Planta, string Zona, string Tipo,
        string Metodo, decimal Temperatura, string Origen, string? Equipo, string? Referencia, string? Lote,
        string? Punto, string? Observacion, decimal? Minimo, decimal? Maximo, string Evaluacion);
}
