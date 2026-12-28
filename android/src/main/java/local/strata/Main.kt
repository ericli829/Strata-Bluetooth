package local.strata

import android.bluetooth.BluetoothManager
import android.content.Intent
import android.os.*
import androidx.activity.ComponentActivity
import androidx.activity.compose.*
import androidx.activity.result.contract.ActivityResultContracts.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.*
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

class Main:ComponentActivity(){
    override fun onCreate(state:Bundle?){
        super.onCreate(state)
        Client.load(this)
        setContent{MaterialTheme{Surface(Modifier.fillMaxSize()){Screen()}}}
    }
    @android.annotation.SuppressLint("MissingPermission")
    @Composable fun Screen()=with(Client){
        var devices by remember{mutableStateOf(listOf<Pair<String,String>>())}
        fun paired(){
            val a=getSystemService(BluetoothManager::class.java).adapter
            if(a==null||!a.isEnabled){info="请开启蓝牙或使用支持经典蓝牙的手机";return}
            devices=a.bondedDevices.map{it.name.orEmpty() to it.address}
            if(devices.isEmpty())info="请先在系统设置中配对电脑"
        }
        val perm=rememberLauncherForActivityResult(RequestMultiplePermissions()){
            if(it["android.permission.BLUETOOTH_CONNECT"]==true)paired() else info="需允许附近设备权限"
        }
        if(Downloads.show)Downloads.Panel()
        var input by remember{mutableStateOf("")}
        Column(Modifier.safeDrawingPadding().imePadding().padding(12.dp)){
            Text(status,style=MaterialTheme.typography.titleLarge)
            Row{
                TextButton(onClick={
                    if(Build.VERSION.SDK_INT>=31)perm.launch(if(Build.VERSION.SDK_INT>=33)
                        arrayOf("android.permission.BLUETOOTH_CONNECT","android.permission.POST_NOTIFICATIONS")
                        else arrayOf("android.permission.BLUETOOTH_CONNECT")) else paired()
                }){Text("已配对电脑")}
                TextButton(onClick={stopService(Intent(this@Main,Link::class.java))}){Text("断开")}
                TextButton(onClick={send("models.list")}){Text("刷新模型")}
            }
            devices.forEach{(name,address)->TextButton(onClick={
                devices=emptyList()
                startForegroundService(Intent(this@Main,Link::class.java).putExtra("address",address))
            }){Text("$name · $address")}}
            Text(model.ifBlank{"模型未连接"}+"  "+info)
            val scroll=rememberLazyListState()
            LaunchedEffect(messages.size){if(messages.isNotEmpty())scroll.scrollToItem(messages.lastIndex)}
            LazyColumn(Modifier.weight(1f),state=scroll){
                itemsIndexed(messages){index,m->
                    Text(if(m.first=="user")"我" else "Strata",color=MaterialTheme.colorScheme.primary)
                    if(m.first=="assistant")Pictures.Body(m.second,chat!=""&&index==messages.lastIndex)
                    else SelectionContainer{Text(m.second,Modifier.padding(vertical=8.dp))}
                }
            }
            Row{
                Pictures.Picker()
                TextButton(onClick={Downloads.show=true;if(Downloads.active=="")Downloads.list()}){Text("电脑文件")}
                TextButton(enabled=chat=="",onClick={messages=emptyList();Pictures.clear();save()}){Text("清空")}
                TextButton(enabled=chat==""&&messages.size>=2,onClick={ask(messages[messages.size-2].second,true)}){Text("重试")}
            }
            Row{
                OutlinedTextField(input,{input=it},Modifier.weight(1f),placeholder={Text("输入消息")},maxLines=4)
                if(chat!="")Button(onClick={send("cancel",chat)}){Text("停止")}
                else Button(enabled=model!=""&&input.isNotBlank(),onClick={ask(input);input=""}){Text("发送")}
            }
        }
    }
}


