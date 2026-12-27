using LibreHardwareMonitor.Hardware;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services.Fan;

/// <summary>
/// Punto único donde FanControlService pide un handle de ESCRITURA para un
/// ventilador de GPU, según el fabricante:
///
///  - NVIDIA: no hace falta nada — LHM escribe por NVAPI (NvAPI_GPU_SetCoolerLevels)
///    y arma el canal de control siempre que el driver exponga los cooler settings.
///  - AMD: las placas modernas (RDNA, RX 5000/6000/7000) van por ADLX
///    (amdadlx64.dll, fan tuning manual), el mismo camino que usa FanControl. ADL
///    Overdrive5 (atiadlxx.dll) queda como respaldo para GCN o drivers sin ADLX.
///  - Intel (Arc): LHM sólo puede LEER (IGCL no tiene canal de control en LHM); este
///    backend agrega la escritura por IGCL (ctlFanSetFixedSpeedMode).
///
/// Es el equivalente, dentro del proyecto, de lo que FanControl resuelve con
/// NvAPIWrapper / ADLXWrapper / IntelCtlLibrary: en vez de wrappers de terceros se
/// habla directo con las mismas librerías del driver (nvapi/amdadlx64/atiadlxx/ControlLib),
/// que es lo que el proyecto ya hace con PawnIO y con LHM.
/// La UI no cambia: los canales que aparecen como "Solo lectura" pasan a ser
/// controlables y el resto del servicio (curvas, manual, calibración, auto) sigue igual.
/// </summary>
internal static class GpuFanVendor
{
    /// <summary>
    /// Handle de escritura para el ventilador <paramref name="fanIndex"/> de la GPU,
    /// o null si el fabricante no ofrece un backend propio para ese canal.
    /// </summary>
    public static IFanWriteHandle? TryGetWriteHandle(IHardware gpu, int fanIndex, ILoggingService log)
    {
        try
        {
            return gpu.HardwareType switch
            {
                HardwareType.GpuIntel => IntelFanAccess.TryGetWriteHandle(gpu, fanIndex, log),
                HardwareType.GpuAmd => AmdAdlxFanAccess.TryGetWriteHandle(gpu, fanIndex, log)
                                       ?? AmdFanAccess.TryGetWriteHandle(gpu, fanIndex, log),
                _ => null
            };
        }
        catch
        {
            // Un backend de terceros nunca debe tumbar el listado de ventiladores.
            return null;
        }
    }

    /// <summary>
    /// Handle ADLX para una GPU AMD, o null si ADLX no controla esa placa. Se usa
    /// cuando LHM ya publica un canal de control por Overdrive5: en RDNA ese handle
    /// acepta la escritura pero el driver la ignora, así que ADLX tiene prioridad
    /// en el mismo canal (mismo id de sensor Control).
    /// </summary>
    public static IFanWriteHandle? TryGetAmdAdlxHandle(IHardware gpu, int fanIndex, ILoggingService log)
    {
        try
        {
            if (gpu.HardwareType != HardwareType.GpuAmd) return null;
            return AmdAdlxFanAccess.TryGetWriteHandle(gpu, fanIndex, log);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Estado del backend propio del fabricante (para el diagnóstico del log): dice
    /// si la GPU queda en solo lectura por el driver, por la tarjeta o porque el
    /// backend ni está disponible.
    /// </summary>
    public static string DescribeBackend(IHardware gpu, ILoggingService log)
    {
        try
        {
            return gpu.HardwareType switch
            {
                HardwareType.GpuIntel => $"IGCL: {IntelFanAccess.DescribeBackend(gpu, log)}",
                HardwareType.GpuAmd => $"ADLX: {AmdAdlxFanAccess.DescribeBackend(gpu, log)} | " +
                                       $"ADL (respaldo): {AmdFanAccess.DescribeBackend(gpu, log)}",
                HardwareType.GpuNvidia => "NVAPI vía LibreHardwareMonitor",
                _ => "sin backend"
            };
        }
        catch (Exception ex)
        {
            return $"backend no disponible ({ex.Message})";
        }
    }

    /// <summary>
    /// Descarta las sesiones abiertas (IGCL/ADLX/ADL). Se usa tras salir de una
    /// suspensión o al reabrir el hardware: los handles del driver dejan de ser válidos.
    /// </summary>
    public static void ResetSessions()
    {
        try { IntelFanAccess.ResetSession(); } catch { }
        try { AmdAdlxFanAccess.ResetSession(); } catch { }
        try { AmdFanAccess.ResetSession(); } catch { }
    }

    public static void Dispose()
    {
        try { IntelFanAccess.Dispose(); } catch { }
        try { AmdAdlxFanAccess.Dispose(); } catch { }
        try { AmdFanAccess.Dispose(); } catch { }
    }
}
