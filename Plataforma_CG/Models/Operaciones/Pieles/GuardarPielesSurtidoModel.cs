namespace Plataforma_CG.Models.Operaciones.Pieles
{
    public class GuardarPielesSurtidoModel
    {
        public long SolicitudSurtidoId { get; set; }

        public int OrdenVentaId { get; set; }
        public int PreasignacionId { get; set; }
        public string ProductoCodigo { get; set; } = string.Empty;
        public decimal Precio { get; set; }
        public decimal PesoOrdenVenta { get; set; }

        public List<PielSeleccionadaModel> Pieles { get; set; } =
            new List<PielSeleccionadaModel>();
    }
}
