using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Overlay;

// ===== Shims de la app anfitriona =====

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

    public static void Success(TextBlock t, string msg) { t.Text = "✓ " + Bridge.T(msg); t.Foreground = SuccessBrush; t.Visibility = Visibility.Visible; }
    public static void Error(TextBlock t, string msg) { t.Text = "✗ " + Bridge.T(msg); t.Foreground = ErrorBrush; t.Visibility = Visibility.Visible; }
    public static void Warning(TextBlock t, string msg) { t.Text = "⚠ " + Bridge.T(msg); t.Foreground = WarningBrush; t.Visibility = Visibility.Visible; }
    public static void Set(TextBlock t, string text, SolidColorBrush brush, bool persistent = false) { t.Text = text; t.Foreground = brush; t.Visibility = Visibility.Visible; }
}

internal static class TooltipStyles
{
    public static Button CreateInfoButton(UIElement content)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = "\uE946", FontSize = 12 },
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(b, content);
        return b;
    }
}

internal static class PanelAppearance
{
    public static AppTheme EffectiveTheme() => AppTheme.Dark;
    public static void Diag(string message) { }
    public static Windows.UI.Color ApplyToColor(Windows.UI.Color color) => color;
}

internal static class ThemePalettes
{
    public static bool TryGetFactoryColor(AppTheme theme, string key, out Windows.UI.Color color) { color = default; return false; }
}

internal static class OverlayServiceHost
{
    private static OverlayService? _instance;
    private static readonly object Sync = new();

    public static OverlayService Get(ISettingsService settings, ILoggingService log)
    {
        lock (Sync)
        {
            if (_instance != null) return _instance;
            Bridge.Resolve();
            _instance = new OverlayService(settings, log, Bridge.GetService<IOverlayMetricsService>()!);
            return _instance;
        }
    }
}

// ===== Árbol visual (antes en OverlayPage.xaml) =====

internal sealed partial class OverlayPage
{
    private TextBlock OverlayStatusText = null!;
    private ToggleSwitch OverlayEnabledToggle = null!;
    private Button OverlayToggleHotkeyButton = null!;
    private Button OverlayToggleHotkeyClear = null!;
    private TextBlock OverlayToggleHotkeyStatus = null!;
    private TextBlock OverlayDisabledHint = null!;
    private Button ShowHotkeyButton = null!;
    private Button LockHotkeyButton = null!;
    private ToggleSwitch ShowOverlayOnlyWithGameToggle = null!;
    private Slider OpacitySlider = null!;
    private TextBlock OpacityValueText = null!;
    private Slider FontSizeSlider = null!;
    private TextBlock FontSizeValueText = null!;
    private ComboBox CornerComboBox = null!;
    private ComboBox LayoutComboBox = null!;
    private Button FpsColorButton = null!;
    private Button CpuColorButton = null!;
    private Button GpuColorButton = null!;
    private Button RamColorButton = null!;
    private Button MetricColorButton = null!;
    private Button ResetStylesButton = null!;
    private TextBlock MetricHintTitle = null!;
    private TextBlock MetricHintText = null!;
    private Button ResetOrderButton = null!;
    private ToggleSwitch ShowGameTitleToggle = null!;
    private StackPanel MetricBadgePanel = null!;

