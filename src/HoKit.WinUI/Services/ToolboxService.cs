using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services;

public sealed class QuickCommand
{
    public string Category { get; set; } = "";
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public bool Danger { get; set; }
    public bool NeedsConfirm { get; set; }
    public string Description { get; set; } = "";
}

/// <summary>交互式 hdc shell 会话（终端）。</summary>
public sealed class ShellSession : IDisposable
{
    private Process? _process;
    public event Action<string>? Output;
    public event Action<int>? Exited;
    public string Serial { get; }
    public bool IsAlive => _process != null && !_process.HasExited;
    public ShellSession(string serial) { Serial = serial; }

    public void Start()
    {
        var psi = new ProcessStartInfo
        {
            FileName = ToolLocator.HdcPath,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(ToolLocator.HdcPath) ?? ToolLocator.BaseDir
        };
        psi.ArgumentList.Add("-t"); psi.ArgumentList.Add(Serial); psi.ArgumentList.Add("shell");
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => { if (e.Data != null) Output?.Invoke(e.Data + "\n"); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data != null) Output?.Invoke(e.Data + "\n"); };
        _process.Exited += (_, _) => Exited?.Invoke(-1);
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public void Write(string text)
    {
        try
        {
            if (_process == null || _process.HasExited) return;
            _process.StandardInput.Write(text);
            _process.StandardInput.Flush();
        }
        catch { }
    }
    public void WriteLine(string line) => Write(line + "\n");

    public void Dispose()
    {
        try { if (_process != null && !_process.HasExited) _process.Kill(true); } catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
    }
}

/// <summary>hilog 日志流。</summary>
public sealed class HilogStream : IDisposable
{
    private Process? _process;
    private readonly CancellationTokenSource _cts = new();
    public event Action<LogEntry>? Entry;
    public bool IsRunning => _process != null && !_process.HasExited;
    private long _seq;
    private static readonly Regex LineRx = new(@"^(\d{2}-\d{2})\s+(\d{2}:\d{2}:\d{2}\.\d+)\s+(\d+)\s+(\d+)\s+([DIWEF])\s+([^:]+):\s?(.*)$", RegexOptions.Compiled);

    public HilogStream(string serial)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ToolLocator.HdcPath,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(ToolLocator.HdcPath) ?? ToolLocator.BaseDir
        };
        foreach (var a in new[] { "-t", serial, "shell", "hilog" }) psi.ArgumentList.Add(a);
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => { if (e.Data != null) HandleLine(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data != null) HandleLine(e.Data); };
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    private void HandleLine(string line)
    {
        var entry = new LogEntry { Seq = Interlocked.Increment(ref _seq), Raw = line };
        var m = LineRx.Match(line);
        if (m.Success)
        {
            entry.Time = m.Groups[2].Value;
            entry.Pid = int.TryParse(m.Groups[3].Value, out var pid) ? pid : 0;
            entry.Level = m.Groups[5].Value;
            var tag = m.Groups[6].Value.Trim();
            entry.Tag = tag.Contains('/') ? tag[(tag.LastIndexOf('/') + 1)..] : tag;
            entry.Message = m.Groups[7].Value;
        }
        else
        {
            entry.Level = "I"; entry.Message = line; entry.Tag = "";
        }
        try { Entry?.Invoke(entry); } catch { }
    }

    public void Dispose()
    {
        try { if (_process != null && !_process.HasExited) _process.Kill(true); } catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
    }
}

public sealed class ToolboxService
{
    public static ToolboxService Shared { get; } = new();
    public const string DownloadDir = "/storage/media/100/local/files/Docs/Download";
    public const string PictureDir = "/storage/media/100/local/files/Pictures";
    public const string TempDir = "/data/local/tmp/hokit";
    private readonly HdcService _hdc = HdcService.Shared;

    public static string ShQuote(string s) => "'" + (s ?? "").Replace("'", "'\\''") + "'";

