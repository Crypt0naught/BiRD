const assert = require('assert/strict');

module.exports = async function checkCodexHeader(page, screenshot) {
  const events = Array.from({length:54}, (_, index) => ({
    kind:'codex-tool', source:index % 2 ? 'cli' : 'mcp', tool:index % 2 ? 'status' : 'bird_snapshot',
    id:'00000000-0000-4000-8000-' + String(index).padStart(12,'0'),
    at:new Date(Date.UTC(2026,10,9,10,30,-index)).toISOString(),
    actor:{name:'Registered worker',clientKind:'codex',verified:true},
    command:'PRIVATE_ARGUMENT',token:'PRIVATE_TOKEN'
  }));
  const nest = {kind:'codex-tool',source:'mcp',tool:'bird_inbox',id:'00000000-0000-4000-8000-000000000999',at:'2026-11-09T10:31:00Z'};
  await page.evaluate(({events,nest}) => {
    receive('signedOut',{});
    receive('machines',{items:[{id:'activity-fixture',name:'Workstation',online:false,recentCodexTriggers:events,
      recentTriggers:[{kind:'viewer-joined',at:'2026-11-09T10:32:00Z'},events[0]]}],recentCodexTriggers:[nest,{...events[0],at:'2026-11-09T10:32:00Z'}]});
    receive('signedIn',{username:'Header fixture',role:'User'});
    sent=[];
  },{events,nest});
  const header = page.locator('.bird-codex-header');
  const details = header.locator('details');
  assert.equal(await header.count(),1);
  assert.match(await header.locator('.bird-codex-latest').textContent(),/^Nest · MCP · bird_inbox/);
  assert.equal(await details.evaluate(element=>element.open),false);
  assert(await header.boundingBox().then(async box=>box.y < (await page.locator('.bird-list').boundingBox()).y));
  await details.locator('summary').click();
  assert.equal(await details.locator('li').count(),50);
  const labels = await details.locator('li').allTextContents();
  assert(labels.every(label=>/MCP · bird_|CLI · status/.test(label)));
  assert(labels.slice(1).every(label=>label.startsWith('Workstation · ')));
  assert(!labels.join(' ').includes('Viewer joined'));
  assert(!labels.join(' ').includes('PRIVATE_'));
  assert.match(await page.locator('.bird-row .bird-recent').textContent(),/MCP · bird_snapshot/);
  assert.equal(await details.locator('li').filter({hasText:'bird_snapshot'}).count(),25);
  assert.deepEqual(await page.evaluate(()=>sent),[]);
  assert(!await page.evaluate(events=>JSON.stringify(BirdEyeNative.recentTriggers(events,true)).includes('PRIVATE_'),events));
  const list = details.locator('ul');
  if(await list.evaluate(element=>element.scrollHeight>element.clientHeight)){
    await list.focus();
    await page.keyboard.press('ArrowDown');
    assert(await list.evaluate(element=>element.scrollTop>0));
  }

  await details.locator('summary').focus();
  await page.evaluate(()=>{
    window.codexSummary=document.activeElement;
    receive('machines',{items:app.machines,recentCodexTriggers:app.recentCodexTriggers});
  });
  assert(await details.evaluate(element=>element.open));
  assert(await page.evaluate(()=>document.activeElement===codexSummary));
  assert.equal(await details.locator('li').count(),50);
  if(screenshot)await page.screenshot({path:screenshot});
  await page.evaluate(nest=>receive('machines',{items:app.machines,recentCodexTriggers:[
    {...nest,tool:'bird_send',at:'2026-11-09T10:31:00.0000001Z',id:'00000000-0000-4000-8000-000000000998'},
    {...nest,tool:'bird_register',at:'2026-11-09T10:31:00.0000002Z'}
  ]}),nest);
  assert.match(await header.locator('.bird-codex-latest').textContent(),/MCP · bird_register/);
  await page.evaluate(nest=>receive('machines',{items:[],recentCodexTriggers:[{...nest,tool:'bird_custody',machineName:'Build runner'}]}),nest);
  assert.match(await header.locator('.bird-codex-latest').textContent(),/^Build runner · MCP · bird_custody/);
  assert.match((await details.locator('li').allTextContents())[0],/^Build runner · MCP · bird_custody/);

  await page.evaluate(()=>{
    receive('signedOut',{});
    receive('machines',{items:[],recentCodexTriggers:[]});
    receive('signedIn',{username:'Second fixture',role:'User'});
  });
  assert.match(await page.locator('.bird-codex-latest').textContent(),/^No recorded Codex tool activity$/);
  await page.evaluate(nest=>receive('machines',{items:[],recentCodexTriggers:[
    {...nest,source:'viewer'},{...nest,tool:'bird_click --token PRIVATE_TOKEN'},{...nest,id:'invalid'},
    {kind:'viewer-joined',at:nest.at}
  ]}),nest);
  assert.deepEqual(await page.evaluate(()=>app.recentCodexTriggers),[]);
  assert.match(await page.locator('.bird-codex-latest').textContent(),/^No recorded Codex tool activity$/);
};
