# hdckit 2.2.4 — WinUI 3 原生桌面版

将原 Electron + Vue 桌面端 HoKit v2.1.2 重写为原生 C# / WinUI 3 桌面程序（Windows 10 1809+，x64），现更名为 **hdckit**；应用仓库、华为调试证书 `hokit_debug`、随包移动端组件 `hokit.hap` 等来源于 HoKit 的外部名称保持不变。

## 功能配置与上限

程序内置 `CapabilityService`，以下参数上限固定生效：



| 项目                | 值          |
| ----------------- | ---------- |
| 最高帧率              | 120 fps    |
| 最高码率              | 30 Mbps    |
| 最大缩放              | 1.0        |
| 并发投屏会话            | 100 路      |
| 完整输入法 FullIme     | 启用         |
| 音频回传 Audio        | 启用         |
| 网页投屏 WebCasting   | 启用         |
| 缓存过期 cacheExpired | false（不限制） |

## 已实现功能



* **设备投屏**：HDC 设备发现（USB / 无线调试）、设备卡片操作、JPEG（UITest）与 H.264（scrcpy + h2c gRPC）两种投屏、独立投屏窗口、触控 / 鼠标 / 滚轮 / 键盘 / 文本输入、旋转、截图与 MJPEG AVI 录屏、手机音频回传到电脑扬声器播放（PCM /waveOut，工具栏 “声音” 开关）、网页分享（HTTP + WebSocket 实时观看与触控；支持单设备或最多 3 台设备组同屏观看、网页端切换同屏设备与控制目标；完整控制 / 仅查看只读；链接 15 分钟 / 1 小时 / 8 小时 / 24 小时 / 不过期；需要主机确认时独立置顶审批窗口允许 / 拒绝并支持超时自动拒绝；内置离线二维码；H.264 会话按节拍缩放编码为 JPEG 推送）、HAP 一键安装 / 卸载 / 启动。H.264 gRPC 客户端会自动回复 HTTP/2 SETTINGS ACK，修复约 60 秒被服务端 `settings_timeout` GOAWAY 断开的问题；画面静止时编码器停帧属于正常现象，15 秒无变化只请求 IDR、60 秒标记 idle，绝不因此切断连接；只有 gRPC 流真正断开才重建 gRPC（先 onEnd 重置编码会话，流稳定 350ms 即视为重连成功），设备端 scrcpy 进程确实退出时才重启服务。

* **跨端协同**：局域网 UDP 45888 发现 + HTTP 45889 配对 / 推送 / 拉取 / HMAC-SHA256 签名，剪贴板同步与暂存架；在保留原局域网协议的同时新增 HDC 剪贴板桥接 —— 可将 PC 剪贴板 / 手输文字写入所有已连接手机的剪贴板或直接粘贴到当前输入框，也可读取手机剪贴板，支持自动同步开关。

* **应用仓库**：对接 HoKit 服务端真实 app-catalog 接口（默认 `https://hokit.sparkcove.cn/api/hokit-admin/client/app-catalog`），支持关键词搜索、分类筛选、热门 / 精选 / Star / 更新 / 名称排序、分页加载、应用图标与详情、GitHub 直连失败自动切换 gh-proxy/ghfast/llkk 镜像下载、SHA-256 校验；“下载并安装” 提供卡片内实时进度条（下载 0–40% → 自动签名 45–83% → 安装 88% → 完成 100%），下载后自动执行华为云端证书重签名再安装，保留单独下载与本地 HAP 安装。

* **应用重签名**：HAP / HSP / APP 本地重签名与一键签装、内置 `hap-sign-tool` + 随包 JRE；仅支持华为云证书（登录华为账号后从华为开发者服务器实时拉取 / 申请调试证书、查询并自动注册在线设备、申请并下载调试 Profile，含受限权限 ACL，再使用随包 `ho-kit.p12` 私钥本地签名并销毁云端临时 Profile）与外部 Profile / 证书导入；已移除本地证书链生成与本地测试 Profile 功能。支持签名校验、证书与授权文件信息查看、实时日志输出，安装到设备的 hdc 输出与成功 / 失败结果写入日志框。

