const assert=require('node:assert/strict');
require('../ui/birdseye-native.js');
let time=10000,checks=0;
const adapter=BirdEyeNative.create({now:()=>time});
const row=(extra={})=>({id:'fixture',name:'Fixture',...extra});
const observed=(extra={})=>row({online:true,presenceRevision:1,presenceAgeMs:0,presence:{viewers:[]},...extra});
function check(name,fn){fn();checks++;console.log('PASS '+name);}
check('Profiles without observations keep online/count/local unknown',()=>{const a=adapter.adapt([row({endpoint:{direct:'private'},route:'direct',presenceKnown:true})])[0];assert(!('online'in a));assert(!a.presence);assert(!a.local);assert(!('endpoint'in a));assert(!adapter.viewers(a).available);});
check('Explicit observed zero differs from missing and null viewers',()=>{let a=adapter.adapt([observed()])[0];assert(adapter.viewers(a).available);assert.equal(adapter.viewers(a).items.length,0);for(const p of [{},{viewers:null}]){a=adapter.adapt([observed({presence:p})])[0];assert(!adapter.viewers(a).available);}});
check('Viewer count retains all eighty-five observations without truncation',()=>{const a=adapter.adapt([observed({presence:{viewers:Array.from({length:85},(_,i)=>({id:String(i),name:'Viewer',secret:'private'}))}})])[0];assert.equal(adapter.viewers(a).items.length,85);assert(!JSON.stringify(a).includes('private'));});
check('Malformed identity does not turn a known count into zero',()=>{const a=adapter.adapt([observed({presence:{viewers:[null,{},'unavailable']}})])[0];assert.equal(adapter.viewers(a).items.length,3);});
check('An empty controller object cannot color a name as controlled',()=>{const a=adapter.adapt([observed({presence:{controller:{},viewers:[]}})])[0];assert(!a.presence.controller);});
check('Native monotonic age maps to the WebView clock',()=>{adapter.reset();time=10000;const a=adapter.adapt([observed({presenceAgeMs:4000})])[0];assert.equal(a.presence.receivedAt,6000);assert(adapter.fresh(a));});
check('Cached state and a mistakenly reset age never renew a receipt',()=>{time=15000;let a=adapter.adapt([observed({presenceAgeMs:9000})])[0];assert.equal(a.presence.receivedAt,6000);time=28001;a=adapter.adapt([observed({presenceAgeMs:0})])[0];assert.equal(a.presence.receivedAt,6000);assert(!adapter.fresh(a));});
check('A new actual receipt revision refreshes presence',()=>{const a=adapter.adapt([observed({presenceRevision:2})])[0];assert.equal(a.presence.receivedAt,time);assert(adapter.fresh(a));});
check('Older out-of-order receipt revisions are unavailable',()=>{const a=adapter.adapt([observed({presenceRevision:1})])[0];assert(!a.presence);assert(!adapter.fresh(a));});
check('Offline observations suppress active presence and viewer inspection',()=>{const a=adapter.adapt([observed({online:false,presenceRevision:3})])[0];assert(!adapter.fresh(a));assert(!adapter.viewers(a).available);});
check('Unknown status stays unknown after explicit native null',()=>{const a=adapter.adapt([observed({online:null,presenceRevision:4})])[0];assert(!('online'in a));assert(!adapter.fresh(a));});
check('Invalid or missing ages and revisions cannot manufacture presence',()=>{for(const patch of [{presenceAgeMs:-1},{presenceAgeMs:NaN},{presenceAgeMs:Infinity},{presenceAgeMs:undefined},{presenceRevision:undefined},{presenceRevision:NaN}]){assert(!adapter.adapt([observed(patch)])[0].presence);}});
check('Wall-clock timestamp strings do not substitute for native receipt',()=>{const a=adapter.adapt([row({online:true,presence:{receivedAt:time,at:'2099-01-01T00:00:00Z',viewers:[]}})])[0];assert(!a.presence);});
check('Only actual boolean observations are preserved',()=>{const a=adapter.adapt([row({online:'true',allowed:1,reviewRequired:'false'})])[0];assert(!('online'in a));assert(!('allowed'in a));assert(!('reviewRequired'in a));});
check('Host build is derived only from actual host version when missing',()=>{const a=adapter.adapt([row({hostVersion:'1.0.27+actual-build',clientVersion:'99.0.0'})])[0];assert.equal(a.hostBuild,'actual-build');assert(!('clientVersion'in a));});
check('Explicit actual host metadata and verified LAN proof survive',()=>{const a=adapter.adapt([row({hostVersion:'1.0.27',hostBuild:'reported',lastCheckIn:'reported-time',local:{verified:true,description:'Verified same subnet'}})])[0];assert.equal(a.hostBuild,'reported');assert.equal(a.lastCheckIn,'reported-time');assert.equal(a.local.verified,true);});
check('Saved routes and unverified proof objects do not become LAN',()=>{for(const local of [null,{verified:false},{verified:'true'}])assert(!adapter.adapt([row({route:'direct',local})])[0].local);});
check('Explicit connected Android Codex activity retains overlay and glow inputs',()=>{const a=adapter.adapt([observed({presenceRevision:5,presence:{activity:{actor:{clientKind:'codex',interactionPlatform:'android',name:'Actor',token:'private'},connected:true,persistent:true,transferring:true}}})])[0];assert.deepEqual(a.presence.activity,{kind:'codex',connected:true,persistent:true,transferring:true,platform:'android'});assert(!JSON.stringify(a).includes('private'));});
check('CLI and Android viewer activity never acquire Codex kind',()=>{for(const [kind,actor] of [['cli',{clientKind:'cli'}],['android',{clientKind:'viewer',interactionPlatform:'android'}]]){const a=adapter.adapt([observed({presenceRevision:6,presence:{activity:{actor,connected:true}}})])[0];assert.equal(a.presence.activity.kind,kind);assert(!('persistent'in a.presence.activity));}});
check('Unknown actor metadata cannot fabricate activity',()=>{const a=adapter.adapt([observed({presenceRevision:7,presence:{activity:{actor:{name:'Codex Android'},connected:true,persistent:true}}})])[0];assert(!a.presence.activity);});
check('Actual actor thread supplies persistent Codex connection metadata',()=>{const a=adapter.adapt([observed({presenceRevision:8,presence:{activity:{actor:{clientKind:'codex',agentThread:'actual-thread'},connected:true}}})])[0];assert.equal(a.presence.activity.persistent,true);});
check('Explicit disconnected or nonpersistent reports are never overwritten',()=>{const a=adapter.adapt([observed({presenceRevision:9,presence:{activity:{actor:{clientKind:'codex',agentThread:'actual-thread'},connected:false,persistent:false}}})])[0];assert.equal(a.presence.activity.connected,false);assert.equal(a.presence.activity.persistent,false);});
check('Controller fallback retains actual Codex Android metadata',()=>{const a=adapter.adapt([observed({presenceRevision:10,presence:{controller:{id:'controller',clientKind:'codex',agentThread:'actual-thread',interactionPlatform:'android'}}})])[0];assert.deepEqual(a.presence.activity,{kind:'codex',connected:true,persistent:true,platform:'android'});});
check('An ordinary Android human controller never becomes Codex activity',()=>{const a=adapter.adapt([observed({presenceRevision:11,presence:{controller:{id:'controller',name:'Human',clientKind:'viewer',interactionPlatform:'android'}}})])[0];assert(!a.presence.activity);});
check('No duplicate or empty authorized row keys reach the renderer',()=>{assert.equal(adapter.adapt([null,row({id:''}),row(),row()]).length,1);});
check('Identity reset allows a new native projection sequence',()=>{adapter.reset();assert(adapter.fresh(adapter.adapt([observed({presenceRevision:1})])[0]));});
check('Catalog-to-wire fallback retains the actual earlier wire receipt',()=>{
 adapter.reset();time=10000;const wire=observed({presenceRevision:'wire:10'});adapter.adapt([wire]);
 time=12000;adapter.adapt([observed({presenceRevision:'catalog:11'})]);
 time=15000;const a=adapter.adapt([{...wire,presenceAgeMs:5000}])[0];assert.equal(a.presence.receivedAt,10000);assert(adapter.fresh(a));
});
check('Cached fallback cannot renew either source and same-source older reports reject',()=>{
 time=31001;let a=adapter.adapt([observed({presenceRevision:'wire:10',presenceAgeMs:0})])[0];assert.equal(a.presence.receivedAt,10000);assert(!adapter.fresh(a));
 a=adapter.adapt([observed({presenceRevision:'wire:9'})])[0];assert(!a.presence);
 a=adapter.adapt([observed({presenceRevision:'catalog:10'})])[0];assert(!a.presence);
});
check('Removing a row discards every source receipt before reappearance',()=>{
 adapter.adapt([]);time=32000;const a=adapter.adapt([observed({presenceRevision:'wire:1'})])[0];assert.equal(a.presence.receivedAt,32000);assert(adapter.fresh(a));
});
check('Dark/light CLI and Codex use the unmodified same official variant',()=>{for(const theme of ['dark','light']){const icons=BirdEyeNative.icons(theme);assert.equal(icons.codex,icons.cli);assert.equal(icons.codex,'codex-'+theme+'.png');assert.equal(icons.androidOverlay,'android-badge-overlay.svg');}});
check('Persisted Nest activity metadata survives without changing server order or live presence freshness',()=>{
 const items=adapter.adapt([row({id:'z',name:'Z latest',recentActivityAt:'2026-11-09T10:00:00Z',recentTriggers:[{kind:'codex-connected',at:'2026-11-09T10:00:00Z',actor:{id:'actor',name:'Android worker',interactionPlatform:'android',secret:'private'}}]}),row({id:'a',name:'A older'})]);
 assert.deepEqual(items.map(item=>item.id),['z','a']);assert.equal(items[0].recentActivityAt,'2026-11-09T10:00:00Z');assert.equal(items[0].recentTriggers[0].actor.interactionPlatform,'android');assert(!JSON.stringify(items).includes('private'));assert(!items[0].presence);
});
check('History retains available typed valid records without raw descriptions or commands',()=>{
 const item=adapter.adapt([row({recentTriggers:[{kind:'unknown',at:'2026-11-09T10:00:00Z',command:'private'},{kind:'host-online',at:'bad-time'},{kind:'codex-activity',at:'2026-11-09T10:00:00Z',description:'private'},{kind:'viewer-joined',at:'2026-11-09T09:00:00Z'},{kind:'transfer-started',at:'2026-11-09T08:00:00Z'}]})])[0];assert.equal(item.recentTriggers.length,3);assert(!JSON.stringify(item).includes('private'));
});
check('History distinguishes live viewing clients and drops old controller changes',()=>{
 const at='2026-11-09T10:00:00Z',kinds=['mcp-live-view','controller-changed','cli-live-view'];
 const item=adapter.adapt([row({recentTriggers:kinds.map(kind=>({kind,at}))})])[0];
 assert.deepEqual(item.recentTriggers.map(event=>event.kind),['mcp-live-view','cli-live-view']);
});
check('History retains exactly the newest ten valid events from a longer catalog',()=>{
 const events=Array.from({length:14},(_,i)=>({kind:'viewer-joined',at:new Date(Date.UTC(2026,10,9,10,59-i)).toISOString(),actor:{id:'actor-'+i,name:'Actor '+i,secret:'private'}}));
 const item=adapter.adapt([row({recentTriggers:[{kind:'unknown',at:events[0].at},...events]})])[0];
 assert.equal(item.recentTriggers.length,10);assert.deepEqual(item.recentTriggers.map(event=>event.actor.id),events.slice(0,10).map(event=>event.actor.id));assert(!JSON.stringify(item).includes('private'));
});
console.log(JSON.stringify({checks,passed:true,deviceContacted:false,networkUsed:false}));
