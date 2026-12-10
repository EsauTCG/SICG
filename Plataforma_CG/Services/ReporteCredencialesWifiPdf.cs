using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Globalization;

namespace Plataforma_CG.Services
{
    public sealed class ReporteCredencialesWifiPdf : IDocument
    {
        private static readonly CultureInfo Cultura = CultureInfo.GetCultureInfo("es-MX");
        private readonly ReporteCredencialesWifiPdfModel _model;

        public ReporteCredencialesWifiPdf(ReporteCredencialesWifiPdfModel model)
        {
            _model = model;
        }

        public DocumentMetadata GetMetadata() => new()
        {
            Title = $"Credenciales Wi-Fi - {_model.Area}",
            Author = _model.Elaboro,
            Subject = "Documento confidencial de acceso a red Wi-Fi"
        };

        public void Compose(IDocumentContainer container)
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.MarginHorizontal(28);
                page.MarginVertical(22);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(9).FontColor(Colors.Black));
                page.Content().Column(col =>
                {
                    col.Spacing(12);
                    col.Item().Element(ComponerEncabezado);
                    col.Item().Background("#FFF1F1").Border(0.8f).BorderColor("#A90000").Padding(8)
                        .Text("CONFIDENCIAL: entregar únicamente a la jefatura del área y resguardar este documento de forma segura.")
                        .Bold().FontColor("#870000");
                    col.Item().Element(ComponerTabla);
                });
                page.Footer().PaddingTop(8).Row(row =>
                {
                    row.RelativeItem().Text($"Elaboró: {_model.Elaboro}").FontSize(8).FontColor(Colors.Grey.Darken2);
                    row.RelativeItem().AlignRight().Text(text =>
                    {
                        text.Span("Página ");
                        text.CurrentPageNumber();
                        text.Span(" de ");
                        text.TotalPages();
                    });
                });
            });
        }

        private void ComponerEncabezado(IContainer container)
        {
            container.Column(col =>
            {
                col.Item().Row(row =>
                {
                    row.ConstantItem(110).Height(68).AlignMiddle().AlignCenter().Element(c =>
                    {
                        if (_model.Logo is { Length: > 0 }) c.Image(_model.Logo).FitArea();
                        else c.AlignCenter().Text("CARNES G").Bold().FontColor("#A90000").FontSize(16);
                    });
                    row.RelativeItem().AlignMiddle().Column(mid =>
                    {
                        mid.Item().AlignCenter().Text("CREDENCIALES DE ACCESO WI-FI").Bold().FontColor("#123B63").FontSize(18);
                        mid.Item().PaddingTop(4).AlignCenter().Text($"Área: {_model.Area}").Bold().FontSize(13);
                        mid.Item().PaddingTop(2).AlignCenter().Text($"Generado: {_model.Generado.ToString("dd/MM/yyyy HH:mm", Cultura)}").FontSize(9);
                    });
                    row.ConstantItem(180).Border(0.7f).BorderColor("#D8CACA").Padding(7).AlignMiddle().Column(meta =>
                    {
                        meta.Item().AlignCenter().Text("LISTADO CONFIDENCIAL").Bold().FontColor("#870000");
                        meta.Item().PaddingTop(4).AlignCenter().Text("Solo para entrega a jefatura").FontSize(8);
                    });
                });
                col.Item().Height(2).Background("#A90000");
            });
        }

        private void ComponerTabla(IContainer container)
        {
            container.Table(table =>
            {
                table.ColumnsDefinition(cols =>
                {
                    cols.ConstantColumn(34);
                    cols.RelativeColumn(2.2f);
                    cols.ConstantColumn(78);
                    cols.RelativeColumn(1.5f);
                    cols.RelativeColumn(1.7f);
                    cols.ConstantColumn(92);
                });
                table.Header(header =>
                {
                    HeaderCell(header.Cell(), "No.");
                    HeaderCell(header.Cell(), "Nombre completo");
                    HeaderCell(header.Cell(), "No. empleado");
                    HeaderCell(header.Cell(), "Usuario");
                    HeaderCell(header.Cell(), "Contraseña");
                    HeaderCell(header.Cell(), "Estado");
                });

                for (var i = 0; i < _model.Usuarios.Count; i++)
                {
                    var usuario = _model.Usuarios[i];
                    var fondo = i % 2 == 0 ? "#FFFFFF" : "#FCEFF0";
                    BodyCell(table.Cell(), (i + 1).ToString(Cultura), fondo, true);
                    BodyCell(table.Cell(), usuario.NombreCompleto, fondo, false, true);
                    BodyCell(table.Cell(), usuario.NumeroEmpleado, fondo, true);
                    BodyCell(table.Cell(), usuario.Usuario, fondo);
                    table.Cell().Background(fondo).BorderBottom(0.4f).BorderColor("#D9CACA").PaddingVertical(6).PaddingHorizontal(6).AlignMiddle()
                        .Text(usuario.Contrasena).FontFamily("Courier New").FontSize(9).Bold();
                    var color = string.Equals(usuario.Estado, "Activo", StringComparison.OrdinalIgnoreCase) ? "#16803A"
                        : string.Equals(usuario.Estado, "Suspendido", StringComparison.OrdinalIgnoreCase) ? "#B77900" : "#B42323";
                    table.Cell().Background(fondo).BorderBottom(0.4f).BorderColor("#D9CACA").PaddingVertical(6).PaddingHorizontal(5).AlignMiddle().AlignCenter()
                        .Text(usuario.Estado).Bold().FontColor(color);
                }
            });
        }

        private static void HeaderCell(IContainer cell, string text)
        {
            cell.Background("#A90000").BorderRight(0.4f).BorderColor("#FFFFFF").PaddingVertical(7).PaddingHorizontal(5).AlignMiddle().AlignCenter()
                .Text(text).Bold().FontColor(Colors.White);
        }

        private static void BodyCell(IContainer cell, string text, string fondo, bool centered = false, bool bold = false)
        {
            var c = cell.Background(fondo).BorderBottom(0.4f).BorderColor("#D9CACA").PaddingVertical(6).PaddingHorizontal(6).AlignMiddle();
            if (centered) c = c.AlignCenter();
            var value = c.Text(text).FontSize(9);
            if (bold) value.Bold().FontColor("#4D1717");
        }
    }

    public sealed class ReporteCredencialesWifiPdfModel
    {
        public string Area { get; init; } = "";
        public string Elaboro { get; init; } = "Soporte TI";
        public DateTime Generado { get; init; }
        public byte[]? Logo { get; init; }
        public List<CredencialWifiPdfItem> Usuarios { get; init; } = new();
    }

    public sealed class CredencialWifiPdfItem
    {
        public string NombreCompleto { get; init; } = "";
        public string NumeroEmpleado { get; init; } = "";
        public string Usuario { get; init; } = "";
        public string Contrasena { get; init; } = "";
        public string Estado { get; init; } = "";
    }
}
