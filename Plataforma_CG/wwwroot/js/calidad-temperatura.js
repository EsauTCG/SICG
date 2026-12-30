import { crearReceptor } from "./calidad-temperatura-ble.js";

const modulo = document.getElementById("calidad-temperatura");
const $ = id => modulo.querySelector(`#${id}`);
const { tipos, ubicaciones, rangos, etiqueta: etiquetaInicial } = JSON.parse($("catalogo").textContent);
const form = $("captura-form");
const planta = $("planta");
const zona = $("zona");
const metodo = $("metodo");
const temperatura = $("temperatura");
const observacion = $("observacion");
const punto = $("punto");
const campos = $("campos-captura");
const captura = $("captura");
const entradaUbicacion = $("codigo-ubicacion");
const referencia = $("referencia");
const lote = $("lote");
const buscarReferenciaBoton = $("buscar-referencia");
const referenciaCoincidencia = $("referencia-coincidencia");
const tipoCaptura = () => tipos.find(tipo => tipo.clave === form.elements.tipo.value);
const formatoNumero = new Intl.NumberFormat("es-MX", { maximumFractionDigits: 2, minimumFractionDigits: 1 });
const fechaCompleta = new Intl.DateTimeFormat("es-MX", { timeZone: "America/Mexico_City", dateStyle: "medium", timeStyle: "short" });
const hora = new Intl.DateTimeFormat("es-MX", { timeZone: "America/Mexico_City", timeStyle: "short" });
const evaluaciones = {
    dentro: { texto: "Dentro de rango", tono: "positive" },
    fuera: { texto: "Fuera de rango", tono: "negative" },
    "sin-rango": { texto: "Sin rango", tono: "" }
};

let lecturaPendiente;
let lecturaCapturada;
let intentoGuardado;
let consultaReferencia;
let etiquetaAplicada;
let consultaEtiqueta;
let resultadosReferencia = [];
let loteAutocompletado;
let consultaRecientes;
let consultaHistorial;
let filtrosAplicados;
let paginaActual = 1;
let ultimaPagina = 1;

function temperaturaTexto(valor) {
    return `${formatoNumero.format(valor)} °C`;
}

function valorTemperatura() {
    const valor = temperatura.value.trim().replace(",", ".");
    if (!/^[+-]?(?:\d+(?:\.\d{1,2})?|\.\d{1,2})$/.test(valor)) return null;
    const numero = Number(valor);
    return numero >= -100 && numero <= 300 ? numero : null;
}

function acotar(valor, rango) {
    if (!rango) return "sin-rango";
    return valor < rango.minimo || valor > rango.maximo ? "fuera" : "dentro";
}

function actualizarLectura() {
    const seleccion = Number(zona.value);
    const rango = rangos.find(r => r.ubicacionId === seleccion && r.tipo === tipoCaptura()?.clave && r.metodo === metodo.value);
    const target = $("evaluacion");
    const valor = valorTemperatura();
    const evaluacion = acotar(valor, rango);
    target.hidden = valor === null || !seleccion;
    target.textContent = target.hidden ? "" : evaluaciones[evaluacion].texto;
    target.dataset.tone = evaluaciones[evaluacion].tono;
    $("rango").textContent = rango
        ? `Referencia: ${formatoNumero.format(rango.minimo)} a ${temperaturaTexto(rango.maximo)}`
        : seleccion ? "Sin rango de referencia configurado." : "Selecciona la zona para consultar el rango.";
    $("origen").textContent = lecturaCapturada ? "Bluetooth" : "Manual";
    $("origen").dataset.tone = lecturaCapturada ? "positive" : "";
    observacion.required = !target.hidden && evaluacion === "fuera";
    $("observacion-opcional").textContent = observacion.required ? "Obligatoria" : "Opcional";
}

function limpiarLectura() {
    lecturaCapturada = undefined;
    temperatura.value = "";
    actualizarLectura();
}

