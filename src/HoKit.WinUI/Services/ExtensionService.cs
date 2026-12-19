using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HoKit.WinUI.Services;

public sealed class ExtensionMessage
{
    public string Type { get; set; } = "";
    public string Data { get; set; } = "";
    public int? Code { get; set; }
    public string? Error { get; set; }
    public bool? HasFocus { get; set; }
}

/// <summary>HoKit 移动端扩展服务：输入法 JSON 行通道（9959）+ 音频采集通道（9960）。</summary>
public sealed class ExtensionService
{
    public static ExtensionService Shared { get; } = new();
    public const string BundleId = "com.hokit.app";
    public const int InputDevicePort = 9959;
    public const int AudioDevicePort = 9960;
    private readonly HdcService _hdc = HdcService.Shared;
    private TcpListener? _imeListener, _audioListener;
    private TcpClient? _imeClient, _audioClient;
    private NetworkStream? _imeStream;
    private CancellationTokenSource? _cts;
    private string _serial = "";
    private int _imeLocalPort, _audioLocalPort;
    private CancellationTokenSource? _audioPermissionCts;
    private int _audioStartAttempt;
    public bool IsInputConnected => _imeClient?.Connected == true;
    public bool IsAudioConnected => _audioClient?.Connected == true;
    public bool IsImeRunning => _imeListener != null;
    public bool IsAudioRunning => _audioListener != null;
    public event Action<ExtensionMessage>? InputMessage;
    public event Action<byte[], int, int, int>? AudioFrame; // pcm bytes, sampleRate, channels, bitDepth
    public event Action? StateChanged;
    public long AudioBytes { get; private set; }

    public bool IsHapPresent => File.Exists(ToolLocator.MobileHap);

    public async Task<(bool Installed, string Version)> CheckInstalledAsync(string serial)
    {
        // 直接取完整 bm dump：HarmonyOS 的 bm dump 前面会先出现若干空的 bundleName/versionName 字段，
        // 且带 grep 管道时输出不含 "com.hokit.app:" 标题行，旧逻辑会误判为未安装、版本为空。
        var r = await _hdc.ShellAsync(serial, $"bm dump -n {BundleId}", 12000);
        var output = (r.Output ?? "") + "\n" + (r.Error ?? "");
        bool installed = output.Contains(BundleId + ":")
            || Regex.IsMatch(output, "\"bundleName\"\\s*:\\s*\"" + Regex.Escape(BundleId) + "\"")
            || output.Contains("\"appId\": \"" + BundleId + "_");
        string version = "";
        if (installed)
        {
            var versions = Regex.Matches(output, "\"versionName\"\\s*:\\s*\"([^\"]*)\"")
                .Select(m => m.Groups[1].Value.Trim()).Where(v => v.Length > 0).ToList();
            if (versions.Count > 0) version = versions[^1];
            if (version == "")
            {
                var code = Regex.Match(output, "\"versionCode\"\\s*:\\s*(\\d+)");
                if (code.Success && code.Groups[1].Value != "0") version = "code " + code.Groups[1].Value;
            }
        }
        AppLog.Info("Extension", $"检测扩展应用 {BundleId}（{serial}）：installed={installed} version={(version == "" ? "—" : version)} dump长度={output.Length}");
        if (!installed && !string.IsNullOrWhiteSpace(r.Error))
            AppLog.Warn("Extension", "bm dump 返回：" + (r.Error.Length > 160 ? r.Error[..160] : r.Error));
        return (installed, version);
    }

    public async Task<string> InstallMobileAppAsync(string serial, Action<string>? progress = null)
    {
        if (!File.Exists(ToolLocator.MobileHap)) throw new Exception("随包移动端组件 hokit.hap 缺失");
        progress?.Invoke("正在安装 HoKit 移动端组件（约 25MB）…");
        var r = await _hdc.InstallAsync(serial, ToolLocator.MobileHap);
        if (!r.Success && !r.Output.Contains("success", StringComparison.OrdinalIgnoreCase)) throw new Exception("安装失败：" + (string.IsNullOrEmpty(r.Error) ? r.Output : r.Error));
        progress?.Invoke("安装完成");
        return r.Output;
    }

    public async Task<string> SwitchImeAsync(string serial, bool useCommand = true)
    {
        if (useCommand)
        {
            var cur = await _hdc.ShellAsync(serial, "ime -g", 8000);
            if (cur.Output.Contains(BundleId))
            {
                var set = await _hdc.ShellAsync(serial, $"ime -s {BundleId}", 8000);
                return "当前输入法已是 HoKit：" + set.Output.Trim();
            }
            await _hdc.ShellAsync(serial, $"ime -d {BundleId}", 8000);
            await _hdc.ShellAsync(serial, $"ime -e -f {BundleId}", 8000);
            var r = await _hdc.ShellAsync(serial, $"ime -s {BundleId}", 8000);
            return string.IsNullOrWhiteSpace(r.Combined) ? "已切换到 HoKit 输入法" : r.Combined.Trim();
        }
        return "请使用命令方式切换输入法";
    }

