using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// One input snapshot in RAM per bound owner. Only exact text rows are reusable. Never
// restore a missing history by position: edits, branch changes and deletions are authoritative.
sealed record InputHistory(string Model,Guid Conversation,Dictionary<string,byte[]> Rows){
    public DateTime Expires {get;}=DateTime.UtcNow.AddMinutes(30);
    public const int MaxBytes=8*1024*1024;
    public static (byte[] Payload,InputHistory Snapshot) Expand(byte[] data,InputHistory? previous){
        using var parsed=JsonDocument.Parse(data);
        var request=parsed.RootElement;
        string model=request.GetProperty("model").GetString()!;
        if(string.IsNullOrWhiteSpace(model) || !Guid.TryParse(request.GetProperty("conversation").GetString(),out var conversation))
            throw new InvalidDataException();
        if(previous==null || previous.Expires<=DateTime.UtcNow || previous.Conversation!=conversation || previous.Model!=model)previous=null;
        var rows=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        using var stream=new MemoryStream();
        using var writer=new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        foreach(var field in request.EnumerateObject()){
            writer.WritePropertyName(field.Name);
            if(field.Name!="messages"){
                writer.WriteRawValue(field.Value.GetRawText(),skipInputValidation:true);
                continue;
            }
            writer.WriteStartArray();
            foreach(var row in field.Value.EnumerateArray()){
                byte[] bytes;
                if(row.TryGetProperty("reuse",out var reference)){
                    var hash=reference.GetString()!;
                    if(row.EnumerateObject().Count()!=1 || hash is not {Length:64})throw new InvalidDataException();
                    if(previous==null || !previous.Rows.TryGetValue(hash,out var stored))
                        throw new IOException("HISTORY_MISSING");
                    rows[hash]=bytes=stored;
                }else{
                    bytes=Encoding.UTF8.GetBytes(row.GetRawText());
                    if(bytes.Length>=256 && row.GetProperty("role").GetString() is ("user" or "assistant" or "tool")
                        && row.GetProperty("content").ValueKind==JsonValueKind.String)
                        rows[Convert.ToHexString(SHA256.HashData(bytes))]=bytes;
                }
                if(writer.BytesCommitted+writer.BytesPending+bytes.Length>MaxBytes)throw new IOException("INPUT_LIMIT");
                writer.WriteRawValue(bytes,skipInputValidation:true);
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
        writer.Flush();
        if(stream.Length>MaxBytes)throw new IOException("INPUT_LIMIT");
        return (stream.ToArray(),new(model,conversation,rows));
    }
}
