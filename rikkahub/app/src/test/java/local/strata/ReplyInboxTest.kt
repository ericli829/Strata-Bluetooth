package local.strata

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class ReplyInboxTest {
    @Test fun restoredIdsAreBoundedAndPreviewIsExplicit() {
        var saved = emptyList<String>()
        val requests = mutableListOf<Pair<String, JSONObject>>()
        fun restart() = ReplyInbox(saved, { saved = it }) { key, args -> requests.add(key to args) }
        val first = restart()
        val ids = List(5) { id() }
        ids.forEach(first::track)
        assertEquals(ids.drop(1).reversed(), saved)
        val inbox = restart()
        inbox.open(ids.first())
        assertTrue(requests.isEmpty())
        val target = ids.last()
        inbox.open(target)
        fun answer(text: String, next: Int, from: Int, state: String = "done") {
            val (key, args) = requests.last()
            assertEquals(target, args.getString("target"))
            assertEquals(from, args.getInt("from"))
            val reply = JSONObject().put("target", target).put("from", from).put("next", next).put("state", state)
            assertTrue(inbox.accept(Frame("done", key, reply, text.encodeToByteArray())))
        }
        answer("前🙂", 7, 0)
        assertEquals("前🙂", inbox.page?.text)
        inbox.next()
        answer("后", -1, 7)
        assertTrue(inbox.hasPrevious)
        inbox.previous()
        answer("前🙂", 7, 0)
        assertEquals(3, requests.size)
        inbox.close()
        assertNull(inbox.page)
        assertTrue(target in restart().pending)
        inbox.forget(target)
        assertFalse(target in restart().pending)
    }

    @Test fun rejectsMismatchedOrStaleAnswersAndExplainsExpiration() {
        var key = ""
        val target = id()
        val inbox = ReplyInbox(listOf(target, "invalid"), {}) { q, _ -> key = q }
        assertEquals(listOf(target), inbox.pending)
        inbox.open(target)
        val old = key
        inbox.close()
        inbox.open(target)
        val args = JSONObject().put("target", id()).put("from", 0).put("next", -1).put("state", "done")
        assertFalse(inbox.accept(Frame("done", old, args, "old".encodeToByteArray())))
        assertTrue(inbox.loading)
        inbox.accept(Frame("done", key, args, "wrong".encodeToByteArray()))
        assertEquals("", inbox.page?.text)
        inbox.open(target)
        inbox.accept(Frame("error", key, JSONObject().put("code", "RESUME_MISSING"), byteArrayOf()))
        assertTrue(inbox.page!!.notice.contains("过期"))
    }

    @Test fun helloMustMatchTheNewConnection() {
        var echoed = ""
        var stale = false
        val channel = object : FrameChannel {
            override fun send(op: String, request: String, args: JSONObject, data: ByteArray, seq: Int) {
                assertEquals("hello", op)
                assertTrue(args.getBoolean("resume"))
                echoed = request
            }
            override fun read() = Frame("hello", if (stale) "old" else echoed, JSONObject().put("resume", true), byteArrayOf())
        }
        assertTrue(handshake(channel).getBoolean("resume"))
        stale = true
        assertTrue(runCatching { handshake(channel) }.isFailure)
    }
}
