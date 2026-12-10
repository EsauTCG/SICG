using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Globalization;

namespace Plataforma_CG.Services
{
    public sealed class ReporteUsuariosWifiPdf : IDocument
    {
        private static readonly CultureInfo Cultura = CultureInfo.GetCultureInfo("es-MX");
        private static readonly string Rojo = "#A90000";
        private static readonly string Azul = "#123B63";
        private readonly ReporteUsuariosWifiPdfModel _model;

        public ReporteUsuariosWifiPdf(ReporteUsuariosWifiPdfModel model)
        {
            _model = model;
        }

        public DocumentMetadata GetMetadata() => new()
        {
            Title = "Reporte de Usuarios Wi-Fi",
            Author = _model.Elaboro,
            Subject = "Control y administración de accesos Wi-Fi"
        };

        public void Compose(IDocumentContainer container)
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.MarginHorizontal(24);
                page.MarginVertical(18);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(9).FontColor(Colors.Black));
                page.Content().Column(col =>
                {
                    col.Spacing(9);
                    col.Item().Element(ComponerEncabezado);
                    col.Item().Element(ComponerResumen);
                    col.Item().Element(ComponerIndicadoresYAreas);
                    col.Item().Element(ComponerTabla);
                    col.Item().PaddingTop(3).Element(ComponerCierre);
                });
                page.Footer().AlignRight().Text(text =>
                {
                    text.Span("Página ");
                    text.CurrentPageNumber();
                    text.Span(" de ");
                    text.TotalPages();
                });
            });
        }

        private void ComponerEncabezado(IContainer container)
        {
            container.Column(col =>
            {
                col.Item().Row(row =>
                {
                    row.ConstantItem(125).Height(76).AlignMiddle().AlignCenter().Element(c =>
                    {
                        if (_model.Logo is { Length: > 0 }) c.Image(_model.Logo).FitArea();
                        else c.AlignCenter().Text("CARNES G").Bold().FontColor(Rojo).FontSize(18);
                    });
                    row.RelativeItem().AlignMiddle().Column(mid =>
                    {
                        mid.Item().AlignCenter().Text("REPORTE DE USUARIOS WI-FI").Bold().FontSize(20).FontColor(Azul);
                        mid.Item().AlignCenter().Text("CONTROL Y ADMINISTRACIÓN DE ACCESOS").FontSize(13).FontColor(Azul);
                    });
                    row.ConstantItem(230).Table(table =>
                    {
                        table.ColumnsDefinition(cols => { cols.RelativeColumn(); cols.RelativeColumn(); });
                        MetadataCell(table, "Código", "REP-IT-004");
                        MetadataCell(table, "Versión", $"V{_model.Version}");
                        MetadataCell(table, "Fecha de elaboración", _model.Generado.ToString("dd/MM/yyyy", Cultura));
                        MetadataCell(table, "Fecha de modificación", _model.FechaModificacion?.ToString("dd/MM/yyyy", Cultura) ?? "N/A");
                        MetadataCell(table, "Área responsable", "TI");
                    });
                });
                col.Item().Height(2).Background(Rojo);
            });
        }

        private static void MetadataCell(TableDescriptor table, string label, string value)
        {
            table.Cell().Border(0.6f).PaddingVertical(3).PaddingHorizontal(5).AlignMiddle().AlignCenter().Text(label).FontSize(8.5f);
            table.Cell().Border(0.6f).PaddingVertical(3).PaddingHorizontal(5).AlignMiddle().AlignCenter().Text(value).Bold().FontSize(8.5f);
        }

        private void ComponerResumen(IContainer container)
        {
            container.Background("#F0F1F3").Padding(9).Row(row =>
            {
                row.RelativeItem().Column(col =>
                {
                    col.Item().Text("Periodo del reporte:").Bold();
                    col.Item().Text($"Del {_model.Desde:dd/MM/yyyy} al {_model.Generado:dd/MM/yyyy}");
                });
                row.ConstantItem(1).Background(Rojo);
                row.RelativeItem().PaddingHorizontal(12).Column(col =>
                {
                    col.Item().Text("Fecha y hora de generación:").Bold();
                    col.Item().Text(_model.Generado.ToString("dd/MM/yyyy HH:mm", Cultura));
                });
                row.ConstantItem(1).Background(Rojo);
                row.RelativeItem().PaddingLeft(12).Column(col =>
                {
                    col.Item().Text("Total de registros:").Bold();
                    col.Item().Text(_model.Usuarios.Count.ToString(Cultura)).Bold().FontSize(16);
                });
            });
        }

        private void ComponerIndicadoresYAreas(IContainer container)
        {
            var activos = _model.Usuarios.Count(u => EsEstado(u.Estado, "Activo"));
            var suspendidos = _model.Usuarios.Count(u => EsEstado(u.Estado, "Suspendido"));
            var inactivos = _model.Usuarios.Count(u => EsEstado(u.Estado, "Inactivo"));
            container.Row(row =>
            {
                row.RelativeItem(1.8f).Row(cards =>
                {
                    Indicador(cards.RelativeItem(), "Usuarios activos", activos, "#EAF7EC", "#16803A");
                    Indicador(cards.RelativeItem().PaddingHorizontal(6), "Usuarios suspendidos", suspendidos, "#FFF6D9", "#B77900");
                    Indicador(cards.RelativeItem(), "Usuarios inactivos", inactivos, "#FDE9E9", "#B42323");
                });
                row.ConstantItem(15);
                row.RelativeItem(1).Border(0.7f).BorderColor("#D5D5D5").Column(col =>
                {
                    col.Item().Background(Rojo).Padding(5).Text("Registros por área").Bold().FontColor(Colors.White);
                    if (_model.PorArea.Count == 0)
                        col.Item().Padding(5).Text("Sin registros");
                    else
                        col.Item().Table(table =>
                        {
                            table.ColumnsDefinition(cols => { cols.RelativeColumn(4); cols.RelativeColumn(1); });
                            foreach (var area in _model.PorArea)
                            {
                                table.Cell().BorderBottom(0.4f).BorderColor("#DDDDDD").PaddingVertical(2).PaddingHorizontal(5).Text(area.Nombre);
                                table.Cell().BorderBottom(0.4f).BorderColor("#DDDDDD").PaddingVertical(2).PaddingHorizontal(5).AlignRight().Text(area.Total.ToString(Cultura));
                            }
                        });
                });
            });
        }

        private static void Indicador(IContainer container, string titulo, int total, string fondo, string color)
        {
            container.Border(0.8f).BorderColor(color).Background(fondo).Padding(8).Column(col =>
            {
                col.Item().AlignCenter().Text(titulo).Bold().FontSize(9);
                col.Item().PaddingTop(3).AlignCenter().Text(total.ToString(Cultura)).Bold().FontSize(17).FontColor(color);
            });
        }

        private void ComponerTabla(IContainer container)
        {
            container.Table(table =>
            {
                table.ColumnsDefinition(cols =>
                {
                    cols.ConstantColumn(28); cols.RelativeColumn(2.2f); cols.ConstantColumn(62);
                    cols.RelativeColumn(1.1f); cols.ConstantColumn(66); cols.RelativeColumn(1.3f);
                    cols.ConstantColumn(72); cols.ConstantColumn(75);
                });
                table.Header(header =>
                {
                    EncabezadoCelda(header.Cell(), "No.");
                    EncabezadoCelda(header.Cell(), "Nombre completo");
                    EncabezadoCelda(header.Cell(), "No. empleado");
                    EncabezadoCelda(header.Cell(), "Usuario");
                    EncabezadoCelda(header.Cell(), "Fecha creación");
                    EncabezadoCelda(header.Cell(), "Área de trabajo");
                    EncabezadoCelda(header.Cell(), "Estado");
                    EncabezadoCelda(header.Cell(), "Modificado por");
                });

                for (var i = 0; i < _model.Usuarios.Count; i++)
                {
                    var usuario = _model.Usuarios[i];
                    string fondo = i % 2 == 0 ? "#FFFFFF" : "#FCEFF0";
                    CuerpoCelda(table.Cell(), (i + 1).ToString(Cultura), fondo, true);
                    CuerpoCelda(table.Cell(), usuario.NombreCompleto, fondo, false, true);
                    CuerpoCelda(table.Cell(), usuario.NumeroEmpleado, fondo, true);
                    CuerpoCelda(table.Cell(), usuario.Usuario, fondo);
                    CuerpoCelda(table.Cell(), usuario.FechaCreacion.ToString("dd/MM/yyyy", Cultura), fondo, true);
                    CuerpoCelda(table.Cell(), usuario.Area, fondo);
                    var estadoColor = EsEstado(usuario.Estado, "Activo") ? "#16803A" : EsEstado(usuario.Estado, "Suspendido") ? "#B77900" : "#B42323";
                    table.Cell().Background(fondo).BorderBottom(0.4f).BorderColor("#D9CACA").PaddingVertical(4).PaddingHorizontal(4).AlignMiddle().AlignCenter()
                        .Text(usuario.Estado).Bold().FontColor(estadoColor);
                    CuerpoCelda(table.Cell(), usuario.ModificadoPor, fondo);
                }
            });
        }

        private static void EncabezadoCelda(IContainer cell, string texto)
        {
            cell.Background(Rojo).BorderRight(0.4f).BorderColor("#FFFFFF").PaddingVertical(7).PaddingHorizontal(4).AlignMiddle().AlignCenter()
                .Text(texto).Bold().FontColor(Colors.White).FontSize(8.5f);
        }

        private static void CuerpoCelda(IContainer cell, string texto, string fondo, bool centrado = false, bool negrita = false)
        {
            var c = cell.Background(fondo).BorderBottom(0.4f).BorderColor("#D9CACA").PaddingVertical(4).PaddingHorizontal(5).AlignMiddle();
            if (centrado) c = c.AlignCenter();
            var t = c.Text(texto).FontSize(8.5f);
            if (negrita) t.Bold().FontColor("#4D1717");
        }

        private void ComponerCierre(IContainer container)
        {
            container.Row(row =>
            {
                row.RelativeItem(2).Background("#F0F1F3").Padding(8).Column(col =>
                {
                    col.Item().Text("Observaciones:").Bold().FontColor(Rojo);
                    col.Item().Text("Reporte generado automáticamente desde el sistema de Administración Wi-Fi.");
                    col.Item().Text("Por seguridad, este documento no incluye contraseñas.").FontSize(8).Italic();
                });
                row.RelativeItem().PaddingLeft(12).AlignMiddle().Row(sign =>
                {
                    sign.RelativeItem().AlignCenter().Column(col =>
                    {
                        col.Item().AlignCenter().Text("Elaboró:").Bold();
                        col.Item().PaddingTop(4).AlignCenter().Text(_model.Elaboro);
                    });
                    sign.RelativeItem().AlignCenter().Column(col =>
                    {
                        col.Item().AlignCenter().Text("Autorizó:").Bold();
                        col.Item().PaddingTop(4).AlignCenter().Text("Jefatura de TI");
                    });
                });
            });
        }

        private static bool EsEstado(string? actual, string esperado) =>
            string.Equals(actual?.Trim(), esperado, StringComparison.OrdinalIgnoreCase);
    }

    public sealed class ReporteUsuariosWifiPdfModel
    {
        public byte[]? Logo { get; init; }
        public DateTime Generado { get; init; }
        public DateTime Desde { get; init; }
        public int Version { get; init; } = 1;
        public DateTime? FechaModificacion { get; init; }
        public string Elaboro { get; init; } = "Soporte TI";
        public List<UsuarioWifiPdfItem> Usuarios { get; init; } = new();
        public List<AreaWifiPdfItem> PorArea { get; init; } = new();
    }

    public sealed class UsuarioWifiPdfItem
    {
        public int Id { get; init; }
        public string NombreCompleto { get; init; } = "";
        public string NumeroEmpleado { get; init; } = "";
        public string Usuario { get; init; } = "";
        public DateTime FechaCreacion { get; init; }
        public string Area { get; init; } = "";
        public string Estado { get; init; } = "";
        public string ModificadoPor { get; init; } = "";
    }

    public sealed class AreaWifiPdfItem
    {
        public string Nombre { get; init; } = "";
        public int Total { get; init; }
    }
}
