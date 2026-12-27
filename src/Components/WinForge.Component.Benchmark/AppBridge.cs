using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Services.Interfaces;
using WinForge.Component.Benchmark.Metrics;

namespace WinForge.Component.Benchmark;

/// <summary>
/// Puente con la app que hospeda el componente.
///
/// El componente referencia WHPO.Core (los contratos: sensores, overlay, energía, ajustes),
/// pero las INSTANCIAS las construye la app en su contenedor de servicios. Acá hay un solo
/// salto por reflexión —la propiedad estática <c>App.Services</c>— y de ahí en adelante todo
/// es TIPADO: se resuelven interfaces de Core y no se invoca nada por nombre. Es el mismo
/// criterio con el que un componente descargado llega a I18n y a los pinceles del tema.
///
/// Si el puente no está disponible (el componente abierto con una app vieja, o corriendo en
/// el harness), el componente lo dice y mide igual lo que puede medir solo: la escena y el
/// informe no dependen de la app.
/// </summary>
internal static class AppBridge
{
    private const string AppTypeName = "WHPO_UI.App";
    private const string I18NTypeName = "WHPO_UI.I18n";
    private const string ThemeBrushesTypeName = "WHPO_UI.ThemeBrushes";

    private static readonly object Sync = new();
    private static readonly List<Action> LanguageHandlers = new();
    private static bool _resolved;
    private static IServiceProvider? _services;
    private static MethodInfo? _translate;
    private static MethodInfo? _translateFormat;
    private static MethodInfo? _themeBrush;
    private static MethodInfo? _themeFill;
    private static bool _languageHooked;
    private static bool _metricsStartedByUs;

    /// <summary>True si la app anfitriona se pudo resolver (sensores, tema e idioma disponibles).</summary>
    public static bool HasServices { get { Resolve(); return _services != null; } }

    /// <summary>Versión de la app anfitriona, leída del ejecutable (sin reflexión).</summary>
    public static string AppVersion { get; } = ReadAppVersion();

    // =====================================================================
    // Resolución perezosa
    // =====================================================================

