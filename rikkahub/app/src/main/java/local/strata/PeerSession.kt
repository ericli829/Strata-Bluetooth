package local.strata

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.isActive
import kotlinx.coroutines.withContext
import org.json.JSONObject

// Identity comes from the authenticated adapter, never from a hello payload.
internal fun handshake(channel: FrameChannel): JSONObject {
    val request = id()
    channel.send("hello", request, JSONObject().put("resume", true))
    val reply = channel.read()
    require(reply.op == "hello" && reply.request == request && reply.data.isEmpty())
    return reply.args
}

// The adapter runs this on IO and owns close, reconnect policy and device-specific preferences.
internal suspend fun servePeer(
    channel: FrameChannel,
    peer: String,
    transport: String,
    close: () -> Unit,
    onFrame: () -> Unit,
    onReady: () -> Unit,
) {
    val caps = handshake(channel)
    withContext(Dispatchers.Main) {
        Client.peer = peer
        Client.ready(
            channel,
            supportsTools = caps.optBoolean("phoneTools"),
            images = caps.optBoolean("chatImages"),
            resume = caps.optBoolean("resume"),
            stopAck = caps.optBoolean("stopAck"),
            activeTurn = caps.optString("activeTurn"),
            replay = caps.optJSONObject("replay"),
            transport = transport,
            stop = close,
        )
        onFrame()
        onReady()
    }
    while (currentCoroutineContext().isActive) {
        val frame = channel.read()
        withContext(Dispatchers.Main) {
            onFrame()
            Client.receive(frame)
        }
    }
}
