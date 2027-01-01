using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static class AgentTests {
    sealed class Endpoint:HttpMessageHandler {
        public int summaries,posts;
        public bool requestPython,summaryFailed;
        public string? file;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){
            HttpResponseMessage Respond(string body)=>new(HttpStatusCode.OK){Content=new StringContent(body)};
            if(request.Method==HttpMethod.Get)return Respond("""{"data":[{"id":"test","context_length":16384}]}""");
            var body=JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var messages=body["messages"]!.AsArray();
            if(request.RequestUri!.AbsolutePath.EndsWith("/tokenize"))
                return Respond(JsonSerializer.Serialize(new{max_model_len=16384,count=messages.ToJsonString().Contains("original-history")?14500:900}));
            if(body["stream_options"]?["include_usage"]?.GetValue<bool>()!=true)throw new Exception("No usage requested");
            var summary=messages[0]!["content"]!.ToString().Contains("历史压成");
            if(summary)summaries++;else posts++;
            object delta=new{content=summary?"checkpoint":"ok"};
            var finish=(summary || messages.Last()!["content"]!.ToString().StartsWith("Stop the current task"))&&summaryFailed?"length":"stop";
            if(!summary && file!=null && posts==1){
                delta=new{tool_calls=new[]{new{index=0,id="pc1",function=new{name="pc_files",arguments=JsonSerializer.Serialize(new{path=file})}}}};
                finish="tool_calls";
            }
            if(!summary && file!=null && posts==2 && !messages.Last()!.ToString().Contains("asset:ref_"))
                throw new Exception("Missing verified PC reference");
            if(!summary && requestPython && posts==1){
                delta=new{tool_calls=new[]{new{index=0,id="p1",function=new{name="pc_system_python",arguments=JsonSerializer.Serialize(new{code="print(711)"})}}}};
                finish="tool_calls";
            }
            if(!summary && requestPython && posts==2 && !messages.Last()!.ToString().Contains("711"))throw new Exception("Missing tool result");
            var data=new object[]{new{choices=new[]{new{delta,finish_reason=finish}}},
                new{choices=Array.Empty<object>(),usage=new{prompt_tokens=301,completion_tokens=12,prompt_tokens_details=new{cached_tokens=91}}}};
            return Respond(string.Concat(data.Select(x=>"data: "+JsonSerializer.Serialize(x)+"\n\n"))+"data: [DONE]\n\n");
        }
    }
    static void Inputs(){
        var conversation=Guid.NewGuid();
        var fingerprint=InputHistory.Expand(JsonSerializer.SerializeToUtf8Bytes(new{
            model="test",conversation,messages=new[]{new{role="user",content=new string('a',300)}}
        }),null).Snapshot.Rows.Keys.Single();
        if(fingerprint!="0544612E671B71161724A463D39FBF6452950079DF5CD800E5E6F45A4405B9D1")throw new Exception("History fingerprint disagrees with Android");
        var original=new string('x',400)+"中文🙂";
        byte[] Payload(Guid id,params object[] messages)=>JsonSerializer.SerializeToUtf8Bytes(new{model="test",conversation=id,messages});
        var initial=Payload(conversation,new{role="system",content=original},new{role="user",content=original},
            new{role="user",content=new[]{new{type="text",text=original}}});
        var (_,cache)=InputHistory.Expand(initial,null);
        var reuse=cache.Rows.Keys.Single();
        var packet=Payload(conversation,new{role="system",content="changed"},new{reuse},new{role="user",content="edited"});
        var (bytes,_)=InputHistory.Expand(packet,cache);
        using var doc=JsonDocument.Parse(bytes);
        var rows=doc.RootElement.GetProperty("messages");
        if(rows.GetArrayLength()!=3 || rows[0].GetProperty("content").GetString()!="changed" ||
            rows[1].GetProperty("content").GetString()!=original || rows[2].GetProperty("content").GetString()!="edited")
            throw new Exception("History order or content changed");
        foreach(var bad in new[]{Payload(Guid.NewGuid(),new{reuse}),Payload(conversation,new{reuse=new string('0',64)})}){
            try{InputHistory.Expand(bad,cache);throw new Exception("Reused unrelated row");}
            catch(IOException e)when(e.Message=="HISTORY_MISSING"){}
        }
        var large=InputHistory.Expand(Payload(conversation,new{role="user",content=new string('z',1100000)}),null).Snapshot;
        var repeat=Enumerable.Range(0,8).Select(_=>(object)new{reuse=large.Rows.Keys.Single()}).ToArray();
        try{InputHistory.Expand(Payload(conversation,repeat),large);throw new Exception("Expanded over the limit");}
        catch(IOException e)when(e.Message=="INPUT_LIMIT"){}
        Console.WriteLine("PASS history reuse, branch edits, cold/mismatched scope, image exclusion and expanded bound");
    }
    static async Task Metadata(){
        var dir=Directory.CreateTempSubdirectory();
        try{
            var path=Path.Combine(dir.FullName,"图.txt");
            File.WriteAllText(path,"not model input");
            var scope=new Files(new(){["shared"]=dir.FullName});
            using var revoke=new CancellationTokenSource();
            var registry=new DesktopFiles.References();
            var capability=new DesktopFiles(scope,revoke.Token,registry);
            var lookup=JsonSerializer.Serialize(new{path});
            var entry=capability.Run(lookup,default);
            if(!entry.Contains("asset:ref_") || entry!=new DesktopFiles(scope,revoke.Token,registry).Run(lookup,default))
                throw new Exception("Repeated lookup changed reference");
            var mock=new Endpoint{file=path};
            using var api=new Strata(1,"",_=>{},mock);
            await api.Models(default);
            async Task<List<string>> Run(bool grant){
                var events=new List<string>();
                mock.posts=0;
                var request=new{model="test",desktopAgent=true,desktopFiles=grant,conversation=Guid.NewGuid(),
                    messages=new[]{new{role="user",content="metadata"}},
                    tools=new[]{new{type="function",function=new{name="pc_files",description="list",parameters=new{type="object"}}}}};
                await api.RunAgent(JsonSerializer.SerializeToUtf8Bytes(request),_=>Task.CompletedTask,default,
                    _=>{events.Add("phone");return Task.CompletedTask;},()=>Task.CompletedTask,_=>Task.CompletedTask,null,
                    _=>Task.FromResult(""),(op,_,data)=>{
                        events.Add(op);
                        if(op=="chat.result"){
                            var result=JsonSerializer.Deserialize<JsonElement>(data);
                            if(result.GetProperty("status").GetString()!="metadata_only" ||
                               result.GetProperty("version").GetString()?.Length!=64 || result.ToString().Contains("not model input"))
                                throw new Exception("Leaked content or incomplete reference");
                        }
                        return Task.CompletedTask;
                    },null,new PythonRequests(),desktopFiles:capability);
                return events;
            }
            if(!(await Run(false)).Contains("phone") || mock.posts!=1)throw new Exception("Manual approval bypassed");
            var offline=await Run(true);
            if(!offline.Contains("chat.result") || offline.Contains("phone") || mock.posts!=2 || scope.Reads!=0)
                throw new Exception("Desktop lookup requires a phone or accessed content");
            var outside=JsonSerializer.Serialize(new{path=dir.Parent!.FullName});
            if(!capability.Run(outside,default).Contains("ACCESS_DENIED"))throw new Exception("Scope exceeded");
            revoke.Cancel();
            if(!(await Run(true)).Contains("phone") || !capability.Run("{}",default).Contains("REVOKED"))
                throw new Exception("File grant revocation ignored");
            Console.WriteLine("PASS desktop metadata without bytes, approved scope, manual routing and revocation");
        }finally{dir.Delete(true);}
    }
    static void Recovery(){
        var dir=Directory.CreateTempSubdirectory();
        static void Check(bool b){if(!b)throw new Exception("context recovery failed");}
        static JsonArray Rows(string prefix="user-secret",string answer="pa")=>
            JsonSerializer.SerializeToNode(new[]{new{role="user",content=prefix},new{role="assistant",content=answer},new{role="user",content="next"}})!.AsArray();
        ContextCache Restart(string device="paired"){
            var c=new ContextCache();
            c.Bind(dir.FullName,device,_=>throw new Exception("cache IO error"));
            return c;
        }
        try{
            var cache=Restart();
            var raw=Rows();raw.RemoveAt(2);raw.RemoveAt(1);
            var save=cache.Begin("model|id","a",raw,out _)!;
            cache.Save("model|id",raw,1,"summary");
            save(1,"partial");
            var path=dir.GetFiles("*.ctx").Single().FullName;
            Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("user-secret"));
            var cold=Restart();
            var next=Rows();
            var write=cold.Begin("model|id","b",next,out var recovered)!;
            Check(recovered && next[1]!["content"]!.ToString()=="partial" && cold.Get("model|id",next).summary=="summary");
            Restart("other").Begin("model|id","a",Rows(),out var foreign);
            cold.Begin("model|other","b",Rows(),out var different);
            cold.Begin("model|id","b",Rows("edit"),out var edited);
            cold.Begin("model|id","b",Rows(answer:"branch"),out var branch);
            cold.Begin("model|id","b",raw,out var regenerate);
            Check(!foreign && !different && !edited && !branch && !regenerate);
            var tool=JsonNode.Parse("""[{"role":"assistant","content":"","tool_calls":[{"id":"id","type":"function","function":{"name":"pc_system_python","arguments":"{}"}}]},{"role":"tool","content":"712","tool_call_id":"id"}]""")!.AsArray();
            foreach(var m in tool)next.Add(m!.DeepClone());
            write(next.Count,"final");
            var follow=Rows();follow.Add(new JsonObject{["role"]="user",["content"]="continue"});
            Restart().Begin("model|id","c",follow,out var again);
            Check(again && follow.Count==7 && follow[4]!["content"]!.ToString()=="712");
            cold.Confirm("b");
            var seen=Rows();seen.Add(new JsonObject{["role"]="user",["content"]="continue"});
            Restart().Begin("model|id","d",seen,out _);
            Check(seen.Count==4);
            cold.Clear();write(next.Count,"late");
            Check(!File.Exists(path));
            Console.WriteLine("PASS encrypted restart recovery, partial answer, missing tool batch, ACK, branch/device isolation and clear");
        }finally{dir.Delete(true);}
    }
    public static async Task Run(){
        Recovery();
        Inputs();
        await Metadata();
        static void Check(bool b){if(!b)throw new Exception("Desktop agent assertion failed");}
        Check(Strata.Budget(Strata.DefaultOutput,131072,67226,4096)==32768);
        Check(Strata.Budget(65536,131072,40000,4096)==65536);
        Check(Strata.Budget(Strata.SummaryOutput,131072,113760,512)==16384);
        Check(Strata.Budget(32768,131072,120000,4096)==6976);
        Check(Strata.Budget(512,131072,10000,4096)==512);
        var cache=new ContextCache();
        var mock=new Endpoint();
        using var api=new Strata(1,"",_=>{},mock);
        await api.Models(default);
        Check(api.ContextLength==16384);
        var python=new PythonRequests();
        var events=new List<string>();
        var id=Guid.NewGuid();
        Task Run(bool big,int lease=0,bool legacy=false){
            var req=new{model="test",desktopAgent=!legacy,conversation=id,pythonLeaseMs=lease,strata_mcp=true,
                messages=new[]{new{role="user",content=big?"original-history"+new string('a',11000):"begin"},
                new{role="assistant",content="prior"},new{role="user",content="continue"}},
                tools=new[]{new{type="function",function=new{name="pc_system_python",description="run",parameters=new{type="object"}}}}};
            return api.RunAgent(JsonSerializer.SerializeToUtf8Bytes(req),s=>Task.CompletedTask,default,
                call=>{events.Add("phone");return Task.CompletedTask;},()=>Task.CompletedTask,_=>Task.CompletedTask,null,
                _=>Task.FromResult(""),(op,a,b)=>{events.Add(op);if(op=="chat.usage")Check(JsonSerializer.Serialize(a).Contains("\"cached\":91"));return Task.CompletedTask;},cache,python);
        }
        var checkpoint=JsonSerializer.SerializeToUtf8Bytes(new{desktopAgent=true,model="test",conversation="",strata_mcp=false,
            messages=new[]{new{role="user",content="original-history"+new string('a',11000)},new{role="assistant",content="prior"},
                new{role="user",content="Stop the current task and write a structured summary of the conversation so far."}}});
        var delivered=new StringBuilder();
        Task Compress()=>api.RunAgent(checkpoint,s=>{delivered.Append(s);return Task.CompletedTask;},default,
            _=>Task.CompletedTask,()=>Task.CompletedTask,_=>Task.CompletedTask,null,_=>Task.FromResult(""),
            (_,_,_)=>Task.CompletedTask,cache,python);
        mock.summaryFailed=true;
        try{await Compress();throw new Exception("accepted truncated summary");}
        catch(IOException ex)when(ex.Message=="COMPACT_FAILED"){}
        Check(delivered.Length==0 && mock.summaries==0);
        mock.summaryFailed=false;
        await Compress();
        Check(delivered.ToString()=="ok" && mock.summaries==0);
        var explicitCheckpoint=JsonNode.Parse(checkpoint)!.AsObject();
        explicitCheckpoint["purpose"]="checkpoint";
        explicitCheckpoint["messages"]![2]!["content"]="请用中文压缩这段历史";
        checkpoint=JsonSerializer.SerializeToUtf8Bytes(explicitCheckpoint);
        delivered.Clear();
        await Compress();
        Check(delivered.ToString()=="ok" && mock.summaries==0);
        Console.WriteLine("PASS legacy and explicit phone checkpoints, no double compression, no partial delivery and budget checks");
        var single=JsonNode.Parse("""[{"role":"user"},{"role":"assistant"},{"role":"tool"},{"role":"assistant"},{"role":"tool"}]""")!.AsArray();
        Check(Strata.Boundary(single,0)==3);
        cache.Save("scope",single,3,"private");
        single[0]!["content"]="edited";
        Check(cache.Get("scope",single).count==0 && cache.Get("other",single).count==0);
        await Run(true);
        Check(events.Contains("chat.context") && events.Contains("chat.usage") && mock.summaries>0);
        int summaries=mock.summaries;
        await Run(true);
        Check(mock.summaries==summaries);
        cache.Clear();
        mock.summaryFailed=true;
        await Run(true);
        Check(mock.summaries>summaries);
        mock.summaryFailed=false;
        mock.posts=0;mock.requestPython=true;events.Clear();
        await Run(false);
        Check(events.Contains("phone")&&!events.Contains("chat.executed"));
        events.Clear();mock.posts=0;
        await Run(false,10000,true);
        Check(events.SequenceEqual(new[]{"phone"}));
        if(python.Available){
            events.Clear();mock.posts=0;
            await Run(false,10000);
            Check(mock.posts==2 && events.SequenceEqual(new[]{"chat.usage","chat.executed","chat.result","chat.usage"}));
        }
        Console.WriteLine("PASS desktop checkpoint, reuse, failed summary fallback, usage, lease isolation and tool loop");
    }
}
