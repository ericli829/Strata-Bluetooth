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
    private data class Turn(val request: String, val output: Channel<Frame>)
    private var turn: Turn? = null

    private fun submit(block: (Wire) -> Unit) {
        val w = wire ?: return
        val stop = close
        writer.execute { try { block(w) } catch (_: Exception) { stop() } }
    }
    fun send(op: String, r: String = id(), args: JSONObject = JSONObject()) =
        submit { it.send(op, r, args) }

    @Synchronized fun ready(w: Wire, supportsTools: Boolean = true, images: Boolean = false, stop: () -> Unit) {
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
        send("models.list")
    }
    @Synchronized fun lost() {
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
        turn?.output?.close(IllegalStateException("蓝牙断开，未自动重发"))
        turn = null
        Downloads.clear()
    }
    private fun errorText(code: String) = when (code) {
        "AUTH_FAILED" -> "检查电脑端 Strata API 端口和密钥"
        "UPSTREAM_UNAVAILABLE" -> "请检查电脑上的 Strata 模型"
        "CANCELLED" -> "已停止接收"
        "STALE_FILE", "EXPIRED" -> "文件已改变或授权过期，请重新选择"
        else -> "请求失败 · $code"
    }

    fun stream(payload: ByteArray) = flow {
        require(payload.size <= 4194304) { "消息历史超过 4 MiB" }
        val t = Turn(id(), Channel(128))
        synchronized(this@Client) {
            check(connected && model.isNotBlank()) { "请先连接电脑并加载模型" }
            check(turn == null) { "已有回答正在生成" }
            turn = t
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
        } finally {
            synchronized(this@Client) {
                if (turn === t) {
                    turn = null
                    send("cancel", t.request)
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
        when (f.op) {
            "chat.mcp" -> info = "Strata 正在使用电脑 MCP"
            "chat.delta", "chat.reasoning", "chat.tool" -> try {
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
                t.output.close(error?.let { IllegalStateException(it) })
            }
        }
    }
}
