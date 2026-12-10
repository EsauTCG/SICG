using Dapper;
using Microsoft.Data.SqlClient;
using Plataforma_CG.Models;
using Plataforma_CG.Models.Operaciones.Planeacion.Catalogos;
using System.Text.Json;

namespace Plataforma_CG.Services;

/// <summary>Catálogo único de destinos para las descargas NOV y VG. No modifica los planes diarios.</summary>
public sealed class PlaneadorPlanDiarioDestinosService(IConfiguration configuration)
{
    // Convertir rowversion primero a binary para que SQL Server aplique el formato hexadecimal.
    private const string Columnas = "Id,Sku,Nombre,Master,SeMandaP1,SeCongelaEn,ProduccionKgSemana,VentaKgSemana,Valor,Activo,CONVERT(varchar(16),CONVERT(binary(8),[Version]),2) AS [Version],Usuario,Fecha";
    private const string ColumnasAlmacenes = Columnas + ",AlmacenesPorDestinoJson";
    private const string SkuMapa = PlanDiarioDestinosConfiguracion.SkuConfiguracion;
    private static CommandDefinition Cmd(string sql, object? args, SqlTransaction tx, CancellationToken ct)
        => new(sql, args, tx, commandTimeout: 30, cancellationToken: ct);

    internal async Task<SqlConnection> AbrirAsync(CancellationToken ct)
    {
        var cs = configuration.GetConnectionString("CadenaSQLSIGO");
        PlaneadorParticipacionService.ValidarDestino(cs);
        var cn = new SqlConnection(new SqlConnectionStringBuilder(cs) { ConnectTimeout = 10, ApplicationName = "SIGO Planeador - Destinos" }.ConnectionString);
        try { await cn.OpenAsync(ct); return cn; }
        catch { await cn.DisposeAsync(); throw; }
    }

    private static async Task<bool> InstaladaAsync(SqlConnection cn, SqlTransaction tx, CancellationToken ct)
    {
        var tablas = await cn.ExecuteScalarAsync<int>(Cmd("""
            SELECT CASE WHEN OBJECT_ID(N'dbo.PlanDiarioDestino',N'U') IS NULL THEN 0 ELSE 1 END
                 + CASE WHEN OBJECT_ID(N'dbo.PlanDiarioDestinoHistorial',N'U') IS NULL THEN 0 ELSE 1 END;
            """, null, tx, ct));
        if (tablas == 1) throw new InvalidOperationException("La instalación del catálogo de destinos está incompleta.");
        return tablas == 2;
    }

    private static async Task BloquearAsync(SqlConnection cn, SqlTransaction tx, bool exclusivo, CancellationToken ct)
    {
        var resultado = await cn.ExecuteScalarAsync<int>(Cmd("""
            DECLARE @r int;
            EXEC @r=sys.sp_getapplock @Resource=N'Planeador.PlanDiario.Destinos',@LockMode=@Modo,@LockOwner='Transaction',@LockTimeout=10000;
            SELECT @r;
            """, new { Modo = exclusivo ? "Exclusive" : "Shared" }, tx, ct));
        if (resultado < 0) throw new PlanDiarioCatalogoConflictoException("Se está actualizando el catálogo de destinos. Intenta nuevamente.");
    }

    private List<WarehouseOption> AlmacenesConfigurados() => configuration.GetSection("Warehouses").GetChildren()
        .Select(w => new WarehouseOption { Id = w["Id"]?.Trim().ToUpperInvariant() ?? "", Name = w["Name"]?.Trim() ?? "" })
        .Where(w => w.Id.Length > 0 && w.Name.Length > 0)
        .DistinctBy(w => w.Id, StringComparer.OrdinalIgnoreCase)
        .OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    private static async Task<bool> AlmacenesInstaladosAsync(SqlConnection cn, SqlTransaction tx, CancellationToken ct)
        => await cn.ExecuteScalarAsync<int>(Cmd("""
            SELECT CASE WHEN COL_LENGTH(N'dbo.PlanDiarioDestino', N'AlmacenesPorDestinoJson') IS NOT NULL
                AND COL_LENGTH(N'dbo.PlanDiarioDestino', N'EsConfiguracion') IS NOT NULL THEN 1 ELSE 0 END;
            """, null, tx, ct)) == 1;

