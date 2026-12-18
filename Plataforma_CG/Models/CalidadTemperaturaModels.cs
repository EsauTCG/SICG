using System.ComponentModel.DataAnnotations;

namespace Plataforma_CG.Models;

public sealed record TemperaturaTipo(string Clave, string Nombre, string Icono, string[] Metodos);

public sealed record TemperaturaUbicacion(int Id, string Planta, string Zona);

public sealed record TemperaturaRango(int UbicacionId, string Tipo, string Metodo, decimal Minimo, decimal Maximo);

public sealed record CalidadTemperaturaPagina(
    DateOnly Hoy,
    bool CatalogoDisponible,
    IReadOnlyList<TemperaturaUbicacion> Ubicaciones,
    IReadOnlyList<TemperaturaRango> Rangos,
    IReadOnlyList<TemperaturaTipo> Tipos,
    TemperaturaEtiqueta? Etiqueta = null,
    string? MensajeEtiqueta = null);

public sealed class TemperaturaCaptura
{
    public Guid SolicitudId { get; init; }
    public int UbicacionId { get; init; }

    [Required, StringLength(12)]
    public string Tipo { get; init; } = "";

    [Required, StringLength(20)]
    public string Metodo { get; init; } = "";

    [Required, Range(typeof(decimal), "-100", "300")]
    public decimal? Temperatura { get; init; }

    [Required, RegularExpression("^(Manual|Bluetooth)$")]
    public string Origen { get; init; } = "";

    [StringLength(120)]
    public string? Equipo { get; init; }

    [StringLength(80)]
    public string? Referencia { get; init; }

    [StringLength(80)]
    public string? Lote { get; init; }

    [StringLength(5500)]
    public string? ComprobanteTrazabilidad { get; init; }

    [StringLength(100)]
    public string? Punto { get; init; }

    [StringLength(12)]
    public string? EtiquetaUbicacion { get; init; }

    [StringLength(500)]
    public string? Observacion { get; init; }
}

public sealed record TemperaturaEtiqueta(string Codigo, int UbicacionId, string Tipo, string Metodo, string Punto,
    string Planta, string Zona, bool UbicacionActiva);

public sealed class TemperaturaEtiquetaEdicion
{
    [StringLength(12)]
    public string? Codigo { get; init; }

    [Range(1, int.MaxValue)]
    public int UbicacionId { get; init; }

    [Required, RegularExpression("^(area|almacen)$")]
    public string Tipo { get; init; } = "area";

    [Required, StringLength(20)]
    public string Metodo { get; init; } = "Aire ambiente";

    [StringLength(100)]
    public string? Punto { get; init; }
}

public sealed record TemperaturaEtiquetasPagina(
    IReadOnlyList<TemperaturaUbicacion> Ubicaciones,
    IReadOnlyList<TemperaturaEtiqueta> Etiquetas,
    TemperaturaEtiquetaEdicion Edicion,
    string? Mensaje,
    string? Duplicada,
    bool Error);

public sealed class TemperaturaFiltro
{
    public DateOnly? Desde { get; init; }
    public DateOnly? Hasta { get; init; }

    [StringLength(60)]
    public string? Planta { get; init; }

    [StringLength(12)]
    public string? Tipo { get; init; }

    [RegularExpression("^(dentro|fuera|sin-rango)$")]
    public string? Evaluacion { get; init; }

    [StringLength(80)]
    public string? Referencia { get; init; }

    [Range(1, int.MaxValue)]
    public int Pagina { get; init; } = 1;
}
