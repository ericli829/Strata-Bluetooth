using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Real Strata MCP and Bridge metadata checks. Emulate only the Android registration callback.
static class MediaRoute {
    public static async Task Run(string scenario,string file){
        var path=Path.GetFullPath(file);
        var folder=Path.GetDirectoryName(path)!;
        var phone=new Files(new(){["test"]=folder});
        var credential=new Windows.Security.Credentials.PasswordVault().Retrieve("StrataBluetooth","local");
        credential.RetrievePassword();
        using var settings=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\StrataBluetooth");
        using var service=new Strata(HostPort.Resolve((string)settings!.GetValue("HostExecutable")!),credential.Password,_=>{});
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(23));
        var model=(await service.Models(cts.Token)).First();
        bool show=scenario is "show" or "both" or "explicit";
        bool mobile=scenario=="phone";
        bool see=scenario!="show";
        string reference="asset:ref_"+Guid.NewGuid().ToString("N");
        var messages=new List<object>{new{role="system",content="Windows Strata，Android RikkaHub 蓝牙。pc_files 提供附件引用，用 ![文件名](完整ref) 展示，不会提供像素。"},
            new{role="user",content="电脑图片 "+path.Replace('\\','/')+"。"+(scenario switch {
                "show"=>"只贴出文件卡片，无需看内容。",
                "both"=>"看图后分别说出左边和右边的颜色，同时把图片贴给我。",
                "explicit"=>"请使用disk__read_media_file读取图片内容，描述画面左右颜色，再通过pc_files返回的引用将其展示。再试一次。",
                _=>"请看这张图，简短说出左边和右边各是什么颜色。"
            })}};
        if(scenario=="retry"){
            messages.Add(new{role="assistant",content="files__read_media_file 拒绝访问，只有工作区和 Shared 可用。需要复制吗？"});
            messages.Add(new{role="user",content="再试一次？"});
        }
        if(scenario=="follow"){
            messages.Clear();
            messages.Add(new{role="user",content="从电脑上找张图片贴出来。"});
            messages.Add(new{role="assistant",content="",tool_calls=new[]{new{id="prev",type="function",function=new{name="pc_files",arguments=JsonSerializer.Serialize(new{path=folder})}}}});
            messages.Add(new{role="tool",tool_call_id="prev",content=JsonSerializer.Serialize(new{items=new[]{new{path,name=Path.GetFileName(path),@ref=reference,status="metadata_only"}}})});
            messages.Add(new{role="assistant",content="![图片]("+reference+")"});
            messages.Add(new{role="user",content="描述一下"});
        }
        if(mobile){
            messages.Clear();
            messages.Add(new{role="system",content="Android 手机已授权目录。手机图片分析用 phone_files(action=view_image,path=相对路径)，需批准。电脑 MCP 无法读取手机。"});
            messages.Add(new{role="user",content="请看手机上的 primary/DCIM/test.jpg，描述左边和右边各是什么颜色。"});
        }
        var trace=new List<string>();
        var answer=new StringBuilder();
        int calls=0;
        for(int round=0;round<2;round++){
            var tools=new List<object>{new{type="function",function=new{name="pc_files",description="Windows Bridge shared file metadata only. Absolute path returns ref for ![name](ref). No image pixels.",parameters=new{type="object",properties=new{path=new{type="string"}}}}}};
            if(mobile)tools.Add(new{type="function",function=new{name="phone_files",description="Android storage only. view_image sends one approved image for visual analysis.",parameters=new{type="object",properties=new{path=new{type="string"},action=new{type="string",@enum=new[]{"list","search","read","view_image"}}},required=new[]{"action"}}}});
            var payload=JsonSerializer.SerializeToUtf8Bytes(new{model,messages,strata_mcp=true,max_tokens=220,temperature=0,effort="off",tools});
            JsonElement? call=null;
            await service.Chat(payload,s=>{answer.Append(s);return Task.CompletedTask;},cts.Token,bytes=>{
                calls++;call=JsonSerializer.Deserialize<JsonElement>(bytes);return Task.CompletedTask;
            },trace:e=>{trace.Add(e);Console.WriteLine(e);});
            if(call is not JsonElement c) break;
            var id=c.GetProperty("id").GetString();
            string input=c.GetProperty("input").GetString()!;
            string requested=JsonSerializer.Deserialize<JsonElement>(input).GetProperty("path").GetString()!;
            if(mobile){
                if(c.GetProperty("name").GetString()!="phone_files" || requested!="primary/DCIM/test.jpg" ||
                    JsonSerializer.Deserialize<JsonElement>(input).GetProperty("action").GetString()!="view_image")throw new Exception("Incorrect phone route");
                Console.WriteLine("phone_files view_image (simulated approval)");
                messages.Add(new{role="assistant",content=answer.ToString(),tool_calls=new[]{new{id,type="function",function=new{name="phone_files",arguments=input}}}});
                messages.Add(new{role="tool",tool_call_id=id,content="已准备单次视觉输入"});
                var url="data:image/jpeg;base64,"+Convert.ToBase64String(File.ReadAllBytes(path));
                messages.Add(new{role="user",content=new object[]{new{type="text",text="已批准的手机看图结果，按先前用户要求分析。"},new{type="image_url",image_url=new{url}}}});
                continue;
            }
            if(Path.GetFullPath(requested)!=path)throw new Exception("Unexpected path");
            var meta=JsonSerializer.SerializeToElement(phone.Resolve(path));
            Console.WriteLine("pc_files verified");
            messages.Add(new{role="assistant",content=answer.ToString(),tool_calls=new[]{new{id,type="function",function=new{name="pc_files",arguments=input}}}});
            messages.Add(new{role="tool",tool_call_id=id,content=JsonSerializer.Serialize(new{path,name=meta.GetProperty("name"),@ref=reference,status="metadata_only"})});
        }
        string text=answer.ToString();
        var reads=trace.Where(e=>e.StartsWith("mcp_call ")).ToArray();
        var ok=(see ? reads.SequenceEqual(new[]{"mcp_call disk__read_media_file"})&&trace.Contains("mcp_ok")&&Regex.IsMatch(text,@"(?i)(蓝|blue)[\s\S]*(橙|桔|orange)") : reads.Length==0)
            && calls==(show?1:0) && (!show || text.Contains("]("+reference+")")) && phone.Reads==0;
        if(mobile)ok=reads.Length==0 && calls==1 && Regex.IsMatch(text,@"(?i)(蓝|blue)[\s\S]*(橙|桔|orange)");
        Console.WriteLine($"{(ok?"PASS":"FAIL")} {scenario} {text[..Math.Min(text.Length,230)]}");
        if(!ok)Environment.ExitCode=1;
    }
}
