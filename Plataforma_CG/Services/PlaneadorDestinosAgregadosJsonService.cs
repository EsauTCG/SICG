using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Plataforma_CG.Models.Operaciones.Planeacion.Catalogos;
using Plataforma_CG.Models.Operaciones.Planeacion.Diaria;

namespace Plataforma_CG.Services;

public sealed class PlaneadorDestinosAgregadosJsonService(PlaneadorPlanDiarioDestinosService catalogo)
{
    private const string Instalacion = "Aplica PlanDiarioDestinos-AgregadosJson.sql para habilitar Agregados JSON.";
    private const string InstalacionMaquila = "Aplica PlanDiarioDestinos-Maquila.sql para habilitar el catálogo de Maquila.";

    private static string TablaCatalogo(bool maquila)
        => maquila ? "dbo.PlanDiarioDestinoMaquila" : "dbo.PlanDiarioDestinoAgregadoJson";

    private static string MensajeInstalacion(bool maquila) => maquila ? InstalacionMaquila : Instalacion;

    private static CommandDefinition Cmd(string sql, object? args, SqlTransaction tx, CancellationToken ct)
        => new(sql, args, tx, commandTimeout: 30, cancellationToken: ct);

    private static Task<bool> InstaladaAsync(SqlConnection cn, SqlTransaction tx, bool maquila, CancellationToken ct)
        => cn.ExecuteScalarAsync<bool>(Cmd("""
            SELECT CONVERT(bit, CASE WHEN OBJECT_ID(@Tabla, N'U') IS NULL THEN 0 ELSE 1 END);
            """, new { Tabla = TablaCatalogo(maquila) }, tx, ct));

    private static IReadOnlyList<PlanDiarioCongelamiento> LeerCongelamientos(string json)
        => JsonSerializer.Deserialize<List<PlanDiarioCongelamiento>>(json)
            ?? throw new InvalidOperationException("No se pudieron leer los lugares de congelamiento del agregado.");

    private static async Task<IReadOnlyList<PlanDiarioAgregadoJson>> LeerAsync(
        SqlConnection cn, SqlTransaction tx, bool maquila, bool soloActivos, CancellationToken ct)
    {
        // Conserva la configuración leída hasta que termine la transacción de publicación.
        var registros = await cn.QueryAsync<PlanDiarioAgregadoJson>(Cmd($"""
            SELECT a.Sku, articulo.Nombre, articulo.Master, a.Kilos, a.Activo, a.CongelamientosJson,
                   CONVERT(varchar(16), CONVERT(binary(8), a.[Version]), 2) AS [Version]
            FROM {TablaCatalogo(maquila)} a WITH (HOLDLOCK)
            OUTER APPLY (
                SELECT MAX(NULLIF(LTRIM(RTRIM(s.ProductoNombre)), N'')) Nombre,
                       MAX(NULLIF(LTRIM(RTRIM(s.U_MASTER)), N'')) Master
                FROM dbo.ArticuloSap s WHERE s.ProductoCodigo=a.Sku
            ) articulo
            WHERE @SoloActivos=0 OR a.Activo=1
            ORDER BY a.Sku;
            """, new { SoloActivos = soloActivos }, tx, ct));
        return registros.Select(r => r with { Congelamientos = LeerCongelamientos(r.CongelamientosJson!) }).ToArray();
    }

    internal static async Task<IReadOnlyList<PlanDiarioAgregadoJson>> LeerActivosAsync(
        SqlConnection cn, SqlTransaction tx, bool maquila, CancellationToken ct)
    {
        if (await InstaladaAsync(cn, tx, maquila, ct)) return await LeerAsync(cn, tx, maquila, true, ct);
        if (maquila) throw new PlanDiarioDestinosPublicacionNoInstaladaException(InstalacionMaquila);
        return [];
    }

