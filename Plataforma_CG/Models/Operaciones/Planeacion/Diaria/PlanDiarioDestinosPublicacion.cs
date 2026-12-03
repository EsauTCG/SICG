using System.Text.Json.Serialization;
using Plataforma_CG.Models.Operaciones.Planeacion.Catalogos;

namespace Plataforma_CG.Models.Operaciones.Planeacion.Diaria;

public static class PlanDiarioDestinosTipoPlan
{
    public const string Maquila = "Maquila";
}

public sealed record PlanDiarioDestinoPesoGuardado(
    string Sku, string? Master, decimal? KilosAntes, decimal? KilosDespues, int? PorcentajeInyeccion);

public sealed record PlanDiarioDestinoOrigen(string Sku, string? Master, decimal? Kilos);

public sealed record PlanDiarioDestinoPublicado(
    string Sku, string Master, string LugarCongelamiento, IReadOnlyList<string> CedisReales,
    decimal ValorDistribucion, decimal Kilos, [property: JsonPropertyName("Color")] string Color);

public sealed record PlanDiarioDestinosContenido(
    string Fecha, string TipoPlan, decimal TotalKilos, IReadOnlyList<PlanDiarioDestinoPublicado> Destinos);

public sealed record PlanDiarioDestinosPublicacion(
    int VersionEsquema, string Fecha, string TipoPlan, int Revision, DateTimeOffset PublicadoEnUtc,
    decimal TotalKilos, IReadOnlyList<PlanDiarioDestinoPublicado> Destinos);

public sealed record PlanDiarioDestinosPendiente(string Sku, string? LugarCongelamiento, string Mensaje);

public sealed record PlanDiarioDestinosVistaPrevia(
    PlanDiarioDestinosContenido Contenido, IReadOnlyList<PlanDiarioDestinosPendiente> Pendientes,
    string Huella, int RevisionVigente, DateTimeOffset? PublicadoEnUtc, bool CoincideConPublicacion, decimal KilosAgregadosJson = 0)
{
    public IReadOnlyList<string> ReplicasPendientes { get; init; } = [];
}

public sealed record PlanDiarioDestinosPublicar(
    string Fecha, string TipoPlan, string Huella, int RevisionVigente, DateTimeOffset? PublicadoEnUtc = null);

public sealed record PlanDiarioDestinosResultado(int Revision, bool YaPublicado);

public sealed record PlanDiarioAgregadoJson
{
    public string Sku { get; init; } = "";
    public string? Nombre { get; init; }
    public string? Master { get; init; }
    public decimal Kilos { get; init; }
    public bool Activo { get; init; }
    public string Version { get; init; } = "";
    public IReadOnlyList<PlanDiarioCongelamiento> Congelamientos { get; init; } = [];
    [JsonIgnore]
    public string? CongelamientosJson { get; init; }
}

public sealed record PlanDiarioAgregadoJsonGuardar(
    string Sku, string Version, decimal Kilos, IReadOnlyList<PlanDiarioCongelamiento> Congelamientos);

public sealed record PlanDiarioAgregadosJsonGuardar(IReadOnlyList<PlanDiarioAgregadoJsonGuardar> Agregados);

public sealed record PlanDiarioAgregadoJsonEliminar(string Sku, string Version);

public sealed record PlanDiarioAgregadosJsonEliminar(IReadOnlyList<PlanDiarioAgregadoJsonEliminar> Agregados);
