package local.strata

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.net.Uri
import android.os.Build
import android.webkit.MimeTypeMap
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.Composable
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.platform.LocalContext
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import me.rerere.ai.ui.UIMessagePart
import me.rerere.rikkahub.data.files.FilesManager
import me.rerere.rikkahub.utils.isAllowedFileType

private val Context.privacyEdition get() = packageName.startsWith("local.strata.rikkahub.privacy.")
private const val TAG = "StrataPicker"
private val selected = java.util.concurrent.ConcurrentHashMap<String, String>()
internal fun selectedId(url: String): String? = selected[url]

internal fun validGrantAuthority(raw: String?, own: String, granted: Boolean): Boolean {
    val authority = raw ?: return false
    if ('@' !in authority) return allowedAuthority(authority, own)
    return granted && authority.substringBefore('@').toIntOrNull()?.let { it >= 0 } == true &&
        allowedAuthority(authority.substringAfter('@'), own)
}

private fun Context.accepts(uri: Uri): Boolean {
    if (uri.scheme != "content") return false
    if (!privacyEdition) return allowedAuthority(uri.authority, packageName)
    val granted = runCatching {
        checkUriPermission(uri, android.os.Process.myPid(), android.os.Process.myUid(),
            Intent.FLAG_GRANT_READ_URI_PERMISSION) == android.content.pm.PackageManager.PERMISSION_GRANTED
    }.getOrDefault(false)
    android.util.Log.i(TAG, "readGrant=$granted qualified=${uri.authority?.contains('@')}")
    return validGrantAuthority(uri.authority, packageName, granted)
}

internal fun allowedAuthority(authority: String?, ownPackage: String): Boolean =
    !authority.isNullOrBlank() && '@' !in authority &&
        authority != ownPackage && !authority.startsWith("$ownPackage.")

@Suppress("DEPRECATION")
internal fun attachmentUris(context: Context, intent: Intent): List<Uri> {
    val result = linkedSetOf<Uri>()
    fun add(value: Any?) {
        if (value is Uri && context.accepts(value)) result.add(value)
    }
    intent.clipData?.let { clip ->
        for (i in 0 until clip.itemCount) add(clip.getItemAt(i).uri)
    }
    if (intent.action != Intent.ACTION_SEND && intent.action != Intent.ACTION_SEND_MULTIPLE) add(intent.data)
    try {
        when (val stream = intent.extras?.get(Intent.EXTRA_STREAM)) {
            is List<*> -> stream.forEach { add(it) }
            is Array<*> -> stream.forEach { add(it) }
            else -> add(stream)
        }
    } catch (_: RuntimeException) {
        // Some file managers only supply usable ClipData.
    }
    if (context.privacyEdition) android.util.Log.i(TAG, "share=${intent.action == Intent.ACTION_SEND || intent.action == Intent.ACTION_SEND_MULTIPLE} accepted=${result.size} readFlag=${intent.flags and Intent.FLAG_GRANT_READ_URI_PERMISSION != 0}")
    return result.toList()
}

// Resolve metadata and copy each item together so a failed read never shifts the next item's MIME type.
internal suspend fun importAttachments(context: Context, manager: FilesManager, uris: List<Uri>): List<UIMessagePart> {
    val parts = withContext(Dispatchers.IO) {
        uris.mapNotNull { uri ->
            try {
                if (!context.accepts(uri))
                    return@mapNotNull null
                val name = manager.getFileNameFromUri(uri) ?: "file"
                val inferred = MimeTypeMap.getSingleton().getMimeTypeFromExtension(name.substringAfterLast('.', "").lowercase())
                val mime = attachmentMime(manager.getFileMimeType(uri), inferred)
                if (!mime.startsWith("image/") && !isAllowedFileType(name, mime)) return@mapNotNull null
                val url = if (context.privacyEdition) {
                    context.contentResolver.openAssetFileDescriptor(uri, "r")?.use { } ?: return@mapNotNull null
                    android.util.Log.i(TAG, "readable=true")
                    selected.putIfAbsent(uri.toString(), java.util.UUID.randomUUID().toString())
                    uri.toString()
                } else manager.createChatFilesByContents(listOf(uri)).firstOrNull()?.toString()
                    ?: return@mapNotNull null
                if (mime.startsWith("image/")) UIMessagePart.Image(url = url)
                else UIMessagePart.Document(url = url, fileName = name, mime = mime)
            } catch (e: Exception) {
                if (context.privacyEdition) android.util.Log.w(TAG, "import=${e.javaClass.simpleName}")
                null
            }
        }
    }
    if (parts.size < uris.size) Toast.makeText(context,
        "部分附件格式不支持或读取授权失效，请重新选择图片或文档", Toast.LENGTH_LONG).show()
    return parts
}

