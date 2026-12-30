using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Capturas;

/// <summary>
/// Página de ajustes de Capturas: interruptor general (como Macros), atajos globales
/// configurables, cursor, monitores, formato/calidad y carpeta de guardado.
/// </summary>
internal sealed class CapturasPage : Page
{
    private readonly ISettingsService _settings;
    private readonly ILoggingService _log;
    private readonly ScreenCaptureHost _host;
    private readonly DispatcherQueue _dispatcher;

    private SolidColorBrush _secondary = null!;
    private SolidColorBrush _success = null!;
    private SolidColorBrush _warning = null!;
    private SolidColorBrush _error = null!;

    private bool _loading;
    private bool _loaded;
    private bool _capturing;
    private DispatcherQueueTimer? _saveTimer;

    private readonly ToggleHotkey _toggleHotkey;
    private ToggleSwitch _enabledToggle = null!;
    private Button _toggleHotkeyButton = null!;
    private Button _toggleHotkeyClear = null!;
    private TextBlock _toggleHotkeyStatus = null!;
    private ToggleSwitch _includeCursorToggle = null!;
    private ToggleSwitch _autoCopyToggle = null!;
    private ToggleSwitch _instantAutoSaveToggle = null!;
    private ToggleSwitch _showToastToggle = null!;
    private ComboBox _fullscreenCombo = null!;
    private ComboBox _formatCombo = null!;
    private Slider _qualitySlider = null!;
    private TextBlock _qualityValue = null!;
    private StackPanel _qualityPanel = null!;
    private TextBlock _folderText = null!;
    private Button _regionHotkeyButton = null!;
    private Button _fullHotkeyButton = null!;
    private Button _changeFolderButton = null!;
    private Button _openFolderButton = null!;
    private TextBlock _statusText = null!;
    private TextBlock _hotkeyFeedback = null!;
    private TextBlock _printScreenWarning = null!;
    private TextBlock _disabledHint = null!;
    private StackPanel _settingsRoot = null!;

