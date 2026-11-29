const {chromium}=require(process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
const fs=require('fs'),path=require('path'),{pathToFileURL}=require('url'),assert=require('assert/strict');
(async()=>{const browser=await chromium.launch({channel:'msedge',headless:true});try{
 const page=await browser.newPage({viewport:{width:900,height:420}}),checks=[],errors=[];
 page.on('pageerror',e=>errors.push(e.message));await page.addInitScript(()=>{window.sent=[];window.BiRD={send:raw=>sent.push(JSON.parse(raw))};});
 await page.goto(pathToFileURL(path.resolve(__dirname,'../assets/app.html')).href);
 await page.evaluate(()=>{receive('machines',{items:[{id:'fixture',name:'Fixture'}]});receive('opened',{id:'fixture',name:'Fixture',screen:'desktop'});receive('state',{id:'fixture',control:true});keyboard();});
 const clear=()=>page.evaluate(()=>{sent=[];});
 const last=()=>page.evaluate(()=>sent.at(-1));
 async function check(name,fn){await clear();await fn();checks.push(name);console.log('PASS '+name);}
 for(const [key,wire]of [['Enter','Return'],['Tab','Tab'],['Space','Space'],['Backspace','Back']])await check(key+' sends a Windows key event',async()=>{
  await page.locator('[data-key="'+key+'"]').click();assert.deepEqual(await last(),{action:'key',id:'fixture',key:wire});
 });
 await check('Shift+Enter sends Shift+Return',async()=>{await page.locator('[data-key="Shift"]').click();await page.locator('[data-key="Enter"]').click();assert.equal((await last()).key,'Shift+Return');});
 await check('Shift+Tab sends backward-navigation chord',async()=>{await page.locator('[data-key="Tab"]').click();assert.equal((await last()).key,'Shift+Tab');});
 await check('Shifted printable letters remain Unicode text',async()=>{await page.locator('[data-key="a"]').click();assert.deepEqual(await last(),{action:'text',id:'fixture',text:'A'});});
 await check('Ctrl+Enter sends Ctrl+Return without a newline text request',async()=>{await page.locator('[data-key="Shift"]').click();await page.locator('[data-key="Ctrl"]').click();await page.locator('[data-key="Enter"]').click();assert.deepEqual(await last(),{action:'key',id:'fixture',key:'Ctrl+Return'});});
 await check('Chat Enter adds a local draft newline without submitting or sending a remote key',async()=>{
  await page.evaluate(()=>{session().ctrl=false;screen('chat');keyboard();session().draft='Test';sent=[];});await page.locator('[data-key="Enter"]').click();
  assert.equal(await page.evaluate(()=>session().draft),'Test\n');assert.deepEqual(await page.evaluate(()=>sent),[]);
 });
 await check('Desktop keyboard reports its real preview-row aspect to the native stream owner',async()=>{
  await page.evaluate(()=>{screen('desktop');sent=[];keyboard();});const command=await last(),row=await page.locator('.typing-text').boundingBox();
  assert.equal(command.action,'keyboard-mode');assert.equal(command.enabled,true);assert(Math.abs(command.aspect-row.width/row.height)<.001);
 });
 await check('Older hosts retain the text preview and keyboard input',async()=>{
  await page.evaluate(()=>{receive('state',{id:'fixture',typingSupported:false});session().typed='Legacy text';preview();});assert.equal(await page.locator('.typing-text').innerText(),'Legacy text');assert(!(await page.locator('.typing').evaluate(e=>e.classList.contains('live'))));
 });
 await check('A supported host displays its cursor status rather than a local imitation of the text',async()=>{
  await page.evaluate(()=>receive('typing-state',{id:'fixture',supported:true,active:false,message:'Select a text field to preview typing.'}));assert.equal(await page.locator('.typing-text').innerText(),'Select a text field to preview typing.');
 });
 await check('Manual desktop video keeps the tall transparent preview and touch target reserve',async()=>{
  await page.evaluate(()=>receive('typing-state',{id:'fixture',supported:true,active:true,message:''}));
  assert.equal(await page.locator('.typing').evaluate(e=>getComputedStyle(e).backgroundColor),'rgba(0, 0, 0, 0)');assert.equal(await page.locator('.typing-text').innerText(),'');
  const preview=await page.locator('.typing').boundingBox();assert(Math.abs(preview.height-Math.max(88,page.viewportSize().height*3/14))<1);
 });
 await check('Taller preview leaves all six keyboard rows and labels inside small landscape screens',async()=>{
  for(const [width,height] of [[640,280],[734,338],[900,420],[1280,720]]){
   await page.setViewportSize({width,height});await page.waitForTimeout(40);
   const preview=await page.locator('.typing').boundingBox();assert(Math.abs(preview.height-Math.max(88,height*3/14))<1);
   const rows=await page.locator('.key-row').all();assert.equal(rows.length,6);
   for(const row of rows){const box=await row.boundingBox();assert(box.y>=preview.height-1&&box.y+box.height<=height+1);}
   for(const label of await page.locator('.key-label').all()){const box=await label.boundingBox(),key=await label.locator('..').boundingBox();assert(box.width<=key.width+1&&box.height<=key.height+1);}
   const bottom=await rows.at(-1).boundingBox();assert(Math.abs(bottom.y+bottom.height-height)<1);
  }
 });
 await check('Background typing updates cannot replace the current preview; loss of a caret clears live mode',async()=>{
  await page.evaluate(()=>receive('typing-state',{id:'other',supported:true,active:false,message:'Other machine'}));assert(await page.locator('.typing').evaluate(e=>e.classList.contains('live')));
  await page.evaluate(()=>receive('typing-state',{id:'fixture',supported:true,active:false,message:'Finding the text cursor…'}));assert(!(await page.locator('.typing').evaluate(e=>e.classList.contains('live'))));assert.equal(await page.locator('.typing-text').innerText(),'Finding the text cursor…');
 });
 await check('Viewport resizing updates the native capture aspect, and hiding keyboard resumes desktop mode',async()=>{
  await page.setViewportSize({width:734,height:338});await page.waitForFunction(()=>sent.at(-1)?.action==='keyboard-mode');const command=await last(),row=await page.locator('.typing-text').boundingBox();assert.equal(command.action,'keyboard-mode');assert(Math.abs(command.aspect-row.width/row.height)<.001);
  await page.locator('.key-toggle').click();assert.equal((await last()).action,'keyboard-mode');assert.equal((await last()).enabled,false);
 });
 await check('Codex chat drafts never request a desktop caret stream',async()=>{
  await page.evaluate(()=>{screen('chat');sent=[];keyboard();session().draft='Local draft';preview();});assert.equal(await page.locator('.typing-text').innerText(),'Local draft');assert.deepEqual(await page.evaluate(()=>sent),[]);
 });
 assert.deepEqual(errors,[]);fs.writeFileSync(path.resolve(__dirname,'../test-results/keyboard-keys.json'),JSON.stringify({version:'0.1.10',mode:'UI with captured native bridge messages; no remote input',checks,errors},null,2));
}finally{await browser.close();}})().catch(e=>{console.error(e);process.exitCode=1;});