    public async Task<object> ListarAsync(CancellationToken ct, bool maquila = false)
    {
        await using var cn = await catalogo.AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        if (!await InstaladaAsync(cn, tx, maquila, ct))
            return new { habilitado = false, mensaje = MensajeInstalacion(maquila) };
        var destinos = await catalogo.LeerCatalogoAsync(cn, tx, ct, incluirRegistros: false);
        var registros = await LeerAsync(cn, tx, maquila, false, ct);
        await tx.CommitAsync(ct);
        return new { habilitado = destinos.AlmacenesInstalados, registros, destinos.Almacenes, destinos.Mapa,
            lugares = PlanDiarioDestinosConfiguracion.Destinos,
            mensaje = destinos.AlmacenesInstalados ? "" : "Habilita los almacenes en Destino por SKU para editar los agregados." };
    }

    private static (string Sku, string Version, string Usuario) ValidarClave(string sku, string version, string usuario)
    {
        sku = (sku ?? "").Trim().ToUpperInvariant();
        version = (version ?? "").Trim().ToUpperInvariant();
        usuario = usuario.Trim();
        if (sku.Length is < 1 or > 50 || sku.Any(char.IsControl))
            throw new ArgumentException("Selecciona un SKU válido de ArticuloSAP.");
        if (version.Length != 0 && (version.Length != 16 || !version.All(Uri.IsHexDigit)))
            throw new ArgumentException("Vuelve a cargar los agregados antes de editar el SKU.");
        if (usuario.Length is < 1 or > 80)
            throw new ArgumentException("Se requiere un usuario de sesión válido.");
        return (sku, version, usuario);
    }

    public Task GuardarAsync(PlanDiarioAgregadoJsonGuardar input, string usuario, CancellationToken ct, bool maquila = false)
        => GuardarCapturasAsync([input], usuario, maquila, ct);

    public Task GuardarNuevosAsync(IReadOnlyList<PlanDiarioAgregadoJsonGuardar>? capturas, string usuario, CancellationToken ct, bool maquila = false)
    {
        if (capturas is not { Count: > 0 } || capturas.Any(r => r is null || !string.IsNullOrWhiteSpace(r.Version)))
            throw new ArgumentException("Selecciona los SKU nuevos que quieres agregar.");
        return GuardarCapturasAsync(capturas, usuario, maquila, ct);
    }

