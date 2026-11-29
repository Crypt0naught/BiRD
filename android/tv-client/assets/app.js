'use strict';
const root=document.getElementById('app'),overlay=document.getElementById('overlay');
const app={signedIn:false,user:'',role:'',active:'',machines:[],sessions:new Map(),tabs:[],layout:1,theme:'dark',version:'0.1.4',modal:null,returnFocus:'nest',inventoryAt:0,inventoryError:'',loginBusy:false,restoreRetry:false,loginMessage:'',audioFocus:true,update:{},phoneLinked:false,mediaHub:false,mediaHubInfo:null};
const paths={eye:'<path d="M2 12s3-7 10-7 10 7 10 7-3 7-10 7S2 12 2 12Z"/><circle cx="12" cy="12" r="3"/>',gauge:'<path d="M4 19a10 10 0 1 1 16 0"/><path d="m12 14 5-5"/><circle cx="12" cy="14" r="1"/>',audio:'<path d="M3 14h3v7H5a2 2 0 0 1-2-2v-7a9 9 0 0 1 18 0v7a2 2 0 0 1-2 2h-1v-7h3"/>',left:'<path d="m15 5-7 7 7 7"/>',right:'<path d="m9 5 7 7-7 7"/>',plus:'<path d="M12 5v14M5 12h14"/>'};
paths.layout='<rect x="3" y="3" width="18" height="18" rx="2"/><path d="M12 3v18M3 12h18"/>';
paths.x='<path d="m6 6 12 12M18 6 6 18"/>';
function icon(name){return '<svg viewBox="0 0 24 24" aria-hidden="true">'+paths[name]+'</svg>';}
function esc(value){return String(value??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));}
function posInt(v){const n=Number(v);return Number.isFinite(n)&&n>0?Math.round(n):0;}
function nonNegInt(v){const n=Number(v);return Number.isFinite(n)&&n>=0?Math.round(n):0;}
let requestSequence=0,navigationSequence=0;
function send(action,data={}){if(action==='connect'){data={...data,requestId:String(++requestSequence)};app.pendingConnection={id:data.id,requestId:data.requestId,navigation:navigationSequence};}else if(action==='logout'||action==='disconnect'&&app.pendingConnection?.id===data.id)app.pendingConnection=null;BiRD.send(JSON.stringify({action,...data}));}
const controlsIdle={timer:null,hidden:false,focus:'plus',wakePointer:false};
function applyControls(){
 const hidden=controlsIdle.hidden&&!!app.active&&!app.modal;
 document.body.classList.toggle('controls-hidden',hidden);
 root.querySelectorAll('[data-tv-controls]').forEach(element=>{element.inert=hidden;element.setAttribute('aria-hidden',String(hidden));});
}
function syncControls(){
 if(!app.active||app.modal){clearTimeout(controlsIdle.timer);controlsIdle.timer=null;controlsIdle.hidden=false;}
 else if(!controlsIdle.hidden&&controlsIdle.timer===null)controlsIdle.timer=setTimeout(()=>{
  controlsIdle.timer=null;if(!app.active||app.modal)return;
  controlsIdle.focus=document.activeElement?.dataset?.key||controlsIdle.focus;
  if(document.activeElement?.closest('[data-tv-controls]'))document.activeElement.blur();
  controlsIdle.hidden=true;applyControls();
 },10000);
 applyControls();
}
function controlsActivity(){
 const waking=controlsIdle.hidden;controlsIdle.hidden=false;clearTimeout(controlsIdle.timer);controlsIdle.timer=null;syncControls();
 if(waking&&!app.modal){updateTools();renderGrid();const target=[...root.querySelectorAll('[data-key]')].find(button=>button.dataset.key===controlsIdle.focus&&!button.disabled)||root.querySelector(app.phoneLinked?'[data-key="nest"]':'[data-key="plus"]');target?.focus({preventScroll:true});}
 return waking;
}
window.controlsActivity=controlsActivity;
// Waking with OK/Back/touch must not activate a hidden destructive button.
document.addEventListener('keydown',event=>{if(controlsActivity()){event.preventDefault();event.stopImmediatePropagation();}},true);
document.addEventListener('pointerdown',event=>{if(controlsActivity()){controlsIdle.wakePointer=true;event.preventDefault();event.stopImmediatePropagation();}},true);
document.addEventListener('pointerup',()=>{setTimeout(()=>controlsIdle.wakePointer=false,0);},true);
document.addEventListener('pointercancel',()=>{controlsIdle.wakePointer=false;},true);
document.addEventListener('click',event=>{const waking=controlsActivity();if(waking||controlsIdle.wakePointer){controlsIdle.wakePointer=false;event.preventDefault();event.stopImmediatePropagation();}},true);
document.addEventListener('pointermove',()=>controlsActivity(),{passive:true});
document.addEventListener('wheel',()=>controlsActivity(),{passive:true});
function session(id=app.active){if(!app.sessions.has(id))app.sessions.set(id,{id,name:app.machines.find(m=>m.id===id)?.name||id,audioEnabled:false});return app.sessions.get(id);}
function button(key,name,label,extra=''){return `<button type="button" class="icon" data-key="${key}" data-action="${key}" aria-label="${esc(label)}" ${extra}>${icon(name)}</button>`;}
function presence(id=app.active){return tvPresence(id);}
function badge(id){const p=presence(id);
 const activity=p?.activity,controller=p?.controller;
 const actor=activity?.actor||(['codex','cli'].includes(controller?.clientKind)?controller:null);
 if(!['codex','cli'].includes(actor?.clientKind))return '';const codex=actor.clientKind==='codex',active=codex&&!!((activity?.connected&&(activity.persistent||actor.agentThread))||(controller?.clientKind==='codex'&&controller.agentThread));
 const android=codex&&actor.interactionPlatform==='android';const label=(codex?(active?'Active Codex connection':'Recent Codex activity'):'CLI activity')+(activity?.transferring?' · Transferring files':'')+(android?' · Android':'');
 return `<span class="badge ${active?'active':''}" role="img" aria-label="${esc(label)}" title="${esc(label)}"><img src="codex.png" alt="">${android?'<img class="android" src="android-badge-overlay.svg" alt="">':''}</span>`;
}
function preserveFocus(container,render,fallback){const key=document.activeElement?.dataset?.key,scroll=container.querySelector('.panel-body')?.scrollTop;render();
 const body=container.querySelector('.panel-body');if(body&&scroll!=null)body.scrollTop=scroll;
 const target=[...container.querySelectorAll('[data-key]')].find(b=>b.dataset.key===key)||container.querySelector(fallback||'[data-key]');
 if(target)target.focus({preventScroll:true});}
