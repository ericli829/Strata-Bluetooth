using System.Collections.Concurrent;

class Session(IFrameChannel wire,Strata api,Files files,Action<string>? stage=null,AgentRuntime? agent=null)
{
    readonly ConcurrentDictionary<string,CancellationTokenSource> jobs=new();
    readonly HashSet<string> seen=[];
    readonly MemoryStream parts=new();
    string? assembling;
    int part;
    int chatting,downloading;
    bool resumable;
    int accessRequested;
    // This is the sole declaration shared by the handshake and legacy model lookup.
    record Capabilities(bool systemPython){
        public bool desktopAgent=>true;
        public bool writeRequests=>true;
        public int pythonMaxSeconds=>PythonRequests.MaxSeconds;
        public bool textPreview=>true;
        public int maximumOutput=>Strata.MaximumOutput;
        public bool desktopFiles=>true;
        public int historyVersion=>1;
        public int maxRequestBytes=>InputHistory.MaxBytes;
    }
    readonly WriteRequests writes=new();
    readonly PythonRequests python=new();
    readonly ConcurrentDictionary<string,(long offset,TaskCompletionSource ack)> pending=new();
    public async Task Run(CancellationToken ct){
        using var link=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token=link.Token;
        var workers=new List<Task>();
        try{
            while(true){
                using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(150000);
                var f=await wire.Read(idle.Token);
                string r=f.request;
                if((seen.Count==0)!=(f.op=="hello")||seen.Count>100000)throw new InvalidDataException();
                if(seen.Count==1)stage?.Invoke("ready");
                if(f.op=="files.revoke" && resumable){
                    agent!.RevokeFiles(f.args.GetProperty("target").GetString()!);
                    continue;
                }
                if(f.op=="agent.revoke" && resumable){
                    agent!.RevokePython(f.args.TryGetProperty("target",out var targetId)?targetId.GetString():null);
                    continue;
                }
                if(f.op=="chat.received" && resumable){
                    var stored=f.args.TryGetProperty("stored",out var saved) && saved.ValueKind==System.Text.Json.JsonValueKind.True;
                    agent!.Confirm(r,f.args.GetProperty("count").GetInt32(),stored);
                    continue;
                }
                if(f.op=="ack"){
                    if(pending.TryGetValue(r,out var a)&&a.offset==f.args.GetProperty("offset").GetInt64())a.ack.TrySetResult();
                    continue;
                }
                if(f.op=="chat.stop" && resumable){
                    if(!seen.Add(r)||f.seq!=0)throw new InvalidDataException();
                    var target=f.args.GetProperty("target").GetString()!;
                    if(target.Length is 0 or >64)throw new InvalidDataException();
                    if(jobs.TryGetValue(target,out var owner)){
                        lock(owner)if(jobs.ContainsKey(target))owner.Cancel();
                    }
                    var stopped=await agent!.Stop(target);
                    stage?.Invoke(stopped?"chat_stop_confirmed":"chat_stop_pending");
                    await wire.Send("done",r,0,new{stopTarget=target,stopped,activeTurn=agent.Active},[],token);
                    continue;
                }
                if(f.op=="cancel"){
                    if(jobs.TryGetValue(r,out var job)){
                        lock(job)if(jobs.ContainsKey(r))job.Cancel();
                    }
                    if(resumable)await agent!.Stop(r);
                    if(assembling==r){assembling=null;parts.SetLength(0);await wire.Send("error",r,0,new{code="CANCELLED"},[],token);}
                    continue;
                }
                if(f.op is "chat.part" or "chat.commit"){
                    if(assembling==null){
                        if(!seen.Add(r))throw new InvalidDataException();
                        assembling=r;part=0;
                    }
                    if(assembling!=r||f.seq!=part++||parts.Length+f.body.Length>(resumable?InputHistory.MaxBytes:4194304))throw new InvalidDataException();
                    if(f.op=="chat.part"){parts.Write(f.body);continue;}
                    if(parts.Length!=f.args.GetProperty("length").GetInt32())throw new InvalidDataException();
                    f=f with {op="chat.start",body=parts.ToArray()};
                    parts.SetLength(0);assembling=null;
                }else if(!seen.Add(r)||f.seq!=0)throw new InvalidDataException();
                if(f.op is "ping" or "hello" or "echo"){
                    if(f.op=="hello")resumable=agent!=null && f.args.TryGetProperty("resume",out var cap) && cap.ValueKind==System.Text.Json.JsonValueKind.True;
                    // Capabilities needed for replay do not depend on a live Strata model.
                    var replay=f.op=="hello" && resumable
                        ? new Capabilities(python.Available)
                        : null;
                    await wire.Send(f.op=="ping"?"pong":f.op,r,0,new{maxBlock=32768,phoneTools=true,chatImages=true,
                        resume=resumable,stopAck=resumable,activeTurn=agent?.Active??"",replay},f.body,token);
                    if(f.op=="hello")stage?.Invoke("hello_sent");
                    continue;
                }
                var source=CancellationTokenSource.CreateLinkedTokenSource(token);
                // Transfers have a per-block ACK timeout and a link heartbeat.
                if(f.op!="file.confirm")source.CancelAfter(TimeSpan.FromMinutes(f.op is "chat.start" or "chat.resume"?31:10));
                if(jobs.Count>=8||!jobs.TryAdd(r,source))throw new InvalidDataException();
                workers.RemoveAll(worker=>worker.IsCompleted);
                async Task Dispatch(){
                    try{await Process(f,source.Token,token);}
                    catch{link.Cancel();}
                    finally{lock(source){jobs.TryRemove(r,out _);source.Dispose();}}
                }
                // Admit in wire order so a following revoke/stop cannot race ahead of submission.
                workers.Add(resumable && f.op=="chat.start"?Dispatch():Task.Run(Dispatch));
            }
        }finally{
            link.Cancel();
            await Task.WhenAll(workers);
        }
    }
    async Task Process(Frame f,CancellationToken ct,CancellationToken link){
        int seq=0;
        // Keep raw calls in the reply cache. Mint one-use proposals only on the delivering link.
        Task Send(string op,object args,byte[]? data=null){
            if(op=="chat.tool")data=python.Offer(writes.Offer(data!));
            return wire.Send(op,f.request,seq++,args,data??[],link);
        }
        object result=new{};
        try{
            var a=f.args;
            string Arg(string k)=>a.GetProperty(k).GetString()!;
            if(resumable && f.op is "chat.start" or "chat.resume"){
                var fresh=f.op=="chat.start";
                var preview=a.TryGetProperty("textPreview",out var opt) && opt.ValueKind==System.Text.Json.JsonValueKind.True;
                var sync=fresh && a.TryGetProperty("historyVersion",out var versionTag) && versionTag.GetInt32()==1;
                var durable=a.TryGetProperty("awaitSave",out var save) && save.ValueKind==System.Text.Json.JsonValueKind.True;
                var turn=fresh?agent!.Submit(f.request,f.body,api,files,ct,preview,sync,durable):agent!.Resume(f.request);
                await turn.Forward(fresh?0:a.GetProperty("next").GetInt32(),Send,ct);
                return;
            }
            switch(f.op){
                case "chat.preview" when resumable:
                    var target=Arg("target");
                    var from=a.GetProperty("from").GetInt32();
                    var page=agent!.ReadText(target,from);
                    await Send("done",new{target,from,next=page.Next,state=page.State},page.Text);
                    return;
                case "python.approve":
                    result=await python.Confirm(Arg("proposal"),Arg("workspace"),Arg("sha256"),ct);
                    stage?.Invoke("python_finished");
                    break;
                case "file.approveText":
                    result=writes.Confirm(Arg("proposal"),Arg("path"),Arg("sha256"),ct);
                    stage?.Invoke("approved_text_created");
                    break;
                case "files.roots":result=files.Roots();break;
                case "files.requestAccess":
                    if(files.FullRead()){result=new{fullRead=true};break;}
                    if(Interlocked.Exchange(ref accessRequested,1)!=0)throw new UnauthorizedAccessException();
                    stage?.Invoke("request_all_drives");
                    result=new{accessRequested=true};break;
                case "file.resolve":
                    result=files.Resolve(Arg("path"),a.TryGetProperty("version",out var version)?version.GetString():null,
                        a.TryGetProperty("query",out var query)?query.GetString():null,
                        a.TryGetProperty("offset",out var offset)?offset.GetInt32():0,ct);
                    break;
                case "files.list":result=files.List(Arg("dir"),Arg("q"),a.GetProperty("offset").GetInt32(),Arg("sort"),ct);break;
                case "file.prepare":result=files.Prepare(Arg("id"),f.request);break;
                case "file.reject":files.Reject(Arg("ticket"));break;
                case "image.preview":
                case "file.confirm":
                    if(Interlocked.Exchange(ref downloading,1)!=0)throw new IOException("TRANSFER_BUSY");
                    try{
                        async Task Chunk(long offset,byte[] data){
                            var ack=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            pending[f.request]=(offset+data.Length,ack);
                            ct.ThrowIfCancellationRequested();
                            await Send("file.chunk",new{offset},data);
                            await ack.Task.WaitAsync(TimeSpan.FromSeconds(30),ct);
                        }
                        result=f.op=="image.preview"?await files.Preview(Arg("path"),Chunk,ct):
                            await files.Download(Arg("ticket"),Arg("request"),Chunk,ct);
                    }finally{pending.TryRemove(f.request,out _);Volatile.Write(ref downloading,0);}
                    break;
                case "models.list":
                    var models=await api.Models(ct);
                    var caps=new Capabilities(python.Available);
                    result=new{models,activeTurn=agent?.Active??"",contextWindow=api.ContextLength,
                        caps.desktopAgent,caps.writeRequests,caps.systemPython,caps.pythonMaxSeconds,
                        attachmentRoots=files.SharedPaths(),canRequestAccess=true,fullRead=files.FullRead()};
                    break;
                case "chat.start":
                    if(Interlocked.Exchange(ref chatting,1)!=0)throw new InvalidDataException();
                    try{
                        await AgentRuntime.Execute(f.request,f.body,api,files,agent?.Contexts,Send,stage,ct);
                    }finally{Volatile.Write(ref chatting,0);}
                    break;
                default:throw new InvalidDataException();
            }
            ct.ThrowIfCancellationRequested();
        }catch(Exception e){
            var code=AgentRuntime.FailureCode(e,ct);
            if(f.op is "chat.start" or "chat.resume")stage?.Invoke("chat_error "+code);
            await Send("error",new{code,activeTurn=agent?.Active??""});return;
        }
        await Send("done",result);
    }
}
