(function(scope){
 'use strict';
 let target=null,serial=0,request='',about=null,message='',busy=false,installing=false;
 function close(){
  if(installing&&target)send('host-update-cancel',{id:target});
  target=null;request='';about=null;busy=false;installing=false;
 }
 function mount(id){target=id;request='';about=null;message='Check Nest for a signed host update.';busy=false;installing=false;render();}
 function showVersion(value){
  const grid=document.querySelector('#app .settings .detail-grid');if(!grid)return;
  const label=[...grid.children].find(node=>node.textContent==='Host version'),cell=label?.nextElementSibling;
  if(!cell)return;cell.replaceChildren();
  const version=typeof value==='string'&&value?value:'Not reported',plus=version.indexOf('+');
  const text=document.createElement('span');text.textContent=plus<0?version:version.slice(0,plus);cell.append(text);
  if(plus>=0){const details=document.createElement('details'),summary=document.createElement('summary'),build=document.createElement('code');details.className='host-build';summary.textContent='Build';build.textContent=version.slice(plus+1);details.append(summary,build);cell.append(details);}
 }
 function render(){
  const root=document.getElementById('host-update-settings');if(!root||root.dataset.id!==target)return;
  const focus=root.contains(document.activeElement)?document.activeElement.dataset.hostAction:null;
  root.replaceChildren();const rawState=about?.updates?.state;
  const state=typeof rawState==='number'?['notchecked','disabled','notpublished','current','available','checkfailed'][rawState]||'unknown':String(rawState||'').toLowerCase();
  const unknown=about!==null&&(!about.version||['unknown','not reported'].includes(String(about.version).toLowerCase())||!about.updates||state==='notchecked');
  const title=document.createElement('h3');title.textContent='Host updates';root.append(title);
  const label=document.createElement('p');label.setAttribute('role','status');
  label.textContent=message||(unknown?'Host version unknown. Treat this as an older host; you can attempt an upgrade from Nest.':state==='available'?'A newer signed host update is available.':state==='current'?'This host is up to date.':state==='notpublished'?'No signed host update is published on Nest.':state==='disabled'?'This host does not support signed updates.':'Could not check host updates.');root.append(label);
  if(typeof about?.version==='string')showVersion(about.version);
  function button(text,action,disabled=false){const node=document.createElement('button');node.className='secondary';node.type='button';node.dataset.hostAction=text;node.textContent=text;node.disabled=disabled;node.onclick=action;root.append(node);}
  function ask(install){if(busy)return;request='host-update-'+(++serial);busy=true;installing=install;message=install?'Connecting securely to request the host update…':'Checking host version and updates…';render();send(install?'host-update-install':'host-update-check',{id:target,request});}
  button('Check host update',()=>ask(false),busy);
  if((unknown||state==='available'&&about?.canRequestUpdate===true)&&!about?.queued){
   button(unknown?'Upgrade host':'Update host',()=>ask(true),busy);
   const hint=document.createElement('p');hint.className='small';hint.textContent='You can update from this screen. The current controller must approve any control handoff; viewers reconnect when the host restarts.';root.append(hint);
  }
  if(busy&&installing)button('Cancel update request',()=>{send('host-update-cancel',{id:target});request='';about=null;busy=installing=false;message='Update request cancelled. Check the host to confirm its current status.';render();});
  if(focus)[...root.querySelectorAll('button')].find(button=>button.dataset.hostAction===focus&&!button.disabled)?.focus({preventScroll:true});
 }
 function receive(data){if(data.id!==target||data.request!==request)return;busy=data.pending===true;installing=installing&&busy;about=data.about;message=data.message||'';if(about?.queued)message='Host update requested. Viewers reconnect after the service restarts.';render();}
 scope.HostUpdates={mount,receive,render,close};
 const oldSettings=scope.settings;
 scope.settings=function(id){close();oldSettings(id);const panel=document.createElement('section');panel.id='host-update-settings';panel.className='card';panel.dataset.id=id;document.querySelector('#app .settings').append(panel);mount(id);const raw=app.machines.find(machine=>machine.id===id)||{},s=app.sessions.get(id)||{};showVersion(s.status?.version||raw.hostVersion);};
 const oldScreen=scope.screen;
 scope.screen=function(name,...args){if(target&&name!=='settings')close();return oldScreen(name,...args);};
 const oldReceive=scope.receive;
 scope.receive=function(type,data){if(type==='host-update'){receive(data);return;}oldReceive(type,data);if(type==='state'&&data.id===target)render();};
})(window);
