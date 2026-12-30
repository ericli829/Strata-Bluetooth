using System.Text;
using System.Collections.Concurrent;

class Session(Wire wire,Strata api,Files files,Action<string>? stage=null,Deliveries? deliveries=null)
{
    readonly ConcurrentDictionary<string,CancellationTokenSource> jobs=new();
    readonly HashSet<string> seen=[];
    readonly MemoryStream parts=new();
    string? assembling;
    int part;
    int chatting,downloading;
    bool resumable;
    int accessRequested;
    readonly WriteRequests writes=new();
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
                if(f.op=="chat.received" && resumable){
                    deliveries!.Confirm(r,f.args.GetProperty("count").GetInt32());
                    continue;
                }
                if(f.op=="ack"){
                    if(pending.TryGetValue(r,out var a)&&a.offset==f.args.GetProperty("offset").GetInt64())a.ack.TrySetResult();
                    continue;
                }
                if(f.op=="cancel"){
                    if(resumable)deliveries!.Cancel(r);
                    if(jobs.TryGetValue(r,out var job)){
                        lock(job)if(jobs.ContainsKey(r))job.Cancel();
                    }
                    if(assembling==r){assembling=null;parts.SetLength(0);await wire.Send("error",r,0,new{code="CANCELLED"},[],token);}
                    continue;
                }
                if(f.op is "chat.part" or "chat.commit"){
                    if(assembling==null){
                        if(!seen.Add(r))throw new InvalidDataException();
                        assembling=r;part=0;
                    }
                    if(assembling!=r||f.seq!=part++||parts.Length+f.body.Length>4194304)throw new InvalidDataException();
                    if(f.op=="chat.part"){parts.Write(f.body);continue;}
                    if(parts.Length!=f.args.GetProperty("length").GetInt32())throw new InvalidDataException();
                    f=f with {op="chat.start",body=parts.ToArray()};
                    parts.SetLength(0);assembling=null;
                }else if(!seen.Add(r)||f.seq!=0)throw new InvalidDataException();
                if(f.op is "ping" or "hello" or "echo"){
                    if(f.op=="hello")resumable=deliveries!=null && f.args.TryGetProperty("resume",out var cap) && cap.ValueKind==System.Text.Json.JsonValueKind.True;
                    await wire.Send(f.op=="ping"?"pong":f.op,r,0,new{maxBlock=32768,phoneTools=true,chatImages=true,resume=resumable},f.body,token);
                    if(f.op=="hello")stage?.Invoke("hello_sent");
                    continue;
                }
                var source=CancellationTokenSource.CreateLinkedTokenSource(token);
                // Transfers have a per-block ACK timeout and a link heartbeat.
                if(f.op!="file.confirm")source.CancelAfter(TimeSpan.FromMinutes(10));
                if(jobs.Count>=8||!jobs.TryAdd(r,source))throw new InvalidDataException();
                workers.RemoveAll(worker=>worker.IsCompleted);
                workers.Add(Task.Run(async ()=>{
                    try{await Process(f,source.Token,token);}
                    catch{link.Cancel();}
                    finally{lock(source){jobs.TryRemove(r,out _);source.Dispose();}}
                }));
            }
        }finally{
            link.Cancel();
            await Task.WhenAll(workers);
        }
    }
    async Task Generate(Frame f,Deliveries.Turn turn){
        using var retained=api.Retain();
        try{await Process(f,turn.Token,turn.Token,turn);}
        catch{await turn.Append("error",new{code="UPSTREAM_UNAVAILABLE"},[]);}
    }
    async Task Process(Frame f,CancellationToken ct,CancellationToken link,Deliveries.Turn? buffer=null){
        int seq=0;
        Task Send(string op,object args,byte[]? data=null)=>buffer!=null?buffer.Append(op,args,data??[]):wire.Send(op,f.request,seq++,args,data??[],link);
        object result=new{};
        try{
            var a=f.args;
            string Arg(string k)=>a.GetProperty(k).GetString()!;
            if(resumable && buffer==null && f.op is "chat.start" or "chat.resume"){
                var fresh=f.op=="chat.start";
                var turn=fresh?deliveries!.Start(f.request):deliveries!.Resume(f.request);
                if(fresh)_=Generate(f,turn);
                await turn.Forward(fresh?0:a.GetProperty("next").GetInt32(),Send,ct);
                return;
            }
            switch(f.op){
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
                    if(Interlocked.Exchange(ref downloading,1)!=0)throw new UnauthorizedAccessException();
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
                case "models.list":result=new{models=await api.Models(ct),attachmentRoots=files.SharedPaths(),canRequestAccess=true,writeRequests=true,fullRead=files.FullRead()};break;
                case "chat.start":
                    if(Interlocked.Exchange(ref chatting,1)!=0)throw new InvalidDataException();
                    try{
                        stage?.Invoke("chat_start");
                        object? verifiedShot=null;
                        Task Emit(string text){
                            var shot=verifiedShot;
                            verifiedShot=null;
                            return Send("chat.delta",shot==null ? new{} : new{screenshot=shot},Encoding.UTF8.GetBytes(text));
                        }
                        await api.Chat(f.body,Emit,ct,call=>{stage?.Invoke("phone_tool");return Send("chat.tool",new{},writes.Offer(call));},()=>Send("chat.mcp",new{}),thought=>Send("chat.reasoning",new{},Encoding.UTF8.GetBytes(thought)),stage,screenshot:receipt=>files.ScreenshotLink(receipt,ct,verified:meta=>verifiedShot=meta));
                        stage?.Invoke("chat_done");
                    }
                    finally{Volatile.Write(ref chatting,0);}
                    break;
                default:throw new InvalidDataException();
            }
            ct.ThrowIfCancellationRequested();
        }catch(Exception e){
            var code=ct.IsCancellationRequested?"CANCELLED":e switch{
                TimeoutException=>"LINK_LOST",
                IOException{Message:"RESUME_MISSING" or "TURN_BUSY" or "OUTPUT_LIMIT"}=>e.Message,
                IOException{Message:"EXPIRED" or "STALE_FILE" or "ALREADY_EXISTS"}=>e.Message,
                InvalidOperationException{Message:"AUTH_FAILED"}=>"AUTH_FAILED",
                HttpRequestException or InvalidOperationException=>"UPSTREAM_UNAVAILABLE",
                _=>"ACCESS_DENIED"};
            await Send("error",new{code});return;
        }
        await Send("done",result);
    }
}
