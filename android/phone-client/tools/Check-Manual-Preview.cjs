const {chromium}=require(process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
const fs=require('fs'),path=require('path'),assert=require('assert/strict'),{pathToFileURL}=require('url');
const root=path.resolve(__dirname,'..');
fs.mkdirSync(path.join(root,'test-results'),{recursive:true});
(async()=>{const browser=await chromium.launch({channel:'msedge',headless:true});const checks=[],errors=[];try{
 const context=await browser.newContext({viewport:{width:734,height:338},deviceScaleFactor:3.1875});const page=await context.newPage();page.on('pageerror',error=>errors.push(error.message));
 await page.addInitScript(()=>{window.sent=[];window.BiRD={send:raw=>sent.push(JSON.parse(raw))};});await page.goto(pathToFileURL(path.join(root,'assets/app.html')).href);
 await page.evaluate(()=>{receive('machines',{items:[{id:'fixture',name:'Fixture',online:true}]});receive('opened',{id:'fixture',name:'Fixture',screen:'desktop'});receive('state',{id:'fixture',connected:true,control:false,typingSupported:true,manualSupported:true});receive('manual-preview',{id:'fixture',height:64,zoom:1});keyboard();});
 const clear=()=>page.evaluate(()=>sent=[]),messages=()=>page.evaluate(()=>sent);
 const commits=items=>items.filter(item=>item.action==='preview-pan'&&item.phase==='commit');
 async function check(name,fn){await clear();await fn();checks.push(name);console.log('PASS '+name);}
 async function down(){const box=await page.locator('[data-preview-pan]').boundingBox();await page.mouse.move(box.x+box.width/2,box.y+box.height/2);await page.mouse.down();return box;}
 await check('Joystick is inside the left edge; plus is above minus at the right; the text viewport excludes both',async()=>{
  const pan=await page.locator('[data-preview-pan]').boundingBox(),plus=await page.locator('[data-preview-zoom="1.1"]').boundingBox(),minus=await page.locator('[data-preview-zoom="0.9090909090909091"]').boundingBox(),text=await page.locator('.typing-text').boundingBox(),row=await page.locator('.typing').boundingBox();
  assert(pan.x>=row.x&&pan.x+pan.width<=text.x&&plus.x>=text.x+text.width&&minus.x>=text.x+text.width&&plus.y+plus.height<=minus.y+.5);
  assert(pan.width>=44&&pan.height>=44&&plus.width>=44&&plus.height>=44&&minus.width>=44&&minus.height>=44);
 });
 await check('Native capture aspect and clipping fractions use only the text viewport',async()=>{
  await page.evaluate(()=>typingMode());const command=(await messages()).at(-1),text=await page.locator('.typing-text').boundingBox(),row=await page.locator('.typing').boundingBox();
  assert.equal(command.action,'keyboard-mode');assert(Math.abs(command.aspect-text.width/row.height)<.001);assert(Math.abs(command.left-text.x/734)<.001);assert(Math.abs(command.width-text.width/734)<.001);
 });
 await check('Plus and minus send only local zoom requests, with no capture commit or remote input',async()=>{
  await page.locator('[data-preview-zoom="1.1"]').click();await page.locator('[data-preview-zoom="0.9090909090909091"]').click();assert.deepEqual(await messages(),[{action:'preview-zoom',id:'fixture',factor:1.1},{action:'preview-zoom',id:'fixture',factor:1/1.1}]);
 });
 await check('Full deflection pans only half a preview row per second at every zoom, without hold acceleration',async()=>{
  const results=await page.evaluate(()=>[16,64,512].flatMap(height=>[[13,0],[0,-13],[130,130]].map(([dx,dy])=>{const drag={id:'fixture',height,dx,dy,totalX:0,totalY:0,sentX:0,sentY:0,last:0,sentAt:0};for(let time=40;time<=1000;time+=40)previewPanStep(drag,time);const first=Math.hypot(drag.totalX,drag.totalY)/height;for(let time=1040;time<=2000;time+=40)previewPanStep(drag,time);return {first,second:Math.hypot(drag.totalX,drag.totalY)/height-first};})));
  for(const result of results){assert(Math.abs(result.first-.5)<.000001);assert(Math.abs(result.second-.5)<.000001);}
  assert((await messages()).every(item=>item.action==='preview-pan'&&item.phase==='move'));
 });
 await check('Small deflections are slower, the center stays still, and a paused frame cannot jump the preview',async()=>{
  const distances=await page.evaluate(()=>[2,6.5,13].map(dx=>{const drag={id:'fixture',height:64,dx,dy:0,totalX:0,totalY:0,sentX:0,sentY:0,last:0,sentAt:0};previewPanStep(drag,1000);return drag.totalX;}));
  assert.equal(distances[0],0);assert(Math.abs(distances[1]-.64)<.000001);assert(Math.abs(distances[2]-1.28)<.000001);assert.equal(commits(await messages()).length,0);
 });
 await check('Dragging updates only local pan state and commits exactly once on release',async()=>{
  const box=await down();await page.mouse.move(box.x+45,box.y+36);await page.waitForTimeout(80);assert.equal(commits(await messages()).length,0);assert((await messages()).some(item=>item.action==='preview-pan'&&item.phase==='move'));
  await page.mouse.up();await page.locator('[data-preview-pan]').dispatchEvent('pointerup',{pointerId:1});const items=await messages();assert.equal(commits(items).length,1);assert(items.every(item=>item.action==='preview-pan'));
 });
 await check('Holding the joystick deflected continues local panning without another pointer move',async()=>{
  const box=await down();await page.mouse.move(box.x+46,box.y+24);await page.waitForTimeout(80);const first=(await messages()).filter(item=>item.phase==='move').at(-1).dx;await page.waitForTimeout(120);const later=(await messages()).filter(item=>item.phase==='move').at(-1).dx;assert(later>first);assert.equal(commits(await messages()).length,0);await page.mouse.up();assert.equal(commits(await messages()).length,1);
 });
 await check('A center tap without movement commits the current locally adjusted zoom exactly once',async()=>{
  await down();await page.mouse.up();const items=await messages();assert.equal(commits(items).length,1);assert(items.every(item=>item.action==='preview-pan'));assert(!items.some(item=>item.phase==='move'));
 });
 await check('Pointer cancellation never commits a focused stream',async()=>{
  await down();await page.mouse.move(55,45);await page.locator('[data-preview-pan]').dispatchEvent('pointercancel',{pointerId:1});await page.mouse.up();const items=await messages();assert.equal(commits(items).length,0);assert.equal(items.filter(item=>item.phase==='cancel').length,1);
 });
 await check('Window blur cancels local alignment and cannot commit on a later pointer-up',async()=>{
  await down();await page.mouse.move(65,35);await page.evaluate(()=>dispatchEvent(new Event('blur')));await page.mouse.up();const items=await messages();assert.equal(commits(items).length,0);assert.equal(items.filter(item=>item.phase==='cancel').length,1);
 });
 await check('Viewport changes cancel an in-progress pan without a commit',async()=>{
  await down();await page.setViewportSize({width:800,height:360});await page.waitForTimeout(40);await page.mouse.up();assert.equal(commits(await messages()).length,0);assert((await messages()).some(item=>item.action==='preview-pan'&&item.phase==='cancel'));
 });
 await check('Closing the keyboard cancels alignment and reports desktop mode without remote keys',async()=>{
  await down();await page.evaluate(()=>keyboard());await page.mouse.up();const items=await messages();assert.equal(commits(items).length,0);assert(items.some(item=>item.phase==='cancel'));assert(items.some(item=>item.action==='keyboard-mode'&&!item.enabled));assert(items.every(item=>['preview-pan','keyboard-mode'].includes(item.action)));await page.evaluate(()=>keyboard());
 });
 await check('Incoming native ROI and frame state is metadata only and does not change local controls',async()=>{
  await page.evaluate(()=>{session().manualZoom=false;receive('manual-preview',{id:'fixture',supported:true,shared:true,height:64/1.1,zoom:1.1,starts:1,generation:1,desired:{x:-100,y:10,width:400,height:51},committed:{x:-120,y:20,width:512,height:64},frame:{codec:'h264',shared:true,originX:-120,originY:20,width:512,height:64}});receive('typing-state',{id:'fixture',supported:true,active:true,message:''});});
  assert.equal(await page.evaluate(()=>session().manualHeight),64/1.1);assert.equal(await page.evaluate(()=>session().manualZoom),false);assert.equal(await page.evaluate(()=>session().manualPreviewZoom),1.1);assert.equal(await page.evaluate(()=>session().manualPreview.frame.codec),'h264');assert.equal(await page.evaluate(()=>session().manualPreview.frame.shared),true);assert(await page.locator('.typing').evaluate(row=>row.classList.contains('live')));assert.equal(await page.locator('.typing-text').innerText(),'');assert.deepEqual(await messages(),[]);
 });
 await check('Older hosts retain keyboard entry and show no unsupported manual controls',async()=>{
  await page.evaluate(()=>{receive('state',{id:'fixture',typingSupported:false,manualSupported:false});session().typed='Legacy typing';preview();});assert.equal(await page.locator('[data-preview-pan]:visible').count(),0);assert.equal(await page.locator('.preview-zoom:visible').count(),0);assert.equal(await page.locator('.typing-text').innerText(),'Legacy typing');
  await page.evaluate(()=>receive('state',{id:'fixture',typingSupported:true,manualSupported:true}));
 });
 await check('Compact landscape viewports preserve target sizes, full key rows, labels and text-only aspect',async()=>{
  for(const [width,height] of [[568,320],[734,338],[640,280],[960,480],[1280,720]]){
   await page.setViewportSize({width,height});await page.waitForTimeout(40);const row=await page.locator('.typing').boundingBox(),text=await page.locator('.typing-text').boundingBox();assert(Math.abs(row.height-Math.max(88,height*3/14))<1);assert(text.width>width*.7);
   for(const target of await page.locator('[data-preview-pan],.preview-zoom').all()){const b=await target.boundingBox();assert(b.width>=44&&b.height>=44&&b.x>=0&&b.y>=0&&b.x+b.width<=width+1&&b.y+b.height<=row.height+1);}
   const rows=await page.locator('.key-row').all();assert.equal(rows.length,6);const last=await rows.at(-1).boundingBox();assert(Math.abs(last.y+last.height-height)<1);
   for(const label of await page.locator('.key-label').all()){const b=await label.boundingBox(),key=await label.locator('..').boundingBox();assert(b.width<=key.width+1&&b.height<=key.height+1);}
  }
 });
 await check('Chat draft keyboard has no desktop preview controls or capture commands',async()=>{
  await page.evaluate(()=>{screen('chat');sent=[];keyboard();session().draft='Owned local draft';preview();});assert.equal(await page.locator('[data-preview-pan]:visible').count(),0);assert.equal(await page.locator('.typing-text').innerText(),'Owned local draft');assert.deepEqual(await messages(),[]);
 });
 assert.deepEqual(errors,[]);fs.writeFileSync(path.join(root,'test-results/manual-ui.json'),JSON.stringify({version:'0.1.13',mode:'Headless Edge, synthetic bridge and machines; no device, host or remote input.',checks,errors},null,2));
}finally{await browser.close();}})().catch(error=>{console.error(error);process.exitCode=1;});
