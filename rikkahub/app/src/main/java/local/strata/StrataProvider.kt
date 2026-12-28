package local.strata

import androidx.compose.runtime.staticCompositionLocalOf
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import me.rerere.ai.core.MessageRole
import me.rerere.ai.provider.*
import me.rerere.ai.ui.*
import org.json.JSONArray
import org.json.JSONObject
import kotlin.uuid.Uuid

val LocalPictures = staticCompositionLocalOf<Map<String, String>> { emptyMap() }

object StrataProvider : Provider<ProviderSetting.OpenAI> {
    val providerId = Uuid.parse("bcca0ff8-a0ef-48fd-b4fb-e74cbe712071")
    val model = Model(
        id = Uuid.parse("b7055fb4-39f9-4042-a88a-0d80ed76cf08"),
        modelId = "strata-bluetooth",
        displayName = "Strata 蓝牙",
        inputModalities = listOf(Modality.TEXT, Modality.IMAGE),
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
        params.temperature?.let { request.put("temperature",it.coerceIn(0f,2f).toDouble()) }
        params.maxTokens?.let { if (it > 0) request.put("max_tokens",it.coerceAtMost(32768)) }
        val key = id()
        emit(StreamChunk.TextStart(key))
        Client.stream(request.toString().toByteArray()).collect { emit(StreamChunk.TextDelta(key,it)) }
        emit(StreamChunk.TextEnd(key))
        emit(StreamChunk.Finish("stop", key, model.modelId))
    }

    override suspend fun generateText(
        providerSetting: ProviderSetting.OpenAI, messages: List<UIMessage>, params: TextGenerationParams,
    ): TextGenerationResult {
        val text = StringBuilder()
        streamText(providerSetting,messages,params).collect { if (it is StreamChunk.TextDelta) text.append(it.text) }
        return TextGenerationResult(id(),model.modelId,UIMessage(role=MessageRole.ASSISTANT,
            parts=listOf(UIMessagePart.Text(text.toString()))),"stop")
    }
}
