using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace WinForge.Component.ProcesosVivos;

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

    public static void Success(TextBlock t, string msg) => Show(t, "✓ " + Bridge.T(msg), SuccessBrush);
    public static void Error(TextBlock t, string msg) => Show(t, "✗ " + Bridge.T(msg), ErrorBrush);
    public static void Warning(TextBlock t, string msg) => Show(t, "⚠ " + Bridge.T(msg), WarningBrush);
    public static void Set(TextBlock t, string text, SolidColorBrush brush, bool persistent = false) => Show(t, text, brush);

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
}

internal static class App
{
    public static MainWindowProxy? MainWindowInstance => null;
}

internal sealed partial class ProcesosPage
{
    private TextBlock StatusText = null!;
    private TextBox SearchBox = null!;
    private Button FilterAllButton = null!;
    private FontIcon FilterAllIcon = null!;
    private TextBlock FilterAllLabel = null!;
    private Button FilterUserButton = null!;
    private FontIcon FilterUserIcon = null!;
    private TextBlock FilterUserLabel = null!;
    private Button PauseButton = null!;
    private FontIcon PauseIcon = null!;
    private TextBlock PauseLabel = null!;
    private Button TreeButton = null!;
    private FontIcon TreeIcon = null!;
    private TextBlock TreeLabel = null!;
    private TextBlock ProcCountText = null!;
    private Grid HeaderHost = null!;
    private Grid HeaderGrid = null!;
    private ScrollViewer RowsScroll = null!;
    private StackPanel RowsPanel = null!;
    private ScrollBar HScrollBar = null!;
    private StackPanel RowsSkeleton = null!;
    private ScrollBar VScrollBar = null!;

