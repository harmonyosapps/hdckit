using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using HoKit.WinUI.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using WinRT.Interop;

namespace HoKit.WinUI;

public sealed partial class MainWindow : Window
{
    private string _currentKey = "";
    private RectInt32 _initRect; private bool _boundsApplied; private HuaweiLoginSession? _loginSession;
    public static MainWindow? Instance { get; private set; }

    public MainWindow()
    {
        Instance = this;
        this.InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            AppWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(id);
            AppWindow.Title = "hdckit";
            var display = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary);
            var wa = display.WorkArea;
            // AppWindow 的坐标/尺寸都以 DIP 为单位：把物理工作区换算成 DIP，避免高 DPI（150%）下窗口只占 2/3 屏、按钮被挤出卡片
            double scale = Math.Max(0.5, GetDpiForWindow(hwnd) / 96.0);
            double waW = wa.Width / scale, waH = wa.Height / scale;
            int maxW = Math.Max(760, (int)Math.Floor(waW - 24)), maxH = Math.Max(560, (int)Math.Floor(waH - 24));
            int w = Math.Clamp((int)SettingsService.Current.Settings.MainWindowWidth, 760, maxW);
            int h = Math.Clamp((int)SettingsService.Current.Settings.MainWindowHeight, 560, maxH);
            int x = (int)Math.Round(wa.X / scale) + Math.Max(0, (maxW - w) / 2), y = (int)Math.Round(wa.Y / scale) + Math.Max(0, (int)(waH - h) / 2);
            // AppWindow.MoveAndResize 接收物理像素；XAML 布局用 DIP，这里把 DIP 设计尺寸乘上缩放比
            _initRect = new RectInt32((int)Math.Round(x * scale), (int)Math.Round(y * scale), (int)Math.Round(w * scale), (int)Math.Round(h * scale));
            AppWindow.MoveAndResize(_initRect);
            AppWindow.SetIcon(ToolLocator.IconPath);
            if (AppWindow.Presenter is OverlappedPresenter p) { p.PreferredMinimumWidth = 760; p.PreferredMinimumHeight = 560; }
        }
        catch (Exception ex) { AppLog.Warn("MainWindow", "窗口初始化：" + ex.Message); }

        try
        {
            var ico = Path.Combine(ToolLocator.AssetsDir, "icon.ico");
            if (File.Exists(ToolLocator.LogoPath)) { }
        }
        catch { }

        RootGrid.Drop += RootGrid_Drop;
        RootGrid.DragOver += (s, e) => { e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy; };
        this.Closed += (_, _) =>
        {
            try
            {
                SettingsService.Current.Update(s =>
                {
                    if (AppWindow != null)
                    {
                        double sc = Math.Max(0.5, GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0);
                        s.MainWindowWidth = (int)Math.Round(AppWindow.Size.Width / sc);
                        s.MainWindowHeight = (int)Math.Round(AppWindow.Size.Height / sc);
                    }
                });
                DeviceService.Shared.Stop();
                CastingService.Shared.Shutdown();
                WebShareService.Shared.StopAsync().GetAwaiter().GetResult();
                LanSyncService.Shared.StopAsync().GetAwaiter().GetResult();
                ExtensionService.Shared.DisconnectAsync().GetAwaiter().GetResult();
                if (SettingsService.Current.Settings.CleanupHdcOnExit) { try { HdcService.Shared.KillServerAsync().Wait(2000); } catch { } }
            }
            catch { }
            Environment.Exit(0);
        };

        DeviceService.Shared.Changed += UpdateStatus;
        CastingService.Shared.SessionsChanged += UpdateStatus;
        WebShareService.Shared.PendingChanged += () => DispatcherQueue.TryEnqueue(WebShareApprovalWindow.Sync);
        WebShareService.Shared.ViewersChanged += () => DispatcherQueue.TryEnqueue(UpdateStatus);
        WebShareService.Shared.StateChanged += () => DispatcherQueue.TryEnqueue(() => { UpdateStatus(); WebShareApprovalWindow.Sync(); });
        Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        Timer.Tick += async (_, _) =>
        {
            var v = DeviceService.Shared.HdcVersion;
            StatusHdc.Text = string.IsNullOrEmpty(v) ? "HDC —" : "HDC " + v;
            if (DeviceService.Shared.Devices.Count == 0) await DeviceService.Shared.RefreshAsync();
            UpdateStatus();
        };
        Timer.Start();
        DeviceService.Shared.Start();
        HuaweiAccountService.Shared.Changed += () => DispatcherQueue.TryEnqueue(UpdateAccountUi);
        HuaweiAccountService.Shared.Initialize();
        UpdateAccountUi();

        // 默认页面 + 启动参数：等窗口激活、根元素加载完成后再导航，避免 Frame 在加载前导航引发原生崩溃
        RootGrid.Loaded += (_, _) =>
        {
            if (_started) return;
            _started = true;
            try
            {
                AppLog.Info("MainWindow", "根元素已加载，开始导航默认页面");
                var first = Nav.MenuItems.OfType<NavigationViewItem>().First();
                Nav.SelectedItem = first;
                if (Nav.SelectedItem == null) NavigateTo("devices");
                var pageIdx = Array.IndexOf(App.StartupArgs, "--page");
                if (pageIdx >= 0 && pageIdx + 1 < App.StartupArgs.Length)
                {
                    try { NavigateTo(App.StartupArgs[pageIdx + 1].ToLowerInvariant()); } catch (Exception ex) { AppLog.Warn("MainWindow", "指定页面打开失败：" + ex.Message); }
                }
                var startFile = App.StartupArgs.FirstOrDefault(a => File.Exists(a) && (a.EndsWith(".hap", StringComparison.OrdinalIgnoreCase) || a.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || a.EndsWith(".hsp", StringComparison.OrdinalIgnoreCase)));
                if (startFile != null) NavigateTo("inspect", startFile);
                AppLog.Info("MainWindow", "默认页面导航完成");
                var snapDir = Environment.GetEnvironmentVariable("HDCKIT_UI_SNAPSHOT");
                if (!string.IsNullOrEmpty(snapDir))
                {
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            Directory.CreateDirectory(snapDir!);
                            await Task.Delay(700);
                            Nav.IsPaneOpen = false;
                            await Task.Delay(700);
                            await CaptureUiSnapshotAsync(Path.Combine(snapDir!, "ui_nav_closed.png"));
                            Nav.IsPaneOpen = true;
                            await Task.Delay(900);
                            await CaptureUiSnapshotAsync(Path.Combine(snapDir!, "ui_nav_open.png"));
                            AppLog.Info("UiSnap", "OK " + snapDir);
                        }
                        catch (Exception ex) { AppLog.Error("UiSnap", ex.ToString()); }
                        try { Close(); } catch { }
                        Environment.Exit(0);
                    });
                }
                if (App.StartupArgs.Contains("--smoke-pages"))
                {
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        await Task.Delay(300);
                        var keys = new[] { "synergy", "repository", "signing", "inspect", "perf", "guide", "settings", "about", "devices" };
                        foreach (var k in keys)
                        {
                            try { NavigateTo(k); AppLog.Info("Smoke", "页面 OK: " + k); }
                            catch (Exception ex) { AppLog.Error("Smoke", "页面失败: " + k + " -> " + ex); }
                            await Task.Delay(150);
                        }
                        AppLog.Info("Smoke", "全部页面构造完成");
                        try { Close(); } catch { Environment.Exit(0); }
                    });
                }
            }
            catch (Exception ex) { AppLog.Error("MainWindow", "启动导航失败：" + ex); }
        };
    }
    private bool _started;

    public DispatcherTimer Timer { get; }
    public AppWindow? AppWindow { get; }

    private void RootGrid_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
        var items = e.DataView.GetStorageItemsAsync().AsTask().GetAwaiter().GetResult();
        var file = items.OfType<Windows.Storage.StorageFile>().FirstOrDefault();
        if (file == null) return;
        var target = SettingsService.Current.Settings.HapOpenTarget;
        NavigateTo(target is "signing" or "quicksign" ? "signing" : "inspect", file.Path);
    }

    public void NavigateTo(string key, object? parameter = null)
    {
        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == key)
                   ?? Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag is string t && t.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (item == null) return;
        if (Nav.SelectedItem != item) { Nav.SelectedItem = item; }
        NavigateCore(key, parameter);
    }

    public void NavigateTo(string key, string subKey)
    {
        NavigateTo(key, (object)subKey);
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string key)
        {
            NavigateCore(key, null);
        }
    }
    private void NavigateCore(string key, object? parameter)
    {
        if (key == _currentKey && parameter == null) return;
        _currentKey = key;
        try
        {
            Page page = key switch
            {
                "devices" => new DevicesPage(),
                "synergy" => new SynergyPage(),
                "repository" => new RepositoryPage(),
                "signing" => new SigningPage(),
                "inspect" => new InspectPage(),
                "perf" => new PerfPage(),
                "guide" => new GuidePage(),
                "settings" => new SettingsPage(),
                "about" => new AboutPage(),
                _ => new DevicesPage()
            };
            if (parameter is string spath && File.Exists(spath))
            {
                if (page is InspectPage ip) ip.EnterWithFile(spath);
                else if (page is SigningPage sgp) sgp.EnterWithFile(spath);
            }
            ContentHost.Children.Clear();
            ContentHost.Children.Add(page);
        }
        catch (Exception ex)
        {
            AppLog.Error("MainWindow", "导航失败：" + ex);
            ShowToast("页面打开失败：" + ex.Message, InfoBarSeverity.Error);
        }
    }

    public void UpdateStatus()
    {
        var list = DeviceService.Shared.Devices;
        int usb = list.Count(d => !d.IsWifi), wifi = list.Count(d => d.IsWifi);
        StatusDevices.Text = $"设备 {list.Count} 台（USB {usb} · Wi-Fi {wifi}）";
        StatusCast.Text = WebShareService.Shared.IsRunning
            ? $"投屏中 {CastingService.Shared.ActiveCount} 路 · 网页分享 {WebShareService.Shared.ConnectedCount} 人"
            : $"投屏中 {CastingService.Shared.ActiveCount} 路";
    }

    public void ShowToast(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ToastBar.Severity = severity;
            ToastBar.Message = message;
            ToastBar.IsOpen = true;
        });
    }

    private async Task CaptureUiSnapshotAsync(string path)
    {
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(RootGrid);
        var pixels = await rtb.GetPixelsAsync();
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
        stream.Seek(0);
        using var fs = File.Create(path);
        await stream.AsStreamForRead().CopyToAsync(fs);
    }

    private void ApplyWin32Bounds()
    {
        try
        {
            if (_initRect.Width <= 0) return;
            var hwnd = WindowNative.GetWindowHandle(this);
            SetWindowPos(hwnd, IntPtr.Zero, _initRect.X, _initRect.Y, _initRect.Width, _initRect.Height, 0x0004 | 0x0010 | 0x0040);
        }
        catch { }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void UpdateAccountUi()
    {
        var u = HuaweiAccountService.Shared.User;
        if (u == null)
        {
            AccountName.Text = "华为账号 · 未登录";
            AccountSub.Text = "点击登录";
        }
        else
        {
            AccountName.Text = "华为账号 · " + u.ShowName;
            AccountSub.Text = (u.RealName ? "已实名" : "未实名") + (HuaweiAccountService.Shared.Refreshing ? " · 刷新中…" : " · 点击查看/退出");
        }
    }

    private async void AccountBtn_Click(object sender, RoutedEventArgs e)
    {
        await ShowAccountDialogAsync();
    }

    public async Task ShowAccountDialogAsync()
    {
        var svc = HuaweiAccountService.Shared;
        var panel = new StackPanel { Spacing = 12, MinWidth = 460 };
        var dlg = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "华为开发者账号",
            Content = panel,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        void Build()
        {
            panel.Children.Clear();
            var u = svc.User;
            if (u == null)
            {
                panel.Children.Add(Kit.Body("登录华为开发者账号后，可使用与华为账号相关的云服务能力。密码仅在你本机浏览器中的华为官方页面输入，hdckit 不会接触你的密码。"));
                var status = Kit.Cap("当前未登录。点击下方按钮会打开浏览器完成华为账号授权。");
                status.TextWrapping = TextWrapping.Wrap;
                panel.Children.Add(status);
                var urlBox = Kit.MonoBox("", 60, true, false);
                urlBox.Visibility = Visibility.Collapsed;
                panel.Children.Add(urlBox);
                var copyBtn = Kit.Btn("复制登录链接", () => { if (urlBox.Text.Length > 0) { Ui.CopyText(urlBox.Text); Ui.Success("已复制登录链接"); } });
                copyBtn.Visibility = Visibility.Collapsed;
                var loginBtn = Kit.Primary("浏览器登录", null);
                loginBtn.Click += async (_, _) =>
                {
                    loginBtn.IsEnabled = false;
                    status.Text = "正在准备本地回调端口…";
                    try
                    {
                        var session = await svc.StartLoginAsync();
                        _loginSession = session;
                        urlBox.Text = session.AuthUrl;
                        urlBox.Visibility = Visibility.Visible;
                        copyBtn.Visibility = Visibility.Visible;
                        status.Text = session.BrowserOpened
                            ? "已打开浏览器，请在浏览器中完成华为账号登录授权（5 分钟内有效）…"
                            : "未能自动打开浏览器，请复制下方登录链接到浏览器中打开并完成授权…";
                        try
                        {
                            var user = await session.Result;
                            _loginSession = null;
                            Ui.Success("华为账号登录成功");
                            Build();
                        }
                        catch (Exception ex)
                        {
                            _loginSession = null;
                            status.Text = "登录未完成：" + ex.Message;
                            loginBtn.IsEnabled = true;
                        }
                        UpdateAccountUi();
                    }
                    catch (Exception ex)
                    {
                        status.Text = "无法发起登录：" + ex.Message;
                        loginBtn.IsEnabled = true;
                    }
                };
                panel.Children.Add(Kit.WrapRow(8, loginBtn, copyBtn));
            }
            else
            {
                var refreshed = "";
                try { if (u.UpdatedAt > 0) refreshed = DateTimeOffset.FromUnixTimeSeconds(u.UpdatedAt).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"); } catch { }
                panel.Children.Add(Kit.InfoGrid(
                    ("显示名称", u.ShowName),
                    ("用户名 / 昵称", (string.IsNullOrEmpty(u.Name) ? "—" : u.Name) + " / " + (string.IsNullOrEmpty(u.NickName) ? "—" : u.NickName)),
                    ("华为账号 ID", u.UserId),
                    ("实名状态", u.RealName ? "已实名" : "未实名"),
                    ("站点 / 区域", u.SiteId + " / " + u.Region),
                    ("登录时间", refreshed == "" ? "—" : refreshed)));
                panel.Children.Add(Kit.Cap("登录凭据经 Windows DPAPI 加密保存在本机，仅用于调用华为开发者接口。"));
                var status = Kit.Cap(svc.Refreshing ? "正在刷新账号信息…" : "");
                var refreshBtn = Kit.Btn("刷新账号信息", null);
                refreshBtn.IsEnabled = !svc.Refreshing;
                refreshBtn.Click += async (_, _) =>
                {
                    refreshBtn.IsEnabled = false;
                    status.Text = "正在刷新账号信息…";
                    var ok = await svc.RefreshAsync(false);
                    Ui.Toast(ok ? "账号信息已刷新" : "无法刷新（凭据可能已失效，请重新登录）", ok ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
                    if (svc.SignedIn) Build(); else Build();
                };
                var copyIdBtn = Kit.Btn("复制账号 ID", () => { Ui.CopyText(u.UserId); Ui.Success("已复制账号 ID"); });
                var logoutBtn = Kit.Danger("退出登录", async () =>
                {
                    if (!await Kit.Confirm("退出华为账号", "确定退出当前华为开发者账号吗？本地保存的登录凭据会被删除。")) return;
                    svc.Logout();
                    dlg.Hide();
                    Ui.Success("已退出登录");
                });
                panel.Children.Add(Kit.WrapRow(8, refreshBtn, copyIdBtn, logoutBtn));
                panel.Children.Add(status);
            }
        }
        Build();
        dlg.Closed += (_, _) =>
        {
            try { _loginSession?.Cancel(); } catch { }
            _loginSession = null;
        };
        await dlg.ShowAsync();
    }
}
