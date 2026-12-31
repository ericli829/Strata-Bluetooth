using System.Buffers.Binary;
using System.Text.Json;

record Frame(string op,string request,int seq,JsonElement args,byte[] body);
// The adapter verifies transport identity. The host checks it against its binding before use.
// Id is stable within a transport. RFCOMM keeps its historical 12-hex ID for existing bindings.
sealed record VerifiedPeer(string Id,string DisplayName,IFrameChannel Channel);
interface IIncomingLink : IDisposable {
    Task<VerifiedPeer?> Authenticate(Action<string> trace,CancellationToken ct);
}

interface IFrameChannel {
    Task<Frame> Read(CancellationToken ct);
    Task Send(string op,string request,int seq,object args,byte[] body,CancellationToken ct);
}

class Wire(Stream input,Stream output) : IFrameChannel
{
    readonly SemaphoreSlim writer = new(1);
    public async Task<Frame> Read(CancellationToken ct)
    {
        byte[] prefix=new byte[4];
        await input.ReadExactlyAsync(prefix,ct);
        int n=BinaryPrimitives.ReadInt32BigEndian(prefix);
        if(n is <2 or >16384) throw new InvalidDataException();
        byte[] header=new byte[n];
        await input.ReadExactlyAsync(header,ct);
        var h=JsonSerializer.Deserialize<JsonElement>(header);
        int length=h.GetProperty("bytes").GetInt32();
        var id=h.GetProperty("request").GetString();
        if(h.GetProperty("v").GetInt32()!=1 || length is <0 or >32768 ||
           id is not {Length:>0 and <=64}) throw new InvalidDataException();
        byte[] body=new byte[length];
        await input.ReadExactlyAsync(body,ct);
        return new(h.GetProperty("op").GetString()!,id,h.GetProperty("seq").GetInt32(),h.GetProperty("args"),body);
    }
    public async Task Send(string op,string request,int seq,object args,byte[] body,CancellationToken ct)
    {
        var header=JsonSerializer.SerializeToUtf8Bytes(new{v=1,op,request,seq,args,bytes=body.Length});
        if(header.Length>16384 || body.Length>32768) throw new InvalidDataException();
        byte[] frame=new byte[4+header.Length+body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame,header.Length);
        header.CopyTo(frame,4);
        body.CopyTo(frame,4+header.Length);
        await writer.WaitAsync(ct);
        try {await output.WriteAsync(frame,ct); await output.FlushAsync(ct);}
        finally {writer.Release();}
    }
}
