/* Public native observations -> shared renderer. No bridge, storage or probes. */
(function(scope){
 'use strict';
 const object=value=>value!==null&&typeof value==='object'&&!Array.isArray(value);
 const text=value=>typeof value==='string'?value:undefined;
 const boolean=value=>typeof value==='boolean'?value:undefined;
 const triggerKinds=new Set(['host-online','viewer-joined','transfer-started','codex-connected','codex-activity','codex-tool','mcp-live-view','cli-live-view']);
 function recentTriggers(raw,toolsOnly=false){
  if(!Array.isArray(raw))return [];
  const result=[];
  for(const item of raw){
   if(!object(item)||!triggerKinds.has(item.kind)||typeof item.at!=='string'||item.at.length>80||!Number.isFinite(Date.parse(item.at)))continue;
   const tool=item.kind==='codex-tool'&&['mcp','cli'].includes(item.source)&&typeof item.tool==='string'&&/^[a-z][a-z0-9_.-]{0,79}$/i.test(item.tool)&&typeof item.id==='string'&&/^[a-f0-9]{32}$/i.test(item.id.replaceAll('-',''));
   if((toolsOnly||item.kind==='codex-tool')&&!tool)continue;
   const machineName=tool&&typeof item.machineName==='string'&&item.machineName.length<=128&&!/[\x00-\x1f\x7f-\x9f]/.test(item.machineName)?item.machineName.trim():null;
   result.push({kind:item.kind,at:item.at,...(object(item.actor)?{actor:viewer(item.actor)}:{}),...(tool?{source:item.source,tool:item.tool,id:item.id}:{}),...(machineName?{machineName}:{})});
   if(result.length===(toolsOnly?50:10))break;
  }
  return result;
 }
 function viewer(raw){
  if(!object(raw))return {};
  const out={};
  for(const key of ['id','name','clientKind','interactionPlatform','version'])if(text(raw[key])!==undefined)out[key]=raw[key];
  if(typeof raw.agentThread==='string'&&/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(raw.agentThread))out.agentThread=raw.agentThread.toLowerCase();
  for(const key of ['verified','controlling'])if(boolean(raw[key])!==undefined)out[key]=raw[key];
  return out;
 }
 function activity(raw){
  if(!object(raw))return undefined;
  const actor=object(raw.actor)?raw.actor:raw;
  const candidate=actor.clientKind||raw.kind;
  const kind=candidate==='codex'||candidate==='cli'?candidate:
   candidate==='android'||actor.interactionPlatform==='android'?'android':undefined;
  if(!kind)return undefined;
  const out={kind};
  for(const key of ['connected','persistent','transferring'])if(boolean(raw[key])!==undefined)out[key]=raw[key];
  if(kind==='codex'&&out.persistent===undefined&&typeof actor.agentThread==='string'&&actor.agentThread.length>0)out.persistent=true;
  if(actor.interactionPlatform==='android'||raw.platform==='android')out.platform='android';
  return out;
 }
 function publicPresence(raw){
  const out={};
  if(Array.isArray(raw.viewers))out.viewers=raw.viewers.map(viewer);
  if(raw.controller===null)out.controller=null;
  else if(object(raw.controller)&&(text(raw.controller.id)||text(raw.controller.name)))out.controller=viewer(raw.controller);
  let report=activity(raw.activity);
  if(!report&&object(raw.controller)&&['codex','cli'].includes(raw.controller.clientKind))report=activity({actor:raw.controller,connected:true});
  if(report)out.activity=report;
  return out;
 }
 function create(options={}){
  const now=options.now||(()=>performance.now()),receipts=new Map();
  const seconds=(options.design||scope.BirdEyeDesign)?.semantics?.presenceFreshnessSeconds;
  const freshnessMs=Number.isFinite(seconds)&&seconds>0?seconds*1000:20000;
  function adapt(items){
   const stamp=now(),seen=new Set(),result=[];
   for(const raw of Array.isArray(items)?items:[]){
    if(!object(raw)||typeof raw.id!=='string'||!raw.id||seen.has(raw.id))continue;
    seen.add(raw.id);
    const model={id:raw.id,name:text(raw.name)||raw.id};
    for(const key of ['online','allowed','reviewRequired'])if(boolean(raw[key])!==undefined)model[key]=raw[key];
    for(const key of ['hostVersion','hostBuild','lastCheckIn','recentActivityAt'])if(text(raw[key])!==undefined)model[key]=raw[key];
    if(Array.isArray(raw.recentTriggers))model.recentTriggers=recentTriggers(raw.recentTriggers);
    if(Array.isArray(raw.recentCodexTriggers))model.recentCodexTriggers=recentTriggers(raw.recentCodexTriggers,true);
    if(!model.hostBuild&&model.hostVersion?.includes('+'))model.hostBuild=model.hostVersion.slice(model.hostVersion.indexOf('+')+1);
    if(object(raw.notice)&&['attention','failed','reconnecting'].includes(raw.notice.kind))model.notice={kind:raw.notice.kind,description:text(raw.notice.description)||''};
    // A selected route, saved address, certificate or account proof is not LAN proof.
    if(object(raw.local)&&raw.local.verified===true)model.local={verified:true,description:text(raw.local.description)||''};
    const rev=raw.presenceRevision,age=raw.presenceAgeMs;
    const validRev=typeof rev==='string'&&rev.length>0||Number.isSafeInteger(rev)&&rev>=0;
    if(object(raw.presence)&&validRev&&Number.isFinite(age)&&age>=0&&Number.isFinite(stamp)){
     const tagged=typeof rev==='string'?/^(wire|catalog):(\d+)$/.exec(rev):null;
     const source=tagged?tagged[1]:'default',order=tagged?Number(tagged[2]):typeof rev==='number'?rev:null;
     let sources=receipts.get(raw.id);if(!sources){sources=new Map();receipts.set(raw.id,sources);}
     let receipt=sources.get(source);
     const obsolete=receipt&&Number.isSafeInteger(order)&&Number.isSafeInteger(receipt.order)&&order<receipt.order;
     if(!obsolete){
      const observedAt=stamp-age;
      if(!receipt||receipt.revision!==rev)receipt={revision:rev,order,receivedAt:observedAt};
      else receipt.receivedAt=Math.min(receipt.receivedAt,observedAt);
      sources.set(source,receipt);
      model.presence={...publicPresence(raw.presence),receivedAt:receipt.receivedAt};
     }
    }
    result.push(model);
   }
   for(const id of receipts.keys())if(!seen.has(id))receipts.delete(id);
   return result;
  }
  function fresh(model){const age=now()-model?.presence?.receivedAt;return model?.online===true&&Number.isFinite(age)&&age>=0&&age<=freshnessMs;}
  function viewers(model){const available=fresh(model)&&Array.isArray(model?.presence?.viewers);return {available,items:available?model.presence.viewers:[]};}
  return {adapt,fresh,viewers,reset(){receipts.clear();}};
 }
 function icons(theme){const mark=theme==='light'?'codex-light.png':'codex-dark.png';return {codex:mark,cli:mark,android:'android.svg',androidOverlay:'android-badge-overlay.svg'};}
 scope.BirdEyeNative={create,icons,recentTriggers};
})(typeof window!=='undefined'?window:globalThis);