    public List<QuickCommand> QuickCommands { get; } = BuildQuickCommands();
    private static List<QuickCommand> BuildQuickCommands()
    {
        var list = new List<QuickCommand>();
        void Add(string cat, string name, string cmd, string desc = "", bool confirm = false, bool danger = false)
            => list.Add(new QuickCommand { Category = cat, Name = name, Command = cmd, Description = desc, NeedsConfirm = confirm, Danger = danger });
        Add("设备状态", "设备信息", "param get const.product.model; param get const.ohos.apiversion; param get const.ohos.fullname", "");
        Add("设备状态", "查看电池", "hidumper -s BatteryService -a \"-i\"", "电量、温度、电压、电流");
        Add("设备状态", "查看屏幕", "hidumper -s DisplayManagerService -a \"-a\" | head -60", "分辨率、刷新率、折叠状态");
        Add("设备状态", "CPU 信息", "cat /proc/cpuinfo | head -30", "");
        Add("设备状态", "内存信息", "cat /proc/meminfo | head -15", "");
        Add("设备状态", "存储空间", "df -h", "");
        Add("设备状态", "网络地址", "ifconfig 2>/dev/null || ip addr", "");
        Add("设备状态", "运行进程", "ps -ef", "");
        Add("设备状态", "系统负载", "cat /proc/loadavg; uptime", "");
        Add("应用管理", "已安装应用列表", "bm dump -a", "");
        Add("应用管理", "运行中的应用", "aa dump -l", "");
        Add("应用管理", "清理某应用数据", "bm clean -n $BUNDLE -d", "需替换 $BUNDLE", true, true);
        Add("应用管理", "启动应用", "aa start -a EntryAbility -b $BUNDLE", "需替换 $BUNDLE");
        Add("应用管理", "强制停止应用", "aa force-stop $BUNDLE", "需替换 $BUNDLE", false, true);
        Add("应用管理", "卸载应用", "bm uninstall -n $BUNDLE", "需替换 $BUNDLE", true, true);
        Add("设备控制", "亮屏", "power-shell wakeup", "");
        Add("设备控制", "息屏", "power-shell suspend", "");
        Add("设备控制", "重启设备", "reboot", "立即重启，请确认", true, true);
        Add("设备控制", "关机", "reboot -p", "立即关机，请确认", true, true);
        Add("设备控制", "返回键", "uitest uiInput keyEvent Back", "");
        Add("设备控制", "主页键", "uitest uiInput keyEvent Home", "");
        Add("设备控制", "截屏", "snapshot_display -f /data/local/tmp/hokit_shot.jpeg", "生成于 /data/local/tmp/hokit_shot.jpeg");
        Add("设备控制", "设置屏幕常亮", "power-shell setmode 602", "");
        Add("文件操作", "查看下载目录", $"ls -la {DownloadDir}", "");
        Add("文件操作", "查看临时目录", $"ls -la {TempDir}", "");
        Add("文件操作", "创建临时目录", $"mkdir -p {TempDir}", "");
        Add("调试", "查看当前页面", "uitest dumpLayout -p /data/local/tmp/hokit_layout.json", "");
        Add("调试", "查看 HDC 版本", "hdc -v", "");
        Add("调试", "清理临时文件", $"rm -rf {TempDir}", "删除本工具在设备上的临时目录", true, true);
        return list;
    }

    public async Task<List<FileEntryItem>> ListDirectoryAsync(string serial, string path, CancellationToken ct = default)
    {
        var list = new List<FileEntryItem>();
        path = string.IsNullOrWhiteSpace(path) ? "/" : path;
        if (path.Length > 1) path = path.TrimEnd('/');
        var r = await _hdc.ShellAsync(serial, $"ls -la {ShQuote(path)}", 15000, ct);
        if (!r.Success && string.IsNullOrWhiteSpace(r.Output)) throw new Exception(string.IsNullOrEmpty(r.Error) ? "读取目录失败" : r.Error);
        foreach (var raw in r.Output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 10 || line.StartsWith("total") || line.StartsWith("ls:")) continue;
            var item = ParseLsLine(path, line);
            if (item != null) list.Add(item);
        }
        return list.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private FileEntryItem? ParseLsLine(string dir, string line)
    {
        // 例：drwxr-xr-x 2 root root 4096 2024-01-02 10:20 dir
        //     -rw-r--r-- 1 root root  123 2024-01-02 10:20 file
        var m = Regex.Match(line, @"^([\-dlcbps])([rwxstST\-]{9})[.+@]?\s+\d+\s+\S+\s+\S+\s+(?:(\d+)\s+)?(?:(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})(?::\d{2})?\s+)?(.*)$");
        if (!m.Success) return null;
        char type = m.Groups[1].Value[0];
        string name = m.Groups[5].Value.Trim();
        if (name == "." || name == ".." || name == "") return null;
        bool isDir = type == 'd';
        long size = 0; if (m.Groups[3].Success) long.TryParse(m.Groups[3].Value, out size);
        if (type == 'c' || type == 'b' || type == 'p' || type == 's') return null;
        var fullPath = dir == "/" ? "/" + name : dir + "/" + name;
        var item = new FileEntryItem { Name = name, FullPath = fullPath, IsDirectory = isDir, Size = isDir ? null : size, Permissions = m.Groups[1].Value + m.Groups[2].Value, ModifiedTime = m.Groups[4].Value };
        ClassifyFile(item);
        return item;
    }

