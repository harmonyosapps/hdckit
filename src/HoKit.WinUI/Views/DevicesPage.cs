using System.Collections.ObjectModel;
using System.Diagnostics;
using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;

namespace HoKit.WinUI.Views;

public sealed class DevicesPage : Page
{
    private readonly Grid _root = new();
    private readonly Grid _content = new();
    private readonly StackPanel _devicePanel = new() { Spacing = 12 };
    private readonly TextBlock _summary = new() { Foreground = Kit.B("HkTextSecondary"), FontSize = 12 };
    private int _rebuildScheduled;
    private Microsoft.UI.Dispatching.DispatcherQueue? _uiQueue;
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly Dictionary<string, CastWindow> _castWindows = new();
    private readonly SemaphoreSlim _castStartGate = new(1, 1);
    private ScrollViewer _localScroll = null!;
    private bool _devHooked;

    public DevicesPage()
    {
        _root.Background = Kit.B("HkBackground");
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new StackPanel { Margin = new Thickness(28, 18, 28, 10), Spacing = 10 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(Kit.Title("设备投屏"));
        titleRow.Children.Add(Kit.Cap("H.264 / JPEG 投屏 · 触控反控 · 音频回传 · 网页分享"));
        header.Children.Add(titleRow);
        _root.Children.Add(header);

        _content.Margin = new Thickness(28, 0, 28, 20);
        Grid.SetRow(_content, 1);
        _root.Children.Add(_content);
        Content = _root;

        BuildLocalTab();

        Loaded += (_, _) =>
        {
            _uiQueue = DispatcherQueue;
            if (!_devHooked)
            {
                _devHooked = true;
                DeviceService.Shared.Changed += OnDevicesChanged;
                DeviceService.Shared.DeviceDetailsUpdated += OnDeviceDetailsUpdated;
                _watchTimer.Tick += WatchTimer_Tick;
            }
            ScheduleRebuild();
            _watchTimer.Start();
            _ = DeviceService.Shared.RefreshAsync();

        };
        Unloaded += (_, _) =>
        {
            _watchTimer.Stop();
            _watchTimer.Tick -= WatchTimer_Tick;
            if (_devHooked) { _devHooked = false; DeviceService.Shared.Changed -= OnDevicesChanged; DeviceService.Shared.DeviceDetailsUpdated -= OnDeviceDetailsUpdated; }
        };
    }

    private void OnDeviceDetailsUpdated(DeviceItem item) => ScheduleRebuild();

    private void WatchTimer_Tick(object? sender, object e)
    {
        // 兜底：即使后台探测完成事件在跨线程/时序上漏掉，只要仍有设备在探测就持续刷新卡片
        if (!_devHooked) { _watchTimer.Stop(); return; }
        if (DeviceService.Shared.Devices.Any(d => d.IsDetecting)) RebuildDevices();
        else if (!DeviceService.Shared.IsScanning && _watchTimer.IsEnabled) _watchTimer.Stop();
    }

    private void OnDevicesChanged()
    {
        ScheduleRebuild();
    }

    private void ScheduleRebuild()
    {
        if (Interlocked.Exchange(ref _rebuildScheduled, 1) == 1) return;
        var q = _uiQueue;
        if (q == null) { _rebuildScheduled = 0; return; }
        if (!q.TryEnqueue(async () =>
        {
            await Task.Delay(30);
            _rebuildScheduled = 0;
            if (_devHooked) RebuildDevices();
        })) _rebuildScheduled = 0;
    }

    // ---------------- 本机投屏 ----------------
    private StackPanel _localPanel = null!;
    private void BuildLocalTab()
    {
        _localPanel = new StackPanel { Spacing = 12 };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        toolbar.Children.Add(Kit.Primary("刷新设备", async () => { await DeviceService.Shared.RefreshAsync(true); ScheduleRebuild(); }));
        toolbar.Children.Add(Kit.Btn("无线调试…", async () => await ShowWirelessDialogAsync()));
        toolbar.Children.Add(Kit.Btn("打开日志目录", () => Ui.OpenFolder(ToolLocator.LogDir)));
        toolbar.Children.Add(_summary);
        _localPanel.Children.Add(toolbar);
        _devicePanel.Spacing = 12;
        _localPanel.Children.Add(_devicePanel);
        _localScroll = Kit.Scroll(_localPanel);
        _content.Children.Add(_localScroll);
    }

    private void RebuildDevices()
    {
        var list = DeviceService.Shared.Devices;
        int usb = list.Count(d => !d.IsWifi), wifi = list.Count(d => d.IsWifi);
        _summary.Text = $"已发现 {list.Count} 台设备（USB {usb} · Wi-Fi {wifi}）· HDC {DeviceService.Shared.HdcVersion}";
        _devicePanel.Children.Clear();
        if (list.Any(d => d.IsDetecting) && !_watchTimer.IsEnabled) _watchTimer.Start();
        if (list.Count == 0)
        {
            var empty = Kit.Card(
                Kit.Section("未发现设备"),
                Kit.Body("1. 用 USB 数据线连接 HarmonyOS 设备，并在手机上允许“USB 调试”。"),
                Kit.Body("2. 或者开启“无线调试”后，点击上方“无线调试…”输入 IP:端口 连接。"),
                Kit.Cap("hdckit 会通过 hdc 自动发现设备并读取型号、系统版本、屏幕与电量信息。")
            );
            _devicePanel.Children.Add(empty);
            return;
        }
        foreach (var d in list) _devicePanel.Children.Add(BuildDeviceCard(d));
    }

    private Border BuildDeviceCard(DeviceItem d)
    {
        var det = d.Details;
        var inner = new StackPanel { Spacing = 10 };
        // 标题行
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(new TextBlock { Text = d.DisplayName, FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Kit.B("HkText") });
        head.Children.Add(Kit.Pill(d.IsWifi ? "Wi-Fi" : "USB", d.IsWifi ? "#A78BFA" : "#4F8CFF", d.IsWifi ? "#2B2145" : "#22345C"));
        if (d.State == "Connected" || d.State == "connected") head.Children.Add(Kit.Pill("已连接", "#22C55E", "#163A23"));
        else head.Children.Add(Kit.Pill(d.State, "#F59E0B", "#3A2A12"));
        if (det.SupportScreencast)
        {
            // 连接设备同时支持协议 1 / 2 时优先显示协议 2；探测尚未完成时也先按协议 2 展示。
            int shownProto = d.IsDetecting ? 2 : Math.Max(1, det.ProtocolVersion);
            head.Children.Add(Kit.Pill("协议 v" + shownProto, "#95A0B4", "#252C38"));
        }
        var serialText = Kit.Cap("序列号 / 地址：" + d.Serial);
        inner.Children.Add(head);
        inner.Children.Add(serialText);
        if (d.IsDetecting) inner.Children.Add(Kit.Cap("正在读取设备信息…"));
        if (!string.IsNullOrEmpty(d.DetectError)) inner.Children.Add(Kit.Body("⚠ " + d.DetectError));
        // 信息网格
        var grid = new Grid { ColumnSpacing = 22, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var infos = new List<(string, string)>
        {
            ("型号", det.Model), ("系统", $"{(det.IsOpenHarmony ? "OpenHarmony" : "HarmonyOS")} {det.OsVersion}"), ("软件版本", string.IsNullOrEmpty(det.SoftwareVersion) ? "—" : det.SoftwareVersion),
            ("ABI", det.AbiType), ("设备类型", det.DeviceType), ("API", string.IsNullOrEmpty(det.ApiVersion) ? "—" : det.ApiVersion),
            ("屏幕", det.ScreenWidth > 0 ? $"{det.ScreenWidth}×{det.ScreenHeight}" : "—"), ("电量", det.BatteryLevel + "%"), ("UITest", det.UiTestVersion),
            ("Wi-Fi IP", string.IsNullOrEmpty(det.WifiIpAddress) ? "—" : det.WifiIpAddress), ("Udid", string.IsNullOrEmpty(det.Udid) ? "—" : (det.Udid.Length > 18 ? det.Udid[..18] + "…" : det.Udid)), ("状态", d.IsWifi ? "无线连接" : "USB 连接")
        };
        int idx = 0;
        foreach (var (k, v) in infos)
        {
            var st = new StackPanel { Spacing = 1 };
            st.Children.Add(Kit.Cap(k));
            st.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(v) ? "—" : v, FontSize = 13, Foreground = Kit.B("HkText"), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetRow(st, idx / 3); Grid.SetColumn(st, idx % 3);
            grid.Children.Add(st); idx++;
        }
        for (int i = 0; i < (idx + 2) / 3; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        inner.Children.Add(grid);

        // 操作按钮
        var actions = new StackPanel { Spacing = 6 };
        var dRef = d;
        var castBtn = Kit.Primary("▶ 投屏", async () => await StartCastAsync(dRef), "打开设备投屏窗口（默认参数）");
        actions.Children.Add(Kit.WrapRow(6,
            castBtn,
            Kit.Btn("网页分享", async () => await ShowWebShareDialogAsync(dRef)),
            Kit.Btn("工具箱", () => { var w = new ToolboxWindow(dRef.Serial, dRef.DisplayName); w.Activate(); }),
            Kit.Btn("扩展服务", async () => await ShowExtensionDialogAsync(dRef)),
            Kit.Btn("详情", async () => await ShowDetailsAsync(dRef)),
            Kit.Btn("删除", async () => await RemoveDeviceAsync(dRef))
        ));
        actions.Children.Add(Kit.WrapRow(6,
            Kit.Btn("安装", async () => await InstallHapAsync(dRef)),
            Kit.Btn("卸载", async () => await UninstallAppAsync(dRef)),
            Kit.Btn("启动应用", async () => await StartAppAsync(dRef)),
            Kit.Btn("停止应用", async () => await StopAppAsync(dRef)),
            Kit.Btn("上传文件", async () => await UploadFilesAsync(dRef)),
            Kit.Btn("下载文件…", async () => await DownloadFileAsync(dRef)),
            Kit.Btn("设备截屏", async () => await DeviceScreenshotAsync(dRef))
        ));
        inner.Children.Add(actions);
        return Kit.Card(inner);
    }

    // ---------------- 设备操作 ----------------
    private async Task StartCastAsync(DeviceItem d)
    {
        if (_castWindows.TryGetValue(d.Serial, out var existing))
        {
            try { existing.Activate(); return; } catch { _castWindows.Remove(d.Serial); }
        }
        if (!_castStartGate.Wait(0)) { Ui.Toast("正在打开投屏，请稍候…"); return; }
        var dialogHiddenByUs = false;
        ContentDialog? dlg = null;
        bool cancelled = false;
        try
        {
            var opt = CastingService.DefaultOptions(d);
            var root = Kit.CurrentXamlRoot() ?? XamlRoot;
            dlg = new ContentDialog { XamlRoot = root, Title = $"正在打开投屏 · {d.DisplayName}", Content = BuildProgressContent("正在准备投屏组件…"), CloseButtonText = "取消" };
            var content = (StackPanel)dlg.Content;
            var progressText = (TextBlock)content.Children[1];
            dlg.CloseButtonClick += (_, _) => { if (!dialogHiddenByUs) cancelled = true; };
            dlg.Closed += (_, _) => { if (!dialogHiddenByUs) cancelled = true; };
            var showTask = dlg.ShowAsync();
            try
            {
                var session = await CastingService.Shared.StartAsync(d, opt, p => DispatcherQueue.TryEnqueue(() => progressText.Text = p));
                dialogHiddenByUs = true;
                try { dlg.Hide(); } catch { }
                try { await showTask; } catch { }
                if (cancelled) { await CastingService.Shared.StopAsync(d.Serial); return; }
                OpenCastWindow(session);
            }
            catch (Exception ex)
            {
                dialogHiddenByUs = true;
                try { dlg.Hide(); } catch { }
                try { await showTask; } catch { }
                if (!cancelled) Ui.Error("投屏失败：" + ex.Message);
                AppLog.Error("Devices", "投屏失败：" + ex);
            }
        }
        catch (Exception ex)
        {
            // 例如另一个 ContentDialog 正在显示时 ShowAsync 会抛 COMException，不能让它冒泡成未处理异常导致闪退。
            Ui.Warn("暂时无法打开投屏窗口，请先关闭当前弹窗后再试");
            AppLog.Warn("Devices", "打开投屏失败：" + ex.Message);
        }
        finally
        {
            _castStartGate.Release();
        }
    }

    private static StackPanel BuildProgressContent(string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, MinWidth = 320 };
        sp.Children.Add(new ProgressRing { IsActive = true, Width = 26, Height = 26 });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        return sp;
    }

    private void OpenCastWindow(CastSession session)
    {
        try
        {
            var w = new CastWindow(session);
            _castWindows[session.Serial] = w;
            w.Closed += (_, _) => { if (_castWindows.TryGetValue(session.Serial, out var cur) && cur == w) _castWindows.Remove(session.Serial); };
            w.Activate();
        }
        catch (Exception ex)
        {
            AppLog.Error("Devices", "创建投屏窗口失败：" + ex);
            try { _ = CastingService.Shared.StopAsync(session.Serial); } catch { }
            Ui.Error("打开投屏窗口失败：" + ex.Message);
        }
    }

    private async Task ShowDetailsAsync(DeviceItem d)
    {
        var det = await DeviceService.Shared.CollectDetailsAsync(d.Serial);
        d.Details = det;
        var body = Kit.Col(12,
            Kit.InfoGrid(
                ("名称", det.Name), ("型号", det.Model), ("系统版本", $"{(det.IsOpenHarmony ? "OpenHarmony" : "HarmonyOS")} {det.OsVersion}"),
                ("软件版本", det.SoftwareVersion), ("协议版本", det.ProtocolVersion.ToString()), ("ABI", det.AbiType),
                ("设备类型", det.DeviceType), ("API 版本", det.ApiVersion), ("屏幕分辨率", $"{det.ScreenWidth}×{det.ScreenHeight}"),
                ("电池电量", det.BatteryLevel + "%"), ("UITest 版本", det.UiTestVersion), ("支持投屏", det.SupportScreencast ? "是" : "否"),
                ("Wi-Fi IP", string.IsNullOrEmpty(det.WifiIpAddress) ? "—" : det.WifiIpAddress), ("Udid", det.Udid), ("序列号 / 地址", d.Serial)),
            Kit.Cap("原始属性"));
        var raw = await HdcService.Shared.ShellAsync(d.Serial, $"param get const.product.name; param get const.product.model; param get const.product.software.version; param get const.product.cpu.abilist; param get const.ohos.apiversion; uname -a", 10000);
        body.Children.Add(new TextBox { Text = raw.Output, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12, Height = 150 });
        await Kit.ShowDialog("设备详情 · " + d.DisplayName, body, "关闭", width: 640);
    }

    private async Task RemoveDeviceAsync(DeviceItem d)
    {
        if (!d.IsWifi)
        {
            await Kit.ShowDialog("移除设备", "USB 设备由数据线连接，直接拔下数据线即可移除。如果是异常残留的连接，可在无线调试窗口中执行 `hdc kill` 后重新连接。");
            return;
        }
        if (!await Kit.Confirm("断开无线设备", $"确定要断开无线设备 {d.DisplayName}（{d.Serial}）吗？", "断开")) return;
        await HdcService.Shared.TconnRemoveAsync(d.Serial);
        await DeviceService.Shared.RefreshAsync(true);
        Ui.Success("已断开 " + d.Serial);
    }

    private async Task ShowWirelessDialogAsync()
    {
        var addrBox = Kit.Input("", "设备 IP:端口，例如 192.168.1.20:5555");
        addrBox.Width = 320;
        var status = Kit.Cap("在 HarmonyOS 设备上开启“无线调试”后，将显示的 IP 地址和端口填入上方。首次连接通常需要配对码（可在无线调试页面查看），配对成功后输入 IP:端口 即可连接。");
        var panel = new StackPanel { Spacing = 8, Width = 460 };
        panel.Children.Add(Kit.Cap("设备地址（IP:端口）"));
        panel.Children.Add(Kit.Row(8, addrBox, Kit.Primary("连接", async () =>
        {
            var addr = addrBox.Text.Trim();
            if (addr == "") { Ui.Warn("请输入设备地址"); return; }
            if (!addr.Contains(':')) addr += ":5555";
            addrBox.Text = addr;
            var r = await HdcService.Shared.TconnAsync(addr);
            var msg = (r.Output + r.Error).Trim();
            status.Text = r.Success ? $"已连接 {addr}：{(string.IsNullOrEmpty(msg) ? "成功" : msg)}" : $"连接失败：{msg}";
            if (r.Success || msg.Contains("success", StringComparison.OrdinalIgnoreCase))
            {
                if (!SettingsService.Current.Settings.WirelessHistory.Contains(addr)) SettingsService.Current.Update(s => s.WirelessHistory.Insert(0, addr));
                await DeviceService.Shared.RefreshAsync(true);
                Ui.Success("已连接 " + addr);
            }
            else Ui.Error(status.Text);
        })));
        if (SettingsService.Current.Settings.WirelessHistory.Count > 0)
        {
            panel.Children.Add(Kit.Section("历史记录"));
            foreach (var h in SettingsService.Current.Settings.WirelessHistory.Take(8).ToList())
            {
                var hist = h;
                panel.Children.Add(Kit.Row(8, Kit.Btn("使用 " + hist, () => { addrBox.Text = hist; }), Kit.Btn("断开", async () => { await HdcService.Shared.TconnRemoveAsync(hist); Ui.Toast("已尝试断开 " + hist); await DeviceService.Shared.RefreshAsync(true); })));
            }
        }
        panel.Children.Add(status);
        await Kit.ShowDialog("无线调试", panel, "关闭", width: 520);
    }

    private async Task<string?> PickBundleAsync(DeviceItem d, string title, bool includeSystem = false)
    {
        var apps = await DeviceService.Shared.GetInstalledAppsAsync(d.Serial, includeSystem);
        if (apps.Count == 0) { Ui.Warn("未读取到应用列表"); return null; }
        var combo = new ComboBox { MinWidth = 420, PlaceholderText = "选择应用" };
        foreach (var a in apps.OrderBy(a => a.Label)) combo.Items.Add(new ComboBoxItem { Content = $"{(string.IsNullOrWhiteSpace(a.Label) ? a.BundleName : a.Label)}  ·  {a.BundleName}", Tag = a.BundleName });
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Kit.Cap("从设备已安装应用中选择（共 " + apps.Count + " 个）"));
        panel.Children.Add(combo);
        if (await Kit.ShowDialog(title, panel, "确定", "取消") != ContentDialogResult.Primary) return null;
        return (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    }

    private async Task StartAppAsync(DeviceItem d)
    {
        var bundle = await PickBundleAsync(d, "启动应用");
        if (bundle == null) return;
        var r = await HdcService.Shared.ShellAsync(d.Serial, $"aa start -a EntryAbility -b {bundle}");
        var msg = (r.Output + r.Error).Trim();
        if (r.Success && !msg.Contains("error", StringComparison.OrdinalIgnoreCase)) Ui.Success("已启动 " + bundle); else Ui.Warn("启动结果：" + msg);
    }

    private async Task StopAppAsync(DeviceItem d)
    {
        var bundle = await PickBundleAsync(d, "停止应用");
        if (bundle == null) return;
        await HdcService.Shared.ShellAsync(d.Serial, $"aa force-stop {bundle}");
        Ui.Success("已停止 " + bundle);
    }

    private async Task InstallHapAsync(DeviceItem d)
    {
        var path = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".hap" });
        if (path == null) return;
        Ui.Toast("正在安装 " + Path.GetFileName(path) + " …");
        try
        {
            var r = await HdcService.Shared.InstallAsync(d.Serial, path);
            var msg = (r.Output + r.Error).Trim();
            if (r.Success && !msg.Contains("fail", StringComparison.OrdinalIgnoreCase) && !msg.Contains("error", StringComparison.OrdinalIgnoreCase)) Ui.Success("安装成功：" + Path.GetFileName(path));
            else Ui.Error("安装失败：" + msg);
        }
        catch (Exception ex) { Ui.Error("安装失败：" + ex.Message); }
    }

