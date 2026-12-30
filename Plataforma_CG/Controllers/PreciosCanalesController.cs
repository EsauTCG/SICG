using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using Plataforma_CG.Filters;
using Plataforma_CG.Models;
using System.Globalization;

namespace Plataforma_CG.Controllers
{
    [Route("PreciosCanales")]
    public class PreciosCanalesController : Controller
    {
        private const string ClaveModulo = "PRECIOS_CANALES";

        private readonly AppDbContext _context;
        private readonly AppDbContextUsuarios _permisosContext;
        private readonly ILogger<PreciosCanalesController> _logger;

        public PreciosCanalesController(
            AppDbContext context,
            AppDbContextUsuarios permisosContext,
            ILogger<PreciosCanalesController> logger)
        {
            _context = context;
            _permisosContext = permisosContext;
            _logger = logger;
        }

        // Vista preliminar del desglose de pago por lote.
        [HttpGet("DesglosePagoCanales", Name = "PreciosCanalesDesglosePago")]
        [RevisarPermiso(ClaveModulo, "LEER")]
        public IActionResult DesglosePagoCanales()
        {
            return View("~/Views/Comercial/DesglosePagoCanales.cshtml");
        }

        [HttpGet("")]
        [HttpGet("Index")]
        [HttpGet("/Comercial/PreciosCanales")]
        [RevisarPermiso(ClaveModulo, "LEER")]
        public async Task<IActionResult> Index()
        {
            var permisos = await PermisosHelper.ObtenerPermisoEfectivoAsync(
                _permisosContext,
                User?.Identity?.Name ?? string.Empty,
                ClaveModulo);

            ViewBag.PuedeEscribir = permisos.PuedeEscribir;
            ViewBag.PuedeEliminar = permisos.PuedeEliminar;

            return View("~/Views/Comercial/PreciosCanales.cshtml");
        }

