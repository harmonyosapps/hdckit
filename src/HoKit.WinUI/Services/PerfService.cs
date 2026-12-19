using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

public sealed class PerfService
{
    public static PerfService Shared { get; } = new();
    public bool IsRunning { get; private set; }
    public string Serial { get; private set; } = "";
    public string BundleName { get; private set; } = "";
    public int Pid { get; private set; }
    public int IntervalMs { get; private set; } = 1000;
    public event Action<PerfSample>? Sampled;
    public event Action<string>? StatusChanged;
    private CancellationTokenSource? _cts;
    private long _prevTotal = 0, _prevIdle = 0, _prevProcTicks = 0;
    private long _prevRx = 0, _prevTx = 0;
    private DateTime _prevTime = DateTime.UtcNow;
    private DateTime _startTime = DateTime.UtcNow;
    private int _cores = 8;
    private int _refreshTick;

    public async Task StartAsync(string serial, string bundleName, int intervalMs = 1000)
    {
        await StopAsync();
        Serial = serial; BundleName = bundleName; IntervalMs = Math.Clamp(intervalMs, 200, 5000);
        _cts = new CancellationTokenSource();
        IsRunning = true; _startTime = DateTime.UtcNow; _prevTime = DateTime.UtcNow;
        _prevTotal = _prevIdle = _prevProcTicks = 0; _prevRx = _prevTx = 0; Pid = 0;
        var ct = _cts.Token;
        StatusChanged?.Invoke("starting");
        _ = Task.Run(async () =>
        {
            var coresR = await HdcService.Shared.ShellAsync(serial, "grep -c ^processor /proc/cpuinfo", 8000, ct);
            if (int.TryParse(coresR.Output.Trim(), out var c) && c > 0) _cores = c;
            while (!ct.IsCancellationRequested)
            {
                try { await SampleOnceAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { AppLog.Warn("Perf", "采样失败：" + ex.Message); }
                try { await Task.Delay(IntervalMs, ct); } catch { break; }
            }
        });
    }

    public async Task StopAsync()
    {
        var cts = _cts; _cts = null;
        IsRunning = false;
        try { cts?.Cancel(); } catch { }
        StatusChanged?.Invoke("stopped");
        await Task.CompletedTask;
    }

    private async Task SampleOnceAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(Serial)) return;
        // 定期重新解析 PID
        if (Pid == 0 || _refreshTick++ % 5 == 0)
        {
            if (!string.IsNullOrWhiteSpace(BundleName))
            {
                var pr = await HdcService.Shared.ShellAsync(Serial, $"pidof {BundleName}", 6000, ct);
                var p = pr.Output.Split(new[] { ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(x => int.TryParse(x, out _));
                Pid = int.TryParse(p, out var pid) ? pid : 0;
            }
        }
        var cmd = "cat /proc/stat | head -1; cat /proc/net/dev; hidumper -s BatteryService -a \"-i\" 2>/dev/null | grep -E 'capacity|temperature|voltage|current' ";
        if (Pid > 0)
            cmd += $"; echo __PROC__; cat /proc/{Pid}/stat 2>/dev/null; grep -E 'VmRSS|VmHWM' /proc/{Pid}/status 2>/dev/null; grep -E '^Pss:' /proc/{Pid}/smaps_rollup 2>/dev/null";
        else if (!string.IsNullOrWhiteSpace(BundleName))
            cmd += $"; echo __PROC__; ps -ef | grep {BundleName} | grep -v grep";
        var r = await HdcService.Shared.ShellAsync(Serial, cmd, 8000, ct);
        if (!r.Success && string.IsNullOrWhiteSpace(r.Output)) { StatusChanged?.Invoke("device disconnected"); return; }
        var sample = new PerfSample { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TimeSeconds = (DateTime.UtcNow - _startTime).TotalSeconds };
        var now = DateTime.UtcNow;
        double dt = Math.Max(0.1, (now - _prevTime).TotalSeconds);
        var lines = r.Output.Split('\n').Select(l => l.Trim()).ToList();
        // CPU 总体
        var statLine = lines.FirstOrDefault(l => l.StartsWith("cpu "));
        if (statLine != null)
        {
            var nums = statLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(x => long.TryParse(x, out var n) ? n : 0).ToArray();
            if (nums.Length >= 4)
            {
                long idle = nums[3] + (nums.Length > 4 ? nums[4] : 0);
                long total = nums.Sum();
                if (_prevTotal > 0)
                {
                    long dTotal = total - _prevTotal, dIdle = idle - _prevIdle;
                    double usage = dTotal > 0 ? (1.0 - (double)dIdle / dTotal) * 100.0 : 0;
                    // 进程 CPU
                    double appCpu = 0;
                    var procLine = lines.SkipWhile(l => !l.StartsWith("__PROC__")).Skip(1).FirstOrDefault(l => l.EndsWith(")") == false && l.Contains('('));
                    if (procLine != null)
                    {
                        var rp = procLine.LastIndexOf(')');
                        if (rp > 0)
                        {
                            var rest = procLine[(rp + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (rest.Length > 12 && long.TryParse(rest[11], out var ut) && long.TryParse(rest[12], out var st))
                            {
                                long ticks = ut + st;
                                if (_prevProcTicks > 0)
                                {
                                    // CLK_TCK 通常 100
                                    appCpu = Math.Clamp((ticks - _prevProcTicks) / 100.0 / dt * 100.0, 0, _cores * 100.0);
                                }
                                _prevProcTicks = ticks;
                            }
                        }
                    }
                    if (Pid == 0) appCpu = usage;
                    sample.CpuAppPercent = appCpu;
                    sample.CpuOtherPercent = Math.Max(0, usage - appCpu);
                }
                _prevTotal = total; _prevIdle = idle;
            }
        }
        // 内存
        var rssKb = lines.FirstOrDefault(l => l.StartsWith("VmRSS:"));
        if (rssKb != null)
        {
            var m = Regex.Match(rssKb, @"(\d+)");
            if (m.Success) sample.MemoryRssMb = long.Parse(m.Groups[1].Value) / 1024.0;
        }
        var pssKb = lines.FirstOrDefault(l => l.StartsWith("Pss:"));
        if (pssKb != null)
        {
            var m = Regex.Match(pssKb, @"(\d+)");
            if (m.Success) sample.MemoryPssMb = long.Parse(m.Groups[1].Value) / 1024.0;
        }
        else sample.MemoryPssMb = sample.MemoryRssMb;
        // 电量/温度/电流
        var cap = Regex.Match(r.Output, @"capacity:\s*(\d+)");
        if (cap.Success) sample.BatteryPercent = int.Parse(cap.Groups[1].Value);
        var temp = Regex.Match(r.Output, @"temperature:\s*(-?\d+)");
        if (temp.Success)
        {
            double t = int.Parse(temp.Groups[1].Value);
            sample.TemperatureC = t > 200 ? t / 10.0 : t;
        }
        var cur = Regex.Match(r.Output, @"current:\s*(-?\d+)");
        if (cur.Success)
        {
            double c = int.Parse(cur.Groups[1].Value);
            sample.CurrentMa = Math.Abs(c) > 100000 ? c / 1000.0 : c;
        }
        // 网络
        var wlan = lines.FirstOrDefault(l => Regex.IsMatch(l, @"^\s*(wlan0|eth0):"));
        if (wlan != null)
        {
            var parts = wlan.Split(':', 2)[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 9 && long.TryParse(parts[0], out var rx) && long.TryParse(parts[8], out var tx))
            {
                if (_prevRx > 0)
                {
                    sample.NetDownKbps = Math.Max(0, (rx - _prevRx) / 1024.0 / dt);
                    sample.NetUpKbps = Math.Max(0, (tx - _prevTx) / 1024.0 / dt);
                }
                _prevRx = rx; _prevTx = tx;
            }
        }
        _prevTime = now;
        Sampled?.Invoke(sample);
    }
}