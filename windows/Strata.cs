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
    public async Task Chat(byte[] data,Func<string,Task> emit,CancellationToken ct){
        var j=JsonSerializer.Deserialize<JsonElement>(data);
        var model=j.GetProperty("model").GetString();
        if(!models.Contains(model))throw new InvalidDataException();
        var messages=j.GetProperty("messages").EnumerateArray().Select(m=>{
            var role=m.GetProperty("role").GetString();
            if(role is not ("user" or "system" or "assistant"))throw new InvalidDataException();
            return new{role,content=m.GetProperty("content").GetString()??throw new InvalidDataException()};
        }).ToArray();
        var temperature=j.TryGetProperty("temperature",out var t)?t.GetDouble():0.7;
        int max_tokens=j.TryGetProperty("max_tokens",out var n)?n.GetInt32():4096;
        if(temperature is <0 or >2 || max_tokens is <1 or >32768 || messages.Length==0)throw new InvalidDataException();
        using var req=new HttpRequestMessage(HttpMethod.Post,"chat/completions"){
            Content=JsonContent.Create(new{model,messages,temperature,max_tokens,stream=true})};
        using var res=await Call(req,ct);
        using var stream=await res.Content.ReadAsStreamAsync(ct);
        using var reg=ct.Register(stream.Dispose);
        using var reader=new StreamReader(stream,new UTF8Encoding(false,true));
        var lines=new List<string>();
        while(await reader.ReadLineAsync(ct) is string line){
            if(line.StartsWith("data:"))lines.Add(line[5..].TrimStart(' '));
            if(line.Length!=0||lines.Count==0)continue;
            string s=string.Join("\n",lines);lines.Clear();
            if(s.Trim()=="[DONE]")return;
            if(string.IsNullOrWhiteSpace(s))continue;
            var ev=JsonSerializer.Deserialize<JsonElement>(s);
            if(ev.TryGetProperty("error",out _))throw new HttpRequestException();
            if(ev.TryGetProperty("choices",out var choices)&&choices.GetArrayLength()>0 &&
               choices[0].TryGetProperty("delta",out var delta)&&delta.TryGetProperty("content",out var c)&&c.GetString() is {Length:>0} text)
                await emit(text);
        }
        throw new HttpRequestException();
    }
}
