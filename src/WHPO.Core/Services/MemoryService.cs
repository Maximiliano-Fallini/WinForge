using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services;

/// <summary>
/// Implementación del gestor de memoria y latencia usando APIs nativas de Windows.
/// </summary>
public class MemoryService : IMemoryService
{
    private readonly ILoggingService _loggingService;
    private Timer? _autoCleanupTimer;
    private bool _autoCleanupActive;
    // Guard de reentrada: el callback puede durar más que el intervalo (la purga hace
    // un Sleep de 500 ms y el sondeo mínimo es de 100 ms), lo que solaparía llamadas.
    private int _autoCleanupRunning;
    private double _minStandbyMB = 1024;
    private double _maxFreeMB = 4096;
    private int _pollIntervalMs = 1000;
    private int _currentTimerResolution = 156250; // 15.625ms por defecto en Windows
    private int _requestedTimerResolution;        // valor que ESTA app solicitó (para liberarlo exacto)

    // ====== Resolución REAL del tick (medida) ======
    // En Win10 2004+/Win11 NtQueryTimerResolution solo refleja la petición del PROPIO
    // proceso; la resolución efectiva global puede ser más fina (otras apps la fuerzan,
    // p. ej. herramientas de optimización). La única forma de leer el dato real es medir
    // el paso del reloj de interrupción (QueryInterruptTime) contra QPC.
    private const int MinTickChanges = 5;             // saltos mínimos para aceptar la medición
    private const int MinSampleMs = 40;               // piso de ventana de medición
    private const int InterruptSampleTimeoutMs = 250; // techo de seguridad del muestreo
    private const long HighResPollDueHns = -1000;     // sondeo cada 0,1 ms (sub-tick). Cuanto
    // más fino el sondeo, menor la latencia
    // de detección de cada salto: con 0,4 ms
    // el error por intervalo era ±0,4 ms y en
    // ticks gruesos (pocos saltos en la ventana)
    // la mediana se iba ±20% (ej: "1,740 ms").
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_MODIFY_STATE = 0x0002;
    private const uint SYNCHRONIZE = 0x00100000;
    private double _measuredTimerResolutionMs = 15.625;
    private bool _ownTimerRequestActive; // esta app tiene una petición activa (Iniciar)
    private IntPtr _highResTimer;
    private readonly object _measureLock = new();
    private static readonly long QpcFrequency = QueryQpcFrequency();

    private IntPtr GetHighResTimer()
    {
        if (_highResTimer != IntPtr.Zero)
            return _highResTimer;
        try
        {
    // Timer de alta resolución (Win10 1803+): permite esperas sub-milisegundo
    // precisas para sondear el tick más fino (0,5 ms) sin busy-wait.
            _highResTimer = CreateWaitableTimerEx(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, SYNCHRONIZE | TIMER_MODIFY_STATE);
        }
        catch (Exception ex)
        {
    // Sin el timer el medidor cae al sondeo grueso (Sleep): degradación
    // controlada en vez de romper cada medición con la excepción del P/Invoke.
            _loggingService.LogWarning($"Timer de alta resolución no disponible, muestreo degradado: {ex.Message}");
            _highResTimer = IntPtr.Zero;
        }
        return _highResTimer;
    }

    private static long QueryQpcFrequency()
    {
        QueryPerformanceFrequency(out long f);
        return f;
    }
    // OJO con la nomenclatura de NtQueryTimerResolution: MinimumResolution es la MÁS
    // GRUESA (15.625ms) y MaximumResolution la MÁS FINA (0.5ms).
    private int _minTimerResolution = 156250; // 15.625ms (la más gruesa)
    private int _maxTimerResolution = 5000; // 0.5ms (la más fina)
    private bool _timerResolutionQueried = false;
    // Respaldo de la lista en espera por contadores de rendimiento (solo si
    // NtQuerySystemInformation no responde). La lectura principal es nativa.
    private PerformanceCounter? _standbyCoreCounter;
    private PerformanceCounter? _standbyNormalCounter;
    private PerformanceCounter? _standbyReserveCounter;
    private readonly object _standbyFallbackLock = new();
    private readonly object _statsCacheLock = new();
    private readonly object _cleanupSync = new();
    private bool _cleanupRunning;
    private MemoryStats? _cachedMemoryStats;
    private DateTime _lastMemoryStatsRefresh = DateTime.MinValue;
    private PageFileStats? _cachedPageFileStats;
    private DateTime _lastPageFileStatsRefresh = DateTime.MinValue;
    private static readonly TimeSpan StatsCacheDuration = TimeSpan.FromSeconds(1);

    // Constantes para NtSetSystemInformation
    // SYSTEM_MEMORY_LIST_COMMAND (ntdll): 0/1 capturar bits de acceso, 2 vaciar working
    // sets del sistema, 3 volcar la lista de páginas modificadas, 4 purgar la lista
    // standby completa y 5 solo la de baja prioridad.
    private const int SystemMemoryListInformation = 0x50;
    private const int MemoryFlushModifiedList = 3;
    private const int MemoryPurgeStandbyList = 4;
    private const int MemoryPurgeLowPriorityStandbyList = 5;

    // Privilegio SeProfileSingleProcessPrivilege (necesario para purgar lista standby)
    private const int SeProfileSingleProcessPrivilege = 13;
    private bool _privilegeEnabled = false;

    // Accesos para vaciar el working set de otros procesos y recortar la caché de
    // archivos del sistema (lo que hacen los liberadores de memoria "de verdad").
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_SET_QUOTA = 0x0100;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    // Un working set más chico que esto no justifica la llamada (procesos livianos).
    private const long MinWorkingSetTrimBytes = 16L * 1024 * 1024;

