using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.IO;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using LibreHardwareMonitor.Hardware;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services;

/// <summary>
/// Implementación del servicio de información del sistema usando WMI, Performance Counters y APIs nativas.
/// </summary>
public class SystemInfoService : ISystemInfoService, IDisposable
{
    private readonly ILoggingService _loggingService;
    private Timer? _monitoringTimer;
    private readonly object _lock = new();
    private PerformanceCounter? _cpuCounter;
    private PerformanceCounter? _cpuFreqCounter;
    private readonly List<PerformanceCounter> _diskReadCounters = new();
    private readonly List<PerformanceCounter> _diskWriteCounters = new();
    private readonly List<PerformanceCounter> _networkReceiveCounters = new();
    private readonly List<PerformanceCounter> _networkSendCounters = new();
    private readonly List<PerformanceCounter> _gpuCounters = new();
 // Uso de GPU por adaptador: los contadores "GPU Engine" llevan el LUID del
 // adaptador en el nombre de instancia (pid_x_luid_0xHHHH_0xLLLL_phys_...).
 // La clave es "{HighPart:X8}{LowPart:X8}" en minúsculas, igual que la que
 // genera BuildGpuLuidNameMap (EnumDisplayDevices + D3DKMTOpenAdapterFromHdc).
    private readonly Dictionary<string, List<PerformanceCounter>> _gpuCountersByLuid = new(StringComparer.OrdinalIgnoreCase);
 // Mapa LUID → nombre visible de la GPU , se
 // construye una sola vez bajo demanda con EnumDisplayDevices + D3DKMT.
    private Dictionary<string, string>? _gpuLuidNameMap;
    private bool _gpuLuidNameMapBuilt;
    private PerformanceCounter? _gpuTempCounter;
    private bool _diskCountersInitialized;
    private bool _networkCountersInitialized;
    private bool _gpuCountersInitialized;

    // GPU seleccionada para las métricas en vivo (desplegable de la card de GPU
    // en SistemaPage). Null = la primaria (la dedicada si hay). El setter puede
    // llamarse desde la UI mientras UpdateMetricsAsync corre en background:
    // la asignación de la referencia string es atómica.
    public string? SelectedGpuName { get; set; }

    // Contadores de uso por procesador lógico (por núcleo)
    private readonly List<PerformanceCounter> _cpuCoreCounters = new();
    private bool _cpuCoreCountersInitialized;

    // Estado de core parking por procesador lógico (contador "Parking Status")
    private readonly List<PerformanceCounter> _cpuParkingCounters = new();
    private bool _cpuParkingInitialized;
    private bool _cpuParkingUnavailable;

    // Sensores de temperatura por núcleo: solo los "Core #N" (excluye "Core (Tctl/Tdie)")
    private static readonly System.Text.RegularExpressions.Regex CoreSensorRegex =
        new(@"^Core\s*#\d+", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public event Action<SystemMetrics>? OnMetricsUpdated;

    private bool _initialized;
    private readonly object _initLock = new();

    // ===== Detección de instrucciones vía API nativa de Windows =====
    // GetLogicalProcessorInformationEx con RelationProcessorExtended expone los
    // 128 bits de ProcessorFeatures del procesador (bits PF_* de winnt.h).
    // Es 100% nativa: no depende del JIT, de intrinsics ni de la arquitectura del proceso.
    private const int RelationProcessorExtended = 6;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref int returnedLength);

    // Lee la tabla de firmware ACPI por su firma (p. ej. 'DMAR' de Intel VT-d o
    // 'IVRS' de AMD-Vi). Devuelve 0 si la tabla no existe y el tamaño si existe.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint firmwareTableProviderSignature, uint firmwareTableID, IntPtr pFirmwareTableBuffer, uint bufferSize);

    // Tipo de firmware actual (0 = desconocido, 1 = BIOS, 2 = UEFI, 3 = Max). Windows 8+.
    // Es la fuente autoritativa para distinguir BIOS de UEFI: la clave de Secure Boot
    // puede faltar en un equipo UEFI y antes eso se mostraba como "BIOS".
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFirmwareType(out uint firmwareType);

    // Memoria en vivo SIN WMI: GlobalMemoryStatusEx es nativa de kernel32, instantánea
    // y no toca el servicio winmgmt, a diferencia de Win32_OperatingSystem (que antes
    // se consultaba en cada tick del monitor — una consulta WMI por segundo).
    [StructLayout(LayoutKind.Sequential)]
    private sealed class MemoryStatusEx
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(MemoryStatusEx lpBuffer);

    public SystemInfoService(ILoggingService loggingService)
    {
        _loggingService = loggingService;
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        lock (_initLock)
        {
            if (_initialized) return;
            try
            {
                _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                _cpuCounter.NextValue();

                // Frecuencia real de la CPU: el contador "Actual Frequency" (la misma
                // fuente que usa el Administrador de tareas). OJO: en AMD, "Processor
                // Frequency" devuelve la frecuencia nominal fija (base), mientras que
                // "Actual Frequency" reporta la frecuencia dinámica real (boost).
                try
                {
                    _cpuFreqCounter = new PerformanceCounter("Processor Information", "Actual Frequency", "_Total", true);
                    _cpuFreqCounter.NextValue();
                    _loggingService.LogInfo("Contador de frecuencia CPU inicializado (Actual Frequency)");
                }
                catch (Exception freqEx)
                {
                    // Fallback: "Processor Frequency" (nominal fijo en algunos AMD, pero
                    // es lo mejor disponible en sistemas antiguos)
                    try
                    {
                        _cpuFreqCounter = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total", true);
                        _cpuFreqCounter.NextValue();
                        _loggingService.LogInfo("Contador de frecuencia CPU inicializado (Processor Frequency, fallback)");
                    }
                    catch (Exception freqEx2)
                    {
                        _cpuFreqCounter = null;
                        _loggingService.LogWarning($"Contador de frecuencia no disponible, se usará WMI: {freqEx.Message} / {freqEx2.Message}");
                    }
                }

                Thread.Sleep(200);

                _initialized = true;
                _loggingService.LogInfo("Contador CPU inicializado correctamente");
            }
            catch (Exception ex)
            {
                _loggingService.LogError("Error inicializando contador CPU", ex);
                _initialized = true;
            }
        }
    }

