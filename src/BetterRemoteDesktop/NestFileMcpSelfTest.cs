using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Native MCP child + disposable HTTP artifact store. Never contacts a real Nest,
// account, Host, clipboard or input endpoint. Session material is synthetic.
internal static class NestFileMcpSelfTest
{
    internal static async Task Run()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(100));var ct=deadline.Token;
        string root=Path.Combine(Path.GetTempPath(),"bird-file-mcp-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        string session=Path.Combine(root,"session.bin"),source=Path.Combine(root,"résumé-漢字-🙂.bin"),empty=Path.Combine(root,"empty.bin");
        byte[] content=Enumerable.Range(0,NestCollaborationProtocol.ChunkBytes*2+17).Select(i=>(byte)(i*31+7)).ToArray();
        File.WriteAllBytes(source,content);File.WriteAllBytes(empty,[]);
        string hash=Convert.ToHexString(SHA256.HashData(content)),emptyHash=Convert.ToHexString(SHA256.HashData(Array.Empty<byte>()));
        Guid sender=Guid.NewGuid(),recipient=Guid.NewGuid();int checks=0;
        using var fixture=new Fixture(ct);
        const string token="AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        PrivateNestFile.Write(session,new{Relay=fixture.Relay,Login=new NestLogin("file-fixture",token,DateTimeOffset.UtcNow.AddHours(1),false)},8192);
        using var child=Process.Start(Start(["mcp","--session",session]))??throw new IOException("Could not start isolated MCP child.");
        var stderr=child.StandardError.ReadToEndAsync(ct);int sequence=0;
        try
        {
            async Task<JsonElement> Rpc(string method,object parameters)
            {
                string id="file-fixture-"+ ++sequence;
                await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new{jsonrpc="2.0",id,method,@params=parameters},Wire.Json));await child.StandardInput.FlushAsync(ct);
                using var response=JsonDocument.Parse(await child.StandardOutput.ReadLineAsync(ct)??throw new IOException("MCP child exited."));
                Check(response.RootElement.GetProperty("id").GetString()==id,"native MCP preserves exact request correlation");return response.RootElement.GetProperty("result").Clone();
            }
            async Task<JsonElement> Tool(string name,object arguments)=>await Rpc("tools/call",new{name,arguments});
            static bool Failed(JsonElement result)=>result.GetProperty("isError").GetBoolean();
            static string Error(JsonElement result)=>result.GetProperty("content")[0].GetProperty("text").GetString()!;
            static JsonElement Data(JsonElement result){if(Failed(result))throw new InvalidOperationException("File tool unexpectedly failed: "+Error(result));using var doc=JsonDocument.Parse(Error(result));return doc.RootElement.Clone();}
            Dictionary<string,object?> Upload(Guid id,string? path=null,long? length=null,string? sha=null,string? job=null)
            {var args=new Dictionary<string,object?>{["agent"]=sender,["recipient"]=recipient,["id"]=id,["path"]=path??source,["length"]=length??content.Length,["sha256"]=sha??hash};if(job is not null)args["job"]=job;return args;}
            Dictionary<string,object?> Save(Guid id,string output,long? length=null,string? sha=null,string? job=null)
            {var args=new Dictionary<string,object?>{["agent"]=recipient,["id"]=id,["output"]=output,["length"]=length??content.Length,["sha256"]=sha??hash};if(job is not null)args["job"]=job;return args;}
            object Status(Guid id,Guid agent,string? job=null)=>job is null?new{agent,id}:(object)new{agent,id,job};
            async Task RejectBeforeHttp(string tool,object args,string name)
            {int before=fixture.Calls.Count;var result=await Tool(tool,args);Check(Failed(result)&&fixture.Calls.Count==before,"rejects before Nest: "+name);}
            void NoPartial(string output)=>Check(!File.Exists(output)&&!Directory.EnumerateFiles(root,Path.GetFileName(output)+".*.partial").Any(),"failed save publishes no output and cleans every owned temporary file");
            void Uncertain(JsonElement result,Guid id,string name)
            {Check(Failed(result)&&Error(result).Contains(id.ToString(),StringComparison.OrdinalIgnoreCase)&&Error(result).Contains("bird_file_status")&&Error(result).Contains("bird_message_receipt")&&!Error(result).Contains(Fixture.Secret),name+" preserves original ID/lookup guidance and hides private error text");}

            await Rpc("initialize",new{protocolVersion="2024-11-05",capabilities=new{},clientInfo=new{name="file fixture",version="1"}});
            var tools=(await Rpc("tools/list",new{})).GetProperty("tools");
            foreach(var(name,required)in new[]{("bird_local_file_info",new[]{"path"}),("bird_file_status",new[]{"agent","id"}),("bird_send_file",new[]{"agent","recipient","id","path","length","sha256"}),("bird_save_file",new[]{"agent","id","output","length","sha256"})})
            {var schema=tools.EnumerateArray().Single(tool=>tool.GetProperty("name").GetString()==name).GetProperty("inputSchema");Check(!schema.GetProperty("additionalProperties").GetBoolean()&&schema.GetProperty("required").EnumerateArray().Select(p=>p.GetString()).ToHashSet().SetEquals(required),name+" schema requires explicit identities, paths and pins with no arbitrary fields");}
            int beforeInfo=fixture.Calls.Count;var info=Data(await Tool("bird_local_file_info",new{path=source}));
            Check(info.GetProperty("length").GetInt64()==content.Length&&string.Equals(info.GetProperty("sha256").GetString(),hash,StringComparison.OrdinalIgnoreCase)&&info.GetProperty("name").GetString()==Path.GetFileName(source)&&info.GetProperty("path").GetString()==source&&!string.IsNullOrEmpty(info.GetProperty("adapterHost").GetString())&&fixture.Calls.Count==beforeInfo,"local file info identifies adapter-local Unicode path and actual length/SHA without Nest traffic");
            var emptyInfo=Data(await Tool("bird_local_file_info",new{path=empty}));Check(emptyInfo.GetProperty("length").GetInt64()==0&&string.Equals(emptyInfo.GetProperty("sha256").GetString(),emptyHash,StringComparison.OrdinalIgnoreCase),"empty local file has the real empty SHA256 pin");
            await RejectBeforeHttp("bird_local_file_info",new{path="relative.bin"},"relative local path");
            await RejectBeforeHttp("bird_local_file_info",new{path=session},"current protected Nest session");
            await RejectBeforeHttp("bird_local_file_info",new{path=source+":stream"},"alternate data stream path");
            await RejectBeforeHttp("bird_local_file_info",new{path=source+"."},"trailing-dot path alias");
            await RejectBeforeHttp("bird_local_file_info",new{path="\\\\?\\"+source},"device-prefixed path");
            await RejectBeforeHttp("bird_send_file",Upload(Guid.NewGuid(),length:content.Length+1),"changed local length pin");
            await RejectBeforeHttp("bird_send_file",Upload(Guid.NewGuid(),sha:new string('0',64)),"changed local SHA pin");
            await RejectBeforeHttp("bird_send_file",Upload(Guid.NewGuid(),length:64L*1024*1024+1),"length above64MiB");
            await RejectBeforeHttp("bird_send_file",Upload(Guid.NewGuid(),length:-1),"negative length");
            await RejectBeforeHttp("bird_send_file",Upload(Guid.NewGuid(),sha:"bad"),"malformed SHA");
            var missing=Upload(Guid.NewGuid());missing.Remove("sha256");await RejectBeforeHttp("bird_send_file",missing,"missing caller SHA pin");
            await RejectBeforeHttp("bird_send_file",Upload(Guid.Empty),"empty artifact UUID");
            await RejectBeforeHttp("bird_send_file",Upload(Guid.NewGuid(),session,1,new string('0',64)),"sending protected session file");
            var foreign=Upload(Guid.NewGuid());foreign["password"]=Fixture.Secret;await RejectBeforeHttp("bird_send_file",foreign,"foreign credential property");

            Guid uploaded=Guid.NewGuid();int before=fixture.Calls.Count;
            var sent=Data(await Tool("bird_send_file",Upload(uploaded,job:"EXISTING-SCOPE")));
            Check(sent.GetProperty("stored").GetBoolean()&&sent.GetProperty("checksumVerified").GetBoolean()&&sent.GetProperty("artifact").GetProperty("id").GetGuid()==uploaded&&sent.GetProperty("notification").GetProperty("id").GetGuid()==uploaded&&sent.GetProperty("notification").GetProperty("state").GetString()=="queued","upload success reports verified storage plus the actual correlated notice state");
            var uploadOps=fixture.Calls.Skip(before).ToArray();
            Check(uploadOps.Select(c=>c.Op).SequenceEqual(new[]{"artifact-begin","artifact-write","artifact-write","artifact-write","artifact-finish","send"}),"multichunk upload uses one begin, each chunk once, one finish and one ordinary notice");
            Check(uploadOps.All(c=>c.Id==uploaded&&c.Agent==sender&&c.JobTag=="EXISTING-SCOPE")&&uploadOps[0].Recipient==recipient&&fixture.Files[uploaded].Bytes.SequenceEqual(content)&&fixture.Notices.Count(n=>n.Id==uploaded)==1,"upload preserves exact agent, recipient, artifact UUID, scope and verified bytes");
            Check(fixture.Files[uploaded].Metadata.Name==Path.GetFileName(source),"Unicode filename survives artifact metadata without a local path leak");
            Check(fixture.Notices.Single(n=>n.Id==uploaded).Text is {} notice&&notice.Contains(hash)&&notice.Contains(uploaded.ToString())&&!notice.Contains(root),"ordinary file notice contains artifact pins without leaking the adapter source path");
            Guid slowId=Guid.NewGuid();fixture.Faults[slowId]="slow-upload";before=fixture.Calls.Count;var elapsed=Stopwatch.StartNew();
            var slow=Data(await Tool("bird_send_file",Upload(slowId)));elapsed.Stop();
            Check(elapsed.Elapsed>TimeSpan.FromSeconds(15)&&slow.GetProperty("stored").GetBoolean()&&slow.GetProperty("checksumVerified").GetBoolean()&&
                fixture.Calls.Skip(before).Select(c=>c.Op).SequenceEqual(new[]{"artifact-begin","artifact-write","artifact-write","artifact-write","artifact-finish","send"}),
                "actual MCP transfer exceeds the former15s tool deadline while each HTTP chunk remains bounded and unretried");
            Guid emptyId=Guid.NewGuid();before=fixture.Calls.Count;Data(await Tool("bird_send_file",Upload(emptyId,empty,0,emptyHash)));
            Check(fixture.Calls.Skip(before).Select(c=>c.Op).SequenceEqual(new[]{"artifact-begin","artifact-finish","send"})&&fixture.Files[emptyId].Bytes.Length==0,"empty upload completes with no phantom chunk and exactly one notice");
            foreach(Guid actor in new[]{sender,recipient})
            {before=fixture.Calls.Count;var status=Data(await Tool("bird_file_status",Status(uploaded,actor,"EXISTING-SCOPE")));Check(status.GetProperty("artifact").GetProperty("id").GetGuid()==uploaded&&fixture.Calls.Skip(before).Select(c=>c.Op).SequenceEqual(new[]{"artifact-status"})&&fixture.Calls.Skip(before).All(c=>c.Agent==actor&&c.Id==uploaded&&c.JobTag=="EXISTING-SCOPE"),"sender and recipient inspect exact-ID/scope metadata without reading or acknowledging the notice");}
            foreach(string fault in new[]{"status-id","status-participant","status-scope"})
            {Guid id=fixture.Seed(sender,recipient,content,hash,null);fixture.Faults[id]=fault;before=fixture.Calls.Count;Check(Failed(await Tool("bird_file_status",Status(id,recipient)))&&fixture.Calls.Count==before+1,"file status rejects mismatched metadata identity/scope without another RPC");}

            foreach(string fault in new[]{"begin-sender","begin-recipient","begin-id","begin-name","begin-scope","begin-cursor"})
            {Guid id=Guid.NewGuid();fixture.Faults[id]=fault;before=fixture.Calls.Count;var result=await Tool("bird_send_file",Upload(id));Uncertain(result,id,"bad remote upload identity");Check(fixture.Calls.Count==before+1&&!fixture.Notices.Any(n=>n.Id==id),"invalid upload cursor stops before chunks, finish or file notice");}
            Guid download=fixture.Seed(sender,recipient,content,hash,"REMOTE-SCOPE");string output=Path.Combine(root,"received-漢字.bin");
            before=fixture.Calls.Count;var saved=Data(await Tool("bird_save_file",Save(download,output,job:"REMOTE-SCOPE")));
            Check(saved.GetProperty("saved").GetBoolean()&&saved.GetProperty("checksumVerified").GetBoolean()&&saved.GetProperty("path").GetString()==output&&saved.GetProperty("length").GetInt64()==content.Length&&string.Equals(saved.GetProperty("sha256").GetString(),hash,StringComparison.OrdinalIgnoreCase)&&!string.IsNullOrEmpty(saved.GetProperty("adapterHost").GetString()),"save reports adapter-local verified output only after completed publication");
            Check(File.ReadAllBytes(output).SequenceEqual(content)&&fixture.Calls.Skip(before).Select(c=>c.Op).SequenceEqual(new[]{"artifact-status","artifact-read","artifact-read","artifact-read"}),"save publishes exact verified multichunk bytes using read-only artifact RPCs");
            Check(fixture.Calls.Skip(before).All(c=>c.Agent==recipient&&c.Id==download&&c.JobTag=="REMOTE-SCOPE")&&!Directory.EnumerateFiles(root,Path.GetFileName(output)+".*.partial").Any(),"save preserves exact recipient/ID/scope and removes its verified temporary file");
            before=fixture.Calls.Count;await RejectBeforeHttp("bird_save_file",Save(download,output,job:"REMOTE-SCOPE"),"existing destination cannot be overwritten");Check(File.ReadAllBytes(output).SequenceEqual(content),"no-clobber preserves existing destination bytes");
            await RejectBeforeHttp("bird_save_file",Save(download,Path.Combine(root,"bad-length.bin"),-1,job:"REMOTE-SCOPE"),"invalid save length pin");
            await RejectBeforeHttp("bird_save_file",Save(download,Path.Combine(root,"bad-sha.bin"),sha:"bad",job:"REMOTE-SCOPE"),"invalid save SHA pin");
            Guid emptyDownload=fixture.Seed(sender,recipient,[],emptyHash,null);string emptyOut=Path.Combine(root,"empty-received.bin");Data(await Tool("bird_save_file",Save(emptyDownload,emptyOut,0,emptyHash)));Check(File.Exists(emptyOut)&&new FileInfo(emptyOut).Length==0,"verified empty download creates the chosen new output");
            foreach(string fault in new[]{"status-id","status-participant","status-scope","read-identity","read-corrupt","read-truncated","read-overrun"})
            {Guid id=fixture.Seed(sender,recipient,content,hash,null);fixture.Faults[id]=fault;string failedOut=Path.Combine(root,fault+".bin");var result=await Tool("bird_save_file",Save(id,failedOut));Check(Failed(result),"save rejects "+fault);NoPartial(failedOut);}
            Guid raceId=fixture.Seed(sender,recipient,content,hash,null);string raceOut=Path.Combine(root,"race.bin");fixture.DuringRead[raceId]=()=>File.WriteAllText(raceOut,"existing winner");var raceResult=await Tool("bird_save_file",Save(raceId,raceOut));Check(Failed(raceResult)&&File.ReadAllText(raceOut)=="existing winner"&&!Directory.EnumerateFiles(root,"race.bin.*.partial").Any(),"atomic final publish cannot overwrite a destination created during download");

            foreach(string fault in new[]{"begin-lost","write-lost","finish-lost","notice-lost","finish-drop","notice-drop"})
            {Guid id=Guid.NewGuid();fixture.Faults[id]=fault;before=fixture.Calls.Count;var result=await Tool("bird_send_file",Upload(id));Uncertain(result,id,fault);var ops=fixture.Calls.Skip(before).ToArray();bool noticePhase=fault.StartsWith("notice",StringComparison.Ordinal),finishPhase=fault.StartsWith("finish",StringComparison.Ordinal);int expected=fault=="begin-lost"?1:fault=="write-lost"?2:finishPhase?5:6;Check(ops.Select(c=>c.Op).SequenceEqual(new[]{"artifact-begin","artifact-write","artifact-write","artifact-write","artifact-finish","send"}.Take(expected)),"lost response stops at its exact phase without repeating any chunk, finish or notice");var status=Data(await Tool("bird_file_status",Status(id,sender)));Check(status.GetProperty("artifact").GetProperty("complete").GetBoolean()==(finishPhase||noticePhase)&&fixture.Notices.Count(n=>n.Id==id)==(noticePhase?1:0),"explicit file status distinguishes partial/stored artifacts without inventing or resending a notice");var receipt=Data(await Tool("bird_message_receipt",new{agent=sender,id}));Check(receipt.GetProperty("deliveryState").GetString()==(noticePhase?"queued":"unknown"),"separate exact-ID notice lookup reconciles uncertain notification without acknowledging it");}
            string link=Path.Combine(root,"linked");
            try
            {
                Directory.CreateSymbolicLink(link,root);
                await RejectBeforeHttp("bird_local_file_info",new{path=Path.Combine(link,Path.GetFileName(source))},"reparse-point input path");
                await RejectBeforeHttp("bird_save_file",Save(download,Path.Combine(link,"linked-output.bin"),job:"REMOTE-SCOPE"),"reparse-point destination parent");
            }
            catch(Exception ex)when(ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception || ex is IOException && (ex.HResult&0xffff) is 1314 or 50)
            {Console.WriteLine("BLOCKED reparse-point fixture: this Windows context cannot create symbolic links.");}
            finally{if(Directory.Exists(link))Directory.Delete(link);}
            string hardlink=Path.Combine(root,"hardlinked.bin");
            if(CreateHardLink(hardlink,source,IntPtr.Zero))
            {try{await RejectBeforeHttp("bird_local_file_info",new{path=hardlink},"hard-linked source file");}finally{File.Delete(hardlink);}}
            else Console.WriteLine("BLOCKED hard-link fixture: Windows declined creation of the owned fixture link.");
            Check(fixture.Authenticated==fixture.Calls.Count&&fixture.Calls.All(c=>c.Op is "artifact-begin" or "artifact-write" or "artifact-finish" or "artifact-status" or "artifact-read" or "send" or "message-receipt"),"every network call used only isolated authenticated Nest artifact/message metadata operations");
            child.StandardInput.Close();await child.WaitForExitAsync(ct);Check(child.ExitCode==0&&string.IsNullOrWhiteSpace(await stderr),"native MCP fixture exits cleanly without Host, clipboard or input side effects");
            Console.WriteLine($"File MCP checks passed: {checks}; actual child and fake local Nest only.");
            void Check(bool value,string name){if(!value)throw new InvalidOperationException("FAILED: "+name);checks++;Console.WriteLine("PASS "+name);}
        }
        finally{if(!child.HasExited)child.Kill();await fixture.Stop();if(Directory.Exists(root))Directory.Delete(root,true);}
    }
    private static ProcessStartInfo Start(string[] args) => SelfTest.CreateSelfStartInfo(args, redirectInput: true);
    [DllImport("kernel32.dll",EntryPoint="CreateHardLinkW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]private static extern bool CreateHardLink(string path,string existing,IntPtr reserved);

    private sealed class Stored(NestAgentArtifact metadata,byte[] bytes){internal NestAgentArtifact Metadata=metadata;internal byte[] Bytes=bytes;}
    private sealed class Fixture:IDisposable
    {
        internal const string Secret="PRIVATE-REMOTE-ERROR-MUST-NOT-LEAK";
        readonly HttpListener listener=new();readonly CancellationToken ct;readonly Task server;bool stopping;
        internal string Relay{get;}internal int Authenticated;
        internal readonly ConcurrentQueue<NestCollaborationCommand> Calls=new(),Notices=new();
        internal readonly ConcurrentDictionary<Guid,Stored> Files=new();
        internal readonly ConcurrentDictionary<Guid,string> Faults=new();
        internal readonly ConcurrentDictionary<Guid,Action> DuringRead=new();
        internal Fixture(CancellationToken ct)
        {this.ct=ct;using var reserve=new TcpListener(IPAddress.Loopback,0);reserve.Start();int port=((IPEndPoint)reserve.LocalEndpoint).Port;reserve.Stop();Relay=$"ws://127.0.0.1:{port}/relay";listener.Prefixes.Add($"http://127.0.0.1:{port}/");listener.Start();server=Serve();}
        internal Guid Seed(Guid sender,Guid recipient,byte[] bytes,string hash,string? job)
        {Guid id=Guid.NewGuid();Files[id]=new(new(id,sender,recipient,"remote-漢字.bin",bytes.Length,hash,bytes.Length,true,DateTimeOffset.UtcNow.AddHours(1),job),bytes.ToArray());return id;}
        internal async Task Stop(){stopping=true;listener.Close();await server;}
        public void Dispose()=>listener.Close();
        async Task Serve()
        {
            try{while(listener.IsListening){var context=await listener.GetContextAsync().WaitAsync(ct);using var response=context.Response;
                var request=await JsonSerializer.DeserializeAsync<NestCommand>(context.Request.InputStream,Wire.Json,ct)??throw new IOException("Invalid fixture request");
                var command=request.Collaboration??throw new IOException("Expected collaboration request");Calls.Enqueue(command);
                if(request.Op=="collaboration"&&context.Request.Headers["Authorization"]=="Bearer "+new string('A',64)&&context.Request.Headers[NestCollaborationProtocol.Header]=="1")Interlocked.Increment(ref Authenticated);
                string fault=Faults.GetValueOrDefault(command.Id)??"";NestCollaborationReply reply;
                if(command.Op=="artifact-begin")Files.TryAdd(command.Id,new(new(command.Id,command.Agent,command.Recipient,command.FileName!,command.Length,command.Sha256!,0,false,DateTimeOffset.UtcNow.AddHours(1),command.JobTag),[]));
                if(command.Op=="message-receipt")reply=new("file-fixture",MessageReceipt:new(command.Id,Notices.Any(n=>n.Id==command.Id)?"queued":"unknown"));
                else if(command.Op=="send")
                {Notices.Enqueue(command);var now=DateTimeOffset.UtcNow;reply=new("file-fixture",Messages:[new(command.Id,command.Agent,"file-fixture",command.Recipient,command.Text!,"queued","",now,now,command.JobTag)]);}
                else
                {
                    var stored=Files[command.Id];
                    if(command.Op=="artifact-write"){stored.Bytes=[..stored.Bytes,..command.Data!];stored.Metadata=stored.Metadata with{Uploaded=stored.Bytes.Length};}
                    if(command.Op=="artifact-finish")stored.Metadata=stored.Metadata with{Complete=true,Uploaded=stored.Metadata.Length};
                    var metadata=stored.Metadata;byte[]? data=null;
                    if(command.Op=="artifact-read")
                    {data=stored.Bytes.Skip((int)command.Offset).Take(NestCollaborationProtocol.ChunkBytes).ToArray();if(DuringRead.TryRemove(command.Id,out var action))action();
                        if(fault=="read-corrupt"&&data.Length>0)data[0]^=0x80;
                        if(fault=="read-truncated")data=[];
                        if(fault=="read-overrun")data=new byte[NestCollaborationProtocol.ChunkBytes+1];}
                    if(command.Op=="artifact-begin")metadata=fault switch{"begin-sender"=>metadata with{Sender=Guid.NewGuid()},"begin-recipient"=>metadata with{Recipient=Guid.NewGuid()},"begin-id"=>metadata with{Id=Guid.NewGuid()},"begin-name"=>metadata with{Name="another.bin"},"begin-scope"=>metadata with{JobTag="OTHER-SCOPE"},"begin-cursor"=>metadata with{Uploaded=metadata.Length+1},_=>metadata};
                    if(command.Op=="artifact-status")metadata=fault switch{"status-id"=>metadata with{Id=Guid.NewGuid()},"status-participant"=>metadata with{Sender=Guid.NewGuid(),Recipient=Guid.NewGuid()},"status-scope"=>metadata with{JobTag="OTHER-SCOPE"},_=>metadata};
                    if(command.Op=="artifact-read"&&fault=="read-identity")metadata=metadata with{Recipient=Guid.NewGuid()};
                    reply=new("file-fixture",Artifacts:[metadata],Data:data);
                }
                response.ContentType="application/json";
                if(fault=="slow-upload"&&command.Op=="artifact-write")await Task.Delay(5200,ct);
                if(fault=="finish-drop"&&command.Op=="artifact-finish"||fault=="notice-drop"&&command.Op=="send")
                {response.ContentLength64=4096;await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"collaboration\":"),ct);response.Abort();continue;}
                if(fault=="begin-lost"&&command.Op=="artifact-begin"||fault=="write-lost"&&command.Op=="artifact-write"||fault=="finish-lost"&&command.Op=="artifact-finish"||fault=="notice-lost"&&command.Op=="send")
                {response.StatusCode=503;await JsonSerializer.SerializeAsync(response.OutputStream,new NestReply(Error:Secret),Wire.Json,ct);}
                else await JsonSerializer.SerializeAsync(response.OutputStream,new NestReply(Collaboration:reply),Wire.Json,ct);
            }}catch(HttpListenerException)when(stopping){}catch(ObjectDisposedException)when(stopping){}
        }
    }
}
