using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace HoKit.WinUI.Helpers;

public static class Kit
{
    public static Brush B(string key) => (Brush)Application.Current.Resources[key];
    public static Brush Hex(string hex) => Ui.Brush(hex);
    public static TextBox MonoBox(string text = "", double height = 0, bool wrap = false, bool readOnly = true)
    {
        var tb = new TextBox { Text = text, IsReadOnly = readOnly, AcceptsReturn = true, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"), FontSize = 12, Background = Kit.B("HkInput"), Foreground = Kit.B("HkText"), BorderBrush = Kit.B("HkBorder"), IsSpellCheckEnabled = false };
        if (height > 0) tb.Height = height;
        ScrollViewer.SetVerticalScrollBarVisibility(tb, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(tb, wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        return tb;
    }

    public static Button Btn(string text, Action? click = null, string style = "HkSecondaryButton", string? tip = null, object? tag = null)
    {
        var b = new Button { Content = text, Style = (Style)Application.Current.Resources[style], Tag = tag };
        if (tip != null) ToolTipService.SetToolTip(b, tip);
        if (click != null) b.Click += (_, _) => click();
        return b;
    }
    public static Button Primary(string text, Action? click = null, string? tip = null, object? tag = null) => Btn(text, click, "HkPrimaryButton", tip, tag);
    public static Button Danger(string text, Action? click = null, string? tip = null, object? tag = null) => Btn(text, click, "HkDangerButton", tip, tag);

    public static async Task ButtonAsync(this Button b, Func<Task> action)
    {
        b.Click += async (_, _) =>
        {
            try { b.IsEnabled = false; await action(); }
            catch (Exception ex) { Ui.Error(ex.Message); AppLog.Error("UI", ex.ToString()); }
            finally { b.IsEnabled = true; }
        };
    }

    public static StackPanel Row(double spacing = 8, params UIElement[] children)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in children) sp.Children.Add(c);
        return sp;
    }
    public static WrapPanel WrapRow(double spacing = 8, params UIElement[] children)
    {
        var sp = new WrapPanel { Spacing = spacing };
        foreach (var c in children) { if (c is FrameworkElement fe) fe.Margin = new Thickness(0, 0, 0, 8); sp.Children.Add(c); }
        return sp;
    }
    public static StackPanel Col(double spacing = 10, params UIElement[] children)
    {
        var sp = new StackPanel { Spacing = spacing };
        foreach (var c in children) sp.Children.Add(c);
        return sp;
    }
    public static Grid Expand(UIElement child) { var g = new Grid(); g.Children.Add(child); return g; }
    public static T With<T>(this T el, double? width = null, double? height = null, Thickness? margin = null, string? tip = null) where T : FrameworkElement
    {
        if (width.HasValue) el.Width = width.Value;
        if (height.HasValue) el.Height = height.Value;
        if (margin.HasValue) el.Margin = margin.Value;
        if (tip != null) ToolTipService.SetToolTip(el, tip);
        return el;
    }

    public static TextBlock Title(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["HkPageTitle"] };
    public static TextBlock Section(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["HkSectionTitle"] };
    public static TextBlock Body(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["HkBody"] };
    public static TextBlock Cap(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["HkCaption"], TextWrapping = TextWrapping.Wrap };

    public static Border Card(params UIElement[] children) => CardExt(16, children);
    public static Border CardExt(double padding, params UIElement[] children)
    {
        var sp = new StackPanel { Spacing = 8 };
        foreach (var c in children) sp.Children.Add(c);
        return new Border { Style = (Style)Application.Current.Resources["HkCardStyle"], Padding = new Thickness(padding), Child = sp };
    }

    public static Grid InfoGrid(params (string Key, string Value)[] rows)
    {
        var g = new Grid { ColumnSpacing = 16, RowSpacing = 6 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int i = 0;
        foreach (var (k, v) in rows)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var kt = Cap(k); Grid.SetRow(kt, i); Grid.SetColumn(kt, 0); g.Children.Add(kt);
            var vt = Body(v); vt.IsTextSelectionEnabled = true; Grid.SetRow(vt, i); Grid.SetColumn(vt, 1); g.Children.Add(vt);
            i++;
        }
        return g;
    }

    public static ScrollViewer Scroll(UIElement child)
    {
        return new ScrollViewer { Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(28, 18, 28, 36) };
    }

    public static Border Pill(string text, string color = "#4F8CFF", string bg = "#22345C") => Ui.Badge(text, color, bg);

    public static async Task<bool> Confirm(string title, string message, string primary = "确定", string close = "取消")
        => await Ui.ConfirmAsync(CurrentXamlRoot(), title, message, primary, close);

    public static XamlRoot? CurrentXamlRoot()
    {
        try { return (App.Main?.Content as FrameworkElement)?.XamlRoot; } catch { return null; }
    }

    public static async Task<ContentDialogResult> ShowDialog(string title, object content, string primary = "关闭", string? close = null, string? secondary = null, double width = 560)
    {
        FrameworkElement fe;
        if (content is string s) fe = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap };
        else fe = (FrameworkElement)content;
        fe.MaxWidth = width;
        var dlg = new ContentDialog
        {
            XamlRoot = CurrentXamlRoot(), Title = title, Content = new ScrollViewer { Content = fe, MaxHeight = 620, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = primary, DefaultButton = ContentDialogButton.Primary
        };
        if (close != null) dlg.CloseButtonText = close;
        if (secondary != null) dlg.SecondaryButtonText = secondary;
        return await dlg.ShowAsync();
    }

    public static TextBox Input(string text = "", string placeholder = "", bool multiline = false, double? height = null)
    {
        var tb = new TextBox { Text = text, PlaceholderText = placeholder, Style = (Style)Application.Current.Resources["HkTextBox"], AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (height.HasValue) tb.Height = height.Value;
        return tb;
    }

    public static ComboBox Combo(IEnumerable<string> items, int selected = 0)
    {
        var cb = new ComboBox { MinWidth = 140 };
        foreach (var it in items) cb.Items.Add(it);
        if (cb.Items.Count > 0) cb.SelectedIndex = Math.Clamp(selected, 0, cb.Items.Count - 1);
        return cb;
    }

    public static (StackPanel Panel, Func<string, Task> Open, Func<string?, Task<string>> Pick) DeviceSelector()
    {
        var cb = new ComboBox { MinWidth = 240, PlaceholderText = "选择设备" };
        void Refresh()
        {
            var cur = (cb.SelectedItem as ComboBoxItem)?.Tag as string;
            cb.Items.Clear();
            foreach (var d in DeviceService.Shared.Devices)
                cb.Items.Add(new ComboBoxItem { Content = $"{d.DisplayName}  ·  {d.Serial}", Tag = d.Serial });
            if (cur != null)
            {
                for (int i = 0; i < cb.Items.Count; i++) if ((cb.Items[i] as ComboBoxItem)?.Tag as string == cur) { cb.SelectedIndex = i; break; }
            }
            if (cb.SelectedIndex < 0 && cb.Items.Count > 0) cb.SelectedIndex = 0;
        }
        Refresh();
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(cb);
        panel.Children.Add(Btn("刷新设备", () => { _ = DeviceService.Shared.RefreshAsync(); Refresh(); }));
        // 自动跟踪设备变化
        DeviceService.Shared.Changed += () => App.Main?.DispatcherQueue.TryEnqueue(Refresh);
        Task<string> Get(Func<string?> r)
        {
            var serial = r();
            if (string.IsNullOrEmpty(serial)) throw new Exception("请先连接并选择一台设备");
            return Task.FromResult(serial);
        }
        return (panel, s => { if (cb.DispatcherQueue != null) { for (int i = 0; i < cb.Items.Count; i++) if ((cb.Items[i] as ComboBoxItem)?.Tag as string == s) cb.SelectedIndex = i; } return Task.CompletedTask; }, _ => Get(() => (cb.SelectedItem as ComboBoxItem)?.Tag as string));
    }

    public static void SetItems(ListView lv, IEnumerable<string> items)
    {
        lv.Items.Clear();
        foreach (var s in items) lv.Items.Add(s);
    }
}

/// <summary>真正会换行的横向布局面板（WinUI 3 无内置 WrapPanel），窄窗口/高 DPI 下按钮不再被裁切。</summary>
public sealed class WrapPanel : Panel
{
    public double Spacing { get; set; } = 8;
    public double LineSpacing { get; set; } = 0;

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        double x = 0, y = 0, lineH = 0, maxW = 0;
        bool wrap = !double.IsInfinity(availableSize.Width) && availableSize.Width > 0;
        foreach (UIElement child in Children)
        {
            child.Measure(new Windows.Foundation.Size(wrap ? availableSize.Width : double.PositiveInfinity, double.PositiveInfinity));
            var d = child.DesiredSize;
            if (wrap && x > 0 && x + d.Width > availableSize.Width + 0.5)
            {
                y += lineH + LineSpacing; x = 0; lineH = 0;
            }
            x += d.Width + Spacing;
            lineH = Math.Max(lineH, d.Height);
            if (x - Spacing > maxW) maxW = x - Spacing;
        }
        return new Windows.Foundation.Size(maxW, y + lineH);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        double x = 0, y = 0, lineH = 0;
        foreach (UIElement child in Children)
        {
            var d = child.DesiredSize;
            if (x > 0 && x + d.Width > finalSize.Width + 0.5)
            {
                y += lineH + LineSpacing; x = 0; lineH = 0;
            }
            child.Arrange(new Windows.Foundation.Rect(x, y, d.Width, d.Height));
            x += d.Width + Spacing;
            lineH = Math.Max(lineH, d.Height);
        }
        return finalSize;
    }
}