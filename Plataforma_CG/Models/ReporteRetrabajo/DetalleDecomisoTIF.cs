namespace Plataforma_CG.Models.ReporteRetrabajo
{
    public class DetalleDecomisoTIF
    {
        public DateTime Fecha { get; set; }

        public string SKU { get; set; } = "";

        public int ProduccionId { get; set; }

        public string CodigoEtiqueta { get; set; } = "";

        public decimal Kg { get; set; }

        public string Rama { get; set; } = "";
    }
}
