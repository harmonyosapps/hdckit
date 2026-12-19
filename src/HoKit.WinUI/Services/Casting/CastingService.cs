using System.Collections.Concurrent;
using System.Text.Json;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services.Casting;

namespace HoKit.WinUI.Services;

public sealed class CastSession
{
    public string Serial { get; }
    public string DeviceName { get; set; }
    public CastOptions Options { get; }
    public DeviceDetails Details { get; }
    public UitestClient Uitest { get; }
    private JpegCastSession? _jpeg;
    private H264CastSession? _h264;
    public bool IsH264 => Options.Mode == "h264";
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps => IsH264 ? _h264?.Fps ?? 0 : _jpeg?.Fps ?? 0;
    public long Frames => IsH264 ? _h264?.Frames ?? 0 : _jpeg?.Frames ?? 0;
    public long Bytes => IsH264 ? _h264?.Bytes ?? 0 : 0;
    public string State { get; set; } = "idle";
    public byte[]? LastJpeg { get; private set; }
    public int LastJpegWidth { get; private set; }
    public int LastJpegHeight { get; private set; }
    private readonly List<byte[]> _h264Startup = new();
    private long _h264StartupBytes;
    private bool _h264StartupTaken;
    public byte[][] TakeH264StartupPackets()
    {
        lock (_h264Startup) { _h264StartupTaken = true; var arr = _h264Startup.ToArray(); _h264Startup.Clear(); return arr; }
    }
    public string SoName { get; internal set; } = "";
    public bool IsStarted { get; internal set; }
    public event Action<byte[], int, int>? JpegFrame;   // jpeg bytes, width, height
    public event Action<byte[]>? H264Data;
    public event Action? DataDisconnected;
    public event Action<string>? StateChanged;

    public CastSession(string serial, string deviceName, DeviceDetails details, CastOptions opt)
    {
        Serial = serial; DeviceName = deviceName; Details = details; Options = opt;
        Uitest = new UitestClient(serial, details);
    }

    public async Task StartAsync(Action<string>? progress = null)
    {
        var caps = CapabilityService.Current;
        Options.FrameRate = Math.Clamp(Options.FrameRate, 1, caps.MaxFps);
        Options.BitrateMbps = (int)Math.Min(Options.BitrateMbps, caps.MaxBitrate / 1_000_000);
        Options.Scale = Math.Clamp(Options.Scale, 0.1, caps.MaxScale);
        if (IsH264)
        {
            // 必须先在 scrcpy 扩展之前拉起纯 UITest 守护进程：后启动纯 daemon 会替换同名 singleness 扩展并导致视频流被终止。
            try { progress?.Invoke("正在准备触控与按键控制…"); await Uitest.EnsureDaemonAsync(null); } catch (Exception ex) { AppLog.Warn("CastSession", "控制组件准备失败：" + ex.Message); }
            _h264 = new H264CastSession(Serial, Details);
            _h264.Data += d =>
            {
                lock (_h264Startup)
                {
                    if (!_h264StartupTaken)
                    {
                        _h264Startup.Add(d); _h264StartupBytes += d.Length;
                        if (_h264StartupBytes > 8_000_000) { _h264StartupTaken = true; _h264Startup.Clear(); }
                    }
                }
                H264Data?.Invoke(d);
            };
            _h264.Disconnected += () => { if (IsStarted) { State = "disconnected"; DataDisconnected?.Invoke(); StateChanged?.Invoke(State); } };
            _h264.StateChanged += s => { State = s; StateChanged?.Invoke(s); };
            await _h264.StartAsync(Options, progress);
            SoName = _h264.CurrentSoName;
        }
        else
        {
            _jpeg = new JpegCastSession(Uitest);
            _jpeg.Frame += (jpeg, w, h) =>
            {
                if (w > 0 && h > 0) { Width = w; Height = h; }
                LastJpeg = jpeg; LastJpegWidth = w > 0 ? w : Width; LastJpegHeight = h > 0 ? h : Height;
                JpegFrame?.Invoke(jpeg, w > 0 ? w : Width, h > 0 ? h : Height);
            };
            _jpeg.Disconnected += () => { if (IsStarted) { State = "disconnected"; DataDisconnected?.Invoke(); StateChanged?.Invoke(State); } };
            _jpeg.StateChanged += s => StateChanged?.Invoke(s);
            await _jpeg.StartAsync(Options.Scale, progress);
        }
        IsStarted = true;
        State = "streaming";
        StateChanged?.Invoke(State);
    }

