using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

/// <summary>HoKit WinUI 3 能力参数：默认使用最高规格上限。</summary>
public static class CapabilityService
{
    public static Capabilities Current { get; } = new()
    {
        Tier = "WinUI 3",
        MaxFps = 120,
        MaxScale = 1.0,
        MaxBitrate = 30_000_000,
        MaxSessions = 100,
        EnableFullIme = true,
        EnableAudio = true,
        EnableWebCasting = true,
        CacheExpired = false
    };

    public static string TierTitle => "hdckit WinUI 3";
}

public static class ToolLocator
{
    private static string ResolveBaseDir()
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
    // 单文件发布时 AppContext.BaseDirectory 指向解包临时目录；Assets 始终外置在 exe 同目录。
    public static readonly string BaseDir = ResolveBaseDir();
    public static string AssetsDir => Path.Combine(BaseDir, "Assets");
    public static string ToolsDir => Path.Combine(AssetsDir, "tools");
    public static string HdcDefault => Path.Combine(ToolsDir, "hdc", "hdc.exe");
    public static string JavaExe => Path.Combine(ToolsDir, "jre", "bin", "java.exe");
    public static string SignLibsDir => Path.Combine(ToolsDir, "sign", "libs");
    public static string SignStoreDir => Path.Combine(ToolsDir, "sign", "store");
    public static string HapSignTool => Path.Combine(SignLibsDir, "hap-sign-tool.jar");
    public static string PackingTool => Path.Combine(SignLibsDir, "app_packing_tool.jar");
    public static string UnpackingTool => Path.Combine(SignLibsDir, "app_unpacking_tool.jar");
    public static string KeystorePath => Path.Combine(SignStoreDir, "ho-kit.p12");
    public static string CsrPath => Path.Combine(SignStoreDir, "ho-kit.csr");
    public static string MobileHap => Path.Combine(ToolsDir, "hap", "hokit.hap");
    public static string SoRoot => Path.Combine(ToolsDir, "so");
    public static string IconPath => Path.Combine(AssetsDir, "icon.ico");
    public static string LogoPath => Path.Combine(AssetsDir, "icon.png");

    private static readonly object DataDirGate = new();
    private static bool _legacyMigrated;
    private static string? _dataDir;

    /// <summary>首次以 hdckit 启动时，把旧版 %LOCALAPPDATA%\HoKit 的设置、登录凭据与签名缓存无损复制过来。</summary>
    private static void MigrateLegacyData(string root, string target)
    {
        if (_legacyMigrated) return;
        _legacyMigrated = true;
        try
        {
            var legacy = Path.Combine(root, "HoKit");
            if (!Directory.Exists(legacy) || string.Equals(legacy, target, StringComparison.OrdinalIgnoreCase)) return;
            void CopyMissing(string from, string to)
            {
                Directory.CreateDirectory(to);
                foreach (var file in Directory.GetFiles(from))
                {
                    var dest = Path.Combine(to, Path.GetFileName(file));
                    if (!File.Exists(dest)) { try { File.Copy(file, dest, false); } catch { } }
                }
                foreach (var sub in Directory.GetDirectories(from))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("logs", StringComparison.OrdinalIgnoreCase)) continue;
                    CopyMissing(sub, Path.Combine(to, name));
                }
            }
            CopyMissing(legacy, target);
        }
        catch { }
    }

    public static string DataDir
    {
        get
        {
            if (_dataDir != null) return _dataDir;
            lock (DataDirGate)
            {
                if (_dataDir != null) return _dataDir;
                var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var dir = Path.Combine(root, "hdckit");
                MigrateLegacyData(root, dir);
                Directory.CreateDirectory(dir);
                _dataDir = dir;
                return dir;
            }
        }
    }
    public static string LogDir { get { var d = Path.Combine(DataDir, "logs"); Directory.CreateDirectory(d); return d; } }
    public static string WorkspaceDir { get { var d = Path.Combine(DataDir, "workspace"); Directory.CreateDirectory(d); return d; } }
    public static string HdcPath
    {
        get
        {
            var custom = SettingsService.Current.Settings.HdcPath;
            return !string.IsNullOrWhiteSpace(custom) && File.Exists(custom) ? custom : HdcDefault;
        }
    }
    public static string DefaultOutputDir
    {
        get
        {
            var s = SettingsService.Current.Settings.OutputDir;
            var dir = string.IsNullOrWhiteSpace(s) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "hdckit输出") : s;
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
    public static string DefaultDownloadDir
    {
        get
        {
            var s = SettingsService.Current.Settings.DownloadDir;
            return string.IsNullOrWhiteSpace(s) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") : s;
        }
    }
}

