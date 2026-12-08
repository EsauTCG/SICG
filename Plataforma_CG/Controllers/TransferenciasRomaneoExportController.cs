// Controllers/TransferenciasRomaneoExportController.cs
//
// Exportación a Excel del "Embarque concentrado por tarima".
// Vive en un archivo aparte para NO modificar TransferenciasController.cs.
// La ruta pública es /Transferencias/ExportRomaneoTransferencias, que es la que
// consume la vista RomaneoTransferencia.cshtml.
//
// Los filtros replican exactamente la acción RomaneoTransferencia de
// TransferenciasController, así que el Excel contiene lo mismo que la pantalla.
// Si en el futuro cambia ese filtro, hay que reflejarlo en CargarRomaneoAsync.

using ClosedXML.Excel;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using Plataforma_CG.ViewModels;
using System.Data;

namespace Plataforma_CG.Controllers
{
    public class TransferenciasRomaneoExportController : Controller
    {
        private readonly AppDbContext _context;

        public TransferenciasRomaneoExportController(AppDbContext context)
        {
            _context = context;
        }

        // ============================================================
        // GET /Transferencias/ExportRomaneoTransferencias
        // Mismos parámetros que la pantalla. Con pedidosSel = un folio
        // se exporta solo esa transferencia.
        // ============================================================
        [HttpGet("Transferencias/ExportRomaneoTransferencias")]
        public async Task<IActionResult> ExportRomaneoTransferencias(
            DateTime? desde,
            DateTime? hasta,
            List<string> destinosSel,
            List<string> pedidosSel,
            List<string> tarimasSel,
            string? codigoEtiqueta,
            CancellationToken ct = default)
        {
            try
            {
                var (rows, etiquetas) = await CargarRomaneoAsync(
                    desde, hasta, destinosSel, pedidosSel, tarimasSel, codigoEtiqueta, ct);

                if (!rows.Any())
                    return BadRequest("No hay transferencias para exportar con esos filtros.");

                static string Tk(string? t) =>
                    string.IsNullOrWhiteSpace(t) ? "SIN TARIMA" : t.Trim().ToUpperInvariant();

                // Solo se exportan etiquetas de las tarimas que están en pantalla
                var paresVisibles = rows
                    .Select(r => (r.TransferenciaId, Tarima: Tk(r.Tarima)))
                    .ToHashSet();

                var cabeceraPorId = rows
                    .GroupBy(r => r.TransferenciaId)
                    .ToDictionary(g => g.Key, g => g.First());

                var nombrePorSku = rows
                    .Where(r => !string.IsNullOrWhiteSpace(r.ProductoCodigo))
                    .GroupBy(r => r.ProductoCodigo.Trim().ToUpperInvariant())
                    .ToDictionary(g => g.Key, g => g.First().ProductoNombre ?? "");

                var etiquetasVisibles = etiquetas
                    .Where(e => paresVisibles.Contains((e.TransferenciaId, Tk(e.TarimaCodigo))))
                    .ToList();

                var etiquetasPorTransf = etiquetasVisibles
                    .GroupBy(e => e.TransferenciaId)
                    .ToDictionary(g => g.Key, g => g.Count());

                using var wb = new XLWorkbook();

                void Encabezado(IXLWorksheet ws, params string[] cols)
                {
                    for (int i = 0; i < cols.Length; i++)
                        ws.Cell(1, i + 1).Value = cols[i];

                    var r = ws.Range(1, 1, 1, cols.Length);
                    r.Style.Font.Bold = true;
                    r.Style.Font.FontColor = XLColor.White;
                    r.Style.Fill.BackgroundColor = XLColor.FromHtml("#8d3e46");
                    ws.SheetView.FreezeRows(1);
                }

                // ================= HOJA 1: RESUMEN =================
                var ws1 = wb.Worksheets.Add("Resumen");
                Encabezado(ws1, "Transferencia", "Fecha", "Destino", "Tarimas", "SKUs",
                                "Cajas", "Kg", "Etiquetas escaneadas");

                var grupos = rows
                    .GroupBy(r => new { r.TransferenciaId, r.Pedido, r.Fecha, r.Destino })
                    .OrderBy(g => g.Key.Fecha).ThenBy(g => g.Key.Pedido)
                    .ToList();

                int f = 2;
                foreach (var g in grupos)
                {
                    ws1.Cell(f, 1).Value = g.Key.Pedido ?? "";
                    ws1.Cell(f, 2).Value = g.Key.Fecha;
                    ws1.Cell(f, 3).Value = g.Key.Destino ?? "";
                    ws1.Cell(f, 4).Value = g.Select(x => Tk(x.Tarima)).Distinct().Count();
                    ws1.Cell(f, 5).Value = g.Select(x => x.ProductoCodigo)
                        .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Count();
                    ws1.Cell(f, 6).Value = g.Sum(x => x.Cajas);
                    ws1.Cell(f, 7).Value = g.Sum(x => x.Peso);
                    ws1.Cell(f, 8).Value = etiquetasPorTransf.TryGetValue(g.Key.TransferenciaId, out var n) ? n : 0;
                    f++;
                }

                ws1.Range(1, 1, f - 1, 8).SetAutoFilter();

                ws1.Cell(f, 1).Value = "TOTAL";
                ws1.Cell(f, 6).Value = rows.Sum(x => x.Cajas);
                ws1.Cell(f, 7).Value = rows.Sum(x => x.Peso);
                ws1.Cell(f, 8).Value = etiquetasVisibles.Count;
                ws1.Range(f, 1, f, 8).Style.Font.Bold = true;
                ws1.Range(f, 1, f, 8).Style.Border.TopBorder = XLBorderStyleValues.Thin;

                ws1.Column(2).Style.DateFormat.Format = "dd/MM/yyyy";
                ws1.Column(6).Style.NumberFormat.Format = "#,##0";
                ws1.Column(7).Style.NumberFormat.Format = "#,##0.00";
                ws1.Columns().AdjustToContents();

                // ================= HOJA 2: DETALLE POR TARIMA =================
                var ws2 = wb.Worksheets.Add("Detalle por tarima");
                Encabezado(ws2, "Transferencia", "Fecha", "Destino", "Tarima", "SKU",
                                "Producto", "Cajas", "Kg");

                f = 2;
                foreach (var r in rows
                    .OrderBy(x => x.Fecha).ThenBy(x => x.Pedido)
                    .ThenBy(x => Tk(x.Tarima)).ThenBy(x => x.ProductoCodigo))
                {
                    ws2.Cell(f, 1).Value = r.Pedido ?? "";
                    ws2.Cell(f, 2).Value = r.Fecha;
                    ws2.Cell(f, 3).Value = r.Destino ?? "";
                    ws2.Cell(f, 4).Value = Tk(r.Tarima);
                    ws2.Cell(f, 5).Value = r.ProductoCodigo ?? "";
                    ws2.Cell(f, 6).Value = r.ProductoNombre ?? "";
                    ws2.Cell(f, 7).Value = r.Cajas;
                    ws2.Cell(f, 8).Value = r.Peso;
                    f++;
                }

                ws2.RangeUsed()?.SetAutoFilter();
                ws2.Column(2).Style.DateFormat.Format = "dd/MM/yyyy";
                ws2.Column(7).Style.NumberFormat.Format = "#,##0";
                ws2.Column(8).Style.NumberFormat.Format = "#,##0.00";
                ws2.Columns().AdjustToContents();

                // ================= HOJA 3: ETIQUETAS =================
                var ws3 = wb.Worksheets.Add("Etiquetas");
                Encabezado(ws3, "Transferencia", "Destino", "Tarima", "SKU", "Producto",
                                "Código de etiqueta", "Kg", "Fecha escaneo", "Usuario");

                f = 2;
                foreach (var e in etiquetasVisibles
                    .OrderBy(x => cabeceraPorId.TryGetValue(x.TransferenciaId, out var c) ? c.Pedido : "")
                    .ThenBy(x => Tk(x.TarimaCodigo)).ThenBy(x => x.Fecha))
                {
                    cabeceraPorId.TryGetValue(e.TransferenciaId, out var cab);
                    var sku = (e.Sku ?? "").Trim().ToUpperInvariant();

                    ws3.Cell(f, 1).Value = cab?.Pedido ?? e.TransferenciaId.ToString();
                    ws3.Cell(f, 2).Value = cab?.Destino ?? "";
                    ws3.Cell(f, 3).Value = Tk(e.TarimaCodigo);
                    ws3.Cell(f, 4).Value = sku;
                    ws3.Cell(f, 5).Value = nombrePorSku.TryGetValue(sku, out var nom) ? nom : "";
                    ws3.Cell(f, 6).Value = e.CodigoEtiqueta ?? "";
                    ws3.Cell(f, 7).Value = e.Kg;
                    ws3.Cell(f, 8).Value = e.Fecha;
                    ws3.Cell(f, 9).Value = e.Usuario ?? "";
                    f++;
                }

                if (f > 2) ws3.RangeUsed()?.SetAutoFilter();
                ws3.Column(6).Style.NumberFormat.Format = "@"; // evita notación científica en códigos largos
                ws3.Column(7).Style.NumberFormat.Format = "#,##0.000";
                ws3.Column(8).Style.DateFormat.Format = "dd/MM/yyyy HH:mm:ss";
                ws3.Columns().AdjustToContents();

                // ================= ARCHIVO =================
                var folios = grupos.Select(g => g.Key.Pedido).Distinct().ToList();
                var fileName = folios.Count == 1
                    ? $"Transferencia_{folios[0]}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
                    : $"EmbarqueTransferencias_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";

                using var ms = new MemoryStream();
                wb.SaveAs(ms);

                return File(ms.ToArray(),
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    fileName);
            }
            catch (OperationCanceledException)
            {
                return StatusCode(499, "La generación del Excel fue cancelada.");
            }
            catch (Exception ex)
            {
                return StatusCode(500, "No se pudo generar el Excel: " + ex.GetBaseException().Message);
            }
        }