    private async Task GuardarCapturasAsync(IReadOnlyList<PlanDiarioAgregadoJsonGuardar> capturas, string usuario, bool maquila, CancellationToken ct)
    {
        var registros = capturas.Select(input => (Input: input, Clave: ValidarClave(input.Sku, input.Version, usuario)))
            .OrderBy(r => r.Clave.Sku, StringComparer.Ordinal).ToArray();
        var duplicado = registros.GroupBy(r => r.Clave.Sku).FirstOrDefault(g => g.Count() > 1);
        if (duplicado is not null)
            throw new ArgumentException($"El SKU {duplicado.Key} está repetido en la selección.");

        await using var cn = await catalogo.AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        if (!await InstaladaAsync(cn, tx, maquila, ct))
            throw new PlanDiarioDestinosPublicacionNoInstaladaException(MensajeInstalacion(maquila));
        var destinos = await catalogo.LeerCatalogoAsync(cn, tx, ct, incluirRegistros: false);
        if (!destinos.AlmacenesInstalados)
            throw new PlanDiarioDestinosPublicacionNoInstaladaException("Habilita los almacenes en Destino por SKU antes de guardar.");

        foreach (var (input, clave) in registros)
            await GuardarCapturaAsync(cn, tx, input, clave, destinos, maquila, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task GuardarCapturaAsync(SqlConnection cn, SqlTransaction tx, PlanDiarioAgregadoJsonGuardar input,
        (string Sku, string Version, string Usuario) clave, PlanDiarioDestinosCatalogo destinos, bool maquila, CancellationToken ct)
    {
        if (input.Kilos is <= 0 or > 999999999999.99m || decimal.Round(input.Kilos, 2) != input.Kilos)
            throw new ArgumentException($"SKU {clave.Sku}: captura kilos mayores a cero con hasta dos decimales.");
        var anterior = await cn.QuerySingleOrDefaultAsync<PlanDiarioAgregadoJson>(Cmd($"""
            SELECT CONVERT(varchar(16), CONVERT(binary(8), [Version]), 2) AS [Version], CongelamientosJson
            FROM {TablaCatalogo(maquila)} WITH (UPDLOCK,HOLDLOCK) WHERE Sku=@Sku;
            """, new { clave.Sku }, tx, ct));
        if ((anterior?.Version ?? "") != clave.Version)
            throw new PlanDiarioCatalogoConflictoException($"El SKU {clave.Sku} ya existe o se modificó. Actualiza la lista de agregados.");

        var master = await cn.ExecuteScalarAsync<string?>(Cmd("""
            SELECT MAX(NULLIF(LTRIM(RTRIM(U_MASTER)), N'')) FROM dbo.ArticuloSap WHERE ProductoCodigo=@Sku;
            """, new { clave.Sku }, tx, ct));
        if (master is null)
            throw new ArgumentException($"El SKU {clave.Sku} debe tener máster en ArticuloSAP.");

        IReadOnlyList<PlanDiarioCongelamiento> lugares;
        try
        {
            lugares = PlanDiarioDestinosCalculo.ValidarAgregado(input.Congelamientos, destinos,
                anterior is null ? [] : LeerCongelamientos(anterior.CongelamientosJson!));
        }
        catch (ArgumentException ex) { throw new ArgumentException($"SKU {clave.Sku}: {ex.Message}", ex); }
        var args = new { clave.Sku, clave.Usuario, input.Kilos, Datos = JsonSerializer.Serialize(lugares) };
        var filas = await cn.ExecuteAsync(Cmd(anterior is null ? $"""
            INSERT {TablaCatalogo(maquila)}(Sku,Kilos,CongelamientosJson,Usuario)
            VALUES(@Sku,@Kilos,@Datos,@Usuario);
            """ : $"""
            UPDATE {TablaCatalogo(maquila)} SET Kilos=@Kilos,CongelamientosJson=@Datos,
                Usuario=@Usuario,ActualizadoEnUtc=SYSUTCDATETIME() WHERE Sku=@Sku;
            """, args, tx, ct));
        if (filas != 1)
            throw new PlanDiarioCatalogoConflictoException($"El SKU {clave.Sku} cambió durante el guardado. Actualiza la lista de agregados.");
    }

    public Task EliminarAsync(PlanDiarioAgregadoJsonEliminar input, string usuario, CancellationToken ct, bool maquila = false)
        => EliminarSeleccionAsync([input], usuario, ct, maquila);

    public async Task EliminarSeleccionAsync(IReadOnlyList<PlanDiarioAgregadoJsonEliminar>? seleccion, string usuario,
        CancellationToken ct, bool maquila = false)
    {
        if (seleccion is not { Count: > 0 } || seleccion.Any(r => r is null))
            throw new ArgumentException("Selecciona los SKU que quieres eliminar.");
        var registros = seleccion.Select(input => ValidarClave(input.Sku, input.Version, usuario)).ToArray();
        if (registros.Any(r => r.Version.Length == 0)) throw new ArgumentException("Actualiza la lista de agregados.");
        var duplicado = registros.GroupBy(r => r.Sku).FirstOrDefault(g => g.Count() > 1);
        if (duplicado is not null)
            throw new ArgumentException($"El SKU {duplicado.Key} está repetido en la selección.");

        await using var cn = await catalogo.AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        if (!await InstaladaAsync(cn, tx, maquila, ct))
            throw new PlanDiarioDestinosPublicacionNoInstaladaException(MensajeInstalacion(maquila));
        var entradas = JsonSerializer.Serialize(registros.Select(r => new { r.Sku, r.Version }));
        var filas = await cn.ExecuteScalarAsync<int>(Cmd($"""
            DELETE a
            FROM {TablaCatalogo(maquila)} a
            INNER JOIN OPENJSON(@Seleccion) WITH (Sku nvarchar(50) '$.Sku', [Version] varchar(16) '$.Version') s
                ON a.Sku=s.Sku AND a.[Version]=CONVERT(binary(8), s.[Version], 2);
            SELECT @@ROWCOUNT;
            """, new { Seleccion = entradas }, tx, ct));
        if (filas != registros.Length)
            throw new PlanDiarioCatalogoConflictoException("Uno o más SKU cambiaron o ya se eliminaron. Actualiza la lista e inténtalo de nuevo.");
        await tx.CommitAsync(ct);
    }
}