function render(){
 const key=document.activeElement?.dataset?.key;
  root.innerHTML=`${app.active?'':'<section class="empty-stage"><h1>Perch</h1><p>Use the Perch menu to link your phone, or + to open a connection.</p></section>'}
  <nav data-tv-controls class="tools" aria-label="Viewing tools" ${app.active?'':'hidden'}>${button('close','x','Close selected connection','data-view-only-tool')}${button('viewers','eye','Viewers watching','data-view-only-tool')}${button('speed','gauge','Speedometer','data-view-only-tool')}${button('audio','audio','Audio for selected tab','data-view-only-tool aria-pressed="false"')}</nav>
 <nav data-tv-controls class="top" aria-label="Connections">${button('plus','plus','Open another connection')}</nav>
 <div class="grid-labels" id="grid-labels"></div><div class="message" id="connection-message" role="status"></div><div class="audio-notice" id="audio-notice" role="status"></div>
  <nav data-tv-controls class="bottom" aria-label="Switch tabs and layout" ${app.active?'':'hidden'}>${button('previous','left','Previous connection')}<button type="button" class="icon layout-control" data-key="layout" data-action="layout" aria-label="Screen layout">${icon('layout')}<span id="layout-number">${app.layout}</span></button>${button('next','right','Next connection')}</nav>
  <button data-tv-controls class="nest" data-key="nest" data-action="nest" aria-label="Perch menu"><img src="perch.png" alt=""></button>`;
  syncControls();updateTools();renderGrid();if(!app.modal&&!controlsIdle.hidden)focusViewer(key);
}
function focusViewer(key){
 const target=[...root.querySelectorAll('[data-key]')].find(b=>b.dataset.key===key&&!b.disabled)||root.querySelector(app.active&&!app.phoneLinked?'[data-key="plus"]':'[data-key="nest"]');
 target?.focus({preventScroll:true});
}
function visibleIds(){const index=app.tabs.indexOf(app.active);if(index<0)return [];const start=Math.floor(index/app.layout)*app.layout;return app.tabs.slice(start,start+app.layout);}
function renderGrid(){const grid=root.querySelector('#grid-labels');if(!grid)return;const columns=app.layout===9?3:app.layout===4?2:1,ids=visibleIds();
 const nextHidden=!app.active;if(grid.hidden!==nextHidden)grid.hidden=nextHidden;
 const nextClass='grid-labels '+(app.layout===1?'one':app.layout===9?'nine':'four');if(grid.className!==nextClass)grid.className=nextClass;
 const track=`repeat(${columns},minmax(0,1fr))`;if(grid.style.gridTemplateColumns!==track)grid.style.gridTemplateColumns=track;if(grid.style.gridTemplateRows!==track)grid.style.gridTemplateRows=track;
 while(grid.children.length>app.layout)grid.removeChild(grid.lastChild);
 while(grid.children.length<app.layout){const cell=document.createElement('div');grid.appendChild(cell);}
 const now=Date.now();
 for(let index=0;index<app.layout;index++){
  const cell=grid.children[index],id=ids[index]||'',s=id?session(id):null,stale=!!(s?.lastFrame&&now-s.lastFrame>6000);
  const message=!s||app.cast?.paused&&app.active===id?'':s.problem||(!s.connected?'Connecting…':!s.lastFrame?'Waiting for video…':stale?'Waiting for a fresh picture…':'');
  const active=!!id&&id===app.active,corner=index===columns-1,badgeHtml=s?badge(id):'',audioOn=!!s?.audioEnabled,name=s?.name||'';
  const key=`${id}\0${active?1:0}\0${corner?1:0}\0${name}\0${audioOn?1:0}\0${message}\0${badgeHtml}`;
  if(cell._renderKey===key)continue;
  cell._renderKey=key;
  cell.className=`grid-cell ${active?'active':''} ${corner?'corner':''}`;
  if(id)cell.setAttribute('data-machine',id);else cell.removeAttribute('data-machine');
  if(!s){if(cell.childNodes.length)cell.replaceChildren();continue;}
  let msgEl=cell._msgEl,capEl=cell._capEl,nameEl=cell._nameEl,audioEl=cell._audioEl;
  if(!msgEl||!capEl||msgEl.parentNode!==cell){
   cell.replaceChildren();
   msgEl=document.createElement('div');msgEl.className='tile-message';msgEl.setAttribute('role','status');
   capEl=document.createElement('div');
   nameEl=document.createElement('span');nameEl.className='name';
   audioEl=document.createElement('span');audioEl.className='audio-mark';audioEl.setAttribute('aria-label','Audio enabled');audioEl.textContent='♪';
   capEl.append(nameEl);cell.append(msgEl,capEl);
   cell._msgEl=msgEl;cell._capEl=capEl;cell._nameEl=nameEl;cell._audioEl=audioEl;cell._badgeHtml='';
  }
  if(msgEl.textContent!==message)msgEl.textContent=message;
  const capClass=`cell-caption tab ${active?'active':''}`;if(capEl.className!==capClass)capEl.className=capClass;
  if(active)capEl.setAttribute('aria-current','true');else capEl.removeAttribute('aria-current');
  if(cell._badgeHtml!==badgeHtml){
   cell._badgeHtml=badgeHtml;
   const existingBadge=capEl.querySelector('.badge');if(existingBadge)existingBadge.remove();
   if(badgeHtml)nameEl.insertAdjacentHTML('beforebegin',badgeHtml);
  }
  if(nameEl.textContent!==name)nameEl.textContent=name;
  if(audioOn){if(!audioEl.parentNode)capEl.appendChild(audioEl);}
  else if(audioEl.parentNode)audioEl.remove();
 }}
