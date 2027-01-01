package local.strata

import android.content.Context
import androidx.compose.runtime.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.flow
import org.json.JSONObject
import java.util.concurrent.Executors

internal fun shouldRequestMcp(supported:Boolean,saved:Boolean?)=supported && (saved ?: true)

internal enum class LinkState { IDLE, CONNECTING, RECONNECTING, CONNECTED }

object Client {
    lateinit var app: Context
    internal var linkState by mutableStateOf(LinkState.IDLE)
    val connected get() = linkState == LinkState.CONNECTED
    internal var transport by mutableStateOf("")
        private set
    private var modelQuery by mutableStateOf<String?>(null)
    internal val queryingModels get() = modelQuery != null
    @Synchronized internal fun refreshModels(){
        if(!connected || queryingModels)return
        val request=id()
        modelQuery=request
        send("models.list",request)
    }
    var info by mutableStateOf("")
    var model by mutableStateOf("")
    var mcp by mutableStateOf(false)
        private set
    var desktopAgent by mutableStateOf(false)
    var contextWindow by mutableIntStateOf(0)
    var contextStatus by mutableStateOf("")
    internal var outputBudget by mutableStateOf("")
        private set
    internal var maximumOutput = 32768
        private set
    internal var desktopFiles = false
        private set
    private var contextPeer=""
    private val contextResults=mutableStateMapOf<String,String>()
    fun contextReport(session:String)=contextResults[session] ?: if(contextWindow>0)"窗口 $contextWindow · 暂无本对话用量" else "暂未取得电脑上下文信息"
    fun usage(session:String,stats:JSONObject){
        val prompt=stats.optInt("prompt")
        val completion=stats.optInt("completion")
        val cached=stats.optInt("cached")
        val limit=stats.optInt("window")
        if(limit>0)contextWindow=limit
        val percent=if(limit>0)" / $limit · "+((prompt+completion)*100L/limit)+"%" else ""
        val report="最近请求 "+(prompt+completion)+percent+" · 输入 $prompt · 输出 $completion · 缓存 $cached"
        contextResults[session]=report
        contextStatus=report
    }
    var pythonMaxSeconds=20
    var systemPython by mutableStateOf(false)
    var writeRequests by mutableStateOf(false)
    fun saveMcpPreference(enabled:Boolean) {
        if(!connected || !toolsSupported || peer.isBlank())return
        app.getSharedPreferences("strata-peers",0).edit().putBoolean("mcp:$peer",enabled).apply()
        mcp=enabled
    }
    var toolsSupported by mutableStateOf(false)
    var chatImages by mutableStateOf(false)
    var peer by mutableStateOf("")
    var canRequestAccess by mutableStateOf(false)
    var pcFullRead by mutableStateOf(false)
    var roots by mutableStateOf<List<String>?>(null)
    internal var inbox by mutableStateOf<ReplyInbox?>(null)
        private set
    private var wire: FrameSender? = null
    private var close: () -> Unit = {}
    private val writer = Executors.newSingleThreadExecutor()
    private data class Turn(val request:String,val output:Channel<Frame>,val device:String,val resume:Boolean,val conversation:String,val input:InputHistory?=null,var next:Int=0,val tools:MutableList<Frame> = mutableListOf())
    private var restoring:String?=null
    private var supportsResume=false
    @Volatile private var historySupported=false
    @Volatile private var lastInput:InputHistory?=null
    @Volatile private var requestLimit=4194304
    internal val generating=kotlinx.coroutines.flow.MutableStateFlow(false)
    private val cancelled=linkedMapOf<String,String>()
    private var stopAck=false
    internal var remoteTurn by mutableStateOf("")
        private set
    private fun persistStops(device:String){
        if(device.isBlank() || !::app.isInitialized)return
        app.getSharedPreferences("strata-peers",0).edit()
            .putStringSet("stops:$device",cancelled.filterValues{it==device}.keys.toSet()).apply()
    }
    @Synchronized internal fun revokeFiles(){
        val target=turn?.takeIf{it.device==peer}?.request ?: remoteTurn
        if(connected && desktopFiles && target.isNotBlank())send("files.revoke",args=JSONObject().put("target",target))
    }
    @Synchronized internal fun revokePython(){
        val target=turn?.takeIf{it.device==peer}?.request ?: remoteTurn
        if(connected && target.isNotBlank())send("agent.revoke",args=JSONObject().put("target",target))
    }
    private fun transmitStop(target:String){
        if(stopAck)send("chat.stop",args=JSONObject().put("target",target))
        else {
            send("cancel",target)
            cancelled.remove(target)
            persistStops(peer)
        }
    }
    private fun requestStop(target:String,device:String){
        if(peer==device)inbox?.forget(target)
        cancelled[target]=device
        persistStops(device)
        if(connected && peer==device)transmitStop(target)
    }
    private fun stopTurn(t:Turn){
        turn=null
        restoring=null
        generating.value=false
        mark(t,if(!connected)"停止待重连确认" else if(stopAck)"正在停止电脑任务" else "已请求停止 · 未确认")
        if(!stopAck && remoteTurn==t.request)remoteTurn=""
        t.output.cancel(kotlinx.coroutines.CancellationException("用户已停止"))
        if(t.resume)requestStop(t.request,t.device)
        else if(connected && peer==t.device)send("cancel",t.request)
    }
    @Synchronized fun stopConversation(conversation:String){
        turn?.takeIf{conversation.isNotBlank() && it.conversation==conversation}?.let(::stopTurn)
    }
    @Synchronized fun stopRemote(target:String){
        if(!connected || target.isBlank() || target!=remoteTurn)return
        val local=turn
        if(local!=null && local.request==target)stopTurn(local)
        else requestStop(target,peer)
    }
    @Synchronized private fun control(f:Frame):Boolean {
        if(f.args.has("activeTurn") && f.args.optString("code")!="CANCELLED")remoteTurn=f.args.optString("activeTurn")
        if(f.op=="pong" && stopAck){
            cancelled.filterValues{it==peer}.keys.forEach(::transmitStop)
        }
        if(f.op!="done" || !f.args.has("stopTarget"))return false
        val target=f.args.optString("stopTarget")
        if(cancelled[target]!=peer)return true
        val stopped=f.args.optBoolean("stopped")
        if(stopped){
            cancelled.remove(target)
            persistStops(peer)
        }
        val state=if(stopped)"电脑任务已结束 · 未收全" else "等待电脑停止 · 将重试"
        if(target in receipts)receipts[target]=state
        if(turn==null && (remoteTurn=="" || remoteTurn==target))delivery=target.take(8)+" · "+state
        return true
    }
    internal var delivery by mutableStateOf("")
    private val receipts=mutableStateMapOf<String,String>()
    private val order=mutableStateListOf<String>()
    private data class Receipt(val peer:String,val count:Int,val stored:Boolean) {
        fun args()=JSONObject().put("count",count).put("stored",stored)
    }
    private val confirmations=linkedMapOf<String,Receipt>()
    internal fun history()=order.map { it.take(8)+" · "+receipts[it] }
    private fun confirm(t:Turn,stored:Boolean=false){
        if(!t.resume)return
        if(peer==t.device)inbox?.forget(t.request)
        val ack=Receipt(t.device,t.next,stored)
        confirmations[t.request]=ack
        if(confirmations.size>4)confirmations.remove(confirmations.keys.first())
        if(connected && peer==t.device)send("chat.received",t.request,ack.args())
    }
    private fun mark(t:Turn,state:String){
        if(t.request !in receipts){
            if(order.size>=20)receipts.remove(order.removeAt(order.lastIndex))
            order.add(0,t.request)
        }
        receipts[t.request]=state
        delivery=t.request.take(8)+" · "+state
    }
    private var turn: Turn? = null

