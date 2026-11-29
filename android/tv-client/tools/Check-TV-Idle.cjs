const {chromium}=require(process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
const fs=require('fs'),path=require('path'),assert=require('assert/strict'),{pathToFileURL}=require('url');
const project=path.resolve(__dirname,'..');
(async()=>{const browser=await chromium.launch({channel:'msedge',headless:true});try{
 const context=await browser.newContext({viewport:{width:1280,height:720},hasTouch:true});const page=await context.newPage(),checks=[],errors=[];
 page.on('pageerror',error=>errors.push(error.message));await page.clock.install({time:new Date('2026-11-08T12:00:00Z')});await page.clock.pauseAt(new Date('2026-11-08T12:00:01Z'));
 await page.addInitScript(()=>{window.sent=[];window.BiRD={send:raw=>sent.push(JSON.parse(raw))};});
 await page.goto(pathToFileURL(path.join(project,'assets/app.html')).href);
 const hidden=()=>page.evaluate(()=>document.body.classList.contains('controls-hidden'));
 const actionCount=action=>page.evaluate(action=>sent.filter(item=>item.action===action).length,action);
 async function check(name,fn){await fn();checks.push(name);console.log('PASS '+name);}
 async function idle(){await page.evaluate(()=>controlsActivity());await page.clock.runFor(10000);assert(await hidden());}
 await check('Empty viewer keeps the Perch menu visible and focused during saved sign-in',async()=>{
  await page.evaluate(()=>receive('restoring',{url:'wss://nest.example.test/relay',username:'TV fixture'}));
  await page.clock.runFor(30000);assert(!(await hidden()));assert.equal(await page.locator('[role=dialog]').count(),0);
  assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'nest');
  await page.evaluate(()=>receive('restoreFailed',{retry:true,message:'Retry saved sign-in'}));
  await page.locator('[data-action=plus]').click();
  assert.equal(await page.locator('#nest-url').inputValue(),'wss://nest.example.test/relay');
  assert(await page.getByRole('button',{name:'Retry saved sign-in'}).isVisible());
  await page.keyboard.press('Escape');
 });
 await page.evaluate(()=>{
  receive('signedIn',{username:'TV fixture',role:'User'});
  receive('machines',{items:Array.from({length:9},(_,n)=>({id:'machine'+n,name:'Machine '+(n+1),online:true,presenceRevision:n+1,presenceAgeMs:0,presence:{viewers:[],activity:{actor:{clientKind:'codex',agentThread:'00000000-0000-4000-8000-000000000001'},connected:true,persistent:true}}}))});
  for(let n=0;n<9;n++){receive('opened',{id:'machine'+n,name:'Machine '+(n+1)});receive('state',{id:'machine'+n,connected:true,wirePresence:app.machines[n].presence,wirePresenceRevision:n+1,wirePresenceAgeMs:0,lastFrame:Date.now(),audioEnabled:n===0,status:{presence:{viewers:[],activity:{actor:{clientKind:'codex',agentThread:'00000000-0000-4000-8000-000000000001'},connected:true,persistent:true}}}});}
  receive('layout',{count:9});document.querySelector('[data-action=next]').focus();controlsActivity();
 });
 await check('All buttons and machine name captions hide at ten seconds',async()=>{
  await page.clock.runFor(9999);assert(!(await hidden()));await page.clock.runFor(1);assert(await hidden());
  assert.equal(await page.locator('#app button:visible').count(),0);assert.equal(await page.locator('[data-tv-controls][inert][aria-hidden=true]').count(),4);
  assert.equal(await page.locator('.cell-caption:visible').count(),0);
  assert.equal(await page.evaluate(()=>focusables().length),0);assert.equal(await page.evaluate(()=>session('machine0').audioEnabled),true);
 });
 await check('First native D-pad press wakes and restores the previous focus without navigating',async()=>{
  await page.evaluate(()=>remoteKey('ArrowLeft'));assert(!(await hidden()));assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'next');
  await page.evaluate(()=>remoteKey('ArrowLeft'));assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'layout');
 });
 await check('OK wakes a hidden X without closing a connection; the second OK activates it',async()=>{
  await page.locator('[data-action=close]').focus();await idle();const before=await actionCount('disconnect');
  await page.evaluate(()=>remoteKey('Enter'));assert.equal(await actionCount('disconnect'),before);assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'close');
  await page.evaluate(()=>remoteKey('Enter'));assert.equal(await actionCount('disconnect'),before+1);
 });
 await check('Physical keyboard Enter also wakes without activating the hidden button',async()=>{
  await idle();const before=await actionCount('disconnect');await page.keyboard.press('Enter');assert(!(await hidden()));assert.equal(await actionCount('disconnect'),before);
 });
 await check('Back wakes the controls before the normal exit behavior',async()=>{
  await idle();assert.equal(await page.evaluate(()=>back()),true);assert(!(await hidden()));assert.equal(await page.evaluate(()=>back()),false);
  await idle();const before=await actionCount('exit');await page.keyboard.press('Escape');assert(!(await hidden()));assert.equal(await actionCount('exit'),before);
 });
 await check('Pointer movement restores the controls and restarts the full idle interval',async()=>{
  await idle();await page.mouse.move(640,350);assert(!(await hidden()));await page.clock.runFor(9000);assert(!(await hidden()));await page.clock.runFor(1000);assert(await hidden());
 });
 await check('A wake-up touch over X is consumed without closing a connection',async()=>{
  await page.evaluate(()=>controlsActivity());const box=await page.locator('[data-action=close]').boundingBox();await idle();const before=await actionCount('disconnect');
  await page.touchscreen.tap(box.x+box.width/2,box.y+box.height/2);assert(!(await hidden()));assert.equal(await actionCount('disconnect'),before);await page.clock.runFor(1);
 });
 await check('Background video, inventory and rendering never wake or extend the timer',async()=>{
  await page.evaluate(()=>controlsActivity());await page.clock.runFor(6000);
  await page.evaluate(()=>{receive('state',{id:app.active,connected:true,lastFrame:Date.now(),fps:15});receive('machines',{items:[]});render();});
  await page.clock.runFor(4000);assert(await hidden());await page.evaluate(()=>{receive('state',{id:app.active,connected:true,lastFrame:Date.now()});render();});assert(await hidden());
  assert.equal(await page.evaluate(()=>document.activeElement.closest('[data-tv-controls]')!==null),false);
 });
 await check('Menus remain visible and start a fresh ten seconds after dismissal',async()=>{
  await page.evaluate(()=>remoteKey('Enter'));await page.locator('[data-action=nest]').click();await page.clock.runFor(30000);assert(!(await hidden()));assert(await page.locator('[role=dialog]').isVisible());
  await page.keyboard.press('Escape');await page.clock.runFor(9999);assert(!(await hidden()));await page.clock.runFor(1);assert(await hidden());
 });
 await check('Native activity and app resume wake without changing audio or the layout',async()=>{
  const before=await page.evaluate(()=>({layout:app.layout,audio:session('machine0').audioEnabled,count:sent.filter(s=>['layout','audio','connect','disconnect'].includes(s.action)).length}));
  await page.evaluate(()=>controlsActivity());assert(!(await hidden()));assert.deepEqual(await page.evaluate(()=>({layout:app.layout,audio:session('machine0').audioEnabled,count:sent.filter(s=>['layout','audio','connect','disconnect'].includes(s.action)).length})),before);
 });
 await check('If the previously focused tool becomes disabled, waking focuses Plus',async()=>{
  await page.locator('[data-action=next]').focus();await idle();await page.evaluate(()=>{app.tabs=[app.active];updateTools();});await page.evaluate(()=>remoteKey('ArrowRight'));assert.equal(await page.evaluate(()=>document.activeElement.dataset.key),'plus');
 });
 await check('Closing the last connection keeps Plus and Nest visible indefinitely',async()=>{
  await page.evaluate(()=>receive('closed',{id:app.active}));await page.clock.runFor(30000);assert(!(await hidden()));assert(await page.locator('[data-action=plus]').isVisible());assert(await page.locator('[data-action=nest]').isVisible());
 });
 assert.deepEqual(errors,[]);fs.writeFileSync(path.join(project,'test-results/idle-ui.json'),JSON.stringify({mode:'Headless Edge, controlled clock, synthetic sessions and native bridge. No device or real host used.',checks,errors},null,2));
}finally{await browser.close();}})().catch(error=>{console.error(error);process.exitCode=1;});
