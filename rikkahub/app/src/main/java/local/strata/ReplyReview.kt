package local.strata

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

@Composable
internal fun ReplyReview(inbox: ReplyInbox) {
    DisposableEffect(inbox) { onDispose { inbox.close() } }
    if (inbox.pending.isEmpty()) return
    Text("未收全的回复", style = MaterialTheme.typography.titleSmall)
    Text("按需从电脑读取正文，不重新生成。缓存最多保留 30 分钟。", style = MaterialTheme.typography.bodySmall)
    inbox.pending.forEach { target ->
        Row {
            TextButton(onClick = { inbox.open(target) }) { Text("查看 "+target.take(8)) }
            TextButton(onClick = { inbox.forget(target) }) { Text("移除记录") }
        }
    }
    val target = inbox.selected ?: return
    val page = inbox.page
    AlertDialog(
        onDismissRequest = inbox::close,
        title = { Text("电脑回复 "+target.take(8)) },
        text = {
            if (page == null) LinearProgressIndicator()
            else key(page) {
                Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Text(page.notice, style = MaterialTheme.typography.bodySmall)
                    if (page.text.isNotEmpty()) SelectionContainer { Text(page.text) }
                }
            }
        },
        dismissButton = {
            Row {
                if (inbox.hasPrevious) TextButton(enabled = !inbox.loading, onClick = inbox::previous) { Text("上一页") }
                if (page != null && page.next >= 0) TextButton(onClick = inbox::next) { Text("下一页") }
            }
        },
        confirmButton = { TextButton(onClick = inbox::close) { Text("关闭") } },
    )
}