public static class AppLog
{
    private static readonly object Gate = new();
    private static string? _file;
    public static void Write(string level, string tag, string message)
    {
        try
        {
            lock (Gate)
            {
                _file ??= Path.Combine(ToolLocator.LogDir, $"hdckit-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(_file, $"{DateTime.Now:HH:mm:ss.fff} [{level}] [{tag}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch { }
    }
    public static void Info(string tag, string m) => Write("INFO", tag, m);
    public static void Warn(string tag, string m) => Write("WARN", tag, m);
    public static void Error(string tag, string m) => Write("ERROR", tag, m);
    public static void Debug(string tag, string m) => Write("DEBUG", tag, m);
}

public sealed class SettingsService
{
    public static SettingsService Current { get; } = new();
    private string FilePath => Path.Combine(ToolLocator.DataDir, "settings.json");
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public AppSettings Settings { get; private set; } = new();
    public event Action? Changed;

    private SettingsService() { Load(); }

    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts);
                if (loaded != null) Settings = loaded;
            }
            if (Settings.WirelessHistory.Count == 0 && !string.IsNullOrWhiteSpace(Settings.WirelessHistoryRaw))
                Settings.WirelessHistory = Settings.WirelessHistoryRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        }
        catch (Exception ex) { AppLog.Warn("Settings", "读取设置失败：" + ex.Message); Settings = new AppSettings(); }
    }

    public void Save()
    {
        try
        {
            Settings.WirelessHistoryRaw = string.Join("\n", Settings.WirelessHistory);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, JsonOpts), Encoding.UTF8);
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex) { AppLog.Warn("Settings", "保存设置失败：" + ex.Message); }
        Changed?.Invoke();
    }

    public void Update(Action<AppSettings> mutate) { mutate(Settings); Save(); }
}

public sealed class HdcResult
{
    public bool Success { get; set; }
    public string Output { get; set; } = "";
    public string Error { get; set; } = "";
    public int ExitCode { get; set; }
    public bool TimedOut { get; set; }
    public string Combined => string.IsNullOrEmpty(Error) ? Output : string.IsNullOrEmpty(Output) ? Error : Output + "\n" + Error;
}

/// <summary>HDC 命令封装：所有调用都直接传参数数组，不经过本机 shell 拼接。</summary>
public sealed class HdcService
{
    public static HdcService Shared { get; } = new();
    private readonly SemaphoreSlim _gate = new(4, 4);

