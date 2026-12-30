using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Components;

namespace WinForge.Component.Ventiladores;

// ===== Shims de la app anfitriona (mismo contrato que usaba la página original) =====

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
    public static void Info(TextBlock t, string msg) => Show(t, Bridge.T(msg), MutedBrush);
    public static void Running(TextBlock t, string msg) => Show(t, Bridge.T(msg), AccentBrush);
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
    public Task<bool> RestartAppAsync() => Task.FromResult(false);
    public bool RestartApp() => false;
}

internal static class App
{
    public static IServiceProvider Services => Bridge.Services!;
    public static MainWindowProxy? MainWindowInstance => null;
}

// ===== Árbol visual (antes en FanControlPage.xaml) =====

internal sealed partial class VentiladoresPage
{
    private ScrollViewer FanScroll = null!;
    private ContentControl PageFanIcon = null!;
    private Border PawnBanner = null!;
    private TextBlock PawnBannerTitle = null!;
    private TextBlock PawnBannerDesc = null!;
    private ProgressRing PawnInstallRing = null!;
    private Button InstallPawnButton = null!;
    private TextBlock StatusText = null!;
    private Button Columns3Button = null!;
    private Button Columns4Button = null!;
    private Button RestoreAllButton = null!;
    private WrapPanel FansList = null!;
    private ToggleSwitch EnabledToggle = null!;
    private TextBlock DisabledHint = null!;
    private ToggleHotkey _toggleHotkey = null!;
    private Button ToggleHotkeyButton = null!;
    private Button ToggleHotkeyClear = null!;
    private TextBlock ToggleHotkeyStatus = null!;
    private bool _capturingToggleHotkey;
    private StackPanel FansContent = null!;

