using Microsoft.EntityFrameworkCore;
using Plataforma_CG.Data;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Plataforma_CG.Controllers
{
    // Auxiliar exclusivamente de logística. No cambia la autenticación ni los permisos del sistema.
    internal static class LogisticaIdentidadVendedor
    {
        // null: configuración inválida/ambigua; lista vacía: usuario sin vendedor.
        internal static async Task<List<int>?> ResolverIdsAsync(
            AppDbContext db, int? vendedorId, CancellationToken ct = default)
        {
            int codigo = vendedorId.GetValueOrDefault();
            if (codigo == 0) return new List<int>();
            if (codigo < 0) return null;
            if (codigo < 100) return new List<int> { codigo };

            // Convención preexistente: 1028 = 10,28; 910 = 09,10.
            // Si también existe el número completo como vendedor, no adivinar.
            string texto = codigo.ToString(CultureInfo.InvariantCulture);
            if (texto.Length % 2 != 0) texto = "0" + texto;
            var partes = new List<int>();
            for (int i = 0; i < texto.Length; i += 2)
                partes.Add(int.Parse(texto.Substring(i, 2), CultureInfo.InvariantCulture));

            var candidatos = partes.Append(codigo).Where(x => x > 0).Distinct().ToList();
            var existentes = await db.ClienteSap.AsNoTracking()
                .Where(x => x.VendedorId.HasValue && candidatos.Contains(x.VendedorId.Value))
                .Select(x => x.VendedorId.Value).Distinct().ToListAsync(ct);
            bool individual = existentes.Contains(codigo);
            bool compuesto = partes.All(x => x > 0 && existentes.Contains(x));
            if (individual && compuesto) return null;
            if (individual) return new List<int> { codigo };
            if (compuesto) return partes.Distinct().ToList();
            return null;
        }

        internal sealed class Opcion
        {
            public int Id { get; set; }
            public string Nombre { get; set; } = "";
        }

        internal static async Task<List<Opcion>> CatalogoAsync(AppDbContext db, List<int> ids, CancellationToken ct)
        {
            var q = db.ClienteSap.AsNoTracking()
                .Where(x => x.VendedorId.HasValue && x.VendedorId.Value > 0);
            if (ids.Count > 0) q = q.Where(x => ids.Contains(x.VendedorId.Value));
            var filas = await q.Select(x => new { Id = x.VendedorId.Value, Nombre = x.VendedorNombre })
                .Distinct().ToListAsync(ct);
            var opciones = filas.GroupBy(x => x.Id).Select(g => new Opcion
            {
                Id = g.Key,
                Nombre = g.Select(x => (x.Nombre ?? "").Trim()).Where(x => x.Length > 0)
                    .OrderBy(x => x).FirstOrDefault() ?? $"VENDEDOR {g.Key}"
            }).ToList();
            // Conserva la asignación directa original aun si un vendedor individual no tiene clientes.
            foreach (int id in ids)
                if (!opciones.Any(x => x.Id == id))
                    opciones.Add(new Opcion { Id = id, Nombre = $"VENDEDOR {id}" });
            return opciones.OrderBy(x => x.Nombre).ThenBy(x => x.Id).ToList();
        }

        internal static bool PuedeSeleccionar(List<int> ids, List<Opcion> opciones, int elegido)
        {
            if (elegido <= 0) return false;
            return ids.Count > 0 ? ids.Contains(elegido) : opciones.Any(x => x.Id == elegido);
        }
    }
}