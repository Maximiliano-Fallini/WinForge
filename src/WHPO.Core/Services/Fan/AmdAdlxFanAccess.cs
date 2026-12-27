using System.Runtime.InteropServices;
using WHPO.Core.Services.Fan.Interop;
using WHPO.Core.Services.Interfaces;
using LibreHardwareMonitor.Hardware;

namespace WHPO.Core.Services.Fan;

/// <summary>
/// Acceso de ESCRITURA a los ventiladores de las GPU AMD por ADLX
/// (amdadlx64.dll), la API del driver que usa FanControl para las placas modernas
/// (RDNA: RX 5000, 6000, 7000). Es el camino principal para AMD; ADL Overdrive5
/// (AmdFanAccess) queda como respaldo para GCN y para drivers sin ADLX.
///
/// ADLX expone UN control de fan tuning por GPU: una lista de estados
/// temperatura→% (la misma que edita Adrenalin). Para fijar un duty se leen los
/// estados actuales, se les pone a todos el mismo % y se devuelven con
/// SetFanTuningStates; para volver a automático se restauran los estados y el
/// ZeroRPM originales que se guardaron al crear el handle (igual que hace el
/// Reset() de FanControl). El RPM lo sigue leyendo LHM por ADL/PMLog.
///
/// Todo diagnóstico queda en el log y cualquier falla devuelve null para que el
/// canal siga por LHM o por ADL Overdrive5; nunca rompe el listado de ventiladores.
/// </summary>
internal static class AmdAdlxFanAccess
{
    private const string LogTag = "FanControlService: ADLX:";

    private static readonly object Sync = new();

    private static IntPtr _system;
    private static IntPtr _tuning;
    private static bool _sessionOpen;
    private static bool _sessionFailed;
    private static string _sessionError = AmdAdlx.DescribeUnavailable();
    private static List<AdlxGpu>? _gpus;
    private static int _sessionGeneration;
    private static readonly Dictionary<string, AdlxFanWriteHandle> HandlesByGpu = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> LoggedOnce = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Una GPU AMD con control manual de ventilador por ADLX.</summary>
    private sealed record AdlxGpu(
        string Name,
        string Normalized,
        int UniqueId,
        IntPtr FanTuning,
        int MinPercent,
        int MaxPercent,
        bool ZeroRpmSupported,
        bool ZeroRpmInitial,
        int Generation);

    public static bool IsSupported => AmdAdlx.IsAvailable;

    // =====================================================================
    // API que consume GpuFanVendor
    // =====================================================================

    /// <summary>
    /// Handle de escritura para el ventilador <paramref name="fanIndex"/> de la GPU
    /// AMD <paramref name="gpu"/>. ADLX controla el ventilador 0 de la GPU (el mismo
    /// que LHM publica como fan/control 0); otros índices no se tocan.
    /// </summary>
    public static IFanWriteHandle? TryGetWriteHandle(IHardware gpu, int fanIndex, ILoggingService log)
    {
        if (!AmdAdlx.IsAvailable) return null;

        if (fanIndex != 0)
        {
            LogOnce(log, $"indice:{fanIndex}",
                $"{LogTag} {gpu.Name}: LHM numera el ventilador {fanIndex}; ADLX controla el ventilador 0 de la GPU. Se deja solo lectura por ADLX.");
            return null;
        }

        try
        {
            lock (Sync)
            {
                if (!EnsureSession(log)) return null;

                var record = MatchGpu(gpu.Name);
                if (record == null)
                {
                    LogOnce(log, $"sin-gpu:{gpu.Name}",
                        $"{LogTag} ADLX no reporta control manual de ventilador para '{gpu.Name}'; se deja solo lectura por ADLX.");
                    return null;
                }

                string key = record.UniqueId.ToString();
                if (!HandlesByGpu.TryGetValue(key, out var handle))
                {
                    // Snapshot del estado original (estados + ZeroRPM): es lo que se
                    // restaura en SetDefault() para devolver la GPU a su curva de siempre.
                    if (!TryReadSnapshot(record, out var snapshot, out bool zeroRpm, out string error))
                    {
                        LogOnce(log, $"snapshot:{key}",
                            $"{LogTag} '{record.Name}': no se pudo leer el estado inicial del ventilador ({error}); se deja solo lectura por ADLX.");
                        return null;
                    }

                    handle = new AdlxFanWriteHandle(record, snapshot, zeroRpm);
                    HandlesByGpu[key] = handle;
                    log.LogInfo($"{LogTag} '{record.Name}': control por ADLX habilitado " +
                                $"(rango {record.MinPercent}-{record.MaxPercent}%, ZeroRPM={(record.ZeroRpmSupported ? "sí" : "no")}, " +
                                $"{snapshot.Count} estado(s) de curva).");
                }
                return handle;
            }
        }
        catch (Exception ex)
        {
            LogOnce(log, "error:" + ex.Message, $"{LogTag} no se pudo preparar el control de la GPU AMD por ADLX: {ex.Message}");
            return null;
        }
    }

