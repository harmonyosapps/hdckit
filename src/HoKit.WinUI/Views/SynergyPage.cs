using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HoKit.WinUI.Views;

public sealed class SynergyPage : Page
{
    private readonly StackPanel _root = new() { Spacing = 14 };
    private readonly TextBlock _statusText = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _codeText = new() { FontSize = 30, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = Kit.B("HkAccent"), IsTextSelectionEnabled = true };
    private readonly TextBox _uriBox = Kit.Input("", "配对码或完整 hokit://pair 配对链接");
    private readonly StackPanel _peerPanel = new() { Spacing = 6 };
    private readonly StackPanel _clipPanel = new() { Spacing = 6 };
    private readonly StackPanel _shelfPanel = new() { Spacing = 6 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _hooked;
    private bool _busy;
    private string _lastPushedClipboard = "";
    private string _lastDeviceClipboard = "";
    private int _tick;

    public SynergyPage()
    {
        var svc = LanSyncService.Shared;
        var nameBox = Kit.Input(svc.LocalName, "本机显示名称");
        nameBox.Width = 240;
        _root.Children.Add(Kit.Section("本机服务"));
        _root.Children.Add(Kit.Card(
            Kit.Cap("跨端协同通过局域网自动发现同一网络中的 hdckit 设备，使用 6 位配对码完成端到端配对，配对后可同步剪贴板与暂存架内容；同时会通过 HDC 与当前连接的手机同步剪贴板，无需配对。"),
            Kit.WrapRow(8, nameBox,
                Kit.Primary("开始协同", async () =>
                {
                    var name = nameBox.Text.Trim();
                    if (name != "") svc.LocalName = name;
                    await svc.StartAsync();
                    RefreshAll();
                }),
                Kit.Btn("停止协同", async () => { await svc.StopAsync(); RefreshAll(); })),
            _statusText));

        _root.Children.Add(Kit.Section("配对码"));
        _root.Children.Add(Kit.Card(
            Kit.WrapRow(8, _codeText, Kit.Primary("生成配对码", () => { svc.LoadDemoNewCode(); RefreshAll(); }), Kit.Btn("复制配对链接", () =>
            {
                if (string.IsNullOrEmpty(svc.PairingUri)) { Ui.Warn("请先生成配对码"); return; }
                Ui.CopyText(svc.PairingUri); Ui.Success("已复制配对链接，可发送给另一台设备");
            }), Kit.Btn("复制配对码", () => { if (svc.PairingCode != null) { Ui.CopyText(svc.PairingCode); Ui.Success("已复制配对码"); } })),
            new TextBlock { Text = "对方在“手动配对”中输入 6 位配对码，或在另一台装有 hdckit 的电脑上粘贴配对链接即可完成配对。配对码 2 分钟内有效。", FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap }));

        _root.Children.Add(Kit.Section("附近设备与已配对设备"));
        _root.Children.Add(Kit.Card(_peerPanel));

        _root.Children.Add(Kit.Section("手动配对"));
        _uriBox.Width = 480;
        _root.Children.Add(Kit.Card(Kit.WrapRow(8, _uriBox, Kit.Primary("配对", async () =>
        {
            try
            {
                var name = await svc.PairWithAsync(_uriBox.Text);
                _uriBox.Text = "";
                Ui.Success("已与 " + name + " 完成配对");
                RefreshAll();
            }
            catch (Exception ex) { Ui.Error("配对失败：" + ex.Message); }
        }), Kit.Cap("支持 6 位配对码或完整 hokit://pair?... 链接"))));
        var pasteUri = Kit.Btn("从剪贴板粘贴", () => { var t = Ui.GetClipboardText(); if (!string.IsNullOrEmpty(t)) _uriBox.Text = t; });
        var manualCard = (Border)_root.Children[^1];
        if (manualCard.Child is StackPanel sp) sp.Children.Add(pasteUri);

        _root.Children.Add(Kit.Section("剪贴板同步"));
        var clipInput = Kit.Input("", "输入要发送到其他设备的文字…");
        clipInput.Width = 420;
        var autoToggle = new CheckBox { Content = "自动同步系统剪贴板（在协同页面打开时生效）", Foreground = Kit.B("HkText"), IsChecked = SettingsService.Current.Settings.ClipboardSyncEnabled };
        autoToggle.Checked += (_, _) => SettingsService.Current.Update(s => s.ClipboardSyncEnabled = true);
        autoToggle.Unchecked += (_, _) => SettingsService.Current.Update(s => s.ClipboardSyncEnabled = false);
        _root.Children.Add(Kit.Card(
            Kit.WrapRow(8, clipInput, Kit.Primary("发送文字", async () =>
            {
                var text = clipInput.Text;
                if (string.IsNullOrWhiteSpace(text)) return;
                await SendClipboardTextAsync(text);
                clipInput.Text = "";
            }), Kit.Btn("发送当前系统剪贴板", async () =>
            {
                var text = Ui.GetClipboardText();
                if (string.IsNullOrWhiteSpace(text)) { Ui.Warn("系统剪贴板为空或不是文本"); return; }
                await SendClipboardTextAsync(text!);
            }), Kit.Btn("读取设备剪贴板", async () => await ReadDeviceClipboardAsync(true)), Kit.Btn("清空记录", () => { svc.ClipboardItems.Clear(); RefreshAll(); })),
            autoToggle, _clipPanel));

        _root.Children.Add(Kit.Section("暂存架"));
        var shelfTitle = Kit.Input("", "标题"); shelfTitle.Width = 160;
        var shelfText = Kit.Input("", "内容（可粘贴一段文本或链接）"); shelfText.Width = 380;
        _root.Children.Add(Kit.Card(
            Kit.Cap("暂存架用于在多台设备之间临时同步文本、链接或备注，内容会推送给所有已配对且在线的设备。"),
            Kit.WrapRow(8, shelfTitle, shelfText, Kit.Primary("添加并推送", async () =>
            {
                if (string.IsNullOrWhiteSpace(shelfText.Text)) { Ui.Warn("请输入内容"); return; }
                var item = new ShelfItemModel { Title = string.IsNullOrWhiteSpace(shelfTitle.Text) ? "未命名" : shelfTitle.Text.Trim(), Kind = "text", Text = shelfText.Text, Source = "pc", SizeBytes = shelfText.Text.Length };
                svc.ShelfItems.Insert(0, item);
                while (svc.ShelfItems.Count > 100) svc.ShelfItems.RemoveAt(svc.ShelfItems.Count - 1);
                shelfTitle.Text = ""; shelfText.Text = "";
                var n = await svc.PushStateToPeersAsync();
                Ui.Success(n > 0 ? $"已添加并推送到 {n} 台设备" : "已添加（当前没有在线的已配对设备）");
                RefreshAll();
            }), Kit.Btn("推送到全部设备", async () => { var n = await svc.PushStateToPeersAsync(); Ui.Toast(n > 0 ? $"已推送到 {n} 台设备" : "没有在线的已配对设备"); }), Kit.Btn("清空暂存架", () => { svc.ShelfItems.Clear(); RefreshAll(); })),
            _shelfPanel));

        Content = Kit.Scroll(_root);

        _timer.Tick += async (_, _) =>
        {
            if (_busy) return;
            _busy = true;
            try
            {
                UpdateDynamic();
                if (svc.IsRunning) await svc.CheckSystemClipboardAsync();
                if (SettingsService.Current.Settings.ClipboardSyncEnabled) await AutoSyncClipboardAsync();
            }
            catch { }
            finally { _busy = false; }
        };
        Loaded += async (_, _) =>
        {
            if (!_hooked) { _hooked = true; svc.Changed += OnChanged; svc.ClipboardReceived += OnClipboardReceived; }
            _timer.Start();
            if (!svc.IsRunning) await svc.StartAsync();
            RefreshAll();
        };
        Unloaded += (_, _) => { _timer.Stop(); };
        RefreshAll();
    }

    private async Task<int> PushClipboardToDevicesAsync(string text)
    {
        int ok = 0;
        List<DeviceItem> devices;
        try { devices = DeviceService.Shared.Devices.ToList(); } catch { devices = new(); }
        foreach (var dev in devices)
        {
            try { await DeviceClipboardService.Shared.SetTextAsync(dev.Serial, text); ok++; }
            catch (Exception ex) { AppLog.Warn("Clipboard", $"写入 {dev.Serial} 剪贴板失败：{ex.Message}"); }
        }
        return ok;
    }

    private async Task SendClipboardTextAsync(string text)
    {
        var svc = LanSyncService.Shared;
        int pairedOnline = svc.Peers.Count(p => p.Online && !string.IsNullOrEmpty(p.SharedSecret));
        await svc.PushClipboardAsync(new ClipboardItemModel { Kind = "text", Text = text, Source = "pc", CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        int nDev = await PushClipboardToDevicesAsync(text);
        _lastPushedClipboard = text;
        RefreshAll();
        if (nDev + pairedOnline > 0) Ui.Success($"已发送剪贴板文字（手机 {nDev} 台 · 协同设备 {pairedOnline} 台）");
        else Ui.Warn("已保存到剪贴板记录，但当前没有已连接的手机或在线协同设备");
    }

    private async Task<string?> GetFirstDeviceClipboardAsync()
    {
        List<DeviceItem> devices;
        try { devices = DeviceService.Shared.Devices.ToList(); } catch { return null; }
        foreach (var dev in devices)
        {
            try { var t = await DeviceClipboardService.Shared.GetTextAsync(dev.Serial); if (!string.IsNullOrEmpty(t)) return t; }
            catch { }
        }
        return null;
    }

    private async Task ReadDeviceClipboardAsync(bool toast)
    {
        var svc = LanSyncService.Shared;
        var text = await GetFirstDeviceClipboardAsync();
        if (string.IsNullOrEmpty(text)) { if (toast) Ui.Warn("没有已连接的手机，或设备剪贴板为空"); return; }
        _lastDeviceClipboard = text; _lastPushedClipboard = text;
        Ui.CopyText(text);
        if (!svc.ClipboardItems.Any(c => c.Text == text && c.Source == "设备"))
        {
            svc.ClipboardItems.Insert(0, new ClipboardItemModel { Kind = "text", Text = text, Source = "设备", CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            while (svc.ClipboardItems.Count > 100) svc.ClipboardItems.RemoveAt(svc.ClipboardItems.Count - 1);
        }
        RefreshAll();
        if (toast) Ui.Success("已读取设备剪贴板并复制到电脑");
    }

    private async Task AutoSyncClipboardAsync()
    {
        var pc = Ui.GetClipboardText();
        if (!string.IsNullOrEmpty(pc) && pc != _lastPushedClipboard && pc != _lastDeviceClipboard)
        {
            _lastPushedClipboard = pc!;
            await PushClipboardToDevicesAsync(pc!);
        }
        if (++_tick % 2 != 0) return;
        var devText = await GetFirstDeviceClipboardAsync();
        if (string.IsNullOrEmpty(devText)) return;
        if (devText == _lastDeviceClipboard) return;
        _lastDeviceClipboard = devText!;
        if (devText == Ui.GetClipboardText()) { _lastPushedClipboard = devText; return; }
        _lastPushedClipboard = devText;
        var svc = LanSyncService.Shared;
        Ui.CopyText(devText);
        if (!svc.ClipboardItems.Any(c => c.Text == devText && c.Source == "设备"))
        {
            svc.ClipboardItems.Insert(0, new ClipboardItemModel { Kind = "text", Text = devText, Source = "设备", CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            while (svc.ClipboardItems.Count > 100) svc.ClipboardItems.RemoveAt(svc.ClipboardItems.Count - 1);
        }
        RefreshAll();
        Ui.Toast("已同步手机剪贴板到电脑");
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(RefreshAll);
    private void OnClipboardReceived()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var top = LanSyncService.Shared.ClipboardItems.FirstOrDefault();
            if (top != null) Ui.Toast("收到来自 " + top.Source + " 的剪贴板内容：" + (top.Text.Length > 40 ? top.Text[..40] + "…" : top.Text));
            RefreshAll();
        });
    }

    private void UpdateDynamic()
    {
        var svc = LanSyncService.Shared;
        if (svc.PairingCode != null)
        {
            var left = Math.Max(0, (svc.PairingCodeExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000);
            _codeText.Text = left > 0 ? svc.PairingCode : "已过期";
        }
        else _codeText.Text = "------";
    }

    private void RefreshAll()
    {
        var svc = LanSyncService.Shared;
        int phoneCount = 0; try { phoneCount = DeviceService.Shared.Devices.Count; } catch { }
        _statusText.Text = svc.IsRunning
            ? $"● 协同服务运行中 · 本机名称「{svc.LocalName}」· 设备 ID {svc.Identity.DeviceId[..Math.Min(8, svc.Identity.DeviceId.Length)]} · 发现端口 45888 · 服务端口 {svc.Port} · 已配对 {svc.Peers.Count(p => !string.IsNullOrEmpty(p.SharedSecret))} 台 · 在线 {svc.Peers.Count(p => p.Online)} 台" + (phoneCount > 0 ? $" · 已连接手机 {phoneCount} 台（HDC 剪贴板同步）" : " · 未连接手机")
            : "○ 协同服务未启动。点击「开始协同」后，同一局域网内的其他 hdckit 设备将自动发现本机；已连接的手机可直接同步剪贴板。";
        UpdateDynamic();

        // 设备列表
        _peerPanel.Children.Clear();
        if (svc.Peers.Count == 0) _peerPanel.Children.Add(Kit.Cap("暂未发现设备。请确保另一台设备与电脑处于同一 Wi-Fi / 局域网，并在对方设备上开启跨端协同。"));
        foreach (var peer in svc.Peers.ToList())
        {
            var p = peer;
            bool paired = !string.IsNullOrEmpty(p.SharedSecret);
            var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
            var left = new StackPanel { Spacing = 2 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(new TextBlock { Text = p.DeviceName, FontSize = 14, Foreground = Kit.B("HkText"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            head.Children.Add(p.Online ? Kit.Pill("在线", "#22C55E", "#163A23") : Kit.Pill("离线", "#95A0B4", "#252C38"));
            if (paired) head.Children.Add(Kit.Pill("已配对", "#4F8CFF", "#22345C")); else head.Children.Add(Kit.Pill("未配对", "#F59E0B", "#3A2A12"));
            left.Children.Add(head);
            left.Children.Add(Kit.Cap($"{p.LastIp} · {p.Platform} · ID {p.DeviceId[..Math.Min(8, p.DeviceId.Length)]}" + (p.Online ? " · 刚刚活跃" : " · 离线")));
            row.Children.Add(left);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (!paired && p.Online)
            {
                btns.Children.Add(Kit.Primary("配对", async () =>
                {
                    var code = await Ui.PromptTextAsync(Kit.CurrentXamlRoot(), $"与 {p.DeviceName} 配对", "", "请输入对方显示的 6 位配对码");
                    if (string.IsNullOrWhiteSpace(code)) return;
                    try { await svc.PairWithAsync($"hokit://pair?ip={p.LastIp}&port=45889&code={code}"); Ui.Success("配对成功"); RefreshAll(); }
                    catch (Exception ex) { Ui.Error("配对失败：" + ex.Message); }
                }));
            }
            if (paired)
            {
                btns.Children.Add(Kit.Btn("拉取剪贴板", async () => { await svc.PullFromPeerAsync(p); Ui.Success("已从对方拉取剪贴板与暂存架"); RefreshAll(); }));
                btns.Children.Add(Kit.Danger("取消配对", () => { svc.Unpair(p); Ui.Toast("已取消配对"); RefreshAll(); }));
            }
            Grid.SetColumn(btns, 1); row.Children.Add(btns);
            _peerPanel.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = row });
        }

        // 剪贴板
        _clipPanel.Children.Clear();
        if (svc.ClipboardItems.Count == 0) _clipPanel.Children.Add(Kit.Cap("暂无剪贴板记录"));
        foreach (var it in svc.ClipboardItems.Take(50).ToList())
        {
            var item = it;
            var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(Kit.Cap($"{SourceLabel(item.Source)} · {item.TimeText} · {item.Kind}"));
            left.Children.Add(new TextBlock { Text = item.Preview, FontSize = 13, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(left);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            btns.Children.Add(Kit.Btn("复制", () => { Ui.CopyText(item.Text); Ui.Success("已复制到剪贴板"); }));
            btns.Children.Add(Kit.Danger("删除", () => { svc.ClipboardItems.Remove(item); RefreshAll(); }));
            Grid.SetColumn(btns, 1); row.Children.Add(btns);
            _clipPanel.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = row });
        }

        // 暂存架
        _shelfPanel.Children.Clear();
        if (svc.ShelfItems.Count == 0) _shelfPanel.Children.Add(Kit.Cap("暂存架为空"));
        foreach (var it in svc.ShelfItems.Take(50).ToList())
        {
            var item = it;
            var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(new TextBlock { Text = item.Title, FontSize = 14, Foreground = Kit.B("HkText"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            left.Children.Add(Kit.Cap($"{SourceLabel(item.Source)} · {item.SizeText} · {item.TimeText}"));
            left.Children.Add(new TextBlock { Text = item.Text.Length > 220 ? item.Text[..220] + "…" : item.Text, FontSize = 13, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap, MaxLines = 3 });
            row.Children.Add(left);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            btns.Children.Add(Kit.Btn("复制", () => { Ui.CopyText(item.Text); Ui.Success("已复制暂存内容"); }));
            btns.Children.Add(Kit.Danger("删除", () => { svc.ShelfItems.Remove(item); RefreshAll(); }));
            Grid.SetColumn(btns, 1); row.Children.Add(btns);
            _shelfPanel.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = row });
        }
    }

    private static string SourceLabel(string source) => source switch { "pc" => "本机", "windows" => "本机", _ => source };
}