function mostrarMensaje(mensaje = "", tono = "") {
    const salida = $("captura-mensaje");
    salida.textContent = mensaje;
    salida.dataset.tone = tono;
    salida.hidden = !mensaje;
}

function cambiarTipo() {
    limpiarEtiquetaAplicada();
    const tipo = tipoCaptura();
    metodo.replaceChildren(...tipo.metodos.map(nombre => new Option(nombre, nombre)));
    $("trazabilidad").hidden = !["producto", "canal"].includes(tipo.clave);
    limpiarBusquedaReferencia();
    referencia.value = "";
    lote.value = "";
    limpiarLectura();
}

form.addEventListener("change", evento => {
    if (evento.target.name === "tipo") cambiarTipo();
});
planta.addEventListener("change", () => {
    limpiarEtiquetaAplicada();
    const opciones = ubicaciones.filter(ubicacion => ubicacion.planta === planta.value);
    zona.replaceChildren(
        new Option(planta.value ? "Elige zona" : "Sin planta", ""),
        ...opciones.map(ubicacion => new Option(ubicacion.zona, ubicacion.id))
    );
    zona.disabled = !planta.value;
    limpiarLectura();
});
[zona, metodo].forEach(campo => campo.addEventListener("change", () => {
    limpiarEtiquetaAplicada();
    limpiarLectura();
}));
punto.addEventListener("input", limpiarEtiquetaAplicada);
temperatura.addEventListener("input", () => {
    lecturaCapturada = undefined;
    actualizarLectura();
});
$("signo").addEventListener("click", () => {
    const valor = temperatura.value.trim();
    temperatura.value = valor.startsWith("-") ? valor.slice(1) : "-" + valor.replace(/^\+/, "");
    temperatura.dispatchEvent(new Event("input"));
    temperatura.focus();
});
function nuevoId() {
    if (crypto.randomUUID) return crypto.randomUUID();
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    bytes[6] = (bytes[6] & 15) | 64;
    bytes[8] = (bytes[8] & 63) | 128;
    const valor = Array.from(bytes, byte => byte.toString(16).padStart(2, "0")).join("");
    return `${valor.slice(0, 8)}-${valor.slice(8, 12)}-${valor.slice(12, 16)}-${valor.slice(16, 20)}-${valor.slice(20)}`;
}

async function solicitar(url, opciones = {}) {
    const respuesta = await fetch(url, {
        cache: "no-store",
        ...opciones,
        headers: {
            Accept: "application/json",
            "X-Requested-With": "XMLHttpRequest",
            ...opciones.headers
        }
    });
    const json = respuesta.headers.get("content-type")?.includes("application/json") ? await respuesta.json() : null;
    if (respuesta.status === 401 || respuesta.redirected) throw new Error("Tu sesión expiró. Vuelve a iniciar sesión en SIGO.");
    if (respuesta.status === 403) throw new Error("Tu perfil no tiene acceso a Control de temperatura.");
    if (!respuesta.ok || !json) throw new Error(json?.mensaje || "No se pudo completar la solicitud. Intenta de nuevo.");
    return json;
}

function limpiarEtiquetaAplicada() {
    if (!etiquetaAplicada) return;
    etiquetaAplicada = undefined;
    $("codigo-ubicacion").value = "";
    $("estado-ubicacion").textContent = "Ubicación editada manualmente.";
}

function aplicarEtiqueta(etiqueta) {
    const ubicacion = ubicaciones.find(u => u.id === etiqueta.ubicacionId);
    const radio = [...form.querySelectorAll('[name="tipo"]')].find(campo => campo.value === etiqueta.tipo);
    if (!ubicacion || !radio) throw new Error("La ubicación no está disponible. Actualiza la página e intenta de nuevo.");
    etiquetaAplicada = undefined;
    radio.checked = true;
    cambiarTipo();
    planta.value = ubicacion.planta;
    planta.dispatchEvent(new Event("change"));
    zona.value = etiqueta.ubicacionId;
    metodo.value = etiqueta.metodo;
    punto.value = etiqueta.punto;
    etiquetaAplicada = etiqueta;
    $("codigo-ubicacion").value = etiqueta.codigo;
    $("estado-ubicacion").textContent = [ubicacion.planta, ubicacion.zona, etiqueta.punto].filter(Boolean).join(" · ");
    actualizarLectura();
}

