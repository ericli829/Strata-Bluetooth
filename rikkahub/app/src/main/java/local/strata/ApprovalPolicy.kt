package local.strata

import android.content.Context
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp

internal enum class Approval(val label:String) { MANUAL("手动"), SMART("智能"), AUTO("自动") }

internal fun askBefore(mode:Approval, tool:String, action:String?):Boolean = tool=="pc_system_python" || tool=="pc_request_write" || tool=="ask_user" || when(mode) {
    Approval.MANUAL -> true
    Approval.AUTO -> false
    Approval.SMART -> when(tool) {
        "phone_files" -> action !in setOf("list","search")
        "get_time_info","chart_display","pc_files" -> false
        else -> true
    }
}

internal fun autoImage(mode:Approval, image:Boolean, bytes:Long):Boolean =
    image && bytes in 1L..when(mode) {
        Approval.MANUAL -> 0L
        Approval.SMART -> 2L*1024*1024
        Approval.AUTO -> 16L*1024*1024
    }

internal object Policy {
    var revision by mutableIntStateOf(0)
    private fun store(c:Context)=c.getSharedPreferences("attachment-approvals",Context.MODE_PRIVATE)
    private fun key(name:String)=if(name=="transfer" || name=="phone_image") name+":"+Client.peer else name
    fun mode(c:Context,name:String):Approval {
        val prefs=store(c)
        val fallback=if(name=="transfer" || name=="phone_image") "MANUAL" else prefs.getString("default","SMART")
        return Approval.valueOf(prefs.getString(key(name),fallback) ?: "SMART")
    }
    fun set(c:Context,name:String,mode:Approval?) {
        store(c).edit().putString(key(name),mode?.name).apply()
        if(name in setOf("default","pc_files") && this.mode(c,"pc_files")==Approval.MANUAL)Client.revokeFiles()
        revision++
    }
    fun custom(c:Context,name:String)=store(c).contains(key(name))
}

@Composable
internal fun ApprovalButton(){
    var open by remember { mutableStateOf(false) }
    val ctx=LocalContext.current
    val revision=Policy.revision
    TextButton(onClick={open=true}) { Text("审批 · "+remember(revision){Policy.mode(ctx,"default").label}) }
    if(!open)return
    AlertDialog(onDismissRequest={open=false},title={ Text("工具与传输审批") },text={
        Column(Modifier.verticalScroll(rememberScrollState()),verticalArrangement=Arrangement.spacedBy(8.dp)){
            Text("手动逐次确认。智能放行时间、绘图及文件元数据，读取手机文本并发往电脑仍需确认。自动允许已启用工具，包括剪贴板、日历和脚本，系统权限仍有效。电脑 MCP 默认开启，按电脑保存。工作区外新建文本始终需要手动批准，仅限本次文件。")
            val names=linkedMapOf("default" to "默认模式","phone_files" to "手机文件检索","phone_read" to "手机文本 → 电脑",
                "pc_files" to "电脑文件检索","get_time_info" to "时间","chart_display" to "图表",
                "eval_javascript" to "脚本","clipboard_tool" to "剪贴板","calendar_query" to "读取日历","calendar_create" to "写入日历",
                "get_screen_time" to "使用时间","text_to_speech" to "朗读")
            if(Client.connected && Client.peer.isNotBlank()){
                PythonSettings()
                names["phone_image"]="手机看图 → 发往当前电脑"
                names["transfer"]="电脑图片 → 手机"
            }
            for((name,label) in names){
                val selected=remember(revision,Client.peer,name){Policy.mode(ctx,name)}
                val canReset=name!="default" && name!="transfer" && name!="phone_image"
                val inherited=canReset && !Policy.custom(ctx,name)
                if(name=="phone_image")Text("仅自动模式允许模型免确认查看授权存储内的图片，压缩后通过蓝牙送往电脑。")
                if(name=="transfer")Text("仅此电脑。智能自动加载 2 MiB 以内图片，自动上限 16 MiB。视频、文档和其他文件始终点按获取。")
                Text(label,style=MaterialTheme.typography.titleSmall)
                Row(Modifier.horizontalScroll(rememberScrollState()),horizontalArrangement=Arrangement.spacedBy(4.dp)){
                    if(canReset) FilterChip(inherited,{Policy.set(ctx,name,null)},{Text("跟随")})
                    Approval.entries.forEach { m ->
                        FilterChip(!inherited && selected==m,{Policy.set(ctx,name,m)},{Text(m.label)})
                    }
                }
            }
            TextButton(onClick={Attachments.forget(ctx)}){Text("清除工具附件引用及接收缓存")}
        }
    },confirmButton={TextButton(onClick={open=false}){Text("完成")}})
}
