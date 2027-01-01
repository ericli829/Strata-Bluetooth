using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Security.Cryptography;

static class LinkTests
{
    // A deterministic upstream that stalls after one SSE delta until cancelled.
    sealed class Upstream : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Posts;
        public bool Recovered;
        public int Mode;
        public readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){
            if(Mode==1)return new(HttpStatusCode.Unauthorized);
            if(Mode==2)throw new HttpRequestException();
            if(request.Method==HttpMethod.Get)
                return new(HttpStatusCode.OK){Content=new StringContent("""{"data":[{"id":"test"}]}""")};
            Posts++;
            if(Mode==3)return new(HttpStatusCode.OK){Content=new StreamContent(new SplitStream(Release.Task))};
            var body=await request.Content!.ReadAsStringAsync(ct);
            if(body.Contains("followup")){
                var rows=System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(body).GetProperty("messages");
                Recovered=rows.GetArrayLength()==3 && rows[1].GetProperty("content").GetString()=="第一段🙂";
            }
            if(body.Contains("private.bin")||!body.Contains("question"))throw new InvalidDataException();
            return new(HttpStatusCode.OK){Content=new StreamContent(new Pending(Stopped))};
        }
    }
    sealed class Pending(TaskCompletionSource stopped):MemoryStream("data: {\"choices\":[{\"delta\":{\"content\":\"第一段🙂\"}}]}\n\n"u8.ToArray()){
        public override async ValueTask<int> ReadAsync(Memory<byte> data,CancellationToken token=default){
            if(Position<Length)return await base.ReadAsync(data,token);
            await Task.Delay(Timeout.Infinite,token);
            return 0;
        }
        protected override void Dispose(bool disposing){stopped.TrySetResult();base.Dispose(disposing);}
    }
    static void Assert(bool b){if(!b)throw new InvalidDataException("Unexpected protocol result");}
    static async Task HeadlessTest(CancellationToken ct){
        var runtime=new AgentRuntime(_=>{});
        var mock=new Upstream{Mode=3};
        using var admission=new CancellationTokenSource();
        AgentRuntime.Turn turn;
        using(var api=new Strata(18500,"",_=>{},mock)){
            await api.Models(ct);
            var input="""{"model":"test","desktopAgent":true,"messages":[{"role":"user","content":"question"}]}"""u8.ToArray();
            turn=runtime.Submit("local",input,api,new Files(new()),admission.Token,textPreview:true,awaitSave:true);
            admission.Cancel();
        }
        runtime.RevokePython("previous");
        Assert(!turn.PythonRevoked.IsCancellationRequested);
        runtime.RevokePython("local");
        Assert(turn.PythonRevoked.IsCancellationRequested && !turn.Token.IsCancellationRequested);
        mock.Release.TrySetResult();
        await turn.Ended.WaitAsync(ct);
        var frames=new List<string>();
        await runtime.Resume("local").Forward(0,(op,_,data)=>{
            frames.Add(op+Encoding.UTF8.GetString(data));return Task.CompletedTask;
        },ct);
        Assert(frames.SequenceEqual(["chat.accepted","chat.deltaone","chat.deltatwo","done"]));
        Assert(mock.Posts==1 && runtime.Active=="");
        runtime.Confirm("local",frames.Count-1,stored:true);
        runtime.Confirm("local",frames.Count);
        Assert(Encoding.UTF8.GetString(runtime.ReadText("local",0).Text)=="onetwo");
        runtime.Confirm("local",frames.Count,stored:true);
        try{runtime.Start("local");throw new Exception("Duplicate request admitted after delivery");}
        catch(IOException e)when(e.Message=="DUPLICATE_TURN"){}
        try{runtime.ReadText("local",0);throw new Exception("Delivered payload retained");}
        catch(IOException e)when(e.Message=="RESUME_MISSING"){}
        Assert(AgentRuntime.FailureCode(new IOException("TRANSFER_BUSY"),ct)=="TRANSFER_BUSY");
        Assert(AgentRuntime.FailureCode(new UnauthorizedAccessException(),ct)=="ACCESS_DENIED");
        Console.WriteLine("PASS agent without a transport, detached API lifetime, scoped Python revocation and replay");
    }
    static async Task PreviewTest(){
        var runtime=new AgentRuntime(_=>{});
        var t=runtime.Start("interrupted",textPreview:true);
        await t.Append("chat.reasoning",new{},"private"u8.ToArray());
        await t.Append("chat.delta",new AgentRuntime.Screenshot(new{}),"hidden image link"u8.ToArray());
        await t.Append("chat.delta",new{},Encoding.UTF8.GetBytes(new string('a',32766)));
        await t.Append("chat.executed",new{},"python code"u8.ToArray());
        await t.Append("chat.result",new{},"python output"u8.ToArray());
        await t.Append("chat.delta",new{},"中文🙂"u8.ToArray());
        await t.Append("chat.tool",new{},"approval"u8.ToArray());
        Assert(runtime.ReadText("interrupted",0) is {State:"running",Text.Length:0});
        await t.Append("done",new{},[]);
        var first=runtime.ReadText("interrupted",0);
        Assert(first.State=="tool" && first.Next==5 && first.Text.Length==32766 && first.Text.All(b=>b==97));
        var last=runtime.ReadText("interrupted",first.Next);
        Assert(last.Next==-1 && Encoding.UTF8.GetString(last.Text)=="中文🙂");
        Assert(runtime.Resume("interrupted")==t);
        try{runtime.ReadText("interrupted",-1);throw new Exception("Negative preview cursor accepted");}
        catch(InvalidDataException){}
        var partial=runtime.Start("partial",textPreview:true);
        await partial.Append("chat.delta",new{},"fragment"u8.ToArray());
        await partial.Append("error",new{code="OUTPUT_LIMIT"},[]);
        Assert(runtime.ReadText("partial",0).State=="partial");
        var internalTask=runtime.Start("checkpoint");
        await internalTask.Append("chat.delta",new{},"internal summary"u8.ToArray());
        await internalTask.Append("done",new{},[]);
        try{runtime.ReadText("checkpoint",0);throw new Exception("Undeclared preview allowed");}
        catch(IOException e)when(e.Message=="RESUME_MISSING"){}
        runtime.Clear();
        try{runtime.ReadText("partial",0);throw new Exception("Previous owner's reply retained");}
        catch(IOException e)when(e.Message=="RESUME_MISSING"){}
        Console.WriteLine("PASS text-only preview, UTF-8 paging, no approvals, no ACK, incomplete answer and unbind");
    }
    static async Task StopTest(string root,CancellationToken ct){
        var events=new System.Collections.Concurrent.ConcurrentQueue<string>();
        var store=new AgentRuntime(events.Enqueue);
        store.Contexts.Bind(Path.Combine(root,"cache"),"test",events.Enqueue);
        var mock=new Upstream();
        using var api=new Strata(18500,"",_=>{},mock);
        await api.Models(ct);
        var name=Guid.NewGuid().ToString("N");
        using var server=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        using var phone=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
        var wait=server.WaitForConnectionAsync(ct);
        await phone.ConnectAsync(ct);await wait;
        var wire=new Wire(phone,phone);
        var session=new Session(new Wire(server,server),api,new Files(new()),null,store).Run(ct);
        await wire.Send("hello","h",0,new{resume=true},[],ct);
        Assert((await wire.Read(ct)).args.GetProperty("stopAck").GetBoolean());
        async Task Start(string id){
            var first="""{"model":"test","desktopAgent":true,"conversation":"fd02dd31-bf65-42da-9ab6-b8c738c3b3f9","messages":[{"role":"user","content":"question"}]}""";
            if(id=="legacy")first=first.Replace("]}",""" ,{"role":"user","content":"followup"}]}""");
            await wire.Send("chat.start",id,0,new{},Encoding.UTF8.GetBytes(first),ct);
            Assert((await wire.Read(ct)).op=="chat.accepted");
            if(id=="legacy")Assert((await wire.Read(ct)).op=="chat.recovered");
            Assert((await wire.Read(ct)).op=="chat.delta");
            Assert(store.Active==id);
        }
        await Start("a");
        await wire.Send("chat.stop","stop1",0,new{target="a"},[],ct);
        Frame[] replies=[await wire.Read(ct),await wire.Read(ct)];
        Assert(replies.Single(f=>f.request=="a").args.GetProperty("code").GetString()=="CANCELLED");
        Assert(replies.Single(f=>f.request=="stop1").args.GetProperty("stopped").GetBoolean());
        await mock.Stopped.Task.WaitAsync(ct);
        Assert(store.Active=="" && events.Any(x=>x.Contains("已停止")) && !events.Any(x=>x.Contains("生成失败")));
        try{store.Resume("a");throw new Exception("stopped request was replayed");}
        catch(IOException e)when(e.Message=="CANCELLED"){}
        await Start("legacy");
        Assert(mock.Recovered);
        await wire.Send("cancel","legacy",0,new{},[],ct);
        Assert((await wire.Read(ct)).op=="error");
        await Start("desktop");
        Assert(await store.Stop("desktop"));
        Assert((await wire.Read(ct)).args.GetProperty("code").GetString()=="CANCELLED");
        mock.Mode=3;
        await Start("next");
        await wire.Send("chat.stop","again",0,new{target="a"},[],ct);
        Assert((await wire.Read(ct)).args.GetProperty("activeTurn").GetString()=="next");
        mock.Release.TrySetResult();
        Assert(Encoding.UTF8.GetString((await wire.Read(ct)).body)=="two");
        Assert((await wire.Read(ct)).op=="done");
        Assert(mock.Posts==4 && store.Active=="");
        phone.Dispose();
        try{await session;}catch(IOException){}
        Console.WriteLine("PASS stop ACK, upstream cancellation, legacy stop, desktop stop, stale stop and next turn");
    }
    static async Task ResumeTest(CancellationToken ct){
        var events=new System.Collections.Concurrent.ConcurrentQueue<string>();
        var store=new AgentRuntime(events.Enqueue);
        var mock=new Upstream{Mode=3};
        using var api=new Strata(18500,"",_=>{},mock);
        await api.Models(ct);
        async Task Connect(bool reconnect){
            var name=Guid.NewGuid().ToString("N");
            using var server=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            using var phone=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
            var wait=server.WaitForConnectionAsync(ct);
            await phone.ConnectAsync(ct);await wait;
            var wire=new Wire(phone,phone);
            var session=new Session(new Wire(server,server),api,new Files(new()),null,store).Run(ct);
            await wire.Send("hello","h",0,new{resume=true},[],ct);
            var hello=await wire.Read(ct);
            Assert(hello.args.GetProperty("resume").GetBoolean());
            Assert(hello.args.GetProperty("replay").GetProperty("desktopAgent").GetBoolean());
            if(!reconnect){
                var body="""{"model":"test","messages":[{"role":"user","content":"question"}]}"""u8.ToArray();
                await wire.Send("chat.part","turn1",0,new{},body,ct);
                await wire.Send("chat.commit","turn1",1,new{length=body.Length,textPreview=true},[],ct);
                Assert((await wire.Read(ct)).op=="chat.accepted");
                Assert(Encoding.UTF8.GetString((await wire.Read(ct)).body)=="one");
            }else{
                mock.Mode=2;
                await wire.Send("models.list","offline",0,new{},[],ct);
                Assert((await wire.Read(ct)).args.GetProperty("code").GetString()=="UPSTREAM_UNAVAILABLE");
                await store.Resume("turn1").Ended.WaitAsync(ct);
                await wire.Send("chat.preview","inspect",0,new{target="turn1",from=0},[],ct);
                var preview=await wire.Read(ct);
                Assert(preview.op=="done" && preview.args.GetProperty("state").GetString()=="done" &&
                    preview.args.GetProperty("next").GetInt32()==-1 && Encoding.UTF8.GetString(preview.body)=="onetwo");
                Assert(!events.Any(x=>x.Contains("手机已接收")));
                await wire.Send("chat.resume","turn1",0,new{next=2},[],ct);
                var tail=await wire.Read(ct);
                Assert(tail.seq==0 && Encoding.UTF8.GetString(tail.body)=="two");
                Assert((await wire.Read(ct)).op=="done");
                await wire.Send("chat.received","turn1",0,new{count=4},[],ct);
                // Replay a buffered batch after the proposing link is gone.
                var batch=store.Start("batch");
                var raw=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{id="write",name="pc_request_write",input="""{"path":"C:/test.txt","content":"ok"}"""});
                await batch.Append("chat.tool",new{},raw);
                await batch.Append("chat.tool",new{},raw);
                await batch.Append("done",new{},[]);
                await wire.Send("chat.resume","batch",0,new{next=1},[],ct);
                string? prior=null;
                for(int i=0;i<2;i++){
                    var call=await wire.Read(ct);
                    Assert(call.op=="chat.tool" && call.seq==i);
                    var input=System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(call.body).GetProperty("input").GetString()!;
                    var key=System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(input).GetProperty("proposal").GetString();
                    Assert(key?.Length==32 && key!=prior);
                    prior=key;
                }
                Assert((await wire.Read(ct)).op=="done");
                await wire.Send("chat.received","batch",0,new{count=4},[],ct);
                Console.WriteLine("PASS resumed batch issued independent fresh session proposals");
                await wire.Send("chat.resume","unknown",0,new{next=0},[],ct);
                Assert((await wire.Read(ct)).args.GetProperty("code").GetString()=="RESUME_MISSING");
            }
            phone.Dispose();
            try{await session;}catch(IOException){}
        }
        await Connect(false);
        Assert(!events.Any(x=>x.Contains("手机已接收")));
        mock.Release.TrySetResult();
        await Connect(true);
        Assert(mock.Posts==1 && events.Any(x=>x.Contains("手机已接收")));
        try{store.Resume("turn1");throw new Exception("Replay retained");}catch(IOException){}
        Console.WriteLine("PASS disconnect during generation, resume tail, one POST, final receipt, missing cache");
    }
    sealed class SplitStream(Task release):MemoryStream {
        int step;
        public override async ValueTask<int> ReadAsync(Memory<byte> data,CancellationToken token=default){
            if(step==1)await release.WaitAsync(token);
            if(step>=2)return 0;
            string text=step++==0?"one":"two";
            var s="data: "+System.Text.Json.JsonSerializer.Serialize(new{choices=new[]{new{delta=new{content=text}}}})+"\n\n";
            if(step==2)s+="data: [DONE]\n\n";
            return Encoding.UTF8.GetBytes(s,data.Span);
        }
    }
    public static async Task Run(string root){
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct=timeout.Token;
        await HeadlessTest(ct);
        await PreviewTest();
        await StopTest(root,ct);
        await ResumeTest(ct);
        var name=Guid.NewGuid().ToString("N");
        using var server=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        using var phone=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
        var connected=server.WaitForConnectionAsync(ct);
        await phone.ConnectAsync(ct);await connected;
        var wire=new Wire(phone,phone);
        var mock=new Upstream();
        using var api=new Strata(18500,"",_=>{},mock);
        var files=new Files(new(){["test"]=root});
        var stages=new System.Collections.Concurrent.ConcurrentQueue<string>();
        var session=new Session(new Wire(server,server),api,files,stages.Enqueue).Run(ct);
        Task Send(string op,string r,object? args=null,byte[]? body=null,int seq=0)
            =>wire.Send(op,r,seq,args??new{},body??[],ct);
        async Task<Frame> Read(string op,string r,int seq=0){
            var f=await wire.Read(ct);
            Assert(f.request==r&&f.op==op&&f.seq==seq);
            if(op!="file.chunk"&&op!="chat.delta")Assert(f.body.Length==0);
            return f;
        }
        await Send("hello","h");await Read("hello","h");
        foreach(var (mode,code) in new[]{(1,"AUTH_FAILED"),(2,"UPSTREAM_UNAVAILABLE")}){
            mock.Mode=mode;
            await Send("models.list",code);
            Assert((await Read("error",code)).args.GetProperty("code").GetString()==code);
        }
        Assert(stages.SequenceEqual(new[]{"hello_sent","ready"}));
        mock.Mode=0;
        await Send("models.list","m");
        Assert((await Read("done","m")).args.GetProperty("attachmentRoots")[0].GetString()==root);
        await Send("files.requestAccess","ask");await Read("done","ask");
        await Send("files.requestAccess","duplicate");await Read("error","duplicate");
        Assert(stages.Count(stage=>stage=="request_all_drives")==1 && files.SharedPaths().Single()==root);
        Assert(Files.Protected(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        var data=RandomNumberGenerator.GetBytes(65539);
        File.WriteAllBytes(Path.Combine(root,"private.bin"),data);
        await Send("files.roots","roots");
        var dir=(await Read("done","roots")).args.GetProperty("items")[0].GetProperty("id").GetString();
        await Send("files.list","ls",new{dir,q="private",sort="name",offset=0});
        var entry=(await Read("done","ls")).args.GetProperty("items")[0];
        var version=entry.GetProperty("version").GetString();
        var path=Path.Combine(root,"private.bin");
        await Send("file.resolve","outside",new{path=Path.GetDirectoryName(root)});
        await Read("error","outside");
        await Send("file.resolve","old",new{path,version="changed"});
        Assert((await Read("error","old")).args.GetProperty("code").GetString()=="STALE_FILE");
        await Send("file.resolve","lookup",new{path=root,query="private",offset=0});
        Assert((await Read("done","lookup")).args.GetProperty("items")[0].GetProperty("version").GetString()==version);
        await Send("file.resolve","verify",new{path,version});
        var id=(await Read("done","verify")).args.GetProperty("id").GetString();
        Assert(files.Reads==0);
        await Send("file.prepare","p",new{id});
        var ticket=(await Read("done","p")).args;
        await Send("file.confirm","forged",new{request="p",ticket="invalid"});
        await Read("error","forged");
        Assert(files.Reads==0);
        await Send("file.confirm","d",ticket);
        var first=await Read("file.chunk","d");
        Assert(first.body.SequenceEqual(data.Take(32768)));
        var payload=Encoding.UTF8.GetBytes("""{"model":"test","messages":[{"role":"user","content":"question🙂"}]}""");
        int cut=payload.Length-6;
        await Send("chat.part","c",body:payload[..cut]);
        await Send("chat.part","c",body:payload[cut..],seq:1);
        await Send("chat.commit","c",new{length=payload.Length},seq:2);
        Assert(Encoding.UTF8.GetString((await Read("chat.delta","c")).body)=="第一段🙂");
        await Send("cancel","c");
        Assert((await Read("error","c",1)).args.GetProperty("code").GetString()=="CANCELLED");
        await mock.Stopped.Task.WaitAsync(ct);
        await Send("ack","d",new{offset=1});
        await Send("ping","ping");await Read("pong","ping");
        Assert(files.Reads==1);
        int at=first.body.Length;
        for(int seq=1;seq<=2;seq++){
            await Send("ack","d",new{offset=at});
            var f=await Read("file.chunk","d",seq);
            Assert(f.args.GetProperty("offset").GetInt32()==at&&f.body.SequenceEqual(data.Skip(at).Take(32768)));
            at+=f.body.Length;
        }
        await Send("ack","d",new{offset=at});
        Assert((await Read("done","d",3)).args.GetProperty("sha256").GetString()==Convert.ToHexString(SHA256.HashData(data)));
        await Send("file.confirm","replay",ticket);await Read("error","replay");
        Assert(files.Reads==3);
        await Send("chat.commit","c",new{length=payload.Length},seq:2);
        try{await session;throw new Exception("Replay accepted");}catch(InvalidDataException){}
        Assert(mock.Posts==1);
        Console.WriteLine("PASS duplex session: auth/offline, forged ticket, concurrent chat stop, ACK window, digest, replay");
    }
}
