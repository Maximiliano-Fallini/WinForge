using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using WHPO.Core.Services.Interfaces;
using WinForms = System.Windows.Forms;
using WinBrush = Microsoft.UI.Xaml.Media.Brush;
using WinColor = Windows.UI.Color;
using WinImage = Microsoft.UI.Xaml.Controls.Image;

namespace WHPO_UI.Views.Pages;

/// <summary>
/// Limpieza del dispositivo (estilo CCleaner):
/// - Chequeo: navegadores instalados con checks de caché / cookies / historial.
/// Si un navegador está abierto, hay que marcar "cerrarlo" para poder limpiarlo.
/// - Limpieza personalizada: categorías (Sistema, Multimedia, Utilidades,
/// Descargas de Windows, Avanzado) con cada elemento marcable.
/// </summary>
public sealed partial class LimpiezaPage : Page, IBackgroundPausable
{
    private readonly ICleanupService _cleanup;
    private readonly IDuplicateFinderService _dupFinder;
    private readonly ISettingsService? _settings;
    private readonly IStartupManagerService _startupMgr;
    private readonly ILoggingService _logging;
    private readonly IDriveWatcherService? _driveWatcher;

    private sealed class ChequeoUi
    {
        public required string Id { get; init; }
        public required CheckBox Check { get; set; }
        public required TextBlock Size { get; set; }
        public string? BrowserId { get; init; }
        public BrowserSubItem? SubItem { get; init; }
        /// <summary>Tamaño escaneado del ítem: con esto se calcula el total tildado.</summary>
        public long Bytes { get; set; }
    }

    private sealed class CustomUi
    {
        public required CleanupTargetInfo Target { get; init; }
        public required CheckBox Check { get; init; }
        public required TextBlock Size { get; init; }
        /// <summary>Tamaño escaneado del ítem: con esto se calcula el total tildado.</summary>
        public long Bytes { get; set; }
    }

    private readonly List<ChequeoUi> _chequeoItems = new();
    private readonly List<ChequeoUi> _chequeoApps = new();  // fase 2: procesos con ventana
    private readonly List<ChequeoUi> _chequeoStartup = new(); // fase 3: apps de inicio
    private int _chequeoPhase;         // 0=limpieza, 1=apps, 2=inicio
    /// <summary>Bytes encontrados por el último análisis (lo que se puede limpiar como máximo).</summary>
    private long _chequeoFoundBytes;
    /// <summary>Timer que refresca en vivo la RAM de las apps en segundo plano (fase 2).</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _chequeoAppsTimer;
    /// <summary>Nombres de cada fase del Chequeo (claves de traducción).</summary>
    private static readonly string[] ChequeoPhaseNames =
    {
        "Limpieza de archivos", "Aplicaciones en segundo plano", "Aplicaciones de inicio"
    };
    private const double ChequeoPhaseTrackWidth = 420;
    private readonly List<Border> _chequeoPhaseDots = new();
    private Border? _chequeoPhaseFill;
    private readonly List<CustomUi> _custom = new();
    /// <summary>Texto del total de cada categoría (``category.Id`` → TextBlock del header).</summary>
    private readonly Dictionary<string, TextBlock> _customCategoryTotals = new();
    /// <summary>Mapa target.Id → category.Id para acumular totales por categoría.</summary>
    private readonly Dictionary<string, string> _customTargetCategory = new();

    /// <summary>Opciones agrupadas del panel de inicio: categoría.Id → CheckBox.</summary>
    private readonly Dictionary<string, CheckBox> _customGroupChecks = new();

    private const string BrowsersGroupId = "navegadores";

    /// <summary>Grupos (categorías) que están activos tras el último análisis.</summary>
    private HashSet<string> _customSelection = new(StringComparer.Ordinal);

    private CancellationTokenSource? _chequeoCts;

    // ---- Íconos reales de navegadores: extraídos de sus .exe con IconExtractor ----
    private static readonly string BrowserIconDir = Path.Combine(
        WHPO.Core.AppPaths.RootDir, "browsericons");
    /// <summary>PNG ya extraído y listo (BitmapImage). La clave es el browserId.</summary>
    private static readonly Dictionary<string, BitmapImage> BrowserIconReady = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>"true" = ya se intentó extraer y falló: no reintentar.</summary>
    private static readonly HashSet<string> BrowserIconFailed = new(StringComparer.OrdinalIgnoreCase);

    // ---- Íconos reales de apps en segundo plano: extraídos del .exe del proceso,
    // cacheados por ruta del ejecutable (varias apps comparten exe) ----
    private static readonly Dictionary<string, BitmapImage> AppIconReady = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AppIconFailed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Pone en el Border indicado el ícono del navegador. Primero muestra un
    /// FontIcon de respaldo; después extrae el ícono REAL del .exe en background
    /// y lo reemplaza vía DispatcherQueue. Mismo patrón que GestionarProcesosPage.
    /// </summary>
    private static void EnsureBrowserIcon(string browserId, string processName, Border badgeHost)
    {
        // ¿Ya tenemos el PNG?
        lock (BrowserIconReady)
        {
            if (BrowserIconReady.TryGetValue(browserId, out var bi))
            {
                badgeHost.Child = new WinImage { Source = bi, Width = 24, Height = 24,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                return;
            }
        }

        var pngPath = Path.Combine(BrowserIconDir, browserId + ".png");
        if (File.Exists(pngPath))
        {
            try
            {
                var bi = new BitmapImage(new Uri(pngPath, UriKind.Absolute));
                lock (BrowserIconReady) BrowserIconReady[browserId] = bi;
                badgeHost.Child = new WinImage { Source = bi, Width = 24, Height = 24,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                return;
            }
            catch { File.Delete(pngPath); }
        }

        // Fallback: FontIcon (globo) con el color de acento de la app (sin fondo
        // de color ahora, así se usa el acento para que sea visible).
        badgeHost.Child = new FontIcon
        {
            Glyph = "\uE774", FontSize = 18,
            Foreground = ThemeBrushes.Get("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };

        // ¿Ya probamos y falló?
        lock (BrowserIconFailed) { if (BrowserIconFailed.Contains(browserId)) return; }

        // Extraer en background (como GestionarProcesosPage).
        _ = Task.Run(() =>
        {
            try
            {
                // Buscar el EXE: primero por el proceso corriendo, después por rutas fijas.
                string? exePath = null;
                try
                {
                    var procs = Process.GetProcessesByName(processName);
                    foreach (var p in procs)
                    {
                        try { exePath = p.MainModule?.FileName; if (!string.IsNullOrEmpty(exePath)) break; }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }

                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                {
                    lock (BrowserIconFailed) { BrowserIconFailed.Add(browserId); }
                    return;
                }

                using var big = IconExtractor.ExtractHighResIcon(exePath);
                if (big == null)
                {
                    lock (BrowserIconFailed) { BrowserIconFailed.Add(browserId); }
                    return;
                }

                using var small = new Bitmap(28, 28);
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(big, 0, 0, 28, 28);
                }
                Directory.CreateDirectory(BrowserIconDir);
                var tmp = pngPath + ".tmp";
                small.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
                File.Move(tmp, pngPath, overwrite: true);

                // Reemplazar en la UI.
                _ = badgeHost.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        var bi = new BitmapImage(new Uri(pngPath, UriKind.Absolute));
                        lock (BrowserIconReady) BrowserIconReady[browserId] = bi;
                        badgeHost.Child = new WinImage { Source = bi, Width = 24, Height = 24,
                            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    }
                    catch { }
                });
            }
            catch
            {
                lock (BrowserIconFailed) { BrowserIconFailed.Add(browserId); }
            }
        });
    }

    /// <summary>Convierte Bitmap a BitmapImage de forma sÃ­ncrona (UI thread).</summary>
    private static BitmapImage ToBitmapImageSync(System.Drawing.Bitmap bmp)
    {
        using var ms = new System.IO.MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;
        var bi = new BitmapImage();
        bi.SetSource(ms.AsRandomAccessStream());
        return bi;
    }
    // Etiquetas de los 3 ítems por navegador (mismo orden que BrowserSubItem).
    private static readonly string[] BrowserItemLabels =
    [
        "Archivos temporales de internet", "Cookies", "Historial de navegación"
    ];

    public LimpiezaPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
        _cleanup = App.Services.GetRequiredService<ICleanupService>();
        _dupFinder = App.Services.GetRequiredService<IDuplicateFinderService>();
        _settings = App.Services.GetService<ISettingsService>();
        _startupMgr = App.Services.GetRequiredService<IStartupManagerService>();
        _logging = App.Services.GetRequiredService<ILoggingService>();
        _driveWatcher = App.Services.GetService<IDriveWatcherService>();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // El navbar INTERNO se pinta a mano (ver PaintNavBar): su {ThemeResource} no sigue al ajuste
        // de apariencia —WinUI no lo vuelve a resolver cuando el relleno cambia de TIPO al encender o
        // apagar el vidrio—, así que la franja se quedaba plana mientras las cards ya tenían vidrio.
        // La baja va antes del alta: la página puede cargarse más de una vez (caché de navegación).
        Loaded += (_, _) =>
        {
            PanelAppearance.Applied -= PaintNavBar;
            PanelAppearance.Applied += PaintNavBar;
            PaintNavBar();
        };
        Unloaded += (_, _) => PanelAppearance.Applied -= PaintNavBar;

        // Velocímetros de progreso: el MISMO dial de la pantalla de arranque
        // (SpeedometerGauge) muestra el % completado durante el análisis/escaneo.
        // Los dos quedan al tamaño por defecto del control (el del arranque, 300),
        // así el analisis y el buscador de duplicados se leen igual.

        // Stepper de fases del Chequeo: barra con marcas.
        BuildChequeoPhaseDots();

        // Papelera opcional en duplicados: estado persistente en settings.json.
        if (_settings != null)
        {
            DupRecycleToggle.IsChecked = _settings.Get("duplicates.recycleBin", true);
            DupRecycleToggle.Checked += (_, _) => SaveDupRecycleSetting();
            DupRecycleToggle.Unchecked += (_, _) => SaveDupRecycleSetting();
        }

        // La página vive con caché de navegación: re-aplicar el idioma al cambiar.
        I18n.LanguageChanged += OnLanguageChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyTabsLanguage();
        RebuildCustomCategories();

        // Detección en caliente de unidades (USB / disco externo): al enchufar algo
        // se refresca la lista del buscador de duplicados. Solo mientras la página se
        // está viendo: la query WMI WITHIN 2 no debe quedar sondeando para siempre
        // (ver OnUnloaded y PauseBackgroundTimers).
        ResumeDriveWatcher();
    }

    // ===================== Navbar interno =====================

    /// <summary>Relleno de la barra de pestañas interna (LimpiezaTabs), reusado entre pasadas.</summary>
    private WinBrush? _navBarFill;

    /// <summary>
    /// Pinta la barra interna con el color del panel del menú, el alfa de la transparencia vigente y el
    /// vidrio que esté en juego (ver <see cref="PanelAppearance.PaneBarFill"/>): la misma pieza que el
    /// menú lateral y que las barras internas de Núcleos y Configuración.
    /// </summary>
    private void PaintNavBar()
    {
        try
        {
            _navBarFill = PanelAppearance.PaneBarFill(_navBarFill);
            LimpiezaNavBar.Background = _navBarFill;
        }
        catch { /* arranque temprano */ }
    }

    private void OnLanguageChanged()
    {
        ApplyTabsLanguage();
        RebuildCustomCategories();
        if (ChequeoResultsPanel.Visibility == Visibility.Visible)
            UpdateChequeoPhaseDots();
    }

    private void ApplyTabsLanguage()
    {
        if (LimpiezaTabs.Items.Count >= 2)
        {
            // "Limpieza" es UNA pantalla: chequeo y limpieza personalizada juntos.
            // La administración de inicio es un componente aparte.
            ((SelectorBarItem)LimpiezaTabs.Items[0]).Text = I18n.T("Limpieza");
            ((SelectorBarItem)LimpiezaTabs.Items[1]).Text = I18n.T("Buscador de duplicados");
        }
    }

    private void LimpiezaTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        int idx = sender.Items.IndexOf(sender.SelectedItem);
        LimpiezaTab.Visibility  = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        DupTab.Visibility       = idx == 1 ? Visibility.Visible : Visibility.Collapsed;

        // Carga perezosa: construir el contenido al abrir la pestaña por primera vez.
        if (idx == 1 && DupGroupsHost.Children.Count == 0 && DupDrivePicker.Items.Count == 0)
            PopulateDrivePicker();

        // Cancelar scans de otras pestañas al cambiar y detener el refresco de RAM.
        if (idx != 0)
        {
            _chequeoCts?.Cancel();
            _chequeoCts = null;
            StopChequeoAppsTimer();
        }
        else if (ChequeoResultsPanel.Visibility == Visibility.Visible)
        {
            StartChequeoAppsTimer();
        }
    }