    private void SetupVisualTree()
    {
        Bridge.Resolve();
        var accent = Bridge.Solid("AccentBrush");
        var secondary = Bridge.Solid("SecondaryTextBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var cardBorder = Bridge.Brush("CardBorderBrush");

        PageFanIcon = new ContentControl { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(PageFanIcon);
        header.Children.Add(new TextBlock { Text = Bridge.T("Control de ventiladores"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 18, VerticalAlignment = VerticalAlignment.Center });

        // Barra de activación: switch general + atajo, igual a Macros.
        EnabledToggle = new ToggleSwitch
        {
            OnContent = Bridge.T("Activado"), OffContent = Bridge.T("Desactivado"),
            MinWidth = 0, VerticalAlignment = VerticalAlignment.Center
        };
        var stateLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        stateLeft.Children.Add(EnabledToggle);
        ToggleHotkeyButton = new Button
        {
            Content = Bridge.T("Atajo: {0}", Bridge.T("Sin atajo")),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7), FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToggleHotkeyClear = new Button
        {
            Content = Bridge.T("Quitar atajo"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7),
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        ToggleHotkeyStatus = new TextBlock { Text = "", FontSize = 11, Foreground = secondary, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var toggleButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        toggleButtons.Children.Add(new TextBlock
        {
            Text = Bridge.T("Atajo para activar o desactivar"), FontSize = 12, Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center
        });
        toggleButtons.Children.Add(ToggleHotkeyButton);
        toggleButtons.Children.Add(ToggleHotkeyClear);
        var actRow = new Grid { ColumnSpacing = 16 };
        actRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actRow.Children.Add(stateLeft);
        Grid.SetColumn(toggleButtons, 1);
        actRow.Children.Add(toggleButtons);
        DisabledHint = new TextBlock
        {
            Text = Bridge.T("El control de ventiladores está desactivado. Activá el interruptor para usar las curvas."),
            FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        var actStack = new StackPanel { Spacing = 6 };
        actStack.Children.Add(actRow);
        actStack.Children.Add(ToggleHotkeyStatus);
        actStack.Children.Add(DisabledHint);
        var actBar = new Border
        {
            Background = cardBg, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 10), Child = actStack
        };

        // Banner PawnIO
        PawnBannerTitle = new TextBlock { Text = Bridge.T("Driver PawnIO no instalado"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13 };
        PawnBannerDesc = new TextBlock
        {
            Text = Bridge.T("El control de ventiladores necesita el driver de kernel PawnIO (código abierto bajo GPL-2.0, firmado digitalmente, el mismo que usa LibreHardwareMonitor). Se descarga el instalador oficial, se verifica su hash SHA-256 y se instala en silencio — un clic."),
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = secondary
        };
        PawnInstallRing = new ProgressRing { IsActive = false, Width = 24, Height = 24, Visibility = Visibility.Collapsed };
        InstallPawnButton = new Button { Content = Bridge.T("Instalar PawnIO"), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 6, 14, 6), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        InstallPawnButton.Click += InstallPawnButton_Click;
        var pawnButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        pawnButtons.Children.Add(PawnInstallRing);
        pawnButtons.Children.Add(InstallPawnButton);
        var pawnText = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        pawnText.Children.Add(PawnBannerTitle);
        pawnText.Children.Add(PawnBannerDesc);
        var pawnGrid = new Grid { ColumnSpacing = 14, VerticalAlignment = VerticalAlignment.Center };
        pawnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pawnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pawnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pawnGrid.Children.Add(new FontIcon { Glyph = "\uE72E", FontSize = 22, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(pawnText, 1); pawnGrid.Children.Add(pawnText);
        Grid.SetColumn(pawnButtons, 2); pawnGrid.Children.Add(pawnButtons);
        PawnBanner = new Border
        {
            Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(8), Background = cardBg, BorderBrush = cardBorder,
            BorderThickness = new Thickness(1), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 4, 0, 10), Child = pawnGrid
        };

        // Estado + selector de columnas + acción global
        StatusText = new TextBlock { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = secondary };

        Button ColumnButton(string label, string tip)
        {
            var inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            inner.Children.Add(new FontIcon { Glyph = "\uE8FD", FontSize = 13 });
            inner.Children.Add(new TextBlock { Text = label });
            var b = new Button { Content = inner, CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
            ToolTipService.SetToolTip(b, Bridge.T(tip));
            return b;
        }
        Columns3Button = ColumnButton("3", "3 columnas");
        Columns4Button = ColumnButton("4", "4 columnas");
        Columns3Button.Click += Columns3Button_Click;
        Columns4Button.Click += Columns4Button_Click;
        var colButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        colButtons.Children.Add(Columns3Button);
        colButtons.Children.Add(Columns4Button);

        var restoreContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        restoreContent.Children.Add(new FontIcon { Glyph = "\uE777", FontSize = 14 });
        restoreContent.Children.Add(new TextBlock { Text = Bridge.T("Todos al automático (BIOS)") });
        RestoreAllButton = new Button { Content = restoreContent, CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 6, 14, 6), FontSize = 12, Visibility = Visibility.Collapsed };
        RestoreAllButton.Click += RestoreAllButton_Click;

        var controlRow = new Grid { Margin = new Thickness(0, 2, 0, 10) };
        controlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controlRow.Children.Add(StatusText);
        Grid.SetColumn(colButtons, 1); controlRow.Children.Add(colButtons);
        Grid.SetColumn(RestoreAllButton, 2); controlRow.Children.Add(RestoreAllButton);

        FansList = new WrapPanel { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Stretch };

        FansContent = new StackPanel { Spacing = 0 };
        FansContent.Children.Add(PawnBanner);
        FansContent.Children.Add(controlRow);
        FansContent.Children.Add(FansList);

        var root = new StackPanel { Spacing = 0, Margin = new Thickness(24, 16, 24, 24), HorizontalAlignment = HorizontalAlignment.Stretch };
        root.Children.Add(header);
        root.Children.Add(actBar);
        root.Children.Add(FansContent);

        FanScroll = new ScrollViewer
        {
            Background = Bridge.Brush("AppBackgroundBrush"),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = root
        };
        FanScroll.SizeChanged += FanScroll_SizeChanged;
        Content = FanScroll;
    }
}