* **应用解析**：HAP/APP 包结构、清单、权限、签名与审计信息解析（拖拽或选择文件）。

* **性能监控**：HDC 采样 CPU / 内存 / FPS / 电量 / 温度 / 电流 / 网络，实时折线图与 CSV 导出。

* **工具箱窗口**：交互式终端（独立输出区 + 命令输入框 / 回车执行 + 快捷命令）、快捷命令、设备文件管理（上传 / 下载 / 删除 / 新建）、应用管理、hilog 实时日志（过滤 / 清空）、媒体文件；修复列表外层容器缺少 Grid 行号导致被无限高度测量的问题，文件管理、应用列表、hilog、媒体与快捷命令输出均可正常滚轮滚动。

* **投屏直接文字输入**：已移除底部文字输入框和 “发送” 按钮；投屏窗口打开后直接打字即可输入到手机当前焦点输入框（支持中文输入法选词提交）。窗口内隐藏捕获框始终保持键盘焦点，文字按 70ms 合并后经 UITest `Driver.inputText` 直接写入手机（失败时自动回退为写手机剪贴板 + Ctrl+V）；回车、退格、删除、Tab、Esc、方向键作为设备按键发送。工具栏 “输入” 可开关直接输入。

* **H.264 首次投屏启动加固**：记录上次稳定可用的 scrcpy 版本并优先尝试；以 TCP + 服务端 HTTP/2 SETTINGS + 350ms 不断流作为流建立判据（与原版一致，不再因画面静止暂时没新帧就误判失败），进程检测 2.5 秒；启动前发送唤醒屏指令并在版本切换间留出释放时间；即使单次启动失败也不再清除已缓存版本，避免首次点击投屏失败、第二次才成功。

* **新手教程 / 设置 / 关于**：设置持久化到 `%LOCALAPPDATA%\hdckit\settings.json`，日志位于 `%LOCALAPPDATA%\hdckit\logs`；首次启动会自动复制旧版 `%LOCALAPPDATA%\HoKit` 中的设置、华为账号登录凭据与签名缓存。已删除 “公告与反馈” 页面与 “启动时自动检查更新” 按钮。

* 支持命令行 / 拖拽打开 `.hap` / `.app` / `.hsp`，支持 `--smoke-pages` 页面自检。

## 目录结构



```
HoKit.WinUI/
├─ README.md
└─ src/HoKit.WinUI/
   ├─ HoKit.WinUI.csproj        # net8.0-windows10.0.19041.0 / WinUI 3 / 自包含 win-x64
   ├─ App.xaml(.cs)             # 应用入口与全局资源
   ├─ MainWindow.xaml(.cs)      # 标题栏、侧栏导航、状态栏、页面宿主
   ├─ Themes/Styles.xaml        # 深/浅色主题与控件样式
   ├─ Models/Models.cs          # 数据模型与设置
   ├─ Helpers/                  # Ui（对话框/剪贴板/文件选择）、Kit（代码式 UI 构建）
   ├─ Services/                 # HDC、设备、投屏、签名、解析、性能、工具箱、网页分享、
   │                            # 扩展服务、局域网协同、仓库、持久化、日志
   │  └─ Casting/               # UITest 协议/客户端、H.264 投屏与 Media Foundation 解码、投屏服务
   ├─ Views/                    # 10 个页面 + CastWindow + ToolboxWindow
   └─ Assets/                   # 图标、随包 hdc / jre / 签名工具与 keystore / HAP / 解密后的 so
```

## 构建

环境：.NET 8 SDK、Windows SDK 10.0.26100、Visual Studio 2022（或仅 Build Tools）。



```
cd src\HoKit.WinUI
dotnet build HoKit.WinUI.csproj -c Release -p:Platform=x64
```

