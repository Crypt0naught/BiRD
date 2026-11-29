// Headless real phone HTML with a stub bridge. No device, credentials or Host.
const {chromium}=require(process.env.BIRD_PLAYWRIGHT_MODULE||require('path').join(process.env.USERPROFILE,'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));
const path=require('path'),{pathToFileURL}=require('url'),assert=require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({channel:'msedge',headless:true});let checks=0;
 try{
  const page=await browser.newPage({viewport:{width:412,height:892}}),errors=[];
  page.on('pageerror',error=>errors.push(error.message));
  await page.addInitScript(()=>{window.sent=[];window.BiRD={send:raw=>sent.push(JSON.parse(raw))};});
  await page.goto(pathToFileURL(path.resolve(__dirname,'../assets/app.html')).href);
  await page.evaluate(()=>{receive('machines',{items:[{id:'a',name:'Alpha',online:true},{id:'b',name:'Beta',online:true}]});receive('signedIn',{username:'Fixture',role:'Admin'});settings('a');sent=[];});
  function check(value,label){assert(value,label);checks++;}
  const panel=page.locator('#host-update-settings');
  check(await panel.getByRole('button',{name:'Check host update',exact:true}).count()===1,'machine settings has an explicit host check');
  check(await page.evaluate(()=>sent.length)===0,'opening settings does not probe, connect or claim control');
  async function request(){await panel.getByRole('button',{name:'Check host update',exact:true}).click();return page.evaluate(()=>sent.at(-1));}
  async function reply(q,about,message=''){await page.evaluate(data=>receive('host-update',data),{id:q.id,request:q.request,about,message});}
  let q=await request();check(q.action==='host-update-check'&&q.id==='a'&&q.request,'check carries the selected machine and request identity');
  check(await panel.getByRole('button',{name:'Check host update',exact:true}).isDisabled(),'repeated clicks are suppressed while checking');
  await reply({...q,request:'stale'},{version:'99',updates:{state:4},canRequestUpdate:true});
  check(await panel.getByRole('button',{name:'Check host update',exact:true}).isDisabled(),'a stale reply cannot complete the current request');
  await reply(q,{version:'1.0.28+fixture',updates:{state:4},canRequestUpdate:true});
  check((await page.locator('.detail-grid').innerText()).includes('1.0.28')&&await page.locator('.host-build code').textContent()==='fixture','fresh version and build are aligned in machine details');
  check(await panel.getByRole('button',{name:'Update host',exact:true}).count()===1,'update can start in settings without an open desktop');
  await panel.getByRole('button',{name:'Update host',exact:true}).click();q=await page.evaluate(()=>sent.at(-1));
  check(q.action==='host-update-install'&&q.id==='a','settings sends the explicit update request for this machine');
  await page.evaluate(data=>receive('host-update',data),{id:q.id,request:q.request,about:{version:'1.0.28',updates:{state:4},canRequestUpdate:true},pending:true,message:'Waiting for controller approval…'});
  check(await panel.getByRole('button',{name:'Update host',exact:true}).isDisabled(),'waiting for approval cannot enqueue another update');
  await panel.getByRole('button',{name:'Cancel update request'}).click();
  check(await page.evaluate(()=>sent.at(-1).action==='host-update-cancel'&&sent.at(-1).id==='a'),'cancel targets only this update request');
  await reply(q,{queued:true,version:'LATE'});check(!(await panel.innerText()).includes('reconnect'),'cancelled request ignores a late reply');
  q=await request();await reply(q,{version:'1.0.28',updates:{state:4},canRequestUpdate:true});
  await panel.getByRole('button',{name:'Update host',exact:true}).click();q=await page.evaluate(()=>sent.at(-1));
  await reply(q,{queued:true,version:'1.0.28'});
  check((await panel.innerText()).includes('reconnect')&&await panel.getByRole('button',{name:'Update host',exact:true}).count()===0,'queued update explains reconnect and cannot be submitted again');
  q=await request();await reply(q,{version:'Unknown'});
  check(await panel.getByRole('button',{name:'Upgrade host',exact:true}).count()===1,'unknown older host permits an explicit upgrade');
  await page.evaluate(()=>receive('state',{id:'a',connected:false,control:false}));
  check(await panel.getByRole('button',{name:'Upgrade host',exact:true}).count()===1,'unknown host uses the same guarded maintenance flow without a desktop');
  for(const [state,text] of [[3,'up to date'],[2,'No signed'],[1,'does not support'],[5,'Could not check']]){
   q=await request();await reply(q,{version:'1.0.28',updates:{state},canRequestUpdate:true});
   check((await panel.innerText()).includes(text)&&await panel.getByRole('button',{name:'Update host',exact:true}).count()===0,'numeric wire state '+state+' has no available update');
  }
  q=await request();await reply(q,{version:'<img src=x onerror=alert(1)>',updates:{state:4},canRequestUpdate:true});
  check(await page.locator('.detail-grid img').count()===0,'Host version is displayed as text');
  q=await request();await reply(q,{version:'1.0.25+'+'abcdef0123456789'.repeat(5),updates:{state:4},canRequestUpdate:true});
  await page.locator('.host-build summary').click();
  for(const width of [320,375,412,591,768]){
   await page.setViewportSize({width,height:1000});
   const layout=await page.evaluate(()=>{const view=document.querySelector('.settings'),bounds=[...view.querySelectorAll('.card,button')].map(node=>node.getBoundingClientRect());return {fits:view.scrollWidth<=view.clientWidth+1,contained:bounds.every(rect=>rect.left>=-1&&rect.right<=innerWidth+1),columns:[...view.querySelectorAll('.detail-grid>span:nth-child(even)')].map(node=>Math.round(node.getBoundingClientRect().left))};});
   check(layout.fits&&layout.contained&&new Set(layout.columns).size===1,'cards, values and buttons align without overflow at '+width+'px');
  }
  await page.setViewportSize({width:412,height:1000});
  await page.screenshot({path:path.resolve(__dirname,'../test-results/host-update-settings.png'),fullPage:true});
  await panel.getByRole('button',{name:'Update host',exact:true}).click();
  await page.evaluate(()=>screen('birds-eye'));
  check(await page.evaluate(()=>sent.some(item=>item.action==='host-update-cancel'&&item.id==='a')),'leaving settings cancels the pending maintenance connection');
  await page.evaluate(()=>settings('a'));q=await request();
  await page.evaluate(()=>settings('b'));await reply(q,{version:'WRONG',updates:{state:4},canRequestUpdate:true});
  check(!(await panel.innerText()).includes('WRONG'),'a reply from another machine cannot populate these settings');
  check(errors.length===0,'real phone HTML has no browser errors');
  console.log(JSON.stringify({passed:checks,browserErrors:errors.length,deviceContacted:false,hostContacted:false}));
 }finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
