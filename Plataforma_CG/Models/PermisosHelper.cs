using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Plataforma_CG.Models
{
    public static class PermisosHelper
    {
        public static Task<(
            bool PuedeLeer,
            bool PuedeEscribir,
            bool PuedeEliminar
        )> ObtenerPermisoEfectivoAsync(
            DbContext db,
            string login,
            string claveModulo)
        {
            return ObtenerPermisoEfectivoAsync(
                db,
                new[] { login },
                claveModulo
            );
        }

        public static async Task<(
            bool PuedeLeer,
            bool PuedeEscribir,
            bool PuedeEliminar
        )> ObtenerPermisoEfectivoAsync(
            DbContext db,
            IEnumerable<string> logins,
            string claveModulo)
        {
            // ============================================
            // 1. NORMALIZAR IDENTIDADES
            // ============================================

            var candidatos = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase
            );

            foreach (var valor in
                logins ?? Enumerable.Empty<string>())
            {
                var login = (valor ?? "").Trim();

                if (string.IsNullOrWhiteSpace(login))
                    continue;

                candidatos.Add(login);

                var username = login.Contains("\\")
                    ? login.Split('\\').Last().Trim()
                    : login;

                candidatos.Add(username);

                if (!username.Contains("@"))
                {
                    candidatos.Add(
                        $"{username}@carnesg.net"
                    );
                }
            }

            if (candidatos.Count == 0 ||
                string.IsNullOrWhiteSpace(claveModulo))
            {
                return (false, false, false);
            }

            var claves = candidatos.ToList();

            claveModulo = claveModulo.Trim();

            // ============================================
            // 2. TABLAS DE SEGURIDAD
            // ============================================

            var modulos =
                db.Set<ModulosSistema>().AsNoTracking();

            var perfiles =
                db.Set<Perfil>().AsNoTracking();

            var perfilPermisos =
                db.Set<PerfilPermisoModulo>().AsNoTracking();

            var usuarioPermisos =
                db.Set<UsuarioPermisoModulo>().AsNoTracking();

            var usuariosSql =
                db.Set<UsuarioSQL>().AsNoTracking();

            // ============================================
            // 3. IDENTIFICAR USUARIO ACTIVO
            // ============================================

            var usuarios = await usuariosSql
                .Where(u =>
                    u.Activo &&
                    (
                        claves.Contains(u.Usuario.Trim()) ||
                        claves.Contains(u.Nombre.Trim())
                    )
                )
                .Select(u => new
                {
                    u.Id,
                    u.Usuario,
                    u.Nombre,
                    u.PerfilId
                })
                .Take(2)
                .ToListAsync();

            // No autorizar identidades inexistentes
            // o ambiguas.

            if (usuarios.Count != 1)
                return (false, false, false);

            var usuario = usuarios[0];

            // ============================================
            // 4. AGREGAR IDENTIDAD CANÓNICA
            // ============================================

            if (!string.IsNullOrWhiteSpace(usuario.Usuario))
            {
                candidatos.Add(
                    usuario.Usuario.Trim()
                );
            }

            if (!string.IsNullOrWhiteSpace(usuario.Nombre))
            {
                candidatos.Add(
                    usuario.Nombre.Trim()
                );
            }

            claves = candidatos.ToList();

            // ============================================
            // 5. PERMISOS INDIVIDUALES
            // TIENEN PRIORIDAD SOBRE EL PERFIL
            // ============================================

            var permisosUsuario = await
            (
                from upm in usuarioPermisos

                join m in modulos
                    on upm.ModuloId equals m.Id

                where claves.Contains(upm.UsuarioKey.Trim())
                    && m.Clave == claveModulo
                    && upm.Activo
                    && m.Activo

                select new
                {
                    upm.PuedeLeer,
                    upm.PuedeEscribir,
                    upm.PuedeEliminar
                }
            )
            .Take(2)
            .ToListAsync();

            if (permisosUsuario.Count > 1)
                return (false, false, false);

            if (permisosUsuario.Count == 1)
            {
                var permiso = permisosUsuario[0];

                return
                (
                    permiso.PuedeLeer,
                    permiso.PuedeEscribir,
                    permiso.PuedeEliminar
                );
            }

            // ============================================
            // 6. PERMISOS DEL PERFIL
            // ============================================

            var permisosPerfil = await
            (
                from u in usuariosSql

                join p in perfiles
                    on u.PerfilId equals p.Id

                join ppm in perfilPermisos
                    on p.Id equals ppm.PerfilId

                join m in modulos
                    on ppm.ModuloId equals m.Id

                where u.Id == usuario.Id
                    && u.Activo
                    && p.Activo
                    && ppm.Activo
                    && m.Activo
                    && m.Clave == claveModulo

                select new
                {
                    ppm.PuedeLeer,
                    ppm.PuedeEscribir,
                    ppm.PuedeEliminar
                }
            )
            .Take(2)
            .ToListAsync();

            if (permisosPerfil.Count != 1)
                return (false, false, false);

            var permisoPerfil =
                permisosPerfil[0];

            return
            (
                permisoPerfil.PuedeLeer,
                permisoPerfil.PuedeEscribir,
                permisoPerfil.PuedeEliminar
            );
        }
    }
}