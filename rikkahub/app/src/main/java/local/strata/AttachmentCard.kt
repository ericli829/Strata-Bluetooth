package local.strata

import android.content.Intent
import android.net.Uri
import android.widget.MediaController
import android.widget.VideoView
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.content.FileProvider
import kotlinx.coroutines.*
import me.rerere.rikkahub.ui.components.richtext.ZoomableAsyncImage
import java.io.File

@Composable
internal fun AttachmentCard(ref:String){
    val ctx=LocalContext.current
    val entry=remember(ref,Attachments.revision){Attachments.find(ctx,ref)}
    if(entry==null){
        Text("附件引用无效或已清除，请让模型重新检索",color=MaterialTheme.colorScheme.error)
        return
    }
    key(ref,Attachments.revision){
        val progress=Attachments.progress[ref]
        val file=Attachments.received[ref]
        var local by remember { mutableStateOf<Uri?>(null) }
        var retry by remember { mutableIntStateOf(0) }
        var localError by remember { mutableStateOf<String?>(null) }
        val error=Attachments.errors[ref] ?: localError
        val connected=Client.connected && Client.peer==entry.peer && Client.roots!=null
        val transfer=remember(Policy.revision,Client.peer){Policy.mode(ctx,"transfer")}
        LaunchedEffect(retry,connected,transfer,Policy.revision){
            localError=null
            if(!entry.pc){
                try { local=withContext(Dispatchers.IO){entry.localUri(ctx)} }
                catch(e:Exception){ensureActive();localError=if(e is IllegalStateException)e.message else "读取失败，请检查目录权限"}
            } else {
                if(file!=null && !file.isFile)Attachments.received.remove(ref)
                val cached=entry.cached(ctx)
                if(cached.isFile && cached.length()==entry.size)Attachments.received[ref]=cached
                else if(connected && error==null && canAutoReceive(ctx,entry)) Attachments.fetch(entry,true)
            }
        }
        val source=if(entry.pc)file?.takeIf { it.isFile && it.length()==entry.size }?.let{ Uri.fromFile(it) } else local
        val status=when {
            source!=null -> if(entry.pc)"已接收 · 校验通过" else "手机本地可用"
            progress!=null && progress<0 -> "排队或核验文件中"
            progress!=null -> "接收中 · "+progress/1024+" KiB"
            error!=null -> error
            !entry.pc -> "正在核验本地权限"
            !Client.connected -> "仅元数据 · 请连接原电脑"
            !connected -> "仅元数据 · 请检查连接的电脑或更新 Bridge"
            entry.data.has("sha256") && transfer==Approval.MANUAL -> "仅元数据 · 点按接收，自动加载请设置「电脑图片 → 手机」"
            else -> "仅元数据 · 等待授权"
        }
        OutlinedCard(Modifier.fillMaxWidth()){
            Column(Modifier.padding(12.dp),verticalArrangement=Arrangement.spacedBy(6.dp)){
                Text(entry.name,style=MaterialTheme.typography.titleSmall)
                Text((if(entry.pc)"电脑" else "手机")+" · "+entry.mime+
                    (if(entry.size>=0)" · "+entry.size+" B" else ""),style=MaterialTheme.typography.bodySmall)
                Text(status,color=if(error!=null)MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary)
                when {
                    source!=null -> AvailableFile(source,entry.name,entry.mime)
                    progress!=null -> {
                        LinearProgressIndicator(progress={progress.coerceAtLeast(0).toFloat()/entry.size.coerceAtLeast(1)},modifier=Modifier.fillMaxWidth())
                        TextButton(onClick={Attachments.cancel(ref)}){Text("取消传输")}
                    }
                    entry.pc -> OutlinedButton(enabled=connected,onClick={Attachments.fetch(entry)}){
                        Text(if(error!=null)"重试" else "允许接收此文件")
                    }
                    error!=null -> TextButton(onClick={retry++}){Text("重试")}
                }
            }
        }
    }
}

@Composable
internal fun AvailableFile(source:Uri,name:String,mime:String){
    val ctx=LocalContext.current
    val scope=rememberCoroutineScope()
    var play by remember(source){ mutableStateOf(false) }
    var note by remember(source){ mutableStateOf("") }
    var saving by remember(source){ mutableStateOf(false) }
    val save=rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument(mime)){ target ->
        if(target!=null && target!=source)scope.launch {
            saving=true
            try {
                withContext(Dispatchers.IO){
                    requireNotNull(ctx.contentResolver.openInputStream(source)).use { input ->
                        requireNotNull(ctx.contentResolver.openOutputStream(target,"wt")).use { out ->
                            val buf=ByteArray(65536)
                            while(true){
                                ensureActive()
                                val n=input.read(buf)
                                if(n<0)break
                                out.write(buf,0,n)
                            }
                        }
                    }
                }
                note="已保存"
            }catch(e:Exception){note="保存失败，请检查权限和空间"}
            finally{saving=false}
        }
    }
    if(mime.startsWith("image/"))ZoomableAsyncImage(source.toString(),name,Modifier.fillMaxWidth().heightIn(min=96.dp,max=400.dp))
    if(play)AndroidView(factory={ context ->
        VideoView(context).apply {
            setMediaController(MediaController(context).also{it.setAnchorView(this)})
            setOnErrorListener{_,_,_-> note="无法播放，可保存后用其他播放器打开";play=false;true }
            setVideoURI(source)
            start()
        }
    },modifier=Modifier.fillMaxWidth().height(220.dp),onRelease={it.stopPlayback()},update={})
    Row(horizontalArrangement=Arrangement.spacedBy(6.dp)){
        if(mime.startsWith("video/")) TextButton(onClick={play=!play}){Text(if(play)"停止" else "播放")}
        TextButton(onClick={
            try{
                val uri=if(source.scheme=="file") FileProvider.getUriForFile(ctx,ctx.packageName+".fileprovider",File(requireNotNull(source.path))) else source
                ctx.startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(uri,mime).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
            }catch(_:Exception){note="没有可用的打开方式或授权已失效"}
        }){Text("打开")}
        TextButton(enabled=!saving,onClick={save.launch(name)}){Text(if(saving)"保存中" else "另存为")}
    }
    if(note.isNotEmpty())Text(note,style=MaterialTheme.typography.bodySmall)
}
