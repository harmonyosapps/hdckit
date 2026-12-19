using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace HoKit.WinUI.Views;

public sealed class SigningPage : Page
{
    private readonly StackPanel _root = new() { Spacing = 12 };
    private readonly StackPanel _tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly Grid _body = new();
    private int _tab = 0;
    private readonly UIElement?[] _tabViews = new UIElement?[3];
    private readonly List<Button> _tabs = new();

    // 重签表单
    private readonly TextBox _fileBox = Kit.Input("", "选择或拖入 .hap / .app / .hsp 文件");
    private readonly TextBlock _summary = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox _certMode = Kit.Combo(new[] { "华为云证书（登录华为账号，从华为服务器获取证书与调试 Profile，推荐）", "外部证书文件（导入 .p7b 授权文件 + .cer 应用证书）" }, 0);
    private readonly ComboBox _cloudCertCombo = new() { MinWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _cloudDeviceCombo = new() { MinWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _cloudStatus = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _cloudAclChk = new() { Content = "自动把原包受限权限（ACL）写入华为云端调试 Profile", Foreground = Kit.B("HkText"), IsChecked = true };
    private readonly StackPanel _cloudPanel = new() { Spacing = 8 };
    private readonly StackPanel _extPanel = new() { Spacing = 6 };
    private readonly TextBox _cloudInfoBox = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, Height = 220, PlaceholderText = "点击「从华为服务器获取证书与设备」后显示云端证书、调试设备列表" };
    private bool _cloudInfoLoading;
    private readonly TextBox _p7bBox = Kit.Input("", "Profile 授权文件 (.p7b)");
    private readonly TextBox _cerBox = Kit.Input("", "应用证书文件 (.cer)");
    private readonly TextBox _outBox = Kit.Input("", "输出路径（留空自动生成）");
    private readonly TextBox _bundleBox = Kit.Input("", "覆盖包名（留空保持原包名）");
    private readonly ComboBox _distCombo = Kit.Combo(new[] { "development（开发调试）", "enterprise（企业分发）", "app_gallery（应用市场）", "crowdtesting（众测）", "os_integration（系统集成）" }, 0);
    private readonly ComboBox _aplCombo = Kit.Combo(new[] { "normal", "system_basic", "system_core" }, 0);
    private readonly TextBox _ksBox = Kit.Input("", "密钥库 .p12（仅外部模式，留空使用随包 ho-kit.p12）");
    private readonly TextBox _aliasBox = Kit.Input("", "密钥别名（留空 hokit）");
    private readonly TextBox _ksPwdBox = Kit.Input("", "密钥库密码（留空 hokit9527）");
    private readonly CheckBox _signCodeChk = new() { Content = "同时重签名代码段（signCode=1，推荐）", Foreground = Kit.B("HkText"), IsChecked = true };
    private readonly CheckBox _verifyChk = new() { Content = "签名后自动校验", Foreground = Kit.B("HkText"), IsChecked = true };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, Height = 4, Visibility = Visibility.Collapsed };
    private readonly TextBox _logBox = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, Height = 190, PlaceholderText = "重签名日志将显示在这里…" };
    private readonly StackPanel _resultPanel = new() { Spacing = 6 };
    private readonly StackPanel _recentPanel = new() { Spacing = 6 };
    private readonly TextBox _certInspectBox = Kit.Input("", "选择 .p7b / .cer / .p12 / .hap 文件检查证书信息");
    private readonly TextBox _certResult = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, Height = 320 };

    public SigningPage()
    {
        _root.Children.Add(Kit.Row(10, Kit.Title("应用重签名"), Kit.Pill("华为云证书 · hap-sign-tool")));
        _root.Children.Add(Kit.Cap("对 HAP / HSP / APP 安装包重签名。使用登录后的华为开发者账号，从华为服务器获取调试证书、自动注册在线调试设备并申请调试 Profile，再由随包 hap-sign-tool 完成本地签名；也可选择外部证书文件（导入 .p7b 授权文件与 .cer 应用证书）离线签名。"));
        _tabs.Add(Kit.Primary("应用重签名", () => SwitchTab(0)));
        _tabs.Add(Kit.Btn("一键签装", () => SwitchTab(1)));
        _tabs.Add(Kit.Btn("证书与授权文件信息", () => SwitchTab(2)));
        foreach (var b in _tabs) _tabBar.Children.Add(b);
        _root.Children.Add(_tabBar);
        _root.Children.Add(_body);
        Content = Kit.Scroll(_root);
        SwitchTab(0);
        Loaded += async (_, _) =>
        {
            if (Environment.GetEnvironmentVariable("HOKIT_SIGNING_SELFTEST") != "1") return;
            try
            {
                for (int round = 0; round < 2; round++)
                {
                    SwitchTab(1); await Task.Delay(200);
                    SwitchTab(2); await Task.Delay(200);
                    SwitchTab(0); await Task.Delay(200);
                }
                AppLog.Info("SigningPage", "SIGNING_SELFTEST OK 标签页往返切换 6 次无异常");
            }
            catch (Exception ex) { AppLog.Error("SigningPage", "SIGNING_SELFTEST FAIL：" + ex); }
        };
    }

    public void EnterWithFile(string path)
    {
        if (!File.Exists(path)) return;
        _fileBox.Text = path;
        SwitchTab(SettingsService.Current.Settings.HapOpenTarget == "quicksign" ? 1 : 0);
        _ = UpdateSummaryAsync();
        if (_tab == 1) _quickFileBox.Text = path;
    }

    private void SwitchTab(int index)
    {
        _tab = index;
        for (int i = 0; i < _tabs.Count; i++) _tabs[i].Style = (Style)Application.Current.Resources[i == index ? "HkPrimaryButton" : "HkSecondaryButton"];
        var view = _tabViews[index];
        if (view == null)
        {
            view = index switch { 0 => BuildResign(), 1 => BuildQuickSign(), _ => BuildCertInfo() };
            _tabViews[index] = view;
        }
        _body.Children.Clear();
        _body.Children.Add(view);
        if (index == 0) { _ = UpdateSummaryAsync(); UpdateCloudAccountUi(); _ = RefreshCloudInfoAsync(false); }
        if (index == 2) { _ = RefreshCloudInfoTextAsync(false); }
    }

    // ---------------- 应用重签名 ----------------
    private UIElement BuildResign()
    {
        var panel = new StackPanel { Spacing = 12 };
        _fileBox.Width = 520;
        _fileBox.TextChanged += async (_, _) => await UpdateSummaryAsync();
        panel.Children.Add(Kit.Card(
            Kit.Section("1. 选择待重签名文件"),
            Kit.WrapRow(8, _fileBox, Kit.Primary("选择文件…", async () =>
            {
                var p = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".hap", ".app", ".hsp" });
                if (p != null) { _fileBox.Text = p; await UpdateSummaryAsync(); }
            }), Kit.Btn("解析此包", () => { if (File.Exists(_fileBox.Text)) App.Main?.NavigateTo("inspect", _fileBox.Text.Trim()); })),
            _summary));

        _p7bBox.Width = 430; _cerBox.Width = 430;
        var modePanel = new StackPanel { Spacing = 6 };
        _certMode.SelectionChanged += (_, _) => RefreshCertModeVisibility();
        modePanel.Children.Add(_certMode);
        BuildCloudPanel();
        BuildLocalExtPanels();
        modePanel.Children.Add(_cloudPanel);
        modePanel.Children.Add(_extPanel);
        panel.Children.Add(Kit.Card(Kit.Section("2. 签名证书"), modePanel));

        _outBox.Width = 520;
        panel.Children.Add(Kit.Card(
            Kit.Section("3. 签名选项"),
            Kit.Cap("输出路径"), Kit.Row(8, _outBox, Kit.Btn("选择…", async () => { var p = await Ui.PickSaveFileAsync(Ui.Hwnd, Path.GetFileNameWithoutExtension(_fileBox.Text.Trim()) + "-signed.hap", ".hap", "签名后的安装包"); if (p != null) _outBox.Text = p; })),
            Kit.Cap("覆盖包名（可选）"), _bundleBox.With(width: 360),
            Kit.WrapRow(10, _signCodeChk, _verifyChk),
            Kit.Cap("外部模式密钥库设置（可选）"),
            Kit.WrapRow(8, _ksBox.With(width: 280), _aliasBox.With(width: 140), _ksPwdBox.With(width: 150))));

        var startBtn = Kit.Primary("开始重签名", async () => await DoResignAsync(false));
        var cancelHint = Kit.Cap("重签名在后台线程执行，不影响界面；华为云端签名需要先登录华为账号。");
        _progress.Visibility = Visibility.Collapsed;
        panel.Children.Add(Kit.Card(Kit.Section("4. 执行"), Kit.WrapRow(8, startBtn, Kit.Btn("一键签装", () => SwitchTab(1)), Kit.Btn("清空日志", () => _logBox.Text = "")), _progress, _logBox, cancelHint));
        _resultPanel.Children.Clear();
        panel.Children.Add(Kit.Card(Kit.Section("签名结果"), _resultPanel));
        panel.Children.Add(Kit.Card(Kit.Section("最近重签名记录"), _recentPanel));
        RefreshCertModeVisibility();
        RefreshRecent();
        return panel;
    }

    private void BuildCloudPanel()
    {
        if (_cloudPanel.Children.Count > 0) return;
        _cloudPanel.Children.Add(_cloudStatus);
        _cloudPanel.Children.Add(Kit.WrapRow(8,
            Kit.Primary("登录 / 切换华为账号", async () =>
            {
                if (App.Main != null) await App.Main.ShowAccountDialogAsync();
                UpdateCloudAccountUi();
                await RefreshCloudInfoAsync(true);
            }),
            Kit.Btn("从华为服务器刷新证书 / 设备", async () => await RefreshCloudInfoAsync(true))));
        _cloudPanel.Children.Add(Kit.Cap("华为云端签名证书（从华为服务器实时获取；留空自动选择或申请 hokit_debug）"));
        _cloudPanel.Children.Add(_cloudCertCombo);
        _cloudPanel.Children.Add(Kit.Cap("Profile 授权目标设备（默认包含全部已注册设备；在线但未注册的设备会在重签名时自动注册到华为开发者平台）"));
        _cloudPanel.Children.Add(_cloudDeviceCombo);
        _cloudPanel.Children.Add(_cloudAclChk);
        _cloudPanel.Children.Add(Kit.Cap("流程：刷新华为账号凭据 → 获取/自动注册调试设备 → 从华为服务器下载签名证书（无 hokit_debug 时用随包 CSR 向华为申请）→ 向华为云端申请并下载调试 Profile（.p7b）→ 用随包 ho-kit.p12 私钥通过 hap-sign-tool 本地完成签名，随后销毁云端临时授权记录。"));
    }

    private void BuildLocalExtPanels()
    {
        if (_extPanel.Children.Count == 0)
        {
            _extPanel.Children.Add(Kit.WrapRow(8, _p7bBox, Kit.Btn("选择 .p7b…", async () => { var p = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".p7b" }); if (p != null) _p7bBox.Text = p; })));
            _extPanel.Children.Add(Kit.WrapRow(8, _cerBox, Kit.Btn("选择 .cer…", async () => { var p = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".cer" }); if (p != null) _cerBox.Text = p; })));
            _extPanel.Children.Add(Kit.Cap("外部证书模式需要真实有效的 .p7b 与 .cer 文件；随包提供了原始 keystore（ho-kit.p12 / 别名 hokit / 密码 hokit9527），可在下方覆盖。"));
        }
    }

    private void RefreshCertModeVisibility()
    {
        bool cloud = _certMode.SelectedIndex == 0;
        bool ext = _certMode.SelectedIndex == 1;
        _cloudPanel.Visibility = cloud ? Visibility.Visible : Visibility.Collapsed;
        _extPanel.Visibility = ext ? Visibility.Visible : Visibility.Collapsed;
        _p7bBox.IsEnabled = ext; _cerBox.IsEnabled = ext; _ksBox.IsEnabled = ext; _aliasBox.IsEnabled = ext; _ksPwdBox.IsEnabled = ext;
    }

    private void UpdateCloudAccountUi()
    {
        var u = HuaweiAccountService.Shared.User;
        if (u == null)
        {
            _cloudStatus.Text = "华为账号：未登录。点击「登录 / 切换华为账号」在浏览器中完成华为账号登录，登录成功后会从华为服务器拉取云端证书与已注册调试设备。";
            _cloudCertCombo.IsEnabled = false; _cloudDeviceCombo.IsEnabled = false;
            _cloudCertCombo.Items.Clear(); _cloudCertCombo.Items.Add(new ComboBoxItem { Content = "自动：hokit_debug（无则自动向华为申请）", Tag = "" });
            _cloudCertCombo.SelectedIndex = 0;
            _cloudDeviceCombo.Items.Clear(); _cloudDeviceCombo.Items.Add(new ComboBoxItem { Content = "全部已注册设备（自动注册在线设备）", Tag = "" });
            _cloudDeviceCombo.SelectedIndex = 0;
            return;
        }
        _cloudStatus.Text = $"华为账号：{u.ShowName}（{u.UserId}）· 区域 {u.Region} · {(u.RealName ? "已实名" : "未实名")} · {(HuaweiAccountService.Shared.Refreshing ? "刷新中…" : "凭据有效")}";
        _cloudCertCombo.IsEnabled = true; _cloudDeviceCombo.IsEnabled = true;
    }

    private async Task RefreshCloudInfoAsync(bool toast)
    {
        var svc = HuaweiAccountService.Shared;
        if (svc.User == null) { UpdateCloudAccountUi(); if (toast) Ui.Warn("请先登录华为账号"); return; }
        var prevCertId = (_cloudCertCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var prevUdid = (_cloudDeviceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _cloudStatus.Text = $"华为账号：{svc.User.ShowName} · 正在从华为服务器获取证书与调试设备…";
        try
        {
            var certsTask = Task.Run(() => HuaweiCloudSigning.Shared.ListCertificatesAsync(true));
            var devsTask = Task.Run(() => HuaweiCloudSigning.Shared.ListDevicesAsync(false));
            await Task.WhenAll(certsTask, devsTask);
            var certs = certsTask.Result;
            var devs = devsTask.Result;
            UpdateCloudAccountUi();
            _cloudCertCombo.Items.Clear();
            _cloudCertCombo.Items.Add(new ComboBoxItem { Content = "自动：hokit_debug（无则自动向华为申请）", Tag = "" });
            foreach (var c in certs.OrderBy(c => c.Name == "hokit_debug" ? 0 : 1).ThenByDescending(c => c.CreateTime))
                _cloudCertCombo.Items.Add(new ComboBoxItem { Content = c.Display, Tag = c.Id });
            _cloudCertCombo.SelectedIndex = 0;
            if (prevCertId != "") for (int i = 1; i < _cloudCertCombo.Items.Count; i++) if ((_cloudCertCombo.Items[i] as ComboBoxItem)?.Tag as string == prevCertId) { _cloudCertCombo.SelectedIndex = i; break; }
            _cloudDeviceCombo.Items.Clear();
            _cloudDeviceCombo.Items.Add(new ComboBoxItem { Content = $"全部已注册设备（共 {devs.Count} 台；自动注册在线设备）", Tag = "" });
            foreach (var d in devs) _cloudDeviceCombo.Items.Add(new ComboBoxItem { Content = d.Display, Tag = d.Udid });
            _cloudDeviceCombo.SelectedIndex = 0;
            if (prevUdid != "") for (int i = 1; i < _cloudDeviceCombo.Items.Count; i++) if (string.Equals((_cloudDeviceCombo.Items[i] as ComboBoxItem)?.Tag as string, prevUdid, StringComparison.OrdinalIgnoreCase)) { _cloudDeviceCombo.SelectedIndex = i; break; }
            int onlineUnregistered = 0;
            try
            {
                var registered = new HashSet<string>(devs.Select(d => d.Udid.ToUpperInvariant()));
                onlineUnregistered = DeviceService.Shared.Devices.Count(d => (d.Details?.Udid ?? "").Length == 64 && !registered.Contains(d.Details.Udid.ToUpperInvariant()));
            }
            catch { }
            _cloudStatus.Text = $"华为账号：{svc.User.ShowName} · 华为云端证书 {certs.Count} 个 · 已注册调试设备 {devs.Count} 台" + (onlineUnregistered > 0 ? $" · 当前有 {onlineUnregistered} 台在线设备未注册（重签名时自动注册）" : "");
            if (toast) Ui.Success($"已从华为服务器获取 {certs.Count} 个证书、{devs.Count} 台调试设备");
        }
        catch (Exception ex)
        {
            UpdateCloudAccountUi();
            _cloudStatus.Text = "从华为服务器获取证书/设备失败：" + ex.Message;
            if (toast) Ui.Error("从华为服务器获取失败：" + ex.Message);
        }
    }

    private async Task RefreshCloudInfoTextAsync(bool toast)
    {
        if (_cloudInfoLoading) return;
        var svc = HuaweiAccountService.Shared;
        if (svc.User == null) { _cloudInfoBox.Text = "尚未登录华为账号。登录后可从华为开发者服务器获取云端证书与已注册调试设备。"; return; }
        _cloudInfoLoading = true;
        _cloudInfoBox.Text = "正在从华为服务器获取证书与调试设备列表…";
        try
        {
            var certs = await Task.Run(() => HuaweiCloudSigning.Shared.ListCertificatesAsync(true));
            var devs = await Task.Run(() => HuaweiCloudSigning.Shared.ListDevicesAsync(false));
            var sb = new StringBuilder();
            sb.AppendLine($"华为账号：{svc.User.ShowName}（{svc.User.UserId}） 区域：{svc.User.Region}");
            sb.AppendLine($"获取时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine();
            sb.AppendLine($"===== 华为云端签名证书（{certs.Count}）=====");
            if (certs.Count == 0) sb.AppendLine("（暂无证书；重签名时会自动使用随包 CSR 申请 hokit_debug 调试证书）");
            foreach (var c in certs.OrderByDescending(c => c.CreateTime))
            {
                sb.AppendLine($"- {c.Name}  类型：{c.Type}  ID：{c.Id}");
                sb.AppendLine($"  有效期至：{c.ExpireText}{(c.IsExpired ? "（已过期）" : "（有效）")}");
                sb.AppendLine($"  下载源：{(string.IsNullOrEmpty(c.DownloadUrl) ? "—" : c.DownloadUrl)}");
            }
            sb.AppendLine();
            sb.AppendLine($"===== 华为云端已注册调试设备（{devs.Count}）=====");
            if (devs.Count == 0) sb.AppendLine("（暂无已注册设备）");
            foreach (var d in devs)
                sb.AppendLine($"- {d.DeviceName}  类型：{d.DeviceType}  ID：{d.Id}\n  UDID：{d.Udid}");
            var online = DeviceService.Shared.Devices.ToList();
            sb.AppendLine();
            sb.AppendLine($"===== 当前连接的在线设备（{online.Count}）=====");
            foreach (var d in online)
                sb.AppendLine($"- {d.DisplayName}  序列号：{d.Serial}  UDID：{(string.IsNullOrEmpty(d.Details?.Udid) ? "—" : d.Details.Udid)}");
            _cloudInfoBox.Text = sb.ToString();
            if (toast) Ui.Success("已从华为服务器刷新云端证书与调试设备");
        }
        catch (Exception ex) { _cloudInfoBox.Text = "从华为服务器获取失败：" + ex.Message; if (toast) Ui.Error(ex.Message); }
        finally { _cloudInfoLoading = false; }
    }

    private async Task UpdateSummaryAsync()
    {
        var path = _fileBox.Text.Trim();
        if (!File.Exists(path)) { _summary.Text = path == "" ? "尚未选择文件" : "文件不存在：" + path; return; }
        _summary.Text = "正在解析安装包信息…";
        try
        {
            var info = await Task.Run(() => HapParserService.Shared.ParseAsync(path));
            var sig = info.Signature.Signed ? $"已签名（{info.Signature.DistributionLabel}）" : "未签名或签名不可识别";
            var bundle = info.BundleName;
            if (!_outBox.Text.Trim().Contains(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase) || _lastSummaryPath != path)
            {
                var ext = Path.GetExtension(path);
                _outBox.Text = Path.Combine(ToolLocator.DefaultOutputDir, Path.GetFileNameWithoutExtension(path) + "-signed" + ext);
            }
            _lastSummaryPath = path;
            _summary.Text = $"格式 {info.Format} · 包名 {bundle} · 版本 {info.VersionName} ({info.VersionCode}) · {info.SizeText} · 原签名：{sig}" + (string.IsNullOrEmpty(info.Error) ? "" : " · 解析提示：" + info.Error);
            if (info.Signature.Signed && !string.IsNullOrEmpty(info.Signature.BundleName) && _bundleBox.Text.Trim() == "") _bundleBox.PlaceholderText = "当前包名：" + info.Signature.BundleName;
        }
        catch (Exception ex) { _summary.Text = "解析失败：" + ex.Message; }
    }
    private string _lastSummaryPath = "";

    private ResignOptions BuildOptions(string input, string? output, DeviceItem? targetDevice = null)
    {
        bool cloud = _certMode.SelectedIndex == 0;
        var selectedCertId = cloud ? ((_cloudCertCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "") : "";
        var deviceUdid = cloud ? ((_cloudDeviceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "") : "";
        var targetUdid = targetDevice?.Details?.Udid ?? "";
        if (!string.IsNullOrWhiteSpace(targetUdid)) deviceUdid = targetUdid;
        List<OnlineDeviceInfo> online;
        try { online = DeviceService.Shared.Devices.Select(d => new OnlineDeviceInfo { Serial = d.Serial, Name = d.DisplayName, Udid = d.Details?.Udid ?? "" }).Where(d => d.Udid.Length == 64).ToList(); }
        catch { online = new List<OnlineDeviceInfo>(); }
        return new ResignOptions
        {
            InputPath = input,
            OutputPath = output ?? (_outBox.Text.Trim() == "" ? "" : _outBox.Text.Trim()),
            CloudSigning = cloud,
            CertificateId = selectedCertId,
            DeviceUdid = deviceUdid,
            OnlineDevices = online,
            ProvisionP7bPath = cloud ? null : (_p7bBox.Text.Trim() == "" ? null : _p7bBox.Text.Trim()),
            AppCertPath = cloud ? null : (_cerBox.Text.Trim() == "" ? null : _cerBox.Text.Trim()),
            KeystorePath = cloud ? "" : _ksBox.Text.Trim(), KeyAlias = cloud ? "" : _aliasBox.Text.Trim(), KeyPwd = cloud ? "" : _ksPwdBox.Text.Trim(),
            SignCode = _signCodeChk.IsChecked == true,
            VerifyAfterSign = _verifyChk.IsChecked == true,
            BundleNameOverride = _bundleBox.Text.Trim(),
            Apl = "normal",
            DistributionType = "development"
        };
    }

    private async Task<ResignResult?> DoResignAsync(bool quick, DeviceItem? quickDevice = null)
    {
        var input = quick ? _quickFileBox.Text.Trim() : _fileBox.Text.Trim();
        if (!File.Exists(input)) { Ui.Warn("请先选择存在的 .hap / .hsp / .app 文件"); return null; }
        string? outPath = null;
        if (!quick)
        {
            outPath = _outBox.Text.Trim();
            if (outPath == "") outPath = Path.Combine(ToolLocator.DefaultOutputDir, Path.GetFileNameWithoutExtension(input) + "-signed" + Path.GetExtension(input));
        }
        else
        {
            outPath = Path.Combine(ToolLocator.DefaultOutputDir, Path.GetFileNameWithoutExtension(input) + "-signed" + Path.GetExtension(input));
        }
        var opt = BuildOptions(input, outPath, quickDevice);
        if (opt.CloudSigning && HuaweiAccountService.Shared.User == null)
        {
            Ui.Warn("华为云证书需要先登录华为账号：请在「签名证书 → 登录 / 切换华为账号」完成登录后重试");
            _ = App.Main?.ShowAccountDialogAsync().ContinueWith(_ => App.Main?.DispatcherQueue.TryEnqueue(async () => { UpdateCloudAccountUi(); await RefreshCloudInfoAsync(false); }));
            return null;
        }
        if (!opt.CloudSigning && (string.IsNullOrEmpty(opt.ProvisionP7bPath) || !File.Exists(opt.ProvisionP7bPath) || string.IsNullOrEmpty(opt.AppCertPath) || !File.Exists(opt.AppCertPath)))
        {
            Ui.Warn("外部证书模式需要同时选择有效的 .p7b 授权文件与 .cer 应用证书");
            return null;
        }
        var log = new StringBuilder();
        void AppendLog(string msg)
        {
            log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            void Apply()
            {
                var t = log.ToString();
                _logBox.Text = t; _quickLogBox.Text = t;
                _logBox.Select(_logBox.Text.Length, 0); _quickLogBox.Select(_quickLogBox.Text.Length, 0);
            }
            try { if (DispatcherQueue.HasThreadAccess) Apply(); else DispatcherQueue.TryEnqueue(Apply); } catch { }
        }
        _logBox.Text = ""; _quickLogBox.Text = "";
        _progress.Visibility = Visibility.Visible; _progress.Value = 0;
        _resultPanel.Children.Clear();
        _resultPanel.Children.Add(Kit.Cap("正在重签名，请稍候…"));
        AppendLog($"输入：{input}");
        AppendLog($"输出：{outPath}");
        AppendLog(opt.CloudSigning ? "模式：华为云证书（证书/设备/Profile 从华为服务器获取）" : "模式：外部证书文件");
        if (opt.CloudSigning) AppendLog("华为账号：" + (HuaweiAccountService.Shared.User?.ShowName ?? "未登录"));
        _lastLog = AppendLog;
        try
        {
            var progress = new Progress<ResignProgress>(p =>
            {
                if (!string.IsNullOrWhiteSpace(p.Message)) AppendLog($"{p.Percent}% {p.Message}");
                try { _progress.Value = p.Percent; } catch { }
            });
            var result = await Task.Run(() => SigningService.Shared.ResignAsync(opt, progress));
            foreach (var l in result.Logs.TakeLast(120)) AppendLog(l);
            AppendLog(result.Success ? "✓ " + result.Message : "✗ " + result.Message);
            AppLog.Info("Signing", result.Message);
            _resultPanel.Children.Clear();
            if (result.Success)
            {
                _resultPanel.Children.Add(Kit.Row(8, Kit.Pill("重签名成功", "#22C55E", "#163A23"), new TextBlock { Text = result.Message, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap, FontSize = 13 }));
                _resultPanel.Children.Add(Kit.InfoGrid(("输出文件", result.OutputPath), ("APP 已签模块", string.IsNullOrEmpty(result.SignedModulesDir) ? "—" : result.SignedModulesDir)));
                _resultPanel.Children.Add(Kit.WrapRow(6,
                    Kit.Primary("打开所在文件夹", () => Ui.OpenFolder(Path.GetDirectoryName(result.OutputPath) ?? ToolLocator.DefaultOutputDir)),
                    Kit.Btn("解析签名结果", () => App.Main?.NavigateTo("inspect", result.OutputPath)),
                    Kit.Btn("重签名并安装到设备", async () =>
                    {
                        try
                        {
                            var dev = DeviceService.Shared.Devices.FirstOrDefault();
                            if (dev == null) { Ui.Warn("请先连接一台设备"); _lastLog?.Invoke("安装失败：未连接设备"); return; }
                            _lastLog?.Invoke($"开始安装到设备：{dev.DisplayName}（{dev.Serial}）");
                            _lastLog?.Invoke("文件：" + result.OutputPath);
                            Ui.Toast("正在安装 " + Path.GetFileName(result.OutputPath) + " …");
                            var r = await HdcService.Shared.InstallAsync(dev.Serial, result.OutputPath);
                            var msg = (r.Output + r.Error).Trim();
                            AppLog.Info("Signing", $"安装 {Path.GetFileName(result.OutputPath)} 到 {dev.Serial}：exit={r.ExitCode} msg={msg}");
                            foreach (var line in msg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Take(40)) _lastLog?.Invoke("  hdc install: " + line);
                            var installOk = r.Success && !msg.Contains("fail", StringComparison.OrdinalIgnoreCase) && !msg.Contains("error", StringComparison.OrdinalIgnoreCase);
                            if (installOk)
                            {
                                _lastLog?.Invoke("✓ 安装成功：" + dev.DisplayName);
                                Ui.Success("安装成功：" + dev.DisplayName);
                            }
                            else
                            {
                                _lastLog?.Invoke("✗ 安装失败：" + (msg == "" ? $"退出码 {r.ExitCode}" : msg));
                                Ui.Error("安装失败：" + msg);
                            }
                        }
                        catch (Exception ex) { _lastLog?.Invoke("✗ 安装异常：" + ex.Message); Ui.Error(ex.Message); }
                    })));
                SettingsService.Current.Update(s =>
                {
                    s.RecentResign.Remove(result.OutputPath);
                    s.RecentResign.Insert(0, result.OutputPath);
                    while (s.RecentResign.Count > 12) s.RecentResign.RemoveAt(s.RecentResign.Count - 1);
                });
                RefreshRecent();
                Ui.Success("重签名完成：" + Path.GetFileName(result.OutputPath));
            }
            else
            {
                _resultPanel.Children.Add(Kit.Row(8, Kit.Pill("重签名失败", "#EF4444", "#3A1A1A"), new TextBlock { Text = result.Message, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap, FontSize = 13 }));
                Ui.Error("重签名失败：" + result.Message);
            }
            if (quick && result.Success && quickDevice != null)
            {
                AppendLog($"开始安装到设备：{quickDevice.DisplayName}（{quickDevice.Serial}）");
                AppendLog("安装文件：" + result.OutputPath);
                Ui.Toast("重签名成功，正在安装到设备…");
                var r = await HdcService.Shared.InstallAsync(quickDevice.Serial, result.OutputPath);
                var msg = (r.Output + r.Error).Trim();
                AppLog.Info("Signing", $"一键签装安装 {Path.GetFileName(result.OutputPath)} 到 {quickDevice.Serial}：exit={r.ExitCode} msg={msg}");
                AppendLog($"hdc install 退出码：{r.ExitCode}" + (r.TimedOut ? "（超时）" : ""));
                foreach (var line in msg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Take(60)) AppendLog("  hdc install: " + line);
                if (r.Success && !msg.Contains("fail", StringComparison.OrdinalIgnoreCase) && !msg.Contains("error", StringComparison.OrdinalIgnoreCase))
                {
                    AppendLog("✓ 安装成功：" + quickDevice.DisplayName);
                    Ui.Success("一键签装完成：" + quickDevice.DisplayName + " 已安装 " + Path.GetFileName(result.OutputPath)); _quickResult.Text = "✓ 已安装到 " + quickDevice.DisplayName + "：" + result.OutputPath;
                }
                else
                {
                    AppendLog("✗ 安装失败：" + (msg == "" ? $"退出码 {r.ExitCode}" : msg));
                    Ui.Error("安装失败：" + msg); _quickResult.Text = "✗ 安装失败：" + msg;
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            AppendLog("异常：" + ex.Message);
            _resultPanel.Children.Clear();
            _resultPanel.Children.Add(Kit.Cap("✗ 重签名失败：" + ex.Message));
            Ui.Error("重签名失败：" + ex.Message);
            return null;
        }
        finally { _progress.Visibility = Visibility.Collapsed; }
    }
    private Action<string>? _lastLog;

    private void RefreshRecent()
    {
        _recentPanel.Children.Clear();
        var list = SettingsService.Current.Settings.RecentResign.Where(File.Exists).ToList();
        if (list.Count == 0) { _recentPanel.Children.Add(Kit.Cap("暂无记录")); return; }
        foreach (var path in list)
        {
            var p = path;
            var row = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 8 };
            var st = new StackPanel { Spacing = 2 };
            st.Children.Add(new TextBlock { Text = Path.GetFileName(p), FontSize = 13, Foreground = Kit.B("HkText") });
            st.Children.Add(Kit.Cap(p));
            row.Children.Add(st);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            btns.Children.Add(Kit.Btn("重签", () => { _fileBox.Text = p; })); btns.Children.Add(Kit.Btn("解析", () => App.Main?.NavigateTo("inspect", p))); btns.Children.Add(Kit.Btn("打开目录", () => Ui.OpenFolder(Path.GetDirectoryName(p) ?? "")));
            Grid.SetColumn(btns, 1); row.Children.Add(btns);
            _recentPanel.Children.Add(new Border { Style = (Style)Application.Current.Resources["HkListItem"], Child = row });
        }
    }

    // ---------------- 一键签装 ----------------
    private readonly TextBox _quickFileBox = Kit.Input("", "选择 .hap / .hsp / .app 文件");
    private readonly TextBlock _quickResult = new() { FontSize = 13, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _quickLogBox = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, Height = 190, PlaceholderText = "重签名日志将显示在这里…" };
    private Func<string?, Task<string>> _quickPickDevice = null!;
    private DeviceItem? _quickSelected;

    private UIElement BuildQuickSign()
    {
        var panel = new StackPanel { Spacing = 12 };
        _quickFileBox.Width = 520;
        _quickFileBox.Text = _fileBox.Text;
        var (devPanel, _, _) = Kit.DeviceSelector();
        _quickPickDevice = async _ =>
        {
            var d = DeviceService.Shared.Devices.FirstOrDefault();
            if (d == null) throw new Exception("请先连接设备");
            _quickSelected = d;
            return d.Serial;
        };
        // 自定义带设备选择的签装
        var combo = new ComboBox { MinWidth = 260 };
        void RefreshDevices()
        {
            combo.Items.Clear();
            foreach (var d in DeviceService.Shared.Devices) combo.Items.Add(new ComboBoxItem { Content = $"{d.DisplayName} · {d.Serial}", Tag = d.Serial });
            if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
        }
        RefreshDevices();
        DeviceService.Shared.Changed += () => App.Main?.DispatcherQueue.TryEnqueue(RefreshDevices);
        panel.Children.Add(Kit.Card(
            Kit.Section("一键重签名并安装"),
            Kit.Cap("使用「应用重签名」页当前选择的证书模式（默认华为云证书：自动从华为服务器获取证书并申请包含当前设备的调试 Profile）重签名，完成后自动通过 hdc 安装到所选设备。"),
            Kit.WrapRow(8, _quickFileBox, Kit.Primary("选择文件…", async () => { var p = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".hap", ".app", ".hsp" }); if (p != null) { _quickFileBox.Text = p; _fileBox.Text = p; } })),
            Kit.Cap("目标设备"), combo,
            Kit.WrapRow(8, Kit.Primary("开始一键签装", async () =>
            {
                var serial = (combo.SelectedItem as ComboBoxItem)?.Tag as string;
                if (string.IsNullOrEmpty(serial)) { Ui.Warn("请先连接并选择一台设备"); return; }
                var dev = DeviceService.Shared.Devices.FirstOrDefault(d => d.Serial == serial);
                if (dev == null) { Ui.Warn("设备已离线"); return; }
                _quickResult.Text = "正在执行一键签装…";
                await DoResignAsync(true, dev);
            }), _quickResult)));
        panel.Children.Add(Kit.Card(Kit.Section("日志"), _quickLogBox));
        return panel;
    }

    // ---------------- 证书与授权文件信息 ----------------
    private UIElement BuildCertInfo()
    {
        var panel = new StackPanel { Spacing = 12 };
        _certInspectBox.Width = 520;
        panel.Children.Add(Kit.Card(
            Kit.Section("证书 / 授权文件检查"),
            Kit.Cap("支持 .p7b（Profile 授权文件）、.cer（X.509 证书）、.hap/.app（解析包内签名 Profile）。"),
            Kit.WrapRow(8, _certInspectBox,
                Kit.Primary("选择文件…", async () => { var p = await Ui.PickFileAsync(Ui.Hwnd, new[] { ".p7b", ".cer", ".hap", ".app", ".hsp" }); if (p != null) { _certInspectBox.Text = p; await InspectCertAsync(); } }),
                Kit.Btn("检查", async () => await InspectCertAsync())),
            _certResult));
        panel.Children.Add(Kit.Card(
            Kit.Section("华为云端签名证书 / 调试设备"),
            Kit.Cap("从华为开发者服务器实时获取当前登录账号下的签名证书（含有效期与下载源）以及已注册调试设备 UDID；重签名时自动使用这些云端资源。"),
            Kit.WrapRow(8,
                Kit.Primary("从华为服务器获取证书与设备", async () => await RefreshCloudInfoTextAsync(true)),
                Kit.Btn("登录 / 切换华为账号", async () => { if (App.Main != null) await App.Main.ShowAccountDialogAsync(); await RefreshCloudInfoTextAsync(false); }),
                Kit.Btn("打开云端缓存目录", () => { var d = Path.Combine(ToolLocator.DataDir, "signing"); Directory.CreateDirectory(d); Ui.OpenFolder(d); })),
            _cloudInfoBox));
        return panel;
    }

    private async Task InspectCertAsync()
    {
        var path = _certInspectBox.Text.Trim();
        if (!File.Exists(path)) { _certResult.Text = "文件不存在"; return; }
        _certResult.Text = "正在解析…";
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("文件：" + path);
            sb.AppendLine("大小：" + FileEntryItem.FormatSize(new FileInfo(path).Length));
            sb.AppendLine("SHA-256：" + HdcParsing.Sha256File(path));
            sb.AppendLine();
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".hap" or ".app" or ".hsp")
            {
                var info = await Task.Run(() => HapParserService.Shared.ParseAsync(path));
                var sig = info.Signature;
                sb.AppendLine($"包名：{info.BundleName}    版本：{info.VersionName} ({info.VersionCode})");
                sb.AppendLine($"签名状态：{(sig.Signed ? "已签名" : "未签名 / 不可识别")}");
                if (sig.Signed)
                {
                    sb.AppendLine($"Profile 类型：{sig.ProfileType} ({sig.DistributionLabel})");
                    sb.AppendLine($"Profile 包名：{sig.BundleName}    APL：{sig.Apl}    AppFeature：{sig.AppFeature}");
                    sb.AppendLine($"AppIdentifier：{sig.AppIdentifier}");
                    sb.AppendLine($"开发者：{sig.DeveloperId} ({sig.DeveloperId})");
                    sb.AppendLine($"有效期：{sig.ProfileValidFrom} 至 {sig.ProfileValidTo} {(sig.Expired ? "（已过期）" : "（有效）")}");
                    sb.AppendLine($"UUID：{sig.Uuid}");
                    sb.AppendLine();
                    sb.AppendLine("允许的 ACL：" + (sig.AllowedAcls.Count == 0 ? "（无）" : string.Join(", ", sig.AllowedAcls)));
                    sb.AppendLine("受限权限：" + (sig.RestrictedPermissions.Count == 0 ? "（无）" : string.Join(", ", sig.RestrictedPermissions)));
                    sb.AppendLine("调试设备：" + (sig.DebugDeviceIds.Count == 0 ? "（无）" : string.Join(", ", sig.DebugDeviceIds)));
                    sb.AppendLine();
                    sb.AppendLine("证书链：");
                    foreach (var c in sig.Certificates)
                    {
                        sb.AppendLine($"- 主题：{c.Subject}");
                        sb.AppendLine($"  颁发者：{c.Issuer}");
                        sb.AppendLine($"  有效期：{c.ValidFrom} ~ {c.ValidTo}{(c.DaysUntilExpiry < 0 ? "（已过期）" : $"（剩余 {c.DaysUntilExpiry} 天）")}");
                        sb.AppendLine($"  序列号：{c.SerialNumber}  算法：{c.KeyAlgorithm} {c.KeyDetails}  CA：{(c.IsCa ? "是" : "否")}");
                        sb.AppendLine($"  SHA-256：{c.Sha256}");
                    }
                }
                var audit = info.Audit;
                if (audit.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"安全审计：评分 {info.Score}/100（高危 {info.HighRiskCount} · 中危 {info.MediumRiskCount} · 低危 {info.LowRiskCount}）");
                    foreach (var a in audit.Take(20)) sb.AppendLine($"- [{a.SeverityLabel}] {a.Category} · {a.Title}：{a.Detail}");
                }
            }
            else if (ext == ".p7b" || ext == ".p7")
            {
                var certs = ReadPkcs7Certs(path);
                sb.AppendLine($"PKCS#7 证书数量：{certs.Count}");
                for (int i = 0; i < certs.Count; i++) sb.AppendLine($"\n--- 证书 {i + 1} ---\n" + DumpCert(certs[i]));
                try
                {
                    var raw = File.ReadAllBytes(path);
                    var text = Encoding.UTF8.GetString(raw);
                    if (text.Contains("\"bundle-info\"") || text.Contains("\"type\""))
                    {
                        var body = text.Contains("\"bundle-info\"") ? text : Encoding.UTF8.GetString(ReadPkcs7Content(path));
                        sb.AppendLine("\n--- 内嵌内容（节选）---\n" + Truncate(body, 3000));
                    }
                }
                catch { }
            }
            else if (ext == ".cer" || ext == ".crt" || ext == ".pem")
            {
                sb.AppendLine(DumpCertFile(path));
            }
            else
            {
                var raw = File.ReadAllBytes(path);
                sb.AppendLine("未知证书类型，前 64 字节（hex）：" + Convert.ToHexString(raw.Take(64).ToArray()));
            }
            _certResult.Text = sb.ToString();
        }
        catch (Exception ex) { _certResult.Text = "解析失败：" + ex.Message; }
    }

    private static string Truncate(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    private static List<X509Certificate2> ReadPkcs7Certs(string path)
    {
        var raw = File.ReadAllBytes(path);
        var text = Encoding.ASCII.GetString(raw);
        var list = new List<X509Certificate2>();
        try
        {
            var cms = new SignedCms();
            if (text.Contains("BEGIN PKCS7") || text.Contains("BEGIN CMS"))
            {
                var pem = text.Substring(text.IndexOf("-----BEGIN", StringComparison.Ordinal));
                var end = pem.IndexOf("-----END", StringComparison.Ordinal);
                var lineEnd = pem.IndexOf('\n', end + 5);
                pem = lineEnd > 0 ? pem[..lineEnd] : pem;
                cms.Decode(Convert.FromBase64String(pem.Replace("-----BEGIN PKCS7-----", "").Replace("-----END PKCS7-----", "").Replace("-----BEGIN CMS-----", "").Replace("-----END CMS-----", "").Replace("\r", "").Replace("\n", "").Trim()));
            }
            else cms.Decode(raw);
            foreach (var c in cms.Certificates) list.Add(c);
            if (list.Count == 0 && cms.ContentInfo.Content != null && cms.ContentInfo.Content.Length > 0)
            {
                try { cms.Decode(ReadPkcs7Content(path)); foreach (var c in cms.Certificates) list.Add(c); } catch { }
            }
        }
        catch { }
        return list;
    }

    private static byte[] ReadPkcs7Content(string path)
    {
        try
        {
            var raw = File.ReadAllBytes(path);
            var cms = new SignedCms();
            cms.Decode(raw);
            return cms.ContentInfo.Content ?? Array.Empty<byte>();
        }
        catch { return Array.Empty<byte>(); }
    }

    private static string DumpCertFile(string path) => DumpCert(new X509Certificate2(path));

    private static string DumpCert(X509Certificate2 c)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"主题：{c.Subject}");
        sb.AppendLine($"颁发者：{c.Issuer}");
        sb.AppendLine($"有效期：{c.NotBefore:yyyy-MM-dd HH:mm:ss} ~ {c.NotAfter:yyyy-MM-dd HH:mm:ss}" + (c.NotAfter < DateTime.Now ? "（已过期）" : $"（剩余 {(int)(c.NotAfter - DateTime.Now).TotalDays} 天）"));
        sb.AppendLine($"序列号：{c.SerialNumber}");
        sb.AppendLine($"公钥算法：{c.GetKeyAlgorithm()} {c.PublicKey.Key.KeySize} bit");
        sb.AppendLine($"签名算法：{c.SignatureAlgorithm?.FriendlyName}");
        sb.AppendLine($"SHA-1：{c.Thumbprint}");
        sb.AppendLine($"SHA-256：{Convert.ToHexString(c.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256))}");
        sb.AppendLine($"CA：{(c.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault()?.CertificateAuthority == true ? "是" : "否")}");
        var sku = c.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (sku != null) sb.AppendLine("密钥用途：" + sku.KeyUsages);
        return sb.ToString();
    }
}

