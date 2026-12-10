using Microsoft.AspNetCore.Mvc;
using Plataforma_CG.Services.ReporteRetrabajo;


namespace Plataforma_CG.Controllers.ReporteRetrabajo
{
    public class RetrabajosController : Controller
    {
        private readonly RetrabajosService _service;
        private readonly DecomisosViscerasTIFService _decomisosService;

        public RetrabajosController(
            RetrabajosService service,
            DecomisosViscerasTIFService decomisosService)
        {
            _service = service;
            _decomisosService = decomisosService;
        }

        [HttpGet]
        public IActionResult ViscerasTIF()
        {
            return View(
                "~/Views/ReporteRetrabajo/ViscerasTIF.cshtml");
        }

        [HttpGet]
        public async Task<IActionResult> ConsultarResumen(
            DateTime fechaInicio,
            DateTime fechaFin,
            string? skuEntrada = null)
        {
            if (fechaInicio == default ||
                fechaFin == default ||
                fechaFin < fechaInicio)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Rango de fechas inválido."
                });
            }

            var datos = await _service.ConsultarResumenAsync(
                fechaInicio,
                fechaFin,
                skuEntrada);

            return Json(new
            {
                success = true,
                data = datos
            });
        }

        [HttpGet]
        public async Task<IActionResult> ConsultarDetalle(
            DateTime fechaInicio,
            DateTime fechaFin,
            string? skuEntrada,
            int solicitudId,
            string tipoMovimiento,
            string sku,
            DateTime? fechaSalida = null)
        {

            if (fechaInicio == default ||
                fechaFin == default ||
                fechaFin < fechaInicio)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Rango de fechas inválido."
                });
            }

            var datos = await _service.ConsultarDetalleAsync(
                fechaInicio,
                fechaFin,
                skuEntrada,
                solicitudId,
                tipoMovimiento,
                sku,
                fechaSalida);

            return Json(new
            {
                success = true,
                data = datos
            });
        }

        [HttpGet]
        public async Task<IActionResult> ConsultarIndicadoresSalida(
            DateTime fechaInicio,
            DateTime fechaFin,
            string? skuEntrada = null)
        {
            if (fechaInicio == default ||
                fechaFin == default ||
                fechaFin < fechaInicio)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Rango de fechas invalido."
                });
            }

            var datos = await _service.ConsultarIndicadoresSalidaAsync(
                fechaInicio,
                fechaFin,
                skuEntrada);

            return Json(new
            {
                success = true,
                data = datos
            });
        }


        [HttpGet]
        public async Task<IActionResult> ConsultarEntradasAsociadas(
            DateTime fechaInicio,
            DateTime fechaFin,
            string? skuEntrada = null)
        {
            if (fechaInicio == default ||
                fechaFin == default ||
                fechaFin < fechaInicio)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Rango de fechas inválido."
                });
            }

            var datos = await _service.ConsultarEntradasAsociadasAsync(
                fechaInicio,
                fechaFin,
                skuEntrada);

            return Json(new
            {
                success = true,
                data = datos
            });
        }

        [HttpGet]
        public async Task<IActionResult> ConsultarReporteVisceras(
            DateTime fechaInicio,
            DateTime fechaFin,
            string? skuEntrada = null)
        {
            if (fechaInicio == default ||
        fechaFin == default ||
        fechaFin < fechaInicio ||
        (fechaFin.Date - fechaInicio.Date).TotalDays > 366)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Rango de fechas inválido."
                });
            }

            var resultado = await _service.ConsultarReporteViscerasAsync(
                fechaInicio,
                fechaFin,
                skuEntrada
            );

            return Json(new
            {
                success = true,
                data = resultado
            });
        }

        //===============================================
        //REPORTE DECOMISOS VISCERAS TIF
        //===============================================

        [HttpGet]
        public IActionResult DecomisosViscerasTIF()
        {
            return View(
                "~/Views/ReporteRetrabajo/DecomisosViscerasTIF.cshtml");
        }


        public async Task<IActionResult> ConsultarSacrificio(
            DateTime fechaInicio,
            DateTime fechaFin)
        {
            if (fechaInicio == default ||
                fechaFin == default ||
                fechaFin < fechaInicio)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Rango de fechas inválido."
                });
            }



            var datos = await _decomisosService.ConsultarSacrificioAsync(
                fechaInicio,
                fechaFin);

            return Json(new
            {
                success = true,
                data = datos
            });
        }

        [HttpGet]
        public async Task<IActionResult> ConsultarDecomisosTIF(
            DateTime fechaInicio,
            DateTime fechaFin)
        {
            if (fechaInicio == default ||
                fechaFin == default ||
                fechaFin < fechaInicio ||
                (fechaFin.Date - fechaInicio.Date).TotalDays > 366)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Rango de fechas invalido."
                });
            }

            var datos = await _decomisosService.ConsultarDecomisosAsync(
                fechaInicio,
                fechaFin);

            return Json(new
            {
                success = true,
                data = datos
            });
        }

        [HttpGet]
        public async Task<IActionResult> ConsultarDetalleDecomisosTIF(
            DateTime fechaInicio,
            DateTime fechaFin,
            string sku)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(sku))
                {
                    return Json(new
                    {
                        success = false,
                        message = "No se recibió un SKU válido."
                    });
                }


                var data = await _decomisosService.ConsultarDetalleDecomisosAsync(
                    fechaInicio,
                    fechaFin,
                    sku
                );

                return Json(new
                {
                    success = true,
                    data
                });
            }
            catch (Exception ex)
            {
                return Json(new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

    }
}
