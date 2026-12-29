using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// One proposal per tool call, valid only on its originating authenticated link.
sealed class WriteRequests {
    record Proposal(string Path,string Content,long Until);
    readonly ConcurrentDictionary<string,Proposal> pending=new();
    public byte[] Offer(byte[] call){
        var tool=JsonSerializer.Deserialize<JsonElement>(call);
        if(tool.GetProperty("name").GetString()!="pc_request_write")return call;
        var args=JsonSerializer.Deserialize<JsonElement>(tool.GetProperty("input").GetString()!);
        string Field(string k)=>args.TryGetProperty(k,out var x)&&x.ValueKind==JsonValueKind.String?x.GetString()!:"";
        var path=Field("path").Replace('/','\\');
        var content=Field("content");
        var now=Environment.TickCount64;
        foreach(var pair in pending)if(pair.Value.Until<now)pending.TryRemove(pair.Key,out _);
        string proposal="";
        if(pending.Count<16 && path.Length is >3 and <=512 && Encoding.UTF8.GetByteCount(content) is >0 and <=8192){
            proposal=Guid.NewGuid().ToString("N");
            pending[proposal]=new(path,content,now+300000);
        }else{path="";content="";}
        var input=JsonSerializer.Serialize(new{path,content,proposal},new JsonSerializerOptions{
            Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
        var result=JsonSerializer.SerializeToUtf8Bytes(new{id=tool.GetProperty("id"),name="pc_request_write",input},
            new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
        if(result.Length>32768)throw new InvalidDataException();
        return result;
    }
    public object Confirm(string proposal,string path,string sha256,CancellationToken ct){
        if(!pending.TryRemove(proposal,out var p)||p.Until<Environment.TickCount64||path!=p.Path)
            throw new IOException("EXPIRED");
        var bytes=Encoding.UTF8.GetBytes(p.Content);
        if(!Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha256,StringComparison.OrdinalIgnoreCase))
            throw new IOException("EXPIRED");
        ct.ThrowIfCancellationRequested();
        Files.CreateApprovedText(path,bytes);
        return new{created=true,path,bytes=bytes.Length};
    }
}
