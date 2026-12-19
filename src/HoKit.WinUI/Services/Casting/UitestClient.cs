using System.Text;
using System.Text.Json;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services.Casting;

/// <summary>每台设备的 UITest 基础设施（纯 daemon、端口转发、agent 推送、控制/布局连接）。</summary>
public sealed class UitestClient : IAsyncDisposable
{
    private readonly string _serial;
    private DeviceDetails _details;
    private readonly HdcService _hdc = HdcService.Shared;
    private UitestConnection? _control;
    private int _controlPort;
    private readonly SemaphoreSlim _controlLock = new(1, 1);
    private int _proto;
    private bool UsesUnixAgent => _details.AbiType != "x86_64" && _proto >= 2;

    public UitestClient(string serial, DeviceDetails details)
    {
        _serial = serial;
        _details = details;
        _proto = details.AbiType == "x86_64" ? 1 : Math.Max(1, details.ProtocolVersion);
    }

    public void UpdateDetails(DeviceDetails details) { _details = details; }

    public static string MapAbiDir(string abi)
    {
        var a = abi.ToLowerInvariant();
        if (a.Contains("arm64") || a.Contains("aarch64")) return "arm64-v8a";
        if (a.Contains("armeabi")) return "armeabi-v7a";
        if (a.Contains("x86_64") || a.Contains("x64")) return "x86_64";
        if (a.Contains("x86")) return "x86";
        return "arm64-v8a";
    }

    private async Task<bool> HasPureDaemonAsync()
    {
        var r = await _hdc.ShellAsync(_serial, "ps -ef | grep \"[u]itest\"", 10000);
        return r.Output.Split('\n').Any(IsPureDaemonLine);
    }

    public static bool IsPureDaemonLine(string line)
    {
        return line.Contains("uitest") && line.Contains("start-daemon") && line.Contains("singleness")
            && !line.Contains("--extension-name") && !line.Contains("scrcpy_server.so")
            && !line.Contains("grep") && !line.Contains("pgrep") && !line.Contains("sh -c");
    }