    private PerformanceCounter? _fileCacheCounter;
    private bool _fileCacheCounterInitialized;

    // Constantes para NtSetTimerResolution
    private const int TIMER_RESOLUTION_MINIMUM = 5000; // 0.5ms en 100ns units
    private const int TIMER_RESOLUTION_DEFAULT = 156250; // 15.625ms

 // NOTA: NO se usa el flag 0x80000000 de
 // NtSetTimerResolution: hace SIEMPRE una petición normal y, para el alcance
 // global, escribe la clave de registro del kernel GlobalTimerResolutionRequests
 // (HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel), que se lee al
 // boot. El flag 0x80000000 está bloqueado/ignorado en Windows 11 24H2+ (probado).
 // La petición normal respeta esa clave: si está en 1, ya es global.

    public MemoryService(ILoggingService loggingService)
    {
        _loggingService = loggingService;
        EnablePrivilege();
        // La secuencia completa (igualar a los liberadores de memoria) necesita además
        // cuota para recortar la caché de archivos y depurar para tocar procesos ajenos.
        EnablePrivilegeByName("SeIncreaseQuotaPrivilege");
        EnablePrivilegeByName("SeDebugPrivilege");
    }

    /// <summary>
    /// Habilita un privilegio del token propio por nombre (mucho más legible y estable
    /// que el índice numérico de RtlAdjustPrivilege, que cambia entre versiones).
    /// </summary>
    private void EnablePrivilegeByName(string name)
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
            {
                _loggingService.LogWarning($"No se pudo abrir el token propio para {name} (código {Marshal.GetLastWin32Error()})");
                return;
            }
            if (!LookupPrivilegeValue(null, name, out var luid))
            {
                _loggingService.LogWarning($"No se pudo resolver el privilegio {name} (código {Marshal.GetLastWin32Error()})");
                return;
            }

