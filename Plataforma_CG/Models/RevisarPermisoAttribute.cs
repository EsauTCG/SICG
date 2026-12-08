using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Plataforma_CG.Data;
using Plataforma_CG.Models;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Plataforma_CG.Filters
{
    public class RevisarPermisoAttribute : TypeFilterAttribute
    {
        public RevisarPermisoAttribute(
            string claveModulo,
            string tipoPermiso)
            : base(typeof(RevisarPermisoFilter))
        {
            Arguments = new object[]
            {
                claveModulo,
                tipoPermiso
            };
        }
    }

    public class RevisarPermisoFilter : IAsyncActionFilter
    {
        private readonly AppDbContextUsuarios _db;

        private readonly string _claveModulo;

        private readonly string _tipoPermiso;

        public RevisarPermisoFilter(
            AppDbContextUsuarios db,
            string claveModulo,
            string tipoPermiso)
        {
            _db = db;
            _claveModulo = claveModulo;
            _tipoPermiso = tipoPermiso;
        }

        public async Task OnActionExecutionAsync(
            ActionExecutingContext context,
            ActionExecutionDelegate next)
        {
            var login =
                (context.HttpContext.User?.Identity?.Name ?? "")
                .Trim();

            if (string.IsNullOrWhiteSpace(login) ||
                context.HttpContext.User?.Identity?.IsAuthenticated != true)
            {
                context.Result = new UnauthorizedResult();
                return;
            }

            // ============================================
            // NORMALIZAR IDENTIDAD DEL USUARIO
            // ============================================

            var username = login.Contains("\\")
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
            };

            // ============================================
            // CONSULTAR PERMISOS EFECTIVOS
            // ============================================

            var (
                puedeLeer,
                puedeEscribir,
                puedeEliminar
            ) = await PermisosHelper.ObtenerPermisoEfectivoAsync(
                _db,
                candidatos,
                _claveModulo
            );

            bool tieneAcceso =
                (_tipoPermiso ?? "")
                .Trim()
                .ToUpperInvariant() switch
                {
                    "LEER" => puedeLeer,

                    "ESCRIBIR" => puedeEscribir,

                    "ELIMINAR" => puedeEliminar,

                    _ => false
                };

            if (!tieneAcceso)
            {
                var request =
                    context.HttpContext.Request;

                var isAjax =
                    request.Headers["X-Requested-With"]
                        .ToString() == "XMLHttpRequest"

                    || request.Headers["Accept"]
                        .ToString()
                        .Contains(
                            "application/json",
                            StringComparison.OrdinalIgnoreCase
                        );

                if (isAjax)
                {
                    context.Result = new JsonResult(new
                    {
                        ok = false,

                        mensaje =
                            $"Acceso denegado. No cuenta con permiso " +
                            $"{_tipoPermiso} para {_claveModulo}."
                    })
                    {
                        StatusCode = 403
                    };
                }
                else
                {
                    context.Result = new ForbidResult();
                }

                return;
            }

            await next();
        }
    }
}