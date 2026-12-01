using System;
using System.Collections.Generic;

namespace Plataforma_CG.ViewModels
{
    public sealed class CartaPorteInternaVm
    {
        public string Source { get; set; } = "P1";
        public string ClienteCodigo { get; set; } = "";
        public string ClienteNombre { get; set; } = "";
        public string Sucursal { get; set; } = "";
        public List<int> Solicitudes { get; set; } = new();
        public List<string> Pedidos { get; set; } = new();
        public DateTime? FechaValidacion { get; set; }
        public int TotalCajas { get; set; }
        public int TotalTarimas { get; set; }
        public List<string> Referencias { get; set; } = new();
        public List<CartaPorteMercanciaVm> Mercancias { get; set; } = new();
        public decimal PesoTotalKg { get; set; }
        public DateTime FechaPreparacion { get; set; } = DateTime.Now;
        public string FolioInterno { get; set; } = "";
        public string CodigoQrInternoBase64 { get; set; } = "";

        // Mapeo EXPLICITO de la empresa SAP para lectura de catalogos.
        // Null: no hay mapeo y NO se ofrecen listas SAP.
        public string? EmpresaSapCatalogos { get; set; }
        public bool CatalogosSapHabilitados =>
            EmpresaSapCatalogos == "CARNES_G" || EmpresaSapCatalogos == "3G";
    }

    // Se utiliza si posteriormente se persiste la seleccion del usuario.
    // No contiene los datos fiscales del PDF; solo IDs de las filas SAP.
    public sealed class CartaPorteCatalogoSeleccionVm
    {
        public string EmpresaSap { get; set; } = "";
        public string? CodigoOperador { get; set; }
        public string? CodigoVehiculo { get; set; }
        public string? CodigoOrigen { get; set; }
        public string? CodigoDestino { get; set; }
    }

    public sealed class CartaPorteMercanciaVm
    {
        public string Codigo { get; set; } = "";
        public string Descripcion { get; set; } = "";
        public string Unidad { get; set; } = "KGM";
        public decimal PesoKg { get; set; }
        public decimal Cajas { get; set; }
        public string Referencia { get; set; } = "";
        public string DescripcionCompleta
        {
            get
            {
                var codigo = (Codigo ?? "").Trim();
                var nombre = (Descripcion ?? "").Trim();
                if (nombre.Length == 0 || nombre.Equals(codigo, StringComparison.OrdinalIgnoreCase)) return codigo;
                if (nombre.StartsWith(codigo + " ", StringComparison.OrdinalIgnoreCase)) return nombre;
                return (codigo + " " + nombre).Trim();
            }
        }
    }
}
