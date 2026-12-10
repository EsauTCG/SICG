using ClosedXML.Excel;
using Plataforma_CG.Models.Operaciones.Planeacion.Catalogos;

namespace Plataforma_CG.Services;

/// <summary>Datos iniciales y validaciones compartidas por el catálogo y el Excel.</summary>
public static class PlanDiarioDestinosConfiguracion
{
    internal sealed record FormatoDestino(string Lugar, string LugarPublicado, string Color, string ColorDatosExcel, string ColorTotalExcel);

    public static readonly IReadOnlyList<string> EnviosP1 = Array.AsReadOnly(new[] { "Todo", "Solo lo de rutas mixtas", "No", "SI" });
    public const string Restante = "Ráfaga TIF";
    public const string PedidosEspeciales = "Pedidos Especiales";
    public const string SkuConfiguracion = "@MAPA-ALMACENES";
    internal static readonly IReadOnlyList<FormatoDestino> Formatos = Array.AsReadOnly(new FormatoDestino[]
    {
        new("Ráfaga P1", "Rafaga P1", "Azul", "#ABCBEA", "#81AED6"),
        new("Fresco", "Fresco", "Amarillo", "#FFE39D", "#F7CE68"),
        new("Abatimiento TIF", "Abatimiento TIF", "Rojo", "#F3ADAA", "#E98A85"),
        new(Restante, "Rafaga TIF", "Verde", "#B4D7A4", "#8DBD78"),
        new(PedidosEspeciales, PedidosEspeciales, "Gris", "#D2D2D2", "#ABABAB")
    });
    public static readonly IReadOnlyList<string> Destinos = Array.AsReadOnly(Formatos.Select(d => d.Lugar).ToArray());

    public static PlanDiarioMapaAlmacenes MapaInicial(IEnumerable<string> ids)
    {
        var disponibles = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var grupos = new (string Lugar, string[] Ids)[]
        {
            ("Ráfaga P1", ["3", "CNT", "7", "FM", "FMM", "FMX", "FTJ", "FCDMX", "FSLW", "FCUN", "FMT", "PSUB", "VR", "CTT", "INV", "TM"]),
            ("Fresco", ["6", "TIFFRE", "DMO", "DEV"]),
            ("Abatimiento TIF", ["TRES", "TIFCAN", "TIFSUB", "TIFINV"]),
            (Restante, ["VL", "TIFCED", "TIFPIE"]),
            (PedidosEspeciales, ["DMO"])
        };
        return new("", grupos.Select(g => new PlanDiarioCongelamiento
        {
            Lugar = g.Lugar,
            AlmacenIds = g.Ids.Where(disponibles.Contains).ToArray()
        }).ToArray());
    }

    internal static PlanDiarioMapaAlmacenes CompletarMapa(PlanDiarioMapaAlmacenes mapa, IEnumerable<string> ids)
        => mapa with
        {
            Lugares = MapaInicial(ids).Lugares
                .Select(inicial => mapa.Lugares.SingleOrDefault(l => l.Lugar == inicial.Lugar) ?? inicial).ToArray()
        };

    public static IReadOnlyList<PlanDiarioCongelamiento> LugaresDe(PlanDiarioDestino r)
        => r.Congelamientos ?? [new() { Lugar = r.SeCongelaEn, Valor = r.Valor }];

    // Las filas anteriores sin selección propia usan el mapa vigente por defecto.
    public static bool UsaAlmacenesDelLugar(PlanDiarioCongelamiento lugar)
        => lugar.UsarAlmacenesDelLugar ?? lugar.AlmacenIds.Count == 0;

    public static IEnumerable<string> AlmacenesAplicables(PlanDiarioCongelamiento lugar, IReadOnlySet<string> permitidos)
        => UsaAlmacenesDelLugar(lugar) ? permitidos : lugar.AlmacenIds.Where(permitidos.Contains);

