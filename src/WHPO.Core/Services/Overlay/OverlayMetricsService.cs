using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services.Overlay;

/// <summary>
/// Muestrea en vivo las métricas que muestra el overlay de juegos: uso/temp/MHz/watts
/// de CPU y GPU, RAM, y FPS del juego en primer plano (via ETW). Todo el trabajo
/// corre en un timer de fondo; el snapshot se publica de forma thread-safe.
///
/// Fuentes (todas nativas, autosuficientes, sin dependencias externas):
/// - CPU/GPU %: Performance Counter (la misma fuente que el Administrador de tareas).
/// - Temp/MHz/watts: LibreHardwareMonitor vía ISystemInfoService (con caché).
/// - RAM: IMemoryService (GlobalMemoryStatusEx nativo).
/// - FPS: IFpsMonitor (ETW DXGI; correlación DxgKrnl tipo PresentMon pendiente)
/// sobre el proceso de la ventana en primer plano.
/// </summary>
public sealed class OverlayMetricsService : IOverlayMetricsService, IDisposable
{
    private readonly ILoggingService _logging;
    private readonly ISystemInfoService _systemInfo;
    private readonly IMemoryService _memory;
    private readonly IFpsMonitor _fpsMonitor;
    private readonly IInstalledGamesService _installedGames;
    private readonly ISettingsService _settings;
    private readonly object _lock = new();

    private Timer? _timer;
    private volatile bool _running;
    private OverlayMetrics? _latest;

    private PerformanceCounter? _cpuCounter;
    private readonly List<PerformanceCounter> _gpuCounters = new();

    // Nombres de hardware y configuración de RAM: estáticos, se resuelven una vez
    // (con caché) la primera vez que se muestrea. Si algo falla al arrancar (WMI
    // ocupado) se reintenta cada 10 s en lugar de quedar vacío para siempre.
    private bool _hardwareResolved;
    private long _lastHardwareAttempt;
    private string _cpuName = "";
    private string _gpuName = "";
    private string _ramConfig = "";
    private double _ramMhz;

    // FPS máximo de la sesión del juego actual (se reinicia al cambiar de juego).
    // El mínimo NO se acumula en sesión: se recalcula en CADA muestreo como el
    // peor promedio de una ventana de ~3 s del buffer reciente (ver Sample), así
    // el ↓ de la barra cambia con las condiciones y no queda pegado en el peor
    // valor de toda la sesión.
    private int _fpsSessionPid;
    private double _fpsSessionMax;
    private const double FpsMinWindowMs = 3000.0;

    // VRAM: total dedicado (DXGI, resuelta una vez en EnsureHardware) y usada
    // (contadores "GPU Adapter Memory" → "Dedicated Usage", en MB).
    private readonly List<PerformanceCounter> _gpuMemCounters = new();
    private double _gpuVramTotalMb;

    // Anti-parpadeo de FPS: se recuerda el último juego con FPS (pid + nombre).
    // El proceso se mantiene mientras siga presentando frames; el contador solo cae
    // a "--" cuando ningún proceso presenta.
    //
    // Selección del juego (en orden):
    // 1) El PRIMER PLANO presenta a ritmo de juego (>= 30 fps) → es el juego activo.
    // 2) Si no, el último juego conocido SI SIGUE presentando → se mantiene (evita
    // que un emulador/browser a 8 fps o el escritorio pisen al juego real).
    // 3) Si no, el proceso con MAYOR tasa de presentación (juego en background).
    private const double GameLikeFpsThreshold = 30;
    private int _lastGamePid;
    private string _lastGameName = "";
    private readonly int _selfPid = Environment.ProcessId;
    private string _targetMode = "automatic";
    private string _targetExe = "";
    private string _launchedTargetExe = "";
    private string _launchedTargetInstallPath = "";
    private DateTime _launchedTargetRegisteredUtc;

    // Diagnóstico: valor de FPS del último snapshot para loguear las transiciones
    // 0 ↔ valor (si el contador vuelve a parpadear, el log muestra la causa exacta).
    private double _lastShownFps;

    // Nombres reales de juegos instalados (biblioteca, SIN hardcodear): se cargan una
    // vez en background desde IInstalledGamesService y se mapean por ejecutable.
    private Dictionary<string, string>? _gameNameByExe;
    private bool _libraryLoadStarted;

