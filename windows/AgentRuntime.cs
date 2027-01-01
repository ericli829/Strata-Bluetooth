using System.Text;

// One runtime per authenticated owner. A link is needed to submit work, never to keep it alive.
sealed partial class AgentRuntime(Action<string> report,Action<string>? trace=null)
{
    internal sealed record Screenshot(object screenshot);
    InputHistory? inputs;
    readonly DesktopFiles.References fileRefs=new();
    public void ClearContexts(){
        lock(turns){
            inputs=null;
            fileRefs.Clear();
            Contexts.Clear();
        }
    }
    public Turn Submit(string id,byte[] payload,Strata api,Files scope,CancellationToken admission,
        bool textPreview=false,bool syncHistory=false,bool awaitSave=false){
        Turn turn;
        lock(turns){
            admission.ThrowIfCancellationRequested();
            CheckAdmission(id);
            InputHistory? next=null;
            if(syncHistory)(payload,next)=InputHistory.Expand(payload,inputs);
            // A missing row fails before admission, never after any possible side effect.
            turn=Start(id,admission,textPreview,awaitSave);
            if(syncHistory)inputs=next;
        }
        _=Generate(id,payload,api,scope.SnapshotScope(),turn);
        return turn;
    }

    async Task Generate(string id,byte[] payload,Strata api,Files scope,Turn turn){
        using var retained=api.Retain();
        try{
            await Task.Yield();
            turn.Token.ThrowIfCancellationRequested();
            await Execute(id,payload,retained,scope,Contexts,turn.Append,trace,turn.Token,turn.PythonRevoked,new DesktopFiles(scope,turn.FilesRevoked,fileRefs));
            turn.Token.ThrowIfCancellationRequested();
            await turn.Append("done",new{},[]);
        }catch(Exception e){
            var code=FailureCode(e,turn.Token);
            trace?.Invoke("chat_error "+code);
            await turn.Append("error",new{code},[]);
        }
    }

    // Legacy clients stream directly into their session. Resumable tasks write only to the journal.
    internal static async Task Execute(string id,byte[] payload,Strata api,Files scope,ContextCache? contexts,
        Func<string,object,byte[],Task> emit,Action<string>? trace,CancellationToken ct,CancellationToken pythonRevoked=default,DesktopFiles? desktopFiles=null){
        trace?.Invoke("chat_start");
        object? verifiedShot=null;
        Task Text(string text){
            var shot=verifiedShot;
            verifiedShot=null;
            return emit("chat.delta",shot==null ? new{} : new Screenshot(shot),Encoding.UTF8.GetBytes(text));
        }
        await api.RunAgent(payload,Text,ct,
            call=>{trace?.Invoke("phone_tool");return emit("chat.tool",new{},call);},
            ()=>emit("chat.mcp",new{},[]),
            thought=>emit("chat.reasoning",new{},Encoding.UTF8.GetBytes(thought)),trace,
            receipt=>scope.ScreenshotLink(receipt,ct,verified:meta=>verifiedShot=meta),
            emit,contexts,new PythonRequests(),id,pythonRevoked,desktopFiles);
        trace?.Invoke("chat_done");
    }

    internal static string FailureCode(Exception e,CancellationToken ct)=>ct.IsCancellationRequested?"CANCELLED":e switch{
                TimeoutException=>"LINK_LOST",
                IOException{Message:"INPUT_LIMIT" or "HISTORY_MISSING" or "COMPACT_FAILED" or "CONTEXT_FULL"}=>e.Message,
                IOException{Message:"CANCELLED" or "RESUME_MISSING" or "TURN_BUSY" or "DUPLICATE_TURN" or "OUTPUT_LIMIT"}=>e.Message,
                IOException{Message:"EXPIRED" or "STALE_FILE" or "ALREADY_EXISTS" or "TRANSFER_BUSY"}=>e.Message,
                InvalidOperationException{Message:"AUTH_FAILED"}=>"AUTH_FAILED",
                HttpRequestException or InvalidOperationException=>"UPSTREAM_UNAVAILABLE",
                UnauthorizedAccessException=>"ACCESS_DENIED",
                FileNotFoundException or DirectoryNotFoundException=>"NOT_FOUND",
                InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException=>"INVALID_DATA",
                IOException=>"IO_FAILED",
                _=>"REQUEST_FAILED"};
}
