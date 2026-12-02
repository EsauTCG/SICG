// Compatible con .NET 8 / Microsoft.Data.SqlClient. Incorporar en proyecto Plataforma_CG.
// Sin integración SAP-empresa concreta: resolver ICPCompanySapReader con endpoint separado CARNES_G / 3G.
using System;
using System.Collections.Generic;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Plataforma_CG.Services;

public interface ICPCompanySapReader
{
    // Implementar sobre ISapServiceLayerClient.GetAsync para SAP SQLQueries('<code>')/List.
    // Seguir __next/@odata.nextLink. Si falla una página, lanzar excepción (no retorno parcial).
    Task<IReadOnlyList<JsonElement>> ReadAllAsync(string empresaSap, string sqlCode, CancellationToken ct);
}

public sealed class CpSapCatalogService
{
    private readonly string _cs;
    private readonly ICPCompanySapReader _sap;
    public CpSapCatalogService(string connectionStringSigo, ICPCompanySapReader sap)
    { _cs = connectionStringSigo; _sap = sap; }

    private static (string code,string tipo) Tipo(string tipo) => tipo?.ToUpperInvariant() switch
    {
        "UBICACION" => ("CG_CP_UBICACIONES", "UBICACION"),
        "TRANSPORTE" => ("CG_CP_TRANSPORTES", "TRANSPORTE"),
        "FIGURA" => ("CG_CP_FIGURAS", "FIGURA"),
        _ => throw new ArgumentException("Tipo inválido")
    };
    private static string Empresa(string empresa) => empresa?.ToUpperInvariant() switch
    {
        "CARNES_G" => "CARNES_G", "3G" => "3G",
        _ => throw new ArgumentException("Empresa SAP inválida")
    };
    private static string Prop(JsonElement item,string key)
    {
        if(!item.TryGetProperty(key,out var v) || v.ValueKind == JsonValueKind.Null) return "";
        return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : v.ToString();
    }

