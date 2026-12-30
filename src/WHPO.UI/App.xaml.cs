using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WHPO.Core;
using WHPO.Core.Services;
using WHPO.Core.Services.Interfaces;
using WHPO_UI.Services;

namespace WHPO_UI;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    private Window? _window;
    public static IServiceProvider Services { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }
    private static System.Threading.Mutex? _instanceMutex;
    private static bool _createdNew = false;

    /// <summary>
    /// El usuario mandó el arranque a la bandeja desde la X del splash: la ventana
    /// principal se crea igual, pero se oculta al terminar de cargar en vez de
    /// mostrarse (el icono de la bandeja queda disponible para abrirla después).
    /// </summary>
    private bool _hideToTrayFromSplash;

    // ===== Estado del cierre del arranque (apertura al 100 %) =====
    // La ventana principal ya no se abre dentro de la carga: se construye oculta
    // (paso "Preparando la interfaz…") y se abre cuando el 100 % del splash —la
    // aguja en tope y el estado en "Listo"— ya está en pantalla. La señal la
    // dispara splash.Complete() a través de SplashWindow.ReadyToOpenAppAsync.

    /// <summary>La ventana principal ya está construida (puede abrirse).</summary>
    private bool _mainWindowReady;

    /// <summary>El arranque debe abrir la ventana al completarse el splash: false
    /// en el arranque minimizado a la bandeja o si la X del splash mandó la app a
    /// la bandeja (en ambos casos la ventana queda oculta de todos modos).</summary>
    private bool _openAppWhenSplashDone = true;

    /// <summary>La espera del 100 % ya arrancó (no repetirla).</summary>
    private bool _openAsyncStarted;

    /// <summary>La ventana principal ya se cerró (por ejemplo, la actualización automática
    /// del arranque lanzó el instalador y cerró la app): no hay que activarla ni ocultarla.</summary>
    private bool _mainWindowClosed;

    /// <summary>
    /// Initializes the singleton application object. This is the first line of authored code
    /// executed, and as such is the logical equivalent of main or WinMain.
    /// </summary>
    public App()
    {
        InitializeComponent();

        // Configurar Dependency Injection. Todos los datos viven en una sola
        // carpeta (ver AppPaths): "desarrollo" es un concepto de versión, no de ruta.
        var settingsDirectory = WHPO.Core.AppPaths.RootDir;

        var services = new ServiceCollection();
        services.AddWHPOServices(settingsDirectory);

        // Registrar implementaciones de UI
        var uiDispatcher = new UiDispatcher();
        services.AddSingleton<IUiDispatcher>(uiDispatcher);
        services.AddSingleton<IThemeApplier, ThemeApplier>();
        // Singleton: el keep-alive del bloqueo de escaneo Wi-Fi debe sobrevivir a
        // la navegación entre pestañas (RedPage se recrea al salir/entrar).
        services.AddSingleton<WlanOptimizerService>();
        // Workshop: catálogo/descarga de componentes y registro único del navbar.
        services.AddSingleton<WHPO.Core.Services.ComponentCatalogService>();
        services.AddSingleton<WHPO_UI.Components.ComponentRegistry>();

        Services = services.BuildServiceProvider();

        // Evitar múltiples instancias de la aplicación (como herramientas similares: single-instance por sesión)
        // Relanzamiento pedido por la propia app (--theme-restart para el tema,
        // --restart para cargar PawnIO): la instancia vieja sigue viva unos
        // instantes mientras se cierra, así que esperamos a que libere el mutex en
        // vez de morir al instante (el reinicio "no funciona" silenciosamente).
        bool relaunch = Environment.GetCommandLineArgs().Contains("--theme-restart")
                     || Environment.GetCommandLineArgs().Contains("--restart");
        if (relaunch)
        {
            try
            {
                using var probe = System.Threading.Mutex.OpenExisting(WHPO.Core.AppPaths.SingleInstanceMutexName);
                // La instancia previa sigue cerrándose: esperar hasta 5 s a que
                // suelte el mutex. Si la adquirimos, SOLTARLA enseguida: si no,
                // el Mutex(true, ...) de abajo vería createdNew=false y moriría.
                if (probe.WaitOne(TimeSpan.FromSeconds(5)))
                    probe.ReleaseMutex();
            }
            catch (System.Threading.WaitHandleCannotBeOpenedException)
            {
                // La instancia previa ya terminó: seguir normal.
            }
            catch (Exception ex)
            {
                try
                {
                    Services.GetRequiredService<ILoggingService>()
                        .LogWarning($"Relanzamiento de tema: sonda de mutex: {ex.Message}");
                }
                catch { }
            }
        }

        _instanceMutex = new System.Threading.Mutex(true, WHPO.Core.AppPaths.SingleInstanceMutexName, out _createdNew);
        if (!_createdNew)
        {
            // Ya hay una instancia corriendo en esta sesión: pedirle que muestre su
            // ventana (clic en el icono fijado de la barra de tareas o en un acceso
            // directo con la app oculta en la bandeja) y cerrar esta inmediatamente.
            RequestShowRunningInstance();
            _instanceMutex.Dispose();
            _instanceMutex = null;
            return;
        }

        // Esta es la instancia única: escuchar los pedidos de "mostrá la ventana" que
        // mandan las instancias nuevas antes de salir.
        StartShowWindowListener();

        var logService = Services.GetRequiredService<ILoggingService>();

        // Re-traducir la UI al cambiar de idioma toca toda la ventana viva: si un suscriptor
        // falla, se anota quién fue (con la excepción completa) y se lo omitió, en vez de
        // dejar que la excepción cierre la app.
        I18n.SubscriberError = message => logService.LogError(message);

        // Un nodo que no se pudo traducir se aísla (el resto de la página se sigue
        // traduciendo) y se anota acá: al log de desarrollo, si está activado, y a
        // i18n.log, que también queda detrás del switch (sin "Logs de desarrollo"
        // activo no se genera ningún archivo).
        I18n.WalkError = message =>
        {
            logService.LogWarning(message);
            I18nDiagnostics.RecordFailure(message);
        };

        // Eager-init del GameBoost: suscribe su restauración a los eventos WMI
        // desde el arranque, para que la optimización siga funcionando aunque no
        // se abra la biblioteca o se navegue a otra pestaña.
        var gameBoost = Services.GetService<IGameBoostService>();

        // Si quedó un journal de una partida que no se cerró bien (crash o kill del
        // proceso con el boost activo), devolver el estado previo acá: los servicios y
        // las tareas no deben quedar colgados hasta reiniciar Windows.
        if (gameBoost != null)
            _ = gameBoost.RecoverPendingJournalAsync();

        // Catch de Game Bar: si la app Xbox Game Bar no está instalada, Windows
        // muestra «No existe aplicación para abrir ms-gamingoverlay» cuando un
        // juego, Win+G o el botón Xbox piden el overlay. Se registra un manejador
        // silencioso sin tocar GameDVR ni el Modo Juego; si Game Bar está
        // instalada, se retira el catch. En segundo plano para no demorar el arranque.
        _ = Task.Run(async () =>
        {
            try
            {
                await WHPO.Core.Services.GameBarProtocolCatch.SyncWithPackageAsync(logService);
            }
            catch (Exception ex)
            {
                try { logService.LogWarning($"GameBarProtocolCatch: {ex.Message}"); } catch { }
            }
        });

        // Manejo de excepciones no controladas en UI thread
        this.UnhandledException += (s, e) =>
        {
            try
            {
                logService.LogError($"Excepción no controlada UI: {e.Exception}");
            }
            catch { }
            e.Handled = true; // Marcar como manejada para evitar cierre de la app
        };

        // Manejo de excepciones no controladas en background threads
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            try
            {
                var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString());
                logService.LogError($"Excepción crítica AppDomain: {ex}");
            }
            catch { }
        };

        // Manejo de excepciones en tareas no observadas
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            try
            {
                logService.LogError($"Excepción en task no observada: {e.Exception}");
            }
            catch { }
            e.SetObserved();
        };
    }

    /// <summary>
    /// Evento que escucha esta instancia (la única) para mostrar la ventana cuando otra
    /// instancia se lo pide.
    /// </summary>
    private EventWaitHandle? _showWindowEvent;

    /// <summary>
    /// Le avisa a la instancia que ya está corriendo que muestre su ventana. Corre en el
    /// arranque de una segunda instancia (el mutex ya dijo que hay una viva). El evento
    /// lo crea la instancia única; el reintento corto cubre el arranque simultáneo de
    /// las dos.
    /// </summary>
    private static void RequestShowRunningInstance()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var showEvent = EventWaitHandle.OpenExisting(WHPO.Core.AppPaths.ShowWindowEventName);
                showEvent.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // La otra instancia todavía no creó el evento: esperar un poco.
                Thread.Sleep(50);
            }
            catch
            {
                return;
            }
        }
    }

    /// <summary>
    /// Hilo de fondo que escucha el evento de "mostrá la ventana" y se lo pasa al hilo
    /// de UI de la ventana principal. Sin esto, un clic en el icono fijado de la barra
    /// de tareas con la app en la bandeja no hacía nada: Windows lanzaba una segunda
    /// instancia y esta se cerraba sola al ver el mutex tomado.
    /// </summary>
    private void StartShowWindowListener()
    {
        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WHPO.Core.AppPaths.ShowWindowEventName);
        }
        catch
        {
            // Sin evento la app funciona igual: solo no se puede pedir mostrar desde afuera.
            return;
        }

        var listener = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (!_showWindowEvent.WaitOne()) break;
                    var window = MainWindowInstance;
                    if (window != null)
                        window.DispatcherQueue.TryEnqueue(() => window.ShowFromTray());
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "WHPO.ShowWindowListener"
        };
        listener.Start();
    }

    /// <summary>
    /// Invoked when the application is launched.
    ///
    /// Es async desde que existe el splash de arranque: entre paso y paso hay que
    /// devolverle el turno al bucle de mensajes, o la ventana recién creada no pinta
    /// nada hasta que el arranque entero termine (el splash aparecería recién al
    /// cerrarse) y la aguja no podría animarse.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Si ya hay una instancia, salir inmediatamente para no dejar procesos fantasma.
        if (_instanceMutex == null || !_createdNew)
        {
            Exit();
            return;
        }

        // La app necesita permisos de administrador (reglas por registro, planes de
        // energía, eventos WMI). El manifest ya pide elevation, pero con UAC
        // deshabilitado o en contextos restringidos puede arrancar sin permisos:
        // avisar y salir en vez de funcionar rota en silencio.
        if (!IsAdministrator())
        {
            try
            {
                Services.GetRequiredService<ILoggingService>()
                    .LogWarning("Arranque sin permisos de administrador: se muestra aviso y se cierra la app.");
                // Inicializar el idioma para que el aviso respete el idioma elegido.
                I18n.Initialize(Services.GetRequiredService<ISettingsService>());
            }
            catch { }
            ShowAdminRequiredDialog();
            _instanceMutex?.Dispose();
            _instanceMutex = null;
            Exit();
            return;
        }

        var settingsService = Services.GetRequiredService<ISettingsService>();
        var startupService = Services.GetRequiredService<IStartupService>();

        // "Iniciar minimizado" se aplica SOLO cuando Windows lanza la app al iniciar
        // sesión: el valor del registro Run de "Iniciar con Windows" lleva el flag
        // --start-minimized cuando la opción está activa, así que un arranque manual
        // (doble clic, acceso directo) siempre abre la ventana normalmente.
        // Compat: instalaciones que activaron la opción antes de que existiera el flag
        // siguen minimizando en todo arranque hasta que la página de Configuración
        // normalice el valor del registro.
        bool relaunch = Environment.GetCommandLineArgs().Contains("--theme-restart")
                     || Environment.GetCommandLineArgs().Contains("--restart");

        // Un relanzamiento pedido por la app (tema o PawnIO) siempre muestra la
        // ventana: si el usuario tiene "iniciar minimizado", reiniciar no debe
        // mandarla a la bandeja y dejar la sensación de que la app se cerró.
        bool startMinimized = !relaunch && StartupMinimizedRequested();
        if (!relaunch
            && !startMinimized
            && settingsService.Get("window.startMinimized", false)
            && !startupService.HasStartMinimizedFlag())
        {
            startMinimized = startupService.IsEnabled();
        }

        // ===== Splash de arranque =====
        // Se muestra apenas arranca la app, ANTES de cualquier trabajo pesado, para
        // tapar el hueco entre el doble clic y la primera ventana. Se saltea en los
        // dos casos donde una ventana de carga sería un estorbo: el relanzamiento de
        // tema (--theme-restart: el usuario viene de cerrar la app y espera volver a
        // verla, no una carga) y el arranque minimizado a la bandeja (lo lanza Windows
        // al iniciar sesión, sin nadie mirando la pantalla).
        SplashWindow? splash = null;
        if (!relaunch && !startMinimized)
        {
            // El splash también pinta colores de fábrica (tarjeta, texto y fondos)
            // antes de que exista MainWindow. Capturarlos acá evita que use el
            // fallback transparente/blanco; Initialize es idempotente y MainWindow
            // volverá a llamarlo antes de aplicar el tema.
            ThemePalettes.Initialize();
            splash = SplashWindow.Start();
            if (splash != null)
            {
                // La X del splash manda el arranque a la bandeja: la carga sigue igual
                // y la ventana principal se crea oculta (ver CreateMainWindow).
                splash.HideToTrayRequested += OnSplashHideToTrayRequested;
                await splash.ReportAsync(14, I18n.T("Preparando el entorno…"));
            }
        }

        // Pre-calentar el sensor de temperatura desde el arranque (carga el driver de
        // LHM en segundo plano) para que la pestaña Núcleos muestre la temperatura
        // de inmediato y no quede en "Cargando…" cuando el usuario navegue.
        var sysInfo = Services.GetRequiredService<ISystemInfoService>();
        _ = Task.Run(() => { try { sysInfo.GetCpuTemperature(); } catch { } });

        // Funciones en segundo plano de componentes descargados (atajos globales de
        // Macros y Autoclicker): las arranca la carga de componentes de abajo, llamando
        // a IWinForgeBackgroundComponent.StartBackground, sin esperar a que el usuario
        // abra la página. Cada componente decide si corresponde (switch de macros
        // prendido, hotkey del autoclicker ya activada).

        if (splash != null)
            await splash.ReportAsync(42, I18n.T("Cargando componentes…"));

        // ===== Trabajo pesado, fuera del hilo de UI =====
        // La carga de componentes (leer módulos, hashes SHA-256, cargar ensambles
        // con AssemblyLoadContext) y de packs de idioma (leer y deserializar JSON
        // de %LocalAppData%) corre aquí EN EL HILO DE UI congela el splash
        // alrededor del 75 %: sin repintado ni arrastre durante todo el bloque.
        // Ya no: se van a segundo plano. Solo llenan listas y diccionarios (el
        // hilo de UI los toca recién al navegar a una página), y el registro/
        // {ThemeResource}/pinceles que sí dependen de la UI siguen acá.
        try
        {
            // El navbar se arma a partir del registro en el constructor de
            // MainWindow, que corre después de este await: al volver ya está lleno.
            await Task.Run(() =>
            {
            var componentCatalog = Services.GetRequiredService<WHPO.Core.Services.ComponentCatalogService>();
            var componentRegistry = Services.GetRequiredService<WHPO_UI.Components.ComponentRegistry>();
            componentCatalog.CleanupPendingUninstalls();
            foreach (var component in componentCatalog.LoadInstalledComponents())
            {
                componentRegistry.Register(component);
                StartComponentBackground(component);
            }

            // Fallback de integrados: si un componente de fábrica tenía copia
            // descargada del repo (Workshop) y esa copia NO cargó (arranque sin
            // internet con dll corrupto, carpeta borrada a mano), se restaura la
            // copia del exe para que la pestaña no desaparezca. El repo es el único
            // canal de actualización; la copia del exe SOLO existe como red de
            // seguridad offline y jamás pisa a la instalada.
            foreach (var installedRec in componentCatalog.GetInstalled())
            {
                bool loaded = false;
                foreach (var c in componentRegistry.All)
                {
                    if (string.Equals(c.Id, installedRec.Id, StringComparison.OrdinalIgnoreCase)) { loaded = true; break; }
                }
                if (!loaded) componentRegistry.RestoreBuiltin(installedRec.Id);
            }

            // Textos que traen los componentes en el catálogo (bloque "i18n", incluidos los de
            // su propia UI): se registran desde la copia en disco, sin red y ANTES de crear la
            // ventana. Así una pestaña de componente se traduce igual que las de fábrica aunque
            // el usuario no haya abierto el Workshop en esta sesión (ahí se refrescan con el
            // catálogo recién bajado).
            var cachedCatalog = componentCatalog.ReadCachedCatalog();
            if (cachedCatalog != null)
                Translations.SetComponentStrings(cachedCatalog.Components.SelectMany(c => c.Translations()));
            });
        }
        catch (Exception ex)
        {
            Services.GetRequiredService<ILoggingService>().LogWarning($"Workshop: carga de componentes instalados: {ex.Message}");
        }

        if (splash != null)
            await splash.ReportAsync(62, I18n.T("Cargando idiomas…"));

        // Paquetes de idioma: cargar los packs YA instalados ANTES de crear la ventana.
        // El motor de traducciones solo embebe es-AR (fuente) y en-US; el resto llega
        // como pack descargable. Sin esta carga, un pack instalado quedaba en disco sin
        // mergearse ni registrarse, así que el selector de idioma mostraba únicamente
        // los dos embebidos (el bug: "solo US y ARG").
        // I/O puro (leer y deserializar JSON): también en segundo plano, por la
        // misma razón que los componentes.
        try
        {
            await Task.Run(() => WHPO_UI.LanguagePacks.Initialize(
                Services.GetRequiredService<WHPO.Core.Services.LanguagePackService>(),
                Services.GetRequiredService<ILoggingService>()));
        }
        catch (Exception ex)
        {
            Services.GetRequiredService<ILoggingService>()
                .LogWarning($"Idiomas: no se pudieron cargar los packs instalados: {ex.Message}");
        }

        if (splash != null)
            await splash.ReportAsync(76, I18n.T("Aplicando configuración…"));

        // El tramo final (new MainWindow + navegación a Sistema) es el más pesado del
        // arranque y corre en el hilo de UI. En la build publicada lo cubre ReadyToRun;
        // en Debug no, así que SIN esto el splash se congelaba cerca del 76 % y solo se
        // liberaba al aparecer la ventana. Acá se pre-compila (JIT) en segundo plano
        // MIENTRAS el hilo de UI está libre: la aguja barre hasta el 90 % con el
        // compositor (fluido aunque la UI se ocupe) y la construcción real queda tibia,
        // de modo que el splash llega al 100 % y abre sin trabarse.
        if (splash != null)
            splash.Report(90, I18n.T("Preparando la interfaz…"));
        await Task.Run(() => { try { UiWarmup.Prepare(); } catch { } });
        if (splash != null)
            await splash.ReportAsync(90, I18n.T("Preparando la interfaz…"));

        // Marcador de sesión en el log: ayuda a separar corridas en fase de desarrollo.
        Services.GetRequiredService<ILoggingService>().LogInfo("===== WinForge iniciado =====");

        // ===== Onboarding de primera ejecución =====
        // OnboardingWindow guarda "onboarding.complete" al terminar (Finish), pero
        // nadie lo leía: la ventana existía sin gancho de arranque. Acá se muestra
        // ANTES de MainWindow cuando el flag está en false, y la ventana principal
        // se crea al cerrarlo: así el tema elegido ya está persistido cuando
        // ThemeService inicializa. Se saltea en relanzamientos de tema
        // (--theme-restart) y en arranques minimizados a la bandeja (inicio de sesión).
        // relaunch y startMinimized se resolvieron arriba, antes del splash.
        bool showOnboarding = !settingsService.Get("onboarding.complete", false)
            && !relaunch
            && !startMinimized;

        // Crea la ventana principal y arranca lo que depende de ella. El tema se
        // inicializa DESPUÉS de crear la ventana: ThemeApplier ignora ApplyTheme
        // cuando no hay ventana, así que aplicarlo antes dejaba la app en modo
        // oscuro aunque la configuración dijera "claro" al reabrirla.
        // Capturar los pinceles ORIGINALES de los diccionarios Light/Dark ANTES de
        // aplicar el tema guardado: RestoreBase (al salir de Rosa/Blanco o
        // Negro/Azul) vuelve a estos valores. Debe correr antes de ts.Initialize.
        void CreateMainWindow()
        {
            // Último tramo del splash: crear la ventana principal es el trabajo más
            // pesado del arranque (tema, navbar, primera página).
            splash?.Report(90, I18n.T("Preparando la interfaz…"));

            // La ventana se construye SIN abrirse: antes el new + Activate del mismo
            // paso la mostraba a mitad de la carga (el usuario veía la app apenas se
            // destrababa el 75 %, con el splash todavía corriendo encima). La apertura
            // real queda esperando el 100 %: MaybeOpenMainWindow → splash.Complete().
            _window = new MainWindow();
            _window.Closed += OnWindowClosed;
            MainWindowInstance = _window as MainWindow;

            ThemePalettes.Initialize();

            if (Services.GetRequiredService<IThemeService>() is ThemeService ts)
            {
                ts.Initialize();
            }

            // Idioma guardado sin su paquete instalado (pt-BR/de-DE/fr-FR se elegían
            // cuando esos idiomas venían embebidos en la app; ahora son descargables).
            // Se recupera en segundo plano y se activa al terminar: sin esto el usuario
            // vería la app en inglés sin entender por qué. Si no hay red, no pasa nada
            // y el menú de idioma queda con la descarga atenuada.
            _ = WHPO_UI.LanguagePacks.RestoreSavedLanguageAsync(
                settingsService,
                Services.GetRequiredService<ILoggingService>());

            // Chequeo de actualizaciones al abrir la app (async, no bloquea el arranque):
            // muestra el ícono "Actualizar a vX" / "Versión X en desarrollo" en el navbar.
            MainWindowInstance?.BeginUpdateCheck();

            // Minimizado configurado (arranque con Windows) o pedido desde la X del
            // splash: la ventana queda oculta (ver HideToTrayAtStartup al final de
            // MaybeOpenMainWindow) y NO se abre al 100 %.
            if (startMinimized || _hideToTrayFromSplash)
                _openAppWhenSplashDone = false;

            _mainWindowReady = true;
            MaybeOpenMainWindow();

            // Señal del 100 % del splash: acá termina la construcción de la ventana
            // principal, así que es el momento del "Listo". La apertura real la
            // ejecuta MaybeOpenMainWindow al recibir esta señal (sin splash, corre
            // igual porque no espera nada). En el camino del onboarding Complete ya
            // se llamó con el asistente en pantalla: es idempotente, no duplica nada.
            splash?.Complete();
        }

        /// <summary>
        /// Abre la ventana principal cuando el 100 % del splash ya está en pantalla:
        /// espera la señal del splash (el hilo de App queda libre mientras el dial
        /// termina su animación) y recién ahí la activa. Es el mismo Activate que
        /// existía, pero en el instante exacto del "Listo" y no a mitad de la carga.
        /// </summary>
        async void MaybeOpenMainWindow()
        {
            // SIN _openAppWhenSplashDone en la guarda: el camino a la bandeja TAMBIÉN
            // espera la señal y después hace Activate + Hide (la receta original del
            // arranque oculto). Si retornara acá, la ventana no se abriría NI se
            // ocultaría: quedaba flotando invisible y muerta en la bandeja.
            if (!_mainWindowReady || _openAsyncStarted) return;
            _openAsyncStarted = true;
            var windowToOpen = _window;

            try
            {
                // Señal del 100 % (aguja completada y "Listo"): la pone splash.Complete(),
                // que corre en este mismo hilo de UI. La espera es pura animación del
                // splash: el arranque ya no tiene trabajo pesado delante (ver arriba).
                if (splash != null)
                    await splash.ReadyToOpenAppAsync();
            }
            catch
            {
                // El splash desapareció sin completar (tope de seguridad, cierre
                // externo): abrir igual, como siempre se hacía sin splash.
            }

            // La actualización automática del arranque pudo cerrar la ventana mientras
            // se esperaba el splash: no activar una ventana ya cerrada.
            if (_mainWindowClosed) return;
            windowToOpen?.Activate();

            // Arranque en la bandeja (minimizado configurado o X del splash): la
            // ventana se activó para completar la inicialización y se oculta en la
            // misma vuelta del bucle de mensajes, así no llega a verse.
            if (!_openAppWhenSplashDone)
            {
                MainWindowInstance?.HideToTrayAtStartup();
            }
        }

        // La X del splash también saltea el asistente de primera configuración: el
        // usuario pidió mandar la app a la bandeja, no abrir ventanas. Como el flag
        // "onboarding.complete" queda en false, el asistente vuelve en el próximo
        // arranque normal.
        if (showOnboarding && !_hideToTrayFromSplash)
        {
            try
            {
                Services.GetRequiredService<ILoggingService>()
                    .LogInfo("Onboarding: primera ejecución detectada — se muestra el asistente.");
                var onboarding = new OnboardingWindow();
                // Tanto si completa el asistente (Finish → flag en true) como si lo
                // cierra con la X (flag queda en false: vuelve a mostrarse en el
                // próximo arranque), la app continúa al cerrarse la ventana.
                onboarding.Closed += (_, _) => CreateMainWindow();
                onboarding.Activate();

                // El splash acompañaba la carga previa al asistente: con el asistente
                // ya en pantalla, completa el dial, se desvanece y se cierra.
                splash?.Complete();
            }
            catch (Exception ex)
            {
                // El onboarding es cosmético: si falla al abrir, seguir a la ventana
                // principal normal (la app nunca debe quedar sin ventana).
                Services.GetRequiredService<ILoggingService>()
                    .LogWarning($"Onboarding: no se pudo abrir ({ex.Message}); se continúa a la ventana principal.");
                CreateMainWindow();
            }
        }
        else
        {
            Services.GetRequiredService<ILoggingService>()
                .LogInfo("Onboarding: salteado (complete=" + settingsService.Get("onboarding.complete", false)
                    + ", relaunch=" + relaunch + ", startMinimized=" + startMinimized + ").");
            CreateMainWindow();
        }

        // Primer arranque tras la instalación: el instalador deja HKLM\Software\WinForge\
        // FirstRunStartup=1 para que la app cree la tarea de inicio automático con su
        // propio mecanismo schtasks (la ruta real del exe instalado). Así "Iniciar con
        // Windows" funciona de entrada en cualquier máquina; el toggle de Configuración
        // la gestiona después normalmente. Se consume y borra la marca en el acto.
        try
        {
            using var firstRunKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\WinForge", writable: true);
            if (firstRunKey?.GetValue("FirstRunStartup") as string == "1")
            {
                if (startupService.SetEnabled(true, startMinimized: false).Success)
                {
                    try { firstRunKey.DeleteValue("FirstRunStartup", throwOnMissingValue: false); }
                    catch { /* best-effort */ }
                    Services.GetRequiredService<ILoggingService>()
                        .LogInfo("Inicio automatico creado en primer arranque (FirstRunStartup).");
                }
            }
        }
        catch { /* la marca es best-effort: si falla, el toggle sigue funcionando */ }
    }

    /// <summary>
    /// Arranca las funciones en segundo plano de un componente descargado (atajos
    /// globales, vigilantes) sin esperar a que el usuario abra su página. Solo hace
    /// algo con los componentes que implementan IWinForgeBackgroundComponent.
    /// </summary>
    private static void StartComponentBackground(WHPO.Core.Components.IWinForgeComponent component)
    {
        if (component is not WHPO.Core.Components.IWinForgeBackgroundComponent background) return;
        try
        {
            background.StartBackground(Services);
            Services.GetRequiredService<ILoggingService>()
                .LogDebug($"Componente '{component.Id}': funciones en segundo plano iniciadas.");
        }
        catch (Exception ex)
        {
            try
            {
                Services.GetRequiredService<ILoggingService>()
                    .LogWarning($"Componente '{component.Id}': no se pudieron iniciar sus funciones en segundo plano: {ex.Message}");
            }
            catch { }
        }
    }

    // ===== Chequeo de administrador al arrancar =====

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Aviso de que la app necesita ejecutarse como administrador (antes de crear la ventana).</summary>
    private static void ShowAdminRequiredDialog()
    {
        const uint MbIconWarning = 0x30;      // MB_ICONWARNING
        const uint MbSetForeground = 0x10000; // MB_SETFOREGROUND
        MessageBoxW(IntPtr.Zero,
            I18n.T("Esta aplicación necesita ejecutarse como administrador para funcionar (reglas de juegos, planes de energía y monitoreo de procesos). Reiniciala con \"Ejecutar como administrador\"."),
            I18n.T("WinForge necesita permisos de administrador"),
            MbIconWarning | MbSetForeground);
    }

    /// <summary>¿El proceso se lanzó con el flag de arranque minimizado (registro Run)?</summary>
    private static bool StartupMinimizedRequested()
    {
        var args = Environment.GetCommandLineArgs();
        for (int i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], StartupService.StartMinimizedArg, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// El usuario mandó el arranque a la bandeja desde la X del splash: se marca para
    /// que la ventana principal se cree oculta. El splash ya se ocultó solo y la carga
    /// sigue igual.
    /// </summary>
    private void OnSplashHideToTrayRequested()
    {
        _hideToTrayFromSplash = true;
        try
        {
            Services.GetService<ILoggingService>()?
                .LogInfo("Splash: la app terminará de cargar en la bandeja.");
        }
        catch { }
    }

    private void OnWindowClosed(object sender, Microsoft.UI.Xaml.WindowEventArgs args)
    {
        _mainWindowClosed = true;
        // Marca en el log el arranque del apagado: sin esto un cierre no deja rastro
        // y es indistinguible de una muerte del proceso (útil al depurar cuelgues).
        try { Services.GetService<ILoggingService>()?.LogInfo("Ventana principal cerrada: apagando la app"); } catch { }

        // Cierre real de la app: restaurar el escaneo Wi-Fi si el optimizador WLAN
        // quedó activo (bloqueo de fondo / modo streaming) para no dejarlo bloqueado.
        try
        {
            var wlan = Services.GetService<WlanOptimizerService>();
            if (wlan != null && (wlan.BlockScanActive || wlan.StreamingActive))
            {
                foreach (var a in wlan.GetAdapters())
                    wlan.RestoreDefaults(a.Guid);
            }
        }
        catch { }

        // Restaurar el "Modo juego de WinForge (BETA)" si quedó
        // activo: si el usuario cierra WinForge con un juego corriendo, los servicios
        // detenidos y las prioridades bajadas deben volver a su estado previo. Se
        // espera la restauración (con tope) antes de terminar el proceso: si se
        // dejara correr en background, el proceso moriría antes y quedarían servicios
        // del sistema detenidos hasta reiniciar Windows (o re-abrir la app).
        try
        {
            var boost = Services.GetService<IGameBoostService>();
            if (boost != null)
            {
                var restoreTask = boost.RestoreAsync();
                if (!restoreTask.Wait(TimeSpan.FromSeconds(8)))
                {
                    Services.GetService<ILoggingService>()?.LogWarning(
                        "GameBoost: la restauración al cerrar no terminó en 8 s — se continúa el cierre igual.");
                }
            }
        }
        catch { }

        // Ventiladores: al cerrar, cada canal vuelve al BIOS. Sin esto, el último
        // duty escrito (slider manual o curva) quedaba fijo hasta que el BIOS
        // reprogramara el chip. Dispose NO toca las curvas ni su autostart: se
        // vuelven a aplicar en el próximo arranque.
        try { Services.GetService<IFanControlService>()?.Dispose(); }
        catch { }

        // Liberar el driver de LibreHardwareMonitor del SensorService (instancia
        // propia con CPU/GPU/placa/memoria/disco): SystemInfoService se dispone
        // aparte al detener el monitoreo. Cierra su Computer y libera el driver
        // WinRing0 de forma ordenada en vez de dejarlo al cleanup del proceso.
        try { Services.GetService<ISensorService>()?.Dispose(); }
        catch { }

        // Liberar el mutex al cerrar la ventana
        if (_instanceMutex != null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
                _instanceMutex.Dispose();
            }
            catch { }
            _instanceMutex = null;
        }

        try { Services.GetService<ILoggingService>()?.LogInfo("Apagado terminado"); } catch { }
    }
}
