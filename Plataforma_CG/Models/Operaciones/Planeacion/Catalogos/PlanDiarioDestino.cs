namespace Plataforma_CG.Models.Operaciones.Planeacion.Catalogos;

public sealed record PlanDiarioDestino
{
    public long Id { get; init; }
    public string Sku { get; init; } = "";
    public string Nombre { get; init; } = "";
    public string Master { get; init; } = "";
    public string SeMandaP1 { get; init; } = "No";
    public string SeCongelaEn { get; init; } = "Ráfaga TIF";
    public IReadOnlyList<PlanDiarioCongelamiento>? Congelamientos { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AlmacenesPorDestinoJson { get; init; }
    public decimal? ProduccionKgSemana { get; init; }
    public decimal? VentaKgSemana { get; init; }
    public decimal Valor { get; init; } = 1;
    public bool Activo { get; init; } = true;
    public string Version { get; init; } = "";
    public string? Usuario { get; init; }
    public DateTime? Fecha { get; init; }
}

public sealed record PlanDiarioCongelamiento
{
    public string Lugar { get; init; } = "";
    public decimal? Valor { get; init; }
    public IReadOnlyList<string> AlmacenIds { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? UsarAlmacenesDelLugar { get; init; }
}

public sealed record PlanDiarioMapaAlmacenes(string Version, IReadOnlyList<PlanDiarioCongelamiento> Lugares);

public sealed record PlanDiarioDestinosCatalogo(
    IReadOnlyList<PlanDiarioDestino> Registros, bool Instalada, bool AlmacenesInstalados,
    IReadOnlyList<Plataforma_CG.Models.WarehouseOption> Almacenes, PlanDiarioMapaAlmacenes Mapa);

public sealed class PlanDiarioDestinoCambio
{
    public long Id { get; init; }
    public long DestinoId { get; init; }
    public string Sku { get; init; } = "";
    public string Accion { get; init; } = "";
    public string Usuario { get; init; } = "";
    public DateTime Fecha { get; init; }
    public string? DatosAntes { get; init; }
    public string DatosDespues { get; init; } = "";
}
