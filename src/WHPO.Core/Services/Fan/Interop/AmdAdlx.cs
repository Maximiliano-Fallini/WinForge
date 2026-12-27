using System.IO;
using System.Runtime.InteropServices;

namespace WHPO.Core.Services.Fan.Interop;

/// <summary>
/// Interop con ADLX, la librería de AMD que viene con el driver (amdadlx64.dll en
/// System32) y es la que usa FanControl (ADLXWrapper) para controlar el ventilador de
/// las GPU modernas (RDNA / RX 5000, 6000, 7000). ADL Overdrive5, el camino de LHM y
/// del backend viejo, quedó inoperante en esas placas (Overdrive8): esta API es la que
/// el driver sí atiende.
///
/// ADLX es una API COM-like: ADLXInitialize devuelve IADLXSystem y cada interfaz es un
/// puntero a una vtable con métodos en orden fijo. Acá no se usa ningún wrapper de
/// terceros: se cargan las funciones exportadas y se invocan los slots de la vtable
/// copiados de los headers oficiales (SDK/Include de ADLX). Los índices usados son
/// los mismos en ADLX 1.0 y 2.0 (las interfaces están congeladas desde 1.0), así que
/// se pide inicializar con 1.0.5.30 (Adrenalin 22.7.1+) y, si el driver reporta otra
/// versión y la pide, se reintenta con la versión del runtime.
///
/// Diferencias con ADL (ver AmdAdl.cs): ADLX expone UN control de fan tuning por GPU
/// (curva de estados temperatura→%) con rangos en %; el RPM lo sigue leyendo LHM.
/// </summary>
internal static class AmdAdlx
{
    private const string DllName = "amdadlx64.dll";

    /// <summary>IID para QueryInterface de IADLXManualFanTuning (v1.0 a 2.0).</summary>
    public const string FanTuningIid = "IADLXManualFanTuning";

    /// <summary>
    /// Versión de ADLX con la que se pide inicializar: ADLX 1.0.5.30 (la primera
    /// pública, Adrenalin 22.7.1). Los drivers nuevos son compatibles hacia atrás.
    /// Formato: major &lt;&lt; 48 | minor &lt;&lt; 32 | release &lt;&lt; 16 | build.
    /// </summary>
    public const ulong SdkVersion = (1UL << 48) | (0UL << 32) | (5UL << 16) | 30UL;

    // ADLX_RESULT (ADLXDefines.h)
    public const int Ok = 0;
    public const int AlreadyEnabled = 1;
    public const int AlreadyInitialized = 2;
    public const int Fail = 3;
    public const int BadVersion = 5;

    // Slots de vtable (0-based), copiados de los headers C de ADLX.
    // IADLXInterface
    public const int InterfaceRelease = 1;
    public const int InterfaceQueryInterface = 2;

    // IADLXSystem (ISystem.h): GetHybridGraphicsType 0, GetGPUs 1, QueryInterface 2,
    // GetDisplaysServices 3, GetDesktopsServices 4, GetGPUsChangedHandling 5,
    // EnableLog 6, Get3DSettingsServices 7, GetGPUTuningServices 8, ...
    public const int SystemGetGPUs = 1;
    public const int SystemGetGPUTuningServices = 8;

    // IADLXGPU (ISystem.h): Acquire 0, Release 1, QueryInterface 2, VendorId 3,
    // ASICFamilyType 4, Type 5, IsExternal 6, Name 7, DriverPath 8, PNPString 9,
    // HasDesktops 10, TotalVRAM 11, VRAMType 12, BIOSInfo 13, DeviceId 14,
    // RevisionId 15, SubSystemId 16, SubSystemVendorId 17, UniqueId 18.
    public const int GpuName = 7;
    public const int GpuUniqueId = 18;

    // IADLXGPUList (ISystem.h): Acquire 0, Release 1, QueryInterface 2, Size 3,
    // Empty 4, Begin 5, End 6, At 7, Clear 8, Remove_Back 9, Add_Back 10,
    // At_GPUList 11, Add_Back_GPUList 12.
    public const int GpuListSize = 3;
    public const int GpuListAtGpu = 11;

    // IADLXGPUTuningServices (IGPUTuning.h): Acquire 0, Release 1, QueryInterface 2,
    // GetGPUTuningChangedHandling 3, IsAtFactory 4, ResetToFactory 5,
    // IsSupportedAutoTuning 6, IsSupportedPresetTuning 7, IsSupportedManualGFXTuning 8,
    // IsSupportedManualVRAMTuning 9, IsSupportedManualFanTuning 10,
    // IsSupportedManualPowerTuning 11, GetAutoTuning 12, GetPresetTuning 13,
    // GetManualGFXTuning 14, GetManualVRAMTuning 15, GetManualFanTuning 16,
    // GetManualPowerTuning 17.
    public const int TuningIsSupportedManualFanTuning = 10;
    public const int TuningGetManualFanTuning = 16;