function codigoUbicacion(valor) {
    const directo = /^\*?(CT[0-9a-f]{10})\*?$/i.exec(valor.trim());
    if (directo) return directo[1].toUpperCase();
    try {
        const url = new URL(valor);
        return /^CT[0-9a-f]{10}$/i.test(url.searchParams.get("etiqueta") ?? "")
            ? url.searchParams.get("etiqueta").toUpperCase()
            : null;
    } catch {
        return null;
    }
}

async function cargarEtiqueta(codigo) {
    if (campos.disabled || consultaEtiqueta?.codigo === codigo) return;
    const entrada = $("codigo-ubicacion");
    const estado = $("estado-ubicacion");
    consultaEtiqueta?.control.abort();
    const consulta = { codigo, control: new AbortController() };
    consultaEtiqueta = consulta;
    estado.textContent = "Cargando ubicación…";
    try {
        const url = urlConFiltros(modulo.dataset.ubicacionEtiqueta, new URLSearchParams({ codigo }));
        const etiqueta = await solicitar(url, { signal: consulta.control.signal });
        if (consultaEtiqueta !== consulta || codigoUbicacion(entrada.value) !== codigo) return;
        aplicarEtiqueta(etiqueta);
        if (document.activeElement === entrada) temperatura.focus();
    } catch (error) {
        if (consulta.control.signal.aborted) return;
        if (etiquetaAplicada && etiquetaAplicada.codigo !== codigo && codigoUbicacion(entrada.value) === codigo) {
            entrada.value = etiquetaAplicada.codigo;
            if (document.activeElement === entrada) entrada.select();
        }
        estado.textContent = error.message;
    } finally {
        if (consultaEtiqueta === consulta) consultaEtiqueta = undefined;
    }
}

const escaneo = $("escanear-ubicacion");
if (escaneo) {
    entradaUbicacion.addEventListener("input", () => {
        const codigo = codigoUbicacion(entradaUbicacion.value);
        if (codigo) cargarEtiqueta(codigo);
        else if (consultaEtiqueta) {
            consultaEtiqueta.control.abort();
            consultaEtiqueta = undefined;
            $("estado-ubicacion").textContent = "";
        }
    });
    escaneo.addEventListener("submit", evento => {
        evento.preventDefault();
        const codigo = codigoUbicacion(entradaUbicacion.value);
        if (codigo) cargarEtiqueta(codigo);
        else $("estado-ubicacion").textContent = "Escanea una etiqueta de ubicación de SIGO o escribe el código impreso.";
    });
    escucharEscaneoUbicacion();
}

function prepararEscaneo() {
    if (!entradaUbicacion || captura.hidden) return;
    entradaUbicacion.focus({ preventScroll: true });
    entradaUbicacion.select();
}

