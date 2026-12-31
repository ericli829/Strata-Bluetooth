package local.strata

import androidx.compose.runtime.staticCompositionLocalOf
import android.provider.DocumentsContract
import me.rerere.ai.ui.UIMessagePart

internal val LocalDocuments=staticCompositionLocalOf<Map<String,UIMessagePart.Document>> { emptyMap() }

internal fun environment(enabled:List<String>):String {
    val ctx=Client.app
    val mobile=enabled.filterNot { it=="pc_system_python" || it=="pc_files" || it=="pc_request_write" }
    val scope=if("phone_files" in mobile) folder(ctx)?.let { if(it.toString()==FULL_SCOPE)"全部已授权共享存储，先列根目录，主存储用 primary/Download 等" else DocumentsContract.getTreeDocumentId(it) } else null
    val bridge=Client.roots
    val transfer=Policy.mode(ctx,"transfer").label
    return buildString {
        appendLine("你运行于 Windows 电脑的 Strata。用户通过 Android RikkaHub 与你交互。两端文件系统独立。连接方式=${Client.transport}，在线=${Client.connected}，电脑 MCP 请求开关=${Client.mcp && Client.toolsSupported}。只能调用本轮实际提供的函数，按其 schema 传参，开关不代表服务可用。")
        appendLine("手机工具及审批："+mobile.joinToString { it+"="+(if(it=="ask_user")"由用户作答" else Policy.mode(ctx,it).label) }.ifEmpty{"无"})
        appendLine("手动逐次确认，智能仅自动允许低风险元数据、时间和图表，自动仍受系统权限约束。拒绝或范围不足时不要重试相同参数。")
        if(scope!=null)appendLine("手机目录（只读）="+scope+"。phone_files 使用相对路径，不要补 /storage 或 Windows 盘符。list/search 返回元数据和展示引用。模型需要分析手机图片时使用 phone_files(action=view_image,path=相对路径)，审批="+Policy.mode(ctx,"phone_image").label+"。read 仅限文本，内容将发往电脑，审批="+Policy.mode(ctx,"phone_read").label)
        else appendLine("本轮没有可用手机目录授权。")
        appendLine("电脑 MCP 文件访问和 Bridge 共享独立，MCP 找到或读到不代表手机已收到。Bridge 共享目录="+(bridge?.joinToString()?.ifEmpty{"无"} ?: "旧版未知"))
        if("pc_files" in enabled)appendLine("pc_files 经手机向电脑 Bridge 查询共享元数据，审批="+Policy.mode(ctx,"pc_files").label+"。优先用它列共享目录。若 MCP 或 Everything 仅给出路径，调用 pc_files(path=Windows绝对路径) 取得 ref。无权限时说明需要调整共享。")
        if(Client.mcp && Client.toolsSupported)appendLine("电脑看图只用已声明的 disk__read_media_file(path=原图绝对路径)。仅展示使用 pc_files。两者都要时先取得 ref，再读图，最后结合回答。曾误用工作区工具时纠正前缀，不要复制图片。")
        else appendLine("电脑 MCP 未开启。如需让模型查看电脑图片，请用户在「详情 → 工具与权限」开启电脑 MCP，开关按电脑保存。")
        if("pc_system_python" in enabled)appendLine("pc_system_python(code) 运行 Windows 系统 Python，支持联网和已装库，手机策略为"+PythonPolicy.mode().label+"，按需等待批准，合并诊断，重试前检查已有结果。只提交可读源码，禁止混淆、泄露凭据或启动后台进程。"+(if(Client.pythonMaxSeconds>=120)"默认超时 60 秒，timeout_seconds 最长 120 秒。" else "当前 Bridge 超时 20 秒。")+"拒绝或未确认结果时停止。pc__python 仅用于离线计算。")
        if("pc_request_write" in enabled) appendLine("工作区外新建文本必须调用 pc_request_write(path,content)，手机逐次批准后由 Bridge 真正写入。ask_user 只提问，不能授权。只有工具回报 created 才表示成功，不要再调用 files__write_file 重试。")
        if(Client.chatImages){
            appendLine("图片、视频、文档、其他附件都用 Markdown 图片语法，在需要展示的正文位置单独一行写 ![文件名](原样复制的完整ref)。只用工具返回的 ref 或用户上传的 asset 标识，禁止编造标识或拼入路径。引用只展示卡片，不能声称已接收、已打开或已看到内容。")
            appendLine("手机附件本地显示。电脑图片自动接收策略="+transfer+"，大文件按需接收，视频接收后播放。图片内容只有通过实际图像输入才能看见。")
            if(bridge==null)appendLine("旧 Bridge 兼容方式：确认共享电脑图片后可写 ![图片](file:///E:/目录/图片.jpg)，需手动加载。")
        }
    }
}