    public static PlanDiarioMapaAlmacenes ValidarMapa(PlanDiarioMapaAlmacenes mapa, IReadOnlySet<string> almacenes)
    {
        if (mapa.Lugares is null || mapa.Lugares.Count != Destinos.Count)
            throw new ArgumentException($"Configura los {Destinos.Count} lugares de congelamiento.");
        var lugares = NormalizarLugares(mapa.Lugares, almacenes);
        return mapa with { Lugares = lugares.Select(r => r with { Valor = null, UsarAlmacenesDelLugar = null }).ToArray() };
    }

    public static PlanDiarioDestino ValidarAlmacenes(PlanDiarioDestino input, PlanDiarioMapaAlmacenes mapa,
        IReadOnlySet<string> almacenes, PlanDiarioDestino? anterior = null)
    {
        var lugaresAnteriores = anterior is null ? [] : LugaresDe(anterior);
        var normalizados = ValidarCongelamientos(LugaresDe(input), mapa, almacenes, input.Valor, lugaresAnteriores);
        return input with { SeCongelaEn = normalizados[0].Lugar, Valor = normalizados[0].Valor!.Value, Congelamientos = normalizados };
    }

    internal static IReadOnlyList<PlanDiarioCongelamiento> ValidarCongelamientos(
        IReadOnlyList<PlanDiarioCongelamiento> captura, PlanDiarioMapaAlmacenes mapa, IReadOnlySet<string> almacenes,
        decimal valorConSoloRestante, IReadOnlyList<PlanDiarioCongelamiento> lugaresAnteriores)
    {
        var lugares = NormalizarLugares(captura, almacenes);
        foreach (var r in lugares)
        {
            var permitidos = mapa.Lugares.Single(m => m.Lugar == r.Lugar).AlmacenIds;
            var anteriorLugar = lugaresAnteriores.SingleOrDefault(m => m.Lugar == r.Lugar);
            var preferenciasAnteriores = anteriorLugar is not null && !UsaAlmacenesDelLugar(anteriorLugar)
                ? anteriorLugar.AlmacenIds : [];
            if (!UsaAlmacenesDelLugar(r) && r.AlmacenIds.Any(id => !permitidos.Contains(id, StringComparer.OrdinalIgnoreCase)
                && !preferenciasAnteriores.Contains(id, StringComparer.OrdinalIgnoreCase)))
                throw new ArgumentException($"Selecciona únicamente almacenes habilitados para {r.Lugar}.");
            if (r.Lugar != Restante && (r.Valor is null or < 0 or > 1 || decimal.Round(r.Valor.Value, 6) != r.Valor))
                throw new ArgumentException($"Captura un valor de 0 a 1 con hasta seis decimales para {r.Lugar}.");
        }

        var total = lugares.Where(r => r.Lugar != Restante).Sum(r => r.Valor!.Value);
        if (total > 1) throw new ArgumentException("La suma de las proporciones no puede superar 1 (100%).");
        return lugares.Select(r =>
        {
            var usaMapa = UsaAlmacenesDelLugar(r);
            return r with
            {
                Valor = r.Lugar == Restante ? (lugares.Count == 1 ? valorConSoloRestante : 1 - total) : r.Valor,
                AlmacenIds = usaMapa ? [] : r.AlmacenIds,
                UsarAlmacenesDelLugar = usaMapa
            };
        }).ToArray();
    }

    private static IReadOnlyList<PlanDiarioCongelamiento> NormalizarLugares(
        IReadOnlyList<PlanDiarioCongelamiento> lugares, IReadOnlySet<string> almacenes)
    {
        if (lugares.Count < 1 || lugares.Count > Destinos.Count ||
            lugares.Any(r => r is null || !Destinos.Contains(r.Lugar)) ||
            lugares.Select(r => r.Lugar).Distinct().Count() != lugares.Count)
            throw new ArgumentException($"Selecciona entre 1 y {Destinos.Count} lugares de congelamiento distintos.");
        foreach (var r in lugares)
        {
            if (r.AlmacenIds is null || r.AlmacenIds.Count > almacenes.Count ||
                r.AlmacenIds.Any(id => id is null || !almacenes.Contains(id)) ||
                r.AlmacenIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != r.AlmacenIds.Count)
                throw new ArgumentException($"Revisa los almacenes de {r.Lugar}. Deben existir en SIGO y no estar repetidos.");
        }
        return lugares.Select(r => r with
        {
            AlmacenIds = r.AlmacenIds.Select(id => id.ToUpperInvariant()).Order(StringComparer.Ordinal).ToArray()
        }).ToArray();
    }

