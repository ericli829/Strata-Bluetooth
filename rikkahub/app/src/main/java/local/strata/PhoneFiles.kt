package local.strata

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.material3.*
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
private fun folder(ctx:Context):Uri? = prefs(ctx).getString("tree",null)?.let(Uri::parse)

@Composable
fun PhoneFilesButton(){
    val ctx=LocalContext.current
    var root by remember { mutableStateOf(folder(ctx)) }
    var dialog by remember { mutableStateOf(false) }
    fun replace(uri:Uri?){
        try {
            val resolver=ctx.contentResolver
            if(uri!=null) resolver.takePersistableUriPermission(uri,READ)
            val old=root
            prefs(ctx).edit().putString("tree",uri?.toString()).apply()
            root=uri
            if(old!=null && old!=uri) runCatching { resolver.releasePersistableUriPermission(old,READ) }
            dialog=false
        } catch (_:Exception) { Client.info="无法保留目录权限，请选择本地文件夹" }
    }
    val choose=rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        if(uri!=null) replace(uri)
    }
    FilterChip(selected=root!=null,onClick={dialog=true},label={Text(if(root==null)"手机文件" else "手机文件 · 已授权")})
    if(dialog) AlertDialog(onDismissRequest={dialog=false},title={Text("手机文件 · 只读")},
        text={Text((root?.let { "已选目录 "+DocumentsContract.getTreeDocumentId(it)+"\n\n" } ?: "")+
            "选一次文件夹，之后可直接在聊天中让模型列目录、按名称查找文件。读取 UTF-8 文本需要确认。文件名和获准读取的内容会通过蓝牙发送到电脑，并可能保留在聊天记录中。")},
        confirmButton={TextButton(onClick={choose.launch(null)}){Text(if(root==null)"选择文件夹" else "更换文件夹")}},
        dismissButton={TextButton(onClick={if(root!=null) replace(null) else dialog=false}){Text(if(root!=null)"取消授权" else "关闭")}})
}

internal fun relativeParts(path:String): List<String> {
    if(path.isEmpty() || path==".") return emptyList()
    val parts=path.split('/')
    require(parts.size<=32 && parts.all { it.isNotBlank() && it!="." && it!=".." && '\\' !in it && '\u0000' !in it }){"只能使用授权目录内的相对路径"}
    return parts
}

private data class Entry(val id:String,val name:String,val dir:Boolean,val size:Long)
private fun query(ctx:Context,tree:Uri,args:JsonObject):String {
    val resolver=ctx.contentResolver
    val action=args["action"]?.jsonPrimitive?.content.orEmpty()
    val path=args["path"]?.jsonPrimitive?.content.orEmpty()
    val term=args["query"]?.jsonPrimitive?.content.orEmpty()
    val rootId=DocumentsContract.getTreeDocumentId(tree)
    val projection=arrayOf(Document.COLUMN_DOCUMENT_ID,Document.COLUMN_DISPLAY_NAME,Document.COLUMN_MIME_TYPE,Document.COLUMN_SIZE)
    fun children(parent:String):Sequence<Entry> = sequence {
        val uri=DocumentsContract.buildChildDocumentsUriUsingTree(tree,parent)
        val rows=requireNotNull(resolver.query(uri,projection,null,null,null))
        rows.use { c ->
            while(c.moveToNext()){
                val name=c.getString(1) ?: continue
                if('/' in name || '\\' in name || name=="." || name=="..") continue
                yield(Entry(c.getString(0),name,c.getString(2)==Document.MIME_TYPE_DIR,if(c.isNull(3)) -1L else c.getLong(3)))
            }
        }
    }
    var target=Entry(rootId,"",true,0)
    for(part in relativeParts(path)){
        require(target.dir)
        target=children(target.id).filter { it.name==part }.singleOrNull() ?: error("路径不存在或名称重复")
    }
    if(action=="read"){
        require(!target.dir && target.size<=1048576){"请选择 1 MiB 以内的 UTF-8 文本文件"}
        val uri=DocumentsContract.buildDocumentUriUsingTree(tree,target.id)
        val start=args["offset"]?.jsonPrimitive?.intOrNull ?: 0
        require(start in 0..1048576)
        return requireNotNull(resolver.openInputStream(uri)).bufferedReader(Charsets.UTF_8).use { reader ->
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
            if(++scanned>5000 || items.size>=41) continue
            val relative=if(prefix.isEmpty())child.name else "$prefix/"+child.name
            if(action=="search" && child.dir)queue.add(child.id to relative)
            if(!child.name.contains(term,true) || matched++<offset) continue
            items.add(buildJsonObject { put("path",relative);put("directory",child.dir);put("bytes",child.size) })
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
        description="Read-only Android phone folder. list a directory, search recursively by filename query, or read UTF-8 text after approval. Paths relative to selected folder, omit path for root. Use nextOffset as offset for next page.",
        parameters={InputSchema.Obj(properties=buildJsonObject {
            put("action",buildJsonObject{put("type","string");put("enum",buildJsonArray{add("list");add("search");add("read")})})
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
