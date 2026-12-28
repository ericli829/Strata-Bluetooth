using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using System.Net;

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

string root=Directory.CreateTempSubdirectory().FullName;
try{
    var files=new Files(new(){["测试"]=root});
    var dir=J(files.Roots()).GetProperty("items")[0].GetProperty("id").GetString()!;
    string file=Path.Combine(root,"夜视.bin");
    byte[] content=RandomNumberGenerator.GetBytes(70001);
    File.WriteAllBytes(file,content);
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
    await LinkTests.Run(root);
}finally{Directory.Delete(root,true);}

class Fragments:MemoryStream{
    public override ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default)=>base.ReadAsync(b[..Math.Min(b.Length,Random.Shared.Next(1,17))],ct);
}
class Mock:HttpMessageHandler{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct){
        var body=req.Method==HttpMethod.Get?"""{"data":[{"id":"test"}]}""":
            "data: {\"choices\":\r\ndata: [{\"delta\":{\"content\":\"你好\"}}]}\r\n\r\ndata: {\"choices\":[{\"delta\":{\"content\":\"🙂\"}}]}\n\ndata: [DONE]\n\n";
        var s=new Fragments();s.Write(Encoding.UTF8.GetBytes(body));s.Position=0;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(s)});
    }
}