    /// <summary>Estado del backend AMD ADLX para el diagnóstico de GPU del log.</summary>
    public static string DescribeBackend(IHardware gpu, ILoggingService log)
    {
        if (!AmdAdlx.IsAvailable) return DescribeUnavailable();

        try
        {
            lock (Sync)
            {
                if (!EnsureSession(log)) return _sessionError;

                var record = MatchGpu(gpu.Name);
                if (record == null) return "ADLX no reporta control manual de ventilador para esta GPU";

                return $"{record.MinPercent}-{record.MaxPercent}% por ADLX " +
                       $"(ZeroRPM: {(record.ZeroRpmSupported ? "sí" : "no")})";
            }
        }
        catch (Exception ex)
        {
            return $"error consultando ADLX: {ex.Message}";
        }
    }

    /// <summary>Motivo de disponibilidad del backend, para logs y probe.</summary>
    public static string DescribeUnavailable()
    {
        if (!AmdAdlx.IsAvailable) return AmdAdlx.DescribeUnavailable();
        if (!string.IsNullOrEmpty(_sessionError)) return _sessionError;
        return string.Empty;
    }

    public static void ResetSession()
    {
        lock (Sync)
        {
            CloseSessionLocked();
            _sessionFailed = false;
            _sessionError = AmdAdlx.DescribeUnavailable();
            LoggedOnce.Clear();
        }
    }

    public static void Dispose()
    {
        lock (Sync) CloseSessionLocked();
    }

    // =====================================================================
    // Sesión de ADLX
    // =====================================================================

    private static void CloseSessionLocked()
    {
        if (_sessionOpen || _system != IntPtr.Zero)
        {
            if (_gpus != null)
            {
                foreach (var gpu in _gpus) SafeRelease(gpu.FanTuning);
            }
            _gpus = null;
            SafeRelease(_tuning);
            _tuning = IntPtr.Zero;
            try
            {
                if (_system != IntPtr.Zero) AmdAdlx.TerminateAdlx();
            }
            catch { }
            _system = IntPtr.Zero;
            _sessionOpen = false;
        }
        _gpus = null;
        HandlesByGpu.Clear();
    }

