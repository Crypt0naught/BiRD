/* Nearby TV casting. Only the native client can select the desktop to share. */
(() => {
  'use strict';
  let cast = {id:'',state:'closed',machine:'',targets:[]};
  const castIcon = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M2 8V5a2 2 0 0 1 2-2h16a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-7M2 12a7 7 0 0 1 7 7M2 16a3 3 0 0 1 3 3M2 20h.01"/></svg>';

  function updateCastButtons() {
    if(app.screen!=='desktop')return;
    root.querySelector('.tabs')?.classList.toggle('cast-targets',cast.targets.length>0);
    for(const slot of root.querySelectorAll('[data-tab-id]')){
      let toggle=slot.querySelector('[data-cast-tab]');
      if(!cast.targets.length){toggle?.remove();continue;}
      const machine=app.sessions.get(slot.dataset.tabId);
      if(!machine)continue;
      if(!toggle){
        toggle=document.createElement('button');toggle.type='button';toggle.className='tab-cast';
        toggle.dataset.castTab=machine.id;toggle.innerHTML=castIcon;slot.insertBefore(toggle,slot.lastElementChild);
      }
      toggle.setAttribute('aria-label','Cast '+machine.name);
      toggle.setAttribute('aria-pressed',String(cast.state==='linked'&&cast.machine===machine.id));
    }
    const full=root.querySelector('.dock.right [data-action=full]');
    if(!full)return;
    const displaying=cast.state==='linked'&&cast.machine===app.active;
    full.style.display=displaying?'none':'';
    let disconnect=root.querySelector('[data-cast-disconnect]');
    if(!displaying){disconnect?.remove();return;}
    if(!disconnect){
      disconnect=document.createElement('button');disconnect.type='button';disconnect.className='icon selected';
      disconnect.dataset.castDisconnect='';disconnect.innerHTML=castIcon;
      disconnect.setAttribute('aria-label','Disconnect cast');full.after(disconnect);
    }
  }

  function confirmCast(machine, disconnect) {
    if(!machine?.open||(!disconnect&&!cast.targets.length))return;
    const title=disconnect?'Disconnect '+machine.name+' from the TV?':'Do you want to cast '+machine.name+'?';
    const requestId=cast.id;
    const targets=cast.targets.slice();
    const select=targets.length>1&&!disconnect
      ? '<label class="field">Android TV<select id="cast-target">'+targets.map((tv,index)=>
          '<option value="'+escapeText(tv.id)+'">'+escapeText(tv.name+(targets.filter(t=>t.name===tv.name).length>1?' ('+(index+1)+')':''))+'</option>').join('')+'</select></label>'
      : !disconnect?'<p>'+escapeText(targets[0].name)+'</p>':'';
    overlay.innerHTML='<div class="modal-shade"><section class="modal" id="phone-tv-cast" data-app-dialog role="dialog" aria-labelledby="cast-title">'+
      '<h3 id="cast-title">'+escapeText(title)+'</h3>'+select+'<div class="row">'+
      '<button type="button" class="secondary" data-action="dismiss">Cancel</button>'+
      '<button type="button" class="primary" id="confirm-tv-cast">'+(disconnect?'Disconnect':'Cast')+'</button></div></section></div>';
    document.getElementById('confirm-tv-cast').addEventListener('click',()=>{
      if(disconnect){
        if(cast.id===requestId&&cast.machine===machine.id)send('tv-cast-close',{castId:requestId});
      }else{
        const receiver=document.getElementById('cast-target')?.value||targets[0].id;
        if(app.sessions.get(machine.id)?.open&&cast.targets.some(tv=>tv.id===receiver))
          send('tv-cast-start',{id:machine.id,receiver});
        else notice('That TV is no longer available.');
      }
      PhoneBirdEye.dismiss();
    });
  }

  document.addEventListener('click',event=>{
    const tab=event.target.closest('[data-cast-tab]');
    if(tab)confirmCast(app.sessions.get(tab.dataset.castTab),false);
    if(event.target.closest('[data-cast-disconnect]'))confirmCast(app.sessions.get(cast.machine),true);
  });

  function show() {
    const machine = app.sessions.get(cast.state === 'linked' ? cast.machine : app.active);
    if (cast.state !== 'pending' && machine?.open && (cast.state === 'linked' || cast.targets.length)) {
      confirmCast(machine, cast.state === 'linked');
      return;
    }
    const status = cast.state === 'pending' ? 'Connecting to Perch. Approve on the TV if prompted.'
      : !machine?.open ? 'Open the desktop you want to show on the TV first.'
      : 'Searching for Perch. Open Perch on a TV connected to the same network.';
    const existing = overlay.querySelector('#phone-tv-link [role=status]');
    if (existing) { existing.textContent = status; return; }
    overlay.innerHTML = '<div class="modal-shade"><section class="modal" id="phone-tv-link" data-app-dialog role="dialog" aria-label="Connect to Android TV">' +
      '<div class="row spread"><h3>Connect to Android TV</h3>' + button('x', 'Close TV link', 'dismiss') + '</div>' +
      '<p role="status">' + escapeText(status) + '</p></section></div>';
  }

  window.PhoneTvLink = {updateCastButtons,mount(menu) {
    const open = document.createElement('button');
    open.type = 'button';
    open.textContent = 'Connect to Android TV';
    open.addEventListener('click', () => { PhoneBirdEye.closeMenu(); show(); });
    menu.insertBefore(open, menu.querySelector('[data-action="app-sign-out"]'));
  }};

  const receive = window.receive;
  window.receive = (type, data) => {
    if (type === 'signedOut' || type === 'reauthRequired') {
      cast={id:'',state:'closed',machine:'',targets:[]};
    }
    if(type==='tv-cast'){
      const old=cast;cast={...data,targets:Array.isArray(data.targets)?data.targets:[]};
      updateCastButtons();
      if (overlay.querySelector('#phone-tv-link')) show();
      if(old.state!==cast.state){
        if(cast.state==='pending')notice('Connecting to Perch. Approve on the TV if prompted.');
        else if(cast.state==='linked')notice('Casting '+(app.sessions.get(cast.machine)?.name||'desktop')+'.');
        else if(old.state!=='closed')notice('TV cast ended.');
      }
      return;
    }
    receive(type, data);
  };
})();
