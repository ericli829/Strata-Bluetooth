using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;

class Strata(int port,string key,Action<string> status,HttpMessageHandler? mock=null,Func<int>? resolve=null):IDisposable
{
    readonly HttpClient http=new(mock??new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false,UseCookies=false}){
        Timeout=TimeSpan.FromMinutes(5)};
    string[] models=[];
    public void Dispose()=>http.Dispose();
    async Task<HttpResponseMessage> Call(HttpRequestMessage req,CancellationToken ct){
        int target=resolve?.Invoke()??port;
        if(target is <1 or >65535)throw new HttpRequestException();
        req.RequestUri=new Uri($"http://127.0.0.1:{target}/v1/{req.RequestUri!.OriginalString}");
        if(key!="")req.Headers.Authorization=new("Bearer",key);
        var r=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
        if(r.IsSuccessStatusCode)return r;
        r.Dispose();
        throw new InvalidOperationException((int)r.StatusCode is 401 or 403?"AUTH_FAILED":"UPSTREAM_UNAVAILABLE");
    }
    public async Task<string[]> Models(CancellationToken ct){
        using var res=await Call(new(HttpMethod.Get,"models"),ct);
        var json=await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        models=json.GetProperty("data").EnumerateArray().Select(m=>m.GetProperty("id").GetString()!).Take(32).ToArray();
        if(models.Length==0)throw new HttpRequestException();
        status(models[0]);return models;
    }
    public async Task Chat(byte[] data,Func<string,Task> emit,CancellationToken ct,Func<byte[],Task>? tool=null,Func<Task>? mcpEvent=null,Func<string,Task>? reasoning=null){
        var j=JsonSerializer.Deserialize<JsonElement>(data);
        var model=j.GetProperty("model").GetString();
        if(!models.Contains(model))throw new InvalidDataException();
        var requested=j.TryGetProperty("effort",out var level)?level.GetString():"off";
        if(requested is not ("off" or "low" or "medium" or "high"))throw new InvalidDataException();
        var reasoning_effort=model!.StartsWith("qwen4",StringComparison.OrdinalIgnoreCase)
            ? requested switch {"medium"=>"high","high"=>"xhigh",_=>requested} : requested;
        var strata_mcp=j.TryGetProperty("strata_mcp",out var mcp)&&mcp.ValueKind==JsonValueKind.True;
        var tools=new PhoneTools(j);
        var messages=tools.History(j.GetProperty("messages"));
        var temperature=j.TryGetProperty("temperature",out var t)?t.GetDouble():0.7;
        int max_tokens=j.TryGetProperty("max_tokens",out var n)?n.GetInt32():4096;
        if(temperature is <0 or >2 || max_tokens is <1 or >32768 || messages.Length==0)throw new InvalidDataException();
        using var req=new HttpRequestMessage(HttpMethod.Post,"chat/completions"){
            Content=JsonContent.Create(tools.Definitions.Count==0
                ? (object)new{model,messages,temperature,max_tokens,reasoning_effort,strata_mcp,stream=true}
                : new{model,messages,temperature,max_tokens,reasoning_effort,strata_mcp,stream=true,tools=tools.Definitions})};
        using var res=await Call(req,ct);
        using var stream=await res.Content.ReadAsStreamAsync(ct);
        using var reg=ct.Register(stream.Dispose);
        using var reader=new StreamReader(stream,new UTF8Encoding(false,true));
        var lines=new List<string>();
        while(await reader.ReadLineAsync(ct) is string line){
            if(line.StartsWith("data:"))lines.Add(line[5..].TrimStart(' '));
            if(line.Length!=0||lines.Count==0)continue;
            string s=string.Join("\n",lines);lines.Clear();
            if(s.Trim()=="[DONE]"){
                foreach(var call in tools.Complete()){
                    ct.ThrowIfCancellationRequested();
                    if(tool==null)throw new InvalidDataException();
                    await tool(call);
                }
                return;
            }
            if(string.IsNullOrWhiteSpace(s))continue;
            var ev=JsonSerializer.Deserialize<JsonElement>(s);
            if(ev.TryGetProperty("error",out _))throw new HttpRequestException();
            if(strata_mcp && mcpEvent!=null && ev.TryGetProperty("strata_mcp",out _))await mcpEvent();
            if(ev.TryGetProperty("choices",out var choices)&&choices.GetArrayLength()>0 &&
               choices[0].TryGetProperty("delta",out var delta)&&delta.ValueKind==JsonValueKind.Object){
                if(requested!="off"&&reasoning!=null&&
                    (delta.TryGetProperty("reasoning_content",out var thought)||delta.TryGetProperty("reasoning",out thought))&&
                    thought.ValueKind==JsonValueKind.String&&thought.GetString() is {Length:>0} fragment)
                    await reasoning(fragment);
                if(delta.TryGetProperty("content",out var c)&&c.GetString() is {Length:>0} text)await emit(text);
                if(delta.TryGetProperty("tool_calls",out var calls)&&calls.ValueKind==JsonValueKind.Array)tools.Append(calls);
                if(choices[0].TryGetProperty("finish_reason",out var finish)&&finish.GetString()=="length")tools.Truncated=true;
            }
        }
        throw new HttpRequestException();
    }
}
