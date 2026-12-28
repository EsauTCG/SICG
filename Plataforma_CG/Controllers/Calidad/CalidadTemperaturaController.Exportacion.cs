using ClosedXML.Excel;
using ClosedXML.Graphics;
using Plataforma_CG.Models;

namespace Plataforma_CG.Controllers;

public sealed partial class CalidadTemperaturaController
{
    private const int FilaGruposBitacora = 9;
    private const int FilaEncabezadosBitacora = 10;
    private const int PrimeraFilaBitacora = FilaEncabezadosBitacora + 1;

    private static readonly (string Titulo, double Ancho)[] ColumnasBitacora =
    [
        ("Fecha y hora", 23), ("Planta", 17), ("Zona", 24), ("Temperatura (°C)", 17),
        ("Evaluación", 22), ("Mínimo (°C)", 14), ("Máximo (°C)", 14), ("Tipo de medición", 21),
        ("Método", 20), ("Origen", 15), ("Usuario", 25), ("Equipo", 24), ("Punto de medición", 28),
        ("Observación", 48), ("Etiqueta o arete", 24), ("Lote", 21), ("Etiqueta de ubicación", 22),
        ("Artículo MEAT", 20), ("Nombre del artículo", 40), ("Etiqueta MEAT", 25), ("Almacén MEAT", 29),
        ("Lote MEAT", 16), ("Línea de peso caliente", 24), ("Clasificación de peso caliente", 27),
        ("Artículo base por falta de clasificación", 32)
    ];

    private static readonly (string Clave, string Texto, XLColor Fondo, XLColor Tinta)[] EstadosBitacora =
    [
        ("dentro", "Dentro de rango", XLColor.FromHtml("#E4F2EB"), XLColor.FromHtml("#176047")),
        ("fuera", "Fuera de rango", XLColor.FromHtml("#FBECEF"), XLColor.FromHtml("#942F40")),
        ("sin-rango", "Sin rango", XLColor.FromHtml("#FFF2D9"), XLColor.FromHtml("#764B12"))
    ];

    private static byte[] CrearExcelBitacora(IReadOnlyList<Medicion> registros, TemperaturaFiltro filtro,
        DateOnly desde, DateOnly hasta)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.AddWorksheet("Bitácora");
        var vino = XLColor.FromHtml("#612035");
        var ultimaColumna = ColumnasBitacora.Length;
        var ultimaFila = Math.Max(PrimeraFilaBitacora, FilaEncabezadosBitacora + registros.Count);
        var area = hoja.Range(1, 1, ultimaFila, ultimaColumna);
        area.Style.Font.FontName = "Arial";
        area.Style.Font.FontSize = 10;
        area.Style.Font.FontColor = XLColor.FromHtml("#291D22");
        area.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        hoja.ShowGridLines = false;
        hoja.TabColor = vino;
        hoja.SheetView.ZoomScale = 90;
        hoja.SheetView.FreezeRows(FilaEncabezadosBitacora);

        hoja.Range(1, 1, 2, ultimaColumna).Style.Fill.SetBackgroundColor(vino);
        var titulo = BandaBitacora(hoja, 1, 1, 8, "Bitácora de temperaturas");
        titulo.Style.Font.FontColor = XLColor.White;
        titulo.Style.Font.FontSize = 17;
        titulo.Style.Font.Bold = true;
        hoja.Row(1).Height = 32;
        var periodo = FormattableString.Invariant($"Calidad  ·  {desde:dd/MM/yyyy} al {hasta:dd/MM/yyyy}  ·  Hora de planta");
        BandaBitacora(hoja, 2, 1, 8, periodo).Style.Font.SetFontColor(XLColor.FromHtml("#F4E3E9"));
        hoja.Row(2).Height = 20;

        var filtros = $"Planta: {Limpiar(filtro.Planta) ?? "Todas"}   ·   Tipo: {NombreTipoBitacora(Limpiar(filtro.Tipo)) ?? "Todos"}"
            + $"   ·   Evaluación: {(filtro.Evaluacion is null ? "Todas" : NombreEvaluacionBitacora(filtro.Evaluacion))}";
        BandaBitacora(hoja, 3, 1, 8, filtros).Style.Alignment.SetWrapText();
        hoja.Row(3).Height = 24;
        if (Limpiar(filtro.Referencia) is { } referencia)
        {
            BandaBitacora(hoja, 4, 1, 8, $"Referencia buscada: {referencia}").Style.Alignment.SetWrapText();
            hoja.Row(4).Height = 22;
        }
        else
        {
            hoja.Row(4).Hide();
        }

