package local.strata

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.material3.*
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.ui.Modifier
import android.provider.Settings
import android.os.Build
import androidx.compose.runtime.*
import androidx.compose.ui.platform.LocalContext
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.*
import me.rerere.ai.core.InputSchema
import me.rerere.ai.core.Tool
import me.rerere.ai.ui.UIMessagePart

private const val READ = Intent.FLAG_GRANT_READ_URI_PERMISSION
private fun prefs(ctx:Context)=ctx.getSharedPreferences("strata-phone-folder",Context.MODE_PRIVATE)
internal fun folder(ctx:Context):Uri? = prefs(ctx).getString("tree",null)?.let(Uri::parse)?.takeIf { tree ->
    if(tree.toString()==FULL_SCOPE) allFilesGranted() else ctx.contentResolver.persistedUriPermissions.any { it.uri==tree && it.isReadPermission }
}

@Composable
fun PhoneFilesButton(){
    val ctx=LocalContext.current
    var root by remember { mutableStateOf(folder(ctx)) }
    var dialog by remember { mutableStateOf(false) }
    fun replace(uri:Uri?){
        try {
            val resolver=ctx.contentResolver
            if(uri!=null && uri.toString()!=FULL_SCOPE) resolver.takePersistableUriPermission(uri,READ)
            val old=root
            prefs(ctx).edit().putString("tree",uri?.toString()).apply()
            root=uri
            Attachments.revision++
            if(old!=null && old!=uri && old.toString()!=FULL_SCOPE) runCatching { resolver.releasePersistableUriPermission(old,READ) }
            dialog=false
        } catch (_:Exception) { Client.info="无法保留目录权限，请选择本地文件夹" }
    }
    val choose=rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        if(uri!=null) replace(uri)
    }
    var requestFull by remember { mutableStateOf(false) }
    val settings=rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()){
        if(requestFull && allFilesGranted())replace(Uri.parse(FULL_SCOPE))
        else {
            root=folder(ctx)
            Attachments.revision++
            if(requestFull)Client.info="系统未授予所有文件访问，原范围不变"
        }
        requestFull=false
    }
    fun configure(enable:Boolean){
        if(enable && allFilesGranted()){replace(Uri.parse(FULL_SCOPE));return}
        requestFull=enable
        try {
            settings.launch(Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION,Uri.parse("package:"+ctx.packageName)))
        }catch(_:android.content.ActivityNotFoundException){
            try{ settings.launch(Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION)) }
            catch(_:Exception){requestFull=false;Client.info="请在系统设置中管理所有文件访问权限"}
        }
    }
    FilterChip(selected=root!=null,onClick={root=folder(ctx);dialog=true},label={Text(when{
        root==null -> "手机文件"
        root.toString()==FULL_SCOPE -> "手机文件 · 完全访问"
        else -> "手机文件 · 已授权"
    })})
    if(dialog) AlertDialog(onDismissRequest={dialog=false},title={Text("文件访问范围 · 只读")},
        text={Column(Modifier.verticalScroll(rememberScrollState())){
            Text(when{
                root==null -> "手机 · 未授权"
                root.toString()==FULL_SCOPE -> "手机 · 当前用户的全部共享存储"
                else -> "手机 · "+DocumentsContract.getTreeDocumentId(requireNotNull(root))
            })
            Text("文件名及获批的文本会发往电脑。完全访问使用 Android 所有文件权限，系统权限包含写入能力，模型工具仅开放读取，不跨用户空间。")
            TextButton(onClick={choose.launch(null)}){Text("仅允许选定目录")}
            if(Build.VERSION.SDK_INT>=30){
                if(root.toString()!=FULL_SCOPE)TextButton(onClick={configure(true)}){Text("允许完全访问手机存储")}
                if(allFilesGranted())TextButton(onClick={configure(false)}){Text("管理或撤销系统所有文件权限")}
            }
            if(root!=null)TextButton(onClick={replace(null)}){Text("停止模型访问手机文件")}
            if(Client.connected){
                HorizontalDivider()
                Text("电脑共享 · "+(Client.roots?.joinToString("、")?.ifBlank{"无"} ?: "请更新 Bridge"))
                Text("在电脑托盘的「手机 · 电脑文件」增减范围。电脑 MCP 独立控制，默认开启，可按电脑关闭。")
                if(Client.pcFullRead)Text("全部固定盘已允许只读访问")
                else if(Client.canRequestAccess)TextButton(onClick={
                    Client.send("files.requestAccess")
                    dialog=false
                }){Text("请求允许完全访问电脑固定盘")}
            }
        }},
        confirmButton={TextButton(onClick={dialog=false}){Text("完成")}})

}