    public async Task<HdcResult> RunAsync(IEnumerable<string> args, int timeoutMs = 15000, CancellationToken ct = default, Action<string>? stdoutCallback = null)
    {
        var result = new HdcResult();
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch { result.Error = "已取消"; return result; }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ToolLocator.HdcPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(ToolLocator.HdcPath) ?? ToolLocator.BaseDir
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = new Process { StartInfo = psi };
            var sbOut = new StringBuilder();
            var sbErr = new StringBuilder();
            p.OutputDataReceived += (_, e) => { if (e.Data != null) { sbOut.AppendLine(e.Data); stdoutCallback?.Invoke(e.Data); } };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) sbErr.AppendLine(e.Data); };
            if (!p.Start()) { result.Error = "启动 hdc 失败"; return result; }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            try
            {
                await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result.TimedOut = true;
                try { if (!p.HasExited) p.Kill(true); } catch { }
                result.Error = "命令超时";
            }
            // 等待异步输出刷新完成
            try { p.WaitForExit(200); } catch { }
            result.Output = sbOut.ToString().TrimEnd('\r', '\n');
            result.Error = sbErr.ToString().TrimEnd('\r', '\n');
            result.ExitCode = result.TimedOut ? -1 : (tryGetExit(p));
            var combined = result.Combined;
            result.Success = !result.TimedOut && !combined.Contains("[Fail]", StringComparison.OrdinalIgnoreCase)
                && !combined.StartsWith("Fail", StringComparison.OrdinalIgnoreCase)
                && !(result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.Output));
            if (!result.Success && string.IsNullOrEmpty(result.Error))
                result.Error = !string.IsNullOrWhiteSpace(result.Output) ? result.Output : "hdc 命令执行失败";
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
        }
        finally { _gate.Release(); }
        return result;
    }
    private static int tryGetExit(Process p) { try { return p.ExitCode; } catch { return -1; } }

    public Task<HdcResult> ShellAsync(string serial, string command, int timeoutMs = 15000, CancellationToken ct = default)
        => RunAsync(new[] { "-t", serial, "shell", command }, timeoutMs, ct);
    public Task<HdcResult> ShellAsync(string serial, string command, int timeoutMs, Action<string>? cb)
        => RunAsync(new[] { "-t", serial, "shell", command }, timeoutMs, CancellationToken.None, cb);

    public Task<HdcResult> RawShellAsync(string command, int timeoutMs = 15000)
        => RunAsync(new[] { "shell", command }, timeoutMs);

    public Task<HdcResult> ListTargetsAsync()
        => RunAsync(new[] { "list", "targets", "-v" }, 10000);

    public Task<HdcResult> HdcVersionAsync() => RunAsync(new[] { "-v" }, 8000);

    public Task<HdcResult> FileSendAsync(string serial, string localPath, string remotePath, int timeoutMs = 300000, CancellationToken ct = default)
        => RunAsync(new[] { "-t", serial, "file", "send", localPath, remotePath }, timeoutMs, ct);

    public Task<HdcResult> FileRecvAsync(string serial, string remotePath, string localPath, int timeoutMs = 300000, CancellationToken ct = default)
        => RunAsync(new[] { "-t", serial, "file", "recv", remotePath, localPath }, timeoutMs, ct);

    public async Task<HdcResult> FileSendFromBufferAsync(string serial, byte[] buffer, string remotePath, int timeoutMs = 120000)
    {
        var dir = Path.Combine(ToolLocator.WorkspaceDir, "push");
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".so");
        await File.WriteAllBytesAsync(tmp, buffer);
        try
        {
            var r = await FileSendAsync(serial, tmp, remotePath, timeoutMs);
            return r;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public Task<HdcResult> FportAsync(string serial, int localPort, string remote)
        => RunAsync(new[] { "-t", serial, "fport", $"tcp:{localPort}", remote }, 10000);

    public Task<HdcResult> FportForwardAsync(string serial, int localPort, int devicePort)
        => FportAsync(serial, localPort, $"tcp:{devicePort}");

    public Task<HdcResult> FportLocalAbstractAsync(string serial, int localPort, string name)
        => FportAsync(serial, localPort, $"localabstract:{name}");

    public Task<HdcResult> FportRemoveAsync(string serial, int localPort, string remote)
        => RunAsync(new[] { "-t", serial, "fport", "rm", $"tcp:{localPort}", remote }, 10000);

    public Task<HdcResult> FportListAsync(string serial)
        => RunAsync(new[] { "-t", serial, "fport", "ls" }, 10000);

    public Task<HdcResult> RportAsync(string serial, int devicePort, int localPort)
        => RunAsync(new[] { "-t", serial, "rport", $"tcp:{devicePort}", $"tcp:{localPort}" }, 10000);

    public Task<HdcResult> TconnAsync(string address)
        => RunAsync(new[] { "tconn", address }, 15000);

    public Task<HdcResult> TconnRemoveAsync(string address)
        => RunAsync(new[] { "tconn", address, "-remove" }, 10000);

    public Task<HdcResult> InstallAsync(string serial, string path, CancellationToken ct = default)
        => RunAsync(new[] { "-t", serial, "install", path }, 300000, ct);

    public Task<HdcResult> UninstallAsync(string serial, string bundleName)
        => RunAsync(new[] { "-t", serial, "uninstall", bundleName }, 60000);

    public Task<HdcResult> KillServerAsync() => RunAsync(new[] { "kill" }, 10000);

    public async Task<string> GetVersionStringAsync()
    {
        var r = await HdcVersionAsync();
        var text = r.Combined;
        var m = Regex.Match(text, @"(\d+\.\d+\.\d+[a-z]?)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : "";
    }
}

public static class HdcParsing
{
    private static readonly string[] EmptyMarkers = { "[empty]", "empty", "list of devices" };
    public static List<(string Serial, string Connection, string State)> ParseTargets(string output)
    {
        var list = new List<(string, string, string)>();
        var seen = new HashSet<string>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('[')) continue;
            var lower = line.ToLowerInvariant();
            if (EmptyMarkers.Any(m => lower == m || lower.StartsWith(m))) continue;
            if (lower.Contains("device") && lower.Contains("state")) continue;
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var serial = parts.Length > 0 ? parts[0] : "";
            if (serial.Length < 7 || seen.Contains(serial)) continue;
            var kind = (parts.Length > 1 ? parts[1] : "").ToUpperInvariant();
            // 过滤串口/UART 伪设备（如 COM1 UART Ready），它们不是可调试的鸿蒙设备
            if (Regex.IsMatch(serial, @"^COM\d+$", RegexOptions.IgnoreCase)) continue;
            if (kind is "UART" or "COM" or "SERIAL") continue;
            if (parts.Length >= 3 && parts[2].Equals("Ready", StringComparison.OrdinalIgnoreCase)) continue;
            var looksAddr = Regex.IsMatch(serial, @"^[\d.]+:\d+$|^\[[0-9a-f:]+\]:\d+$", RegexOptions.IgnoreCase);
            var conn = kind == "USB" ? "usb" : kind == "TCP" ? "tcp" : looksAddr ? "tcp" : parts.Length == 1 ? "usb" : "unknown";
            var stateText = (parts.Length >= 3 ? parts[2] : parts.Length > 1 ? parts[1] : "connected").ToLowerInvariant();
            var state = stateText == "connected" ? "connected" : stateText == "offline" ? "offline"
                : stateText == "unauthorized" ? "unauthorized" : stateText == "connecting" ? "connecting"
                : parts.Length == 1 ? "connected" : "unknown";
            seen.Add(serial);
            list.Add((serial, conn, state));
        }
        return list;
    }

    public static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}

