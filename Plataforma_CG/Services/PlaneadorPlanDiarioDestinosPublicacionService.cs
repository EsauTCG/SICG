using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Plataforma_CG.AccesoDatos.Operaciones.Planeacion;
using Plataforma_CG.Models.Operaciones.Planeacion.Diaria;

namespace Plataforma_CG.Services;

public sealed class PlanDiarioDestinosPublicacionNoInstaladaException(string mensaje) : Exception(mensaje);

public sealed class PlaneadorPlanDiarioDestinosPublicacionService(PlaneadorPlanDiarioDestinosService catalogo, IConfiguration configuration)
{
    private static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web);
    private sealed record RevisionActual(int Revision, string Huella, DateTimeOffset PublicadoEnUtc);

    internal static string NormalizarTipo(string? tipoPlan) => tipoPlan?.Trim().ToUpperInvariant() switch
    {
        "NOV" => "NOV",
        "VG" => "VG",
        "MAQUILA" => PlanDiarioDestinosTipoPlan.Maquila,
        _ => throw new ArgumentException("Selecciona un tipo de publicación NOV, VG o Maquila.")
    };

    public static (DateOnly Fecha, string Tipo) ValidarDia(string? fecha, string? tipoPlan)
    {
        if (!DateOnly.TryParseExact(fecha, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dia)
            || dia.Year < 1753)
            throw new ArgumentException("Indica una fecha válida con formato AAAA-MM-DD.");
        return (dia, NormalizarTipo(tipoPlan));
    }

    private static CommandDefinition Cmd(string sql, object? args, SqlTransaction? tx, CancellationToken ct)
        => new(sql, args, tx, commandTimeout: 30, cancellationToken: ct);

    private static async Task VerificarInstalacionAsync(SqlConnection cn, SqlTransaction? tx, string tipo, CancellationToken ct)
    {
        var maquila = tipo == PlanDiarioDestinosTipoPlan.Maquila;
        var instalada = await cn.ExecuteScalarAsync<int>(Cmd("""
            SELECT CASE
                WHEN OBJECT_ID(N'dbo.PlanDiarioDestinosPublicacion', N'U') IS NULL THEN 0
                WHEN @Maquila=1 AND OBJECT_ID(N'dbo.CK_PlanDiarioDestinosPublicacion_MaquilaRevision', N'C') IS NULL THEN 0
                ELSE 1 END;
            """, new { Maquila = maquila }, tx, ct));
        if (instalada == 0)
            throw new PlanDiarioDestinosPublicacionNoInstaladaException(maquila
                ? "Aplica PlanDiarioDestinos-Maquila.sql para habilitar las publicaciones de Maquila."
                : "Aplica PlanDiarioDestinos-Publicacion.sql para habilitar las publicaciones diarias.");
    }

    private async Task<PlanDiarioDestinosVistaPrevia> PrepararAsync(SqlConnection cn, SqlTransaction tx,
        DateOnly fecha, string tipo, CancellationToken ct)
    {
        await VerificarInstalacionAsync(cn, tx, tipo, ct);
        var maquila = tipo == PlanDiarioDestinosTipoPlan.Maquila;
        // NOV y VG mantienen el orden de bloqueo del guardado del Plan Diario.
        if (!maquila) await PlaneadorPlanDiarioCatalogoService.BloquearAsync(cn, tx, false, ct);
        var destinos = await catalogo.LeerCatalogoAsync(cn, tx, ct, incluirRegistros: !maquila);
        if (!destinos.AlmacenesInstalados)
            throw new PlanDiarioDestinosPublicacionNoInstaladaException("Habilita los almacenes en Destino por SKU antes de publicar.");

        var origen = maquila ? [] : await LeerOrigenPlanAsync(cn, tx, fecha, tipo, ct);
        var agregados = await PlaneadorDestinosAgregadosJsonService.LeerActivosAsync(cn, tx, maquila, ct);
        var (contenido, pendientes) = PlanDiarioDestinosCalculo.Preparar(
            fecha.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), tipo, origen, destinos, agregados);
        var huella = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(contenido, JsonWeb)));
        var args = new { Fecha = fecha.ToDateTime(TimeOnly.MinValue), TipoPlan = tipo };
        // El bloqueo por fecha también cubre la primera publicación de Maquila, que no tiene cabecera de Plan Diario.
        var actual = await cn.QuerySingleOrDefaultAsync<RevisionActual>(Cmd("""
            SELECT TOP (1) Revision, Huella, PublicadoEnUtc
            FROM dbo.PlanDiarioDestinosPublicacion WITH (UPDLOCK,HOLDLOCK)
            WHERE Fecha=@Fecha AND TipoPlan=@TipoPlan
            ORDER BY Revision DESC;
            """, args, tx, ct));
        return new(contenido, pendientes, huella, actual?.Revision ?? 0, actual?.PublicadoEnUtc, actual?.Huella == huella,
            maquila ? 0 : agregados.Sum(a => a.Kilos));
    }

    private async Task<PlanDiarioDestinoOrigen[]> LeerOrigenPlanAsync(SqlConnection cn, SqlTransaction tx,
        DateOnly fecha, string tipo, CancellationToken ct)
    {
        var args = new { Fecha = fecha.ToDateTime(TimeOnly.MinValue), TipoPlan = tipo };
        var planes = (await cn.QueryAsync<int>(Cmd("""
            SELECT TOP (2) PlaneacionId
            FROM dbo.PlaneacionProduccion WITH (UPDLOCK,HOLDLOCK)
            WHERE FechaPlan=@Fecha AND TipoPlan=@TipoPlan
            ORDER BY PlaneacionId;
            """, args, tx, ct))).ToList();
        if (planes.Count == 0) throw new KeyNotFoundException("Guarda el Plan Diario de esta fecha y tipo antes de publicar sus destinos.");
        if (planes.Count > 1)
            throw new PlanDiarioCatalogoConflictoException("Hay más de un Plan Diario guardado para esta fecha y tipo. Revisa los planes antes de publicar.");

        var pesos = (await cn.QueryAsync<PlanDiarioDestinoPesoGuardado>(Cmd("""
            SELECT conversion.Sku, articulo.Master,
                   CONVERT(decimal(28,6), pd.KgLote) KilosAntes,
                   CONVERT(decimal(28,6), pd.KgInyeccion) KilosDespues,
                   CONVERT(int, pd.PorcentajeInyeccion) PorcentajeInyeccion
            FROM dbo.PlanDiario pd
            CROSS APPLY (VALUES (COALESCE(NULLIF(LTRIM(RTRIM(pd.ProductoCodigoConvertido)), N''),
                                          LTRIM(RTRIM(pd.ProductoCodigo)), N''))) conversion(Sku)
            OUTER APPLY (SELECT MAX(NULLIF(LTRIM(RTRIM(a.U_MASTER)), N'')) Master
                         FROM dbo.ArticuloSap a WHERE a.ProductoCodigo=conversion.Sku) articulo
            WHERE pd.PlaneacionId=@PlanId;
            """, new { PlanId = planes[0] }, tx, ct))).ToList();
        if (pesos.Count == 0) throw new KeyNotFoundException("Guarda los productos y kilos del Plan Diario antes de publicar sus destinos.");
        var recetas = await AccesoCatalogosPlanDiario.ObtenerPorcentajesInyeccionAsync(
            configuration["ConnectionStringsVentas:CadenaSQLTIF"] ?? "",
            pesos.Where(PlanDiarioDestinosCalculo.NecesitaReceta).Select(p => p.Sku), ct);
        return pesos.Select(p => PlanDiarioDestinosCalculo.ResolverInyeccion(p, recetas)).ToArray();
    }

    public async Task<PlanDiarioDestinosVistaPrevia> VistaPreviaAsync(DateOnly fecha, string tipo, CancellationToken ct)
    {
        await using var cn = await catalogo.AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        var previa = await PrepararAsync(cn, tx, fecha, tipo, ct);
        await tx.CommitAsync(ct);
        return previa;
    }

    public async Task<PlanDiarioDestinosResultado> PublicarAsync(PlanDiarioDestinosPublicar input, string usuario, CancellationToken ct)
    {
        var (fecha, tipo) = ValidarDia(input.Fecha, input.TipoPlan);
        usuario = usuario.Trim();
        if (usuario.Length is < 1 or > 80) throw new ArgumentException("Se requiere un usuario de sesión válido.");
        if (input.RevisionVigente < 0 || input.Huella is not { Length: 64 } || !input.Huella.All(Uri.IsHexDigit))
            throw new ArgumentException("Genera una vista previa antes de publicar.");

        await using var cn = await catalogo.AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        var previa = await PrepararAsync(cn, tx, fecha, tipo, ct);
        if (!string.Equals(previa.Huella, input.Huella, StringComparison.OrdinalIgnoreCase))
            throw new PlanDiarioCatalogoConflictoException("El plan, sus destinos o los agregados cambiaron. Vuelve a consultar la vista previa.");
        if (previa.Pendientes.Count != 0)
            throw new PlanDiarioCatalogoValidacionException("Resuelve los pendientes de la vista previa antes de publicar.");
        if (previa.CoincideConPublicacion)
        {
            await tx.CommitAsync(ct);
            return new(previa.RevisionVigente, true);
        }
        if (previa.RevisionVigente != input.RevisionVigente || previa.PublicadoEnUtc != input.PublicadoEnUtc)
            throw new PlanDiarioCatalogoConflictoException("Hay una publicación más reciente. Consulta la vista previa antes de publicar de nuevo.");

        var existe = previa.RevisionVigente > 0;
        var revision = existe ? previa.RevisionVigente : 1;
        var publicado = new PlanDiarioDestinosPublicacion(1, previa.Contenido.Fecha, tipo, revision, DateTimeOffset.UtcNow,
            previa.Contenido.TotalKilos, previa.Contenido.Destinos);
        var filas = await cn.ExecuteAsync(Cmd(existe ? """
            UPDATE dbo.PlanDiarioDestinosPublicacion
            SET PublicadoEnUtc=@PublicadoEnUtc,PublicadoPor=@Usuario,Huella=@Huella,DatosJson=@DatosJson
            WHERE Fecha=@Fecha AND TipoPlan=@TipoPlan AND Revision=@Revision AND PublicadoEnUtc=@PublicadoAnteriorEnUtc;
            """ : """
            INSERT dbo.PlanDiarioDestinosPublicacion(Fecha,TipoPlan,Revision,PublicadoEnUtc,PublicadoPor,Huella,DatosJson)
            VALUES(@Fecha,@TipoPlan,@Revision,@PublicadoEnUtc,@Usuario,@Huella,@DatosJson);
            """, new
        {
            Fecha = fecha.ToDateTime(TimeOnly.MinValue), TipoPlan = tipo, Revision = revision,
            publicado.PublicadoEnUtc, PublicadoAnteriorEnUtc = previa.PublicadoEnUtc,
            Usuario = usuario, previa.Huella, DatosJson = JsonSerializer.Serialize(publicado, JsonWeb)
        }, tx, ct));
        if (filas != 1)
            throw new PlanDiarioCatalogoConflictoException("La publicación cambió durante el guardado. Vuelve a consultar la vista previa.");
        await tx.CommitAsync(ct);
        return new(revision, false);
    }

    public async Task<string?> ConsultarAsync(DateOnly fecha, string tipo, int? revision, CancellationToken ct)
    {
        if (revision <= 0) throw new ArgumentException("Indica una revisión mayor a cero.");
        await using var cn = await catalogo.AbrirAsync(ct);
        await VerificarInstalacionAsync(cn, null, tipo, ct);
        return await cn.QuerySingleOrDefaultAsync<string>(Cmd("""
            SELECT TOP (1) DatosJson FROM dbo.PlanDiarioDestinosPublicacion
            WHERE Fecha=@Fecha AND TipoPlan=@TipoPlan AND (@Revision IS NULL OR Revision=@Revision)
            ORDER BY Revision DESC;
            """, new { Fecha = fecha.ToDateTime(TimeOnly.MinValue), TipoPlan = tipo, Revision = revision }, null, ct));
    }
}
