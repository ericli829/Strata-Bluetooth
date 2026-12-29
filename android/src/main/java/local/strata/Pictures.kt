package local.strata

import android.graphics.*
import android.net.Uri
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts.OpenDocument
import androidx.compose.foundation.Image
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import kotlinx.coroutines.*
import org.json.JSONObject
import java.io.File

data class Segment(val text:String,val asset:String?=null)
fun segments(s:String,stream:Boolean):List<Segment>{
    val result=mutableListOf<Segment>()
    var start=0
    var i=0
    var code=""
    while(i<s.length){
        if(s[i]=='\u0060'){
            val end=s.indexOfFirstFrom(i)
            val tag=s.substring(i,end)
            if(code=="")code=tag else if(tag==code)code=""
            i=end;continue
        }
        if(code==""&&s.startsWith("![",i)){
            val end=s.indexOf(']',i+2)
            if(end<0||end+1==s.length){
                if(stream&&s.indexOf('\n',i)<0)return result+Segment(s.substring(start,i))
            }else if(s[end+1]=='('){
                val close=s.indexOf(')',end+2)
                if(close<0&&stream)return result+Segment(s.substring(start,i))
                if(close>=0){
                    if(start<i)result.add(Segment(s.substring(start,i)))
                    result.add(Segment(s.substring(i+2,end),s.substring(end+2,close)))
                    i=close+1;start=i;continue
                }
            }
        }
        i++
    }
    val end=if(stream&&code==""&&s.endsWith("!"))s.length-1 else s.length
    if(end>start)result.add(Segment(s.substring(start,end)))
    return result
}
private fun String.indexOfFirstFrom(from:Int):Int{
    var end=from
    while(end<length&&this[end]=='\u0060')end++
    return end
}

object Pictures{
    private val prefs get()=Client.app.getSharedPreferences("assets",0)
    private val folder get()=File(Client.app.filesDir,"pictures")
    var count by mutableIntStateOf(0)
    fun clear(){prefs.edit().clear().apply();folder.deleteRecursively();count=0}
    fun prompt():JSONObject?{
        val descriptions=prefs.all.entries.sortedBy{it.key}.joinToString("\n"){it.key+"："+it.value}
        if(descriptions.isBlank())return null
        return JSONObject().put("role","system").put("content",
            "以下是本次对话的手机插图编号和说明，未提供像素。需要配图时在正文使用 ![说明](asset:编号)，编号取下列完整 img_ 值。不要生成路径或外链。\n"+descriptions)
    }
    @Composable fun Picker(){
        var uri by remember{mutableStateOf<Uri?>(null)}
        var label by remember{mutableStateOf("")}
        val scope=rememberCoroutineScope()
        val select=rememberLauncherForActivityResult(OpenDocument()){uri=it}
        LaunchedEffect(Unit){count=prefs.all.size}
        TextButton(enabled=Client.chat==""&&count<12,onClick={select.launch(arrayOf("image/*"))}){Text("配图($count)")}
        if(uri!=null)AlertDialog(onDismissRequest={uri=null},title={Text("模型仅接收编号和说明")},text={
            OutlinedTextField(label,{label=it.take(200)},label={Text("图片说明")})
        },confirmButton={Button(enabled=label.isNotBlank(),onClick={
            val u=uri!!;uri=null
            val desc=label;label=""
            scope.launch{
                val key="img_"+id().replace("-","").take(16)
                val file=File(folder,key)
                try{
                    withContext(Dispatchers.IO){
                        folder.mkdirs()
                        requireNotNull(Client.app.contentResolver.openInputStream(u)).use{input->
                            file.outputStream().use{output->
                                val buf=ByteArray(32768)
                                var total=0
                                while(true){
                                    val n=input.read(buf);if(n<0)break
                                    total+=n;require(total<=20971520);output.write(buf,0,n)
                                }
                            }
                        }
                    }
                    prefs.edit().putString(key,desc).apply();count=prefs.all.size
                }catch(e:Exception){file.delete();Client.info="图片不可用或超过 20 MiB"}
            }
        }){Text("加入本次对话")}})
    }
    @Composable fun Body(text:String,stream:Boolean){
        val parts=remember(text,stream){segments(text,stream)}
        Column{
            for(p in parts){
                val k=p.asset?.removePrefix("asset:")
                if(k==null){SelectionContainer{Text(p.text)};continue}
                if(p.asset!="asset:"+k||!Regex("img_[0-9a-f]{16}").matches(k)||!prefs.contains(k)){
                    Text(p.text+"（无有效授权）");continue
                }
                var retry by remember(k){mutableIntStateOf(0)}
                val bmp by produceState<Bitmap?>(null,k,retry){
                    value=withContext(Dispatchers.IO){
                        runCatching{
                            ImageDecoder.decodeBitmap(ImageDecoder.createSource(File(folder,k))){decoder,info,_->
                                val max=maxOf(info.size.width,info.size.height)
                                decoder.setTargetSampleSize(maxOf(1,(max+1535)/1536))
                            }
                        }.getOrNull()
                    }
                }
                var zoom by remember{mutableStateOf(false)}
                if(bmp==null)TextButton(onClick={retry++}){Text("加载中或缓存失效 · 重试")}
                else{
                    Image(bmp!!.asImageBitmap(),p.text,Modifier.fillMaxWidth().heightIn(max=320.dp).clickable{zoom=true})
                    if(zoom)Dialog(onDismissRequest={zoom=false}){
                        var scale by remember{mutableFloatStateOf(1f)}
                        val state=rememberTransformableState{factor,_,_->scale=(scale*factor).coerceIn(1f,5f)}
                        Image(bmp!!.asImageBitmap(),p.text,Modifier.graphicsLayer(scaleX=scale,scaleY=scale).transformable(state).clickable{zoom=false})
                    }
                }
                Text("手机配图 · "+p.text)
            }
        }
    }
}
