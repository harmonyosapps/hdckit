using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using HoKit.WinUI.Services.Casting;
using HoKit.WinUI.Views;
using Microsoft.UI.Xaml;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace HoKit.WinUI;

internal static class SingleFileBootstrap
{
    internal static string ExeDir
    {
        get
        {
            try
            {
                var p = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(p))
                {
                    var d = Path.GetDirectoryName(p);
                    if (!string.IsNullOrWhiteSpace(d)) return d!;
                }
            }
            catch { }
            return AppContext.BaseDirectory;
        }
    }

    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Init()
    {
        var baseDir = AppContext.BaseDirectory;
        // 单文件自包含发布时，Windows App SDK 需要此目录变量才能在解包后的临时目录里正确定位原生组件。
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY")))
            Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY", baseDir);

        // 非打包 WinUI 的 LoadComponent 会按 exe 所在目录查找编译后的 .xbf；
        // 单文件模式先把解包目录中的少量 .xbf 同步到 exe 目录，Assets 工具目录仍保持外置。
        try
        {
            if (string.Equals(Path.GetFullPath(baseDir).TrimEnd('\\'), Path.GetFullPath(ExeDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            foreach (var src in Directory.EnumerateFiles(baseDir, "*.xbf", SearchOption.AllDirectories))
            {
                try
                {
                    var rel = Path.GetRelativePath(baseDir, src);
                    var dst = Path.Combine(ExeDir, rel);
                    var dir = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.Copy(src, dst, overwrite: true);
                }
                catch { }
            }
        }
        catch { }
    }
}

public partial class App : Application
{
    public static MainWindow? Main { get; private set; }
    public static string[] StartupArgs { get; private set; } = Array.Empty<string>();

    public App()
    {
        this.InitializeComponent();
        UnhandledException += (_, e) =>
        {
            AppLog.Error("App", "未处理异常：" + e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Error("App", "域异常：" + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLog.Error("App", "任务异常：" + e.Exception); e.SetObserved(); };
        try { StartupArgs = Environment.GetCommandLineArgs().Skip(1).ToArray(); } catch { StartupArgs = Array.Empty<string>(); }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppLog.Info("App", "hdckit WinUI 启动，版本 2.2.3");
        Main = new MainWindow();
        Main.Activate();
        if (StartupArgs.Contains("--cast-test")) _ = RunCastTestAsync();
        if (StartupArgs.Contains("--repo-test")) _ = RunRepoTestAsync();
        if (StartupArgs.Contains("--audio-player-test")) _ = RunAudioPlayerTestAsync();
        if (StartupArgs.Contains("--clipboard-test")) _ = RunClipboardTestAsync();
        if (StartupArgs.Contains("--auto-sign-test")) _ = RunAutoSignTestAsync();
    }

    private static async Task RunClipboardTestAsync()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("HOKIT_CAST_TEST_HIDE") == "1") { try { Main?.AppWindow.Hide(); } catch { } }
            int idx = Array.IndexOf(StartupArgs, "--clipboard-test");
            string serial = idx + 1 < StartupArgs.Length ? StartupArgs[idx + 1] : "";
            string text = idx + 2 < StartupArgs.Length ? StartupArgs[idx + 2] : "hdckit剪贴板测试 123";
            if (string.IsNullOrEmpty(serial)) { AppLog.Error("ClipboardTest", "缺少设备序列号"); return; }
            bool sup = await DeviceClipboardService.Shared.SupportsAsync(serial);
            string? old = await DeviceClipboardService.Shared.GetTextAsync(serial);
            await DeviceClipboardService.Shared.SetTextAsync(serial, text);
            string? back = await DeviceClipboardService.Shared.GetTextAsync(serial);
            AppLog.Info("ClipboardTest", $"RESULT supported={sup} oldLen={old?.Length ?? 0} setLen={text.Length} backLen={back?.Length ?? 0} match={back == text} text={back}");
            if (!string.IsNullOrEmpty(old)) await DeviceClipboardService.Shared.SetTextAsync(serial, old!);
            AppLog.Info("ClipboardTest", $"RESTORE oldLen={old?.Length ?? 0} currentLen={(await DeviceClipboardService.Shared.GetTextAsync(serial))?.Length ?? 0}");
        }
        catch (Exception ex) { AppLog.Error("ClipboardTest", "失败：" + ex.Message); }
        finally { try { Application.Current.Exit(); } catch { } }
    }

    private static async Task RunAutoSignTestAsync()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (Environment.GetEnvironmentVariable("HOKIT_CAST_TEST_HIDE") == "1") { try { Main?.AppWindow.Hide(); } catch { } }
            int idx = Array.IndexOf(StartupArgs, "--auto-sign-test");
            string serial = idx + 1 < StartupArgs.Length ? StartupArgs[idx + 1] : "";
            string hap = idx + 2 < StartupArgs.Length ? StartupArgs[idx + 2] : "";
            if (string.IsNullOrEmpty(serial) || string.IsNullOrEmpty(hap) || !File.Exists(hap)) { AppLog.Error("AutoSignTest", "参数无效或文件不存在"); return; }
            AppLog.Info("AutoSignTest", $"START serial={serial} hap={hap} size={new FileInfo(hap).Length} loggedIn={HuaweiAccountService.Shared.User != null}");
            string? udid = null;
            try { var d = await DeviceService.Shared.CollectDetailsAsync(serial); udid = d?.Udid; AppLog.Info("AutoSignTest", $"device={d?.Name} udidLen={udid?.Length ?? 0}"); } catch (Exception ex) { AppLog.Warn("AutoSignTest", "获取设备信息失败：" + ex.Message); }
            var progress = new Progress<(int Percent, string Message)>(p => AppLog.Info("AutoSignTest", $"{p.Percent}% {p.Message}"));
            var output = await RepositoryInstallService.AutoSignAsync(hap, serial, udid, progress);
            AppLog.Info("AutoSignTest", $"RESULT success=True output={output} outBytes={new FileInfo(output).Length} seconds={sw.Elapsed.TotalSeconds:0.0}");
        }
        catch (Exception ex) { AppLog.Error("AutoSignTest", $"RESULT success=False seconds={sw.Elapsed.TotalSeconds:0.0} error={ex.Message}"); }
        finally { try { Application.Current.Exit(); } catch { } }
    }

    // 隐藏自检：HoKit.exe --cast-test jpeg|h264 [serial] [--cast-win]，运行 6 秒并把统计写入日志、首帧写入 D:\tmp\cast-test-<mode>.jpg
    private static async Task RunRepoTestAsync()
    {
        try
        {
            var r = await RepositoryService.Shared.FetchPageAsync("", "", "popular", 1, 5);
            var first = r.Items.FirstOrDefault();
            AppLog.Info("RepoTest", $"RESULT total={r.Total} page={r.Page} size={r.Size} items={r.Items.Count} first={first?.Title} v={first?.Version} icon={first?.IconUrl} url={(first?.DownloadUrl ?? "").Length}");
            var q = await RepositoryService.Shared.FetchPageAsync("dsh", "开发", "updated", 1, 5);
            AppLog.Info("RepoTest", $"QUERY total={q.Total} items={q.Items.Count} first={q.Items.FirstOrDefault()?.Title}");
        }
        catch (Exception ex) { AppLog.Error("RepoTest", "失败：" + ex.Message); }
        finally { try { Application.Current.Exit(); } catch { } }
    }

    private static async Task RunAudioPlayerTestAsync()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("HOKIT_CAST_TEST_HIDE") == "1") { try { Main?.AppWindow.Hide(); } catch { } }
            using var player = new PcmAudioPlayer();
            const int rate = 48000, ch = 2, bits = 16;
            int chunkFrames = rate / 100; // 10ms
            int chunkBytes = chunkFrames * ch * bits / 8;
            var chunk = new byte[chunkBytes];
            for (int i = 0; i < chunkFrames; i++) { short s = (short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 8000); for (int c = 0; c < ch; c++) { chunk[i * 4 + c * 2] = (byte)(s & 0xFF); chunk[i * 4 + c * 2 + 1] = (byte)(s >> 8); } }
            for (int k = 0; k < 24; k++) { player.Push(chunk, rate, ch, bits); await Task.Delay(10); }
            await Task.Delay(300);
            AppLog.Info("AudioTest", $"RESULT open={player.IsOpen} written={player.WrittenBytes} dropped={player.DroppedBytes} muted={Environment.GetEnvironmentVariable("HOKIT_AUDIO_MUTED")}");
        }
        catch (Exception ex) { AppLog.Error("AudioTest", "失败：" + ex); }
        finally { try { Application.Current.Exit(); } catch { } }
    }

    private static async Task RunCastTestAsync()
    {
        try
        {
            int idx = Array.IndexOf(StartupArgs, "--cast-test");
            string mode = idx + 1 < StartupArgs.Length ? StartupArgs[idx + 1].ToLowerInvariant() : "jpeg";
            string? serial = idx + 2 < StartupArgs.Length && !StartupArgs[idx + 2].StartsWith("--") ? StartupArgs[idx + 2] : null;
            if (string.IsNullOrEmpty(serial))
            {
                var targets = HdcParsing.ParseTargets((await HdcService.Shared.ListTargetsAsync()).Output);
                var first = targets.FirstOrDefault(t => t.State is "connected" or "connecting" or "unknown");
                serial = string.IsNullOrEmpty(first.Serial) ? null : first.Serial;
            }
            if (string.IsNullOrEmpty(serial)) { AppLog.Error("CastTest", "未找到在线设备"); return; }
            var details = await DeviceService.Shared.CollectDetailsAsync(serial);
            AppLog.Info("CastTest", $"设备 {serial} {details.Name}/{details.Model} UiTest={details.UiTestVersion} proto={details.ProtocolVersion} abi={details.AbiType}");
            var item = new DeviceItem { Serial = serial, Details = details };
            var opt = new CastOptions { Mode = mode, FrameRate = 60, BitrateMbps = 20, Scale = 1.0, ScrcpySoVersion = Environment.GetEnvironmentVariable("HOKIT_CAST_TEST_SO") ?? "1.5" };
            bool castWin = StartupArgs.Contains("--cast-win");
            int jpegFrames = 0, h264Bytes = 0, decodedFrames = 0, saved = 0;
            byte[]? lastBgra = null; int lastW = 0, lastH = 0;
            H264Decoder? decoder = mode == "h264" && !castWin ? new H264Decoder() : null;
            if (Environment.GetEnvironmentVariable("HOKIT_CAST_TEST_HIDE") == "1") { try { Main?.AppWindow.Hide(); } catch { } }
            var session = await CastingService.Shared.StartAsync(item, opt, p => AppLog.Info("CastTest", "进度：" + p));
            int castWaitMs = int.TryParse(Environment.GetEnvironmentVariable("HOKIT_CAST_TEST_SECONDS"), out var testSeconds) && testSeconds > 0 ? testSeconds * 1000 : 7600;
            if (castWin)
            {
                Main?.DispatcherQueue.TryEnqueue(() =>
                {
                    var w = new CastWindow(session);
                    w.Activate();
                    AppLog.Info("CastTest", "已打开 CastWindow（H.264 UI 实测）");
                });
                await Task.Delay(1400);
                if (Environment.GetEnvironmentVariable("HOKIT_CAST_TEST_WEB") == "1")
                {
                    try
                    {
                        var url = await WebShareService.Shared.StartAsync(new List<CastSession> { session }, "test", false, 8);
                        AppLog.Info("CastTest", "WebShare 已启动：" + url);
                        using (var hc = new HttpClient())
                        {
                            var info = await hc.GetStringAsync($"{WebShareService.Shared.BaseUrl}/api/info?t={WebShareService.Shared.ShareToken}&id={session.Serial}");
                            AppLog.Info("CastTest", "WebShare /api/info：" + info[..Math.Min(300, info.Length)]);
                            var html = await hc.GetStringAsync(url);
                            AppLog.Info("CastTest", $"WebShare 首页 HTML={html.Length} 字节");
                        }
                        await Task.Delay(3500);
                        AppLog.Info("CastTest", $"WebShare RESULT latestJpegBytes={WebShareService.Shared.LatestFrameBytes(session.Serial)} viewers={WebShareService.Shared.ConnectedCount}");
                        await WebShareService.Shared.StopAsync();
                    }
                    catch (Exception ex) { AppLog.Warn("CastTest", "WebShare 测试失败：" + ex.Message); }
                }
                if (Environment.GetEnvironmentVariable("HOKIT_CAST_TEST_AUDIO") == "1")
                {
                    try
                    {
                        await AudioPlaybackService.Shared.StartAsync(serial);
                        await Task.Delay(4000);
                        var svc = AudioPlaybackService.Shared;
                        AppLog.Info("CastTest", $"Audio RESULT bytes={svc.Bytes} played={svc.PlayedBytes} dropped={svc.DroppedBytes} connected={svc.IsPlaying} extRunning={ExtensionService.Shared.IsAudioRunning}");
                        await svc.StopAsync();
                    }
                    catch (Exception ex) { AppLog.Warn("CastTest", "Audio 测试失败：" + ex.Message); }
                }
                if (StartupArgs.Contains("--touch-test"))
                {
                    AppLog.Info("CastTest", "发送触摸测试：点击设备设置图标 (1110,2620)");
                    await session.TouchAsync(1110, 2620, "down");
                    await Task.Delay(70);
                    await session.TouchAsync(1110, 2620, "up");
                    var layoutProbe = await session.CaptureLayoutAsync(3000);
                    AppLog.Info("CastTest", $"layout 探针：{(layoutProbe == null ? "null" : layoutProbe.Length + " 字节")}");
                    await Task.Delay(300);
                    AppLog.Info("CastTest", "发送滑动手势测试：底部上滑回桌面");
                    await session.TouchAsync(660, 2810, "down");
                    for (int si = 1; si <= 8; si++)
                    {
                        await Task.Delay(16);
                        await session.TouchAsync(660, 2810 - si * 220, "move");
                    }
                    await session.TouchAsync(660, 1050, "up");
                }
                await Task.Delay(castWaitMs);
                AppLog.Info("CastTest", $"RESULT castWin frames={session.Frames} fps={session.Fps:0.0} size={session.Width}x{session.Height} so={session.SoName} state={session.State}");
                await session.StopAsync();
                return;
            }
            session.JpegFrame += (jpeg, w, h) =>
            {
                if (Interlocked.Increment(ref jpegFrames) == 1) { try { File.WriteAllBytes("D:\\tmp\\cast-test-jpeg.jpg", jpeg); AppLog.Info("CastTest", $"JPEG 首帧 {jpeg.Length}B {w}x{h}"); } catch { } }
            };
            int pktCount = 0;
            void HandleH264(byte[] data)
            {
                int pc = Interlocked.Increment(ref pktCount);
                if (pc <= 5) AppLog.Info("CastTest", $"H264 包#{pc} {data.Length}B 头={Convert.ToHexString(data, 0, Math.Min(16, data.Length))}");
                Interlocked.Add(ref h264Bytes, data.Length);
                if (decoder == null) return;
                try
                {
                    if (decoder.Feed(data, out var bgra) && bgra != null)
                    {
                        int df = Interlocked.Increment(ref decodedFrames);
                        lastBgra = bgra; lastW = decoder.Width; lastH = decoder.Height;
                        if (df == 1)
                        {
                            long sum = 0; int n = 0;
                            for (int i = 0; i < bgra.Length - 4; i += Math.Max(4, (bgra.Length / 4000 / 4) * 4)) { sum += bgra[i] + bgra[i + 1] + bgra[i + 2]; n += 3; }
                            AppLog.Info("CastTest", $"H264 解码首帧 {decoder.Width}x{decoder.Height} {bgra.Length}B 平均亮度={(n > 0 ? sum / (double)n : 0):0.0}");
                            if (Interlocked.Exchange(ref saved, 1) == 0) _ = SaveBgraJpegAsync(bgra, decoder.Width, decoder.Height, "D:\\tmp\\cast-test-h264.jpg");
                        }
                    }
                }
                catch (Exception ex) { AppLog.Warn("CastTest", "H264 解码异常：" + ex.Message); }
            }
            session.H264Data += HandleH264;
            var startup = session.TakeH264StartupPackets();
            AppLog.Info("CastTest", $"启动缓存 {startup.Length} 个 H.264 包");
            foreach (var pkt in startup) HandleH264(pkt);
            if (mode == "h264") await session.RequestIdrAsync();
            await Task.Delay(castWaitMs);
            var lb = lastBgra; if (lb != null) await SaveBgraJpegAsync(lb, lastW, lastH, "D:\\tmp\\cast-test-h264-latest.jpg");
            AppLog.Info("CastTest", $"RESULT mode={mode} frames={session.Frames} fps={session.Fps:0.0} size={session.Width}x{session.Height} jpegFrames={jpegFrames} h264Bytes={h264Bytes} decoded={decodedFrames} so={session.SoName} decoderErr={decoder?.LastError}");
            await session.StopAsync();
        }
        catch (Exception ex) { AppLog.Error("CastTest", "失败：" + ex); }
        finally { try { Application.Current.Exit(); } catch { } }
    }

    private static async Task SaveBgraJpegAsync(byte[] bgra, int w, int h, string path)
    {
        try
        {
            using var sb = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
            using var stream = new InMemoryRandomAccessStream();
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
            enc.SetSoftwareBitmap(sb);
            await enc.FlushAsync();
            stream.Seek(0);
            var bytes = new byte[stream.Size];
            await stream.ReadAsync(bytes.AsBuffer(), (uint)stream.Size, InputStreamOptions.None);
            await File.WriteAllBytesAsync(path, bytes);
        }
        catch (Exception ex) { AppLog.Warn("CastTest", "保存帧失败：" + ex.Message); }
    }
}