    // IADLXManualFanTuning (IGPUManualFanTuning.h): Acquire 0, Release 1,
    // QueryInterface 2, GetFanTuningRanges 3, GetFanTuningStates 4,
    // GetEmptyFanTuningStates 5, IsValidFanTuningStates 6, SetFanTuningStates 7,
    // IsSupportedZeroRPM 8, GetZeroRPMState 9, SetZeroRPMState 10, ...
    public const int FanGetFanTuningRanges = 3;
    public const int FanGetFanTuningStates = 4;
    public const int FanSetFanTuningStates = 7;
    public const int FanIsSupportedZeroRpm = 8;
    public const int FanGetZeroRpmState = 9;
    public const int FanSetZeroRpmState = 10;

    // IADLXManualFanTuningStateList: Acquire 0, Release 1, QueryInterface 2, Size 3,
    // Empty 4, Begin 5, End 6, At 7, Clear 8, Remove_Back 9, Add_Back 10,
    // At_ManualFanTuningStateList 11, Add_Back_ManualFanTuningStateList 12.
    public const int StateListSize = 3;
    public const int StateListAt = 11;

    // IADLXManualFanTuningState: Acquire 0, Release 1, QueryInterface 2,
    // GetFanSpeed 3, SetFanSpeed 4, GetTemperature 5, SetTemperature 6.
    public const int StateGetFanSpeed = 3;
    public const int StateSetFanSpeed = 4;
    public const int StateGetTemperature = 5;
    public const int StateSetTemperature = 6;

    private static readonly AdlxInitialize2Fn? Init2;
    private static readonly AdlxInitializeFn? Init;
    private static readonly AdlxTerminateFn? Terminate;

    /// <summary>amdadlx64.dll cargado (está instalado con el driver de AMD).</summary>
    public static bool IsDllPresent { get; }

    /// <summary>DLL cargada y con las funciones de inicialización/cierre de ADLX.</summary>
    public static bool IsAvailable { get; }

    /// <summary>Versión del runtime ADLX que reporta el driver (0 si no se pudo leer).</summary>
    public static ulong RuntimeFullVersion { get; }

    /// <summary>Versión del runtime ADLX como texto (vacío si no se pudo leer).</summary>
    public static string RuntimeVersion { get; } = string.Empty;

    static AmdAdlx()
    {
        try
        {
            IntPtr module = IntPtr.Zero;
            string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string path = Path.Combine(system32, DllName);
            bool fileInSystem32 = File.Exists(path);

            if (fileInSystem32)
            {
                NativeLibrary.TryLoad(path, out module);
            }
            if (module == IntPtr.Zero)
            {
                NativeLibrary.TryLoad(DllName, out module);
            }

            IsDllPresent = module != IntPtr.Zero || fileInSystem32;
            if (module == IntPtr.Zero) return;

            if (NativeLibrary.TryGetExport(module, "ADLXInitialize2", out IntPtr p))
                Init2 = Marshal.GetDelegateForFunctionPointer<AdlxInitialize2Fn>(p);
            else if (NativeLibrary.TryGetExport(module, "ADLXInitialize", out p))
                Init = Marshal.GetDelegateForFunctionPointer<AdlxInitializeFn>(p);

            if (NativeLibrary.TryGetExport(module, "ADLXTerminate", out p))
                Terminate = Marshal.GetDelegateForFunctionPointer<AdlxTerminateFn>(p);

            IsAvailable = (Init2 != null || Init != null) && Terminate != null;
            if (!IsAvailable) return;

            if (NativeLibrary.TryGetExport(module, "ADLXQueryFullVersion", out p))
            {
                try
                {
                    var query = Marshal.GetDelegateForFunctionPointer<AdlxQueryFullVersionFn>(p);
                    if (query(out ulong full) == Ok && full != 0)
                    {
                        RuntimeFullVersion = full;
                    }
                }
                catch { }
            }

            if (NativeLibrary.TryGetExport(module, "ADLXQueryVersion", out p))
            {
                try
                {
                    var query = Marshal.GetDelegateForFunctionPointer<AdlxQueryVersionFn>(p);
                    if (query(out IntPtr text) == Ok && text != IntPtr.Zero)
                    {
                        RuntimeVersion = Marshal.PtrToStringAnsi(text) ?? string.Empty;
                    }
                }
                catch { }
            }
        }
        catch
        {
            IsAvailable = false;
        }
    }