    // API gráfica del juego actual (DX11/DX12/Unity/Vulkan/DX9), detectada por los
    // módulos cargados en el proceso; cacheada por pid (enumerar módulos es costoso).
    private int _gfxApiPid;
    private string _gfxApi = "";

    private static readonly string[] ExeSuffixes =
    {
        "-win64-shipping", "-win64", "-shipping", "-client", "-launcher",
        "_client", "_shipping", "_win64", "_64"
    };

    public OverlayMetricsService(
        ILoggingService logging,
        ISystemInfoService systemInfo,
        IMemoryService memory,
        IFpsMonitor fpsMonitor,
        IInstalledGamesService installedGames,
        ISettingsService settings)
    {
        _logging = logging;
        _systemInfo = systemInfo;
        _memory = memory;
        _fpsMonitor = fpsMonitor;
        _installedGames = installedGames;
        _settings = settings;
    }

    public string TargetMode => _targetMode;
    public string TargetExecutable => _targetExe;
    public string LaunchedTargetExecutable => _launchedTargetExe;
    public void RegisterLaunchedGame(string executable, string? installPath = null)
    {
        _launchedTargetExe = Path.GetFileName(executable ?? "");
        _launchedTargetInstallPath = installPath ?? "";
        _launchedTargetRegisteredUtc = DateTime.UtcNow;
        _lastGamePid = 0;
        _lastGameName = "";
        _logging.LogInfo($"OverlayMetrics: juego lanzado desde WinForge registrado temporalmente: {_launchedTargetExe}");
    }

    public bool IsRunning => _running;

    public OverlayMetrics? Latest => _latest;

