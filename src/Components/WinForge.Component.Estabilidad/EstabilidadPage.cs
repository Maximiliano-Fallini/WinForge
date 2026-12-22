using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Estabilidad;

/// <summary>Página del componente, armada 100% en código (sin XAML compilado).</summary>
internal sealed class EstabilidadPage : Page
{
    private readonly IStabilityService _stabilityService;
    private readonly ISystemInfoService _systemInfoService;
    private readonly ILoggingService _loggingService;

    private readonly SolidColorBrush _accent;
    private readonly SolidColorBrush _secondary;
    private readonly SolidColorBrush _success;
    private readonly SolidColorBrush _warning;
    private readonly SolidColorBrush _error;
    private readonly SolidColorBrush _muted;

    private DispatcherQueueTimer? _samplingTimer;
    private DispatcherQueueTimer? _countdownTimer;
    private bool _sampling, _running, _subscribed, _loaded;
    private System.Diagnostics.PerformanceCounter? _cpuUsageCounter;

    private sealed class ChartPanel
    {
        public required Canvas Plot { get; init; }
        public required ScrollViewer Scroll { get; init; }
        public required Grid Inner { get; init; }
        public required Canvas YAxis { get; init; }
        public required TextBlock ValueText { get; init; }
        public required Grid Area { get; init; }
        public required MiniChart Chart { get; init; }
    }

    private ChartPanel? _usagePanel, _tempPanel, _powerPanel;

