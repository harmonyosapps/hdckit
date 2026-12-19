using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace HoKit.WinUI.Views;

public sealed class RepositoryPage : Page
{
    private static readonly string[] PresetCategories = { "", "工具", "影音", "阅读", "社交", "效率", "开发", "游戏", "生活" };
    private static readonly (string Label, string Value)[] SortOptions =
    {
        ("最热门", "popular"), ("精选推荐", "featured"), ("Star 最多", "stars"), ("最近更新", "updated"), ("名称排序", "name")
    };

    private readonly StackPanel _listPanel = new() { Spacing = 8 };
    private readonly TextBlock _status = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary") };
    private readonly ProgressBar _progress = new() { Visibility = Visibility.Collapsed, Minimum = 0, Maximum = 100 };
    private readonly TextBox _endpoint = Kit.Input(RepositoryService.Shared.Endpoint, "仓库服务地址，例如 https://hokit.sparkcove.cn/api/hokit-admin");
    private readonly TextBox _search = Kit.Input("", "搜索应用名称 / 包名 / 标签…");
    private readonly ComboBox _sort = new() { MinWidth = 130 };
    private readonly StackPanel _categoryPanel = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly Button _loadMoreBtn;
    private readonly Dictionary<string, Button> _categoryBtns = new();
    private readonly HashSet<string> _activeDownloads = new();
    private readonly HashSet<string> _activeInstalls = new();
    private readonly Dictionary<string, CardUi> _cardStates = new();
    private sealed class CardUi
    {
        public Button InstallBtn = null!;
        public Button DownloadBtn = null!;
        public StackPanel ProgressPanel = null!;
        public ProgressBar ProgressBar = null!;
        public TextBlock ProgressText = null!;
    }
    private Func<string?, Task<string>> _pickDevice = null!;
    private CancellationTokenSource? _loadCts;
    private List<RepositoryItem> _all = new();
    private string _selectedCategory = "";
    private string _selectedSort = "popular";
    private int _page;
    private long _total;
    private bool _loading;
    private bool _loadedOnce;

    public RepositoryPage()
    {
        var root = new StackPanel { Spacing = 12 };
        _loadMoreBtn = Kit.Btn("加载更多", async () => await LoadMoreSafeAsync());
        root.Children.Add(Kit.Title("应用仓库"));
        root.Children.Add(Kit.Cap("浏览并下载 HoKit 应用仓库中的 HarmonyOS 应用包（HAP），支持搜索、分类、排序、分页、下载校验、一键安装与重签名。"));

        var (devicePanel, _, pick) = Kit.DeviceSelector();
        _pickDevice = pick;

        _search.Width = 300;
        _search.KeyDown += async (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; await LoadPageAsync(1, false); } };

        foreach (var (label, value) in SortOptions) _sort.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        _sort.SelectedIndex = 0;
        _sort.SelectionChanged += async (_, _) => { if (_sort.SelectedItem is ComboBoxItem { Tag: string v }) { _selectedSort = v; if (_loadedOnce) await LoadPageAsync(1, false); } };

        BuildCategoryButtons();

        var endpointRow = Kit.Row(8, _endpoint, Kit.Btn("应用地址", async () => { RepositoryService.Shared.Endpoint = _endpoint.Text.Trim(); await LoadPageAsync(1, false); }), Kit.Btn("恢复默认", async () => { _endpoint.Text = RepositoryService.DefaultEndpoint; RepositoryService.Shared.Endpoint = RepositoryService.DefaultEndpoint; await LoadPageAsync(1, false); }));
        endpointRow.Visibility = Visibility.Collapsed;

