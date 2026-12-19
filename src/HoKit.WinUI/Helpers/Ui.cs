using System.Diagnostics;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace HoKit.WinUI.Helpers;

public static class Ui
{
    public static void Toast(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        if (App.Main != null) App.Main.ShowToast(message, severity);
    }
    public static void Success(string message) => Toast(message, InfoBarSeverity.Success);
    public static void Error(string message) => Toast(message, InfoBarSeverity.Error);
    public static void Warn(string message) => Toast(message, InfoBarSeverity.Warning);

    public static async Task<bool> ConfirmAsync(XamlRoot? root, string title, string message, string primary = "确定", string close = "取消")
    {
        if (root == null) return false;
        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
            PrimaryButtonText = primary,
            CloseButtonText = close,
            DefaultButton = ContentDialogButton.Primary
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    public static async Task<string?> PromptTextAsync(XamlRoot? root, string title, string initial = "", string placeholder = "")
    {
        if (root == null) return null;
        var box = new TextBox { Text = initial, PlaceholderText = placeholder, SelectionStart = initial.Length };
        var dlg = new ContentDialog { XamlRoot = root, Title = title, Content = box, PrimaryButtonText = "确定", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        return await dlg.ShowAsync() == ContentDialogResult.Primary ? box.Text.Trim() : null;
    }

    public static async Task<string?> PickFileAsync(IntPtr hwnd, string[]? extensions = null, string commitButton = "选择")
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Desktop, CommitButtonText = commitButton };
        InitializeWithWindow.Initialize(picker, hwnd);
        foreach (var ext in extensions ?? new[] { ".hap", ".app", ".hsp", ".zip" }) picker.FileTypeFilter.Add(ext);
        picker.FileTypeFilter.Add("*");
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public static async Task<List<string>> PickFilesAsync(IntPtr hwnd)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Desktop };
        InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).ToList() ?? new List<string>();
    }

    public static async Task<string?> PickFolderAsync(IntPtr hwnd, string commitButton = "选择文件夹")
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Desktop, CommitButtonText = commitButton };
        InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public static async Task<string?> PickSaveFileAsync(IntPtr hwnd, string suggestedName, string ext, string typeLabel)
    {
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Downloads, SuggestedFileName = suggestedName };
        InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeChoices.Add(typeLabel, new List<string> { ext });
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    public static IntPtr Hwnd => WindowNative.GetWindowHandle(App.Main!);

    public static void CopyText(string text)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(text ?? "");
            Clipboard.SetContent(dp);
            Clipboard.Flush();
        }
        catch { }
    }

    public static string? GetClipboardText()
    {
        try
        {
            if (Clipboard.GetContent().Contains(StandardDataFormats.Text))
                return Clipboard.GetContent().GetTextAsync().AsTask().GetAwaiter().GetResult();
        }
        catch { }
        return null;
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "\"" + path + "\"", UseShellExecute = true });
        }
        catch { }
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); } catch { }
    }

    public static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true }); } catch { }
    }

    public static SolidColorBrush Brush(string hex)
    {
        try
        {
            hex = hex.TrimStart('#');
            byte r = Convert.ToByte(hex.Substring(0, 2), 16);
            byte g = Convert.ToByte(hex.Substring(2, 2), 16);
            byte b = Convert.ToByte(hex.Substring(4, 2), 16);
            return new SolidColorBrush(Windows.UI.Color.FromArgb(255, r, g, b));
        }
        catch { return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 128, 128, 128)); }
    }

    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    public static FrameworkElement Card(UIElement child, Thickness? padding = null, Thickness? margin = null)
    {
        return new Border
        {
            Style = (Style)Application.Current.Resources["HkCardStyle"],
            Padding = padding ?? new Thickness(16),
            Margin = margin ?? new Thickness(0),
            Child = child
        };
    }

    public static TextBlock Text(string text, double size = 13, bool bold = false, string? colorKey = null)
    {
        var tb = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
        if (bold) tb.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (colorKey != null) tb.Foreground = Res(colorKey);
        return tb;
    }

    public static TextBlock Caption(string text) => Text(text, 12, false, "HkTextSecondary");

    public static Border Badge(string text, string color = "#4F8CFF", string bg = "#22345C")
    {
        return new Border
        {
            Background = Brush(bg),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 2, 8, 2),
            Child = new TextBlock { Text = text, FontSize = 11, Foreground = Brush(color), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }
        };
    }
}