    private int _regionVk;
    private int _regionMods;
    private int _fullVk;
    private int _fullMods;
    private string _saveFolderSetting = "";
    private HotkeyStatus _lastStatus = new();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public CapturasPage(IServiceProvider services)
    {
        _settings = (services.GetService(typeof(ISettingsService)) as ISettingsService)!;
        _log = (services.GetService(typeof(ILoggingService)) as ILoggingService)!;
        _toggleHotkey = CapturasToggle.GetOrCreate(services);
        _toggleHotkey.EnsureStarted();
        _host = ScreenCaptureHost.GetOrCreate(_settings, _log);
        _dispatcher = DispatcherQueue.GetForCurrentThread()!;
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;

        Bridge.Resolve();
        _secondary = Bridge.Solid("SecondaryTextBrush");
        _success = Bridge.Solid("SuccessBrush");
        _warning = Bridge.Solid("WarningBrush");
        _error = Bridge.Solid("ErrorBrush");

        BuildUi();

        _host.StatusChanged += OnHostStatusChanged;
        Bridge.OnLanguageChanged(OnLanguageChanged);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    // ===== Construcción de la UI =====

    private void BuildUi()
    {
        var accent = Bridge.Solid("AccentBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var cardBorder = Bridge.Brush("CardBorderBrush");

        Border Card(FrameworkElement child) => new()
        {
            Background = cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(20),
            HorizontalAlignment = HorizontalAlignment.Stretch, Child = child
        };
        Border Divider() => new() { Height = 1, Background = cardBorder, Opacity = 0.5 };
        TextBlock Hint(string text) => new()
        {
            Text = Bridge.T(text), FontSize = 12, Foreground = _secondary, TextWrapping = TextWrapping.Wrap
        };
        StackPanel SectionHeader(string glyph, string text)
        {
            var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(4, 12, 0, 0) };
            s.Children.Add(new FontIcon { Glyph = glyph, FontSize = 18, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
            s.Children.Add(new TextBlock
            {
                Text = Bridge.T(text), FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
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
            s.Children.Add(new TextBlock
            {
                Text = Bridge.T(title), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            s.Children.Add(Hint(desc));
            return s;
        }
        ToggleSwitch Toggle() => new() { MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        Button SmallButton(string text) => new()
        {
            Content = Bridge.T(text), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7),
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center
        };

        // ===== Encabezado =====
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(new FontIcon
        {
            Glyph = "\uE722", FontSize = 20, Foreground = accent, VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = Bridge.T("Capturas de pantalla"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 22, VerticalAlignment = VerticalAlignment.Center
        });
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 4) };
        header.Children.Add(titleRow);

        // ===== Barra de activación (interruptor general + atajo, igual a Macros) =====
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

        _statusText = new TextBlock { Text = "", FontSize = 13, Foreground = _secondary, TextWrapping = TextWrapping.Wrap };
        _printScreenWarning = new TextBlock
        {
            Text = Bridge.T("Windows está configurado para abrir Recortes con Impr Pant. Desactivá esa opción en Configuración o cambiá el atajo."),
            FontSize = 12, Foreground = _warning, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
        };
        _disabledHint = Hint("Las capturas están desactivadas. Activá el interruptor para usarlas.");
        _disabledHint.Visibility = Visibility.Collapsed;

        // La card del interruptor solo lleva el switch, el atajo y el aviso de
        // desactivado, igual que Macros. El estado de los atajos y el aviso de
        // Impr Pant van dentro de la card de Atajos.
        var barStack = new StackPanel { Spacing = 6 };
        barStack.Children.Add(actRow);
        barStack.Children.Add(_toggleHotkeyStatus);
        barStack.Children.Add(_disabledHint);
        var topCard = new Border
        {
            Background = cardBg, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Child = barStack
        };

        // ===== Atajos =====
        _regionHotkeyButton = new Button
        {
            MinWidth = 170, Padding = new Thickness(14, 8, 14, 8), VerticalAlignment = VerticalAlignment.Center
        };
        _fullHotkeyButton = new Button
        {
            MinWidth = 170, Padding = new Thickness(14, 8, 14, 8), VerticalAlignment = VerticalAlignment.Center
        };
        _hotkeyFeedback = new TextBlock { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

        var hotkeyStack = new StackPanel { Spacing = 14 };
        hotkeyStack.Children.Add(_statusText);
        hotkeyStack.Children.Add(_printScreenWarning);
        hotkeyStack.Children.Add(SettingRow(
            SettingText("Captura por región", "Elegí una parte de la pantalla y anotala antes de copiar o guardar."), _regionHotkeyButton));
        hotkeyStack.Children.Add(Divider());
        hotkeyStack.Children.Add(SettingRow(
            SettingText("Pantalla completa instantánea", "Captura toda la pantalla sin abrir el editor."), _fullHotkeyButton));
        hotkeyStack.Children.Add(Divider());
        hotkeyStack.Children.Add(Hint("Hacé clic en un atajo y presioná la nueva combinación. Esc cancela."));
        hotkeyStack.Children.Add(Hint("Si Windows abre Recortes con Impr Pant, desactivá «Usar Impr Pant para abrir Recortes» en Configuración o elegí otra tecla."));
        hotkeyStack.Children.Add(_hotkeyFeedback);
        var shortcutsCard = Card(hotkeyStack);

        // ===== Captura =====
        _includeCursorToggle = Toggle();
        _fullscreenCombo = new ComboBox { MinWidth = 230, VerticalAlignment = VerticalAlignment.Center };
        _fullscreenCombo.Items.Add(new ComboBoxItem { Content = Bridge.T("Todos los monitores"), Tag = "all" });
        _fullscreenCombo.Items.Add(new ComboBoxItem { Content = Bridge.T("Solo el monitor del cursor"), Tag = "monitor" });
        _autoCopyToggle = Toggle();
        _instantAutoSaveToggle = Toggle();
        _showToastToggle = Toggle();

        var captureStack = new StackPanel { Spacing = 14 };
        captureStack.Children.Add(SettingRow(
            SettingText("Incluir cursor en la captura", "Dibuja el puntero del mouse en la posición donde estaba al capturar."), _includeCursorToggle));
        captureStack.Children.Add(Divider());
        captureStack.Children.Add(SettingRow(
            SettingText("Monitores que captura", "Qué monitores incluye la pantalla completa instantánea."), _fullscreenCombo));
        captureStack.Children.Add(Divider());
        captureStack.Children.Add(SettingRow(
            SettingText("Copiar al portapapeles automáticamente", "Copia la imagen al portapapeles al capturar (en región, al soltar el mouse)."), _autoCopyToggle));
        captureStack.Children.Add(Divider());
        captureStack.Children.Add(SettingRow(
            SettingText("Guardar automáticamente pantalla completa", "Guarda la captura instantánea en la carpeta elegida, sin abrir el editor."), _instantAutoSaveToggle));
        captureStack.Children.Add(Divider());
        captureStack.Children.Add(SettingRow(
            SettingText("Mostrar aviso al capturar", "Muestra una notificación chica con la miniatura y el resultado."), _showToastToggle));
        var captureCard = Card(captureStack);

        // ===== Archivo =====
        _formatCombo = new ComboBox { MinWidth = 190, VerticalAlignment = VerticalAlignment.Center };
        _formatCombo.Items.Add(new ComboBoxItem { Content = Bridge.T("PNG (sin pérdida)"), Tag = "png" });
        _formatCombo.Items.Add(new ComboBoxItem { Content = Bridge.T("JPEG"), Tag = "jpg" });
        _formatCombo.Items.Add(new ComboBoxItem { Content = Bridge.T("BMP"), Tag = "bmp" });

        _qualitySlider = new Slider { Minimum = 1, Maximum = 100, StepFrequency = 1, Width = 200, VerticalAlignment = VerticalAlignment.Center };
        _qualityValue = new TextBlock { FontSize = 13, MinWidth = 36, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var qualityGrid = new Grid { ColumnSpacing = 10 };
        qualityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        qualityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        qualityGrid.Children.Add(_qualitySlider);
        Grid.SetColumn(_qualityValue, 1);
        qualityGrid.Children.Add(_qualityValue);
        _qualityPanel = new StackPanel { Spacing = 10 };
        _qualityPanel.Children.Add(SettingRow(
            SettingText("Calidad JPEG", "Más alta = mejor calidad y archivo más grande. Solo se aplica a JPEG."), qualityGrid));

        _changeFolderButton = SmallButton("Cambiar carpeta");
        _openFolderButton = SmallButton("Abrir carpeta");
        var folderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        folderButtons.Children.Add(_changeFolderButton);
        folderButtons.Children.Add(_openFolderButton);
        _folderText = new TextBlock { Text = "", FontSize = 12, Foreground = _secondary, TextWrapping = TextWrapping.Wrap };

        var fileStack = new StackPanel { Spacing = 14 };
        fileStack.Children.Add(SettingRow(
            SettingText("Formato", "Formato de imagen al guardar en la carpeta de capturas."), _formatCombo));
        fileStack.Children.Add(Divider());
        fileStack.Children.Add(_qualityPanel);
        fileStack.Children.Add(Divider());
        fileStack.Children.Add(SettingRow(
            SettingText("Carpeta de guardado", "Ahí se guardan las capturas automáticas y las que guardás desde el editor."), folderButtons));
        fileStack.Children.Add(_folderText);
        fileStack.Children.Add(Hint("Los archivos se llaman Captura_AAAA-MM-DD_HH-MM-SS."));
        var fileCard = Card(fileStack);

        _settingsRoot = new StackPanel { Spacing = 16 };
        _settingsRoot.Children.Add(SectionHeader("\uE765", "Atajos"));
        _settingsRoot.Children.Add(shortcutsCard);
        _settingsRoot.Children.Add(SectionHeader("\uE722", "Captura"));
        _settingsRoot.Children.Add(captureCard);
        _settingsRoot.Children.Add(SectionHeader("\uE74E", "Archivo"));
        _settingsRoot.Children.Add(fileCard);

        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        root.Children.Add(header);
        root.Children.Add(topCard);
        root.Children.Add(_settingsRoot);
        Content = new Grid
        {
            Background = Bridge.Brush("AppBackgroundBrush"),
            Children = { new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = root } }
        };

        // ===== Eventos =====
        _enabledToggle.Toggled += (_, _) =>
        {
            if (_loading) return;
            _settings.Set("capturas.enabled", _enabledToggle.IsOn);
            SaveNow();
            ApplyEnabledState();
            _lastStatus = _host.ReloadAndGetStatus();
            UpdateStatus();
        };
        _includeCursorToggle.Toggled += (_, _) =>
        {
            if (_loading) return;
            _settings.Set("capturas.includeCursor", _includeCursorToggle.IsOn);
            SaveNow();
        };
        _autoCopyToggle.Toggled += (_, _) =>
        {
            if (_loading) return;
            _settings.Set("capturas.autoCopy", _autoCopyToggle.IsOn);
            SaveNow();
        };
        _instantAutoSaveToggle.Toggled += (_, _) =>
        {
            if (_loading) return;
            _settings.Set("capturas.instantAutoSave", _instantAutoSaveToggle.IsOn);
            SaveNow();
        };
        _showToastToggle.Toggled += (_, _) =>
        {
            if (_loading) return;
            _settings.Set("capturas.showToast", _showToastToggle.IsOn);
            SaveNow();
        };
        _fullscreenCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            if (_fullscreenCombo.SelectedItem is ComboBoxItem { Tag: string tag })
            {
                _settings.Set("capturas.fullscreenMode", CapturasConfig.NormalizeMode(tag));
                SaveNow();
            }
        };
        _formatCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            if (_formatCombo.SelectedItem is ComboBoxItem { Tag: string tag })
            {
                _settings.Set("capturas.format", CapturasConfig.NormalizeFormat(tag));
                SaveNow();
                UpdateQualityVisibility();
            }
        };
        _qualitySlider.ValueChanged += (_, e) =>
        {
            if (_loading) return;
            int q = Math.Clamp((int)Math.Round(e.NewValue), 1, 100);
            _qualityValue.Text = q.ToString();
            _settings.Set("capturas.jpegQuality", q);
            ScheduleSave();
        };
        _toggleHotkeyButton.Click += (_, _) => _ = CaptureToggleHotkeyAsync();
        _toggleHotkeyClear.Click += (_, _) => { _toggleHotkey.ClearHotkey(); UpdateToggleHotkeyDisplay(); };
        _regionHotkeyButton.Click += (_, _) => _ = CaptureHotkeyAsync(true);
        _fullHotkeyButton.Click += (_, _) => _ = CaptureHotkeyAsync(false);
        _changeFolderButton.Click += (_, _) => ChangeFolder();
        _openFolderButton.Click += (_, _) => OpenFolder();
    }

    // ===== Ciclo de vida =====

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        _toggleHotkey.StateChanged -= OnToggleHotkeyStateChanged;
        _toggleHotkey.StateChanged += OnToggleHotkeyStateChanged;
        LoadSettings();
        UpdateToggleHotkeyDisplay();
        _host.EnsureStarted();
        _lastStatus = _host.ReloadAndGetStatus();
        ApplyEnabledState();
        UpdateStatus();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        _capturing = false;
        _toggleHotkey.StateChanged -= OnToggleHotkeyStateChanged;
        if (_saveTimer != null)
        {
            _saveTimer.Stop();
            SaveNow();
        }
    }

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            var cfg = CapturasConfig.Load(_settings);
            _regionVk = cfg.RegionVk;
            _regionMods = cfg.RegionMods;
            _fullVk = cfg.FullVk;
            _fullMods = cfg.FullMods;
            _saveFolderSetting = cfg.SaveFolder;

            _enabledToggle.IsOn = cfg.Enabled;
            _includeCursorToggle.IsOn = cfg.IncludeCursor;
            _autoCopyToggle.IsOn = cfg.AutoCopy;
            _instantAutoSaveToggle.IsOn = cfg.InstantAutoSave;
            _showToastToggle.IsOn = cfg.ShowToast;

            SelectComboByTag(_fullscreenCombo, cfg.FullscreenMode);
            SelectComboByTag(_formatCombo, cfg.Format);
            _qualitySlider.Value = cfg.JpegQuality;
            _qualityValue.Text = cfg.JpegQuality.ToString();
            _hotkeyFeedback.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _loading = false;
        }
        UpdateQualityVisibility();
        UpdateHotkeyButtons();
        UpdateFolderText();
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private string SelectedFormat
    {
        get
        {
            if (_formatCombo.SelectedItem is ComboBoxItem { Tag: string tag })
                return CapturasConfig.NormalizeFormat(tag);
            return "png";
        }
    }

    private void UpdateQualityVisibility()
    {
        _qualityPanel.Visibility = SelectedFormat == "jpg" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHotkeyButtons()
    {
        _regionHotkeyButton.Content = CapturasHotkeys.Label(_regionVk, _regionMods);
        _fullHotkeyButton.Content = CapturasHotkeys.Label(_fullVk, _fullMods);
    }

    private void UpdateFolderText()
    {
        _folderText.Text = string.IsNullOrWhiteSpace(_saveFolderSetting)
            ? CapturasConfig.DefaultSaveFolder
            : _saveFolderSetting;
    }

    private void ApplyEnabledState()
    {
        bool on = _enabledToggle.IsOn;
        _settingsRoot.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _disabledHint.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SaveNow()
    {
        try { _settings.Save(); }
        catch (Exception ex) { _log.LogWarning($"Capturas: no se pudo guardar la configuración: {ex.Message}"); }
    }

    private void ScheduleSave()
    {
        if (_saveTimer == null)
        {
            _saveTimer = DispatcherQueue.CreateTimer();
            _saveTimer.Interval = TimeSpan.FromMilliseconds(300);
            _saveTimer.IsRepeating = false;
            _saveTimer.Tick += (_, _) => SaveNow();
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    // ===== Estado y errores de atajos =====

    private void OnHostStatusChanged(HotkeyStatus status)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (!_loaded) return;
            _lastStatus = status;
            UpdateStatus();
        });
    }

    private void OnLanguageChanged()
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (!_loaded) return;
            UpdateDynamicTexts();
        });
    }

    private void UpdateDynamicTexts()
    {
        _loading = true;
        try
        {
            _enabledToggle.OnContent = Bridge.T("Activado");
            _enabledToggle.OffContent = Bridge.T("Desactivado");
            _changeFolderButton.Content = Bridge.T("Cambiar carpeta");
            _openFolderButton.Content = Bridge.T("Abrir carpeta");
            _disabledHint.Text = Bridge.T("Las capturas están desactivadas. Activá el interruptor para usarlas.");
            _printScreenWarning.Text = Bridge.T("Windows está configurado para abrir Recortes con Impr Pant. Desactivá esa opción en Configuración o cambiá el atajo.");
            foreach (var item in _fullscreenCombo.Items.OfType<ComboBoxItem>())
                item.Content = Bridge.T(item.Tag as string == "monitor" ? "Solo el monitor del cursor" : "Todos los monitores");
            foreach (var item in _formatCombo.Items.OfType<ComboBoxItem>())
            {
                string tag = item.Tag as string ?? "png";
                item.Content = Bridge.T(tag == "jpg" ? "JPEG" : tag == "bmp" ? "BMP" : "PNG (sin pérdida)");
            }
        }
        finally
        {
            _loading = false;
        }
        _hotkeyFeedback.Visibility = Visibility.Collapsed;
        UpdateHotkeyButtons();
        UpdateToggleHotkeyDisplay();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        bool enabled = _enabledToggle.IsOn;
        if (!enabled)
        {
            _statusText.Text = Bridge.T("Capturas desactivadas.");
            _statusText.Foreground = _secondary;
            _printScreenWarning.Visibility = Visibility.Collapsed;
            return;
        }

        var st = _lastStatus;
        bool statusMatches = st.Enabled
            && st.RegionVk == _regionVk && st.RegionMods == _regionMods
            && st.FullVk == _fullVk && st.FullMods == _fullMods;
        if (!statusMatches)
        {
            _statusText.Text = Bridge.T("Aplicando atajos…");
            _statusText.Foreground = _secondary;
        }
        else
        {
            bool regionHas = _regionVk > 0;
            bool fullHas = _fullVk > 0;
            bool regionBad = regionHas && !st.RegionOk;
            bool fullBad = fullHas && !st.FullOk;
            if (regionBad || fullBad)
            {
                string bad = regionBad && fullBad
                    ? Bridge.T("ninguno de los dos atajos")
                    : CapturasHotkeys.Label(regionBad ? _regionVk : _fullVk, regionBad ? _regionMods : _fullMods);
                _statusText.Text = Bridge.T("No se pudo registrar {0}: otra app o Windows ya lo usa. Cambiá el atajo o cerrá la app que lo usa.", bad);
                _statusText.Foreground = _warning;
            }
            else
            {
                _statusText.Text = Bridge.T("Atajos activos: {0} y {1}.",
                    CapturasHotkeys.Label(_regionVk, _regionMods), CapturasHotkeys.Label(_fullVk, _fullMods));
                _statusText.Foreground = _success;
            }
        }

        bool printWarning = enabled
            && _regionVk == CapturasConfig.VkPrintScreen && _regionMods == 0
            && IsWindowsPrintScreenInterceptEnabled();
        _printScreenWarning.Visibility = printWarning ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool IsWindowsPrintScreenInterceptEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
            object? value = key?.GetValue("PrintScreenKeyForSnippingEnabled");
            if (value == null) return false;
            return Convert.ToInt32(value) != 0;
        }
        catch { return false; }
    }