        var topCard = Kit.Card(
            Kit.Row(8, _search, Kit.Primary("搜索", async () => await LoadPageAsync(1, false)), _sort, Kit.Btn("刷新", async () => await LoadPageAsync(1, false)), Kit.Btn("安装本地 HAP…", async () => await InstallLocalAsync()), Kit.Btn("服务设置", () => endpointRow.Visibility = endpointRow.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible)),
            _categoryPanel,
            endpointRow,
            new Grid
            {
                ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } },
                Children = { _summary }
            },
            devicePanel,
            _progress,
            _status);
        root.Children.Add(topCard);
        root.Children.Add(_listPanel);
        var moreRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 12) };
        _loadMoreBtn.Visibility = Visibility.Collapsed;
        moreRow.Children.Add(_loadMoreBtn);
        root.Children.Add(moreRow);

        Content = Kit.Scroll(root);
        Loaded += (_, _) => { if (!_loadedOnce) _ = LoadPageAsync(1, false); };
    }

    private async Task LoadMoreSafeAsync() => await LoadPageAsync(_page + 1, true);

    private void BuildCategoryButtons()
    {
        _categoryPanel.Children.Clear();
        _categoryBtns.Clear();
        foreach (var cat in PresetCategories)
        {
            var c = cat;
            var label = c == "" ? "全部" : c;
            var b = new Button { Content = label, Tag = c, CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 5, 12, 5), FontSize = 12 };
            b.Click += async (_, _) => { _selectedCategory = c; UpdateCategoryStyles(); await LoadPageAsync(1, false); };
            _categoryBtns[c] = b;
            _categoryPanel.Children.Add(b);
        }
        UpdateCategoryStyles();
    }

    private void UpdateCategoryStyles()
    {
        foreach (var (cat, b) in _categoryBtns)
        {
            var on = cat == _selectedCategory;
            b.Background = on ? Kit.B("HkAccent") : Kit.B("HkCardHover");
            b.Foreground = on ? Ui.Brush("#FFFFFF") : Kit.B("HkText");
            b.BorderBrush = Kit.B("HkBorder");
            b.BorderThickness = new Thickness(1);
        }
    }

    private async Task LoadPageAsync(int page, bool append)
    {
        if (_loading) return;
        _loading = true;
        try
        {
            _loadCts?.Cancel();
            _loadCts = new CancellationTokenSource();
            var ct = _loadCts.Token;
            var ep = _endpoint.Text.Trim();
            RepositoryService.Shared.Endpoint = string.IsNullOrWhiteSpace(ep) ? RepositoryService.DefaultEndpoint : ep;
            _progress.Visibility = Visibility.Visible; _progress.IsIndeterminate = !append; _progress.Value = 0;
            _status.Text = append ? $"正在加载第 {page} 页…" : "正在从 HoKit 应用仓库加载目录…";
            if (!append) { _all.Clear(); _listPanel.Children.Clear(); _cardStates.Clear(); _summary.Text = ""; _loadMoreBtn.Visibility = Visibility.Collapsed; }
            var res = await RepositoryService.Shared.FetchPageAsync(_search.Text.Trim(), _selectedCategory, _selectedSort, page, 24, ct);
            _page = res.Page;
            _total = res.Total;
            if (append) _all.AddRange(res.Items); else _all = res.Items;
            _summary.Text = $"共 {_total} 个应用 · 第 {_page} 页 · 已显示 {_all.Count} 个";
            _status.Text = _all.Count > 0 ? $"✓ 已加载 {_all.Count} 个应用（{DateTime.Now:HH:mm:ss}）" : "仓库已连接，但没有符合条件的应用；试试其他关键词或分类。";
            _loadMoreBtn.Visibility = res.HasMore ? Visibility.Visible : Visibility.Collapsed;
            Render();
            _loadedOnce = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _status.Text = $"加载失败：{ex.Message}\n请确认网络可用，或点击“服务设置”检查仓库地址（默认：{RepositoryService.DefaultEndpoint}）。";
            if (!append)
            {
                _listPanel.Children.Clear();
                _listPanel.Children.Add(Kit.Card(Kit.Body("无法加载应用仓库目录。\n\n• 检查本机网络或代理是否能访问 hokit.sparkcove.cn；\n• 可以点击“安装本地 HAP…”直接安装本地包；\n• 也可以到“应用重签名”对本地 HAP 重签并安装。")));
            }
        }
        finally
        {
            _loading = false;
            _progress.IsIndeterminate = false;
            _progress.Visibility = Visibility.Collapsed;
        }
    }

    private void Render()
    {
        _listPanel.Children.Clear();
        if (_all.Count == 0)
        {
            _listPanel.Children.Add(Kit.Card(Kit.Body("没有找到应用。试试清空搜索词或切换到“全部”分类。")));
            return;
        }
        foreach (var item in _all) _listPanel.Children.Add(BuildCard(item));
    }

    private Border BuildCard(RepositoryItem item)
    {
        var sp = new StackPanel { Spacing = 6 };
        var head = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 12 };
        var iconBox = new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(10), Background = Kit.B("HkInput"), BorderBrush = Kit.B("HkBorder"), BorderThickness = new Thickness(1) };
        if (!string.IsNullOrWhiteSpace(item.IconUrl))
        {
            try { iconBox.Child = new Image { Source = new BitmapImage(new Uri(item.IconUrl)), Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill }; } catch { }
        }
        if (iconBox.Child == null) iconBox.Child = new TextBlock { Text = "APP", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Kit.B("HkTextSecondary"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(iconBox);

        var info = new StackPanel { Spacing = 3 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleRow.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(item.Title) ? item.BundleName : item.Title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Kit.B("HkText"), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420 });
        if (item.Featured) titleRow.Children.Add(Kit.Pill("精选", "#F59E0B", "#3B2A08"));
        if (!string.IsNullOrEmpty(item.Version)) titleRow.Children.Add(Kit.Pill("v" + item.Version.TrimStart('v', 'V'), "#4F8CFF", "#1D2F55"));
        if (!string.IsNullOrEmpty(item.Category)) titleRow.Children.Add(Kit.Pill(item.Category, "#95A0B4", "#252C38"));
        info.Children.Add(titleRow);
        var metaParts = new List<string>();
        if (!string.IsNullOrEmpty(item.BundleName)) metaParts.Add(item.BundleName);
        if (!string.IsNullOrEmpty(item.Author)) metaParts.Add("作者 " + item.Author);
        if (item.Size > 0) metaParts.Add(item.SizeText);
        if (item.Downloads > 0) metaParts.Add("下载 " + item.DownloadsText);
        if (!string.IsNullOrEmpty(item.DateText)) metaParts.Add("更新于 " + item.DateText);
        info.Children.Add(Kit.Cap(string.Join("  ·  ", metaParts)));
        if (!string.IsNullOrEmpty(item.Description)) info.Children.Add(new TextBlock { Text = item.Description, FontSize = 13, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrEmpty(item.TagsText)) info.Children.Add(Kit.Cap("标签：" + string.Join(" · ", item.TagsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(8))));
        Grid.SetColumn(info, 1); head.Children.Add(info);

        var quick = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        var installBtn = Kit.Primary("下载并安装", async () => await DownloadAndInstallAsync(item));
        quick.Children.Add(installBtn);
        Grid.SetColumn(quick, 2); head.Children.Add(quick);
        sp.Children.Add(head);

        var cardProgress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 4, Visibility = Visibility.Collapsed };
        var cardProgressText = new TextBlock { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var progressPanel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        progressPanel.Children.Add(cardProgress);
        progressPanel.Children.Add(cardProgressText);
        sp.Children.Add(progressPanel);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Button dlBtn = null!;
        dlBtn = Kit.Btn("仅下载", async () =>
        {
            dlBtn.IsEnabled = false;
            _cardStates.TryGetValue(item.Id, out var cardUi);
            try { var p = await DownloadAsync(item, cardUi); if (p != null) Ui.Success("下载完成：" + Path.GetFileName(p)); }
            finally { dlBtn.IsEnabled = true; }
        });
        _cardStates[item.Id] = new CardUi { InstallBtn = installBtn, DownloadBtn = dlBtn, ProgressPanel = progressPanel, ProgressBar = cardProgress, ProgressText = cardProgressText };
        btns.Children.Add(dlBtn);
        btns.Children.Add(Kit.Btn("详情", async () => await ShowDetailAsync(item)));
        btns.Children.Add(Kit.Btn("重签此包…", async () =>
        {
            _cardStates.TryGetValue(item.Id, out var cardUi);
            try { var p = await DownloadAsync(item, cardUi); if (p != null) App.Main?.NavigateTo("signing", p); }
            catch (Exception ex) { Ui.Error(ex.Message); }
        }));
        if (!string.IsNullOrEmpty(item.RepoUrl)) btns.Children.Add(Kit.Btn("打开项目主页", () => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(item.RepoUrl) { UseShellExecute = true }); } catch (Exception ex) { Ui.Error(ex.Message); } }));
        sp.Children.Add(btns);
        return Kit.Card(sp);
    }

    private async Task ShowDetailAsync(RepositoryItem item)
    {
        var panel = new StackPanel { Spacing = 8, Width = 600 };
        panel.Children.Add(Kit.Row(8, Kit.Pill(string.IsNullOrEmpty(item.Category) ? "未分类" : item.Category), Kit.Pill("v" + (string.IsNullOrEmpty(item.Version) ? "?" : item.Version.TrimStart('v', 'V'))), item.Featured ? Kit.Pill("精选", "#F59E0B", "#3B2A08") : new Border()));
        panel.Children.Add(Kit.InfoGrid(
            ("应用名称", string.IsNullOrEmpty(item.Title) ? "—" : item.Title),
            ("包名", string.IsNullOrEmpty(item.BundleName) ? "—" : item.BundleName),
            ("作者 / 发布者", string.IsNullOrEmpty(item.Author) ? "—" : item.Author),
            ("版本", string.IsNullOrEmpty(item.Version) ? "—" : item.Version),
            ("大小", item.SizeText),
            ("下载量", item.DownloadsText),
            ("更新时间", string.IsNullOrEmpty(item.DateText) ? "—" : item.DateText),
            ("开源协议", string.IsNullOrEmpty(item.License) ? "—" : item.License),
            ("最低 API", string.IsNullOrEmpty(item.MinApi) ? "—" : item.MinApi),
            ("设备类型", string.IsNullOrEmpty(item.DeviceTypesText) ? "—" : item.DeviceTypesText)));
        if (!string.IsNullOrEmpty(item.Description))
        {
            panel.Children.Add(Kit.Section("简介"));
            panel.Children.Add(new TextBlock { Text = item.Description, FontSize = 13, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap });
        }
        if (!string.IsNullOrEmpty(item.TagsText)) { panel.Children.Add(Kit.Cap("标签：" + item.TagsText)); }
        if (!string.IsNullOrEmpty(item.PermissionsText)) { panel.Children.Add(Kit.Section("权限")); panel.Children.Add(Kit.Cap(item.PermissionsText)); }
        if (!string.IsNullOrEmpty(item.ReleaseNotes)) { panel.Children.Add(Kit.Section("更新说明")); panel.Children.Add(new TextBlock { Text = item.ReleaseNotes, FontSize = 13, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap }); }
        if (!string.IsNullOrEmpty(item.Sha256)) panel.Children.Add(Kit.Cap("SHA-256：" + item.Sha256));
        panel.Children.Add(Kit.Cap("下载地址：" + item.DownloadUrl));
        await Kit.ShowDialog("应用详情 · " + (string.IsNullOrEmpty(item.Title) ? item.BundleName : item.Title), panel, "关闭", width: 660);
    }

    private static void SetCardProgress(CardUi? ui, bool visible, bool indeterminate, double value, string text)
    {
        if (ui == null) return;
        ui.ProgressPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ui.ProgressBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ui.ProgressText.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        ui.ProgressBar.IsIndeterminate = indeterminate;
        if (!indeterminate) ui.ProgressBar.Value = Math.Clamp(value, 0, 100);
        ui.ProgressText.Text = text;
        ui.ProgressText.Foreground = text.StartsWith("✗") ? Ui.Brush("#EF4444") : text.StartsWith("✓") ? Ui.Brush("#22C55E") : Kit.B("HkTextSecondary");
    }

    private static string FirstLine(string s)
    {
        var line = (s ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0) ?? "";
        return line.Length > 240 ? line[..240] + "…" : line;
    }

    private async Task<string?> DownloadAsync(RepositoryItem item, CardUi? ui = null)
    {
        var key = item.Id + "|" + item.DownloadUrl;
        if (_activeDownloads.Contains(key)) { Ui.Toast("该应用正在下载中…"); return null; }
        _activeDownloads.Add(key);
        _progress.Visibility = Visibility.Visible; _progress.IsIndeterminate = false; _progress.Value = 0;
        SetCardProgress(ui, true, false, 0, "准备下载…");
        try
        {
            var progress = new Progress<(int Percent, string Message)>(p =>
            {
                _progress.Value = p.Percent; _status.Text = p.Message;
                SetCardProgress(ui, true, false, p.Percent, p.Message);
            });
            var path = await RepositoryService.Shared.DownloadAsync(item, progress);
            _status.Text = "下载完成：" + path;
            SetCardProgress(ui, true, false, 100, "下载完成");
            return path;
        }
        catch (Exception ex)
        {
            _status.Text = "下载失败：" + ex.Message;
            SetCardProgress(ui, true, false, 100, "✗ 下载失败：" + ex.Message);
            Ui.Error("下载失败：" + ex.Message);
            return null;
        }
        finally { _activeDownloads.Remove(key); _progress.Visibility = Visibility.Collapsed; }
    }

    private async Task DownloadAndInstallAsync(RepositoryItem item)
    {
        if (!_activeInstalls.Add(item.Id)) { Ui.Toast("该应用正在处理中，请稍候…"); return; }
        _cardStates.TryGetValue(item.Id, out var ui);
        string serial;
        try { serial = await _pickDevice(null); }
        catch (Exception ex) { Ui.Warn(ex.Message); _activeInstalls.Remove(item.Id); return; }
        var dev = DeviceService.Shared.Devices.FirstOrDefault(d => d.Serial == serial);
        if (ui != null) { ui.InstallBtn.IsEnabled = false; ui.InstallBtn.Content = "处理中…"; }
        try
        {
            SetCardProgress(ui, true, false, 0, "正在下载…");
            _status.Text = $"正在下载 {item.Title}…";
            var path = await DownloadAsync(item, ui);
            if (path == null) return;

            int overall = 45;
            var signProgress = new Progress<(int Percent, string Message)>(p =>
            {
                overall = 45 + (int)(Math.Clamp(p.Percent, 0, 100) * 0.38);
                SetCardProgress(ui, true, false, overall, $"自动签名：{p.Message}");
                _status.Text = $"{item.Title} · 自动签名：{p.Message}";
            });
            SetCardProgress(ui, true, true, 42, "下载完成，正在准备自动签名…");
            _status.Text = $"{item.Title} · 正在自动签名（华为云端证书）…";
            var signedPath = await RepositoryInstallService.AutoSignAsync(path, serial, dev?.Details?.Udid, signProgress);

            SetCardProgress(ui, true, true, 88, $"自动签名完成，正在推送到 {dev?.DisplayName ?? serial} 并安装…");
            _status.Text = $"{item.Title} · 自动签名完成，正在安装到设备…";
            Ui.Toast("自动签名完成，正在安装到设备…");
            var r = await HdcService.Shared.InstallAsync(serial, signedPath);
            var msg = (r.Output + "\n" + r.Error).Trim();
            bool ok = r.Success && !System.Text.RegularExpressions.Regex.IsMatch(msg, @"(^|\n)\s*error:|failed to install|no signature file", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            AppLog.Info("Repository", $"自动签名安装 {item.Title} 到 {serial}：exit={r.ExitCode} msg={msg}");
            if (ok)
            {
                SetCardProgress(ui, true, false, 100, $"✓ 已自动签名并安装到 {dev?.DisplayName ?? serial}");
                _status.Text = $"✓ 已自动签名并安装 {item.Title} 到 {dev?.DisplayName ?? serial}";
                Ui.Success("已自动签名并安装：" + item.Title);
            }
            else
            {
                var brief = FirstLine(msg);
                SetCardProgress(ui, true, false, 100, "✗ 安装失败：" + brief);
                _status.Text = $"安装失败 {item.Title}：{brief}";
                Ui.Error("安装失败：" + brief);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Repository", $"下载并安装 {item.Title} 失败：{ex.Message}");
            SetCardProgress(ui, true, false, 100, "✗ " + ex.Message);
            _status.Text = $"失败 {item.Title}：" + ex.Message;
            Ui.Error(ex.Message);
        }
        finally
        {
            _activeInstalls.Remove(item.Id);
            _progress.IsIndeterminate = false; _progress.Visibility = Visibility.Collapsed;
            if (ui != null) { ui.InstallBtn.IsEnabled = true; ui.InstallBtn.Content = "下载并安装"; }
        }
    }

    private async Task InstallFileAsync(string serial, string path)
    {
        _progress.Visibility = Visibility.Visible; _progress.IsIndeterminate = true;
        try
        {
            Ui.Toast("正在安装 " + Path.GetFileName(path) + " 到设备…");
            _status.Text = "正在安装：" + Path.GetFileName(path);
            var r = await HdcService.Shared.InstallAsync(serial, path);
            var msg = (r.Output + r.Error).Trim();
            AppLog.Info("Repository", $"安装 {Path.GetFileName(path)} 到 {serial}：exit={r.ExitCode} msg={msg}");
            var ok = r.Success && !msg.Contains("fail", StringComparison.OrdinalIgnoreCase) && !msg.Contains("error", StringComparison.OrdinalIgnoreCase);
            _status.Text = ok ? $"✓ 已安装 {Path.GetFileName(path)} 到 {serial}" : $"安装失败：{msg}";
            if (ok) Ui.Success("安装成功：" + Path.GetFileName(path)); else Ui.Error("安装失败：" + msg);
        }
        catch (Exception ex) { _status.Text = "安装异常：" + ex.Message; Ui.Error(ex.Message); }
        finally { _progress.IsIndeterminate = false; _progress.Visibility = Visibility.Collapsed; }
    }

    private async Task InstallLocalAsync()
    {
        var path = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".hap" });
        if (path == null) return;
        try
        {
            var serial = await _pickDevice(null);
            await InstallFileAsync(serial, path);
        }
        catch (Exception ex) { Ui.Error(ex.Message); }
    }
}