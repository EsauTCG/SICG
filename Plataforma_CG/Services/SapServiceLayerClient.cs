using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Plataforma_CG.Data;
using Plataforma_CG.Models;
using Plataforma_CG.ViewModels;
using System.Data;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Plataforma_CG.Services
{
    public class SapServiceLayerClient : ISapServiceLayerClient
    {

        private readonly AppDbContext _context; // <- Aquí es donde se define
        private readonly HttpClient _httpClient;
        private readonly IConfiguration _config;
        private readonly SemaphoreSlim _loginGate = new(1, 1);
        private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;
        private readonly SemaphoreSlim _refaccionesCacheGate = new(1, 1);
        private readonly SemaphoreSlim _almacenesCacheGate = new(1, 1);

        private const string RefaccionesCacheKey = "SapRefacciones_Consumibles_v1";
        private const string AlmacenesConsumiblesCacheKey = "SapRefacciones_Almacenes_v1";
        private static readonly TimeSpan RefaccionesCacheTtl = TimeSpan.FromMinutes(5);

        //public SapServiceLayerClient(HttpClient httpClient, IConfiguration config)
        //{
        //    _httpClient = httpClient;
        //    _config = config;

        //}


        public async Task<(bool ok, string? error)> EnsureLoginAsync()
        {
            try
            {
                if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                    await LoginAsync();

                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.GetBaseException().Message);
            }
        }

        private static bool EsSesionSapExpirada(
            HttpStatusCode statusCode,
            string? response)
        {
            var texto = response ?? string.Empty;

            return statusCode == HttpStatusCode.Unauthorized ||
                   texto.Contains("\"code\":301", StringComparison.OrdinalIgnoreCase) ||
                   texto.Contains("\"code\": 301", StringComparison.OrdinalIgnoreCase) ||
                   texto.Contains(
                       "Invalid session or session already timeout",
                       StringComparison.OrdinalIgnoreCase) ||
                   texto.Contains(
                       "Invalid session",
                       StringComparison.OrdinalIgnoreCase);
        }

        private async Task ForzarLoginAsync()
        {
            _httpClient.DefaultRequestHeaders.Remove("Cookie");
            await LoginAsync();
        }

        public async Task<(bool ok, string response, string? error)> PostJsonAsync(
            string relativeUrl,
            string json)
        {
            try
            {
                var url = (relativeUrl ?? "").Trim();

                if (!Uri.IsWellFormedUriString(url, UriKind.Absolute))
                    url = url.TrimStart('/');

                for (var intento = 0; intento < 2; intento++)
                {
                    var (loginOk, loginError) = await EnsureLoginAsync();

                    if (!loginOk)
                        return (false, "", loginError);

                    using var content = new StringContent(
                        json ?? "",
                        Encoding.UTF8,
                        "application/json");

                    using var resp = await _httpClient.PostAsync(url, content);
                    var body = await resp.Content.ReadAsStringAsync();

                    if (intento == 0 && EsSesionSapExpirada(resp.StatusCode, body))
                    {
                        await ForzarLoginAsync();
                        continue;
                    }

                    if (!resp.IsSuccessStatusCode)
                    {
                        return (
                            false,
                            body,
                            $"SAP SL {(int)resp.StatusCode} {resp.ReasonPhrase}");
                    }

                    return (true, body, null);
                }

                return (
                    false,
                    "",
                    "No fue posible restablecer la sesión de SAP Service Layer.");
            }
            catch (Exception ex)
            {
                return (false, "", ex.GetBaseException().Message);
            }
        }


        public SapServiceLayerClient(
            HttpClient httpClient,
            IConfiguration config,
            AppDbContext context,
            Microsoft.Extensions.Caching.Memory.IMemoryCache cache)
        {
            _httpClient = httpClient;
            _config = config;
            _context = context;
            _cache = cache;
        }

        // Devuelve los consumibles de SAP usando un caché en memoria (5 min) para no
        // golpear SAP repetidamente entre vista previa y sincronización.
        public Task<List<CatalogoSkuSapViewmodel>> ObtenerRefaccionesCacheAsync()
            => ObtenerRefaccionesCacheAsync(false);

        private async Task<List<CatalogoSkuSapViewmodel>> ObtenerRefaccionesCacheAsync(bool forzar)
        {
            if (!forzar && _cache.TryGetValue(RefaccionesCacheKey, out var cached)
                         && cached is List<CatalogoSkuSapViewmodel> listaCache)
            {
                return listaCache;
            }

            await _refaccionesCacheGate.WaitAsync();
            try
            {
                if (!forzar && _cache.TryGetValue(RefaccionesCacheKey, out cached)
                             && cached is List<CatalogoSkuSapViewmodel> listaCache2)
                {
                    return listaCache2;
                }

                var items = await ObtenerRefaccionesAsync();

                _cache.Set(RefaccionesCacheKey, items, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = RefaccionesCacheTtl
                });

                return items;
            }
            finally
            {
                _refaccionesCacheGate.Release();
            }
        }

        // Invalida el caché de consumibles (se llama al terminar una sincronización real).
        public void InvalidarCacheRefacciones()
        {
            _cache.Remove(RefaccionesCacheKey);
            _cache.Remove(AlmacenesConsumiblesCacheKey);
        }

        // Caché de existencias por almacén (ItemWarehouseInfoCollection).
        public async Task<List<CatalogoSkuSapViewmodel>> ObtenerAlmacenesRefaccionesCacheAsync(bool forzar = false)
        {
            if (!forzar && _cache.TryGetValue(AlmacenesConsumiblesCacheKey, out var cached)
                         && cached is List<CatalogoSkuSapViewmodel> listaCache)
            {
                return listaCache;
            }

            await _almacenesCacheGate.WaitAsync();
            try
            {
                if (!forzar && _cache.TryGetValue(AlmacenesConsumiblesCacheKey, out cached)
                             && cached is List<CatalogoSkuSapViewmodel> listaCache2)
                {
                    return listaCache2;
                }

                var items = await ObtenerAlmacenesRefaccionesAsync();

                _cache.Set(AlmacenesConsumiblesCacheKey, items, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = RefaccionesCacheTtl
                });

                return items;
            }
            finally
            {
                _almacenesCacheGate.Release();
            }
        }

        // =========================
        // 🔹 Login al Service Layer
        // =========================
        public async Task LoginAsync()
        {
            await _loginGate.WaitAsync();

            try
            {
                var settings = _config.GetSection("SapServiceLayer");
                var baseUrl = (settings["BaseUrl"] ?? "").TrimEnd('/');

                if (string.IsNullOrWhiteSpace(baseUrl))
                    throw new InvalidOperationException(
                        "No está configurado SapServiceLayer:BaseUrl.");

                var payload = new
                {
                    UserName = settings["UserName"],
                    Password = settings["Password"],
                    CompanyDB = settings["CompanyDB"]
                };

                var json = JsonSerializer.Serialize(payload);

                using var content = new StringContent(
                    json,
                    Encoding.UTF8,
                    "application/json");

                using var response = await _httpClient.PostAsync(
                    $"{baseUrl}/Login",
                    content);

                var body = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException(
                        $"No fue posible iniciar sesión en SAP Service Layer. " +
                        $"HTTP {(int)response.StatusCode}. {body}");
                }

                if (!response.Headers.TryGetValues("Set-Cookie", out var cookies))
                {
                    throw new InvalidOperationException(
                        "SAP Service Layer no devolvió la cookie B1SESSION.");
                }

                var sessionCookie = cookies.FirstOrDefault(c =>
                    c.StartsWith("B1SESSION", StringComparison.OrdinalIgnoreCase));

                var routeCookie = cookies.FirstOrDefault(c =>
                    c.StartsWith("ROUTEID", StringComparison.OrdinalIgnoreCase));

                if (string.IsNullOrWhiteSpace(sessionCookie))
                {
                    throw new InvalidOperationException(
                        "SAP Service Layer no devolvió una B1SESSION válida.");
                }

                var cookie = sessionCookie.Split(';')[0];

                if (!string.IsNullOrWhiteSpace(routeCookie))
                    cookie += "; " + routeCookie.Split(';')[0];

                _httpClient.DefaultRequestHeaders.Remove("Cookie");
                _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
                    "Cookie",
                    cookie);
            }
            finally
            {
                _loginGate.Release();
            }
        }

        private async Task<HttpResponseMessage> GetWithReLoginAsync(string url, int? maxPageSize = null)
        {
            for (var intento = 0; intento < 2; intento++)
            {
                var (loginOk, loginError) = await EnsureLoginAsync();

                if (!loginOk)
                    throw new InvalidOperationException(loginError);

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (maxPageSize.HasValue && maxPageSize.Value > 0)
                    request.Headers.TryAddWithoutValidation("Prefer", $"odata.maxpagesize={maxPageSize.Value}");

                var response = await _httpClient.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();

                if (intento == 0 && EsSesionSapExpirada(response.StatusCode, body))
                {
                    response.Dispose();
                    await ForzarLoginAsync();
                    continue;
                }

                return response;
            }

            throw new InvalidOperationException(
                "No fue posible restablecer la sesión de SAP Service Layer.");
        }

        private static int ObtenerTamanoPaginaAplicado(
            HttpResponseMessage response,
            int solicitado,
            int recibidos)
        {
            if (response.Headers.TryGetValues("Preference-Applied", out var preferencias))
            {
                foreach (var preferencia in preferencias)
                    foreach (var parte in preferencia.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var valor = parte.Trim();
                        const string clave = "odata.maxpagesize=";
                        if (valor.StartsWith(clave, StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(valor[clave.Length..], out var aplicado) && aplicado > 0)
                            return aplicado;
                    }
            }

            // SAP suele ignorar Prefer y usar su página predeterminada de 20.
            // Al detectar una primera página menor al tamaño pedido, se adopta
            // ese tamaño para seguir paginando sin perder resultados.
            return recibidos > 0 && recibidos < solicitado ? recibidos : solicitado;
        }




        //======================================
        // OBTIENE CLIENTES (BUSINESSPARTNERS) DE SAP
        //======================================


        public async Task<List<ClienteViewModel>> ObtenerTodosClientesAsync()
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var clientes = new List<ClienteViewModel>();
            int skip = 0;
            int batchSize = 1; // tamaño máximo recomendado por SAP
            bool moreRecords = true;

            while (moreRecords)
            {
                var url = $"{settings["BaseUrl"]}/BusinessPartners?$filter=CardType eq 'C'&$select=CardCode,CardName&$top={batchSize}&$skip={skip}";
                //var response = await _httpClient.GetAsync(url);
                var response = await GetWithReLoginAsync(url);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("value", out var value))
                    break;

                var batch = value.EnumerateArray()
                    .Select(x => new ClienteViewModel
                    {
                        CardCode = x.GetProperty("CardCode").GetString(),
                        CardName = x.GetProperty("CardName").GetString()
                    })
                    .ToList();

                if (!batch.Any())
                    break;

                clientes.AddRange(batch);
                skip += batch.Count;

                moreRecords = batch.Count == batchSize;
            }

            return clientes;
        }

        //======================================
        // BUSQUEDA FILTRADA POR NOMBRE PARA AUTOCOMPLETADO
        //======================================

        //https://172.120.80.3:50000/b1s/v1/BusinessPartners? TESTEAR EN POSTMAN EL CATALOGO DE CLIENTES


        public async Task<List<ClienteViewModel>> BuscarClientesPorNombreAsync(string term)
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var baseUrl = settings["BaseUrl"].TrimEnd('/');

            var filtro = term.Replace("'", "''");

            // 1️⃣ Traer clientes que coincidan con el término
            var url = $"{baseUrl}/BusinessPartners" +
                $"?$filter=CardType eq 'C' and (contains(CardName,'{filtro}') or contains(CardForeignName,'{filtro}'))" +
                "&$select=CardCode,CardName,CardForeignName,CreditLimit,CurrentAccountBalance,OpenDeliveryNotesBalance,OpenOrdersBalance";

            //var response = await _httpClient.GetAsync(url);
            var response = await GetWithReLoginAsync(url);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            var clientes = new List<ClienteViewModel>();

            if (doc.RootElement.TryGetProperty("value", out var value))
            {
                foreach (var x in value.EnumerateArray())
                {
                    string cardCode = x.GetProperty("CardCode").GetString();

                    decimal entregas = x.TryGetProperty("OpenDeliveryNotesBalance", out var dnotes) ? dnotes.GetDecimal() : 0;
                    decimal pedidos = x.TryGetProperty("OpenOrdersBalance", out var orders) ? orders.GetDecimal() : 0;

                    // 2️⃣ Traer saldo vencido de facturas
                    decimal saldoVencido = 0;
                    try
                    {
                        string hoy = DateTime.Today.ToString("yyyy-MM-dd");
                        var facturasUrl = $"{baseUrl}/Invoices?" +
                            $"$filter=CardCode eq '{cardCode}' and DocTotal gt PaidToDate and DocDueDate lt '{hoy}'&" +
                            "$select=DocTotal,PaidToDate";

                        var facturasResponse = await _httpClient.GetAsync(facturasUrl);
                        facturasResponse.EnsureSuccessStatusCode();
                        var facturasJson = await facturasResponse.Content.ReadAsStringAsync();
                        using var facturasDoc = JsonDocument.Parse(facturasJson);

                        if (facturasDoc.RootElement.TryGetProperty("value", out var facturasArray))
                        {
                            foreach (var f in facturasArray.EnumerateArray())
                            {
                                var docTotal = f.GetProperty("DocTotal").GetDecimal();
                                var paidToDate = f.GetProperty("PaidToDate").GetDecimal();
                                saldoVencido += docTotal - paidToDate;
                            }
                        }
                    }
                    catch
                    {
                        saldoVencido = 0;
                    }

                    clientes.Add(new ClienteViewModel
                    {
                        CardCode = cardCode,
                        CardName = x.GetProperty("CardName").GetString(),
                        CardFName = x.TryGetProperty("CardForeignName", out var fname) ? fname.GetString() : string.Empty,
                        CreditLimit = x.TryGetProperty("CreditLimit", out var credito) ? credito.GetDecimal() : 0,
                        CurrentAccountBalance = x.TryGetProperty("CurrentAccountBalance", out var saldo) ? saldo.GetDecimal() : 0,
                        TotalPendiente = entregas + pedidos,
                        SaldoVencido = saldoVencido // 🔹 Nuevo campo agregado
                    });
                }
            }

            return clientes;
        }


        //======================================
        // BUSCAS CATALOGO DE ARTICULOS DESDE SAP
        //======================================

        //https://localhost:7171/Pedidos/BuscarProductosAutocomplete?term=N023

        //public async Task<List<ProductoViewModel>> BuscarProductosAsync(string term)
        //{
        //    if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
        //        await LoginAsync();

        //    var settings = _config.GetSection("SapServiceLayer");

        //    // Buscar por ItemCode o ItemName con similitud
        //    var filter = $"contains(ItemCode,'{term}') or contains(ItemName,'{term}')";
        //    var url = $"{settings["BaseUrl"]}/Items?$select=ItemCode,ItemName&$filter={filter}&$top=20";

        //    //var response = await _httpClient.GetAsync(url);
        //    var response = await GetWithReLoginAsync(url);
        //    response.EnsureSuccessStatusCode();

        //    var json = await response.Content.ReadAsStringAsync();
        //    using var doc = JsonDocument.Parse(json);

        //    if (!doc.RootElement.TryGetProperty("value", out var value))
        //        return new List<ProductoViewModel>();

        //    return value.EnumerateArray()
        //        .Select(x => new ProductoViewModel
        //        {
        //            ItemCode = x.GetProperty("ItemCode").GetString(),
        //            ItemName = x.GetProperty("ItemName").GetString()
        //        })
        //        .ToList();
        //}



        //public async Task<List<ProductoViewModel>> BuscarProductosAsync(string term)
        //{
        //    term = (term ?? "").Trim();
        //    if (term.Length < 1)
        //        return new List<ProductoViewModel>();

        //    // Buscar por ProductoCodigo o ProductoNombre con similitud (TOP 20)
        //    var query = _context.ArticuloSap.AsNoTracking()
        //        // opcional: excluir "(SIN MASTER)" si aplicaba esa regla en SAP
        //        //.Where(a => a.U_MASTER == null || a.U_MASTER != "(SIN MASTER)")
        //        .Where(a =>
        //            (a.ProductoCodigo != null && a.ProductoCodigo.Contains(term)) ||
        //            (a.ProductoNombre != null && a.ProductoNombre.Contains(term))
        //        )
        //        // prioriza los que empiezan con el término, luego ordena por código
        //        .OrderByDescending(a => a.ProductoCodigo.StartsWith(term))
        //        .ThenByDescending(a => a.ProductoNombre.StartsWith(term))
        //        .ThenBy(a => a.ProductoCodigo)
        //        .Take(20);

        //    var lista = await query
        //        .Select(a => new ProductoViewModel
        //        {
        //            ItemCode = a.ProductoCodigo,
        //            ItemName = a.ProductoNombre
        //        })
        //        .ToListAsync();

        //    return lista;
        //}


        public async Task<List<ProductoViewModel>> BuscarProductosAsync(string term)
        {
            term = (term ?? "").Trim();
            if (term.Length < 1)
                return new List<ProductoViewModel>();

            // Buscar por ProductoCodigo o ProductoNombre con similitud (TOP 20)
            var query = _context.ArticuloSap.AsNoTracking()
                //.Where(a => a.U_MASTER == null || a.U_MASTER != "(SIN MASTER)")
                .Where(a =>
                    (a.ProductoCodigo != null && a.ProductoCodigo.Contains(term)) ||
                    (a.ProductoNombre != null && a.ProductoNombre.Contains(term))
                )
                .OrderByDescending(a => a.ProductoCodigo.StartsWith(term))
                .ThenByDescending(a => a.ProductoNombre.StartsWith(term))
                .ThenBy(a => a.ProductoCodigo)
                .Take(20);

            var lista = await query
                .Select(a => new ProductoViewModel
                {
                    ItemCode = a.ProductoCodigo,
                    ItemName = a.ProductoNombre,

                    // 👇 AQUÍ ES LA CLAVE:
                    // Usa U_KilosCaja, NO KilosCaja
                    // Si U_KilosCaja es decimal? (nullable), usa ?? 0m
                    KilosCaja = a.U_KilosCaja ?? 0m
                    // Si U_KilosCaja es decimal normal (no admite ??), deja solo:
                    // KilosCaja = a.U_KilosCaja
                })
                .ToListAsync();

            return lista;
        }







        //======================================
        // OBTIENES PROPIEDADES DE DOCUMENTACION EN CLIENTES SAP
        //======================================

        //https://localhost:7171/Pedidos/ObtenerPropiedadesCliente?cardCode=C000001

        public async Task<List<ClientePropiedadViewModel>> ObtenerPropiedadesClienteAsync(string cardCode)
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var baseUrl = settings["BaseUrl"].TrimEnd('/');

            var url = $"{baseUrl}/BusinessPartners('{cardCode}')";
            //var response = await _httpClient.GetAsync(url);
            var response = await GetWithReLoginAsync(url);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            var propiedades = new List<ClientePropiedadViewModel>();

            // 🔹 Diccionario de alias
            var nombres = new Dictionary<string, string>
                {
 { "Properties1", "Carta libre de EEB" },
 { "Properties2", "Carta libre de clembuterol" },
 { "Properties3", "Microbiologicos" },
 { "Properties4", "Constancia de limpieza" },
 { "Properties5", "Certificacion de desinfeccion" },
 { "Properties6", "Ficha tecnica" },
 { "Properties7", "Carta garantia" },
 { "Properties8", "Carta libre de residuos toxicos" },
 { "Properties9", "Aviso de movilizacion" },
 { "Properties10", "Hoja de trabajo" },
 { "Properties11", "Orden de compra" },
 { "Properties12", "Certificado de desinfeccion y fumigacion" },
 { "Properties13", "Factura" },
 { "Properties14", "Aviso de movilizacion tif y hoja de trabajo" },
 { "Properties15", "Certificado de calidad" },                    
 // agrega más según tu configuración en SAP
                };

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.StartsWith("Properties"))
                {
                    var valorStr = prop.Value.GetString()?.Trim().ToUpper();
                    if (valorStr == "TYES" || valorStr == "Y" || valorStr == "TRUE")
                    {
                        propiedades.Add(new ClientePropiedadViewModel
                        {
                            Nombre = nombres.ContainsKey(prop.Name)
                                        ? nombres[prop.Name]               // usa alias del diccionario
                                        : prop.Name.Replace("Properties", "Grupo"), // fallback
                            Valor = true
                        });
                    }
                }
                else if (prop.Name.StartsWith("U_"))
                {
                    var valorStr = prop.Value.GetString()?.Trim().ToUpper();
                    if (valorStr == "Y" || valorStr == "TRUE" || valorStr == "S")
                    {
                        propiedades.Add(new ClientePropiedadViewModel
                        {
                            Nombre = prop.Name.Substring(2),
                            Valor = true
                        });
                    }
                }
            }

            return propiedades;
        }


        //https://localhost:7171/Comercial/ObtenerVendedorCliente?cardCode=C000025

        //======================================
        // DEVUELVE EL ID DEL VENDEDOR DE UN CLIENTE SAP
        //======================================


        public async Task<int?> ObtenerVendedorClienteAsync(string cardCode)
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var baseUrl = settings["BaseUrl"].TrimEnd('/');

            var url = $"{baseUrl}/BusinessPartners('{cardCode}')?$select=SalesPersonCode";
            //var response = await _httpClient.GetAsync(url);
            var response = await GetWithReLoginAsync(url);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("SalesPersonCode", out var vendedorProp))
                return vendedorProp.GetInt32();

            return null; // No tiene vendedor asignado
        }


        //======================================
        // DEVUELVE EL NOMBRE DEL VENDEDOR A PARTIR DE UN ID
        //======================================

        public async Task<string> ObtenerNombreVendedorAsync(int vendedorId)
        {
            if (vendedorId <= 0)
                return "Vendedor no asignado";

            var settings = _config.GetSection("SapServiceLayer");
            var baseUrl = settings["BaseUrl"].TrimEnd('/');

            var url = $"{baseUrl}/SalesPersons({vendedorId})?$select=SalesEmployeeName";
            //var response = await _httpClient.GetAsync(url);
            var response = await GetWithReLoginAsync(url);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("SalesEmployeeName", out var nombreProp))
                return nombreProp.GetString() ?? "Vendedor no asignado";

            return "Vendedor no asignado";
        }

        //======================================
        // OBTENER DIRECCIONES DEL CLIENTE DESDE SAP
        //======================================
        //https://localhost:7171/Comercial/ObtenerDireccionesCliente?cardCode=C000001
        public async Task<List<string>> ObtenerDireccionesClienteAsync(string cardCode)
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var baseUrl = _config["SapServiceLayer:BaseUrl"].TrimEnd('/');
            var url = $"{baseUrl}/BusinessPartners('{cardCode}')";
            //var response = await _httpClient.GetAsync(url);
            var response = await GetWithReLoginAsync(url);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            var direcciones = new List<string>();

            // Revisamos BPAddresses
            if (doc.RootElement.TryGetProperty("BPAddresses", out JsonElement bpAddresses) && bpAddresses.ValueKind == JsonValueKind.Array)
            {
                foreach (var addr in bpAddresses.EnumerateArray())
                {
                    if (addr.TryGetProperty("AddressName", out JsonElement name))
                    {
                        var valor = name.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(valor))
                            direcciones.Add(valor);
                    }
                }
            }

            return direcciones;
        }

        //// =========================
        //// 🔹 Obtener precio por cliente/artículo
        //// =========================

        ////https://localhost:7171/Comercial/ObtenerPrecioArticuloCliente?cardCode=C000025&itemCode=N023
        //public async Task<ProductoViewModel?> ObtenerPrecioArticuloPorClienteAsync(string cardCode, string itemCode)
        //{
        //    if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
        //        await LoginAsync();

        //    var settings = _config.GetSection("SapServiceLayer");

        //    // 1️⃣ Obtener PriceList del cliente
        //    var clienteUrl = $"{settings["BaseUrl"]}/BusinessPartners('{cardCode}')?$select=PriceListNum";
        //    var clienteResponse = await _httpClient.GetAsync(clienteUrl);
        //    clienteResponse.EnsureSuccessStatusCode();
        //    var clienteJson = await clienteResponse.Content.ReadAsStringAsync();
        //    using var clienteDoc = JsonDocument.Parse(clienteJson);

        //    if (!clienteDoc.RootElement.TryGetProperty("PriceListNum", out var priceListNumProp))
        //        return null;

        //    var priceListNum = priceListNumProp.GetInt32();

        //    // 2️⃣ Obtener artículo completo (incluye ItemPrices y U_KilosCaja)
        //    var itemUrl = $"{settings["BaseUrl"]}/Items('{Uri.EscapeDataString(itemCode)}')";
        //    var itemResponse = await _httpClient.GetAsync(itemUrl);
        //    itemResponse.EnsureSuccessStatusCode();

        //    var itemJson = await itemResponse.Content.ReadAsStringAsync();
        //    using var itemDoc = JsonDocument.Parse(itemJson);

        //    string code = itemDoc.RootElement.GetProperty("ItemCode").GetString();
        //    string name = itemDoc.RootElement.GetProperty("ItemName").GetString();
        //    decimal price = 0;
        //    decimal kilosCaja = 0;

        //    // 🔹 Obtener U_KilosCaja si existe
        //    if (itemDoc.RootElement.TryGetProperty("U_KilosCaja", out var kilosProp))
        //        kilosCaja = kilosProp.GetDecimal();

        //    // 3️⃣ Buscar el precio en la lista correcta
        //    if (itemDoc.RootElement.TryGetProperty("ItemPrices", out var pricesArray) && pricesArray.ValueKind == JsonValueKind.Array)
        //    {
        //        foreach (var p in pricesArray.EnumerateArray())
        //        {
        //            if (p.GetProperty("PriceList").GetInt32() == priceListNum)
        //            {
        //                price = p.GetProperty("Price").GetDecimal();
        //                break;
        //            }
        //        }
        //    }

        //    return new ProductoViewModel
        //    {
        //        ItemCode = code,
        //        ItemName = name,
        //        Precio = price,
        //        KilosCaja = kilosCaja // 🔹 Nuevo campo agregado
        //    };
        //}



        // =========================
        // 🔹 Obtener precio por cliente/artículo (LOCAL)
        // =========================
        public async Task<ProductoViewModel?> ObtenerPrecioArticuloPorClienteAsync(string cardCode, string itemCode)
        {
            // Normaliza claves
            var cli = (cardCode ?? "").Trim().ToUpper();
            var code = (itemCode ?? "").Trim().ToUpper();

            if (string.IsNullOrWhiteSpace(cli) || string.IsNullOrWhiteSpace(code))
                return null;

            // 1) Artículo (nombre y kilos/caja) desde ArticuloSap
            var art = await _context.ArticuloSap
                .AsNoTracking()
                .Where(a => a.ProductoCodigo == code)
                .Select(a => new { a.ProductoNombre, a.U_KilosCaja })
                .FirstOrDefaultAsync();

            if (art == null)
                return null; // no existe localmente el SKU

            // 2) Precio específico del cliente desde CatalogoPrecioSap
            var precioRow = await _context.CatalogoPrecioSap
                .AsNoTracking()
                .Where(p => p.ProductoCodigo == code && p.Cliente == cli)
                .OrderByDescending(p => p.FechaModificacion)   // toma el más reciente
                .FirstOrDefaultAsync();

            var precio = precioRow?.Precio ?? 0m;

            return new ProductoViewModel
            {
                ItemCode = code,
                ItemName = art.ProductoNombre ?? "",
                Precio = precio,
                KilosCaja = art.U_KilosCaja ?? 0m
            };
        }




        // =========================
        // 🔹 Obtener facturas con SKUs reales
        // =========================
        public async Task<List<DocumentoVentaViewModel>> GetInvoicesAll(string cardCode)
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var facturas = new List<DocumentoVentaViewModel>();
            var baseUrl = _config["SapServiceLayer:BaseUrl"].TrimEnd('/');

            // 🔹 Rango: 1 de enero del año pasado → hoy (ajústalo a tu gusto)
            var fechaInicio = new DateTime(DateTime.Today.Year - 1, 1, 1);
            var fechaFin = DateTime.Today;

            // B1 SL acepta fechas entre comillas: 'YYYY-MM-DD'
            string fi = fechaInicio.ToString("yyyy-MM-dd");
            string ff = fechaFin.ToString("yyyy-MM-dd");

            int skip = 0;
            const int batchSize = 1; // 100–500 va bien

            while (true)
            {
                // Cabeceras (sin expand). Select solo lo que necesitas.
                var url =
                    $"{baseUrl}/Invoices?" +
                    $"$filter=CardCode eq '{cardCode}' and DocDate ge '{fi}' and DocDate le '{ff}' " +
                    "&$select=DocEntry,DocDate,CardCode" +
                    "&$orderby=DocDate asc, DocEntry asc " +
                    $"&$skip={skip}&$top={batchSize}";

                var resp = await GetWithReLoginAsync(url);
                if (!resp.IsSuccessStatusCode)
                {
                    var err = await resp.Content.ReadAsStringAsync();
                    throw new Exception($"SAP Error {resp.StatusCode}: {err}");
                }

                var json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("value", out var value) || value.GetArrayLength() == 0)
                    break;

                foreach (var inv in value.EnumerateArray())
                {
                    int docEntry = inv.GetProperty("DocEntry").GetInt32();
                    var docDate = inv.GetProperty("DocDate").GetDateTime();
                    var card = inv.GetProperty("CardCode").GetString() ?? cardCode;

                    // 🔹 Llamada por documento para obtener las líneas
                    var linesUrl = $"{baseUrl}/Invoices({docEntry})?$select=DocumentLines";
                    var linesResp = await GetWithReLoginAsync(linesUrl);
                    if (!linesResp.IsSuccessStatusCode)
                    {
                        var err = await linesResp.Content.ReadAsStringAsync();
                        throw new Exception($"SAP Lines Error {linesResp.StatusCode}: {err}");
                    }

                    var linesJson = await linesResp.Content.ReadAsStringAsync();
                    using var linesDoc = JsonDocument.Parse(linesJson);

                    if (linesDoc.RootElement.TryGetProperty("DocumentLines", out var lines) &&
                        lines.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var line in lines.EnumerateArray())
                        {
                            string sku = line.TryGetProperty("ItemCode", out var skuProp) && skuProp.ValueKind != JsonValueKind.Null
                                ? skuProp.GetString() ?? ""
                                : "";

                            decimal kilos = line.TryGetProperty("Quantity", out var qty) && qty.ValueKind != JsonValueKind.Null
                                ? qty.GetDecimal()
                                : 0m;

                            int lineNum = line.TryGetProperty("LineNum", out var ln) && ln.ValueKind != JsonValueKind.Null
                                ? ln.GetInt32()
                                : 0;

                            facturas.Add(new DocumentoVentaViewModel
                            {
                                DocEntry = docEntry,
                                DocDate = docDate,
                                CardCode = card,
                                SKU = sku,
                                Kilos = Math.Round(kilos, 2, MidpointRounding.AwayFromZero),
                                LineNum = lineNum
                            });
                        }
                    }
                }

                skip += batchSize;
            }

            return facturas;
        }

        // ===========================================================================
        // 🔹 Obtener facturas con SKUs reales SIN FILTRAR CLIENTES
        // ===========================================================================
        public async Task<List<DocumentoVentaViewModel>> GetInvoicesAllAsync(
         DateTime? desde = null, DateTime? hasta = null)
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var baseUrl = _config["SapServiceLayer:BaseUrl"].TrimEnd('/');
            var facturas = new List<DocumentoVentaViewModel>();

            // Rango por defecto: desde 2000-01-01 a hoy (ajústalo a tu gusto)
            var d1 = (desde ?? new DateTime(2000, 1, 1)).ToString("yyyy-MM-dd");
            var d2 = (hasta ?? DateTime.Today).ToString("yyyy-MM-dd");

            int skip = 0;
            const int batchSize = 200; // sube de 1 a algo sano (100–500)

            while (true)
            {
                var url =
                    $"{baseUrl}/Invoices?" +
                    $"$filter=DocDate ge '{d1}' and DocDate le '{d2}' " +
                    "&$select=DocEntry,DocDate,CardCode" +
                    "&$orderby=DocEntry asc " +
                    $"&$skip={skip}&$top={batchSize}";

                var resp = await GetWithReLoginAsync(url);
                if (!resp.IsSuccessStatusCode)
                {
                    var err = await resp.Content.ReadAsStringAsync();
                    throw new Exception($"SAP Error {resp.StatusCode}: {err}");
                }

                var json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.GetArrayLength() == 0)
                    break;

                foreach (var inv in arr.EnumerateArray())
                {
                    int docEntry = inv.GetProperty("DocEntry").GetInt32();
                    var docDate = inv.GetProperty("DocDate").GetDateTime();
                    var card = inv.TryGetProperty("CardCode", out var cc) && cc.ValueKind == JsonValueKind.String ? cc.GetString() ?? "" : "";

                    // Líneas del documento
                    var linesUrl = $"{baseUrl}/Invoices({docEntry})?$select=DocumentLines";
                    var linesResp = await GetWithReLoginAsync(linesUrl);
                    linesResp.EnsureSuccessStatusCode();

                    var linesJson = await linesResp.Content.ReadAsStringAsync();
                    using var linesDoc = JsonDocument.Parse(linesJson);

                    if (linesDoc.RootElement.TryGetProperty("DocumentLines", out var lines) &&
                        lines.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var line in lines.EnumerateArray())
                        {
                            string sku = line.TryGetProperty("ItemCode", out var skuProp) && skuProp.ValueKind == JsonValueKind.String
                                ? skuProp.GetString() ?? ""
                                : "";
                            decimal kilos = line.TryGetProperty("Quantity", out var qty) && qty.ValueKind == JsonValueKind.Number
                                ? qty.GetDecimal()
                                : 0m;
                            int lineNum = line.TryGetProperty("LineNum", out var ln) && ln.ValueKind == JsonValueKind.Number
                                ? ln.GetInt32()
                                : 0;

                            facturas.Add(new DocumentoVentaViewModel
                            {
                                DocEntry = docEntry,
                                DocDate = docDate,
                                CardCode = card,
                                SKU = sku,
                                Kilos = Math.Round(kilos, 2, MidpointRounding.AwayFromZero),
                                LineNum = lineNum
                            });
                        }
                    }
                }

                skip += batchSize;
                if (arr.GetArrayLength() < batchSize) break;
            }

            return facturas;
        }



        //===================================================
        //🔹 SINCRONIZADOR DE FACTURAS DE CLIENTE A SQL LOCAL
        //===================================================
        //public async Task<int> SincronizarInvoicesClienteAsync(string cardCode, string sqlConnectionString)
        //{
        //    // 1) Traer del SAP (tu método optimizado con $expand y LineNum)
        //    var list = await GetInvoicesAll(cardCode); // devuelve List<DocumentoVentaDto>

        //    // 2) Armar DataTable para TVP
        //    var tvp = new DataTable();
        //    tvp.Columns.Add("sap_doc_entry", typeof(int));
        //    tvp.Columns.Add("sap_line_num", typeof(int));
        //    tvp.Columns.Add("card_code", typeof(string));
        //    tvp.Columns.Add("sku", typeof(string));
        //    tvp.Columns.Add("kilos", typeof(decimal));
        //    tvp.Columns.Add("doc_date", typeof(DateTime));

        //    foreach (var x in list)
        //    {
        //        var row = tvp.NewRow();
        //        row["sap_doc_entry"] = x.DocEntry;
        //        row["sap_line_num"] = x.LineNum;
        //        row["card_code"] = x.CardCode ?? cardCode;
        //        row["sku"] = x.SKU ?? "";
        //        row["kilos"] = Math.Round(x.Kilos, 4, MidpointRounding.AwayFromZero);
        //        row["doc_date"] = x.DocDate.Date;
        //        tvp.Rows.Add(row);
        //    }

        //    // 3) Ejecutar SP con TVP (upsert + rebuild)
        //    using var con = new SqlConnection(sqlConnectionString);
        //    await con.OpenAsync();

        //    using var cmd = new SqlCommand("dbo.Invoices_UpsertAndRebuild", con)
        //    {
        //        CommandType = CommandType.StoredProcedure
        //    };
        //    cmd.Parameters.Add(new SqlParameter("@CardCode", SqlDbType.NVarChar, 50) { Value = cardCode });
        //    var p = cmd.Parameters.AddWithValue("@Lote", tvp);
        //    p.SqlDbType = SqlDbType.Structured;
        //    p.TypeName = "dbo.TvpInvoiceLine";

        //    var affected = await cmd.ExecuteNonQueryAsync();
        //    return affected; // filas afectadas en total (orientativo)
        //}






        // =========================
        // 🔹 Obtener notas de crédito con SKUs reales
        // =========================
        //private async Task<List<DocumentoVentaViewModel>> GetCreditNotes(string cardCode)
        //{
        //    if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
        //        await LoginAsync();

        //    var baseUrl = _config["SapServiceLayer:BaseUrl"].TrimEnd('/');
        //    var url = $"{baseUrl}/CreditNotes?$filter=CardCode eq '{Uri.EscapeDataString(cardCode)}'&$select=DocEntry,DocDate";

        //      //var response = await _httpClient.GetAsync(url);
        //var response = await GetWithReLoginAsync(url);
        //    response.EnsureSuccessStatusCode();
        //    var json = await response.Content.ReadAsStringAsync();
        //    using var doc = JsonDocument.Parse(json);

        //    var creditNotes = new List<DocumentoVentaViewModel>();

        //    if (doc.RootElement.TryGetProperty("value", out var value))
        //    {
        //        foreach (var x in value.EnumerateArray())
        //        {
        //            int docEntry = x.GetProperty("DocEntry").GetInt32();
        //            DateTime docDate = x.GetProperty("DocDate").GetDateTime();

        //            // 🔹 Obtener líneas de la NC por separado
        //            var linesUrl = $"{baseUrl}/CreditNotes({docEntry})?$select=DocumentLines";
        //            var linesResponse = await _httpClient.GetAsync(linesUrl);
        //            linesResponse.EnsureSuccessStatusCode();
        //            var linesJson = await linesResponse.Content.ReadAsStringAsync();
        //            using var linesDoc = JsonDocument.Parse(linesJson);

        //            if (linesDoc.RootElement.TryGetProperty("DocumentLines", out var lines))
        //            {
        //                foreach (var line in lines.EnumerateArray())
        //                {
        //                    var lineType = line.TryGetProperty("LineType", out var lt) ? lt.GetString() : "I";
        //                    if (lineType != "I" && lineType != "S") continue;

        //                    var sku = line.GetProperty("ItemCode").GetString();
        //                    decimal kilos = line.TryGetProperty("Quantity", out var qty) ? qty.GetDecimal() : 0;

        //                    // 🔹 Obtener el BaseEntry (la factura a la que aplica)
        //                    int baseEntry = line.TryGetProperty("BaseEntry", out var be) && be.ValueKind != JsonValueKind.Null
        //                        ? be.GetInt32()
        //                        : docEntry; // fallback a la NC misma si no hay BaseEntry

        //                    // 🔹 Obtener fecha de la factura original si existe
        //                    DateTime fechaOriginal = docDate; // fallback
        //                    if (baseEntry != docEntry)
        //                    {
        //                        var invoiceUrl = $"{baseUrl}/Invoices({baseEntry})?$select=DocDate";
        //                        var invoiceResponse = await _httpClient.GetAsync(invoiceUrl);
        //                        if (invoiceResponse.IsSuccessStatusCode)
        //                        {
        //                            var invoiceJson = await invoiceResponse.Content.ReadAsStringAsync();
        //                            using var invoiceDoc = JsonDocument.Parse(invoiceJson);
        //                            if (invoiceDoc.RootElement.TryGetProperty("DocDate", out var dd) && dd.ValueKind != JsonValueKind.Null)
        //                                fechaOriginal = dd.GetDateTime();
        //                        }
        //                    }

        //                    creditNotes.Add(new DocumentoVentaViewModel
        //                    {
        //                        DocEntry = docEntry,
        //                        DocDate = fechaOriginal, // usar la fecha de la factura original
        //                        SKU = sku,
        //                        Kilos = kilos
        //                    });
        //                }
        //            }
        //        }
        //    }

        //    return creditNotes;
        //}

        // =========================
        // 🔹 Obtener entregas (ejemplo vacío, implementar según tu fuente)
        // =========================
        //private async Task<List<DocumentoVentaViewModel>> GetDeliveries(string cardCode)
        //{
        //    await Task.CompletedTask;
        //    return new List<DocumentoVentaViewModel>();
        //}



        //https://localhost:7171/Comercial/ObtenerPresupuesto?cardCode=C000176

        // =========================
        // 🔹 Calcular presupuesto
        // =========================
        public async Task<List<PresupuestoArticuloViewModel>> CalcularPresupuestoDetalle(string cardCode)
        {
            try
            {
                // 🔹 Traer facturas activas (solo DocumentStatus == bost_Open)
                var facturas = (await GetInvoicesAll(cardCode))
                                ?.Where(f => f.CANCELED == "bost_Open" && !string.IsNullOrEmpty(f.SKU))
                                .ToList() ?? new List<DocumentoVentaViewModel>();

                if (!facturas.Any())
                    return new List<PresupuestoArticuloViewModel>();

                // 🔹 Obtener SKUs únicos
                var todosLosSkus = facturas.Select(f => f.SKU).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                // 🔹 Últimos 24 meses
                var hoy = DateTime.Today;
                var mesesUltimos24 = Enumerable.Range(0, 24)
                    .Select(i => new DateTime(hoy.Year, hoy.Month, 1).AddMonths(-i))
                    .OrderBy(d => d)
                    .ToList();

                // 🔹 Agrupar facturas por SKU + año + mes para acelerar sumas
                var facturasAgrupadas = facturas
                    .GroupBy(f => new { f.SKU, Año = f.DocDate.Year, Mes = f.DocDate.Month })
                    .ToDictionary(
                        g => (g.Key.SKU, g.Key.Año, g.Key.Mes),
                        g => g.Sum(f => f.Kilos)
                    );

                var resultadoCompleto = new List<PresupuestoArticuloViewModel>();

                foreach (var sku in todosLosSkus)
                {
                    foreach (var mes in mesesUltimos24)
                    {
                        facturasAgrupadas.TryGetValue(
                            (sku, mes.Year, mes.Month),
                            out var totalKilos
                        );

                        resultadoCompleto.Add(new PresupuestoArticuloViewModel
                        {
                            SKU = sku,
                            TotalKilos = Math.Round(totalKilos, 2, MidpointRounding.AwayFromZero),
                            Fecha = mes
                        });
                    }
                }

                return resultadoCompleto;
            }
            catch (Exception ex)
            {
                throw new Exception($"Error al calcular presupuesto para {cardCode}: {ex.Message}", ex);
            }
        }



        ////======================================
        //// OBTIENE CODIGO DE CLIENTE EN SAP 
        ////======================================
        //public async Task<ClienteViewModel?> ObtenerClientePorCodigoAsync(string cardCode)
        //{
        //    if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
        //        await LoginAsync();

        //    var settings = _config.GetSection("SapServiceLayer");
        //    var baseUrl = settings["BaseUrl"].TrimEnd('/');

        //    var url = $"{baseUrl}/BusinessPartners?$filter=CardType eq 'C' and CardCode eq '{cardCode}'" +
        //              "&$select=CardCode,CardName,CreditLimit,CurrentAccountBalance,OpenDeliveryNotesBalance,OpenOrdersBalance";

        //    //var response = await _httpClient.GetAsync(url);
        //    var response = await GetWithReLoginAsync(url);
        //    response.EnsureSuccessStatusCode();

        //    var json = await response.Content.ReadAsStringAsync();
        //    using var doc = JsonDocument.Parse(json);

        //    if (!doc.RootElement.TryGetProperty("value", out var value) || value.GetArrayLength() == 0)
        //        return null;

        //    var x = value[0];

        //    decimal entregas = x.TryGetProperty("OpenDeliveryNotesBalance", out var dnotes) ? dnotes.GetDecimal() : 0;
        //    decimal pedidos = x.TryGetProperty("OpenOrdersBalance", out var orders) ? orders.GetDecimal() : 0;

        //    return new ClienteViewModel
        //    {
        //        CardCode = x.GetProperty("CardCode").GetString(),
        //        CardName = x.GetProperty("CardName").GetString(),
        //        CreditLimit = x.TryGetProperty("CreditLimit", out var credito) ? credito.GetDecimal() : 0,
        //        CurrentAccountBalance = x.TryGetProperty("CurrentAccountBalance", out var saldo) ? saldo.GetDecimal() : 0,
        //        TotalPendiente = entregas + pedidos
        //    };
        //}


        //======================================================================
        // OBTIENE CLIENTE EN SAP
        //
        // REGLAS:
        //
        // SALDO:
        //      CurrentAccountBalance
        //
        // SALDO VENCIDO:
        //      Facturas con:
        //      - saldo pendiente
        //      - fecha de vencimiento menor a hoy
        //
        // OTROS PEDIDOS:
        //      SOLO órdenes de venta que:
        //      1. Sean del cliente
        //      2. Estén ABIERTAS
        //      3. NO estén CANCELADAS
        //      4. NO tengan NINGUNA entrega válida relacionada
        //
        //      Si una OV tuvo aunque sea una entrega parcial,
        //      YA NO cuenta dentro de OTROS PEDIDOS.
        //
        // CRÉDITO:
        //      CreditLimit
        //======================================================================
        public async Task<ClienteViewModel?> ObtenerClientePorCodigoAsync(string cardCode)
        {
            //==================================================================
            // VALIDACIÓN
            //==================================================================
            if (string.IsNullOrWhiteSpace(cardCode))
                return null;

            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings =
                _config.GetSection("SapServiceLayer");

            var baseUrl =
                settings["BaseUrl"]?.TrimEnd('/');

            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new Exception(
                    "No está configurado SapServiceLayer:BaseUrl."
                );
            }

            var codigoCliente =
                cardCode
                    .Trim()
                    .Replace("'", "''");


            //==================================================================
            // HELPER LOCAL PARA OBTENER TODAS LAS PÁGINAS DE SERVICE LAYER
            //==================================================================
            async Task<List<JsonElement>> ObtenerTodosAsync(string urlInicial)
            {
                var resultado =
                    new List<JsonElement>();

                string? urlActual =
                    urlInicial;

                while (!string.IsNullOrWhiteSpace(urlActual))
                {
                    var response =
                        await GetWithReLoginAsync(
                            urlActual
                        );

                    response.EnsureSuccessStatusCode();

                    var json =
                        await response.Content
                            .ReadAsStringAsync();

                    using var doc =
                        JsonDocument.Parse(json);

                    //==========================================================
                    // DATOS
                    //==========================================================
                    if (doc.RootElement.TryGetProperty(
                            "value",
                            out var value)
                        &&
                        value.ValueKind ==
                            JsonValueKind.Array)
                    {
                        foreach (var item in value.EnumerateArray())
                        {
                            // Clone porque JsonDocument se elimina
                            resultado.Add(
                                item.Clone()
                            );
                        }
                    }

                    //==========================================================
                    // PAGINACIÓN
                    //==========================================================
                    string? nextLink =
                        null;

                    // Service Layer / OData
                    if (doc.RootElement.TryGetProperty(
                            "odata.nextLink",
                            out var nextV3)
                        &&
                        nextV3.ValueKind ==
                            JsonValueKind.String)
                    {
                        nextLink =
                            nextV3.GetString();
                    }

                    if (string.IsNullOrWhiteSpace(nextLink)
                        &&
                        doc.RootElement.TryGetProperty(
                            "@odata.nextLink",
                            out var nextV4)
                        &&
                        nextV4.ValueKind ==
                            JsonValueKind.String)
                    {
                        nextLink =
                            nextV4.GetString();
                    }

                    if (string.IsNullOrWhiteSpace(nextLink))
                    {
                        urlActual =
                            null;

                        continue;
                    }

                    //==========================================================
                    // URL ABSOLUTA
                    //==========================================================
                    if (Uri.TryCreate(
                            nextLink,
                            UriKind.Absolute,
                            out var absolute))
                    {
                        urlActual =
                            absolute.ToString();

                        continue;
                    }

                    //==========================================================
                    // URL RELATIVA
                    //==========================================================
                    var serviceUri =
                        new Uri(
                            baseUrl.TrimEnd('/') + "/"
                        );

                    var hostUri =
                        new Uri(
                            $"{serviceUri.Scheme}://" +
                            $"{serviceUri.Authority}/"
                        );

                    var relative =
                        nextLink.TrimStart('/');

                    // Si SAP manda:
                    // b1s/v1/Orders?$skip=20
                    if (relative.StartsWith(
                            "b1s/",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        urlActual =
                            new Uri(
                                hostUri,
                                relative
                            )
                            .ToString();
                    }
                    else
                    {
                        // Si SAP manda:
                        // Orders?$skip=20
                        urlActual =
                            new Uri(
                                serviceUri,
                                relative
                            )
                            .ToString();
                    }
                }

                return resultado;
            }


            //==================================================================
            // 1. OBTENER CLIENTE
            //==================================================================
            var urlCliente =
                $"{baseUrl}/BusinessPartners" +
                $"?$filter=" +
                $"CardType eq 'C' " +
                $"and CardCode eq '{codigoCliente}'" +
                "&$select=" +
                "CardCode," +
                "CardName," +
                "CreditLimit," +
                "CurrentAccountBalance";

            var responseCliente =
                await GetWithReLoginAsync(
                    urlCliente
                );

            responseCliente
                .EnsureSuccessStatusCode();

            var jsonCliente =
                await responseCliente.Content
                    .ReadAsStringAsync();

            using var docCliente =
                JsonDocument.Parse(
                    jsonCliente
                );

            if (!docCliente.RootElement.TryGetProperty(
                    "value",
                    out var clientes)
                ||
                clientes.ValueKind !=
                    JsonValueKind.Array
                ||
                clientes.GetArrayLength() == 0)
            {
                return null;
            }

            var cliente =
                clientes[0];


            //==================================================================
            // 2. LÍMITE DE CRÉDITO
            //==================================================================
            decimal limiteCredito =
                0m;

            if (cliente.TryGetProperty(
                    "CreditLimit",
                    out var creditoProp)
                &&
                creditoProp.ValueKind ==
                    JsonValueKind.Number)
            {
                limiteCredito =
                    creditoProp.GetDecimal();
            }


            //==================================================================
            // 3. SALDO ACTUAL
            //==================================================================
            decimal saldoActual =
                0m;

            if (cliente.TryGetProperty(
                    "CurrentAccountBalance",
                    out var saldoProp)
                &&
                saldoProp.ValueKind ==
                    JsonValueKind.Number)
            {
                saldoActual =
                    saldoProp.GetDecimal();
            }


            //==================================================================
            // 4. SALDO VENCIDO
            //
            // FACTURAS:
            //
            // - DEL CLIENTE
            // - CON SALDO PENDIENTE
            // - CUYA FECHA DE VENCIMIENTO YA PASÓ
            // - NO CANCELADAS
            //
            // Saldo vencido =
            // DocTotal - PaidToDate
            //==================================================================
            decimal saldoVencido =
                0m;

            try
            {
                var hoy =
                    DateTime.Today
                        .ToString("yyyy-MM-dd");

                var urlFacturasVencidas =
                    $"{baseUrl}/Invoices" +
                    $"?$filter=" +
                    $"CardCode eq '{codigoCliente}' " +
                    $"and Cancelled eq 'tNO' " +
                    $"and DocTotal gt PaidToDate " +
                    $"and DocDueDate lt '{hoy}'" +
                    "&$select=" +
                    "DocEntry," +
                    "DocNum," +
                    "DocTotal," +
                    "PaidToDate," +
                    "DocDueDate," +
                    "Cancelled";

                var facturasVencidas =
                    await ObtenerTodosAsync(
                        urlFacturasVencidas
                    );

                foreach (var factura in facturasVencidas)
                {
                    decimal docTotal =
                        0m;

                    decimal pagado =
                        0m;


                    //==========================================================
                    // TOTAL FACTURA
                    //==========================================================
                    if (factura.TryGetProperty(
                            "DocTotal",
                            out var docTotalProp))
                    {
                        if (docTotalProp.ValueKind ==
                            JsonValueKind.Number)
                        {
                            docTotal =
                                docTotalProp.GetDecimal();
                        }
                        else if (
                            docTotalProp.ValueKind ==
                            JsonValueKind.String)
                        {
                            decimal.TryParse(
                                docTotalProp.GetString(),
                                System.Globalization
                                    .NumberStyles.Any,
                                System.Globalization
                                    .CultureInfo.InvariantCulture,
                                out docTotal
                            );
                        }
                    }


                    //==========================================================
                    // PAGADO A LA FECHA
                    //==========================================================
                    if (factura.TryGetProperty(
                            "PaidToDate",
                            out var pagadoProp))
                    {
                        if (pagadoProp.ValueKind ==
                            JsonValueKind.Number)
                        {
                            pagado =
                                pagadoProp.GetDecimal();
                        }
                        else if (
                            pagadoProp.ValueKind ==
                            JsonValueKind.String)
                        {
                            decimal.TryParse(
                                pagadoProp.GetString(),
                                System.Globalization
                                    .NumberStyles.Any,
                                System.Globalization
                                    .CultureInfo.InvariantCulture,
                                out pagado
                            );
                        }
                    }


                    //==========================================================
                    // PENDIENTE
                    //==========================================================
                    var pendiente =
                        docTotal - pagado;

                    if (pendiente > 0m)
                    {
                        saldoVencido +=
                            pendiente;
                    }
                }
            }
            catch (Exception ex)
            {
                // El crédito, saldo y otros pedidos pueden seguir funcionando
                // aunque falle únicamente la consulta de saldo vencido.
                Console.WriteLine(
                    $"Error calculando saldo vencido del cliente " +
                    $"{cardCode}: {ex.Message}"
                );

                saldoVencido =
                    0m;
            }


            //==================================================================
            // 5. OBTENER ÓRDENES DE VENTA ABIERTAS Y NO CANCELADAS
            //
            // IMPORTANTE:
            // En Service Layer es DocumentStatus.
            // NO usar DocStatus.
            //==================================================================
            var urlOrdenes =
                $"{baseUrl}/Orders" +
                $"?$filter=" +
                $"CardCode eq '{codigoCliente}' " +
                $"and DocumentStatus eq 'bost_Open' " +
                $"and Cancelled eq 'tNO'" +
                "&$select=" +
                "DocEntry," +
                "DocNum," +
                "CardCode," +
                "DocTotal," +
                "DocumentStatus," +
                "Cancelled";

            var ordenesAbiertas =
                await ObtenerTodosAsync(
                    urlOrdenes
                );


            //==================================================================
            // 6. SI NO HAY ÓRDENES ABIERTAS
            //
            // OTROS PEDIDOS = 0
            //
            // PERO SÍ MANDAMOS:
            // CRÉDITO
            // SALDO
            // SALDO VENCIDO
            //==================================================================
            if (ordenesAbiertas.Count == 0)
            {
                return new ClienteViewModel
                {
                    CardCode =
                        cliente.TryGetProperty(
                            "CardCode",
                            out var code)
                            ? code.GetString()
                            : cardCode,

                    CardName =
                        cliente.TryGetProperty(
                            "CardName",
                            out var name)
                            ? name.GetString()
                            : "",

                    CreditLimit =
                        Math.Round(
                            limiteCredito,
                            2,
                            MidpointRounding.AwayFromZero
                        ),

                    CurrentAccountBalance =
                        Math.Round(
                            saldoActual,
                            2,
                            MidpointRounding.AwayFromZero
                        ),

                    SaldoVencido =
                        Math.Round(
                            saldoVencido,
                            2,
                            MidpointRounding.AwayFromZero
                        ),

                    TotalPendiente =
                        0m
                };
            }


            //==================================================================
            // 7. OBTENER ENTREGAS NO CANCELADAS DEL CLIENTE
            //
            // IMPORTANTE:
            //
            // Necesitamos DocumentLines para conocer:
            //
            // BaseType  = 17
            // BaseEntry = DocEntry de la Orden de Venta
            //
            // No ponemos $select porque necesitamos DocumentLines.
            //==================================================================
            var urlEntregas =
                $"{baseUrl}/DeliveryNotes" +
                $"?$filter=" +
                $"CardCode eq '{codigoCliente}' " +
                $"and Cancelled eq 'tNO'";

            var entregas =
                await ObtenerTodosAsync(
                    urlEntregas
                );


            //==================================================================
            // 8. IDENTIFICAR ÓRDENES QUE YA TIENEN ENTREGA
            //==================================================================
            var ordenesConEntrega =
                new HashSet<int>();

            foreach (var entrega in entregas)
            {
                //==============================================================
                // SEGURIDAD EXTRA:
                // NO TOMAR ENTREGAS CANCELADAS
                //==============================================================
                if (entrega.TryGetProperty(
                        "Cancelled",
                        out var cancelledEntrega))
                {
                    var cancelada =
                        cancelledEntrega.GetString();

                    if (!string.Equals(
                            cancelada,
                            "tNO",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }


                //==============================================================
                // DOCUMENT LINES
                //==============================================================
                if (!entrega.TryGetProperty(
                        "DocumentLines",
                        out var lineasEntrega))
                {
                    continue;
                }

                if (lineasEntrega.ValueKind !=
                    JsonValueKind.Array)
                {
                    continue;
                }


                foreach (var linea in
                         lineasEntrega.EnumerateArray())
                {
                    //==========================================================
                    // BASE TYPE
                    //
                    // 17 = ORDEN DE VENTA
                    //==========================================================
                    int baseType =
                        -1;

                    if (linea.TryGetProperty(
                            "BaseType",
                            out var baseTypeProp))
                    {
                        if (baseTypeProp.ValueKind ==
                            JsonValueKind.Number)
                        {
                            baseType =
                                baseTypeProp.GetInt32();
                        }
                        else if (
                            baseTypeProp.ValueKind ==
                            JsonValueKind.String)
                        {
                            int.TryParse(
                                baseTypeProp.GetString(),
                                out baseType
                            );
                        }
                    }

                    if (baseType != 17)
                        continue;


                    //==========================================================
                    // BASE ENTRY
                    //
                    // DocEntry de la Orden de Venta original
                    //==========================================================
                    int baseEntry =
                        0;

                    if (linea.TryGetProperty(
                            "BaseEntry",
                            out var baseEntryProp))
                    {
                        if (baseEntryProp.ValueKind ==
                            JsonValueKind.Number)
                        {
                            baseEntry =
                                baseEntryProp.GetInt32();
                        }
                        else if (
                            baseEntryProp.ValueKind ==
                            JsonValueKind.String)
                        {
                            int.TryParse(
                                baseEntryProp.GetString(),
                                out baseEntry
                            );
                        }
                    }


                    if (baseEntry > 0)
                    {
                        ordenesConEntrega.Add(
                            baseEntry
                        );
                    }
                }
            }


            //==================================================================
            // 9. CALCULAR OTROS PEDIDOS
            //
            // SOLO:
            //
            // OV ABIERTA
            // + NO CANCELADA
            // + SIN NINGUNA ENTREGA
            //
            // SI YA TUVO UNA ENTREGA PARCIAL:
            // NO CUENTA
            //
            // SI YA TUVO UNA ENTREGA COMPLETA:
            // NO CUENTA
            //==================================================================
            decimal otrosPedidos =
                0m;


            foreach (var orden in ordenesAbiertas)
            {
                //==============================================================
                // DOC ENTRY
                //==============================================================
                if (!orden.TryGetProperty(
                        "DocEntry",
                        out var docEntryProp))
                {
                    continue;
                }

                int docEntry =
                    0;

                if (docEntryProp.ValueKind ==
                    JsonValueKind.Number)
                {
                    docEntry =
                        docEntryProp.GetInt32();
                }
                else if (
                    docEntryProp.ValueKind ==
                    JsonValueKind.String)
                {
                    int.TryParse(
                        docEntryProp.GetString(),
                        out docEntry
                    );
                }

                if (docEntry <= 0)
                    continue;


                //==============================================================
                // SI YA TIENE ENTREGA:
                // NO CUENTA EN OTROS PEDIDOS
                //==============================================================
                if (ordenesConEntrega.Contains(
                        docEntry))
                {
                    continue;
                }


                //==============================================================
                // VALIDAR ESTADO NUEVAMENTE
                //==============================================================
                var documentStatus =
                    orden.TryGetProperty(
                        "DocumentStatus",
                        out var statusProp)
                        ? statusProp.GetString()
                        : "";


                var cancelled =
                    orden.TryGetProperty(
                        "Cancelled",
                        out var cancelledProp)
                        ? cancelledProp.GetString()
                        : "";


                //==============================================================
                // DEBE ESTAR ABIERTA
                //==============================================================
                if (!string.Equals(
                        documentStatus,
                        "bost_Open",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }


                //==============================================================
                // NO DEBE ESTAR CANCELADA
                //==============================================================
                if (!string.Equals(
                        cancelled,
                        "tNO",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }


                //==============================================================
                // TOTAL DE LA OV
                //
                // Como NO tiene ninguna entrega,
                // se toma completo el DocTotal.
                //==============================================================
                decimal totalOrden =
                    0m;


                if (orden.TryGetProperty(
                        "DocTotal",
                        out var totalProp))
                {
                    if (totalProp.ValueKind ==
                        JsonValueKind.Number)
                    {
                        totalOrden =
                            totalProp.GetDecimal();
                    }
                    else if (
                        totalProp.ValueKind ==
                        JsonValueKind.String)
                    {
                        decimal.TryParse(
                            totalProp.GetString(),
                            System.Globalization
                                .NumberStyles.Any,
                            System.Globalization
                                .CultureInfo.InvariantCulture,
                            out totalOrden
                        );
                    }
                }


                //==============================================================
                // SOLO SUMAR MONTOS POSITIVOS
                //==============================================================
                if (totalOrden > 0m)
                {
                    otrosPedidos +=
                        totalOrden;
                }
            }


            //==================================================================
            // 10. RESPUESTA FINAL
            //==================================================================
            return new ClienteViewModel
            {
                CardCode =
                    cliente.TryGetProperty(
                        "CardCode",
                        out var cardCodeProp)
                        ? cardCodeProp.GetString()
                        : cardCode,

                CardName =
                    cliente.TryGetProperty(
                        "CardName",
                        out var cardNameProp)
                        ? cardNameProp.GetString()
                        : "",

                //==============================================================
                // CRÉDITO
                //==============================================================
                CreditLimit =
                    Math.Round(
                        limiteCredito,
                        2,
                        MidpointRounding.AwayFromZero
                    ),

                //==============================================================
                // SALDO
                //==============================================================
                CurrentAccountBalance =
                    Math.Round(
                        saldoActual,
                        2,
                        MidpointRounding.AwayFromZero
                    ),

                //==============================================================
                // SALDO VENCIDO
                //==============================================================
                SaldoVencido =
                    Math.Round(
                        saldoVencido,
                        2,
                        MidpointRounding.AwayFromZero
                    ),

                //==============================================================
                // OTROS PEDIDOS
                //
                // SOLO OV:
                // ABIERTAS
                // NO CANCELADAS
                // SIN ENTREGA
                //==============================================================
                TotalPendiente =
                    Math.Round(
                        otrosPedidos,
                        2,
                        MidpointRounding.AwayFromZero
                    )
            };
        }


        // ============================================================
        // PEGAR DENTRO DE: SapServiceLayerClient
        // Requiere: using Plataforma_CG.ViewModels;
        // ============================================================

        public async Task<List<FacturaPendienteSapViewModel>> ObtenerFacturasVencidasClienteAsync(string cardCode)
        {
            return await ObtenerFacturasPendientesClienteInternoAsync(cardCode, soloVencidas: true);
        }

        public async Task<List<FacturaPendienteSapViewModel>> ObtenerFacturasPendientesClienteAsync(string cardCode)
        {
            return await ObtenerFacturasPendientesClienteInternoAsync(cardCode, soloVencidas: false);
        }

        private async Task<List<FacturaPendienteSapViewModel>> ObtenerFacturasPendientesClienteInternoAsync(
            string cardCode,
            bool soloVencidas)
        {
            if (string.IsNullOrWhiteSpace(cardCode))
                return new List<FacturaPendienteSapViewModel>();

            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var baseUrl = settings["BaseUrl"]?.TrimEnd('/');

            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException("No está configurado SapServiceLayer:BaseUrl.");

            var codigo = cardCode.Trim().Replace("'", "''");
            var hoy = DateTime.Today.ToString("yyyy-MM-dd");

            var filtro =
                $"CardCode eq '{codigo}' " +
                "and Cancelled eq 'tNO' " +
                "and DocumentStatus eq 'bost_Open'";

            if (soloVencidas)
                filtro += $" and DocDueDate lt '{hoy}'";

            var url =
                $"{baseUrl}/Invoices" +
                $"?$filter={filtro}" +
                "&$select=" +
                "DocEntry," +
                "DocNum," +
                "DocDate," +
                "DocDueDate," +
                "DocTotal," +
                "PaidToDate," +
                "DocCurrency," +
                "DocumentStatus," +
                "Cancelled";

            var resultado = new List<FacturaPendienteSapViewModel>();
            string? urlActual = url;

            while (!string.IsNullOrWhiteSpace(urlActual))
            {
                var response = await GetWithReLoginAsync(urlActual);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("value", out var value) &&
                    value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var x in value.EnumerateArray())
                    {
                        decimal docTotal =
                            x.TryGetProperty("DocTotal", out var pTotal) && pTotal.ValueKind == JsonValueKind.Number
                                ? pTotal.GetDecimal()
                                : 0m;

                        decimal paidToDate =
                            x.TryGetProperty("PaidToDate", out var pPaid) && pPaid.ValueKind == JsonValueKind.Number
                                ? pPaid.GetDecimal()
                                : 0m;

                        var pendiente = docTotal - paidToDate;
                        if (pendiente <= 0.01m)
                            continue;

                        DateTime? fechaFactura = null;
                        DateTime? fechaVencimiento = null;

                        if (x.TryGetProperty("DocDate", out var pDocDate) &&
                            DateTime.TryParse(pDocDate.GetString(), out var fd))
                            fechaFactura = fd.Date;

                        if (x.TryGetProperty("DocDueDate", out var pDueDate) &&
                            DateTime.TryParse(pDueDate.GetString(), out var fv))
                            fechaVencimiento = fv.Date;

                        int diasVencidos = 0;
                        if (fechaVencimiento.HasValue && fechaVencimiento.Value.Date < DateTime.Today)
                            diasVencidos = (DateTime.Today - fechaVencimiento.Value.Date).Days;

                        resultado.Add(new FacturaPendienteSapViewModel
                        {
                            DocEntry = x.TryGetProperty("DocEntry", out var pEntry) ? pEntry.GetInt32() : 0,
                            DocNum = x.TryGetProperty("DocNum", out var pNum) ? pNum.GetInt32() : 0,
                            FechaFactura = fechaFactura,
                            FechaVencimiento = fechaVencimiento,
                            Moneda = x.TryGetProperty("DocCurrency", out var pCur) ? (pCur.GetString() ?? "") : "",
                            Importe = decimal.Round(docTotal, 2, MidpointRounding.AwayFromZero),
                            Pagado = decimal.Round(paidToDate, 2, MidpointRounding.AwayFromZero),
                            Pendiente = decimal.Round(pendiente, 2, MidpointRounding.AwayFromZero),
                            DiasVencidos = diasVencidos
                        });
                    }
                }

                string? nextLink = null;
                if (doc.RootElement.TryGetProperty("odata.nextLink", out var next1) && next1.ValueKind == JsonValueKind.String)
                    nextLink = next1.GetString();
                else if (doc.RootElement.TryGetProperty("@odata.nextLink", out var next2) && next2.ValueKind == JsonValueKind.String)
                    nextLink = next2.GetString();

                if (string.IsNullOrWhiteSpace(nextLink))
                {
                    urlActual = null;
                }
                else if (Uri.TryCreate(nextLink, UriKind.Absolute, out var absoluta))
                {
                    urlActual = absoluta.ToString();
                }
                else
                {
                    var serviceUri = new Uri(baseUrl.TrimEnd('/') + "/");
                    var hostUri = new Uri($"{serviceUri.Scheme}://{serviceUri.Authority}/");
                    var relative = nextLink.TrimStart('/');

                    urlActual = relative.StartsWith("b1s/", StringComparison.OrdinalIgnoreCase)
                        ? new Uri(hostUri, relative).ToString()
                        : new Uri(serviceUri, relative).ToString();
                }
            }

            return resultado
                .OrderBy(x => x.FechaVencimiento)
                .ThenBy(x => x.DocNum)
                .ToList();
        }

        // ============================================================
        // EN TU ObtenerClientePorCodigoAsync, para SALDO VENCIDO usa:
        // ============================================================
        // var facturasVencidas = await ObtenerFacturasVencidasClienteAsync(cardCode);
        // decimal saldoVencido = facturasVencidas.Sum(x => x.Pendiente);
        //
        // y en el return ClienteViewModel:
        // SaldoVencido = Math.Round(saldoVencido, 2, MidpointRounding.AwayFromZero),




























































        //======================================
        // CATALOGO DE ARTICULOS DESDE SAP
        //======================================

        public async Task<List<CatalogoSkuSapViewmodel>> ObtenerTodosProductosAsync()
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var productos = new List<CatalogoSkuSapViewmodel>();
            int skip = 0;
            int batchSize = 1; // recomendado (ajusta si tu SL lo requiere)
            bool more = true;

            // helper: parsea decimales robusto (U_KilosCaja)
            static decimal? ParseDecimal(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetDecimal(out var d)) return d;
                }
                else if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (decimal.TryParse(s, System.Globalization.NumberStyles.Any,
                                         System.Globalization.CultureInfo.InvariantCulture, out var d))
                        return d;
                }
                return null;
            }

            // ✅ helper: parsea enteros robusto (U_Clas_Prod, U_PRESENT, U_PorcInye)
            static int? ParseInt(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetInt32(out var i)) return i;

                    // por si viene 12.0 pero conceptualmente es int
                    if (el.TryGetDecimal(out var d)) return (int)d;
                }
                else if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();

                    if (int.TryParse(s, out var i)) return i;

                    // por si viene "12.0"
                    if (decimal.TryParse(s, System.Globalization.NumberStyles.Any,
                                         System.Globalization.CultureInfo.InvariantCulture, out var d))
                        return (int)d;
                }
                return null;
            }

            while (more)
            {
                //           var url =
                //$"{settings["BaseUrl"].TrimEnd('/')}/Items" +
                //"?$select=ItemCode,ItemName,U_MASTER,U_TipoporSKU,U_KilosCaja,U_Clas_Prod,U_PRESENT,U_PorcInye" +
                //"&$filter=U_TipoporSKU ge '1' and Valid eq 'tYES' and SalesItem eq 'tYES'" +
                //$"&$top={batchSize}&$skip={skip}";

                var url =
  $"{settings["BaseUrl"].TrimEnd('/')}/Items" +
  "?$select=ItemCode,ItemName,U_MASTER,U_TipoporSKU,U_KilosCaja,U_Clas_Prod,U_PRESENT,U_PorcInye" +
  "&$filter=U_TipoporSKU ge '1' and Valid eq 'tYES'" +
  $"&$top={batchSize}&$skip={skip}";

                var response = await GetWithReLoginAsync(url);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
                    break;

                var batch = new List<CatalogoSkuSapViewmodel>(arr.GetArrayLength());

                foreach (var x in arr.EnumerateArray())
                {
                    // U_MASTER / U_TipoporSKU pueden venir null
                    string? uMaster = x.TryGetProperty("U_MASTER", out var um) && um.ValueKind == JsonValueKind.String
                        ? um.GetString()
                        : null;

                    string? tipoSKU = x.TryGetProperty("U_TipoporSKU", out var ts) && ts.ValueKind == JsonValueKind.String
                        ? ts.GetString()
                        : null;

                    decimal? kilosCaja = null;
                    if (x.TryGetProperty("U_KilosCaja", out var kc))
                        kilosCaja = ParseDecimal(kc);

                    // ✅ NUEVOS INT
                    int? clasProd = null;
                    if (x.TryGetProperty("U_Clas_Prod", out var cp))
                        clasProd = ParseInt(cp);

                    int? present = null;
                    if (x.TryGetProperty("U_PRESENT", out var pr))
                        present = ParseInt(pr);

                    int? porcInye = null;
                    if (x.TryGetProperty("U_PorcInye", out var pi))
                        porcInye = ParseInt(pi);

                    batch.Add(new CatalogoSkuSapViewmodel
                    {
                        ItemCode = x.GetProperty("ItemCode").GetString(),
                        ItemName = x.GetProperty("ItemName").GetString(),
                        U_MASTER = uMaster,
                        U_TipoporSKU = tipoSKU,
                        U_KilosCaja = kilosCaja,

                        // ✅ asignación final
                        U_Clas_Prod = clasProd,
                        U_PRESENT = present,
                        U_PorcInye = porcInye
                    });
                }

                if (batch.Count == 0) break;

                productos.AddRange(batch);
                skip += batch.Count;
                more = batch.Count == batchSize;
            }

            return productos;
        }

        // ============================================================
        // OBTIENE LOS ARTÍCULOS DE REFACCIÓN / CONSUMIBLE DESDE SAP
        // Filtro configurable en appsettings.json:
        //   SapServiceLayer:Refacciones:ClasProd  (U_Clas_Prod, entero)
        //   SapServiceLayer:Refacciones:TipoPorSku (U_TipoporSKU, texto)
        //   SapServiceLayer:Refacciones:IncluirTodos (true => sin filtro)
        // Si no hay ningún filtro configurado, trae TODO el catálogo
        // (Valid eq 'tYES') para poder analizar los datos; el usuario
        // decide después qué valor usar como filtro definitivo.
        // ============================================================
        public async Task<List<CatalogoSkuSapViewmodel>> ObtenerRefaccionesAsync()
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var refSettings = settings.GetSection("Refacciones");

            bool incluirTodos = string.Equals(
                refSettings["IncluirTodos"], "true",
                StringComparison.OrdinalIgnoreCase);

            int? clasProd = int.TryParse(refSettings["ClasProd"], out var cp) ? cp : (int?)null;

            // Consumibles / refacciones: U_TipoporSKU = 0 (por defecto).
            string tipoPorSku = string.IsNullOrWhiteSpace(refSettings["TipoPorSku"])
                ? "0"
                : refSettings["TipoPorSku"]!.Trim();

            // Grupos de artículos NO CÁRNICOS (ItemsGroupCode).
            // En appsettings.json se acepta "112,115" o [112, 115].
            var gruposNoCarnicos = new List<int>();
            var gruposSection = refSettings.GetSection("GruposNoCarnicos");
            if (!string.IsNullOrWhiteSpace(gruposSection.Value))
            {
                foreach (var parte in gruposSection.Value!.Split(
                             new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(parte.Trim(), out var g)) gruposNoCarnicos.Add(g);
                }
            }
            foreach (var child in gruposSection.GetChildren())
            {
                if (int.TryParse(child.Value, out var g)) gruposNoCarnicos.Add(g);
            }
            gruposNoCarnicos = gruposNoCarnicos.Distinct().ToList();

            string filtro;
            if (incluirTodos)
            {
                // Trae TODO el catálogo (usar sólo para diagnóstico)
                filtro = "Valid eq 'tYES'";
            }
            else
            {
                var condiciones = new List<string> { "Valid eq 'tYES'" };

                if (clasProd.HasValue)
                    condiciones.Add($"U_Clas_Prod eq {clasProd.Value}");

                if (!string.IsNullOrWhiteSpace(tipoPorSku))
                    condiciones.Add($"U_TipoporSKU eq '{tipoPorSku}'");

                // (ItemsGroupCode eq 112 or ItemsGroupCode eq 115)
                if (gruposNoCarnicos.Count > 0)
                {
                    var gruposOd = string.Join(" or ",
                        gruposNoCarnicos.Select(g => $"ItemsGroupCode eq {g}"));
                    condiciones.Add($"({gruposOd})");
                }

                filtro = string.Join(" and ", condiciones);
            }

            var productos = new List<CatalogoSkuSapViewmodel>();
            int skip = 0;
            // Se solicita una página mayor para reducir los viajes a SAP. Si el
            // servidor mantiene su límite predeterminado, se detecta y se adapta.
            int batchSize = 100;
            bool more = true;

            static decimal? ParseDecimal(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
                    return d;

                if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (decimal.TryParse(s, System.Globalization.NumberStyles.Any,
                                         System.Globalization.CultureInfo.InvariantCulture, out var d2))
                        return d2;
                }
                return null;
            }

            static int? ParseInt(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetInt32(out var i)) return i;
                    if (el.TryGetDecimal(out var d)) return (int)d;
                }
                else if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (int.TryParse(s, out var i)) return i;
                    if (decimal.TryParse(s, System.Globalization.NumberStyles.Any,
                                         System.Globalization.CultureInfo.InvariantCulture, out var d))
                        return (int)d;
                }
                return null;
            }

            // UDF de SAP: puede venir como texto o como número según el tipo del campo.
            static string? ParseText(JsonElement el)
            {
                switch (el.ValueKind)
                {
                    case JsonValueKind.String:
                        var s = el.GetString();
                        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
                    case JsonValueKind.Number:
                        return el.GetRawText();
                    case JsonValueKind.True:
                        return "tYES";
                    case JsonValueKind.False:
                        return "tNO";
                    default:
                        return null;
                }
            }

            while (more)
            {
                var url =
     $"{settings["BaseUrl"].TrimEnd('/')}/Items" +
     "?$select=ItemCode,ItemName,InventoryUOM,MovingAveragePrice,ItemsGroupCode,QuantityOnStock,U_MASTER,U_TipoporSKU,U_Clas_Prod,U_KilosCaja,U_PRESENT,U_PorcInye" +
     $"&$filter={Uri.EscapeDataString(filtro)}" +
     $"&$top={batchSize}&$skip={skip}";
                HttpResponseMessage response;
                try
                {
                    response = await GetWithReLoginAsync(url, batchSize);

                    // Si SAP rechaza la petición (ej. 400 Bad Request)
                    if (!response.IsSuccessStatusCode)
                    {
                        // Leemos la queja exacta de SAP
                        var errorSap = await response.Content.ReadAsStringAsync();
                        throw new Exception($"Error {response.StatusCode} de SAP. Detalle: {errorSap}");
                    }
                }
                catch (Exception ex)
                {
                    // Si el error es de sintaxis (400), lanzarlo a la pantalla para que lo veas
                    if (ex.Message.Contains("Error BadRequest de SAP"))
                        throw;

                    // Si el servidor rechaza el tamaño de página, se reduce a 20 y se reintenta.
                    if (batchSize > 20)
                    {
                        batchSize = 20;
                        continue;
                    }
                    throw;
                }

                using (response)
                {
                    var json = await response.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);

                    if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
                        break;

                    var batch = new List<CatalogoSkuSapViewmodel>(arr.GetArrayLength());

                    foreach (var x in arr.EnumerateArray())
                    {
                        string? uMaster = x.TryGetProperty("U_MASTER", out var um) ? ParseText(um) : null;

                        string? tipoSKU = x.TryGetProperty("U_TipoporSKU", out var ts) ? ParseText(ts) : null;

                        decimal? kilosCaja = x.TryGetProperty("U_KilosCaja", out var kc) ? ParseDecimal(kc) : null;

                        // Se cambia AvgPrice a MovingAveragePrice
                        decimal? avgPrice = x.TryGetProperty("MovingAveragePrice", out var ap) ? ParseDecimal(ap) : null;

                        int? clasProdItem = x.TryGetProperty("U_Clas_Prod", out var cpEl) ? ParseInt(cpEl) : null;
                        int? present = x.TryGetProperty("U_PRESENT", out var pr) ? ParseInt(pr) : null;
                        int? porcInye = x.TryGetProperty("U_PorcInye", out var pi) ? ParseInt(pi) : null;
                        int? itemsGroupCode = x.TryGetProperty("ItemsGroupCode", out var ig) ? ParseInt(ig) : null;
                        decimal? stock = x.TryGetProperty("QuantityOnStock", out var qs) ? ParseDecimal(qs) : null;
                        decimal? disponible = x.TryGetProperty("QuantityAvailable", out var qa) ? ParseDecimal(qa) : null;
                        batch.Add(new CatalogoSkuSapViewmodel
                        {
                            ItemCode = x.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null,
                            ItemName = x.TryGetProperty("ItemName", out var inm) ? inm.GetString() : null,
                            InventoryUOM = x.TryGetProperty("InventoryUOM", out var iuom) ? ParseText(iuom) : null,
                            ItemsGroupCode = itemsGroupCode,
                            QuantityOnStock = stock,
                            QuantityAvailable = disponible,
                            U_MASTER = uMaster,
                            U_TipoporSKU = tipoSKU,
                            U_KilosCaja = kilosCaja,
                            U_Clas_Prod = clasProdItem,
                            U_PRESENT = present,
                            U_PorcInye = porcInye,
                            AvgPrice = avgPrice
                        });
                    }

                    if (batch.Count == 0) break;

                    productos.AddRange(batch);
                    skip += batch.Count;

                    var tamanoAplicado = ObtenerTamanoPaginaAplicado(response, batchSize, batch.Count);
                    more = batch.Count >= tamanoAplicado;
                }
            }

            return productos;
        }

        // ============================================================
        // OBTIENE EL ALMACÉN Y LAS EXISTENCIAS POR ALMACÉN DE SAP
        // Se consulta en una petición aparte para NO modificar el $select
        // de ObtenerRefaccionesAsync (que ya está en producción).
        // ============================================================
        public async Task<List<CatalogoSkuSapViewmodel>> ObtenerAlmacenesRefaccionesAsync()
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            // El inventario de refacciones de SIGO usa el grupo 102. No hace
            // falta bajar almacenes de los otros grupos (144/147).
            const string filtro = "Valid eq 'tYES' and ItemsGroupCode eq 102";

            var productos = new List<CatalogoSkuSapViewmodel>();
            int skip = 0;
            // Se solicitan lotes grandes para reducir llamadas secuenciales.
            int batchSize = 500;
            bool more = true;

            static decimal? ParseDecimal(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
                    return d;

                if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (decimal.TryParse(s, System.Globalization.NumberStyles.Any,
                                         System.Globalization.CultureInfo.InvariantCulture, out var d2))
                        return d2;
                }
                return null;
            }

            while (more)
            {
                var url =
                    $"{settings["BaseUrl"].TrimEnd('/')}/Items" +
                    "?$select=ItemCode,ItemWarehouseInfoCollection" +
                    $"&$filter={Uri.EscapeDataString(filtro)}" +
                    $"&$top={batchSize}&$skip={skip}";

                HttpResponseMessage response;
                try
                {
                    response = await GetWithReLoginAsync(url, batchSize);
                    if (!response.IsSuccessStatusCode)
                    {
                        var errorSap = await response.Content.ReadAsStringAsync();
                        throw new Exception(
                            $"Error {response.StatusCode} de SAP al consultar almacenes. Detalle: {errorSap}");
                    }
                }
                catch (Exception)
                {
                    if (batchSize > 20)
                    {
                        // Algunos servidores SAP no aceptan lotes grandes.
                        // Se reintenta el mismo bloque con el tamaño predeterminado.
                        batchSize = 20;
                        continue;
                    }
                    throw;
                }

                using (response)
                {
                    var json = await response.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);

                    if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
                        break;

                    var batch = new List<CatalogoSkuSapViewmodel>(arr.GetArrayLength());

                    foreach (var x in arr.EnumerateArray())
                    {
                        var item = new CatalogoSkuSapViewmodel
                        {
                            ItemCode = x.TryGetProperty("ItemCode", out var ic) ? ic.GetString() : null
                        };

                        if (x.TryGetProperty("ItemWarehouseInfoCollection", out var almacenes)
                            && almacenes.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var w in almacenes.EnumerateArray())
                            {
                                var code = w.TryGetProperty("WarehouseCode", out var wc)
                                    ? (wc.ValueKind == JsonValueKind.String ? wc.GetString() : wc.ToString())
                                    : null;

                                if (string.IsNullOrWhiteSpace(code))
                                    continue;

                                item.Almacenes.Add(new AlmacenSapViewmodel
                                {
                                    WarehouseCode = code.Trim(),
                                    InStock = w.TryGetProperty("InStock", out var ins) ? ParseDecimal(ins) : null,
                                    Committed = w.TryGetProperty("Committed", out var com) ? ParseDecimal(com) : null,
                                    Ordered = w.TryGetProperty("Ordered", out var ord) ? ParseDecimal(ord) : null,
                                    Available = w.TryGetProperty("Available", out var av) ? ParseDecimal(av) : null
                                });
                            }
                        }

                        batch.Add(item);
                    }

                    if (batch.Count == 0) break;

                    productos.AddRange(batch);
                    skip += batch.Count;
                    var tamanoAplicado = ObtenerTamanoPaginaAplicado(response, batchSize, batch.Count);
                    more = batch.Count >= tamanoAplicado;
                }
            }

            return productos;
        }

        // Guarda en la tabla local las existencias por almacén de cada artículo.
        public async Task<(int insertados, int actualizados, int eliminados, int total, int refaccionesActualizadas)>
            SincronizarAlmacenesConsumiblesSapAsync(string? usuario = null)
        {
            // Una sincronización solicitada por el usuario debe consultar el estado
            // actual en SAP, aunque la vista previa haya dejado una copia en caché.
            var itemsSap = await ObtenerAlmacenesRefaccionesCacheAsync(forzar: true);

            itemsSap = itemsSap
                .Where(x => !string.IsNullOrWhiteSpace(x.ItemCode))
                .GroupBy(x => x.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .ToList();

            if (itemsSap.Count == 0)
                throw new InvalidOperationException(
                    "SAP no devolvió artículos para sincronizar almacenes. No se modificó la tabla local.");

            var skusConAlmacenes = itemsSap
                .Where(x => x.Almacenes != null && x.Almacenes.Any(a => !string.IsNullOrWhiteSpace(a.WarehouseCode)))
                .Select(x => x.ItemCode!.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (skusConAlmacenes.Count == 0)
                throw new InvalidOperationException(
                    "SAP devolvió el catálogo, pero no devolvió almacenes por artículo (ItemWarehouseInfoCollection). " +
                    "No se modificó la tabla de almacenes para evitar borrar datos existentes.");

            var locales = await _context.ArticuloConsumiblesSapAlmacen.ToListAsync();
            var dicLocales = locales
                .GroupBy(x => ClaveAlmacen(x.ProductoCodigo, x.WarehouseCode))
                .ToDictionary(g => g.Key, g => g.Last());

            var vigentes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ahora = DateTime.Now;
            int insertados = 0;
            int actualizados = 0;
            int refaccionesActualizadas = 0;

            static string ClaveAlmacen(string? producto, string? almacen) =>
                ((producto ?? "").Trim().ToUpperInvariant()) + "|" +
                ((almacen ?? "").Trim().ToUpperInvariant());

            static bool DecCambio(decimal? a, decimal? b) =>
                Math.Round(a ?? 0m, 4, MidpointRounding.AwayFromZero) !=
                Math.Round(b ?? 0m, 4, MidpointRounding.AwayFromZero);

            static string ClaveSkuPlanta(string? sku, string? planta) =>
                ((sku ?? "").Trim().ToUpperInvariant()) + "|" +
                ((RefaccionPlantaHelper.NormalizarPlanta(planta) ?? "").ToUpperInvariant());

            foreach (var item in itemsSap)
            {
                var codigo = (item.ItemCode ?? "").Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(codigo))
                    continue;

                foreach (var alm in item.Almacenes)
                {
                    var code = (alm.WarehouseCode ?? "").Trim().ToUpperInvariant();
                    if (string.IsNullOrWhiteSpace(code))
                        continue;

                    var key = ClaveAlmacen(codigo, code);
                    vigentes.Add(key);

                    if (!dicLocales.TryGetValue(key, out var local))
                    {
                        _context.ArticuloConsumiblesSapAlmacen.Add(new ArticuloConsumiblesSapAlmacen
                        {
                            ProductoCodigo = codigo,
                            WarehouseCode = code,
                            Stock = alm.InStock,
                            Comprometido = alm.Committed,
                            Pedido = alm.Ordered,
                            Disponible = alm.Available,
                            FechaModificacion = ahora
                        });
                        insertados++;
                        continue;
                    }

                    bool cambio = false;

                    if (DecCambio(local.Stock, alm.InStock))
                    {
                        local.Stock = alm.InStock;
                        cambio = true;
                    }

                    if (DecCambio(local.Comprometido, alm.Committed))
                    {
                        local.Comprometido = alm.Committed;
                        cambio = true;
                    }

                    if (DecCambio(local.Pedido, alm.Ordered))
                    {
                        local.Pedido = alm.Ordered;
                        cambio = true;
                    }

                    if (DecCambio(local.Disponible, alm.Available))
                    {
                        local.Disponible = alm.Available;
                        cambio = true;
                    }

                    if (cambio)
                    {
                        local.FechaModificacion = ahora;
                        actualizados++;
                    }
                }
            }

            // Además del detalle por almacén, el inventario operativo de SIGO
            // mantiene un stock por SKU y planta. Se refresca desde SAP usando
            // MAN001 + MAN003 para TIF y MAN002 para P1. Si SAP no devolvió
            // almacenes mapeados o cantidades para esa planta, conservamos el
            // stock local para evitar ponerlo en cero por una respuesta parcial.
            var stockSapPorSkuPlanta = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in itemsSap)
            {
                var sku = (item.ItemCode ?? "").Trim();
                if (sku.Length == 0 || item.Almacenes == null)
                    continue;

                foreach (var grupoPlanta in item.Almacenes
                    .Where(a => !string.IsNullOrWhiteSpace(a.WarehouseCode)
                                && a.InStock.HasValue
                                && RefaccionPlantaHelper.PlantaDeAlmacen(a.WarehouseCode) != null)
                    .GroupBy(a => RefaccionPlantaHelper.PlantaDeAlmacen(a.WarehouseCode)!, StringComparer.OrdinalIgnoreCase))
                {
                    var cantidadSap = grupoPlanta.Sum(a => a.InStock!.Value);
                    var cantidadEntera = decimal.Truncate(cantidadSap);
                    var stock = cantidadEntera <= 0m ? 0
                        : cantidadEntera >= int.MaxValue ? int.MaxValue
                        : (int)cantidadEntera;
                    stockSapPorSkuPlanta[ClaveSkuPlanta(sku, grupoPlanta.Key)] = stock;
                }
            }

            if (stockSapPorSkuPlanta.Count > 0)
            {
                var refacciones = await _context.Refacciones
                    .Where(r => r.Activo && r.Planta != null)
                    .ToListAsync();
                var usuarioAjuste = string.IsNullOrWhiteSpace(usuario) ? "SAP" : usuario.Trim();

                foreach (var refaccion in refacciones)
                {
                    var clave = ClaveSkuPlanta(refaccion.Sku, RefaccionPlantaHelper.NormalizarPlanta(refaccion.Planta));
                    if (!stockSapPorSkuPlanta.TryGetValue(clave, out var stockSap) || refaccion.Stock == stockSap)
                        continue;

                    var stockAnterior = refaccion.Stock;
                    refaccion.Stock = stockSap;
                    refaccion.FechaModificacion = ahora;
                    refaccion.UsuarioModificacion = usuarioAjuste;
                    _context.RefaccionMovimientos.Add(new RefaccionMovimiento
                    {
                        RefaccionId = refaccion.Id,
                        Tipo = "AJUSTE",
                        Cantidad = stockSap - stockAnterior,
                        StockResultante = stockSap,
                        Referencia = "Sincronización SAP",
                        Comentario = $"Stock SIGO actualizado desde SAP ({stockAnterior} a {stockSap}).",
                        Usuario = usuarioAjuste,
                        Fecha = ahora
                    });
                    refaccionesActualizadas++;
                }
            }

            int eliminados = 0;
            foreach (var local in locales)
            {
                // Solo limpiar almacenes para artículos cuya colección sí llegó desde SAP.
                // Si SAP omite la propiedad o la respuesta viene incompleta, conservamos la copia local.
                if (skusConAlmacenes.Contains((local.ProductoCodigo ?? "").Trim()) &&
                    !vigentes.Contains(ClaveAlmacen(local.ProductoCodigo, local.WarehouseCode)))
                {
                    _context.ArticuloConsumiblesSapAlmacen.Remove(local);
                    eliminados++;
                }
            }

            await _context.SaveChangesAsync();
            return (insertados, actualizados, eliminados, itemsSap.Count, refaccionesActualizadas);
        }

        public async Task<(int insertados, int actualizados, int desactivados, int total)> SincronizarConsumiblesSapAsync()
        {
            // Reutiliza el caché si la vista previa se ejecutó hace poco; evita
            // volver a pedir todo el catálogo a SAP justo antes de guardar.
            var itemsSap = await ObtenerRefaccionesCacheAsync();

            itemsSap = itemsSap
                .Where(x => !string.IsNullOrWhiteSpace(x.ItemCode))
                .GroupBy(x => x.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .ToList();

            if (itemsSap.Count == 0)
                throw new InvalidOperationException(
                    "SAP no devolvió consumibles con el filtro actual. No se modificó la tabla local.");

            var locales = await _context.ArticuloConsumiblesSap.ToListAsync();
            var dicLocales = locales
                .GroupBy(l => (l.ProductoCodigo ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

            int insertados = 0;
            int actualizados = 0;
            int desactivados = 0;

            foreach (var item in itemsSap)
            {
                var codigo = (item.ItemCode ?? "").Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(codigo))
                    continue;

                if (!dicLocales.TryGetValue(codigo, out var local))
                {
                    _context.ArticuloConsumiblesSap.Add(new ArticuloConsumiblesSap
                    {
                        ProductoCodigo = codigo,
                        ProductoNombre = item.ItemName ?? "",
                        UnidadMedidaInventario = item.InventoryUOM ?? "",
                        U_MASTER = item.U_MASTER ?? "",
                        U_TipoporSKU = item.U_TipoporSKU ?? "",
                        U_KilosCaja = item.U_KilosCaja,
                        U_Clas_Prod = item.U_Clas_Prod,
                        U_PRESENT = item.U_PRESENT,
                        U_PorcInye = item.U_PorcInye,
                        ItemsGroupCode = item.ItemsGroupCode,
                        Costo = item.AvgPrice,
                        Stock = item.QuantityOnStock,
                        Disponible = item.QuantityAvailable,
                        FechaModificacion = DateTime.Now,
                        Activo = true
                    });
                    insertados++;
                    continue;
                }

                bool cambio = false;

                if (local.UnidadMedidaInventario != (item.InventoryUOM ?? ""))
                {
                    local.UnidadMedidaInventario = item.InventoryUOM ?? "";
                    cambio = true;
                }

                if (local.ProductoNombre != (item.ItemName ?? ""))
                {
                    local.ProductoNombre = item.ItemName ?? "";
                    cambio = true;
                }

                if (local.U_MASTER != (item.U_MASTER ?? ""))
                {
                    local.U_MASTER = item.U_MASTER ?? "";
                    cambio = true;
                }

                if (local.U_TipoporSKU != (item.U_TipoporSKU ?? ""))
                {
                    local.U_TipoporSKU = item.U_TipoporSKU ?? "";
                    cambio = true;
                }

                if (item.U_KilosCaja.HasValue && local.U_KilosCaja != item.U_KilosCaja)
                {
                    local.U_KilosCaja = item.U_KilosCaja;
                    cambio = true;
                }

                if (item.U_Clas_Prod.HasValue && local.U_Clas_Prod != item.U_Clas_Prod)
                {
                    local.U_Clas_Prod = item.U_Clas_Prod;
                    cambio = true;
                }

                if (item.U_PRESENT.HasValue && local.U_PRESENT != item.U_PRESENT)
                {
                    local.U_PRESENT = item.U_PRESENT;
                    cambio = true;
                }

                if (item.U_PorcInye.HasValue && local.U_PorcInye != item.U_PorcInye)
                {
                    local.U_PorcInye = item.U_PorcInye;
                    cambio = true;
                }

                if (item.ItemsGroupCode.HasValue && local.ItemsGroupCode != item.ItemsGroupCode)
                {
                    local.ItemsGroupCode = item.ItemsGroupCode;
                    cambio = true;
                }

                // Comparación a 2 decimales: evita falsos cambios por los decimales extra de SAP.
                static bool DecCambio(decimal a, decimal b) =>
                    Math.Round(a, 2, MidpointRounding.AwayFromZero) !=
                    Math.Round(b, 2, MidpointRounding.AwayFromZero);

                if (item.AvgPrice.HasValue && DecCambio(local.Costo ?? 0m, item.AvgPrice.Value))
                {
                    local.Costo = item.AvgPrice;
                    cambio = true;
                }

                if (item.QuantityOnStock.HasValue && DecCambio(local.Stock ?? 0m, item.QuantityOnStock.Value))
                {
                    local.Stock = item.QuantityOnStock;
                    cambio = true;
                }

                if (item.QuantityAvailable.HasValue && DecCambio(local.Disponible ?? 0m, item.QuantityAvailable.Value))
                {
                    local.Disponible = item.QuantityAvailable;
                    cambio = true;
                }

                if (!local.Activo)
                {
                    local.Activo = true;
                    cambio = true;
                }

                if (cambio)
                {
                    local.FechaModificacion = DateTime.Now;
                    actualizados++;
                }
            }

            var setSap = new HashSet<string>(
                itemsSap.Select(x => (x.ItemCode ?? "").Trim()),
                StringComparer.OrdinalIgnoreCase);

            foreach (var local in locales)
            {
                if (local.Activo && !setSap.Contains((local.ProductoCodigo ?? "").Trim()))
                {
                    local.Activo = false;
                    local.FechaModificacion = DateTime.Now;
                    desactivados++;
                }
            }

            await _context.SaveChangesAsync();

            InvalidarCacheRefacciones();

            return (insertados, actualizados, desactivados, itemsSap.Count);
        }

        public async Task<(int insertadas, int actualizadas, int desactivadas, int total)> SincronizarCuentasContablesSapAsync()
        {
            var baseUrl = (_config["SapServiceLayer:BaseUrl"] ?? "").TrimEnd('/');
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException("No está configurado SapServiceLayer:BaseUrl.");

            var batchSize = 100;
            var cuentasSap = new List<(string Codigo, string Nombre)>();
            var skip = 0;

            while (true)
            {
                var url = $"{baseUrl}/ChartOfAccounts?$select=Code,Name&$orderby=Code&$top={batchSize}&$skip={skip}";
                using var response = await GetWithReLoginAsync(url, batchSize);
                var body = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"SAP no pudo consultar el catálogo de cuentas contables. HTTP {(int)response.StatusCode}. {body}");

                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("SAP devolvió una respuesta sin la lista de cuentas contables.");

                var lote = values.EnumerateArray()
                    .Select(x => (
                        Codigo: x.TryGetProperty("Code", out var code) ? (code.ValueKind == JsonValueKind.String ? code.GetString() : code.ToString())?.Trim() ?? "" : "",
                        Nombre: x.TryGetProperty("Name", out var name) ? (name.ValueKind == JsonValueKind.String ? name.GetString() : name.ToString())?.Trim() ?? "" : ""))
                    .Where(x => !string.IsNullOrWhiteSpace(x.Codigo))
                    .ToList();

                if (lote.Count == 0) break;
                cuentasSap.AddRange(lote);
                skip += lote.Count;
                var tamanoAplicado = ObtenerTamanoPaginaAplicado(response, batchSize, lote.Count);
                if (lote.Count < tamanoAplicado) break;
            }

            cuentasSap = cuentasSap
                .GroupBy(x => x.Codigo, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .ToList();

            if (cuentasSap.Count == 0)
                throw new InvalidOperationException("SAP no devolvió cuentas contables. No se modificó la tabla local.");

            var locales = await _context.CuentasContablesSap.ToListAsync();
            var porCodigo = locales.ToDictionary(x => x.CodigoCuenta, StringComparer.OrdinalIgnoreCase);
            var codigosSap = new HashSet<string>(cuentasSap.Select(x => x.Codigo), StringComparer.OrdinalIgnoreCase);
            var ahora = DateTime.Now;
            var insertadas = 0;
            var actualizadas = 0;
            var desactivadas = 0;

            foreach (var cuenta in cuentasSap)
            {
                if (!porCodigo.TryGetValue(cuenta.Codigo, out var local))
                {
                    _context.CuentasContablesSap.Add(new CuentaContableSap
                    {
                        CodigoCuenta = cuenta.Codigo,
                        NombreCuenta = cuenta.Nombre,
                        FechaSincronizacion = ahora,
                        Activa = true
                    });
                    insertadas++;
                    continue;
                }

                if (local.NombreCuenta != cuenta.Nombre || !local.Activa)
                    actualizadas++;
                local.NombreCuenta = cuenta.Nombre;
                local.FechaSincronizacion = ahora;
                local.Activa = true;
            }

            foreach (var local in locales)
            {
                if (local.Activa && !codigosSap.Contains(local.CodigoCuenta))
                {
                    local.Activa = false;
                    local.FechaSincronizacion = ahora;
                    desactivadas++;
                }
            }

            await _context.SaveChangesAsync();
            return (insertadas, actualizadas, desactivadas, cuentasSap.Count);
        }

        public sealed class ConsumiblePreviaItem
        {
            public string Sku { get; set; } = "";
            public string Nombre { get; set; } = "";
            public string UnidadMedidaInventario { get; set; } = "";
            public string U_MASTER { get; set; } = "";
            public string U_TipoporSKU { get; set; } = "";
            public int? U_Clas_Prod { get; set; }
            public int? ItemsGroupCode { get; set; }
            public decimal? Costo { get; set; }
            public decimal? Stock { get; set; }
            public decimal? Disponible { get; set; }
            public string Accion { get; set; } = "";
            public List<ConsumibleCambio> Cambios { get; set; } = new();
        }

        public sealed class ConsumibleCambio
        {
            public string Campo { get; set; } = "";
            public string Antes { get; set; } = "";
            public string Despues { get; set; } = "";
        }

        public sealed class ConsumiblePreviaResultado
        {
            public int total { get; set; }
            public int nuevos { get; set; }
            public int actualizados { get; set; }
            public int sinCambio { get; set; }
            public List<ConsumiblePreviaItem> items { get; set; } = new();
        }

        // Vista previa SIN escribir en la BD: compara SAP vs tabla local y devuelve
        // únicamente los artículos que se insertarían (Nuevo) o modificarían (Actualizar).
        public async Task<ConsumiblePreviaResultado> PreviaConsumiblesSapAsync()
        {
            var itemsSap = await ObtenerRefaccionesCacheAsync();

            itemsSap = itemsSap
                .Where(x => !string.IsNullOrWhiteSpace(x.ItemCode))
                .GroupBy(x => x.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .ToList();

            if (itemsSap.Count == 0)
                throw new InvalidOperationException(
                    "SAP no devolvió consumibles con el filtro actual. No se modificó la tabla local.");

            var locales = await _context.ArticuloConsumiblesSap.AsNoTracking().ToListAsync();
            var dicLocales = locales
                .GroupBy(l => (l.ProductoCodigo ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

            var resultado = new ConsumiblePreviaResultado();

            foreach (var item in itemsSap)
            {
                var codigo = (item.ItemCode ?? "").Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(codigo))
                    continue;

                resultado.total++;

                var fila = new ConsumiblePreviaItem
                {
                    Sku = codigo,
                    Nombre = item.ItemName ?? "",
                    UnidadMedidaInventario = item.InventoryUOM ?? "",
                    U_MASTER = item.U_MASTER ?? "",
                    U_TipoporSKU = item.U_TipoporSKU ?? "",
                    U_Clas_Prod = item.U_Clas_Prod,
                    ItemsGroupCode = item.ItemsGroupCode,
                    Costo = item.AvgPrice,
                    Stock = item.QuantityOnStock,
                    Disponible = item.QuantityAvailable
                };

                if (!dicLocales.TryGetValue(codigo, out var local))
                {
                    fila.Accion = "Nuevo";
                    resultado.nuevos++;
                    resultado.items.Add(fila);
                    continue;
                }

                // Comparaciones a 2 decimales (como se muestra en pantalla). Evita
                // falsos cambios por los decimales extra que trae SAP.
                static bool DecCambio(decimal a, decimal b) =>
                    Math.Round(a, 2, MidpointRounding.AwayFromZero) !=
                    Math.Round(b, 2, MidpointRounding.AwayFromZero);

                static string Fmt(object? v) =>
                    v == null ? "—"
                    : (v is decimal d ? d.ToString("0.#####") : v.ToString() ?? "—");

                var cambios = new List<ConsumibleCambio>();

                void Add(string campo, object? antes, object? despues)
                    => cambios.Add(new ConsumibleCambio { Campo = campo, Antes = Fmt(antes), Despues = Fmt(despues) });

                if (local.ProductoNombre != (item.ItemName ?? ""))
                    Add("Descripción", local.ProductoNombre, item.ItemName ?? "");

                if (local.UnidadMedidaInventario != (item.InventoryUOM ?? ""))
                    Add("Unidad de medida inventario", local.UnidadMedidaInventario, item.InventoryUOM ?? "");

                if (local.U_MASTER != (item.U_MASTER ?? ""))
                    Add("Master", local.U_MASTER, item.U_MASTER ?? "");

                if (local.U_TipoporSKU != (item.U_TipoporSKU ?? ""))
                    Add("Tipo", local.U_TipoporSKU, item.U_TipoporSKU ?? "");

                if (item.U_Clas_Prod.HasValue && local.U_Clas_Prod != item.U_Clas_Prod)
                    Add("Clas", local.U_Clas_Prod, item.U_Clas_Prod);

                if (item.ItemsGroupCode.HasValue && local.ItemsGroupCode != item.ItemsGroupCode)
                    Add("Grupo", local.ItemsGroupCode, item.ItemsGroupCode);

                if (item.AvgPrice.HasValue && DecCambio(local.Costo ?? 0m, item.AvgPrice.Value))
                    Add("Costo", local.Costo, item.AvgPrice);

                if (item.QuantityOnStock.HasValue && DecCambio(local.Stock ?? 0m, item.QuantityOnStock.Value))
                    Add("Stock", local.Stock, item.QuantityOnStock);

                if (item.QuantityAvailable.HasValue && DecCambio(local.Disponible ?? 0m, item.QuantityAvailable.Value))
                    Add("Disponible", local.Disponible, item.QuantityAvailable);

                if (!local.Activo)
                    Add("Estado", "Inactivo", "Activo");

                if (cambios.Count > 0)
                {
                    fila.Accion = "Actualizar";
                    fila.Cambios = cambios;
                    resultado.actualizados++;
                    resultado.items.Add(fila);
                }
                else
                {
                    resultado.sinCambio++;
                }
            }

            return resultado;
        }

        // -------------------------
        // Sincronización con SQL INSERTAR CATALOGO DE SKU DE SAP A BASE DE DATOS LOCAL ARTICULOSAP
        // NOTA: NO sincroniza U_KilosCaja / kg promedio desde SAP.
        // -------------------------
        public async Task SincronizarItemsAsync()
        {
            var itemsSap = await ObtenerTodosProductosAsync();

            // Filtrar SIN MASTER por si el filtro OData no aplicó
            itemsSap = itemsSap
                .Where(x => string.IsNullOrWhiteSpace(x.U_MASTER) ||
                            !x.U_MASTER.Trim().Equals("(SIN MASTER)", StringComparison.OrdinalIgnoreCase))
                .ToList();

            // Diccionarios case-insensitive
            var dicSap = itemsSap
                .GroupBy(x => (x.ItemCode ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

            var locales = await _context.ArticuloSap.ToListAsync();

            var dicLocales = locales
                .GroupBy(l => (l.ProductoCodigo ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

            var nuevos = new List<ArticuloSap>();
            var eliminados = new List<ArticuloSap>();
            int actualizados = 0;

            // Helper: define si “viene con valor” desde SAP
            static bool HasValue(int? v) => v.HasValue;
            // static bool HasValue(int? v) => v.HasValue && v.Value != 0; // Usa esto si 0 = sin dato

            foreach (var kv in dicSap)
            {
                var sapItem = kv.Value;
                var codigo = (sapItem.ItemCode ?? "").Trim().ToUpper();

                if (string.IsNullOrWhiteSpace(codigo))
                    continue;

                if (!dicLocales.TryGetValue(kv.Key, out var local))
                {
                    // INSERTAR NUEVO
                    // IMPORTANTE:
                    // No tomar U_KilosCaja desde SAP.
                    // Se deja en 0 para que puedas capturarlo/modificarlo localmente.
                    nuevos.Add(new ArticuloSap
                    {
                        ProductoCodigo = codigo,
                        ProductoNombre = sapItem.ItemName ?? "",
                        U_MASTER = sapItem.U_MASTER ?? "",
                        U_TipoporSKU = sapItem.U_TipoporSKU ?? "",

                        // NO sincronizar kg promedio desde SAP
                        U_KilosCaja = 0,

                        // Campos INT nuevos
                        U_Clas_Prod = sapItem.U_Clas_Prod,
                        U_PRESENT = sapItem.U_PRESENT,
                        U_PorcInye = sapItem.U_PorcInye,

                        FechaModificacion = DateTime.Now
                    });
                }
                else
                {
                    bool actualizo = false;

                    if (local.ProductoNombre != (sapItem.ItemName ?? ""))
                    {
                        local.ProductoNombre = sapItem.ItemName ?? "";
                        actualizo = true;
                    }

                    if (local.U_MASTER != (sapItem.U_MASTER ?? ""))
                    {
                        local.U_MASTER = sapItem.U_MASTER ?? "";
                        actualizo = true;
                    }

                    if (local.U_TipoporSKU != (sapItem.U_TipoporSKU ?? ""))
                    {
                        local.U_TipoporSKU = sapItem.U_TipoporSKU ?? "";
                        actualizo = true;
                    }

                    // =====================================================
                    // NO ACTUALIZAR U_KilosCaja
                    // =====================================================
                    // Antes tenías esto:
                    //
                    // if (local.U_KilosCaja != sapItem.U_KilosCaja)
                    // {
                    //     local.U_KilosCaja = sapItem.U_KilosCaja;
                    //     actualizo = true;
                    // }
                    //
                    // Se quita para que SAP NO pise el kg promedio local.
                    // =====================================================

                    // SOLO ACTUALIZAR SI SAP TRAE VALOR
                    if (HasValue(sapItem.U_Clas_Prod) && local.U_Clas_Prod != sapItem.U_Clas_Prod)
                    {
                        local.U_Clas_Prod = sapItem.U_Clas_Prod;
                        actualizo = true;
                    }

                    if (HasValue(sapItem.U_PRESENT) && local.U_PRESENT != sapItem.U_PRESENT)
                    {
                        local.U_PRESENT = sapItem.U_PRESENT;
                        actualizo = true;
                    }

                    if (HasValue(sapItem.U_PorcInye) && local.U_PorcInye != sapItem.U_PorcInye)
                    {
                        local.U_PorcInye = sapItem.U_PorcInye;
                        actualizo = true;
                    }

                    if (actualizo)
                    {
                        local.FechaModificacion = DateTime.Now;
                        actualizados++;
                    }
                }
            }

            // Eliminados
            foreach (var local in locales)
            {
                var code = (local.ProductoCodigo ?? "").Trim();

                var fueraDeSap = !dicSap.ContainsKey(code);

                var esSinMaster = !string.IsNullOrWhiteSpace(local.U_MASTER) &&
                                  local.U_MASTER.Trim().Equals("(SIN MASTER)", StringComparison.OrdinalIgnoreCase);

                if (fueraDeSap || esSinMaster)
                    eliminados.Add(local);
            }

            if (nuevos.Count > 0)
                _context.ArticuloSap.AddRange(nuevos);

            if (eliminados.Count > 0)
                _context.ArticuloSap.RemoveRange(eliminados);

            await _context.SaveChangesAsync();

            Console.WriteLine(
                $"✅ Sincronización Artículos: Insertados={nuevos.Count}, Actualizados={actualizados}, Eliminados={eliminados.Count}. U_KilosCaja no se sincronizó desde SAP."
            );
        }




        //======================================
        // CATÁLOGO DE CLIENTES DESDE SAP 
        //======================================
        public async Task<List<CatalogoClienteSapViewModel>> ObtenerCatTodosClientesAsync()
        {
            // Asegura sesión en Service Layer
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var baseUrl = _config.GetSection("SapServiceLayer")["BaseUrl"].TrimEnd('/');

            // ==========================================
            // 1) Traer clientes (paginado)
            // ==========================================
            var clientes = new List<CatalogoClienteSapViewModel>();

            int bpSkip = 0;
            const int bpBatch = 1; // ajusta a tu SL (200–1000)

            while (true)
            {
                var url =
                    $"{baseUrl}/BusinessPartners?" +
                    "$filter=CardType eq 'C' and Valid eq 'tYES' " +
                    "&$select=CardCode,CardName,U_MT_Clasificacion,U_CANAL,SalesPersonCode,PriceListNum " +
                    "&$orderby=CardCode " +
                    $"&$top={bpBatch}&$skip={bpSkip}";

                var response = await GetWithReLoginAsync(url);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("value", out var value) ||
                    value.ValueKind != JsonValueKind.Array ||
                    value.GetArrayLength() == 0)
                {
                    break;
                }

                var batch = value.EnumerateArray()
                    .Select(x =>
                    {
                        int? slp = null;

                        int? priceListNum = null;

                        if (x.TryGetProperty("PriceListNum", out var pl) && pl.ValueKind != JsonValueKind.Null)
                        {
                            if (pl.ValueKind == JsonValueKind.Number && pl.TryGetInt32(out var pli))
                                priceListNum = pli;
                            else if (pl.ValueKind == JsonValueKind.String && int.TryParse(pl.GetString(), out var pls))
                                priceListNum = pls;
                        }


                        if (x.TryGetProperty("SalesPersonCode", out var sp) && sp.ValueKind != JsonValueKind.Null)
                        {
                            if (sp.ValueKind == JsonValueKind.Number && sp.TryGetInt32(out var vi)) slp = vi;
                            else if (sp.ValueKind == JsonValueKind.String && int.TryParse(sp.GetString(), out var vs)) slp = vs;
                        }

                        return new CatalogoClienteSapViewModel
                        {
                            CardCode = x.GetProperty("CardCode").GetString(),
                            CardName = x.GetProperty("CardName").GetString(),
                            U_MT_Clasificacion = x.TryGetProperty("U_MT_Clasificacion", out var clasif) ? clasif.GetString() : null,
                            U_CANAL = x.TryGetProperty("U_CANAL", out var canal) ? canal.GetString() : null,

                            SlpCode = slp,
                            SalesPersonName = null,
                            PriceListNum = priceListNum,
                            PriceListName = null
                        };
                    })
                    .ToList();

                clientes.AddRange(batch);
                bpSkip += value.GetArrayLength();

                if (value.GetArrayLength() < bpBatch) break;
            }

            // Si no hay clientes, salimos
            if (clientes.Count == 0)
                return clientes;

            // ==========================================
            // 2) Traer vendedores (paginado)
            //    ¡Clave! Antes traías sólo la primera página.
            // ==========================================
            var map = new Dictionary<int, string>();
            int spSkip = 0;
            const int spBatch = 1; // ajusta a tu SL

            while (true)
            {
                var spUrl =
                    $"{baseUrl}/SalesPersons?" +
                    "$select=SalesEmployeeCode,SalesEmployeeName" +
                    "&$orderby=SalesEmployeeCode " +
                    $"&$top={spBatch}&$skip={spSkip}";

                var spResp = await GetWithReLoginAsync(spUrl);
                spResp.EnsureSuccessStatusCode();

                var spJson = await spResp.Content.ReadAsStringAsync();
                using var spDoc = JsonDocument.Parse(spJson);

                if (!spDoc.RootElement.TryGetProperty("value", out var spVal) ||
                    spVal.ValueKind != JsonValueKind.Array ||
                    spVal.GetArrayLength() == 0)
                {
                    break;
                }

                foreach (var it in spVal.EnumerateArray())
                {
                    if (!it.TryGetProperty("SalesEmployeeCode", out var codeProp)) continue;
                    if (!it.TryGetProperty("SalesEmployeeName", out var nameProp)) continue;

                    int code;
                    if (codeProp.ValueKind == JsonValueKind.Number && codeProp.TryGetInt32(out var c1)) code = c1;
                    else if (codeProp.ValueKind == JsonValueKind.String && int.TryParse(codeProp.GetString(), out var c2)) code = c2;
                    else continue;

                    var name = nameProp.ValueKind == JsonValueKind.String ? (nameProp.GetString() ?? "") : "";

                    if (!map.ContainsKey(code))
                        map[code] = name;
                }

                spSkip += spVal.GetArrayLength();
                if (spVal.GetArrayLength() < spBatch) break;
            }

            // ==========================================
            // 3) Asignar nombre al cliente
            // ==========================================
            if (map.Count > 0)
            {
                foreach (var c in clientes)
                {
                    if (c.SlpCode.HasValue && map.TryGetValue(c.SlpCode.Value, out var nombre))
                        c.SalesPersonName = nombre;
                }
            }

            return clientes;
        }




        //======================================
        // SINCRONIZAR CLIENTES SAP → SQL LOCAL
        //======================================
        public async Task SincronizarClientesAsync()
        {
            var clientesSap = await ObtenerCatTodosClientesAsync(); // ← ya trae VendedorId/VendedorNombre
            var listasPrecio = await _context.ListaPreciosSap.ToDictionaryAsync(x => x.PriceListNum, x => x.PriceListName);


            foreach (var item in clientesSap)
            {
                var priceListName = "";

                if (item.PriceListNum.HasValue &&
                    listasPrecio.TryGetValue(item.PriceListNum.Value, out var nombreLista))
                {
                    priceListName = nombreLista ?? "";
                }

                var existente = await _context.ClienteSap
                    .FirstOrDefaultAsync(x => x.Cliente == item.CardCode);

                if (existente == null)
                {
                    var nuevo = new ClienteSap
                    {
                        Cliente = item.CardCode ?? "",
                        Nombrecliente = item.CardName ?? "",
                        U_MT_Clasificacion = item.U_MT_Clasificacion ?? "",
                        U_CANAL = item.U_CANAL ?? "",
                        // 👇 nuevos
                        VendedorId = item.SlpCode,
                        VendedorNombre = item.SalesPersonName ?? "",

                        PriceListNum = item.PriceListNum,
                        PriceListName = priceListName,

                        FechaModificacion = DateTime.Now
                    };

                    _context.ClienteSap.Add(nuevo);
                }
                else
                {
                    bool actualizo = false;

                    if (existente.Nombrecliente != (item.CardName ?? ""))
                    { existente.Nombrecliente = item.CardName ?? ""; actualizo = true; }

                    if ((existente.U_MT_Clasificacion ?? "") != (item.U_MT_Clasificacion ?? ""))
                    { existente.U_MT_Clasificacion = item.U_MT_Clasificacion ?? ""; actualizo = true; }

                    if ((existente.U_CANAL ?? "") != (item.U_CANAL ?? ""))
                    { existente.U_CANAL = item.U_CANAL ?? ""; actualizo = true; }

                    // 👇 comparar y actualizar vendedor
                    if (existente.VendedorId != item.SlpCode)
                    { existente.VendedorId = item.SlpCode; actualizo = true; }

                    if ((existente.VendedorNombre ?? "") != (item.SalesPersonName ?? ""))
                    { existente.VendedorNombre = item.SalesPersonName ?? ""; actualizo = true; }

                    if (existente.PriceListNum != item.PriceListNum)
                    {
                        existente.PriceListNum = item.PriceListNum;
                        actualizo = true;
                    }

                    if ((existente.PriceListName ?? "") != priceListName)
                    {
                        existente.PriceListName = priceListName;
                        actualizo = true;
                    }

                    if (actualizo)
                        existente.FechaModificacion = DateTime.Now;
                }
            }

            await _context.SaveChangesAsync();
        }



        //==============================================
        // CATALOGO DE PRECIO POR CLIENTE Y KG PROMEDIO
        //==============================================
        public async Task<List<CatProductoPriceViewModel>> CATPrecioArticuloClienteAsync()
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var baseUrl = settings["BaseUrl"].TrimEnd('/');
            var productos = new List<CatProductoPriceViewModel>();

            // 1) Obtener SOLO CLIENTES con su lista de precios (PAGINADO)
            var clientesPorLista = new Dictionary<int, List<string>>();

            int skipBP = 0;
            int topBP = 1;          // trae de 1000 en 1000
            bool moreBP = true;

            while (moreBP)
            {
                var clientesUrl = $"{baseUrl}/BusinessPartners" +
                                  "?$select=CardCode,PriceListNum,CardType,Valid" +
                                  "&$filter=CardType eq 'cCustomer' and Valid eq 'tYES'" +
                                  $"&$top={topBP}&$skip={skipBP}";

                var clientesResponse = await GetWithReLoginAsync(clientesUrl);
                clientesResponse.EnsureSuccessStatusCode();

                var clientesJson = await clientesResponse.Content.ReadAsStringAsync();
                using var clientesDoc = JsonDocument.Parse(clientesJson);

                if (!clientesDoc.RootElement.TryGetProperty("value", out var clientesArray) ||
                    clientesArray.GetArrayLength() == 0)
                    break;

                foreach (var cliente in clientesArray.EnumerateArray())
                {
                    var cardCode = cliente.GetProperty("CardCode").GetString();

                    if (!cliente.TryGetProperty("PriceListNum", out var plProp) ||
                         plProp.ValueKind != JsonValueKind.Number)
                        continue; // clientes sin lista por defecto

                    int listNum = plProp.GetInt32();

                    if (!clientesPorLista.TryGetValue(listNum, out var lista))
                        clientesPorLista[listNum] = lista = new List<string>();

                    if (!string.IsNullOrWhiteSpace(cardCode))
                        lista.Add(cardCode);
                }

                skipBP += topBP;
                moreBP = clientesArray.GetArrayLength() == topBP;
            }

            Console.WriteLine($"Listas con clientes: {clientesPorLista.Count}");

            // 2) Nombres de listas de precios (si tienes muchas, páginalas igual)
            var nombresListas = new Dictionary<int, string>();
            {
                var listasUrl = $"{baseUrl}/PriceLists?$select=PriceListNo,PriceListName&$top=1000&$skip=0";
                var listasResponse = await GetWithReLoginAsync(listasUrl);
                listasResponse.EnsureSuccessStatusCode();

                var listasJson = await listasResponse.Content.ReadAsStringAsync();
                using var listasDoc = JsonDocument.Parse(listasJson);

                if (listasDoc.RootElement.TryGetProperty("value", out var listasArray))
                {
                    foreach (var lista in listasArray.EnumerateArray())
                    {
                        if (!lista.TryGetProperty("PriceListNo", out var idProp) || idProp.ValueKind != JsonValueKind.Number)
                            continue;

                        int id = idProp.GetInt32();
                        string name = lista.TryGetProperty("PriceListName", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                            ? nameProp.GetString() ?? ""
                            : "";
                        nombresListas[id] = name;
                    }
                }
            }

            // 3) Items con precios (PAGINADO + filtro ENCODEADO)
            int skip = 0;
            int top = 1; // sube el tamaño para traer más rápido
            bool more = true;

            // Si quieres filtrar Items:
            string filtro = "U_TipoporSKU ge '1' and U_MASTER ne '(SIN MASTER)'";
            string filtroEncoded = Uri.EscapeDataString(filtro); // <-- importante

            while (more)
            {
                var url = $"{baseUrl}/Items?$select=ItemCode,ItemPrices&$filter={filtroEncoded}&$top={top}&$skip={skip}";
                // Si no quieres filtrar:
                // var url = $"{baseUrl}/Items?$select=ItemCode,ItemPrices&$top={top}&$skip={skip}";

                var response = await GetWithReLoginAsync(url);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("value", out var itemsArray) ||
                    itemsArray.GetArrayLength() == 0)
                    break;

                foreach (var item in itemsArray.EnumerateArray())
                {
                    string itemCode = item.GetProperty("ItemCode").GetString() ?? "";

                    if (item.TryGetProperty("ItemPrices", out var pricesArray) &&
                        pricesArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var priceEntry in pricesArray.EnumerateArray())
                        {
                            if (!priceEntry.TryGetProperty("PriceList", out var plProp) ||
                                 plProp.ValueKind != JsonValueKind.Number)
                                continue;

                            int priceListNum = plProp.GetInt32();
                            decimal precio = priceEntry.TryGetProperty("Price", out var priceProp) && priceProp.ValueKind == JsonValueKind.Number
                                ? priceProp.GetDecimal()
                                : 0m;

                            // Si quieres TODO, no descartes:
                            // if (precio <= 1) continue;

                            if (!clientesPorLista.TryGetValue(priceListNum, out var clientes))
                                continue; // esa lista no la usa ningún cliente activo

                            string priceListName = nombresListas.TryGetValue(priceListNum, out var n) ? n : "";

                            foreach (var cliente in clientes)
                            {
                                productos.Add(new CatProductoPriceViewModel
                                {
                                    ItemCode = itemCode,
                                    Precio = precio,
                                    CardCode = cliente,
                                    PriceListNum = priceListNum,
                                    PriceListName = priceListName
                                });
                            }
                        }
                    }
                }

                skip += top;
                more = itemsArray.GetArrayLength() == top;
            }

            Console.WriteLine($"Productos recolectados: {productos.Count}");
            return productos;
        }



        //=============================================================
        // CATALOGO DE PRECIO POR CLIENTE Y KG PROMEDIO SAP → SQL LOCAL
        //=============================================================

        public async Task<int> SincronizarCatalogoPrecioAsync()
        {
            try
            {
                // (Opcional) aumenta timeout mientras afinas índices
                _context.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));

                // 1) Trae catálogo actual desde SAP
                var nuevos = await CATPrecioArticuloClienteAsync();
                if (nuevos == null || nuevos.Count == 0) return 0;

                var ahora = DateTime.Now;

                // 2) Normaliza y proyecta
                var nuevosNorm = nuevos
                    .Select(p => new CatalogoPrecioSap
                    {
                        ProductoCodigo = (p.ItemCode ?? "").Trim().ToUpper(),
                        Cliente = (p.CardCode ?? "").Trim().ToUpper(),
                        PriceListNum = p.PriceListNum,
                        PriceListName = p.PriceListName ?? "",
                        Precio = p.Precio,
                        FechaModificacion = ahora
                    })
                    .Where(x => !string.IsNullOrWhiteSpace(x.ProductoCodigo) && !string.IsNullOrWhiteSpace(x.Cliente))
                    .ToList();

                if (nuevosNorm.Count == 0) return 0;

                // ⚠️ Si SAP manda duplicados por (Producto,Cliente,Lista), nos quedamos con el último
                string KeyOf(string prod, string cli, int pl) => $"{prod}||{cli}||{pl}";

                var dictNuevos = nuevosNorm
                    .GroupBy(x => KeyOf(x.ProductoCodigo, x.Cliente, x.PriceListNum))
                    .ToDictionary(g => g.Key, g => g.Last()); // elige la última ocurrencia

                var listasPresentes = dictNuevos.Values.Select(x => x.PriceListNum).Distinct().ToList();

                // 3) Carga existentes relevantes desde SQL
                var existentes = await _context.CatalogoPrecioSap
                    .Where(x => listasPresentes.Contains(x.PriceListNum))
                    .Select(x => new
                    {
                        x.Id,
                        x.ProductoCodigo,
                        x.Cliente,
                        x.PriceListNum,
                        x.PriceListName,
                        x.Precio
                    })
                    .AsNoTracking()
                    .ToListAsync();

                var dictExistentes = existentes
                    .GroupBy(e => KeyOf(e.ProductoCodigo, e.Cliente, e.PriceListNum))
                    .ToDictionary(g => g.Key, g => g.Last());

                // 4) Determina inserts / updates / deletes
                var aInsertar = new List<CatalogoPrecioSap>();
                var aActualizar = new List<CatalogoPrecioSap>();

                foreach (var (key, nuevo) in dictNuevos)
                {
                    if (!dictExistentes.TryGetValue(key, out var ex))
                    {
                        aInsertar.Add(nuevo);
                    }
                    else
                    {
                        bool cambiaPrecio = ex.Precio != nuevo.Precio;
                        bool cambiaNombre = (ex.PriceListName ?? "") != (nuevo.PriceListName ?? "");
                        if (cambiaPrecio || cambiaNombre)
                        {
                            aActualizar.Add(new CatalogoPrecioSap
                            {
                                Id = ex.Id,            // ⚠️ requerido si tu PK es Identity
                                ProductoCodigo = nuevo.ProductoCodigo,
                                Cliente = nuevo.Cliente,
                                PriceListNum = nuevo.PriceListNum,
                                PriceListName = nuevo.PriceListName,
                                Precio = nuevo.Precio,
                                FechaModificacion = ahora
                            });
                        }
                    }
                }

                var clavesNuevas = new HashSet<string>(dictNuevos.Keys);
                var clavesAEliminar = dictExistentes.Keys.Where(k => !clavesNuevas.Contains(k)).ToList();

                using var tx = await _context.Database.BeginTransactionAsync();

                // 5) DELETES (lotes)
                if (clavesAEliminar.Count > 0)
                {
                    const int loteDel = 1000;
                    for (int i = 0; i < clavesAEliminar.Count; i += loteDel)
                    {
                        var bloque = clavesAEliminar.Skip(i).Take(loteDel).ToList();

                        // Rompe cada clave, con TryParse seguro
                        var triples = new List<(string prod, string cli, int pl)>(bloque.Count);
                        foreach (var k in bloque)
                        {
                            var parts = k.Split("||");
                            if (parts.Length != 3) continue;
                            if (!int.TryParse(parts[2], out var pl)) continue;
                            triples.Add((parts[0], parts[1], pl));
                        }
                        if (triples.Count == 0) continue;

                        // EF Core 7+ (fast path)
                        var soportaExecuteDelete = true;
                        try
                        {
                            foreach (var t in triples)
                            {
                                // Una llamada por triple. Si son muchos, considera EFCore.BulkExtensions
                                await _context.CatalogoPrecioSap
                                    .Where(x => x.ProductoCodigo == t.prod && x.Cliente == t.cli && x.PriceListNum == t.pl)
                                    .ExecuteDeleteAsync();
                            }
                        }
                        catch (NotSupportedException)
                        {
                            soportaExecuteDelete = false;
                        }

                        // Fallback EF Core < 7: RemoveRange por batch
                        if (!soportaExecuteDelete)
                        {
                            // Trae entidades a borrar en este bloque
                            var toDel = new List<CatalogoPrecioSap>();
                            foreach (var t in triples)
                            {
                                var tmp = await _context.CatalogoPrecioSap
                                    .Where(x => x.ProductoCodigo == t.prod && x.Cliente == t.cli && x.PriceListNum == t.pl)
                                    .ToListAsync();
                                toDel.AddRange(tmp);
                            }

                            if (toDel.Count > 0)
                            {
                                _context.CatalogoPrecioSap.RemoveRange(toDel);
                                await _context.SaveChangesAsync();
                            }
                        }
                    }
                }

                // 6) INSERTS (lotes)
                if (aInsertar.Count > 0)
                {
                    const int loteIns = 1000;
                    for (int i = 0; i < aInsertar.Count; i += loteIns)
                    {
                        var bloque = aInsertar.Skip(i).Take(loteIns).ToList();
                        await _context.CatalogoPrecioSap.AddRangeAsync(bloque);
                        await _context.SaveChangesAsync();
                    }
                }

                // 7) UPDATES (lotes)
                if (aActualizar.Count > 0)
                {
                    const int loteUpd = 1000;
                    for (int i = 0; i < aActualizar.Count; i += loteUpd)
                    {
                        var bloque = aActualizar.Skip(i).Take(loteUpd).ToList();
                        foreach (var row in bloque)
                        {
                            // Attach por Id
                            _context.CatalogoPrecioSap.Attach(row);
                            _context.Entry(row).Property(x => x.PriceListName).IsModified = true;
                            _context.Entry(row).Property(x => x.Precio).IsModified = true;
                            _context.Entry(row).Property(x => x.FechaModificacion).IsModified = true;
                        }
                        await _context.SaveChangesAsync();
                    }
                }

                await tx.CommitAsync();

                var totalCambios = aInsertar.Count + aActualizar.Count + clavesAEliminar.Count;
                Console.WriteLine($"Insertados: {aInsertar.Count}, Actualizados: {aActualizar.Count}, Eliminados: {clavesAEliminar.Count}");
                return totalCambios;
            }
            catch (DbUpdateException dbex)
            {
                var baseMsg = dbex.GetBaseException()?.Message ?? "Sin base exception";
                throw new Exception($"Fallo al guardar en SQL: {dbex.Message} | Base: {baseMsg}", dbex);
            }
            catch (Exception ex)
            {
                var inner = ex.InnerException?.Message ?? "Sin inner exception";
                throw new Exception($"Error al sincronizar catálogo de precios: {ex.Message} | Inner: {inner}", ex);
            }
        }


        public async Task<(
            bool ok,
            string? response,
            string? error,
            int statusCode)> GetAsync(string endpoint)
        {
            try
            {
                for (var intento = 0; intento < 2; intento++)
                {
                    var (loginOk, loginError) = await EnsureLoginAsync();

                    if (!loginOk)
                        return (false, null, loginError, 0);

                    using var resp = await _httpClient.GetAsync(endpoint);
                    var body = await resp.Content.ReadAsStringAsync();

                    if (intento == 0 && EsSesionSapExpirada(resp.StatusCode, body))
                    {
                        await ForzarLoginAsync();
                        continue;
                    }

                    if (!resp.IsSuccessStatusCode)
                        return (false, body, body, (int)resp.StatusCode);

                    return (true, body, null, (int)resp.StatusCode);
                }

                return (
                    false,
                    null,
                    "No fue posible restablecer la sesión de SAP Service Layer.",
                    500);
            }
            catch (Exception ex)
            {
                return (false, null, ex.GetBaseException().Message, 0);
            }
        }


        // ============================================================================
        // PROVEEDORES SAP
        // Pegar DENTRO de la clase SapServiceLayerClient.
        // ============================================================================

        private static string SapString(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var value) ||
                value.ValueKind == JsonValueKind.Null ||
                value.ValueKind == JsonValueKind.Undefined)
                return string.Empty;

            return value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : value.ToString();
        }

        private static int? SapInt(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var value) ||
                value.ValueKind == JsonValueKind.Null ||
                value.ValueKind == JsonValueKind.Undefined)
                return null;

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
                return number;

            if (int.TryParse(value.ToString(), out var parsed))
                return parsed;

            return null;
        }

        private static decimal SapDecimal(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var value) ||
                value.ValueKind == JsonValueKind.Null ||
                value.ValueKind == JsonValueKind.Undefined)
                return 0m;

            if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
                return number;

            return decimal.TryParse(
                value.ToString(),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed)
                    ? parsed
                    : 0m;
        }

        private static bool SapYes(JsonElement element, string property)
        {
            var value = SapString(element, property);

            return value.Equals("tYES", StringComparison.OrdinalIgnoreCase) ||
                   value.Equals("Y", StringComparison.OrdinalIgnoreCase) ||
                   value.Equals("YES", StringComparison.OrdinalIgnoreCase) ||
                   value.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
                   value.Equals("1", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<Dictionary<int, string>> ObtenerGruposProveedorSapAsync(
            string baseUrl,
            CancellationToken ct)
        {
            var result = new Dictionary<int, string>();

            try
            {
                var url =
                    $"{baseUrl}/BusinessPartnerGroups" +
                    "?$select=Code,Name,Type" +
                    "&$orderby=Code";

                using var response = await GetWithReLoginAsync(url);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync(ct);
                using var document = JsonDocument.Parse(json);

                if (!document.RootElement.TryGetProperty("value", out var rows) ||
                    rows.ValueKind != JsonValueKind.Array)
                    return result;

                foreach (var row in rows.EnumerateArray())
                {
                    var code = SapInt(row, "Code");
                    var name = SapString(row, "Name");
                    var type = SapString(row, "Type");

                    if (!code.HasValue)
                        continue;

                    // Algunas versiones devuelven el enum como nombre y otras como valor.
                    bool esGrupoProveedor =
                        string.IsNullOrWhiteSpace(type) ||
                        type.Equals("bbpgt_VendorGroup", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("S", StringComparison.OrdinalIgnoreCase);

                    if (esGrupoProveedor)
                        result[code.Value] = name;
                }
            }
            catch
            {
                // El catálogo principal puede sincronizarse aunque falle el nombre del grupo.
            }

            return result;
        }

        private async Task<Dictionary<int, string>> ObtenerCondicionesPagoSapAsync(
            string baseUrl,
            CancellationToken ct)
        {
            var result = new Dictionary<int, string>();

            try
            {
                var url =
                    $"{baseUrl}/PaymentTermsTypes" +
                    "?$select=GroupNumber,PaymentTermsGroupName" +
                    "&$orderby=GroupNumber";

                using var response = await GetWithReLoginAsync(url);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync(ct);
                using var document = JsonDocument.Parse(json);

                if (!document.RootElement.TryGetProperty("value", out var rows) ||
                    rows.ValueKind != JsonValueKind.Array)
                    return result;

                foreach (var row in rows.EnumerateArray())
                {
                    var code = SapInt(row, "GroupNumber");
                    var name = SapString(row, "PaymentTermsGroupName");

                    if (code.HasValue)
                        result[code.Value] = name;
                }
            }
            catch
            {
                // No bloquear la sincronización del proveedor.
            }

            return result;
        }

        public async Task<List<CatalogoProveedorSapViewModel>> ObtenerCatTodosProveedoresAsync(
            CancellationToken ct = default)
        {
            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var baseUrl = (_config.GetSection("SapServiceLayer")["BaseUrl"] ?? "")
                .TrimEnd('/');

            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException(
                    "No está configurado SapServiceLayer:BaseUrl.");

            var grupos = await ObtenerGruposProveedorSapAsync(baseUrl, ct);
            var condiciones = await ObtenerCondicionesPagoSapAsync(baseUrl, ct);

            var proveedores = new List<CatalogoProveedorSapViewModel>();

            int skip = 0;
            const int batchSize = 1;

            while (true)
            {
                // 'S' es el valor del enum proveedor. SAP también lo representa como cSupplier.
                var url =
                    $"{baseUrl}/BusinessPartners?" +
                    "$filter=CardType eq 'S'" +
                    "&$select=" +
                    "CardCode,CardName,CardForeignName,FederalTaxID," +
                    "Phone1,Cellular,EmailAddress,Currency,GroupCode," +
                    "PayTermsGrpCode,CurrentAccountBalance,Valid,Frozen," +
                    "Address,ZipCode,City,County,Country" +
                    "&$orderby=CardCode" +
                    $"&$top={batchSize}&$skip={skip}";

                using var response = await GetWithReLoginAsync(url);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync(ct);
                using var document = JsonDocument.Parse(json);

                if (!document.RootElement.TryGetProperty("value", out var rows) ||
                    rows.ValueKind != JsonValueKind.Array ||
                    rows.GetArrayLength() == 0)
                    break;

                foreach (var row in rows.EnumerateArray())
                {
                    var groupCode = SapInt(row, "GroupCode");
                    var paymentCode = SapInt(row, "PayTermsGrpCode");

                    proveedores.Add(new CatalogoProveedorSapViewModel
                    {
                        CardCode = SapString(row, "CardCode"),
                        CardName = SapString(row, "CardName"),
                        CardForeignName = SapString(row, "CardForeignName"),
                        FederalTaxID = SapString(row, "FederalTaxID"),
                        Phone1 = SapString(row, "Phone1"),
                        Cellular = SapString(row, "Cellular"),
                        EmailAddress = SapString(row, "EmailAddress"),
                        Currency = SapString(row, "Currency"),
                        GroupCode = groupCode,
                        GroupName =
                            groupCode.HasValue &&
                            grupos.TryGetValue(groupCode.Value, out var groupName)
                                ? groupName
                                : string.Empty,
                        PayTermsGrpCode = paymentCode,
                        PaymentTermsName =
                            paymentCode.HasValue &&
                            condiciones.TryGetValue(paymentCode.Value, out var paymentName)
                                ? paymentName
                                : string.Empty,
                        CurrentAccountBalance = SapDecimal(row, "CurrentAccountBalance"),
                        Address = SapString(row, "Address"),
                        ZipCode = SapString(row, "ZipCode"),
                        City = SapString(row, "City"),
                        County = SapString(row, "County"),
                        Country = SapString(row, "Country"),
                        Active = SapYes(row, "Valid"),
                        Frozen = SapYes(row, "Frozen")
                    });
                }

                int received = rows.GetArrayLength();
                skip += received;

                if (received < batchSize)
                    break;
            }

            return proveedores;
        }

        public async Task<(int totalSap, int insertados, int actualizados, int fueraDeSap)>
            SincronizarProveedoresAsync(CancellationToken ct = default)
        {
            var proveedoresSap = await ObtenerCatTodosProveedoresAsync(ct);

            var proveedoresLocales = await _context.ProveedorSap
                .ToDictionaryAsync(x => x.Proveedor, StringComparer.OrdinalIgnoreCase, ct);

            var encontradosSap = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int insertados = 0;
            int actualizados = 0;

            foreach (var item in proveedoresSap)
            {
                var codigo = (item.CardCode ?? string.Empty).Trim();

                if (string.IsNullOrWhiteSpace(codigo))
                    continue;

                encontradosSap.Add(codigo);

                if (!proveedoresLocales.TryGetValue(codigo, out var local))
                {
                    local = new ProveedorSap
                    {
                        Proveedor = codigo
                    };

                    _context.ProveedorSap.Add(local);
                    proveedoresLocales[codigo] = local;
                    insertados++;
                }
                else
                {
                    actualizados++;
                }

                local.NombreProveedor = (item.CardName ?? string.Empty).Trim();
                local.NombreExtranjero = (item.CardForeignName ?? string.Empty).Trim();
                local.RFC = (item.FederalTaxID ?? string.Empty).Trim();
                local.Telefono = (item.Phone1 ?? string.Empty).Trim();
                local.Celular = (item.Cellular ?? string.Empty).Trim();
                local.Correo = (item.EmailAddress ?? string.Empty).Trim();
                local.Moneda = (item.Currency ?? string.Empty).Trim();
                local.GrupoId = item.GroupCode;
                local.GrupoNombre = (item.GroupName ?? string.Empty).Trim();
                local.CondicionPagoId = item.PayTermsGrpCode;
                local.CondicionPagoNombre = (item.PaymentTermsName ?? string.Empty).Trim();
                local.SaldoCuenta = item.CurrentAccountBalance;
                local.Direccion = (item.Address ?? string.Empty).Trim();
                local.Ciudad = (item.City ?? string.Empty).Trim();
                local.Estado = (item.County ?? string.Empty).Trim();
                local.Pais = (item.Country ?? string.Empty).Trim();
                local.CodigoPostal = (item.ZipCode ?? string.Empty).Trim();
                local.Activo = item.Active && !item.Frozen;
                local.Congelado = item.Frozen;
                local.ExisteEnSap = true;
                local.FechaModificacion = DateTime.Now;
            }

            int fueraDeSap = 0;

            foreach (var local in proveedoresLocales.Values)
            {
                if (encontradosSap.Contains(local.Proveedor))
                    continue;

                if (local.ExisteEnSap || local.Activo)
                {
                    local.ExisteEnSap = false;
                    local.Activo = false;
                    local.FechaModificacion = DateTime.Now;
                    fueraDeSap++;
                }
            }

            await _context.SaveChangesAsync(ct);

            return (
                totalSap: proveedoresSap.Count,
                insertados,
                actualizados,
                fueraDeSap);
        }


        // ============================================================================
        // PEGAR DENTRO DE LA CLASE SapServiceLayerClient
        // Requiere: using Plataforma_CG.ViewModels;
        // Estos métodos reutilizan LoginAsync() y GetWithReLoginAsync() que ya tienes.
        // ============================================================================

        public async Task<EstadoFacturaCobranzaSapViewModel?> ObtenerEstadoFacturaCobranzaAsync(
            int docEntry,
            CancellationToken ct = default)
        {
            if (docEntry <= 0)
                return null;

            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var baseUrl = settings["BaseUrl"]?.TrimEnd('/');

            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException("No está configurado SapServiceLayer:BaseUrl.");

            var url =
                $"{baseUrl}/Invoices({docEntry})" +
                "?$select=DocEntry,DocNum,CardCode,DocDate,DocDueDate,DocTotal,PaidToDate,DocCurrency,DocumentStatus,Cancelled";

            ct.ThrowIfCancellationRequested();
            using var response = await GetWithReLoginAsync(url);
            ct.ThrowIfCancellationRequested();

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                var errorSap = await response.Content.ReadAsStringAsync();
                throw new InvalidOperationException(
                    $"SAP no pudo consultar la factura DocEntry {docEntry}. " +
                    $"HTTP {(int)response.StatusCode}. {errorSap}");
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var x = doc.RootElement;

            decimal ObtenerDecimal(string propiedad)
            {
                if (!x.TryGetProperty(propiedad, out var p))
                    throw new InvalidOperationException($"Factura {docEntry}: SAP no devolvió {propiedad}.");

                if (p.ValueKind == JsonValueKind.Number)
                    return p.GetDecimal();

                if (p.ValueKind == JsonValueKind.String &&
                    decimal.TryParse(
                        p.GetString(),
                        System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var valor))
                {
                    return valor;
                }

                throw new InvalidOperationException($"Factura {docEntry}: valor inválido de {propiedad}.");
            }

            DateTime? ObtenerFecha(string propiedad)
            {
                if (!x.TryGetProperty(propiedad, out var p) ||
                    p.ValueKind != JsonValueKind.String)
                    return null;

                return DateTime.TryParse(p.GetString(), out var fecha)
                    ? fecha.Date
                    : null;
            }

            var total = ObtenerDecimal("DocTotal");
            var pagado = ObtenerDecimal("PaidToDate");
            var pendiente = Math.Max(0m, total - pagado);

            if (!x.TryGetProperty("DocEntry", out var identidad) ||
                !identidad.TryGetInt32(out var entradaReal) || entradaReal != docEntry ||
                !x.TryGetProperty("CardCode", out var clienteReal) ||
                clienteReal.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(clienteReal.GetString()))
                throw new InvalidOperationException($"Factura {docEntry}: identidad SAP inválida.");

            var cancelled =
                x.TryGetProperty("Cancelled", out var c)
                    ? c.GetString() ?? ""
                    : "";

            if (!new[] { "tNO", "N", "tYES", "Y", "C" }.Contains(cancelled, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Factura {docEntry}: indicador Cancelled desconocido: {cancelled}.");

            return new EstadoFacturaCobranzaSapViewModel
            {
                DocEntry =
                    x.TryGetProperty("DocEntry", out var de) &&
                    de.ValueKind == JsonValueKind.Number
                        ? de.GetInt32()
                        : docEntry,

                DocNum =
                    x.TryGetProperty("DocNum", out var dn) &&
                    dn.ValueKind == JsonValueKind.Number
                        ? dn.GetInt32()
                        : 0,

                CardCode =
                    x.TryGetProperty("CardCode", out var cc) &&
                    cc.ValueKind == JsonValueKind.String
                        ? cc.GetString() ?? ""
                        : "",

                FechaDocumento = ObtenerFecha("DocDate"),
                FechaVencimiento = ObtenerFecha("DocDueDate"),

                DocTotal =
                    decimal.Round(total, 2, MidpointRounding.AwayFromZero),

                PaidToDate =
                    decimal.Round(pagado, 2, MidpointRounding.AwayFromZero),

                Pendiente =
                    decimal.Round(pendiente, 2, MidpointRounding.AwayFromZero),

                Moneda =
                    x.TryGetProperty("DocCurrency", out var cur) &&
                    cur.ValueKind == JsonValueKind.String
                        ? cur.GetString() ?? ""
                        : "",

                DocumentStatus =
                    x.TryGetProperty("DocumentStatus", out var st) &&
                    st.ValueKind == JsonValueKind.String
                        ? st.GetString() ?? ""
                        : "",

                Cancelada =
                    cancelled.Equals("tYES", StringComparison.OrdinalIgnoreCase) ||
                    cancelled.Equals("Y", StringComparison.OrdinalIgnoreCase) ||
                    cancelled.Equals("C", StringComparison.OrdinalIgnoreCase)
            };
        }


        public async Task<List<PagoAplicadoFacturaSapViewModel>> ObtenerPagosAplicadosClienteAsync(
            string cardCode,
            DateTime fechaDesde,
            CancellationToken ct = default)
        {
            var resultado =
                new List<PagoAplicadoFacturaSapViewModel>();

            if (string.IsNullOrWhiteSpace(cardCode))
                return resultado;

            if (!_httpClient.DefaultRequestHeaders.Contains("Cookie"))
                await LoginAsync();

            var settings = _config.GetSection("SapServiceLayer");
            var baseUrl = settings["BaseUrl"]?.TrimEnd('/');

            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException(
                    "No está configurado SapServiceLayer:BaseUrl.");

            var codigo =
                cardCode
                    .Trim()
                    .Replace("'", "''");

            var desde =
                fechaDesde.Date.ToString("yyyy-MM-dd");

            // No usamos $select porque necesitamos PaymentInvoices.
            string? urlActual =
                $"{baseUrl}/IncomingPayments" +
                $"?$filter=CardCode eq '{codigo}' and DocDate ge '{desde}'" +
                "&$orderby=DocDate desc";

            var paginas = new HashSet<string>(StringComparer.Ordinal);
            while (!string.IsNullOrWhiteSpace(urlActual))
            {
                ct.ThrowIfCancellationRequested();

                if (!paginas.Add(urlActual))
                    throw new InvalidOperationException("SAP devolvió una página de pagos repetida.");

                using var response =
                    await GetWithReLoginAsync(urlActual);

                if (!response.IsSuccessStatusCode)
                {
                    var errorSap =
                        await response.Content.ReadAsStringAsync();

                    throw new InvalidOperationException(
                        $"SAP no pudo consultar pagos recibidos del cliente {cardCode}. " +
                        $"HTTP {(int)response.StatusCode}. {errorSap}");
                }

                var json =
                    await response.Content.ReadAsStringAsync();

                using var doc =
                    JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("value", out var value) &&
                    value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var resumen in value.EnumerateArray())
                    {
                        ct.ThrowIfCancellationRequested();
                        var pago = resumen;
                        // Algunas respuestas de colección no incluyen PaymentInvoices.
                        if (!pago.TryGetProperty("PaymentInvoices", out var detalle) ||
                            detalle.ValueKind != JsonValueKind.Array)
                        {
                            if (!pago.TryGetProperty("DocEntry", out var entrada) ||
                                !entrada.TryGetInt32(out var idPago) || idPago <= 0)
                                throw new InvalidOperationException("SAP devolvió un pago sin DocEntry.");
                            using var respuestaDetalle = await GetWithReLoginAsync(
                                $"{baseUrl}/IncomingPayments({idPago})");
                            var jsonDetalle = await respuestaDetalle.Content.ReadAsStringAsync();
                            if (!respuestaDetalle.IsSuccessStatusCode)
                                throw new InvalidOperationException($"SAP no pudo consultar pago {idPago}. HTTP {(int)respuestaDetalle.StatusCode}. {jsonDetalle}");
                            using var documentoDetalle = JsonDocument.Parse(jsonDetalle);
                            pago = documentoDetalle.RootElement.Clone();
                        }
                        var cancelled =
                            pago.TryGetProperty("Cancelled", out var c)
                                ? c.GetString() ?? ""
                                : "";

                        if (cancelled.Equals("tYES", StringComparison.OrdinalIgnoreCase) ||
                            cancelled.Equals("Y", StringComparison.OrdinalIgnoreCase) ||
                            cancelled.Equals("C", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var pagoDocEntry =
                            pago.TryGetProperty("DocEntry", out var pde) &&
                            pde.ValueKind == JsonValueKind.Number
                                ? pde.GetInt32()
                                : 0;

                        int? pagoDocNum =
                            pago.TryGetProperty("DocNum", out var pdn) &&
                            pdn.ValueKind == JsonValueKind.Number
                                ? pdn.GetInt32()
                                : null;

                        DateTime? fechaPagoCabecera = null;

                        if (pago.TryGetProperty("DocDate", out var pfd) &&
                            pfd.ValueKind == JsonValueKind.String &&
                            DateTime.TryParse(pfd.GetString(), out var fechaPago))
                        {
                            fechaPagoCabecera = fechaPago.Date;
                        }

                        var referencia =
                            pago.TryGetProperty("Reference2", out var pr) &&
                            pr.ValueKind == JsonValueKind.String
                                ? pr.GetString()
                                : null;

                        var comentario =
                            pago.TryGetProperty("Remarks", out var pc) &&
                            pc.ValueKind == JsonValueKind.String
                                ? pc.GetString()
                                : null;

                        if (!pago.TryGetProperty("PaymentInvoices", out var lineas) ||
                            lineas.ValueKind != JsonValueKind.Array)
                        {
                            throw new InvalidOperationException($"SAP no devolvió PaymentInvoices para pago {pagoDocEntry}.");
                        }

                        foreach (var linea in lineas.EnumerateArray())
                        {
                            if (!linea.TryGetProperty("DocEntry", out var facturaEntryProp) ||
                                facturaEntryProp.ValueKind != JsonValueKind.Number)
                            {
                                continue;
                            }

                            var facturaDocEntry =
                                facturaEntryProp.GetInt32();

                            // Si SAP expone InvoiceType, sólo tomamos facturas.
                            if (linea.TryGetProperty("InvoiceType", out var tipoProp) &&
                                tipoProp.ValueKind == JsonValueKind.String)
                            {
                                var tipo =
                                    tipoProp.GetString() ?? "";

                                if (!string.IsNullOrWhiteSpace(tipo) &&
                                    !tipo.Equals("13", StringComparison.OrdinalIgnoreCase) &&
                                    !tipo.Equals(
                                        "it_Invoice",
                                        StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }
                            }

                            if (!linea.TryGetProperty("SumApplied", out var suma) ||
                                !decimal.TryParse(suma.ToString(),
                                    System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    out var montoAplicado))
                                throw new InvalidOperationException($"Pago {pagoDocEntry}: SumApplied inválido.");

                            DateTime? fechaAplicacion =
                                fechaPagoCabecera;

                            // LinkDate es preferible cuando Service Layer lo devuelve.
                            if (linea.TryGetProperty("LinkDate", out var linkDate) &&
                                linkDate.ValueKind == JsonValueKind.String &&
                                DateTime.TryParse(linkDate.GetString(), out var fechaLink))
                            {
                                fechaAplicacion =
                                    fechaLink.Date;
                            }

                            resultado.Add(
                                new PagoAplicadoFacturaSapViewModel
                                {
                                    FacturaDocEntry =
                                        facturaDocEntry,

                                    PagoDocEntry =
                                        pagoDocEntry,

                                    PagoDocNum =
                                        pagoDocNum,

                                    FechaPago =
                                        fechaAplicacion,

                                    MontoAplicado =
                                        decimal.Round(
                                            Math.Abs(montoAplicado),
                                            2,
                                            MidpointRounding.AwayFromZero),

                                    Referencia =
                                        referencia,

                                    Comentario =
                                        comentario
                                });
                        }
                    }
                }

                else
                {
                    throw new InvalidOperationException("SAP no devolvió una colección válida de pagos (value).");
                }

                string? nextLink = null;

                if (doc.RootElement.TryGetProperty("odata.nextLink", out var n1) &&
                    n1.ValueKind == JsonValueKind.String)
                {
                    nextLink =
                        n1.GetString();
                }
                else if (
                    doc.RootElement.TryGetProperty("@odata.nextLink", out var n2) &&
                    n2.ValueKind == JsonValueKind.String)
                {
                    nextLink =
                        n2.GetString();
                }

                if (string.IsNullOrWhiteSpace(nextLink))
                {
                    urlActual =
                        null;
                }
                else if (nextLink.StartsWith("?", StringComparison.Ordinal))
                {
                    urlActual = new Uri(new Uri(urlActual), nextLink).ToString();
                }
                else if (
                    Uri.TryCreate(
                        nextLink,
                        UriKind.Absolute,
                        out var absoluta))
                {
                    urlActual =
                        absoluta.ToString();
                }
                else
                {
                    var serviceUri =
                        new Uri(
                            baseUrl.TrimEnd('/') + "/");

                    var hostUri =
                        new Uri(
                            $"{serviceUri.Scheme}://{serviceUri.Authority}/");

                    var relative =
                        nextLink.TrimStart('/');

                    urlActual =
                        relative.StartsWith(
                            "b1s/",
                            StringComparison.OrdinalIgnoreCase)
                            ? new Uri(hostUri, relative).ToString()
                            : new Uri(serviceUri, relative).ToString();
                }
            }

            // Evita duplicados si SAP devuelve más de una línea
            // del mismo pago aplicada a la misma factura.
            return resultado
                .GroupBy(x => new
                {
                    x.FacturaDocEntry,
                    x.PagoDocEntry
                })
                .Select(g =>
                    new PagoAplicadoFacturaSapViewModel
                    {
                        FacturaDocEntry =
                            g.Key.FacturaDocEntry,

                        PagoDocEntry =
                            g.Key.PagoDocEntry,

                        PagoDocNum =
                            g.Select(x => x.PagoDocNum)
                             .FirstOrDefault(x => x.HasValue),

                        FechaPago =
                            g.Select(x => x.FechaPago)
                             .Where(x => x.HasValue)
                             .OrderByDescending(x => x)
                             .FirstOrDefault(),

                        MontoAplicado =
                            decimal.Round(
                                g.Sum(x => x.MontoAplicado),
                                2,
                                MidpointRounding.AwayFromZero),

                        Referencia =
                            g.Select(x => x.Referencia)
                             .FirstOrDefault(x =>
                                !string.IsNullOrWhiteSpace(x)),

                        Comentario =
                            g.Select(x => x.Comentario)
                             .FirstOrDefault(x =>
                                !string.IsNullOrWhiteSpace(x))
                    })
                .OrderByDescending(x => x.FechaPago)
                .ToList();
        }





    }
}
