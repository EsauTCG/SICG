using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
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
public sealed partial class CalidadTemperaturaController(
    AppDbContextUsuarios usuarios,
    IConfiguration configuration,
    IDataProtectionProvider proteccionDatos,
    ILogger<CalidadTemperaturaController> logger) : Controller
{
    private const string RutaModulo = "/CalidadTemperatura";
    private const int TamanoPagina = 25;
    private const int LimiteCoincidencias = 20;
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
          AND (@Referencia IS NULL OR CHARINDEX(@Referencia, Referencia) > 0 OR CHARINDEX(@Referencia, Lote) > 0
               OR CHARINDEX(@Referencia, EtiquetaMeat) > 0 OR CHARINDEX(@Referencia, LoteMeat) > 0
               OR CHARINDEX(@Referencia, ArticuloIdMeat) > 0 OR CHARINDEX(@Referencia, ArticuloNombreMeat) > 0
               OR CHARINDEX(@Referencia, EtiquetaUbicacion) > 0)
        """;
    private const string Columnas = """
        Id, RegistradaUtc, UsuarioNombre, Planta, Zona, Tipo, Metodo, Temperatura, Origen, Equipo,
        Referencia, Lote, Punto, Observacion, Minimo, Maximo, Evaluacion,
        ArticuloIdMeat AS ArticuloId, ArticuloNombreMeat AS Nombre, UsaArticuloBaseMeat AS UsaArticuloBase,
        EtiquetaMeat AS CodigoEtiqueta, AlmacenMeat AS Almacen, LoteMeat,
        LineaPesoCalienteMeat AS LineaPesoCaliente, ClasificacionPesoCalienteMeat AS ClasificacionPesoCaliente,
        EtiquetaUbicacion
        """;
    private const string ConsultaTrazabilidad = """
        SET NOCOUNT ON;
        DECLARE @Coincidencias TABLE (ProduccionId int NOT NULL PRIMARY KEY);

        INSERT INTO @Coincidencias (ProduccionId)
        SELECT a.ProduccionId
        FROM dbo.Produccion a
        WHERE a.CodigoEtiqueta = @Codigo AND a.Estatus = 1;

        IF @@ROWCOUNT = 0 AND LEN(@Codigo) <= 20
        BEGIN
            INSERT INTO @Coincidencias (ProduccionId)
            SELECT DISTINCT a.ProduccionId
            FROM dbo.Canal canal
            JOIN dbo.Produccion a ON a.ProduccionId = canal.ProduccionId
            WHERE canal.Arete = @Codigo AND a.Estatus = 1;
        END;

        SELECT DISTINCT TOP (@Limite)
            CONVERT(nvarchar(80), COALESCE(f.ArticuloId, d.ArticuloId)) AS ArticuloId,
            CASE WHEN f.ArticuloId IS NOT NULL THEN f.Nombre ELSE d.Nombre END AS Nombre,
            CONVERT(bit, CASE WHEN a.CodigoEtiqueta LIKE 'SACT%' AND f.ArticuloId IS NULL THEN 1 ELSE 0 END) AS UsaArticuloBase,
            a.CodigoEtiqueta,
            b.Nombre AS Almacen,
            c.Nombre AS Lote,
            g.LineaPesoCaliente,
            g.ClasificacionPesoCaliente
        FROM @Coincidencias coincidencia
        JOIN dbo.Produccion a ON a.ProduccionId = coincidencia.ProduccionId
        JOIN TIF_CommerciaNET.dbo.Almacen b ON a.Almacen = b.AlmacenId
        JOIN dbo.Lote c ON a.LoteId = c.LoteId
        JOIN TIF_CommerciaNET.dbo.Articulo d ON a.Articulo = d.ArticuloId
        LEFT JOIN dbo.CanalDetalle e ON a.ProduccionId = e.ProduccionId AND a.CodigoEtiqueta LIKE 'SACT%'
        LEFT JOIN TIF_CommerciaNET.dbo.Articulo f ON e.ClasificacionId = f.Clasifica1
        OUTER APPLY (
            SELECT TOP (1) x.LineaPesoCaliente, x.ClasificacionPesoCaliente
            FROM dbo.LogPesoCalienteReclasificacion x
            WHERE x.ProduccionId = a.ProduccionId
            ORDER BY x.FechaRegistro DESC, x.LineaPesoCaliente, x.ClasificacionPesoCaliente
        ) g
        WHERE a.Estatus = 1
        ORDER BY CodigoEtiqueta, ArticuloId;
        """;

    private string Cuenta => User.FindFirst("Correo")?.Value.Trim() ?? User.Identity?.Name?.Trim() ?? "";
    private string Nombre => User.Identity?.Name?.Trim() ?? Cuenta;
    private IDataProtector ProtectorTrazabilidad => proteccionDatos.CreateProtector("CalidadTemperatura.Trazabilidad.v1", Cuenta);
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
    public async Task<IActionResult> Index(string? etiqueta, CancellationToken ct)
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
            var codigo = NormalizarCodigoEtiqueta(etiqueta);
            var lugar = codigo is null ? null : await BuscarEtiquetaAsync(cn, codigo, ct);
            var etiquetaActiva = lugar is { UbicacionActiva: true } ? lugar : null;
            var aviso = etiqueta is not null && etiquetaActiva is null
                ? "La etiqueta no corresponde a una ubicación activa. Revisa el código o captura la ubicación manualmente."
                : null;
            return View(new CalidadTemperaturaPagina(Hoy, true, ubicaciones, rangos, Tipos, etiquetaActiva, aviso));
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "No se pudo cargar el catálogo de temperaturas de Calidad.");
            return View(new CalidadTemperaturaPagina(Hoy, false, [], [], Tipos));
        }
    }

    [HttpGet("Trazabilidad")]
    public async Task<IActionResult> Trazabilidad(string? codigo, CancellationToken ct)
    {
        codigo = Limpiar(codigo);
        if (codigo is null || codigo.Length > 50 || codigo.Any(char.IsControl))
            return BadRequest(new { mensaje = "Ingresa una etiqueta o un arete de hasta 50 caracteres." });

        var cadena = configuration.GetConnectionString("CadenaMeatTIF");
        if (string.IsNullOrWhiteSpace(cadena))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { mensaje = "La consulta a TIF Meat no está configurada." });

        try
        {
            await using var cn = new SqlConnection(cadena);
            var registros = (await cn.QueryAsync<TrazabilidadMedicion>(new CommandDefinition(ConsultaTrazabilidad, new
            {
                Codigo = new DbString { Value = codigo, IsAnsi = true, Length = 50 },
                Limite = LimiteCoincidencias + 1
            }, commandTimeout: 10, cancellationToken: ct))).AsList();

            if (registros.Count > LimiteCoincidencias)
                return Conflict(new { mensaje = "El código tiene demasiadas coincidencias. Verifica la etiqueta o ingresa el lote manualmente." });
            if (registros.Count == 0)
                return NotFound(new { mensaje = "Sin coincidencias activas en TIF Meat. Puedes ingresar el lote manualmente." });

            var protector = ProtectorTrazabilidad;
            return Ok(registros.ConvertAll(registro => registro with
            {
                Comprobante = protector.Protect(JsonSerializer.Serialize(new TrazabilidadVerificada(codigo, registro)))
            }));
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "No se pudo consultar la trazabilidad de temperaturas en TIF Meat.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { mensaje = "La consulta a TIF Meat no está disponible. Reintenta o ingresa el lote manualmente." });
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

            var punto = Limpiar(captura.Punto);
            var codigoEtiqueta = NormalizarCodigoEtiqueta(captura.EtiquetaUbicacion);
            if (captura.EtiquetaUbicacion is not null && codigoEtiqueta is null)
                return BadRequest(new { mensaje = "Escanea una etiqueta de ubicación válida para confirmar la captura." });

            TrazabilidadMedicion? trazabilidad = null;
            if (captura.ComprobanteTrazabilidad is { } comprobante)
            {
                trazabilidad = LeerTrazabilidad(comprobante, referencia);
                if (trazabilidad is null || tipo.Clave is not ("producto" or "canal"))
                    return BadRequest(new { mensaje = "Vuelve a buscar la etiqueta o el arete para confirmar sus datos antes de guardar." });
            }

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
                     Temperatura, Origen, Equipo, Referencia, Lote, Punto, Observacion, Minimo, Maximo, Evaluacion,
                     ArticuloIdMeat, ArticuloNombreMeat, UsaArticuloBaseMeat, EtiquetaMeat, AlmacenMeat, LoteMeat,
                     LineaPesoCalienteMeat, ClasificacionPesoCalienteMeat, EtiquetaUbicacion)
                SELECT @SolicitudId, @Cuenta, @Nombre, @UbicacionId, @Planta, @Zona, @Tipo, @Metodo,
                       @Temperatura, @Origen, @Equipo, @Referencia, @Lote, @Punto, @Observacion, @Minimo, @Maximo, @Evaluacion,
                       @ArticuloIdMeat, @ArticuloNombreMeat, @UsaArticuloBaseMeat, @EtiquetaMeat, @AlmacenMeat, @LoteMeat,
                       @LineaPesoCalienteMeat, @ClasificacionPesoCalienteMeat, @EtiquetaUbicacion
                WHERE NOT EXISTS (
                    SELECT 1 FROM dbo.CalidadTemperaturaMedicion WITH (UPDLOCK, HOLDLOCK)
                    WHERE UsuarioCuenta = @Cuenta AND SolicitudId = @SolicitudId
                )
                AND (@EtiquetaUbicacion IS NULL OR EXISTS (
                    SELECT 1
                    FROM dbo.CalidadTemperaturaEtiqueta e WITH (HOLDLOCK)
                    JOIN dbo.CalidadTemperaturaUbicacion u ON u.Id = e.UbicacionId AND u.Activa = 1
                    WHERE e.Codigo = @EtiquetaUbicacion AND e.UbicacionId = @UbicacionId
                      AND e.RetiradaUtc IS NULL
                      AND e.Tipo = @Tipo AND e.Metodo = @Metodo
                      AND e.Punto COLLATE Latin1_General_100_BIN2 = COALESCE(@Punto, N'') COLLATE Latin1_General_100_BIN2
                ));
                """;
            var id = await cn.ExecuteScalarAsync<long?>(new CommandDefinition(insertar + "\n" + buscarSolicitud, new
            {
                captura.SolicitudId, Cuenta = cuenta, Nombre, captura.UbicacionId, contexto.Planta, contexto.Zona,
                captura.Tipo, captura.Metodo, Temperatura = temperatura, captura.Origen, Equipo = equipo,
                Referencia = referencia, Lote = lote, Punto = punto, Observacion = observacion,
                contexto.Minimo, contexto.Maximo, Evaluacion = evaluacion,
                ArticuloIdMeat = trazabilidad?.ArticuloId, ArticuloNombreMeat = trazabilidad?.Nombre,
                UsaArticuloBaseMeat = trazabilidad?.UsaArticuloBase, EtiquetaMeat = trazabilidad?.CodigoEtiqueta,
                AlmacenMeat = trazabilidad?.Almacen, LoteMeat = trazabilidad?.Lote,
                LineaPesoCalienteMeat = trazabilidad?.LineaPesoCaliente,
                ClasificacionPesoCalienteMeat = trazabilidad?.ClasificacionPesoCaliente,
                EtiquetaUbicacion = CodigoEtiquetaSql(codigoEtiqueta)
            }, cancellationToken: ct));
            return id.HasValue ? Ok(new { id = id.Value })
                : BadRequest(new { mensaje = "La etiqueta cambió o ya no está activa. Escanéala de nuevo para confirmar la ubicación." });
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
            var csv = new StringBuilder("\uFEFFFecha (hora de planta),Usuario,Planta,Zona,Tipo,Método,Temperatura (°C),Origen,Equipo,Etiqueta o arete,Lote,Punto,Observación,Mínimo,Máximo,Evaluación"
                + ",Artículo Meat,Nombre del artículo,Etiqueta Meat,Almacén Meat,Lote Meat,Línea de peso caliente,Clasificación de peso caliente,Artículo base por falta de clasificación,Etiqueta de ubicación\r\n");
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
                    }),
                    Celda(registro.ArticuloId), Celda(registro.Nombre), Celda(registro.CodigoEtiqueta),
                    Celda(registro.Almacen), Celda(registro.LoteMeat), Celda(registro.LineaPesoCaliente),
                    Celda(registro.ClasificacionPesoCaliente), registro.UsaArticuloBase is bool articuloBase
                        ? Celda(articuloBase ? "Sí" : "No")
                        : "",
                    Celda(registro.EtiquetaUbicacion)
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

    private TrazabilidadMedicion? LeerTrazabilidad(string comprobante, string? referencia)
    {
        try
        {
            var consulta = JsonSerializer.Deserialize<TrazabilidadVerificada>(ProtectorTrazabilidad.Unprotect(comprobante));
            return consulta?.Referencia == referencia ? consulta?.Datos : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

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
    private sealed record TrazabilidadVerificada(string Referencia, TrazabilidadMedicion Datos);
    private sealed record TrazabilidadMedicion(
        string? ArticuloId, string? Nombre, bool UsaArticuloBase, string? CodigoEtiqueta, string? Almacen, string? Lote,
        string? LineaPesoCaliente, string? ClasificacionPesoCaliente)
    {
        public string? Comprobante { get; init; }
    }
    private sealed record ResumenMediciones(long Total, long Fuera, long Bluetooth);
    private sealed record Medicion(
        long Id, DateTimeOffset RegistradaUtc, string UsuarioNombre, string Planta, string Zona, string Tipo,
        string Metodo, decimal Temperatura, string Origen, string? Equipo, string? Referencia, string? Lote,
        string? Punto, string? Observacion, decimal? Minimo, decimal? Maximo, string Evaluacion,
        string? ArticuloId, string? Nombre, bool? UsaArticuloBase, string? CodigoEtiqueta, string? Almacen,
        string? LoteMeat, string? LineaPesoCaliente, string? ClasificacionPesoCaliente, string? EtiquetaUbicacion);
}
