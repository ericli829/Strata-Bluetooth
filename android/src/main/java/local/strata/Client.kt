package local.strata

import android.content.Context
import androidx.compose.runtime.*
import org.json.*
import java.util.concurrent.Executors

object Client {
    lateinit var app:Context
    var status by mutableStateOf("未连接")
    var info by mutableStateOf("")
    var models by mutableStateOf(listOf<String>())
    var model by mutableStateOf("")
    var chat by mutableStateOf("")
    var messages by mutableStateOf(listOf<Pair<String,String>>())
    private var wire:Wire?=null
    private var close:()->Unit={}
    private val writer=Executors.newSingleThreadExecutor()
    private fun submit(block:(Wire)->Unit){
        val w=wire?:return
        val stop=close
        writer.execute {try{block(w)}catch(e:Exception){stop()}}
    }
    fun send(op:String,r:String=id(),args:JSONObject=JSONObject())=submit{it.send(op,r,args)}
    fun ready(w:Wire,stop:()->Unit){
        wire=w;close=stop;status="蓝牙已连接";info="查询模型中";send("models.list")
    }
    fun lost(){
        Downloads.clear();wire=null;models=emptyList();model="";status="蓝牙断开"
        if(chat!="")info="连接中断，已保留部分回复"
        chat="";save()
    }
    fun save(){
        if(::app.isInitialized)app.getSharedPreferences("history",0).edit().putString("messages",history().toString()).apply()
    }
    fun load(ctx:Context){
        if(::app.isInitialized)return
        app=ctx.applicationContext
        val a=JSONArray(app.getSharedPreferences("history",0).getString("messages","[]"))
        messages=List(a.length()){a.getJSONObject(it).run{getString("role") to getString("content")}}
    }
    private fun history()=JSONArray().apply{
        messages.forEach{(role,text)->put(JSONObject().put("role",role).put("content",text))}
    }
    fun ask(text:String,retry:Boolean=false){
        if(model==""||chat!=""||text.isBlank())return
        val before=messages
        messages=(if(retry)messages.dropLast(2) else messages)+("user" to text)
        val a=JSONArray()
        Pictures.prompt()?.let{a.put(it)}
        val h=history()
        for(i in 0 until h.length())a.put(h.get(i))
        val data=JSONObject().put("messages",a).put("model",model).toString().toByteArray()
        if(data.size>4194304){messages=before;info="历史超过 4 MiB";return}
        messages=messages+("assistant" to "")
        save()
        val r=id();chat=r;info="生成中"
        submit{w->
            var seq=0
            for(i in data.indices step 32768)w.send("chat.part",r,JSONObject(),data.copyOfRange(i,minOf(data.size,i+32768)),seq++)
            w.send("chat.commit",r,JSONObject().put("length",data.size),seq=seq)
        }
    }
    suspend fun receive(f:Frame){
        if(f.op=="error")info=when(f.args.optString("code")){
            "AUTH_FAILED"->"请在电脑托盘设置正确的 API 密钥"
            "UPSTREAM_UNAVAILABLE"->"请检查 Strata 模型与端口，再刷新"
            "CANCELLED"->"已停止接收"
            else->"请求失败 "+f.args.optString("code")
        }
        if(f.args.has("models")){
            val a=f.args.getJSONArray("models")
            models=List(a.length()){a.getString(it)}
            model=models.firstOrNull().orEmpty();info=""
        }
        Downloads.receive(f)
        if(f.request==chat){
            if(f.op=="chat.delta")messages=messages.dropLast(1)+("assistant" to messages.last().second.plus(f.data.decodeToString()))
            if(f.op=="done"||f.op=="error"){chat="";save();if(f.op=="done")info=""}
        }
    }
}