    /// <summary>Motivo por el que ADLX no está disponible (vacío si está).</summary>
    public static string DescribeUnavailable()
    {
        if (IsAvailable) return string.Empty;
        return IsDllPresent
            ? "amdadlx64.dll presente pero sin las funciones de ADLX"
            : "amdadlx64.dll ausente (driver de AMD no instalado)";
    }

    public static bool Succeeded(int result) =>
        result == Ok || result == AlreadyEnabled || result == AlreadyInitialized;

    /// <summary>
    /// Inicializa ADLX y devuelve IADLXSystem. Si el runtime instalado es más viejo
    /// (o más nuevo) y rechaza la versión pedida con ADLX_BAD_VER, reintenta con la
    /// versión exacta que reporta el driver: las interfaces usadas existen desde 1.0.
    /// </summary>
    public static bool TryInitialize(out IntPtr system, out string error)
    {
        system = IntPtr.Zero;
        error = string.Empty;

        if (!IsAvailable)
        {
            error = DescribeUnavailable();
            return false;
        }

        try
        {
            int result = InvokeInitialize(SdkVersion, out system);
            if (!Succeeded(result) && result == BadVersion &&
                RuntimeFullVersion != 0 && RuntimeFullVersion != SdkVersion)
            {
                system = IntPtr.Zero;
                result = InvokeInitialize(RuntimeFullVersion, out system);
            }

            if (!Succeeded(result) || system == IntPtr.Zero)
            {
                system = IntPtr.Zero;
                error = $"ADLXInitialize devolvió {result} (0x{result:X})";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            system = IntPtr.Zero;
            error = $"no se pudo llamar a ADLXInitialize: {ex.Message}";
            return false;
        }
    }

    private static int InvokeInitialize(ulong version, out IntPtr system)
    {
        if (Init2 != null)
            return Init2(version, out system, out _);
        if (Init != null)
            return Init(version, out system);
        system = IntPtr.Zero;
        return Fail;
    }

    public static int TerminateAdlx()
    {
        if (Terminate == null) return Fail;
        return Terminate();
    }

    public static int Release(IntPtr instance)
    {
        var fn = GetMethod<ReleaseFn>(instance, InterfaceRelease);
        return fn(instance);
    }

    public static int QueryInterface(IntPtr instance, string interfaceId, out IntPtr result)
    {
        IntPtr iid = Marshal.StringToHGlobalUni(interfaceId);
        try
        {
            var fn = GetMethod<QueryInterfaceFn>(instance, InterfaceQueryInterface);
            return fn(instance, iid, out result);
        }
        finally
        {
            Marshal.FreeHGlobal(iid);
        }
    }

    public static int GetGpus(IntPtr system, out IntPtr gpuList)
    {
        var fn = GetMethod<GetPtrOutFn>(system, SystemGetGPUs);
        return fn(system, out gpuList);
    }

    public static int GetGpuTuningServices(IntPtr system, out IntPtr tuningServices)
    {
        var fn = GetMethod<GetPtrOutFn>(system, SystemGetGPUTuningServices);
        return fn(system, out tuningServices);
    }

    public static uint GetGpuListSize(IntPtr gpuList)
    {
        var fn = GetMethod<UIntVoidFn>(gpuList, GpuListSize);
        return fn(gpuList);
    }

    public static int GetGpuAt(IntPtr gpuList, uint index, out IntPtr gpu)
    {
        var fn = GetMethod<UIntAtFn>(gpuList, GpuListAtGpu);
        return fn(gpuList, index, out gpu);
    }

    public static int GetGpuName(IntPtr gpu, out IntPtr ansiName)
    {
        var fn = GetMethod<GetPtrOutFn>(gpu, GpuName);
        return fn(gpu, out ansiName);
    }

    public static int GetGpuUniqueId(IntPtr gpu, out int uniqueId)
    {
        var fn = GetMethod<IntOutFn>(gpu, GpuUniqueId);
        return fn(gpu, out uniqueId);
    }

    public static int IsSupportedManualFanTuning(IntPtr tuningServices, IntPtr gpu, out bool supported)
    {
        var fn = GetMethod<GpuBoolQueryFn>(tuningServices, TuningIsSupportedManualFanTuning);
        int result = fn(tuningServices, gpu, out byte value);
        supported = value != 0;
        return result;
    }

    public static int GetManualFanTuning(IntPtr tuningServices, IntPtr gpu, out IntPtr manualFanTuningInterface)
    {
        var fn = GetMethod<GpuPtrOutFn>(tuningServices, TuningGetManualFanTuning);
        return fn(tuningServices, gpu, out manualFanTuningInterface);
    }

    public static int GetFanTuningRanges(IntPtr fanTuning, out AdlxIntRange speedRange, out AdlxIntRange temperatureRange)
    {
        var fn = GetMethod<GetFanTuningRangesFn>(fanTuning, FanGetFanTuningRanges);
        return fn(fanTuning, out speedRange, out temperatureRange);
    }

    public static int GetFanTuningStates(IntPtr fanTuning, out IntPtr states)
    {
        var fn = GetMethod<GetPtrOutFn>(fanTuning, FanGetFanTuningStates);
        return fn(fanTuning, out states);
    }

    public static int SetFanTuningStates(IntPtr fanTuning, IntPtr states)
    {
        var fn = GetMethod<PtrInFn>(fanTuning, FanSetFanTuningStates);
        return fn(fanTuning, states);
    }

    public static int IsSupportedZeroRpm(IntPtr fanTuning, out bool supported)
    {
        var fn = GetMethod<BoolQueryFn>(fanTuning, FanIsSupportedZeroRpm);
        int result = fn(fanTuning, out byte value);
        supported = value != 0;
        return result;
    }

    public static int GetZeroRpmState(IntPtr fanTuning, out bool enabled)
    {
        var fn = GetMethod<BoolQueryFn>(fanTuning, FanGetZeroRpmState);
        int result = fn(fanTuning, out byte value);
        enabled = value != 0;
        return result;
    }

    public static int SetZeroRpmState(IntPtr fanTuning, bool enabled)
    {
        var fn = GetMethod<BoolInFn>(fanTuning, FanSetZeroRpmState);
        return fn(fanTuning, (byte)(enabled ? 1 : 0));
    }

    public static uint GetStateListSize(IntPtr states)
    {
        var fn = GetMethod<UIntVoidFn>(states, StateListSize);
        return fn(states);
    }

    public static int GetStateAt(IntPtr states, uint index, out IntPtr state)
    {
        var fn = GetMethod<UIntAtFn>(states, StateListAt);
        return fn(states, index, out state);
    }

    public static int GetStateFanSpeed(IntPtr state, out int speed)
    {
        var fn = GetMethod<IntOutFn>(state, StateGetFanSpeed);
        return fn(state, out speed);
    }

    public static int SetStateFanSpeed(IntPtr state, int speed)
    {
        var fn = GetMethod<IntInFn>(state, StateSetFanSpeed);
        return fn(state, speed);
    }

    public static int GetStateTemperature(IntPtr state, out int temperature)
    {
        var fn = GetMethod<IntOutFn>(state, StateGetTemperature);
        return fn(state, out temperature);
    }

    public static int SetStateTemperature(IntPtr state, int temperature)
    {
        var fn = GetMethod<IntInFn>(state, StateSetTemperature);
        return fn(state, temperature);
    }

    private static T GetMethod<T>(IntPtr instance, int slot) where T : Delegate
    {
        if (instance == IntPtr.Zero)
            throw new InvalidOperationException("interfaz ADLX nula");
        IntPtr vtable = Marshal.ReadIntPtr(instance);
        if (vtable == IntPtr.Zero)
            throw new InvalidOperationException("vtable ADLX nula");
        IntPtr fn = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        if (fn == IntPtr.Zero)
            throw new InvalidOperationException($"slot {slot} de ADLX vacío");
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    // -------------------------------------------------------------------------
    // Structs y delegados nativos
    // -------------------------------------------------------------------------

    /// <summary>ADLX_IntRange (ADLXStructures.h): 3 enteros de 4 bytes = 12 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct AdlxIntRange
    {
        public int MinValue;
        public int MaxValue;
        public int Step;
    }

    // Funciones C exportadas: ADLX_CDECL_CALL.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxInitializeFn(ulong version, out IntPtr system);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxInitialize2Fn(ulong version, out IntPtr system, out IntPtr adlMapping);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxTerminateFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxQueryFullVersionFn(out ulong fullVersion);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxQueryVersionFn(out IntPtr version);

    // Métodos de interfaces: ADLX_STD_CALL (__stdcall; en x64 es la convención única).
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFn(IntPtr pThis);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceFn(IntPtr pThis, IntPtr interfaceId, out IntPtr ppInterface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPtrOutFn(IntPtr pThis, out IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GpuPtrOutFn(IntPtr pThis, IntPtr gpu, out IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GpuBoolQueryFn(IntPtr pThis, IntPtr gpu, out byte value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint UIntVoidFn(IntPtr pThis);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UIntAtFn(IntPtr pThis, uint index, out IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int IntOutFn(IntPtr pThis, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int IntInFn(IntPtr pThis, int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PtrInFn(IntPtr pThis, IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int BoolQueryFn(IntPtr pThis, out byte value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int BoolInFn(IntPtr pThis, byte value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFanTuningRangesFn(IntPtr pThis, out AdlxIntRange speedRange, out AdlxIntRange temperatureRange);
}
