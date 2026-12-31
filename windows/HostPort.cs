using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Buffers.Binary;

// Read the OS listener table. Never probe unrelated ports with a credential.
static class HostPort
{
    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable([Out] byte[]? table,ref int size,bool sort,
        int family,int tableClass,int reserved);

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct ProcessEntry {
        public uint Size,Usage,Pid;
        public UIntPtr Heap;
        public uint Module,Threads,Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] public string Name;
    }
    [DllImport("kernel32.dll")] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateToolhelp32Snapshot(uint flags,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern bool Process32FirstW(Microsoft.Win32.SafeHandles.SafeFileHandle h,ref ProcessEntry e);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern bool Process32NextW(Microsoft.Win32.SafeHandles.SafeFileHandle h,ref ProcessEntry e);
    static HashSet<int> DesktopChildren(string executable){
        var desktop=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!,"..","strata-desktop.exe"));
        var parents=new HashSet<uint>();
        foreach(var p in Process.GetProcessesByName("strata-desktop")){
            using(p){
                if(string.Equals(p.MainModule?.FileName,desktop,StringComparison.OrdinalIgnoreCase))parents.Add((uint)p.Id);
            }
        }
        using var snapshot=CreateToolhelp32Snapshot(2,0);
        var e=new ProcessEntry{Size=(uint)Marshal.SizeOf<ProcessEntry>()};
        var children=new HashSet<int>();
        if(!snapshot.IsInvalid&&Process32FirstW(snapshot,ref e)){
            do{if(parents.Contains(e.Parent))children.Add((int)e.Pid);}while(Process32NextW(snapshot,ref e));
        }
        return children;
    }

    public static int Resolve(string executable){
        try{
            var owners=new HashSet<int>();
            using var current=Process.GetCurrentProcess();
            foreach(var p in Process.GetProcessesByName("node")){
                using(p){
                    try{
                        if(p.SessionId==current.SessionId &&
                            string.Equals(p.MainModule?.FileName,executable,StringComparison.OrdinalIgnoreCase))
                            owners.Add(p.Id);
                    }catch(System.ComponentModel.Win32Exception){}
                    catch(InvalidOperationException){}
                }
            }
            owners.IntersectWith(DesktopChildren(executable));
            if(owners.Count!=1)throw new HttpRequestException();
            var ports=Listeners(owners);
            if(ports.Count==1)return ports[0];
        }catch(Exception e)when(e is not HttpRequestException){throw new HttpRequestException("Host unavailable",e);}
        throw new HttpRequestException("Host unavailable");
    }
    public static bool IsNative(string executable,int port){
        var engine=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!,"..","control","python","python.exe"));
        var owners=new HashSet<int>();
        using var current=Process.GetCurrentProcess();
        foreach(var p in Process.GetProcessesByName("python")){
            using(p){
                try{
                    if(p.SessionId==current.SessionId && string.Equals(p.MainModule?.FileName,engine,StringComparison.OrdinalIgnoreCase))
                        owners.Add(p.Id);
                }catch(System.ComponentModel.Win32Exception){}
                catch(InvalidOperationException){}
            }
        }
        return owners.Count>0 && Listeners(owners).Contains(port);
    }
    static List<int> Listeners(HashSet<int> owners){
            int length=0;
            // AF_INET, TCP_TABLE_OWNER_PID_LISTENER. Each row has six DWORDs.
            for(int i=0;i<4;i++){
                var buffer=new byte[length];
                var rc=GetExtendedTcpTable(buffer,ref length,false,2,3,0);
                if(rc==122)continue;
                if(rc!=0)break;
                var ports=new List<int>();
                int count=BitConverter.ToInt32(buffer,0);
                for(int n=0;n<count;n++){
                    var row=buffer.AsSpan(4+24*n,24);
                    if(BinaryPrimitives.ReadUInt32BigEndian(row[4..])==0x7F000001 &&
                        owners.Contains(BinaryPrimitives.ReadInt32LittleEndian(row[20..])))
                        ports.Add(BinaryPrimitives.ReadUInt16BigEndian(row[8..]));
                }
                return ports;
            }
            return [];
    }
}
