using System.Globalization;
using System.Text;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Drawing.BarCodes;
using PdfSharp.Drawing.Layout;
using PdfSharp.Pdf;
using Plataforma_CG.Models;
using QRCoder;

namespace Plataforma_CG.Services;

internal static class EtiquetaTemperaturaDocumento
{
    private const int Ancho = 100;
    private const int Alto = 70;
    private const string Encabezado = "SIGO  /  CONTROL DE TEMPERATURA";

    public static byte[] Pdf(TemperaturaEtiqueta etiqueta, string enlace)
    {
        using var documento = new PdfDocument();
        var pagina = documento.AddPage();
        pagina.Width = XUnit.FromMillimeter(Ancho);
        pagina.Height = XUnit.FromMillimeter(Alto);
        using var qr = QRCodeGenerator.GenerateQrCode(enlace, QRCodeGenerator.ECCLevel.M);

        using (var grafico = XGraphics.FromPdfPage(pagina))
        {
            double Mm(double valor) => XUnit.FromMillimeter(valor).Point;
            var texto = new XTextFormatter(grafico);
            void Escribir(string valor, double y, double alto, double tamaño, bool negrita = false, double ancho = 53) =>
                texto.DrawString(valor, new XFont("Arial", tamaño, negrita ? XFontStyleEx.Bold : XFontStyleEx.Regular),
                    XBrushes.Black, new XRect(Mm(5), Mm(y), Mm(ancho), Mm(alto)), XStringFormats.TopLeft);

            Escribir(Encabezado, 4, 6, 10, true, 90);
            Escribir(TipoTexto(etiqueta), 13, 5, 10, true);
            Escribir(etiqueta.Planta, 19, 8, 9);
            Escribir($"Zona · {etiqueta.Zona}", 27, 11, 9);
            if (etiqueta.Punto.Length > 0)
                Escribir($"Punto · {etiqueta.Punto}", 38, 12, 8);

            var modulos = qr.ModuleMatrix;
            double modulo = Mm(34) / modulos.Count;
            for (var y = 0; y < modulos.Count; y++)
            for (var x = 0; x < modulos.Count; x++)
            {
                if (modulos[y][x])
                    grafico.DrawRectangle(XBrushes.Black, Mm(61) + x * modulo, Mm(11) + y * modulo, modulo, modulo);
            }
            var barras = new Code3of9Standard(etiqueta.Codigo, new XSize(Mm(74), Mm(10)))
            {
                Anchor = AnchorType.TopLeft,
                WideNarrowRatio = 3,
                TextLocation = TextLocation.None
            };
            grafico.DrawBarCode(barras, XBrushes.Black, new XPoint(Mm(13), Mm(51)));
            grafico.DrawString(etiqueta.Codigo, new XFont("Arial", 9), XBrushes.Black,
                new XRect(0, Mm(62), pagina.Width.Point, Mm(5)), XStringFormats.Center);
        }

        using var salida = new MemoryStream();
        documento.Save(salida, closeStream: false);
        return salida.ToArray();
    }

    public static string Zpl(TemperaturaEtiqueta etiqueta, string enlace, int dpi)
    {
        int Dot(double medida) => (int)Math.Round(medida * dpi / 25.4);
        string Texto(string texto, int x, int y, double tamaño, int ancho, int filas = 1, char alineacion = 'L') =>
            FormattableString.Invariant($"^FO{Dot(x)},{Dot(y)}^A0N,{Dot(tamaño)},0^FB{Dot(ancho)},{filas},0,{alineacion},0^FH_^FD{HexTexto(texto)}^FS");
        using var qr = QRCodeGenerator.GenerateQrCode(enlace, QRCodeGenerator.ECCLevel.M);
        var (imagen, bytesPorFila, dimension) = MapaQr(qr, Dot(34));
        int barra = dpi == 300 ? 4 : 3;
        int inicioBarras = (Dot(Ancho) - (15 * (etiqueta.Codigo.Length + 2) + etiqueta.Codigo.Length + 1) * barra) / 2;

        return FormattableString.Invariant($"""
            ^XA^CI28^PW{Dot(Ancho)}^LL{Dot(Alto)}^LH0,0
            {Texto(Encabezado, 5, 4, 3.8, 90)}
            {Texto(TipoTexto(etiqueta), 5, 13, 3.7, 53)}
            {Texto(etiqueta.Planta, 5, 19, 3.4, 53, 2)}
            {Texto($"Zona · {etiqueta.Zona}", 5, 27, 3.2, 53, 3)}
            {(etiqueta.Punto.Length == 0 ? "" : Texto($"Punto · {etiqueta.Punto}", 5, 38, 2.9, 53, 4))}
            ^FO{Dot(61) + (Dot(34) - dimension) / 2},{Dot(11) + (Dot(34) - dimension) / 2}^GFA,{imagen.Length / 2},{imagen.Length / 2},{bytesPorFila},{imagen}^FS
            ^FO{inicioBarras},{Dot(51)}^BY{barra},3^B3N,N,{Dot(10)},N,N^FD{etiqueta.Codigo}^FS
            {Texto(etiqueta.Codigo, 5, 62, 3.3, 90, alineacion: 'C')}
            ^PQ1^XZ
            """);
    }

    private static (string Imagen, int BytesPorFila, int Dimension) MapaQr(QRCodeData qr, int ancho)
    {
        var modulos = qr.ModuleMatrix;
        var escala = Math.Max(1, ancho / modulos.Count);
        var dimension = modulos.Count * escala;
        var bytesPorFila = (dimension + 7) / 8;
        var bits = new byte[bytesPorFila * dimension];
        for (var y = 0; y < dimension; y++)
        for (var x = 0; x < dimension; x++)
        {
            if (modulos[y / escala][x / escala])
                bits[y * bytesPorFila + x / 8] |= (byte)(128 >> (x % 8));
        }
        return (Convert.ToHexString(bits), bytesPorFila, dimension);
    }

    private static string HexTexto(string texto) => string.Concat(
        Encoding.UTF8.GetBytes(texto).Select(b => "_" + b.ToString("X2", CultureInfo.InvariantCulture)));

    private static string TipoTexto(TemperaturaEtiqueta etiqueta) => etiqueta.Tipo == "area" ? "Área / proceso" : "Almacén";
}
