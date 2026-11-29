const assert = require('node:assert/strict');
const path = require('node:path');
const {pathToFileURL} = require('node:url');
const {chromium} = require(process.env.BIRD_PLAYWRIGHT_MODULE || path.join(process.env.USERPROFILE,
    '.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright'));

(async () => {
    const browser = await chromium.launch({channel:'msedge',headless:true});
    try {
        const page = await browser.newPage({viewport:{width:390,height:844},hasTouch:true,isMobile:true});
        const errors = [];
        page.on('pageerror', error => errors.push(error.message));
        await page.addInitScript(() => {
            window.sent = [];
            window.BiRD = {send: raw => sent.push(JSON.parse(raw))};
        });
        await page.goto(pathToFileURL(path.join(__dirname,'../assets/app.html')).href);
        await page.evaluate(()=>receive('nestSetup',{relay:'wss://setup.example.test/relay'}));
        assert.equal(await page.locator('#nest-url').inputValue(),'wss://setup.example.test/relay');
        await page.locator('#nest-url').fill('wss://manual.example.test/relay');
        await page.evaluate(()=>receive('nestSetup',{relay:'wss://another.example.test/relay'}));
        assert.equal(await page.locator('#nest-url').inputValue(),'wss://manual.example.test/relay');
        assert.equal(await page.evaluate(()=>sent.some(message=>message.action==='login')),false);
        await page.evaluate(() => {
            receive('ready',{version:'0.1.23'});
            receive('restoring',{url:'wss://nest.example.test/relay',username:'demo'});
            receive('signedIn',{username:'demo',role:'User'});
            receive('inventoryError',{});
        });
        const toggle = page.getByRole('button',{name:'BiRD menu'});
        const menu = page.getByRole('group',{name:'BiRD actions'});
        const back = () => page.evaluate(() => window.back());
        const logoutCount = () => page.evaluate(() => sent.filter(event => event.action === 'logout').length);
        assert.equal(await page.locator('footer').count(),0);
        assert.ok(await toggle.isVisible());
        assert.ok((await toggle.boundingBox()).x < 40);
        await toggle.click();
        for (const item of ['Updates','Connect to Android TV','Sign out','About'])
            assert.ok(await menu.getByRole('button',{name:item,exact:true}).isVisible());
        await back();
        assert.equal(await menu.isVisible(),false);
        assert.equal(await toggle.getAttribute('aria-expanded'),'false');
        assert.equal(await logoutCount(),0);

        await toggle.click();
        await menu.getByRole('button',{name:'About'}).click();
        assert.match(await page.getByRole('dialog',{name:'About BiRD Watcher'}).innerText(),/0\.1\.23/);
        await back();
        await toggle.click();
        await menu.getByRole('button',{name:'Updates'}).click();
        assert.match(await page.getByRole('dialog',{name:'BiRD Watcher updates'}).innerText(),/0\.1\.23/);
        await back();

        await toggle.click();
        await menu.getByRole('button',{name:'Connect to Android TV'}).click();
        const tv = page.getByRole('dialog',{name:'Connect to Android TV'});
        assert.match(await tv.innerText(),/Open the desktop/);
        assert.equal(await tv.locator('input').count(),0);
        await page.evaluate(()=>{app.active='workstation';Object.assign(session(),{name:'Office PC',open:true});
            receive('tv-cast',{state:'closed',targets:[]});});
        assert.match(await tv.innerText(),/Searching for Perch/);
        await page.evaluate(()=>receive('tv-cast',{state:'closed',targets:[{id:'nearby',name:'Living room TV'}]}));
        await page.getByRole('dialog',{name:'Do you want to cast Office PC?'}).getByRole('button',{name:'Cast',exact:true}).click();
        assert.deepEqual(await page.evaluate(()=>sent.filter(event=>event.action==='tv-cast-start').at(-1)),
            {action:'tv-cast-start',id:'workstation',receiver:'nearby'});
        await page.evaluate(()=>receive('tv-cast',{state:'linked',id:'cast-1',machine:'workstation',targets:[{id:'nearby',name:'Living room TV'}]}));
        await toggle.click();
        await menu.getByRole('button',{name:'Connect to Android TV'}).click();
        await page.getByRole('dialog',{name:'Disconnect Office PC from the TV?'}).getByRole('button',{name:'Disconnect',exact:true}).click();
        assert.deepEqual(await page.evaluate(()=>sent.filter(event=>event.action==='tv-cast-close').at(-1)),
            {action:'tv-cast-close',castId:'cast-1',id:'workstation'});
        assert(!(await page.evaluate(()=>sent.some(event=>event.action==='tv-link-join'))));
        await page.evaluate(()=>receive('tv-cast',{state:'closed',targets:[]}));

        const beginSignOut = async () => {
            await toggle.click();
            await menu.getByRole('button',{name:'Sign out'}).click();
            return page.getByRole('dialog',{name:'Sign out of BiRD Watcher'});
        };
        assert.ok(await (await beginSignOut()).isVisible());
        await back();
        assert.equal(await logoutCount(),0);
        await (await beginSignOut()).getByRole('button',{name:'Cancel'}).click();
        assert.equal(await logoutCount(),0);
        await (await beginSignOut()).getByRole('button',{name:'Sign out'}).click();
        assert.equal(await logoutCount(),1);
        await page.evaluate(() => receive('reauthRequired',{url:'wss://nest.example.test/relay',username:'demo',message:'Nest requires you to sign in again.'}));
        assert.equal(await page.locator('#username').inputValue(),'demo');
        assert.equal(await page.locator('#nest-url').inputValue(),'wss://nest.example.test/relay');
        await back();
        assert.equal(await logoutCount(),1);
        await page.evaluate(() => receive('signedIn',{username:'operator',role:'Admin'}));
        await toggle.click();
        await menu.getByRole('button',{name:'Install on Android TV'}).click();
        const installer=page.getByRole('dialog',{name:'Install on Android TV'});
        const tvAddress=installer.getByLabel('TV IP address');
        await tvAddress.fill('192.168.1.60');
        await page.evaluate(() => receive('tv-install',{state:'choose',targets:[]}));
        assert.equal(await tvAddress.inputValue(),'192.168.1.60');
        await installer.getByRole('button',{name:'Find TV with Wireless debugging'}).click();
        assert.deepEqual(await page.evaluate(() => sent.filter(event => event.action.startsWith('tv-install-')).at(-1)),
            {action:'tv-install-select-address',address:'192.168.1.60',id:''});
        await installer.getByRole('button',{name:'Install using USB debugging'}).click();
        assert.deepEqual(await page.evaluate(() => sent.filter(event => event.action.startsWith('tv-install-')).at(-1)),
            {action:'tv-install-direct',address:'192.168.1.60',id:''});
        await page.evaluate(() => receive('tv-install',{state:'choose',message:'Could not connect on port 5555.',targets:[]}));
        assert.equal(await tvAddress.inputValue(),'192.168.1.60');
        assert.match(await installer.getByRole('status').innerText(),/Could not connect on port 5555/);
        await page.evaluate(() => receive('tv-install',{state:'choose',targets:[
            {id:'living-room',name:'Living room TV',address:'192.168.1.50'},
            {id:'office',name:'Office TV',address:'192.168.1.51'}
        ]}));
        await installer.getByRole('button',{name:/Living room TV/}).click();
        assert.deepEqual(await page.evaluate(() => sent.filter(event => event.action === 'tv-install-select').at(-1)),
            {action:'tv-install-select',id:'living-room'});
        await page.evaluate(() => receive('tv-install',{state:'pair',selected:'living-room',name:'Living room TV',pairReady:false}));
        assert.equal(await installer.getByRole('button',{name:'Pair and install'}).isEnabled(),false);
        await page.evaluate(() => receive('tv-install',{state:'pair',selected:'living-room',name:'Living room TV',pairReady:true}));
        await installer.getByLabel('Pairing code').fill('123456');
        await installer.getByRole('button',{name:'Pair and install'}).click();
        assert.deepEqual(await page.evaluate(() => sent.filter(event => event.action === 'tv-install-start')),
            [{action:'tv-install-start',id:'living-room',code:'123456'}]);
        assert.equal(await installer.getByLabel('Pairing code').count(),0);
        await page.evaluate(() => receive('tv-install',{state:'installed',message:'BiRD Watcher TV 0.1.8 is installed.'}));
        assert.match(await installer.getByRole('status').innerText(),/0\.1\.8 is installed/);
        await page.evaluate(() => receive('tv-install',{state:'ready',selected:'living-room',name:'Living room TV',remembered:true}));
        assert.equal(await installer.getByLabel('Pairing code').count(),0);
        await installer.getByRole('button',{name:'Install update'}).click();
        assert.deepEqual(await page.evaluate(()=>sent.filter(event=>event.action==='tv-install-start').at(-1)),
            {action:'tv-install-start',id:'living-room',code:''});
        await back();
        assert.equal(await installer.isVisible(),false);
        assert.equal(await logoutCount(),1);

        await page.setViewportSize({width:900,height:420});
        await page.evaluate(() => {sent=[];receive('resumeUI',{tabs:[{id:'a',name:'Studio'},{id:'b',name:'Office & Lab'}],active:'a',screen:'desktop'});});
        assert.equal(await page.getByRole('button',{name:'Cast Studio'}).count(),0);
        const targets=[{id:'tv-a',name:'Living Room TV'},{id:'tv-b',name:'Office TV'}];
        await page.evaluate(targets => receive('tv-cast',{state:'closed',targets}),targets);
        assert.ok(await page.getByRole('button',{name:'Cast Studio'}).isVisible());
        assert.ok(await page.getByRole('button',{name:'Cast Office & Lab'}).isVisible());
        await page.getByRole('button',{name:'Cast Office & Lab'}).tap();
        let confirm=page.getByRole('dialog',{name:'Do you want to cast Office & Lab?'});
        assert.equal(await page.evaluate(() => sent.filter(e=>e.action==='tv-cast-start').length),0);
        await confirm.getByLabel('Android TV').selectOption('tv-b');
        await confirm.getByRole('button',{name:'Cast',exact:true}).click();
        assert.deepEqual(await page.evaluate(() => sent.filter(e=>e.action==='tv-cast-start').at(-1)),
            {action:'tv-cast-start',id:'b',receiver:'tv-b'});
        await page.evaluate(targets=>{
            receive('tv-cast',{state:'linked',id:'cast-1',machine:'b',targets});
            receive('opened',{id:'b',name:'Office & Lab',screen:'desktop'});
        },targets);
        const dock=page.locator('.dock.right');
        assert.equal(await dock.getByRole('button',{name:'Full Screen'}).isVisible(),false);
        assert.ok(await dock.getByRole('button',{name:'Disconnect cast'}).isVisible());
        await dock.getByRole('button',{name:'Disconnect cast'}).tap();
        confirm=page.getByRole('dialog',{name:'Disconnect Office & Lab from the TV?'});
        await confirm.getByRole('button',{name:'Cancel'}).click();
        assert.equal(await page.evaluate(() => sent.filter(e=>e.action==='tv-cast-close').length),0);
        await dock.getByRole('button',{name:'Disconnect cast'}).click();
        await confirm.getByRole('button',{name:'Disconnect',exact:true}).click();
        assert.deepEqual(await page.evaluate(() => sent.filter(e=>e.action==='tv-cast-close').at(-1)),
            {action:'tv-cast-close',id:'b',castId:'cast-1'});
        await page.evaluate(() => receive('tv-cast',{state:'closed',targets:[]}));
        assert.ok(await dock.getByRole('button',{name:'Full Screen'}).isVisible());
        assert.equal(await page.locator('[data-cast-tab]').count(),0);
        assert.deepEqual(errors,[]);
        console.log('Watcher menu, native Back, sign-out confirmation, retained account, TV install and per-tab Cast UI passed.');
    } finally { await browser.close(); }
})().catch(error => {console.error(error);process.exitCode=1;});
