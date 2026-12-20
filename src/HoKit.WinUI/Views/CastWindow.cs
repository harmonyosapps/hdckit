using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using HoKit.WinUI.Services.Casting;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using WinRT.Interop;

namespace HoKit.WinUI.Views;

/// <summary>投屏窗口：画面渲染、触摸/鼠标反控、侧边工具栏、截屏/录屏、UI 树、扩展控制台与设置。</summary>
public sealed class CastWindow : Window
{
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    private CastSession _session;
    private readonly Grid _root = new();
    private readonly Border _host = new();
    private readonly Image _image = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock _statusText = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _stateBadge = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _keyCapture = new() { Width = 1, Height = 1, Opacity = 0.01, AcceptsReturn = false, IsSpellCheckEnabled = false, IsTabStop = true };
    private readonly TextBlock _hintText = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), HorizontalAlignment = HorizontalAlignment.Right };
    private readonly StringBuilder _pendingInput = new();
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly DispatcherTimer _inputFlushTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private bool _directInput = true;
    private bool _imeComposing;
    private bool _suppressCapture;
    private bool? _lastFocusOk;
    private bool _imGoingAway;
    private WriteableBitmap? _bitmap;
    private H264Decoder? _decoder;
    private byte[]? _lastJpeg;
    private byte[]? _lastBgra;
    private int _bgraW, _bgraH;
    private bool _jpegBusy;
    private int _rotation;
    private bool _mouseMode;
    private bool _dragging;
    private long _lastMoveTick;
    private bool _renderingH264;
    private long _h264Frames;
    private DateTime _lastFpsTime = DateTime.UtcNow;
    private long _lastFrameCount;
    private double _displayFps;
    private readonly DispatcherTimer _statTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private MjpegAviWriter? _recorder;
    private string _recordPath = "";
    private readonly StackPanel _toolbar = new() { Spacing = 4 };
    private Button? _audioToolBtn;
    private int _webShareBusy;
    private long _lastWebShareTick;
    private string _captureDir;
    private int _snapshotSeq;

    public CastWindow(CastSession session)
    {
        _session = session;
        Title = "投屏 - " + session.DeviceName;
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var aw = AppWindow.GetFromWindowId(id);
            aw.Title = $"hdckit 投屏 · {session.DeviceName}";
            aw.SetIcon(ToolLocator.IconPath);
            // 用 Win32 物理像素尺寸居中并限制在工作区内，避免窗口超出屏幕底部被裁掉按钮
            try
            {
                var display = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary);
                var wa = display.WorkArea;
                uint dpi = GetDpiForWindow(hwnd);
                double scale = (dpi > 0 ? dpi : 96) / 96.0;
                int w = (int)Math.Min(560 * scale, wa.Width - 32);
                int h = (int)Math.Min(900 * scale, wa.Height - 32);
                int x = wa.X + Math.Max(0, (wa.Width - w) / 2);
                int y = wa.Y + Math.Max(0, (wa.Height - h) / 2);
                SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0004 | 0x0010 | 0x0040);
            }
            catch { try { aw.Resize(new Windows.Graphics.SizeInt32(520, 860)); } catch { } }
            if (aw.Presenter is OverlappedPresenter p) { p.PreferredMinimumWidth = 380; p.PreferredMinimumHeight = 520; }
        }
        catch { }
        BuildLayout();
        AttachSession(session);
        // UI 线程按显示器刷新节拍主动从最新帧队列取帧渲染：不再为每帧向 DispatcherQueue 排队 + 等待 Task 回调，
        // 避免 UI 线程偶发忙碌时单槽队列整帧被丢造成“小掉帧”。
        CompositionTarget.Rendering += OnCompositionRendering;
        _statTimer.Tick += (_, _) => UpdateStats();
        _statTimer.Start();
        Closed += (_, _) =>
        {
            var serial = _session.Serial;
            _imGoingAway = true;
            _statTimer.Stop();
            try { CompositionTarget.Rendering -= OnCompositionRendering; } catch { }
            StopRecording();
            DetachSession();
            try { _decoder?.Dispose(); } catch { }
            try { _ = AudioPlaybackService.Shared.StopAsync(); } catch { }
            // 关闭窗口即结束投屏会话，避免后台残留 scrcpy 进程/gRPC 连接导致下次打开卡住或黑屏
            _ = CastingService.Shared.StopAsync(serial);
        };
        _root.KeyDown += Root_KeyDown;
        _inputFlushTimer.Tick += async (_, _) => { _inputFlushTimer.Stop(); await FlushPendingInputAsync(); };
        _keyCapture.TextChanged += KeyCapture_TextChanged;
        _keyCapture.TextCompositionStarted += (_, _) => { _imeComposing = true; };
        _keyCapture.TextCompositionEnded += (_, _) =>
        {
            _imeComposing = false;
            DispatcherQueue.TryEnqueue(ProcessCaptureText);
        };
        _keyCapture.KeyDown += KeyCapture_KeyDown;
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated) DispatcherQueue.TryEnqueue(FocusDirectInput);
        };
        _root.Loaded += (_, _) =>
        {
            FocusDirectInput();
            // 隐藏自检：HOKIT_DIRECT_INPUT_TEST=1 时模拟向捕获框输入两段文字，验证捕获→队列→剪贴板粘贴链路
            if (Environment.GetEnvironmentVariable("HOKIT_DIRECT_INPUT_TEST") == "1")
                _ = RunDirectInputSelfTestAsync();
        };
    }

    private async Task RunDirectInputSelfTestAsync()
    {
        await Task.Delay(2500);
        DispatcherQueue.TryEnqueue(() =>
        {
            bool ok = _keyCapture.Focus(FocusState.Programmatic);
            AppLog.Info("DirectInputTest", $"focus={ok} direct={_directInput}");
            _keyCapture.Text = "XY";
        });
        await Task.Delay(250);
        DispatcherQueue.TryEnqueue(() => { _keyCapture.Text = "中文"; });
    }

    public string Serial => _session.Serial;

    // ---------------- 布局 ----------------
    private void BuildLayout()
    {
        _root.Background = Kit.B("HkBackground");
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 顶部信息栏
        var top = new Border { Background = Kit.B("HkSidebar"), BorderBrush = Kit.B("HkBorder"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 8, 14, 8) };
        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stateBadge.Text = "准备中…";
        topRow.Children.Add(_stateBadge);
        _hintText.Text = "直接打字即可输入 · 触摸画面反控";
        Grid.SetColumn(_hintText, 1); topRow.Children.Add(_hintText);
        top.Child = topRow;
        Grid.SetColumnSpan(top, 2);
        _root.Children.Add(top);

        // 画面区域
        _host.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 0, 0));
        var imgLayer = new Grid();
        imgLayer.Children.Add(_image);
        // 无信号提示
        _host.Child = imgLayer;
        _host.PointerPressed += Host_PointerPressed;
        _host.PointerMoved += Host_PointerMoved;
        _host.PointerReleased += Host_PointerReleased;
        _host.PointerCanceled += Host_PointerReleased;
        _host.PointerExited += (_, _) => { if (_mouseMode && !_dragging) _ = SendGesture("MouseMove"); };
        _host.PointerWheelChanged += Host_PointerWheelChanged;
        Grid.SetRow(_host, 1);
        _root.Children.Add(_host);

        // 状态栏 + 隐藏的键盘捕获框：输入焦点始终留在捕获框上，直接在窗口内打字（含中文输入法）即可发送到手机
        var bottom = new StackPanel();
        var statusBar = new Border { Background = Kit.B("HkSidebar"), BorderBrush = Kit.B("HkBorder"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(14, 6, 14, 6), Child = _statusText };
        bottom.Children.Add(statusBar);
        Grid.SetRow(bottom, 2); Grid.SetColumnSpan(bottom, 2);
        _root.Children.Add(bottom);
        _keyCapture.HorizontalAlignment = HorizontalAlignment.Left;
        _keyCapture.VerticalAlignment = VerticalAlignment.Bottom;
        _keyCapture.Margin = new Thickness(2, 0, 0, 2);
        Grid.SetRowSpan(_keyCapture, 3); Grid.SetColumnSpan(_keyCapture, 2);
        _root.Children.Add(_keyCapture);

        // 右侧工具栏
        var tbBorder = new Border { Background = Kit.B("HkSidebar"), BorderBrush = Kit.B("HkBorder"), BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(5, 8, 5, 8) };
        _toolbar.Children.Clear();
        Button ToolA(string label, string tip, Func<Task> action)
        {
            var b = new Button { Content = label, Width = 60, Height = 34, FontSize = 12, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Stretch };
            ToolTipService.SetToolTip(b, tip);
            b.Click += async (_, _) =>
            {
                try { await action(); } catch (Exception ex) { Ui.Error(ex.Message); }
                // 点击工具栏后把焦点还给隐藏捕获框，不打开任何输入框也能继续直接打字
                DispatcherQueue.TryEnqueue(FocusDirectInput);
            };
            _toolbar.Children.Add(b);
            return b;
        }
        Button Tool(string label, string tip, Action click)
        {
            var b = new Button { Content = label, Width = 60, Height = 34, FontSize = 12, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Stretch };
            ToolTipService.SetToolTip(b, tip);
            b.Click += (_, _) => { try { click(); } catch (Exception ex) { Ui.Error(ex.Message); } DispatcherQueue.TryEnqueue(FocusDirectInput); };
            _toolbar.Children.Add(b);
            return b;
        }
        ToolA("旋转", "旋转屏幕方向", async () => { _rotation = (_rotation + 1) % 2; await _session.RotateAsync(_rotation); Ui.Success(_rotation == 1 ? "已切换为横屏" : "已切换为竖屏"); });
        ToolA("亮屏", "点亮屏幕（电源键）", async () => await _session.KeyAsync(18));
        ToolA("主页", "返回桌面（Home）", async () => await _session.KeyAsync(1));
        ToolA("返回", "返回上一级（Back）", async () => await _session.KeyAsync(2));
        ToolA("多任务", "最近任务", async () => await _session.CombineKeysAsync(new[] { 2076, 2049 }));
        ToolA("音量+", "音量加", async () => await _session.KeyAsync(16));
        ToolA("音量-", "音量减", async () => await _session.KeyAsync(17));
        ToolA("静音", "静音切换", async () => await _session.KeyAsync(22));
        _audioToolBtn = ToolA("声音", "开启/关闭手机声音转发到电脑", async () => await ToggleAudioAsync());
        Tool("输入", "直接输入开/关：开启后在窗口内直接打字即可输入到手机", () =>
        {
            _directInput = !_directInput;
            UpdateDirectInputHint();
            Ui.Toast(_directInput ? "直接输入已开启：在窗口内直接打字即可输入到手机" : "直接输入已关闭（点击画面或本按钮可重新开启）");
            if (_directInput) FocusDirectInput();
        });
        Tool("鼠标", "切换鼠标模式（悬停/左键拖动）", () =>
        {
            _mouseMode = !_mouseMode;
            Ui.Toast(_mouseMode ? "鼠标模式已开启：移动=悬停，按住拖动=左键拖动" : "已恢复触摸模式");
            if (_mouseMode) _ = _session.GestureAsync("MouseMove", _session.Width / 2.0, _session.Height / 2.0);
        });
        ToolA("键盘", "设备按键", async () => await ShowKeyPanelAsync());
        ToolA("UI树", "查看界面布局树（UIViewer）", async () => await ShowUiTreeAsync());
        ToolA("截屏", "保存当前画面截图", async () => await SnapshotAsync());
        Tool("录屏", "开始/停止录制 MJPEG 视频", () => ToggleRecording());
        ToolA("扩展", "扩展控制台（输入法/音频）", async () => await ShowExtensionConsoleAsync());
        ToolA("设置", "投屏参数设置", async () => await ShowSettingsAsync());
        ToolA("断开", "关闭投屏", async () => { await CastingService.Shared.StopAsync(_session.Serial); Close(); });
        tbBorder.Child = new ScrollViewer { Content = _toolbar, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(tbBorder, 1); Grid.SetColumn(tbBorder, 1);
        _root.Children.Add(tbBorder);

        Content = _root;
    }



    // ---------------- 会话绑定 / 渲染 ----------------
    private void AttachSession(CastSession s)
    {
        _session = s;
        _rotation = 0;
        _displayFps = 0;
        s.JpegFrame += OnJpegFrame;
        s.DataDisconnected += OnDisconnected;
        s.StateChanged += OnStateChanged;
        lock (_decodeLock)
        {
            _decoder?.Dispose();
            _decoder = s.IsH264 ? new H264Decoder() : null;
        }
        _lastBadge = "";
        lock (_renderLock) _frameQueue.Clear();
        _lastBgra = null; _bgraW = 0; _bgraH = 0;
        _stateBadge.Text = $"{(s.IsH264 ? "H.264 硬解" : "JPEG 流")}{(s.Width > 0 ? $" · {s.Width}×{s.Height}" : "")} · 等待首帧…";
        if (s.IsH264)
        {
            // 在同一把锁内完成“取启动缓存 → 订阅实时流”，启动缓存交给后台线程按序回放，
            // 避免上百个启动包在 UI 线程上解码造成窗口打开后约 1 秒的卡顿；实时包会先等待缓存回放完毕再处理，保证顺序。
            lock (_decodeLock)
            {
                var startup = s.TakeH264StartupPackets();
                s.H264Data += OnH264Data;
                _startupPending = startup;
                AppLog.Info("CastWindow", $"H.264 启动缓存 {startup.Length} 个包（共 {startup.Sum(p => (long)p.Length)} 字节），后台回放");
            }
            _ = Task.Run(() =>
            {
                try { lock (_decodeLock) FlushStartupPendingLocked(); }
                catch (Exception ex) { AppLog.Warn("CastWindow", "H.264 启动缓存回放异常：" + ex.Message); }
            });
            _ = s.RequestIdrAsync();
        }
        else if (s.LastJpeg != null)
        {
            var lj = s.LastJpeg; int lw = s.LastJpegWidth, lh = s.LastJpegHeight;
            _ = DispatcherQueue.TryEnqueue(() => OnJpegFrame(lj, lw, lh));
        }
        _ = TryAutoStartAudioAsync(s.Serial);
    }

    private void DetachSession()
    {
        try
        {
            _session.JpegFrame -= OnJpegFrame;
            _session.H264Data -= OnH264Data;
            _session.DataDisconnected -= OnDisconnected;
            _session.StateChanged -= OnStateChanged;
            lock (_decodeLock) _startupPending = null;
            lock (_renderLock) _frameQueue.Clear();
            _lastBgra = null; _bgraW = 0; _bgraH = 0;
        }
        catch { }
    }

    private async Task TryAutoStartAudioAsync(string serial)
    {
        try
        {
            var (installed, _) = await ExtensionService.Shared.CheckInstalledAsync(serial);
            if (!installed) return;
            if (AudioPlaybackService.Shared.IsRunning) { UpdateAudioButton(); return; }
            await AudioPlaybackService.Shared.StartAsync(serial);
            UpdateAudioButton();
            AppLog.Info("CastWindow", "已在电脑端开启手机音频转发");
        }
        catch (Exception ex) { AppLog.Warn("CastWindow", "自动开启音频转发失败：" + ex.Message); }
    }

    private async Task ToggleAudioAsync()
    {
        var serial = _session.Serial;
        if (AudioPlaybackService.Shared.IsRunning || ExtensionService.Shared.IsAudioRunning)
        {
            await AudioPlaybackService.Shared.StopAsync();
            UpdateAudioButton();
            Ui.Toast("已停止音频转发，手机扬声器已恢复");
            return;
        }
        var (installed, _) = await ExtensionService.Shared.CheckInstalledAsync(serial);
        if (!installed)
        {
            Ui.Warn("尚未安装移动端扩展应用 com.hokit.app。请先点击右侧“扩展”按钮安装扩展应用，再开启声音。");
            return;
        }
        try
        {
            await AudioPlaybackService.Shared.StartAsync(serial);
            UpdateAudioButton();
            Ui.Toast("已开启音频转发（如手机弹出录屏/音频授权，请点击允许）");
        }
        catch (Exception ex) { Ui.Error("开启音频转发失败：" + ex.Message); }
    }

    private void UpdateAudioButton()
    {
        if (_audioToolBtn == null) return;
        var on = AudioPlaybackService.Shared.IsRunning;
        _audioToolBtn.Content = on ? "闭音" : "声音";
        _audioToolBtn.Background = on ? Kit.B("HkAccent") : Kit.B("HkCardHover");
        _audioToolBtn.Foreground = on ? Ui.Brush("#FFFFFF") : Kit.B("HkText");
    }

    private void OnDisconnected()
    {
        App.Main?.DispatcherQueue.TryEnqueue(() =>
        {
            _stateBadge.Text = "连接已断开";
            Ui.Warn("投屏数据连接已断开，可点击 F5 / 重新打开投屏");
        });
    }

    private void OnStateChanged(string state)
    {
        App.Main?.DispatcherQueue.TryEnqueue(() => { if (state == "streaming") _stateBadge.Text = $"{(_session.IsH264 ? "H.264 硬解" : "JPEG 流")}{(_session.Width > 0 ? $" · {_session.Width}×{_session.Height}" : "")} · {(_session.Width > 0 ? "推流中" : "等待首帧…")}"; });
    }

    private async void OnJpegFrame(byte[] jpeg, int w, int h)
    {
        Interlocked.Increment(ref _h264Frames);
        _lastJpeg = jpeg;
        if (_recorder != null) _recorder.WriteFrame(jpeg);
        if (_session.Width == 0 || _session.Height == 0) { _session.Width = w; _session.Height = h; }
        if (_jpegBusy) return;
        _jpegBusy = true;
        int pw = 0, ph = 0;
        byte[]? pixels = null;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(jpeg.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            pw = (int)decoder.PixelWidth; ph = (int)decoder.PixelHeight;
            using var sb = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            pixels = new byte[pw * ph * 4];
            sb.CopyToBuffer(pixels.AsBuffer());
        }
        catch (Exception ex)
        {
            _jpegBusy = false;
            if (Interlocked.Increment(ref _jpegDecodeErrLog) <= 3) AppLog.Warn("CastWindow", "JPEG 解码失败：" + ex.Message);
            return;
        }
        var dq = App.Main?.DispatcherQueue ?? DispatcherQueue;
        if (dq == null || pixels == null || !dq.TryEnqueue(() =>
        {
            try
            {
                if (_bitmap == null || _bitmap.PixelWidth != pw || _bitmap.PixelHeight != ph)
                {
                    _bitmap = new WriteableBitmap(pw, ph);
                    _image.Source = _bitmap;
                    _session.Width = pw; _session.Height = ph;
                }
                using (var s = _bitmap.PixelBuffer.AsStream()) { s.Write(pixels, 0, pixels.Length); }
                _bitmap.Invalidate();
                _stateBadge.Text = $"JPEG · {pw}×{ph} · 推流中";
            }
            catch (Exception ex) { AppLog.Warn("CastWindow", "JPEG 帧渲染失败：" + ex.Message); }
            finally { _jpegBusy = false; }
            if (Interlocked.Increment(ref _jpegRenderFrames) == 1) AppLog.Info("CastWindow", $"已渲染首帧 JPEG {pw}×{ph}");
        }))
        {
            _jpegBusy = false;
        }
    }
    private int _jpegDecodeErrLog;
    private int _jpegRenderFrames;

    private void OnH264Data(byte[] data)
    {
        try
        {
            lock (_decodeLock)
            {
                if (_decoder == null) return;
                FlushStartupPendingLocked();
                FeedPacketLocked(data);
            }
        }
        catch (Exception ex) { AppLog.Warn("CastWindow", "H264 帧处理异常：" + ex.Message); }
    }
    private byte[][]? _startupPending;

    /// <summary>调用方必须持有 _decodeLock：先把启动缓存按到达顺序回放进解码器，再处理实时包。</summary>
    private void FlushStartupPendingLocked()
    {
        var pending = _startupPending;
        if (pending == null) return;
        _startupPending = null;
        if (_decoder == null) return;
        foreach (var pkt in pending) FeedPacketLocked(pkt);
    }

    private void FeedPacketLocked(byte[] data)
    {
        Interlocked.Increment(ref _h264Frames);
        if (_decoder == null) return;
        try
        {
            {
                if (_decoder == null) return;
                long tFeed = System.Diagnostics.Stopwatch.GetTimestamp();
                bool fed = _decoder.Feed(data, out var bgra);
                long feedDt = System.Diagnostics.Stopwatch.GetTimestamp() - tFeed;
                Interlocked.Add(ref _feedTicks, feedDt); Interlocked.Increment(ref _feedCalls);
                if (fed && bgra != null)
                {
                    int w = _decoder.Width, h = _decoder.Height;
                    if (w <= 0 || h <= 0) return;
                    long df = Interlocked.Increment(ref _h264Decoded);
                    if (df <= 3)
                    {
                        long sum = 0; int n = 0;
                        for (int i = 0; i < bgra.Length - 4; i += Math.Max(4, (bgra.Length / 4000 / 4) * 4)) { sum += bgra[i] + bgra[i + 1] + bgra[i + 2]; n += 3; }
                        AppLog.Info("CastWindow", $"H.264 解码帧#{df} {w}×{h} 平均亮度={(n > 0 ? sum / (double)n : 0):0.0}");
                    }
                    PushBgra(bgra, w, h);
                }
                else if (!string.IsNullOrEmpty(_decoder.LastError) && _renderingH264)
                {
                    _renderingH264 = false;
                    App.Main?.DispatcherQueue.TryEnqueue(() => { _stateBadge.Text = "H.264 解码失败：" + _decoder.LastError; });
                }
            }
        }
        catch (Exception ex) { AppLog.Warn("CastWindow", "H264 帧处理异常：" + ex.Message); }
    }
    private readonly object _decodeLock = new();
    private long _h264Decoded;
    private long _feedTicks, _feedCalls, _renderTicks, _renderCalls;

    private readonly object _renderLock = new();
    private readonly Queue<(byte[] Bgra, int W, int H)> _frameQueue = new();
    private int _recordBusy;

    /// <summary>把解码出的最新帧放入短队列（最多积压 2 帧，过载时丢最旧帧），由 CompositionTarget.Rendering 在 UI 线程按刷新节拍取走渲染。</summary>
    private void PushBgra(byte[] bgra, int w, int h)
    {
        lock (_renderLock)
        {
            _frameQueue.Enqueue((bgra, w, h));
            while (_frameQueue.Count > 2) _frameQueue.Dequeue();
        }
    }

    private void OnCompositionRendering(object? sender, object e)
    {
        (byte[] Bgra, int W, int H) frame;
        lock (_renderLock)
        {
            if (_frameQueue.Count == 0) return;
            frame = _frameQueue.Dequeue();
            // 若已积压，直接跳到最新一帧，减少排队延迟
            while (_frameQueue.Count > 1) frame = _frameQueue.Dequeue();
        }
        try { RenderBgraOnUi(frame.Bgra, frame.W, frame.H); }
        catch (Exception ex) { AppLog.Warn("CastWindow", "H264 渲染失败：" + ex.Message); }
        if (Volatile.Read(ref _recordBusy) == 0 && _recorder != null) QueueRecordFrame(frame.Bgra, frame.W, frame.H);
    }

    private void QueueRecordFrame(byte[] bgra, int w, int h)
    {
        if (Interlocked.CompareExchange(ref _recordBusy, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var rec = _recorder;
                if (rec == null) return;
                var jpeg = await EncodeBgraToJpegAsync(bgra, w, h, 80);
                if (jpeg != null)
                {
                    _lastJpeg = jpeg;
                    try { rec.WriteFrame(jpeg); } catch { /* 录制刚好停止 */ }
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _recordBusy, 0); }
        });
    }

    private Stream? _pixelStream;
    private string _lastBadge = "";
    private void RenderBgraOnUi(byte[] bgra, int w, int h)
    {
        _lastBgra = bgra; _bgraW = w; _bgraH = h;
        if (_bitmap == null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
        {
            try { _pixelStream?.Dispose(); } catch { }
            _pixelStream = null;
            _bitmap = new WriteableBitmap(w, h);
            _image.Source = _bitmap;
            _pixelStream = _bitmap.PixelBuffer.AsStream();
        }
        // 复用 PixelBuffer 流，避免每帧新建流对象
        long tR0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var ps = _pixelStream;
        if (ps != null && ps.CanSeek) { ps.Position = 0; ps.Write(bgra, 0, bgra.Length); }
        else using (var s = _bitmap.PixelBuffer.AsStream()) { s.Write(bgra, 0, bgra.Length); }
        long tR1 = System.Diagnostics.Stopwatch.GetTimestamp();
        _bitmap.Invalidate();
        long tR2 = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Add(ref _renderTicks, tR2 - tR0); Interlocked.Increment(ref _renderCalls);
        if (_session.Width != w || _session.Height != h) { _session.Width = w; _session.Height = h; }
        MaybeQueueWebShareFrame(bgra, w, h);
        // 每帧改 TextBlock 会触发 XAML 文本排版，导致 UI 线程抖动；内容不变时只在首帧/尺寸变化时更新。
        var badge = $"H.264 · {w}×{h} · 推流中";
        if (_lastBadge != badge) { _lastBadge = badge; _stateBadge.Text = badge; }
        long rf = Interlocked.Increment(ref _h264RenderFrames);
        if (rf == 1) AppLog.Info("CastWindow", $"已渲染首帧 H.264 {w}×{h}");
        else if (rf % 300 == 0)
        {
            double fq = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            long fc = Math.Max(1, Interlocked.Read(ref _feedCalls));
            long rc = Math.Max(1, Interlocked.Read(ref _renderCalls));
            AppLog.Info("CastWindow", $"H.264 已渲染 {rf} 帧（{_h264Frames} 包 / {_h264Decoded} 解码帧）平均Feed={Interlocked.Read(ref _feedTicks) / fq / fc:0.0}ms 平均Render={Interlocked.Read(ref _renderTicks) / fq / rc:0.0}ms {_decoder?.TimingText}");
        }
    }
    private int _h264RenderFrames;

    private void MaybeQueueWebShareFrame(byte[] bgra, int w, int h)
    {
        if (!WebShareService.Shared.IsSharing(_session.Serial)) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastWebShareTick) < 120) return;
        if (Interlocked.CompareExchange(ref _webShareBusy, 1, 0) != 0) return;
        Interlocked.Exchange(ref _lastWebShareTick, now);
        var serial = _session.Serial;
        _ = Task.Run(async () =>
        {
            try
            {
                var jpeg = await EncodeBgraToJpegAsync(bgra, w, h, 72, 840);
                if (jpeg != null && jpeg.Length > 0) WebShareService.Shared.SubmitJpegFrame(serial, jpeg);
            }
            catch { }
            finally { Interlocked.Exchange(ref _webShareBusy, 0); }
        });
    }

    private static async Task<byte[]?> EncodeBgraToJpegAsync(byte[] bgra, int w, int h, uint quality, int maxWidth = 0)
    {
        try
        {
            uint outW = (uint)w, outH = (uint)h;
            if (maxWidth > 0 && w > maxWidth)
            {
                outW = (uint)maxWidth;
                outH = (uint)Math.Max(2, (int)Math.Round(h * (maxWidth / (double)w)));
                if ((outH & 1) == 1) outH++;
            }
            using var sb = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
            using var stream = new InMemoryRandomAccessStream();
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
            enc.SetSoftwareBitmap(sb);
            enc.BitmapTransform.ScaledWidth = outW; enc.BitmapTransform.ScaledHeight = outH;
            await enc.FlushAsync();
            stream.Seek(0);
            var bytes = new byte[stream.Size];
            await stream.ReadAsync(bytes.AsBuffer(), (uint)stream.Size, InputStreamOptions.None);
            return bytes;
        }
        catch { return null; }
    }

    private void UpdateStats()
    {
        var now = DateTime.UtcNow;
        long frames = _session.Frames > 0 ? _session.Frames : Interlocked.Read(ref _h264Frames);
        double dt = (now - _lastFpsTime).TotalSeconds;
        if (dt >= 0.45) { _displayFps = (frames - _lastFrameCount) / dt; _lastFrameCount = frames; _lastFpsTime = now; }
        var s = _session;
        string rec = _recorder != null ? $" · ● 录制中 {_recorder.FrameCount} 帧" : "";
        _statusText.Text = $"{s.DeviceName} · {(s.IsH264 ? "H.264" : "JPEG")} · {s.Width}×{s.Height} · {_displayFps:0.#} fps · 解码输出 {frames} 帧{rec}";
        if (s.State == "disconnected" || s.State == "reconnecting")
        {
            var badge0 = s.State == "reconnecting" ? "连接中断，正在自动恢复…" : "连接已断开";
            if (_lastBadge != badge0) { _lastBadge = badge0; _stateBadge.Text = badge0; }
        }
        else if (string.IsNullOrEmpty(_decoder?.LastError ?? ""))
        {
            var badge = $"{(_session.IsH264 ? "H.264 硬解" : "JPEG 流")}{(s.Width > 0 ? $" · {s.Width}×{s.Height}" : "")} · {(_session.Width > 0 ? "推流中" : "等待首帧…")}";
            if (_lastBadge != badge) { _lastBadge = badge; _stateBadge.Text = badge; }
        }
    }

    // ---------------- 手势 / 输入 ----------------
    private (double X, double Y, bool Inside) MapPoint(Windows.Foundation.Point pt)
    {
        double iw = _session.Width, ih = _session.Height;
        double hw = _host.ActualWidth, hh = _host.ActualHeight;
        if (iw <= 0 || ih <= 0 || hw <= 0 || hh <= 0) return (0, 0, false);
        double scale = Math.Min(hw / iw, hh / ih);
        double dw = iw * scale, dh = ih * scale;
        double ox = (hw - dw) / 2, oy = (hh - dh) / 2;
        double dx = pt.X - ox, dy = pt.Y - oy;
        bool inside = dx >= 0 && dy >= 0 && dx <= dw && dy <= dh;
        double x = Math.Clamp(dx / dw, 0, 1) * iw;
        double y = Math.Clamp(dy / dh, 0, 1) * ih;
        return (x, y, inside);
    }

    private int _pointerLog;
    private void Host_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_host);
        if (!pt.Properties.IsLeftButtonPressed && e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) return;
        var (x, y, inside) = MapPoint(pt.Position);
        if (Interlocked.Increment(ref _pointerLog) <= 5) AppLog.Info("CastWindow", $"指针按下 host={_host.ActualWidth:0}x{_host.ActualHeight:0} pos={pt.Position.X:0},{pt.Position.Y:0} map={x:0},{y:0} inside={inside} sess={_session.Width}x{_session.Height} mouse={_mouseMode}");
        if (!inside) return;
        FocusDirectInput();
        _dragging = true;
        _host.CapturePointer(e.Pointer);
        if (_mouseMode) _ = Finish(_session.GestureAsync("ButtonLeftDown", x, y));
        else _ = Finish(_session.TouchAsync((int)x, (int)y, "down"));
        e.Handled = true;
    }

    private void Host_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_host);
        var (x, y, inside) = MapPoint(pt.Position);
        if (!inside && !_dragging) return;
        if (!_dragging)
        {
            if (!_mouseMode) return;
            long now = Environment.TickCount64;
            if (now - _lastMoveTick < 16) return;
            _lastMoveTick = now;
            _ = Finish(_session.GestureAsync("MouseMove", x, y));
            return;
        }
        long t = Environment.TickCount64;
        if (t - _lastMoveTick < 12) return;
        _lastMoveTick = t;
        if (_mouseMode) _ = Finish(_session.GestureAsync("ButtonLeftMove", x, y));
        else _ = Finish(_session.TouchAsync((int)x, (int)y, "move"));
    }

    private void Host_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        try { _host.ReleasePointerCapture(e.Pointer); } catch { }
        var pt = e.GetCurrentPoint(_host);
        var (x, y, inside) = MapPoint(pt.Position);
        if (_mouseMode)
        {
            _ = Finish(_session.GestureAsync("ButtonLeftUp", x, y));
            // 鼠标模式下单击：松开后补一次左键点击（与原版一致的 down → up 语义）
            _ = Finish(ClickSequence(x, y));
        }
        else _ = Finish(_session.TouchAsync((int)x, (int)y, "up"));
    }

    private async Task ClickSequence(double x, double y)
    {
        try
        {
            await _session.GestureAsync("ButtonLeftDown", x, y);
            await Task.Delay(45);
            await _session.GestureAsync("ButtonLeftUp", x, y);
        }
        catch { }
    }
    private static async Task Finish(Task t) { try { await t; } catch { } }

    private void Host_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_host);
        var (x, y, inside) = MapPoint(pt.Position);
        if (!inside) return;
        int delta = pt.Properties.MouseWheelDelta;
        if (_mouseMode)
        {
            _ = Finish(_session.GestureAsync(delta > 0 ? "AxisUp" : "AxisDown", x, y));
            _ = Task.Delay(120).ContinueWith(_ => Finish(_session.GestureAsync("AxisStop", x, y)));
        }
        else
        {
            // 非鼠标模式：滚轮模拟手指垂直滑动
            _ = SwipeVerticalAsync(x, y, delta > 0 ? 1 : -1);
        }
        e.Handled = true;
    }

    private async Task SwipeVerticalAsync(double x, double y, int dir)
    {
        try
        {
            double h = _session.Height;
            double y1 = Math.Clamp(y, h * 0.25, h * 0.75);
            double y2 = Math.Clamp(y1 - dir * h * 0.25, 20, h - 20);
            await _session.TouchAsync((int)x, (int)y1, "down");
            for (int i = 1; i <= 4; i++) await _session.TouchAsync((int)x, (int)(y1 + (y2 - y1) * i / 4.0), "move");
            await _session.TouchAsync((int)x, (int)y2, "up");
        }
        catch { }
    }

    private async Task SendGesture(string api)
    {
        try { await _session.GestureAsync(api, _session.Width / 2.0, _session.Height / 2.0); } catch { }
    }

    private void UpdateDirectInputHint()
    {
        _hintText.Text = _directInput ? "直接打字即可输入 · 触摸画面反控" : "直接输入已关闭 · 点击「输入」重新开启";
    }

    private void FocusDirectInput()
    {
        if (_imGoingAway || !_directInput) return;
        try
        {
            bool ok = _keyCapture.Focus(FocusState.Programmatic);
            if (_lastFocusOk != ok)
            {
                _lastFocusOk = ok;
                AppLog.Info("CastWindow", ok ? "直接输入已就绪：在窗口内直接打字即可输入到手机" : "直接输入捕获框聚焦失败");
            }
        }
        catch (Exception ex) { AppLog.Warn("CastWindow", "聚焦直接输入捕获框失败：" + ex.Message); }
    }

    private void KeyCapture_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressCapture || _imeComposing) return;
        ProcessCaptureText();
    }

    /// <summary>把捕获框里新提交的文字（拼音输入法在选词结束后才提交）取出并排队发送到手机。</summary>
    private void ProcessCaptureText()
    {
        if (_suppressCapture || _imeComposing || _imGoingAway) return;
        var now = _keyCapture.Text ?? "";
        if (now.Length == 0) return;
        _suppressCapture = true;
        try
        {
            _keyCapture.Text = "";
            _keyCapture.SelectionStart = 0;
        }
        finally { _suppressCapture = false; }
        AppLog.Info("CastWindow", $"直接输入捕获 {now.Length} 个字符，已加入发送队列");
        lock (_pendingInput) _pendingInput.Append(now);
        _inputFlushTimer.Stop();
        _inputFlushTimer.Start();
    }

    private async Task FlushPendingInputAsync()
    {
        string? text = null;
        lock (_pendingInput)
        {
            if (_pendingInput.Length > 0)
            {
                text = _pendingInput.ToString();
                _pendingInput.Clear();
            }
        }
        if (string.IsNullOrEmpty(text)) return;
        await _inputGate.WaitAsync();
        try { await SendTextToDeviceAsync(text); }
        catch (Exception ex) { Ui.Warn("发送文字失败：" + ex.Message); }
        finally { _inputGate.Release(); }
    }

    private async Task SendTextToDeviceAsync(string text)
    {
        // 首选 UITest 的 Driver.inputText：常驻连接下约 100ms 一次，中英文与标点都直接插入手机当前焦点输入框，也不占用手机剪贴板
        try { await _session.InputTextAsync(text); return; }
        catch (Exception ex) { AppLog.Warn("CastWindow", "UITest 文字输入失败，改用剪贴板粘贴：" + ex.Message); }
        // 回退：写入手机剪贴板后发 Ctrl+V；顺序由 _inputGate 保证，连续打字时按输入顺序粘贴
        await DeviceClipboardService.Shared.SetTextAsync(_session.Serial, text);
        await Task.Delay(60);
        await _session.CombineKeysAsync(DeviceClipboardService.PasteShortcutKeys);
    }

    private async Task SendSpecialKeyAsync(int code)
    {
        _inputFlushTimer.Stop();
        await FlushPendingInputAsync();
        await _inputGate.WaitAsync();
        try { await _session.KeyAsync(code); }
        catch (Exception ex) { Ui.Warn("发送按键失败：" + ex.Message); }
        finally { _inputGate.Release(); }
    }

    private void KeyCapture_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_directInput || _imeComposing) return;
        int? code = e.Key switch
        {
            VirtualKey.Enter => 2054,
            VirtualKey.Back => 2055,
            VirtualKey.Delete => 2056,
            VirtualKey.Tab => 2049,
            VirtualKey.Escape => 2070,
            VirtualKey.Up => 2012,
            VirtualKey.Down => 2013,
            VirtualKey.Left => 2014,
            VirtualKey.Right => 2015,
            _ => null
        };
        if (code == null) return;
        e.Handled = true;
        _ = SendSpecialKeyAsync(code.Value);
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // 隐藏捕获框负责文字与输入法；其他 TextBox（例如弹窗）聚焦时不拦截
        var focused = FocusManager.GetFocusedElement(_root.XamlRoot);
        if (ReferenceEquals(focused, _keyCapture)) return;
        if (focused is TextBox) return;
        if (!_directInput) return;
        // 没有捕获到焦点时（例如对话框关闭后），重新聚焦捕获框并让本次按键走正常文字输入路径
        FocusDirectInput();
    }

    public static int? MapKey(VirtualKey key)
    {
        if (key >= VirtualKey.A && key <= VirtualKey.Z) return 2017 + (int)(key - VirtualKey.A);
        if (key >= VirtualKey.Number0 && key <= VirtualKey.Number9) return 2000 + (int)(key - VirtualKey.Number0);
        return key switch
        {
            VirtualKey.Enter => 2054,
            VirtualKey.Back => 2055,
            VirtualKey.Escape => 2070,
            VirtualKey.Tab => 2049,
            VirtualKey.Space => 2050,
            VirtualKey.Delete => 2056,
            VirtualKey.Up => 2012,
            VirtualKey.Down => 2013,
            VirtualKey.Left => 2014,
            VirtualKey.Right => 2015,
            VirtualKey.F5 => null,
            _ => null
        };
    }

    // ---------------- 按键面板 ----------------
    private async Task ShowKeyPanelAsync()
    {
        var wrap = new StackPanel { Spacing = 8 };
        wrap.Children.Add(Kit.Cap("点击发送 HarmonyOS 按键事件（通过 UITest Driver.triggerKey）"));
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int i = 0; i < 4; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var keys = new (string Label, int Code)[]
        {
            ("Home", 1), ("返回", 2), ("最近任务", 0), ("电源", 18),
            ("音量 +", 16), ("音量 -", 17), ("静音", 22), ("Tab", 2049),
            ("空格", 2050), ("回车", 2054), ("删除", 2055), ("ESC", 2070),
            ("方向上", 2012), ("方向下", 2013), ("方向左", 2014), ("方向右", 2015),
            ("确认", 2016), ("MOVE_HOME", 2081), ("MOVE_END", 2082), ("DEL", 2056)
        };
        int idx = 0;
        foreach (var (label, code) in keys)
        {
            var b = Kit.Btn(label + (code > 0 ? $" ({code})" : ""), async () =>
            {
                try
                {
                    if (label == "最近任务") await _session.CombineKeysAsync(new[] { 2076, 2049 });
                    else await _session.KeyAsync(code);
                    Ui.Toast("已发送按键：" + label);
                }
                catch (Exception ex) { Ui.Error(ex.Message); }
            });
            b.MinWidth = 108;
            Grid.SetRow(b, idx / 4); Grid.SetColumn(b, idx % 4);
            grid.Children.Add(b); idx++;
        }
        for (int i = 0; i < (idx + 3) / 4; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        wrap.Children.Add(grid);
        await Kit.ShowDialog("设备按键", wrap);
    }

    // ---------------- UIViewer ----------------
    private async Task ShowUiTreeAsync()
    {
        var json = await _session.CaptureLayoutAsync(6000);
        if (string.IsNullOrWhiteSpace(json)) { Ui.Warn("未获取到界面布局树（设备可能未响应）"); return; }
        var roots = LayoutParser.Parse(json, out int sw, out int sh);
        var sb = new StringBuilder();
        int count = 0;
        void Walk(LayoutNode n, int depth)
        {
            if (count++ > 1200) return;
            var indent = new string(' ', depth * 2);
            var label = string.IsNullOrWhiteSpace(n.Text) ? "" : $"  \"{n.Text.Replace("\n", " ")}\"";
            sb.AppendLine($"{indent}- {n.Type} {n.Id}{label}  [{n.X},{n.Y} {n.Width}×{n.Height}]");
            if (!string.IsNullOrWhiteSpace(n.Attributes)) sb.AppendLine($"{indent}    {n.Attributes}");
            foreach (var c in n.Children) Walk(c, depth + 1);
        }
        foreach (var r in roots) Walk(r, 0);
        var tb = Kit.MonoBox(sb.ToString(), 460, false); tb.Width = 700;
        var panel = Kit.Col(8, Kit.Cap($"屏幕坐标 {sw}×{sh} · 共 {count} 个节点（仅展示前 1200 个）"), tb,
            Kit.Row(8, Kit.Btn("复制布局树", () => { Ui.CopyText(sb.ToString()); Ui.Success("已复制到剪贴板"); })));
        await Kit.ShowDialog("UIViewer · 界面布局树", panel, "关闭", width: 720);
    }

    // ---------------- 截屏 / 录屏 ----------------
    private string GetCaptureDir()
    {
        var dir = SettingsService.Current.Settings.Casting.CaptureDir;
        if (string.IsNullOrWhiteSpace(dir)) dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "hdckit");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private async Task<byte[]?> EnsureCurrentJpegAsync()
    {
        if (_session.IsH264)
        {
            if (_lastBgra == null || _bgraW <= 0) return null;
            return await EncodeBgraToJpegAsync(_lastBgra, _bgraW, _bgraH, 92);
        }
        return _lastJpeg;
    }

    private async Task SnapshotAsync()
    {
        var jpeg = await EnsureCurrentJpegAsync();
        if (jpeg == null) { Ui.Warn("当前没有可截取的画面"); return; }
        var dir = GetCaptureDir();
        var path = Path.Combine(dir, $"{Safe(_session.DeviceName)}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{_snapshotSeq++}.jpg");
        await File.WriteAllBytesAsync(path, jpeg);
        Ui.Success("截图已保存：" + path);
    }

    private async void ToggleRecording()
    {
        if (_recorder != null)
        {
            var p = _recordPath;
            var frames = _recorder.FrameCount;
            StopRecording();
            Ui.Success($"录屏已保存（{frames} 帧）：{p}");
            return;
        }
        var jpeg = await EnsureCurrentJpegAsync();
        if (jpeg == null) { Ui.Warn("当前没有可录制的画面"); return; }
        var dir = GetCaptureDir();
        _recordPath = Path.Combine(dir, $"{Safe(_session.DeviceName)}_{DateTime.Now:yyyyMMdd_HHmmss}.avi");
        int fps = Math.Clamp((int)Math.Round(_displayFps > 1 ? _displayFps : 15), 1, 30);
        _recorder = new MjpegAviWriter(_recordPath, _session.Width > 0 ? _session.Width : 720, _session.Height > 0 ? _session.Height : 1280, fps);
        Ui.Toast("开始录屏（MJPEG AVI），再次点击“录屏”停止");
    }

    private void StopRecording()
    {
        var r = _recorder;
        _recorder = null;
        try { r?.Dispose(); } catch { }
    }

    private static string Safe(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    // ---------------- 扩展控制台 ----------------
    private async Task ShowExtensionConsoleAsync()
    {
        var status = new TextBlock { Text = "检查扩展服务中…", TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var serial = _session.Serial;
        async Task RefreshStatus()
        {
            try
            {
                var (installed, ver) = await ExtensionService.Shared.CheckInstalledAsync(serial);
                status.Text = installed ? $"移动端扩展 com.hokit.app 已安装，版本 {ver}" : "移动端扩展 com.hokit.app 未安装（点击“安装扩展应用”一键安装）";
            }
            catch (Exception ex) { status.Text = "检查失败：" + ex.Message; }
        }
        var audioInfo = new TextBlock { Text = "音频接收：未启动", FontSize = 12, Foreground = Kit.B("HkTextSecondary") };
        var panel = new StackPanel { Spacing = 8, Width = 520 };
        panel.Children.Add(status);
        panel.Children.Add(Kit.Cap("投屏窗口内直接打字即可输入到手机（支持中文输入法）；此处用于手动粘贴一段文字，移动端扩展仍负责音频流回传。"));
        var recheck = new Button { Content = "重新检查", Style = (Style)Application.Current.Resources["HkSecondaryButton"] };
        recheck.Click += async (_, _) => await RefreshStatus();
        var installBtn = Kit.Primary("安装扩展应用", async () =>
        {
            try { var msg = await ExtensionService.Shared.InstallMobileAppAsync(serial, p => status.Text = p); Ui.Success(msg); await RefreshStatus(); }
            catch (Exception ex) { status.Text = "安装失败：" + ex.Message; Ui.Error(ex.Message); }
        });
        var switchBtn = Kit.Btn("切换输入法", async () =>
        {
            try { var m = await ExtensionService.Shared.SwitchImeAsync(serial); status.Text = m; }
            catch (Exception ex) { Ui.Error(ex.Message); }
        });
        panel.Children.Add(Kit.Row(8, recheck, installBtn, switchBtn));
        var inputRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var tb = Kit.Input("", "输入文字，发送到手机当前输入框…");
        tb.Width = 300;
        var startInput = Kit.Btn("启动输入法服务", async () =>
        {
            try { await ExtensionService.Shared.StartInputServerAsync(serial); status.Text = "输入法服务已启动（端口 9959）"; }
            catch (Exception ex) { status.Text = "启动失败：" + ex.Message; Ui.Error(ex.Message); }
        });
        var send = Kit.Primary("发送文字", async () =>
        {
            try
            {
                if (string.IsNullOrEmpty(tb.Text)) return;
                await DeviceClipboardService.Shared.PasteTextAsync(serial, tb.Text);
                tb.Text = "";
                status.Text = "已写入手机剪贴板并粘贴到当前输入框";
            }
            catch (Exception ex) { Ui.Error("发送失败：" + ex.Message); }
        });
        inputRow.Children.Add(tb); inputRow.Children.Add(send);
        panel.Children.Add(Kit.Row(8, startInput, Kit.Btn("停止输入法服务", async () => { try { await ExtensionService.Shared.StopInputServerAsync(); status.Text = "输入法服务已停止"; } catch { } })));
        panel.Children.Add(inputRow);
        var audioTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        audioTimer.Tick += (_, _) =>
        {
            var svc = AudioPlaybackService.Shared;
            audioInfo.Text = $"音频转发：{(svc.IsRunning ? "已开启" : "未启动")} · {(svc.IsPlaying ? "已连接手机音频" : "等待手机音频流")} · 接收 {FileEntryItem.FormatSize(svc.Bytes)} / 播放 {FileEntryItem.FormatSize(svc.PlayedBytes)}";
        };
        panel.Children.Add(Kit.Row(8,
            Kit.Btn("开启音频转发", async () => { try { await AudioPlaybackService.Shared.StartAsync(serial); UpdateAudioButton(); audioInfo.Text = "音频转发已启动，正在播放到电脑扬声器"; } catch (Exception ex) { Ui.Error(ex.Message); } }),
            Kit.Btn("停止音频转发", async () => { try { await AudioPlaybackService.Shared.StopAsync(); UpdateAudioButton(); audioInfo.Text = "音频转发已停止"; } catch { } })));
        panel.Children.Add(audioInfo);
        panel.Children.Add(Kit.Cap("说明：手机端音频以 48kHz 双声道 16bit PCM 回传，电脑端已完成长度前缀解包并通过 Windows 音频输出实时播放。若手机弹出录音/录屏授权提示，请点击允许。"));
        audioTimer.Start();
        await RefreshStatus();
        await Kit.ShowDialog("扩展控制台", panel, "关闭", width: 560);
        audioTimer.Stop();
    }

    // ---------------- 投屏设置 ----------------
    private async Task ShowSettingsAsync()
    {
        var caps = CapabilityService.Current;
        var cur = _session.Options;
        var mode = Kit.Combo(new[] { "JPEG 流（UITest，兼容性最好）", "H.264 硬解（scrcpy + gRPC，高帧率低延迟）" }, cur.Mode == "h264" ? 1 : 0);
        var fpsBox = Kit.Input(cur.FrameRate.ToString(), "1-120");
        var bitrateBox = Kit.Input(cur.BitrateMbps.ToString(), "1-30");
        var scaleBox = Kit.Input(cur.Scale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), "0.1-1.0");
        var soCombo = Kit.Combo(new[] { "auto（自动适配）", "v1", "v2" }, cur.ScrcpySoVersion == "v2" ? 2 : cur.ScrcpySoVersion == "v1" ? 1 : 0);
        var captureBox = Kit.Input(SettingsService.Current.Settings.Casting.CaptureDir, "留空使用 图片\\hdckit");
        var panel = new StackPanel { Spacing = 8, Width = 460 };
        panel.Children.Add(Kit.Cap($"当前功能上限：最高 {caps.MaxFps}fps · {caps.MaxBitrate / 1_000_000}Mbps · 缩放 {caps.MaxScale:0.##}，设置不可超过上限。"));
        panel.Children.Add(Kit.Cap("编码模式")); panel.Children.Add(mode);
        panel.Children.Add(Kit.Cap("帧率（fps）")); panel.Children.Add(fpsBox);
        panel.Children.Add(Kit.Cap("码率（Mbps，仅 H.264）")); panel.Children.Add(bitrateBox);
        panel.Children.Add(Kit.Cap("画面缩放（0.1 - 1.0）")); panel.Children.Add(scaleBox);
        panel.Children.Add(Kit.Cap("scrcpy so 版本")); panel.Children.Add(soCombo);
        panel.Children.Add(Kit.Cap("截图/录屏保存目录")); panel.Children.Add(captureBox);
        var res = await Kit.ShowDialog("投屏设置", panel, "应用并重连", "取消", width: 500);
        if (res != ContentDialogResult.Primary) return;
        var opt = new CastOptions
        {
            Mode = mode.SelectedIndex == 1 ? "h264" : "jpeg",
            FrameRate = Math.Clamp(int.TryParse(fpsBox.Text, out var f) ? f : 60, 1, caps.MaxFps),
            BitrateMbps = Math.Clamp(int.TryParse(bitrateBox.Text, out var br) ? br : 30, 1, (int)(caps.MaxBitrate / 1_000_000)),
            Scale = Math.Clamp(double.TryParse(scaleBox.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sc) ? sc : caps.MaxScale, 0.1, caps.MaxScale),
            ScrcpySoVersion = soCombo.SelectedIndex == 2 ? "v2" : soCombo.SelectedIndex == 1 ? "v1" : "auto",
            ScreenId = cur.ScreenId
        };
        SettingsService.Current.Update(s => s.Casting.CaptureDir = captureBox.Text.Trim());
        CastingService.SaveOptions(_session.Serial, opt);
        var serial = _session.Serial;
        DetachSession();
        _stateBadge.Text = "正在重启投屏…";
        await CastingService.Shared.StopAsync(serial);
        try
        {
            var targetDev = DeviceService.Shared.Devices.FirstOrDefault(d => d.Serial == serial) ?? new DeviceItem { Serial = serial, Details = _session.Details };
            try { _pixelStream?.Dispose(); } catch { }
            _pixelStream = null;
            _bitmap = null; _image.Source = null; _lastJpeg = null;
            var newSession = await CastingService.Shared.StartAsync(targetDev, opt, p => App.Main?.DispatcherQueue.TryEnqueue(() => _stateBadge.Text = p));
            AttachSession(newSession);
            Ui.Success("投屏已按新参数重新连接");
        }
        catch (Exception ex)
        {
            _stateBadge.Text = "重连失败：" + ex.Message;
            Ui.Error("重连失败：" + ex.Message);
        }
    }
}

/// <summary>把 JPEG 帧序列写入可播放的 MJPEG AVI 文件。</summary>
public sealed class MjpegAviWriter : IDisposable
{
    private readonly FileStream _fs;
    private readonly int _width, _height, _fps;
    private readonly List<(uint Offset, uint Size)> _index = new();
    private readonly object _lock = new();
    private bool _closed;
    public int FrameCount { get; private set; }

    public MjpegAviWriter(string path, int width, int height, int fps)
    {
        _width = Math.Max(2, width); _height = Math.Max(2, height); _fps = Math.Max(1, fps);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        WriteHeaders();
    }

    private void W(BinaryWriter bw) { }
    private void WriteHeaders()
    {
        using var bw = new BinaryWriter(_fs, Encoding.ASCII, true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF")); bw.Write((uint)0); bw.Write(Encoding.ASCII.GetBytes("AVI "));
        long hdrlStart = _fs.Position;
        bw.Write(Encoding.ASCII.GetBytes("LIST")); bw.Write((uint)0); bw.Write(Encoding.ASCII.GetBytes("hdrl"));
        // avih
        bw.Write(Encoding.ASCII.GetBytes("avih")); bw.Write((uint)56);
        bw.Write((uint)(1_000_000 / _fps)); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0x10);
        bw.Write((uint)FrameCount); bw.Write((uint)0); bw.Write((uint)1); bw.Write((uint)0);
        bw.Write((uint)_width); bw.Write((uint)_height); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0);
        // strl
        bw.Write(Encoding.ASCII.GetBytes("LIST")); bw.Write((uint)0); long strlStart = _fs.Position; bw.Write(Encoding.ASCII.GetBytes("strl"));
        bw.Write(Encoding.ASCII.GetBytes("strh")); bw.Write((uint)56);
        bw.Write(Encoding.ASCII.GetBytes("vids")); bw.Write(Encoding.ASCII.GetBytes("MJPG"));
        bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)1); bw.Write((uint)_fps);
        bw.Write((uint)0); bw.Write((uint)FrameCount); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)_width); bw.Write((uint)_height);
        bw.Write((short)0); bw.Write((short)0); bw.Write((short)0); bw.Write((short)0);
        // strf BITMAPINFOHEADER
        bw.Write(Encoding.ASCII.GetBytes("strf")); bw.Write((uint)40);
        bw.Write((uint)40); bw.Write(_width); bw.Write(_height); bw.Write((short)1); bw.Write((short)24);
        bw.Write((uint)0x4D4A5047); bw.Write((uint)(_width * _height * 3)); bw.Write((int)0); bw.Write((int)0); bw.Write((uint)0); bw.Write((uint)0);
        long strlEnd = _fs.Position; PatchSize(bw, strlStart, (uint)(strlEnd - strlStart - 8));
        long hdrlEnd = _fs.Position; PatchSize(bw, hdrlStart, (uint)(hdrlEnd - hdrlStart - 8));
        // LIST movi
        bw.Write(Encoding.ASCII.GetBytes("LIST")); bw.Write((uint)0); bw.Write(Encoding.ASCII.GetBytes("movi"));
        _moviListStart = _fs.Position - 4; // points to size field of LIST movi
    }
    private long _moviListStart;
    private static void PatchSize(BinaryWriter bw, long pos, uint size)
    {
        var p = bw.BaseStream.Position; bw.BaseStream.Position = pos; bw.Write(size); bw.BaseStream.Position = p;
    }

    public void WriteFrame(byte[] jpeg)
    {
        if (jpeg.Length < 4) return;
        lock (_lock)
        {
            if (_closed) return;
            using var bw = new BinaryWriter(_fs, Encoding.ASCII, true);
            long chunkStart = _fs.Position - 8; // for idx1 offset relative to 'movi'
            _index.Add(((uint)(chunkStart - (_moviListStart + 4)), (uint)jpeg.Length));
            bw.Write(Encoding.ASCII.GetBytes("00dc")); bw.Write((uint)jpeg.Length); bw.Write(jpeg);
            if ((jpeg.Length & 1) == 1) bw.Write((byte)0);
            FrameCount++;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            using var bw = new BinaryWriter(_fs, Encoding.ASCII, true);
            long moviEnd = _fs.Position;
            uint moviSize = (uint)(moviEnd - _moviListStart - 4);
            var p = bw.BaseStream.Position; bw.BaseStream.Position = _moviListStart; bw.Write(moviSize); bw.BaseStream.Position = p;
            // idx1
            bw.Write(Encoding.ASCII.GetBytes("idx1")); bw.Write((uint)(_index.Count * 16));
            foreach (var (off, size) in _index)
            {
                bw.Write(Encoding.ASCII.GetBytes("00dc")); bw.Write((uint)0x10); bw.Write(off); bw.Write(size);
            }
            long end = _fs.Position;
            bw.BaseStream.Position = 4; bw.Write((uint)(end - 8));
            // patch strh dwLength & avih dwTotalFrames
            bw.BaseStream.Position = 48; bw.Write((uint)FrameCount);
            bw.Flush();
            _fs.Dispose();
        }
    }
}