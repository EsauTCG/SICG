using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using Plataforma_CG.Models;

namespace Plataforma_CG.Services;

public sealed class SalidasProduccionImportador
{
    private const string CuentaWip = "11110500";
    private readonly ISapServiceLayerClient _sap;
    private readonly AppDbContext _db;
    private readonly ILogger<SalidasProduccionImportador> _logger;

    public SalidasProduccionImportador(ISapServiceLayerClient sap, AppDbContext db, ILogger<SalidasProduccionImportador> logger)
    {
        _sap = sap;
        _db = db;
        _logger = logger;
    }

    public async Task<int> ImportarAsync(DateOnly inicio, CancellationToken cancellationToken)
    {
        var fin = inicio;
            var filtro = $"DocDate ge '{inicio:yyyy-MM-dd}' and DocDate le '{fin:yyyy-MM-dd}' and Cancelled eq 'tNO'";
            var encabezados = new Dictionary<int, (int numero, DateOnly? fecha)>();
            var skip = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ruta = "InventoryGenExits?$select=DocEntry,DocNum,DocDate&$orderby=DocEntry asc&$filter=" + Uri.EscapeDataString(filtro) + "&$skip=" + skip;
                var r = await _sap.GetAsync(ruta);
                if (!r.ok || string.IsNullOrWhiteSpace(r.response))
                    throw new InvalidOperationException("No se pudieron consultar las salidas SAP. " + (r.response ?? r.error));
                using var doc = JsonDocument.Parse(r.response);
                var root = doc.RootElement;
                if (!root.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("SAP no devolvió la lista de salidas.");
                foreach (var item in values.EnumerateArray())
                {
                    var id = Int(item, "DocEntry") ?? throw new InvalidOperationException("Salida sin DocEntry.");
                    if (!encabezados.TryAdd(id, (Int(item, "DocNum") ?? id, Date(item, "DocDate"))))
                        throw new InvalidOperationException("SAP repitió una salida durante la paginación.");
                }
                skip += values.GetArrayLength();
                if (values.GetArrayLength() == 0 || (Text(root, "odata.nextLink") == "" && Text(root, "@odata.nextLink") == "")) break;
            }

            var filas = new List<Salida>();
            using var limite = new SemaphoreSlim(5);
            var detalles = await Task.WhenAll(encabezados.Select(async encabezado =>
            {
                await limite.WaitAsync(cancellationToken);
                try
                {
                    var r = await _sap.GetAsync($"InventoryGenExits({encabezado.Key})");
                    if (!r.ok || string.IsNullOrWhiteSpace(r.response))
                        throw new InvalidOperationException($"No se pudo leer la salida {encabezado.Key}.");
                    using var doc = JsonDocument.Parse(r.response);
                    if (!doc.RootElement.TryGetProperty("DocumentLines", out var lineas) || lineas.ValueKind != JsonValueKind.Array)
                        throw new InvalidOperationException("SAP no devolvió las líneas de la salida.");
                    return lineas.EnumerateArray()
                        .Where(l => Text(l, "AccountCode").Trim() == CuentaWip)
                        .Select(l => new Salida
                        {
                            DocEntry = encabezado.Key, Documento = encabezado.Value.numero, Fecha = encabezado.Value.fecha,
                            Linea = Int(l, "LineNum") ?? 0, Sku = Text(l, "ItemCode"),
                            Descripcion = Text(l, "ItemDescription"), Almacen = Text(l, "WarehouseCode"),
                            Planta = Text(l, "CostingCode").Trim(),
                            Dimension3 = Text(l, "CostingCode3"),
                            Unidad = Text(l, "UoMCode") is var u && !string.IsNullOrWhiteSpace(u) && !u.Equals("Manual", StringComparison.OrdinalIgnoreCase) ? u : Text(l, "MeasureUnit"),
                            Cantidad = Number(l, "Quantity"), Precio = Number(l, "UnitPrice"),
                            Total = Number(l, "LineTotal"), StockPrice = Number(l, "StockPrice")
                        }).ToArray();
                }
                finally { limite.Release(); }
            }));
            foreach (var detalle in detalles) filas.AddRange(detalle);
            var skus = filas.Select(x => x.Sku).Distinct().ToArray();
            var unidades = await _db.ArticuloConsumiblesSap.AsNoTracking()
                .Where(x => skus.Contains(x.ProductoCodigo))
                .Select(x => new { x.ProductoCodigo, x.UnidadMedidaInventario })
                .ToDictionaryAsync(x => x.ProductoCodigo, x => x.UnidadMedidaInventario, cancellationToken);
            var faltantes = filas.Where(x => (string.IsNullOrWhiteSpace(x.Unidad) || x.Unidad.Equals("Manual", StringComparison.OrdinalIgnoreCase))
                && string.IsNullOrWhiteSpace(unidades.GetValueOrDefault(x.Sku))).Select(x => x.Sku).Distinct().ToArray();
            foreach (var lote in faltantes.Chunk(50))
            {
                var filtroItems = string.Join(" or ", lote.Select(x => "ItemCode eq '" + x.Replace("'", "''") + "'"));
                var items = await _sap.GetAsync("Items?$select=ItemCode,InventoryUOM&$top=50&$filter=" + Uri.EscapeDataString(filtroItems));
                if (!items.ok || string.IsNullOrWhiteSpace(items.response)) continue;
                using var doc = JsonDocument.Parse(items.response);
                if (!doc.RootElement.TryGetProperty("value", out var valores) || valores.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in valores.EnumerateArray())
                    unidades[Text(item, "ItemCode")] = Text(item, "InventoryUOM");
            }
            if (filas.Any(x => x.Fecha != inicio))
                throw new InvalidOperationException("SAP devolvió una salida sin fecha válida para el día solicitado.");

            var momento = DateTime.UtcNow;
            var registros = filas.Select(x => new SalidaProduccionDiaria
                {
                    Fecha = x.Fecha!.Value, Cuenta = CuentaWip, Planta = x.Planta, Area = x.Dimension3.Trim(),
                    Almacen = x.Almacen, DocEntry = x.DocEntry, Documento = x.Documento, Linea = x.Linea,
                    Sku = x.Sku, Descripcion = x.Descripcion,
                    UnidadMedida = !string.IsNullOrWhiteSpace(x.Unidad) && !x.Unidad.Equals("Manual", StringComparison.OrdinalIgnoreCase)
                        ? x.Unidad : unidades.GetValueOrDefault(x.Sku) ?? "",
                    Cantidad = x.Cantidad, PrecioSap = x.Precio, TotalLineaSap = x.Total,
                    CostoInventarioSap = x.StockPrice, ConsultadoUtc = momento
                }).ToList();
            try
            {
                // Reemplazar únicamente las líneas del día y la cuenta consultados.
                await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                await _db.SalidasProduccionDiarias
                    .Where(x => x.Cuenta == CuentaWip && x.Fecha == inicio)
                    .ExecuteDeleteAsync(cancellationToken);
                _db.SalidasProduccionDiarias.AddRange(registros);
                await _db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "No se pudieron guardar las salidas diarias WIP.");
                throw new InvalidOperationException("No se pudieron guardar las salidas en SIGO.", ex);
            }
            return registros.Count;
    }
    private sealed class Salida
    {
        public int DocEntry { get; init; }
        public int Documento { get; init; }
        public DateOnly? Fecha { get; init; }
        public int Linea { get; init; }
        public string Sku { get; init; } = "";
        public string Descripcion { get; init; } = "";
        public string Almacen { get; init; } = "";
        public string Planta { get; init; } = "";
        public string Dimension3 { get; init; } = "";
        public string Unidad { get; init; } = "";
        public decimal Cantidad { get; init; }
        public decimal Precio { get; init; }
        public decimal Total { get; init; }
        public decimal StockPrice { get; init; }
    }
    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var property) && property.ValueKind != JsonValueKind.Null ? property.ToString() : "";

    private static int? Int(JsonElement e, string name) =>
        int.TryParse(Text(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static decimal Number(JsonElement e, string name) =>
        decimal.TryParse(Text(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0m;

    private static DateOnly? Date(JsonElement e, string name)
    {
        var text = Text(e, name);
        // SAP puede incluir la hora y zona en DocDate. Conservar la fecha de contabilización.
        if (text.Length >= 10 && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)
            ? DateOnly.FromDateTime(parsed)
            : null;
    }

}