    public static void ClassifyFile(FileEntryItem item)
    {
        if (item.IsDirectory) { item.Kind = "dir"; item.KindLabel = "文件夹"; item.IconGlyph = "\uE8B7"; return; }
        var name = item.Name.ToLowerInvariant();
        var ext = Path.GetExtension(name).TrimStart('.');
        string kind;
        if (new[] { "png", "jpg", "jpeg", "webp", "gif", "bmp", "heic", "svg" }.Contains(ext)) kind = "image";
        else if (new[] { "mp4", "mov", "mkv", "avi", "3gp", "webm", "ts" }.Contains(ext)) kind = "video";
        else if (new[] { "mp3", "wav", "flac", "aac", "ogg", "m4a" }.Contains(ext)) kind = "audio";
        else if (new[] { "hap", "hsp", "app" }.Contains(ext)) kind = "package";
        else if (new[] { "zip", "rar", "7z", "tar", "gz", "bz2", "xz" }.Contains(ext)) kind = "archive";
        else if (new[] { "so", "dll", "exe", "bin", "o", "a" }.Contains(ext)) kind = "binary";
        else if (new[] { "txt", "log", "md", "json", "json5", "xml", "yaml", "yml", "ini", "conf", "csv" }.Contains(ext)) kind = "text";
        else if (new[] { "js", "ts", "ets", "py", "java", "kt", "c", "cpp", "h", "cs", "sh", "html", "css", "vue" }.Contains(ext)) kind = "code";
        else if (ext == "db" || ext == "sqlite") kind = "database";
        else kind = "file";
        item.Kind = kind;
        item.IconGlyph = kind switch
        {
            "image" => "\uEB9F", "video" => "\uE714", "audio" => "\uE8D6", "package" => "\uE7B8",
            "archive" => "\uE7B8", "binary" => "\uE943", "text" => "\uE8A5", "code" => "\uE943",
            "database" => "\uE8F1", _ => "\uE7C3"
        };
        item.KindLabel = kind switch
        {
            "image" => "图片", "video" => "视频", "audio" => "音频", "package" => "安装包", "archive" => "压缩包",
            "binary" => "二进制", "text" => "文本", "code" => "代码", "database" => "数据库", _ => "文件"
        };
    }

    public async Task<string> ReadTextFileAsync(string serial, string path, int maxBytes = 200000)
    {
        var r = await _hdc.ShellAsync(serial, $"head -c {maxBytes} {ShQuote(path)}", 20000);
        return r.Output;
    }

    public async Task UploadFileAsync(string serial, string localPath, string remoteDir)
    {
        remoteDir = string.IsNullOrWhiteSpace(remoteDir) ? DownloadDir : remoteDir.TrimEnd('/');
        await _hdc.ShellAsync(serial, $"mkdir -p {ShQuote(remoteDir)}", 10000);
        var remote = remoteDir + "/" + Path.GetFileName(localPath);
        var r = await _hdc.FileSendAsync(serial, localPath, remote, 600000);
        if (!r.Success) throw new Exception("上传失败：" + r.Error);
    }

    public async Task DownloadFileAsync(string serial, string remotePath, string localDir)
    {
        Directory.CreateDirectory(localDir);
        var local = Path.Combine(localDir, Path.GetFileName(remotePath));
        if (File.Exists(local)) local = Path.Combine(localDir, Path.GetFileNameWithoutExtension(local) + "_" + DateTime.Now.ToString("HHmmss") + Path.GetExtension(local));
        var r = await _hdc.FileRecvAsync(serial, remotePath, local, 600000);
        if (!r.Success) throw new Exception("下载失败：" + r.Error);
    }

