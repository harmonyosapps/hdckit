using HoKit.WinUI.Helpers;
using HoKit.WinUI.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace HoKit.WinUI.Views;

/// <summary>独立审批窗口：即使网页分享设置对话框已经关闭，新的观看请求也会弹到前台等待允许/拒绝。</summary>
public sealed class WebShareApprovalWindow : Window
{
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    private static WebShareApprovalWindow? _window;
    private readonly TextBlock _device = new();
    private readonly TextBlock _remote = new();
    private readonly TextBlock _agent = new();
    private readonly TextBlock _queue = new();
    private string _pendingId = "";
    private bool _closingInternal;

    private WebShareApprovalWindow()
    {
        Title = "网页投屏连接请求";
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            double scale = 1.0;
            try { uint dpi = GetDpiForWindow(hwnd); if (dpi > 0) scale = dpi / 96.0; } catch { }
            int w = (int)Math.Round(500 * scale), h = (int)Math.Round(380 * scale);
            AppWindow.Resize(new SizeInt32(w, h));
            AppWindow.SetIcon(ToolLocator.IconPath);
            try { SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); } catch { }
            var id = AppWindow.Id;
            var display = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary);
            var wa = display.WorkArea;
            AppWindow.Move(new PointInt32(Math.Max(0, wa.X + (wa.Width - w) / 2), Math.Max(0, wa.Y + (wa.Height - h) / 2)));
        }
        catch { }
        Content = BuildContent();
        Closed += (_, _) =>
        {
            _window = null;
            if (!_closingInternal && !string.IsNullOrEmpty(_pendingId))
            {
                try { WebShareService.Shared.Deny(_pendingId); } catch { }
            }
        };
    }

    private FrameworkElement BuildContent()
    {
        var root = new Grid { Background = Ui.Res("HkBackground"), Padding = new Thickness(18) };
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["HkCardStyle"],
            Padding = new Thickness(20),
            Child = new StackPanel { Spacing = 10 }
        };
        var panel = (StackPanel)card.Child;
        panel.Children.Add(new TextBlock { Text = "网页投屏连接请求", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Ui.Res("HkText") });
        panel.Children.Add(new TextBlock
        {
            Text = "有新的浏览器请求观看你的手机画面。确认是本人或可信设备后再允许；拒绝后对方无法继续连接。",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Res("HkTextSecondary")
        });
        _device.FontSize = 14; _device.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; _device.Foreground = Ui.Res("HkText"); _device.TextWrapping = TextWrapping.Wrap;
        _remote.FontSize = 12; _remote.Foreground = Ui.Res("HkTextSecondary"); _remote.TextWrapping = TextWrapping.Wrap;
        _agent.FontSize = 11; _agent.Foreground = Ui.Res("HkTextSecondary"); _agent.TextWrapping = TextWrapping.Wrap; _agent.MaxLines = 2;
        _queue.FontSize = 11; _queue.Foreground = Ui.Res("HkWarning"); _queue.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(new Border { Background = Ui.Res("HkInput"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Child = new StackPanel { Spacing = 4, Children = { _device, _remote, _agent, _queue } } });
        var buttons = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var hint = new TextBlock { Text = "超时未处理会自动拒绝", FontSize = 11, Foreground = Ui.Res("HkTextSecondary"), VerticalAlignment = VerticalAlignment.Center };
        var deny = new Button { Content = "拒绝", Style = (Style)Application.Current.Resources["HkSecondaryButton"] };
        deny.Click += (_, _) => { var id = _pendingId; if (!string.IsNullOrEmpty(id)) WebShareService.Shared.Deny(id); };
        var allow = new Button { Content = "允许观看", Style = (Style)Application.Current.Resources["HkPrimaryButton"] };
        allow.Click += (_, _) => { var id = _pendingId; if (!string.IsNullOrEmpty(id)) WebShareService.Shared.Approve(id); };
        Grid.SetColumn(deny, 1); Grid.SetColumn(allow, 2);
        buttons.Children.Add(hint); buttons.Children.Add(deny); buttons.Children.Add(allow);
        panel.Children.Add(buttons);
        root.Children.Add(card);
        return root;
    }

    /// <summary>在主界面 UI 线程调用：同步当前待审批队列。</summary>
    public static void Sync()
    {
        var svc = WebShareService.Shared;
        var pending = svc.Pending.FirstOrDefault();
        if (pending == null)
        {
            CloseInternal();
            return;
        }
        if (_window == null)
        {
            _window = new WebShareApprovalWindow();
            _window.Apply(pending);
            _window.Activate();
        }
        else _window.Apply(pending);
    }

    private void Apply(PendingViewer p)
    {
        bool changed = _pendingId != p.Id;
        _pendingId = p.Id;
        _device.Text = "请求观看：" + p.DeviceName;
        _remote.Text = "来源地址：" + p.RemoteAddress;
        _agent.Text = "浏览器：" + p.UserAgent;
        int count = WebShareService.Shared.Pending.Count;
        _queue.Text = count > 1 ? $"还有 {count - 1} 个请求在排队" : "";
        if (changed)
        {
            try { Activate(); } catch { }
        }
    }

    private static void CloseInternal()
    {
        if (_window == null) return;
        var w = _window;
        _window = null;
        w._closingInternal = true;
        try { w.Close(); } catch { }
    }
}