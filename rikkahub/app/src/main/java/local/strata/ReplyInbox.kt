package local.strata

import androidx.compose.runtime.*
import org.json.JSONObject
import java.util.UUID

// Only opaque request IDs survive a process death, in this installation's private preferences.
// A preview cannot feed a provider, issue approval tickets, or acknowledge a full delivery.
internal class ReplyInbox(
    initial: List<String>,
    private val save: (List<String>) -> Unit,
    private val request: (String, JSONObject) -> Unit,
) {
    private data class Query(val id: String, val target: String, val from: Int)
    internal data class Page(val text: String, val notice: String, val next: Int)
    private var query by mutableStateOf<Query?>(null)
    private var cursors by mutableStateOf(emptyList<Int>())
    var pending by mutableStateOf(initial.filter { runCatching { UUID.fromString(it).toString() == it }.getOrDefault(false) }.distinct().take(4))
        private set
    var selected by mutableStateOf<String?>(null)
        private set
    var page by mutableStateOf<Page?>(null)
        private set
    val loading get() = query != null
    val hasPrevious get() = cursors.size > 1

    fun track(target: String) {
        pending = (listOf(target) + pending).distinct().take(4)
        if (selected != null && pending.none { it == selected }) close()
        save(pending)
    }

    fun forget(target: String) {
        if (target !in pending) return
        if (selected == target) close()
        pending = pending - target
        save(pending)
    }

    fun close() {
        query = null
        selected = null
        page = null
        cursors = emptyList()
    }

    fun open(target: String) {
        if (target !in pending) return
        selected = target
        load(listOf(0))
    }

    fun previous() {
        if (!loading && hasPrevious) load(cursors.dropLast(1))
    }

    fun next() {
        val next = page?.next ?: return
        if (!loading && next > cursors.last()) load(cursors + next)
    }

    private fun load(path: List<Int>) {
        val target = selected ?: return
        val q = Query(id(), target, path.last())
        cursors = path
        query = q
        page = null
        request(q.id, JSONObject().put("target", target).put("from", q.from))
    }

    fun accept(frame: Frame): Boolean {
        val q = query?.takeIf { it.id == frame.request } ?: return false
        query = null
        val args = frame.args
        val next = args.optInt("next", -2)
        val state = args.optString("state")
        val valid = frame.op == "done" && q.target == args.optString("target") &&
            q.from == args.optInt("from", -1) && (next == -1 || next in (q.from + 1)..65536) &&
            frame.data.size <= 32768
        page = when {
            frame.op == "error" && args.optString("code") == "RESUME_MISSING" ->
                Page("", "电脑上没有可用缓存，可能已过期或已确认。", -1)
            !valid -> Page("", "无法读取此页，请重新打开。", -1)
            state == "running" -> Page("", "电脑还在生成，结束后可再查看。", -1)
            state == "partial" -> Page(frame.data.decodeToString(), "任务未完成，以下仅为部分正文。", next)
            state == "tool" -> Page(frame.data.decodeToString(), "任务需要手机工具，预览不会执行工具。", next)
            state == "done" -> Page(frame.data.decodeToString(),
                if (frame.data.isEmpty()) "此回复没有可预览的正文。" else "仅供查看，未写入会话。", next)
            else -> Page("", "无法识别回复状态。", -1)
        }
        return true
    }
}
