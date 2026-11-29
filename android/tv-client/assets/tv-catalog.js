/* TV-only mounting, read-only row inspection and focus. Public observations are
   normalized by the shared native adapter; this file never probes a machine. */
const tvNative=BirdEyeNative.create();
const tvStageNative=BirdEyeNative.create();
let tvModels=[],tvCatalogRows=null,tvCatalogIcons=null,tvInspector=null;
let tvStageModels=[],tvCatalogDirty=false;
const tvPublicFields=['online','allowed','reviewRequired','notForCodex','hostVersion','hostBuild','lastCheckIn','presence','presenceRevision','presenceAgeMs','notice','local'];
function tvObserve(){tvCatalogDirty=false;tvModels=tvNative.adapt(app.machines);const authorized=new Set(app.machines.filter(m=>m.allowed!==false).map(m=>m.id));for(const s of app.sessions.values())if(!authorized.has(s.id)){s.wirePresence=null;s.wirePresenceRevision=null;s.wirePresenceAgeMs=null;}tvStageObserve();}
function tvStageObserve(){tvStageModels=tvStageNative.adapt([...app.sessions.values()].map(s=>({id:s.id,name:s.name,online:s.connected===true,presence:s.wirePresence,presenceRevision:s.wirePresenceRevision,presenceAgeMs:s.wirePresenceAgeMs})));}
function tvReceiveState(data){const item=app.machines.find(item=>item.id===data.id);if(item){for(const key of tvPublicFields)if(Object.hasOwn(data,key))item[key]=data[key];if(['connections','catalog-inspector'].includes(app.modal))tvObserve();else tvCatalogDirty=true;}tvStageObserve();}
function tvPresence(id){const model=tvStageModels.find(item=>item.id===id);return tvStageNative.fresh(model)?app.sessions.get(id)?.wirePresence:null;}
function tvDisposeCatalog(){tvCatalogRows?.dispose();tvCatalogRows=null;tvCatalogIcons=null;tvInspector=null;}
function tvReset(){tvDisposeCatalog();tvNative.reset();tvStageNative.reset();tvModels=[];tvStageModels=[];tvCatalogDirty=false;}
function tvViewerBody(model){
 const result=tvNative.viewers(model);
 if(!result.available)return '<p class="muted" role="status">Viewer details unavailable. No fresh viewer list was reported for this machine.</p>';
 const count=result.items.length;
 return `<p class="muted" role="status">${count} connected viewer${count===1?'':'s'}${count>100?'. Showing the first 100.':'.'}</p><div class="viewers">${result.items.slice(0,100).map((viewer,index)=>`<div class="viewer" tabindex="0" data-key="catalog-viewer-${esc(viewer.id||index)}">${esc(viewer.name||'Viewer')}${viewer.clientKind==='codex'?' · Codex':viewer.clientKind==='cli'?' · CLI':viewer.interactionPlatform==='android'?' · Android':''}<small>${viewer.controlling?'Controlling':'Watching'}${viewer.verified?' · Verified account':' · Device-reported'} · Viewer version: ${esc(viewer.version||'Not reported')}</small></div>`).join('')}</div>`;
}
function tvDetails(model){return `<dl class="details"><dt>Host version</dt><dd>${esc(model?.hostVersion||'Not reported')}</dd><dt>Host build</dt><dd>${esc(model?.hostBuild||'Not reported')}</dd><dt>Last check-in</dt><dd>${esc(model?.lastCheckIn||'Not reported')}</dd></dl>`;}
function tvOpenInspector(model,kind){
 navigationSequence++;
 tvInspector={id:model.id,kind,key:document.activeElement?.dataset?.key||'bird-viewers-'+model.id};app.modal='catalog-inspector';
 overlay.querySelector('#tv-catalog-shade').inert=true;tvRenderInspector(true);
}
function tvRenderInspector(first=false){
 if(!tvInspector)return;
 const model=tvModels.find(item=>item.id===tvInspector.id),title=model?.name||'Machine details';
 let host=overlay.querySelector('#tv-catalog-inspector');if(!host){host=document.createElement('div');host.id='tv-catalog-inspector';overlay.append(host);}
 const body=tvInspector.kind==='viewers'?tvViewerBody(model):`<p class="muted" role="status">${esc(model?.notice?.description||model?.local?.description||'No additional machine status was reported.')}</p>`;
 preserveFocus(host,()=>{host.innerHTML=shell(title,`<button class="menu-item" data-key="catalog-back" data-action="catalog-back">Back to Bird’s Eye</button>${body}${tvDetails(model)}`);},'[data-key="catalog-back"]');
 if(first)host.querySelector('[data-key="catalog-back"]').focus();
}
function tvCloseInspector(){
 if(!tvInspector)return;navigationSequence++;const key=tvInspector.key;tvInspector=null;overlay.querySelector('#tv-catalog-inspector')?.remove();
 const shade=overlay.querySelector('#tv-catalog-shade');if(shade)shade.inert=false;app.modal='connections';
 const target=[...overlay.querySelectorAll('[data-key]')].find(element=>element.dataset.key===key&&!element.disabled)||overlay.querySelector('[data-key="bird-search"]');target?.focus({preventScroll:true});
}
function tvNavigateMachineList(current,key){
 if(app.modal!=='connections'||!['ArrowUp','ArrowDown'].includes(key))return false;
 const list=overlay.querySelector('.bird-list'),search=overlay.querySelector('[data-key="bird-search"]');
 if(!list||!search)return false;
 const rows=[...list.children].filter(row=>!row.hidden);
 const firstAction=row=>row?.querySelector('.bird-machine:not(:disabled),.bird-viewers:not(:disabled)');
 function focusInList(target){
  if(!target)return;
  target.focus({preventScroll:true});
  const item=target.getBoundingClientRect(),viewport=list.getBoundingClientRect();
  if(item.top<viewport.top)list.scrollTop+=item.top-viewport.top;
  else if(item.bottom>viewport.bottom)list.scrollTop+=item.bottom-viewport.bottom;
 }
 if(current===search&&key==='ArrowDown'){
  const top=list.getBoundingClientRect().top;
  focusInList(firstAction(rows.find(row=>row.getBoundingClientRect().bottom>top)||rows[0]));
  return true;
 }
 const row=current.closest('.bird-row'),index=rows.indexOf(row);
 if(index<0)return false;
 if(key==='ArrowUp'&&index===0){search.focus({preventScroll:true});return true;}
 focusInList(firstAction(rows[index+(key==='ArrowUp'?-1:1)]));
 return true;
}
function tvRenderCatalog(){
 if(tvCatalogDirty)tvObserve();
 if(!tvCatalogRows){
  overlay.innerHTML=shell('Open connection','<div id="tv-catalog-mount"></div>');const shade=overlay.querySelector('.shade');shade.id='tv-catalog-shade';shade.querySelector('.panel').classList.add('tv-catalog-panel');
  tvCatalogIcons=BirdEyeNative.icons(app.theme);
  tvCatalogRows=BirdEyeRows.mount(overlay.querySelector('#tv-catalog-mount'),{design:BirdEyeDesign,theme:app.theme,icons:tvCatalogIcons,showRecentActivity:false,
   onOpen:model=>send('connect',{id:model.id}),onViewers:model=>tvOpenInspector(model,'viewers'),onNotice:model=>tvOpenInspector(model,'notice'),onLocal:model=>tvOpenInspector(model,'local')});
  tvCatalogRows.update(tvModels);
  const first=overlay.querySelector('.bird-machine:not(:disabled)')||overlay.querySelector('[data-key="bird-search"]');first?.focus();
 }
 Object.assign(tvCatalogIcons,BirdEyeNative.icons(app.theme));tvCatalogRows.theme(app.theme,tvCatalogIcons);
 if(app.inventoryError)tvCatalogRows.error(app.inventoryError);else tvCatalogRows.update(tvModels);
 if(tvInspector)tvRenderInspector();
}
