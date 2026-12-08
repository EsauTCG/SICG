using System;
using System.ComponentModel.DataAnnotations;

namespace Plataforma_CG.ViewModels
{
    public class LogisticaPaseAccesoVM
    {
        [Range(1, int.MaxValue)]
        public int LogisticaFolioId { get; set; }

        [Required]
        [StringLength(20)]
        public string PlantaIngreso { get; set; } = "";

        [Required]
        [StringLength(150)]
        public string Operador { get; set; } = "";

        [StringLength(30)]
        public string? TelefonoOperador { get; set; }

        [StringLength(50)]
        public string? NumeroEconomico { get; set; }

        [Required]
        [StringLength(30)]
        public string PlacasTracto { get; set; } = "";

        [StringLength(50)]
        public string? NumeroCaja { get; set; }

        [StringLength(30)]
        public string? PlacasCaja { get; set; }

        [Required]
        public DateTime? FechaProgramada { get; set; }

        public DateTime? VigenciaHasta { get; set; }

        [StringLength(1000)]
        public string? Observaciones { get; set; }
    }

    public class LogisticaEntradaPatioVM
    {
        public Guid CodigoAcceso { get; set; }

        [Required]
        [StringLength(20)]
        public string Planta { get; set; } = "";

        public bool DatosVerificados { get; set; }

        [StringLength(1000)]
        public string? Observaciones { get; set; }
    }

    public class LogisticaCancelarPaseVM
    {
        [Range(1, int.MaxValue)]
        public int PaseAccesoId { get; set; }

        [Required]
        [StringLength(500)]
        public string Motivo { get; set; } = "";
    }
}