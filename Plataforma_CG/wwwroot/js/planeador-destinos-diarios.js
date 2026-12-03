(() => {
    'use strict';
    const el = id => document.getElementById(id);
    const root = el('publicacionDestinos');
    if (!root) return;
    const maquila = root.dataset.maquila === 'true';
    const accionPublicar = maquila ? 'Publicar Maquila' : 'Publicar destinos del día';
    const filtros = el('destinosDiaFiltros');
    const mostrar = (id, visible) => el(id).classList.toggle('d-none', !visible);
    const kilos = new Intl.NumberFormat('es-MX', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const porcentaje = new Intl.NumberFormat('es-MX', { style: 'percent', maximumFractionDigits: 4 });
    const fechaPublicada = new Intl.DateTimeFormat('es-MX', { dateStyle: 'short', timeStyle: 'short', timeZone: 'America/Mexico_City' });
    let previa = null;
    let dia = null;
    let consulta = 0;
    let lectura = 0;
    let guardando = false;
    let guardandoAgregado = false;

    function mensaje(texto, tipo = 'danger') {
        const aviso = el('destinosDiaMensaje');
        aviso.textContent = texto;
        aviso.className = texto ? `alert alert-${tipo}` : 'alert d-none';
    }

    async function datos(url, body) {
        const opciones = { cache: 'no-store', credentials: 'same-origin', headers: { Accept: 'application/json' } };
        if (body) {
            opciones.method = 'POST';
            opciones.headers['Content-Type'] = 'application/json';
            opciones.headers.RequestVerificationToken = root.querySelector('[name="__RequestVerificationToken"]').value;
            opciones.body = JSON.stringify(body);
        }
        const respuesta = await fetch(url, opciones);
        const data = await respuesta.json().catch(() => null);
        if (!respuesta.ok || !data) {
            const error = new Error(data?.mensaje || (respuesta.status === 401
                ? 'Inicia sesión en SIGO para consultar o publicar los destinos.'
                : 'No se pudo completar la consulta de destinos.'));
            error.status = respuesta.status;
            throw error;
        }
        return data;
    }

    function url(base, seleccion, revision) {
        const parametros = new URLSearchParams(seleccion);
        if (revision) parametros.set('revision', revision);
        return `${base}?${parametros}`;
    }

    function pintarFilas(id, destinos) {
        const filas = destinos.map(d => {
            const tr = document.createElement('tr');
            [d.sku, d.master || '—', d.lugarCongelamiento, d.cedisReales.join(', ') || 'Sin asignar',
                porcentaje.format(d.valorDistribucion), kilos.format(d.kilos)].forEach((valor, i) => {
                const td = document.createElement('td');
                if (i > 3) td.className = 'text-end';
                td.textContent = valor;
                tr.append(td);
            });
            return tr;
        });
        el(id).replaceChildren(...filas);
    }

    function pintarPrevia(vista) {
        const extras = vista.kilosAgregadosJson > 0 ? ` · ${kilos.format(vista.kilosAgregadosJson)} kg de Agregados JSON` : '';
        const texto = `${kilos.format(vista.contenido.totalKilos)} kg para publicar · ${vista.contenido.destinos.length} filas${extras}`;
        const copias = vista.replicasPendientes ?? [];
        let estado = '';
        if (copias.length) estado = ` · Copias pendientes en ${copias.join(' y ')}`;
        else if (vista.coincideConPublicacion) estado = ' · Ya publicado';
        else if (vista.revisionVigente > 0) estado = ' · Hay cambios por publicar';
        el('destinosDiaTotal').textContent = texto + estado;
        pintarFilas('destinosDiaFilas', vista.contenido.destinos);
        el('destinosDiaPendientesLista').replaceChildren(...vista.pendientes.map(p => {
            const li = document.createElement('li');
            li.textContent = [p.sku, p.lugarCongelamiento, p.mensaje].filter(Boolean).join(' · ');
            return li;
        }));
        mostrar('destinosDiaPendientes', vista.pendientes.length > 0);
        mostrar('destinosDiaPrevia', true);
        const boton = el('destinosDiaPublicar');
        boton.textContent = copias.length ? 'Reintentar copias' : vista.revisionVigente > 0 ? 'Actualizar publicación' : accionPublicar;
        boton.disabled = vista.pendientes.length > 0 || (vista.coincideConPublicacion && !copias.length);
    }

    async function verPublicacion(seleccion, versionConsulta, revision) {
        const versionLectura = ++lectura;
        const vigente = () => versionConsulta === consulta && versionLectura === lectura;
        mostrar('destinosDiaPublicado', true);
        mostrar('destinosDiaDetalle', false);
        mostrar('destinosDiaDescargar', false);
        mostrar('destinosDiaTablaPublicada', false);
        el('destinosDiaEstado').textContent = 'Buscando la publicación…';
        el('destinosDiaCargarRevision').disabled = true;
        try {
            const publicada = await datos(url(root.dataset.consultar, seleccion, revision));
            if (!vigente()) return;
            el('destinosDiaRevision').value = publicada.revision;
            if (!revision) el('destinosDiaRevision').max = publicada.revision;
            el('destinosDiaEstado').textContent = `Revisión ${publicada.revision} · ${kilos.format(publicada.totalKilos)} kg · Publicada el ${fechaPublicada.format(new Date(publicada.publicadoEnUtc))}`;
            pintarFilas('destinosDiaFilasPublicadas', publicada.destinos);
            el('destinosDiaJson').textContent = JSON.stringify(publicada, null, 2);
            const descarga = el('destinosDiaDescargar');
            descarga.href = url(root.dataset.consultar, seleccion, publicada.revision);
            descarga.download = `destinos-${seleccion.tipoPlan}-${seleccion.fecha}-r${publicada.revision}.json`;
            mostrar('destinosDiaVersiones', true);
            mostrar('destinosDiaDetalle', true);
            mostrar('destinosDiaDescargar', true);
            mostrar('destinosDiaTablaPublicada', true);
        } catch (error) {
            if (!vigente()) return;
            el('destinosDiaEstado').textContent = error.status === 404 && !revision
                ? 'Este día todavía no tiene destinos publicados.'
                : error.message;
            if (!revision) mostrar('destinosDiaVersiones', false);
        } finally {
            if (vigente()) el('destinosDiaCargarRevision').disabled = false;
        }
    }

    async function consultar() {
        const version = ++consulta;
        previa = null;
        dia = { fecha: el('destinosDiaFecha').value, tipoPlan: el('destinosDiaTipo').value };
        mostrar('destinosDiaPrevia', false);
        mostrar('destinosDiaVersiones', false);
        mensaje(maquila ? 'Consultando los destinos de Maquila…' : 'Consultando el plan guardado…', 'info');
        const publicacion = verPublicacion(dia, version);
        try {
            const vista = await datos(url(root.dataset.previa, dia));
            if (version !== consulta) return;
            previa = vista;
            mensaje('');
            pintarPrevia(vista);
        } catch (error) {
            if (version === consulta) mensaje(error.message);
        } finally { await publicacion; }
    }

    filtros.addEventListener('submit', event => {
        event.preventDefault();
        if (!guardando && filtros.reportValidity()) consultar();
    });
    filtros.addEventListener('change', () => {
        consulta++;
        previa = dia = null;
        mostrar('destinosDiaPrevia', false);
        mostrar('destinosDiaPublicado', false);
        mensaje('');
    });
    el('destinosDiaVersiones').addEventListener('submit', event => {
        event.preventDefault();
        if (dia && event.currentTarget.reportValidity())
            verPublicacion(dia, consulta, el('destinosDiaRevision').value);
    });
    el('destinosDiaPublicar').addEventListener('click', async () => {
        if (!previa || guardando || guardandoAgregado || previa.pendientes.length
            || (previa.coincideConPublicacion && !previa.replicasPendientes?.length)) return;
        guardando = true;
        pintarSeleccionAgregados();
        const boton = el('destinosDiaPublicar');
        boton.disabled = true;
        ['destinosDiaFecha', 'destinosDiaTipo', 'destinosDiaConsultar'].forEach(id => { el(id).disabled = true; });
        try {
            const { huella, revisionVigente, publicadoEnUtc } = previa;
            const result = await datos(root.dataset.publicar, { ...dia, huella, revisionVigente, publicadoEnUtc });
            await consultar();
            const confirmacion = revisionVigente > 0 ? 'Publicación actualizada correctamente.' : 'Destinos publicados correctamente.';
            mensaje(result.yaPublicado ? 'Copias actualizadas correctamente.' : confirmacion, 'success');
        } catch (error) {
            if (error.status === 409) previa = null;
            boton.disabled = !previa;
            mensaje(error.message);
        } finally {
            guardando = false;
            pintarSeleccionAgregados();
            ['destinosDiaFecha', 'destinosDiaTipo', 'destinosDiaConsultar'].forEach(id => { el(id).disabled = false; });
        }
    });

    const tif = 'Ráfaga TIF';
    const editor = new bootstrap.Modal(el('agregadosJsonEditor'));
    const formulario = el('agregadosJsonFormulario');
    const resultados = el('agregadosJsonResultados');
    const filasCapturas = el('agregadosJsonCapturasFilas');
    const tablaAgregados = el('agregadosJsonTabla');
    const filasAgregados = el('agregadosJsonFilas');
    const seleccionarTodosAgregados = el('agregadosJsonSeleccionarTodos');
    const eliminarSeleccionados = el('agregadosJsonEliminarSeleccionados');
    const capturas = new Map();
    let configuracion, editando, detalle, articulos = [];
    let busqueda = 0, esperaBusqueda;

    function aviso(id, texto, tipo = 'danger') {
        el(id).textContent = texto;
        el(id).className = texto ? `alert alert-${tipo}` : 'alert d-none';
    }

    const permitido = lugar => configuracion.mapa.lugares.find(l => l.lugar === lugar)?.almacenIds
        .filter(id => configuracion.almacenes.some(w => w.id === id)) ?? [];
    const usaMapa = lugar => lugar.usarAlmacenesDelLugar ?? lugar.almacenIds.length === 0;
    const almacenesSeleccionados = lugar => usaMapa(lugar) ? permitido(lugar.lugar) : lugar.almacenIds;
    const nuevoLugar = (lugar, valor) => ({ lugar, valor, usarAlmacenesDelLugar: true, almacenIds: [] });

    const marcasAgregados = () => [...filasAgregados.querySelectorAll('input[data-version]')];

    function pintarSeleccionAgregados() {
        const marcas = marcasAgregados();
        const cantidad = marcas.filter(marca => marca.checked).length;
        seleccionarTodosAgregados.disabled = marcas.length === 0;
        seleccionarTodosAgregados.checked = cantidad > 0 && cantidad === marcas.length;
        seleccionarTodosAgregados.indeterminate = cantidad > 0 && cantidad < marcas.length;
        eliminarSeleccionados.disabled = cantidad === 0 || guardando || guardandoAgregado;
        eliminarSeleccionados.textContent = cantidad ? `Eliminar seleccionados (${cantidad})` : 'Eliminar seleccionados';
    }

    function pintarAgregados(registros) {
        filasAgregados.replaceChildren(...registros.map(r => {
            const tr = document.createElement('tr');
            const marca = document.createElement('input');
            marca.type = 'checkbox';
            marca.className = 'form-check-input m-0';
            marca.value = r.sku;
            marca.dataset.version = r.version;
            marca.setAttribute('aria-label', `Seleccionar SKU ${r.sku}`);
            const seleccion = tr.insertCell();
            seleccion.className = 'text-center';
            seleccion.append(marca);

            const rutas = r.congelamientos.map(l => {
                const cedis = permitido(l.lugar).filter(id => almacenesSeleccionados(l).includes(id)).join(', ');
                return `${l.lugar} (${porcentaje.format(l.valor)}) · ${cedis || 'Sin asignar'}`;
            });
            [`${r.sku} · ${r.nombre || '—'}`, r.master || '—', rutas.join('\n'), kilos.format(r.kilos), r.activo ? 'Activo' : 'Inactivo']
                .forEach((valor, i) => {
                    const td = document.createElement('td');
                    if (i === 2) td.className = 'agregados-json-rutas';
                    if (i === 3) td.className = 'text-end';
                    td.textContent = valor;
                    tr.append(td);
                });
            const acciones = document.createElement('td');
            if (r.activo) {
                const editar = document.createElement('button');
                editar.type = 'button';
                editar.className = 'btn btn-sm btn-outline-primary me-1 my-1';
                editar.textContent = 'Editar';
                editar.addEventListener('click', () => abrirAgregado(r));
                acciones.append(editar);
            }
            const eliminar = document.createElement('button');
            eliminar.type = 'button';
            eliminar.className = 'btn btn-sm btn-outline-danger my-1';
            eliminar.textContent = 'Eliminar';
            eliminar.setAttribute('aria-label', `Eliminar agregado ${r.sku}`);
            eliminar.addEventListener('click', () => eliminarAgregados([r]));
            acciones.append(eliminar);
            tr.append(acciones);
            return tr;
        }));
        pintarSeleccionAgregados();
    }

    async function cargarAgregados(confirmacion = '') {
        const recargar = el('agregadosJsonRecargar');
        if (recargar.disabled) return;
        configuracion = null;
        recargar.disabled = el('agregadosJsonNuevo').disabled = true;
        mostrar('agregadosJsonTabla', false);
        filasAgregados.replaceChildren();
        pintarSeleccionAgregados();
        try {
            configuracion = await datos(root.dataset.agregados);
            if (!configuracion.habilitado) {
                aviso('agregadosJsonMensaje', configuracion.mensaje, 'warning');
                return;
            }
            const registros = configuracion.registros;
            pintarAgregados(registros);
            mostrar('agregadosJsonTabla', registros.length > 0);
            aviso('agregadosJsonMensaje', confirmacion || (registros.length ? '' : 'Todavía no hay SKU agregados.'), confirmacion ? 'success' : 'info');
            el('agregadosJsonNuevo').disabled = false;
        } catch (error) { aviso('agregadosJsonMensaje', error.message); }
        finally { recargar.disabled = false; }
    }

    function pintarRestante() {
        const label = el('agregadosJsonLugares').querySelector('[data-restante]:not(.d-none)');
        if (!label) return;
        const usado = detalle.congelamientos.filter(l => l.lugar !== tif).reduce((total, l) => total + Number(l.valor), 0);
        label.textContent = `Restante para Ráfaga TIF · ${porcentaje.format(Math.max(0, 1 - usado))}`;
    }

    function pintarLugares() {
        const plantilla = el('agregadosJsonLugarPlantilla').content.firstElementChild;
        const lugaresCapturados = detalle.congelamientos;
        el('agregadosJsonAgregarLugar').disabled = lugaresCapturados.length === configuracion.lugares.length;
        const secciones = lugaresCapturados.map((lugar, i) => {
            const fila = plantilla.cloneNode(true);
            const campo = selector => fila.querySelector(selector);
            campo('[data-titulo]').textContent = lugar.lugar;
            const select = campo('[data-lugar]');
            const opciones = configuracion.lugares.filter(nombre => nombre === lugar.lugar || !lugaresCapturados.some(l => l.lugar === nombre));
            select.replaceChildren(...opciones.map(nombre => new Option(nombre, nombre)));
            select.value = lugar.lugar;
            select.addEventListener('change', () => {
                lugaresCapturados[i] = nuevoLugar(select.value, lugar.lugar === tif && lugaresCapturados.length > 1 ? 0 : lugar.valor);
                pintarLugares();
                el('agregadosJsonLugares').children[i].querySelector('[data-lugar]').focus();
            });
            const valor = campo('[data-valor]');
            valor.value = lugar.valor;
            valor.disabled = lugar.lugar === tif;
            valor.required = lugar.lugar !== tif;
            campo('[data-distribucion]').classList.toggle('d-none', valor.disabled);
            campo('[data-restante]').classList.toggle('d-none', !valor.disabled);
            valor.addEventListener('input', () => {
                lugar.valor = valor.value;
                pintarRestante();
            });
            const quitar = campo('[data-quitar]');
            quitar.hidden = lugaresCapturados.length === 1;
            quitar.addEventListener('click', () => {
                lugaresCapturados.splice(i, 1);
                pintarLugares();
                el('agregadosJsonAgregarLugar').focus();
            });
            const todos = campo('[data-todos]');
            const disponibles = configuracion.almacenes.filter(w => permitido(lugar.lugar).includes(w.id));
            const ids = disponibles.map(w => w.id);
            const lista = campo('[data-almacenes]');
            const pintarAlmacenes = () => {
                todos.checked = usaMapa(lugar);
                const seleccionados = almacenesSeleccionados(lugar);
                const retirados = todos.checked ? [] : lugar.almacenIds.filter(id => !configuracion.almacenes.some(w => w.id === id));
                const opcionesAlmacen = [...disponibles, ...retirados.map(id => ({ id, name: 'Almacén no disponible' }))];
                lista.replaceChildren(...opcionesAlmacen.map(w => {
                    const label = document.createElement('label');
                    label.className = 'form-check mb-0';
                    const checkbox = document.createElement('input');
                    checkbox.type = 'checkbox';
                    checkbox.className = 'form-check-input';
                    checkbox.checked = seleccionados.includes(w.id);
                    checkbox.addEventListener('change', () => {
                        if (usaMapa(lugar)) lugar.almacenIds = [...ids];
                        lugar.usarAlmacenesDelLugar = todos.checked = false;
                        lugar.almacenIds = checkbox.checked ? [...new Set([...lugar.almacenIds, w.id])] : lugar.almacenIds.filter(id => id !== w.id);
                    });
                    label.append(checkbox, ` ${w.name} (${w.id})`);
                    return label;
                }));
                if (!opcionesAlmacen.length) lista.textContent = 'Sin almacenes habilitados para este lugar.';
            };
            todos.addEventListener('change', () => {
                lugar.usarAlmacenesDelLugar = todos.checked;
                lugar.almacenIds = todos.checked ? [] : [...ids];
                pintarAlmacenes();
            });
            pintarAlmacenes();
            return fila;
        });
        el('agregadosJsonLugares').replaceChildren(...secciones);
        pintarRestante();
        const campoRapido = [...filasCapturas.querySelectorAll('[data-captura-lugar]')].find(c => c.dataset.capturaLugar === detalle.sku);
        if (campoRapido) pintarOpcionesLugar(campoRapido, detalle);
    }

    function abrirDetalle(captura) {
        detalle = captura;
        el('agregadosJsonDetalleTitulo').textContent = `Lugares y CEDIS de ${captura.sku}`;
        mostrar('agregadosJsonDetalle', true);
        pintarLugares();
    }

    function cerrarDetalle() {
        detalle = null;
        mostrar('agregadosJsonDetalle', false);
        el('agregadosJsonLugares').replaceChildren();
    }

    function pintarOpcionesLugar(campo, captura) {
        const opciones = configuracion.lugares.map(lugar => new Option(lugar, lugar));
        if (captura.congelamientos.length > 1) {
            const varios = new Option('Varios lugares', '');
            varios.disabled = true;
            opciones.unshift(varios);
        }
        campo.replaceChildren(...opciones);
        campo.value = captura.congelamientos.length === 1 ? captura.congelamientos[0].lugar : '';
    }

    function asignarLugar(captura, lugar) {
        if (captura.congelamientos.length === 1 && captura.congelamientos[0].lugar === lugar) return;
        captura.congelamientos = [nuevoLugar(lugar, 1)];
        if (detalle === captura) pintarLugares();
    }

    function pintarCapturas() {
        const cantidad = capturas.size;
        mostrar('agregadosJsonCapturas', cantidad > 0);
        mostrar('agregadosJsonSeleccionVacia', cantidad === 0);
        el('agregadosJsonCantidad').textContent = cantidad ? `${cantidad} SKU` : '';
        el('agregadosJsonGuardar').disabled = !editando && cantidad === 0;
        filasCapturas.replaceChildren(...Array.from(capturas.values(), captura => {
            const fila = document.createElement('tr');
            const producto = fila.insertCell();
            const sku = document.createElement('strong');
            sku.textContent = captura.sku;
            const nombre = document.createElement('div');
            nombre.className = 'small text-break';
            nombre.textContent = captura.nombre || '—';
            producto.append(sku, nombre);

            const kilos = document.createElement('input');
            kilos.className = 'form-control form-control-sm agregados-json-captura-kilos';
            kilos.type = 'number';
            kilos.min = '0.01';
            kilos.max = '999999999999.99';
            kilos.step = '0.01';
            kilos.required = true;
            kilos.dataset.capturaKilos = '';
            kilos.setAttribute('aria-label', `Kilos finales de ${captura.sku}`);
            kilos.value = captura.kilos;
            kilos.addEventListener('input', () => { captura.kilos = kilos.value; });
            fila.insertCell().append(kilos);

            const lugar = document.createElement('select');
            lugar.className = 'form-select form-select-sm agregados-json-captura-lugar';
            lugar.dataset.capturaLugar = captura.sku;
            lugar.setAttribute('aria-label', `Lugar de congelamiento de ${captura.sku}`);
            pintarOpcionesLugar(lugar, captura);
            lugar.addEventListener('change', () => {
                asignarLugar(captura, lugar.value);
                pintarOpcionesLugar(lugar, captura);
            });
            fila.insertCell().append(lugar);

            const botones = fila.insertCell();
            botones.className = 'agregados-json-captura-acciones';
            const detalleBtn = document.createElement('button');
            detalleBtn.type = 'button';
            detalleBtn.className = 'btn btn-sm btn-outline-secondary';
            detalleBtn.textContent = 'Configurar';
            detalleBtn.dataset.configurarSku = captura.sku;
            detalleBtn.setAttribute('aria-label', `Configurar lugares y CEDIS de ${captura.sku}`);
            detalleBtn.addEventListener('click', () => {
                abrirDetalle(captura);
                el('agregadosJsonDetalle').focus();
            });
            const quitar = document.createElement('button');
            quitar.type = 'button';
            quitar.className = 'btn btn-sm btn-link';
            quitar.textContent = 'Quitar';
            quitar.setAttribute('aria-label', `Quitar ${captura.sku} de la selección`);
            quitar.addEventListener('click', () => {
                cambiarSeleccion([captura], false);
                pintarResultados();
                (filasCapturas.querySelector('[data-captura-kilos]') || el('agregadosJsonBuscar')).focus();
            });
            botones.append(detalleBtn, quitar);
            return fila;
        }));
    }

    function cambiarSeleccion(articulosMarcados, marcado) {
        for (const articulo of articulosMarcados) {
            if (!marcado) capturas.delete(articulo.sku);
            else if (!capturas.has(articulo.sku))
                capturas.set(articulo.sku, { ...articulo, kilos: '', congelamientos: [nuevoLugar(tif, 1)] });
        }
        if (detalle && !capturas.has(detalle.sku)) cerrarDetalle();
        pintarCapturas();
    }

    function pintarMarcaResultados() {
        const disponibles = articulos.filter(a => !a.motivo);
        const marcados = disponibles.filter(a => capturas.has(a.sku)).length;
        const marca = el('agregadosJsonMarcar');
        marca.disabled = disponibles.length === 0;
        marca.checked = marcados > 0 && marcados === disponibles.length;
        marca.indeterminate = marcados > 0 && marcados < disponibles.length;
    }

    function pintarResultados() {
        resultados.replaceChildren(...articulos.map(articulo => {
            const li = document.createElement('li');
            const label = document.createElement('label');
            label.className = 'agregados-json-resultado';
            const marca = document.createElement('input');
            marca.type = 'checkbox';
            marca.className = 'form-check-input m-0 flex-shrink-0';
            marca.checked = capturas.has(articulo.sku);
            marca.disabled = !!articulo.motivo;
            marca.addEventListener('change', () => {
                cambiarSeleccion([articulo], marca.checked);
                pintarMarcaResultados();
            });
            const texto = document.createElement('span');
            const sku = document.createElement('strong');
            sku.textContent = articulo.sku;
            const master = document.createElement('small');
            master.className = 'd-block pp-help';
            master.textContent = articulo.motivo || `Máster: ${articulo.master}`;
            texto.append(sku, ` · ${articulo.nombre || '—'}`, master);
            label.append(marca, texto);
            li.append(label);
            return li;
        }));
        pintarMarcaResultados();
    }

    function abrirAgregado(registro) {
        if (!configuracion?.habilitado || guardandoAgregado) return;
        editando = registro;
        capturas.clear();
        articulos = [];
        pintarResultados();
        pintarCapturas();
        cerrarDetalle();
        mostrar('agregadosJsonAlta', !editando);
        mostrar('agregadosJsonEdicion', !!editando);
        mostrar('agregadosJsonCerrarDetalle', !editando);
        el('agregadosJsonEditorTitulo').textContent = editando ? `${maquila ? 'Editar SKU' : 'Editar agregado'} · ${editando.sku}`
            : maquila ? 'Agregar SKU a Maquila' : 'Agregar SKU al JSON';
        el('agregadosJsonGuardar').textContent = editando ? 'Guardar agregado' : 'Guardar selección';
        el('agregadosJsonBuscar').value = '';
        el('agregadosJsonBusquedaEstado').textContent = 'Captura al menos dos caracteres.';
        el('agregadosJsonKilosComunes').value = '';
        el('agregadosJsonLugarComun').replaceChildren(new Option('Sin cambio', ''),
            ...configuracion.lugares.map(lugar => new Option(lugar, lugar)));
        aviso('agregadosJsonError', '');
        if (editando) {
            el('agregadosJsonArticulo').textContent = `${editando.sku} · ${editando.nombre || '—'} · Máster: ${editando.master || '—'}`;
            el('agregadosJsonKilos').value = editando.kilos;
            abrirDetalle({ ...editando, congelamientos: editando.congelamientos.map(l => ({ ...l, almacenIds: [...l.almacenIds] })) });
        }
        editor.show();
    }

    el('agregadosJsonEditor').addEventListener('shown.bs.modal', () => el(editando ? 'agregadosJsonKilos' : 'agregadosJsonBuscar').focus());
    el('agregadosJsonEditor').addEventListener('hide.bs.modal', event => {
        if (guardandoAgregado) { event.preventDefault(); return; }
        clearTimeout(esperaBusqueda);
        busqueda++;
    });
    el('agregadosJsonBuscar').addEventListener('keydown', event => {
        if (event.key === 'Enter') event.preventDefault();
    });
    el('agregadosJsonBuscar').addEventListener('input', ({ target }) => {
        clearTimeout(esperaBusqueda);
        const version = ++busqueda;
        const q = target.value.trim();
        articulos = [];
        pintarResultados();
        const estado = el('agregadosJsonBusquedaEstado');
        estado.textContent = q.length < 2 ? 'Captura al menos dos caracteres.' : 'Buscando artículos…';
        if (q.length < 2) return;
        esperaBusqueda = setTimeout(async () => {
            try {
                const encontrados = await datos(url(root.dataset.articulos, { busqueda: q }));
                if (version !== busqueda) return;
                const existentes = new Set(configuracion.registros.map(r => r.sku.trim().toUpperCase()));
                const unicos = new Map();
                for (const articulo of encontrados) {
                    const sku = articulo.sku.trim().toUpperCase();
                    const motivo = existentes.has(sku) ? `Ya está en ${root.dataset.catalogo}` : !articulo.master?.trim() ? 'Sin máster en SAP' : '';
                    unicos.set(sku, { ...articulo, sku, motivo });
                }
                articulos = [...unicos.values()];
                pintarResultados();
                estado.textContent = articulos.length === 0 ? 'No se encontraron artículos.'
                    : encontrados.length === 30 ? 'Se muestran hasta 30 resultados. Afina la búsqueda para encontrar otros SKU.' : '';
            } catch (error) { if (version === busqueda) estado.textContent = error.message; }
        }, 250);
    });
    el('agregadosJsonMarcar').addEventListener('change', ({ target }) => {
        cambiarSeleccion(articulos.filter(a => !a.motivo), target.checked);
        pintarResultados();
    });
    el('agregadosJsonAplicar').addEventListener('click', () => {
        const kilos = el('agregadosJsonKilosComunes');
        if (!kilos.reportValidity()) return;
        const lugar = el('agregadosJsonLugarComun').value;
        for (const captura of capturas.values()) {
            if (kilos.value) captura.kilos = kilos.value;
            if (lugar) asignarLugar(captura, lugar);
        }
        pintarCapturas();
    });
    el('agregadosJsonCerrarDetalle').addEventListener('click', () => {
        const anterior = detalle?.sku;
        cerrarDetalle();
        const boton = [...filasCapturas.querySelectorAll('[data-configurar-sku]')].find(b => b.dataset.configurarSku === anterior);
        boton?.focus();
    });
    el('agregadosJsonAgregarLugar').addEventListener('click', () => {
        const lugaresCapturados = detalle.congelamientos;
        const lugar = configuracion.lugares.find(nombre => !lugaresCapturados.some(l => l.lugar === nombre));
        if (!lugar) return;
        lugaresCapturados.push(nuevoLugar(lugar, 0));
        pintarLugares();
        el('agregadosJsonLugares').lastElementChild.querySelector('[data-lugar]').focus();
    });

    const datosCaptura = captura => ({
        sku: captura.sku,
        version: captura.version ?? '',
        kilos: Number(captura.kilos),
        congelamientos: captura.congelamientos.map(l => ({ ...l, valor: l.valor === '' ? null : Number(l.valor) }))
    });
    const refrescarTrasGuardar = confirmacion => Promise.all([cargarAgregados(confirmacion), dia ? consultar() : Promise.resolve()]);
    formulario.addEventListener('submit', async event => {
        event.preventDefault();
        if (guardando || guardandoAgregado || (!editando && !capturas.size)) return;
        const camposKilos = editando ? [el('agregadosJsonKilos')] : [...filasCapturas.querySelectorAll('[data-captura-kilos]')];
        const camposDistribucion = [...el('agregadosJsonLugares').querySelectorAll('[data-valor]')];
        if ([...camposKilos, ...camposDistribucion].some(campo => !campo.reportValidity())) return;
        const entrada = editando
            ? datosCaptura({ ...detalle, kilos: el('agregadosJsonKilos').value })
            : { agregados: [...capturas.values()].map(datosCaptura) };
        const boton = el('agregadosJsonGuardar');
        const cuerpo = formulario.querySelector('.modal-body');
        guardandoAgregado = boton.disabled = cuerpo.inert = true;
        aviso('agregadosJsonError', '');
        try {
            const r = await datos(editando ? root.dataset.guardarAgregado : root.dataset.guardarAgregados, entrada);
            guardandoAgregado = false;
            editor.hide();
            await refrescarTrasGuardar(r.mensaje);
        } catch (error) {
            aviso('agregadosJsonError', error.message);
            el('agregadosJsonError').scrollIntoView({ block: 'nearest' });
        } finally { guardandoAgregado = boton.disabled = cuerpo.inert = false; }
    });

    async function eliminarAgregados(seleccion) {
        const cantidad = seleccion.length;
        if (!cantidad || guardando || guardandoAgregado || el('agregadosJsonRecargar').disabled) return;
        const objetivo = cantidad === 1 ? `el SKU ${seleccion[0].sku}` : `los ${cantidad} SKU seleccionados`;
        if (!window.confirm(`¿Eliminar ${objetivo}? El cambio se aplicará a las próximas publicaciones de ${maquila ? 'Maquila' : 'NOV y VG'}.`)) return;

        guardandoAgregado = true;
        tablaAgregados.inert = true;
        pintarSeleccionAgregados();
        try {
            const agregados = seleccion.map(({ sku, version }) => ({ sku, version }));
            const r = await datos(root.dataset.eliminarAgregados, { agregados });
            await refrescarTrasGuardar(r.mensaje);
        } catch (error) { aviso('agregadosJsonMensaje', error.message); }
        finally {
            guardandoAgregado = false;
            tablaAgregados.inert = false;
            pintarSeleccionAgregados();
        }
    }
    filasAgregados.addEventListener('change', pintarSeleccionAgregados);
    seleccionarTodosAgregados.addEventListener('change', () => {
        for (const marca of marcasAgregados()) marca.checked = seleccionarTodosAgregados.checked;
        pintarSeleccionAgregados();
    });
    eliminarSeleccionados.addEventListener('click', () => eliminarAgregados(marcasAgregados()
        .filter(marca => marca.checked)
        .map(marca => ({ sku: marca.value, version: marca.dataset.version }))));
    el('agregadosJsonNuevo').addEventListener('click', () => abrirAgregado(null));
    el('agregadosJsonRecargar').addEventListener('click', () => {
        if (!guardandoAgregado) cargarAgregados();
    });
    cargarAgregados();
    if (el('destinosDiaFecha').value) consultar();
})();
