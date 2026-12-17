namespace Plataforma_CG.Models.Operaciones.Pieles
{
    public class PreasignacionPielesModel
    {
        public int PreasignacionId { get; set; }
        public int OrdenVentaId { get; set; }
        public string Usuario { get; set; }
        public string Estado { get; set; }

        public DateTime FechaCreacion { get; set; }
        public DateTime FechaModificacion { get; set; }

        public List<PreasignacionPielesDetalleModel> Pieles { get; set; }
            = new List<PreasignacionPielesDetalleModel>();
        public decimal KgPreasignados =>
    Pieles?.Sum(p => p.PesoNeto) ?? 0;
        public string ProductoCodigo { get; set; }
    }
}
