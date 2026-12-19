using System.Collections.ObjectModel;
using System.Text;
using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using WinRT.Interop;

namespace HoKit.WinUI.Views;

/// <summary>设备工具箱：终端、快捷命令、文件管理、应用管理、日志、媒体。</summary>
public sealed class ToolboxWindow : Window
{
    private readonly string _serial;
    private readonly string _deviceName;
    private readonly Grid _root = new();
    private readonly StackPanel _tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly Grid _body = new();
    private readonly TextBlock _titleInfo = new() { Foreground = Kit.B("HkTextSecondary"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<Button> _tabButtons = new();
    private int _tabIndex = 0;
    private readonly string[] _tabs = { "终端", "快捷命令", "文件管理", "应用管理", "日志", "媒体" };
    private TextBox? _termBox;
    private HilogStream? _hilog;
    private readonly ObservableCollection<LogEntry> _logs = new();
    private List<LogEntry> _filteredLogs = new();
    private bool _hilogRunning;

    private string? _filePath = "/data/local/tmp";
    private List<FileEntryItem> _files = new();
    private bool _includeSystemApps;
    private string _appKeyword = "";
    private List<InstalledApp> _apps = new();
    private List<MediaEntryItem> _media = new();

    public ToolboxWindow(string serial, string deviceName)
    {
        _serial = serial; _deviceName = deviceName;
        Title = $"工具箱 - {deviceName}";
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var aw = AppWindow.GetFromWindowId(id);
            aw.Title = $"hdckit 工具箱 · {deviceName}";
            aw.SetIcon(ToolLocator.IconPath);
            aw.Resize(new Windows.Graphics.SizeInt32(1040, 760));
            if (aw.Presenter is OverlappedPresenter p) { p.PreferredMinimumWidth = 820; p.PreferredMinimumHeight = 560; }
        }
        catch { }
        BuildLayout();
        Closed += (_, _) => Cleanup();
        ShowTab(0);
    }

    private void Cleanup()
    {
        try { _hilog?.Dispose(); } catch { }
    }

    private void BuildLayout()
    {
        _root.Background = Kit.B("HkBackground");
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Border { Background = Kit.B("HkSidebar"), BorderBrush = Kit.B("HkBorder"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(18, 10, 18, 8) };
        var hp = new StackPanel { Spacing = 8 };
        hp.Children.Add(Kit.Row(10, new TextBlock { Text = "工具箱", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Kit.B("HkText") }, Kit.Pill(_deviceName), _titleInfo));
        for (int i = 0; i < _tabs.Length; i++)
        {
            int idx = i;
            var b = Kit.Btn(_tabs[i], () => ShowTab(idx));
            b.MinWidth = 92;
            _tabButtons.Add(b);
            _tabBar.Children.Add(b);
        }
        hp.Children.Add(_tabBar);
        header.Child = hp;
        _root.Children.Add(header);

        Grid.SetRow(_body, 2);
        _body.Margin = new Thickness(18, 12, 18, 16);
        _root.Children.Add(_body);
        Content = _root;
    }

    private void ShowTab(int index)
    {
        _tabIndex = index;
        for (int i = 0; i < _tabButtons.Count; i++)
        {
            var b = _tabButtons[i];
            b.Style = (Style)Application.Current.Resources[i == index ? "HkPrimaryButton" : "HkSecondaryButton"];
        }
        _body.Children.Clear();
        _body.RowDefinitions.Clear();
        if (index != 0) _termBox = null;
        UIElement content = index switch
        {
            0 => BuildTerminal(),
            1 => BuildQuickCommands(),
            2 => BuildFiles(),
            3 => BuildApps(),
            4 => BuildLogs(),
            5 => BuildMedia(),
            _ => new Grid()
        };
        _body.Children.Add(content);
        if (index != 4 && _hilog != null) { _hilogRunning = false; var oldHilog = _hilog; _hilog = null; try { oldHilog?.Dispose(); } catch { } }
    }

    // ---------------- 终端 ----------------
    private UIElement BuildTerminal()
    {
        var panel = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }, new RowDefinition { Height = GridLength.Auto } }, RowSpacing = 8 };
        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        top.Children.Add(Kit.Cap("hdc shell 命令模式：输入命令后回车执行，每条命令独立运行并返回输出（适配不支持交互式 TTY 的 hdc 3.2）。"));
        _titleInfo.Text = "";
        _termBox = Kit.MonoBox("", 0, true); _termBox.FontSize = 12.5;
        _termBox.MinHeight = 160;
        Grid.SetRow(_termBox, 1);
        var input = Kit.Input("", "输入 shell 命令后回车…");
        input.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
        input.KeyDown += async (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            await SendTerminalCommandAsync(input, _termBox);
        };
        _termBox.Loaded += (_, _) => { try { input.Focus(FocusState.Programmatic); } catch { } };
        _termBox.PointerPressed += (_, _) => { try { input.Focus(FocusState.Programmatic); } catch { } };
        var send = Kit.Primary("发送", async () => await SendTerminalCommandAsync(input, _termBox));
        var quick = Kit.WrapRow(6,
            Kit.Btn("uname -a", () => RunInTerminal("uname -a")),
            Kit.Btn("id", () => RunInTerminal("id")),
            Kit.Btn("df -h", () => RunInTerminal("df -h")),
            Kit.Btn("free -h", () => RunInTerminal("free -h")),
            Kit.Btn("top -n 1", () => RunInTerminal("top -n 1 | head -n 25")),
            Kit.Btn("清空", () => { if (_termBox != null) _termBox.Text = ""; }),
            Kit.Btn("重置终端", () => { if (_termBox != null) _termBox.Text = ""; AppendTerminal($"--- 新终端会话 {_serial} ---\n"); })
        );
        var inputRow = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
        inputRow.Children.Add(input);
        Grid.SetColumn(send, 1); inputRow.Children.Add(send);
        var bottom = new StackPanel { Spacing = 6 };
        bottom.Children.Add(quick); bottom.Children.Add(inputRow);
        Grid.SetRow(bottom, 2);
        panel.Children.Add(top); panel.Children.Add(_termBox); panel.Children.Add(bottom);
        AppendTerminal($"hdckit 终端已就绪 · 设备 {_serial}\n每条命令通过 hdc shell 单独执行，输入命令后按回车。\n\n");
        return panel;
    }

    private void AppendTerminal(string text)
    {
        if (_termBox == null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            var box = _termBox;
            if (box == null) return;
            if (box.Text.Length > 200000) box.Text = box.Text[^100000..];
            box.Text += text;
            box.Select(box.Text.Length, 0);
        });
    }

    private void RunInTerminal(string cmd) => _ = RunInTerminalAsync(cmd);

    private async Task RunInTerminalAsync(string cmd)
    {
        var box = _termBox;
        if (box == null) return;
        AppendTerminal($"\n> {cmd}\n");
        try
        {
            var r = await HdcService.Shared.ShellAsync(_serial, cmd, 30000);
            var sb = new StringBuilder();
            var output = (r.Output ?? "").Replace("\r\n", "\n").TrimEnd('\n');
            var error = (r.Error ?? "").Replace("\r\n", "\n").TrimEnd('\n');
            if (output.Length > 0) sb.Append(output).Append('\n');
            if (error.Length > 0 && error != output) sb.Append("[stderr]\n").Append(error).Append('\n');
            if (output.Length == 0 && error.Length == 0 && r.Success) sb.Append("[无输出]\n");
            if (!r.Success)
            {
                var extra = r.TimedOut ? "，超时" : "";
                if (sb.Length == 0 || (!output.Contains("not found"))) sb.Append($"[命令失败，退出码 {r.ExitCode}{extra}]\n");
            }
            AppendTerminal(sb.ToString());
        }
        catch (Exception ex) { AppendTerminal("[执行失败] " + ex.Message + "\n"); }
        if (_termBox != null) AppLog.Info("Toolbox", $"终端执行命令: {cmd}");
    }

    private async Task SendTerminalCommandAsync(TextBox input, TextBox? box)
    {
        var cmd = input.Text.Trim();
        if (cmd == "") return;
        input.Text = "";
        if (cmd == "clear" || cmd == "cls") { if (box != null) box.Text = ""; return; }
        if (cmd == "exit") { AppendTerminal("\n[命令模式终端：已忽略 exit，窗口保持打开]\n"); return; }
        await RunInTerminalAsync(cmd);
    }

    // ---------------- 快捷命令 ----------------
    private UIElement BuildQuickCommands()
    {
        var root = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(420) }, new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) } }, ColumnSpacing = 12 };
        var listPanel = new StackPanel { Spacing = 10 };
        var categories = ToolboxService.Shared.QuickCommands.GroupBy(c => c.Category).ToList();
        var outBox = Kit.MonoBox("", 0, true);
        async Task ExecAsync(QuickCommand cmd)
        {
            if (cmd.NeedsConfirm || cmd.Danger)
            {
                if (!await Kit.Confirm("执行快捷命令", $"确认在设备 {_deviceName} 上执行：\n\n{cmd.Name}\n{cmd.Command}" + (cmd.Danger ? "\n\n⚠ 此命令可能修改系统数据，请谨慎操作" : ""), "执行")) return;
            }
            outBox.Text = $"> {cmd.Command}\n执行中…";
            var r = await HdcService.Shared.ShellAsync(_serial, cmd.Command, 30000);
            outBox.Text = $"> {cmd.Command}\n\n{(string.IsNullOrWhiteSpace(r.Output) ? "" : r.Output)}{(string.IsNullOrWhiteSpace(r.Error) ? "" : "\n[stderr]\n" + r.Error)}" + (r.Success ? "" : $"\n[退出码 {r.ExitCode}]");
        }
        foreach (var g in categories)
        {
            var card = new StackPanel { Spacing = 6 };
            card.Children.Add(Kit.Section(g.Key));
            foreach (var cmd in g)
            {
                var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
                var txt = new StackPanel { Spacing = 2 };
                txt.Children.Add(new TextBlock { Text = cmd.Name, FontSize = 13, Foreground = Kit.B("HkText") });
                txt.Children.Add(Kit.Cap(cmd.Command + (string.IsNullOrEmpty(cmd.Description) ? "" : " · " + cmd.Description)));
                row.Children.Add(txt);
                var btn = Kit.Btn(cmd.Danger ? "执行…" : "执行", async () => await ExecAsync(cmd));
                Grid.SetColumn(btn, 1); row.Children.Add(btn);
                card.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = row });
            }
            listPanel.Children.Add(Kit.Card(card));
        }
        var left = new ScrollViewer { Content = listPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Enabled, HorizontalScrollMode = ScrollMode.Disabled };
        root.Children.Add(left);
        var right = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = new GridLength(1, GridUnitType.Star) } }, RowSpacing = 8 };
        right.Children.Add(Kit.Section("命令输出"));
        var outHost = Kit.Card(outBox);
        Grid.SetRow(outHost, 1); right.Children.Add(outHost);
        Grid.SetColumn(right, 1); root.Children.Add(right);
        return root;
    }

    // ---------------- 文件管理 ----------------
    private UIElement BuildFiles()
    {
        var panel = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = new GridLength(1, GridUnitType.Star) } }, RowSpacing = 8 };
        var listPanel = new StackPanel { Spacing = 6 };
        var listScroll = new ScrollViewer { Content = listPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Enabled, HorizontalScrollMode = ScrollMode.Disabled };
        var pathBox = Kit.Input(_filePath ?? "/data/local/tmp", "设备路径，如 /data/local/tmp");
        pathBox.Width = 340;
        pathBox.KeyDown += async (_, e) => { if (e.Key == VirtualKey.Enter) { _filePath = pathBox.Text.Trim(); await RefreshFilesAsync(); } };
        async Task RefreshFilesAsync()
        {
            var path = string.IsNullOrWhiteSpace(_filePath) ? "/" : _filePath!;
            listPanel.Children.Clear();
            listPanel.Children.Add(Kit.Cap("正在列出 " + path + " …"));
            try
            {
                _files = await ToolboxService.Shared.ListDirectoryAsync(_serial, path);
                RenderFiles(listPanel);
            }
            catch (Exception ex) { listPanel.Children.Clear(); listPanel.Children.Add(Kit.Body("读取目录失败：" + ex.Message)); }
        }
        async Task GoAsync(string p) { _filePath = p; pathBox.Text = p; await RefreshFilesAsync(); }
        async Task UploadAsync()
        {
            var files = await Ui.PickFilesAsync(Ui.Hwnd);
            foreach (var f in files)
            {
                try { await ToolboxService.Shared.UploadFileAsync(_serial, f, _filePath ?? "/data/local/tmp"); Ui.Success("已上传 " + Path.GetFileName(f)); }
                catch (Exception ex) { Ui.Error("上传失败：" + ex.Message); }
            }
            await RefreshFilesAsync();
        }
        async Task DownloadAsync(FileEntryItem item)
        {
            var dir = ToolLocator.DefaultDownloadDir;
            Directory.CreateDirectory(dir);
            try { await ToolboxService.Shared.DownloadFileAsync(_serial, item.FullPath, dir); Ui.Success("已下载到 " + dir); }
            catch (Exception ex) { Ui.Error("下载失败：" + ex.Message); }
        }
        async Task DeleteAsync(FileEntryItem item)
        {
            if (!await Kit.Confirm("删除确认", $"确定要删除 {(item.IsDirectory ? "目录" : "文件")} 吗？\n\n{item.FullPath}\n\n此操作不可撤销。", "删除", "取消")) return;
            try { await ToolboxService.Shared.DeleteAsync(_serial, item.FullPath, true); Ui.Success("已删除"); await RefreshFilesAsync(); }
            catch (Exception ex) { Ui.Error("删除失败：" + ex.Message); }
        }
        async Task RenameAsync(FileEntryItem item)
        {
            var newName = await Ui.PromptTextAsync(Kit.CurrentXamlRoot(), "重命名", item.Name, "新名称");
            if (string.IsNullOrWhiteSpace(newName) || newName == item.Name) return;
            try { await ToolboxService.Shared.RenameAsync(_serial, item.FullPath, newName!); Ui.Success("已重命名"); await RefreshFilesAsync(); }
            catch (Exception ex) { Ui.Error("重命名失败：" + ex.Message); }
        }
        async Task EditAsync(FileEntryItem item)
        {
            string content;
            try { content = await ToolboxService.Shared.ReadTextFileAsync(_serial, item.FullPath); }
            catch (Exception ex) { Ui.Error("读取失败：" + ex.Message); return; }
            var box = Kit.MonoBox(content, 460, false); box.Width = 760;
            var panelEdit = Kit.Col(8, Kit.Cap("文件：" + item.FullPath + "（仅支持文本文件，保存后将覆盖设备文件）"), box);
            if (await Kit.ShowDialog("编辑文件", panelEdit, "保存", "取消", width: 800) == ContentDialogResult.Primary)
            {
                try
                {
                    var tmp = Path.Combine(ToolLocator.WorkspaceDir, "edit_" + Guid.NewGuid().ToString("N") + ".txt");
                    await File.WriteAllTextAsync(tmp, box.Text);
                    var r = await HdcService.Shared.FileSendAsync(_serial, tmp, item.FullPath);
                    try { File.Delete(tmp); } catch { }
                    if (r.Success) Ui.Success("已保存到设备"); else Ui.Error("保存失败：" + (r.Error + r.Output));
                }
                catch (Exception ex) { Ui.Error("保存失败：" + ex.Message); }
            }
        }
        async Task NewFolderAsync()
        {
            var name = await Ui.PromptTextAsync(Kit.CurrentXamlRoot(), "新建文件夹", "", "文件夹名称");
            if (string.IsNullOrWhiteSpace(name)) return;
            try { await ToolboxService.Shared.CreateFolderAsync(_serial, _filePath ?? "/", name!); Ui.Success("已创建"); await RefreshFilesAsync(); }
            catch (Exception ex) { Ui.Error("创建失败：" + ex.Message); }
        }
        async Task ScreenshotAsync()
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "hdckit");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.jpeg");
                var local = await ToolboxService.Shared.TakeScreenshotAsync(_serial, path);
                Ui.Success("设备截屏已保存：" + path);
                Ui.OpenFile(local);
            }
            catch (Exception ex) { Ui.Error("截屏失败：" + ex.Message); }
        }
        async Task<List<string>> ListQuickAsync(string p) { return new List<string>(); }
        void Bind(StackPanel lp) { }
        var uploadBtn = Kit.Primary("上传文件", async () => await UploadAsync());
        var topBar = Kit.WrapRow(6,
            pathBox,
            Kit.Btn("前往", async () => { _filePath = pathBox.Text.Trim(); await RefreshFilesAsync(); }),
            Kit.Btn("上一级", async () => { var p = _filePath ?? "/"; var idx = p.TrimEnd('/').LastIndexOf('/'); await GoAsync(idx <= 0 ? "/" : p.TrimEnd('/')[..idx]); }),
            uploadBtn,
            Kit.Btn("新建文件夹", async () => await NewFolderAsync()),
            Kit.Btn("设备截屏", async () => await ScreenshotAsync()),
            Kit.Btn("刷新", async () => await RefreshFilesAsync()),
            Kit.Btn("/sdcard", async () => await GoAsync("/sdcard")),
            Kit.Btn("/data/local/tmp", async () => await GoAsync("/data/local/tmp"))
        );
        async void RenderFiles(StackPanel lp)
        {
            lp.Children.Clear();
            lp.Children.Add(Kit.Cap($"共 {_files.Count} 项 · {_filePath}"));
            if (_files.Count == 0) { lp.Children.Add(Kit.Body("目录为空")); return; }
            foreach (var item in _files.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                var captured = item;
                var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
                var left = new StackPanel { Spacing = 2 };
                left.Children.Add(new TextBlock { Text = (captured.IsDirectory ? "📁 " : "📄 ") + captured.Name, FontSize = 13, Foreground = Kit.B("HkText"), TextTrimming = TextTrimming.CharacterEllipsis });
                left.Children.Add(Kit.Cap($"{captured.Permissions}  {captured.ModifiedTime}  {captured.SizeText}"));
                row.Children.Add(left);
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                if (captured.IsDirectory) buttons.Children.Add(Kit.Primary("打开", async () => await GoAsync(captured.FullPath)));
                buttons.Children.Add(Kit.Btn("下载", async () => await DownloadAsync(captured)));
                if (!captured.IsDirectory && (captured.Kind == "text" || IsTextExt(captured.Name))) buttons.Children.Add(Kit.Btn("编辑", async () => await EditAsync(captured)));
                buttons.Children.Add(Kit.Btn("重命名", async () => await RenameAsync(captured)));
                buttons.Children.Add(Kit.Danger("删除", async () => await DeleteAsync(captured)));
                Grid.SetColumn(buttons, 1); row.Children.Add(buttons);
                lp.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = row });
            }
        }
        var refreshNow = new Func<Task>(async () => await RefreshFilesAsync());
        topBar.Children.Add(Kit.Btn("测试", () => { })); // placeholder removed below
        topBar.Children.RemoveAt(topBar.Children.Count - 1);
        panel.Children.Add(topBar);
        var listHost = CardHost(listScroll);
        Grid.SetRow(listHost, 1); panel.Children.Add(listHost);
        // 首次加载需在页面布局后触发
        _ = DispatcherQueue.TryEnqueue(async () => await refreshNow());
        return panel;
    }

    private static bool IsTextExt(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext is ".txt" or ".json" or ".xml" or ".conf" or ".cfg" or ".ini" or ".log" or ".prop" or ".sh" or ".rc" or ".list" or ".csv" or ".yaml" or ".yml" or ".js" or ".ts" or ".html" or ".css" or ".md";
    }

    private static Border CardHost(UIElement child) => new Border { Style = (Style)Application.Current.Resources["HkCardStyle"], Padding = new Thickness(10), Child = child };

    // ---------------- 应用管理 ----------------
    private UIElement BuildApps()
    {
        var panel = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = new GridLength(1, GridUnitType.Star) } }, RowSpacing = 8 };
        var keyword = Kit.Input("", "搜索应用名称 / 包名…");
        keyword.Width = 220;
        var listPanel = new StackPanel { Spacing = 6 };
        var listScroll = new ScrollViewer { Content = listPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Enabled, HorizontalScrollMode = ScrollMode.Disabled };
        async Task RefreshAppsAsync()
        {
            listPanel.Children.Clear();
            listPanel.Children.Add(Kit.Cap("正在读取应用列表…"));
            try
            {
                _apps = await DeviceService.Shared.GetInstalledAppsAsync(_serial, _includeSystemApps);
                RenderApps();
            }
            catch (Exception ex) { listPanel.Children.Clear(); listPanel.Children.Add(Kit.Body("读取失败：" + ex.Message)); }
        }
        void RenderApps()
        {
            listPanel.Children.Clear();
            var kw = (keyword.Text ?? "").Trim().ToLowerInvariant();
            var filtered = _apps.Where(a => kw == "" || a.Label.ToLowerInvariant().Contains(kw) || a.BundleName.ToLowerInvariant().Contains(kw)).ToList();
            listPanel.Children.Add(Kit.Cap($"共 {filtered.Count} 个应用（{(_includeSystemApps ? "含系统应用" : "仅第三方应用")}）"));
            foreach (var app in filtered)
            {
                var a = app;
                var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
                var left = new StackPanel { Spacing = 2 };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                titleRow.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(a.Label) ? a.BundleName : a.Label, FontSize = 13, Foreground = Kit.B("HkText") });
                if (a.IsRunning) titleRow.Children.Add(Kit.Pill("运行中", "#22C55E", "#163A23"));
                if (a.IsSystem) titleRow.Children.Add(Kit.Pill("系统", "#95A0B4", "#252C38"));
                left.Children.Add(titleRow);
                left.Children.Add(Kit.Cap($"{a.BundleName}  ·  v{a.VersionName} ({a.VersionCode})" + (a.IsRunning ? $"  ·  PID {a.Pid}" : "")));
                row.Children.Add(left);
                var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                btns.Children.Add(Kit.Primary("启动", async () =>
                {
                    var r = await HdcService.Shared.ShellAsync(_serial, $"aa start -a EntryAbility -b {a.BundleName}");
                    if (!r.Success || r.Output.Contains("error", StringComparison.OrdinalIgnoreCase)) Ui.Warn("启动结果：" + (r.Output + r.Error).Trim()); else Ui.Success("已尝试启动 " + a.BundleName);
                    await RefreshAppsAsync();
                }));
                btns.Children.Add(Kit.Btn("停止", async () =>
                {
                    await HdcService.Shared.ShellAsync(_serial, $"aa force-stop {a.BundleName}");
                    Ui.Success("已停止 " + a.BundleName);
                    await RefreshAppsAsync();
                }));
                btns.Children.Add(Kit.Btn("详情", async () =>
                {
                    var r = await HdcService.Shared.ShellAsync(_serial, $"bm dump -n {a.BundleName}");
                    var s = r.Output.Length > 12000 ? r.Output[..12000] + "\n…（已截断）" : r.Output;
                    var detailBox = Kit.MonoBox(s, 460, false); detailBox.Width = 720; await Kit.ShowDialog("应用详情 · " + a.BundleName, detailBox, "关闭", width: 760);
                }));
                if (!a.IsSystem)
                {
                    btns.Children.Add(Kit.Danger("卸载", async () =>
                    {
                        if (!await Kit.Confirm("卸载应用", $"确定从设备卸载 {a.Label} ({a.BundleName}) 吗？", "卸载")) return;
                        var r = await HdcService.Shared.UninstallAsync(_serial, a.BundleName);
                        if (r.Success) Ui.Success("已卸载 " + a.BundleName); else Ui.Error("卸载失败：" + (r.Output + r.Error));
                        await RefreshAppsAsync();
                    }));
                }
                Grid.SetColumn(btns, 1); row.Children.Add(btns);
                listPanel.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = row });
            }
        }
        async Task InstallAsync()
        {
            var path = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".hap" });
            if (path == null) return;
            try
            {
                Ui.Toast("正在安装 " + Path.GetFileName(path) + " …");
                var r = await HdcService.Shared.InstallAsync(_serial, path);
                if (r.Success && !(r.Output + r.Error).Contains("failed", StringComparison.OrdinalIgnoreCase)) Ui.Success("安装成功：" + Path.GetFileName(path)); else Ui.Error("安装失败：" + (r.Output + r.Error).Trim());
            }
            catch (Exception ex) { Ui.Error(ex.Message); }
            await RefreshAppsAsync();
        }
        var includeToggle = new CheckBox { Content = "显示系统应用", Foreground = Kit.B("HkText"), IsChecked = false };
        includeToggle.Checked += async (_, _) => { _includeSystemApps = true; await RefreshAppsAsync(); };
        includeToggle.Unchecked += async (_, _) => { _includeSystemApps = false; await RefreshAppsAsync(); };
        keyword.TextChanged += (_, _) => { if (_apps.Count > 0) RenderApps(); };
        var top = Kit.WrapRow(6,
            keyword,
            Kit.Primary("刷新", async () => await RefreshAppsAsync()),
            Kit.Btn("安装 HAP…", async () => await InstallAsync()),
            includeToggle);
        panel.Children.Add(top);
        var appListHost = CardHost(listScroll);
        Grid.SetRow(appListHost, 1); panel.Children.Add(appListHost);
        _ = DispatcherQueue.TryEnqueue(async () => await RefreshAppsAsync());
        return panel;
    }

    // ---------------- 日志 ----------------
    private UIElement BuildLogs()
    {
        var panel = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }, new RowDefinition { Height = GridLength.Auto } }, RowSpacing = 8 };
        var filterBox = Kit.Input("", "关键字过滤…");
        filterBox.Width = 200;
        var levelCombo = Kit.Combo(new[] { "全部级别", "DEBUG (D)", "INFO (I)", "WARN (W)", "ERROR (E)", "FATAL (F)" }, 0);
        var tagBox = Kit.Input("", "TAG 过滤（如 PowerManager）");
        tagBox.Width = 180;
        var countText = Kit.Cap("未启动");
        var listPanel = new StackPanel { Spacing = 2 };
        var listScroll = new ScrollViewer { Content = listPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Enabled, HorizontalScrollMode = ScrollMode.Disabled };
        bool matches(LogEntry e)
        {
            var kw = (filterBox.Text ?? "").Trim();
            if (kw != "" && !e.Raw.Contains(kw, StringComparison.OrdinalIgnoreCase)) return false;
            var tag = (tagBox.Text ?? "").Trim();
            if (tag != "" && !e.Tag.Contains(tag, StringComparison.OrdinalIgnoreCase)) return false;
            string want = levelCombo.SelectedIndex switch { 1 => "D", 2 => "I", 3 => "W", 4 => "E", 5 => "F", _ => "" };
            if (want != "" && e.Level != want) return false;
            return true;
        }
        void ApplyFilter()
        {
            listPanel.Children.Clear();
            _filteredLogs = _logs.Where(matches).TakeLast(800).ToList();
            countText.Text = $"已捕获 {_logs.Count} 条 · 显示 {_filteredLogs.Count} 条（最多显示最近 800 条）";
            foreach (var e in _filteredLogs)
            {
                var color = e.Level switch { "E" or "F" => "#EF4444", "W" => "#F59E0B", "D" => "#95A0B4", _ => "#E8ECF4" };
                var line = new TextBlock { Text = e.Display, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, Foreground = Ui.Brush(color), TextWrapping = TextWrapping.NoWrap, IsTextSelectionEnabled = true };
                listPanel.Children.Add(line);
            }
        }
        void OnEntry(LogEntry e)
        {
            App.Main?.DispatcherQueue.TryEnqueue(() =>
            {
                _logs.Add(e);
                while (_logs.Count > 5000) _logs.RemoveAt(0);
                if (matches(e)) { listPanel.Children.Add(new TextBlock { Text = e.Display, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, Foreground = Ui.Brush(e.Level switch { "E" or "F" => "#EF4444", "W" => "#F59E0B", "D" => "#95A0B4", _ => "#E8ECF4" }), TextWrapping = TextWrapping.NoWrap, IsTextSelectionEnabled = true }); if (listPanel.Children.Count > 900) listPanel.Children.RemoveAt(0); }
                if (_logs.Count % 20 == 0) countText.Text = $"已捕获 {_logs.Count} 条 · 显示 {listPanel.Children.Count} 条";
            });
        }
        void StartHilog()
        {
            if (_hilogRunning) return;
            try
            {
                _hilog = new HilogStream(_serial);
                _hilog.Entry += OnEntry;
                _hilogRunning = true;
                countText.Text = "日志流已启动，正在接收…";
            }
            catch (Exception ex) { Ui.Error("启动日志流失败：" + ex.Message); }
        }
        void StopHilog()
        {
            _hilogRunning = false;
            var h = _hilog; _hilog = null;
            try { h?.Dispose(); } catch { }
            if (_tabIndex == 4) countText.Text = $"日志流已停止 · 已捕获 {_logs.Count} 条";
        }
        filterBox.TextChanged += (_, _) => ApplyFilter();
        tagBox.TextChanged += (_, _) => ApplyFilter();
        levelCombo.SelectionChanged += (_, _) => ApplyFilter();
        var startBtn = Kit.Primary("开始抓取", () => StartHilog());
        var stopBtn = Kit.Btn("停止", () => StopHilog());
        var clearBtn = Kit.Btn("清空", () => { _logs.Clear(); listPanel.Children.Clear(); countText.Text = "已清空"; });
        var saveBtn = Kit.Btn("导出日志…", async () =>
        {
            if (_logs.Count == 0) { Ui.Warn("暂无日志"); return; }
            var path = Path.Combine(ToolLocator.LogDir, $"hilog_{Path.GetFileNameWithoutExtension(_deviceName)}_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            await File.WriteAllLinesAsync(path, _logs.Select(e => e.Raw));
            Ui.Success("日志已导出：" + path);
            Ui.OpenFolder(ToolLocator.LogDir);
        });
        var top = Kit.WrapRow(6, startBtn, stopBtn, clearBtn, saveBtn, filterBox, tagBox, levelCombo);
        panel.Children.Add(top);
        var logListHost = CardHost(listScroll);
        Grid.SetRow(logListHost, 1); panel.Children.Add(logListHost);
        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bottom.Children.Add(countText);
        bottom.Children.Add(Kit.Cap("日志为 hdc shell hilog 的实时输出，支持按级别 / TAG / 关键字过滤与导出。"));
        Grid.SetRow(bottom, 2); panel.Children.Add(bottom);
        StartHilog();
        return panel;
    }

    // ---------------- 媒体 ----------------
    private UIElement BuildMedia()
    {
        var panel = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = new GridLength(1, GridUnitType.Star) } }, RowSpacing = 8 };
        var listPanel = new StackPanel { Spacing = 6 };
        var listScroll = new ScrollViewer { Content = listPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Enabled, HorizontalScrollMode = ScrollMode.Disabled };
        var info = Kit.Cap("扫描设备中的图片 / 视频 / 音频文件（/storage/media、/storage/Users、/sdcard/DCIM、Pictures、Movies、Music、Download）");
        async Task ScanAsync()
        {
            listPanel.Children.Clear();
            listPanel.Children.Add(Kit.Cap("正在扫描设备媒体文件…"));
            try
            {
                _media = await ToolboxService.Shared.ScanMediaAsync(_serial);
                RenderMedia();
            }
            catch (Exception ex) { listPanel.Children.Clear(); listPanel.Children.Add(Kit.Body("扫描失败：" + ex.Message)); }
        }
        void RenderMedia()
        {
            listPanel.Children.Clear();
            var groups = _media.GroupBy(m => m.Kind).ToList();
            listPanel.Children.Add(Kit.Cap($"共发现 {_media.Count} 个媒体文件"));
            foreach (var g in groups)
            {
                listPanel.Children.Add(Kit.Section(g.Key switch { "image" => "图片", "video" => "视频", "audio" => "音频", _ => "其他" }));
                foreach (var m in g.Take(500))
                {
                    var item = m;
                    var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
                    var left = new StackPanel { Spacing = 2 };
                    left.Children.Add(new TextBlock { Text = item.Name, FontSize = 13, Foreground = Kit.B("HkText") });
                    left.Children.Add(Kit.Cap($"{item.SizeText}  {item.ModifiedTime}  {item.Path}"));
                    row.Children.Add(left);
                    var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    btns.Children.Add(Kit.Btn("下载", async () =>
                    {
                        var dir = Path.Combine(ToolLocator.DefaultDownloadDir, "媒体");
                        Directory.CreateDirectory(dir);
                        try
                        {
                            await ToolboxService.Shared.DownloadFileAsync(_serial, item.Path, dir);
                            var local = Path.Combine(dir, Path.GetFileName(item.Path));
                            Ui.Success("已下载：" + local);
                            Ui.OpenFile(local);
                        }
                        catch (Exception ex) { Ui.Error("下载失败：" + ex.Message); }
                    }));
                    Grid.SetColumn(btns, 1); row.Children.Add(btns);
                    listPanel.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = row });
                }
            }
        }
        var top = Kit.WrapRow(6, Kit.Primary("扫描媒体", async () => await ScanAsync()), Kit.Btn("打开下载目录", () => Ui.OpenFolder(Path.Combine(ToolLocator.DefaultDownloadDir, "媒体"))));
        panel.Children.Add(top);
        Grid.SetRow(info, 1); panel.Children.Add(info);
        var mediaListHost = CardHost(listScroll);
        Grid.SetRow(mediaListHost, 2); panel.Children.Add(mediaListHost);
        return panel;
    }
}
