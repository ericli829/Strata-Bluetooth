# Strata 蓝牙助手 · 开发预览

## 固定成品目录

在项目根目录打开 `Release`。双击 `Bridge.lnk` 启动最新版，普通版 APK 和 Privacy 版 APK 同目录。APK 成功构建、测试和验签后同步到这里，以时间和摘要存档至 `History`。Bridge 的版本目录彼此独立，正在使用中的旧进程不会被覆盖。

- 电脑使用 `./build-bridge.ps1 -UpdateLauncher` 发布并更新已有 Strata 联动启动路径。省略开关仅更新快捷方式。
- 安卓使用 `./build-android.ps1`，可选 `-PlayOnly` 或 `-PrivacyOnly`。
- 首次选择已配对设备，握手成功后自动记住。断开后点「选择电脑」切换。MCP 请求默认开启，每台电脑记住自己的开关。实际工具以 Strata 的 API 授权和已加载服务为准。
- 请求工作区外新建文本时，手机显示目标和内容，点勾只允许该文件。即使设为自动也需单独确认。浏览器图像和登录说明见 [MCP 工具](mcp/使用说明.md)。

## 手机任务、停止和上下文

蓝牙短暂断开时，电脑上已接收的推理继续。手机进程仍保有请求时，重连后按已接收帧数续传，最后一帧处理完成后才回执。Bridge 在内存中最多保留 4 轮，每轮最多 8 MiB，结束后最多保留 30 分钟。等待手机审批或手机工具时仍需要手机在线。

手机点停止会按本次请求 ID 取消。新版手机会在重连时补发未确认的停止请求。电脑托盘的「停止当前手机推理」只针对 Bridge 的当前推理，关闭对应的 Strata 请求流。已经执行的写入或工具副作用无法撤销。停止回执表示 Bridge 已结束该任务或没有对应的活动任务。它不表示已收齐消息。

Bridge 将会话文本、已完成的工具调用与结果、部分回答及压缩摘要存放在 %LOCALAPPDATA%\StrataBluetooth\Contexts，使用当前 Windows 用户的 DPAPI 加密。工具内容可能包含敏感数据。同一 Windows 账户下运行的程序仍可解密。不会将图片块、推理流、蓝牙授权或 Python 执行租约作为恢复数据保存。按设备、模型和会话隔离，最多 32 份，每份序列化上限 8 MiB，运行期间清理超过 7 天的记录。清空请用托盘「清空手机对话上下文缓存」，解除绑定也会清空。手机删除会话不会通知电脑清除缓存。

电脑重启后不会继续运行原来的任务。发送下一条消息时，只有历史前缀一致、手机缺少未确认的回答或仅收到开头时，才会补入模型上下文。不会把旧工具调用重新提交执行，也不会将补入内容写回手机历史。修改历史、切换分支、手动压缩等导致前缀不匹配时以手机历史为准。Strata 桌面聊天的独立会话不参与同步。

## X 登录

双击 `Release/X - Login.lnk`，首次手动登录，正常关闭窗口。随后在手机中请求 X 首页截图即可。启用 automatic 后直接在后台复用独立 Edge 资料，不弹出桌面确认。详见 [登录说明](mcp/使用说明.md)。

## 文件访问和看图

- 聊天栏「手机文件」可选单个目录，或在 Android 11 及以上申请当前用户的所有文件访问。系统权限包含写入能力，手机工具只提供读取。切换回单目录后可到系统设置撤销所有文件权限。
- Windows 托盘「手机 · 电脑文件」控制绑定手机可读的目录或所有固定盘。它与电脑 MCP 分开授权。MCP 偏好按电脑保存。
- 手机用 `phone_files` 查找文件，`view_image` 经单独审批后发图给模型。电脑用 `disk__read_media_file` 看图，`pc_files` 生成可展示的引用。图片、视频、文档卡片使用工具返回的完整引用。卡片显示与模型获得图片内容各自独立。
- 聊天栏「审批」支持手动、智能、自动和逐工具覆盖。电脑图片自动接收及手机发图供模型查看默认均需确认。视频和文档按需接收。
- [附件与审批验收](tests/附件与审批验收.md) · [工具选择与图片测试](tests/文件工具路由与授权.md)

