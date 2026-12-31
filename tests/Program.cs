using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using System.Net;
if(args is ["--cancel-smoke",var cancelPort]){
    var cred=new Windows.Security.Credentials.PasswordVault().Retrieve("StrataBluetooth","local");
    cred.RetrievePassword();
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(16));
    using var service=new Strata(int.Parse(cancelPort),cred.Password,_=>{});
    var model=(await service.Models(deadline.Token)).First();
    byte[] Request(string prompt)=>JsonSerializer.SerializeToUtf8Bytes(new{model,effort="off",strata_mcp=false,max_tokens=256,
        messages=new[]{new{role="user",content=prompt}}});
    using var stopSmoke=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
    bool began=false;
    try{
        await service.Chat(Request("Count from 1 to 400, separated by spaces."),part=>{
            began=true;stopSmoke.Cancel();return Task.CompletedTask;
        },stopSmoke.Token);
    }catch(Exception)when(began && stopSmoke.IsCancellationRequested && !deadline.IsCancellationRequested){}
    if(!began)throw new Exception("Did not receive output");
    var answer=new StringBuilder();
    await service.Chat(Request("Reply only OK."),part=>{answer.Append(part);return Task.CompletedTask;},deadline.Token);
    if(!answer.ToString().Contains("OK"))throw new Exception("No answer after stopSmoke");
    Console.WriteLine("PASS local SSE cancelled after output and subsequent request received OK");
    return;
}
if(args is ["--context-smoke",var portStr]){
    var cred=new Windows.Security.Credentials.PasswordVault().Retrieve("StrataBluetooth","local");
    cred.RetrievePassword();
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(14));
    var hostPath=portStr=="host"?(string?)Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\StrataBluetooth","HostExecutable",null):null;
    using var service=hostPath==null?new Strata(int.Parse(portStr),cred.Password,_=>{}):
        new Strata(0,cred.Password,_=>{},resolve:()=>HostPort.Resolve(hostPath),hostExecutable:hostPath);
    var model=(await service.Models(deadline.Token)).First();
    var payload=JsonSerializer.SerializeToUtf8Bytes(new{model,max_tokens=24,strata_mcp=false,effort="off",temperature=0,
        messages=new[]{new{role="user",content="Reply only OK."}}});
    var count=await service.Measure(System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject(),deadline.Token);
    var sample=System.Text.Json.Nodes.JsonNode.Parse("""
        {"model":"unused","effort":"medium","messages":[{"role":"user","content":"sample"},
        {"role":"assistant","content":"","tool_calls":[{"id":"test","type":"function","function":{"name":"pc_system_python","arguments":"{}"}}]},
        {"role":"tool","tool_call_id":"test","content":"712"}],"tools":[{"type":"function","function":{"name":"pc_system_python","parameters":{"type":"object"}}}]}
        """)!.AsObject();
    sample["model"]=model;
    sample["messages"]![2]!["content"]=new string('a',90000);
    Console.WriteLine("Long tool input count "+await service.Measure(sample,deadline.Token));
    Strata.Usage? stats=null;
    await service.Chat(payload,part=>Task.CompletedTask,deadline.Token,usage:s=>stats=s);
    if(count<=0||stats==null||stats.prompt<=0||stats.completion<=0)throw new Exception("No usage");
    Console.WriteLine($"PASS context={service.ContextLength} preflight={count} prompt={stats.prompt} generated={stats.completion} cached={stats.cached}");
    return;
}
if(args is ["--regression"]){await ToolRegression.Run();return;}
if(args is ["--route",var scenario,var image]){await MediaRoute.Run(scenario,image);return;}
if(args is ["--prompts",var promptFile,var filter]){await PromptTests.Run(promptFile,filter);return;}

