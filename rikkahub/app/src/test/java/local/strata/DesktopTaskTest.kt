package local.strata

import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.collect
import me.rerere.ai.provider.StepDelivery
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class DesktopTaskTest {
    @Test fun onlyExactTextIsReused() {
        val conversation=id()
        val large="hello 中文🙂".repeat(80)
        val body=JSONObject().put("model","m").put("conversation",conversation)
        val messages=JSONArray()
            .put(JSONObject().put("role","system").put("content",large))
            .put(JSONObject().put("role","user").put("content",large))
            .put(JSONObject().put("role","user").put("content",JSONArray().put(large)))
        body.put("messages",messages)
        fun prepare(previous:InputHistory?,peer:String="A")=InputHistory.prepare(body,peer,true,previous)
        val first=prepare(null)
        val prior=requireNotNull(first.snapshot)
        assertEquals(1,prior.hashes.size)
        assertEquals(0,prepare(prior,"B").reused)
        val packet=prepare(prior)
        val rows=JSONObject(packet.bytes.decodeToString()).getJSONArray("messages")
        assertEquals(1,packet.reused)
        assertTrue(packet.bytes.size<first.bytes.size)
        assertEquals(large,rows.getJSONObject(0).getString("content"))
        assertEquals(prior.hashes.single(),rows.getJSONObject(1).getString("reuse"))
        assertEquals(large,rows.getJSONObject(2).getJSONArray("content").getString(0))
        assertEquals(large,messages.getJSONObject(1).getString("content"))
        body.put("conversation",id())
        assertEquals(0,prepare(prior).reused)
        body.put("conversation",conversation)
        messages.getJSONObject(1).put("content",large+"!")
        assertEquals(0,prepare(prior).reused)
        assertNull(InputHistory.prepare(body,"A",false,prior).snapshot)
    }

    @Test fun missingInputRetriesOnlyBeforeAcceptance() = runBlocking {
        val sent=Channel<Frame>(Channel.UNLIMITED)
        val channel=object:FrameSender {
            override fun send(op:String,request:String,args:JSONObject,data:ByteArray,seq:Int) {
                sent.trySend(Frame(op,request,args,data))
            }
        }
        suspend fun next(op:String):Frame=withTimeout(3000) {
            var f=sent.receive()
            while(f.op!=op) f=sent.receive()
            f
        }
        val conversation=id()
        val body=JSONObject().put("conversation",conversation).put("model","test").put("messages",
            JSONArray().put(JSONObject().put("role","user").put("content","a".repeat(300))))
        assertEquals("0544612E671B71161724A463D39FBF6452950079DF5CD800E5E6F45A4405B9D1",InputHistory.fingerprint(("{\"role\":\"user\",\"content\":\""+"a".repeat(300)+"\"}").encodeToByteArray()))
        fun start()=async(start=CoroutineStart.UNDISPATCHED){
            runCatching { Client.chat(body,conversation,null,"").collect() }
        }
        suspend fun answer(op:String,ref:String)=Client.receive(Frame(op,ref,
            if(op=="error")JSONObject().put("code","HISTORY_MISSING") else JSONObject(),byteArrayOf()))
        try {
            Client.ready(channel,resume=true,replay=JSONObject().put("historyVersion",1)){}
            Client.receive(Frame("done",next("models.list").request,JSONObject("""{"models":["test"]}"""),byteArrayOf()))
            val first=start()
            val full=next("chat.commit")
            assertEquals(1,full.args.getInt("historyVersion"))
            answer("chat.accepted",full.request)
            answer("done",full.request)
            first.await().getOrThrow()
            val second=start()
            assertTrue(next("chat.part").data.decodeToString().contains("reuse"))
            answer("error",next("chat.commit").request)
            assertTrue(next("chat.part").data.decodeToString().contains("a".repeat(300)))
            val restored=next("chat.commit")
            answer("chat.accepted",restored.request)
            answer("done",restored.request)
            second.await().getOrThrow()
            val third=start()
            val admitted=next("chat.commit")
            answer("chat.accepted",admitted.request)
            answer("error",admitted.request)
            assertTrue(withTimeout(3000){third.await()}.isFailure)
        } finally { Client.lost() }
    }

    @Test fun processedTurnWaitsForDurableWrite() = runBlocking {
        val sent=Channel<Frame>(Channel.UNLIMITED)
        val channel=object:FrameSender {
            override fun send(op:String,request:String,args:JSONObject,data:ByteArray,seq:Int) {
                sent.trySend(Frame(op,request,args,data))
            }
        }
        suspend fun next(op:String):Frame=withTimeout(3000) {
            var f=sent.receive()
            while(f.op!=op) f=sent.receive()
            f
        }
        val delivery=StepDelivery()
        try {
            Client.ready(channel,resume=true){}
            Client.receive(Frame("done",next("models.list").request,JSONObject("""{"models":["test"]}"""),byteArrayOf()))
            val job=launch(start=CoroutineStart.UNDISPATCHED){
                Client.stream("test".encodeToByteArray(),"dialog",delivery).collect()
            }
            val commit=next("chat.commit")
            assertTrue(commit.args.getBoolean("awaitSave"))
            val request=commit.request
            Client.receive(Frame("chat.accepted",request,JSONObject(),byteArrayOf()))
            Client.receive(Frame("chat.delta",request,JSONObject(),"text".encodeToByteArray()))
            Client.receive(Frame("done",request,JSONObject(),byteArrayOf()))
            withTimeout(3000){job.join()}
            assertTrue(delivery.pending)
            Client.send("ping")
            val before=withTimeout(3000){sent.receive()}
            assertEquals("ping",before.op)
            val wait=async(start=CoroutineStart.UNDISPATCHED){delivery.awaitSaved()}
            assertFalse(wait.isCompleted)
            delivery.commit()
            delivery.commit()
            wait.await()
            val ack=next("chat.received")
            assertEquals(request,ack.request)
            assertEquals(3,ack.args.getInt("count"))
            assertTrue(ack.args.getBoolean("stored"))
            Client.send("ping")
            assertEquals("ping",withTimeout(3000){sent.receive()}.op)
        } finally { Client.lost() }
    }

    @Test fun refsAreBoundToTheSendingDeviceAndVersion() {
        val ref="asset:ref_"+"a".repeat(32)
        val row=JSONObject().put("ref",ref).put("name","p.jpg").put("size",4L)
            .put("path","D:\\folder\\p.jpg").put("version","B".repeat(64)).put("status","metadata_only")
        val result=desktopReferences(row,"pc").getValue(ref)
        assertEquals("pc",result.getString("peer"))
        assertFalse(result.has("received"))
        assertTrue(runCatching { desktopReferences(row,"") }.isFailure)
        assertTrue(runCatching { desktopReferences(row.put("status","received"),"pc") }.isFailure)
        assertTrue(runCatching { desktopReferences(row.put("status","metadata_only").put("version","bad"),"pc") }.isFailure)
        assertTrue(runCatching { desktopReferences(row.put("version","B".repeat(64)).put("path","D:\\..\\p.jpg"),"pc") }.isFailure)
    }
}