    private static void Resolve()
    {
        if (_resolved) return;
        lock (Sync)
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                var appAssembly = Application.Current?.GetType().Assembly;
                if (appAssembly == null) return;

                var appType = appAssembly.GetType(AppTypeName, throwOnError: false);
                var servicesProperty = appType?.GetProperty("Services", BindingFlags.Public | BindingFlags.Static);
                _services = servicesProperty?.GetValue(null) as IServiceProvider;

                var i18n = appAssembly.GetType(I18NTypeName, throwOnError: false);
                _translate = i18n?.GetMethod("T", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(string) }, null);
                _translateFormat = i18n?.GetMethod("T", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(string), typeof(object?[]) }, null);

                var brushes = appAssembly.GetType(ThemeBrushesTypeName, throwOnError: false);
                _themeBrush = brushes?.GetMethod("Get", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(string) }, null);

                // El relleno de una SUPERFICIE (una card): el mismo que usan las cards de la app,
                // vidrio del motor incluido (ver ThemeBrushes.Fill). Se busca aparte porque una app
                // vieja no lo tiene —ahí queda el sólido de Get, como hasta ahora—.
                _themeFill = brushes?.GetMethod("Fill", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(string) }, null);
            }
            catch
            {
                _services = null;
            }
        }
    }

    /// <summary>Solo una versión adelantada a la última release se considera de desarrollo.</summary>
    public static bool IsDevelopmentBuild
    {
        get
        {
            try
            {
                var window = MainWindow();
                return window?.GetType().GetProperty("IsDevelopmentBuild")?.GetValue(window) is true;
            }
            catch { return false; }
        }
    }

    private static object? MainWindow() => Application.Current?.GetType()
        .GetProperty("MainWindowInstance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);

    /// <summary>Escucha el resultado del chequeo de versión y devuelve cómo desuscribirse.</summary>
    public static Action SubscribeToUpdateState(Action handler)
    {
        try
        {
            var window = MainWindow();
            var updateEvent = window?.GetType().GetEvent("AppUpdateStateChanged");
            if (window != null && updateEvent != null)
            {
                updateEvent.AddEventHandler(window, handler);
                return () => updateEvent.RemoveEventHandler(window, handler);
            }
        }
        catch { }
        return () => { };
    }

    /// <summary>Servicio de Core por contrato (null si la app no lo tiene registrado).</summary>
    public static T? GetService<T>() where T : class
    {
        Resolve();
        try { return _services?.GetService(typeof(T)) as T; }
        catch { return null; }
    }

    // =====================================================================
    // Logs de desarrollo (los escribe la app solo con el switch activo)
    // =====================================================================

    public static void LogInfo(string message) => GetService<ILoggingService>()?.LogInfo(message);

    public static void LogWarning(string message) => GetService<ILoggingService>()?.LogWarning(message);

    public static void LogError(string message, Exception? exception = null)
        => GetService<ILoggingService>()?.LogError(message, exception);

    // =====================================================================
    // Idioma y tema (como cualquier página de la app)
    // =====================================================================

    /// <summary>Traduce con el motor de la app; sin app o sin clave devuelve el texto fuente.</summary>
    public static string T(string source)
    {
        Resolve();
        try { return _translate?.Invoke(null, new object[] { source }) as string ?? source; }
        catch { return source; }
    }

    /// <summary>Traduce una plantilla con marcadores ({0}, {1}…).</summary>
    public static string T(string template, params object?[] args)
    {
        Resolve();
        try
        {
            return _translateFormat?.Invoke(null, new object?[] { template, args }) as string
                   ?? string.Format(template, args);
        }
        catch { return template; }
    }

    /// <summary>
    /// Pincel del tema EFECTIVO de la ventana (nunca los recursos del sistema).
    ///
    /// Para las claves de SUPERFICIE ("CardBackgroundBrush" y compa\u00f1\u00eda) devuelve el relleno de
    /// superficie de la app: es el que le da a una card del componente el MISMO fondo que a una card
    /// del XAML —el vidrio del motor cuando est\u00e1 encendido, el s\u00f3lido del tema cuando no—. Sin eso,
    /// una card transparente (solo con borde) no puede tener vidrio: no hay superficie que desenfocar.
    /// </summary>
    public static Brush Brush(string key)
    {
        Resolve();
        try
        {
            if (_themeFill?.Invoke(null, new object[] { key }) is Brush surface) return surface;
        }
        catch { }
        try
        {
            if (_themeBrush?.Invoke(null, new object[] { key }) is Brush brush) return brush;
        }
        catch { }
        try
        {
            if (Application.Current?.Resources?.TryGetValue(key, out var value) == true && value is Brush fallback)
                return fallback;
        }
        catch { }
        return new SolidColorBrush(Windows.UI.Color.FromArgb(128, 128, 128, 128));
    }

    /// <summary>
    /// Se suscribe al cambio de idioma de la app. El handler corre en el hilo que cambió el
    /// idioma (el de UI), igual que en las páginas de fábrica.
    /// </summary>
    public static void OnLanguageChanged(Action handler)
    {
        Resolve();
        lock (Sync)
        {
            LanguageHandlers.Add(handler);
            if (_languageHooked) return;

            try
            {
                var appAssembly = Application.Current?.GetType().Assembly;
                var i18n = appAssembly?.GetType(I18NTypeName, throwOnError: false);
                var languageChanged = i18n?.GetEvent("LanguageChanged", BindingFlags.Public | BindingFlags.Static);
                if (languageChanged == null) return;

                // El evento es Action: se puede suscribir un delegado directo por reflexión.
                languageChanged.AddEventHandler(null, new Action(() =>
                {
                    Action[] snapshot;
                    lock (Sync) snapshot = LanguageHandlers.ToArray();
                    foreach (var callback in snapshot) callback();
                }));
                _languageHooked = true;
            }
            catch { }
        }
    }

    // =====================================================================
    // Sensores (mismas métricas que el overlay de la app)
    // =====================================================================

    /// <summary>
    /// Última lectura de sensores de la app, o null si todavía no hay ninguna. Es la MISMA
    /// fuente que alimenta el overlay horizontal: uso, temperatura, frecuencia y potencia de
    /// GPU y CPU, VRAM y RAM.
    /// </summary>
    public static SensorSample? ReadSensors()
    {
        var metrics = GetService<IOverlayMetricsService>()?.Latest;
        if (metrics == null) return null;
        return new SensorSample(
            metrics.GpuUsagePercent,
            metrics.GpuTempCelsius,
            metrics.GpuMhz,
            metrics.GpuWatts,
            metrics.GpuMemUsedMb,
            metrics.GpuVramTotalMb,
            metrics.CpuUsagePercent,
            metrics.CpuTempCelsius,
            metrics.CpuMhz,
            metrics.CpuWatts,
            metrics.RamPercent,
            metrics.RamUsedMb,
            metrics.RamTotalMb);
    }

    /// <summary>
    /// Se asegura de que el muestreo de métricas de la app esté corriendo mientras dura la
    /// corrida (el overlay puede estar apagado). Devuelve true si lo arrancamos NOSOTROS: en ese
    /// caso hay que apagarlo al terminar, para no dejarle el muestreo prendido al usuario.
    /// </summary>
    public static bool EnsureMetricsRunning()
    {
        var metrics = GetService<IOverlayMetricsService>();
        if (metrics == null) return false;
        try
        {
            if (metrics.IsRunning) return false;
            metrics.Start();
            _metricsStartedByUs = true;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Estado real de core parking por procesador lógico (true = estacionado), o null si el
    /// contador del sistema no está disponible. Es la misma fuente que usa la pestaña Núcleos.
    /// </summary>
    public static bool[]? ReadCoreParking()
    {
        var systemInfo = GetService<ISystemInfoService>();
        if (systemInfo == null) return null;
        try { return systemInfo.GetCpuCoreParkedStatus(); }
        catch { return null; }
    }

    /// <summary>Apaga el muestreo solo si lo arrancamos nosotros.</summary>
    public static void StopMetricsIfWeStarted()
    {
        if (!_metricsStartedByUs) return;
        _metricsStartedByUs = false;
        try { GetService<IOverlayMetricsService>()?.Stop(); } catch { }
    }

    // =====================================================================
    // Huella del equipo
    // =====================================================================

    /// <summary>
    /// Claves ESTABLES de la huella. Viajan en el informe y en su JSON y NO cambian cuando
    /// cambia el rótulo visible: dos informes se comparan por clave, no por el texto que se
    /// muestra, así que renombrar una etiqueta no invalida las corridas ya guardadas. El rótulo
    /// se traduce recién al pintarlo, con <see cref="FingerprintLabel"/>.
    /// </summary>
    public const string FingerprintOs = "os";
    public const string FingerprintMachine = "machine";
    public const string FingerprintCpu = "cpu";
    public const string FingerprintRam = "ram";
    public const string FingerprintGpu = "gpu";
    public const string FingerprintInstructionSet = "isa";
    public const string FingerprintPowerPlan = "power-plan";
    public const string FingerprintResolution = "resolution";

    /// <summary>
    /// Rótulo fuente (es-AR) de una clave de la huella, listo para traducir con <see cref="T"/>.
    /// Se escribe EXACTAMENTE igual que la clave de la app donde existe —"Sistema Operativo",
    /// como el título de la pestaña Sistema— para compartir una sola entrada de traducción en
    /// vez de competir con ella por el mismo texto traducido.
    ///
    /// Una clave desconocida (informe guardado con el formato viejo, que usaba el rótulo como
    /// clave) se devuelve tal cual y se traduce igual que antes.
    /// </summary>
    public static string FingerprintLabel(string key) => key switch
    {
        FingerprintOs => "Sistema Operativo",
        FingerprintMachine => "Equipo",
        FingerprintCpu => "CPU",
        FingerprintRam => "RAM",
        FingerprintGpu => "GPU",
        FingerprintInstructionSet => "Set de instrucciones",
        FingerprintPowerPlan => "Plan de energía",
        FingerprintResolution => "Resolución de pantalla",
        _ => key
    };

    /// <summary>
    /// Huella del equipo para el informe: es lo que hace VÁLIDA una comparación entre corridas.
    /// Todo dato del sistema se toma de los servicios de la app; lo que no se puede leer, no
    /// se inventa (queda afuera).
    /// </summary>
    public static Dictionary<string, string> BuildFingerprint()
    {
        var fingerprint = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        fingerprint[FingerprintOs] = DescribeOs();
        fingerprint[FingerprintMachine] = Safe(() => Environment.MachineName);

        var systemInfo = GetService<ISystemInfoService>();
        if (systemInfo != null)
        {
            fingerprint[FingerprintCpu] = Safe(() =>
            {
                var cpu = systemInfo.GetCpuInfo();
                return cpu == null ? "" : $"{cpu.Name} ({cpu.PhysicalCores}C/{cpu.LogicalProcessors}H, hasta {cpu.MaxFrequencyMHz:F0} MHz)";
            });
            fingerprint[FingerprintRam] = Safe(() =>
            {
                var modules = systemInfo.GetMemoryModuleInfo();
                var memory = systemInfo.GetMemoryInfo();
                if (modules == null) return "";
                double totalGb = memory != null ? memory.TotalBytes / 1024.0 / 1024.0 / 1024.0 : 0;
                string size = totalGb > 0 ? $"{totalGb:F1} GB" : $"{modules.ModuleCount} módulo(s)";
                return $"{size} · {modules.ChannelMode} · {modules.SpeedMHz} MHz";
            });
            fingerprint[FingerprintGpu] = Safe(() =>
                string.Join(" | ", systemInfo.GetGpuInfo().Select(g => $"{g.Name} (driver {g.DriverVersion}, {g.DedicatedMemoryBytes / 1024 / 1024 / 1024} GB)")));
            fingerprint[FingerprintInstructionSet] = Safe(() => systemInfo.GetCpuInstructionSet() ?? "");
        }

        fingerprint[FingerprintPowerPlan] = Safe(() =>
        {
            var power = GetService<ICpuPowerService>();
            if (power == null) return "";
            string guid = power.GetActivePowerPlanGuid() ?? "";
            string name = power.GetPowerPlans().FirstOrDefault(p => string.Equals(p.Guid, guid, StringComparison.OrdinalIgnoreCase))?.Name ?? "";
            return string.IsNullOrWhiteSpace(name) ? guid : $"{name} ({guid})";
        });

        // La resolución importa: una corrida en 4K no se compara con una en 1080p.
        fingerprint[FingerprintResolution] = Safe(() =>
        {
            int width = NativeMethodsScreenWidth();
            int height = NativeMethodsScreenHeight();
            return width > 0 && height > 0 ? $"{width}×{height}" : "";
        });

        // Lo que no se pudo leer se descarta en vez de quedar como una clave vacía.
        foreach (var key in fingerprint.Where(pair => string.IsNullOrWhiteSpace(pair.Value)).Select(pair => pair.Key).ToList())
            fingerprint.Remove(key);

        return fingerprint;
    }

    private static string DescribeOs()
    {
        var os = GetService<ISystemInfoService>()?.GetOsInfo();
        if (os == null) return Environment.OSVersion.VersionString;
        return $"{os.Name} {os.Version} (build {os.BuildNumber}, {os.Architecture})";
    }

    private static string Safe(Func<string> read)
    {
        try { return read() ?? ""; }
        catch { return ""; }
    }

    private static int NativeMethodsScreenWidth() => Host.NativeMethods.GetSystemMetrics(Host.NativeMethods.SM_CXSCREEN);

    private static int NativeMethodsScreenHeight() => Host.NativeMethods.GetSystemMetrics(Host.NativeMethods.SM_CYSCREEN);

    private static string ReadAppVersion()
    {
        try
        {
            var path = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(path)) return "";
            var info = FileVersionInfo.GetVersionInfo(path);
            return info.ProductVersion ?? info.FileVersion ?? "";
        }
        catch { return ""; }
    }
}