function updateTools(){const s=session(),available=!!app.active;root.querySelectorAll('[data-view-only-tool]').forEach(b=>b.disabled=!available);
 const viewers=presence()?.viewers;const count=Array.isArray(viewers)?viewers.length:null;const eye=root.querySelector('[data-action="viewers"]');
 if(eye){const countText=String(count??'—');if(eye.dataset.count!==countText){eye.dataset.count=countText;eye.innerHTML=icon('eye')+`<span>${countText}</span>`;}eye.setAttribute('aria-label',`Viewers watching: ${count??'unavailable'}`);}
 const audio=root.querySelector('[data-action="audio"]');if(audio){audio.setAttribute('aria-pressed',!!s.audioEnabled);audio.setAttribute('aria-label',`${s.audioEnabled?'Turn off':'Turn on'} audio for ${s.name||'selected tab'}`);}
 for(const action of ['previous','next']){const b=root.querySelector(`[data-action="${action}"]`);if(b)b.disabled=app.phoneLinked||app.tabs.length<2;}
 for(const action of ['plus','close']){const b=root.querySelector(`[data-action="${action}"]`);if(b)b.disabled=app.phoneLinked||(action==='close'&&!available);}
 const layoutNumber=root.querySelector('#layout-number');if(layoutNumber)layoutNumber.textContent=app.layout;
 const layoutButton=root.querySelector('[data-action="layout"]');if(layoutButton)layoutButton.disabled=app.cast?.state==='linked';
 root.querySelector('[data-action="layout"]')?.setAttribute('aria-label',`Screen layout: ${app.layout} machine${app.layout===1?'':'s'}. Switch to ${app.layout===1?4:app.layout===4?9:1}.`);
 const message=root.querySelector('#connection-message');if(message){const stale=s.lastFrame&&Date.now()-s.lastFrame>6000;
 message.textContent=!available||app.layout!==1||app.cast?.paused?'':s.problem||(!s.connected?'Connecting…':!s.lastFrame?'Waiting for video…':stale?'Video interrupted · Waiting for a fresh picture…':'');}
 const audioNotice=root.querySelector('#audio-notice');if(audioNotice)audioNotice.textContent=s.audioEnabled?(s.audioProblem?'Audio unavailable · '+s.audioProblem:!app.audioFocus?'Audio paused by the TV':''):'';
}
function shell(title,body,narrow=false,footer=''){return `<div class="shade"><section class="panel ${narrow?'narrow':''}" role="dialog" aria-modal="true" aria-label="${esc(title)}"><header><h2>${esc(title)}</h2><span class="back-hint">Back to return</span></header><div class="panel-body">${body}</div>${footer?'<footer class="panel-footer">'+footer+'</footer>':''}</section></div>`;}
function openModal(kind){navigationSequence++;if(kind!=='connections')tvDisposeCatalog();if(!app.modal)app.returnFocus=document.activeElement?.dataset?.key||'nest';app.modal=kind;syncControls();root.inert=true;renderModal();}
function closeModal(){navigationSequence++;tvDisposeCatalog();app.modal=null;overlay.replaceChildren();root.inert=false;controlsActivity();focusViewer(app.returnFocus);}
function updateBox(){const u=app.update||{},busy=['checking','downloading','installing'].includes(u.state);return `<p class="muted" role="status">${esc(u.message||'Check your Nest for a newer TV version.')}</p><button class="menu-item" data-key="update-check" data-action="update-check" ${busy?'disabled':''}>Check for updates</button>${['available','permission'].includes(u.state)?`<button class="menu-item" data-key="update-install" data-action="update-install">${u.state==='permission'?'Install update':'Update to '+esc(u.version)}</button>`:''}`;}
function renderModal(){if(!app.modal)return;if(app.modal==='connections'||app.modal==='catalog-inspector'){tvRenderCatalog();return;}preserveFocus(overlay,()=>{
 const s=session();let title='',body='',footer='',narrow=false;
 if(app.modal==='cast-request'){
  title='Cast '+(app.cast?.name||'this desktop')+' on this TV?';narrow=true;
   const relayNote=app.cast?.relayHost?`<p class="muted">Relay: ${esc(app.cast.relayHost)}</p>`:'';
   body=relayNote+'<p>Accept to remember this phone for future casts.</p><button class="menu-item" data-key="cast-decline" data-action="cast-decline">Decline</button>'+
    '<button class="menu-item" data-key="cast-accept" data-action="cast-accept">Accept cast</button>';
 }
 if(app.modal==='nest'){title='Perch';narrow=true;body=`<p class="muted">${app.signedIn?esc(app.user):'Not signed in'}</p><button class="menu-item" data-key="phone-link" data-action="${app.phoneLinked?'phone-stop':'phone-link'}">${app.phoneLinked?'Disconnect phone':'Link a phone'}</button><button class="menu-item" data-key="account" data-action="${app.signedIn?'logout':'sign-in'}">${app.signedIn?'Sign out':'Sign in'}</button><button class="menu-item" data-key="theme" data-action="theme">${app.theme==='dark'?'Light theme':'Dark theme'}</button><button class="menu-item" data-key="media-hub" data-action="media-hub">GPU Media Hub (${app.mediaHub?'ON':'OFF'})</button><button class="menu-item" data-key="about" data-action="about">About</button>`;}
 if(app.modal==='media-hub'){
  title='Nest GPU Media Hub';narrow=true;
  const info=app.mediaHubInfo;
  const statusText=!info?'Checking Nest GPU Media Hub status…':!info.available?'Nest GPU Media Hub status unavailable (check sign-in or update Nest).':info.enabled?(info.hardwareTranscode&&info.gpuName?'Nest GPU ready: '+info.gpuName+(info.mosaic?' (4-up / 9-up Mosaic ready)':''):'Nest GPU Media Hub is enabled (passthrough).'):'Nest GPU Media Hub is currently disabled on Nest.';
  body=`<p class="muted" role="status">${esc(statusText)}</p><button class="menu-item" data-key="media-hub-toggle" data-action="media-hub-toggle" aria-pressed="${app.mediaHub}">${app.mediaHub?'✓ Nest GPU Media Hub: ON (Opted In)':'Nest GPU Media Hub: OFF (Opt-In)'}</button><p class="muted" style="font-size:17px">Routes cloud video and 4-up / 9-up multi-view grids through your Nest server for GPU-accelerated passthrough, adaptive transcoding, and single-stream Mosaic compositing. While enabled, the stream is processed by Nest strictly in volatile memory; Nest contains no screen capture, screenshot, or recording capabilities, so your content remains safe within Nest administration. Control and keyboard input always remain end-to-end encrypted directly with the Host.</p>`;
 }
 if(app.modal==='phone-link'){
   title='Link a phone';narrow=true;
   body='<p>Connect your phone to the same network as this TV. In BiRD Watcher, open a desktop and select the Cast icon on its tab.</p>'+
    (app.castRemembered?'<button class="menu-item" data-key="phone-forget" data-action="phone-forget">Forget remembered phone</button>':'');
 }
 if(app.modal==='about'){title='About';narrow=true;body=`<p style="font-size:24px">Perch</p><p class="muted">Version ${esc(app.version)}</p>${updateBox()}<p class="muted">Use + to open a connection. The arrows select a machine, X closes it, and the center button cycles 1, 4 and 9 screens. Audio stays enabled for each tab until you turn it off.</p>`;}
 if(app.modal==='viewers'){title='Viewers watching';const p=presence();body=Array.isArray(p?.viewers)?`<div class="viewers">${(p.viewers||[]).map(v=>`<div class="viewer">${esc(v.name)}${v.clientKind==='codex'?' · Codex':''}<small>${v.controlling?'Controlling':'Watching'}${v.verified?' · Verified account':' · Device-reported'} · Viewer version: ${esc(v.version||'Not reported')}</small></div>`).join('')||'<p class="muted">0 connected viewers.</p>'}</div>`:'<p class="muted">Viewer information is unavailable. No fresh viewer list was reported.</p>';}
 if(app.modal==='speed'){title='Speedometer';const f=s.format||{},stale=!s.lastFrame||Date.now()-s.lastFrame>6000;const vw=posInt(f.width),vh=posInt(f.height),sw=posInt(f.sourceWidth),sh=posInt(f.sourceHeight),codecLabel=f.regionBatch?'Desktop regions':(f.codec==='h265'||f.codec==='hevc'?'H.265':'H.264');const bps=Number(s.bitrate);const mbps=Number.isFinite(bps)&&bps>=0?(bps/1000000).toFixed(1):'0.0';const routeLabel=s.mediaRoute==='media-hub-mosaic'?'Nest GPU Media Hub (Mosaic '+(app.layout===9?'3×3':'2×2')+')':s.mediaRoute==='media-hub'?'Nest GPU Media Hub':s.mediaRoute==='direct'?'Direct':s.mediaRoute==='cloud'?'Cloud':s.connected?'Connecting':'—';body=`<dl class="details"><dt>Video route</dt><dd>${routeLabel}</dd><dt>Routing policy</dt><dd>${s.routePolicy==='cloud'?'Cloud only (set in Nest Viewer)':s.routePolicy==='direct'?'Direct only':'Local first (auto LAN handover)'}</dd><dt>Machine</dt><dd>${esc(s.name)}</dd><dt>Connection</dt><dd>${s.connected?esc(s.route||'Connected'):'Disconnected'}</dd><dt>Latency</dt><dd>${s.connected?nonNegInt(s.latency)+' ms':'—'}</dd><dt>Frame rate</dt><dd>${!stale&&s.streaming?nonNegInt(s.fps)+' fps':'—'}</dd><dt>Video bitrate</dt><dd>${!stale&&s.streaming?mbps+' Mbps':'—'}</dd><dt>Video</dt><dd>${vw&&vh?codecLabel+' · '+vw+' × '+vh:'—'}</dd><dt>Desktop</dt><dd>${sw&&sh?sw+' × '+sh:'—'}</dd><dt>Audio</dt><dd>${s.audioEnabled?(s.audioPlaying?'Playing · '+(s.audioSynchronized?'Shared timing':'Local timing'):esc(s.audioProblem||'Connecting…')):'Off'}</dd><dt>TV public clock</dt><dd>${esc(s.publicClocks?.viewer||'Select Check clocks')}</dd><dt>Host public clock</dt><dd>${esc(s.publicClocks?.host||'Select Check clocks')}</dd></dl>`;
  footer=`<button class="menu-item" data-key="time-check" data-action="time-check" ${s.connected?'':'disabled'}>Check clocks</button>`;}
 overlay.innerHTML=shell(title,body,narrow,footer);
 },'[data-key]');if(!overlay.querySelector('[data-key]')){const panel=overlay.querySelector('.panel');panel.tabIndex=-1;panel.focus();}}
