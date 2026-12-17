namespace Plataforma_CG.Models.Operaciones.Pieles
{
    public class OrdenVentaPielesModel
    {
        public int Id { get; set; }

        public string Consecutivo { get; set; }

        public string Serie { get; set; }

        public DateTime? FechaEntrega { get; set; }

        public string Cliente { get; set; }

        public string NombreCliente { get; set; }

        public string Vendedor { get; set; }

        public string Ruta { get; set; }

        public string Presentacion { get; set; }

        public string Observacion { get; set; }

        public decimal Cajas { get; set; }
    }
}
