namespace Plataforma_CG.Models;

public sealed class SalidaProduccionDiaria
{
    public long Id { get; set; }
    public DateOnly Fecha { get; set; }
    public string Cuenta { get; set; } = "";
    public string Planta { get; set; } = "";
    public string Area { get; set; } = "";
    public string Almacen { get; set; } = "";
    public int DocEntry { get; set; }
    public int Documento { get; set; }
    public int Linea { get; set; }
    public string Sku { get; set; } = "";
    public string Descripcion { get; set; } = "";
    public string UnidadMedida { get; set; } = "";
    public decimal Cantidad { get; set; }
    public decimal PrecioSap { get; set; }
    public decimal TotalLineaSap { get; set; }
    public decimal CostoInventarioSap { get; set; }
    // El neto del diario se guarda una sola vez por folio. Null indica que esta fila no contiene el neto.
    public decimal? ImporteDiarioSap { get; set; }
    public DateTime ConsultadoUtc { get; set; }
}

public sealed class ProgramacionSalidasProduccion
{
    public int Id { get; set; }
    public bool Activa { get; set; }
    public TimeOnly Hora { get; set; } = new(6, 0);
    public bool ConsultarDiaAnterior { get; set; } = true;
    public string? ModificadoPor { get; set; }
    public DateTime? ModificadoUtc { get; set; }
}

public sealed class EjecucionSalidasProduccion
{
    public long Id { get; set; }
    public string Clave { get; set; } = "";
    public DateOnly FechaDatos { get; set; }
    public string Origen { get; set; } = "";
    public string Estado { get; set; } = "";
    public string? Usuario { get; set; }
    public DateTime InicioUtc { get; set; }
    public DateTime? FinUtc { get; set; }
    public int? Lineas { get; set; }
    public string? Mensaje { get; set; }
}
