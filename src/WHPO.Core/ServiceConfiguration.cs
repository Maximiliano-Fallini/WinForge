using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WHPO.Core.Services;
using WHPO.Core.Services.Interfaces;
using WHPO.Core.Services.Overlay;

namespace WHPO.Core;

/// <summary>
/// Configuración de servicios para inyección de dependencias.
/// </summary>
public static class ServiceConfiguration
{
    /// <summary>
    /// Registra todos los servicios de la aplicación en el contenedor DI.
    /// </summary>
    /// <param name="services">Colección de servicios DI.</param>
    /// <param name="settingsDirectory">Directorio para archivos de configuración.</param>
    public static IServiceCollection AddWHPOServices(this IServiceCollection services, string settingsDirectory)
    {
        // Logging
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        // Servicios de aplicación
        services.AddSingleton<ILoggingService, LoggingService>();
        services.AddSingleton<ISettingsService>(sp =>
        {
            var logger = sp.GetRequiredService<ILoggingService>();
            return new SettingsService(logger, settingsDirectory);
        });
        // Paquetes de idioma (catálogo + descarga de packs). Se registra acá y la UI
        // lo inicializa al arrancar: sin eso el motor de traducciones solo conocía los
        // idiomas embebidos y el selector no veía los packs descargados.
        services.AddSingleton<LanguagePackService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<ISystemInfoService, SystemInfoService>();
        services.AddSingleton<ISensorService, SensorService>();
        services.AddSingleton<ICpuPowerService, CpuPowerService>();
        // Automatización de planes de energía por batería e inactividad (switch en
        // Optimizaciones → Energía). Depende de ICpuPowerService y del Modo juego.
        services.AddSingleton<IPowerPlanAutomationService, PowerPlanAutomationService>();
        services.AddSingleton<ITurboCeilingService, TurboCeilingService>();
        services.AddSingleton<INetworkService, NetworkService>();
        services.AddSingleton<IMemoryService, MemoryService>();
        // Liberador de espacio en disco: delega en cleanmgr las categorías que la app
        // no borra por su cuenta (drivers, Defender, Windows.old, registros de update).
        services.AddSingleton<IDiskCleanupService, DiskCleanupService>();
        services.AddSingleton<ITweakService, TweakService>();
        services.AddSingleton<IRepairService, RepairService>();
        services.AddSingleton<IWindowsUpdateService, WindowsUpdateService>();
        services.AddSingleton<IStartupService, StartupService>();
        services.AddSingleton<IWinUtilService, WinUtilService>();
        services.AddSingleton<IStabilityService, StabilityService>();
        services.AddSingleton<IKeyboardService, KeyboardService>();
        services.AddSingleton<IMacroService, MacroService>();
        services.AddSingleton<IAutoClickerService, AutoClickerService>();
        services.AddSingleton<IProcessService, ProcessService>();
        services.AddSingleton<IInstalledGamesService, InstalledGamesService>();
        services.AddSingleton<IGameBoostService, GameBoostService>();
        services.AddSingleton<IAppUpdateService, AppUpdateService>();
        services.AddSingleton<IPostUpdateRestartService, PostUpdateRestartService>();
        services.AddSingleton<ICleanupService, CleanupService>();
        services.AddSingleton<IDuplicateFinderService, DuplicateFinderService>();
        services.AddSingleton<IDriveWatcherService, DriveWatcherService>();
        services.AddSingleton<IStartupManagerService, StartupManagerService>();
        services.AddSingleton<IStartupImpactService, StartupImpactService>();
        services.AddSingleton<IUsbOverclockService, UsbOverclockService>();
        // Medidor de latencia de entrada (Raw Input): intervalo real entre informes HID
        // de mouse y mandos — el "polling tester" nativo de la pestaña Overclock USB.
        services.AddSingleton<InputLatencyMonitorService>();
        // Test de latencia: ventana acotada sobre el monitor y veredicto de regularidad.
        services.AddSingleton<InputLatencyTestService>();
        // Limpiador de registro (Limpieza personalizada): escaneo, backup .reg y limpieza HKCU.
        services.AddSingleton<IRegistryCleanerService, RegistryCleanerService>();
        // Driver PawnIO: ciclo de vida compartido por Sensores y Ventiladores.
        // Se registra antes de FanControlService porque ese servicio lo consume.
        services.AddSingleton<IPawnIoService, PawnIoService>();
        // Control de ventiladores (SuperIO vía driver PawnIO + LibreHardwareMonitor).
        services.AddSingleton<IFanControlService, FanControlService>();

        // Overlay de métricas de juegos (FPS por ETW + muestreo de hardware)
        services.AddSingleton<IFpsMonitor, FpsMonitor>();
        services.AddSingleton<IOverlayMetricsService, OverlayMetricsService>();

        return services;
    }
}