function escucharEscaneoUbicacion() {
    const pausa = 120;
    let pendiente;
    let temporizador;
    let finSufijo = 0;

    const disponible = destino => !captura.hidden && !campos.disabled && !$("detalle").open
        && (captura.contains(destino) || !destino.closest?.("input, textarea, [contenteditable]"));

    function soltarTexto() {
        clearTimeout(temporizador);
        const lectura = pendiente;
        pendiente = undefined;
        const campo = lectura?.campo;
        if (!campo) return;

        const { selectionStart: inicio, selectionEnd: fin, maxLength } = campo;
        const capacidad = maxLength < 0 ? lectura.texto.length : maxLength - campo.value.length + fin - inicio;
        const texto = lectura.texto.slice(0, Math.max(0, capacidad));
        if (!texto) return;
        campo.setRangeText(texto, inicio, fin, "end");
        campo.dispatchEvent(new Event("input", { bubbles: true }));
    }

    function recibir(codigo, evento) {
        clearTimeout(temporizador);
        pendiente = undefined;
        evento?.preventDefault();
        evento?.stopPropagation();
        finSufijo = performance.now() + pausa;
        entradaUbicacion.value = codigo;
        prepararEscaneo();
        cargarEtiqueta(codigo);
    }

    function terminarEscaneo() {
        if (pendiente?.codigo && disponible(pendiente.destino)) recibir(pendiente.codigo);
        else soltarTexto();
    }

    function inicioValido(texto) {
        const valor = texto.toLowerCase();
        return /^\*?(?:c(?:t[0-9a-f]{0,10})?)?$/.test(valor)
            || "http://".startsWith(valor) || "https://".startsWith(valor)
            || /^https?:\/\/\S*$/.test(valor);
    }

    document.addEventListener("keydown", evento => {
        if (!disponible(evento.target)) return;
        const tecla = evento.key;
        if (tecla === "Shift") return;
        if (evento.isComposing || evento.ctrlKey || evento.altKey || evento.metaKey || evento.repeat) {
            soltarTexto();
            return;
        }
        const ahora = performance.now();
        if (ahora < finSufijo && ["Enter", "Tab", "*"].includes(tecla)) {
            evento.preventDefault();
            evento.stopPropagation();
            return;
        }
        finSufijo = 0;
        if (tecla.length !== 1) {
            if (pendiente?.codigo && pendiente.destino === evento.target && (tecla === "Enter" || tecla === "Tab"))
                recibir(pendiente.codigo, evento);
            else soltarTexto();
            return;
        }

        // El handheld escribe una ráfaga. Se retiene solo un posible prefijo de etiqueta.
        if (pendiente && (pendiente.destino !== evento.target || ahora - pendiente.hora >= pausa)) soltarTexto();
        let texto = (pendiente?.texto ?? "") + tecla;
        let codigo = texto.length >= 12 ? codigoUbicacion(texto) : null;
        if (texto.length > entradaUbicacion.maxLength || (!codigo && !inicioValido(texto))) {
            soltarTexto();
            if (!inicioValido(tecla)) return;
            texto = tecla;
            codigo = null;
        }
        const destino = evento.target;
        const campo = destino.matches?.('input[type="text"], input:not([type]), textarea')
            && !destino.readOnly && destino.selectionStart !== null ? destino : null;
        if (campo) evento.preventDefault();
        pendiente = { texto, codigo, destino, campo, hora: ahora };
        clearTimeout(temporizador);
        temporizador = setTimeout(terminarEscaneo, pausa);
    }, true);

    function recibirTextoCompleto(evento, texto) {
        if (!disponible(evento.target) || evento.isComposing || !evento.cancelable || !texto) return;
        const codigo = codigoUbicacion(texto);
        if (!codigo) return;
        soltarTexto();
        recibir(codigo, evento);
    }

    document.addEventListener("beforeinput", evento => recibirTextoCompleto(evento, evento.data), true);
    document.addEventListener("paste", evento => {
        recibirTextoCompleto(evento, evento.clipboardData?.getData("text"));
    }, true);
    document.addEventListener("pointerdown", soltarTexto, true);
    document.addEventListener("focusout", soltarTexto, true);
    document.addEventListener("compositionstart", soltarTexto, true);
}

function estadoReferencia(mensaje = "", tono = "") {
    const estado = $("referencia-estado");
    estado.textContent = mensaje;
    estado.dataset.tone = tono;
    estado.hidden = !mensaje;
}

function columnasTrazabilidad(registro, loteMeat = registro.lote) {
    return [
        [registro.usaArticuloBase ? "Artículo de producción" : "Artículo Meat", registro.articuloId],
        ["Nombre del artículo", registro.nombre],
        ["Etiqueta Meat", registro.codigoEtiqueta],
        ["Almacén Meat", registro.almacen],
        ["Lote Meat", loteMeat],
        ["Línea de peso caliente", registro.lineaPesoCaliente],
        ["Clasificación de peso caliente", registro.clasificacionPesoCaliente]
    ];
}

