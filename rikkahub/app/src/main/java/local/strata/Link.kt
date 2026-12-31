package local.strata

import android.app.*
import android.bluetooth.*
import android.content.Intent
import android.os.SystemClock
import android.os.PowerManager
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import java.util.UUID
import java.util.concurrent.Executors

class Link:Service(){
    override fun onBind(i:Intent?)=null
    private val scope=CoroutineScope(SupervisorJob()+Dispatchers.Main)
    @Volatile private var socket:BluetoothSocket?=null
    private var job:Job?=null
    override fun onStartCommand(i:Intent?,flags:Int,startId:Int):Int{
        val addr=if(i==null)getSharedPreferences("strata-peers",0).getString("default",null) else i.getStringExtra("address")
        if(addr==null){stopSelf();return START_NOT_STICKY}
        if(job?.isActive==true)return START_STICKY
        getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel("bt","蓝牙连接",NotificationManager.IMPORTANCE_LOW))
        val quit=PendingIntent.getService(this,0,Intent(this,Link::class.java),PendingIntent.FLAG_IMMUTABLE)
        startForeground(1,Notification.Builder(this,"bt").setContentTitle("Strata 蓝牙 · $addr")
            .setSmallIcon(android.R.drawable.stat_notify_sync).setOngoing(true)
            .addAction(android.R.drawable.ic_delete,"断开",quit).build())
        job=scope.launch{
            var failures=0
            var paired=false
            while(isActive && failures < (if(paired)24 else 4)){
                Client.linkState=if(failures==0) LinkState.CONNECTING else LinkState.RECONNECTING
                if(failures>0)delay(minOf(30000L,1000L shl failures.coerceAtMost(5)))
                try{connect(addr){paired=true;failures=0}}catch(e:Exception){ensureActive()}
                finally{
                    failures++
                    if(isActive)Client.lost(reconnecting=paired && failures<24)
                }
            }
            stopSelf()
        }
        return START_STICKY
    }
    @android.annotation.SuppressLint("MissingPermission")
    private suspend fun connect(addr:String,onReady:()->Unit)=coroutineScope {
        val dev=getSystemService(BluetoothManager::class.java).adapter.bondedDevices.first{it.address==addr}
        val s=dev.createRfcommSocketToServiceRecord(UUID.fromString(SERVICE_ID))
        socket=s
        var last=SystemClock.elapsedRealtime()
        val wake=getSystemService(PowerManager::class.java).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK,"Strata:reply")
        wake.setReferenceCounted(false)
        val awake=launch {
            combine(Client.generating,PythonPolicy.busy){stream,python->stream || python}.distinctUntilChanged().collectLatest { active ->
                if(active){
                    while(isActive){wake.acquire(30000L);delay(20000L)}
                } else { delay(5000);if(wake.isHeld)wake.release() }
            }
        }
        val monitor=launch{
            var missed=0
            while(isActive){
                delay(12000)
                // After deep sleep give the peer a fresh ping before declaring a failure.
                missed=if(SystemClock.elapsedRealtime()-last>24000)missed+1 else 0
                if(missed>=4){s.close();break}
                Client.send("ping")
            }
        }
        try{
            withContext(Dispatchers.IO){
                s.connect()
                val wire=Wire(s.inputStream,s.outputStream)
                wire.send("hello",args=org.json.JSONObject().put("resume",true))
                val hello = wire.read()
                require(hello.op=="hello")
                withContext(Dispatchers.Main){
                    Client.peer=addr
                    val caps=hello.args
                    Client.ready(wire,supportsTools=caps.optBoolean("phoneTools"),images=caps.optBoolean("chatImages"),
                        resume=caps.optBoolean("resume"),stopAck=caps.optBoolean("stopAck"),
                        activeTurn=caps.optString("activeTurn"),replay=caps.optJSONObject("replay"),transport="蓝牙"){s.close()}
                    onReady()
                }
                while(isActive){
                    val frame=wire.read()
                    withContext(Dispatchers.Main){
                        last=SystemClock.elapsedRealtime()
                        Client.receive(frame)
                    }
                }
            }
        }finally{ monitor.cancel();awake.cancel();if(wake.isHeld)wake.release();s.close() }
    }
    override fun onDestroy(){scope.cancel();socket?.close();Client.lost();super.onDestroy()}
}