    private async Task UninstallAppAsync(DeviceItem d)
    {
        var bundle = await PickBundleAsync(d, "卸载应用");
        if (bundle == null) return;
        if (!await Kit.Confirm("卸载应用", $"确定从设备卸载 {bundle} 吗？", "卸载")) return;
        var r = await HdcService.Shared.UninstallAsync(d.Serial, bundle);
        if (r.Success) Ui.Success("已卸载 " + bundle); else Ui.Error("卸载失败：" + (r.Output + r.Error).Trim());
    }

    private async Task UploadFilesAsync(DeviceItem d)
    {
        var files = await Ui.PickFilesAsync(Ui.Hwnd);
        if (files.Count == 0) return;
        var remoteDir = await Ui.PromptTextAsync(Kit.CurrentXamlRoot(), "上传到设备目录", "/data/local/tmp", "远程目录，如 /data/local/tmp 或 /sdcard/Download");
        if (string.IsNullOrWhiteSpace(remoteDir)) return;
        foreach (var f in files)
        {
            try { await ToolboxService.Shared.UploadFileAsync(d.Serial, f, remoteDir!); Ui.Success("已上传 " + Path.GetFileName(f) + " → " + remoteDir); }
            catch (Exception ex) { Ui.Error("上传失败：" + Path.GetFileName(f) + "：" + ex.Message); }
        }
    }

