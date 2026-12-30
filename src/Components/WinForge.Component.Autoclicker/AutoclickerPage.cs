using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Autoclicker;

/// <summary>Página del componente, armada 100% en código (sin XAML compilado).</summary>
internal sealed class AutoclickerPage : Page
{
    private readonly IAutoClickerService _clicker;
    private readonly ISettingsService _settings;
    private readonly ILoggingService _logging;
    private bool _loaded;
    private bool _capturingKey;
    private bool _limitReached;
    private bool _unloaded;
    private bool _loading;
    private bool _capturingToggleHotkey;

    private VirtualKey _hkKey = VirtualKey.F6;
    private bool _hkAlt, _hkCtrl, _hkShift, _hkWin;

    private readonly ToggleSwitch _enabledToggle;
    private readonly TextBlock _disabledHint;
    private readonly ToggleHotkey _toggleHotkey;
    private readonly Button _toggleHotkeyButton, _toggleHotkeyClear;
    private readonly TextBlock _toggleHotkeyStatus;
    private readonly StackPanel _settingsRoot;
    private readonly NumberBox _hoursBox, _minutesBox, _secondsBox, _millisecondsBox;
    private readonly NumberBox _durationHoursBox, _durationMinutesBox, _durationSecondsBox, _durationMillisecondsBox;
    private readonly NumberBox _limitBox;
    private readonly ToggleSwitch _doubleClickSwitch, _cornerStopSwitch, _limitSwitch, _durationSwitch;
    private readonly TextBox _posXBox, _posYBox, _hotkeyBox;
    private readonly TextBlock _currentPosText, _hotkeyStatusText, _statusText;
    private readonly Button _startStopButton;

    private static SolidColorBrush AccentBrush => Bridge.Solid("AccentBrush");
    private static SolidColorBrush SecondaryBrush => Bridge.Solid("SecondaryTextBrush");

    public AutoclickerPage(IServiceProvider services)
    {
        _clicker = (services.GetService(typeof(IAutoClickerService)) as IAutoClickerService)!;
        _settings = (services.GetService(typeof(ISettingsService)) as ISettingsService)!;
        _logging = (services.GetService(typeof(ILoggingService)) as ILoggingService)!;
        _toggleHotkey = AutoclickerToggle.GetOrCreate(services);
        _toggleHotkey.EnsureStarted();

        Bridge.Resolve();
        var accent = AccentBrush;
        var accentFg = Bridge.Solid("AccentForegroundBrush");
        var secondary = SecondaryBrush;
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var cardBorder = Bridge.Brush("CardBorderBrush");

        Border Card(UIElement child) => new()
        {
            Background = cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = child
        };

        StackPanel CardHeader(string glyph, string title)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = Bridge.T(title), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            return row;
        }
        TextBlock Hint(string text) => new() { Text = Bridge.T(text), FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap };

        NumberBox NumBox(string label, out StackPanel field, double value, double min, double max, bool enabled = true)
        {
            var b = new NumberBox
            {
                Value = value, Minimum = min, Maximum = max, SmallChange = 1,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = enabled
            };
            field = new StackPanel { Spacing = 4 };
            field.Children.Add(new TextBlock { Text = Bridge.T(label), FontSize = 12, Foreground = secondary });
            field.Children.Add(b);
            return b;
        }

        Grid FourColumns(params FrameworkElement[] cells)
        {
            var g = new Grid { ColumnSpacing = 8 };
            for (int i = 0; i < 4; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < cells.Length && i < 4; i++) { Grid.SetColumn(cells[i], i); g.Children.Add(cells[i]); }
            return g;
        }

        UIElement Separator() => new Rectangle { Height = 1, Fill = cardBorder };

