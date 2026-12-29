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
    fun choose() {
        val adapter = ctx.getSystemService(BluetoothManager::class.java)?.adapter
        if (adapter == null || !adapter.isEnabled) {
            Client.info = "请开启经典蓝牙"
            return
        }
        devices = adapter.bondedDevices.map { (it.name ?: "电脑") to it.address }
        open = true
    }
    val permission = rememberLauncherForActivityResult(RequestMultiplePermissions()) {
        if (it["android.permission.BLUETOOTH_CONNECT"] == true) choose()
        else Client.info = "需要附近设备权限"
    }
    val service = Intent(ctx,Link::class.java)
    if (open) {
        AlertDialog(
            onDismissRequest = { open = false },
            title = { Text("已配对的电脑") },
            text = {
                Column(Modifier.verticalScroll(rememberScrollState())) {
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
    var confirmMcp by remember { mutableStateOf(false) }
    if (!Client.connected) LaunchedEffect(Unit) { confirmMcp = false }
    if (confirmMcp && Client.connected) AlertDialog(
        onDismissRequest = { confirmMcp = false },
        title = { Text("允许本次连接使用电脑 MCP？") },
        text = { Text("Strata 可以按电脑端已有配置自动调用工具，包括浏览器或记忆服务。权限独立于电脑文件下载，可能产生外部操作。断开后自动关闭。") },
        confirmButton = { TextButton(onClick = { Client.mcp = true; confirmMcp = false }) { Text("允许") } },
        dismissButton = { TextButton(onClick = { confirmMcp = false }) { Text("取消") } },
    )
    if (Downloads.show) Downloads.Panel()
    Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
        FilledTonalButton(onClick = {
            if (Client.connected || Client.status.startsWith("连接中")) ctx.stopService(service)
            else if (Build.VERSION.SDK_INT >= 31) {
                val permissions = mutableListOf("android.permission.BLUETOOTH_CONNECT")
                if (Build.VERSION.SDK_INT >= 33) permissions.add("android.permission.POST_NOTIFICATIONS")
                permission.launch(permissions.toTypedArray())
            } else choose()
        }) { Text(if (Client.connected) "断开蓝牙" else Client.status) }
        PhoneFilesButton()
        ApprovalButton()
        if (Client.connected) {
            if (Client.toolsSupported) {
                FilterChip(selected = Client.mcp, onClick = {
                    if (Client.mcp) Client.mcp = false else confirmMcp = true
                }, label = { Text(if (Client.mcp) "电脑 MCP 已开" else "电脑 MCP") })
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
    if (Client.info.isNotBlank()) Text(Client.info, style = MaterialTheme.typography.labelMedium)
    if (hasImages) Text("图片将压缩后通过蓝牙发送给电脑模型，每轮最多 4 张", style = MaterialTheme.typography.labelMedium)
}
