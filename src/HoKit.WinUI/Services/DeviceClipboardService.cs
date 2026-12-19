using System.Collections.Concurrent;
using System.Text;

namespace HoKit.WinUI.Services;

/// <summary>通过 HDC 的 testhelper get-pastedata / set-pastedata 读写手机剪贴板，并用 Ctrl+V 组合键粘贴文字。</summary>
public sealed class DeviceClipboardService
{
    public static DeviceClipboardService Shared { get; } = new();
    private readonly HdcService _hdc = HdcService.Shared;
    private readonly ConcurrentDictionary<string, bool> _supported = new();
    public static readonly int[] PasteShortcutKeys = { 2072, 2038 }; // HarmonyOS KeyCode: Ctrl + V

    public async Task<bool> SupportsAsync(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        if (_supported.TryGetValue(serial, out var cached) && cached) return true;
        var r = await _hdc.ShellAsync(serial, "testhelper", 8000);
        var text = r.Combined;
        bool ok = text.Contains("set-pastedata", StringComparison.Ordinal) && text.Contains("get-pastedata", StringComparison.Ordinal);
        _supported[serial] = ok;
        return ok;
    }

    public async Task SetTextAsync(string serial, string text)
    {
        if (!await SupportsAsync(serial)) throw new Exception("当前设备不支持 HDC 剪贴板写入命令（testhelper set-pastedata）");
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));
        // $(...) 会吞掉结尾换行：末尾拼一个哨兵 A，再在设备 shell 里剥离；正文用 base64 传递，避免引号/换行/$ 参与 shell 解析
        var cmd = "v=$(printf %s '" + b64 + "' | base64 -d; printf A); testhelper set-pastedata \"${v%A}\"";
        var r = await _hdc.ShellAsync(serial, cmd, 20000);
        var combined = r.Combined;
        bool ok = r.Success && combined.Contains("successfully", StringComparison.OrdinalIgnoreCase)
                  && !System.Text.RegularExpressions.Regex.IsMatch(combined, @"^\s*Error:", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!ok) throw new Exception("写入手机剪贴板失败：" + (string.IsNullOrWhiteSpace(combined) ? $"hdc exit={r.ExitCode}" : combined.Trim()));
    }

    public async Task<string?> GetTextAsync(string serial)
    {
        if (!await SupportsAsync(serial)) return null;
        var r = await _hdc.ShellAsync(serial, "testhelper get-pastedata", 12000);
        if (!r.Success) return null;
        var text = r.Output.Replace("\r\n", "\n").TrimEnd('\n');
        const string prefix = "Pasteboard text:";
        if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text[prefix.Length..].TrimStart(' ');
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public async Task SendKeyCombinationAsync(string serial, int[] keys)
    {
        if (keys.Length == 0) return;
        var down = string.Join(" ", keys.Select(k => "-d " + k));
        var up = string.Join(" ", keys.Select(k => "-u " + k));
        var r = await _hdc.ShellAsync(serial, $"uinput -K {down} {up}", 12000);
        if (!r.Success) throw new Exception("发送组合键失败：" + (string.IsNullOrWhiteSpace(r.Combined) ? $"hdc exit={r.ExitCode}" : r.Combined.Trim()));
    }

    /// <summary>写入手机剪贴板后发送粘贴快捷键；copy 为空时回退 HDC uinput。</summary>
    public async Task PasteTextAsync(string serial, string text, Func<Task>? pasteShortcut = null)
    {
        await SetTextAsync(serial, text);
        await Task.Delay(120);
        if (pasteShortcut != null) await pasteShortcut();
        else await SendKeyCombinationAsync(serial, PasteShortcutKeys);
    }
}