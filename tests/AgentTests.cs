using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static class AgentTests {
    sealed class Endpoint:HttpMessageHandler {
        public int summaries,posts;
        public bool requestPython,summaryFailed;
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
        Console.WriteLine("PASS phone checkpoint no double compression, no partial delivery and budget checks");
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
