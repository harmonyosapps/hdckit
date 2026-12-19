using System.Text;
using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace HoKit.WinUI.Views;

public sealed class GuidePage : Page
{
    public GuidePage()
    {
        var root = new StackPanel { Spacing = 12 };
        root.Children.Add(Kit.Row(10, Kit.Title("新手教程"), Kit.Pill("5 分钟上手 hdckit")));
        root.Children.Add(Kit.Cap("hdckit 是面向 HarmonyOS 设备的桌面工具集：投屏与反控、网页分享、扩展输入法/音频、应用解析与重签名、性能监控、跨端协同。本教程帮助你快速完成第一次连接与投屏。"));

        root.Children.Add(StepCard("1", "连接设备", new[]
        {
            "USB 连接：用数据线连接 HarmonyOS 设备，在手机弹窗中允许“USB 调试”，工作台「设备投屏」会自动发现设备并读取型号、系统版本、屏幕分辨率与电量。",
            "无线连接：在设备上开启“无线调试”（开发者选项），点击设备页的“无线调试…”，输入设备上显示的 IP 地址与端口，点击“连接”。连接历史会自动保存。",
            "设备卡片会显示：型号、系统版本、软件版本、ABI、API 版本、屏幕、电量、UITest 版本、Wi‑Fi IP 与连接方式。"
        }));
        root.Children.Add(StepCard("2", "打开投屏（本机投屏）", new[]
        {
            "在设备卡片上点击「▶ 投屏」。首次投屏会自动向设备推送投屏组件（agent.so / scrcpy_server.so）并启动 UITest 守护进程，需要几秒钟。",
            "默认使用推荐参数：JPEG 模式兼容性最好；H.264 模式（scrcpy + gRPC 流）帧率更高、延迟更低，使用 Windows Media Foundation 硬件解码。可在投屏窗口右侧「设置」中切换模式、帧率（最高 120fps）、码率（最高 30Mbps）、缩放（最高 1.0）与 so 版本。",
            "投屏画面支持直接触摸反控（点击 = 触摸，按住拖动 = 滑动）；右侧工具栏提供旋转、亮屏、主页、返回、最近任务、音量、静音、键盘输入栏、鼠标模式、按键面板、UIViewer、截屏、录屏、扩展控制台与设置。",
            "鼠标模式：指针移动 = 悬停（MouseMove），左键按下并拖动 = 左键拖动（ButtonLeftDown + ButtonLeftMove），松开完成点击；滚轮发送 AxisUp/AxisDown。",
            "键盘快捷键：投屏窗口聚焦时，字母 A–Z、数字 0–9、回车、退格、Esc、Tab、空格、方向键会直接映射为 HarmonyOS 按键事件；中文和英文都可以直接在投屏窗口打字输入，无需打开输入框。"
        }));
        root.Children.Add(StepCard("3", "网页分享（浏览器观看与反控）", new[]
        {
            "先为至少一台设备打开投屏，然后在设备卡片点击「网页分享」。设置分组名称、最大观看人数与是否需要审批，点击「启动网页分享」。",
            "把生成的分享链接（含访问令牌）发给同一局域网内的电脑或手机，浏览器打开即可实时观看；页面内置触摸板可点击、拖动、滑动，以及返回 / 主页 / 最近任务 / 电源 / 音量 / 旋转 / 文字发送按钮。",
            "有观看者请求时可在分享窗口审批（允许 / 拒绝），并可随时踢出观看者或停止分享。"
        }));
        root.Children.Add(StepCard("4", "扩展服务（完整输入法与音频回传）", new[]
        {
            "扩展服务由随包的移动端应用 hokit.hap 提供。在设备卡片点击「扩展服务」或投屏窗口右侧「扩展」，先点击「安装扩展应用」自动安装并授权。",
            "点击「启动输入法服务」后可通过输入框向设备发送任意文字（支持中文），并发送快捷指令；输入法服务通过 hdc rport 转发到设备端口 9959。",
            "点击「开启音频回传」可接收设备回传的 PCM 音频流（ASTR 头，端口 9960），用于统计与后续处理。"
        }));
        root.Children.Add(StepCard("5", "工具箱", new[]
        {
            "终端：交互式 hdc shell，会话保持，适合连续执行命令。",
            "快捷命令：按分类整理好的常用命令（属性查询、包管理、性能、日志、网络、文件），危险命令会二次确认。",
            "文件管理：浏览设备目录、上传/下载、新建文件夹、重命名、删除、在线编辑文本文件（先下载到本地编辑再回传）。",
            "应用管理：列出已安装应用，支持搜索、显示系统应用、启动、停止、查看详情、卸载与安装 HAP。",
            "日志：实时抓取 hilog，支持按级别、TAG、关键字过滤与导出。",
            "媒体：扫描设备中的图片 / 视频 / 音频并下载到本地打开。"
        }));
        root.Children.Add(StepCard("6", "应用解析与安全审计", new[]
        {
            "进入「应用解析」，选择或直接拖入 .hap / .app / .hsp 文件。解析器会展示：应用名称、包名、版本、API 等级、设备类型、模块与 Ability、权限清单（含受限权限与 ACL）、签名 Profile 与证书链、安全审计评分、文件树、原生库与资源信息。",
            "可复制文本报告、导出 JSON 报告，或一键发送到「应用重签名」。",
            "「应用改包」标签页目前显示“改包功能开发中”，与原版保持一致。"
        }));
        root.Children.Add(StepCard("7", "应用重签名与一键签装", new[]
        {
            "「应用重签名」支持 .hap / .hsp / .app。默认为华为云证书模式：登录华为账号后从华为服务器获取调试证书、自动注册在线调试设备并申请调试 Profile，再由随包 hap-sign-tool 本地完成签名；也可切换为外部证书模式，导入 .p7b 授权文件与 .cer 应用证书，并可指定 .p12 密钥库、别名与密码（默认使用随包 ho-kit.p12 / hokit / hokit9527）。",
            "支持设置输出路径、覆盖包名，以及是否重签名代码段与签名后校验。",
            "「一键签装」自动从华为服务器获取证书与 Profile，重签名后通过 hdc 安装到所选设备。",
            "「证书与授权文件信息」可检查 .p7b / .cer / .hap 的证书主题、颁发者、有效期、序列号、指纹与 Profile 字段。",
            "「应用仓库」点击「下载并安装」时会自动下载、校验并完成华为云端自动签名，随后安装到所选设备。"
        }));
        root.Children.Add(StepCard("8", "性能监控", new[]
        {
            "选择设备并刷新应用列表，选取要监控的应用（或系统整体）与采样间隔，点击「开始监控」。",
            "实时展示 FPS、CPU（应用 + 其他）、内存（PSS / RSS）、电量、温度、电流与网络上下行，并绘制 6 张实时曲线；支持暂停、清空、导出 CSV。",
            "FPS 需要设备端帧统计支持，部分设备可能显示为 0。"
        }));
        root.Children.Add(StepCard("9", "跨端协同（剪贴板与暂存架）", new[]
        {
            "进入「跨端协同」，服务启动后同一局域网的 hdckit 设备会自动出现在“附近设备”列表中（UDP 45888 发现，服务端口 45889）。",
            "在一台设备上点击「生成配对码」，在另一台设备输入 6 位配对码或粘贴 hokit://pair?... 配对链接完成配对。",
            "配对后可双向同步剪贴板文本与暂存架内容；同时会通过 HDC 与当前连接的手机双向同步剪贴板（无需配对），并可在设备扩展服务中发送文字到手机当前输入框。"
        }));
        root.Children.Add(StepCard("10", "常见问题", new[]
        {
            "找不到设备：确认 USB 调试已允许，或使用无线调试连接；可点击“刷新设备”，或退出时自动清理 hdc 服务后重试。",
            "投屏黑屏 / 首帧很慢：首次投屏需要推送 SO 并启动服务，通常数秒；JPEG 模式兼容性最好；若 H.264 模式异常请在投屏设置切回 JPEG。",
            "重签名后无法安装：请确认已登录华为账号、当前设备已连接且已注册为调试设备，并确认所选包未被设备上的同包名应用以其他签名占用（必要时先卸载旧版本）。",
            "日志位置：设置 / 关于页面可打开日志目录，排查问题时可复制诊断信息。"
        }));
        root.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("功能与参数"),
            Kit.InfoGrid(("版本", "WinUI 3 原生版"), ("最高帧率", CapabilityService.Current.MaxFps + " fps"), ("最高码率", (CapabilityService.Current.MaxBitrate / 1_000_000) + " Mbps"), ("最大画面缩放", CapabilityService.Current.MaxScale.ToString("0.##")), ("并发投屏会话", CapabilityService.Current.MaxSessions + " 路"), ("输入法输入", "支持"), ("音频回传", "支持"), ("网页投屏", "支持"), ("缓存过期", "false（不阻断）")))));
        Content = Kit.Scroll(root);
    }

    private static Border StepCard(string no, string title, IEnumerable<string> lines)
    {
        var col = new StackPanel { Spacing = 6 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = Kit.B("HkAccent"), Child = new TextBlock { Text = no, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255)), FontWeight = Microsoft.UI.Text.FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 } });
        head.Children.Add(Kit.Section(title));
        col.Children.Add(head);
        foreach (var l in lines)
        {
            var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) } }, ColumnSpacing = 6 };
            row.Children.Add(new TextBlock { Text = "•", Foreground = Kit.B("HkAccent"), FontSize = 13 });
            var tb = Kit.Body(l); Grid.SetColumn(tb, 1); row.Children.Add(tb);
            col.Children.Add(row);
        }
        return Kit.Card(col);
    }
}