## 蓝牙版 3.4.1-bt3 · 需要同时更新 Bridge 和 APK

- 相册图片按最长边 1536 像素压缩成 JPEG，随聊天历史通过蓝牙发送到电脑模型。每次保留最近 4 张的像素，整个请求限 4 MiB。请留意旧对话里的图片也会重发。
- 电脑本地图片以 Markdown 形式贴出，例如 `![示例](file:///E:/APPS/Strata/StrataWorkspace/example.jpg)`。路径空格写为 %20。点「加载电脑图片」后，通过 Bridge 校验共享范围并传输，校验 SHA-256 后可点图放大。预览仅支持 JPEG、PNG、WebP、GIF、BMP，最大 16 MiB、5000 万像素。断开时清理预览，保存原图仍使用「电脑文件」。
- 聊天栏「手机文件」通过系统选择器一次授权一个文件夹，允许 phone_files 列出、搜索并经确认分段读取 1 MiB 内 UTF-8 文本。随时可取消授权。目录名和读取结果会发给电脑，取消授权不会撤回历史记录。

电脑端附带可选的只读 MCP 服务 `windows/pc_tools_mcp.py`。在 Strata 当前模型的 MCP 设置中添加名为 `desktop` 的标准输入输出服务，命令填 Python 3 路径，参数依次填 `-I`、`-u` 和脚本绝对路径。重载模型并允许该模型通过 API 使用 MCP。手机连接后打开「电脑 MCP」，发送「调用 desktop__pc_clock 获取电脑时间和随机校验码」。另一个工具 `desktop__calculate` 支持两个十进制数的加减乘除。Bridge 的 connection.log 中 `mcp_event` 只表示收到事件，具体成功与否需核对工具结果。

- 手机助手的本地工具设置控制可用工具。默认时间，支持按需启用图表、JavaScript 计算、询问用户、朗读等。剪贴板、日历和屏幕使用时间另需逐次批准。模型不能通过工具名调用电脑文件协议。
- 聊天输入区「电脑 MCP」只对本次连接生效，初始关闭。打开时先确认，之后聊天请求携带 strata_mcp=true。电脑端 Strata 还需为当前模型授权 MCP 并加载相应服务器。MCP 按 Strata 自身授权执行，可操作电脑，独立于 Bridge 文件下载授权。仅在信任当前工具和输入内容时开启。手机不会自动执行电脑工具返回的命令。
- 使用聊天输入区推理按钮选择 off、low、medium、high。Qwen4 原生依次收到 off、low、high、xhigh。思考区只显示模型接口提供的推理文本。旧版本保存的 auto 按 off 处理。
- Windows 使用 windows/bin/diagnostic/Bridge.exe。旧版进程不会自动切换，退出托盘旧实例后再运行新版。不要同时开多个实例。

## 当前前端 · RikkaHub

