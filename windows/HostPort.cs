using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Buffers.Binary;

// Read the OS listener table. Never probe unrelated ports with a credential.
static class HostPort
{
    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable([Out] byte[]? table,ref int size,bool sort,
        int family,int tableClass,int reserved);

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
            if(owners.Count!=1)throw new HttpRequestException();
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
                if(ports.Count==1)return ports[0];
                break;
            }
        }catch(Exception e)when(e is not HttpRequestException){throw new HttpRequestException("Host unavailable",e);}
        throw new HttpRequestException("Host unavailable");
    }
}
