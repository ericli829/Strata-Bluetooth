package local.strata

import android.os.SystemClock
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier

internal enum class PythonMode(val label:String){
    ONCE("仅本次"), TASK("本轮任务"), TIMED("30 分钟"), ALWAYS("始终允许"), BLOCK("禁止")
}

internal class PythonLeases {
    private val tasks=mutableMapOf<Pair<String,String>,Long>()
    private val timed=mutableMapOf<String,Long>()
    @Synchronized fun grant(peer:String,task:String,mode:PythonMode,now:Long){
        if(mode==PythonMode.TASK && task.isNotBlank())tasks[peer to task]=now+30*60_000L
        if(mode==PythonMode.TIMED)timed[peer]=now+30*60_000L
    }
    @Synchronized fun allowed(peer:String,task:String,mode:PythonMode,now:Long):Boolean =
        peer.isNotEmpty() && when(mode){
            PythonMode.BLOCK,PythonMode.ONCE -> false
            PythonMode.ALWAYS -> true
            PythonMode.TIMED -> now<(timed[peer]?:0)
            PythonMode.TASK -> now<(tasks[peer to task]?:0)
        }
    @Synchronized fun remaining(peer:String,task:String,mode:PythonMode,now:Long):Long {
        if(!allowed(peer,task,mode,now))return 0
        val end=when(mode){
            PythonMode.TASK -> tasks[peer to task]?:0L
            PythonMode.TIMED -> timed[peer]?:0L
            PythonMode.ALWAYS -> now+1800000L
            else -> 0L
        }
        return (end-now).coerceIn(0L,1800000L)
    }
    @Synchronized fun finish(task:String){tasks.keys.removeAll{it.second==task}}
    @Synchronized fun revoke(peer:String){timed.remove(peer);tasks.keys.removeAll{it.first==peer}}
}

internal object PythonPolicy {
    private val leases=PythonLeases()
    private val choices=mutableMapOf<String,Pair<String,PythonMode>>()
    val busy=kotlinx.coroutines.flow.MutableStateFlow(false)
    private val running=mutableSetOf<String>()
    var revision by mutableIntStateOf(0)
        private set
    private fun prefs()=Client.app.getSharedPreferences("attachment-approvals",0)
    fun mode():PythonMode=runCatching{
        PythonMode.valueOf(prefs().getString("python:"+Client.peer,null)?:"TASK")
    }.getOrDefault(PythonMode.TASK)
    fun offline()=prefs().getBoolean("desktop:"+Client.peer,false)
    fun setOffline(enable:Boolean){
        prefs().edit().putBoolean("desktop:"+Client.peer,enable).apply()
        if(!enable)Client.revokePython()
        revision++
    }
    fun lease(task:String):Long=if(!Client.desktopAgent || !offline())0L
        else leases.remaining(Client.peer,task,mode(),SystemClock.elapsedRealtime())
    fun allowed(task:String)=leases.allowed(Client.peer,task,mode(),SystemClock.elapsedRealtime())
    @Synchronized fun choose(proposal:String,choice:PythonMode){
        if(Client.connected && choice!=PythonMode.BLOCK && mode()!=PythonMode.BLOCK)
            choices[proposal]=Client.peer to choice
    }
    @Synchronized fun begin(proposal:String,task:String):PythonMode? {
        val selected=choices.remove(proposal)?.takeIf{it.first==Client.peer}?.second
        check(mode()!=PythonMode.BLOCK && (selected!=null || allowed(task))){"授权失效或已撤销，请重新确认"}
        running.add(proposal)
        busy.value=true
        return selected
    }
    @Synchronized fun accepted(proposal:String,task:String,peer:String,choice:PythonMode?){
        if(proposal !in running || peer!=Client.peer || choice==null || choice==PythonMode.ONCE)return
        prefs().edit().putString("python:"+peer,choice.name).apply()
        leases.grant(peer,task,choice,SystemClock.elapsedRealtime())
        revision++
    }
    @Synchronized fun disconnected(){choices.clear();running.clear();busy.value=false}
    @Synchronized fun end(proposal:String){running.remove(proposal);busy.value=running.isNotEmpty()}
    fun finish(task:String)=leases.finish(task)
    @Synchronized fun reset(choice:PythonMode){
        val peer=Client.peer
        if(peer.isEmpty())return
        disconnected()
        leases.revoke(peer)
        prefs().edit().putString("python:"+peer,choice.name).apply()
        if(Client.desktopAgent && offline())Client.revokePython()
        Attachments.stopPython()
        revision++
    }
}

@Composable
internal fun PythonSettings(){
    val mode=remember(PythonPolicy.revision,Client.peer){PythonPolicy.mode()}
    Text("系统 Python · 当前电脑",style=MaterialTheme.typography.titleSmall)
    Text("本轮和限时模式首次运行需确认。始终允许请在审核代码时选择。系统 Python 可联网、启动程序及改写工作区外文件，使用你的 Windows 账户权限。文件工具的写入审批不限制它。连续授权允许执行不同代码。")
    Row(Modifier.horizontalScroll(rememberScrollState())){
        PythonMode.entries.filter{it!=PythonMode.ALWAYS || mode==it}.forEach { m ->
            FilterChip(selected=mode==m,onClick={if(m!=PythonMode.ALWAYS)PythonPolicy.reset(m)},
                label={Text(if(m==PythonMode.ONCE)"逐次确认" else m.label)})
        }
    }
    if(Client.desktopAgent){
        Text("断线后允许电脑继续执行已授权的 Python。仅限本次请求，最长 30 分钟；离线时无法立即撤销。")
        Switch(checked=remember(PythonPolicy.revision,Client.peer){PythonPolicy.offline()},onCheckedChange={PythonPolicy.setOffline(it)})
    }
    TextButton(onClick={PythonPolicy.reset(PythonMode.ONCE)}){Text("停止 Python 并撤销授权")}
}