public static class NetUtil
{
    public static int AllocatePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
    public static List<string> GetLocalIPv4Addresses()
    {
        var scored = new List<(string ip, int score)>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                var props = ni.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                string name = (ni.Name + " " + ni.Description).ToLowerInvariant();
                bool virtualNic = name.Contains("vethernet") || name.Contains("wsl") || name.Contains("hyper-v") || name.Contains("virtualbox") || name.Contains("vmware") || name.Contains("docker") || name.Contains("loopback") || name.Contains("tap-windows") || name.Contains("zerotier");
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;
                    int score = 0;
                    if (hasGateway) score += 100;
                    if (ip.StartsWith("192.168.")) score += 40;
                    else if (ip.StartsWith("10.")) score += 30;
                    else if (ip.StartsWith("172.")) score += 25;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet || ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) score += 20;
                    if (virtualNic) score -= 90;
                    scored.Add((ip, score));
                }
            }
        }
        catch { }
        return scored.OrderByDescending(x => x.score).Select(x => x.ip).Distinct().ToList();
    }
    public static List<string> GetLocalIPv4() => GetLocalIPv4Addresses();
    public static string PrimaryLocalIp() => GetLocalIPv4Addresses().FirstOrDefault() ?? "127.0.0.1";
    public static bool IsPortOpen(string host, int port, int timeoutMs = 500)
    {
        try { using var c = new TcpClient(); var t = c.ConnectAsync(host, port); return t.Wait(timeoutMs) && c.Connected; }
        catch { return false; }
    }
}