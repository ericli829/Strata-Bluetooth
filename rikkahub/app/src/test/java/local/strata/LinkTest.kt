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

    @Test fun stopSurvivesDisconnectAndAllowsNextTurn() = runBlocking {
        val before=ByteArrayOutputStream()
        val after=ByteArrayOutputStream()
        suspend fun awaitFrame(out:ByteArrayOutputStream,op:String):Frame=withTimeout(3000){
            var found:Frame?=null
            while(found==null){
                val input=ByteArrayInputStream(out.toByteArray())
                val reader=Wire(input,ByteArrayOutputStream())
                runCatching {
                    while(input.available()>0){
                        val f=reader.read()
                        if(f.op==op)found=f
                    }
                }
                if(found==null)delay(10)
            }
            requireNotNull(found)
        }
        fun ready(out:ByteArrayOutputStream)=Client.ready(Wire(InputStream.nullInputStream(),out),resume=true,stopAck=true){}
        suspend fun models()=Client.receive(Frame("done","models",JSONObject("""{"models":["test"]}"""),byteArrayOf()))
        ready(before)
        try {
            models()
            val first=launch(start=CoroutineStart.UNDISPATCHED){Client.stream("a".encodeToByteArray(),"one").collect{}}
            val old=awaitFrame(before,"chat.commit").request
            Client.stopConversation("other")
            assertTrue(Client.generating.value)
            Client.stopConversation("one")
            assertEquals(old,awaitFrame(before,"chat.stop").args.getString("target"))
            first.join()
            assertFalse(Client.generating.value)
            Client.lost(reconnecting=true)
            ready(after)
            val retry=awaitFrame(after,"chat.stop")
            assertEquals(old,retry.args.getString("target"))
            assertFalse(after.toString("UTF-8").contains("chat.resume"))
            models()
            val second=launch(start=CoroutineStart.UNDISPATCHED){Client.stream("b".encodeToByteArray(),"one").collect{}}
            val next=awaitFrame(after,"chat.commit").request
            Client.receive(Frame("done",retry.request,JSONObject().put("stopped",true).put("stopTarget",old).put("activeTurn",next),byteArrayOf()))
            assertEquals(next,Client.remoteTurn)
            Client.receive(Frame("error",old,JSONObject().put("code","CANCELLED"),byteArrayOf()))
            assertTrue(second.isActive)
            Client.receive(Frame("done",next,JSONObject(),byteArrayOf()))
            second.join()
            assertFalse(Client.generating.value)
            assertTrue(Client.delivery.contains("已收全"))
            assertEquals("",Client.remoteTurn)
        } finally {Client.lost()}
    }

    @Test fun replayDoesNotRequireALoadedModel() = runBlocking {
        for (early in listOf(true,false)) {
            val sent=java.util.concurrent.LinkedBlockingQueue<Frame>()
            var current=""
            val channel=object:FrameSender {
                override fun send(op:String,request:String,args:JSONObject,data:ByteArray,seq:Int) {
                    if(op=="chat.commit")current=request
                    if(op!="chat.received" || request==current)sent.add(Frame(op,request,args,data))
                }
            }
            fun next(op:String):Frame {
                val frame=requireNotNull(sent.poll(3,java.util.concurrent.TimeUnit.SECONDS))
                assertEquals(op,frame.op)
                return frame
            }
            try {
                Client.ready(channel,resume=true){}
                val first=next("models.list")
                Client.receive(Frame("done",first.request,JSONObject("""{"models":["test"]}"""),byteArrayOf()))
                val result=StringBuilder()
                val job=launch(start=CoroutineStart.UNDISPATCHED){
                    Client.stream("q".encodeToByteArray()).collect { result.append(it.data.decodeToString()) }
                }
                next("chat.part")
                val request=next("chat.commit").request
                Client.receive(Frame("chat.accepted",request,JSONObject(),byteArrayOf()))
                Client.revokePython()
                assertEquals(request,next("agent.revoke").args.getString("target"))
                Client.lost(reconnecting=true)
                val caps=if(early) JSONObject("""{"desktopAgent":true,"systemPython":true}""") else null
                Client.ready(channel,resume=true,replay=caps){}
                if(early)assertEquals(request,next("chat.resume").request)
                val refresh=next("models.list")
                Client.receive(Frame("error",refresh.request,JSONObject("""{"code":"UPSTREAM_UNAVAILABLE"}"""),byteArrayOf()))
                if(!early)assertEquals(request,next("chat.resume").request)
                assertEquals(early,Client.systemPython)
                assertTrue(Client.model.isBlank())
                Client.receive(Frame("chat.delta",request,JSONObject(),"cached".encodeToByteArray()))
                Client.receive(Frame("done",request,JSONObject(),byteArrayOf()))
                withTimeout(3000){job.join()}
                assertEquals("cached",result.toString())
                assertEquals(request,next("chat.received").request)
            } finally { Client.lost() }
        }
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
            val request=generateSequence { reader.read() }.first { it.op=="chat.part" }.request
            suspend fun push(op:String,text:String="")=Client.receive(Frame(op,request,JSONObject(),text.encodeToByteArray()))
            push("chat.accepted")
            push("chat.delta","前")
            push("chat.tool","旧凭据")
            Client.lost(reconnecting=true)
            assertTrue(collector.isActive)
            Client.ready(Wire(InputStream.nullInputStream(),second),resume=true){}
            withTimeout(3000){while(!second.toString("UTF-8").contains("models.list"))delay(10)}
            assertFalse(second.toString("UTF-8").contains("chat.resume"))
            val models=Wire(ByteArrayInputStream(second.toByteArray()),ByteArrayOutputStream()).read()
            Client.receive(Frame("done",models.request,JSONObject("""{"models":["test"],"systemPython":true}"""),byteArrayOf()))
            assertTrue(Client.systemPython)
            push("chat.tool","后")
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