产物在 `src\HoKit.WinUI\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\`，直接运行 `hdckit.exe`（自包含，无需安装 .NET 或 Windows App SDK 运行时）。首次构建会从 NuGet 还原 `Microsoft.WindowsAppSDK`、`Microsoft.Windows.SDK.BuildTools`、`System.Security.Cryptography.Pkcs`、`QRCoder`。

发布单个 exe（自包含压缩，`Assets` 外置目录保持原样）：

```
dotnet publish HoKit.WinUI.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o publish
```

`publish` 目录内为 `hdckit.exe` 与外置的 `Assets` 目录；首次运行会在 exe 同目录补齐 3 个很小的编译后 `.xbf` 资源文件。

页面自检：



```
hdckit.exe --smoke-pages
```

## 2.2.4 更新（网页分享投屏修复与补全）

* **修复网页分享点击二维码 / 按钮报错**：移除在已打开的分享 `ContentDialog` 内再次调用 `ShowDialog` 的逻辑，二维码改为分享对话框内联展开；同时修复分享对话框按钮点击时的未等待任务提醒。新增 `QRCoder` 本机离线生成二维码。

* **补全分享能力**：支持同时勾选多台正在投屏的设备进行设备组同屏（最多 3 台上墙，网页端可勾选切换并选择控制目标）；新增观看权限（完整控制 / 仅查看只读）、链接有效期（15 分钟 / 1 小时 / 8 小时 / 24 小时 / 不过期）、最大观看人数；只读模式下网页隐藏控制栏，服务端拒绝触控 / 按键 / 文字输入并返回 `control-denied`。设置页新增默认观看权限与默认有效期。

* **审批功能真正生效**：启用 “需要主机确认连接” 后，浏览器连接先收到待审批状态，桌面端弹出独立置顶审批窗口（显示来源地址、浏览器标识、设备与排队数量，高分屏自适应），可允许 / 拒绝；关闭窗口视为拒绝，超时自动拒绝；即使分享对话框已关闭也会弹窗。

* **网页端体验与稳定性**：重写响应式观看页（等待审批、被拒绝、超时、过期、断线重试状态明确；修复拒绝后自动重连死循环，以及重连失败卡在 “第 1 次” 的问题）；支持触控、滑动、返回 / 桌面 / 多任务 / 音量按键、旋转、文字输入、剪贴板粘贴回退与全屏；支持多网卡时列出全部可用局域网地址；新增 “放行防火墙” 按钮（`netsh` 添加入站规则，需管理员权限时触发 UAC）；修复粘贴按钮在网页端的默认样式异常；修正观看端正常关闭时的 WARN 日志。

* **验证**：Release 编译 0 错误；协议层与真实 Chromium（Edge Headless）联调通过：审批弹窗前置状态、允许后双设备同屏出帧、切换控制目标 / 滑动 / 按键 / 文字 / 旋转送达、同屏设备池勾选切换、仅查看隐藏控制栏、拒绝与超时拦截、断线重连上限后给出重试按钮、链接到期自动过期停止。

## 2.2.3 更新（设备连接优先协议 v2 + 单文件 exe 发布）



* **设备连接优先协议 v2**：主页连接设备卡片上的协议版本仍由 UiTest 版本判定（同时支持协议 1 / 协议 2 时显示并优先使用协议 v2）。设备连接守护进程会先尝试协议 v2（`agent_v2.so` + `localabstract:uitest_socket`），等套接字就绪并完成控制通道握手；仅当 v2 启动失败或设备不支持时才回退协议 v1（`agent_v1.so` + `tcp:8012`）。若检测到旧协议 v1 守护进程且设备支持 v2，会优先重启为 v2。**投屏（**`H264Cast.cs`**）保持 2.2.2 原样，未做任何改动。**

* **精简体积 / 单文件 exe**：发布改为自包含单文件压缩（`PublishSingleFile` + `EnableCompressionInSingleFile` + `IncludeAllContentForSelfExtract`），.NET 运行时与 Windows App SDK 原生组件全部压入 `hdckit.exe`。`Assets` 外置目录不进入 exe、不压缩，原样放在 exe 同目录；已修正单文件模式下 `Assets` 目录定位为 exe 同目录，避免出现 “搜不到设备”。首次运行会自动解包运行时到临时目录，并在 exe 同目录补齐 3 个很小的编译后 XBF 资源（WinUI 非打包应用加载要求）。

* **撤销误改投屏**：此前误把 “协议 v1/v2 优先 2” 理解成投屏协议而做的 `H264Cast.cs` 候选 so 选择改动已完整回退，经与 2.2.2 源码比对逐字节一致。

## 2.2.2 更新（移除接收投屏 + 修复扩展应用检测 + 修复 H.264 误断线）



* **移除接收投屏（Cast+）**：删除 “设备投屏” 页的 “接收投屏” 标签与全部控件、设置页的接收投屏卡片、`CastPlusService` 后台服务、启动 / 关闭钩子、mDNS 广播与 61170 信令监听、相关设置模型、新手教程 / 关于 / 诊断信息条目及 `--castplus-test` 测试入口。投屏页现在只保留 “本机投屏”。

* **修复 H.264 投屏几分钟后提示连接中断且连不上**：根因是监控循环把 “画面静止 3 秒没新帧” 当成断线，触发重连并最终杀掉 scrcpy 反复重启；静态画面编码器本来就会停帧（日志中仅收到首帧后 4 秒即被误判）。现按原版 H.264 恢复策略重写：静止不再触发重连，15 秒只请求 IDR、60 秒只标记 idle；真正的 gRPC 断开才重建连接，先调用 `onEnd` 重置服务端编码会话再开新流；建立判定改为 350ms 流稳定窗口，不再强求立刻有帧；只有设备端 scrcpy 进程确实退出才重启服务，并带 3 次失败上限与退避重试。真机静态画面 34 秒连续测试：15 个包 / 9 帧解码，仅在 15 秒记录一次 IDR 请求，全程零重连、零重启。

* **修复扩展应用检测**：旧逻辑在 `bm dump -n com.hokit.app` 后接 `grep ... | head -4`，一方面丢掉了 “com.hokit.app:” 标题行导致 “已安装” 被判为未安装，另一方面只截到前几个空的 `versionName` 字段，无法读出真实版本。现改为读取完整 `bm dump` 输出并识别包名 / 包标识，跳过空字段提取真实版本号；在已连接的 nova 15 Ultra 上实测识别为已安装、版本 1.9.0（dump 约 96 KB）。

## 2.2.0 更新



* **更名 hdckit**：窗口标题、标题栏标识、程序集 / 产品名、可执行文件 `hdckit.exe`、日志文件 `hdckit-YYYYMMDD.log`、默认输出目录 `桌面\\hdckit输出` 等统一改为 hdckit；旧数据目录自动迁移。来源于 HoKit 的 “HoKit 应用仓库”、接口域名 `hokit.sparkcove.cn`、`hokit_debug` 证书、`ho-kit.p12`、`com.hokit.app` 与 `hokit://` 配对协议保持不变。

