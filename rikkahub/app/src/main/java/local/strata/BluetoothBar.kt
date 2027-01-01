package local.strata

import android.bluetooth.BluetoothManager
import android.content.Intent
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts.RequestMultiplePermissions
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp

@OptIn(ExperimentalMaterial3Api::class)
@android.annotation.SuppressLint("MissingPermission")
@Composable
fun BluetoothBar(hasImages: Boolean) {
    val ctx = LocalContext.current
    var details by rememberSaveable { mutableStateOf(false) }
    var open by remember { mutableStateOf(false) }
    var devices by remember { mutableStateOf(listOf<Pair<String,String>>()) }
    val service = Intent(ctx,Link::class.java)
    val prefs = remember(ctx) { ctx.getSharedPreferences("strata-peers",0) }
    var forceList by remember { mutableStateOf(false) }
    fun choose() {
        val adapter = ctx.getSystemService(BluetoothManager::class.java)?.adapter
        if (adapter == null || !adapter.isEnabled) {
            Client.info = "请开启经典蓝牙"
            details = true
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
        else {
            Client.info = "需要附近设备权限"
            details = true
        }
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
    val connected = Client.connected
    val connecting = Client.linkState == LinkState.CONNECTING || Client.linkState == LinkState.RECONNECTING
    val generating by Client.generating.collectAsState()
    val remote = Client.remoteTurn
    val status = when {
        connecting -> if (generating) "等待续传" else "连接中"
        !connected -> "连接电脑"
        generating -> "回复中"
        remote.isNotBlank() -> "电脑任务中"
        Client.model.isBlank() -> if (Client.queryingModels) "查询模型中" else "模型不可用"
        hasImages && Client.chatImages -> "图片将发往电脑"
        else -> "已连接"
    }
    Row(
        Modifier.fillMaxWidth(),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        FilledTonalButton(
            onClick = { if (connected || connecting) details = true else connect(false) },
            modifier = Modifier.widthIn(max = 146.dp),
            contentPadding = PaddingValues(horizontal = 14.dp),
        ) { Text(status, maxLines = 1, overflow = TextOverflow.Ellipsis) }
        if (connected) {
            TextButton(onClick = {
                Downloads.show = true
                if (Downloads.active.isEmpty()) Downloads.list()
            }) { Text(if (Downloads.active.isEmpty()) "电脑文件" else "下载中") }
        }
        Spacer(Modifier.weight(1f))
        TextButton(onClick = { details = true }) { Text("详情") }
    }
    if (details) {
        ModalBottomSheet(
            onDismissRequest = { details = false },
            sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true),
        ) {
            Column(
                Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 20.dp)
                    .padding(bottom = 24.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                Text("电脑与任务", style = MaterialTheme.typography.titleLarge)
                DetailGroup("连接") {
                    Text(when (Client.linkState) {
                        LinkState.CONNECTED -> Client.transport+" · "+Client.peer
                        LinkState.CONNECTING -> "连接中 · 首次连接请在电脑确认"
                        LinkState.RECONNECTING -> "正在重连"
                        LinkState.IDLE -> "未连接"
                    })
                    if (connected) {
                        Text("模型 · "+Client.model.ifBlank { "暂无可用模型" })
                    }
                    if (Client.info.isNotBlank()) Text(Client.info, color = MaterialTheme.colorScheme.primary)
                    Row {
                        if (connected || connecting) {
                            if (connected) TextButton(onClick = Client::refreshModels, enabled = !Client.queryingModels) { Text("刷新模型") }
                            TextButton(onClick = { ctx.stopService(service) }) {
                                Text(if (connected) "断开连接" else "取消连接")
                            }
                        } else {
                            TextButton(onClick = { details = false; connect(false) }) { Text("连接电脑") }
                            TextButton(onClick = { details = false; connect(true) }) { Text("选择电脑") }
                        }
                    }
                }
                DetailGroup("最近任务") {
                    if (connected && remote.isNotBlank()) {
                        Text("电脑任务 "+remote.take(8)+" 正在运行")
                        if (!generating) TextButton(onClick = { Client.stopRemote(remote) }) { Text("停止电脑任务") }
                    }
                    if (Client.contextStatus.isNotBlank()) Text(Client.contextStatus)
                    else if (Client.contextWindow > 0) Text("上下文窗口 "+Client.contextWindow)
                    if (Client.outputBudget.isNotBlank()) Text(Client.outputBudget)
                    var expanded by rememberSaveable { mutableStateOf(false) }
                    if (Client.delivery.isBlank()) Text("暂无消息回执")
                    else {
                        Text(Client.delivery)
                        TextButton(onClick = { expanded = !expanded }) {
                            Text(if (expanded) "收起回执" else "查看最近回执")
                        }
                        if (expanded) Client.history().forEach { Text(it, style = MaterialTheme.typography.bodySmall) }
                    }
                }
                if (!generating) Client.inbox?.takeIf { it.pending.isNotEmpty() }?.let { inbox ->
                    DetailGroup("找回电脑回复") { ReplyReview(inbox) }
                }
                DetailGroup("工具与权限") {
                    if (connected) {
                        if (Client.toolsSupported) {
                            FilterChip(
                                selected = Client.mcp,
                                onClick = { Client.saveMcpPreference(!Client.mcp) },
                                label = { Text(if (Client.mcp) "电脑 MCP 请求已开" else "电脑 MCP 请求已关") },
                            )
                            Text("实际可用工具由 Strata 当前模型决定。", style = MaterialTheme.typography.bodySmall)
                        } else Text("请更新电脑 Bridge 以启用工具")
                    }
                    PhoneFilesButton()
                    ApprovalButton()
                    if (hasImages) Text("发送时会将最多 4 张图片压缩后发往电脑模型。")
                }
            }
        }
    }
}

@Composable
private fun DetailGroup(title: String, content: @Composable ColumnScope.() -> Unit) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = MaterialTheme.shapes.large,
        color = MaterialTheme.colorScheme.surfaceContainerHigh,
    ) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Text(title, style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary)
            content()
        }
    }
}