    private void ShowHotkeyFeedback(string text, bool error)
    {
        _hotkeyFeedback.Text = (error ? "✗ " : "✓ ") + Bridge.T(text);
        _hotkeyFeedback.Foreground = error ? _error : _success;
        _hotkeyFeedback.Visibility = Visibility.Visible;
    }

    // ===== Atajo de activar/desactivar =====

    private void OnToggleHotkeyStateChanged(bool enabled)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (!_loaded) return;
            if (_enabledToggle.IsOn != enabled)
            {
                _loading = true;
                try { _enabledToggle.IsOn = enabled; }
                finally { _loading = false; }
            }
            ApplyEnabledState();
            _lastStatus = _host.Status;
            UpdateStatus();
        });
    }

    private void UpdateToggleHotkeyDisplay()
    {
        _toggleHotkeyButton.Content = Bridge.T("Atajo: {0}",
            _toggleHotkey.Vk == 0 ? Bridge.T("Sin atajo") : CapturasHotkeys.Label(_toggleHotkey.Vk, _toggleHotkey.Mods));
        _toggleHotkeyClear.Visibility = _toggleHotkey.Vk == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task CaptureToggleHotkeyAsync()
    {
        if (_capturing || XamlRoot == null) return;
        _capturing = true;
        _hotkeyFeedback.Visibility = Visibility.Collapsed;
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
            var tcs = new TaskCompletionSource<(int Vk, int Mods)>();
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(35);
            var prevDown = new Dictionary<int, bool>();
            int latchedMods = 0;
            long lastModMs = 0;
            foreach (int vk in CapturasHotkeys.CaptureCandidates)
            {
                ushort st = (ushort)GetAsyncKeyState(vk);
                prevDown[vk] = (st & 0x8000) != 0;
            }
            GetAsyncKeyState(0x1B);
            timer.Tick += (_, _) =>
            {
                if (Pressed(0x1B, prevDown))
                {
                    timer.Stop();
                    tcs.TrySetResult((0, 0));
                    dialog.Hide();
                    return;
                }
                long now = Environment.TickCount64;
                int tickMods = 0;
                if (Pressed(0x11, prevDown) || IsDown(0x11)) tickMods |= CapturasConfig.ModCtrl;
                if (Pressed(0x10, prevDown) || IsDown(0x10)) tickMods |= CapturasConfig.ModShift;
                if (Pressed(0x12, prevDown) || IsDown(0x12)) tickMods |= CapturasConfig.ModAlt;
                if (Pressed(0x5B, prevDown) || Pressed(0x5C, prevDown) || IsDown(0x5B) || IsDown(0x5C))
                    tickMods |= CapturasConfig.ModWin;
                if (tickMods != 0)
                {
                    latchedMods |= tickMods;
                    lastModMs = now;
                }
                else if (latchedMods != 0 && now - lastModMs > 700)
                {
                    latchedMods = 0;
                }
                foreach (int vk in CapturasHotkeys.CaptureCandidates)
                {
                    if (!Pressed(vk, prevDown)) continue;
                    int mods = latchedMods;
                    if (IsDown(0x11)) mods |= CapturasConfig.ModCtrl;
                    if (IsDown(0x10)) mods |= CapturasConfig.ModShift;
                    if (IsDown(0x12)) mods |= CapturasConfig.ModAlt;
                    if (IsDown(0x5B) || IsDown(0x5C)) mods |= CapturasConfig.ModWin;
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
            if (chosen.Vk <= 0) return;
            if (!CapturasHotkeys.AllowsWithoutModifier(chosen.Vk) && chosen.Mods == 0)
            {
                ShowHotkeyFeedback("Usá al menos una tecla modificadora (Ctrl, Alt, Shift o Win).", true);
                return;
            }
            if ((chosen.Vk == _regionVk && chosen.Mods == _regionMods) || (chosen.Vk == _fullVk && chosen.Mods == _fullMods))
            {
                ShowHotkeyFeedback("Ese atajo ya está asignado a la otra captura.", true);
                return;
            }
            _toggleHotkey.SetHotkey(chosen.Vk, chosen.Mods);
            UpdateToggleHotkeyDisplay();
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Capturas: no se pudo capturar el atajo de activación: {ex.Message}");
        }
        finally
        {
            _capturing = false;
            _toggleHotkeyStatus.Visibility = Visibility.Collapsed;
            UpdateToggleHotkeyDisplay();
        }
    }

    // ===== Captura de atajos =====

    private static bool Pressed(int vk, Dictionary<int, bool> prevDown)
    {
        ushort state = (ushort)GetAsyncKeyState(vk);
        bool down = (state & 0x8000) != 0;
        bool was = prevDown.TryGetValue(vk, out bool p) && p;
        prevDown[vk] = down;
        bool low = (state & 0x0001) != 0;
        return low || (down && !was);
    }

    private async Task CaptureHotkeyAsync(bool forRegion)
    {
        if (_capturing || XamlRoot == null) return;
        _capturing = true;
        _hotkeyFeedback.Visibility = Visibility.Collapsed;
        try
        {
            var status = new TextBlock
            {
                Text = Bridge.T("Presioná la nueva combinación... Esc para cancelar."),
                TextWrapping = TextWrapping.Wrap, FontSize = 12
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Bridge.T("Atajo de teclado"),
                Content = status,
                CloseButtonText = Bridge.T("Cancelar")
            };
            var tcs = new TaskCompletionSource<(int Vk, int Mods)>();
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(35);
            var prevDown = new Dictionary<int, bool>();
            int latchedMods = 0;
            long lastModMs = 0;
            foreach (int vk in CapturasHotkeys.CaptureCandidates)
            {
                ushort st = (ushort)GetAsyncKeyState(vk);
                prevDown[vk] = (st & 0x8000) != 0;
            }
            GetAsyncKeyState(0x1B);

            timer.Tick += (_, _) =>
            {
                if (Pressed(0x1B, prevDown))
                {
                    timer.Stop();
                    tcs.TrySetResult((0, 0));
                    dialog.Hide();
                    return;
                }
                // Los modificadores se sueltan antes de que corra el siguiente tick si la
                // combinación es rápida. Se acumulan por low-bit/estado para no perderlos.
                long now = Environment.TickCount64;
                int tickMods = 0;
                if (Pressed(0x11, prevDown) || IsDown(0x11)) tickMods |= CapturasConfig.ModCtrl;
                if (Pressed(0x10, prevDown) || IsDown(0x10)) tickMods |= CapturasConfig.ModShift;
                if (Pressed(0x12, prevDown) || IsDown(0x12)) tickMods |= CapturasConfig.ModAlt;
                if (Pressed(0x5B, prevDown) || Pressed(0x5C, prevDown) || IsDown(0x5B) || IsDown(0x5C))
                    tickMods |= CapturasConfig.ModWin;
                if (tickMods != 0)
                {
                    latchedMods |= tickMods;
                    lastModMs = now;
                }
                else if (latchedMods != 0 && now - lastModMs > 700)
                {
                    latchedMods = 0;
                }
                foreach (int vk in CapturasHotkeys.CaptureCandidates)
                {
                    if (!Pressed(vk, prevDown)) continue;
                    int mods = latchedMods;
                    if (IsDown(0x11)) mods |= CapturasConfig.ModCtrl;
                    if (IsDown(0x10)) mods |= CapturasConfig.ModShift;
                    if (IsDown(0x12)) mods |= CapturasConfig.ModAlt;
                    if (IsDown(0x5B) || IsDown(0x5C)) mods |= CapturasConfig.ModWin;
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
            if (chosen.Vk <= 0) return;

            if (!CapturasHotkeys.AllowsWithoutModifier(chosen.Vk) && chosen.Mods == 0)
            {
                ShowHotkeyFeedback("Usá al menos una tecla modificadora (Ctrl, Alt, Shift o Win).", true);
                return;
            }

            int otherVk = forRegion ? _fullVk : _regionVk;
            int otherMods = forRegion ? _fullMods : _regionMods;
            if (otherVk == chosen.Vk && otherMods == chosen.Mods)
            {
                ShowHotkeyFeedback("Ese atajo ya está asignado a la otra captura.", true);
                return;
            }

            if (forRegion)
            {
                _regionVk = chosen.Vk;
                _regionMods = chosen.Mods;
                _settings.Set("capturas.regionVk", _regionVk);
                _settings.Set("capturas.regionMods", _regionMods);
            }
            else
            {
                _fullVk = chosen.Vk;
                _fullMods = chosen.Mods;
                _settings.Set("capturas.fullVk", _fullVk);
                _settings.Set("capturas.fullMods", _fullMods);
            }
            SaveNow();
            UpdateHotkeyButtons();
            _hotkeyFeedback.Visibility = Visibility.Collapsed;
            _lastStatus = _host.ReloadAndGetStatus();
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Capturas: no se pudo capturar el atajo: {ex.Message}");
        }
        finally
        {
            _capturing = false;
        }
    }

    // ===== Carpeta =====

    private void ChangeFolder()
    {
        string current = string.IsNullOrWhiteSpace(_saveFolderSetting)
            ? CapturasConfig.DefaultSaveFolder
            : _saveFolderSetting;
        string? picked = BrowseForFolder(Bridge.T("Elegir carpeta de capturas"), current);
        if (string.IsNullOrWhiteSpace(picked)) return;
        _saveFolderSetting = picked;
        _settings.Set("capturas.saveFolder", picked);
        SaveNow();
        UpdateFolderText();
    }

    private void OpenFolder()
    {
        try
        {
            string folder = string.IsNullOrWhiteSpace(_saveFolderSetting)
                ? CapturasConfig.DefaultSaveFolder
                : _saveFolderSetting;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Capturas: no se pudo abrir la carpeta de capturas: {ex.Message}");
        }
    }

    private string? BrowseForFolder(string description, string? initialPath)
    {
        try
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = description,
                SelectedPath = !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
                    ? initialPath
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ShowNewFolderButton = true
            };
            if (Bridge.MainWindowInstance != null)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(Bridge.MainWindowInstance);
                var owner = System.Windows.Forms.NativeWindow.FromHandle(hwnd);
                if (dlg.ShowDialog(owner) == System.Windows.Forms.DialogResult.OK)
                    return dlg.SelectedPath;
            }
            else if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                return dlg.SelectedPath;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Capturas: no se pudo abrir el selector de carpeta: {ex.Message}");
        }
        return null;
    }
}
