/* Phone shell for the shared renderer. Receipt/freshness belongs to native + shared adapter. */
(function(scope){
 'use strict';
 let adapter,view,mode,viewerTarget,returnEye,renderedTheme;
 const modelKeys=['online','hostVersion','hostBuild','lastCheckIn','recentActivityAt','recentTriggers','recentCodexTriggers','allowed','reviewRequired','notForCodex','presence','presenceRevision','presenceAgeMs','local','notice'];
 function getAdapter(){return adapter||(adapter=BirdEyeNative.create());}
 function models(){return getAdapter().adapt(app.machines);}
 function model(id){return models().find(item=>item.id===id);}
 function modal(title,body){overlay.innerHTML='<div class="modal-shade"><section class="modal bird-details" role="dialog" aria-label="'+escapeText(title)+'"><div class="row spread"><h3>'+escapeText(title)+'</h3>'+button('x','Close details','dismiss')+'</div>'+body+'</section></div>';}
 function viewers(host){
  const retained=viewerTarget===host.id&&document.getElementById('viewer-participants');
  viewerTarget=host.id;returnEye=host.id;const current=model(host.id)||host,participants=getAdapter().viewers(current);
  const body=participants.available?(participants.items.length?'<ul class="viewer-details">'+participants.items.map(person=>'<li><strong>'+escapeText(person.name||'Unnamed viewer')+'</strong><span>'+escapeText(person.controlling?'Controlling':'Watching')+(person.verified?' · Verified':' · Device reported')+'</span><span>'+escapeText(person.version?'v'+person.version:'Viewer version not reported')+'</span></li>').join('')+'</ul>':'<p>No connected viewers reported.</p>'):'<p>Viewer details unavailable. Waiting for a fresh host report.</p>';
  if(retained){const dialog=retained.closest('.bird-details'),scroll=dialog.scrollTop;retained.innerHTML=body;dialog.scrollTop=scroll;return;}
  modal('Connected viewers','<div id="viewer-participants">'+body+'</div><button type="button" class="secondary" id="viewer-details-refresh">Refresh details</button><button type="button" class="secondary" id="viewer-machine-details">Machine details</button><button type="button" class="secondary" id="viewer-route-details">Connection route</button>');
  document.getElementById('viewer-details-refresh').onclick=()=>viewers(model(viewerTarget)||current);
  document.getElementById('viewer-machine-details').onclick=()=>details(model(host.id)||current);
  document.getElementById('viewer-route-details').onclick=()=>details(model(host.id)||current,true);
 }
 function closeMenu(restoreFocus=false){
  const menu=document.getElementById('app-menu');if(!menu||menu.hidden)return false;
  const toggle=document.getElementById('app-menu-toggle');menu.hidden=true;toggle.setAttribute('aria-expanded','false');
  if(restoreFocus)toggle.focus({preventScroll:true});return true;
 }
 document.addEventListener('click',event=>{if(!event.target.closest('.app-menu-wrap'))closeMenu();});
 function dismiss(){const appDialog=overlay.querySelector('[data-app-dialog]');overlay.replaceChildren();const id=returnEye;viewerTarget=null;returnEye=null;if(id){const eye=[...root.querySelectorAll('.bird-viewers')].find(node=>node.dataset.host===id);eye?.focus({preventScroll:true});}else if(appDialog)document.getElementById('app-menu-toggle')?.focus({preventScroll:true});}
 function hostMetadata(host){
  const full=String(host.hostVersion||''),version=full.split('+')[0]||'Not reported';
  const rawBuild=String(host.hostBuild||''),build=rawBuild.includes('+')?rawBuild.slice(rawBuild.indexOf('+')+1):rawBuild===version?'':rawBuild;
  const hash=build||(full.includes('+')?full.slice(full.indexOf('+')+1):'');
  const buildHtml=hash?'<details class="host-build"><summary>Show build</summary><code>'+escapeText(hash)+'</code></details>':'Not reported';
  const stamp=host.lastCheckIn,date=stamp?new Date(stamp):null;
  const checked=date&&Number.isFinite(date.getTime())?'<time datetime="'+escapeText(date.toISOString())+'" title="'+escapeText(stamp)+'"><span>'+escapeText(date.toLocaleDateString(undefined,{year:'numeric',month:'short',day:'numeric'}))+'</span><span>'+escapeText(date.toLocaleTimeString(undefined,{hour:'numeric',minute:'2-digit',second:'2-digit',timeZoneName:'short'}))+'</span></time>':escapeText(stamp||'Not reported');
  return '<div class="detail-grid"><span>Machine</span><span>'+escapeText(host.name)+'</span><span>Host version</span><span>'+escapeText(version)+'</span><span>Host build</span><span>'+buildHtml+'</span><span>Last check-in</span><span>'+checked+'</span></div>';
 }
 function details(host,route=false){
  viewerTarget=null;const raw=app.machines.find(m=>m.id===host.id)||{},s=app.sessions.get(host.id)||{};
  const about=hostMetadata(host);
  const routes=['local-first','direct','cloud'].map((r,i)=>'<button type="button" class="secondary" data-route="'+r+'" data-id="'+escapeText(host.id)+'" aria-pressed="'+((s.routeOverride||raw.route||'local-first')===r)+'">'+['Automatic','Direct','Cloud'][i]+'</button>').join('');
  modal(route?'Connection route':'Machine details',about+'<p>'+escapeText(route?(host.local?.description||'Local route has not been verified.'):(host.notice?.description||'No current notifications.'))+'</p>'+(route?'<div class="bird-route-actions">'+routes+'</div>':'')+'<button class="secondary" data-action="settings:'+escapeText(host.id)+'">Machine settings</button>'+(s.connected?'<button class="secondary" data-action="disconnect:'+escapeText(host.id)+'">Close connection</button>':''));
 }
 function dispose(){view?.dispose();view=null;mode=null;renderedTheme=null;viewerTarget=null;returnEye=null;}
 function render(connections=false){
  const desired=connections?'connections':'birds-eye',theme=app.theme==='light'?'light':'dark';
  if(!view||mode!==desired||!root.contains(view.element)){
   dispose();mode=desired;
   root.innerHTML='<section class="portrait parity"><header class="portrait-head row"><div class="app-menu-wrap"><button type="button" class="app-menu-toggle" id="app-menu-toggle" aria-label="BiRD menu" aria-controls="app-menu" aria-expanded="false"><img src="bird.png" alt=""></button><div class="app-menu" id="app-menu" role="group" aria-label="BiRD actions" hidden><button type="button" data-action="app-media-hub">GPU Media Hub</button><button type="button" data-action="app-updates">Updates</button><button type="button" data-action="app-sign-out">Sign out</button><button type="button" data-action="app-about">About</button></div></div><div class="grow"><h2>'+(connections?'Connections':'Nest')+'</h2><p class="small">'+escapeText(app.user)+' · '+escapeText(app.role)+'</p></div>'+button(connections?'arrow-left':'refresh-cw',connections?'Return to desktop':'Refresh machines',connections?'return-desktop':'refresh')+'</header><div class="inventory-notice" role="status"></div><div class="portrait-body parity-body" id="bird-eye-host"></div></section>';
   const toggle=document.getElementById('app-menu-toggle'),menu=document.getElementById('app-menu');
   window.PhoneTvLink?.mount(menu);
   if(app.role==='Admin'){
    const install=document.createElement('button');install.type='button';install.dataset.installTv='';
    install.textContent='Install on Android TV';
    menu.insertBefore(install,menu.querySelector('[data-action="app-sign-out"]'));
   }
   toggle.addEventListener('click',()=>{if(closeMenu())return;menu.hidden=false;toggle.setAttribute('aria-expanded','true');});
   view=BirdEyeRows.mount(document.getElementById('bird-eye-host'),{design:BirdEyeDesign,showCodexHeader:false,theme,icons:BirdEyeNative.icons(theme),
    onOpen:host=>send('connect',{id:host.id}),onViewers:viewers,onActivity:host=>{if(getAdapter().fresh(host)&&host.presence?.activity)send('chat',{id:host.id});},onNotice:host=>details(host),onLocal:host=>details(host,true)});
   window.WatcherFeeds?.mountHeader(view.element);
   renderedTheme=theme;
  }else if(renderedTheme!==theme){
   view.theme(theme,BirdEyeNative.icons(theme));window.WatcherFeeds?.mountHeader(view.element);renderedTheme=theme;
  }
  root.querySelector('.inventory-notice').textContent=app.inventoryError||'';
  view.update(models(),app.recentCodexTriggers);
  if(viewerTarget&&document.getElementById('viewer-details-refresh'))viewers(model(viewerTarget)||{id:viewerTarget});
 }
 function state(data){
  const index=app.machines.findIndex(item=>item.id===data.id);if(index<0)return;
  const next={...app.machines[index]};for(const key of modelKeys)if(Object.hasOwn(data,key))next[key]=data[key];
  next.connected=data.connected;
  if(data.problem)next.notice={kind:data.connected?'failed':'reconnecting',description:data.connected?'The connection reports a problem. Open machine settings for details.':'Connection interrupted. Reconnect to resume.'};
  else if(data.connected)delete next.notice;
  app.machines[index]=next;
 }
 function reset(){dispose();adapter?.reset();adapter=null;viewerTarget=null;}
 scope.PhoneBirdEye={render,dispose,state,reset,viewers,dismiss,closeMenu};
})(window);
