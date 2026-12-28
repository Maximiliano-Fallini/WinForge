using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Services;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Macros;

/// <summary>Página del componente, armada 100% en código (sin XAML compilado).</summary>
internal sealed class MacrosPage : Page
{
    private readonly IMacroService _macroService;
    private readonly MacroHotkeys _hotkeys;
    private readonly ILoggingService _loggingService;
    private readonly ISettingsService _settingsService;

    private readonly SolidColorBrush _accent;
    private readonly SolidColorBrush _secondary;
    private readonly SolidColorBrush _success;
    private readonly SolidColorBrush _warning;
    private readonly SolidColorBrush _error;
    private readonly Brush _cardBg;

    private const string RecordMouseSettingKey = "macros.recordMouse";

    // Lista de macros (estilo 05: cards sueltas con acento lateral)
    private readonly StackPanel _listSection;
    private readonly StackPanel _macrosList = new() { Spacing = 8 };
    private readonly Button _newButton;
    private readonly TextBlock _emptyText;
    private readonly TextBlock _countText;
    private readonly TextBlock _listStatus = new() { Text = "", FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };

    // Encabezado
    private readonly ToggleSwitch _enabledToggle;
    private readonly TextBlock _disabledHint;
    // Atajo global para activar/desactivar las macros, al lado del interruptor.
    private readonly Button _toggleHotkeyButton;
    private readonly Button _toggleHotkeyClear;
    private readonly TextBlock _toggleHotkeyStatus;

