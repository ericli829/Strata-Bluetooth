
// A single paired phone, one running turn. Only captured output lives here, never input.
sealed partial class AgentRuntime {
    internal sealed record Preview(string State,int Next,byte[] Text);
    internal sealed record Part(string Op,object Args,byte[] Data);
    internal sealed class Turn(string id,Action<string> report,bool textPreview,bool awaitSave){
        readonly List<Part> parts=new();
        readonly CancellationTokenSource stop=new(TimeSpan.FromMinutes(30));
        TaskCompletionSource changed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        int bytes;
        public CancellationToken Token=>stop.Token;
        readonly CancellationTokenSource files=new();
        internal CancellationToken FilesRevoked=>files.Token;
        internal void RevokeFiles()=>files.Cancel();
        readonly CancellationTokenSource python=new();
        internal CancellationToken PythonRevoked=>python.Token;
        internal void RevokePython()=>python.Cancel();
        readonly TaskCompletionSource ended=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Ended=>ended.Task;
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
                    stop.CancelAfter(Timeout.Infinite);
                    until=DateTime.UtcNow.AddMinutes(30);
                    ended.TrySetResult();
                    Status(stop.IsCancellationRequested?"已停止":op=="done"?"待手机确认":"生成失败");
                }
                changed.TrySetResult();
                changed=new(TaskCreationOptions.RunContinuationsAsynchronously);
                return Task.CompletedTask;
            }
        }
        // A dead phone process has no consumer for the original stream. Never reissue a tool,
        // approval, reasoning trace or attachment metadata to a read-only preview.
        public Preview ReadText(int from){
            lock(parts){
                if(!textPreview)throw new IOException("RESUME_MISSING");
                if(from<0 || from>=parts.Count)throw new InvalidDataException();
                if(!Finished)return new("running",-1,[]);
                var state=parts[^1].Op=="error"?"partial":parts.Any(p=>p.Op=="chat.tool")?"tool":"done";
                using var text=new MemoryStream();
                for(int i=from;i<parts.Count;i++){
                    var part=parts[i];
                    if(part.Op!="chat.delta" || part.Args is Screenshot || part.Data.Length==0)continue;
                    if(part.Data.Length>32768)throw new InvalidDataException();
                    if(text.Length+part.Data.Length>32768)return new(state,i,text.ToArray());
                    text.Write(part.Data);
                }
                return new(state,-1,text.ToArray());
            }
        }
        public bool Confirm(int count,bool stored){
            lock(parts){
                if((awaitSave && !stored) || !Finished || count!=parts.Count || parts[^1].Op!="done")return false;
                Status(stored?"手机已保存":"手机已接收");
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
    // A receipt releases payload bytes, but a late duplicate submission must not rerun tools.
    readonly Dictionary<string,bool> retired=new();
    readonly Queue<string> retirementOrder=new();
    void Retire(string id,bool stopped=false){
        turns.Remove(id);
        if(retirementOrder.Count>=256)retired.Remove(retirementOrder.Dequeue());
        retirementOrder.Enqueue(id);
        retired[id]=stopped;
    }
    public Preview ReadText(string id,int from){
        lock(turns){
            if(!turns.TryGetValue(id,out var turn) || turn.Until<=DateTime.UtcNow)
                throw new IOException("RESUME_MISSING");
            return turn.ReadText(from);
        }
    }
    public string Active {
        get{ lock(turns)return turns.FirstOrDefault(t=>!t.Value.Finished).Key??""; }
    }
    // Revoking execution permission must never cancel unrelated model work.
    public void RevokeFiles(string? target=null){
        Turn? turn;
        lock(turns)turn=turns.GetValueOrDefault(target??Active);
        if(turn!=null && !turn.Finished)turn.RevokeFiles();
    }
    public void RevokePython(string? target){
        Turn? turn;
        lock(turns)turn=turns.GetValueOrDefault(target??Active);
        if(turn!=null && !turn.Finished)turn.RevokePython();
    }
    // Detached streams survive a broken link, but a stop always targets one exact request.
    public async Task<bool> Stop(string id){
        Turn? t;
        lock(turns)if(!turns.TryGetValue(id,out t))return true;
        if(!t.Finished){
            t.Status("停止中");
            t.Cancel();
            try{await t.Ended.WaitAsync(TimeSpan.FromSeconds(4));}
            catch(TimeoutException){return false;}
        }
        lock(turns)if(turns.TryGetValue(id,out var current) && current==t){
            Retire(id,stopped:true);
        }
        return true;
    }
    public readonly ContextCache Contexts=new();
    readonly Dictionary<string,Turn> turns=new();
    public void Expire(){
        lock(turns){
            if(inputs!=null && inputs.Expires<=DateTime.UtcNow)inputs=null;
            foreach(var k in turns.Where(p=>p.Value.Until<DateTime.UtcNow).Select(p=>p.Key).ToArray()){
                turns[k].Status("缓存过期 · 未确认");
                Retire(k);
            }
        }
    }
    void CheckAdmission(string id){
        if(retired.ContainsKey(id)||turns.ContainsKey(id))throw new IOException("DUPLICATE_TURN");
        if(turns.Values.Any(t=>!t.Finished))throw new IOException("TURN_BUSY");
    }
    public Turn Start(string id,CancellationToken ct=default,bool textPreview=false,bool awaitSave=false){
        lock(turns){
            ct.ThrowIfCancellationRequested();
            Expire();
            CheckAdmission(id);
            if(turns.Count>=4){
                var oldest=turns.MinBy(p=>p.Value.Until);
                oldest.Value.Status("缓存已满 · 最早的未确认回复已移除");
                Retire(oldest.Key);
            }
            var t=turns[id]=new(id,report,textPreview,awaitSave);
            t.Status("已接收请求");
            t.Append("chat.accepted",new{},[]);
            return t;
        }
    }
    public Turn Resume(string id){
        lock(turns){
            if(retired.GetValueOrDefault(id))throw new IOException("CANCELLED");
            if(!turns.TryGetValue(id,out var t)||t.Until<DateTime.UtcNow)throw new IOException("RESUME_MISSING");
            t.Status("正在续传");
            return t;
        }
    }
    public void Confirm(string id,int count,bool stored=false){
        lock(turns)if(turns.TryGetValue(id,out var t)&&t.Confirm(count,stored)){Retire(id);Contexts.Confirm(id);}
    }
    public void Clear(){lock(turns){inputs=null;fileRefs.Clear();Contexts.Unbind();retired.Clear();retirementOrder.Clear();foreach(var t in turns.Values)t.Cancel();turns.Clear();}}
}
