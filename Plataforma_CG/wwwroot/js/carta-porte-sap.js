/* Carta Porte SIGO: autocompletado a partir de la cache local, sin escrituras en SAP. */
(() => {
    'use strict';
    document.addEventListener('DOMContentLoaded', () => {
        const section = document.getElementById('cpSapSeleccion');
        if (!section) return;
        const empresa = section.dataset.empresa;
        const url = section.dataset.url;
        const estado = document.getElementById('cpSapEstado');
        const slots = [
            { id: 'cpOperadorSap', tipo: 'FIGURA', titulo: 'operador' },
            { id: 'cpVehiculoSap', tipo: 'TRANSPORTE', titulo: 'unidad' },
            { id: 'cpOrigenSap', tipo: 'UBICACION', ubicacion: 'origen', titulo: 'origen' },
            { id: 'cpDestinoSap', tipo: 'UBICACION', ubicacion: 'destino', titulo: 'destino' }
        ];
        const texto = x => x === null || x === undefined ? '' : String(x).trim();
        const parse = row => typeof row.datosJson === 'string' ? JSON.parse(row.datosJson) : row.datosJson;
        const field = name => document.querySelector('#captura [data-bind="' + name + '"]');
        const fill = (name, value) => {
            const el = field(name);
            if (!el) return;
            // Incluso el vacio se aplica: no heredar licencia, poliza o RFC de otra seleccion.
            el.value = texto(value);
            el.dispatchEvent(new Event('input', { bubbles: true }));
            el.dispatchEvent(new Event('change', { bubbles: true }));
        };
        const fillMap = values => Object.entries(values).forEach(([key, value]) => fill(key, value));
        const direccion = x => [x.Calle, x.NumeroExt, x.NumeroInt, x.Colonia,
            x.Localidad, x.Municipio, x.Estado, x.Pais, x.CodigoPostal]
            .map(texto).filter(Boolean).join(', ');
        const applied = (slot, x) => {
            if (slot.tipo === 'FIGURA') {
                fillMap({ choferNombre: x.Nombre, choferRfc: x.RFC,
                    licencia: x.Licencia, tipoFigura: x.TipoFigura });
            } else if (slot.tipo === 'TRANSPORTE') {
                fillMap({ placas: x.Placas, anio: x.Anio,
                    configVehicular: x.ConfiguracionVehicular,
                    permisoTipo: x.PermisoSCT, permisoNumero: x.NumeroPermiso,
                    aseguradora: x.Aseguradora, poliza: x.Poliza,
                    pesoBruto: x.PesoBrutoVehicular,
                    remolque: [x.PlacasRemolque1, x.PlacasRemolque2].map(texto).filter(Boolean).join(' / '),
                    asegAmbiental: x.AseguradoraAmbiental, polizaAmbiental: x.PolizaAmbiental });
            } else if (slot.ubicacion === 'origen') {
                fillMap({ origenNombre: x.Nombre, origenRfc: x.RFC,
                    origenDireccion: direccion(x), idOrigen: x.IdUbicacion });
            } else if (slot.ubicacion === 'destino') {
                fillMap({ destinoNombre: x.Nombre, destinoRfc: x.RFC,
                    destinoDireccion: direccion(x), idDestino: x.IdUbicacion });
            }
        };
        const label = (slot, x) => slot.tipo === 'FIGURA'
            ? `${texto(x.Nombre)} | ${texto(x.RFC)} | ${texto(x.Licencia)}`
            : slot.tipo === 'TRANSPORTE'
            ? `${texto(x.Placas)} | ${texto(x.ConfiguracionVehicular)} | ${texto(x.Anio)}`
            : `${texto(x.Nombre)} | ${texto(x.RFC)} | ${texto(x.CodigoPostal)}`;
        // Reconsultar al abrir el modal: la cache puede haberse sincronizado despues de cargar la pagina.
        const refreshers = [];
        for (const slot of slots) {
            const el = document.getElementById(slot.id);
            if (!el) continue;
            const wrapper = document.createElement('div');
            wrapper.className = 'cp-sap-buscador';
            wrapper.style.cssText = 'display:flex;gap:6px;align-items:center;margin:5px 0;';
            const search = document.createElement('input');
            search.type = 'search';
            search.placeholder = `Buscar ${slot.titulo} por nombre, RFC o referencia...`;
            search.setAttribute('aria-label', `Buscar ${slot.titulo} en SAP`);
            search.style.cssText = 'flex:1;min-width:0;';
            const previous = document.createElement('button');
            const next = document.createElement('button');
            previous.type = next.type = 'button';
            previous.textContent = '‹'; next.textContent = '›';
            previous.title = 'Página anterior'; next.title = 'Página siguiente';
            wrapper.append(search, previous, next);
            el.before(wrapper);
            const pageSize = 50;
            let page = 1;
            let loaded = [];
            let controller = null;
            let timer = null;
            let serial = 0;
            let retryTimer = null;
            let retries = 0;
            let userHasTyped = false;
            let loadedOnce = false;
            const retryDelays = [1000, 3000, 7000];
            const cancelRetry = () => { if (retryTimer !== null) clearTimeout(retryTimer); retryTimer = null; };
            const retryInitial = () => {
                if (userHasTyped || search.value.trim() || page !== 1 || retries >= retryDelays.length) return;
                const delay = retryDelays[retries++];
                cancelRetry();
                retryTimer = setTimeout(() => { retryTimer = null; void load(); }, delay);
            };
            const status = msg => { if (estado) estado.textContent = msg; };
            const load = async () => {
                cancelRetry();
                const request = ++serial;
                if (controller) controller.abort();
                controller = new AbortController();
                el.disabled = true;
                previous.disabled = true; next.disabled = true;
                const lastValue = el.value;
                el.replaceChildren(new Option('Consultando catálogo...', ''));
                try {
                    const params = new URLSearchParams({ empresa, tipo: slot.tipo,
                        q: search.value.trim(), pagina: String(page),
                        tamanoPagina: String(pageSize) });
                    if (slot.ubicacion) params.set('ubicacion', slot.ubicacion);
                    const response = await fetch(`${url}?${params}`, {
                        credentials: 'same-origin', headers: { Accept: 'application/json' },
                        signal: controller.signal });
                    if (!response.ok) throw new Error(`HTTP ${response.status}`);
                    const data = await response.json();
                    if (!Array.isArray(data)) throw new Error('Respuesta inesperada del servidor');
                    if (request !== serial) return;
                    loaded = data.map(row => ({ code: texto(row.codigo), obj: parse(row) }));
                    loadedOnce = true;
                    el.replaceChildren(new Option(`-- Seleccionar ${slot.titulo} --`, ''));
                    for (const row of loaded) el.add(new Option(
                        `${label(slot, row.obj)} [${row.code}]`, row.code));
                    if (loaded.some(r => r.code === lastValue) && lastValue) el.value = lastValue;
                    el.disabled = loaded.length === 0;
                    if (loaded.length) retries = 0;
                    else retryInitial();
                    previous.disabled = page === 1;
                    next.disabled = loaded.length < pageSize;
                    status(loaded.length ? `Selecciona ${slot.titulo}; sus campos relacionados se completarán automáticamente. Página ${page}.`
                        : `No se encontraron registros para ${slot.titulo}. Puedes ajustar la búsqueda.`);
                } catch (err) {
                    if (err.name === 'AbortError') return;
                    if (request !== serial) return;
                    loaded = [];
                    el.replaceChildren(new Option('Catálogo no disponible: captura manual', ''));
                    status(`No se pudo consultar ${slot.titulo}; revisa la sincronización.`);
                    console.warn('Carta Porte SAP:', slot.tipo, err);
                    retryInitial();
                }
            };
            el.addEventListener('change', () => {
                const selected = loaded.find(r => r.code === el.value);
                if (!selected) return;
                applied(slot, selected.obj);
                status(`${slot.titulo.charAt(0).toUpperCase() + slot.titulo.slice(1)}: datos relacionados completados desde SAP. Verifica los datos antes de imprimir.`);
                // No asociar operador y vehiculo por coincidencia de nombre o DocEntry.
                // Solo una asignacion de SAP explicitamente comprobada permitiria esa seleccion.
            });
            search.addEventListener('input', () => {
                userHasTyped = true;
                cancelRetry();
                clearTimeout(timer);
                page = 1;
                timer = setTimeout(load, 300);
            });
            previous.addEventListener('click', () => { if (page > 1) { page--; void load(); } });
            next.addEventListener('click', () => { page++; void load(); });
            // Si se habia intentado cargar cuando la cache local aun estaba vacia,
            // una nueva apertura reintenta sin obligar a escribir.
            refreshers.push(() => {
                if (!loadedOnce || loaded.length === 0) {
                    retries = 0;
                    void load();
                }
            });
            void load();
        }
        const modal = document.getElementById('modalCaptura');
        if (modal) {
            const observer = new MutationObserver(() => {
                if (!modal.hidden) refreshers.forEach(refresh => refresh());
            });
            observer.observe(modal, { attributes: true, attributeFilter: ['hidden'] });
        }
    });
})();