    public async Task EnsureDaemonAsync(Action<string>? progress = null)
    {
        bool isX86 = _details.AbiType == "x86_64";
        if (await HasPureDaemonAsync())
        {
            // 复用前先探测控制通道：残留/卡死的旧 daemon 能截图但不能处理触摸，会导致“画面正常但点不动”。
            // 设备连接同时存在协议 1 / 协议 2 时优先探测并复用协议 2（localabstract）。
            if (!isX86)
            {
                _proto = 2;
                if (await ProbeDaemonAsync())
                {
                    AppLog.Info("Uitest", "设备连接复用已有 UITest 守护进程：协议 v2");
                    return;
                }
                if (_details.ProtocolVersion < 2)
                {
                    _proto = 1;
                    if (await ProbeDaemonAsync())
                    {
                        AppLog.Info("Uitest", "设备连接复用已有 UITest 守护进程：协议 v1（设备不支持 v2）");
                        return;
                    }
                }
            }
            else if (await ProbeDaemonAsync())
            {
                AppLog.Info("Uitest", "设备连接复用已有 UITest 守护进程：协议 v1（x86_64）");
                return;
            }
            AppLog.Warn("Uitest", "检测到已有 UITest 守护进程无响应或协议不匹配，自动重启");
            try { await KillPureDaemonAsync(); } catch { }
            await Task.Delay(350);
        }
        var abiDir = MapAbiDir(_details.AbiType);
        // 设备连接协议优先级：非 x86_64 一律先尝试协议 v2，失败或设备不支持时再回退协议 v1。
        var candidates = isX86
            ? new List<(string File, int Proto)> { ("agent.so", 1) }
            : new List<(string File, int Proto)> { ("agent_v2.so", 2), ("agent_v1.so", 1) };
        string lastError = "未找到 UITest 组件";
        foreach (var (fileName, proto) in candidates)
        {
            var local = Path.Combine(ToolLocator.SoRoot, abiDir, fileName);
            if (!File.Exists(local)) { lastError = "未找到 UITest 组件：" + fileName; continue; }
            _proto = proto;
            try
            {
                progress?.Invoke(proto >= 2 ? "正在推送协议 v2 连接组件…" : "正在推送协议 v1 连接组件…");
                var bytes = await File.ReadAllBytesAsync(local);
                const string agentPath = "/data/local/tmp/agent.so";
                var push = await _hdc.FileSendFromBufferAsync(_serial, bytes, agentPath);
                if (!push.Success)
                {
                    await _hdc.ShellAsync(_serial, $"rm -f \"{agentPath}\"", 8000);
                    push = await _hdc.FileSendFromBufferAsync(_serial, bytes, agentPath);
                }
                if (!push.Success) { lastError = "推送 " + fileName + " 失败：" + push.Error; continue; }
                progress?.Invoke(proto >= 2 ? "正在启动协议 v2 设备连接…" : "正在启动协议 v1 设备连接…");
                var start = await _hdc.ShellAsync(_serial, "uitest start-daemon singleness", 12000);
                bool started = false;
                int[] delays = { 50, 100, 150, 200, 300, 400, 500 };
                for (int i = 0; i < delays.Length + 1 && !started; i++)
                {
                    if (i > 0) await Task.Delay(delays[i - 1]);
                    started = await HasPureDaemonAsync();
                }
                if (!started) { lastError = $"协议 v{proto} 守护进程启动超时" + (string.IsNullOrWhiteSpace(start.Combined) ? "" : "：" + start.Combined[..Math.Min(120, start.Combined.Length)]); }
                else
                {
                    // 进程出现不代表监听已就绪：协议 v2 的 localabstract 套接字通常会晚 0.5~1.5 秒创建，
                    // 先等待套接字出现，再做一次控制通道握手探测，避免误判 v2 失败而回退。
                    bool socketReady = proto < 2;
                    if (proto >= 2)
                    {
                        for (int w = 0; w < 12 && !socketReady; w++)
                        {
                            var sock = await _hdc.ShellAsync(_serial, "cat /proc/net/unix | grep uitest_socket", 5000);
                            if (!string.IsNullOrWhiteSpace(sock.Output) && sock.Output.Contains("uitest_socket")) socketReady = true;
                            else await Task.Delay(200);
                        }
                    }
                    bool probed = false;
                    if (socketReady)
                    {
                        for (int attempt = 0; attempt < 2 && !probed; attempt++)
                        {
                            if (await ProbeDaemonAsync(2000)) { probed = true; break; }
                            await Task.Delay(300);
                        }
                    }
                    if (probed)
                    {
                        AppLog.Info("Uitest", $"设备连接已建立：协议 v{proto}（{fileName}）");
                        _ = _hdc.ShellAsync(_serial, $"rm -f \"{agentPath}\"", 8000);
                        return;
                    }
                    lastError = socketReady ? $"协议 v{proto} 守护进程无响应" : $"协议 v{proto} 守护进程套接字未就绪";
                }
                AppLog.Warn("Uitest", $"协议 v{proto} 连接失败，尝试下一协议：{lastError}");
                try { await KillPureDaemonAsync(); } catch { }
                await Task.Delay(250);
            }
            catch (Exception ex)
            {
                lastError = $"协议 v{proto} 异常：{ex.Message}";
                try { await KillPureDaemonAsync(); } catch { }
                await Task.Delay(200);
            }
        }
        throw new Exception("UITest 设备连接失败：" + lastError);
    }

    private async Task<bool> ProbeDaemonAsync(int timeoutMs = 1200)
    {
        UitestConnection? conn = null; int port = 0;
        try
        {
            (conn, port) = await OpenConnectionAsync();
            var pkt = UitestProtocol.CaptureLayout(out int sid);
            var resp = await conn.RequestAsync(pkt, sid, timeoutMs);
            return !string.IsNullOrEmpty(resp);
        }
        catch { return false; }
        finally { await CloseConnectionAsync(conn, port); }
    }

