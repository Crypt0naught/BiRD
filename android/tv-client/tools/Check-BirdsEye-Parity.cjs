const {chromium}=require(process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
const fs=require('fs'),path=require('path'),assert=require('assert/strict'),{pathToFileURL}=require('url');
const project=path.resolve(__dirname,'..'),proof=path.join(project,'test-results/birdseye-parity');fs.mkdirSync(proof,{recursive:true});
(async()=>{const browser=await chromium.launch({channel:'msedge',headless:true});try{
 const page=await browser.newPage({viewport:{width:1280,height:720}}),checks=[],errors=[];
 page.on('pageerror',error=>errors.push(error.message));await page.clock.install({time:new Date('2026-11-08T12:00:00Z')});await page.clock.pauseAt(new Date('2026-11-08T12:00:01Z'));
 await page.addInitScript(()=>{window.sent=[];window.BiRD={send:raw=>{const message=JSON.parse(raw);if(message.action!=='editing')sent.push(message);}};});
 await page.goto(pathToFileURL(path.join(project,'assets/app.html')).href);
 const actor={id:'agent',name:'Codex fixture',clientKind:'codex',agentThread:'synthetic-thread',interactionPlatform:'android',verified:true,controlling:true};
 const items=[{id:'a',name:'Studio workstation',online:true,hostVersion:'1.0.27+fixture',hostBuild:'fixture-build',lastCheckIn:'2026-11-08T11:59:00Z',presenceRevision:1,presenceAgeMs:0,presence:{viewers:[{id:'human',name:'Phone viewer',interactionPlatform:'android'},actor],controller:actor,activity:{actor,connected:true,persistent:true}}},
 {id:'b',name:'Office PC',online:true,hostVersion:'1.0.26',presenceRevision:2,presenceAgeMs:0,presence:{viewers:[],controller:null}},
 {id:'c',name:'Workshop',online:false},{id:'d',name:'Unreported laptop',online:null},
 {id:'e',name:'Build machine',online:true,hostVersion:'1.0.27',presenceRevision:3,presenceAgeMs:0,presence:{activity:{actor:{clientKind:'cli',name:'CLI fixture'},connected:true}}}];
 async function check(name,run){await run();checks.push(name);console.log('PASS '+name);}
 await page.evaluate(items=>{receive('machines',{items});receive('signedIn',{username:'Public fixture',role:'User'});},items);
 await page.locator('[data-action=plus]').click();
 await check('Actual HTML mounts shared six-column rows without nested buttons or fabricated telemetry',async()=>{
  assert.equal(await page.locator('.bird-row').count(),5);assert.equal(await page.locator('button button').count(),0);
  assert.equal(await page.locator('[data-key=bird-viewers-a] svg text').textContent(),'2');assert.equal(await page.locator('[data-key=bird-viewers-b] svg text').textContent(),'0');
  assert.equal(await page.locator('[data-key=bird-viewers-e] svg text').textContent(),'—');assert.equal(await page.locator('.bird-row[data-host=d] .bird-dot-cell').getAttribute('aria-label'),'Host status not reported');
  assert((await page.locator('.bird-row[data-host=a] .bird-version').textContent()).includes('1.0.27'));
 });
 await check('Every catalog remote target is at least 52 pixels and empty status/LAN are not focus stops',async()=>{
  for(const e of await page.locator('#overlay button:not(:disabled),#overlay input').all()){const box=await e.boundingBox();assert(box.width>=52&&box.height>=52,JSON.stringify(box));}
  assert.equal(await page.locator('.bird-local:not(:disabled),.bird-notice:not(:disabled)').count(),0);
  await page.locator('[data-key=bird-machine-a]').focus();await page.keyboard.press('ArrowRight');assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-viewers-a');
 });
 await check('Row Eye inspects that machine without connecting, controlling or using active desktop',async()=>{
  await page.evaluate(()=>{app.active='b';sent=[];});await page.locator('[data-key=bird-viewers-a]').click();
  assert.equal(await page.locator('#tv-catalog-inspector [role=dialog]').getAttribute('aria-label'),'Studio workstation');
  assert((await page.locator('#tv-catalog-inspector').innerText()).includes('2 connected viewers'));
  assert((await page.locator('#tv-catalog-inspector').innerText()).includes('Phone viewer'));
  assert((await page.locator('#tv-catalog-inspector').innerText()).includes('fixture-build'));
  assert.deepEqual(await page.evaluate(()=>sent),[]);assert(await page.locator('#tv-catalog-shade').evaluate(e=>e.inert));
  await page.keyboard.press('Escape');assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-viewers-a');
 });
 await check('Known zero and missing viewers remain distinct in row-specific inspector',async()=>{
  await page.locator('[data-key=bird-viewers-b]').click();assert((await page.locator('#tv-catalog-inspector').innerText()).includes('0 connected viewers'));await page.keyboard.press('Escape');
  await page.locator('[data-key=bird-viewers-e]').click();assert((await page.locator('#tv-catalog-inspector').innerText()).includes('Viewer details unavailable'));await page.locator('[data-action=catalog-back]').click();
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-viewers-e');
 });
 await check('Cached refresh preserves shared row, filter, scroll and Eye focus',async()=>{
  await page.locator('[data-key=bird-search]').fill('Office');await page.locator('[data-key=bird-viewers-b]').focus();
  await page.evaluate(()=>{window.retainedRow=document.querySelector('.bird-row[data-host=b]');document.querySelector('.bird-list').scrollTop=2;receive('machines',{items:app.machines});});
  assert(await page.evaluate(()=>retainedRow===document.querySelector('.bird-row[data-host=b]')));assert.equal(await page.locator('[data-key=bird-search]').inputValue(),'Office');
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-viewers-b');await page.locator('[data-key=bird-search]').fill('');
 });
 await check('Inspector shows actual or unknown viewer version and retains focused scroll across refresh',async()=>{
  await page.evaluate(()=>receive('state',{id:'a',presenceRevision:10,presenceAgeMs:0,presence:{viewers:Array.from({length:24},(_,i)=>({id:'v'+i,name:'Public viewer '+i,...(i===0?{version:'0.1.10'}:{})}))}}));
  await page.locator('[data-key=bird-viewers-a]').click();
  assert((await page.locator('[data-key=catalog-viewer-v0]').innerText()).includes('Viewer version: 0.1.10'));
  assert((await page.locator('[data-key=catalog-viewer-v1]').innerText()).includes('Viewer version: Not reported'));
  await page.locator('[data-key=catalog-viewer-v12]').focus();
  const scroll=await page.locator('#tv-catalog-inspector .panel-body').evaluate(e=>e.scrollTop);assert(scroll>0);
  await page.evaluate(()=>{receive('machines',{items:app.machines});receive('state',{id:'a',connected:true,lastFrame:Date.now()});});
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'catalog-viewer-v12');
  assert.equal(await page.locator('#tv-catalog-inspector .panel-body').evaluate(e=>e.scrollTop),scroll);
  await page.keyboard.press('Escape');assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-viewers-a');
  await page.evaluate(item=>receive('state',{...item,presenceRevision:11,presenceAgeMs:0}),items[0]);
 });
 await check('Theme-specific official activity assets render and public synthetic screenshots are saved',async()=>{
  for(const theme of ['dark','light']){await page.evaluate(theme=>{receive('settings',{theme,version:'0.1.3'});renderModal();},theme);
   const icons=await page.locator('.bird-row[data-host=a] .bird-activity img').evaluateAll(es=>es.map(e=>e.getAttribute('src')));assert(icons.includes('codex-'+theme+'.png'));assert(icons.includes('android-badge-overlay.svg'));
   await page.locator('[data-key=bird-viewers-a]').focus();await page.screenshot({path:path.join(proof,'tv-birdseye-'+theme+'-1280x720.png')});
  }
 });
 await check('Tagged wire fallback after newer catalog telemetry preserves the original receipt age',async()=>{
  await page.evaluate(item=>receive('machines',{items:app.machines.map(m=>m.id==='a'?{...item,presenceRevision:'wire:10',presenceAgeMs:1000}:m)}),items[0]);
  const receivedAt=await page.evaluate(()=>tvModels.find(m=>m.id==='a').presence.receivedAt);
  await page.evaluate(()=>receive('machines',{items:app.machines.map(m=>m.id==='a'?{...m,presence:{viewers:[]},presenceRevision:'catalog:11',presenceAgeMs:0}:m)}));
  assert.equal(await page.locator('[data-key=bird-viewers-a] svg text').textContent(),'0');await page.clock.runFor(500);
  await page.evaluate(item=>receive('machines',{items:app.machines.map(m=>m.id==='a'?{...item,presenceRevision:'wire:10',presenceAgeMs:1500}:m)}),items[0]);
  assert.equal(await page.locator('[data-key=bird-viewers-a] svg text').textContent(),'2');
  assert.equal(await page.evaluate(()=>tvModels.find(m=>m.id==='a').presence.receivedAt),receivedAt);
 });
 await check('Cached/video publications and wall-clock check-in cannot refresh stale presence',async()=>{
  await page.clock.runFor(21001);await page.evaluate(()=>{receive('state',{id:'a',connected:true,lastFrame:Date.now(),fps:15});receive('machines',{items:app.machines.map(x=>({...x,lastCheckIn:'2099-01-01T00:00:00Z'}))});});
  assert.equal(await page.locator('[data-key=bird-viewers-a] svg text').textContent(),'—');await page.locator('[data-key=bird-viewers-a]').click();assert((await page.locator('#tv-catalog-inspector').innerText()).includes('Viewer details unavailable'));await page.keyboard.press('Escape');
 });
 await check('New actual observation restores presence; wire failure unknown cannot retain active green activity',async()=>{
  await page.evaluate(item=>receive('state',{...item,presenceRevision:12,presenceAgeMs:0}),items[0]);assert.equal(await page.locator('[data-key=bird-viewers-a] svg text').textContent(),'2');
  await page.evaluate(()=>receive('state',{id:'a',connected:false,online:null,presenceRevision:12,presenceAgeMs:100}));assert.equal(await page.locator('[data-key=bird-viewers-a] svg text').textContent(),'—');
 });
 await check('Healthy Direct session keeps wire viewers/version/badge while the catalog remains explicitly offline',async()=>{
  await page.evaluate(item=>{
   receive('machines',{items:app.machines.map(m=>m.id==='a'?{...m,online:false}:m)});
   receive('opened',{id:'a',name:item.name});receive('state',{id:'a',connected:true,route:'direct',online:false,wirePresence:{...item.presence,viewers:item.presence.viewers.map(v=>({...v,version:'0.1.10'}))},wirePresenceRevision:'wire:100',wirePresenceAgeMs:0});
  },items[0]);
  assert.equal(await page.locator('.tab .badge.active').count(),1);await page.locator('[data-action=viewers]').click();
  assert((await page.locator('#overlay .panel').innerText()).includes('Phone viewer'));assert((await page.locator('#overlay .panel').innerText()).includes('Viewer version: 0.1.10'));await page.keyboard.press('Escape');
  await page.locator('[data-action=plus]').click();assert.equal(await page.locator('.bird-row[data-host=a] .bird-dot-cell').getAttribute('aria-label'),'Host offline');
  assert.equal(await page.locator('[data-key=bird-viewers-a] svg text').textContent(),'—');await page.keyboard.press('Escape');
 });
 await check('Catalog removal and profile-only reappearance cannot restore an old session wire preview',async()=>{
  await page.evaluate(()=>{const remaining=app.machines.filter(m=>m.id!=='a');receive('machines',{items:remaining});receive('machines',{items:[{id:'a',name:'Studio workstation',online:null},...remaining]});});
  assert.equal(await page.evaluate(()=>tvPresence('a')),null);assert.equal(await page.locator('.badge.active').count(),0);
  await page.evaluate(item=>receive('state',{id:'a',connected:true,wirePresence:item.presence,wirePresenceRevision:'wire:101',wirePresenceAgeMs:0}),items[0]);
  assert(await page.evaluate(()=>!!tvPresence('a')));
 });
 await check('Wire-only stage receipts expire across cached updates, preserve other sessions and clear on disconnect',async()=>{
  await page.evaluate(item=>{receive('opened',{id:'b',name:item.name});receive('state',{id:'b',connected:true,wirePresence:item.presence,wirePresenceRevision:'wire:200',wirePresenceAgeMs:0});receive('opened',{id:'a',name:'Studio workstation'});receive('state',{id:'a',connected:true,lastFrame:Date.now()});},items[0]);
  assert(await page.evaluate(()=>!!tvPresence('b')));await page.clock.runFor(21001);
  await page.evaluate(()=>{receive('state',{id:'a',connected:true,lastFrame:Date.now()});controlsActivity();});await page.locator('[data-action=viewers]').click();
  assert((await page.locator('#overlay .panel').innerText()).includes('Viewer information is unavailable'));assert.equal(await page.locator('.badge.active').count(),0);
  await page.evaluate(item=>receive('state',{id:'a',connected:true,wirePresence:item.presence,wirePresenceRevision:'wire:102',wirePresenceAgeMs:0}),items[0]);
  assert((await page.locator('#overlay .panel').innerText()).includes('Phone viewer'));
  await page.evaluate(()=>receive('state',{id:'a',connected:false,wirePresence:null,wirePresenceRevision:null,wirePresenceAgeMs:null}));
  assert((await page.locator('#overlay .panel').innerText()).includes('Viewer information is unavailable'));assert.equal(await page.evaluate(()=>tvPresence('a')),null);
  await page.keyboard.press('Escape');await page.locator('[data-action=plus]').click();
 });
 await check('Delayed opened delivery cannot override a later connect request or its accepted foreground',async()=>{
  await page.evaluate(()=>{app.tabs=[];app.active='';render();});
  const before=await page.evaluate(()=>sent.filter(m=>m.action==='connect').length);
  await page.locator('[data-key=bird-machine-a]').click();const requestA=await page.evaluate(()=>sent.at(-1));
  await page.locator('[data-key=bird-machine-b]').click();const requestB=await page.evaluate(()=>sent.at(-1));
  assert.notEqual(requestA.requestId,requestB.requestId);
  await page.evaluate(message=>receive('opened',{...message,name:'Studio workstation'}),requestA);
  assert.equal(await page.evaluate(()=>app.pendingConnection.requestId),requestB.requestId);assert.equal(await page.evaluate(()=>app.modal),'connections');
  await page.evaluate(message=>receive('opened',{...message,name:'Office PC',tabs:['a','b']}),requestB);assert.equal(await page.evaluate(()=>app.active),'b');assert.equal(await page.evaluate(()=>app.modal),null);
  await page.evaluate(message=>receive('opened',{...message,name:'Studio workstation'}),requestA);assert.equal(await page.evaluate(()=>app.active),'b');
  await page.evaluate(()=>receive('layout',{count:4}));assert.deepEqual(await page.evaluate(()=>visibleIds()),['a','b']);assert.deepEqual(await page.locator('.grid-cell[data-machine]').evaluateAll(es=>es.map(e=>e.dataset.machine)),['a','b']);await page.evaluate(()=>receive('layout',{count:1}));
  assert.equal(await page.evaluate(()=>sent.filter(m=>m.action==='connect').length),before+2);
 });
 await check('Delayed accepted connection preserves newer catalog inspector, closed chooser and Nest navigation',async()=>{
  await page.locator('[data-action=plus]').click();await page.locator('[data-key=bird-machine-a]').click();const request=await page.evaluate(()=>sent.at(-1));
  await page.keyboard.press('Escape');await page.locator('[data-action=plus]').click();await page.locator('[data-key=bird-viewers-b]').click();
  await page.evaluate(()=>session('b').audioEnabled=true);await page.evaluate(message=>receive('opened',{...message,name:'Studio workstation'}),request);
  assert.equal(await page.evaluate(()=>app.active),'a');assert.equal(await page.evaluate(()=>app.modal),'catalog-inspector');assert.equal(await page.evaluate(()=>tvInspector.id),'b');assert(await page.evaluate(()=>session('b').audioEnabled));
  await page.keyboard.press('Escape');assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-viewers-b');
  await page.locator('[data-key=bird-machine-b]').click();const closed=await page.evaluate(()=>sent.at(-1));await page.keyboard.press('Escape');
  await page.evaluate(message=>receive('opened',{...message,name:'Office PC'}),closed);assert.equal(await page.evaluate(()=>app.modal),null);
  await page.locator('[data-action=plus]').click();await page.locator('[data-key=bird-machine-a]').click();const nest=await page.evaluate(()=>sent.at(-1));await page.keyboard.press('Escape');await page.locator('[data-action=nest]').click();
  await page.evaluate(message=>receive('opened',{...message,name:'Studio workstation'}),nest);assert.equal(await page.evaluate(()=>app.modal),'nest');
  await page.keyboard.press('Escape');await page.locator('[data-action=plus]').click();
 });
 await check('Identity change discards prior account observations and inspector',async()=>{
  await page.locator('[data-key=bird-viewers-a]').click();await page.evaluate(()=>receive('signedOut',{}));assert.equal(await page.locator('#tv-catalog-inspector').count(),0);
  assert.equal(await page.evaluate(()=>tvModels.length),0);assert.equal(await page.locator('.bird-row').count(),0);
 });
 await check('Perch keeps Nest machine order and omits both activity lists even when activity is supplied',async()=>{
  await page.evaluate(items=>{
   const event={id:'00000000-0000-4000-8000-000000000011',kind:'codex-tool',source:'mcp',tool:'status',at:'2026-11-09T10:30:00Z',machineName:'Office PC'};
   const ordered=[{...items[1],recentTriggers:[event],recentCodexTriggers:[event]},items[0],...items.slice(2)];
   receive('machines',{items:ordered,recentCodexTriggers:[event]});receive('signedIn',{username:'Fixture',role:'User'});
  },items);
  await page.locator('[data-action=plus]').click();
  assert.equal(await page.locator('.bird-row').first().getAttribute('data-host'),'b');
  assert.equal(await page.locator('.bird-recent,.bird-codex-header').count(),0);
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-machine-b');
  await page.evaluate(()=>remoteKey('ArrowDown'));
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-machine-a');
 });
 await check('TV connected-stage Android overlay is exclusive to actual Codex work, with human and CLI identity unchanged',async()=>{
  const result=await page.evaluate(()=>{const s=session('badge-fixture');s.connected=true;s.wirePresenceRevision='wire:100';s.wirePresenceAgeMs=0;s.wirePresence={activity:{actor:{clientKind:'codex',agentThread:'fixture',interactionPlatform:'android'},connected:true,persistent:true}};tvStageObserve();const codex=badge(s.id);s.wirePresenceRevision='wire:101';s.wirePresence={activity:{actor:{clientKind:'viewer',interactionPlatform:'android'},connected:true}};tvStageObserve();const human=badge(s.id);s.wirePresenceRevision='wire:102';s.wirePresence={activity:{actor:{clientKind:'cli',interactionPlatform:'android'},connected:true,persistent:true}};tvStageObserve();return {codex,human,cli:badge(s.id)};});
  assert(result.codex.includes('android-badge-overlay.svg')&&result.codex.includes('badge active'));assert.equal(result.human,'');assert(!result.cli.includes('android-badge-overlay.svg')&&!result.cli.includes('badge active'));assert(result.cli.includes('CLI activity'));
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
 assert.deepEqual(errors,[]);fs.writeFileSync(path.join(proof,'ui.json'),JSON.stringify({mode:'Actual app.html in headless Edge; public synthetic data; no device or host contacted',checks,errors},null,2));
}finally{await browser.close();}})().catch(error=>{console.error(error);process.exitCode=1;});
