using System.Globalization;
using System.Text;
using HoKit.WinUI.Helpers;
using HoKit.WinUI.Models;
using HoKit.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace HoKit.WinUI.Views;

/// <summary>轻量折线图控件（Canvas 绘制，无第三方依赖）。</summary>
public sealed class MiniChart : Canvas
{
    private readonly List<double> _values = new();
    private readonly Microsoft.UI.Xaml.Shapes.Polyline _line = new() { StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round };
    private readonly Microsoft.UI.Xaml.Shapes.Line _maxLine = new() { StrokeThickness = 0.6, Opacity = 0.25 };
    private double _max = 100;
    public string ValueFormat { get; set; } = "0.#";
    public string Unit { get; set; } = "";
    public double CurrentMaxValue { get; private set; }

    public MiniChart(string colorHex)
    {
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 15, 18, 24));
        Height = 130;
        Clip = new RectangleGeometry();
        _line.Stroke = Ui.Brush(colorHex);
        _maxLine.Stroke = Ui.Brush("#95A0B4");
        Children.Add(_maxLine);
        Children.Add(_line);
        SizeChanged += (_, _) => { Redraw(); };
    }

    public void SetValues(IReadOnlyList<double> values, double? fixedMax = null)
    {
        _values.Clear();
        int start = Math.Max(0, values.Count - 400);
        for (int i = start; i < values.Count; i++) _values.Add(values[i]);
        double mx = fixedMax ?? (_values.Count == 0 ? 1 : _values.Max());
        if (mx <= 0) mx = 1;
        _max = mx;
        CurrentMaxValue = mx;
        Redraw();
    }

    public void Clear() { _values.Clear(); Redraw(); }

    private void Redraw()
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        double left = 6, right = w - 6, top = 8, bottom = h - 8;
        _maxLine.X1 = left; _maxLine.X2 = right; _maxLine.Y1 = top; _maxLine.Y2 = top;
        var pts = new PointCollection();
        if (_values.Count == 0) { _line.Points = pts; return; }
        int n = _values.Count;
        double max = _max <= 0 ? 1 : _max;
        for (int i = 0; i < n; i++)
        {
            double x = n == 1 ? right : left + (right - left) * i / (n - 1);
            double y = bottom - (bottom - top) * Math.Clamp(_values[i] / max, 0, 1);
            pts.Add(new Point(x, y));
        }
        _line.Points = pts;
    }
}

