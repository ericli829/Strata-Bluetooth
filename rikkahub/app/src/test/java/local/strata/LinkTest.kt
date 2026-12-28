package local.strata

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.InputStream
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collect
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class LinkTest {
    @Test fun deltaArrivesBeforeDoneAndCancellationTargetsRequest() = runBlocking {
        val sent = ByteArrayOutputStream()
        val wire = Wire(InputStream.nullInputStream(),sent)
        Client.ready(wire) {}
        try {
            Client.receive(Frame("done","models",JSONObject("""{"models":["test"]}"""),byteArrayOf()))
            val first = CompletableDeferred<String>()
            val job = launch(start = CoroutineStart.UNDISPATCHED) {
                Client.stream(ByteArray(40000)).collect { first.complete(it) }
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
