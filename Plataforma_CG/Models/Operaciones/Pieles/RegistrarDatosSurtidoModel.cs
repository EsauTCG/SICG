namespace Plataforma_CG.Models.Operaciones.Pieles
{
    public class RegistrarDatosSurtidoModel
    {
        public long FolioOrdenVenta { get; set; }
        public long SolicitudSurtidoId { get; set; }
        public int PreasignacionId { get; set; }
        public decimal PrecioUnitarioOrdenVenta { get; set; }
        public decimal PrecioUnitarioSolicitudSurtido { get; set; }
        public string ProductoCodigo { get; set; }
        public decimal PesoOrdenVenta { get; set; }
    }
}
