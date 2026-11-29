(function(scope){
 'use strict';
 const NAME='machine-management',mutations=new Set(['management-approve','management-deny','management-user-add','management-user-remove']);
 const state={tab:'requests',machines:[],requests:[],users:[],card:null,target:'',filter:'',selectedUser:'',message:'',error:false,loaded:false,reads:new Map(),mutation:null,confirm:null};
 let poll=null,generation=0;
 const admin=()=>app.role==='Admin'&&!!app.user;
 const visible=()=>admin()&&app.screen===NAME;
 const uuid=()=>{if(crypto.randomUUID)return crypto.randomUUID();const b=crypto.getRandomValues(new Uint8Array(16));b[6]=(b[6]&15)|64;b[8]=(b[8]&63)|128;const h=[...b].map(x=>x.toString(16).padStart(2,'0')).join('');return h.slice(0,8)+'-'+h.slice(8,12)+'-'+h.slice(12,16)+'-'+h.slice(16,20)+'-'+h.slice(20);};
 const esc=value=>escapeText(value);
 const date=value=>{const d=new Date(value);return value&&Number.isFinite(d.getTime())?d.toLocaleString():'Not reported';};
 const busy=()=>!!state.mutation&&(state.mutation.pending||state.mutation.uncertain);
 function leave(next){if(next===NAME)return;clearInterval(poll);poll=null;for(const item of state.reads.values())clearTimeout(item.timer);state.reads.clear();state.confirm=null;root.inert=false;}
 function reset(){leave('login');generation++;if(state.mutation)clearTimeout(state.mutation.timer);Object.assign(state,{tab:'requests',machines:[],requests:[],users:[],card:null,target:'',filter:'',selectedUser:'',message:'',error:false,loaded:false,mutation:null,confirm:null});}
 function cancelReads(){for(const item of state.reads.values())clearTimeout(item.timer);state.reads.clear();}
 function open(id=''){if(!admin()){notice('Sign in with a Nest administrator account to manage machines.');return;}PhoneBirdEye.closeMenu();state.target=String(id||'');state.card=null;state.selectedUser='';if(id)state.tab='machines';screen(NAME);}
 function mountEntry(){
  const menu=document.getElementById('app-menu');let entry=menu?.querySelector('[data-action="machine-management"]');let launch=root.querySelector('.management-launch');
  if(!admin()){entry?.remove();launch?.remove();return;}
  if(menu&&!entry){entry=document.createElement('button');entry.type='button';entry.dataset.action=NAME;entry.textContent='Machine management';menu.insertBefore(entry,menu.querySelector('[data-action="app-sign-out"]'));}
  const header=root.querySelector('.parity > .portrait-head');if(header&&!launch){launch=document.createElement('div');launch.className='management-launch';const b=document.createElement('button');b.type='button';b.className='secondary';b.dataset.action=NAME;b.innerHTML=icon('settings-2')+'<span>Manage machines</span>';launch.append(b);header.after(launch);}
 }
 function requestRead(card=false,explicit=false){
  if(!visible()||state.mutation?.pending)return;const key=card?'card':'list',existing=state.reads.get(key);if(existing){if(!card||existing.target===state.target)return;clearTimeout(existing.timer);state.reads.delete(key);}
  const request=uuid(),action=card?'management-card':'management-read',target=card?state.target:'';if(card&&!target)return;
  const pending=state.mutation,exactTarget=pending&&(pending.kind==='management-user-add'||pending.kind==='management-user-remove'?!card||target===pending.target.id:!card);
  const item={request,action,target,generation,explicit,reconcile:explicit&&pending?.uncertain&&exactTarget?pending:null};state.reads.set(key,item);
  item.timer=setTimeout(()=>{if(state.reads.get(key)!==item)return;state.reads.delete(key);state.message='Could not refresh Nest. Check your connection and try Refresh.';state.error=true;paint();},12000);
  send(action,{request,...(target?{hostId:target}:{})});paint();
 }
 function refresh(explicit=false){requestRead(!!state.target,explicit);}
 function render(){if(!admin()){screen('birds-eye');return;}paint();requestRead(false);if(state.target)requestRead(true);clearInterval(poll);poll=setInterval(()=>{if(visible()&&!document.hidden&&!state.confirm&&!busy()&&!root.querySelector('.management-filter input:focus')&&!root.querySelector('.management-add select:focus'))refresh();},5000);}
 function paint(){
  if(!visible())return;const oldBody=root.querySelector('.management-body'),scroll=oldBody?.scrollTop||0,focused=document.activeElement,focusId=focused?.id,selection=focused?.selectionStart;
  const refreshing=state.reads.size>0;
  root.innerHTML='<section class="portrait machine-management"><header class="portrait-head row">'+button('arrow-left',state.target?'Back to machine list':"Bird’s Eye",'management-back')+'<h2 class="grow">'+(state.target?'Machine card':'Machine management')+'</h2>'+button('refresh-cw','Refresh management','management-refresh')+'</header><p class="management-message '+(state.error?'error':'')+'" role="status" aria-live="polite">'+esc(state.message||(refreshing?'Loading…':''))+'</p>'+(state.target?'':'<nav class="management-tabs" role="tablist" aria-label="Machine management views"><button type="button" role="tab" data-management-tab="requests" aria-selected="'+(state.tab==='requests')+'">Requests'+(state.loaded?' ('+state.requests.length+')':'')+'</button><button type="button" role="tab" data-management-tab="machines" aria-selected="'+(state.tab==='machines')+'">Machines'+(state.loaded?' ('+state.machines.length+')':'')+'</button></nav>')+'<div class="management-body" aria-busy="'+refreshing+'"></div></section>';
  root.querySelector('[data-action="management-back"]').onclick=back;
  root.querySelector('[data-action="management-refresh"]').onclick=()=>refresh(true);
  root.querySelector('[data-action="management-refresh"]').disabled=!!state.mutation?.pending;
  for(const tab of root.querySelectorAll('[data-management-tab]'))tab.onclick=()=>{state.tab=tab.dataset.managementTab;paint();};
  const body=root.querySelector('.management-body');if(state.target)paintCard(body);else if(state.tab==='requests')paintRequests(body);else paintMachines(body);
  body.scrollTop=scroll;
  if(focusId){const next=document.getElementById(focusId);if(next){next.focus({preventScroll:true});if(typeof selection==='number'&&next.setSelectionRange)next.setSelectionRange(selection,selection);}}
 }
 function empty(parent,text){const p=document.createElement('p');p.className='management-empty';p.textContent=text;parent.append(p);}
 function action(parent,label,callback,{danger=false,disabled=false}={}){const b=document.createElement('button');b.type='button';b.className='secondary'+(danger?' management-danger':'');b.textContent=label;b.disabled=disabled;b.onclick=callback;parent.append(b);return b;}
 function paintRequests(body){
  if(!state.loaded){empty(body,'Loading pending requests…');return;}
  if(!state.requests.length){empty(body,'No pending machine requests. New Host requests will appear here.');return;}
  for(const pending of state.requests){const card=document.createElement('article');card.className='card management-request';card.innerHTML='<h3>'+esc(pending.name)+'</h3><p class="small">'+esc(pending.kind||'Machine request')+'</p><p class="small">Expires '+esc(date(pending.expires))+'</p>';const actions=document.createElement('div');actions.className='management-actions';action(actions,'Approve',()=>confirm('management-approve',pending),{disabled:busy()});action(actions,'Deny',()=>confirm('management-deny',pending),{danger:true,disabled:busy()});card.append(actions);body.append(card);}
 }
 function paintMachines(body){
  const label=document.createElement('label');label.className='management-filter';label.textContent='Find a machine';const input=document.createElement('input');input.type='search';input.id='management-search';input.value=state.filter;input.placeholder='Machine name';input.autocomplete='off';input.oninput=()=>{state.filter=input.value;paint();};label.append(input);body.append(label);
  if(!state.loaded){empty(body,'Loading machines…');return;}
  const found=state.machines.filter(m=>String(m.name||'').toLowerCase().includes(state.filter.toLowerCase()));
  if(!found.length){empty(body,state.machines.length?'No machines match your search.':'No enrolled machines. Approve a new request to add one.');return;}
  for(const m of found){const card=document.createElement('button');card.type='button';card.className='card management-machine';card.innerHTML='<h3>'+esc(m.name)+'</h3><span class="management-status '+(m.online?'online':'')+'">'+esc(m.online?'Online':'Offline')+' · '+esc(m.kind||'Desktop')+'</span>'+(m.reviewRequired?'<p class="small">Review required</p>':'')+'<p class="small">View machine and user access →</p>';card.onclick=()=>{state.target=m.id;state.card=null;state.selectedUser='';paint();requestRead(true);};body.append(card);}
 }
 function paintCard(body){
  const m=state.card;if(!m||m.id!==state.target){empty(body,'Loading machine card…');return;}
  const card=document.createElement('section');card.className='card';card.innerHTML='<h3>'+esc(m.name)+'</h3><p class="management-status '+(m.online?'online':'')+'">'+esc(m.online?'Online':'Offline')+' · '+esc(m.kind||'Desktop')+'</p><div class="detail-grid"><span>Enrollment</span><span>'+esc(m.allowed?'Approved':'Not approved')+'</span><span>Host</span><span>'+esc(m.registered?'Checked in':'Waiting for check-in')+'</span><span>Last check-in</span><span>'+esc(date(m.lastCheckIn))+'</span><span>Host version</span><span>'+esc(m.hostVersion||'Not reported')+'</span></div><details><summary>Machine details</summary><p class="small management-machine-id">'+esc(m.id)+'</p><p class="small">Enrolled '+esc(date(m.enrolledAt))+'</p>'+(m.hostBuild?'<p class="small management-machine-id">Build '+esc(m.hostBuild)+'</p>':'')+'</details>';body.append(card);
  const access=document.createElement('section');access.className='card';access.innerHTML='<h3>User access</h3><p class="small">Nest administrators inherit access to all machines.</p>';
  const users=Array.isArray(m.users)?m.users:[];if(!users.length)empty(access,'No account access is listed.');
  for(const user of users){const row=document.createElement('div');row.className='management-user';const info=document.createElement('div'),name=document.createElement('strong'),detail=document.createElement('small');name.textContent=user.username;detail.textContent=user.inherited?'Admin · inherited access':user.accessKind==='legacy'?'Saved pairing · exported pairings remain usable':user.effective===false?'Direct access · disabled':'Direct access';info.append(name,detail);row.append(info);if(user.removable&&!user.inherited)action(row,'Remove',()=>confirm('management-user-remove',m,user.username),{danger:true,disabled:busy()});access.append(row);}
  const eligible=state.users.filter(u=>u.role!=='Admin'&&!(u.role==='Codex'&&m.notForCodex)&&!users.some(v=>String(v.username).toLowerCase()===String(u.username).toLowerCase()));
  const add=document.createElement('div');add.className='management-add';const label=document.createElement('label');label.htmlFor='management-add-user';label.textContent='Add existing Nest user';const select=document.createElement('select');select.id='management-add-user';const prompt=document.createElement('option');prompt.value='';prompt.textContent=eligible.length?'Choose a user':'No additional users available';select.append(prompt);
  for(const u of eligible){const option=document.createElement('option');option.value=u.username;option.textContent=u.username;select.append(option);}
  if(!eligible.some(u=>u.username===state.selectedUser))state.selectedUser='';select.value=state.selectedUser;select.disabled=busy()||!m.canGrant||!eligible.length;select.onchange=()=>{state.selectedUser=select.value;paint();};add.append(label,select);action(add,'Add user',()=>confirm('management-user-add',m,state.selectedUser),{disabled:busy()||!m.canGrant||!state.selectedUser});if(!m.canGrant){const note=document.createElement('p');note.className='small';note.textContent='This machine must be approved and checked in before users can be added.';add.append(note);}access.append(add);body.append(access);
 }
 function confirm(kind,target,username=''){
  if(!visible()||busy())return;
  const pending=kind==='management-approve'||kind==='management-deny',legacy=kind==='management-user-remove'&&target.users?.some(user=>user.username===username&&user.accessKind==='legacy');
  const title=kind==='management-approve'?'Approve machine request':kind==='management-deny'?'Deny machine request':kind==='management-user-add'?'Add user access':legacy?'Remove saved assignment':'Remove user access';
  const description=pending?target.name+' · '+(target.kind||'Machine request'):username+' → '+target.name;
  const explanation=kind==='management-user-remove'?(legacy?'This removes the saved Nest assignment. An already exported pairing remains usable until revoked at the Host.':'This removes the user’s direct access. Their connections to this machine may close.'):kind==='management-user-add'?'This grants the selected Nest user access to this machine.':kind==='management-approve'?'Approve this exact pending request in Nest?':'Deny this exact pending request in Nest?';
  state.confirm={kind,target:{...target},username,legacy,returnFocus:document.activeElement};root.inert=true;overlay.innerHTML='<div class="modal-shade"><section class="modal management-confirm" role="dialog" aria-modal="true" aria-label="'+esc(title)+'" data-management-dialog><h3>'+esc(title)+'</h3><p>'+esc(description)+'</p><p class="small">'+esc(explanation)+'</p><div class="management-actions"></div></section></div>';
  const actions=overlay.querySelector('.management-actions');action(actions,'Cancel',cancelConfirm);action(actions,kind==='management-approve'?'Approve':kind==='management-deny'?'Deny':kind==='management-user-add'?'Add user':legacy?'Remove assignment':'Remove access',submit,{danger:kind==='management-deny'||kind==='management-user-remove'});
  actions.querySelector('button').focus();
 }
 function cancelConfirm(){const focus=state.confirm?.returnFocus;state.confirm=null;root.inert=false;overlay.replaceChildren();if(focus?.isConnected)focus.focus({preventScroll:true});}
 function submit(){
  const intent=state.confirm;if(!visible()||!intent||busy())return;cancelConfirm();cancelReads();const request=uuid(),target=intent.target;
  const payload={request,expectedRevision:target.revision,...(intent.kind==='management-approve'||intent.kind==='management-deny'?{requestId:target.id}:{hostId:target.id,username:intent.username})};
  const item={...intent,request,pending:true,uncertain:false,generation};state.mutation=item;state.message='Saving change…';state.error=false;
  item.timer=setTimeout(()=>{if(state.mutation!==item)return;item.pending=false;item.uncertain=true;state.message=uncertainMessage(item);state.error=true;paint();},12000);
  send(intent.kind,payload);paint();
 }
 function adopt(data,card=false){
  if(Array.isArray(data.machines)){state.machines=data.machines;state.loaded=true;}
  if(Array.isArray(data.requests))state.requests=data.requests;
  if(Array.isArray(data.users))state.users=data.users;
  if(card&&data.card?.id===state.target)state.card=data.card;
 }
 function uncertainMessage(item){return 'The change for '+item.target.name+' is unconfirmed. '+(item.kind==='management-user-add'||item.kind==='management-user-remove'?'Open this machine’s card and Refresh its user access.':'Open Requests and Refresh the pending list.')+' Review the latest state before another change.';}
 function reconciles(item,key,data){if(!item.reconcile||state.mutation!==item.reconcile)return false;const userChange=item.reconcile.kind==='management-user-add'||item.reconcile.kind==='management-user-remove';return userChange?key==='card'?data.card?.id===item.reconcile.target.id:Array.isArray(data.machines)&&!data.machines.some(m=>m.id===item.reconcile.target.id):key==='list'&&Array.isArray(data.requests);}
 function receive(type,data){
  if(type!=='management-result'&&type!=='management-error')return false;
  if(!admin())return true;
  const mutation=state.mutation;
  if(mutation?.request===data.request&&mutation.kind===data.action&&mutation.generation===generation){
   clearTimeout(mutation.timer);mutation.pending=false;
   if(type==='management-error'){mutation.uncertain=!!data.uncertain;if(!mutation.uncertain)state.mutation=null;state.message=mutation.uncertain?uncertainMessage(mutation):data.message||'Could not save this change. Refresh the current state.';state.error=true;}
   else{cancelReads();state.mutation=null;adopt(data.data||{},true);state.message=mutation.kind==='management-approve'?'Request approved.':mutation.kind==='management-deny'?'Request denied.':mutation.kind==='management-user-add'?'User access added.':mutation.legacy?'Saved assignment removed. Existing exported pairings must be revoked at the Host.':'User access removed.';state.error=false;state.selectedUser='';}
   paint();return true;
  }
  for(const [key,item]of state.reads){if(item.request!==data.request||item.action!==data.action||item.generation!==generation)continue;clearTimeout(item.timer);state.reads.delete(key);if(!visible()||item.target&&item.target!==state.target)return true;
   if(type==='management-error'){state.message=data.message||'Could not refresh machine management.';state.error=true;}
   else{adopt(data.data||{},key==='card');if(reconciles(item,key,data.data||{})){clearTimeout(state.mutation.timer);state.mutation=null;state.message=key==='list'&&item.reconcile.kind.startsWith('management-user-')?'The machine is no longer available. The previous change remains unconfirmed.':'Latest state loaded. Review it before making another change.';state.error=false;}else if(item.explicit&&!state.mutation){state.message='';state.error=false;}else if(!state.error&&!state.mutation)state.message='';}
   paint();return true;
  }return true;
 }
 function back(){if(state.confirm){cancelConfirm();return;}if(state.target){state.target='';state.card=null;state.tab='machines';paint();requestRead(false);return;}screen('birds-eye');}
 const oldRender=PhoneBirdEye.render;PhoneBirdEye.render=function(...args){oldRender(...args);mountEntry();};
 const oldSettings=scope.settings;scope.settings=function(id){oldSettings(id);if(!admin())return;const area=root.querySelector('.settings');if(!area)return;const panel=document.createElement('section');panel.className='card';panel.id='management-machine-shortcut';const heading=document.createElement('h3');heading.textContent='Nest machine access';panel.append(heading);action(panel,'Manage user access',()=>open(id));area.append(panel);};
 const oldBack=scope.back;scope.back=function(){if(app.screen===NAME){back();return;}oldBack();};
 const oldReceive=scope.receive;scope.receive=function(type,data){if(['signedIn','signedOut','reauthRequired'].includes(type))reset();if(receive(type,data))return;oldReceive(type,data);if(type==='signedIn')mountEntry();};
 document.addEventListener('visibilitychange',()=>{if(!document.hidden&&visible()&&!busy())refresh();});
 scope.WatcherManagement={isScreen:name=>name===NAME,open,render,leave,reset,back};
})(window);
