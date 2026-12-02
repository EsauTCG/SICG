using Plataforma_CG.Models.Operaciones.Planeacion.Catalogos;
using Plataforma_CG.Models.Operaciones.Planeacion.Diaria;

namespace Plataforma_CG.Services;

public static class PlanDiarioDestinosCalculo
{
    public static bool NecesitaReceta(PlanDiarioDestinoPesoGuardado peso)
        => peso.KilosAntes is > 0 && (peso.PorcentajeInyeccion is null or 0)
            && (peso.KilosDespues is null || peso.KilosDespues <= peso.KilosAntes);

    public static PlanDiarioDestinoOrigen ResolverInyeccion(PlanDiarioDestinoPesoGuardado peso, IReadOnlyDictionary<string, int> recetas)
    {
        var kilos = peso.KilosDespues;
        if (peso.KilosAntes is >= 0 && peso.PorcentajeInyeccion is > 0 and <= 100)
        {
            var calculado = KilosInyectados(peso.KilosAntes.Value, peso.PorcentajeInyeccion.Value);
            // Conservar el peso guardado si solo difiere por el redondeo de la captura.
            if (kilos is null || Math.Abs(kilos.Value - calculado) > .01m || (calculado > peso.KilosAntes && kilos <= peso.KilosAntes))
                kilos = calculado;
        }
        else if (NecesitaReceta(peso) && recetas.TryGetValue(peso.Sku.Trim(), out var vigente) && vigente is > 0 and <= 100)
        {
            kilos = KilosInyectados(peso.KilosAntes!.Value, vigente);
        }
        return new(peso.Sku, peso.Master, kilos);
    }

    private static decimal KilosInyectados(decimal basePlan, int porcentaje)
        => decimal.Round(basePlan * (1 + porcentaje / 100m), 2, MidpointRounding.AwayFromZero);