    // =====================================================================
    // Limpieza unificada (Chequeo + Limpieza personalizada en un solo flujo)
    // =====================================================================

    /// <summary>
    /// Botón único "Analizar": escanea los grupos elegidos (Navegadores y/o las
    /// categorías de Limpieza personalizada), más aplicaciones en segundo plano
    /// (Fase 2) y aplicaciones de inicio (Fase 3), presentando todo en el flujo
    /// por fases.
    /// </summary>
    private async void ChequeoAnalyzeButton_Click(object sender, RoutedEventArgs e)
    {
        CustomStartFeedback.Visibility = Visibility.Collapsed;
        var selectedGroups = _customGroupChecks.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        if (selectedGroups.Count == 0)
        {
            Feedback.Warning(CustomStartFeedback, I18n.T("Elegí al menos un grupo de carpetas para analizar."));
            return;
        }

        _customSelection = selectedGroups.ToHashSet(StringComparer.Ordinal);
        bool scanBrowsers = _customSelection.Contains(BrowsersGroupId);

        _chequeoCts?.Cancel();
        _chequeoCts = new CancellationTokenSource();
        var ct = _chequeoCts.Token;
        var sw = Stopwatch.StartNew();

        try
        {
            // ---- Resetear UI ----
            ResetChequeoToStart();
            ChequeoStartPanel.Visibility = Visibility.Collapsed;

            SetBusy(false);

            // Mostrar el velocímetro de progreso con el porcentaje central.
            ChequeoRing.Progress = 0;
            UpdateChequeoProgress(2, I18n.T("Preparando..."));
            ChequeoProgressPanel.Visibility = Visibility.Visible;

            long totalBytes = 0;
            long browserBytes = 0;
            int totalApps = 0;
            int totalStartup = 0;
            var detalles = new List<string>();
            int warnings = 0;

            // =====================================================================
            // FASE 1/3 · Limpieza de archivos (navegadores + categorías elegidas)
            // =====================================================================
            UpdateChequeoProgress(4, I18n.T("Fase {0} de {1}: {2}...", 1, 3, I18n.T("Limpieza de archivos")));

            if (scanBrowsers)
            {
                IReadOnlyCollection<BrowserSubItem> allItems = [BrowserSubItem.Cache, BrowserSubItem.Cookies, BrowserSubItem.History];

                var browsers = await Task.Run(() => _cleanup.GetBrowsers().ToList(), ct);
                var runningByProcess = await Task.Run(GetRunningBrowserProcesses, ct);
                browsers = browsers
                    .Where(b => b.IsInstalled || runningByProcess.Contains(b.ProcessName, StringComparer.OrdinalIgnoreCase))
                    .Select(b => b with { IsRunning = IsBrowserRunning(b, runningByProcess) })
                    .ToList();

                foreach (var processName in runningByProcess)
                {
                    if (browsers.Any(b => b.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))) continue;
                    var fallback = _cleanup.GetBrowsers().FirstOrDefault(b => b.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
                    if (fallback != null) browsers.Add(fallback with { IsInstalled = true, IsRunning = true });
                }

                var stillOpen = await PromptCloseRunningBrowsersAsync(browsers, ct);
                _logging.LogDebug($"[Chequeo] Navegadores instalados={browsers.Count}, abiertos={browsers.Count(b => b.IsRunning)}");
                if (stillOpen == null)
                {
                    ChequeoProgressPanel.Visibility = Visibility.Collapsed;
                    ChequeoStartPanel.Visibility = Visibility.Visible;
                    return;
                }
                var openBrowserIds = new HashSet<string>(stillOpen.Select(b => b.Id), StringComparer.Ordinal);

                foreach (var info in browsers)
                    ChequeoBrowsersHost?.Children.Add(BuildChequeoBrowserCard(info, isOpen: openBrowserIds.Contains(info.Id)));

                int totalBrowsers = browsers.Count;
                for (int i = 0; i < totalBrowsers; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var info = browsers[i];
                    if (openBrowserIds.Contains(info.Id)) continue;
                    UpdateChequeoProgress(5 + (int)(20.0 * i / Math.Max(1, totalBrowsers)), I18n.T("Escaneando {0}...", info.DisplayName));

                    try
                    {
                        var r = await _cleanup.ScanBrowserAsync(info.Id, allItems, ct);
                        totalBytes += r.TotalBytes;
                        browserBytes += r.TotalBytes;

                        foreach (var item in r.Items)
                        {
                            int idx = (int)Enum.Parse<BrowserSubItem>(item.Id.Split('.').Last());
                            SetChequeoSize(info.Id, idx, item.Bytes);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logging.LogWarning($"Chequeo: falló {info.Id}: {ex.Message}");
                    }
                }
                if (browsers.Count > 0)
                {
                    ChequeoBrowserSection.Visibility = Visibility.Visible;
                    SetChequeoSectionTotal(ChequeoBrowserTotal, browserBytes);
                }
            }

            // ---- Categorías personalizadas seleccionadas (25-60%) ----
            BuildCustomCategoryCards(_customSelection);
            if (_custom.Count > 0)
            {
                foreach (var c in _custom) c.Size.Text = "…";
                foreach (var t in _customCategoryTotals.Values) t.Text = "…";

                var chunks = _custom.Chunk(4).ToArray();
                var catBytes = new Dictionary<string, long>();
                var catEntries = new Dictionary<string, long>();

                for (int i = 0; i < chunks.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    UpdateChequeoProgress(
                        25 + (int)(35.0 * (i + 1) / chunks.Length),
                        I18n.T("Analizando {0}...", I18n.T(chunks[i][0].Target.Name)));

                    var cb = await _cleanup.ScanCustomAsync(chunks[i].Select(c => c.Target.Id).ToList(), null, ct);
                    totalBytes += cb.TotalBytes;
                    warnings += cb.Warnings.Count;

                    foreach (var item in cb.Items)
                    {
                        detalles.Add($"{item.Id}={(item.FileCount > 0 && item.Bytes == 0 ? $"{item.FileCount} entradas" : FormatBytes(item.Bytes))}");

                        var ci = _custom.FirstOrDefault(s => s.Target.Id == item.Id);
                        if (ci == null) continue;
                        ci.Bytes = item.Bytes;
                        // Sin tamaño medible (p. ej. Update Cleanup, que limpia el
                        // almacén de componentes) se muestra "—" y no un texto de relleno.
                        ci.Size.Text = item.FileCount < 0
                            ? "—"
                            : item.FileCount > 0 && item.Bytes == 0
                                ? I18n.T("{0} entradas", item.FileCount)
                                : FormatBytes(item.Bytes);

                        if (_customTargetCategory.TryGetValue(item.Id, out var catId))
                        {
                            catBytes.TryGetValue(catId, out var bytes);
                            catBytes[catId] = bytes + item.Bytes;
                            catEntries.TryGetValue(catId, out var entries);
                            catEntries[catId] = entries + item.FileCount;
                        }
                    }
                }

                foreach (var (catId, tb) in _customCategoryTotals)
                {
                    if (!catBytes.TryGetValue(catId, out var bytes))
                    {
                        tb.Text = "—";
                        continue;
                    }
                    if (bytes > 0)
                        SetChequeoSectionTotal(tb, bytes);
                    else if (catEntries.TryGetValue(catId, out var entries) && entries > 0)
                        tb.Text = I18n.T("{0} entradas", entries);
                    else
                        tb.Text = "—";
                }
            }
            UpdateChequeoProgress(60, I18n.T("Limpieza de archivos") + " ✓");

            // =====================================================================
            // FASE 2/3 · Aplicaciones en segundo plano (procesos con ventana)
            // =====================================================================
            UpdateChequeoProgress(64, I18n.T("Fase {0} de {1}: {2}...", 2, 3, I18n.T("Aplicaciones en segundo plano")));
            var runningApps = await Task.Run(EnumerateBackgroundApps, ct);
            foreach (var app in runningApps)
            {
                ct.ThrowIfCancellationRequested();
                var row = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition { Width = GridLength.Auto },   // ícono
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                        new ColumnDefinition { Width = GridLength.Auto }    // RAM
                    },
                    ColumnSpacing = 10
                };
                var badge = new Border
                {
                    Width = 28, Height = 28,
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new FontIcon
                    {
                        Glyph = "\uE7B5", FontSize = 16,
                        Foreground = ThemeBrushes.Get("AccentBrush"),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    }
                };
                EnsureAppIcon(app.Pid, app.ProcessName, badge);
                var label = string.IsNullOrWhiteSpace(app.Title) ? app.ProcessName : $"{app.Title} ({app.ProcessName})";
                var cb = new CheckBox { Content = label, MinHeight = 26, IsChecked = false };
                cb.Checked += ChequeoAppsCheckChanged;
                cb.Unchecked += ChequeoAppsCheckChanged;
                var ram = new TextBlock
                {
                    Text = FormatRam(app.WorkingSetMB),
                    FontSize = 12,
                    Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    MinWidth = 64,
                    TextAlignment = TextAlignment.Right
                };
                row.Children.Add(badge);
                Grid.SetColumn(cb, 1);
                row.Children.Add(cb);
                Grid.SetColumn(ram, 2);
                row.Children.Add(ram);
                ChequeoAppsHost?.Children.Add(row);
                _chequeoApps.Add(new ChequeoUi { Id = app.Pid.ToString(), Check = cb, Size = ram, BrowserId = null, SubItem = null });
                totalApps++;
            }
            if (totalApps > 0)
            {
                ChequeoAppsSection.Visibility = Visibility.Visible;
                if (ChequeoAppsTotal != null)
                {
                    ChequeoAppsTotal.Text = I18n.T("{0} detectadas", totalApps);
                    ChequeoAppsTotal.Visibility = Visibility.Visible;
                }
            }
            UpdateChequeoProgress(78, I18n.T("Aplicaciones en segundo plano") + " ✓");

            // =====================================================================
            // FASE 3/3 · Aplicaciones de inicio
            // =====================================================================
            UpdateChequeoProgress(82, I18n.T("Fase {0} de {1}: {2}...", 3, 3, I18n.T("Aplicaciones de inicio")));
            IReadOnlyList<StartupEntry> startupEntries;
            try { startupEntries = _startupMgr.GetEntries(); }
            catch { startupEntries = []; }
            foreach (var entry in startupEntries.Where(e => e.IsEnabled))
            {
                ct.ThrowIfCancellationRequested();
                var row = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                        new ColumnDefinition { Width = GridLength.Auto }
                    },
                    ColumnSpacing = 12
                };
                var label = string.IsNullOrWhiteSpace(entry.Command) ? entry.Name : $"{entry.Name} — {entry.Command}";
                var cb = new CheckBox { Content = label, MinHeight = 26, IsChecked = false };
                cb.Checked += ChequeoStartupCheckChanged;
                cb.Unchecked += ChequeoStartupCheckChanged;
                ToolTipService.SetToolTip(cb, entry.Command);
                var badge = new TextBlock
                {
                    Text = I18n.T("Inicio automático"),
                    FontSize = 12,
                    Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                row.Children.Add(cb);
                Grid.SetColumn(badge, 1);
                row.Children.Add(badge);
                ChequeoStartupHost?.Children.Add(row);
                _chequeoStartup.Add(new ChequeoUi { Id = entry.Id, Check = cb, Size = badge, BrowserId = null, SubItem = null });
                totalStartup++;
            }
            if (totalStartup > 0)
            {
                ChequeoStartupSection.Visibility = Visibility.Visible;
                if (ChequeoStartupTotal != null)
                {
                    ChequeoStartupTotal.Text = I18n.T("{0} detectadas", totalStartup);
                    ChequeoStartupTotal.Visibility = Visibility.Visible;
                }
            }
            UpdateChequeoProgress(95, I18n.T("Aplicaciones de inicio") + " ✓");

            // ---- Terminado ----
            _logging.LogDebug(
                "[Limpieza] Análisis completado | navegadores=" + FormatBytes(browserBytes) +
                $", elementos personalizados={detalles.Count}" +
                ", apps en segundo plano=" + totalApps +
                ", apps de inicio=" + totalStartup +
                " | total=" + FormatBytes(totalBytes) +
                $" | advertencias={warnings} | duración={sw.Elapsed.TotalSeconds:F1} s");
            if (detalles.Count > 0)
                _logging.LogDebug("[Limpieza] Detalle: " + string.Join(", ", detalles));

            UpdateChequeoProgress(100, I18n.T("¡Análisis completado!"));
            await Task.Delay(300, ct);

