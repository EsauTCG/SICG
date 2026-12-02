using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Plataforma_CG.Middleware;

public sealed class DestinosDiariosLecturaHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, IConfiguration configuration) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Esquema = "DestinosDiariosToken";
    public const string Consulta = "DestinosDiariosConsulta";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = configuration["Planeador:DestinosDiarios:TokenLectura"];
        var encabezado = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(token) || token.Length < 32 || encabezado.Count == 0)
            return Task.FromResult(AuthenticateResult.NoResult());
        if (encabezado.Count != 1 || !AuthenticationHeaderValue.TryParse(encabezado[0], out var auth)
            || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(auth.Parameter) || !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(token)), SHA256.HashData(Encoding.UTF8.GetBytes(auth.Parameter))))
            return Task.FromResult(AuthenticateResult.Fail("Credencial de lectura inválida."));

        var identidad = new ClaimsIdentity([new Claim(ClaimTypes.Name, "Integración de destinos diarios")], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identidad), Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }
}
