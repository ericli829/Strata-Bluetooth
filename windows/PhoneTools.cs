using System.Text.Json;

// Only transport explicit phone functions. There is no dispatch into PC file or command APIs.
sealed class PhoneTools
{
    static readonly HashSet<string> Allowed=[
        "get_time_info","ask_user","chart_display","eval_javascript","clipboard_tool",
        "text_to_speech","get_screen_time","calendar_query","calendar_create","phone_files","pc_files","pc_request_write","pc_system_python"];
    public readonly List<object> Definitions=[];
    readonly HashSet<string> names=[];
    public bool CanReferencePcFiles=>names.Contains("pc_files");
    public void OmitMetadataLookup()=>Omit("pc_files");
    public void Omit(string name){
        if(names.Remove(name))
            Definitions.RemoveAll(d=>JsonSerializer.SerializeToElement(d).GetProperty("function").GetProperty("name").GetString()==name);
    }
    readonly SortedDictionary<int,Call> calls=[];
    public bool Pending=>calls.Count>0;
    public bool Truncated;
    sealed class Call {public string Id="",Name="",Args="";}
    static string Field(JsonElement e,string key)=>e.TryGetProperty(key,out var v)?v.GetString()??"":"";
    public PhoneTools(JsonElement body){
        if(!body.TryGetProperty("tools",out var tools))return;
        foreach(var tool in tools.EnumerateArray()){
            var fn=tool.GetProperty("function");
            string name=Field(fn,"name");
            var parameters=fn.GetProperty("parameters");
            if(Field(tool,"type")!="function"||!Allowed.Contains(name)||!names.Add(name)||
                Field(parameters,"type")!="object")throw new InvalidDataException();
            Definitions.Add(new{type="function",function=new{name,description=Field(fn,"description"),parameters}});
        }
    }
    public object[] History(JsonElement history){
        var pending=new HashSet<string>();
        var output=new List<object>();
        foreach(var m in history.EnumerateArray()){
            var role=Field(m,"role");
            if(role=="user" && m.TryGetProperty("content",out var parts) && parts.ValueKind==JsonValueKind.Array){
                if(pending.Count!=0)throw new InvalidDataException();
                var blocks=new List<object>();
                foreach(var part in parts.EnumerateArray()){
                    var type=Field(part,"type");
                    if(type=="text"){blocks.Add(new{type,text=Field(part,"text")});continue;}
                    if(type!="image_url")throw new InvalidDataException();
                    var url=Field(part.GetProperty("image_url"),"url");
                    const string prefix="data:image/jpeg;base64,";
                    if(!url.StartsWith(prefix,StringComparison.Ordinal)||url.Length>1000000)throw new InvalidDataException();
                    var bytes=Convert.FromBase64String(url[prefix.Length..]);
                    if(bytes.Length<4||bytes[0]!=255||bytes[1]!=216||bytes[^2]!=255||bytes[^1]!=217)
                        throw new InvalidDataException();
                    blocks.Add(new{type,image_url=new{url}});
                }
                if(blocks.Count==0)throw new InvalidDataException();
                output.Add(new{role,content=blocks});
                continue;
            }
            var content=Field(m,"content");
            if(role=="assistant" && content.Contains("[电脑 MCP 已达到本次调用轮数上限")){
                var tag=content.IndexOf("<tool_call",StringComparison.OrdinalIgnoreCase);
                content=content[..(tag>=0?tag:content.IndexOf("[电脑 MCP 已达到本次调用轮数上限",StringComparison.Ordinal))].TrimEnd();
                if(content.Length==0)content="上轮工具查询未完成。";
            }
            if(role=="tool"){
                var tool_call_id=Field(m,"tool_call_id");
                if(!pending.Remove(tool_call_id))throw new InvalidDataException();
                output.Add(new{role,content,tool_call_id});
                continue;
            }
            if(pending.Count!=0||role is not ("assistant" or "system" or "user"))throw new InvalidDataException();
            if(role=="assistant"&&m.TryGetProperty("tool_calls",out var list)){
                var tool_calls=list.EnumerateArray().Select(item=>{
                    var id=Field(item,"id");
                    var fn=item.GetProperty("function");
                    var name=Field(fn,"name");
                    var arguments=Field(fn,"arguments");
                    if(id.Length is 0 or >256||!pending.Add(id)||!Allowed.Contains(name))throw new InvalidDataException();
                    return new{id,type="function",function=new{name,arguments}};
                }).ToArray();
                output.Add(new{role,content,tool_calls});
            }else output.Add(new{role,content});
        }
        if(pending.Count!=0)throw new InvalidDataException();
        return output.ToArray();
    }
    public void Append(JsonElement deltas){
        int position=0;
        foreach(var delta in deltas.EnumerateArray()){
            var index=delta.TryGetProperty("index",out var i)?i.GetInt32():position;
            position++;
            if(index is <0 or >=32)throw new InvalidDataException();
            if(!calls.TryGetValue(index,out var call))calls[index]=call=new();
            string id=Field(delta,"id");
            if(id!=""){
                if(call.Id!=""&&call.Id!=id)throw new InvalidDataException();
                call.Id=id;
            }
            if(delta.TryGetProperty("function",out var fn)&&fn.ValueKind==JsonValueKind.Object){
                call.Name+=Field(fn,"name");call.Args+=Field(fn,"arguments");
            }
            if(call.Id.Length>256||call.Name.Length>64||call.Args.Length>32768)throw new InvalidDataException();
        }
    }
    public List<byte[]> Complete(){
        var result=new List<byte[]>();
        var ids=new HashSet<string>();
        foreach(var c in calls.Values){
            var id=c.Id==""?Guid.NewGuid().ToString("N"):c.Id;
            var input=c.Args==""?"{}":c.Args;
            if(Truncated||!names.Contains(c.Name)||!ids.Add(id)||
                JsonSerializer.Deserialize<JsonElement>(input).ValueKind!=JsonValueKind.Object)throw new InvalidDataException();
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new{id,name=c.Name,input});
            if(bytes.Length>32768)throw new InvalidDataException();
            result.Add(bytes);
        }
        return result;
    }
}
