package local.strata

import android.net.Uri
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.text.AnnotatedString
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts.CreateDocument
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import kotlinx.coroutines.*
import org.json.*
import java.io.OutputStream
import java.security.MessageDigest

object Downloads {
    var show by mutableStateOf(false)
    var items by mutableStateOf(listOf<JSONObject>())
    var selected by mutableStateOf<JSONObject?>(null)
    var ticket by mutableStateOf<JSONObject?>(null)
    var uri by mutableStateOf<Uri?>(null)
    private var directoryPath by mutableStateOf("")
    var dir by mutableStateOf("")
    var q by mutableStateOf("")
    var sort by mutableStateOf("name")
    var next by mutableIntStateOf(-1)
    var active by mutableStateOf("")
    var offset by mutableLongStateOf(0)
    private var page=""
    private var prepare=""
    private var out:OutputStream?=null
    private var size=0L
    private val digest=MessageDigest.getInstance("SHA-256")
    fun list(d:String="",start:Int=0){
        if(dir!=d){q="";directoryPath=""}
        dir=d;page=id();next=-1
        if(start==0)items=emptyList()
        if(d=="")Client.send("files.roots",page)
        else Client.send("files.list",page,JSONObject().put("dir",d).put("q",q).put("offset",start).put("sort",sort))
    }
    fun finish(ok:Boolean=false){
        runCatching{out?.close()}
        out=null
        if(!ok)uri?.let{u->runCatching{Client.app.contentResolver.delete(u,null,null)}}
        active="";uri=null;ticket=null;selected=null;prepare=""
    }
    fun clear(){finish();items=emptyList();show=false;directoryPath="";dir="";page="";q=""}
    suspend fun receive(f:Frame){
        val a=f.args
        if(f.request==page&&a.has("items")){
            directoryPath=if(dir.isEmpty()) "" else a.optString("directoryPath")
            val arr=a.getJSONArray("items")
            items=items+List(arr.length()){arr.getJSONObject(it)}
            next=a.optInt("next",-1)
            if(a.optInt("skipped")>0)Client.info="已跳过不可访问项 "+a.optInt("skipped")
        }
        if(f.request==prepare&&a.has("ticket"))ticket=a
        if(f.request!=active)return
        try{
            when(f.op){
                "file.chunk"->{
                    require(a.getLong("offset")==offset&&offset+f.data.size<=size)
                    withContext(Dispatchers.IO){requireNotNull(out).write(f.data);digest.update(f.data)}
                    offset+=f.data.size
                    Client.send("ack",active,JSONObject().put("offset",offset))
                }
                "done"->{
                    require(size==offset&&offset==a.getLong("size")&&
                        digest.digest().joinToString(""){"%02X".format(it)}==a.getString("sha256"))
                    requireNotNull(out).close()
                    finish(true);Client.info="下载完成，SHA-256 已核对"
                }
                "error"->finish()
            }
        }catch(e:Exception){
            Client.send("cancel",active);finish();Client.info="写入或校验失败，请检查空间与残留文件"
        }
    }
    fun reject(){
        ticket?.let{Client.send("file.reject",args=it)}
        finish()
    }
    @Composable fun Panel(){
        val save=rememberLauncherForActivityResult(CreateDocument("application/octet-stream")){
            if(it==null||ticket==null)reject() else uri=it
        }
        AlertDialog(onDismissRequest={if(active==""){reject();show=false}},
            title={Text("电脑文件")},text={
                Column{
                    Text(Client.info)
                    if(active!=""){
                        Text("已接收 $offset / $size B")
                        TextButton(onClick={Client.send("cancel",active);finish()}){Text("取消下载")}
                    }else if(selected!=null){
                        val s=selected!!
                        Text("电脑 · "+s.getString("name")+" · "+s.getLong("size")+" B\n"+s.getString("modified"))
                        if(ticket==null)Button(onClick={
                            prepare=id();Client.send("file.prepare",prepare,JSONObject().put("id",s.getString("id")))
                        },enabled=prepare==""){Text("下载到手机")}
                        else if(uri==null)Button(onClick={save.launch(s.getString("name"))}){Text("选择新文件位置")}
                        else {
                            Text("保存至 $uri")
                            Button(onClick={
                                try{
                                    val t=ticket!!
                                    require(t.getString("name")==s.getString("name")&&t.getLong("size")==s.getLong("size"))
                                    out=requireNotNull(Client.app.contentResolver.openOutputStream(uri!!,"w"))
                                    size=t.getLong("size");offset=0;digest.reset()
                                    active=id();Client.send("file.confirm",active,t)
                                }catch(e:Exception){reject();Client.info="无法保存"}
                            }){Text("确认本次下载")}
                        }
                        TextButton(onClick={reject()}){Text("返回")}
                    }else{
                        if(dir!=""){
                            if(directoryPath.isNotEmpty()){
                                val clipboard=LocalClipboardManager.current
                                Row(verticalAlignment=androidx.compose.ui.Alignment.CenterVertically){
                                    SelectionContainer(Modifier.weight(1f)){
                                        Text(directoryPath,style=MaterialTheme.typography.bodySmall)
                                    }
                                    TextButton(onClick={clipboard.setText(AnnotatedString(directoryPath))}){Text("复制路径")}
                                }
                            }
                            OutlinedTextField(q,{q=it},label={Text("文件名或扩展名")})
                            Row{listOf("name" to "名称","date" to "日期","size" to "大小","ext" to "类型").forEach{(k,v)->
                                TextButton(modifier=Modifier.weight(1f),onClick={sort=k;list(dir)}){Text(v)}
                            }}
                            TextButton(onClick={list()}){Text("返回共享目录")}
                        }
                        LazyColumn(Modifier.weight(1f,false)){
                            items(Downloads.items){s->
                                val folder=s.getString("kind")=="dir"
                                TextButton(onClick={if(folder)list(s.getString("id")) else selected=s}){
                                    Text((if(folder)"目录 · " else "")+s.getString("name")+
                                        (if(folder)"" else " · "+s.getLong("size")+" B\n"+s.getString("modified")))
                                }
                            }
                            if(next>=0)item{TextButton(onClick={list(dir,next)}){Text("下一页")}}
                        }
                    }
                }
            },confirmButton={TextButton(onClick={if(active=="")reject();show=false}){Text("关闭")}})
    }
}
