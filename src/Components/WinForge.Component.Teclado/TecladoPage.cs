using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Teclado;

/// <summary>Página del componente, armada 100% en código (sin XAML compilado).</summary>
internal sealed class TecladoPage : Page
{
    private readonly IKeyboardService _keyboardService;
    private readonly ILoggingService _loggingService;

    private readonly NumberBox _ignoreUnderBox;
    private readonly NumberBox _repeatDelayBox;
    private readonly NumberBox _repeatRateBox;
    private readonly ToggleSwitch _saveSwitch;
    private readonly Button _defaultPreset;
    private readonly Button _optimizedPreset;
    private readonly Button _currentPreset;
    private readonly TextBlock _feedback;
    private Button? _selectedPreset;

    // Valores por defecto de Windows (Keyboard Response): Slow Keys 0 / Retardo 250 / Velocidad 33.
    private const int DefaultIgnoreMs = 0;
    private const int DefaultDelayMs = 250;
    private const int DefaultRateMs = 33;

    // Preset "Recomendado": Slow Keys 0 / Retardo 130 / Velocidad 20.
    private const int OptimizedIgnoreMs = 0;
    private const int OptimizedDelayMs = 130;
    private const int OptimizedRateMs = 20;

    private bool _loaded;

    public TecladoPage(IServiceProvider services)
    {
        _keyboardService = (services.GetService(typeof(IKeyboardService)) as IKeyboardService)!;
        _loggingService = (services.GetService(typeof(ILoggingService)) as ILoggingService)!;

        Bridge.Resolve();
        var accent = Bridge.Solid("AccentBrush");
        var accentFg = Bridge.Solid("AccentForegroundBrush");
        var secondary = Bridge.Solid("SecondaryTextBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var cardBorder = Bridge.Brush("CardBorderBrush");

        Button PresetButton(string text, RoutedEventHandler click)
        {
            var b = new Button
            {
                Content = Bridge.T(text), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 7, 14, 7),
                FontSize = 12, BorderThickness = new Thickness(1), Background = cardBg, BorderBrush = cardBorder
            };
            b.Click += click;
            return b;
        }

        NumberBox NumBox(double min, double max, double small, double large, double initial)
        {
            var b = new NumberBox
            {
                Minimum = min, Maximum = max, SmallChange = small, LargeChange = large,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                HorizontalAlignment = HorizontalAlignment.Stretch, Value = initial
            };
            b.ValueChanged += (s, e) => HighlightPresetInEffect();
            return b;
        }

        // ===== Encabezado =====
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 4) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(new FontIcon { Glyph = "\uE765", FontSize = 20, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        titleRow.Children.Add(new TextBlock { Text = Bridge.T("Filtro de teclas"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 22, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(titleRow);
        header.Children.Add(new TextBlock
        {
            Text = Bridge.T("Repetición del teclado en milisegundos y filtro de pulsaciones (FilterKeys)."),
            FontSize = 13, Foreground = secondary, TextWrapping = TextWrapping.Wrap
        });

        // ===== Card 1: configuración (presets) =====
        var cfg = new StackPanel { Spacing = 12 };
        cfg.Children.Add(new TextBlock { Text = Bridge.T("Configuración"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        cfg.Children.Add(new TextBlock
        {
            Text = Bridge.T("Ajustá la repetición de teclas en milisegundos, igual que Filter Keys. Elegí un preset o escribí tus valores y dale a Aplicar: se aplican en vivo al instante (como FilterKeysSetter) y, con “Guardar en el registro”, quedan guardados para el próximo inicio de sesión."),
            FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap
        });
        _defaultPreset = PresetButton("Windows por defecto", (s, e) =>
        {
            SelectPreset(_defaultPreset);
            _ignoreUnderBox.Value = DefaultIgnoreMs;
            _repeatDelayBox.Value = DefaultDelayMs;
            _repeatRateBox.Value = DefaultRateMs;
        });
        _optimizedPreset = PresetButton("Recomendado", (s, e) =>
        {
            SelectPreset(_optimizedPreset);
            _ignoreUnderBox.Value = OptimizedIgnoreMs;
            _repeatDelayBox.Value = OptimizedDelayMs;
            _repeatRateBox.Value = OptimizedRateMs;
        });
        _currentPreset = PresetButton("Personalizado", (s, e) => SelectPreset(_currentPreset));
        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        presetRow.Children.Add(_defaultPreset);
        presetRow.Children.Add(_optimizedPreset);
        presetRow.Children.Add(_currentPreset);
        cfg.Children.Add(presetRow);
        var card1 = new Border { Background = cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = cfg };

        // ===== Card 2: repetición del teclado =====
        var rep = new StackPanel { Spacing = 14 };
        rep.Children.Add(new TextBlock { Text = Bridge.T("Repetición del teclado"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        StackPanel Field(string label, string hint, UIElement box)
        {
            var p = new StackPanel { Spacing = 6 };
            p.Children.Add(new TextBlock { Text = Bridge.T(label), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            p.Children.Add(box);
            p.Children.Add(new TextBlock { Text = Bridge.T(hint), FontSize = 11, Foreground = secondary, TextWrapping = TextWrapping.Wrap });
            return p;
        }

        _ignoreUnderBox = NumBox(0, 5000, 10, 100, DefaultIgnoreMs);
        rep.Children.Add(Field(
            "Ignorar pulsaciones menores a (ms)",
            "Cuánto tiempo debe mantenerse presionada una tecla para que se registre (Slow Keys). 0 = acepta al instante (Windows aplica 1 ms como mínimo).",
            _ignoreUnderBox));

        _repeatDelayBox = NumBox(0, 5000, 10, 100, DefaultDelayMs);
        rep.Children.Add(Field(
            "Retardo de repetición (ms)",
            "Tiempo que hay que mantener una tecla presionada antes de que empiece a repetirse (50-500 ms es lo normal; menor = repite más rápido).",
            _repeatDelayBox));

        _repeatRateBox = NumBox(0, 1000, 1, 10, DefaultRateMs);
        rep.Children.Add(Field(
            "Velocidad de repetición (ms entre repeticiones)",
            "Intervalo entre repeticiones al mantener la tecla (10-50 ms = 100-20 repeticiones/segundo; menor = repite más rápido).",
            _repeatRateBox));

        var saveStack = new StackPanel { Spacing = 6 };
        _saveSwitch = new ToggleSwitch
        {
            Header = Bridge.T("Guardar en el registro"), IsOn = true,
            OnContent = Bridge.T("Sí"), OffContent = Bridge.T("No")
        };
        saveStack.Children.Add(_saveSwitch);
        saveStack.Children.Add(new TextBlock
        {
            Text = Bridge.T("Si está activado, se guarda en el registro del sistema y funciona después de reiniciar el sistema."),
            FontSize = 11, Foreground = secondary, TextWrapping = TextWrapping.Wrap
        });
        rep.Children.Add(saveStack);

        var apply = new Button
        {
            Content = Bridge.T("Aplicar"), MinWidth = 130, HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(6), Padding = new Thickness(20, 9, 20, 9),
            Background = accent, Foreground = accentFg, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        apply.Click += ApplyButton_Click;
        rep.Children.Add(apply);
        _feedback = new TextBlock { Text = "", FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        rep.Children.Add(_feedback);
        var card2 = new Border { Background = cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = rep };

        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        root.Children.Add(header);
        root.Children.Add(card1);
        root.Children.Add(card2);
        Content = new ScrollViewer { Background = Bridge.Brush("AppBackgroundBrush"), Content = root };

        Loaded += (s, e) =>
        {
            if (_loaded) return;
            _loaded = true;
            LoadCurrentValues();
        };
    }

    private void LoadCurrentValues()
    {
        try
        {
            var s = _keyboardService.GetSettings();
            _ignoreUnderBox.Value = s.IgnoreUnderMs;
            _repeatDelayBox.Value = s.RepeatDelayMs;
            _repeatRateBox.Value = s.RepeatRateMs;
        }
        catch (Exception ex)
        {
            _loggingService?.LogWarning($"Teclado: no se pudo leer la configuración: {ex.Message}");
        }
        HighlightPresetInEffect();
    }

    private void HighlightPresetInEffect()
    {
        int? ignore = GetValue(_ignoreUnderBox);
        int? delay = GetValue(_repeatDelayBox);
        int? rate = GetValue(_repeatRateBox);
        Button target =
            Matches(ignore, delay, rate, OptimizedIgnoreMs, OptimizedDelayMs, OptimizedRateMs) ? _optimizedPreset :
            Matches(ignore, delay, rate, DefaultIgnoreMs, DefaultDelayMs, DefaultRateMs) ? _defaultPreset :
            _currentPreset;
        SelectPreset(target);
    }

    private static bool Matches(int? i, int? d, int? r, int pi, int pd, int pr)
        => i == pi && d == pd && r == pr;

    private void SelectPreset(Button button)
    {
        var accent = Bridge.Solid("AccentBrush");
        var accentFg = Bridge.Solid("AccentForegroundBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var cardBorder = Bridge.Brush("CardBorderBrush");
        if (_selectedPreset != null && _selectedPreset != button)
        {
            _selectedPreset.Background = cardBg;
            _selectedPreset.BorderBrush = cardBorder;
            _selectedPreset.ClearValue(Control.ForegroundProperty);
            _selectedPreset.ClearValue(TextBlock.FontWeightProperty);
        }
        button.Background = accent;
        button.Foreground = accentFg;
        button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        _selectedPreset = button;
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            int? ignore = GetValue(_ignoreUnderBox);
            int? delay = GetValue(_repeatDelayBox);
            int? rate = GetValue(_repeatRateBox);
            if (ignore == null || delay == null || rate == null)
            {
                FeedbackError("Ingresá un número válido en los 3 campos antes de aplicar.");
                return;
            }
            if (_keyboardService.Apply(ignore.Value, delay.Value, rate.Value, _saveSwitch.IsOn, out string error))
            {
                _loggingService?.LogInfo(
                    $"Teclado: configuración aplicada (filtro {ignore.Value} ms, repetición {delay.Value}/{rate.Value} ms, guardar={_saveSwitch.IsOn}).");
                FeedbackSuccess(_saveSwitch.IsOn
                    ? "Aplicado en vivo y guardado en el registro."
                    : "Aplicado en vivo (sin guardar en el registro).");
            }
            else
            {
                _loggingService?.LogWarning($"Teclado: no se pudo aplicar la configuración: {error}");
                FeedbackError(Bridge.T("No se pudo aplicar: {0}", error));
            }
        }
        catch (Exception ex)
        {
            FeedbackError(Bridge.T("Error al aplicar: {0}", ex.Message));
            _loggingService?.LogWarning($"Teclado: error aplicando: {ex.Message}");
        }
    }

    private void FeedbackSuccess(string message)
    {
        _feedback.Text = "✓ " + Bridge.T(message);
        _feedback.Foreground = Bridge.Solid("SuccessBrush");
        _feedback.Visibility = Visibility.Visible;
    }

    private void FeedbackError(string message)
    {
        _feedback.Text = "✗ " + Bridge.T(message);
        _feedback.Foreground = Bridge.Solid("ErrorBrush");
        _feedback.Visibility = Visibility.Visible;
    }

    private static int? GetValue(NumberBox box)
    {
        double v = box.Value;
        if (double.IsNaN(v) || double.IsInfinity(v)) return null;
        return (int)Math.Clamp(v, 0, 5000);
    }
}