        (Grid row, ToggleSwitch toggle) SwitchRow(string title, string desc, bool isOn, RoutedEventHandler? toggled = null)
        {
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(new TextBlock { Text = Bridge.T(title), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            left.Children.Add(Hint(desc));
            g.Children.Add(left);
            var t = new ToggleSwitch { IsOn = isOn, OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
            if (toggled != null) t.Toggled += toggled;
            Grid.SetColumn(t, 1);
            g.Children.Add(t);
            return (g, t);
        }

        // ===== Intervalo por click =====
        var intervalStack = new StackPanel { Spacing = 12 };
        intervalStack.Children.Add(CardHeader("\uE823", "Intervalo por click"));
        intervalStack.Children.Add(Hint("Tiempo entre cada clic. Combiná horas, minutos, segundos y milisegundos."));
        _hoursBox = NumBox("Horas", out var fH, 0, 0, 23);
        _minutesBox = NumBox("Minutos", out var fM, 0, 0, 59);
        _secondsBox = NumBox("Segundos", out var fS, 0, 0, 59);
        _millisecondsBox = NumBox("Milisegundos", out var fMs, 100, 0, 999);
        intervalStack.Children.Add(FourColumns(fH, fM, fS, fMs));

        // ===== Opciones =====
        var optionsStack = new StackPanel { Spacing = 12 };
        optionsStack.Children.Add(CardHeader("\uE7E8", "Opciones"));
        var (dcRow, dcSwitch) = SwitchRow("Doble click", "Hace dos clics en lugar de uno.", false);
        _doubleClickSwitch = dcSwitch;
        optionsStack.Children.Add(dcRow);
        optionsStack.Children.Add(Separator());
        var (csRow, csSwitch) = SwitchRow("Parada en esquina", "Detiene el autoclicker si movés el mouse hasta el borde de la pantalla.", false);
        _cornerStopSwitch = csSwitch;
        optionsStack.Children.Add(csRow);

        // ===== Límite =====
        var limitStack = new StackPanel { Spacing = 16 };
        limitStack.Children.Add(CardHeader("\uE8EC", "Límite"));
        var clicksGroup = new StackPanel { Spacing = 8 };
        var (limitRow, limitSwitch) = SwitchRow("Clicks", "Cantidad máxima de clics generados.", false, (s, e) =>
        {
            if (s is ToggleSwitch sw) _limitBox.IsEnabled = sw.IsOn;
        });
        _limitSwitch = limitSwitch;
        clicksGroup.Children.Add(limitRow);
        _limitBox = new NumberBox
        {
            Value = 100, Minimum = 1, Maximum = 1000000, SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        clicksGroup.Children.Add(_limitBox);
        limitStack.Children.Add(clicksGroup);
        limitStack.Children.Add(Separator());
        var durationGroup = new StackPanel { Spacing = 8 };
        var (durationRow, durationSwitch) = SwitchRow("Tiempo", "Duración máxima del autoclicker.", false, (s, e) =>
        {
            bool on = s is ToggleSwitch sw && sw.IsOn;
            _durationHoursBox.IsEnabled = _durationMinutesBox.IsEnabled = _durationSecondsBox.IsEnabled = _durationMillisecondsBox.IsEnabled = on;
        });
        _durationSwitch = durationSwitch;
        durationGroup.Children.Add(durationRow);
        _durationHoursBox = NumBox("Horas", out var dfH, 0, 0, 23, false);
        _durationMinutesBox = NumBox("Minutos", out var dfM, 0, 0, 59, false);
        _durationSecondsBox = NumBox("Segundos", out var dfS, 0, 0, 59, false);
        _durationMillisecondsBox = NumBox("Milisegundos", out var dfMs, 0, 0, 999, false);
        durationGroup.Children.Add(FourColumns(dfH, dfM, dfS, dfMs));
        limitStack.Children.Add(durationGroup);

        // ===== Posición del cursor =====
        var posStack = new StackPanel { Spacing = 12 };
        posStack.Children.Add(CardHeader("\uE96A", "Posición del cursor"));
        posStack.Children.Add(Hint("Coordenadas de pantalla (X, Y) donde se hará el clic. Dejá vacío para usar la posición actual del cursor."));
        var posGrid = new Grid { ColumnSpacing = 8 };
        posGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        posGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        posGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _posXBox = new TextBox { Header = Bridge.T("X"), PlaceholderText = Bridge.T("Ej: 960"), InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } } };
        Grid.SetColumn(_posXBox, 0);
        posGrid.Children.Add(_posXBox);
        _posYBox = new TextBox { Header = Bridge.T("Y"), PlaceholderText = Bridge.T("Ej: 540"), InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } } };
        Grid.SetColumn(_posYBox, 1);
        posGrid.Children.Add(_posYBox);
        var useCurrent = new Button { Content = Bridge.T("Usar posición actual"), VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(16, 8, 16, 8), CornerRadius = new CornerRadius(6) };
        useCurrent.Click += UseCurrentPositionButton_Click;
        Grid.SetColumn(useCurrent, 2);
        posGrid.Children.Add(useCurrent);
        posStack.Children.Add(posGrid);
        _currentPosText = new TextBlock { Text = "", FontSize = 12, Foreground = secondary, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        posStack.Children.Add(_currentPosText);

        // ===== Hotkey global =====
        var hkStack = new StackPanel { Spacing = 12 };
        hkStack.Children.Add(CardHeader("\uE770", "Hotkey global"));
        hkStack.Children.Add(Hint("Inicia o detiene el autoclicker desde cualquier aplicación. Hacé clic en el campo y presioná la tecla que quieras usar."));
        var hkGrid = new Grid { ColumnSpacing = 12 };
        hkGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hkGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _startStopButton = new Button
        {
            Content = Bridge.T("Iniciar (F6)"), MinWidth = 160, CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 10, 16, 10),
            Background = accent, Foreground = accentFg, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        _startStopButton.Click += StartStopButton_Click;
        hkGrid.Children.Add(_startStopButton);
        _hotkeyBox = new TextBox
        {
            PlaceholderText = Bridge.T("Hacé clic acá y presioná una tecla..."), VerticalAlignment = VerticalAlignment.Center,
            IsReadOnly = true, MaxWidth = 280, HorizontalAlignment = HorizontalAlignment.Left
        };
        _hotkeyBox.KeyDown += HotkeyBox_KeyDown;
        _hotkeyBox.GotFocus += HotkeyBox_GotFocus;
        _hotkeyBox.LostFocus += HotkeyBox_LostFocus;
        Grid.SetColumn(_hotkeyBox, 1);
        hkGrid.Children.Add(_hotkeyBox);
        hkStack.Children.Add(hkGrid);
        _hotkeyStatusText = new TextBlock { Text = "F6", FontSize = 12, Foreground = secondary };
        hkStack.Children.Add(_hotkeyStatusText);
        _statusText = new TextBlock { Text = "", FontSize = 13, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        hkStack.Children.Add(_statusText);

        // ===== Encabezado (como Macros y el resto de componentes) =====
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(new FontIcon
        {
            Glyph = "\uE962", FontSize = 20, Foreground = accent, VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = Bridge.T("Autoclicker"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 22,
            VerticalAlignment = VerticalAlignment.Center
        });
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 4) };
        header.Children.Add(titleRow);

        // ===== Barra de activación (switch general + atajo, igual a Macros) =====
        _enabledToggle = new ToggleSwitch
        {
            OnContent = Bridge.T("Activado"), OffContent = Bridge.T("Desactivado"),
            MinWidth = 0, VerticalAlignment = VerticalAlignment.Center
        };
        var stateLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        stateLeft.Children.Add(_enabledToggle);
        _toggleHotkeyButton = new Button
        {
            Content = Bridge.T("Atajo: {0}", Bridge.T("Sin atajo")),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7), FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        _toggleHotkeyClear = new Button
        {
            Content = Bridge.T("Quitar atajo"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7),
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        _toggleHotkeyStatus = new TextBlock { Text = "", FontSize = 11, Foreground = secondary, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var toggleButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        toggleButtons.Children.Add(new TextBlock
        {
            Text = Bridge.T("Atajo para activar o desactivar"), FontSize = 12, Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center
        });
        toggleButtons.Children.Add(_toggleHotkeyButton);
        toggleButtons.Children.Add(_toggleHotkeyClear);
        var actRow = new Grid { ColumnSpacing = 16 };
        actRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actRow.Children.Add(stateLeft);
        Grid.SetColumn(toggleButtons, 1);
        actRow.Children.Add(toggleButtons);
        _disabledHint = Hint("El autoclicker está desactivado. Activá el interruptor para usarlo.");
        _disabledHint.Visibility = Visibility.Collapsed;
        var actStack = new StackPanel { Spacing = 6 };
        actStack.Children.Add(actRow);
        actStack.Children.Add(_toggleHotkeyStatus);
        actStack.Children.Add(_disabledHint);
        var actBar = new Border
        {
            Background = cardBg, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Child = actStack
        };

        _settingsRoot = new StackPanel { Spacing = 16 };
        _settingsRoot.Children.Add(Card(intervalStack));
        _settingsRoot.Children.Add(Card(optionsStack));
        _settingsRoot.Children.Add(Card(limitStack));
        _settingsRoot.Children.Add(Card(posStack));
        _settingsRoot.Children.Add(Card(hkStack));

        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        root.Children.Add(header);
        root.Children.Add(actBar);
        root.Children.Add(_settingsRoot);
        Content = new ScrollViewer { Background = Bridge.Brush("AppBackgroundBrush"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = root };

        // La configuración se guarda al cambiarla: así la hotkey global arranca al abrir
        // la app con los mismos valores, aunque la página no se haya abierto.
        _hoursBox.ValueChanged += (s, e) => SaveConfig();
        _minutesBox.ValueChanged += (s, e) => SaveConfig();
        _secondsBox.ValueChanged += (s, e) => SaveConfig();
        _millisecondsBox.ValueChanged += (s, e) => SaveConfig();
        _durationHoursBox.ValueChanged += (s, e) => SaveConfig();
        _durationMinutesBox.ValueChanged += (s, e) => SaveConfig();
        _durationSecondsBox.ValueChanged += (s, e) => SaveConfig();
        _durationMillisecondsBox.ValueChanged += (s, e) => SaveConfig();
        _limitBox.ValueChanged += (s, e) => SaveConfig();
        _doubleClickSwitch.Toggled += (s, e) => SaveConfig();
        _cornerStopSwitch.Toggled += (s, e) => SaveConfig();
        _limitSwitch.Toggled += (s, e) => SaveConfig();
        _durationSwitch.Toggled += (s, e) => SaveConfig();
        _posXBox.TextChanged += (s, e) => SaveConfig();
        _posYBox.TextChanged += (s, e) => SaveConfig();

        _enabledToggle.Toggled += (s, e) =>
        {
            if (_loading) return;
            bool on = _enabledToggle.IsOn;
            _settings.Set("autoclicker.enabled", on);
            _settings.Save();
            ApplyEnabledState(on);
            if (on) RegisterHotkey();
            UpdateStartStopUi();
        };

        _toggleHotkeyButton.Click += (s, e) => _ = CaptureToggleHotkeyAsync();
        _toggleHotkeyClear.Click += (s, e) => { _toggleHotkey.ClearHotkey(); UpdateToggleHotkeyDisplay(); };

        _clicker.StateChanged += OnClickerStateChanged;
        Loaded += (s, e) =>
        {
            if (_unloaded) { _unloaded = false; _clicker.StateChanged += OnClickerStateChanged; }
            _toggleHotkey.StateChanged -= OnToggleHotkeyStateChanged;
            _toggleHotkey.StateChanged += OnToggleHotkeyStateChanged;
            if (!_loaded)
            {
                _loaded = true;
                _loading = true;
                try
                {
                    _hkKey = (VirtualKey)_settings.Get("autoclicker.hotkeyVk", (int)VirtualKey.F6);
                    _hkAlt = _settings.Get("autoclicker.hotkeyAlt", false);
                    _hkCtrl = _settings.Get("autoclicker.hotkeyCtrl", false);
                    _hkShift = _settings.Get("autoclicker.hotkeyShift", false);
                    _hkWin = _settings.Get("autoclicker.hotkeyWin", false);

                    ApplyIntervalMs(_settings.Get("autoclicker.intervalMs", 100.0));
                    _doubleClickSwitch.IsOn = _settings.Get("autoclicker.doubleClick", false);
                    _cornerStopSwitch.IsOn = _settings.Get("autoclicker.cornerStop", false);
                    _limitSwitch.IsOn = _settings.Get("autoclicker.limitEnabled", false);
                    _limitBox.Value = Math.Clamp(_settings.Get("autoclicker.maxClicks", 100), 1, 1000000);
                    _limitBox.IsEnabled = _limitSwitch.IsOn;
                    _durationSwitch.IsOn = _settings.Get("autoclicker.durationEnabled", false);
                    ApplyDurationMs(_settings.Get("autoclicker.maxDurationMs", 0.0));
                    _durationHoursBox.IsEnabled = _durationMinutesBox.IsEnabled = _durationSecondsBox.IsEnabled = _durationMillisecondsBox.IsEnabled = _durationSwitch.IsOn;
                    _posXBox.Text = _settings.Get("autoclicker.posX", "") ?? "";
                    _posYBox.Text = _settings.Get("autoclicker.posY", "") ?? "";
                    _enabledToggle.IsOn = _settings.Get("autoclicker.enabled", true);
                }
                finally { _loading = false; }
            }
            else
            {
                _loading = true;
                try { _enabledToggle.IsOn = _settings.Get("autoclicker.enabled", true); }
                finally { _loading = false; }
            }
            UpdateToggleHotkeyDisplay();
            ApplyEnabledState(_enabledToggle.IsOn);
            if (_enabledToggle.IsOn) RegisterHotkey();
            UpdateHotkeyUi();
            UpdateStartStopUi();
        };
        Unloaded += (s, e) =>
        {
            if (_unloaded) return;
            _unloaded = true;
            _clicker.StateChanged -= OnClickerStateChanged;
            _toggleHotkey.StateChanged -= OnToggleHotkeyStateChanged;
            // La hotkey y el autoclicker siguen activos sin la página abierta: es una
            // herramienta global. Se detienen al cerrar la app (MainWindow_Closed).
        };
    }

    // ===================== Intervalo =====================

    private TimeSpan? GetInterval()
    {
        try
        {
            var total = TimeSpan.FromHours(_hoursBox.Value) + TimeSpan.FromMinutes(_minutesBox.Value)
                        + TimeSpan.FromSeconds(_secondsBox.Value) + TimeSpan.FromMilliseconds(_millisecondsBox.Value);
            if (total < TimeSpan.FromMilliseconds(1))
            {
                FeedbackError("El intervalo debe ser de al menos 1 ms.");
                return null;
            }
            return total;
        }
        catch (Exception)
        {
            FeedbackError("Ingresá valores válidos en el intervalo.");
            return null;
        }
    }

    private int? GetLimit()
    {
        if (!_limitSwitch.IsOn) return null;
        var limit = (int)Math.Round(_limitBox.Value);
        return limit >= 1 ? limit : null;
    }

    private TimeSpan? GetMaxDuration()
    {
        if (!_durationSwitch.IsOn) return null;
        var total = TimeSpan.FromHours(_durationHoursBox.Value) + TimeSpan.FromMinutes(_durationMinutesBox.Value)
                    + TimeSpan.FromSeconds(_durationSecondsBox.Value) + TimeSpan.FromMilliseconds(_durationMillisecondsBox.Value);
        return total >= TimeSpan.FromMilliseconds(1) ? total : null;
    }

    private (int? X, int? Y) GetPosition() => (TryParseInt(_posXBox.Text), TryParseInt(_posYBox.Text));

    private static int? TryParseInt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    // ===================== Acciones =====================

    private void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_clicker.IsRunning)
        {
            _clicker.Stop();
            _logging.LogInfo("Autoclicker: detenido por el usuario.");
            return;
        }
        var interval = GetInterval();
        if (interval == null) return;
        var (x, y) = GetPosition();
        _limitReached = false;
        var limit = GetLimit();
        var duration = GetMaxDuration();
        _clicker.Start(interval.Value, limit, duration, TimeSpan.FromSeconds(3), _doubleClickSwitch.IsOn, _cornerStopSwitch.IsOn, x, y);
        _logging.LogInfo(
            $"Autoclicker: iniciado (cada {interval.Value.TotalMilliseconds:0} ms" +
            (limit.HasValue ? $", máx {limit} clics" : "") +
            (duration.HasValue ? $", límite {duration.Value.TotalSeconds:0.#} s" : "") +
            (x.HasValue ? $", posición ({x},{y})" : "") +
            (_doubleClickSwitch.IsOn ? ", doble clic" : "") +
            (_cornerStopSwitch.IsOn ? ", parada en esquina" : "") + ").");

        var extra = new StringBuilder();
        if (limit.HasValue) extra.Append($", {Bridge.T("máx {0} clics", limit)}");
        if (duration.HasValue) extra.Append($", {Bridge.T("tiempo límite {0}", FormatInterval(duration.Value))}");
        if (_doubleClickSwitch.IsOn) extra.Append($", {Bridge.T("Doble click")}");
        if (_cornerStopSwitch.IsOn) extra.Append($", {Bridge.T("Parada en esquina")}");
        ShowStatus(Bridge.T("▶ Iniciando en 3 segundos — clics cada {0}{1}{2}. Posicioná el mouse y presioná {3} para cancelar.",
            FormatInterval(interval.Value),
            x.HasValue ? Bridge.T(" en ({0},{1})", x, y) : "",
            extra,
            HotkeyName()), AccentBrush, persistent: true);
    }

    private void UseCurrentPositionButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetCursorPos(out var pt))
        {
            _posXBox.Text = pt.X.ToString(CultureInfo.InvariantCulture);
            _posYBox.Text = pt.Y.ToString(CultureInfo.InvariantCulture);
            _currentPosText.Text = Bridge.T("Posición actual capturada: X={0} · Y={1}", pt.X, pt.Y);
            _currentPosText.Foreground = Bridge.Solid("SuccessBrush");
            _currentPosText.Visibility = Visibility.Visible;
        }
        else
        {
            _currentPosText.Text = "✗ " + Bridge.T("No se pudo obtener la posición del cursor.");
            _currentPosText.Foreground = Bridge.Solid("ErrorBrush");
            _currentPosText.Visibility = Visibility.Visible;
        }
    }

    private void OnClickerStateChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_unloaded) return;
            UpdateStartStopUi();
            if (_clicker.IsRunning)
            {
                _limitReached = false;
                if (_clicker.Clicks == 1)
                    ShowStatus(Bridge.T("✓ Generando clics... {0} generado — presioná {1} para detener.", _clicker.Clicks, HotkeyName()), AccentBrush, persistent: true);
            }
            else if (!_limitReached && _clicker.Clicks > 0)
            {
                ShowStatus(Bridge.T("✓ Detenido — {0} clics generados.", _clicker.Clicks), Bridge.Solid("SuccessBrush"));
            }
        });
    }

    private void UpdateStartStopUi()
    {
        _startStopButton.Content = _clicker.IsRunning
            ? Bridge.T("Detener ({0})", HotkeyName())
            : Bridge.T("Iniciar ({0})", HotkeyName());
    }

    private string HotkeyName()
    {
        var sb = new StringBuilder();
        if (_hkCtrl) sb.Append("Ctrl+");
        if (_hkAlt) sb.Append("Alt+");
        if (_hkShift) sb.Append("Shift+");
        if (_hkWin) sb.Append("Win+");
        sb.Append(_hkKey.ToString());
        return sb.ToString();
    }

    private static string FormatInterval(TimeSpan t)
    {
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m {t.Seconds}s {t.Milliseconds}ms";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m {t.Seconds}s {t.Milliseconds}ms";
        if (t.TotalSeconds >= 1) return $"{t.Seconds}s {t.Milliseconds}ms";
        return $"{t.Milliseconds}ms";
    }

    // ===================== Persistencia de la configuración =====================

    private static double SafeValue(double v) => double.IsFinite(v) ? v : 0.0;

    private void SaveConfig()
    {
        if (_loading) return;
        try
        {
            double intervalMs = Math.Max(1.0, SafeValue(_hoursBox.Value) * 3600000.0 + SafeValue(_minutesBox.Value) * 60000.0
                + SafeValue(_secondsBox.Value) * 1000.0 + SafeValue(_millisecondsBox.Value));
            double durationMs = Math.Max(0.0, SafeValue(_durationHoursBox.Value) * 3600000.0 + SafeValue(_durationMinutesBox.Value) * 60000.0
                + SafeValue(_durationSecondsBox.Value) * 1000.0 + SafeValue(_durationMillisecondsBox.Value));
            _settings.Set("autoclicker.intervalMs", intervalMs);
            _settings.Set("autoclicker.doubleClick", _doubleClickSwitch.IsOn);
            _settings.Set("autoclicker.cornerStop", _cornerStopSwitch.IsOn);
            _settings.Set("autoclicker.limitEnabled", _limitSwitch.IsOn);
            _settings.Set("autoclicker.maxClicks", (int)Math.Max(1.0, Math.Round(SafeValue(_limitBox.Value))));
            _settings.Set("autoclicker.durationEnabled", _durationSwitch.IsOn);
            _settings.Set("autoclicker.maxDurationMs", durationMs);
            _settings.Set("autoclicker.posX", _posXBox.Text ?? "");
            _settings.Set("autoclicker.posY", _posYBox.Text ?? "");
            _settings.Save();
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Autoclicker: no se pudo guardar la configuración: {ex.Message}");
        }
    }

    private void ApplyIntervalMs(double totalMs)
    {
        if (!double.IsFinite(totalMs)) totalMs = 100.0;
        long ms = (long)Math.Round(Math.Max(1.0, totalMs));
        _hoursBox.Value = Math.Min(23, ms / 3600000); ms %= 3600000;
        _minutesBox.Value = Math.Min(59, ms / 60000); ms %= 60000;
        _secondsBox.Value = Math.Min(59, ms / 1000); ms %= 1000;
        _millisecondsBox.Value = ms;
    }

    private void ApplyDurationMs(double totalMs)
    {
        if (!double.IsFinite(totalMs)) totalMs = 0.0;
        long ms = (long)Math.Round(Math.Max(0.0, totalMs));
        _durationHoursBox.Value = Math.Min(23, ms / 3600000); ms %= 3600000;
        _durationMinutesBox.Value = Math.Min(59, ms / 60000); ms %= 60000;
        _durationSecondsBox.Value = Math.Min(59, ms / 1000); ms %= 1000;
        _durationMillisecondsBox.Value = ms;
    }

    // ===================== Hotkey =====================

    private void HotkeyBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_capturingKey) return;
        e.Handled = true;
        var k = e.Key;
        if (k == VirtualKey.Control || k == VirtualKey.Shift || k == VirtualKey.Menu || k == VirtualKey.LeftWindows || k == VirtualKey.RightWindows)
            return;
        _hkKey = k;
        _hkCtrl = IsDown(VirtualKey.Control) || IsDown(VirtualKey.LeftControl) || IsDown(VirtualKey.RightControl);
        _hkAlt = IsDown(VirtualKey.Menu) || IsDown(VirtualKey.LeftMenu) || IsDown(VirtualKey.RightMenu);
        _hkShift = IsDown(VirtualKey.Shift) || IsDown(VirtualKey.LeftShift) || IsDown(VirtualKey.RightShift);
        _hkWin = IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows);
        _capturingKey = false;
        _hotkeyBox.Text = HotkeyName();
        _settings.Set("autoclicker.hotkeyVk", (int)_hkKey);
        _settings.Set("autoclicker.hotkeyAlt", _hkAlt);
        _settings.Set("autoclicker.hotkeyCtrl", _hkCtrl);
        _settings.Set("autoclicker.hotkeyShift", _hkShift);
        _settings.Set("autoclicker.hotkeyWin", _hkWin);
        _settings.Save();
        RegisterHotkey();
        UpdateHotkeyUi();
        UpdateStartStopUi();
    }

    private static bool IsDown(VirtualKey key)
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private void HotkeyBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _capturingKey = true;
        _hotkeyBox.Text = Bridge.T("Presioná una tecla...");
    }

    private void HotkeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_capturingKey) { _capturingKey = false; _hotkeyBox.Text = HotkeyName(); }
    }

    private void UpdateHotkeyUi()
        => _hotkeyStatusText.Text = Bridge.T("Hotkey activa: {0} — funciona desde cualquier aplicación", HotkeyName());

    private void ApplyEnabledState(bool on)
    {
        _settingsRoot.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _disabledHint.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (!on)
        {
            _clicker.Stop();
            _clicker.UnregisterHotKey();
        }
    }

    private void RegisterHotkey()
    {
        if (!_enabledToggle.IsOn) return;
        bool ok = _clicker.RegisterHotKey((uint)_hkKey, _hkAlt, _hkCtrl, _hkShift, _hkWin);
        if (!ok)
        {
            _logging.LogWarning($"Autoclicker: no se pudo registrar la hotkey {HotkeyName()}.");
            ShowStatus("⚠ " + Bridge.T("No se pudo registrar {0}: puede estar en uso por otra aplicación.", HotkeyName()), Bridge.Solid("WarningBrush"));
        }
        else if (!_settings.Get("autoclicker.hotkeyActive", false))
        {
            // Recordar que la hotkey ya está en uso: al abrir la app se registra sola.
            _settings.Set("autoclicker.hotkeyActive", true);
            _settings.Save();
        }
    }

    // ===================== Feedback =====================

    private void ShowStatus(string text, SolidColorBrush brush, bool persistent = false)
    {
        _statusText.Text = text;
        _statusText.Foreground = brush;
        _statusText.Visibility = Visibility.Visible;
    }

    private void FeedbackError(string message) => ShowStatus("✗ " + Bridge.T(message), Bridge.Solid("ErrorBrush"));

    // ===================== Atajo de activar/desactivar =====================

    private void OnToggleHotkeyStateChanged(bool enabled)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_unloaded) return;
            if (_enabledToggle.IsOn != enabled)
            {
                _loading = true;
                try { _enabledToggle.IsOn = enabled; }
                finally { _loading = false; }
            }
            ApplyEnabledState(enabled);
            UpdateStartStopUi();
        });
    }

    private void UpdateToggleHotkeyDisplay()
    {
        _toggleHotkeyButton.Content = Bridge.T("Atajo: {0}",
            _toggleHotkey.Vk == 0 ? Bridge.T("Sin atajo") : HotkeyText.Label(_toggleHotkey.Vk, _toggleHotkey.Mods, Bridge.T));
        _toggleHotkeyClear.Visibility = _toggleHotkey.Vk == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async System.Threading.Tasks.Task CaptureToggleHotkeyAsync()
    {
        if (XamlRoot == null || _capturingToggleHotkey) return;
        _capturingToggleHotkey = true;
        _toggleHotkeyButton.Content = Bridge.T("Cancelar captura");
        _toggleHotkeyStatus.Text = Bridge.T("Capturando atajo... presioná una tecla o un botón del mouse. Esc para cancelar.");
        _toggleHotkeyStatus.Visibility = Visibility.Visible;
        try
        {
            var status = new TextBlock
            {
                Text = Bridge.T("Presioná la nueva tecla... Esc para cancelar."),
                TextWrapping = TextWrapping.Wrap, FontSize = 12
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Bridge.T("Atajo de teclado"),
                Content = status,
                CloseButtonText = Bridge.T("Cancelar")
            };
            var tcs = new System.Threading.Tasks.TaskCompletionSource<(int Vk, int Mods)>();
            var heldAtStart = new HashSet<int>();
            foreach (int vk in HotkeyText.CaptureCandidates)
            {
                if (RawKeyDown(vk)) heldAtStart.Add(vk);
            }
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(40);
            timer.Tick += (_, _) =>
            {
                foreach (int held in heldAtStart.ToList())
                    if (!RawKeyDown(held)) heldAtStart.Remove(held);
                if (RawKeyDown(0x1B))
                {
                    timer.Stop();
                    tcs.TrySetResult((0, 0));
                    dialog.Hide();
                    return;
                }
                foreach (int vk in HotkeyText.CaptureCandidates)
                {
                    if (heldAtStart.Contains(vk) || !RawKeyDown(vk)) continue;
                    int mods = 0;
                    if (RawKeyDown(0x11)) mods |= ToggleHotkey.ModCtrl;
                    if (RawKeyDown(0x10)) mods |= ToggleHotkey.ModShift;
                    if (RawKeyDown(0x12)) mods |= ToggleHotkey.ModAlt;
                    if (RawKeyDown(0x5B) || RawKeyDown(0x5C)) mods |= ToggleHotkey.ModWin;
                    timer.Stop();
                    tcs.TrySetResult((vk, mods));
                    dialog.Hide();
                    return;
                }
            };
            timer.Start();
            await dialog.ShowAsync();
            timer.Stop();
            (int Vk, int Mods) chosen = tcs.Task.IsCompleted ? tcs.Task.Result : (0, 0);
            if (chosen.Vk > 0)
            {
                _toggleHotkey.SetHotkey(chosen.Vk, chosen.Mods);
                UpdateToggleHotkeyDisplay();
            }
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Autoclicker: no se pudo capturar el atajo de activación: {ex.Message}");
        }
        finally
        {
            _capturingToggleHotkey = false;
            _toggleHotkeyStatus.Visibility = Visibility.Collapsed;
            UpdateToggleHotkeyDisplay();
        }
    }

    private static bool RawKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    // ===================== P/Invoke =====================

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
