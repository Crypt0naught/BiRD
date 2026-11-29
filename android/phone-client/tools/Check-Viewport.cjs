const {chromium}=require(process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
const fs=require('fs'),path=require('path'),assert=require('assert/strict'),{pathToFileURL}=require('url');
const root=path.resolve(__dirname,'..');
(async()=>{const browser=await chromium.launch({channel:'msedge',headless:true});const checks=[],errors=[];try{
 const variants=[{w:338,h:734,dpr:3.1875},{w:360,h:800,dpr:3},{w:412,h:892,dpr:2.625},{w:480,h:960,dpr:2},{w:568,h:320,dpr:2},{w:734,h:338,dpr:3.1875},{w:800,h:360,dpr:3},{w:892,h:412,dpr:2.625},{w:960,h:480,dpr:2},{w:1280,h:720,dpr:1}];
 for(const v of variants){const context=await browser.newContext({viewport:{width:v.w,height:v.h},deviceScaleFactor:v.dpr}),page=await context.newPage();page.on('pageerror',e=>errors.push(e.message));
  await page.addInitScript(()=>{window.sent=[];window.BiRD={send:raw=>sent.push(JSON.parse(raw))};});await page.goto(pathToFileURL(path.join(root,'assets/app.html')).href);
  await page.evaluate(()=>{receive('insets',{top:96,left:96,right:153,bottom:97});receive('machines',{items:Array.from({length:30},(_,i)=>({id:'m'+i,name:'Machine '+i,online:true}))});receive('signedIn',{username:'Fixture',role:'Admin'});});
  if(v.w<v.h){
   for(const screenName of ['birds-eye','connections']){await page.evaluate(name=>screen(name),screenName);
    const before=await page.locator('.portrait-head').boundingBox();await page.locator('.bird-list').evaluate(e=>e.scrollTop=340);
    const after=await page.locator('.portrait-head').boundingBox(),body=await page.locator('.portrait-body').boundingBox();
    assert.deepEqual(after,before);assert(body.y>=after.y+after.height-0.5);assert.equal(await page.locator('.portrait').evaluate(e=>e.scrollTop),0);
    assert((await page.locator('.bird-list').evaluate(e=>e.scrollTop))>0);
    await page.evaluate(()=>receive('machines',{items:app.machines}));assert.equal(await page.locator('.bird-list').evaluate(e=>e.scrollTop),340);
   }
   checks.push(`Header/list separation and retained scroll at ${v.w}×${v.h}, density ${v.dpr}`);
  }else{
   await page.evaluate(()=>{receive('opened',{id:'m0',name:'Machine 0',screen:'desktop'});receive('state',{id:'m0',connected:true,control:true});});
   const geometry=await page.evaluate(()=>{const box=s=>{const r=document.querySelector(s).getBoundingClientRect();return {x:r.x,y:r.y,right:r.right,bottom:r.bottom,width:r.width,height:r.height};};const buttons=s=>[...document.querySelectorAll(s+' button')].map(b=>{const r=b.getBoundingClientRect(),svg=b.querySelector('svg')?.getBoundingClientRect();return {action:b.dataset.action,x:r.x,y:r.y,right:r.right,bottom:r.bottom,width:r.width,height:r.height,svgFits:!svg||(svg.x>=r.x-0.5&&svg.right<=r.right+0.5&&svg.y>=r.y-0.5&&svg.bottom<=r.bottom+0.5)};});return {top:box('.top'),left:box('.dock.left'),right:box('.dock.right'),leftButtons:buttons('.dock.left'),rightButtons:buttons('.dock.right'),keyboard:box('.keyboard-launch'),bird:box('.bird')};});
   assert.equal(geometry.top.y,0);assert.equal(geometry.top.x,0);assert.equal(geometry.top.right,v.w);
   assert.equal(geometry.left.x,0);assert.equal(geometry.right.right,v.w);assert.equal(geometry.keyboard.x,0);assert.equal(geometry.keyboard.bottom,v.h);assert.equal(geometry.bird.right,v.w);assert.equal(geometry.bird.bottom,v.h);
   assert.equal(geometry.leftButtons.length,3);assert.equal(geometry.rightButtons.length,4);
   for(const b of geometry.leftButtons){assert(Math.abs(b.x)<=0.5,`left dock button ${b.action} x=${b.x}`);assert(Math.abs(b.width-64)<=0.5,`left dock button ${b.action} width=${b.width}`);assert(b.svgFits,`left dock icon ${b.action} overflowed`);}
   for(const b of geometry.rightButtons){assert(Math.abs(b.right-v.w)<=0.5,`right dock button ${b.action} right=${b.right} viewport=${v.w}`);assert(Math.abs(b.width-64)<=0.5,`right dock button ${b.action} width=${b.width}`);assert(b.svgFits,`right dock icon ${b.action} overflowed`);}
   await page.locator('.bird').click();await page.waitForTimeout(240);
   const left=await page.locator('.dock.left').boundingBox(),right=await page.locator('.dock.right').boundingBox();assert(left.x+left.width<=.5);assert(right.x>=v.w-.5);
   assert(await page.locator('.dock.left').evaluate(e=>e.inert));assert(await page.locator('.dock.right').evaluate(e=>e.inert));
   await page.locator('.keyboard-launch').click();
   const keyboard=await page.locator('.keyboard').boundingBox(),keys=await page.locator('.key-layout').boundingBox();
   assert.equal(keyboard.x,0);assert.equal(keyboard.y,0);assert.equal(keyboard.width,v.w);assert.equal(keyboard.height,v.h);
   assert.equal(keys.x,0);assert.equal(keys.width,v.w);assert(Math.abs(keys.y+keys.height-v.h)<.5);
   const rows=await page.locator('.key-main>.key-row').evaluateAll(es=>es.map(e=>e.getBoundingClientRect().height));assert(Math.max(...rows)-Math.min(...rows)<1);
   await page.evaluate(()=>sent=[]);const a=await page.locator('[data-key="a"]').boundingBox();await page.mouse.click(a.x+2,a.y+a.height-2);
   assert.deepEqual(await page.evaluate(()=>sent),[{action:'text',id:'m0',text:'a'}]);
   const overshoot=await page.locator('.key-label').evaluateAll(es=>es.some(e=>{const r=e.getBoundingClientRect(),p=e.parentElement.getBoundingClientRect();return r.width>p.width+1||r.height>p.height+1;}));assert.equal(overshoot,false);
   await page.locator('.key-toggle').click();assert.equal(await page.locator('.keyboard').count(),0);assert.equal(await page.evaluate(()=>session().overlay),false);
   checks.push(`Flush edges, entirely hidden docks, full keyboard and edge taps at ${v.w}×${v.h}, density ${v.dpr}`);
   if(v.w===734)await page.screenshot({path:path.join(root,'test-results/layout-016-desktop.png')});
  }
  await context.close();
 }
 assert.deepEqual(errors,[]);for(const check of checks)console.log('PASS '+check);
 fs.writeFileSync(path.join(root,'test-results/viewport-016.json'),JSON.stringify({mode:'Headless actual phone UI, synthetic bridge and insets; no device or host input',checks,errors},null,2));
 }finally{await browser.close();}})().catch(e=>{console.error(e);process.exitCode=1;});
