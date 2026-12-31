using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// The encrypted transcript is independent of the Bluetooth frame/receipt buffer.
// Only completed tool batches or assistant text can bridge an unconfirmed gap.
sealed partial class ContextCache {
    record Gap(int Start,int End,string Prefix);
    record Snapshot(string Request,JsonArray Rows,List<Gap> Gaps,Checkpoint? Summary,bool Pending);
    string? folder;
    string device="";
    Action<string>? log;
    int epoch;
    readonly Dictionary<string,string> outstanding=new();
    const int MaxBytes=8*1024*1024;
    static string Digest(string key)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    string FileName(string key)=>Path.Combine(folder!,Digest(device+"|"+key)+".ctx");
    static bool Recoverable(Exception e)=>e is IOException or UnauthorizedAccessException or CryptographicException or JsonException;
    public void Bind(string root,string peer,Action<string> trace){
        lock(entries){
            if(peer!=device){epoch++;entries.Clear();outstanding.Clear();}
            device=peer;folder=root;log=trace;
            Prune();
        }
    }
    public void Unbind(){
        lock(entries){
            Clear();
            device="";
            folder=null;
        }
    }
    public void Prune(bool clear=false){
        lock(entries){
            if(folder==null || !Directory.Exists(folder))return;
            try{
                var cutoff=DateTime.UtcNow.AddDays(-7);
                var directory=new DirectoryInfo(folder);
                foreach(var tmp in directory.GetFiles("*.ctx.tmp"))
                    if(clear || tmp.LastWriteTimeUtc<DateTime.UtcNow.AddHours(-1))tmp.Delete();
                var files=directory.GetFiles("*.ctx").OrderByDescending(f=>f.LastWriteTimeUtc);
                int count=0;
                foreach(var f in files)
                    if(clear || f.LastWriteTimeUtc<cutoff || ++count>32)f.Delete();
            }catch(Exception e)when(Recoverable(e)){log?.Invoke("context_prune_failed");}
        }
    }
    Snapshot? Load(string key){
        try{
            var path=FileName(key);
            var f=new FileInfo(path);
            if(!f.Exists || f.Length>MaxBytes+4096 || f.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-7))return null;
            var plain=ProtectedData.Unprotect(File.ReadAllBytes(path),Encoding.UTF8.GetBytes(Path.GetFileName(path)),DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Snapshot>(plain);
        }catch(Exception e)when(Recoverable(e)){log?.Invoke("context_cache_invalid");return null;}
    }
    void Store(string key,Snapshot state){
        var path=FileName(key);
        var tmp=path+".tmp";
        try{
            var plain=JsonSerializer.SerializeToUtf8Bytes(state);
            if(plain.Length>MaxBytes){log?.Invoke("context_cache_limit");return;}
            Directory.CreateDirectory(folder!);
            var encrypted=ProtectedData.Protect(plain,Encoding.UTF8.GetBytes(Path.GetFileName(path)),DataProtectionScope.CurrentUser);
            File.WriteAllBytes(tmp,encrypted);
            File.Move(tmp,path,true);
            Prune();
        }catch(Exception e)when(Recoverable(e)){log?.Invoke("context_cache_write_failed");}
        finally{try{File.Delete(tmp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    public void Confirm(string request){
        lock(entries){
            if(!outstanding.Remove(request,out var key))return;
            var state=Load(key);
            if(state?.Request!=request || !state.Pending)return;
            state.Gaps.RemoveAt(state.Gaps.Count-1);
            Store(key,state with{Pending=false});
        }
    }
    // Never substitute an edited response, regenerate, or unmatched tool result.
    static bool Repair(JsonArray raw,Snapshot snapshot,Gap gap){
        int start=gap.Start,end=gap.End;
        if(start>=raw.Count || Hash(raw,start)!=gap.Prefix)return false;
        int pos=start;
        while(pos<raw.Count && raw[pos]!["role"]!.ToString()!="user"){
            if(pos>=end)return false;
            var sent=raw[pos]!;
            var saved=snapshot.Rows[pos]!;
            if(!JsonNode.DeepEquals(sent,saved)){
                if(sent["role"]?.ToString()!="assistant" || sent["tool_calls"]!=null ||
                    saved["role"]?.ToString()!="assistant" ||
                    !saved["content"]!.ToString().StartsWith(sent["content"]!.ToString(),StringComparison.Ordinal) ||
                    pos+1>=raw.Count || raw[pos+1]!["role"]!.ToString()!="user")return false;
            }
            pos++;
        }
        if(pos==raw.Count || (pos==end && JsonNode.DeepEquals(raw[pos-1],snapshot.Rows[pos-1])))return false;
        for(int i=pos-1;i>=start;i--)raw.RemoveAt(i);
        for(int i=start;i<end;i++)raw.Insert(i,snapshot.Rows[i]!.DeepClone());
        return true;
    }
    public Action<int,string>? Begin(string key,string request,JsonArray raw,out bool repaired){
        repaired=false;
        lock(entries){
            if(folder==null || device=="" || request=="" || key=="")return null;
            var session=epoch;
            var gaps=new List<Gap>();
            if(Load(key) is {} prior){
                foreach(var gap in prior.Gaps)
                    if(Repair(raw,prior,gap)){gaps.Add(gap);repaired=true;}
                if(prior.Summary!=null)entries[key]=prior.Summary;
            }
            var start=raw.Count;
            var prefix=Hash(raw,start);
            return (complete,text)=>{
                lock(entries){
                    if(session!=epoch)return;
                    var rows=new JsonArray();
                    for(int i=0;i<complete;i++){
                        var row=raw[i]!;
                        if(row["content"] is JsonArray blocks){
                            rows.Add(new JsonObject{["role"]="user",["content"]=string.Join("\n",blocks.Select(b=>b?["text"]?.ToString()??"[图片未缓存]"))});
                        }else rows.Add(row.DeepClone());
                    }
                    if(text.Length>0)rows.Add(new JsonObject{["role"]="assistant",["content"]=text});
                    bool pending=rows.Count>start;
                    var saved=new List<Gap>(gaps);
                    if(pending)saved.Add(new Gap(start,rows.Count,prefix));
                    Store(key,new(request,rows,saved,entries.GetValueOrDefault(key),pending));
                    if(pending){
                        if(outstanding.Count>=32)outstanding.Remove(outstanding.Keys.First());
                        outstanding[request]=key;
                    }
                }
            };
        }
    }
}
