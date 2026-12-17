namespace Plataforma_CG.Models.Operaciones.Pieles
{
    public class PreasignacionPielesDetalleModel
    {
        public int PreasignacionDetalleId { get; set; }
        public int PreasignacionId { get; set; }

        public long LoteId { get; set; }
        public long ProduccionId { get; set; }

        public string CodigoEtiqueta { get; set; }
        public decimal PesoNeto { get; set; }
    }
}