function mostrarTrazabilidad(registro) {
    if (lote.value === loteAutocompletado) lote.value = "";
    const datos = $("referencia-datos");
    datos.replaceChildren();
    datos.hidden = !registro;
    loteAutocompletado = undefined;
    if (!registro) return;

    const loteConsultado = registro.lote?.trim();
    if (loteConsultado && loteConsultado.length <= lote.maxLength) {
        lote.value = loteConsultado;
        loteAutocompletado = loteConsultado;
    }

    datos.replaceChildren(...columnasTrazabilidad(registro).map(([titulo, valor]) => {
        const fila = document.createElement("div");
        fila.append(texto("dt", titulo), texto("dd", valor?.trim() || "—"));
        return fila;
    }));
    estadoReferencia(loteAutocompletado ? "Datos encontrados. Lote completado." : "Datos encontrados. Ingresa el lote manualmente.", "positive");
}

function limpiarBusquedaReferencia() {
    consultaReferencia?.abort();
    consultaReferencia = undefined;
    resultadosReferencia = [];
    $("referencia-opciones").hidden = true;
    referenciaCoincidencia.replaceChildren();
    buscarReferenciaBoton.disabled = false;
    $("guardar").disabled = false;
    mostrarTrazabilidad();
    estadoReferencia();
}

async function buscarReferencia() {
    if (consultaReferencia || campos.disabled) return;
    limpiarBusquedaReferencia();
    const codigo = referencia.value.trim();
    if (!codigo || codigo.length > 50) {
        estadoReferencia("Ingresa una etiqueta o un arete de hasta 50 caracteres.", "negative");
        referencia.focus();
        return;
    }

    const consulta = new AbortController();
    consultaReferencia = consulta;
    buscarReferenciaBoton.disabled = true;
    $("guardar").disabled = true;
    estadoReferencia("Consultando TIF Meat…");
    try {
        const resultados = await solicitar(urlConFiltros(modulo.dataset.trazabilidad, new URLSearchParams({ codigo })), {
            signal: consulta.signal
        });
        if (consulta.signal.aborted) return;
        resultadosReferencia = resultados;
        if (resultadosReferencia.length === 1) {
            mostrarTrazabilidad(resultadosReferencia[0]);
        } else {
            referenciaCoincidencia.replaceChildren(
                new Option("Elige una coincidencia", ""),
                ...resultadosReferencia.map((registro, indice) => new Option(
                    [registro.codigoEtiqueta, registro.articuloId, registro.nombre, registro.lote].filter(Boolean).join(" · "),
                    String(indice)
                ))
            );
            $("referencia-opciones").hidden = false;
            estadoReferencia("Hay varias coincidencias. Elige la que corresponda.");
        }
    } catch (error) {
        if (!consulta.signal.aborted) estadoReferencia(error.message, "negative");
    } finally {
        if (consultaReferencia === consulta) {
            consultaReferencia = undefined;
            buscarReferenciaBoton.disabled = false;
            $("guardar").disabled = false;
        }
    }
}

referencia.addEventListener("input", limpiarBusquedaReferencia);
referencia.addEventListener("keydown", evento => {
    if (evento.key !== "Enter" || evento.isComposing) return;
    evento.preventDefault();
    buscarReferencia();
});
buscarReferenciaBoton.addEventListener("click", buscarReferencia);
referenciaCoincidencia.addEventListener("change", () => {
    mostrarTrazabilidad(resultadosReferencia[referenciaCoincidencia.value]);
    if (!referenciaCoincidencia.value) estadoReferencia("Hay varias coincidencias. Elige la que corresponda.");
});