if(args is ["--check-shares",..]){
    var shareTest=new Files(args.Skip(1).ToDictionary(p=>p,p=>p));
    var rootResult=J(shareTest.Roots());
    foreach(var entry in rootResult.GetProperty("items").EnumerateArray()){
        var listed=J(shareTest.List(entry.GetProperty("id").GetString()!,"",0,"name",CancellationToken.None));
        Console.WriteLine($"{entry.GetProperty("name")} visible first page: {listed.GetProperty("items").GetArrayLength()}");
    }
    Check(rootResult.GetProperty("skipped").GetInt32()==0);
    return;
}
if(args is ["--skills",var skillHost]){
    var cred=new Windows.Security.Credentials.PasswordVault().Retrieve("StrataBluetooth","local");
    cred.RetrievePassword();
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(22));
    using var service=new Strata(HostPort.Resolve(skillHost),cred.Password,_=>{});
    var model=(await service.Models(deadline.Token)).First();
    var payload=JsonSerializer.SerializeToUtf8Bytes(new{model,max_tokens=200,strata_mcp=true,effort="off",temperature=0,
        messages=new[]{new{role="user",content="请只用 disk__read_text_file 读取 qwen-image-2-1-prompter 技能的 SKILL.md。不要执行脚本。读完仅返回技能名称及一个引用文件的文件名。"}}});
    await service.Chat(payload,part=>{Console.Write(part);return Task.CompletedTask;},deadline.Token,trace:Console.WriteLine);
    return;
}
if(args is ["--vision",var visionHost,var imageFile]){
    var cred=new Windows.Security.Credentials.PasswordVault().Retrieve("StrataBluetooth","local");
    cred.RetrievePassword();
    using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(18));
    using var vision=new Strata(HostPort.Resolve(visionHost),cred.Password,_=>{});
    var model=(await vision.Models(limit.Token)).First();
    var url="data:image/jpeg;base64,"+Convert.ToBase64String(File.ReadAllBytes(imageFile));
    var payload=JsonSerializer.SerializeToUtf8Bytes(new{model,max_tokens=32,effort="off",temperature=0,
        messages=new[]{new{role="user",content=new object[]{new{type="image_url",image_url=new{url}},
        new{type="text",text="Which colors are on the left and right of the image? Reply using two English color names only."}}}}});
    await vision.Chat(payload,part=>{Console.Write(part);return Task.CompletedTask;},limit.Token);
    return;
}
if(args is ["--live-tools",var host]){
    var credential=new Windows.Security.Credentials.PasswordVault().Retrieve("StrataBluetooth","local");
    credential.RetrievePassword();
    using var limited=new CancellationTokenSource(TimeSpan.FromSeconds(14));
    using var live=new Strata(HostPort.Resolve(host),credential.Password,_=>{});
    var name=(await live.Models(limited.Token)).First();
    var request=JsonSerializer.SerializeToUtf8Bytes(new{model=name,effort="low",max_tokens=512,temperature=0,
        messages=new[]{new{role="user",content="Call get_time_info now to obtain the exact current time. Do not answer without calling it."}},
        tools=new[]{new{type="function",function=new{name="get_time_info",description="Get current time",parameters=new{type="object",properties=new{}}}}}});
    int count=0,reasoningFragments=0;
    string callId="";
    await live.Chat(request,_=>Task.CompletedTask,limited.Token,bytes=>{
        Check(J(JsonSerializer.Deserialize<JsonElement>(bytes)).GetProperty("name").GetString()=="get_time_info");
        callId=JsonSerializer.Deserialize<JsonElement>(bytes).GetProperty("id").GetString()!;
        count++;return Task.CompletedTask;
    },reasoning:_=>{reasoningFragments++;return Task.CompletedTask;});
    Console.WriteLine($"Live model valid time calls: {count}; reasoning fragments: {reasoningFragments}");
    Check(count==1);
    var follow=JsonSerializer.SerializeToUtf8Bytes(new{model=name,effort="off",max_tokens=128,
        messages=new object[]{
            new{role="user",content="What time is it? Repeat the time from the tool in HH:mm format."},
            new{role="assistant",content="",tool_calls=new[]{new{id=callId,type="function",function=new{name="get_time_info",arguments="{}"}}}},
            new{role="tool",tool_call_id=callId,content="Synthetic test time 13:47"}}});
    var answer=new StringBuilder();
    await live.Chat(follow,part=>{answer.Append(part);return Task.CompletedTask;},limited.Token);
    Check(answer.ToString().Contains("13:47"));
    Console.WriteLine("PASS live tool result replay");

    return;
}
if(args is ["--host",var executable]){
    Console.WriteLine($"Detected loopback port {HostPort.Resolve(executable)}");
    try{HostPort.Resolve(executable+".missing");throw new Exception("unexpected fallback");}
    catch(HttpRequestException){Console.WriteLine("PASS no fallback for unknown executable");}
    return;
}
if(args.Contains("--probe")){
    var id=Windows.Devices.Bluetooth.Rfcomm.RfcommServiceId.FromUuid(Guid.Parse("bcca0ff8-a0ef-48fd-b4fb-e74cbe712071"));
    var p=await Windows.Devices.Bluetooth.Rfcomm.RfcommServiceProvider.CreateAsync(id).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    using var listener=new Windows.Networking.Sockets.StreamSocketListener();
    var incoming=new TaskCompletionSource<Windows.Networking.Sockets.StreamSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
    listener.ConnectionReceived+=(_,e)=>{var s=e.Socket;if(!incoming.TrySetResult(s))s.Dispose();};
    await listener.BindServiceNameAsync(id.AsString(),Windows.Networking.Sockets.SocketProtectionLevel.BluetoothEncryptionWithAuthentication).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    p.StartAdvertising(listener,false);
    try{
        if(args.Contains("--incoming")){
            Console.WriteLine("Waiting up to 12 seconds for one Bluetooth connection");
            using var s=await incoming.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Console.WriteLine($"Protection={s.Information.ProtectionLevel} HostType={s.Information.RemoteHostName.Type}");
            using var d=await Windows.Devices.Bluetooth.BluetoothDevice.FromHostNameAsync(s.Information.RemoteHostName).AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            Console.WriteLine($"Device found={d!=null} paired={d?.DeviceInformation.Pairing.IsPaired}");
            if(d?.DeviceInformation.Pairing.IsPaired==true){
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var probeWire=new Wire(s.InputStream.AsStreamForRead(),s.OutputStream.AsStreamForWrite());
                if(args.Contains("--phone-tools")){
                    using var settings=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\StrataBluetooth");
                    if(s.Information.RemoteHostName.Type!=Windows.Networking.HostNameType.Bluetooth ||
                       d.BluetoothAddress==0 || d.BluetoothAddress.ToString("X12")!=settings?.GetValue("Device") as string)
                        throw new UnauthorizedAccessException();
                    var cred=new Windows.Security.Credentials.PasswordVault().Retrieve("StrataBluetooth","local");
                    cred.RetrievePassword();
                    using var endpoint=new Strata(HostPort.Resolve((string)settings.GetValue("HostExecutable")!),cred.Password,_=>Console.WriteLine("models_ok"));
                    timeout.CancelAfter(TimeSpan.FromSeconds(17));
                    var session=new Session(probeWire,endpoint,new Files(new()),Console.WriteLine);
                    try{await session.Run(timeout.Token);}catch(OperationCanceledException)when(timeout.IsCancellationRequested){}
                    return;
                }
                var frame=await probeWire.Read(timeout.Token);
                Console.WriteLine($"Valid hello={frame.op=="hello"&&frame.seq==0&&frame.body.Length==0}");
                if(args.Contains("--hold"))await Task.Delay(3500);
            }
        }
    }finally{p.StopAdvertising();}
    Console.WriteLine("PASS RFCOMM registration and authenticated bind");
    return;
}
static void Check(bool ok){if(!ok)throw new Exception("assertion failed");}
static async Task Reject(Func<Task> run){
    try{await run();}catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or KeyNotFoundException or OperationCanceledException){return;}
    throw new Exception("unexpected success");
}
static JsonElement J(object o)=>JsonSerializer.SerializeToElement(o);
var ct=CancellationToken.None;
var tools=new PhoneTools(J(new{tools=new[]{new{type="function",function=new{name="get_time_info",parameters=new{type="object"}}}}}));
tools.Append(J(new[]{new{index=0,id="time1",function=new{name="get_time_",arguments="{"}}}));
tools.Append(J(new[]{new{index=0,function=new{name="info",arguments="}"}}}));
var completed=JsonSerializer.Deserialize<JsonElement>(tools.Complete().Single());
Check(completed.GetProperty("name").GetString()=="get_time_info" && completed.GetProperty("input").GetString()=="{}");
tools.Truncated=true;
await Reject(()=>Task.FromResult(tools.Complete()));
await Reject(()=>Task.FromResult(tools.History(J(new[]{new{role="tool",tool_call_id="fake",content="x"}}))));
await Reject(()=>Task.FromResult(new PhoneTools(J(new{tools=new[]{new{type="function",function=new{name="file.confirm",parameters=new{type="object"}}}}}))));
Console.WriteLine("PASS split tool arguments, truncation, unmatched results, file operation denial");
object[] ImageRequest(string url)=>tools.History(J(new[]{new{role="user",content=new object[]{
    new{type="text",text="image"},new{type="image_url",image_url=new{url}}}}}));
