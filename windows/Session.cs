class Session(Wire wire)
{
    public async Task Run(CancellationToken ct){
        bool ready=false;
        while(true){
            using var idle=CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(50000);
            var f=await wire.Read(idle.Token);
            if(!ready && f.op!="hello")throw new InvalidDataException();
            ready=true;
            await wire.Send(f.op switch {"hello"=>"hello","ping"=>"pong","echo"=>"echo",_=>throw new InvalidDataException()},f.request,0,new{},f.body,ct);
        }
    }
}
