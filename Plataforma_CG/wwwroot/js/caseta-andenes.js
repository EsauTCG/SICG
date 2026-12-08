(function(){
 'use strict';
 const root=document.getElementById('csAndenes'); if(!root)return;
 const planta=document.getElementById('csAndenesPlanta'), aviso=document.getElementById('csAndenesAviso'), lista=document.getElementById('csAndenesUnidades'), docks=document.getElementById('csAndenesDisponibles');
 let data=null,busy=false,loading=false,signature='',selecciones=new Map();
 const esc=v=>String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
 const nombres={EN_PATIO:'En patio',ANDEN_ASIGNADO:'Andén asignado',EN_ANDEN:'Colocado en andén',EN_CARGA:'En carga',CARGA_TERMINADA:'Carga terminada',SALIDA_AUTORIZADA:'Salida autorizada'};
 async function json(r){ const d=await r.json().catch(()=>null); if(!r.ok||!d?.ok)throw Error(d?.mensaje||`No se pudo consultar o registrar (HTTP ${r.status}).`); return d; }
 function render(){
   if(!data)return;
   const ds=data.andenes.filter(a=>a.planta===planta.value), us=data.unidades.filter(u=>u.planta===planta.value);
   docks.innerHTML=ds.map(a=>`<span class="${a.ocupante!=null?'ocupado':''}">${esc(a.codigo)} · ${a.ocupante==null?'Libre':'Reservado / ocupado'}</span>`).join('')||'Sin andenes configurados.';
   lista.innerHTML=us.map(u=>{
     const asignable=['EN_PATIO','ANDEN_ASIGNADO'].includes(u.estatus), confirmar=u.estatus==='ANDEN_ASIGNADO'&&u.andenId;
     const opciones=ds.filter(a=>a.ocupante==null||a.ocupante===u.id);
     const elegida=selecciones.get(u.id)||String(u.andenId||'');
     return `<div class="cs-anden-unit" data-unit="${u.id}"><strong>${esc(u.fletera)} · ${esc(u.placas)}</strong><span>${esc(u.folio)} · ${esc(u.operador)}</span><span>${esc(nombres[u.estatus]||u.estatus)}${u.anden?' · '+esc(u.anden):''}</span>${asignable?`<div class="cs-anden-actions"><select class="form-select" data-dock aria-label="Andén para ${esc(u.placas)}"><option value="">Seleccionar andén</option>${opciones.map(a=>`<option value="${a.id}" ${String(a.id)===elegida?'selected':''}>${esc(a.nombre)} (${esc(a.codigo)})</option>`).join('')}</select><button type="button" class="cs-btn" data-action="ASIGNAR">Asignar</button></div>`:''}${confirmar?`<button type="button" class="cs-btn" data-action="CONFIRMAR" data-dock-id="${u.andenId}"><i class="bi bi-check-circle"></i> Confirmar unidad colocada</button>`:''}</div>`;
   }).join('')||'<p>No hay unidades dentro de esta planta.</p>';
 }
 async function refrescar(force=false){
   if(loading||busy)return; loading=true;
   try{
     const d=await json(await fetch(root.dataset.lista,{cache:'no-store',credentials:'same-origin',headers:{Accept:'application/json','X-Requested-With':'XMLHttpRequest'}}));
     const sig=JSON.stringify(d); if(force||sig!==signature){const anterior=planta.value;data=d;signature=sig;planta.innerHTML=d.plantas.map(p=>`<option>${esc(p)}</option>`).join('');if(d.plantas.includes(anterior))planta.value=anterior;render();}
     aviso.textContent=`Actualizado ${new Date().toLocaleTimeString('es-MX')}`;
   }catch(e){data=null;signature='';lista.replaceChildren();docks.replaceChildren();aviso.textContent=e.message;}
   finally{loading=false;}
 }
 planta.addEventListener('change',render);
 lista.addEventListener('change',e=>{if(e.target.matches('[data-dock]'))selecciones.set(Number(e.target.closest('[data-unit]').dataset.unit),e.target.value);});
 lista.addEventListener('click',async e=>{
   const b=e.target.closest('[data-action]');if(!b||busy||loading||!data)return;
   const row=b.closest('[data-unit]'),id=Number(row.dataset.unit),u=data.unidades.find(x=>x.id===id&&x.planta===planta.value),accion=b.dataset.action;
   const andenId=Number(accion==='CONFIRMAR'?b.dataset.dockId:row.querySelector('[data-dock]').value);
   if(!u||!andenId){aviso.textContent='Seleccione un andén.';return;}
   if(accion==='CONFIRMAR'&&!confirm('¿La unidad está físicamente colocada en el andén asignado?'))return;
   busy=true;lista.querySelectorAll('button,select').forEach(el=>el.disabled=true);planta.disabled=true;
   let msg='';try{
     const csrf=document.querySelector('.csx input[name="__RequestVerificationToken"]').value;
     const d=await json(await fetch(root.dataset.registro,{method:'POST',credentials:'same-origin',headers:{'Content-Type':'application/json',Accept:'application/json',RequestVerificationToken:csrf,'X-Requested-With':'XMLHttpRequest'},body:JSON.stringify({paseAccesoId:id,andenId,accion})}));
     selecciones.delete(id);msg=d.mensaje||'Movimiento registrado.';
   }catch(err){msg=err.message;}
   finally{busy=false;planta.disabled=false;await refrescar(true);aviso.textContent=msg+' · '+aviso.textContent;}
 });
 document.getElementById('csAndenesRefresh').addEventListener('click',()=>refrescar(true));
 window.csRefrescarAndenes=()=>refrescar(true);
 refrescar();setInterval(()=>{if(!document.hidden&&!root.contains(document.activeElement))refrescar();},5000);
 document.addEventListener('visibilitychange',()=>{if(!document.hidden)refrescar();});
})();