    private readonly ComboBox _testTypeCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Cargando..." };
    private readonly TextBox _durationBox = new() { Text = "0:30" };
    private readonly TextBlock _remainingText = new() { Text = "00:30.000", FontSize = 30, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly TextBlock _statusText = new() { Text = "Listo para iniciar", FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _liveValuesText = new() { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button _startButton;
    private readonly Button _stopButton;

    public EstabilidadPage(IServiceProvider services)
    {
        _stabilityService = (services.GetService(typeof(IStabilityService)) as IStabilityService)!;
        _systemInfoService = (services.GetService(typeof(ISystemInfoService)) as ISystemInfoService)!;
        _loggingService = (services.GetService(typeof(ILoggingService)) as ILoggingService)!;

        Bridge.Resolve();
        _accent = Bridge.Solid("AccentBrush");
        _secondary = Bridge.Solid("SecondaryTextBrush");
        _success = Bridge.Solid("SuccessBrush");
        _warning = Bridge.Solid("WarningBrush");
        _error = Bridge.Solid("ErrorBrush");
        _muted = Bridge.Solid("MutedBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        _remainingText.Foreground = _accent;
        _statusText.Foreground = _secondary;
        _liveValuesText.Foreground = _secondary;

        Border Card(FrameworkElement child) => new()
        {
            Background = cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = child
        };

        (Grid Card_, Canvas Plot, ScrollViewer Scroll, Grid Inner, Canvas YAxis, TextBlock Value, Grid Area, CheckBox Check, MiniChart Chart) BuildChartCard(
            string title, string glyph, string unit, double fixedMax, int colorKeyHex, Color color)
        {
            var plot = new Canvas { Width = 1200, Height = 160, Background = Bridge.Brush("ChartBackgroundBrush") };
            var hover = new Canvas { Width = 1200, Height = 160, IsHitTestVisible = false };
            var inner = new Grid { Width = 1200, Height = 160 };
            inner.Children.Add(plot);
            inner.Children.Add(hover);
            var scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, ZoomMode = ZoomMode.Disabled,
                Content = inner
            };
            var yAxis = new Canvas { Width = 40, Height = 160, VerticalAlignment = VerticalAlignment.Top, Background = Bridge.Brush("ChartBackgroundBrush") };
            var area = new Grid { ColumnSpacing = 10 };
            area.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            area.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            area.Children.Add(yAxis);
            Grid.SetColumn(scroll, 1);
            area.Children.Add(scroll);

            var value = new TextBlock { Text = $"--{unit}", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center };
            var checkGlyph = new FontIcon { Glyph = glyph, FontSize = 15, Foreground = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center };
            var checkLabel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            checkLabel.Children.Add(checkGlyph);
            checkLabel.Children.Add(new TextBlock { Text = Bridge.T(title), FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            var check = new CheckBox { Content = checkLabel, VerticalAlignment = VerticalAlignment.Center, IsChecked = true };

            var header = new Grid { ColumnSpacing = 10 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(check);
            Grid.SetColumn(value, 1);
            header.Children.Add(value);

            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(header);
            stack.Children.Add(area);

            var chart = new MiniChart(plot, hover, yAxis, scroll, inner, color, fixedMax, unit);
            check.Checked += (s, e) => area.Visibility = Visibility.Visible;
            check.Unchecked += (s, e) => area.Visibility = Visibility.Collapsed;

            return (new Grid { Children = { Card(stack) } }, plot, scroll, inner, yAxis, value, area, check, chart);
        }

        var usageColor = Bridge.Solid("MetricUsageBrush").Color;
        var tempColor = Bridge.Solid("MetricTempBrush").Color;
        var powerColor = Bridge.Solid("MetricPowerBrush").Color;

        var usage = BuildChartCard("Uso de CPU", "\uE950", "%", 100, 0, usageColor);
        var temp = BuildChartCard("Temperatura del CPU", "\uE9CA", "°C", 100, 0, tempColor);
        var power = BuildChartCard("Potencia del CPU (W)", "\uEC4A", "W", 0, 0, powerColor);
        _usagePanel = MakePanel(usage.Plot, usage.Scroll, usage.Inner, usage.YAxis, usage.Value, usage.Area, usage.Chart);
        _tempPanel = MakePanel(temp.Plot, temp.Scroll, temp.Inner, temp.YAxis, temp.Value, temp.Area, temp.Chart);
        _powerPanel = MakePanel(power.Plot, power.Scroll, power.Inner, power.YAxis, power.Value, power.Area, power.Chart);

        // ===== Configuración del test =====
        _startButton = new Button
        {
            Content = Bridge.T("Empezar test"), Background = _accent, Foreground = Bridge.Solid("AccentForegroundBrush"),
            FontWeight = FontWeights.SemiBold, CornerRadius = new CornerRadius(6), Padding = new Thickness(20, 9, 20, 9), MinWidth = 140
        };
        _stopButton = new Button
        {
            Content = Bridge.T("Detener test"), IsEnabled = false, CornerRadius = new CornerRadius(6), Padding = new Thickness(20, 9, 20, 9),
            MinWidth = 140, Background = _error, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontWeight = FontWeights.SemiBold
        };
        _durationBox.BeforeTextChanging += (s, args) => args.Cancel = args.NewText.Any(c => c != '.' && c != ':' && !char.IsDigit(c));

        var cfgHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        cfgHeader.Children.Add(new FontIcon { Glyph = "\uE9D2", FontSize = 16, Foreground = _accent, VerticalAlignment = VerticalAlignment.Center });
        cfgHeader.Children.Add(new TextBlock { Text = Bridge.T("Test de estabilidad"), FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        StackPanel Field(string label, FrameworkElement input, string? hint = null)
        {
            var s = new StackPanel { Spacing = 6 };
            s.Children.Add(new TextBlock { Text = Bridge.T(label), FontSize = 12, Foreground = _secondary });
            s.Children.Add(input);
            if (hint != null) s.Children.Add(new TextBlock { Text = Bridge.T(hint), FontSize = 11, Foreground = _secondary });
            return s;
        }
        var fields = new Grid { ColumnSpacing = 12 };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fields.Children.Add(Field("Tipo de test", _testTypeCombo));
        var durationField = Field("Duración (min:seg)", _durationBox, "Ej: 0:30 · 10:30.5 · 1:15:00.25");
        Grid.SetColumn(durationField, 1);
        fields.Children.Add(durationField);

        var timeBox = new Grid { ColumnSpacing = 16 };
        timeBox.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        timeBox.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var remainingStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        remainingStack.Children.Add(new TextBlock { Text = Bridge.T("Tiempo restante"), FontSize = 12, Foreground = _secondary });
        remainingStack.Children.Add(_remainingText);
        timeBox.Children.Add(remainingStack);
        var statusStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        statusStack.Children.Add(_statusText);
        statusStack.Children.Add(_liveValuesText);
        Grid.SetColumn(statusStack, 1);
        timeBox.Children.Add(statusStack);
        var timeCard = new Border { Background = cardBg, CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Child = timeBox };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        buttons.Children.Add(_startButton);
        buttons.Children.Add(_stopButton);

        var cfgStack = new StackPanel { Spacing = 12 };
        cfgStack.Children.Add(cfgHeader);
        cfgStack.Children.Add(new TextBlock
        {
            Text = Bridge.T("Pone todos los núcleos al 100% con la carga elegida mientras se monitorean uso, temperatura, potencia y frecuencia. El test termina solo al cumplirse la duración o al presionar Detener."),
            FontSize = 12, Foreground = _secondary, TextWrapping = TextWrapping.Wrap
        });
        cfgStack.Children.Add(fields);
        cfgStack.Children.Add(timeCard);
        cfgStack.Children.Add(buttons);
        var cfgCard = Card(cfgStack);

        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        root.Children.Add(usage.Card_);
        root.Children.Add(temp.Card_);
        root.Children.Add(power.Card_);
        root.Children.Add(cfgCard);
        Content = new ScrollViewer { Background = Bridge.Brush("AppBackgroundBrush"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = root };

        _startButton.Click += StartTestButton_Click;
        _stopButton.Click += (s, e) => _stabilityService.Stop();

        Loaded += (s, e) => OnPageLoaded();
        Unloaded += (s, e) => OnPageUnloaded();
    }

    private static ChartPanel MakePanel(Canvas plot, ScrollViewer scroll, Grid inner, Canvas yAxis, TextBlock value, Grid area, MiniChart chart) => new()
    {
        Plot = plot, Scroll = scroll, Inner = inner, YAxis = yAxis, ValueText = value, Area = area, Chart = chart
    };

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        LoadTestTypes();
    }

    private void OnPageLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        RestoreRunningState();
        Subscribe();
        StartSampling();
    }

    private void OnPageUnloaded()
    {
        if (!_loaded) return;
        _loaded = false;
        Unsubscribe();
        _samplingTimer?.Stop();
        _countdownTimer?.Stop();
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        _stabilityService.TestCompleted += OnTestCompleted;
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _stabilityService.TestCompleted -= OnTestCompleted;
    }

    private void StartSampling()
    {
        if (_samplingTimer == null)
        {
            _samplingTimer = DispatcherQueue.CreateTimer();
            _samplingTimer.Interval = TimeSpan.FromSeconds(1);
            _samplingTimer.Tick += (s, e) => { if (!_sampling) _ = SampleAsync(); };
        }
        _samplingTimer.Start();
        _ = SampleAsync();
    }

    private async Task SampleAsync()
    {
        if (_sampling) return;
        _sampling = true;
        try
        {
            var data = await Task.Run(() =>
            {
                double usage = 0;
                try
                {
                    if (_cpuUsageCounter == null)
                    {
                        _cpuUsageCounter = new System.Diagnostics.PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                        _cpuUsageCounter.NextValue();
                    }
                    usage = Math.Max(0, _cpuUsageCounter.NextValue());
                }
                catch { }

                double temp = 0, power = 0, freq = 0;
                try { temp = _systemInfoService.GetCpuTemperatureFresh(); } catch { }
                try { power = _systemInfoService.GetCpuPower(); } catch { }
                try { freq = _systemInfoService.GetCpuFrequency(); } catch { }
                return (usage, temp, power, freq);
            });

            var now = DateTime.Now;
            _usagePanel?.Chart.AddSample(now, Math.Clamp(data.usage, 0, 100));
            if (data.temp > 0) _tempPanel?.Chart.AddSample(now, Math.Min(data.temp, 100));
            _powerPanel?.Chart.AddSample(now, Math.Clamp(data.power, 0, 1000));

            _usagePanel!.ValueText.Text = $"{data.usage:F0}%";
            _tempPanel!.ValueText.Text = data.temp > 0 ? $"{data.temp:F0}°C" : "--°C";
            _tempPanel.ValueText.Foreground = data.temp >= 90 ? _error : data.temp >= 85 ? _warning : Bridge.Solid("MetricTempBrush");
            _powerPanel!.ValueText.Text = data.power > 0 ? $"{data.power:F0} W" : "-- W";
            _liveValuesText.Text = Bridge.T("Uso {0}% · {1}°C · {2} W · {3} MHz", $"{data.usage:F0}", $"{data.temp:F0}", $"{data.power:F0}", $"{data.freq:F0}");

            if (_running)
            {
                var last = _stabilityService.LastSample;
                if (last != null) _remainingText.Text = FormatTime(last.Remaining);
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error muestreando métricas en estabilidad: {ex.Message}");
        }
        finally
        {
            _sampling = false;
        }
    }

    private void LoadTestTypes()
    {
        var current = _testTypeCombo.SelectedItem is ComboBoxItem { Tag: StabilityTestType t } ? t : (StabilityTestType?)null;
        _testTypeCombo.Items.Clear();
        foreach (var (type, label) in _stabilityService.GetAvailableTestTypes())
            _testTypeCombo.Items.Add(new ComboBoxItem { Content = Bridge.T(label), Tag = type });
        if (current is { } keep && _stabilityService.GetAvailableTestTypes().Any(x => x.Type == keep))
            _testTypeCombo.SelectedItem = _testTypeCombo.Items.OfType<ComboBoxItem>().First(i => (StabilityTestType)i.Tag! == keep);
        else if (_testTypeCombo.Items.Count > 0)
            _testTypeCombo.SelectedIndex = 0;
    }

    private static bool TryParseDuration(string text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();

        if (text.Contains(':'))
        {
            var parts = text.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || parts.Length > 3) return false;
            if (parts.Any(p => !double.TryParse(p, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))) return false;
            var nums = parts.Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            if (nums.Any(n => n < 0)) return false;
            if (parts.Length == 2)
            {
                if (nums[1] >= 60) return false;
                duration = TimeSpan.FromMinutes(nums[0]) + TimeSpan.FromSeconds(nums[1]);
            }
            else
            {
                if (nums[1] >= 60 || nums[2] >= 60) return false;
                duration = TimeSpan.FromHours(nums[0]) + TimeSpan.FromMinutes(nums[1]) + TimeSpan.FromSeconds(nums[2]);
            }
        }
        else
        {
            if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double minutes) || minutes < 0) return false;
            duration = TimeSpan.FromMinutes(minutes);
        }

        return duration >= TimeSpan.FromMilliseconds(100) && duration <= TimeSpan.FromMinutes(1440);
    }

    private void StartTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (_testTypeCombo.SelectedItem is not ComboBoxItem { Tag: StabilityTestType type })
        {
            ShowStatus("Error", Bridge.T("Elegí un tipo de test."));
            return;
        }
        if (!TryParseDuration(_durationBox.Text, out var duration))
        {
            ShowStatus("Error", Bridge.T("Duración inválida: usá min:seg.mmm (0:30 · 10:30.5 · 1:15:00.25), entre 0.1 s y 1440 min."));
            return;
        }

        _usagePanel?.Chart.Clear();
        _tempPanel?.Chart.Clear();
        _powerPanel?.Chart.Clear();

        _remainingText.Text = FormatTime(duration);
        ShowStatus("Running", Bridge.T("Iniciando..."));
        SetRunningUi(true);
        _stabilityService.Start(type, duration);
        StartCountdown();
    }

    private void SetRunningUi(bool running)
    {
        _running = running;
        _startButton.IsEnabled = !running;
        _stopButton.IsEnabled = running;
        _testTypeCombo.IsEnabled = !running;
        _durationBox.IsEnabled = !running;
    }

    private void RestoreRunningState()
    {
        if (_stabilityService.IsRunning)
        {
            SetRunningUi(true);
            StartCountdown();
            ShowStatus("Running", Bridge.T("Test en ejecución..."));
        }
        else
        {
            SetRunningUi(false);
            _remainingText.Text = FormatTime(TryParseDuration(_durationBox.Text, out var d) ? d : TimeSpan.FromSeconds(30));
            ShowStatus("Muted", Bridge.T("Listo para iniciar"));
        }
    }

    private void StartCountdown()
    {
        if (_countdownTimer == null)
        {
            _countdownTimer = DispatcherQueue.CreateTimer();
            _countdownTimer.Interval = TimeSpan.FromMilliseconds(50);
            _countdownTimer.Tick += (s, e) =>
            {
                if (!_running) return;
                var remaining = _stabilityService.Duration - (DateTime.Now - _stabilityService.StartTime);
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                _remainingText.Text = FormatTime(remaining);
            };
        }
        _countdownTimer.Start();
    }

    private void OnTestCompleted(StabilityTestResult result)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_running && !result.Completed) return;
            SetRunningUi(false);
            _countdownTimer?.Stop();
            _remainingText.Text = "00:00.000";
            if (result.Completed)
                ShowStatus("Success", Bridge.T("Test completado · uso máx {0}% · temp máx {1}°C · potencia máx {2} W",
                    $"{result.MaxUsagePercent:F0}", $"{result.MaxTempCelsius:F0}", $"{result.MaxPowerWatts:F0}"));
            else
                ShowStatus("Warning", Bridge.T("Test detenido manualmente."));
        });
    }

