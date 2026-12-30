
// A single paired phone, one running turn. Only captured output lives here, never input.
sealed class Deliveries(Action<string> report){
    internal sealed record Part(string Op,object Args,byte[] Data);
    internal sealed class Turn(string id,Action<string> report){
        readonly List<Part> parts=new();
        readonly CancellationTokenSource stop=new(TimeSpan.FromMinutes(10));
        TaskCompletionSource changed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        int bytes;
        public CancellationToken Token=>stop.Token;
        DateTime until=DateTime.MaxValue;
        public DateTime Until {get{lock(parts)return until;}}
        public bool Finished=>Until!=DateTime.MaxValue;
        public void Status(string text)=>report(id[..Math.Min(8,id.Length)]+" "+text);
        public void Cancel(){if(!Finished)stop.Cancel();}
        public Task Append(string op,object args,byte[] data){
            lock(parts){
                if(Finished)return Task.CompletedTask;
                var terminal=op is "done" or "error";
                bytes+=data.Length+128;
                if(!terminal && (bytes>8*1024*1024 || parts.Count>=65536))throw new IOException("OUTPUT_LIMIT");
                parts.Add(new(op,args,data));
                if(terminal){
                    until=DateTime.UtcNow.AddMinutes(10);
                    Status(op=="done"?"待手机确认":"生成失败");
                }
                changed.TrySetResult();
                changed=new(TaskCreationOptions.RunContinuationsAsynchronously);
                return Task.CompletedTask;
            }
        }
        public bool Confirm(int count){
            lock(parts){
                if(!Finished || count!=parts.Count || parts[^1].Op!="done")return false;
                Status("手机已接收");
                return true;
            }
        }
        public async Task Forward(int from,Func<string,object,byte[],Task> send,CancellationToken ct){
            while(true){
                ct.ThrowIfCancellationRequested();
                Part? item;
                Task wait;
                lock(parts){
                    if(from<0 || from>parts.Count || (Finished && from==parts.Count))throw new IOException("RESUME_MISSING");
                    item=from<parts.Count?parts[from]:null;
                    wait=changed.Task;
                }
                if(item==null){await wait.WaitAsync(ct);continue;}
                await send(item.Op,item.Args,item.Data);
                if(item.Op is "done" or "error")return;
                from++;
            }
        }
    }
    readonly Dictionary<string,Turn> turns=new();
    public void Expire(){
        lock(turns){
            foreach(var k in turns.Where(p=>p.Value.Until<DateTime.UtcNow).Select(p=>p.Key).ToArray()){
                turns[k].Status("缓存过期 · 未确认");
                turns.Remove(k);
            }
        }
    }
    public Turn Start(string id){
        lock(turns){
            Expire();
            if(turns.ContainsKey(id)||turns.Values.Any(t=>!t.Finished))throw new IOException("TURN_BUSY");
            if(turns.Count>=4)turns.Remove(turns.MinBy(p=>p.Value.Until).Key);
            var t=turns[id]=new(id,report);
            t.Status("已接收请求");
            t.Append("chat.accepted",new{},[]);
            return t;
        }
    }
    public Turn Resume(string id){
        lock(turns){
            if(!turns.TryGetValue(id,out var t)||t.Until<DateTime.UtcNow)throw new IOException("RESUME_MISSING");
            t.Status("正在续传");
            return t;
        }
    }
    public void Confirm(string id,int count){
        lock(turns)if(turns.TryGetValue(id,out var t)&&t.Confirm(count))turns.Remove(id);
    }
    public void Cancel(string id){lock(turns)if(turns.Remove(id,out var t)){t.Cancel();t.Status("已取消");}}
    public void Clear(){lock(turns){foreach(var t in turns.Values)t.Cancel();turns.Clear();}}
}
