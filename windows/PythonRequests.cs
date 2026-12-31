using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Only a paired phone can redeem a code proposal issued on the same live session.
sealed class PythonRequests {
    internal const int MaxSeconds=120;
    record Proposal(string Code,int Seconds,long Until);
    readonly ConcurrentDictionary<string,Proposal> pending=new();
    readonly string exe=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Microsoft","WindowsApps","python.exe");
    readonly string workspace=Environment.GetEnvironmentVariable("STRATA_WORKSPACE",EnvironmentVariableTarget.User)??"";
    public bool Available=>File.Exists(exe)&&Path.IsPathFullyQualified(workspace)&&Directory.Exists(workspace);
    static readonly JsonSerializerOptions json=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    public byte[] Offer(byte[] call){
        var tool=JsonSerializer.Deserialize<JsonElement>(call);
        if(tool.GetProperty("name").GetString()!="pc_system_python")return call;
        var args=JsonSerializer.Deserialize<JsonElement>(tool.GetProperty("input").GetString()!);
        var code=args.TryGetProperty("code",out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()!:"";
        code=code.Replace("\r\n","\n");
        var seconds=args.TryGetProperty("timeout_seconds",out var limit)&&limit.ValueKind==JsonValueKind.Number&&limit.TryGetInt32(out var n)?Math.Clamp(n,1,MaxSeconds):60;
        var now=Environment.TickCount64;
        foreach(var pair in pending)if(pair.Value.Until<now)pending.TryRemove(pair.Key,out _);
        string proposal="";
        if(Available && pending.Count<16 && !string.IsNullOrWhiteSpace(code) && Encoding.UTF8.GetByteCount(code)<=8192 &&
           !code.Any(c=>(char.IsControl(c)&&c is not ('\n' or '\t'))||char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format)){
            proposal=Guid.NewGuid().ToString("N");
            pending[proposal]=new(code,seconds,now+300000);
        }else code="";
        var input=JsonSerializer.Serialize(new{code,proposal,workspace,timeout_seconds=seconds},json);
        var result=JsonSerializer.SerializeToUtf8Bytes(new{id=tool.GetProperty("id"),name="pc_system_python",input},json);
        if(result.Length>32768)throw new InvalidDataException();
        return result;
    }
    static async Task<string> Capture(StreamReader reader,bool tail,CancellationToken ct){
        var text=new StringBuilder();
        char[] block=new char[2048];
        int n;
        while((n=await reader.ReadAsync(block.AsMemory(),ct))>0){
            if(tail){
                text.Append(block,0,n);
                if(text.Length>2001)text.Remove(0,text.Length-2001);
            }else text.Append(block,0,Math.Min(n,3601-text.Length));
        }
        return text.ToString();
    }
    // Called only for an explicit, bounded desktop lease supplied by the paired client.
    internal async Task<string> RunGranted(byte[] call,CancellationToken ct){
        var offered=JsonSerializer.Deserialize<JsonElement>(Offer(call));
        var args=JsonSerializer.Deserialize<JsonElement>(offered.GetProperty("input").GetString()!);
        var ticket=args.GetProperty("proposal").GetString()!;
        if(ticket.Length!=32)return JsonSerializer.Serialize(new{error="Invalid Python code, not executed"});
        var code=args.GetProperty("code").GetString()!;
        var digest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
        var result=await Confirm(ticket,workspace,digest,ct);
        return JsonSerializer.Serialize(result,json);
    }
    public async Task<object> Confirm(string proposal,string cwd,string sha256,CancellationToken ct){
        if(!pending.TryRemove(proposal,out var p)||p.Until<Environment.TickCount64||!Available||cwd!=workspace||
           !Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(p.Code))).Equals(sha256,StringComparison.OrdinalIgnoreCase))
            throw new IOException("EXPIRED");
        ct.ThrowIfCancellationRequested();
        var start=new ProcessStartInfo(exe){
            WorkingDirectory=workspace,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
        };
        start.Environment.Clear();
        foreach(var key in new[]{"SystemRoot","USERPROFILE","LOCALAPPDATA","APPDATA","TEMP","TMP","PATH","HTTPS_PROXY","HTTP_PROXY","NO_PROXY"})
            if(Environment.GetEnvironmentVariable(key) is string item)start.Environment[key]=item;
        foreach(var arg in new[]{"-P","-B","-X","utf8","-c","import sys;exec(compile(sys.stdin.read(),'<phone>','exec'))"})start.ArgumentList.Add(arg);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(p.Seconds*1000);
        var token=timeout.Token;
        using var process=Process.Start(start)??throw new IOException("PYTHON_START");
        using var registration=token.Register(()=>{try{process.Kill(true);}catch{}});
        try{
            var output=Capture(process.StandardOutput,false,token);
            var errors=Capture(process.StandardError,true,token);
            await process.StandardInput.WriteAsync(p.Code.AsMemory(),token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            var stdout=await output;
            var stderr=await errors;
            token.ThrowIfCancellationRequested();
            // Keep the exception tail. Wire headers are capped at 16 KiB after JSON escaping.
            var truncated=stdout.Length>3600||stderr.Length>2000;
            stdout=stdout[..Math.Min(3600,stdout.Length)];
            stderr=stderr[Math.Max(0,stderr.Length-2000)..];
            while(JsonSerializer.SerializeToUtf8Bytes(new{stdout,stderr}).Length>15000){
                if(stdout.Length>=stderr.Length)stdout=stdout[..(stdout.Length/2)];
                else stderr=stderr[(stderr.Length/2)..];
                truncated=true;
            }
            return new{exit=process.ExitCode,stdout,stderr,truncated};
        }catch(Exception)when(timeout.IsCancellationRequested && !ct.IsCancellationRequested){
            return new{error=$"Python timed out after {p.Seconds} seconds; check side effects before retrying."};
        }finally{if(!process.HasExited)try{process.Kill(true);}catch{}}
    }
}
