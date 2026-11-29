// Local, headless rendering only. npm install playwright, or set NODE_PATH to
// the bundled runtime. Optional BIRD_BROWSER selects a Chromium executable.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const {chromium} = require('playwright');

(async () => {
  const root = path.resolve(__dirname, '..');
  // Release acceptance can exercise the actual APK's extracted assets, so a
  // passing source fixture cannot accidentally approve an older binary.
  const assetRoot = process.env.BIRD_ASSET_ROOT || path.join(root, 'ui');
  const design = JSON.parse(fs.readFileSync(path.join(root, 'ui/birdseye.json'), 'utf8'));
  const browser = await chromium.launch({headless: true,
    ...(process.env.BIRD_BROWSER ? {executablePath: process.env.BIRD_BROWSER} : {})});
  let checks = 0;
  const check = (value, message) => { assert.ok(value, message); checks++; };
  try {
    const page = await browser.newPage({viewport: {width: 960, height: 540}});
    const errors = [], requests = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('request', request => requests.push(request.url()));
    await page.setContent('<style>html,body{margin:0;height:100%}#mount{height:100%;width:340px}</style><button id="outside">Outside</button><main id="mount"></main>');
    await page.addStyleTag({content: fs.readFileSync(path.join(assetRoot, 'birdseye-row.css'), 'utf8')});
    await page.addScriptTag({content: fs.readFileSync(path.join(assetRoot, 'birdseye-row.js'), 'utf8')});
    await page.evaluate(design => {
      window.time = 1000; window.calls = [];
      window.hosts = [
        {id: 'online', name: 'Host-A', online: true, allowed: true,
          hostVersion: '1.0.26+actual-build', hostBuild: 'actual-build',
          presence: {receivedAt: 1000, viewers: [{}, {}], controller: 'test',
            activity: {kind: 'codex', connected: true, persistent: true, transferring: true}},
          local: {verified: true}},
        {id: 'offline', name: 'Workstation-1', online: false, hostVersion: '1.0.21',
          presence: {receivedAt: 1000, viewers: [], activity: {kind: 'codex', connected: true, persistent: true}}, local: {verified: true}},
        {id: 'unknown', name: '<img src=x onerror="window.exposed=true">', hostVersion: null},
        {id: 'zero', name: 'HPClanker', online: true, presence: {receivedAt: 1000, viewers: []}},
        {id: 'blocked', name: 'Review required', online: true, allowed: false, local: {verified: true}},
        {id: 'uncertified', name: 'Certificate review', online: true, reviewRequired: true, local: {verified: true}}
      ];
      window.panel = BirdEyeRows.mount(document.querySelector('#mount'), {design, timers: false,
        now: () => window.time, onOpen: h => calls.push('open:' + h.id),
        onViewers: h => calls.push('viewers:' + h.id)});
      panel.update(hosts);
    }, design);
    const row = id => page.locator('.bird-row[data-host="' + id + '"]');
    check(await row('online').locator('.bird-version').innerText() === 'v1.0.26', 'compact reported version');
    check((await row('online').locator('.bird-machine').getAttribute('title')).includes('actual-build'), 'full version/build remains available');
    check(await row('offline').locator('.bird-version').innerText() === 'Last 1.0.21', 'offline version explicitly historical');
    check(await row('unknown').locator('.bird-version').innerText() === design.labels.unknownVersion, 'unreported version is unknown');
    check(await row('online').locator('.bird-viewers text').textContent() === '2', 'fresh viewer count');
    check(await row('zero').locator('.bird-viewers text').textContent() === '0', 'observed empty viewers is zero');
    check(await row('offline').locator('.bird-viewers text').textContent() === '—', 'offline count is unavailable');
    check(await row('unknown').locator('.bird-viewers text').textContent() === '—', 'unreported count is unavailable');
    check(await row('online').locator('.bird-activity').evaluate(e => e.classList.contains('active')), 'fresh persistent Codex glow');
    check(!await row('offline').locator('.bird-activity').evaluate(e => e.classList.contains('active')), 'offline activity cleared');
    check(await row('online').locator('.bird-local').innerText() === 'LAN', 'verified local route');
    for (const id of ['offline','unknown','blocked','uncertified'])
      check(await row(id).locator('.bird-local').innerText() === '', 'no invented LAN: ' + id);
    await row('online').locator('.bird-viewers').click();
    check(JSON.stringify(await page.evaluate(() => calls)) === '["viewers:online"]', 'Eye inspects without opening desktop');
    await row('online').locator('.bird-machine').click();
    check((await page.evaluate(() => calls)).at(-1) === 'open:online', 'machine action remains separate');
    check(await page.locator('button button').count() === 0, 'no nested controls for TV focus');
    check(await row('unknown').locator('.bird-name').innerText() === '<img src=x onerror="window.exposed=true">', 'host strings rendered as text');
    check(await page.evaluate(() => !window.exposed), 'untrusted host name cannot execute');
    check(requests.length === 0, 'renderer performs no probes or asset requests');
    await page.evaluate(() => { time = 21001; panel.refresh(); });
    check(await row('online').locator('.bird-viewers text').textContent() === '—', 'cached presence ages out after twenty seconds');
    check(!await row('online').locator('.bird-activity').evaluate(e => e.classList.contains('active')), 'stale Codex glow removed');
    check(await row('online').locator('.bird-transfer').isHidden(), 'stale transfer removed');
    await page.evaluate(() => { panel.update(hosts); });
    check(await row('online').locator('.bird-viewers text').textContent() === '—', 'inventory republish does not refresh presence');
    await page.evaluate(() => { hosts[0].presence.receivedAt = time; panel.update(hosts); });
    await row('online').locator('.bird-viewers').focus();
    await page.evaluate(() => { panel.update([...hosts].reverse()); });
    check(await page.evaluate(() => document.activeElement.dataset.key) === 'bird-viewers-online', 'focused row survives reorder');
    await page.locator('#outside').focus();
    await page.evaluate(() => panel.refresh());
    check(await page.evaluate(() => document.activeElement.id) === 'outside', 'refresh never steals outside focus');
    await page.locator('.bird-eye>input').fill('Pocket');
    check(await page.locator('.bird-row:visible').count() === 1, 'search filters without replacing rows');
    await page.locator('.bird-eye>input').fill('');
    await page.evaluate(() => { hosts[0].online = false; panel.update(hosts); });
    check(await row('online').locator('.bird-notice').getAttribute('data-kind') === 'reconnecting', 'observed disconnect shows notification');
    await page.evaluate(() => { time += 30001; panel.refresh(); });
    check(await row('online').locator('.bird-notice').getAttribute('data-kind') === '', 'disconnect notification expires');
    await page.evaluate(() => { panel.error('Refresh unavailable'); panel.update(hosts); });
    check(await row('online').locator('.bird-notice').getAttribute('data-kind') === '', 'error reset does not invent a disconnect');
    check(await row('blocked').locator('.bird-notice').getAttribute('data-kind') === 'attention', 'blocked access visible');
    check(await row('uncertified').locator('.bird-notice').getAttribute('data-kind') === 'attention', 'certificate review visible');
    check(await page.evaluate(() => { try {panel.update([hosts[0],hosts[0]]); return false;} catch {return true;} }), 'duplicate inventory ids rejected');

    await page.evaluate(() => { hosts[0].online = true; hosts[0].presence.receivedAt = time; panel.update(hosts); });
    await page.emulateMedia({reducedMotion: 'reduce'});
    check(await row('online').locator('.bird-transfer').evaluate(e => getComputedStyle(e, '::after').animationName) === 'none', 'reduced motion uses steady transfer');
    const output = path.join(root, 'test-results', 'birdseye-web'); fs.mkdirSync(output, {recursive: true});
    for (const theme of ['light','dark']) {
      await page.evaluate(theme => panel.theme(theme), theme);
      for (const width of [180,275,390,620,960,1710]) {
        await page.evaluate(width => { document.querySelector('#mount').style.width = width + 'px'; }, width);
        const bounds = await row('online').evaluate(e => ({height: e.getBoundingClientRect().height, width: e.getBoundingClientRect().width,
          nameWidth:e.querySelector('.bird-name').getBoundingClientRect().width,
          cells: [...e.children].map(c => ({width:c.getBoundingClientRect().width, height:c.getBoundingClientRect().height, right:c.getBoundingClientRect().right})), right:e.getBoundingClientRect().right}));
        check(bounds.cells.length === 7 && bounds.height >= design.rowHeight && bounds.nameWidth>=80 && bounds.cells.slice(0,6).every(cell=>cell.height>=44), 'responsive machine row keeps its name and original indicator targets visible ' + theme + width);
        check(bounds.cells.every(c => c.right <= bounds.right + 0.1), 'no horizontal overflow ' + theme + width);
        check(width<=620 ? bounds.cells.slice(2,6).every(cell=>cell.width>=44) : bounds.cells[2].width === design.columns[2].width && bounds.cells[3].width === design.columns[3].width, 'reserved Eye/activity targets adapt to compact and wide panes ' + theme + width);
        await page.locator('#mount').screenshot({path:path.join(output, theme + '-' + width + '.png')});
      }
    }
    await page.evaluate(design => {
      panel.dispose();
      const pixel='data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j9ZkAAAAASUVORK5CYII=';
      panel=BirdEyeRows.mount(document.querySelector('#mount'),{design,timers:false,now:()=>time,
        icons:{codex:pixel,cli:pixel,androidOverlay:pixel},onActivity:()=>{}});
      hosts[0].online=true;hosts[0].presence.receivedAt=time;
      hosts[0].presence.activity={kind:'codex',platform:'android',connected:true,persistent:true};
      panel.update(hosts);
    },design);
    check(await row('online').locator('.bird-activity img').count() === 2, 'Android interaction is a separate layer over the Codex mark');
    check(await row('online').locator('.bird-android-overlay').evaluate(e => getComputedStyle(e).position) === 'absolute', 'Android layer does not shift the activity column');
    check(await row('unknown').locator('.bird-notice').isDisabled(), 'empty notice adds no TV focus stop');
    check(await row('unknown').locator('.bird-local').isDisabled(), 'unverified LAN adds no TV focus stop');
    check(await row('unknown').locator('.bird-activity').isDisabled(), 'empty activity adds no TV focus stop');
    check(await row('unknown').locator('.bird-viewers').isEnabled(), 'unavailable viewer details remain independently selectable');
    await row('online').locator('.bird-viewers').focus();
    await page.evaluate(()=>{
      const mark=document.querySelector('.bird-activity img').getAttribute('src')+'#light';
      document.querySelector('[data-key="bird-search"]').value='Host-A';
      window.savedThemeTarget=document.activeElement;
      panel.theme('light',{codex:mark,cli:mark,androidOverlay:mark});
    });
    check((await row('online').locator('.bird-activity img').first().getAttribute('src')).endsWith('#light'), 'in-place theme change replaces the actual badge asset');
    check(await page.evaluate(()=>document.activeElement===savedThemeTarget&&document.querySelector('[data-key="bird-search"]').value==='Host-A'), 'in-place theme change retains focused row control and search');
    await page.evaluate(()=>{hosts[0].presence.activity={kind:'cli',connected:true,persistent:false};panel.update(hosts);});
    check(await row('online').locator('.bird-activity img').count() === 1 && !await row('online').locator('.bird-activity').evaluate(e=>e.classList.contains('active')), 'CLI uses one unmodified mark without Codex glow or Android overlay');
    check(requests.every(url => !/^https?:|^wss?:/i.test(url)), 'local badge rendering performs no external requests');
    await page.evaluate(()=>{
      document.querySelector('[data-key="bird-search"]').value='';calls=[];
      window.recentHosts=[{id:'newest',name:'Z newest',online:false,recentActivityAt:'2026-11-09T10:30:00Z',recentTriggers:[
        {kind:'mcp-live-view',at:'2026-11-09T10:30:00Z',actor:{name:'<img src=x onerror="window.exposed=true">'}},
        {kind:'cli-live-view',at:'2026-11-09T10:25:00Z',actor:{name:'Fixture CLI'}},
        {kind:'controller-changed',at:'2026-11-09T10:20:00Z'},{kind:'host-online',at:'2026-11-09T10:10:00Z'}]},
        {id:'older',name:'A older',recentActivityAt:'2026-11-09T10:00:00Z',recentTriggers:[]}];
      panel.update(recentHosts);
    });
    check(await page.locator('.bird-row').first().getAttribute('data-host')==='newest','Nest array order wins over name or local presence activity');
    const recent=row('newest').locator('.bird-recent');await recent.locator('summary').click();
    check(await recent.evaluate(e=>e.open)&&JSON.stringify(await page.evaluate(()=>calls))==='[]','independent history expander neither connects nor inspects viewers');
    check(await recent.locator('li').count()===3&&await recent.locator('time').first().getAttribute('datetime')==='2026-11-09T10:30:00Z','history shows all available recorded triggers and their actual timestamps');
    const recentText=await recent.innerText();
    check(recentText.includes('MCP live view started')&&recentText.includes('CLI live view started')&&!recentText.includes('Controller changed')&&await recent.locator('img').count()===0&&await page.evaluate(()=>!window.exposed),'live views are distinct escaped labels and controller changes are hidden');
    await page.evaluate(()=>{recentHosts[0].recentTriggers=Array.from({length:12},(_,i)=>({kind:'viewer-joined',at:new Date(Date.UTC(2026,10,9,10,59-i)).toISOString(),actor:{name:'Recorded actor '+i}}));panel.update(recentHosts);});
    check(await recent.locator('li').count()===10&&(await recent.innerText()).includes('Recorded actor 9')&&!(await recent.innerText()).includes('Recorded actor 10'),'history bounds a longer authorized catalog to the newest ten recorded events');
    check((await recent.innerText()).includes('(device-reported)'),'unverified historical actor is not labeled as a verified Nest account');
    await page.evaluate(()=>{recentHosts[0].recentTriggers[0].actor={name:'agent-coord',verified:true};panel.update(recentHosts);});
    check((await recent.locator('li').first().innerText()).includes('agent-coord')&&!(await recent.locator('li').first().innerText()).includes('device-reported'),'verified Nest account retains its actual username');
    await page.evaluate(()=>{recentHosts[0].recentTriggers[0]={kind:'codex-connected',at:'2026-11-09T10:30:00Z',
      actor:{name:'admin',clientKind:'codex',agentThread:'00000000-0000-4000-8000-000000000045'}};panel.update(recentHosts);});
    check((await recent.locator('li').first().innerText()).includes('00000000-0000-4000-8000-000000000045')&&
      !(await recent.locator('li').first().innerText()).includes('admin'),'Codex history attributes an event to its chat ID');
    await page.evaluate(()=>{
      const events=Array.from({length:54},(_,i)=>({kind:'codex-tool',at:new Date(Date.UTC(2026,10,9,10,59-i)).toISOString(),
        source:'cli',tool:'status-'+i,id:'00000000-0000-4000-8000-'+String(i).padStart(12,'0')}));
      panel.update(recentHosts,events);
    });
    const codexHistory=page.locator('.bird-codex-recent');
    await codexHistory.locator('summary').click();
    check(await codexHistory.locator('li').count()===50 && (await codexHistory.locator('li').last().innerText()).includes('status-49'),
      'Codex history renders the newest fifty recorded tools in order');
    await recent.locator('summary').focus();await page.evaluate(()=>{window.savedRecent=document.activeElement;panel.update([recentHosts[1],recentHosts[0]]);});
    check(await recent.evaluate(e=>e.open)&&await page.evaluate(()=>document.activeElement===savedRecent),'history remains expanded and its exact expander retains focus after refresh and reorder');
    check(await row('older').locator('.bird-triggers').textContent()==='No recorded activity','legacy or empty history is explicit and does not invent a trigger');
    await page.evaluate(design=>{panel.dispose();panel=BirdEyeRows.mount(document.querySelector('#mount'),{design,timers:false,now:()=>time});panel.update(recentHosts);},design);
    check(await page.locator('.bird-row').first().getAttribute('data-host')==='newest','a fresh client receives the same authoritative recorded order without local activity memory');
    check(errors.length === 0, 'no browser errors');
    await page.evaluate(() => panel.dispose());
    check(await page.locator('.bird-eye').count() === 0, 'dispose releases the component');
    console.log(JSON.stringify({passed: checks, browserErrors: errors.length, networkRequests: requests.filter(url=>/^https?:|^wss?:/i.test(url)).length}));
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
