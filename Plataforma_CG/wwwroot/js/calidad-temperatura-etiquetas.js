const modulo = document.getElementById("calidad-temperatura");
const planta = modulo.querySelector("#planta-etiqueta");
const zona = modulo.querySelector("#zona-etiqueta");
const ubicaciones = JSON.parse(modulo.querySelector("#ubicaciones-etiquetas").textContent);

planta.addEventListener("change", () => {
    const opciones = ubicaciones.filter(ubicacion => ubicacion.planta === planta.value);
    zona.replaceChildren(new Option("Elige zona", ""), ...opciones.map(ubicacion => new Option(ubicacion.zona, ubicacion.id)));
    zona.disabled = opciones.length === 0;
});

const buscar = modulo.querySelector("#buscar-etiquetas");
if (buscar) {
    const normalizar = valor => valor.normalize("NFD").replace(/\p{Diacritic}/gu, "").toLowerCase().trim();
    const etiquetas = [...modulo.querySelectorAll("[data-lugar]")];
    buscar.addEventListener("input", () => {
        const consulta = normalizar(buscar.value).split(/\s+/);
        let visibles = 0;
        for (const etiqueta of etiquetas) {
            const lugar = normalizar(etiqueta.dataset.lugar);
            etiqueta.hidden = !consulta.every(palabra => lugar.includes(palabra));
            if (!etiqueta.hidden) visibles++;
        }
        modulo.querySelector("#etiquetas-sin-resultados").hidden = visibles > 0;
    });
}

const claveImpresora = "sigo.calidadTemperatura.impresora";
const configurar = modulo.querySelector("#configurar-impresora-etiquetas");
const entradaIp = modulo.querySelector("#impresora-etiquetas-ip");
const entradaDpi = modulo.querySelector("#impresora-etiquetas-dpi");
const estadoImpresora = modulo.querySelector("#impresora-etiquetas-estado");

function esIpPrivada(ip) {
    if (typeof ip !== "string") return false;
    const octetos = ip.split(".");
    if (octetos.length !== 4 || !octetos.every(octeto => /^(0|[1-9]\d{0,2})$/.test(octeto) && Number(octeto) <= 255))
        return false;

    const [red, subred] = octetos.map(Number);
    return red === 10 || (red === 172 && subred >= 16 && subred <= 31) || (red === 192 && subred === 168);
}

function leerImpresora() {
    const ip = entradaIp.value.trim();
    entradaIp.setCustomValidity(ip && !esIpPrivada(ip) ? "Ingresa una dirección IPv4 de la red local." : "");
    return configurar.reportValidity() ? { ip, dpi: Number(entradaDpi.value) } : null;
}

try {
    const impresora = JSON.parse(localStorage.getItem(claveImpresora));
    if (esIpPrivada(impresora?.ip) && [203, 300].includes(impresora.dpi)) {
        entradaIp.value = impresora.ip;
        entradaDpi.value = String(impresora.dpi);
    }
} catch {
    // Se puede imprimir con los datos ingresados durante la visita.
}

configurar.addEventListener("input", () => {
    entradaIp.setCustomValidity("");
    estadoImpresora.textContent = "";
});

configurar.addEventListener("submit", evento => {
    evento.preventDefault();
    const impresora = leerImpresora();
    if (!impresora) return;

    entradaIp.value = impresora.ip;
    try {
        localStorage.setItem(claveImpresora, JSON.stringify(impresora));
        estadoImpresora.textContent = "Impresora guardada en este navegador.";
    } catch {
        estadoImpresora.textContent = "Puedes imprimir durante esta visita. El navegador bloqueó el guardado de la impresora.";
    }
});

for (const form of modulo.querySelectorAll("form.label-delete")) {
    form.addEventListener("submit", evento => {
        if (!window.confirm(`¿Eliminar la etiqueta ${form.dataset.codigo}? Su código quedará fuera de uso.`)) {
            evento.preventDefault();
            return;
        }
        form.querySelector('button[type="submit"]').disabled = true;
    });
}

for (const form of modulo.querySelectorAll("form.label-print")) {
    form.addEventListener("submit", evento => {
        const impresora = leerImpresora();
        if (!impresora) {
            evento.preventDefault();
            return;
        }
        form.elements.namedItem("ip").value = impresora.ip;
        form.elements.namedItem("dpi").value = String(impresora.dpi);
        form.querySelector('button[type="submit"]').disabled = true;
    });
}