internal fun attachmentMime(reported: String?, inferred: String?): String =
    reported?.substringBefore(';')?.trim()?.lowercase()
        ?.takeUnless { it.isBlank() || it == "*/*" || it == "application/octet-stream" }
        ?: inferred ?: "application/octet-stream"

private fun Context.notice(text: String) = Toast.makeText(this, text, Toast.LENGTH_LONG).show()

@Suppress("DEPRECATION")
private fun Context.openVivoFiles(pick: (Intent) -> Unit) {
    val pm = packageManager
    if (privacyEdition) {
        var denied = false
        for (action in listOf("com.android.filemanager.select.files", Intent.ACTION_GET_CONTENT, Intent.ACTION_OPEN_DOCUMENT)) {
            val request = Intent(action).setPackage("com.android.filemanager")
                .putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
            // The vendor filter has no MIME declaration.
            if (action != "com.android.filemanager.select.files") request.type = "*/*"
            try {
                android.util.Log.i(TAG, "launch=$action")
                pick(request)
                return
            } catch (_: SecurityException) {
                denied = true
                android.util.Log.w(TAG, "denied=$action")
            } catch (_: android.content.ActivityNotFoundException) {
                android.util.Log.w(TAG, "unavailable=$action")
            }
        }
        notice(if (denied) "系统拒绝打开文件选择器，请从文件管理分享" else "没有可用的 vivo 选择接口，请从文件管理分享")
        return
    }
    val managers = listOf("com.android.filemanager", "com.vivo.filemanager", "com.bbk.filemanager")
        .filter { pkg ->
            val info = runCatching { pm.getApplicationInfo(pkg, 0) }.getOrNull()
            info != null && android.os.UserHandle.getUserHandleForUid(info.uid) == android.os.Process.myUserHandle() &&
                (info.flags and (ApplicationInfo.FLAG_SYSTEM or ApplicationInfo.FLAG_UPDATED_SYSTEM_APP)) != 0
        }
    for (pkg in managers) {
        for (action in listOf(Intent.ACTION_GET_CONTENT, Intent.ACTION_OPEN_DOCUMENT, Intent.ACTION_PICK)) {
            val request = Intent(action).setPackage(pkg).setType("*/*")
                .putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
                .putExtra(Intent.EXTRA_LOCAL_ONLY, true)
            val target = pm.queryIntentActivities(request, android.content.pm.PackageManager.MATCH_DEFAULT_ONLY)
                .map { it.activityInfo }
                .firstOrNull { it.exported && it.packageName == pkg &&
                    it.applicationInfo.uid.let { uid ->
                        android.os.UserHandle.getUserHandleForUid(uid) == android.os.Process.myUserHandle()
                    }
                } ?: continue
            request.setClassName(pkg, target.name)
            if (runCatching { pick(request) }.isSuccess) return
        }
    }
    for (pkg in managers) {
        val launch = pm.getLaunchIntentForPackage(pkg) ?: continue
        if (runCatching { startActivity(launch) }.isSuccess) {
            notice("此版本未提供选取接口，请长按文件，选择分享至 ${applicationInfo.loadLabel(pm)}")
            return
        }
    }
    android.app.AlertDialog.Builder(this)
        .setTitle("当前空间无法打开 vivo 文件管理")
        .setMessage("应用分身可能和原子隐私系统属于不同空间。请在隐私系统的应用管理中确认本应用已在该空间安装，再从那里打开或分享文件。普通文件选择仍可使用。")
        .setPositiveButton(android.R.string.ok, null)
        .show()
}

@Composable
internal fun rememberVivoPicker(manager: FilesManager, onAdd: (List<UIMessagePart>) -> Unit): (() -> Unit)? {
    if (listOf(Build.MANUFACTURER, Build.BRAND).none {
            it.equals("vivo", true) || it.equals("iqoo", true)
        }) return null
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        if (context.privacyEdition) android.util.Log.i(TAG, "result=${result.resultCode}")
        if (result.resultCode == Activity.RESULT_OK) {
            val files = result.data?.let { attachmentUris(context, it) }.orEmpty()
            if (files.isEmpty()) context.notice("未收到文件授权，请从文件管理分享至 ${context.applicationInfo.loadLabel(context.packageManager)}")
            else scope.launch {
                val parts = importAttachments(context, manager, files)
                if (parts.isNotEmpty()) onAdd(parts)
            }
        }
    }
    return { context.openVivoFiles { picker.launch(it) } }
}
