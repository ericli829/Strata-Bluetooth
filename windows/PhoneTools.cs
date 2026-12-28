using System.Text.Json;

// Only transport explicit phone functions. There is no dispatch into PC file or command APIs.
sealed class PhoneTools
{
    static readonly HashSet<string> Allowed=[
        "get_time_info","ask_user","chart_display","eval_javascript","clipboard_tool",
        "text_to_speech","get_screen_time","calendar_query","calendar_create"];
    public readonly List<object> Definitions=[];
    readonly HashSet<string> names=[];
    readonly SortedDictionary<int,Call> calls=[];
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
            var content=Field(m,"content");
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
