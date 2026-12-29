package local.strata

import android.app.*
import android.bluetooth.*
import android.content.Intent
import android.os.SystemClock
import kotlinx.coroutines.*
import java.util.UUID
import java.util.concurrent.Executors

class Link:Service(){
    override fun onBind(i:Intent?)=null
    private val scope=CoroutineScope(SupervisorJob()+Dispatchers.Main)
    @Volatile private var socket:BluetoothSocket?=null
    private var job:Job?=null
    override fun onStartCommand(i:Intent?,flags:Int,startId:Int):Int{
        val addr=i?.getStringExtra("address")
        if(addr==null){stopSelf();return START_NOT_STICKY}
        if(job?.isActive==true)return START_NOT_STICKY
        getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel("bt","蓝牙连接",NotificationManager.IMPORTANCE_LOW))
        val quit=PendingIntent.getService(this,0,Intent(this,Link::class.java),PendingIntent.FLAG_IMMUTABLE)
        startForeground(1,Notification.Builder(this,"bt").setContentTitle("Strata 蓝牙 · $addr")
            .setSmallIcon(android.R.drawable.stat_notify_sync).setOngoing(true)
            .addAction(android.R.drawable.ic_delete,"断开",quit).build())
        job=scope.launch{
            for(attempt in 0..3){
                if(attempt>0)delay(1000L shl attempt)
                Client.status="连接中 · 请在电脑确认"
                try{connect(addr)}catch(e:Exception){ensureActive()}
                finally{Client.lost()}
            }
            stopSelf()
        }
        return START_NOT_STICKY
    }
    @android.annotation.SuppressLint("MissingPermission")
    private suspend fun connect(addr:String)=coroutineScope {
        val dev=getSystemService(BluetoothManager::class.java).adapter.bondedDevices.first{it.address==addr}
        val s=dev.createRfcommSocketToServiceRecord(UUID.fromString(SERVICE_ID))
        socket=s
        var last=SystemClock.elapsedRealtime()
        val monitor=launch{
            while(isActive){
                delay(12000)
                if(SystemClock.elapsedRealtime()-last>48000){s.close();break}
                Client.send("ping")
            }
        }
        try{
            withContext(Dispatchers.IO){
                s.connect()
                val wire=Wire(s.inputStream,s.outputStream)
                wire.send("hello")
                val hello = wire.read()
                require(hello.op=="hello")
                withContext(Dispatchers.Main){ Client.peer=addr; Client.ready(wire,hello.args.optBoolean("phoneTools"),hello.args.optBoolean("chatImages")){s.close()} }
                while(isActive){
                    val frame=wire.read()
                    withContext(Dispatchers.Main){
                        last=SystemClock.elapsedRealtime()
                        Client.receive(frame)
                    }
                }
            }
        }finally{ monitor.cancel();s.close() }
    }
    override fun onDestroy(){scope.cancel();socket?.close();Client.lost();super.onDestroy()}
}
