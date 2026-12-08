(() => {
'use strict';
const root = document.getElementById('sigo-ln-root');
if (!root || window.sigoLogisticaNotificaciones) return;
window.sigoLogisticaNotificaciones = true;
const url = root.dataset.url, calendar = root.dataset.calendar, icon = root.dataset.icon;
const key = 'sigo.logistica.seen.v2:' + root.dataset.user;
const bell = document.getElementById('ln-bell'), panel = document.getElementById('ln-panel'), list = document.getElementById('ln-list'), counter = document.getElementById('ln-count'), stack = document.getElementById('ln-stack'), enable = document.getElementById('ln-enable'), nativeStatus = document.getElementById('ln-native-status'), status = document.getElementById('ln-status');
if (!bell) return;
let events=[], seen=new Set(), unread=new Set(), started=false, busy=false, authorized=false, timer, stopped=false;
const nf = new Intl.NumberFormat('es-MX',{maximumFractionDigits:2});
const titles={SOLICITUD:'Nueva solicitud de transporte',PEDIDO:'Nuevo pedido ligado',DOCUMENTO:'Nuevo documento ligado',FLETERA:'Fletera asignada'};
function el(tag,text,cls){const e=document.createElement(tag);if(text!=null)e.textContent=text;if(cls)e.className=cls;return e;}
function nativeAvailable(){return window.isSecureContext && 'Notification' in window;}
function permissionUI(){
  enable.disabled=!authorized || !nativeAvailable() || Notification.permission==='denied';
  enable.textContent=nativeAvailable() && Notification.permission==='granted'?'Probar aviso de Windows':'Activar avisos de Windows';
  nativeStatus.textContent=!nativeAvailable()?'Se requiere HTTPS y un navegador compatible.':Notification.permission==='denied'?'Permiso bloqueado: habilítalo en la configuración del sitio.':Notification.permission==='granted'?'Avisos de Windows habilitados.':'Autoriza los avisos para recibirlos fuera de SIGO.';
}
function native(title,body,tag){
 if(!authorized || !nativeAvailable() || Notification.permission!=='granted')return false;
 try{const n=new Notification(title,{body,icon,tag});n.onclick=()=>{window.focus();n.close();if(calendar)location.assign(calendar);};return true;}catch(e){console.warn('SIGO escritorio',e);return false;}
}
enable.addEventListener('click',async()=>{if(!authorized || !nativeAvailable())return;try{if(Notification.permission==='default')await Notification.requestPermission();permissionUI();native('SIGO · Logística','Notificaciones de escritorio habilitadas.','sigo-test');}catch(e){nativeStatus.textContent='No se pudo activar el aviso.';}});
function item(x,floating){const card=el('article',null,'ln-item'), head=el('div',null,'ln-head');head.append(el('strong',titles[x.tipo]||'Movimiento logístico'));if(floating){const close=el('button','×','ln-close');close.type='button';close.setAttribute('aria-label','Cerrar aviso');close.onclick=()=>card.remove();head.append(close);}card.append(head,el('div',x.destino||'SIN DESTINO','ln-destino'),el('div',[x.folio,x.detalle].filter(Boolean).join(' · ')),el('div',[x.vendedor,x.kg==null?'':nf.format(x.kg)+' kg'].filter(Boolean).join(' · ')),el('small','Embarque: '+(x.embarque||'—')+' | Registro: '+String(x.fecha||'').replace('T',' ')));if(x.usuario)card.append(el('small','Usuario: '+x.usuario));return card;}
function paint(){counter.textContent=String(unread.size);counter.hidden=!unread.size;list.replaceChildren();if(!events.length)list.append(el('p','Sin movimientos recientes.'));else events.forEach(x=>list.append(item(x,false)));}
function popup(x){const c=item(x,true);stack.prepend(c);while(stack.children.length>3)stack.lastElementChild.remove();setTimeout(()=>c.remove(),10000);}
function readSeen(){try{const x=JSON.parse(localStorage.getItem(key)||'null');return x&&Array.isArray(x.ids)&&Date.now()-x.at<86400000?x.ids:null;}catch{return null;}}
function saveSeen(){try{localStorage.setItem(key,JSON.stringify({at:Date.now(),ids:[...seen].slice(-2000)}));}catch{}}
function process(data){
 events=data.eventos;authorized=true;bell.hidden=false;permissionUI();
 const previous=readSeen();(previous||[]).forEach(id=>seen.add(id));
 const fresh=events.filter(x=>x.clave&&!seen.has(x.clave));
 if(started||previous!==null){fresh.forEach(x=>unread.add(x.clave));}
 events.forEach(x=>{if(x.clave)seen.add(x.clave);});saveSeen();
 if(started||previous!==null){fresh.slice(0,3).reverse().forEach(x=>{const body=[x.destino,x.vendedor,x.kg==null?'':nf.format(x.kg)+' kg',x.folio,x.detalle,x.embarque?'Embarque: '+x.embarque:''].filter(Boolean).join(' · ');if(!native('SIGO · '+(titles[x.tipo]||'Logística'),body,'sigo-'+x.clave)&&!document.hidden)popup(x);});if(fresh.length>3)native('SIGO · Logística',`${fresh.length-3} movimientos adicionales. Consulta la campana.`, 'sigo-resumen');}
 started=true;paint();status.textContent='Últimas 24 horas · actualización automática';
}
function clearAccess(){authorized=false;bell.hidden=true;panel.hidden=true;stack.replaceChildren();list.replaceChildren();events=[];unread.clear();seen.clear();started=false;}
async function poll(){if(busy||stopped)return;busy=true;try{const response=await fetch(url,{headers:{Accept:'application/json','X-Requested-With':'XMLHttpRequest'},cache:'no-store',credentials:'same-origin'});if(response.status===401||response.status===403||response.redirected){clearAccess();return;}if(!response.ok)throw Error('HTTP '+response.status);const data=await response.json();if(!data.ok||!Array.isArray(data.eventos))throw Error('Respuesta inválida');if(stopped)return;if(navigator.locks&&navigator.locks.request){await navigator.locks.request(key,()=>{if(!stopped)process(data);});}else process(data);}catch(e){status.textContent='No se pudo actualizar. Reintentando…';}finally{busy=false;}}
bell.onclick=()=>{panel.hidden=!panel.hidden;bell.setAttribute('aria-expanded',String(!panel.hidden));permissionUI();};document.getElementById('ln-panel-close').onclick=()=>{panel.hidden=true;bell.setAttribute('aria-expanded','false');};document.getElementById('ln-read').onclick=()=>{unread.clear();paint();};
function start(){stopped=false;clearInterval(timer);poll();timer=setInterval(poll,15000);}document.addEventListener('visibilitychange',()=>{if(!document.hidden)poll();});window.addEventListener('pagehide',()=>{stopped=true;clearInterval(timer);});window.addEventListener('pageshow',e=>{if(e.persisted)start();});start();
})();