function prefillNestRelay(value){const address=document.getElementById('nest-url');if(address&&!address.dataset.edited)address.value=value||'';}
function login(){navigationSequence++;tvDisposeCatalog();if(!app.modal)app.returnFocus=document.activeElement?.dataset?.key||'nest';app.modal='login';syncControls();root.inert=true;overlay.innerHTML=shell('Sign in to Nest',`<form class="login-form" id="sign-in"><label class="field">Nest address<input data-key="url" id="nest-url" type="url" autocomplete="url" autocapitalize="off" spellcheck="false" placeholder="wss://your-nest/relay" required></label><label class="field">Username<input data-key="username" id="username" autocomplete="username" autocapitalize="off" spellcheck="false" value="${esc(app.savedLogin?.username)}" required></label><label class="field">Password<input data-key="password" id="password" type="password" autocomplete="current-password" required></label><button class="primary" data-key="login" id="login-button" ${app.loginBusy?'disabled':''}>Sign in</button><button type="button" class="primary" data-key="retry" data-action="restore-login" id="restore-login" ${app.restoreRetry?'':'hidden'}>Retry saved sign-in</button><div class="form-message" id="login-message" role="status">${esc(app.loginMessage)}</div></form>`);
 const address=document.getElementById('nest-url');address.addEventListener('input',()=>address.dataset.edited='true');prefillNestRelay(app.savedLogin?.url??app.relay);document.getElementById('sign-in').addEventListener('submit',event=>{event.preventDefault();if(app.loginBusy)return;app.loginBusy=true;const password=document.getElementById('password');
 send('login',{url:document.getElementById('nest-url').value,username:document.getElementById('username').value,password:password.value});password.value='';document.getElementById('login-button').disabled=true;document.getElementById('login-message').textContent='Signing in…';document.activeElement?.blur();});
 document.getElementById('nest-url').focus();}
