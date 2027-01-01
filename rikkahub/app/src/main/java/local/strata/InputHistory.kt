package local.strata

import java.security.MessageDigest
import java.util.UUID
import org.json.JSONArray
import org.json.JSONObject

internal class MissingHistory : Exception()

// Keep only fingerprints on Android. A row can be reused wherever it appears, but the
// complete ordering, current system prompt, images and tool policy come from this request.
internal data class InputHistory(
    val peer: String,
    val model: String,
    val conversation: String,
    val hashes: Set<String>,
) {
    data class Packet(val bytes: ByteArray, val snapshot: InputHistory?, val reused: Int)

    companion object {
        private const val HEX = "0123456789ABCDEF"
        internal fun fingerprint(bytes: ByteArray, digest: MessageDigest = MessageDigest.getInstance("SHA-256")) =
            buildString(64) {
                for (b in digest.digest(bytes)) {
                    append(HEX[(b.toInt() and 255) ushr 4])
                    append(HEX[b.toInt() and 15])
                }
            }

        fun prepare(body: JSONObject, peer: String, supported: Boolean, prior: InputHistory?): Packet {
            val conversation = body.optString("conversation")
            if (!supported || runCatching { UUID.fromString(conversation) }.isFailure)
                return Packet(body.toString().encodeToByteArray(), null, 0)
            val model = body.getString("model")
            val base = prior?.takeIf { it.peer == peer && it.model == model && it.conversation == conversation }
            val next = mutableSetOf<String>()
            val digest = MessageDigest.getInstance("SHA-256")
            val messages = body.getJSONArray("messages")
            val rows = JSONArray()
            var reused = 0
            for (i in 0 until messages.length()) {
                val row = messages.getJSONObject(i)
                val text = row.opt("content") is String && row.optString("role") in listOf("user", "assistant", "tool")
                val bytes = if (text) row.toString().encodeToByteArray() else null
                if (bytes != null && bytes.size >= 256) {
                    val hash = fingerprint(bytes,digest)
                    next.add(hash)
                    if (base?.hashes?.contains(hash) == true) {
                        rows.put(JSONObject().put("reuse", hash))
                        reused++
                        continue
                    }
                }
                rows.put(row)
            }
            val envelope = JSONObject()
            body.keys().forEach { key -> envelope.put(key, if (key == "messages") rows else body.get(key)) }
            return Packet(envelope.toString().encodeToByteArray(), InputHistory(peer, model, conversation, next), reused)
        }
    }
}
