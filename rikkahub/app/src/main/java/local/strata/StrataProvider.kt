package local.strata

import androidx.compose.runtime.staticCompositionLocalOf
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import me.rerere.ai.core.MessageRole
import me.rerere.ai.core.InputSchema
import me.rerere.ai.provider.*
import me.rerere.ai.ui.*
import org.json.JSONArray
import org.json.JSONObject
import kotlin.uuid.Uuid

val LocalPictures = staticCompositionLocalOf<Map<String, String>> { emptyMap() }

object StrataProvider : Provider<ProviderSetting.OpenAI> {
    val allowed = setOf("get_time_info","ask_user","chart_display","eval_javascript","clipboard_tool",
        "text_to_speech","get_screen_time","calendar_query","calendar_create")
    val providerId = Uuid.parse("bcca0ff8-a0ef-48fd-b4fb-e74cbe712071")
    val model = Model(
        id = Uuid.parse("b7055fb4-39f9-4042-a88a-0d80ed76cf08"),
        modelId = "strata-bluetooth",
        displayName = "Strata 蓝牙",
        inputModalities = listOf(Modality.TEXT, Modality.IMAGE),
        abilities = listOf(ModelAbility.TOOL, ModelAbility.REASONING),
        contextLength = 78000,
    )
    val settings = ProviderSetting.OpenAI(
        id = providerId, name = "Strata 蓝牙", models = listOf(model),
        baseUrl = "https://strata.invalid/v1", builtIn = true,
    )
    override suspend fun listModels(providerSetting: ProviderSetting.OpenAI) = listOf(model)

    fun pictures(messages: List<UIMessage>): Map<String, String> = buildMap {
        for (message in messages) {
            if (message.role != MessageRole.USER) continue
            message.parts.filterIsInstance<UIMessagePart.Image>().forEachIndexed { i, image ->
                val uri = android.net.Uri.parse(image.url)
                if (uri.scheme != "file") return@forEachIndexed
                val path = java.io.File(uri.path ?: return@forEachIndexed)
                if (path.parentFile != Client.app.filesDir.resolve(me.rerere.rikkahub.data.files.FileFolders.UPLOAD)) return@forEachIndexed
                put("asset:img_" + path.nameWithoutExtension + "_" + i, image.url)
            }
        }
    }