    // Editor
    private readonly Border _editorCard;
    private readonly TextBlock _editorTitle;
    private readonly TextBox _nameBox;
    private readonly ListView _eventsList = new() { MinHeight = 180, MaxHeight = 420, SelectionMode = ListViewSelectionMode.Single };
    private readonly TextBlock _recordStatus = new() { Text = "", FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    private readonly Button _startRec;
    private readonly Button _stopRec;
    private readonly Button _deleteEvent;
    private readonly NumberBox _delayBox;
    private readonly ToggleSwitch _recordMouseToggle;
    private readonly Button _assignHotkey;
    private readonly Button _clearHotkey;
    private readonly TextBlock _hotkeyStatus = new() { Text = "", FontSize = 11, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    private readonly RadioButton _runOnce;
    private readonly RadioButton _runRepeat;
    private readonly NumberBox _repeatBox;
    private readonly TextBlock _saveStatus = new() { Text = "", FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };

    private List<MacroDefinition> _macros = new();
    private List<MacroStep>? _recordedSteps;
    private bool _recording;
    private int _editingIndex = -1;
    private int _editingHotkeyVk;
    private int _editingHotkeyMods;
    private bool _capturingHotkey;
    private bool _capturingToggleHotkey;
    private int _toggleHotkeyVk;
    private int _toggleHotkeyMods;
    private int _capturePrevMouseState;
    private DispatcherQueueTimer? _captureTimer;

    private const int ModAlt = 0x1;
    private const int ModCtrl = 0x2;
    private const int ModShift = 0x4;
    private const int ModWin = 0x8;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    private static bool KeyIsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public MacrosPage(IServiceProvider services)
    {
        _macroService = (services.GetService(typeof(IMacroService)) as IMacroService)!;
        _settingsService = (services.GetService(typeof(ISettingsService)) as ISettingsService)!;
        _loggingService = (services.GetService(typeof(ILoggingService)) as ILoggingService)!;
        // Instancia compartida con el arranque en segundo plano (StartBackground): si la
        // página abre después, reutiliza el mismo vigilante y no duplica los hilos.
        _hotkeys = MacroHotkeys.GetOrCreate(_macroService, _settingsService, _loggingService);

        Bridge.Resolve();
        _accent = Bridge.Solid("AccentBrush");
        _secondary = Bridge.Solid("SecondaryTextBrush");
        _success = Bridge.Solid("SuccessBrush");
        _warning = Bridge.Solid("WarningBrush");
        _error = Bridge.Solid("ErrorBrush");
        _cardBg = Bridge.Brush("CardBackgroundBrush");

        Border Card(FrameworkElement child) => new()
        {
            Background = _cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = child
        };
        Button MakeButton(string text, bool accent = false)
        {
            var b = new Button
            {
                Content = Bridge.T(text), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(14, 8, 14, 8), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            if (accent) { b.Background = _accent; b.Foreground = Bridge.Solid("AccentForegroundBrush"); }
            return b;
        }
        TextBlock Hint(string text) => new() { Text = Bridge.T(text), FontSize = 12, Foreground = _secondary, TextWrapping = TextWrapping.Wrap };

        // ===== Encabezado (como el resto de componentes): ícono de color + título =====
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(new FontIcon
        {
            Glyph = "\uE70F", FontSize = 20, Foreground = _accent, VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = Bridge.T("Macros"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 22,
            VerticalAlignment = VerticalAlignment.Center
        });
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 4) };
        header.Children.Add(titleRow);

        // ===== Barra de activación: el interruptor de macros + el atajo global =====
        _enabledToggle = new ToggleSwitch
        {
            OnContent = Bridge.T("Activadas"), OffContent = Bridge.T("Desactivadas"),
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
        _toggleHotkeyStatus = new TextBlock { Text = "", FontSize = 11, Foreground = _secondary, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var toggleButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        toggleButtons.Children.Add(new TextBlock
        {
            Text = Bridge.T("Atajo para activar o desactivar"), FontSize = 12, Foreground = _secondary,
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
        _disabledHint = Hint("Las macros están desactivadas. Activá el interruptor para usarlas.");
        _disabledHint.Visibility = Visibility.Collapsed;
        var actStack = new StackPanel { Spacing = 6 };
        actStack.Children.Add(actRow);
        actStack.Children.Add(_toggleHotkeyStatus);
        actStack.Children.Add(_disabledHint);
        var actBar = new Border
        {
            Background = _cardBg, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Child = actStack
        };

        // Crear macro va debajo de la barra de activación.
        _newButton = MakeButton("Crear macro", accent: true);
        var createRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        createRow.Children.Add(_newButton);

        // ===== Lista de macros (estilo 05): cards con acento lateral =====
        _emptyText = Hint("Todavía no hay macros. Creá la primera con “Nueva macro”.");
        _emptyText.Visibility = Visibility.Collapsed;
        _countText = new TextBlock
        {
            Text = "", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _secondary, CharacterSpacing = 40
        };
        _listSection = new StackPanel { Spacing = 8 };
        _listSection.Children.Add(_macrosList);
        _listSection.Children.Add(_emptyText);
        _listSection.Children.Add(_listStatus);
        _listSection.Children.Add(_countText);

        // ===== Card 3: editor =====
        _editorTitle = new TextBlock { Text = Bridge.T("Crear macro"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var editorHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        editorHeader.Children.Add(new FontIcon { Glyph = "\uE8FD", FontSize = 16, Foreground = _accent, VerticalAlignment = VerticalAlignment.Center });
        editorHeader.Children.Add(_editorTitle);

        _nameBox = new TextBox
        {
            Header = Bridge.T("Nombre"), PlaceholderText = Bridge.T("Ej.: Doble click rápido"),
            MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left
        };

        // Columna eventos
        var eventsArea = new Border { Background = Bridge.Brush("AppBackgroundBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(8), Margin = new Thickness(0, 8, 0, 0), Child = _eventsList };
        var eventsCol = new StackPanel { Spacing = 0 };
        eventsCol.Children.Add(new TextBlock { Text = Bridge.T("Eventos"), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        eventsCol.Children.Add(eventsArea);
        eventsCol.Children.Add(_recordStatus);

        // Columna grabación
        _startRec = MakeButton("Iniciar grabación");
        _stopRec = MakeButton("Parar grabación");
        _stopRec.IsEnabled = false;
        _deleteEvent = MakeButton("Borrar");
        _deleteEvent.IsEnabled = false;
        _delayBox = new NumberBox
        {
            Minimum = 0, Maximum = 10000, SmallChange = 10, LargeChange = 100,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Value = 150
        };
        var recCol = new StackPanel { Spacing = 8, MinWidth = 150 };
        recCol.Children.Add(_startRec);
        recCol.Children.Add(_stopRec);
        recCol.Children.Add(_deleteEvent);
        recCol.Children.Add(new TextBlock { Text = Bridge.T("Delay entre eventos"), FontSize = 12, Foreground = _secondary, Margin = new Thickness(0, 10, 0, 0) });
        recCol.Children.Add(_delayBox);
        recCol.Children.Add(new TextBlock { Text = Bridge.T("ms (0,15 s por defecto)"), FontSize = 11, Foreground = _secondary });

        // Columna opciones
        _recordMouseToggle = new ToggleSwitch { Header = Bridge.T("Botones del mouse"), IsOn = false };
        _assignHotkey = new Button
        {
            Content = Bridge.T("Asignar a: {0}", Bridge.T("Sin atajo")),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7), FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _clearHotkey = new Button
        {
            Content = Bridge.T("Quitar atajo"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7),
            FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed
        };
        _runOnce = new RadioButton { Content = Bridge.T("Una sola vez"), GroupName = "RunMode", IsChecked = true };
        _runRepeat = new RadioButton { Content = Bridge.T("Repetir"), GroupName = "RunMode" };
        _repeatBox = new NumberBox
        {
            Minimum = 2, Maximum = 999, SmallChange = 1, LargeChange = 10,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Value = 5, IsEnabled = false
        };
        var hotkeyStack = new StackPanel { Spacing = 6 };
        hotkeyStack.Children.Add(new TextBlock { Text = Bridge.T("Asignar a"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        hotkeyStack.Children.Add(_assignHotkey);
        hotkeyStack.Children.Add(_clearHotkey);
        hotkeyStack.Children.Add(_hotkeyStatus);
        var runStack = new StackPanel { Spacing = 6 };
        runStack.Children.Add(new TextBlock { Text = Bridge.T("Ejecutar"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        runStack.Children.Add(_runOnce);
        runStack.Children.Add(_runRepeat);
        runStack.Children.Add(_repeatBox);

        var optsCol = new StackPanel { Spacing = 12, MinWidth = 180 };
        optsCol.Children.Add(_recordMouseToggle);
        optsCol.Children.Add(new TextBlock { Text = Bridge.T("Captura clics izquierdo, derecho y medio con su posición."), FontSize = 11, Foreground = _secondary, TextWrapping = TextWrapping.Wrap });
        optsCol.Children.Add(hotkeyStack);
        optsCol.Children.Add(runStack);

        var columns = new Grid { ColumnSpacing = 16 };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        columns.Children.Add(eventsCol);
        Grid.SetColumn(recCol, 1); columns.Children.Add(recCol);
        Grid.SetColumn(optsCol, 2); columns.Children.Add(optsCol);

        var saveButton = MakeButton("Guardar", accent: true);
        saveButton.MinWidth = 130;
        var cancelButton = MakeButton("Cancelar");
        cancelButton.MinWidth = 110;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(saveButton);
        actions.Children.Add(cancelButton);

        var editorStack = new StackPanel { Spacing = 12 };
        editorStack.Children.Add(editorHeader);
        editorStack.Children.Add(_nameBox);
        editorStack.Children.Add(columns);
        editorStack.Children.Add(actions);
        editorStack.Children.Add(_saveStatus);
        _editorCard = Card(editorStack);
        _editorCard.Visibility = Visibility.Collapsed;

        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        root.Children.Add(header);
        root.Children.Add(actBar);
        root.Children.Add(createRow);
        root.Children.Add(_listSection);
        root.Children.Add(_editorCard);
        Content = new Grid { Background = Bridge.Brush("AppBackgroundBrush"), Children = { new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = root } } };

        // ===== Eventos =====
        _enabledToggle.Toggled += (s, e) =>
        {
            _hotkeys.Enabled = _enabledToggle.IsOn;
            if (_enabledToggle.IsOn) _hotkeys.EnsureStarted();
            ApplyEnabledState();
        };
        _toggleHotkeyButton.Click += ToggleHotkeyButton_Click;
        _toggleHotkeyClear.Click += (s, e) =>
        {
            _toggleHotkeyVk = 0;
            _toggleHotkeyMods = 0;
            _hotkeys.SetToggleHotkey(0, 0);
            UpdateToggleHotkeyDisplay();
        };
        _newButton.Click += (s, e) => OpenEditor(null);
        saveButton.Click += SaveMacroButton_Click;
        cancelButton.Click += (s, e) => CloseEditor();
        _startRec.Click += StartRecordButton_Click;
        _stopRec.Click += (s, e) => _macroService.StopRecording();
        _deleteEvent.Click += DeleteEventButton_Click;
        _eventsList.SelectionChanged += (s, e) => _deleteEvent.IsEnabled = _eventsList.SelectedIndex >= 0;
        _eventsList.DoubleTapped += EventsList_DoubleTapped;
        _delayBox.ValueChanged += (s, args) => { if (_editorCard.Visibility == Visibility.Visible) RebuildEventsList(); };
        _assignHotkey.Click += AssignHotkeyButton_Click;
        _clearHotkey.Click += (s, e) => { _editingHotkeyVk = 0; _editingHotkeyMods = 0; UpdateHotkeyDisplay(); };
        _runOnce.Checked += RunMode_Checked;
        _runRepeat.Checked += RunMode_Checked;
        _recordMouseToggle.IsOn = _settingsService.Get(RecordMouseSettingKey, false);
        _recordMouseToggle.Toggled += (s, e) =>
        {
            _settingsService.Set(RecordMouseSettingKey, _recordMouseToggle.IsOn);
            _settingsService.Save();
        };

        Loaded += OnLoaded;
        Unloaded += (s, e) =>
        {
            StopHotkeyCapture();
            // La página se reutiliza desde la caché del host: el handler se suscribe en
            // Loaded y se suelta acá para no dejar copias apuntando a la UI oculta.
            _hotkeys.EnabledChanged -= OnHotkeysEnabledChanged;
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _hotkeys.EnabledChanged -= OnHotkeysEnabledChanged;
            _hotkeys.EnabledChanged += OnHotkeysEnabledChanged;
            _macros = _macroService.Load();
            _macroService.UpdateArmedMacros(_macros);
            _toggleHotkeyVk = _settingsService.Get(MacroHotkeys.ToggleHotkeyVkKey, 0);
            _toggleHotkeyMods = _settingsService.Get(MacroHotkeys.ToggleHotkeyModsKey, 0);
            UpdateToggleHotkeyDisplay();
            _hotkeys.EnsureStarted();
            if (_enabledToggle.IsOn != _hotkeys.Enabled)
                _enabledToggle.IsOn = _hotkeys.Enabled;
            else
                ApplyEnabledState();
            RebuildMacroList();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Macros: no se pudieron cargar las macros: {ex.Message}");
        }
    }

    // ===== Lista =====
    private void RebuildMacroList()
    {
        _macrosList.Children.Clear();
        foreach (var macro in _macros)
            _macrosList.Children.Add(BuildMacroRow(macro));
        _emptyText.Visibility = _macros.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _countText.Visibility = _macros.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _countText.Text = _macros.Count == 1 ? Bridge.T("1 macro guardada") : Bridge.T("{0} macros guardadas", _macros.Count);
    }

    private Border BuildMacroRow(MacroDefinition macro)
    {
        var name = new TextBlock
        {
            Text = macro.Name.ToUpperInvariant(), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            CharacterSpacing = 100, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var sub = new TextBlock
        {
            Text = MacroSubtitle(macro), FontSize = 12, Foreground = _secondary, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var info = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(name);
        info.Children.Add(sub);

        var icon = new Grid { Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Center };
        icon.Children.Add(new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Background = _accent, Opacity = 0.14
        });
        icon.Children.Add(new FontIcon
        {
            Glyph = "\uE945", FontSize = 16, Foreground = _accent,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        });

        var editBtn = new Button
        {
            Content = Bridge.T("Editar"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7),
            MinWidth = 80, VerticalAlignment = VerticalAlignment.Center
        };
        editBtn.Click += (s, e) => OpenEditor(macro);
        var delBtn = new Button
        {
            Content = Bridge.T("Eliminar"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7),
            MinWidth = 80, VerticalAlignment = VerticalAlignment.Center
        };
        delBtn.Click += (s, e) => DeleteMacro(macro);

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(icon);
        Grid.SetColumn(info, 1); grid.Children.Add(info);
        Grid.SetColumn(editBtn, 2); grid.Children.Add(editBtn);
        Grid.SetColumn(delBtn, 3); grid.Children.Add(delBtn);

        return new Border
        {
            Background = _cardBg, CornerRadius = new CornerRadius(12),
            BorderBrush = _accent, BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(18), Child = grid
        };
    }

    private string MacroSubtitle(MacroDefinition macro)
    {
        string loop = macro.LoopCount < 0 ? Bridge.T("Infinito")
            : macro.LoopCount <= 1 ? Bridge.T("Una vez")
            : Bridge.T("{0} veces", macro.LoopCount);
        string hotkey = macro.HotkeyVk == 0 ? Bridge.T("Sin atajo") : HotkeyName(macro.HotkeyVk, macro.HotkeyModifiers);
        return Bridge.T("Atajo: {0} · {1} pasos · {2}", hotkey, macro.Steps.Count, loop);
    }

    // ===== Editor =====
    private void OpenEditor(MacroDefinition? existing)
    {
        if (_recording) _macroService.StopRecording();
        StopHotkeyCapture();

        _editingIndex = existing == null ? -1 : _macros.IndexOf(existing);
        _editorTitle.Text = Bridge.T(existing == null ? "Crear macro" : "Editar macro");
        _nameBox.Text = existing?.Name ?? "";
        _recordedSteps = existing is { Steps.Count: > 0 } e ? new List<MacroStep>(e.Steps) : new List<MacroStep>();
        _editingHotkeyVk = existing?.HotkeyVk ?? 0;
        _editingHotkeyMods = existing?.HotkeyModifiers ?? 0;
        var firstDelay = existing?.Steps.FirstOrDefault(s => s.Kind == MacroStepKind.Delay);
        _delayBox.Value = firstDelay != null ? Math.Min(10000, firstDelay.DelayMs) : 150;
        if (existing is { LoopCount: < 0 })
        {
            _runOnce.IsChecked = false;
            _runRepeat.IsChecked = true;
            _repeatBox.Value = 5;
        }
        else
        {
            _runOnce.IsChecked = true;
            _runRepeat.IsChecked = false;
            _repeatBox.Value = existing is { LoopCount: > 1 } m ? Math.Min(999, m.LoopCount) : 5;
        }
        _recording = false;
        SetRecordingButtons(false);
        _recordStatus.Visibility = Visibility.Collapsed;
        RebuildEventsList();
        UpdateHotkeyDisplay();
        _saveStatus.Visibility = Visibility.Collapsed;
        _editorCard.Visibility = Visibility.Visible;
        UpdateNewMacroButton();
    }

    private void CloseEditor()
    {
        StopHotkeyCapture();
        _editorCard.Visibility = Visibility.Collapsed;
        _editingIndex = -1;
        UpdateNewMacroButton();
    }

    private void UpdateNewMacroButton()
    {
        bool editing = _editorCard.Visibility == Visibility.Visible;
        _newButton.Content = editing ? Bridge.T("Creando macro...") : Bridge.T("Crear macro");
        _newButton.IsEnabled = !editing;
    }

    private void ApplyEnabledState()
    {
        bool on = _enabledToggle.IsOn;
        if (!on)
        {
            _hotkeys.Stop();
            if (_editorCard.Visibility == Visibility.Visible) CloseEditor();
        }
        _listSection.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _disabledHint.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        UpdateNewMacroButton();
    }

    private void SaveMacroButton_Click(object sender, RoutedEventArgs e)
    {
        var name = _nameBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowStatus(_saveStatus, "Error", Bridge.T("Ingresá un nombre para la macro."));
            return;
        }
        if (_recordedSteps == null || _recordedSteps.Count == 0)
        {
            ShowStatus(_saveStatus, "Error", Bridge.T("Primero grabá una macro (al menos un paso)."));
            return;
        }

        int loop = _runRepeat.IsChecked == true ? (int)Math.Max(2, _repeatBox.Value) : 1;
        var macro = new MacroDefinition(name, _editingHotkeyVk, _editingHotkeyMods, loop, _recordedSteps ?? new List<MacroStep>());

        if (_editingIndex >= 0 && _editingIndex < _macros.Count)
            _macros[_editingIndex] = macro;
        else
            _macros.Add(macro);

        try
        {
            _settingsService.Set(RecordMouseSettingKey, _recordMouseToggle.IsOn);
            _settingsService.Save();
            _macroService.Save(_macros);
            _macroService.UpdateArmedMacros(_macros);
            _hotkeys.EnsureStarted();
        }
        catch (Exception ex)
        {
            ShowStatus(_saveStatus, "Error", Bridge.T("No se pudo guardar: {0}", ex.Message));
            return;
        }

        _loggingService.LogInfo($"Macros: macro «{name}» guardada ({macro.Steps.Count} pasos, {loop} repetición(es)).");
        CloseEditor();
        RebuildMacroList();
        ShowStatus(_listStatus, "Success", Bridge.T("Macro guardada: {0}", name));
    }

    private async void DeleteMacro(MacroDefinition macro)
    {
        if (XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Bridge.T("Borrar macro"),
            Content = Bridge.T("¿Borrar la macro “{0}”? Esta acción no se puede deshacer.", macro.Name),
            PrimaryButtonText = Bridge.T("Borrar"),
            CloseButtonText = Bridge.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        _macros.Remove(macro);
        _hotkeys.StopIfPlaying(macro.Name);
        try
        {
            _macroService.Save(_macros);
            _macroService.UpdateArmedMacros(_macros);
            if (!_macros.Any(m => m.HotkeyVk != 0 && m.Steps.Count > 0))
                _hotkeys.Stop();
            _loggingService.LogInfo($"Macros: macro «{macro.Name}» eliminada.");
        }
        catch (Exception ex)
        {
            ShowStatus(_listStatus, "Error", Bridge.T("No se pudo guardar: {0}", ex.Message));
        }
        RebuildMacroList();
        ShowStatus(_listStatus, "Success", Bridge.T("Macro eliminada."));
    }

    // ===== Grabación =====
    private void StartRecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recording) return;

        _recordedSteps = new List<MacroStep>();
        RebuildEventsList();
        _recording = true;
        SetRecordingButtons(true);
        _loggingService.LogInfo("Macros: grabación iniciada (F9 para detener).");
        _recordStatus.Text = Bridge.T("Grabando... presioná F9 para detener.");
        _recordStatus.Foreground = _accent;
        _recordStatus.Visibility = Visibility.Visible;
        _stopRec.Focus(FocusState.Programmatic);

        _macroService.StartRecording(MacroService.DefaultRecordStopKey, _recordMouseToggle.IsOn,
            step => DispatcherQueue.TryEnqueue(() => AppendEventStep(step)),
            steps => DispatcherQueue.TryEnqueue(() =>
            {
                _recording = false;
                SetRecordingButtons(false);
                _loggingService.LogInfo($"Macros: grabación terminada ({steps.Count} pasos capturados).");
                _recordStatus.Foreground = steps.Count > 0 ? _success : _warning;
                _recordStatus.Text = steps.Count == 0
                    ? Bridge.T("No se capturó ningún paso.")
                    : Bridge.T("{0} pasos capturados", steps.Count);
            }));
    }

    private void SetRecordingButtons(bool recording)
    {
        _startRec.IsEnabled = !recording;
        if (!recording && _stopRec.IsEnabled)
            _startRec.Focus(FocusState.Programmatic);
        _stopRec.IsEnabled = recording;
    }

    private void RebuildEventsList()
    {
        _eventsList.Items.Clear();
        if (_recordedSteps == null) return;
        foreach (var step in _recordedSteps)
            _eventsList.Items.Add(CreateEventItem(step));
        _deleteEvent.IsEnabled = false;
    }

    private ListViewItem CreateEventItem(MacroStep step)
    {
        var text = new TextBlock { Text = StepText(step), FontSize = 12 };
        if (step.Kind == MacroStepKind.Delay) text.Foreground = _secondary;
        return new ListViewItem { Content = text, Tag = step };
    }

    private void AppendEventStep(MacroStep step)
    {
        _recordedSteps ??= new List<MacroStep>();
        if (_recordedSteps.Count > 0)
        {
            var delay = new MacroStep(MacroStepKind.Delay, 0, false, 0, false, 0, 0, (int)Math.Max(0, _delayBox.Value));
            _recordedSteps.Add(delay);
            _eventsList.Items.Add(CreateEventItem(delay));
        }
        _recordedSteps.Add(step);
        var item = CreateEventItem(step);
        _eventsList.Items.Add(item);
        _eventsList.ScrollIntoView(item);
    }

    private void DeleteEventButton_Click(object sender, RoutedEventArgs e)
    {
        int idx = _eventsList.SelectedIndex;
        if (idx < 0 || _recordedSteps == null || idx >= _recordedSteps.Count) return;
        _recordedSteps.RemoveAt(idx);
        _eventsList.Items.RemoveAt(idx);
        if (idx < _eventsList.Items.Count)
            _eventsList.SelectedIndex = idx;
        else if (_eventsList.Items.Count > 0)
            _eventsList.SelectedIndex = _eventsList.Items.Count - 1;
        else
            _deleteEvent.IsEnabled = false;
    }

    // ===== Edición de eventos =====
    private void EventsList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_recordedSteps == null || _recordedSteps.Count == 0) return;
        var original = e.OriginalSource as DependencyObject;
        while (original != null && original is not ListViewItem)
            original = VisualTreeHelper.GetParent(original);
        if (original is not ListViewItem item) return;
        int index = _eventsList.IndexFromContainer(item);
        if (index < 0 || index >= _recordedSteps.Count) return;
        if (_recordedSteps[index].Kind == MacroStepKind.Delay)
            _ = EditDelayAsync(index);
        else
            _ = EditKeyAsync(index);
    }

    private async Task EditKeyAsync(int index)
    {
        if (XamlRoot == null || _recordedSteps == null || index >= _recordedSteps.Count) return;
        var status = new TextBlock { Text = Bridge.T("Presioná la nueva tecla... Esc para cancelar."), TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = Bridge.T("Cambiar evento"), Content = status, CloseButtonText = Bridge.T("Cancelar")
        };
        var tcs = new TaskCompletionSource<int>();
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(50);
        timer.Tick += (s, _) =>
        {
            if (KeyIsDown(0x1B)) { timer.Stop(); tcs.TrySetResult(0); dialog.Hide(); return; }
            foreach (var vk in CaptureCandidates)
            {
                if (vk == 0x1B || vk == MacroService.DefaultRecordStopKey || IsModifierKey(vk)) continue;
                if (!KeyIsDown(vk)) continue;
                timer.Stop();
                tcs.TrySetResult(vk);
                dialog.Hide();
                return;
            }
        };
        timer.Start();
        await dialog.ShowAsync();
        timer.Stop();
        int chosen = tcs.Task.IsCompleted ? tcs.Task.Result : 0;
        if (chosen <= 0 || _recordedSteps == null || index >= _recordedSteps.Count) return;
        var old = _recordedSteps[index];
        _recordedSteps[index] = old with { Kind = MacroStepKind.Key, KeyCode = chosen, KeyDown = true, MouseButton = 0, MouseDown = false };
        RebuildEventsList();
    }

    private async Task EditDelayAsync(int index)
    {
        if (XamlRoot == null || _recordedSteps == null || index >= _recordedSteps.Count) return;
        var step = _recordedSteps[index];
        var box = new NumberBox
        {
            Minimum = 0, Maximum = 10000, SmallChange = 10, LargeChange = 100,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Value = Math.Max(0, step.DelayMs)
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = Bridge.T("Tiempo de espera (ms)"), FontSize = 12 });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = Bridge.T("Cambiar delay"), Content = panel,
            PrimaryButtonText = Bridge.T("Aceptar"), CloseButtonText = Bridge.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && _recordedSteps != null && index < _recordedSteps.Count)
        {
            _recordedSteps[index] = _recordedSteps[index] with { DelayMs = (int)Math.Max(0, box.Value) };
            RebuildEventsList();
        }
    }

    private string StepText(MacroStep step)
    {
        if (step.Kind == MacroStepKind.Delay) return Bridge.T("Delay - {0} ms", step.DelayMs);
        if (step.Kind == MacroStepKind.Key) return step.KeyDown ? KeyName(step.KeyCode) : $"{KeyName(step.KeyCode)} ↑";
        if (step.Kind == MacroStepKind.MouseButton) return step.MouseDown ? MouseButtonName(step.MouseButton) : $"{MouseButtonName(step.MouseButton)} ↑";
        return Bridge.T("Mouse");
    }

    private static string MouseButtonName(int button) => button switch
    {
        1 => Bridge.T("Click izquierdo"),
        2 => Bridge.T("Click derecho"),
        4 => Bridge.T("Click medio"),
        5 => Bridge.T("Click lateral atrás"),
        _ => Bridge.T("Click lateral adelante")
    };

    private void RunMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_repeatBox != null) _repeatBox.IsEnabled = _runRepeat.IsChecked == true;
    }

    // ===== Atajo =====
    private void AssignHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingHotkey) { StopHotkeyCapture(); return; }
        _capturingToggleHotkey = false;
        BeginHotkeyCapture();
    }

    private void ToggleHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingHotkey) { StopHotkeyCapture(); return; }
        _capturingToggleHotkey = true;
        BeginHotkeyCapture();
    }

    private void BeginHotkeyCapture()
    {
        _capturingHotkey = true;
        if (_capturingToggleHotkey)
        {
            _toggleHotkeyButton.Content = Bridge.T("Cancelar captura");
            _toggleHotkeyStatus.Text = Bridge.T("Capturando atajo... presioná una tecla o un botón del mouse. Esc para cancelar.");
            _toggleHotkeyStatus.Visibility = Visibility.Visible;
        }
        else
        {
            _assignHotkey.Content = Bridge.T("Cancelar captura");
            _hotkeyStatus.Text = Bridge.T("Capturando atajo... presioná una tecla o un botón del mouse. Esc para cancelar.");
            _hotkeyStatus.Visibility = Visibility.Visible;
        }
        _capturePrevMouseState = CurrentMouseState();

        _captureTimer = DispatcherQueue.CreateTimer();
        _captureTimer.Interval = TimeSpan.FromMilliseconds(60);
        _captureTimer.Tick += HotkeyCaptureTick;
        _captureTimer.Start();
    }

    /// <summary>El atajo global cambió el estado de las macros: sincroniza el interruptor.</summary>
    private void OnHotkeysEnabledChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                bool on = _hotkeys.Enabled;
                if (_enabledToggle.IsOn != on) _enabledToggle.IsOn = on;
                else ApplyEnabledState();
            }
            catch { }
        });
    }

    private void HotkeyCaptureTick(object sender, object e)
    {
        if (KeyIsDown(0x1B)) { StopHotkeyCapture(); return; }

        int mouseNow = CurrentMouseState();
        int rising = mouseNow & ~_capturePrevMouseState;
        _capturePrevMouseState = mouseNow;
        if (rising != 0)
        {
            int vk = (rising & 1) != 0 ? 0x01 : (rising & 2) != 0 ? 0x02 : (rising & 4) != 0 ? 0x04
                : (rising & 8) != 0 ? 0x05 : 0x06;
            if (_capturingToggleHotkey) { _toggleHotkeyVk = vk; _toggleHotkeyMods = 0; }
            else { _editingHotkeyVk = vk; _editingHotkeyMods = 0; }
            FinishHotkeyCapture();
            return;
        }

        foreach (var vk in CaptureCandidates)
        {
            if (IsModifierKey(vk) || vk == 0x1B || vk == MacroService.DefaultRecordStopKey) continue;
            if (!KeyIsDown(vk)) continue;

            int mods = 0;
            if (KeyIsDown(0x11)) mods |= ModCtrl;
            if (KeyIsDown(0x10)) mods |= ModShift;
            if (KeyIsDown(0x12)) mods |= ModAlt;
            if (KeyIsDown(0x5B) || KeyIsDown(0x5C)) mods |= ModWin;

            if (_capturingToggleHotkey) { _toggleHotkeyVk = vk; _toggleHotkeyMods = mods; }
            else { _editingHotkeyVk = vk; _editingHotkeyMods = mods; }
            FinishHotkeyCapture();
            return;
        }
    }

    /// <summary>Termina una captura exitosa: guarda el atajo según el destino.</summary>
    private void FinishHotkeyCapture()
    {
        bool toggle = _capturingToggleHotkey;
        StopHotkeyCapture();
        if (toggle)
        {
            _hotkeys.SetToggleHotkey(_toggleHotkeyVk, _toggleHotkeyMods);
            UpdateToggleHotkeyDisplay();
        }
        else UpdateHotkeyDisplay();
    }

    private static int CurrentMouseState()
    {
        int s = 0;
        if (KeyIsDown(0x01)) s |= 1;
        if (KeyIsDown(0x02)) s |= 2;
        if (KeyIsDown(0x04)) s |= 4;
        if (KeyIsDown(0x05)) s |= 8;
        if (KeyIsDown(0x06)) s |= 16;
        return s;
    }

    private void StopHotkeyCapture()
    {
        _capturingHotkey = false;
        _capturingToggleHotkey = false;
        _captureTimer?.Stop();
        _captureTimer = null;
        if (_assignHotkey != null)
            _assignHotkey.Content = Bridge.T("Asignar a: {0}", _editingHotkeyVk == 0 ? Bridge.T("Sin atajo") : HotkeyName(_editingHotkeyVk, _editingHotkeyMods));
        if (_hotkeyStatus != null)
            _hotkeyStatus.Visibility = Visibility.Collapsed;
        if (_toggleHotkeyButton != null) UpdateToggleHotkeyDisplay();
        if (_toggleHotkeyStatus != null)
            _toggleHotkeyStatus.Visibility = Visibility.Collapsed;
    }

    private void UpdateToggleHotkeyDisplay()
    {
        _toggleHotkeyButton.Content = Bridge.T("Atajo: {0}", _toggleHotkeyVk == 0 ? Bridge.T("Sin atajo") : HotkeyName(_toggleHotkeyVk, _toggleHotkeyMods));
        _toggleHotkeyClear.Visibility = _toggleHotkeyVk == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateHotkeyDisplay()
    {
        _assignHotkey.Content = Bridge.T("Asignar a: {0}", _editingHotkeyVk == 0 ? Bridge.T("Sin atajo") : HotkeyName(_editingHotkeyVk, _editingHotkeyMods));
        _clearHotkey.Visibility = _editingHotkeyVk == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string HotkeyName(int vk, int mods)
    {
        var parts = new List<string>();
        if ((mods & ModAlt) != 0) parts.Add(Bridge.T("Alt"));
        if ((mods & ModCtrl) != 0) parts.Add(Bridge.T("Ctrl"));
        if ((mods & ModShift) != 0) parts.Add(Bridge.T("Shift"));
        if ((mods & ModWin) != 0) parts.Add(Bridge.T("Win"));
        parts.Add(IsMouseVk(vk) ? MouseButtonName(vk) : KeyName(vk));
        return string.Join(" + ", parts);
    }

    private static bool IsMouseVk(int vk) => vk is 0x01 or 0x02 or 0x04 or 0x05 or 0x06;

    private static string KeyName(int vk)
    {
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x60 && vk <= 0x69) return "Num" + (vk - 0x60);
        if (vk >= 0x70 && vk <= 0x7B) return "F" + (vk - 0x70 + 1);
        return vk switch
        {
            0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x1B => "Esc", 0x20 => "Space",
            0x25 => "←", 0x26 => "↑", 0x27 => "→", 0x28 => "↓", 0x2D => "Insert", 0x2E => "Supr",
            0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/", 0xC0 => "`",
            0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
            _ => Bridge.T("Tecla {0}", vk)
        };
    }

    private static bool IsModifierKey(int vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C;

    private static readonly int[] CaptureCandidates = BuildCaptureCandidates();

    private static int[] BuildCaptureCandidates()
    {
        var list = new List<int>();
        for (int i = 0x41; i <= 0x5A; i++) list.Add(i);
        for (int i = 0x30; i <= 0x39; i++) list.Add(i);
        for (int i = 0x70; i <= 0x7B; i++) list.Add(i);
        for (int i = 0x60; i <= 0x69; i++) list.Add(i);
        list.AddRange(new[]
        {
            0x08, 0x09, 0x0D, 0x20, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E,
            0xBA, 0xBB, 0xBC, 0xBD, 0xBE, 0xBF, 0xC0, 0xDB, 0xDC, 0xDD, 0xDE
        });
        return list.ToArray();
    }

    // ===== Feedback =====
    private void ShowStatus(TextBlock target, string kind, string message)
    {
        target.Text = kind switch
        {
            "Success" => "✓ " + message,
            "Error" => "✗ " + message,
            _ => message
        };
        target.Foreground = kind switch
        {
            "Success" => _success,
            "Error" => _error,
            _ => _secondary
        };
        target.Visibility = Visibility.Visible;
    }
}