* **界面清理**：删除 “公告与反馈” 导航项与页面；删除设置页 “启动时自动检查更新” 复选框及相关说明，只保留真正可用的常规选项。

* **蓝色按钮显示修复**：为 `HkPrimaryButton` / `HkSecondaryButton` / `HkDangerButton` 定义完整的 WinUI ControlTemplate 与 PointerOver / Pressed / Disabled 视觉状态，悬停与按下使用专门的亮色 / 深色主题色，不再回落到默认浅灰按钮底色，修复点击投屏等蓝色按钮时 “光闪 / 看不清” 的问题。

* **左上角三横杠 / 侧栏展开修复**：根因是 `NavigationView` 放在 `Grid` 的 `Auto` 列中，折叠后仍保留 `OpenPaneLength`（206）宽度，导致 52px 图标栏右侧出现约 150px 空白并把内容挤到右边。现改为 WinUI 标准用法 ——`NavigationView` 直接占满内容行，页面内容作为 `NavigationView.Content`，并为 `NavigationViewDefaultPaneBackground` / `NavigationViewExpandedPaneBackground` / `NavigationViewContentBackground` 提供与 hdckit 深色 / 浅色主题一致的画刷。截图自检验证折叠（52px 图标栏，内容紧贴其右）与展开（206px 图标 + 文字）均正常，保持原生 WinUI NavigationView 外观。

