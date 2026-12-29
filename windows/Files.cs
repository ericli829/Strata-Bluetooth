using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;

sealed class Files(Dictionary<string,string> roots)
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr security,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle h,StringBuilder name,uint length,uint flags);
    [StructLayout(LayoutKind.Sequential)]
    struct Info {
        public uint attr,cl,ch,al,ah,wl,wh,volume,high,low,links,indexHi,indexLo;
        public long Size=>((long)high<<32)|low;
        public long Time=>((long)wh<<32)|wl;
    }
    [DllImport("kernel32.dll")]
    static extern bool GetFileInformationByHandle(SafeFileHandle h,out Info info);
    record Entry(string Root,string Path,bool Dir,Info Meta);
    record Ticket(Entry File,long Until,string Request);
    readonly ConcurrentDictionary<string,Entry> ids=new();
    readonly ConcurrentDictionary<string,Ticket> tickets=new();
    public long Reads;
    public Func<long> Now=()=>Environment.TickCount64;
    static string Id()=>Guid.NewGuid().ToString("N");
    static void Check(string path){
        if(!Path.IsPathFullyQualified(path)||path.StartsWith('\\')||path.AsSpan(2).Contains(':')||
           new DriveInfo(path[..3]).DriveType!=DriveType.Fixed)throw new UnauthorizedAccessException();
        for(string? p=path;p!=null;p=Path.GetDirectoryName(p))
            if((File.GetAttributes(p)&(FileAttributes.ReparsePoint|FileAttributes.Offline|FileAttributes.Device|(FileAttributes)0x440000))!=0)
                throw new UnauthorizedAccessException();
    }
    static Info Verify(SafeFileHandle h,string path){
        var name=new StringBuilder(32768);
        if(h.IsInvalid||GetFinalPathNameByHandle(h,name,32768,0) is 0 or >=32768||
            name.ToString()!=@"\\?\"+path||!GetFileInformationByHandle(h,out var i)||
            (i.attr&0x441440)!=0||i.links>1&&(i.attr&16)==0)throw new UnauthorizedAccessException();
        return i;
    }
    static Entry Inspect(string root,string path){
        Check(path);
        using var h=CreateFile(path,0,7,0,3,0x02200000,0);
        var i=Verify(h,path);
        return new(root,path,(i.attr&16)!=0,i);
    }
    static bool Same(Entry e,Info i)=>e.Meta.volume==i.volume&&e.Meta.indexHi==i.indexHi&&e.Meta.indexLo==i.indexLo&&
        e.Meta.cl==i.cl&&e.Meta.ch==i.ch&&(e.Dir||e.Meta.Size==i.Size&&e.Meta.Time==i.Time);
    object Item(Entry e,string? alias=null){
        if(ids.Count>=20000)throw new InvalidDataException();
        string id=Id();ids[id]=e;
        return new{id,name=alias??Path.GetFileName(e.Path),kind=e.Dir?"dir":"file",size=e.Meta.Size,modified=DateTime.FromFileTimeUtc(e.Meta.Time)};
    }
    public object Roots(){
        var items=new List<object>();
        foreach(var k in roots){
            try{
                var entry=Inspect(k.Value,k.Value);
                if(entry.Dir)items.Add(Item(entry,k.Key));
            }catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        }
        return new{items,skipped=roots.Count-items.Count};
    }
    public object List(string dir,string q,int offset,string sort,CancellationToken token){
        var d=ids[dir];
        if(!d.Dir||!Same(d,Inspect(d.Root,d.Path).Meta)||offset<0)throw new UnauthorizedAccessException();
        var list=new List<Entry>();int skipped=0;
        foreach(var path in Directory.EnumerateFileSystemEntries(d.Path)){
            token.ThrowIfCancellationRequested();
            if(!Path.GetFileName(path).Contains(q,StringComparison.OrdinalIgnoreCase))continue;
            try{list.Add(Inspect(d.Root,path));}catch(Exception e)when(e is IOException or UnauthorizedAccessException){skipped++;}
        }
        var ordered=sort switch{
            "size"=>list.OrderBy(e=>e.Meta.Size),"date"=>list.OrderByDescending(e=>e.Meta.Time),
            "ext"=>list.OrderBy(e=>Path.GetExtension(e.Path)),_=>list.OrderBy(e=>e.Path)};
        var items=ordered.ThenBy(e=>e.Path).Skip(offset).Take(7).Select(e=>Item(e)).ToArray();
        return new{items,skipped,next=offset+items.Length<list.Count?offset+items.Length:-1};
    }
    public object Prepare(string id,string request){
        var e=ids[id];
        var now=Now();
        foreach(var pair in tickets)
            if(pair.Value.Until<=now)tickets.TryRemove(pair.Key,out _);
        if(e.Dir||tickets.Count>=128)throw new UnauthorizedAccessException();
        var ticket=Id();
        tickets[ticket]=new(e,Now()+60000,request);
        return new{ticket,request,name=Path.GetFileName(e.Path),size=e.Meta.Size};
    }
    public void Reject(string ticket)=>tickets.TryRemove(ticket,out _);
    public Task<object> Preview(string path,Func<long,byte[],Task> chunk,CancellationToken ct){
        if(!Path.IsPathFullyQualified(path)||path.StartsWith('\\')||path.Length>2048)
            throw new UnauthorizedAccessException();
        path=Path.GetFullPath(path);
        if(Path.GetExtension(path).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp"))
            throw new UnauthorizedAccessException();
        var root=roots.Values.FirstOrDefault(r=>path.StartsWith(Path.TrimEndingDirectorySeparator(r).TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))
            ?? throw new UnauthorizedAccessException();
        var e=Inspect(root,path);
        if(e.Dir||e.Meta.Size is <=0 or >16777216)throw new UnauthorizedAccessException();
        return ReadVerified(e,chunk,ct);
    }
    public async Task<object> Download(string ticket,string request,Func<long,byte[],Task> chunk,CancellationToken ct){
        if(!tickets.TryRemove(ticket,out var t)||t.Until<=Now()||t.Request!=request)throw new IOException("EXPIRED");
        return await ReadVerified(t.File,chunk,ct);
    }
    async Task<object> ReadVerified(Entry e,Func<long,byte[],Task> chunk,CancellationToken ct){
        ct.ThrowIfCancellationRequested();
        Check(e.Path);
        using var h=CreateFile(e.Path,0x80000000,1,0,3,0x00200000,0);
        if(!Same(e,Verify(h,e.Path)))throw new IOException("STALE_FILE");
        using var stream=new FileStream(h,FileAccess.Read,1);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long at=0;
        while(at<e.Meta.Size){
            ct.ThrowIfCancellationRequested();
            byte[] data=new byte[Math.Min(32768,e.Meta.Size-at)];
            Reads++;
            await stream.ReadExactlyAsync(data,ct);
            ct.ThrowIfCancellationRequested();
            hash.AppendData(data);
            await chunk(at,data);at+=data.Length;
        }
        return new{size=at,sha256=Convert.ToHexString(hash.GetHashAndReset())};
    }
}
