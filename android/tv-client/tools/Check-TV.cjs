const {chromium}=require((process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright')));
const fs=require('fs'),path=require('path'),assert=require('assert/strict'),{pathToFileURL}=require('url');
const project=path.resolve(__dirname,'..');
const releaseVersion=fs.readFileSync(path.join(project,'AndroidManifest.xml'),'utf8').match(/android:versionName="([^"]+)"/)[1];
(async()=>{const browser=await chromium.launch({channel:'msedge',headless:true});try{
 const page=await browser.newPage({viewport:{width:1280,height:720}}),checks=[],errors=[];
 page.on('pageerror',e=>errors.push(e.message));
 await page.addInitScript(()=>{window.sent=[];window.BiRD={send:raw=>{const item=JSON.parse(raw);if(item.action==='editing')window.editing=item.enabled;else sent.push(item);}};});
 await page.goto(pathToFileURL(path.join(project,'assets/app.html')).href);
 await page.evaluate(version=>receive('settings',{version,theme:'dark',layout:1}),releaseVersion);
 async function check(name,fn){await fn();checks.push(name);console.log('PASS '+name);}
 const actor={id:'agent',name:'Codex',clientKind:'codex',agentThread:'00000000-0000-4000-8000-000000000001',interactionPlatform:'android'};
 const presence={viewers:[{id:'viewer',name:'TV viewer',version:'0.1.3',verified:true,controlling:false},{...actor,controlling:true,verified:true}],controller:actor,activity:{actor,connected:true,persistent:true}};
 const machines=[{id:'a',name:'Studio workstation',online:true,presence,presenceRevision:1,presenceAgeMs:0},{id:'b',name:'Office PC',online:true,presence,presenceRevision:2,presenceAgeMs:0},{id:'c',name:'Offline workstation',online:false},{id:'blocked',name:'Blocked workstation',online:true,allowed:false}];
 const state=id=>({id,name:id==='a'?'Studio workstation':'Office PC',connected:true,wirePresence:presence,wirePresenceRevision:id==='a'?1:2,wirePresenceAgeMs:0,streaming:true,audioEnabled:false,audioPlaying:false,lastFrame:Date.now(),fps:15,latency:22,bitrate:3000000,route:'direct',format:{sourceWidth:1920,sourceHeight:1080},status:{presence:{viewers:[{id:'viewer',name:'TV viewer',verified:true,controlling:false},{...actor,controlling:true,verified:true}],controller:actor,activity:{actor,connected:true,persistent:true}}}});
 await check('Perch starts in an empty viewer with its menu focused and one nearby link option',async()=>{
  assert.equal(await page.locator('#overlay [role=dialog]').count(),0);
  assert.equal(await page.locator('#app button:visible').count(),2);
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'nest');
  await page.evaluate(()=>remoteKey('Enter'));await page.evaluate(()=>remoteKey('Enter'));
  assert(await page.getByRole('dialog',{name:'Link a phone'}).isVisible());
  assert.match(await page.locator('.panel-body').innerText(),/same network/);
  assert(!(await page.evaluate(()=>sent.some(message=>message.action==='tv-link-offer'))));
  await page.keyboard.press('Escape');await page.keyboard.press('Escape');
 });
 await check('Login works by remote focus and clears the password after submission',async()=>{
  await page.evaluate(()=>receive('nestSetup',{relay:'wss://setup.example.test/relay'}));
  assert.equal(await page.locator('#nest-url').inputValue(),'wss://setup.example.test/relay');
  await page.locator('#nest-url').fill('wss://example.invalid/relay');
  await page.evaluate(()=>receive('nestSetup',{relay:'wss://another.example.test/relay'}));
  assert.equal(await page.locator('#nest-url').inputValue(),'wss://example.invalid/relay');
  assert.equal(await page.evaluate(()=>sent.some(message=>message.action==='login')),false);
  await page.keyboard.press('ArrowDown');assert.equal(await page.evaluate(()=>document.activeElement.id),'username');
  await page.locator('#username').fill('TV fixture');await page.locator('#password').fill('fixture-only');await page.locator('#login-button').click();
  assert.equal(await page.locator('#password').inputValue(),'');assert.equal((await page.evaluate(()=>sent.at(-1))).action,'login');
 });
 await page.evaluate(({items,version})=>{receive('settings',{theme:'dark',version,layout:1});receive('machines',{items});receive('signedIn',{username:'TV fixture',role:'Admin'});},{items:machines,version:releaseVersion});
 await check('Plus chooser opens machines and blocks denied access',async()=>{
  assert.equal(await page.locator('#overlay [role=dialog]').count(),0);
  await page.locator('[data-action=plus]').click();
  assert.equal(await page.locator('[role=dialog]').getAttribute('aria-label'),'Open connection');assert(await page.locator('.bird-machine[data-host=blocked]').isDisabled());
  await page.locator('.bird-machine[data-host=a]').click();assert.deepEqual(await page.evaluate(()=>{const {requestId,...message}=sent.at(-1);return message;}),{action:'connect',id:'a'});
 });
 await page.evaluate(s=>{receive('opened',{id:s.id,name:s.name,requestId:app.pendingConnection?.requestId});receive('state',s);},state('a'));
 await page.evaluate(s=>{receive('opened',{id:s.id,name:s.name});receive('state',s);},state('b'));
 await check('Connected screen has exactly nine selectable items including the layout toggle',async()=>{
  assert.deepEqual(await page.locator('#app button').evaluateAll(es=>es.map(e=>e.dataset.action)),['close','viewers','speed','audio','plus','previous','layout','next','nest']);
  assert.equal(await page.locator('.tab button,.tab a,.tab[tabindex]').count(),0);
  assert.equal(await page.locator('canvas,iframe,textarea').count(),0);
 });
 await check('Bottom arrows wrap tabs and keep remote focus after a switch',async()=>{
  await page.locator('[data-action=next]').focus();await page.keyboard.press('Enter');assert.deepEqual(await page.evaluate(()=>{const {requestId,...message}=sent.at(-1);return message;}),{action:'connect',id:'a'});
  await page.evaluate(s=>{receive('opened',{id:s.id,name:s.name,requestId:app.pendingConnection?.requestId});receive('state',s);},state('a'));
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.action),'next');
  await page.locator('[data-action=previous]').click();assert.equal((await page.evaluate(()=>sent.at(-1))).id,'b');
 });
 await check('All nine tools are reachable with D-pad navigation',async()=>{
  const reached=new Set(['viewers']),queue=['viewers'];
  while(queue.length){const from=queue.shift();for(const key of ['ArrowRight','ArrowLeft','ArrowUp','ArrowDown']){
   await page.locator(`[data-action="${from}"]`).focus();await page.keyboard.press(key);const to=await page.evaluate(()=>document.activeElement.dataset.action);
   if(!reached.has(to)){reached.add(to);queue.push(to);}
  }}
  for(const item of ['close','viewers','speed','audio','plus','previous','layout','next','nest'])assert(reached.has(item),item+' is reachable');
 });
 await check('Codex badges show active Android activity and never open chat',async()=>{
  assert((await page.locator('.tab .badge.active').count())>0);assert((await page.locator('.tab .badge .android').count())>0);
  assert.equal(await page.locator('.badge[tabindex],button.badge,[data-chat]').count(),0);
 });
 await check('Audio is per-tab and the enabled mark survives switching away',async()=>{
  await page.locator('[data-action=audio]').click();assert.equal((await page.evaluate(()=>sent.at(-1))).action,'audio');
  await page.evaluate(s=>receive('state',{...s,audioEnabled:true,audioPlaying:true}),state('a'));
  await page.evaluate(s=>{receive('opened',{id:s.id,name:s.name,requestId:app.pendingConnection?.requestId});receive('state',s);},state('b'));
  assert.equal(await page.evaluate(()=>session('a').audioEnabled),true);
  assert.equal(await page.locator('[data-action=audio]').getAttribute('aria-pressed'),'false');
 });
 await check('Viewer panel reports watching, controlling and verification without controls',async()=>{
  await page.locator('[data-action=viewers]').click();assert((await page.locator('.panel').innerText()).includes('Watching'));
  assert((await page.locator('.panel').innerText()).includes('Viewer version: 0.1.3'));assert((await page.locator('.panel').innerText()).includes('Viewer version: Not reported'));
  assert.equal(await page.locator('#overlay button').count(),0);await page.keyboard.press('Escape');
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.action),'viewers');
 });
 await check('Speedometer updates and stale video never reports a live frame rate',async()=>{
  await page.locator('[data-action=speed]').click();assert((await page.locator('.panel').innerText()).includes('3.0 Mbps'));
  await page.evaluate(s=>receive('state',{...s,lastFrame:Date.now()-7000}),state('b'));
  assert(!(await page.locator('.panel').innerText()).includes('15 fps'));assert((await page.locator('#connection-message').innerText()).includes('interrupted'));
  await page.screenshot({path:path.join(project,'test-results/speedometer.png')});await page.keyboard.press('Escape');
 });
 await check('Speedometer distinguishes actual video route from the input connection route',async()=>{
  await page.locator('[data-action=speed]').click();await page.evaluate(()=>receive('state',{id:app.active,route:'direct',mediaRoute:'cloud'}));
  const values=()=>page.locator('.details').evaluate(e=>Object.fromEntries([...e.querySelectorAll('dt')].map(dt=>[dt.textContent,dt.nextElementSibling.textContent])));
  assert.equal((await values()).Connection,'direct');assert.equal((await values())['Video route'],'Cloud');
  await page.evaluate(()=>receive('state',{id:app.active,mediaRoute:''}));assert.equal((await values())['Video route'],'Connecting');
  await page.evaluate(()=>receive('state',{id:app.active,mediaRoute:'direct'}));assert.equal((await values())['Video route'],'Direct');await page.keyboard.press('Escape');
 });
 await check('Clock checks report the selected TV and Host sample',async()=>{
  await page.locator('[data-action=speed]').click();
  const id=await page.evaluate(()=>app.active);
  await page.locator('[data-action=time-check]').click();
  assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{action:'time-check',id});
  await page.evaluate(id=>receive('publicClocks',{id,viewer:'+4.0 ms · time2.google.com',host:'Public time unavailable'}),id);
  assert((await page.locator('.panel').innerText()).includes('time2.google.com'));
  assert((await page.locator('.panel').innerText()).includes('Public time unavailable'));
  await page.keyboard.press('Escape');
 });
 await check('Speedometer keeps the video route at the top and clock action visible at a short TV size',async()=>{
  const viewport=page.viewportSize();await page.setViewportSize({width:768,height:380});
  await page.locator('[data-action=speed]').click();
  const panel=page.getByRole('dialog',{name:'Speedometer'}),body=panel.locator('.panel-body'),clock=panel.getByRole('button',{name:'Check clocks'});
  assert.equal(await body.locator('dt').first().textContent(),'Video route');
  const button=await clock.boundingBox(),bounds=await panel.boundingBox();
  assert(button.y+button.height<=bounds.y+bounds.height&&button.y+button.height<=380);
  assert.equal(await body.evaluate(e=>e.scrollTop),0);
  await page.evaluate(()=>remoteKey('ArrowDown'));
  assert((await body.evaluate(e=>e.scrollTop))>0);
  await page.keyboard.press('Escape');await page.setViewportSize(viewport);
 });
 await check('Cast requires confirmation on this TV and holds the selected full-screen view',async()=>{
  const before=await page.evaluate(()=>({tabs:app.tabs.map(id=>({id,name:session(id).name})),active:app.active,layout:app.layout}));
  await page.evaluate(()=>receive('tv-cast',{state:'pending',id:'cast-1',machine:'b',name:'Office PC'}));
  const prompt=page.getByRole('dialog',{name:'Cast Office PC on this TV?'});
  assert(await prompt.isVisible());
  await prompt.getByRole('button',{name:'Accept cast'}).click();
  assert.deepEqual(await page.evaluate(()=>sent.findLast(e=>e.action==='tv-cast-reply')),{action:'tv-cast-reply',id:'cast-1',accept:true});
  await page.evaluate(()=>{
   receive('tv-cast',{state:'linked',id:'cast-1',machine:'b',paused:true});
   receive('layout',{count:1});
   receive('tv-presentation',{linked:true,tabs:[{id:'b',name:'Office PC'}],active:'b'});
   receive('state',{id:'b',lastFrame:Date.now()-7000});
  });
  assert(await page.locator('[data-action=layout]').isDisabled());
  assert.equal(await page.locator('#connection-message').innerText(),'');
  assert.deepEqual(await page.evaluate(()=>app.tabs),['b']);
  await page.evaluate(view=>{
   receive('tv-cast',{state:'closed'});
   receive('layout',{count:view.layout});
   receive('tv-presentation',{linked:false,...view});
   receive('state',{id:app.active,lastFrame:Date.now()});
  },before);
  assert(await page.locator('[data-action=layout]').isEnabled());
 });
 await check('Nest menu contains phone linking, account, theme, Media Hub, and About',async()=>{
  await page.locator('[data-action=nest]').click();assert.deepEqual(await page.locator('#overlay button').allTextContents(),['Link a phone','Sign out','Light theme','GPU Media Hub (OFF)','About']);
  await page.locator('[data-action=theme]').click();assert.equal((await page.evaluate(()=>sent.at(-1))).theme,'light');assert(await page.locator('body').evaluate(e=>e.classList.contains('light')));
  await page.locator('[data-action=about]').click();assert((await page.locator('.panel').innerText()).includes(releaseVersion));
  await page.keyboard.press('Escape');assert.equal(await page.locator('[role=dialog]').getAttribute('aria-label'),'Perch');
  await page.locator('[data-action=theme]').click();await page.keyboard.press('Escape');
 });
 await check('Signed-in Perch uses the same nearby approval and restores its own desktop list after disconnect',async()=>{
  await page.locator('[data-action=nest]').click();await page.getByRole('button',{name:'Link a phone'}).click();
  assert(await page.getByRole('dialog',{name:'Link a phone'}).isVisible());
  assert(!(await page.evaluate(()=>sent.some(message=>message.action==='tv-link-offer'))));
  const before=await page.evaluate(()=>({tabs:app.tabs.map(id=>({id,name:session(id).name})),active:app.active}));
  await page.evaluate(()=>receive('tv-cast',{state:'pending',id:'nearby',name:'Phone workstation'}));
  await page.getByRole('button',{name:'Accept cast'}).click();
  assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{action:'tv-cast-reply',id:'nearby',accept:true});
  await page.evaluate(()=>{receive('tv-cast',{state:'linked',id:'nearby'});receive('tv-presentation',{linked:true,casting:true,tabs:[{id:'cast:nearby:a',name:'Phone workstation'}],active:'cast:nearby:a'});});
  assert.equal(await page.locator('#overlay [role=dialog]').count(),0);
  assert.deepEqual(await page.evaluate(()=>[app.active,...app.tabs]),['cast:nearby:a','cast:nearby:a']);
  assert(await page.locator('[data-action=plus]').isDisabled());
  await page.locator('[data-action=nest]').click();
  await page.getByRole('button',{name:'Disconnect phone'}).click();
  assert.equal(await page.evaluate(()=>sent.at(-1).action),'tv-link-close');
  await page.evaluate(view=>{receive('tv-cast',{state:'closed'});receive('tv-presentation',{linked:false,...view});},before);
  assert.deepEqual(await page.evaluate(()=>[app.active,...app.tabs]),[before.active,...before.tabs.map(tab=>tab.id)]);
 });
 await check('About checks the TV feed and offers installation only for an available update',async()=>{
  await page.locator('[data-action=nest]').click();await page.locator('[data-action=about]').click();await page.locator('[data-action=update-check]').click();assert.equal((await page.evaluate(()=>sent.at(-1))).action,'update-check');
  await page.evaluate(()=>receive('update',{state:'unavailable',message:'This Nest has no Android TV update published yet.'}));assert.equal(await page.locator('[data-action=update-install]').count(),0);
  await page.evaluate(()=>receive('update',{state:'available',message:'Update available',version:'0.1.2'}));await page.locator('[data-action=update-install]').click();assert.equal((await page.evaluate(()=>sent.at(-1))).action,'update-install');
  await page.evaluate(()=>receive('update',{state:'downloading',message:'Downloading'}));assert.equal(await page.locator('[data-action=update-install]').count(),0);assert(await page.locator('[data-action=update-check]').isDisabled());await page.keyboard.press('Escape');await page.keyboard.press('Escape');
 });
 await check('About preserves update permission retry and hides install after current or failed checks',async()=>{
  await page.locator('[data-action=nest]').click();await page.locator('[data-action=about]').click();
  await page.evaluate(()=>receive('update',{state:'permission',message:'Allow installation, then select Install again.',version:'0.1.2'}));
  assert.equal(await page.locator('[data-action=update-install]').innerText(),'Install update');await page.locator('[data-action=update-install]').focus();await page.keyboard.press('Enter');assert.equal((await page.evaluate(()=>sent.at(-1))).action,'update-install');
  for(const state of ['current','error']){await page.evaluate(state=>receive('update',{state,message:'Update check result'}),state);assert.equal(await page.locator('[data-action=update-install]').count(),0);assert(!(await page.locator('[data-action=update-check]').isDisabled()));}
  await page.keyboard.press('Escape');await page.keyboard.press('Escape');
 });
 await check('X is left of the eye and closes only the selected connection',async()=>{
  const close=await page.locator('[data-action=close]').boundingBox(),eye=await page.locator('[data-action=viewers]').boundingBox();assert(close.x+close.width<=eye.x);
  const selected=await page.evaluate(()=>app.active);await page.locator('[data-action=close]').click();assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{action:'disconnect',id:selected});
  await page.evaluate(id=>receive('closed',{id}),selected);const other=selected==='a'?'b':'a';assert.equal((await page.evaluate(()=>sent.at(-1))).id,other);
  await page.evaluate(s=>{receive('opened',{id:s.id,name:s.name,requestId:app.pendingConnection?.requestId});receive('state',s);},state(other));
  await page.evaluate(s=>{receive('opened',{id:s.id,name:s.name});receive('state',s);},state(selected));
 });
 await check('Opening plus retains scroll and remote focus during inventory refresh',async()=>{
  await page.locator('[data-action=plus]').click();await page.locator('.bird-machine[data-host=b]').focus();
  await page.evaluate(items=>receive('machines',{items}),machines);assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-machine-b');
  await page.screenshot({path:path.join(project,'test-results/connections.png')});await page.keyboard.press('Escape');
 });
 await check('D-pad moves up through a long machine list before focusing Find Machine',async()=>{
  const rows=Array.from({length:36},(_,index)=>({id:'scroll-'+index,name:'Scroll machine '+String(index).padStart(2,'0'),online:true}));
  await page.locator('[data-action=plus]').click();
  await page.evaluate(items=>receive('machines',{items}),rows);
  const list=page.locator('.bird-list');
  const last=await list.locator('.bird-row').last().getAttribute('data-host');
  const first=await list.locator('.bird-row').first().getAttribute('data-host');
  await list.locator('.bird-row').last().locator('.bird-machine').focus();
  assert((await list.evaluate(e=>e.scrollTop))>0);
  const visited=new Set();
  for(let step=0;step<rows.length*2+1;step++){
   await page.evaluate(()=>remoteKey('ArrowUp'));
   const focused=await page.evaluate(()=>({host:document.activeElement.closest('.bird-row')?.dataset.host,key:document.activeElement.dataset.key}));
   if(focused.key==='bird-search'){assert(visited.has(first));break;}
   assert(focused.host&&focused.host!==last);
   visited.add(focused.host);
  }
  assert.equal(visited.size,rows.length-1);
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'bird-search');
  await page.evaluate(()=>remoteKey('ArrowDown'));
  assert.equal(await page.evaluate(()=>document.activeElement.closest('.bird-row')?.dataset.host),first);
  await list.evaluate(e=>{e.scrollTop=e.scrollHeight;document.querySelector('[data-key=bird-search]').focus({preventScroll:true});});
  const firstVisible=await list.evaluate(e=>[...e.children].find(row=>row.getBoundingClientRect().bottom>e.getBoundingClientRect().top).dataset.host);
  assert.notEqual(firstVisible,first);
  await page.evaluate(()=>remoteKey('ArrowDown'));
  assert.equal(await page.evaluate(()=>document.activeElement.closest('.bird-row')?.dataset.host),firstVisible);
  await page.keyboard.press('Escape');
  await page.evaluate(items=>receive('machines',{items}),machines);
 });
 await check('Host and machine labels are escaped instead of becoming markup',async()=>{
  await page.evaluate(()=>{window.__xss=0;session('a').name='<img src=x onerror=window.__xss=1>';render();});assert.equal(await page.locator('img[src=x]').count(),0);
  await page.evaluate(()=>{session('a').name='Studio workstation';render();});
  await page.locator('[data-action=speed]').click();
  await page.evaluate(()=>receive('state',{id:app.active,audioEnabled:true,audioPlaying:false,audioProblem:'<img src=x onerror=window.__xss=2>',format:{sourceWidth:'1920<img src=x onerror=window.__xss=3>',sourceHeight:1080}}));
  assert.equal(await page.locator('img[src=x]').count(),0);
  assert.equal(await page.evaluate(()=>window.__xss),0);
  assert((await page.locator('.panel').innerText()).includes('<img src=x onerror=window.__xss=2>'));
  await page.keyboard.press('Escape');
  await page.evaluate(()=>receive('state',{id:app.active,audioEnabled:false,audioPlaying:false,audioProblem:'',format:{sourceWidth:1920,sourceHeight:1080}}));
 });
 await check('Stale Codex badges expire and unsafe actions are absent',async()=>{
  await page.evaluate(()=>{receive('machines',{items:app.machines.map(m=>({...m,presenceRevision:String(m.presenceRevision)+'-stale',presenceAgeMs:21001}))});for(const s of app.sessions.values())receive('state',{id:s.id,wirePresenceRevision:String(s.wirePresenceRevision)+'-stale',wirePresenceAgeMs:21001});updateBadges();});
  assert.equal(await page.locator('.badge.active').count(),0);
  assert.equal(await page.locator('[data-action=control],[data-action=request],[data-action=clipboard],[data-action=screenshot],[data-action=chat],[data-action=snapshot]').count(),0);
 });
 await check('Layouts cycle 1, 4, 9; each complete desktop owns a transparent top-left label',async()=>{
  await page.evaluate(()=>{for(let i=2;i<10;i++){const id='extra'+i;receive('opened',{id,name:'Machine '+i});receive('state',{id,connected:true,streaming:true,lastFrame:Date.now(),status:{presence:{viewers:[]}}});}receive('opened',{id:'a',name:'Studio workstation'});});
  await page.locator('[data-action=layout]').click();assert.equal((await page.evaluate(()=>sent.at(-1))).count,4);assert.equal(await page.locator('.grid-cell[data-machine]').count(),4);
  await page.evaluate(()=>remoteKey('Enter'));assert.equal((await page.evaluate(()=>sent.at(-1))).count,9);assert.equal(await page.locator('.grid-cell[data-machine]').count(),9);
  assert.equal(await page.locator('.grid-cell .tab button,.grid-cell .tab[tabindex]').count(),0);
  for(const label of await page.locator('.cell-caption').evaluateAll(labels=>labels.map(element=>{
   const bounds=element.getBoundingClientRect(),cell=element.parentElement.getBoundingClientRect();
   return {background:getComputedStyle(element).backgroundColor,x:bounds.x-cell.x,y:bounds.y-cell.y};
  }))){assert.equal(label.background,'rgba(0, 0, 0, 0)');assert(label.x<25&&label.y<25);}
  await page.screenshot({path:path.join(project,'test-results/nine-layout.png')});
  await page.evaluate(()=>receive('opened',{id:'extra9',name:'Machine 9'}));assert.deepEqual(await page.evaluate(()=>visibleIds()),['extra9']);
  await page.locator('[data-action=layout]').click();assert.equal((await page.evaluate(()=>sent.at(-1))).count,1);assert.equal(await page.locator('.grid-cell[data-machine]').count(),1);
 });
 await page.evaluate(s=>receive('state',s),state('a'));await page.evaluate(s=>receive('state',s),state('b'));
 await page.addStyleTag({content:'html{background:#050a10}'});await page.screenshot({path:path.join(project,'test-results/connected.png')});
 await check('TV layout stays within 960x540 and 1920x1080 viewports',async()=>{
  for(const [width,height]of [[960,540],[1920,1080]]){await page.setViewportSize({width,height});
   assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth),width);
   for(const e of await page.locator('#app button').all()){const b=await e.boundingBox();assert(b.x>=0&&b.y>=0&&b.x+b.width<=width+1&&b.y+b.height<=height+1);}
  }
 });
 await check('Closing a background connection preserves selection; closing the final tab leaves plus and Nest available',async()=>{
  await page.evaluate(()=>{app.tabs=['a','b'];app.active='a';session('a').audioEnabled=true;receive('closed',{id:'b'});});
  assert.equal(await page.evaluate(()=>app.active),'a');assert.equal(await page.evaluate(()=>session('a').audioEnabled),true);
  await page.locator('[data-action=close]').click();assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{action:'disconnect',id:'a'});
  await page.evaluate(()=>receive('closed',{id:'a'}));assert.equal(await page.evaluate(()=>app.active),'');
  for(const action of ['close','viewers','speed','audio','previous','next'])assert(await page.locator(`[data-action=${action}]`).isDisabled());
  for(const action of ['plus','nest'])assert(!(await page.locator(`[data-action=${action}]`).isDisabled()));
 });
 await check('A signed-out TV can accept and end a nearby cast',async()=>{
  await page.evaluate(()=>{receive('signedOut',{});receive('tv-cast',{id:'nearby',state:'pending',name:'Phone workstation'});});
  await page.getByRole('button',{name:'Accept cast'}).click();
  assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{action:'tv-cast-reply',id:'nearby',accept:true});
  await page.evaluate(()=>{receive('tv-cast',{id:'nearby',state:'linked'});receive('tv-presentation',{linked:true,casting:true,tabs:[{id:'cast:nearby:a',name:'Phone workstation'}],active:'cast:nearby:a'});});
  assert.deepEqual(await page.evaluate(()=>[app.signedIn,app.active,app.modal]),[false,'cast:nearby:a',null]);
  await page.locator('[data-action=nest]').click();await page.getByRole('button',{name:'Disconnect phone'}).click();
  assert.equal(await page.evaluate(()=>sent.at(-1).action),'tv-link-close');
  await page.evaluate(()=>{receive('tv-cast',{state:'closed'});receive('tv-presentation',{linked:false,tabs:[],active:''});});
  assert.equal(await page.locator('[role=dialog]').count(),0);
  assert.equal(await page.evaluate(()=>app.active),'');
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'nest');
 });
 await check('A remembered phone can cast without a prompt and can be forgotten from Perch',async()=>{
  await page.evaluate(()=>{
   receive('tv-cast-trust',{remembered:true});
   receive('tv-cast',{id:'remembered',state:'linked'});
   receive('tv-presentation',{linked:true,casting:true,tabs:[{id:'cast:remembered:a',name:'Phone workstation'}],active:'cast:remembered:a'});
  });
  assert.equal(await page.locator('[role=dialog]').count(),0);
  assert.equal(await page.evaluate(()=>app.active),'cast:remembered:a');
  await page.evaluate(()=>{receive('tv-cast',{state:'closed'});receive('tv-presentation',{linked:false,tabs:[],active:''});});
  await page.locator('[data-action=nest]').click();await page.getByRole('button',{name:'Link a phone'}).click();
  await page.getByRole('button',{name:'Forget remembered phone'}).click();
  assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{action:'tv-link-forget'});
  await page.evaluate(()=>receive('tv-cast-trust',{remembered:false}));
  assert.equal(await page.getByRole('button',{name:'Forget remembered phone'}).count(),0);
  await page.keyboard.press('Escape');await page.keyboard.press('Escape');
 });
 // Build the Android TV launcher banner from the Perch mark and name.
 const banner=await browser.newPage({viewport:{width:320,height:180},deviceScaleFactor:1});
 await banner.goto(pathToFileURL(path.join(project,'assets/app.html')).href);
 await banner.setContent('<html><body style="margin:0;width:320px;height:180px;background:#062d32;display:flex;align-items:center;justify-content:center;gap:12px;color:#fff3d6;font-family:Arial"><img src="'+pathToFileURL(path.join(project,'assets/perch.png')).href+'" width="88" height="88" alt=""><b style="font-size:44px">Perch</b></body></html>');
 await banner.locator('img').evaluate(img=>img.decode());await banner.screenshot({path:path.join(project,'res/drawable/tv_banner.png')});
 assert.deepEqual(errors,[]);
 fs.writeFileSync(path.join(project,'test-results/ui.json'),JSON.stringify({mode:'Headless Edge with a stub native bridge; synthetic machines and presence. No device or real host was controlled.',checks,errors},null,2));
}finally{await browser.close();}})().catch(e=>{console.error(e);process.exitCode=1;});