form.addEventListener("submit", async evento => {
    evento.preventDefault();
    if (campos.disabled || consultaReferencia) return;
    if (consultaEtiqueta) {
        mostrarMensaje("Espera a que se cargue la ubicación escaneada.");
        return;
    }
    const valor = valorTemperatura();
    if (valor === null) {
        mostrarMensaje("Ingresa una temperatura entre −100 y 300 °C con hasta dos decimales.", "negative");
        temperatura.focus();
        return;
    }
    const tipo = tipoCaptura().clave;
    if (resultadosReferencia.length > 1 && !referenciaCoincidencia.value) {
        estadoReferencia("Elige una coincidencia para identificar la medición.", "negative");
        referenciaCoincidencia.focus();
        return;
    }
    if (["producto", "canal"].includes(tipo) && !referencia.value.trim() && !lote.value.trim()) {
        mostrarMensaje("Ingresa la etiqueta o el lote para identificar el producto o canal.", "negative");
        referencia.focus();
        return;
    }
    const seleccion = resultadosReferencia.length === 1 ? resultadosReferencia[0] : resultadosReferencia[referenciaCoincidencia.value];
    const { comprobante, ...trazabilidad } = seleccion ?? {};
    const datos = {
        ubicacionId: Number(zona.value), tipo, metodo: metodo.value,
        temperatura: valor, origen: lecturaCapturada ? "Bluetooth" : "Manual", equipo: lecturaCapturada?.equipo,
        referencia: referencia.value.trim(), lote: lote.value.trim(), punto: punto.value.trim(),
        etiquetaUbicacion: etiquetaAplicada?.codigo,
        observacion: observacion.value.trim()
    };
    const firma = JSON.stringify({ datos, trazabilidad });
    if (intentoGuardado?.firma !== firma) intentoGuardado = { id: nuevoId(), firma };

    campos.disabled = true;
    $("usar-lectura").disabled = true;
    mostrarMensaje("Guardando medición…");
    try {
        await solicitar(form.action, {
            method: "POST",
            headers: {
                "Content-Type": "application/json",
                RequestVerificationToken: form.elements.__RequestVerificationToken.value
            },
            body: JSON.stringify({ ...datos, comprobanteTrazabilidad: comprobante, solicitudId: intentoGuardado.id })
        });
        intentoGuardado = undefined;
        limpiarLectura();
        limpiarBusquedaReferencia();
        referencia.value = "";
        lote.value = "";
        punto.value = etiquetaAplicada?.punto ?? "";
        observacion.value = "";
        mostrarMensaje("Medición guardada en la bitácora.", "positive");
        cargarRecientes();
        if (!$("bitacora").hidden) cargarHistorial();
        prepararEscaneo();
    } catch (error) {
        mostrarMensaje(error.message, "negative");
    } finally {
        campos.disabled = false;
        $("usar-lectura").disabled = false;
    }
});

const receptor = crearReceptor({
    estado(estado, mensaje) {
        const conectado = estado === "conectado";
        const conectando = estado === "conectando";
        const etiqueta = $("equipo-estado");
        etiqueta.lastElementChild.textContent = conectado ? "Conectado" : conectando ? "Conectando…" : "Sin conexión";
        etiqueta.dataset.tone = conectado ? "positive" : "";
        $("equipo-mensaje").textContent = mensaje;
        $("equipo-conectar").hidden = conectado;
        $("equipo-conectar").disabled = conectando;
        $("equipo-desconectar").hidden = !conectado;
        if (!conectado) {
            lecturaPendiente = undefined;
            $("equipo-lectura").hidden = true;
        }
    },
    lectura(lectura) {
        lecturaPendiente = lectura;
        $("equipo-temperatura").textContent = temperaturaTexto(lectura.celsius);
        $("equipo-lectura").hidden = false;
    }
});

