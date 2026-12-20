using System.Text;
using System.Text.Json;
using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace HoKit.WinUI.Views;

public sealed class InspectPage : Page
{
    private readonly StackPanel _root = new() { Spacing = 12 };
    private readonly TextBox _fileBox = Kit.Input("", "选择或拖拽 .hap / .app / .hsp 文件到此处");
    private readonly TextBlock _status = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _resultHost = new() { Spacing = 12 };
    private readonly StackPanel _tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _tabContent = new() { Spacing = 10 };
    private readonly List<Button> _tabs = new();
    private PackageSummary? _pkg;
    private int _tab = 0;
    private string _tabMode = "inspect";
    private readonly Grid _body = new();
    private Button _modeInspect = null!;
    private Button _modePatch = null!;
    private Border _inputCard = null!;

    public InspectPage()
    {
        AllowDrop = true;
        DragOver += (_, e) => { e.AcceptedOperation = DataPackageOperation.Copy; };
        Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            var f = items.OfType<StorageFile>().FirstOrDefault();
            if (f != null) { _fileBox.Text = f.Path; await ParseAsync(); }
        };

        _root.Children.Add(Kit.Row(10, Kit.Title("应用解析"), Kit.Pill("HAP / APP / HSP 深度解析 · 安全审计")));
        _root.Children.Add(Kit.Cap("解析 HarmonyOS 安装包的模块信息、权限清单、签名 Profile 与证书链、资源与文件结构，并生成安全审计评分。"));
        var inspectBar = new StackPanel { Spacing = 8 };
        _fileBox.Width = 560;
        _fileBox.KeyDown += async (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) await ParseAsync(); };
        inspectBar.Children.Add(Kit.WrapRow(8, _fileBox,
            Kit.Primary("解析", async () => await ParseAsync()),
            Kit.Btn("选择文件…", async () => { var p = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".hap", ".app", ".hsp" }); if (p != null) { _fileBox.Text = p; await ParseAsync(); } }),
            Kit.Btn("清空", () => { _pkg = null; _resultHost.Children.Clear(); _status.Text = ""; }),
            Kit.Btn("打开“应用重签名”", () => { if (_pkg != null) App.Main?.NavigateTo("signing", _pkg.FilePath); else App.Main?.NavigateTo("signing"); }),
            Kit.Btn("打开输出目录", () => Ui.OpenFolder(ToolLocator.DefaultOutputDir))));
        inspectBar.Children.Add(_status);
        _inputCard = Kit.Card(inspectBar);
        _modeInspect = Kit.Primary("应用解析", () => SwitchMode("inspect"));
        _modePatch = Kit.Btn("应用改包", () => SwitchMode("pack"));
        _root.Children.Add(Kit.Row(6, _modeInspect, _modePatch));
        _root.Children.Add(_inputCard);
        _root.Children.Add(_resultHost);
        Content = Kit.Scroll(_root);
        SwitchMode("inspect");
    }

    public void EnterWithFile(string path)
    {
        if (!File.Exists(path)) return;
        _fileBox.Text = path;
        _ = ParseAsync();
    }

    private void SwitchMode(string mode)
    {
        _tabMode = mode;
        _resultHost.Children.Clear();
        _pkg = null;
        _status.Text = "";
        _modeInspect.Style = (Style)Application.Current.Resources[mode == "inspect" ? "HkPrimaryButton" : "HkSecondaryButton"];
        _modePatch.Style = (Style)Application.Current.Resources[mode == "pack" ? "HkPrimaryButton" : "HkSecondaryButton"];
        _inputCard.Visibility = mode == "inspect" ? Visibility.Visible : Visibility.Collapsed;
        if (mode == "inspect")
        {
            _tabBar.Visibility = Visibility.Visible;
        }
        else
        {
            var panel = Kit.Card(
                Kit.Section("应用改包"),
                Kit.Body("改包功能开发中"),
                Kit.Cap("应用改包（修改包名、图标、权限、模块配置并重新打包）功能正在开发中，暂未开放。当前可以使用：\n• 应用解析：查看包结构、权限、签名与审计结果；\n• 应用重签名：对 HAP / HSP / APP 重新签名并可一键安装到设备；\n• 应用仓库与本机安装：安装本地 HAP 到设备。"));
            _resultHost.Children.Add(panel);
        }
    }

    private async Task ParseAsync()
    {
        var path = _fileBox.Text.Trim();
        if (path == "") { Ui.Warn("请先选择安装包文件"); return; }
        if (!File.Exists(path)) { _status.Text = "文件不存在：" + path; Ui.Warn("文件不存在"); return; }
        _status.Text = "正在解析 " + Path.GetFileName(path) + " …";
        _resultHost.Children.Clear();
        try
        {
            var info = await Task.Run(() => HapParserService.Shared.ParseAsync(path));
            _pkg = info;
            _status.Text = $"解析完成：{info.FileName} · {info.Format} · {info.SizeText} · 耗时 {DateTime.Now:HH:mm:ss}" + (string.IsNullOrEmpty(info.Error) ? "" : " · 注意：" + info.Error);
            BuildResult(info);
        }
        catch (Exception ex)
        {
            _status.Text = "解析失败：" + ex.Message;
            _resultHost.Children.Add(Kit.Card(Kit.Body("解析失败：" + ex.Message)));
            AppLog.Error("Inspect", "解析失败：" + ex);
        }
    }

    private void BuildResult(PackageSummary info)
    {
        _resultHost.Children.Clear();
        var head = new Grid { ColumnSpacing = 12 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (!string.IsNullOrEmpty(info.AppIconPath) && File.Exists(info.AppIconPath))
        {
            try
            {
                var img = new Image { Width = 64, Height = 64, Stretch = Stretch.Uniform, Source = new BitmapImage(new Uri(info.AppIconPath)) };
                head.Children.Add(new Border { CornerRadius = new CornerRadius(12), Background = Kit.B("HkCardHover"), Padding = new Thickness(4), Child = img });
            }
            catch { }
        }
        var titleCol = new StackPanel { Spacing = 3 };
        var trow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        trow.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(info.AppName) ? info.FileName : info.AppName, FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Kit.B("HkText") });
        trow.Children.Add(Kit.Pill(info.Format));
        trow.Children.Add(Kit.Pill("v" + info.VersionName));
        if (info.Debug) trow.Children.Add(Kit.Pill("debug", "#F59E0B", "#3A2A12"));
        if (!string.IsNullOrEmpty(info.BundleType)) trow.Children.Add(Kit.Pill(info.BundleType, "#95A0B4", "#252C38"));
        titleCol.Children.Add(trow);
        titleCol.Children.Add(Kit.Cap($"{info.BundleName} · {info.FileName} · {info.SizeText}" + (string.IsNullOrEmpty(info.Vendor) ? "" : " · " + info.Vendor)));
        titleCol.Children.Add(Kit.Row(6,
            Kit.Pill($"安全评分 {info.Score}/100", info.Score >= 80 ? "#22C55E" : info.Score >= 60 ? "#F59E0B" : "#EF4444", info.Score >= 80 ? "#163A23" : info.Score >= 60 ? "#3A2A12" : "#3A1A1A"),
            Kit.Pill($"高危 {info.HighRiskCount}", "#EF4444", "#3A1A1A"), Kit.Pill($"中危 {info.MediumRiskCount}", "#F59E0B", "#3A2A12"), Kit.Pill($"低危 {info.LowRiskCount}", "#EAB308", "#3A3212"),
            Kit.Pill(info.Signature.Signed ? "已签名 · " + info.Signature.DistributionLabel : "未签名", info.Signature.Signed ? "#4F8CFF" : "#95A0B4", info.Signature.Signed ? "#22345C" : "#252C38")));
        Grid.SetColumn(titleCol, 1); head.Children.Add(titleCol);
        _resultHost.Children.Add(Kit.Card(head));

        _tabs.Clear(); _tabBar.Children.Clear();
        var names = new[] { "概览", "模块与权限", "签名与审计", "文件树", "高级信息" };
        for (int i = 0; i < names.Length; i++)
        {
            int idx = i;
            var b = Kit.Btn(names[i], () => SelectTab(idx));
            _tabs.Add(b); _tabBar.Children.Add(b);
        }
        _resultHost.Children.Add(Kit.WrapRow(6, _tabBar));
        _resultHost.Children.Add(_tabContent);
        SelectTab(0);
    }

    private void SelectTab(int idx)
    {
        _tab = idx;
        for (int i = 0; i < _tabs.Count; i++) _tabs[i].Style = (Style)Application.Current.Resources[i == idx ? "HkPrimaryButton" : "HkSecondaryButton"];
        _tabContent.Children.Clear();
        if (_pkg == null) return;
        switch (idx)
        {
            case 0: BuildOverview(_pkg); break;
            case 1: BuildModulesAndPermissions(_pkg); break;
            case 2: BuildSignatureAndAudit(_pkg); break;
            case 3: BuildFileTree(_pkg); break;
            case 4: BuildAdvanced(_pkg); break;
        }
    }

    private void BuildOverview(PackageSummary info)
    {
        var grid = Kit.InfoGrid(
            ("应用名称", info.AppName), ("包名", info.BundleName), ("版本名称", info.VersionName), ("版本号", info.VersionCode),
            ("开发者", info.Vendor), ("包格式", info.Format), ("Bundle 类型", info.BundleType), ("安装方式", info.InstallerType),
            ("最低 API", $"{info.MinApiVersion} ({(int.TryParse(info.MinApiVersion, out var m) ? (m >= 60000000 ? "HarmonyOS 6+" : m >= 50000000 ? "API 12+" : "旧版本") : "—")})"),
            ("目标 API", info.TargetApiVersion + (string.IsNullOrEmpty(info.ApiReleaseType) ? "" : $" ({info.ApiReleaseType})")),
            ("支持设备", info.DeviceTypes), ("调试模式", info.Debug ? "是" : "否"),
            ("文件大小", $"{info.SizeText}（解压后 {FileEntryItem.FormatSize(info.UncompressedSize)}，共 {info.FileCount} 个文件）"),
            ("SHA-256", info.Sha256), ("文件路径", info.FilePath),
            ("资源语言", info.ResourceLocales), ("深色模式", info.HasDarkMode ? "支持" : "未检测到"),
            ("名称资源", info.LabelResource), ("图标资源", info.IconResource));
        var actions = Kit.WrapRow(6,
            Kit.Btn("复制解析报告", () => { Ui.CopyText(BuildTextReport(info)); Ui.Success("已复制文本报告到剪贴板"); }),
            Kit.Btn("导出 JSON 报告…", async () => await ExportReportAsync(info)),
            Kit.Btn("发送到应用重签名", () => App.Main?.NavigateTo("signing", info.FilePath)),
            Kit.Btn("用默认程序打开", () => Ui.OpenFile(info.FilePath)),
            Kit.Btn("打开所在目录", () => Ui.OpenFolder(Path.GetDirectoryName(info.FilePath) ?? "")));
        _tabContent.Children.Add(Kit.Card(Kit.Col(10, Kit.Section("基本信息"), grid, actions)));
        if (info.Composition.Count > 0)
            _tabContent.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("包组成"), Kit.InfoGrid(info.Composition.Select(k => (k.Key, k.Value)).ToArray()))));
        if (info.Capabilities.Count > 0)
            _tabContent.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("能力与扩展"), Kit.InfoGrid(info.Capabilities.Select(k => (k.Key, k.Value)).ToArray()))));
    }

    private void BuildModulesAndPermissions(PackageSummary info)
    {
        var mods = new StackPanel { Spacing = 6 };
        mods.Children.Add(Kit.Section($"模块（{info.Modules.Count}）"));
        if (info.Modules.Count == 0) mods.Children.Add(Kit.Cap("未解析到模块信息"));
        foreach (var m in info.Modules)
        {
            mods.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["HkListItem"],
                Child = Kit.Col(4,
                    Kit.Row(6, new TextBlock { Text = m.Name, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Kit.B("HkText") }, Kit.Pill(m.ModuleType), Kit.Pill(m.SizeText, "#95A0B4", "#252C38")),
                    string.IsNullOrEmpty(m.Description) ? Kit.Cap("无描述") : Kit.Body(m.Description),
                    Kit.Cap($"入口能力：{m.MainElement} · 设备：{m.DeviceTypes} · 随安装下发：{m.DeliveryWithInstall} · 免安装：{m.InstallationFree}" + (string.IsNullOrEmpty(m.Dependencies) ? "" : $" · 依赖：{m.Dependencies}")),
                    string.IsNullOrEmpty(m.Abilities) ? Kit.Cap("Abilities：—") : Kit.Cap("Abilities：" + m.Abilities),
                    string.IsNullOrEmpty(m.ExtensionAbilities) ? Kit.Cap("ExtensionAbilities：—") : Kit.Cap("ExtensionAbilities：" + m.ExtensionAbilities),
                    string.IsNullOrEmpty(m.Pages) ? Kit.Cap("Pages：—") : Kit.Cap("Pages：" + m.Pages))
            });
        }
        _tabContent.Children.Add(Kit.Card(mods));

        var perms = new StackPanel { Spacing = 6 };
        perms.Children.Add(Kit.Section($"权限清单（{info.Permissions.Count}）"));
        if (info.Permissions.Count == 0) perms.Children.Add(Kit.Cap("该应用未声明权限"));
        foreach (var p in info.Permissions)
        {
            var tagRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            tagRow.Children.Add(new TextBlock { Text = p.Name, FontSize = 13, Foreground = Kit.B("HkText"), FontFamily = new FontFamily("Consolas") });
            if (p.IsRestricted) tagRow.Children.Add(Kit.Pill("受限权限", "#F59E0B", "#3A2A12"));
            if (p.IsUserGrant) tagRow.Children.Add(Kit.Pill("用户授权", "#4F8CFF", "#22345C"));
            if (p.IsAclAllowed) tagRow.Children.Add(Kit.Pill("允许 ACL", "#22C55E", "#163A23"));
            if (!string.IsNullOrEmpty(p.Label)) tagRow.Children.Add(Kit.Pill(p.Label, "#A78BFA", "#2B2145"));
            var detail = new List<string>();
            if (!string.IsNullOrEmpty(p.Group)) detail.Add("分组 " + p.Group);
            if (!string.IsNullOrEmpty(p.Reason)) detail.Add("原因：" + p.Reason);
            if (!string.IsNullOrEmpty(p.UsedScene)) detail.Add("场景：" + p.UsedScene);
            perms.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = Kit.Col(3, tagRow, detail.Count > 0 ? Kit.Cap(string.Join(" · ", detail)) : Kit.Cap("—")) });
        }
        _tabContent.Children.Add(Kit.Card(perms));

        if (info.NativeLibs.Count > 0)
        {
            var libPanel = new StackPanel { Spacing = 4 };
            libPanel.Children.Add(Kit.Section($"原生库（{info.NativeLibs.Count}）"));
            foreach (var kv in info.NativeLibs) libPanel.Children.Add(Kit.Cap($"{kv.Key}  ·  {kv.Value}"));
            _tabContent.Children.Add(Kit.Card(libPanel));
        }
    }

    private void BuildSignatureAndAudit(PackageSummary info)
    {
        var sig = info.Signature;
        var sigPanel = new StackPanel { Spacing = 8 };
        sigPanel.Children.Add(Kit.Section("签名信息"));
        if (!sig.Signed) sigPanel.Children.Add(Kit.Cap("未检测到有效的 HarmonyOS 签名 Profile（可能未签名，或签名格式不受支持）。"));
        else
        {
            sigPanel.Children.Add(Kit.InfoGrid(
                ("Profile 类型", sig.ProfileType + " · " + sig.DistributionLabel), ("Profile 包名", sig.BundleName), ("开发者", sig.DeveloperId),
                ("APL", sig.Apl), ("AppFeature", sig.AppFeature), ("AppIdentifier", sig.AppIdentifier),
                ("有效期", $"{sig.ProfileValidFrom} ~ {sig.ProfileValidTo}" + (sig.Expired ? "  ⚠ 已过期" : "  ✓ 有效")),
                ("Profile 颁发者", sig.ProfileIssuer), ("UUID", sig.Uuid),
                ("允许 ACL", sig.AllowedAcls.Count == 0 ? "—" : string.Join(", ", sig.AllowedAcls)),
                ("受限权限", sig.RestrictedPermissions.Count == 0 ? "—" : string.Join(", ", sig.RestrictedPermissions)),
                ("调试设备", sig.DebugDeviceIds.Count == 0 ? "—" : string.Join(", ", sig.DebugDeviceIds))));
            sigPanel.Children.Add(Kit.Section($"证书链（{sig.Certificates.Count}）"));
            foreach (var c in sig.Certificates)
            {
                sigPanel.Children.Add(new Border
                {
                    Style = (Style)Application.Current.Resources["HkListItem"],
                    Child = Kit.Col(3,
                        Kit.Row(6, new TextBlock { Text = c.Subject, FontSize = 13, Foreground = Kit.B("HkText"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, c.IsCa ? Kit.Pill("CA", "#A78BFA", "#2B2145") : Kit.Pill("终端证书", "#4F8CFF", "#22345C"), Kit.Pill(c.DaysUntilExpiry < 0 ? "已过期" : $"剩余 {c.DaysUntilExpiry} 天", c.DaysUntilExpiry < 0 ? "#EF4444" : "#22C55E", c.DaysUntilExpiry < 0 ? "#3A1A1A" : "#163A23")),
                        Kit.Cap($"颁发者：{c.Issuer}"), Kit.Cap($"有效期：{c.ValidFrom} ~ {c.ValidTo} · {c.KeyAlgorithm} {c.KeyDetails}"),
                        Kit.Cap($"序列号：{c.SerialNumber}"), Kit.Cap($"SHA-1：{c.Sha1}"), Kit.Cap($"SHA-256：{c.Sha256}"))
                });
            }
        }
        _tabContent.Children.Add(Kit.Card(sigPanel));

        var auditPanel = new StackPanel { Spacing = 8 };
        auditPanel.Children.Add(Kit.Section($"安全审计 · 评分 {info.Score}/100"));
        auditPanel.Children.Add(Kit.Row(6, Kit.Pill($"高危 {info.HighRiskCount}", "#EF4444", "#3A1A1A"), Kit.Pill($"中危 {info.MediumRiskCount}", "#F59E0B", "#3A2A12"), Kit.Pill($"低危 {info.LowRiskCount}", "#EAB308", "#3A3212")));
        if (info.Audit.Count == 0) auditPanel.Children.Add(Kit.Cap("没有审计项"));
        foreach (var a in info.Audit)
        {
            var sevColor = a.Severity switch { "high" => "#EF4444", "medium" => "#F59E0B", "low" => "#EAB308", "pass" => "#22C55E", _ => "#60A5FA" };
            auditPanel.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["HkListItem"],
                Child = Kit.Col(3,
                    Kit.Row(6, Kit.Pill(a.SeverityLabel, sevColor, "#252C38"), Kit.Pill(a.Category, "#95A0B4", "#252C38"), new TextBlock { Text = a.Title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap }),
                    Kit.Cap(a.Detail))
            });
        }
        _tabContent.Children.Add(Kit.Card(auditPanel));
    }

    private void BuildFileTree(PackageSummary info)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Kit.Row(8, Kit.Section($"文件结构（{info.FileCount} 个文件，共 {FileEntryItem.FormatSize(info.UncompressedSize)}）"),
            Kit.Btn("复制文件列表", () => { var sb = new StringBuilder(); foreach (var n in info.FileTree) FlattenTree(n, 0, sb); Ui.CopyText(sb.ToString()); Ui.Success("已复制"); })));
        var sb = new StringBuilder();
        foreach (var n in info.FileTree) FlattenTree(n, 0, sb);
        var box = Kit.MonoBox(sb.ToString(), 560, false); box.FontSize = 12.5;
        panel.Children.Add(box);
        _tabContent.Children.Add(Kit.Card(panel));
    }

    private static void FlattenTree(HapFileNode n, int depth, StringBuilder sb, int max = 4000)
    {
        if (max <= 0) return;
        sb.AppendLine(new string(' ', depth * 2) + (n.IsDirectory ? "📁 " : "📄 ") + n.Name + (n.IsDirectory ? "/" : $"    {n.SizeText}"));
        foreach (var c in n.Children) FlattenTree(c, depth + 1, sb);
    }

    private void BuildAdvanced(PackageSummary info)
    {
        if (info.ModuleDetails.Count > 0)
            _tabContent.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("模块配置详情"), Kit.InfoGrid(info.ModuleDetails.Select(k => (k.Key, k.Value)).ToArray()))));
        var raw = new List<(string, string)>
        {
            ("格式", info.Format), ("包名", info.BundleName), ("名称", info.AppName), ("开发者", info.Vendor), ("版本", info.VersionName + " (" + info.VersionCode + ")"),
            ("minAPI", info.MinApiVersion), ("targetAPI", info.TargetApiVersion), ("API Release", info.ApiReleaseType), ("设备类型", info.DeviceTypes),
            ("Bundle 类型", info.BundleType), ("安装方式", info.InstallerType), ("调试", info.Debug ? "是" : "否"), ("解压后大小", FileEntryItem.FormatSize(info.UncompressedSize)),
            ("文件数", info.FileCount.ToString()), ("SHA-256", info.Sha256), ("资源语言", info.ResourceLocales), ("深色模式", info.HasDarkMode ? "支持" : "未检测到"),
            ("标签资源", info.LabelResource), ("图标资源", info.IconResource), ("图标路径", info.AppIconPath)
        };
        _tabContent.Children.Add(Kit.Card(Kit.Col(6, Kit.Section("原始字段"), Kit.InfoGrid(raw.ToArray()))));
    }

    private static string BuildTextReport(PackageSummary info)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"hdckit 应用解析报告 - {info.FileName}");
        sb.AppendLine($"解析时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"格式：{info.Format}    大小：{info.SizeText}（解压 {FileEntryItem.FormatSize(info.UncompressedSize)}，{info.FileCount} 文件）");
        sb.AppendLine($"应用：{info.AppName}    包名：{info.BundleName}    版本：{info.VersionName} ({info.VersionCode})");
        sb.AppendLine($"开发者：{info.Vendor}    设备类型：{info.DeviceTypes}    调试：{(info.Debug ? "是" : "否")}");
        sb.AppendLine($"API：min {info.MinApiVersion} / target {info.TargetApiVersion} ({info.ApiReleaseType})");
        sb.AppendLine($"SHA-256：{info.Sha256}");
        sb.AppendLine($"安全评分：{info.Score}/100（高 {info.HighRiskCount} · 中 {info.MediumRiskCount} · 低 {info.LowRiskCount}）");
        sb.AppendLine();
        sb.AppendLine("== 模块 ==");
        foreach (var m in info.Modules) sb.AppendLine($"- {m.Name} [{m.ModuleType}] {m.SizeText} 入口：{m.MainElement}");
        sb.AppendLine();
        sb.AppendLine("== 权限 ==");
        foreach (var p in info.Permissions) sb.AppendLine($"- {p.Name}{(p.IsRestricted ? " [受限]" : "")}{(p.IsAclAllowed ? " [ACL]" : "")}");
        sb.AppendLine();
        sb.AppendLine("== 签名 ==");
        var s = info.Signature;
        sb.AppendLine(s.Signed ? $"类型：{s.ProfileType} ({s.DistributionLabel})\n包名：{s.BundleName}\n开发者：{s.DeveloperId}\nAPL：{s.Apl}\n有效期：{s.ProfileValidFrom} ~ {s.ProfileValidTo}{(s.Expired ? " (已过期)" : "")}" : "未签名");
        foreach (var c in s.Certificates) sb.AppendLine($"- {c.Subject} (颁发者 {c.Issuer}) {c.ValidFrom} ~ {c.ValidTo}");
        sb.AppendLine();
        sb.AppendLine("== 安全审计 ==");
        foreach (var a in info.Audit) sb.AppendLine($"- [{a.SeverityLabel}] {a.Category} | {a.Title} | {a.Detail}");
        return sb.ToString();
    }

    private async Task ExportReportAsync(PackageSummary info)
    {
        var path = await Ui.PickSaveFileAsync(Ui.Hwnd, Path.GetFileNameWithoutExtension(info.FileName) + "-report", ".json", "JSON 报告");
        if (path == null) return;
        var obj = new
        {
            generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), tool = "hdckit WinUI 3 v2.2.4",
            file = info.FilePath, format = info.Format, size = info.FileSize, uncompressedSize = info.UncompressedSize, fileCount = info.FileCount, sha256 = info.Sha256,
            bundleName = info.BundleName, appName = info.AppName, vendor = info.Vendor, versionName = info.VersionName, versionCode = info.VersionCode,
            minApiVersion = info.MinApiVersion, targetApiVersion = info.TargetApiVersion, deviceTypes = info.DeviceTypes, debug = info.Debug, bundleType = info.BundleType,
            score = info.Score, modules = info.Modules.Select(m => new { m.Name, m.ModuleType, m.MainElement, m.Description, m.Abilities, m.ExtensionAbilities, m.DeviceTypes }),
            permissions = info.Permissions.Select(p => new { p.Name, p.IsRestricted, p.IsUserGrant, p.IsAclAllowed, p.Reason, p.UsedScene }),
            signature = new { info.Signature.Signed, info.Signature.ProfileType, info.Signature.BundleName, info.Signature.DeveloperId, info.Signature.Apl, info.Signature.ProfileValidFrom, info.Signature.ProfileValidTo, info.Signature.Expired, certs = info.Signature.Certificates.Select(c => new { c.Subject, c.Issuer, c.ValidFrom, c.ValidTo, c.SerialNumber, c.Sha1, c.Sha256, c.IsCa }) },
            audit = info.Audit.Select(a => new { a.Category, a.Title, a.Detail, a.Severity })
        };
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Ui.Success("报告已导出：" + path);
            Ui.OpenFolder(Path.GetDirectoryName(path) ?? "");
        }
        catch (Exception ex) { Ui.Error("导出失败：" + ex.Message); }
    }
}