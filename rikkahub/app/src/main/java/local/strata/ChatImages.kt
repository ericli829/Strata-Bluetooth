package local.strata

import android.graphics.Bitmap
import android.graphics.ImageDecoder
import android.net.Uri
import android.util.Base64
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import me.rerere.rikkahub.ui.components.richtext.ZoomableAsyncImage
import java.io.ByteArrayOutputStream
import java.io.File
import java.security.MessageDigest

internal suspend fun encodePhoto(url: String): String = withContext(Dispatchers.IO) {
    val uri = Uri.parse(url)
    val source = if (uri.scheme == "content" && selectedId(url) != null) {
        ImageDecoder.createSource(Client.app.contentResolver, uri)
    } else {
        val src = File(requireNotNull(uri.path)).canonicalFile
        val uploads = Client.app.filesDir.resolve(me.rerere.rikkahub.data.files.FileFolders.UPLOAD)
        require(src.parentFile == uploads.canonicalFile) { "图片不在附件目录" }
        if (!src.isFile) throw java.io.FileNotFoundException("图片附件已不可用，请重新选择")
        ImageDecoder.createSource(src)
    }
    encodeSource(source)
}

internal fun encodeSource(source:ImageDecoder.Source):String {
    val bmp = ImageDecoder.decodeBitmap(source) { decoder, info, _ ->
        val w = info.size.width
        val h = info.size.height
        val edge = maxOf(w,h)
        if (edge > 1536) decoder.setTargetSize(maxOf(1,(w*1536L/edge).toInt()),maxOf(1,(h*1536L/edge).toInt()))
        decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
    }
    return try {
        val bytes = ByteArrayOutputStream()
        for (quality in listOf(85,70,50,30,15)) {
            bytes.reset()
            check(bmp.compress(Bitmap.CompressFormat.JPEG,quality,bytes))
            if (bytes.size() <= 480000) break
        }
        require(bytes.size() <= 480000) { "图片过于复杂，请裁剪后发送" }
        "data:image/jpeg;base64," + Base64.encodeToString(bytes.toByteArray(), Base64.NO_WRAP)
    } finally { bmp.recycle() }
}

internal fun pcPath(raw: String): String? {
    val decoded = Uri.decode(raw.trim().trim('<','>')).replace('\\','/')
    val path = decoded.replaceFirst(Regex("^(?:file:|pcimg:)/{1,3}(?=[A-Za-z]:/)",RegexOption.IGNORE_CASE),"")
    return path.takeIf { it.length<=2048 && Regex("""(?i)^[a-z]:/[^:\p{Cc}]+\.(?:jpe?g|png|gif|webp|bmp)$""").matches(it) }
}

object PcImages {
    var current by mutableStateOf("")
    var received by mutableLongStateOf(0L)
    var errorPath by mutableStateOf("")
    val cache = mutableStateMapOf<String,String>()
    private var request = ""
    private var temp: File? = null
    private val digest = MessageDigest.getInstance("SHA-256")

    fun load(path:String) {
        if (!Client.connected || current.isNotEmpty()) return
        current=path
        received=0
        digest.reset()
        errorPath=""
        request=id()
        Client.send("image.preview",request,org.json.JSONObject().put("path",path))
    }
    fun cancel() {
        if(request.isNotEmpty()) Client.send("cancel",request)
        temp?.delete()
        temp=null
        current=""
        request=""
    }
    fun clear(){
        cancel()
        cache.values.forEach { Uri.parse(it).path?.let { p-> File(p).delete() } }
        cache.clear()
        errorPath=""
    }
    suspend fun accept(f:Frame):Boolean {
        if(request.isEmpty() || request!=f.request) return false
        val token=request
        try {
            when(f.op){
                "file.chunk" -> {
                    require(f.args.getLong("offset")==received && received+f.data.size<=16777216)
                    val file=temp ?: File.createTempFile("pc-",".image",Client.app.cacheDir).also { temp=it }
                    withContext(Dispatchers.IO) { file.appendBytes(f.data) }
                    if(request!=token){file.delete();return true}
                    digest.update(f.data)
                    received+=f.data.size
                    Client.send("ack",token,org.json.JSONObject().put("offset",received))
                }
                "done" -> {
                    val file=requireNotNull(temp)
                    require(received==f.args.getLong("size") &&
                        digest.digest().joinToString(""){"%02X".format(it)}==f.args.getString("sha256"))
                    val options=android.graphics.BitmapFactory.Options().apply { inJustDecodeBounds=true }
                    android.graphics.BitmapFactory.decodeFile(file.path,options)
                    require(options.outWidth>0 && options.outHeight>0 && options.outWidth.toLong()*options.outHeight<=50000000)
                    if(cache.size>=6) cache.remove(cache.keys.first())?.let { Uri.parse(it).path?.let { p->File(p).delete() } }
                    cache[current]=Uri.fromFile(file).toString()
                    temp=null
                    current=""
                    request=""
                }
                else -> error("preview")
            }
        } catch (_:Exception) {
            if(request==token){errorPath=current;cancel()}
        }
        return true
    }
}

@Composable
fun PcPicture(url:String,alt:String?) {
    val path=remember(url){pcPath(url)}
    if(path==null){ Text(alt ?: "不支持的图片地址");return }
    val ctx=androidx.compose.ui.platform.LocalContext.current
    val optedIn=remember(Policy.revision,Client.peer){
        Policy.mode(ctx,"transfer")!=Approval.MANUAL && Policy.mode(ctx,"pc_files")!=Approval.MANUAL
    }
    var verified by remember(path,Client.peer,Attachments.revision){mutableStateOf<String?>(null)}
    LaunchedEffect(path,Client.roots,optedIn){
        if(optedIn && !Client.roots.isNullOrEmpty() && verified==null && PcImages.cache[path]==null){
            try {
                val arg=kotlinx.serialization.json.JsonObject(mapOf("path" to kotlinx.serialization.json.JsonPrimitive(path)))
                verified=org.json.JSONObject(Attachments.lookup(ctx,arg)).getString("ref")
            }catch(_:Exception){ /* Leave manual image.preview available on legacy paths. */ }
        }
    }
    verified?.let { AttachmentCard(it);return }
    Column {
        val source=PcImages.cache[path]
        if(source!=null) ZoomableAsyncImage(source,alt,Modifier.fillMaxWidth().heightIn(min=100.dp,max=420.dp))
        Text(alt.orEmpty()+" · "+path,style=MaterialTheme.typography.bodySmall)
        if(PcImages.current==path) {
            TextButton(onClick={PcImages.cancel()}){ Text("已接收 "+PcImages.received/1024+" KB · 取消") }
        } else if(source==null) {
            if(PcImages.errorPath==path) Text("预览失败，请检查共享目录、格式和大小（最大 16 MiB）")
            OutlinedButton(onClick={PcImages.load(path)},enabled=Client.connected && Client.chatImages && PcImages.current.isEmpty()){
                Text(when { !Client.connected -> "请连接电脑"; !Client.chatImages -> "请更新 Bridge"; else -> "加载电脑图片" })
            }
        }
    }
}