            var state = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = SE_PRIVILEGE_ENABLED }
            };
            if (!AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero))
            {
                _loggingService.LogWarning($"No se pudo habilitar {name} (código {Marshal.GetLastWin32Error()})");
                return;
            }
            // AdjustTokenPrivileges puede devolver true con ERROR_NOT_ALL_ASSIGNED: el
            // token no tiene el privilegio (usuario sin admin). Se registra y se sigue.
            int last = Marshal.GetLastWin32Error();
            if (last == 1300)
                _loggingService.LogWarning($"El token no tiene el privilegio {name}; esa parte de la limpieza se omite");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error habilitando {name}: {ex.Message}");
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    private void EnablePrivilege()
    {
        try
        {
            int status = RtlAdjustPrivilege(SeProfileSingleProcessPrivilege, true, false, out bool enabled);
            if (status == 0)
            {
                _privilegeEnabled = true;
                _loggingService.LogInfo("Privilegio SeProfileSingleProcessPrivilege habilitado");
            }
            else
            {
                _loggingService.LogWarning($"No se pudo habilitar SeProfileSingleProcessPrivilege (código {status})");
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error habilitando privilegio", ex);
        }
    }

    public bool IsAutoCleanupActive => _autoCleanupActive;

    public event EventHandler<StandbyCleanupEventArgs>? StandbyCleanupCompleted;

    // ====== P/Invoke ======

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_TIMER_INFORMATION
    {
        public ulong TimerResolution;
        public ulong TimerCount;
        public ulong TimerDueTime;
        public ulong TimerPeriod;
        public ulong TimerRequestCount;
    }

    // SYSTEM_MEMORY_LIST_INFORMATION (clase 0x50): conteo de páginas por lista del
    // sistema. La lista en espera (standby) es la suma de sus 8 prioridades.
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_MEMORY_LIST_INFORMATION
    {
        public nuint ZeroPageCount;
        public nuint FreePageCount;
        public nuint ModifiedPageCount;
        public nuint ModifiedNoWritePageCount;
        public nuint BadPageCount;
        public nuint Priority0;
        public nuint Priority1;
        public nuint Priority2;
        public nuint Priority3;
        public nuint Priority4;
        public nuint Priority5;
        public nuint Priority6;
        public nuint Priority7;
        public nuint Repurposed0;
        public nuint Repurposed1;
        public nuint Repurposed2;
        public nuint Repurposed3;
        public nuint Repurposed4;
        public nuint Repurposed5;
        public nuint Repurposed6;
        public nuint Repurposed7;
        public nuint ModifiedPageCountPageFile;
    }

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int NtSetSystemInformation(int SystemInformationClass, ref uint SystemInformation, int SystemInformationLength);

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int RtlAdjustPrivilege(int Privilege, bool Enable, bool CurrentThread, out bool Enabled);

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int NtSetTimerResolution(int DesiredResolution, bool SetResolution, out int CurrentResolution);

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int NtQueryTimerResolution(out int MinimumResolution, out int MaximumResolution, out int CurrentResolution);

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int NtQuerySystemInformation(int SystemInformationClass, ref SYSTEM_TIMER_INFORMATION SystemInformation, int SystemInformationLength, out int ReturnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int SystemInformationClass, out SYSTEM_MEMORY_LIST_INFORMATION SystemInformation, int SystemInformationLength, out int ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryPerformanceFrequency(out long lpFrequency);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

    [DllImport("kernelbase.dll")]
    private static extern void QueryInterruptTime(out ulong lpInterruptTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerEx(IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr hTimer, ref long lpDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID_AND_ATTRIBUTES Privileges;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState,
        uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetSystemFileCacheSize(UIntPtr MinimumFileCacheSize, UIntPtr MaximumFileCacheSize, uint Flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    // ====== Implementación ======

    public MemoryStats GetMemoryStats()
    {
        // Toda la lectura y el guardado van bajo el mismo lock: dos lecturas
        // concurrentes (timer de la UI + limpieza) ya no pueden pisar el valor
        // nuevo con uno viejo.
        lock (_statsCacheLock)
        {
            // Durante la limpieza, el recorte de working sets y el volcado de
            // modificados inflan la lista en espera de forma transitoria antes
            // de la purga. Devolver la última lectura estable evita que la UI
            // muestre ese pico como si la caché hubiera subido.
            if (_cleanupRunning && _cachedMemoryStats != null)
                return _cachedMemoryStats;

            var now = DateTime.UtcNow;
            if (_cachedMemoryStats != null && now - _lastMemoryStatsRefresh < StatsCacheDuration)
                return _cachedMemoryStats;

            var stats = ReadMemoryStatsCore();
            if (stats.TotalPhysicalMB > 0)
            {
                _cachedMemoryStats = stats;
                _lastMemoryStatsRefresh = DateTime.UtcNow;
            }
            return stats;
        }
    }

    /// <summary>Lectura real de las estadísticas, sin caché ni supresión de limpieza.</summary>
    private MemoryStats ReadMemoryStatsCore()
    {
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref status))
            {
                _loggingService.LogError("GlobalMemoryStatusEx falló", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
                return new MemoryStats(0, 0, 0, 0, 0, 0, 0);
            }

            ulong totalMB = status.ullTotalPhys / (1024 * 1024);
            ulong availableMB = status.ullAvailPhys / (1024 * 1024);
            ulong usedMB = totalMB - availableMB;
            double usedPercent = totalMB > 0 ? (double)usedMB / totalMB * 100 : 0;

            double standbyMB = GetStandbyListSizeMB();
            double cachedMB = standbyMB; // La lista standby es la mayor parte de la caché
            // Libre REAL (sin caché): la disponible (ullAvailPhys) incluye la lista standby,
            // y para la condición de limpieza interesa el libre real, no el disponible.
            double freeMB = Math.Max(0, (double)availableMB - standbyMB);

            return new MemoryStats(totalMB, availableMB, usedMB, usedPercent, standbyMB, cachedMB, freeMB);
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo estadísticas de memoria", ex);
            return new MemoryStats(0, 0, 0, 0, 0, 0, 0);
        }
    }

    /// <summary>
    /// Arranca el seguimiento de una limpieza: toma la lectura real de "antes" y la
    /// deja como valor visible mientras dura la limpieza.
    /// </summary>
    private MemoryStats BeginCleanupStats()
    {
        lock (_statsCacheLock)
        {
            _cleanupRunning = true;
            _cachedMemoryStats = null;
            _lastMemoryStatsRefresh = DateTime.MinValue;
            var stats = ReadMemoryStatsCore();
            if (stats.TotalPhysicalMB > 0)
            {
                _cachedMemoryStats = stats;
                _lastMemoryStatsRefresh = DateTime.UtcNow;
            }
            return stats;
        }
    }

    /// <summary>
    /// Cierra el seguimiento de una limpieza: toma la lectura real de "después", la
    /// guarda como valor vigente y vuelve a habilitar las lecturas normales.
    /// </summary>
    private MemoryStats EndCleanupStats()
    {
        lock (_statsCacheLock)
        {
            var stats = ReadMemoryStatsCore();
            if (stats.TotalPhysicalMB > 0)
            {
                _cachedMemoryStats = stats;
                _lastMemoryStatsRefresh = DateTime.UtcNow;
            }
            else
            {
                _cachedMemoryStats = null;
                _lastMemoryStatsRefresh = DateTime.MinValue;
            }
            _cleanupRunning = false;
            return stats;
        }
    }

    /// <summary>Si la limpieza falla, descarta la foto fijada y vuelve a lecturas reales.</summary>
    private void AbortCleanupStats()
    {
        lock (_statsCacheLock)
        {
            _cleanupRunning = false;
            _cachedMemoryStats = null;
            _lastMemoryStatsRefresh = DateTime.MinValue;
        }
    }

    public double GetStandbyListSizeMB()
    {
        // Lectura nativa de la lista en espera completa: suma de las 8 prioridades.
        // Antes se leía solo el contador "Standby Cache Normal Priority Bytes", que
        // deja afuera las listas reserva y core (casi la mitad del total real) y por
        // eso el valor no coincidía ni bajaba como corresponde tras limpiar.
        try
        {
            int size = Marshal.SizeOf<SYSTEM_MEMORY_LIST_INFORMATION>();
            int status = NtQuerySystemInformation(SystemMemoryListInformation, out var info, size, out _);
            if (status >= 0)
            {
                ulong pages = (ulong)info.Priority0 + (ulong)info.Priority1 + (ulong)info.Priority2 + (ulong)info.Priority3
                    + (ulong)info.Priority4 + (ulong)info.Priority5 + (ulong)info.Priority6 + (ulong)info.Priority7;
                return pages * (ulong)Environment.SystemPageSize / (1024.0 * 1024.0);
            }
            _loggingService.LogWarning($"No se pudo consultar la lista en espera (código 0x{status:X8}); se usa el respaldo por contadores");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error consultando la lista en espera: {ex.Message}; se usa el respaldo por contadores");
        }

        return GetStandbyListSizeMBFallback();
    }

    /// <summary>
    /// Respaldo para cuando la consulta nativa falla: la lista en espera completa es
    /// la suma de las listas core, normal y reserva.
    /// </summary>
    private double GetStandbyListSizeMBFallback()
    {
        lock (_standbyFallbackLock)
        {
            double core = ReadStandbyCounterMB(ref _standbyCoreCounter, "Standby Cache Core Bytes");
            double normal = ReadStandbyCounterMB(ref _standbyNormalCounter, "Standby Cache Normal Priority Bytes");
            double reserve = ReadStandbyCounterMB(ref _standbyReserveCounter, "Standby Cache Reserve Bytes");
            if (core >= 0 || normal >= 0 || reserve >= 0)
                return Math.Max(0, core) + Math.Max(0, normal) + Math.Max(0, reserve);
        }

        // Último recurso: estimar usando la memoria disponible.
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
                return status.ullAvailPhys / (1024.0 * 1024.0) * 0.3;
        }
        catch { }
        return 0;
    }

    /// <summary>Lee un contador de rendimiento de la lista en espera; -1 si no está disponible.</summary>
    private double ReadStandbyCounterMB(ref PerformanceCounter? counter, string name)
    {
        try
        {
            counter ??= new PerformanceCounter("Memory", name);
            return counter.NextValue() / (1024.0 * 1024.0);
        }
        catch (Exception ex)
        {
            _loggingService.LogDebug($"Contador '{name}' no disponible: {ex.Message}");
            return -1;
        }
    }

    public PageFileStats GetPageFileStats()
    {
        lock (_statsCacheLock)
        {
            var now = DateTime.UtcNow;
            if (_cachedPageFileStats != null && now - _lastPageFileStatsRefresh < StatsCacheDuration)
            {
                return _cachedPageFileStats;
            }
        }

        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref status))
            {
                return new PageFileStats(0, 0, 0, 0);
            }

            ulong totalPageFileMB = status.ullTotalPageFile / (1024 * 1024);
            ulong availPageFileMB = status.ullAvailPageFile / (1024 * 1024);
            ulong usedPageFileMB = totalPageFileMB > availPageFileMB ? totalPageFileMB - availPageFileMB : 0;
            double usedPercent = totalPageFileMB > 0 ? (double)usedPageFileMB / totalPageFileMB * 100 : 0;

            var stats = new PageFileStats(totalPageFileMB, usedPageFileMB, availPageFileMB, usedPercent);
            lock (_statsCacheLock)
            {
                _cachedPageFileStats = stats;
                _lastPageFileStatsRefresh = DateTime.UtcNow;
            }
            return stats;
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo estadísticas de paginación", ex);
            return new PageFileStats(0, 0, 0, 0);
        }
    }

    /// <summary>
    /// Liberación de memoria completa, con la misma secuencia que usan los liberadores
    /// del sistema (y más):
    /// 1. Vacía el working set de los procesos abiertos (navegadores incluidos): la RAM
    ///    "en uso" de cada app pasa a la lista standby o al archivo de paginación.
    /// 2. Recorta la caché de archivos del sistema (SetSystemFileCacheSize) y restaura
    ///    su límite por defecto enseguida.
    /// 3. Vuelca la lista de páginas modificadas a disco (MemoryFlushModifiedList), que
    ///    es el paso que le faltaba a la purga para poder reusar esos marcos.
    /// 4. Purga la lista standby completa (y de baja prioridad como respaldo).
    ///
    /// Es un proceso agresivo a propósito: durante unos segundos las apps vuelven a
    /// leer del disco y la caché está vacía, así que el equipo puede sentirse lento un
    /// instante. Lo reportado es la RAM realmente liberada (libre antes vs. después).
    /// </summary>
    public async Task<CommandResult> CleanStandbyListAsync(IProgress<double>? progress = null)
    {
        return await Task.Run(() =>
        {
            // Una sola limpieza a la vez: si la automática y la manual coinciden,
            // la segunda espera y no se pisan las mediciones.
            lock (_cleanupSync)
            {
                var tracking = false;
                try
                {
                    progress?.Report(0);
                    var before = BeginCleanupStats();
                    tracking = true;
                    double standbyBeforeMB = before.StandbyMB;
                    double freeBeforeMB = before.FreeMB;

                    double workingSetsMB = TrimProcessWorkingSets(out int trimmedProcesses);
                    progress?.Report(0.20);
                    double fileCacheMB = TrimSystemFileCache();
                    progress?.Report(0.40);
                    FlushModifiedList();
                    progress?.Report(0.55);

                    int status = PurgeStandbyList();
                    if (status != 0)
                    {
                        _loggingService.LogError($"NtSetSystemInformation falló con código {status}");
                        return new CommandResult(false, $"No se pudo limpiar la lista standby (código {status}). Asegúrese de ejecutar como administrador.",
                            "No se pudo limpiar la lista standby (código {0}). Asegúrese de ejecutar como administrador.", new object?[] { status });
                    }

                    progress?.Report(0.80);

                    // Esperar a que el sistema actualice las estadísticas tras la purga.
                    Thread.Sleep(600);
                    var after = EndCleanupStats();
                    tracking = false;

                    double freedMB = Math.Max(0, after.FreeMB - freeBeforeMB);
                    double standbyMB = Math.Max(0, standbyBeforeMB - after.StandbyMB);
                    progress?.Report(1.0);

                    _loggingService.LogInfo(
                        $"Memoria liberada: {freedMB:F1} MB | standby {standbyMB:F1} MB | working sets {workingSetsMB:F1} MB en {trimmedProcesses} procesos | caché de archivos {fileCacheMB:F1} MB");
                    StandbyCleanupCompleted?.Invoke(this, new StandbyCleanupEventArgs(freedMB, false));

                    return new CommandResult(true,
                        $"Memoria liberada: {freedMB:F1} MB en total (caché {standbyMB:F1} MB, {trimmedProcesses} apps optimizadas).",
                        "Memoria liberada: {0} MB en total (caché {1} MB, {2} apps optimizadas).",
                        new object?[] { $"{freedMB:F1}", $"{standbyMB:F1}", trimmedProcesses });
                }
                catch (Exception ex)
                {
                    _loggingService.LogError("Error limpiando lista standby", ex);
                    return new CommandResult(false, ex.Message);
                }
                finally
                {
                    if (tracking) AbortCleanupStats();
                }
            }
        });
    }

    /// <summary>Purga la lista standby completa; si el permiso es parcial, la de baja prioridad.</summary>
    private static int PurgeStandbyList()
    {
        uint command = MemoryPurgeStandbyList;
        int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(uint));
        if (status != 0)
        {
            command = MemoryPurgeLowPriorityStandbyList;
            status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(uint));
        }
        return status;
    }

    /// <summary>
    /// Fuerza el volcado de la lista de páginas modificadas (sucias) a disco. Sin este
    /// paso la purga de standby no puede reusar esas páginas y libera bastante menos.
    /// </summary>
    private void FlushModifiedList()
    {
        try
        {
            uint command = MemoryFlushModifiedList;
            int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(uint));
            if (status != 0)
                _loggingService.LogWarning($"No se pudo volcar la lista de páginas modificadas (código {status})");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error volcando la lista de páginas modificadas: {ex.Message}");
        }
    }

    /// <summary>
    /// Vacía el working set de todos los procesos accesibles (el equivalente a "Empty
    /// Working Sets" de RAMMap, pero por proceso para poder medir cuánto se liberó y
    /// reportar cuántas apps se optimizaron). Devuelve la RAM que salió de los working
    /// sets, en MB.
    /// </summary>
    private static double TrimProcessWorkingSets(out int trimmed)
    {
        double freedMB = 0;
        trimmed = 0;
        int ownPid = Environment.ProcessId;
        var minusOne = new IntPtr(-1);

        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return 0; }

        foreach (var process in processes)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                // Id 0 (Idle) y 4 (System) no son procesos normales.
                if (process.Id <= 4 || process.Id == ownPid) continue;

                long beforeBytes;
                try { beforeBytes = process.WorkingSet64; }
                catch { continue; }
                if (beforeBytes < MinWorkingSetTrimBytes) continue;

                handle = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_SET_QUOTA, false, process.Id);
                if (handle == IntPtr.Zero) continue;
                if (!SetProcessWorkingSetSize(handle, minusOne, minusOne)) continue;

                trimmed++;
                long afterBytes = 0;
                try { process.Refresh(); afterBytes = process.WorkingSet64; } catch { }
                if (afterBytes > 0 && beforeBytes > afterBytes)
                    freedMB += (beforeBytes - afterBytes) / (1024.0 * 1024.0);
            }
            catch { /* proceso protegido o terminado a mitad: se omite */ }
            finally
            {
                if (handle != IntPtr.Zero) CloseHandle(handle);
                try { process.Dispose(); } catch { }
            }
        }
        return freedMB;
    }

    /// <summary>
    /// Recorta la caché de archivos del sistema a cero y restaura el límite por defecto
    /// (SIZE_T -1). Las páginas liberadas quedan en standby, que se purga a continuación.
    /// Devuelve lo recortado según el contador del sistema, en MB.
    /// </summary>
    private double TrimSystemFileCache()
    {
        try
        {
            double beforeMB = GetFileCacheSizeMB();
            if (!SetSystemFileCacheSize(UIntPtr.Zero, UIntPtr.Zero, 0))
            {
                _loggingService.LogWarning($"No se pudo recortar la caché de archivos del sistema (código {Marshal.GetLastWin32Error()})");
                return 0;
            }

            var unlimited = new UIntPtr(UIntPtr.Size == 8 ? ulong.MaxValue : uint.MaxValue);
            if (!SetSystemFileCacheSize(unlimited, unlimited, 0))
                _loggingService.LogWarning($"No se pudo restaurar el límite de la caché de archivos (código {Marshal.GetLastWin32Error()})");

            Thread.Sleep(100);
            return Math.Max(0, beforeMB - GetFileCacheSizeMB());
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error recortando la caché de archivos: {ex.Message}");
            return 0;
        }
    }

    /// <summary>Caché de archivos residente en RAM (contador "Memory\\Cache Bytes").</summary>
    private double GetFileCacheSizeMB()
    {
        try
        {
            _fileCacheCounter ??= new PerformanceCounter("Memory", "Cache Bytes");
            double bytes = _fileCacheCounter.NextValue();
            if (!_fileCacheCounterInitialized)
            {
                Thread.Sleep(60);
                bytes = _fileCacheCounter.NextValue();
                _fileCacheCounterInitialized = true;
            }
            return bytes / (1024.0 * 1024.0);
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudo leer la caché de archivos: {ex.Message}");
            return 0;
        }
    }

    private void InvalidateStatsCache()
    {
        lock (_statsCacheLock)
        {
            _cachedMemoryStats = null;
            _cachedPageFileStats = null;
            _lastMemoryStatsRefresh = DateTime.MinValue;
            _lastPageFileStatsRefresh = DateTime.MinValue;
        }
    }

 /// <summary>
 /// Resolución actual del temporizador, tal como la reporta Windows
 /// (NtQueryTimerResolution): 0,500 ms con "Iniciar" activo, 15,625 ms al Detener.
 ///
 /// NOTA: no se usa la medición del tick de interrupción como fuente primaria.
 /// En Windows 11 24H2+ el timer de alta resolución que necesita el sondeo SUBE
 /// la resolución del sistema durante el muestreo, que se autoperturba y siempre
 /// termina midiendo ~0,5 ms sin importar la resolución real (probado
 /// empíricamente: la medición daba 0,518 ms con el sistema en 15,625). La
 /// medición queda solo como último recurso si la consulta falla.
 /// </summary>
    public int GetCurrentTimerResolution()
    {
 // NtQueryTimerResolution refleja nuestra petición si está activa y el
 // valor por-proceso del sistema si no: siempre coherente con lo que
 // Iniciar/Detener deberían mostrar.
        try
        {
            if (NtQueryTimerResolution(out _, out _, out int current) == 0 && current > 0)
                return current;
        }
        catch { /* caer a medición */ }
        return MeasureEffectiveTimerResolution();
    }

 /// <summary>
 /// Resoluciones que Windows realmente usa (serie de mitades del tick de 15,625 ms
 /// más los valores "redondos" que piden las apps). Sirven para ajustar la medición:
 /// el tick real del sistema siempre es uno de estos valores, así que si la medición
 /// cae a menos del 1,2% de uno de ellos (la separación mínima entre candidatos es
 /// ~2,4%), ese ES el valor.
 /// </summary>
    private static readonly double[] KnownTickMs =
    {
        0.48828125, 0.5, 0.9765625, 1.0, 1.953125, 2.0,
        3.90625, 4.0, 7.8125, 8.0, 10.0, 15.625
    };

    private const double SnapTolerance = 0.012; // 1,2%

    private static double SnapToKnownTick(double tickMs)
    {
        foreach (var known in KnownTickMs)
        {
            if (Math.Abs(tickMs - known) / known <= SnapTolerance)
                return known;
        }
        return tickMs;
    }

 /// <summary>
 /// Mide el tick observando cuántas veces SALTA el reloj de interrupción
 /// (QueryInterruptTime) en una ventana cronometrada con QPC. Sondea cada 0,4 ms
 /// con un timer de alta resolución para no perder saltos ni siquiera a 0,5 ms.
 /// Estimador: MEDIANA de los intervalos QPC entre saltos consecutivos. El promedio
 /// simple se inflaba cuando un sondeo atrasado por jitter cruzaba 2 fronteras de
 /// tick (contadas como 1 salto → un intervalo del doble que arrastraba el promedio
 /// por encima del real, p. ej. "0,505 ms" a un tick de 0,5 ms); la mediana los
 /// ignora. El resultado se ajusta a la serie de valores reales de Windows.
 /// Devuelve unidades de 100 ns.
 /// </summary>
    private int MeasureEffectiveTimerResolution()
    {
        lock (_measureLock)
        {
            try
            {
                IntPtr hTimer = GetHighResTimer();
                bool useHighRes = hTimer != IntPtr.Zero;

                QueryInterruptTime(out ulong last);
                int changes = 0;
                var changeQpcs = new List<long>(64);
                var sw = System.Diagnostics.Stopwatch.StartNew();

                while (sw.ElapsedMilliseconds < InterruptSampleTimeoutMs)
                {
                    if (useHighRes)
                    {
                        long due = HighResPollDueHns;
                        if (!SetWaitableTimer(hTimer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                        {
                            useHighRes = false; // timer roto: caer al sondeo grueso
                            continue;
                        }
                        WaitForSingleObject(hTimer, 60);
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }

                    QueryInterruptTime(out ulong now);
                    if (now != last)
                    {
                        changes++;
                        QueryPerformanceCounter(out long qNow);
                        changeQpcs.Add(qNow);
                        last = now;
                    }
                    if (changes >= MinTickChanges && sw.ElapsedMilliseconds >= MinSampleMs)
                        break;
                }

 // El handle del timer se conserva para las siguientes mediciones
 // (MemoryService es singleton); no se cierra por medición.

                if (changes >= MinTickChanges)
                {
 // Intervalos entre saltos consecutivos (en ms)
                    var intervals = new List<double>(changeQpcs.Count - 1);
                    for (int i = 1; i < changeQpcs.Count; i++)
                        intervals.Add((changeQpcs[i] - changeQpcs[i - 1]) * 1000.0 / QpcFrequency);

                    intervals.Sort();
                    double tickMs = intervals.Count % 2 == 1
                        ? intervals[intervals.Count / 2]
                        : (intervals[intervals.Count / 2 - 1] + intervals[intervals.Count / 2]) / 2.0;

 // Valor absurdo (>20 ms por tick) = muestreo corrupto: conservar el anterior.
                    if (tickMs > 0 && tickMs <= 20.0)
                        _measuredTimerResolutionMs = SnapToKnownTick(tickMs);
                }
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"No se pudo medir la resolución del tick: {ex.Message}");
            }

            return (int)Math.Round(_measuredTimerResolutionMs * 10000);
        }
    }

    public int GetMinimumTimerResolution()
    {
        try
        {
            if (NtQueryTimerResolution(out int min, out _, out _) == 0)
            {
                _minTimerResolution = min;
                return min;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error consultando resolución mínima del temporizador", ex);
        }
        return _minTimerResolution;
    }

    public int GetMaximumTimerResolution()
    {
        try
        {
            if (NtQueryTimerResolution(out _, out int max, out _) == 0)
            {
                _maxTimerResolution = max;
                return max;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error consultando resolución máxima del temporizador", ex);
        }
        return _maxTimerResolution;
    }

    public PerformanceTimerInfo GetPerformanceTimerInfo()
    {
        try
        {
            if (QueryPerformanceFrequency(out long frequency))
            {
                double mhz = frequency / 1000000.0;
                return new PerformanceTimerInfo("TSC (Time Stamp Counter)", mhz);
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error consultando temporizador de rendimiento", ex);
        }
        return new PerformanceTimerInfo("TSC (Time Stamp Counter)", 0);
    }

    public int GetGlobalTimerResolutionRequests()
    {
        try
        {
            var info = new SYSTEM_TIMER_INFORMATION();
            int status = NtQuerySystemInformation(3, ref info, Marshal.SizeOf<SYSTEM_TIMER_INFORMATION>(), out _);
            if (status == 0)
            {
                return (int)info.TimerRequestCount;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error consultando solicitudes de resolución de temporizador", ex);
        }
        return 0;
    }

 // ===== Clave de registro GlobalTimerResolutionRequests =====
 // NO se usa el flag 0x80000000 de NtSetTimerResolution: se escribe esta clave del kernel
 // (HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel). El kernel la lee al
 // boot y, si está en 1, trata las peticiones normales (timeBeginPeriod/NtSetTimerResolution)
 // como globales — el comportamiento "viejo" de Win10. Sin la clave, en Win11 las peticiones
 // quedan por proceso y la resolución del sistema no baja. Requiere reinicio para aplicarse.

    private const string KernelSessionManagerKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
    private const string GlobalTimerResolutionRequestsValue = "GlobalTimerResolutionRequests";

 /// <summary>
 /// Devuelve true si la clave GlobalTimerResolutionRequests está activada (1) en el registro.
 /// NOTA: aunque la clave esté en 1, el kernel solo la aplica desde el próximo boot.
 /// </summary>
    public bool IsGlobalTimerResolutionRequestEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(KernelSessionManagerKey);
            var value = key?.GetValue(GlobalTimerResolutionRequestsValue);
            return value != null && Convert.ToInt32(value) == 1;
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error leyendo GlobalTimerResolutionRequests", ex);
            return false;
        }
    }

 /// <summary>
 /// Escribe (1) o borra la clave GlobalTimerResolutionRequests, equivalente.
 /// Requiere permisos de administrador. El efecto completo aplica tras reiniciar.
 /// </summary>
    public async Task<CommandResult> SetGlobalTimerResolutionRequestEnabledAsync(bool enabled)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(KernelSessionManagerKey, writable: true);
                if (key == null)
                {
                    return new CommandResult(false, "No se pudo abrir la clave del kernel del registro. Ejecute como administrador.",
                        "No se pudo abrir la clave del kernel del registro. Ejecute como administrador.");
                }

                if (enabled)
                {
                    key.SetValue(GlobalTimerResolutionRequestsValue, 1, Microsoft.Win32.RegistryValueKind.DWord);
                }
                else
                {
                    if (key.GetValue(GlobalTimerResolutionRequestsValue) != null)
                        key.DeleteValue(GlobalTimerResolutionRequestsValue);
                }

                string msg = enabled
                    ? "GlobalTimerResolutionRequests activada. El kernel la aplicará al reiniciar el equipo."
                    : "GlobalTimerResolutionRequests desactivada. El kernel la aplicará al reiniciar el equipo.";
                _loggingService.LogInfo(msg);
                return new CommandResult(true, msg, msg);
            }
            catch (Exception ex)
            {
                _loggingService.LogError("Error escribiendo GlobalTimerResolutionRequests", ex);
                return new CommandResult(false, $"No se pudo modificar GlobalTimerResolutionRequests: {ex.Message}",
                    "No se pudo modificar GlobalTimerResolutionRequests: {0}", new object?[] { ex.Message });
            }
        });
    }

    public async Task<CommandResult> SetTimerResolutionAsync(int resolution100ns)
    {
        return await Task.Run(() =>
        {
            try
            {
                // Validar rango
                if (resolution100ns < TIMER_RESOLUTION_MINIMUM)
                {
                    resolution100ns = TIMER_RESOLUTION_MINIMUM;
                }

                int status = NtSetTimerResolution(resolution100ns, true, out int current);
                if (status != 0)
                {
                    _loggingService.LogError($"NtSetTimerResolution falló con código {status}");
                    return new CommandResult(false, $"No se pudo establecer la resolución del temporizador (código {status}).",
                        "No se pudo establecer la resolución del temporizador (código {0}).", new object?[] { status });
                }

                _currentTimerResolution = current;
                _requestedTimerResolution = resolution100ns; // para liberarla exacta al Detener
                _ownTimerRequestActive = true;
                double effectiveMs = current / 10000.0;
                double requestedMs = resolution100ns / 10000.0;
                // Windows aplica siempre la solicitud MÁS FINA de todos los procesos: si otra
                // aplicación pide una resolución más fina que la nuestra, la efectiva queda
                // en esa y la nuestra queda registrada hasta que esa solicitud termine.
                string message;
                string template;
                object?[] args;
                if (Math.Abs(current - resolution100ns) > 1)
                {
                    message = $"Solicitud registrada: {requestedMs:F3} ms. La resolución efectiva quedó en {effectiveMs:F3} ms porque otra aplicación pide una más fina; se aplicará cuando esa solicitud termine.";
                    template = "Solicitud registrada: {0} ms. La resolución efectiva quedó en {1} ms porque otra aplicación pide una más fina; se aplicará cuando esa solicitud termine.";
                    args = new object?[] { $"{requestedMs:F3}", $"{effectiveMs:F3}" };
                }
                else
                {
                    message = $"Resolución del temporizador establecida a {effectiveMs:F3} ms.";
                    template = "Resolución del temporizador establecida a {0} ms.";
                    args = new object?[] { $"{effectiveMs:F3}" };
                }
                _loggingService.LogInfo(message);
                return new CommandResult(true, message, template, args);
            }
            catch (Exception ex)
            {
                _loggingService.LogError("Error estableciendo resolución del temporizador", ex);
                return new CommandResult(false, ex.Message);
            }
        });
    }

    public async Task<CommandResult> ResetTimerResolutionAsync()
    {
        return await Task.Run(() =>
        {
            try
            {
 // La liberación debe usar el MISMO valor que se solicitó: el kernel
 // da de baja la petición que coincida con el desired. Liberar con un
 // valor distinto (ej. el default 156250) no suelta la petición fina
 // (ej. 0,5 ms) y la resolución quedaba clavada en ella tras Detener.
                int desired = _requestedTimerResolution != 0 ? _requestedTimerResolution : TIMER_RESOLUTION_MINIMUM;
                int status = NtSetTimerResolution(desired, false, out int current);
                if (status != 0)
                {
                    _loggingService.LogError($"NtSetTimerResolution (reset) falló con código {status}");
                    return new CommandResult(false, $"No se pudo restablecer la resolución del temporizador (código {status}).",
                        "No se pudo restablecer la resolución del temporizador (código {0}).", new object?[] { status });
                }

                _currentTimerResolution = current;
                _ownTimerRequestActive = false; // petición liberada
                _requestedTimerResolution = 0;

 // Mostrar lo que Windows reporta ahora (15,625 ms si nada más fuerza
 // el temporizador; la otra app puede seguir pidiendo lo suyo).
                int after = current;
                try
                {
                    if (NtQueryTimerResolution(out _, out _, out int nowCurrent) == 0 && nowCurrent > 0)
                        after = nowCurrent;
                }
                catch { }
                double ms = after / 10000.0;
                _loggingService.LogInfo($"Resolución del temporizador restablecida a {ms:F3} ms");
                return new CommandResult(true, $"Resolución del temporizador restablecida a {ms:F3} ms.",
                    "Resolución del temporizador restablecida a {0} ms.", new object?[] { $"{ms:F3}" });
            }
            catch (Exception ex)
            {
                _loggingService.LogError("Error restableciendo resolución del temporizador", ex);
                return new CommandResult(false, ex.Message);
            }
        });
    }

    public void StartAutoCleanup(double minStandbyMB, double maxFreeMB, int pollIntervalMs)
    {
        if (minStandbyMB < 0) minStandbyMB = 0;
        if (maxFreeMB < 0) maxFreeMB = 0;
        if (pollIntervalMs < 100) pollIntervalMs = 100;
        if (pollIntervalMs > 60000) pollIntervalMs = 60000;

        _minStandbyMB = minStandbyMB;
        _maxFreeMB = maxFreeMB;
        _pollIntervalMs = pollIntervalMs;

        _autoCleanupTimer?.Dispose();
        _autoCleanupTimer = new Timer(AutoCleanupCallback, null, TimeSpan.FromMilliseconds(pollIntervalMs), TimeSpan.FromMilliseconds(pollIntervalMs));
        _autoCleanupActive = true;

        _loggingService.LogInfo($"Limpieza automática iniciada: standby >= {minStandbyMB:F0} MB y libre <= {maxFreeMB:F0} MB, sondeo cada {pollIntervalMs} ms");
    }

    public void StopAutoCleanup()
    {
        _autoCleanupTimer?.Dispose();
        _autoCleanupTimer = null;
        _autoCleanupActive = false;

        _loggingService.LogInfo("Limpieza automática detenida");
    }

    private void AutoCleanupCallback(object? state)
    {
        // Si la corrida anterior sigue activa (purga con Sleep de 500 ms vs. sondeo de
        // hasta 100 ms), descartar este tick: no se limpia dos veces en paralelo.
        if (Interlocked.CompareExchange(ref _autoCleanupRunning, 1, 0) != 0) return;
        try
        {
            lock (_cleanupSync)
            {
                double standbyMB = GetStandbyListSizeMB();
                var stats = GetMemoryStats();

                // Condiciones: standby >= mínimo Y memoria libre <= máximo
                if (standbyMB >= _minStandbyMB && stats.FreeMB <= _maxFreeMB)
                {
                    double beforeMB = standbyMB;

                    // La limpieza automática se mantiene liviana: solo purga standby. Vaciar
                    // working sets o la caché de archivos en cada tick castigaría el equipo
                    // de forma permanente; eso queda para "Liberar memoria ahora".
                    int status = PurgeStandbyList();

                    if (status == 0)
                    {
                        Thread.Sleep(500);
                        // Que la UI y la bandeja vean el valor nuevo ya mismo, sin esperar
                        // a que venza la caché de estadísticas.
                        InvalidateStatsCache();
                        double afterMB = GetStandbyListSizeMB();
                        double freedMB = Math.Max(0, beforeMB - afterMB);

                        _loggingService.LogInfo($"Limpieza automática: {freedMB:F1} MB liberados (standby={beforeMB:F0} MB, libre={stats.FreeMB:F0} MB)");
                        StandbyCleanupCompleted?.Invoke(this, new StandbyCleanupEventArgs(freedMB, true));
                    }
                    else
                    {
                        _loggingService.LogWarning($"Limpieza automática falló con código {status}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error en limpieza automática", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _autoCleanupRunning, 0);
        }
    }
}
