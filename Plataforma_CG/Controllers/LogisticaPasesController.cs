using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Hosting;
using System.IO;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using Plataforma_CG.Filters;
using Plataforma_CG.ViewModels;
using QRCoder;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Data;

namespace Plataforma_CG.Controllers
{
    [Authorize]
    public class LogisticaPasesController : Controller
    {
        private readonly AppDbContext _db;
        private readonly string _connString;
        private readonly IWebHostEnvironment _environment;

        private sealed class PaseFichaDto
        {
            public int PaseAccesoId { get; set; }
            public Guid CodigoAcceso { get; set; }
            public int LogisticaFolioId { get; set; }
            public string FolioTransporte { get; set; } = "";
            public string FolioAcceso => $"ACC-{PaseAccesoId:D8}";
            public string PlantaIngreso { get; set; } = "";
            public string Fletera { get; set; } = "";
            public string Operador { get; set; } = "";
            public string? TelefonoOperador { get; set; }
            public string? NumeroEconomico { get; set; }
            public string PlacasTracto { get; set; } = "";
            public string? NumeroCaja { get; set; }
            public string? PlacasCaja { get; set; }
            public DateTime FechaProgramada { get; set; }
            public DateTime VigenciaHasta { get; set; }
            public string? Observaciones { get; set; }
            public string Estatus { get; set; } = "";
            public string Destino { get; set; } = "";
            public string TipoViaje { get; set; } = "";
            public decimal? CargaSolicitadaKg { get; set; }
            public string UsuarioRegistro { get; set; } = "";
            public DateTime FechaRegistro { get; set; }
        }

        public LogisticaPasesController(
            AppDbContext db,
            IConfiguration config,
            IWebHostEnvironment environment)
        {
            _db = db;
            _environment = environment;
            _connString =
                config.GetConnectionString("DefaultConnection")
                ?? "";
        }

        // ====================================================
        // IDENTIFICAR USUARIO AUTENTICADO
        // ====================================================
        private async Task<int?> ObtenerUsuarioIdAsync(
            CancellationToken ct)
        {
            var login =
                (User?.Identity?.Name ?? "").Trim();

            if (string.IsNullOrWhiteSpace(login) ||
                User?.Identity?.IsAuthenticated != true)
            {
                return null;
            }

            var username =
                login.Contains("\\")
                    ? login.Split('\\').Last().Trim()
                    : login;

            var usernameEmail =
                username.Contains("@")
                    ? username
                    : $"{username}@carnesg.net";

            var candidatos = new[]
            {
                login,
                username,
                usernameEmail
            }
            .Distinct()
            .ToList();

            var usuarios = await _db.UsuarioSQL
                .AsNoTracking()
                .Where(u =>
                    u.Activo &&
                    (
                        candidatos.Contains(u.Usuario.Trim()) ||
                        candidatos.Contains(u.Nombre.Trim())
                    )
                )
                .Select(u => u.Id)
                .Take(2)
                .ToListAsync(ct);

            if (usuarios.Count != 1)
                return null;

            return usuarios[0];
        }