public sealed class AboutPage : Page
{
    public AboutPage()
    {
        var caps = CapabilityService.Current;
        var root = new StackPanel { Spacing = 12 };
        var head = new Grid { ColumnSpacing = 14 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        try
        {
            if (File.Exists(ToolLocator.LogoPath))
                head.Children.Add(new Image { Source = new BitmapImage(new Uri(ToolLocator.LogoPath)), Width = 72, Height = 72, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform });
        }
        catch { }
        var title = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(Kit.Row(8, new TextBlock { Text = "hdckit", FontSize = 30, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = Kit.B("HkText") }, Kit.Pill("v2.2.3"), Kit.Pill("WinUI 3 原生重写版", "#22C55E", "#163A23")));
        title.Children.Add(Kit.Cap("HarmonyOS 设备投屏与工具箱 · 原生 C# / WinUI 3 · .NET 8 · x64 · Microsoft.WindowsAppSDK 1.8"));
        title.Children.Add(Kit.Body("在原版 HoKit v2.1.2（Electron + Vue）的功能基础上完整重写为原生 WinUI 3 桌面程序：保留核心设备投屏与工具能力。"));
        Grid.SetColumn(title, 1); head.Children.Add(title);
        root.Children.Add(Kit.Card(head));

        root.Children.Add(Kit.Card(Kit.Col(8, Kit.Section("功能与能力"),
            Kit.InfoGrid(("版本", "WinUI 3 原生版"), ("最高帧率", caps.MaxFps + " fps"), ("最高码率", (caps.MaxBitrate / 1_000_000) + " Mbps（" + caps.MaxBitrate + " bps）"),
                ("最大缩放", caps.MaxScale.ToString("0.##")), ("并发投屏会话", caps.MaxSessions + " 路"), ("输入法输入 FullIme", caps.EnableFullIme ? "支持" : "关闭"),
                ("音频回传 Audio", caps.EnableAudio ? "支持" : "关闭"), ("网页投屏 WebCasting", caps.EnableWebCasting ? "支持" : "关闭"), ("缓存过期 CacheExpired", caps.CacheExpired ? "true" : "false（不限制）")),
            Kit.Cap("最高帧率、码率、缩放与会话数固定如下。"))));

        var features = new List<string>
        {
            "• 设备投屏：USB / 无线调试自动发现；JPEG（UITest）与 H.264（scrcpy + gRPC，Media Foundation 硬解）双模式；触摸 / 鼠标模式反控；按键与文字输入；旋转 / 亮屏 / 音量 / Home / Back / 最近任务；UIViewer 布局树；截屏；MJPEG 录屏；扩展控制台。",
            "• 网页分享：内置 HTTP + WebSocket 服务器，浏览器实时观看与触控、审批 / 踢出、多设备分组。",
            "• 跨端协同：局域网发现、6 位配对码 / 配对链接、剪贴板与暂存架同步；已连接手机通过 HDC 双向同步剪贴板。",
            "• 应用仓库：对接 HoKit 应用仓库，支持搜索 / 分类 / 排序 / 分页、下载校验、自动签名并安装、送解析或重签。",
            "• 应用解析：HAP / APP / HSP 模块、权限、资源、签名 Profile 与证书链、安全审计评分、文件树、报告导出。",
            "• 应用重签名：华为云端证书自动获取证书 / 调试设备 / Profile，外部证书导入，HAP / HSP / APP 支持，一键签装、证书与授权文件检查。",
            "• 工具箱：终端、快捷命令、文件管理、应用管理、hilog 实时日志、媒体扫描下载。",
            "• 性能监控：CPU、内存、FPS、电量、温度、电流、网络实时曲线与 CSV 导出。",
            "• 设置 / 新手教程 / 关于。"
        };
        root.Children.Add(Kit.Card(Kit.Col(6, new UIElement[] { Kit.Section("功能清单") }.Concat(features.Select(f => (UIElement)Kit.Body(f))).ToArray())));

        root.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("运行环境与路径"),
            Kit.InfoGrid(("程序目录", ToolLocator.BaseDir), ("数据目录", ToolLocator.DataDir), ("日志目录", ToolLocator.LogDir), ("工作目录", ToolLocator.WorkspaceDir),
                ("输出目录", ToolLocator.DefaultOutputDir), ("下载目录", ToolLocator.DefaultDownloadDir), ("HDC", ToolLocator.HdcPath), ("Java", ToolLocator.JavaExe),
                ("签名工具", ToolLocator.HapSignTool), ("移动端扩展", ToolLocator.MobileHap), ("明文 SO 目录", ToolLocator.SoRoot)),
            Kit.WrapRow(6,
                Kit.Btn("打开数据目录", () => Ui.OpenFolder(ToolLocator.DataDir)),
                Kit.Btn("打开日志目录", () => Ui.OpenFolder(ToolLocator.LogDir)),
                Kit.Btn("打开输出目录", () => Ui.OpenFolder(ToolLocator.DefaultOutputDir)),
                Kit.Btn("复制诊断信息", () => { Ui.CopyText(AboutPage.BuildDiagnostics()); Ui.Success("诊断信息已复制"); }),
                Kit.Btn("检查组件完整性…", async () => await CheckComponentsAsync())))));

        root.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("与原版的差异及已知限制"),
            Kit.Body("1. 按原版修改指南要求，不包含原版的广告、自动更新、开发者支持与关于弹窗等内容；关于页改为展示版本、功能配置与运行环境。"),
            Kit.Body("2. 华为账号登录、从华为服务器获取证书 / 调试设备 / 调试 Profile 与云端重签流程已按原版实现；此外保留外部证书文件导入模式。"),
            Kit.Body("3. 应用仓库：已对接 HoKit 服务端 app-catalog 真实接口，并支持本地 HAP 安装。"),
            Kit.Body("4. H.264 投屏与 JPEG 投屏、签名、解析等协议路径按原版实现，具体设备上的表现取决于设备系统版本与调试权限。"))));

        root.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("致谢与声明"),
            Kit.Cap("本程序为原版 HoKit v2.1.2 的独立原生 WinUI 3 重写实现，内置随包分发的 hdc、精简 JRE、hap-sign-tool 与应用打包工具及移动端扩展应用，仅用于设备调试与个人学习研究，请遵守当地法律法规与设备厂商条款。"))));

        Content = Kit.Scroll(root);
    }

    public static string BuildDiagnostics()
    {
        var sb = new StringBuilder();
        var caps = CapabilityService.Current;
        sb.AppendLine("=== hdckit 诊断信息 ===");
        sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("版本：hdckit v2.2.3 WinUI 3 原生重写版（x64）");
        sb.AppendLine("OS：" + Environment.OSVersion + " | .NET " + Environment.Version + " | 64位=" + Environment.Is64BitOperatingSystem);
        sb.AppendLine($"功能：{caps.Tier} | fps {caps.MaxFps} | bitrate {caps.MaxBitrate / 1_000_000}Mbps | scale {caps.MaxScale} | sessions {caps.MaxSessions} | FullIme {caps.EnableFullIme} | Audio {caps.EnableAudio} | WebCasting {caps.EnableWebCasting} | cacheExpired {caps.CacheExpired}");
        sb.AppendLine("HDC：" + ToolLocator.HdcPath + " 存在=" + File.Exists(ToolLocator.HdcPath) + " 版本=" + DeviceService.Shared.HdcVersion);
        sb.AppendLine("JAVA：" + ToolLocator.JavaExe + " 存在=" + File.Exists(ToolLocator.JavaExe));
        sb.AppendLine("hap-sign-tool：" + File.Exists(ToolLocator.HapSignTool) + " | app_packing_tool：" + File.Exists(ToolLocator.PackingTool));
        sb.AppendLine("移动端扩展 hokit.hap：" + File.Exists(ToolLocator.MobileHap) + " | SO 目录文件数：" + (Directory.Exists(ToolLocator.SoRoot) ? Directory.GetFiles(ToolLocator.SoRoot, "*", SearchOption.AllDirectories).Length : 0));
        sb.AppendLine("数据目录：" + ToolLocator.DataDir);
        sb.AppendLine("日志目录：" + ToolLocator.LogDir);
        sb.AppendLine("设备列表：");
        foreach (var d in DeviceService.Shared.Devices) sb.AppendLine($"  - {d.Serial} | {d.State} | {(d.IsWifi ? "WiFi" : "USB")} | {d.Details.Model} | HarmonyOS {d.Details.OsVersion} | API {d.Details.ApiVersion} | proto {d.Details.ProtocolVersion} | screen {d.Details.ScreenWidth}x{d.Details.ScreenHeight}");
        sb.AppendLine("活动投屏数：" + CastingService.Shared.ActiveCount);
        return sb.ToString();
    }

    private async Task CheckComponentsAsync()
    {
        var sb = new StringBuilder();
        void Check(string name, string path, bool isDir = false)
        {
            bool ok = isDir ? Directory.Exists(path) : File.Exists(path);
            sb.AppendLine($"{(ok ? "✓" : "✗")} {name}：{path}");
            if (isDir && ok) sb.AppendLine($"    文件数：{Directory.GetFiles(path, "*", SearchOption.AllDirectories).Length}");
        }
        Check("hdc", ToolLocator.HdcPath);
        Check("Java (JRE)", ToolLocator.JavaExe);
        Check("hap-sign-tool", ToolLocator.HapSignTool);
        Check("app_packing_tool", ToolLocator.PackingTool);
        Check("app_unpacking_tool", ToolLocator.UnpackingTool);
        Check("随包 keystore", ToolLocator.KeystorePath);
        Check("移动端扩展 hokit.hap", ToolLocator.MobileHap);
        Check("投屏 SO 目录", ToolLocator.SoRoot, true);
        Check("程序图标", ToolLocator.IconPath);
        sb.AppendLine();
        sb.AppendLine("云端签名缓存：" + Path.Combine(ToolLocator.DataDir, "signing"));
        await Kit.ShowDialog("组件完整性检查", new TextBox { Text = sb.ToString(), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, Height = 420, Width = 640 }, "关闭", width: 680);
    }
}