    private void SetupVisualTree()
    {
        Bridge.Resolve();
        var accent = Bridge.Solid("AccentBrush");
        var secondary = Bridge.Solid("SecondaryTextBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var line = Bridge.Brush("SensorGridLineBrush");
        var headerBg = Bridge.Brush("SensorGroupFillBrush");
        var appBg = Bridge.Brush("AppBackgroundBrush");

        Button ToolbarButton(out FontIcon icon, out TextBlock label, string glyph, string text, string clickHandler)
        {
            icon = new FontIcon { Glyph = glyph, FontSize = 13 };
            label = new TextBlock { Text = Bridge.T(text), FontSize = 12 };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(icon);
            content.Children.Add(label);
            var b = new Button
            {
                Content = content, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 6, 12, 6), FontSize = 12,
                Background = cardBg, Foreground = secondary,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
            };
            return b;
        }

        // ===== Cabecera =====
        var header = new StackPanel { Margin = new Thickness(24, 16, 24, 0), Spacing = 4 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new FontIcon { Glyph = "\uE9F5", FontSize = 18, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        titleRow.Children.Add(new TextBlock { Text = Bridge.T("Gestión de procesos"), FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(titleRow);
        StatusText = new TextBlock { Text = "", FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        header.Children.Add(StatusText);

        // ===== Barra de herramientas =====
        FilterAllButton = ToolbarButton(out FilterAllIcon, out FilterAllLabel, "\uE71D", "Todos los procesos", "FilterAllButton_Click");
        FilterAllButton.Click += FilterAllButton_Click;
        FilterUserButton = ToolbarButton(out FilterUserIcon, out FilterUserLabel, "\uE77B", "Procesos del usuario", "FilterUserButton_Click");
        FilterUserButton.Click += FilterUserButton_Click;
        PauseButton = new Button { CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 6, 12, 6), FontSize = 12 };
        PauseIcon = new FontIcon { Glyph = "\uE769", FontSize = 13 };
        PauseLabel = new TextBlock { Text = Bridge.T("Pausar"), FontSize = 12 };
        var pauseContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        pauseContent.Children.Add(PauseIcon);
        pauseContent.Children.Add(PauseLabel);
        PauseButton.Content = pauseContent;
        PauseButton.Click += PauseButton_Click;
        TreeButton = ToolbarButton(out TreeIcon, out TreeLabel, "\uE8FD", "Vista árbol", "TreeButton_Click");
        TreeButton.Click += TreeButton_Click;

        var leftButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        leftButtons.Children.Add(FilterAllButton);
        leftButtons.Children.Add(FilterUserButton);
        leftButtons.Children.Add(PauseButton);
        leftButtons.Children.Add(TreeButton);

        ProcCountText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = secondary };
        var toolbar = new Grid { Margin = new Thickness(24, 10, 24, 0) };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.Children.Add(leftButtons);
        Grid.SetColumn(ProcCountText, 1);
        toolbar.Children.Add(ProcCountText);

        // ===== Buscador (entre los botones superiores y la tabla) =====
        SearchBox = new TextBox
        {
            PlaceholderText = Bridge.T("Buscar proceso..."),
            Padding = new Thickness(36, 6, 8, 6)
        };
        SearchBox.TextChanged += SearchBox_TextChanged;
        var searchIcon = new FontIcon
        {
            Glyph = "\uE721",
            FontSize = 14,
            Foreground = secondary,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            IsHitTestVisible = false
        };
        var searchHost = new Grid
        {
            Width = 480,
            Margin = new Thickness(24, 10, 24, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { SearchBox, searchIcon }
        };

        // ===== Tabla =====
        HeaderGrid = new Grid { Height = 32, HorizontalAlignment = HorizontalAlignment.Left };
        var headerLine = new Rectangle { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Fill = line, IsHitTestVisible = false };
        HeaderHost = new Grid { Height = 32, Background = headerBg };
        HeaderHost.Children.Add(HeaderGrid);
        HeaderHost.Children.Add(headerLine);

        RowsPanel = new StackPanel { Spacing = 0 };
        RowsScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Auto,
            Content = RowsPanel
        };
        RowsScroll.ViewChanged += RowsScroll_ViewChanged;

        HScrollBar = new ScrollBar
        {
            Orientation = Orientation.Horizontal, Height = 12, Margin = new Thickness(0, 4, 0, 0),
            IndicatorMode = Microsoft.UI.Xaml.Controls.Primitives.ScrollingIndicatorMode.MouseIndicator, Visibility = Visibility.Collapsed
        };
        RowsSkeleton = new StackPanel { Background = appBg, IsHitTestVisible = false, Visibility = Visibility.Collapsed };

        var rowsHost = new Grid();
        rowsHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rowsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rowsHost.Children.Add(RowsScroll);
        Grid.SetRow(HScrollBar, 1);
        rowsHost.Children.Add(HScrollBar);
        rowsHost.Children.Add(RowsSkeleton);

        VScrollBar = new ScrollBar
        {
            Orientation = Orientation.Vertical, Width = 12, Margin = new Thickness(4, 0, 0, 0),
            IndicatorMode = Microsoft.UI.Xaml.Controls.Primitives.ScrollingIndicatorMode.MouseIndicator, Visibility = Visibility.Collapsed
        };

        var tableGrid = new Grid();
        tableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tableGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        tableGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        tableGrid.Children.Add(HeaderHost);
        Grid.SetRow(rowsHost, 1);
        tableGrid.Children.Add(rowsHost);
        Grid.SetRow(VScrollBar, 1);
        Grid.SetColumn(VScrollBar, 1);
        tableGrid.Children.Add(VScrollBar);

        var tableBorder = new Border
        {
            Background = cardBg, BorderBrush = line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Margin = new Thickness(24, 10, 24, 16), Child = tableGrid
        };

        var root = new Grid { Background = appBg };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(header);
        Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);
        Grid.SetRow(searchHost, 2);
        root.Children.Add(searchHost);
        Grid.SetRow(tableBorder, 3);
        root.Children.Add(tableBorder);
        Content = root;
    }
}
