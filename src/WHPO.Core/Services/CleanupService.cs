using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services;

/// <summary>
/// Limpieza del dispositivo: analiza y borra archivos basura del sistema,
/// aplicaciones y navegadores mediante rutas seguras y conocidas.
///
/// Reglas de seguridad:
/// - Cada ítem borra el CONTENIDO de su carpeta pero conserva la raíz.
/// - Los archivos en uso (bloqueados) se omiten y se reportan como advertencia,
/// nunca se reintenta furiosamente ni se tira la operación completa.
/// - Los ítems de "solo análisis" (ruta de entorno PATH) no borran nada.
/// - Para limpiar un navegador abierto hay que cerrarlo explícitamente.
/// </summary>
public sealed class CleanupService : ICleanupService
{
    private readonly ILoggingService _logging;

    private readonly IRegistryCleanerService? _registry;

    private readonly IDiskCleanupService? _diskCleanup;

    public CleanupService(ILoggingService loggingService, IRegistryCleanerService? registryCleaner = null,
        IDiskCleanupService? diskCleanup = null)
    {
        _logging = loggingService;
        _registry = registryCleaner;
        _diskCleanup = diskCleanup;
    }

    // =====================================================================
    // Catálogo de "Limpieza personalizada"
    // =====================================================================

    private enum TargetKind { Files, RegistryValues, Analysis, RegistryScan, DiskCleanup }

    private sealed class Target
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Description { get; init; }
        public bool DefaultChecked { get; init; } = true;
        public bool IsAdvanced { get; init; }
        public TargetKind Kind { get; init; } = TargetKind.Files;

        /// <summary>Para Files: rutas absolutas (carpetas a vaciar o archivos a borrar).</summary>
        public Func<IEnumerable<string>>? GetPaths { get; init; }

        /// <summary>Para Files: patrón opcional ("*.log"); null = todo el contenido.</summary>
        public string? Pattern { get; init; }

        /// <summary>Para RegistryValues: clave completa de HKCU.</summary>
        public string? RegistryPath { get; init; }

        /// <summary>Para RegistryValues: nombres de valor a borrar ("*" = todos).</summary>
        public string[]? RegistryPatterns { get; init; }

        /// <summary>Para RegistryScan: categoría del limpiador de registro a escanear.</summary>
        public RegistryCleanCategory RegistryCategory { get; init; }

        /// <summary>Para DiskCleanup: id de la categoría en VolumeCaches de cleanmgr.</summary>
        public string? DiskCleanupCategoryId { get; init; }

