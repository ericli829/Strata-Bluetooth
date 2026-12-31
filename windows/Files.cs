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
    internal static bool Protected(string path){
        var store=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"StrataBluetooth");
        foreach(var name in new[]{"EdgeProfiles","Contexts"}){
            var root=Path.Combine(store,name);
            if(path.Equals(root,StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(root+"\\",StringComparison.OrdinalIgnoreCase))return true;
        }
        var windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if(windows.Length>0 && (path.Equals(windows,StringComparison.OrdinalIgnoreCase) ||
           path.StartsWith(windows+"\\",StringComparison.OrdinalIgnoreCase)))return true;
        string first=path[3..].Split('\\',2)[0].ToUpperInvariant();
        return first is "SYSTEM VOLUME INFORMATION" or "$RECYCLE.BIN" or "PAGEFILE.SYS" or "HIBERFIL.SYS" or "SWAPFILE.SYS" or "BOOT" or "RECOVERY";
    }
    static void Check(string path){
        if(!Path.IsPathFullyQualified(path)||path.StartsWith('\\')||path.AsSpan(2).Contains(':')||
           new DriveInfo(path[..3]).DriveType!=DriveType.Fixed || Protected(path))throw new UnauthorizedAccessException();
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
    internal static void CreateApprovedText(string path,byte[] bytes){
        if(!Path.IsPathFullyQualified(path)||path.StartsWith('\\')||path.AsSpan(2).Contains(':')||
           path!=Path.GetFullPath(path)||Protected(path)||path.Any(c=>char.IsControl(c)||
           char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format)||
           !new[]{".txt",".md",".csv",".json",".log"}.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
        var parent=Path.GetDirectoryName(path)!;
        Check(parent);
        // Pin the directory and reject junctions, aliases and device paths.
        using var dir=CreateFile(parent,0,3,0,3,0x02200000,0);
        Verify(dir,parent);
        if(File.Exists(path))throw new IOException("ALREADY_EXISTS");
        using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        Verify(output.SafeFileHandle,path);
        output.Write(bytes);
        output.Flush(true);
    }
    static Entry Inspect(string root,string path){
        Check(path);
        using var h=CreateFile(path,0,7,0,3,0x02200000,0);
        var i=Verify(h,path);
        return new(root,path,(i.attr&16)!=0,i);
    }
    static bool Same(Entry e,Info i)=>e.Meta.volume==i.volume&&e.Meta.indexHi==i.indexHi&&e.Meta.indexLo==i.indexLo&&
        e.Meta.cl==i.cl&&e.Meta.ch==i.ch&&(e.Dir||e.Meta.Size==i.Size&&e.Meta.Time==i.Time);
    static string Revision(Entry e)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{e.Path}|{e.Meta.volume}|{e.Meta.indexHi}|{e.Meta.indexLo}|{e.Meta.cl}|{e.Meta.ch}|{e.Meta.Time}|{e.Meta.Size}")));
    // Detached jobs need the approved paths for screenshot validation, never the link's tickets.
    internal Files SnapshotScope()=>new(new Dictionary<string,string>(roots,roots.Comparer));
    public string[] SharedPaths()=>roots.Values.Where(r=>r.Length<=256&&Directory.Exists(r)).ToArray();
    public bool FullRead(){
        var drives=DriveInfo.GetDrives().Where(d=>d.DriveType==DriveType.Fixed&&d.IsReady).ToArray();
        return drives.Length>0&&drives.All(d=>roots.Values.Contains(d.RootDirectory.FullName,StringComparer.OrdinalIgnoreCase));
    }
    public object Resolve(string path,string? version=null,string? query=null,int offset=0,CancellationToken ct=default){
        if(!Path.IsPathFullyQualified(path)||path.StartsWith('\\')||path.Length>1024)
            throw new UnauthorizedAccessException();
        path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root=roots.Values.FirstOrDefault(r=>path.Equals(Path.TrimEndingDirectorySeparator(r),StringComparison.OrdinalIgnoreCase)
            ||path.StartsWith(r.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))??throw new UnauthorizedAccessException();
        var entry=Inspect(root,path);
        if(entry.Dir){
            if(query==null||version!=null)throw new UnauthorizedAccessException();
            var dir=Id();
            if(ids.Count>=20000)throw new InvalidDataException();
            ids[dir]=entry;
            try{return List(dir,query,offset,"name",ct);}
            finally{ids.TryRemove(dir,out _);}
        }
        if(version!=null&&Revision(entry)!=version)throw new IOException("STALE_FILE");
        return Item(entry);
    }
    object Item(Entry e,string? alias=null){
        if(ids.Count>=20000)throw new InvalidDataException();
        string id=Id();ids[id]=e;
        return new{id,name=alias??Path.GetFileName(e.Path),kind=e.Dir?"dir":"file",size=e.Meta.Size,modified=DateTime.FromFileTimeUtc(e.Meta.Time),version=e.Dir?"":Revision(e)};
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
        return new{directoryPath=d.Path,items,skipped,next=offset+items.Length<list.Count?offset+items.Length:-1};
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
    internal async Task<string> ScreenshotLink(string receipt,CancellationToken ct,string? shared=null,Action<object>? verified=null){
        var match=System.Text.RegularExpressions.Regex.Match(receipt,@"\Astrata-web:([a-f0-9]{64})(?:\r?\n|\z)");
        if(!match.Success)throw new InvalidDataException();
        var digest=match.Groups[1].Value;
        shared??=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"StrataBluetooth","Shared");
        var path=Path.Combine(shared,"strata-web-"+digest+".jpg");
        // Reuse Preview's approved-root, file identity and link checks. No bytes go to the phone here.
        var meta=await Preview(path,(_,_)=>Task.CompletedTask,ct);
        var details=System.Text.Json.JsonSerializer.SerializeToElement(meta);
        var actual=details.GetProperty("sha256").GetString();
        if(!digest.Equals(actual,StringComparison.OrdinalIgnoreCase))throw new IOException("STALE_FILE");
        var version=details.GetProperty("version").GetString();
        verified?.Invoke(new{path,name=Path.GetFileName(path),size=details.GetProperty("size").GetInt64(),version,sha256=digest});
        return "\n\n![网页截图]("+new Uri(path).AbsoluteUri.Replace("file:///","pcimg:///").Replace("(","%28").Replace(")","%29")+")\n\n";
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
        return new{size=at,version=Revision(e),sha256=Convert.ToHexString(hash.GetHashAndReset())};
    }
}
