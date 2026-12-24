using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace WinForge.Component.OverclockUsb;

internal static class I18n
{
    public static string T(string source) => Bridge.T(source);
    public static string T(string template, params object?[] args) => Bridge.T(template, args);
    public static event Action? LanguageChanged { add { } remove { } }
}

internal static class ThemeBrushes
{
    public static SolidColorBrush Get(string key) => Bridge.Solid(key);
    public static Brush GetSurface(string key) => Bridge.Brush(key);
    public static Brush Fill(string key) => Bridge.Brush(key);
}

internal static class Feedback
{
    public static SolidColorBrush AccentBrush => Bridge.Solid("AccentBrush");
    public static SolidColorBrush SuccessBrush => Bridge.Solid("SuccessBrush");
    public static SolidColorBrush ErrorBrush => Bridge.Solid("ErrorBrush");
    public static SolidColorBrush WarningBrush => Bridge.Solid("WarningBrush");
    public static SolidColorBrush MutedBrush => Bridge.Solid("SecondaryTextBrush");

    public static void Success(TextBlock t, string msg, bool persistent = false) => Show(t, "✓ " + Bridge.T(msg), SuccessBrush);
    public static void Error(TextBlock t, string msg, bool persistent = false) => Show(t, "✗ " + Bridge.T(msg), ErrorBrush);
    public static void Warning(TextBlock t, string msg, bool persistent = false) => Show(t, "⚠ " + Bridge.T(msg), WarningBrush);
    public static void Running(TextBlock t, string msg, bool persistent = false) => Show(t, Bridge.T(msg), AccentBrush);
    public static void Info(TextBlock t, string msg, bool persistent = false) => Show(t, Bridge.T(msg), MutedBrush);
    public static void Set(TextBlock t, string? text, SolidColorBrush? brush = null, bool persistent = false)
    {
        if (text == null) { t.Visibility = Visibility.Collapsed; return; }
        Show(t, text, brush ?? MutedBrush);
    }

    private static void Show(TextBlock t, string text, SolidColorBrush brush)
    {
        t.Text = text;
        t.Foreground = brush;
        t.Visibility = Visibility.Visible;
    }
}

internal sealed class MainWindowProxy
{
    public bool IsWindowVisible => true;
    public void HighlightNavigationPage(string pageKey) { }
}

internal static class App
{
    public static MainWindowProxy? MainWindowInstance => null;
}

internal sealed partial class OverclockUsbPage
{
    private Grid MainPanel = null!;
    private TextBlock StatusText = null!;
    private Border GuardBanner = null!;
    private TextBlock GuardTitleText = null!;
    private Border GuardVariantChip = null!;
    private TextBlock GuardVariantText = null!;
    private TextBlock GuardBodyText = null!;
    private Button GuardOpenButton = null!;
    private TextBlock GuardOpenButtonText = null!;
    private Button RefreshButton = null!;
    private Border SelectedDevicePanel = null!;
    private TextBlock SelectedDeviceName = null!;
    private TextBlock SelectedDeviceType = null!;
    private TextBlock SelectedDeviceNativeRate = null!;
    private TextBlock SelectedDeviceActiveRate = null!;
    private TextBlock SelectedDeviceFilterState = null!;
    private TextBlock SelectedDeviceBus = null!;
    private TextBlock SelectedDeviceInterval = null!;
    private Border LatencyTestCard = null!;
    private TextBlock LatencyTestTitle = null!;
    private ComboBox LatencyTestDeviceSelector = null!;
    private Button LatencyTestRunButton = null!;
    private FontIcon LatencyTestRunButtonIcon = null!;
    private TextBlock LatencyTestRunButtonLabel = null!;
    private ProgressRing LatencyTestProgress = null!;
    private Grid LatencyDemoHost = null!;
    private Border LatencyDemoBackdrop = null!;
    private Canvas LatencyDemoGridCanvas = null!;
    private ContentControl LatencyDemoStage = null!;
    private TextBlock LatencyTestHint = null!;
    private Grid LatencyLiveArea = null!;
    private Canvas LatencyLivePlot = null!;
    private ProgressBar LatencyLiveProgress = null!;
    private TextBlock LatencyLiveTimeText = null!;
    private TextBlock LatencyLiveCaptionText = null!;
    private TextBlock LatencyLiveHzText = null!;
    private TextBlock LatencyLiveAvgText = null!;
    private TextBlock LatencyLiveMinLabel = null!;
    private TextBlock LatencyLiveMinText = null!;
    private TextBlock LatencyLiveMaxText = null!;
    private TextBlock LatencyLiveSamplesLabel = null!;
    private TextBlock LatencyLiveSamplesText = null!;
    private TextBlock LatencyTestStatusText = null!;
    private StackPanel LatencyTestResultsHost = null!;
    private Grid HeaderHost = null!;
    private Grid HeaderGrid = null!;
    private ScrollViewer RowsScroll = null!;
    private StackPanel RowsPanel = null!;
    private ScrollBar HScrollBar = null!;
    private ScrollBar VScrollBar = null!;
    private StackPanel EmptyStatePanel = null!;
    private TextBlock EmptyStateText = null!;
    private Grid GatePanel = null!;
    private ScrollViewer GateScroll = null!;
    private TextBlock GateTitleText = null!;
    private TextBlock GateDescriptionText = null!;
    private Button OpenDriversButton = null!;
    private Button RetryDriverButton = null!;
    private TextBlock GateRetryStatusText = null!;
    private HyperlinkButton HidusbfAdvancedLink = null!;
    private TextBlock HowItWorksDetail = null!;

