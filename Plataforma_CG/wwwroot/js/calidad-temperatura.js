import { crearReceptor } from "./calidad-temperatura-ble.js";

const modulo = document.getElementById("calidad-temperatura");
const $ = id => modulo.querySelector(`#${id}`);
const { tipos, ubicaciones, rangos } = JSON.parse($("catalogo").textContent);
const form = $("captura-form");
const planta = $("planta");
const zona = $("zona");
const metodo = $("metodo");
const temperatura = $("temperatura");
const observacion = $("observacion");
const campos = $("campos-captura");
const referencia = $("referencia");
const lote = $("lote");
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
    const tipo = tipoCaptura();
    metodo.replaceChildren(...tipo.metodos.map(nombre => new Option(nombre, nombre)));
    $("trazabilidad").hidden = !["producto", "canal"].includes(tipo.clave);
    referencia.value = "";
    lote.value = "";
    limpiarLectura();
}

form.addEventListener("change", evento => {
    if (evento.target.name === "tipo") cambiarTipo();
});
planta.addEventListener("change", () => {
    const opciones = ubicaciones.filter(ubicacion => ubicacion.planta === planta.value);
    zona.replaceChildren(
        new Option(planta.value ? "Elige zona" : "Sin planta", ""),
        ...opciones.map(ubicacion => new Option(ubicacion.zona, ubicacion.id))
    );
    zona.disabled = !planta.value;
    limpiarLectura();
});
[zona, metodo].forEach(campo => campo.addEventListener("change", limpiarLectura));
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
referencia.addEventListener("keydown", evento => {
    if (evento.key === "Enter") evento.preventDefault();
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

form.addEventListener("submit", async evento => {
    evento.preventDefault();
    if (campos.disabled) return;
    const valor = valorTemperatura();
    if (valor === null) {
        mostrarMensaje("Ingresa una temperatura entre −100 y 300 °C con hasta dos decimales.", "negative");
        temperatura.focus();
        return;
    }
    const tipo = tipoCaptura().clave;
    if (["producto", "canal"].includes(tipo) && !referencia.value.trim() && !lote.value.trim()) {
        mostrarMensaje("Ingresa la etiqueta o el lote para identificar el producto o canal.", "negative");
        referencia.focus();
        return;
    }
    const datos = {
        ubicacionId: Number(zona.value), tipo, metodo: metodo.value,
        temperatura: valor, origen: lecturaCapturada ? "Bluetooth" : "Manual", equipo: lecturaCapturada?.equipo,
        referencia: referencia.value.trim(), lote: lote.value.trim(), punto: $("punto").value.trim(),
        observacion: observacion.value.trim()
    };
    const firma = JSON.stringify(datos);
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
            body: JSON.stringify({ ...datos, solicitudId: intentoGuardado.id })
        });
        intentoGuardado = undefined;
        limpiarLectura();
        referencia.value = "";
        lote.value = "";
        $("punto").value = "";
        observacion.value = "";
        mostrarMensaje("Medición guardada en la bitácora.", "positive");
        cargarRecientes();
        if (!$("bitacora").hidden) cargarHistorial();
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
        ["Lote", registro.lote],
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
        $("captura").hidden = pagina !== "captura";
        $("bitacora").hidden = pagina !== "bitacora";
        for (const tab of modulo.querySelectorAll(".module-nav [data-page]")) {
            tab.setAttribute("aria-pressed", String(tab.dataset.page === pagina));
        }
        if (pagina === "bitacora") cargarHistorial(paginaActual);
        if (!boton.closest(".module-nav")) modulo.querySelector(".module-nav [aria-pressed=true]").focus();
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
cargarRecientes();
