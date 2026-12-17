using ClosedXML.Excel;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Plataforma_CG.Services
{
    public static class CanaleroTifService
    {
        public sealed class Canal
        {
            public long ProduccionId { get; set; }
            public DateTime? FechaProduccion { get; set; }
            public string Etiqueta { get; set; } = "";
            public string Sku { get; set; } = "";
            public string Nombre { get; set; } = "";
            public decimal? Kg { get; set; }
            public string Almacen { get; set; } = "";
            public string Lote { get; set; } = "";
            public string Linea { get; set; } = "";
            public string Clasificacion { get; set; } = "";
            public string Reclasificacion { get; set; } = "";
            public string Observacion { get; set; } = "";
        }

        // Se usa la última FechaRegistro confirmada en TIF. TOP WITH TIES
        // conserva empates; si las clasificaciones empatadas discrepan, se marca REVISAR.
        private const string Consulta = @"
SELECT a.ProduccionId, a.FechaProduccion, a.CodigoEtiqueta,
       COALESCE(CASE WHEN a.CodigoEtiqueta LIKE 'SACT%' AND m.Cantidad = 1 THEN m.Sku END,
                CONVERT(nvarchar(100),a.Articulo)) AS Sku,
       COALESCE(CASE WHEN a.CodigoEtiqueta LIKE 'SACT%' AND m.Cantidad = 1 THEN m.Nombre END,d.Nombre,'') AS Nombre,
       a.PesoNeto AS Kg, COALESCE(b.Nombre,'SIN ALMACEN') AS Almacen,
       COALESCE(c.Nombre,'SIN LOTE') AS Lote,
       CASE WHEN g.Cantidad = 1 THEN g.Linea END AS Linea,
       CASE WHEN g.Cantidad = 1 THEN g.Clasificacion END AS Clasificacion,
       m.Cantidad AS CoincidenciasSku, g.Cantidad AS CoincidenciasLog
FROM TIF_Meat.dbo.Produccion a
LEFT JOIN TIF_CommerciaNET.dbo.Almacen b ON a.Almacen = b.AlmacenId
LEFT JOIN TIF_Meat.dbo.Lote c ON a.LoteId = c.LoteId
LEFT JOIN TIF_CommerciaNET.dbo.Articulo d ON a.Articulo = d.ArticuloId
OUTER APPLY (
    SELECT COUNT(*) AS Cantidad, MIN(q.Sku) AS Sku, MIN(q.Nombre) AS Nombre
    FROM (
        SELECT DISTINCT CONVERT(nvarchar(100),f.ArticuloId) AS Sku,
                        CONVERT(nvarchar(400),f.Nombre) AS Nombre
        FROM TIF_Meat.dbo.CanalDetalle e
        INNER JOIN TIF_CommerciaNET.dbo.Articulo f ON e.ClasificacionId = f.Clasifica1
        WHERE e.ProduccionId = a.ProduccionId
    ) q
) m
OUTER APPLY (
    SELECT COUNT(*) AS Cantidad, MIN(q.Linea) AS Linea, MIN(q.Clasificacion) AS Clasificacion
    FROM (
        SELECT DISTINCT z.Linea,z.Clasificacion
        FROM (
            SELECT TOP (1) WITH TIES
                NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(200),l.LineaPesoCaliente))), '') AS Linea,
                NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(200),l.ClasificacionPesoCaliente))), '') AS Clasificacion
            FROM TIF_Meat.dbo.LogPesoCalienteReclasificacion l
            WHERE l.ProduccionId = a.ProduccionId
            ORDER BY l.FechaRegistro DESC
        ) z
    ) q
) g
WHERE a.Estatus = 1 AND a.CodigoEtiqueta LIKE '%SACT%'
ORDER BY a.FechaProduccion,a.CodigoEtiqueta,a.ProduccionId;";

        public static async Task<List<Canal>> ConsultarAsync(IConfiguration config, CancellationToken ct)
        {
            var cs = config.GetConnectionString("CadenaMeatTIF");
            if (string.IsNullOrWhiteSpace(cs))
                cs = config["CadenaMeatTIF"];
            if (string.IsNullOrWhiteSpace(cs))
                throw new InvalidOperationException("No está configurada la conexión CadenaMeatTIF.");
            var datos = new List<Canal>();
            var ids = new HashSet<long>();
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(Consulta, cn);
            cmd.CommandTimeout = 60;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                string Txt(int i) => r.IsDBNull(i) ? "" : (Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture) ?? "").Trim();
                var id = Convert.ToInt64(r.GetValue(0));
                if (!ids.Add(id)) throw new InvalidOperationException("Cruce duplicado para ProduccionId=" + id);
                var c = new Canal {
                    ProduccionId = id,
                    FechaProduccion = r.IsDBNull(1) ? (DateTime?)null : Convert.ToDateTime(r.GetValue(1)),
                    Etiqueta = Txt(2), Sku = Txt(3), Nombre = Txt(4),
                    Kg = r.IsDBNull(5) ? (decimal?)null : Convert.ToDecimal(r.GetValue(5)),
                    Almacen = Txt(6), Lote = Txt(7), Linea = Txt(8), Clasificacion = Txt(9)
                };
                var notas = new List<string>();
                var skuCount = Convert.ToInt32(r.GetValue(10));
                var logCount = Convert.ToInt32(r.GetValue(11));
                if (c.Etiqueta.StartsWith("SACT", StringComparison.OrdinalIgnoreCase) && skuCount != 1) notas.Add(skuCount == 0 ? "Sin mapeo CanalDetalle; SKU original" : "Mapeo SKU ambiguo; SKU original");
                if (logCount > 1) { c.Reclasificacion = "REVISAR"; notas.Add("Reclasificaciones diferentes empatadas en la última FechaRegistro"); }
                else if (logCount == 0) { c.Reclasificacion = "SIN CLASIFICAR"; notas.Add("Sin registro de reclasificación"); }
                else {
                    var clas = Normalizar(c.Clasificacion);
                    var linea = Normalizar(c.Linea);
                    c.Reclasificacion = Categoria(clas) ?? Categoria(linea) ?? "SIN CLASIFICAR";
                    if (c.Reclasificacion == "SIN CLASIFICAR") notas.Add("Clasificación no reconocida; revisar valores del log");
                }
                if (!c.Kg.HasValue || c.Kg.Value <= 0) notas.Add("Peso faltante o no positivo");
                if (!c.FechaProduccion.HasValue) notas.Add("Sin fecha de producción");
                c.Observacion = string.Join("; ", notas);
                datos.Add(c);
            }
            return datos;
        }

        private static string Normalizar(string s) => string.Concat(s.Normalize(NormalizationForm.FormD)
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark))
            .Trim().ToUpperInvariant().Replace('–','-').Replace('—','-');

        private static string? Categoria(string s) => s switch {
            "PREMIUM" => "PREMIUM", "LINEA" or "LANEA" => "LÍNEA", "SELECT" or "SELECTO" => "SELECTO",
            "VG-BIG" or "VG BIG" => "VG-BIG", "VG-LINEA" or "VG-LANEA" or "VG LINEA" => "VG-LÍNEA",
            "REG" or "REGULAR" => "REG", "TERNERA AMARILLA" => "TERNERA AMARILLA", "FLACA" => "FLACA",
            "MAQUILA" or "MAQUILAS" => "MAQUILAS", _ => null
        };

        public static List<object> PosicionesVirtuales(List<Canal> datos)
        {
            var resultado = new List<object>();
            int baseRiel = 0;
            foreach (var grupo in datos.GroupBy(x => x.Almacen).OrderBy(g => g.Key))
            {
                int i = 0;
                foreach (var c in grupo.OrderBy(x => x.FechaProduccion).ThenBy(x => x.Etiqueta).ThenBy(x => x.ProduccionId))
                {
                    resultado.Add(new {
                        camara = "VIRTUAL · " + grupo.Key, almacen = grupo.Key,
                        clasif = c.Reclasificacion, riel = "R" + (baseRiel + i / 24 + 1), pos = i % 24 + 1,
                        ocupado = true, canal = c.Etiqueta, peso = c.Kg ?? 0m,
                        fechaIngreso = c.FechaProduccion?.ToString("yyyy-MM-ddTHH:mm:ss") ?? "",
                        destino = "SIN DATO", lote = c.Lote, origen = "SIN DATO",
                        notas = $"SKU: {c.Sku} · {c.Nombre} · Posición virtual · {c.Observacion}",
                        produccionId = c.ProduccionId, sku = c.Sku, nombre = c.Nombre,
                        lineaPesoCaliente = c.Linea, clasificacionPesoCaliente = c.Clasificacion
                    });
                    i++;
                }
                baseRiel += (i + 23) / 24;
            }
            return resultado;
        }

        public static byte[] GenerarExcel(List<Canal> datos, DateTime generado)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Inventario TIF");
            var gris = XLColor.FromHtml("#666B70");
            var verde = XLColor.FromHtml("#E2EFD9");
            var oscuro = XLColor.FromHtml("#395A32");
            ws.Range("B2:O2").Merge().Value = "INVENTARIO ACTIVO DE CANALES · TIF";
            ws.Range("B2:O2").Style.Font.Bold = true;
            ws.Range("B2:O2").Style.Font.FontSize = 16;
            ws.Range("B2:O2").Style.Font.FontColor = oscuro;
            ws.Range("B3:O3").Merge().Value = $"Corte: {generado:dd/MM/yyyy HH:mm} | {datos.Count:N0} etiquetas activas | Peso neto: {datos.Sum(x => x.Kg ?? 0m):N2} kg";
            ws.Range("B4:O4").Merge().Value = "Fecha de producción como referencia de sacrificio. Conteo por ProduccionId; peso neto sin convertir. Resumen del corte completo.";
            ws.Range("B4:O4").Style.Font.FontSize = 10;
            string[] headers = { "FECHA DE SACRIFICIO*", "CÓDIGO ETIQUETA", "SKU", "NOMBRE", "KG X MEDIA CANAL*", "ALMACÉN", "LOTE", "RECLASIFICACIÓN" };
            for (int j = 0; j < headers.Length; j++) ws.Cell(6, j + 2).Value = headers[j];
            int fila = 7;
            foreach (var c in datos)
            {
                if (c.FechaProduccion.HasValue) ws.Cell(fila,2).Value = c.FechaProduccion.Value.Date;
                ws.Cell(fila,3).Value = c.Etiqueta; ws.Cell(fila,4).Value = c.Sku;
                ws.Cell(fila,5).Value = c.Nombre;
                if (c.Kg.HasValue) ws.Cell(fila,6).Value = c.Kg.Value;
                ws.Cell(fila,7).Value = c.Almacen; ws.Cell(fila,8).Value = c.Lote;
                ws.Cell(fila,9).Value = c.Reclasificacion;
                if (fila % 2 == 0) ws.Range(fila,2,fila,9).Style.Fill.BackgroundColor = verde;
                if (c.Reclasificacion is "REVISAR" or "SIN CLASIFICAR") ws.Cell(fila,9).Style.Fill.BackgroundColor = XLColor.FromHtml("#FCE4D6");
                fila++;
            }
            var ultima = Math.Max(6,fila-1);
            ws.Range(6,2,ultima,9).SetAutoFilter();
            ws.Column(2).Style.DateFormat.Format = "dd/mm/yyyy";
            ws.Column(6).Style.NumberFormat.Format = "#,##0.00";
            ws.SheetView.FreezeRows(6);
            string[] sh = { "%", "PESO PROM.", "# CANALES*", "CLASIFICACIÓN", "TOTAL GRUPO" };
            for (int j=0;j<sh.Length;j++) ws.Cell(6,11+j).Value = sh[j];
            foreach (var rango in new[]{ws.Range("B6:I6"),ws.Range("K6:O6")}) {
                rango.Style.Fill.BackgroundColor = gris; rango.Style.Font.FontColor = XLColor.White;
                rango.Style.Font.Bold = true; rango.Style.Alignment.WrapText = true;
                rango.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                rango.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }
            ws.Row(6).Height = 34;
            var grupos = new[] {
                new[] {"PREMIUM","LÍNEA","SELECTO"},
                new[] {"VG-BIG","VG-LÍNEA","REG","TERNERA AMARILLA","FLACA"},
                new[] {"MAQUILAS"}, new[] {"SIN CLASIFICAR","REVISAR"}
            };
            int sr=7;
            foreach(var grupo in grupos) {
                int totalGrupo = datos.Count(c => grupo.Contains(c.Reclasificacion));
                foreach(var categoria in grupo) {
                    var filas = datos.Where(c => c.Reclasificacion == categoria).ToList();
                    var pesos = filas.Where(c => c.Kg.HasValue).Select(c => c.Kg!.Value).ToList();
                    ws.Cell(sr,11).Value = totalGrupo == 0 ? 0d : (double)filas.Count / totalGrupo;
                    if (pesos.Count > 0) ws.Cell(sr,12).Value = pesos.Average();
                    ws.Cell(sr,13).Value = filas.Count; ws.Cell(sr,14).Value = categoria;
                    if (sr % 2 == 1) ws.Range(sr,11,sr,15).Style.Fill.BackgroundColor = verde;
                    sr++;
                }
                ws.Cell(sr-1,15).Value = totalGrupo;
                ws.Cell(sr-1,15).Style.Font.Bold = true;
                ws.Range(sr-1,11,sr-1,15).Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            }
            ws.Cell(sr,14).Value = "TOTAL GENERAL"; ws.Cell(sr,15).Value = datos.Count;
            ws.Range(sr,11,sr,15).Style.Fill.BackgroundColor = verde;
            ws.Range(sr,11,sr,15).Style.Font.Bold = true;
            ws.Range(7,11,sr,11).Style.NumberFormat.Format = "0%";
            ws.Range(7,12,sr,12).Style.NumberFormat.Format = "#,##0.00";
            ws.Range(7,13,sr,13).Style.Font.Bold = true;
            ws.Cell(sr+2,11).Value = "* Conteo de etiquetas, no animales completos.";
            ws.Range(sr+2,11,sr+2,15).Merge();
            ws.Cell(sr+3,11).Value = "% por grupo; promedio de pesos registrados.";
            ws.Range(sr+3,11,sr+3,15).Merge();
            ws.Cell(sr+4,11).Value = "Revisar hoja Auditoría para faltantes o cruces ambiguos.";
            ws.Range(sr+4,11,sr+4,15).Merge();
            double[] anchos={3,21,28,12,38,19,29,21,23,3,10,16,14,24,16};
            for(int j=0;j<anchos.Length;j++) ws.Column(j+1).Width=anchos[j];
            var audit=wb.Worksheets.Add("Auditoría");
            string[] ah={"ProduccionId","Etiqueta","SKU","Línea peso caliente","Clasificación peso caliente","Reclasificación reporte","Observaciones"};
            for(int j=0;j<ah.Length;j++) audit.Cell(1,j+1).Value=ah[j];
            int ar=2;
            foreach(var c in datos) {
                audit.Cell(ar,1).Value=c.ProduccionId.ToString(CultureInfo.InvariantCulture); audit.Cell(ar,2).Value=c.Etiqueta;
                audit.Cell(ar,3).Value=c.Sku; audit.Cell(ar,4).Value=c.Linea; audit.Cell(ar,5).Value=c.Clasificacion;
                audit.Cell(ar,6).Value=c.Reclasificacion; audit.Cell(ar,7).Value=c.Observacion; ar++;
            }
            audit.Range(1,1,Math.Max(1,ar-1),7).SetAutoFilter();
            audit.Range("A1:G1").Style.Fill.BackgroundColor=gris; audit.Range("A1:G1").Style.Font.FontColor=XLColor.White;
            audit.Range("A1:G1").Style.Font.Bold=true; audit.SheetView.FreezeRows(1);
            double[] aw={20,28,14,24,30,26,80}; for(int j=0;j<aw.Length;j++) audit.Column(j+1).Width=aw[j];
            using var ms=new MemoryStream(); wb.SaveAs(ms); return ms.ToArray();
        }
    }
}