    public static List<PlanDiarioDestino> Iniciales()
    {
        using var stream = typeof(PlanDiarioDestinosConfiguracion).Assembly.GetManifestResourceStream(
            "Plataforma_CG.Plantillas.PlanDiarioDestinosReferencia.xlsx")
            ?? throw new InvalidOperationException("No se encontró la referencia de destinos.");
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheet("Destino por SKU");
        return sheet.Rows(6, sheet.LastRowUsed()!.RowNumber()).Where(r => !r.Cell(1).IsEmpty()).Select(r => new PlanDiarioDestino
        {
            Id = r.RowNumber() - 5, Sku = r.Cell(1).GetString(), Nombre = r.Cell(2).GetString(),
            Master = r.Cell(3).GetString(), SeMandaP1 = r.Cell(4).GetString(), SeCongelaEn = r.Cell(5).GetString(),
            ProduccionKgSemana = r.Cell(6).IsEmpty() ? null : r.Cell(6).GetValue<decimal>(),
            VentaKgSemana = r.Cell(7).IsEmpty() ? null : r.Cell(7).GetValue<decimal>(),
            Valor = r.Cell(8).GetValue<decimal>()
        }).ToList();
    }

    public static PlanDiarioDestino Normalizar(PlanDiarioDestino input)
    {
        var r = input with
        {
            Sku = input.Sku?.Trim().ToUpperInvariant() ?? "", Nombre = input.Nombre?.Trim() ?? "",
            Master = input.Master?.Trim() ?? "", SeMandaP1 = input.SeMandaP1?.Trim() ?? "",
            SeCongelaEn = input.SeCongelaEn?.Trim() ?? "", Version = input.Version?.Trim().ToUpperInvariant() ?? ""
        };
        if (r.Id < 0 || r.Sku == SkuConfiguracion || r.Sku.Length is < 1 or > 50 || r.Sku.Any(char.IsWhiteSpace) || r.Sku.Any(char.IsControl) ||
            r.Nombre.Length is < 1 or > 250 || r.Master.Length > 100)
            throw new ArgumentException("Captura un SKU de hasta 50 caracteres sin espacios, producto y máster válidos.");
        if (!EnviosP1.Contains(r.SeMandaP1) || !Destinos.Contains(r.SeCongelaEn))
            throw new ArgumentException("Selecciona una opción válida en Se manda a P1 y Se congela en.");
        if (r.ProduccionKgSemana is < 0 or > 999999999999999m || r.VentaKgSemana is < 0 or > 999999999999999m ||
            (r.ProduccionKgSemana.HasValue && decimal.Round(r.ProduccionKgSemana.Value, 3) != r.ProduccionKgSemana) ||
            (r.VentaKgSemana.HasValue && decimal.Round(r.VentaKgSemana.Value, 3) != r.VentaKgSemana))
            throw new ArgumentException("Los kilos semanales deben ser positivos o cero, con hasta tres decimales.");
        if (r.Valor is < 0 or > 1 || decimal.Round(r.Valor, 6) != r.Valor)
            throw new ArgumentException("El valor debe estar entre 0 y 1, con hasta seis decimales (1 equivale al 100%).");
        if ((r.Id == 0 && r.Version.Length != 0) || (r.Id > 0 && (r.Version.Length != 16 || !r.Version.All(Uri.IsHexDigit))))
            throw new ArgumentException("La versión del SKU no es válida. Cierra esta ventana, pulsa Actualizar en Destino por SKU y vuelve a abrir el SKU.");
        return r;
    }
}