    private static bool EnsureSession(ILoggingService log)
    {
        if (_sessionOpen && _gpus != null) return true;
        if (_sessionFailed) return false;

        if (!AmdAdlx.IsAvailable)
        {
            _sessionFailed = true;
            _sessionError = AmdAdlx.DescribeUnavailable();
            return false;
        }

        if (!AmdAdlx.TryInitialize(out var system, out var initError))
        {
            _sessionFailed = true;
            _sessionError = initError;
            log.LogWarning($"{LogTag} no se pudo inicializar ADLX ({initError}); el control AMD queda a cargo de ADL Overdrive5.");
            return false;
        }

        _system = system;
        _sessionGeneration++;

        IntPtr tuning = IntPtr.Zero;
        var gpus = new List<AdlxGpu>();
        string failure = string.Empty;

        try
        {
            int result = AmdAdlx.GetGpuTuningServices(_system, out tuning);
            if (result != AmdAdlx.Ok || tuning == IntPtr.Zero)
            {
                failure = $"GetGPUTuningServices devolvió {result}";
            }
            else
            {
                result = AmdAdlx.GetGpus(_system, out IntPtr gpuList);
                if (result != AmdAdlx.Ok || gpuList == IntPtr.Zero)
                {
                    failure = $"GetGPUs devolvió {result}";
                }
                else
                {
                    try
                    {
                        EnumerateGpus(gpuList, tuning, gpus, log);
                    }
                    finally
                    {
                        SafeRelease(gpuList);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        if (failure.Length > 0)
        {
            foreach (var gpu in gpus) SafeRelease(gpu.FanTuning);
            SafeRelease(tuning);
            try { AmdAdlx.TerminateAdlx(); } catch { }
            _system = IntPtr.Zero;

            _sessionFailed = true;
            _sessionError = failure;
            log.LogWarning($"{LogTag} ADLX no quedó disponible ({failure}); el control AMD queda a cargo de ADL Overdrive5.");
            return false;
        }

        _tuning = tuning;
        _gpus = gpus;
        _sessionOpen = true;

        if (gpus.Count > 0)
        {
            log.LogInfo($"{LogTag} GPU(s) con control manual de ventilador: {gpus.Count} " +
                        $"({string.Join(", ", gpus.Select(g => $"{g.Name} {g.MinPercent}-{g.MaxPercent}%"))})" +
                        (string.IsNullOrEmpty(AmdAdlx.RuntimeVersion) ? string.Empty : $" [ADLX {AmdAdlx.RuntimeVersion}]") + ".");
        }
        else
        {
            log.LogInfo($"{LogTag} ADLX no reporta ninguna GPU con control manual de ventilador; se usa ADL Overdrive5 si está disponible.");
        }

        return true;
    }

    private static void EnumerateGpus(IntPtr gpuList, IntPtr tuning, List<AdlxGpu> gpus, ILoggingService log)
    {
        uint count = AmdAdlx.GetGpuListSize(gpuList);
        for (uint i = 0; i < count; i++)
        {
            if (AmdAdlx.GetGpuAt(gpuList, i, out IntPtr gpuPtr) != AmdAdlx.Ok || gpuPtr == IntPtr.Zero)
                continue;

            try
            {
                string name = ReadGpuName(gpuPtr, i);
                int uniqueId = AmdAdlx.GetGpuUniqueId(gpuPtr, out int uid) == AmdAdlx.Ok ? uid : (int)i;

                int supportedResult = AmdAdlx.IsSupportedManualFanTuning(tuning, gpuPtr, out bool supported);
                if (supportedResult != AmdAdlx.Ok || !supported)
                {
                    log.LogDebug($"{LogTag} '{name}': ADLX no soporta control manual de ventilador " +
                                 $"(resultado={supportedResult}, soportado={supported}).");
                    continue;
                }

                int getResult = AmdAdlx.GetManualFanTuning(tuning, gpuPtr, out IntPtr interfacePtr);
                if (getResult != AmdAdlx.Ok || interfacePtr == IntPtr.Zero)
                {
                    log.LogDebug($"{LogTag} '{name}': GetManualFanTuning devolvió {getResult}.");
                    continue;
                }

                IntPtr fanTuning = IntPtr.Zero;
                int qiResult;
                try
                {
                    qiResult = AmdAdlx.QueryInterface(interfacePtr, AmdAdlx.FanTuningIid, out fanTuning);
                }
                finally
                {
                    SafeRelease(interfacePtr);
                }

                if (qiResult != AmdAdlx.Ok || fanTuning == IntPtr.Zero)
                {
                    log.LogDebug($"{LogTag} '{name}': QueryInterface({AmdAdlx.FanTuningIid}) devolvió {qiResult}.");
                    continue;
                }

                int rangeResult = AmdAdlx.GetFanTuningRanges(fanTuning, out var speedRange, out _);
                int minPercent = Math.Clamp(speedRange.MinValue, 0, 100);
                int maxPercent = Math.Clamp(speedRange.MaxValue, 0, 100);
                if (rangeResult != AmdAdlx.Ok || maxPercent <= minPercent)
                {
                    log.LogDebug($"{LogTag} '{name}': rango de velocidad inválido por ADLX " +
                                 $"(resultado={rangeResult}, {speedRange.MinValue}-{speedRange.MaxValue}%).");
                    SafeRelease(fanTuning);
                    continue;
                }

                bool zeroRpmSupported = AmdAdlx.IsSupportedZeroRpm(fanTuning, out bool zeroSupported) == AmdAdlx.Ok && zeroSupported;
                bool zeroRpmInitial = zeroRpmSupported &&
                                      AmdAdlx.GetZeroRpmState(fanTuning, out bool zeroInitial) == AmdAdlx.Ok && zeroInitial;

                gpus.Add(new AdlxGpu(
                    name,
                    Normalize(name),
                    uniqueId,
                    fanTuning,
                    minPercent,
                    maxPercent,
                    zeroRpmSupported,
                    zeroRpmInitial,
                    _sessionGeneration));
            }
            finally
            {
                SafeRelease(gpuPtr);
            }
        }
    }

    private static string ReadGpuName(IntPtr gpuPtr, uint index)
    {
        try
        {
            if (AmdAdlx.GetGpuName(gpuPtr, out IntPtr namePtr) == AmdAdlx.Ok && namePtr != IntPtr.Zero)
            {
                string? name = Marshal.PtrToStringAnsi(namePtr);
                if (!string.IsNullOrWhiteSpace(name)) return name!;
            }
        }
        catch { }
        return $"AMD GPU {index}";
    }

    // =====================================================================
    // Utilidades
    // =====================================================================

    /// <summary>
    /// Lee los estados actuales de fan tuning y el ZeroRPM. Se usa como snapshot
    /// inicial del handle y para el SetDefault() (restaurar la curva original).
    /// </summary>
    private static bool TryReadSnapshot(AdlxGpu gpu, out List<(int Temp, int Speed)> states, out bool zeroRpm, out string error)
    {
        states = new List<(int Temp, int Speed)>();
        zeroRpm = false;
        error = string.Empty;

        int result = AmdAdlx.GetFanTuningStates(gpu.FanTuning, out IntPtr list);
        if (result != AmdAdlx.Ok || list == IntPtr.Zero)
        {
            error = $"GetFanTuningStates devolvió {result}";
            return false;
        }

        try
        {
            uint count = AmdAdlx.GetStateListSize(list);
            for (uint i = 0; i < count; i++)
            {
                result = AmdAdlx.GetStateAt(list, i, out IntPtr state);
                if (result != AmdAdlx.Ok || state == IntPtr.Zero)
                {
                    error = $"At_ManualFanTuningStateList devolvió {result}";
                    return false;
                }

                try
                {
                    int tempResult = AmdAdlx.GetStateTemperature(state, out int temp);
                    int speedResult = AmdAdlx.GetStateFanSpeed(state, out int speed);
                    if (tempResult != AmdAdlx.Ok || speedResult != AmdAdlx.Ok)
                    {
                        error = $"GetTemperature/GetFanSpeed devolvió {tempResult}/{speedResult}";
                        return false;
                    }
                    states.Add((temp, speed));
                }
                finally
                {
                    SafeRelease(state);
                }
            }

            if (states.Count == 0)
            {
                error = "lista de estados de fan tuning vacía";
                return false;
            }

            if (gpu.ZeroRpmSupported)
            {
                // Si la lectura de ZeroRPM falla, se sigue con false: SetSoftware()
                // igual lo fija explícitamente antes de escribir el duty.
                if (AmdAdlx.GetZeroRpmState(gpu.FanTuning, out bool zr) == AmdAdlx.Ok)
                    zeroRpm = zr;
            }

            return true;
        }
        finally
        {
            SafeRelease(list);
        }
    }

    private static AdlxGpu? MatchGpu(string lhmName)
    {
        if (_gpus == null || _gpus.Count == 0) return null;

        string normalized = Normalize(lhmName);
        var exact = _gpus.FirstOrDefault(g => g.Normalized == normalized);
        if (exact != null) return exact;

        var partial = _gpus.FirstOrDefault(g =>
            g.Normalized.Contains(normalized, StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(g.Normalized, StringComparison.OrdinalIgnoreCase));
        if (partial != null) return partial;

        return _gpus.Count == 1 ? _gpus[0] : null;
    }

    private static string Normalize(string name) =>
        name.Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim()
            .ToLowerInvariant();

    private static void LogOnce(ILoggingService log, string key, string message)
    {
        if (LoggedOnce.Add(key)) log.LogWarning(message);
    }

    private static void SafeRelease(IntPtr instance)
    {
        if (instance == IntPtr.Zero) return;
        try { AmdAdlx.Release(instance); } catch { }
    }

    // =====================================================================
    // Handle de escritura por ADLX
    // =====================================================================

    private sealed class AdlxFanWriteHandle : IFanWriteHandle
    {
        private readonly IntPtr _fanTuning;
        private readonly string _gpuName;
        private readonly int _minPercent;
        private readonly int _maxPercent;
        private readonly bool _zeroRpmSupported;
        private readonly bool _initialZeroRpm;
        private readonly List<(int Temp, int Speed)> _initialStates;
        private readonly int _generation;
        private bool _zeroRpmApplied;
        private int? _lastSpeed;

        public AdlxFanWriteHandle(AdlxGpu gpu, List<(int Temp, int Speed)> initialStates, bool initialZeroRpm)
        {
            _fanTuning = gpu.FanTuning;
            _gpuName = gpu.Name;
            _minPercent = gpu.MinPercent;
            _maxPercent = gpu.MaxPercent;
            _zeroRpmSupported = gpu.ZeroRpmSupported;
            _initialZeroRpm = initialZeroRpm;
            _zeroRpmApplied = initialZeroRpm;
            _initialStates = initialStates;
            _generation = gpu.Generation;
        }

        public FanWriteMode Mode { get; private set; } = FanWriteMode.Undefined;

        // Los punteros de la sesión quedan inválidos al cerrarla (suspensión,
        // Reinitialize, Dispose): un handle viejo nunca debe tocar ADLX después.
        private bool SessionValid => _sessionOpen && _sessionGeneration == _generation;

        public float? ReadPercent()
        {
            try
            {
                lock (Sync)
                {
                    if (!SessionValid || Mode != FanWriteMode.Software) return null;

                    // En modo software los estados reflejan el % fijado; en automático
                    // la API de fan tuning no expone una lectura directa del duty (el
                    // RPM real lo sigue leyendo LHM).
                    if (AmdAdlx.GetFanTuningStates(_fanTuning, out IntPtr list) != AmdAdlx.Ok || list == IntPtr.Zero)
                        return null;

                    try
                    {
                        if (AmdAdlx.GetStateListSize(list) == 0) return null;
                        if (AmdAdlx.GetStateAt(list, 0, out IntPtr state) != AmdAdlx.Ok || state == IntPtr.Zero)
                            return null;

                        try
                        {
                            return AmdAdlx.GetStateFanSpeed(state, out int speed) == AmdAdlx.Ok ? speed : null;
                        }
                        finally
                        {
                            SafeRelease(state);
                        }
                    }
                    finally
                    {
                        SafeRelease(list);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        public bool SetSoftware(float percent)
        {
            try
            {
                lock (Sync)
                {
                    if (!SessionValid) return false;

                    int value = (int)Math.Round(Math.Clamp(percent, 0f, 100f));
                    int speed = Math.Clamp(value, _minPercent, _maxPercent);

                    // Zero RPM: igual que FanControl, 0% activa el apagado del
                    // ventilador cuando la placa lo soporta; otro valor lo desactiva.
                    if (_zeroRpmSupported)
                    {
                        bool wantZero = speed == 0;
                        if (wantZero != _zeroRpmApplied)
                        {
                            if (AmdAdlx.SetZeroRpmState(_fanTuning, wantZero) != AmdAdlx.Ok)
                                return false;
                            _zeroRpmApplied = wantZero;
                        }
                    }

                    if (Mode == FanWriteMode.Software && _lastSpeed == speed)
                        return true;

                    if (AmdAdlx.GetFanTuningStates(_fanTuning, out IntPtr list) != AmdAdlx.Ok || list == IntPtr.Zero)
                        return false;

                    try
                    {
                        uint count = AmdAdlx.GetStateListSize(list);
                        if (count == 0) return false;

                        for (uint i = 0; i < count; i++)
                        {
                            if (AmdAdlx.GetStateAt(list, i, out IntPtr state) != AmdAdlx.Ok || state == IntPtr.Zero)
                                return false;

                            try
                            {
                                if (AmdAdlx.SetStateFanSpeed(state, speed) != AmdAdlx.Ok)
                                    return false;
                            }
                            finally
                            {
                                SafeRelease(state);
                            }
                        }

                        if (AmdAdlx.SetFanTuningStates(_fanTuning, list) != AmdAdlx.Ok)
                            return false;
                    }
                    finally
                    {
                        SafeRelease(list);
                    }

                    Mode = FanWriteMode.Software;
                    _lastSpeed = speed;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public bool SetDefault()
        {
            try
            {
                lock (Sync)
                {
                    if (!SessionValid) return false;

                    if (_zeroRpmSupported)
                    {
                        if (AmdAdlx.SetZeroRpmState(_fanTuning, _initialZeroRpm) != AmdAdlx.Ok)
                            return false;
                        _zeroRpmApplied = _initialZeroRpm;
                    }

                    if (AmdAdlx.GetFanTuningStates(_fanTuning, out IntPtr list) != AmdAdlx.Ok || list == IntPtr.Zero)
                        return false;

                    try
                    {
                        int count = (int)AmdAdlx.GetStateListSize(list);
                        // Si la cantidad de estados cambió desde que se abrió el handle,
                        // no se inventa el mapeo: mejor informar falla que dejar una
                        // curva a medio restaurar.
                        if (count != _initialStates.Count) return false;

                        for (int i = 0; i < count; i++)
                        {
                            if (AmdAdlx.GetStateAt(list, (uint)i, out IntPtr state) != AmdAdlx.Ok || state == IntPtr.Zero)
                                return false;

                            try
                            {
                                var original = _initialStates[i];
                                if (AmdAdlx.SetStateTemperature(state, original.Temp) != AmdAdlx.Ok)
                                    return false;
                                if (AmdAdlx.SetStateFanSpeed(state, original.Speed) != AmdAdlx.Ok)
                                    return false;
                            }
                            finally
                            {
                                SafeRelease(state);
                            }
                        }

                        if (AmdAdlx.SetFanTuningStates(_fanTuning, list) != AmdAdlx.Ok)
                            return false;
                    }
                    finally
                    {
                        SafeRelease(list);
                    }

                    Mode = FanWriteMode.Default;
                    _lastSpeed = null;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public override string ToString() => $"ADLX {_gpuName}";
    }
}
