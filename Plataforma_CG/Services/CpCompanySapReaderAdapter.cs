using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

namespace Plataforma_CG.Services;

// Lector de solo lectura; reutiliza el ISapServiceLayerClient ya registrado.
// Se mantiene la firma de ICPCompanySapReader usada por CpSapCatalogService.
public sealed class CpCompanySapReaderAdapter : ICPCompanySapReader
{
    private readonly ISapServiceLayerClient _sap;
    private readonly IConfiguration _config;

    public CpCompanySapReaderAdapter(ISapServiceLayerClient sap, IConfiguration config)
    {
        _sap = sap;
        _config = config;
    }

    private static string V(JsonElement x, string name)
    {
        if (x.ValueKind != JsonValueKind.Object || !x.TryGetProperty(name, out var p)
            || p.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        return p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ToString();
    }

    private static string First(JsonElement child, JsonElement parent, params string[] names)
    {
        foreach (var n in names)
        {
            var value = V(child, n);
            if (string.IsNullOrWhiteSpace(value)) value = V(parent, n);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return "";
    }

    private static bool IsExpectedLine(JsonElement line, string tipo) =>
        line.ValueKind == JsonValueKind.Object && tipo switch
        {
            "UBICACION" => line.TryGetProperty("U_tipoUbicacion", out _) || line.TryGetProperty("U_nombreRemDest", out _),
            "TRANSPORTE" => line.TryGetProperty("U_placaVM", out _) || line.TryGetProperty("U_anioModeloVM", out _),
            "FIGURA" => line.TryGetProperty("U_rfcFigura", out _) || line.TryGetProperty("U_nombreFigura", out _),
            _ => false
        };

    public async Task<IReadOnlyList<JsonElement>> ReadAllAsync(
        string empresaSap, string sqlCode, CancellationToken ct)
    {
        if (!string.Equals(empresaSap, "CARNES_G", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Solo CARNES_G esta configurada. No redirigir a otra empresa.");

        string tipo = sqlCode switch
        {
            "CG_CP_UBICACIONES" => "UBICACION",
            "CG_CP_TRANSPORTES" => "TRANSPORTE",
            "CG_CP_FIGURAS" => "FIGURA",
            _ => throw new ArgumentException("Codigo de catalogo no permitido.", nameof(sqlCode))
        };
        string configKey = tipo switch
        {
            "UBICACION" => "CartaPorteCatalogos:UdoUbicaciones",
            "TRANSPORTE" => "CartaPorteCatalogos:UdoTransportes",
            _ => "CartaPorteCatalogos:UdoFiguras"
        };
        string udo = _config[configKey] ?? "";
        if (string.IsNullOrWhiteSpace(udo) || udo.StartsWith("CONFIRMAR", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Falta configurar el Code real del UDO: {configKey}");
        // El nombre del UDO proviene exclusivamente de configuracion administrada.
        if (!System.Text.RegularExpressions.Regex.IsMatch(udo, @"^[A-Za-z0-9_]+$"))
            throw new InvalidOperationException("Code UDO invalido.");

        var baseText = _config["SapServiceLayer:BaseUrl"]?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseText))
            throw new InvalidOperationException("Falta SapServiceLayer:BaseUrl");
        var sapBase = new Uri(baseText + "/");
        string next = udo;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<JsonElement>();
        int documents = 0;
        bool foundChildCollection = false;

        while (!string.IsNullOrEmpty(next))
        {
            ct.ThrowIfCancellationRequested();
            var absolute = new Uri(sapBase, next);
            if (absolute.Scheme != sapBase.Scheme || absolute.Host != sapBase.Host ||
                absolute.Port != sapBase.Port ||
                !absolute.AbsolutePath.StartsWith(sapBase.AbsolutePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SAP devolvio una URL de paginacion fuera de Service Layer.");
            if (!seen.Add(absolute.AbsoluteUri))
                throw new InvalidOperationException("Paginacion circular en SAP.");

            var response = await _sap.GetAsync(absolute.AbsoluteUri);
            if (!response.ok || string.IsNullOrWhiteSpace(response.response))
                throw new InvalidOperationException($"SAP no pudo leer {udo}: {response.error}");

            using var json = JsonDocument.Parse(response.response);
            var root = json.RootElement;
            if (!root.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException($"El UDO {udo} no devolvio el array 'value'.");

            foreach (var header in values.EnumerateArray())
            {
                documents++;
                if (string.Equals(V(header, "Canceled"), "Y", StringComparison.OrdinalIgnoreCase))
                    continue;
                var doc = V(header, "DocEntry");
                if (string.IsNullOrWhiteSpace(doc))
                    throw new InvalidOperationException($"UDO {udo} sin DocEntry");

                // El nombre de la coleccion hija puede variar; identificarla por sus UDF reales.
                foreach (var property in header.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Array) continue;
                    var children = property.Value.EnumerateArray();
                    if (!children.Any(IsExpected)) continue;
                    foundChildCollection = true;
                    foreach (var child in property.Value.EnumerateArray())
                    {
                        if (!IsExpectedLine(child, tipo)) continue;
                        var line = V(child, "LineId");
                        if (string.IsNullOrWhiteSpace(line))
                            throw new InvalidOperationException($"UDO {udo} tiene linea sin LineId");
                        var normalized = new Dictionary<string, string>
                        {
                            ["DocEntry"] = doc, ["LineId"] = line,
                            ["TipoUbicacion"] = First(child, header, "U_tipoUbicacion"),
                            ["IdUbicacion"] = First(child, header, "U_idUbicacion"),
                            ["Nombre"] = tipo switch
                            {
                                "UBICACION" => First(child, header, "U_nombreRemDest"),
                                "TRANSPORTE" => First(child, header, "U_placaVM"),
                                _ => First(child, header, "U_nombreFigura")
                            },
                            ["RFC"] = tipo == "UBICACION"
                                ? First(child, header, "U_rfcRemDestinatario")
                                : First(child, header, "U_rfcFigura"),
                            ["Licencia"] = First(child, header, "U_numLicencia"),
                            ["TipoFigura"] = First(child, header, "U_tipoFigura"),
                            ["Calle"] = First(child, header, "U_domCalle"),
                            ["NumeroExt"] = First(child, header, "U_domNumeroExt"),
                            ["NumeroInt"] = First(child, header, "U_domNumeroInt"),
                            ["Colonia"] = First(child, header, "U_domColonia"),
                            ["Localidad"] = First(child, header, "U_domLocalidad"),
                            ["Municipio"] = First(child, header, "U_domMunicipio"),
                            ["Estado"] = First(child, header, "U_domEstado"),
                            ["Pais"] = First(child, header, "U_domPais"),
                            ["CodigoPostal"] = First(child, header, "U_domCodigoPostal"),
                            ["Placas"] = First(child, header, "U_placaVM"),
                            ["Anio"] = First(child, header, "U_anioModeloVM"),
                            ["ConfiguracionVehicular"] = First(child, header, "U_configVehicular", "U_ConfigVehicular"),
                            ["PermisoSCT"] = First(child, header, "U_permSCT"),
                            ["NumeroPermiso"] = First(child, header, "U_numPermSCT"),
                            ["Aseguradora"] = First(child, header, "U_AsegRespCivil"),
                            ["Poliza"] = First(child, header, "U_PolRespCivil"),
                            ["PesoBrutoVehicular"] = First(child, header, "U_pesoBrutoVehicular"),
                            ["PlacasRemolque1"] = First(child, header, "U_placaRemolque1"),
                            ["PlacasRemolque2"] = First(child, header, "U_placaRemolque2"),
                            ["AseguradoraAmbiental"] = First(child, header, "U_AsegMedAmbiente"),
                            ["PolizaAmbiental"] = First(child, header, "U_PolMedAmbiente")
                        };
                        output.Add(JsonSerializer.SerializeToElement(normalized));
                    }
                    break;
                }

                bool IsExpected(JsonElement row) => IsExpectedLine(row, tipo);
            }

            next = "";
            JsonElement link;
            if (root.TryGetProperty("@odata.nextLink", out link) ||
                root.TryGetProperty("odata.nextLink", out link))
            {
                if (link.ValueKind == JsonValueKind.String)
                    next = link.GetString() ?? "";
            }
        }

        // Evitar registrar exito vacio cuando el mapeo de detalles es incorrecto.
        if (documents > 0 && !foundChildCollection)
            throw new InvalidOperationException(
                $"El UDO {udo} devolvio documentos pero ninguna coleccion hija con los campos esperados. Revisar el JSON de SAP.");

        return output;
    }
}