    public async Task DeleteAsync(string serial, string path, bool recursive = true)
    {
        var r = await _hdc.ShellAsync(serial, $"rm {(recursive ? "-rf" : "-f")} {ShQuote(path)}", 15000);
        if (!r.Success) throw new Exception("删除失败：" + r.Error);
    }

    public async Task RenameAsync(string serial, string oldPath, string newName)
    {
        var parent = oldPath.Contains('/') ? oldPath[..oldPath.LastIndexOf('/')] : "/";
        if (parent == "") parent = "/";
        var newPath = parent == "/" ? "/" + newName : parent + "/" + newName;
        var r = await _hdc.ShellAsync(serial, $"mv {ShQuote(oldPath)} {ShQuote(newPath)}", 15000);
        if (!r.Success) throw new Exception("重命名失败：" + r.Error);
    }

    public async Task CreateFolderAsync(string serial, string parent, string name)
    {
        var target = (parent == "/" ? "" : parent.TrimEnd('/')) + "/" + name;
        var r = await _hdc.ShellAsync(serial, $"mkdir -p {ShQuote(target)}", 12000);
        if (!r.Success) throw new Exception("创建文件夹失败：" + r.Error);
    }

    public async Task CopyPathAsync(string serial, string source, string target)
    {
        var r = await _hdc.ShellAsync(serial, $"cp -rf {ShQuote(source)} {ShQuote(target)}", 60000);
        if (!r.Success) throw new Exception("复制失败：" + r.Error);
    }

    public async Task<string> TakeScreenshotAsync(string serial, string localPath)
    {
        var remote = $"/data/local/tmp/hokit_shot_{DateTime.Now:HHmmssfff}.jpeg";
        var r = await _hdc.ShellAsync(serial, $"snapshot_display -f {remote}", 12000);
        if (!r.Success) throw new Exception("截图失败：" + (string.IsNullOrEmpty(r.Error) ? r.Output : r.Error));
        var dl = await _hdc.FileRecvAsync(serial, remote, localPath, 60000);
        _ = _hdc.ShellAsync(serial, $"rm -f {remote}", 8000);
        if (!dl.Success) throw new Exception("截图下载失败：" + dl.Error);
        return localPath;
    }

    public async Task<List<MediaEntryItem>> ScanMediaAsync(string serial, CancellationToken ct = default)
    {
        var dirs = new[] { PictureDir, "/storage/media/100/local/files/DCIM", DownloadDir, "/storage/media/100/local/files/Docs/Documents", "/storage/media/100/local/files/Videos", "/storage/media/100/local/files/Music" };
        var cmd = string.Join("; ", dirs.Select(d => $"ls -la {ShQuote(d)} 2>/dev/null | sed 's#^#{d}|#'"));
        var r = await _hdc.ShellAsync(serial, cmd, 20000, ct);
        var result = new List<MediaEntryItem>();
        var seen = new HashSet<string>();
        foreach (var raw in r.Output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            int sep = line.IndexOf('|');
            if (sep < 0) continue;
            var dir = line[..sep]; var ls = line[(sep + 1)..];
            var m = Regex.Match(ls, @"^([\-d])([rwxstST\-]{9})[.+@]?\s+\d+\s+\S+\s+\S+\s+(\d+)\s+(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})\s+(.*)$");
            if (!m.Success || m.Groups[1].Value == "d") continue;
            var name = m.Groups[5].Value.Trim();
            var full = dir == "/" ? "/" + name : dir + "/" + name;
            if (!seen.Add(full)) continue;
            var ext = Path.GetExtension(name).ToLowerInvariant();
            string kind = ext switch
            {
                ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".heic" => "image",
                ".mp4" or ".mov" or ".mkv" or ".3gp" or ".avi" => "video",
                ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".ogg" => "audio",
                _ => ""
            };
            if (kind == "") continue;
            result.Add(new MediaEntryItem { Uri = "file://" + full, Path = full, Name = name, Kind = kind, Size = long.TryParse(m.Groups[3].Value, out var sz) ? sz : 0, ModifiedTime = m.Groups[4].Value });
        }
        return result.OrderByDescending(m => m.ModifiedTime).Take(400).ToList();
    }

    public static string FormatHilogLevel(string level) => level switch { "F" => "FATAL", "E" => "ERROR", "W" => "WARN", "I" => "INFO", "D" => "DEBUG", _ => level };
}