## 已验证



* Release 编译 0 错误通过。

* 已移除标题栏、侧栏、设备页、状态栏中的 “完整功能 / 全部已启用 / 已解锁” 字样，主界面只展示实际投屏路数与当前连接状态。

* 真机（nova 15 Ultra / SLY-AL00，1320×2856）验证 JPEG 与 H.264 投屏：H.264 走 Media Foundation `MF_LOW_LATENCY` 硬解、NV12→BGRA SSSE3 SIMD 转换与 UI 线程按刷新节拍渲染，连续 360 帧解码 / 渲染零丢帧；触摸点击与底部上滑手势均通过 UITest 通道实测生效。

* H.264 SETTINGS ACK 修复后完成 75 秒连续流实测：跨过原 57–60 秒 `GOAWAY(settings_timeout)` 阈值，未再断流（测试结束前 state=streaming）。网页分享实测 `/api/info`、首页 HTML 正常返回，H.264 会话可产出缩放 JPEG 帧（187 KB）并进入 WebShare 帧通道。

* 应用仓库接口实测：真实 API 返回 810 个应用，分页、关键词与分类查询解析正常（如查询 `dsh`+ 开发分类返回 6 条）。

* 电脑端 PCM 播放器实测通过 winmm `waveOut` 打开 48kHz/2ch/16bit 输出并成功提交 46080 字节（静音模式自检，无丢弃）。

* 真机实测剪贴板服务：`SupportsAsync=True`，写入中文测试文本后 `get-pastedata` 回读完全一致（`match=True`），并恢复原剪贴板内容。

* 真机实测仓库自动签名（`--auto-sign-test`）：华为账号登录态恢复成功，从华为服务器拉取调试证书与 Profile、完成重签名与签名校验，`HAP_STORE_2.3.13.hap`（41.7 MB）2.8 秒生成已签名产物。

* 真机实测直接输入：投屏窗口自动聚焦隐藏捕获框，输入 `XY`、`中文` 两段文字后手机设置搜索框依次追加为 `XY中文`（UITest `Driver.inputText` 单段延迟约 0.1–0.2 秒）；测试后已把搜索框恢复为原内容。

* 真机实测 H.264 修复版启动（auto 模式）：优先使用上次稳定版本 `screencopy_v2_1.5.so`，计划显示 “第 1/2 次，等待首帧 7500ms”，约 1.6 秒收到首帧并成功渲染。

## 已知限制（如实说明）



* 华为云重签依赖已登录且凭据有效的华为开发者账号，目标设备 UDID 需已注册或可被云端自动注册；未登录时 “下载并安装” 会提示先登录，不再生成本地证书链兜底。

* 剪贴板写入 / 读取通过设备 `testhelper get-pastedata / set-pastedata` 与 `uinput -K` 实现，已在真机确认命令可用；发送文字时需目标输入框处于可输入状态。

* 与手机端原版 HoKit 的局域网同步（39480/39481 WebSocket）协议不同，当前剪贴板同步的手机侧通过 HDC 桥接完成；局域网配对仍使用 45888/45889 自研协议。

* 音频转发依赖手机端扩展 `com.hokit.app`：首次开启时系统会弹出录屏 / 屏幕隐私授权，程序会自动定位并点击 “允许”；若系统版本弹窗结构不同而未自动确认，请在手机上手动点击允许。

* 应用仓库中的 GitHub 直连在部分网络环境可能失败，此时会自动尝试内置镜像；若全部镜像不可用会给出明确错误提示。

* 应用解析页中的 “应用改包” 标签页目前为占位说明，未实现重打包。

* 按修改指南移除原版广告、联网更新检查、自动检查更新按钮与关于弹窗。