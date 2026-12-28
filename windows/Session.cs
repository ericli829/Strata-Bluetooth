using System.Text;
using System.Collections.Concurrent;

class Session(Wire wire,Strata api)
{
    readonly ConcurrentDictionary<string,CancellationTokenSource> jobs=new();
    readonly HashSet<string> seen=[];
    readonly MemoryStream parts=new();
    string? assembling;
    int part;
    int chatting;
    public async Task Run(CancellationToken ct){
        using var link=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token=link.Token;
        try{
            while(true){
                using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(50000);
                var f=await wire.Read(idle.Token);
                string r=f.request;
                if(seen.Count==0&&f.op!="hello"||seen.Count>100000)throw new InvalidDataException();
                if(f.op=="cancel"){
                    if(jobs.TryGetValue(r,out var job))job.Cancel();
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
                    await wire.Send(f.op=="ping"?"pong":f.op,r,0,new{maxBlock=32768},f.body,token);continue;
                }
                var source=CancellationTokenSource.CreateLinkedTokenSource(token);
                source.CancelAfter(TimeSpan.FromMinutes(10));
                if(jobs.Count>=8||!jobs.TryAdd(r,source))throw new InvalidDataException();
                _=Task.Run(async ()=>{
                    try{await Process(f,source.Token,token);}
                    catch{link.Cancel();}
                    finally{jobs.TryRemove(r,out _);}
                });
            }
        }finally{link.Cancel();}
    }
    async Task Process(Frame f,CancellationToken ct,CancellationToken link){
        int seq=0;
        Task Send(string op,object args,byte[]? data=null)=>wire.Send(op,f.request,seq++,args,data??[],link);
        object result=new{};
        try{
            switch(f.op){
                case "models.list":result=new{models=await api.Models(ct)};break;
                case "chat.start":
                    if(Interlocked.Exchange(ref chatting,1)!=0)throw new InvalidDataException();
                    try{await api.Chat(f.body,s=>Send("chat.delta",new{},Encoding.UTF8.GetBytes(s)),ct);}
                    finally{Volatile.Write(ref chatting,0);}
                    break;
                default:throw new InvalidDataException();
            }
            ct.ThrowIfCancellationRequested();
        }catch(Exception e){
            var code=ct.IsCancellationRequested?"CANCELLED":e switch{
                InvalidOperationException{Message:"AUTH_FAILED"}=>"AUTH_FAILED",
                HttpRequestException or InvalidOperationException=>"UPSTREAM_UNAVAILABLE",
                _=>"ACCESS_DENIED"};
            await Send("error",new{code});return;
        }
        await Send("done",result);
    }
}