        // ============================================================
        // Misma lógica de filtrado que TransferenciasController.RomaneoTransferencia
        // ============================================================
        private async Task<(List<RomaneoTransferenciasRowVM> Rows, List<TransferenciaScanEtiquetaDetalleVM> Etiquetas)>
            CargarRomaneoAsync(
                DateTime? desde,
                DateTime? hasta,
                List<string> destinosSel,
                List<string> pedidosSel,
                List<string> tarimasSel,
                string? codigoEtiqueta,
                CancellationToken ct)
        {
            var hoy = DateTime.Today;
            var d1 = (desde ?? hoy).Date;
            var d2 = (hasta ?? hoy).Date;

            codigoEtiqueta = (codigoEtiqueta ?? "").Trim();

            destinosSel = (destinosSel ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            pedidosSel = (pedidosSel ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            tarimasSel = (tarimasSel ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();

            var conn = _context.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync(ct);

            var rows = new List<RomaneoTransferenciasRowVM>();
            var etiquetas = new List<TransferenciaScanEtiquetaDetalleVM>();

            if (!string.IsNullOrWhiteSpace(codigoEtiqueta))
            {
                // Búsqueda por código de etiqueta: sin restricción de fecha
                etiquetas = (await conn.QueryAsync<TransferenciaScanEtiquetaDetalleVM>(
                    new CommandDefinition(@"
                        SELECT
                            TransferenciaId,
                            Sku,
                            CodigoEtiqueta,
                            Kg,
                            Fecha,
                            Usuario,
                            ISNULL(NULLIF(LTRIM(RTRIM(TarimaCodigo)), ''), 'Sin Tarima') AS TarimaCodigo
                        FROM dbo.TransferenciaScanEtiqueta
                        WHERE CodigoEtiqueta LIKE '%' + @codigo + '%'
                        ORDER BY TransferenciaId, TarimaCodigo, Fecha",
                        new { codigo = codigoEtiqueta },
                        cancellationToken: ct))).ToList();

                var idsMatch = etiquetas.Select(x => x.TransferenciaId).Distinct().ToList();

                if (idsMatch.Any())
                {
                    var paresMatch = etiquetas
                        .Select(x => new
                        {
                            x.TransferenciaId,
                            Tarima = string.IsNullOrWhiteSpace(x.TarimaCodigo) ? "Sin Tarima" : x.TarimaCodigo.Trim()
                        })
                        .Distinct()
                        .ToList();

                    var todasRows = await _context.Set<RomaneoTransferenciasRowVM>()
                        .FromSqlRaw("SELECT * FROM dbo.RomaneoTransferencias")
                        .AsNoTracking()
                        .Where(x => idsMatch.Contains(x.TransferenciaId))
                        .OrderBy(x => x.Fecha)
                        .ThenBy(x => x.Pedido)
                        .ThenBy(x => x.Tarima)
                        .ThenBy(x => x.ProductoCodigo)
                        .ToListAsync(ct);

                    rows = todasRows
                        .Where(r => paresMatch.Any(m =>
                            m.TransferenciaId == r.TransferenciaId &&
                            string.Equals(
                                m.Tarima,
                                string.IsNullOrWhiteSpace(r.Tarima) ? "Sin Tarima" : r.Tarima.Trim(),
                                StringComparison.OrdinalIgnoreCase)))
                        .ToList();

                    // Desde la tarjeta se puede pedir un solo folio también en este modo
                    if (pedidosSel.Any())
                        rows = rows.Where(r => pedidosSel.Contains(r.Pedido)).ToList();
                }

                return (rows, etiquetas);
            }

            // Búsqueda normal por fechas y filtros
            var q = _context.Set<RomaneoTransferenciasRowVM>()
                .FromSqlRaw("SELECT * FROM dbo.RomaneoTransferencias")
                .AsNoTracking()
                .Where(x => x.Fecha >= d1 && x.Fecha <= d2);

            if (destinosSel.Any())
                q = q.Where(x => destinosSel.Contains(x.Destino));

            if (pedidosSel.Any())
                q = q.Where(x => pedidosSel.Contains(x.Pedido));

            if (tarimasSel.Any())
                q = q.Where(x => tarimasSel.Contains(x.Tarima));

            rows = await q
                .OrderBy(x => x.Fecha)
                .ThenBy(x => x.Pedido)
                .ThenBy(x => x.Tarima)
                .ThenBy(x => x.ProductoCodigo)
                .ToListAsync(ct);

            var transferenciaIds = rows.Select(x => x.TransferenciaId).Distinct().ToList();

            if (transferenciaIds.Any())
            {
                etiquetas = (await conn.QueryAsync<TransferenciaScanEtiquetaDetalleVM>(
                    new CommandDefinition(@"
                        SELECT
                            TransferenciaId,
                            Sku,
                            CodigoEtiqueta,
                            Kg,
                            Fecha,
                            Usuario,
                            ISNULL(NULLIF(LTRIM(RTRIM(TarimaCodigo)), ''), 'Sin Tarima') AS TarimaCodigo
                        FROM dbo.TransferenciaScanEtiqueta
                        WHERE TransferenciaId IN @ids
                        ORDER BY TransferenciaId, TarimaCodigo, Fecha",
                        new { ids = transferenciaIds },
                        cancellationToken: ct))).ToList();
            }

            return (rows, etiquetas);
        }
    }
}