        // ====================================================
        // OBTENER DATOS COMPLETOS DEL PASE
        // ====================================================
        private async Task<PaseFichaDto?> ObtenerPaseFichaAsync(
            int id,
            CancellationToken ct)
        {
            const string sql = @"
SELECT
    p.Id AS PaseAccesoId,
    p.CodigoAcceso,
    p.LogisticaFolioId,
    f.Folio AS FolioTransporte,
    p.PlantaIngreso,
    p.Fletera,
    p.Operador,
    p.TelefonoOperador,
    p.NumeroEconomico,
    p.PlacasTracto,
    p.NumeroCaja,
    p.PlacasCaja,
    p.FechaProgramada,
    p.VigenciaHasta,
    p.Observaciones,
    p.Estatus,
    ISNULL(f.Destino, '') AS Destino,
    ISNULL(f.TipoViaje, '') AS TipoViaje,
    f.CargaSolicitadaKg,
    ISNULL(p.UsuarioRegistro, '') AS UsuarioRegistro,
    p.FechaRegistro
FROM dbo.LogisticaPaseAcceso p
INNER JOIN dbo.LogisticaFolio f
    ON f.Id = p.LogisticaFolioId
WHERE p.Id = @Id;";

            await using var cn = new SqlConnection(_connString);
            await cn.OpenAsync(ct);

            await using var cmd = new SqlCommand(sql, cn);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;

            await using var rd = await cmd.ExecuteReaderAsync(ct);

            if (!await rd.ReadAsync(ct))
                return null;

            return new PaseFichaDto
            {
                PaseAccesoId = Convert.ToInt32(rd["PaseAccesoId"]),
                CodigoAcceso = (Guid)rd["CodigoAcceso"],
                LogisticaFolioId = Convert.ToInt32(rd["LogisticaFolioId"]),
                FolioTransporte = rd["FolioTransporte"]?.ToString() ?? "",
                PlantaIngreso = rd["PlantaIngreso"]?.ToString() ?? "",
                Fletera = rd["Fletera"]?.ToString() ?? "",
                Operador = rd["Operador"]?.ToString() ?? "",
                TelefonoOperador = rd["TelefonoOperador"] == DBNull.Value ? null : rd["TelefonoOperador"]?.ToString(),
                NumeroEconomico = rd["NumeroEconomico"] == DBNull.Value ? null : rd["NumeroEconomico"]?.ToString(),
                PlacasTracto = rd["PlacasTracto"]?.ToString() ?? "",
                NumeroCaja = rd["NumeroCaja"] == DBNull.Value ? null : rd["NumeroCaja"]?.ToString(),
                PlacasCaja = rd["PlacasCaja"] == DBNull.Value ? null : rd["PlacasCaja"]?.ToString(),
                FechaProgramada = Convert.ToDateTime(rd["FechaProgramada"]),
                VigenciaHasta = Convert.ToDateTime(rd["VigenciaHasta"]),
                Observaciones = rd["Observaciones"] == DBNull.Value ? null : rd["Observaciones"]?.ToString(),
                Estatus = rd["Estatus"]?.ToString() ?? "",
                Destino = rd["Destino"]?.ToString() ?? "",
                TipoViaje = rd["TipoViaje"]?.ToString() ?? "",
                CargaSolicitadaKg = rd["CargaSolicitadaKg"] == DBNull.Value ? null : Convert.ToDecimal(rd["CargaSolicitadaKg"]),
                UsuarioRegistro = rd["UsuarioRegistro"]?.ToString() ?? "",
                FechaRegistro = Convert.ToDateTime(rd["FechaRegistro"])
            };
        }