    /// <summary>Serie de frametimes en vivo del juego activo (ver la interfaz).</summary>
    public FrametimeSample[] GetLiveFrametimes(int maxSamples)
    {
        if (maxSamples <= 0) return Array.Empty<FrametimeSample>();
        int pid = _lastGamePid;
        if (pid <= 0) return Array.Empty<FrametimeSample>();

        return _fpsMonitor.GetFrametimeSeries(pid, maxSamples);
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_running) return;
            EnsureCounters();
            // Monitor ETW: la única fuente de FPS de la app (autosuficiente).
            _fpsMonitor.Start();
            _running = true;
            _timer = new Timer(_ => Sample(), null, 0, 500);
            _logging.LogInfo("OverlayMetricsService: muestreo iniciado (500 ms)");
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!_running) return;
            _running = false;
            _timer?.Dispose();
            _timer = null;
            _fpsMonitor.Stop();
            _latest = null;
            _logging.LogInfo("OverlayMetricsService: muestreo detenido");
        }
    }

    private void EnsureCounters()
    {
        try
        {
            _cpuCounter ??= new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
            _cpuCounter.NextValue();
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"OverlayMetrics: contador CPU no disponible: {ex.Message}");
            _cpuCounter = null;
        }

        // El uso total de GPU es la suma de las instancias 3D ("GPU Engine", la misma
        // fuente que el Administrador de tareas). La instancia "_Total" no existe en
        // todos los drivers, así que se enumeran las instancias engtype_3d.
        if (_gpuCounters.Count == 0)
        {
            try
            {
                var category = new PerformanceCounterCategory("GPU Engine");
                var instances = category.GetInstanceNames();
                var engineInstances = instances.Where(i => i.Contains("engtype_3d")).ToArray();
                if (engineInstances.Length == 0)
                    engineInstances = instances;
                foreach (var instance in engineInstances)
                {
                    try
                    {
                        var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", instance, true);
                        counter.NextValue();
                        _gpuCounters.Add(counter);
                    }
                    catch { }
                }
                if (_gpuCounters.Count == 0)
                    _logging.LogWarning("OverlayMetrics: sin instancias de GPU Engine disponibles");
            }
            catch (Exception ex)
            {
                _logging.LogWarning($"OverlayMetrics: contador GPU no disponible: {ex.Message}");
            }
        }

        // VRAM usada: contadores "GPU Adapter Memory" → "Dedicated Usage" (la misma
        // fuente que el Administrador de tareas). Hay una instancia por proceso:
        // la suma de todas es el uso dedicado total del adaptador.
        if (_gpuMemCounters.Count == 0)
        {
            try
            {
                var memCategory = new PerformanceCounterCategory("GPU Adapter Memory");
                foreach (var instance in memCategory.GetInstanceNames())
                {
                    try
                    {
                        var counter = new PerformanceCounter("GPU Adapter Memory", "Dedicated Usage", instance, true);
                        counter.NextValue();
                        _gpuMemCounters.Add(counter);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                _logging.LogWarning($"OverlayMetrics: VRAM usada no disponible: {ex.Message}");
            }
        }
    }

    private void Sample()
    {
        try
        {
            _targetMode = (_settings.Get("overlay.targetMode", "automatic") ?? "automatic").Trim().ToLowerInvariant();
            _targetExe = (_settings.Get("overlay.targetExe", "") ?? "").Trim();
            bool launchedTargetActive = !string.IsNullOrWhiteSpace(_launchedTargetExe)
                && (DateTime.UtcNow - _launchedTargetRegisteredUtc).TotalMinutes <= 30;

            double cpuUsage = 0;
            double gpuUsage = 0;

            double cpuTemp = 0, cpuMhz = 0, cpuWatts = 0;
            double gpuTemp = 0, gpuMhz = 0, gpuWatts = 0;
            // El hardware nativo se calcula SIEMPRE: es la base autosuficiente de la app.
            cpuUsage = _cpuCounter?.NextValue() ?? 0;
            foreach (var counter in _gpuCounters)
            {
                try { gpuUsage += counter.NextValue(); } catch { }
            }
            gpuUsage = Math.Min(gpuUsage, 100);
            cpuTemp = _systemInfo.GetCpuTemperatureFresh();
            cpuMhz = _systemInfo.GetCpuFrequency();
            cpuWatts = _systemInfo.GetCpuPower();
            gpuTemp = _systemInfo.GetGpuTemperature();
            var gpuSensors = _systemInfo.GetGpuPowerAndClockMHz();
            gpuMhz = gpuSensors.ClockMHz;
            gpuWatts = gpuSensors.PowerWatts;

            EnsureHardware();

            double ramPercent = 0;
            double ramUsedMb = 0;
            double ramTotalMb = 0;
            try
            {
                var mem = _memory.GetMemoryStats();
                ramPercent = mem.UsedPercent;
                ramUsedMb = mem.UsedMB;
                ramTotalMb = mem.TotalPhysicalMB;
            }
            catch { }

            // VRAM usada (contadores "Dedicated Usage", reportan bytes).
            double gpuMemUsedMb = 0;
            foreach (var counter in _gpuMemCounters)
            {
                try { gpuMemUsedMb += counter.NextValue(); } catch { }
            }
            gpuMemUsedMb /= 1024.0 * 1024.0;

            // FPS: selección robusta del juego activo (ver comentario del campo
            // _lastGamePid). Verificado con probes ETW: un juego presenta frames de
            // forma continua aunque no esté en primer plano; el problema era que un
            // emulador/browser en primer plano presentaba a baja tasa e "pisaba" al
            // juego real, dejando el contador en "--" cuando pausaba.
            EnsureGameLibraryLoaded();
            int gamePid = 0;
            string gameName = "";
            double fps = 0, low1 = 0, low01 = 0;

            // Monitor ETW: la única fuente de FPS de la app (autosuficiente).
            if (_fpsMonitor.IsRunning)
            {
                int fgPid = GetForegroundProcessId();
                if (_targetMode == "manual")
                    fgPid = FindManualTargetPid();
                else if (launchedTargetActive)
                    fgPid = FindLaunchedTargetPid();
                double fgFps = fgPid > 0 && fgPid != _selfPid ? _fpsMonitor.GetFps(fgPid) : 0;

                if (fgFps >= GameLikeFpsThreshold)
                {
                    // 1) El primer plano presenta a ritmo de juego: es el juego activo.
                    _lastGamePid = fgPid;
                    _lastGameName = GetGameDisplayName(fgPid);
                    gamePid = fgPid;
                    fps = fgFps;
                    low1 = _fpsMonitor.GetLow1(fgPid);
                    low01 = _fpsMonitor.GetLow01(fgPid);
                }
                else if (_lastGamePid > 0)
                {
                    // 2) El último juego conocido aún presenta: mantenerlo (evita que
                    // el emulador a 8 fps, el escritorio o la propia app pisen al juego).
                    double gFps = _fpsMonitor.GetFps(_lastGamePid);
                    if (gFps > 0)
                    {
                        gamePid = _lastGamePid;
                        fps = gFps;
                        low1 = _fpsMonitor.GetLow1(_lastGamePid);
                        low01 = _fpsMonitor.GetLow01(_lastGamePid);
                    }
                }

                if (gamePid == 0)
                {
                    // 3) Sin juego activo: el proceso con mayor tasa de presentación
                    // (cubre el juego corriendo en background, p. ej. otro monitor).
                    // Piso de 5 fps para no mostrar ruido de procesos idle (~2 fps).
                    var best = _fpsMonitor.GetMostActiveProcess(_selfPid);
                        if (_targetMode != "manual" && !launchedTargetActive && best.Pid > 0 && best.Fps >= 5)
                    {
                        _lastGamePid = best.Pid;
                        _lastGameName = GetGameDisplayName(best.Pid);
                        gamePid = best.Pid;
                        fps = best.Fps;
                        low1 = _fpsMonitor.GetLow1(best.Pid);
                        low01 = _fpsMonitor.GetLow01(best.Pid);
                    }
                }

                // Log SOLO de transiciones 0 ↔ valor (si el contador vuelve a
                // parpadear, el log dice exactamente qué pasó).
                bool nowZero = fps <= 0;
                bool wasZero = _lastShownFps <= 0;
                if (nowZero != wasZero)
                {
                    var best = _fpsMonitor.GetMostActiveProcess(_selfPid);
                    _logging.LogInfo($"OverlayMetrics FPS: {_lastShownFps:F0} -> {fps:F0} | fg={fgPid} game={gamePid} last={_lastGamePid} best={best.Pid}@{best.Fps:F0}");
                }
                _lastShownFps = fps;

                gameName = _lastGameName;
                _fpsMonitor.Prune();
            }

            // FPS máximo DE LA SESIÓN del juego actual (se reinicia al cambiar de juego).
            // El mínimo NO se acumula: se calcula EN el snapshot como el peor
            // promedio de una ventana de ~3 s del buffer (GetWorstFpsWindow):
            // refleja el estado actual (y los lagazos) y no queda fijo en el peor
            // valor de toda la sesión.
            if (gamePid > 0 && fps > 0)
            {
                if (_fpsSessionPid != gamePid)
                {
                    _fpsSessionPid = gamePid;
                    _fpsSessionMax = 0;
                }
                if (fps > _fpsSessionMax) _fpsSessionMax = fps;
            }
            else
            {
                _fpsSessionPid = 0;
                _fpsSessionMax = 0;
            }

            _latest = new OverlayMetrics(
                CpuUsagePercent: Math.Max(0, cpuUsage),
                CpuTempCelsius: cpuTemp,
                CpuMhz: cpuMhz,
                CpuWatts: cpuWatts,
                GpuUsagePercent: Math.Max(0, gpuUsage),
                GpuTempCelsius: gpuTemp,
                GpuMhz: gpuMhz,
                GpuWatts: gpuWatts,
                RamPercent: ramPercent,
                RamUsedMb: ramUsedMb,
                RamConfig: _ramConfig,
                RamMhz: _ramMhz,
                CpuName: _cpuName,
                GpuName: _gpuName,
                Fps: fps,
                FpsLow1: low1,
                FpsLow01: low01,
                GamePid: gamePid,
                GameName: gameName,
                GfxApi: gamePid > 0 ? GetGfxApi(gamePid) : "",
                FpsMax: _fpsSessionMax,
                // ↓Mín RECALCULADO en cada muestreo: peor promedio de ~3 s del
                // buffer (GetWorstFpsWindow) — cambia con las condiciones actuales
                // y captura los lagazos; 0 si todavía no hay datos.
                FpsMin: gamePid > 0 && fps > 0
                    ? _fpsMonitor.GetWorstFpsWindow(gamePid, FpsMinWindowMs)
                    : 0,
                GpuMemUsedMb: gpuMemUsedMb,
                GpuVramTotalMb: _gpuVramTotalMb,
                RamTotalMb: ramTotalMb);

            if (_settings.Get("overlay.onlyWhenGameDetected", false))
            {
                // La ventana se sincroniza desde OverlayService; el snapshot conserva
                // el PID detectado para que la visibilidad no afecte la captura.
            }
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"OverlayMetrics: error muestreando: {ex.Message}");
        }
    }

    // ===== Hardware (nombres + configuración RAM, con caché) =====

    private void EnsureHardware()
    {
        if (_hardwareResolved) return;
        long now = Environment.TickCount64;
        if (now - _lastHardwareAttempt < 10_000) return;
        _lastHardwareAttempt = now;

        bool ok = true;
        try
        {
            _cpuName = ShortenName(_systemInfo.GetCpuInfo().Name);
            if (string.IsNullOrWhiteSpace(_cpuName)) ok = false;
        }
        catch { ok = false; }
        try
        {
            var gpus = _systemInfo.GetGpuInfo();
            // La GPU principal = la de más VRAM dedicada. La integrada suele reportar
            // VRAM falsa (~512 MB por el AdapterRAM de WMI) y no debe ganarle a la
            // dedicada de mayor capacidad ni quedarse como "la primera".
            var primary = gpus.Where(g => g.DedicatedMemoryBytes > 0)
                              .OrderByDescending(g => g.DedicatedMemoryBytes)
                              .FirstOrDefault();
            _gpuName = primary != null ? ShortenName(primary.Name) : "";
            _gpuVramTotalMb = primary != null ? primary.DedicatedMemoryBytes / (1024.0 * 1024.0) : 0;
            if (string.IsNullOrWhiteSpace(_gpuName)) ok = false;
        }
        catch { ok = false; }
        try
        {
            var modules = _systemInfo.GetMemoryModuleInfo();
            if (modules.ModuleCount > 0 && modules.ModuleSizeBytes > 0)
            {
                double gb = modules.ModuleSizeBytes / (1024.0 * 1024 * 1024);
                _ramConfig = $"{modules.ModuleCount}x{gb:F0} GB";
            }
            _ramMhz = modules.SpeedMHz;
            if (string.IsNullOrWhiteSpace(_ramConfig)) ok = false;
        }
        catch { ok = false; }

        _hardwareResolved = ok;
    }

    private int FindLaunchedTargetPid()
    {
        if (string.IsNullOrWhiteSpace(_launchedTargetExe)) return 0;
        string target = Path.GetFileNameWithoutExtension(_launchedTargetExe);
        try
        {
            var candidates = Process.GetProcessesByName(target)
                .Where(p => p.Id != _selfPid)
                .Select(p => (Process: p, Path: GetProcessPathSafe(p)))
                .Where(x => string.IsNullOrWhiteSpace(_launchedTargetInstallPath)
                    || (!string.IsNullOrWhiteSpace(x.Path) && x.Path.StartsWith(_launchedTargetInstallPath, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => x.Process.WorkingSet64)
                .ToList();
            return candidates.FirstOrDefault().Process?.Id ?? 0;
        }
        catch { return 0; }
    }

    private static string? GetProcessPathSafe(Process process)
    {
        try { return process.MainModule?.FileName; } catch { return null; }
    }

    private int FindManualTargetPid()
    {
        if (_targetMode != "manual" || string.IsNullOrWhiteSpace(_targetExe)) return 0;
        string name = Path.GetFileNameWithoutExtension(_targetExe);
        try
        {
            return Process.GetProcessesByName(name)
                .Where(p => p.Id != _selfPid)
                .Select(p => p.Id)
                .FirstOrDefault();
        }
        catch { return 0; }
    }

    /// <summary>
    /// Acorta el nombre de la CPU/GPU para que entre en la columna del overlay: quita
    /// marcas y descriptores genéricos —la generación ("13th Gen "), el "Core" delante
    /// del modelo y el reloj base ("@ 3.60GHz")— y, si todavía no entra, corta en el
    /// último espacio antes del límite para no dejar mitades de palabra (lo descartado
    /// se marca con "…").
    ///
    /// El límite de 16 caracteres sale del ancho real de la columna: el panel reserva
    /// ~127px por unidad de escala de letra para el nombre (medido con Consolas bold
    /// 12.5px) y 16 caracteres ocupan ~124px en el peor caso ("Ryzen 7 7800X3D" son
    /// 110px). Antes el corte era a los 16 caracteres crudos, así que nombres como
    /// "13th Gen Intel(R) Core(TM) i7-13700K" quedaban en "13th Gen i7-1370…"; hoy
    /// ese mismo nombre queda en "i7-13700K" y "AMD Ryzen 7 7800X3D 8-Core Processor"
    /// en "Ryzen 7 7800X3D".
    /// </summary>
    private static string ShortenName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var s = name;
        foreach (var token in new[]
        {
            "®", "™", "(R)", "(TM)", "(C)", "AMD ", "Intel(R) ", "Intel ", "Core(TM) ", "NVIDIA ", "GeForce ",
            "Radeon(TM) ", "Radeon (TM) ", "Radeon ", "ATI ", "Series", "Graphics", "Video Card",
            "Display Adapter", "Family", "Processor", "CPU", "APU", "Dual-Core ", "Quad-Core ",
            "Hexa-Core ", "Octa-Core ", "Dodeca-Core ", "6-Core ", "8-Core ", "10-Core ",
            "12-Core ", "14-Core ", "16-Core ", "20-Core ", "24-Core ", "32-Core ", "64-Core "
        })
        {
            s = s.Replace(token, "", StringComparison.OrdinalIgnoreCase);
        }
        // Generación: "13th Gen ", "12th Gen ", "1st Gen "... no aporta nada sobre el
        // modelo (i7-13700K) y se comía la mitad del presupuesto de la columna.
        s = System.Text.RegularExpressions.Regex.Replace(s,
            "\\b\\d{1,2}(st|nd|rd|th)\\s+gen\\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        // "Core i7/i5/i9": el modelo solo ya identifica la familia ("Core 2 Duo"
        // queda intacto porque no lleva i+número detrás).
        s = System.Text.RegularExpressions.Regex.Replace(s,
            "\\bCore\\s+(?=i\\d)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        // Reloj base declarado por el fabricante ("@ 3.60GHz"): la frecuencia real la
        // muestra el overlay como métrica, así que acá sólo gasta ancho.
        s = System.Text.RegularExpressions.Regex.Replace(s,
            "\\s*@\\s*[\\d.,]+\\s*ghz", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, "\\s+", " ").Trim();

        const int limit = 16;
        if (s.Length <= limit) return s;
        // Cortar en el último espacio antes del límite, salvo que eso deje menos de
        // dos tercios del ancho disponible (ahí conviene el corte seco).
        int cut = s.LastIndexOf(' ', limit - 1);
        if (cut < limit * 2 / 3) cut = limit;
        return s.Substring(0, cut).TrimEnd() + "…";
    }

    // ===== Ventana en primer plano =====

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private static int GetForegroundProcessId()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return 0;
            GetWindowThreadProcessId(hwnd, out uint pid);
            return (int)pid;
        }
        catch { return 0; }
    }

    // ===== Nombre del juego (fuentes reales, sin tabla hardcodeada) =====

    /// <summary>
    /// Nombre real del juego del proceso, en cascada:
    /// 1) Biblioteca de juegos instalados (IInstalledGamesService) por ejecutable.
    /// 2) Título real de la ventana del proceso.
    /// 3) Nombre de producto del ejecutable (FileVersionInfo).
    /// 4) Nombre del proceso limpiado genéricamente (sufijos UE, capitalización).
    /// </summary>
    private string GetGameDisplayName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var exe = p.ProcessName;

            if (_gameNameByExe != null && _gameNameByExe.TryGetValue(exe, out var libName) &&
                !string.IsNullOrWhiteSpace(libName))
                return libName;

            var title = CleanTitle(GetWindowTitle(pid));
            if (title.Length > 0) return title;

            try
            {
                var vi = p.MainModule?.FileVersionInfo;
                if (vi != null && !string.IsNullOrWhiteSpace(vi.ProductName))
                {
                    var prod = vi.ProductName.Trim();
                    if (prod.Length > 0 && prod.Length <= 40 &&
                        !prod.Equals(exe, StringComparison.OrdinalIgnoreCase))
                        return prod;
                }
            }
            catch { }

            return GetGameDisplayName(exe);
        }
        catch { return ""; }
    }

    /// <summary>Limpia el nombre del proceso: quita sufijos de build UE y capitaliza.</summary>
    private static string GetGameDisplayName(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName)) return "";
        var stripped = exeName;
        foreach (var suffix in ExeSuffixes)
            stripped = stripped.Replace(suffix, "", StringComparison.OrdinalIgnoreCase);
        stripped = stripped.Trim();

        var pretty = stripped.Replace('_', ' ').Replace('-', ' ');
        pretty = System.Text.RegularExpressions.Regex.Replace(pretty, "\\s+", " ").Trim();
        if (pretty.Length == 0) return exeName;
        var parts = pretty.Split(' ');
        for (int i = 0; i < parts.Length; i++)
        {
            var w = parts[i];
            if (w.Length > 0 && char.IsLower(w[0]))
                parts[i] = char.ToUpper(w[0]) + w.Substring(1);
        }
        return string.Join(" ", parts);
    }

    /// <summary>Mapea los juegos de la biblioteca por ejecutable (una vez, en background).</summary>
    private void EnsureGameLibraryLoaded()
    {
        if (_libraryLoadStarted) return;
        _libraryLoadStarted = true;
        Task.Run(async () =>
        {
            try
            {
                var games = await _installedGames.GetInstalledGamesAsync();
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var g in games)
                {
                    if (string.IsNullOrWhiteSpace(g.ExeFileName)) continue;
                    var exe = Path.GetFileNameWithoutExtension(g.ExeFileName);
                    if (!string.IsNullOrWhiteSpace(exe)) dict[exe] = g.Name;
                }
                _gameNameByExe = dict;
                _logging.LogInfo($"OverlayMetrics: {dict.Count} juegos de la biblioteca mapeados por ejecutable");
            }
            catch (Exception ex)
            {
                _logging.LogWarning($"OverlayMetrics: no se pudo cargar la biblioteca: {ex.Message}");
            }
        });
    }

    // ===== Título de ventana del proceso =====

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private static string GetWindowTitle(int pid)
    {
        string title = "";
        try
        {
            EnumWindows((h, l) =>
            {
                GetWindowThreadProcessId(h, out uint wpid);
                if (wpid != (uint)pid) return true;
                if (!IsWindowVisible(h)) return true;
                var sb = new System.Text.StringBuilder(512);
                GetWindowText(h, sb, 512);
                var t = sb.ToString().Trim();
                if (t.Length > 0) { title = t; return false; }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return title;
    }

    private static string CleanTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var t = title.Trim();
        // Quitar sufijos de estado/plataforma: "Juego - Partida" -> "Juego".
        int idx = t.IndexOf(" - ", StringComparison.Ordinal);
        if (idx > 0) t = t.Substring(0, idx).Trim();
        if (t.Length > 40) t = t.Substring(0, 40).TrimEnd() + "…";
        return t;
    }

    // ===== API gráfica (DX11/DX12/Unity/Vulkan/DX9) =====

    private string GetGfxApi(int pid)
    {
        if (pid == _gfxApiPid) return _gfxApi;
        _gfxApiPid = pid;
        _gfxApi = DetectGfxApi(pid);
        return _gfxApi;
    }

    /// <summary>
    /// Detecta la API gráfica del proceso por los módulos cargados. El orden importa:
    /// Unity carga d3d11/d3d12 también, y los juegos DX12 suelen cargar d3d11.dll de
    /// compatibilidad — por eso unity primero y d3d12 antes que d3d11.
    /// </summary>
    private static string DetectGfxApi(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            // En procesos protegidos por anti-cheat puede lanzar "Acceso denegado"
            // si la app no está elevada; la app corre elevada, así que funciona.
            foreach (ProcessModule m in p.Modules)
            {
                var n = m.ModuleName;
                if (string.IsNullOrEmpty(n)) continue;
                if (n.Equals("unityplayer.dll", StringComparison.OrdinalIgnoreCase)) return "Unity";
                if (n.Equals("d3d12.dll", StringComparison.OrdinalIgnoreCase)) return "DX12";
                if (n.Equals("d3d11.dll", StringComparison.OrdinalIgnoreCase)) return "DX11";
                if (n.Equals("vulkan-1.dll", StringComparison.OrdinalIgnoreCase)) return "Vulkan";
                if (n.Equals("d3d9.dll", StringComparison.OrdinalIgnoreCase)) return "DX9";
            }
            return "";
        }
        catch { return ""; }
    }

    public void Dispose()
    {
        Stop();
        _cpuCounter?.Dispose();
        foreach (var counter in _gpuCounters) counter.Dispose();
        _gpuCounters.Clear();
    }
}