    private async Task DownloadFileAsync(DeviceItem d)
    {
        var remote = await Ui.PromptTextAsync(Kit.CurrentXamlRoot(), "下载设备文件", "/data/local/tmp/", "设备上的文件完整路径");
        if (string.IsNullOrWhiteSpace(remote)) return;
        var dir = await Ui.PickFolderAsync(Ui.Hwnd, "保存到该文件夹");
        if (string.IsNullOrWhiteSpace(dir)) dir = ToolLocator.DefaultDownloadDir;
        try
        {
            await ToolboxService.Shared.DownloadFileAsync(d.Serial, remote!, dir!);
            Ui.Success("已下载到 " + dir);
            Ui.OpenFolder(dir!);
        }
        catch (Exception ex) { Ui.Error("下载失败：" + ex.Message); }
    }

    private async Task DeviceScreenshotAsync(DeviceItem d)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "hdckit");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.jpeg");
            await ToolboxService.Shared.TakeScreenshotAsync(d.Serial, path);
            Ui.Success("设备截屏已保存：" + path);
            Ui.OpenFile(path);
        }
        catch (Exception ex) { Ui.Error("截屏失败：" + ex.Message); }
    }

    // ---------------- 网页分享 ----------------
    private async Task ShowWebShareDialogAsync(DeviceItem d)
    {
        var sessions = CastingService.Shared.Sessions.Where(s => s.IsStarted).ToList();
        if (sessions.Count == 0)
        {
            if (!await Kit.Confirm("网页分享", "当前没有正在进行的投屏会话。网页分享需要至少一个投屏会话。\n\n是否现在打开该设备的投屏？", "打开投屏")) return;
            await StartCastAsync(d);
            sessions = CastingService.Shared.Sessions.Where(s => s.IsStarted).ToList();
            if (sessions.Count == 0) return;
        }

        var pref = SettingsService.Current.Settings.WebCasting;
        var targetSession = sessions.FirstOrDefault(s => s.Serial == d.Serial);
        var sessionChecks = new List<(CastSession session, CheckBox cb)>();
        var sessionPanel = new StackPanel { Spacing = 2 };
        foreach (var s in sessions)
        {
            var cb = new CheckBox
            {
                Content = $"{s.DeviceName} · {(s.IsH264 ? "H.264" : "JPEG")} · {s.Width}×{s.Height}",
                Foreground = Kit.B("HkText"),
                IsChecked = targetSession != null ? s.Serial == targetSession.Serial : true,
                Tag = s
            };
            sessionChecks.Add((s, cb));
            sessionPanel.Children.Add(cb);
        }

        string[] expiryLabels = { "15 分钟", "1 小时", "8 小时", "24 小时", "不过期" };
        double[] expiryHours = { 0.25, 1, 8, 24, 0 };
        int expiryIndex = 2;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < expiryHours.Length; i++)
        {
            double diff = Math.Abs(expiryHours[i] - pref.DefaultExpiresHours);
            if (diff < bestDiff) { bestDiff = diff; expiryIndex = i; }
        }

        int[] timeoutValues = { 10, 20, 30, 60, 120 };
        int timeoutIndex = 3;
        int bestTimeoutDiff = int.MaxValue;
        for (int i = 0; i < timeoutValues.Length; i++)
        {
            int diff = Math.Abs(timeoutValues[i] - pref.ApprovalTimeoutSec);
            if (diff < bestTimeoutDiff) { bestTimeoutDiff = diff; timeoutIndex = i; }
        }

        var groupBox = Kit.Input("默认分组", "分组名称"); groupBox.Width = 210;
        var maxBox = Kit.Input((pref.MaxViewers <= 0 ? 32 : pref.MaxViewers).ToString(), "1-100"); maxBox.Width = 100;
        var permissionCombo = Kit.Combo(new[] { "完整控制（可触控、按键、文字输入）", "仅查看（只读）" }, pref.AllowControl ? 0 : 1); permissionCombo.Width = 290;
        var expiryCombo = Kit.Combo(expiryLabels, expiryIndex); expiryCombo.Width = 120;
        var timeoutCombo = Kit.Combo(timeoutValues.Select(v => $"{v} 秒"), timeoutIndex); timeoutCombo.Width = 110;
        var approvalToggle = new CheckBox { Content = "需要主机确认连接（外部浏览器打开时弹窗审批）", Foreground = Kit.B("HkText"), IsChecked = pref.RequireApproval };
        var urlBox = Kit.Input("", "启动后显示分享链接"); urlBox.IsReadOnly = true;
        var altText = Kit.Cap("");
        var stateText = new TextBlock { Text = "未启动", FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap };
        var firewallText = Kit.Cap("");
        var viewersPanel = new StackPanel { Spacing = 4 };
        var pendingPanel = new StackPanel { Spacing = 4 };
        var qrImage = new Image { Width = 210, Height = 210, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        var qrCaption = Kit.Cap("用手机或平板扫描上方二维码打开分享页面（二维码本机离线生成，不需要外网）。");
        var qrPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed, Children = { qrImage, qrCaption } };

        var body = new StackPanel { Spacing = 9, Width = 590 };
        body.Children.Add(Kit.Cap("可勾选 1 台或多台正在投屏的设备：单台为普通网页观看；多台自动启用设备组同屏（最多 3 台上墙，可在网页端切换控制目标）。"));
        body.Children.Add(Kit.Col(4, Kit.Cap("要分享的投屏设备"), sessionPanel));
        body.Children.Add(Kit.WrapRow(10,
            Kit.Col(2, Kit.Cap("分组名称"), groupBox),
            Kit.Col(2, Kit.Cap("最大观看人数"), maxBox)));
        body.Children.Add(Kit.WrapRow(10,
            Kit.Col(2, Kit.Cap("观看端权限"), permissionCombo),
            Kit.Col(2, Kit.Cap("链接有效期"), expiryCombo)));
        body.Children.Add(Kit.WrapRow(10,
            approvalToggle,
            Kit.Col(2, Kit.Cap("审批超时"), timeoutCombo)));

        Button? startBtn = null;
        startBtn = Kit.Primary("启动网页分享", null);
        _ = startBtn.ButtonAsync(async () =>
        {
            var selected = sessionChecks.Where(x => x.cb.IsChecked == true).Select(x => x.session).ToList();
            if (selected.Count == 0) { Ui.Warn("请至少勾选一台投屏设备"); return; }
            int max = Math.Clamp(int.TryParse(maxBox.Text, out var m) ? m : 32, 1, CapabilityService.Current.MaxSessions);
            bool requireApproval = approvalToggle.IsChecked == true;
            int timeout = timeoutValues[Math.Clamp(timeoutCombo.SelectedIndex, 0, timeoutValues.Length - 1)];
            bool allowControl = permissionCombo.SelectedIndex == 0;
            double expires = expiryHours[Math.Clamp(expiryCombo.SelectedIndex, 0, expiryHours.Length - 1)];
            SettingsService.Current.Update(s =>
            {
                s.WebCasting.RequireApproval = requireApproval;
                s.WebCasting.MaxViewers = max;
                s.WebCasting.ApprovalTimeoutSec = timeout;
                s.WebCasting.AllowControl = allowControl;
                s.WebCasting.DefaultExpiresHours = expires;
            });
            try
            {
                var url = await WebShareService.Shared.StartAsync(selected, groupBox.Text, requireApproval, max, allowControl, expires, true);
                urlBox.Text = url;
                qrPanel.Visibility = Visibility.Collapsed;
                firewallText.Text = "";
                RefreshWebWebShare(stateText, viewersPanel, pendingPanel);
                var urls = WebShareService.Shared.ShareUrls;
                altText.Text = urls.Count > 1 ? "其他可用地址：" + string.Join("  ｜  ", urls.Where(u => u != url)) : "";
                Ui.Success("网页分享已启动");
            }
            catch (Exception ex) { stateText.Text = "启动失败：" + ex.Message; Ui.Error(ex.Message); }
        });
        var stopBtn = Kit.Btn("停止分享", null);
        _ = stopBtn.ButtonAsync(async () =>
        {
            await WebShareService.Shared.StopAsync();
            urlBox.Text = ""; altText.Text = ""; firewallText.Text = "";
            qrPanel.Visibility = Visibility.Collapsed;
            RefreshWebWebShare(stateText, viewersPanel, pendingPanel);
            Ui.Toast("网页分享已停止");
        });
        var copyBtn = Kit.Btn("复制链接", () =>
        {
            if (string.IsNullOrEmpty(urlBox.Text)) { Ui.Warn("请先启动网页分享"); return; }
            Ui.CopyText(urlBox.Text); Ui.Success("已复制分享链接");
        });
        var openBtn = Kit.Btn("浏览器打开", () =>
        {
            if (string.IsNullOrEmpty(urlBox.Text)) { Ui.Warn("请先启动网页分享"); return; }
            Ui.OpenUrl(urlBox.Text);
        });
        var qrBtn = Kit.Btn("二维码", () =>
        {
            if (string.IsNullOrEmpty(urlBox.Text)) { Ui.Warn("请先启动网页分享"); return; }
            var bmp = CreateQrBitmap(urlBox.Text);
            if (bmp == null) { Ui.Warn("二维码生成失败，请直接复制链接"); return; }
            qrImage.Source = bmp;
            qrPanel.Visibility = qrPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        });
        var firewallBtn = Kit.Btn("放行防火墙", null, tip: "添加到 Windows 防火墙入站规则，允许局域网访问当前分享端口");
        _ = firewallBtn.ButtonAsync(async () =>
        {
            if (!WebShareService.Shared.IsRunning) { Ui.Warn("请先启动网页分享"); return; }
            firewallText.Text = "正在请求管理员权限放行端口…";
            var (ok, msg) = await FirewallUtil.AllowTcpPortAsync(WebShareService.Shared.Port);
            firewallText.Text = msg;
            if (ok) Ui.Success(msg); else Ui.Warn(msg);
        });
        body.Children.Add(Kit.WrapRow(8, startBtn, stopBtn, copyBtn, openBtn, qrBtn, firewallBtn));
        body.Children.Add(urlBox);
        body.Children.Add(altText);
        body.Children.Add(stateText);
        body.Children.Add(firewallText);
        body.Children.Add(qrPanel);
        body.Children.Add(Kit.Section("待审批请求"));
        body.Children.Add(pendingPanel);
        body.Children.Add(Kit.Section("正在观看"));
        body.Children.Add(viewersPanel);
        body.Children.Add(Kit.Cap("同一局域网内的电脑或手机用浏览器打开链接即可观看；若开启审批，电脑端会弹出“网页投屏连接请求”窗口（本对话框内也可审批）。若其他设备打不开，请点击“放行防火墙”或检查是否在同一 Wi-Fi/局域网。"));

        void OnChanged() => DispatcherQueue.TryEnqueue(() => RefreshWebWebShare(stateText, viewersPanel, pendingPanel));
        WebShareService.Shared.ViewersChanged += OnChanged;
        WebShareService.Shared.PendingChanged += OnChanged;
        if (WebShareService.Shared.IsRunning && string.IsNullOrEmpty(urlBox.Text))
        {
            urlBox.Text = WebShareService.Shared.ShareUrl;
            RefreshWebWebShare(stateText, viewersPanel, pendingPanel);
        }
        else if (!WebShareService.Shared.IsRunning) RefreshWebWebShare(stateText, viewersPanel, pendingPanel);
        try { await Kit.ShowDialog("网页分享", body, "关闭", width: 640); }
        finally
        {
            WebShareService.Shared.ViewersChanged -= OnChanged;
            WebShareService.Shared.PendingChanged -= OnChanged;
        }
    }

    private void RefreshWebWebShare(TextBlock state, StackPanel viewers, StackPanel pending)
    {
        var svc = WebShareService.Shared;
        if (svc.IsRunning)
        {
            string remain = svc.ExpiresAt.HasValue ? FormatRemain(svc.ExpiresAt.Value - DateTime.Now) : "不过期";
            state.Text = $"运行中 · 监听 0.0.0.0:{svc.Port} · {(svc.IsGroupShare ? "设备组同屏" : "单设备")} · {(svc.AllowControl ? "完整控制" : "仅查看")} · 观看 {svc.ConnectedCount}/{svc.MaxViewers} 人 · {remain}";
        }
        else state.Text = "未启动";
        pending.Children.Clear();
        var pend = svc.Pending.ToList();
        if (pend.Count == 0) pending.Children.Add(Kit.Cap("暂无待审批请求"));
        foreach (var p in pend)
        {
            var p1 = p;
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var info = new TextBlock
            {
                Text = $"{p1.RemoteAddress} · {p1.DeviceName}\n{p1.UserAgent}\n发起于 {p1.CreatedAt:HH:mm:ss}",
                FontSize = 12, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap
            };
            row.Children.Add(info);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            btns.Children.Add(Kit.Primary("允许", () => svc.Approve(p1.Id)));
            btns.Children.Add(Kit.Danger("拒绝", () => svc.Deny(p1.Id)));
            Grid.SetColumn(btns, 1); row.Children.Add(btns);
            pending.Children.Add(row);
        }
        viewers.Children.Clear();
        var list = svc.Viewers.ToList();
        if (list.Count == 0) viewers.Children.Add(Kit.Cap("暂无观看者"));
        foreach (var v in list)
        {
            var v1 = v;
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var info = new TextBlock
            {
                Text = $"{v1.RemoteAddress} · {v1.DeviceName} · {v1.UserAgent} · 连接于 {v1.ConnectedAt:HH:mm:ss} · 已发送 {Interlocked.Read(ref v1.FramesSent)} 帧",
                FontSize = 12, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap
            };
            row.Children.Add(info);
            var kick = Kit.Danger("踢出", () => svc.Kick(v1.Id));
            kick.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(kick, 1); row.Children.Add(kick);
            viewers.Children.Add(row);
        }
    }

    private static string FormatRemain(TimeSpan t)
    {
        if (t.TotalSeconds <= 0) return "已过期";
        if (t.TotalHours >= 1) return $"剩余 {(int)t.TotalHours} 小时 {t.Minutes} 分";
        if (t.TotalMinutes >= 1) return $"剩余 {(int)t.TotalMinutes} 分 {t.Seconds} 秒";
        return $"剩余 {Math.Max(0, t.Seconds)} 秒";
    }

    private static BitmapImage? CreateQrBitmap(string text)
    {
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(10);
            Directory.CreateDirectory(ToolLocator.DataDir);
            string path = Path.Combine(ToolLocator.DataDir, "share_qr.png");
            File.WriteAllBytes(path, png);
            var bmp = new BitmapImage { CreateOptions = BitmapCreateOptions.IgnoreImageCache, UriSource = new Uri(path) };
            return bmp;
        }
        catch (Exception ex)
        {
            AppLog.Warn("WebShare", "二维码生成失败：" + ex.Message);
            return null;
        }
    }

    // ---------------- 扩展服务（设备卡片入口） ----------------
    private async Task ShowExtensionDialogAsync(DeviceItem d)
    {
        var serial = d.Serial;
        var status = new TextBlock { Text = "检查扩展服务中…", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Kit.B("HkText") };
        var inputState = new TextBlock { Text = "输入法服务：未启动", FontSize = 12, Foreground = Kit.B("HkTextSecondary") };
        var audioState = new TextBlock { Text = "音频回传：未启动", FontSize = 12, Foreground = Kit.B("HkTextSecondary") };
        async Task RefreshAsync()
        {
            try
            {
                var (installed, ver) = await ExtensionService.Shared.CheckInstalledAsync(serial);
                status.Text = installed ? $"✓ 扩展应用 com.hokit.app 已安装，版本 {ver}" : "✗ 扩展应用 com.hokit.app 未安装，请点击“安装扩展应用”。";
            }
            catch (Exception ex) { status.Text = "检查失败：" + ex.Message; }
        }
        var panel = new StackPanel { Spacing = 8, Width = 520 };
        panel.Children.Add(status);
        panel.Children.Add(Kit.Cap("扩展服务由随包的移动端应用 hokit.hap 提供：完整输入法支持（双向文字/按键输入）与设备音频流回传。"));
        panel.Children.Add(Kit.WrapRow(6,
            Kit.Primary("安装扩展应用", async () => { try { var msg = await ExtensionService.Shared.InstallMobileAppAsync(serial, p => status.Text = p); Ui.Success(msg); await RefreshAsync(); } catch (Exception ex) { status.Text = "安装失败：" + ex.Message; } }),
            Kit.Btn("重新检查", async () => await RefreshAsync()),
            Kit.Btn("切换输入法", async () => { try { status.Text = await ExtensionService.Shared.SwitchImeAsync(serial); } catch (Exception ex) { Ui.Error(ex.Message); } })));
        panel.Children.Add(Kit.WrapRow(6,
            Kit.Btn("启动输入法服务", async () => { try { await ExtensionService.Shared.StartInputServerAsync(serial); inputState.Text = "输入法服务：已启动（端口 9959）"; } catch (Exception ex) { inputState.Text = "输入法服务启动失败：" + ex.Message; } }),
            Kit.Btn("停止输入法服务", async () => { await ExtensionService.Shared.StopInputServerAsync(); inputState.Text = "输入法服务：已停止"; })));
        var textBox = Kit.Input("", "向设备发送文字（写入手机剪贴板并自动粘贴到当前输入框）…"); textBox.Width = 320;
        panel.Children.Add(Kit.Row(8, textBox, Kit.Primary("发送文字", async () =>
        {
            if (string.IsNullOrEmpty(textBox.Text)) { Ui.Warn("请输入要发送的文字"); return; }
            try
            {
                await DeviceClipboardService.Shared.PasteTextAsync(serial, textBox.Text);
                textBox.Text = "";
                inputState.Text = "已发送文字到设备（手机剪贴板 + 粘贴）";
                Ui.Success("已发送文字到设备");
            }
            catch (Exception ex) { inputState.Text = "发送失败：" + ex.Message; Ui.Error("发送失败：" + ex.Message); }
        })));
        panel.Children.Add(inputState);
        panel.Children.Add(Kit.Cap("快捷指令："));
        panel.Children.Add(Kit.WrapRow(6,
            Kit.Btn("返回桌面", async () => { try { await ExtensionService.Shared.SendCommandAsync("home"); } catch (Exception ex) { Ui.Error(ex.Message); } }),
            Kit.Btn("返回上一级", async () => { try { await ExtensionService.Shared.SendCommandAsync("back"); } catch (Exception ex) { Ui.Error(ex.Message); } }),
            Kit.Btn("电源键", async () => { try { await ExtensionService.Shared.SendCommandAsync("power"); } catch (Exception ex) { Ui.Error(ex.Message); } })));
        panel.Children.Add(Kit.WrapRow(6,
            Kit.Btn("开启音频回传", async () => { try { await ExtensionService.Shared.StartAudioServerAsync(serial); audioState.Text = "音频回传：已启动（端口 9960）"; } catch (Exception ex) { audioState.Text = "音频回传启动失败：" + ex.Message; } }),
            Kit.Btn("停止音频回传", async () => { await ExtensionService.Shared.StopAudioServerAsync(); audioState.Text = "音频回传：已停止"; })));
        panel.Children.Add(audioState);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => { if (ExtensionService.Shared.AudioBytes > 0) audioState.Text = $"音频回传：已接收 {FileEntryItem.FormatSize(ExtensionService.Shared.AudioBytes)} PCM 数据"; };
        timer.Start();
        await RefreshAsync();
        await Kit.ShowDialog("扩展服务 · " + d.DisplayName, panel, "关闭", width: 580);
        timer.Stop();
    }

}