const equipoConectar = $("equipo-conectar");
if (!window.isSecureContext || !navigator.bluetooth) {
    equipoConectar.disabled = true;
    $("equipo-mensaje").textContent = window.isSecureContext
        ? "Este navegador no ofrece Web Bluetooth. Puedes capturar la temperatura manualmente."
        : "Abre SIGO mediante HTTPS para usar Bluetooth. La captura manual está disponible.";
}
equipoConectar.addEventListener("click", receptor.conectar);
$("equipo-desconectar").addEventListener("click", receptor.desconectar);
window.addEventListener("pagehide", () => {
    if (window.isSecureContext && navigator.bluetooth) receptor.desconectar();
});
$("ir-bluetooth").addEventListener("click", () => $("equipo-panel").focus());
$("usar-lectura").addEventListener("click", () => {
    if (!lecturaPendiente || campos.disabled) return;
    if (!zona.value) {
        mostrarMensaje("Selecciona la planta y la zona para aplicar la lectura.", "negative");
        (planta.value ? zona : planta).focus();
        return;
    }
    lecturaCapturada = lecturaPendiente;
    lecturaPendiente = undefined;
    $("equipo-lectura").hidden = true;
    temperatura.value = String(lecturaCapturada.celsius);
    mostrarMensaje();
    actualizarLectura();
    temperatura.focus();
});

function texto(etiqueta, contenido, clase) {
    const nodo = document.createElement(etiqueta);
    nodo.textContent = contenido;
    if (clase) nodo.className = clase;
    return nodo;
}

function nombreTipo(clave) {
    return tipos.find(tipo => tipo.clave === clave)?.nombre ?? clave;
}

function detalle(registro) {
    const trazabilidadGuardada = registro.usaArticuloBase == null ? [] : columnasTrazabilidad(registro, registro.loteMeat);
    const camposDetalle = [
        ["Temperatura", temperaturaTexto(registro.temperatura)],
        ["Evaluación", evaluaciones[registro.evaluacion].texto],
        ["Fecha y hora", fechaCompleta.format(new Date(registro.registradaUtc))],
        ["Usuario SIGO", registro.usuarioNombre],
        ["Planta", registro.planta],
        ["Zona", registro.zona],
        ["Tipo de medición", nombreTipo(registro.tipo)],
        ["Método", registro.metodo],
        ["Origen", registro.origen],
        ["Termómetro", registro.equipo],
        ["Etiqueta o arete", registro.referencia],
        ["Etiqueta de ubicación", registro.etiquetaUbicacion],
        ["Lote", registro.lote],
        ...trazabilidadGuardada,
        ["Punto de medición", registro.punto],
        ["Rango de referencia", registro.minimo === null ? "Sin rango" : `${formatoNumero.format(registro.minimo)} a ${temperaturaTexto(registro.maximo)}`],
        ["Observación", registro.observacion, true]
    ];
    $("detalle-campos").replaceChildren(...camposDetalle.filter(([, valor]) => valor).map(([titulo, valor, ancho]) => {
        const fila = document.createElement("div");
        if (ancho) fila.className = "wide";
        fila.append(texto("dt", titulo), texto("dd", valor));
        return fila;
    }));
    $("detalle").showModal();
}

function fila(registro, breve) {
    const boton = document.createElement("button");
    boton.type = "button";
    boton.className = "record";
    const fecha = (breve ? hora : fechaCompleta).format(new Date(registro.registradaUtc));
    const meta = breve ? [nombreTipo(registro.tipo), fecha] : [nombreTipo(registro.tipo), registro.origen, fecha, registro.usuarioNombre];
    const desc = document.createElement("span");
    desc.append(texto("span", `${registro.planta} · ${registro.zona}`, "record-title"),
        texto("span", meta.join(" · "), "record-meta"));
    const articulo = [registro.articuloId, registro.nombre].filter(Boolean).join(" · ");
    if (!breve && articulo) desc.append(texto("span", articulo, "record-meta"));
    const valor = document.createElement("span");
    const estado = evaluaciones[registro.evaluacion];
    const etiqueta = texto("span", estado.texto, "pill");
    etiqueta.dataset.tone = estado.tono;
    valor.append(texto("span", temperaturaTexto(registro.temperatura), "record-value"), etiqueta);
    valor.className = "record-value";
    boton.append(desc, valor);
    boton.addEventListener("click", () => detalle(registro));
    return boton;
}

function urlConFiltros(ruta, filtros) {
    const url = new URL(ruta, window.location.href);
    url.search = filtros.toString();
    return url;
}