    override suspend fun streamText(
        providerSetting: ProviderSetting.OpenAI, messages: List<UIMessage>, params: TextGenerationParams,
    ): Flow<StreamChunk> = flow {
        val refs = pictures(messages)
        val history = JSONArray()
        if (refs.isNotEmpty()) history.put(JSONObject().put("role","system").put("content",
            "手机本地图片仅提供编号与用户文字说明。请根据说明在回答合适位置插入 ![说明](asset:img_编号)，使用用户提供的完整标识。不要猜测像素或路径。"))
        for (m in messages) {
            if (m.role == MessageRole.ASSISTANT) {
                appendAssistant(history, m)
                continue
            }
            if (m.role == MessageRole.TOOL) continue
            val content = m.parts.mapNotNull { part ->
                when (part) {
                    is UIMessagePart.Text -> part.text
                    is UIMessagePart.Image -> if (m.role == MessageRole.USER) {
                        val ref = refs.entries.firstOrNull { it.value == part.url }?.key
                        requireNotNull(ref) { "请使用本地相册附件，图片不会上传" }
                        "[手机配图 $ref]"
                    } else null
                    else -> null
                }
            }.joinToString("\n")
            if (content.isNotBlank()) history.put(JSONObject().put("role",m.role.name.lowercase()).put("content",content))
        }
        val request = JSONObject().put("model",Client.model).put("messages",history)
        val enabled = params.tools.filter { it.name in allowed && Client.toolsSupported }
        if (enabled.isNotEmpty()) {
            request.put("tools", JSONArray().apply {
                for (tool in enabled) {
                    val schema = tool.parameters() as? InputSchema.Obj
                    val parameters = JSONObject().put("type","object")
                        .put("properties", JSONObject(schema?.properties?.toString() ?: "{}"))
                    schema?.required?.let { parameters.put("required",JSONArray(it)) }
                    put(JSONObject().put("type","function").put("function",JSONObject()
                        .put("name",tool.name).put("description",tool.description).put("parameters",parameters)))
                }
            })
        }
        request.put("strata_mcp",Client.mcp && Client.toolsSupported)
        request.put("effort",params.reasoningLevel.effort.takeIf { it in setOf("low","medium","high") } ?: "off")
        params.temperature?.let { request.put("temperature",it.coerceIn(0f,2f).toDouble()) }
        params.maxTokens?.let { if (it > 0) request.put("max_tokens",it.coerceAtMost(32768)) }
        var part = ""
        var key = ""
        var usedTool = false
        suspend fun finishPart() {
            when (part) {
                "chat.delta" -> emit(StreamChunk.TextEnd(key))
                "chat.reasoning" -> emit(StreamChunk.ReasoningEnd(key))
            }
            part = ""
        }
        Client.stream(request.toString().toByteArray()).collect { frame ->
            val text = frame.data.decodeToString()
            if (part != frame.op) {
                finishPart()
                key = id()
                part = frame.op
                when (part) {
                    "chat.reasoning" -> emit(StreamChunk.ReasoningStart(key))
                    "chat.delta" -> emit(StreamChunk.TextStart(key))
                }
            }
            when (part) {
                "chat.reasoning" -> emit(StreamChunk.ReasoningDelta(key,text))
                "chat.delta" -> emit(StreamChunk.TextDelta(key,text))
                "chat.tool" -> {
                    val call = JSONObject(text)
                    val name = call.getString("name")
                    require(enabled.any { it.name == name }) { "未启用此工具" }
                    val callId = call.getString("id")
                    val input = call.getString("input")
                    JSONObject(input)
                    usedTool = true
                    emit(StreamChunk.ToolCallStart(callId,name))
                    emit(StreamChunk.ToolCallDelta(callId,inputDelta=input))
                    emit(StreamChunk.ToolCallEnd(callId))
                }
            }
        }
        finishPart()
        emit(StreamChunk.Finish(if (usedTool) "tool_calls" else "stop",id(),model.modelId))
    }

    internal fun appendAssistant(history: JSONArray, message: UIMessage) {
        val content = StringBuilder()
        val pending = mutableListOf<UIMessagePart.Tool>()
        fun flush() {
            if (pending.isEmpty() && content.isEmpty()) return
            val assistant = JSONObject().put("role","assistant").put("content",content.toString())
            if (pending.isNotEmpty()) assistant.put("tool_calls",JSONArray().apply {
                pending.forEach { t ->
                    put(JSONObject().put("id",t.toolCallId).put("type","function").put("function",
                        JSONObject().put("name",t.toolName).put("arguments",t.input.ifBlank { "{}" })))
                }
            })
            history.put(assistant)
            pending.forEach { t ->
                val result = t.output.filterIsInstance<UIMessagePart.Text>().joinToString("\n") { it.text }
                history.put(JSONObject().put("role","tool").put("tool_call_id",t.toolCallId).put("content",result))
            }
            pending.clear()
            content.clear()
        }
        for (piece in message.parts) {
            when (piece) {
                is UIMessagePart.Text -> {
                    if (pending.isNotEmpty()) flush()
                    content.append(piece.text)
                }
                is UIMessagePart.Tool -> if (piece.isExecuted && piece.toolName in allowed) pending.add(piece)
                else -> Unit
            }
        }
        flush()
    }

    override suspend fun generateText(
        providerSetting: ProviderSetting.OpenAI, messages: List<UIMessage>, params: TextGenerationParams,
    ): TextGenerationResult {
        var current = listOf(UIMessage(role=MessageRole.ASSISTANT,parts=emptyList()))
        val handler = StreamChunkHandler(model)
        var finish: String? = null
        streamText(providerSetting,messages,params).collect {
            current = handler.handle(current,it)
            if (it is StreamChunk.Finish) finish = it.finishReason
        }
        return TextGenerationResult(id(),model.modelId,current.last(),finish)
    }
}
