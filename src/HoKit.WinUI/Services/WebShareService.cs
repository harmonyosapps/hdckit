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
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string RemoteAddress { get; init; } = "";
    public string UserAgent { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public DateTime CreatedAt { get; init; } = DateTime.Now;
    public string Preview => $"{RemoteAddress} · {DeviceName} · {CreatedAt:HH:mm:ss}";
    internal TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class WebViewer
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string RemoteAddress { get; init; } = "";
    public string UserAgent { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public DateTime ConnectedAt { get; init; } = DateTime.Now;
    public long FramesSent;
    internal NetworkStream Stream { get; init; } = null!;
    internal TcpClient Client { get; init; } = null!;
    internal SemaphoreSlim WriteLock { get; } = new(1, 1);
    internal Channel<byte[]> Frames { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(3)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    internal CancellationTokenSource? Cts;
    internal readonly object ActiveLock = new();
    internal List<string> ActiveSerials = new();
}

/// <summary>局域网网页分享投屏：HTTP 页面 + 帧数据 + WebSocket 控制，支持单设备 / 同屏设备组、审批、只读权限与有效期。</summary>
public sealed class WebShareService
{
    public static WebShareService Shared { get; } = new();

    private readonly object _sync = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _expiryTask;
    private volatile bool _running;
    private int _port;
    private readonly ConcurrentDictionary<string, CastSession> _sharedSessions = new();
    private readonly ConcurrentDictionary<string, byte[]> _latestJpeg = new();
    private readonly Dictionary<string, Action<byte[], int, int>> _frameSubs = new();
    private readonly ConcurrentDictionary<string, WebViewer> _viewers = new();
    private readonly ConcurrentDictionary<string, PendingViewer> _pending = new();

    public bool IsRunning => _running;
    public bool IsGroupShare { get; private set; }
    public bool AllowControl { get; private set; } = true;
    public bool ManageActiveSlots { get; private set; } = true;
    public bool RequireApproval { get; private set; }
    public int ApprovalTimeoutSec { get; private set; } = 60;
    public int MaxViewers { get; private set; } = 32;
    public string ShareToken { get; private set; } = "";
    public string GroupName { get; private set; } = "";
    public DateTime StartedAt { get; private set; }
    public DateTime? ExpiresAt { get; private set; }
    public int Port => _port;
    public string BaseUrl => $"http://{NetUtil.PrimaryLocalIp()}:{Port}";
    public string ShareUrl => $"{BaseUrl}/?t={ShareToken}";
    public IReadOnlyList<string> LocalAddresses => NetUtil.GetLocalIPv4Addresses();
    public IReadOnlyList<string> ShareUrls => LocalAddresses.Select(ip => $"http://{ip}:{Port}/?t={ShareToken}").ToList();
    public IReadOnlyList<CastSession> SharedSessions => _sharedSessions.Values.ToList();
    public IReadOnlyList<PendingViewer> Pending => _pending.Values.OrderBy(p => p.CreatedAt).ToList();
    public IReadOnlyList<WebViewer> Viewers => _viewers.Values.OrderBy(v => v.ConnectedAt).ToList();
    public int ConnectedCount => _viewers.Count;

    public event Action? ViewersChanged;
    public event Action? PendingChanged;
    public event Action<PendingViewer>? ApprovalRequested;
    public event Action? StateChanged;

    public int LatestFrameBytes(string serial) => _latestJpeg.TryGetValue(serial, out var b) ? b.Length : 0;
    public bool IsSharing(string serial) => IsRunning && _sharedSessions.ContainsKey(serial);

    public async Task<string> StartAsync(IEnumerable<CastSession> sessions, string groupName = "默认分组", bool requireApproval = false, int maxViewers = 0, bool allowControl = true, double expiresInHours = 8, bool manageActiveSlots = true)
    {
        var list = sessions.Where(s => s != null && !string.IsNullOrWhiteSpace(s.Serial)).GroupBy(s => s.Serial).Select(g => g.First()).ToList();
        if (list.Count == 0) throw new InvalidOperationException("没有可分享的投屏会话");
        await StopAsync();

        var caps = CapabilityService.Current;
        var pref = SettingsService.Current.Settings.WebCasting;
        if (maxViewers <= 0) maxViewers = pref.MaxViewers;
        maxViewers = Math.Clamp(maxViewers, 1, Math.Max(1, caps.MaxSessions));
        if (string.IsNullOrWhiteSpace(groupName)) groupName = "默认分组";
        if (groupName.Length > 40) groupName = groupName[..40];

        var (listener, port) = BindListener(pref.Port);
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _listener = listener;
            _cts = cts;
            _port = port;
            _running = true;
        }
        ShareToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        GroupName = groupName.Trim();
        RequireApproval = requireApproval;
        MaxViewers = maxViewers;
        AllowControl = allowControl;
        IsGroupShare = list.Count > 1;
        ManageActiveSlots = IsGroupShare && manageActiveSlots;
        ApprovalTimeoutSec = Math.Clamp(pref.ApprovalTimeoutSec <= 0 ? 60 : pref.ApprovalTimeoutSec, 5, 600);
        StartedAt = DateTime.Now;
        ExpiresAt = expiresInHours > 0 ? StartedAt.AddHours(expiresInHours) : null;
        _sharedSessions.Clear(); _latestJpeg.Clear(); _frameSubs.Clear();
        foreach (var s in list)
        {
            _sharedSessions[s.Serial] = s;
            if (!s.IsH264)
            {
                Action<byte[], int, int> handler = (jpeg, w, h) => SubmitJpegFrame(s.Serial, jpeg);
                _frameSubs[s.Serial] = handler;
                s.JpegFrame += handler;
            }
        }
        _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
        if (ExpiresAt.HasValue)
        {
            _expiryTask = Task.Run(async () =>
            {
                try
                {
                    var remain = ExpiresAt.Value - DateTime.Now;
                    if (remain > TimeSpan.Zero) await Task.Delay(remain, cts.Token);
                    if (_running && ExpiresAt.HasValue && DateTime.Now >= ExpiresAt.Value)
                    {
                        AppLog.Info("WebShare", "分享链接已到期，自动停止网页投屏");
                        await StopAsync();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { AppLog.Warn("WebShare", "有效期计时异常：" + ex.Message); }
            });
        }

        var mode = IsGroupShare ? "设备组同屏" : "单设备";
        var perm = AllowControl ? "完整控制" : "仅查看";
        var exp = ExpiresAt.HasValue ? $"{(int)Math.Round(expiresInHours * 60)} 分钟后过期" : "不过期";
        AppLog.Info("WebShare", $"网页投屏已启动：{ShareUrl}（监听 0.0.0.0:{Port}，{mode}，分组 {GroupName}，{list.Count} 台设备，权限={perm}，审批={RequireApproval}/{ApprovalTimeoutSec}s，{exp}）");
        if (LocalAddresses.Count > 1) AppLog.Info("WebShare", "全部可用访问地址：" + string.Join(" ； ", ShareUrls));
        StateChanged?.Invoke();
        return ShareUrl;
    }

    private static (TcpListener listener, int port) BindListener(int preferredPort)
    {
        if (preferredPort > 0)
        {
            for (int p = preferredPort; p <= Math.Min(65535, preferredPort + 10); p++)
            {
                try
                {
                    var l = new TcpListener(IPAddress.Any, p);
                    l.Start();
                    return (l, p);
                }
                catch (SocketException) { }
            }
        }
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                var l = new TcpListener(IPAddress.Any, 0);
                l.Start();
                return (l, ((IPEndPoint)l.LocalEndpoint).Port);
            }
            catch (SocketException) { }
        }
        throw new InvalidOperationException("无法分配网页分享监听端口");
    }

    public async Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (!_running && _listener == null && _cts == null) return;
            _running = false;
            listener = _listener; _listener = null;
            cts = _cts; _cts = null;
            _expiryTask = null;
        }
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        foreach (var pair in _frameSubs)
        {
            if (_sharedSessions.TryGetValue(pair.Key, out var s)) { try { s.JpegFrame -= pair.Value; } catch { } }
        }
        _frameSubs.Clear();
        _sharedSessions.Clear();
        _latestJpeg.Clear();
        foreach (var p in _pending.Values)
        {
            try { p.Decision.TrySetResult(false); } catch { }
        }
        _pending.Clear();
        foreach (var v in _viewers.Values)
        {
            try { v.Cts?.Cancel(); } catch { }
            try { v.Client?.Close(); } catch { }
            try { v.Cts?.Dispose(); } catch { }
        }
        _viewers.Clear();
        try { cts?.Dispose(); } catch { }
        if (listener != null)
        {
            AppLog.Info("WebShare", "网页投屏已停止");
            ViewersChanged?.Invoke();
            PendingChanged?.Invoke();
            StateChanged?.Invoke();
        }
        await Task.CompletedTask;
    }

    public bool Approve(string id)
    {
        if (!_pending.TryRemove(id, out var p)) return false;
        var ok = p.Decision.TrySetResult(true);
        PendingChanged?.Invoke();
        return ok;
    }

    public bool Deny(string id)
    {
        if (!_pending.TryRemove(id, out var p)) return false;
        var ok = p.Decision.TrySetResult(false);
        PendingChanged?.Invoke();
        return ok;
    }

    public bool Kick(string viewerId)
    {
        if (!_viewers.TryRemove(viewerId, out var v)) return false;
        try { v.Cts?.Cancel(); } catch { }
        try { v.Client?.Close(); } catch { }
        ViewersChanged?.Invoke();
        return true;
    }

    public void SubmitJpegFrame(string serial, byte[] jpeg)
    {
        if (!_running || jpeg == null || jpeg.Length == 0) return;
        if (!_sharedSessions.ContainsKey(serial)) return;
        _latestJpeg[serial] = jpeg;
        foreach (var v in _viewers.Values)
        {
            int index;
            lock (v.ActiveLock) index = v.ActiveSerials.IndexOf(serial);
            if (index < 0) continue;
            byte[] payload;
            if (IsGroupShare)
            {
                payload = new byte[jpeg.Length + 1];
                payload[0] = (byte)Math.Clamp(index, 0, 2);
                Buffer.BlockCopy(jpeg, 0, payload, 1, jpeg.Length);
            }
            else payload = jpeg;
            v.Frames.Writer.TryWrite(payload);
        }
    }

    private void SendLatestForViewer(WebViewer viewer)
    {
        List<string> active;
        lock (viewer.ActiveLock) active = viewer.ActiveSerials.ToList();
        for (int i = 0; i < active.Count; i++)
        {
            if (!_latestJpeg.TryGetValue(active[i], out var jpeg) || jpeg.Length == 0) continue;
            if (IsGroupShare)
            {
                var payload = new byte[jpeg.Length + 1];
                payload[0] = (byte)Math.Clamp(i, 0, 2);
                Buffer.BlockCopy(jpeg, 0, payload, 1, jpeg.Length);
                viewer.Frames.Writer.TryWrite(payload);
            }
            else viewer.Frames.Writer.TryWrite(jpeg);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                AppLog.Warn("WebShare", "接受连接失败：" + ex.Message);
                await Task.Delay(120, ct).ContinueWith(_ => { });
                continue;
            }
            try { client.NoDelay = true; } catch { }
            _ = Task.Run(() => HandleClientAsync(client, ct));
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using (client)
        {
            var stream = client.GetStream();
            string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
            string header;
            try { header = await ReadHeadersAsync(stream, serverCt); }
            catch { return; }
            if (string.IsNullOrEmpty(header)) return;
            var lines = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;
            var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return;
            string method = parts[0].ToUpperInvariant();
            string target = parts[1];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
            string path, queryString;
            try
            {
                Uri uri = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? new Uri(target) : new Uri("http://localhost" + target);
                path = uri.AbsolutePath; queryString = uri.Query;
            }
            catch
            {
                await SendHttpAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Bad Request"), false, serverCt);
                return;
            }
            var query = ParseQuery(queryString);
            string token = GetQuery(query, "t"); if (string.IsNullOrEmpty(token)) token = GetQuery(query, "token");

            bool isWs = headers.TryGetValue("Upgrade", out var upgrade) && upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase)
                        && (path == "/api/ws" || path == "/ws");
            if (isWs)
            {
                await HandleWebSocketAsync(client, stream, remote, headers, query, token, serverCt);
                return;
            }
            bool headOnly = method == "HEAD";
            if (method != "GET" && !headOnly)
            {
                await SendHttpAsync(stream, 405, "Method Not Allowed", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Method Not Allowed"), false, serverCt);
                return;
            }
            if (path == "/" || path == "/index.html")
            {
                await SendHttpAsync(stream, 200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(WebShareHtml.Page), headOnly, serverCt);
                return;
            }
            if (path == "/favicon.ico")
            {
                await SendHttpAsync(stream, 204, "No Content", "image/x-icon", Array.Empty<byte>(), true, serverCt);
                return;
            }
            if (path == "/api/health")
            {
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = true, running = IsRunning, port = Port }));
                await SendHttpAsync(stream, 200, "OK", "application/json; charset=utf-8", bytes, headOnly, serverCt);
                return;
            }
            if (path == "/api/info")
            {
                var bytes = Encoding.UTF8.GetBytes(BuildInfoJson(token));
                await SendHttpAsync(stream, 200, "OK", "application/json; charset=utf-8", bytes, headOnly, serverCt);
                return;
            }
            if (path == "/api/frame")
            {
                if (!IsTokenValid(token))
                {
                    await SendHttpAsync(stream, 403, "Forbidden", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"invalid_token\"}"), false, serverCt);
                    return;
                }
                string id = GetQuery(query, "id");
                if (string.IsNullOrEmpty(id) || !_sharedSessions.ContainsKey(id))
                {
                    await SendHttpAsync(stream, 404, "Not Found", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"device_not_found\"}"), false, serverCt);
                    return;
                }
                if (_latestJpeg.TryGetValue(id, out var jpeg) && jpeg.Length > 0)
                    await SendHttpAsync(stream, 200, "OK", "image/jpeg", jpeg, headOnly, serverCt);
                else
                    await SendHttpAsync(stream, 204, "No Content", "image/jpeg", Array.Empty<byte>(), true, serverCt);
                return;
            }
            await SendHttpAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), headOnly, serverCt);
        }
    }

    private async Task HandleWebSocketAsync(TcpClient client, NetworkStream stream, string remote, Dictionary<string, string> headers, Dictionary<string, string> query, string token, CancellationToken serverCt)
    {
        if (!headers.TryGetValue("Sec-WebSocket-Key", out var key) || string.IsNullOrWhiteSpace(key))
        {
            await SendHttpAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Missing Sec-WebSocket-Key"), false, serverCt);
            return;
        }
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        string handshake = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        var ct = connCts.Token;
        try { await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct); await stream.FlushAsync(ct); }
        catch { return; }

        try
        {
            if (!IsTokenValid(token))
            {
                await SendWsJsonAsync(stream, new { type = "error", code = "invalid_token", message = "分享链接无效或已过期" }, ct, null);
                await SendWsCloseAsync(stream, 4001, "invalid token", ct, null);
                return;
            }
            string requestedId = GetQuery(query, "id");
            List<string> active = new();
            if (IsGroupShare)
            {
                var all = _sharedSessions.Keys.ToList();
                if (!string.IsNullOrEmpty(requestedId) && all.Contains(requestedId)) active.Add(requestedId);
                foreach (var id in all) if (active.Count < 3 && !active.Contains(id)) active.Add(id);
                if (active.Count == 0) { await SendWsJsonAsync(stream, new { type = "error", code = "no_device", message = "分享设备已离线" }, ct, null); await SendWsCloseAsync(stream, 4004, "no device", ct, null); return; }
            }
            else
            {
                if (string.IsNullOrEmpty(requestedId)) requestedId = _sharedSessions.Keys.FirstOrDefault() ?? "";
                if (string.IsNullOrEmpty(requestedId) || !_sharedSessions.ContainsKey(requestedId))
                {
                    await SendWsJsonAsync(stream, new { type = "error", code = "invalid_device", message = "指定的设备不在当前分享中" }, ct, null);
                    await SendWsCloseAsync(stream, 4004, "invalid device", ct, null);
                    return;
                }
                active.Add(requestedId);
            }
            if (_viewers.Count >= MaxViewers)
            {
                await SendWsJsonAsync(stream, new { type = "error", code = "max_viewers", message = $"观看人数已达上限（{MaxViewers} 人）" }, ct, null);
                await SendWsCloseAsync(stream, 4003, "max viewers", ct, null);
                return;
            }

            string ua = headers.TryGetValue("User-Agent", out var u) ? Truncate(u, 180) : "未知浏览器";
            string remoteLabel = string.IsNullOrEmpty(remote) ? "未知地址" : remote;
            string deviceLabel = IsGroupShare
                ? "同屏 " + string.Join(" / ", active.Where(_sharedSessions.ContainsKey).Select(id => _sharedSessions[id].DeviceName))
                : _sharedSessions[active[0]].DeviceName;

            if (RequireApproval)
            {
                var pending = new PendingViewer { RemoteAddress = remoteLabel, UserAgent = ua, DeviceName = deviceLabel };
                _pending[pending.Id] = pending;
                AppLog.Info("WebShare", $"收到观看请求：{remoteLabel} · {deviceLabel}（等待审批）");
                PendingChanged?.Invoke();
                ApprovalRequested?.Invoke(pending);
                await SendWsJsonAsync(stream, new { type = "pending", requestId = pending.Id, timeoutSec = ApprovalTimeoutSec, message = "等待主机确认连接…" }, ct, null);
                bool approved = false;
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(ApprovalTimeoutSec));
                    try { approved = await pending.Decision.Task.WaitAsync(timeoutCts.Token); }
                    catch (OperationCanceledException) { approved = false; }
                }
                _pending.TryRemove(pending.Id, out _);
                PendingChanged?.Invoke();
                if (!approved)
                {
                    if (!serverCt.IsCancellationRequested)
                    {
                        await SendWsJsonAsync(stream, new { type = "denied", code = "denied", message = "分享者拒绝了本次访问，或审批超时" }, ct, null);
                        await SendWsCloseAsync(stream, 4002, "denied", ct, null);
                    }
                    AppLog.Info("WebShare", $"观看请求未通过：{remoteLabel} · {deviceLabel}");
                    return;
                }
            }

            var viewer = new WebViewer { RemoteAddress = remoteLabel, UserAgent = ua, DeviceName = deviceLabel, Stream = stream, Client = client };
            lock (viewer.ActiveLock) viewer.ActiveSerials = new List<string>(active);
            viewer.Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _viewers[viewer.Id] = viewer;
            try
            {
                await SendWsJsonAsync(stream, BuildReadyPayload(viewer), ct, viewer);
                AppLog.Info("WebShare", $"观看端已连接：{remoteLabel}（{ua}），观看 {deviceLabel}");
                ViewersChanged?.Invoke();
                SendLatestForViewer(viewer);
                var sendTask = Task.Run(() => ViewerSendLoopAsync(viewer), viewer.Cts.Token);
                await ViewerReceiveLoopAsync(viewer);
                try { viewer.Cts.Cancel(); } catch { }
                await Task.WhenAny(sendTask, Task.Delay(200));
            }
            catch (OperationCanceledException) { }
            catch (IOException) { /* 浏览器关闭/刷新导致的连接重置，属于正常断开 */ }
            catch (Exception ex) { AppLog.Warn("WebShare", "观看端异常：" + ex.Message); }
            finally
            {
                _viewers.TryRemove(viewer.Id, out _);
                try { viewer.Cts?.Cancel(); } catch { }
                try { client.Close(); } catch { }
                try { viewer.Cts?.Dispose(); } catch { }
                AppLog.Info("WebShare", $"观看端已断开：{remoteLabel}");
                ViewersChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Warn("WebShare", "WebSocket 处理异常：" + ex.Message); }
        finally { try { client.Close(); } catch { } }
    }

    private bool IsTokenValid(string token)
    {
        if (!_running || string.IsNullOrEmpty(ShareToken) || string.IsNullOrEmpty(token)) return false;
        var a = Encoding.UTF8.GetBytes(ShareToken);
        var b = Encoding.UTF8.GetBytes(token);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private string BuildInfoJson(string token)
    {
        if (!IsTokenValid(token))
        {
            return JsonSerializer.Serialize(new { ok = false, error = "invalid_token", message = "分享链接无效或已过期" });
        }
        var devices = _sharedSessions.Values.Select(s => new
        {
            id = s.Serial,
            name = s.DeviceName,
            width = s.Width > 0 ? s.Width : s.Details.ScreenWidth,
            height = s.Height > 0 ? s.Height : s.Details.ScreenHeight,
            mode = s.Options.Mode,
            online = s.IsStarted
        }).ToList();
        int? remain = ExpiresAt.HasValue ? Math.Max(0, (int)Math.Ceiling((ExpiresAt.Value - DateTime.Now).TotalSeconds)) : null;
        return JsonSerializer.Serialize(new
        {
            ok = true,
            group = GroupName,
            needApproval = RequireApproval,
            approvalTimeoutSec = ApprovalTimeoutSec,
            allowControl = AllowControl,
            readOnly = !AllowControl,
            isGroup = IsGroupShare,
            canManageActive = IsGroupShare && ManageActiveSlots,
            maxActive = 3,
            expiresAt = ExpiresAt?.ToString("o"),
            remainingSec = remain,
            serverTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            devices,
            max = MaxViewers,
            viewers = _viewers.Count,
            version = "2.2.4",
            port = Port,
            localAddresses = LocalAddresses
        });
    }

    private object BuildReadyPayload(WebViewer viewer)
    {
        List<string> active;
        lock (viewer.ActiveLock) active = viewer.ActiveSerials.ToList();
        var devices = _sharedSessions.Values.Select(s => new
        {
            id = s.Serial,
            name = s.DeviceName,
            width = s.Width > 0 ? s.Width : s.Details.ScreenWidth,
            height = s.Height > 0 ? s.Height : s.Details.ScreenHeight,
            mode = s.Options.Mode,
            online = s.IsStarted
        }).ToList();
        var first = active.Select(id => _sharedSessions.TryGetValue(id, out var s) ? s : null).FirstOrDefault(s => s != null);
        int? remain = ExpiresAt.HasValue ? Math.Max(0, (int)Math.Ceiling((ExpiresAt.Value - DateTime.Now).TotalSeconds)) : null;
        return new
        {
            type = "ready",
            id = viewer.Id,
            device = first?.DeviceName ?? viewer.DeviceName,
            width = first != null ? (first.Width > 0 ? first.Width : first.Details.ScreenWidth) : 0,
            height = first != null ? (first.Height > 0 ? first.Height : first.Details.ScreenHeight) : 0,
            mode = first?.Options.Mode ?? "jpeg",
            isGroup = IsGroupShare,
            group = GroupName,
            devices,
            active,
            canManageActive = IsGroupShare && ManageActiveSlots,
            canControl = AllowControl,
            readOnly = !AllowControl,
            expiresAt = ExpiresAt?.ToString("o"),
            remainingSec = remain,
            serverTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            max = MaxViewers
        };
    }

    private async Task ViewerSendLoopAsync(WebViewer viewer)
    {
        var ct = viewer.Cts?.Token ?? CancellationToken.None;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var payload = await viewer.Frames.Reader.ReadAsync(ct);
                await SendWsFrameAsync(viewer.Stream, 0x2, payload, ct, viewer);
                Interlocked.Increment(ref viewer.FramesSent);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    private async Task ViewerReceiveLoopAsync(WebViewer viewer)
    {
        var ct = viewer.Cts?.Token ?? CancellationToken.None;
        while (!ct.IsCancellationRequested)
        {
            var msg = await ReadWsMessageAsync(viewer.Stream, ct);
            if (msg == null) break;
            int opcode = msg.Value.opcode;
            var payload = msg.Value.payload;
            if (opcode == 0x8)
            {
                try { await SendWsCloseAsync(viewer.Stream, 1000, "", ct, viewer); } catch { }
                break;
            }
            if (opcode == 0x9)
            {
                try { await SendWsFrameAsync(viewer.Stream, 0xA, payload, ct, viewer); } catch { break; }
                continue;
            }
            if (opcode == 0x1)
            {
                try { await HandleViewerMessageAsync(viewer, Encoding.UTF8.GetString(payload), ct); }
                catch (Exception ex) { AppLog.Warn("WebShare", "控制消息处理失败：" + ex.Message); }
            }
        }
    }

    private async Task HandleViewerMessageAsync(WebViewer viewer, string text, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var tp)) return;
        string type = tp.GetString() ?? "";
        if (type == "ping")
        {
            await SendWsJsonAsync(viewer.Stream, new { type = "pong", t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, ct, viewer);
            return;
        }
        if (type == "set-active")
        {
            if (!IsGroupShare) return;
            if (!ManageActiveSlots)
            {
                await SendWsJsonAsync(viewer.Stream, new { type = "error", code = "read_only", message = "分享者未允许观看端切换同屏设备" }, ct, viewer);
                return;
            }
            var ids = new List<string>();
            if (root.TryGetProperty("ids", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    var id = e.GetString();
                    if (!string.IsNullOrEmpty(id) && _sharedSessions.ContainsKey(id) && !ids.Contains(id)) ids.Add(id);
                    if (ids.Count >= 3) break;
                }
            }
            if (ids.Count == 0)
            {
                await SendWsJsonAsync(viewer.Stream, new { type = "error", code = "no_device", message = "至少保留一台同屏设备" }, ct, viewer);
                return;
            }
            lock (viewer.ActiveLock) viewer.ActiveSerials = ids;
            await SendWsJsonAsync(viewer.Stream, BuildReadyPayload(viewer), ct, viewer);
            SendLatestForViewer(viewer);
            ViewersChanged?.Invoke();
            return;
        }
        bool isControl = type is "touch" or "swipe" or "key" or "text" or "rotate";
        if (!isControl) return;
        if (!AllowControl)
        {
            await SendWsJsonAsync(viewer.Stream, new { type = "control-denied", message = "当前分享为仅查看模式，不能远程控制" }, ct, viewer);
            return;
        }
        List<string> active;
        lock (viewer.ActiveLock) active = viewer.ActiveSerials.ToList();
        string deviceId = root.TryGetProperty("deviceId", out var did) ? did.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(deviceId)) deviceId = active.FirstOrDefault() ?? "";
        if (!active.Contains(deviceId) || !_sharedSessions.TryGetValue(deviceId, out var session)) return;

        switch (type)
        {
            case "touch":
                {
                    string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "tap" : "tap";
                    double nx = root.TryGetProperty("x", out var x) ? x.GetDouble() : 0;
                    double ny = root.TryGetProperty("y", out var y) ? y.GetDouble() : 0;
                    int sw = session.Width > 0 ? session.Width : session.Details.ScreenWidth > 0 ? session.Details.ScreenWidth : 1080;
                    int sh = session.Height > 0 ? session.Height : session.Details.ScreenHeight > 0 ? session.Details.ScreenHeight : 2340;
                    int px = (int)Math.Round(Math.Clamp(nx, 0, 1) * sw), py = (int)Math.Round(Math.Clamp(ny, 0, 1) * sh);
                    if (action == "down" || action == "move" || action == "up") await session.TouchAsync(px, py, action);
                    break;
                }
            case "swipe":
                {
                    double x1 = root.GetProperty("x1").GetDouble(), y1 = root.GetProperty("y1").GetDouble(), x2 = root.GetProperty("x2").GetDouble(), y2 = root.GetProperty("y2").GetDouble();
                    int sw2 = session.Width > 0 ? session.Width : session.Details.ScreenWidth > 0 ? session.Details.ScreenWidth : 1080;
                    int sh2 = session.Height > 0 ? session.Height : session.Details.ScreenHeight > 0 ? session.Details.ScreenHeight : 2340;
                    int steps = 8;
                    for (int i = 0; i <= steps; i++)
                    {
                        double t = i / (double)steps;
                        await session.TouchAsync((int)((x1 + (x2 - x1) * t) * sw2), (int)((y1 + (y2 - y1) * t) * sh2), i == 0 ? "down" : i == steps ? "up" : "move");
                        await Task.Delay(12, ct);
                    }
                    break;
                }
            case "key":
                {
                    string k = root.TryGetProperty("key", out var kk) ? kk.GetString() ?? "" : "";
                    int code = k switch { "back" => 2, "home" => 1, "power" => 18, "volup" => 16, "voldown" => 17, "mute" => 22, "recent" => 0, _ => -1 };
                    if (k == "recent") await session.CombineKeysAsync(new[] { 2076, 2049 });
                    else if (code >= 0) await session.KeyAsync(code);
                    break;
                }
            case "text":
                {
                    var txt = root.TryGetProperty("text", out var tt) ? tt.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(txt)) await session.InputTextAsync(txt.Length > 2000 ? txt[..2000] : txt);
                    break;
                }
            case "rotate":
                {
                    bool landscape = root.TryGetProperty("landscape", out var l) && l.GetBoolean();
                    await session.RotateAsync(landscape ? 1 : 0);
                    break;
                }
        }
    }

    private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];

    private static string GetQuery(Dictionary<string, string> q, string key) => q.TryGetValue(key, out var v) ? v : "";

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return result;
        if (query.StartsWith("?")) query = query[1..];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string k = eq >= 0 ? pair[..eq] : pair;
            string v = eq >= 0 ? pair[(eq + 1)..] : "";
            try { k = Uri.UnescapeDataString(k.Replace('+', ' ')); v = Uri.UnescapeDataString(v.Replace('+', ' ')); } catch { }
            if (k.Length > 0) result[k] = v;
        }
        return result;
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        while (sb.Length < 32768)
        {
            int n = await stream.ReadAsync(one, timeout.Token);
            if (n <= 0) break;
            char c = (char)one[0];
            sb.Append(c);
            if (c == '\n' && sb.Length >= 4 && sb[^2] == '\r' && sb[^3] == '\n' && sb[^4] == '\r') break;
        }
        return sb.ToString();
    }

    private static async Task SendHttpAsync(NetworkStream stream, int code, string reason, string contentType, byte[] body, bool headOnly, CancellationToken ct)
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
        head.Append("Content-Type: ").Append(contentType).Append("\r\n");
        head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        head.Append("Cache-Control: no-store, no-cache, must-revalidate\r\n");
        head.Append("Pragma: no-cache\r\n");
        head.Append("X-Content-Type-Options: nosniff\r\n");
        head.Append("Referrer-Policy: no-referrer\r\n");
        head.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct);
        if (!headOnly && body.Length > 0) await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task SendWsJsonAsync(NetworkStream stream, object obj, CancellationToken ct, WebViewer? viewer)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        await SendWsFrameAsync(stream, 0x1, bytes, ct, viewer);
    }

    private static async Task SendWsCloseAsync(NetworkStream stream, int code, string reason, CancellationToken ct, WebViewer? viewer)
    {
        var rb = Encoding.UTF8.GetBytes(reason ?? "");
        var payload = new byte[2 + Math.Min(rb.Length, 123)];
        payload[0] = (byte)((code >> 8) & 0xFF);
        payload[1] = (byte)(code & 0xFF);
        if (rb.Length > 0) Buffer.BlockCopy(rb, 0, payload, 2, Math.Min(rb.Length, 123));
        try { await SendWsFrameAsync(stream, 0x8, payload, ct, viewer); } catch { }
    }

    private static async Task SendWsFrameAsync(NetworkStream stream, int opcode, byte[] payload, CancellationToken ct, WebViewer? viewer)
    {
        var header = BuildWsHeader(opcode, payload.Length);
        if (viewer != null) await viewer.WriteLock.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(header, ct);
            if (payload.Length > 0) await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            if (viewer != null) { try { viewer.WriteLock.Release(); } catch { } }
        }
    }

    private static byte[] BuildWsHeader(int opcode, int len)
    {
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(0x80 | (opcode & 0x0F)));
        if (len < 126) ms.WriteByte((byte)len);
        else if (len <= 65535)
        {
            ms.WriteByte(126);
            ms.WriteByte((byte)((len >> 8) & 0xFF));
            ms.WriteByte((byte)(len & 0xFF));
        }
        else
        {
            ms.WriteByte(127);
            for (int i = 7; i >= 0; i--) ms.WriteByte((byte)(((long)len >> (8 * i)) & 0xFF));
        }
        return ms.ToArray();
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + got, count - got), ct);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    private static async Task<(int opcode, byte[] payload)?> ReadWsMessageAsync(NetworkStream stream, CancellationToken ct)
    {
        int? messageOpcode = null;
        MemoryStream? fragments = null;
        while (true)
        {
            var head = new byte[2];
            if (!await ReadExactAsync(stream, head, 0, 2, ct)) return null;
            bool fin = (head[0] & 0x80) != 0;
            int opcode = head[0] & 0x0F;
            bool masked = (head[1] & 0x80) != 0;
            long len = head[1] & 0x7F;
            if (len == 126)
            {
                var ext = new byte[2]; if (!await ReadExactAsync(stream, ext, 0, 2, ct)) return null;
                len = (ext[0] << 8) | ext[1];
            }
            else if (len == 127)
            {
                var ext = new byte[8]; if (!await ReadExactAsync(stream, ext, 0, 8, ct)) return null;
                len = 0; foreach (var b in ext) len = (len << 8) | b;
            }
            if (len < 0 || len > 16 * 1024 * 1024) return null;
            byte[] mask = Array.Empty<byte>();
            if (masked)
            {
                mask = new byte[4]; if (!await ReadExactAsync(stream, mask, 0, 4, ct)) return null;
            }
            var payload = new byte[(int)len];
            if (len > 0 && !await ReadExactAsync(stream, payload, 0, (int)len, ct)) return null;
            if (masked) for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];
            if (opcode >= 0x8) return (opcode, payload);
            if (opcode != 0x0)
            {
                messageOpcode = opcode;
                fragments = new MemoryStream();
                fragments.Write(payload, 0, payload.Length);
            }
            else
            {
                if (fragments == null) fragments = new MemoryStream();
                fragments.Write(payload, 0, payload.Length);
            }
            if (fin)
            {
                if (fragments == null) return (messageOpcode ?? 0x1, Array.Empty<byte>());
                return (messageOpcode ?? 0x1, fragments.ToArray());
            }
        }
    }
}