package local.strata

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.InputStream
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collect
import org.json.JSONObject
import org.json.JSONArray
import me.rerere.ai.core.MessageRole
import me.rerere.ai.ui.UIMessage
import me.rerere.ai.ui.UIMessagePart
import org.junit.Assert.*
import org.junit.Test

class LinkTest {
    @Test fun phoneScopeRejectsAbsoluteAndParentPaths() {
        assertEquals(listOf("文档","readme.txt"), relativeParts("文档/readme.txt"))
        for(path in listOf("/etc","../a","a/../b","a\\b","a//b"))
            assertTrue(runCatching { relativeParts(path) }.isFailure)
    }
    @Test fun toolRoundTripKeepsCallIdAndOrder() {
        val history = JSONArray()
        StrataProvider.appendAssistant(history, UIMessage(role = MessageRole.ASSISTANT, parts = listOf(
            UIMessagePart.Text("before"),
            UIMessagePart.Tool("time1", "get_time_info", "{}", listOf(UIMessagePart.Text("13:47"))),
            UIMessagePart.Text("after"),
        )))
        assertEquals(3, history.length())
        assertEquals("time1", history.getJSONObject(0).getJSONArray("tool_calls").getJSONObject(0).getString("id"))
        assertEquals("time1", history.getJSONObject(1).getString("tool_call_id"))
        assertEquals("13:47", history.getJSONObject(1).getString("content"))
        assertEquals("after", history.getJSONObject(2).getString("content"))
    }

    @Test fun resumeConsumesOnlyMissingFrames() = runBlocking {
        val first=ByteArrayOutputStream()
        val second=ByteArrayOutputStream()
        Client.ready(Wire(InputStream.nullInputStream(),first),resume=true){}
        try {
            Client.receive(Frame("done","models",JSONObject("""{"models":["test"]}"""),byteArrayOf()))
            val result=StringBuilder()
            val collector=launch(start=CoroutineStart.UNDISPATCHED){
                Client.stream("test".toByteArray()).collect{result.append(it.data.decodeToString())}
            }
            withTimeout(3000){while(!first.toString("UTF-8").contains("chat.commit")) delay(10)}
            val reader=Wire(ByteArrayInputStream(first.toByteArray()),ByteArrayOutputStream())
            reader.read()
            val request=reader.read().request
            suspend fun push(op:String,text:String="")=Client.receive(Frame(op,request,JSONObject(),text.encodeToByteArray()))
            push("chat.accepted")
            push("chat.delta","前")
            Client.lost(reconnecting=true)
            assertTrue(collector.isActive)
            Client.ready(Wire(InputStream.nullInputStream(),second),resume=true){}
            push("chat.delta","后")
            push("done")
            withTimeout(3000){collector.join();while(!second.toString("UTF-8").contains("chat.received"))delay(10)}
            assertEquals("前后",result.toString())
            val sent=second.toString("UTF-8")
            assertTrue(sent.contains("chat.resume") && sent.contains("\"next\":2"))
            assertTrue(sent.contains("\"count\":4") && !sent.contains("chat.commit"))
            assertTrue(Client.delivery.contains("已收全"))
        } finally { Client.lost() }
    }

    @Test fun deltaArrivesBeforeDoneAndCancellationTargetsRequest() = runBlocking {
        val sent = ByteArrayOutputStream()
        val wire = Wire(InputStream.nullInputStream(),sent)
        Client.ready(wire) {}
        try {
            Client.receive(Frame("done","models",JSONObject("""{"models":["test"]}"""),byteArrayOf()))
            val first = CompletableDeferred<String>()
            val job = launch(start = CoroutineStart.UNDISPATCHED) {
                Client.stream(ByteArray(40000)).collect { first.complete(it.data.decodeToString()) }
            }
            val request = withTimeout(3000) {
                var commit: Frame? = null
                while (commit == null) {
                    delay(10)
                    val input = ByteArrayInputStream(sent.toByteArray())
                    val reader = Wire(input,ByteArrayOutputStream())
                    runCatching {
                        while (input.available()>0) {
                            val f = reader.read()
                            if (f.op=="chat.commit") commit=f
                        }
                    }
                }
                requireNotNull(commit).request
            }
            Client.receive(Frame("chat.delta",request,JSONObject(),"第一段🙂".toByteArray()))
            assertEquals("第一段🙂",withTimeout(2000) { first.await() })
            assertTrue(job.isActive)
            job.cancelAndJoin()
            withTimeout(2000) {
                while (!sent.toString("UTF-8").contains("\"cancel\"")) delay(10)
            }
            assertTrue(sent.toString("UTF-8").substringAfterLast("\"cancel\"").contains(request))
        } finally { Client.lost() }
    }
}
