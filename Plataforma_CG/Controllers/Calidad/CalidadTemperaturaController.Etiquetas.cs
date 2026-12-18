using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Plataforma_CG.Models;
using Plataforma_CG.Services;

namespace Plataforma_CG.Controllers;

public sealed partial class CalidadTemperaturaController
{
    private const string ConsultaEtiquetas = """
        SELECT e.Codigo, e.UbicacionId, e.Tipo, e.Metodo, e.Punto, u.Planta, u.Zona, u.Activa AS UbicacionActiva
        FROM dbo.CalidadTemperaturaEtiqueta e
        JOIN dbo.CalidadTemperaturaUbicacion u ON u.Id = e.UbicacionId
        WHERE e.RetiradaUtc IS NULL
        """;

    [HttpGet("Etiquetas")]
    public async Task<IActionResult> Etiquetas(string? editar, CancellationToken ct)
    {
        await using var cn = Conexion();
        try
        {
            var codigo = NormalizarCodigoEtiqueta(editar);
            var lugar = codigo is null ? null : await BuscarEtiquetaAsync(cn, codigo, ct);
            var edicion = lugar is null ? new TemperaturaEtiquetaEdicion() : new TemperaturaEtiquetaEdicion
            {
                Codigo = lugar.Codigo, Tipo = lugar.Tipo, Metodo = lugar.Metodo, UbicacionId = lugar.UbicacionId, Punto = lugar.Punto
            };
            var aviso = editar is not null && lugar is null ? "La etiqueta solicitada no existe." : null;
            var errorImpresion = TempData["EtiquetaTemperaturaError"] as string;
            return await VistaEtiquetasAsync(cn, edicion,
                aviso ?? errorImpresion ?? TempData["EtiquetaTemperaturaMensaje"] as string,
                aviso is not null || errorImpresion is not null, null, ct);
        }
        catch (SqlException ex)
        {
            return EtiquetasNoDisponibles(ex);
        }
    }

