using System.Globalization;
using Plataforma_CG.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Plataforma_CG.Services;

public static class SalidasProduccionPdf
{
    private static readonly CultureInfo Cultura = CultureInfo.GetCultureInfo("es-MX");
    private const string Tinto = "#79343F", Fondo = "#F5F2F3", Tinta = "#252B35", Suave = "#626875", Linea = "#DDD5D7";
    private static string Dinero(decimal valor) => valor.ToString("N2", Cultura);
    private static string Corto(string? texto, int limite) => string.IsNullOrWhiteSpace(texto) ? "Sin identificar" : texto.Length <= limite ? texto : texto[..(limite - 1)] + "…";
    private static IContainer Panel(IContainer c) => c.Border(0.8f).BorderColor(Linea).Background(Colors.White).Padding(11);

    public static byte[] Generar(DateOnly fecha, IReadOnlyList<SalidaProduccionDiaria> filas, byte[]? logo, string? planta = null)
    {
        static string Dimension(IEnumerable<string> valores, string varias)
        {
            var distintas = valores.Distinct().Take(2).ToArray();
            return distintas.Length == 1 ? distintas[0] : varias;
        }

        var seleccion = string.IsNullOrWhiteSpace(planta) ? filas : filas.Where(x => x.Planta == planta).ToList();
        var folios = filas.GroupBy(x => x.DocEntry)
            .Where(g => string.IsNullOrWhiteSpace(planta) || g.Any(x => x.Planta == planta))
            .Select(g => new
            {
                g.First().Documento,
                Planta = Dimension(g.Select(x => x.Planta), "Varias plantas"),
                Area = Dimension(g.Select(x => x.Area), "Varias áreas"),
                Almacen = Dimension(g.Select(x => x.Almacen), "Varios almacenes"),
                Incluido = string.IsNullOrWhiteSpace(planta) || g.All(x => x.Planta == planta),
                Importe = g.Select(x => x.ImporteDiarioSap).FirstOrDefault(x => x.HasValue)
            }).ToList();
        var contabilizados = folios.Where(x => x.Incluido && x.Importe.HasValue).ToList();
        var pendientes = folios.Count(x => !x.Importe.HasValue);
        var compartidos = folios.Count(x => !x.Incluido);
        var total = contabilizados.Sum(x => x.Importe.GetValueOrDefault());
        var areas = contabilizados.GroupBy(x => new { x.Planta, x.Area })
            .Select(g => new { Nombre = $"{Corto(g.Key.Planta, 15)} · {Corto(g.Key.Area, 22)}", Total = g.Sum(x => x.Importe.GetValueOrDefault()) })
            .OrderByDescending(x => x.Total).ToList();
        var grafica = areas.Take(6).Select(x => (x.Nombre, x.Total)).ToList();
        if (areas.Count > 6) grafica.Add(("Otras áreas", areas.Skip(6).Sum(x => x.Total)));
        var maximo = grafica.Select(x => Math.Abs(x.Total)).DefaultIfEmpty(0m).Max();
        var mayoresFolios = contabilizados.OrderByDescending(x => x.Importe).ThenByDescending(x => x.Documento).Take(6).ToList();
        var almacenes = contabilizados.GroupBy(x => new { x.Planta, x.Almacen })
            .Select(g => new { g.Key.Planta, g.Key.Almacen, Total = g.Sum(x => x.Importe.GetValueOrDefault()) })
            .OrderByDescending(x => x.Total).Take(5).ToList();

        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.Letter);
            page.Margin(28);
            page.DefaultTextStyle(x => x.FontSize(9).FontColor(Tinta));
            page.Header().Column(col =>
            {
                col.Item().Row(row =>
                {
                    if (logo is { Length: > 0 })
                        row.ConstantItem(55).Height(55).Background(Tinto).Padding(7).Image(logo).FitArea();
                    row.RelativeItem().PaddingLeft(10).AlignMiddle().Column(c =>
                    {
                        c.Item().Text("OPERACIONES").FontSize(9).Bold().FontColor(Tinto);
                        c.Item().Text("Salidas de material de producción").FontSize(17).Bold();
                        c.Item().Text(string.IsNullOrWhiteSpace(planta) ? "Reporte diario de gasto · Todas las plantas" : $"Reporte diario de gasto · {planta}").FontColor(Suave);
                    });
                });
                col.Item().PaddingTop(5).LineHorizontal(1.5f).LineColor(Tinto);
                col.Item().PaddingTop(7).PaddingBottom(12).Row(row =>
                {
                    row.RelativeItem().Text(fecha.ToString("dddd dd 'de' MMMM 'de' yyyy", Cultura)).SemiBold().FontColor(Tinto);
                    row.AutoItem().Text("Cuenta 11110500 · Producción en Proceso").FontSize(8).FontColor(Suave);
                });
            });
            page.Content().Column(col =>
            {
                col.Spacing(12);
                col.Item().Row(row =>
                {
                    void Tarjeta(IContainer c, string titulo, string valor) => c.Background(Fondo).BorderTop(2).BorderColor(Tinto).Padding(10).Column(v =>
                    {
                        v.Item().Text(titulo).FontSize(8).FontColor(Tinto).Bold();
                        v.Item().Text(valor).FontSize(15).Bold();
                    });
                    row.RelativeItem(1.5f).Element(c => Tarjeta(c, "TOTAL DEL DIARIO", contabilizados.Count == 0 ? "—" : Dinero(total)));
                    row.ConstantItem(8);
                    row.RelativeItem().Element(c => Tarjeta(c, "DOCUMENTOS", folios.Count.ToString("N0", Cultura)));
                    row.ConstantItem(8);
                    row.RelativeItem().Element(c => Tarjeta(c, "MATERIALES", seleccion.Select(x => x.Sku).Distinct().Count().ToString("N0", Cultura)));
                });
                if (pendientes > 0)
                    col.Item().Text($"{pendientes:N0} folio(s) sin importe guardado del diario.").FontColor(Suave);
                if (compartidos > 0)
                    col.Item().Text($"{compartidos:N0} folio(s) de varias plantas. Su importe completo se suma en Todas las plantas.").FontColor(Suave);
                col.Item().Row(row =>
                {
                    row.RelativeItem(1.15f).Element(Panel).Column(c =>
                    {
                        c.Spacing(7);
                        c.Item().Text("Gasto por planta y área").FontSize(12).Bold().FontColor(Tinto);
                        c.Item().Text("Neto del diario en moneda local").FontSize(8).FontColor(Suave);
                        if (grafica.Count == 0) c.Item().Text("Sin importes del diario para esta selección.").FontColor(Suave);
                        foreach (var a in grafica)
                        {
                            c.Item().Column(b =>
                            {
                                b.Item().Text(a.Nombre).FontSize(8).SemiBold();
                                b.Item().Row(r =>
                                {
                                    r.RelativeItem().Height(7).AlignMiddle().Element(v =>
                                    {
                                        var ancho = maximo == 0 ? 0 : (float)(Math.Abs(a.Total) / maximo) * 100;
                                        v.Height(6).Background(Fondo).Row(barra =>
                                        {
                                            if (ancho > 0) barra.ConstantItem(ancho).Background(a.Total < 0 ? "#AA7777" : Tinto);
                                        });
                                    });
                                    r.ConstantItem(5);
                                    r.ConstantItem(76).AlignRight().Text(Dinero(a.Total)).FontSize(8);
                                });
                            });
                        }
                    });
                    row.ConstantItem(10);
                    row.RelativeItem().Element(Panel).Column(c =>
                    {
                        c.Spacing(8);
                        c.Item().Text("Folios de mayor gasto").FontSize(12).Bold().FontColor(Tinto);
                        c.Item().Text("Primeros 6 por importe").FontSize(8).FontColor(Suave);
                        if (mayoresFolios.Count == 0) c.Item().Text("Sin folios con importe del diario.").FontColor(Suave);
                        foreach (var folio in mayoresFolios)
                        {
                            c.Item().BorderBottom(0.5f).BorderColor(Linea).PaddingBottom(5).Column(v =>
                            {
                                v.Item().Row(r =>
                                {
                                    r.RelativeItem().Text($"Folio SAP {folio.Documento}").Bold().FontColor(Tinto);
                                    r.AutoItem().Text(Dinero(folio.Importe.GetValueOrDefault())).SemiBold();
                                });
                                v.Item().Text($"{Corto(folio.Planta, 20)} · {Corto(folio.Almacen, 20)}").FontSize(8).FontColor(Suave);
                            });
                        }
                    });
                });
                col.Item().Element(Panel).Column(c =>
                {
                    c.Item().Text("Almacenes de mayor gasto").FontSize(12).Bold().FontColor(Tinto);
                    c.Item().PaddingTop(6).Table(t =>
                    {
                        t.ColumnsDefinition(d => { d.RelativeColumn(); d.RelativeColumn(); d.RelativeColumn(); });
                        t.Header(h => { foreach (var s in new[] { "Planta", "Almacén", "Importe del diario" }) h.Cell().Background(Fondo).Padding(4).Text(s).Bold().FontColor(Tinto); });
                        foreach (var a in almacenes)
                            foreach (var s in new[] { Corto(a.Planta, 20), Corto(a.Almacen, 20), Dinero(a.Total) })
                                t.Cell().BorderBottom(0.5f).BorderColor(Linea).Padding(4).Text(s);
                    });
                });
            });
            page.Footer().PaddingTop(8).BorderTop(0.5f).BorderColor(Linea).Row(row =>
            {
                row.RelativeItem().Text("SIGO · Asientos guardados · Importes en moneda local").FontSize(8).FontColor(Suave);
                row.AutoItem().Text(t => { t.Span("Página "); t.CurrentPageNumber(); });
            });
        })).GeneratePdf();
    }
}