    public Task TouchAsync(int x, int y, string action) => Uitest.TouchAsync(x, y, action);
    public Task GestureAsync(string api, double x, double y) => Uitest.GestureAsync(api, x, y);
    public Task KeyAsync(int keyCode) => Uitest.KeyAsync(keyCode);
    public Task CombineKeysAsync(int[] keys) => Uitest.CombineKeysAsync(keys);
    public Task InputTextAsync(string text) => Uitest.InputTextAsync(text);
    public Task RotateAsync(int rotation) => Uitest.RotateAsync(rotation);
    public Task<string?> CaptureLayoutAsync(int timeoutMs = 5000) => Uitest.CaptureLayoutJsonAsync(timeoutMs);
    public Task<bool> RequestIdrAsync() => _h264?.RequestIdrAsync() ?? Task.FromResult(false);
    public H264CastSession? H264 => _h264;

    public async Task StopAsync()
    {
        IsStarted = false;
        State = "stopped";
        try { if (_jpeg != null) await _jpeg.StopAsync(); } catch { }
        try { if (_h264 != null) await _h264.StopAsync(); } catch { }
        try { await Uitest.DisposeAsync(); } catch { }
        StateChanged?.Invoke(State);
    }
}

public sealed class CastingService
{
    public static CastingService Shared { get; } = new();
    private readonly ConcurrentDictionary<string, CastSession> _sessions = new();
    public int ActiveCount => _sessions.Count;
    public event Action? SessionsChanged;
    public IEnumerable<CastSession> Sessions => _sessions.Values;
    public bool TryGetSession(string serial, out CastSession? session) => _sessions.TryGetValue(serial, out session);

    public async Task<CastSession> StartAsync(DeviceItem device, CastOptions opt, Action<string>? progress = null)
    {
        if (_sessions.TryGetValue(device.Serial, out var existing))
        {
            if (existing.IsStarted) return existing;
            _sessions.TryRemove(device.Serial, out _);
            try { await existing.StopAsync(); } catch { }
        }
        var caps = CapabilityService.Current;
        if (_sessions.Count >= caps.MaxSessions) throw new Exception($"已达到投屏会话上限（{caps.MaxSessions}）");
        var details = device.Details;
        if (string.IsNullOrEmpty(details.Model) || details.Model == "Unknown" || details.ProtocolVersion == 0)
        {
            progress?.Invoke("正在读取设备信息…");
            details = await DeviceService.Shared.CollectDetailsAsync(device.Serial);
            device.Details = details;
        }
        var session = new CastSession(device.Serial, device.DisplayName, details, opt);
        _sessions[device.Serial] = session;
        SessionsChanged?.Invoke();
        try
        {
            await session.StartAsync(progress);
            return session;
        }
        catch
        {
            _sessions.TryRemove(device.Serial, out _);
            try { await session.StopAsync(); } catch { }
            SessionsChanged?.Invoke();
            throw;
        }
    }

    public async Task StopAsync(string serial)
    {
        if (_sessions.TryRemove(serial, out var session))
        {
            await session.StopAsync();
            SessionsChanged?.Invoke();
        }
    }

    public void Shutdown()
    {
        foreach (var s in _sessions.Values) { try { s.StopAsync().Wait(1500); } catch { } }
        _sessions.Clear();
    }

    public static CastOptions DefaultOptions(DeviceItem device)
    {
        var s = SettingsService.Current.Settings;
        CastOptions opt;
        if (s.CastingConfigs.TryGetValue(device.Serial, out var saved)) opt = new CastOptions
        {
            Mode = saved.Mode, ScreenId = saved.ScreenId, FrameRate = saved.FrameRate, BitrateMbps = saved.BitrateMbps, Scale = saved.Scale, ScrcpySoVersion = saved.ScrcpySoVersion
        };
        else opt = new CastOptions { Mode = s.Casting.DefaultMode, FrameRate = CapabilityService.Current.MaxFps, BitrateMbps = (int)(CapabilityService.Current.MaxBitrate / 1_000_000), Scale = 1.0, ScrcpySoVersion = s.Casting.ScrcpySoVersion };
        opt.FrameRate = Math.Clamp(opt.FrameRate, 1, CapabilityService.Current.MaxFps);
        opt.BitrateMbps = Math.Clamp(opt.BitrateMbps, 1, (int)(CapabilityService.Current.MaxBitrate / 1_000_000));
        opt.Scale = Math.Clamp(opt.Scale, 0.1, 1.0);
        return opt;
    }