    [HttpPost("Etiquetas")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> GuardarEtiqueta(TemperaturaEtiquetaEdicion edicion, CancellationToken ct)
    {
        var codigo = NormalizarCodigoEtiqueta(edicion.Codigo);
        var punto = Regex.Replace(edicion.Punto?.Trim() ?? "", @"\s+", " ");
        var tipo = Tipos.SingleOrDefault(t => t.Clave == edicion.Tipo);
        await using var cn = Conexion();
        try
        {
            if (!ModelState.IsValid || (edicion.Codigo is not null && codigo is null)
                || tipo is null || !tipo.Metodos.Contains(edicion.Metodo) || punto.Any(char.IsControl))
                return await VistaEtiquetasAsync(cn, edicion, "Revisa el tipo, la ubicación y el método de medición.", true, null, ct);

            var nuevoCodigo = codigo ?? "CT" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
            var datos = new { Codigo = CodigoEtiquetaSql(nuevoCodigo), edicion.UbicacionId, edicion.Tipo, edicion.Metodo, Punto = punto };
            const string insertar = """
                INSERT INTO dbo.CalidadTemperaturaEtiqueta (Codigo, UbicacionId, Tipo, Metodo, Punto)
                SELECT @Codigo, Id, @Tipo, @Metodo, @Punto
                FROM dbo.CalidadTemperaturaUbicacion WHERE Id = @UbicacionId AND Activa = 1;
                """;
            const string actualizar = """
                UPDATE e SET UbicacionId = u.Id, Tipo = @Tipo, Metodo = @Metodo, Punto = @Punto
                FROM dbo.CalidadTemperaturaEtiqueta e
                JOIN dbo.CalidadTemperaturaUbicacion u ON u.Id = @UbicacionId AND u.Activa = 1
                WHERE e.Codigo = @Codigo AND e.RetiradaUtc IS NULL;
                """;

            try
            {
                var filas = await cn.ExecuteAsync(new CommandDefinition(codigo is null ? insertar : actualizar, datos, cancellationToken: ct));
                if (filas == 0)
                    return await VistaEtiquetasAsync(cn, edicion, "La ubicación o la etiqueta ya no está disponible.", true, null, ct);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                const string existente = """
                    SELECT Codigo FROM dbo.CalidadTemperaturaEtiqueta
                    WHERE UbicacionId = @UbicacionId AND Tipo = @Tipo AND Punto = @Punto AND RetiradaUtc IS NULL;
                    """;
                var duplicada = await cn.ExecuteScalarAsync<string?>(new CommandDefinition(existente, datos, cancellationToken: ct));
                if (duplicada is null) throw;
                return await VistaEtiquetasAsync(cn, edicion, "Ya existe una etiqueta para este lugar.", true, duplicada, ct);
            }

            TempData["EtiquetaTemperaturaMensaje"] = codigo is null ? "Etiqueta creada." : "Etiqueta actualizada.";
            return RedirectToAction(nameof(Etiquetas), new { editar = nuevoCodigo });
        }
        catch (SqlException ex)
        {
            return EtiquetasNoDisponibles(ex);
        }
    }

    [HttpPost("Etiquetas/{codigo}/Eliminar")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EliminarEtiqueta(string codigo, CancellationToken ct)
    {
        var normalizado = NormalizarCodigoEtiqueta(codigo);
        if (normalizado is null) return NotFound();

        try
        {
            await using var cn = Conexion();
            const string retirar = """
                UPDATE dbo.CalidadTemperaturaEtiqueta
                SET RetiradaUtc = SYSUTCDATETIME()
                WHERE Codigo = @Codigo AND RetiradaUtc IS NULL;
                """;
            var filas = await cn.ExecuteAsync(new CommandDefinition(
                retirar, new { Codigo = CodigoEtiquetaSql(normalizado) }, cancellationToken: ct));
            TempData["EtiquetaTemperaturaMensaje"] = filas > 0 ? "Etiqueta eliminada." : "La etiqueta ya no está en el catálogo.";
            return RedirectToAction(nameof(Etiquetas));
        }
        catch (SqlException ex)
        {
            return EtiquetasNoDisponibles(ex);
        }
    }

    [HttpGet("Etiquetas/Ubicacion")]
    public async Task<IActionResult> UbicacionEtiqueta(string? codigo, CancellationToken ct)
    {
        codigo = NormalizarCodigoEtiqueta(codigo);
        if (codigo is null)
            return BadRequest(new { mensaje = "Ingresa un código de etiqueta de ubicación válido." });

        try
        {
            await using var cn = Conexion();
            var etiqueta = await BuscarEtiquetaAsync(cn, codigo, ct);
            return etiqueta is { UbicacionActiva: true }
                ? Ok(etiqueta)
                : NotFound(new { mensaje = "La etiqueta no corresponde a una ubicación activa." });
        }
        catch (SqlException ex)
        {
            return EtiquetasNoDisponibles(ex);
        }
    }

    [HttpGet("Etiquetas/{codigo}/PDF")]
    public async Task<IActionResult> DescargarEtiqueta(string codigo, CancellationToken ct)
    {
        var normalizado = NormalizarCodigoEtiqueta(codigo);
        if (normalizado is null) return NotFound();
        try
        {
            await using var cn = Conexion();
            var etiqueta = await BuscarEtiquetaAsync(cn, normalizado, ct);
            return etiqueta is { UbicacionActiva: true }
                ? File(EtiquetaTemperaturaDocumento.Pdf(etiqueta, EnlaceCaptura(etiqueta.Codigo)),
                    "application/pdf", $"SIGO-Ubicacion-{etiqueta.Codigo}.pdf")
                : NotFound();
        }
        catch (SqlException ex)
        {
            return EtiquetasNoDisponibles(ex);
        }
    }

    [HttpPost("Etiquetas/{codigo}/Imprimir")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ImprimirEtiqueta(string codigo, string? ip, CancellationToken ct, int dpi = 203)
    {
        var normalizado = NormalizarCodigoEtiqueta(codigo);
        if (normalizado is null) return NotFound();
        var direccion = DireccionImpresora(ip);
        if (!ModelState.IsValid || direccion is null || dpi is not (203 or 300))
            return ResultadoImpresion(normalizado, "Ingresa una IP de la red local y selecciona 203 o 300 dpi.", false);

        try
        {
            await using var cn = Conexion();
            var etiqueta = await BuscarEtiquetaAsync(cn, normalizado, ct);
            if (etiqueta is not { UbicacionActiva: true }) return NotFound();

            using var espera = CancellationTokenSource.CreateLinkedTokenSource(ct);
            espera.CancelAfter(TimeSpan.FromSeconds(6));
            using var cliente = new TcpClient(AddressFamily.InterNetwork);
            await cliente.ConnectAsync(direccion, 9100, espera.Token);
            await using var flujo = cliente.GetStream();
            var zpl = EtiquetaTemperaturaDocumento.Zpl(etiqueta, EnlaceCaptura(etiqueta.Codigo), dpi);
            await flujo.WriteAsync(Encoding.ASCII.GetBytes(zpl), espera.Token);
            return ResultadoImpresion(normalizado, $"Etiqueta enviada a {direccion}.", true);
        }
        catch (Exception ex) when (ex is SocketException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "No se pudo enviar la etiqueta de Calidad {Codigo} a la impresora.", normalizado);
            return ResultadoImpresion(normalizado, "No se pudo enviar a la impresora. Puedes volver a intentar o descargar el PDF.", false);
        }
        catch (SqlException ex)
        {
            return EtiquetasNoDisponibles(ex);
        }
    }

    private RedirectToActionResult ResultadoImpresion(string codigo, string mensaje, bool exito)
    {
        TempData[exito ? "EtiquetaTemperaturaMensaje" : "EtiquetaTemperaturaError"] = mensaje;
        return RedirectToAction(nameof(Etiquetas), new { editar = codigo });
    }

    private async Task<ViewResult> VistaEtiquetasAsync(SqlConnection cn, TemperaturaEtiquetaEdicion edicion,
        string? mensaje, bool error, string? duplicada, CancellationToken ct)
    {
        const string ubicaciones = """
            SELECT Id, Planta, Zona FROM dbo.CalidadTemperaturaUbicacion WHERE Activa = 1 ORDER BY Planta, Zona;
            """;
        using var datos = await cn.QueryMultipleAsync(new CommandDefinition(
            ubicaciones + "\n" + ConsultaEtiquetas + " ORDER BY u.Planta, u.Zona, e.Punto, e.Tipo;", cancellationToken: ct));
        return View(nameof(Etiquetas), new TemperaturaEtiquetasPagina(
            (await datos.ReadAsync<TemperaturaUbicacion>()).AsList(),
            (await datos.ReadAsync<TemperaturaEtiqueta>()).AsList(),
            edicion, mensaje, duplicada, error));
    }

    private static Task<TemperaturaEtiqueta?> BuscarEtiquetaAsync(SqlConnection cn, string codigo, CancellationToken ct) =>
        cn.QuerySingleOrDefaultAsync<TemperaturaEtiqueta>(new CommandDefinition(
            ConsultaEtiquetas + " AND e.Codigo = @Codigo;", new { Codigo = CodigoEtiquetaSql(codigo) }, cancellationToken: ct));

    private static DbString CodigoEtiquetaSql(string? codigo) => new()
    {
        Value = codigo, Length = 12, IsAnsi = true, IsFixedLength = true
    };

    private static string? NormalizarCodigoEtiqueta(string? codigo)
    {
        var limpio = codigo?.Trim().ToUpperInvariant();
        return limpio is { Length: 12 } && limpio.StartsWith("CT", StringComparison.Ordinal)
            && limpio.Skip(2).All(char.IsAsciiHexDigit) ? limpio : null;
    }

    private static IPAddress? DireccionImpresora(string? ip)
    {
        ip = ip?.Trim();
        if (!IPAddress.TryParse(ip, out var direccion) || direccion.AddressFamily != AddressFamily.InterNetwork
            || direccion.ToString() != ip)
            return null;

        var octetos = direccion.GetAddressBytes();
        return octetos is [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..] ? direccion : null;
    }

    private string EnlaceCaptura(string codigo)
    {
        var configurada = configuration["CalidadTemperatura:UrlPublica"]?.Trim();
        if (Uri.TryCreate(configurada?.TrimEnd('/') + "/", UriKind.Absolute, out var basePublica)
            && basePublica.Scheme is "http" or "https" && string.IsNullOrEmpty(basePublica.Query)
            && string.IsNullOrEmpty(basePublica.Fragment) && string.IsNullOrEmpty(basePublica.UserInfo))
            return new Uri(basePublica, $"CalidadTemperatura?etiqueta={codigo}").AbsoluteUri;

        return Url.Action(nameof(Index), null, new { etiqueta = codigo }, Request.Scheme)!;
    }

    private ObjectResult EtiquetasNoDisponibles(SqlException ex)
    {
        logger.LogWarning(ex, "No se pudo consultar o actualizar el catálogo de etiquetas de Calidad.");
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { mensaje = "El catálogo de etiquetas de ubicación no está disponible." });
    }
}