    private fun submit(block: (FrameSender) -> Unit) {
        val w = wire ?: return
        val stop = close
        writer.execute { try { block(w) } catch (_: Exception) { stop() } }
    }
    fun send(op: String, r: String = id(), args: JSONObject = JSONObject()) =
        submit { it.send(op, r, args) }

    @Synchronized fun ready(w: FrameSender, supportsTools: Boolean = true, images: Boolean = false, resume:Boolean=false, stopAck:Boolean=false, activeTurn:String="", replay:JSONObject?=null, transport:String="本地", stop: () -> Unit) {
        supportsResume=resume
        this.stopAck=resume && stopAck
        remoteTurn=activeTurn
        inbox=null
        if(contextPeer!=peer){
            receipts.clear()
            order.clear()
            delivery=""
            lastInput=null
            contextResults.clear()
            contextPeer=peer
        }
        chatImages = images
        wire = w
        close = stop
        toolsSupported = supportsTools
        if(peer.isNotBlank()){
            val prefs=app.getSharedPreferences("strata-peers",0)
            prefs.getStringSet("stops:$peer",emptySet()).orEmpty().forEach{cancelled[it]=peer}
            if(resume && replay?.optBoolean("textPreview")==true){
                val key="pendingReplies:$peer"
                val local=prefs.getString(key,null).orEmpty().split(',').filterNot {
                    cancelled[it]==peer || confirmations[it]?.peer==peer
                }
                inbox=ReplyInbox(local,
                    save={ ids -> prefs.edit().putString(key,ids.joinToString(",")).apply() },
                    request={ request,args -> if(wire===w)send("chat.preview",request,args) },
                )
            }
            mcp=shouldRequestMcp(supportsTools,if(prefs.contains("mcp:$peer")) prefs.getBoolean("mcp:$peer",true) else null)
        }
        this.transport=transport
        linkState=LinkState.CONNECTED
        info = "查询模型中"
        if(resume){
            cancelled.filterValues{it==peer}.keys.forEach(::transmitStop)
        }
        val modelsRequest=id()
        modelQuery=modelsRequest
        historySupported=resume && replay?.optInt("historyVersion")==1
        requestLimit=replay?.optInt("maxRequestBytes",4194304)?.coerceIn(1,8388608) ?: 4194304
        maximumOutput = replay?.optInt("maximumOutput",32768)?.coerceIn(1,65536) ?: 32768
        desktopFiles = resume && replay?.optBoolean("desktopFiles")==true
        if(resume && replay!=null)applyCapabilities(replay)
        turn?.let { t ->
            if(t.resume && resume && t.device==peer){
                if(replay!=null)resumeTurn(t)
                else {
                    mark(t,"已重连 · 等待电脑能力恢复")
                    restoring=modelsRequest
                }
            }else fail(t,"电脑已更换或不支持续传")
        }
        send("models.list",modelsRequest)
        // Idempotent replay covers a link loss immediately after the final frame.
        if(resume)confirmations.forEach { (request,ack) ->
            if(ack.peer==peer)send("chat.received",request,ack.args())
        }
    }
    private fun applyCapabilities(args:JSONObject){
        desktopAgent=args.optBoolean("desktopAgent")
        pythonMaxSeconds=args.optInt("pythonMaxSeconds",20)
        systemPython=args.optBoolean("systemPython")
        writeRequests=args.optBoolean("writeRequests")
    }
    private fun resumeTurn(t:Turn){
        mark(t,"已重连 · 从第 "+(t.next+1)+" 帧继续")
        send("chat.resume",t.request,JSONObject().put("next",t.next))
    }
    private fun fail(t:Turn,why:String){
        mark(t,why)
        t.output.close(IllegalStateException(why))
        turn=null
    }
    @Synchronized fun lost(reconnecting:Boolean=false) {
        restoring=null
        inbox?.close()
        inbox=null
        PhoneVision.clear()
        Attachments.disconnect()
        roots=null
        canRequestAccess=false
        desktopAgent=false
        contextWindow=0
        contextStatus=""
        outputBudget=""
        desktopFiles=false
        maximumOutput=32768
        remoteTurn=""
        systemPython=false
        writeRequests=false
        pcFullRead=false
        peer=""
        wire = null
        mcp = false
        toolsSupported = false
        chatImages = false
        PcImages.clear()
        linkState=if(reconnecting) LinkState.RECONNECTING else LinkState.IDLE
        transport=""
        modelQuery=null
        model = ""
        info = ""
        turn?.let { t ->
            // The Bridge emits a contiguous tool batch just before done. A partial batch
            // owns tokens for a dead session; rewind only those uncommitted frames.
            t.next-=t.tools.size
            t.tools.clear()
            if(reconnecting && t.resume)mark(t,"连接中断 · 等待续传 "+t.next+" 帧已收")
            else fail(t,"连接断开 · 回复未确认，未重复提交")
        }
        Downloads.clear()
    }
    private fun errorText(code: String) = when (code) {
        "CONTEXT_FULL" -> "上下文接近上限，无法安全拆分，请手动压缩或缩小单条输入"
        "COMPACT_FAILED" -> "电脑压缩失败，已保留原记录，请使用 /compact"
        "RESUME_MISSING" -> "电脑无此回复或缓存已过期，未重新执行"
        "DUPLICATE_TURN" -> "电脑已处理过此请求，未重复执行"
        "TURN_BUSY" -> "电脑仍在生成上一轮回复"
        "INPUT_LIMIT" -> "还原后的会话超过电脑请求上限，请压缩历史或减少图片"
        "OUTPUT_LIMIT" -> "电脑回复超过缓存上限"
        "AUTH_FAILED" -> "检查电脑端 Strata API 端口和密钥"
        "UPSTREAM_UNAVAILABLE" -> "请检查电脑上的 Strata 模型"
        "CANCELLED" -> "已停止接收"
        "STALE_FILE", "EXPIRED" -> "文件已改变或授权过期，请重新选择"
        "TRANSFER_BUSY","NOT_FOUND","ACCESS_DENIED","IO_FAILED","INVALID_DATA" -> referenceError(code)
        else -> "请求失败 · $code"
    }