    private void EnsureDiskCountersInitialized()
    {
        if (_diskCountersInitialized) return;
        lock (_initLock)
        {
            if (_diskCountersInitialized) return;
            EnsureInitialized();
            try
            {
                InitializeDiskCounters();
                _diskCountersInitialized = true;
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"No se pudieron inicializar los contadores de disco: {ex.Message}");
                _diskCountersInitialized = true;
            }
        }
    }

    private void EnsureNetworkCountersInitialized()
    {
        if (_networkCountersInitialized) return;
        lock (_initLock)
        {
            if (_networkCountersInitialized) return;
            EnsureInitialized();
            try
            {
                InitializeNetworkCounters();
                _networkCountersInitialized = true;
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"No se pudieron inicializar los contadores de red: {ex.Message}");
                _networkCountersInitialized = true;
            }
        }
    }

    private void EnsureGpuCountersInitialized()
    {
        if (_gpuCountersInitialized) return;
        lock (_initLock)
        {
            if (_gpuCountersInitialized) return;
            EnsureInitialized();
            try
            {
                InitializeGpuCounters();
                _gpuCountersInitialized = true;
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"Error inicializando contadores GPU (no crítico): {ex.Message}");
                _gpuCountersInitialized = true;
            }
        }
    }

    private void InitializeDiskCounters()
    {
        try
        {
            var diskCategory = new PerformanceCounterCategory("PhysicalDisk");
            var diskInstances = diskCategory.GetInstanceNames();
            foreach (var instance in diskInstances)
            {
                if (instance == "_Total") continue;
                _diskReadCounters.Add(new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", instance, true));
                _diskWriteCounters.Add(new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", instance, true));
            }
            _loggingService.LogInfo($"Contadores de disco inicializados: {_diskReadCounters.Count} instancias");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudieron inicializar contadores de disco: {ex.Message}");
        }
    }

    private void InitializeNetworkCounters()
    {
        try
        {
            var netCategory = new PerformanceCounterCategory("Network Interface");
            var netInstances = netCategory.GetInstanceNames();
            foreach (var instance in netInstances)
            {
                _networkReceiveCounters.Add(new PerformanceCounter("Network Interface", "Bytes Received/sec", instance, true));
                _networkSendCounters.Add(new PerformanceCounter("Network Interface", "Bytes Sent/sec", instance, true));
            }
            _loggingService.LogInfo($"Contadores de red inicializados: {_networkReceiveCounters.Count} instancias");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudieron inicializar contadores de red: {ex.Message}");
        }
    }

    private void InitializeGpuCounters()
    {
        try
        {
            // Windows 10/11 usa "GPU Engine" en vez de "GPU" para los contadores de rendimiento de GPU
            _loggingService.LogInfo("Intentando acceder a categoría GPU Engine...");
            var gpuCategory = new PerformanceCounterCategory("GPU Engine");
            _loggingService.LogInfo("Categoría GPU Engine encontrada");
            var instances = gpuCategory.GetInstanceNames();
            _loggingService.LogInfo($"Instancias de GPU Engine: {instances.Length}");
            
            if (instances.Length > 0)
            {
                // Buscar instancias con engtype_3d que representan el uso de GPU 3D
                var engineInstances = instances.Where(i => i.Contains("engtype_3d")).ToArray();
                if (engineInstances.Length == 0)
                {
                    engineInstances = instances;
                }
                
                _loggingService.LogInfo($"Instancias de GPU 3D encontradas: {engineInstances.Length}");
                
                try
                {
                    // El uso total de GPU es la suma de todas las instancias 3D.
                    // Además se agrupa por LUID del adaptador (viene en el nombre de
                    // instancia) para poder dar uso POR GPU cuando el equipo tiene
                    // más de una (dedicada + integrada).
                    foreach (var instance in engineInstances)
                    {
                        try
                        {
                            var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", instance, true);
                            counter.NextValue();
                            _gpuCounters.Add(counter);

                            var luidKey = TryParseLuidKey(instance);
                            if (luidKey != null)
                            {
                                if (!_gpuCountersByLuid.TryGetValue(luidKey, out var list))
                                    _gpuCountersByLuid[luidKey] = list = new List<PerformanceCounter>();
                                list.Add(counter);
                            }
                        }
                        catch { }
                    }
                    Thread.Sleep(100);
                    _loggingService.LogInfo($"Contadores GPU Engine inicializados: {_gpuCounters.Count} instancias 3D ({_gpuCountersByLuid.Count} adaptadores)");
                }
                catch (Exception ex)
                {
                    _loggingService.LogError($"Error creando contadores GPU Engine: {ex.Message}", ex);
                }
                
                // Temperatura de GPU no está disponible vía Performance Counters
                _loggingService.LogInfo("Temperatura GPU no disponible via Performance Counters");
            }
            else
            {
                _loggingService.LogWarning("No hay instancias de GPU Engine disponibles en Performance Counters");
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"No se pudo inicializar contador de GPU: {ex.Message}", ex);
        }
    }

 // ===== Uso de GPU por adaptador (card multi-GPU de Sistema) =====

 /// <summary>
 /// Extrae el LUID del nombre de instancia de "GPU Engine"
 /// (…luid_0xHHHHHHHH_0xLLLLLLLL_phys… → "{High:X8}{Low:X8}"), o null si no trae.
 /// </summary>
    private static string? TryParseLuidKey(string instanceName)
    {
        try
        {
            var parts = instanceName.Split('_');
            for (int i = 0; i < parts.Length - 2; i++)
            {
                if (!parts[i].Equals("luid", StringComparison.OrdinalIgnoreCase)) continue;
                if (uint.TryParse(parts[i + 1].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out var high) &&
                    uint.TryParse(parts[i + 2].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out var low))
                    return $"{high:X8}{low:X8}";
                break;
            }
        }
        catch { }
        return null;
    }

 /// <summary>
 /// Mapa LUID → nombre visible de la GPU. Se construye UNA vez con el mismo
 /// mecanismo que la temperatura D3DKMT: cada dispositivo de pantalla
 /// (EnumDisplayDevices, cuyo DeviceString coincide con el nombre WMI de la
 /// GPU) abre su adaptador desde el DC y D3DKMTOpenAdapterFromHdc devuelve el
 /// AdapterLuid. Nota: solo aparecen GPUs con display conectado; el resto cae
 /// al fallback de suma total.
 /// </summary>
    private Dictionary<string, string> GetGpuLuidNameMap()
    {
        if (_gpuLuidNameMapBuilt && _gpuLuidNameMap != null)
            return _gpuLuidNameMap;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (uint i = 0; ; i++)
            {
                var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevices(null, i, ref dd, 0))
                    break;

                IntPtr hdc = CreateDC("DISPLAY", dd.DeviceName, null, IntPtr.Zero);
                if (hdc == IntPtr.Zero) continue;
                try
                {
                    var open = new D3DKMT_OPENADAPTERFROMHDC { hDc = hdc, hAdapter = 0 };
                    if (D3DKMTOpenAdapterFromHdc(ref open) == 0 && open.hAdapter != 0)
                    {
                        try
                        {
                            var key = $"{open.AdapterLuid.HighPart:X8}{open.AdapterLuid.LowPart:X8}".ToLowerInvariant();
                            if (!map.ContainsKey(key) && !string.IsNullOrWhiteSpace(dd.DeviceString))
                                map[key] = dd.DeviceString;
                        }
                        finally
                        {
                            var close = new D3DKMT_CLOSEADAPTER { hAdapter = open.hAdapter };
                            D3DKMTCloseAdapter(ref close);
                        }
                    }
                }
                finally
                {
                    DeleteDC(hdc);
                }
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudo mapear LUID→GPU (uso por adaptador degradado a suma total): {ex.Message}");
        }

        _loggingService.LogInfo($"Mapa LUID→GPU: {map.Count} adaptadores con display");
        _gpuLuidNameMap = map;
        _gpuLuidNameMapBuilt = true;
        return map;
    }

 /// <summary>Resuelve la clave LUID de una GPU por nombre (match normalizado contenido/contenido), o null.</summary>
    private string? ResolveGpuLuidKey(string gpuName)
    {
        var map = GetGpuLuidNameMap();
        if (map.Count == 0) return null;

        var normalized = NormalizeName(gpuName);
        if (normalized.Length == 0) return null;

        foreach (var kv in map)
        {
            var devNorm = NormalizeName(kv.Value);
            if (devNorm.Length == 0) continue;
            if (IsSameGpuName(normalized, devNorm))
                return kv.Key;
        }

        // Segunda fuente: el mapa LUID→nombre de DXGI (no requiere display
        // conectado; se llena al leer la VRAM dedicada en GetGpuInfo).
        if (_dxgiVramEnumerated)
        {
            foreach (var kv in _vramByLuid)
            {
                var devNorm = NormalizeName(kv.Value.Name);
                if (devNorm.Length == 0) continue;
                if (IsSameGpuName(normalized, devNorm))
                    return kv.Key;
            }
        }
        return null;
    }

 /// <summary>
 /// Una sola lectura por contador de uso por tick: los contadores de tasa
 /// ("Utilization Percentage") calculan un delta entre lecturas y se
 /// invalidan si el mismo contador se lee dos veces en el mismo intervalo.
 /// </summary>
    private Dictionary<string, double> ReadGpuUsageByLuid()
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _gpuCountersByLuid)
        {
            double sum = 0;
            foreach (var c in kv.Value)
            {
                try { sum += c.NextValue(); } catch { }
            }
            result[kv.Key] = Math.Min(sum, 100);
        }
        return result;
    }

    private static double SumUsageByLuid(Dictionary<string, double> usageByLuid)
    {
        double total = 0;
        foreach (var v in usageByLuid.Values) total += v;
        return Math.Min(total, 100);
    }

 /// <summary>
 /// Uso de una GPU concreto desde la lectura por LUID. Si no se pudo mapear
 /// el nombre a un LUID (p. ej. dGPU sin display conectado), cae a la suma
 /// total de todos los adaptadores: el comportamiento previo de la app.
 /// </summary>
    private double ResolveGpuUsage(string gpuName, Dictionary<string, double> usageByLuid)
    {
        if (usageByLuid.Count == 0) return 0;
        var key = ResolveGpuLuidKey(gpuName);
        if (key != null && usageByLuid.TryGetValue(key, out var usage))
            return usage;
        // Fallback legado (sumar todos los adaptadores) SOLO con un adaptador.
        // Con varios, sumar haría que al elegir una GPU sin mapear (iGPU sin
        // display) se muestre el uso de la OTRA GPU.
        return usageByLuid.Count == 1 ? SumUsageByLuid(usageByLuid) : 0;
    }

    // Datos estáticos del CPU: el WMI (Win32_Processor) se consulta una sola vez; antes
    // se repetía en cada refresco de 30 s del monitoreo aunque nunca cambian.
    private readonly object _cpuStaticLock = new();
    private CpuStaticInfo? _cpuStaticInfo;

    private sealed record CpuStaticInfo(string Name, int LogicalProcessors, int PhysicalCores,
        double MaxFrequencyMHz, int L2CacheKB, int L3CacheKB, bool VirtualizationEnabled);

    private CpuStaticInfo? GetCpuStaticInfo()
    {
        lock (_cpuStaticLock)
        {
            if (_cpuStaticInfo != null) return _cpuStaticInfo;
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name, NumberOfLogicalProcessors, NumberOfCores, MaxClockSpeed, L2CacheSize, L3CacheSize, VirtualizationFirmwareEnabled FROM Win32_Processor");
                foreach (ManagementObject obj in searcher.Get())
                {
                    var name = obj["Name"]?.ToString()?.Trim() ?? "Unknown";
                    var logicalProcessors = Convert.ToInt32(obj["NumberOfLogicalProcessors"] ?? 0);
                    var physicalCores = Convert.ToInt32(obj["NumberOfCores"] ?? 0);
                    var maxFreq = Convert.ToDouble(obj["MaxClockSpeed"] ?? 0);

                    int l2CacheKB = 0, l3CacheKB = 0;
                    if (obj["L2CacheSize"] != null) l2CacheKB = Convert.ToInt32(obj["L2CacheSize"]);
                    if (obj["L3CacheSize"] != null) l3CacheKB = Convert.ToInt32(obj["L3CacheSize"]);

                    bool virtualizationEnabled = false;
                    if (obj["VirtualizationFirmwareEnabled"] != null)
                        virtualizationEnabled = Convert.ToBoolean(obj["VirtualizationFirmwareEnabled"]);

                    _cpuStaticInfo = new CpuStaticInfo(name, logicalProcessors, physicalCores,
                        maxFreq, l2CacheKB, l3CacheKB, virtualizationEnabled);
                    return _cpuStaticInfo;
                }
            }
            catch (Exception ex)
            {
                _loggingService.LogError("Error obteniendo info de CPU", ex);
            }
            return null;
        }
    }

    public CpuInfo GetCpuInfo()
    {
        EnsureInitialized();
        var info = GetCpuStaticInfo();
        if (info != null)
        {
            var currentFreq = GetCurrentCpuFrequency();
            var cpuTemp = GetCpuTemperature();
            return new CpuInfo(
                Name: info.Name,
                LogicalProcessors: info.LogicalProcessors,
                PhysicalCores: info.PhysicalCores,
                CurrentUsagePercent: _cpuCounter?.NextValue() ?? 0,
                CurrentFrequencyMHz: currentFreq,
                MaxFrequencyMHz: info.MaxFrequencyMHz,
                TemperatureCelsius: cpuTemp,
                L2CacheKB: info.L2CacheKB,
                L3CacheKB: info.L3CacheKB,
                VirtualizationEnabled: info.VirtualizationEnabled,
                CurrentFreqMHz: currentFreq
            );
        }
        return new CpuInfo("Unknown", 0, 0, 0, 0, 0, 0, 0, 0, false, 0);
    }

    private string? _cachedInstructionSet;

    /// <summary>
    /// Conjunto de instrucciones detectado (SSE, SSE2, AVX, AVX2, FMA, AVX-512, ...).
    /// Resultado cacheado para que la UI pueda consultarlo livianamente.
    /// </summary>
    public string GetCpuInstructionSet()
    {
        if (_cachedInstructionSet != null) return _cachedInstructionSet;
        try { _cachedInstructionSet = DetectCpuInstructionFlags(); }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error detectando instrucciones: {ex.Message}");
            _cachedInstructionSet = "Desconocido";
        }
        return _cachedInstructionSet;
    }

    /// <summary>
    /// Detecta el conjunto de instrucciones del procesador mediante un enfoque multi-capa:
    /// 1. CPUID vía hardware intrinsics (System.Runtime.Intrinsics.X86) - el más completo.
    /// 2. API nativa GetLogicalProcessorInformationEx (ProcessorFeatures de 128 bits).
    /// 3. WMI como último respaldo.
    /// Esto garantiza que la UI muestre las instrucciones reales y no solo "x86-64".
    /// </summary>
    private string DetectCpuInstructionFlags()
    {
        var flags = new List<string>();

        // ----- Capa 1: CPUID vía intrinsics (si el JIT lo soporta) -----
        bool cpuidSucceeded = false;
        try
        {
            if (X86Base.IsSupported)
            {
                flags.AddRange(DetectCpuidFlags());
                cpuidSucceeded = flags.Count > 0;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error detectando instrucciones vía CPUID intrinsics: {ex.Message}");
        }

        // ----- Capa 2: API nativa de Windows (ProcessorFeatures) -----
        // Se ejecuta SIEMPRE para complementar; no depende del JIT ni de intrinsics.
        var nativeFlags = DetectNativeWindowsFlags();
        foreach (var f in nativeFlags)
        {
            if (!flags.Contains(f))
                flags.Add(f);
        }

        // ----- Capa 3: WMI como respaldo -----
        bool useWmi = !cpuidSucceeded && nativeFlags.Count == 0;
        if (useWmi)
        {
            _loggingService.LogWarning("CPUID y API nativa no detectaron instrucciones, usando fallback WMI");
            flags.AddRange(DetectInstructionsViaWmi());
        }

        // Asegurar x86-64 al menos (long mode es un requisito para procesos de 64 bits)
        if (!flags.Contains("x86-64") && (Environment.Is64BitOperatingSystem || Environment.Is64BitProcess))
        {
            flags.Add("x86-64");
        }
        if (flags.Contains("x86-64"))
        {
            flags.Remove("x64");
        }

        _loggingService.LogInfo($"Instrucciones CPU detectadas: {string.Join(", ", flags.Distinct())}");
        return string.Join(", ", flags.Distinct());
    }

    /// <summary>
    /// Detección completa vía CPUID usando System.Runtime.Intrinsics.X86.X86Base.CpuId.
    /// </summary>
    private List<string> DetectCpuidFlags()
    {
        var flags = new List<string>();

        // CPUID leaf 1: Feature information
        (int _, int _, int ecx1, int edx1) = X86Base.CpuId(1, 0);
        uint edx1u = (uint)edx1, ecx1u = (uint)ecx1;

        // EDX bits (legacy features)
        if ((edx1u & (1u << 23)) != 0) flags.Add("MMX");
        if ((edx1u & (1u << 25)) != 0) flags.Add("SSE");
        if ((edx1u & (1u << 26)) != 0) flags.Add("SSE2");

        // ECX bits (modern features)
        if ((ecx1u & (1u << 0)) != 0) flags.Add("SSE3");
        if ((ecx1u & (1u << 1)) != 0) flags.Add("PCLMULQDQ");
        if ((ecx1u & (1u << 9)) != 0) flags.Add("SSSE3");
        if ((ecx1u & (1u << 12)) != 0) flags.Add("FMA");
        if ((ecx1u & (1u << 13)) != 0) flags.Add("CMPXCHG16B");
        if ((ecx1u & (1u << 19)) != 0) flags.Add("SSE4.1");
        if ((ecx1u & (1u << 20)) != 0) flags.Add("SSE4.2");
        if ((ecx1u & (1u << 23)) != 0) flags.Add("POPCNT");
        if ((ecx1u & (1u << 25)) != 0) flags.Add("AES");
        if ((ecx1u & (1u << 28)) != 0) flags.Add("AVX");
        if ((ecx1u & (1u << 29)) != 0) flags.Add("F16C");
        if ((ecx1u & (1u << 30)) != 0) flags.Add("RDRAND");

        // CPUID leaf 7 subleaf 0: Extended features (EBX, ECX, EDX)
        (int _, int ebx7, int ecx7, int edx7) = X86Base.CpuId(7, 0);
        uint ebx7u = (uint)ebx7, ecx7u = (uint)ecx7, edx7u = (uint)edx7;

        // EBX
        if ((ebx7u & (1u << 3)) != 0) flags.Add("BMI1");
        if ((ebx7u & (1u << 5)) != 0) flags.Add("AVX2");
        if ((ebx7u & (1u << 8)) != 0) flags.Add("BMI2");
        if ((ebx7u & (1u << 11)) != 0) flags.Add("RTM");
        if ((ebx7u & (1u << 16)) != 0) flags.Add("AVX-512F");
        if ((ebx7u & (1u << 17)) != 0) flags.Add("AVX-512DQ");
        if ((ebx7u & (1u << 18)) != 0) flags.Add("RDSEED");
        if ((ebx7u & (1u << 19)) != 0) flags.Add("ADX");
        if ((ebx7u & (1u << 25)) != 0) flags.Add("AVX-512PF");
        if ((ebx7u & (1u << 26)) != 0) flags.Add("AVX-512ER");
        if ((ebx7u & (1u << 27)) != 0) flags.Add("AVX-512CD");
        if ((ebx7u & (1u << 28)) != 0) flags.Add("SHA");
        if ((ebx7u & (1u << 29)) != 0) flags.Add("AVX-512BW");
        if ((ebx7u & (1u << 30)) != 0) flags.Add("AVX-512VL");

        // ECX
        if ((ecx7u & (1u << 1)) != 0) flags.Add("AVX-512VBMI");
        if ((ecx7u & (1u << 6)) != 0) flags.Add("AVX-512VBMI2");
        if ((ecx7u & (1u << 10)) != 0) flags.Add("AVX-512VPOPCNTDQ");
        if ((ecx7u & (1u << 11)) != 0) flags.Add("GFNI");
        if ((ecx7u & (1u << 12)) != 0) flags.Add("VAES");
        if ((ecx7u & (1u << 13)) != 0) flags.Add("VPCLMULQDQ");
        if ((ecx7u & (1u << 14)) != 0) flags.Add("AVX-512VNNI");
        if ((ecx7u & (1u << 16)) != 0) flags.Add("AVX-512BITALG");
        if ((ecx7u & (1u << 22)) != 0) flags.Add("AMX-BF16");
        if ((ecx7u & (1u << 24)) != 0) flags.Add("AMX-TILE");
        if ((ecx7u & (1u << 25)) != 0) flags.Add("AMX-INT8");

        // EDX
        if ((edx7u & (1u << 4)) != 0) flags.Add("AVX-5124VNNIW");
        if ((edx7u & (1u << 5)) != 0) flags.Add("AVX-5124FMAPS");
        if ((edx7u & (1u << 14)) != 0) flags.Add("AVX-512VP2INTERSECT");

        // CPUID leaf 0x80000001: Extended processor features
        (int _, int _, int ecx8, int edx8) = X86Base.CpuId(unchecked((int)0x80000001), 0);
        uint ecx8u = (uint)ecx8, edx8u = (uint)edx8;

        // ECX bits
        if ((ecx8u & (1u << 5)) != 0) flags.Add("LZCNT");
        if ((ecx8u & (1u << 6)) != 0) flags.Add("SSE4A");      // AMD
        if ((ecx8u & (1u << 8)) != 0) flags.Add("PREFETCHW");
        if ((ecx8u & (1u << 9)) != 0) flags.Add("SSE5");       // AMD XOP
        if ((ecx8u & (1u << 11)) != 0) flags.Add("XOP");       // AMD
        if ((ecx8u & (1u << 12)) != 0) flags.Add("FMA4");      // AMD

        // EDX bits
        if ((edx8u & (1u << 20)) != 0) flags.Add("NX");
        if ((edx8u & (1u << 26)) != 0) flags.Add("PAGE1GB");   // AMD: 1GB pages
        if ((edx8u & (1u << 29)) != 0) flags.Add("x86-64");
        if ((edx8u & (1u << 30)) != 0) flags.Add("RDTSCP");

        return flags;
    }

    /// <summary>
    /// Detección vía API nativa de Windows GetLogicalProcessorInformationEx con
    /// RelationProcessorExtended, que expone los 128 bits de ProcessorFeatures.
    /// No depende del JIT ni de hardware intrinsics: funcional siempre en Windows.
    /// Los bits corresponden a PF_* (winnt.h): SSE=6, SSE2=10, AVX=39, etc.
    /// </summary>
    private List<string> DetectNativeWindowsFlags()
    {
        var flags = new List<string>();

        int bufferLength = 0;
        GetLogicalProcessorInformationEx(RelationProcessorExtended, IntPtr.Zero, ref bufferLength);
        if (bufferLength <= 0)
            return flags;

        IntPtr buffer = Marshal.AllocHGlobal(bufferLength);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationProcessorExtended, buffer, ref bufferLength))
                return flags;

            // Recorrer la estructura encadenada (campo Size indica el largo de cada relación)
            IntPtr ptr = buffer;
            int remaining = bufferLength;
            while (remaining >= 8)
            {
                int relationship = Marshal.ReadInt32(ptr);
                int size = Marshal.ReadInt32(ptr, 4);
                if (size <= 0)
                    break;

                if (relationship == RelationProcessorExtended)
                {
                    // Layout de PROCESSOR_RELATIONSHIP (union dentro de SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX):
                    // offset 0: Flags(1) + EfficiencyClass(1) + Reserved[20] = 22 bytes
                    // offset 22: GroupCount (WORD = 2 bytes)
                    // offset 24: GroupMask[GroupCount] (GROUP_AFFINITY: IntPtr.Size + Group(2) + Reserved[6])
                    // después: ProcessorFeatures[2] (128 bits = 16 bytes)
                    int groupCount = Marshal.ReadInt16(ptr, 8 + 22) & 0xFFFF;
                    int affinitySize = IntPtr.Size + 8;  // x64: 16, x86: 12
                    int featuresOffset = 8 + 22 + 2 + (groupCount * affinitySize);

                    if (remaining >= featuresOffset + 16)
                    {
                        ulong features0 = (ulong)Marshal.ReadInt64(ptr, featuresOffset);      // bits 0-63

                        // Bits PF_* oficiales de winnt.h para ProcessorFeatures
                        // (RelationProcessorExtended). MMX=3, SSE=6, SSE2=10, SSE3=13,
                        // SSSE3=36, SSE4.1=37, SSE4.2=38, AVX=39, AVX2=40, AVX-512F=41...
                        if ((features0 & (1UL << 3)) != 0) flags.Add("MMX");
                        if ((features0 & (1UL << 6)) != 0) flags.Add("SSE");
                        if ((features0 & (1UL << 10)) != 0) flags.Add("SSE2");
                        if ((features0 & (1UL << 13)) != 0) flags.Add("SSE3");
                        if ((features0 & (1UL << 36)) != 0) flags.Add("SSSE3");
                        if ((features0 & (1UL << 37)) != 0) flags.Add("SSE4.1");
                        if ((features0 & (1UL << 38)) != 0) flags.Add("SSE4.2");
                        if ((features0 & (1UL << 39)) != 0) flags.Add("AVX");
                        if ((features0 & (1UL << 40)) != 0) flags.Add("AVX2");
                        if ((features0 & (1UL << 41)) != 0) flags.Add("AVX-512F");
                        if ((features0 & (1UL << 42)) != 0) flags.Add("AVX-512DQ");
                        if ((features0 & (1UL << 44)) != 0) flags.Add("AVX-512BW");
                        if ((features0 & (1UL << 45)) != 0) flags.Add("AVX-512VBMI");
                        if ((features0 & (1UL << 46)) != 0) flags.Add("AVX-512VBMI2");
                        if ((features0 & (1UL << 48)) != 0) flags.Add("AVX-512IFMA");
                        if ((features0 & (1UL << 49)) != 0) flags.Add("AVX-512VPOPCNTDQ");
                        if ((features0 & (1UL << 50)) != 0) flags.Add("AVX-512CD");
                        if ((features0 & (1UL << 52)) != 0) flags.Add("AVX-512VNNI");
                        if ((features0 & (1UL << 55)) != 0) flags.Add("AVX10");
                        if ((features0 & (1UL << 57)) != 0) flags.Add("FMA");
                    }
                    break; // la relación extendida suele ser única y suficiente
                }

                ptr += size;
                remaining -= size;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error detectando instrucciones vía API nativa: {ex.Message}");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return flags;
    }

    /// <summary>
    /// Fallback: detección de instrucciones vía WMI FeatureSet (menos confiable).
    /// Solo se usa si System.Runtime.Intrinsics no está disponible.
    /// </summary>
    private List<string> DetectInstructionsViaWmi()
    {
        var flags = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["FeatureSet"] != null)
                {
                    try
                    {
                        uint featureSet = Convert.ToUInt32(obj["FeatureSet"]);
                        // Mapeo correcto de bits de FeatureSet de Win32_Processor
                        if ((featureSet & (1u << 23)) != 0) flags.Add("MMX");
                        if ((featureSet & (1u << 25)) != 0) flags.Add("SSE");
                        if ((featureSet & (1u << 26)) != 0) flags.Add("SSE2");
                        if ((featureSet & (1u << 0)) != 0) flags.Add("SSE3");
                    }
                    catch { }
                }

                int dataWidth = 0;
                if (obj["DataWidth"] != null)
                    dataWidth = Convert.ToInt32(obj["DataWidth"]);
                if (dataWidth == 64 && !flags.Contains("x86-64"))
                    flags.Add("x86-64");
            }
        }
        catch { }
        return flags;
    }

    private double GetCurrentCpuFrequency()
    {
        // 1) Preferir el contador de rendimiento "Processor Frequency": refleja la
        // frecuencia dinámica real (turbo boost), igual que el Administrador de tareas.
        try
        {
            if (_cpuFreqCounter != null)
            {
                var freq = _cpuFreqCounter.NextValue();
                if (freq > 0)
                    return freq;
            }
        }
        catch { }

        // 2) Fallback: Win32_Processor.CurrentClockSpeed (frecuencia base nominal)
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT CurrentClockSpeed FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get())
            {
                return Convert.ToDouble(obj["CurrentClockSpeed"] ?? 0);
            }
        }
        catch { }
        return 0;
    }

    private void EnsureCpuCoreCountersInitialized()
    {
        if (_cpuCoreCountersInitialized) return;
        lock (_initLock)
        {
            if (_cpuCoreCountersInitialized) return;
            EnsureInitialized();
            try
            {
                // La categoría "Processor Information" usa instancias tipo "0,0", "0,1"... (nodo NUMA, índice),
                // mientras que "Processor" usa instancias simples "0", "1", "2", ... (una por procesador lógico).
                // Usamos "Processor" con "% Processor Time" por instancia para obtener el uso por núcleo.
                var count = Environment.ProcessorCount;
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        var counter = new PerformanceCounter("Processor", "% Processor Time", i.ToString(), true);
                        counter.NextValue(); // primera llamada siempre devuelve 0
                        _cpuCoreCounters.Add(counter);
                    }
                    catch { }
                }
                _loggingService.LogInfo($"Contadores por núcleo inicializados: {_cpuCoreCounters.Count}");
                _cpuCoreCountersInitialized = true;
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"Error inicializando contadores por núcleo: {ex.Message}");
                _cpuCoreCountersInitialized = true;
            }
        }
    }

    public int GetLogicalProcessorCount()
    {
        try { return Environment.ProcessorCount; }
        catch { return 0; }
    }

    public double[] GetCpuCoreUsages()
    {
        EnsureCpuCoreCountersInitialized();
        var result = new double[_cpuCoreCounters.Count];
        for (int i = 0; i < _cpuCoreCounters.Count; i++)
        {
            try
            {
                var v = _cpuCoreCounters[i].NextValue();
                result[i] = v < 0 ? 0 : v;
            }
            catch { result[i] = 0; }
        }
        return result;
    }

    public double[] GetCpuCoreTemperatures()
    {
        EnsureLhmInitialized();
        if (_computer == null) return Array.Empty<double>();
        return ReadCpuLhmTemps(includeCores: true).CoreTemps;
    }

    public (double Temperature, double[] CoreTemperatures) GetCpuTempsSnapshot()
    {
        // Una sola pasada de LHM para temperatura del paquete y temperaturas por
        // núcleo: misma frescura que leerlas por separado, sin duplicar el Update().
        EnsureLhmInitialized();
        double temp = 0;
        double[] coreTemps = Array.Empty<double>();
        if (_computer != null)
        {
            var lhm = ReadCpuLhmTemps(includeCores: true);
            temp = lhm.Temp;
            coreTemps = lhm.CoreTemps;
            if (temp > 0 && lhm.LogName != null)
                LogCpuTempSensor(lhm.LogName, temp);
        }
        if (temp <= 0)
            temp = ReadCpuTemperatureFallbacks();
        return (temp, coreTemps);
    }

    /// <summary>
    /// Lee temperatura del paquete y (si includeCores) temperaturas por núcleo con
    /// un único hardware.Update() por CPU. Devuelve los valores crudos de LHM, sin
    /// fallbacks WMI.
    /// </summary>
    private (double Temp, string? LogName, double[] CoreTemps) ReadCpuLhmTemps(bool includeCores)
    {
        double temp = 0;
        string? tempLogName = null;
        var cores = includeCores ? new List<double>() : null;
        try
        {
            lock (_lhmLock)
            {
                foreach (var hardware in _computer!.Hardware)
                {
                    if (hardware.HardwareType != HardwareType.Cpu) continue;
                    hardware.Update();

                    var sensors = hardware.Sensors
                        .Where(s => s.SensorType == SensorType.Temperature)
                        .OrderByDescending(s => ScoreCpuTempSensor(s.Name))
                        .ToList();

                    if (cores != null)
                    {
                        // Sensores por núcleo: nombres tipo "Core #1", "Core #2", ...
                        // (solo los Core #N: excluye "Core (Tctl/Tdie)" y "Core (Tdie)")
                        foreach (var sensor in sensors
                                     .Where(s => CoreSensorRegex.IsMatch(s.Name))
                                     .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
                        {
                            if (sensor.Value is float f && f > 0 && f < 120)
                                cores.Add(f);
                        }
                    }

                    if (temp > 0) continue;

                    // Preferir el sensor que mejor representa la temperatura real:
                    // AMD: "Core (Tctl/Tdie)" > "Core (Tdie)" > "Core (Tctl)";
                    // Intel: "CPU Package" > "CPU Die" > "Core Max" > "Core (Tjmax)".
                    // 1) Primer sensor principal con lectura válida.
                    foreach (var sensor in sensors)
                    {
                        if (sensor.Value is float f && f > 0 && f < 120)
                        {
                            temp = f;
                            tempLogName = sensor.Name;
                            break;
                        }
                    }

                    // 2) Si ningún principal leyó (p. ej. Tctl/Tdie en 0), máximo de los
                    // sensores por núcleo.
                    if (temp <= 0)
                    {
                        double maxCore = 0;
                        string maxCoreName = "";
                        foreach (var sensor in sensors)
                        {
                            if (sensor.Value is float f && f > 0 && f < 120 && f > maxCore)
                            {
                                maxCore = f;
                                maxCoreName = sensor.Name;
                            }
                        }
                        if (maxCore > 0)
                        {
                            temp = maxCore;
                            tempLogName = $"máx núcleos ({maxCoreName})";
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_lhmReadErrorLogged)
            {
                _lhmReadErrorLogged = true;
                _loggingService.LogWarning($"Error leyendo temperatura por núcleo via LibreHardwareMonitor: {ex.Message}");
            }
        }
        return (temp, tempLogName, cores != null ? cores.ToArray() : Array.Empty<double>());
    }

    /// <summary>
    /// Frecuencia real actual de la CPU en MHz (contador de rendimiento).
    /// </summary>
    public double GetCpuFrequency()
    {
        EnsureInitialized();
        return GetCurrentCpuFrequency();
    }

    // =====================================================================
    // Core parking (estado de estacionamiento por núcleo)
    //
    // Windows expone el estado real en el contador de rendimiento
    // "Processor Information\Parking Status" (una instancia por procesador
    // lógico, valor 0 = activo / 1 = estacionado). Es la misma fuente que usan
    // y el Administrador de tareas. Importante: un núcleo con 0% de
    // uso NO está necesariamente estacionado — el estado viene de este contador.
    // =====================================================================

    private void EnsureCpuParkingCountersInitialized()
    {
        if (_cpuParkingInitialized || _cpuParkingUnavailable) return;
        lock (_initLock)
        {
            if (_cpuParkingInitialized || _cpuParkingUnavailable) return;
            try
            {
                var category = new PerformanceCounterCategory("Processor Information");
                var instanceMap = new Dictionary<int, string>();
                foreach (var inst in category.GetInstanceNames())
                {
                    // Instancias con formato "0,N" (grupo NUMA, índice de procesador lógico)
                    var parts = inst.Split(',');
                    if (parts.Length == 2 && int.TryParse(parts[1].Trim(), out var idx))
                        instanceMap[idx] = inst;
                }

                var count = Environment.ProcessorCount;
                for (int i = 0; i < count; i++)
                {
                    if (!instanceMap.TryGetValue(i, out var inst)) continue;
                    try
                    {
                        var counter = new PerformanceCounter("Processor Information", "Parking Status", inst, true);
                        counter.NextValue(); // primera llamada devuelve 0
                        _cpuParkingCounters.Add(counter);
                    }
                    catch { }
                }

                if (_cpuParkingCounters.Count == 0)
                {
                    _cpuParkingUnavailable = true;
                    _loggingService.LogWarning("Contador de parking por núcleo no disponible en este sistema");
                }
                else
                {
                    _cpuParkingInitialized = true;
                    _loggingService.LogInfo($"Contadores de parking por núcleo inicializados: {_cpuParkingCounters.Count}");
                }
            }
            catch (Exception ex)
            {
                _cpuParkingUnavailable = true;
                _loggingService.LogWarning($"Parking por núcleo no disponible: {ex.Message}");
            }
        }
    }

    public bool[]? GetCpuCoreParkedStatus()
    {
        EnsureCpuParkingCountersInitialized();
        if (_cpuParkingCounters.Count == 0) return null;

        var result = new bool[_cpuParkingCounters.Count];
        for (int i = 0; i < _cpuParkingCounters.Count; i++)
        {
            try { result[i] = _cpuParkingCounters[i].NextValue() > 0.5; }
            catch { }
        }
        return result;
    }

    // =====================================================================
    // Temperatura CPU (fuente principal: LibreHardwareMonitor)
    //
    // LibreHardwareMonitor lee la temperatura directo del hardware (MSR/SMU
    // vía su driver WinRing0), sin depender de aplicaciones externas como MSI
    // Afterburner. El driver solo necesita elevación para cargar, y esta app
    // corre con requireAdministrator, así que funciona de forma autónoma en el
    // instalable. En Ryzen 7000 el sensor clave es "Core (Tctl/Tdie)".
    //
    // Fallback: WMI MSAcpi_ThermalZoneTemperature con timeout estricto. Funciona
    // en portátiles y algunos desktops; se ejecuta en Task con Wait(2000) para
    // que nunca pueda colgarse.
    // =====================================================================

    private readonly Dictionary<string, (double Temp, DateTime Checked)> _cpuTempCache = new();
    private readonly object _cpuTempLock = new();
    private bool _cpuTempWmiFailed;

    // ===== Potencia CPU (watts): sensor de potencia de LibreHardwareMonitor =====
    private readonly Dictionary<string, (double Power, DateTime Checked)> _cpuPowerCache = new();
    private readonly object _cpuPowerLock = new();
    private bool _cpuPowerReadErrorLogged;

    // ===== LibreHardwareMonitor (acceso serializado: no es thread-safe) =====
    private Computer? _computer;
    private readonly object _lhmLock = new();
    private bool _lhmFailed;
    private bool _lhmReadErrorLogged;
    private DateTime _lastLhmAttempt = DateTime.MinValue;
    private bool _cpuPowerSensorAbsent;

    private void EnsureLhmInitialized()
    {
        // Si el driver no pudo cargar (ej. en ese momento no estaba listo o hubo un
        // conflicto transitorio), se reintenta cada 10 s en vez de rendirse para
        // siempre: en PCs variadas el servicio del driver puede tardar en iniciar.
        if (_computer != null) return;
        if (_lhmFailed && (DateTime.Now - _lastLhmAttempt).TotalSeconds < 10) return;
        lock (_lhmLock)
        {
            if (_computer != null) return;
            if (_lhmFailed && (DateTime.Now - _lastLhmAttempt).TotalSeconds < 10) return;
            _lastLhmAttempt = DateTime.Now;
            try
            {
                var computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMotherboardEnabled = false,
                    IsMemoryEnabled = false,
                    IsStorageEnabled = false,
                    IsControllerEnabled = false
                };
                computer.Open();
                _computer = computer;
                _lhmFailed = false;
                _loggingService.LogInfo("LibreHardwareMonitor inicializado (CPU + GPU)");
            }
            catch (Exception ex)
            {
                _lhmFailed = true;
                _loggingService.LogWarning($"LibreHardwareMonitor no disponible: {ex.Message}");
            }
        }
    }

    public double GetCpuPower()
    {
        lock (_cpuPowerLock)
        {
            if (_cpuPowerCache.TryGetValue("cpu", out var cached) &&
                (DateTime.Now - cached.Checked).TotalSeconds < 5)
                return cached.Power;
        }

        double power = GetCpuPowerViaLhm();

        lock (_cpuPowerLock)
        {
            // No cachear 0: si la lectura falló (SMU ocupado, sensor en 0), el próximo
            // consumidor vuelve a intentar en vez de recibir 0 W durante 5 s.
            if (power > 0)
                _cpuPowerCache["cpu"] = (power, DateTime.Now);
        }

        return power;
    }

    private double GetCpuPowerViaLhm()
    {
        EnsureLhmInitialized();
        if (_computer == null) return 0;
        if (_cpuPowerSensorAbsent) return 0;
        try
        {
            lock (_lhmLock)
            {
                var (power, hasSensor) = ReadCpuPowerSensor(_computer);
                if (power > 0) return power;

                // El hardware no expone ningún sensor de potencia: no tiene sentido
                // reintentar (ni actualizar LHM en cada tick del overlay).
                if (!hasSensor)
                {
                    _cpuPowerSensorAbsent = true;
                    return 0;
                }

                // En AMD el sensor de potencia viene del SMU, que durante o justo
                // después de una carga pesada (test de estabilidad) puede estar
                // ocupado y devolver 0 momentáneamente. Reintentar una vez tras un
                // breve respiro antes de declarar que no hay lectura.
                Thread.Sleep(120);
                power = ReadCpuPowerSensor(_computer).Power;
                if (power > 0) return power;
            }
        }
        catch (Exception ex)
        {
            if (!_cpuPowerReadErrorLogged)
            {
                _cpuPowerReadErrorLogged = true;
                _loggingService.LogWarning($"Error leyendo potencia CPU via LibreHardwareMonitor: {ex.Message}");
            }
        }
        return 0;
    }

    /// <summary>
    /// Lee el sensor de potencia del CPU de LHM, prefiriendo el que mejor representa
    /// el consumo total del CPU: "CPU Package Power" > "Package Power" > "CPU Power".
    /// Devuelve 0 si ningún sensor reporta un valor válido, y si el CPU expone al
    /// menos un sensor de potencia.
    /// </summary>
    private (double Power, bool HasSensor) ReadCpuPowerSensor(Computer computer)
    {
        bool hasSensor = false;
        foreach (var hardware in computer.Hardware)
        {
            if (hardware.HardwareType != HardwareType.Cpu) continue;
            hardware.Update();

            var sensors = hardware.Sensors
                .Where(s => s.SensorType == SensorType.Power)
                .OrderByDescending(s => ScoreCpuPowerSensor(s.Name))
                .ToList();
            if (sensors.Count > 0) hasSensor = true;

            foreach (var sensor in sensors)
            {
                if (sensor.Value is float f && f > 0 && f < 2000)
                    return (f, true);
            }
        }
        return (0, hasSensor);
    }

    private static int ScoreCpuPowerSensor(string sensorName)
    {
        var n = sensorName.ToLowerInvariant();
        if (n.Contains("package") && n.Contains("power")) return 100;  // CPU Package Power
        if (n.Contains("package")) return 80;                            // Package
        if (n.Contains("power") && n.Contains("cpu")) return 70;        // CPU Power
        if (n.Contains("power")) return 60;                              // Core Power / SMU
        return 0;
    }

    public double GetCpuTemperature()
    {
        lock (_cpuTempLock)
        {
            if (_cpuTempCache.TryGetValue("cpu", out var cached) &&
                (DateTime.Now - cached.Checked).TotalSeconds < 5)
                return cached.Temp;
        }

        var temp = ReadCpuTemperatureCore();

        lock (_cpuTempLock)
            _cpuTempCache["cpu"] = (temp, DateTime.Now);

        return temp;
    }

    public double GetCpuTemperatureFresh()
    {
        // Caché mínima de 1 s: varias llamadas en el mismo tick (página + hilo de
        // monitoreo) comparten la lectura sin repetir el acceso a LHM/WMI.
        lock (_cpuTempLock)
        {
            if (_cpuTempCache.TryGetValue("cpu-fresh", out var cached) &&
                (DateTime.Now - cached.Checked).TotalSeconds < 1)
                return cached.Temp;
        }

        var temp = ReadCpuTemperatureCore();

        lock (_cpuTempLock)
            _cpuTempCache["cpu-fresh"] = (temp, DateTime.Now);

        return temp;
    }

    private double ReadCpuTemperatureCore()
    {
        double temp = GetCpuTemperatureViaLhm();
        if (temp <= 0)
            temp = ReadCpuTemperatureFallbacks();
        return temp;
    }

    private double ReadCpuTemperatureFallbacks()
    {
        double temp = GetCpuTemperatureViaAcpi();
        if (temp <= 0)
            temp = ReadPerfThermalZoneTemperature();
        if (temp <= 0)
            temp = ReadTemperatureProbe();
        return temp;
    }

    private double GetCpuTemperatureViaLhm()
    {
        EnsureLhmInitialized();
        if (_computer == null) return 0;
        var lhm = ReadCpuLhmTemps(includeCores: false);
        if (lhm.Temp > 0 && lhm.LogName != null)
            LogCpuTempSensor(lhm.LogName, lhm.Temp);
        return lhm.Temp;
    }

    private string? _lastCpuTempSensorName;

    // Log solo cuando aparece el sensor o cambia el que alimenta la temperatura
    // (la causa de saltos entre fuentes); no repite la misma lectura cada 30 s.
    private void LogCpuTempSensor(string sensorName, double value)
    {
        if (_lastCpuTempSensorName == sensorName) return;
        _lastCpuTempSensorName = sensorName;
        _loggingService.LogInfo($"Temp CPU vía {sensorName} = {value:F1} °C");
    }

    private static int ScoreCpuTempSensor(string sensorName)
    {
        var n = sensorName.ToLowerInvariant();
        if (n.Contains("tctl") && n.Contains("tdie")) return 100;   // AMD Zen: Tctl/Tdie
        if (n.Contains("package")) return 90;                        // Intel: CPU Package
        if (n.Contains("tdie") || n.Contains("die")) return 80;     // AMD die real / Intel "CPU Die"
        if (n.Contains("tctl")) return 70;                           // AMD Zen: Tctl
        if (n.Contains("core max")) return 65;                       // Intel moderno (Alder Lake+)
        if (n.Contains("average")) return 60;                        // Core Average
        if (n.Contains("tjmax")) return 50;                          // Intel viejo
        return 0;
    }

    private double GetCpuTemperatureViaAcpi()
    {
        // Si ya falló WMI antes, no reintentar para evitar lag
        if (_cpuTempWmiFailed)
            return 0;

        try
        {
            var task = Task.Run(() =>
            {
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
                foreach (ManagementObject obj in searcher.Get())
                {
                    var rawTemp = Convert.ToUInt32(obj["CurrentTemperature"] ?? 0);
                    // Valor en décimas de Kelvin: (rawTemp / 10) - 273.15
                    var temp = (rawTemp / 10.0) - 273.15;
                    if (temp > 0 && temp < 120)
                        return temp;
                }
                return 0.0;
            });

            // Timeout estricto: MSAcpi puede colgarse en muchos sistemas
            if (task.Wait(TimeSpan.FromSeconds(2)))
                return task.Result;
        }
        catch (Exception ex)
        {
            if (!_cpuTempWmiFailed)
            {
                _cpuTempWmiFailed = true;
                _loggingService.LogWarning($"Temperatura CPU via WMI ACPI no disponible: {ex.Message}");
            }
        }
        return 0;
    }

    // =====================================================================
    // Fallbacks adicionales de temperatura (para PCs variadas con Windows)
    //
    // 1) Win32_PerfFormattedData_Counters_ThermalZoneInformation: la zona
    // térmica ACPI expuesta como contador de rendimiento (Temperature en
    // décimas de Kelvin). Funciona en algunos equipos donde MSAcpi falla.
    // 2) Win32_TemperatureProbe: sonda térmica del hardware (CurrentReading en
    // décimas de Kelvin). Rara vez está poblada, pero existe en equipos con
    // drivers de monitoreo.
    // Ambas se validan con rangos de cordura (0-120 °C) para descartar lecturas
    // basura o en unidades distintas. Son compartidas entre CPU y GPU.
    // =====================================================================
    private bool _perfThermalFailed;
    private bool _probeFailed;

    private static double QueryPerfThermalZoneTemperature()
    {
        double best = 0;
        using var searcher = new ManagementObjectSearcher(
            "SELECT Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");
        foreach (ManagementObject obj in searcher.Get())
        {
            if (obj["Temperature"] == null) continue;
            var t = (Convert.ToUInt32(obj["Temperature"]) / 10.0) - 273.15;
            if (t > 0 && t < 120 && t > best) best = t;
        }
        return best;
    }

    private static double QueryTemperatureProbe()
    {
        double best = 0;
        using var searcher = new ManagementObjectSearcher(
            "SELECT CurrentReading FROM Win32_TemperatureProbe");
        foreach (ManagementObject obj in searcher.Get())
        {
            if (obj["CurrentReading"] == null) continue;
            var t = (Convert.ToUInt32(obj["CurrentReading"]) / 10.0) - 273.15;
            if (t > 0 && t < 120 && t > best) best = t;
        }
        return best;
    }

    private double ReadPerfThermalZoneTemperature()
    {
        if (_perfThermalFailed) return 0;
        try
        {
            // Timeout estricto: algunas consultas WMI pueden colgarse en ciertos
            // equipos (igual que MSAcpi). Se ejecuta en Task con Wait(2s) para
            // que nunca bloquee el timer de monitoreo.
            var task = Task.Run(QueryPerfThermalZoneTemperature);
            return task.Wait(TimeSpan.FromSeconds(2)) ? task.Result : 0;
        }
        catch (Exception ex)
        {
            _perfThermalFailed = true;
            _loggingService.LogWarning($"Zona térmica (contador de rendimiento) no disponible: {ex.Message}");
            return 0;
        }
    }

    private double ReadTemperatureProbe()
    {
        if (_probeFailed) return 0;
        try
        {
            var task = Task.Run(QueryTemperatureProbe);
            return task.Wait(TimeSpan.FromSeconds(2)) ? task.Result : 0;
        }
        catch (Exception ex)
        {
            _probeFailed = true;
            _loggingService.LogWarning($"Win32_TemperatureProbe no disponible: {ex.Message}");
            return 0;
        }
    }

    // =====================================================================
    // Temperatura de GPU estilo Administrador de tareas (D3DKMT)
    // Task Manager lee la temperatura vía D3DKMTQueryAdapterInfo con
    // KMTQAITYPE_ADAPTERPERFDATA (62), cuya salida D3DKMT_ADAPTER_PERFDATA
    // incluye Temperature en décimas de °C (la misma fuente térmica que
    // nvidia-smi). El adaptador se abre desde el HDC de la pantalla
    // (D3DKMTOpenAdapterFromHdc) y el nombre de la GPU se obtiene con
    // EnumDisplayDevices, sin COM.
    // OJO: D3DKMT_HANDLE es UINT (32 bits), NO un puntero (d3dukmdt.h).
    // =====================================================================
    private const uint KMTQAITYPE_ADAPTERPERFDATA = 62;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_OPENADAPTERFROMHDC
    {
        public IntPtr hDc;              // D3DKMT_PTR(HDC)
        public uint hAdapter;           // D3DKMT_HANDLE = UINT
        public Luid AdapterLuid;        // out (el kernel lo escribe: mantener el layout completo)
        public uint VidPnSourceId;      // out
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_CLOSEADAPTER
    {
        public uint hAdapter;           // D3DKMT_HANDLE = UINT
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_QUERYADAPTERINFO
    {
        public uint hAdapter;           // D3DKMT_HANDLE = UINT
        public uint Type;               // KMTQUERYADAPTERINFOTYPE
        public IntPtr pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    // D3DKMT_ADAPTER_PERFDATA (d3dkmthk.h): Temperature en décimas de °C
    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTER_PERFDATA
    {
        public uint PhysicalAdapterIndex;   // in
        public ulong MemoryFrequency;       // out
        public ulong MaxMemoryFrequency;    // out
        public ulong MaxMemoryFrequencyOC;  // out
        public ulong MemoryBandwidth;       // out
        public ulong PCIEBandwidth;         // out
        public uint FanRPM;                 // out
        public uint Power;                  // out: décimas de %
        public uint Temperature;            // out: décimas de °C
        public byte PowerStateOverride;     // out
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDC(string lpszDriver, string lpszDevice, string? lpszOutput, IntPtr lpInitData);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int D3DKMTOpenAdapterFromHdc(ref D3DKMT_OPENADAPTERFROMHDC pData);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER pData);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO pData);

    private readonly Dictionary<string, (double Temp, DateTime Checked, string? Source, TimeSpan Ttl)> _gpuTempCache = new();
    private readonly object _gpuTempLock = new();
    private bool _gpuTempWmiFailed;
    private bool _gpuTempD3dFailed;

    private double GetGpuTemperature(string gpuName)
    {
        var key = NormalizeName(gpuName);
        if (key.Length == 0) return 0;

        // Caché POR GPU con TTL por fuente: D3DKMT/LHM son lecturas nativas
        // baratas (1.2s ≈ el tick del monitor, como el Administrador de tareas);
        // nvidia-smi spawnea un proceso (5s). Si la consulta de una GPU falla
        // (ej. iGPU AMD sin display), no bloquea a la otra GPU.
        lock (_gpuTempLock)
        {
            if (_gpuTempCache.TryGetValue(key, out var cached) &&
                (DateTime.Now - cached.Checked).TotalSeconds < cached.Ttl.TotalSeconds)
                return cached.Temp;
        }

        var (temp, source) = QueryGpuTemperature(gpuName);
        var ttl = source != null && source.StartsWith("nvidia-smi", StringComparison.Ordinal)
            ? TimeSpan.FromSeconds(5)
            : TimeSpan.FromSeconds(1.2);

        lock (_gpuTempLock)
        {
            _gpuTempCache[key] = (temp, DateTime.Now, source, ttl);

            // Loguear el DISPOSITIVO del que salió el dato, solo cuando cambia
            // (cada 5s sería spam). Si la fuente cambia (p. ej. LHM deja de tener
            // la GPU y cae a D3DKMT), queda registrado — imposible de confundir
            // con la temperatura de la OTRA GPU.
            _gpuTempSource ??= new Dictionary<string, string>(StringComparer.Ordinal);
            var shown = source is { Length: > 0 } s ? s : "sin sensor";
            if (!_gpuTempSource.TryGetValue(key, out var prev) || prev != shown)
            {
                _gpuTempSource[key] = shown;
                _loggingService.LogInfo($"Temp GPU [{gpuName.Trim()}] = {temp:F0}°C vía {shown}");
            }
        }

        return temp;
    }

    private Dictionary<string, string>? _gpuTempSource;

    // ===== Temperatura GPU pública (para bandeja/UI sin la consulta completa de GetGpuInfo) =====
    private readonly List<string> _gpuNames = new();
    private bool _gpuNamesLoaded;

    public double GetGpuTemperature()
    {
        try
        {
            // Resolver los nombres de GPU una sola vez (Win32_VideoController)
            lock (_initLock)
            {
                if (!_gpuNamesLoaded)
                {
                    try
                    {
                        using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
                        foreach (ManagementObject obj in searcher.Get())
                        {
                            var n = obj["Name"]?.ToString()?.Trim();
                            if (!string.IsNullOrEmpty(n) && !_gpuNames.Contains(n))
                                _gpuNames.Add(n);
                        }
                    }
                    catch { }
                    if (_gpuNames.Count == 0)
                        _gpuNames.Add("GPU");
                    _gpuNamesLoaded = true;
                }
            }

            // Devolver la temperatura de la primera GPU con sensor disponible
            foreach (var name in _gpuNames)
            {
                var t = GetGpuTemperature(name);
                if (t > 0)
                    return t;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error obteniendo temperatura GPU para la bandeja: {ex.Message}");
        }
        return 0;
    }

    // ===== Potencia y reloj GPU (para el overlay de métricas) =====

    /// <summary>
    /// Consumo actual de la GPU en watts (sensor de potencia de LHM, con prioridad
    /// a "GPU Package Power"). Devuelve 0 si el hardware no expone el sensor.
    /// </summary>
    public double GetGpuPower()
    {
        try
        {
            return ReadGpuSensor(SensorType.Power, ScoreGpuPowerSensor);
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error obteniendo potencia GPU: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Frecuencia de núcleo actual de la GPU en MHz (sensor de reloj de LHM,
    /// con prioridad a "GPU Core"). Devuelve 0 si el hardware no expone el sensor.
    /// </summary>
    public double GetGpuClockMHz()
    {
        try
        {
            return ReadGpuSensor(SensorType.Clock, ScoreGpuClockSensor);
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error obteniendo reloj GPU: {ex.Message}");
            return 0;
        }
    }

    public (double PowerWatts, double ClockMHz) GetGpuPowerAndClockMHz()
    {
        // Una sola pasada de LHM para potencia y reloj: misma frescura que leerlos
        // por separado, sin actualizar cada GPU dos veces en el mismo tick.
        try
        {
            EnsureLhmInitialized();
            if (_computer == null) return (0, 0);
            lock (_lhmLock)
            {
                double power = 0, clock = 0;
                var gpus = _computer.Hardware
                    .Where(h => h.HardwareType == HardwareType.GpuNvidia ||
                                h.HardwareType == HardwareType.GpuAmd ||
                                h.HardwareType == HardwareType.GpuIntel)
                    .ToList();

                foreach (var gpu in gpus)
                {
                    try { gpu.Update(); } catch { continue; }
                    foreach (var sub in gpu.SubHardware)
                    {
                        try { sub.Update(); } catch { }
                        if (power <= 0) power = ReadBestGpuSensor(sub, SensorType.Power, ScoreGpuPowerSensor);
                        if (clock <= 0) clock = ReadBestGpuSensor(sub, SensorType.Clock, ScoreGpuClockSensor);
                    }
                    if (power <= 0) power = ReadBestGpuSensor(gpu, SensorType.Power, ScoreGpuPowerSensor);
                    if (clock <= 0) clock = ReadBestGpuSensor(gpu, SensorType.Clock, ScoreGpuClockSensor);
                }
                return (power, clock);
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error obteniendo sensores GPU: {ex.Message}");
            return (0, 0);
        }
    }

    /// <summary>
    /// Lee el mejor sensor del tipo pedido de la primera GPU con lectura válida
    /// (incluye los sub-hardware de la GPU, donde viven los sensores en algunas).
    /// </summary>
    private double ReadGpuSensor(SensorType type, Func<string, int> score)
    {
        EnsureLhmInitialized();
        if (_computer == null) return 0;
        lock (_lhmLock)
        {
            var gpus = _computer.Hardware
                .Where(h => h.HardwareType == HardwareType.GpuNvidia ||
                            h.HardwareType == HardwareType.GpuAmd ||
                            h.HardwareType == HardwareType.GpuIntel)
                .ToList();

            foreach (var gpu in gpus)
            {
                try { gpu.Update(); } catch { continue; }
                foreach (var sub in gpu.SubHardware)
                {
                    try { sub.Update(); } catch { }
                    var v = ReadBestGpuSensor(sub, type, score);
                    if (v > 0) return v;
                }
                var v2 = ReadBestGpuSensor(gpu, type, score);
                if (v2 > 0) return v2;
            }
        }
        return 0;
    }

    private static double ReadBestGpuSensor(IHardware hw, SensorType type, Func<string, int> score)
    {
        var sensors = hw.Sensors
            .Where(s => s.SensorType == type)
            .OrderByDescending(s => score(s.Name))
            .ToList();
        foreach (var sensor in sensors)
        {
            if (sensor.Value is float f && f > 0 && f < 10000)
                return f;
        }
        return 0;
    }

    private static int ScoreGpuPowerSensor(string sensorName)
    {
        var n = sensorName.ToLowerInvariant();
        if (n.Contains("package")) return 100;                 // GPU Package Power
        if (n.Contains("gpu") && n.Contains("power")) return 90;
        if (n.Contains("core") && n.Contains("power")) return 80;
        if (n.Contains("power")) return 70;
        return 0;
    }

    private static int ScoreGpuClockSensor(string sensorName)
    {
        var n = sensorName.ToLowerInvariant();
        if (n.Contains("gpu core")) return 100;                // GPU Core
        if (n.Contains("core clock")) return 95;
        if (n.Contains("core")) return 90;
        if (n.Contains("gpu") && n.Contains("clock")) return 85;
        if (n.Contains("gpu")) return 80;
        return 0;
    }

    /// <returns>(Temperatura, origen: dispositivo/sensor real del que salió el dato)</returns>
    private (double Temp, string? Source) QueryGpuTemperature(string gpuName)
    {
        var gpuNameLower = gpuName.ToLowerInvariant();

        // 1) D3DKMTQueryAdapterInfo (KMTQAITYPE_ADAPTERPERFDATA): la MISMA fuente
        // que usa el Administrador de tareas de Windows (WDDM 2.4+) — la
        // referencia con la que el usuario compara. Se actualiza cada segundo y
        // es estrictamente por adaptador (solo el que coincide por nombre).
        var (d3dTemp, d3dSrc) = GetGpuTemperatureViaD3D(gpuName);
        if (d3dTemp > 0)
            return (d3dTemp, d3dSrc);

        // 2) LibreHardwareMonitor: sensor directo de la GPU pedida (match por
        // nombre). NUNCA acepta la otra GPU: si LHM solo ve una GPU y NO es la
        // pedida, se devuelve 0 y se sigue (antes, con 1 GPU visible en LHM, la
        // dGPU le prestaba su temperatura a la iGPU o viceversa).
        var (lhmTemp, lhmSrc) = GetGpuTemperatureViaLhm(gpuName);
        if (lhmTemp > 0)
            return (lhmTemp, lhmSrc);

        // 3) Fallback nvidia-smi: solo si hay UNA sola GPU NVIDIA en el sistema
        // (si hay varias, la línea 0 puede ser la otra y el dato sería de otro
        // dispositivo).
        if (gpuNameLower.Contains("nvidia") || gpuNameLower.Contains("geforce") || gpuNameLower.Contains("rtx") || gpuNameLower.Contains("gtx") || gpuNameLower.Contains("quadro"))
        {
            if (CountNvidiaAdapters() <= 1)
            {
                var nTemp = GetGpuTemperatureViaNvidiaSmi();
                if (nTemp > 0)
                    return (nTemp, "nvidia-smi");
            }
            else
            {
                return (0, $"nvidia-smi omitido: {CountNvidiaAdapters()} NVIDIA en el sistema");
            }
        }

        // 4) Las zonas térmicas (WMI MSAcpi_ThermalZoneTemperature, contadores de
        // rendimiento y sondas) miden la PLACA o el CPU, NO la GPU pedida:
        // mostrarlas como "temperatura de GPU" mostraba un dato de otro
        // dispositivo. Sin sensor real de esta GPU → 0 (la UI no muestra nada).
        return (0, null);
    }

    private int? _nvidiaAdapterCount;

    /// <summary>Cantidad de adaptadores NVIDIA (Win32_VideoController, consultado una vez).</summary>
    private int CountNvidiaAdapters()
    {
        if (_nvidiaAdapterCount.HasValue)
            return _nvidiaAdapterCount.Value;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
            var count = 0;
            foreach (ManagementObject obj in searcher.Get())
            {
                var n = obj["Name"]?.ToString()?.ToLowerInvariant() ?? "";
                if (n.Contains("nvidia") || n.Contains("geforce") || n.Contains("quadro"))
                    count++;
            }
            _nvidiaAdapterCount = count;
        }
        catch { _nvidiaAdapterCount = 1; }
        return _nvidiaAdapterCount.Value;
    }

    /// <returns>(Temperatura, "LHM[nombre del hardware/sensor]"); el fallback de GPU única SOLO si corresponde a la pedida.</returns>
    private (double Temp, string? Source) GetGpuTemperatureViaLhm(string gpuName)
    {
        EnsureLhmInitialized();
        if (_computer == null) return (0, null);
        try
        {
            var normalized = NormalizeName(gpuName);
            if (normalized.Length == 0) return (0, null);

            lock (_lhmLock)
            {
                foreach (var hardware in _computer.Hardware)
                {
                    if (hardware.HardwareType != HardwareType.GpuNvidia &&
                        hardware.HardwareType != HardwareType.GpuAmd &&
                        hardware.HardwareType != HardwareType.GpuIntel)
                        continue;

                    var hwNorm = NormalizeName(hardware.Name);
                    if (hwNorm.Length == 0) continue;
                    if (!IsSameGpuName(normalized, hwNorm))
                        continue;

                    hardware.Update();

                    // Preferir el sensor "GPU Core" (el que muestra el Administrador
                    // de tareas); Hot Spot y Memory Junction quedan como respaldo.
                    var sensors = hardware.Sensors
                        .Where(s => s.SensorType == SensorType.Temperature)
                        .OrderByDescending(s => ScoreGpuTempSensor(s.Name))
                        .ToList();

                    foreach (var sensor in sensors)
                    {
                        if (sensor.Value is float f && f > 0 && f < 120)
                            return (f, $"LHM[{hardware.Name}/{sensor.Name}]");
                    }
                }

                // Último recurso dentro de LHM: si hay UNA sola GPU en LHM debe ser
                // la pedida (mismo nombre tolerante); si no lo es, es la OTRA GPU y
                // NO se usa — antes la dGPU le prestaba su temperatura a la iGPU.
                var gpus = _computer.Hardware
                    .Where(h => h.HardwareType == HardwareType.GpuNvidia ||
                                h.HardwareType == HardwareType.GpuAmd ||
                                h.HardwareType == HardwareType.GpuIntel)
                    .ToList();
                if (gpus.Count == 1 && IsSameGpuName(normalized, NormalizeName(gpus[0].Name)))
                {
                    gpus[0].Update();
                    foreach (var sensor in gpus[0].Sensors
                                 .Where(s => s.SensorType == SensorType.Temperature)
                                 .OrderByDescending(s => ScoreGpuTempSensor(s.Name)))
                    {
                        if (sensor.Value is float f && f > 0 && f < 120)
                            return (f, $"LHM[{gpus[0].Name}/{sensor.Name}]");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_lhmReadErrorLogged)
            {
                _lhmReadErrorLogged = true;
                _loggingService.LogWarning($"Error leyendo temperatura GPU via LibreHardwareMonitor: {ex.Message}");
            }
        }
        return (0, null);
    }

    private static int ScoreGpuTempSensor(string sensorName)
    {
        var n = sensorName.ToLowerInvariant();
        if (n.Contains("core")) return 100;
        if (n.Contains("gpu")) return 90;
        if (n.Contains("hot spot") || n.Contains("hotspot")) return 80;
        if (n.Contains("memory junction") || n.Contains("mem")) return 70;
        return 0;
    }

    /// <returns>(Temperatura, "D3DKMT[nombre del adaptador de pantalla]")</returns>
    private (double Temp, string? Source) GetGpuTemperatureViaD3D(string gpuName)
    {
        try
        {
            var normalized = NormalizeName(gpuName);
            if (normalized.Length == 0) return (0, null);

            // Enumerar dispositivos de pantalla: el DeviceString coincide con el
            // nombre WMI de la GPU .
            // Nota: solo aparecen las GPUs que manejan al menos un display;
            // una dGPU sin display conectado cae a los fallbacks (nvidia-smi).
            for (uint i = 0; ; i++)
            {
                var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevices(null, i, ref dd, 0))
                    break;

                var deviceNorm = NormalizeName(dd.DeviceString);
                if (deviceNorm.Length > 0 && IsSameGpuName(normalized, deviceNorm))
                {
                    var temp = QueryAdapterTemperatureViaHdc(dd.DeviceName);
                    if (temp > 0)
                        return (temp, $"D3DKMT[{dd.DeviceString.Trim()}]");
                }
            }
        }
        catch (Exception ex)
        {
            // Solo loguear una vez para evitar spam
            if (!_gpuTempD3dFailed)
            {
                _gpuTempD3dFailed = true;
                _loggingService.LogWarning($"Error obteniendo temperatura GPU vía D3DKMT: {ex.Message}");
            }
        }
        return (0, null);
    }

    private static double QueryAdapterTemperatureViaHdc(string deviceName)
    {
        IntPtr hdc = CreateDC("DISPLAY", deviceName, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero)
            return 0;
        try
        {
            var open = new D3DKMT_OPENADAPTERFROMHDC { hDc = hdc, hAdapter = 0 };
            if (D3DKMTOpenAdapterFromHdc(ref open) != 0 || open.hAdapter == 0)
                return 0;
            try
            {
                // D3DKMT_ADAPTER_PERFDATA: temperatura (y clocks/fan/consumo) en décimas
                int size = Marshal.SizeOf<D3DKMT_ADAPTER_PERFDATA>();
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    for (int b = 0; b < size; b++)
                        Marshal.WriteByte(buffer, b, 0); // PhysicalAdapterIndex = 0

                    var query = new D3DKMT_QUERYADAPTERINFO
                    {
                        hAdapter = open.hAdapter,
                        Type = KMTQAITYPE_ADAPTERPERFDATA,
                        pPrivateDriverData = buffer,
                        PrivateDriverDataSize = (uint)size
                    };

                    if (D3DKMTQueryAdapterInfo(ref query) == 0)
                    {
                        var perf = Marshal.PtrToStructure<D3DKMT_ADAPTER_PERFDATA>(buffer);
                        // Rango de cordura: 0 °C a 200 °C
                        if (perf.Temperature > 0 && perf.Temperature < 2000)
                            return perf.Temperature / 10.0;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                var close = new D3DKMT_CLOSEADAPTER { hAdapter = open.hAdapter };
                D3DKMTCloseAdapter(ref close);
            }
        }
        finally
        {
            DeleteDC(hdc);
        }
        return 0;
    }

    private static string NormalizeName(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var chars = s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return new string(chars);
    }

    /// <summary>
    /// Match tolerante de nombres de GPU entre fuentes. Además del substring
    /// normalizado mutuo, acepta prefijo común cuando UNO de los nombres es el
    /// genérico de WMI para iGPU: "AMD Radeon(TM) Graphics" (WMI) vs
    /// "AMD Radeon 780M" (LibreHardwareMonitor) no se contienen entre sí, pero
    /// comparten el prefijo "amdradeon" y el genérico trae el marcador
    /// "(TM) Graphics". El requisito de marcador genérico evita confundir dos
    /// dedicadas parecidas (RTX 4060 Ti vs RTX 3060 comparten prefijo).
    /// </summary>
    private static bool IsSameGpuName(string normA, string normB)
    {
        if (normA.Length == 0 || normB.Length == 0) return false;
        if (normA.Contains(normB, StringComparison.Ordinal) ||
            normB.Contains(normA, StringComparison.Ordinal))
            return true;

        bool genericA = normA.Contains("graphics", StringComparison.Ordinal) || normA.Contains("tm", StringComparison.Ordinal);
        bool genericB = normB.Contains("graphics", StringComparison.Ordinal) || normB.Contains("tm", StringComparison.Ordinal);
        if (!genericA && !genericB) return false;

        int common = 0;
        int max = Math.Min(normA.Length, normB.Length);
        while (common < max && normA[common] == normB[common]) common++;
        return common >= 8; // "amdradeon" = 9 caracteres
    }

    private double GetGpuTemperatureViaNvidiaSmi()
    {
        // nvidia-smi suele estar en el System32 real (lo instala el driver).
        // Como la app es x86, se resuelve vía Sysnative; si no, se usa PATH.
        string exePath = "nvidia-smi";
        try
        {
            var candidate = Path.Combine(RepairService.NativeSystemDirectory, "nvidia-smi.exe");
            if (File.Exists(candidate))
                exePath = candidate;
        }
        catch { }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--query-gpu=temperature.gpu --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process != null)
            {
                var output = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit(3000);
                if (double.TryParse(output, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var temp))
                    return temp;
            }
        }
        catch (Exception ex)
        {
            // Solo loguear una vez para evitar spam
            if (!_gpuTempWmiFailed)
            {
                _loggingService.LogWarning($"Error obteniendo temperatura GPU via nvidia-smi: {ex.Message}");
                _gpuTempWmiFailed = true;
            }
        }
        return 0;
    }

    /// <summary>
    /// VRAM total vía nvidia-smi (memory.total en MB) para GPUs NVIDIA.
    /// Win32_VideoController.AdapterRAM es un UInt32 y con GPUs de más de 4 GB
    /// devuelve 0 o valores truncados (una una GPU dedicada de 8 GB reporta 4 GB).
    /// </summary>
    private static long GetGpuVramBytes(string gpuName)
    {
        var lower = gpuName.ToLowerInvariant();
        if (!(lower.Contains("nvidia") || lower.Contains("geforce") || lower.Contains("rtx") ||
              lower.Contains("gtx") || lower.Contains("quadro")))
            return 0;

        try
        {
            string exePath = "nvidia-smi";
            var candidate = Path.Combine(RepairService.NativeSystemDirectory, "nvidia-smi.exe");
            if (File.Exists(candidate))
                exePath = candidate;

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--query-gpu=memory.total --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process != null)
            {
                var output = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit(3000);
                // Con varias GPUs nvidia-smi devuelve una línea por GPU: tomar la primera
                var firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (double.TryParse(firstLine, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var mb) && mb > 0)
                    return (long)(mb * 1024 * 1024);
            }
        }
        catch { }
        return 0;
    }

    // ===== VRAM dedicada por DXGI (única vía válida para iGPUs) =====

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [ComImport]
    [Guid("770AAE78-F26F-4DBA-AF29-2153761F60E2")] // IID_IDXGIFactory1
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // Slots de vtable en orden EXACTO: IUnknown(3) + IDXGIObject(4) +
        // IDXGIFactory(5) + IDXGIFactory1(2). Los primeros 4 no se llaman,
        // pero deben existir para respetar el layout de la vtable.
        [PreserveSig] int SetPrivateData(IntPtr pName, uint Data, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(IntPtr pName, IntPtr pData);
        [PreserveSig] int GetPrivateData(IntPtr name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumAdapters(uint adapterIndex, out IntPtr adapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr window, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr window);
        [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
        [PreserveSig] int EnumAdapters1(uint adapterIndex, out IDXGIAdapter1 adapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport]
    [Guid("29038F61-3839-4626-91FD-086879911A05")] // IID_IDXGIAdapter1
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // IUnknown(3) + IDXGIObject(4) + IDXGIAdapter.EnumOutputs + GetDesc.
        [PreserveSig] int SetPrivateData(IntPtr name, uint dataSize, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(IntPtr name, IntPtr data);
        [PreserveSig] int GetPrivateData(IntPtr name, ref uint dataSize, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumOutputs(uint outputIndex, out IntPtr output);
        [PreserveSig] int GetDesc(out DXGI_ADAPTER_DESC1 desc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public Luid AdapterLuid;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
    }

    // LUID → (VRAM dedicada, memoria compartida, descripción del adaptador).
    // Una sola enumeración DXGI por proceso: el desc no cambia (es hardware).
    private readonly Dictionary<string, (long Dedicated, long Shared, string Name)> _vramByLuid = new(StringComparer.OrdinalIgnoreCase);
    private bool _dxgiVramEnumerated;

    /// <summary>
    /// Memoria DEDICADA del adaptador vía DXGI_ADAPTER_DESC1. Es la única vía
    /// que funciona para iGPUs: la integrada AMD reporta ~512 MB dedicados
    /// (recorte de la RAM del sistema) y su memoria compartida es la del
    /// sistema. nvidia-smi no cubre iGPUs (no es NVIDIA) y AdapterRAM (UInt32)
    /// se trunca > 4 GB y da 0 en integradas. El match con el nombre de
    /// Win32_VideoController es primero por LUID y luego por nombre normalizado
    /// (la Description de DXGI coincide con el nombre WMI, incluso con el
    /// adaptador deshabilitado, porque DXGI lo enumera por registro).
    /// Devuelve null si no se pudo determinar (el caller cae a AdapterRAM).
    /// </summary>
    private long? GetGpuDedicatedBytes(string gpuName)
    {
        try
        {
            if (!_dxgiVramEnumerated)
            {
                _dxgiVramEnumerated = true;
                var iidFactory = new Guid("770AAE78-F26F-4DBA-AF29-2153761F60E2");
                var hr = CreateDXGIFactory1(ref iidFactory, out var factoryPtr);
                _loggingService.LogInfo($"DXGI: CreateDXGIFactory1 hr=0x{hr:X8}");
                if (hr == 0 && factoryPtr != IntPtr.Zero)
                {
                    try
                    {
                        var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
                        for (uint i = 0; ; i++)
                        {
                            var enumHr = factory.EnumAdapters1(i, out var adapter);
                            if (enumHr != 0 || adapter == null)
                            {
                                if (i == 0)
                                    _loggingService.LogInfo($"DXGI: EnumAdapters1(0) hr=0x{enumHr:X8}");
                                break;
                            }
                            try
                            {
                                var descHr = adapter.GetDesc(out var desc);
                                if (descHr == 0)
                                {
                                    var key = $"{desc.AdapterLuid.HighPart:X8}{desc.AdapterLuid.LowPart:X8}".ToLowerInvariant();
                                    _vramByLuid[key] = ((long)desc.DedicatedVideoMemory, (long)desc.SharedSystemMemory, desc.Description ?? "");
                                    _loggingService.LogInfo($"DXGI: {desc.Description} | dedicated={(long)desc.DedicatedVideoMemory >> 20} MB | shared={(long)desc.SharedSystemMemory >> 20} MB");
                                }
                                else
                                {
                                    _loggingService.LogInfo($"DXGI: GetDesc({i}) hr=0x{descHr:X8}");
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(adapter);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.Release(factoryPtr);
                    }
                }
                _loggingService.LogInfo($"DXGI: {_vramByLuid.Count} adaptadores con VRAM dedicada leída");
            }

            // 1) Match por LUID (mapa display→LUID existente; solo GPUs con display).
            var luidKey = ResolveGpuLuidKey(gpuName);
            if (luidKey != null && _vramByLuid.TryGetValue(luidKey, out var hit))
                return hit.Dedicated;

            // 2) Match por nombre: la iGPU DESHABILITADA no aparece en
            //    EnumDisplayDevices (paso 1 no la encuentra), pero su Description
            //    de DXGI coincide con el nombre de Win32_VideoController.
            var normalized = NormalizeName(gpuName);
            if (normalized.Length > 0)
            {
                foreach (var kv in _vramByLuid)
                {
                    var devNorm = NormalizeName(kv.Value.Name);
                    if (devNorm.Length > 0 && IsSameGpuName(normalized, devNorm))
                        return kv.Value.Dedicated;
                }
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Error leyendo VRAM dedicada vía DXGI: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// Memoria COMPARTIDA del adaptador (RAM del sistema que la GPU puede usar
    /// como VRAM, según DXGI). Es lo que hace visible cuánta RAM aprovecha una
    /// iGPU. Misma resolución que GetGpuDedicatedBytes; null si no se determinó.
    /// </summary>
    private long? GetGpuSharedBytes(string gpuName)
    {
        try
        {
            if (!_dxgiVramEnumerated)
                GetGpuDedicatedBytes(gpuName); // fuerza la enumeración DXGI

            var luidKey = ResolveGpuLuidKey(gpuName);
            if (luidKey != null && _vramByLuid.TryGetValue(luidKey, out var hit))
                return hit.Shared;

            var normalized = NormalizeName(gpuName);
            if (normalized.Length > 0)
            {
                foreach (var kv in _vramByLuid)
                {
                    var devNorm = NormalizeName(kv.Value.Name);
                    if (devNorm.Length > 0 && IsSameGpuName(normalized, devNorm))
                        return kv.Value.Shared;
                }
            }
        }
        catch { }

        // Fallback (y lo que muestra el Administrador de tareas): la memoria
        // "compartida" de cualquier GPU es la mitad de la RAM física del
        // sistema — el pool máximo que Windows le presta como VRAM.
        try
        {
            var ms = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ms) && ms.ullTotalPhys > 0)
                return (long)(ms.ullTotalPhys / 2);
        }
        catch { }
        return null;
    }

    public MemoryInfo GetMemoryInfo()
    {
        // GlobalMemoryStatusEx devuelve total/available físicos al instante (sin WMI).
        // Misma forma de salida que la consulta WMI anterior, pero sin tocar winmgmt.
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(status))
        {
            var totalBytes = (long)status.ullTotalPhys;
            var freeBytes = (long)status.ullAvailPhys;
            var usedBytes = totalBytes - freeBytes;
            var usagePercent = totalBytes > 0 ? (double)usedBytes / totalBytes * 100 : 0;
            return new MemoryInfo(totalBytes, freeBytes, usedBytes, usagePercent, 0, usedBytes);
        }
        return new MemoryInfo(0, 0, 0, 0, 0, 0);
    }

    public MemoryModuleInfo GetMemoryModuleInfo()
    {
        try
        {
            var channelTokens = new List<string>();
            var speeds = new List<int>();
            var capacities = new List<long>();
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceLocator, BankLabel, Speed, ConfiguredClockSpeed, Capacity FROM Win32_PhysicalMemory");
            foreach (ManagementObject obj in searcher.Get())
            {
                var bankLabel = obj["BankLabel"]?.ToString() ?? "";
                var deviceLocator = obj["DeviceLocator"]?.ToString() ?? "";
                channelTokens.Add(ChannelToken(bankLabel, deviceLocator));
                var configured = Convert.ToInt32(obj["ConfiguredClockSpeed"] ?? 0);
                var rated = Convert.ToInt32(obj["Speed"] ?? 0);
                speeds.Add(configured > 0 ? configured : rated);
                capacities.Add(Convert.ToInt64(obj["Capacity"] ?? 0));
            }

            if (channelTokens.Count == 0)
                return new MemoryModuleInfo("N/A", 0, 0, 0);

            // Velocidad en vivo: la configurada actualmente, o la nominal como respaldo
            var speedMHz = speeds.Where(s => s > 0).DefaultIfEmpty(0).Max();

            // Canal: canales distintos que ocupan los módulos físicos
            var channels = channelTokens.Distinct().Count();
            var mode = channelTokens.Count == 1 ? "Single Channel" : channels switch
            {
                2 => "Dual Channel",
                3 => "Triple Channel",
 >= 4 => "Quad Channel",
                _ => "Single Channel"
            };

            _loggingService.LogInfo($"Memoria módulos: {channelTokens.Count} módulo(s), {mode}, {speedMHz} MHz");
            return new MemoryModuleInfo(mode, speedMHz,
                capacities.Count, capacities.Count > 0 ? capacities.Max() : 0);
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo módulos de memoria", ex);
            return new MemoryModuleInfo("N/A", 0, 0, 0);
        }
    }

    // Token de canal a partir del BankLabel (primario) o DeviceLocator (respaldo):
    // "P0 CHANNEL A DIMM 0" -> A, "ChannelA-DIMM0" -> A, "DIMM_A1" -> A,
    // "BANK 0"/"BANK 2" -> A y "BANK 1"/"BANK 3" -> B (bancos pares/impares
    // son el mismo canal interleaved en boards dual-channel).
    private static string ChannelToken(string bankLabel, string deviceLocator)
    {
        var label = string.IsNullOrWhiteSpace(bankLabel) ? deviceLocator : bankLabel;

        var idx = label.IndexOf("Channel", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var after = idx + 7;
            while (after < label.Length && label[after] == ' ')
                after++;
            if (after < label.Length && char.IsLetter(label[after]))
                return "C" + char.ToUpperInvariant(label[after]);
        }

        var di = label.IndexOf("DIMM", StringComparison.OrdinalIgnoreCase);
        if (di >= 0)
        {
            var after = di + 4;
            if (after < label.Length && (label[after] == '_' || label[after] == '-'))
                after++;
            if (after < label.Length && char.IsLetter(label[after]))
                return "C" + char.ToUpperInvariant(label[after]);
        }

        var bank = label.IndexOf("BANK", StringComparison.OrdinalIgnoreCase);
        if (bank >= 0)
        {
            for (var i = bank + 4; i < label.Length; i++)
                if (char.IsDigit(label[i]))
                    return (label[i] - '0') % 2 == 0 ? "CA" : "CB";
        }

        // Sin patrón reconocible: cada etiqueta distinta se cuenta como canal propio
        return label;
    }

    public List<DiskInfo> GetDiskInfo()
    {
        EnsureInitialized();
        EnsureDiskCountersInitialized();
        var disks = new List<DiskInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT DeviceID, Model, MediaType, Size, InterfaceType FROM Win32_DiskDrive");
            var freeByDisk = GetFreeSpaceByPhysicalDisk();
            foreach (ManagementObject obj in searcher.Get())
            {
                var deviceId = obj["DeviceID"]?.ToString() ?? "";
                var model = obj["Model"]?.ToString()?.Trim() ?? "";
                var mediaType = obj["MediaType"]?.ToString() ?? "";
                var interfaceType = obj["InterfaceType"]?.ToString() ?? "";
                var totalSize = Convert.ToInt64(obj["Size"] ?? 0);

                var diskNumber = GetPhysicalDiskNumber(deviceId);
                long freeSpace = diskNumber.HasValue && freeByDisk.TryGetValue(diskNumber.Value, out var nativeFree)
                    ? nativeFree
                    : QueryDiskFreeSpaceWmi(deviceId);
                var usagePercent = totalSize > 0 ? (double)(totalSize - freeSpace) / totalSize * 100 : 0;

                double readSpeed = 0, writeSpeed = 0;
                var index = disks.Count;
                if (index < _diskReadCounters.Count)
                {
                    readSpeed = _diskReadCounters[index].NextValue() / (1024 * 1024);
                    writeSpeed = _diskWriteCounters[index].NextValue() / (1024 * 1024);
                }

                disks.Add(new DiskInfo(
                    DeviceId: deviceId,
                    Model: $"{model} ({interfaceType})",
                    MediaType: mediaType,
                    TotalSizeBytes: totalSize,
                    FreeSpaceBytes: freeSpace,
                    UsagePercent: usagePercent,
                    ReadSpeedMBps: readSpeed,
                    WriteSpeedMBps: writeSpeed,
                    TemperatureCelsius: 0,
                    IsHealthy: true
                ));

                _loggingService.LogInfo($"Disco detectado: {model} ({interfaceType}) - Total: {FormatBytes(totalSize)}");
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo info de discos", ex);
        }

        return disks;
    }

    // Espacio libre por disco físico SIN WMI: se enumera cada volumen montado con
    // DriveInfo, se pide su número de disco con IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS
    // (nativo, instantáneo) y se suma el libre de los volúmenes de cada disco. Antes
    // se hacían 2 consultas WMI asociativas por disco en cada refresco.
    private const uint IoctlVolumeGetDiskExtents = 0x00560000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct DiskExtent
    {
        public uint DiskNumber;
        public long StartingOffset;
        public long ExtentLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumeDiskExtents
    {
        public uint NumberOfDiskExtents;
        public DiskExtent Extents;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static Dictionary<int, long> GetFreeSpaceByPhysicalDisk()
    {
        var freeByDisk = new Dictionary<int, long>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady) continue;
                    if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) continue;

                    var root = drive.RootDirectory.FullName;
                    var devicePath = @"\\.\" + root.TrimEnd('\\');
                    IntPtr handle = CreateFileW(devicePath, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                    if (handle == IntPtr.Zero || handle == new IntPtr(-1)) continue;
                    try
                    {
                        int size = Marshal.SizeOf<VolumeDiskExtents>() + 512;
                        IntPtr buffer = Marshal.AllocHGlobal(size);
                        try
                        {
                            if (!DeviceIoControl(handle, IoctlVolumeGetDiskExtents, IntPtr.Zero, 0,
                                    buffer, (uint)size, out _, IntPtr.Zero))
                                continue;

                            var extents = Marshal.PtrToStructure<VolumeDiskExtents>(buffer);
                            if (extents.NumberOfDiskExtents == 0) continue;

                            int diskNumber = (int)extents.Extents.DiskNumber;
                            long free = drive.AvailableFreeSpace;
                            freeByDisk[diskNumber] = freeByDisk.TryGetValue(diskNumber, out var acc) ? acc + free : free;
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(buffer);
                        }
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                catch { }
            }
        }
        catch { }
        return freeByDisk;
    }

    private static int? GetPhysicalDiskNumber(string deviceId)
    {
        const string marker = "PHYSICALDRIVE";
        int idx = deviceId.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0 && int.TryParse(deviceId[(idx + marker.Length)..], out int number))
            return number;
        return null;
    }

    private static long QueryDiskFreeSpaceWmi(string deviceId)
    {
        try
        {
            using var partitionSearcher = new ManagementObjectSearcher(
                $"ASSOCIATORS OF {{Win32_DiskDrive.DeviceID='{deviceId}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition");
            foreach (ManagementObject partition in partitionSearcher.Get())
            {
                using var logicalSearcher = new ManagementObjectSearcher(
                    $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partition["DeviceID"]}'}} WHERE AssocClass = Win32_LogicalDiskToPartition");
                foreach (ManagementObject logical in logicalSearcher.Get())
                    return Convert.ToInt64(logical["FreeSpace"] ?? 0);
            }
        }
        catch { }
        return 0;
    }

    public List<GpuInfo> GetGpuInfo()
    {
        EnsureInitialized();
        EnsureGpuCountersInitialized();
        var gpus = new List<GpuInfo>();
        try
        {
 // Una sola lectura por contador: los contadores de tasa se invalidan
 // si el mismo contador se lee dos veces en el mismo intervalo (antes
 // se releían por cada GPU de la lista).
            var usageByLuid = ReadGpuUsageByLuid();

            using var searcher = new ManagementObjectSearcher("SELECT Name, AdapterRAM, DriverVersion, DriverDate, VideoProcessor FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"]?.ToString()?.Trim() ?? "Unknown";
                var adapterRam = Convert.ToInt64(obj["AdapterRAM"] ?? 0);
                var driverVersion = obj["DriverVersion"]?.ToString()?.Trim() ?? "";
                var driverDate = obj["DriverDate"]?.ToString() ?? "";
                var videoProcessor = obj["VideoProcessor"]?.ToString()?.Trim() ?? "";

                // VRAM: 1) DXGI DedicatedVideoMemory (válido para iGPUs y sin el
                // truncado de 4 GB de AdapterRAM), 2) nvidia-smi (solo NVIDIA),
                // 3) AdapterRAM (UInt32: se trunca > 4 GB y en iGPUs da 0).
                var (dxgiDedicated, dxgiShared) = (GetGpuDedicatedBytes(name), GetGpuSharedBytes(name));
                var vramBytes = dxgiDedicated ?? GetGpuVramBytes(name);
                if (vramBytes <= 0)
                    vramBytes = adapterRam > 0 ? adapterRam : 0;
                var sharedBytes = dxgiShared ?? 0;

                double gpuTemp = 0;
                double coreClock = 0;
                double memClock = 0;

                _loggingService.LogInfo($"GPU detectada: {name} | VRAM: {FormatBytes(vramBytes)}");

 // Uso de ESTA GPU (por LUID del adaptador). Si el nombre no pudo
 // mapearse a un LUID (dGPU sin display, por ejemplo) el Resolve
 // cae a la suma total de todos los adaptadores.
                double gpuUsage = ResolveGpuUsage(name, usageByLuid);
                _loggingService.LogInfo($"GPU Usage: {gpuUsage:F1}%");
                
                // Intentar obtener temperatura de GPU (nvidia-smi para NVIDIA, WMI para AMD/Intel)
                gpuTemp = GetGpuTemperature(name);
                if (gpuTemp > 0)
                {
                    _loggingService.LogInfo($"GPU Temp: {gpuTemp:F1}°C");
                }
                else
                {
                    _loggingService.LogInfo("GPU Temp no disponible");
                }

                _loggingService.LogInfo($"GPU Final: Uso={gpuUsage:F1}%, Temp={gpuTemp:F1}°C");
                
                gpus.Add(new GpuInfo(
                    Name: name,
                    DedicatedMemoryBytes: vramBytes,
                    SharedMemoryBytes: sharedBytes,
                    UsagePercent: gpuUsage,
                    TemperatureCelsius: gpuTemp,
                    CoreClockMHz: coreClock,
                    MemoryClockMHz: memClock,
                    DriverVersion: $"{driverVersion} ({driverDate})"
                ));

                _loggingService.LogInfo($"GPU detectada: {name} - VRAM: {FormatBytes(vramBytes)}, Uso: {gpuUsage:F1}%, Driver: {driverVersion}");
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo info de GPU", ex);
        }

        if (gpus.Count == 0)
            gpus.Add(new GpuInfo("Unknown", 0, 0, 0, 0, 0, 0, ""));
        
        return gpus;
    }

    public List<NetworkAdapterInfo> GetNetworkInfo()
    {
        EnsureInitialized();
        EnsureNetworkCountersInitialized();
        var adapters = new List<NetworkAdapterInfo>();
        try
        {
            // Query sin NetEnabled - más permisiva. Se piden solo los campos usados.
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, Description, NetConnectionID, MACAddress, Speed, NetConnectionStatus FROM Win32_NetworkAdapter WHERE PhysicalAdapter = True");
            var (nativeIpsByMac, nativeIpsByDescription) = GetNativeIpLookup();
            int adapterIndex = 0;
            
            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"]?.ToString()?.Trim() ?? "";
                var description = obj["Description"]?.ToString()?.Trim() ?? "";
                var netConnectionId = obj["NetConnectionID"]?.ToString()?.Trim() ?? "";
                var mac = obj["MACAddress"]?.ToString()?.Replace(":", "-") ?? "";
                var speedBps = Convert.ToDouble(obj["Speed"] ?? 0);
                var speedMbps = speedBps / 1_000_000;
                var netConnectionStatus = Convert.ToInt32(obj["NetConnectionStatus"] ?? 0);
                var isConnected = netConnectionStatus == 2;

                // Saltar adaptadores virtuales
                var descLower = description.ToLowerInvariant();
                if (descLower.Contains("wsl") || descLower.Contains("virtual") || descLower.Contains("vmware") || descLower.Contains("vpn") || descLower.Contains("bluetooth"))
                    continue;

                // IP por API nativa (NetworkInterface), sin la consulta WMI asociativa
                // que antes se hacía por cada adaptador en cada refresco.
                string ip = "";
                if (mac.Length > 0 && nativeIpsByMac.TryGetValue(mac, out var nativeIp))
                    ip = nativeIp;
                else if (description.Length > 0 && nativeIpsByDescription.TryGetValue(description, out var nativeIp2))
                    ip = nativeIp2;

                // Velocidad actual
                double rxSpeed = 0, txSpeed = 0;
                if (adapterIndex < _networkReceiveCounters.Count)
                {
                    try
                    {
                        rxSpeed = _networkReceiveCounters[adapterIndex].NextValue() / (1024 * 1024);
                        txSpeed = _networkSendCounters[adapterIndex].NextValue() / (1024 * 1024);
                    }
                    catch { }
                }

                var connectionType = DetermineConnectionType(description, speedMbps);

                adapters.Add(new NetworkAdapterInfo(
                    Name: name,
                    Description: description,
                    MacAddress: mac,
                    IpAddress: ip,
                    SpeedMbps: speedMbps,
                    ReceiveSpeedMBps: rxSpeed,
                    TransmitSpeedMBps: txSpeed,
                    IsConnected: isConnected,
                    ConnectionType: connectionType,
                    NetConnectionId: netConnectionId
                ));

                _loggingService.LogInfo($"Red detectada: {name} - IP: {ip} - Vel: {speedMbps:F0} Mbps - Conectado: {isConnected}");
                adapterIndex++;
            }

            if (adapters.Count == 0)
                _loggingService.LogWarning("No se encontraron adaptadores de red físicos");
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo info de red", ex);
        }

        return adapters;
    }

    /// <summary>
    /// IPs de los adaptadores activos leídas con NetworkInterface (nativa, sin WMI).
    /// Se indexan por MAC (formato AA-BB-CC-DD-EE-FF, igual que Win32) y por descripción.
    /// </summary>
    private static (Dictionary<string, string> ByMac, Dictionary<string, string> ByDescription) GetNativeIpLookup()
    {
        var byMac = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byDescription = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                string ip = "";
                try
                {
                    var ips = new List<string>();
                    foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
                    {
                        var addr = unicast.Address.ToString();
                        if (string.IsNullOrEmpty(addr)) continue;
                        if (addr.StartsWith("fe80::", StringComparison.OrdinalIgnoreCase)) continue;
                        ips.Add(addr);
                    }
                    ip = string.Join(", ", ips);
                }
                catch { }
                if (ip.Length == 0) continue;

                var description = ni.Description ?? "";
                if (description.Length > 0)
                    byDescription[description] = ip;
                try
                {
                    var macBytes = ni.GetPhysicalAddress()?.GetAddressBytes();
                    if (macBytes != null && macBytes.Length == 6)
                    {
                        var mac = string.Join("-", macBytes.Select(b => b.ToString("X2")));
                        byMac[mac] = ip;
                    }
                }
                catch { }
            }
        }
        catch { }
        return (byMac, byDescription);
    }

    public BoardInfo GetBoardInfo()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Product, Version, SerialNumber FROM Win32_BaseBoard");
            foreach (ManagementObject obj in searcher.Get())
            {
                return new BoardInfo(
                    Manufacturer: CleanBoardField(obj["Manufacturer"]?.ToString() ?? ""),
                    Product: CleanBoardField(obj["Product"]?.ToString() ?? ""),
                    Version: CleanBoardField(obj["Version"]?.ToString() ?? ""),
                    SerialNumber: CleanBoardField(obj["SerialNumber"]?.ToString() ?? "")
                );
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo info de placa base", ex);
        }
        return new BoardInfo("Unknown", "Unknown", "Unknown", "Unknown");
    }

    /// <summary>
    /// Limpia placeholders genéricos que devuelven los fabricantes de placas
    /// (ej. "Default string", "To be filled by O.E.M.") mostrando "N/A".
    /// </summary>
    private static string CleanBoardField(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "N/A";
        var v = value.Trim();
        if (v.Equals("Default string", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("To be filled by O.E.M.", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("To Be Filled By O.E.M.", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("System Serial Number", StringComparison.OrdinalIgnoreCase))
            return "N/A";
        return v;
    }

    public BiosInfo GetBiosInfo()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate, Version FROM Win32_BIOS");
            foreach (ManagementObject obj in searcher.Get())
            {
                return new BiosInfo(
                    Manufacturer: obj["Manufacturer"]?.ToString()?.Trim() ?? "Unknown",
                    Version: obj["Version"]?.ToString()?.Trim() ?? "Unknown",
                    ReleaseDate: obj["ReleaseDate"]?.ToString()?.Trim() ?? "Unknown",
                    SMBIOSBIOSVersion: obj["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? "Unknown"
                );
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo info de BIOS", ex);
        }
        return new BiosInfo("Unknown", "Unknown", "Unknown", "Unknown");
    }

    public SecurityFeatures GetSecurityFeatures()
    {
        // --- TPM: WMI Win32_Tpm (namespace MicrosoftTpm). Si la clase no existe
        // (equipo sin TPM, o fTPM oculto por el firmware), la consulta lanza o
        // devuelve vacío, y se reporta como "no detectado".
        bool tpmPresent = false, tpmEnabled = false;
        string tpmSpecVersion = "";
        try
        {
            var scope = new ManagementScope(@"\\.\root\cimv2\Security\MicrosoftTpm");
            using var searcher = new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT SpecVersion, IsEnabled_InitialValue, IsActivated_InitialValue FROM Win32_Tpm"));
            foreach (ManagementObject obj in searcher.Get())
            {
                tpmPresent = true;
                try
                {
                    if (obj["SpecVersion"] is string spec && !string.IsNullOrWhiteSpace(spec))
                    {
                        // Formato "Major.Minor, RevisionLevel" (ej. "2.0, 1.16") → "2.0"
                        var comma = spec.IndexOf(',');
                        tpmSpecVersion = (comma > 0 ? spec.Substring(0, comma) : spec).Trim();
                    }
                    if (obj["IsEnabled_InitialValue"] != null)
                        tpmEnabled = Convert.ToBoolean(obj["IsEnabled_InitialValue"]);
                    if (obj["IsActivated_InitialValue"] != null && !Convert.ToBoolean(obj["IsActivated_InitialValue"]))
                        tpmEnabled = false;
                }
                catch { }
                break;
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"TPM no detectado vía WMI: {ex.Message}");
        }

        // --- Firmware: GetFirmwareType es la fuente autoritativa (BIOS vs UEFI).
        // Secure Boot sale de UEFISecureBootEnabled (la misma fuente que usa msinfo32);
        // en BIOS legacy no aplica y la card muestra "No disponible".
        bool uefiFirmware = IsUefiFirmware();
        bool secureBootEnabled = false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            secureBootEnabled = key?.GetValue("UEFISecureBootEnabled") is int v && v == 1;
        }
        catch { }

        // --- IOMMU: presencia de la tabla ACPI DMAR (Intel VT-d) o IVRS (AMD-Vi)
        bool iommuPresent = HasAcpiTable(0x52414D44 /* 'DMAR' */) || HasAcpiTable(0x53525649 /* 'IVRS' */);

        // --- VBS / HVCI: WMI Win32_DeviceGuard (root\Microsoft\Windows\DeviceGuard).
        // VirtualizationBasedSecurityStatus: 0 desactivado, 1 configurado sin correr,
        // 2 en ejecución. SecurityServicesConfigured / SecurityServicesRunning son
        // arrays de servicios de seguridad habilitados / en curso (nombres verificados
        // contra el reporte de msinfo32 de Windows): 1 = Credential Guard,
        // 2 = HVCI / integridad de memoria, 3 = Secure Launch, 4 = SMM Firmware
        // Measurement, 5 = protección de pila aplicada por hardware en modo kernel.
        // Solo interesa el 2 (HVCI) para la card de VBS.
        // OJO: el provider declara esas propiedades como UInt32Array, así que en .NET
        // llegan como UInt32[] y se normalizan explícitamente con SecurityServiceIds
        // (no depender del cast int[]↔uint[] del runtime, que es un detalle no
        // documentado: funciona, pero es frágil y reinterpreta los bits).
        // Si el namespace/clase no existe (Windows viejo, WMI dañado) o la clase no
        // tiene instancias, el estado es DESCONOCIDO (-1): no se puede afirmar que
        // esté desactivado (mismo criterio que el TPM, que reporta "No detectado").
        int vbsStatus = -1;
        bool hvciRunning = false, hvciConfigured = false;
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\DeviceGuard");
            using var searcher = new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT VirtualizationBasedSecurityStatus, SecurityServicesConfigured, SecurityServicesRunning FROM Win32_DeviceGuard"));
            bool hasInstance = false;
            foreach (ManagementObject obj in searcher.Get())
            {
                hasInstance = true;
                if (obj["VirtualizationBasedSecurityStatus"] != null)
                    vbsStatus = Convert.ToInt32(obj["VirtualizationBasedSecurityStatus"]);
                hvciConfigured = SecurityServiceIds(obj["SecurityServicesConfigured"]).Contains(HvciServiceId);
                hvciRunning = SecurityServiceIds(obj["SecurityServicesRunning"]).Contains(HvciServiceId);
                break;
            }
            if (!hasInstance)
                _loggingService.LogWarning("VBS: Win32_DeviceGuard no devolvió instancias (estado desconocido).");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"VBS no detectado vía WMI: {ex.Message}");
        }

        return new SecurityFeatures(tpmPresent, tpmEnabled, tpmSpecVersion, uefiFirmware, secureBootEnabled, iommuPresent, vbsStatus, hvciRunning, hvciConfigured);
    }

    /// <summary>Id de HVCI (integridad de memoria) dentro de Win32_DeviceGuard.</summary>
    private const uint HvciServiceId = 2;

    /// <summary>
    /// Normaliza el array de ids que WMI expone en SecurityServicesConfigured /
    /// SecurityServicesRunning. El provider lo declara como UInt32Array (llega
    /// UInt32[] en .NET) — se aceptan también int[] y arrays genéricos por robustez
    /// ante cambios del provider. Devuelve vacío si el valor es null.
    /// </summary>
    private static uint[] SecurityServiceIds(object? value) => value switch
    {
        uint[] u => u,
        int[] i => Array.ConvertAll(i, v => (uint)v),
        Array a => a.Cast<object>().Select(v => v == null ? 0u : Convert.ToUInt32(v)).Where(v => v > 0).ToArray(),
        _ => Array.Empty<uint>()
    };

    /// <summary>
    /// Firmware actual: GetFirmwareType (autoritativo). Si la llamada falla, cae a la
    /// presencia de la clave SecureBoot\State, que Windows crea en sistemas UEFI.
    /// </summary>
    private static bool IsUefiFirmware()
    {
        try
        {
            if (GetFirmwareType(out uint type))
                return type == 2; // FirmwareTypeUefi
        }
        catch { }
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            return key != null;
        }
        catch { return false; }
    }

    /// <summary>
    /// Detecta si el firmware expone una tabla ACPI con la firma dada (provider
    /// 'ACPI'): 'DMAR' (Intel VT-d) o 'IVRS' (AMD-Vi) para IOMMU. La presencia de la
    /// tabla no implica que la IOMMU esté habilitada: por eso la UI dice "Presente".
    /// </summary>
    private static bool HasAcpiTable(uint tableId)
    {
        try
        {
            uint size = GetSystemFirmwareTable(0x41435049 /* 'ACPI' */, tableId, IntPtr.Zero, 0);
            return size > 0 && size != uint.MaxValue;
        }
        catch { return false; }
    }

    public OsInfo GetOsInfo()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Caption, Version, BuildNumber, OSArchitecture, InstallDate, LastBootUpTime, CSName FROM Win32_OperatingSystem");
            foreach (ManagementObject obj in searcher.Get())
            {
                return new OsInfo(
                    Name: obj["Caption"]?.ToString()?.Trim() ?? "Unknown",
                    Version: obj["Version"]?.ToString()?.Trim() ?? "Unknown",
                    BuildNumber: obj["BuildNumber"]?.ToString()?.Trim() ?? "Unknown",
                    Architecture: obj["OSArchitecture"]?.ToString()?.Trim() ?? "Unknown",
                    InstallDate: obj["InstallDate"]?.ToString()?.Trim() ?? "Unknown",
                    LastBootTime: obj["LastBootUpTime"]?.ToString()?.Trim() ?? "Unknown",
                    ComputerName: obj["CSName"]?.ToString()?.Trim() ?? "Unknown"
                );
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error obteniendo info del SO", ex);
        }
        return new OsInfo("Unknown", "Unknown", "Unknown", "Unknown", "Unknown", "Unknown", "Unknown");
    }

    private string DetermineConnectionType(string description, double speedMbps)
    {
        var desc = description.ToLowerInvariant();
        if (desc.Contains("wi-fi") || desc.Contains("wifi") || desc.Contains("wireless") || desc.Contains("802.11"))
            return "WiFi";
        if (desc.Contains("ethernet") || desc.Contains("gigabit") || desc.Contains("realtek") || desc.Contains("intel"))
            return "Ethernet";
        if (speedMbps >= 100)
            return "Ethernet";
        return "Desconocido";
    }

    public void StartMonitoring(int intervalMs = 1000)
    {
        EnsureInitialized();
        lock (_lock)
        {
            if (_monitoringTimer != null) return;

            _monitoringTimer = new Timer(async _ => await UpdateMetricsAsync(), null, 0, intervalMs);
            _loggingService.LogInfo($"Monitoring iniciado cada {intervalMs}ms");
        }
    }

    public void StopMonitoring()
    {
        lock (_lock)
        {
            _monitoringTimer?.Dispose();
            _monitoringTimer = null;
            _loggingService.LogInfo("Monitoring detenido");
        }
    }

    private SystemMetrics? _cachedMetrics;
    // Guard de reentrada: el tick es de 1 s pero una actualización puede tardar más
    // (refresco WMI de datos estáticos cada 30 s). Sin esto, los ticks se solapan y
    // se leen WMI/LHM en paralelo con carreras sobre _cachedMetrics.

    // Los datos estáticos (CPU, discos, GPU, red) casi no cambian con la app corriendo,
    // y cada refresco dispara ~6-9 consultas WMI (el pico de CPU periódico). 30 s en
    // vez de 10 s conserva los datos frescos y reduce la frecuencia de los picos a un
    // tercio. El espacio libre de disco (que sí cambia lento) se actualiza con esto.
    private const double StaticDataRefreshSeconds = 30;
    private int _metricsUpdating;
    public async Task<SystemMetrics> GetCachedMetricsAsync()
    {
        if (_cachedMetrics == null)
        {
            await UpdateMetricsAsync();
        }
        return _cachedMetrics ?? new SystemMetrics(0, 0, 0, 0, 0, new(), new GpuMetrics(0,0,0,0,0), new());
    }

    // Caché para datos estáticos que no cambian cada segundo
    private CpuInfo? _cachedCpuInfo;
    private List<DiskInfo>? _cachedDiskInfo;
    private List<GpuInfo>? _cachedGpuInfo;
    private List<NetworkAdapterInfo>? _cachedNetworkInfo;
    private string? _primaryGpuName;
    private DateTime _lastFullRefresh;

    /// <summary>
    /// Actualización ligera de métricas: solo lee contadores de rendimiento (sin WMI).
    /// Los datos estáticos (nombre CPU, discos, GPU, red) se cachean y se refrescan cada 30 segundos.
    /// </summary>
    private async Task UpdateMetricsAsync()
    {
        // Ticks solapados: si la corrida anterior aún no terminó, este tick se descarta
        // (la próxima actualización ya viene en camino y evita WMI/LHM en paralelo).
        if (Interlocked.CompareExchange(ref _metricsUpdating, 1, 0) != 0) return;
        try
        {
            // Refrescar datos estáticos cada 30 segundos (no cada segundo)
            bool needFullRefresh = (DateTime.Now - _lastFullRefresh).TotalSeconds > StaticDataRefreshSeconds
                || _cachedCpuInfo == null || _cachedDiskInfo == null;

            if (needFullRefresh)
            {
                _cachedCpuInfo = await Task.Run(() => GetCpuInfo());
                _cachedDiskInfo = await Task.Run(() => GetDiskInfo());
                _cachedGpuInfo = await Task.Run(() => GetGpuInfo());
                _cachedNetworkInfo = await Task.Run(() => GetNetworkInfo());
                _lastFullRefresh = DateTime.Now;

                // Determinar GPU primario una sola vez
                _primaryGpuName = _cachedGpuInfo.FirstOrDefault(g =>
                    !g.Name.Contains("Radeon(TM)", StringComparison.OrdinalIgnoreCase) &&
                    !g.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase))?.Name
                    ?? _cachedGpuInfo.FirstOrDefault()?.Name
                    ?? "Unknown";
            }

            // Lectura ligera de contadores (sin WMI, sin lag)
            double cpuUsage = 0;
            try { cpuUsage = _cpuCounter?.NextValue() ?? 0; } catch { }

            // Memoria: GlobalMemoryStatusEx es nativa (instantánea), sin Task.Run ni WMI.
            var memoryInfo = GetMemoryInfo();

            // GPU: solo leer contadores, sin WMI. La GPU reportada es la seleccionada
 // en el desplegable de la card de GPU de Sistema (SelectedGpuName);
 // null/vacío = la primaria (la dedicada si hay), como siempre.
            string selectedGpuName = string.IsNullOrWhiteSpace(SelectedGpuName)
                ? _primaryGpuName
                : SelectedGpuName!;
            var gpuUsageByLuid = ReadGpuUsageByLuid();
            double gpuUsage = ResolveGpuUsage(selectedGpuName, gpuUsageByLuid);
            double gpuTemp = 0;
            if (_cachedGpuInfo != null)
            {
                // Leer temperatura desde caché (se actualiza cada 5s internamente).
 // Si la GPU seleccionada ya no existe (se desenchufó), cae a la primaria.
                var selected = _cachedGpuInfo.FirstOrDefault(g => g.Name.Equals(selectedGpuName, StringComparison.OrdinalIgnoreCase))
                    ?? _cachedGpuInfo.FirstOrDefault(g => g.Name == _primaryGpuName)
                    ?? _cachedGpuInfo.FirstOrDefault();
                if (selected != null)
                {
                    gpuTemp = GetGpuTemperature(selected.Name);
                }
            }

            // Discos: solo leer contadores de velocidad
            var diskMetrics = new List<DiskMetrics>();
            if (_cachedDiskInfo != null)
            {
                for (int i = 0; i < _cachedDiskInfo.Count; i++)
                {
                    var disk = _cachedDiskInfo[i];
                    double readSpeed = 0, writeSpeed = 0;
                    if (i < _diskReadCounters.Count)
                    {
                        try
                        {
                            readSpeed = _diskReadCounters[i].NextValue() / (1024 * 1024);
                            writeSpeed = _diskWriteCounters[i].NextValue() / (1024 * 1024);
                        }
                        catch { }
                    }
                    diskMetrics.Add(new DiskMetrics(disk.DeviceId, readSpeed, writeSpeed, disk.UsagePercent, disk.TemperatureCelsius));
                }
            }

            // Red: solo leer contadores de velocidad
            var networkMetrics = new List<NetworkMetrics>();
            if (_cachedNetworkInfo != null)
            {
                for (int i = 0; i < _cachedNetworkInfo.Count; i++)
                {
                    var net = _cachedNetworkInfo[i];
                    double rxSpeed = 0, txSpeed = 0;
                    if (i < _networkReceiveCounters.Count)
                    {
                        try
                        {
                            rxSpeed = _networkReceiveCounters[i].NextValue() / (1024 * 1024);
                            txSpeed = _networkSendCounters[i].NextValue() / (1024 * 1024);
                        }
                        catch { }
                    }
                    networkMetrics.Add(new NetworkMetrics(net.Name, rxSpeed, txSpeed, net.IsConnected));
                }
            }

            // Frecuencia CPU en vivo (contador de rendimiento; fallback al valor cacheado)
            double cpuFreq = _cachedCpuInfo?.CurrentFrequencyMHz ?? 0;
            try
            {
                if (_cpuFreqCounter != null)
                {
                    var f = _cpuFreqCounter.NextValue();
                    if (f > 0) cpuFreq = f;
                }
            }
            catch { }

            // Temperatura CPU en vivo (caché interna de 5s, igual que la GPU)
            double cpuTemp = GetCpuTemperature();

            var gpuMetricsFinal = new GpuMetrics(gpuUsage, gpuTemp, 0, 0, 0);

            _cachedMetrics = new SystemMetrics(
                CpuUsagePercent: cpuUsage,
                CpuFrequencyMHz: cpuFreq,
                CpuTemperatureCelsius: cpuTemp,
                MemoryUsedBytes: memoryInfo.UsedBytes,
                MemoryUsagePercent: memoryInfo.UsagePercent,
                Disks: diskMetrics,
                Gpu: gpuMetricsFinal,
                Network: networkMetrics
            );

            OnMetricsUpdated?.Invoke(_cachedMetrics);
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Error actualizando métricas", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _metricsUpdating, 0);
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    public void Dispose()
    {
        StopMonitoring();
        _cpuCounter?.Dispose();
        _cpuFreqCounter?.Dispose();
        foreach (var c in _diskReadCounters) c.Dispose();
        foreach (var c in _diskWriteCounters) c.Dispose();
        foreach (var c in _networkReceiveCounters) c.Dispose();
        foreach (var c in _networkSendCounters) c.Dispose();
        foreach (var c in _gpuCounters) c.Dispose();
        _gpuTempCounter?.Dispose();
        foreach (var c in _cpuCoreCounters) c.Dispose();
        foreach (var c in _cpuParkingCounters) c.Dispose();
        if (_computer != null)
        {
            try { _computer.Close(); } catch { }
            _computer = null;
        }
        GC.SuppressFinalize(this);
    }
}