    private static PlanDiarioDestino Hidratar(PlanDiarioDestino r) => r.AlmacenesPorDestinoJson is null ? r : r with
    {
        Congelamientos = LeerLugares(r.AlmacenesPorDestinoJson)
    };

    private static List<PlanDiarioCongelamiento> LeerLugares(string json)
        => JsonSerializer.Deserialize<List<PlanDiarioCongelamiento>>(json)
            ?? throw new InvalidOperationException("No se pudieron leer los lugares y almacenes guardados.");

    private static async Task<PlanDiarioMapaAlmacenes> LeerMapaAsync(SqlConnection cn, SqlTransaction tx, bool instalada, IEnumerable<string> ids, CancellationToken ct)
    {
        if (instalada)
        {
            var fila = await cn.QuerySingleOrDefaultAsync<PlanDiarioDestino>(Cmd(
                $"SELECT {ColumnasAlmacenes} FROM dbo.PlanDiarioDestino WHERE EsConfiguracion=1;", null, tx, ct));
            if (fila is not null)
                return PlanDiarioDestinosConfiguracion.CompletarMapa(new(fila.Version, LeerLugares(fila.AlmacenesPorDestinoJson!)), ids);
        }
        return PlanDiarioDestinosConfiguracion.MapaInicial(ids);
    }

    public async Task<PlanDiarioDestinosCatalogo> ListarAsync(CancellationToken ct)
    {
        await using var cn = await AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        var catalogo = await LeerCatalogoAsync(cn, tx, ct);
        await tx.CommitAsync(ct);
        return catalogo;
    }

    internal async Task<PlanDiarioDestinosCatalogo> LeerCatalogoAsync(SqlConnection cn, SqlTransaction tx, CancellationToken ct, bool incluirRegistros = true)
    {
        await BloquearAsync(cn, tx, false, ct);
        var instalada = await InstaladaAsync(cn, tx, ct);
        var almacenesInstalados = instalada && await AlmacenesInstaladosAsync(cn, tx, ct);
        var almacenes = AlmacenesConfigurados();
        var mapa = await LeerMapaAsync(cn, tx, almacenesInstalados, almacenes.Select(w => w.Id), ct);
        var consulta = almacenesInstalados
            ? $"SELECT {ColumnasAlmacenes} FROM dbo.PlanDiarioDestino WHERE EsConfiguracion=0 ORDER BY Id;"
            : $"SELECT {Columnas} FROM dbo.PlanDiarioDestino ORDER BY Id;";
        var registros = !incluirRegistros ? [] : instalada
            ? (await cn.QueryAsync<PlanDiarioDestino>(Cmd(consulta, null, tx, ct))).Select(Hidratar).ToList()
            : PlanDiarioDestinosConfiguracion.Iniciales();
        return new(registros, instalada, almacenesInstalados, almacenes, mapa);
    }