Check(J(ImageRequest("data:image/jpeg;base64,/9j/2Q=="))[0].GetProperty("content").GetArrayLength()==2);
await Reject(()=>Task.FromResult(ImageRequest("file:///C:/private.jpg")));
await Reject(()=>Task.FromResult(ImageRequest("https://example.com/private.jpg")));
var data=RandomNumberGenerator.GetBytes(32768);
using var stream=new Fragments();
var wire=new Wire(stream,stream);
for(int i=0;i<8;i++)await wire.Send("echo","中文🙂",i,new{},data,ct);
stream.Position=0;
for(int i=0;i<8;i++){
    var f=await wire.Read(ct);
    Check(f.request=="中文🙂"&&f.seq==i&&data.SequenceEqual(f.body));
}
foreach(byte[] bad in new byte[][]{[255,255,255,255],[0,0,64,1],[0,0,0,4,1]})
    await Reject(()=>new Wire(new MemoryStream(bad),stream).Read(ct));
Console.WriteLine("PASS fragmented frames, UTF-8, binary, malformed lengths");

using var api=new Strata(18500,"",_=>{},new Mock());
Check((await api.Models(ct)).Single()=="test");
var chat="""{"model":"test","messages":[{"role":"user","content":"你好"}]}"""u8.ToArray();
var result="";
await api.Chat(chat,s=>{result+=s;return Task.CompletedTask;},ct);
Check(result=="你好🙂");
using var stop=new CancellationTokenSource();
await Reject(()=>api.Chat(chat,s=>{stop.Cancel();return Task.CompletedTask;},stop.Token));
Console.WriteLine("PASS mock models, split multiline SSE, cancellation");
using(var limitedApi=new Strata(18500,"",_=>{},new LimitMock())){
    await limitedApi.Models(ct);
    var summary="";
    await limitedApi.Chat("""{"model":"test","strata_mcp":true,"messages":[{"role":"user","content":"总结"}]}"""u8.ToArray(),s=>{summary+=s;return Task.CompletedTask;},ct);
    Check(summary=="最终结论");
    Console.WriteLine("PASS round limit replaces split XML with one tool-free answer");
}

