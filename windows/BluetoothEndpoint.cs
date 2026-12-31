using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

// Start and Dispose run on the tray thread. Closing this endpoint never cancels agent jobs.
sealed class BluetoothEndpoint : IDisposable
{
    StreamSocketListener? listener;
    RfcommServiceProvider? advertising;
    bool disposed;

    public async Task Start(Action<IIncomingLink> incoming){
        var id=RfcommServiceId.FromUuid(Guid.Parse("bcca0ff8-a0ef-48fd-b4fb-e74cbe712071"));
        var service=await RfcommServiceProvider.CreateAsync(id);
        if(disposed)return;
        var socket=listener=new StreamSocketListener();
        socket.ConnectionReceived+=(_,e)=>incoming(new BluetoothLink(e.Socket));
        await socket.BindServiceNameAsync(service.ServiceId.AsString(),SocketProtectionLevel.BluetoothEncryptionWithAuthentication);
        if(disposed)return;
        using var writer=new DataWriter();
        writer.WriteByte(0x25);writer.WriteByte(6);writer.WriteString("Strata");
        service.SdpRawAttributes[0x100]=writer.DetachBuffer();
        service.StartAdvertising(socket,false);
        advertising=service;
    }

    public void Dispose(){
        if(disposed)return;
        disposed=true;
        try{advertising?.StopAdvertising();}
        catch(Exception){/* Radio may already have been removed. Always release the socket. */}
        finally{listener?.Dispose();}
    }
}

// WinRT can report PlainSocket even for authenticated BR/EDR. Bind with encryption above,
// then require an actual Bluetooth host, pairing, and a stable address before returning a peer.
sealed class BluetoothLink(StreamSocket socket) : IIncomingLink {
    public void Dispose()=>socket.Dispose();

    public async Task<VerifiedPeer?> Authenticate(Action<string> trace,CancellationToken ct){
        var host=socket.Information.RemoteHostName;
        if(host.Type!=Windows.Networking.HostNameType.Bluetooth){
            trace("wrong_transport");
            return null;
        }
        trace("rfcomm "+socket.Information.ProtectionLevel);
        using var device=await BluetoothDevice.FromHostNameAsync(host);
        ct.ThrowIfCancellationRequested();
        if(device==null || device.BluetoothAddress==0 || !device.DeviceInformation.Pairing.IsPaired){
            trace("not_paired");
            return null;
        }
        trace("paired");
        var channel=new Wire(socket.InputStream.AsStreamForRead(),socket.OutputStream.AsStreamForWrite());
        return new VerifiedPeer(device.BluetoothAddress.ToString("X12"),device.Name,channel);
    }
}