function cycle(direction){if(app.tabs.length<2)return;const index=app.tabs.indexOf(app.active);send('connect',{id:app.tabs[(index+direction+app.tabs.length)%app.tabs.length]});}
function notice(text){const n=document.getElementById('notice');n.textContent=text||'';clearTimeout(notice.timer);notice.timer=setTimeout(()=>n.textContent='',6000);}
document.addEventListener('click',event=>{
 const action=event.target.closest('[data-action]')?.dataset.action;if(action==='catalog-back'){tvCloseInspector();return;}
 if(action==='plus'){if(!app.signedIn)login();else{openModal('connections');send('refresh');}}
 else if(action==='nest')openModal('nest');else if(action==='sign-in')login();else if(action==='about')openModal('about');
 else if(action==='media-hub'){app.mediaHubInfo=null;openModal('media-hub');send('media-hub-info');}
 else if(action==='media-hub-toggle'){app.mediaHub=!app.mediaHub;send('media-hub',{enabled:app.mediaHub});renderModal();}
 else if(action==='phone-link')openModal('phone-link');
 else if(action==='phone-forget')send('tv-link-forget');
 else if(action==='phone-stop'){send('tv-link-close');closeModal();}
 else if(action==='cast-accept'||action==='cast-decline'){
  if(app.cast?.state==='pending')send('tv-cast-reply',{id:app.cast.id,accept:action==='cast-accept'});
  closeModal();
 }
 else if(action==='theme'){app.theme=app.theme==='dark'?'light':'dark';document.body.classList.toggle('light',app.theme==='light');send('theme',{theme:app.theme});renderModal();}
 else if(action==='logout'){send('logout');closeModal();}
 else if(action==='viewers'||action==='speed')openModal(action);
 else if(action==='time-check'&&app.active){session().publicClocks={viewer:'Checking…',host:'Checking…'};send('time-check',{id:app.active});renderModal();}
 else if(action==='audio')send('audio');else if(action==='previous')cycle(-1);else if(action==='next')cycle(1);
 else if(action==='close'&&app.active)send('disconnect',{id:app.active});
 else if(action==='update-check'||action==='update-install')send(action);
 else if(action==='layout'){app.layout=app.layout===1?4:app.layout===4?9:1;send('layout',{count:app.layout});updateTools();renderGrid();}
 else if(action==='restore-login'){if(!app.loginBusy){app.loginBusy=true;document.getElementById('login-button').disabled=true;send('restore-login');}}
});
function focusables(){if(controlsIdle.hidden&&!app.modal)return [];return [...(app.modal?overlay:root).querySelectorAll('button:not(:disabled),input:not(:disabled),[tabindex="0"]')].filter(e=>!e.hidden&&!e.closest('[inert]')&&e.getClientRects().length);}
function navigate(key){
 if(app.modal==='speed'&&(key==='ArrowUp'||key==='ArrowDown')){
  overlay.querySelector('.panel-body')?.scrollBy(0,key==='ArrowUp'?-48:48);return;
 }
 const buttons=focusables();if(!buttons.length)return;
 const current=document.activeElement;if(!buttons.includes(current)){buttons[0].focus();return;}
 if(tvNavigateMachineList(current,key))return;
 const here=current.getBoundingClientRect(),hx=here.x+here.width/2,hy=here.y+here.height/2;
 const horizontal=key==='ArrowLeft'||key==='ArrowRight',sign=key==='ArrowLeft'||key==='ArrowUp'?-1:1;
 const row=horizontal?current.closest('.bird-row'):null;
 const candidates=buttons.filter(e=>e!==current&&(!row||row.contains(e))).map(e=>{const r=e.getBoundingClientRect(),dx=r.x+r.width/2-hx,dy=r.y+r.height/2-hy;
 const along=horizontal?dx:dy,across=horizontal?dy:dx;return {e,along:along*sign,score:Math.abs(along)+Math.abs(across)*2};}).filter(x=>x.along>4).sort((a,b)=>a.score-b.score);
 candidates[0]?.e.focus();}