        hoja.Row(5).Height = 7;
        hoja.Row(6).Height = 18;
        hoja.Row(7).Height = 27;
        hoja.Row(8).Height = 10;
        var dentro = registros.Count(r => r.Evaluacion == EstadosBitacora[0].Clave);
        var fuera = registros.Count(r => r.Evaluacion == EstadosBitacora[1].Clave);
        int[] totales = [dentro, fuera, registros.Count - dentro - fuera];
        ResumenBitacora(hoja, 1, "Mediciones exportadas", registros.Count, XLColor.FromHtml("#F8EDF0"), vino);
        for (var i = 0; i < EstadosBitacora.Length; i++)
        {
            var estado = EstadosBitacora[i];
            ResumenBitacora(hoja, 3 + i * 2, estado.Texto, totales[i], estado.Fondo, estado.Tinta);
        }

        var grupos = new[] { (1, 7, "Lectura y evaluación"), (8, 14, "Captura"),
            (15, 17, "Identificación"), (18, 25, "Trazabilidad MEAT") };
        foreach (var (inicio, fin, texto) in grupos)
        {
            var grupo = BandaBitacora(hoja, FilaGruposBitacora, inicio, fin, texto);
            grupo.Style.Fill.SetBackgroundColor(XLColor.FromHtml("#F0E6EB"));
            grupo.Style.Font.FontColor = vino;
            grupo.Style.Font.Bold = true;
            grupo.Style.Border.RightBorder = XLBorderStyleValues.Thick;
            grupo.Style.Border.RightBorderColor = XLColor.White;
        }
        hoja.Row(FilaGruposBitacora).Height = 21;

        for (var i = 0; i < ultimaColumna; i++)
        {
            hoja.Cell(FilaEncabezadosBitacora, i + 1).Value = ColumnasBitacora[i].Titulo;
            hoja.Column(i + 1).Width = ColumnasBitacora[i].Ancho;
        }
        var encabezados = hoja.Range(FilaEncabezadosBitacora, 1, FilaEncabezadosBitacora, ultimaColumna);
        encabezados.Style.Fill.SetBackgroundColor(vino);
        encabezados.Style.Font.FontColor = XLColor.White;
        encabezados.Style.Font.Bold = true;
        encabezados.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        encabezados.Style.Alignment.WrapText = true;
        encabezados.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        encabezados.Style.Border.InsideBorderColor = XLColor.FromHtml("#995B70");
        hoja.Row(FilaEncabezadosBitacora).Height = 35;

        if (registros.Count == 0)
        {
            BandaBitacora(hoja, PrimeraFilaBitacora, 1, 8, "Sin mediciones para los filtros seleccionados.")
                .Style.Font.SetItalic();
            hoja.Row(PrimeraFilaBitacora).Height = 24;
        }
        else
        {
            var filas = registros.Select(ValoresBitacora).ToArray();
            hoja.Cell(PrimeraFilaBitacora, 1).InsertData(filas);
            var datos = hoja.Range(PrimeraFilaBitacora, 1, ultimaFila, ultimaColumna);
            datos.Style.Alignment.SetWrapText();
            for (var fila = PrimeraFilaBitacora + 1; fila <= ultimaFila; fila += 2)
                hoja.Range(fila, 1, fila, ultimaColumna).Style.Fill.SetBackgroundColor(XLColor.FromHtml("#FAF5F7"));

            hoja.Range($"A{PrimeraFilaBitacora}:A{ultimaFila}").Style.NumberFormat.Format = "dd/mm/yyyy hh:mm:ss";
            foreach (var columna in new[] { "D", "F", "G" })
                hoja.Range($"{columna}{PrimeraFilaBitacora}:{columna}{ultimaFila}").Style.NumberFormat.Format = "0.00";
            hoja.Range($"D{PrimeraFilaBitacora}:D{ultimaFila}").Style.Font.SetBold();
            var evaluaciones = hoja.Range($"E{PrimeraFilaBitacora}:E{ultimaFila}");
            evaluaciones.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
            foreach (var estado in EstadosBitacora)
            {
                var formato = evaluaciones.AddConditionalFormat().WhenEquals($"\"{estado.Texto}\"");
                formato.Font.FontColor = estado.Tinta;
                formato.Font.Bold = true;
                formato.Fill.SetBackgroundColor(estado.Fondo);
            }
            hoja.Range(FilaEncabezadosBitacora, 1, ultimaFila, ultimaColumna).SetAutoFilter();
            // El ajuste de ClosedXML detecta saltos explícitos, pero no mide el texto envuelto.
            AjustarFilasBitacora(hoja, filas);
        }

