// Trusted multi-touch traces through the packaged UI; native messages are captured, not delivered.
const {chromium}=require(process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
const {pathToFileURL}=require('url'),path=require('path'),fs=require('fs'),assert=require('assert/strict');
(async()=>{
 const browser=await chromium.launch({channel:'msedge',headless:true});
 try{
  const context=await browser.newContext({viewport:{width:900,height:420},hasTouch:true,isMobile:true});
  const page=await context.newPage(),errors=[],checks=[];
  page.on('pageerror',e=>errors.push(e.message));
  await page.addInitScript(()=>{window.sent=[];window.BiRD={send:raw=>sent.push(JSON.parse(raw))};});
  await page.goto(pathToFileURL(path.resolve(__dirname,'../assets/app.html')).href);
  await page.evaluate(()=>{receive('machines',{items:[{id:'fixture',name:'Fixture',online:true}]});receive('signedIn',{username:'Fixture',role:'User'});receive('opened',{id:'fixture',name:'Fixture',screen:'desktop'});receive('state',{id:'fixture',connected:true,control:true});});
  const cdp=await context.newCDPSession(page);
  const point=(id,x=430,y=200)=>({id,x,y,radiusX:5,radiusY:5,force:1});
  const touch=(type,touchPoints)=>cdp.send('Input.dispatchTouchEvent',{type,touchPoints});
  const pause=ms=>page.waitForTimeout(ms);
  const messages=()=>page.evaluate(()=>sent.filter(m=>['click','drag','scroll','move','zoom'].includes(m.action)));
  async function check(name,fn){await page.evaluate(()=>{cancelTouchpad();sent=[];});await fn();checks.push(name);console.log('PASS '+name);}
  await check('Tab X disconnects only that machine without selecting its tab',async()=>{
   await page.evaluate(()=>{Object.assign(session('other'),{open:true,name:'Other'});desktop();sent=[];});
   await page.locator('[data-action="disconnect:other"]').click();
   assert.deepEqual(await page.evaluate(()=>sent.map(m=>[m.action,m.id])),[['disconnect','other']]);
   await page.evaluate(()=>receive('closed',{id:'other'}));assert.equal(await page.locator('.tab-slot').count(),1);
  });
  await check('Hidden controls hide tab X while preserving tab name coordinates',async()=>{
   const before=await page.locator('.tab').boundingBox();await page.locator('.bird').click();
   assert.deepEqual(await page.locator('.tab').boundingBox(),before);assert.equal(await page.locator('.tab-close').isVisible(),false);await page.locator('.bird').click();
  });
  await check('Closing the active tab selects its remaining neighbor',async()=>{
   await page.evaluate(()=>{Object.assign(session('other'),{open:true,name:'Other'});desktop();sent=[];receive('closed',{id:'fixture'});});
   assert.ok(await page.evaluate(()=>sent.some(m=>m.action==='connect'&&m.id==='other')));
   await page.evaluate(()=>{session('other').open=false;receive('opened',{id:'fixture',name:'Fixture',screen:'desktop'});receive('state',{id:'fixture',connected:true,control:true,controlPending:false});});
  });
  await check('Closing the last tab opens Connections',async()=>{
   await page.evaluate(()=>receive('closed',{id:'fixture'}));assert.equal(await page.evaluate(()=>app.screen),'connections');
   await page.evaluate(()=>{receive('opened',{id:'fixture',name:'Fixture',screen:'desktop'});receive('state',{id:'fixture',connected:true,control:true,controlPending:false});});
  });
  await check('Active control arrow sends explicit release',async()=>{
   await page.evaluate(()=>receive('state',{id:'fixture',control:true,controlPending:false}));await page.locator('[data-action="control"]').click();
   assert.equal(await page.evaluate(()=>sent.find(m=>m.action==='control')?.enabled),false);
  });
  await check('Inactive control arrow sends explicit enable',async()=>{
   await page.evaluate(()=>receive('state',{id:'fixture',control:false,controlPending:false}));await page.locator('[data-action="control"]').click();
   assert.equal(await page.evaluate(()=>sent.find(m=>m.action==='control')?.enabled),true);
  });
  await check('A second tap can cancel an enable still in progress',async()=>{
   await page.evaluate(()=>receive('state',{id:'fixture',control:false,controlPending:true,controlTarget:true}));
   assert.equal(await page.locator('[data-action="control"]').getAttribute('aria-pressed'),'true');await page.locator('[data-action="control"]').click();
   assert.equal(await page.evaluate(()=>sent.find(m=>m.action==='control')?.enabled),false);
  });
  await check('Release in progress stays visually off despite an older granted state',async()=>{
   await page.evaluate(()=>receive('state',{id:'fixture',control:true,controlPending:true,controlTarget:false}));
   assert.equal(await page.locator('[data-action="control"]').getAttribute('aria-pressed'),'false');
   await page.evaluate(()=>receive('state',{id:'fixture',control:true,controlPending:false}));
  });
  await check('One-finger tap with ordinary touch jitter sends one left click',async()=>{
   await touch('touchStart',[point(0)]);await pause(40);await touch('touchMove',[point(0,436,204)]);await touch('touchEnd',[]);
   assert.deepEqual((await messages()).map(m=>[m.action,m.button]),[['click','left']]);
  });
  await check('Two-finger tap with jitter sends one right click',async()=>{
   await touch('touchStart',[point(0),point(1,490)]);await pause(40);await touch('touchMove',[point(0,433,203),point(1,492,204)]);await touch('touchEnd',[]);
   assert.deepEqual((await messages()).map(m=>[m.action,m.button]),[['click','right']]);
  });
  await check('Double-tap-and-hold sends right click without drag or an extra release click',async()=>{
   await touch('touchStart',[point(0)]);await touch('touchEnd',[]);await pause(70);
   await touch('touchStart',[point(0,432,202)]);await pause(510);await touch('touchEnd',[]);
   assert.deepEqual((await messages()).map(m=>[m.action,m.button]),[['click','left'],['click','right']]);
  });
  await check('Two-finger scroll does not generate a click',async()=>{
   await touch('touchStart',[point(0),point(1,490)]);await touch('touchMove',[point(0,430,245),point(1,490,245)]);await touch('touchEnd',[]);
   const result=await messages();assert.ok(result.some(m=>m.action==='scroll'));assert.ok(!result.some(m=>m.action==='click'));
  });
  await check('Pinch sends zoom and does not scroll or click',async()=>{
   await touch('touchStart',[point(0,400),point(1,500)]);await touch('touchMove',[point(0,365),point(1,535)]);await touch('touchEnd',[]);
   const result=await messages();assert.ok(result.some(m=>m.action==='zoom'&&m.factor>1));assert.ok(!result.some(m=>m.action==='click'||m.action==='scroll'));
  });
  await check('Pointer movement does not generate a click',async()=>{
   await touch('touchStart',[point(0)]);await touch('touchMove',[point(0,490,240)]);await touch('touchEnd',[]);
   const result=await messages();assert.ok(result.some(m=>m.action==='move'));assert.ok(!result.some(m=>m.action==='click'));
  });
  await check('Cancelled and three-finger gestures do not click',async()=>{
   await touch('touchStart',[point(0)]);await touch('touchCancel',[]);
   await touch('touchStart',[point(0),point(1,490),point(2,550)]);await touch('touchEnd',[]);
   assert.deepEqual(await messages(),[]);
  });
  await check('Keyboard and modal overlays block remote touchpad events',async()=>{
   await page.evaluate(()=>keyboard());await touch('touchStart',[point(0)]);await touch('touchEnd',[]);
   assert.ok(!(await messages()).some(m=>m.action==='click'));await page.evaluate(()=>{keyboard();showStatus();sent=[];});
   await touch('touchStart',[point(0,100,200)]);await touch('touchEnd',[]);assert.deepEqual(await messages(),[]);
  });
  assert.deepEqual(errors,[]);
  fs.writeFileSync(path.resolve(__dirname,'../test-results/touchpad.json'),JSON.stringify({mode:'Trusted browser touch traces; native bridge stub, no remote input',checks,errors},null,2));
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