    public async Task GuardarMapaAsync(PlanDiarioMapaAlmacenes input, string usuario, CancellationToken ct)
    {
        usuario = ValidarUsuario(usuario);
        var ids = AlmacenesConfigurados().Select(w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mapa = PlanDiarioDestinosConfiguracion.ValidarMapa(input, ids);
        await using var cn = await AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        await BloquearAsync(cn, tx, true, ct);
        await VerificarEsquemaAsync(cn, tx, ct);
        var anterior = await LeerMapaAsync(cn, tx, true, ids, ct);
        if (anterior.Version != mapa.Version)
            throw new PlanDiarioCatalogoConflictoException("Los almacenes cambiaron. Cierra esta ventana, pulsa Actualizar en Destino por SKU y vuelve a abrir Almacenes por lugar.");
        var args = new { Sku = SkuMapa, Usuario = usuario, Datos = JsonSerializer.Serialize(mapa.Lugares) };
        var id = await cn.ExecuteScalarAsync<long>(Cmd("""
            IF EXISTS (SELECT 1 FROM dbo.PlanDiarioDestino WHERE EsConfiguracion=1)
                UPDATE dbo.PlanDiarioDestino SET AlmacenesPorDestinoJson=@Datos,Usuario=@Usuario,Fecha=SYSDATETIME()
                OUTPUT INSERTED.Id WHERE EsConfiguracion=1;
            ELSE
                INSERT dbo.PlanDiarioDestino(Sku,Nombre,Master,SeMandaP1,SeCongelaEn,Valor,Activo,Usuario,EsConfiguracion,AlmacenesPorDestinoJson)
                OUTPUT INSERTED.Id VALUES(@Sku,N'Mapa de almacenes',N'',N'No',N'Ráfaga TIF',0,0,@Usuario,1,@Datos);
            """, args, tx, ct));
        await RegistrarAsync(cn, tx, id, SkuMapa, "Mapa de almacenes", usuario,
            JsonSerializer.Serialize(anterior.Lugares), args.Datos, ct);
        await tx.CommitAsync(ct);
    }

    private static string ValidarUsuario(string usuario)
    {
        usuario = usuario.Trim();
        if (usuario.Length is < 1 or > 80) throw new ArgumentException("Se requiere un usuario de sesión válido.");
        return usuario;
    }

    private static async Task VerificarEsquemaAsync(SqlConnection cn, SqlTransaction tx, CancellationToken ct)
    {
        if (!await InstaladaAsync(cn, tx, ct))
            throw new ArgumentException("Instala primero PlanDiarioDestinos-Instalacion.sql.");
        if (!await AlmacenesInstaladosAsync(cn, tx, ct))
            throw new ArgumentException("Aplica PlanDiarioDestinos-Almacenes.sql para habilitar la edición.");
    }

    public async Task GuardarAsync(PlanDiarioDestino input, string usuario, CancellationToken ct)
    {
        usuario = ValidarUsuario(usuario);
        var r = PlanDiarioDestinosConfiguracion.Normalizar(input);
        var ids = AlmacenesConfigurados().Select(w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await using var cn = await AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        await BloquearAsync(cn, tx, true, ct);
        await VerificarEsquemaAsync(cn, tx, ct);
        var mapa = await LeerMapaAsync(cn, tx, true, ids, ct);
        var antes = r.Id == 0 ? null : await cn.QuerySingleOrDefaultAsync<PlanDiarioDestino>(Cmd(
            $"SELECT {ColumnasAlmacenes} FROM dbo.PlanDiarioDestino WHERE Id=@Id AND EsConfiguracion=0;", new { r.Id }, tx, ct));
        if (r.Id > 0 && (antes is null || antes.Version != r.Version))
            throw new PlanDiarioCatalogoConflictoException($"El SKU {r.Sku} cambió desde que lo abriste. Cierra esta ventana, pulsa Actualizar en Destino por SKU y vuelve a editarlo.");
        if (antes?.AlmacenesPorDestinoJson is not null && r.Congelamientos is null)
            throw new PlanDiarioCatalogoConflictoException("Vuelve a abrir el SKU para editar todos sus lugares y almacenes.");
        r = PlanDiarioDestinosConfiguracion.ValidarAlmacenes(r, mapa, ids, antes is null ? null : Hidratar(antes));
        if (await cn.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM dbo.PlanDiarioDestino WHERE Sku=@Sku AND Id<>@Id;", new { r.Sku, r.Id }, tx, ct)) > 0)
            throw new ArgumentException("Este SKU ya tiene un destino. Edita o reactiva su registro existente.");
        var args = new { r.Id, r.Sku, r.Nombre, r.Master, r.SeMandaP1, r.SeCongelaEn, r.ProduccionKgSemana, r.VentaKgSemana, r.Valor, r.Activo,
            VersionBinaria = Convert.FromHexString(r.Version),
            Usuario = usuario, Datos = JsonSerializer.Serialize(r.Congelamientos) };
        var id = r.Id;
        if (id == 0)
            id = await cn.ExecuteScalarAsync<long>(Cmd("""
                INSERT dbo.PlanDiarioDestino(Sku,Nombre,Master,SeMandaP1,SeCongelaEn,ProduccionKgSemana,VentaKgSemana,Valor,Activo,Usuario,AlmacenesPorDestinoJson)
                OUTPUT INSERTED.Id VALUES(@Sku,@Nombre,@Master,@SeMandaP1,@SeCongelaEn,@ProduccionKgSemana,@VentaKgSemana,@Valor,@Activo,@Usuario,@Datos);
                """, args, tx, ct));
        else
        {
            var actualizadas = await cn.ExecuteAsync(Cmd("""
                UPDATE dbo.PlanDiarioDestino SET Sku=@Sku,Nombre=@Nombre,Master=@Master,SeMandaP1=@SeMandaP1,SeCongelaEn=@SeCongelaEn,
                    ProduccionKgSemana=@ProduccionKgSemana,VentaKgSemana=@VentaKgSemana,Valor=@Valor,Activo=@Activo,Usuario=@Usuario,Fecha=SYSDATETIME(),
                    AlmacenesPorDestinoJson=@Datos
                WHERE Id=@Id AND EsConfiguracion=0 AND [Version]=@VersionBinaria;
                """, args, tx, ct));
            if (actualizadas != 1)
                throw new PlanDiarioCatalogoConflictoException($"El SKU {r.Sku} cambió desde que lo abriste. Cierra esta ventana, pulsa Actualizar en Destino por SKU y vuelve a editarlo.");
        }
        var despues = await cn.QuerySingleAsync<PlanDiarioDestino>(Cmd($"SELECT {ColumnasAlmacenes} FROM dbo.PlanDiarioDestino WHERE Id=@Id;", new { Id = id }, tx, ct));
        var accion = antes is null ? "Alta" : antes.Activo && !r.Activo ? "Desactivación" : !antes.Activo && r.Activo ? "Reactivación" : "Edición";
        await RegistrarAsync(cn, tx, id, r.Sku, accion, usuario,
            antes is null ? null : JsonSerializer.Serialize(Hidratar(antes)), JsonSerializer.Serialize(Hidratar(despues)), ct);
        await tx.CommitAsync(ct);
    }

    private static Task RegistrarAsync(SqlConnection cn, SqlTransaction tx, long id, string sku,
        string accion, string usuario, string? antes, string despues, CancellationToken ct)
        => cn.ExecuteAsync(Cmd("""
            INSERT dbo.PlanDiarioDestinoHistorial(DestinoId,Sku,Accion,Usuario,DatosAntes,DatosDespues)
            VALUES(@Id,@Sku,@Accion,@Usuario,@Antes,@Despues);
            """, new { Id = id, Sku = sku, Accion = accion, Usuario = usuario, Antes = antes, Despues = despues }, tx, ct));

    public async Task<IReadOnlyList<PlanDiarioDestinoCambio>> HistorialAsync(int pagina, CancellationToken ct)
    {
        await using var cn = await AbrirAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        if (!await InstaladaAsync(cn, tx, ct)) return [];
        var datos = (await cn.QueryAsync<PlanDiarioDestinoCambio>(Cmd("""
            SELECT Id,DestinoId,Sku,Accion,Usuario,Fecha,DatosAntes,DatosDespues FROM dbo.PlanDiarioDestinoHistorial
            ORDER BY Id DESC OFFSET @Offset ROWS FETCH NEXT 25 ROWS ONLY;
            """, new { Offset = (Math.Clamp(pagina, 1, 100000) - 1) * 25 }, tx, ct))).ToList();
        await tx.CommitAsync(ct);
        return datos;
    }
}