    private void SetupVisualTree()
    {
        Bridge.Resolve();
        var accent = Bridge.Solid("AccentBrush");
        var secondary = Bridge.Solid("SecondaryTextBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var line = Bridge.Brush("SensorGridLineBrush");

        TextBlock Lbl(string text) => new() { Text = Bridge.T(text), FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap };
        Border Card(FrameworkElement child) => new()
        {
            Background = cardBg, CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 10), Child = child
        };

        // ===== MainPanel =====
        var rootStack = new StackPanel { Spacing = 12, Margin = new Thickness(24, 16, 24, 24) };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new FontIcon { Glyph = "\uE88E", FontSize = 18, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(new TextBlock { Text = Bridge.T("Overclock USB"), FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        rootStack.Children.Add(header);

        StatusText = new TextBlock { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        rootStack.Children.Add(StatusText);

        // Banner HVCI
        GuardTitleText = new TextBlock { Text = "", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        GuardVariantText = new TextBlock { Text = "", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        GuardVariantChip = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 2, 6, 2), VerticalAlignment = VerticalAlignment.Center, Child = GuardVariantText };
        GuardBodyText = new TextBlock { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = secondary };
        GuardOpenButtonText = new TextBlock { Text = Bridge.T("Abrir Seguridad de Windows") };
        GuardOpenButton = new Button { Content = GuardOpenButtonText, CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 7, 14, 7), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        GuardOpenButton.Click += GuardOpenButton_Click;
        var guardTitleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        guardTitleRow.Children.Add(new FontIcon { Glyph = "\uE7BA", FontSize = 16, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        guardTitleRow.Children.Add(GuardTitleText);
        guardTitleRow.Children.Add(GuardVariantChip);
        var guardRow = new StackPanel { Spacing = 8 };
        guardRow.Children.Add(guardTitleRow);
        guardRow.Children.Add(GuardBodyText);
        guardRow.Children.Add(GuardOpenButton);
        GuardBanner = new Border
        {
            Background = cardBg, CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12), Visibility = Visibility.Collapsed, Child = guardRow
        };
        rootStack.Children.Add(GuardBanner);

        // Botón refrescar
        RefreshButton = new Button { Content = Bridge.T("Refrescar"), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 6, 14, 6), HorizontalAlignment = HorizontalAlignment.Left };
        RefreshButton.Click += RefreshButton_Click;
        rootStack.Children.Add(RefreshButton);

        // Panel del dispositivo seleccionado
        SelectedDeviceName = new TextBlock { FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        SelectedDeviceType = Lbl("");
        SelectedDeviceNativeRate = Lbl("");
        SelectedDeviceActiveRate = Lbl("");
        SelectedDeviceFilterState = Lbl("");
        SelectedDeviceBus = Lbl("");
        SelectedDeviceInterval = Lbl("");
        var deviceStack = new StackPanel { Spacing = 4 };
        deviceStack.Children.Add(SelectedDeviceName);
        deviceStack.Children.Add(SelectedDeviceType);
        deviceStack.Children.Add(SelectedDeviceNativeRate);
        deviceStack.Children.Add(SelectedDeviceActiveRate);
        deviceStack.Children.Add(SelectedDeviceFilterState);
        deviceStack.Children.Add(SelectedDeviceBus);
        deviceStack.Children.Add(SelectedDeviceInterval);
        SelectedDevicePanel = Card(deviceStack);
        SelectedDevicePanel.Visibility = Visibility.Collapsed;
        rootStack.Children.Add(SelectedDevicePanel);

        // Card de test de latencia
        LatencyTestTitle = new TextBlock { Text = Bridge.T("Test de latencia de entrada"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var latencyTitleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        latencyTitleRow.Children.Add(new FontIcon { Glyph = "\uE916", FontSize = 18, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        latencyTitleRow.Children.Add(LatencyTestTitle);
        var latencySubtitle = new TextBlock
        {
            Text = Bridge.T("Corré el test para ver si cada periférico sostiene su tasa."),
            FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap
        };
        var selectorLabel = new TextBlock { Text = Bridge.T("Dispositivo"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = secondary };
        LatencyTestDeviceSelector = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8), PlaceholderText = Bridge.T("Elegí un dispositivo")
        };
        LatencyTestDeviceSelector.SelectionChanged += LatencyTestDeviceSelector_SelectionChanged;
        var selectorBlock = new StackPanel { Spacing = 6 };
        selectorBlock.Children.Add(selectorLabel);
        selectorBlock.Children.Add(LatencyTestDeviceSelector);
        LatencyTestRunButtonIcon = new FontIcon { Glyph = "\uE768", FontSize = 13 };
        LatencyTestRunButtonLabel = new TextBlock { Text = Bridge.T("Iniciar test") };
        var runContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        runContent.Children.Add(LatencyTestRunButtonIcon);
        runContent.Children.Add(LatencyTestRunButtonLabel);
        LatencyTestRunButton = new Button { Content = runContent, CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 8, 14, 8), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        LatencyTestRunButton.Click += LatencyTestRunButton_Click;
        LatencyTestProgress = new ProgressRing { IsActive = false, Width = 20, Height = 20, Visibility = Visibility.Collapsed };
        var runRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        runRow.Children.Add(LatencyTestRunButton);
        runRow.Children.Add(LatencyTestProgress);

        LatencyDemoBackdrop = new Border { Background = cardBg, CornerRadius = new CornerRadius(8) };
        LatencyDemoGridCanvas = new Canvas();
        LatencyDemoStage = new ContentControl { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        LatencyDemoHost = new Grid { Height = 180, Visibility = Visibility.Collapsed };
        LatencyDemoHost.Children.Add(LatencyDemoBackdrop);
        LatencyDemoHost.Children.Add(LatencyDemoGridCanvas);
        LatencyDemoHost.Children.Add(LatencyDemoStage);

        LatencyLivePlot = new Canvas { Height = 140 };
        LatencyLiveProgress = new ProgressBar { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed };
        LatencyLiveTimeText = new TextBlock { FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.Bold };
        LatencyLiveCaptionText = Lbl("");
        LatencyLiveHzText = Lbl("");
        LatencyLiveAvgText = Lbl("");
        LatencyLiveMinLabel = Lbl("Mínimo");
        LatencyLiveMinText = Lbl("--");
        LatencyLiveMaxText = Lbl("--");
        LatencyLiveSamplesLabel = Lbl("Muestras");
        LatencyLiveSamplesText = Lbl("--");
        var liveStack = new StackPanel { Spacing = 6 };
        liveStack.Children.Add(LatencyLiveTimeText);
        liveStack.Children.Add(LatencyLiveCaptionText);
        liveStack.Children.Add(LatencyLiveHzText);
        liveStack.Children.Add(LatencyLiveAvgText);
        var minMaxRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        minMaxRow.Children.Add(LatencyLiveMinLabel);
        minMaxRow.Children.Add(LatencyLiveMinText);
        minMaxRow.Children.Add(LatencyLiveMaxText);
        liveStack.Children.Add(minMaxRow);
        liveStack.Children.Add(LatencyLiveSamplesLabel);
        liveStack.Children.Add(LatencyLiveSamplesText);
        liveStack.Children.Add(LatencyLivePlot);
        liveStack.Children.Add(LatencyLiveProgress);
        LatencyLiveArea = new Grid { Visibility = Visibility.Collapsed, Children = { liveStack } };

        LatencyTestHint = Lbl("");
        LatencyTestStatusText = Lbl("");
        LatencyTestResultsHost = new StackPanel { Spacing = 8 };

        var latencyStack = new StackPanel { Spacing = 12 };
        latencyStack.Children.Add(latencyTitleRow);
        latencyStack.Children.Add(latencySubtitle);
        latencyStack.Children.Add(selectorBlock);
        latencyStack.Children.Add(runRow);
        latencyStack.Children.Add(LatencyTestHint);
        latencyStack.Children.Add(LatencyDemoHost);
        latencyStack.Children.Add(LatencyLiveArea);
        latencyStack.Children.Add(LatencyTestStatusText);
        latencyStack.Children.Add(LatencyTestResultsHost);
        LatencyTestCard = Card(latencyStack);
        rootStack.Children.Add(LatencyTestCard);

        // ===== Tabla de dispositivos =====
        HeaderGrid = new Grid { Height = 32, HorizontalAlignment = HorizontalAlignment.Left };
        HeaderHost = new Grid { Height = 32, Background = Bridge.Brush("SensorGroupFillBrush") };
        HeaderHost.Children.Add(HeaderGrid);
        HeaderHost.Children.Add(new Rectangle { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Fill = line, IsHitTestVisible = false });

        RowsPanel = new StackPanel { Spacing = 0 };
        RowsScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollMode = ScrollMode.Auto, Content = RowsPanel
        };
        HScrollBar = new ScrollBar { Orientation = Orientation.Horizontal, Height = 12, IndicatorMode = ScrollingIndicatorMode.MouseIndicator, Visibility = Visibility.Collapsed };
        VScrollBar = new ScrollBar { Orientation = Orientation.Vertical, Width = 12, IndicatorMode = ScrollingIndicatorMode.MouseIndicator, Visibility = Visibility.Collapsed };

        EmptyStateText = Lbl("");
        EmptyStatePanel = new StackPanel { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(24), Children = { EmptyStateText } };

        var tableGrid = new Grid();
        tableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tableGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        tableGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        tableGrid.Children.Add(HeaderHost);
        Grid.SetRow(RowsScroll, 1); tableGrid.Children.Add(RowsScroll);
        Grid.SetRow(EmptyStatePanel, 1); tableGrid.Children.Add(EmptyStatePanel);
        Grid.SetRow(VScrollBar, 1); Grid.SetColumn(VScrollBar, 1); tableGrid.Children.Add(VScrollBar);
        var tableBorder = new Border
        {
            Background = cardBg, CornerRadius = new CornerRadius(6),
            Height = 360, Child = tableGrid
        };
        rootStack.Children.Add(tableBorder);

        MainPanel = new Grid { Children = { new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = rootStack } } };

        // ===== GatePanel (mismo patrón visual que la puerta de Monitor de sensores) =====
        GateTitleText = new TextBlock { Text = Bridge.T("Falta el driver hidusbf"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 22, 0, 0) };
        GateDescriptionText = new TextBlock
        {
            Text = Bridge.T("Overclock USB necesita el driver hidusbf para cambiar la tasa de sondeo de tus periféricos. Se administra desde Configuración → Drivers."),
            FontSize = 13, Foreground = secondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0)
        };
        OpenDriversButton = new Button { Content = Bridge.T("Abrir Configuración → Drivers"), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 7, 14, 7), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        OpenDriversButton.Click += OpenDriversButton_Click;
        RetryDriverButton = new Button { Content = Bridge.T("Reintentar"), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 7, 14, 7) };
        RetryDriverButton.Click += RetryDriverButton_Click;
        GateRetryStatusText = new TextBlock { Text = "", FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        HidusbfAdvancedLink = new HyperlinkButton { Content = Bridge.T("¿Cómo funciona esta sección?"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        HidusbfAdvancedLink.Click += HowItWorksLink_Click;
        HowItWorksDetail = new TextBlock { Text = "", FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };

        var gateButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 0) };
        gateButtons.Children.Add(OpenDriversButton);
        gateButtons.Children.Add(RetryDriverButton);
        var gateStack = new StackPanel { Spacing = 0, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(24) };
        var gateTitleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        gateTitleRow.Children.Add(new FontIcon { Glyph = "\uE88E", FontSize = 20, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        gateTitleRow.Children.Add(new TextBlock { Text = Bridge.T("Overclock USB"), FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        gateStack.Children.Add(gateTitleRow);
        gateStack.Children.Add(GateTitleText);
        gateStack.Children.Add(GateDescriptionText);
        gateStack.Children.Add(gateButtons);
        gateStack.Children.Add(GateRetryStatusText);
        gateStack.Children.Add(HidusbfAdvancedLink);
        gateStack.Children.Add(HowItWorksDetail);
        var gateCard = new Border
        {
            Background = cardBg, CornerRadius = new CornerRadius(10),
            MaxWidth = 600, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24), Child = gateStack
        };
        GateScroll = new ScrollViewer { Content = gateCard, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Center };
        GatePanel = new Grid { Visibility = Visibility.Collapsed, Children = { GateScroll } };

        Content = new Grid { Background = Bridge.Brush("AppBackgroundBrush"), Children = { MainPanel, GatePanel } };
    }
}