async function cargarRecientes() {
    consultaRecientes?.abort();
    const consulta = new AbortController();
    consultaRecientes = consulta;
    const hoy = modulo.dataset.hoy;
    const url = urlConFiltros(modulo.dataset.mediciones, new URLSearchParams({ desde: hoy, hasta: hoy }));
    try {
        const resultado = await solicitar(url, { signal: consulta.signal });
        if (consulta.signal.aborted) return;
        $("recientes").replaceChildren(...resultado.registros.slice(0, 3).map(registro => fila(registro, true)));
        $("recientes-estado").textContent = resultado.registros.length ? "" : "Aún no hay mediciones hoy.";
    } catch (error) {
        if (!consulta.signal.aborted) $("recientes-estado").textContent = error.message;
    }
}

async function cargarHistorial(pagina = 1) {
    consultaHistorial?.abort();
    const consulta = new AbortController();
    consultaHistorial = consulta;
    const estado = $("historial-estado");
    estado.textContent = "Cargando bitácora…";
    $("historial").replaceChildren();
    $("resumen").hidden = true;
    $("paginacion").hidden = true;
    $("exportar").hidden = true;
    const parametros = new URLSearchParams(filtrosAplicados ?? new FormData($("filtros")));
    parametros.set("pagina", pagina);
    try {
        const resultado = await solicitar(urlConFiltros(modulo.dataset.mediciones, parametros), { signal: consulta.signal });
        if (consulta.signal.aborted) return;
        const resumen = resultado.resumen;
        paginaActual = resultado.pagina;
        ultimaPagina = Math.ceil(resumen.total / resultado.tamanoPagina);
        $("total").textContent = resumen.total;
        $("total-fuera").textContent = resumen.fuera;
        $("total-bluetooth").textContent = resumen.bluetooth;
        $("resumen").hidden = false;
        $("historial").replaceChildren(...resultado.registros.map(registro => fila(registro, false)));
        estado.textContent = resultado.registros.length ? "" : "Sin mediciones para los filtros seleccionados.";
        $("paginacion").hidden = ultimaPagina <= 1;
        $("pagina").textContent = `Página ${paginaActual} de ${ultimaPagina}`;
        $("anterior").disabled = paginaActual <= 1;
        $("siguiente").disabled = paginaActual >= ultimaPagina;
        parametros.delete("pagina");
        $("exportar").href = urlConFiltros(modulo.dataset.exportar, parametros);
        $("exportar").hidden = !resumen.total;
    } catch (error) {
        if (!consulta.signal.aborted) estado.textContent = error.message;
    }
}

for (const boton of modulo.querySelectorAll("[data-page]")) {
    boton.addEventListener("click", () => {
        const pagina = boton.dataset.page;
        captura.hidden = pagina !== "captura";
        $("bitacora").hidden = pagina !== "bitacora";
        for (const tab of modulo.querySelectorAll(".module-nav [data-page]")) {
            tab.setAttribute("aria-pressed", String(tab.dataset.page === pagina));
        }
        if (pagina === "bitacora") cargarHistorial(paginaActual);
        if (!boton.closest(".module-nav")) modulo.querySelector(".module-nav [aria-pressed=true]").focus();
        if (pagina === "captura") prepararEscaneo();
    });
}
$("filtros").addEventListener("submit", evento => {
    evento.preventDefault();
    filtrosAplicados = new URLSearchParams(new FormData(evento.currentTarget));
    cargarHistorial();
});
$("anterior").addEventListener("click", () => cargarHistorial(paginaActual - 1));
$("siguiente").addEventListener("click", () => cargarHistorial(paginaActual + 1));

cambiarTipo();
if (etiquetaInicial && escaneo) {
    try { aplicarEtiqueta(etiquetaInicial); }
    catch (error) { $("estado-ubicacion").textContent = error.message; }
}
if (document.activeElement === document.body) {
    if (etiquetaAplicada) temperatura.focus({ preventScroll: true });
    else prepararEscaneo();
}
cargarRecientes();
