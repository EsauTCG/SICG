(() => {
    'use strict';
    const root = document.getElementById('destinosCatalogo');
    if (!root) return;
    const el = id => document.getElementById(id);
    const editor = new bootstrap.Modal(el('destinoEditor'));
    const historyModal = new bootstrap.Modal(el('destinosHistorialModal'));
    const mapaModal = new bootstrap.Modal(el('destinosMapaModal'));
    const tif = 'Ráfaga TIF';
    const escape = value => String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const number = value => value == null ? '—' : Number(value).toLocaleString('es-MX', { maximumFractionDigits: 6 });
    let registros = [], instalada = false, pagina = 1, historialPagina = 1, editando = null, guardando = false;
    let articulos = [], busquedaTimer, busquedaVersion = 0, listadoVersion = 0;
    let lugares = [], congelamientos = [], almacenes = [], mapa, mapaEditando = [], guardandoMapa = false;
    let almacenesPorId = new Map();

    async function request(url, body) {
        const options = { credentials: 'same-origin', cache: 'no-store', headers: { Accept: 'application/json' } };
        if (body !== undefined) {
            options.method = 'POST';
            options.headers['Content-Type'] = 'application/json';
            options.headers.RequestVerificationToken = root.querySelector('[name="__RequestVerificationToken"]').value;
            options.body = JSON.stringify(body);
        }
        const response = await fetch(url, options);
        if (!(response.headers.get('content-type') || '').includes('application/json')) throw new Error('La sesión o la respuesta no es válida. Actualiza la página.');
        const data = await response.json();
        if (!response.ok) throw new Error(data.mensaje || 'No se pudo completar la operación.');
        return data;
    }
    function mensaje(id, text, tipo = 'danger') {
        const node = el(id);
        node.textContent = text;
        node.className = `alert alert-${tipo}${text ? '' : ' d-none'}`;
    }
    function opciones(id, values, todos = false) {
        const select = el(id), previo = select.value;
        select.replaceChildren(...(todos ? [new Option('Todos', '')] : []), ...values.map(v => new Option(v, v)));
        if (values.includes(previo)) select.value = previo;
    }
    const lugaresDe = r => r?.congelamientos ?? [{ lugar: r?.seCongelaEn ?? tif, valor: r?.valor ?? 1, almacenIds: [] }];
    const almacenesDelLugar = lugar => mapa?.lugares.find(l => l.lugar === lugar)?.almacenIds.filter(id => almacenesPorId.has(id)) ?? [];
    const usaMapa = l => l.usarAlmacenesDelLugar ?? l.almacenIds.length === 0;
    const nuevoLugar = (lugar, valor) => ({ lugar, valor, almacenIds: [], usarAlmacenesDelLugar: true });
    const almacenesAplicables = (l, permitidos) => usaMapa(l) ? permitidos : l.almacenIds.filter(id => permitidos.includes(id));
    const nombreAlmacen = id => almacenesPorId.get(id) ? `${almacenesPorId.get(id)} (${id})` : `${id} (no disponible)`;
    const resumenAlmacenes = ids => ids.length ? ids.map(nombreAlmacen).join(' · ') : 'Sin almacén asignado';
    function lugaresEnTabla(r) {
        return lugaresDe(r).map(l => `<div><strong>${escape(l.lugar)}</strong> · ${l.lugar === tif ? 'Restante' : number(l.valor)}
            <span class="destino-almacenes-resumen">${escape(resumenAlmacenes(almacenesAplicables(l, almacenesDelLugar(l.lugar))))}</span></div>`).join('');
    }
    function pintar() {
        const q = el('destinosBusqueda').value.trim().toLocaleUpperCase('es-MX');
        const destino = el('destinosDestino').value;
        const rows = registros.filter(r => (el('destinosInactivos').checked || r.activo) &&
            (!destino || lugaresDe(r).some(l => l.lugar === destino)) &&
            `${r.sku} ${r.nombre} ${r.master}`.toLocaleUpperCase('es-MX').includes(q));
        pagina = Math.min(pagina, Math.max(1, Math.ceil(rows.length / 25)));
        const inicio = (pagina - 1) * 25;
        el('destinosFilas').innerHTML = rows.slice(inicio, inicio + 25).map(r => `<tr class="${r.activo ? '' : 'destinos-inactivo'}">
            <td><strong>${escape(r.sku)}</strong><span class="destinos-producto">${escape(r.nombre)}</span></td><td>${escape(r.master)}</td><td>${escape(r.seMandaP1)}</td><td>${lugaresEnTabla(r)}</td>
            <td class="destinos-numero">${number(r.produccionKgSemana)}</td><td class="destinos-numero">${number(r.ventaKgSemana)}</td><td>${r.activo ? 'Activo' : 'Inactivo'}</td>
            <td><button type="button" class="btn btn-sm btn-outline-primary" data-editar="${r.id}" ${instalada ? '' : 'disabled'} aria-label="Editar destino de ${escape(r.sku)}">Editar</button></td></tr>`).join('') || '<tr><td colspan="8" class="part-empty">No hay destinos con estos filtros.</td></tr>';
        el('destinosTotal').textContent = registros.filter(r => r.activo).length;
        el('destinosPagina').textContent = `${rows.length ? inicio + 1 : 0}–${Math.min(inicio + 25, rows.length)} de ${rows.length} registros`;
        el('destinosAnterior').disabled = pagina <= 1;
        el('destinosSiguiente').disabled = inicio + 25 >= rows.length;
    }
    async function cargar() {
        const version = ++listadoVersion;
        el('destinosActualizar').disabled = true;
        el('destinosNuevo').disabled = true;
        el('destinosConfigurar').disabled = true;
        mensaje('destinosMensaje', '');
        try {
            const data = await request(root.dataset.listado);
            if (version !== listadoVersion) return;
            registros = data.registros;
            instalada = data.almacenesInstalados;
            lugares = data.destinos;
            almacenes = data.almacenes;
            almacenesPorId = new Map(almacenes.map(w => [w.id, w.name]));
            mapa = data.mapa;
            opciones('destinosDestino', lugares, true);
            opciones('destinoP1', data.enviosP1);
            el('destinosInstalacion').textContent = data.instalada
                ? 'Modo consulta. Aplica PlanDiarioDestinos-Almacenes.sql para habilitar la edición.'
                : 'Modo consulta. Instala PlanDiarioDestinos-Instalacion.sql y luego PlanDiarioDestinos-Almacenes.sql.';
            el('destinosInstalacion').classList.toggle('d-none', instalada);
            el('destinosNuevo').disabled = !instalada;
            el('destinosConfigurar').disabled = !instalada;
            pintar();
        } catch (error) {
            instalada = false;
            pintar();
            mensaje('destinosMensaje', error.message);
        } finally { if (version === listadoVersion) el('destinosActualizar').disabled = false; }
    }
    const totalAsignado = () => congelamientos.filter(l => l.lugar !== tif)
        .reduce((total, l) => total + Math.round(Number(l.valor) * 1e6), 0);
    function pintarRestante() {
        const restante = el('destinoLugares').querySelector('[data-restante]');
        if (restante) restante.textContent = number(Math.max(0, 1 - totalAsignado() / 1e6));
    }
    function pintarLugares() {
        el('destinoAgregarLugar').disabled = congelamientos.length >= lugares.length;
        el('destinoLugares').innerHTML = congelamientos.map((l, i) => {
            const opcionesLugar = lugares.filter(nombre => nombre === l.lugar || !congelamientos.some(c => c.lugar === nombre));
            const permitidos = almacenesDelLugar(l.lugar);
            const sinCatalogo = usaMapa(l) ? [] : l.almacenIds.filter(id => !almacenesPorId.has(id));
            const ids = [...permitidos, ...sinCatalogo];
            const seleccion = [...almacenesAplicables(l, permitidos), ...sinCatalogo];
            return `<div class="destino-lugar">
                <div class="row g-2 align-items-end">
                    <div class="col-sm"><label class="form-label" for="destinoLugar-${i}">Se congela en</label>
                        <select class="form-select" id="destinoLugar-${i}" data-lugar="${i}">${opcionesLugar.map(nombre =>
                            `<option${nombre === l.lugar ? ' selected' : ''}>${escape(nombre)}</option>`).join('')}</select></div>
                    <div class="col-sm">${l.lugar === tif
                        ? '<span class="form-label d-block">Restante</span><strong data-restante></strong>'
                        : `<label class="form-label" for="destinoValor-${i}">Valor de distribución</label>
                           <input class="form-control" id="destinoValor-${i}" data-valor="${i}" value="${escape(l.valor)}" type="number" min="0" max="1" step="0.000001" required />`}</div>
                    ${congelamientos.length > 1 ? `<div class="col-auto"><button type="button" class="btn btn-outline-secondary" data-quitar="${i}" aria-label="Quitar ${escape(l.lugar)}">Quitar</button></div>` : ''}
                </div>
                <fieldset class="mt-2"><legend class="fs-6 mb-0">Almacenes reales para ${escape(l.lugar)}</legend>
                    <div class="form-check mt-1"><input type="checkbox" class="form-check-input" id="destinoTodos-${i}" data-usar-mapa="${i}" ${usaMapa(l) ? 'checked' : ''} />
                        <label class="form-check-label" for="destinoTodos-${i}">Usar todos los almacenes habilitados para este lugar</label></div>
                    ${ids.length ? `<div class="destino-almacenes">${ids.map((id, n) =>
                        `<div class="form-check"><input type="checkbox" class="form-check-input" id="destinoAlmacen-${i}-${n}" data-almacen="${escape(id)}" data-fila="${i}" ${seleccion.includes(id) ? 'checked' : ''} />
                        <label class="form-check-label" for="destinoAlmacen-${i}-${n}">${escape(nombreAlmacen(id))}${permitidos.includes(id) ? '' : ' · Quita esta selección'}</label></div>`).join('')}</div>`
                        : '<p class="part-help mb-0">Sin almacenes habilitados para este lugar.</p>'}
                </fieldset>
            </div>`;
        }).join('');
        pintarRestante();
    }
    const cambiarAlmacen = (seleccion, id, activo) => activo
        ? [...new Set([...seleccion, id])]
        : seleccion.filter(x => x !== id);
    el('destinoLugares').addEventListener('input', ({ target }) => {
        if (target.dataset.valor === undefined) return;
        congelamientos[Number(target.dataset.valor)].valor = target.value;
        pintarRestante();
    });
    el('destinoLugares').addEventListener('change', ({ target }) => {
        const { lugar, fila, almacen, usarMapa } = target.dataset;
        if (lugar !== undefined) {
            congelamientos[Number(lugar)] = nuevoLugar(target.value, congelamientos.length === 1 ? 1 : 0);
            pintarLugares();
            document.getElementById(`destinoLugar-${lugar}`)?.focus();
        }
        if (usarMapa !== undefined) {
            const l = congelamientos[Number(usarMapa)];
            l.almacenIds = target.checked ? [] : [...almacenesDelLugar(l.lugar)];
            l.usarAlmacenesDelLugar = target.checked;
            pintarLugares();
            el(`destinoTodos-${usarMapa}`)?.focus();
        }
        if (almacen !== undefined) {
            const l = congelamientos[Number(fila)];
            if (usaMapa(l)) {
                l.almacenIds = [...almacenesDelLugar(l.lugar)];
                l.usarAlmacenesDelLugar = false;
                const todos = el(`destinoTodos-${fila}`);
                if (todos) todos.checked = false;
            }
            l.almacenIds = cambiarAlmacen(l.almacenIds, almacen, target.checked);
        }
    });
    el('destinoLugares').addEventListener('click', ({ target }) => {
        const boton = target.closest('[data-quitar]');
        if (!boton || congelamientos.length <= 1) return;
        congelamientos.splice(Number(boton.dataset.quitar), 1);
        pintarLugares();
        el('destinoAgregarLugar').focus();
    });
    el('destinoAgregarLugar').addEventListener('click', () => {
        const lugar = lugares.find(nombre => !congelamientos.some(c => c.lugar === nombre));
        if (!lugar) return;
        congelamientos.push(nuevoLugar(lugar, 0));
        pintarLugares();
        document.getElementById(`destinoLugar-${congelamientos.length - 1}`)?.focus();
    });
    function abrir(registro) {
        if (!instalada || guardando) return;
        editando = registro || { id: 0, version: '' };
        clearTimeout(busquedaTimer); busquedaVersion++; articulos = []; el('destinoArticulos').replaceChildren();
        el('destinoBusquedaAyuda').textContent = 'Busca en SIGO por código o nombre, o captura el SKU y su descripción.';
        el('destinoTitulo').textContent = registro ? `Editar destino · ${registro.sku}` : 'Agregar destino por SKU';
        const valores = { destinoSku: registro?.sku || '', destinoNombre: registro?.nombre || '', destinoMaster: registro?.master || '', destinoP1: registro?.seMandaP1 || 'No', destinoProduccion: registro?.produccionKgSemana ?? '', destinoVenta: registro?.ventaKgSemana ?? '' };
        Object.entries(valores).forEach(([id, value]) => { el(id).value = value; });
        el('destinoActivo').checked = registro?.activo ?? true;
        congelamientos = lugaresDe(registro).map(l => ({ ...l, almacenIds: [...l.almacenIds], usarAlmacenesDelLugar: usaMapa(l) }));
        pintarLugares();
        mensaje('destinoError', ''); editor.show();
    }
    el('destinoFormulario').addEventListener('submit', async event => {
        event.preventDefault();
        if (guardando || !instalada || !el('destinoFormulario').reportValidity()) return;
        if (totalAsignado() > 1e6) {
            mensaje('destinoError', 'La suma de las proporciones no puede superar 1 (100%).');
            return;
        }
        const rutas = congelamientos.map(l => ({ ...l, valor: l.lugar === tif && congelamientos.length > 1
            ? (1e6 - totalAsignado()) / 1e6
            : Number(l.valor) }));
        const input = {
            id: editando.id, version: editando.version,
            sku: el('destinoSku').value, nombre: el('destinoNombre').value, master: el('destinoMaster').value,
            seMandaP1: el('destinoP1').value, seCongelaEn: rutas[0].lugar, valor: rutas[0].valor,
            produccionKgSemana: el('destinoProduccion').value === '' ? null : Number(el('destinoProduccion').value),
            ventaKgSemana: el('destinoVenta').value === '' ? null : Number(el('destinoVenta').value),
            activo: el('destinoActivo').checked, congelamientos: rutas
        };
        guardando = true; el('destinoGuardar').disabled = true; mensaje('destinoError', '');
        try {
            const data = await request(root.dataset.guardar, input);
            guardando = false; editor.hide(); await cargar();
            if (instalada) mensaje('destinosMensaje', data.mensaje, 'success');
        } catch (error) { mensaje('destinoError', error.message); }
        finally { guardando = false; el('destinoGuardar').disabled = false; }
    });
    el('destinoEditor').addEventListener('hide.bs.modal', event => { if (guardando) event.preventDefault(); });
    function pintarMapaFilas() {
        el('destinosMapaFilas').innerHTML = almacenes.map(w => `<tr><th scope="row">${escape(nombreAlmacen(w.id))}</th>
            ${mapaEditando.map((l, i) => `<td><input class="form-check-input" type="checkbox" data-ubicacion="${i}" data-almacen="${escape(w.id)}"
                aria-label="${escape(w.name)} en ${escape(l.lugar)}" ${l.almacenIds.includes(w.id) ? 'checked' : ''} /></td>`).join('')}</tr>`).join('');
    }
    el('destinosConfigurar').addEventListener('click', () => {
        if (!instalada || guardandoMapa) return;
        mapaEditando = lugares.map(lugar => ({ lugar, almacenIds: [...almacenesDelLugar(lugar)] }));
        el('destinosMapaAyuda').textContent = `${mapa.version ? '' : 'Esta es la asignación inicial provisional. '}Los cambios se aplican al guardar. Los SKU que usan todos los almacenes del lugar siguen este mapa.`;
        el('destinosMapaColumnas').innerHTML = `<tr><th scope="col">Almacén</th>${lugares.map((l, i) => `<th scope="col">${escape(l)}
            <div class="d-flex flex-wrap justify-content-center gap-1 mt-1">
                <button type="button" class="btn btn-sm btn-outline-primary" data-mapa-columna="${i}" data-marcar="true" aria-label="Marcar todos los almacenes de ${escape(l)}">Todos</button>
                <button type="button" class="btn btn-sm btn-outline-secondary" data-mapa-columna="${i}" data-marcar="false" aria-label="Quitar todos los almacenes de ${escape(l)}">Ninguno</button>
            </div></th>`).join('')}</tr>`;
        pintarMapaFilas();
        mensaje('destinosMapaError', '');
        mapaModal.show();
    });
    el('destinosMapaColumnas').addEventListener('click', ({ target }) => {
        const boton = target.closest('[data-mapa-columna]');
        if (!boton || guardandoMapa) return;
        const l = mapaEditando[Number(boton.dataset.mapaColumna)];
        l.almacenIds = boton.dataset.marcar === 'true' ? almacenes.map(w => w.id) : [];
        pintarMapaFilas();
    });
    el('destinosMapaFilas').addEventListener('change', ({ target }) => {
        const { ubicacion, almacen } = target.dataset;
        if (ubicacion === undefined) return;
        const l = mapaEditando[Number(ubicacion)];
        l.almacenIds = cambiarAlmacen(l.almacenIds, almacen, target.checked);
    });
    el('destinosMapaFormulario').addEventListener('submit', async event => {
        event.preventDefault();
        if (!instalada || guardandoMapa) return;
        guardandoMapa = true;
        el('destinosMapaGuardar').disabled = true;
        mensaje('destinosMapaError', '');
        try {
            const data = await request(root.dataset.guardarMapa, { version: mapa.version, lugares: mapaEditando });
            guardandoMapa = false;
            mapaModal.hide();
            await cargar();
            if (instalada) mensaje('destinosMensaje', data.mensaje, 'success');
        } catch (error) { mensaje('destinosMapaError', error.message); }
        finally {
            guardandoMapa = false;
            el('destinosMapaGuardar').disabled = false;
        }
    });
    el('destinosMapaModal').addEventListener('hide.bs.modal', event => { if (guardandoMapa) event.preventDefault(); });
    el('destinoSku').addEventListener('input', () => {
        const q = el('destinoSku').value.trim();
        const elegido = articulos.find(a => a.sku.toUpperCase() === q.toUpperCase());
        clearTimeout(busquedaTimer);
        const version = ++busquedaVersion;
        if (elegido) { el('destinoNombre').value = elegido.nombre || ''; el('destinoMaster').value = elegido.master || ''; return; }
        if (q.length < 2) { articulos = []; el('destinoArticulos').replaceChildren(); return; }
        busquedaTimer = setTimeout(async () => {
            try {
                const data = await request(`${root.dataset.articulos}?busqueda=${encodeURIComponent(q)}`);
                if (version !== busquedaVersion) return;
                articulos = data;
                el('destinoArticulos').replaceChildren(...data.map(a => new Option(`${a.nombre || ''} · ${a.master || ''}`, a.sku)));
                el('destinoBusquedaAyuda').textContent = data.length ? 'Selecciona un SKU para completar producto y máster.' : 'Sin coincidencias. Puedes capturar el SKU y su descripción.';
            } catch (error) { if (version === busquedaVersion) el('destinoBusquedaAyuda').textContent = `${error.message} Puedes capturar los datos manualmente.`; }
        }, 250);
    });
    const resumen = json => {
        if (!json) return 'Sin registro anterior';
        const r = JSON.parse(json);
        const lineas = (lista, porSku) => lista.map(l => {
            const almacen = porSku && l.UsarAlmacenesDelLugar === true
                ? 'Todos los almacenes habilitados del lugar' : resumenAlmacenes(l.AlmacenIds);
            return `${l.Lugar}${l.Valor != null ? ` · ${number(l.Valor)}` : ''}: ${almacen}`;
        }).join('\n');
        if (Array.isArray(r)) return lineas(r, false);
        const detalle = r.Congelamientos ? lineas(r.Congelamientos, true) : `Se congela en: ${r.SeCongelaEn}\nValor: ${number(r.Valor)}`;
        return `${r.Sku} · ${r.Nombre}\nMáster: ${r.Master}\nSe manda a P1: ${r.SeMandaP1}\n${detalle}\nProducción kg/semana: ${number(r.ProduccionKgSemana)} · Venta kg/semana: ${number(r.VentaKgSemana)}\n${r.Activo ? 'Activo' : 'Inactivo'}`;
    };
    async function historial() {
        el('destinosHistorialAnterior').disabled = true; el('destinosHistorialSiguiente').disabled = true;
        el('destinosHistorialContenido').textContent = 'Cargando historial…';
        try {
            const rows = await request(`${root.dataset.historial}?pagina=${historialPagina}`);
            el('destinosHistorialContenido').innerHTML = rows.map(r => `<article class="border rounded p-3 mb-2"><strong>${escape(r.accion === 'Mapa de almacenes' ? 'Almacenes por lugar' : `${r.sku} · ${r.accion}`)}</strong><p>${escape(r.usuario)} · ${escape(r.fecha?.replace('T', ' '))}</p><details><summary>Ver valores anteriores y guardados</summary><h6 class="mt-2">Antes</h6><div class="destinos-historial-detalle">${escape(resumen(r.datosAntes))}</div><h6>Después</h6><div class="destinos-historial-detalle">${escape(resumen(r.datosDespues))}</div></details></article>`).join('') || '<p>No hay cambios en esta página.</p>';
            el('destinosHistorialPagina').textContent = `Página ${historialPagina}`;
            el('destinosHistorialAnterior').disabled = historialPagina <= 1;
            el('destinosHistorialSiguiente').disabled = rows.length < 25;
        } catch (error) { el('destinosHistorialContenido').textContent = error.message; }
    }
    el('destinosFilas').addEventListener('click', event => { const button = event.target.closest('[data-editar]'); if (button) abrir(registros.find(r => String(r.id) === button.dataset.editar)); });
    el('destinosNuevo').addEventListener('click', () => abrir(null));
    el('destinosActualizar').addEventListener('click', cargar);
    el('destinosFiltros').addEventListener('submit', event => { event.preventDefault(); pagina = 1; pintar(); });
    ['destinosBusqueda', 'destinosDestino', 'destinosInactivos'].forEach(id => el(id).addEventListener(id === 'destinosBusqueda' ? 'input' : 'change', () => { pagina = 1; pintar(); }));
    el('destinosAnterior').addEventListener('click', () => { pagina--; pintar(); });
    el('destinosSiguiente').addEventListener('click', () => { pagina++; pintar(); });
    el('destinosHistorial').addEventListener('click', () => { historialPagina = 1; historyModal.show(); historial(); });
    el('destinosHistorialAnterior').addEventListener('click', () => { historialPagina--; historial(); });
    el('destinosHistorialSiguiente').addEventListener('click', () => { historialPagina++; historial(); });
    cargar();
})();