    private static string FormatTime(TimeSpan t)
        => t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}.{t.Milliseconds:D3}"
            : $"{(int)t.TotalMinutes:D2}:{t.Seconds:D2}.{t.Milliseconds:D3}";

    private void ShowStatus(string kind, string text)
    {
        _statusText.Text = kind switch { "Success" => "✓ " + text, "Error" => "✗ " + text, "Warning" => "⚠ " + text, _ => text };
        _statusText.Foreground = kind switch
        {
            "Success" => _success, "Error" => _error, "Warning" => _warning, "Running" => _accent, _ => _muted
        };
    }

    // ===================== Gráfico reutilizable =====================

    private sealed class MiniChart
    {
        private const int MaxSamples = 1800;
        private const double PxPerSample = 11.0;
        private const double PlotTop = 14;
        private const double PlotBottom = 130;
        private const double CanvasHeight = 160;

        private readonly Canvas _plot;
        private readonly Canvas _hover;
        private readonly Canvas _yAxis;
        private readonly ScrollViewer _scroll;
        private readonly Grid _inner;
        private Color _color;
        private SolidColorBrush _brush;
        private readonly double _fixedMax;
        private readonly string _unit;
        private readonly List<(DateTime Time, double Value)> _history = new();
        private double _yMax = 100;
        private double _lastYAxisMax = -1;
        private double _chartWidth = 1200;
        private bool _atRightEdge = true;

        public MiniChart(Canvas plot, Canvas hover, Canvas yAxis, ScrollViewer scroll, Grid inner, Color color, double fixedMax, string unit)
        {
            _plot = plot;
            _hover = hover;
            _yAxis = yAxis;
            _scroll = scroll;
            _inner = inner;
            _color = color;
            _brush = new SolidColorBrush(color);
            _fixedMax = fixedMax;
            _unit = unit;

            _scroll.ViewChanged += (s, e) => _atRightEdge = _scroll.HorizontalOffset >= _scroll.ScrollableWidth - (PxPerSample + 2);
            _scroll.SizeChanged += (s, e) =>
            {
                if (_chartWidth < _scroll.ViewportWidth - 1) Redraw();
                if (_atRightEdge) ScrollToLatest();
            };
            Redraw();
        }

        public void Clear()
        {
            _history.Clear();
            _yMax = _fixedMax > 0 ? _fixedMax : 100;
            _lastYAxisMax = -1;
            _chartWidth = 1200;
            _plot.Children.Clear();
            _hover.Children.Clear();
            _yAxis.Children.Clear();
            _plot.Width = _chartWidth;
            _hover.Width = _chartWidth;
            _inner.Width = _chartWidth;
            Redraw();
        }

        public void AddSample(DateTime time, double value)
        {
            if (!double.IsFinite(value) || value < 0) return;
            _history.Add((time, value));
            if (_history.Count > MaxSamples) _history.RemoveAt(0);
            Redraw();
        }

        private double MapY(double v) => Math.Clamp(PlotBottom - (v / Math.Max(1, _yMax)) * (PlotBottom - PlotTop), PlotTop - 40, PlotBottom + 40);
        private double XOf(int i) => i * PxPerSample;

        private IEnumerable<double> YTicks()
        {
            for (double v = 0; v <= _yMax + 0.5; v += 25) yield return v;
            if (Math.Abs(_yMax % 25) > 0.5) yield return _yMax;
        }

        private void Redraw()
        {
            if (_fixedMax > 0) _yMax = _fixedMax;
            else
            {
                int windowStart = Math.Max(0, _history.Count - 120);
                double windowMax = 0;
                for (int i = windowStart; i < _history.Count; i++) windowMax = Math.Max(windowMax, _history[i].Value);
                _yMax = Math.Max(25, Math.Ceiling((windowMax + 10) / 25.0) * 25.0);
            }

            double viewport = _scroll.ViewportWidth > 10 ? _scroll.ViewportWidth : 600;
            _chartWidth = Math.Min(MaxSamples * PxPerSample, Math.Max(viewport, _history.Count * PxPerSample));
            _plot.Width = _chartWidth;
            _hover.Width = _chartWidth;
            _inner.Width = _chartWidth;

            _plot.Children.Clear();
            var grid = Bridge.Solid("ChartGridBrush");
            foreach (double v in YTicks())
            {
                var line = new Rectangle { Width = _chartWidth, Height = 1, Fill = grid };
                Canvas.SetTop(line, MapY(v));
                _plot.Children.Add(line);
            }
            int? lastFive = null;
            for (int i = 0; i < _history.Count; i++)
            {
                int five = _history[i].Time.Second / 5;
                if (lastFive != five)
                {
                    var vl = new Rectangle { Width = 1, Height = PlotBottom - PlotTop, Fill = grid };
                    Canvas.SetLeft(vl, XOf(i));
                    Canvas.SetTop(vl, PlotTop);
                    _plot.Children.Add(vl);
                    lastFive = five;
                }
            }
            DrawLine();
            DrawTimeLabels();
            DrawYAxis();
            if (_atRightEdge) ScrollToLatest();
        }

        private void DrawLine()
        {
            if (_history.Count == 0) return;
            if (_history.Count == 1)
            {
                var dot = new Ellipse { Width = 6, Height = 6, Fill = _brush };
                Canvas.SetLeft(dot, XOf(0) - 3);
                Canvas.SetTop(dot, MapY(_history[0].Value) - 3);
                _plot.Children.Add(dot);
                return;
            }
            var fillPts = new PointCollection { new Point(XOf(0), PlotBottom) };
            for (int i = 0; i < _history.Count; i++) fillPts.Add(new Point(XOf(i), MapY(_history[i].Value)));
            fillPts.Add(new Point(XOf(_history.Count - 1), PlotBottom));
            fillPts.Add(new Point(XOf(_history.Count - 1), PlotBottom));
            _plot.Children.Add(new Polygon { Points = fillPts, Fill = new SolidColorBrush(Color.FromArgb(0x2E, _color.R, _color.G, _color.B)) });

            var pts = new PointCollection();
            for (int i = 0; i < _history.Count; i++) pts.Add(new Point(XOf(i), MapY(_history[i].Value)));
            _plot.Children.Add(new Polyline { Points = pts, Stroke = _brush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round });
        }

        private void DrawTimeLabels()
        {
            if (_history.Count == 0) return;
            var label = Bridge.Solid("ChartAxisTextBrush");
            int? lastFive = _history[0].Time.Second / 5;
            double lastLabelX = double.NegativeInfinity;
            for (int i = 0; i < _history.Count; i++)
            {
                var t = _history[i].Time;
                int five = t.Second / 5;
                if (lastFive == five) continue;
                lastFive = five;
                double x = XOf(i);
                if (x < 28 || x > _chartWidth - 80) continue;
                if (x - lastLabelX < 55) continue;
                lastLabelX = x;
                var tb = new TextBlock { Text = t.ToString("HH:mm:ss"), FontSize = 10, Foreground = label };
                Canvas.SetLeft(tb, Math.Max(0, x - 24));
                Canvas.SetTop(tb, PlotBottom + 8);
                _plot.Children.Add(tb);
            }
            var now = new TextBlock { Text = _history[_history.Count - 1].Time.ToString("HH:mm:ss"), FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = label };
            Canvas.SetLeft(now, _chartWidth - 52);
            Canvas.SetTop(now, PlotBottom + 8);
            _plot.Children.Add(now);
        }

        private void DrawYAxis()
        {
            if (_yMax == _lastYAxisMax) return;
            _lastYAxisMax = _yMax;
            var label = Bridge.Solid("ChartAxisTextBrush");
            _yAxis.Children.Clear();
            foreach (double v in YTicks())
            {
                var tb = new TextBlock
                {
                    Text = $"{v:F0}{_unit}", FontSize = 10, Foreground = label, Width = 40, TextAlignment = TextAlignment.Center
                };
                Canvas.SetLeft(tb, 0);
                Canvas.SetTop(tb, Math.Max(0, MapY(v) - 7));
                _yAxis.Children.Add(tb);
            }
        }

        private void ScrollToLatest()
        {
            double target = Math.Max(0, _chartWidth - _scroll.ViewportWidth);
            EventHandler<object>? onLayout = null;
            onLayout = (s, e) =>
            {
                _scroll.LayoutUpdated -= onLayout;
                try { _scroll.ChangeView(target, null, null, true); }
                catch { }
            };
            _scroll.LayoutUpdated += onLayout;
        }
    }
}