string root=Directory.CreateTempSubdirectory().FullName;
try{
    var privateStore=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"StrataBluetooth","EdgeProfiles");
    Check(Files.Protected(privateStore)&&Files.Protected(Path.Combine(privateStore,"x.com","test")));
    Check(!Files.Protected(privateStore+"-unrelated"));
    Check(Files.Protected(Path.Combine(Path.GetDirectoryName(privateStore)!,"Contexts","private.ctx")));
    Console.WriteLine("PASS private browser and context directories excluded from Bridge");
    {
        var py=new PythonRequests();
        if(py.Available){
            var code="print('手机审批')";
            var digest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
            JsonElement Offer(string source){
                var offered=py.Offer(JsonSerializer.SerializeToUtf8Bytes(new{id="demo",name="pc_system_python",input=JsonSerializer.Serialize(new{code=source})}));
                return JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Deserialize<JsonElement>(offered).GetProperty("input").GetString()!);
            }
            string PythonTicket()=>Offer(code).GetProperty("proposal").GetString()!;
            var cwd=Offer(code).GetProperty("workspace").GetString()!;
            var ticketId=PythonTicket();
            Check(ticketId.Length==32);
            Check(Offer("print(1)\u202E").GetProperty("proposal").GetString()=="");
            await Reject(()=>new PythonRequests().Confirm(ticketId,cwd,digest,ct));
            await Reject(()=>py.Confirm(PythonTicket(),cwd+"x",digest,ct));
            await Reject(()=>py.Confirm(PythonTicket(),cwd,"wrong",ct));
            var pyResult=J(await py.Confirm(ticketId,cwd,digest,ct));
            Check(pyResult.GetProperty("exit").GetInt32()==0 && pyResult.GetProperty("stdout").GetString()!.Trim()=="手机审批");
            await Reject(()=>py.Confirm(ticketId,cwd,digest,ct));
            Console.WriteLine("PASS phone Python approval, Unicode, tamper, session and replay rejection");
        }
        var requests=new WriteRequests();
        string target=Path.Combine(root,"说明.txt");
        string body="单次批准";
        string hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        string Propose(string path){
            var message=requests.Offer(JsonSerializer.SerializeToUtf8Bytes(new{id="pending",name="pc_request_write",
                input=JsonSerializer.Serialize(new{path,content=body})}));
            var input=JsonSerializer.Deserialize<JsonElement>(message).GetProperty("input").GetString();
            return JsonSerializer.Deserialize<JsonElement>(input!).GetProperty("proposal").GetString()!;
        }
        var key=Propose(target);
        Check(!File.Exists(target));
        await Reject(()=>Task.FromResult(new WriteRequests().Confirm(key,target,hash,ct)));
        await Reject(()=>Task.FromResult(requests.Confirm(Propose(target),target,"wrong",ct)));
        await Reject(()=>Task.FromResult(requests.Confirm(Propose(target),target+"x",hash,ct)));
        var script=Path.ChangeExtension(target,"cmd");
        await Reject(()=>Task.FromResult(requests.Confirm(Propose(script),script,hash,ct)));
        requests.Confirm(key,target,hash,ct);
        Check(File.ReadAllText(target)==body);
        await Reject(()=>Task.FromResult(requests.Confirm(key,target,hash,ct)));
        await Reject(()=>Task.FromResult(requests.Confirm(Propose(target),target,hash,ct)));
        File.Delete(target);
        Console.WriteLine("PASS one-time write, link isolation, tamper, extension, overwrite and replay rejection");
    }
    {
        var visible=new Files(new(){["test"]=root});
        byte[] sample=[255,216,255,217];
        var sha=Convert.ToHexString(SHA256.HashData(sample)).ToLowerInvariant();
        var photo=Path.Combine(root,"strata-web-"+sha+".jpg");
        var receipt="strata-web:"+sha+"\nmetadata";
        File.WriteAllBytes(photo,sample);
        System.Text.Json.JsonElement metadata=default;
        Check((await visible.ScreenshotLink(receipt,ct,root,x=>metadata=System.Text.Json.JsonSerializer.SerializeToElement(x))).Contains("![网页截图](pcimg:///"));
        Check(metadata.GetProperty("sha256").GetString()==sha && metadata.GetProperty("size").GetInt64()==sample.Length);
        var resolved=System.Text.Json.JsonSerializer.SerializeToElement(visible.Resolve(metadata.GetProperty("path").GetString()!,metadata.GetProperty("version").GetString()));
        var prepared=System.Text.Json.JsonSerializer.SerializeToElement(visible.Prepare(resolved.GetProperty("id").GetString()!,"shot"));
        var receivedShot=new MemoryStream();
        Check(receivedShot.Length==0);
        await visible.Download(prepared.GetProperty("ticket").GetString()!,"shot",(_,bytes)=>receivedShot.WriteAsync(bytes).AsTask(),ct);
        Check(receivedShot.ToArray().SequenceEqual(sample));
        var rootItem=System.Text.Json.JsonSerializer.SerializeToElement(visible.Roots()).GetProperty("items")[0];
        var listing=System.Text.Json.JsonSerializer.SerializeToElement(visible.List(rootItem.GetProperty("id").GetString()!,"",0,"name",ct));
        Check(listing.GetProperty("directoryPath").GetString()==root);
        await Reject(()=>new Files(new()).ScreenshotLink(receipt,ct,root));
        await Reject(()=>visible.ScreenshotLink("strata-web:../other",ct,root));
        File.WriteAllBytes(photo,[255,216,0,255,217]);
        await Reject(()=>visible.ScreenshotLink(receipt,ct,root));
        File.Delete(photo);
        Console.WriteLine("PASS screenshot link, revoked sharing, invalid receipt and replaced image");
    }
    var mixed=J(new Files(new(){["测试"]=root,["missing"]=Path.Combine(root,Guid.NewGuid().ToString())}).Roots());
    Check(mixed.GetProperty("items").GetArrayLength()==1&&mixed.GetProperty("skipped").GetInt32()==1);
    var files=new Files(new(){["测试"]=root});
    var dir=J(files.Roots()).GetProperty("items")[0].GetProperty("id").GetString()!;
    string file=Path.Combine(root,"夜视.bin");
    byte[] content=RandomNumberGenerator.GetBytes(70001);
    File.WriteAllBytes(file,content);
    var picture=Path.Combine(root,"测试 图片.jpg");
    File.WriteAllBytes(picture,content);
    using(var received=new MemoryStream()){
        var preview=new Files(new(){["test"]=root});
        var meta=J(preview.Resolve(picture));
        var revision=meta.GetProperty("version").GetString()!;
        Check(preview.Reads==0 && revision.Length==64);
        Check(J(preview.Resolve(root,null,"图片")).GetProperty("items")[0].GetProperty("version").GetString()==revision);
        var reconnect=new Files(new(){["test"]=root});
        Check(J(reconnect.Resolve(picture,revision)).GetProperty("size").GetInt64()==content.Length);
        try{reconnect.Resolve(picture,"wrong");throw new Exception("stale accepted");}
        catch(IOException e)when(e.Message=="STALE_FILE"){}
        try{new Files(new()).Resolve(picture,revision);throw new Exception("revoked accepted");}
        catch(UnauthorizedAccessException){}
        Check(reconnect.Reads==0);
        Console.WriteLine("PASS attachment metadata, list, reconnect, revision and revocation");
        await preview.Preview(picture,(offset,data)=>{Check(offset==received.Length);received.Write(data);return Task.CompletedTask;},ct);
        Check(received.ToArray().SequenceEqual(content));
        await Reject(()=>preview.Preview(file,(_,_)=>Task.CompletedTask,ct));
        await Reject(()=>preview.Preview(Path.Combine(root,"..","unshared.jpg"),(_,_)=>Task.CompletedTask,ct));
    }
    File.Delete(picture);
    Console.WriteLine("PASS vision blocks, image preview chunks, unshared path and non-image denial");
    for(int i=0;i<1000;i++)File.WriteAllBytes(Path.Combine(root,$"x{i}.txt"),[]);
    string Find(string q)=>J(files.List(dir,q,0,"name",ct)).GetProperty("items")[0].GetProperty("id").GetString()!;
    string Ticket(string id)=>J(files.Prepare(id,"r")).GetProperty("ticket").GetString()!;
    Check(J(files.List(dir,"",994,"name",ct)).GetProperty("next").GetInt32()==-1);
    var id=Find("夜视");
    using var output=new MemoryStream();
    Task<object> Get(string t)=>files.Download(t,"r",(at,b)=>{Check(at==output.Length);output.Write(b);return Task.CompletedTask;},ct);
    await Reject(()=>Task.FromResult(files.Prepare(@"..\secret","r")));
    var ticket=Ticket(id);files.Reject(ticket);await Reject(()=>Get(ticket));
    ticket=Ticket(id);files.Now=()=>long.MaxValue;await Reject(()=>Get(ticket));
    files.Now=()=>0;
    ticket=Ticket(id);File.Move(file,file+".old");File.WriteAllBytes(file,content);
    await Reject(()=>Get(ticket));
    Check(files.Reads==0&&output.Length==0);
    Console.WriteLine("PASS 1001 entries, reject, expiry, replacement, zero content reads");
    await Get(Ticket(Find("x0.")));
    ticket=Ticket(Find("夜视.bin"));
    var done=J(await Get(ticket));
    Check(files.Reads==3&&output.ToArray().SequenceEqual(content)&&done.GetProperty("sha256").GetString()==Convert.ToHexString(SHA256.HashData(content)));
    await Reject(()=>Get(ticket));
    using var cancel=new CancellationTokenSource();
    await Reject(()=>files.Download(Ticket(Find("夜视")),"r",(_,_)=>{cancel.Cancel();return Task.CompletedTask;},cancel.Token));
    Check(files.Reads==4);
    Console.WriteLine("PASS empty and multi-block SHA256, replay, mid-transfer abort");
    // Expired challenges must not exhaust the session's outstanding ticket limit.
    long clock=0;
    files.Now=()=>clock;
    for(int i=0;i<130;i++){Ticket(id);clock+=60001;}
    Check(files.Reads==4);
    var another=new Files(new(){["测试"]=root});
    await Reject(()=>another.Download(Ticket(id),"r",(_,_)=>Task.CompletedTask,ct));
    Check(another.Reads==0);
    Console.WriteLine("PASS expired ticket reclamation and cross-session denial");
    await LinkTests.Run(root);await AgentTests.Run();
}finally{Directory.Delete(root,true);}

