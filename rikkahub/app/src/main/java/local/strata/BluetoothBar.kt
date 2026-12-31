package local.strata

import android.bluetooth.BluetoothManager
import android.content.Intent
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts.RequestMultiplePermissions
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp

@android.annotation.SuppressLint("MissingPermission")
@Composable
fun BluetoothBar(hasImages: Boolean) {
    val ctx = LocalContext.current
    var open by remember { mutableStateOf(false) }
    var devices by remember { mutableStateOf(listOf<Pair<String,String>>()) }
    val service = Intent(ctx,Link::class.java)
    val prefs = remember(ctx) { ctx.getSharedPreferences("strata-peers",0) }
    var forceList by remember { mutableStateOf(false) }
    fun choose() {
        val adapter = ctx.getSystemService(BluetoothManager::class.java)?.adapter
        if (adapter == null || !adapter.isEnabled) {
            Client.info = "请开启经典蓝牙"
            return
        }
        devices = adapter.bondedDevices.map { (it.name ?: "电脑") to it.address }
        val saved=prefs.getString("default",null)
        if (!forceList && saved!=null && devices.any { it.second==saved }) {
            ctx.startForegroundService(service.putExtra("address",saved))
        } else open = true
    }
    val permission = rememberLauncherForActivityResult(RequestMultiplePermissions()) {
        if (it["android.permission.BLUETOOTH_CONNECT"] == true) choose()
        else Client.info = "需要附近设备权限"
    }
    fun connect(list:Boolean) {
        forceList=list
        if (Build.VERSION.SDK_INT >= 31) {
            val permissions = mutableListOf("android.permission.BLUETOOTH_CONNECT")
            if (Build.VERSION.SDK_INT >= 33) permissions.add("android.permission.POST_NOTIFICATIONS")
            permission.launch(permissions.toTypedArray())
        } else choose()
    }
    if (open) {
        AlertDialog(
            onDismissRequest = { open = false },
            title = { Text("已配对的电脑") },
            text = {
                Column(Modifier.verticalScroll(rememberScrollState())) {
                    Text("成功连接后设为默认电脑。电脑 MCP 默认开启，可按电脑关闭。")
                    if (devices.isEmpty()) Text("先在系统蓝牙设置中配对电脑")
                    for ((name, address) in devices) {
                        FilledTonalButton(
                            modifier = Modifier.fillMaxWidth(),
                            onClick = {
                                open = false
                                ctx.startForegroundService(service.putExtra("address", address))
                            },
                        ) { Text("$name · $address") }
                    }
                }
            },
            confirmButton = { TextButton(onClick = { open = false }) { Text("关闭") } },
        )
    }
    if (Downloads.show) Downloads.Panel()
    Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
        FilledTonalButton(onClick = {
            if (Client.connected || Client.status.startsWith("连接中")) ctx.stopService(service)
            else connect(false)
        }) { Text(if (Client.connected) "断开蓝牙" else Client.status) }
        if(!Client.connected && !Client.status.startsWith("连接中"))
            TextButton(onClick={connect(true)}) { Text("选择电脑") }
        PhoneFilesButton()
        ApprovalButton()
        if (Client.connected) {
            if (Client.toolsSupported) {
                FilterChip(selected = Client.mcp, onClick = {
                    Client.saveMcpPreference(!Client.mcp)
                }, label = { Text(if (Client.mcp) "MCP 请求已开" else "MCP 请求已关") })
            } else Text("请更新电脑 Bridge 以启用工具")
            TextButton(onClick = { Client.send("models.list") }) {
                Text(Client.model.ifBlank { "刷新模型" }, Modifier.widthIn(max = 135.dp),
                    maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
            TextButton(onClick = {
                Downloads.show = true
                if (Downloads.active.isEmpty()) Downloads.list()
            }) { Text(if (Downloads.active.isEmpty()) "电脑文件" else "下载中") }
        }
    }
    if(Client.contextStatus.isNotBlank())Text(Client.contextStatus,style=MaterialTheme.typography.labelSmall)
    val remote=Client.remoteTurn
    if(Client.connected && remote.isNotBlank() && !Client.generating.collectAsState().value){
        TextButton(onClick={Client.stopRemote(remote)}){Text("电脑任务 "+remote.take(8)+" 运行中 · 停止")}
    }
    if(Client.delivery.isNotBlank()){
        var showReceipts by remember { mutableStateOf(false) }
        TextButton(onClick={showReceipts=true}){Text("消息 "+Client.delivery)}
        if(showReceipts)AlertDialog(onDismissRequest={showReceipts=false},title={Text("蓝牙消息回执")},
            text={val history=Client.history()
                androidx.compose.foundation.lazy.LazyColumn{
                items(history.size){i->Text(history[i])}
            }},confirmButton={TextButton(onClick={showReceipts=false}){Text("关闭")}})
    }
    if (Client.info.isNotBlank()) Text(Client.info, style = MaterialTheme.typography.labelMedium)
    if (hasImages) Text("图片将压缩后通过蓝牙发送给电脑模型，每轮最多 4 张", style = MaterialTheme.typography.labelMedium)
}