    internal fun chat(body:JSONObject,conversation:String,delivery:me.rerere.ai.provider.StepDelivery?,expectedPeer:String) = flow {
        val packet=InputHistory.prepare(body,expectedPeer,historySupported,lastInput)
        try {
            stream(packet.bytes,conversation,delivery,expectedPeer,packet.snapshot).collect { emit(it) }
        } catch(e:MissingHistory) {
            // Only Bridge's explicit pre-admission rejection permits a single full submission.
            check(packet.reused>0 && connected && peer==expectedPeer && historySupported)
            lastInput=null
            stream(body.toString().encodeToByteArray(),conversation,delivery,expectedPeer,packet.snapshot).collect { emit(it) }
        }
    }

    internal fun stream(payload: ByteArray,conversation:String="",delivery:me.rerere.ai.provider.StepDelivery?=null,
        expectedPeer:String=peer,input:InputHistory?=null) = flow {
        require(payload.size <= requestLimit) { "消息超过连接上限 "+requestLimit/1048576+" MiB，请压缩历史或减少图片" }
        val t = Turn(id(), Channel(128),peer,supportsResume,conversation,input)
        synchronized(this@Client) {
            check(connected && model.isNotBlank()) { "请先连接电脑并加载模型" }
            check(turn == null) { "已有回答正在生成" }
            check(input==null || historySupported){"连接能力已改变，请重新发送"}
            check(peer==t.device && peer==expectedPeer){"连接的电脑已更换，请重新发送"}
            turn = t
            generating.value=true
            val preview=t.resume && conversation.isNotBlank() && inbox!=null
            if(preview)inbox?.track(t.request)
            mark(t,"发送中 · 等待电脑确认")
            submit { w ->
                var seq = 0
                for (i in payload.indices step 32768) {
                    w.send("chat.part", t.request, data = payload.copyOfRange(i, minOf(i + 32768, payload.size)), seq = seq++)
                }
                val commit=JSONObject().put("length",payload.size).put("textPreview",preview)
                if(input!=null)commit.put("historyVersion",1)
                if(delivery!=null)commit.put("awaitSave",true)
                w.send("chat.commit", t.request, commit, seq=seq)
            }
        }
        try {
            for (delta in t.output) emit(delta)
            synchronized(this@Client){
                if(delivery==null || !t.resume){
                    mark(t,"回复已收全")
                    confirm(t)
                }else{
                    mark(t,"正文已处理 · 等待保存")
                    delivery.defer {
                        synchronized(this@Client){
                            if(contextPeer==t.device)mark(t,"已保存到手机")
                            confirm(t,stored=true)
                        }
                    }
                }
            }
        } finally {
            synchronized(this@Client) {
                if(turn==null || turn===t)generating.value=false
                if(turn===t)stopTurn(t)
                t.output.cancel()
            }
        }
    }

