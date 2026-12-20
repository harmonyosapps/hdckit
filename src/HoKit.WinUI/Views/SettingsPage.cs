using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HoKit.WinUI.Views;

public sealed class SettingsPage : Page
{
    private TextBox _downloadDir = null!, _outputDir = null!, _hdcPath = null!, _captureDir = null!, _synergyName = null!;
    private ComboBox _theme = null!, _openTarget = null!, _region = null!, _castMode = null!, _soVersion = null!, _wheelDir = null!, _logLevel = null!, _webPermission = null!, _webExpiry = null!;
    private TextBox _castFps = null!, _castBitrate = null!, _castScale = null!, _webMax = null!, _webPort = null!, _webTimeout = null!, _syncPort = null!;
    private CheckBox _cleanupHdc = null!, _minimizeTray = null!, _mouseDefault = null!, _webApproval = null!, _clipSync = null!, _boundsRemember = null!, _recordAudio = null!, _startMinimized = null!, _alwaysOnTop = null!, _forceRepush = null!;
    private TextBlock _status = null!;

    public SettingsPage()
    {
        LoadFromSettings();
        CheckBox Chk(string text) => new CheckBox { Content = text, Foreground = Kit.B("HkText") };
        _mouseDefault = Chk("默认启用鼠标模式");
        _boundsRemember = Chk("记住控件位置缓存");
        _recordAudio = Chk("录屏包含音频");
        _forceRepush = Chk("每次强制重新推送 so");
        _webApproval = Chk("观看网页投屏需要本机审批");
        _startMinimized = Chk("启动时最小化");
        _alwaysOnTop = Chk("窗口置顶");
        _minimizeTray = Chk("关闭时最小化到托盘");
        _cleanupHdc = Chk("退出时清理 HDC 服务");
        var root = new StackPanel { Spacing = 12 };
        root.Children.Add(Kit.Row(10, Kit.Title("设置"), Kit.Pill("保存后立即生效")));
        root.Children.Add(Kit.Cap("设置保存在 %LOCALAPPDATA%\\hdckit\\settings.json。功能上限（帧率 / 码率 / 缩放 / 会话数）固定生效，不允许设得更高。"));

        // 外观
        _theme = Kit.Combo(new[] { "深色（默认）", "浅色", "跟随系统" }, 0);
        _logLevel = Kit.Combo(new[] { "info", "debug", "warn", "error" }, 0);
        root.Children.Add(Kit.Card(Kit.Col(8, Kit.Section("外观与常规"),
            Kit.WrapRow(12, Kit.Col(2, Kit.Cap("主题"), _theme), Kit.Col(2, Kit.Cap("日志级别"), _logLevel)),
            Kit.WrapRow(10, _startMinimized, _alwaysOnTop, _minimizeTray, _cleanupHdc),
            Kit.Cap("常规选项：启动时最小化、窗口置顶、关闭时最小化到托盘、退出时清理 HDC 服务。"))));

        // 文件与路径
        _openTarget = Kit.Combo(new[] { "应用解析", "应用重签名", "一键签装" }, 0);
        _downloadDir = Kit.Input("", "留空使用系统下载目录"); _downloadDir.Width = 440;
        _outputDir = Kit.Input("", "留空使用 桌面\\hdckit输出"); _outputDir.Width = 440;
        _hdcPath = Kit.Input("", "留空使用随包 hdc.exe"); _hdcPath.Width = 440;
        _region = Kit.Combo(new[] { "中国 (cn)", "全球 (global)" }, 0);
        root.Children.Add(Kit.Card(Kit.Col(8, Kit.Section("文件关联与路径"),
            Kit.WrapRow(12, Kit.Col(2, Kit.Cap("双击 / 打开 HAP 文件时默认进入"), _openTarget), Kit.Col(2, Kit.Cap("区域"), _region)),
            Kit.Cap("下载目录"), Kit.Row(8, _downloadDir, Kit.Btn("选择…", async () => { var p = await Ui.PickFolderAsync(Ui.Hwnd); if (p != null) _downloadDir.Text = p; })),
            Kit.Cap("输出目录（重签名 / 报告）"), Kit.Row(8, _outputDir, Kit.Btn("选择…", async () => { var p = await Ui.PickFolderAsync(Ui.Hwnd); if (p != null) _outputDir.Text = p; })),
            Kit.Cap("自定义 HDC 路径（留空使用随包版本）"), Kit.Row(8, _hdcPath, Kit.Btn("选择 hdc.exe…", async () => { var p = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".exe" }); if (p != null) _hdcPath.Text = p; })),
            Kit.WrapRow(6, Kit.Btn("打开数据目录", () => Ui.OpenFolder(ToolLocator.DataDir)), Kit.Btn("打开下载目录", () => Ui.OpenFolder(ToolLocator.DefaultDownloadDir)), Kit.Btn("打开输出目录", () => Ui.OpenFolder(ToolLocator.DefaultOutputDir)), Kit.Btn("打开日志目录", () => Ui.OpenFolder(ToolLocator.LogDir))))));

        // 投屏默认设置
        var caps = CapabilityService.Current;
        _castMode = Kit.Combo(new[] { "JPEG 流（UITest，兼容性最好）", "H.264 硬解（scrcpy + gRPC）" }, 0);
        _castFps = Kit.Input(caps.MaxFps.ToString(), $"1-{caps.MaxFps}"); _castFps.Width = 90;
        _castBitrate = Kit.Input((caps.MaxBitrate / 1_000_000).ToString(), $"1-{caps.MaxBitrate / 1_000_000}"); _castBitrate.Width = 90;
        _castScale = Kit.Input(caps.MaxScale.ToString("0.##"), "0.1-1.0"); _castScale.Width = 90;
        _soVersion = Kit.Combo(new[] { "auto（自动适配）", "v1", "v2" }, 0);
        _captureDir = Kit.Input("", "留空使用 图片\\hdckit"); _captureDir.Width = 440;
        _wheelDir = Kit.Combo(new[] { "向下滚动 = 内容向下（默认）", "向下滚动 = 内容向上（反向）" }, 0);
        root.Children.Add(Kit.Card(Kit.Col(8, Kit.Section("投屏默认参数"),
            Kit.Cap($"当前功能上限：{caps.MaxFps} fps · {caps.MaxBitrate / 1_000_000} Mbps · 缩放 {caps.MaxScale:0.##} · {caps.MaxSessions} 路会话"),
            Kit.WrapRow(12, Kit.Col(2, Kit.Cap("默认编码模式"), _castMode), Kit.Col(2, Kit.Cap("默认帧率 (fps)"), _castFps), Kit.Col(2, Kit.Cap("默认码率 (Mbps)"), _castBitrate), Kit.Col(2, Kit.Cap("默认缩放"), _castScale)),
            Kit.WrapRow(12, Kit.Col(2, Kit.Cap("scrcpy so 版本"), _soVersion), Kit.Col(2, Kit.Cap("滚轮方向"), _wheelDir)),
            Kit.Cap("截图 / 录屏保存目录"), Kit.Row(8, _captureDir, Kit.Btn("选择…", async () => { var p = await Ui.PickFolderAsync(Ui.Hwnd); if (p != null) _captureDir.Text = p; })),
            Kit.WrapRow(10, _mouseDefault, _boundsRemember, _recordAudio, _forceRepush),
            Kit.Cap("提示：单个设备在投屏窗口“设置”中保存的参数优先于这里的默认值。"))));

        // 网页分享
        _webMax = Kit.Input("32", "1-100"); _webMax.Width = 90;
        _webPort = Kit.Input("0", "0 = 自动分配"); _webPort.Width = 120;
        _webTimeout = Kit.Input("60", "秒"); _webTimeout.Width = 90;
        _webPermission = Kit.Combo(new[] { "完整控制（可触控、按键、输入）", "仅查看（只读）" }, 0);
        _webExpiry = Kit.Combo(new[] { "15 分钟", "1 小时", "8 小时", "24 小时", "不过期" }, 2);
        root.Children.Add(Kit.Card(Kit.Col(8, Kit.Section("网页分享（WebCasting）"),
            Kit.Cap($"网页投屏已启用，最大观看人数上限 {caps.MaxSessions}。"),
            Kit.WrapRow(10, _webApproval),
            Kit.WrapRow(12, Kit.Col(2, Kit.Cap("默认观看权限"), _webPermission), Kit.Col(2, Kit.Cap("默认链接有效期"), _webExpiry)),
            Kit.WrapRow(12, Kit.Col(2, Kit.Cap("最大观看人数"), _webMax), Kit.Col(2, Kit.Cap("服务端口（0 自动）"), _webPort), Kit.Col(2, Kit.Cap("审批超时（秒）"), _webTimeout)))));

        // 跨端协同
        _synergyName = Kit.Input("", "留空使用电脑名称"); _synergyName.Width = 240;
        _syncPort = Kit.Input("45889", "服务端口"); _syncPort.Width = 100;
        _clipSync = new CheckBox { Content = "自动同步系统剪贴板（打开跨端协同页面时生效）", Foreground = Kit.B("HkText") };
        root.Children.Add(Kit.Card(Kit.Col(8, Kit.Section("跨端协同"),
            Kit.WrapRow(12, Kit.Col(2, Kit.Cap("本机显示名称"), _synergyName), Kit.Col(2, Kit.Cap("发现端口 / 服务端口（固定）"), Kit.Input("45888 / 45889", "", false).With(width: 140))),
            Kit.Cap("服务端口在 45889 被占用时会自动改用随机端口；建议在防火墙中放行 UDP 45888 与 TCP 45889 以便局域网内其他设备发现。"),
            _clipSync)));

        root.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("已启用能力"),
            Kit.Cap("以下能力全部启用且不可关闭："),
            Kit.InfoGrid(("模式", caps.Tier + "（固定）"), ("最高帧率", caps.MaxFps + " fps"), ("最高码率", (caps.MaxBitrate / 1_000_000) + " Mbps"), ("最大缩放", caps.MaxScale.ToString("0.##")), ("最大会话", caps.MaxSessions + " 路"), ("FullIme / Audio / WebCasting", "全部启用"), ("CacheExpired", "false")))));

        _status = Kit.Cap("修改后点击“保存设置”。");
        root.Children.Add(Kit.Card(Kit.WrapRow(8,
            Kit.Primary("保存设置", async () => await SaveAsync()),
            Kit.Btn("恢复默认设置", async () =>
            {
                if (!await Kit.Confirm("恢复默认设置", "将把全部设置恢复为默认值（不会删除日志与已下载文件）。是否继续？", "恢复默认")) return;
                SettingsService.Current.Update(s =>
                {
                    var keepW = s.MainWindowWidth; var keepH = s.MainWindowHeight;
                    var fresh = new AppSettings { MainWindowWidth = keepW, MainWindowHeight = keepH };
                    typeof(AppSettings).GetProperties().Where(p => p.CanWrite && p.Name != "MainWindowWidth" && p.Name != "MainWindowHeight").ToList().ForEach(p => p.SetValue(s, p.GetValue(fresh)));
                });
                LoadFromSettings();
                ApplyTheme();
                _status.Text = "已恢复默认设置。";
                Ui.Success("已恢复默认设置");
            }),
            Kit.Btn("重新载入", () => { SettingsService.Current.Load(); LoadFromSettings(); _status.Text = "已从磁盘重新载入设置。"; }),
            Kit.Btn("打开设置文件位置", () => Ui.OpenFolder(ToolLocator.DataDir)),
            _status)));

        LoadFromSettings();
        Content = Kit.Scroll(root);
    }

    private void LoadFromSettings()
    {
        var s = SettingsService.Current.Settings;
        if (_theme == null) return;
        _theme.SelectedIndex = s.Theme switch { "Light" => 1, "System" => 2, _ => 0 };
        _logLevel.SelectedIndex = s.LogLevel switch { "debug" => 1, "warn" => 2, "error" => 3, _ => 0 };
        _openTarget.SelectedIndex = s.HapOpenTarget switch { "signing" => 1, "quicksign" => 2, _ => 0 };
        _region.SelectedIndex = s.Region == "global" ? 1 : 0;
        _downloadDir.Text = s.DownloadDir; _outputDir.Text = s.OutputDir; _hdcPath.Text = s.HdcPath;
        _castMode.SelectedIndex = s.Casting.DefaultMode == "h264" ? 1 : 0;
        _castFps.Text = s.Casting.DefaultMode == "" ? "120" : CapabilityService.Current.MaxFps.ToString();
        _castBitrate.Text = (CapabilityService.Current.MaxBitrate / 1_000_000).ToString();
        _castScale.Text = CapabilityService.Current.MaxScale.ToString("0.##");
        _soVersion.SelectedIndex = s.Casting.ScrcpySoVersion == "v2" ? 2 : s.Casting.ScrcpySoVersion == "v1" ? 1 : 0;
        _captureDir.Text = s.Casting.CaptureDir;
        _wheelDir.SelectedIndex = s.Casting.WheelDirection < 0 ? 1 : 0;
        _mouseDefault.IsChecked = s.Casting.MouseModeDefault; _boundsRemember.IsChecked = s.Casting.BoundsRemember; _recordAudio.IsChecked = s.Casting.RecordAudio; _forceRepush.IsChecked = s.Casting.ForceRepushSo;
        _webApproval.IsChecked = s.WebCasting.RequireApproval; _webMax.Text = s.WebCasting.MaxViewers.ToString(); _webPort.Text = s.WebCasting.Port.ToString(); _webTimeout.Text = s.WebCasting.ApprovalTimeoutSec.ToString();
        _webPermission.SelectedIndex = s.WebCasting.AllowControl ? 0 : 1;
        _webExpiry.SelectedIndex = s.WebCasting.DefaultExpiresHours switch { 0 => 4, <= 0.5 => 0, <= 1.5 => 1, <= 12 => 2, <= 48 => 3, _ => 4 };
        _synergyName.Text = s.SynergyPcName; _syncPort.Text = "45889"; _clipSync.IsChecked = s.ClipboardSyncEnabled;
        _cleanupHdc.IsChecked = s.CleanupHdcOnExit; _minimizeTray.IsChecked = s.MinimizeToTray; _startMinimized.IsChecked = s.StartMinimized; _alwaysOnTop.IsChecked = s.AlwaysOnTop;
    }

    private async Task SaveAsync()
    {
        try
        {
            var caps = CapabilityService.Current;
            int fps = Math.Clamp(int.TryParse(_castFps.Text, out var f) ? f : caps.MaxFps, 1, caps.MaxFps);
            int bitrate = Math.Clamp(int.TryParse(_castBitrate.Text, out var b) ? b : (int)(caps.MaxBitrate / 1_000_000), 1, (int)(caps.MaxBitrate / 1_000_000));
            double scale = Math.Clamp(double.TryParse(_castScale.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sc) ? sc : caps.MaxScale, 0.1, caps.MaxScale);
            int webMax = Math.Clamp(int.TryParse(_webMax.Text, out var wm) ? wm : 32, 1, caps.MaxSessions);
            int webPort = Math.Clamp(int.TryParse(_webPort.Text, out var wp) ? wp : 0, 0, 65535);
            int webTimeout = Math.Clamp(int.TryParse(_webTimeout.Text, out var wt) ? wt : 60, 5, 600);
            double[] webExpiryValues = { 0.25, 1, 8, 24, 0 };
            double webExpiry = webExpiryValues[Math.Clamp(_webExpiry.SelectedIndex, 0, webExpiryValues.Length - 1)];
            var s = SettingsService.Current.Settings;
            SettingsService.Current.Update(x =>
            {
                x.Theme = _theme.SelectedIndex switch { 1 => "Light", 2 => "System", _ => "Dark" };
                x.LogLevel = _logLevel.SelectedIndex switch { 1 => "debug", 2 => "warn", 3 => "error", _ => "info" };
                x.HapOpenTarget = _openTarget.SelectedIndex switch { 1 => "signing", 2 => "quicksign", _ => "inspect" };
                x.Region = _region.SelectedIndex == 1 ? "global" : "cn";
                x.DownloadDir = _downloadDir.Text.Trim(); x.OutputDir = _outputDir.Text.Trim(); x.HdcPath = _hdcPath.Text.Trim();
                x.Casting.DefaultMode = _castMode.SelectedIndex == 1 ? "h264" : "jpeg";
                x.Casting.ScrcpySoVersion = _soVersion.SelectedIndex == 2 ? "v2" : _soVersion.SelectedIndex == 1 ? "v1" : "auto";
                x.Casting.CaptureDir = _captureDir.Text.Trim();
                x.Casting.WheelDirection = _wheelDir.SelectedIndex == 1 ? -1 : 1;
                x.Casting.MouseModeDefault = _mouseDefault.IsChecked == true; x.Casting.BoundsRemember = _boundsRemember.IsChecked == true;
                x.Casting.RecordAudio = _recordAudio.IsChecked == true; x.Casting.ForceRepushSo = _forceRepush.IsChecked == true;
                x.WebCasting.RequireApproval = _webApproval.IsChecked == true; x.WebCasting.MaxViewers = webMax; x.WebCasting.Port = webPort; x.WebCasting.ApprovalTimeoutSec = webTimeout;
                x.WebCasting.AllowControl = _webPermission.SelectedIndex == 0; x.WebCasting.DefaultExpiresHours = webExpiry;
                x.SynergyPcName = _synergyName.Text.Trim(); x.ClipboardSyncEnabled = _clipSync.IsChecked == true;
                x.CleanupHdcOnExit = _cleanupHdc.IsChecked == true; x.MinimizeToTray = _minimizeTray.IsChecked == true;
                x.StartMinimized = _startMinimized.IsChecked == true; x.AlwaysOnTop = _alwaysOnTop.IsChecked == true;
            });
            // 功能上限锁定默认投屏参数，这里把默认投屏配置同步为合法值（设置页帧率/码率/缩放作为默认配置的期望值，超出上限会被截断）
            SettingsService.Current.Update(x => { x.CastingConfigs.Clear(); });
            _castFps.Text = fps.ToString(); _castBitrate.Text = bitrate.ToString(); _castScale.Text = scale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture); _webMax.Text = webMax.ToString();
            ApplyTheme();
            if (App.Main != null && App.Main.AppWindow != null)
            {
                if (App.Main.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p) p.IsAlwaysOnTop = _alwaysOnTop.IsChecked == true;
            }
            _status.Text = $"✓ 设置已保存（{DateTime.Now:HH:mm:ss}）。默认投屏参数：{(s.Casting.DefaultMode == "h264" ? "H.264" : "JPEG")} · {fps}fps · {bitrate}Mbps · 缩放 {scale:0.##}。";
            Ui.Success("设置已保存");
        }
        catch (Exception ex) { _status.Text = "保存失败：" + ex.Message; Ui.Error("保存失败：" + ex.Message); }
        await Task.CompletedTask;
    }

    private void ApplyTheme()
    {
        try
        {
            var theme = SettingsService.Current.Settings.Theme switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
            if (App.Main?.Content is FrameworkElement fe) fe.RequestedTheme = theme;
        }
        catch { }
    }
}