            // Guardar estado y mostrar resultados en vistas por fase (fase 1 activa).
            _chequeoPhase = 0;
            ChequeoProgressPanel.Visibility = Visibility.Collapsed;
            ChequeoResultsPanel.Visibility = Visibility.Visible;
            // Dos cifras: todo lo encontrado y lo que realmente se va a limpiar con los
            // checks actuales. Destildar una carpeta grande tiene que notarse en la segunda.
            _chequeoFoundBytes = totalBytes;
            UpdateChequeoTotalFromChecks();
            if (ChequeoHeroCard != null) ChequeoHeroCard.Visibility = Visibility.Visible;
            if (ChequeoHeroDetails != null) ChequeoHeroDetails.Visibility = Visibility.Visible;
            UpdateChequeoPhaseView();
            StartChequeoAppsTimer();
            if (ChequeoFeedbackText != null)
            {
                ChequeoFeedbackText.Visibility = Visibility.Visible;
                Feedback.Success(ChequeoFeedbackText, I18n.T("Análisis completado: {0} en archivos, {1} apps en segundo plano y {2} de inicio.",
                    FormatBytes(totalBytes), totalApps, totalStartup));
            }
        }
        catch (OperationCanceledException)
        {
            ChequeoProgressPanel.Visibility = Visibility.Collapsed;
            ChequeoStartPanel.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Chequeo fatal: {ex}");
            ChequeoProgressPanel.Visibility = Visibility.Collapsed;
            ChequeoStartPanel.Visibility = Visibility.Visible;
            if (ChequeoFeedbackText != null)
            {
                ChequeoFeedbackText.Visibility = Visibility.Visible;
                Feedback.Error(ChequeoFeedbackText, I18n.T("Error: {0}", ex.Message));
            }
        }
        finally
        {
            SetBusy(true);
        }
    }

    /// <summary>Muestra el total de una sección del Chequeo en su cabecera.</summary>
    private static void SetChequeoSectionTotal(TextBlock? total, long bytes)
    {
        if (total == null) return;
        total.Text = I18n.T("Total: {0}", FormatBytes(bytes));
        total.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Enumera las apps del usuario que están corriendo, ordenadas por consumo de RAM
    /// de mayor a menor.
    ///
    /// Antes se filtraba con <see cref="Process.MainWindowHandle"/>, que solo devuelve la
    /// ventana si está VISIBLE: las apps minimizadas a la bandeja (Discord, Steam, Spotify)
    /// no aparecían aunque siguieran consumiendo memoria. Al revés, sí aparecían procesos
    /// del sistema con ventana (Explorer, TextInputHost).
    ///
    /// Ahora se enumeran las ventanas top-level (visibles y ocultas, sin ventanas de
    /// herramienta, sin las clonadas por DWM y sin las internas de IME/DWM/NVIDIA) y se
    /// descarta todo lo que vive en C:\Windows, que es sistema y no una app del usuario.
    /// Se deja UNA fila por ejecutable: el mismo .exe suele tener varios procesos.
    /// </summary>
    private static List<(int Pid, string ProcessName, string? Title, double WorkingSetMB)> EnumerateBackgroundApps()
    {
        var apps = new List<(int Pid, string ProcessName, string? Title, double WorkingSetMB)>();
        int ownPid;
        try { ownPid = Environment.ProcessId; } catch { ownPid = -1; }

        var windows = EnumerateAppWindows();
        var paths = TryGetProcessPaths();
        var winRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";

        Process[] procs;
        try { procs = Process.GetProcesses(); }
        catch { return apps; }

        // Candidatos con su clave de agrupación (ruta del .exe): después se elige, por app,
        // el proceso con ventana visible y, si no hay, el que más RAM consume.
        var candidates = new List<(int Pid, string ProcessName, string? Title, double Ram, bool Visible, string Key)>();

        foreach (var p in procs)
        {
            try
            {
                if (p.HasExited || p.Id == ownPid) continue;
                if (!windows.TryGetValue(p.Id, out var win)) continue; // sin ventana = servicio/tarea de fondo

                string? path = paths.GetValueOrDefault(p.Id);

                // Lo que vive en C:\Windows es sistema (Explorer, TextInputHost, DWM, svchost,
                // taskhostw, RuntimeBroker…): no es una app del usuario y no se lista.
                if (!string.IsNullOrEmpty(path)
                    && path.StartsWith(winRoot, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Sin ruta conocida solo se acepta con ventana VISIBLE: una ventana oculta de
                // un proceso que no pudimos identificar (corre elevado, es protegido) es ruido.
                if (string.IsNullOrEmpty(path) && !win.Visible) continue;

                var key = string.IsNullOrEmpty(path) ? p.ProcessName : path;
                candidates.Add((p.Id, p.ProcessName, win.Title,
                    p.WorkingSet64 / (1024.0 * 1024.0), win.Visible, key));
            }
            catch { }
            finally
            {
                try { p.Dispose(); } catch { }
            }
        }

        return candidates
            .GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(c => c.Visible).ThenByDescending(c => c.Ram).First())
            .OrderByDescending(c => c.Ram)
            .Select(c => (c.Pid, c.ProcessName, c.Title, c.Ram))
            .ToList();
    }

    /// <summary>
    /// Ventanas top-level por proceso: título y si está visible. Incluye las ocultas (app
    /// minimizada a la bandeja), que es justo lo que <see cref="Process.MainWindowHandle"/>
    /// no expone. Descarta las ventanas de herramienta (controles internos del shell y de
    /// los propios procesos), las clonadas por DWM (apps UWP suspendidas) y las internas que
    /// no son de una app: IME, la notificación de DWM, las de NVIDIA y los buffers dummy de
    /// OpenGL. Si un proceso tiene varias, se queda la visible y, si no hay, la primera.
    /// </summary>
    private static Dictionary<int, (string Title, bool Visible)> EnumerateAppWindows()
    {
        var result = new Dictionary<int, (string Title, bool Visible)>();
        try
        {
            EnumWindows((hWnd, _) =>
            {
                try
                {
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    if (pid == 0) return true;

                    // Ventanas de herramienta: menús, sombras, hosts de XAML del shell.
                    if ((GetWindowLong(hWnd, GwlExStyle) & WsExToolWindow) != 0) return true;
                    if (IsCloaked(hWnd)) return true;

                    var title = WindowTitle(hWnd);
                    if (string.IsNullOrWhiteSpace(title) || IsInternalWindowTitle(title)) return true;

                    bool visible = IsWindowVisible(hWnd);
                    if (!result.TryGetValue((int)pid, out var existing) || (!existing.Visible && visible))
                        result[(int)pid] = (title, visible);
                }
                catch { }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return result;
    }

    private static string WindowTitle(IntPtr hWnd)
    {
        try
        {
            int length = GetWindowTextLength(hWnd);
            if (length <= 0) return string.Empty;
            var sb = new System.Text.StringBuilder(length + 2);
            GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }
        catch { return string.Empty; }
    }

    /// <summary>
    /// Títulos que NO son de una app: los pone Windows o un driver para ventanas internas.
    /// Sin este filtro, enumerar las ocultas llenaba la lista de "Default IME", "MSCTFIME UI",
    /// "DWM Notification Window", "NvContainerWindowClass…", "BroadcastListenerWindow",
    /// "NVOGLDC invisible" y el placeholder "Sin título"/"Untitled" (ventana sin identidad: la
    /// usa steam.exe, mientras que la UI real de Steam la lleva steamwebhelper).
    /// </summary>
    private static bool IsInternalWindowTitle(string title)
        => title is "Default IME" or "MSCTFIME UI" or "Temp Window" or "DWM Notification Window"
            or "BroadcastListenerWindow" or "Sin título" or "Untitled"
        || title.StartsWith("__wgl", StringComparison.Ordinal)
        || title.StartsWith("NvContainerWindowClass", StringComparison.Ordinal)
        || title.StartsWith("NVOGLDC", StringComparison.Ordinal);

    private static bool IsCloaked(IntPtr hWnd)
    {
        try
        {
            // DWMWA_CLOAKED: ventana "cerrada" por el compositor (app UWP suspendida u otro
            // escritorio virtual). Existe pero no es una app abierta.
            return DwmGetWindowAttribute(hWnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0
                && cloaked != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Ruta del .exe de cada proceso, en UNA consulta WMI (funciona cruzando elevación: la
    /// app corre como administrador y Process.MainModule falla en los procesos elevados).
    /// Si WMI no está disponible se devuelve un diccionario vacío y el llamador se queda con
    /// el criterio conservador.
    /// </summary>
    private static Dictionary<int, string> TryGetProcessPaths()
    {
        var paths = new Dictionary<int, string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, ExecutablePath FROM Win32_Process");
            foreach (var obj in searcher.Get())
            {
                using (obj)
                {
                    try
                    {
                        if (obj["ProcessId"] is not { } pidValue) continue;
                        if (obj["ExecutablePath"] is not string path || string.IsNullOrEmpty(path)) continue;
                        paths[Convert.ToInt32(pidValue)] = path;
                    }
                    catch { }
                }
            }
        }
        catch { }
        return paths;
    }

    // ===== Ventanas top-level (apps visibles y minimizadas a la bandeja) =====

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int DwmwaCloaked = 14;

    /// <summary>RAM legible: MB si es chico, GB si pasa de 1024 MB.</summary>
    private static string FormatRam(double mb)
        => mb >= 1024 ? $"{mb / 1024.0:F1} GB" : $"{mb:F0} MB";

    /// <summary>
    /// Pone en el Border indicado el ícono REAL del proceso (extraído de su .exe,
    /// cacheado por ruta: varias apps comparten ejecutable). Primero muestra un
    /// FontIcon de respaldo y después lo reemplaza en background vía DispatcherQueue.
    ///
    /// La ruta del exe se resuelve con varios intentos para que el ícono aparezca
    /// aunque MainModule falle (procesos elevados/protegidos dan acceso denegado):
    /// 1) MainModule del pid, 2) MainModule por nombre de proceso, 3) WMI
    /// (Win32_Process.ExecutablePath, funciona cruzando elevación). Si el exe
    /// no tiene recurso de ícono propio, se cae al ícono genérico de .exe del
    /// Explorador en vez de dejar el FontIcon de respaldo.
    /// </summary>
    private static void EnsureAppIcon(int pid, string processName, Border badgeHost)
    {
        // Fallback inmediato: ícono de app con el acento, para que el badge
        // NUNCA quede vacío (mismo patrón que EnsureBrowserIcon).
        badgeHost.Child = new FontIcon
        {
            Glyph = "\uE7B5", FontSize = 16,
            Foreground = ThemeBrushes.Get("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        // Resolver la ruta del exe: MainModule por pid → por nombre → WMI.
        string? exePath = ResolveAppExePath(pid, processName);
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return;

        // ¿Ya cacheado?
        lock (AppIconReady)
        {
            if (AppIconReady.TryGetValue(exePath, out var bi))
            {
                badgeHost.Child = new WinImage
                {
                    Source = bi, Width = 24, Height = 24,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                return;
            }
        }
        lock (AppIconFailed) { if (AppIconFailed.Contains(exePath)) return; }

        // Extraer en background (como GestionarProcesosPage).
        _ = Task.Run(() =>
        {
            try
            {
                using var big = IconExtractor.ExtractHighResIcon(exePath);
                if (big == null)
                {
                    // Sin recurso de ícono propio: usar el genérico de .exe.
                    var fallbackBmp = IconExtractor.ExtractDefaultExeIcon();
                    if (fallbackBmp != null)
                    {
                        var fb = fallbackBmp;
                        _ = badgeHost.DispatcherQueue.TryEnqueue(() =>
                        {
                            try
                            {
                                lock (AppIconReady) AppIconReady[exePath] = ToBitmapImageSync(fb);
                                badgeHost.Child = new WinImage
                                {
                                    Source = AppIconReady[exePath], Width = 24, Height = 24,
                                    HorizontalAlignment = HorizontalAlignment.Center,
                                    VerticalAlignment = VerticalAlignment.Center
                                };
                            }
                            catch { }
                            finally { fb.Dispose(); }
                        });
                    }
                    else
                    {
                        lock (AppIconFailed) { AppIconFailed.Add(exePath); }
                    }
                    return;
                }

                using var small = new Bitmap(28, 28);
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(big, 0, 0, 28, 28);
                }

                // Serializar el PNG en el hilo de trabajo y recién tocar la UI.
                byte[] pngBytes;
                using (var ms = new MemoryStream())
                {
                    small.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    pngBytes = ms.ToArray();
                }

                _ = badgeHost.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        using var ms = new MemoryStream(pngBytes);
                        var bi = new BitmapImage();
                        bi.SetSource(ms.AsRandomAccessStream());
                        lock (AppIconReady) AppIconReady[exePath] = bi;
                        badgeHost.Child = new WinImage
                        {
                            Source = bi, Width = 24, Height = 24,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                    }
                    catch { }
                });
            }
            catch { lock (AppIconFailed) { AppIconFailed.Add(exePath); } }
        });
    }

    /// <summary>
    /// Resuelve la ruta del ejecutable de un proceso con varios intentos:
    /// MainModule por pid → MainModule por nombre de proceso → WMI (funciona
    /// aunque el proceso esté elevado y el nuestro no, o viceversa).
    /// </summary>
    private static string? ResolveAppExePath(int pid, string processName)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited)
            {
                var m = p.MainModule?.FileName;
                if (!string.IsNullOrEmpty(m) && File.Exists(m)) return m;
            }
        }
        catch { }

        try
        {
            foreach (var p in Process.GetProcessesByName(processName))
            {
                using (p)
                {
                    var m = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(m) && File.Exists(m)) return m;
                }
            }
        }
        catch { }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ExecutablePath FROM Win32_Process WHERE ProcessId = {pid}");
            foreach (var obj in searcher.Get())
            {
                using (obj)
                {
                    var path = obj["ExecutablePath"] as string;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
                }
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Arranca el refresco en vivo de la RAM de las apps en segundo plano
    /// (cada 2 s re-lee el WorkingSet de cada proceso y actualiza el texto).
    /// </summary>
    private void StartChequeoAppsTimer()
    {
        if (_chequeoApps.Count == 0) return;
        if (_chequeoAppsTimer == null)
        {
            _chequeoAppsTimer = DispatcherQueue.CreateTimer();
            _chequeoAppsTimer.Interval = TimeSpan.FromSeconds(2);
            _chequeoAppsTimer.Tick += (s, e) => RefreshChequeoAppRam();
        }
        if (!_chequeoAppsTimer.IsRunning) _chequeoAppsTimer.Start();
    }

    private void StopChequeoAppsTimer() => _chequeoAppsTimer?.Stop();

    /// <summary>
    /// Actualiza el consumo de RAM en vivo de cada app en segundo plano. Si el
    /// proceso ya no existe (se cerró), la fila queda en "—" y deshabilitada.
    /// </summary>
    private void RefreshChequeoAppRam()
    {
        foreach (var app in _chequeoApps)
        {
            if (!app.Check.IsEnabled) continue; // ya cerrada
            try
            {
                int pid = int.Parse(app.Id);
                using var p = Process.GetProcessById(pid);
                if (p.HasExited)
                {
                    app.Size.Text = "—";
                    app.Check.IsEnabled = false;
                    continue;
                }
                app.Size.Text = FormatRam(p.WorkingSet64 / (1024.0 * 1024.0));
            }
            catch
            {
                app.Size.Text = "—";
                app.Check.IsEnabled = false;
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopChequeoAppsTimer();
        PauseDriveWatcher();
    }

    /// <summary>
    /// Pausa de bandeja (IBackgroundPausable): con la ventana oculta no hay lista que
    /// refrescar, así que el detector de unidades se apaga igual que al salir de la
    /// página. Sin esto, la query WMI seguía sondeando con la app en la bandeja.
    /// </summary>
    public void PauseBackgroundTimers() => PauseDriveWatcher();

    /// <summary>Reanudación desde bandeja: vuelve a levantar el detector de unidades.</summary>
    public void ResumeBackgroundTimers() => ResumeDriveWatcher();

    private void PauseDriveWatcher()
    {
        if (_driveWatcher == null) return;
        _driveWatcher.DriveArrived -= OnDriveArrived;
        _driveWatcher.Stop();
    }

    private void ResumeDriveWatcher()
    {
        if (_driveWatcher == null) return;
        _driveWatcher.DriveArrived -= OnDriveArrived;
        _driveWatcher.DriveArrived += OnDriveArrived;
        _driveWatcher.EnsureStarted();

        // Mientras la página estuvo fuera de foco (o la ventana en la bandeja) el detector
        // estuvo apagado: puede haber aparecido una unidad que ningún evento vio. Si la
        // lista ya estaba armada se reconstruye, conservando la selección vigente
        // (PopulateDrivePicker la restaura y no toca los resultados del escaneo).
        if (DupDrivePicker.Items.Count > 0)
            PopulateDrivePicker(DupPathBox.Text);
    }

    /// <summary>Actualiza el botón "Cerrar seleccionadas" según haya apps tildadas.</summary>
    private void ChequeoAppsCheckChanged(object sender, RoutedEventArgs e)
        => UpdateChequeoAppsButton();

    private void ChequeoStartupCheckChanged(object sender, RoutedEventArgs e)
        => UpdateChequeoStartupButton();

    private void UpdateChequeoAppsButton()
    {
        int selected = _chequeoApps.Count(c => c.Check.IsChecked == true);
        ChequeoPhaseActionButton.Content = selected > 0
            ? I18n.T("Cerrar seleccionadas ({0})", selected)
            : I18n.T("Cerrar seleccionadas");
        ChequeoPhaseActionButton.IsEnabled = selected > 0;
    }

    private void UpdateChequeoStartupButton()
    {
        int selected = _chequeoStartup.Count(c => c.Check.IsChecked == true);
        ChequeoPhaseActionButton.Content = selected > 0
            ? I18n.T("Desactivar seleccionadas ({0})", selected)
            : I18n.T("Desactivar seleccionadas");
        ChequeoPhaseActionButton.IsEnabled = selected > 0;
    }

    /// <summary>
    /// Actualiza el botón de la Fase 1 ("Limpiar") con la cantidad de elementos
    /// tildados entre navegadores y carpetas, igual que en las fases 2 y 3.
    /// </summary>
    private void UpdateChequeoCleanButton()
    {
        // Se cuentan las DOS fuentes que borra la limpieza (ver ChequeoCleanButton_Click y
        // UpdateChequeoTotalFromChecks): navegadores y carpetas del dispositivo. Contando
        // solo _chequeoItems, un análisis con las carpetas del dispositivo tildadas y sin
        // navegadores dejaba el botón "Limpiar" deshabilitado aunque hubiera elementos
        // para borrar.
        int selected = _chequeoItems.Count(c => c.Check.IsChecked == true)
                     + _custom.Count(c => c.Check.IsChecked == true);
        ChequeoPhaseActionButton.Content = selected > 0
            ? I18n.T("Limpiar ({0})", selected)
            : I18n.T("Limpiar");
        ChequeoPhaseActionButton.IsEnabled = selected > 0;
    }

    /// <summary>
    /// Muestra la vista de la fase activa y configura el botón de acción y la
    /// navegación (Anterior/Siguiente) según la fase.
    /// </summary>
    private void UpdateChequeoPhaseView()
    {
        ChequeoPhase1View.Visibility = _chequeoPhase == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChequeoPhase2View.Visibility = _chequeoPhase == 1 ? Visibility.Visible : Visibility.Collapsed;
        ChequeoPhase3View.Visibility = _chequeoPhase == 2 ? Visibility.Visible : Visibility.Collapsed;

        if (ChequeoPhaseActionButton != null)
        {
            if (_chequeoPhase == 0)
            {
                UpdateChequeoCleanButton();
            }
            else if (_chequeoPhase == 1)
                UpdateChequeoAppsButton();
            else
                UpdateChequeoStartupButton();
        }

        if (ChequeoSkipPhaseButton != null)
            ChequeoSkipPhaseButton.Visibility = Visibility.Visible;

        UpdateChequeoPhaseDots();
    }

    /// <summary>
    /// Construye el stepper de fases como una barra con marcas.
    /// Cada marca tiene un tooltip con el nombre de la fase y es clickeable para saltar.
    /// </summary>
    private void BuildChequeoPhaseDots()
    {
        // Barra de progreso con marcas: un riel fino, el tramo recorrido en acento y
        // tres pins clickeables, uno al final de cada tercio. Reemplaza los puntos + líneas.
        const double trackLeft = 5;
        const double trackTop = 10;
        const double pinGap = ChequeoPhaseTrackWidth / 3;

        var host = new Canvas { Width = ChequeoPhaseTrackWidth + trackLeft * 2, Height = 26 };

        var track = new Border
        {
            Width = ChequeoPhaseTrackWidth,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ThemeBrushes.Get("CardBorderBrush")
        };
        Canvas.SetLeft(track, trackLeft);
        Canvas.SetTop(track, trackTop);
        host.Children.Add(track);

        _chequeoPhaseFill = new Border
        {
            Width = ChequeoPhaseTrackWidth / 3,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ThemeBrushes.Get("AccentBrush")
        };
        Canvas.SetLeft(_chequeoPhaseFill, trackLeft);
        Canvas.SetTop(_chequeoPhaseFill, trackTop);
        host.Children.Add(_chequeoPhaseFill);

        for (int i = 0; i < 3; i++)
        {
            var dot = new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(4.5),
                Background = ThemeBrushes.Get("MutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            var hit = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                Child = dot
            };
            int phase = i;
            hit.Tapped += (_, _) => JumpToChequeoPhase(phase);
            ToolTipService.SetToolTip(hit,
                I18n.T("Fase {0} de {1}", i + 1, 3) + " · " + I18n.T(ChequeoPhaseNames[i]));
            Canvas.SetLeft(hit, trackLeft + (i + 1) * pinGap - 13);
            Canvas.SetTop(hit, 0);
            _chequeoPhaseDots.Add(dot);
            host.Children.Add(hit);
        }

        ChequeoPhaseDots.Children.Add(host);
    }

    /// <summary>
    /// Actualiza la barra superior: marcas alcanzadas + fase activa = acento,
    /// el resto apagado. El título muestra en qué fase estás parado.
    /// </summary>
    private void UpdateChequeoPhaseDots()
    {
        var done = ThemeBrushes.Get("AccentBrush");
        var inactive = ThemeBrushes.Get("MutedBrush");

        for (int i = 0; i < _chequeoPhaseDots.Count; i++)
        {
            bool current = i == _chequeoPhase;
            bool passed = i < _chequeoPhase;
            _chequeoPhaseDots[i].Background = current || passed ? done : inactive;
            _chequeoPhaseDots[i].Opacity = passed ? 0.55 : 1;
            _chequeoPhaseDots[i].Width = current ? 12 : 9;
            _chequeoPhaseDots[i].Height = current ? 12 : 9;
            _chequeoPhaseDots[i].CornerRadius = current ? new CornerRadius(6) : new CornerRadius(4.5);
        }
        if (_chequeoPhaseFill is not null)
            _chequeoPhaseFill.Width = (_chequeoPhase + 1) * (ChequeoPhaseTrackWidth / 3);

        if (ChequeoPhaseTitle != null)
            ChequeoPhaseTitle.Text = I18n.T("Fase {0} de {1}", _chequeoPhase + 1, 3) + " · " + I18n.T(ChequeoPhaseNames[_chequeoPhase]);
    }

    /// <summary>Salta a la fase indicada (0-2) desde el stepper de puntos.</summary>
    private void JumpToChequeoPhase(int idx)
    {
        if (idx < 0 || idx > 2 || idx == _chequeoPhase) return;
        _chequeoPhase = idx;
        UpdateChequeoPhaseView();
    }

    /// <summary>
    /// Avance de fase como consecuencia de completar una acción (limpieza,
    /// cierre de apps o desactivación de inicio). Espera un momento para que
    /// el usuario vea el mensaje de éxito, pasa a la siguiente fase que tenga
    /// contenido (salteando fases vacías) y, si no queda ninguna, vuelve al
    /// panel de inicio del Chequeo. Nunca se invoca sin haber ejecutado la
    /// acción de la fase.
    /// </summary>
    private async void ScheduleChequeoPhaseAdvance()
    {
        await Task.Delay(1600);
        // Si el usuario volvió al inicio mientras esperábamos, no avanzar.
        if (ChequeoResultsPanel.Visibility != Visibility.Visible) return;

        for (int next = _chequeoPhase + 1; next <= 2; next++)
        {
            bool hasContent = next switch
            {
                1 => ChequeoAppsSection.Visibility == Visibility.Visible,
                2 => ChequeoStartupSection.Visibility == Visibility.Visible,
                _ => false
            };
            if (hasContent)
            {
                _chequeoPhase = next;
                UpdateChequeoPhaseView();
                return;
            }
        }
        // Última fase completada: volver al inicio para un análisis nuevo.
        ResetChequeoToStart();
    }

    /// <summary>
    /// "Saltar": avanza a la siguiente fase. En la última (fase 3) vuelve a la
    /// vista inicial del Chequeo (botón Analizar + texto), para arrancar un
    /// análisis nuevo desde cero.
    /// </summary>
    private void ChequeoSkipPhaseButton_Click(object sender, RoutedEventArgs e)
    {
        // Última fase: volver al panel de inicio (botón Analizar + texto).
        if (_chequeoPhase >= 2)
        {
            ResetChequeoToStart();
            return;
        }
        _chequeoPhase++;
        UpdateChequeoPhaseView();
    }

    /// <summary>
    /// Devuelve la pestaña Chequeo al estado inicial: panel de Analizar visible,
    /// resultados y card de total ocultos, listas y temporizador limpiados.
    /// </summary>
    private void ResetChequeoToStart()
    {
        StopChequeoAppsTimer();
        _chequeoItems.Clear();
        _chequeoApps.Clear();
        _chequeoStartup.Clear();
        _chequeoPhase = 0;
        _custom.Clear();
        _customCategoryTotals.Clear();
        _customTargetCategory.Clear();

        ChequeoStartPanel.Visibility = Visibility.Visible;
        ChequeoResultsPanel.Visibility = Visibility.Collapsed;
        // La card de total NO aparece antes de analizar.
        if (ChequeoHeroCard != null) ChequeoHeroCard.Visibility = Visibility.Collapsed;
        if (ChequeoHeroDetails != null) ChequeoHeroDetails.Visibility = Visibility.Collapsed;
        ChequeoBrowserSection.Visibility = Visibility.Collapsed;
        ChequeoAppsSection.Visibility = Visibility.Collapsed;
        ChequeoStartupSection.Visibility = Visibility.Collapsed;
        ChequeoBrowsersHost?.Children.Clear();
        ChequeoAppsHost?.Children.Clear();
        CategoriesHost?.Children.Clear();
        ChequeoStartupHost?.Children.Clear();
        _chequeoFoundBytes = 0;
        if (ChequeoTotalsText != null)
            ChequeoTotalsText.Text = "—";
        if (ChequeoToCleanText != null)
            ChequeoToCleanText.Text = "—";
        if (ChequeoFeedbackText != null) ChequeoFeedbackText.Visibility = Visibility.Collapsed;
        if (ChequeoBrowserTotal != null) ChequeoBrowserTotal.Visibility = Visibility.Collapsed;
        if (ChequeoAppsTotal != null) ChequeoAppsTotal.Visibility = Visibility.Collapsed;
        if (ChequeoStartupTotal != null) ChequeoStartupTotal.Visibility = Visibility.Collapsed;
        if (ChequeoPhaseActionButton != null)
        {
            ChequeoPhaseActionButton.Content = I18n.T("Limpiar");
            ChequeoPhaseActionButton.IsEnabled = false;
        }
    }

    /// <summary>
    /// Acción de la fase activa: Limpiar (fase 1), Cerrar apps (fase 2) o
    /// Desactivar inicio (fase 3).
    /// </summary>
    private void ChequeoPhaseActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_chequeoPhase == 1) { _ = CloseSelectedBackgroundAppsAsync(); }
        else if (_chequeoPhase == 2) { _ = DisableSelectedStartupAsync(); }
        else { ChequeoCleanButton_Click(sender, e); }
    }

    /// <summary>FASE 2 · Cierra las apps en segundo plano tildadas (CloseMainWindow suave, Kill solo si no responde).</summary>
    private async Task CloseSelectedBackgroundAppsAsync()
    {
        var selected = _chequeoApps.Where(c => c.Check.IsChecked == true).ToList();
        if (selected.Count == 0 || XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = I18n.T("Cerrar aplicaciones"),
            Content = I18n.T("Se cerrarán {0} aplicaciones en segundo plano. Guardá tu trabajo antes de continuar.", selected.Count),
            PrimaryButtonText = I18n.T("Cerrar"),
            CloseButtonText = I18n.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        int closed = 0;
        foreach (var app in selected)
        {
            var originalLabel = app.Check.Content as string ?? string.Empty;
            try
            {
                int pid = int.Parse(app.Id);
                using var p = Process.GetProcessById(pid);
                if (!p.HasExited)
                {
                    if (!p.CloseMainWindow())
                        p.Kill();
                }
                closed++;
                app.Check.IsChecked = false;
                app.Check.IsEnabled = false;
                app.Check.Content = I18n.T("{0} (cerrada)", originalLabel);
            }
            catch { }
        }
        UpdateChequeoAppsButton();
        Feedback.Success(ChequeoFeedbackText, I18n.T("Aplicaciones cerradas: {0}.", closed));
        _logging.LogInfo($"[Chequeo] Fase 2: apps cerradas={closed} de {selected.Count} solicitadas.");
        if (closed > 0) ScheduleChequeoPhaseAdvance();
    }

    /// <summary>FASE 3 · Deshabilita las apps de inicio tildadas (Toggle con enable=false).</summary>
    private async Task DisableSelectedStartupAsync()
    {
        var selected = _chequeoStartup.Where(c => c.Check.IsChecked == true).ToList();
        if (selected.Count == 0 || XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = I18n.T("Desactivar inicio"),
            Content = I18n.T("Se desactivarán {0} aplicaciones de inicio. Podés volver a activarlas desde Administración de inicio.", selected.Count),
            PrimaryButtonText = I18n.T("Desactivar"),
            CloseButtonText = I18n.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        int disabled = 0;
        foreach (var entry in selected)
        {
            try
            {
                if (_startupMgr.Toggle(entry.Id, false)) disabled++;
                entry.Check.IsChecked = false;
                entry.Check.IsEnabled = false;
            }
            catch { }
        }
        UpdateChequeoStartupButton();
        Feedback.Success(ChequeoFeedbackText, I18n.T("Aplicaciones de inicio desactivadas: {0}.", disabled));
        _logging.LogInfo($"[Chequeo] Fase 3: apps de inicio desactivadas={disabled} de {selected.Count} solicitadas.");
        if (disabled > 0) ScheduleChequeoPhaseAdvance();
    }

    /// <summary>
    /// Limpia todo lo que esté tildado en las 4 secciones del Chequeo.
    /// </summary>
    private async void ChequeoCleanButton_Click(object sender, RoutedEventArgs e)
    {
        var checkedBrowsers = _chequeoItems.Where(c => c.Check.IsChecked == true).ToList();
        // Las categorías personalizadas también forman parte del chequeo: antes el total
        // las contaba pero la limpieza solo recorría los navegadores.
        var checkedCustom = _custom.Where(c => c.Check.IsChecked == true).ToList();
        int checkedCount = checkedBrowsers.Count + checkedCustom.Count;
        if (checkedCount == 0) return;

        if (XamlRoot == null) return;
        var dialogContent = I18n.T("Se limpiarán {0} elementos seleccionados. Esta acción no se puede deshacer.", checkedCount);
        if (checkedBrowsers.Any(c => c.SubItem == BrowserSubItem.Cookies))
            dialogContent += "\n" + I18n.T("Incluiste Cookies: se cerrarán las sesiones iniciadas en los sitios web.");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = I18n.T("Limpiar elementos"),
            Content = dialogContent,
            PrimaryButtonText = I18n.T("Limpiar"),
            CloseButtonText = I18n.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(false);
        _logging.LogInfo($"[Chequeo] Limpieza iniciada: {checkedCount} elemento(s) seleccionado(s).");
        Feedback.Running(ChequeoFeedbackText, "Limpiando...", persistent: true);
        var dq = DispatcherQueue;

        // Mientras se borra, el velocímetro ocupa el lugar de los resultados y
        // avanza con los elementos ya limpiados (mismo dial del arranque).
        int cleanTotal = checkedCount;
        int cleanDone = 0;
        SetChequeoCleaning(0, cleanTotal);
        long totalFreed = 0;

        try
        {
            // Agrupar: browsers por browserId, custom targets juntos.
            var browserItems = checkedBrowsers.GroupBy(c => c.BrowserId!).ToList();
            var customIds = checkedCustom.Select(c => c.Target.Id).Distinct().ToList();

            // Limpiar navegadores (uno por uno).
            foreach (var group in browserItems)
            {
                var subItems = group.Where(g => g.SubItem.HasValue).Select(g => g.SubItem!.Value).ToList();
                if (subItems.Count == 0) continue;
                var result = await _cleanup.CleanBrowserAsync(group.Key, subItems, closeIfRunning: true);
                cleanDone += subItems.Count;
                SetChequeoCleaning(cleanDone, cleanTotal);
                totalFreed += result.TotalBytes;
            }

            // Limpiar targets personalizados (sistema, caché, papelera) en tandas
            // cortas, como en Limpieza personalizada: así el velocímetro avanza
            // mientras se borra en vez de quedarse quieto.
            foreach (var chunk in customIds.Chunk(6))
            {
                var result = await _cleanup.CleanCustomAsync(chunk);
                totalFreed += result.TotalBytes;
                cleanDone += chunk.Length;
                SetChequeoCleaning(cleanDone, cleanTotal);
            }

            dq.TryEnqueue(() =>
            {
                foreach (var c in checkedBrowsers)
                {
                    c.Size.Text = "—";
                    c.Check.IsChecked = false;
                }
                foreach (var c in checkedCustom)
                {
                    c.Size.Text = "—";
                    c.Check.IsChecked = false;
                }
                ChequeoBrowserTotal.Visibility = Visibility.Collapsed;
                // "Total a limpiar" queda en 0 B solo (los checks se desmarcan arriba);
                // el resultado de la limpieza se anuncia en el texto de feedback.
                UpdateChequeoPhaseView();
                Feedback.Success(ChequeoFeedbackText, I18n.T("Limpieza completada: {0} liberados.", FormatBytes(totalFreed)));
                _logging.LogInfo($"[Chequeo] Limpieza completada: {FormatBytes(totalFreed)} liberados.");
                ScheduleChequeoPhaseAdvance();
            });
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"LimpiezaPage: limpiar chequeo: {ex.Message}");
            dq.TryEnqueue(() =>
                Feedback.Error(ChequeoFeedbackText, I18n.T("No se pudo completar la limpieza: {0}", ex.Message)));
        }
        finally
        {
            dq.TryEnqueue(() =>
            {
                // Terminó el borrado (éxito o error): el dial se retira y vuelven
                // los resultados, con el mensaje en la card de total.
                EndChequeoCleaning();
                SetBusy(true);
            });
        }
    }

    /// <summary>
    /// Construye la card de un navegador en el Chequeo (sin datos aún,
    /// solo la estructura: ícono + nombre + 3 checkboxes con tamaño).
    /// Si sigue abierto (se omitió cerrarlo), no muestra el contenido:
    /// solo un aviso amarillo "Navegador no cerrado".
    /// </summary>
    private Border BuildChequeoBrowserCard(BrowserCleanupInfo info, bool isOpen = false)
    {
        // Card interna de navegador: fondo secundario para distinguirla de la card
        // de sección que la contiene (mismo estilo en la app).
        var card = new Border
        {
            Background = ThemeBrushes.Get("CardBackgroundFillColorSecondaryBrush"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var stack = new StackPanel { Spacing = 6 };
        card.Child = stack;

        // Cabecera: ícono + nombre.
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var badgeBg = new Border
        {
            Width = 28, Height = 28,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = "\uE774", FontSize = 16,
                Foreground = ThemeBrushes.Get("AccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        EnsureBrowserIcon(info.Id, info.ProcessName, badgeBg);
        header.Children.Add(badgeBg);
        header.Children.Add(new TextBlock
        {
            Text = I18n.T(info.DisplayName),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(header);

        if (isOpen)
        {
            // Navegador que sigue abierto: no se mide ni se muestra su contenido.
            var warnRow = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                },
                ColumnSpacing = 8
            };
            warnRow.Children.Add(new TextBlock
            {
                Text = Feedback.WarningPrefix,
                FontSize = 13,
                Foreground = Feedback.WarningBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            var warnText = new TextBlock
            {
                Text = I18n.T("Navegador no cerrado"),
                FontSize = 12,
                Foreground = Feedback.WarningBrush,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(warnText, 1);
            warnRow.Children.Add(warnText);
            stack.Children.Add(warnRow);
        }
        else
        {
            // 3 filas: caché / cookies / historial.
            for (int i = 0; i < 3; i++)
            {
                var row = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                        new ColumnDefinition { Width = GridLength.Auto }
                    },
                    ColumnSpacing = 12
                };
                var subItem = (BrowserSubItem)i;

                // Cookies: borra las SESIONES INICIADAS. Se distingue con un aviso
                // al lado y viene DESMARCADA por defecto: limpiar la caché no
                // debería sacrificar los logins sin que el usuario lo decida.
                CheckBox cb;
                if (subItem == BrowserSubItem.Cookies)
                {
                    var labelPanel = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    labelPanel.Children.Add(new TextBlock
                    {
                        Text = I18n.T(BrowserItemLabels[i]),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    labelPanel.Children.Add(new FontIcon
                    {
                        Glyph = "\uE7BA",
                        FontSize = 12,
                        Foreground = Feedback.WarningBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    labelPanel.Children.Add(new TextBlock
                    {
                        Text = I18n.T("Cierra las sesiones iniciadas"),
                        FontSize = 11,
                        Foreground = Feedback.WarningBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    cb = new CheckBox { Content = labelPanel, MinHeight = 26, IsChecked = false };
                }
                else
                {
                    cb = new CheckBox { Content = I18n.T(BrowserItemLabels[i]), MinHeight = 26, IsChecked = true };
                }
                cb.Checked += OnChequeoItemCheckChanged;
                cb.Unchecked += OnChequeoItemCheckChanged;
                var size = new TextBlock
                {
                    Text = "…",
                    FontSize = 12,
                    Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    MinWidth = 64,
                    TextAlignment = TextAlignment.Right
                };
                row.Children.Add(cb);
                Grid.SetColumn(size, 1);
                row.Children.Add(size);
                stack.Children.Add(row);

                _chequeoItems.Add(new ChequeoUi
                {
                    Id = $"{info.Id}.{subItem.ToString().ToLowerInvariant()}",
                    Check = cb, Size = size,
                    BrowserId = info.Id, SubItem = subItem
                });
            }
        }

        return card;
    }

    /// <summary>
    /// Si hay navegadores abiertos, muestra un popup que pide cerrarlos antes de
    /// seguir con el análisis: cada navegador abierto aparece con su ícono real y
    /// un check para decidir si se cierra. Devuelve:
    /// - null si el usuario canceló (se aborta el análisis);
    /// - lista vacía si no había navegadores abiertos o se cerraron todos;
    /// - los navegadores que siguen abiertos (no se marcaron para cerrar).
    /// </summary>
    private static HashSet<string> GetRunningBrowserProcesses()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "brave", "opera", "opera_gx", "thorium", "vivaldi", "firefox", "librewolf", "waterfox", "yandex", "arc"
        };
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (!process.HasExited && known.Contains(process.ProcessName))
                        running.Add(process.ProcessName);
                }
                catch { }
                finally { process.Dispose(); }
            }
        }
        catch { }
        return running;
    }

    private static bool IsBrowserRunning(BrowserCleanupInfo browser, ISet<string>? runningProcesses = null)
    {
        var processNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            browser.ProcessName
        };
        if (browser.Id.Equals("opera", StringComparison.OrdinalIgnoreCase))
            processNames.Add("opera_gx");
        if (browser.Id.Equals("thorium", StringComparison.OrdinalIgnoreCase))
            processNames.Add("thorium_shell");
        if (browser.Id.Equals("vivaldi", StringComparison.OrdinalIgnoreCase))
            processNames.Add("vivaldi_crash_handler");

        if (runningProcesses != null && processNames.Any(runningProcesses.Contains))
            return true;

        try
        {
            foreach (var processName in processNames)
            {
                var processes = Process.GetProcessesByName(processName);
                try
                {
                    if (processes.Any(p =>
                    {
                        try { return !p.HasExited; }
                        catch { return false; }
                    }))
                        return true;
                }
                finally
                {
                    foreach (var process in processes) process.Dispose();
                }
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    private async Task<IReadOnlyList<BrowserCleanupInfo>?> PromptCloseRunningBrowsersAsync(IReadOnlyList<BrowserCleanupInfo> browsers, CancellationToken ct)
    {
        var running = browsers.Where(b => b.IsRunning).ToList();
        if (running.Count == 0 || XamlRoot == null) return [];

        // Contenido del diálogo: header con badge de acento + subtítulo, filas de
        // navegadores como mini-cards y contador en vivo de lo que se cerrará.
        var content = new StackPanel { Spacing = 14, MaxWidth = 440 };

        // Header: badge con ícono de globo + título + subtítulo.
        var header = new StackPanel { Spacing = 10 };
        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var iconBadge = new Border
        {
            Width = 40, Height = 40,
            CornerRadius = new CornerRadius(12),
            Background = ThemeBrushes.Get("AccentTintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = "\uE774", FontSize = 20,
                Foreground = ThemeBrushes.Get("AccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var titleBlock = new TextBlock
        {
            Text = I18n.T("Cerrá los navegadores en uso"),
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerRow.Children.Add(iconBadge);
        headerRow.Children.Add(titleBlock);
        header.Children.Add(headerRow);
        header.Children.Add(new TextBlock
        {
            Text = I18n.T("Cerrá tu navegador para continuar u omitilo."),
            FontSize = 13,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(header);

        // Filas: cada navegador abierto como mini-card con su ícono real + check.
        var rows = new StackPanel { Spacing = 8 };
        var checks = new List<CheckBox>();
        foreach (var info in running)
        {
            var card = new Border
            {
                Background = ThemeBrushes.GetSurface("CardBackgroundBrush"),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 6, 12, 6)
            };
            var row = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                },
                ColumnSpacing = 10
            };
            var badge = new Border
            {
                Width = 28, Height = 28,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new FontIcon
                {
                    Glyph = "\uE774", FontSize = 16,
                    Foreground = ThemeBrushes.Get("AccentBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            EnsureBrowserIcon(info.Id, info.ProcessName, badge);
            var cb = new CheckBox
            {
                Content = I18n.T(info.DisplayName),
                MinHeight = 28,
                IsChecked = true,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            row.Children.Add(badge);
            Grid.SetColumn(cb, 1);
            row.Children.Add(cb);
            card.Child = row;
            rows.Children.Add(card);
            checks.Add(cb);
        }
        content.Children.Add(rows);

        // Contador en vivo: qué se va a cerrar según los checks tildados.
        var countText = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap
        };
        content.Children.Add(countText);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = null,
            Content = content,
            CloseButtonText = I18n.T("Cancelar"),
            DefaultButton = ContentDialogButton.Primary,
            PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"]
        };

        // Botón mutable: si hay algún check tildado → "Cerrar y continuar";
        // si ninguno → "Continuar sin cerrar". El contador refleja lo mismo.
        void UpdatePrimaryButton()
        {
            int n = checks.Count(c => c.IsChecked == true);
            dialog.PrimaryButtonText = n > 0
                ? I18n.T("Cerrar y continuar")
                : I18n.T("Continuar sin cerrar");
            countText.Text = n == 0
                ? I18n.T("Ningún navegador se cerrará. El análisis continuará igual.")
                : n == 1
                    ? I18n.T("Se cerrará {0} navegador y continuará el análisis.", n)
                    : I18n.T("Se cerrarán {0} navegadores y continuará el análisis.", n);
        }
        foreach (var c in checks)
        {
            c.Checked += (_, _) => UpdatePrimaryButton();
            c.Unchecked += (_, _) => UpdatePrimaryButton();
        }
        UpdatePrimaryButton();

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return null; // Cancelar → aborta el análisis

        // Cerrar los navegadores tildados (cierre suave, Kill solo si no responde)
        // y devolver los que siguen abiertos (no se marcaron).
        var stillOpen = new List<BrowserCleanupInfo>();
        for (int i = 0; i < running.Count; i++)
        {
            var info = running[i];
            if (checks[i].IsChecked != true)
            {
                stillOpen.Add(info);
                continue;
            }
            try
            {
                foreach (var p in Process.GetProcessesByName(info.ProcessName))
                {
                    using (p)
                    {
                        if (!p.HasExited && !p.CloseMainWindow())
                            p.Kill(entireProcessTree: true);
                    }
                }
            }
            catch { }
        }
        return stillOpen;
    }

    /// <summary>
    /// Pone el tamaño escaneado en el TextBlock correspondiente a un ítem de navegador.
    /// </summary>
    private void SetChequeoSize(string browserId, int subItemIdx, long bytes)
    {
        var subItem = (BrowserSubItem)subItemIdx;
        foreach (var c in _chequeoItems)
        {
            if (c.BrowserId == browserId && c.SubItem == subItem)
            {
                c.Bytes = bytes;
                c.Size.Text = FormatBytes(bytes);
                return;
            }
        }
    }

    /// <summary>
    /// Refresca las dos cifras del encabezado: lo encontrado por el análisis y lo
    /// tildado (lo que realmente se liberaría al limpiar). La segunda se recalcula al
    /// terminar el análisis y cada vez que se marca o desmarca un ítem (navegadores y
    /// categorías personalizadas).
    /// </summary>
    private void UpdateChequeoTotalFromChecks()
    {
        long selected = 0;
        foreach (var c in _chequeoItems)
            if (c.Check.IsChecked == true) selected += c.Bytes;
        foreach (var c in _custom)
            if (c.Check.IsChecked == true) selected += c.Bytes;

        if (ChequeoTotalsText != null)
            ChequeoTotalsText.Text = FormatBytes(_chequeoFoundBytes);
        if (ChequeoToCleanText != null)
            ChequeoToCleanText.Text = FormatBytes(selected);
    }

    // =====================================================================
    // Limpieza personalizada
    // =====================================================================

    /// <summary>
    /// Ícono del badge de cada categoría de limpieza personalizada.
    /// </summary>
    private static string CustomCategoryGlyph(string id) => id switch
    {
        "sistema" => "\uE7C3",    // DesktopLocal: sistema
        "multimedia" => "\uE8B9", // Picture: miniaturas/imágenes
        "aplicaciones" => "\uE74C", // App: cachés de aplicaciones
        "utilidades" => "\uE81C", // History: recientes/historial
        "descargas" => "\uE896",  // Download: descargas de Windows
        "liberador" => "\uEDA2",  // HardDrive: Liberador de espacio de Windows
        "avanzado" => "\uE72E",   // Lock: bajo nivel, solo usuarios que saben
        "registro" => "\uE74D",   // Refresh/registry: limpieza del registro (HKCU)
        _ => "\uE7C3"
    };

    /// <summary>
    /// Reconstruye los grupos del panel de inicio (al cargar la página y al
    /// cambiar de idioma). Los resultados de un análisis en curso se conservan
    /// tal cual: no se vuelven a armar las cards.
    /// </summary>
    private void RebuildCustomCategories() => RebuildCustomGroupChecks();

    /// <summary>
    /// Construye los checkboxes de grupos del panel de inicio (grupo.Id → CheckBox)
    /// en dos columnas, así el panel no se estira de más en vertical:
    /// Navegadores + cada categoría de Limpieza personalizada.
    /// </summary>
    private void RebuildCustomGroupChecks()
    {
        CustomGroupChecksHost.Children.Clear();
        _customGroupChecks.Clear();

        var checks = new List<CheckBox>
        {
            BuildGroupCheck(
                BrowsersGroupId,
                "Navegadores",
                "Archivos temporales de internet, cookies e historial de los navegadores instalados.")
        };
        foreach (var category in _cleanup.GetCustomCategories())
            checks.Add(BuildGroupCheck(category.Id, category.Name, category.Description));

        for (int i = 0; i < checks.Count; i += 2)
        {
            var row = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                },
                ColumnSpacing = 12
            };
            row.Children.Add(checks[i]);
            if (i + 1 < checks.Count)
            {
                Grid.SetColumn(checks[i + 1], 1);
                row.Children.Add(checks[i + 1]);
            }
            CustomGroupChecksHost.Children.Add(row);
        }
    }

    /// <summary>Arma un checkbox de grupo con su tooltip y lo registra para poder leerlo al analizar.</summary>
    private CheckBox BuildGroupCheck(string id, string name, string description)
    {
        var cb = new CheckBox
        {
            Content = I18n.T(name),
            MinHeight = 30,
            IsChecked = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ToolTipService.SetToolTip(cb, I18n.T(description));
        _customGroupChecks[id] = cb;
        return cb;
    }

    /// <summary>
    /// Construye en CategoriesHost las cards de los grupos indicados (con sus
    /// filas individuales, desmarcables una por una).
    /// </summary>
    private void BuildCustomCategoryCards(IReadOnlyCollection<string> groupIds)
    {
        CategoriesHost.Children.Clear();
        _custom.Clear();
        _customCategoryTotals.Clear();
        _customTargetCategory.Clear();

        foreach (var category in _cleanup.GetCustomCategories())
        {
            if (!groupIds.Contains(category.Id)) continue;
            BuildCustomCategoryCard(category);
        }
    }

    /// <summary>Construye la card expandida de una categoría con sus filas individuales.</summary>
    private void BuildCustomCategoryCard(CleanupCategoryInfo category)
    {
        var card = new Border
        {
            Background = ThemeBrushes.GetSurface("CardBackgroundBrush"),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var stack = new StackPanel { Spacing = 8 };
        card.Child = stack;

        // Cabecera de categoría: badge con ícono + título + total acumulado.
        var header = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = GridLength.Auto }
            },
            ColumnSpacing = 8
        };
        var badge = new Border
        {
            Width = 26, Height = 26,
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrushes.Get("AccentTintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = CustomCategoryGlyph(category.Id),
                FontSize = 12,
                Foreground = ThemeBrushes.Get("AccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var title = new TextBlock
        {
            Text = I18n.T(category.Name),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var catTotal = new TextBlock
        {
            Text = "—",
            FontSize = 12,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(badge);
        header.Children.Add(title);
        Grid.SetColumn(title, 1);
        header.Children.Add(catTotal);
        Grid.SetColumn(catTotal, 2);
        stack.Children.Add(header);
        _customCategoryTotals[category.Id] = catTotal;

        var desc = new TextBlock
        {
            Text = I18n.T(category.Description),
            FontSize = 11.5,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        };
        stack.Children.Add(desc);

        foreach (var target in category.Targets)
        {
            var row = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = GridLength.Auto }
                },
                ColumnSpacing = 12
            };
            var cb = new CheckBox
            {
                Content = I18n.T(target.Name) + (target.AnalysisOnly ? " (" + I18n.T("solo análisis") + ")" : ""),
                MinHeight = 28,
                IsChecked = target.DefaultChecked
            };
            cb.Checked += OnChequeoItemCheckChanged;
            cb.Unchecked += OnChequeoItemCheckChanged;
            ToolTipService.SetToolTip(cb, I18n.T(target.Description));
            var size = new TextBlock
            {
                Text = "—",
                FontSize = 12,
                Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                MinWidth = 64,
                TextAlignment = TextAlignment.Right
            };
            row.Children.Add(cb);
            Grid.SetColumn(size, 1);
            row.Children.Add(size);
            stack.Children.Add(row);
            _custom.Add(new CustomUi { Target = target, Check = cb, Size = size });
            _customTargetCategory[target.Id] = category.Id;
        }

        CategoriesHost.Children.Add(card);
    }

    /// <summary>
    /// Un ítem (navegador o carpeta) se tildó o destildó: el botón "Limpiar"
    /// de la Fase 1 refleja cuántos elementos se van a borrar.
    /// </summary>
    private void OnChequeoItemCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_chequeoPhase == 0) UpdateChequeoCleanButton();
        UpdateChequeoTotalFromChecks();
    }

    // =====================================================================
    // Buscador de duplicados
    // =====================================================================

    private CancellationTokenSource? _dupCts;

    /// <summary>
    /// Llena el ComboBox con todas las unidades del sistema (fijas, extraíbles, red)
    /// como se ven en "Este equipo" del Explorador de Windows.
    /// <paramref name="selectDrive"/>: raíz de la unidad a seleccionar (ej: "E:\"
    /// cuando se la enchufa en caliente); si es null se restaura la selección actual
    /// y, si nunca hubo, queda C: por defecto.
    /// </summary>
    private void PopulateDrivePicker(string? selectDrive = null)
    {
        // Recordar qué había elegido el usuario para restaurarlo tras el refresco
        // (puede ser una unidad o una carpeta elegida con "Examinar carpeta...").
        string? previousPath = selectDrive;
        if (previousPath == null && !string.IsNullOrWhiteSpace(DupPathBox.Text))
            previousPath = DupPathBox.Text;

        DupDrivePicker.Items.Clear();
        bool selected = false;

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                // Omitir CD-ROM / DVD (no se pueden escanear).
                if (drive.DriveType == DriveType.CDRom) continue;

                string label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? I18n.T("Disco local")
                    : drive.VolumeLabel;
                string type = drive.DriveType switch
                {
                    DriveType.Fixed => "",                // no hace falta aclarar
                    DriveType.Removable => " (USB)",
                    DriveType.Network => I18n.T(" (Red)"),
                    _ => ""
                };
                string free = I18n.T("{0} libre", FormatBytes(drive.AvailableFreeSpace));

                // Formato: "C: (Windows) — 120 GB libre"
                string display = drive.DriveType == DriveType.Fixed
                    ? $"{drive.Name} ({label}) — {free}"
                    : $"{drive.Name} {label}{type} — {free}";

                DupDrivePicker.Items.Add(display);

                // Restaurar la selección si esta unidad es la que estaba elegida
                // (o la que acaba de enchufarse).
                var root = drive.RootDirectory.FullName;
                if (!selected && previousPath != null &&
                    string.Equals(root, previousPath.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    DupDrivePicker.SelectedIndex = DupDrivePicker.Items.Count - 1;
                    DupPathBox.Text = root;
                    selected = true;
                }
            }
        }
        catch { /* sin permisos para enumerar unidades */ }

        // La carpeta previa era personalizada (no una unidad): mostrarla como ítem
        // temporal, igual que hace el flujo de "Examinar carpeta...".
        if (!selected && previousPath != null && Directory.Exists(previousPath))
        {
            int idx = DupDrivePicker.Items.Count; // antes de "Examinar carpeta..."
            DupDrivePicker.Items.Insert(idx, $"📂  {previousPath}");
            DupDrivePicker.SelectedIndex = idx;
            DupPathBox.Text = previousPath;
            selected = true;
        }

        // Sin nada que restaurar (primera vez): C: por defecto.
        if (!selected)
        {
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.IsReady && drive.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                    {
                        for (int i = 0; i < DupDrivePicker.Items.Count; i++)
                        {
                            if (((string)DupDrivePicker.Items[i]).StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                            {
                                DupDrivePicker.SelectedIndex = i;
                                DupPathBox.Text = drive.RootDirectory.FullName;
                                break;
                            }
                        }
                        break;
                    }
                }
            }
            catch { }
        }

        // Ítem especial: "Examinar carpeta..." (abre el diálogo nativo).
        DupDrivePicker.Items.Add($"📂  {I18n.T("Examinar carpeta...")}");
    }

    /// <summary>
    /// Se enchufó una unidad nueva (pendrive / disco externo): refrescar la lista
    /// de unidades del buscador de duplicados dejando la nueva seleccionada.
    /// El evento llega desde un thread de WMI, así que se marshalea al hilo de UI.
    /// </summary>
    private void OnDriveArrived(string driveRoot)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                // Por si llegó un evento viejo o duplicado: la unidad tiene que seguir.
                if (!Directory.Exists(driveRoot)) return;

                PopulateDrivePicker(driveRoot);
                Feedback.Info(DupFeedbackText, I18n.T("Nueva unidad detectada: {0}", driveRoot), persistent: true);
                _logging.LogInfo($"LimpiezaPage: unidad nueva detectada ({driveRoot}), lista actualizada.");
            }
            catch { }
        });
    }

    /// <summary>
    /// Al seleccionar un elemento del ComboBox: si es un disco, guarda su raíz;
    /// si es "Examinar carpeta...", abre el diálogo nativo de Windows.
    /// </summary>
    private async void DupDrivePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DupDrivePicker.SelectedIndex < 0) return;

        var selected = DupDrivePicker.SelectedItem as string;
        if (selected == null) return;

        // ¿Es el ítem "Examinar carpeta..."? (comparado traducido: el ítem se
        // agrega con I18n.T en PopulateDrivePicker).
        if (selected.Contains(I18n.T("Examinar carpeta...")))
        {
            // Restaurar selección anterior para que el ComboBox no quede en blanco.
            _ = DispatcherQueue.TryEnqueue(async () =>
            {
                await Task.Delay(50); // dejar que se cierre el dropdown
                var path = BrowseForFolder(
                    I18n.T("Elegí una carpeta para buscar duplicados"),
                    DupPathBox.Text);
                if (!string.IsNullOrEmpty(path))
                {
                    DupPathBox.Text = path;
                    // Mostrar la ruta en el ComboBox como ítem temporal.
                    string display = $"📂  {path}";
                    // Reemplazar el último ítem (Examinar carpeta...) manteniéndolo al final.
                    int last = DupDrivePicker.Items.Count - 1;
                    DupDrivePicker.Items.Insert(last, display);
                    DupDrivePicker.SelectedIndex = last;
                }
                else
                {
                    // Volver al ítem anterior si hay.
                    if (DupDrivePicker.Items.Count > 1)
                        DupDrivePicker.SelectedIndex = DupDrivePicker.Items.Count - 2;
                }
            });
            return;
        }

        // Es un disco: extraer la raíz del texto (ej: "C:\\").
        try
        {
            var root = selected.Split(' ')[0]; // "C:"
            if (root.EndsWith(":"))
            {
                root += "\\";
                if (Directory.Exists(root))
                    DupPathBox.Text = root;
            }
        }
        catch { }
    }

    /// <summary>
    /// Abre el diálogo nativo de Windows para elegir una carpeta.
    /// FileOpenPicker de WinRT no funciona en apps elevadas (admin),
    /// así que se usa FolderBrowserDialog de WinForms.
    /// </summary>
    private string? BrowseForFolder(string description, string? initialPath = null)
    {
        try
        {
            using var dlg = new WinForms.FolderBrowserDialog
            {
                Description = description,
                SelectedPath = !string.IsNullOrWhiteSpace(initialPath) ? initialPath :
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ShowNewFolderButton = false
            };
            if (App.MainWindowInstance != null)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
                var owner = WinForms.NativeWindow.FromHandle(hwnd);
                if (dlg.ShowDialog(owner) == WinForms.DialogResult.OK)
                    return dlg.SelectedPath;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Cancela el análisis del Chequeo en curso.</summary>
    private void ChequeoCancelButton_Click(object sender, RoutedEventArgs e)
        => _chequeoCts?.Cancel();

    /// <summary>Cancela el escaneo de duplicados en curso.</summary>
    private void DupCancelButton_Click(object sender, RoutedEventArgs e)
        => _dupCts?.Cancel();

    private async void DupScanButton_Click(object sender, RoutedEventArgs e)
    {
        var dir = DupPathBox.Text;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            Feedback.Warning(DupFeedbackText, "Elegí una carpeta válida antes de escanear.");
            return;
        }

        _dupCts?.Cancel();
        _dupCts = new CancellationTokenSource();
        var ct = _dupCts.Token;
        var sw = Stopwatch.StartNew();

        DupScanButton.IsEnabled = false;
        DupDeleteButton.IsEnabled = false;
        ResetDupResults();
        DupProgressPanel.Visibility = Visibility.Visible;
        DupRing.Progress = 0;
        DupProgressText.Text = I18n.T("Enumerando archivos...");
        DupFeedbackText.Visibility = Visibility.Collapsed;

        try
        {
            var progress = new Progress<(double Percent, string Path)>(p =>
            {
                _ = DispatcherQueue.TryEnqueue(() =>
                {
                    if (!string.IsNullOrEmpty(p.Path))
                        DupProgressText.Text = p.Path;
                    if (p.Percent > 0)
                        DupRing.Progress = p.Percent;
                });
            });

            var result = await _dupFinder.ScanAsync([dir], progress, ct);

            sw.Stop();
            // Volcar el resultado completo al log de desarrollo (app.log solo se
            // escribe si "Logs de desarrollo" está activado en Configuración).
            LogDupScanResult(dir, result, sw.Elapsed);

            DupProgressPanel.Visibility = Visibility.Collapsed;

            if (result.Groups.Count == 0)
            {
                Feedback.Success(DupFeedbackText, "No se encontraron archivos duplicados en esta carpeta.");
                return;
            }

            BuildDupResults(result);
            DupResultsCard.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            DupProgressPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            DupProgressPanel.Visibility = Visibility.Collapsed;
            Feedback.Error(DupFeedbackText, I18n.T("Error al escanear: {0}", ex.Message));
        }
        finally
        {
            DupScanButton.IsEnabled = true;
            UpdateDupDeleteEnabled();
        }
    }

    // ===== Estado de los resultados del buscador de duplicados =====
    // Un grupo renderizado: su card + las casillas de las copias marcables
    // (todas menos la original). El borrado y el refresco de totales trabajan
    // sobre este estado, NO recorriendo el árbol visual.
    private sealed class DupGroupVm
    {
        public required Border Card { get; init; }
        public required long LengthPerFile { get; init; }
        public required List<(string Path, CheckBox Check)> Copies { get; init; }
    }

    private const int DupRenderBatch = 40;   // grupos por tanda para no saturar la UI

    private DuplicateScanResult? _dupResult;                          // resultado completo del último escaneo
    private readonly List<DuplicateGroup> _dupPendingGroups = new();  // aún sin renderizar
    private readonly List<DupGroupVm> _dupGroupUis = new();           // ya renderizados

    /// <summary>
    /// Deja el panel de resultados en cero (nuevo escaneo o fin de todo).
    /// </summary>
    private void ResetDupResults()
    {
        _dupResult = null;
        _dupPendingGroups.Clear();
        _dupGroupUis.Clear();
        DupGroupsHost.Children.Clear();
        DupShowMoreButton.Visibility = Visibility.Collapsed;
        DupResultsCard.Visibility = Visibility.Collapsed;
    }

    private void BuildDupResults(DuplicateScanResult result)
    {
        ResetDupResults();
        if (result.Groups.Count == 0) return;

        _dupResult = result;
        _dupPendingGroups.AddRange(result.Groups);
        DupResultsCard.Visibility = Visibility.Visible;
        RenderNextDupBatch();
    }

    /// <summary>
    /// Renderiza la próxima tanda de grupos pendientes (de a 40) y refresca
    /// el resumen. Así resultados enormes no saturan la UI de entrada.
    /// </summary>
    private void RenderNextDupBatch()
    {
        if (_dupResult == null) return;

        int take = Math.Min(DupRenderBatch, _dupPendingGroups.Count);
        for (int i = 0; i < take; i++)
        {
            var vm = BuildDupGroup(_dupPendingGroups[i]);
            _dupGroupUis.Add(vm);
            DupGroupsHost.Children.Add(vm.Card);
        }
        _dupPendingGroups.RemoveRange(0, take);

        DupShowMoreButton.Visibility = _dupPendingGroups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateDupTotals();
    }

    private void DupShowMoreButton_Click(object sender, RoutedEventArgs e) => RenderNextDupBatch();

    /// <summary>
    /// Recalcula resumen y totales a partir de lo que QUEDA
    /// (renderizado + pendiente), así refleja los borrados hechos.
    /// </summary>
    private void UpdateDupTotals()
    {
        if (_dupResult == null) return;

        long bytes = 0;
        int files = 0;
        foreach (var g in _dupPendingGroups)
        {
            bytes += g.Length * (g.Files.Count - 1);
            files += g.Files.Count - 1;
        }
        foreach (var vm in _dupGroupUis)
        {
            bytes += vm.LengthPerFile * vm.Copies.Count;
            files += vm.Copies.Count;
        }

        int totalGroups = _dupGroupUis.Count + _dupPendingGroups.Count;
        string summary = I18n.T("{0} grupos de duplicados encontrados", totalGroups);
        if (_dupPendingGroups.Count > 0)
            summary += I18n.T(" · mostrando {0}", _dupGroupUis.Count);
        DupSummaryText.Text = summary;
        DupDetailText.Text = I18n.T("{0} archivos duplicados · {1} que podés liberar", files, FormatBytes(bytes));
    }

    /// <summary>
    /// Vuelca el resultado del escaneo de duplicados al log de desarrollo.
    /// LoggingService solo escribe a app.log cuando el ajuste "Logs de desarrollo"
    /// está activado; igualmente el detalle se acota a los primeros 100 grupos
    /// para no inflar el archivo en escaneos enormes.
    /// </summary>
    private void LogDupScanResult(string dir, DuplicateScanResult result, TimeSpan elapsed)
    {
        _logging.LogDebug(
            $"[Duplicados] Escaneo completado | carpeta={dir} | archivos escaneados={result.FilesScanned}" +
            $" | grupos={result.Groups.Count} | duplicados={result.TotalDuplicateFiles}" +
            $" | espacio liberable={FormatBytes(result.TotalDuplicateBytes)}" +
            $" | duración={elapsed.TotalMilliseconds:F0} ms");

        const int maxGruposEnLog = 100;
        foreach (var g in result.Groups.Take(maxGruposEnLog))
        {
            var paths = string.Join(" | ", g.Files.Select(f => f.FullPath));
            _logging.LogDebug(
                $"[Duplicados] Grupo {g.Hash[..Math.Min(12, g.Hash.Length)]}…" +
                $" ({g.Files.Count} copias, {FormatBytes(g.Length)} c/u): {paths}");
        }
        if (result.Groups.Count > maxGruposEnLog)
            _logging.LogDebug($"[Duplicados] …{result.Groups.Count - maxGruposEnLog} grupos más omitidos del log.");
    }

    private DupGroupVm BuildDupGroup(DuplicateGroup group)
    {
        var fileName = "";
        try { fileName = Path.GetFileName(group.Files[0].FullPath); } catch { }

        var stack = new StackPanel { Spacing = 6 };

        // Cabecera del grupo: badge con la cantidad de copias + nombre + tamaño por archivo.
        var header = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = GridLength.Auto }
            },
            ColumnSpacing = 8
        };
        var badge = new Border
        {
            Background = ThemeBrushes.Get("AccentTintBrush"),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "×" + group.Files.Count,
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeBrushes.Get("AccentBrush")
            }
        };
        header.Children.Add(badge);
        var nameTb = new TextBlock
        {
            Text = fileName,
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(nameTb, 1);
        header.Children.Add(nameTb);
        var sizeTb = new TextBlock
        {
            Text = I18n.T("{0} c/u", FormatBytes(group.Length)),
            FontSize = 11.5,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right
        };
        Grid.SetColumn(sizeTb, 2);
        header.Children.Add(sizeTb);
        stack.Children.Add(header);

        // La primera copia es la original: se conserva siempre (no es borrable).
        var original = BuildDupFileRow(
            group.Files[0].FullPath, group.Length, isOriginal: true, check: null);
        stack.Children.Add(original);

        // Las demás copias van con checkbox (marcadas por defecto para borrar).
        var copies = new List<(string Path, CheckBox Check)>();
        for (int i = 1; i < group.Files.Count; i++)
        {
            var cb = new CheckBox { IsChecked = true, Tag = group.Files[i].FullPath, MinHeight = 22 };
            cb.Checked += (_, _) => UpdateDupDeleteEnabled();
            cb.Unchecked += (_, _) => UpdateDupDeleteEnabled();
            copies.Add((group.Files[i].FullPath, cb));
            stack.Children.Add(BuildDupFileRow(group.Files[i].FullPath, group.Length, isOriginal: false, cb));
        }

        var card = new Border
        {
            Background = ThemeBrushes.GetSurface("CardBackgroundBrush"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Child = stack
        };
        return new DupGroupVm { Card = card, LengthPerFile = group.Length, Copies = copies };
    }

    /// <summary>
    /// Fila de archivo de un grupo de duplicados. La copia ORIGINAL (isOriginal) no
    /// tiene checkbox —nunca se borra— y se marca con un tilde + etiqueta "Original";
    /// las demás llevan checkbox y se tildan por defecto para borrar.
    /// </summary>
    private static Grid BuildDupFileRow(string path, long length, bool isOriginal, CheckBox? check)
    {
        var row = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = GridLength.Auto }
            },
            ColumnSpacing = 6
        };

        if (isOriginal)
        {
            var icon = new FontIcon
            {
                Glyph = "\uE73E", // Marca de verificación
                FontSize = 12,
                Foreground = ThemeBrushes.Get("AccentBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(icon);
            row.Tag = "original";
            var label = new TextBlock
            {
                Text = I18n.T("Original"),
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeBrushes.Get("AccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
        }
        else
        {
            row.Children.Add(check ?? new CheckBox { IsChecked = true, MinHeight = 22 });
            var label = new TextBlock
            {
                Text = path,
                FontSize = 11,
                Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
        }

        var size = new TextBlock
        {
            Text = FormatBytes(length),
            FontSize = 11,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 56,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(size, 2);
        row.Children.Add(size);
        return row;
    }

    /// <summary>
    /// Habilita el botón de borrado según haya copias marcadas y muestra cuántas
    /// están seleccionadas (el conteo va dentro del propio botón del hero).
    /// </summary>
    private void UpdateDupDeleteEnabled()
    {
        int selected = 0;
        foreach (var vm in _dupGroupUis)
            foreach (var (_, check) in vm.Copies)
                if (check.IsChecked == true)
                    selected++;

        DupDeleteButton.Content = selected > 0
            ? I18n.T("Borrar seleccionados ({0})", selected)
            : I18n.T("Borrar seleccionados");
        DupDeleteButton.IsEnabled = selected > 0;
    }

    private void SaveDupRecycleSetting()
    {
        if (_settings == null) return;
        _settings.Set("duplicates.recycleBin", DupRecycleToggle.IsChecked == true);
        _settings.Save();
        _logging.LogDebug($"[Duplicados] Papelera de reciclaje: {DupRecycleToggle.IsChecked == true}");
    }

    private async void DupDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var toDelete = new List<string>();
        foreach (var vm in _dupGroupUis)
            foreach (var (_, check) in vm.Copies)
                if (check.IsChecked == true)
                    toDelete.Add((string)check.Tag!);

        if (toDelete.Count == 0 || XamlRoot == null) return;

        bool toRecycleBin = DupRecycleToggle.IsChecked == true;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = I18n.T("Borrar duplicados"),
            Content = toRecycleBin
                ? I18n.T("¿Enviar {0} archivos a la papelera de reciclaje?", toDelete.Count)
                : I18n.T("¿Borrar {0} archivos permanentemente? Esta acción no se puede deshacer.", toDelete.Count),
            PrimaryButtonText = I18n.T("Limpiar"),
            CloseButtonText = I18n.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        DupDeleteButton.IsEnabled = false;
        try
        {
            // El servicio devuelve SOLO las rutas efectivamente borradas:
            // así la lista refleja la realidad sin necesidad de re-escanear.
            var deletedList = await _dupFinder.DeleteAsync(toDelete, toRecycleBin);
            var deletedSet = new HashSet<string>(deletedList, StringComparer.OrdinalIgnoreCase);

            foreach (var vm in _dupGroupUis.ToList())
            {
                var sp = vm.Card.Child as StackPanel;
                for (int ci = vm.Copies.Count - 1; ci >= 0; ci--)
                {
                    var (path, check) = vm.Copies[ci];
                    if (!deletedSet.Contains(path)) continue;

                    vm.Copies.RemoveAt(ci);
                    if (sp != null && check.Parent is Grid row) sp.Children.Remove(row);
                }

                // Sin copias marcables: quedó solo el original, el grupo se va.
                if (vm.Copies.Count == 0)
                {
                    DupGroupsHost.Children.Remove(vm.Card);
                    _dupGroupUis.Remove(vm);
                }
            }

            int fallados = toDelete.Count - deletedList.Count;
            string msg = I18n.T(
                toRecycleBin ? "{0} archivos enviados a la papelera." : "{0} archivos borrados.", deletedList.Count);
            if (fallados > 0)
                Feedback.Warning(DupFeedbackText,
                    msg + " " + I18n.T("{0} no se pudieron borrar (en uso o sin permisos).", fallados));
            else
                Feedback.Success(DupFeedbackText, msg);

            if (_dupGroupUis.Count == 0 && _dupPendingGroups.Count == 0)
            {
                ResetDupResults();
            }
            else
            {
                UpdateDupTotals();
                UpdateDupDeleteEnabled();
            }

            _logging.LogDebug(
                $"[Duplicados] Borrado: {deletedList.Count}/{toDelete.Count} OK " +
                $"({(toRecycleBin ? "papelera" : "permanente")}, fallados={fallados}).");
        }
        catch (Exception ex)
        {
            Feedback.Error(DupFeedbackText, I18n.T("No se pudo completar el borrado: {0}", ex.Message));
        }
    }
    // =====================================================================
    // Helpers de UI
    // =====================================================================

    /// <summary>
    /// Progreso del análisis del Chequeo. El velocímetro escribe solo el % del
    /// centro a partir de <c>Progress</c>; acá solo se le pasa la fracción.
    /// </summary>
    private void UpdateChequeoProgress(int percentage, string message)
    {
        ChequeoRing.Progress = Math.Clamp(percentage, 0, 100) / 100.0;
        ChequeoProgressText.Text = message;
    }

    /// <summary>
    /// Estado "Limpiando…" del Chequeo: el velocímetro ocupa el lugar de los
    /// resultados y avanza con los elementos ya limpiados (<paramref name="doneUnits"/>
    /// sobre <paramref name="totalUnits"/>) usando el mismo dial del arranque.
    /// No se puede cancelar a mitad del borrado, así que oculta el botón Cancelar.
    /// </summary>
    private void SetChequeoCleaning(int doneUnits, int totalUnits)
    {
        if (ChequeoProgressPanel.Visibility != Visibility.Visible)
        {
            ChequeoHeroCard.Visibility = Visibility.Collapsed;
            ChequeoResultsPanel.Visibility = Visibility.Collapsed;
            ChequeoCancelButton.Visibility = Visibility.Collapsed;
            ChequeoProgressPanel.Visibility = Visibility.Visible;
        }
        ChequeoRing.Progress = totalUnits > 0 ? Math.Clamp((double)doneUnits / totalUnits, 0, 1) : 0;
        ChequeoProgressText.Text = I18n.T("Limpiando...");
    }

    /// <summary>
    /// Vuelve de "Limpiando…" a la vista de resultados del Chequeo (mismo estado
    /// del que salió: no rearma secciones ni totales).
    /// </summary>
    private void EndChequeoCleaning()
    {
        ChequeoProgressPanel.Visibility = Visibility.Collapsed;
        ChequeoRing.Progress = 0;
        ChequeoCancelButton.Visibility = Visibility.Visible;
        ChequeoHeroCard.Visibility = Visibility.Visible;
        ChequeoResultsPanel.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Deshabilita/habilita los botones de acción durante una operación.
    /// restore=false (operación en curso) → deshabilitados;
    /// restore=true (operación terminada) → habilitados de nuevo.
    /// </summary>
    private void SetBusy(bool restore)
    {
        ChequeoAnalyzeButton.IsEnabled = restore;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB";
    }
}