internal fun relativeParts(path:String): List<String> {
    if(path.isEmpty() || path==".") return emptyList()
    val parts=path.split('/')
    require(parts.size<=32 && parts.all { it.isNotBlank() && it!="." && it!=".." && '\\' !in it && '\u0000' !in it }){"只能使用授权目录内的相对路径"}
    return parts
}

private data class Entry(val id:String,val name:String,val dir:Boolean,val size:Long,val mime:String="",val modified:Long=0)
private fun query(ctx:Context,tree:Uri,args:JsonObject):String {
    val resolver=ctx.contentResolver
    val action=args["action"]?.jsonPrimitive?.content.orEmpty()
    val path=args["path"]?.jsonPrimitive?.content.orEmpty()
    val term=args["query"]?.jsonPrimitive?.content.orEmpty()
    val full=tree.toString()==FULL_SCOPE
    val rootId=if(full)"" else DocumentsContract.getTreeDocumentId(tree)
    val projection=arrayOf(Document.COLUMN_DOCUMENT_ID,Document.COLUMN_DISPLAY_NAME,Document.COLUMN_MIME_TYPE,Document.COLUMN_SIZE,Document.COLUMN_LAST_MODIFIED)
    fun children(parent:String):Sequence<Entry> = sequence {
        if(full){
            if(parent.isEmpty()){
                for(volume in volumes(ctx).keys)yield(Entry(volume,volume,true,0))
            }else{
                val dir=storageFile(ctx,parent)
                val files=dir.listFiles() ?: error("系统拒绝读取目录")
                for(file in files){
                    val name=file.name
                    val doc=parent+"/"+name
                    if(runCatching { safeStorageParts(doc.substringAfter('/')) }.isFailure)continue
                    if(!file.canRead() || file.canonicalFile!=file)continue
                    val directory=file.isDirectory
                    yield(Entry(doc,name,directory,file.length(),if(directory)"" else attachmentType(name),file.lastModified()))
                }
            }
            return@sequence
        }
        val uri=DocumentsContract.buildChildDocumentsUriUsingTree(tree,parent)
        val rows=requireNotNull(resolver.query(uri,projection,null,null,null))
        rows.use { c ->
            while(c.moveToNext()){
                val name=c.getString(1) ?: continue
                if('/' in name || '\\' in name || name=="." || name=="..") continue
                yield(Entry(c.getString(0),name,c.getString(2)==Document.MIME_TYPE_DIR,if(c.isNull(3)) -1L else c.getLong(3),c.getString(2).orEmpty(),c.getLong(4)))
            }
        }
    }
    var target=Entry(rootId,"",true,0)
    for(part in relativeParts(path)){
        require(target.dir)
        target=children(target.id).filter { it.name==part }.singleOrNull() ?: error("路径不存在或名称重复")
    }
    if(action=="view_image"){
        check(!target.dir && target.size in 1..33554432L && attachmentType(target.name,target.mime).startsWith("image/")){"需要不超过 32 MiB 的手机图片，请用 list 或 search 确认路径"}
        val ref=Attachments.phone(ctx,tree,target.id,target.name,target.size,target.mime,target.modified)
        val source=requireNotNull(Attachments.find(ctx,ref)).localUri(ctx)
        val encoded=encodeSource(android.graphics.ImageDecoder.createSource(resolver,source))
        check(folder(ctx)==tree){"授权已变更"}
        return PhoneVision.queue(tree.toString(),ref,encoded)
    }
    if(action=="read"){
        require(!target.dir && target.size<=1048576){"请选择 1 MiB 以内的 UTF-8 文本文件"}
        val start=args["offset"]?.jsonPrimitive?.intOrNull ?: 0
        require(start in 0..1048576)
        val input=if(full) storageFile(ctx,target.id).inputStream()
            else requireNotNull(resolver.openInputStream(DocumentsContract.buildDocumentUriUsingTree(tree,target.id)))
        return input.bufferedReader(Charsets.UTF_8).use { reader ->
            var remaining=start
            while(remaining>0){
                val count=reader.skip(remaining.toLong()).toInt()
                if(count==0)break
                remaining-=count
            }
            val buffer=CharArray(12001)
            var n=0
            while(n<buffer.size){
                val read=reader.read(buffer,n,buffer.size-n)
                if(read<=0)break
                n+=read
            }
            val text=String(buffer,0,minOf(n,12000))
            require('\u0000' !in text && '\uFFFD' !in text){"不支持此编码或二进制文件"}
            buildJsonObject {
                put("path",path);put("text",text)
                if(n>12000)put("nextOffset",start+12000)
            }.toString()
        }
    }
    require(target.dir && action in listOf("list","search"))
    require(action!="search" || term.isNotBlank()){"请提供文件名关键词"}
    val queue=ArrayDeque<Pair<String,String>>()
    queue.add(target.id to path.takeUnless { it=="." }.orEmpty())
    val seen=mutableSetOf<String>()
    val items=mutableListOf<JsonObject>()
    val offset=args["offset"]?.jsonPrimitive?.intOrNull ?: 0
    require(offset in 0..5000)
    var matched=0
    var scanned=0
    while(queue.isNotEmpty() && seen.size<100 && scanned<5000 && items.size<41){
        val (parent,prefix)=queue.removeFirst()
        if(!seen.add(parent))continue
        for(child in children(parent)){
            if(++scanned>5000 || items.size>=41){if(full)break else continue}
            val relative=if(prefix.isEmpty())child.name else "$prefix/"+child.name
            if(action=="search" && child.dir)queue.add(child.id to relative)
            if(!child.name.contains(term,true) || matched++<offset) continue
            items.add(buildJsonObject { put("path",relative);put("directory",child.dir);put("bytes",child.size)
                if(!child.dir){
                    put("mime",child.mime)
                    put("ref",Attachments.phone(ctx,tree,child.id,child.name,child.size,child.mime,child.modified))
                }
            })
        }
    }
    return buildJsonObject {
        put("items",JsonArray(items.take(40)))
        if(items.size>40)put("nextOffset",offset+40)
        if(scanned>=5000 || seen.size>=100)put("limited",true)
    }.toString()
}