    suspend fun receive(f: Frame) {
        if(inbox?.accept(f)==true || control(f))return
        if (Attachments.accept(f)) return
        if (PcImages.accept(f)) return
        val error = if (f.op == "error") errorText(f.args.optString("code")) else null
        if (error != null && f.args.optString("code") !in setOf("CANCELLED","HISTORY_MISSING")) info = error
        if (f.args.optBoolean("accessRequested")) info="已发送请求，请在电脑托盘确认并重新连接"
        if(f.args.has("fullRead"))pcFullRead=f.args.optBoolean("fullRead")
        if(f.request==modelQuery && (f.op=="error" || f.op=="done")){
            modelQuery=null
            if(error!=null)model=""
        }
        if (f.args.has("models")) {
            applyCapabilities(f.args)
            contextWindow=f.args.optInt("contextWindow")
            canRequestAccess=f.args.optBoolean("canRequestAccess")
            roots=f.args.optJSONArray("attachmentRoots")?.let { a-> List(a.length()){ a.getString(it) } }
            model = f.args.getJSONArray("models").optString(0)
            info = if (model.isEmpty()) "未加载模型" else ""
        }
        if(f.request==restoring && f.op in listOf("done","error")){
            restoring=null
            synchronized(this){
                // Older hosts report capabilities only after models.list. Replay even on error,
                // retaining the disabled defaults for unavailable tools.
                turn?.let(::resumeTurn)
            }
            return
        }
        val t = synchronized(this) { turn?.takeIf { it.request == f.request } }
        if (t == null) {
            Downloads.receive(f)
            return
        }
        t.next++
        if(f.op=="done"){
            try { for(call in t.tools)t.output.send(call) }
            catch(_:kotlinx.coroutines.CancellationException){return}
            t.tools.clear()
        }
        when (f.op) {
            "chat.accepted" -> { t.input?.let { lastInput=it };remoteTurn=t.request;mark(t,"电脑已收 · 等待回复") }
            "chat.budget" -> {
                val requested=f.args.optInt("requested")
                val budget=f.args.optInt("budget")
                val what=if(f.args.optBoolean("checkpoint"))"摘要" else "回复"
                outputBudget=if(budget<requested) "$what · 申请 $requested，受上下文限制为 $budget tokens"
                    else "$what · 输出预算 $budget tokens"
            }
            "chat.mcp" -> info = "Strata 正在使用电脑 MCP"
            "chat.recovered" -> contextStatus="已从电脑缓存续接未送达的历史"
            "chat.context" -> contextStatus=when(f.args.optString("state")){
                "compacting" -> "电脑正在压缩上下文"
                "compacted" -> "电脑压缩完成 · 预估 "+f.args.optInt("measured")+" tokens（未计 MCP）"
                else -> "电脑压缩失败，保留原记录"
            }
            "chat.usage","chat.executed","chat.result" -> try { t.output.send(f) }
                catch(_:kotlinx.coroutines.CancellationException){return}
            "chat.tool" -> {
                check(t.tools.size<32)
                t.tools.add(f)
            }
            "chat.delta", "chat.reasoning" -> try {
                if(receipts[t.request]!="接收中")mark(t,"接收中")
                val shot=if(f.op=="chat.delta")f.args.optJSONObject("screenshot") else null
                if(shot==null)t.output.send(f)
                else {
                    val message=try { Attachments.screenshot(app,shot,peer,f.data.decodeToString()) }
                    catch(_:Exception) { "\n\n[截图登记失败，请检查电脑连接和文件引用后重试。]\n\n" }
                    t.output.send(f.copy(data=message.encodeToByteArray()))
                }
            } catch (_: kotlinx.coroutines.CancellationException) {
                // The consumer has stopped while a delta was in flight.
            }
            "done", "error" -> synchronized(this) {
                if (info == "Strata 正在使用电脑 MCP") info = "电脑 MCP 已调用"
                if(turn!==t)return
                turn=null
                if(remoteTurn==t.request)remoteTurn=""
                if(f.op=="error" && t.next==1 && t.input!=null && f.args.optString("code")=="HISTORY_MISSING"){
                    inbox?.forget(t.request)
                    mark(t,"电脑历史已清空 · 正在完整同步")
                    t.output.close(MissingHistory())
                    return
                }
                if(f.args.optString("code") in setOf("CANCELLED","TURN_BUSY","RESUME_MISSING")){
                    inbox?.forget(t.request)
                }
                if(f.args.optString("code")=="CANCELLED"){
                    mark(t,"电脑已停止 · 未收全")
                    t.output.cancel(kotlinx.coroutines.CancellationException("电脑任务已停止"))
                    return
                }
                if(error!=null)mark(t,"未完成 · "+error)
                else mark(t,"已收到末帧 · 处理中")
                t.output.close(error?.let { IllegalStateException(it) })
            }
        }
    }
}