主构建入口为 `./build-android.ps1`。源码基于 [RikkaHub 3.4.1](https://github.com/rikkahub/rikkahub/tree/a8857476b431214f26e055ecfde9572fcd5d787a)，遵循 [AGPL-3.0](rikkahub/LICENSE)。保留原生会话、分支、输入框、相册附件、公式和 Markdown 组件。变更位于 rikkahub/app/src/main/java/local/strata、供应商注册、聊天页和构建配置。上游源码包的两处非运行时技能文档软链接未在 Windows 解压。

- 构建使用 JDK 21、Gradle 9.6、Android SDK 37.2、NDK 29 和 CMake 3.22.1，复用已接受的 Android SDK 许可。使用 Play 调试变体避免启用自更新、手机控制和全盘管理权限。关闭 Firebase 和 web-ui 构建，合并清单排除 INTERNET。脚本执行蓝牙流测试、签名和最终权限检查，通过后复制到 .tools/delivery/Strata-RikkaHub-arm64.apk。
- 新包 local.strata.rikkahub.debug 和旧版使用不同数据目录，不会自动导入旧消息。先断开旧客户端，再在新聊天页选择「连接电脑」。蓝牙供应商默认选择电脑返回的第一个模型。电脑文件的长期共享按绑定手机保存，解除绑定时撤销。
- Windows 操作同下。旧版测试记录不能代表新版通过，待验证真机键盘、首段延迟、双图和断线。其他上游联网服务不可用。

## 旧版启动和 Windows 配置

1. 保持 Strata 原样运行。Windows 需要 .NET 9 Desktop Runtime。运行 windows/bin/release-package/Bridge.exe，保留同目录所有依赖。右击系统托盘图标，选择「自动识别 Strata 端口」，指定 Strata 安装目录下的 node/node.exe，随后设置 Strata API 密钥。自动模式每次请求只使用该程序唯一的 IPv4 回环监听端口，无法识别时拒绝请求。选择「设置回环端口」切换为手动模式，填写 Strata 对客户端公布的 API 地址端口。密钥存放在 Windows PasswordVault，留空保存可清除。配置更改会断开手机。右键选择「检查 Strata 连接」可单独验证密钥与模型列表，超时 6 秒。
2. Android 9 以上安装 android/build/outputs/apk/debug/ 下的调试 APK。先在系统设置配对电脑，打开应用，允许附近设备和通知，点击已配对电脑，按地址选设备。电脑核对地址后确认。新版确认框会置顶，38 秒后自动拒绝。若错过可在手机重新选择电脑。仅允许一个绑定地址。使用系统认证加密 RFCOMM，UUID 为 bcca0ff8-a0ef-48fd-b4fb-e74cbe712071。应用宝引擎 5.10.8200.6974 自带 adb，尚未验证蓝牙透传或安装。建议用真机验证。
3. 默认采用返回的第一个模型。发送、停止、长按选择复制、重试。单个本地会话，清空会删除当前历史及应用私有配图。配图按钮选手机图片并填写说明，可连续加入两张，再要求模型按说明在回答中插图。模型仅收到编号及说明。双指缩放，点击退出。外链只显示替代文字。
4. 托盘添加本地固定盘目录及别名，仅本次运行生效。手机点电脑文件，进入目录，输入名称片段后点击名称、日期、大小或类型刷新排序。选择文件后点下载，选新文件位置，核对后 60 秒内确认。建议只用本地存储，避免云提供商同步。取消时尝试删除选择器创建的残留文件，失败需手动检查。下载不会加入聊天。托盘撤销目录即断开。手机断开按钮或通知可结束重连。电脑立即断开后手机可能再次连接，永久解除需解除绑定并拒绝新的请求。
5. 卸载时清除密钥、解除绑定、退出托盘，删除运行包和 HKCU/Software/StrataBluetooth 下的配置，手机卸载应用。自行保存的下载文件不会随卸载删除。

## 连接排查

电脑只运行一个 Bridge。查看 %LOCALAPPDATA%/StrataBluetooth/connection.log 中的事件。paired 表示已验证系统配对，bound 表示完成应用绑定，hello_sent 表示已回复握手，ready 表示手机发来了后续请求。若出现 busy，先检查首次绑定弹窗。模型未连接且提示 API 密钥时，在电脑托盘填入本机密钥，保存后需重新连接。仅为本机使用时无需打开局域网共享。

## 构建与复查

- .NET SDK 9.0.311。项目根目录执行 `dotnet publish windows -c Release -o windows/bin/release-package`。离线测试 `dotnet run --project tests`，初次还原需 Windows SDK 引用包。硬件注册探测 `dotnet run --project tests -- --probe`，先退出托盘避免占用。模拟 Strata 使用 HttpMessageHandler。tests/LinkTests.cs 使用当前用户专属命名管道串联 Wire、Session、Strata 和 Files，模拟手机发帧，无网络监听。
- PowerShell 7 执行 `./build-legacy.ps1`。初装须阅读 https://developer.android.com/studio/terms 并同意后加 -AcceptAndroidSdkLicense。JDK 17.0.19、Gradle 8.9、AGP 8.7.3、Kotlin 2.0.21、SDK 35，工具和缓存位于 .tools。失败查看 .tools/android.err.log 和 .tools/android.log。只在脚本进程内沿用现有代理下载工具。构建与单测均成功会输出 BUILD AND TEST COMPLETE。本机调试 APK 已通过 v2 签名校验，aapt 核对无 INTERNET 权限。未签正式发布证书。
- 现场 Strata control 0.1.96，engine 0.1.94，ready 模型 qwen4-35b-a3b-gsq-rco-iq3_xxs-abliterated。本机客户端 API 经 Strata 主机 node.exe 提供，本次为 47831，重启后可能变化。内部引擎 18500 使用不同的鉴权，切勿将内部 ready.json 的端口作为客户端地址。使用 Windows 凭据中保存的密钥实测主机 /v1/models 返回 200，内部引擎返回 401。未更改推理配置。仅请求固定 127.0.0.1，禁用重定向和代理。Android 无 INTERNET 权限。
- 候选 [RikkaHub](https://github.com/rikkahub/rikkahub/tree/a8857476b431214f26e055ecfde9572fcd5d787a) 和 [Revised](https://github.com/YaeNovin/Rikkahub-Revised/tree/672c82d3dd66eb1520781e920183b18ca860e974) 均标注 AGPL-3.0。链接记录检查时网页提交。未验证上游构建、依赖与图片实现，未复用源码。选择独立 Compose 前端以隔离文件确认和网络权限。Everything 安装目录存在，目录列表直接使用系统枚举。
- 示例见 protocol/examples.json。头 16 KiB，块 32 KiB，历史 4 MiB。请求号会话内唯一，chat.part 顺序从零开始，chat.commit 带总 length。操作结果放 done.args，错误放 error.args.code，chat.delta 为 UTF-8 载荷。files.roots 和 files.list 返回 items，后者每页 7 项，next 为下次 offset 或 -1。file.confirm 关联原 prepare 请求及 ticket。每块等待一次 ack，ack 与 cancel 是引用原请求的无回复控制帧，seq 固定 0。服务端每请求独立计序。未实现优先队列、稳定快照游标或完整错误分类。

## 第 06 节验收记录

|编号|本轮证据与缺口|
|---|---|
|01|iQOO Neo9S Pro+（Android 16）真机已验证专用 RFCOMM、首次绑定、重连握手及模型列表请求。Android 在探测时报告 bredr_authenticated 和 bredr_encrypted 均为 T。Windows 在认证监听器上收到的连接属性显示 PlainSocket，因此在监听器强制加密，校验蓝牙来源、系统配对和绑定地址。待真机联网与离线聊天、路由对比。|
|02|代码检查配对状态和地址。待测试陌生手机、解绑和授权边界。未启用代理。|
|03|离线通过随机拆分、合并帧、中文表情、二进制、超长和残帧、多行 SSE。模拟会话重放 chat.commit 已拒绝，仅提交一次。|
|04|模拟 SSE 取消通过。真机两轮真实对话及停止接收已通过。第一轮 17+25 得 42，第二轮 +18 得 60，观察到流式追加。第三轮点击停止后手机显示已停止接收。熄屏五分钟与重连待测。停止仅保证不再接收，未核实算力释放。|
|05|临时 1001 项目录分页和中文搜索通过。无权项、同名项及大目录耗时待测。|
|06|拒绝、过期、重放、越界字符串均已测，拒绝与过期正文读取计数为零。跨会话确认、伪造挑战、130 次过期回收及模拟链路正文帧检查通过，待蓝牙抓帧复核。|
|07|同名同内容替换及取消后不再读下一块通过。联接和托盘撤销时序待真机验证。|
|08|空文件、多块文件内容与摘要及中途取消通过。待系统选择器、低空间与掉线测试。|
|09|Android PicturesTest.streaming 拆分、双图、代码块单测通过。待真实图文、虚构标识、历史重开。|
|10|模拟会话通过。下载等待 ACK 时收到聊天首段，取消后上游响应流关闭，错误 ACK 不推进读取，正常 ACK 恢复传输且摘要一致。401 和离线错误区分通过。真机已验证鉴权失败提示，蓝牙保持连接。待真机复测。|
|11|未做三轮性能对比和长历史基准，暂无速度结论。|

当前缺口还包括公式排版、独立多会话、模型切换、完整筛选和目录层级导航、断线重连后的状态提示优化、依赖传递版本锁定。仅供个人测试，首次共享请用临时目录。
