using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Plataforma_CG.Models
{
    [Table("Subpedido")]
    public class Subpedido
    {
        public int Id { get; set; }

        // =====================================================
        // 1. RELACIÓN CON LA ORDEN DE VENTA ORIGINAL
        // =====================================================

        public int OrdenVentaId { get; set; }

        public string? ConsecutivoOV { get; set; }

        public string? SubFolio { get; set; }

        public string? Almacen { get; set; }

        public decimal TotalPeso { get; set; }

        public decimal TotalImporte { get; set; }

        // =====================================================
        // 2. FECHAS DEL SUBPEDIDO
        // =====================================================

        public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;

        public DateTime FechaEntrega { get; set; }

        public DateTime FechaEmbarque { get; set; }

        // =====================================================
        // 3. DOCUMENTOS SAP Y MEAT
        // =====================================================

        [MaxLength(100)]
        public string? U_DocMeat { get; set; }

        public string? DocumentoSAP { get; set; }

        public int? DocEntrySAP { get; set; }

        // =====================================================
        // 4. INFORMACIÓN COMERCIAL
        // =====================================================

        public string? Cliente { get; set; }

        public string? Vendedor { get; set; }

        // =====================================================
        // 5. SERIE SAP INDEPENDIENTE POR SUBPEDIDO
        // =====================================================

        // ID interno del catálogo de series de SIGO.
        public int? SerieCatalogoId { get; set; }

        // Número real de serie utilizado en SAP.
        public int? SerieSapId { get; set; }

        // Nombre de la serie seleccionada.
        [MaxLength(100)]
        public string? SerieSapNombre { get; set; }

        // =====================================================
        // 6. AUDITORÍA DE DIVISIÓN DEL PEDIDO
        // =====================================================

        [MaxLength(100)]
        public string? UsuarioDivision { get; set; }

        public DateTime? FechaDivision { get; set; }

        // =====================================================
        // 7. AUDITORÍA DE CAMBIO DE SERIE
        // =====================================================

        [MaxLength(100)]
        public string? UsuarioSerie { get; set; }

        public DateTime? FechaSerie { get; set; }

        // =====================================================
        // 8. CONTROL DE ENVÍO A SAP
        // =====================================================

        // Evita reintentos automáticos cuando existe
        // un envío en proceso o con resultado incierto.
        public bool EnvioSapBloqueado { get; set; } = false;

        public DateTime? FechaIntentoSap { get; set; }

        [MaxLength(100)]
        public string? UsuarioIntentoSap { get; set; }

        // =====================================================
        // 9. RELACIONES ENTITY FRAMEWORK
        // =====================================================

        [ForeignKey(nameof(OrdenVentaId))]
        public OrdenVenta? OrdenVenta { get; set; }

        public ICollection<SubpedidoProducto> Productos { get; set; }
            = new List<SubpedidoProducto>();
    }
}