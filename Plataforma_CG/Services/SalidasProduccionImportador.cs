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

    public async Task<(int Lineas, int FoliosPendientes)> ImportarAsync(DateOnly inicio, CancellationToken cancellationToken)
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
            // Una lectura a la vez reduce la presión sobre Service Layer.
            using var limite = new SemaphoreSlim(1);
            var detalles = await Task.WhenAll(encabezados.Select(async encabezado =>
            {
                await limite.WaitAsync(cancellationToken);
                try
                {
                    var r = await LeerSalidaConReintentoAsync(encabezado.Key, encabezado.Value.numero, cancellationToken);
                    if (!r.ok || string.IsNullOrWhiteSpace(r.response))
                        throw new InvalidOperationException($"No se pudo leer el folio SAP {encabezado.Value.numero} (DocEntry {encabezado.Key}). {DescribirFalloSap(r.statusCode, r.error)}");
                    using var doc = JsonDocument.Parse(r.response);
                    if (!doc.RootElement.TryGetProperty("DocumentLines", out var lineas) || lineas.ValueKind != JsonValueKind.Array)
                        throw new InvalidOperationException("SAP no devolvió las líneas de la salida.");
                    var materiales = lineas.EnumerateArray()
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
                    if (materiales.Length == 0) return (Materiales: materiales, ImporteDiario: (decimal?)null);

                    try
                    {
                        var asiento = await LeerAsientoAsync(_sap, doc.RootElement,
                            encabezado.Key, encabezado.Value.numero, inicio, cancellationToken);
                        return (Materiales: materiales, ImporteDiario: (decimal?)asiento.Neto);
                    }
                    catch (ConsultaDiarioException ex) when (ex.NoDisponible)
                    {
                        _logger.LogInformation("Importe contable pendiente para el folio SAP {Folio}: {Mensaje}", encabezado.Value.numero, ex.Message);
                        return (Materiales: materiales, ImporteDiario: (decimal?)null);
                    }
                    catch (ConsultaDiarioException ex)
                    {
                        throw new InvalidOperationException($"Folio SAP {encabezado.Value.numero}: {ex.Message}", ex);
                    }
                }
                finally { limite.Release(); }
            }));
            var importesPorLinea = new Dictionary<(int DocEntry, int Linea), decimal>();
            var foliosPendientes = 0;
            foreach (var (materiales, importeDiario) in detalles)
            {
                if (materiales.Length == 0) continue;
                filas.AddRange(materiales);
                var primera = materiales.MinBy(x => x.Linea)!;
                if (importeDiario.HasValue)
                    importesPorLinea.Add((primera.DocEntry, primera.Linea), importeDiario.Value);
                else
                    foliosPendientes++;
            }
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
                    CostoInventarioSap = x.StockPrice,
                    ImporteDiarioSap = importesPorLinea.TryGetValue((x.DocEntry, x.Linea), out var importe) ? importe : null,
                    ConsultadoUtc = momento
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
            return (registros.Count, foliosPendientes);
    }
    private async Task<(bool ok, string? response, string? error, int statusCode)> LeerSalidaConReintentoAsync(
        int docEntry, int documento, CancellationToken ct)
    {
        var esperas = new[] { 1, 3, 7 };
        for (var intento = 0; ; intento++)
        {
            ct.ThrowIfCancellationRequested();
            var respuesta = await _sap.GetAsync($"InventoryGenExits({docEntry})");
            ct.ThrowIfCancellationRequested();
            if (respuesta.ok && !string.IsNullOrWhiteSpace(respuesta.response)) return respuesta;

            var transitorio = respuesta.statusCode is 0 or 408 or 429 or 500 or 502 or 503 or 504;
            if (!transitorio || intento >= esperas.Length)
            {
                _logger.LogWarning("SAP no pudo leer el folio {Folio}, DocEntry {DocEntry}: {Motivo}",
                    documento, docEntry, DescribirFalloSap(respuesta.statusCode, respuesta.error));
                return respuesta;
            }

            _logger.LogWarning("Reintentando lectura SAP del folio {Folio}, DocEntry {DocEntry}, HTTP {Status}.",
                documento, docEntry, respuesta.statusCode);
            await Task.Delay(TimeSpan.FromSeconds(esperas[intento]), ct);
        }
    }

    private static string DescribirFalloSap(int status, string? error)
    {
        if (status != 0) return $"SAP respondió HTTP {status}.";
        var texto = error ?? "";
        if (texto.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            texto.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
            texto.Contains("tiempo de espera", StringComparison.OrdinalIgnoreCase) ||
            texto.Contains("canceled", StringComparison.OrdinalIgnoreCase))
            return "Se agotó el tiempo de conexión con SAP.";
        if (texto.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
            texto.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
            texto.Contains("certificado", StringComparison.OrdinalIgnoreCase))
            return "Falló la conexión segura con SAP.";
        if (texto.Contains("resolve", StringComparison.OrdinalIgnoreCase) ||
            texto.Contains("host is known", StringComparison.OrdinalIgnoreCase) ||
            texto.Contains("nombre o servicio", StringComparison.OrdinalIgnoreCase))
            return "No se pudo resolver el servidor SAP.";
        if (texto.Contains("refused", StringComparison.OrdinalIgnoreCase) ||
            texto.Contains("rechaz", StringComparison.OrdinalIgnoreCase))
            return "El servidor SAP rechazó la conexión.";
        return "No hubo respuesta HTTP de SAP. Revisa la conexión y el inicio de sesión del servicio.";
    }

    public sealed record Asiento(int Id, int? Numero, decimal Debe, decimal Haber)
    {
        public decimal Neto => Debe - Haber;
    }

    public sealed class ConsultaDiarioException(string mensaje, bool noDisponible = false) : Exception(mensaje)
    {
        public bool NoDisponible { get; } = noDisponible;
    }

    public static async Task<Asiento> ConsultarDiarioAsync(ISapServiceLayerClient sap, int docEntry,
        int documento, DateOnly fecha, CancellationToken ct)
    {
        using var salida = await LeerDiarioJsonAsync(sap, $"InventoryGenExits({docEntry})", "la salida", ct);
        return await LeerAsientoAsync(sap, salida.RootElement, docEntry, documento, fecha, ct);
    }

    private static async Task<Asiento> LeerAsientoAsync(ISapServiceLayerClient sap, JsonElement encabezado,
        int docEntry, int documento, DateOnly fecha, CancellationToken ct)
    {
        if (encabezado.ValueKind != JsonValueKind.Object || Int(encabezado, "DocEntry") != docEntry ||
            Int(encabezado, "DocNum") != documento || Date(encabezado, "DocDate") != fecha)
            throw new ConsultaDiarioException("La salida de SAP no coincide con el folio y la fecha guardados.");

        if (!encabezado.TryGetProperty("TransNum", out var transNum))
            throw new ConsultaDiarioException("SAP no devolvió el identificador del asiento para esta salida.");

        var transId = Int(encabezado, "TransNum");
        if (transId is null && transNum.ValueKind != JsonValueKind.Null)
            throw new ConsultaDiarioException("SAP devolvió un identificador de asiento inválido.");
        if (transId is null or <= 0)
            throw new ConsultaDiarioException("La salida no tiene un asiento disponible en SAP.", true);

        using var diario = await LeerDiarioJsonAsync(sap, $"JournalEntries({transId.Value})", "el asiento", ct);
        var asiento = diario.RootElement;
        if (asiento.ValueKind != JsonValueKind.Object || Int(asiento, "JdtNum") != transId)
            throw new ConsultaDiarioException("El asiento devuelto no coincide con el identificador de la salida.");
        if (!asiento.TryGetProperty("JournalEntryLines", out var lineas) || lineas.ValueKind != JsonValueKind.Array)
            throw new ConsultaDiarioException("SAP no devolvió las líneas del asiento.");

        // Debit y Credit del diario se expresan en moneda local.
        decimal debe = 0, haber = 0;
        var encontrada = false;
        foreach (var linea in lineas.EnumerateArray())
        {
            if (Text(linea, "AccountCode").Trim() != CuentaWip) continue;
            encontrada = true;
            debe += LeerImporteDiario(linea, "Debit");
            haber += LeerImporteDiario(linea, "Credit");
        }
        if (!encontrada)
            throw new ConsultaDiarioException($"El asiento no contiene líneas para la cuenta {CuentaWip}.", true);

        return new Asiento(transId.Value, Int(asiento, "Number"), debe, haber);
    }

    private static async Task<JsonDocument> LeerDiarioJsonAsync(ISapServiceLayerClient sap, string ruta, string recurso, CancellationToken ct)
    {
        var esperas = new[] { 1, 3, 7 };
        for (var intento = 0; ; intento++)
        {
            ct.ThrowIfCancellationRequested();
            var respuesta = await sap.GetAsync(ruta);
            ct.ThrowIfCancellationRequested();
            if (respuesta.ok && !string.IsNullOrWhiteSpace(respuesta.response))
            {
                try { return JsonDocument.Parse(respuesta.response); }
                catch (JsonException) { throw new ConsultaDiarioException($"SAP devolvió una respuesta inválida para {recurso}."); }
            }
            var transitorio = respuesta.statusCode is 0 or 408 or 429 or 500 or 502 or 503 or 504;
            if (!transitorio || intento >= esperas.Length)
                throw new ConsultaDiarioException($"SAP no pudo consultar {recurso}. {DescribirFalloSap(respuesta.statusCode, respuesta.error)}");
            await Task.Delay(TimeSpan.FromSeconds(esperas[intento]), ct);
        }
    }

    private static decimal LeerImporteDiario(JsonElement objeto, string propiedad) =>
        decimal.TryParse(Text(objeto, propiedad), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            ? n : throw new ConsultaDiarioException($"El asiento contiene un importe {propiedad} inválido.");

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
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var property) &&
            property.ValueKind != JsonValueKind.Null ? property.ToString() : "";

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