        using var archivo = new MemoryStream();
        libro.SaveAs(archivo);
        return archivo.ToArray();
    }

    private static IXLRange BandaBitacora(IXLWorksheet hoja, int fila, int inicio, int fin, string texto)
    {
        var banda = hoja.Range(fila, inicio, fila, fin).Merge();
        banda.FirstCell().Value = texto;
        banda.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        banda.Style.Alignment.Indent = 1;
        return banda;
    }

    private static void ResumenBitacora(IXLWorksheet hoja, int columna, string titulo, int cantidad, XLColor fondo, XLColor tinta)
    {
        var tarjeta = hoja.Range(6, columna, 7, columna + 1);
        tarjeta.Style.Fill.SetBackgroundColor(fondo);
        tarjeta.Style.Font.FontColor = tinta;
        tarjeta.Style.Font.Bold = true;
        BandaBitacora(hoja, 6, columna, columna + 1, titulo);
        var total = hoja.Range(7, columna, 7, columna + 1).Merge();
        total.FirstCell().Value = cantidad;
        total.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        total.Style.Alignment.Indent = 1;
        total.Style.Font.SetFontSize(16);
        total.Style.NumberFormat.Format = "#,##0";
        tarjeta.Style.Border.RightBorder = XLBorderStyleValues.Thick;
        tarjeta.Style.Border.RightBorderColor = XLColor.White;
    }

    private static string? NombreTipoBitacora(string? clave) => Tipos.FirstOrDefault(t => t.Clave == clave)?.Nombre ?? clave;

    private static string NombreEvaluacionBitacora(string clave) =>
        EstadosBitacora.FirstOrDefault(e => e.Clave == clave).Texto ?? EstadosBitacora[^1].Texto;

    private static void AjustarFilasBitacora(IXLWorksheet hoja, IReadOnlyList<object?[]> filas)
    {
        const double dpi = 96;
        IXLGraphicEngine motor = DefaultGraphicEngine.Instance.Value;
        var fuente = hoja.Cell(PrimeraFilaBitacora, 2).Style.Font;
        var anchoDigito = Math.Floor(motor.GetMaxDigitWidth(hoja.Style.Font, dpi));
        var anchos = ColumnasBitacora.Select(c => c.Ancho * anchoDigito - 8).ToArray();
        for (var i = 0; i < filas.Count; i++)
        {
            var lineas = 1;
            for (var columna = 0; columna < anchos.Length; columna++)
            {
                if (filas[i][columna] is string texto)
                    lineas = Math.Max(lineas, ContarLineasBitacora(texto, anchos[columna], fuente, motor, dpi));
            }
            hoja.Row(PrimeraFilaBitacora + i).Height = Math.Clamp(13 * lineas + 6, 23, 409);
        }
    }

    private static int ContarLineasBitacora(string texto, double ancho, IXLFontBase fuente, IXLGraphicEngine motor, double dpi)
    {
        var lineas = 0;
        foreach (var parrafo in texto.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            lineas++;
            if (motor.GetTextWidth(parrafo, fuente, dpi) <= ancho)
                continue;

            var ocupado = 0.0;
            foreach (var palabra in parrafo.Split(' '))
            {
                var medida = motor.GetTextWidth(palabra + " ", fuente, dpi);
                if (ocupado > 0 && ocupado + medida > ancho)
                {
                    lineas++;
                    ocupado = 0;
                }
                var lineasCompletas = Math.Max(0, (int)Math.Ceiling(medida / ancho) - 1);
                lineas += lineasCompletas;
                ocupado += medida - lineasCompletas * ancho;
            }
        }
        return lineas;
    }

    private static object?[] ValoresBitacora(Medicion registro)
    {
        object?[] valores =
        [
            TimeZoneInfo.ConvertTime(registro.RegistradaUtc, HoraPlanta).DateTime, registro.Planta, registro.Zona,
            registro.Temperatura, NombreEvaluacionBitacora(registro.Evaluacion), registro.Minimo, registro.Maximo,
            NombreTipoBitacora(registro.Tipo), registro.Metodo, registro.Origen, registro.UsuarioNombre, registro.Equipo,
            registro.Punto, registro.Observacion, registro.Referencia, registro.Lote, registro.EtiquetaUbicacion,
            registro.ArticuloId, registro.Nombre, registro.CodigoEtiqueta, registro.Almacen, registro.LoteMeat,
            registro.LineaPesoCaliente, registro.ClasificacionPesoCaliente, registro.UsaArticuloBase switch
            {
                true => "Sí", false => "No", null => null
            }
        ];
        // ClosedXML consume el primer apóstrofo como marca de texto literal.
        for (var i = 0; i < valores.Length; i++)
        {
            if (valores[i] is string texto && texto.StartsWith('\''))
                valores[i] = "'" + texto;
        }
        return valores;
    }
}
