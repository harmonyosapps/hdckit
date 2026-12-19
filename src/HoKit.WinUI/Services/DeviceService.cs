using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

public sealed class DeviceService
{
    public static DeviceService Shared { get; } = new();
    private readonly HdcService _hdc = HdcService.Shared;
    private readonly Dictionary<string, DeviceDetails> _detailsCache = new();
    private CancellationTokenSource? _cts;
    public ObservableCollection<DeviceItem> Devices { get; } = new();
    public string HdcVersion { get; private set; } = "";
    public string LastError { get; private set; } = "";
    public event Action? Changed;
    public event Action<DeviceItem>? DeviceDetailsUpdated;
    public bool IsScanning { get; private set; }
    private int _refreshLock;
    private readonly ConcurrentDictionary<string, byte> _detecting = new();

    public void Start()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        Task.Run(async () =>
        {
            var v = await _hdc.GetVersionStringAsync();
            if (!string.IsNullOrEmpty(v)) { HdcVersion = "v" + v.TrimStart('v', 'V'); }
            while (!ct.IsCancellationRequested)
            {
                try { await RefreshAsync(false, ct); } catch { }
                try { await Task.Delay(2500, ct); } catch { break; }
            }
        });
    }

    public void Stop() { _cts?.Cancel(); }

    public async Task RefreshAsync(bool forceDetails = false, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _refreshLock, 1) == 1) return;
        try
        {
            IsScanning = true;
            var r = await _hdc.ListTargetsAsync();
            LastError = r.Success ? "" : r.Combined;
            var targets = HdcParsing.ParseTargets(r.Output);
            var online = targets.Where(t => t.State is "connected" or "connecting" or "unknown").ToList();
            var seen = new HashSet<string>();
            foreach (var t in online)
            {
                seen.Add(t.Serial);
                var existing = Devices.FirstOrDefault(d => d.Serial == t.Serial);
                if (existing == null)
                {
                    var item = new DeviceItem { Serial = t.Serial, State = t.State, IsDetecting = true };
                    if (_detailsCache.TryGetValue(t.Serial, out var cached)) { item.Details = cached; item.IsDetecting = false; }
                    Devices.Add(item);
                    Changed?.Invoke();
                    if (!_detailsCache.ContainsKey(t.Serial) || forceDetails) _ = DetectDeviceAsync(item);
                    else _ = RefreshDeviceDetailsAsync(item);
                }
                else
                {
                    existing.State = t.State;
                    if (forceDetails) _ = DetectDeviceAsync(existing);
                }
            }
            for (int i = Devices.Count - 1; i >= 0; i--)
            {
                if (!seen.Contains(Devices[i].Serial)) { Devices.RemoveAt(i); Changed?.Invoke(); }
            }
            Changed?.Invoke();
        }
        finally { IsScanning = false; Interlocked.Exchange(ref _refreshLock, 0); }
    }

    private async Task DetectDeviceAsync(DeviceItem item)
    {
        if (!_detecting.TryAdd(item.Serial, 0)) return;
        try
        {
            item.IsDetecting = true;
            item.DetectError = null;
            Changed?.Invoke();
            var details = await CollectDetailsAsync(item.Serial);
            _detailsCache[item.Serial] = details;
            item.Details = details;
            item.IsDetecting = false;
            item.DetectError = null;
            DeviceDetailsUpdated?.Invoke(item);
        }
        catch (Exception ex)
        {
            item.IsDetecting = false;
            item.DetectError = ex.Message;
        }
        finally { _detecting.TryRemove(item.Serial, out _); }
        Changed?.Invoke();
    }

    private async Task RefreshDeviceDetailsAsync(DeviceItem item)
    {
        try
        {
            var old = item.Details;
            var details = await CollectDetailsAsync(item.Serial);
            // 保留上次完整解析到的折叠屏两态信息
            details.IsFoldable = details.IsFoldable || old.IsFoldable;
            _detailsCache[item.Serial] = details;
            item.Details = details;
            DeviceDetailsUpdated?.Invoke(item);
            Changed?.Invoke();
        }
        catch { }
    }

    public void InvalidateCache(string? serial = null)
    {
        if (serial == null) _detailsCache.Clear(); else _detailsCache.Remove(serial);
    }

    public static string BuildDeviceInfoCommand()
    {
        string EchoMarker(string m) => $"echo __{m}__";
        var fileSections = new (string Marker, string Cmd)[]
        {
            ("name", "param get const.product.name"), ("model", "param get const.product.model"),
            ("swver", "param get const.product.software.version"), ("abi", "param get const.product.cpu.abilist"),
            ("devtype", "param get const.product.devicetype"), ("apiver", "param get const.ohos.apiversion"),
            ("uitest", "uitest --version"), ("wifi", "ifconfig wlan0")
        };
        var streamSections = new (string Marker, string Cmd)[]
        {
            ("battery", "hidumper -s BatteryService -a \"-i\""),
            ("display", "hidumper -s DisplayManagerService -a \"-a\""),
            ("udid", "bm get -u")
        };
        var background = string.Join(" ", fileSections.Select(s => $"{s.Cmd} > \"$d/{s.Marker}\" 2>/dev/null &"));
        var foreground = string.Join("; ", streamSections.Select(s => $"{EchoMarker(s.Marker)}; {s.Cmd}"));
        var collect = $"for m in {string.Join(" ", fileSections.Select(s => s.Marker))}; do echo \"__${{m}}__\"; cat \"$d/$m\" 2>/dev/null; done";
        var parallel = $"{background} {foreground}; wait; {collect}; echo __end__; rm -rf \"$d\"";
        var serial = string.Join("; ", streamSections.Concat(fileSections).Select(s => $"{EchoMarker(s.Marker)}; {s.Cmd}")) + "; echo __end__";
        return $"d=/data/local/tmp/hokit_info_$$; if mkdir -p \"$d\" 2>/dev/null; then {parallel}; else {serial}; fi";
    }

    public async Task<DeviceDetails> CollectDetailsAsync(string serial)
    {
        var cmd = BuildDeviceInfoCommand();
        var r = await _hdc.ShellAsync(serial, cmd, 25000);
        var sections = SplitSections(r.Output);
        var d = new DeviceDetails();
        var name = Pick(sections, "name"); if (name.StartsWith("HUAWEI ")) name = name[7..]; if (name != "") d.Name = name;
        var model = Pick(sections, "model"); if (model != "") d.Model = model;
        var sw = Pick(sections, "swver"); if (sw != "") { d.SoftwareVersion = sw; var v = sw; var bi = v.IndexOf('('); if (bi >= 0) v = v[..bi].Trim(); var m = Regex.Match(v, @"\d+\.\d+\.\d+\.\d+"); d.OsVersion = m.Success ? m.Value : v; }
        var abi = Pick(sections, "abi"); if (abi != "") d.AbiType = abi == "default" ? "arm64-v8a" : abi;
        var devtype = Pick(sections, "devtype");
        if (devtype != "") { d.DeviceType = devtype switch { "phone" => "手机", "tablet" => "平板", "tv" => "电视", "watch" => "手表", "default" => "开源鸿蒙", _ => devtype }; d.IsOpenHarmony = devtype == "default"; }
        var api = Pick(sections, "apiver"); if (api != "") d.ApiVersion = api;
        var uitest = Pick(sections, "uitest") is { Length: > 0 } uv ? uv : "未知";
        d.UiTestVersion = uitest;
        // 设备同时支持协议 1 / 协议 2 时优先标记为协议 2：从 uitest 版本输出中提取最完整的语义版本号
        // （即使输出带前缀/多行也能正确识别），高于 6.0.2.1 即支持 v2。
        string bestUitest = "";
        foreach (Match vm in Regex.Matches(uitest, @"\d+(?:\.\d+)+"))
            if (bestUitest == "" || CompareVersion(vm.Value, bestUitest) > 0) bestUitest = vm.Value;
        d.ProtocolVersion = bestUitest != "" && CompareVersion(bestUitest, "6.0.2.1") > 0 ? 2 : 1;
        d.SupportScreencast = bestUitest != "" && CompareVersion(bestUitest, "4.1.4.0") >= 0;
        sections.TryGetValue("battery", out var bat);
        var bm = Regex.Match(bat ?? "", @"capacity:\s*(\d+)");
        d.BatteryLevel = bm.Success && int.TryParse(bm.Groups[1].Value, out var lv) ? lv : 100;
        sections.TryGetValue("display", out var disp);
        ParseDisplay(disp ?? "", d);
        sections.TryGetValue("udid", out var udid);
        var um = Regex.Match(udid ?? "", @"[A-Fa-f0-9]{64}");
        d.Udid = um.Success ? um.Value.ToUpperInvariant() : "";
        sections.TryGetValue("wifi", out var wifi);
        var wm = Regex.Match(wifi ?? "", @"inet addr:(\d+\.\d+\.\d+\.\d+)");
        if (wm.Success && !wm.Groups[1].Value.StartsWith("127.")) d.WifiIpAddress = wm.Groups[1].Value;
        return d;
    }

    private static Dictionary<string, string> SplitSections(string output)
    {
        var markers = new HashSet<string> { "name", "model", "swver", "abi", "devtype", "apiver", "uitest", "wifi", "battery", "display", "udid", "end" };
        var result = new Dictionary<string, string>();
        string? cur = null; var sb = new StringBuilder();
        void Flush() { if (cur != null && markers.Contains(cur)) result[cur] = sb.ToString(); }
        foreach (var line in output.Split('\n'))
        {
            var m = Regex.Match(line.Trim(), @"^__(\w+)__$");
            if (m.Success && markers.Contains(m.Groups[1].Value)) { Flush(); cur = m.Groups[1].Value; sb.Clear(); continue; }
            if (cur != null) { sb.AppendLine(line.TrimEnd('\r')); }
        }
        Flush();
        return result;
    }

    private static string Pick(Dictionary<string, string> sections, string key)
    {
        if (!sections.TryGetValue(key, out var sec)) return "";
        foreach (var raw in sec.Split('\n'))
        {
            var t = raw.Trim(); if (t == "") continue;
            var low = t.ToLowerInvariant();
            if (low.Contains("not found") || low.Contains("fail") || low.Contains("error")) continue;
            if (low.StartsWith("param get ") || low.StartsWith("echo ")) continue;
            return t;
        }
        return "";
    }

    public static int CompareVersion(string a, string b)
    {
        var pa = a.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        var pb = b.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        int len = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < len; i++)
        {
            int va = i < pa.Length ? pa[i] : 0, vb = i < pb.Length ? pb[i] : 0;
            if (va > vb) return 1; if (va < vb) return -1;
        }
        return 0;
    }

    private static void ParseDisplay(string output, DeviceDetails d)
    {
        string? fold = null;
        foreach (var pat in new[] { @"^[\t ]*FoldStatus:[\t ]*(\w+)", @"^[\t ]*DisplayFoldStatus:[\t ]*(\w+)" })
        {
            var m = Regex.Match(output, pat, RegexOptions.Multiline);
            if (m.Success) { var s = m.Groups[1].Value == "EXPAND" ? "EXPANDED" : m.Groups[1].Value; if (s is "FOLDED" or "EXPANDED" or "HALF_FOLDED") { fold = s; break; } }
        }
        var secM = Regex.Match(output, @"\[DISPLAY INFO\]([\s\S]*?)(?=\n[\t ]*(?:\[|---)|$)");
        if (secM.Success)
        {
            var w = Regex.Match(secM.Groups[1].Value, @"^[\t ]*Width:[\t ]*(\d+)", RegexOptions.Multiline);
            var h = Regex.Match(secM.Groups[1].Value, @"^[\t ]*Height:[\t ]*(\d+)", RegexOptions.Multiline);
            if (w.Success && h.Success) { d.ScreenWidth = int.Parse(w.Groups[1].Value); d.ScreenHeight = int.Parse(h.Groups[1].Value); }
        }
        var bm = Regex.Match(output, @"^[\t ]*Bounds<L,T,W,H>:[\t ]*\d+,[\t ]*\d+,[\t ]*(\d+),[\t ]*(\d+)", RegexOptions.Multiline);
        if ((d.ScreenWidth == 0 || d.ScreenHeight == 0) && bm.Success)
        {
            d.ScreenWidth = int.Parse(bm.Groups[1].Value); d.ScreenHeight = int.Parse(bm.Groups[2].Value);
        }
        if (fold != null)
        {
            d.IsFoldable = true; d.FoldStatus = fold;
            if (d.ScreenWidth == 0 && bm.Success) { d.ScreenWidth = int.Parse(bm.Groups[1].Value); d.ScreenHeight = int.Parse(bm.Groups[2].Value); }
        }
    }

    public async Task<List<InstalledApp>> GetInstalledAppsAsync(string serial, bool includeSystem = false)
    {
        var result = new List<InstalledApp>();
        var dump = await _hdc.ShellAsync(serial, "bm dump -a -l", 25000);
        string output = dump.Output;
        var parsed = new List<(string Bundle, string Label)>();
        int arrStart = output.IndexOf('[');
        if (arrStart >= 0)
        {
            int arrEnd = output.LastIndexOf(']');
            if (arrEnd > arrStart)
            {
                try
                {
                    using var doc = JsonDocument.Parse(output[arrStart..(arrEnd + 1)]);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            string b = el.TryGetProperty("bundleName", out var bp) ? bp.GetString() ?? "" : "";
                            string l = el.TryGetProperty("label", out var lp) ? lp.GetString() ?? "" : "";
                            if (b != "") parsed.Add((b, string.IsNullOrWhiteSpace(l) ? b : l));
                        }
                    }
                }
                catch { }
            }
        }
        if (parsed.Count == 0)
        {
            var plain = await _hdc.ShellAsync(serial, "bm dump -a", 25000);
            foreach (var line in plain.Output.Split('\n'))
            {
                var t = line.Trim();
                if (t == "" || t.StartsWith("ID:") || t.StartsWith("[") || t.Contains("error") || t.Contains("Error")) continue;
                if (Regex.IsMatch(t, @"^[A-Za-z0-9_.]+$")) parsed.Add((t, t));
            }
        }
        var runningNames = new HashSet<string>();
        var ps = await _hdc.ShellAsync(serial, "ps -ef", 12000);
        foreach (var line in ps.Output.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            runningNames.Add(parts[^1]);
            if (parts.Length >= 2) runningNames.Add(parts[1]);
        }
        var prefixes = new[] { "com.huawei.", "com.ohos.", "ohos." };
        var seen = new HashSet<string>();
        foreach (var (b, l) in parsed)
        {
            if (!seen.Add(b)) continue;
            bool isSystem = prefixes.Any(p => b.StartsWith(p));
            if (!includeSystem && isSystem) continue;
            var app = new InstalledApp { BundleName = b, Label = l, IsSystem = isSystem };
            var run = runningNames.FirstOrDefault(n => n == b || n.StartsWith(b + ":"));
            if (run != null) { app.IsRunning = true; }
            result.Add(app);
        }
        return result.OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<List<(int Pid, string Name)>> GetProcessesAsync(string serial)
    {
        var res = new List<(int, string)>();
        var ps = await _hdc.ShellAsync(serial, "ps -ef", 12000);
        foreach (var line in ps.Output.Split('\n'))
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 8 && int.TryParse(p[1], out var pid)) res.Add((pid, p[^1]));
            else if (p.Length >= 2 && int.TryParse(p[1], out var pid2)) res.Add((pid2, p[^1]));
        }
        return res;
    }
}