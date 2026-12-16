const servicio = "health_thermometer";
const caracteristica = "temperature_measurement";
const codigosEspeciales = new Set([0x7ffffe, 0x7fffff, 0x800000, 0x800001, 0x800002]);

export function decodificarTemperatura(datos) {
    if (!datos || datos.byteLength < 5) return null;
    const banderas = datos.getUint8(0);
    const longitud = 5 + (banderas & 2 ? 7 : 0) + (banderas & 4 ? 1 : 0);
    if (datos.byteLength < longitud) return null;

    const valor = datos.getUint32(1, true) & 0xffffff;
    if (codigosEspeciales.has(valor)) return null;

    const mantisa = valor >= 0x800000 ? valor - 0x1000000 : valor;
    const lectura = mantisa * 10 ** datos.getInt8(4);
    const celsius = banderas & 1 ? (lectura - 32) * 5 / 9 : lectura;
    if (!Number.isFinite(celsius) || celsius < -100 || celsius > 300) return null;
    return Number(celsius.toFixed(2));
}

export function crearReceptor({ estado, lectura }) {
    let dispositivo;
    let canal;
    let conectando = false;
    let generacion = 0;

    function recibir(evento) {
        if (evento.target !== canal || !dispositivo?.gatt?.connected) return;
        const celsius = decodificarTemperatura(canal.value);
        if (celsius !== null) {
            lectura({ celsius, equipo: dispositivo.name?.trim().slice(0, 120) || "Termómetro BLE" });
        }
    }

    function liberar() {
        generacion++;
        canal?.removeEventListener("characteristicvaluechanged", recibir);
        dispositivo?.removeEventListener("gattserverdisconnected", desconectado);
        dispositivo?.gatt?.disconnect();
        canal = undefined;
        dispositivo = undefined;
    }

    function desconectado() {
        liberar();
        estado("desconectado", "Se perdió la conexión con el termómetro. Puedes reconectarlo o capturar manualmente.");
    }

    async function conectar() {
        if (conectando || dispositivo || !window.isSecureContext || !navigator.bluetooth) return;
        conectando = true;
        const intento = ++generacion;
        estado("conectando", "Selecciona un termómetro en el menú Bluetooth del navegador.");
        try {
            const seleccionado = await navigator.bluetooth.requestDevice({ filters: [{ services: [servicio] }] });
            if (intento !== generacion) return;
            dispositivo = seleccionado;
            dispositivo.addEventListener("gattserverdisconnected", desconectado);
            const gatt = await seleccionado.gatt.connect();
            if (intento !== generacion) {
                gatt.disconnect();
                return;
            }
            const principal = await gatt.getPrimaryService(servicio);
            const candidato = await principal.getCharacteristic(caracteristica);
            if (intento !== generacion) return;
            canal = candidato;
            canal.addEventListener("characteristicvaluechanged", recibir);
            await canal.startNotifications();
            if (intento === generacion) {
                estado("conectado", `${dispositivo.name || "Termómetro BLE"} · En espera de una medición.`);
            }
        } catch (error) {
            if (intento !== generacion) return;
            const seleccionado = Boolean(dispositivo);
            liberar();
            let mensaje = "No se pudo establecer la conexión. Revisa el termómetro y el Bluetooth del móvil.";
            if (error.name === "NotFoundError") {
                mensaje = seleccionado
                    ? "El equipo no expone la característica estándar de temperatura."
                    : "No se seleccionó un termómetro compatible.";
            } else if (error.name === "NotAllowedError" || error.name === "SecurityError") {
                mensaje = "El navegador bloqueó el acceso a Bluetooth. Revisa los permisos del sitio.";
            }
            estado("desconectado", mensaje);
        } finally {
            conectando = false;
        }
    }

    return {
        conectar,
        desconectar() {
            liberar();
            estado("desconectado", "Enciende el equipo y activa el Bluetooth del móvil para conectarlo.");
        }
    };
}