    public async Task KillPureDaemonAsync()
    {
        var r = await _hdc.ShellAsync(_serial, "ps -ef | grep \"[u]itest\"", 10000);
        var pids = new List<string>();
        foreach (var line in r.Output.Split('\n'))
        {
            if (!IsPureDaemonLine(line)) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && int.TryParse(parts[1], out _)) pids.Add(parts[1]);
        }
        if (pids.Count > 0) await _hdc.ShellAsync(_serial, "kill -9 " + string.Join(" ", pids), 8000);
    }

    public async Task<(UitestConnection Conn, int Port)> OpenConnectionAsync()
    {
        int port = NetUtil.AllocatePort();
        HdcResult fwd = UsesUnixAgent
            ? await _hdc.FportLocalAbstractAsync(_serial, port, "uitest_socket")
            : await _hdc.FportForwardAsync(_serial, port, 8012);
        if (!fwd.Success) throw new Exception("端口转发失败：" + fwd.Error);
        try
        {
            var conn = new UitestConnection(port);
            return (conn, port);
        }
        catch
        {
            await _hdc.FportRemoveAsync(_serial, port, UsesUnixAgent ? "localabstract:uitest_socket" : "tcp:8012");
            throw;
        }
    }

    public async Task CloseConnectionAsync(UitestConnection? conn, int port)
    {
        try { conn?.Dispose(); } catch { }
        try
        {
            if (port > 0 || conn != null)
                await _hdc.FportRemoveAsync(_serial, port, UsesUnixAgent ? "localabstract:uitest_socket" : "tcp:8012");
        }
        catch { }
    }

    private async Task<UitestConnection?> EnsureControlAsync()
    {
        await _controlLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_control != null && _control.IsConnected) return _control;
            if (_control != null) { await CloseConnectionAsync(_control, _controlPort); _control = null; _controlPort = 0; }
            var (conn, port) = await OpenConnectionAsync();
            conn.RawJson += t =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(t) && Interlocked.Increment(ref _ctrlJsonLog) <= 12)
                        AppLog.Info("Uitest", "控制响应：" + (t.Length > 260 ? t[..260] : t));
                }
                catch { }
            };
            conn.Closed += () => { if (Interlocked.Increment(ref _ctrlClosedLog) <= 3) AppLog.Warn("Uitest", "控制连接已断开"); };
            _control = conn; _controlPort = port;
            return _control;
        }
        catch (Exception ex) { AppLog.Warn("Uitest", "控制连接失败：" + ex.Message); return null; }
        finally { _controlLock.Release(); }
    }

    private int _controlErrLog, _ctrlJsonLog, _ctrlClosedLog;
    private long _sent;
    private int _sentLog;

    private async Task SendControlAsync(byte[] packet)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var conn = await EnsureControlAsync();
            if (conn == null)
            {
                if (Interlocked.Increment(ref _controlErrLog) <= 5) AppLog.Warn("Uitest", "控制发送失败：无法建立 UITest 连接（触摸/按键不可用）");
                return;
            }
            try
            {
                long n = Interlocked.Increment(ref _sent);
                if (n <= 12)
                {
                    var txt = Encoding.UTF8.GetString(packet);
                    int a = txt.IndexOf('{'); int b = txt.LastIndexOf('}');
                    var json = a >= 0 && b > a ? txt.Substring(a, Math.Min(b - a + 1, 240)) : $"{packet.Length}B";
                    AppLog.Info("Uitest", $"发送控制 #{n}（第{attempt + 1}次尝试）：{json}");
                }
                await conn.SendAsync(packet); return;
            }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref _controlErrLog) <= 5) AppLog.Warn("Uitest", "控制发送异常：" + ex.Message);
                await _controlLock.WaitAsync();
                try { if (_control == conn) { await CloseConnectionAsync(_control, _controlPort); _control = null; _controlPort = 0; } }
                finally { _controlLock.Release(); }
            }
        }
    }

    public Task TouchAsync(int x, int y, string action) => SendControlAsync(UitestProtocol.Touch(x, y, action, out _));
    public Task GestureAsync(string api, double x, double y) => SendControlAsync(UitestProtocol.Gesture(api, x, y, out _));
    public Task KeyAsync(int keyCode) => SendControlAsync(UitestProtocol.KeyEvent(keyCode, out _));
    public Task CombineKeysAsync(int[] keys) => SendControlAsync(UitestProtocol.CombineKeys(keys, out _));
    public Task InputTextAsync(string text) => SendControlAsync(UitestProtocol.InputText(text, out _));
    public Task RotateAsync(int rotation) => SendControlAsync(UitestProtocol.Rotation(rotation, out _));

    public async Task<string?> CaptureLayoutJsonAsync(int timeoutMs = 5000)
    {
        UitestConnection? conn = null; int port = 0;
        try
        {
            (conn, port) = await OpenConnectionAsync();
            var pkt = UitestProtocol.CaptureLayout(out int sid);
            return await conn.RequestAsync(pkt, sid, timeoutMs);
        }
        catch (Exception ex) { AppLog.Warn("Uitest", "captureLayout 失败：" + ex.Message); return null; }
        finally { await CloseConnectionAsync(conn, port); }
    }

    public async ValueTask DisposeAsync()
    {
        await _controlLock.WaitAsync();
        try
        {
            if (_control != null) { await CloseConnectionAsync(_control, _controlPort); _control = null; _controlPort = 0; }
        }
        finally { _controlLock.Release(); }
    }
}