    public async Task<(int leidos,int nuevos,int actualizados)> SincronizarAsync(
        string empresaSap,string tipo,CancellationToken ct=default)
    {
        empresaSap=Empresa(empresaSap);var meta=Tipo(tipo);
        // SAP se consulta PRIMERO: nunca tocar caché ante paginación fallida.
        var source=await _sap.ReadAllAsync(empresaSap,meta.code,ct);
        var keys=new HashSet<string>(StringComparer.Ordinal);
        var rows=new List<(string key,string name,string search,string json,byte[] hash)>();
        foreach(var value in source)
        {
            if(!int.TryParse(Prop(value,"DocEntry"),out int doc) ||
               !int.TryParse(Prop(value,"LineId"),out int line))
                throw new InvalidOperationException("Falta DocEntry / LineId en SAP");
            var key=$"{doc}:{line}";
            if(!keys.Add(key)) throw new InvalidOperationException("Clave duplicada SAP: "+key);
            var name=meta.tipo=="TRANSPORTE" ? Prop(value,"Placas") : Prop(value,"Nombre");
            var search=string.Join(" ",name,Prop(value,"RFC"),Prop(value,"Licencia"),
                Prop(value,"Placas"),Prop(value,"CodigoPostal"));
            var json=value.GetRawText();
            rows.Add((key,name,search,json,SHA256.HashData(Encoding.UTF8.GetBytes(json))));
        }
        await using var cn=new SqlConnection(_cs);await cn.OpenAsync(ct);
        await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        int nuevos=0,cambios=0;
        try
        {
            await using(var lockCmd=new SqlCommand(@"
DECLARE @r INT;
EXEC @r=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',
 @LockOwner='Transaction',@LockTimeout=15000;
IF @r<0 THROW 52010,'Otra sincronizacion del catalogo esta ejecutandose',1;",cn,tx))
            {
                lockCmd.Parameters.AddWithValue("@resource","CP_SAP:"+empresaSap+":"+meta.tipo);
                await lockCmd.ExecuteNonQueryAsync(ct);
            }
            foreach(var x in rows)
            {
                await using var cmd=new SqlCommand(@"
UPDATE dbo.CP_SapCatalogo WITH (UPDLOCK,HOLDLOCK)
SET Nombre=@name,Busqueda=@search,DatosJson=@json,HashDatos=@hash,
 Activo=1,UltimaSincronizacion=SYSDATETIME()
WHERE EmpresaSap=@empresa AND Tipo=@tipo AND CodigoOrigen=@code
 AND (HashDatos<>@hash OR Activo=0);
DECLARE @changed INT=@@ROWCOUNT;
IF @changed=0 AND NOT EXISTS
 (SELECT 1 FROM dbo.CP_SapCatalogo WITH (UPDLOCK,HOLDLOCK)
  WHERE EmpresaSap=@empresa AND Tipo=@tipo AND CodigoOrigen=@code)
BEGIN
 INSERT dbo.CP_SapCatalogo(EmpresaSap,Tipo,CodigoOrigen,Nombre,Busqueda,DatosJson,HashDatos)
 VALUES(@empresa,@tipo,@code,@name,@search,@json,@hash);
 SELECT 1 AS Nuevos,0 AS Cambios;
END
ELSE SELECT 0 AS Nuevos,@changed AS Cambios;",cn,tx);
                cmd.Parameters.Add("@empresa",SqlDbType.VarChar,20).Value=empresaSap;
                cmd.Parameters.Add("@tipo",SqlDbType.VarChar,20).Value=meta.tipo;
                cmd.Parameters.Add("@code",SqlDbType.VarChar,100).Value=x.key;
                cmd.Parameters.Add("@name",SqlDbType.NVarChar,300).Value=x.name;
                cmd.Parameters.Add("@search",SqlDbType.NVarChar,500).Value=x.search;
                cmd.Parameters.Add("@json",SqlDbType.NVarChar,-1).Value=x.json;
                cmd.Parameters.Add("@hash",SqlDbType.VarBinary,32).Value=x.hash;
                await using var rd=await cmd.ExecuteReaderAsync(ct);
                if(!await rd.ReadAsync(ct)) throw new InvalidOperationException("Falta resultado de upsert");
                nuevos+=rd.GetInt32(0); cambios+=rd.GetInt32(1);
            }
            await using(var log=new SqlCommand(@"
INSERT dbo.CP_SapSyncLog(EmpresaSap,Tipo,Estado,Leidos,Nuevos,Actualizados,Mensaje)
VALUES(@e,@t,'OK',@l,@n,@u,'Extraccion completa. Bajas no aplicadas automaticamente.');",cn,tx))
            {
                log.Parameters.AddWithValue("@e",empresaSap);log.Parameters.AddWithValue("@t",meta.tipo);
                log.Parameters.AddWithValue("@l",rows.Count);log.Parameters.AddWithValue("@n",nuevos);
                log.Parameters.AddWithValue("@u",cambios);await log.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return(rows.Count,nuevos,cambios);
        }
        catch { await tx.RollbackAsync(CancellationToken.None);throw; }
    }

    // Busqueda paginada en la cache local SIGO, sin llamadas a SAP desde la pantalla.
    // Devuelve el mismo JSON array que utilizaba el formulario original.
    public async Task<string> BuscarJsonAsync(
        string empresaSap, string tipo, string texto = "",
        CancellationToken ct = default, int pagina = 1, int tamanoPagina = 50,
        string ubicacion = "")
    {
        empresaSap = Empresa(empresaSap);
        var m = Tipo(tipo);
        pagina = Math.Max(1, pagina);
        tamanoPagina = Math.Clamp(tamanoPagina, 1, 100);
        var offsetLong = ((long)pagina - 1) * tamanoPagina;
        if (offsetLong > int.MaxValue)
            throw new ArgumentException("Pagina fuera de rango.");
        var filtro = (ubicacion ?? "").Trim().ToLowerInvariant();
        if (filtro != "" && filtro != "origen" && filtro != "destino")
            throw new ArgumentException("Filtro de ubicacion invalido.");
        if (m.tipo != "UBICACION" && filtro != "")
            throw new ArgumentException("Filtro de ubicacion incompatible.");
        var q = (texto ?? "").Trim();
        if (q.Length > 150) throw new ArgumentException("Busqueda demasiado larga.");

        await using var cn = new SqlConnection(_cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(@"
SELECT CodigoOrigen AS codigo, Nombre AS nombre, DatosJson AS datosJson
FROM dbo.CP_SapCatalogo
WHERE EmpresaSap = @e AND Tipo = @t AND Activo = 1
  AND (@s = N'' OR Busqueda LIKE N'%' + @s + N'%')
  AND (@u = '' OR LOWER(ISNULL(JSON_VALUE(DatosJson, '$.TipoUbicacion'), '')) = @u)
ORDER BY Nombre, CodigoOrigen
OFFSET @off ROWS FETCH NEXT @lim ROWS ONLY
FOR JSON PATH;", cn);
        cmd.Parameters.Add("@e", SqlDbType.VarChar, 20).Value = empresaSap;
        cmd.Parameters.Add("@t", SqlDbType.VarChar, 20).Value = m.tipo;
        cmd.Parameters.Add("@s", SqlDbType.NVarChar, 150).Value = q;
        cmd.Parameters.Add("@u", SqlDbType.VarChar, 10).Value = filtro;
        cmd.Parameters.Add("@off", SqlDbType.Int).Value = (int)offsetLong;
        cmd.Parameters.Add("@lim", SqlDbType.Int).Value = tamanoPagina;
        var b = new StringBuilder();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) b.Append(r.GetString(0));
        return b.Length > 0 ? b.ToString() : "[]";
    }
}
