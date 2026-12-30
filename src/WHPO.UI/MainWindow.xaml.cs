using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using WHPO.Core.Services;
using WHPO.Core.Services.Interfaces;
using WHPO_UI.Components;
using WHPO_UI.Controls;
using WHPO_UI.Services;
using WHPO_UI.Views.Pages;
using WinFormsApp = System.Windows.Forms.Application;
using DrawingImage = System.Drawing.Image;
using WinUIApp = Microsoft.UI.Xaml.Application;
using WinButton = Microsoft.UI.Xaml.Controls.Button;
using WinBrush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using WinControl = Microsoft.UI.Xaml.Controls.Control;
using WinFontWeights = Microsoft.UI.Text.FontWeights;
using WinHorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment;
using WinOrientation = Microsoft.UI.Xaml.Controls.Orientation;

namespace WHPO_UI;

public sealed partial class MainWindow : Window
{
    private readonly INavigationService _navigationService;
    private readonly ILoggingService _loggingService;
    private readonly ISettingsService _settingsService;
    private readonly ISystemInfoService _systemInfoService;
    private readonly IMemoryService _memoryService;
    private readonly INetworkService _networkService;
    private readonly IProcessService _processService;
    private readonly IInstalledGamesService _installedGamesService;
    private readonly IGameBoostService? _gameBoostService;
    private readonly IAppUpdateService _appUpdateService;
    private readonly ComponentRegistry _componentRegistry;

    // Último chequeo de actualizaciones (para el botón del navbar) y si ya se lanzó.
    private AppUpdateInfo? _latestUpdate;
    private bool _updateCheckStarted;

    private NotifyIcon? _notifyIcon;
    private ContextMenuStrip? _trayMenu;
    private DispatcherQueueTimer? _trayTooltipTimer;

    // ===== Re-traducción diferida de la página actual =====
    // Una página sigue armando contenido después de navegar (sondeos del sistema,
    // listas, cards de ventiladores) y ese contenido nace DESPUÉS del recorrido del
    // momento. Antes quedaba en español hasta que el usuario cambiaba de idioma en
    // la misma vista. Acá se vuelve a pasar el recorrido mientras la página siga
    // produciendo texto nuevo, y se corta solo cuando se queda quieta.
    private DispatcherQueueTimer? _translateTimer;
    private int _translatePassesLeft;
    private int _translateQuietPasses;
    private const int TranslatePassIntervalMs = 500;
    private const int TranslateMaxPasses = 60;    // 30 s de contenido asincrónico
    private const int TranslateQuietPasses = 16;  // se corta tras 8 s sin novedades
    private PerformanceCounter? _cpuCounter;
    private PerformanceCounter? _gpuCounter;
    private bool _centeredOnFirstActivation;

    /// <summary>
    /// Indica si la ventana principal está visible (no oculta en bandeja).
    /// Las páginas lo usan para pausar sus timers de fondo y ahorrar CPU/RAM.
    /// </summary>
    public bool IsWindowVisible { get; private set; } = true;

    public MainWindow()
    {
        InitializeComponent();

        // Versión de la app al lado del nombre en la barra de título, en el mismo Run-line
        // que "WinForge" (ver el comentario del XAML): el espacio que separa ambos textos
        // lo pone este string, no el marcado. Sale del ensamblado (el mismo
        // AppUpdateService.CurrentVersionDisplay()), así que no hay un número escrito a
        // mano que se olvide de actualizar al publicar, y en las builds en desarrollo
        // muestra la versión adelantada respecto de la última release publicada.
        // Incluye el sufijo de pre-release: la 0.7.5 beta se ve "0.7.5-beta".
        AppVersionRun.Text = " " + AppUpdateService.CurrentVersionDisplay();

        // Obtener servicios desde DI
        _navigationService = App.Services.GetRequiredService<INavigationService>();
        _loggingService = App.Services.GetRequiredService<ILoggingService>();
        _settingsService = App.Services.GetRequiredService<ISettingsService>();
        _systemInfoService = App.Services.GetRequiredService<ISystemInfoService>();
        _memoryService = App.Services.GetRequiredService<IMemoryService>();
        _networkService = App.Services.GetRequiredService<INetworkService>();
        _processService = App.Services.GetRequiredService<IProcessService>();
        _installedGamesService = App.Services.GetRequiredService<IInstalledGamesService>();
        _gameBoostService = App.Services.GetService<IGameBoostService>();
        _appUpdateService = App.Services.GetRequiredService<IAppUpdateService>();
        _componentRegistry = App.Services.GetRequiredService<ComponentRegistry>();

        // ⏱ Tiempos de arranque: este constructor corre con el hilo de UI tomado, así que
        // cada tramo de acá es tiempo en el que el splash no repinta ni se puede arrastrar.
        // Las marcas son baratas y solo se ven con "logs de desarrollo" prendido.
        var startupWatch = Stopwatch.StartNew();
        void MarkStartup(string what) => _loggingService.LogInfo($"[arranque] {what} +{startupWatch.ElapsedMilliseconds} ms");
        MarkStartup("servicios resueltos");

        // El overlay nunca se restaura automáticamente al iniciar. Solo se activa
        // desde su página cuando el usuario lo solicita explícitamente.
        _settingsService.Set("overlay.enabled", false);
        _settingsService.Save();

        // Configurar ThemeApplier con esta ventana
        var themeApplier = App.Services.GetRequiredService<IThemeApplier>();
        if (themeApplier is ThemeApplier ta)
        {
            ta.SetMainWindow(this);
        }

        // Traducciones: cargar el idioma guardado ANTES de navegar a la primera
        // página (el recorrido del árbol se hace al navegar).
        I18n.Initialize(_settingsService);

        // Bitácora de traducciones: deja asentada la copia, el idioma, las claves y
        // los packs de esta corrida (%LocalAppData%\WHPO\i18n.log). Sin esto, un
        // reporte de "quedó en español" no decía ni qué exe se había abierto.
        I18nDiagnostics.RecordStartup(
            Environment.ProcessPath ?? "(desconocido)",
            I18n.Current,
            Translations.KeyCount,
            Translations.SourceHash,
            I18n.Languages,
            code => LanguagePacks.Record(code)?.Version);

        // Caché de páginas: por defecto el Frame guarda solo 10 y las descarta en
        // cuanto se supera el cupo. Con las páginas core y los componentes hay más,
        // así que se amplía para no reconstruirlas al volver.
        ContentFrame.CacheSize = 40;
        ContentFrame.Navigated += OnFrameNavigated;
        I18n.LanguageChanged += OnLanguageChanged;
        // El botón de idiomas vive en el PaneHeader (misma fila que el botón de
        // achicar el navbar, al extremo derecho del panel): el template del control
        // lo oculta solo cuando el panel queda compacto (achicado).
        Flags.EnsureGenerated();
        ApplyLanguageButton();

        // Configurar NavigationView
        NavigationViewControl.SelectedItem = NavigationViewControl.MenuItems[0];
        NavigationViewControl.ItemInvoked += NavigationViewControl_ItemInvoked;
        // Navbar resizable con el mouse (separador sobre el borde derecho del panel).
        SetupNavResizing();

        // Efecto "reveal" al pasar el mouse: halo con el acento que sigue al cursor
        // en los ítems del navbar y en las cards del contenido. Se instala UNA vez
        // acá: los handlers descubren por captura el ítem/card bajo el puntero y
        // activan el efecto por demanda (cubre navbar dinámico del Workshop y cards
        // creadas en código, sin tocar cada página).
        RevealEffect.AttachNavbar(NavigationViewControl);
        RevealEffect.AttachCards(ContentFrame);

#if DEBUG
        // Traza del detector del halo, solo en builds de desarrollo: al cruzar de elemento deja
        // en app.log el host elegido o el motivo del rechazo, así un halo que no aparece se
        // diagnostica leyendo el log en vez de inspeccionar el árbol visual a mano.
        RevealEffect.Trace = msg => _loggingService.LogInfo(msg);
#endif

        // Configurar NavigationService con el Frame
        if (_navigationService is NavigationService ns)
        {
            ns.SetFrame(new NavigationFrameAdapter(ContentFrame));
            ns.RegisterPage("sistema", typeof(SistemaPage));
            ns.RegisterPage("red", typeof(RedPage));
            ns.RegisterPage("tcp", typeof(TcpPage));
            ns.RegisterPage("nucleos", typeof(NucleosPage));
            ns.RegisterPage("procesos", typeof(GestionarProcesosPage));
            ns.RegisterPage("optimizaciones", typeof(OptimizacionesPage));
            ns.RegisterPage("debloat", typeof(DebloatPage));
            ns.RegisterPage("herramientas", typeof(HerramientasPage));
            ns.RegisterPage("panelwindows", typeof(PanelWindowsPage));
            ns.RegisterPage("reparacion", typeof(ReparacionPage));
            ns.RegisterPage("actualizaciones", typeof(ActualizacionesPage));
            ns.RegisterPage("arranque", typeof(AdministracionInicioPage));
            ns.RegisterPage("guia", typeof(GuiaPage));
            ns.RegisterPage("configuracion", typeof(ConfiguracionPage));
            ns.RegisterPage("workshop", typeof(WorkshopPage));
        }
        MarkStartup("paginas del navbar registradas");

        // Navbar dinámico: insertar las pestañas de los componentes no-core del
        // registro (built-ins y componentes descargados del Workshop) después del
        // ítem Workshop. Debe correr ANTES de ApplyInstallerTabSelection /
        // ApplyNavigationVisibility / AttachNavItemMenus / TranslateNavbar.
        IntegrateComponentNavbar();
        MarkStartup("navbar de componentes integrado");
        _componentRegistry.Changed += () => DispatcherQueue.TryEnqueue(RefreshComponentNavItems);
        // Al desinstalar el componente en pantalla (desde el Workshop o desde el menú ⋮
        // de su pestaña), la vista activa sigue siendo funcional aunque la pestaña ya
        // no exista. Este handler la manda a una página válida ANTES de reconciliar el
        // navbar (ver CloseUninstalledComponentPage).
        _componentRegistry.Removed += id => DispatcherQueue.TryEnqueue(() => CloseUninstalledComponentPage(id));

        // Aplicar la selección de pestañas hecha en el instalador (una sola vez).
        ApplyInstallerTabSelection();
        MarkStartup("pestañas del instalador aplicadas");

        // Aplicar la visibilidad de apartados según la instalación de cada componente.
        ApplyNavigationVisibility();
        MarkStartup("visibilidad del navbar aplicada");

        // Botón "⋮" al extremo derecho de cada pestaña: menú con "Desinstalar" (y
        // "Ir al Workshop" si el componente no está instalado). Se agrega ANTES de
        // TranslateNavbar para capturar el texto fuente en español del XAML.
        AttachNavItemMenus();
        MarkStartup("menus de pestaña adjuntos");

        // Navegar directamente a la página de Sistema (sin título de cabecera).
        // Debe ser sincrónico, dentro del constructor: así la ventana se abre CON
        // contenido. Difiriendo esto al dispatcher, la ventana se activaba con el
        // ContentFrame vacío y se veía en negro hasta que cargaba la página.
        _navigationService.NavigateTo("sistema");
        NavigationViewControl.SelectedItem = NavigationViewControl.MenuItems[0];
        MarkStartup("pagina Sistema navegada");

        // Traducir el navbar iterando MenuItems (lógico, sin depender de que el
        // template visual esté realizado): el recorrido del árbol visual con
        // VisualTreeHelper no garantiza llegar a los ítems del NavigationView,
        // que se realizan de forma perezosa — por eso el navbar no cambiaba de
        // idioma. Los ítems del XAML conservan el texto español como fuente y acá
        // se captura y se traduce al idioma guardado.
        TranslateNavbar();
        MarkStartup("navbar traducido");
        StartNavLedTimer();

        // Barra de título PROPIA, más alta que la nativa. Se engancha acá, temprano en el
        // constructor: si se hace más tarde, Windows muestra primero la barra nativa y
        // después la esconde (parpadeo al abrir).
        SetupCustomTitleBar();
        MarkStartup("barra de titulo propia");

        // Apariencia del usuario (pestaña Apariencia de Configuración): acá solo se
        // ENGANGHA la ventana. Los ajustes se aplican cuando el tema
        // queda aplicado (ThemeApplier avisa a PanelAppearance), y no antes: en este punto
        // del arranque la paleta del tema todavía no se escribió en los diccionarios
        // (ThemeService.Initialize corre después de crear la ventana), así que aplicarla
        // acá tomaba los colores del diccionario base como "de fábrica" y después los
        // pintaba encima del tema elegido — el bug por el que el tema con fondo propio
        // quedaba en colores planos y al volver a 0 % no se recuperaba.
        PanelAppearance.Attach(this);

        // La capa del fondo desenfocado (ver PanelBlurLayer): necesita el árbol de la ventana para
        // medir los paneles y el elemento del XAML donde recortarlos.
        if (Content is Microsoft.UI.Xaml.FrameworkElement blurRoot)
            PanelBlurLayer.Attach(blurRoot, PanelBlurLayerCanvas);

        MarkStartup("apariencia enganchada");

        // Configurar minimize to tray
        this.Closed += MainWindow_Closed;

        // Interceptar botón cerrar (X) para minimizar a bandeja si está activado
        this.AppWindow.Closing += AppWindow_Closing;

        // El recorte de la franja superior se recalcula al cambiar el tamaño: la región se
        // expresa en píxeles y hay que rehacerla en cada resize (y al maximizar/restaurar).
        this.SizeChanged += (_, _) => ApplyWindowFrameTreatment();

        // Garantizar la restauración/centrado en la primera activación: aplicar la
        // posición antes de Activate puede ser ignorado por Windows, y con el
        // evento queda seguro. (Misma posición que la del constructor: no salta.)
        this.Activated += (_, args) =>
        {
            // El tratamiento del marco se re-aplica en CADA cambio de activación —también
            // al desactivarse—: el cambio de estado recrea el marco y DWM pierde el color
            // de borde fundido.
            ApplyWindowFrameTreatment();

            // El alto real lo termina de aplicar el sistema al activarse la ventana: acá se
            // reconcilia con el de la barra propia (ver AlignTitleBarHeight).
            if (args.WindowActivationState != WindowActivationState.Deactivated) AlignTitleBarHeight();

            if (!_centeredOnFirstActivation && args.WindowActivationState != WindowActivationState.Deactivated)
            {
                _centeredOnFirstActivation = true;
                RestoreOrCenterWindow();
                TranslateNavbar();
            }
        };

        // Barra de título acorde al tema (negra en oscuro, blanca en claro) + icono de WinForge
        try
        {
            var appWindow = GetAppWindow();
            if (appWindow != null)
            {
                var themeService = App.Services.GetRequiredService<IThemeService>();
                ApplyTitleBarTheme(themeService);
                themeService.ThemeChanged += (s, t) => ApplyTitleBarTheme(themeService);

                var winForgeIconPath = GetWinForgeIcoPath();
                if (winForgeIconPath != null)
                    appWindow.SetIcon(winForgeIconPath);

                // Guardar posición/tamaño al mover o redimensionar (debounced).
                InitWindowPositionTracking();

                // OJO: el tamaño/posición se aplica SOLO en el evento Activated (arriba).
                // Aplicarlo aquí (antes de Activate) es el camino poco confiable de
                // MoveAndResize de WinAppSDK y puede dejar la ventana en un tamaño
                // mínimo espurio (el "cuadradito chiquito" al abrir).
            }
        }
        catch { }

        // El tray icon (NotifyIcon de WinForms) y las métricas se inicializan DIFERIDOS
        // para que la ventana aparezca al instante: su creación es costosa la primera vez.
        DispatcherQueue.TryEnqueue(() =>
        {
            // SetupTrayIcon ya invoca UpdateTrayStatus internamente.
            SetupTrayIcon();

            // El botón minimizar oculta a la bandeja cuando la opción está activa
            // (mantiene la petición de resolución del temporizador; minimizada en la
            // barra, Windows 11 la baja a 1 ms).
            try
            {
                _minimizeSubclassHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                InstallMinimizeToTrayHook();
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"Hook minimizar a bandeja: {ex.Message}");
            }

            // Reaplicar lo que el usuario dejó iniciado en la sesión anterior
            // (resolución del temporizador, limpieza automática de memoria y curvas
            // de ventilador aplicadas).
            _ = ApplyAutoStartFeaturesAsync();

            // Vigilante del hilo de UI: si la interfaz deja de responder, queda en el log.
            StartUiWatchdog();

            // Pre-calentar el sensor de temperatura (carga el driver de LHM en segundo
            // plano) para que la pestaña Núcleos muestre la temperatura enseguida.
            _ = Task.Run(() => { try { _systemInfoService.GetCpuTemperature(); } catch { } });
        });