public sealed class PerfPage : Page
{
    private readonly StackPanel _root = new() { Spacing = 12 };
    private readonly List<PerfSample> _samples = new();
    private readonly TextBlock _liveText = new() { FontSize = 13, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary"), TextWrapping = TextWrapping.Wrap };
    private readonly MiniChart _cpuChart = new("#4F8CFF");
    private readonly MiniChart _memChart = new("#A78BFA");
    private readonly MiniChart _fpsChart = new("#22C55E");
    private readonly MiniChart _batteryChart = new("#F59E0B");
    private readonly MiniChart _tempChart = new("#EF4444");
    private readonly MiniChart _netChart = new("#06B6D4");
    private readonly StackPanel _tablePanel = new() { Spacing = 2 };
    private readonly TextBlock _sampleCount = new() { FontSize = 12, Foreground = Kit.B("HkTextSecondary") };
    private Func<string?, Task<string>> _pickDevice = null!;
    private readonly ComboBox _appCombo = new() { MinWidth = 320, PlaceholderText = "先选择设备并刷新应用列表" };
    private readonly ComboBox _intervalCombo = Kit.Combo(new[] { "500 ms", "1000 ms（默认）", "2000 ms", "5000 ms" }, 1);
    private readonly Button _toggleBtn = null!;
    private readonly Button _csvBtn = null!;
    private bool _hooked;
    private string _lastSerial = "";

    public PerfPage()
    {
        _cpuChart.ValueFormat = "0.0"; _cpuChart.Unit = "%";
        _memChart.ValueFormat = "0.0"; _memChart.Unit = "MB";
        _fpsChart.ValueFormat = "0.0"; _fpsChart.Unit = "fps";
        _batteryChart.ValueFormat = "0"; _batteryChart.Unit = "%";
        _tempChart.ValueFormat = "0.0"; _tempChart.Unit = "°C";
        _netChart.ValueFormat = "0.0"; _netChart.Unit = "KB/s";

        try { _pickDevice = null!; } catch { }
        var (devPanel, _, pick) = Kit.DeviceSelector();
        _pickDevice = pick;
        _root.Children.Add(Kit.Row(10, Kit.Title("性能监控"), Kit.Pill("实时采样 · 曲线图")));
        _root.Children.Add(Kit.Cap("通过 hdc shell 采样设备的 CPU、内存（PSS/RSS）、FPS、电量、温度、电流与网络吞吐，绘制实时曲线并支持导出 CSV。FPS 依赖设备侧帧统计，部分设备可能显示 0。"));
        var refreshAppsBtn = Kit.Btn("刷新应用列表", async () =>
        {
            try
            {
                var serial = await _pickDevice(null);
                _lastSerial = serial;
                await LoadAppsAsync(serial);
            }
            catch (Exception ex) { Ui.Warn(ex.Message); }
        });
        _toggleBtn = Kit.Primary("开始监控", async () => await ToggleAsync());
        _csvBtn = Kit.Btn("导出 CSV…", async () => await ExportCsvAsync());
        _csvBtn.IsEnabled = false;
        _root.Children.Add(Kit.Card(
            Kit.WrapRow(6, devPanel, refreshAppsBtn),
            Kit.WrapRow(6, _appCombo, Kit.Cap("采样间隔："), _intervalCombo, _toggleBtn, Kit.Btn("清空数据", ClearAll), _csvBtn, Kit.Btn("打开日志目录", () => Ui.OpenFolder(ToolLocator.LogDir))),
            _status));
        _root.Children.Add(Kit.Card(Kit.Col(4, Kit.Cap("当前实时数据"), _liveText)));
        var charts = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        charts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        charts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void AddChart(UIElement chart, string title, int row, int col)
        {
            var card = Kit.Card(Kit.Col(4, new TextBlock { Text = title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Kit.B("HkText") }, chart));
            Grid.SetRow(card, row); Grid.SetColumn(card, col); charts.Children.Add(card);
        }
        for (int i = 0; i < 3; i++) charts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddChart(_cpuChart, "CPU 占用（%）", 0, 0); AddChart(_memChart, "内存（MB）", 0, 1);
        AddChart(_fpsChart, "帧率 FPS", 1, 0); AddChart(_batteryChart, "电量（%）", 1, 1);
        AddChart(_tempChart, "温度（°C）", 2, 0); AddChart(_netChart, "网络吞吐（KB/s）", 2, 1);
        _root.Children.Add(charts);
        var tableCard = Kit.Card(Kit.Col(6, Kit.Row(8, Kit.Section("采样明细"), _sampleCount), new ScrollViewer { Content = _tablePanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 320 }));
        _root.Children.Add(tableCard);
        Content = Kit.Scroll(_root);
        Loaded += (_, _) =>
        {
            if (!_hooked)
            {
                _hooked = true;
                PerfService.Shared.Sampled += OnSampled;
                PerfService.Shared.StatusChanged += OnStatusChanged;
            }
            UpdateToggleText();
        };
        Unloaded += (_, _) =>
        {
            if (_hooked)
            {
                _hooked = false;
                PerfService.Shared.Sampled -= OnSampled;
                PerfService.Shared.StatusChanged -= OnStatusChanged;
            }
            StopInternal();
        };
        UpdateToggleText();
    }

    private async Task LoadAppsAsync(string serial)
    {
        _appCombo.Items.Clear();
        _appCombo.Items.Add(new ComboBoxItem { Content = "系统整体（other CPU / 无特定进程）", Tag = "" });
        try
        {
            _status.Text = "正在读取设备应用列表…";
            var apps = await DeviceService.Shared.GetInstalledAppsAsync(serial, false);
            foreach (var a in apps.OrderBy(a => a.Label))
                _appCombo.Items.Add(new ComboBoxItem { Content = $"{(string.IsNullOrWhiteSpace(a.Label) ? a.BundleName : a.Label)}  ·  {a.BundleName}", Tag = a.BundleName });
            _appCombo.SelectedIndex = 0;
            _status.Text = $"已加载 {apps.Count} 个第三方应用，选择一个应用后开始监控。";
        }
        catch (Exception ex) { _status.Text = "读取应用列表失败：" + ex.Message; }
    }

    private int IntervalMs => _intervalCombo.SelectedIndex switch { 0 => 500, 1 => 1000, 2 => 2000, 3 => 5000, _ => 1000 };

    private async Task ToggleAsync()
    {
        var svc = PerfService.Shared;
        if (svc.IsRunning)
        {
            await svc.StopAsync();
            UpdateToggleText();
            _status.Text = $"已停止监控，共采集 {_samples.Count} 个样本。";
            return;
        }
        string serial;
        try { serial = await _pickDevice(null); } catch (Exception ex) { Ui.Warn(ex.Message); return; }
        if (serial != _lastSerial || _appCombo.Items.Count <= 1) { _lastSerial = serial; await LoadAppsAsync(serial); }
        var bundle = (_appCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        ClearAll();
        try
        {
            await svc.StartAsync(serial, bundle, IntervalMs);
            _status.Text = $"● 监控中 · 设备 {serial} · 应用 {(string.IsNullOrEmpty(bundle) ? "（系统整体）" : bundle)} · 间隔 {IntervalMs}ms · 正在采样，请稍候…";
            _toggleBtn.Content = "停止监控";
            _toggleBtn.Style = (Style)Application.Current.Resources["HkDangerButton"];
            _csvBtn.IsEnabled = false;
        }
        catch (Exception ex) { _status.Text = "启动失败：" + ex.Message; Ui.Error(ex.Message); }
    }

    private void StopInternal()
    {
        if (PerfService.Shared.IsRunning)
        {
            try { PerfService.Shared.StopAsync().GetAwaiter().GetResult(); } catch { }
        }
    }

    private void UpdateToggleText()
    {
        bool running = PerfService.Shared.IsRunning;
        _toggleBtn.Content = running ? "停止监控" : "开始监控";
        _toggleBtn.Style = (Style)Application.Current.Resources[running ? "HkDangerButton" : "HkPrimaryButton"];
        if (!running) _status.Text = _samples.Count > 0 ? $"已停止，共采集 {_samples.Count} 个样本。" : "选择设备与应用后点击「开始监控」。";
    }

    private void OnStatusChanged(string s) => DispatcherQueue.TryEnqueue(() => { if (PerfService.Shared.IsRunning) _status.Text = $"● 监控中 · {s} · 间隔 {PerfService.Shared.IntervalMs}ms · PID {(PerfService.Shared.Pid > 0 ? PerfService.Shared.Pid.ToString() : "未找到（使用系统整体）")}"; });

    private void OnSampled(PerfSample sample)
    {
        DispatcherQueue.TryEnqueue(() => AddSample(sample));
    }

    private void AddSample(PerfSample s)
    {
        _samples.Add(s);
        if (_samples.Count > 20000) _samples.RemoveRange(0, 2000);
        _sampleCount.Text = $"共 {_samples.Count} 个样本 · 最新 {DateTimeOffset.FromUnixTimeMilliseconds(s.TimestampMs):HH:mm:ss}";
        _liveText.Text = $"FPS {s.Fps:0.#}   ·   CPU 应用 {s.CpuAppPercent:0.0}% / 其他 {s.CpuOtherPercent:0.0}%   ·   内存 PSS {s.MemoryPssMb:0.0} MB / RSS {s.MemoryRssMb:0.0} MB\n电量 {s.BatteryPercent:0}%   ·   温度 {s.TemperatureC:0.0} °C   ·   电流 {s.CurrentMa:0} mA   ·   网络 ↑ {s.NetUpKbps:0.0} KB/s  ↓ {s.NetDownKbps:0.0} KB/s   ·   已运行 {s.TimeSeconds:0}s";
        _cpuChart.SetValues(_samples.Select(x => x.CpuAppPercent + x.CpuOtherPercent).ToList());
        _memChart.SetValues(_samples.Select(x => x.MemoryPssMb).ToList());
        _fpsChart.SetValues(_samples.Select(x => x.Fps).ToList());
        _batteryChart.SetValues(_samples.Select(x => x.BatteryPercent).ToList(), 100);
        _tempChart.SetValues(_samples.Select(x => x.TemperatureC).ToList());
        _netChart.SetValues(_samples.Select(x => x.NetUpKbps + x.NetDownKbps).ToList());
        AddTableRow(s);
        _csvBtn.IsEnabled = _samples.Count > 0;
    }

    private void AddTableRow(PerfSample s)
    {
        _tablePanel.Children.Insert(0, new TextBlock
        {
            Text = $"{s.TimeSeconds,5:0}s  FPS {s.Fps,5:0.0}  CPU {s.CpuAppPercent,5:0.0}+{s.CpuOtherPercent,4:0.0}%  PSS {s.MemoryPssMb,6:0.0}M  RSS {s.MemoryRssMb,6:0.0}M  电量 {s.BatteryPercent,3:0}%  {s.TemperatureC,4:0.0}°C  {s.CurrentMa,5:0}mA  ↑{s.NetUpKbps,5:0.0} ↓{s.NetDownKbps,5:0.0} KB/s",
            FontFamily = new FontFamily("Consolas"), FontSize = 12, Foreground = Kit.B("HkText"), TextWrapping = TextWrapping.NoWrap, IsTextSelectionEnabled = true
        });
        while (_tablePanel.Children.Count > 60) _tablePanel.Children.RemoveAt(_tablePanel.Children.Count - 1);
    }

    private void ClearAll()
    {
        _samples.Clear();
        _cpuChart.Clear(); _memChart.Clear(); _fpsChart.Clear(); _batteryChart.Clear(); _tempChart.Clear(); _netChart.Clear();
        _tablePanel.Children.Clear();
        _sampleCount.Text = "共 0 个样本";
        _liveText.Text = "等待采样数据…";
        _csvBtn.IsEnabled = false;
    }

    private async Task ExportCsvAsync()
    {
        if (_samples.Count == 0) { Ui.Warn("暂无采样数据"); return; }
        var path = await Ui.PickSaveFileAsync(Ui.Hwnd, $"hdckit-perf-{DateTime.Now:yyyyMMdd-HHmmss}", ".csv", "CSV 表格");
        if (path == null) return;
        var sb = new StringBuilder();
        sb.AppendLine("time_s,timestamp_ms,fps,cpu_app_percent,cpu_other_percent,memory_pss_mb,memory_rss_mb,battery_percent,temperature_c,current_ma,net_up_kbps,net_down_kbps");
        foreach (var s in _samples)
            sb.AppendLine(string.Join(",", new[] { s.TimeSeconds, s.TimestampMs, s.Fps, s.CpuAppPercent, s.CpuOtherPercent, s.MemoryPssMb, s.MemoryRssMb, s.BatteryPercent, s.TemperatureC, s.CurrentMa, s.NetUpKbps, s.NetDownKbps }.Select(v => v.ToString("0.###", CultureInfo.InvariantCulture))));
        try
        {
            await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true));
            Ui.Success("CSV 已导出：" + path);
            Ui.OpenFolder(Path.GetDirectoryName(path) ?? "");
        }
        catch (Exception ex) { Ui.Error("导出失败：" + ex.Message); }
    }
}