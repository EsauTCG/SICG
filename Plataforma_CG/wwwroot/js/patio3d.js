/* =========================================================================
   MONITOR DE TRANSPORTES 3D · SIGO / CEDIS / CONTROL DE PATIO
   wwwroot/js/patio3d.js

   - Lee /Patio3D/Datos cada 5 s (solo consulta).
   - Dibuja cada planta con el mismo modelo del CEDIS que usa Mapa de carga:
     naves, andenes con su número, oficinas, patio de concreto, cajones,
     caseta de acceso y fila de llegada.
   - Cada transporte se coloca según su estado:
       Esperada  → fila afuera de la caseta
       En patio  → cajón de estacionamiento
       En andén  → recargado en su andén (si el dato trae número de andén)
       Salida    → sale por la caseta y desaparece del dibujo
   - Las posiciones son ilustrativas: no hay GPS.

   Para adaptar a otro formato de datos solo hay que tocar normalizar().
   ========================================================================= */
(function () {
    'use strict';

    const root = document.getElementById('p3');
    if (!root) return;

    const URL_DATOS = root.dataset.url;
    const INTERVALO_MS = 5000;
    const HORAS_AVISO = 2;      // permanencia en ámbar a partir de estas horas
    const HORAS_ALERTA = 4;     // permanencia en rojo a partir de estas horas
    const MAX_FILA_VISIBLE = 6; // unidades esperadas que se dibujan en la fila de acceso
    const reducirMov = !!window.matchMedia?.('(prefers-reduced-motion: reduce)')?.matches;

    // ---------------------------------------------------------------------
    // Configuración por planta. Las posiciones salen de la cámara
    // "PAN. ANDENES CEDIS"; TIF 776 usa el mismo trazo hasta tener sus medidas.
    // ---------------------------------------------------------------------
    const ANDENES_CEDIS = [
        { n: 1, z: -24 }, { n: 2, z: -12 }, { n: 3, z: 0 }, { n: 4, z: 16 },
        { n: 5, z: 36 }, { n: 6, z: 45 }, { n: 7, z: 54 }, { n: 8, z: 63 }
    ];
    const PLANTAS = {
        'PLANTA 1': { letrero: 'CARNES G · PLANTA 1', andenes: [] },
        'TIF 776': { letrero: 'CARNES G · TIF 776', andenes: [] }
    };

    const ESTADOS = {
        espera: { texto: 'Esperada', corto: 'Esperada', color: '#2f6fb0' },
        patio: { texto: 'En patio', corto: 'Patio', color: '#2f8a5b' },
        carga: { texto: 'En andén / carga', corto: 'Andén', color: '#d9822b' },
        salida: { texto: 'Salió', corto: 'Salida', color: '#7b8087' }
    };
    const ORDEN_ESTADO = { carga: 0, patio: 1, espera: 2, salida: 3 };

    // =====================================================================
    // Utilidades
    // =====================================================================
    const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const sinAcentos = s => String(s ?? '').normalize('NFD').replace(/[̀-ͯ]/g, '');
    const fmtHora = d => d ? d.toLocaleTimeString('es-MX', { hour: '2-digit', minute: '2-digit' }) : '';
    const fmtFechaHora = d => {
        if (!d) return '';
        const hoy = new Date();
        const mismoDia = d.toDateString() === hoy.toDateString();
        return mismoDia ? fmtHora(d) : d.toLocaleDateString('es-MX', { day: '2-digit', month: 'short' }) + ' ' + fmtHora(d);
    };
    function fmtDuracion(ms) {
        if (!(ms > 0)) return '';
        const min = Math.floor(ms / 60000);
        if (min < 1) return 'menos de 1 min';
        if (min < 60) return `${min} min`;
        const h = Math.floor(min / 60), m = min % 60;
        return `${h} h ${String(m).padStart(2, '0')} min`;
    }
    function nivelPermanencia(ms) {
        if (!(ms > 0)) return '';
        const h = ms / 3600000;
        return h >= HORAS_ALERTA ? 'bad' : (h >= HORAS_AVISO ? 'warn' : '');
    }

    // Llaves en minúsculas, sin acentos, espacios ni guiones bajos
    function campos(o) {
        const m = {};
        Object.keys(o || {}).forEach(k => { m[sinAcentos(k).toLowerCase().replace(/[\s_\-]/g, '')] = o[k]; });
        return m;
    }
    function pick(m, ...ks) {
        for (const k of ks) {
            const v = m[k];
            if (v !== undefined && v !== null && String(v).trim() !== '') return v;
        }
        return null;
    }
    function parseFecha(v) {
        if (v === null || v === undefined || v === '' || v === false || v === true) return null;
        if (v instanceof Date) return isNaN(v) ? null : v;
        const s = String(v).trim();
        const ms = /\/Date\((-?\d+)/.exec(s);
        if (ms) return new Date(Number(ms[1]));
        if (/^\d{1,2}:\d{2}(:\d{2})?$/.test(s)) {
            const [h, mi] = s.split(':').map(Number);
            const d = new Date(); d.setHours(h, mi, 0, 0);
            return d;
        }
        if (/^0001-01-01/.test(s)) return null;
        const d = new Date(s);
        return isNaN(d) ? null : d;
    }

    // =====================================================================
    // Datos: se acepta una lista, { transportes: [...] }, { plantas: [...] }
    // o un objeto con una lista por planta.
    // =====================================================================
    function extraerLista(data) {
        const out = [];
        const listaDe = o => {
            if (!o || typeof o !== 'object') return null;
            const k = Object.keys(o).find(x => ['transportes', 'unidades', 'items', 'detalle', 'registros'].includes(x.toLowerCase()));
            return k && Array.isArray(o[k]) ? o[k] : null;
        };
        const agregar = (arr, planta) => arr.forEach(x => {
            if (x && typeof x === 'object') out.push(planta ? Object.assign({ __planta: planta }, x) : x);
        });

        if (Array.isArray(data)) {
            if (data.length && data.every(x => listaDe(x))) {
                data.forEach(p => { const c = campos(p); agregar(listaDe(p), pick(c, 'planta', 'nombre', 'sitio', 'site')); });
            } else {
                agregar(data);
            }
            return out;
        }
        if (data && typeof data === 'object') {
            const directa = listaDe(data) || (() => {
                const k = Object.keys(data).find(x => ['data', 'lista', 'resultados', 'datos'].includes(x.toLowerCase()));
                return k && Array.isArray(data[k]) ? data[k] : null;
            })();
            if (directa) return extraerLista(directa);
            const kp = Object.keys(data).find(x => x.toLowerCase() === 'plantas');
            if (kp && Array.isArray(data[kp])) return extraerLista(data[kp]);
            Object.keys(data).forEach(k => { if (Array.isArray(data[k])) agregar(data[k], k); });
        }
        return out;
    }

    function normalizarPlanta(v) {
        const s = sinAcentos(v).toUpperCase();
        if (!s) return null;
        if (/TIF|776/.test(s)) return 'TIF 776';
        if (/PLANTA\s*(1|UNO)\b|\bP\s*1\b|^1$/.test(s)) return 'PLANTA 1';
        return null;
    }

    function normalizarEstado(v, u) {
        const s = sinAcentos(v).trim().toUpperCase();
        if (u.salida || s === 'SALIDA') return 'salida';
        if (s === 'GENERADO') return 'espera';
        if (s === 'EN_PATIO' || s === 'ANDEN_ASIGNADO') return 'patio';
        if (['EN_ANDEN','EN_CARGA','CARGA_TERMINADA','SALIDA_AUTORIZADA'].includes(s)) return 'carga';
        return u.llegada ? 'patio' : 'espera';
    }
    const estadoDetalle = u => ({GENERADO:'Esperada',EN_PATIO:'En patio',ANDEN_ASIGNADO:'Andén asignado · por colocar',EN_ANDEN:'Colocado en andén',EN_CARGA:'En carga',CARGA_TERMINADA:'Carga terminada',SALIDA_AUTORIZADA:'Salida autorizada',SALIDA:'Salió'})[u.estatus] || ESTADOS[u.estado].texto;

    function normalizar(raw, i) {
        const m = campos(raw);
        const u = {
            id: String(pick(m, 'id', 'idtransporte', 'idunidad', 'idregistro', 'idpatio', 'idcontrol', 'folio', 'placas', 'placa') ?? `u${i}`),
            placas: String(pick(m, 'placas', 'placa', 'placastracto', 'placatracto', 'placascaja', 'placacaja') ?? '').trim(),
            economico: String(pick(m, 'economico', 'numeconomico', 'noeconomico', 'eco', 'unidad') ?? '').trim(),
            transportista: String(pick(m, 'transportista', 'lineatransportista', 'linea', 'empresa', 'fletera', 'proveedor', 'nombretransportista') ?? '').trim(),
            operador: String(pick(m, 'operador', 'chofer', 'conductor', 'nombreoperador') ?? '').trim(),
            tipo: String(pick(m, 'tipounidad', 'tipovehiculo', 'tipo', 'vehiculo') ?? '').trim(),
            embarque: String(pick(m, 'embarque', 'consecutivo', 'folioembarque', 'consecutivoembarque', 'folio') ?? '').trim(),
            destino: String(pick(m, 'destino', 'cliente', 'ruta', 'nombrecliente') ?? '').trim(),
            motivo: String(pick(m, 'motivo', 'operacion', 'movimiento', 'tipooperacion') ?? '').trim(),
            llegada: parseFecha(pick(m, 'fechallegada', 'horallegada', 'llegada', 'fechaentrada', 'horaentrada', 'entrada', 'fechaingreso', 'horaingreso')),
            salida: parseFecha(pick(m, 'fechasalida', 'horasalida', 'salida')),
            cita: parseFecha(pick(m, 'fechacita', 'horacita', 'cita', 'fechaprogramada', 'horaprogramada', 'programada', 'eta')),
            anden: null,
            planta: normalizarPlanta(pick(m, 'planta', 'sitio', 'site', 'cedis', 'ubicacion', 'almacen', '__planta')) || normalizarPlanta(raw.__planta) || 'PLANTA 1',
            estado: 'espera'
        };
        u.anden = String(pick(m, 'anden') ?? '').trim() || null;
        u.andenId = String(pick(m, 'andenid') ?? '');
        u.estatus = String(pick(m, 'estatus') ?? '').trim().toUpperCase();
        u.asignacion = parseFecha(pick(m, 'asignacion'));
        u.colocacion = parseFecha(pick(m, 'colocacion'));
        u.estado = normalizarEstado(u.estatus, u);
        u.nombre = u.placas || u.economico || (u.embarque ? `Emb. ${u.embarque}` : `Unidad ${u.id}`);
        return u;
    }

    // =====================================================================
    // Librería 3D
    // =====================================================================
    const hay3D = !!(window.THREE && THREE.OrbitControls);

    // Trazo del patio (fachada de andenes en X = 0, patio hacia -X)
    const X0 = 0;
    const CUERPO_ALTO = { z1: -36, z2: 8, alto: 13, fondo: 60 };
    const CUERPO_BAJO = { z1: 8, z2: 72, alto: 10.5, fondo: 60 };
    const OFICINAS = { z1: -58, z2: -36, alto: 9, frente: 4, fondo: 16 };
    const PORTON = { z: 26, ancho: 5, alto: 5 };
    const PATIO = { x1: X0 - 72, x2: X0, z1: -72, z2: 92 };
    const DOCK_HEIGHT = 1.2;
    const ACCESO = { z: 20, ancho: 12 };                 // caseta y carril de entrada
    const CAJONES = (() => {                            // estacionamiento frente a los andenes
        const lista = [];
        for (let z = -62; z <= 84; z += 4.6) lista.push({ x: X0 - 38, z });
        return lista.filter(c => Math.abs(c.z - ACCESO.z) > 7);
    })();
    // Los cajones se ocupan del centro hacia las orillas (más cerca de los andenes)
    const ORDEN_CAJONES = CAJONES.map((c, i) => i).sort((a, b) => Math.abs(CAJONES[a].z - 5) - Math.abs(CAJONES[b].z - 5));

    // Recursos compartidos entre escenas (geometrías y materiales)
    let R = null;
    function recursos() {
        if (R) return R;
        const mat = (color, extra) => new THREE.MeshStandardMaterial(Object.assign({ color, roughness: .7 }, extra || {}));
        R = {
            llanta: new THREE.CylinderGeometry(0.52, 0.52, 0.38, 18),
            rin: new THREE.CylinderGeometry(0.28, 0.28, 0.4, 12),
            mLlanta: mat(0x141414, { roughness: .95 }),
            mRin: mat(0x9aa0a6, { metalness: .6, roughness: .35 }),
            mCaja: mat(0xf4f5f6, { roughness: .55 }),
            mMarco: mat(0x8f959b, { metalness: .4, roughness: .5 }),
            mNegro: mat(0x1d1f22, { roughness: .8 }),
            mVidrio: mat(0x1e2328, { roughness: .08, metalness: .7 }),
            mCromo: mat(0xc9ced3, { metalness: .9, roughness: .2 }),
            mFrio: mat(0xbfc4c8, { roughness: .5 }),
            mFaro: new THREE.MeshStandardMaterial({ color: 0xfff6d8, emissive: 0xfff1c2, emissiveIntensity: 1.2 }),
            mCalavera: new THREE.MeshStandardMaterial({ color: 0x7a1010, emissive: 0x9b1515, emissiveIntensity: .8 }),
            cabinas: [0xf3f4f5, 0xb3262d, 0x2f5fa8, 0x3d4146, 0xc9cdd2, 0x1f6f4a, 0xd28a1c].map(c => mat(c, { roughness: .35, metalness: .35 })),
            halo: {},
            texCaja: null
        };
        return R;
    }
    function colorCabina(texto) {
        let h = 0;
        for (const ch of String(texto || '')) h = (h * 31 + ch.charCodeAt(0)) >>> 0;
        return recursos().cabinas[h % recursos().cabinas.length];
    }

    function textura(w, h, dibujar, repX = 1, repY = 1) {
        const c = document.createElement('canvas');
        c.width = w; c.height = h;
        dibujar(c.getContext('2d'), w, h);
        const t = new THREE.CanvasTexture(c);
        t.wrapS = t.wrapT = THREE.RepeatWrapping;
        t.repeat.set(repX, repY);
        t.encoding = THREE.sRGBEncoding;
        return t;
    }
    const conRepeticion = (t, x, y) => { const c = t.clone(); c.needsUpdate = true; c.repeat.set(x, y); return c; };

    function rectRedondo(g, x, y, w, h, r) {
        g.beginPath();
        g.moveTo(x + r, y); g.lineTo(x + w - r, y); g.quadraticCurveTo(x + w, y, x + w, y + r);
        g.lineTo(x + w, y + h - r); g.quadraticCurveTo(x + w, y + h, x + w - r, y + h);
        g.lineTo(x + r, y + h); g.quadraticCurveTo(x, y + h, x, y + h - r);
        g.lineTo(x, y + r); g.quadraticCurveTo(x, y, x + r, y);
        g.closePath();
    }

    // Marca en el piso bajo cada unidad, del color de su estado
    function texturaHalo(estado) {
        const r = recursos();
        if (r.halo[estado]) return r.halo[estado];
        const color = ESTADOS[estado].color;
        r.halo[estado] = textura(512, 96, (g, w, h) => {
            g.clearRect(0, 0, w, h);
            g.fillStyle = color; g.globalAlpha = .22;
            rectRedondo(g, 6, 6, w - 12, h - 12, 26); g.fill();
            g.globalAlpha = 1; g.lineWidth = 7; g.strokeStyle = color;
            rectRedondo(g, 6, 6, w - 12, h - 12, 26); g.stroke();
        });
        return r.halo[estado];
    }

    // Etiqueta flotante con placas y estado
    function dibujarEtiqueta(sprite, u, seleccionado) {
        const est = ESTADOS[u.estado];
        const linea2 = u.anden ? `${u.estatus === 'ANDEN_ASIGNADO' ? 'Asignado' : 'Andén'} ${u.anden}` : (u.transportista || estadoDetalle(u));
        const clave = [u.nombre, linea2, u.estatus, seleccionado].join('|');
        if (sprite.userData.clave === clave) return;
        sprite.userData.clave = clave;
        const c = sprite.userData.canvas || document.createElement('canvas');
        sprite.userData.canvas = c;
        c.width = 512; c.height = 150;
        const g = c.getContext('2d');
        g.clearRect(0, 0, c.width, c.height);
        g.fillStyle = seleccionado ? '#5c2229' : 'rgba(18,20,26,.86)';
        rectRedondo(g, 4, 4, 504, 112, 22); g.fill();
        g.fillStyle = est.color;
        rectRedondo(g, 4, 4, 22, 112, 10); g.fill();
        if (seleccionado) { g.lineWidth = 5; g.strokeStyle = '#f0c3c8'; rectRedondo(g, 4, 4, 504, 112, 22); g.stroke(); }
        // Pico que apunta a la unidad
        g.fillStyle = seleccionado ? '#5c2229' : 'rgba(18,20,26,.86)';
        g.beginPath(); g.moveTo(236, 115); g.lineTo(276, 115); g.lineTo(256, 146); g.closePath(); g.fill();
        g.fillStyle = '#fff'; g.textBaseline = 'middle';
        g.font = '700 48px Poppins, "Segoe UI", Arial, sans-serif';
        g.fillText(recortar(g, u.nombre, 450), 44, 44);
        g.font = '500 30px Poppins, "Segoe UI", Arial, sans-serif';
        g.fillStyle = 'rgba(255,255,255,.78)';
        g.fillText(recortar(g, linea2, 450), 44, 88);
        if (!sprite.material.map) {
            sprite.material.map = new THREE.CanvasTexture(c);
            sprite.material.map.encoding = THREE.sRGBEncoding;
        }
        sprite.material.map.needsUpdate = true;
        sprite.userData.base = seleccionado ? 2.5 : 1.93;
        sprite.scale.set(sprite.userData.base * 3.42, sprite.userData.base, 1);
    }

    // Las etiquetas crecen con la distancia para que se lean también en la vista general
    const _v = hay3D ? new THREE.Vector3() : null;
    function ajustarEtiquetas(ctx) {
        const factor = 0.05 * Math.tan(THREE.MathUtils.degToRad(ctx.camera.fov / 2)) / Math.tan(THREE.MathUtils.degToRad(24));
        const ajusta = (sp, base) => {
            sp.getWorldPosition(_v);
            const h = Math.max(base, _v.distanceTo(ctx.camera.position) * factor * (base / 1.93));
            sp.scale.set(h * 3.42, h, 1);
            // Etiquetas de unidades vecinas a dos alturas para que no se encimen
            sp.position.y = 5 + (sp.userData.nivel || 0) * h * 1.15;
        };
        ctx.camiones.forEach(c => { const sp = c.g.userData.sprite; if (sp.userData.base) ajusta(sp, sp.userData.base); });
        if (ctx.extraFila?.visible) ajusta(ctx.extraFila, 2);
    }
    function recortar(g, texto, ancho) {
        let t = String(texto || '');
        if (g.measureText(t).width <= ancho) return t;
        while (t.length > 1 && g.measureText(t + '…').width > ancho) t = t.slice(0, -1);
        return t + '…';
    }

    // ---------------------------------------------------------------------
    // Tractocamión con caja refrigerada (o camión rígido si el tipo lo dice).
    // Origen = defensa trasera de la caja; el frente apunta a -X.
    // ---------------------------------------------------------------------
    function crearCamion(u) {
        const r = recursos();
        const g = new THREE.Group();
        const rigido = /TORT|THORT|RABON|CAMIONETA|3\.5|RIGID|REPARTO/i.test(sinAcentos(u.tipo));
        const largo = rigido ? 7.4 : 14.6;
        const ancho = 2.55, piso = 1.25, altoCaja = 2.75;
        const add = (geo, m, x, y, z) => { const o = new THREE.Mesh(geo, m); o.position.set(x, y, z); g.add(o); return o; };

        // Caja refrigerada
        add(new THREE.BoxGeometry(largo, altoCaja, ancho), r.mCaja, -largo / 2, piso + altoCaja / 2 + 0.1, 0);
        add(new THREE.BoxGeometry(largo + 0.04, 0.16, ancho + 0.04), r.mMarco, -largo / 2, piso + 0.05, 0);
        add(new THREE.BoxGeometry(largo + 0.04, 0.1, ancho + 0.04), r.mMarco, -largo / 2, piso + altoCaja + 0.15, 0);
        // Puertas traseras: bisagras y calaveras
        add(new THREE.BoxGeometry(0.04, altoCaja - 0.2, 0.05), r.mMarco, 0.02, piso + altoCaja / 2 + 0.1, 0);
        [1, -1].forEach(s => add(new THREE.BoxGeometry(0.05, 0.16, 0.3), r.mCalavera, 0.03, piso - 0.1, s * (ancho / 2 - 0.25)));
        add(new THREE.BoxGeometry(0.18, 0.18, ancho - 0.3), r.mNegro, -0.12, piso - 0.45, 0);   // defensa
        if (!rigido) add(new THREE.BoxGeometry(0.5, 1.5, 1.9), r.mFrio, -largo - 0.25, piso + altoCaja - 0.6, 0);  // equipo de frío

        const llanta = (x, s) => {
            const ll = add(r.llanta, r.mLlanta, x, 0.52, s * 1.02); ll.rotation.x = Math.PI / 2;
            const ri = add(r.rin, r.mRin, x, 0.52, s * 1.03); ri.rotation.x = Math.PI / 2;
        };
        (rigido ? [-1.3] : [-1.5, -2.8]).forEach(x => [1, -1].forEach(s => llanta(x, s)));

        // Tracto / cabina
        const xF = -largo;                                  // frente de la caja
        const mCab = colorCabina(u.transportista || u.placas);
        const atras = rigido ? xF - 0.3 : xF - 0.9;           // espalda de la cabina
        const cabL = rigido ? 2.1 : 2.4, cofreL = rigido ? 1.0 : 1.8;
        const frente = atras - cabL - cofreL;
        add(new THREE.BoxGeometry(cabL, 2.6, 2.45), mCab, atras - cabL / 2, 2.35, 0);
        add(new THREE.BoxGeometry(cofreL, 1.3, 2.25), mCab, atras - cabL - cofreL / 2, 1.65, 0);
        if (!rigido) add(new THREE.BoxGeometry(1.6, 0.55, 2.3), mCab, atras - 0.9, 3.9, 0);   // spoiler
        add(new THREE.BoxGeometry(0.05, 0.95, 2.2), r.mVidrio, atras - cabL - 0.01, 2.95, 0);   // parabrisas
        [1, -1].forEach(s => add(new THREE.BoxGeometry(1.2, 0.8, 0.05), r.mVidrio, atras - cabL / 2 - 0.3, 2.95, s * 1.235)); // ventanas
        add(new THREE.BoxGeometry(0.06, 0.95, 1.4), r.mCromo, frente - 0.02, 1.6, 0);          // parrilla
        [1, -1].forEach(s => add(new THREE.BoxGeometry(0.06, 0.2, 0.35), r.mFaro, frente - 0.04, 1.35, s * 0.85));
        add(new THREE.BoxGeometry(0.3, 0.35, 2.45), r.mCromo, frente - 0.12, 0.8, 0);           // defensa
        add(new THREE.BoxGeometry(Math.abs(frente - (xF + 2.2)), 0.35, 1.0), r.mNegro, (frente + xF + 2.2) / 2, 0.85, 0); // chasis
        if (!rigido) [1, -1].forEach(s => { const t = add(new THREE.CylinderGeometry(0.32, 0.32, 1.3, 14), r.mCromo, atras - 1.1, 0.75, s * 1.05); t.rotation.z = Math.PI / 2; });
        (rigido ? [frente + 0.8] : [frente + 0.95, xF + 0.4, xF + 1.65]).forEach(x => [1, -1].forEach(s => llanta(x, s)));

        g.traverse(o => { if (o.isMesh) { o.castShadow = true; o.receiveShadow = true; } });

        const total = -frente + 0.3;
        // Marca de estado en el piso
        const halo = new THREE.Mesh(new THREE.PlaneGeometry(total + 1.4, 3.7), new THREE.MeshBasicMaterial({ map: texturaHalo(u.estado), transparent: true, depthWrite: false, opacity: .9 }));
        halo.rotation.x = -Math.PI / 2;
        halo.position.set(-total / 2 + 0.2, 0.04, 0);
        halo.renderOrder = 1;
        g.add(halo);

        // Etiqueta
        const sprite = new THREE.Sprite(new THREE.SpriteMaterial({ transparent: true, depthTest: false, depthWrite: false }));
        sprite.center.set(0.5, 0);
        sprite.position.set(-total / 2, 5.0, 0);
        sprite.renderOrder = 20;
        g.add(sprite);

        g.userData = { uid: u.id, halo, sprite, total, rigido, tipo: u.tipo, transportista: u.transportista };
        g.traverse(o => { o.userData.uid = u.id; });
        return g;
    }

    // =====================================================================
    // Escena del CEDIS (mismo modelo de Mapa de carga, sin el tráiler abierto)
    // =====================================================================
    function construirCEDIS(ctx) {
        const { scene, renderer, cfg } = ctx;
        const anis = renderer.capabilities.getMaxAnisotropy();
        const tex = (...a) => { const t = textura(...a); t.anisotropy = anis; return t; };

        // Cielo y bruma
        const texCielo = tex(4, 256, (g, w, h) => {
            const gr = g.createLinearGradient(0, 0, 0, h);
            gr.addColorStop(0, '#7fa9d6'); gr.addColorStop(.42, '#b9d0e6'); gr.addColorStop(.5, '#e6ecf1'); gr.addColorStop(1, '#e6ecf1');
            g.fillStyle = gr; g.fillRect(0, 0, w, h);
        });
        scene.add(new THREE.Mesh(new THREE.SphereGeometry(520, 32, 16), new THREE.MeshBasicMaterial({ map: texCielo, side: THREE.BackSide, fog: false, depthWrite: false })));
        scene.background = new THREE.Color(0xe6ecf1);
        scene.fog = new THREE.Fog(0xe2e8ee, 170, 470);

        // Luz de día nublado
        scene.add(new THREE.HemisphereLight(0xf2f6fb, 0x8d8a80, 1.15));
        const sol = new THREE.DirectionalLight(0xfff6ea, 2.1);
        sol.position.set(X0 - 60, 70, -40);
        sol.target.position.set(X0 - 30, 0, 10);
        sol.castShadow = true;
        sol.shadow.mapSize.set(2048, 2048);
        sol.shadow.bias = -0.0005;
        Object.assign(sol.shadow.camera, { left: -100, right: 100, top: 100, bottom: -100, near: 1, far: 260 });
        scene.add(sol, sol.target);

        const add = (o, sombra = 'ambas') => {
            if (sombra === 'ambas' || sombra === 'proyecta') o.castShadow = true;
            if (sombra === 'ambas' || sombra === 'recibe') o.receiveShadow = true;
            scene.add(o); return o;
        };
        const plano = (w, d, m, x, y, z) => { const p = new THREE.Mesh(new THREE.PlaneGeometry(w, d), m); p.rotation.x = -Math.PI / 2; p.position.set(x, y, z); return p; };

        // Terreno
        add(plano(1100, 1100, new THREE.MeshStandardMaterial({ color: 0x8b8a63, roughness: 1 }), 0, -0.03, 0), 'recibe');
        const texTierra = tex(128, 128, (g, w, h) => {
            g.fillStyle = '#8b7a60'; g.fillRect(0, 0, w, h);
            for (let i = 0; i < 900; i++) { g.fillStyle = `rgba(${60 + Math.random() * 60},${50 + Math.random() * 40},${30 + Math.random() * 30},.35)`; g.fillRect(Math.random() * w, Math.random() * h, 2, 2); }
        }, 20, 10);
        add(plano(130, 60, new THREE.MeshStandardMaterial({ map: texTierra, roughness: 1 }), X0 - 25, -0.015, PATIO.z2 + 30), 'recibe');

        // Concreto del patio
        const texConcreto = tex(256, 256, (g, w, h) => {
            g.fillStyle = '#cdcbc6'; g.fillRect(0, 0, w, h);
            for (let i = 0; i < 1400; i++) { const v = 180 + Math.random() * 40; g.fillStyle = `rgba(${v},${v - 2},${v - 6},.25)`; g.fillRect(Math.random() * w, Math.random() * h, 3, 3); }
            for (let i = 0; i < 6; i++) { g.strokeStyle = 'rgba(70,64,58,.10)'; g.lineWidth = 6; g.beginPath(); g.arc(Math.random() * w, Math.random() * h, 40 + Math.random() * 80, Math.random() * 6, Math.random() * 6 + 2); g.stroke(); }
            g.strokeStyle = 'rgba(90,86,80,.55)'; g.lineWidth = 3; g.strokeRect(1.5, 1.5, w - 3, h - 3);
        });
        const patioW = PATIO.x2 - PATIO.x1, patioD = PATIO.z2 - PATIO.z1;
        add(plano(patioW, patioD, new THREE.MeshStandardMaterial({ map: conRepeticion(texConcreto, patioW / 6, patioD / 6), roughness: .92 }), (PATIO.x1 + PATIO.x2) / 2, 0, (PATIO.z1 + PATIO.z2) / 2), 'recibe');

        const matAmarillo = new THREE.MeshStandardMaterial({ color: 0xe8b923, roughness: .7 });
        const matBlancoPiso = new THREE.MeshStandardMaterial({ color: 0xf1f1ee, roughness: .8 });
        const matBase = new THREE.MeshStandardMaterial({ color: 0xa9adb1, roughness: .9 });
        const matTecho = new THREE.MeshStandardMaterial({ color: 0xc7cbcf, roughness: .8, metalness: .15 });
        const matLateral = new THREE.MeshStandardMaterial({ color: 0xdadde0, roughness: .85 });

        // Guarnición y banqueta
        const guar = new THREE.Mesh(new THREE.BoxGeometry(patioW - 6, 0.18, 0.3), matAmarillo);
        guar.position.set(PATIO.x1 + (patioW - 6) / 2 + 6, 0.09, PATIO.z1 + 0.15); scene.add(guar);
        const banq = new THREE.Mesh(new THREE.BoxGeometry(patioW - 6, 0.16, 2.2), new THREE.MeshStandardMaterial({ color: 0xb9b5ad, roughness: .95 }));
        banq.position.set(PATIO.x1 + (patioW - 6) / 2 + 6, 0.08, PATIO.z1 - 1.1); add(banq, 'recibe');

        // Cajones de estacionamiento (líneas blancas) y número
        CAJONES.forEach((c, i) => {
            [-2.3, 2.3].forEach(dz => scene.add(plano(20, 0.13, matBlancoPiso, c.x - 10, 0.012, c.z + dz)));
            if (i % 2 === 0) {
                const t = tex(64, 64, (g, w, h) => { g.fillStyle = 'rgba(255,255,255,.85)'; g.font = 'bold 40px Arial'; g.textAlign = 'center'; g.textBaseline = 'middle'; g.fillText(String(i + 1), w / 2, h / 2 + 2); });
                const n = plano(1.6, 1.6, new THREE.MeshBasicMaterial({ map: t, transparent: true, depthWrite: false }), c.x - 21, 0.015, c.z);
                n.rotation.z = Math.PI / 2;
                scene.add(n);
            }
        });
        // Línea de tope de cajones
        scene.add(plano(0.16, CAJONES[CAJONES.length - 1].z - CAJONES[0].z + 4.6, matAmarillo, CAJONES[0].x + 0.4, 0.012, (CAJONES[0].z + CAJONES[CAJONES.length - 1].z) / 2));

        // Naves
        const texPaneles = tex(512, 512, (g, w, h) => {
            g.fillStyle = '#e3e6e9'; g.fillRect(0, 0, w, h);
            const grad = g.createLinearGradient(0, 0, 0, h); grad.addColorStop(0, 'rgba(255,255,255,.18)'); grad.addColorStop(1, 'rgba(0,0,0,.06)');
            g.fillStyle = grad; g.fillRect(0, 0, w, h);
            g.strokeStyle = 'rgba(120,128,136,.55)'; g.lineWidth = 3;
            [.18, .4, .62, .82].forEach(f => { g.beginPath(); g.moveTo(0, h * f); g.lineTo(w, h * f); g.stroke(); });
            g.lineWidth = 4; g.beginPath(); g.moveTo(2, 0); g.lineTo(2, h); g.stroke();
        });
        const texLamina = tex(64, 256, (g, w, h) => {
            for (let x = 0; x < w; x += 8) { g.fillStyle = (x / 8) % 2 ? '#d5d9dc' : '#e2e5e8'; g.fillRect(x, 0, 8, h); }
            g.fillStyle = 'rgba(0,0,0,.06)'; g.fillRect(0, h - 30, w, 30);
        });
        function nave(c, texFachada, anchoTile) {
            const largo = c.z2 - c.z1;
            const fachada = new THREE.MeshStandardMaterial({ map: conRepeticion(texFachada, largo / anchoTile, 1), roughness: .82, metalness: .05 });
            const n = new THREE.Mesh(new THREE.BoxGeometry(c.fondo, c.alto, largo), [matLateral, fachada, matTecho, matLateral, matLateral, matLateral]);
            n.position.set(X0 + c.fondo / 2, c.alto / 2, (c.z1 + c.z2) / 2);
            add(n);
            const remate = new THREE.Mesh(new THREE.BoxGeometry(0.35, 0.45, largo + 0.2), matTecho);
            remate.position.set(X0 - 0.15, c.alto + 0.1, (c.z1 + c.z2) / 2); scene.add(remate);
            const zoclo = new THREE.Mesh(new THREE.BoxGeometry(0.12, 0.7, largo), matBase);
            zoclo.position.set(X0 - 0.06, 0.35, (c.z1 + c.z2) / 2); scene.add(zoclo);
        }
        nave(CUERPO_ALTO, texPaneles, 8);
        nave(CUERPO_BAJO, texLamina, 2);
        const columna = new THREE.Mesh(new THREE.BoxGeometry(0.6, CUERPO_ALTO.alto + 0.3, 0.6), matTecho);
        columna.position.set(X0 - 0.2, (CUERPO_ALTO.alto + 0.3) / 2, CUERPO_ALTO.z2); scene.add(columna);

        // Letrero de la planta en la fachada
        const texLetrero = tex(1024, 128, (g, w, h) => {
            g.fillStyle = '#5c2229'; g.fillRect(0, 0, w, h);
            g.fillStyle = '#fff'; g.font = '700 70px Poppins, "Segoe UI", Arial, sans-serif'; g.textAlign = 'center'; g.textBaseline = 'middle';
            g.fillText(cfg.letrero, w / 2, h / 2 + 4);
        });
        const letrero = new THREE.Mesh(new THREE.PlaneGeometry(22, 2.75), new THREE.MeshBasicMaterial({ map: texLetrero }));
        letrero.rotation.y = -Math.PI / 2;
        letrero.position.set(X0 - 0.08, CUERPO_ALTO.alto - 2.6, (CUERPO_ALTO.z1 + CUERPO_ALTO.z2) / 2 + 2);
        scene.add(letrero);

        // Andenes
        const matSello = new THREE.MeshStandardMaterial({ color: 0x15171a, roughness: .9 });
        const matTope = new THREE.MeshStandardMaterial({ color: 0x0c0c0c, roughness: .8 });
        const texCortina = tex(128, 256, (g, w, h) => {
            g.fillStyle = '#eef0f2'; g.fillRect(0, 0, w, h);
            g.strokeStyle = 'rgba(110,118,126,.45)'; g.lineWidth = 2;
            for (let y = 12; y < h; y += 16) { g.beginPath(); g.moveTo(0, y); g.lineTo(w, y); g.stroke(); }
            g.fillStyle = 'rgba(40,44,48,.55)'; g.fillRect(w * .44, h - 26, w * .12, 6);
        });
        const matCortina = new THREE.MeshStandardMaterial({ map: texCortina, roughness: .7 });
        const ANCHO_PUERTA = 2.9, ALTO_PUERTA = 3.1;

        ctx.dibujarAndenes = () => {
        (ctx.gruposAnden || []).forEach(g => {
            scene.remove(g);
            g.traverse(o => { if (o.geometry) o.geometry.dispose(); });
        });
        (ctx.recursosAnden || []).forEach(r => r.dispose());
        ctx.gruposAnden = []; ctx.recursosAnden = []; ctx.lamparas = {};
        cfg.andenes.forEach(a => {
            const g = new THREE.Group();
            g.position.set(X0, 0, a.z);
            const y0 = DOCK_HEIGHT;
            [1, -1].forEach(s => {
                const lado = new THREE.Mesh(new THREE.BoxGeometry(0.42, ALTO_PUERTA + 0.5, 0.42), matSello);
                lado.position.set(-0.21, y0 + (ALTO_PUERTA + 0.5) / 2 - 0.15, s * (ANCHO_PUERTA / 2 + 0.21));
                lado.castShadow = true; g.add(lado);
                const franja = new THREE.Mesh(new THREE.PlaneGeometry(0.16, ALTO_PUERTA + 0.2), matAmarillo);
                franja.rotation.y = -Math.PI / 2;
                franja.position.set(-0.43, y0 + ALTO_PUERTA / 2, s * (ANCHO_PUERTA / 2 + 0.21));
                g.add(franja);
                const tope = new THREE.Mesh(new THREE.BoxGeometry(0.22, 0.45, 0.28), matTope);
                tope.position.set(-0.11, y0 - 0.25, s * 0.95); g.add(tope);
                const guia = new THREE.Mesh(new THREE.PlaneGeometry(10, 0.14), matAmarillo);
                guia.rotation.x = -Math.PI / 2; guia.position.set(-5.3, 0.012, s * 1.75); g.add(guia);
            });
            const cab = new THREE.Mesh(new THREE.BoxGeometry(0.55, 0.7, ANCHO_PUERTA + 0.84), matSello);
            cab.position.set(-0.27, y0 + ALTO_PUERTA + 0.3, 0); cab.castShadow = true; g.add(cab);
            const cortina = new THREE.Mesh(new THREE.PlaneGeometry(ANCHO_PUERTA, ALTO_PUERTA), matCortina);
            cortina.rotation.y = -Math.PI / 2; cortina.position.set(-0.02, y0 + ALTO_PUERTA / 2, 0); g.add(cortina);

            // Semáforo del andén: verde libre, ámbar ocupado
            const mLampara = new THREE.MeshStandardMaterial({ color: 0x3ccf6e, emissive: 0x1f9a4a, emissiveIntensity: 1.4 });
            const lampara = new THREE.Mesh(new THREE.BoxGeometry(0.25, 0.3, 0.42), mLampara);
            lampara.position.set(-0.4, y0 + ALTO_PUERTA + 1.05, ANCHO_PUERTA / 2 + 0.35); g.add(lampara);

            // Número del andén
            const texNum = tex(128, 96, (gg, w, h) => {
                gg.fillStyle = '#2b2f35'; gg.fillRect(0, 0, w, h);
                gg.fillStyle = '#fff'; gg.font = 'bold 60px Poppins, Arial, sans-serif'; gg.textAlign = 'center'; gg.textBaseline = 'middle';
                gg.fillText(String(a.codigo), w / 2, h / 2 + 3, w - 8);
            });
            const num = new THREE.Mesh(new THREE.PlaneGeometry(1.1, 0.82), new THREE.MeshBasicMaterial({ map: texNum }));
            num.rotation.y = -Math.PI / 2; num.position.set(-0.05, y0 + ALTO_PUERTA + 1.05, -0.2); g.add(num);

            ctx.lamparas[a.n] = mLampara;
            ctx.gruposAnden.push(g); ctx.recursosAnden.push(mLampara, texNum, num.material); scene.add(g);
        });
        };
        ctx.dibujarAndenes();

        // Portón a nivel de piso
        const marco = new THREE.Mesh(new THREE.BoxGeometry(0.18, PORTON.alto + 0.3, PORTON.ancho + 0.4), matBase);
        marco.position.set(X0 - 0.09, (PORTON.alto + 0.3) / 2, PORTON.z); scene.add(marco);
        const hoja = new THREE.Mesh(new THREE.PlaneGeometry(PORTON.ancho, PORTON.alto), new THREE.MeshStandardMaterial({ map: conRepeticion(texCortina, 1.6, 1.4), roughness: .75, color: 0xd6dadd }));
        hoja.rotation.y = -Math.PI / 2; hoja.position.set(X0 - 0.2, PORTON.alto / 2, PORTON.z); scene.add(hoja);

        // Oficinas
        (function () {
            const o = OFICINAS, largo = o.z2 - o.z1;
            const matBlanco = new THREE.MeshStandardMaterial({ color: 0xf3f4f5, roughness: .8 });
            const matVidrio = new THREE.MeshStandardMaterial({ color: 0x23282e, roughness: .15, metalness: .6 });
            const ed = new THREE.Mesh(new THREE.BoxGeometry(o.fondo, o.alto, largo), matBlanco);
            ed.position.set(X0 - o.frente + o.fondo / 2, o.alto / 2, (o.z1 + o.z2) / 2); add(ed);
            const xF = X0 - o.frente - 0.02;
            [2.4, 6.1].forEach(y => { for (let z = o.z1 + 2.5; z < o.z2 - 6; z += 3.2) { const v = new THREE.Mesh(new THREE.BoxGeometry(0.06, 1.5, 2.3), matVidrio); v.position.set(xF, y, z); scene.add(v); } });
            const vent = new THREE.Mesh(new THREE.BoxGeometry(0.06, o.alto - 2.2, 4.2), matVidrio);
            vent.position.set(xF, (o.alto - 2.2) / 2 + 0.9, o.z2 - 3.6); scene.add(vent);
            const pretil = new THREE.Mesh(new THREE.BoxGeometry(o.fondo + 0.3, 0.6, largo + 0.3), matBlanco);
            pretil.position.set(ed.position.x, o.alto + 0.3, ed.position.z); scene.add(pretil);
        })();

        // Cuarto de máquinas y equipo azul al costado derecho
        const cuarto = new THREE.Mesh(new THREE.BoxGeometry(12, 4.2, 14), new THREE.MeshStandardMaterial({ color: 0x3a3e44, roughness: .85 }));
        cuarto.position.set(X0 + 6, 2.1, CUERPO_BAJO.z2 + 8); add(cuarto);
        const matAzul = new THREE.MeshStandardMaterial({ color: 0x2f6fb0, roughness: .6, metalness: .2 });
        [[X0 - 3, 67, 1.6, 1.4, 1.2], [X0 - 5.2, 69, 2.2, 1.8, 1.4], [X0 - 2.5, 70.5, 1, 2.4, 1]].forEach(([x, z, l, h, a]) => {
            const b = new THREE.Mesh(new THREE.BoxGeometry(l, h, a), matAzul); b.position.set(x, h / 2, z); add(b, 'proyecta');
        });

        // Árboles
        const matTronco = new THREE.MeshStandardMaterial({ color: 0x5a4632, roughness: 1 });
        const matFollaje = [0x4f7a3a, 0x5d8a43, 0x46702f].map(c => new THREE.MeshStandardMaterial({ color: c, roughness: 1, flatShading: true }));
        const geoCopa = new THREE.IcosahedronGeometry(1, 1);
        const arbol = (x, z, s = 1) => {
            const g = new THREE.Group();
            const tr = new THREE.Mesh(new THREE.CylinderGeometry(0.12 * s, 0.18 * s, 2.2 * s, 6), matTronco); tr.position.y = 1.1 * s; g.add(tr);
            for (let i = 0; i < 3; i++) {
                const c = new THREE.Mesh(geoCopa, matFollaje[i % 3]);
                c.scale.setScalar((1.3 + Math.random() * .5) * s);
                c.position.set((Math.random() - .5) * 1.2 * s, (2.6 + Math.random() * .9) * s, (Math.random() - .5) * 1.2 * s);
                g.add(c);
            }
            g.position.set(x, 0, z);
            g.traverse(o => { if (o.isMesh) o.castShadow = true; });
            scene.add(g);
        };
        arbol(X0 - OFICINAS.frente - 3.5, -46, 1.1);
        arbol(X0 - OFICINAS.frente - 4, -38.5, .9);
        for (let x = PATIO.x1 + 4; x < X0 - 14; x += 7.5) arbol(x, PATIO.z1 - 4.5 - Math.random() * 2, .8 + Math.random() * .5);
        for (let z = PATIO.z1; z < PATIO.z2; z += 9) if (Math.abs(z - ACCESO.z) > 12) arbol(PATIO.x1 - 5 - Math.random() * 2, z, .8 + Math.random() * .4);

        // Cerca perimetral (lado del acceso) con hueco para la caseta
        const matPoste = new THREE.MeshStandardMaterial({ color: 0x5b6168, metalness: .5, roughness: .5 });
        const matMalla = new THREE.MeshStandardMaterial({ color: 0x8d949b, transparent: true, opacity: .35, side: THREE.DoubleSide, depthWrite: false });
        const tramo = (z1, z2) => {
            const largo = z2 - z1;
            const malla = new THREE.Mesh(new THREE.PlaneGeometry(largo, 2.2), matMalla);
            malla.rotation.y = Math.PI / 2; malla.position.set(PATIO.x1, 1.1, (z1 + z2) / 2); scene.add(malla);
            for (let z = z1; z <= z2; z += 4) { const p = new THREE.Mesh(new THREE.BoxGeometry(0.1, 2.4, 0.1), matPoste); p.position.set(PATIO.x1, 1.2, z); scene.add(p); }
        };
        tramo(PATIO.z1, ACCESO.z - ACCESO.ancho / 2);
        tramo(ACCESO.z + ACCESO.ancho / 2, PATIO.z2);

        // Camino de acceso (asfalto) y caseta con pluma
        const matAsfalto = new THREE.MeshStandardMaterial({ color: 0x4a4d52, roughness: .95 });
        add(plano(260, ACCESO.ancho, matAsfalto, PATIO.x1 - 130, 0.005, ACCESO.z), 'recibe');
        for (let x = PATIO.x1 - 6; x > PATIO.x1 - 260; x -= 8) scene.add(plano(4, 0.18, matBlancoPiso, x, 0.012, ACCESO.z));
        const caseta = new THREE.Mesh(new THREE.BoxGeometry(3, 3, 3), new THREE.MeshStandardMaterial({ color: 0xf3f4f5, roughness: .8 }));
        caseta.position.set(PATIO.x1 + 1, 1.5, ACCESO.z - ACCESO.ancho / 2 - 2); add(caseta);
        const techoCaseta = new THREE.Mesh(new THREE.BoxGeometry(3.6, 0.25, 3.6), new THREE.MeshStandardMaterial({ color: 0x8d3e46, roughness: .6 }));
        techoCaseta.position.set(caseta.position.x, 3.12, caseta.position.z); scene.add(techoCaseta);
        const vidrioCaseta = new THREE.Mesh(new THREE.BoxGeometry(3.04, 1.1, 2.2), new THREE.MeshStandardMaterial({ color: 0x23282e, roughness: .15, metalness: .6 }));
        vidrioCaseta.position.set(caseta.position.x, 1.9, caseta.position.z); scene.add(vidrioCaseta);
        const pluma = new THREE.Mesh(new THREE.BoxGeometry(0.12, 0.12, ACCESO.ancho - 1.5), new THREE.MeshStandardMaterial({ color: 0xd94a3a, roughness: .5 }));
        pluma.position.set(PATIO.x1 - 0.5, 1.1, ACCESO.z + 0.3); scene.add(pluma);
        ctx.pluma = pluma;

        // Texto del acceso pintado en el piso
        const texAcceso = tex(512, 128, (g, w, h) => { g.fillStyle = 'rgba(255,255,255,.9)'; g.font = 'bold 84px Arial'; g.textAlign = 'center'; g.textBaseline = 'middle'; g.fillText('ACCESO', w / 2, h / 2 + 4); });
        const letreroPiso = plano(10, 2.5, new THREE.MeshBasicMaterial({ map: texAcceso, transparent: true, depthWrite: false }), PATIO.x1 + 8, 0.015, ACCESO.z);
        letreroPiso.rotation.z = -Math.PI / 2;
        scene.add(letreroPiso);
    }

    // =====================================================================
    // Posiciones de cada estado
    // =====================================================================
    // Ángulo para que el frente (-X local) apunte en la dirección (dx, dz)
    const yawFrente = (dx, dz) => Math.atan2(dz, -dx);
    const yawReversa = (dx, dz) => Math.atan2(-dz, dx);

    function poseAnden(ctx, n) {
        const a = ctx.cfg.andenes.find(x => x.n === n);
        return { zona: 'anden', n, pos: new THREE.Vector3(X0 - 0.45, 0, a.z), yaw: 0 };
    }
    function poseCajon(i) {
        const c = CAJONES[i];
        return { zona: 'cajon', i, pos: new THREE.Vector3(c.x, 0, c.z), yaw: 0 };
    }
    function poseFila(i, total) {
        // En la fila el frente apunta a la caseta (+X)
        const largo = total || 20;
        const x = PATIO.x1 - 4 - largo - i * (largo + 3.5);
        return { zona: 'fila', i, pos: new THREE.Vector3(x, 0, ACCESO.z - 2.6), yaw: Math.PI };
    }
    const PUNTOS = {
        afuera: () => new THREE.Vector3(PATIO.x1 - 150, 0, ACCESO.z - 2.6),
        entrada: () => new THREE.Vector3(PATIO.x1 + 12, 0, ACCESO.z),
        salidaInt: () => new THREE.Vector3(PATIO.x1 + 12, 0, ACCESO.z + 2.6),
        salidaExt: () => new THREE.Vector3(PATIO.x1 - 170, 0, ACCESO.z + 2.6)
    };

    // Ruta entre dos poses: lista de puntos con indicación de reversa
    function ruta(desde, hacia, total) {
        const pts = [{ p: desde.pos.clone() }];
        // Avanzar en la fila de acceso: en línea recta por la carretera
        if (hacia.zona === 'fila') { pts.push({ p: hacia.pos.clone() }); return pts; }
        const desdeAfuera = !desde.zona || desde.zona === 'fila' || desde.zona === 'afuera';
        if (hacia.zona === 'salida') {
            if (!desdeAfuera) pts.push({ p: new THREE.Vector3(desde.pos.x - total - 4, 0, desde.pos.z) });
            pts.push({ p: PUNTOS.salidaInt() }, { p: PUNTOS.salidaExt() });
            return pts;
        }
        if (desdeAfuera) {
            if (desde.zona !== 'fila' || desde.pos.x < PATIO.x1 - 40) pts.push({ p: new THREE.Vector3(PATIO.x1 - 8, 0, ACCESO.z - 2.6) });
            pts.push({ p: PUNTOS.entrada() });
        } else {
            pts.push({ p: new THREE.Vector3(desde.pos.x - total - 3, 0, desde.pos.z) });
        }
        if (hacia.zona === 'anden') {
            // Se acerca de frente y entra de reversa al andén
            pts.push({ p: new THREE.Vector3(hacia.pos.x - total - 9, 0, hacia.pos.z) });
            pts.push({ p: hacia.pos.clone(), reversa: true });
        } else if (hacia.zona === 'cajon') {
            pts.push({ p: new THREE.Vector3(hacia.pos.x - total - 6, 0, hacia.pos.z) });
            pts.push({ p: hacia.pos.clone(), reversa: true });
        } else {
            pts.push({ p: hacia.pos.clone() });
        }
        return pts;
    }

    // =====================================================================
    // Escena por planta
    // =====================================================================
    const escenas = [];

    function mensajeEscena(ctxOrSection, texto, error) {
        const el = (ctxOrSection.section || ctxOrSection).querySelector('[data-msg]');
        if (!el) return;
        if (!texto) { el.hidden = true; return; }
        el.hidden = false;
        el.innerHTML = `<div>${error ? '<i class="bi bi-exclamation-triangle" style="font-size:26px;color:#f0a39b"></i>' : '<div class="spin"></div>'}<div style="margin-top:6px">${esc(texto)}</div></div>`;
    }

    function crearEscena(section, plantaKey) {
        if (!hay3D) {
            mensajeEscena(section, 'No se pudo cargar la librería 3D. Revisa la conexión a internet y recarga la página. La lista sigue funcionando.', true);
            return null;
        }
        const canvas = section.querySelector('canvas');
        const wrap = section.querySelector('.scene');
        let renderer;
        try {
            renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: 'high-performance' });
        } catch (e) {
            mensajeEscena(section, 'Este equipo no pudo iniciar la vista 3D (WebGL). La lista sigue funcionando.', true);
            return null;
        }
        renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 1.75));
        renderer.shadowMap.enabled = true;
        renderer.shadowMap.type = THREE.PCFSoftShadowMap;
        renderer.outputEncoding = THREE.sRGBEncoding;
        renderer.physicallyCorrectLights = true;
        renderer.toneMapping = THREE.ACESFilmicToneMapping;
        renderer.toneMappingExposure = 1.05;

        const scene = new THREE.Scene();
        const camera = new THREE.PerspectiveCamera(48, 1, 0.5, 1200);
        const controls = new THREE.OrbitControls(camera, canvas);
        controls.enableDamping = true;
        controls.dampingFactor = .09;
        controls.maxPolarAngle = Math.PI / 2 - 0.05;
        controls.minDistance = 8;
        controls.maxDistance = 320;
        controls.screenSpacePanning = false;

        const ctx = {
            section, wrap, canvas, renderer, scene, camera, controls,
            planta: plantaKey, cfg: PLANTAS[plantaKey] || PLANTAS['PLANTA 1'],
            camiones: new Map(),   // uid → { g, pose, anim }
            cajonDe: new Map(),    // uid → índice de cajón (para que no brinquen de lugar)
            lamparas: {},
            extraFila: null,
            tween: null,
            dirty: true,
            vista: 'general',
            hoverUid: null
        };

        try {
            construirCEDIS(ctx);
        } catch (e) {
            console.error(e);
            mensajeEscena(section, 'No se pudo dibujar el patio. La lista sigue funcionando.', true);
            return null;
        }

        controls.addEventListener('change', () => { ctx.dirty = true; });
        controls.addEventListener('start', () => {
            ctx.tween = null;
            ctx.vista = null;
            section.querySelectorAll('.p3-views button').forEach(b => b.classList.remove('is-on'));
        });

        // Tamaño
        const ajustar = () => {
            const w = Math.max(1, wrap.clientWidth), h = Math.max(1, wrap.clientHeight);
            renderer.setSize(w, h, false);
            camera.aspect = w / h;
            camera.updateProjectionMatrix();
            ctx.dirty = true;
        };
        if ('ResizeObserver' in window) new ResizeObserver(ajustar).observe(wrap);
        else window.addEventListener('resize', ajustar);
        ajustar();

        // Vistas
        section.querySelectorAll('.p3-views button').forEach(b => b.addEventListener('click', () => irAVista(ctx, b.dataset.vista)));
        irAVista(ctx, 'general', true);

        // Clic y "hover" sobre las unidades
        const ray = new THREE.Raycaster();
        const v2 = new THREE.Vector2();
        let abajo = null;
        const hoverEl = section.querySelector('[data-hover]');
        function unidadEn(ev) {
            const r = canvas.getBoundingClientRect();
            v2.set(((ev.clientX - r.left) / r.width) * 2 - 1, -((ev.clientY - r.top) / r.height) * 2 + 1);
            ray.setFromCamera(v2, camera);
            ray.camera = camera;
            const objetivos = [];
            ctx.camiones.forEach(c => { if (c.g.visible) objetivos.push(c.g); });
            const hit = ray.intersectObjects(objetivos, true).find(h => h.object.userData.uid !== undefined && h.object !== h.object.parent?.userData?.halo);
            return hit ? hit.object.userData.uid : null;
        }
        canvas.addEventListener('pointerdown', e => { abajo = { x: e.clientX, y: e.clientY }; });
        canvas.addEventListener('pointerup', e => {
            if (!abajo) return;
            const movio = Math.hypot(e.clientX - abajo.x, e.clientY - abajo.y) > 5;
            abajo = null;
            if (movio) return;
            const uid = unidadEn(e);
            if (uid) seleccionar(ctx.planta, uid, 'escena');
        });
        let pendienteHover = false;
        canvas.addEventListener('pointermove', e => {
            if (pendienteHover || e.buttons) return;
            pendienteHover = true;
            requestAnimationFrame(() => {
                pendienteHover = false;
                const uid = unidadEn(e);
                canvas.style.cursor = uid ? 'pointer' : '';
                if (uid && hoverEl) {
                    const u = estado.porPlanta[ctx.planta]?.find(x => x.id === uid);
                    if (u) {
                        const r = wrap.getBoundingClientRect();
                        hoverEl.textContent = `${u.nombre} · ${estadoDetalle(u)}`;
                        hoverEl.style.left = (e.clientX - r.left) + 'px';
                        hoverEl.style.top = (e.clientY - r.top) + 'px';
                        hoverEl.hidden = false;
                        return;
                    }
                }
                if (hoverEl) hoverEl.hidden = true;
            });
        });
        canvas.addEventListener('pointerleave', () => { if (hoverEl) hoverEl.hidden = true; canvas.style.cursor = ''; });

        mensajeEscena(section, null);
        return ctx;
    }

    // ---------- Cámara ----------
    const VISTAS = {
        general: () => ({ pos: [X0 - 100, 48, 78], target: [X0 - 30, 0, 14] }),
        andenes: () => ({ pos: [X0 - 62, 19, 4], target: [X0, 4, 6] }),
        acceso: () => ({ pos: [PATIO.x1 - 58, 26, -26], target: [PATIO.x1 - 10, 0, ACCESO.z] }),
        arriba: () => ({ pos: [X0 - 38, 175, 10.01], target: [X0 - 38, 0, 10] })
    };
    function irAVista(ctx, nombre, inmediato) {
        const v = VISTAS[nombre]?.();
        if (!v) return;
        ctx.vista = nombre;
        ctx.section.querySelectorAll('.p3-views button').forEach(b => b.classList.toggle('is-on', b.dataset.vista === nombre));
        volarA(ctx, new THREE.Vector3(...v.pos), new THREE.Vector3(...v.target), inmediato);
    }
    function volarA(ctx, pos, target, inmediato) {
        if (inmediato || reducirMov) {
            ctx.camera.position.copy(pos);
            ctx.controls.target.copy(target);
            ctx.controls.update();
            ctx.tween = null; ctx.dirty = true;
            return;
        }
        ctx.tween = { t0: performance.now(), dur: 950, p0: ctx.camera.position.clone(), q0: ctx.controls.target.clone(), p1: pos, q1: target };
    }
    function enfocarUnidad(ctx, uid) {
        const c = ctx.camiones.get(uid);
        if (!c) return;
        const centro = new THREE.Vector3(-c.g.userData.total / 2, 0, 0).applyAxisAngle(new THREE.Vector3(0, 1, 0), c.g.rotation.y).add(c.g.position);
        centro.y = 1.5;
        const pos = centro.clone().add(new THREE.Vector3(-20, 13, 17));
        ctx.vista = null;
        ctx.section.querySelectorAll('.p3-views button').forEach(b => b.classList.remove('is-on'));
        volarA(ctx, pos, centro);
    }

    // ---------- Sincronizar camiones con los datos ----------
    function sincronizarEscena(ctx, lista) {
        const enSitio = lista.filter(u => u.estado !== 'salida');
        const andenes = ctx.cfg.andenes.map(a => a.n);
        const ocupados = new Map();   // n → uid
        const destino = new Map();    // uid → pose

        // Reservado no significa físicamente colocado. Nunca se inventa un andén.
        const reservados = new Set();
        enSitio.filter(u => u.andenId && u.estatus === 'ANDEN_ASIGNADO').forEach(u => reservados.add(u.andenId));
        enSitio.filter(u => u.estado === 'carga' && u.andenId && u.colocacion && andenes.includes(u.andenId) && !ocupados.has(u.andenId))
            .forEach(u => { ocupados.set(u.andenId, u.id); destino.set(u.id, poseAnden(ctx, u.andenId)); });
        // 3) En patio (o en andén sin lugar): cajón estable
        const cajonesUsados = new Set();
        ctx.cajonDe.forEach((i, uid) => { if (!enSitio.some(u => u.id === uid && !destino.has(uid))) ctx.cajonDe.delete(uid); });
        ctx.cajonDe.forEach(i => cajonesUsados.add(i));
        enSitio.filter(u => (u.estado === 'patio' || u.estado === 'carga') && !destino.has(u.id)).forEach(u => {
            let i = ctx.cajonDe.get(u.id);
            if (i === undefined) {
                i = ORDEN_CAJONES.find(k => !cajonesUsados.has(k));
                if (i === undefined) return;
                ctx.cajonDe.set(u.id, i); cajonesUsados.add(i);
            }
            destino.set(u.id, poseCajon(i));
        });
        // 4) Esperadas: fila afuera de la caseta, por hora de cita
        const fila = enSitio.filter(u => u.estado === 'espera')
            .sort((a, b) => (a.cita?.getTime() ?? Infinity) - (b.cita?.getTime() ?? Infinity));
        fila.slice(0, MAX_FILA_VISIBLE).forEach((u, i) => destino.set(u.id, poseFila(i, 20)));
        actualizarExtraFila(ctx, Math.max(0, fila.length - MAX_FILA_VISIBLE));

        // Semáforos de andén
        ctx.cfg.andenes.forEach(a => {
            const m = ctx.lamparas[a.n];
            if (!m) return;
            const registro = ctx.catalogo?.find(d => String(d.id) === a.n);
            const reservado = reservados.has(a.n) || registro?.estado === 'ANDEN_ASIGNADO';
            const ocupado = ocupados.has(a.n) || registro?.ocupante != null;
            m.color.setHex(reservado ? 0xf0a020 : ocupado ? 0xd84a37 : 0x3ccf6e);
            m.emissive.setHex(reservado ? 0xc06a00 : ocupado ? 0xa3281c : 0x1f9a4a);
        });
        const chip = ctx.section.querySelector('[data-docks]');
        if (chip) chip.textContent = `${(ctx.catalogo || []).filter(a => a.ocupante != null).length} / ${(ctx.catalogo || []).length}`;

        // Crear, mover o retirar
        const ahora = performance.now();
        const porId = new Map(lista.map(u => [u.id, u]));
        destino.forEach((pose, uid) => {
            const u = porId.get(uid);
            let c = ctx.camiones.get(uid);
            if (!c) {
                const g = crearCamion(u);
                ctx.scene.add(g);
                c = { g, pose: null, anim: null, estado: u.estado };
                ctx.camiones.set(uid, c);
                // En la primera carga aparecen en su lugar; después llegan desde la carretera
                const desde = estado.primera || reducirMov ? null : { zona: 'afuera', pos: PUNTOS.afuera() };
                if (desde) iniciarAnimacion(c, desde, pose, ahora);
                else colocar(c.g, pose);
            } else if (!mismaPose(c.pose, pose)) {
                if (reducirMov) colocar(c.g, pose);
                else iniciarAnimacion(c, c.anim ? poseActual(c) : c.pose, pose, ahora);
            }
            c.pose = pose;
            c.g.userData.sprite.userData.nivel = pose.zona === 'cajon' ? pose.i % 2 : (pose.zona === 'fila' ? pose.i % 2 : 0);
            if (c.estado !== u.estado) {
                c.estado = u.estado;
                c.g.userData.halo.material.map = texturaHalo(u.estado);
                c.g.userData.halo.material.needsUpdate = true;
            }
            dibujarEtiqueta(c.g.userData.sprite, u, estado.sel[ctx.planta] === uid);
            c.salir = false;
        });
        // Las que ya no están en sitio (salida o fuera de la lista)
        ctx.camiones.forEach((c, uid) => {
            if (destino.has(uid)) return;
            const u = porId.get(uid);
            if (c.salir) return;
            c.salir = true;
            if (u && u.estado === 'salida' && !reducirMov && !estado.primera) {
                const pose = { zona: 'salida', pos: PUNTOS.salidaExt(), yaw: yawFrente(-1, 0) };
                iniciarAnimacion(c, c.anim ? poseActual(c) : c.pose, pose, ahora, () => retirar(ctx, uid));
                c.g.userData.halo.material.map = texturaHalo('salida');
                if (u) dibujarEtiqueta(c.g.userData.sprite, u, false);
            } else {
                retirar(ctx, uid);
            }
        });
        ctx.dirty = true;
    }
    function mismaPose(a, b) {
        if (!a || !b) return false;
        return a.zona === b.zona && a.pos.distanceTo(b.pos) < 0.01;
    }
    function colocar(g, pose) {
        g.position.copy(pose.pos);
        g.rotation.y = pose.yaw;
    }
    function retirar(ctx, uid) {
        const c = ctx.camiones.get(uid);
        if (!c) return;
        ctx.scene.remove(c.g);
        c.g.traverse(o => {
            if (o.isSprite) { o.material.map?.dispose(); o.material.dispose(); }
            if (o === c.g.userData.halo) { o.geometry.dispose(); o.material.dispose(); }
        });
        ctx.camiones.delete(uid);
        ctx.dirty = true;
    }
    function poseActual(c) {
        return { zona: 'transito', pos: c.g.position.clone(), yaw: c.g.rotation.y };
    }

    // Movimiento sobre la ruta (rápido: es un monitor, no una simulación)
    function iniciarAnimacion(c, desde, hacia, ahora, alTerminar) {
        const total = c.g.userData.total;
        const pts = ruta(desde || { zona: 'afuera', pos: PUNTOS.afuera() }, hacia, total);
        const segs = [];
        let largo = 0;
        for (let i = 1; i < pts.length; i++) {
            const a = pts[i - 1].p, b = pts[i].p;
            const d = a.distanceTo(b);
            if (d < 0.05) continue;
            const dx = b.x - a.x, dz = b.z - a.z;
            segs.push({ a, b, d, ini: largo, yaw: pts[i].reversa ? yawReversa(dx, dz) : yawFrente(dx, dz) });
            largo += d;
        }
        if (!segs.length) { colocar(c.g, hacia); c.anim = null; alTerminar?.(); return; }
        const dur = Math.min(9000, Math.max(1800, largo / 22 * 1000));
        if (!desde || desde.zona === 'afuera' || desde.zona === 'transito') c.g.position.copy(segs[0].a);
        if (desde && desde.yaw !== undefined) c.g.rotation.y = desde.yaw;
        else c.g.rotation.y = segs[0].yaw;
        c.anim = { t0: ahora, dur, segs, largo, yawFinal: hacia.yaw, alTerminar };
    }
    function difAngulo(a, b) {
        let d = (b - a) % (Math.PI * 2);
        if (d > Math.PI) d -= Math.PI * 2;
        if (d < -Math.PI) d += Math.PI * 2;
        return d;
    }
    function avanzarCamiones(ctx, ahora, dt) {
        let activo = false;
        ctx.camiones.forEach(c => {
            const an = c.anim;
            if (!an) return;
            activo = true;
            const k = Math.min(1, (ahora - an.t0) / an.dur);
            const e = k < .5 ? 2 * k * k : 1 - Math.pow(-2 * k + 2, 2) / 2;
            const s = e * an.largo;
            const seg = an.segs.find(x => s <= x.ini + x.d) || an.segs[an.segs.length - 1];
            const f = Math.min(1, Math.max(0, (s - seg.ini) / seg.d));
            c.g.position.lerpVectors(seg.a, seg.b, f);
            const objetivo = k >= 1 ? an.yawFinal : seg.yaw;
            const giro = difAngulo(c.g.rotation.y, objetivo);
            c.g.rotation.y += giro * Math.min(1, dt * 0.006);
            if (k >= 1) {
                c.g.rotation.y = an.yawFinal ?? c.g.rotation.y;
                c.anim = null;
                an.alTerminar?.();
            }
        });
        return activo;
    }
    function avanzarTween(ctx, ahora) {
        const t = ctx.tween;
        if (!t) return false;
        const k = Math.min(1, (ahora - t.t0) / t.dur);
        const e = k < .5 ? 4 * k * k * k : 1 - Math.pow(-2 * k + 2, 3) / 2;
        ctx.camera.position.lerpVectors(t.p0, t.p1, e);
        ctx.controls.target.lerpVectors(t.q0, t.q1, e);
        if (k >= 1) ctx.tween = null;
        return true;
    }

    // Indicador "+N en camino" al final de la fila
    function actualizarExtraFila(ctx, n) {
        if (!n) { if (ctx.extraFila) ctx.extraFila.visible = false; return; }
        if (!ctx.extraFila) {
            ctx.extraFila = new THREE.Sprite(new THREE.SpriteMaterial({ transparent: true, depthTest: false }));
            ctx.extraFila.center.set(0.5, 0);
            ctx.extraFila.renderOrder = 20;
            ctx.scene.add(ctx.extraFila);
        }
        const c = document.createElement('canvas'); c.width = 384; c.height = 110;
        const g = c.getContext('2d');
        g.fillStyle = 'rgba(47,111,176,.92)'; rectRedondo(g, 4, 4, 376, 100, 24); g.fill();
        g.fillStyle = '#fff'; g.font = '700 46px Poppins, Arial, sans-serif'; g.textAlign = 'center'; g.textBaseline = 'middle';
        g.fillText(`+${n} en camino`, 192, 56);
        ctx.extraFila.material.map?.dispose();
        ctx.extraFila.material.map = new THREE.CanvasTexture(c);
        ctx.extraFila.material.map.encoding = THREE.sRGBEncoding;
        ctx.extraFila.material.needsUpdate = true;
        ctx.extraFila.scale.set(7, 2, 1);
        const ultima = poseFila(MAX_FILA_VISIBLE, 20);
        ctx.extraFila.position.set(ultima.pos.x + 10, 1.5, ultima.pos.z);
        ctx.extraFila.visible = true;
    }

    // Ciclo de dibujo: solo se redibuja cuando algo cambió (ahorra equipo en pantallas de piso)
    let ultimoCuadro = performance.now();
    function ciclo(ahora) {
        requestAnimationFrame(ciclo);
        const dt = Math.min(100, ahora - ultimoCuadro);
        ultimoCuadro = ahora;
        if (document.hidden) return;
        escenas.forEach(ctx => {
            if (ctx.section.hidden || !ctx.wrap.clientWidth) return;
            let cambio = ctx.dirty;
            if (avanzarTween(ctx, ahora)) cambio = true;
            if (avanzarCamiones(ctx, ahora, dt)) cambio = true;
            if (ctx.controls.update()) cambio = true;
            if (cambio) {
                ajustarEtiquetas(ctx);
                ctx.renderer.render(ctx.scene, ctx.camera);
                ctx.dirty = false;
            }
        });
    }

    // =====================================================================
    // Interfaz: KPIs, lista y detalle
    // =====================================================================
    const secciones = [...root.querySelectorAll('section.plant[data-site]')];
    const estado = {
        porPlanta: { 'PLANTA 1': [], 'TIF 776': [] },
        sel: {},                // planta → uid
        filtro: {},             // planta → estado | 'todos'
        busqueda: {},           // planta → texto
        prev: new Map(),        // planta|uid → estado anterior (para detectar llegadas)
        primera: true
    };

    function seccionDe(planta) { return secciones.find(s => s.dataset.site === planta); }
    function escenaDe(planta) { return escenas.find(c => c.planta === planta); }

    function esDeHoy(d) { return d && d.toDateString() === new Date().toDateString(); }

    function renderKpis(planta, lista) {
        const s = seccionDe(planta);
        if (!s) return;
        const n = { espera: 0, patio: 0, carga: 0, salida: 0 };
        lista.forEach(u => {
            if (u.estado === 'salida') { if (!u.salida || esDeHoy(u.salida)) n.salida++; }
            else n[u.estado]++;
        });
        Object.keys(n).forEach(k => {
            const b = s.querySelector(`[data-k="${k}"]`);
            if (!b) return;
            const nuevo = String(n[k]);
            if (b.textContent !== nuevo && b.textContent !== '—') { b.classList.remove('flash'); void b.offsetWidth; b.classList.add('flash'); }
            b.textContent = nuevo;
        });
        const total = n.patio + n.carga;
        const lbl = s.querySelector('[data-total]');
        if (lbl) lbl.textContent = total ? `${total} unidad${total === 1 ? '' : 'es'} en sitio` : 'Sin unidades en sitio';
    }

    function textoTiempo(u) {
        const ahora = Date.now();
        if (u.estado === 'espera') return u.cita ? `Cita ${fmtFechaHora(u.cita)}` : 'Sin hora de cita';
        if (u.estado === 'salida') {
            const dur = u.llegada && u.salida ? fmtDuracion(u.salida - u.llegada) : '';
            return (u.salida ? `Salió ${fmtFechaHora(u.salida)}` : 'Salió') + (dur ? ` · estuvo ${dur}` : '');
        }
        if (!u.llegada) return 'Sin hora de llegada';
        return `${fmtDuracion(ahora - u.llegada)} en sitio`;
    }

    function renderLista(planta) {
        const s = seccionDe(planta);
        if (!s) return;
        const lista = estado.porPlanta[planta] || [];
        const filtro = estado.filtro[planta] || 'todos';
        const q = sinAcentos(estado.busqueda[planta] || '').toLowerCase().trim();

        const cuenta = { todos: lista.length, espera: 0, patio: 0, carga: 0, salida: 0 };
        lista.forEach(u => cuenta[u.estado]++);
        s.querySelectorAll('[data-c]').forEach(b => { b.textContent = cuenta[b.dataset.c] ?? 0; });

        const visibles = lista
            .filter(u => filtro === 'todos' || u.estado === filtro)
            .filter(u => !q || sinAcentos([u.placas, u.economico, u.transportista, u.operador, u.embarque, u.destino].join(' ')).toLowerCase().includes(q))
            .sort((a, b) => (ORDEN_ESTADO[a.estado] - ORDEN_ESTADO[b.estado])
                || String(a.anden || '').localeCompare(String(b.anden || ''), 'es', {numeric:true})
                || ((a.llegada?.getTime() ?? a.cita?.getTime() ?? 0) - (b.llegada?.getTime() ?? b.cita?.getTime() ?? 0)));

        const cont = s.querySelector('.list');
        if (!visibles.length) {
            cont.innerHTML = `<div class="p3-vacio"><i class="bi bi-truck"></i>${lista.length ? 'Ninguna unidad coincide con el filtro.' : 'No hay transportes registrados en esta planta.'}</div>`;
            return;
        }
        const sel = estado.sel[planta];
        cont.innerHTML = visibles.map(u => {
            const est = ESTADOS[u.estado];
            const perm = (u.estado === 'patio' || u.estado === 'carga') && u.llegada ? nivelPermanencia(Date.now() - u.llegada) : '';
            const donde = u.anden ? `Andén ${u.anden} · ` : '';
            return `<button type="button" class="unit" data-id="${esc(u.id)}" aria-pressed="${u.id === sel}" style="--unit:${est.color}">
                        <strong>${esc(u.nombre)}</strong><span class="state">${esc(estadoDetalle(u))}</span>
                        <small>${esc(u.transportista || u.operador || 'Sin línea transportista')}${u.embarque ? ' · Emb. ' + esc(u.embarque) : ''}</small>
                        <small class="${perm}">${esc(donde + textoTiempo(u))}</small>
                    </button>`;
        }).join('');
    }

    function renderDetalle(planta) {
        const s = seccionDe(planta);
        if (!s) return;
        const det = s.querySelector('.detail');
        const uid = estado.sel[planta];
        const u = uid ? (estado.porPlanta[planta] || []).find(x => x.id === uid) : null;
        if (!u) {
            det.innerHTML = '<small>Selecciona un transporte en la lista o en el dibujo para ver su información.</small>';
            return;
        }
        const est = ESTADOS[u.estado];
        const permMs = u.llegada ? ((u.salida || (u.estado === 'salida' ? null : new Date())) - u.llegada) : 0;
        const filas = [
            ['Línea transportista', u.transportista],
            ['Operador', u.operador],
            ['Tipo de unidad', u.tipo],
            ['No. económico', u.economico],
            ['Embarque', u.embarque],
            ['Destino / cliente', u.destino],
            ['Movimiento', u.motivo],
            ['Andén', u.anden ? `Andén ${u.anden}` : (u.estado === 'carga' ? 'Sin número en el registro' : '')],
            ['Asignación', fmtFechaHora(u.asignacion)],
            ['Colocación', fmtFechaHora(u.colocacion)],
            ['Cita', u.cita ? fmtFechaHora(u.cita) : ''],
            ['Llegada', u.llegada ? fmtFechaHora(u.llegada) : ''],
            ['Salida', u.salida ? fmtFechaHora(u.salida) : ''],
            ['Permanencia', permMs > 0 ? fmtDuracion(permMs) : '', nivelPermanencia(permMs)]
        ].filter(f => f[1]);
        det.innerHTML = `
            <div class="p3-det-head" style="--unit:${est.color}">
                <b>${esc(u.nombre)}</b><span class="pill">${esc(estadoDetalle(u))}</span>
                <button type="button" data-cerrar title="Quitar selección" aria-label="Quitar selección"><i class="bi bi-x-lg"></i></button>
            </div>
            <div class="detail-grid">
                ${filas.map(f => `<div><small>${esc(f[0])}</small><span class="${f[2] || ''}">${esc(f[1])}</span></div>`).join('') || '<div><small>Sin más datos en el registro.</small></div>'}
            </div>
            ${escenaDe(planta) && u.estado !== 'salida' ? '<div class="p3-det-foot"><button type="button" class="p3-btn" data-enfocar><i class="bi bi-crosshair"></i> Ver en el patio</button></div>' : ''}`;
    }

    function seleccionar(planta, uid, origen) {
        const anterior = estado.sel[planta];
        estado.sel[planta] = anterior === uid && origen === 'lista' ? null : uid;
        const actual = estado.sel[planta];
        const s = seccionDe(planta);
        s.querySelectorAll('.unit').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.id === actual)));
        renderDetalle(planta);
        const ctx = escenaDe(planta);
        if (ctx) {
            const lista = estado.porPlanta[planta] || [];
            [anterior, actual].forEach(id => {
                const c = id && ctx.camiones.get(id);
                const u = id && lista.find(x => x.id === id);
                if (c && u) {
                    dibujarEtiqueta(c.g.userData.sprite, u, id === actual);
                    c.g.userData.halo.material.opacity = id === actual ? 1 : .9;
                }
            });
            ctx.dirty = true;
            if (actual && origen === 'lista') enfocarUnidad(ctx, actual);
        }
        if (actual && origen === 'escena') {
            const btn = s.querySelector(`.unit[data-id="${CSS.escape(actual)}"]`);
            if (btn) btn.scrollIntoView({ block: 'nearest', behavior: reducirMov ? 'auto' : 'smooth' });
            else {
                // Si el filtro la oculta, se quita el filtro para mostrarla
                estado.filtro[planta] = 'todos'; estado.busqueda[planta] = '';
                s.querySelector('[data-buscar]').value = '';
                s.querySelectorAll('.p3-chips button').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.f === 'todos')));
                renderLista(planta);
                s.querySelector(`.unit[data-id="${CSS.escape(actual)}"]`)?.scrollIntoView({ block: 'nearest' });
            }
        }
    }

    // Eventos de cada planta
    secciones.forEach(s => {
        const planta = s.dataset.site;
        estado.filtro[planta] = 'todos';
        s.querySelector('.list').addEventListener('click', e => {
            const b = e.target.closest('.unit');
            if (b) seleccionar(planta, b.dataset.id, 'lista');
        });
        s.querySelector('.detail').addEventListener('click', e => {
            if (e.target.closest('[data-cerrar]')) seleccionar(planta, estado.sel[planta], 'lista');
            if (e.target.closest('[data-enfocar]')) { const ctx = escenaDe(planta); if (ctx && estado.sel[planta]) enfocarUnidad(ctx, estado.sel[planta]); }
        });
        s.querySelectorAll('.p3-chips button').forEach(b => b.addEventListener('click', () => {
            estado.filtro[planta] = b.dataset.f;
            s.querySelectorAll('.p3-chips button').forEach(x => x.setAttribute('aria-pressed', String(x === b)));
            renderLista(planta);
        }));
        let tBus = 0;
        s.querySelector('[data-buscar]').addEventListener('input', e => {
            clearTimeout(tBus);
            tBus = setTimeout(() => { estado.busqueda[planta] = e.target.value; renderLista(planta); }, 150);
        });
    });

    // =====================================================================
    // Aplicar datos
    // =====================================================================
    let tAviso = 0;
    function aplicarDatos(data) {
        const lista = extraerLista(data).map(normalizar);
        const catalogo = Array.isArray(data.andenes) ? data.andenes : [];
        secciones.forEach(s => {
            const ds = catalogo.filter(a => a.planta === s.dataset.site);
            const ctx = escenaDe(s.dataset.site);
            const cont = s.querySelector('[data-catalogo-andenes]');
            if (cont) cont.innerHTML = ds.length ? ds.map((a,i) => `<span class="${a.ocupante != null ? 'ocupado' : ''}">${esc(a.codigo)} · ${a.ocupante == null ? 'Libre' : a.estado === 'ANDEN_ASIGNADO' ? 'Reservado' : 'Ocupado'}${i>=ANDENES_CEDIS.length ? ' (solo lista)' : ''}</span>`).join('') : 'Sin andenes configurados';
            if (!ctx) return;
            ctx.catalogo = ds;
            const puertas = ds.slice(0, ANDENES_CEDIS.length).map((a,i) => ({n:String(a.id), codigo:a.codigo,z:ANDENES_CEDIS[i].z}));
            const firma = JSON.stringify(puertas);
            if (ctx.firmaAndenes !== firma) { ctx.firmaAndenes = firma; ctx.cfg.andenes = puertas; ctx.dibujarAndenes(); ctx.dirty = true; }
        });
        // Ids repetidos: se hacen únicos para no mezclar unidades
        const vistos = new Set();
        lista.forEach((u, i) => { const k = u.planta + '|' + u.id; if (vistos.has(k)) u.id = `${u.id}#${i}`; vistos.add(u.planta + '|' + u.id); });

        const porPlanta = { 'PLANTA 1': [], 'TIF 776': [] };
        lista.forEach(u => (porPlanta[u.planta] || porPlanta['PLANTA 1']).push(u));

        // Llegadas nuevas (de "esperada" o desconocida a patio/andén)
        const llegadas = [];
        const nuevoPrev = new Map();
        Object.entries(porPlanta).forEach(([planta, arr]) => arr.forEach(u => {
            const k = planta + '|' + u.id;
            const antes = estado.prev.get(k);
            if (!estado.primera && (u.estado === 'patio' || u.estado === 'carga') && (antes === undefined || antes === 'espera')) llegadas.push({ u, planta });
            nuevoPrev.set(k, u.estado);
        }));
        estado.prev = nuevoPrev;
        estado.porPlanta = porPlanta;

        Object.keys(porPlanta).forEach(planta => {
            // Si la unidad seleccionada ya no viene en los datos, se limpia la selección
            if (estado.sel[planta] && !porPlanta[planta].some(u => u.id === estado.sel[planta])) estado.sel[planta] = null;
            renderKpis(planta, porPlanta[planta]);
            renderLista(planta);
            renderDetalle(planta);
            const ctx = escenaDe(planta);
            if (ctx) sincronizarEscena(ctx, porPlanta[planta]);
        });

        if (llegadas.length) mostrarLlegadas(llegadas);
        estado.primera = false;
    }

    function mostrarLlegadas(llegadas) {
        const el = document.getElementById('p3arrival');
        if (!el) return;
        const txt = llegadas.length === 1
            ? `Llegó ${llegadas[0].u.nombre}${llegadas[0].u.transportista ? ' (' + llegadas[0].u.transportista + ')' : ''} a ${llegadas[0].planta}${llegadas[0].u.anden ? ', andén ' + llegadas[0].u.anden : ''}.`
            : `Llegaron ${llegadas.length} unidades: ${llegadas.slice(0, 4).map(l => `${l.u.nombre} (${l.planta})`).join(', ')}${llegadas.length > 4 ? '…' : ''}.`;
        el.innerHTML = `<i class="bi bi-truck"></i><span>${esc(txt)}</span>`;
        el.hidden = false;
        clearTimeout(tAviso);
        tAviso = setTimeout(() => { el.hidden = true; }, 12000);
    }

    // =====================================================================
    // Consulta periódica
    // =====================================================================
    const statusEl = document.getElementById('p3status');
    const clockEl = document.getElementById('p3clock');
    const btnRefresh = document.getElementById('p3refresh');
    let cargando = false, timer = 0, fallos = 0, ultimaFirma = '', ultimaOk = null;

    function ponerEstado(texto, clase) {
        statusEl.textContent = texto;
        statusEl.classList.toggle('error', clase === 'error');
        statusEl.classList.toggle('pausa', clase === 'pausa');
    }
    function pintarReloj() {
        if (!ultimaOk) return;
        const seg = Math.round((Date.now() - ultimaOk) / 1000);
        clockEl.textContent = `Actualizado ${ultimaOk.toLocaleTimeString('es-MX')}${seg >= 3 ? ` · hace ${seg < 60 ? seg + ' s' : Math.floor(seg / 60) + ' min'}` : ''}`;
    }

    async function actualizar(manual) {
        if (cargando || !URL_DATOS) return;
        cargando = true;
        clearTimeout(timer);
        if (manual) btnRefresh.disabled = true;
        const ctrl = new AbortController();
        const limite = setTimeout(() => ctrl.abort(), 12000);
        try {
            const res = await fetch(URL_DATOS, { cache: 'no-store', credentials: 'same-origin', headers: { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' }, signal: ctrl.signal });
            if (res.redirected && /login|account|cuenta/i.test(res.url)) throw new Error('La sesión terminó. Vuelve a iniciar sesión.');
            if (res.status === 401 || res.status === 403) throw new Error('Sin permiso o sesión vencida.');
            if (!res.ok) throw new Error(`El servidor respondió ${res.status}.`);
            const texto = await res.text();
            let data;
            try { data = JSON.parse(texto); } catch { throw new Error('Respuesta no válida (¿sesión vencida?).'); }
            fallos = 0;
            ultimaOk = new Date();
            if (texto !== ultimaFirma || manual) { ultimaFirma = texto; aplicarDatos(data); }
            ponerEstado('En línea');
            pintarReloj();
        } catch (e) {
            fallos++;
            ponerEstado(e.name === 'AbortError' ? 'Sin respuesta del servidor' : (e.message || 'Sin conexión'), 'error');
            if (estado.primera) secciones.forEach(s => { const l = s.querySelector('.list'); if (!l.children.length) l.innerHTML = '<div class="p3-vacio"><i class="bi bi-wifi-off"></i>No se pudieron cargar los transportes. Se reintentará en unos segundos.</div>'; });
        } finally {
            clearTimeout(limite);
            cargando = false;
            if (manual) btnRefresh.disabled = false;
            programar();
        }
    }
    function programar() {
        clearTimeout(timer);
        if (document.hidden) return;
        // Si el servidor falla, se espera un poco más entre intentos (máx. 30 s)
        const espera = fallos ? Math.min(30000, INTERVALO_MS * (1 + fallos)) : INTERVALO_MS;
        timer = setTimeout(() => actualizar(false), espera);
    }
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) { clearTimeout(timer); ponerEstado('En pausa (pestaña oculta)', 'pausa'); }
        else { escenas.forEach(c => { c.dirty = true; }); actualizar(false); }
    });
    btnRefresh.addEventListener('click', () => actualizar(true));

    // Reloj y permanencias se refrescan aunque los datos no cambien
    setInterval(pintarReloj, 1000);
    setInterval(() => { if (!document.hidden) Object.keys(estado.porPlanta).forEach(p => { renderLista(p); renderDetalle(p); }); }, 30000);

    // =====================================================================
    // Planta visible y pantalla completa
    // =====================================================================
    const plantsEl = document.getElementById('p3plants');
    const botonesPlanta = [...root.querySelectorAll('[data-planta]')];
    function mostrarPlanta(p) {
        botonesPlanta.forEach(b => b.setAttribute('aria-pressed', String(b.dataset.planta === p)));
        plantsEl.classList.toggle('single', p !== 'AMBAS');
        secciones.forEach(s => { s.hidden = p !== 'AMBAS' && s.dataset.site !== p; });
        escenas.forEach(c => { c.dirty = true; });
        try { localStorage.setItem('p3.planta', p); } catch { }
    }
    botonesPlanta.forEach(b => b.addEventListener('click', () => mostrarPlanta(b.dataset.planta)));

    const btnFull = document.getElementById('p3full');
    btnFull.addEventListener('click', () => {
        if (document.fullscreenElement) document.exitFullscreen?.();
        else root.requestFullscreen?.().catch(() => { });
    });
    document.addEventListener('fullscreenchange', () => {
        const dentro = document.fullscreenElement === root;
        btnFull.innerHTML = dentro ? '<i class="bi bi-fullscreen-exit"></i> <span>Salir de pantalla completa</span>' : '<i class="bi bi-arrows-fullscreen"></i> <span>Pantalla completa</span>';
    });
    if (!document.fullscreenEnabled) btnFull.hidden = true;

    // =====================================================================
    // Arranque
    // =====================================================================
    let plantaGuardada = 'AMBAS';
    try { plantaGuardada = localStorage.getItem('p3.planta') || 'AMBAS'; } catch { }
    const plantaUrl = new URLSearchParams(location.search).get('planta');
    if (plantaUrl) plantaGuardada = plantaUrl.toUpperCase();
    if (!botonesPlanta.some(b => b.dataset.planta === plantaGuardada)) plantaGuardada = 'AMBAS';
    mostrarPlanta(plantaGuardada);

    secciones.forEach(s => {
        const ctx = crearEscena(s, s.dataset.site);
        if (ctx) escenas.push(ctx);
    });
    if (escenas.length) requestAnimationFrame(ciclo);
    actualizar(false);
})();