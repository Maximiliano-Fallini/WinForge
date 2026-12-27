using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Sensores;

/// <summary>Página del componente, armada 100% en código (sin XAML compilado).</summary>
internal sealed class SensoresPage : Page
{
    private readonly ISensorService _sensorService;
    private readonly ILoggingService _loggingService;
    private readonly INavigationService _navigationService;

    private readonly SolidColorBrush _accent;
    private readonly SolidColorBrush _secondary;
    private readonly SolidColorBrush _success;
    private readonly SolidColorBrush _warning;
    private readonly SolidColorBrush _error;
    private readonly SolidColorBrush _muted;
    private readonly SolidColorBrush _line;

    private DispatcherQueueTimer? _pollTimer;
    private bool _polling;
    private int _cpuMissingStreak;
    private bool _driverGateBypassed;
    private int _nextRow;

    private readonly Grid _sensorsGrid = new() { ColumnSpacing = 0 };
    private readonly TextBlock _statusText = new() { Text = "", FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly StackPanel _contentPanel = new() { Spacing = 0, Margin = new Thickness(24, 16, 24, 24) };
    private readonly Grid _driverGatePanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _driverGateStatus = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Border _driverBanner;
    private readonly TextBlock _bannerTitle = new() { FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _bannerDesc = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Button _openDriversBannerButton;
    private readonly Button _retryBannerButton;
    private readonly TextBlock _bannerStatus = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button _retryGateButton;

    private const double ValueColumnWidth = 100;

    private static readonly string[] CategoryOrder =
    {
        "Temperatura", "Distancia a TjMax", "Uso", "Velocidad de reloj",
        "Potencia", "Voltaje", "Ventiladores", "Control de ventiladores",
        "Datos", "Transferencia", "Otros"
    };

    private static readonly Dictionary<SensorGroupKind, string> GroupGlyphs = new()
    {
        [SensorGroupKind.Cpu] = "\uE950",
        [SensorGroupKind.Gpu] = "\uE7F4",
        [SensorGroupKind.Memory] = "\uE7F1",
        [SensorGroupKind.Motherboard] = "\uE772",
        [SensorGroupKind.Storage] = "\uEDA2",
        [SensorGroupKind.Other] = "\uE713"
    };

    private static readonly Dictionary<string, string> CategoryGlyphs = new()
    {
        ["Temperatura"] = "\uE9CA",
        ["Distancia a TjMax"] = "\uE9CA",
        ["Uso"] = "\uE908",
        ["Velocidad de reloj"] = "\uEC4A",
        ["Potencia"] = "\uE83E",
        ["Voltaje"] = "\uE945",
        ["Ventiladores"] = "\uE72E",
        ["Control de ventiladores"] = "\uE72E",
        ["Datos"] = "\uE965",
        ["Transferencia"] = "\uE880",
        ["Otros"] = "\uE713"
    };

    private sealed class RowView
    {
        public required TextBlock CurrentBlock { get; init; }
        public required TextBlock MinBlock { get; init; }
        public required TextBlock MaxBlock { get; init; }
        public required TextBlock AvgBlock { get; init; }
        public string LastCurrent = "", LastMin = "", LastMax = "", LastAvg = "";
    }

    private sealed class CategoryView
    {
        public required FontIcon Chevron { get; init; }
        public required List<UIElement> HeaderCells { get; init; }
        public required List<UIElement> Cells { get; init; }
        public Dictionary<string, RowView> Sensors { get; } = new();
        public bool IsExpanded { get; set; } = true;
    }

    private sealed class GroupView
    {
        public required string Name { get; init; }
        public required FontIcon Chevron { get; init; }
        public bool IsExpanded { get; set; } = true;
        public Dictionary<string, CategoryView> Categories { get; } = new();
    }

    private readonly List<GroupView> _groups = new();

    public SensoresPage(IServiceProvider services)
    {
        _sensorService = (services.GetService(typeof(ISensorService)) as ISensorService)!;
        _loggingService = (services.GetService(typeof(ILoggingService)) as ILoggingService)!;
        _navigationService = (services.GetService(typeof(INavigationService)) as INavigationService)!;

        Bridge.Resolve();
        _accent = Bridge.Solid("AccentBrush");
        _secondary = Bridge.Solid("SecondaryTextBrush");
        _success = Bridge.Solid("SuccessBrush");
        _warning = Bridge.Solid("WarningBrush");
        _error = Bridge.Solid("ErrorBrush");
        _muted = Bridge.Solid("MutedBrush");
        _line = Bridge.Solid("SensorGridLineBrush");

        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var groupFill = Bridge.Brush("SensorGroupFillBrush");
        var categoryFill = Bridge.Brush("SensorCategoryFillBrush");
        var buttonBg = Bridge.Brush("ButtonBackground");
        _bannerDesc.Foreground = _secondary;

        Border Card(FrameworkElement child) => new()
        {
            Background = cardBg, BorderBrush = _line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10), Child = child
        };
        Button ToolButton(string text)
        {
            var b = new Button
            {
                Content = Bridge.T(text), CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 8, 16, 8),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, MinWidth = 110, Background = buttonBg
            };
            return b;
        }

        // ===== Contenido: encabezado, estado, banner, acciones y grilla =====
        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 0, 0, 6) };
        headerRow.Children.Add(new FontIcon { Glyph = "\uE957", FontSize = 18, Foreground = _accent, VerticalAlignment = VerticalAlignment.Center });
        headerRow.Children.Add(new TextBlock { Text = Bridge.T("Monitor de sensores"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 18, VerticalAlignment = VerticalAlignment.Center });
        _statusText.Foreground = _secondary;

        _openDriversBannerButton = new Button { Content = Bridge.T("Abrir Configuración → Drivers"), Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 7, 14, 7), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        _openDriversBannerButton.Click += OpenDriversButton_Click;
        _retryBannerButton = new Button { Content = Bridge.T("Reintentar"), Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 7, 14, 7) };
        _retryBannerButton.Click += RetrySensorsButton_Click;
        var bannerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        bannerButtons.Children.Add(_openDriversBannerButton);
        bannerButtons.Children.Add(_retryBannerButton);
        _bannerStatus.Foreground = _secondary;
        var bannerStack = new StackPanel { Spacing = 8 };
        var bannerTitleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bannerTitleRow.Children.Add(new FontIcon { Glyph = "\uE7BA", FontSize = 16, Foreground = _accent, VerticalAlignment = VerticalAlignment.Center });
        bannerTitleRow.Children.Add(_bannerTitle);
        bannerStack.Children.Add(bannerTitleRow);
        bannerStack.Children.Add(_bannerDesc);
        bannerStack.Children.Add(bannerButtons);
        bannerStack.Children.Add(_bannerStatus);
        _driverBanner = new Border
        {
            Visibility = Visibility.Collapsed, Background = cardBg, BorderBrush = _line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10), Child = bannerStack
        };

        var expandGroups = ToolButton("Abrir grupos"); expandGroups.Click += (s, e) => { foreach (var g in _groups) SetGroupExpanded(g, true); };
        var expandCats = ToolButton("Abrir subgrupos"); expandCats.Click += (s, e) => { foreach (var g in _groups) foreach (var c in g.Categories.Values) SetCategoryExpanded(g, c, true); };
        var collapseGroups = ToolButton("Cerrar grupos"); collapseGroups.Click += (s, e) => { foreach (var g in _groups) SetGroupExpanded(g, false); };
        var collapseCats = ToolButton("Cerrar subgrupos"); collapseCats.Click += (s, e) => { foreach (var g in _groups) foreach (var c in g.Categories.Values) SetCategoryExpanded(g, c, false); };
        var colLeft = new StackPanel { Spacing = 6 }; colLeft.Children.Add(expandGroups); colLeft.Children.Add(expandCats);
        var colRight = new StackPanel { Spacing = 6 }; colRight.Children.Add(collapseGroups); colRight.Children.Add(collapseCats);
        var toolbar = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.Children.Add(colLeft);
        Grid.SetColumn(colRight, 1); toolbar.Children.Add(colRight);

        // ===== Grilla =====
        _sensorsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++)
            _sensorsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ValueColumnWidth) });

        Border HeaderCell(string text, int col, bool rightLine)
        {
            var b = new Border
            {
                BorderBrush = _line, BorderThickness = new Thickness(0, 0, rightLine ? 1 : 0, 1),
                Padding = new Thickness(8, 6, 8, 6), Background = groupFill,
                Child = new TextBlock { Text = Bridge.T(text), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextAlignment = col == 0 ? TextAlignment.Left : TextAlignment.Right, Foreground = _secondary }
            };
            Grid.SetColumn(b, col);
            return b;
        }

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++)
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ValueColumnWidth) });
        headerGrid.Children.Add(HeaderCell("Nombre", 0, true));
        headerGrid.Children.Add(HeaderCell("Actual", 1, true));
        headerGrid.Children.Add(HeaderCell("Mínimo", 2, true));
        headerGrid.Children.Add(HeaderCell("Máximo", 3, true));
        headerGrid.Children.Add(HeaderCell("Promedio", 4, false));

        var gridStack = new StackPanel { Spacing = 0 };
        gridStack.Children.Add(headerGrid);
        gridStack.Children.Add(_sensorsGrid);
        var gridCard = new Border
        {
            Background = cardBg, BorderBrush = _line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 0, 8), Child = gridStack
        };

        _contentPanel.Children.Add(headerRow);
        _contentPanel.Children.Add(_statusText);
        _contentPanel.Children.Add(_driverBanner);
        _contentPanel.Children.Add(toolbar);
        _contentPanel.Children.Add(gridCard);

        // ===== Puerta de entrada sin PawnIO =====
        _retryGateButton = new Button { Content = Bridge.T("Reintentar"), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 7, 14, 7) };
        _retryGateButton.Click += RetrySensorsGateButton_Click;
        var openDriversGate = new Button { Content = Bridge.T("Abrir Configuración → Drivers"), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 7, 14, 7), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        openDriversGate.Click += OpenDriversButton_Click;
        var continueWithout = new HyperlinkButton { Content = Bridge.T("Ver sensores disponibles sin PawnIO"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        continueWithout.Click += (s, e) =>
        {
            _driverGateBypassed = true;
            _driverGatePanel.Visibility = Visibility.Collapsed;
            _contentPanel.Visibility = Visibility.Visible;
            StartPolling();
            _ = PollOnceAsync();
        };

        var gateStack = new StackPanel { Spacing = 0, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(24) };
        var gateTitleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        gateTitleRow.Children.Add(new FontIcon { Glyph = "\uE950", FontSize = 20, Foreground = _accent, VerticalAlignment = VerticalAlignment.Center });
        gateTitleRow.Children.Add(new TextBlock { Text = Bridge.T("Monitor de sensores"), FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        gateStack.Children.Add(gateTitleRow);
        gateStack.Children.Add(new TextBlock { Text = Bridge.T("Falta el driver PawnIO"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 22, 0, 0) });
        gateStack.Children.Add(new TextBlock
        {
            Text = Bridge.T("El monitor necesita PawnIO para leer la temperatura, el reloj y la potencia del CPU. Es el mismo driver que usa LibreHardwareMonitor y se administra desde Configuración → Drivers."),
            FontSize = 13, Foreground = _secondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0)
        });
        gateStack.Children.Add(new TextBlock
        {
            Text = Bridge.T("Sin este driver, la temperatura, el reloj y la potencia del CPU aparecen vacíos."),
            FontSize = 12, Foreground = _warning, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0)
        });
        var gateButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 0) };
        gateButtons.Children.Add(openDriversGate);
        gateButtons.Children.Add(_retryGateButton);
        gateStack.Children.Add(gateButtons);
        gateStack.Children.Add(continueWithout);
        gateStack.Children.Add(_driverGateStatus);
        gateStack.Children.Add(new TextBlock
        {
            Text = Bridge.T("El driver PawnIO es compartido: sigue disponible aunque desinstales el monitor de sensores."),
            FontSize = 12, Foreground = _secondary, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 14, 0, 0)
        });
        var gateCard = new Border
        {
            Background = cardBg, BorderBrush = _line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(24), Child = gateStack
        };
        _driverGatePanel.Children.Add(gateCard);

        var host = new Grid();
        host.Children.Add(new ScrollViewer { Content = _contentPanel });
        host.Children.Add(_driverGatePanel);
        Content = new Grid { Background = Bridge.Brush("AppBackgroundBrush"), Children = { host } };

        Loaded += (s, e) => RefreshDriverGate();
        Unloaded += (s, e) => StopPolling();
    }

    private void RefreshDriverGate()
    {
        _driverGateStatus.Visibility = Visibility.Collapsed;
        bool installed = _sensorService.PawnIOInstalled;
        _driverGatePanel.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        _contentPanel.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;

        if (!installed)
        {
            StopPolling();
            return;
        }

        _driverGateBypassed = false;
        SetStatusOnce(Bridge.T("▶ Leyendo sensores..."), _accent);
        StartPolling();
        _ = PollOnceAsync();
    }

    private void OpenDriversButton_Click(object sender, RoutedEventArgs e)
    {
        try { _navigationService?.NavigateTo("configuracion", "drivers"); }
        catch (Exception ex) { _loggingService.LogWarning($"Monitor de sensores: no se pudo abrir Configuración → Drivers: {ex.Message}"); }
    }

    private async void RetrySensorsGateButton_Click(object sender, RoutedEventArgs e)
    {
        _retryGateButton.IsEnabled = false;
        _driverGateStatus.Visibility = Visibility.Collapsed;
        try
        {
            if (!_sensorService.PawnIOInstalled)
            {
                _driverGateStatus.Text = Bridge.T("Todavía no se detecta PawnIO. Instalalo desde Configuración → Drivers.");
                _driverGateStatus.Foreground = _warning;
                _driverGateStatus.Visibility = Visibility.Visible;
                return;
            }
            await Task.Run(() => _sensorService.Reinitialize());
            _loggingService.LogInfo("Monitor de sensores: lecturas reinicializadas tras detectar PawnIO.");
            RefreshDriverGate();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Monitor de sensores: reintento tras instalar PawnIO falló: {ex.Message}");
        }
        finally
        {
            _retryGateButton.IsEnabled = true;
        }
    }

    private void StartPolling()
    {
        if (_pollTimer == null)
        {
            _pollTimer = DispatcherQueue.CreateTimer();
            _pollTimer.Interval = TimeSpan.FromSeconds(1);
            _pollTimer.Tick += (s, e) => _ = PollOnceAsync();
        }
        _pollTimer.Start();
    }

    private void StopPolling() => _pollTimer?.Stop();

    private async Task PollOnceAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var groups = await Task.Run(() => _sensorService.GetSensorGroups());
            UpdateUi(groups);
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error leyendo sensores", ex);
            SetStatusOnce(Bridge.T("✗ No se pudieron leer los sensores: {0}", ex.Message), _error);
        }
        finally
        {
            _polling = false;
        }
    }

    private void UpdateUi(List<SensorGroupInfo> groups)
    {
        if (!_sensorService.IsAvailable)
        {
            SetStatusOnce(Bridge.T("✗ LibreHardwareMonitor no disponible en este equipo. Verificá que la app corre como administrador."), _error);
            return;
        }
        if (groups.Count == 0)
        {
            SetStatusOnce(Bridge.T("ℹ No se detectaron sensores en este equipo."), _warning);
            return;
        }

        _statusText.Visibility = Visibility.Collapsed;
        UpdateDriverBanner(groups);

        foreach (var group in groups)
        {
            var gv = _groups.FirstOrDefault(g => g.Name == group.Name);
            if (gv == null)
            {
                gv = BuildGroupHeader(group.Name, group.Kind);
                _groups.Add(gv);
            }

            foreach (var category in group.Categories.OrderBy(c => RankOf(c.Name)))
            {
                var cv = EnsureCategory(gv, category.Name);
                foreach (var sensor in category.Sensors)
                {
                    if (!cv.Sensors.TryGetValue(sensor.Name, out var row))
                        row = AddSensorRow(cv, sensor.Name);

                    var current = Fmt(sensor.Current, sensor.Unit);
                    var min = Fmt(sensor.Min, sensor.Unit);
                    var max = Fmt(sensor.Max, sensor.Unit);
                    var avg = Fmt(sensor.Average, sensor.Unit);

                    if (row.LastCurrent != current) { row.LastCurrent = current; row.CurrentBlock.Text = current; }
                    if (row.LastMin != min) { row.LastMin = min; row.MinBlock.Text = min; }
                    if (row.LastMax != max) { row.LastMax = max; row.MaxBlock.Text = max; }
                    if (row.LastAvg != avg) { row.LastAvg = avg; row.AvgBlock.Text = avg; }

                    var color = ColorFor(sensor);
                    if (!ReferenceEquals(row.CurrentBlock.Foreground, color))
                        row.CurrentBlock.Foreground = color;
                }
                ApplyCategoryVisibility(gv, cv);
            }
        }
    }

    private GroupView BuildGroupHeader(string groupName, SensorGroupKind kind)
    {
        var chevron = CreateChevron();
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(chevron);
        panel.Children.Add(new FontIcon
        {
            Glyph = GroupGlyphs.TryGetValue(kind, out var g) ? g : "\uE713",
            FontSize = 14, Foreground = _accent, VerticalAlignment = VerticalAlignment.Center
        });
        panel.Children.Add(new TextBlock { Text = groupName, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var header = new Border
        {
            Background = Bridge.Brush("SensorGroupFillBrush"), BorderBrush = _line, BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 8, 10, 8), Child = panel
        };
        Grid.SetColumnSpan(header, 5);
        int row = NextRow();
        Grid.SetRow(header, row);
        _sensorsGrid.Children.Add(header);

        var gv = new GroupView { Name = groupName, Chevron = chevron };
        header.Tapped += (s, e) => SetGroupExpanded(gv, !gv.IsExpanded);
        return gv;
    }

    private CategoryView EnsureCategory(GroupView gv, string categoryName)
    {
        if (gv.Categories.TryGetValue(categoryName, out var existing)) return existing;

        var chevron = CreateChevron();
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(chevron);
        panel.Children.Add(new FontIcon
        {
            Glyph = CategoryGlyphs.TryGetValue(categoryName, out var g) ? g : "\uE713",
            FontSize = 12, Foreground = _muted, VerticalAlignment = VerticalAlignment.Center
        });
        panel.Children.Add(new TextBlock { Text = categoryName, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = _muted, VerticalAlignment = VerticalAlignment.Center });

        var header = new Border
        {
            Background = Bridge.Brush("SensorCategoryFillBrush"), BorderBrush = _line, BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(24, 6, 10, 6), Child = panel
        };
        Grid.SetColumnSpan(header, 5);
        int row = NextRow();
        Grid.SetRow(header, row);
        _sensorsGrid.Children.Add(header);

        var cv = new CategoryView { Chevron = chevron, HeaderCells = new List<UIElement> { header }, Cells = new List<UIElement>() };
        gv.Categories[categoryName] = cv;
        header.Tapped += (s, e) => SetCategoryExpanded(gv, cv, !cv.IsExpanded);
        return cv;
    }

    private RowView AddSensorRow(CategoryView cv, string sensorName)
    {
        int row = NextRow();

        var name = new TextBlock
        {
            Text = sensorName, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = _muted
        };
        var nameCell = CreateCell(name, rightLine: true, column: 0, leftPad: 44);
        Grid.SetRow(nameCell, row);
        _sensorsGrid.Children.Add(nameCell);

        var current = CreateValueBlock();
        var currentCell = CreateCell(current, rightLine: true, column: 1);
        Grid.SetRow(currentCell, row);
        _sensorsGrid.Children.Add(currentCell);

        var min = CreateValueBlock();
        var minCell = CreateCell(min, rightLine: true, column: 2);
        Grid.SetRow(minCell, row);
        _sensorsGrid.Children.Add(minCell);

        var max = CreateValueBlock();
        var maxCell = CreateCell(max, rightLine: true, column: 3);
        Grid.SetRow(maxCell, row);
        _sensorsGrid.Children.Add(maxCell);

        var avg = CreateValueBlock();
        var avgCell = CreateCell(avg, rightLine: false, column: 4);
        Grid.SetRow(avgCell, row);
        _sensorsGrid.Children.Add(avgCell);

        cv.Cells.Add(nameCell); cv.Cells.Add(currentCell); cv.Cells.Add(minCell); cv.Cells.Add(maxCell); cv.Cells.Add(avgCell);
        var rv = new RowView { CurrentBlock = current, MinBlock = min, MaxBlock = max, AvgBlock = avg };
        cv.Sensors[sensorName] = rv;
        return rv;
    }

    private Border CreateCell(TextBlock content, bool rightLine, int column = 0, double leftPad = 8)
    {
        var cell = new Border
        {
            BorderBrush = _line, BorderThickness = new Thickness(0, 0, rightLine ? 1 : 0, 1),
            Padding = new Thickness(leftPad, 3, 8, 3), Child = content
        };
        Grid.SetColumn(cell, column);
        return cell;
    }

    private int NextRow()
    {
        int row = _nextRow++;
        while (_sensorsGrid.RowDefinitions.Count <= row)
            _sensorsGrid.RowDefinitions.Add(new RowDefinition());
        return row;
    }

    private FontIcon CreateChevron() => new()
    {
        Glyph = "\uE76C", FontSize = 10, Foreground = _muted, VerticalAlignment = VerticalAlignment.Center
    };

    private static void SetChevron(FontIcon chevron, bool open)
        => chevron.RenderTransform = open ? new RotateTransform { Angle = 90, CenterX = 5, CenterY = 5 } : null;

    private void SetGroupExpanded(GroupView gv, bool expanded)
    {
        gv.IsExpanded = expanded;
        SetChevron(gv.Chevron, expanded);
        foreach (var cv in gv.Categories.Values) ApplyCategoryVisibility(gv, cv);
    }

    private void SetCategoryExpanded(GroupView gv, CategoryView cv, bool expanded)
    {
        cv.IsExpanded = expanded;
        SetChevron(cv.Chevron, expanded);
        ApplyCategoryVisibility(gv, cv);
    }

    private void ApplyCategoryVisibility(GroupView gv, CategoryView cv)
    {
        bool groupOpen = gv.IsExpanded;
        foreach (var cell in cv.HeaderCells) cell.Visibility = groupOpen ? Visibility.Visible : Visibility.Collapsed;
        bool catOpen = groupOpen && cv.IsExpanded;
        foreach (var cell in cv.Cells) cell.Visibility = catOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private static int RankOf(string categoryName)
    {
        int index = Array.IndexOf(CategoryOrder, categoryName);
        return index < 0 ? CategoryOrder.Length : index;
    }

    private TextBlock CreateValueBlock() => new()
    {
        FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium, TextAlignment = TextAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center, Foreground = _muted
    };

    private static string Fmt(double? value, string unit)
    {
        if (!value.HasValue) return "—";
        var v = value.Value;
        if (unit == "MHz" && v >= 1000) return $"{v / 1000.0:F2} GHz";
        var text = Math.Abs(v) >= 100 ? v.ToString("F0") : v.ToString("F1");
        return string.IsNullOrEmpty(unit) ? text : $"{text} {unit}";
    }

    private SolidColorBrush ColorFor(SensorReadingInfo sensor)
    {
        if (sensor.Current is not double v) return _muted;
        switch (sensor.Kind)
        {
            case SensorReadingKind.Temperature:
                if (v >= 85) return _error;
                if (v >= 70) return _warning;
                return _success;
            case SensorReadingKind.Load:
                if (v >= 95) return _error;
                if (v >= 80) return _warning;
                return _success;
            case SensorReadingKind.Power:
            case SensorReadingKind.Voltage:
                return _accent;
            default:
                return _muted;
        }
    }

    private void UpdateDriverBanner(List<SensorGroupInfo> groups)
    {
        bool installed = _sensorService.PawnIOInstalled;
        if (!installed && !_driverGateBypassed)
        {
            _driverBanner.Visibility = Visibility.Collapsed;
            return;
        }

        var cpu = groups.FirstOrDefault(g => g.Kind == SensorGroupKind.Cpu);
        var temperatures = cpu?.Categories.FirstOrDefault(c => c.Name == "Temperatura")?.Sensors;
        bool missing = temperatures is { Count: > 0 } && temperatures.All(s => !s.Current.HasValue);

        _cpuMissingStreak = missing ? _cpuMissingStreak + 1 : 0;
        if (!missing || (installed && _cpuMissingStreak < 2))
        {
            _driverBanner.Visibility = Visibility.Collapsed;
            return;
        }

        _driverBanner.Visibility = Visibility.Visible;
        if (!installed)
        {
            _openDriversBannerButton.Visibility = Visibility.Visible;
            _retryBannerButton.Visibility = Visibility.Collapsed;
            _bannerTitle.Text = Bridge.T("Faltan lecturas del CPU");
            _bannerDesc.Text = Bridge.T("La GPU, la memoria y los discos se leen sin driver; la temperatura, el reloj y la potencia del CPU necesitan PawnIO. Se instala desde Configuración → Drivers.");
            return;
        }

        _openDriversBannerButton.Visibility = Visibility.Collapsed;
        _retryBannerButton.Visibility = Visibility.Visible;
        _bannerTitle.Text = Bridge.T("El CPU no entrega lecturas");
        _bannerDesc.Text = Bridge.T("PawnIO está instalado, pero el CPU todavía no entrega lecturas. Cerrá y volvé a abrir WinForge; si sigue, cerrá otros monitores de hardware y revisá la Integridad de memoria en Seguridad de Windows.");
    }

    private async void RetrySensorsButton_Click(object sender, RoutedEventArgs e)
    {
        _retryBannerButton.IsEnabled = false;
        try
        {
            await Task.Run(() => _sensorService.Reinitialize());
            _cpuMissingStreak = 0;
            RebuildGrid();
        }
        finally
        {
            _retryBannerButton.IsEnabled = true;
        }
    }

    private void RebuildGrid()
    {
        _sensorsGrid.Children.Clear();
        _sensorsGrid.RowDefinitions.Clear();
        _groups.Clear();
        _nextRow = 0;
        if (_contentPanel.Visibility == Visibility.Visible)
            _ = PollOnceAsync();
    }

    private void SetStatusOnce(string fullText, SolidColorBrush brush)
    {
        if (_statusText.Tag as string == fullText) return;
        _statusText.Tag = fullText;
        _statusText.Text = fullText;
        _statusText.Foreground = brush;
        _statusText.Visibility = Visibility.Visible;
    }
}
