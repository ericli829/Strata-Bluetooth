using System.Net;
using System.Text;
using System.Text.Json;
static class ToolRegression {
    static string S(object e)=>JsonSerializer.Serialize(e);
    static string Text(string content)=>S(new{choices=new[]{new{delta=new{content}}}});
    static string End(string finish_reason)=>S(new{choices=new[]{new{delta=new{},finish_reason}}});
    static string Fn(string name,string arguments)=>S(new{choices=new[]{new{delta=new{tool_calls=new[]{new{index=0,id="a1",function=new{name,arguments}}}}}}});
    static string Mcp(object e)=>S(new{strata_mcp=e});
    record Case(string Id,string[] Events,string Expected,string[]? Second=null,int Calls=0,int Requests=1,bool Broken=false);
    sealed class Script(Case scenario):HttpMessageHandler{
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
            if(req.Method==HttpMethod.Get)return new(HttpStatusCode.OK){Content=new StringContent("""{"data":[{"id":"test"}]}""")};
            var json=JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsByteArrayAsync(ct));
            var disabled=!json.GetProperty("strata_mcp").GetBoolean()&&!json.TryGetProperty("tools",out _);
            if(++Requests>2 || disabled!=(Requests==2||scenario.Id=="explicit-stop"))
                throw new Exception("unexpected tool permissions");
            var events=Requests==1?scenario.Events:scenario.Second??[Text("证据为 731。"),End("stop")];
            var s=new Fragments();
            var body=string.Concat(events.Select(e=>"data: "+e+"\n\n"))+
                (scenario.Broken&&Requests==2?"":"data: [DONE]\n\n");
            s.Write(Encoding.UTF8.GetBytes(body));s.Position=0;
            return new(HttpStatusCode.OK){Content=new StreamContent(s)};
        }
    }
    public static async Task Run(){
        foreach(var last in new[]{"再试一次？","查看手机文件","再试一次并贴出来","不要看图"}){
            var history=JsonSerializer.SerializeToElement(new[]{
                new{role="user",content="描述电脑图片 E:/album/test.jpg 的颜色"},
                new{role="assistant",content="files__read_media_file 拒绝访问。"},
                new{role="user",content=last}});
            var hint=Strata.MediaHint(history,true,out var direct);
            if(direct!=(last=="再试一次？") || (last is "查看手机文件" or "不要看图")&&hint.Length>0)
                throw new Exception("Media policy selected the wrong device or hid a requested tool");
        }
        Console.WriteLine("PASS scoped media retry and phone isolation");
        foreach(var (prompt,route) in new[]{
            ("访问x.com，并截一张图给我看看","X 专用"),
            ("登录x并截一张首页图在回答中渲染出来","X 专用"),
            ("请给已登录的个人主页截图","use_profile=true"),
            ("访问网站 bilibili 截图","B 站首页")}){
            var h=JsonSerializer.SerializeToElement(new[]{new{role="user",content=prompt}});
            if(!Strata.MediaHint(h,true,out _).Contains(route))throw new Exception("Incorrect screenshot routing");
        }
        var follow=JsonSerializer.SerializeToElement(new[]{
            new{role="user",content="访问x.com，并截一张图给我看看"},
            new{role="assistant",content="之前访问被拒绝"},
            new{role="user",content="图请直接在回答中贴出来。"}});
        if(!Strata.MediaHint(follow,true,out _,out var directShot).Contains("X 专用")||!directShot)
            throw new Exception("Screenshot follow-up was lost");
        var retryHistory=new List<object>{new{role="user",content="登录x并截一张首页图在回答中渲染出来"}};
        foreach(var sentence in new[]{"没有可用内容也截一张","在回答里贴出来"}){
            retryHistory.Add(new{role="user",content=sentence});
            Strata.MediaHint(JsonSerializer.SerializeToElement(retryHistory),true,out _,out var isShot);
            if(!isShot)throw new Exception("Screenshot retry lost: "+sentence);
        }
        Console.WriteLine("PASS X screenshot prompt, short follow-up, other profiles and public sites");
        var rejected=S(new{strata_rejected_tool_calls=new[]{new{name="pc__terminal"}},choices=new[]{new{delta=new{},finish_reason="stop"}}});
        var cut=S(new{strata_unread_tool_markup=new{reason="cut_off",chars=0},choices=new[]{new{delta=new{},finish_reason="length"}}});
        var ok=Fn("get_time_info","{}");
        var limit=Mcp(new{@event="limit",max_rounds=16});
        var shot=Mcp(new{@event="call",id="s1",name="pc__share_screenshot",arguments=new{url="https://example.com/"}});
        var captured=Mcp(new{@event="result",id="s1",ok=true,text="receipt"});
        var browser=Mcp(new{@event="call",name="pc__browser",arguments=new{action="open",url="file:///test.html"}});
        var media=Mcp(new{@event="call",name="files__read_media_file",arguments=new{path="E:/a.jpg"}});
        var denied=Mcp(new{@event="result",ok=false,text="denied"});
        var bad=Text("<tool_call><function=pc__terminal>bad</function></tool_call>");
        var truncated=Mcp(new{@event="result",truncated=true,ok=true,text="731"});
        var tests=new Case[]{
            new("share-screen",[shot,captured,End("stop")],"verified preview"),
            new("x-fail-once",[shot,Mcp(new{@event="result",id="s1",ok=false,text="Dedicated Edge page returned HTTP 403"}),Fn("ask_user","{}"),End("tool_calls")],"HTTP 403"),
            new("unrelated-result",[captured,Text("plain"),End("stop")],"plain"),
            new("browser-repeat",[browser,denied,browser,denied,Text("半句")],"浏览器请求已失败两次"),
            new("media-repeat",[media,denied,media,denied,Text("半句")],"已停止"),
            new("normal",[Text("已完成"),End("stop")],"已完成"),
            new("phone-ok",[ok,End("tool_calls")],"",Calls:1),
            new("phone-cut",[Fn("get_time_info","{"),cut],"上限"),
            new("phone-false-stop",[ok,End("stop")],"未执行"),
            new("phone-no-finish",[ok],"未执行"),
            new("explicit-stop",[ok,End("tool_calls")],"未执行"),
            new("mixed-invalid",[ok,Fn("unexpected","{}"),End("tool_calls")],"未执行"),
            new("phone-broken-json",[Fn("get_time_info","{"),End("tool_calls")],"未执行"),
            new("phone-undeclared",[Fn("pc__terminal","{}"),End("tool_calls")],"未执行"),
            new("strata-declined",[Text("<tool_"),Text("call><function=pc__terminal>bad</function></tool_call>"),rejected],"未执行"),
            new("strata-incomplete",[Text("结果："),Text("<tool_call>"),cut],"上限"),
            new("unflagged-cut",[Text("<tool_"),Text("call><function=phone_files>"),End("length")],"未执行"),
            new("unflagged-json",[Text("<tool_call>\n{\"name\":\"phone_files\"}</tool_call>"),End("stop")],"未执行"),
            new("plain-code",[Text("示例：\n~~~xml\n<tool_call>示例</tool_call>\n~~~"),End("stop")],"示例</tool_call>"),
            new("limit-clean",[limit,Text("已得到 731"),End("stop")],"已得到 731"),
            new("limit-length",[limit,Text("数据不全"),End("length")],"上限"),
            new("limit-xml",[limit,bad,End("stop")],"731",Requests:2),
            new("limit-empty",[limit,End("stop")],"731",Requests:2),
            new("limit-structured",[limit,ok,End("tool_calls")],"731",Requests:2),
            new("limit-retry-broken",[limit,bad],"未能生成可靠结论",[Text("半句")],Requests:2,Broken:true),
            new("limit-retry-xml",[limit,bad],"未能生成可靠结论",[bad],Requests:2),
            new("limit-retry-length",[limit,bad],"未能生成可靠结论",[Text("半句"),End("length")],Requests:2),
            new("limit-retry-empty",[limit,bad],"未能生成可靠结论",[End("stop")],Requests:2),
            new("limit-retry-structured",[limit,bad],"未能生成可靠结论",[ok,End("tool_calls")],Requests:2),
            new("limit-cut-result",[truncated,limit,Text("731"),End("stop")],"部分结果"),
            new("result-cut",[truncated,Text("731"),End("stop")],"部分结果"),
            new("limit-unicode",[limit,Text(new string('a',4095)+"🙂"),End("stop")],"🙂"),
            new("no-output",[End("stop")],"未返回"),
        };
        int failures=0;
        foreach(var t in tests){
            var handler=new Script(t);
            using var api=new Strata(18500,"",_=>{},handler);
            var model=(await api.Models(default)).Single();
            var prompt=t.Id=="x-fail-once"?"登录x并截一张首页图在回答中渲染出来":t.Id=="explicit-stop"?"请不要再调用工具，直接回答。":"请根据现有结果直接回答。";
            var request=JsonSerializer.SerializeToUtf8Bytes(new{model,strata_mcp=true,messages=new[]{new{role="user",content=prompt}},
                tools=new[]{new{type="function",function=new{name="get_time_info",parameters=new{type="object"}}}}});
            var output=new StringBuilder();int calls=0;
            try{
                await api.Chat(request,s=>{output.Append(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s)));return Task.CompletedTask;},default,
                    bytes=>{calls++;return Task.CompletedTask;},screenshot:receipt=>t.Id=="share-screen"&&receipt=="receipt"?Task.FromResult("verified preview"):throw new Exception("unrelated screenshot"));
                var text=output.ToString();
                if(!text.Contains(t.Expected)||calls!=t.Calls||handler.Requests!=t.Requests||
                  (t.Id!="plain-code" && (text.Contains("<tool_call")||text.Contains("半句"))))
                    throw new Exception($"calls={calls} requests={handler.Requests} output={text[..Math.Min(text.Length,60)]}");
                Console.WriteLine("PASS "+t.Id);
            }catch(Exception e){failures++;Console.WriteLine("FAIL "+t.Id+" "+e.Message);}
        }
        Console.WriteLine($"Tool regressions: {tests.Length-failures}/{tests.Length} passed");
        if(failures>0)Environment.ExitCode=1;
    }
}
