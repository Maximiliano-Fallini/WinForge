using System;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Temporizador;

/// <summary>Página del componente, armada 100% en código (sin XAML compilado).</summary>
internal sealed class TemporizadorPage : Page
{
    private readonly IMemoryService _memoryService;
    private readonly ISettingsService _settingsService;
    private readonly ILoggingService _loggingService;

    private readonly TextBlock _currentRes = new() { Text = "--", FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _maxRes = new() { Text = "--", FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _minRes = new() { Text = "--", FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _perfTimer = new() { Text = "--", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _globalDesc = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _win10Note = new() { Text = "Solo aporta en Windows 11.", FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly Border _recommendedBadge;
    private readonly ToggleSwitch _globalToggle = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
    private readonly TextBox _desiredBox = new() { Text = "0.5" };
    private readonly Button _startButton;
    private readonly Button _autoButton;
    private readonly TextBlock _resultText = new() { Text = "", FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherQueueTimer? _refreshTimer;

    private bool _dataLoaded;
    private bool _running;
    private bool _suppressToggle;

    private static bool IsWindows11 => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    public TemporizadorPage(IServiceProvider services)
    {
        _memoryService = (services.GetService(typeof(IMemoryService)) as IMemoryService)!;
        _settingsService = (services.GetService(typeof(ISettingsService)) as ISettingsService)!;
        _loggingService = (services.GetService(typeof(ILoggingService)) as ILoggingService)!;

        Bridge.Resolve();
        var accent = Bridge.Solid("AccentBrush");
        var accentFg = Bridge.Solid("AccentForegroundBrush");
        var secondary = Bridge.Solid("SecondaryTextBrush");
        var error = Bridge.Solid("ErrorBrush");
        var success = Bridge.Solid("SuccessBrush");
        var warning = Bridge.Solid("WarningBrush");
        var cardBg = Bridge.Brush("CardBackgroundBrush");
        var cardBorder = Bridge.Brush("CardBorderBrush");

        _currentRes.Foreground = accent;
        _recommendedBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 2, 6, 2),
            Background = new SolidColorBrush(accent.Color) { Opacity = 0.16 },
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = new TextBlock { Text = Bridge.T("(Recomendado)"), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = success }
        };

        TextBlock StatLabel(string text) => new() { Text = Bridge.T(text), FontSize = 12, Foreground = secondary };
        Border SubCard(UIElement child) => new()
        {
            Background = cardBg, BorderBrush = cardBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Child = child
        };
        Grid SetColumns(Grid g, params GridLength[] cols)
        {
            foreach (var c in cols) g.ColumnDefinitions.Add(new ColumnDefinition { Width = c });
            return g;
        }

        // ===== Encabezado =====
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 4) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(new FontIcon { Glyph = "\uE823", FontSize = 20, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        titleRow.Children.Add(new TextBlock { Text = Bridge.T("Resolución del Temporizador"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 22, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(titleRow);
        header.Children.Add(new TextBlock
        {
            Text = Bridge.T("Ajuste de latencia: habilita la regla de Windows GlobalTimerResolutionRequest para reducir la latencia de entrada (input lag)."),
            FontSize = 13, Foreground = secondary, TextWrapping = TextWrapping.Wrap
        });

        // ===== Card 1: estado actual =====
        var stateStack = new StackPanel { Spacing = 12 };
        stateStack.Children.Add(new TextBlock { Text = Bridge.T("Estado actual"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var stats = SetColumns(new Grid { ColumnSpacing = 12 }, new GridLength(1, GridUnitType.Star), new GridLength(1, GridUnitType.Star), new GridLength(1, GridUnitType.Star));
        var s1 = new StackPanel { Spacing = 2 }; s1.Children.Add(StatLabel("Resolución actual")); s1.Children.Add(_currentRes);
        var s2 = new StackPanel { Spacing = 2 }; s2.Children.Add(StatLabel("Resolución máxima")); s2.Children.Add(_maxRes);
        var s3 = new StackPanel { Spacing = 2 }; s3.Children.Add(StatLabel("Resolución mínima")); s3.Children.Add(_minRes);
        var c1 = SubCard(s1); var c2 = SubCard(s2); Grid.SetColumn(c2, 1); var c3 = SubCard(s3); Grid.SetColumn(c3, 2);
        stats.Children.Add(c1); stats.Children.Add(c2); stats.Children.Add(c3);
        stateStack.Children.Add(stats);
        var perfStack = new StackPanel { Spacing = 2 };
        perfStack.Children.Add(StatLabel("Temporizador de rendimiento"));
        perfStack.Children.Add(_perfTimer);
        stateStack.Children.Add(SubCard(perfStack));
        var card1 = new Border { Background = cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = stateStack };

        // ===== Card 2: ajustar resolución =====
        var adj = new StackPanel { Spacing = 12 };
        adj.Children.Add(new TextBlock { Text = Bridge.T("Ajustar resolución"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        // Switch global
        var globalLeft = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var globalTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        globalTitle.Children.Add(new TextBlock { Text = Bridge.T("Usar GlobalTimerResolutionRequest"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        globalTitle.Children.Add(_recommendedBadge);
        globalLeft.Children.Add(globalTitle);
        _globalDesc.Foreground = secondary;
        globalLeft.Children.Add(_globalDesc);
        _win10Note.Foreground = secondary;
        globalLeft.Children.Add(_win10Note);
        var globalGrid = SetColumns(new Grid { ColumnSpacing = 24, HorizontalAlignment = HorizontalAlignment.Stretch }, new GridLength(1, GridUnitType.Star), GridLength.Auto);
        globalGrid.Children.Add(globalLeft);
        Grid.SetColumn(_globalToggle, 1);
        globalGrid.Children.Add(_globalToggle);
        adj.Children.Add(new Border { Background = cardBg, BorderBrush = cardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Child = globalGrid });

        // Resolución deseada
        var desired = new StackPanel { Spacing = 6, MaxWidth = 280, HorizontalAlignment = HorizontalAlignment.Left };
        desired.Children.Add(new TextBlock { Text = Bridge.T("Resolución deseada (ms)"), FontSize = 12, Foreground = secondary });
        desired.Children.Add(_desiredBox);
        desired.Children.Add(new TextBlock
        {
            Text = Bridge.T("Valores bajos (0,5 ms) reducen la latencia de audio y el retraso de entrada, pero consume más energía y podría llegar a subir las temperaturas del procesador."),
            FontSize = 11, Foreground = secondary, TextWrapping = TextWrapping.Wrap
        });
        adj.Children.Add(desired);

        // Botones
        _startButton = new Button
        {
            Content = Bridge.T("Iniciar"), MinWidth = 140, CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 8, 16, 8),
            Foreground = accentFg, Background = accent, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        _autoButton = new Button { Content = Bridge.T("Autoajustar"), MinWidth = 140, CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 8, 16, 8) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        buttons.Children.Add(_startButton);
        buttons.Children.Add(_autoButton);
        adj.Children.Add(buttons);
        _resultText.Foreground = secondary;
        adj.Children.Add(_resultText);
        var card2 = new Border { Background = cardBg, CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = adj };

        var root = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        root.Children.Add(header);
        root.Children.Add(card1);
        root.Children.Add(card2);
        Content = new ScrollViewer { Background = Bridge.Brush("AppBackgroundBrush"), Content = root };

        // ===== Eventos y datos =====
        _desiredBox.BeforeTextChanging += (s, e) =>
        {
            foreach (var c in e.NewText) if (c != '.' && !char.IsDigit(c)) { e.Cancel = true; break; }
        };
        _startButton.Click += async (s, e) => { if (_running) await StopTimerAsync(); else await StartTimerAsync(); };
        _globalToggle.Toggled += GlobalTimerToggle_Toggled;
        _autoButton.Click += (s, e) =>
        {
            _desiredBox.Text = "0.5";
            FeedbackSuccess("Autoajuste listo: resolución deseada 0,5 ms.");
        };
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(500);
        _refreshTimer.Tick += (s, e) =>
        {
            _ = Task.Run(() =>
            {
                int cur = _memoryService.GetCurrentTimerResolution();
                DispatcherQueue.TryEnqueue(() => _currentRes.Text = $"{cur / 10000.0:F3} ms");
            });
        };
        Loaded += async (s, e) =>
        {
            if (_dataLoaded) return;
            try { await LoadDataAsync(); _dataLoaded = true; }
            catch (Exception ex) { _loggingService?.LogError($"Temporizador: error cargando datos: {ex}", ex); }
        };
        Unloaded += (s, e) => _refreshTimer?.Stop();
        Bridge.OnLanguageChanged(ApplyGlobalDesc);
    }

    private void ApplyGlobalDesc()
    {
        var warning = Bridge.Solid("WarningBrush");
        _globalDesc.Inlines.Clear();
        _globalDesc.Inlines.Add(new Run { Text = Bridge.T("Activa la clave GlobalTimerResolutionRequests del kernel para que la petición aplique a todo el sistema. ") });
        _globalDesc.Inlines.Add(new Run { Text = Bridge.T("Requiere reiniciar"), Foreground = warning });
    }

    private async Task LoadDataAsync()
    {
        ApplyGlobalDesc();
        await Task.Run(() =>
        {
            var perf = _memoryService.GetPerformanceTimerInfo();
            int current = _memoryService.GetCurrentTimerResolution();
            int min = _memoryService.GetMinimumTimerResolution();
            int max = _memoryService.GetMaximumTimerResolution();
            DispatcherQueue.TryEnqueue(() =>
            {
                _perfTimer.Text = $"{perf.Name} {perf.FrequencyMHz:F0} MHz";
                _currentRes.Text = $"{current / 10000.0:F3} ms";
                _minRes.Text = $"{min / 10000.0:F3} ms";
                _maxRes.Text = $"{max / 10000.0:F3} ms";
            });
        });
        double desiredRes = _settingsService.Get("memory.desiredResolutionMs", 0.5);
        _desiredBox.Text = $"{desiredRes:F1}";
        bool keyEnabled = await Task.Run(() => _memoryService.IsGlobalTimerResolutionRequestEnabled());
        _suppressToggle = true;
        _globalToggle.IsOn = IsWindows11 && keyEnabled;
        _globalToggle.IsEnabled = IsWindows11;
        _recommendedBadge.Visibility = IsWindows11 ? Visibility.Visible : Visibility.Collapsed;
        _win10Note.Visibility = IsWindows11 ? Visibility.Collapsed : Visibility.Visible;
        _suppressToggle = false;
        _refreshTimer?.Start();
        if (_settingsService.Get("timer.autoStart", false)) SyncRunningState(true);
        UpdateInputsEnabled();
    }

    private void UpdateInputsEnabled()
    {
        _desiredBox.IsEnabled = !_running;
        _autoButton.IsEnabled = !_running;
    }

    private void SyncRunningState(bool running)
    {
        _running = running;
        _startButton.Content = running ? Bridge.T("Detener") : Bridge.T("Iniciar");
        if (running)
        {
            _startButton.Background = Bridge.Solid("ErrorBrush");
            _startButton.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
        }
        else
        {
            _startButton.Background = Bridge.Solid("AccentBrush");
            _startButton.Foreground = Bridge.Solid("AccentForegroundBrush");
        }
        UpdateInputsEnabled();
    }

    private async void GlobalTimerToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle) return;
        bool enable = _globalToggle.IsOn;
        CommandResult result;
        try { result = await _memoryService.SetGlobalTimerResolutionRequestEnabledAsync(enable); }
        catch (Exception ex)
        {
            _loggingService?.LogWarning($"Temporizador: error cambiando GlobalTimerResolutionRequests: {ex.Message}");
            FeedbackError(ex.Message);
            return;
        }
        if (!result.Success)
        {
            _loggingService?.LogWarning($"Temporizador: no se pudo cambiar GlobalTimerResolutionRequests: {result.Output}");
            _suppressToggle = true;
            _globalToggle.IsOn = !enable;
            _suppressToggle = false;
        }
        ShowResult(result);
    }

    private async Task StartTimerAsync()
    {
        try
        {
            if (!double.TryParse(_desiredBox.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double desiredMs) || desiredMs <= 0)
            {
                FeedbackError("Ingrese una resolución válida en ms.");
                SyncRunningState(false);
                return;
            }
            int resolution100ns = (int)(desiredMs * 10000);
            int finestRes = _memoryService.GetMaximumTimerResolution();
            int coarsestRes = _memoryService.GetMinimumTimerResolution();
            if (resolution100ns < finestRes)
            {
                FeedbackError(Bridge.T("La resolución deseada no puede ser más fina que {0} ms (la máxima que soporta el sistema).", $"{finestRes / 10000.0:F3}"));
                SyncRunningState(false);
                return;
            }
            if (resolution100ns > coarsestRes)
            {
                FeedbackError(Bridge.T("La resolución deseada no puede ser más gruesa que {0} ms (la mínima que soporta el sistema).", $"{coarsestRes / 10000.0:F3}"));
                SyncRunningState(false);
                return;
            }
            _settingsService.Set("memory.desiredResolutionMs", desiredMs);
            _settingsService.Save();
            var setResult = await _memoryService.SetTimerResolutionAsync(resolution100ns);
            if (setResult.Success)
            {
                SyncRunningState(true);
                _settingsService.Set("timer.autoStart", true);
                _settingsService.Save();
            }
            else SyncRunningState(false);
            ShowResult(setResult);
            int current = await Task.Run(() => _memoryService.GetCurrentTimerResolution());
            _currentRes.Text = $"{current / 10000.0:F3} ms";
        }
        catch (Exception ex)
        {
            FeedbackError(ex.Message);
            _loggingService?.LogError("Error iniciando resolución del temporizador", ex);
            SyncRunningState(false);
        }
    }

    private async Task StopTimerAsync()
    {
        try
        {
            var result = await _memoryService.ResetTimerResolutionAsync();
            SyncRunningState(false);
            _settingsService.Set("timer.autoStart", false);
            _settingsService.Save();
            ShowResult(result);
            int current = await Task.Run(() => _memoryService.GetCurrentTimerResolution());
            _currentRes.Text = $"{current / 10000.0:F3} ms";
        }
        catch (Exception ex)
        {
            FeedbackError(ex.Message);
            _loggingService?.LogError("Error deteniendo resolución del temporizador", ex);
        }
    }

    // ===== Feedback =====
    private void Show(string text, SolidColorBrush brush)
    {
        _resultText.Text = text;
        _resultText.Foreground = brush;
        _resultText.Visibility = Visibility.Visible;
    }

    private void FeedbackSuccess(string message) => Show("✓ " + Bridge.T(message), Bridge.Solid("SuccessBrush"));
    private void FeedbackError(string message) => Show("✗ " + Bridge.T(message), Bridge.Solid("ErrorBrush"));

    private void ShowResult(CommandResult result)
    {
        var message = result.MessageTemplate != null
            ? Bridge.T(result.MessageTemplate, result.MessageArgs ?? Array.Empty<object?>())
            : Bridge.T(result.Output);
        if (result.Success) FeedbackSuccess(message);
        else FeedbackError(message);
    }
}