        [HttpGet("Catalogos")]
        [RevisarPermiso(ClaveModulo, "LEER")]
        public async Task<IActionResult> Catalogos(CancellationToken cancellationToken)
        {
            try
            {
                var proveedores = await _context.ProveedorSap
                    .AsNoTracking()
                    .Where(p => p.GrupoNombre == "Carnico")
                    .OrderBy(p => p.NombreProveedor)
                    .Select(p => new
                    {
                        codigo = p.Proveedor,
                        nombre = p.NombreProveedor
                    })
                    .ToListAsync(cancellationToken);

                return Ok(new
                {
                    proveedores,
                    plantas = new[] { "P1", "TIF" },
                    tiposCanal = new[] { "Canal", "Peso Pie", "Caja" }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al cargar catálogos del módulo de precios por canal.");
                return StatusCode(500, new
                {
                    mensaje = "No fue posible cargar proveedores y clasificaciones. " +
                        "Verifica la conexión y permisos a las bases de catálogo."
                });
            }
        }

        [HttpGet("ClasificacionesProveedor")]
        [RevisarPermiso(ClaveModulo, "LEER")]
        public async Task<IActionResult> ClasificacionesProveedor(
            string proveedor,
            string planta,
            string tipoCanal,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(proveedor)
                || !PlantaValida(planta)
                || !TipoCanalValido(tipoCanal))
                return BadRequest(new { mensaje = "Selecciona un proveedor, planta y tipo válidos." });

            var proveedorExiste = await _context.ProveedorSap.AnyAsync(
                item => item.Proveedor == proveedor && item.GrupoNombre == "Carnico",
                cancellationToken);
            if (!proveedorExiste)
                return NotFound(new { mensaje = "No se encontró el proveedor cárnico." });

            var articulosAsignados = await _context.Set<ProveedorClasificacionCanal>()
                .AsNoTracking()
                .Where(item => item.ProveedorCodigo == proveedor
                    && item.Planta == planta
                    && item.TipoCanal == tipoCanal)
                .Select(item => new { item.ArticuloId, item.PorSexo })
                .OrderBy(item => item.ArticuloId)
                .ToListAsync(cancellationToken);

            var clasificaciones = await CargarClasificacionesCatalogoAsync(
                tipoCanal,
                cancellationToken);

            return Ok(new
            {
                articulosAsignados = articulosAsignados.Select(x => x.ArticuloId),
                idsPorSexo = articulosAsignados.Where(x => x.PorSexo).Select(x => x.ArticuloId),
                clasificaciones
            });
        }

        [HttpPost("GuardarClasificacionesProveedor")]
        [ValidateAntiForgeryToken]
        [RevisarPermiso(ClaveModulo, "LEER")]
        public async Task<IActionResult> GuardarClasificacionesProveedor(
            [FromBody] GuardarClasificacionesProveedorRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null
                || string.IsNullOrWhiteSpace(request.Proveedor)
                || !PlantaValida(request.Planta)
                || !TipoCanalValido(request.TipoCanal))
                return BadRequest(new { mensaje = "Selecciona un proveedor, planta y tipo válidos." });

            var articulos = (request.ArticuloIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (articulos.Count == 0 || articulos.Count > 500)
                return BadRequest(new { mensaje = "Asigna al menos una clasificación válida." });

            var proveedorExiste = await _context.ProveedorSap.AnyAsync(
                item => item.Proveedor == request.Proveedor && item.GrupoNombre == "Carnico",
                cancellationToken);
            if (!proveedorExiste)
                return BadRequest(new { mensaje = "El proveedor seleccionado no pertenece al grupo Carnico." });

            var idsValidos = await ArticulosParaTipo(request.TipoCanal)
                .Where(item => articulos.Contains(item.ProductoCodigo))
                .Select(item => item.ProductoCodigo)
                .ToListAsync(cancellationToken);
            var idsValidosSet = idsValidos.ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (articulos.Any(id => !idsValidosSet.Contains(id)))
                return BadRequest(new { mensaje = "Una o más clasificaciones no están disponibles." });

            var idsPorSexo = request.IdsPorSexo?.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (idsPorSexo != null && idsPorSexo.Any(id => !articulos.Contains(id, StringComparer.OrdinalIgnoreCase)))
                return BadRequest(new { mensaje = "Los SKU por sexo deben estar asignados al proveedor." });

            var existentes = await _context.Set<ProveedorClasificacionCanal>()
                .Where(item => item.ProveedorCodigo == request.Proveedor
                    && item.Planta == request.Planta
                    && item.TipoCanal == request.TipoCanal)
                .ToListAsync(cancellationToken);
            var existentesIds = existentes
                .Select(item => item.ArticuloId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var articulosSolicitados = articulos.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var quitar = existentes
                .Where(item => !idsValidosSet.Contains(item.ArticuloId)
                    || !articulosSolicitados.Contains(item.ArticuloId))
                .ToList();
            var agregar = articulos
                .Where(id => !existentesIds.Contains(id))
                .Where(idsValidosSet.Contains)
                .ToList();
            var cambiarModo = idsPorSexo == null
                ? new List<ProveedorClasificacionCanal>()
                : existentes.Where(item => articulosSolicitados.Contains(item.ArticuloId)
                    && item.PorSexo != idsPorSexo.Contains(item.ArticuloId)).ToList();

            var permisosEfectivos = await PermisosHelper.ObtenerPermisoEfectivoAsync(
                _permisosContext,
                User?.Identity?.Name ?? string.Empty,
                ClaveModulo);

            if ((agregar.Count > 0 || cambiarModo.Count > 0) && !permisosEfectivos.PuedeEscribir)
                return StatusCode(403, new { mensaje = "No tienes permiso para asignar clasificaciones." });

            if (quitar.Count > 0 && !permisosEfectivos.PuedeEliminar)
                return StatusCode(403, new { mensaje = "No tienes permiso para quitar clasificaciones asignadas." });

            var usuario = User?.Identity?.Name;
            var ahora = DateTime.Now;
            foreach (var item in cambiarModo)
            {
                _context.Set<PrecioCanalMovimiento>().Add(CrearMovimiento(
                    request.Proveedor, item.ArticuloId, request.Planta, request.TipoCanal,
                    "ModoPrecio", null, item.PorSexo ? 1m : 0m,
                    idsPorSexo!.Contains(item.ArticuloId) ? 1m : 0m, usuario, ahora));
                item.PorSexo = idsPorSexo!.Contains(item.ArticuloId);
            }
            _context.Set<ProveedorClasificacionCanal>().RemoveRange(quitar);

            var nuevasAsignaciones = agregar
                .Select(id => new ProveedorClasificacionCanal
                {
                    ProveedorCodigo = request.Proveedor,
                    Planta = request.Planta,
                    TipoCanal = request.TipoCanal,
                    ArticuloId = id,
                    PorSexo = idsPorSexo?.Contains(id) == true,
                    UsuarioAsignacion = usuario,
                    FechaAsignacion = ahora
                })
                .ToList();

            _context.Set<ProveedorClasificacionCanal>().AddRange(nuevasAsignaciones);
            await _context.SaveChangesAsync(cancellationToken);

            return Ok(new
            {
                mensaje = "Clasificaciones del proveedor actualizadas.",
                cantidad = articulos.Count
            });
        }

        [HttpGet("Precios")]
        [RevisarPermiso(ClaveModulo, "LEER")]
        public async Task<IActionResult> Precios(
            string proveedor,
            string planta,
            string tipoCanal,
            int anio,
            int semana,
            CancellationToken cancellationToken)
        {
            if (!ParametrosSemanaValidos(proveedor, planta, tipoCanal, anio, semana, out var lunes))
                return BadRequest(new { mensaje = "Los filtros de proveedor, planta, tipo o semana no son válidos." });

            var precios = await _context.Set<PrecioCanalSemana>()
                .AsNoTracking()
                .Where(p => p.ProveedorCodigo == proveedor
                    && p.Planta == planta
                    && p.TipoCanal == tipoCanal
                    && p.FechaInicioSemana == lunes)
                .Select(p => new { articuloId = p.ArticuloId, sexo = p.Sexo, precio = p.Precio })
                .ToListAsync(cancellationToken);

            return Ok(new { fechaInicio = lunes, fechaFin = lunes.AddDays(6), precios });
        }

        [HttpGet("Matriz")]
        [RevisarPermiso(ClaveModulo, "LEER")]
        public async Task<IActionResult> Matriz(
            string proveedor,
            string planta,
            string tipoCanal,
            int anio,
            int semana,
            int cantidadSemanas = 8,
            CancellationToken cancellationToken = default)
        {
            if (!ParametrosSemanaValidos(
                proveedor,
                planta,
                tipoCanal,
                anio,
                semana,
                out var semanaFinal))
                return BadRequest(new { mensaje = "Los filtros de proveedor, planta, tipo o semana no son válidos." });

            if (cantidadSemanas < 2 || cantidadSemanas > 12)
                return BadRequest(new { mensaje = "La matriz debe mostrar entre 2 y 12 semanas." });

            var semanaInicial = semanaFinal.AddDays(-7 * (cantidadSemanas - 1));
            var semanas = Enumerable.Range(0, cantidadSemanas)
                .Select(indice =>
                {
                    var inicio = semanaInicial.AddDays(7 * indice);
                    return new
                    {
                        anio = ISOWeek.GetYear(inicio),
                        semana = ISOWeek.GetWeekOfYear(inicio),
                        inicio,
                        fin = inicio.AddDays(6),
                        seleccionada = indice == cantidadSemanas - 1
                    };
                })
                .ToList();

            var precios = await _context.Set<PrecioCanalSemana>()
                .AsNoTracking()
                .Where(p => p.ProveedorCodigo == proveedor
                    && p.Planta == planta
                    && p.TipoCanal == tipoCanal
                    && p.FechaInicioSemana >= semanaInicial
                    && p.FechaInicioSemana <= semanaFinal)
                .Select(p => new
                {
                    articuloId = p.ArticuloId,
                    fechaInicioSemana = p.FechaInicioSemana,
                    sexo = p.Sexo,
                    precio = p.Precio
                })
                .ToListAsync(cancellationToken);

            var taras = await _context.Set<TaraCanalProveedor>()
                .AsNoTracking()
                .Where(t => t.ProveedorCodigo == proveedor
                    && t.Planta == planta
                    && t.TipoCanal == tipoCanal)
                .Select(t => new
                {
                    articuloId = t.ArticuloId,
                    taraPorcentaje = t.TaraPorcentaje
                })
                .ToListAsync(cancellationToken);

            var clasificaciones = await CargarClasificacionesCatalogoAsync(
                tipoCanal,
                cancellationToken);

            var asignaciones = await _context.Set<ProveedorClasificacionCanal>()
                .AsNoTracking()
                .Where(x => x.ProveedorCodigo == proveedor
                    && x.Planta == planta
                    && x.TipoCanal == tipoCanal)
                .Select(x => new { x.ArticuloId, x.PorSexo })
                .ToListAsync(cancellationToken);

            return Ok(new
            {
                semanas, precios, taras, clasificaciones,
                articulosProveedor = asignaciones.Select(x => x.ArticuloId),
                idsPorSexo = asignaciones.Where(x => x.PorSexo).Select(x => x.ArticuloId)
            });
        }

        [HttpGet("Movimientos")]
        [RevisarPermiso(ClaveModulo, "LEER")]
        public async Task<IActionResult> Movimientos(
            long? antesId,
            CancellationToken cancellationToken)
        {
            const int limite = 100;
            var consulta = _context.Set<PrecioCanalMovimiento>().AsNoTracking();
            if (antesId.HasValue)
                consulta = consulta.Where(m => m.Id < antesId.Value);

            var registros = await consulta
                .OrderByDescending(m => m.Id)
                .Take(limite + 1)
                .Select(m => new
                {
                    m.Id,
                    m.ProveedorCodigo,
                    m.Planta,
                    m.TipoCanal,
                    m.ArticuloId,
                    m.CampoModificado,
                    m.Sexo,
                    m.FechaInicioSemana,
                    m.ValorAnterior,
                    m.ValorNuevo,
                    m.Usuario,
                    m.FechaMovimiento
                })
                .ToListAsync(cancellationToken);

            var hayMas = registros.Count > limite;
            if (hayMas)
                registros.RemoveAt(limite);

            var codigos = registros.Select(m => m.ProveedorCodigo).Distinct().ToList();
            var proveedores = await _context.ProveedorSap.AsNoTracking()
                .Where(p => codigos.Contains(p.Proveedor))
                .Select(p => new { p.Proveedor, p.NombreProveedor })
                .ToListAsync(cancellationToken);
            var nombresProveedor = proveedores
                .GroupBy(p => p.Proveedor, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().NombreProveedor, StringComparer.OrdinalIgnoreCase);

            var ids = registros
                .Select(m => m.ArticuloId)
                .Distinct()
                .ToList();
            var nombres = ids.Count == 0
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : await _context.ArticuloSap
                    .AsNoTracking()
                    .Where(item => ids.Contains(item.ProductoCodigo))
                    .Select(item => new { item.ProductoCodigo, item.ProductoNombre })
                    .ToDictionaryAsync(
                        item => item.ProductoCodigo,
                        item => item.ProductoNombre,
                        StringComparer.OrdinalIgnoreCase,
                        cancellationToken);

            var movimientos = registros.Select(m => new
            {
                m.Id,
                m.ProveedorCodigo,
                proveedorNombre = nombresProveedor.GetValueOrDefault(m.ProveedorCodigo),
                m.Planta,
                m.TipoCanal,
                sexo = m.Sexo,
                m.ArticuloId,
                clasificacion = nombres.GetValueOrDefault(m.ArticuloId, "Clasificación no disponible"),
                movimiento = m.CampoModificado == "Precio" ? "Precio semanal"
                    : m.CampoModificado == "ModoPrecio" ? "Modo de precio" : "Tara",
                semana = m.FechaInicioSemana.HasValue
                    ? $"Semana {ISOWeek.GetWeekOfYear(m.FechaInicioSemana.Value):00} / {ISOWeek.GetYear(m.FechaInicioSemana.Value)}"
                    : "—",
                valorAnterior = m.ValorAnterior,
                valorNuevo = m.ValorNuevo,
                m.Usuario,
                m.FechaMovimiento
            });

            var siguiente = hayMas
                ? registros[^1].Id.ToString(CultureInfo.InvariantCulture)
                : null;
            return Ok(new { movimientos, siguiente });
        }

        [HttpPost("Guardar")]
        [ValidateAntiForgeryToken]
        [RevisarPermiso(ClaveModulo, "ESCRIBIR")]
        public async Task<IActionResult> Guardar(
            [FromBody] GuardarPrecioCanalRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null || !ParametrosSemanaValidos(
                request.Proveedor, request.Planta, request.TipoCanal,
                request.Anio, request.Semana, out var lunes))
                return BadRequest(new { mensaje = "Los datos enviados no son válidos." });

            if (request.Precios == null || request.Precios.Count == 0)
                return BadRequest(new { mensaje = "Captura al menos un precio." });

            if (request.Precios.Any(p =>
                string.IsNullOrWhiteSpace(p.ArticuloId)
                || p.Sexo != "G"
                || p.Precio < 0
                || p.Precio > 999999999999999m))
                return BadRequest(new { mensaje = "Revisa los artículos y precios capturados." });

            var proveedorExiste = await _context.ProveedorSap.AnyAsync(
                p => p.Proveedor == request.Proveedor && p.GrupoNombre == "Carnico",
                cancellationToken);
            if (!proveedorExiste)
                return BadRequest(new { mensaje = "El proveedor seleccionado no pertenece al grupo Carnico." });

            var ids = request.Precios.Select(p => p.ArticuloId.Trim()).Distinct().ToList();
            if (!await ClasificacionesAsignadasAsync(
                request.Proveedor,
                request.Planta,
                request.TipoCanal,
                ids,
                cancellationToken))
                return BadRequest(new { mensaje = "El proveedor no tiene asignadas todas las clasificaciones enviadas." });

            var idsValidos = await ArticulosParaTipo(request.TipoCanal)
                .Where(item => ids.Contains(item.ProductoCodigo))
                .Select(item => item.ProductoCodigo)
                .ToListAsync(cancellationToken);
            var idsValidosSet = idsValidos.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ids.Any(id => !idsValidosSet.Contains(id)))
                return BadRequest(new { mensaje = "Una o más clasificaciones ya no están disponibles." });

            if (await _context.Set<ProveedorClasificacionCanal>().AnyAsync(a =>
                a.ProveedorCodigo == request.Proveedor && a.Planta == request.Planta
                && a.TipoCanal == request.TipoCanal && ids.Contains(a.ArticuloId)
                && a.PorSexo, cancellationToken))
                return BadRequest(new { mensaje = "Usa la matriz para guardar precios por sexo." });

            var ahora = DateTime.Now;
            var existentes = await _context.Set<PrecioCanalSemana>()
                .Where(p => p.ProveedorCodigo == request.Proveedor
                    && p.Planta == request.Planta
                    && p.TipoCanal == request.TipoCanal
                    && p.FechaInicioSemana == lunes
                    && p.Sexo == "G"
                    && ids.Contains(p.ArticuloId))
                .ToDictionaryAsync(p => p.ArticuloId, cancellationToken);

            var usuario = User?.Identity?.Name;
            foreach (var item in request.Precios)
            {
                var articuloId = item.ArticuloId.Trim();
                if (existentes.TryGetValue(articuloId, out var existente))
                {
                    if (existente.Precio != item.Precio)
                    {
                        var precioAnterior = existente.Precio;
                        existente.Precio = item.Precio;
                        existente.UsuarioRegistro = usuario;
                        existente.FechaModificacion = ahora;

                        _context.Set<PrecioCanalMovimiento>().Add(CrearMovimiento(
                            request.Proveedor,
                            articuloId,
                            request.Planta,
                            request.TipoCanal,
                            "Precio",
                            lunes,
                            precioAnterior,
                            item.Precio,
                            usuario,
                            ahora));
                    }
                }
                else
                {
                    _context.Set<PrecioCanalSemana>().Add(new PrecioCanalSemana
                    {
                        ProveedorCodigo = request.Proveedor,
                        ArticuloId = articuloId,
                        Planta = request.Planta,
                        TipoCanal = request.TipoCanal,
                        FechaInicioSemana = lunes,
                        Precio = item.Precio,
                        UsuarioRegistro = usuario,
                        FechaRegistro = ahora,
                        FechaModificacion = ahora
                    });

                    _context.Set<PrecioCanalMovimiento>().Add(CrearMovimiento(
                        request.Proveedor,
                        articuloId,
                        request.Planta,
                        request.TipoCanal,
                        "Precio",
                        lunes,
                        null,
                        item.Precio,
                        usuario,
                        ahora));
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
            return Ok(new { mensaje = "Precios guardados.", cantidad = request.Precios.Count });
        }

        [HttpPost("GuardarMatriz")]
        [ValidateAntiForgeryToken]
        [RevisarPermiso(ClaveModulo, "ESCRIBIR")]
        public async Task<IActionResult> GuardarMatriz(
            [FromBody] GuardarPrecioCanalRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null
                || string.IsNullOrWhiteSpace(request.Proveedor)
                || (request.Planta != "P1" && request.Planta != "TIF")
                || !TipoCanalValido(request.TipoCanal))
                return BadRequest(new { mensaje = "Los filtros enviados no son válidos." });

            var preciosSolicitados = request.Precios ?? new List<PrecioCanalItemRequest>();
            var tarasSolicitadas = request.Taras ?? new List<TaraCanalItemRequest>();

            if (preciosSolicitados.Count == 0 && tarasSolicitadas.Count == 0)
                return BadRequest(new { mensaje = "No hay cambios para guardar." });

            if (preciosSolicitados.Count + tarasSolicitadas.Count > 1000
                || preciosSolicitados.Any(p => string.IsNullOrWhiteSpace(p.ArticuloId)
                    || (p.Sexo != "G" && p.Sexo != "M" && p.Sexo != "H")
                    || p.Precio < 0 || p.Precio > 999999999999999m
                    || !ParametrosSemanaValidos(request.Proveedor, request.Planta, request.TipoCanal,
                        p.Anio, p.Semana, out _))
                || tarasSolicitadas.Any(t => string.IsNullOrWhiteSpace(t.ArticuloId)
                    || t.TaraPorcentaje < 0
                    || t.TaraPorcentaje > 100))
                return BadRequest(new { mensaje = "Revisa los artículos, semanas, precios y taras capturados." });

            var proveedorExiste = await _context.ProveedorSap.AnyAsync(p =>
                p.Proveedor == request.Proveedor && p.GrupoNombre == "Carnico", cancellationToken);
            if (!proveedorExiste)
                return BadRequest(new { mensaje = "El proveedor seleccionado no pertenece al grupo Carnico." });

            var ids = preciosSolicitados
                .Select(p => p.ArticuloId.Trim())
                .Concat(tarasSolicitadas.Select(t => t.ArticuloId.Trim()))
                .Distinct()
                .ToList();

            if (!await ClasificacionesAsignadasAsync(
                request.Proveedor,
                request.Planta,
                request.TipoCanal,
                ids,
                cancellationToken))
                return BadRequest(new { mensaje = "El proveedor no tiene asignadas todas las clasificaciones enviadas." });

            var idsValidos = await ArticulosParaTipo(request.TipoCanal)
                .Where(item => ids.Contains(item.ProductoCodigo))
                .Select(item => item.ProductoCodigo)
                .ToListAsync(cancellationToken);
            var idsValidosSet = idsValidos.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ids.Any(id => !idsValidosSet.Contains(id)))
                return BadRequest(new { mensaje = "Una o más clasificaciones ya no están disponibles." });

            var modos = await _context.Set<ProveedorClasificacionCanal>().AsNoTracking()
                .Where(a => a.ProveedorCodigo == request.Proveedor && a.Planta == request.Planta
                    && a.TipoCanal == request.TipoCanal && ids.Contains(a.ArticuloId))
                .ToDictionaryAsync(a => a.ArticuloId, a => a.PorSexo, cancellationToken);
            if (preciosSolicitados.Any(p => !modos.TryGetValue(p.ArticuloId.Trim(), out var porSexo)
                || (porSexo ? p.Sexo == "G" : p.Sexo != "G")))
                return BadRequest(new { mensaje = "El sexo del precio no coincide con la configuración del SKU. Recarga la matriz." });

            var cambios = preciosSolicitados.Select(item => new
            {
                ArticuloId = item.ArticuloId.Trim(),
                item.Sexo,
                FechaInicio = ISOWeek.ToDateTime(item.Anio, item.Semana, DayOfWeek.Monday).Date,
                item.Precio
            }).ToList();
            var clavesDuplicadas = cambios
                .GroupBy(x => new { x.ArticuloId, x.FechaInicio, x.Sexo })
                .Any(grupo => grupo.Count() > 1);
            if (clavesDuplicadas)
                return BadRequest(new { mensaje = "La matriz contiene celdas duplicadas." });

            var tarasDuplicadas = tarasSolicitadas
                .GroupBy(tara => tara.ArticuloId.Trim(), StringComparer.OrdinalIgnoreCase)
                .Any(grupo => grupo.Count() > 1);
            if (tarasDuplicadas)
                return BadRequest(new { mensaje = "La matriz contiene taras duplicadas." });

            var existentes = new List<PrecioCanalSemana>();
            if (cambios.Count > 0)
            {
                var fechas = cambios.Select(x => x.FechaInicio).ToList();
                var inicio = fechas.Min();
                var fin = fechas.Max();
                existentes = await _context.Set<PrecioCanalSemana>()
                    .Where(p => p.ProveedorCodigo == request.Proveedor
                        && p.Planta == request.Planta
                        && p.TipoCanal == request.TipoCanal
                        && p.FechaInicioSemana >= inicio
                        && p.FechaInicioSemana <= fin
                        && ids.Contains(p.ArticuloId))
                    .ToListAsync(cancellationToken);
            }
            var porClave = existentes.ToDictionary(p => (p.ArticuloId, p.FechaInicioSemana, p.Sexo));

            var ahora = DateTime.Now;
            var usuario = User?.Identity?.Name;
            foreach (var item in cambios)
            {
                if (porClave.TryGetValue((item.ArticuloId, item.FechaInicio, item.Sexo), out var existente))
                {
                    if (existente.Precio != item.Precio)
                    {
                        var precioAnterior = existente.Precio;
                        existente.Precio = item.Precio;
                        existente.UsuarioRegistro = usuario;
                        existente.FechaModificacion = ahora;

                        _context.Set<PrecioCanalMovimiento>().Add(CrearMovimiento(
                            request.Proveedor,
                            item.ArticuloId,
                            request.Planta,
                            request.TipoCanal,
                            "Precio",
                            item.FechaInicio,
                            precioAnterior,
                            item.Precio,
                            usuario,
                            ahora, item.Sexo));
                    }
                }
                else
                {
                    _context.Set<PrecioCanalSemana>().Add(new PrecioCanalSemana
                    {
                        ProveedorCodigo = request.Proveedor,
                        ArticuloId = item.ArticuloId,
                        Planta = request.Planta,
                        TipoCanal = request.TipoCanal,
                        Sexo = item.Sexo,
                        FechaInicioSemana = item.FechaInicio,
                        Precio = item.Precio,
                        UsuarioRegistro = usuario,
                        FechaRegistro = ahora,
                        FechaModificacion = ahora
                    });

                    _context.Set<PrecioCanalMovimiento>().Add(CrearMovimiento(
                        request.Proveedor,
                        item.ArticuloId,
                        request.Planta,
                        request.TipoCanal,
                        "Precio",
                        item.FechaInicio,
                        null,
                        item.Precio,
                        usuario,
                        ahora, item.Sexo));
                }
            }

            var tarasExistentes = await _context.Set<TaraCanalProveedor>()
                .Where(t => t.ProveedorCodigo == request.Proveedor
                    && t.Planta == request.Planta
                    && t.TipoCanal == request.TipoCanal
                    && ids.Contains(t.ArticuloId))
                .ToDictionaryAsync(t => t.ArticuloId, cancellationToken);

            foreach (var tara in tarasSolicitadas)
            {
                var articuloId = tara.ArticuloId.Trim();
                if (tarasExistentes.TryGetValue(articuloId, out var existente))
                {
                    if (existente.TaraPorcentaje != tara.TaraPorcentaje)
                    {
                        var taraAnterior = existente.TaraPorcentaje;
                        existente.TaraPorcentaje = tara.TaraPorcentaje;
                        existente.UsuarioModificacion = usuario;
                        existente.FechaModificacion = ahora;

                        _context.Set<PrecioCanalMovimiento>().Add(CrearMovimiento(
                            request.Proveedor,
                            articuloId,
                            request.Planta,
                            request.TipoCanal,
                            "Tara",
                            null,
                            taraAnterior,
                            tara.TaraPorcentaje,
                            usuario,
                            ahora));
                    }
                }
                else
                {
                    _context.Set<TaraCanalProveedor>().Add(new TaraCanalProveedor
                    {
                        ProveedorCodigo = request.Proveedor,
                        ArticuloId = articuloId,
                        Planta = request.Planta,
                        TipoCanal = request.TipoCanal,
                        TaraPorcentaje = tara.TaraPorcentaje,
                        UsuarioModificacion = usuario,
                        FechaModificacion = ahora
                    });

                    _context.Set<PrecioCanalMovimiento>().Add(CrearMovimiento(
                        request.Proveedor,
                        articuloId,
                        request.Planta,
                        request.TipoCanal,
                        "Tara",
                        null,
                        null,
                        tara.TaraPorcentaje,
                        usuario,
                        ahora));
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
            return Ok(new
            {
                mensaje = "Precios semanales y taras guardados.",
                cantidadPrecios = cambios.Count,
                cantidadTaras = tarasSolicitadas.Count
            });
        }

        private static bool ParametrosSemanaValidos(
            string? proveedor, string? planta, string? tipoCanal,
            int anio, int semana, out DateTime lunes)
        {
            lunes = default;
            if (string.IsNullOrWhiteSpace(proveedor)
                || (planta != "P1" && planta != "TIF")
                || !TipoCanalValido(tipoCanal)
                || anio < 2000 || anio > 2100 || semana < 1 || semana > 53)
                return false;

            try
            {
                lunes = ISOWeek.ToDateTime(anio, semana, DayOfWeek.Monday).Date;
                return ISOWeek.GetYear(lunes) == anio && ISOWeek.GetWeekOfYear(lunes) == semana;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        private static PrecioCanalMovimiento CrearMovimiento(
            string proveedor,
            string articuloId,
            string planta,
            string tipoCanal,
            string campo,
            DateTime? fechaInicioSemana,
            decimal? valorAnterior,
            decimal valorNuevo,
            string? usuario,
            DateTime fechaMovimiento,
            string? sexo = null)
        {
            return new PrecioCanalMovimiento
            {
                ProveedorCodigo = proveedor,
                ArticuloId = articuloId,
                Planta = planta,
                TipoCanal = tipoCanal,
                CampoModificado = campo,
                Sexo = sexo,
                FechaInicioSemana = fechaInicioSemana,
                ValorAnterior = valorAnterior,
                ValorNuevo = valorNuevo,
                Usuario = usuario,
                FechaMovimiento = fechaMovimiento
            };
        }

        private static bool TipoCanalValido(string? tipoCanal)
        {
            return tipoCanal is "Canal" or "Peso Pie" or "Caja";
        }

        private static bool PlantaValida(string? planta)
        {
            return planta is "P1" or "TIF";
        }

        private IQueryable<ArticuloSap> ArticulosParaTipo(string tipoCanal)
        {
            var articulos = _context.ArticuloSap.AsNoTracking();

            if (tipoCanal is "Canal" or "Peso Pie")
            {
                return articulos.Where(item =>
                    (item.U_TipoporSKU ?? string.Empty).Trim() == "6");
            }

            return articulos.Where(item =>
                (item.U_TipoporSKU ?? string.Empty).Trim() != "6");
        }

        private async Task<List<ClasificacionCanalCatalogoDto>> CargarClasificacionesCatalogoAsync(
            string tipoCanal,
            CancellationToken cancellationToken)
        {
            var articulos = await ArticulosParaTipo(tipoCanal)
                .OrderBy(item => item.ProductoNombre)
                .ThenBy(item => item.ProductoCodigo)
                .Select(item => new
                {
                    id = item.ProductoCodigo,
                    nombre = item.ProductoNombre,
                    tipoArticulo = item.U_TipoporSKU == null
                        ? string.Empty
                        : item.U_TipoporSKU.Trim()
                })
                .ToListAsync(cancellationToken);

            var nombresTipo = await _context.Set<CatTipoSku>()
                .AsNoTracking()
                .ToDictionaryAsync(
                    item => item.IdTipoSKU.ToString(),
                    item => item.Descripcion,
                    cancellationToken);

            return articulos.Select(item => new ClasificacionCanalCatalogoDto
            {
                Id = item.id,
                Nombre = item.nombre,
                TipoArticulo = item.tipoArticulo,
                TipoArticuloNombre = nombresTipo.GetValueOrDefault(
                    item.tipoArticulo,
                    string.IsNullOrWhiteSpace(item.tipoArticulo)
                        ? "Sin tipo"
                        : $"Tipo {item.tipoArticulo}")
            }).ToList();
        }

        private async Task<bool> ClasificacionesAsignadasAsync(
            string proveedor,
            string planta,
            string tipoCanal,
            IReadOnlyCollection<string> articulos,
            CancellationToken cancellationToken)
        {
            if (articulos.Count == 0)
                return false;

            var asignadas = await _context.Set<ProveedorClasificacionCanal>()
                .AsNoTracking()
                .Where(item => item.ProveedorCodigo == proveedor
                    && item.Planta == planta
                    && item.TipoCanal == tipoCanal)
                .Select(item => item.ArticuloId)
                .ToListAsync(cancellationToken);
            var asignadasSet = asignadas.ToHashSet(StringComparer.OrdinalIgnoreCase);

            return articulos.All(asignadasSet.Contains);
        }

        public sealed class GuardarPrecioCanalRequest
        {
            public string Proveedor { get; set; } = string.Empty;
            public string Planta { get; set; } = string.Empty;
            public string TipoCanal { get; set; } = string.Empty;
            public int Anio { get; set; }
            public int Semana { get; set; }
            public List<PrecioCanalItemRequest> Precios { get; set; } = new();
            public List<TaraCanalItemRequest> Taras { get; set; } = new();
        }

        public sealed class GuardarClasificacionesProveedorRequest
        {
            public string Proveedor { get; set; } = string.Empty;
            public string Planta { get; set; } = string.Empty;
            public string TipoCanal { get; set; } = string.Empty;
            public List<string> ArticuloIds { get; set; } = new();
            public List<string>? IdsPorSexo { get; set; }
        }

        public sealed class PrecioCanalItemRequest
        {
            public string Sexo { get; set; } = "G";
            public string ArticuloId { get; set; } = string.Empty;
            public int Anio { get; set; }
            public int Semana { get; set; }
            public decimal Precio { get; set; }
        }

        public sealed class TaraCanalItemRequest
        {
            public string ArticuloId { get; set; } = string.Empty;
            public decimal TaraPorcentaje { get; set; }
        }

    }
}
