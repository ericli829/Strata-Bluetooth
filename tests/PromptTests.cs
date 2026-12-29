using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Real model with inert tool schemas. Never delegates file access or runs a returned call.
static class PromptTests {
    record Scenario(string id,string prompt,string last,string expect,string[]? history=null,string? previous=null,
        int rounds=0,int calls=0,string? forbid=null,bool noTools=false);
    public static async Task Run(string file,string filter){
        var cases=JsonSerializer.Deserialize<Scenario[]>(File.ReadAllBytes(file))!;
        var selected=cases.Where(c=>filter=="all"||filter.Split(',').Contains(c.id)).ToArray();
        if(selected.Length==0)throw new ArgumentException("Unknown prompt");
        using var settings=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\StrataBluetooth");
        var host=(string)settings!.GetValue("HostExecutable")!;
        var credential=new Windows.Security.Credentials.PasswordVault().Retrieve("StrataBluetooth","local");
        credential.RetrievePassword();
        var audit=new ModelAudit();
        using var service=new Strata(HostPort.Resolve(host),credential.Password,_=>{},audit);
        using var start=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var model=(await service.Models(start.Token)).First();
        var failures=0;
        foreach(var c in selected){
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(22));
            try{
                var messages=new List<object>{new{role="system",content=Strata.SkillsHint()},new{role="user",content=c.prompt}};
                var history=c.rounds>0?Enumerable.Range(1,c.rounds).Select(i=>"本轮记录编号 "+(8000+i)):c.history??[];
                int step=0;
                foreach(var content in history){
                    var id="mock_"+(++step);
                    messages.Add(new{role="assistant",content="",tool_calls=new[]{new{id,type="function",
                        function=new{name="phone_files",arguments="{\"action\":\"list\"}"}}}});
                    messages.Add(new{role="tool",tool_call_id=id,content});
                }
                if(c.previous!=null)messages.Add(new{role="assistant",content=c.previous});
                messages.Add(new{role="user",content=c.last});
                var tools=new List<object>();
                if(!c.noTools)tools.Add(new{type="function",function=new{name="phone_files",description="列出手机目录。action=list。",
                    parameters=new{type="object",properties=new{action=new{type="string",@enum=new[]{"list"}}},required=new[]{"action"}}}});
                var payload=JsonSerializer.SerializeToUtf8Bytes(new{model,messages,max_tokens=160,temperature=0,effort="off",tools,strata_mcp=false});
                int calls=0;
                var output=new StringBuilder();
                await service.Chat(payload,chunk=>{output.Append(chunk);return Task.CompletedTask;},deadline.Token,bytes=>{
                    calls++;
                    var arg=JsonSerializer.Deserialize<JsonElement>(bytes).GetProperty("input").GetString()!;
                    output.Append(JsonSerializer.Deserialize<JsonElement>(arg).GetProperty("action").GetString());
                    return Task.CompletedTask;
                },trace:Console.WriteLine);
                var answer=output.ToString().Trim();
                bool pass=calls==c.calls && audit.RawCalls==c.calls && !audit.Markup && Regex.IsMatch(answer,c.expect)&&!Regex.IsMatch(answer,@"<tool_call|<function=|未执行。]|未返回正文|达到输出长度上限")&&
                    (c.forbid==null||!Regex.IsMatch(answer,c.forbid));
                if(!pass)failures++;
                var line=answer.ReplaceLineEndings(" ");
                Console.WriteLine($"{(pass?"PASS":"FAIL")} {c.id} toolsOff={audit.NoTools} finish={audit.Finish} rawCalls={audit.RawCalls} rawMarkup={audit.Markup} simulated_calls={calls} answer={line[..Math.Min(140,line.Length)]}");
            }catch(Exception ex){Console.WriteLine($"FAIL {c.id} {ex.GetType().Name}");failures++;}
        }
        Console.WriteLine($"Live prompts: {selected.Length-failures}/{selected.Length} passed");
        if(failures!=0)Environment.ExitCode=1;
    }

    // Test-only observer. The production transport streams; replay the same bytes to the parser here.
    sealed class ModelAudit():DelegatingHandler(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false,UseCookies=false}){
        public int RawCalls;
        public bool Markup,NoTools;
        public string? Finish;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
            if(req.Method==HttpMethod.Get)return await base.SendAsync(req,ct);
            var body=JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsByteArrayAsync(ct));
            if(body.GetProperty("strata_mcp").GetBoolean())throw new InvalidOperationException("Live prompts require MCP off");
            NoTools=!body.TryGetProperty("tools",out _);
            var response=await base.SendAsync(req,ct);
            var content=new StringBuilder();
            var indices=new HashSet<int>();
            Finish=null;
            foreach(var line in (await response.Content.ReadAsStringAsync(ct)).Split('\n')){
                if(!line.StartsWith("data: {"))continue;
                var obj=JsonSerializer.Deserialize<JsonElement>(line[6..]);
                if(!obj.TryGetProperty("choices",out var choices)||choices.GetArrayLength()==0)continue;
                var choice=choices[0];
                if(choice.TryGetProperty("finish_reason",out var f))Finish=f.GetString();
                if(!choice.TryGetProperty("delta",out var delta))continue;
                if(delta.TryGetProperty("content",out var text))content.Append(text.GetString());
                if(delta.TryGetProperty("tool_calls",out var tools))
                    foreach(var t in tools.EnumerateArray())indices.Add(t.GetProperty("index").GetInt32());
            }
            RawCalls=indices.Count;
            Markup=Regex.IsMatch(content.ToString(),@"<tool_call|<function=",RegexOptions.IgnoreCase);
            return response;
        }
    }
}
