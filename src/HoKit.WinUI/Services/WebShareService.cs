using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

public sealed class PendingViewer
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RemoteAddress { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string Preview => $"{RemoteAddress} · {UserAgent} · {CreatedAt:HH:mm:ss}";
}

public sealed class WebViewer
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RemoteAddress { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public string DeviceSerial { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public DateTime ConnectedAt { get; set; } = DateTime.Now;
    internal TcpClient Tcp { get; set; } = null!;
    internal NetworkStream Stream { get; set; } = null!;
    internal readonly SemaphoreSlim WriteLock = new(1, 1);
    internal Channel<byte[]> Frames { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(3) { FullMode = BoundedChannelFullMode.DropOldest });
    public long FramesSent;
}

/// <summary>网页投屏分享：内置 HTTP + WebSocket 服务器，浏览器实时观看与触控。</summary>
public sealed class WebShareService
{
    public static WebShareService Shared { get; } = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<string, WebViewer> _viewers = new();
    private readonly ConcurrentDictionary<string, PendingViewer> _pending = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _approvalWait = new();
    private readonly ConcurrentDictionary<string, byte[]> _latestJpeg = new();
    private readonly ConcurrentDictionary<string, CastSession> _sharedSessions = new();
    private readonly List<(CastSession Session, Action<byte[], int, int> Handler)> _frameSubs = new();
    private readonly object _subLock = new();
    public bool IsRunning { get; private set; }
    public int Port { get; private set; }
    public string ShareToken { get; private set; } = "";
    public string GroupName { get; private set; } = "";
    public string BaseUrl => $"http://{NetUtil.PrimaryLocalIp()}:{Port}";
    public string ShareUrl => $"{BaseUrl}/?t={ShareToken}";
    public bool RequireApproval { get; private set; }
    public int MaxViewers { get; private set; } = 32;
    public event Action? ViewersChanged;
    public event Action? PendingChanged;
    public IReadOnlyCollection<WebViewer> Viewers => _viewers.Values.ToList();
    public IReadOnlyCollection<PendingViewer> Pending => _pending.Values.ToList();
    public int ConnectedCount => _viewers.Count;

    public async Task<string> StartAsync(IEnumerable<CastSession> sessions, string groupName, bool requireApproval, int maxViewers)
    {
        await StopAsync();
        var list = sessions.ToList();
        if (list.Count == 0) throw new Exception("没有可分享的投屏会话");
        GroupName = string.IsNullOrWhiteSpace(groupName) ? "默认分组" : groupName;
        RequireApproval = requireApproval;
        MaxViewers = Math.Clamp(maxViewers, 1, CapabilityService.Current.MaxSessions);
        ShareToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();
        int port = SettingsService.Current.Settings.WebCasting.Port;
        if (port <= 0) port = NetUtil.AllocatePort();
        try { _listener = new TcpListener(IPAddress.Any, port); _listener.Start(); }
        catch { port = NetUtil.AllocatePort(); _listener = new TcpListener(IPAddress.Any, port); _listener.Start(); }
        Port = port;
        _cts = new CancellationTokenSource();
        IsRunning = true;
        _sharedSessions.Clear();
        foreach (var s in list) _sharedSessions[s.Serial] = s;
        lock (_subLock)
        {
            foreach (var s in list)
            {
                // H.264 会话不产生 JpegFrame，由 CastWindow 把解码帧缩放编码成 JPEG 后调用 SubmitJpegFrame。
                if (s.IsH264) continue;
                Action<byte[], int, int> handler = (jpeg, w, h) => SubmitJpegFrame(s.Serial, jpeg);
                _frameSubs.Add((s, handler));
                s.JpegFrame += handler;
            }
        }
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        AppLog.Info("WebShare", $"网页投屏已启动：{BaseUrl}，分组 {GroupName}，{list.Count} 台设备");
        return ShareUrl;
    }

    public bool IsSharing(string serial) => IsRunning && _sharedSessions.ContainsKey(serial);
    public int LatestFrameBytes(string serial) => _latestJpeg.TryGetValue(serial, out var b) ? b.Length : 0;

    public void SubmitJpegFrame(string serial, byte[] jpeg)
    {
        if (!IsRunning || !_sharedSessions.ContainsKey(serial)) return;
        _latestJpeg[serial] = jpeg;
        foreach (var v in _viewers.Values.Where(x => x.DeviceSerial == serial)) v.Frames.Writer.TryWrite(jpeg);
    }

    public void Approve(string pendingId)
    {
        if (_pending.TryRemove(pendingId, out var p))
        {
            if (_approvalWait.TryRemove(pendingId, out var tcs)) tcs.TrySetResult(true);
            PendingChanged?.Invoke();
        }
    }
    public void Deny(string pendingId)
    {
        if (_pending.TryRemove(pendingId, out var p))
        {
            if (_approvalWait.TryRemove(pendingId, out var tcs)) tcs.TrySetResult(false);
            PendingChanged?.Invoke();
        }
    }
    public void Kick(string viewerId)
    {
        if (_viewers.TryRemove(viewerId, out var v)) { try { v.Tcp.Close(); } catch { } ViewersChanged?.Invoke(); }
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        foreach (var kv in _approvalWait) kv.Value.TrySetResult(false);
        _approvalWait.Clear(); _pending.Clear();
        foreach (var v in _viewers.Values) { try { v.Tcp.Close(); } catch { } }
        _viewers.Clear(); _latestJpeg.Clear(); _sharedSessions.Clear();
        lock (_subLock)
        {
            foreach (var (s, h) in _frameSubs) { try { s.JpegFrame -= h; } catch { } }
            _frameSubs.Clear();
        }
        ViewersChanged?.Invoke(); PendingChanged?.Invoke();
        await Task.Delay(50);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct));
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { AppLog.Warn("WebShare", "Accept 失败：" + ex.Message); await Task.Delay(100); }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        try
        {
            var headerBuf = new List<byte>(4096);
            var one = new byte[1];
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(10000);
            while (headerBuf.Count < 65536)
            {
                int n = await stream.ReadAsync(one.AsMemory(0, 1), timeoutCts.Token).ConfigureAwait(false);
                if (n <= 0) { client.Close(); return; }
                headerBuf.Add(one[0]);
                int c = headerBuf.Count;
                if (c >= 4 && headerBuf[c - 4] == '\r' && headerBuf[c - 3] == '\n' && headerBuf[c - 2] == '\r' && headerBuf[c - 1] == '\n') break;
            }
            var headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            var lines = headerText.Split("\r\n");
            var reqLine = lines[0].Split(' ');
            if (reqLine.Length < 2) { client.Close(); return; }
            var method = reqLine[0]; var target = reqLine[1];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines.Skip(1))
            {
                int idx = l.IndexOf(':'); if (idx > 0) headers[l[..idx].Trim()] = l[(idx + 1)..].Trim();
            }
            var uri = new Uri("http://localhost" + target);
            var path = uri.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            string token = query["t"] ?? headers.GetValueOrDefault("X-Share-Token") ?? "";
            if (path == "/api/ws" && headers.TryGetValue("Upgrade", out var up) && up.Equals("websocket", StringComparison.OrdinalIgnoreCase))
            {
                await HandleWebSocketAsync(client, stream, remote, headers, query, token, ct);
                return;
            }
            if (path == "/" || path == "/index.html")
            {
                await SendHttpAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(WebShareHtml.Page));
            }
            else if (path == "/api/info")
            {
                var info = BuildInfo(token, remote);
                await SendHttpAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(info)));
            }
            else if (path == "/api/frame")
            {
                if (!IsAuthorized(token, query["id"] ?? "")) { await SendHttpAsync(stream, 403, "application/json", Encoding.UTF8.GetBytes("{\"error\":\"forbidden\"}")); }
                else if (_latestJpeg.TryGetValue(query["id"] ?? "", out var jpeg)) await SendHttpAsync(stream, 200, "image/jpeg", jpeg);
                else await SendHttpAsync(stream, 404, "application/json", Encoding.UTF8.GetBytes("{\"error\":\"no frame\"}"));
            }
            else await SendHttpAsync(stream, 404, "text/plain", Encoding.UTF8.GetBytes("Not Found"));
        }
        catch { }
        finally { try { client.Close(); } catch { } }
    }

    private bool IsAuthorized(string token, string id) => IsRunning && token == ShareToken && _sharedSessions.ContainsKey(id);

    private async Task<bool> WaitApprovalAsync(string remote, string ua, CancellationToken ct)
    {
        if (!RequireApproval) return true;
        // 同 IP 已批准过直接放行
        if (!_pending.Values.Any(p => p.RemoteAddress == remote)) { }
        var p = new PendingViewer { RemoteAddress = remote, UserAgent = ua.Length > 80 ? ua[..80] : ua };
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[p.Id] = p; _approvalWait[p.Id] = tcs;
        PendingChanged?.Invoke();
        int timeoutSec = Math.Clamp(SettingsService.Current.Settings.WebCasting.ApprovalTimeoutSec, 10, 300);
        using var reg = ct.Register(() => tcs.TrySetResult(false));
        using var timer = new Timer(state => { if (_pending.TryRemove(p.Id, out PendingViewer? _pv)) { tcs.TrySetResult(false); PendingChanged?.Invoke(); } }, null, timeoutSec * 1000, Timeout.Infinite);
        try { return await tcs.Task.ConfigureAwait(false); }
        finally { _pending.TryRemove(p.Id, out PendingViewer? _pv2); _approvalWait.TryRemove(p.Id, out TaskCompletionSource<bool>? _tw); PendingChanged?.Invoke(); }
    }

    private async Task HandleWebSocketAsync(TcpClient client, NetworkStream stream, string remote, Dictionary<string, string> headers, System.Collections.Specialized.NameValueCollection query, string token, CancellationToken ct)
    {
        string deviceId = query["id"] ?? "";
        if (!IsAuthorized(token, deviceId) || !_viewers.IsEmpty && _viewers.Count >= MaxViewers)
        {
            await SendHttpAsync(stream, 403, "text/plain", Encoding.UTF8.GetBytes("Forbidden"));
            client.Close(); return;
        }
        if (!headers.TryGetValue("Sec-WebSocket-Key", out var key)) { client.Close(); return; }
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var hs = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
        var hsBytes = Encoding.ASCII.GetBytes(hs);
        await stream.WriteAsync(hsBytes, ct).ConfigureAwait(false);
        if (!_sharedSessions.TryGetValue(deviceId, out var session)) { client.Close(); return; }
        // 审批在 WS 升级之后做：页面可以先建立连接等待审批结果，避免浏览器报错
        var allowed = await WaitApprovalAsync(remote, headers.GetValueOrDefault("User-Agent", "unknown"), ct).ConfigureAwait(false);
        if (!allowed)
        {
            await SendWsTextAsync(stream, "{\"type\":\"denied\"}", ct);
            client.Close(); return;
        }
        var viewer = new WebViewer
        {
            RemoteAddress = remote, DeviceSerial = deviceId, DeviceName = session.DeviceName,
            UserAgent = headers.GetValueOrDefault("User-Agent", "unknown"), Tcp = client, Stream = stream
        };
        _viewers[viewer.Id] = viewer;
        ViewersChanged?.Invoke();
        await SendWsTextAsync(stream, JsonSerializer.Serialize(new { type = "ready", id = viewer.Id, device = session.DeviceName, width = session.Width, height = session.Height }), ct);
        try
        {
            var sendTask = Task.Run(() => ViewerSendLoopAsync(viewer, ct));
            // 首帧
            if (_latestJpeg.TryGetValue(deviceId, out var latest)) viewer.Frames.Writer.TryWrite(latest);
            await ViewerReceiveLoopAsync(viewer, session, ct);
        }
        catch { }
        finally
        {
            _viewers.TryRemove(viewer.Id, out _);
            try { client.Close(); } catch { }
            ViewersChanged?.Invoke();
        }
    }

    private async Task ViewerSendLoopAsync(WebViewer viewer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && viewer.Tcp.Connected)
            {
                var frame = await viewer.Frames.Reader.ReadAsync(ct).ConfigureAwait(false);
                await SendWsBinaryAsync(viewer.Stream, frame, ct).ConfigureAwait(false);
                Interlocked.Increment(ref viewer.FramesSent);
            }
        }
        catch { }
    }

    private async Task ViewerReceiveLoopAsync(WebViewer viewer, CastSession session, CancellationToken ct)
    {
        var stream = viewer.Stream;
        var head = new byte[2];
        while (!ct.IsCancellationRequested && viewer.Tcp.Connected)
        {
            if (!await ReadExactAsync(stream, head, 2, ct)) break;
            int opcode = head[0] & 0x0F;
            bool masked = (head[1] & 0x80) != 0;
            long len = head[1] & 0x7F;
            if (len == 126) { var b = new byte[2]; if (!await ReadExactAsync(stream, b, 2, ct)) break; len = BinaryPrimitives.ReadUInt16BigEndian(b); }
            else if (len == 127) { var b = new byte[8]; if (!await ReadExactAsync(stream, b, 8, ct)) break; len = (long)BinaryPrimitives.ReadUInt64BigEndian(b); }
            if (len > 1024 * 1024) break;
            byte[] mask = Array.Empty<byte>();
            if (masked) { mask = new byte[4]; if (!await ReadExactAsync(stream, mask, 4, ct)) break; }
            var payload = new byte[len];
            if (len > 0 && !await ReadExactAsync(stream, payload, (int)len, ct)) break;
            if (masked) for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];
            if (opcode == 0x8) break;
            if (opcode == 0x9) { await SendWsControlAsync(stream, 0xA, payload, ct); continue; }
            if (opcode != 0x1) continue;
            try { await HandleViewerMessageAsync(JsonDocument.Parse(Encoding.UTF8.GetString(payload)).RootElement, session); } catch { }
        }
    }

    public static double Norm(int value) => Math.Clamp(value, 0, 100000) / 100000.0;

    private async Task HandleViewerMessageAsync(JsonElement msg, CastSession session)
    {
        if (!msg.TryGetProperty("type", out var tp)) return;
        switch (tp.GetString())
        {
            case "touch":
                string action = msg.TryGetProperty("action", out var a) ? a.GetString() ?? "tap" : "tap";
                double nx = msg.TryGetProperty("x", out var x) ? x.GetDouble() : 0;
                double ny = msg.TryGetProperty("y", out var y) ? y.GetDouble() : 0;
                int sw = session.Width > 0 ? session.Width : session.Details.ScreenWidth > 0 ? session.Details.ScreenWidth : 1080;
                int sh = session.Height > 0 ? session.Height : session.Details.ScreenHeight > 0 ? session.Details.ScreenHeight : 2340;
                int px = (int)Math.Round(Math.Clamp(nx, 0, 1) * sw), py = (int)Math.Round(Math.Clamp(ny, 0, 1) * sh);
                if (action == "down" || action == "move" || action == "up") await session.TouchAsync(px, py, action);
                break;
            case "swipe":
                {
                    double x1 = msg.GetProperty("x1").GetDouble(), y1 = msg.GetProperty("y1").GetDouble(), x2 = msg.GetProperty("x2").GetDouble(), y2 = msg.GetProperty("y2").GetDouble();
                    int sw2 = session.Width > 0 ? session.Width : 1080, sh2 = session.Height > 0 ? session.Height : 2340;
                    int steps = 8;
                    for (int i = 0; i <= steps; i++)
                    {
                        double t = i / (double)steps;
                        await session.TouchAsync((int)((x1 + (x2 - x1) * t) * sw2), (int)((y1 + (y2 - y1) * t) * sh2), i == 0 ? "down" : i == steps ? "up" : "move");
                        await Task.Delay(12);
                    }
                }
                break;
            case "key":
                {
                    string k = msg.TryGetProperty("key", out var kk) ? kk.GetString() ?? "" : "";
                    int code = k switch { "back" => 2, "home" => 1, "power" => 18, "volup" => 16, "voldown" => 17, "mute" => 22, "recent" => 0, _ => -1 };
                    if (k == "recent") await session.CombineKeysAsync(new[] { 2076, 2049 });
                    else if (code >= 0) await session.KeyAsync(code);
                }
                break;
            case "text":
                {
                    var text = msg.TryGetProperty("text", out var tt) ? tt.GetString() ?? "" : "";
                    if (text != "") await session.InputTextAsync(text);
                }
                break;
            case "rotate":
                {
                    bool landscape = msg.TryGetProperty("landscape", out var l) && l.GetBoolean();
                    await session.RotateAsync(landscape ? 1 : 0);
                }
                break;
        }
    }

    private object BuildInfo(string token, string remote)
    {
        bool ok = IsRunning && token == ShareToken;
        var devices = ok ? _sharedSessions.Values.Select(s => new { id = s.Serial, name = s.DeviceName, width = s.Width > 0 ? s.Width : s.Details.ScreenWidth, height = s.Height > 0 ? s.Height : s.Details.ScreenHeight, mode = s.Options.Mode }).ToList() : new();
        return new { ok, group = GroupName, needApproval = RequireApproval, devices, max = MaxViewers };
    }

    private static async Task SendHttpAsync(NetworkStream stream, int code, string contentType, byte[] body)
    {
        string reason = code switch { 200 => "OK", 403 => "Forbidden", 404 => "Not Found", _ => "Error" };
        var head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static Task SendWsTextAsync(NetworkStream s, string text, CancellationToken ct) => SendWsFrameAsync(s, 0x1, Encoding.UTF8.GetBytes(text), ct);
    private static Task SendWsBinaryAsync(NetworkStream s, byte[] data, CancellationToken ct) => SendWsFrameAsync(s, 0x2, data, ct);
    private static Task SendWsControlAsync(NetworkStream s, int opcode, byte[] data, CancellationToken ct) => SendWsFrameAsync(s, opcode, data, ct);

    private static async Task SendWsFrameAsync(NetworkStream s, int opcode, byte[] payload, CancellationToken ct)
    {
        byte[] header;
        if (payload.Length < 126) header = new byte[] { (byte)(0x80 | opcode), (byte)payload.Length };
        else if (payload.Length <= 65535) { header = new byte[4]; header[0] = (byte)(0x80 | opcode); header[1] = 126; BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), (ushort)payload.Length); }
        else { header = new byte[10]; header[0] = (byte)(0x80 | opcode); header[1] = 127; BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(2), (ulong)payload.Length); }
        await s.WriteAsync(header, ct);
        if (payload.Length > 0) await s.WriteAsync(payload, ct);
    }

    private static async Task<bool> ReadExactAsync(NetworkStream s, byte[] buf, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(got, count - got), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }
}