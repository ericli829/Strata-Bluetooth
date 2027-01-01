using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Per-turn metadata capability. Uses exactly the same path, reparse-point and revision checks
// as file.resolve. A ref is an identifier, never an authorization to read file bytes.
sealed class DesktopFiles(Files scope,CancellationToken revoked,DesktopFiles.References? registry=null){
    internal sealed class References {
        readonly Dictionary<string,string> ids=new();
        readonly Queue<string> order=new();
        public string Get(string version){
            lock(ids){
                if(ids.TryGetValue(version,out var found))return found;
                if(ids.Count>=512)ids.Remove(order.Dequeue());
                order.Enqueue(version);
                return ids[version]="asset:ref_"+Guid.NewGuid().ToString("N");
            }
        }
        public void Clear(){lock(ids){ids.Clear();order.Clear();}}
    }
    readonly References references=registry??new();
    public bool Available=>!revoked.IsCancellationRequested;
    static readonly JsonSerializerOptions json=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    object Describe(JsonElement item,string path){
        var name=item.GetProperty("name").GetString()!;
        var size=item.GetProperty("size").GetInt64();
        if(item.GetProperty("kind").GetString()=="dir")return new{name,path,size,directory=true};
        var version=item.GetProperty("version").GetString()!;
        var reference=references.Get(version);
        return new{name,path,size,version,@ref=reference,status="metadata_only"};
    }

    object Query(string input,CancellationToken ct){
        var args=JsonNode.Parse(input)!.AsObject();
        if(args.Any(p=>p.Key is not ("path" or "query" or "offset")))throw new InvalidDataException();
        var path=(args["path"]?.GetValue<string>()??"").Replace('/','\\');
        var query=args["query"]?.GetValue<string>()??"";
        int offset=args["offset"]?.GetValue<int>()??0;
        if(query.Length>256 || offset<0 || path.Length>1024)throw new InvalidDataException();
        if(path.Length==0)return new{sharedRoots=scope.SharedPaths()};
        if(!Path.IsPathFullyQualified(path) || path.StartsWith('\\'))throw new InvalidDataException();
        path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var result=JsonSerializer.SerializeToElement(scope.Resolve(path,query:query,offset:offset,ct:ct));
        if(!result.TryGetProperty("items",out var rows))return Describe(result,path);
        var items=new List<object>();
        var skipped=result.GetProperty("skipped").GetInt32();
        foreach(var row in rows.EnumerateArray()){
            var full=Path.Combine(path,row.GetProperty("name").GetString()!);
            if(full.Length>1024){skipped++;continue;}
            items.Add(Describe(row,full));
        }
        return new{items,skipped,nextOffset=result.GetProperty("next").GetInt32()};
    }

    public string Run(string input,CancellationToken ct){
        using var work=CancellationTokenSource.CreateLinkedTokenSource(ct,revoked);
        try{
            work.Token.ThrowIfCancellationRequested();
            var result=JsonSerializer.Serialize(Query(input,work.Token),json);
            work.Token.ThrowIfCancellationRequested();
            if(Encoding.UTF8.GetByteCount(result)>32768)
                return """{"error":"RESULT_TOO_LARGE","hint":"使用更具体的 query 缩小范围。"}""";
            return result;
        }catch(Exception)when(revoked.IsCancellationRequested && !ct.IsCancellationRequested){
            return """{"error":"REVOKED","hint":"文件授权已更改。停止查询，等待用户确认。"}""";
        }catch(Exception e)when(e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException){
            ct.ThrowIfCancellationRequested();
            var code=e is ArgumentException or InvalidOperationException or FormatException ? "INVALID_DATA":AgentRuntime.FailureCode(e,ct);
            return JsonSerializer.Serialize(new{error=code,hint=code switch{
                "ACCESS_DENIED"=>"仅限已共享目录，请核对共享根目录或请用户调整权限。",
                "NOT_FOUND"=>"文件或目录已不存在，请核对名称和位置。",
                "INVALID_DATA"=>"使用 Windows 绝对路径、query 和非负 offset。留空列出共享根目录。",
                _=>"读取元数据失败。不要重复相同参数。"
            }},json);
        }
    }
}