        /// <summary>
        /// Para DiskCleanup: pedirle el tamaño al handler COM del Liberador (peso real).
        /// Los controladores lo tienen apagado: pnpclean.dll avienta un AV en Initialize.
        /// </summary>
        public bool MeasureWithHandler { get; init; } = true;
    }

    private static readonly Target[] CustomTargets =
    [
        // ===== Sistema de Windows =====
        new()
        {
            Id = "temp_windows", Name = "Temp de Windows", Kind = TargetKind.Files,
            Description = "Archivos temporales del sistema (%WINDIR%\\Temp). Se regeneran solos.",
            GetPaths = () => [WinDir("Temp")]
        },
        new()
        {
            Id = "temp_user", Name = "Temporal del usuario", Kind = TargetKind.Files,
            Description = "Archivos temporales de tu sesión (%TEMP%). Se regeneran solos.",
            GetPaths = () => [Path.GetTempPath()]
        },
        new()
        {
            Id = "sys_inetcache", Name = "Internet Explorer (Temporary Internet Files)", Kind = TargetKind.Files,
            Description = "Caché web legada del sistema (INetCache), usada también por aplicaciones del sistema.",
            GetPaths = () => [Path.Combine(LocalAppData, "Microsoft", "Windows", "INetCache")]
        },
        new()
        {
            Id = "sys_crashdumps", Name = "Volcados de aplicaciones (CrashDumps)", Kind = TargetKind.Files,
            Description = "Minidumps de aplicaciones que fallaron. Útiles solo para depurar.",
            GetPaths = () => [Path.Combine(LocalAppData, "CrashDumps")]
        },
        new()
        {
            Id = "sys_wer", Name = "Reportes de errores de Windows (WER)", Kind = TargetKind.Files,
            Description = "Cola de reportes de errores de Windows. Útil solo para depurar.",
            GetPaths = () => [Path.Combine(ProgramData, "Microsoft", "Windows", "WER")]
        },
        new()
        {
            Id = "sys_dxshader", Name = "Caché de sombreadores de DirectX", Kind = TargetKind.Files,
            Description = "Caché de sombreadores compilados de DirectX. Windows y los juegos la regeneran; la primera ejecución posterior puede tardar más.",
            GetPaths = () => [Path.Combine(LocalAppData, "D3DSCache")]
        },

        new()
        {
            Id = "sys_recyclebin", Name = "Papelera de reciclaje", Kind = TargetKind.Files,
            DefaultChecked = true,
            Description = "Archivos en la papelera de reciclaje de todas las unidades (C:, D:, USB, etc.).",
            GetPaths = () =>
            {
                var paths = new List<string>();
                try
                {
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        if (!drive.IsReady) continue;
                        var rb = Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin");
                        if (Directory.Exists(rb)) paths.Add(rb);
                    }
                }
                catch { }
                return paths;
            }
        },

        // ---------- Multimedia ----------
        new()
        {
            Id = "mm_thumbs", Name = "Miniaturas (thumbcache)", Kind = TargetKind.Files,
            Description = "Miniaturas de imágenes y videos del Explorador. Se regeneran al ver las carpetas.",
            Pattern = "thumbcache_*.db",
            GetPaths = () => [Path.Combine(LocalAppData, "Microsoft", "Windows", "Explorer")]
        },
        new()
        {
            Id = "mm_iconcache", Name = "Caché de íconos (iconcache)", Kind = TargetKind.Files,
            Description = "Íconos cacheados del Explorador. Se regeneran al usarlos.",
            Pattern = "iconcache_*.db",
            GetPaths = () => [Path.Combine(LocalAppData, "Microsoft", "Windows", "Explorer")]
        },
        new()
        {
            Id = "mm_gpucache", Name = "Caché de sombreadores de la GPU", Kind = TargetKind.Files,
            Description = "Cachés de shaders de NVIDIA, AMD e Intel. Se regeneran al abrir juegos o apps 3D; la primera carga posterior puede tardar un poco más.",
            GetPaths = () =>
            [
                Path.Combine(LocalAppData, "NVIDIA", "DXCache"),
                Path.Combine(LocalAppData, "NVIDIA", "GLCache"),
                Path.Combine(LocalAppData, "NVIDIA", "ComputeCache"),
                Path.Combine(LocalAppData, "AMD", "DxCache"),
                Path.Combine(LocalAppData, "AMD", "DxcCache"),
                Path.Combine(LocalAppData, "AMD", "GLCache"),
                Path.Combine(LocalAppData, "Intel", "ShaderCache")
            ]
        },
        new()
        {
            Id = "mm_wmp", Name = "Caché de Windows Media Player", Kind = TargetKind.Files,
            Description = "Copias temporales de reproducción (transcodes). Se regeneran al reproducir.",
            GetPaths = () =>
            {
                var wmp = Path.Combine(LocalAppData, "Microsoft", "Media Player");
                return
                [
                    Path.Combine(wmp, "Transcoded Files Cache"),
                    Path.Combine(wmp, "Transcoded Files")
                ];
            }
        },

        // ---------- Aplicaciones ----------
        new()
        {
            Id = "app_storecache", Name = "Caché de Microsoft Store", Kind = TargetKind.Files,
            Description = "Archivos de caché de Microsoft Store. La aplicación los reconstruye; puede volver a descargarlos.",
            GetPaths = () =>
            [
                Path.Combine(LocalAppData, "Packages", "Microsoft.WindowsStore_8wekyb3d8bbwe", "LocalCache")
            ]
        },

        // ---------- Utilidades ----------
        new()
        {
            Id = "ut_recent", Name = "Documentos recientes", Kind = TargetKind.Files,
            Description = "Atajos de archivos recientes del menú Inicio (Recent).",
            GetPaths = () => [Path.Combine(AppDataRoaming, "Microsoft", "Windows", "Recent")]
        },
        new()
        {
            Id = "ut_jumplists", Name = "Listas de salto (Jump Lists)", Kind = TargetKind.Files,
            Description = "Recientes del clic derecho sobre íconos de la barra de tareas.",
            GetPaths = () =>
            [
                Path.Combine(AppDataRoaming, "Microsoft", "Windows", "Recent", "AutomaticDestinations"),
                Path.Combine(AppDataRoaming, "Microsoft", "Windows", "Recent", "CustomDestinations")
            ]
        },
        new()
        {
            Id = "ut_runmru", Name = "Autocompletado de Ejecutar (RunMRU)", Kind = TargetKind.RegistryValues,
            Description = "Historial de comandos del diálogo Ejecutar (Win+R).",
            RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU",
            RegistryPatterns = ["*"]
        },
        new()
        {
            Id = "ut_wordwheel", Name = "Búsquedas recientes (WordWheelQuery)", Kind = TargetKind.RegistryValues,
            Description = "Términos de búsqueda recientes del Explorador y el menú Inicio.",
            RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\WordWheelQuery",
            RegistryPatterns = ["*"]
        },

        // ---------- Descargas de Windows ----------
        new()
        {
            Id = "dl_wsus", Name = "Actualizaciones de Windows", Kind = TargetKind.Files,
            Description = "Descargas ya instaladas de Windows Update (SoftwareDistribution\\Download).",
            GetPaths = () => [WinDir("SoftwareDistribution", "Download")]
        },
        new()
        {
            Id = "dl_programfiles", Name = "Archivos de programa descargados", Kind = TargetKind.Files,
            Description = "Carpeta legada Downloaded Program Files (ActiveX/Java).",
            GetPaths = () => [WinDir("Downloaded Program Files")]
        },
        new()
        {
            Id = "dl_deliveryopt", Name = "Caché de Optimización de distribución", Kind = TargetKind.Files,
            DefaultChecked = false, IsAdvanced = true,
            Description = "Caché de descargas compartidas de Windows Update. Windows la administra; los archivos en uso se omiten y la limpieza puede requerir permisos de administrador.",
            GetPaths = () =>
            [
                WinDir("ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache")
            ]
        },

        // ---------- Avanzado ----------
        new()
        {
            Id = "adv_path", Name = "Ruta de entorno (PATH)", Kind = TargetKind.Analysis,
            DefaultChecked = false, IsAdvanced = true,
            Description = "Diagnóstico: entradas inválidas en la variable PATH (rutas que ya no existen). No se borra automáticamente."
        },
        new()
        {
            Id = "adv_tray", Name = "Caché de notificaciones de la bandeja", Kind = TargetKind.RegistryValues,
            DefaultChecked = false, IsAdvanced = true,
            Description = "Iconos y config de la zona de notificaciones (TrayNotify). Aplica al reiniciar el Explorador.",
            RegistryPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\TrayNotify",
            RegistryPatterns = ["IconStreams", "PastIconsStream"]
        },
        new()
        {
            Id = "adv_prefetch", Name = "Precarga (Prefetch)", Kind = TargetKind.Files,
            DefaultChecked = false, IsAdvanced = true,
            Description = "Datos de precarga de programas. Windows los reconstruye al arrancar.",
            GetPaths = () => [WinDir("Prefetch")]
        },
        new()
        {
            Id = "adv_fontcache", Name = "Caché de fuentes", Kind = TargetKind.Files,
            DefaultChecked = false, IsAdvanced = true,
            Description = "Índice de fuentes del sistema. Se regenera al reiniciar.",
            Pattern = "FontCache*",
            GetPaths = () => [WinDir("ServiceProfiles", "LocalService", "AppData", "Local")]
        },
        new()
        {
            Id = "adv_livekernel", Name = "Informes del kernel en vivo", Kind = TargetKind.Files,
            DefaultChecked = false, IsAdvanced = true,
            Description = "Capturas de kernel para reportar fallos (LiveKernelReports).",
            GetPaths = () => [WinDir("LiveKernelReports")]
        },
        new()
        {
            Id = "adv_memdump", Name = "Volcados de memoria (minidumps)", Kind = TargetKind.Files,
            DefaultChecked = false, IsAdvanced = true,
            Description = "Minidumps de pantallas azules. Ocupan mucho; útiles solo para depurar.",
            GetPaths = () =>
            {
                var list = new List<string> { WinDir("Minidump") };
                var big = WinDir("MEMORY.DMP");
                if (File.Exists(big)) list.Add(big);
                return list;
            }
        },
        new()
        {
            Id = "adv_logs", Name = "Registros de Windows", Kind = TargetKind.Files,
            DefaultChecked = false, IsAdvanced = true,
            Description = "Archivos .log de la carpeta de registros del sistema (WINDIR\\Logs).",
            Pattern = "*.log",
            GetPaths = () => [WinDir("Logs")]
        },

        // ---------- Registro (limpiador de registro, estilo CCleaner) ----------
        // Todo es HKCU (sin admin) y con backup .reg OBLIGATORIO antes de borrar:
        // si el backup falla, no se limpia. El escaneo cuenta problemas; la
        // limpieza los borra y reporta cuántos quedaron borrados.
        new()
        {
            Id = "reg_ext", Name = "Extensiones de archivo huérfanas", Kind = TargetKind.RegistryScan,
            DefaultChecked = true, IsAdvanced = true,
            Description = "Clases de extensión que apuntan a un programa que ya no está instalado. Con backup .reg automático.",
            RegistryCategory = RegistryCleanCategory.OrphanedFileExtensions
        },
        new()
        {
            Id = "reg_unins", Name = "Restos de programas desinstalados", Kind = TargetKind.RegistryScan,
            DefaultChecked = true, IsAdvanced = true,
            Description = "Entradas de desinstalación de programas que ya no existen. Con backup .reg automático.",
            RegistryCategory = RegistryCleanCategory.UninstallLeftovers
        },
        new()
        {
            Id = "reg_mui", Name = "Nombres de apps obsoletos (MuiCache)", Kind = TargetKind.RegistryScan,
            DefaultChecked = true, IsAdvanced = true,
            Description = "Nombres cacheados de ejecutables que ya no existen (histórico de apps ejecutadas). Con backup .reg automático.",
            RegistryCategory = RegistryCleanCategory.StaleMuiCache
        },

        // ===== Liberador de espacio de Windows (delegado a cleanmgr) =====
        // Estos targets no los borra WinForge: los ejecuta cleanmgr con su propio
        // perfil. Se ofrecen desmarcados para que nunca se limpien sin querer.
        new()
        {
            Id = "lic_drivers", Name = "Paquetes de controladores de dispositivos",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Device Driver Packages",
            MeasureWithHandler = false,
            // Solo las versiones viejas: cleanmgr borra el paquete anterior de cada
            // controlador, no el DriverStore entero (que incluye el que está en uso).
            GetPaths = StaleDriverPackages,
            Description = "Versiones viejas de paquetes de controladores. Las borra el Liberador de espacio del sistema."
        },
        new()
        {
            Id = "lic_defender", Name = "Microsoft Defender (definiciones viejas)",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Windows Defender",
            // El Liberador no toca "Definition Updates": borra la copia local de
            // definiciones y los soportes de diagnóstico (valor Folder de la categoría).
            GetPaths = () => DiskCleanupCategoryPaths("Windows Defender",
                Path.Combine(ProgramData, "Microsoft", "Windows Defender", "LocalCopy"),
                Path.Combine(ProgramData, "Microsoft", "Windows Defender", "Support")),
            Description = "Copias locales de definiciones y registros de soporte de Defender. Los borra el Liberador de espacio."
        },
        new()
        {
            Id = "lic_windowsold", Name = "Instalaciones anteriores (Windows.old)",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Previous Installations",
            GetPaths = () => [Path.Combine(Path.GetPathRoot(WinDir())!, "Windows.old")],
            Description = "Copia de la versión anterior de Windows. Libera mucho espacio, pero borra la opción de volver atrás."
        },
        new()
        {
            Id = "lic_esd", Name = "Archivos de instalación ESD de Windows",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Windows ESD installation files",
            // SetupDirectories de la categoría: ESD\Windows, $Windows.~WS y ESD\Download.
            GetPaths = () => DiskCleanupCategoryPaths("Windows ESD installation files",
                Path.Combine(DriveRoot(), "ESD", "Windows"), Path.Combine(DriveRoot(), "ESD", "Download")),
            Description = "Archivos de instalación usados para restablecer Windows. Los borra el Liberador de espacio."
        },
        new()
        {
            Id = "lic_updatecleanup", Name = "Limpieza de actualizaciones de Windows",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Update Cleanup",
            // No se mide: la categoría limpia componentes reemplazados del almacén
            // (WinSxS) y solo Windows sabe cuánto puede liberar. Inventar una carpeta
            // daba un número que no era el del Liberador.
            GetPaths = null,
            Description = "Componentes reemplazados de Windows Update. El tamaño lo calcula el Liberador al limpiar."
        },
        new()
        {
            Id = "lic_upgradelogs", Name = "Registros de actualización de Windows",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Windows Upgrade Log Files",
            // SetupDirectories de la categoría: solo Windows\Panther.
            GetPaths = () => DiskCleanupCategoryPaths("Windows Upgrade Log Files", WinDir("Panther")),
            Description = "Registros de instalaciones y actualizaciones anteriores de Windows."
        },
        new()
        {
            Id = "lic_upgradediscarded", Name = "Archivos descartados de la actualización",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Upgrade Discarded Files",
            // SetupDirectories: $WINDOWS.~Q, $INPLACE.~TR y $Windows.~LS.
            GetPaths = () => DiskCleanupCategoryPaths("Upgrade Discarded Files",
                Path.Combine(DriveRoot(), "$WINDOWS.~Q"), Path.Combine(DriveRoot(), "$INPLACE.~TR"),
                Path.Combine(DriveRoot(), "$Windows.~LS")),
            Description = "Archivos que la actualización descartó y ya no se usan."
        },
        new()
        {
            Id = "lic_resetlogs", Name = "Registros de restablecimiento de Windows",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Windows Reset Log Files",
            // setupcln con ResetLogs=1 limpia los registros de restablecimiento ($SysReset).
            GetPaths = () => DiskCleanupCategoryPaths("Windows Reset Log Files",
                Path.Combine(DriveRoot(), "$SysReset", "Logs")),
            Description = "Registros de restablecimientos anteriores del sistema."
        },
        new()
        {
            Id = "lic_tempsetup", Name = "Archivos temporales de instalación",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Temporary Setup Files",
            // SetupDirectories de la categoría: $Windows.~BT.
            GetPaths = () => DiskCleanupCategoryPaths("Temporary Setup Files",
                Path.Combine(DriveRoot(), "$Windows.~BT")),
            Description = "Archivos temporales de instaladores de Windows."
        },
        new()
        {
            Id = "lic_tempsync", Name = "Archivos temporales de sincronización",
            Kind = TargetKind.DiskCleanup, DefaultChecked = false, IsAdvanced = true,
            DiskCleanupCategoryId = "Temporary Sync Files",
            // Esta categoría la atiende wmp.dll (caché de archivos transcodificados
            // de Windows Media Player), no %WINDIR%\Temp.
            GetPaths = () => DiskCleanupCategoryPaths("Temporary Sync Files",
                Path.Combine(LocalAppData, "Microsoft", "Media Player", "Transcoded Files Cache"),
                Path.Combine(LocalAppData, "Microsoft", "Media Player", "Transcoded Files")),
            Description = "Caché de archivos transcodificados de Windows Media Player. Los borra el Liberador de espacio."
        }
    ];

    // =====================================================================
    // Peso real: handler COM del Liberador de espacio (IEmptyVolumeCache)
    // =====================================================================

    [ComImport, Guid("8FCE5227-04DA-11D1-A004-00805F8ABE06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEmptyVolumeCache
    {
        [PreserveSig]
        int Initialize(IntPtr hkRegKey, [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume,
            out IntPtr ppwszDisplayName, out IntPtr ppwszDescription, out uint pdwFlags);

        [PreserveSig]
        int GetSpaceUsed(out ulong pdwSpaceUsed, IntPtr picb);

        [PreserveSig]
        int Purge(out ulong pdwSpacePurged, IntPtr picb);

        [PreserveSig]
        int ShowProperties(IntPtr hwnd);

        [PreserveSig]
        int Deactivate(out uint pdwFlags);
    }

    [ComImport, Guid("6E793361-73C6-11D0-8469-00AA00442901"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEmptyVolumeCacheCallback
    {
        [PreserveSig]
        int ScanProgress(ulong dwlSpaceUsed, uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszStatus);

        [PreserveSig]
        int PurgeProgress(ulong dwlSpaceFreed, ulong dwlSpaceToFree, uint dwFlags,
            [MarshalAs(UnmanagedType.LPWStr)] string? pcwszStatus);
    }

    /// <summary>Recibe el progreso del handler: algunos informan el total solo por acá.</summary>
    [ComVisible(true)]
    public sealed class SpaceUsedProgress : IEmptyVolumeCacheCallback
    {
        public long Max { get; private set; }

        public int ScanProgress(ulong dwlSpaceUsed, uint dwFlags, string? pcwszStatus)
        {
            if ((long)dwlSpaceUsed > Max) Max = (long)dwlSpaceUsed;
            return 0;
        }

        public int PurgeProgress(ulong dwlSpaceFreed, ulong dwlSpaceToFree, uint dwFlags, string? pcwszStatus) => 0;
    }

    /// <summary>
    /// Le pregunta el tamaño a la misma implementación que usa el Liberador. Devuelve
    /// null si el handler no puede medir acá (sin permiso, sin carpeta, o no soporta).
    /// </summary>
    private static long? MeasureWithVolumeCacheHandler(string categoryId)
    {
        long? measured = null;

        void Measure()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\{categoryId}");
                if (key?.GetValue("") is not string clsidText || !Guid.TryParse(clsidText, out var clsid))
                    return;

                var type = Type.GetTypeFromCLSID(clsid);
                if (type is null || Activator.CreateInstance(type) is not IEmptyVolumeCache handler)
                    return;

                if (handler.Initialize(key.Handle.DangerousGetHandle(), DriveRoot(), out _, out _, out _) < 0)
                    return;

                var progress = new SpaceUsedProgress();
                IntPtr callback = Marshal.GetComInterfaceForObject(progress, typeof(IEmptyVolumeCacheCallback));
                try
                {
                    if (handler.GetSpaceUsed(out ulong reported, callback) < 0) return;
                    measured = Math.Max((long)reported, progress.Max);
                }
                finally
                {
                    Marshal.Release(callback);
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException
                or NotSupportedException or ArgumentException)
            {
                // Handler ausente o que no acepta medición: queda el respaldo por carpetas.
            }
        }

        // Los handlers son COM de apartamento: se llaman en un hilo STA propio con tope
        // de tiempo, para que un handler lento no trabe el análisis.
        var thread = new Thread(Measure) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(20)))
            return null;

        return measured;
    }

    // =====================================================================
    // DriverStore: solo los paquetes viejos que el Liberador borra de verdad
    // =====================================================================

    /// <summary>
    /// Devuelve las carpetas del DriverStore que son una versión vieja de otro
    /// paquete (mismo INF y misma arquitectura). Es lo que borra la categoría
    /// "Paquetes de controladores" del Liberador: sumar todo FileRepository
    /// incluye también el paquete activo (por ejemplo el driver de video actual)
    /// y muestra el doble de lo que Windows libera.
    /// </summary>
    private static IEnumerable<string> StaleDriverPackages()
    {
        var stale = new List<string>();
        string root = WinDir("System32", "DriverStore", "FileRepository");
        if (!Directory.Exists(root)) return stale;

        try
        {
            var groups = new Dictionary<string, List<DriverPackageFolder>>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                // <inf>.inf_<arquitectura>_<hash>: el hash identifica la versión, así
                // que se agrupa sin él para separar versiones del mismo paquete.
                string name = Path.GetFileName(dir);
                int cut = name.LastIndexOf('_');
                string package = cut > 0 ? name[..cut] : name;

                if (!groups.TryGetValue(package, out var list))
                    groups[package] = list = [];
                list.Add(new DriverPackageFolder(dir, ReadDriverStamp(dir)));
            }

            foreach (var list in groups.Values)
            {
                if (list.Count < 2) continue;

                var newest = list.OrderByDescending(f => f.Stamp).First();
                foreach (var folder in list)
                {
                    if (!string.Equals(folder.Path, newest.Path, StringComparison.OrdinalIgnoreCase))
                        stale.Add(folder.Path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sin permiso para enumerar el store se informa 0 B: el Liberador sigue
            // funcionando y el usuario no ve un tamaño inventado.
        }

        return stale;
    }

    private sealed record DriverPackageFolder(string Path, DriverPackageStamp Stamp);

    /// <summary>
    /// Rutas que declara la propia categoría del Liberador en VolumeCaches: "Folder"
    /// para el handler de carpetas y "SetupDirectories" para el de setup. Es la
    /// fuente de verdad de qué borra cada categoría; medir carpetas parecidas daba
    /// números que no coincidían con los del Liberador (Defender, ESD, upgrade...).
    /// </summary>
    private static IEnumerable<string> DiskCleanupCategoryPaths(string categoryId, params string[] fallback)
    {
        var paths = new List<string>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\{categoryId}");
            if (key is not null)
            {
                if (key.GetValue("Folder") is string folders)
                    AddDeclaredPaths(folders, '|', paths);
                if (key.GetValue("SetupDirectories") is string setupDirectories)
                    AddDeclaredPaths(setupDirectories, ';', paths);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            // Sin permiso para leer la categoría se usan las rutas conocidas.
        }

        return paths.Count > 0 ? paths : fallback;
    }

    private static void AddDeclaredPaths(string raw, char separator, List<string> paths)
    {
        foreach (var part in raw.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string resolved = ResolveDeclaredPath(part);
            if (!string.IsNullOrWhiteSpace(resolved)) paths.Add(resolved);
        }
    }

    /// <summary>
    /// SetupDirectories usa rutas relativas: "Windows\Panther" cuelga de %WINDIR% y
    /// entradas como "$Windows.~BT" o "ESD\Windows" de la raíz del sistema.
    /// </summary>
    private static string ResolveDeclaredPath(string raw)
    {
        string path = Environment.ExpandEnvironmentVariables(raw);
        if (Path.IsPathRooted(path)) return path;

        const string windowsPrefix = @"Windows\";
        if (path.StartsWith(windowsPrefix, StringComparison.OrdinalIgnoreCase))
            return Path.Combine(WinDir(), path[windowsPrefix.Length..]);

        return Path.Combine(DriveRoot(), path);
    }

    private static string DriveRoot() => Path.GetPathRoot(WinDir()) ?? @"C:\";

    /// <summary>Fecha y versión de DriverVer; la fecha de la carpeta es el respaldo.</summary>
    private readonly record struct DriverPackageStamp(DateTime When, Version? Version)
        : IComparable<DriverPackageStamp>
    {
        public int CompareTo(DriverPackageStamp other)
        {
            int byDate = When.CompareTo(other.When);
            if (byDate != 0) return byDate;
            return Version is null || other.Version is null ? 0 : Version.CompareTo(other.Version);
        }
    }

    private static DriverPackageStamp ReadDriverStamp(string folder)
    {
        string? driverVer = null;
        try
        {
            foreach (var inf in Directory.EnumerateFiles(folder, "*.inf", SearchOption.TopDirectoryOnly))
            {
                driverVer = ReadDriverVerLine(inf);
                if (driverVer != null) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        DateTime when = default;
        Version? version = null;
        if (driverVer != null)
        {
            var parts = driverVer.Split(',');
            if (DateTime.TryParse(parts[0].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                when = date;
            if (parts.Length > 1 && Version.TryParse(parts[1].Trim(), out var parsed))
                version = parsed;
        }

        if (when == default && version is null)
        {
            try { when = Directory.GetLastWriteTimeUtc(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return new DriverPackageStamp(when, version);
    }

    /// <summary>Lee la línea DriverVer del INF respetando su codificación (UTF-16 o ANSI).</summary>
    private static string? ReadDriverVerLine(string infPath)
    {
        try
        {
            using var stream = File.OpenRead(infPath);
            var head = new byte[3];
            int read = stream.Read(head, 0, head.Length);
            stream.Position = 0;

            Encoding encoding =
                read >= 2 && head[0] == 0xFF && head[1] == 0xFE ? Encoding.Unicode :
                read >= 2 && head[0] == 0xFE && head[1] == 0xFF ? Encoding.BigEndianUnicode :
                read >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? Encoding.UTF8 :
                Encoding.Latin1;

            using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
            for (int i = 0; i < 500; i++)
            {
                var line = reader.ReadLine();
                if (line is null) return null;

                var trimmed = line.Trim();
                if (trimmed.StartsWith("DriverVer", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = trimmed.IndexOf('=');
                    if (eq >= 0) return trimmed[(eq + 1)..].Trim();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static readonly CleanupCategoryInfo[] CustomCategories =
    [
        new("temporales", "Archivos temporales de Windows",
            "Archivos temporales de Windows y de tu sesión. Se pueden analizar antes de limpiar.",
            CustomTargets.Where(t => t.Id.StartsWith("temp_", StringComparison.Ordinal)).Select(ToInfo).ToList()),
        new("sistema", "Sistema de Windows",
            "Archivos temporales y de error del sistema operativo.",
            CustomTargets.Where(t => t.Id.StartsWith("sys_", StringComparison.Ordinal)).Select(ToInfo).ToList()),
        new("multimedia", "Multimedia",
            "Miniaturas, cachés del Explorador y de reproducción.",
            CustomTargets.Where(t => t.Id.StartsWith("mm_", StringComparison.Ordinal)).Select(ToInfo).ToList()),
        new("aplicaciones", "Aplicaciones",
            "Cachés temporales de aplicaciones instaladas.",
            CustomTargets.Where(t => t.Id.StartsWith("app_", StringComparison.Ordinal)).Select(ToInfo).ToList()),
        new("utilidades", "Utilidades",
            "Recientes de la sesión y autocompletados del historial (Windows).",
            CustomTargets.Where(t => t.Id.StartsWith("ut_", StringComparison.Ordinal)).Select(ToInfo).ToList()),
        new("descargas", "Descargas de Windows",
            "Descargas de actualizaciones y cachés de distribución de Windows.",
            CustomTargets.Where(t => t.Id.StartsWith("dl_", StringComparison.Ordinal)).Select(ToInfo).ToList()),
        new("liberador", "Liberador de espacio",
            "Categorías que administra Windows (controladores, Defender, Windows.old). El análisis muestra un tamaño estimado; al limpiar, cleanmgr hace el borrado real.",
            CustomTargets.Where(t => t.Id.StartsWith("lic_", StringComparison.Ordinal)).Select(ToInfo).ToList()),
        new("avanzado", "Avanzado",
            "Limpieza de bajo nivel, recomendada solo para usuarios que saben lo que borran.",
            CustomTargets.Where(t => t.Id.StartsWith("adv_", StringComparison.Ordinal)).Select(ToInfo).ToList()),
        new("registro", "Registro",
            "Problemas del registro de Windows (HKCU): se respaldan en .reg antes de borrar nada.",
            CustomTargets.Where(t => t.Id.StartsWith("reg_", StringComparison.Ordinal)).Select(ToInfo).ToList())
    ];

    private static CleanupTargetInfo ToInfo(Target t) => new(t.Id, t.Name, t.Description, t.DefaultChecked, t.Kind == TargetKind.Analysis, t.IsAdvanced);

    // =====================================================================
    // Navegadores (pestaña Chequeo)
    // =====================================================================

    private sealed class BrowserDef
    {
        public required string Id { get; init; }
        public required string DisplayName { get; init; }
        public required string ProcessName { get; init; }
        public required string Accent { get; init; }

        /// <summary>Rutas de perfiles (se resuelven si existen): Chromium → User Data\*, Firefox → Profiles\*.</summary>
        public required Func<List<string>> Profiles { get; init; }

        /// <summary>Rutas de caché por perfil.</summary>
        public required Func<string, List<string>> CachePaths { get; init; }

        /// <summary>Rutas candidatas del EXE: la primera que existe se usa para extraer el ícono real.</summary>
        public required Func<string?> ExePath { get; init; }

        public required string[] CookieFiles { get; init; }
        public required string[] HistoryFiles { get; init; }
        public bool IsMozilla { get; init; }
    }

    private static readonly BrowserDef[] Browsers =
    [
        new()
        {
            Id = "chrome", DisplayName = "Google Chrome", ProcessName = "chrome", Accent = "#4285F4",
            Profiles = () => ChromiumProfiles(Path.Combine(LocalAppData, "Google", "Chrome", "User Data")),
            CachePaths = ChromiumCachePaths,
            ExePath = () => FindFirstExe(
                Path.Combine(ProgFiles, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(ProgFilesX86, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(LocalAppData, "Google", "Chrome", "Application", "chrome.exe")),
            CookieFiles = ["Network\\Cookies", "Cookies"],
            HistoryFiles = ["History"]
        },
        new()
        {
            Id = "edge", DisplayName = "Microsoft Edge", ProcessName = "msedge", Accent = "#0078D7",
            Profiles = () => ChromiumProfiles(Path.Combine(LocalAppData, "Microsoft", "Edge", "User Data")),
            CachePaths = ChromiumCachePaths,
            ExePath = () => FindFirstExe(
                Path.Combine(ProgFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(ProgFiles, "Microsoft", "Edge", "Application", "msedge.exe")),
            CookieFiles = ["Network\\Cookies", "Cookies"],
            HistoryFiles = ["History"]
        },
        new()
        {
            Id = "brave", DisplayName = "Brave", ProcessName = "brave", Accent = "#FB542B",
            Profiles = () => ChromiumProfiles(Path.Combine(LocalAppData, "BraveSoftware", "Brave-Browser", "User Data")),
            CachePaths = ChromiumCachePaths,
            ExePath = () => FindFirstExe(
                Path.Combine(ProgFiles, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                Path.Combine(LocalAppData, "BraveSoftware", "Brave-Browser", "Application", "brave.exe")),
            CookieFiles = ["Network\\Cookies", "Cookies"],
            HistoryFiles = ["History"]
        },
        new()
        {
            Id = "opera", DisplayName = "Opera", ProcessName = "opera", Accent = "#FF1B2D",
            Profiles = () =>
            {
                // Opera moderno (GX 2024+) usa layout CHROMIUM: los perfiles viven en
                // subcarpetas (Roaming\...\Opera GX Stable\Default con Cookies/History
                // y Local\...\Default con la Cache). Opera viejo mantenía los datos
                // directo en la raíz. ChromiumProfiles cubre ambos: enumera subcarpetas
                // con datos y agrega la raíz si ella misma tiene Cookies/Cache.
                var list = new List<string>();
                var roots = new[]
                {
                    Path.Combine(AppDataRoaming, "Opera Software", "Opera Stable"),
                    Path.Combine(AppDataRoaming, "Opera Software", "Opera GX Stable"),
                    Path.Combine(LocalAppData, "Opera Software", "Opera Stable"),
                    Path.Combine(LocalAppData, "Opera Software", "Opera GX Stable")
                };
                foreach (var root in roots)
                {
                    foreach (var profile in ChromiumProfiles(root))
                        if (!list.Contains(profile, StringComparer.OrdinalIgnoreCase))
                            list.Add(profile);
                }
                return list;
            },
            ExePath = () => FindFirstExe(
                Path.Combine(LocalAppData, "Programs", "Opera", "opera.exe"),
                Path.Combine(ProgFiles, "Opera", "opera.exe")),
            CachePaths = p =>
            {
                // Cachés estándar de Chromium dentro del perfil + cachés propias de
                // Opera a nivel raíz (hermanas de Default en el layout nuevo).
                var paths = new List<string>(ChromiumCachePaths(p));
                var root = Path.GetFileName(p).Equals("Default", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(p)
                    : p;
                if (root != null)
                {
                    paths.Add(Path.Combine(root, "GPUPersistentCache"));
                    paths.Add(Path.Combine(root, "GrShaderCache"));
                    paths.Add(Path.Combine(root, "ShaderCache"));
                }
                // Caché de sistema propia del layout nuevo de Opera GX.
                paths.Add(Path.Combine(p, "System Cache"));
                return paths;
            },
            CookieFiles = ["Network\\Cookies", "Cookies"],
            HistoryFiles = ["History"]
        },
        new()
        {
            Id = "thorium", DisplayName = "Thorium", ProcessName = "thorium", Accent = "#5B8DEF",
            Profiles = () => ChromiumProfiles(Path.Combine(LocalAppData, "Thorium", "User Data")),
            CachePaths = ChromiumCachePaths,
            ExePath = () => FindFirstExe(
                Path.Combine(LocalAppData, "Thorium", "Application", "thorium.exe"),
                Path.Combine(ProgFiles, "Thorium", "thorium.exe"),
                Path.Combine(ProgFilesX86, "Thorium", "thorium.exe")),
            CookieFiles = ["Network\\Cookies", "Cookies"],
            HistoryFiles = ["History"]
        },
        new()
        {
            Id = "vivaldi", DisplayName = "Vivaldi", ProcessName = "vivaldi", Accent = "#EF3939",
            Profiles = () => ChromiumProfiles(Path.Combine(LocalAppData, "Vivaldi", "User Data")),
            CachePaths = ChromiumCachePaths,
            ExePath = () => FindFirstExe(
                Path.Combine(LocalAppData, "Vivaldi", "Application", "vivaldi.exe"),
                Path.Combine(ProgFiles, "Vivaldi", "Application", "vivaldi.exe"),
                Path.Combine(ProgFilesX86, "Vivaldi", "Application", "vivaldi.exe")),
            CookieFiles = ["Network\\Cookies", "Cookies"],
            HistoryFiles = ["History"]
        },
        new()
        {
            Id = "firefox", DisplayName = "Mozilla Firefox", ProcessName = "firefox", Accent = "#FF7139", IsMozilla = true,
            Profiles = () =>
            {
                var list = new List<string>();
                AddProfiles(list, Path.Combine(AppDataRoaming, "Mozilla", "Firefox", "Profiles"));
                AddProfiles(list, Path.Combine(LocalAppData, "Mozilla", "Firefox", "Profiles"));
                return list;
            },
            ExePath = () => FindFirstExe(
                Path.Combine(ProgFiles, "Mozilla Firefox", "firefox.exe"),
                Path.Combine(ProgFilesX86, "Mozilla Firefox", "firefox.exe")),
            CachePaths = p =>
            [
                Path.Combine(p, "cache2"),
                Path.Combine(p, "startupCache"),
                Path.Combine(p, "cache")
            ],
            CookieFiles = ["cookies.sqlite"],
            HistoryFiles = ["places.sqlite"]
        }
    ];

    /// <summary>
    /// Devuelve la primera ruta que existe. Útil para buscar el EXE de un navegador
    /// entre varios lugares de instalación posibles (Program Files, x86, LocalAppData).
    /// </summary>
    private static string? FindFirstExe(params string[] candidates)
    {
        foreach (var path in candidates)
            if (File.Exists(path))
                return path;
        return null;
    }

    private static void AddProfiles(List<string> list, string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            // Solo perfiles con datos reales de navegación (excluye carpetas de respaldo).
            if (HasBrowserData(dir))
                list.Add(dir);
        }
    }

    private static List<string> ChromiumProfiles(string userData)
    {
        var list = new List<string>();
        if (!Directory.Exists(userData)) return list;
        foreach (var dir in Directory.EnumerateDirectories(userData))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith(".", StringComparison.Ordinal) ||
                name.Equals("System Profile", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Crashes", StringComparison.OrdinalIgnoreCase))
                continue;
            if (HasBrowserData(dir))
                list.Add(dir);
        }
        // Opera mantiene los datos directamente en Opera Stable/Opera GX Stable,
        // no dentro de subcarpetas Default/Profile como Chrome.
        if (HasBrowserData(userData) && !list.Contains(userData, StringComparer.OrdinalIgnoreCase))
            list.Add(userData);
        return list;
    }

    private static List<string> ChromiumCachePaths(string profile) =>
    [
        Path.Combine(profile, "Cache"),
        Path.Combine(profile, "Code Cache"),
        Path.Combine(profile, "GPUCache"),
        Path.Combine(profile, "Media Cache"),
        Path.Combine(profile, "Service Worker", "CacheStorage"),
        Path.Combine(profile, "Service Worker", "ScriptCache")
    ];

    private static bool HasBrowserData(string profileDir)
    {
        try
        {
            return Directory.Exists(Path.Combine(profileDir, "Cache")) ||
                   Directory.Exists(Path.Combine(profileDir, "cache2")) ||
                   File.Exists(Path.Combine(profileDir, "Cookies")) ||
                   File.Exists(Path.Combine(profileDir, "cookies.sqlite")) ||
                   File.Exists(Path.Combine(profileDir, "History"));
        }
        catch
        {
            return false;
        }
    }

    // =====================================================================
    // ICleanupService
    // =====================================================================

    public IReadOnlyList<CleanupCategoryInfo> GetCustomCategories() => CustomCategories;

    public IReadOnlyList<BrowserCleanupInfo> GetBrowsers()
    {
        var result = new List<BrowserCleanupInfo>(Browsers.Length);
        foreach (var b in Browsers)
        {
            List<string> profiles;
            try { profiles = b.Profiles(); }
            catch { profiles = []; }
            string? exePath = null;
            try { exePath = b.ExePath(); } catch { }

            // Está instalado si: (a) encontró perfiles con datos reales, o (b) el
            // EXE existe en alguna ruta de instalación. Con solo la carpeta User Data
            // no alcanza: después de un debloat queda vacía y no queremos mostrar el
            // navegador.
            bool hasExe = !string.IsNullOrEmpty(exePath) && File.Exists(exePath);
            bool installed = profiles.Count > 0 || hasExe;

            bool running;
            try { running = Process.GetProcessesByName(b.ProcessName).Length > 0; }
            catch { running = false; }
            result.Add(new BrowserCleanupInfo(b.Id, b.DisplayName, b.ProcessName, b.Accent, exePath ?? "", installed, running, profiles));
        }
        return result;
    }

    public Task<CleanupScanResult> ScanCustomAsync(
        IReadOnlyCollection<string> targetIds, IProgress<string>? progress = null, CancellationToken ct = default)
        => Task.Run(() => ScanCustomSync(targetIds, progress, ct), ct);

    public Task<CleanupScanResult> ScanBrowserAsync(
        string browserId, IReadOnlyCollection<BrowserSubItem> items, CancellationToken ct = default)
        => Task.Run(() => ScanBrowserSync(browserId, items, ct), ct);

    public Task<CleanupCleanResult> CleanCustomAsync(
        IReadOnlyCollection<string> targetIds, IProgress<string>? progress = null, CancellationToken ct = default)
        => Task.Run(() => CleanCustomSync(targetIds, progress, ct), ct);

    public Task<CleanupCleanResult> CleanBrowserAsync(
        string browserId, IReadOnlyCollection<BrowserSubItem> items, bool closeIfRunning, CancellationToken ct = default)
        => Task.Run(() => CleanBrowserSync(browserId, items, closeIfRunning, ct), ct);

    // =====================================================================
    // Análisis
    // =====================================================================

    private CleanupScanResult ScanCustomSync(IReadOnlyCollection<string> ids, IProgress<string>? progress, CancellationToken ct)
    {
        var results = new List<CleanupItemResult>(ids.Count);
        var warnings = new List<string>();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var target = CustomTargets.FirstOrDefault(t => t.Id == id);
            if (target == null) continue;
            progress?.Report(target.Name);
            results.Add(ScanTarget(target, warnings, ct));
        }
        return new CleanupScanResult(results, results.Sum(r => r.Bytes), warnings);
    }

    private CleanupItemResult ScanTarget(Target t, List<string> warnings, CancellationToken ct)
    {
        switch (t.Kind)
        {
            case TargetKind.Analysis:
            {
                return new CleanupItemResult(t.Id, t.Name, 0, AnalyzePathEntries().Count, AnalysisOnly: true);
            }
            case TargetKind.RegistryValues:
            {
                int count = CountRegistryValues(t);
                return new CleanupItemResult(t.Id, t.Name, 0, count, AnalysisOnly: false);
            }
            case TargetKind.RegistryScan:
            {
                int count = _registry?.Scan(t.RegistryCategory).Count ?? 0;
                return new CleanupItemResult(t.Id, t.Name, 0, count, AnalysisOnly: false);
            }
            case TargetKind.DiskCleanup:
            {
                // Peso real: se lo pregunta el mismo handler COM que usa el Liberador.
                if (t.MeasureWithHandler && t.DiskCleanupCategoryId is string categoryId
                    && MeasureWithVolumeCacheHandler(categoryId) is long measured)
                {
                    _logging.LogInfo($"[Liberador] {t.Id}: {measured} bytes según el handler de Windows ({categoryId})");
                    return new CleanupItemResult(t.Id, t.Name, measured, 0, AnalysisOnly: false);
                }

                // Respaldo: carpetas que administra cada categoría (handlers que no miden).
                // El borrado real siempre lo hace cleanmgr.
                if (t.GetPaths is null)
                {
                    _logging.LogInfo($"[Liberador] {t.Id}: sin carpetas declaradas, se mide cuando limpia cleanmgr.");
                    return new CleanupItemResult(t.Id, t.Name, 0, -1, AnalysisOnly: false,
                        Warning: "Se limpia con el Liberador de espacio de Windows.");
                }

                var sources = ExpandPaths(t.GetPaths).ToList();
                long bytes = 0; int files = 0;
                foreach (var path in sources)
                {
                    ct.ThrowIfCancellationRequested();
                    ScanPath(path, null, ref bytes, ref files, warnings);
                }

                // Deja rastro de QUÉ se midió para poder compararlo con el Liberador.
                _logging.LogInfo($"[Liberador] {t.Id}: {bytes} bytes ({files} archivos) en {string.Join(" | ", sources)}");
                return new CleanupItemResult(t.Id, t.Name, bytes, files, AnalysisOnly: false,
                    bytes > 0 ? "Tamaño estimado de las carpetas que administra Windows." : null);
            }
            default:
            {
                long bytes = 0; int files = 0;
                var paths = ExpandPaths(t.GetPaths);
                foreach (var path in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    ScanPath(path, t.Pattern, ref bytes, ref files, warnings);
                }
                return new CleanupItemResult(t.Id, t.Name, bytes, files, AnalysisOnly: false);
            }
        }
    }

    private static void ScanPath(string path, string? pattern, ref long bytes, ref int files, List<string> warnings)
    {
        try
        {
            if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                bytes += fi.Length; files++;
                return;
            }
            if (!Directory.Exists(path)) return;
            foreach (var f in Directory.EnumerateFiles(path, pattern ?? "*", SearchOption.AllDirectories))
            {
                try { bytes += new FileInfo(f).Length; files++; }
                catch { /* archivo en uso: solo se omite del total */ }
            }
        }
        catch (UnauthorizedAccessException)
        {
            warnings.Add($"Sin permisos para leer: {path}");
        }
        catch (Exception ex) when (ex is IOException or DirectoryNotFoundException)
        {
            // Carpeta desapareció a mitad del análisis: se omite.
        }
    }

    private static List<string> AnalyzePathEntries()
    {
        var invalid = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            string? path;
            try { path = Environment.GetEnvironmentVariable("PATH", scope); }
            catch { continue; }
            if (string.IsNullOrWhiteSpace(path)) continue;
            foreach (var raw in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = raw.Trim().Trim('"');
                if (entry.Length == 0) continue;
                if (entry.StartsWith("%", StringComparison.Ordinal))
                {
                    // Expandir variables %VAR% para validar la ruta real.
                    entry = Environment.ExpandEnvironmentVariables(entry);
                }
                if (seen.Add(entry) && !Directory.Exists(entry))
                    invalid.Add(raw.Trim());
            }
        }
        return invalid;
    }

    private static int CountRegistryValues(Target t)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(t.RegistryPath!);
            if (key == null) return 0;
            return key.GetValueNames().Count(n => MatchesAny(n, t.RegistryPatterns!));
        }
        catch { return 0; }
    }

    private CleanupScanResult ScanBrowserSync(string browserId, IReadOnlyCollection<BrowserSubItem> items, CancellationToken ct)
    {
        var browser = Browsers.FirstOrDefault(b => b.Id == browserId);
        if (browser == null) return new CleanupScanResult([], 0, []);
        var results = new List<CleanupItemResult>();
        var warnings = new List<string>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            long bytes = 0; int files = 0;
            foreach (var profile in SafeProfiles(browser))
            {
                foreach (var path in BrowserSubPaths(browser, item, profile))
                    ScanPath(path, null, ref bytes, ref files, warnings);
            }
            results.Add(new CleanupItemResult(BrowserItemId(browser.Id, item), BrowserItemName(item), bytes, files, false));
        }
        return new CleanupScanResult(results, results.Sum(r => r.Bytes), warnings);
    }

    // =====================================================================
    // Limpieza
    // =====================================================================

    private CleanupCleanResult CleanCustomSync(IReadOnlyCollection<string> ids, IProgress<string>? progress, CancellationToken ct)
    {
        var results = new List<CleanupItemResult>(ids.Count);
        var warnings = new List<string>();

        // El Liberador de espacio se ejecuta UNA sola vez con todas las categorías
        // marcadas: cleanmgr guarda la selección completa en su perfil y corre
        // sagerun. Llamarlo por target borraría la selección anterior.
        var diskTargets = ids
            .Select(id => CustomTargets.FirstOrDefault(t => t.Id == id))
            .Where(t => t is { Kind: TargetKind.DiskCleanup })
            .Select(t => t!)
            .ToList();
        if (diskTargets.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report("Liberador de espacio de Windows");
            var categoryIds = diskTargets
                .Select(t => t.DiskCleanupCategoryId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .ToList();

            if (_diskCleanup is null)
            {
                warnings.Add("El Liberador de espacio no está disponible en esta instalación.");
                foreach (var t in diskTargets)
                    results.Add(new CleanupItemResult(t.Id, t.Name, 0, 0, false,
                        "No se pudo ejecutar el Liberador de espacio."));
            }
            else
            {
                var clean = _diskCleanup.CleanCategoriesAsync(categoryIds).GetAwaiter().GetResult();
                if (!clean.Success) warnings.Add(clean.Output);
                foreach (var t in diskTargets)
                    results.Add(new CleanupItemResult(t.Id, t.Name, 0, 0, false,
                        clean.Success ? "Se ejecutó el Liberador de espacio de Windows." : clean.Output));
            }
        }

        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var target = CustomTargets.FirstOrDefault(t => t.Id == id);
            if (target == null) continue;
            if (target.Kind == TargetKind.DiskCleanup) continue;
            progress?.Report(target.Name);
            switch (target.Kind)
            {
                case TargetKind.Analysis:
                    results.Add(new CleanupItemResult(target.Id, target.Name, 0, 0, true,
                        "Esta entrada es solo de análisis: no se borra automáticamente."));
                    break;
                case TargetKind.RegistryValues:
                {
                    int count = DeleteRegistryValues(target, warnings);
                    results.Add(new CleanupItemResult(target.Id, target.Name, 0, count, false));
                    break;
                }
                case TargetKind.RegistryScan:
                {
                    // Re-escanear ANTES de limpiar: solo se borra lo que el
                    // escáner encuentra AHORA (la UI puede haber mostrado un
                    // conteo de hace minutos). El Clean exporta el backup .reg
                    // y aborta sin borrar si el backup falla.
                    var found = _registry?.Scan(target.RegistryCategory) ?? [];
                    if (_registry == null || found.Count == 0)
                    {
                        results.Add(new CleanupItemResult(target.Id, target.Name, 0, 0, false));
                        break;
                    }
                    var clean = _registry.Clean(found);
                    warnings.AddRange(clean.Warnings);
                    if (clean.BackupFile != null)
                        warnings.Add($"Registro: backup en {clean.BackupFile}");
                    results.Add(new CleanupItemResult(target.Id, target.Name, 0,
                        clean.DeletedKeys + clean.DeletedValues, false));
                    break;
                }
                default:
                {
                    long freed = 0; int deleted = 0;
                    foreach (var path in ExpandPaths(target.GetPaths))
                        DeletePath(path, target.Pattern, ref freed, ref deleted, warnings, ct);
                    results.Add(new CleanupItemResult(target.Id, target.Name, freed, deleted, false));
                    break;
                }
            }
        }
        return new CleanupCleanResult(results, results.Sum(r => r.Bytes), warnings);
    }

    private CleanupCleanResult CleanBrowserSync(string browserId, IReadOnlyCollection<BrowserSubItem> items, bool closeIfRunning, CancellationToken ct)
    {
        var browser = Browsers.FirstOrDefault(b => b.Id == browserId);
        if (browser == null) return new CleanupCleanResult([], 0, []);
        var warnings = new List<string>();

        bool running = false;
        try { running = Process.GetProcessesByName(browser.ProcessName).Length > 0; }
        catch { }

        if (running && !closeIfRunning)
        {
            warnings.Add($"{browser.DisplayName} está abierto. No se limpió nada: cerralo o activá la opción de cerrarlo.");
            var skipped = items.Select(i => new CleanupItemResult(BrowserItemId(browser.Id, i), BrowserItemName(i), 0, 0, false)).ToList();
            return new CleanupCleanResult(skipped, 0, warnings);
        }

        if (running)
            CloseProcesses(browser.ProcessName, warnings);

        var results = new List<CleanupItemResult>();
        var profiles = SafeProfiles(browser);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            long freed = 0; int deleted = 0;
            foreach (var profile in profiles)
            {
                foreach (var path in BrowserSubPaths(browser, item, profile))
                    DeletePath(path, null, ref freed, ref deleted, warnings, ct);
            }
            results.Add(new CleanupItemResult(BrowserItemId(browser.Id, item), BrowserItemName(item), freed, deleted, false));
        }
        return new CleanupCleanResult(results, results.Sum(r => r.Bytes), warnings);
    }

    private static void CloseProcesses(string processName, List<string> warnings)
    {
        Process[] procs;
        try { procs = Process.GetProcessesByName(processName); }
        catch { return; }
        foreach (var p in procs)
        {
            try
            {
                if (!p.CloseMainWindow())
                    p.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // El proceso terminó solo entre la consulta y el cierre: ok.
            }
        }
        try
        {
            foreach (var p in procs) p.Dispose();
        }
        catch { }
    }

    private static int DeleteRegistryValues(Target t, List<string> warnings)
    {
        int deleted = 0;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(t.RegistryPath!, writable: true);
            if (key == null) return 0;
            foreach (var name in key.GetValueNames())
            {
                if (MatchesAny(name, t.RegistryPatterns!))
                {
                    try { key.DeleteValue(name, throwOnMissingValue: false); deleted++; }
                    catch (Exception ex) { warnings.Add($"No se pudo borrar {name}: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"No se pudo abrir la clave {t.RegistryPath}: {ex.Message}");
        }
        return deleted;
    }

    private static bool MatchesAny(string name, string[] patterns)
        => patterns.Any(p => p == "*" || string.Equals(p, name, StringComparison.OrdinalIgnoreCase));

    private const uint MOVEFILE_DELAY_UNTIL_REBOOT = 0x00000004;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileEx(string lpExistingFileName, string? lpNewFileName, uint dwFlags);

    /// <summary>
    /// Borra archivos de una carpeta (o un archivo puntual). Conserva la raíz.
    /// Recorre el árbol archivo por archivo: uno bloqueado no aborta el resto de sus
    /// hermanos (antes, un solo temporal en uso dejaba la carpeta casi entera).
    /// Los bloqueos transitorios se reintentan y lo que sigue en uso se programa para
    /// borrarse en el próximo arranque.
    /// </summary>
    private static void DeletePath(string path, string? pattern, ref long freed, ref int deleted, List<string> warnings, CancellationToken ct)
    {
        try
        {
            if (File.Exists(path))
            {
                TryDeleteFile(path, ref freed, ref deleted, warnings);
                return;
            }
            if (!Directory.Exists(path)) return;

            if (pattern != null)
            {
                foreach (var f in Directory.EnumerateFiles(path, pattern, SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    TryDeleteFile(f, ref freed, ref deleted, warnings);
                }
                return;
            }

            DeleteDirectoryContents(path, ref freed, ref deleted, warnings, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            warnings.Add($"No se pudo limpiar: {path}");
        }
    }

    /// <summary>
    /// Vacía una carpeta recursivamente respetando los puntos de reanálisis (junctions
    /// y symlinks no se siguen: borrarían el contenido del destino) y sin abortar por un
    /// archivo bloqueado. Al final intenta borrar las subcarpetas que quedaron vacías.
    /// </summary>
    private static void DeleteDirectoryContents(string dir, ref long freed, ref int deleted, List<string> warnings, CancellationToken ct)
    {
        List<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(dir).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"No se pudo leer la carpeta: {dir}");
            return;
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            FileAttributes attributes;
            try { attributes = File.GetAttributes(entry); }
            catch { continue; } // desapareció entre la enumeración y la consulta

            if ((attributes & FileAttributes.Directory) == 0)
            {
                TryDeleteFile(entry, ref freed, ref deleted, warnings);
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                // Junction/symlink: se borra el enlace, nunca su contenido.
                try { Directory.Delete(entry, false); } catch { }
                continue;
            }

            DeleteDirectoryContents(entry, ref freed, ref deleted, warnings, ct);
            try { Directory.Delete(entry, false); }
            catch { /* quedó algo en uso adentro: ya se reportó a nivel de archivo */ }
        }
    }

    private static void TryDeleteFile(string file, ref long freed, ref int deleted, List<string> warnings)
    {
        long size = 0;
        try { size = new FileInfo(file).Length; } catch { /* en uso: el tamaño es solo informativo */ }

        // 3 intentos: antivirus, indexador o una app cerrando sueltan el handle en ms.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                File.Delete(file);
                freed += size;
                deleted++;
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 2) Thread.Sleep(80);
            }
        }

        // Sigue bloqueado: se programa para el próximo arranque. Es lo que hacen los
        // limpiadores para los temporales de apps abiertas, sin cerrar nada a la fuerza.
        try
        {
            if (MoveFileEx(file, null, MOVEFILE_DELAY_UNTIL_REBOOT))
            {
                warnings.Add(warnings.Count < 50
                    ? $"En uso: se borrará al reiniciar: {file}"
                    : "Algunos archivos en uso se borrarán al reiniciar.");
                return;
            }
        }
        catch { }

        warnings.Add(warnings.Count < 50
            ? $"En uso, no se pudo borrar: {file}"
            : "Algunos archivos quedaron en uso y no se borraron.");
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private static string WinDir(params string[] rest)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return rest.Length == 0 ? root : Path.Combine([root, .. rest]);
    }
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string AppDataRoaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static string ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static string ProgFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string ProgFilesX86 => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

    /// <summary>
    /// Resuelve las rutas declaradas por un target (Files) con tolerancia a fallas:
    /// un target nunca puede tirar el análisis completo por un path inválido.
    /// </summary>
    private static List<string> ExpandPaths(Func<IEnumerable<string>>? getter)
    {
        if (getter == null) return [];
        try { return getter().ToList(); }
        catch { return []; }
    }

    private static List<string> SafeProfiles(BrowserDef b)
    {
        try { return b.Profiles().Where(Directory.Exists).ToList(); }
        catch { return []; }
    }

    private static List<string> BrowserSubPaths(BrowserDef b, BrowserSubItem item, string profile)
    {
        switch (item)
        {
            case BrowserSubItem.Cache:
                try { return b.CachePaths(profile); }
                catch { return new List<string>(); }
            case BrowserSubItem.Cookies:
                return b.CookieFiles.Select(f => Path.Combine(profile, f)).ToList();
            default:
                return b.HistoryFiles.Select(f => Path.Combine(profile, f)).ToList();
        }
    }

    private static string BrowserItemId(string browserId, BrowserSubItem item)
        => $"{browserId}.{item.ToString().ToLowerInvariant()}";

    private static string BrowserItemName(BrowserSubItem item) => item switch
    {
        BrowserSubItem.Cache => "Archivos temporales de internet",
        BrowserSubItem.Cookies => "Cookies",
        _ => "Historial de navegación"
    };
}
