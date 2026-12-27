using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Memoria;

/// <summary>Página del componente, armada 100% en código (sin XAML compilado).</summary>
internal sealed class MemoriaPage : Page
{
    private readonly IMemoryService _memoryService;
    private readonly ISettingsService _settingsService;
    private readonly ILoggingService _loggingService;

    private readonly SolidColorBrush _accent;
    private readonly SolidColorBrush _accentFg;
    private readonly SolidColorBrush _secondary;
    private readonly SolidColorBrush _success;
    private readonly SolidColorBrush _muted;
    private readonly Brush _cardBg;
    private readonly Brush _cardBorder;

    private readonly TextBlock _totalMemoryText = new() { Text = "--", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _standbySizeText = new() { Text = "--", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _pageFileText = new() { Text = "--", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _freeMemoryText = new() { Text = "--", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _availableMemoryText = new() { Text = "--", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _lastCleanupText = new() { Text = Bridge.T("Nunca"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };

    private readonly Button _cleanButton;
    private readonly ProgressBar _cleanupProgress;
    private readonly TextBlock _cleanResultText = new() { Text = "", FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };

    private readonly ComboBox _presetCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _pollCombo = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _minStandbyBox = new() { Text = "1024" };
    private readonly TextBox _maxFreeBox = new() { Text = "4096" };
    private readonly Button _autoButton;
    private readonly TextBlock _autoStatusText = new() { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _logPanel = new() { Spacing = 4 };

    private ComboBoxItem _presetLightItem = null!;
    private ComboBoxItem _presetNormalItem = null!;
    private ComboBoxItem _presetAggressiveItem = null!;
    private ComboBoxItem _presetCustomItem = null!;

    private DispatcherQueueTimer? _statsTimer;
    private bool _dataLoaded;
    private bool _loadingData;
    private bool _autoCleanupActive;
    private bool _suppressPresetApply;
    private bool _cleaning;
    private int _statsRefreshVersion;
    private DateTime? _lastCleanupTime;

    private const double MinThresholdMB = 300;

    private enum AutoCleanupPreset { Liviano, Normal, Agresivo }

    public MemoriaPage(IServiceProvider services)
    {
        _memoryService = (services.GetService(typeof(IMemoryService)) as IMemoryService)!;
        _settingsService = (services.GetService(typeof(ISettingsService)) as ISettingsService)!;
        _loggingService = (services.GetService(typeof(ILoggingService)) as ILoggingService)!;

        Bridge.Resolve();
        _accent = Bridge.Solid("AccentBrush");
        _accentFg = Bridge.Solid("AccentForegroundBrush");
        _secondary = Bridge.Solid("SecondaryTextBrush");
        _success = Bridge.Solid("SuccessBrush");
        _muted = Bridge.Solid("SecondaryTextBrush");
        _cardBg = Bridge.Brush("CardBackgroundBrush");
        _cardBorder = Bridge.Brush("CardBorderBrush");

        _cleanButton = new Button
        {
            Content = Bridge.T("Liberar memoria ahora"), HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 180,
            Background = _accent, Foreground = _accentFg, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 8, 16, 8)
        };
        _cleanupProgress = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0, Width = 180, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        _cleanResultText.Foreground = _secondary;

        _autoButton = new Button { Content = Bridge.T("Iniciar"), MinWidth = 120, Padding = new Thickness(16, 8, 16, 8), CornerRadius = new CornerRadius(6) };
        _autoStatusText.Foreground = _secondary;

        // ===== Encabezado =====
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 4) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(new FontIcon { Glyph = "\uEEA0", FontSize = 20, Foreground = _accent, VerticalAlignment = VerticalAlignment.Center });
        titleRow.Children.Add(new TextBlock { Text = Bridge.T("Memoria"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 22, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(titleRow);
        header.Children.Add(new TextBlock
        {
            Text = Bridge.T("Limpieza inteligente y automática de la caché en la memoria RAM."),
            FontSize = 13, Foreground = _secondary, TextWrapping = TextWrapping.Wrap
        });

        // ===== Card 1: limpiador de lista standby =====
        var cleaner = new StackPanel { Spacing = 12 };
        cleaner.Children.Add(new TextBlock { Text = Bridge.T("Limpiador de lista standby"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        Grid StatRow(params (string Label, TextBlock Value)[] cells)
        {
            var g = new Grid { ColumnSpacing = 12 };
            for (int i = 0; i < cells.Length; i++)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var stack = new StackPanel { Spacing = 2 };
                stack.Children.Add(new TextBlock { Text = Bridge.T(cells[i].Label), FontSize = 12, Foreground = _secondary });
                stack.Children.Add(cells[i].Value);
                var card = new Border
                {
                    Background = _cardBg, BorderBrush = _cardBorder, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Child = stack
                };
                Grid.SetColumn(card, i);
                g.Children.Add(card);
            }
            return g;
        }

        cleaner.Children.Add(StatRow(
            ("RAM Total", _totalMemoryText),
            ("Lista en espera (caché)", _standbySizeText),
            ("Archivo de paginación", _pageFileText)));
        cleaner.Children.Add(StatRow(
            ("RAM Libre", _freeMemoryText),
            ("RAM Disponible", _availableMemoryText),
            ("Última limpieza", _lastCleanupText)));

        var cleanRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, VerticalAlignment = VerticalAlignment.Center };
        cleanRow.Children.Add(_cleanButton);
        cleanRow.Children.Add(_cleanupProgress);
        cleaner.Children.Add(cleanRow);
        cleaner.Children.Add(_cleanResultText);
        var card1 = new Border { Background = _cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = cleaner };

        // ===== Card 2: limpieza automática =====
        var auto = new StackPanel { Spacing = 12 };
        auto.Children.Add(new TextBlock { Text = Bridge.T("Limpieza automática"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        Grid Pair(FrameworkElement left, FrameworkElement right)
        {
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(right, 1);
            g.Children.Add(left);
            g.Children.Add(right);
            return g;
        }
        StackPanel Field(string label, FrameworkElement input)
        {
            var s = new StackPanel { Spacing = 6 };
            s.Children.Add(new TextBlock { Text = Bridge.T(label), FontSize = 12, Foreground = _secondary });
            s.Children.Add(input);
            return s;
        }

        auto.Children.Add(Pair(
            Field("Preajuste", _presetCombo),
            Field("Frecuencia de comprobación", _pollCombo)));
        auto.Children.Add(Pair(
            Field("Activar cuando la caché alcance", _minStandbyBox),
            Field("Y la RAM libre baje de", _maxFreeBox)));

        var autoRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        autoRow.Children.Add(_autoButton);
        autoRow.Children.Add(_autoStatusText);
        auto.Children.Add(autoRow);
        auto.Children.Add(_logPanel);
        var card2 = new Border { Background = _cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = auto };

        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        root.Children.Add(header);
        root.Children.Add(card1);
        root.Children.Add(card2);
        Content = new ScrollViewer { Background = Bridge.Brush("AppBackgroundBrush"), Content = root };

        // ===== Eventos =====
        foreach (var box in new[] { _minStandbyBox, _maxFreeBox })
        {
            box.BeforeTextChanging += (s, e) => { e.Cancel = e.NewText.Any(c => c != '.' && !char.IsDigit(c)); };
            box.TextChanged += (s, e) => RefreshPresetComboFromValues();
        }
        _presetCombo.SelectionChanged += PresetCombo_SelectionChanged;
        _cleanButton.Click += CleanStandbyButton_Click;
        _autoButton.Click += AutoCleanupButton_Click;

        Loaded += async (s, e) =>
        {
            if (_dataLoaded)
            {
                // La página vive en la caché del host: al volver se reanuda el refresco
                // (Unloaded lo detuvo) y se actualizan los datos en el acto.
                _statsTimer?.Start();
                await RefreshMemoryStatsAsync();
                return;
            }
            if (_loadingData) return;
            _loadingData = true;
            try
            {
                await LoadDataAsync();
                _dataLoaded = true;
            }
            catch (Exception ex)
            {
                _loggingService?.LogError($"Memoria: error cargando datos: {ex}", ex);
            }
            finally
            {
                _loadingData = false;
            }
        };
        Unloaded += (s, e) => _statsTimer?.Stop();
    }

    private async Task LoadDataAsync()
    {
        InitializePollIntervalCombo();
        InitializePresetCombo();
        await RefreshMemoryStatsAsync();
        LoadSavedSettings();
        _memoryService.StandbyCleanupCompleted += OnStandbyCleanupCompleted;

        _statsTimer = DispatcherQueue.CreateTimer();
        _statsTimer.Interval = TimeSpan.FromSeconds(2);
        _statsTimer.Tick += async (s, e) =>
        {
            // Mientras se libera memoria se conserva la última lectura estable:
            // el recorte de procesos infla la lista en espera antes de la purga.
            if (!_cleaning) await RefreshMemoryStatsAsync();
        };
        _statsTimer.Start();
    }

    private void InitializePollIntervalCombo()
    {
        _pollCombo.Items.Clear();
        _pollCombo.Items.Add("100 ms");
        _pollCombo.Items.Add("250 ms");
        _pollCombo.Items.Add("500 ms");
        _pollCombo.Items.Add("1000 ms");
        _pollCombo.Items.Add("2000 ms");
        _pollCombo.Items.Add("5000 ms");
        _pollCombo.SelectedIndex = 3;
    }

    private void InitializePresetCombo()
    {
        _presetCombo.Items.Clear();
        _presetLightItem = new ComboBoxItem { Content = Bridge.T("Liviano"), Tag = AutoCleanupPreset.Liviano };
        _presetNormalItem = new ComboBoxItem { Content = Bridge.T("Normal"), Tag = AutoCleanupPreset.Normal };
        _presetAggressiveItem = new ComboBoxItem { Content = Bridge.T("Agresivo"), Tag = AutoCleanupPreset.Agresivo };
        _presetCustomItem = new ComboBoxItem { Content = Bridge.T("Personalizado"), Tag = null };
        _presetCombo.Items.Add(_presetLightItem);
        _presetCombo.Items.Add(_presetNormalItem);
        _presetCombo.Items.Add(_presetAggressiveItem);
        _presetCombo.Items.Add(_presetCustomItem);

        _suppressPresetApply = true;
        _presetCombo.SelectedIndex = 1;
        _suppressPresetApply = false;
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPresetApply) return;
        if (_presetCombo.SelectedItem is not ComboBoxItem { Tag: AutoCleanupPreset preset }) return;
        ApplyPreset(preset);
    }

    private void RefreshPresetComboFromValues()
    {
        if (_presetCombo.Items.Count == 0) return;
        if (!double.TryParse(_minStandbyBox.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double min) ||
            !double.TryParse(_maxFreeBox.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double max))
            return;

        double totalRamMB;
        try
        {
            var stats = _memoryService.GetMemoryStats();
            totalRamMB = Math.Max(8192, (int)Math.Round((double)stats.TotalPhysicalMB, MidpointRounding.AwayFromZero));
        }
        catch { return; }

        ComboBoxItem target = _presetCustomItem;
        foreach (var (preset, item) in new[]
        {
            (AutoCleanupPreset.Liviano, _presetLightItem),
            (AutoCleanupPreset.Normal, _presetNormalItem),
            (AutoCleanupPreset.Agresivo, _presetAggressiveItem)
        })
        {
            var (pm, pf) = GetPresetValues(totalRamMB, preset);
            if (Math.Abs(min - pm) < 0.001 && Math.Abs(max - pf) < 0.001)
            {
                target = item;
                break;
            }
        }

        if (!ReferenceEquals(_presetCombo.SelectedItem, target))
        {
            _suppressPresetApply = true;
            _presetCombo.SelectedIndex = _presetCombo.Items.IndexOf(target);
            _suppressPresetApply = false;
        }
    }

    private void LoadSavedSettings()
    {
        var stats = _memoryService.GetMemoryStats();
        var totalRamMB = Math.Max(8192, (int)Math.Round((double)stats.TotalPhysicalMB, MidpointRounding.AwayFromZero));
        var (defaultMinStandby, defaultMaxFree) = GetRecommendedValues(totalRamMB);
        var minStandby = Math.Max(300, _settingsService.Get("memory.minStandbyMB", defaultMinStandby));
        var maxFree = Math.Max(300, _settingsService.Get("memory.maxFreeMB", defaultMaxFree));
        _minStandbyBox.Text = $"{minStandby:F0}";
        _maxFreeBox.Text = $"{maxFree:F0}";

        int savedPollMs = _settingsService.Get("memory.pollIntervalMs", 1000);
        int pollIndex = _pollCombo.Items.IndexOf($"{savedPollMs} ms");
        if (pollIndex >= 0) _pollCombo.SelectedIndex = pollIndex;

        if (_settingsService.Get("memory.autoStart", false))
        {
            _autoCleanupActive = true;
            SetAutoCleanupButtonState(true);
            ShowStatus(_autoStatusText, Bridge.T("Activo (standby ≥ {0} MB y libre ≤ {1} MB)", $"{minStandby:F0}", $"{maxFree:F0}"), _success, true);
        }
        UpdateInputsEnabled();
    }

    private async Task RefreshMemoryStatsAsync()
    {
        var version = ++_statsRefreshVersion;
        try
        {
            var stats = await Task.Run(() => _memoryService.GetMemoryStats());
            var pageFile = await Task.Run(() => _memoryService.GetPageFileStats());
            // Una lectura más nueva ya salió (por ejemplo, la de después de limpiar):
            // no pisar la UI con una lectura vieja que terminó tarde.
            if (version != _statsRefreshVersion) return;

            _totalMemoryText.Text = $"{stats.TotalPhysicalMB:F0} MB";
            _standbySizeText.Text = $"{stats.StandbyMB:F1} MB";
            _pageFileText.Text = $"{pageFile.UsedPageFileMB:F0} / {pageFile.TotalPageFileMB:F0} MB";
            _freeMemoryText.Text = $"{stats.FreeMB:F0} MB";
            _availableMemoryText.Text = $"{stats.AvailableMB:F0} MB";

            if (_autoCleanupActive &&
                double.TryParse(_minStandbyBox.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double minStandby) &&
                double.TryParse(_maxFreeBox.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double maxFree))
            {
                bool cacheOk = stats.StandbyMB >= minStandby;
                bool freeOk = stats.FreeMB <= maxFree;
                ShowStatus(_autoStatusText,
                    $"Activo · caché {stats.StandbyMB:F0} MB (≥ {minStandby:F0} {(cacheOk ? "✓" : "✗")}) · libre {stats.FreeMB:F0} MB (≤ {maxFree:F0} {(freeOk ? "✓" : "✗")})",
                    cacheOk && freeOk ? _success : _muted,
                    true);
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error actualizando estadísticas de memoria", ex);
        }
    }

    private void OnStandbyCleanupCompleted(object? sender, StandbyCleanupEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _lastCleanupTime = e.Timestamp;
            _lastCleanupText.Text = e.Timestamp.ToString("HH:mm:ss");

            var entry = new Border
            {
                Background = _cardBg,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 2, 0, 2)
            };
            entry.Child = new TextBlock
            {
                Text = Bridge.T("[{0}] {1}: {2} MB liberados", e.Timestamp.ToString("HH:mm:ss"), e.IsAutomatic ? Bridge.T("Automática") : Bridge.T("Manual"), $"{e.FreedMB:F1}"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            _logPanel.Children.Insert(0, entry);
            while (_logPanel.Children.Count > 10)
                _logPanel.Children.RemoveAt(_logPanel.Children.Count - 1);

            // En la limpieza manual, el click refresca al terminar; en la automática
            // no hay click y este es el único aviso para actualizar la UI.
            if (!_cleaning) _ = RefreshMemoryStatsAsync();
        });
    }

    private void UpdateInputsEnabled()
    {
        bool editable = !_autoCleanupActive;
        _minStandbyBox.IsEnabled = editable;
        _maxFreeBox.IsEnabled = editable;
        _pollCombo.IsEnabled = editable;
        _presetCombo.IsEnabled = editable;
    }

    private async void CleanStandbyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _cleanButton.IsEnabled = false;
            _cleaning = true;
            _statsRefreshVersion++;
            ShowStatus(_cleanResultText, "Liberando memoria disponible...", _secondary);
            _cleanupProgress.Value = 0;
            _cleanupProgress.Visibility = Visibility.Visible;

            var progress = new Progress<double>(fraction =>
                DispatcherQueue.TryEnqueue(() => _cleanupProgress.Value = Math.Clamp(fraction, 0.0, 1.0)));
            var result = await _memoryService.CleanStandbyListAsync(progress);
            _cleaning = false;

            ShowResult(_cleanResultText, result);
            // Refrescar ya con la lectura posterior a la purga; el timer sigue
            // actualizando después sin mostrar el pico intermedio.
            await RefreshMemoryStatsAsync();
            if (result.Success)
            {
                _cleanupProgress.Value = 1;
                await Task.Delay(900);
            }
            _cleanupProgress.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            _cleaning = false;
            _cleanupProgress.Visibility = Visibility.Collapsed;
            ShowStatus(_cleanResultText, "✗ " + Bridge.T(ex.Message), Bridge.Solid("ErrorBrush"));
            _loggingService.LogError("Error en CleanStandbyButton_Click", ex);
        }
        finally
        {
            _cleaning = false;
            _cleanButton.IsEnabled = true;
            _cleanButton.Focus(FocusState.Programmatic);
        }
    }

    private void ApplyPreset(AutoCleanupPreset preset)
    {
        try
        {
            var stats = _memoryService.GetMemoryStats();
            var totalRamMB = (int)Math.Round((double)stats.TotalPhysicalMB, MidpointRounding.AwayFromZero);
            var (minStandby, maxFree) = GetPresetValues(totalRamMB, preset);

            _minStandbyBox.Text = $"{minStandby:F0}";
            _maxFreeBox.Text = $"{maxFree:F0}";

            ShowStatus(_autoStatusText, "✓ " + Bridge.T("Preajuste aplicado: caché {0} MB, RAM libre {1} MB.", $"{minStandby:F0}", $"{maxFree:F0}"), _success);
        }
        catch (Exception ex)
        {
            ShowStatus(_autoStatusText, "✗ " + Bridge.T("Autoajuste falló: {0}", ex.Message), Bridge.Solid("ErrorBrush"));
            _loggingService.LogError("Error al aplicar preajuste de limpieza automática", ex);
        }
    }

    private static readonly (int RamMB, double MinStandby, double MaxFree)[] RecommendedTiers =
    {
        (4 * 1024, 512, 512),
        (8 * 1024, 1024, 1024),
        (16 * 1024, 1024, 2048),
        (32 * 1024, 2048, 4096),
        (64 * 1024, 4096, 8192)
    };

    private static (double MinStandby, double MaxFree) GetRecommendedValues(double totalRamMB)
    {
        var tier = RecommendedTiers.LastOrDefault(t => t.RamMB <= totalRamMB);
        if (tier.RamMB == 0) tier = RecommendedTiers[0];
        return (tier.MinStandby, tier.MaxFree);
    }

    private static (double MinStandby, double MaxFree) GetPresetValues(double totalRamMB, AutoCleanupPreset preset)
    {
        var (baseMin, baseMax) = GetRecommendedValues(totalRamMB);
        double Cap(double v) => Math.Round(Math.Max(MinThresholdMB, v), MidpointRounding.AwayFromZero);
        return preset switch
        {
            AutoCleanupPreset.Liviano => (Cap(baseMin * 2), Cap(baseMax * 0.5)),
            AutoCleanupPreset.Agresivo => (Cap(baseMin * 0.5), Cap(baseMax * 2)),
            _ => (Cap(baseMin), Cap(baseMax))
        };
    }

    private void SetAutoCleanupButtonState(bool running)
    {
        _autoButton.Content = running ? "Detener" : "Iniciar";
        if (running)
        {
            _autoButton.Background = Bridge.Solid("ErrorBrush");
            _autoButton.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
        }
        else
        {
            _autoButton.ClearValue(Button.BackgroundProperty);
            _autoButton.ClearValue(Button.ForegroundProperty);
        }
    }

    private void AutoCleanupButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_autoCleanupActive)
            {
                _memoryService.StopAutoCleanup();
                _autoCleanupActive = false;
                SetAutoCleanupButtonState(false);
                ShowStatus(_autoStatusText, "Detenido", _muted, true);
                UpdateInputsEnabled();
                _settingsService.Set("memory.autoStart", false);
                _settingsService.Save();
                return;
            }

            if (!double.TryParse(_minStandbyBox.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double minStandby) || minStandby < MinThresholdMB)
            {
                ShowStatus(_autoStatusText, "✗ " + Bridge.T("No se pudo iniciar: los valores mínimos son {0} MB (lista en espera) y {0} MB (RAM libre).", $"{MinThresholdMB:F0}"), Bridge.Solid("ErrorBrush"));
                return;
            }
            if (!double.TryParse(_maxFreeBox.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double maxFree) || maxFree < MinThresholdMB)
            {
                ShowStatus(_autoStatusText, "✗ " + Bridge.T("No se pudo iniciar: los valores mínimos son {0} MB (lista en espera) y {0} MB (RAM libre).", $"{MinThresholdMB:F0}"), Bridge.Solid("ErrorBrush"));
                return;
            }

            int pollIntervalMs = 1000;
            if (_pollCombo.SelectedItem is string selected)
                pollIntervalMs = int.Parse(selected.Replace(" ms", ""));

            _settingsService.Set("memory.minStandbyMB", minStandby);
            _settingsService.Set("memory.maxFreeMB", maxFree);
            _settingsService.Set("memory.pollIntervalMs", pollIntervalMs);
            _settingsService.Set("memory.autoStart", true);
            _settingsService.Save();

            _memoryService.StartAutoCleanup(minStandby, maxFree, pollIntervalMs);
            _autoCleanupActive = true;
            SetAutoCleanupButtonState(true);
            UpdateInputsEnabled();
            ShowStatus(_autoStatusText, "✓ " + Bridge.T("Activo (standby ≥ {0} MB y libre ≤ {1} MB)", $"{minStandby:F0}", $"{maxFree:F0}"), _success, true);
        }
        catch (Exception ex)
        {
            ShowStatus(_autoStatusText, "✗ " + Bridge.T(ex.Message), Bridge.Solid("ErrorBrush"));
            _loggingService.LogError("Error en AutoCleanupButton_Click", ex);
        }
    }

    // ===== Feedback =====
    private static void ShowStatus(TextBlock target, string text, SolidColorBrush brush, bool persistent = false)
    {
        target.Text = text;
        target.Foreground = brush;
        target.Visibility = persistent ? Visibility.Visible : Visibility.Visible;
    }

    private void ShowResult(TextBlock target, CommandResult result)
    {
        var message = result.MessageTemplate != null
            ? Bridge.T(result.MessageTemplate, result.MessageArgs ?? Array.Empty<object?>())
            : Bridge.T(result.Output);
        if (result.Success) ShowStatus(target, "✓ " + message, _success);
        else ShowStatus(target, "✗ " + message, Bridge.Solid("ErrorBrush"));
    }
}