    public async Task StartInputServerAsync(string serial)
    {
        await StopInputServerAsync();
        _serial = serial;
        _cts ??= new CancellationTokenSource();
        _imeListener = new TcpListener(IPAddress.Loopback, 0); _imeListener.Start();
        _imeLocalPort = ((IPEndPoint)_imeListener.LocalEndpoint).Port;
        var rp = await _hdc.RportAsync(serial, InputDevicePort, _imeLocalPort);
        if (!rp.Success || (rp.Output + rp.Error).Contains("[Fail]", StringComparison.OrdinalIgnoreCase)) { _imeListener.Stop(); _imeListener = null; throw new Exception("rport 建立失败：" + (rp.Output + rp.Error).Trim()); }
        StateChanged?.Invoke();
        _ = Task.Run(() => AcceptImeAsync(_imeListener, _cts.Token));
    }

    private async Task AcceptImeAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _imeClient = client; _imeStream = client.GetStream();
                StateChanged?.Invoke();
                var stream = client.GetStream();
                var buf = new byte[8192]; var sb = new StringBuilder();
                try
                {
                    while (!ct.IsCancellationRequested && client.Connected)
                    {
                        int n = await stream.ReadAsync(buf, ct);
                        if (n <= 0) break;
                        sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                        string all = sb.ToString();
                        int idx;
                        while ((idx = all.IndexOf('\n')) >= 0)
                        {
                            var line = all[..idx].Trim(); all = all[(idx + 1)..];
                            if (line == "") continue;
                            try
                            {
                                var m = JsonSerializer.Deserialize<ExtensionMessage>(line, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                                if (m != null) InputMessage?.Invoke(m);
                            }
                            catch { }
                        }
                        sb.Clear(); sb.Append(all);
                    }
                }
                catch { }
                _imeClient = null; _imeStream = null;
                StateChanged?.Invoke();
            }
        }
        catch { }
    }

    public async Task SendInputMessageAsync(object message)
    {
        var stream = _imeStream;
        if (stream == null) throw new Exception("手机端输入法通道尚未连接，请先安装并启动 HoKit 移动端，然后切换输入法");
        var json = JsonSerializer.Serialize(message) + "\n";
        var bytes = Encoding.UTF8.GetBytes(json);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    public Task SendTextAsync(string text) => SendInputMessageAsync(new { type = "text", data = text });
    public Task SendCommandAsync(string command) => SendInputMessageAsync(new { type = "command", data = command });

    public async Task StopInputServerAsync()
    {
        try { _imeClient?.Close(); } catch { }
        _imeClient = null; _imeStream = null;
        try { _imeListener?.Stop(); } catch { }
        _imeListener = null;
        if (_imeLocalPort > 0 && _serial != "")
        {
            try { await _hdc.FportRemoveAsync(_serial, InputDevicePort, $"tcp:{_imeLocalPort}"); } catch { }
            _imeLocalPort = 0;
        }
        StateChanged?.Invoke();
    }

    public async Task StartAudioServerAsync(string serial)
    {
        await StopAudioServerAsync();
        _serial = serial;
        _cts ??= new CancellationTokenSource();
        _audioListener = new TcpListener(IPAddress.Loopback, 0); _audioListener.Start();
        _audioLocalPort = ((IPEndPoint)_audioListener.LocalEndpoint).Port;
        var rp = await _hdc.RportAsync(serial, AudioDevicePort, _audioLocalPort);
        if (!rp.Success || (rp.Output + rp.Error).Contains("[Fail]", StringComparison.OrdinalIgnoreCase)) { _audioListener.Stop(); _audioListener = null; throw new Exception("音频 rport 建立失败：" + (rp.Output + rp.Error).Trim()); }
        StateChanged?.Invoke();
        _ = Task.Run(() => AcceptAudioAsync(_audioListener, _cts.Token));
        // 拉起移动端音频采集 Ability
        var attempt = ++_audioStartAttempt;
        try { _audioPermissionCts?.Cancel(); } catch { }
        _audioPermissionCts = new CancellationTokenSource();
        AudioBytes = 0;
        var sr = await _hdc.ShellAsync(serial, $"aa start -a AudioCaptureAbility -b {BundleId} --pb start true", 10000);
        AppLog.Info("Audio", $"音频采集启动：{(sr.Output + sr.Error).Trim()}");
        var permToken = _audioPermissionCts.Token;
        _ = Task.Run(() => GrantAudioPermissionDialogAsync(serial, attempt, permToken));
    }

    /// <summary>系统录屏授权弹窗自动点「允许」：仅识别同一弹窗内的“屏幕隐私保护”选项与可用允许按钮。</summary>
    private async Task GrantAudioPermissionDialogAsync(string serial, int attempt, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 8000;
        while (!ct.IsCancellationRequested && Environment.TickCount64 < deadline && attempt == _audioStartAttempt && _audioClient == null)
        {
            try
            {
                var cmd = "uitest dumpLayout -p /data/local/tmp/hokit_audio_layout.json >/dev/null 2>&1 && cat /data/local/tmp/hokit_audio_layout.json";
                var r = await _hdc.ShellAsync(serial, cmd, 2800);
                if (ct.IsCancellationRequested || attempt != _audioStartAttempt || _audioClient != null) return;
                var center = FindAudioPermissionAllow(r.Output);
                if (center != null)
                {
                    var (x, y) = center.Value;
                    var tap = await _hdc.ShellAsync(serial, $"uinput -T -c {x} {y}", 2000);
                    AppLog.Info("Audio", $"录屏授权弹窗已自动点击“允许”({x},{y})：{(tap.Output + tap.Error).Trim()}");
                    await Task.Delay(350, ct);
                    if (_audioClient != null) { AppLog.Info("Audio", "手机音频采集已连接"); return; }
                }
            }
            catch { }
            try { await Task.Delay(220, ct); } catch { return; }
        }
        if (!ct.IsCancellationRequested && attempt == _audioStartAttempt && _audioClient == null)
            AppLog.Warn("Audio", "未能确认录屏授权弹窗，请在手机上点击“允许”");
    }

    private sealed class UiNode
    {
        public string Type = "", Text = "", Id = "";
        public bool Clickable, Enabled;
        public int X, Y, W, H;
        public List<UiNode> Children = new();
    }

    private static (int X, int Y)? FindAudioPermissionAllow(string layoutText)
    {
        try
        {
            var start = layoutText.IndexOf('{');
            if (start < 0) return null;
            using var doc = JsonDocument.Parse(layoutText[start..]);
            var root = ParseUiNode(doc.RootElement);
            var dialogs = new List<UiNode>();
            Walk(root, n => { if (n.Id == "CustomDialogContentComponent") dialogs.Add(n); });
            var buttons = new List<UiNode>();
            foreach (var dlg in dialogs)
            {
                bool hasPrivacyText = false, hasCheckbox = false;
                Walk(dlg, n => { if (n.Text.Contains("屏幕隐私保护")) hasPrivacyText = true; if (n.Type == "Checkbox") hasCheckbox = true; });
                if (!(hasPrivacyText && hasCheckbox)) continue;
                Walk(dlg, n => { if (n.Type == "Button" && n.Text == "允许" && n.Clickable && n.Enabled && n.W > 0 && n.H > 0) buttons.Add(n); });
            }
            var distinct = buttons.GroupBy(b => (b.X, b.Y, b.W, b.H)).Select(g => g.First()).ToList();
            if (distinct.Count != 1) return null;
            var b = distinct[0];
            return (b.X + b.W / 2, b.Y + b.H / 2);
        }
        catch { return null; }
    }

    private static void Walk(UiNode n, Action<UiNode> visit)
    {
        visit(n);
        foreach (var c in n.Children) Walk(c, visit);
    }

    private static UiNode ParseUiNode(JsonElement el)
    {
        var node = new UiNode();
        if (el.ValueKind != JsonValueKind.Object) return node;
        JsonElement attrs = el;
        if (el.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Object) attrs = a;
        string S(string name) => attrs.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
        bool B(string name) => attrs.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() == "true"));
        node.Type = S("type"); node.Text = S("text"); node.Id = S("id");
        node.Clickable = B("clickable"); node.Enabled = B("enabled");
        var bounds = S("bounds");
        var m = Regex.Match(bounds, @"\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\]");
        if (m.Success)
        {
            int l = int.Parse(m.Groups[1].Value), t = int.Parse(m.Groups[2].Value), r = int.Parse(m.Groups[3].Value), b = int.Parse(m.Groups[4].Value);
            if (r > l && b > t) { node.X = l; node.Y = t; node.W = r - l; node.H = b - t; }
        }
        if (el.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
            foreach (var c in ch.EnumerateArray()) node.Children.Add(ParseUiNode(c));
        return node;
    }

    private async Task AcceptAudioAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _audioClient = client;
                StateChanged?.Invoke();
                var stream = client.GetStream();
                int sampleRate = 48000, channels = 2, bitDepth = 16;
                try
                {
                    // 协议：先 16 字节 ASTR metadata，随后是连续的「4 字节小端长度 + PCM 载荷」包。
                    // 之前把长度前缀也当 PCM 播出去会造成巨大的爆音/噪音。
                    bool metaReady = false;
                    var acc = new MemoryStream(65536);
                    var buf = new byte[32768];
                    void Consume()
                    {
                        while (true)
                        {
                            var all = acc.GetBuffer();
                            int len = (int)acc.Length;
                            if (!metaReady)
                            {
                                if (len < 16) return;
                                uint magic = BitConverter.ToUInt32(all, 0);
                                if (magic != 0x52545341 && magic != 0x41535452)
                                {
                                    AppLog.Warn("Audio", $"音频流魔数无效：0x{magic:X8}");
                                    acc.SetLength(0); return;
                                }
                                int sr = BitConverter.ToInt32(all, 4), ch = BitConverter.ToInt32(all, 8), bd = BitConverter.ToInt32(all, 12);
                                if (sr >= 8000 && sr <= 192000) sampleRate = sr;
                                if (ch >= 1 && ch <= 8) channels = ch;
                                bitDepth = bd == 16 ? 16 : 16;
                                metaReady = true;
                                RemovePrefix(acc, 16);
                                AppLog.Info("Audio", $"收到音频元数据：{sampleRate}Hz / {channels}ch / {bitDepth}bit");
                                continue;
                            }
                            if (len < 4) return;
                            uint pktLen = BitConverter.ToUInt32(all, 0);
                            if (pktLen == 0 || pktLen > 1024 * 1024) { AppLog.Warn("Audio", $"异常音频包长度 {pktLen}，丢弃缓冲"); acc.SetLength(0); metaReady = false; return; }
                            if (len < 4 + (int)pktLen) return;
                            var payload = new byte[(int)pktLen];
                            Buffer.BlockCopy(all, 4, payload, 0, (int)pktLen);
                            RemovePrefix(acc, 4 + (int)pktLen);
                            AudioBytes += payload.Length;
                            AudioFrame?.Invoke(payload, sampleRate, channels, bitDepth);
                        }
                    }
                    while (!ct.IsCancellationRequested && client.Connected)
                    {
                        int n = await stream.ReadAsync(buf, ct);
                        if (n <= 0) break;
                        acc.Write(buf, 0, n);
                        Consume();
                    }
                }
                catch (Exception ex) { AppLog.Warn("Audio", "音频接收中断：" + ex.Message); }
                _audioClient = null;
                StateChanged?.Invoke();
            }
        }
        catch { }
    }

    private static void RemovePrefix(MemoryStream ms, int count)
    {
        int len = (int)ms.Length;
        if (count >= len) { ms.SetLength(0); return; }
        var all = ms.GetBuffer();
        Buffer.BlockCopy(all, count, all, 0, len - count);
        ms.SetLength(len - count);
        ms.Position = ms.Length;
    }

    private static async Task<bool> ReadExactAsync(NetworkStream s, byte[] buf, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(got, count - got), ct);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    public async Task StopAudioServerAsync()
    {
        ++_audioStartAttempt;
        try { _audioPermissionCts?.Cancel(); } catch { }
        _audioPermissionCts = null;
        bool capturing = _audioClient != null;
        try { _audioClient?.Close(); } catch { }
        _audioClient = null;
        try { _audioListener?.Stop(); } catch { }
        _audioListener = null;
        if (_audioLocalPort > 0 && _serial != "")
        {
            try
            {
                if (capturing || await IsPhoneAudioAbilityAliveAsync(_serial))
                    await _hdc.ShellAsync(_serial, $"aa start -a AudioCaptureAbility -b {BundleId} --pb start false", 6000);
            }
            catch { }
            try { await _hdc.FportRemoveAsync(_serial, AudioDevicePort, $"tcp:{_audioLocalPort}"); } catch { }
            _audioLocalPort = 0;
        }
        StateChanged?.Invoke();
    }

    private async Task<bool> IsPhoneAudioAbilityAliveAsync(string serial)
    {
        try
        {
            var r = await _hdc.ShellAsync(serial, "aa dump -l", 3000);
            var text = r.Output ?? "";
            bool present = text.Split('\n').Any(line => line.Contains("com.hokit.app") && line.Contains("AudioCaptureAbility"));
            if (present) return true;
            if (Regex.IsMatch(text, "current mission lists", RegexOptions.IgnoreCase)) return false;
            return true;
        }
        catch { return true; }
    }

    public async Task DisconnectAsync()
    {
        await StopInputServerAsync();
        await StopAudioServerAsync();
        try { _cts?.Cancel(); } catch { }
        _cts = null;
    }
}