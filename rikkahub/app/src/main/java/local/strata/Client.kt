package local.strata

import android.content.Context
import androidx.compose.runtime.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.flow
import org.json.JSONObject
import java.util.concurrent.Executors

internal fun shouldRequestMcp(supported:Boolean,saved:Boolean?)=supported && (saved ?: true)

object Client {
    lateinit var app: Context
    var status by mutableStateOf("连接电脑")
    var info by mutableStateOf("")
    var model by mutableStateOf("")
    var mcp by mutableStateOf(false)
        private set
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
    var connected by mutableStateOf(false)
    private var wire: Wire? = null
    private var close: () -> Unit = {}
    private val writer = Executors.newSingleThreadExecutor()
    private data class Turn(val request:String,val output:Channel<Frame>,val device:String,val resume:Boolean,var next:Int=0)
    private var supportsResume=false
    internal val generating=kotlinx.coroutines.flow.MutableStateFlow(false)
    private val cancelled=linkedMapOf<String,String>()
    internal var delivery by mutableStateOf("")
    private val receipts=mutableStateMapOf<String,String>()
    private val order=mutableStateListOf<String>()
    private val confirmations=linkedMapOf<String,Pair<String,Int>>()
    internal fun history()=order.map { it.take(8)+" · "+receipts[it] }
    private fun confirm(t:Turn){
        if(!t.resume)return
        confirmations[t.request]=t.device to t.next
        if(confirmations.size>4)confirmations.remove(confirmations.keys.first())
        if(connected && peer==t.device)send("chat.received",t.request,JSONObject().put("count",t.next))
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

    private fun submit(block: (Wire) -> Unit) {
        val w = wire ?: return
        val stop = close
        writer.execute { try { block(w) } catch (_: Exception) { stop() } }
    }
    fun send(op: String, r: String = id(), args: JSONObject = JSONObject()) =
        submit { it.send(op, r, args) }

    @Synchronized fun ready(w: Wire, supportsTools: Boolean = true, images: Boolean = false, resume:Boolean=false, stop: () -> Unit) {
        supportsResume=resume
        chatImages = images
        wire = w
        close = stop
        toolsSupported = supportsTools
        if(peer.isNotBlank()){
            val prefs=app.getSharedPreferences("strata-peers",0)
            prefs.edit().putString("default",peer).apply()
            mcp=shouldRequestMcp(supportsTools,if(prefs.contains("mcp:$peer")) prefs.getBoolean("mcp:$peer",true) else null)
        }
        connected = true
        status = "蓝牙已连接"
        info = "查询模型中"
        if(resume){
            for(request in cancelled.filterValues{it==peer}.keys){
                send("cancel",request)
                cancelled.remove(request)
            }
        }
        send("models.list")
        // Idempotent replay covers a link loss immediately after the final frame.
        if(resume)confirmations.forEach { (request,ack) ->
            if(ack.first==peer)send("chat.received",request,JSONObject().put("count",ack.second))
        }
        turn?.let { t ->
            if(t.resume && resume && t.device==peer){
                mark(t,"已重连 · 从第 "+(t.next+1)+" 帧继续")
                send("chat.resume",t.request,JSONObject().put("next",t.next))
            }else fail(t,"电脑已更换或不支持续传")
        }
    }
    private fun fail(t:Turn,why:String){
        mark(t,why)
        t.output.close(IllegalStateException(why))
        turn=null
    }
    @Synchronized fun lost(reconnecting:Boolean=false) {
        PhoneVision.clear()
        Attachments.disconnect()
        roots=null
        canRequestAccess=false
        writeRequests=false
        pcFullRead=false
        peer=""
        wire = null
        mcp = false
        toolsSupported = false
        chatImages = false
        PcImages.clear()
        connected = false
        model = ""
        status = "蓝牙断开"
        info = ""
        turn?.let { t ->
            if(reconnecting && t.resume)mark(t,"连接中断 · 等待续传 "+t.next+" 帧已收")
            else fail(t,"蓝牙断开 · 回复未确认，未重复提交")
        }
        Downloads.clear()
    }
    private fun errorText(code: String) = when (code) {
        "RESUME_MISSING" -> "电脑无此回复或缓存已过期，未重新执行"
        "TURN_BUSY" -> "电脑仍在生成上一轮回复"
        "OUTPUT_LIMIT" -> "电脑回复超过缓存上限"
        "AUTH_FAILED" -> "检查电脑端 Strata API 端口和密钥"
        "UPSTREAM_UNAVAILABLE" -> "请检查电脑上的 Strata 模型"
        "CANCELLED" -> "已停止接收"
        "STALE_FILE", "EXPIRED" -> "文件已改变或授权过期，请重新选择"
        else -> "请求失败 · $code"
    }

    fun stream(payload: ByteArray) = flow {
        require(payload.size <= 4194304) { "消息历史超过 4 MiB" }
        val t = Turn(id(), Channel(128),peer,supportsResume)
        synchronized(this@Client) {
            check(connected && model.isNotBlank()) { "请先连接电脑并加载模型" }
            check(turn == null) { "已有回答正在生成" }
            check(peer==t.device)
            turn = t
            generating.value=true
            mark(t,"发送中 · 等待电脑确认")
            submit { w ->
                var seq = 0
                for (i in payload.indices step 32768) {
                    w.send("chat.part", t.request, data = payload.copyOfRange(i, minOf(i + 32768, payload.size)), seq = seq++)
                }
                w.send("chat.commit", t.request, JSONObject().put("length", payload.size), seq = seq)
            }
        }
        try {
            for (delta in t.output) emit(delta)
            synchronized(this@Client){
                mark(t,"回复已收全")
                confirm(t)
            }
        } finally {
            synchronized(this@Client) {
                if(turn==null || turn===t)generating.value=false
                if (turn === t) {
                    mark(t,"已停止 · 未收全")
                    turn = null
                    if(connected && peer==t.device)send("cancel",t.request)
                    else if(t.resume){
                        cancelled[t.request]=t.device
                        if(cancelled.size>4)cancelled.remove(cancelled.keys.first())
                    }
                }
                t.output.cancel()
            }
        }
    }

    suspend fun receive(f: Frame) {
        if (Attachments.accept(f)) return
        if (PcImages.accept(f)) return
        val error = if (f.op == "error") errorText(f.args.optString("code")) else null
        if (error != null) info = error
        if (f.args.optBoolean("accessRequested")) info="已发送请求，请在电脑托盘确认并重新连接"
        if(f.args.has("fullRead"))pcFullRead=f.args.optBoolean("fullRead")
        if (f.args.has("models")) {
            writeRequests=f.args.optBoolean("writeRequests")
            canRequestAccess=f.args.optBoolean("canRequestAccess")
            roots=f.args.optJSONArray("attachmentRoots")?.let { a-> List(a.length()){ a.getString(it) } }
            model = f.args.getJSONArray("models").optString(0)
            info = if (model.isEmpty()) "未加载模型" else ""
        }
        val t = synchronized(this) { turn?.takeIf { it.request == f.request } }
        if (t == null) {
            Downloads.receive(f)
            return
        }
        t.next++
        when (f.op) {
            "chat.accepted" -> mark(t,"电脑已收 · 等待回复")
            "chat.mcp" -> info = "Strata 正在使用电脑 MCP"
            "chat.delta", "chat.reasoning", "chat.tool" -> try {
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
                if (turn === t) turn = null
                if(error!=null)mark(t,"未完成 · "+error)
                else mark(t,"已收到末帧 · 处理中")
                t.output.close(error?.let { IllegalStateException(it) })
            }
        }
    }
}