document.addEventListener('keydown',event=>{
 if(event.key==='Escape'||event.key==='BrowserBack'){event.preventDefault();if(!back())send('exit');return;}
 if(['ArrowUp','ArrowDown','ArrowLeft','ArrowRight'].includes(event.key)){
  if(event.target.matches('input')&&(event.key==='ArrowLeft'||event.key==='ArrowRight'))return;
  event.preventDefault();navigate(event.key);
 }else if(event.key==='Tab'){const list=focusables();if(!list.length)return;event.preventDefault();const step=event.shiftKey?-1:1;list[(list.indexOf(document.activeElement)+step+list.length)%list.length].focus();}
});
window.back=()=>{if(controlsActivity())return true;if(app.modal==='catalog-inspector'){tvCloseInspector();return true;}if(['about','phone-link','media-hub'].includes(app.modal)){openModal('nest');return true;}if(app.modal){if(app.modal==='cast-request'&&app.cast?.state==='pending')send('tv-cast-reply',{id:app.cast.id,accept:false});closeModal();return true;}return false;};
window.remoteKey=key=>{if(controlsActivity())return;if(key==='Enter'){const current=document.activeElement;if(current?.matches('button:not(:disabled),summary'))current.click();}else navigate(key);};
function reportEditing(element){send('editing',{enabled:element?.matches('input')||false,findMachine:element?.dataset.key==='bird-search'});}
document.addEventListener('focusin',event=>reportEditing(event.target));
document.addEventListener('focusout',()=>setTimeout(()=>reportEditing(document.activeElement),0));
window.receive=(type,data)=>{
 if(type==='settings'){app.theme=data.theme;app.version=data.version;app.relay=data.relay||'';prefillNestRelay(app.savedLogin?.url??app.relay);app.castRemembered=data.castRemembered===true;app.mediaHub=data.mediaHub===true;if([1,4,9].includes(data.layout))app.layout=data.layout;document.body.classList.toggle('light',app.theme==='light');updateTools();renderGrid();}
 else if(type==='media-hub-info'){app.mediaHubInfo=data;if(app.modal==='media-hub')renderModal();}
 else if(type==='tv-cast-trust'){app.castRemembered=data.remembered===true;if(app.modal==='phone-link')renderModal();}
 else if(type==='layout'){app.layout=data.count;updateTools();renderGrid();}
 else if(type==='nestSetup'){if(!app.signedIn){app.relay=data.relay;if(app.modal==='login')prefillNestRelay(app.relay);else login();}}
 else if(type==='restoring'){app.savedLogin=data;app.loginBusy=true;app.loginMessage='Restoring saved sign-in…';if(app.modal==='login'){prefillNestRelay(data.url);document.getElementById('login-button').disabled=true;document.getElementById('login-message').textContent=app.loginMessage;}}
 else if(type==='restoreFailed'){app.loginBusy=false;app.restoreRetry=data.retry;app.loginMessage=data.message;if(app.modal==='login'){document.getElementById('login-button').disabled=false;document.getElementById('login-message').textContent=data.message;document.getElementById('restore-login').hidden=!data.retry;}}
 else if(type==='signedIn'){app.pendingConnection=null;tvReset();tvObserve();app.signedIn=true;app.user=data.username;app.role=data.role;app.loginBusy=false;app.loginMessage='';app.restoreRetry=false;if(app.modal==='login')closeModal();else if(app.modal==='nest')renderModal();render();}
 else if(type==='signedOut'){app.relay=data.relay??app.relay;app.pendingConnection=null;tvReset();app.signedIn=false;app.loginBusy=false;app.loginMessage='';app.restoreRetry=false;app.savedLogin=null;app.phoneLinked=false;app.cast=null;app.active='';app.tabs=[];app.sessions.clear();app.machines=[];app.returnFocus='nest';closeModal();render();}
 else if(type==='tv-cast'){
  const prior=app.cast;app.cast=data;
  if(data.state==='pending'&&data.id!==prior?.id)openModal('cast-request');
  else if(data.state!=='pending'&&app.modal==='cast-request')closeModal();
  updateTools();renderGrid();
 }
 else if(type==='tv-presentation'){
  if(!app.signedIn&&!data.casting&&!app.phoneLinked)return;app.pendingConnection=null;app.phoneLinked=!!data.linked;app.active=data.active||'';
  app.tabs=(data.tabs||[]).map(tab=>{session(tab.id).name=tab.name;return tab.id;});
  if(app.phoneLinked&&app.modal==='phone-link')closeModal();
  tvStageObserve();render();
 }
 else if(type==='machines'){app.machines=data.items||[];tvObserve();app.inventoryAt=Date.now();app.inventoryError='';if(['connections','catalog-inspector'].includes(app.modal))renderModal();if(!isQuietFullscreenVideo())updateBadges();}
 else if(type==='inventoryError'){app.inventoryError='Nest is unavailable. Last known machines are shown; activity indicators expire after 20 seconds.';if(['connections','catalog-inspector'].includes(app.modal))renderModal();}
 else if(type==='opened'){const pending=app.pendingConnection;if(data.requestId!==undefined&&(!app.signedIn||!pending||pending.requestId!==data.requestId||pending.id!==data.id))return;if(data.requestId===undefined&&pending)return;const dismiss=!pending||pending.navigation===navigationSequence;app.pendingConnection=null;app.active=data.id;session().name=data.name;if(Array.isArray(data.tabs))app.tabs=[...new Set(data.tabs.filter(id=>typeof id==='string'&&id))];if(!app.tabs.includes(data.id))app.tabs.push(data.id);if(app.modal&&dismiss)closeModal();render();}
 else if(type==='publicClocks'){session(data.id).publicClocks=data;if(app.modal==='speed'&&data.id===app.active)renderModal();}
 else if(type==='state'){Object.assign(session(data.id),data);tvReceiveState(data);if(!isQuietFullscreenVideo()){updateTools();updateBadges();}if(['viewers','speed','connections','catalog-inspector'].includes(app.modal))renderModal();}
 else if(type==='closed'){const index=app.tabs.indexOf(data.id);app.tabs=app.tabs.filter(id=>id!==data.id);app.sessions.delete(data.id);tvStageObserve();if(app.active===data.id){app.active='';if(app.tabs.length)send('connect',{id:app.tabs[Math.min(Math.max(index,0),app.tabs.length-1)]});}render();}
 else if(type==='update'){app.update=data;if(app.modal==='about')renderModal();}
 else if(type==='audioFocus'){app.audioFocus=data.available;updateTools();}
 else if(type==='error'){app.loginBusy=false;if(app.modal==='login'){document.getElementById('login-button').disabled=false;document.getElementById('login-message').textContent=data.message;}else notice(data.message);}
 else if(type==='notice')notice(data.message);
};
function isQuietFullscreenVideo(){
 if(!app.active||!controlsIdle.hidden||app.modal)return false;
 const now=Date.now();
 for(const id of visibleIds()){
  const s=session(id);
  if(!s.connected||!s.lastFrame||now-s.lastFrame>6000||s.problem)return false;
  if(s.audioEnabled&&(s.audioProblem||!app.audioFocus))return false;
 }
 if(root.querySelector('#connection-message')?.textContent||root.querySelector('#audio-notice')?.textContent)return false;
 for(const el of root.querySelectorAll('.tile-message'))if(el.textContent)return false;
 return true;
}
function updateBadges(){renderGrid();}
setInterval(()=>{if(!isQuietFullscreenVideo()){updateTools();updateBadges();}if(['viewers','speed','connections','catalog-inspector'].includes(app.modal))renderModal();},2000);
setInterval(()=>{const idleVideo=!!app.active&&controlsIdle.hidden&&!app.modal;if(app.signedIn&&!document.hidden&&(!idleVideo||Date.now()-app.inventoryAt>=60000))send('refresh');if(['connections','catalog-inspector'].includes(app.modal))renderModal();},10000);
document.addEventListener('visibilitychange',()=>{if(!document.hidden){controlsActivity();if(app.signedIn)send('refresh');}});
render();send('ready');
