using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WHPO.Core.Services.Fan;

/// <summary>
/// Estado real de PawnIO leído del registro en cada consulta.
///
/// No se usa <c>LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled</c> porque su
/// constructor estático cachea la versión UNA sola vez por proceso: si WinForge
/// arrancó sin el driver, después de instalarlo esa propiedad seguiría diciendo
/// que no está hasta reiniciar la app. Para el chequeo de la instalación (y para
/// el aviso del monitor de sensores) hace falta leer el estado actual.
///
/// LHM sí sigue usando su caché para cargar los módulos, así que después de
/// instalar PawnIO hay que reiniciar WinForge para que las lecturas del CPU
/// empiecen a funcionar. La UI lo avisa.
/// </summary>
internal static class PawnIoStatus
{
    private const string UninstallKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO";

    private const string ServiceName = "PawnIO";
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceRunning = 4;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    /// <summary>True si PawnIO está registrado en el sistema en este momento.</summary>
    public static bool IsInstalled => TryGetVersion(out _);

    /// <summary>
    /// True si el servicio del driver PawnIO está corriendo AHORA. Es lo que decide si
    /// LibreHardwareMonitor puede leer la temperatura del CPU: un desinstalador que borra
    /// el registro pero deja el driver cargado (o al revés) no cambia la lectura real.
    /// </summary>
    public static bool IsServiceRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;

        IntPtr scm = IntPtr.Zero;
        IntPtr service = IntPtr.Zero;
        try
        {
            scm = OpenSCManagerW(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero) return false;

            service = OpenServiceW(scm, ServiceName, ServiceQueryStatus);
            if (service == IntPtr.Zero) return false;

            var status = new SERVICE_STATUS();
            return QueryServiceStatus(service, ref status) && status.dwCurrentState == ServiceRunning;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (service != IntPtr.Zero) CloseServiceHandle(service);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// Lee la versión instalada del registro. Prueba la vista de 64 y de 32 bits
    /// porque el instalador puede registrar la entrada en cualquiera de las dos.
    /// </summary>
    public static bool TryGetVersion(out string? version)
    {
        if (!OperatingSystem.IsWindows())
        {
            version = null;
            return false;
        }

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey(UninstallKey);
                if (key?.GetValue("DisplayVersion") is string text && Version.TryParse(text, out _))
                {
                    version = text;
                    return true;
                }
            }
            catch
            {
                // Sin acceso a esa vista del registro: se prueba la otra.
            }
        }

        version = null;
        return false;
    }
}