    private void SetupVisualTree()
    {
        Bridge.Resolve();
        var accent = Bridge.Solid("AccentBrush");
        var secondary = Bridge.Solid("SecondaryTextBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var cardBorder = Bridge.Brush("CardBorderBrush");

        Border Card(FrameworkElement child) => new()
        {
            Background = cardBg, BorderBrush = cardBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = child
        };
        Border Divider() => new() { Height = 1, Background = cardBorder, Opacity = 0.5 };
        TextBlock Hint(string text) => new() { Text = Bridge.T(text), FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap };
        StackPanel SectionHeader(string glyph, string text)
        {
            var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(4, 16, 0, 0) };
            s.Children.Add(new FontIcon { Glyph = glyph, FontSize = 18, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
            s.Children.Add(new TextBlock { Text = Bridge.T(text), FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            return s;
        }
        Grid SettingRow(FrameworkElement left, FrameworkElement right)
        {
            var g = new Grid { ColumnSpacing = 24 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(left);
            Grid.SetColumn(right, 1);
            g.Children.Add(right);
            return g;
        }
        StackPanel SettingText(string title, string desc)
        {
            var s = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            s.Children.Add(new TextBlock { Text = Bridge.T(title), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            s.Children.Add(Hint(desc));
            return s;
        }
        Grid SliderRow(Slider slider, TextBlock value)
        {
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            slider.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(slider);
            value.FontSize = 13;
            value.MinWidth = 40;
            value.TextAlignment = TextAlignment.Right;
            value.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(value, 1);
            g.Children.Add(value);
            return g;
        }
        Button ColorButton()
        {
            var b = new Button { Width = 48, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = cardBorder };
            return b;
        }
        Grid ColorRow(string label, string desc, Button button)
        {
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var d = Hint(desc);
            d.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(d, 1); g.Children.Add(d);
            Grid.SetColumn(button, 2); g.Children.Add(button);
            return g;
        }

        // ===== Encabezado =====
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 4) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new FontIcon { Glyph = "\uE95A", FontSize = 20, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        titleRow.Children.Add(new TextBlock { Text = Bridge.T("Overlay de métricas"), FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(titleRow);
        header.Children.Add(new TextBlock
        {
            Text = Bridge.T("Superposición de métricas sobre tus juegos: FPS, uso de CPU/GPU, temperatura, frecuencia, watts y más. Configurá qué mostrar, los colores, la opacidad y los atajos."),
            FontSize = 13, Foreground = secondary, TextWrapping = TextWrapping.Wrap
        });

        // ===== Activar (misma barra que Macros) =====
        OverlayStatusText = new TextBlock { Text = "", FontSize = 13, Foreground = secondary, TextWrapping = TextWrapping.Wrap };
        OverlayEnabledToggle = new ToggleSwitch
        {
            OnContent = Bridge.T("Activado"), OffContent = Bridge.T("Desactivado"),
            MinWidth = 0, VerticalAlignment = VerticalAlignment.Center
        };
        var stateLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        stateLeft.Children.Add(OverlayEnabledToggle);
        OverlayToggleHotkeyButton = new Button
        {
            Content = Bridge.T("Atajo: {0}", Bridge.T("Sin atajo")),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7), FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        OverlayToggleHotkeyClear = new Button
        {
            Content = Bridge.T("Quitar atajo"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7),
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        OverlayToggleHotkeyStatus = new TextBlock { Text = "", FontSize = 11, Foreground = secondary, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var toggleButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        toggleButtons.Children.Add(new TextBlock
        {
            Text = Bridge.T("Atajo para activar o desactivar"), FontSize = 12, Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center
        });
        toggleButtons.Children.Add(OverlayToggleHotkeyButton);
        toggleButtons.Children.Add(OverlayToggleHotkeyClear);
        var actRow = new Grid { ColumnSpacing = 16 };
        actRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actRow.Children.Add(stateLeft);
        Grid.SetColumn(toggleButtons, 1);
        actRow.Children.Add(toggleButtons);
        OverlayDisabledHint = new TextBlock
        {
            Text = Bridge.T("El overlay está desactivado. Activá el interruptor para usarlo."),
            FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
        };
        var actStack = new StackPanel { Spacing = 6 };
        actStack.Children.Add(actRow);
        actStack.Children.Add(OverlayToggleHotkeyStatus);
        actStack.Children.Add(OverlayDisabledHint);
        var enableCard = new Border
        {
            Background = cardBg, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Child = actStack
        };

        // ===== Atajos =====
        ShowHotkeyButton = new Button { MinWidth = 150, Padding = new Thickness(14, 8, 14, 8), VerticalAlignment = VerticalAlignment.Center };
        LockHotkeyButton = new Button { MinWidth = 150, Padding = new Thickness(14, 8, 14, 8), VerticalAlignment = VerticalAlignment.Center };
        var hotkeyStack = new StackPanel { Spacing = 14 };
        hotkeyStack.Children.Add(OverlayStatusText);
        hotkeyStack.Children.Add(SettingRow(SettingText("Mostrar/ocultar overlay", "Muestra u oculta la superposición desde cualquier aplicación."), ShowHotkeyButton));
        hotkeyStack.Children.Add(Divider());
        hotkeyStack.Children.Add(SettingRow(SettingText("Bloquear/desbloquear overlay", "Desbloqueado: podés arrastrar la superposición con el mouse. Bloqueado: los clics pasan al juego."), LockHotkeyButton));
        hotkeyStack.Children.Add(Hint("Hacé clic en un atajo y presioná la nueva combinación (Ctrl+Alt+tecla recomendado). Esc cancela."));
        var hotkeyCard = Card(hotkeyStack);

        // ===== Apariencia =====
        ShowOverlayOnlyWithGameToggle = new ToggleSwitch { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        OpacitySlider = new Slider { Minimum = 0, Maximum = 1, StepFrequency = 0.05 };
        OpacityValueText = new TextBlock();
        FontSizeSlider = new Slider { Minimum = 0.6, Maximum = 2.0, StepFrequency = 0.05 };
        FontSizeValueText = new TextBlock();

        CornerComboBox = new ComboBox { MinWidth = 170 };
        var corners = new (string Name, string Tag)[]
        {
            ("Arriba a la derecha", "top-right"), ("Arriba a la izquierda", "top-left"),
            ("Abajo a la derecha", "bottom-right"), ("Abajo a la izquierda", "bottom-left"),
            ("Abajo centrado", "bottom-center")
        };
        foreach (var (name, tag) in corners)
            CornerComboBox.Items.Add(new ComboBoxItem { Content = Bridge.T(name), Tag = tag });

        LayoutComboBox = new ComboBox { MinWidth = 170 };
        LayoutComboBox.Items.Add(new ComboBoxItem { Content = "Vertical", Tag = "vertical" });
        LayoutComboBox.Items.Add(new ComboBoxItem { Content = "Horizontal", Tag = "horizontal" });

        FpsColorButton = ColorButton();
        CpuColorButton = ColorButton();
        GpuColorButton = ColorButton();
        RamColorButton = ColorButton();
        MetricColorButton = ColorButton();

        ResetStylesButton = new Button
        {
            Content = Bridge.T("Restablecer estilos a predeterminados"), FontSize = 13,
            Padding = new Thickness(14, 8, 14, 8), VerticalAlignment = VerticalAlignment.Center
        };

        var appearance = new StackPanel { Spacing = 16 };
        appearance.Children.Add(SettingRow(SettingText("Mostrar overlay solo al detectar un juego", "Oculta automáticamente el overlay mientras no haya un juego detectado."), ShowOverlayOnlyWithGameToggle));
        appearance.Children.Add(Divider());
        appearance.Children.Add(SettingRow(SettingText("Opacidad", "Opacidad del fondo de la superposición. El texto de las métricas queda siempre legible."), SliderRow(OpacitySlider, OpacityValueText)));
        appearance.Children.Add(Divider());
        appearance.Children.Add(SettingRow(SettingText("Tamaño de letra", "Escala del texto de la superposición: FPS, líneas de hardware y lows."), SliderRow(FontSizeSlider, FontSizeValueText)));
        appearance.Children.Add(Divider());
        appearance.Children.Add(SettingRow(SettingText("Esquina de la pantalla", "Ubicación por defecto (después podés arrastrarla con el atajo de desbloqueo). Vertical: arriba a la derecha · Horizontal: arriba a la izquierda · Abajo centrado: fija, centrada en el borde inferior."), CornerComboBox));
        appearance.Children.Add(Divider());
        appearance.Children.Add(SettingRow(SettingText("Orientación del overlay", "Vertical: panel con filas configurables. Horizontal: barra compacta profesional con lo esencial."), LayoutComboBox));
        appearance.Children.Add(Divider());
        var colorsTitle = new StackPanel { Spacing = 4 };
        colorsTitle.Children.Add(new TextBlock { Text = Bridge.T("Colores de los títulos"), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        colorsTitle.Children.Add(Hint("Cada color se aplica solo al título de su grupo (FPS, CPU, GPU, RAM). El valor de las métricas usa el color general de abajo."));
        appearance.Children.Add(colorsTitle);
        var colorRows = new StackPanel { Spacing = 10 };
        colorRows.Children.Add(ColorRow("FPS", "Colorea el título FPS. El valor, los lows y el gráfico usan el color general de métricas.", FpsColorButton));
        colorRows.Children.Add(ColorRow("CPU", "Colorea el título del procesador. Sus métricas (%/MHz/°C/W) usan el color general de métricas.", CpuColorButton));
        colorRows.Children.Add(ColorRow("GPU", "Colorea el título de la placa de video. Sus métricas (%/MHz/°C/W) usan el color general de métricas.", GpuColorButton));
        colorRows.Children.Add(ColorRow("RAM", "Colorea el título de la memoria. Sus métricas (MB/MHz) usan el color general de métricas.", RamColorButton));
        colorRows.Children.Add(ColorRow("Métricas", "Un solo color para los valores de TODAS las métricas (FPS, lows, %, MHz, °C, W, MB, VRAM y gráfico). Los títulos no cambian.", MetricColorButton));
        appearance.Children.Add(colorRows);
        appearance.Children.Add(Divider());
        appearance.Children.Add(SettingRow(SettingText("Estilos predeterminados", "Restablece los colores de los grupos (verde) y de las métricas (blanco), la opacidad y el tamaño de letra a sus valores de fábrica."), ResetStylesButton));
        var appearanceCard = Card(appearance);

        // ===== Métricas =====
        MetricHintTitle = new TextBlock { Text = Bridge.T("Orden de los datos en el overlay"), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        MetricHintText = new TextBlock
        {
            Text = Bridge.T("Cada grupo (CPU, GPU, RAM y FPS) es una tarjeta: arrastrá una métrica dentro de su tarjeta para cambiarla de línea o de posición (máximo 4 por línea), o hacé clic en ella para mostrar/ocultarla. Las métricas no se mueven entre tarjetas de otras familias."),
            FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap
        };
        var metricHintStack = new StackPanel { Spacing = 2 };
        metricHintStack.Children.Add(MetricHintTitle);
        metricHintStack.Children.Add(MetricHintText);
        ResetOrderButton = new Button
        {
            Content = Bridge.T("Orden por defecto"), FontSize = 12, Padding = new Thickness(14, 8, 14, 8),
            VerticalAlignment = VerticalAlignment.Top
        };
        ShowGameTitleToggle = new ToggleSwitch { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        MetricBadgePanel = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };

        var metricsCardContent = new StackPanel { Spacing = 12 };
        metricsCardContent.Children.Add(SettingRow(metricHintStack, ResetOrderButton));
        metricsCardContent.Children.Add(Divider());
        metricsCardContent.Children.Add(SettingRow(SettingText("Mostrar título del juego", "Muestra el nombre del juego al final de la superposición (abajo en vertical, a la derecha en horizontal)."), ShowGameTitleToggle));
        metricsCardContent.Children.Add(Divider());
        metricsCardContent.Children.Add(MetricBadgePanel);
        var metricsCard = Card(metricsCardContent);

        var root = new StackPanel { Spacing = 12 };
        root.Children.Add(header);
        root.Children.Add(enableCard);
        root.Children.Add(SectionHeader("\uE765", "Atajos de teclado"));
        root.Children.Add(hotkeyCard);
        root.Children.Add(SectionHeader("\uE790", "Apariencia"));
        root.Children.Add(appearanceCard);
        root.Children.Add(SectionHeader("\uE9D9", "Métricas"));
        root.Children.Add(metricsCard);

        var margin = new Grid { Margin = new Thickness(32, 28, 32, 40), HorizontalAlignment = HorizontalAlignment.Stretch, Children = { root } };
        Content = new Grid { Children = { new ScrollViewer { Background = Bridge.Brush("AppBackgroundBrush"), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = margin } } };
    }
}