public sealed class JpegCastSession : IAsyncDisposable
{
    private readonly UitestClient _client;
    private UitestConnection? _shot;
    private int _shotPort;
    private readonly CancellationTokenSource _cts = new();
    public event Action<byte[], int, int>? Frame;
    public event Action<string>? StateChanged;
    public event Action? Disconnected;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public long Frames { get; private set; }
    private DateTime _fpsStart = DateTime.UtcNow; private long _fpsFrames;
    private readonly TaskCompletionSource<bool> _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public double Fps { get; private set; }

    public JpegCastSession(UitestClient client) { _client = client; }

    public async Task StartAsync(double scale, Action<string>? progress = null)
    {
        progress?.Invoke("正在准备 JPEG 投屏组件…");
        await _client.EnsureDaemonAsync(progress);
        var (conn, port) = await _client.OpenConnectionAsync();
        _shot = conn; _shotPort = port;
        conn.JpegFrame += OnFrame;
        conn.Closed += () => { if (!_cts.IsCancellationRequested) Disconnected?.Invoke(); };
        // 清理旧状态
        await conn.SendAsync(UitestProtocol.StopCapture(out int stopSid));
        await Task.Delay(200);
        if (!conn.IsConnected)
        {
            await _client.CloseConnectionAsync(conn, port);
            (conn, port) = await _client.OpenConnectionAsync();
            _shot = conn; _shotPort = port;
            conn.JpegFrame += OnFrame;
            conn.Closed += () => { if (!_cts.IsCancellationRequested) Disconnected?.Invoke(); };
        }
        StateChanged?.Invoke("正在启动屏幕捕获…");
        // UITest 的 startCaptureScreen 不接受 scale=1.0（请求会返回错误且没有任何帧），原版默认使用 0.99
        var jpegScale = scale >= 0.995 ? 0.99 : Math.Clamp(scale, 0.1, 0.99);
        AppLog.Info("JpegCastSession", $"startCaptureScreen 请求 scale={jpegScale:0.###}");
        await conn.SendAsync(UitestProtocol.StartCapture(jpegScale, out int sid));
        if (!conn.IsConnected) throw new Exception("发送启动命令失败（连接已断开）");
        _fpsStart = DateTime.UtcNow; _fpsFrames = 0;
        _ = Task.Run(ReportFpsLoop);
        var done = await Task.WhenAny(_firstFrame.Task, Task.Delay(2200));
        if (Frames == 0)
            throw new Exception("屏幕捕获已启动但未收到画面，请确认设备已解锁亮屏后重试");
        AppLog.Info("JpegCastSession", $"已收到首帧，{Width}×{Height}");
    }

    private void OnFrame(byte[] jpeg)
    {
        var first = Interlocked.Increment(ref _jpegFramesTotal) == 1;
        Frames++; _fpsFrames++;
        var (w, h) = JpegUtil.GetSize(jpeg);
        if (w > 0 && h > 0) { Width = w; Height = h; }
        if (first) { _firstFrame.TrySetResult(true); AppLog.Info("JpegCastSession", $"首帧 JPEG {jpeg.Length} 字节，{Width}×{Height}"); }
        Frame?.Invoke(jpeg, Width, Height);
    }
    private long _jpegFramesTotal;

    private async Task ReportFpsLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(1000, _cts.Token);
                var now = DateTime.UtcNow;
                var elapsed = (now - _fpsStart).TotalSeconds;
                if (elapsed > 0) Fps = _fpsFrames / elapsed;
                _fpsFrames = 0; _fpsStart = now;
            }
        }
        catch { }
    }

    public async Task StopAsync()
    {
        _cts.Cancel();
        try { if (_shot != null && _shot.IsConnected) await _shot.SendAsync(UitestProtocol.StopCapture(out _)); } catch { }
        await _client.CloseConnectionAsync(_shot, _shotPort);
        _shot = null; _shotPort = 0;
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}