fun phoneFileTools(ctx:Context):List<Tool>{
    val tree=folder(ctx) ?: return emptyList()
    return listOf(Tool(name="phone_files",
        description="Android phone storage only. view_image(path) sends one approved image for visual analysis, not for display alone. list a directory, search recursively by filename query, or read up to 12000 chars of UTF-8 text (1 MiB file limit) subject to approvals. Use exact ref in ![name](ref) to display a file on Android without reading it. search requires query. In full storage mode list root first and use primary/Download etc. Paths relative to selected folder, omit path for root. Use nextOffset as offset for next page.",
        parameters={InputSchema.Obj(properties=buildJsonObject {
            put("action",buildJsonObject{put("type","string");put("enum",buildJsonArray{add("list");add("search");add("read");add("view_image")})})
            for(k in listOf("path","query"))put(k,buildJsonObject{put("type","string")})
            put("offset",buildJsonObject{put("type","integer")})
        },required=listOf("action"))},
        needsApproval={it.jsonObject["action"]?.jsonPrimitive?.content !in listOf("list","search")},
        execute={input->
            val result=withContext(Dispatchers.IO) {
                try {
                    check(folder(ctx)==tree){"目录授权已变更"}
                    val text=query(ctx,tree,input.jsonObject)
                    check(folder(ctx)==tree){"目录授权已变更"}
                    text
                } catch(e:Exception) { "读取手机文件失败："+(e.message ?: "请检查目录授权") }
            }
            listOf(UIMessagePart.Text(result))
        }))
}
