/* =====================================================================
   CANALERO 3D · SIGO
   Recorrido en primera persona dentro de la cámara fría de canales.
   - Medias canales colgadas de su gancho, marcadas por almacén, días,
     clasificación o destino (etiqueta, marca en piso y letreros por riel).
   - Clic en una canal = detalle. Búsqueda por canal o lote.
   - Datos: <script id="cnData" type="application/json"> o data-url (JSON),
     con los campos de normalizar().
   Requiere Three.js r128 (+ OrbitControls para la vista aérea).
   ===================================================================== */
(() => {
    'use strict';

    const root = document.getElementById('cn3d');
    if (!root) return;
    const $ = id => document.getElementById(id);

    // ---------------- Configuración ----------------
    const CFG = {
        RAIL_GAP: 1.9,      // distancia entre rieles (m): deja pasillo para caminar
        PASO: 0.95,         // distancia entre posiciones sobre el riel (m)
        Z0: 3.4,            // primera posición desde la puerta (m)
        RAIL_Y: 3.35,       // altura del riel
        TECHO: 4.4,
        OJO: 1.65,          // altura de la vista al caminar
        VEL: 2.3, VEL_CORRER: 4.6,
        DIAS_AMARILLO: Number(root.dataset.diasAmarillo || 2),
        DIAS_ROJO: Number(root.dataset.diasRojo || 4),
        REFRESCO_MS: Number(root.dataset.refresco || 60000)
    };
    const W = 0.72, H = 2.35;   // media canal: ancho y largo (m)

    const PALETA_ALM = ['#2d9cdb', '#f2994a', '#27ae60', '#9b51e0', '#e0567a', '#f2c94c', '#56ccf2', '#bb6bd9', '#219653', '#eb5757', '#6fcf97', '#f78fb3'];
    const COLOR_CLASIF = { 'PREMIUM': '#f2c94c', 'SELECT': '#27ae60', 'COMERCIAL': '#2d9cdb', 'VACA/TORO': '#eb5757', 'RETENCIÓN': '#9b51e0', 'RETENCION': '#9b51e0' };
    const COLOR_DEST = { 'DESHUESE': '#2d9cdb', 'VENTA': '#27ae60', 'RETENCIÓN': '#9b51e0', 'RETENCION': '#9b51e0' };
    const COLOR_DIAS = { verde: '#2fb56a', ambar: '#f2b230', rojo: '#e04848' };

    // ---------------- Utilidades ----------------
    const nf0 = new Intl.NumberFormat('es-MX', { maximumFractionDigits: 0 });
    const nf1 = new Intl.NumberFormat('es-MX', { minimumFractionDigits: 1, maximumFractionDigits: 1 });
    const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const pick = (o, ...k) => { for (const x of k) if (o && o[x] !== undefined && o[x] !== null && o[x] !== '') return o[x]; return ''; };
    const up = v => String(v ?? '').trim().toUpperCase();
    const clamp = (v, a, b) => Math.max(a, Math.min(b, v));
    function rnd(seed) { let s = seed >>> 0 || 1; return () => ((s = (s * 1664525 + 1013904223) >>> 0) / 4294967296); }
    function hashStr(s) { let h = 2166136261; for (const c of String(s)) { h ^= c.charCodeAt(0); h = Math.imul(h, 16777619); } return h >>> 0; }

    function normalizar(r) {
        const fechaRaw = pick(r, 'fechaIngreso', 'FechaIngreso', 'fecha', 'Fecha', 'fechaEntrada');
        let fecha = null;
        if (fechaRaw) { const d = new Date(fechaRaw); if (!isNaN(d)) fecha = d; }
        let dias = pick(r, 'dias', 'Dias', 'diasEnCamara', 'DiasEnCamara');
        dias = dias === '' ? (fecha ? Math.max(0, Math.floor((Date.now() - fecha.getTime()) / 86400000)) : null) : Number(dias);
        const ocupadoRaw = pick(r, 'ocupado', 'Ocupado', 'ocup', 'Ocup');
        const canal = String(pick(r, 'canal', 'Canal', 'canalId', 'CanalId') || '').trim();
        return {
            camara: String(pick(r, 'camara', 'Camara') || 'CÁMARA').trim(),
            almacen: String(pick(r, 'almacen', 'Almacen') || 'SIN ALMACÉN').trim(),
            clasif: String(pick(r, 'clasif', 'Clasif', 'clasificacion', 'Clasificacion') || '').trim(),
            riel: String(pick(r, 'riel', 'Riel') || 'R1').trim(),
            pos: Number(pick(r, 'pos', 'Pos', 'posicion', 'Posicion') || 0),
            ocupado: ocupadoRaw === '' ? !!canal : (ocupadoRaw === true || ocupadoRaw === 1 || up(ocupadoRaw) === 'TRUE' || ocupadoRaw === '1'),
            canal, peso: Number(pick(r, 'peso', 'Peso', 'pesoKg', 'PesoKg') || 0),
            fecha, dias: Number.isFinite(dias) ? dias : null,
            destino: String(pick(r, 'destino', 'Destino', 'dest', 'Dest') || '').trim(),
            lote: String(pick(r, 'lote', 'Lote') || '').trim(),
            origen: String(pick(r, 'origen', 'Origen') || '').trim(),
            notas: String(pick(r, 'notas', 'Notas') || '').trim()
        };
    }

    const nivelDias = d => d == null ? 'sin' : d >= CFG.DIAS_ROJO ? 'rojo' : d >= CFG.DIAS_AMARILLO ? 'ambar' : 'verde';
    const textoDias = d => d == null ? 'Sin fecha' : d === 0 ? 'Hoy' : d === 1 ? '1 día' : `${d} días`;

    // ---------------- Estado ----------------
    const S = {
        items: [], camaras: [], camara: '', colorAlm: new Map(),
        modoColor: 'almacen', filtroAlm: new Set(), diasMin: 0, marcas: true, tenir: false,
        seleccion: null, vista: 'recorrido'
    };

    function colorDe(it) {
        switch (S.modoColor) {
            case 'dias': { const n = nivelDias(it.dias); return n === 'sin' ? '#8a8f98' : COLOR_DIAS[n]; }
            case 'clasif': return COLOR_CLASIF[up(it.clasif)] || '#8a8f98';
            case 'destino': return COLOR_DEST[up(it.destino)] || '#8a8f98';
            default: return S.colorAlm.get(it.almacen) || '#8a8f98';
        }
    }
    function pasaFiltro(it) {
        if (!it.ocupado) return S.filtroAlm.size === 0 && S.diasMin === 0;
        if (S.filtroAlm.size && !S.filtroAlm.has(it.almacen)) return false;
        if (S.diasMin > 0 && (it.dias == null || it.dias < S.diasMin)) return false;
        return true;
    }

    // ---------------- Three.js base ----------------
    if (typeof THREE === 'undefined') { falla('No se pudo cargar la librería 3D. Revisa la conexión a internet.'); return; }
    const cont = $('cnCanvas');
    let renderer;
    try {
        renderer = new THREE.WebGLRenderer({ antialias: true, powerPreference: 'high-performance' });
    } catch (e) { falla('Este equipo o navegador no permite gráficos 3D (WebGL).'); return; }
    renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 1.75));
    renderer.outputEncoding = THREE.sRGBEncoding;
    renderer.toneMapping = THREE.ACESFilmicToneMapping;
    renderer.toneMappingExposure = 1.05;
    cont.appendChild(renderer.domElement);

    const scene = new THREE.Scene();
    const NIEBLA = 0xd7dee5;
    scene.background = new THREE.Color(NIEBLA);
    scene.fog = new THREE.Fog(NIEBLA, 9, 42);   // vaho frío de la cámara
    const camera = new THREE.PerspectiveCamera(62, 1, 0.05, 200);
    camera.rotation.order = 'YXZ';

    scene.add(new THREE.HemisphereLight(0xf2f6ff, 0x8a7d78, 0.75));
    const sol = new THREE.DirectionalLight(0xffffff, 0.45);
    sol.position.set(4, 10, 6);
    scene.add(sol);

    // ---------------- Texturas procedurales ----------------
    function canvasTex(w, h, dibujar, repetir) {
        const c = document.createElement('canvas'); c.width = w; c.height = h;
        dibujar(c.getContext('2d'), w, h);
        const t = new THREE.CanvasTexture(c);
        t.encoding = THREE.sRGBEncoding;
        t.anisotropy = Math.min(8, renderer.capabilities.getMaxAnisotropy());
        if (repetir) { t.wrapS = t.wrapT = THREE.RepeatWrapping; }
        return t;
    }

    // Silueta de media canal (u: 0 ventral → 1 dorsal, t: 0 garrón arriba → 1 cuello abajo)
    const SILUETA = [
        [0.62, 0.00], [0.71, 0.05], [0.81, 0.12], [0.90, 0.22], [0.93, 0.32], [0.90, 0.43], [0.88, 0.55],
        [0.89, 0.67], [0.90, 0.78], [0.86, 0.88], [0.75, 0.95], [0.60, 1.00], [0.47, 0.99], [0.35, 0.95],
        [0.22, 0.86], [0.12, 0.76], [0.10, 0.66], [0.16, 0.56], [0.25, 0.48], [0.21, 0.40], [0.11, 0.32],
        [0.08, 0.24], [0.17, 0.14], [0.33, 0.07], [0.47, 0.02]
    ];
    function trazarSilueta(ctx, w, h) {
        ctx.beginPath();
        SILUETA.forEach(([u, t], i) => i ? ctx.lineTo(u * w, t * h) : ctx.moveTo(u * w, t * h));
        ctx.closePath();
    }

    const texGrasa = canvasTex(256, 768, (ctx, w, h) => {
        // Cara exterior: grasa de cobertura blanca-crema con zonas de músculo rosado debajo
        const g = ctx.createLinearGradient(0, 0, w, 0);
        g.addColorStop(0, '#e3cfb7'); g.addColorStop(.35, '#f2e8da'); g.addColorStop(.65, '#f0e4d4'); g.addColorStop(1, '#ddc6ab');
        ctx.fillStyle = g; ctx.fillRect(0, 0, w, h);
        const r = rnd(11);
        ctx.filter = 'blur(16px)';
        for (let i = 0; i < 34; i++) {            // músculo que se transparenta (manchas grandes y suaves)
            ctx.fillStyle = `rgba(${165 + r() * 30},${55 + r() * 30},${58 + r() * 20},${.16 + r() * .22})`;
            ctx.beginPath(); ctx.ellipse(r() * w, r() * h, 18 + r() * 50, 40 + r() * 110, (r() - .5) * .8, 0, 7); ctx.fill();
        }
        ctx.filter = 'blur(5px)';
        for (let i = 0; i < 40; i++) {            // zonas más rojas donde la grasa es delgada
            ctx.fillStyle = `rgba(${150 + r() * 25},${38 + r() * 20},${42 + r() * 15},${.18 + r() * .25})`;
            ctx.beginPath(); ctx.ellipse(r() * w, r() * h, 6 + r() * 18, 12 + r() * 40, (r() - .5), 0, 7); ctx.fill();
        }
        ctx.filter = 'blur(1.5px)';
        for (let i = 0; i < 70; i++) {            // membranas y vasos
            ctx.strokeStyle = `rgba(140,40,42,${.12 + r() * .25})`; ctx.lineWidth = .6 + r() * 1.6;
            ctx.beginPath(); let x = r() * w, y = r() * h; ctx.moveTo(x, y);
            for (let k = 0; k < 5; k++) { x += (r() - .5) * 26; y += 8 + r() * 26; ctx.lineTo(x, y); }
            ctx.stroke();
        }
        ctx.filter = 'blur(3px)';
        for (let i = 0; i < 55; i++) {            // crestas de grasa brillante
            ctx.strokeStyle = `rgba(255,251,242,${.35 + r() * .4})`; ctx.lineWidth = 2 + r() * 5;
            ctx.beginPath(); let x = r() * w, y = r() * h; ctx.moveTo(x, y);
            for (let k = 0; k < 3; k++) { x += (r() - .5) * 30; y += 10 + r() * 30; ctx.lineTo(x, y); }
            ctx.stroke();
        }
        ctx.filter = 'none';
        for (let i = 0; i < 3000; i++) { ctx.fillStyle = `rgba(${r() < .5 ? '255,255,255' : '120,60,50'},${r() * .06})`; ctx.fillRect(r() * w, r() * h, 1 + r() * 2, 1 + r() * 2); }
    });

    const texCorte = canvasTex(256, 836, (ctx, w, h) => {
        // Cara de corte: carne roja, espinazo partido y costillas
        ctx.fillStyle = '#e8d6c0'; ctx.fillRect(0, 0, w, h);
        ctx.save(); trazarSilueta(ctx, w, h); ctx.clip();
        const g = ctx.createLinearGradient(0, 0, 0, h);
        g.addColorStop(0, '#9a2a2c'); g.addColorStop(.35, '#a5302f'); g.addColorStop(.7, '#8c2226'); g.addColorStop(1, '#7a1d22');
        ctx.fillStyle = g; ctx.fillRect(0, 0, w, h);
        const r = rnd(5);
        for (let i = 0; i < 260; i++) {           // marmoleo / tonos de músculo
            const x = r() * w, y = r() * h, rad = 4 + r() * 22;
            ctx.fillStyle = r() < .55 ? `rgba(70,10,15,${.10 + r() * .18})` : `rgba(235,170,160,${.06 + r() * .12})`;
            ctx.beginPath(); ctx.ellipse(x, y, rad, rad * (.4 + r()), r() * 3, 0, 7); ctx.fill();
        }
        // Costillas (zona media-baja), salen del espinazo hacia el lado ventral
        for (let i = 0; i < 13; i++) {
            const y0 = h * (0.47 + i * 0.026);
            ctx.strokeStyle = '#efe2cf'; ctx.lineWidth = 7; ctx.lineCap = 'round';
            ctx.beginPath(); ctx.moveTo(w * .80, y0);
            ctx.quadraticCurveTo(w * .5, y0 + h * .015, w * (.2 + r() * .05), y0 + h * .05); ctx.stroke();
            ctx.strokeStyle = 'rgba(190,120,110,.55)'; ctx.lineWidth = 2;
            ctx.beginPath(); ctx.moveTo(w * .80, y0 + 2);
            ctx.quadraticCurveTo(w * .5, y0 + h * .015 + 2, w * .22, y0 + h * .05 + 2); ctx.stroke();
        }
        // Espinazo partido (vértebras a lo largo del borde dorsal)
        for (let t = 0.17; t < 0.95; t += 0.028) {
            const u = 0.78 + Math.sin(t * 3.2) * 0.04;
            ctx.fillStyle = '#f3e9da';
            ctx.beginPath(); ctx.roundRect ? ctx.roundRect(w * u, h * t, w * .1, h * .022, 4) : ctx.rect(w * u, h * t, w * .1, h * .022); ctx.fill();
            ctx.fillStyle = '#d9a59a'; ctx.fillRect(w * (u + .015), h * (t + .022), w * .07, h * .006);
        }
        ctx.fillStyle = '#c9837a'; ctx.fillRect(w * .87, h * .17, w * .02, h * .76);   // canal medular
        // Hueso de la cadera (arriba) y paleta (abajo)
        ctx.fillStyle = '#f1e6d6';
        ctx.beginPath(); ctx.ellipse(w * .66, h * .13, w * .09, h * .035, .6, 0, 7); ctx.fill();
        ctx.fillStyle = 'rgba(240,225,205,.6)';
        ctx.beginPath(); ctx.ellipse(w * .45, h * .86, w * .12, h * .03, -.3, 0, 7); ctx.fill();
        ctx.restore();
        // Borde de grasa de cobertura
        trazarSilueta(ctx, w, h); ctx.strokeStyle = '#efe2cf'; ctx.lineWidth = 9; ctx.stroke();
    });
    texCorte.repeat.set(1 / W, 1 / H); texCorte.offset.set(0.5, 1);
    texGrasa.repeat.set(1 / W, 1 / H); texGrasa.offset.set(0.5, 1);
    texGrasa.wrapS = texGrasa.wrapT = THREE.RepeatWrapping;

    const texPanel = canvasTex(512, 512, (ctx, w, h) => {   // panel sándwich blanco
        ctx.fillStyle = '#eef1f3'; ctx.fillRect(0, 0, w, h);
        for (let x = 0; x < w; x += 128) {
            ctx.fillStyle = 'rgba(120,130,140,.28)'; ctx.fillRect(x, 0, 2, h);
            ctx.fillStyle = 'rgba(255,255,255,.8)'; ctx.fillRect(x + 2, 0, 2, h);
            for (let k = 16; k < 128; k += 16) { ctx.fillStyle = 'rgba(150,160,170,.06)'; ctx.fillRect(x + k, 0, 1, h); }
        }
    }, true);
    const texPiso = canvasTex(512, 512, (ctx, w, h) => {    // epóxico rojizo con desgaste
        ctx.fillStyle = '#7d6263'; ctx.fillRect(0, 0, w, h);
        const r = rnd(9);
        for (let i = 0; i < 2400; i++) { ctx.fillStyle = `rgba(${r() < .5 ? '40,20,20' : '200,170,165'},${r() * .08})`; ctx.fillRect(r() * w, r() * h, 2 + r() * 6, 2 + r() * 6); }
        for (let i = 0; i < 40; i++) { const x = r() * w, y = r() * h, rad = 20 + r() * 70; const g = ctx.createRadialGradient(x, y, 0, x, y, rad); g.addColorStop(0, 'rgba(90,30,32,.18)'); g.addColorStop(1, 'rgba(90,30,32,0)'); ctx.fillStyle = g; ctx.fillRect(x - rad, y - rad, rad * 2, rad * 2); }
    }, true);
    const texSombra = canvasTex(128, 128, (ctx, w, h) => {
        const g = ctx.createRadialGradient(w / 2, h / 2, 0, w / 2, h / 2, w / 2);
        g.addColorStop(0, 'rgba(0,0,0,.55)'); g.addColorStop(1, 'rgba(0,0,0,0)');
        ctx.fillStyle = g; ctx.fillRect(0, 0, w, h);
    });
    const texVaho = canvasTex(64, 64, (ctx, w, h) => {
        const g = ctx.createRadialGradient(w / 2, h / 2, 0, w / 2, h / 2, w / 2);
        g.addColorStop(0, 'rgba(255,255,255,.9)'); g.addColorStop(1, 'rgba(255,255,255,0)');
        ctx.fillStyle = g; ctx.fillRect(0, 0, w, h);
    });

    function texLetrero(titulo, sub, color) {
        return canvasTex(512, 160, (ctx, w, h) => {
            ctx.fillStyle = '#fbfbfa'; ctx.fillRect(0, 0, w, h);
            ctx.fillStyle = color; ctx.fillRect(0, 0, w, 44);
            ctx.strokeStyle = '#2a2e35'; ctx.lineWidth = 6; ctx.strokeRect(3, 3, w - 6, h - 6);
            ctx.fillStyle = '#fff'; ctx.font = '700 28px Poppins, "Segoe UI", Arial'; ctx.textBaseline = 'middle';
            ctx.fillText(sub, 18, 24);
            ctx.fillStyle = '#1f2329'; ctx.font = '800 62px Poppins, "Segoe UI", Arial';
            ctx.fillText(titulo, 18, 104, w - 36);
        });
    }

    // ---------------- Geometrías compartidas ----------------
    const shapeCanal = (() => {
        const pts = SILUETA.map(([u, t]) => new THREE.Vector2((u - 0.5) * W, -t * H));
        const s = new THREE.Shape();
        s.moveTo(pts[0].x, pts[0].y);
        s.splineThru(pts.slice(1).concat([pts[0]]));
        return s;
    })();
    const DEPTH = 0.07, BEV_T = 0.12;
    const geoGrasa = new THREE.ExtrudeGeometry(shapeCanal, { depth: DEPTH, bevelEnabled: true, bevelThickness: BEV_T, bevelSize: 0.035, bevelSegments: 4, curveSegments: 5 });
    geoGrasa.translate(0, 0, -DEPTH / 2 - BEV_T / 2);
    const Z_CORTE = DEPTH / 2 + BEV_T / 2 + 0.003;
    const geoCorte = new THREE.ShapeGeometry(shapeCanal, 5);
    geoCorte.translate(0, 0, Z_CORTE);

    const matGrasa = new THREE.MeshStandardMaterial({ map: texGrasa, roughness: .5, metalness: 0, side: THREE.DoubleSide });
    const matCorte = new THREE.MeshStandardMaterial({ map: texCorte, roughness: .38, metalness: 0, side: THREE.DoubleSide, polygonOffset: true, polygonOffsetFactor: -1 });
    const matAcero = new THREE.MeshStandardMaterial({ color: 0xc3c9cf, metalness: .75, roughness: .32 });
    const matGalv = new THREE.MeshStandardMaterial({ color: 0xa9b0b7, metalness: .6, roughness: .45 });

    const geoCarro = new THREE.BoxGeometry(0.07, 0.11, 0.15); geoCarro.translate(0, 0.03, 0);
    const geoVarilla = new THREE.CylinderGeometry(0.011, 0.011, 0.34, 6); geoVarilla.translate(0, -0.17, 0);
    const geoGancho = new THREE.TorusGeometry(0.05, 0.012, 6, 14, Math.PI * 1.35); geoGancho.rotateZ(Math.PI * 0.82); geoGancho.translate(0, -0.37, 0);
    const geoEtiqueta = new THREE.BoxGeometry(0.1, 0.14, 0.008);
    const geoMarca = new THREE.RingGeometry(0.27, 0.37, 36); geoMarca.rotateX(-Math.PI / 2);
    const geoSombra = new THREE.PlaneGeometry(1, 1); geoSombra.rotateX(-Math.PI / 2);

    // ---------------- Escena de la cámara (se reconstruye al cambiar) ----------------
    let G = null;            // grupo de la cámara actual
    let L = null;            // layout: { rails:[{riel,x}], ancho, largo, zFin, pasillos:[x] }
    let mallas = null;       // instancias
    let mitades = [];        // por instancia de canal: { it, mA:Matrix4 }
    let posiciones = [];     // por posición (marcas/sombras/minimapa)
    const animables = [];    // ventiladores y vaho

    function liberar(obj) {
        obj.traverse(o => {
            if (o.geometry && !COMPARTIDAS.has(o.geometry)) o.geometry.dispose();
            const ms = Array.isArray(o.material) ? o.material : o.material ? [o.material] : [];
            ms.forEach(m => { if (COMPARTIDOS.has(m)) return; if (m.map && !TEX_FIJAS.has(m.map)) m.map.dispose(); m.dispose(); });
        });
    }
    const COMPARTIDAS = new Set([geoGrasa, geoCorte, geoCarro, geoVarilla, geoGancho, geoEtiqueta, geoMarca, geoSombra]);
    const COMPARTIDOS = new Set([matGrasa, matCorte, matAcero, matGalv]);
    const TEX_FIJAS = new Set([texGrasa, texCorte, texPanel, texPiso, texSombra, texVaho]);

    function construirCamara(nombre) {
        if (G) { scene.remove(G); liberar(G); }
        animables.length = 0;
        G = new THREE.Group(); scene.add(G);

        const deCamara = S.items.filter(i => i.camara === nombre);
        const rieles = [...new Set(deCamara.map(i => i.riel))].sort((a, b) => a.localeCompare(b, 'es', { numeric: true }));
        const nR = Math.max(1, rieles.length);
        const maxPos = Math.max(1, ...deCamara.map(i => i.pos || 1));
        const rails = rieles.map((riel, i) => ({ riel, x: (i - (nR - 1) / 2) * CFG.RAIL_GAP }));
        const medio = ((nR - 1) / 2) * CFG.RAIL_GAP;
        const ancho = medio * 2 + CFG.RAIL_GAP * 2.2;
        const zFin = CFG.Z0 + (maxPos - 1) * CFG.PASO;
        const largo = zFin + 4.2;
        const pasillos = [];
        for (let i = 0; i <= nR; i++) pasillos.push(-medio - CFG.RAIL_GAP / 2 + i * CFG.RAIL_GAP);
        L = { rails, ancho, largo, zFin, pasillos, medio };

        construirCuarto(L);
        construirRieles(L);
        construirCanales(deCamara, L);
        construirLetreros(deCamara, L);
        construirVaho(L);
    }

    function construirCuarto(L) {
        const { ancho, largo } = L, hw = ancho / 2;
        // Piso
        const tp = texPiso.clone(); tp.needsUpdate = true; tp.repeat.set(ancho / 3, largo / 3);
        const piso = new THREE.Mesh(new THREE.PlaneGeometry(ancho, largo), new THREE.MeshStandardMaterial({ map: tp, roughness: .32, metalness: .12 }));
        piso.rotation.x = -Math.PI / 2; piso.position.set(0, 0, largo / 2); piso.name = 'piso'; G.add(piso);
        // Líneas amarillas de pasillo y coladera
        const matLinea = new THREE.MeshBasicMaterial({ color: 0xe9bf2d });
        L.pasillos.forEach(x => {
            [-0.62, 0.62].forEach(dx => {
                const l = new THREE.Mesh(new THREE.PlaneGeometry(0.06, largo - 1.2), matLinea);
                l.rotation.x = -Math.PI / 2; l.position.set(x + dx, 0.004, largo / 2 + 0.3); G.add(l);
            });
        });
        const coladera = new THREE.Mesh(new THREE.PlaneGeometry(0.22, largo - 1), new THREE.MeshStandardMaterial({ color: 0x8c9399, metalness: .7, roughness: .4 }));
        coladera.rotation.x = -Math.PI / 2; coladera.position.set(L.pasillos[Math.floor(L.pasillos.length / 2)] || 0, 0.005, largo / 2); G.add(coladera);

        // Muros de panel
        const muro = (w, h, x, y, z, ry) => {
            const t = texPanel.clone(); t.needsUpdate = true; t.repeat.set(w / 2.3, 1);
            const m = new THREE.Mesh(new THREE.PlaneGeometry(w, h), new THREE.MeshStandardMaterial({ map: t, roughness: .7, metalness: .05 }));
            m.position.set(x, y, z); m.rotation.y = ry; G.add(m); return m;
        };
        muro(largo, CFG.TECHO, -hw, CFG.TECHO / 2, largo / 2, Math.PI / 2);
        muro(largo, CFG.TECHO, hw, CFG.TECHO / 2, largo / 2, -Math.PI / 2);
        muro(ancho, CFG.TECHO, 0, CFG.TECHO / 2, largo, Math.PI);
        // Muro de entrada con puerta y cortina de tiras
        const xPuerta = L.pasillos[Math.floor(L.pasillos.length / 2)] || 0, anchoP = 1.6, altoP = 2.9;
        const izq = (xPuerta - anchoP / 2) + hw, der = hw - (xPuerta + anchoP / 2);
        if (izq > 0) muro(izq, CFG.TECHO, -hw + izq / 2, CFG.TECHO / 2, 0, 0);
        if (der > 0) muro(der, CFG.TECHO, hw - der / 2, CFG.TECHO / 2, 0, 0);
        muro(anchoP, CFG.TECHO - altoP, xPuerta, altoP + (CFG.TECHO - altoP) / 2, 0, 0);
        const marco = new THREE.Mesh(new THREE.BoxGeometry(anchoP + .16, altoP + .08, .12), matAcero);
        marco.position.set(xPuerta, altoP / 2, -0.02); G.add(marco);
        const hueco = new THREE.Mesh(new THREE.PlaneGeometry(anchoP, altoP), new THREE.MeshBasicMaterial({ color: 0x3b4048 }));
        hueco.position.set(xPuerta, altoP / 2, -0.09); G.add(hueco);
        const matTira = new THREE.MeshStandardMaterial({ color: 0xbfe0ee, transparent: true, opacity: .38, roughness: .15, metalness: 0, side: THREE.DoubleSide, depthWrite: false });
        for (let i = 0; i < 8; i++) {
            const t = new THREE.Mesh(new THREE.PlaneGeometry(0.21, altoP - 0.05), matTira);
            t.position.set(xPuerta - anchoP / 2 + 0.1 + i * 0.2, altoP / 2, 0.03 + (i % 2) * 0.01); t.rotation.y = (i % 2 ? .05 : -.05); G.add(t);
        }
        // Techo
        const tt = texPanel.clone(); tt.needsUpdate = true; tt.repeat.set(ancho / 2.3, largo / 2.3);
        const techo = new THREE.Mesh(new THREE.PlaneGeometry(ancho, largo), new THREE.MeshStandardMaterial({ map: tt, roughness: .8 }));
        techo.rotation.x = Math.PI / 2; techo.position.set(0, CFG.TECHO, largo / 2); G.add(techo);
        // Zoclo sanitario
        const matZoclo = new THREE.MeshStandardMaterial({ color: 0xb9bfc5, roughness: .5, metalness: .3 });
        [[-hw + .03, Math.PI / 2], [hw - .03, -Math.PI / 2]].forEach(([x, ry]) => {
            const z = new THREE.Mesh(new THREE.PlaneGeometry(largo, .18), matZoclo); z.position.set(x, .09, largo / 2); z.rotation.y = ry; G.add(z);
        });

        // Luminarias LED sobre cada pasillo + luces puntuales
        const matLed = new THREE.MeshBasicMaterial({ color: 0xffffff });
        const matCaja = new THREE.MeshStandardMaterial({ color: 0xdfe3e6, roughness: .6 });
        L.pasillos.forEach(x => {
            for (let z = 1.6; z < largo - 1; z += 3.4) {
                const caja = new THREE.Mesh(new THREE.BoxGeometry(.16, .06, 1.5), matCaja); caja.position.set(x, CFG.TECHO - .04, z); G.add(caja);
                const led = new THREE.Mesh(new THREE.BoxGeometry(.1, .02, 1.4), matLed); led.position.set(x, CFG.TECHO - .08, z); G.add(led);
            }
        });
        const nLuces = Math.min(6, Math.max(2, Math.round(largo / 7)));
        for (let i = 0; i < nLuces; i++) {
            const p = new THREE.PointLight(0xf4f8ff, 0.55, 16, 1.6);
            p.position.set(i % 2 ? hw * .4 : -hw * .4, CFG.TECHO - .4, 2 + (largo - 4) * (i / Math.max(1, nLuces - 1))); G.add(p);
        }

        // Evaporadores en el muro del fondo (con ventiladores girando)
        const nEvap = Math.max(1, Math.min(3, Math.round(ancho / 4)));
        const matEvap = new THREE.MeshStandardMaterial({ color: 0xe8ebee, roughness: .45, metalness: .25 });
        const matRejilla = new THREE.MeshStandardMaterial({ color: 0x24282d, roughness: .6, metalness: .4 });
        for (let e = 0; e < nEvap; e++) {
            const x = (e - (nEvap - 1) / 2) * (ancho / nEvap);
            const caja = new THREE.Mesh(new THREE.BoxGeometry(2.3, .75, .7), matEvap);
            caja.position.set(x, CFG.TECHO - .55, largo - .38); G.add(caja);
            for (let f = -1; f <= 1; f++) {
                const disco = new THREE.Mesh(new THREE.CircleGeometry(.27, 28), matRejilla);
                disco.position.set(x + f * .72, CFG.TECHO - .55, largo - .735); disco.rotation.y = Math.PI; G.add(disco);
                const aspas = new THREE.Group();
                for (let a = 0; a < 4; a++) { const b = new THREE.Mesh(new THREE.BoxGeometry(.4, .07, .01), matAcero); b.rotation.z = a * Math.PI / 4; aspas.add(b); }
                aspas.position.set(x + f * .72, CFG.TECHO - .55, largo - .745); G.add(aspas);
                animables.push(dt => { aspas.rotation.z += dt * 9; });
            }
        }
        // Salida hacia deshuese (puerta lateral al fondo)
        const salida = new THREE.Mesh(new THREE.PlaneGeometry(1.5, .42), new THREE.MeshBasicMaterial({ map: canvasTex(512, 144, (ctx, w, h) => {
            ctx.fillStyle = '#1c8a4c'; ctx.fillRect(0, 0, w, h);
            ctx.fillStyle = '#fff'; ctx.font = '800 64px Poppins, "Segoe UI", Arial'; ctx.textBaseline = 'middle';
            ctx.fillText('A DESHUESE', 30, h / 2);
            ctx.beginPath(); ctx.moveTo(w - 90, h / 2 - 34); ctx.lineTo(w - 30, h / 2); ctx.lineTo(w - 90, h / 2 + 34); ctx.closePath(); ctx.fill();
        }) }));
        salida.position.set(hw - 0.02, 2.95, largo - 1.6); salida.rotation.y = -Math.PI / 2; G.add(salida);
        const puertaSal = new THREE.Mesh(new THREE.PlaneGeometry(1.4, 2.6), new THREE.MeshStandardMaterial({ color: 0xc9ced3, metalness: .5, roughness: .35 }));
        puertaSal.position.set(hw - 0.015, 1.3, largo - 1.6); puertaSal.rotation.y = -Math.PI / 2; G.add(puertaSal);
    }

    function construirRieles(L) {
        const { largo } = L;
        // Vigas transversales
        for (let z = 1.2; z < largo; z += 2.6) {
            const viga = new THREE.Mesh(new THREE.BoxGeometry(L.ancho, .14, .1), matGalv);
            viga.position.set(0, CFG.TECHO - .3, z); G.add(viga);
        }
        L.rails.forEach(r => {
            const z0 = 0.8, z1 = largo - 1.2;
            const tubo = new THREE.Mesh(new THREE.CylinderGeometry(.035, .035, z1 - z0, 10), matAcero);
            tubo.rotation.x = Math.PI / 2; tubo.position.set(r.x, CFG.RAIL_Y + .1, (z0 + z1) / 2); G.add(tubo);
            const alma = new THREE.Mesh(new THREE.BoxGeometry(.02, .12, z1 - z0), matGalv);
            alma.position.set(r.x, CFG.RAIL_Y + .2, (z0 + z1) / 2); G.add(alma);
            for (let z = 1.2; z < largo; z += 2.6) {
                const col = new THREE.Mesh(new THREE.BoxGeometry(.05, CFG.TECHO - .3 - (CFG.RAIL_Y + .2), .05), matGalv);
                col.position.set(r.x, (CFG.TECHO - .3 + CFG.RAIL_Y + .2) / 2, z); G.add(col);
            }
        });
    }

    function construirCanales(lista, L) {
        const xRiel = new Map(L.rails.map(r => [r.riel, r.x]));
        const ocupadas = lista.filter(i => i.ocupado);
        const nMit = ocupadas.length * 2;
        const nPos = lista.length;

        const mkInst = (geo, mat, n) => { const m = new THREE.InstancedMesh(geo, mat, Math.max(1, n)); m.count = n; m.frustumCulled = false; G.add(m); return m; };
        const grasa = mkInst(geoGrasa, matGrasa, nMit);
        const corte = mkInst(geoCorte, matCorte, nMit);
        const carros = mkInst(geoCarro, matAcero, nPos * 2);
        const varillas = mkInst(geoVarilla, matAcero, nPos * 2);
        const ganchos = mkInst(geoGancho, matAcero, nPos * 2);
        const etiquetas = mkInst(geoEtiqueta, new THREE.MeshStandardMaterial({ roughness: .6 }), ocupadas.length);
        const marcas = mkInst(geoMarca, new THREE.MeshBasicMaterial({ transparent: true, opacity: .65, depthWrite: false }), ocupadas.length);
        const sombras = mkInst(geoSombra, new THREE.MeshBasicMaterial({ map: texSombra, transparent: true, depthWrite: false, color: 0x000000 }), ocupadas.length);
        sombras.renderOrder = 1; marcas.renderOrder = 2;

        mitades = []; posiciones = [];
        const m4 = new THREE.Matrix4(), q = new THREE.Quaternion(), e = new THREE.Euler(), v = new THREE.Vector3(), s = new THREE.Vector3();
        let iM = 0, iH = 0, iE = 0;
        const blanco = new THREE.Color(1, 1, 1);

        lista.forEach(it => {
            const x = xRiel.get(it.riel) ?? 0;
            const z = CFG.Z0 + (Math.max(1, it.pos) - 1) * CFG.PASO;
            const r = rnd(hashStr(it.camara + it.riel + it.pos));
            const pos = { it, x, z };
            posiciones.push(pos);
            [-0.2, 0.2].forEach((dz, k) => {
                // carro, varilla y gancho (también en posiciones vacías)
                m4.makeTranslation(x, CFG.RAIL_Y, z + dz);
                carros.setMatrixAt(iH, m4); varillas.setMatrixAt(iH, m4);
                e.set(0, r() * .6 - .3, 0); q.setFromEuler(e); m4.compose(v.set(x, CFG.RAIL_Y, z + dz), q, s.set(1, 1, 1));
                ganchos.setMatrixAt(iH, m4); iH++;
                if (!it.ocupado) return;
                // media canal: las dos mitades con la cara de corte hacia pasillos opuestos
                const escala = clamp(0.92 + (it.peso - 270) / 900, 0.86, 1.08) * (0.97 + r() * 0.06);
                const yaw = (k === 0 ? Math.PI / 2 - 0.42 : -Math.PI / 2 + 0.42) + (r() - .5) * .3;
                e.set((r() - .5) * .04, yaw, (r() - .5) * .05); q.setFromEuler(e);
                m4.compose(v.set(x, CFG.RAIL_Y - 0.38, z + dz), q, s.set(escala, escala, escala));
                grasa.setMatrixAt(iM, m4); corte.setMatrixAt(iM, m4);
                const tono = 0.9 + r() * 0.1;
                grasa.setColorAt(iM, blanco.clone().setRGB(tono, tono * (0.97 + r() * .03), tono * (0.95 + r() * .04)));
                corte.setColorAt(iM, blanco.clone().setRGB(tono, tono, tono));
                mitades.push({ it, m: m4.clone(), escala, pos }); iM++;
                if (k === 0) {
                    // etiqueta colgando del garrón, del lado del pasillo
                    const et = m4.clone().multiply(new THREE.Matrix4().makeTranslation(0.02, -0.16, Z_CORTE + 0.05));
                    etiquetas.setMatrixAt(iE, et);
                    m4.compose(v.set(x, 0.008, z), new THREE.Quaternion(), s.set(1, 1, 1)); marcas.setMatrixAt(iE, m4);
                    m4.compose(v.set(x, 0.006, z), new THREE.Quaternion(), s.set(1.25, 1, 1.7)); sombras.setMatrixAt(iE, m4);
                    pos.iE = iE; iE++;
                }
            });
        });
        [grasa, corte, carros, varillas, ganchos, etiquetas, marcas, sombras].forEach(mm => { mm.instanceMatrix.needsUpdate = true; });
        // instanceColor debe existir antes del primer dibujo
        for (let i = 0; i < Math.max(1, ocupadas.length); i++) { etiquetas.setColorAt(i, blanco); marcas.setColorAt(i, blanco); }
        if (!nMit) { grasa.setColorAt(0, blanco); corte.setColorAt(0, blanco); }
        mallas = { grasa, corte, etiquetas, marcas, sombras };
        pintar();
    }

    function construirLetreros(lista, L) {
        // Un letrero colgante al inicio de cada tramo de almacén en cada riel
        const xRiel = new Map(L.rails.map(r => [r.riel, r.x]));
        L.rails.forEach(r => {
            const delRiel = lista.filter(i => i.riel === r.riel).sort((a, b) => a.pos - b.pos);
            let actual = null;
            delRiel.forEach(it => {
                if (it.almacen === actual) return;
                actual = it.almacen;
                const z = CFG.Z0 + (it.pos - 1) * CFG.PASO - 0.55;
                const tex = texLetrero(it.almacen, `RIEL ${r.riel}${it.clasif ? ' · ' + it.clasif.toUpperCase() : ''}`, S.colorAlm.get(it.almacen) || '#555');
                const mat = new THREE.MeshBasicMaterial({ map: tex, side: THREE.FrontSide, fog: true });
                [0, Math.PI].forEach(ry => {
                    const p = new THREE.Mesh(new THREE.PlaneGeometry(1.3, .41), mat);
                    p.position.set(xRiel.get(r.riel), CFG.RAIL_Y + .62, z + (ry ? .01 : -.01)); p.rotation.y = ry ? 0 : Math.PI; G.add(p);
                });
                [-.55, .55].forEach(dx => {
                    const c = new THREE.Mesh(new THREE.CylinderGeometry(.006, .006, .3, 4), matAcero);
                    c.position.set(xRiel.get(r.riel) + dx, CFG.RAIL_Y + .98, z); G.add(c);
                });
            });
        });
    }

    function construirVaho(L) {
        const n = Math.round(L.ancho * L.largo * 1.6);
        const geo = new THREE.BufferGeometry(), arr = new Float32Array(n * 3), r = rnd(3);
        for (let i = 0; i < n; i++) { arr[i * 3] = (r() - .5) * L.ancho; arr[i * 3 + 1] = r() * 1.1; arr[i * 3 + 2] = r() * L.largo; }
        geo.setAttribute('position', new THREE.BufferAttribute(arr, 3));
        const pts = new THREE.Points(geo, new THREE.PointsMaterial({ map: texVaho, size: 1.1, transparent: true, opacity: .07, depthWrite: false, color: 0xffffff }));
        G.add(pts);
        animables.push((dt, t) => { pts.position.x = Math.sin(t * .07) * .4; pts.position.z = Math.cos(t * .05) * .3; });
    }

    // Colores según modo y filtros
    const cTmp = new THREE.Color(), cDim = new THREE.Color(0.2, 0.21, 0.23);
    function pintar() {
        if (!mallas) return;
        const { grasa, corte, etiquetas, marcas } = mallas;
        mitades.forEach((h, i) => {
            const ok = pasaFiltro(h.it);
            const base = grasa.instanceColor ? new THREE.Color().fromArray(grasa.instanceColor.array, i * 3) : new THREE.Color(1, 1, 1);
            if (!h.tono) h.tono = base.clone();
            let c = h.tono.clone();
            if (!ok) c = cDim.clone();
            else if (S.tenir) c.lerp(cTmp.set(colorDe(h.it)), .38);
            if (S.seleccion && S.seleccion === h.it) c.lerp(cTmp.set('#fff2a8'), .45);
            grasa.setColorAt(i, c); corte.setColorAt(i, c);
        });
        posiciones.forEach(p => {
            if (p.iE == null) return;
            const ok = pasaFiltro(p.it);
            cTmp.set(colorDe(p.it));
            etiquetas.setColorAt(p.iE, ok ? cTmp : cDim);
            marcas.setColorAt(p.iE, ok ? cTmp : cDim);
        });
        [grasa, corte, etiquetas, marcas].forEach(m => { if (m.instanceColor) m.instanceColor.needsUpdate = true; });
        marcas.visible = S.marcas;
        actualizarSeleccion3D();
    }

    // Contorno de selección
    const matSel = new THREE.MeshBasicMaterial({ color: 0xffd34d, side: THREE.BackSide, transparent: true, opacity: .9 });
    const selA = new THREE.Mesh(geoGrasa, matSel), selB = new THREE.Mesh(geoGrasa, matSel);
    selA.matrixAutoUpdate = selB.matrixAutoUpdate = false; selA.visible = selB.visible = false;
    scene.add(selA, selB);
    let selLabel = null;
    function actualizarSeleccion3D() {
        selA.visible = selB.visible = false;
        if (selLabel) { scene.remove(selLabel); selLabel.material.map.dispose(); selLabel.material.dispose(); selLabel = null; }
        if (!S.seleccion || S.seleccion.camara !== S.camara) return;
        const hs = mitades.filter(h => h.it === S.seleccion);
        [selA, selB].forEach((m, i) => {
            if (!hs[i]) return;
            m.matrix.copy(hs[i].m).multiply(new THREE.Matrix4().makeScale(1.05, 1.02, 1.25));
            m.matrixWorldNeedsUpdate = true;   // sin esto el contorno no se dibujaba
            m.visible = true;
        });
        const p = hs[0]?.pos;
        if (p) {
            const it = S.seleccion;
            const tex = canvasTex(512, 150, (ctx, w, h) => {
                ctx.fillStyle = 'rgba(20,22,27,.88)'; ctx.beginPath(); ctx.roundRect ? ctx.roundRect(0, 0, w, h, 22) : ctx.rect(0, 0, w, h); ctx.fill();
                ctx.fillStyle = colorDe(it); ctx.fillRect(0, 0, 16, h);
                ctx.fillStyle = '#fff'; ctx.font = '800 50px Poppins, "Segoe UI", Arial'; ctx.textBaseline = 'middle';
                ctx.fillText(it.canal || 'Sin ID', 36, 48, w - 50);
                ctx.fillStyle = '#c9d1db'; ctx.font = '500 32px Poppins, "Segoe UI", Arial';
                ctx.fillText(`${it.almacen} · ${textoDias(it.dias)} · ${nf0.format(it.peso)} kg`, 36, 108, w - 50);
            });
            selLabel = new THREE.Sprite(new THREE.SpriteMaterial({ map: tex, depthTest: false, fog: false }));
            selLabel.scale.set(1.5, .44, 1); selLabel.position.set(p.x, CFG.RAIL_Y + .45, p.z); selLabel.renderOrder = 999;
            scene.add(selLabel);
        }
    }

    // ---------------- Controles: recorrido y vista aérea ----------------
    const yo = { pos: new THREE.Vector3(), yaw: Math.PI, pitch: -0.05 };
    const teclas = new Set();
    let orbit = null, vuelo = null;

    function irEntrada() {
        if (!L) return;
        const x = L.pasillos[Math.floor(L.pasillos.length / 2)] || 0;
        volarA(new THREE.Vector3(x, CFG.OJO, 1.0), Math.PI, -0.06, 0.7);
    }
    function volarA(pos, yaw, pitch, dur = 0.9) {
        if (S.vista !== 'recorrido') ponerVista('recorrido');
        let dy = yaw - yo.yaw; dy = Math.atan2(Math.sin(dy), Math.cos(dy));
        vuelo = { t: 0, dur, p0: yo.pos.clone(), p1: pos, y0: yo.yaw, y1: yo.yaw + dy, a0: yo.pitch, a1: pitch };
    }
    function verDeCerca(it) {
        const p = posiciones.find(x => x.it === it); if (!p) return;
        // Se para en el pasillo más cercano, mirando la canal
        const lado = (yo.pos.x >= p.x ? 1 : -1);
        const x = p.x + lado * CFG.RAIL_GAP * 0.5, z = Math.max(0.6, p.z - 2.6);
        const dx = p.x - x, dz = p.z - z;
        const pitch = Math.atan2(1.95 - CFG.OJO, Math.hypot(dx, dz));
        volarA(new THREE.Vector3(x, CFG.OJO, z), Math.atan2(-dx, -dz), pitch, 1.1);
    }

    function colisionar(p) {
        if (!L) return;
        const hw = L.ancho / 2 - 0.35;
        p.x = clamp(p.x, -hw, hw); p.z = clamp(p.z, 0.45, L.largo - 0.9);
        // Las canales cuelgan a lo largo de cada riel: no se camina a través de ellas
        if (p.z > CFG.Z0 - 0.8 && p.z < L.zFin + 0.8) {
            L.rails.forEach(r => {
                const d = p.x - r.x;
                if (Math.abs(d) < 0.55) p.x = r.x + (d >= 0 ? 0.55 : -0.55);
            });
        }
    }

    function actualizarRecorrido(dt) {
        if (vuelo) {
            vuelo.t += dt; const k = clamp(vuelo.t / vuelo.dur, 0, 1), e2 = k < .5 ? 2 * k * k : 1 - Math.pow(-2 * k + 2, 2) / 2;
            yo.pos.lerpVectors(vuelo.p0, vuelo.p1, e2);
            yo.yaw = vuelo.y0 + (vuelo.y1 - vuelo.y0) * e2; yo.pitch = vuelo.a0 + (vuelo.a1 - vuelo.a0) * e2;
            if (k >= 1) vuelo = null;
        } else if (teclas.size) {
            const vel = (teclas.has('shift') ? CFG.VEL_CORRER : CFG.VEL) * dt;
            const f = new THREE.Vector3(-Math.sin(yo.yaw), 0, -Math.cos(yo.yaw)), r = new THREE.Vector3(-f.z, 0, f.x);
            const m = new THREE.Vector3();
            if (teclas.has('w')) m.add(f); if (teclas.has('s')) m.sub(f);
            if (teclas.has('d')) m.add(r); if (teclas.has('a')) m.sub(r);
            if (teclas.has('q')) yo.yaw += dt * 1.6; if (teclas.has('e')) yo.yaw -= dt * 1.6;
            if (m.lengthSq()) { m.normalize().multiplyScalar(vel); yo.pos.add(m); colisionar(yo.pos); }
        }
        // leve balanceo al caminar
        const andando = teclas.has('w') || teclas.has('s') || teclas.has('a') || teclas.has('d');
        const bob = andando ? Math.sin(performance.now() / 160) * 0.025 : 0;
        camera.position.set(yo.pos.x, yo.pos.y + bob, yo.pos.z);
        camera.rotation.set(yo.pitch, yo.yaw, 0);
    }

    function ponerVista(v) {
        S.vista = v;
        const btn = $('cnModo');
        if (btn) { btn.dataset.vista = v; btn.querySelector('span').textContent = v === 'recorrido' ? 'Vista aérea' : 'Recorrido'; }
        $('cnAyuda').textContent = v === 'recorrido'
            ? 'Arrastra para mirar · W A S D o flechas para caminar · Shift para ir rápido · clic en una canal para ver su detalle'
            : 'Arrastra para girar · rueda para acercar · clic en una canal para ver su detalle';
        $('cnPad').hidden = v !== 'recorrido';
        if (v === 'aerea') {
            if (!THREE.OrbitControls) { ponerVista('recorrido'); return; }
            if (!orbit) { orbit = new THREE.OrbitControls(camera, renderer.domElement); orbit.enableDamping = true; orbit.maxPolarAngle = Math.PI * .47; orbit.minDistance = 3; orbit.maxDistance = 60; }
            orbit.enabled = true;
            scene.fog.near = 80; scene.fog.far = 220;   // sin vaho para ver toda la cámara
            orbit.target.set(0, 1.4, L.largo * .5);
            camera.position.set(L.ancho * .75 + 3, Math.max(8, L.largo * .42), L.largo * .08);
            camera.rotation.order = 'XYZ';
            orbit.update();
        } else {
            if (orbit) orbit.enabled = false;
            scene.fog.near = 9; scene.fog.far = 42;
            camera.rotation.order = 'YXZ';
        }
    }

    // Puntero: arrastrar para mirar; clic para seleccionar
    const ray = new THREE.Raycaster(), ndc = new THREE.Vector2();
    let arrastre = null;
    const lienzo = renderer.domElement;
    lienzo.style.touchAction = 'none';
    lienzo.addEventListener('pointerdown', e => {
        lienzo.setPointerCapture?.(e.pointerId);
        arrastre = { x: e.clientX, y: e.clientY, x0: e.clientX, y0: e.clientY, mov: 0 };
    });
    lienzo.addEventListener('pointermove', e => {
        if (arrastre) {
            const dx = e.clientX - arrastre.x, dy = e.clientY - arrastre.y;
            arrastre.mov += Math.abs(dx) + Math.abs(dy); arrastre.x = e.clientX; arrastre.y = e.clientY;
            if (S.vista === 'recorrido' && arrastre.mov > 4) {
                vuelo = null;
                yo.yaw += dx * 0.0042; yo.pitch = clamp(yo.pitch + dy * 0.0042, -1.25, 1.1);
            }
            ocultarTip();
        } else pedirHover(e);
    });
    lienzo.addEventListener('pointerup', e => {
        const a = arrastre; arrastre = null;
        if (a && a.mov < 6) clicEn(e);
    });
    lienzo.addEventListener('pointerleave', ocultarTip);
    lienzo.addEventListener('wheel', e => {
        if (S.vista !== 'recorrido') return;
        e.preventDefault(); vuelo = null;
        const f = new THREE.Vector3(-Math.sin(yo.yaw), 0, -Math.cos(yo.yaw));
        yo.pos.addScaledVector(f, clamp(-e.deltaY * 0.004, -1, 1)); colisionar(yo.pos);
    }, { passive: false });
    lienzo.addEventListener('dblclick', e => {
        if (S.vista !== 'recorrido') return;
        const hit = intersectar(e, true);
        if (hit && hit.object.name === 'piso') {
            const p = hit.point.clone(); p.y = CFG.OJO; colisionar(p);
            volarA(p, yo.yaw, yo.pitch, Math.min(1.6, p.distanceTo(yo.pos) / 4 + .3));
        }
    });

    function intersectar(e, conPiso) {
        if (!mallas) return null;
        const r = lienzo.getBoundingClientRect();
        ndc.set(((e.clientX - r.left) / r.width) * 2 - 1, -((e.clientY - r.top) / r.height) * 2 + 1);
        ray.setFromCamera(ndc, camera);
        const objetivos = [mallas.grasa, mallas.corte];
        if (conPiso) { const piso = G.getObjectByName('piso'); if (piso) objetivos.push(piso); }
        const hits = ray.intersectObjects(objetivos, false);
        return hits[0] || null;
    }
    function itemDeHit(hit) { return hit && hit.instanceId != null && (hit.object === mallas.grasa || hit.object === mallas.corte) ? mitades[hit.instanceId]?.it : null; }

    function clicEn(e) {
        const it = itemDeHit(intersectar(e, false));
        seleccionar(it || null);
    }

    let hoverPend = null;
    function pedirHover(e) {
        if (hoverPend) return;
        hoverPend = requestAnimationFrame(() => {
            hoverPend = null;
            const it = itemDeHit(intersectar(e, false));
            if (!it) { ocultarTip(); lienzo.style.cursor = S.vista === 'recorrido' ? 'grab' : 'default'; return; }
            lienzo.style.cursor = 'pointer';
            const tip = $('cnTip');
            tip.innerHTML = `<b>${esc(it.canal || 'Sin ID')}</b><span><i style="background:${colorDe(it)}"></i>${esc(it.almacen)} · ${esc(it.riel)}-${String(it.pos).padStart(2, '0')}</span><span>${nf0.format(it.peso)} kg · <em class="d-${nivelDias(it.dias)}">${textoDias(it.dias)}</em></span>`;
            const r = root.getBoundingClientRect();
            tip.style.left = Math.min(e.clientX - r.left + 14, r.width - 230) + 'px';
            tip.style.top = (e.clientY - r.top + 14) + 'px';
            tip.hidden = false;
        });
    }
    function ocultarTip() { const t = $('cnTip'); if (t) t.hidden = true; }

    // Teclado
    const MAPA_TECLAS = { arrowup: 'w', arrowdown: 's', arrowleft: 'q', arrowright: 'e', w: 'w', a: 'a', s: 's', d: 'd', q: 'q', e: 'e', shift: 'shift' };
    document.addEventListener('keydown', e => {
        if (e.target.closest('input, select, textarea')) return;
        const k = MAPA_TECLAS[e.key.toLowerCase()];
        if (k && S.vista === 'recorrido') { teclas.add(k); vuelo = null; e.preventDefault(); }
        if (e.key === 'Escape') seleccionar(null);
    });
    document.addEventListener('keyup', e => { const k = MAPA_TECLAS[e.key.toLowerCase()]; if (k) teclas.delete(k); });
    window.addEventListener('blur', () => teclas.clear());

    // Botones de desplazamiento (táctil o ratón)
    $('cnPad')?.querySelectorAll('[data-k]').forEach(b => {
        const k = b.dataset.k;
        const on = e => { e.preventDefault(); teclas.add(k); vuelo = null; };
        const off = () => teclas.delete(k);
        b.addEventListener('pointerdown', on); b.addEventListener('pointerup', off); b.addEventListener('pointerleave', off); b.addEventListener('pointercancel', off);
    });

    // ---------------- Selección y panel de detalle ----------------
    function seleccionar(it, acercar) {
        S.seleccion = it;
        pintar();
        const panel = $('cnDetalle');
        if (!it) { panel.hidden = true; return; }
        const n = nivelDias(it.dias);
        $('cnDetalleBody').innerHTML = `
            <div class="cn-det-head" style="--c:${colorDe(it)}">
                <small>Canal</small><h3>${esc(it.canal || 'Sin ID')}</h3>
                <span>${esc(it.camara)} · Riel ${esc(it.riel)} · Posición ${String(it.pos).padStart(2, '0')}</span>
            </div>
            <div class="cn-det-dias d-${n}"><b>${textoDias(it.dias)}</b> en cámara${it.fecha ? ` · ingresó ${it.fecha.toLocaleString('es-MX', { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit' })}` : ''}</div>
            <dl>
                <dt>Almacén</dt><dd><i class="sw" style="background:${S.colorAlm.get(it.almacen) || '#888'}"></i>${esc(it.almacen)}</dd>
                <dt>Clasificación</dt><dd>${esc(it.clasif || '—')}</dd>
                <dt>Peso</dt><dd>${it.peso ? nf1.format(it.peso) + ' kg' : '—'}</dd>
                <dt>Lote</dt><dd>${esc(it.lote || '—')}</dd>
                <dt>Origen</dt><dd>${esc(it.origen || '—')}</dd>
                <dt>Destino</dt><dd>${esc(it.destino || '—')}</dd>
                <dt>Notas</dt><dd>${esc(it.notas || '—')}</dd>
            </dl>`;
        panel.hidden = false;
        if (acercar) verDeCerca(it);
    }
    $('cnCerrarDet')?.addEventListener('click', () => seleccionar(null));
    $('cnVerCerca')?.addEventListener('click', () => { if (S.seleccion) verDeCerca(S.seleccion); });

    // ---------------- Paneles: cámaras, KPIs, almacenes, leyenda ----------------
    function pintarCamaras() {
        $('cnCamaras').innerHTML = S.camaras.map(c => {
            const n = S.items.filter(i => i.camara === c && i.ocupado).length;
            return `<button type="button" data-cam="${esc(c)}" class="${c === S.camara ? 'on' : ''}" role="tab" aria-selected="${c === S.camara}">${esc(c)} <small>${n}</small></button>`;
        }).join('');
    }
    $('cnCamaras')?.addEventListener('click', e => {
        const b = e.target.closest('[data-cam]'); if (!b || b.dataset.cam === S.camara) return;
        cambiarCamara(b.dataset.cam);
    });

    function cambiarCamara(c, conservarPose) {
        S.camara = c; S.filtroAlm.clear();
        construirCamara(c);
        pintarCamaras(); pintarPaneles();
        if (S.seleccion && S.seleccion.camara !== c) seleccionar(null);
        if (!conservarPose) {
            const x = L.pasillos[Math.floor(L.pasillos.length / 2)] || 0;
            yo.pos.set(x, CFG.OJO, 1.0); yo.yaw = Math.PI; yo.pitch = -0.06; vuelo = null;
            if (S.vista === 'aerea') ponerVista('aerea');
        } else colisionar(yo.pos);
    }

    function pintarPaneles() {
        const de = S.items.filter(i => i.camara === S.camara);
        const occ = de.filter(i => i.ocupado);
        const kg = occ.reduce((s, i) => s + i.peso, 0);
        const conDias = occ.filter(i => i.dias != null);
        const diasProm = conDias.length ? conDias.reduce((s, i) => s + i.dias, 0) / conDias.length : 0;
        const rojos = occ.filter(i => nivelDias(i.dias) === 'rojo').length;
        const deshuese = occ.filter(i => up(i.destino).includes('DESHUESE')).length;
        const reten = occ.filter(i => up(i.destino).includes('RETEN')).length;
        const kpi = (l, v, sub, cls = '') => `<div class="cn-kpi ${cls}"><small>${l}</small><b>${v}</b>${sub ? `<span>${sub}</span>` : ''}</div>`;
        $('cnKpis').innerHTML =
            kpi('Canales', nf0.format(occ.length), `${nf0.format(de.length - occ.length)} posiciones libres`) +
            kpi('Kg en cámara', nf0.format(kg), `${occ.length ? nf1.format(kg / occ.length) : 0} kg prom.`) +
            kpi('Días promedio', nf1.format(diasProm), `${nf0.format(Math.round(de.length ? occ.length * 100 / de.length : 0))}% ocupación`) +
            kpi(`${CFG.DIAS_ROJO}+ días`, nf0.format(rojos), rojos ? 'Revisar rotación' : 'Sin rezago', rojos ? 'alerta' : '') +
            kpi('A deshuese', nf0.format(deshuese), '') +
            kpi('Retención', nf0.format(reten), '', reten ? 'morado' : '');

        const grupos = new Map();
        occ.forEach(i => {
            const g = grupos.get(i.almacen) || { n: 0, kg: 0, dias: 0, nd: 0, clasif: i.clasif };
            g.n++; g.kg += i.peso; if (i.dias != null) { g.dias += i.dias; g.nd++; } grupos.set(i.almacen, g);
        });
        $('cnAlmacenes').innerHTML = [...grupos].sort((a, b) => a[0].localeCompare(b[0])).map(([alm, g]) => `
            <button type="button" data-alm="${esc(alm)}" class="${S.filtroAlm.has(alm) ? 'on' : ''} ${S.filtroAlm.size && !S.filtroAlm.has(alm) ? 'off' : ''}">
                <i class="sw" style="background:${S.colorAlm.get(alm)}"></i>
                <span class="n"><b>${esc(alm)}</b><small>${esc(g.clasif || '')}</small></span>
                <span class="v"><b>${nf0.format(g.n)}</b><small>${nf0.format(g.kg)} kg · ${g.nd ? nf1.format(g.dias / g.nd) : '—'} d</small></span>
            </button>`).join('') || '<p class="cn-vacio">Sin canales en esta cámara.</p>';
        pintarLeyenda();
        pintarMostrando();
    }
    $('cnAlmacenes')?.addEventListener('click', e => {
        const b = e.target.closest('[data-alm]'); if (!b) return;
        const a = b.dataset.alm;
        S.filtroAlm.has(a) ? S.filtroAlm.delete(a) : S.filtroAlm.add(a);
        pintar(); pintarPaneles();
    });

    function pintarMostrando() {
        const occ = S.items.filter(i => i.camara === S.camara && i.ocupado);
        const vis = occ.filter(pasaFiltro).length;
        const el = $('cnMostrando');
        if (el) el.textContent = vis === occ.length ? `Mostrando las ${nf0.format(occ.length)} canales` : `Resaltadas ${nf0.format(vis)} de ${nf0.format(occ.length)} canales`;
    }

    function pintarLeyenda() {
        let items = [];
        if (S.modoColor === 'dias') items = [[COLOR_DIAS.verde, `0–${CFG.DIAS_AMARILLO - 1} días`], [COLOR_DIAS.ambar, `${CFG.DIAS_AMARILLO}–${CFG.DIAS_ROJO - 1} días`], [COLOR_DIAS.rojo, `${CFG.DIAS_ROJO}+ días`]];
        else if (S.modoColor === 'clasif') items = Object.entries(COLOR_CLASIF).filter(([k]) => k !== 'RETENCION').map(([k, c]) => [c, k]);
        else if (S.modoColor === 'destino') items = [[COLOR_DEST.DESHUESE, 'Deshuese'], [COLOR_DEST.VENTA, 'Venta'], [COLOR_DEST['RETENCIÓN'], 'Retención']];
        else items = [...new Set(S.items.filter(i => i.camara === S.camara && i.ocupado).map(i => i.almacen))].sort().map(a => [S.colorAlm.get(a), a]);
        $('cnLeyenda').innerHTML = `<b>${{ almacen: 'Almacén', dias: 'Días en cámara', clasif: 'Clasificación', destino: 'Destino' }[S.modoColor]}</b>` +
            items.map(([c, t]) => `<span><i style="background:${c}"></i>${esc(t)}</span>`).join('');
    }

    $('cnColor')?.addEventListener('change', e => { S.modoColor = e.target.value; pintar(); pintarLeyenda(); if (S.seleccion) seleccionar(S.seleccion); });
    $('cnMarcas')?.addEventListener('change', e => { S.marcas = e.target.checked; pintar(); });
    $('cnTenir')?.addEventListener('change', e => { S.tenir = e.target.checked; pintar(); });
    $('cnDiasMin')?.addEventListener('input', e => {
        S.diasMin = Number(e.target.value);
        $('cnDiasMinTxt').textContent = S.diasMin ? `${S.diasMin}+ días` : 'Todas';
        pintar(); pintarMostrando();
    });
    $('cnModo')?.addEventListener('click', () => ponerVista(S.vista === 'recorrido' ? 'aerea' : 'recorrido'));
    $('cnEntrada')?.addEventListener('click', irEntrada);
    $('cnFull')?.addEventListener('click', () => {
        if (document.fullscreenElement) document.exitFullscreen?.(); else root.requestFullscreen?.().catch(() => { });
    });
    $('cnTogIzq')?.addEventListener('click', () => root.classList.toggle('sin-panel'));

    // Búsqueda por canal, lote o posición
    function buscar(q) {
        q = up(q); if (!q) return;
        const occ = S.items.filter(i => i.ocupado);
        const it = occ.find(i => up(i.canal) === q) || occ.find(i => up(i.canal).includes(q)) || occ.find(i => up(i.lote) === q) || occ.find(i => up(`${i.riel}-${String(i.pos).padStart(2, '0')}`) === q);
        const out = $('cnBuscarRes');
        if (!it) { out.textContent = `“${q}” no está en el canalero`; out.className = 'cn-buscar-res mal'; return; }
        out.textContent = ''; out.className = 'cn-buscar-res';
        if (it.camara !== S.camara) cambiarCamara(it.camara);
        seleccionar(it, true);
    }
    $('cnBuscar')?.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); buscar(e.target.value); } });
    $('cnBuscarBtn')?.addEventListener('click', () => buscar($('cnBuscar').value));

    // ---------------- Minimapa ----------------
    const mapa = $('cnMapa'), mctx = mapa?.getContext('2d');
    let mapaEsc = null;
    function dibujarMapa() {
        if (!mctx || !L) return;
        const dpr = Math.min(2, window.devicePixelRatio || 1);
        const cw = mapa.clientWidth, chMax = 230;
        const esc2 = Math.min((cw - 16) / L.ancho, (chMax - 16) / L.largo);
        const ch = Math.round(L.largo * esc2 + 16);
        if (mapa.width !== cw * dpr || mapa.height !== ch * dpr) { mapa.width = cw * dpr; mapa.height = ch * dpr; mapa.style.height = ch + 'px'; }
        mctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        mctx.clearRect(0, 0, cw, ch);
        const ox = cw / 2, oy = 8;   // z=0 arriba (puerta)
        const X = x => ox + x * esc2, Y = z => oy + z * esc2;
        mapaEsc = { X, Y, esc2, ox, oy };
        mctx.fillStyle = 'rgba(255,255,255,.06)'; mctx.strokeStyle = 'rgba(255,255,255,.35)'; mctx.lineWidth = 1;
        mctx.fillRect(X(-L.ancho / 2), Y(0), L.ancho * esc2, L.largo * esc2);
        mctx.strokeRect(X(-L.ancho / 2), Y(0), L.ancho * esc2, L.largo * esc2);
        const xp = L.pasillos[Math.floor(L.pasillos.length / 2)] || 0;
        mctx.fillStyle = '#9fd3ea'; mctx.fillRect(X(xp - .8), Y(0) - 2, 1.6 * esc2, 4);
        L.rails.forEach(r => { mctx.strokeStyle = 'rgba(255,255,255,.25)'; mctx.beginPath(); mctx.moveTo(X(r.x), Y(.8)); mctx.lineTo(X(r.x), Y(L.largo - 1.2)); mctx.stroke(); });
        const rad = Math.max(1.6, Math.min(3.2, esc2 * .32));
        posiciones.forEach(p => {
            if (!p.it.ocupado) { mctx.fillStyle = 'rgba(255,255,255,.18)'; mctx.fillRect(X(p.x) - 1, Y(p.z) - 1, 2, 2); return; }
            mctx.fillStyle = pasaFiltro(p.it) ? colorDe(p.it) : 'rgba(120,125,135,.5)';
            mctx.beginPath(); mctx.arc(X(p.x), Y(p.z), rad, 0, 7); mctx.fill();
            if (S.seleccion === p.it) { mctx.strokeStyle = '#ffd34d'; mctx.lineWidth = 2; mctx.beginPath(); mctx.arc(X(p.x), Y(p.z), rad + 3, 0, 7); mctx.stroke(); }
        });
        // Usted está aquí (con cono de visión)
        const px = S.vista === 'recorrido' ? yo.pos.x : camera.position.x, pz = S.vista === 'recorrido' ? yo.pos.z : camera.position.z;
        const ang = S.vista === 'recorrido' ? yo.yaw : Math.atan2(-(orbit?.target.x - camera.position.x || 0), -(orbit?.target.z - camera.position.z || 1));
        const fx = -Math.sin(ang), fz = -Math.cos(ang);
        const a1 = Math.atan2(fz, fx);
        mctx.fillStyle = 'rgba(255,211,77,.25)';
        mctx.beginPath(); mctx.moveTo(X(px), Y(pz)); mctx.arc(X(px), Y(pz), 26, a1 - .55, a1 + .55); mctx.closePath(); mctx.fill();
        mctx.fillStyle = '#ffd34d'; mctx.strokeStyle = '#1b1e23'; mctx.lineWidth = 2;
        mctx.beginPath(); mctx.arc(X(clamp(px, -L.ancho / 2, L.ancho / 2)), Y(clamp(pz, 0, L.largo)), 5, 0, 7); mctx.fill(); mctx.stroke();
    }
    mapa?.addEventListener('click', e => {
        if (!mapaEsc || !L) return;
        const r = mapa.getBoundingClientRect();
        const x = (e.clientX - r.left - mapaEsc.ox) / mapaEsc.esc2, z = (e.clientY - r.top - mapaEsc.oy) / mapaEsc.esc2;
        const p = new THREE.Vector3(x, CFG.OJO, z); colisionar(p);
        volarA(p, yo.yaw, yo.pitch, Math.min(1.6, p.distanceTo(yo.pos) / 5 + .3));
    });

    // ---------------- Bucle ----------------
    function ajustarTamano() {
        const w = cont.clientWidth, h = cont.clientHeight;
        if (!w || !h) return;
        renderer.setSize(w, h, false);
        camera.aspect = w / h; camera.updateProjectionMatrix();
    }
    window.addEventListener('resize', ajustarTamano);
    if (window.ResizeObserver) new ResizeObserver(ajustarTamano).observe(cont);

    let tPrev = performance.now(), tMapa = 0, tReloj = 0;
    function bucle(now) {
        requestAnimationFrame(bucle);
        if (document.hidden) { tPrev = now; return; }
        const dt = Math.min(0.1, (now - tPrev) / 1000); tPrev = now;
        if (S.vista === 'recorrido') actualizarRecorrido(dt); else orbit?.update();
        const t = now / 1000;
        animables.forEach(f => f(dt, t));
        renderer.render(scene, camera);
        if (now - tMapa > 120) { tMapa = now; dibujarMapa(); }
        if (now - tReloj > 1000) { tReloj = now; const c = $('cnClock'); if (c) c.textContent = new Date().toLocaleTimeString('es-MX', { hour: '2-digit', minute: '2-digit', second: '2-digit' }); }
    }

    // ---------------- Datos ----------------
    function cargarDatos(rows) {
        S.items = (rows || []).map(normalizar).filter(i => i.pos > 0);
        const alms = [...new Set(S.items.map(i => i.almacen))].sort((a, b) => a.localeCompare(b, 'es', { numeric: true }));
        alms.forEach((a, i) => { if (!S.colorAlm.has(a)) S.colorAlm.set(a, PALETA_ALM[S.colorAlm.size % PALETA_ALM.length]); });
        S.camaras = [...new Set(S.items.map(i => i.camara))].sort((a, b) => a.localeCompare(b, 'es', { numeric: true }));
    }

    async function refrescar() {
        const url = root.dataset.url; if (!url) return;
        try {
            const r = await fetch(url, { cache: 'no-store', credentials: 'same-origin', headers: { Accept: 'application/json' } });
            if (!r.ok) throw new Error('HTTP ' + r.status);
            const d = await r.json();
            const selId = S.seleccion?.canal;
            cargarDatos(Array.isArray(d) ? d : (d.rows || d.Rows || []));
            if (!S.camaras.includes(S.camara)) S.camara = S.camaras[0] || '';
            cambiarCamara(S.camara, true);
            if (selId) { const it = S.items.find(i => i.canal === selId); seleccionar(it || null); }
            $('cnEstado').textContent = 'En línea';
            $('cnEstado').className = 'ok';
        } catch (e) {
            console.error('Canalero 3D:', e);
            $('cnEstado').textContent = 'Sin conexión';
            $('cnEstado').className = 'mal';
        }
    }

    function falla(msg) {
        const c = $('cnCarga');
        if (c) { c.hidden = false; c.innerHTML = `<div class="cn-falla"><b>No se puede mostrar el canalero 3D</b><span>${esc(msg)}</span></div>`; }
    }

    async function iniciar() {
        let rows = [];
        try { rows = JSON.parse($('cnData')?.textContent || '[]'); } catch { rows = []; }
        if (!rows.length && root.dataset.url) {
            try { const r = await fetch(root.dataset.url, { cache: 'no-store', credentials: 'same-origin' }); const d = await r.json(); rows = Array.isArray(d) ? d : (d.rows || []); } catch { }
        }
        cargarDatos(rows);
        if (!S.camaras.length) { falla('No hay posiciones de canales para mostrar.'); return; }
        try { await document.fonts?.ready; } catch { }
        S.camara = S.camaras[0];
        cambiarCamara(S.camara);
        ponerVista('recorrido');
        ajustarTamano();
        requestAnimationFrame(bucle);
        $('cnCarga').hidden = true;
        if (root.dataset.url) setInterval(refrescar, CFG.REFRESCO_MS);
    }

    window.Canalero3D = { buscar, seleccionar, cambiarCamara, estado: S };
    iniciar();
})();