    public static (PlanDiarioDestinosContenido Contenido, List<PlanDiarioDestinosPendiente> Pendientes) Preparar(
        string fecha, string tipoPlan, IReadOnlyList<PlanDiarioDestinoOrigen> origen, PlanDiarioDestinosCatalogo catalogo,
        IReadOnlyList<PlanDiarioAgregadoJson>? agregados = null)
    {
        var maquila = tipoPlan == PlanDiarioDestinosTipoPlan.Maquila;
        var produccion = maquila ? [] : origen;
        var reglas = catalogo.Registros.Where(r => r.Activo).ToDictionary(r => r.Sku, StringComparer.OrdinalIgnoreCase);
        var ids = catalogo.Almacenes.Select(w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var permitidos = catalogo.Mapa.Lugares.ToDictionary(l => l.Lugar, l => l.AlmacenIds.ToHashSet(StringComparer.OrdinalIgnoreCase));
        var destinos = new List<PlanDiarioDestinoPublicado>();
        var pendientes = new List<PlanDiarioDestinosPendiente>();
        foreach (var grupo in produccion.GroupBy(r => r.Sku.Trim().ToUpperInvariant()).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var sku = grupo.Key;
            if (sku.Length == 0 || grupo.Any(r => r.Kilos is < 0))
            {
                pendientes.Add(new(sku, null, "Revisa el SKU de conversión y los kilos después de inyección del plan guardado."));
                continue;
            }
            if (grupo.Any(r => r.Kilos is null))
            {
                pendientes.Add(new(sku, null, "Faltan los kilos después de inyección. Actualiza y guarda el Plan Diario antes de publicar."));
                continue;
            }
            var kilos = decimal.Round(grupo.Sum(r => r.Kilos!.Value), 2, MidpointRounding.AwayFromZero);
            if (kilos == 0) continue;
            reglas.TryGetValue(sku, out var regla);
            var master = grupo.Select(r => r.Master?.Trim()).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m))
                ?? regla?.Master.Trim() ?? "";
            if (master.Length == 0) pendientes.Add(new(sku, null, "Falta el máster del SKU de conversión."));

            AgregarReparto(sku, master, kilos, regla is null ? [] : PlanDiarioDestinosConfiguracion.LugaresDe(regla),
                permitidos, ids, destinos, pendientes, "Destino por SKU");
        }
        if (!maquila && destinos.Count == 0)
            pendientes.Add(new("", null, "El plan guardado no contiene kilos para publicar."));
        var editor = maquila ? "Catálogo de Maquila" : "Agregados JSON";
        foreach (var agregado in (agregados ?? []).Where(a => a.Activo).OrderBy(a => a.Sku, StringComparer.Ordinal))
        {
            var master = agregado.Master?.Trim() ?? "";
            if (master.Length == 0)
                pendientes.Add(new(agregado.Sku, null, $"Revisa el máster del SKU en ArticuloSAP para {editor}."));
            AgregarReparto(agregado.Sku, master, agregado.Kilos, agregado.Congelamientos,
                permitidos, ids, destinos, pendientes, editor);
        }
        if (maquila && destinos.Count == 0)
            pendientes.Add(new("", null, "Agrega al menos un SKU al catálogo de Maquila para publicar."));
        return (new(fecha, tipoPlan, destinos.Sum(d => d.Kilos), destinos), pendientes);
    }

    internal static IReadOnlyList<PlanDiarioCongelamiento> ValidarAgregado(IReadOnlyList<PlanDiarioCongelamiento>? captura,
        PlanDiarioDestinosCatalogo catalogo, IReadOnlyList<PlanDiarioCongelamiento> anteriores)
    {
        var ids = catalogo.Almacenes.Select(w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lugares = PlanDiarioDestinosConfiguracion.ValidarCongelamientos(captura ?? [], catalogo.Mapa, ids, 1, anteriores);
        if (lugares.Sum(l => l.Valor) != 1)
            throw new ArgumentException("Completa el reparto a 100% o agrega Ráfaga TIF para el restante.");
        foreach (var lugar in lugares.Where(l => l.Valor > 0))
        {
            var permitidos = catalogo.Mapa.Lugares.Single(l => l.Lugar == lugar.Lugar).AlmacenIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!PlanDiarioDestinosConfiguracion.AlmacenesAplicables(lugar, permitidos).Any(ids.Contains))
                throw new ArgumentException($"Habilita o selecciona al menos un CEDIS real para {lugar.Lugar}.");
        }
        return lugares;
    }

    private static void AgregarReparto(string sku, string master, decimal kilos, IReadOnlyList<PlanDiarioCongelamiento> lugares,
        IReadOnlyDictionary<string, HashSet<string>> permitidos, IReadOnlySet<string> ids,
        List<PlanDiarioDestinoPublicado> destinos, List<PlanDiarioDestinosPendiente> pendientes, string editor)
    {
        var restante = PlanDiarioDestinosConfiguracion.Restante;
        var totalFijo = lugares.Where(l => l.Lugar != restante).Sum(l => l.Valor ?? 0);
        var proporciones = PlanDiarioDestinosConfiguracion.Destinos
            .Select(nombre => (Nombre: nombre, Regla: lugares.SingleOrDefault(l => l.Lugar == nombre)))
            .Select(l => (l.Nombre, l.Regla, Valor: l.Nombre == restante ? 1 - totalFijo : l.Regla?.Valor ?? 0)).ToArray();
        if (proporciones.Any(p => p.Valor is < 0 or > 1))
        {
            pendientes.Add(new(sku, null, "La distribución del catálogo está fuera del rango de 0 a 100%."));
            return;
        }
        var valores = proporciones.Where(p => p.Valor > 0).ToArray();
        var reparto = Repartir(kilos, valores.Select(p => p.Valor).ToArray());
        for (var i = 0; i < valores.Length; i++)
        {
            var (nombre, asignacion, valor) = valores[i];
            var seleccion = asignacion is null ? [] : PlanDiarioDestinosConfiguracion.AlmacenesAplicables(asignacion, permitidos[nombre]);
            var cedis = seleccion.Where(ids.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            if (reparto[i] > 0 && cedis.Length == 0)
                pendientes.Add(new(sku, nombre, asignacion is not null && PlanDiarioDestinosConfiguracion.UsaAlmacenesDelLugar(asignacion)
                    ? "Habilita al menos un CEDIS real en Almacenes por lugar de congelamiento."
                    : $"Asigna al menos un CEDIS real a este lugar en {editor}."));
            else if (reparto[i] > 0 && asignacion is not null && !PlanDiarioDestinosConfiguracion.UsaAlmacenesDelLugar(asignacion)
                && seleccion.Any(id => !ids.Contains(id)))
                pendientes.Add(new(sku, nombre, "Revisa los CEDIS asignados. Hay almacenes que ya no están en appsettings."));
            var (lugarPublicado, color) = nombre switch
            {
                "Ráfaga P1" => ("Rafaga P1", "Azul"),
                "Fresco" => ("Fresco", "Amarillo"),
                "Abatimiento TIF" => ("Abatimiento TIF", "Rojo"),
                PlanDiarioDestinosConfiguracion.Restante => ("Rafaga TIF", "Verde"),
                _ => throw new InvalidOperationException($"Lugar de congelamiento sin color: {nombre}.")
            };
            destinos.Add(new(sku, master, lugarPublicado, cedis, valor, reparto[i], color));
        }
    }

    private static decimal[] Repartir(decimal kilos, decimal[] proporciones)
    {
        var exactos = proporciones.Select(p => p * kilos * 100).ToArray();
        var centesimas = exactos.Select(decimal.Floor).ToArray();
        var faltantes = (int)(kilos * 100 - centesimas.Sum());
        foreach (var i in Enumerable.Range(0, exactos.Length).OrderByDescending(i => exactos[i] - centesimas[i]).Take(faltantes))
            centesimas[i]++;
        return centesimas.Select(c => c / 100).ToArray();
    }
}