    public static void SaveOptions(string serial, CastOptions opt)
    {
        SettingsService.Current.Update(s => { s.CastingConfigs[serial] = opt; });
    }
}

public sealed class LayoutNode
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Text { get; set; } = "";
    public string Bounds { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string Attributes { get; set; } = "";
    public List<LayoutNode> Children { get; set; } = new();
}

public static class LayoutParser
{
    public static List<LayoutNode> Parse(string? json, out int screenW, out int screenH)
    {
        screenW = 0; screenH = 0;
        var roots = new List<LayoutNode>();
        if (string.IsNullOrWhiteSpace(json)) return roots;
        try
        {
            var start = json.IndexOf('{'); var end = json.LastIndexOf('}');
            if (start < 0 || end <= start) return roots;
            using var doc = JsonDocument.Parse(json[start..(end + 1)]);
            var root = doc.RootElement;
            JsonElement tree = root;
            if (root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object) root = r;
            if (root.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
            {
                ParseBounds(attrs, out _, out _, out screenW, out screenH);
            }
            if (root.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in ch.EnumerateArray()) { var n = ParseNode(c); if (n != null) roots.Add(n); }
            }
            if (roots.Count == 0) { var n = ParseNode(root); if (n != null) roots.Add(n); }
            if (screenW == 0) { screenW = Math.Max(1, roots.SelectMany(Flatten).Select(n => n.X + n.Width).DefaultIfEmpty(1080).Max()); screenH = Math.Max(1, roots.SelectMany(Flatten).Select(n => n.Y + n.Height).DefaultIfEmpty(2340).Max()); }
        }
        catch (Exception ex) { AppLog.Warn("LayoutParser", "解析失败：" + ex.Message); }
        return roots;
    }

    private static IEnumerable<LayoutNode> Flatten(LayoutNode n)
    {
        yield return n;
        foreach (var c in n.Children) foreach (var x in Flatten(c)) yield return x;
    }

    private static LayoutNode? ParseNode(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var n = new LayoutNode();
        if (el.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Object)
        {
            n.Id = GetStr(a, "id"); n.Type = GetStr(a, "type"); n.Text = GetStr(a, "text");
            n.Bounds = GetStr(a, "bounds");
            ParseBounds(a, out int bx, out int by, out int bw, out int bh); n.X = bx; n.Y = by; n.Width = bw; n.Height = bh;
            var sb = new List<string>();
            foreach (var p in a.EnumerateObject())
            {
                if (p.Name is "id" or "type" or "text" or "bounds" or "accessibilityId" or "key") continue;
                sb.Add($"{p.Name}={p.Value}");
            }
            n.Attributes = string.Join("  ", sb.Take(12));
        }
        if (el.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in ch.EnumerateArray()) { var cn = ParseNode(c); if (cn != null) n.Children.Add(cn); }
        }
        return n;
    }

    private static string GetStr(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString();
    }

    private static void ParseBounds(JsonElement a, out int x, out int y, out int w, out int h)
    {
        x = y = w = h = 0;
        if (!a.TryGetProperty("bounds", out var b)) return;
        int[] vals;
        if (b.ValueKind == JsonValueKind.Array) vals = b.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0).ToArray();
        else if (b.ValueKind == JsonValueKind.Object) vals = new[] { "#x".Length > 0 ? GetInt(b, "left") : 0, GetInt(b, "top"), GetInt(b, "right") - GetInt(b, "left"), GetInt(b, "bottom") - GetInt(b, "top") };
        else if (b.ValueKind == JsonValueKind.String)
        {
            var nums = System.Text.RegularExpressions.Regex.Matches(b.GetString() ?? "", @"-?\d+").Select(m => int.TryParse(m.Value, out var n) ? n : 0).ToArray();
            vals = nums;
        }
        else return;
        if (vals.Length >= 4)
        {
            if (b.ValueKind == JsonValueKind.Object) { x = vals[0]; y = vals[1]; w = vals[2]; h = vals[3]; }
            else
            {
                // [left, top, right, bottom] 或 [x, y, w, h]：UITest 的 bounds 为 [left,top][right,bottom]
                x = vals[0]; y = vals[1]; w = Math.Max(0, vals[2] - vals[0]); h = Math.Max(0, vals[3] - vals[1]);
                if (w == 0 || h == 0) { w = vals[2]; h = vals[3]; }
            }
        }
    }
    private static int GetInt(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}