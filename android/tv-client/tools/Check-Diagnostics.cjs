const fs=require('fs'),path=require('path'),cp=require('child_process'),assert=require('assert/strict');
const root=path.resolve(__dirname,'..'),toolchain=process.argv[2]||process.env.BIRD_ANDROID_TOOLCHAIN;
if(!toolchain)throw Error('Pass the Android toolchain paths.json.');
const tools=JSON.parse(fs.readFileSync(toolchain,'utf8')),java=tools.Java,javac=path.join(path.dirname(java),'javac.exe'),classes=path.join(root,'test-results/policy-classes');
fs.mkdirSync(classes,{recursive:true});
cp.execFileSync(javac,['-encoding','UTF-8','-d',classes,path.join(root,'src/com/bird/watcher/tv/VideoDiagnostics.java'),path.join(__dirname,'VideoDiagnosticsCheck.java')],{stdio:'pipe',windowsHide:true});
const result=JSON.parse(cp.execFileSync(java,['-cp',classes,'com.bird.watcher.tv.VideoDiagnosticsCheck'],{encoding:'utf8',windowsHide:true}));
const keys=['schema','localId','diagnosticId','kind','phase','route','width','height','epoch','receipt','packetBytes','elapsedMs','errno','codecCode','transient','recoverable','closeCode'];
const kinds=['CONNECTED','FORMAT','STOP','EOF','TRANSPORT_EOF','TLS_CLOSED','RELAY_CLOSED','TIMEOUT','SSL','SOCKET','DECODER_STALL','CODEC','PROTOCOL','OTHER'];
for(const record of result.records){
 assert.deepEqual(Object.keys(record),keys);assert.equal(record.schema,1);assert(['UNKNOWN','DIRECT','CLOUD'].includes(record.route));assert(kinds.includes(record.kind));
 assert(record.diagnosticId===null||/^[0-9a-f]{32}$/.test(record.diagnosticId));assert.equal(typeof record.transient,'boolean');assert.equal(typeof record.recoverable,'boolean');
 for(const key of keys.filter(k=>!['diagnosticId','kind','phase','route','transient','recoverable'].includes(k)))assert(Number.isSafeInteger(record[key]),key);
 assert(!JSON.stringify(record).includes('private-fixture-secret'));
}
const report={pureJavaChecks:result.checks,serializedRecordsChecked:result.records.length,schemaKeys:keys,rawExceptionMessagesSerialized:false,privateValuesSerialized:false,ringLimit:32};
fs.writeFileSync(path.join(root,'test-results/diagnostics.json'),JSON.stringify(report,null,2));console.log('PASS '+result.checks+' pure diagnostic classification/privacy/ring checks');console.log('PASS '+result.records.length+' strict JSON schema/nonce/numeric checks');