        _loggingService.LogInfo($"[arranque] MainWindow inicializada: {startupWatch.ElapsedMilliseconds} ms en total");
    }

    private void SetupTrayIcon()
    {
        try
        {
            _notifyIcon = new NotifyIcon
            {
                Icon = CreateWinForgeIcon() ?? SystemIcons.Application,
                Visible = true,
                Text = "WinForge"
            };

            _notifyIcon.DoubleClick += (s, e) => ShowWindow();
            // Un clic izquierdo solo en el icono de la bandeja también abre la ventana
            // (antes solo respondía el doble clic). El derecho sigue abriendo el menú.
            _notifyIcon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) ShowWindow();
            };

            // Tooltip estático: con métricas apagadas el ícono no sondea hardware.
            UpdateTrayStatus();

            // Menú contextual de la bandeja: renderer oscuro propio (el color table del
            // sistema usa el tema claro → hover blanco + texto blanco ilegible), esquinas
            // redondeadas vía DWM (Win11), emojis a la izquierda de cada botón y buen
            // margen. Se reconstruye en cada apertura (Opening) para que la lista de
            // favoritos esté siempre al día.
            var contextMenu = new ContextMenuStrip
            {
                // OJO: RenderMode NO se puede setear a 'Custom' directamente (WinForms lanza
                // NotSupportedException); se asigna el Renderer abajo y eso lo pone en Custom.
                // El emoji va como Image en la columna de imagen; el texto se centra en
                // vertical con el override OnRenderItemText del DarkMenuRenderer (el layout
                // nativo con Image deja el texto pegado arriba).
                ShowImageMargin = true,
                ShowCheckMargin = false,
                Font = new Font("Segoe UI", 10F),
                BackColor = Color.FromArgb(24, 24, 24),
                ForeColor = Color.White,
                Padding = new Padding(6),
                // Columna de imagen más ancha (30 px): los emojis/íconos quedan con
                // más aire horizontal. Los bitmaps se generan de 30×20 con el glifo
                // centrado, así no se estiran.
                ImageScalingSize = new Size(30, 20),
                AutoClose = true,
                Margin = new Padding(0)
            };

            contextMenu.Renderer = new DarkMenuRenderer();
            contextMenu.HandleCreated += (s, e) => ApplyRoundedMenuCorners(contextMenu.Handle);
            // Esperar los nombres/íconos de los favoritos antes de armar el menú:
            // si no, la primera apertura muestra los nombres crudos del exe
            // ("Hemingway" en vez de "SMITE 2"). Después de la primera vez la caché
            // de juegos ya está cargada y el refresco es instantáneo.
            // El menú se arma SIN esperar nada: si Opening queda async y espera al
            // refresco de favoritos, el menú se muestra primero con el tamaño viejo y
            // después, al reconstruirse, Windows lo recoloca: el primer clic derecho
            // de la sesión aparecía separado del mouse. El refresco sigue en segundo
            // plano y se aplica en la próxima apertura.
            contextMenu.Opening += (s, e) =>
            {
                BuildTrayMenu(contextMenu);
                _ = RefreshTrayFavNamesAsync();
            };
            BuildTrayMenu(contextMenu);

            // Primera lectura de favoritos ya mismo: si no, el primer clic derecho de la
            // sesión mostraría el menú armado antes de tener los datos (todavía con los
            // favoritos huérfanos) y recién se corregiría al abrirlo otra vez. No
            // bloquea: la lectura de juegos sale de la caché en memoria o en disco y, si
            // no hay caché, se suma al escaneo de arranque que ya está en curso.
            _ = RefreshTrayFavNamesAsync();

            // El menú lo abre NotifyIcon (así se cierra solo al clickear afuera, como
            // cualquier menú de Windows). Para que la primera apertura no quede
            // separada del mouse, el menú se "calienta" una vez fuera de pantalla al
            // arrancar: el primer Show crea el handle y ajusta escala/tamaño, y Windows
            // lo recolocaba unos píxeles solo esa vez.
            _notifyIcon.ContextMenuStrip = contextMenu;
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    contextMenu.Show(-32000, -32000);
                    contextMenu.Close();
                }
                catch { }
            });
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error configurando tray icon", ex);
        }
    }

    // ===== Menú contextual de la bandeja =====

    /// <summary>
    /// Arma el menú completo de la bandeja. Se llama al crear el menú y en cada
    /// apertura (evento Opening) para que los favoritos estén siempre al día.
    /// </summary>
    private void BuildTrayMenu(ContextMenuStrip menu)
    {
        menu.Items.Clear();

        // Sistema: abre la app en la pestaña Sistema.
        menu.Items.Add(MakeTrayItem(EmojiGlyph(0x1F5A5, 0xFE0F), I18n.T("Sistema"), (s, e) =>
        {
            _navigationService.NavigateTo("sistema");
            ShowWindow();
        }));

        menu.Items.Add(new ToolStripSeparator());

        // Limpiar cache en RAM: purga la lista standby (memoria en caché).
        menu.Items.Add(MakeTrayItem(EmojiGlyph(0x1F9F9), I18n.T("Limpiar Cache en Ram"), async (s, e) =>
        {
            try { await _memoryService.CleanStandbyListAsync(); }
            catch (Exception ex) { _loggingService.LogWarning($"Bandeja: limpiar cache en RAM: {ex.Message}"); }
        }));

        menu.Items.Add(new ToolStripSeparator());

        // Biblioteca de juegos: abre la app en la pestaña de la biblioteca (como Sistema).
        menu.Items.Add(MakeTrayItem(EmojiGlyph(0x1F3AE), I18n.T("Biblioteca"), (s, e) =>
        {
            _navigationService.NavigateTo("procesos");
            ShowWindow();
        }));

        // Modo rendimiento: el MISMO switch de la biblioteca (gameboost.enabled),
        // para activarlo o desactivarlo sin abrir la ventana. Va inmediatamente
        // debajo de la biblioteca, sin separador: son las dos acciones de juego.
        // El menú se reconstruye en cada apertura, así que el texto siempre refleja
        // el estado real, incluso si se cambió desde la UI. Al desactivar con una
        // partida activa, el servicio restaura servicios y prioridades como siempre.
        if (_gameBoostService != null)
        {
            var boostService = _gameBoostService;
            bool boostEnabled = boostService.IsEnabled;
            menu.Items.Add(MakeTrayItem(
                EmojiGlyph(0x26A1, 0xFE0F),
                $"{I18n.T("Modo rendimiento")} · {I18n.T(boostEnabled ? "Activado" : "Desactivado")}",
                (s, e) =>
                {
                    bool enabled = !boostService.IsEnabled;
                    boostService.SetEnabled(enabled);
                    _loggingService.LogInfo($"Bandeja: Modo rendimiento {(enabled ? "activado" : "desactivado")}.");
                }));
        }

        menu.Items.Add(new ToolStripSeparator());

        // Juegos favoritos (ya refrescados por el evento Opening antes de armar el menú).
        // Cinturón y tirantes: el servicio ya limpia las entradas vacías, pero filtrar
        // acá también para que ninguna entrada sin exe llegue al menú (sería un ítem
        // sin nombre ni ícono).
        // Un favorito sólo entra al menú si hoy corresponde a algo real: un juego que
        // la biblioteca sigue detectando, una entrada manual o un proceso corriendo.
        // Un favorito huérfano (el juego se desinstaló y en settings quedó sólo el
        // nombre del exe) no tiene tarjeta en la biblioteca ni forma de desmarcarse, y
        // en la bandeja aparecía como un "juego" inventado: el nombre crudo del
        // ejecutable con el emoji de joystick (ej. UAGame, el exe de Unreal de un
        // juego de Steam ya desinstalado). No se borra de settings: si el juego
        // vuelve, el favorito vuelve con él.
        var manualExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (manualExe, _, _) in _processService.GetManualEntries())
                if (!string.IsNullOrWhiteSpace(manualExe)) manualExes.Add(manualExe);
        }
        catch { }

        var favorites = new List<string>();
        foreach (var exe in _processService.GetFavorites())
        {
            if (string.IsNullOrWhiteSpace(exe)) continue;
            if (!_trayFavoritesReady || IsTrayFavoriteResolvable(exe, manualExes))
                favorites.Add(exe);
            else
                LogHiddenTrayFavorite(exe);
        }
        if (favorites.Count == 0)
        {
            var none = MakeTrayItem(EmojiGlyph(0x2B50), I18n.T("Sin juegos favoritos"), null);
            none.Enabled = false;
            none.ForeColor = Color.FromArgb(140, 140, 140);
            menu.Items.Add(none);
        }
        else
        {
            foreach (var exe in favorites)
            {
                string label = _favNames.TryGetValue(exe, out var n) && !string.IsNullOrEmpty(n)
                    ? n
                    : string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(exe))
                        ? I18n.T("Juego desconocido")
                        : Path.GetFileNameWithoutExtension(exe);
                // Ícono: primero el del exe REAL del juego (ya resuelto saltándose
                // stubs/instaladores/crash handlers), después el banner oficial
                // cacheado por la biblioteca y, si no, emoji. La resolución del exe
                // es la que evita los logos genéricos (Fall Guys → RunFallGuys.exe,
                // Phasmophobia → Phasmophobia.exe); el banner es solo respaldo.
                // Si el exe resuelto es el lanzador del anti-cheat (Bodycam.exe,
                // firmado por EAC), el ícono es el de EAC: se usa el del binario real
                // del juego para el ícono. Lanzar sigue usando _favPaths.
                var iconPath = _favPaths.TryGetValue(exe, out var p)
                    ? GameExeResolver.ResolveIconExePath(p,
                        _favGames.TryGetValue(exe, out var iconGame) ? iconGame.InstallPath : null)
                    : null;
                var img = iconPath != null && File.Exists(iconPath)
                    ? FavIconImage(iconPath)
                    : _favBanners.TryGetValue(exe, out var b) && File.Exists(b)
                        ? FavBannerImage(b)
                        : EmojiGlyph(0x1F3AE);
                string favExe = exe;
                menu.Items.Add(MakeTrayItem(img, label, async (s, e) => await LaunchFavoriteFromTrayAsync(favExe)));
            }
        }

        menu.Items.Add(new ToolStripSeparator());

        // Configuración (engranaje nítido de Segoe MDL2, el mismo del XAML de la app).
        menu.Items.Add(MakeTrayItem(EmojiGlyph(0xE713, null, "Segoe MDL2 Assets", 15f), I18n.T("Configuración"), (s, e) =>
        {
            _navigationService.NavigateTo("configuracion");
            ShowWindow();
        }));

        menu.Items.Add(new ToolStripSeparator());

        // Salir (ícono de encendido/apagado ⏻).
        menu.Items.Add(MakeTrayItem(EmojiGlyph(0x23FB, 0xFE0F), I18n.T("Salir"), (s, e) =>
        {
            // Salir tiene que recorrer el cierre REAL de la ventana: ahí App.OnWindowClosed
            // restaura WLAN, GameBoost, ventiladores, sensores y el mutex. Application.Exit
            // corta el bucle de mensajes y puede saltearse ese cierre; Close() con
            // _forceClosePending pasa por AppWindow_Closing sin volver a la bandeja.
            // Se encola para no destruir el menú contextual dentro de su propio clic.
            if (!DispatcherQueue.TryEnqueue(ExitFromTray))
                ExitFromTray();
        }));
    }

    /// <summary>
    /// Lanza un juego favorito desde el menú de la bandeja con la misma lógica que
    /// el botón "Iniciar" de la biblioteca (GameLauncher). Sin registro en la caché
    /// de la biblioteca (entrada manual o caché vieja) se lanza el exe resuelto
    /// directamente.
    /// </summary>
    private async Task LaunchFavoriteFromTrayAsync(string exe)
    {
        try
        {
            if (!_favGames.TryGetValue(exe, out var game))
            {
                // Entrada manual o caché vieja: lanzar el exe resuelto directamente.
                string? direct = _favPaths.TryGetValue(exe, out var p) ? p : null;
                if (string.IsNullOrEmpty(direct))
                {
                    _loggingService.LogWarning($"Bandeja: no se pudo lanzar {exe} — ejecutable no encontrado.");
                    return;
                }
                // La carpeta del exe permite que la sesión de lanzamiento reconozca
                // el proceso real aunque el juego tenga un launcher y el proceso
                // nazca con otro nombre (entrada manual o caché vieja sin InstallPath).
                await GameLauncher.LaunchGameAsync(_gameBoostService, _processService, _loggingService,
                    direct, "", null, Path.GetDirectoryName(direct), exe, null, TrayLaunchStatus);
                return;
            }

            // Mismo armado de parámetros que la biblioteca (ver BuildGameCard).
            string? exePath = _favPaths.TryGetValue(exe, out var pp) ? pp : null;
            bool steam = game.Launcher == "Steam" && !string.IsNullOrEmpty(game.AppId);
            bool riot = game.Launcher == "Riot" && !string.IsNullOrEmpty(game.AppId);
            string? blizzardCode = game.Launcher == "Blizzard"
                ? (string.IsNullOrEmpty(game.AppId) ? GameLauncher.GetBlizzardProductCode(exe) : game.AppId)
                : null;

            string launchFile, launchArgs;
            if (steam)
            {
                launchFile = $"steam://rungameid/{game.AppId}";
                launchArgs = "";
            }
            else if (game.Launcher == "Epic" && !string.IsNullOrEmpty(game.EpicAppName))
            {
                // URI canónica (namespace + catalogItemId + AppName): la forma corta
                // que usa solo el AppName ya no la aceptan las versiones nuevas del
                // launcher y el juego no abría.
                launchFile = GameLauncher.BuildEpicLaunchUri(game.ArtNamespace, game.AppId, game.EpicAppName);
                launchArgs = "";
            }
            else if (game.Launcher == "Xbox" && !string.IsNullOrEmpty(game.AppId))
            {
                launchFile = $"shell:AppsFolder\\{game.AppId}";
                launchArgs = "";
            }
            else if (game.Launcher == "Ubisoft" && !string.IsNullOrEmpty(game.AppId))
            {
                launchFile = $"uplay://launch/{game.AppId}/0";
                launchArgs = "";
            }
            else if (game.Launcher == "Amazon" && !string.IsNullOrEmpty(game.AppId))
            {
                launchFile = $"amazon-games://play/{game.AppId}";
                launchArgs = "";
            }
            else if (game.Launcher == "EA")
            {
                // EA app: se pide por origin2 con el contentID del instalador; sin
                // él se cae al exe directo (el launcher hace el handshake).
                var offerIds = GameLauncher.FindEaOfferIds(game.InstallPath);
                launchFile = offerIds != null
                    ? $"origin2://game/launch/?offerIds={offerIds}"
                    : exePath ?? "";
                launchArgs = "";
            }
            else if (game.Launcher == "Rockstar")
            {
                // Rockstar no tiene URI de título: el stub Play<Juego>.exe es el
                // acceso oficial y levanta el launcher.
                launchFile = GameLauncher.FindRockstarPlayStub(game.InstallPath) ?? exePath ?? "";
                launchArgs = "";
            }
            else if (riot)
            {
                launchFile = GameLauncher.FindRiotLauncher() ?? "";
                launchArgs = $"--launch-product={game.AppId} --launch-patchline=live";
            }
            else
            {
                launchFile = exePath ?? "";
                launchArgs = "";
            }

            await GameLauncher.LaunchGameAsync(_gameBoostService, _processService, _loggingService,
                launchFile, launchArgs, blizzardCode, game.InstallPath, exe, game.Launcher, TrayLaunchStatus);
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Bandeja: lanzar {exe}: {ex.Message}");
        }
    }

    /// <summary>Estado del lanzamiento desde la bandeja: sin UI, solo log.</summary>
    private void TrayLaunchStatus(string message, LaunchStatusKind kind)
    {
        if (kind == LaunchStatusKind.Hide || string.IsNullOrEmpty(message)) return;
        _loggingService.LogInfo($"Bandeja: {message}");
    }

    private static ToolStripMenuItem MakeTrayItem(DrawingImage? image, string text, EventHandler? onClick)
    {
        var item = new ToolStripMenuItem(text)
        {
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Regular),
            Padding = new Padding(14, 4, 18, 4),
            Margin = new Padding(0),
            AutoSize = true,
            Image = image,
            ImageAlign = ContentAlignment.MiddleLeft,
            TextAlign = ContentAlignment.MiddleLeft
        };
        if (onClick != null) item.Click += onClick;
        return item;
    }

    // Emojis renderizados a bitmap (GDI+ pinta emoji en color; el TextRenderer de
    // WinForms los pinta monocromo). Se cachean: una sola vez por glifo.
    // Para íconos monocromos de la app (ej. el engranaje E713 de Segoe MDL2) se
    // puede pasar otra fuente: quedan mucho más nítidos que el emoji de tuerca.
    private static readonly Dictionary<string, DrawingImage> _emojiCache = new();
    private static DrawingImage EmojiGlyph(int codepoint, int? variation = null,
        string fontName = "Segoe UI Emoji", float fontSize = 12f)
    {
        string s = char.ConvertFromUtf32(codepoint)
            + (variation.HasValue ? char.ConvertFromUtf32(variation.Value) : "");
        string key = fontName + "|" + fontSize + "|" + s;
        if (_emojiCache.TryGetValue(key, out var cached)) return cached;

        var bmp = new Bitmap(30, 20);
        using (var g = Graphics.FromImage(bmp))
        {
            using var font = new Font(fontName, fontSize);
            g.DrawString(s, font, Brushes.White, new RectangleF(0, -1, 30, 22),
                new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        }
        _emojiCache[key] = bmp;
        return bmp;
    }

    // Ícono del exe de un juego favorito (extraído una vez y cacheado). Se dibuja
    // 16×16 centrado en la misma caja de 30×20 que los emojis. Si falla, cae al
    // emoji de juego.
    private static readonly Dictionary<string, DrawingImage> _favIconCache = new(StringComparer.OrdinalIgnoreCase);
    private static DrawingImage FavIconImage(string exePath)
    {
        if (_favIconCache.TryGetValue(exePath, out var cached)) return cached;
        DrawingImage result = EmojiGlyph(0x1F3AE);
        try
        {
            // Ícono propio del juego (.ico de la carpeta): los juegos viejos suelen
            // tenerlo aunque el exe no traiga recurso de ícono (o solo 16/32 px).
            Bitmap? iconBmp = null;
            var local = IconExtractor.FindConfidentLocalIcon(exePath);
            if (local != null)
            {
                using var ico = new System.Drawing.Icon(local);
                iconBmp = ico.ToBitmap();
            }
            else
            {
                using var ico = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                iconBmp = ico?.ToBitmap();
            }
            if (iconBmp != null)
            {
                var bmp = new Bitmap(30, 20);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    using (iconBmp)
                        g.DrawImage(iconBmp, (30 - 20) / 2f, (20 - 20) / 2f, 20, 20);
                }
                result = bmp;
            }
        }
        catch { }
        _favIconCache[exePath] = result;
        return result;
    }

    // Nombres legibles de los favoritos (exe → nombre del juego), ruta del exe
    // (exe → ruta completa, para extraer el ícono) y banner oficial (exe → archivo
    // de banner ya cacheado por la biblioteca), desde la caché de la biblioteca.
    // Fallback del nombre: exe sin extensión.
    private readonly Dictionary<string, string> _favNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _favPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _favBanners = new(StringComparer.OrdinalIgnoreCase);
    // exe → juego instalado (para lanzar desde la bandeja con la misma lógica que la biblioteca).
    private readonly Dictionary<string, InstalledGame> _favGames = new(StringComparer.OrdinalIgnoreCase);

    // Los datos de favoritos ya se leyeron al menos una vez en esta sesión. Mientras
    // sea false el menú no filtra: sin datos frescos no se puede distinguir un
    // favorito real de uno huérfano, y ocultar todo sería peor que mostrar de más.
    private bool _trayFavoritesReady;

    // Favoritos ocultos ya avisados en el log (una línea por exe y sesión).
    private readonly HashSet<string> _hiddenTrayFavorites = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Ruta del banner ya descargado por la biblioteca (misma caché en disco):
    /// Steam/Battle.net → {appId}.jpg, Epic → epic-{ns}-{id}.jpg. Si la biblioteca
    /// todavía no lo descargó, devuelve null (se cae al ícono del exe).
    /// </summary>
    private static string? GetCachedBannerPath(InstalledGame g)
    {
        try
        {
            string dir = GestionarProcesosPage.BannerCacheDir;
            if (string.IsNullOrEmpty(g.AppId)) return null;
            if (!string.IsNullOrEmpty(g.BannerUrl))
            {
                var f = Path.Combine(dir, g.AppId + ".jpg");
                return File.Exists(f) ? f : null;
            }
            if (string.Equals(g.Launcher, "Epic", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(g.ArtNamespace))
            {
                var f = Path.Combine(dir, $"epic-{g.ArtNamespace}-{g.AppId}.jpg");
                return File.Exists(f) ? f : null;
            }
        }
        catch { }
        return null;
    }

    // Banner del juego renderizado a ícono de bandeja: recorte cuadrado del centro
    // (los banners son 16:9 y el logo va al centro) escalado a 20×20 en la misma
    // caja de 30×20 que los emojis/íconos. Cacheado por archivo.
    private static readonly Dictionary<string, DrawingImage> _favBannerCache = new(StringComparer.OrdinalIgnoreCase);
    private static DrawingImage FavBannerImage(string bannerFile)
    {
        if (_favBannerCache.TryGetValue(bannerFile, out var cached)) return cached;
        DrawingImage result = EmojiGlyph(0x1F3AE);
        try
        {
            using var src = DrawingImage.FromFile(bannerFile);
            int side = Math.Min(src.Width, src.Height);
            int x = (src.Width - side) / 2;
            int y = (src.Height - side) / 2;
            var bmp = new Bitmap(30, 20);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(src,
                    new RectangleF((30 - 20) / 2f, 0, 20, 20),
                    new RectangleF(x, y, side, side),
                    GraphicsUnit.Pixel);
            }
            result = bmp;
        }
        catch { }
        _favBannerCache[bannerFile] = result;
        return result;
    }

    private async Task RefreshTrayFavNamesAsync()
    {
        try
        {
            var games = await _installedGamesService.GetInstalledGamesAsync();
            // Se reconstruye todo desde cero: si no, un juego desinstalado conserva su
            // nombre, su ruta y su banner, y la bandeja seguiría "resolviendo" un
            // favorito que ya no existe.
            _favGames.Clear();
            _favNames.Clear();
            _favPaths.Clear();
            _favBanners.Clear();
            foreach (var g in games)
            {
                if (string.IsNullOrEmpty(g.ExeFileName)) continue;
                _favGames[g.ExeFileName] = g;
                if (!string.IsNullOrEmpty(g.Name)) _favNames[g.ExeFileName] = g.Name;
                if (string.IsNullOrEmpty(g.InstallPath)) continue;

                // Ícono del exe REAL del juego, no del stub de anti-cheat/consola
                // (ej. start_protected_game.exe de EAC → Hemingway-Win64-Shipping.exe;
                // vconsole2.exe de CS2 → cs2.exe). Se prefiere el exe CONOCIDO de la
                // biblioteca (el que inicia la app) siempre que NO sea un stub, y
                // FindBestGameExePath queda solo como respaldo: antes se elegía
                // SIEMPRE el más grande de la carpeta y en BlueStacks 5 ganaba
                // BlueStacksAI.exe (32,56 MB vs 32,52 MB de HD-Player.exe),
                // mostrando el ícono de otro ejecutable en vez del que arranca la app.
                var known = FindExePath(g.InstallPath, g.ExeFileName);
                var p = known != null && !GameExeResolver.IsStubExe(known)
                    ? known
                    : (GameExeResolver.FindBestGameExePath(g.InstallPath) ?? known);
                if (p != null) _favPaths[g.ExeFileName] = p;

                // Banner oficial para el ícono de bandeja (si ya está cacheado).
                var banner = GetCachedBannerPath(g);
                if (banner != null) _favBanners[g.ExeFileName] = banner;

                // Alias: los favoritos guardados con el nombre del stub (antes de los
                // fixes globales, o si la caché aún no se re-escaneó) siguen mostrando
                // el nombre y el ícono correctos.
                foreach (var stub in GameExeResolver.FindStubExePaths(g.InstallPath))
                {
                    var stubName = Path.GetFileName(stub);
                    if (string.IsNullOrEmpty(stubName)) continue;
                    if (!_favNames.ContainsKey(stubName) && !string.IsNullOrEmpty(g.Name))
                        _favNames[stubName] = g.Name;
                    if (!_favPaths.ContainsKey(stubName) && p != null)
                        _favPaths[stubName] = p;
                    if (!_favGames.ContainsKey(stubName))
                        _favGames[stubName] = g;
                }
            }

            // Entradas manuales: también aportan ruta.
            try
            {
                foreach (var (exe, _, installPath) in _processService.GetManualEntries())
                {
                    if (string.IsNullOrEmpty(exe)) continue;
                    if (!string.IsNullOrEmpty(installPath))
                    {
                        var p = FindExePath(installPath, exe);
                        if (p != null) _favPaths[exe] = p;
                    }
                    else if (File.Exists(exe))
                        _favPaths[Path.GetFileName(exe)] = exe;
                }
            }
            catch { }

            // Recién acá los datos están completos. Si la lectura de juegos falló antes
            // (excepción en GetInstalledGamesAsync), el flag queda como estaba y el menú
            // sigue mostrando los favoritos sin filtrar.
            _trayFavoritesReady = true;
        }
        catch { }
    }

    /// <summary>
    /// ¿Este favorito corresponde hoy a algo real? Sí cuando:
    ///  - la biblioteca sigue detectando el juego (incluye los alias de stubs);
    ///  - está en la lista manual, o
    ///  - su exe está resuelto en disco, o el proceso está corriendo ahora.
    /// Si nada de eso se cumple, es un favorito huérfano: el juego ya no está y en
    /// settings quedó sólo el nombre del ejecutable.
    /// </summary>
    private bool IsTrayFavoriteResolvable(string exe, HashSet<string> manualExes)
    {
        if (_favGames.ContainsKey(exe)) return true;
        if (manualExes.Contains(exe)) return true;
        if (_favPaths.TryGetValue(exe, out var path)
            && !string.IsNullOrWhiteSpace(path) && File.Exists(path)) return true;
        try
        {
            var name = Path.GetFileNameWithoutExtension(exe);
            if (!string.IsNullOrEmpty(name) && GameLauncher.IsProcessRunning(name)) return true;
        }
        catch { }
        return false;
    }

    private void LogHiddenTrayFavorite(string exe)
    {
        if (!_hiddenTrayFavorites.Add(exe)) return;
        _loggingService.LogInfo($"Bandeja: {exe} no se muestra como favorito — no está instalado, no es una entrada manual y no está corriendo.");
    }

    /// <summary>
    /// Busca el exe real del juego: primero directo en la carpeta de instalación y,
    /// si no, recursivo hasta 4 niveles (los exes modernos van anidados, ej.
    /// CS2\game\bin\win64\cs2.exe). Misma lógica que la biblioteca de juegos.
    /// </summary>
    private static string? FindExePath(string installPath, string exeFileName)
    {
        if (string.IsNullOrEmpty(installPath) || string.IsNullOrEmpty(exeFileName)) return null;
        string direct = Path.Combine(installPath, exeFileName);
        if (File.Exists(direct)) return direct;
        try
        {
            int budget = 800;
            return FindFileInTree(installPath, exeFileName, 0, ref budget);
        }
        catch { return null; }
    }

    private static string? FindFileInTree(string dir, string fileName, int depth, ref int budget)
    {
        if (depth > 4 || budget <= 0) return null;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, fileName, SearchOption.TopDirectoryOnly))
            {
                if (budget-- <= 0) return null;
                return f;
            }
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                if (budget-- <= 0) return null;
                var r = FindFileInTree(d, fileName, depth + 1, ref budget);
                if (r != null) return r;
            }
        }
        catch { }
        return null;
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Reinicio de tema: cerrar DE VERDAD aunque "minimize to tray" esté activo.
        // El flag se consume en la misma pasada (el usuario podría cancelar el
        // cierre después de haberlo pedido).
        if (_forceClosePending)
        {
            _forceClosePending = false;
        }
        else
        {
            var minimizeToTray = _settingsService.Get("window.minimizeToTray", true);
            if (minimizeToTray)
            {
                args.Cancel = true; // Cancelar el cierre
                HideWindow(); // Ocultar a bandeja
            }
        }
    }

    // Reinicio real pendiente: el próximo cierre de la ventana no va a la bandeja.
    private bool _forceClosePending;

    /// <summary>
    /// Salida pedida desde la bandeja: cierra la ventana principal por el mismo camino
    /// que el cierre real (AppWindow_Closing → Window.Closed), no con Application.Exit(),
    /// para que App.OnWindowClosed restaure WLAN, GameBoost, ventiladores y sensores.
    /// </summary>
    private void ExitFromTray()
    {
        try
        {
            _forceClosePending = true;
            Close();
        }
        catch (Exception ex)
        {
            // Último recurso: si cerrar la ventana falla, no dejar la app viva sin salida.
            _loggingService.LogError("Bandeja: no se pudo cerrar la ventana al salir.", ex);
            try
            {
                var wlan = App.Services.GetService<WHPO_UI.Services.WlanOptimizerService>();
                if (wlan != null && (wlan.BlockScanActive || wlan.StreamingActive))
                {
                    foreach (var a in wlan.GetAdapters())
                        wlan.RestoreDefaults(a.Guid);
                }
            }
            catch { }
            _notifyIcon?.Dispose();
            WinUIApp.Current.Exit();
        }
    }

    /// <summary>
    /// Reinicio de la app para aplicar un cambio de apariencia/tema: el tema nuevo
    /// se persiste ANTES de llamar a este método, así la app relanzada arranca con
    /// la apariencia elegida desde el primer frame (sin repintados parciales ni
    /// páginas con pinceles mezclados). Cierra la ventana de verdad (sin pasar por
    /// la bandeja) y lanza el mismo exe con el flag --theme-restart.
    /// </summary>
    public void RestartForThemeChange()
        => _ = RestartApplication("--theme-restart",
            "Tema: reiniciando la app para aplicar la apariencia elegida.");

    /// <summary>
    /// Relanza WinForge sin pasar por la bandeja. Se usa después de instalar
    /// PawnIO: LHM cachea la versión del driver al arrancar, así que las lecturas
    /// del CPU recién aparecen en un proceso nuevo. Devuelve false si no se pudo
    /// lanzar el proceso (en ese caso la app sigue abierta).
    /// </summary>
    public bool RestartApp()
        => RestartApplication("--restart",
            "Reiniciando WinForge para que LibreHardwareMonitor cargue PawnIO.");

    /// <summary>
    /// Reinicio automático tras instalar un driver (PawnIO). No se pregunta nada: el
    /// driver recién instalado no lo ve LibreHardwareMonitor hasta que arranca un
    /// proceso nuevo, así que instalar y seguir con la app vieja deja al usuario con
    /// un driver que no sirve para nada hasta el próximo arranque.
    ///
    /// El respiro deja pintar el resultado de la instalación y que el instalador
    /// termine de soltar sus handles antes de que este proceso se cierre.
    /// </summary>
    public async Task<bool> RestartAppAsync()
    {
        await Task.Delay(900);
        return RestartApp();
    }

    private bool RestartApplication(string flag, string logMessage)
    {
        try
        {
            _loggingService.LogInfo(logMessage);

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                _loggingService.LogWarning("Reinicio de la app: no se pudo resolver la ruta del ejecutable.");
                return false;
            }

            _forceClosePending = true;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                Arguments = flag,
                UseShellExecute = true
            };
            System.Diagnostics.Process.Start(psi);
            Close();
            return true;
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"Reinicio de la app: fallo al relanzar: {ex.Message}", ex);
            _forceClosePending = false;
            return false;
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _navLedTimer?.Stop();
        _trayTooltipTimer?.Stop();
        _notifyIcon?.Dispose();
        _cpuCounter?.Dispose();
        _gpuCounter?.Dispose();

        // Detener el autoclicker y liberar la hotkey global al cerrar la app.
        try
        {
            var clicker = App.Services.GetService<WHPO.Core.Services.Interfaces.IAutoClickerService>();
            clicker?.Stop();
            clicker?.UnregisterHotKey();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: error limpiando autoclicker: {ex.Message}");
        }
    }

    private void HideWindow()
    {
        IsWindowVisible = false;
        // En WinUI 3, ocultar la ventana
        var appWindow = GetAppWindow();
        if (appWindow != null)
        {
            appWindow.Hide();
        }

        // Pausa real de los timers DE PÁGINA (IBackgroundPausable): Stop de verdad
        // en vez de dejarlos tickeando en segundo plano. Los features de proceso
        // (curvas, AutoCleanup, timer resolution, WLAN keep-alive, overlay,
        // GameBoost) NO se tocan: se apagan con su propio switch.
        if (ContentFrame.Content is IBackgroundPausable pausable)
        {
            try { pausable.PauseBackgroundTimers(); }
            catch (Exception ex) { _loggingService.LogWarning($"MainWindow: pausar timers de página: {ex.Message}"); }
        }

        // Detener monitoreo del sistema para evitar picos de CPU en background
        _systemInfoService.StopMonitoring();
        _loggingService.LogInfo("Monitoreo de sistema detenido (ventana oculta)");

        ApplyTrayEfficiencyMode(hiding: true);

        // El vigilante de UI no tiene nada que vigilar con la ventana oculta: se apagan
        // el latido de 500 ms y el chequeo de fondo (ver PauseUiWatchdog).
        PauseUiWatchdog();

        UpdateTrayStatus();
    }

    /// <summary>
    /// Oculta WHPO en la bandeja tras el inicio cuando el usuario lo configuró así.
    /// </summary>
    internal void HideToTrayAtStartup()
    {
        HideWindow();
    }

    /// <summary>
    /// Muestra la ventana desde la bandeja y la trae al frente. Lo llama App cuando una
    /// segunda instancia pide abrir la app (clic en el icono fijado de la barra de tareas
    /// o en un acceso directo con la ventana oculta en la bandeja).
    /// </summary>
    internal void ShowFromTray()
    {
        ShowWindow();
        try { Activate(); } catch { }
    }

    private void ShowWindow()
    {
        IsWindowVisible = true;
        var appWindow = GetAppWindow();
        if (appWindow != null)
        {
            appWindow.Show();
            // Cada vez que se abre (incluido al volver de la bandeja) se restaura
            // la última posición/tamaño (o se centra si aún no hay guardados).
            RestoreOrCenterWindow();
        }

        // Reanudar monitoreo solo si la página activa es Sistema (evita timers sin suscriptores)
        if (ContentFrame.Content is SistemaPage)
        {
            _systemInfoService.StartMonitoring(1000);
            _loggingService.LogInfo("Monitoreo de sistema reanudado (ventana visible, página Sistema)");
        }

        // Reanudar los timers DE PÁGINA pausados al ocultar (cada página decide si
        // le corresponde: datos cargados, sin pausa manual del usuario, etc.).
        if (ContentFrame.Content is IBackgroundPausable pausable)
        {
            try { pausable.ResumeBackgroundTimers(); }
            catch (Exception ex) { _loggingService.LogWarning($"MainWindow: reanudar timers de página: {ex.Message}"); }
        }

        ApplyTrayEfficiencyMode(hiding: false);

        ResumeUiWatchdog();

        UpdateTrayStatus();
    }

    /// <summary>
    /// Estado del icono de bandeja. Con métricas apagadas ("tray.optimizePerformance"
    /// true, el default): sin métricas y huella mínima (tooltip estático + liberar
    /// memoria al ocultar la ventana). Encendidas: muestra uso de CPU, memoria y
    /// temperatura al pasar el cursor, con sondeos periódicos (más CPU en fondo).
    /// </summary>
    internal void UpdateTrayStatus()
    {
        if (_notifyIcon == null) return;

        // Mismo default que ConfiguracionPage (true): si la clave no existe en el
        // settings, ambos lados asumen el estado "prendido" del toggle. Con defaults
        // distintos el toggle se veía prendido pero las métricas arrancaban igual.
        var optimize = _settingsService.Get("tray.optimizePerformance", true);

        if (optimize)
        {
            StopTrayMetrics();
            _notifyIcon.Text = IsWindowVisible ? "WinForge" : $"WinForge — {I18n.T("en segundo plano")}";
            if (!IsWindowVisible)
                TrimProcessMemory();
        }
        else
        {
            _notifyIcon.Text = "WinForge";
            StartTrayMetrics();
        }
    }

    private void StartTrayMetrics()
    {
        if (_trayTooltipTimer == null)
        {
            _trayTooltipTimer = DispatcherQueue.CreateTimer();
            _trayTooltipTimer.Tick += async (s, e) => await UpdateTrayTooltipAsync();
        }

        // Con la ventana oculta en bandeja, espaciar las consultas (WMI/LHM) para
        // ahorrar CPU en segundo plano.
        _trayTooltipTimer.Interval = IsWindowVisible ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(5);

        if (_cpuCounter == null && _memoryService != null)
            InitializePerformanceCounters();

        if (!_trayTooltipTimer.IsRunning)
            _trayTooltipTimer.Start();

        _ = UpdateTrayTooltipAsync();
    }

    private void StopTrayMetrics()
    {
        _trayTooltipTimer?.Stop();
        if (_cpuCounter != null || _gpuCounter != null)
        {
            _cpuCounter?.Dispose();
            _gpuCounter?.Dispose();
            _cpuCounter = null;
            _gpuCounter = null;
        }
    }

    /// <summary>
    /// Libera la memoria del proceso: compacta el heap de .NET y vacía el working
    /// set, así el Administrador de tareas muestra la RAM real que ya no se usa.
    /// Solo se invoca al ocultar la ventana con las métricas de bandeja apagadas.
    /// </summary>
    private static void TrimProcessMemory()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Optimized, blocking: true, compacting: true);
            var handle = System.Diagnostics.Process.GetCurrentProcess().Handle;
            EmptyWorkingSet(handle);
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Efficiency Mode propio al ocultar/mostrar la ventana ("tray.ecoMode", default true).
    /// Al ocultar: aplica Efficiency Mode completo al propio proceso — EcoQoS (hilos a
    /// E-cores + throttling) y prioridad base Idle, que es la combinación con la que
    /// Task Manager muestra la hojita (ver <see cref="SelfEfficiencyMode.Set"/>).
    /// Al mostrar: revierte las dos cosas SIEMPRE que se hubieran aplicado, para que la
    /// UI nunca quede throtteada al volver (la decisión vive en
    /// <see cref="SelfEfficiencyMode.ShouldSet"/>, así el test la cubre sin abrir la app).
    /// Si el Windows no soporta la API, Set devuelve false (no-op seguro) y se sigue como
    /// si la opción estuviera apagada.
    /// </summary>
    private void ApplyTrayEfficiencyMode(bool hiding)
    {
        try
        {
            bool switchOn = _settingsService.Get("tray.ecoMode", true);
            if (!SelfEfficiencyMode.ShouldSet(hiding, switchOn, SelfEfficiencyMode.Applied))
                return;

            bool ok = SelfEfficiencyMode.Set(hiding);
            _loggingService.LogInfo(ok
                ? I18n.T(hiding
                    ? "Efficiency Mode propio activado (ventana oculta en bandeja)."
                    : "Efficiency Mode propio desactivado (ventana visible).")
                : I18n.T("Efficiency Mode propio no soportado por este Windows: se sigue sin EcoQoS."));
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: Efficiency Mode propio: {ex.Message}");
        }
    }

 // ===== Minimizar → bandeja =====
 // En Windows 11, si la ventana queda MINIMIZADA en la barra de tareas, el sistema
 // deja de honrar la petición NtSetTimerResolution del proceso y la resolución del
 // temporizador "cae" a 1 ms (verificado empíricamente). En cambio, si la ventana
 // queda OCULTA en la bandeja la petición se mantiene. Por eso, cuando la opción
 // "Minimizar a la bandeja" está activa, el botón minimizar debe hacer lo mismo
 // que la X: ocultar a la bandeja en vez de minimizar a la barra.
    private IntPtr _minimizeSubclassHwnd = IntPtr.Zero;
    private SubclassProcDelegate? _minimizeSubclassProc;
    private IntPtr _minimizePrevWndProc = IntPtr.Zero;
    private bool _minimizeUseSubclassApi;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;
    // Reanudar de una suspensión (el chip puede haber vuelto al modo BIOS).
    private const uint WM_POWERBROADCAST = 0x0218;
    private const long PBT_APMRESUMESUSPEND = 0x0007;
    private const long PBT_APMRESUMECRITICAL = 0x0006;
    private const long PBT_APMRESUMEAUTOMATIC = 0x0012;

    private delegate IntPtr SubclassProcDelegate(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, IntPtr uIdSubclass, IntPtr dwRefData);
    [System.Runtime.InteropServices.DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr CallWindowProcW(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private const int GWLP_WNDPROC = -4;

    private static IntPtr GetWindowLongNative(IntPtr hWnd, int nIndex)
        => IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static IntPtr SetWindowLongNative(IntPtr hWnd, int nIndex, IntPtr value)
        => IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, value) : SetWindowLong32(hWnd, nIndex, value);

 /// <summary>
 /// Intercepta el comando de minimizar de la ventana (botón de la barra de título,
 /// Win+Down, etc.). Si "Minimizar a la bandeja" está activo, oculta la ventana a
 /// la bandeja en vez de minimizarla: así la petición de resolución del temporizador
 /// no se pierde (minimizada a la barra, Windows 11 la baja a 1 ms) y el modo
 /// El modo "sin métricas" aplica su limpieza al ocultar.
 /// </summary>
    private void InstallMinimizeToTrayHook()
    {
        try
        {
            if (_minimizeSubclassProc != null || _minimizeSubclassHwnd == IntPtr.Zero) return;

            var proc = new SubclassProcDelegate(MinimizeSubclassProc);
 // Primero con SetWindowSubclass (apilado, seguro). Si comctl32 no expone
 // la función (v5), caer al reemplazo clásico de WndProc.
            try
            {
                if (SetWindowSubclass(_minimizeSubclassHwnd, proc, IntPtr.Zero, IntPtr.Zero))
                {
                    _minimizeSubclassProc = proc;
                    _minimizeUseSubclassApi = true;
                    return;
                }
            }
            catch { }

            var prev = GetWindowLongNative(_minimizeSubclassHwnd, GWLP_WNDPROC);
            var fn = Marshal.GetFunctionPointerForDelegate(proc);
 // SetWindowLong devuelve el WndProc ANTERIOR; si es distinto de cero (o el
 // error es 0) el reemplazo funcionó.
            var replaced = SetWindowLongNative(_minimizeSubclassHwnd, GWLP_WNDPROC, fn);
            if (replaced != IntPtr.Zero || Marshal.GetLastWin32Error() == 0)
            {
                _minimizePrevWndProc = prev;
                _minimizeSubclassProc = proc;
                _minimizeUseSubclassApi = false;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudo instalar el hook de minimizar a bandeja: {ex.Message}");
        }
    }

    /// <summary>
    /// Revalida el control de ventiladores tras reanudar de una suspensión. Corre en
    /// segundo plano: el mensaje de Windows no debe esperar a la reapertura del chip.
    /// </summary>
    private async Task RevalidateFanControlAsync()
    {
        try
        {
            var fanService = App.Services.GetRequiredService<IFanControlService>();
            await Task.Run(() => fanService.ResumeFromSleep());
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Revalidación del control de ventiladores tras la suspensión falló: {ex.Message}");
        }
    }

    // ===== Vigilante del hilo de UI =====
    // Un cuelgue no deja ninguna pista: el hilo que se cuelga es justamente el que
    // escribe los logs y el que cierra la app. Este latido va en el hilo de UI y un
    // vigilante lo revisa desde un hilo de fondo; si el latido se corta, se registra
    // cuánto llevaba sin responder — así un cuelgue queda identificado en app.log.
    private const int UiStallThresholdMs = 5000;
    private const int UiStallReportCooldownMs = 10000;
    private long _uiHeartbeatMs;
    private long _lastUiStallReportMs;
    private DispatcherQueueTimer? _uiHeartbeatTimer;
    private System.Threading.Timer? _uiWatchdogTimer;

    private void StartUiWatchdog()
    {
        _uiHeartbeatMs = Environment.TickCount64;

        _uiHeartbeatTimer = DispatcherQueue.CreateTimer();
        _uiHeartbeatTimer.Interval = TimeSpan.FromMilliseconds(500);
        _uiHeartbeatTimer.Tick += (s, e) =>
            System.Threading.Interlocked.Exchange(ref _uiHeartbeatMs, Environment.TickCount64);

        // Si el arranque fue directo a la bandeja, el vigilante nace apagado: no hay
        // interfaz visible que pueda colgarse (ver PauseUiWatchdog).
        if (IsWindowVisible) _uiHeartbeatTimer.Start();

        _uiWatchdogTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                long now = Environment.TickCount64;
                long idle = now - System.Threading.Interlocked.Read(ref _uiHeartbeatMs);
                if (idle < UiStallThresholdMs) return;
                if (now - System.Threading.Interlocked.Read(ref _lastUiStallReportMs) < UiStallReportCooldownMs) return;

                System.Threading.Interlocked.Exchange(ref _lastUiStallReportMs, now);
                _loggingService.LogWarning($"Interfaz sin responder desde hace {idle / 1000} s (posible cuelgue)");
            }
            catch { }
        }, null,
           IsWindowVisible ? TimeSpan.FromSeconds(2) : Timeout.InfiniteTimeSpan,
           IsWindowVisible ? TimeSpan.FromSeconds(2) : Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Apaga el vigilante de UI con la ventana oculta. El latido mantiene despierto el
    /// hilo de UI dos veces por segundo y el chequeo no tiene nada que vigilar si la
    /// interfaz no se está viendo: con la app en la bandeja era gasto fijo sin retorno.
    /// </summary>
    private void PauseUiWatchdog()
    {
        try { _uiHeartbeatTimer?.Stop(); } catch { }
        try { _uiWatchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
    }

    /// <summary>
    /// Reanuda el vigilante al mostrar la ventana. El timestamp se resetea ANTES de
    /// arrancar: si no, el primer chequeo vería el latido viejo (de cuando se ocultó)
    /// y anotaría un cuelgue que nunca existió.
    /// </summary>
    private void ResumeUiWatchdog()
    {
        if (_uiHeartbeatTimer == null) return;
        System.Threading.Interlocked.Exchange(ref _uiHeartbeatMs, Environment.TickCount64);
        try { _uiHeartbeatTimer.Start(); } catch { }
        try { _uiWatchdogTimer?.Change(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)); } catch { }
    }

    private IntPtr MinimizeSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData)
    {
        try
        {
            if (uMsg == WM_SYSCOMMAND && ((long)wParam & 0xFFF0) == SC_MINIMIZE && ShouldMinimizeToTray())
            {
                DispatcherQueue.TryEnqueue(HideWindow);
                return IntPtr.Zero; // consumido: no minimizar a la barra
            }

            // Volver de dormir: el firmware puede haber devuelto los canales al modo
            // BIOS y el acceso al chip puede quedar viejo, así que el control de
            // ventiladores se revalida y las curvas se reaplican al instante.
            if (uMsg == WM_POWERBROADCAST &&
                ((long)wParam == PBT_APMRESUMEAUTOMATIC || (long)wParam == PBT_APMRESUMESUSPEND || (long)wParam == PBT_APMRESUMECRITICAL))
            {
                _ = RevalidateFanControlAsync();
            }
        }
        catch { }

        if (_minimizeUseSubclassApi && _minimizeSubclassProc != null)
        {
            try { return DefSubclassProc(hWnd, uMsg, wParam, lParam, uIdSubclass, dwRefData); } catch { }
        }
        return _minimizePrevWndProc == IntPtr.Zero
            ? CallWindowProcW(GetWindowLongNative(hWnd, GWLP_WNDPROC), hWnd, uMsg, wParam, lParam)
            : CallWindowProcW(_minimizePrevWndProc, hWnd, uMsg, wParam, lParam);
    }

    private bool ShouldMinimizeToTray()
    {
        try { return _notifyIcon != null && _settingsService.Get("window.minimizeToTray", true); }
        catch { return false; }
    }

    private void InitializePerformanceCounters()
    {
        // CPU - siempre disponible
        try
        {
            _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
            _cpuCounter.NextValue(); // Primera llamada para inicializar
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error inicializando contador CPU", ex);
            _cpuCounter = null;
        }

        // GPU - puede no estar disponible
        try
        {
            _gpuCounter = new PerformanceCounter("GPU Engine", "Utilization Percentage", "_Total");
            _gpuCounter.NextValue();
        }
        catch (Exception ex)
        {
            _loggingService.LogInfo("Contador GPU no disponible: " + ex.Message);
            _gpuCounter = null;
        }
    }

    private async Task UpdateTrayTooltipAsync()
    {
        if (_notifyIcon == null) return;

        // Blindaje: si las métricas se apagaron con el timer ya en marcha,
        // no escribir métricas (pisa el tooltip estático del modo optimizado).
        if (_settingsService.Get("tray.optimizePerformance", true))
        {
            UpdateTrayStatus();
            return;
        }

        try
        {
            // Obtener estadísticas - usar 0 si el contador no está disponible
            var cpuUsage = _cpuCounter != null ? _cpuCounter.NextValue() : 0;
            var gpuUsage = _gpuCounter != null ? _gpuCounter.NextValue() : 0;

            // Temperaturas al lado del uso (LHM + fallbacks; fuera del hilo de UI por si WMI tarda)
            var cpuTemp = await Task.Run(() => _systemInfoService.GetCpuTemperature());
            var gpuTemp = await Task.Run(() => _systemInfoService.GetGpuTemperature());

            var memStats = _memoryService.GetMemoryStats();
            var cacheMB = memStats.StandbyMB;

 // La resolución efectiva se MIDE (~30-60 ms): fuera del hilo de UI.
            var currentTR = await Task.Run(() => _memoryService.GetCurrentTimerResolution());
            var trMs = currentTR / 10000.0;

            var cpuTempPart = cpuTemp > 0 ? $" · {cpuTemp:F0}°C" : "";
            var gpuTempPart = gpuTemp > 0 ? $" · {gpuTemp:F0}°C" : "";

            // Estado de funciones con interruptor (macros / limpiador de lista en espera),
            // leído en vivo del settings para que el tooltip se actualice al cambiarlas.
            string on = I18n.T("On");
            string off = I18n.T("Off");
            string macrosState = _settingsService.Get("macrosEnabled", true) ? on : off;
            string slcState = _settingsService.Get("memory.autoStart", false) ? on : off;

            var tooltip = $"CPU: {cpuUsage:F0}%{cpuTempPart}\r\n" +
                $"GPU: {gpuUsage:F0}%{gpuTempPart}\r\n" +
                $"RAM: {memStats.UsedPercent:F0}% ({memStats.UsedMB:F0} MB)\r\n" +
                $"Cache: {cacheMB:F0} MB\r\n" +
                $"TR: {trMs:F2} ms\r\n" +
                $"{I18n.T("Macro")}: {macrosState}\r\n" +
                $"{I18n.T("SLC (standby list cleaner)")}: {slcState}";

            _notifyIcon.Text = tooltip;
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error actualizando tooltip de tray", ex);
            // Fallback: mostrar al menos info básica
            try
            {
                var memStats = _memoryService.GetMemoryStats();
                var currentTR = await Task.Run(() => _memoryService.GetCurrentTimerResolution());
                var trMs = currentTR / 10000.0;
                _notifyIcon.Text = $"WinForge\nRAM: {memStats.UsedMB:F0}/{memStats.TotalPhysicalMB:F0} MB\nTR: {trMs:F3} ms";
            }
            catch { }
        }
    }

    /// <summary>
    /// Restaura la posición/tamaño guardados de la ventana; si no hay posición
    /// guardada (primer uso) o quedó fuera de pantalla (cambió el monitor), la
    /// centra en el área de trabajo con el tamaño por defecto (1400x800).
    /// Se llama al arrancar y en cada apertura desde la bandeja.
    ///
    /// <paramref name="unmaximize"/>: lo usa "Restablecer posición". Con false, una
    /// ventana maximizada se deja como está (no hay geometría que reponer y moverla
    /// con el presenter maximizado le rompe el marco). Con true se vuelve al estado
    /// normal y recién ahí se aplica la geometría.
    /// </summary>
    private void RestoreOrCenterWindow(bool unmaximize = false)
    {
        try
        {
            var appWindow = GetAppWindow();
            if (appWindow == null) return;

            // En pantalla completa (F11) la geometría la manda el presenter FullScreen:
            // moverla acá la dejaría en un estado a medias.
            if (_isFullScreen) return;

            // MoveAndResize sobre una ventana MAXIMIZADA no la reposiciona: Windows
            // mantiene el marco maximizado (sin esquinas redondeadas) y el contenido
            // queda corrido, con una franja clara arriba. Primero se vuelve al estado
            // normal y la geometría se aplica cuando el marco terminó de restaurarse.
            bool wasMaximized = false;
            if (appWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Maximized)
            {
                if (!unmaximize) return;
                wasMaximized = true;
                presenter.Restore();
            }

            void ApplyGeometry()
            {
                var area = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Nearest);
                var wa = area.WorkArea;

                int w = _settingsService.Get("window.width", 1400);
                int h = _settingsService.Get("window.height", 800);
                int x = _settingsService.Get("window.x", int.MinValue);
                int y = _settingsService.Get("window.y", int.MinValue);

                // Limitar el tamaño al área de trabajo (monitores chicos).
                w = Math.Clamp(w, 800, Math.Max(800, wa.Width));
                h = Math.Clamp(h, 500, Math.Max(500, wa.Height));

                // La posición guardada solo se usa si una parte razonable de la ventana
                // sigue dentro del área visible; si no, se vuelve a centrar.
                bool visible = x != int.MinValue && y != int.MinValue &&
                    x + 80 <= wa.X + wa.Width && x + w - 80 >= wa.X &&
                    y + 40 <= wa.Y + wa.Height && y + h - 40 >= wa.Y;

                if (visible)
                {
                    appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));
                }
                else
                {
                    int cx = wa.X + Math.Max(0, (wa.Width - w) / 2);
                    int cy = wa.Y + Math.Max(0, (wa.Height - h) / 2);
                    appWindow.MoveAndResize(new Windows.Graphics.RectInt32(cx, cy, w, h));
                }
            }

            if (wasMaximized)
            {
                // Prioridad baja: deja que el presenter aplique el cambio de estado y
                // que DWM redibuje el marco con sus esquinas antes de mover la ventana.
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    ApplyGeometry();
                    ApplyWindowFrameTreatment();
                });
            }
            else
            {
                ApplyGeometry();
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudo restaurar la posición de la ventana: {ex.Message}");
        }
    }

    // ===== Guardado de posición/tamaño de la ventana (con debounce) =====
    private DispatcherQueueTimer? _windowPosSaveTimer;

    private void InitWindowPositionTracking()
    {
        try
        {
            var appWindow = GetAppWindow();
            if (appWindow == null) return;
            appWindow.Changed += (_, args) =>
            {
                if (args.DidPositionChange || args.DidSizeChange)
                    ScheduleWindowPositionSave();
            };
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudo iniciar el guardado de posición: {ex.Message}");
        }
    }

    private void ScheduleWindowPositionSave()
    {
        // En pantalla completa no se guarda nada: esa geometría la puso F11, no el
        // usuario, y quedaría como tamaño de arranque de la próxima sesión (la
        // ventana reabriría del tamaño de la pantalla, sin estar maximizada).
        if (_isFullScreen) return;

        if (_windowPosSaveTimer == null)
        {
            _windowPosSaveTimer = DispatcherQueue.CreateTimer();
            _windowPosSaveTimer.Interval = TimeSpan.FromMilliseconds(800);
            _windowPosSaveTimer.Tick += (_, _) =>
            {
                _windowPosSaveTimer.Stop();
                SaveWindowPosition();
            };
        }
        _windowPosSaveTimer.Stop();
        _windowPosSaveTimer.Start();
    }

    private void SaveWindowPosition()
    {
        try
        {
            var appWindow = GetAppWindow();
            if (appWindow == null) return;
            // Un guardado pendiente no debe capturar la geometría de pantalla completa.
            if (_isFullScreen) return;
            var pos = appWindow.Position;
            var size = appWindow.Size;

            // Maximizada (o minimizada), AppWindow informa la geometría del estado en
            // curso: guardarla haría que la próxima apertura use ese tamaño sin estar
            // maximizada. La geometría que interesa es la del estado normal.
            if (appWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State != OverlappedPresenterState.Restored) return;

            // No guardar estados transitorios inválidos: tamaños espurios (ventana aún
            // sin dimensionar en el arranque) o la posición de una ventana minimizada
            // (-32000, -32000). Guardarlos haría que la app abra como un "cuadradito".
            if (size.Width < 400 || size.Height < 300) return;
            if (pos.X < -10000 || pos.Y < -10000) return;

            _settingsService.Set("window.x", pos.X);
            _settingsService.Set("window.y", pos.Y);
            _settingsService.Set("window.width", size.Width);
            _settingsService.Set("window.height", size.Height);
            _settingsService.Save();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudo guardar la posición de la ventana: {ex.Message}");
        }
    }

    /// <summary>
    /// Borra la posición/tamaño guardados de la ventana (window.x/y/width/height) y
    /// la re-centra al instante en el área de trabajo. Útil si quedó fuera de
    /// pantalla tras cambiar de monitor o si se quiere volver al comportamiento
    /// por defecto (1400x800 centrado).
    /// </summary>
    public void ResetWindowPosition()
    {
        try
        {
            // Desde pantalla completa (F11) primero hay que salir: la geometría de
            // ese presenter no se puede mover y el reset quedaría sin efecto.
            if (_isFullScreen) ToggleFullScreen();

            _settingsService.Remove("window.x");
            _settingsService.Remove("window.y");
            _settingsService.Remove("window.width");
            _settingsService.Remove("window.height");
            _settingsService.Save();
            // Sin posición guardada, RestoreOrCenterWindow la centra sola (y antes
            // vuelve del estado maximizado, si estaba así).
            RestoreOrCenterWindow(unmaximize: true);
            _loggingService.LogInfo("Posición de la ventana restablecida (re-centrada)");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudo restablecer la posición de la ventana: {ex.Message}");
        }
    }

    // ===== Pantalla completa (F11) =====

    /// <summary>La ventana está en pantalla completa (la puso F11).</summary>
    private bool _isFullScreen;
    private bool _wasMaximizedBeforeFullScreen;
    private Windows.Graphics.PointInt32 _positionBeforeFullScreen;
    private Windows.Graphics.SizeInt32 _sizeBeforeFullScreen;

    /// <summary>
    /// F11: pasa la ventana a pantalla completa y la devuelve al estado anterior.
    /// El acelerador está declarado en el Grid raíz del XAML, así que llega con el
    /// foco en cualquier parte de la ventana.
    /// </summary>
    private void FullScreenAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // Marcado como manejado para que F11 no siga viajando: las páginas que
        // capturan teclas (buscadores de hotkeys del autoclicker/macros) no deben
        // quedarse con esta tecla.
        args.Handled = true;
        ToggleFullScreen();
    }

    /// <summary>
    /// Alterna la pantalla completa. Entrar es cambiar el presenter de la ventana a
    /// FullScreen: la ventana cubre la pantalla —barra de tareas incluida— y Windows
    /// deja de dibujar los botones de minimizar/maximizar/cerrar. Salir vuelve al
    /// presenter Overlapped, que NO recuerda la geometría anterior (nace con el
    /// tamaño por defecto), así que la posición, el tamaño y el estado maximizado se
    /// guardan antes de entrar y se reponen al salir.
    ///
    /// La barra de título propia se oculta mientras dura la pantalla completa: ahí no
    /// hay ventana que arrastrar y el contenido gana esos 48 px. Al salir se repone, y
    /// con ella el alto que informa el sistema, el color del tema y el botón
    /// "Actualizar" (ver ApplyUpdateIndicator, que la tiene en cuenta).
    /// </summary>
    private void ToggleFullScreen()
    {
        try
        {
            var appWindow = GetAppWindow();
            if (appWindow == null) return;

            if (!_isFullScreen)
            {
                var overlapped = appWindow.Presenter as OverlappedPresenter;
                _wasMaximizedBeforeFullScreen = overlapped?.State == OverlappedPresenterState.Maximized;
                _positionBeforeFullScreen = appWindow.Position;
                _sizeBeforeFullScreen = appWindow.Size;

                appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                _isFullScreen = true;

                AppTitleBar.Visibility = Visibility.Collapsed;
                UpdateButton.Visibility = Visibility.Collapsed;

                _loggingService.LogInfo("Pantalla completa: activada (F11).");
                return;
            }

            // Salir: primero el presenter y después la geometría (el Overlapped nuevo
            // nace con un tamaño por defecto y pisaría cualquier medida previa).
            appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            _isFullScreen = false;

            // Mismo criterio que el arranque (RestoreOrCenterWindow): una medida
            // guardada razonable se repone; si no, la ventana queda centrada.
            if (_sizeBeforeFullScreen.Width >= 400 && _sizeBeforeFullScreen.Height >= 300
                && _positionBeforeFullScreen.X > -10000 && _positionBeforeFullScreen.Y > -10000)
            {
                appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                    _positionBeforeFullScreen.X, _positionBeforeFullScreen.Y,
                    _sizeBeforeFullScreen.Width, _sizeBeforeFullScreen.Height));
            }

            if (_wasMaximizedBeforeFullScreen && appWindow.Presenter is OverlappedPresenter restored)
                restored.Maximize();

            AppTitleBar.Visibility = Visibility.Visible;
            ApplyUpdateIndicator();   // repone el botón "Actualizar" según el último chequeo

            // Cambiar de presenter rehace la barra de título: hay que volver a
            // declararla propia (el modo alto incluido), re-alinear su alto con el que
            // informa el sistema y repintarla con el color del tema (también el navbar
            // y el borde de la ventana, que se funde con ese color).
            SetupCustomTitleBar();
            AlignTitleBarHeight();
            ApplyTitleBarTheme(App.Services.GetRequiredService<IThemeService>());

            _loggingService.LogInfo("Pantalla completa: desactivada (F11).");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Pantalla completa (F11): {ex.Message}");
        }
    }

    private AppWindow? GetAppWindow()
    {
        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
        return AppWindow.GetFromWindowId(windowId);
    }

    // ===== Reaplicación al iniciar (resolución del temporizador / limpieza automática) =====

    /// <summary>
    /// Reaplica al arrancar lo que el usuario dejó encendido en la sesión anterior:
    /// la resolución del temporizador, la limpieza automática de memoria y las curvas
    /// de ventilador que estaban aplicadas. Las tres viven en este proceso: al
    /// cerrarlo, Windows revierte la resolución, la limpieza se detiene y los canales
    /// de ventilador vuelven al BIOS.
    /// </summary>
    private async Task ApplyAutoStartFeaturesAsync()
    {
        try
        {
            if (_settingsService.Get("timer.autoStart", false))
            {
                double desiredMs = _settingsService.Get("memory.desiredResolutionMs", 0.5);
                int resolution100ns = (int)(desiredMs * 10000);
                var result = await _memoryService.SetTimerResolutionAsync(resolution100ns);
                if (result.Success)
                    _loggingService.LogInfo("Resolución del temporizador reaplicada al iniciar");
                else
                    _loggingService.LogWarning($"No se pudo reaplicar la resolución al iniciar: {result.Output}");
            }

            if (_settingsService.Get("memory.autoStart", false))
            {
                double minStandby = _settingsService.Get("memory.minStandbyMB", 1024.0);
                double maxFree = _settingsService.Get("memory.maxFreeMB", 4096.0);
                int pollIntervalMs = _settingsService.Get("memory.pollIntervalMs", 1000);
                _memoryService.StartAutoCleanup(minStandby, maxFree, pollIntervalMs);
                _loggingService.LogInfo("Limpieza automática de memoria reiniciada al iniciar");
            }

            // Automatización de planes de energía (batería/inactividad): si el usuario
            // la dejó encendida, reanuda el vigilante. Apagada, solo lee settings.
            App.Services.GetRequiredService<IPowerPlanAutomationService>().StartIfEnabled();

            // Curvas de ventilador que quedaron aplicadas. Puerta de entrada barata
            // (solo settings): si no hay ninguna, no se abre el hardware (LHM/bus
            // ISA) en absoluto. En segundo plano: abrir el chip y escribir el duty
            // puede tardar, y el método reintenta un rato si el hardware todavía
            // no levantó al arrancar.
            var fanService = App.Services.GetRequiredService<IFanControlService>();
            if (!fanService.HasCurvesToReapply())
            {
                _loggingService.LogDebug("Curvas de ventilador: sin curvas guardadas, no se abre el hardware al iniciar");
            }
            else
            {
                int reapplied = await Task.Run(() => fanService.ReapplyCurvesOnStartup());
                if (reapplied > 0)
                    _loggingService.LogInfo($"Curvas de ventilador reaplicadas al iniciar: {reapplied}");
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error reaplicando funciones automáticas al iniciar: {ex.Message}");
        }
    }

    // ===== Selección de pestañas del instalador =====

    /// <summary>
    /// Marca como aplicada (una sola vez) la selección de pestañas del instalador
    /// (HKLM\Software\WinForge\InstallTabs\&lt;tag&gt;). Desde la 0.3.0 las pestañas no
    /// core se instalan desde el Workshop, y desde que ninguna pestaña se puede ocultar
    /// la selección del instalador no tiene nada que aplicar: solo queda la marca para
    /// no volver a leerla en cada arranque.
    /// </summary>
    private void ApplyInstallerTabSelection()
    {
        try
        {
            // Solo se aplica en el primer arranque tras la instalación.
            if (_settingsService.Get("installer.tabsApplied", false)) return;

            _settingsService.Set("installer.tabsApplied", true);
            _settingsService.Save();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error aplicando selección de pestañas del instalador: {ex.Message}");
        }
    }

    // ===== Visibilidad de apartados del menú lateral =====

    /// <summary>
    /// Aplica la visibilidad de los apartados del menú: una pestaña se ve si su
    /// componente está instalado. No hay forma de esconder una pestaña instalada:
    /// la única baja es desinstalarla desde el Workshop.
    /// </summary>
    internal void ApplyNavigationVisibility()
    {
        try
        {
            foreach (var item in NavigationViewControl.MenuItems.OfType<NavigationViewItem>())
                ApplyNavItemVisibility(item);
            foreach (var item in NavigationViewControl.FooterMenuItems.OfType<NavigationViewItem>())
                ApplyNavItemVisibility(item);
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error aplicando visibilidad del menú: {ex.Message}");
        }
    }

    private void ApplyNavItemVisibility(NavigationViewItem item)
    {
        if (item.Tag is not string tag) return;
        // El set core (Configuración incluida) no se puede ocultar: siempre visible.
        if (ComponentRegistry.CoreTags.Contains(tag))
        {
            item.Visibility = Visibility.Visible;
            return;
        }
        // Los componentes descargados solo existen en el navbar mientras están en el
        // registro (instalados). El setting "builtin.removed.<id>" es solo para los
        // integrados de fábrica: si un id pasó de integrado a componente (Limpieza del
        // dispositivo), un valor viejo no debe ocultar la pestaña recién instalada.
        if (!_componentRegistry.IsBuiltin(tag))
        {
            item.Visibility = Visibility.Visible;
            return;
        }
        // Integrado de fábrica: sin instalar (nunca instalado o desinstalado desde el
        // Workshop) no se muestra nunca; el estado de instalación es la única verdad.
        bool removed = _settingsService.Get("builtin.removed." + tag, _componentRegistry.RequiresInstall(tag));
        item.Visibility = removed ? Visibility.Collapsed : Visibility.Visible;
    }

    // =====================================================================
    // Navbar dinámico (componentes del Workshop)
    // =====================================================================

    /// <summary>
    /// Inserta en el navbar los ítems de los componentes no-core del registro
    /// (built-ins y descargados), en orden de registro, después del ítem Workshop.
    /// </summary>
    private void IntegrateComponentNavbar()
    {
        try
        {
            var menu = NavigationViewControl.MenuItems;
            foreach (var comp in _componentRegistry.NavbarComponents)
            {
                if (FindNavItem(comp.Id) != null) continue;
                int insertIndex = IndexAfterWorkshopItem(menu);
                menu.Insert(Math.Min(insertIndex, menu.Count), CreateNavItem(comp));
                // Los dinámicos navegan por el host genérico: registrar su página
                // también en el arranque (no solo al instalar en caliente), si no
                // el tag existe pero navegar falla con "Página no registrada".
                if (comp is not BuiltinComponent && _navigationService is NavigationService ns)
                    ns.RegisterPage(comp.Id, typeof(ComponentHostPage));
            }
            AttachNavItemDrag();
            ApplySavedNavOrder();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: no se pudieron integrar los componentes al navbar: {ex.Message}");
        }
    }

    /// <summary>
    /// Reconcilia el navbar con el estado actual del registro: se corrió al
    /// instalar/desinstalar un componente desde el Workshop (registry.Changed).
    /// </summary>
    private void RefreshComponentNavItems()
    {
        try
        {
            var menu = NavigationViewControl.MenuItems;

            // 1) Quitar ítems generados cuyo componente ya no está registrado.
            bool activePageJustClosed = false;
            for (int i = menu.Count - 1; i >= 0; i--)
            {
                if (menu[i] is not NavigationViewItem item || item.Tag is not string tag) continue;
                if (ComponentRegistry.CoreTags.Contains(tag)) continue;
                if (_componentRegistry.Find(tag) != null) continue;
                menu.RemoveAt(i);
                if (string.Equals(_navigationService.CurrentPage, tag, StringComparison.OrdinalIgnoreCase))
                {
                    // El redireccionamiento puede fallar si el componente estaba en el
                    // back stack (GoBack re-pinta un host cuyo CreatePage revienta al
                    // no encontrar su componente: en WinUI 3 eso tumba la app entera).
                    // La salida ES navegar igual: flag y highlight al final.
                    try { _navigationService.NavigateTo("sistema"); }
                    catch (Exception navEx) { _loggingService.LogWarning($"Navbar: redirección tras desinstalar '{tag}' falló: {navEx.Message}"); }
                    activePageJustClosed = true;
                }
            }
            if (activePageJustClosed)
            {
                // NavigateTo por servicio no toca el SelectedItem del NavigationView:
                // sin esto el ítem removido seguía con el highlight (y desaparecía con
                // él, dejando la selección “en el aire”).
                HighlightNavItemForPage(_navigationService.CurrentPage);
            }

            // 2) Insertar los nuevos (componente recién instalado), en orden del
            //    registro: cada uno va después del anterior para no invertir el orden.
            int insertIndex = IndexAfterWorkshopItem(menu);
            foreach (var comp in _componentRegistry.NavbarComponents)
            {
                if (FindNavItem(comp.Id) != null) continue;
                menu.Insert(Math.Min(insertIndex, menu.Count), CreateNavItem(comp));
                insertIndex++;
                // Los dinámicos navegan por el host genérico; los built-in ya
                // quedaron registrados con su página propia en el arranque.
                if (comp is not BuiltinComponent && _navigationService is NavigationService ns)
                    ns.RegisterPage(comp.Id, typeof(ComponentHostPage));
            }
            PruneNavLeds();

            // Las pestañas recién insertadas nacen con Content de texto plano: hay que
            // pasarles el mismo armado del arranque (nombre + botón ⋮ y traducción); si
            // no, recién instalado el componente queda sin ⋮ hasta reiniciar la app.
            // AttachNavItemMenus salta las que ya tienen el Grid, así que es seguro
            // llamarlo en cada reconciliación.
            AttachNavItemMenus();
            TranslateNavbar();
            ApplyNavigationVisibility();
            AttachNavItemDrag();
            ApplySavedNavOrder();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: reconciliación del navbar: {ex.Message}");
        }
    }

    /// <summary>
    /// Desinstalar el componente en pantalla no debe dejar la vista funcionando: el
    /// usuario sigue viendo (y usando) una pestaña que ya no existe, con procesos y
    /// timers activos, hasta que navegue por su cuenta. Al desinstalar desde el
    /// Workshop o desde el menú ⋮, la pestaña abierta se redirige al Workshop — donde
    /// la card queda con el botón Reinstalar.
    ///
    /// Los hosts de componentes no se cachearon nunca (NavigationCacheMode.Disabled):
    /// el problema es el back stack del Frame — GoBack re-pinta un host cuyo
    /// CreatePage revienta al no encontrar su componente — y las entradas ocultas por
    /// el menú ⋮ (navegar a un core desde un menú no toca _currentPage). Por eso la
    /// detección va por el id en pantalla del host y la limpieza borra TODAS las
    /// entradas del back stack de hosts (el Frame no permite leer su contenido).
    /// El estado de sesión de la app vive en settings, no en el back stack: se puede
    /// purgar sin perder nada.
    /// </summary>
    private void CloseUninstalledComponentPage(string removedId)
    {
        try
        {
            // La página cacheada del componente desinstalado ya no se puede volver a usar.
            ComponentHostPage.DropCached(removedId);
            // Caso 1a: la vista activa es un host de componente descargado cuyo id ya
            // no está registrado. Cubre la navegación por menú (⋮ / contextuales), que
            // no actualiza _currentPage del servicio. El chequeo por CONTENIDO del
            // Frame (y no solo por el id estático) evita un falso positivo: el id queda
            // “viejo” si después de visitar el componente se navegó a una página
            // normal, que nunca refresca esa variable.
            bool redirect = false;
            if (ContentFrame.Content is ComponentHostPage
                && string.Equals(ComponentHostPage.CurrentComponentId, removedId, StringComparison.OrdinalIgnoreCase))
            {
                redirect = true;
            }
            else
            {
                // Caso 1b: la vista activa es la página del integrado desinstalado
                // (builtin.removed.<id> = true): los integrados navegan a su tipo real,
                // no al host, y siguen registrados — solo se ocultan por settings.
                if (ContentFrame.Content is Page activePage
                    && _componentRegistry.Find(removedId) is BuiltinComponent removedBuiltin
                    && removedBuiltin.PageType == activePage.GetType())
                {
                    redirect = true;
                }
            }

            if (redirect)
            {
                _loggingService.LogInfo($"Navbar: '{removedId}' desinstalado con su pestaña en pantalla: se redirige al Workshop.");
                _navigationService.NavigateTo("workshop");
                HighlightNavItemForPage("workshop");
            }

            // Caso 2: el componente desinstalado vive en una entrada del back stack.
            // Frame.BackStack no expone el contenido de cada entrada, así que las de
            // hosts se borran TODAS (no se puede saber cuál es cuál): nadie puede volver
            // a una página de componente desinstalado, aunque haya varias apiladas. Las
            // páginas de integrados sí se pueden identificar por tipo.
            var backStack = ContentFrame.BackStack;
            int before = backStack.Count;
            Type? removedBuiltinPageType = _componentRegistry.Find(removedId) is BuiltinComponent b ? b.PageType : null;
            for (int i = backStack.Count - 1; i >= 0; i--)
            {
                var entryType = backStack[i].SourcePageType;
                if (entryType == typeof(ComponentHostPage) || (removedBuiltinPageType != null && entryType == removedBuiltinPageType))
                    backStack.RemoveAt(i);
            }
            if (backStack.Count != before)
                _loggingService.LogInfo($"Navbar: {before - backStack.Count} entradas de componentes salieron del back stack (desinstalación de '{removedId}').");

            // Mismo criterio para el stack “adelante” (solo se llena tras un GoBack,
            // pero cuesta nada y cierra el escape completo).
            var forwardStack = ContentFrame.ForwardStack;
            int fwdBefore = forwardStack.Count;
            for (int i = forwardStack.Count - 1; i >= 0; i--)
            {
                var entryType = forwardStack[i].SourcePageType;
                if (entryType == typeof(ComponentHostPage) || (removedBuiltinPageType != null && entryType == removedBuiltinPageType))
                    forwardStack.RemoveAt(i);
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: no se pudo cerrar la pestaña del componente desinstalado: {ex.Message}");
        }
    }

    /// <summary>
    /// Marca con el highlight del navbar la pestaña de una página ya navegada por
    /// código (NavigateTo del servicio no actualiza SelectedItem). Si no hay ítem
    /// visible con ese tag, se queda sin selección (mejor que un ítem muerto).
    /// </summary>
    private void HighlightNavItemForPage(string? pageKey)
    {
        try
        {
            if (string.IsNullOrEmpty(pageKey)) return;
            var item = FindNavItem(pageKey);
            NavigationViewControl.SelectedItem = item;
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: highlight del navbar para '{pageKey}': {ex.Message}");
        }
    }

    internal void HighlightNavigationPage(string pageKey)
        => HighlightNavItemForPage(pageKey);

    /// <summary>Índice del primer hueco después del ítem Workshop (fin del set core).</summary>
    private int IndexAfterWorkshopItem(IList<object> menu)
    {
        for (int i = 0; i < menu.Count; i++)
            if (menu[i] is NavigationViewItem it && it.Tag as string == "workshop")
                return i + 1;
        return menu.Count;
    }

    private NavigationViewItem CreateNavItem(WHPO.Core.Components.IWinForgeComponent comp)
    {
        var item = new NavigationViewItem
        {
            Content = comp.Name,
            Tag = comp.Id,
            Icon = string.Equals(comp.Id, "ventiladores", StringComparison.OrdinalIgnoreCase)
                ? FanIcon.CreateIcon(16)
                : new FontIcon
                {
                    Glyph = comp.IconGlyph,
                    FontFamily = SymbolFontFamily(),
                    FontSize = 16
                }
        };
        if (comp is WHPO.Core.Components.IWinForgeActiveState)
        {
            // El LED se cuelga del ContentGrid interno del ítem cuando el template
            // está realizado; Loaded y SizeChanged cubren la creación y el reciclado.
            item.Loaded += (_, _) => EnsureNavLedAttached(item);
            item.SizeChanged += (_, _) => EnsureNavLedAttached(item);
        }
        return item;
    }

    // =====================================================================
    // LED de estado en el navbar (01 LED directo: punto verde/gris en la esquina
    // inferior derecha del icono). Solo los componentes que implementan
    // IWinForgeActiveState llevan indicador.
    // =====================================================================

    private sealed class NavLedVisual
    {
        public required Grid Host { get; init; }
        public required Border Halo { get; init; }
        public required Border Dot { get; init; }
        public required Microsoft.UI.Xaml.Media.Brush OnBrush { get; init; }
        public required Microsoft.UI.Xaml.Media.Brush OffBrush { get; init; }
        public required Microsoft.UI.Xaml.Media.Brush HaloBrush { get; init; }
    }

    private readonly Dictionary<NavigationViewItem, NavLedVisual> _navLeds = new();
    private DispatcherQueueTimer? _navLedTimer;
    private bool _navLedWarned;

    private void StartNavLedTimer()
    {
        if (_navLedTimer != null) return;
        _navLedTimer = DispatcherQueue.CreateTimer();
        _navLedTimer.Interval = TimeSpan.FromMilliseconds(350);
        _navLedTimer.Tick += (_, _) => RefreshNavLeds();
        _navLedTimer.Start();
    }

    private void PruneNavLeds()
    {
        try
        {
            var live = new HashSet<NavigationViewItem>(NavigationViewControl.MenuItems.OfType<NavigationViewItem>());
            foreach (var item in _navLeds.Keys.Where(k => !live.Contains(k)).ToList())
                _navLeds.Remove(item);
        }
        catch { }
    }

    private static NavLedVisual CreateNavLedVisual()
    {
        static Microsoft.UI.Xaml.Media.LinearGradientBrush Gradient(
            Windows.UI.Color c0, Windows.UI.Color c1, Windows.UI.Color c2, Windows.UI.Color c3)
            => new()
            {
                StartPoint = new Windows.Foundation.Point(0.28, 0.22),
                EndPoint = new Windows.Foundation.Point(0.78, 0.85),
                GradientStops =
                {
                    new Microsoft.UI.Xaml.Media.GradientStop { Color = c0, Offset = 0.0 },
                    new Microsoft.UI.Xaml.Media.GradientStop { Color = c1, Offset = 0.42 },
                    new Microsoft.UI.Xaml.Media.GradientStop { Color = c2, Offset = 0.82 },
                    new Microsoft.UI.Xaml.Media.GradientStop { Color = c3, Offset = 1.0 }
                }
            };

        // Colores del LED directo (preview 01): verde con brillo y apagado gris.
        var onBrush = Gradient(
            Windows.UI.Color.FromArgb(255, 214, 249, 217),
            Windows.UI.Color.FromArgb(255, 127, 224, 136),
            Windows.UI.Color.FromArgb(255, 76, 175, 80),
            Windows.UI.Color.FromArgb(255, 58, 138, 62));
        var offBrush = Gradient(
            Windows.UI.Color.FromArgb(255, 86, 90, 95),
            Windows.UI.Color.FromArgb(255, 72, 76, 81),
            Windows.UI.Color.FromArgb(255, 53, 56, 60),
            Windows.UI.Color.FromArgb(255, 43, 46, 50));
        var haloBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(42, 88, 200, 96));

        var halo = new Border
        {
            Width = 13.5, Height = 13.5, CornerRadius = new CornerRadius(6.75),
            Background = haloBrush,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        var ring = new Border
        {
            Width = 9.6, Height = 9.6, CornerRadius = new CornerRadius(4.8),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(242, 12, 12, 14)),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var dot = new Border
        {
            Width = 7, Height = 7, CornerRadius = new CornerRadius(3.5),
            Background = offBrush,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var host = new Grid
        {
            Width = 13.5, Height = 13.5,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            RenderTransform = new Microsoft.UI.Xaml.Media.TranslateTransform { X = 8.5, Y = 8.5 }
        };
        host.Children.Add(halo);
        host.Children.Add(ring);
        host.Children.Add(dot);
        return new NavLedVisual
        {
            Host = host, Halo = halo, Dot = dot,
            OnBrush = onBrush, OffBrush = offBrush, HaloBrush = haloBrush
        };
    }

    private static void ApplyNavLed(NavLedVisual led, bool active)
    {
        led.Halo.Background = led.HaloBrush;
        led.Halo.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        led.Dot.Background = active ? led.OnBrush : led.OffBrush;
    }

    private static Grid? FindNavContentGrid(DependencyObject root)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Grid g && string.Equals(g.Name, "ContentGrid", StringComparison.Ordinal))
                return g;
            var nested = FindNavContentGrid(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private bool ReadNavActiveState(WHPO.Core.Components.IWinForgeComponent comp)
    {
        if (comp is not WHPO.Core.Components.IWinForgeActiveState state) return false;
        try { return state.IsActive(App.Services); }
        catch { return false; }
    }

    private void EnsureNavLedAttached(NavigationViewItem item)
    {
        try
        {
            if (item.Tag is not string tag) return;
            var comp = _componentRegistry.Find(tag);
            if (comp is not WHPO.Core.Components.IWinForgeActiveState) return;

            var grid = FindNavContentGrid(item);
            if (grid == null) return;

            if (_navLeds.TryGetValue(item, out var existing))
            {
                if (ReferenceEquals(existing.Host.Parent, grid)) return;
                if (existing.Host.Parent is Microsoft.UI.Xaml.Controls.Panel oldParent)
                    oldParent.Children.Remove(existing.Host);
                _navLeds.Remove(item);
            }

            var led = CreateNavLedVisual();
            Grid.SetColumn(led.Host, 0);
            grid.Children.Add(led.Host);
            _navLeds[item] = led;
            ApplyNavLed(led, ReadNavActiveState(comp));
        }
        catch (Exception ex)
        {
            if (_navLedWarned) return;
            _navLedWarned = true;
            _loggingService.LogWarning($"Navbar LED: no se pudo adjuntar el indicador: {ex.Message}");
        }
    }

    private void RefreshNavLeds()
    {
        try
        {
            foreach (var item in NavigationViewControl.MenuItems.OfType<NavigationViewItem>())
            {
                if (item.Tag is not string tag) continue;
                if (!_navLeds.TryGetValue(item, out var led)) continue;
                var comp = _componentRegistry.Find(tag);
                if (comp is not WHPO.Core.Components.IWinForgeActiveState) continue;
                ApplyNavLed(led, ReadNavActiveState(comp));
            }
        }
        catch (Exception ex)
        {
            if (_navLedWarned) return;
            _navLedWarned = true;
            _loggingService.LogWarning($"Navbar LED: falló la actualización del indicador: {ex.Message}");
        }
    }

    // =====================================================================
    // Reordenamiento del navbar por arrastre (drag & drop manual)
    // =====================================================================

    // El orden lo maneja el usuario arrastrando pestañas. Se persiste en el
    // setting "nav.order" (tags separados por coma) y se re-aplica al arrancar
    // y cuando el registro cambia (instalación/desinstalación de componentes).
    private NavigationViewItem? _dragPressItem;   // ítem presionado (aún sin arrastrar)
    private Windows.Foundation.Point _dragPressPoint;
    private NavigationViewItem? _dragItem;        // ítem en arrastre activo
    private uint _dragPointerId;                  // id del puntero dueño del gesto
    private bool _dragging;                       // gesto de arrastre activo
    private bool _dragSuppressClick;              // el release después de arrastrar no navega
    private int? _dragTargetIndex;                // destino calculado durante el arrastre

    // =====================================================================
    // Sondeo global del cursor durante el gesto. El ListView interno de
    // NavigationView retiene la captura del puntero (CapturePointer falla:
    // "captura=False" en el log) y los eventos Moved/Released dejan de llegar
    // apenas empieza el arrastre. GetCursorPos + GetAsyncKeyState hacen el
    // gesto inmune a quién tenga la captura del puntero.
    // =====================================================================
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _navDragPollTimer;

    [StructLayout(LayoutKind.Sequential)]
    private struct NavDragPoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NavDragPoint lpPoint);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(nint hWnd, ref NavDragPoint lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const int NavDragVkLButton = 0x01;

    private void StartNavDragPoll()
    {
        if (_navDragPollTimer == null)
        {
            _navDragPollTimer = DispatcherQueue.CreateTimer();
            _navDragPollTimer.Interval = TimeSpan.FromMilliseconds(15);
            _navDragPollTimer.Tick += (_, _) => NavDragPollTick();
        }
        _navDragPollTimer.Start();
    }

    private void StopNavDragPoll() => _navDragPollTimer?.Stop();

    private void NavDragPollTick()
    {
        if (!_dragging || _dragItem == null) { StopNavDragPoll(); return; }

        // Botón soltado (aunque el release se lo haya quedado otro control):
        // aplicar el drop.
        if ((GetAsyncKeyState(NavDragVkLButton) & 0x8000) == 0)
        {
            NavDragPoll_Finish();
            return;
        }

        var p = GetCursorPosInNavCoords();
        if (p.HasValue) UpdateNavDragFeedback(p.Value);
    }

    /// <summary>Drop del gesto detectado por el poll (equivale al release).</summary>
    private void NavDragPoll_Finish()
    {
        if (!_dragging) return;
        _dragSuppressClick = true;
        int? target = _dragTargetIndex;
        var item = _dragItem;
        _loggingService.LogInfo($"NavDrag: release (poll) de '{item?.Tag}' con destino {target?.ToString() ?? "null"}");
        EndNavDrag();

        if (item == null || target == null) return;
        DispatcherQueue.TryEnqueue(() => ApplyNavReorder(item, target.Value));
    }

    /// <summary>
    /// Posición del cursor global convertida al espacio de coordenadas de
    /// NavigationViewControl (DIPs), sin depender de eventos de puntero.
    /// </summary>
    private Windows.Foundation.Point? GetCursorPosInNavCoords()
    {
        try
        {
            if (!GetCursorPos(out var p)) return null;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (!ScreenToClient(hwnd, ref p)) return null;
            double scale = NavigationViewControl.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            var rootPoint = new Windows.Foundation.Point(p.X / scale, p.Y / scale);
            var toRoot = NavigationViewControl.TransformToVisual(null);
            return toRoot.Inverse.TransformPoint(rootPoint);
        }
        catch { return null; }
    }

    // Tag de la pestaña del footer: jamás participa del drag (ni como origen).
    private const string DragExcludedTag = "configuracion";
    // Umbral en px para no robarle el clic a la navegación normal.
    private const double DragStartThresholdPx = 8;

    /// <summary>
    /// Suscribe los manejadores de arrastre (una sola vez, a nivel del control).
    /// Con handledEventsToo=true: el interior de NavigationView marca los eventos
    /// de puntero como manejados y sin esto los handlers normales NUNCA disparan
    /// (por eso el drag parecía muerto).
    /// </summary>
    private bool _dragHandlersAttached;

    private void AttachNavItemDrag()
    {
        if (_dragHandlersAttached) return;
        _dragHandlersAttached = true;
        NavigationViewControl.AddHandler(UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(NavDrag_PointerPressed), true);
        NavigationViewControl.AddHandler(UIElement.PointerMovedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(NavDrag_PointerMoved), true);
        NavigationViewControl.AddHandler(UIElement.PointerReleasedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(NavDrag_PointerReleased), true);
        NavigationViewControl.AddHandler(UIElement.PointerCanceledEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(NavDrag_PointerCanceled), true);
    }

    /// <summary>
    /// Sube por el árbol visual hasta encontrar el NavigationViewItem. Si antes de
    /// llegar encuentra un Button (el ⋮ de ocultar de cada pestaña), devuelve null:
    /// un press que nace ahí es un tap del menú, no un intento de arrastrar.
    /// </summary>
    private static NavigationViewItem? FindNavItemAncestor(DependencyObject? start)
    {
        var d = start;
        while (d != null && d is not NavigationViewItem)
        {
            if (d is Microsoft.UI.Xaml.Controls.Button) return null;
            d = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(d);
        }
        return d as NavigationViewItem;
    }

    private void NavDrag_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // Limpiar el flag de un drag anterior: si el release anterior no generó
        // ItemInvoked (drop fuera de una pestaña), el flag quedaba encendido y
        // se comía el próximo clic legítimo.
        _dragSuppressClick = false;

        var item = FindNavItemAncestor(e.OriginalSource as DependencyObject);
        // La pestaña Configuración vive en el footer: no se arrastra.
        if (item is not { Tag: string tag } || tag == DragExcludedTag)
        {
            _dragPressItem = null;
            return;
        }
        _dragPressItem = item;
        _dragPointerId = e.Pointer.PointerId;
        _dragPressPoint = e.GetCurrentPoint(NavigationViewControl).Position;
        _loggingService.LogInfo($"NavDrag: press en '{tag}'");
    }

    private void NavDrag_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // Solo el puntero dueño del gesto participa (un segundo dispositivo no
        // interrumpe un arrastre en curso).
        if (_dragPressItem == null) return;
        if (e.Pointer.PointerId != _dragPointerId) return;

        var point = e.GetCurrentPoint(NavigationViewControl);

        // Sin botón presionado: el release se perdió (fuera de la ventana, alt-tab).
        // Corte limpio en vez de quedar un "drag fantasma".
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndNavDrag();
            return;
        }

        // Umbral de inicio del arrastre: recién acá se captura el puntero, NO en
        // el press (capturar en el press le robaría el release al ítem interno y
        // la navegación por clic dejaría de funcionar). Con la captura activa, los
        // Moved/Released llegan siempre al NavigationView sin importar qué
        // contenedor interno intente quedarse con el gesto, y el drag sobrevive
        // aunque el mouse salga de la pestaña.
        if (_dragItem == null)
        {
            var dx = point.Position.X - _dragPressPoint.X;
            var dy = point.Position.Y - _dragPressPoint.Y;
            if (dx * dx + dy * dy < DragStartThresholdPx * DragStartThresholdPx) return;

            _dragItem = _dragPressItem;
            _dragItem.Opacity = 0.55;
            _dragging = true;
            // NO se intenta CapturePointer: el ListView interno ya tiene la
            // captura y siempre falla. El gesto continúa por sondeo global.
            StartNavDragPoll();
            _loggingService.LogInfo($"NavDrag: inicio arrastre de '{_dragItem.Tag}' (poll global)");
            var cursorPt = GetCursorPosInNavCoords();
            if (cursorPt.HasValue) UpdateNavDragFeedback(cursorPt.Value);
            return;
        }

        // Durante el gesto activo el feedback lo maneja el poll global; si
        // igualmente llega un Moved, se usa para refinar el indicador.
        UpdateNavDragFeedback(point.Position);
    }

    /// <summary>
    /// Calcula el destino según la posición del puntero y actualiza la línea
    /// indicadora. Corre desde el poll global (y, como refino, desde Moved).
    /// </summary>
    private void UpdateNavDragFeedback(Windows.Foundation.Point position)
    {

        // NO se muta MenuItems durante el gesto: mutar contenedores con el puntero
        // activo corrompe la realización de los ítems (texto que desaparece, navbar
        // que deja de responder). Solo se calcula el índice destino y se mueve la
        // línea indicadora; el movimiento real ocurre una vez, al soltar, fuera
        // del pipeline de eventos.
        var menu = NavigationViewControl.MenuItems;

        // Pasada 1: dónde está el ítem arrastrado (la dirección del gesto depende
        // de esto, así que se necesita ANTES de detectar la banda del puntero).
        int draggedIndex = -1;
        for (int i = 0; i < menu.Count; i++)
            if (ReferenceEquals(menu[i], _dragItem)) { draggedIndex = i; break; }
        if (draggedIndex < 0) { EndNavDrag(); return; } // ítem perdido: corte limpio

        // Pasada 2: banda del puntero + extremos de la lista.
        int? desired = null;
        double hoverLineY = 0, hoverLeft = 0, hoverWidth = 0;
        bool firstSeen = false;
        double firstTop = 0, firstLeft = 0, firstWidth = 0;
        double lastBottom = 0, lastLeft = 0, lastWidth = 0;

        for (int i = 0; i < menu.Count; i++)
        {
            if (menu[i] is not NavigationViewItem it) continue;
            if (it.Visibility != Visibility.Visible) continue;
            double top, height, left;
            try
            {
                var topLeft = it.TransformToVisual(NavigationViewControl).TransformPoint(new Windows.Foundation.Point(0, 0));
                top = topLeft.Y;
                left = topLeft.X;
                height = it.ActualHeight;
            }
            catch { continue; } // ítem sin realizar todavía

            if (!firstSeen)
            {
                firstSeen = true;
                firstTop = top; firstLeft = left; firstWidth = it.ActualWidth;
            }
            lastBottom = top + height;
            lastLeft = left;
            lastWidth = it.ActualWidth;

            if (i == draggedIndex) continue;

            if (position.Y >= top && position.Y < top + height)
            {
                // Zonas de banda COMPLETA y direccionales (sin mitades muertas):
                // subiendo → insertar antes de la pestaña tocada; bajando → después.
                bool before = i < draggedIndex;
                desired = before ? i : i + 1;
                hoverLineY = before ? top : top + height;
                hoverLeft = left;
                hoverWidth = it.ActualWidth;
                break;
            }
        }

        // Encima de todas las pestañas (header del panel): insertar al principio.
        if (desired == null && firstSeen && draggedIndex > 0 && position.Y < firstTop)
        {
            desired = 0;
            hoverLineY = firstTop;
            hoverLeft = firstLeft;
            hoverWidth = firstWidth;
        }

        // Zona vacía debajo de la última pestaña: soltar al final (la pestaña
        // Configuración del footer no es parte de MenuItems: nunca es destino).
        if (desired == null && firstSeen && position.Y >= lastBottom)
        {
            desired = menu.Count;
            hoverLineY = lastBottom;
            hoverLeft = lastLeft;
            hoverWidth = lastWidth;
        }

        // Sin zona de drop (sobre el propio hueco del ítem arrastrado): sin
        // indicador y sin destino (soltar ahí = dejar todo como está).
        if (desired == null)
        {
            _dragTargetIndex = null;
            NavDragIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        // Chequeo de no-op con el índice EFECTIVO (post-ajuste), pero se guarda el
        // deseado SIN ajustar: ApplyNavReorder hace el ajuste una sola vez.
        // (Ajustar acá Y en ApplyNavReorder hacía que arrastrar hacia abajo caiga
        // siempre una posición más arriba de la esperada, y bajar un slot fuera
        // directamente no-op).
        int from = draggedIndex;
        int effective = desired.Value > from ? desired.Value - 1 : desired.Value;
        if (effective == from)
        {
            _dragTargetIndex = null;
            NavDragIndicator.Visibility = Visibility.Collapsed;
            return;
        }
        _dragTargetIndex = desired;

        // Línea indicadora en el hueco visual donde caería la pestaña.
        NavDragIndicator.Width = Math.Max(40, hoverWidth);
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(NavDragIndicator, hoverLeft);
        Microsoft.UI.Xaml.Controls.Canvas.SetTop(NavDragIndicator, hoverLineY - NavDragIndicator.Height / 2);
        NavDragIndicator.Visibility = Visibility.Visible;
    }

    private void NavDrag_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // Release de otro puntero (multitouch): no corta el gesto del dueño.
        if (_dragging && e.Pointer.PointerId != _dragPointerId) return;

        if (!_dragging)
        {
            EndNavDrag();
            return;
        }

        // El release de un drag no navega (si el ítem interno igualmente levanta
        // ItemInvoked, el flag lo frena; se limpia en el próximo press).
        _dragSuppressClick = true;
        int? target = _dragTargetIndex;
        var item = _dragItem;
        _loggingService.LogInfo($"NavDrag: release de '{item?.Tag}' con destino {target?.ToString() ?? "null"}");
        EndNavDrag();

        if (item == null || target == null) return;

        // El reordenamiento se aplica FUERA del pipeline de eventos del puntero,
        // en una sola operación atómica quitar+insertar.
        DispatcherQueue.TryEnqueue(() => ApplyNavReorder(item, target.Value));
    }

    /// <summary>
    /// Mueve un ítem del navbar a un índice destino y persiste el orden en
    /// "nav.order". Corre fuera del pipeline de eventos (DispatcherQueue).
    /// </summary>
    private void ApplyNavReorder(NavigationViewItem item, int targetIndex)
    {
        try
        {
            var menu = NavigationViewControl.MenuItems;
            int from = -1;
            for (int i = 0; i < menu.Count; i++)
                if (ReferenceEquals(menu[i], item)) { from = i; break; }
            if (from < 0 || targetIndex < 0) return;

            // El target se calculó sobre la lista con el ítem aún en su lugar:
            // si va hacia abajo, el índice efectivo se corre uno.
            int adjusted = targetIndex > from ? targetIndex - 1 : targetIndex;
            if (adjusted == from) return;

            bool wasSelected = ReferenceEquals(NavigationViewControl.SelectedItem, item);
            menu.RemoveAt(from);
            menu.Insert(Math.Clamp(adjusted, 0, menu.Count), item);
            // Quitar el contenedor seleccionado puede resetear la selección
            // interna del NavigationView: re-marcar para que el highlight siga
            // en la misma pestaña (sin navegación espuria).
            if (wasSelected) NavigationViewControl.SelectedItem = item;
            SaveNavOrder();
            _loggingService.LogInfo($"NavDrag: '{item.Tag}' movido de {from} a {adjusted}.");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: reordenamiento del navbar: {ex.Message}");
        }
    }

    private void NavDrag_PointerCanceled(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => EndNavDrag();

    private void EndNavDrag()
    {
        // La captura de puntero NO se libera explícitamente: el contrato de
        // CapturePointer la libera solo al soltar/cancelar el puntero (que es
        // justo cuando se llama acá).
        StopNavDragPoll();
        if (_dragItem != null) _dragItem.Opacity = 1;
        _dragItem = null;
        _dragPressItem = null;
        _dragTargetIndex = null;
        _dragging = false;
        NavDragIndicator.Visibility = Visibility.Collapsed;
    }

    /// <summary>Guarda el orden actual de las pestañas en "nav.order".</summary>
    private void SaveNavOrder()
    {
        try
        {
            var tags = NavigationViewControl.MenuItems
                .OfType<NavigationViewItem>()
                .Where(i => i.Tag is string)
                .Select(i => (string)i.Tag!);
            _settingsService.Set("nav.order", string.Join(",", tags));
            _settingsService.Save();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: no se pudo guardar el orden del navbar: {ex.Message}");
        }
    }

    /// <summary>Aplica el orden guardado ("nav.order"); los tags nuevos van al final.</summary>
    private void ApplySavedNavOrder()
    {
        try
        {
            var saved = _settingsService.Get("nav.order", "");
            if (string.IsNullOrWhiteSpace(saved)) return;

            var menu = NavigationViewControl.MenuItems;
            var selected = NavigationViewControl.SelectedItem;
            var byTag = new Dictionary<string, NavigationViewItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in menu.OfType<NavigationViewItem>())
                if (it.Tag is string t) byTag[t] = it;

            int insert = 0;
            foreach (var tag in saved.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (!byTag.Remove(tag, out var item)) continue; // desconocido o ya ubicado
                menu.Remove(item);
                menu.Insert(Math.Min(insert, menu.Count), item);
                insert++;
            }
            // Los tags que no estaban en la lista quedan después de los ordenados.
            // Quitar/reinsertar contenedores puede resetear la selección interna:
            // re-marcar para que la pestaña activa siga con el highlight.
            if (selected is NavigationViewItem sel && menu.Contains(sel))
                NavigationViewControl.SelectedItem = sel;
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: no se pudo aplicar el orden del navbar: {ex.Message}");
        }
    }

    // ===== Traducciones: navbar + páginas =====

    private void OnFrameNavigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (e.Content is FrameworkElement fe)
        {
            // El árbol puede estar parcialmente realizado durante Navigated, pero
            // traducir lo disponible evita que el idioma inicial dependa del timing.
            I18n.ApplyToVisualTree(fe);

            // La capa del desenfoque recorta un parche por panel y los busca en el árbol que está A
            // LA VISTA: al cambiar de página hay que rehacer esa búsqueda, o los parches quedan
            // sobre las cards de la página vieja y la nueva se ve sin vidrio (ver PanelBlurLayer).
            PanelBlurLayer.PanelsChanged();

            if (fe is Page page)
            {
                // Repetir al terminar el primer layout cubre controles perezosos y
                // páginas que crean contenido durante Loaded.
                page.Loaded -= Page_Loaded_Translate;
                page.Loaded += Page_Loaded_Translate;

                // Y lo mismo con los paneles del desenfoque: las páginas arman parte de su
                // contenido recién en Loaded (sondeos, listas del sistema).
                page.Loaded -= Page_Loaded_Blur;
                page.Loaded += Page_Loaded_Blur;
            }

            // Y seguir re-pasando mientras la página arme contenido solo (sondeos,
            // listas del sistema): ese texto nace después de estos recorridos.
            ScheduleTranslationSweeps();
        }
    }

    private static void Page_Loaded_Translate(object sender, RoutedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        I18n.ApplyToVisualTree(element);
        element.DispatcherQueue.TryEnqueue(() => I18n.ApplyToVisualTree(element));
    }

    private static void Page_Loaded_Blur(object sender, RoutedEventArgs e)
        => PanelBlurLayer.PanelsChanged();

    // ===== Resize del navbar con el mouse =====
    // El ancho DEFAULT es el actual (256): el que trae la app y el que se usa cuando
    // nunca se achicó. El ancho elegido con el mouse persiste en settings (nav.width).
    private const double NavDefaultWidth = 256;
    /// <summary>Por debajo de este ancho el navbar se CIERRA, como el botón ☰.</summary>
    private const double NavCollapseWidth = 170;
    /// <summary>Tope de apertura: apenas ~9% más que el default (256), no una anchura de pantalla.</summary>
    private const double NavMaxWidth = 280;
    private double _navDragStartWidth;
    /// <summary>Arrastre acumulado desde el inicio del drag (para abrir desde el panel cerrado).</summary>
    private double _navDragDx;

    /// <summary>
    /// Navbar resizable: el separador sobre el borde derecho del panel lo achica o
    /// agranda con el mouse. Tirarlo por debajo de <see cref="NavCollapseWidth"/> lo
    /// cierra como si se tocara el botón ☰, y al reabrir recupera el ancho previo
    /// (igual que el sidebar de VS Code): el cierre nunca "pierde" el ancho elegido.
    /// </summary>
    private void SetupNavResizing()
    {
        NavigationViewControl.OpenPaneLength = Math.Clamp(
            _settingsService.Get("nav.width", NavDefaultWidth), NavCollapseWidth, NavMaxWidth);

        NavResizeThumb.DragStarted += (_, _) =>
        {
            _navDragStartWidth = NavigationViewControl.OpenPaneLength;
            _navDragDx = 0;
            NavResizeRail.Opacity = 1;
        };
        NavResizeThumb.DragDelta += (_, e) =>
        {
            _navDragDx += e.HorizontalChange;
            if (!NavigationViewControl.IsPaneOpen)
            {
                // Panel cerrado: estirar el separador hacia la derecha lo VUELVE a
                // abrir (mismo efecto que el ☰). El resto del arrastre sigue
                // achicando/agrandando con el ancho recuperado.
                if (_navDragDx > 10)
                    NavigationViewControl.IsPaneOpen = true;
                return;
            }
            double ancho = NavigationViewControl.OpenPaneLength + e.HorizontalChange;
            if (ancho < NavCollapseWidth)
            {
                // "Se achicó hasta cierto punto": mismo efecto que el botón ☰ de
                // cerrar, y el ancho vuelve al previo para recuperarlo al reabrir.
                NavigationViewControl.OpenPaneLength = _navDragStartWidth;
                NavigationViewControl.IsPaneOpen = false;
                return;
            }
            NavigationViewControl.OpenPaneLength = Math.Clamp(ancho, NavCollapseWidth, NavMaxWidth);
            UpdateNavResizeThumb();
        };
        NavResizeThumb.DragCompleted += (_, _) =>
        {
            if (NavigationViewControl.IsPaneOpen)
                _settingsService.Set("nav.width", NavigationViewControl.OpenPaneLength);
            NavResizeRail.Opacity = 0;
            UpdateNavResizeThumb();
        };
        NavResizeHost.PointerEntered += (_, _) => NavResizeRail.Opacity = 1;
        NavResizeHost.PointerExited += (_, _) => NavResizeRail.Opacity = 0;

        // El cursor de doble flecha lo pone el propio host (NavResizeSplitter): el
        // ProtectedCursor de UIElement es protected y solo una subclase puede pedirlo.

        NavigationViewControl.PaneOpened += (_, _) => { UpdateNavResizeThumb(); RefreshNavBlur(); };
        NavigationViewControl.PaneClosed += (_, _) => { UpdateNavResizeThumb(); RefreshNavBlur(); };
        NavigationViewControl.DisplayModeChanged += (_, _) => { UpdateNavResizeThumb(); RefreshNavBlur(); };
        UpdateNavResizeThumb();
    }

    /// <summary>
    /// Reancla los parches del desenfoque cuando el menú se abre o se cierra. Al cambiar
    /// el ancho del panel, el contenido se re-acomoda: los parches viejos quedan medidos
    /// con la geometría anterior y su desenfoque se veía como una franja "pegada" detrás
    /// del rail (y desaparecía al cambiar de página, que sí rearma la lista).
    ///
    /// Se repite una vez más al terminar la animación del panel (~250 ms): medir en el
    /// mismo tick devuelve la anchura vieja.
    /// </summary>
    private void RefreshNavBlur()
    {
        // Con el menú cerrado el panel se sigue midiendo con el ancho abierto: se le dice a la
        // capa hasta dónde puede dibujar el parche (el rail), para que no quede una franja
        // desenfocada de 256 px detrás de los iconos.
        PanelBlurLayer.SetNavPaneClip(NavigationViewControl.IsPaneOpen
            ? 0
            : NavigationViewControl.CompactPaneLength);
        PanelBlurLayer.PanelsChanged();
        try
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = System.TimeSpan.FromMilliseconds(260);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                try
                {
                    timer.Stop();
                    PanelBlurLayer.PanelsChanged();
                }
                catch { }
            };
            timer.Start();
        }
        catch { }
    }

    /// <summary>
    /// Sigue con el separador el borde derecho del panel: con el navbar abierto, el
    /// borde del panel; con el navbar cerrado, el borde del strip compacto (para poder
    /// abrir estirando). Se recoloca al abrir, cerrar o redimensionar.
    /// </summary>
    private void UpdateNavResizeThumb()
    {
        // Siempre visible: también con el panel cerrado, sobre el borde del strip
        // compacto, para poder ABRIR estirando el separador.
        NavResizeHost.Visibility = Visibility.Visible;
        double borde = NavigationViewControl.IsPaneOpen
            ? NavigationViewControl.OpenPaneLength
            : NavigationViewControl.CompactPaneLength;
        NavResizeHost.Margin = new Thickness(
            Math.Max(0, borde - NavResizeHost.Width / 2), 0, 0, 0);
    }

    private void OnLanguageChanged()
    {
        ApplyLanguageButton();
        TranslateNavbar();
        ApplyUpdateIndicator();
        if (ContentFrame.Content is FrameworkElement fe)
            I18n.ApplyToVisualTree(fe);

        // Las páginas se re-arman al cambiar de idioma (algunas en forma asincrónica):
        // las pasadas diferidas cubren ese contenido que todavía no existe.
        ScheduleTranslationSweeps();
    }

    /// <summary>
    /// Arranca las pasadas de traducción diferidas sobre la página actual. Se llama
    /// al navegar y al cambiar de idioma.
    /// </summary>
    private void ScheduleTranslationSweeps()
    {
        _translatePassesLeft = TranslateMaxPasses;
        _translateQuietPasses = 0;

        _translateTimer ??= DispatcherQueue.CreateTimer();
        _translateTimer.Interval = TimeSpan.FromMilliseconds(TranslatePassIntervalMs);
        _translateTimer.IsRepeating = true;
        _translateTimer.Tick -= TranslateSweep_Tick;
        _translateTimer.Tick += TranslateSweep_Tick;
        _translateTimer.Start();
    }

    private void TranslateSweep_Tick(DispatcherQueueTimer sender, object args)
    {
        if (ContentFrame.Content is not FrameworkElement page || _translatePassesLeft <= 0)
        {
            sender.Stop();
            return;
        }

        bool firstPass = _translatePassesLeft == TranslateMaxPasses;
        _translatePassesLeft--;
        var pass = I18n.ApplyToVisualTree(page);
        _translateQuietPasses = pass.Changed ? 0 : _translateQuietPasses + 1;

        // Volcado de lo que hay en pantalla (ventana completa: navbar + página): sin
        // poder mirar la UI, es la única evidencia de qué texto quedó sin traducir y
        // por qué. Se hace en la primera pasada y al cerrar, no en todas.
        if (firstPass) DumpVisibleTexts("primera");

        // Corte: la página dejó de producir texto nuevo, o se agotó la ventana de
        // tiempo (contenido que puede tardar: sondeos de hardware, listas grandes).
        if (_translateQuietPasses < TranslateQuietPasses && _translatePassesLeft > 0) return;

        sender.Stop();
        I18nDiagnostics.RecordPass(page.GetType().Name, pass);
        DumpVisibleTexts($"final {page.GetType().Name}");
    }

    /// <summary>
    /// Deja en %LocalAppData%\WHPO\i18n-pagina.log qué textos tiene la ventana ahora
    /// mismo y qué se aplicó a cada uno (clave traducida, clave sin traducción para el
    /// idioma activo, o texto que no es clave). Es diagnóstico: cualquier error acá no
    /// puede tocar la UI.
    /// </summary>
    private void DumpVisibleTexts(string phase)
    {
        try
        {
            if (Content is not DependencyObject root) return;
            I18n.TraceEnabled = true;
            I18n.TraceLines.Clear();
            try { I18n.ApplyToVisualTree(root); }
            finally { I18n.TraceEnabled = false; }
            I18nDiagnostics.RecordPageDump($"{phase} | idioma={I18n.Current}", I18n.TraceLines);
        }
        catch
        {
            I18n.TraceEnabled = false;
        }
    }

    // ===== Actualizaciones de la app (navbar) =====

    /// <summary>Último estado conocido del chequeo de actualizaciones (para compartir con otras vistas).</summary>
    public AppUpdateInfo? LatestUpdate => _latestUpdate;

    /// <summary>
    /// Se dispara cada vez que cambia el estado del chequeo de actualizaciones o se
    /// re-aplica el indicador (al completar el check y al cambiar de idioma). Lo usa
    /// ConfiguracionPage para sincronizar su pestaña interna "Actualizaciones".
    /// </summary>
    public event Action? AppUpdateStateChanged;

    /// <summary>True si la build instalada es más nueva que la última release publicada (build de desarrollo).</summary>
    public bool IsDevelopmentBuild => _latestUpdate?.Status == AppUpdateStatus.DevelopmentBuild;

    /// <summary>
    /// Chequeo de actualizaciones al abrir la app. Es el ÚNICO flujo de actualización
    /// del arranque y cubre todo: la app (si hay versión más nueva en el repo muestra
    /// el botón "Actualizar" sobre el borde de la ventana (barra de título); si la
    /// build está adelantada al repo,
    /// "Versión X en desarrollo") y los packs de idioma instalados cuya fuente quedó
    /// vieja, que se refrescan en silencio si hay una versión más nueva publicada.
    /// Asíncrono y silencioso: nada de esto bloquea ni molesta al arranque.
    /// </summary>
    public void BeginUpdateCheck()
    {
        if (_updateCheckStarted) return;
        _updateCheckStarted = true;
        _ = CheckUpdatesAsync();
    }

    private async Task CheckUpdatesAsync()
    {
        try
        {
            var info = await Task.Run(() => _appUpdateService.CheckForUpdatesAsync());
            _latestUpdate = info;
            ApplyUpdateIndicator();
        }
        catch (Exception ex)
        {
            // El fallo del chequeo no debe molestar al arranque: solo se loguea.
            _loggingService.LogWarning($"MainWindow: chequeo de actualizaciones falló: {ex.Message}");
        }

        // Segunda pata del flujo único: packs de idioma desactualizados se re-bajan
        // solos (solo si el catálogo publicó una versión más nueva del pack). Los
        // componentes del Workshop se actualizan aparte, solo con su opción activa
        // (ver AutoUpdateOnStartupAsync).
        try
        {
            await LanguagePacks.RefreshOutdatedAsync(_loggingService);
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: refresco de packs de idioma falló: {ex.Message}");
        }

        // "Actualizar automáticamente" (Configuración → Actualizaciones): al abrir la
        // app, si hay una versión nueva publicada se descarga e instala sola. Los
        // componentes del Workshop solo se actualizan solos si además está activo
        // "Actualizar componentes automáticamente".
        try
        {
            if (_settingsService.Get("updates.autoUpdate", false))
                await AutoUpdateOnStartupAsync();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: actualización automática: {ex.Message}");
        }
    }

    /// <summary>
    /// True si "Actualizar componentes automáticamente" está activo. Es una opción
    /// aparte que vive dentro de "Actualizar automáticamente": sin las dos activas,
    /// los componentes del Workshop no se tocan solos.
    /// </summary>
    private bool AutoUpdateComponentsEnabled
        => _settingsService.Get("updates.autoUpdate", false)
           && _settingsService.Get("updates.autoComponents", false);

    /// <summary>
    /// Actualización automática al abrir la app (opción "Actualizar automáticamente" de
    /// Configuración → Actualizaciones). Si hay una versión nueva de WinForge, descarga
    /// el MSI y lo instala sin preguntar (el instalador reabre la app al terminar). Los
    /// componentes del Workshop solo se actualizan si además está activo "Actualizar
    /// componentes automáticamente" (y solo a versiones con la badge "Estable"). Corre
    /// en segundo plano después del chequeo del arranque; un fallo se loguea y no
    /// frena la app.
    /// </summary>
    private async Task AutoUpdateOnStartupAsync()
    {
        var info = _latestUpdate;
        if (info != null && info.Status == AppUpdateStatus.UpdateAvailable
            && !string.IsNullOrWhiteSpace(info.DownloadUrl))
        {
            _loggingService.LogInfo($"Actualización automática: instalando WinForge v{info.LatestVersion}.");
            // InstallUpdateAsync actualiza primero los componentes si la opción está
            // activa y después lanza el MSI.
            await InstallUpdateAsync(info);
            return;
        }

        // La app ya está al día (o es una build en desarrollo): los componentes se
        // actualizan solos solo si su opción está activa.
        if (AutoUpdateComponentsEnabled)
            await UpdateComponentsBeforeAppUpdateAsync();
    }

    /// <summary>
    /// Aplica el estado del último chequeo al botón "Actualizar" de la barra de
    /// título (pastilla de acento + tooltip + visibilidad). Se re-aplica al cambiar
    /// de idioma para retraducir el texto.
    /// </summary>
    private void ApplyUpdateIndicator()
    {
        try
        {
            var info = _latestUpdate;
            AppUpdateStateChanged?.Invoke();

            // En pantalla completa (F11) el botón no tiene barra donde vivir: queda
            // oculto hasta salir — ToggleFullScreen vuelve a llamar a este método para
            // reponerlo con el estado del último chequeo.
            if (_isFullScreen)
            {
                UpdateButton.Visibility = Visibility.Collapsed;
                return;
            }

            if (info == null)
            {
                UpdateButton.Visibility = Visibility.Collapsed;
                return;
            }

            switch (info.Status)
            {
                case AppUpdateStatus.UpdateAvailable:
                    // Botón "Actualizar" en el ACENTO del tema (UpdateButtonBrush +
                    // UpdateButtonForegroundBrush de los diccionarios de App.xaml): cada tema
                    // con fondo propio lo pinta con el color de su imagen (menta en Aurora,
                    // naranja en Brasa, turquesa en Marea) y los clásicos
                    // con el azul de la app. Con SetValue (no ClearValue): ClearValue BORRARÍA
                    // el valor local del XAML y el botón caería al estilo default (azul/gris).
                    // Los pinceles salen de ThemeBrushes (LIVE): al cambiar de tema,
                    // ThemeBrushes.Refresh muta su Color y la pastilla se repinta sola.
                    // También se re-afirman los overrides de hover/pressed en
                    // Button.Resources — en "Desarrollo" se quitan para usar el hover default.
                    UpdateTextPanel.Visibility = Visibility.Visible;
                    UpdateButtonText.Text = I18n.T("Actualizar");
                    UpdateButtonText.Foreground = ThemeBrushes.Get("UpdateButtonForegroundBrush");
                    UpdateButtonIconGlyph.Glyph = "\uE896"; // descarga
                    UpdateButtonIconGlyph.Foreground = ThemeBrushes.Get("UpdateButtonForegroundBrush");
                    UpdateButtonIconGlyph.Visibility = Visibility.Visible;
                    UpdateButton.Background = ThemeBrushes.Get("UpdateButtonBrush");
                    UpdateButton.BorderBrush = ThemeBrushes.Get("UpdateButtonBrush");
                    UpdateButton.BorderThickness = new Thickness(0);
                    UpdateButton.Resources["ButtonBackgroundPointerOver"] = ThemeBrushes.Get("UpdateButtonPointerOverBrush");
                    UpdateButton.Resources["ButtonBackgroundPressed"] = ThemeBrushes.Get("UpdateButtonPressedBrush");
                    ToolTipService.SetToolTip(UpdateButton, I18n.T("Actualizar a {0}", $"v{info.LatestVersion}"));
                    UpdateButton.Visibility = Visibility.Visible;
                    break;

                case AppUpdateStatus.DevelopmentBuild:
                    // Build adelantada al repo: pastilla de BOTÓN secundario (gris medio
                    // con borde, visible sobre la barra en ambos temas — CardBackground
                    // era idéntico al fondo y no se veía) con el texto "Desarrollo".
                    // Se quitan los overrides de hover verdes para que use los del tema.
                    UpdateTextPanel.Visibility = Visibility.Visible;
                    UpdateButtonText.Text = I18n.T("Desarrollo");
                    UpdateButtonText.Foreground = ThemeBrushes.Get("PrimaryTextBrush");
                    UpdateButtonIconGlyph.Glyph = "\uE946"; // info
                    UpdateButtonIconGlyph.Foreground = ThemeBrushes.Get("SecondaryTextBrush");
                    UpdateButtonIconGlyph.Visibility = Visibility.Visible;
                    // Alto: el mismo que la pastilla verde (Height=30 del XAML, compartido por
                    // los dos estados). El borde de 1 px NO cambia el alto exterior —Height es
                    // fijo— pero se fija explícitamente en vez de ClearValue para que no quede
                    // al azar del estilo default: el color sí se limpia para tomar el borde del
                    // tema (ButtonBorderBrush).
                    UpdateButton.Background = ThemeBrushes.Get("CardBorderBrush");
                    UpdateButton.ClearValue(Microsoft.UI.Xaml.Controls.Button.BorderBrushProperty);
                    UpdateButton.BorderThickness = new Thickness(1);
                    UpdateButton.Resources.Remove("ButtonBackgroundPointerOver");
                    UpdateButton.Resources.Remove("ButtonBackgroundPressed");
                    ToolTipService.SetToolTip(UpdateButton, I18n.T("Versión {0} en desarrollo", $"v{AppUpdateService.CurrentVersionDisplay()}"));
                    UpdateButton.Visibility = Visibility.Visible;
                    break;

                default:
                    UpdateButton.Visibility = Visibility.Collapsed;
                    break;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: indicador de actualización: {ex.Message}");
        }
    }

    /// <summary>
    /// Aplica el tipo de letra símbolo (Segoe Fluent Icons) a los íconos creados en
    /// código. Se resuelve de los recursos del tema por si el recurso no está.
    /// </summary>
    private static Microsoft.UI.Xaml.Media.FontFamily SymbolFontFamily()
    {
        if (WinUIApp.Current.Resources.TryGetValue("SymbolThemeFontFamily", out var resource)
            && resource is Microsoft.UI.Xaml.Media.FontFamily ff)
        {
            return ff;
        }
        return new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons");
    }

    private NavigationViewItem? FindNavItem(string tag)
    {
        foreach (var item in AllNavItems())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        return null;
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        var info = _latestUpdate;
        if (info == null || UpdateButton.XamlRoot == null) return;

        // Build en desarrollo: no hay nada que instalar, solo informar.
        if (info.Status == AppUpdateStatus.DevelopmentBuild)
        {
            var devDialog = new ContentDialog
            {
                XamlRoot = UpdateButton.XamlRoot,
                Title = I18n.T("Versión {0} en desarrollo", $"v{AppUpdateService.CurrentVersionDisplay()}"),
                Content = I18n.T("Estás usando una versión en desarrollo ({0}): todavía no se publicó una versión estable más nueva en el repositorio.", $"v{AppUpdateService.CurrentVersionDisplay()}"),
                CloseButtonText = I18n.T("Cerrar"),
                DefaultButton = ContentDialogButton.Close
            };
            await devDialog.ShowAsync();
            return;
        }

        if (info.Status != AppUpdateStatus.UpdateAvailable) return;

        if (string.IsNullOrWhiteSpace(info.DownloadUrl))
        {
            var noInstaller = new ContentDialog
            {
                XamlRoot = UpdateButton.XamlRoot,
                Title = I18n.T("Actualizar WinForge"),
                Content = I18n.T("No se encontró el instalador en la release. Descargalo manualmente desde el repositorio."),
                CloseButtonText = I18n.T("Cerrar"),
                DefaultButton = ContentDialogButton.Close
            };
            await noInstaller.ShowAsync();
            return;
        }

        var confirm = new ContentDialog
        {
            XamlRoot = UpdateButton.XamlRoot,
            Title = I18n.T("Actualizar WinForge"),
            Content = I18n.T("Se descargará la versión {0} y la app se cerrará para instalarla. ¿Continuar?", info.LatestVersion),
            PrimaryButtonText = I18n.T("Actualizar"),
            CloseButtonText = I18n.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        await InstallUpdateAsync(info);
    }

    /// <summary>
    /// Flujo de instalación compartido (navbar, Configuración y actualización automática):
    /// guarda la línea de relanzamiento, descarga el MSI en background y lanza la
    /// instalación silenciosa. Antes actualiza los componentes del Workshop si la opción
    /// "Actualizar componentes automáticamente" está activa. La app se cierra sola (el MSI
    /// la mata al reemplazar archivos y el CustomAction la reabre al terminar). Devuelve
    /// false si falló la descarga.
    /// </summary>
    public async Task<bool> InstallUpdateAsync(AppUpdateInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl)) return false;
        try
        {
            // Los componentes se actualizan solos solo con su opción activada.
            if (AutoUpdateComponentsEnabled)
                await UpdateComponentsBeforeAppUpdateAsync();

            var restartArg = App.Services.GetRequiredService<IPostUpdateRestartService>().PrepareRestartArg();
            var outcome = await Task.Run(() =>
                _appUpdateService.DownloadAndLaunchInstaller(info.DownloadUrl!, AppUpdateService.MsiPath, restartArg));

            if (outcome.Launched)
            {
                // El MSI cierra WinForge con taskkill al reemplazar archivos. El cierre
                // tiene que ser REAL: con "Minimizar a la bandeja" activo (predeterminado),
                // Close() sin este flag cancela el cierre y oculta la ventana, y el taskkill
                // después mata el proceso sin correr la limpieza de OnWindowClosed
                // (WLAN, GameBoost, ventiladores, sensores y mutex).
                await Task.Delay(500);
                _forceClosePending = true;
                try
                {
                    Close();
                }
                catch
                {
                    _forceClosePending = false;
                    throw;
                }
                return true;
            }

            // Sin este aviso, pulsar «Instalar actualización» no mostraba nada cuando la
            // descarga fallaba: el usuario creía que el botón estaba roto.
            await ShowUpdateInstallFailureAsync(outcome.NoConnection);
            return false;
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: actualizar: {ex.Message}");
            await ShowUpdateInstallFailureAsync(NetworkError.IsConnectionFailure(ex));
            return false;
        }
    }

    /// <summary>
    /// Actualiza los componentes descargados del Workshop (solo con la opción
    /// "Actualizar componentes automáticamente" activa): busca en el catálogo la
    /// versión más nueva con la badge "Estable" y la instala. Se llama antes de lanzar
    /// el instalador de la app y al abrir la app cuando ya está al día.
    /// Es best-effort: si no hay conexión, falla o tarda demasiado, la actualización de
    /// la app sigue igual y los componentes se pueden actualizar a mano desde el Workshop.
    /// </summary>
    private async Task UpdateComponentsBeforeAppUpdateAsync()
    {
        try
        {
            var catalog = App.Services.GetRequiredService<WHPO.Core.Services.ComponentCatalogService>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.Run(async () =>
            {
                var refreshed = await catalog.UpdateInstalledComponentsAsync(stableOnly: true, cts.Token);
                if (!refreshed)
                    _loggingService.LogInfo("Actualizar componentes: quedaron como estaban (sin catálogo en línea).");
            }, cts.Token);
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Actualizar componentes: {ex.Message}");
        }
    }

    /// <summary>
    /// Aviso de actualización que no se pudo lanzar. El texto distingue la falta de
    /// conexión de un fallo local (disco, permisos, msiexec): culpar a la red siempre
    /// mandaba al usuario a revisar el router cuando el problema era otro.
    /// </summary>
    private async Task ShowUpdateInstallFailureAsync(bool noConnection)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = I18n.T("Actualizar WinForge"),
                Content = noConnection
                    ? I18n.T("No se pudo descargar la actualización: revisá tu conexión a internet e intentá de nuevo.")
                    : I18n.T("No se pudo iniciar la actualización. Probá de nuevo o descargá la versión a mano desde GitHub."),
                CloseButtonText = I18n.T("Cerrar"),
                DefaultButton = ContentDialogButton.Close
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"MainWindow: aviso de actualización fallida: {ex.Message}");
        }
    }

    // ===== Navbar: traducción determinista por colección lógica =====

    // tag → texto fuente en español (capturado la primera vez que se ve el ítem,
    // antes de cualquier traducción). Siempre se traduce desde ese texto fuente.
    private readonly Dictionary<string, string> _navEsByTag = new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<NavigationViewItem> AllNavItems()
    {
        foreach (var item in NavigationViewControl.MenuItems.OfType<NavigationViewItem>())
            yield return item;
        foreach (var item in NavigationViewControl.FooterMenuItems.OfType<NavigationViewItem>())
            yield return item;
    }

    private void TranslateNavbar()
    {
        try
        {
            foreach (var item in AllNavItems())
            {
                if (item.Tag is not string tag) continue;
                if (!_navEsByTag.TryGetValue(tag, out var es))
                {
                    if (item.Content is not string s) continue;
                    _navEsByTag[tag] = s;
                    es = s;
                }
                var translated = I18n.T(es);
                if (item.Content is string cur)
                {
                    if (!string.Equals(translated, cur, StringComparison.Ordinal))
                        item.Content = translated;
                }
                else if (FindNavTextBlock(item.Content) is TextBlock tb)
                {
                    // Content ya es el Grid del botón ⋮: traducir el TextBlock interno.
                    if (!string.Equals(translated, tb.Text, StringComparison.Ordinal))
                        tb.Text = translated;
                }
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error traduciendo el navbar: {ex.Message}");
        }
    }

    /// <summary>Busca el TextBlock del nombre dentro del Content (Grid del botón ⋮).</summary>
    private static TextBlock? FindNavTextBlock(object? content)
        => content is Grid g ? g.Children.OfType<TextBlock>().FirstOrDefault() : null;

    /// <summary>
    /// Reemplaza el Content (texto) de cada pestaña por un Grid: nombre a la
    /// izquierda + botón "⋮" al extremo derecho. El botón abre un menú para
    /// desinstalar el componente. Las pestañas core no llevan botón: no se pueden
    /// desinstalar.
    /// </summary>
    private void AttachNavItemMenus()
    {
        foreach (var item in AllNavItems())
        {
            if (item.Tag is not string tag) continue;
            // El set core no lleva botón ⋮ (no se puede ocultar).
            if (ComponentRegistry.CoreTags.Contains(tag)) continue;
            if (item.Content is not string s) continue; // ya transformado
            _navEsByTag[tag] = s;

            var tb = new TextBlock
            {
                Text = s,
                VerticalAlignment = VerticalAlignment.Center
            };
            // Botón ⋮ compacto (glyph E712 "More" de Segoe MDL2, los tres puntitos
            // estándar de Windows): sin fondo ni borde, pegado al extremo derecho.
            // Se muestra SOLO al pasar el mouse sobre la pestaña (PointerEntered).
            var moreBtn = new Microsoft.UI.Xaml.Controls.Button
            {
                Content = new FontIcon
                {
                    Glyph = "\uE712",
                    FontSize = 12,
                    VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center
                },
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Microsoft.UI.Xaml.Thickness(0),
                // Sin padding derecho: el glyph queda lo más pegado posible al borde.
                Padding = new Microsoft.UI.Xaml.Thickness(2, 0, 0, 0),
                CornerRadius = new Microsoft.UI.Xaml.CornerRadius(4),
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right,
                VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
                MinWidth = 20,
                MinHeight = 22,
                Tag = tag,
                // Opacity 0 (no Collapsed): el botón siempre ocupa su lugar a la
                // derecha, así el texto no se corre al aparecer/desaparecer.
                Opacity = 0,
                IsHitTestVisible = false
            };
            // Tapped (no Click/PointerPressed): TappedRoutedEventArgs permite marcar
            // Handled para que el tap en ⋮ no navegue a la pestaña, y el menú se abre
            // después del release completo (con PointerPressed el flyout se cerraba
            // apenas se soltaba el botón).
            moreBtn.Tapped += NavItemMore_Tapped;

            // El ContentPresenter del NavigationViewItem alinea a la izquierda por
            // defecto: con HorizontalContentAlignment=Stretch el contenido ocupa todo
            // el ancho de la pestaña (el estilo por defecto ya lo deja en Stretch).
            item.HorizontalContentAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch;
            var grid = new Microsoft.UI.Xaml.Controls.Grid
            {
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
                // El template de WinUI envuelve el contenido en un ContentGrid con
                // Margin="0,0,14,0" fijo (espacio para el chevron/scrollbar): margen
                // derecho negativo para recuperar esos 14px y que el botón ⋮ quede
                // pegado a la pared del navbar en vez de flotar 18px antes.
                Margin = new Microsoft.UI.Xaml.Thickness(0, 0, -14, 0)
            };
            grid.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition { Width = new Microsoft.UI.Xaml.GridLength(1, Microsoft.UI.Xaml.GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new Microsoft.UI.Xaml.Controls.ColumnDefinition { Width = Microsoft.UI.Xaml.GridLength.Auto });
            Microsoft.UI.Xaml.Controls.Grid.SetColumn(tb, 0);
            Microsoft.UI.Xaml.Controls.Grid.SetColumn(moreBtn, 1);
            grid.Children.Add(tb);
            grid.Children.Add(moreBtn);
            // Hover: el ⋮ aparece (opacidad 1) al entrar el mouse a la pestaña y
            // desaparece al salir. Cuando está oculto no recibe clics.
            void ShowMore(bool show)
            {
                moreBtn.Opacity = show ? 1 : 0;
                moreBtn.IsHitTestVisible = show;
            }
            item.PointerEntered += (s, e) => ShowMore(true);
            item.PointerExited += (s, e) => ShowMore(false);
            moreBtn.PointerEntered += (s, e) => ShowMore(true);
            moreBtn.PointerExited += (s, e) => ShowMore(false);
            item.Content = grid;
        }
    }

    /// <summary>
    /// Menú del botón ⋮ de una pestaña. Si el componente no está instalado, solo
    /// ofrece ir al Workshop. Si está instalado, ofrece desinstalarlo (no hay forma
    /// de esconder una pestaña sin desinstalar el componente).
    /// </summary>
    private void NavItemMore_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        e.Handled = true; // que el tap no navegue a la pestaña
        if (sender is not Microsoft.UI.Xaml.Controls.Button btn || btn.Tag is not string tag) return;
        var menu = new MenuFlyout();
        // No instalado (nunca instalado o desinstalado): el único sentido es
        // mandarlo al Workshop. Desinstalar no aplica.
        bool removed = _componentRegistry.IsBuiltin(tag)
            && _settingsService.Get("builtin.removed." + tag, _componentRegistry.RequiresInstall(tag));
        if (removed)
        {
            var go = new MenuFlyoutItem { Text = I18n.T("Ir al Workshop") };
            go.Click += (s, e2) => _navigationService.NavigateTo("workshop");
            menu.Items.Add(go);
            menu.ShowAt(btn);
            return;
        }

        // "Desinstalar" para todo lo que no es core (los core ni siquiera tienen ⋮).
        // Integrados de fábrica: la pestaña sale del navbar hasta reinstalarla desde
        // el Workshop. Descargados: desinstalación real (catálogo + registro).
        var uninstall = new MenuFlyoutItem { Text = I18n.T("Desinstalar") };
        uninstall.Foreground = Feedback.ErrorBrush; // acción destructiva: en rojo
        uninstall.Click += (s, e2) => _ = UninstallNavItemAsync(tag);
        menu.Items.Add(uninstall);

        menu.ShowAt(btn);
    }

    /// <summary>
    /// "Desinstalar" desde el menú ⋮ de una pestaña. Los componentes descargados se
    /// desinstalan de verdad (catálogo + registro, el navbar se reconcilia solo); los
    /// integrados de fábrica se quitan del navbar con "builtin.removed.<id>" y el
    /// Workshop ofrece "Reinstalar". Los core no llegan acá (no tienen botón ⋮).
    /// </summary>
    private async Task UninstallNavItemAsync(string tag)
    {
        try
        {
            if (Content.XamlRoot is null) return;
            var comp = _componentRegistry.Find(tag);
            bool isBuiltin = comp is BuiltinComponent;
            string name = I18n.T(comp?.Name ?? tag);

            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = I18n.T("Desinstalar componente"),
                Content = isBuiltin
                    ? I18n.T("¿Desinstalar “{0}”? La pestaña desaparece del navbar. Podés volver a instalarla desde el Workshop cuando quieras.", name)
                    : I18n.T("¿Desinstalar “{0}”? La pestaña desaparece del navbar y el componente se libera por completo al reiniciar la app. Podés reinstalarlo desde acá cuando quieras.", name),
                PrimaryButtonText = I18n.T("Desinstalar"),
                CloseButtonText = I18n.T("Cancelar"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            if (isBuiltin)
            {
                _settingsService.Set("builtin.removed." + tag, true);
                _settingsService.Save();
                // Changed + Removed: cierra la pestaña abierta (si era la de este
                // componente) y reconcilia el navbar. Visibilidad después de la
                // posible navegación para que el ítem no titile.
                _componentRegistry.NotifyRemoved(tag);
                ApplyNavigationVisibility();
            }
            else
            {
                App.Services.GetRequiredService<WHPO.Core.Services.ComponentCatalogService>().Uninstall(tag);
                _componentRegistry.Unregister(tag); // Changed → el navbar se reconcilia
            }
            _loggingService.LogInfo($"Navbar: pestaña '{tag}' desinstalada desde el menú ⋮ (integrado={isBuiltin}).");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error desinstalando pestaña {tag}: {ex.Message}");
        }
    }

    private void ApplyLanguageButton()
    {
        LanguageFlagImage.Source = Flags.GetImage(I18n.Current)?.Source;
        LanguageNameText.Text = I18n.Current;
    }

    private void LanguageButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ShowLanguageMenu();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Idiomas: no se pudo abrir el menú de idiomas: {ex.Message}");
        }
    }

    /// <summary>
    /// Menú de idiomas del navbar: los disponibles (embebidos + packs instalados) para
    /// elegir, los descargables (se bajan y se activan al elegirlos) y la opción de quitar
    /// los packs instalados.
    ///
    /// La lista de idiomas ya está definida en la app (LanguagePacks), así que el menú se
    /// arma al instante y no consulta el repo para mostrarse; los datos del pack se piden
    /// recién al instalar uno.
    /// </summary>
    private void ShowLanguageMenu()
    {
        // TODOS los idiomas con la misma fila: bandera + nombre, y a la derecha la acción que
        // corresponda (✓ activo · X quitar · descarga con spinner). Los descargables ya no son
        // ítems distintos: antes perdían la bandera, llevaban el peso en el texto y el "botón"
        // de descarga era el ícono mismo (no había forma de distinguir acción de identidad).
        var rows = new StackPanel { Spacing = 4, Width = 260 };

        foreach (var code in I18n.Languages)
            rows.Children.Add(BuildLanguageRow(code, entry: null));

        var downloadable = LanguagePacks.Downloadable();
        if (downloadable.Count > 0 && I18n.Languages.Any())
            rows.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(2, 3, 2, 3),
                Background = ThemeBrushes.Get("SensorGridLineBrush")
            });
        foreach (var entry in downloadable)
            rows.Children.Add(BuildLanguageRow(entry.Code, entry));

        // Tope VERTICAL: con 20 idiomas la lista mide ~800 px y el menú se comía la
        // pantalla (y se cortaba sin poder llegar al final). La lista vive en un
        // ScrollViewer de alto acotado: se ven diez filas y el resto se recorre con la
        // rueda.
        //
        // CANALETA para la barra: en WinUI la barra de scroll se DIBUJA ENCIMA del
        // contenido, así que con el ancho justo (260) tapaba el borde derecho de las
        // cards mientras había scroll. El ScrollViewer mide 260 + 2 canaletas y el padding
        // deja las filas en sus mismos 260, centradas: la barra pasa por el hueco de la
        // derecha y no pisa ninguna card, sin dejar el contenido pegado a un lado.
        const double ScrollbarGutter = 14;
        var scroll = new ScrollViewer
        {
            Content = rows,
            Width = 260 + ScrollbarGutter * 2,
            Padding = new Thickness(ScrollbarGutter, 0, ScrollbarGutter, 0),
            MaxHeight = 440,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var flyout = new Flyout
        {
            Content = scroll,
            FlyoutPresenterStyle = BuildLanguageFlyoutStyle()
        };
        // El menú se rearma EN CALIENTE (al elegir un idioma, al quitar un pack, al terminar
        // una descarga): el flyout anterior se cierra antes de mostrar el nuevo para que no
        // queden dos menús abiertos superpuestos.
        var previous = _languageFlyout;
        _languageFlyout = flyout;
        LanguageButton.Flyout = flyout;
        if (previous != null)
        {
            try { previous.Hide(); } catch { }
        }
        flyout.ShowAt(LanguageButton);
    }

    /// <summary>Menú de idiomas abierto: es el que se cierra cuando el menú se rearma en caliente.</summary>
    private Flyout? _languageFlyout;

    /// <summary>
    /// Fila del menú de idiomas: bandera + nombre (el nombre es el botón que lo activa) y, a la
    /// derecha, la acción del estado: ✓ si es el idioma activo (+ X si es un pack descargado:
    /// al terminar la descarga la app activa el idioma, y sin esto la X nunca se vería),
    /// X si es un pack instalado inactivo, y el botón de descarga —que se convierte en
    /// spinner mientras baja— si el idioma todavía no está. Los embebidos no se pueden quitar.
    /// </summary>
    private FrameworkElement BuildLanguageRow(string code, LanguageCatalogEntry? entry)
    {
        bool active = string.Equals(code, I18n.Current, StringComparison.OrdinalIgnoreCase);
        bool builtin = I18n.BuiltinLanguages.Contains(code, StringComparer.OrdinalIgnoreCase);
        bool installed = !builtin && LanguagePacks.IsInstalled(code);

        var grid = new Grid
        {
            ColumnSpacing = 8,
            Padding = new Thickness(8, 4, 6, 4),
            CornerRadius = new CornerRadius(6),
            Background = ThemeBrushes.GetSurface("CardBackgroundBrush")
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var flag = Flags.GetImage(code);
        if (flag is not null) grid.Children.Add(flag);

        var name = new TextBlock
        {
            Text = LanguagePacks.DisplayName(code),
            FontSize = 13,
            FontWeight = active ? WinFontWeights.SemiBold : WinFontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var nameButton = new WinButton
        {
            Content = name,
            Background = new WinBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2, 4, 2, 4),
            HorizontalAlignment = WinHorizontalAlignment.Stretch,
            HorizontalContentAlignment = WinHorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        // El nombre activa el idioma solo si ya está disponible: los descargables usan el
        // botón de descarga de la derecha (el nombre queda igual de visible que en el resto).
        if (entry is null)
            nameButton.Click += (_, _) =>
            {
                I18n.SetLanguage(code, _settingsService);
                ApplyLanguageButton();
                // Re-armar el menú para que la ✓ pase al idioma recién elegido: antes la marca
                // se quedaba en el idioma anterior hasta cerrar y volver a abrir el menú. Va en
                // el próximo turno del dispatcher porque acá se está procesando el clic de una
                // fila del propio desplegable que se reemplaza.
                if (!DispatcherQueue.TryEnqueue(ShowLanguageMenu))
                    ShowLanguageMenu();
            };
        Grid.SetColumn(nameButton, 1);
        grid.Children.Add(nameButton);

        if (active)
        {
            var actions = new StackPanel { Orientation = WinOrientation.Horizontal, Spacing = 2 };
            actions.Children.Add(new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 13,
                Foreground = ThemeBrushes.Get("AccentBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            // Un pack descargado se puede quitar incluso siendo el idioma activo:
            // Remove() vuelve al predeterminado antes de borrarlo. Los embebidos no
            // tienen pack detrás, así que no hay nada que desinstalar.
            if (!builtin)
                actions.Children.Add(CreateLanguageRemoveButton(code));
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);
            return grid;
        }

        if (entry is not null)
        {
            // Descarga: el botón deja lugar al spinner mientras baja (misma celda, mismo
            // tamaño, así la fila no salta). Al terminar, el menú se rearma.
            var spinner = new ProgressRing
            {
                Width = 16,
                Height = 16,
                IsActive = false,
                Visibility = Visibility.Collapsed,
                VerticalAlignment = VerticalAlignment.Center
            };
            var download = new WinButton
            {
                Background = new WinBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new FontIcon { Glyph = "\uE896", FontSize = 13, Foreground = ThemeBrushes.Get("AccentBrush") }
            };
            ToolTipService.SetToolTip(download, I18n.T("Instalar"));
            var action = new StackPanel { Orientation = WinOrientation.Horizontal, Spacing = 2 };
            action.Children.Add(spinner);
            action.Children.Add(download);
            var target = entry;
            download.Click += async (_, _) => await DownloadLanguageAsync(target, spinner, download, name);
            Grid.SetColumn(action, 2);
            grid.Children.Add(action);
            return grid;
        }

        if (installed)
        {
            var remove = CreateLanguageRemoveButton(code);
            Grid.SetColumn(remove, 2);
            grid.Children.Add(remove);
            return grid;
        }

        // Embebido y no activo: no hay acción a la derecha, pero el nombre sigue eligiéndolo.
        Grid.SetColumnSpan(nameButton, 2);
        return grid;
    }

    /// <summary>
    /// Botón X de una fila de idioma: desinstala el pack (si el idioma estaba activo,
    /// Remove() cambia antes al predeterminado), rearma el menú y actualiza el botón del
    /// navbar. Compartido por la fila activa y la fila instalada inactiva.
    /// </summary>
    private WinButton CreateLanguageRemoveButton(string code)
    {
        var remove = new WinButton
        {
            Background = new WinBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12, Foreground = ThemeBrushes.Get("MutedBrush") }
        };
        ToolTipService.SetToolTip(remove, I18n.T("Quitar"));
        remove.Click += (_, _) =>
        {
            if (!LanguagePacks.Remove(code, _settingsService)) return;
            ApplyLanguageButton();
            _loggingService.LogInfo($"Idiomas: pack {code} desinstalado.");
            ShowLanguageMenu();
        };
        return remove;
    }

    /// <summary>Usa el mismo fondo y borde tematizados que los desplegables ComboBox.</summary>
    private static Style BuildLanguageFlyoutStyle()
    {
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(WinControl.BackgroundProperty, ThemeBrushes.Get("ComboBoxDropDownBackground")));
        style.Setters.Add(new Setter(WinControl.BorderBrushProperty, ThemeBrushes.Get("ComboBoxDropDownBorderBrush")));
        style.Setters.Add(new Setter(WinControl.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(WinControl.CornerRadiusProperty, new CornerRadius(8)));
        style.Setters.Add(new Setter(WinControl.PaddingProperty, new Thickness(6)));
        return style;
    }

    /// <summary>
    /// Descarga un pack de idioma desde su fila: mientras baja, el botón de descarga deja
    /// lugar al spinner; al terminar, el idioma queda activo y el menú se rearma (la fila pasa
    /// a "instalado", con su X para quitarlo).
    /// </summary>
    private async Task DownloadLanguageAsync(LanguageCatalogEntry entry, ProgressRing spinner, WinButton download, TextBlock name)
    {
        download.Visibility = Visibility.Collapsed;
        spinner.IsActive = true;
        spinner.Visibility = Visibility.Visible;
        try
        {
            var outcome = await LanguagePacks.DownloadAsync(entry);
            if (outcome.Success)
            {
                I18n.SetLanguage(entry.Code, _settingsService);
                ApplyLanguageButton();
                _loggingService.LogInfo($"Idiomas: pack {entry.Code} v{outcome.Record?.Version} instalado y activado.");
                ShowLanguageMenu();
                return;
            }
            // El motivo lo devuelve el servicio en español fuente: pasa por I18n.T para
            // que «sin conexión» se lea en el idioma activo. El texto completo queda en el
            // tooltip porque la fila es angosta y lo recorta.
            name.Text = I18n.T(outcome.Error ?? LanguagePacks.DisplayName(entry.Code));
            ToolTipService.SetToolTip(name, name.Text);
            _loggingService.LogWarning($"Idiomas: descarga de {entry.Code} fallida: {name.Text}");
        }
        catch (Exception ex)
        {
            name.Text = NetworkError.IsConnectionFailure(ex)
                ? I18n.T(NetworkError.ConnectionHint)
                : ex.Message;
            ToolTipService.SetToolTip(name, name.Text);
            _loggingService.LogWarning($"Idiomas: descarga de {entry.Code}: {ex.Message}");
        }
        finally
        {
            spinner.IsActive = false;
            spinner.Visibility = Visibility.Collapsed;
            download.Visibility = Visibility.Visible;
        }
    }

    private void NavigationViewControl_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        try
        {
            if (args.InvokedItemContainer is NavigationViewItem item && item.Tag is string tag)
            {
                // Un release que cerró un drag no navega (arrastrar ≠ clic).
                if (_dragSuppressClick)
                {
                    _dragSuppressClick = false;
                    return;
                }
                _loggingService.LogInfo($"Navegando a: {tag}");
                // Para páginas de componentes dinámicos: pasar el id por la variable
                // estática del host (Frame.Navigate con parámetro explícito hace
                // fail-fast nativo en WinUI 3: "unexpected parameters"). Los tags
                // core/built-in navegan sin parámetro, como siempre.
                ComponentHostPage.PendingComponentId = tag;
                _navigationService.NavigateTo(tag);
                _loggingService.LogInfo($"Navegación completada: {tag}");
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"Error en NavigationViewControl_ItemInvoked: {ex}", ex);
            // No propagar la excepción
        }
    }

    // ===== Icono y barra de título: logo de WinForge + ventana negra =====

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int attrValue, int attrSize);

    /// <summary>
    /// Aplica esquinas redondeadas (Windows 11) a la ventana del menú de bandeja.
    /// En Windows 10 el atributo se ignora y el menú queda con esquinas cuadradas (normal).
    /// </summary>
    private static void ApplyRoundedMenuCorners(IntPtr hwnd)
    {
        try
        {
            const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
            const int DWMWCP_ROUND = 2;
            int pref = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));

            // Sin el reborde de 1px claro que Windows 11 dibuja alrededor de los menús
            // (a nivel DWM, por fuera de lo que pinta WinForms): sobre el menú oscuro ese
            // filete se ve como un contorno blanco, el mismo problema que tenían las
            // ventanas. El borde oscuro propio del menú (DarkMenuRenderer) queda intacto.
            const int DWMWA_BORDER_COLOR = 34;
            int none = unchecked((int)0xFFFFFFFE);   // DWMWA_COLOR_NONE
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(int));
        }
        catch { }
    }

    /// <summary>
    /// Carga el logo de WinForge como icono de la bandeja.
    /// </summary>
    private static Icon? CreateWinForgeIcon()
    {
        try
        {
            var pngPath = Path.Combine(AppContext.BaseDirectory, "logos", "WinForge.png");
            if (!File.Exists(pngPath)) return null;
            using var src = DrawingImage.FromFile(pngPath);
            using var bmp = new Bitmap(src, new Size(32, 32));
            var hIcon = bmp.GetHicon();
            try
            {
                return (Icon)Icon.FromHandle(hIcon).Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        catch { return null; }
    }

    /// <summary>
    /// Ruta del .ico de WinForge que viaja con la app (Assets\WinForge.ico), que ya
    /// está embebido en el exe como ApplicationIcon: la barra de tareas usa el mismo.
    /// </summary>
    private static string? GetWinForgeIcoPath()
    {
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WinForge.ico");
        return File.Exists(icoPath) ? icoPath : null;
    }

    /// <summary>Color con el que se funde el borde de la ventana: el fondo de la barra de
    /// título del tema activo. Lo actualiza ApplyTitleBarTheme en cada cambio de tema.</summary>
    private Windows.UI.Color _frameBorderColor = Windows.UI.Color.FromArgb(255, 0x0C, 0x0C, 0x0E);

    /// <summary>
    /// Pincel del panel del MENÚ en los temas con fondo propio. El NavigationView pinta esa
    /// franja por dentro con {ThemeResource NavigationViewDefaultPaneBackground} y CACHEA el
    /// recurso: cuando el deslizador de transparencia lo reescribe en el diccionario, el panel
    /// no repinta y el menú quedaba siempre opaco. Se pisa con un recurso LOCAL del control
    /// (tiene prioridad sobre el de la app) y se muta SIEMPRE esta misma instancia, que es lo
    /// único que el panel ve sin volver a resolver el recurso.
    ///
    /// Es un Brush y no un SolidColorBrush porque con el vidrio encendido el relleno es el ACRÍLICO
    /// de la plataforma (ver <see cref="PanelAppearance.SurfaceFill"/>), que no es un pincel sólido.
    /// </summary>
    private Microsoft.UI.Xaml.Media.Brush? _navPaneBrush;

    /// <summary>
    /// Fondo del navbar y de la barra de título, pintados a mano por el mismo motivo que la franja
    /// del menú (ver <see cref="ApplyPanelColors"/>): se reusa la instancia por lo mismo, para que el
    /// ajuste los alcance sin depender de que WinUI vuelva a resolver el {ThemeResource}.
    /// </summary>
    private Microsoft.UI.Xaml.Media.Brush? _navBrush;

    /// <summary>SplitView interno del NavigationView: es quien pinta la franja del menú.</summary>
    private Microsoft.UI.Xaml.Controls.SplitView? _navPaneHost;

    /// <summary>Timer del reintento del pintado del menú (ver <see cref="SchedulePaneHostRetry"/>).</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _paneHostTimer;

    /// <summary>Ticks gastados por el reintento (cota de seguridad: 30 s a 150 ms).</summary>
    private int _paneHostRetries;

    /// <summary>El aviso de "SplitView no encontrado" se emite una vez por proceso, no ocho por arranque.</summary>
    private bool _paneHostWarned;

    /// <summary>
    /// El SplitView que pinta la franja del menú dentro del NavigationView (su `PaneBackground` es
    /// el {ThemeResource NavigationViewDefaultPaneBackground} del template).
    /// </summary>
    private Microsoft.UI.Xaml.Controls.SplitView? FindPaneHost()
    {
        try
        {
            // La plantilla del NavigationView se puede RE-APLICAR (cambio de tema): el SplitView
            // encontrado antes queda descolgado del árbol y el caché apuntaría a un muerto — cada
            // pasada pintaría el descolgado y el vivo conservaría el pincel de la plantilla.
            if (_navPaneHost != null && !IsDescendantOf(_navPaneHost, NavigationViewControl))
                _navPaneHost = null;
            _navPaneHost ??= FindDescendant<Microsoft.UI.Xaml.Controls.SplitView>(NavigationViewControl);
        }
        catch { }
        return _navPaneHost;
    }

    /// <summary>¿Está el nodo dentro del subárbol de root? (Guarda de caché para re-aplicaciones de plantilla.)</summary>
    private static bool IsDescendantOf(Microsoft.UI.Xaml.DependencyObject node, Microsoft.UI.Xaml.DependencyObject root)
    {
        try
        {
            while (node != null)
            {
                if (ReferenceEquals(node, root)) return true;
                node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Busca un descendiente por <c>x:Name</c>: la plantilla del NavigationView nombra sus piezas
    /// internas (ContentGrid, RootSplitView, PaneRoot…), y esas piezas no se pueden alcanzar por
    /// tipo (hay varios Grid y varios SplitView en el árbol).
    /// </summary>
    private static Microsoft.UI.Xaml.FrameworkElement? FindDescendantByName(Microsoft.UI.Xaml.DependencyObject parent, string name)
    {
        try
        {
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is Microsoft.UI.Xaml.FrameworkElement element && element.Name == name) return element;
                if (FindDescendantByName(child, name) is { } nested) return nested;
            }
        }
        catch { }
        return null;
    }

    private static T? FindDescendant<T>(Microsoft.UI.Xaml.DependencyObject parent) where T : Microsoft.UI.Xaml.DependencyObject
    {
        try
        {
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                if (FindDescendant<T>(child) is { } nested) return nested;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// La plantilla del NavigationView se realiza de forma PEREZOSA y ASINCRÓNICA: el SplitView
    /// interno puede aparecer mucho después del primer layout (la propia NavigationView difiere
    /// su plantilla al arranque). Los disparadores puntuales —un tick del dispatcher con cota y
    /// el Loaded del control— se agotaban ANTES de esa realización: el arranque quedaba con la
    /// franja del menú sin su pintado directo (transparencia ignorada, fondo pelado) y solo se
    /// reparaba cuando el usuario movía el deslizador, que era la primera pasada con la
    /// plantilla ya realizada.
    ///
    /// El reintento correcto es un timer corto que consulta HASTA que el SplitView exista: cada
    /// tick es un recorrido barato del árbol visual; al encontrarlo pinta con los valores
    /// vigentes (idempotente), deja constancia en app.log y se apaga. Cota de seguridad: 30 s.
    /// </summary>
    private void SchedulePaneHostRetry()
    {
        if (_paneHostTimer != null) return; // ya corriendo
        _paneHostRetries = 0;

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = System.TimeSpan.FromMilliseconds(150);
        timer.Tick += (s, e) =>
        {
            try
            {
                if (FindPaneHost() is { } host)
                {
                    _paneHostTimer = null;
                    timer.Stop();
                    RefreshPanelColors();
                    _loggingService.LogInfo($"Apariencia: SplitView del menú encontrado y pintado (reintento {_paneHostRetries} ticks; transparencia {PanelAppearance.TransparencyPercent:0} %).");
                    return;
                }

                if (++_paneHostRetries > 200)
                {
                    _paneHostTimer = null;
                    timer.Stop();
                    if (!_paneHostWarned)
                    {
                        _paneHostWarned = true;
                        _loggingService.LogWarning("Apariencia: el SplitView del menú no apareció en 30 s; la franja del menú queda sin pintado directo.");
                    }
                }
            }
            catch { }
        };
        _paneHostTimer = timer;
        timer.Start();
    }

    /// <summary>
    /// Tratamiento del marco de la ventana: esquinas redondeadas del SISTEMA (sin región de
    /// recorte) + borde fundido con el color del contenido.
    ///
    /// Historia (para no repetir el camino): recortar la ventana con una región propia da
    /// esquinas redondeadas dibujadas por la app, PERO genera un reborde blanco nuevo en
    /// costados y abajo que ignora el atributo de color de borde y sobrevivió a recortes de
    /// 1 y 3 px. Sin región no hay ningún reborde (COLOR_NONE alcanza), pero el redondeo del
    /// sistema dibuja en las esquinas de arriba los dos puntos claros. La salida es no tocar
    /// la forma (redondeo nativo, antialiaseado) y fundir el borde con el color del
    /// contenido: los píxeles del arco se dibujan, pero no contrastan con nada.
    /// </summary>
    private void ApplyWindowFrameTreatment()
    {
        try
        {
            WindowBorder.BlendBorderWithContent(this, _frameBorderColor);

            // Por si DWM recrea el marco un instante después (show, DPI, activación), se
            // re-aplica cuando la cola quede libre (idempotente y sin costo).
            DispatcherQueue.TryEnqueue(() => WindowBorder.BlendBorderWithContent(this, _frameBorderColor));
        }
        catch { }
    }

    /// <summary>
    /// Aplica los colores de la barra de título según el tema activo.
    /// </summary>
    private void ApplyTitleBarTheme(IThemeService themeService)
    {
        var appWindow = GetAppWindow();
        if (appWindow == null) return;

        bool dark = ThemeIsDark(themeService);
        ApplyTitleBarColors(appWindow, dark);

        // Sin el reborde de 1px blanco/gris que Windows 11 pinta alrededor de TODAS
        // las ventanas —incluidas las de barra de título propia— a nivel DWM, por
        // fuera de lo que la app dibuja: sobre la interfaz oscura ese filete claro se
        // ve como un contorno blanco. Es el mismo trato que el splash y el overlay
        // (DWMWA_COLOR_NONE). Se re-aplica al activarse la ventana (ver el handler de
        // Activated): fijado solo antes del primer show, DWM lo resetea al crear el
        // frame y el reborde vuelve.
        ApplyWindowFrameTreatment();

        // El NavigationView cachea el {ThemeResource} de su Background: al cambiar
        // entre temas de la misma base (Negro/Azul → Oscuro, ambos Dark) el
        // diccionario se actualiza pero el control no repinta. Setear el
        // Background directamente con el color hardcodeado del tema (igual que
        // ApplyTitleBarColors hace con la title bar) es lo único que funciona
        // de forma confiable en WinUI 3.
        try
        {
            ApplyPanelColors(themeService.CurrentTheme, dark);
        }
        catch { /* arranque temprano */ }
    }

    /// <summary>
    /// ¿El tema pinta sobre una base oscura? (Lo usan el color del navbar, la barra de
    /// título y el color de los botones del sistema.)
    /// </summary>
    private static bool ThemeIsDark(IThemeService themeService)
        => themeService.CurrentTheme switch
        {
            AppTheme.Light => false,
            AppTheme.PinkLight => false,  // identidad clara (blanco)
            AppTheme.Dark => true,
            AppTheme.BlueBlack => true,   // identidad oscura (negro)
            AppTheme.Tide => true,        // identidad oscura (fondo con imagen)
            AppTheme.Aurora => true,      // identidad oscura (fondo con imagen)
            AppTheme.Brasa => true,       // identidad oscura (fondo con imagen)
            AppTheme.Twilight => true,    // identidad oscura (fondo con gradiente propio)
            AppTheme.Amatista => true,    // identidad oscura (fondo con imagen)
            AppTheme.Metal => true,       // identidad oscura (fondo con imagen)
            AppTheme.CristalAzul => true, // identidad oscura (fondo con imagen)
            _ => App.Services.GetRequiredService<IThemeApplier>().GetSystemTheme() == AppTheme.Dark
        };

    /// <summary>
    /// Color con el que se pintan a mano el navbar (y el borde de la ventana) para un tema.
    /// Sale de la DEFINICIÓN del tema —la clave NavigationViewDefaultPaneBackground, la
    /// misma que usa el panel del menú—, así la barra de título y el menú son el mismo tono
    /// por construcción y no hay dos valores que se puedan desincronizar cuando alguien
    /// cambia un tema. El alfa propio de la definición se ignora: el que manda es el de la
    /// transparencia de paneles, que lo aplica PanelAppearance.ApplyToColor.
    /// </summary>
    private static Windows.UI.Color NavColorForTheme(AppTheme theme, bool dark)
    {
        if (ThemePalettes.TryGetFactoryColor(theme, "NavigationViewDefaultPaneBackground", out var pane))
            return pane;

        // Sin paleta propia (Claro/Oscuro/Sistema): los valores de siempre.
        return dark
            ? Windows.UI.Color.FromArgb(255, 0x0C, 0x0C, 0x0E)  // Oscuro / Sistema oscuro
            : Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF); // Claro / Sistema claro
    }

    /// <summary>
    /// Pinta el navbar, la barra de título propia y el borde de la ventana con el color
    /// del tema, ya con la transparencia de paneles aplicada (ver PanelAppearance).
    ///
    /// Estos tres se pintan a mano a propósito: el NavigationView cachea el {ThemeResource}
    /// de su Background y no repinta al cambiar entre temas de la misma base (Negro/Azul →
    /// Oscuro), así que el color se fija directo. Como consecuencia, la transparencia de los
    /// paneles tiene que aplicarse acá también o el menú lateral quedaría siempre opaco.
    /// </summary>
    private void ApplyPanelColors(AppTheme theme, bool dark)
    {
        var navColor = PanelAppearance.ApplyToColor(NavColorForTheme(theme, dark));

        // Temas con FONDO DE VENTANA (Marea, Aurora y Brasa con su foto; Crepúsculo con
        // su gradiente): el NavigationView NO pinta una capa propia, así el área de contenido deja
        // ver ese fondo (WindowBackdropBrush / WindowWallpaperBrush, ver MainWindow.xaml). Lo que
        // distingue al menú es su propio panel (la clave NavigationViewDefaultPaneBackground, que
        // pinta el NavigationView por dentro) y a la barra de título, el mismo tono aplicado acá.
        // El tipo lo resuelve la definición del tema (ver ThemeCatalog.KindOf): agregar un tema con
        // fondo no requiere tocar esta lista.
        bool backdrop = ThemeCatalog.ShowsWindowBackdrop(theme);
        var transparent = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);

        // El relleno del navbar y de la barra de título se decide con LA MISMA regla que el de las
        // cards (ver PanelAppearance.SurfaceFill): acrílico in-app con el vidrio encendido —que
        // desenfoca la foto que estos paneles tienen DETRÁS, sin nada que seguir ni parche que
        // recortar— y el sólido de siempre cuando no. Se pintan a mano justo por eso: el
        // NavigationView cachea su {ThemeResource}, así que la única forma de que el vidrio los
        // alcance es asignarles el pincel directo.
        // ChromeFill y no SurfaceFill: estas dos piezas (más las barras internas de cada página)
        // van PEGADAS entre sí, así que con el desenfoque encendido llevan el tinte solo y el
        // desenfoque lo aporta la copia COMPARTIDA detrás (ver PanelAppearance.ChromeSharedGlass): con
        // el vidrio por elemento, cada junta mostraba la foto cortada en seco.
        _navBrush = PanelAppearance.ChromeFill(_navBrush, navColor);
        NavigationViewControl.Background = backdrop ? transparent : _navBrush;

        // El contenedor del CONTENIDO de la plantilla (ContentGrid) lleva
        // {ThemeResource NavigationViewContentBackground}: en los temas con foto esa clave es
        // transparente (el tema la sobrescribe), pero la plantilla la resuelve al REALIZARSE —y
        // puede haber quedado con el valor opaco del XAML base—, el mismo problema que tenía el
        // panel del menú (ver abajo). Esa capa tapa la foto y los parches del desenfoque en TODO
        // el contenido: las cards y las barras internas de cada página quedan sin vidrio aunque el
        // menú y la barra de título (que están FUERA del ContentGrid) sí lo muestren.
        // En los temas con foto se fuerza transparente por código, igual que el panel del menú.
        if (backdrop && FindDescendantByName(NavigationViewControl, "ContentGrid") is Microsoft.UI.Xaml.Controls.Grid contentGrid)
            contentGrid.Background = transparent;

        // La barra de título propia lleva el MISMO tono que el panel del menú —sin esto, en
        // Negro/Azul y Rosa/Blanco quedaban dos tonos distintos: el navbar es #0E1524 /
        // blanco y el color calculado por ApplyTitleBarColors es #0C0C0E / blanco— con la
        // transparencia de paneles ya aplicada: es un panel más, así que en 0 % queda opaca
        // (tapa la foto) y arriba deja verla.
        AppTitleBar.Background = _navBrush;

        // El panel del MENÚ es un caso aparte: la franja la pinta por dentro un SplitView cuya
        // `PaneBackground` es {ThemeResource NavigationViewDefaultPaneBackground} (ver el template
        // de NavigationView en generic.xaml), y ese {ThemeResource} se resuelve al cargar la
        // plantilla — reescribir el diccionario después NO repinta el menú, que quedaba siempre
        // opaco. Se le asigna el pincel DIRECTO al SplitView, sin {ThemeResource} de por medio, y se
        // muta siempre la MISMA instancia: así el menú acompaña al deslizador igual que la barra de
        // título. Si todavía no existe (plantilla sin cargar), se engancha en la próxima pasada.
        if (FindPaneHost() is { } paneHost)
        {
            _navPaneBrush = PanelAppearance.ChromeFill(_navPaneBrush, navColor);
            paneHost.PaneBackground = _navPaneBrush;

            // La plantilla le da al SplitView un CornerRadius redondeado del lado DERECHO
            // (OverlayCornerRadius filtrado: 8 px arriba y abajo) — el "huevo" de la esquina
            // superior derecha del navbar. Va a 0 por código y no por recurso: su radio sale
            // de OverlayCornerRadius, que también usan diálogos y flyouts (esos SÍ deben
            // seguir redondeados). El SetValue reemplaza el Binding de la plantilla; como
            // ApplyPanelColors corre en cada tema y en cada cambio de transparencia, si la
            // plantilla restablece el radio, la siguiente pasada lo vuelve a dejar en 0.
            paneHost.CornerRadius = new Microsoft.UI.Xaml.CornerRadius(0);
        }
        else
        {
            // Plantilla sin realizar: TODAS las llamadas del arranque (tema, transparencia y la
            // autocomprobación) corren antes del primer pase de layout y acá caen — el log
            // registraba "no se encontró el SplitView" ocho veces por arranque y el navbar
            // quedaba sin su pintado directo (se veía el fondo pelado) hasta que el usuario
            // movía el deslizador, que era la primera pasada con la plantilla ya realizada.
            // Se agenda el pintado para cuando exista. Vale para TODOS los temas: la franja del
            // menú se pinta a mano también en los clásicos, no solo en los de fondo.
            SchedulePaneHostRetry();
            if (backdrop && !_paneHostWarned)
            {
                _paneHostWarned = true;
                _loggingService.LogWarning("Apariencia: no se encontró el SplitView del menú para pintarlo; se reintenta cuando la plantilla se realice.");
            }
        }

        // El desenfoque alcanza también a la barra de título y a la franja del menú. Con el vidrio de
        // la plataforma ya lo hacen sus propios pinceles (justo arriba); esto es para el camino de
        // respaldo —la capa que recorta parches de la foto desenfocada—, que no reconoce por el
        // diccionario a estos pinceles pintados a mano y necesita que se los declaren.
        PanelBlurLayer.SetExtraBrushes(_navBrush, _navPaneBrush);

        // Color del CONTENIDO para el borde de la ventana: en los temas con fondo propio el
        // fondo de las páginas es transparente (ahí manda la imagen del contenido), así que
        // la composición cae al tono representativo de la capa de fondo —el que se ve en la
        // barra y el menú, que son los que tocan los bordes superior y laterales—; en los
        // clásicos es el mismo color de siempre.
        var contentColor = navColor;
        if (backdrop && ThemePalettes.TryGetFactoryColor(theme, "AppBackgroundBrush", out var pageVeil))
        {
            contentColor = PanelAppearance.ApplyToColor(pageVeil);
        }

        // El borde de la ventana se funde con el color del fondo que se ve en los bordes:
        // con COLOR_NONE DWM igual dibuja con su color por defecto los píxeles del arco de
        // las esquinas (los dos puntos claros); con el color del contenido no contrastan.
        // Va OPACO (DWM ignora el alfa), así que se compone sobre el fondo del tema.
        //
        // En los temas con gradiente el borde toma el color de las PÁGINAS (el velo sobre el
        // gradiente), no el del navbar: el filete rodea toda la ventana y el fondo que se ve
        // contra el marco es el del contenido — con el color del panel del menú quedaba un
        // contorno oscuro que cortaba el gradiente por los cuatro lados.
        _frameBorderColor = PanelAppearance.ComposeOpaque(contentColor);
        WindowBorder.BlendBorderWithContent(this, _frameBorderColor);
    }

    /// <summary>
    /// Reaplica navbar, barra de título y borde de la ventana con la transparencia de
    /// paneles vigente. Lo llama PanelAppearance al mover el deslizador de transparencia:
    /// esos tres colores no pasan por el diccionario del tema (se fijan a mano), así que
    /// no se enteran solos del ajuste.
    /// </summary>
    public void RefreshPanelColors()
    {
        try
        {
            var themeService = App.Services.GetRequiredService<IThemeService>();
            ApplyPanelColors(themeService.CurrentTheme, ThemeIsDark(themeService));
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Apariencia: no se pudo repintar el navbar/borde: {ex.Message}");
        }
    }

    /// <summary>
    /// Pasa la ventana a barra de título propia. La nativa mide 32 px fijos (Windows la
    /// dimensiona con el DPI) y no se puede agrandar sin dejar de usarla; con una barra
    /// propia el alto lo elige la app vía PreferredHeightOption, y 48 px (Tall) es un 50%
    /// más que los 32 estándar. Windows sigue dibujando los botones de minimizar,
    /// maximizar y cerrar —más altos y con el glifo centrado— y la app aporta el color, el
    /// logo y la zona de arrastre (AppTitleBar).
    ///
    /// PreferredHeightOption SOLO se puede setear DESPUÉS de ExtendsContentIntoTitleBar
    /// (documentado: con la barra nativa, la API tira excepción), y en un sistema sin
    /// soporte de personalización la ventana tiene que quedar usable con la barra de
    /// Windows: por eso todo va en try y se loguea si falla.
    /// </summary>
    private void SetupCustomTitleBar()
    {
        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            if (AppWindowTitleBar.IsCustomizationSupported())
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Barra de título propia: {ex.Message}");
        }
    }

    /// <summary>
    /// Alinea el alto de la barra propia con el que informa el sistema. En Windows 11
    /// "Tall" son 48 px y coinciden; en un sistema que ignore el modo alto, los botones
    /// del sistema quedarían de 32 sobre una barra de 48 (desalineados), así que acá la
    /// barra se adapta a lo que el sistema realmente dibujó.
    /// Este dato viene en PÍXELES FÍSICOS (AppWindow usa píxeles físicos): hay que pasarlo
    /// a DIP con la escala de la pantalla, o en un monitor al 150% la barra sale al doble.
    /// </summary>
    private void AlignTitleBarHeight()
    {
        try
        {
            if (ExtendsContentIntoTitleBar != true) return;

            double scale = AppTitleBar.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            double systemHeight = AppWindow.TitleBar.Height / scale;
            if (systemHeight < 24) return;   // dato sin resolver todavía

            if (Math.Abs(systemHeight - AppTitleBar.Height) > 1)
            {
                _loggingService.LogInfo(
                    $"Barra de título: el sistema informa {systemHeight:0} px de alto; la barra se ajusta a ese valor.");
                AppTitleBar.Height = systemHeight;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogDebug($"Barra de título: alto: {ex.Message}");
        }
    }

    /// <summary>
    /// Colorea la barra de título con el color del navbar: #0C0C0E (oscuro) o
    /// blanco (claro), para que la ventana sea un solo bloque con el menú lateral.
    /// </summary>
    private static void ApplyTitleBarColors(AppWindow appWindow, bool dark)
    {
        var tb = appWindow.TitleBar;
        var bg = Windows.UI.Color.FromArgb(255, dark ? (byte)0x0C : (byte)0xFF, dark ? (byte)0x0C : (byte)0xFF, dark ? (byte)0x0E : (byte)0xFF);
        var fg = Windows.UI.Color.FromArgb(255, dark ? (byte)255 : (byte)16, dark ? (byte)255 : (byte)20, dark ? (byte)255 : (byte)24);
        var inactiveFg = Windows.UI.Color.FromArgb(255, dark ? (byte)128 : (byte)96, dark ? (byte)128 : (byte)100, dark ? (byte)128 : (byte)104);
        var hover = Windows.UI.Color.FromArgb(255, dark ? (byte)45 : (byte)224, dark ? (byte)45 : (byte)228, dark ? (byte)45 : (byte)232);
        var pressed = Windows.UI.Color.FromArgb(255, dark ? (byte)70 : (byte)200, dark ? (byte)70 : (byte)204, dark ? (byte)70 : (byte)208);
        tb.BackgroundColor = bg;
        tb.ForegroundColor = fg;
        tb.InactiveBackgroundColor = bg;
        tb.InactiveForegroundColor = inactiveFg;
        // Los botones van TRANSPARENTES: el color lo pone AppTitleBar (que ahora es el mismo
        // del navbar en los cuatro temas). Con un fondo opaco propio, en Negro/Azul y
        // Rosa/Blanco se veía un parche distinto al de la barra. El canal alfa de estos
        // cuatro colores solo se respeta con barra propia, que es el caso ahora.
        var transparent = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        tb.ButtonBackgroundColor = transparent;
        tb.ButtonForegroundColor = fg;
        tb.ButtonHoverBackgroundColor = hover;
        tb.ButtonHoverForegroundColor = fg;
        tb.ButtonPressedBackgroundColor = pressed;
        tb.ButtonPressedForegroundColor = fg;
        tb.ButtonInactiveBackgroundColor = transparent;
        tb.ButtonInactiveForegroundColor = inactiveFg;
    }
}

/// <summary>
/// Renderer del menú de bandeja: pinta el hover/pressed con color oscuro fijo (si se
/// deja al color table del sistema, en temas claros el hover sale blanco y el texto
/// blanco queda ilegible) y dibuja un borde redondeado acorde al redondeo DWM.
/// </summary>
internal class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    private static readonly Color HoverColor = Color.FromArgb(48, 48, 48);
    private static readonly Color PressedColor = Color.FromArgb(64, 64, 64);
    private static readonly Color BorderColor = Color.FromArgb(60, 60, 60);

    public DarkMenuRenderer() : base(new DarkColorTable()) { }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var item = e.Item;
        if (item.Selected || item.Pressed)
        {
            var bounds = new Rectangle(Point.Empty, item.Size);
            using var brush = new SolidBrush(item.Pressed ? PressedColor : HoverColor);
            e.Graphics.FillRectangle(brush, bounds);
            return;
        }
        base.OnRenderMenuItemBackground(e);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        // El layout nativo de ToolStripMenuItem con Image deja el texto pegado
        // arriba (bug conocido de WinForms): se fuerza el centrado vertical real
        // del texto dentro del item, ignorando el rect que calcula el layout.
        try
        {
            var size = TextRenderer.MeasureText(e.Text, e.TextFont);
            int y = Math.Max(0, (e.Item.Height - size.Height) / 2);
            e.TextRectangle = new Rectangle(e.TextRectangle.X, y, e.TextRectangle.Width, size.Height);
        }
        catch { }
        base.OnRenderItemText(e);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var bounds = new Rectangle(Point.Empty, e.ToolStrip.Size);
        bounds.Width -= 1;
        bounds.Height -= 1;
        using var path = RoundedRectangle(bounds, 8);
        using var pen = new Pen(BorderColor);
        e.Graphics.DrawPath(pen, path);
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundedRectangle(Rectangle bounds, int radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        int d = radius * 2;
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>
/// Tabla de colores personalizada para menú contextual oscuro.
/// </summary>
internal class DarkColorTable : ProfessionalColorTable
{
    private static readonly Color BackColor = Color.FromArgb(32, 32, 32);
    private static readonly Color BorderColor = Color.FromArgb(60, 60, 60);
    private static readonly Color HoverBackColor = Color.FromArgb(48, 48, 48);
    private static readonly Color HoverBorderColor = Color.FromArgb(138, 180, 248);
    private static readonly Color SeparatorColor = Color.FromArgb(60, 60, 60);
    private static readonly Color TextColor = Color.White;

    public override Color MenuBorder => BorderColor;
    public override Color MenuItemBorder => BorderColor;
    public override Color MenuItemSelected => HoverBackColor;
    public override Color MenuItemSelectedGradientBegin => HoverBackColor;
    public override Color MenuItemSelectedGradientEnd => HoverBackColor;
    public override Color MenuItemPressedGradientBegin => HoverBackColor;
    public override Color MenuItemPressedGradientMiddle => HoverBackColor;
    public override Color MenuItemPressedGradientEnd => HoverBackColor;
    public override Color ImageMarginGradientBegin => BackColor;
    public override Color ImageMarginGradientMiddle => BackColor;
    public override Color ImageMarginGradientEnd => BackColor;
    public override Color ImageMarginRevealedGradientBegin => BackColor;
    public override Color ImageMarginRevealedGradientMiddle => BackColor;
    public override Color ImageMarginRevealedGradientEnd => BackColor;
    public override Color SeparatorDark => SeparatorColor;
    public override Color SeparatorLight => SeparatorColor;
    public override Color ToolStripDropDownBackground => BackColor;
    public override Color ToolStripBorder => BorderColor;
    public override Color ToolStripContentPanelGradientBegin => BackColor;
    public override Color ToolStripContentPanelGradientEnd => BackColor;
    public override Color ToolStripPanelGradientBegin => BackColor;
    public override Color ToolStripPanelGradientEnd => BackColor;
}

/// <summary>
/// Adaptador que implementa INavigationFrame usando un Frame de WinUI.
/// </summary>
internal class NavigationFrameAdapter : INavigationFrame
{
    private readonly Frame _frame;

    public NavigationFrameAdapter(Frame frame)
    {
        _frame = frame;
    }

    public bool CanGoBack => _frame.CanGoBack;

    public void Navigate(Type pageType, object? parameter)
    {
        // WinUI 3 hace fail-fast nativo ("unexpected parameters") si se llama a
        // Navigate(tipo, null). La sobrecarga sin parámetro es la segura.
        if (parameter is null)
            _frame.Navigate(pageType);
        else
            _frame.Navigate(pageType, parameter);
    }

    public void Navigate(Type pageType)
    {
        _frame.Navigate(pageType);
    }

    public void GoBack()
    {
        _frame.GoBack();
    }
}