class Fragments:MemoryStream{
    public override ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default)=>base.ReadAsync(b[..Math.Min(b.Length,Random.Shared.Next(1,17))],ct);
}
class LimitMock:HttpMessageHandler{
    int count;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
        if(req.Method==HttpMethod.Get)return new(HttpStatusCode.OK){Content=new StringContent("""{"data":[{"id":"test"}]}""")};
        var json=JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsStringAsync(ct));
        if(++count>2||count==2&&(json.GetProperty("strata_mcp").GetBoolean()||json.TryGetProperty("tools",out _)))throw new Exception("unsafe retry");
        var events=count==1?new[]{"{\"strata_mcp\":{\"event\":\"limit\"}}","{\"choices\":[{\"delta\":{\"content\":\"<tool_\"}}]}","{\"choices\":[{\"delta\":{\"content\":\"call>bad\"}}]}"}:
            new[]{"{\"choices\":[{\"delta\":{\"content\":\"最终结论\"}}]}"};
        return new(HttpStatusCode.OK){Content=new StringContent(string.Concat(events.Select(x=>"data: "+x+"\n\n"))+
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")};
    }
}
class Mock:HttpMessageHandler{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
        var body=req.Method==HttpMethod.Get?"""{"data":[{"id":"test"}]}""":
            "data: {\"choices\":\r\ndata: [{\"delta\":{\"content\":\"你好\"}}]}\r\n\r\ndata: {\"choices\":[{\"delta\":{\"content\":\"🙂\"}}]}\n\ndata: [DONE]\n\n";
        var s=new Fragments();s.Write(Encoding.UTF8.GetBytes(body));s.Position=0;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(s)});
    }
}
