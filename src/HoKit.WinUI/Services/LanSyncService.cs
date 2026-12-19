using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

public sealed class SynergyPersist
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceName { get; set; } = Environment.MachineName;
    public List<LanPeerInfo> Peers { get; set; } = new();
}

/// <summary>跨端协同（HoKit Link）：局域网发现、配对码配对、剪贴板与暂存架同步。</summary>
public sealed class LanSyncService
{
    public static LanSyncService Shared { get; } = new();
    private const int DiscoveryPort = 45888;
    private const int ServicePort = 45889;
    private readonly string _persistPath = Path.Combine(ToolLocator.DataDir, "synergy.json");
    public SynergyPersist Identity { get; private set; } = new();
    public ObservableCollection<LanPeerInfo> Peers { get; } = new();
    public ObservableCollection<ClipboardItemModel> ClipboardItems { get; } = new();
    public ObservableCollection<ShelfItemModel> ShelfItems { get; } = new();
    public bool IsRunning { get; private set; }
    public int Port { get; private set; } = ServicePort;
    public string? PairingCode { get; private set; }
    public long PairingCodeExpiresAt { get; private set; }
    public string PairingUri => PairingCode == null ? "" : $"hokit://pair?ip={NetUtil.PrimaryLocalIp()}&port={Port}&code={PairingCode}&deviceId={Identity.DeviceId}&name={Uri.EscapeDataString(Identity.DeviceName)}";
    public event Action? Changed;
    public event Action? ClipboardReceived;
    public event Action<string>? Log;
    private CancellationTokenSource? _cts;
    private UdpClient? _udp;
    private TcpListener? _http;
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(6) };
    private string _lastSystemClipboard = "";

    private LanSyncService() { Load(); }
    public string LocalName
    {
        get { var n = SettingsService.Current.Settings.SynergyPcName; return string.IsNullOrWhiteSpace(n) ? Identity.DeviceName : n; }
        set { SettingsService.Current.Update(s => s.SynergyPcName = value); Identity.DeviceName = value; Save(); }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_persistPath))
            {
                var p = JsonSerializer.Deserialize<SynergyPersist>(File.ReadAllText(_persistPath));
                if (p != null) Identity = p;
            }
            foreach (var peer in Identity.Peers) { peer.Online = false; Peers.Add(peer); }
        }
        catch { }
        if (string.IsNullOrWhiteSpace(Identity.DeviceId)) Identity.DeviceId = Guid.NewGuid().ToString("N");
    }
    private void Save()
    {
        try
        {
            Identity.Peers = Peers.ToList();
            File.WriteAllText(_persistPath, JsonSerializer.Serialize(Identity, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch { }
    }

    public void LoadDemoNewCode()
    {
        PairingCode = Random.Shared.Next(100000, 1000000).ToString();
        PairingCodeExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 120000;
        Changed?.Invoke();
    }

    public async Task StartAsync()
    {
        if (IsRunning) return;
        IsRunning = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            _http = new TcpListener(IPAddress.Any, ServicePort);
            try { _http.Start(); Port = ServicePort; }
            catch
            {
                _http = new TcpListener(IPAddress.Any, 0); _http.Start();
                Port = ((IPEndPoint)_http.LocalEndpoint).Port;
            }
            _ = Task.Run(() => HttpLoopAsync(_http, ct));
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            _udp.EnableBroadcast = true;
            _ = Task.Run(() => UdpReceiveLoopAsync(ct));
            _ = Task.Run(() => BroadcastLoopAsync(ct));
            _ = Task.Run(() => PeerCleanupLoopAsync(ct));
            Log?.Invoke($"协同服务已启动，端口 {Port}");
        }
        catch (Exception ex) { Log?.Invoke("启动失败：" + ex.Message); IsRunning = false; }
        Changed?.Invoke();
        await Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
        try { _http?.Stop(); } catch { }
        _udp = null; _http = null;
        foreach (var p in Peers) p.Online = false;
        Changed?.Invoke();
        await Task.CompletedTask;
    }

    private byte[] BuildBeacon()
    {
        var obj = new { hk = "hokit-lan-sync", v = 1, id = Identity.DeviceId, name = LocalName, platform = "windows", port = Port, ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        return JsonSerializer.SerializeToUtf8Bytes(obj);
    }

    private async Task BroadcastLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var data = BuildBeacon();
                if (_udp != null)
                {
                    await _udp.SendAsync(data, data.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
                    foreach (var ip in NetUtil.GetLocalIPv4())
                    {
                        try { await _udp.SendAsync(data, data.Length, new IPEndPoint(IPAddress.Parse(ip), DiscoveryPort)); } catch { }
                    }
                }
            }
            catch { }
            try { await Task.Delay(2000, ct); } catch { break; }
        }
    }

    private async Task UdpReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp != null)
        {
            try
            {
                var res = await _udp.ReceiveAsync(ct);
                var text = Encoding.UTF8.GetString(res.Buffer);
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (!root.TryGetProperty("hk", out var hk) || hk.GetString() != "hokit-lan-sync") continue;
                var id = root.GetProperty("id").GetString() ?? "";
                if (id == Identity.DeviceId) continue;
                var ip = res.RemoteEndPoint.Address.ToString();
                var name = root.TryGetProperty("name", out var nm) ? nm.GetString() ?? "未知设备" : "未知设备";
                int port = root.TryGetProperty("port", out var pt) && pt.TryGetInt32(out var pv) ? pv : ServicePort;
                var platform = root.TryGetProperty("platform", out var pl) ? pl.GetString() ?? "" : "";
                var peer = Peers.FirstOrDefault(p => p.DeviceId == id);
                bool isNew = false;
                if (peer == null)
                {
                    peer = new LanPeerInfo { DeviceId = id, DeviceName = name, Platform = platform, Online = true, LastIp = ip, LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                    isNew = true;
                }
                else
                {
                    bool wasOnline = peer.Online;
                    peer.Online = true; peer.LastIp = ip; peer.LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (peer.DeviceName != name) { peer.DeviceName = name; }
                    if (!wasOnline) isNew = true;
                }
                if (isNew) { Peers.Add(peer); Changed?.Invoke(); }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { await Task.Delay(50); }
        }
    }

    private async Task PeerCleanupLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(2000, ct); } catch { break; }
            bool changed = false;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var p in Peers)
            {
                bool online = now - p.LastSeenAt < 7000;
                if (p.Online != online) { p.Online = online; changed = true; }
            }
            if (PairingCode != null && now > PairingCodeExpiresAt) { PairingCode = null; changed = true; }
            if (changed) Changed?.Invoke();
        }
    }

    private async Task HttpLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleHttpClientAsync(client, ct));
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { await Task.Delay(60); }
        }
    }

    private async Task HandleHttpClientAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        try
        {
            var headerBytes = new List<byte>();
            var one = new byte[1];
            using var to = CancellationTokenSource.CreateLinkedTokenSource(ct); to.CancelAfter(8000);
            while (headerBytes.Count < 32768)
            {
                int n = await stream.ReadAsync(one.AsMemory(0, 1), to.Token);
                if (n <= 0) return;
                headerBytes.Add(one[0]);
                int c = headerBytes.Count;
                if (c >= 4 && headerBytes[c - 4] == 13 && headerBytes[c - 3] == 10 && headerBytes[c - 2] == 13 && headerBytes[c - 1] == 10) break;
            }
            var header = Encoding.UTF8.GetString(headerBytes.ToArray());
            var lines = header.Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return;
            var method = first[0]; var target = first[1];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines.Skip(1)) { int i = l.IndexOf(':'); if (i > 0) headers[l[..i].Trim()] = l[(i + 1)..].Trim(); }
            int contentLength = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var clv) ? clv : 0;
            if (contentLength > 5 * 1024 * 1024) { await WriteHttp(stream, 413, "Payload Too Large", "text/plain", Encoding.UTF8.GetBytes("too large")); return; }
            var body = new byte[contentLength];
            if (contentLength > 0) { int got = 0; while (got < contentLength) { int n = await stream.ReadAsync(body.AsMemory(got, contentLength - got), to.Token); if (n <= 0) break; got += n; } }
            var uri = new Uri("http://localhost" + target);
            var path = uri.AbsolutePath;
            if (path == "/api/ping" && method == "GET")
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, id = Identity.DeviceId, name = LocalName, platform = "windows", version = "2.1.2" });
                await WriteHttp(stream, 200, "OK", "application/json; charset=utf-8", payload); return;
            }
            if (path == "/api/pair" && method == "POST")
            {
                string code = "", peerId = "", peerName = "";
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                    peerId = doc.RootElement.TryGetProperty("deviceId", out var d) ? d.GetString() ?? "" : "";
                    peerName = doc.RootElement.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "" : "手机";
                }
                catch { }
                if (PairingCode == null || code != PairingCode || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > PairingCodeExpiresAt)
                { await WriteHttp(stream, 403, "Forbidden", "application/json", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"invalid code\"}")); return; }
                string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
                var existing = Peers.FirstOrDefault(p => p.DeviceId == peerId);
                if (existing != null) { existing.DeviceName = peerName; existing.SharedSecret = secret; existing.LastIp = remoteIp; existing.Online = true; existing.PairedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
                else
                {
                    var np = new LanPeerInfo { DeviceId = peerId == "" ? Guid.NewGuid().ToString("N") : peerId, DeviceName = peerName, Platform = "peer", SharedSecret = secret, LastIp = remoteIp, Online = true, PairedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                    Peers.Add(np);
                }
                PairingCode = null; Save(); Changed?.Invoke();
                var ok = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, secret, id = Identity.DeviceId, name = LocalName, port = Port, peer = existing ?? Peers.Last() });
                await WriteHttp(stream, 200, "OK", "application/json; charset=utf-8", ok);
                // 回推当前剪贴板/暂存架给对方（尽力而为）
                _ = PushStateToPeersAsync();
                return;
            }
            if (path == "/api/push" && method == "POST")
            {
                var peerId = headers.GetValueOrDefault("X-Peer-Id", "");
                var ts = headers.GetValueOrDefault("X-Ts", "");
                var sign = headers.GetValueOrDefault("X-Sign", "");
                var peer = Peers.FirstOrDefault(p => p.DeviceId == peerId);
                if (peer == null || string.IsNullOrEmpty(peer.SharedSecret) || !VerifySign(peer.SharedSecret, peerId + "\n" + ts + "\n", body, sign))
                { await WriteHttp(stream, 403, "Forbidden", "application/json", Encoding.UTF8.GetBytes("{\"ok\":false}")); return; }
                peer.Online = true; peer.LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                HandleIncomingPayload(peer, body);
                await WriteHttp(stream, 200, "OK", "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"));
                return;
            }
            if (path == "/api/pull" && method == "GET")
            {
                var peerId = headers.GetValueOrDefault("X-Peer-Id", "");
                var ts = headers.GetValueOrDefault("X-Ts", "");
                var sign = headers.GetValueOrDefault("X-Sign", "");
                var peer = Peers.FirstOrDefault(p => p.DeviceId == peerId);
                if (peer == null || string.IsNullOrEmpty(peer.SharedSecret) || !VerifySign(peer.SharedSecret, peerId + "\n" + ts + "\n", Array.Empty<byte>(), sign))
                { await WriteHttp(stream, 403, "Forbidden", "application/json", Encoding.UTF8.GetBytes("{\"ok\":false}")); return; }
                var payload = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, clipboard = ClipboardItems.Take(100), shelf = ShelfItems.Take(100) });
                await WriteHttp(stream, 200, "OK", "application/json; charset=utf-8", payload);
                return;
            }
            await WriteHttp(stream, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("Not Found"));
        }
        catch { }
        finally { try { client.Close(); } catch { } }
    }

    private void HandleIncomingPayload(LanPeerInfo peer, byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var tp)) return;
            switch (tp.GetString())
            {
                case "clipboard.push":
                    if (root.TryGetProperty("item", out var item))
                    {
                        var c = new ClipboardItemModel
                        {
                            Kind = item.TryGetProperty("kind", out var k) ? k.GetString() ?? "text" : "text",
                            Text = item.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "",
                            Source = peer.DeviceName,
                            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        };
                        if (c.Text != "") { ClipboardItems.Insert(0, c); Trim(ClipboardItems, 100); ClipboardReceived?.Invoke(); Changed?.Invoke(); }
                    }
                    break;
                case "shelf.sync":
                    if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var it in arr.EnumerateArray())
                        {
                            var s = new ShelfItemModel
                            {
                                Title = it.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "未命名",
                                Kind = it.TryGetProperty("kind", out var kk) ? kk.GetString() ?? "text" : "text",
                                Text = it.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "",
                                Source = peer.DeviceName,
                                SizeBytes = (it.TryGetProperty("text", out var t2) ? (t2.GetString() ?? "").Length : 0)
                            };
                            if (!ShelfItems.Any(x => x.Title == s.Title && x.Text == s.Text)) ShelfItems.Insert(0, s);
                        }
                        Trim(ShelfItems, 100);
                        Changed?.Invoke();
                    }
                    break;
            }
        }
        catch { }
    }

    private static void Trim<T>(ObservableCollection<T> col, int max) { while (col.Count > max) col.RemoveAt(col.Count - 1); }

    public static string Sign(string secret, string data, byte[] body)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var prefix = Encoding.UTF8.GetBytes(data);
        var all = new byte[prefix.Length + body.Length];
        Buffer.BlockCopy(prefix, 0, all, 0, prefix.Length);
        Buffer.BlockCopy(body, 0, all, prefix.Length, body.Length);
        return Convert.ToHexString(h.ComputeHash(all)).ToLowerInvariant();
    }
    private static bool VerifySign(string secret, string data, byte[] body, string sign)
    {
        var expect = Sign(secret, data, body);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expect), Encoding.ASCII.GetBytes(sign.ToLowerInvariant()));
    }

    public async Task<string?> PairWithAsync(string uriOrCode)
    {
        // 支持完整 hokit://pair?... 配对串或纯 6 位配对码
        string ip = "", code = uriOrCode.Trim();
        int port = ServicePort; string peerName = "";
        if (code.StartsWith("hokit://pair", StringComparison.OrdinalIgnoreCase))
        {
            var q = System.Web.HttpUtility.ParseQueryString(new Uri(code).Query);
            ip = q["ip"] ?? ""; code = q["code"] ?? ""; int.TryParse(q["port"], out port); peerName = q["name"] ?? "";
        }
        if (code.Length != 6 || !code.All(char.IsDigit)) throw new Exception("配对码应为 6 位数字，或粘贴完整的 hokit://pair 配对链接");
        var targets = string.IsNullOrEmpty(ip) ? Peers.Where(p => p.Online && !p.LastIp.StartsWith("192.168.0.1")).Select(p => p.LastIp).ToList() : new List<string> { ip };
        if (targets.Count == 0) throw new Exception("未发现在线设备，请先在对方设备上开启跨端协同");
        Exception? last = null;
        foreach (var target in targets.Distinct())
        {
            try
            {
                var body = JsonSerializer.SerializeToUtf8Bytes(new { code, deviceId = Identity.DeviceId, deviceName = LocalName });
                using var content = new ByteArrayContent(body); content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                var resp = await _client.PostAsync($"http://{target}:{port}/api/pair", content);
                if (!resp.IsSuccessStatusCode) { last = new Exception("配对码错误或已过期"); continue; }
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                var secret = root.GetProperty("secret").GetString() ?? "";
                var peerId = root.GetProperty("id").GetString() ?? "";
                var name = root.TryGetProperty("name", out var nm) ? nm.GetString() ?? "设备" : "设备";
                var p = Peers.FirstOrDefault(x => x.DeviceId == peerId);
                if (p == null) { p = new LanPeerInfo { DeviceId = peerId, DeviceName = name, Platform = "peer" }; Peers.Add(p); }
                p.SharedSecret = secret; p.LastIp = target; p.Online = true; p.PairedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); p.LastSeenAt = p.PairedAt;
                if (!string.IsNullOrEmpty(peerName)) p.DeviceName = peerName; else p.DeviceName = name;
                Save(); Changed?.Invoke();
                _ = PullFromPeerAsync(p);
                return p.DeviceName;
            }
            catch (Exception ex) { last = ex; }
        }
        throw last ?? new Exception("配对失败");
    }

    public void Unpair(LanPeerInfo peer)
    {
        Peers.Remove(peer); Save(); Changed?.Invoke();
    }

    private async Task<bool> PostToPeerAsync(LanPeerInfo peer, string path, byte[] body)
    {
        if (string.IsNullOrEmpty(peer.SharedSecret) || string.IsNullOrEmpty(peer.LastIp)) return false;
        try
        {
            string ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            string sign = Sign(peer.SharedSecret, peer.DeviceId + "\n" + ts + "\n", body);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{peer.LastIp}:{ServicePort}{path}") { Content = new ByteArrayContent(body) };
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            req.Headers.Add("X-Peer-Id", Identity.DeviceId); req.Headers.Add("X-Ts", ts); req.Headers.Add("X-Sign", sign);
            using var resp = await _client.SendAsync(req);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<int> PushStateToPeersAsync()
    {
        int ok = 0;
        foreach (var peer in Peers.Where(p => p.Online && !string.IsNullOrEmpty(p.SharedSecret)).ToList())
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { type = "shelf.sync", items = ShelfItems.Take(50).Select(s => new { title = s.Title, kind = s.Kind, text = s.Text }) });
            if (await PostToPeerAsync(peer, "/api/push", body)) ok++;
            if (ClipboardItems.FirstOrDefault() is { } top)
            {
                var cb = JsonSerializer.SerializeToUtf8Bytes(new { type = "clipboard.push", item = new { kind = top.Kind, text = top.Text, source = LocalName } });
                await PostToPeerAsync(peer, "/api/push", cb);
            }
        }
        return ok;
    }

    public async Task PushClipboardAsync(ClipboardItemModel item, bool autoDetected = false)
    {
        ClipboardItems.Insert(0, item); Trim(ClipboardItems, 100);
        Changed?.Invoke();
        foreach (var peer in Peers.Where(p => p.Online && !string.IsNullOrEmpty(p.SharedSecret)).ToList())
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { type = "clipboard.push", item = new { kind = item.Kind, text = item.Text, source = LocalName } });
            await PostToPeerAsync(peer, "/api/push", body);
        }
    }

    public async Task PullFromPeerAsync(LanPeerInfo peer)
    {
        try
        {
            string ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            string sign = Sign(peer.SharedSecret, peer.DeviceId + "\n" + ts + "\n", Array.Empty<byte>());
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{peer.LastIp}:{ServicePort}/api/pull");
            req.Headers.Add("X-Peer-Id", Identity.DeviceId); req.Headers.Add("X-Ts", ts); req.Headers.Add("X-Sign", sign);
            using var resp = await _client.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("clipboard", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    string text = it.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                    if (text == "" || ClipboardItems.Any(c => c.Text == text)) continue;
                    ClipboardItems.Insert(0, new ClipboardItemModel { Kind = it.TryGetProperty("kind", out var k) ? k.GetString() ?? "text" : "text", Text = text, Source = peer.DeviceName, CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                }
                Trim(ClipboardItems, 100);
            }
            if (doc.RootElement.TryGetProperty("shelf", out var shelf) && shelf.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in shelf.EnumerateArray())
                {
                    string title = it.TryGetProperty("title", out var t) ? t.GetString() ?? "未命名" : "未命名";
                    string text = it.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                    if (ShelfItems.Any(s => s.Title == title && s.Text == text)) continue;
                    ShelfItems.Insert(0, new ShelfItemModel { Title = title, Kind = it.TryGetProperty("kind", out var k) ? k.GetString() ?? "text" : "text", Text = text, Source = peer.DeviceName });
                }
                Trim(ShelfItems, 100);
            }
            Changed?.Invoke();
        }
        catch { }
    }

    public async Task CheckSystemClipboardAsync()
    {
        if (!SettingsService.Current.Settings.ClipboardSyncEnabled) return;
        var text = Helpers.Ui.GetClipboardText();
        if (string.IsNullOrEmpty(text) || text == _lastSystemClipboard) return;
        if (ClipboardItems.Any(c => c.Text == text && c.Source == "pc")) { _lastSystemClipboard = text; return; }
        _lastSystemClipboard = text;
        await PushClipboardAsync(new ClipboardItemModel { Kind = "text", Text = text, Source = "pc" });
    }

    public static async Task WriteHttp(NetworkStream stream, int code, string reason, string contentType, byte[] body)
    {
        var head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }
}