const {chromium}=require(process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
const fs=require('fs'),path=require('path'),{pathToFileURL}=require('url'),assert=require('assert/strict');
const project=path.resolve(__dirname,'..');
(async()=>{const browser=await chromium.launch({channel:'msedge',headless:true});try{
 const page=await browser.newPage({viewport:{width:412,height:892}}),checks=[],errors=[];page.on('pageerror',e=>errors.push(e.message));
 await page.addInitScript(()=>{window.sent=[];window.fixtureNow=100000;Object.defineProperty(performance,'now',{value:()=>fixtureNow});window.BiRD={send:raw=>sent.push(JSON.parse(raw))};});
 await page.goto(pathToFileURL(path.join(project,'assets/app.html')).href);
 const actor={id:'agent',name:'Fixture Codex',clientKind:'codex',agentThread:'00000000-0000-4000-8000-000000000001',interactionPlatform:'android',version:'0.1.10'};
 const items=[{id:'workstation',name:'Example workstation',online:true,allowed:true,hostVersion:'1.0.27+fixture',hostBuild:'fixture',lastCheckIn:'2026-11-08T00:00:00Z',presenceRevision:1,presenceAgeMs:0,presence:{viewers:[{id:'human',name:'Fixture user',version:'1.0.26',verified:true,controlling:true},actor],controller:{id:'human',name:'Fixture user',verified:true},activity:{actor,connected:true,persistent:true,transferring:true}}},
  {id:'offline',name:'Offline fixture',online:false,hostVersion:'1.0.26+old',presenceRevision:2,presenceAgeMs:0,presence:{viewers:[actor],activity:{actor,connected:true,persistent:true}}},
  {id:'unknown',name:'Unreported fixture'}, {id:'missing',name:'Missing telemetry',online:true},
  {id:'empty',name:'Known empty',online:true,presenceRevision:3,presenceAgeMs:0,presence:{viewers:[],controller:null,activity:null}},
  {id:'cli',name:'CLI fixture',online:true,presenceRevision:4,presenceAgeMs:0,presence:{viewers:[],activity:{actor:{id:'cli-agent',name:'Fixture CLI',clientKind:'cli'},connected:true,persistent:false}}}];
 const row=id=>page.locator(`.bird-row[data-host="${id}"]`);
 const reset=async()=>page.evaluate(items=>{PhoneBirdEye.reset();app.machines=[];app.sessions.clear();fixtureNow=100000;receive('machines',{items});receive('signedIn',{username:'Fixture admin',role:'Admin'});sent=[];},items);
 const check=async(name,fn)=>{await fn();checks.push(name);console.log('PASS '+name);};await reset();
 await check('Canonical columns and actual compact online/offline/unknown host versions',async()=>{
  assert.equal(await row('workstation').locator('.bird-version').innerText(),'v1.0.27');assert.equal(await row('offline').locator('.bird-version').innerText(),'Last 1.0.26');assert.equal(await row('unknown').locator('.bird-version').innerText(),'Host version not reported');
  assert.deepEqual(await row('workstation').evaluate(el=>[...el.children].map(n=>n.className.replace(' online',''))),['bird-dot-cell bird-cell','bird-cell bird-machine','bird-cell bird-viewers','bird-cell bird-activity active','bird-cell bird-notice','bird-cell bird-local','bird-recent']);
  assert((await row('workstation').locator('.bird-machine').getAttribute('title')).includes('Host build: fixture'));
 });
 await check('Actual count and explicit empty differ from missing, offline and unknown viewer details',async()=>{
  assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'2');assert.equal(await row('empty').locator('.bird-viewers text').textContent(),'0');
  for(const id of ['offline','unknown','missing'])assert.equal(await row(id).locator('.bird-viewers text').textContent(),'—');assert.equal(await row('unknown').locator('.bird-dot-cell.unknown').count(),1);
 });
 await check('Official Codex/Android overlay, persistent glow, CLI mark and transfer line use shared semantics',async()=>{
  assert.equal(await row('workstation').locator('.bird-activity.active').count(),1);assert.equal(await row('workstation').locator('.bird-android-overlay').count(),1);assert(await row('workstation').locator('.bird-transfer').isVisible());
  assert.equal(await row('cli').locator('.bird-activity.active').count(),0);assert((await row('cli').locator('.bird-activity img').getAttribute('src')).endsWith('codex-dark.png'));assert.equal(await row('offline').locator('.bird-activity img').count(),0);
 });
 await check('Independent viewer inspector never connects, probes, controls or sends a desktop key',async()=>{
  await page.evaluate(()=>sent=[]);await row('workstation').locator('.bird-viewers').click();assert((await page.locator('.bird-details').innerText()).includes('Fixture user'));assert((await page.locator('.bird-details').innerText()).includes('v1.0.26'));await page.locator('#viewer-details-refresh').click();assert.deepEqual(await page.evaluate(()=>sent),[]);await page.locator('[data-action="dismiss"]').click();
  await row('missing').locator('.bird-viewers').click();const text=await page.locator('.bird-details').innerText();assert(text.includes('unavailable'));assert(!text.includes('No connected viewers'));await page.locator('[data-action="dismiss"]').click();
 });
 await check('Machine and existing activity callbacks preserve normal connect/chat only',async()=>{
  await page.evaluate(()=>sent=[]);await row('workstation').locator('.bird-machine').click();assert.deepEqual(await page.evaluate(()=>sent.map(x=>x.action)),['connect']);await page.evaluate(()=>sent=[]);await row('workstation').locator('.bird-activity').click();assert.deepEqual(await page.evaluate(()=>sent.map(x=>x.action)),['chat']);
 });
 await check('Viewer inspector refresh retains DOM, focus and scroll; closing returns to its originating Eye',async()=>{
  await reset();await page.evaluate(()=>receive('machines',{items:app.machines.map(m=>m.id==='workstation'?{...m,presenceRevision:12,presence:{viewers:Array.from({length:45},(_,i)=>({id:'viewer'+i,name:'Fixture viewer '+i,version:'0.1.10'}))}}:m)}));
  await row('workstation').locator('.bird-viewers').click();
  await page.evaluate(()=>{window.inspector=document.querySelector('.bird-details');window.refreshControl=document.getElementById('viewer-details-refresh');refreshControl.focus({preventScroll:true});inspector.scrollTop=180;});
  await page.evaluate(()=>receive('machines',{items:app.machines.map(m=>m.id==='workstation'?{...m,presenceRevision:13,presenceAgeMs:0}:m)}));
  assert(await page.evaluate(()=>inspector===document.querySelector('.bird-details')&&refreshControl===document.getElementById('viewer-details-refresh')));assert.equal(await page.evaluate(()=>document.activeElement.id),'viewer-details-refresh');assert.equal(await page.locator('.bird-details').evaluate(e=>e.scrollTop),180);
  await page.locator('[data-action="dismiss"]').click();assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-viewers-workstation');await reset();
 });
 await check('Notice and local-route details are local until an explicit route choice',async()=>{
  await page.evaluate(()=>sent=[]);assert(await row('workstation').locator('.bird-notice').isDisabled());assert(await row('workstation').locator('.bird-local').isDisabled());await row('workstation').locator('.bird-viewers').click();await page.locator('#viewer-machine-details').click();assert((await page.locator('.bird-details').textContent()).includes('fixture'));await page.locator('[data-action="dismiss"]').click();await row('workstation').locator('.bird-viewers').click();await page.locator('#viewer-route-details').click();assert((await page.locator('.bird-details').innerText()).includes('not been verified'));assert.deepEqual(await page.evaluate(()=>sent),[]);await page.locator('[data-route="direct"]').click();assert.deepEqual(await page.evaluate(()=>sent.map(x=>x.action)),['route']);await page.locator('[data-action="dismiss"]').click();
 });
 await check('Machine and route dialogs align long metadata at narrow widths without changing the connection',async()=>{
  await reset();const hash='fbdc9e01c8d1c64b934e0fcd31bf33d0e44b548a';
  await page.evaluate(hash=>{receive('machines',{items:app.machines.map(m=>m.id==='workstation'?{...m,name:'A long workstation name that must wrap within the dialog',hostVersion:'1.0.28+'+hash,hostBuild:'1.0.28+'+hash,lastCheckIn:'2026-11-09T12:43:55.4592129+00:00'}:m)});sent=[];},hash);
  for(const route of [false,true]){
   await row('workstation').locator('.bird-viewers').click();await page.locator(route?'#viewer-route-details':'#viewer-machine-details').click();
   const modal=page.locator('.bird-details');assert.equal(await modal.locator('.detail-grid>span').nth(3).innerText(),'1.0.28');
   assert.equal(await modal.locator('.host-build code').textContent(),hash);assert.equal(await modal.locator('time').getAttribute('datetime'),'2026-11-09T12:43:55.459Z');
   assert(!(await modal.locator('time').innerText()).includes('T12:43:55'));await modal.locator('.host-build summary').click();
   for(const [width,height] of [[320,568],[375,667],[412,892],[591,1280],[768,360]]){
    await page.setViewportSize({width,height});
    const layout=await modal.evaluate(el=>{const rect=el.getBoundingClientRect(),bounds=[...el.querySelectorAll('button,.detail-grid,code,time')].map(n=>n.getBoundingClientRect()),columns=[...el.querySelectorAll('.detail-grid>span:nth-child(even)')].map(n=>Math.round(n.getBoundingClientRect().left));return {fits:el.scrollWidth<=el.clientWidth+1,contained:bounds.every(r=>r.left>=rect.left&&r.right<=rect.right+1),aligned:new Set(columns).size===1,width:rect.width,height:rect.height};});
    assert(layout.fits&&layout.contained&&layout.aligned,JSON.stringify({route,width,height,layout}));assert(layout.width<=width&&layout.height<=height);
   }
   await page.setViewportSize({width:412,height:892});await page.screenshot({path:path.join(project,'test-results',route?'route-details-layout.png':'machine-details-layout.png')});
   await modal.locator('[data-action="dismiss"]').click();
  }
  assert.deepEqual(await page.evaluate(()=>sent),[]);await reset();
 });
 await check('LAN appears only with explicit proof, never from a selected route',async()=>{
  assert.equal(await row('workstation').locator('.bird-local').innerText(),'');await page.evaluate(()=>receive('machines',{items:app.machines.map(m=>m.id==='workstation'?{...m,local:{verified:true,description:'Verified fixture subnet'}}:m)}));assert.equal(await row('workstation').locator('.bird-local').innerText(),'LAN');await reset();
 });
 await check('Cached catalog and video state cannot renew the same native presence revision',async()=>{
  await page.evaluate(()=>{fixtureNow+=21001;receive('machines',{items:app.machines});receive('state',{id:'workstation',connected:true,format:{frameId:100},status:{presence:{viewers:[],activity:{connected:true}}}});});assert.equal(await row('workstation').locator('.bird-activity.active').count(),0);assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'—');assert.equal(await row('workstation').locator('.bird-transfer').isVisible(),false);
 });
 await check('A real receipt restores participants; wire-derived availability disappears on disconnect',async()=>{
  await page.evaluate(actor=>receive('state',{id:'workstation',online:true,connected:true,hostVersion:'1.0.27+fixture',presenceRevision:10,presenceAgeMs:0,presence:{viewers:[actor],activity:{actor,connected:true,persistent:true}}}),actor);assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'1');assert.equal(await row('workstation').locator('.bird-activity.active').count(),1);
  await page.evaluate(()=>receive('state',{id:'workstation',online:null,connected:false,problem:'fixture disconnected'}));assert.equal(await row('workstation').locator('.bird-dot-cell.unknown').count(),1);assert.equal(await row('workstation').locator('.bird-activity.active').count(),0);assert.equal(await row('workstation').locator('.bird-notice').getAttribute('data-kind'),'reconnecting');
 });
 await check('Refresh failure retains rows but cannot keep expired badges or fabricate offline',async()=>{
  await reset();await page.evaluate(()=>{fixtureNow+=21001;receive('inventoryError',{});});assert.equal(await page.locator('.bird-row').count(),items.length);assert.equal(await row('workstation').locator('.bird-dot-cell.online').count(),1);assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'—');
 });
 await check('Omitted catalog telemetry falls back to an earlier wire receipt without refreshing its age',async()=>{
  await reset();await page.evaluate(()=>receive('state',{id:'workstation',online:true,connected:true,presenceRevision:'wire:10',presenceAgeMs:0,presence:{viewers:[{id:'wire',name:'Fixture wire viewer'}]}}));assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'1');
  await page.evaluate(()=>{fixtureNow+=100;receive('machines',{items:app.machines.map(m=>m.id==='workstation'?{...m,presenceRevision:'catalog:11',presenceAgeMs:0,presence:{viewers:[{},{}]}}:m)});});assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'2');
  await page.evaluate(()=>{fixtureNow+=100;receive('machines',{items:app.machines.map(m=>m.id==='workstation'?{...m,presenceRevision:'wire:10',presenceAgeMs:200,presence:{viewers:[{id:'wire',name:'Fixture wire viewer'}]}}:m)});});assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'1');
  await page.evaluate(()=>{fixtureNow+=21000;receive('machines',{items:app.machines.map(m=>m.id==='workstation'?{...m,presenceAgeMs:0}:m)});});assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'—');await reset();
 });
 await check('Search, focus, scroll and pressed target survive normal inventory updates',async()=>{
  await reset();await page.evaluate(()=>{receive('machines',{items:[...app.machines,...Array.from({length:30},(_,i)=>({id:'extra'+i,name:'Extra '+i}))]});document.querySelector('.bird-list').scrollTop=150;document.querySelector('[data-key="bird-search"]').focus();});const scroll=await page.locator('.bird-list').evaluate(e=>e.scrollTop);await page.evaluate(()=>receive('machines',{items:app.machines}));assert.equal(await page.locator('.bird-list').evaluate(e=>e.scrollTop),scroll);assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-search');
  await page.locator('.bird-list').evaluate(e=>e.scrollTop=0);await row('workstation').locator('.bird-viewers').dispatchEvent('pointerdown',{pointerId:20});await page.evaluate(()=>{window.pressedTarget=document.querySelector('[data-key="bird-viewers-workstation"]');receive('machines',{items:app.machines});});assert(await page.evaluate(()=>document.querySelector('[data-key="bird-viewers-workstation"]')===pressedTarget));await row('workstation').locator('.bird-viewers').dispatchEvent('pointerup',{pointerId:20});await page.waitForTimeout(20);await page.locator('[data-key="bird-search"]').fill('CLI');assert.equal(await page.locator('.bird-row:visible').count(),1);
 });
 await check('Connections mounts the same canonical rows and independent inspector',async()=>{
  await reset();await page.evaluate(()=>screen('connections'));assert.equal(await page.locator('.bird-eye').count(),1);assert.equal(await page.locator('.bird-row').count(),items.length);await page.evaluate(()=>sent=[]);await row('workstation').locator('.bird-viewers').click();assert.deepEqual(await page.evaluate(()=>sent),[]);await page.locator('[data-action="dismiss"]').click();
 });
 await check('Narrow portrait/landscape keep 44px selectable targets, no nested buttons and list below header',async()=>{
  for(const [width,height] of [[338,734],[412,892],[568,320],[734,338]]){await page.setViewportSize({width,height});await reset();for(const selector of ['.bird-machine','.bird-viewers','.bird-activity','.bird-notice','.bird-local']){const b=await row('workstation').locator(selector).boundingBox();assert(b.width>=44&&b.height>=44&&b.x>=0&&b.x+b.width<=width);}assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth),width);assert.equal(await page.locator('.bird-row button button').count(),0);const list=await page.locator('.bird-list').boundingBox(),head=await page.locator('.portrait-head').boundingBox();assert(list.y>=head.y+head.height);}
 });
 await check('In-place theme selects matching official badges while preserving rows, search and focus',async()=>{
  await page.locator('[data-key="bird-search"]').fill('Example');await page.locator('[data-key="bird-search"]').focus();
  await page.evaluate(()=>{window.themeRow=document.querySelector('.bird-row[data-host="workstation"]');app.theme='light';machines();});
  assert.equal(await row('workstation').locator('.bird-activity img').first().getAttribute('src'),'codex-light.png');assert.equal(await row('workstation').locator('.bird-viewers text').textContent(),'2');
  assert(await page.evaluate(()=>themeRow===document.querySelector('.bird-row[data-host="workstation"]')));assert.equal(await page.locator('[data-key="bird-search"]').inputValue(),'Example');assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-search');assert.equal(await page.locator('.bird-row:visible').count(),1);
  await page.evaluate(()=>{app.theme='dark';machines();});assert.equal(await row('workstation').locator('.bird-activity img').first().getAttribute('src'),'codex-dark.png');assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-search');
 });
 fs.mkdirSync(path.join(project,'test-results'),{recursive:true});
 await page.setViewportSize({width:338,height:734});
 for(const theme of ['dark','light']){await page.evaluate(theme=>app.theme=theme,theme);await reset();await page.screenshot({path:path.join(project,'test-results','phone-birdseye-'+theme+'-narrow.png')});}
 await check('Sign-out resets observations and accepted manual keyboard remains accessible',async()=>{
  await page.evaluate(()=>receive('signedOut',{}));assert.equal(await page.locator('.bird-eye').count(),0);await reset();await page.evaluate(()=>{receive('opened',{id:'workstation',name:'Example workstation',screen:'desktop'});receive('state',{id:'workstation',connected:true,typingSupported:true,manualSupported:true});receive('manual-preview',{id:'workstation',supported:true,height:64,zoom:1});keyboard();});assert.equal(await page.locator('[data-preview-pan]:visible').count(),1);assert((await page.locator('.key').count())>80);
 });
 await check('A pending different-machine selection cannot change the explicit machine ID on ordinary keyboard input',async()=>{
  await page.evaluate(()=>{session().control=true;send('connect',{id:'cli'});sent=[];});await page.locator('[data-key="a"]').click();
  assert.deepEqual(await page.evaluate(()=>sent),[{action:'text',id:'workstation',text:'a'}]);assert.equal(await page.evaluate(()=>app.active),'workstation');
 });
 await check('Queued opened A cannot replace or acknowledge over a newer pending B request',async()=>{
  await reset();await page.evaluate(()=>{send('connect',{id:'workstation'});window.queuedOpenA={id:'workstation',name:'Example workstation',screen:'desktop',selectionGeneration:100,uiToken:sent.at(-1).uiToken};send('connect',{id:'cli'});window.queuedOpenB={id:'cli',name:'CLI fixture',screen:'desktop',selectionGeneration:101,uiToken:sent.at(-1).uiToken};sent=[];receive('opened',queuedOpenA);});
  assert.equal(await page.evaluate(()=>app.screen),'birds-eye');assert.deepEqual(await page.evaluate(()=>sent),[]);
  await page.evaluate(()=>receive('opened',queuedOpenB));assert.equal(await page.evaluate(()=>app.active),'cli');assert.equal(await page.evaluate(()=>app.screen),'desktop');const ack=await page.evaluate(()=>sent.at(-1));assert.equal(ack.action,'screen');assert.equal(ack.id,'cli');assert.equal(ack.openedGeneration,101);assert.equal(ack.uiToken,await page.evaluate(()=>queuedOpenB.uiToken));
  await page.evaluate(()=>{sent=[];receive('opened',queuedOpenA);});assert.equal(await page.evaluate(()=>app.active),'cli');assert.deepEqual(await page.evaluate(()=>sent),[]);
 });
 await check('Explicit navigation invalidates queued opened and emits navigation rather than an automatic acknowledgement',async()=>{
  await reset();await page.evaluate(()=>{send('connect',{id:'workstation'});window.openBeforeNavigation={id:'workstation',name:'Example workstation',screen:'desktop',selectionGeneration:102,uiToken:sent.at(-1).uiToken};screen('connections');sent=[];receive('opened',openBeforeNavigation);});
  assert.equal(await page.evaluate(()=>app.screen),'connections');assert.deepEqual(await page.evaluate(()=>sent),[]);assert.equal(await page.evaluate(()=>app.pendingOpen),null);
 });
 await check('Phone preserves Nest recent order and independent expanded ten-trigger details across inventory refresh',async()=>{
  await reset();await page.evaluate(items=>{const ordered=[items[1],items[0],...items.slice(2)].map(item=>({...item}));ordered[0].recentActivityAt='2026-11-09T10:30:00Z';ordered[0].recentTriggers=[{kind:'codex-connected',at:'2026-11-09T10:30:00Z'},{kind:'viewer-joined',at:'2026-11-09T10:20:00Z'},...Array.from({length:10},()=>({kind:'host-online',at:'2026-11-09T10:10:00Z'}))];receive('machines',{items:ordered});sent=[];},items);
  const first=await page.locator('.bird-row').first().getAttribute('data-host'),recent=page.locator('.bird-row').first().locator('.bird-recent');await recent.locator('summary').click();assert(await recent.evaluate(e=>e.open));assert.equal(await recent.locator('li').count(),10);assert.deepEqual(await page.evaluate(()=>sent),[]);
  await recent.locator('summary').focus();await page.evaluate(()=>{window.historyTarget=document.activeElement;receive('machines',{items:app.machines});});assert.equal(await page.locator('.bird-row').first().getAttribute('data-host'),first);assert(await recent.evaluate(e=>e.open));assert(await page.evaluate(()=>document.activeElement===historyTarget));
 });
 await check('180/390/1710px embedded panes preserve names, every indicator and their own responsive geometry',async()=>{
  for(const width of [180,390,1710]){
   await page.setViewportSize({width:Math.max(412,width+80),height:900});
   await page.locator('.bird-eye').evaluate((root,width)=>{Object.assign(root.style,{position:'fixed',left:'0',top:'0',width:width+'px',height:'850px',maxWidth:'none',zIndex:'999'});},width);
   const host=page.locator('.bird-row').first(),name=await host.locator('.bird-name').boundingBox(),machine=await host.locator('.bird-machine').boundingBox(),bounds=await host.boundingBox();
   assert(name.width>=80);if(width<620)assert(machine.width>=bounds.width-36);
   for(const selector of ['.bird-viewers','.bird-activity','.bird-notice','.bird-local']){
    const icon=await host.locator(selector).boundingBox();assert(icon.width>=44&&icon.height>=44);assert(icon.x>=bounds.x&&icon.x+icon.width<=bounds.x+bounds.width+1);if(width<620)assert(icon.y>=machine.y+machine.height);
   }
   assert.equal(await page.locator('.bird-list').evaluate(list=>list.scrollWidth>list.clientWidth),false);
  }
 });
 await check('Global activity expansion is replaced by the two accessible workspace shortcuts',async()=>{await reset();assert.equal(await page.locator('.workspace-shortcuts button').count(),2);assert.equal(await page.locator('.workspace-shortcuts button[aria-label=BirdBox]').count(),1);assert.equal(await page.locator('.workspace-shortcuts button[aria-label="Codex Activity" ]').count(),1);assert.equal(await page.locator('.bird-codex-header').count(),0);});
 assert.deepEqual(errors,[]);fs.writeFileSync(path.join(project,'test-results/birdseye-parity.json'),JSON.stringify({mode:'Headless real phone HTML, stub native bridge and monotonic fixture clock',checks,errors,deviceContacted:false},null,2));
}finally{await browser.close();}})().catch(error=>{console.error(error.message);process.exitCode=1;});
