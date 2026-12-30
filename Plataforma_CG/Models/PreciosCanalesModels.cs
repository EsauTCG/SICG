using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Plataforma_CG.Models
{
    [Table("CatTipoSKU")]
    public class CatTipoSku
    {
        [Key]
        public int IdTipoSKU { get; set; }

        [Required]
        public string Descripcion { get; set; } = string.Empty;
    }

    public class ClasificacionCanalCatalogoDto
    {
        public string Id { get; set; } = string.Empty;
        public string Nombre { get; set; } = string.Empty;
        public string TipoArticulo { get; set; } = string.Empty;
        public string TipoArticuloNombre { get; set; } = string.Empty;
    }

    public class ProveedorClasificacionCanal
    {
        public bool PorSexo { get; set; }

        [Required, MaxLength(30)]
        public string ProveedorCodigo { get; set; } = string.Empty;

        [Required, MaxLength(10)]
        public string Planta { get; set; } = string.Empty;

        [Required, MaxLength(20)]
        public string TipoCanal { get; set; } = string.Empty;

        [Required, MaxLength(20)]
        public string ArticuloId { get; set; } = string.Empty;

        [MaxLength(150)]
        public string? UsuarioAsignacion { get; set; }

        public DateTime FechaAsignacion { get; set; }
    }

    [Table("PrecioCanalSemana")]
    public class PrecioCanalSemana
    {
        [Required, MaxLength(1)]
        public string Sexo { get; set; } = "G";

        [Key]
        public int Id { get; set; }

        [Required, MaxLength(30)]
        public string ProveedorCodigo { get; set; } = string.Empty;

        [Required, MaxLength(20)]
        public string ArticuloId { get; set; } = string.Empty;

        [Required, MaxLength(10)]
        public string Planta { get; set; } = string.Empty;

        [Required, MaxLength(20)]
        public string TipoCanal { get; set; } = string.Empty;

        public DateTime FechaInicioSemana { get; set; }

        [Column(TypeName = "decimal(19,4)")]
        public decimal Precio { get; set; }

        [MaxLength(150)]
        public string? UsuarioRegistro { get; set; }

        public DateTime FechaRegistro { get; set; }

        public DateTime FechaModificacion { get; set; }
    }

    [Table("TaraCanalProveedor")]
    public class TaraCanalProveedor
    {
        [Key]
        public int Id { get; set; }

        [Required, MaxLength(30)]
        public string ProveedorCodigo { get; set; } = string.Empty;

        [Required, MaxLength(20)]
        public string ArticuloId { get; set; } = string.Empty;

        [Required, MaxLength(10)]
        public string Planta { get; set; } = string.Empty;

        [Required, MaxLength(20)]
        public string TipoCanal { get; set; } = string.Empty;

        [Column(TypeName = "decimal(5,2)")]
        public decimal TaraPorcentaje { get; set; }

        [MaxLength(150)]
        public string? UsuarioModificacion { get; set; }

        public DateTime FechaModificacion { get; set; }
    }

    [Table("PrecioCanalMovimiento")]
    public class PrecioCanalMovimiento
    {
        [MaxLength(1)]
        public string? Sexo { get; set; }

        [Key]
        public long Id { get; set; }

        [Required, MaxLength(30)]
        public string ProveedorCodigo { get; set; } = string.Empty;

        [Required, MaxLength(20)]
        public string ArticuloId { get; set; } = string.Empty;

        [Required, MaxLength(10)]
        public string Planta { get; set; } = string.Empty;

        [Required, MaxLength(20)]
        public string TipoCanal { get; set; } = string.Empty;

        [Required, MaxLength(15)]
        public string CampoModificado { get; set; } = string.Empty;

        public DateTime? FechaInicioSemana { get; set; }

        [Column(TypeName = "decimal(19,4)")]
        public decimal? ValorAnterior { get; set; }

        [Column(TypeName = "decimal(19,4)")]
        public decimal ValorNuevo { get; set; }

        [MaxLength(150)]
        public string? Usuario { get; set; }

        public DateTime FechaMovimiento { get; set; }
    }
}