        // ====================================================
        // GENERAR PASE DE ACCESO
        // ====================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        [RevisarPermiso("LOGISTICA_PASES", "ESCRIBIR")]
        public async Task<IActionResult> Generar(
            [FromBody] LogisticaPaseAccesoVM model,
            CancellationToken ct = default)
        {
            if (model == null || !ModelState.IsValid)
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje = "Verifica los datos del transporte."
                });
            }

            var usuarioId = await ObtenerUsuarioIdAsync(ct);

            if (!usuarioId.HasValue)
                return Forbid();

            try
            {
                await using var cn = new SqlConnection(_connString);
                await cn.OpenAsync(ct);

                await using var cmd =
                    new SqlCommand("dbo.Logistica_GenerarPaseAcceso", cn);

                cmd.CommandType = CommandType.StoredProcedure;

                cmd.Parameters.Add("@LogisticaFolioId", SqlDbType.Int).Value = model.LogisticaFolioId;
                cmd.Parameters.Add("@UsuarioId", SqlDbType.Int).Value = usuarioId.Value;
                cmd.Parameters.Add("@PlantaIngreso", SqlDbType.NVarChar, 20).Value = model.PlantaIngreso.Trim();
                cmd.Parameters.Add("@Operador", SqlDbType.NVarChar, 150).Value = model.Operador.Trim();
                cmd.Parameters.Add("@TelefonoOperador", SqlDbType.NVarChar, 30).Value =
                    (object?)model.TelefonoOperador ?? DBNull.Value;
                cmd.Parameters.Add("@NumeroEconomico", SqlDbType.NVarChar, 50).Value =
                    (object?)model.NumeroEconomico ?? DBNull.Value;
                cmd.Parameters.Add("@PlacasTracto", SqlDbType.NVarChar, 30).Value =
                    model.PlacasTracto.Trim();
                cmd.Parameters.Add("@NumeroCaja", SqlDbType.NVarChar, 50).Value =
                    (object?)model.NumeroCaja ?? DBNull.Value;
                cmd.Parameters.Add("@PlacasCaja", SqlDbType.NVarChar, 30).Value =
                    (object?)model.PlacasCaja ?? DBNull.Value;
                cmd.Parameters.Add("@FechaProgramada", SqlDbType.DateTime2).Value =
                    model.FechaProgramada!.Value;
                cmd.Parameters.Add("@VigenciaHasta", SqlDbType.DateTime2).Value =
                    (object?)model.VigenciaHasta ?? DBNull.Value;
                cmd.Parameters.Add("@Observaciones", SqlDbType.NVarChar, 1000).Value =
                    (object?)model.Observaciones ?? DBNull.Value;

                await using var rd = await cmd.ExecuteReaderAsync(ct);

                if (!await rd.ReadAsync(ct))
                {
                    return BadRequest(new
                    {
                        ok = false,
                        mensaje = "No se generó el pase."
                    });
                }

                var paseId = Convert.ToInt32(rd["PaseAccesoId"]);
                var codigo = (Guid)rd["CodigoAcceso"];

                return Ok(new
                {
                    ok = true,
                    paseAccesoId = paseId,
                    codigoAcceso = codigo,
                    folioAcceso = rd["FolioAcceso"].ToString(),
                    folioTransporte = rd["FolioTransporte"].ToString(),
                    plantaIngreso = rd["PlantaIngreso"].ToString(),
                    fletera = rd["Fletera"].ToString(),
                    operador = rd["Operador"].ToString(),
                    placasTracto = rd["PlacasTracto"].ToString(),
                    fechaProgramada = Convert.ToDateTime(rd["FechaProgramada"]),
                    vigenciaHasta = Convert.ToDateTime(rd["VigenciaHasta"]),
                    urlQr = Url.Action(nameof(DescargarQr), "LogisticaPases", new { id = paseId }),
                    urlPasePdf = Url.Action(nameof(DescargarPasePdf), "LogisticaPases", new { id = paseId }),
                    mensaje = "Pase generado correctamente."
                });
            }
            catch (SqlException ex)
                when (ex.Number >= 51101 && ex.Number <= 51199)
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje = ex.Message
                });
            }
        }

        // ====================================================
        // CONSULTAR PASES DE UN FOLIO
        // ====================================================
        [HttpGet]
        [RevisarPermiso("LOGISTICA_PASES", "LEER")]
        public async Task<IActionResult> Consultar(
            int folioLogisticaId,
            CancellationToken ct = default)
        {
            var usuarioId = await ObtenerUsuarioIdAsync(ct);

            if (!usuarioId.HasValue)
                return Forbid();

            const string sql = @"
SELECT
    p.Id,
    p.LogisticaFolioId,
    p.PlantaIngreso,
    p.Fletera,
    p.Operador,
    p.NumeroEconomico,
    p.PlacasTracto,
    p.NumeroCaja,
    p.PlacasCaja,
    p.FechaProgramada,
    p.VigenciaHasta,
    p.FechaEntrada,
    p.FechaSalida,
    p.Estatus,
    f.Folio AS FolioTransporte
FROM dbo.LogisticaPaseAcceso p
INNER JOIN dbo.LogisticaFolio f
    ON f.Id = p.LogisticaFolioId
WHERE p.LogisticaFolioId = @Id
ORDER BY p.Id DESC;";

            var lista = new List<object>();

            await using var cn = new SqlConnection(_connString);
            await cn.OpenAsync(ct);

            await using var cmd = new SqlCommand(sql, cn);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = folioLogisticaId;

            await using var rd = await cmd.ExecuteReaderAsync(ct);

            while (await rd.ReadAsync(ct))
            {
                var id = Convert.ToInt32(rd["Id"]);

                lista.Add(new
                {
                    id,
                    folioAcceso = $"ACC-{id:D8}",
                    folioTransporte = rd["FolioTransporte"].ToString(),
                    planta = rd["PlantaIngreso"].ToString(),
                    fletera = rd["Fletera"].ToString(),
                    operador = rd["Operador"].ToString(),
                    placasTracto = rd["PlacasTracto"].ToString(),
                    numeroEconomico = rd["NumeroEconomico"].ToString(),
                    numeroCaja = rd["NumeroCaja"].ToString(),
                    placasCaja = rd["PlacasCaja"].ToString(),
                    fechaProgramada = rd["FechaProgramada"],
                    vigenciaHasta = rd["VigenciaHasta"],
                    fechaEntrada = rd["FechaEntrada"] == DBNull.Value
                        ? null
                        : (DateTime?)Convert.ToDateTime(rd["FechaEntrada"]),
                    fechaSalida = rd["FechaSalida"] == DBNull.Value
                        ? null
                        : (DateTime?)Convert.ToDateTime(rd["FechaSalida"]),
                    estatus = rd["Estatus"].ToString(),
                    urlQr = Url.Action(nameof(DescargarQr), "LogisticaPases", new { id }),
                    urlPasePdf = Url.Action(nameof(DescargarPasePdf), "LogisticaPases", new { id })
                });
            }

            return Ok(new
            {
                ok = true,
                pases = lista
            });
        }

        // ====================================================
        // DESCARGAR FICHA FORMAL EN PDF
        // ====================================================
        [HttpGet]
        [RevisarPermiso("LOGISTICA_PASES", "LEER")]
        public async Task<IActionResult> DescargarPasePdf(
            int id,
            CancellationToken ct = default)
        {
            var usuarioId = await ObtenerUsuarioIdAsync(ct);

            if (!usuarioId.HasValue)
                return Forbid();

            var pase = await ObtenerPaseFichaAsync(id, ct);

            if (pase == null)
                return NotFound("No se encontró el pase solicitado.");

            using var generator = new QRCodeGenerator();
            using var qrData = generator.CreateQrCode(
                pase.CodigoAcceso.ToString("D"),
                QRCodeGenerator.ECCLevel.Q);

            using var qr = new PngByteQRCode(qrData);
            byte[] qrBytes = qr.GetGraphic(14);

            // Logo local: wwwroot/img/logo-sigo.png.
            // Si no existe, conservar el encabezado de texto.
            byte[]? logoBytes = null;
            if (!string.IsNullOrWhiteSpace(_environment.WebRootPath))
            {
                var rutaLogo = Path.Combine(
                    _environment.WebRootPath, "images", "logSIGO_negro.png");

                try
                {
                    if (System.IO.File.Exists(rutaLogo))
                    {
                        var bytes = await System.IO.File.ReadAllBytesAsync(rutaLogo, ct);
                        if (bytes.Length > 0)
                            logoBytes = bytes;
                    }
                }
                catch (IOException)
                {
                    // Mantener el encabezado de texto si el archivo no se puede leer.
                }
                catch (UnauthorizedAccessException)
                {
                    // Mantener el encabezado si IIS no tiene acceso al archivo.
                }
            }

            var pdfBytes = Document.Create(document =>
            {
                document.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(25);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(10));

                    page.Header().Column(col =>
                    {
                        col.Item().Row(row =>
                        {
                            row.RelativeItem().Column(c =>
                            {
                                if (logoBytes != null)
                                {
                                    c.Item().AlignLeft().Width(145).Height(50)
                                        .Image(logoBytes, ImageScaling.FitArea);
                                }
                                else
                                {
                                    c.Item().Text("SIGO").Bold().FontSize(20)
                                        .FontColor(Colors.Red.Darken2);
                                }
                                c.Item().Text("Pase de acceso vehicular").Bold().FontSize(14);
                                c.Item().Text("Control de ingreso a patio y embarques").FontSize(10);
                            });

                            row.ConstantItem(170).Column(c =>
                            {
                                c.Item().Border(1).Padding(8).Column(x =>
                                {
                                    x.Item().Text("FOLIO DE ACCESO").Bold().FontSize(9);
                                    x.Item().Text(pase.FolioAcceso).Bold().FontSize(16).FontColor(Colors.Red.Darken2);
                                    x.Item().Text($"Estatus: {pase.Estatus}").FontSize(9);
                                });
                            });
                        });

                        col.Item().PaddingTop(8).LineHorizontal(1).LineColor("#8B0000");
                    });

                    page.Content().PaddingVertical(10).Column(col =>
                    {
                        col.Spacing(10);

                        col.Item().Text("Datos del transporte").Bold().FontSize(12);

                        col.Item().Border(1).Padding(10).Row(row =>
                        {
                            row.RelativeItem(3).Column(c =>
                            {
                                c.Spacing(4);

                                c.Item().Text($"Folio transporte: {pase.FolioTransporte}");
                                c.Item().Text($"Destino: {pase.Destino}");
                                c.Item().Text($"Tipo de viaje: {pase.TipoViaje}");
                                c.Item().Text($"Fletera: {pase.Fletera}");
                                c.Item().Text($"Planta de ingreso: {pase.PlantaIngreso}");
                                c.Item().Text($"Fecha programada: {pase.FechaProgramada:dd/MM/yyyy hh:mm tt}");
                                c.Item().Text($"Vigencia hasta: {pase.VigenciaHasta:dd/MM/yyyy hh:mm tt}");
                                c.Item().Text($"Carga solicitada: {(pase.CargaSolicitadaKg ?? 0):N2} kg");
                            });

                            row.ConstantItem(180).Column(c =>
                            {
                                c.Item().AlignCenter().Text("Código QR").Bold();
                                c.Item().PaddingTop(5).AlignCenter().Image(qrBytes, ImageScaling.FitArea);
                                c.Item().PaddingTop(5).AlignCenter().Text(pase.CodigoAcceso.ToString("D")).FontSize(8);
                            });
                        });

                        col.Item().Text("Datos del operador y unidad").Bold().FontSize(12);

                        col.Item().Border(1).Padding(10).Column(c =>
                        {
                            c.Spacing(4);
                            c.Item().Text($"Operador: {pase.Operador}");
                            c.Item().Text($"Teléfono: {pase.TelefonoOperador ?? "N/D"}");
                            c.Item().Text($"Número económico: {pase.NumeroEconomico ?? "N/D"}");
                            c.Item().Text($"Placas tractocamión: {pase.PlacasTracto}");
                            c.Item().Text($"Número de caja: {pase.NumeroCaja ?? "N/D"}");
                            c.Item().Text($"Placas de caja: {pase.PlacasCaja ?? "N/D"}");
                        });

                        col.Item().Text("Indicaciones").Bold().FontSize(12);

                        col.Item().Border(1).Padding(10).Text(
                            string.IsNullOrWhiteSpace(pase.Observaciones)
                                ? "Sin observaciones."
                                : pase.Observaciones
                        );

                        col.Item().Background(Colors.Grey.Lighten4).Padding(10).Column(c =>
                        {
                            c.Spacing(3);
                            c.Item().Text("Importante").Bold();
                            c.Item().Text("• Presentar este pase al ingreso de la caseta.");
                            c.Item().Text("• El código QR deberá ser escaneado por el personal de vigilancia.");
                            c.Item().Text("• El pase está sujeto a validación operativa y vigencia.");
                            c.Item().Text("• En caso de cambio de unidad, operador o fletera, deberá generarse un nuevo pase.");
                        });
                    });

                    page.Footer().AlignCenter().Text(text =>
                    {
                        text.Span("Generado desde SIGO · ");
                        text.Span($"Registro: {pase.FechaRegistro:dd/MM/yyyy hh:mm tt} · ");
                        text.Span($"Usuario: {pase.UsuarioRegistro}");
                    });
                });
            }).GeneratePdf();

            return File(
                pdfBytes,
                "application/pdf",
                $"{pase.FolioAcceso}.pdf"
            );
        }

        // ====================================================
        // GENERAR IMAGEN QR SOLA
        // ====================================================
        [HttpGet]
        [RevisarPermiso("LOGISTICA_PASES", "LEER")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> DescargarQr(
            int id,
            CancellationToken ct = default)
        {
            var usuarioId = await ObtenerUsuarioIdAsync(ct);

            if (!usuarioId.HasValue)
                return Forbid();

            const string sql = @"
SELECT p.CodigoAcceso
FROM dbo.LogisticaPaseAcceso p
INNER JOIN dbo.LogisticaFolio f
    ON f.Id = p.LogisticaFolioId
WHERE p.Id = @Id
  AND p.Estatus = 'GENERADO'
  AND p.VigenciaHasta >= SYSDATETIME()
  AND f.Cancelado = 0
  AND f.CanceladoFletera = 0
  AND f.TipoViaje = 'CONFIRMADO'
  AND LTRIM(RTRIM(f.Fletera)) =
      LTRIM(RTRIM(p.Fletera));";

            await using var cn = new SqlConnection(_connString);
            await cn.OpenAsync(ct);

            await using var cmd = new SqlCommand(sql, cn);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;

            var resultado = await cmd.ExecuteScalarAsync(ct);

            if (resultado == null || resultado == DBNull.Value)
            {
                return NotFound("El pase no existe o no está vigente.");
            }

            var codigo = (Guid)resultado;

            using var generator = new QRCodeGenerator();
            using var qrData = generator.CreateQrCode(
                codigo.ToString("D"),
                QRCodeGenerator.ECCLevel.Q);

            using var qr = new PngByteQRCode(qrData);
            byte[] imagen = qr.GetGraphic(12);

            return File(
                imagen,
                "image/png",
                $"ACC-{id:D8}.png"
            );
        }
    }
}