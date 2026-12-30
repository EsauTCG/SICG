using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ClosedXML.Excel;
using Plataforma_CG.Data;
using Plataforma_CG.Data.Entities;
using Plataforma_CG.Filters;
using Plataforma_CG.Models;
using Plataforma_CG.Services;
using Plataforma_CG.ViewModels;
using QRCoder;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Plataforma_CG.Controllers
{
    [Authorize]
    public class InventarioRefaccionesController : Controller
    {
        private const int GrupoRefacciones = 102;
        private const string ClavePermisos = "INVENTARIO_REFACCIONES";

        private readonly AppDbContext _context;
        private readonly AppDbContextUsuarios _dbUsuarios;
        private readonly IWebHostEnvironment _env;
        private readonly RefaccionSapSalidaService _sapSalidas;
        private readonly RefaccionSapSolicitudCompraService _sapCompras;
        private readonly RefaccionSapRecepcionService _sapRecepciones;

        public InventarioRefaccionesController(AppDbContext context, AppDbContextUsuarios dbUsuarios, IWebHostEnvironment env, RefaccionSapSalidaService sapSalidas, RefaccionSapSolicitudCompraService sapCompras, RefaccionSapRecepcionService sapRecepciones)
        {
            _context = context;
            _dbUsuarios = dbUsuarios;
            _env = env;
            _sapSalidas = sapSalidas;
            _sapCompras = sapCompras;
            _sapRecepciones = sapRecepciones;
        }

        // =========================================================
        //  VISTA PRINCIPAL
        // =========================================================
        [HttpGet("/Operaciones/InventarioRefacciones")]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> Index()
        {
            Response.Headers.CacheControl = "no-store, no-cache, max-age=0";

            var permisos = await PermisosHelper.ObtenerPermisoEfectivoAsync(
                _dbUsuarios, User.Identity?.Name ?? "", ClavePermisos);
            ViewBag.PuedeEliminar = permisos.PuedeEliminar;

            var (nombre, login) = await ObtenerUsuarioSesionAsync();

            ViewBag.UsuarioNombre = nombre;
            ViewBag.UsuarioLogin = login;

            return View("~/Views/Operaciones/InventarioRefacciones.cshtml");
        }

        [HttpGet("/Operaciones/AutorizacionSolicitudesRefacciones")]
        public IActionResult AutorizacionSolicitudesRefacciones()
        {
            return View("~/Views/Operaciones/AutorizacionSolicitudesRefacciones.cshtml");
        }

        // =========================================================
        //  CARGA DE DATOS (refacciones + catalogos + movimientos)
        // =========================================================
        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> Cargar()
        {
            var refacciones = await _context.Refacciones
                .AsNoTracking()
                .Where(r => r.Activo)
                .OrderBy(r => r.Descripcion)
                .Select(r => new RefaccionCargaDto
                {
                    id = r.Id,
                    sku = r.Sku,
                    desc = r.Descripcion,
                    unidadMedidaInventario = _context.ArticuloConsumiblesSap
                        .Where(a => a.ProductoCodigo == r.Sku)
                        .Select(a => a.UnidadMedidaInventario)
                        .FirstOrDefault(),
                    catId = r.CategoriaId,
                    cat = r.Categoria != null ? r.Categoria.Nombre : "",
                    ubiId = r.UbicacionId,
                    loc = r.Ubicacion != null ? r.Ubicacion.Nombre : "",
                    stock = r.Stock,
                    min = r.StockMinimo,
                    max = r.StockMaximo ?? 0,
                    costo = r.Costo,
                    codigoEtiqueta = r.CodigoEtiqueta,
                    foto = r.FotoUrl,
                    solicitudStockActiva = r.SolicitudStockActiva,
                    fechaSolicitudStock = r.FechaSolicitudStock,
                    usuarioSolicitudStock = r.UsuarioSolicitudStock,
                    planta = r.Planta
                })
                .ToListAsync();

            // Almacenes SAP por SKU (para mostrar de dónde sale el stock de cada planta).
            var almacenesSap = await _context.ArticuloConsumiblesSapAlmacen
                .AsNoTracking()
                .Select(a => new { a.ProductoCodigo, a.WarehouseCode, a.Stock, a.Disponible })
                .ToListAsync();

            var almacenesPorSku = almacenesSap
                .GroupBy(a => (a.ProductoCodigo ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g
                        .OrderBy(a => a.WarehouseCode)
                        .Select(a => new RefaccionAlmacenDto
                        {
                            codigo = a.WarehouseCode,
                            stock = a.Stock,
                            disponible = a.Disponible
                        })
                        .ToList(),
                    StringComparer.OrdinalIgnoreCase);

            foreach (var r in refacciones)
            {
                if (!almacenesPorSku.TryGetValue((r.sku ?? "").Trim(), out var lista))
                    continue;

                // La refacción pertenece a una planta: mostrar sólo los almacenes
                // de esa planta. Las filas heredadas sin planta muestran todos.
                var planta = RefaccionPlantaHelper.NormalizarPlanta(r.planta);
                r.almacenes = planta == null
                    ? lista
                    : lista
                        .Where(a => string.Equals(
                            RefaccionPlantaHelper.PlantaDeAlmacen(a.codigo),
                            planta,
                            StringComparison.OrdinalIgnoreCase))
                        .ToList();
            }

            var categorias = await _context.RefaccionCategorias
                .AsNoTracking()
                .Where(c => c.Activo)
                .OrderBy(c => c.Nombre)
                .Select(c => new { id = c.Id, nombre = c.Nombre })
                .ToListAsync();

            var ubicaciones = await _context.RefaccionUbicaciones
                .AsNoTracking()
                .Where(u => u.Activo)
                .OrderBy(u => u.Nombre)
                .Select(u => new { id = u.Id, nombre = u.Nombre })
                .ToListAsync();

            var maquinas = await _context.RefaccionMaquinas
                .AsNoTracking()
                .Where(m => m.Activo)
                .OrderBy(m => m.Nombre)
                .Select(m => new { id = m.Id, nombre = m.Nombre })
                .ToListAsync();

            var usoCat = await _context.Refacciones
                .AsNoTracking()
                .Where(r => r.Activo && r.CategoriaId != null)
                .GroupBy(r => r.CategoriaId!.Value)
                .Select(g => new { id = g.Key, uso = g.Count() })
                .ToListAsync();

            var usoUbi = await _context.Refacciones
                .AsNoTracking()
                .Where(r => r.Activo && r.UbicacionId != null)
                .GroupBy(r => r.UbicacionId!.Value)
                .Select(g => new { id = g.Key, uso = g.Count() })
                .ToListAsync();

            var dictUsoCat = usoCat.ToDictionary(x => x.id, x => x.uso);
            var dictUsoUbi = usoUbi.ToDictionary(x => x.id, x => x.uso);

            var usoMaq = await _context.RefaccionMovimientos
                .AsNoTracking()
                .Where(m => m.MaquinaDestino != null && m.MaquinaDestino != "")
                .GroupBy(m => m.MaquinaDestino!)
                .Select(g => new { nombre = g.Key, uso = g.Count() })
                .ToListAsync();

            var dictUsoMaq = usoMaq.ToDictionary(x => x.nombre, x => x.uso, StringComparer.OrdinalIgnoreCase);

            var movimientos = await _context.RefaccionMovimientos
                .AsNoTracking()
                .OrderByDescending(m => m.Fecha)
                .ThenByDescending(m => m.Id)
                .Take(100)
                .Select(m => new
                {
                    tipo = m.Tipo,
                    desc = m.Refaccion != null ? m.Refaccion.Descripcion : "",
                    sku = m.Refaccion != null ? m.Refaccion.Sku : "",
                    referencia = m.Referencia,
                    cantidad = m.Cantidad,
                    stockResultante = m.StockResultante,
                    folio = m.Folio,
                    maquina = m.MaquinaDestino,
                    usuario = m.Usuario,
                    fecha = m.Fecha,
                    planta = m.Refaccion != null ? m.Refaccion.Planta : null
                })
                .ToListAsync();

            var vista = await ObtenerVistaAsync();
            var cuentasContablesSap = await _context.CuentasContablesSap
                .AsNoTracking()
                .Where(x => x.Activa)
                .OrderBy(x => x.CodigoCuenta)
                .ToListAsync();
            return Json(new
            {
                ok = true,
                vista,
                refacciones,
                categorias = categorias.Select(c => new { c.id, c.nombre, uso = dictUsoCat.ContainsKey(c.id) ? dictUsoCat[c.id] : 0 }),
                ubicaciones = ubicaciones.Select(u => new { u.id, u.nombre, uso = dictUsoUbi.ContainsKey(u.id) ? dictUsoUbi[u.id] : 0 }),
                maquinas = maquinas.Select(m => new { m.id, m.nombre, uso = dictUsoMaq.ContainsKey(m.nombre) ? dictUsoMaq[m.nombre] : 0 }),
                movimientos,
                sap = _sapSalidas.ObtenerConfiguracion(cuentasContablesSap)
            });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> MarcarSolicitudStock([FromBody] RefaccionSolicitudStockRequest req)
        {
            if (req == null || req.Id <= 0)
                return Json(new { ok = false, mensaje = "Refacción inválida." });

            var refaccion = await _context.Refacciones.FirstOrDefaultAsync(r => r.Id == req.Id && r.Activo);
            if (refaccion == null)
                return Json(new { ok = false, mensaje = "No se encontró la refacción." });

            refaccion.SolicitudStockActiva = req.Solicitada;
            refaccion.FechaSolicitudStock = req.Solicitada ? DateTime.Now : null;
            refaccion.UsuarioSolicitudStock = req.Solicitada ? UsuarioActual() : null;
            refaccion.FechaModificacion = DateTime.Now;
            refaccion.UsuarioModificacion = UsuarioActual();

            await _context.SaveChangesAsync();
            return Json(new { ok = true, solicitada = refaccion.SolicitudStockActiva });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> CrearSolicitudCompraSap([FromBody] RefaccionSapSolicitudCompraCrearRequest req)
        {
            if (req == null)
                return Json(new { ok = false, mensaje = "No se recibieron datos de la solicitud." });

            var resultado = await _sapCompras.CrearAsync(req, UsuarioActual());
            if (!resultado.Ok || resultado.Solicitud == null)
                return BadRequest(new { ok = false, mensaje = resultado.Mensaje });

            return Json(new
            {
                ok = true,
                solicitudId = resultado.Solicitud.Id,
                folio = resultado.Solicitud.Folio,
                mensaje = resultado.Mensaje
            });
        }

        [HttpGet]
        public async Task<IActionResult> SolicitudesCompraSapRefacciones()
        {
            try
            {
                return Json(await _sapCompras.ObtenerEstadoAsync());
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { ok = false, mensaje = ex.GetBaseException().Message });
            }
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ELIMINAR")]
        public async Task<IActionResult> RevisarSolicitudCompraSapRefacciones([FromBody] RefaccionSapDecisionSolicitudRequest req)
        {
            if (req == null || req.Id <= 0) return BadRequest(new { ok = false, mensaje = "Solicitud inválida." });
            var result = await _sapCompras.RevisarJefeAreaAsync(req.Id, req.Aprobar, req.Comentario, UsuarioActual());
            return Json(new { ok = result.Ok, mensaje = result.Mensaje });
        }

        [HttpPost]
        public async Task<IActionResult> AutorizarSolicitudCompraSapRefacciones([FromBody] RefaccionSapDecisionSolicitudRequest req)
        {
            if (req == null || req.Id <= 0) return BadRequest(new { ok = false, mensaje = "Solicitud inválida." });
            var result = await _sapCompras.AutorizarContaduriaAsync(req.Id, req.Aprobar, req.Comentario, UsuarioActual());
            return Json(new { ok = result.Ok, mensaje = result.Mensaje });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> EnviarSolicitudCompraSapRefacciones([FromBody] RefaccionSapEnviarSolicitudRequest req)
        {
            if (req == null || req.Id <= 0)
                return BadRequest(new { ok = false, mensaje = "Solicitud inválida." });

            var resultado = await _sapCompras.EnviarAsync(req.Id);
            return Json(new
            {
                ok = resultado.Ok,
                yaEnviada = resultado.YaEnviada,
                mensaje = resultado.Mensaje,
                docEntry = resultado.DocEntry,
                docNum = resultado.DocNum
            });
        }

        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> OrdenesCompraPendientesRecepcionSap()
        {
            try { return Json(await _sapRecepciones.ObtenerOrdenesAbiertasAsync()); }
            catch (Exception ex) { return StatusCode(502, new { ok = false, mensaje = ex.GetBaseException().Message }); }
        }

        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> ObtenerDocumentoOrdenCompraRecepcionSap(int docEntry)
        {
            try { return Json(await _sapRecepciones.ObtenerDocumentoOrdenSapAsync(docEntry)); }
            catch (Exception ex) { return StatusCode(502, new { ok = false, mensaje = ex.GetBaseException().Message }); }
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> RegistrarRecepcionCompraSap([FromBody] RefaccionSapRecepcionCrearRequest req)
        {
            if (req == null) return BadRequest(new { ok = false, mensaje = "No se recibieron datos de recepción." });
            var result = await _sapRecepciones.RegistrarAsync(req, UsuarioActual());
            return Json(new { ok = result.Ok, mensaje = result.Mensaje, sapDocNum = result.SapDocNum });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> ReaplicarInventarioRecepcionSap([FromBody] RefaccionSapEnviarSolicitudRequest req)
        {
            if (req == null || req.Id <= 0) return BadRequest(new { ok = false, mensaje = "Recepción inválida." });
            var result = await _sapRecepciones.ReaplicarInventarioAsync(req.Id);
            return Json(new { ok = result.Ok, mensaje = result.Mensaje });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> ReintentarRecepcionCompraSap([FromBody] RefaccionSapEnviarSolicitudRequest req)
        {
            if (req == null || req.Id <= 0) return BadRequest(new { ok = false, mensaje = "Recepción inválida." });
            var result = await _sapRecepciones.ReintentarAsync(req.Id);
            return Json(new { ok = result.Ok, mensaje = result.Mensaje });
        }

        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> ExportarPendientesExcel(string? planta)
        {
            var plantaNormalizada = RefaccionPlantaHelper.NormalizarPlanta(planta);
            var consulta = _context.Refacciones
                .AsNoTracking()
                .Where(r => r.Activo);

            if (plantaNormalizada != null)
                consulta = consulta.Where(r => r.Planta != null && r.Planta.ToUpper() == plantaNormalizada);

            var articulos = await consulta
                .Select(r => new
                {
                    r.Sku,
                    r.Descripcion,
                    Unidad = _context.ArticuloConsumiblesSap
                        .Where(a => a.ProductoCodigo == r.Sku)
                        .Select(a => a.UnidadMedidaInventario)
                        .FirstOrDefault(),
                    Ubicacion = r.Ubicacion != null ? r.Ubicacion.Nombre : "",
                    r.Stock,
                    r.StockMinimo,
                    StockMaximo = r.StockMaximo ?? 0,
                    r.SolicitudStockActiva,
                    r.FechaSolicitudStock,
                    r.UsuarioSolicitudStock
                })
                .ToListAsync();

            using var workbook = new XLWorkbook();
            var ws = workbook.Worksheets.Add("Pendientes refacciones");
            var headers = new[] { "Estado solicitud", "Prioridad", "SKU", "Descripción", "Unidad inventario", "Ubicación", "Stock", "Mínimo", "Máximo", "Cantidad sugerida", "Fecha solicitud", "Solicitado por" };
            for (var i = 0; i < headers.Length; i++)
                ws.Cell(1, i + 1).Value = headers[i];

            var row = 2;
            foreach (var item in articulos)
            {
                var nivel = item.Stock == 0 ? "AGOTADO"
                    : item.StockMinimo > 0 && item.Stock <= item.StockMinimo ? "BAJO MÍNIMO"
                    : item.StockMaximo > 0 && item.Stock > item.StockMaximo ? "SOBRE MÁXIMO"
                    : null;
                if (nivel == null) continue;

                var objetivo = item.StockMaximo > 0 ? item.StockMaximo : Math.Max(item.StockMinimo * 2, item.StockMinimo + 1);
                var sugerido = nivel == "SOBRE MÁXIMO"
                    ? item.Stock - item.StockMaximo
                    : Math.Max(objetivo - item.Stock, 1);

                ws.Cell(row, 1).Value = item.SolicitudStockActiva ? "YA SOLICITADO" : "PENDIENTE";
                ws.Cell(row, 2).Value = nivel;
                ws.Cell(row, 3).Value = item.Sku;
                ws.Cell(row, 4).Value = item.Descripcion;
                ws.Cell(row, 5).Value = item.Unidad ?? "";
                ws.Cell(row, 6).Value = item.Ubicacion;
                ws.Cell(row, 7).Value = item.Stock;
                ws.Cell(row, 8).Value = item.StockMinimo;
                ws.Cell(row, 9).Value = item.StockMaximo;
                ws.Cell(row, 10).Value = sugerido;
                if (item.FechaSolicitudStock.HasValue)
                    ws.Cell(row, 11).Value = item.FechaSolicitudStock.Value;
                ws.Cell(row, 12).Value = item.UsuarioSolicitudStock ?? "";
                row++;
            }

            var encabezado = ws.Range(1, 1, 1, headers.Length);
            encabezado.Style.Font.Bold = true;
            encabezado.Style.Font.FontColor = XLColor.White;
            encabezado.Style.Fill.BackgroundColor = XLColor.DarkRed;
            ws.SheetView.FreezeRows(1);
            if (row > 2) ws.Range(1, 1, row - 1, headers.Length).SetAutoFilter();
            ws.Columns().AdjustToContents();
            ws.Column(4).Width = Math.Min(ws.Column(4).Width, 55);

            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            var sufijoPlanta = plantaNormalizada ?? "TODAS";
            var nombre = $"Pendientes_Refacciones_{sufijoPlanta}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";
            return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", nombre);
        }

        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> ExportarCategoriaExcel(string? categoria, string? planta, string? busqueda)
        {
            var plantaNormalizada = RefaccionPlantaHelper.NormalizarPlanta(planta);
            if (plantaNormalizada == null)
                return BadRequest("Selecciona una planta válida para exportar.");

            categoria = (categoria ?? "Todos").Trim();
            busqueda = (busqueda ?? "").Trim();

            var consulta = _context.Refacciones
                .AsNoTracking()
                .Where(r => r.Activo && r.Planta == plantaNormalizada);

            if (categoria.Equals("Bajo Stock", StringComparison.OrdinalIgnoreCase))
                consulta = consulta.Where(r => r.Stock <= r.StockMinimo);
            else if (categoria.Equals("Sobre Stock", StringComparison.OrdinalIgnoreCase))
                consulta = consulta.Where(r => r.StockMaximo.HasValue && r.StockMaximo.Value > 0 && r.Stock > r.StockMaximo.Value);
            else if (!categoria.Equals("Todos", StringComparison.OrdinalIgnoreCase))
                consulta = consulta.Where(r => r.Categoria != null && r.Categoria.Nombre == categoria);

            if (!string.IsNullOrWhiteSpace(busqueda))
            {
                consulta = consulta.Where(r =>
                    r.Sku.Contains(busqueda) ||
                    r.Descripcion.Contains(busqueda) ||
                    (r.Ubicacion != null && r.Ubicacion.Nombre.Contains(busqueda)));
            }

            var articulos = await consulta
                .OrderBy(r => r.Sku)
                .Select(r => new
                {
                    r.Sku,
                    r.Descripcion,
                    Planta = r.Planta ?? "",
                    Categoria = r.Categoria != null ? r.Categoria.Nombre : "",
                    Unidad = _context.ArticuloConsumiblesSap
                        .Where(a => a.ProductoCodigo == r.Sku)
                        .Select(a => a.UnidadMedidaInventario)
                        .FirstOrDefault(),
                    Ubicacion = r.Ubicacion != null ? r.Ubicacion.Nombre : "",
                    r.Stock,
                    Minimo = r.StockMinimo,
                    Maximo = r.StockMaximo ?? 0,
                    r.Costo
                })
                .ToListAsync();

            using var workbook = new XLWorkbook();
            var ws = workbook.Worksheets.Add("Inventario refacciones");
            var headers = new[] { "SKU", "Descripción", "Planta", "Unidad inventario", "Categoría", "Ubicación", "Mínimo", "Máximo", "Stock", "Costo" };
            for (var i = 0; i < headers.Length; i++)
                ws.Cell(1, i + 1).Value = headers[i];

            for (var i = 0; i < articulos.Count; i++)
            {
                var item = articulos[i];
                var row = i + 2;
                ws.Cell(row, 1).Value = item.Sku;
                ws.Cell(row, 2).Value = item.Descripcion;
                ws.Cell(row, 3).Value = item.Planta;
                ws.Cell(row, 4).Value = item.Unidad ?? "";
                ws.Cell(row, 5).Value = item.Categoria;
                ws.Cell(row, 6).Value = item.Ubicacion;
                ws.Cell(row, 7).Value = item.Minimo;
                ws.Cell(row, 8).Value = item.Maximo;
                ws.Cell(row, 9).Value = item.Stock;
                ws.Cell(row, 10).Value = item.Costo;
            }

            var encabezado = ws.Range(1, 1, 1, headers.Length);
            encabezado.Style.Font.Bold = true;
            encabezado.Style.Font.FontColor = XLColor.White;
            encabezado.Style.Fill.BackgroundColor = XLColor.DarkRed;
            ws.SheetView.FreezeRows(1);
            if (articulos.Count > 0)
                ws.Range(1, 1, articulos.Count + 1, headers.Length).SetAutoFilter();
            ws.Columns().AdjustToContents();
            ws.Column(2).Width = Math.Min(ws.Column(2).Width, 55);

            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            var categoriaArchivo = string.Concat(categoria.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            if (string.IsNullOrWhiteSpace(categoriaArchivo)) categoriaArchivo = "Todos";
            var nombre = $"Refacciones_{plantaNormalizada}_{categoriaArchivo}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";
            return File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", nombre);
        }

        // =========================================================
        //  PREFERENCIA DE VISTA (tarjetas / tabla) POR USUARIO
        // =========================================================
        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> GuardarVista([FromBody] VistaModoRequest req)
        {
            var modo = (req?.Vista ?? "").Trim().ToLowerInvariant();
            if (modo != "grid" && modo != "table")
                return Json(new { ok = false, mensaje = "Modo de vista inválido." });

            await GuardarVistaAsync(modo);
            return Json(new { ok = true, mensaje = "Vista guardada." });
        }

        // =========================================================
        //  REFACCIONES: ALTA / EDICIÓN
        // =========================================================
        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> GuardarRefaccion([FromBody] RefaccionGuardarRequest req)
        {
            if (req == null)
                return Json(new { ok = false, mensaje = "Datos inválidos." });

            var login = UsuarioActual();

            var sku = (req.Sku ?? "").Trim();
            var desc = (req.Desc ?? "").Trim();
            var planta = RefaccionPlantaHelper.NormalizarPlanta(req.Planta);

            if (string.IsNullOrWhiteSpace(sku))
                return Json(new { ok = false, mensaje = "El Código/SKU es obligatorio." });
            if (string.IsNullOrWhiteSpace(desc))
                return Json(new { ok = false, mensaje = "La descripción es obligatoria." });
            if (planta == null)
                return Json(new { ok = false, mensaje = "Selecciona una planta (TIF o P1)." });

            var skuKey = sku.ToUpperInvariant();
            var dup = await _context.Refacciones
                .AnyAsync(r => r.Id != req.Id &&
                               r.Sku.ToUpper() == skuKey &&
                               (r.Planta ?? "").ToUpper() == planta);
            if (dup)
                return Json(new { ok = false, mensaje = $"El SKU \"{sku}\" ya está registrado en la planta {planta}." });

            var catId = await ResolverCategoriaAsync(req.Cat, login);
            var ubiId = await ResolverUbicacionAsync(req.Loc, login);

            if (req.Id > 0)
            {
                var r = await _context.Refacciones.FirstOrDefaultAsync(x => x.Id == req.Id);
                if (r == null)
                    return Json(new { ok = false, mensaje = "Refacción no encontrada." });

                r.Sku = sku;
                r.Descripcion = desc;
                r.Planta = planta;
                r.CategoriaId = catId;
                r.UbicacionId = ubiId;
                r.StockMinimo = req.Min < 0 ? 0 : req.Min;
                r.StockMaximo = req.Max < 0 ? 0 : req.Max;
                r.Costo = req.Costo < 0 ? 0 : req.Costo;
                r.CodigoEtiqueta = "REF|" + sku;
                r.FechaModificacion = DateTime.Now;
                r.UsuarioModificacion = login;

                // Si cambian el stock desde la ficha, se registra como AJUSTE para no romper el kardex
                var nuevoStock = req.Stock < 0 ? 0 : req.Stock;
                var delta = nuevoStock - r.Stock;
                if (delta != 0)
                {
                    r.Stock = nuevoStock;
                    _context.RefaccionMovimientos.Add(new RefaccionMovimiento
                    {
                        RefaccionId = r.Id,
                        Tipo = "AJUSTE",
                        Cantidad = delta,
                        StockResultante = nuevoStock,
                        Referencia = "Ajuste por edición",
                        Usuario = login,
                        Fecha = DateTime.Now
                    });
                }
            }
            else
            {
                var stockInicial = req.Stock < 0 ? 0 : req.Stock;
                var r = new Refaccion
                {
                    Sku = sku,
                    Descripcion = desc,
                    Planta = planta,
                    CategoriaId = catId,
                    UbicacionId = ubiId,
                    Stock = stockInicial,
                    StockMinimo = req.Min < 0 ? 0 : req.Min,
                    StockMaximo = req.Max < 0 ? 0 : req.Max,
                    Costo = req.Costo < 0 ? 0 : req.Costo,
                    CodigoEtiqueta = "REF|" + sku,
                    Activo = true,
                    FechaCreacion = DateTime.Now,
                    UsuarioCreacion = login
                };
                _context.Refacciones.Add(r);
                await _context.SaveChangesAsync();

                if (stockInicial > 0)
                {
                    _context.RefaccionMovimientos.Add(new RefaccionMovimiento
                    {
                        RefaccionId = r.Id,
                        Tipo = "ENTRADA",
                        Cantidad = stockInicial,
                        StockResultante = stockInicial,
                        Referencia = "Alta inicial",
                        Usuario = login,
                        Fecha = DateTime.Now
                    });
                }
            }

            await _context.SaveChangesAsync();
            return Json(new { ok = true, mensaje = "Refacción guardada." });
        }

        [HttpPost]
        [RequestSizeLimit(10_000_000)]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> PrevisualizarMinMaxExcel(IFormFile? archivo)
        {
            var (filas, error) = await PrepararImportacionMinMaxAsync(archivo);
            if (error != null) return BadRequest(new { ok = false, mensaje = error });
            var datos = filas!;

            return Json(new
            {
                ok = true,
                filas = datos.Select(f => new { f.Sku, f.Planta, f.MinimoNuevo, f.MaximoNuevo, f.MinimoActual, f.MaximoActual, f.Estado, f.Detalle }),
                listos = datos.Count(f => f.Estado == "LISTO"),
                noEncontrados = datos.Count(f => f.Estado == "NO_ENCONTRADO"),
                sinCambios = datos.Count(f => f.Estado == "SIN_CAMBIOS"),
                omitidos = datos.Count(f => f.Estado == "OMITIDO")
            });
        }

        [HttpPost]
        [RequestSizeLimit(10_000_000)]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> AplicarMinMaxExcel(IFormFile? archivo)
        {
            var (filas, error) = await PrepararImportacionMinMaxAsync(archivo);
            if (error != null) return BadRequest(new { ok = false, mensaje = error });
            var datos = filas!;
            var actualizables = datos.Where(f => f.Estado == "LISTO" && f.Refaccion != null).ToList();
            if (actualizables.Count == 0)
                return BadRequest(new { ok = false, mensaje = "El archivo no contiene cambios válidos para aplicar." });

            var ahora = DateTime.Now;
            var usuario = UsuarioActual();
            await using var transaccion = await _context.Database.BeginTransactionAsync();
            foreach (var fila in actualizables)
            {
                fila.Refaccion!.StockMinimo = fila.MinimoNuevo ?? fila.Refaccion.StockMinimo;
                fila.Refaccion.StockMaximo = fila.MaximoNuevo ?? fila.Refaccion.StockMaximo;
                fila.Refaccion.FechaModificacion = ahora;
                fila.Refaccion.UsuarioModificacion = usuario;
            }

            await _context.SaveChangesAsync();
            await transaccion.CommitAsync();

            return Json(new
            {
                ok = true,
                actualizados = actualizables.Count,
                noEncontrados = datos.Count(f => f.Estado == "NO_ENCONTRADO"),
                omitidos = datos.Count(f => f.Estado == "OMITIDO"),
                mensaje = $"Se actualizaron mínimos y máximos de {actualizables.Count} artículos."
            });
        }

        private async Task<(List<FilaMinMaxImportacion>? Filas, string? Error)> PrepararImportacionMinMaxAsync(IFormFile? archivo)
        {
            if (archivo == null || archivo.Length == 0)
                return (null, "Selecciona el Excel que contiene la hoja Base de Articulos.");
            if (!string.Equals(Path.GetExtension(archivo.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
                return (null, "El archivo debe tener formato .xlsx.");

            List<FilaMinMaxImportacion> filas;
            try
            {
                await using var stream = archivo.OpenReadStream();
                using var workbook = new XLWorkbook(stream);
                var ws = workbook.Worksheets.FirstOrDefault(x => x.Name.Equals("Base de Articulos", StringComparison.OrdinalIgnoreCase));
                if (ws == null) return (null, "No se encontró la hoja Base de Articulos en el archivo.");

                filas = new List<FilaMinMaxImportacion>();
                var ultimaFila = ws.LastRowUsed()?.RowNumber() ?? 2;
                for (var row = 3; row <= ultimaFila; row++)
                {
                    var sku = ws.Cell(row, 1).GetString().Trim();
                    if (string.IsNullOrWhiteSpace(sku)) continue;
                    if (!int.TryParse(ws.Cell(row, 3).GetString().Trim(), out var grupo) || grupo != GrupoRefacciones)
                        continue;

                    var p1Max = LeerDecimalExcel(ws.Cell(row, 6), out var p1MaxValido);
                    var p1Min = LeerDecimalExcel(ws.Cell(row, 7), out var p1MinValido);
                    var tifMax = LeerDecimalExcel(ws.Cell(row, 14), out var tifMaxValido);
                    var tifMin = LeerDecimalExcel(ws.Cell(row, 15), out var tifMinValido);
                    if (p1Min.HasValue || p1Max.HasValue || !p1MinValido || !p1MaxValido)
                        filas.Add(new FilaMinMaxImportacion { FilaExcel = row, Sku = sku, Planta = "P1", MinimoNuevo = p1Min, MaximoNuevo = p1Max, ValoresValidos = p1MinValido && p1MaxValido });
                    if (tifMin.HasValue || tifMax.HasValue || !tifMinValido || !tifMaxValido)
                        filas.Add(new FilaMinMaxImportacion { FilaExcel = row, Sku = sku, Planta = "TIF", MinimoNuevo = tifMin, MaximoNuevo = tifMax, ValoresValidos = tifMinValido && tifMaxValido });
                }
            }
            catch (Exception ex)
            {
                return (null, $"No se pudo leer el Excel: {ex.GetBaseException().Message}");
            }

            var duplicados = filas.GroupBy(f => f.Sku, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Select(f => f.FilaExcel).Distinct().Count() > 1)
                .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var skus = filas.Select(f => f.Sku.ToUpper()).Distinct().ToList();
            var existentes = await _context.Refacciones
                .Where(r => r.Activo && r.Sku != null && skus.Contains(r.Sku.ToUpper()))
                .ToListAsync();
            var porClave = existentes
                .GroupBy(r => $"{r.Sku.Trim().ToUpperInvariant()}|{(r.Planta ?? "").Trim().ToUpperInvariant()}")
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var fila in filas)
            {
                if (duplicados.Contains(fila.Sku))
                {
                    fila.Estado = "OMITIDO";
                    fila.Detalle = "El SKU aparece duplicado en el archivo.";
                    continue;
                }
                if (!fila.ValoresValidos || (fila.MinimoNuevo.HasValue && fila.MinimoNuevo < 0) || (fila.MaximoNuevo.HasValue && fila.MaximoNuevo < 0))
                {
                    fila.Estado = "OMITIDO";
                    fila.Detalle = "El mínimo o máximo tiene un valor no numérico o negativo.";
                    continue;
                }
                if (!fila.MinimoNuevo.HasValue && !fila.MaximoNuevo.HasValue)
                {
                    fila.Estado = "OMITIDO";
                    fila.Detalle = "No hay mínimo ni máximo capturado para esta planta.";
                    continue;
                }
                if (!porClave.TryGetValue($"{fila.Sku.Trim().ToUpperInvariant()}|{fila.Planta}", out var refaccion))
                {
                    fila.Estado = "NO_ENCONTRADO";
                    fila.Detalle = "No existe este SKU activo en esa planta; no se creará automáticamente.";
                    continue;
                }

                fila.Refaccion = refaccion;
                fila.MinimoActual = refaccion.StockMinimo;
                fila.MaximoActual = refaccion.StockMaximo;
                var minimoFinal = fila.MinimoNuevo ?? refaccion.StockMinimo;
                var maximoFinal = fila.MaximoNuevo ?? refaccion.StockMaximo;
                if (maximoFinal.HasValue && maximoFinal.Value > 0 && minimoFinal > maximoFinal.Value)
                {
                    fila.Estado = "OMITIDO";
                    fila.Detalle = "El mínimo quedaría mayor que el máximo.";
                    continue;
                }

                if ((!fila.MinimoNuevo.HasValue || fila.MinimoNuevo.Value == refaccion.StockMinimo) &&
                    (!fila.MaximoNuevo.HasValue || fila.MaximoNuevo.Value == refaccion.StockMaximo))
                {
                    fila.Estado = "SIN_CAMBIOS";
                    fila.Detalle = "Los valores del Excel ya coinciden con SIGO.";
                    continue;
                }

                fila.Estado = "LISTO";
                fila.Detalle = "Se actualizará únicamente el mínimo y/o máximo.";
            }

            return (filas, null);
        }

        private static decimal? LeerDecimalExcel(IXLCell celda, out bool valido)
        {
            valido = true;
            if (celda.IsEmpty()) return null;
            if (celda.TryGetValue<decimal>(out var numero)) return numero;
            var texto = celda.GetString().Trim();
            if (string.IsNullOrWhiteSpace(texto)) return null;
            if (decimal.TryParse(texto, NumberStyles.Number, CultureInfo.InvariantCulture, out numero) ||
                decimal.TryParse(texto, NumberStyles.Number, CultureInfo.GetCultureInfo("es-MX"), out numero)) return numero;
            valido = false;
            return null;
        }

        private sealed class FilaMinMaxImportacion
        {
            public int FilaExcel { get; set; }
            public string Sku { get; set; } = "";
            public string Planta { get; set; } = "";
            public decimal? MinimoNuevo { get; set; }
            public decimal? MaximoNuevo { get; set; }
            public decimal? MinimoActual { get; set; }
            public decimal? MaximoActual { get; set; }
            public bool ValoresValidos { get; set; }
            public string Estado { get; set; } = "";
            public string Detalle { get; set; } = "";
            public Refaccion? Refaccion { get; set; }
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> EliminarRefaccion([FromBody] CatalogoEliminarRequest req)
        {
            var r = await _context.Refacciones.FirstOrDefaultAsync(x => x.Id == req.Id);
            if (r == null)
                return Json(new { ok = false, mensaje = "Refacción no encontrada." });

            r.Activo = false;
            r.FechaModificacion = DateTime.Now;
            r.UsuarioModificacion = UsuarioActual();
            await _context.SaveChangesAsync();

            return Json(new { ok = true, mensaje = "Refacción eliminada." });
        }

        // =========================================================
        //  MOVIMIENTOS: ENTRADA / SALIDA / AJUSTE
        // =========================================================
        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> RegistrarMovimiento([FromBody] MovimientoRequest req)
        {
            if (req == null)
                return Json(new { ok = false, mensaje = "Datos inválidos." });

            var r = await _context.Refacciones.FirstOrDefaultAsync(x => x.Id == req.Id);
            if (r == null)
                return Json(new { ok = false, mensaje = "Refacción no encontrada." });

            var tipo = (req.Tipo ?? "").Trim().ToUpperInvariant();
            int delta;

            if (tipo == "SALIDA")
            {
                if (!string.IsNullOrWhiteSpace(req.CuentaDepartamentoSap))
                {
                    if (!int.TryParse(req.CuentaDepartamentoSap, out _))
                        return Json(new { ok = false, mensaje = "La cuenta para el campo Departamento debe tener un código numérico." });
                    if (!await _context.CuentasContablesSap.AsNoTracking().AnyAsync(x => x.CodigoCuenta == req.CuentaDepartamentoSap && x.Activa))
                        return Json(new { ok = false, mensaje = "La cuenta seleccionada para Departamento no está activa. Sincroniza las cuentas contables." });
                }
                if (string.IsNullOrWhiteSpace(req.Maquina))
                    return Json(new { ok = false, mensaje = "Selecciona la máquina o equipo de destino." });
                var errorSap = await _sapSalidas.ValidarSeleccionAsync(req.Sap);
                if (errorSap != null)
                    return Json(new { ok = false, mensaje = errorSap });
                var plantaArticulo = RefaccionPlantaHelper.NormalizarPlanta(r.Planta);
                var plantaAlmacen = RefaccionPlantaHelper.PlantaDeAlmacen(req.Sap?.WarehouseCode);
                if (plantaArticulo != null && plantaAlmacen != plantaArticulo)
                    return Json(new { ok = false, mensaje = $"El almacén {req.Sap?.WarehouseCode} no corresponde a la planta {plantaArticulo} del artículo {r.Sku}." });
                delta = -Math.Abs(req.Cantidad);
            }
            else if (tipo == "ENTRADA")
            {
                delta = Math.Abs(req.Cantidad);
            }
            else
            {
                tipo = "AJUSTE";
                delta = req.Cantidad;
            }

            if (delta == 0)
                return Json(new { ok = false, mensaje = "Ingresa una cantidad válida." });

            if (r.Stock + delta < 0)
                return Json(new { ok = false, mensaje = $"Stock insuficiente. Disponible: {r.Stock}." });

            r.Stock += delta;

            var folioSalida = tipo == "SALIDA"
                ? "SAL-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]
                : null;

            _context.RefaccionMovimientos.Add(new RefaccionMovimiento
            {
                RefaccionId = r.Id,
                Tipo = tipo,
                Cantidad = delta,
                StockResultante = r.Stock,
                Folio = folioSalida,
                Referencia = string.IsNullOrWhiteSpace(req.Referencia) ? "Sin documento" : req.Referencia.Trim(),
                MaquinaDestino = (tipo == "SALIDA") ? (req.Maquina ?? "").Trim() : null,
                Comentario = req.Comentario,
                Usuario = UsuarioActual(),
                Fecha = DateTime.Now
            });

            if (folioSalida != null)
            {
                var referencia = string.IsNullOrWhiteSpace(req.Referencia) ? "Sin documento" : req.Referencia.Trim();
                var comentario = ConstruirComentarioSap(req.Comentario, new[] { req.Maquina });
                _context.RefaccionSapDocumentos.Add(new RefaccionSapDocumento
                {
                    TipoMovimiento = "SALIDA",
                    Folio = folioSalida,
                    Estado = "PENDIENTE",
                    FechaCreacion = DateTime.Now,
                    Usuario = UsuarioActual(),
                    Referencia = referencia,
                    Comentario = comentario,
                    CantidadLineas = 1,
                    JsonSap = _sapSalidas.CrearDocumentoJson(
                        folioSalida,
                        DateTime.Today,
                        referencia,
                        comentario,
                        new[] { (r, Math.Abs(delta)) },
                        req.Sap,
                        req.CuentaDepartamentoSap)
                });
            }

            await _context.SaveChangesAsync();

            return Json(new
            {
                ok = true,
                mensaje = folioSalida == null
                    ? "Movimiento registrado."
                    : $"Salida registrada en Sigo y pendiente de envío a SAP. Folio: {folioSalida}.",
                stock = r.Stock,
                folio = folioSalida,
                sapPendiente = folioSalida != null
            });
        }

        // =========================================================
        //  PUNTO DE VENTA (salida por escaneo)
        // =========================================================
        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> RegistrarSalidaPos([FromBody] SalidaPosRequest req)
        {
            if (req == null || req.Lineas == null || req.Lineas.Count == 0)
                return Json(new { ok = false, mensaje = "No hay artículos escaneados." });

            var maquinaGlobal = (req.Maquina ?? "").Trim();

            if (!string.IsNullOrWhiteSpace(req.CuentaDepartamentoSap))
            {
                if (!int.TryParse(req.CuentaDepartamentoSap, out _))
                    return Json(new { ok = false, mensaje = "La cuenta para el campo Departamento debe tener un código numérico." });
                if (!await _context.CuentasContablesSap.AsNoTracking().AnyAsync(x => x.CodigoCuenta == req.CuentaDepartamentoSap && x.Activa))
                    return Json(new { ok = false, mensaje = "La cuenta seleccionada para Departamento no está activa. Sincroniza las cuentas contables." });
            }

            var ids = req.Lineas.Select(l => l.Id).Distinct().ToList();
            var items = await _context.Refacciones
                .Where(r => ids.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id);
            var cuentasSapPermitidas = (await _context.CuentasContablesSap
                    .AsNoTracking()
                    .Where(x => x.Activa)
                    .Select(x => x.CodigoCuenta)
                    .ToListAsync())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Validación previa (no aplica nada si algo falla)
            foreach (var linea in req.Lineas)
            {
                if (linea.Cantidad <= 0)
                    return Json(new { ok = false, mensaje = "Hay una línea con cantidad inválida." });

                if (!items.TryGetValue(linea.Id, out var r))
                    return Json(new { ok = false, mensaje = "Uno de los artículos ya no existe." });

                if (r.Stock < linea.Cantidad)
                    return Json(new { ok = false, mensaje = $"Stock insuficiente para \"{r.Descripcion}\" (disponible {r.Stock})." });

                var maquinaLinea = string.IsNullOrWhiteSpace(linea.Maquina) ? maquinaGlobal : linea.Maquina.Trim();
                if (string.IsNullOrWhiteSpace(maquinaLinea))
                    return Json(new { ok = false, mensaje = $"Asigna la máquina o equipo de destino para \"{r.Descripcion}\"." });

                var errorSap = await _sapSalidas.ValidarSeleccionAsync(linea.Sap ?? req.Sap, cuentasSapPermitidas);
                if (errorSap != null)
                    return Json(new { ok = false, mensaje = $"{r.Descripcion}: {errorSap}" });

                var datosSap = linea.Sap ?? req.Sap;
                var plantaArticulo = RefaccionPlantaHelper.NormalizarPlanta(r.Planta);
                var plantaAlmacen = RefaccionPlantaHelper.PlantaDeAlmacen(datosSap?.WarehouseCode);
                if (plantaArticulo != null && plantaAlmacen != plantaArticulo)
                    return Json(new { ok = false, mensaje = $"El almacén {datosSap?.WarehouseCode} no corresponde a la planta {plantaArticulo} del artículo {r.Sku}." });
            }

            var login = UsuarioActual();
            var folio = "SAL-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];

            foreach (var linea in req.Lineas)
            {
                var r = items[linea.Id];
                r.Stock -= linea.Cantidad;

                var maquinaLinea = string.IsNullOrWhiteSpace(linea.Maquina) ? maquinaGlobal : linea.Maquina.Trim();

                _context.RefaccionMovimientos.Add(new RefaccionMovimiento
                {
                    RefaccionId = r.Id,
                    Tipo = "SALIDA",
                    Cantidad = -Math.Abs(linea.Cantidad),
                    StockResultante = r.Stock,
                    Folio = folio,
                    Referencia = string.IsNullOrWhiteSpace(req.Referencia) ? "Ticket POS" : req.Referencia.Trim(),
                    MaquinaDestino = maquinaLinea,
                    Comentario = req.Comentario,
                    Usuario = login,
                    Fecha = DateTime.Now
                });
            }

            var referenciaPos = string.IsNullOrWhiteSpace(req.Referencia) ? "Ticket POS" : req.Referencia.Trim();
            var comentarioPos = ConstruirComentarioSap(
                req.Comentario,
                req.Lineas.Select(linea => string.IsNullOrWhiteSpace(linea.Maquina) ? maquinaGlobal : linea.Maquina));
            _context.RefaccionSapDocumentos.Add(new RefaccionSapDocumento
            {
                TipoMovimiento = "SALIDA",
                Folio = folio,
                Estado = "PENDIENTE",
                FechaCreacion = DateTime.Now,
                Usuario = login,
                Referencia = referenciaPos,
                Comentario = comentarioPos,
                CantidadLineas = req.Lineas.Count,
                JsonSap = _sapSalidas.CrearDocumentoJsonPorLinea(
                    folio,
                    DateTime.Today,
                    referenciaPos,
                    comentarioPos,
                    req.Lineas.Select(linea => (items[linea.Id], linea.Cantidad, linea.Sap ?? req.Sap)),
                    req.CuentaDepartamentoSap)
            });

            await _context.SaveChangesAsync();
            return Json(new
            {
                ok = true,
                mensaje = $"Salida registrada en Sigo y pendiente de envío a SAP. Folio: {folio}.",
                folio,
                sapPendiente = true
            });
        }

        // =========================================================
        //  REIMPRESIÓN DE TICKETS DE SALIDA
        //  Devuelve las últimas salidas agrupadas por folio, con el
        //  detalle necesario para regenerar el mismo ticket.
        // =========================================================
        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> SalidasPosRecientes()
        {
            try
            {
                var movimientos = await _context.RefaccionMovimientos
                    .AsNoTracking()
                    .Where(x => x.Tipo == "SALIDA" && x.Folio != null && x.Folio != "")
                    .OrderByDescending(x => x.Fecha)
                    .ThenByDescending(x => x.Id)
                    .Take(1000)
                    .ToListAsync();

                var refaccionIds = movimientos.Select(x => x.RefaccionId).Distinct().ToList();
                var refacciones = await _context.Refacciones
                    .AsNoTracking()
                    .Where(r => refaccionIds.Contains(r.Id))
                    .Select(r => new { r.Id, r.Sku, r.Descripcion })
                    .ToDictionaryAsync(r => r.Id);

                var skus = refacciones.Values.Select(r => r.Sku).Distinct().ToList();
                var unidades = await _context.ArticuloConsumiblesSap
                    .AsNoTracking()
                    .Where(a => skus.Contains(a.ProductoCodigo))
                    .ToDictionaryAsync(
                        a => a.ProductoCodigo,
                        a => a.UnidadMedidaInventario,
                        StringComparer.OrdinalIgnoreCase);

                var items = movimientos
                    .GroupBy(x => x.Folio)
                    .Select(g =>
                    {
                        var primera = g.First();
                        var lineas = g
                            .OrderBy(x => x.Id)
                            .Select(x =>
                            {
                                refacciones.TryGetValue(x.RefaccionId, out var r);
                                var sku = r?.Sku ?? "";
                                var unidad = (!string.IsNullOrWhiteSpace(sku) &&
                                              unidades.TryGetValue(sku, out var u) &&
                                              !string.IsNullOrWhiteSpace(u))
                                    ? u
                                    : "PZAS";
                                return new
                                {
                                    sku,
                                    desc = r?.Descripcion ?? "Artículo no disponible",
                                    unidad,
                                    cantidad = Math.Abs(x.Cantidad),
                                    maquina = x.MaquinaDestino ?? ""
                                };
                            })
                            .ToList();

                        return new
                        {
                            folio = g.Key,
                            fecha = g.Max(x => x.Fecha),
                            usuario = primera.Usuario ?? "",
                            referencia = primera.Referencia ?? "",
                            comentario = primera.Comentario ?? "",
                            cantidadLineas = lineas.Count,
                            totalPiezas = lineas.Sum(l => l.cantidad),
                            lineas
                        };
                    })
                    .OrderByDescending(x => x.fecha)
                    .Take(100)
                    .ToList();

                return Json(new { ok = true, items });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { ok = false, mensaje = ex.GetBaseException().Message });
            }
        }

        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> SalidasSapPendientes()
        {
            try
            {
                var items = await _context.RefaccionSapDocumentos
                    .AsNoTracking()
                    .Where(x => x.TipoMovimiento == "SALIDA" && x.Estado != "ENVIADO")
                    .OrderByDescending(x => x.FechaCreacion)
                    .Select(x => new
                    {
                        folio = x.Folio,
                        estado = x.Estado,
                        fecha = x.FechaCreacion,
                        usuario = x.Usuario,
                        referencia = x.Referencia,
                        cantidadLineas = x.CantidadLineas,
                        error = x.Error,
                        jsonSap = x.JsonSap
                    })
                    .ToListAsync();

                var descripciones = await ObtenerDescripcionesSalidaSapAsync(items
                    .SelectMany(x => ExtraerLineasSalidaSap(x.jsonSap))
                    .Select(x => x.TryGetValue("itemCode", out var sku) ? sku as string : null));
                var resultado = items.Select(x => new
                {
                    x.folio, x.estado, x.fecha, x.usuario, x.referencia, x.cantidadLineas, x.error,
                    articulos = AgregarDescripcionesSalidaSap(ExtraerLineasSalidaSap(x.jsonSap), descripciones)
                });
                return Json(new { ok = true, items = resultado, sap = _sapSalidas.ObtenerConfiguracion() });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { ok = false, mensaje = ex.GetBaseException().Message });
            }
        }

        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> ObtenerSalidaSapParaEditar(string folio)
        {
            folio = (folio ?? "").Trim();
            var salida = await _context.RefaccionSapDocumentos.AsNoTracking()
                .FirstOrDefaultAsync(x => x.TipoMovimiento == "SALIDA" && x.Folio == folio);
            if (salida == null) return Json(new { ok = false, mensaje = "No se encontró la salida." });
            if (salida.Estado is not ("PENDIENTE" or "ERROR") || salida.SapDocEntry.HasValue || salida.SapDocNum.HasValue)
                return Json(new { ok = false, mensaje = "Esta salida ya no se puede editar porque SAP ya la recibió o está en proceso." });

            var detalles = ExtraerLineasSalidaSap(salida.JsonSap);
            var skus = detalles.Select(x => x.TryGetValue("itemCode", out var c) ? c as string : null)
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            var articulos = await _context.Refacciones.AsNoTracking().Where(x => skus.Contains(x.Sku))
                .Select(x => new { x.Id, x.Sku, x.Descripcion, x.Stock, x.Activo }).ToListAsync();
            var movimientos = await _context.RefaccionMovimientos.AsNoTracking()
                .Where(x => x.Tipo == "SALIDA" && x.Folio == folio).ToListAsync();
            var porSku = movimientos.Join(articulos, m => m.RefaccionId, a => a.Id, (m, a) => new { m, a })
                .GroupBy(x => x.a.Sku, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().m, StringComparer.OrdinalIgnoreCase);
            var resultado = detalles.Select(d =>
            {
                var sku = d.TryGetValue("itemCode", out var c) ? c as string : "";
                var articulo = articulos.FirstOrDefault(x => string.Equals(x.Sku, sku, StringComparison.OrdinalIgnoreCase));
                porSku.TryGetValue(sku ?? "", out var movimiento);
                return new
                {
                    id = articulo?.Id ?? 0, sku, descripcion = articulo?.Descripcion ?? "Artículo no disponible",
                    cantidad = Convert.ToInt32(d.GetValueOrDefault("quantity") ?? 0),
                    stock = articulo?.Stock ?? 0, maquina = movimiento?.MaquinaDestino ?? "",
                    comentario = movimiento?.Comentario, activo = articulo?.Activo ?? false,
                    sap = new
                    {
                        WarehouseCode = d.GetValueOrDefault("warehouseCode"), AccountCode = d.GetValueOrDefault("accountCode"),
                        CostingCode = d.GetValueOrDefault("planta"), CostingCode2 = d.GetValueOrDefault("unidadNegocio"),
                        CostingCode3 = d.GetValueOrDefault("departamento"), CostingCode4 = d.GetValueOrDefault("area"),
                        CostingCode5 = d.GetValueOrDefault("empleado")
                    }
                };
            }).ToList();
            int? departamentoSap = null;
            try
            {
                using var docSap = System.Text.Json.JsonDocument.Parse(salida.JsonSap);
                if (docSap.RootElement.TryGetProperty("Department", out var department) && department.TryGetInt32(out var codigo))
                    departamentoSap = codigo;
            }
            catch { }
            return Json(new { ok = true, salida = new { folio, referencia = salida.Referencia, comentario = movimientos.FirstOrDefault()?.Comentario, cuentaDepartamentoSap = departamentoSap?.ToString(), lineas = resultado } });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> EditarSalidaSap([FromBody] RefaccionSapEditarSalidaRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Folio))
                return Json(new { ok = false, mensaje = "Folio de salida inválido." });
            var resultado = await _sapSalidas.EditarAsync(req, UsuarioActual());
            return Json(new { ok = resultado.Ok, mensaje = resultado.Mensaje });
        }

        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> SalidasSapEnviadas()
        {
            var salidas = await _context.RefaccionSapDocumentos
                .AsNoTracking()
                .Where(x => x.TipoMovimiento == "SALIDA" && x.Estado == "ENVIADO")
                .OrderByDescending(x => x.FechaEnvio ?? x.FechaCreacion)
                .Take(30)
                .Select(x => new
                {
                    x.Folio,
                    x.SapDocNum,
                    x.FechaEnvio,
                    x.FechaCreacion,
                    x.Usuario,
                    x.Referencia,
                    x.CantidadLineas,
                    x.JsonSap
                })
                .ToListAsync();

            var items = salidas.Select(x => new
            {
                folio = x.Folio,
                documentoSap = x.SapDocNum,
                fecha = x.FechaEnvio ?? x.FechaCreacion,
                usuario = x.Usuario,
                referencia = x.Referencia,
                cantidadLineas = x.CantidadLineas,
                articulos = ExtraerLineasSalidaSap(x.JsonSap)
            });

            var descripciones = await ObtenerDescripcionesSalidaSapAsync(items.SelectMany(x => x.articulos)
                .Select(x => x.TryGetValue("itemCode", out var sku) ? sku as string : null));
            var resultado = items.Select(x => new
            {
                x.folio, x.documentoSap, x.fecha, x.usuario, x.referencia, x.cantidadLineas,
                articulos = AgregarDescripcionesSalidaSap(x.articulos, descripciones)
            });

            return Json(new { ok = true, items = resultado });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> EnviarSalidaSap([FromBody] RefaccionSapEnviarRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Folio))
                return Json(new { ok = false, mensaje = "Folio de salida inválido." });

            var resultado = await _sapSalidas.EnviarAsync(req.Folio.Trim());
            return Json(new
            {
                ok = resultado.Ok,
                yaEnviada = resultado.YaEnviada,
                mensaje = resultado.Mensaje,
                docEntry = resultado.DocEntry,
                docNum = resultado.DocNum
            });
        }

        // =========================================================
        //  CATÁLOGOS: CATEGORÍAS / UBICACIONES / MÁQUINAS
        // =========================================================
        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> GuardarCategoria([FromBody] CatalogoGuardarRequest req)
        {
            var nombre = (req?.Nombre ?? "").Trim();
            if (string.IsNullOrWhiteSpace(nombre))
                return Json(new { ok = false, mensaje = "Escribe un nombre." });

            var existe = await _context.RefaccionCategorias
                .AnyAsync(c => c.Nombre == nombre && c.Id != req.Id);
            if (existe)
                return Json(new { ok = false, mensaje = "Ya existe una categoría con ese nombre." });

            if (req.Id > 0)
            {
                var c = await _context.RefaccionCategorias.FirstOrDefaultAsync(x => x.Id == req.Id);
                if (c == null)
                    return Json(new { ok = false, mensaje = "Categoría no encontrada." });
                c.Nombre = nombre;
            }
            else
            {
                _context.RefaccionCategorias.Add(new RefaccionCategoria
                {
                    Nombre = nombre,
                    Activo = true,
                    FechaCreacion = DateTime.Now,
                    UsuarioCreacion = UsuarioActual()
                });
            }

            await _context.SaveChangesAsync();
            return Json(new { ok = true, mensaje = "Categoría guardada." });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> EliminarCategoria([FromBody] CatalogoEliminarRequest req)
        {
            var c = await _context.RefaccionCategorias.FirstOrDefaultAsync(x => x.Id == req.Id);
            if (c == null)
                return Json(new { ok = false, mensaje = "Categoría no encontrada." });

            var uso = await _context.Refacciones.CountAsync(r => r.Activo && r.CategoriaId == c.Id);
            if (uso > 0)
                return Json(new { ok = false, mensaje = $"No se puede eliminar: está en uso en {uso} refacción(es)." });

            c.Activo = false;
            await _context.SaveChangesAsync();
            return Json(new { ok = true, mensaje = "Categoría eliminada." });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> GuardarUbicacion([FromBody] CatalogoGuardarRequest req)
        {
            var nombre = (req?.Nombre ?? "").Trim();
            if (string.IsNullOrWhiteSpace(nombre))
                return Json(new { ok = false, mensaje = "Escribe un nombre." });

            var existe = await _context.RefaccionUbicaciones
                .AnyAsync(u => u.Nombre == nombre && u.Id != req.Id);
            if (existe)
                return Json(new { ok = false, mensaje = "Ya existe una ubicación con ese nombre." });

            if (req.Id > 0)
            {
                var u = await _context.RefaccionUbicaciones.FirstOrDefaultAsync(x => x.Id == req.Id);
                if (u == null)
                    return Json(new { ok = false, mensaje = "Ubicación no encontrada." });
                u.Nombre = nombre;
            }
            else
            {
                _context.RefaccionUbicaciones.Add(new RefaccionUbicacion
                {
                    Nombre = nombre,
                    Activo = true,
                    FechaCreacion = DateTime.Now,
                    UsuarioCreacion = UsuarioActual()
                });
            }

            await _context.SaveChangesAsync();
            return Json(new { ok = true, mensaje = "Ubicación guardada." });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> EliminarUbicacion([FromBody] CatalogoEliminarRequest req)
        {
            var u = await _context.RefaccionUbicaciones.FirstOrDefaultAsync(x => x.Id == req.Id);
            if (u == null)
                return Json(new { ok = false, mensaje = "Ubicación no encontrada." });

            var uso = await _context.Refacciones.CountAsync(r => r.Activo && r.UbicacionId == u.Id);
            if (uso > 0)
                return Json(new { ok = false, mensaje = $"No se puede eliminar: está en uso en {uso} refacción(es)." });

            u.Activo = false;
            await _context.SaveChangesAsync();
            return Json(new { ok = true, mensaje = "Ubicación eliminada." });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> GuardarMaquina([FromBody] CatalogoGuardarRequest req)
        {
            var nombre = (req?.Nombre ?? "").Trim();
            if (string.IsNullOrWhiteSpace(nombre))
                return Json(new { ok = false, mensaje = "Escribe un nombre." });

            var existe = await _context.RefaccionMaquinas
                .AnyAsync(m => m.Nombre == nombre && m.Id != req.Id);
            if (existe)
                return Json(new { ok = false, mensaje = "Ya existe una máquina con ese nombre." });

            if (req.Id > 0)
            {
                var m = await _context.RefaccionMaquinas.FirstOrDefaultAsync(x => x.Id == req.Id);
                if (m == null)
                    return Json(new { ok = false, mensaje = "Máquina no encontrada." });
                m.Nombre = nombre;
            }
            else
            {
                _context.RefaccionMaquinas.Add(new RefaccionMaquina
                {
                    Nombre = nombre,
                    Activo = true,
                    FechaCreacion = DateTime.Now,
                    UsuarioCreacion = UsuarioActual()
                });
            }

            await _context.SaveChangesAsync();
            return Json(new { ok = true, mensaje = "Máquina guardada." });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> EliminarMaquina([FromBody] CatalogoEliminarRequest req)
        {
            var m = await _context.RefaccionMaquinas.FirstOrDefaultAsync(x => x.Id == req.Id);
            if (m == null)
                return Json(new { ok = false, mensaje = "Máquina no encontrada." });

            // Se puede eliminar aunque tenga movimientos históricos; el texto ya quedó registrado.
            m.Activo = false;
            await _context.SaveChangesAsync();
            return Json(new { ok = true, mensaje = "Máquina eliminada." });
        }

        // =========================================================
        //  SINCRONIZACIÓN CON SAP (refacciones / consumibles)
        //  Upsert por Sku: inserta nuevas, actualiza Descripcion y Costo.
        //  Nunca borra ni modifica Stock/Min/Max/Categoria/Ubicacion.
        // =========================================================

        // Compara descripciones ignorando caracteres que una columna varchar no puede
        // representar (Ω, ⌀, etc.): si al normalizarlos quedan iguales, no hay cambio real.
        private static bool DescripcionCambio(string? local, string? sap)
        {
            static string Normalizar(string? s)
            {
                if (string.IsNullOrEmpty(s)) return "";
                var sb = new System.Text.StringBuilder(s.Length);
                foreach (var ch in s)
                {
                    switch (ch)
                    {
                        case 'Ω': sb.Append('O'); break;  // ohm
                        case '⌀': sb.Append("?"); break;   // diámetro (literal de la columna varchar)
                        default:
                            // Cualquier carácter fuera de Latin-1 se trata como '?', que es
                            // lo que hace SQL Server al guardar en varchar.
                            sb.Append(ch <= 0xFF ? ch : '?');
                            break;
                    }
                }
                return sb.ToString().Trim();
            }

            return !string.Equals(Normalizar(local), Normalizar(sap), StringComparison.Ordinal);
        }

        // Devuelve una fila por artículo y planta. El stock de cada fila es la suma
        // de los almacenes de esa planta (TIF = MAN001 + MAN003, P1 = MAN002).
        private async Task<List<CatalogoSkuSapViewmodel>> ObtenerConsumiblesLocalesAsync()
        {
            var consumibles = await _context.ArticuloConsumiblesSap
                .AsNoTracking()
                .Where(x => x.Activo && (x.ItemsGroupCode == GrupoRefacciones ||
                    x.ProductoCodigo.Trim().ToUpper().StartsWith("TA") ||
                    x.ProductoCodigo.Trim().ToUpper().StartsWith("MAN")))
                .ToListAsync();

            var almacenes = await _context.ArticuloConsumiblesSapAlmacen
                .AsNoTracking()
                .ToListAsync();

            var almacenesPorSku = almacenes
                .GroupBy(a => (a.ProductoCodigo ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var resultado = new List<CatalogoSkuSapViewmodel>();

            foreach (var x in consumibles)
            {
                var codigo = (x.ProductoCodigo ?? "").Trim();
                if (string.IsNullOrWhiteSpace(codigo))
                    continue;

                var listaAlmacenes = almacenesPorSku.TryGetValue(codigo, out var alms)
                    ? alms
                    : new List<ArticuloConsumiblesSapAlmacen>();

                var porPlanta = listaAlmacenes
                    .Select(a => new
                    {
                        Almacen = a,
                        Planta = RefaccionPlantaHelper.PlantaDeAlmacen(a.WarehouseCode)
                    })
                    .Where(z => !string.IsNullOrWhiteSpace(z.Planta))
                    .GroupBy(z => z.Planta!)
                    .ToList();

                // Sin almacén reconocido: se conserva una fila sin planta para no
                // perder el artículo (solo se verá en la vista consolidada "Todas").
                if (porPlanta.Count == 0)
                {
                    resultado.Add(MapearConsumible(x, null, listaAlmacenes, x.Stock, x.Disponible));
                    continue;
                }

                foreach (var grupo in porPlanta)
                {
                    var stock = grupo.Sum(z => z.Almacen.Stock ?? 0m);
                    var disponible = grupo.Any(z => z.Almacen.Disponible.HasValue)
                        ? grupo.Sum(z => z.Almacen.Disponible ?? 0m)
                        : (decimal?)null;

                    resultado.Add(MapearConsumible(
                        x,
                        grupo.Key,
                        grupo.Select(z => z.Almacen).ToList(),
                        stock,
                        disponible));
                }
            }

            return resultado;
        }

        private static CatalogoSkuSapViewmodel MapearConsumible(
            ArticuloConsumiblesSap x,
            string? planta,
            List<ArticuloConsumiblesSapAlmacen> almacenes,
            decimal? stock,
            decimal? disponible)
        {
            return new CatalogoSkuSapViewmodel
            {
                ItemCode = x.ProductoCodigo,
                ItemName = x.ProductoNombre,
                InventoryUOM = x.UnidadMedidaInventario,
                U_MASTER = x.U_MASTER,
                U_TipoporSKU = x.U_TipoporSKU,
                U_KilosCaja = x.U_KilosCaja,
                U_Clas_Prod = x.U_Clas_Prod,
                U_PRESENT = x.U_PRESENT,
                U_PorcInye = x.U_PorcInye,
                ItemsGroupCode = x.ItemsGroupCode,
                AvgPrice = x.Costo,
                QuantityOnStock = stock,
                QuantityAvailable = disponible,
                Planta = planta,
                Almacenes = almacenes
                    .Select(a => new AlmacenSapViewmodel
                    {
                        WarehouseCode = a.WarehouseCode,
                        InStock = a.Stock,
                        Committed = a.Comprometido,
                        Ordered = a.Pedido,
                        Available = a.Disponible
                    })
                    .ToList()
            };
        }

        // Clave case-insensitive para identificar una refacción por SKU + planta.
        private static string ClaveSkuPlanta(string? sku, string? planta) =>
            ((sku ?? "").Trim().ToUpperInvariant()) + "|" +
            ((planta ?? "").Trim().ToUpperInvariant());

        // Orden de plantas para la adopción inicial: TIF primero, luego P1.
        private static int OrdenPlanta(string? planta) => RefaccionPlantaHelper.NormalizarPlanta(planta) switch
        {
            "TIF" => 0,
            "P1" => 1,
            _ => 2
        };

        // GET: vista previa de consumibles locales. No escribe en la BD.
        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> PreviaSap()
        {
            try
            {
                var itemsSap = await ObtenerConsumiblesLocalesAsync();

                var limpios = itemsSap
                    .Where(x => !string.IsNullOrWhiteSpace(x.ItemCode))
                    .GroupBy(x => ClaveSkuPlanta(x.ItemCode, x.Planta))
                    .Select(g => g.Last())
                    .OrderBy(x => (x.ItemCode ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => OrdenPlanta(x.Planta))
                    .ToList();

                // Refacciones que YA existen localmente, indexadas por Sku|Planta.
                var locales = await _context.Refacciones
                    .AsNoTracking()
                    .ToListAsync();
                var dicLocales = locales
                    .GroupBy(r => ClaveSkuPlanta(r.Sku, r.Planta))
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

                // Filas heredadas (Planta = NULL): cada una se adopta una sola vez,
                // para la primera planta que corresponda al SKU.
                var sinPlanta = locales
                    .Where(r => string.IsNullOrWhiteSpace(r.Planta))
                    .GroupBy(r => (r.Sku ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => new Queue<Refaccion>(g.OrderBy(x => x.Id)),
                        StringComparer.OrdinalIgnoreCase);

                // Mismas reglas que SincronizarSap: solo importa cambios reales.
                static bool DecCambio(decimal a, decimal b) =>
                    Math.Round(a, 2, MidpointRounding.AwayFromZero) !=
                    Math.Round(b, 2, MidpointRounding.AwayFromZero);

                var nuevas = new List<object>();
                var actualizar = new List<object>();
                int adoptadas = 0;

                foreach (var item in limpios)
                {
                    var sku = item.ItemCode!.Trim();
                    var planta = RefaccionPlantaHelper.NormalizarPlanta(item.Planta);
                    var desc = (item.ItemName ?? "").Trim();
                    var costo = item.AvgPrice;

                    var almacenes = item.Almacenes
                        .Select(a => new
                        {
                            codigo = a.WarehouseCode,
                            stock = a.InStock,
                            disponible = a.Available
                        })
                        .ToList();

                    Refaccion? local = null;
                    bool adoptar = false;
                    var key = ClaveSkuPlanta(sku, planta);

                    if (!dicLocales.TryGetValue(key, out local))
                    {
                        // Sin fila exacta: intentar adoptar una fila heredada.
                        if (planta != null &&
                            sinPlanta.TryGetValue(sku, out var cola) &&
                            cola.Count > 0)
                        {
                            local = cola.Dequeue();
                            adoptar = true;
                            adoptadas++;
                        }
                    }

                    if (local == null)
                    {
                        nuevas.Add(new
                        {
                            sku,
                            nombre = item.ItemName,
                            unidadMedidaInventario = item.InventoryUOM,
                            grupo = item.ItemsGroupCode,
                            costo,
                            stock = item.QuantityOnStock,
                            disponible = item.QuantityAvailable,
                            planta,
                            almacenes,
                            accion = "Nuevo",
                            cambios = new List<object>()
                        });
                        continue;
                    }

                    var cambios = new List<object>();

                    if (adoptar)
                        cambios.Add(new { campo = "Planta", antes = "Sin planta", despues = planta ?? "Sin planta" });

                    if (desc.Length > 0 && DescripcionCambio(local.Descripcion, desc))
                        cambios.Add(new { campo = "Descripción", antes = local.Descripcion, despues = desc });

                    if (costo.HasValue && DecCambio(local.Costo, costo.Value))
                        cambios.Add(new { campo = "Costo", antes = local.Costo.ToString("0.##"), despues = costo.Value.ToString("0.##") });

                    if (adoptar)
                    {
                        var stockPlanta = item.QuantityOnStock ?? 0m;
                        if (DecCambio(local.Stock, stockPlanta))
                            cambios.Add(new { campo = "Stock", antes = local.Stock.ToString("0.##"), despues = stockPlanta.ToString("0.##") });
                    }

                    if (cambios.Count > 0 || adoptar)
                    {
                        actualizar.Add(new
                        {
                            sku,
                            nombre = item.ItemName,
                            unidadMedidaInventario = item.InventoryUOM,
                            grupo = item.ItemsGroupCode,
                            costo,
                            stock = item.QuantityOnStock,
                            disponible = item.QuantityAvailable,
                            planta,
                            almacenes,
                            accion = adoptar ? "Adoptar" : "Actualizar",
                            cambios
                        });
                    }
                }

                var pendientes = nuevas.Concat(actualizar).ToList();

                return Json(new
                {
                    ok = true,
                    total = limpios.Count,
                    nuevos = nuevas.Count,
                    actualizados = actualizar.Count,
                    adoptadas,
                    yaExistentes = limpios.Count - nuevas.Count,
                    nuevas = nuevas.Count,
                    items = pendientes
                });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = MensajeErrorSap(ex) });
            }
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> SincronizarSap()
        {
            try
            {
                var itemsSap = await ObtenerConsumiblesLocalesAsync();

                // Deduplicar por Sku|Planta (case-insensitive) y ordenar para que la
                // primera planta (TIF) sea la que adopte las filas heredadas.
                itemsSap = itemsSap
                    .Where(x => !string.IsNullOrWhiteSpace(x.ItemCode))
                    .GroupBy(x => ClaveSkuPlanta(x.ItemCode, x.Planta))
                    .Select(g => g.Last())
                    .OrderBy(x => (x.ItemCode ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => OrdenPlanta(x.Planta))
                    .ToList();

                var login = UsuarioActual();

                var locales = await _context.Refacciones.ToListAsync();
                var dicLocales = locales
                    .GroupBy(r => ClaveSkuPlanta(r.Sku, r.Planta))
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

                var sinPlanta = locales
                    .Where(r => string.IsNullOrWhiteSpace(r.Planta))
                    .GroupBy(r => (r.Sku ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => new Queue<Refaccion>(g.OrderBy(x => x.Id)),
                        StringComparer.OrdinalIgnoreCase);

                int insertadas = 0;
                int actualizadas = 0;
                int adoptadas = 0;
                int sinCambio = 0;

                foreach (var item in itemsSap)
                {
                    var sku = item.ItemCode!.Trim();
                    var planta = RefaccionPlantaHelper.NormalizarPlanta(item.Planta);
                    var desc = (item.ItemName ?? "").Trim();
                    var costo = item.AvgPrice;   // puede ser null si SAP no lo trae
                    var stockInicial = (int)Math.Round(item.QuantityOnStock ?? 0m, MidpointRounding.ToZero);
                    var key = ClaveSkuPlanta(sku, planta);

                    Refaccion? existente = null;
                    bool adoptar = false;

                    if (!dicLocales.TryGetValue(key, out existente) &&
                        planta != null &&
                        sinPlanta.TryGetValue(sku, out var cola) &&
                        cola.Count > 0)
                    {
                        // Primera planta del SKU: adopta la fila heredada y ajusta su stock.
                        existente = cola.Dequeue();
                        adoptar = true;
                    }

                    if (existente == null)
                    {
                        var nueva = new Refaccion
                        {
                            Sku = sku,
                            Descripcion = desc,
                            Planta = planta,
                            Stock = stockInicial,
                            StockMinimo = 0,
                            StockMaximo = 0,
                            Costo = costo ?? 0m,
                            Activo = true,
                            FechaCreacion = DateTime.Now,
                            UsuarioCreacion = login
                        };
                        _context.Refacciones.Add(nueva);
                        dicLocales[key] = nueva;
                        insertadas++;
                        continue;
                    }

                    // Sólo se sobrescribe la descripción si SAP trae texto realmente distinto
                    // (ignora diferencias que la columna varchar no puede representar, ej. Ω, ⌀).
                    var descCambio = desc.Length > 0
                        && DescripcionCambio(existente.Descripcion, desc);

                    // Sólo se sobrescribe el costo si SAP trae un valor distinto (a 2 decimales)
                    var costoCambio = costo.HasValue &&
                        Math.Round(existente.Costo, 2, MidpointRounding.AwayFromZero) !=
                        Math.Round(costo.Value, 2, MidpointRounding.AwayFromZero);

                    if (adoptar)
                    {
                        // Adopción inicial de la planta: aquí SÍ se ajusta el stock
                        // al de la planta; en las siguientes corridas no se toca.
                        existente.Planta = planta;
                        existente.Stock = stockInicial;
                        adoptadas++;
                    }

                    if (descCambio) existente.Descripcion = desc;
                    if (costoCambio) existente.Costo = costo!.Value;

                    if (adoptar || descCambio || costoCambio)
                    {
                        existente.FechaModificacion = DateTime.Now;
                        existente.UsuarioModificacion = login;
                        actualizadas++;
                        if (adoptar)
                            dicLocales[key] = existente;
                    }
                    else
                    {
                        sinCambio++;
                    }
                }

                await _context.SaveChangesAsync();

                return Json(new
                {
                    ok = true,
                    mensaje = $"Sincronización completa. {insertadas} nuevas, {actualizadas} actualizadas ({adoptadas} adoptadas), {sinCambio} sin cambios.",
                    total = itemsSap.Count,
                    insertadas,
                    actualizadas,
                    adoptadas,
                    sinCambio
                });
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, mensaje = MensajeErrorSap(ex) });
            }
        }

        // =========================================================
        //  MENSAJE DE ERROR AMIGABLE PARA FALLAS DE SAP
        // =========================================================
        private static string MensajeErrorSap(Exception ex)
        {
            var msg = ex.GetBaseException().Message;

            if (msg.Contains("Invalid login credential", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("\"code\":206", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("\"code\": 206", StringComparison.OrdinalIgnoreCase))
            {
                return "SAP rechazó las credenciales o la cuenta está bloqueada temporalmente "
                     + "por intentos de acceso. Espera unos minutos e inténtalo de nuevo. "
                     + "Detalle: " + msg;
            }

            if (msg.Contains("No se pudo asignar", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            {
                return "No hay conexión con SAP Service Layer. Verifica la VPN y que el servidor "
                     + "172.120.80.3:50000 esté alcanzable. Detalle: " + msg;
            }

            return "Error al sincronizar con SAP: " + msg;
        }

        // =========================================================
        //  FIN BLOQUE SAP
        // =========================================================

        // =========================================================
        //  FOTO DE LA REFACCIÓN
        // =========================================================
        private static readonly string[] FotoExtensionesValidas = { ".jpg", ".jpeg", ".png", ".webp", ".gif" };

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        [RequestSizeLimit(20_000_000)]
        public async Task<IActionResult> SubirFoto(IFormFile? archivo, int id)
        {
            if (id <= 0)
                return Json(new { ok = false, mensaje = "Refacción inválida." });

            var r = await _context.Refacciones.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null)
                return Json(new { ok = false, mensaje = "Refacción no encontrada." });

            if (archivo == null || archivo.Length == 0)
                return Json(new { ok = false, mensaje = "Selecciona una imagen." });

            var extension = (Path.GetExtension(archivo.FileName) ?? "").ToLowerInvariant();
            if (!FotoExtensionesValidas.Contains(extension))
                return Json(new { ok = false, mensaje = "Formato no permitido. Usa JPG, PNG, WEBP o GIF." });

            var carpeta = Path.Combine(_env.WebRootPath, "uploads", "refacciones");
            Directory.CreateDirectory(carpeta);

            var nombreArchivo = $"ref_{id}_{DateTime.Now:yyyyMMddHHmmss}_{Guid.NewGuid():N}{extension}";
            var rutaFisica = Path.Combine(carpeta, nombreArchivo);

            await using (var stream = new FileStream(rutaFisica, FileMode.Create))
            {
                await archivo.CopyToAsync(stream);
            }

            // Eliminar la foto anterior si existía
            EliminarArchivoFoto(r.FotoUrl);

            r.FotoUrl = $"/uploads/refacciones/{nombreArchivo}";
            r.FechaModificacion = DateTime.Now;
            r.UsuarioModificacion = UsuarioActual();
            await _context.SaveChangesAsync();

            return Json(new { ok = true, mensaje = "Foto guardada.", foto = r.FotoUrl });
        }

        [HttpPost]
        [RevisarPermiso(ClavePermisos, "ESCRIBIR")]
        public async Task<IActionResult> EliminarFoto([FromBody] CatalogoEliminarRequest req)
        {
            var r = await _context.Refacciones.FirstOrDefaultAsync(x => x.Id == req.Id);
            if (r == null)
                return Json(new { ok = false, mensaje = "Refacción no encontrada." });

            EliminarArchivoFoto(r.FotoUrl);

            r.FotoUrl = null;
            r.FechaModificacion = DateTime.Now;
            r.UsuarioModificacion = UsuarioActual();
            await _context.SaveChangesAsync();

            return Json(new { ok = true, mensaje = "Foto eliminada." });
        }

        private void EliminarArchivoFoto(string? fotoUrl)
        {
            if (string.IsNullOrWhiteSpace(fotoUrl))
                return;

            try
            {
                var relativa = fotoUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                var ruta = Path.Combine(_env.WebRootPath, relativa);
                if (System.IO.File.Exists(ruta))
                    System.IO.File.Delete(ruta);
            }
            catch
            {
                // Si no se puede borrar el archivo, no bloqueamos la operación.
            }
        }

        // =========================================================
        //  ETIQUETAS QR
        // =========================================================
        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public IActionResult GenerarQR(string sku)
        {
            if (string.IsNullOrWhiteSpace(sku))
                return BadRequest();

            // El contenido del QR debe ser únicamente el SKU para que las pistolas
            // lo entreguen directamente, sin requerir interpretar un prefijo.
            var texto = sku.Trim();

            using var qrGenerator = new QRCodeGenerator();
            using var qrCodeData = qrGenerator.CreateQrCode(texto, QRCodeGenerator.ECCLevel.Q);
            using var qrCode = new PngByteQRCode(qrCodeData);
            return File(qrCode.GetGraphic(10), "image/png");
        }

        [HttpGet]
        [RevisarPermiso(ClavePermisos, "LEER")]
        public async Task<IActionResult> Etiquetas(string? sku = null)
        {
            var q = _context.Refacciones.Where(r => r.Activo);

            if (!string.IsNullOrWhiteSpace(sku))
            {
                var s = sku.Trim();
                q = q.Where(r => r.Sku == s);
            }

            var items = await q.OrderBy(r => r.Descripcion).ToListAsync();
            return View("~/Views/Operaciones/RefaccionesEtiquetas.cshtml", items);
        }

        // =========================================================
        //  HELPERS
        // =========================================================
        private static string? ConstruirComentarioSap(string? comentario, IEnumerable<string?> maquinas)
        {
            var partes = new List<string>();
            if (!string.IsNullOrWhiteSpace(comentario))
                partes.Add(comentario.Trim());

            var equipos = maquinas
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (equipos.Count > 0)
                partes.Add("Equipo(s) destino: " + string.Join(", ", equipos));

            var texto = string.Join(" | ", partes);
            if (texto.Length == 0) return null;
            return texto.Length <= 254 ? texto : texto[..254];
        }

        private string UsuarioActual() => (User?.Identity?.Name ?? "").Trim();


        private static List<Dictionary<string, object?>> ExtraerLineasSalidaSap(string? json)
        {
            var resultado = new List<Dictionary<string, object?>>();
            if (string.IsNullOrWhiteSpace(json)) return resultado;

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("DocumentLines", out var lineas) ||
                    lineas.ValueKind != JsonValueKind.Array)
                    return resultado;

                foreach (var linea in lineas.EnumerateArray())
                {
                    var resumen = new Dictionary<string, object?>
                    {
                        ["itemCode"] = LeerTextoJson(linea, "ItemCode"),
                        ["quantity"] = LeerDecimalJson(linea, "Quantity"),
                        ["warehouseCode"] = LeerTextoJson(linea, "WarehouseCode"),
                        ["accountCode"] = LeerTextoJson(linea, "AccountCode"),
                        ["planta"] = LeerTextoJson(linea, "CostingCode"),
                        ["unidadNegocio"] = LeerTextoJson(linea, "CostingCode2"),
                        ["departamento"] = LeerTextoJson(linea, "CostingCode3"),
                        ["area"] = LeerTextoJson(linea, "CostingCode4"),
                        ["empleado"] = LeerTextoJson(linea, "CostingCode5")
                    };
                    resultado.Add(resumen);
                }
            }
            catch (JsonException)
            {
                // Mantiene visible la salida enviada aunque el detalle histórico no pueda interpretarse.
            }

            return resultado;
        }

        private async Task<Dictionary<string, string>> ObtenerDescripcionesSalidaSapAsync(IEnumerable<string?> skus)
        {
            var codigos = skus.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (codigos.Count == 0) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var filas = await _context.Refacciones.AsNoTracking()
                .Where(x => codigos.Contains(x.Sku))
                .Select(x => new { x.Sku, x.Descripcion })
                .ToListAsync();

            return filas
                .Where(x => !string.IsNullOrWhiteSpace(x.Sku))
                .GroupBy(x => x.Sku.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(x => x.Descripcion).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "",
                    StringComparer.OrdinalIgnoreCase);
        }

        private static List<Dictionary<string, object?>> AgregarDescripcionesSalidaSap(
            List<Dictionary<string, object?>> articulos,
            IReadOnlyDictionary<string, string> descripciones)
        {
            foreach (var articulo in articulos)
            {
                var sku = articulo.TryGetValue("itemCode", out var valor) ? valor as string : null;
                articulo["descripcion"] = !string.IsNullOrWhiteSpace(sku) && descripciones.TryGetValue(sku, out var descripcion)
                    ? descripcion
                    : "";
            }
            return articulos;
        }

        private static string? LeerTextoJson(JsonElement elemento, string propiedad) =>
            elemento.TryGetProperty(propiedad, out var valor) && valor.ValueKind == JsonValueKind.String
                ? valor.GetString()
                : null;

        private static decimal? LeerDecimalJson(JsonElement elemento, string propiedad) =>
            elemento.TryGetProperty(propiedad, out var valor) && valor.ValueKind == JsonValueKind.Number && valor.TryGetDecimal(out var numero)
                ? numero
                : null;

        // Clave en AppSettings para la vista preferida de cada usuario
        private string ClaveVista() => "RefVista:" + UsuarioActual();

        private async Task<string> ObtenerVistaAsync()
        {
            var key = ClaveVista();
            var row = await _context.AppSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == key);

            return (row != null && row.Value == "table") ? "table" : "grid";
        }

        private async Task GuardarVistaAsync(string modo)
        {
            var key = ClaveVista();
            var row = await _context.AppSettings.FirstOrDefaultAsync(x => x.Key == key);

            if (row == null)
            {
                row = new AppSetting { Key = key };
                _context.AppSettings.Add(row);
            }

            row.Value = modo;
            row.UpdatedBy = UsuarioActual();
            row.UpdatedAtUtc = DateTime.UtcNow;

            await _context.SaveChangesAsync();
        }

        private async Task<int?> ResolverCategoriaAsync(string? nombre, string login)
        {
            nombre = (nombre ?? "").Trim();
            if (string.IsNullOrWhiteSpace(nombre))
                return null;

            var cat = await _context.RefaccionCategorias
                .FirstOrDefaultAsync(c => c.Nombre == nombre);

            if (cat != null)
                return cat.Id;

            var nueva = new RefaccionCategoria
            {
                Nombre = nombre,
                Activo = true,
                FechaCreacion = DateTime.Now,
                UsuarioCreacion = login
            };
            _context.RefaccionCategorias.Add(nueva);
            await _context.SaveChangesAsync();
            return nueva.Id;
        }

        private async Task<int?> ResolverUbicacionAsync(string? nombre, string login)
        {
            nombre = (nombre ?? "").Trim();
            if (string.IsNullOrWhiteSpace(nombre))
                return null;

            var ubi = await _context.RefaccionUbicaciones
                .FirstOrDefaultAsync(u => u.Nombre == nombre);

            if (ubi != null)
                return ubi.Id;

            var nueva = new RefaccionUbicacion
            {
                Nombre = nombre,
                Activo = true,
                FechaCreacion = DateTime.Now,
                UsuarioCreacion = login
            };
            _context.RefaccionUbicaciones.Add(nueva);
            await _context.SaveChangesAsync();
            return nueva.Id;
        }

        private async Task<(string Nombre, string Login)> ObtenerUsuarioSesionAsync()
        {
            var login = (User?.Identity?.Name ?? "").Trim();

            if (string.IsNullOrEmpty(login))
                return ("Invitado", "");

            var usuario = await _dbUsuarios.Usuarios
                .Where(u => u.Usuario == login)
                .Select(u => new { u.Nombre, u.Activo })
                .FirstOrDefaultAsync();

            if (usuario == null || !usuario.Activo)
                return (login, login);

            var nombre = (usuario.Nombre ?? "").Trim();
            return (string.IsNullOrEmpty(nombre) ? login : nombre, login);
        }
    }
}
