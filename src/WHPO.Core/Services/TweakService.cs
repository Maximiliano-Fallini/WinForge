using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.Win32;
using System.Management;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services;

/// <summary>
/// Implementación del servicio de tweaks del sistema.
/// Aplica y revierte modificaciones al registro, servicios y configuraciones de Windows.
/// Basado en los tweaks de herramientas de la comunidad
/// </summary>
public class TweakService : ITweakService
{
    private readonly ILoggingService _loggingService;
    private readonly Dictionary<string, TweakDefinition> _tweaks;

    // Progreso "ambient" para reportar los comandos reales al ejecutar un tweak
    // (estilo consola). Se setea al inicio de Apply y se limpia al final;
    // los helpers de registro/comandos reportan a él si está activo.
    private IProgress<string>? _progress;

    public event Action<string, bool>? TweakStateChanged;

    public TweakService(ILoggingService loggingService)
    {
        _loggingService = loggingService;
        _tweaks = BuildTweaksDictionary();
        _loggingService.LogInfo($"TweakService inicializado con {_tweaks.Count} tweaks del sistema");
    }

    public List<TweakDefinition> GetAllTweaks() => new(_tweaks.Values);

    /// <summary>
    /// Invalida las cachés de verificación de desinstalación (Appx / Game Bar)
    /// para que una re-detección consulte el estado real del sistema.
    /// </summary>
    public void InvalidateAppxChecks()
    {
        lock (_checkStateLock)
        {
            _appxCheckCache.Clear();
            _gameBarCheckStamp = DateTime.MinValue;
            _gameBarPackageMissing = false;
        }
    }

    /// <summary>
    /// Consulta el estado de instalación de TODOS los paquetes Appx de debloat en
    /// UN solo Get-AppxPackage y rellena la caché. Sin esto, la detección haría un
    /// proceso PowerShell por app (lento con decenas de apps).
    /// </summary>
    public void WarmUpAppxChecks()
    {
        lock (_checkStateLock)
        {
            var now = DateTime.Now;
            var stale = _appxPackageIds.Where(id =>
                !_appxCheckCache.TryGetValue(id, out var c) || (now - c.Stamp).TotalSeconds >= 10).ToList();
            if (stale.Count == 0) return;

            var result = RunCommandAsync("powershell",
                "-Command \"Get-AppxPackage | Select-Object -ExpandProperty Name\"").GetAwaiter().GetResult();
            if (!result.Success) return; // si falla, se deja la caché vacía y cada check individual lo reintenta

            var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in result.Message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                installed.Add(line.Trim());

            foreach (var id in stale)
                _appxCheckCache[id] = (now, !installed.Contains(id));
            // Game Bar no se pre-carga acá: su check mira el paquete de TODOS los
            // usuarios y el aprovisionamiento (ver IsGameBarPackageMissing).
        }
    }

    public bool IsTweakApplied(string tweakId)
    {
        if (!_tweaks.TryGetValue(tweakId, out var tweak)) return false;
        try
        {
            return tweak.CheckApplied();
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"Error verificando estado de tweak {tweakId}", ex);
            return false;
        }
    }

    /// <summary>
    /// Verifica si la aplicación asociada a un tweak está instalada. Si el tweak
    /// no depende de una app (AppInstalled null), devuelve siempre true = aplicable.
    /// </summary>
    public bool IsTweakAppInstalled(string tweakId)
    {
        if (!_tweaks.TryGetValue(tweakId, out var tweak)) return true;
        try
        {
            return tweak.AppInstalled?.Invoke() ?? true;
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"Error verificando instalación de app de {tweakId}", ex);
            return true; // si falla, asumir aplicable
        }
    }

    public async Task<TweakResult> ApplyTweakAsync(string tweakId, IProgress<string>? progress = null)
    {
        if (!_tweaks.TryGetValue(tweakId, out var tweak))
        {
            return new TweakResult(false, $"Tweak no encontrado: {tweakId}");
        }

        // Guardarraíl de versión: un tweak de Windows 11 no se aplica en Windows 10
        // (antes se ejecutaba igual y quedaba un "listo" que no cambiaba nada).
        if (!WindowsCapabilities.Supports(tweak.Support))
        {
            _loggingService.LogWarning($"Tweak omitido por versión de Windows: {tweak.Name} ({tweak.Compatibility})");
            return new TweakResult(false, $"No aplicable: {tweak.Name} requiere {tweak.Compatibility}.");
        }

        _progress = progress;
        try
        {
            _loggingService.LogInfo($"Aplicando tweak: {tweak.Name}");
            var result = await tweak.ApplyAction();

            if (result.Success)
            {
                _loggingService.LogInfo($"Tweak aplicado correctamente: {tweak.Name}");
                TweakStateChanged?.Invoke(tweakId, true);
            }
            else
            {
                _loggingService.LogWarning($"Tweak falló: {tweak.Name} - {result.Message}");
            }

            return result;
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"Error aplicando tweak {tweakId}", ex);
            return new TweakResult(false, ex.Message);
        }
        finally
        {
            _progress = null;
        }
    }

 // ====== Utilidades ======

    private void Report(string message) => _progress?.Report(message);

    private static string HiveName(RegistryHive hive) => hive switch
    {
        RegistryHive.LocalMachine => "HKLM:",
        RegistryHive.CurrentUser => "HKCU:",
        _ => hive.ToString()
    };

    private static string FormatValue(object value) => value switch
    {
        string s => $"\"{s}\"",
        byte[] b => $"0x{BitConverter.ToString(b).Replace("-", "")}",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
    };

    /// <summary>
    /// Reporta el comando en estilo cmd. Los scripts largos de PowerShell se recortan
    /// para que la línea de la consola siga siendo legible.
    /// </summary>
    private void ReportCommand(string command, string args)
    {
        if (_progress == null) return;
        const int maxLen = 160;
        var display = args.Length > maxLen ? args[..maxLen] + " …" : args;
        Report($"> {command} {display}".TrimEnd());
    }

    private async Task<TweakResult> RunCommandAsync(string command, string args = "")
    {
        try
        {
            // IMPORTANTE: NO usar Verb="runas" con UseShellExecute=false: Process.Start lanza
            // InvalidOperationException y TODOS los tweaks fallarían. La app ya corre elevada
            // (app.manifest: requireAdministrator), así que la elevación no es necesaria.
            // PowerShell se resuelve al nativo (Sysnative) para que la app x86 no use el stub de 32 bits.
            var executable = command.Equals("powershell", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(RepairService.NativeSystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
                : command;

            ReportCommand(command, args);

            // Sin -NoProfile el perfil de PowerShell del usuario puede cambiar el exit code
            // (ej. $ErrorActionPreference='Stop' convierte errores no terminantes en fatales).
            // -OutputFormat Text: los errores de cmdlet en formato XML (clixml)
            // son ilegibles en la consola ("#< CLIXML ..."); en texto plano se
            // entiende qué falló.
            var effectiveArgs = command.Equals("powershell", StringComparison.OrdinalIgnoreCase)
                ? "-NoProfile -NonInteractive -OutputFormat Text " + args
                : args;

            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = effectiveArgs,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process == null)
                return new TweakResult(false, "No se pudo iniciar el proceso.");

            // Leer ambas salidas en paralelo para evitar deadlock si el buffer se llena
            // (ej: Get-AppxPackage -AllUsers devuelve mucho texto).
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            // ConfigureAwait(false) es CRÍTICO: si un llamador bloquea sincrónicamente
            // desde el hilo de UI (GetAwaiter.GetResult), los awaits de acá no deben
            // volver al contexto de UI o se produce un deadlock (la UI congelada espera
            // la continuación que solo la UI puede ejecutar).
            await process.WaitForExitAsync().ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                // El stderr suele venir vacío (scripts con exit explícito o
                // SilentlyContinue): caer a stdout para no devolver un
                // "Exit code 1: " pelado que no dice nada en la consola.
                var detail = error.Trim();
                if (string.IsNullOrEmpty(detail)) detail = output.Trim();
                if (string.IsNullOrEmpty(detail)) detail = "sin salida del comando";
                if (detail.Length > 600) detail = detail[..600] + " …";
                return new TweakResult(false, $"Exit code {process.ExitCode}: {detail}");
            }

            return new TweakResult(true, string.IsNullOrEmpty(output) ? "OK" : output.Trim());
        }
        catch (Exception ex)
        {
            return new TweakResult(false, ex.Message);
        }
    }

    private static RegistryKey? GetBaseKey(RegistryHive hive)
    {
        // Usar la vista de 64 bits EXPLÍCITA: la app es x86 y, si no, Registry.LocalMachine
        // se abre en la vista 32 bits (Wow6432Node) y los tweaks escribirían en el hive equivocado.
        return hive switch
        {
            RegistryHive.LocalMachine => RegistryKey.OpenBaseKey(hive, RegistryView.Registry64),
            RegistryHive.CurrentUser => RegistryKey.OpenBaseKey(hive, RegistryView.Registry64),
            _ => null
        };
    }

    private static bool CheckRegistryValue(RegistryHive hive, string path, string name, object expectedValue)
    {
        try
        {
            var baseKey = GetBaseKey(hive);
            if (baseKey == null) return false;
            using var key = baseKey.OpenSubKey(path);
            if (key == null) return false;
            var value = key.GetValue(name);
            if (value == null) return false;
            if (value.Equals(expectedValue)) return true;
            // Normalización numérica: REG_DWORD devuelve int y REG_QWORD devuelve
            // long; int 1 != long 1 con Equals, así que un tweak que escribe QWord
            // (ej. RealTimeIsUniversal de UTC) nunca se detectaba como aplicado.
            if (IsNumericType(value.GetType()) && IsNumericType(expectedValue.GetType()))
            {
                try { return Convert.ToInt64(value) == Convert.ToInt64(expectedValue); }
                catch { }
            }
            return false;
        }
        catch { return false; }
    }

    private static bool IsNumericType(Type type) => type == typeof(int) || type == typeof(uint)
        || type == typeof(long) || type == typeof(ulong) || type == typeof(short)
        || type == typeof(ushort) || type == typeof(byte) || type == typeof(sbyte);

    /// <summary>True si el valor de registro (numérico) supera el mínimo dado.</summary>
    private static bool CheckRegistryValueGreaterThan(RegistryHive hive, string path, string name, long minExclusive)
    {
        try
        {
            var baseKey = GetBaseKey(hive);
            if (baseKey == null) return false;
            using var key = baseKey.OpenSubKey(path);
            if (key == null) return false;
            var value = key.GetValue(name);
            if (value == null) return false;
            return Convert.ToInt64(value) > minExclusive;
        }
        catch { return false; }
    }

    private TweakResult SetRegistryValue(RegistryHive hive, string path, string name, object value, RegistryValueKind kind)
    {
        Report($"Set-ItemProperty -Path \"{HiveName(hive)}{path}\" -Name \"{name}\" -Value {FormatValue(value)} -Type {kind}");
        try
        {
            var baseKey = GetBaseKey(hive);
            if (baseKey == null)
                return new TweakResult(false, $"Hive no soportado: {hive}");
            using var key = baseKey.CreateSubKey(path);
            if (key == null)
                return new TweakResult(false, $"No se pudo abrir/crear la clave: {path}");
            key.SetValue(name, value, kind);
            return new TweakResult(true, "OK");
        }
        catch (Exception ex)
        {
            return new TweakResult(false, ex.Message);
        }
    }

 /// <summary>
 /// Aplica múltiples valores de registro en una sola operación.
 /// </summary>
    private TweakResult SetMultipleRegistryValues(params (RegistryHive hive, string path, string name, object value, RegistryValueKind kind)[] entries)
    {
        foreach (var (hive, path, name, value, kind) in entries)
        {
            var result = SetRegistryValue(hive, path, name, value, kind);
            if (!result.Success) return result;
        }
        return new TweakResult(true, "OK");
    }

    /// <summary>
    /// Verifica si al menos uno de varios valores de registro coincide.
    /// </summary>
    private static bool CheckAnyRegistryValue(params (RegistryHive hive, string path, string name, object value)[] entries)
    {
        foreach (var (hive, path, name, value) in entries)
        {
            if (CheckRegistryValue(hive, path, name, value)) return true;
        }
        return false;
    }

    /// <summary>
    /// "Aplicado" = BitLocker no protege el volumen del sistema: ProtectionStatus
    /// OFF vía WMI (Win32_EncryptableVolume.GetProtectionStatus), o el namespace/
 /// volumen no existe (ediciones sin BitLocker). Ante cualquier fallo devuelve
 /// false para que el apply idempotente decida.
 /// </summary>
    private static bool IsBitLockerOff()
    {
        try
        {
            var drive = Environment.GetEnvironmentVariable("SystemDrive");
            if (string.IsNullOrEmpty(drive)) drive = "C:";
            using var searcher = new ManagementObjectSearcher(
                @"root\cimv2\security\microsoftvolumeencryption",
                $"SELECT * FROM Win32_EncryptableVolume WHERE DriveLetter='{drive.TrimEnd('\\')}'");
            using var results = searcher.Get();
            using var vol = results.Cast<ManagementObject>().FirstOrDefault();
            if (vol == null) return true; // sin proveedor WMI / sin volumen: BitLocker no disponible
            var args = new object[1];
            var ret = Convert.ToUInt32(vol.InvokeMethod("GetProtectionStatus", args));
            if (ret != 0) return false; // fallo del método WMI
            return Convert.ToUInt32(args[0]) == 0; // 0 = ProtectionOff
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Detecta si store.db tiene el deny de Everyone (S-1-1-0) que aplica el tweak.
    /// Lee el ACL directo (sin spawn de procesos) y por SID (independiente del idioma).
    /// </summary>
    private static bool IsStoreSearchBlocked()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Packages\Microsoft.WindowsStore_8wekyb3d8bbwe\LocalState\store.db");
            if (!File.Exists(path)) return false;

            var acl = new FileInfo(path).GetAccessControl();
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Deny
                    && (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl
                    && rule.IdentityReference.Value == "S-1-1-0")
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True si O&O ShutUp10++ está instalado (ruta 64 o 32 bits).</summary>
    private static bool IsOosu10Installed()
        => File.Exists(@"C:\Program Files\O&O ShutUp10\OOSU10.exe")
           || File.Exists(@"C:\Program Files (x86)\O&O ShutUp10\OOSU10.exe");

    /// <summary>
    /// Detecta si la lista de bloqueo de Adobe está activa: el tweak agrega el
    /// marcador "#New Ver" y la lista de dominios al final del archivo hosts.
    /// </summary>
    private static bool IsAdobeHostsBlocked()
    {
        try
        {
            var hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
            if (!File.Exists(hosts)) return false;
            foreach (var line in File.ReadLines(hosts))
            {
                if (line.Contains("#New Ver", StringComparison.Ordinal)) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Detecta si un producto está instalado: carpetas en Program Files o entradas
    /// de desinstalación (HKLM 64/32 bits y HKCU) cuyo DisplayName contenga alguno
    /// de los nombres dados. Sirve para los tweaks que solo aplican si el software
    /// existe (Razer, Adobe, etc.): si no está instalado, la página lo muestra como
    /// "No instalada" en vez de "no aplicado".
    /// </summary>
    private static bool IsProductInstalled(params string[] names)
    {
        foreach (var dir in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                 })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            try
            {
                foreach (var name in names)
                {
                    if (Directory.Exists(Path.Combine(dir, name))) return true;
                }
            }
            catch { }
        }

        bool HasMatch(RegistryKey? uninstall)
        {
            if (uninstall == null) return false;
            foreach (var sub in uninstall.GetSubKeyNames())
            {
                using var app = uninstall.OpenSubKey(sub);
                var display = app?.GetValue("DisplayName") as string;
                if (string.IsNullOrEmpty(display)) continue;
                foreach (var name in names)
                {
                    if (display.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        try
        {
            // HKLM vista 64 bits + vista 32 bits (WOW6432Node): la app es x86 y,
            // si no, Registry.LocalMachine abriría solo la vista 32 bits.
            using var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using (var uninstall64 = lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
            {
                if (HasMatch(uninstall64)) return true;
            }
            using (var uninstall32 = lm.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"))
            {
                if (HasMatch(uninstall32)) return true;
            }
            using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using (var uninstallUser = hkcu.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
            {
                if (HasMatch(uninstallUser)) return true;
            }
        }
        catch { }
        return false;
    }

    // ====== Diccionario de Tweaks (Solo ) ======

    // Tweaks que solo tienen efecto en Windows 11 (o en una build concreta de 11).
    // Acá vive el requisito; la etiqueta de compatibilidad y el bloqueo al aplicar
    // salen de este mapa, así que no hay que repetirlo en cada definición. En
    // Windows 10 la UI los muestra deshabilitados con "Solo Windows 11" y
    // ApplyTweakAsync los rechaza.
    private static readonly Dictionary<string, WindowsSupport> SupportById = new()
    {
        // Widgets, "Finalizar tarea" en la barra, recomendados de la Store en el
        // Inicio: funciones que Windows 11 agregó; en Windows 10 no existen.
        ["WPFTweaksWidget"] = WindowsSupport.Windows11,
        ["WPFTweaksEndTaskOnTaskbar"] = WindowsSupport.Windows11,
        ["WPFTweaksDisableStoreSearch"] = WindowsSupport.Windows11,
        ["WPFTweaksRemoveHomeAndGallery"] = WindowsSupport.Windows11,
        ["WPFTweaksRightClickMenu"] = WindowsSupport.Windows11,
        // Eliminar Edge: el truco del archivo dummy apunta a SystemApps\Microsoft.
        // MicrosoftEdge_8wekyb3d8bbwe, que en Windows 10 es la carpeta del Edge legado.
        ["WPFTweaksRemoveEdge"] = WindowsSupport.Windows11,
        // IA de Windows (Copilot/Recall/CoreAI): Windows 11 (Copilot desde 22H2).
        ["WPFTweaksWindowsAI"] = WindowsSupport.Windows11,
        // Diseño de Inicio previo al nuevo de 25H2: solo existe en 25H2.
        ["WPFTweaksRevertStartMenu"] = WindowsSupport.Windows11_25H2,
    };

    private Dictionary<string, TweakDefinition> BuildTweaksDictionary()
    {
        var dict = new Dictionary<string, TweakDefinition>();

        // ===== ESSENTIAL TWEAKS =====

        AddTweak(dict, "WPFTweaksActivity", "Historial de actividad - Desactivar",
            "Borra documentos recientes, portapapeles e historial de ejecución.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0, RegistryValueKind.DWord))));

        AddTweak(dict, "WPFTweaksHiber", "Hibernación - Desactivar",
            "La hibernación está pensada para portátiles. Realmente nunca debería usarse en escritorios.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"System\CurrentControlSet\Control\Session Manager\Power", "HibernateEnabled", 0),
            () => Task.Run(() =>
            {
                var regResult = SetMultipleRegistryValues(
                    (RegistryHive.LocalMachine, @"System\CurrentControlSet\Control\Session Manager\Power", "HibernateEnabled", 0, RegistryValueKind.DWord),
                    (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FlyoutMenuSettings", "ShowHibernateOption", 0, RegistryValueKind.DWord));
                if (!regResult.Success) return regResult;
                return RunCommandAsync("powercfg.exe", "/hibernate off").Result;
            }));

        AddTweak(dict, "WPFTweaksWidget", "Widgets - Quitar",
            "Elimina los molestos widgets en la parte inferior izquierda de la barra de tareas.",
            "Compatible con Windows 10/11", true, "Debloat", true,
            () => false,
            () => RunCommandAsync("powershell", "-Command \"Get-Process *Widget* | Stop-Process -Force; Get-AppxPackage Microsoft.WidgetsPlatformRuntime -AllUsers | Remove-AppxPackage -AllUsers; Get-AppxPackage MicrosoftWindows.Client.WebExperience -AllUsers | Remove-AppxPackage -AllUsers\""),
            () => !IsAppxPackageMissing("Microsoft.WidgetsPlatformRuntime") || !IsAppxPackageMissing("MicrosoftWindows.Client.WebExperience"));
        _appxPackageIds.Add("Microsoft.WidgetsPlatformRuntime");
        _appxPackageIds.Add("MicrosoftWindows.Client.WebExperience");

        AddTweak(dict, "WPFTweaksRevertStartMenu", "Diseño anterior del menú Inicio - Activar",
            "Restaura el diseño antiguo del menú Inicio anterior al despliegue gradual del nuevo en 25H2. En versiones nuevas de Windows no funcionará.",
            "Compatible con Windows 11 25H2", true, "Tweaks esenciales", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\ControlSet001\Control\FeatureManagement\Overrides\8\3036241548", "EnabledState", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\ControlSet001\Control\FeatureManagement\Overrides\8\3036241548", "EnabledState", 1, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksDisableStoreSearch", "Resultados recomendados de Microsoft Store - Desactivar",
            "No mostrará apps recomendadas de Microsoft Store al buscar en el menú Inicio.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", false,
            () => IsStoreSearchBlocked(),
            () => RunCommandAsync("powershell", "-Command \"icacls \\\"$Env:LocalAppData\\Packages\\Microsoft.WindowsStore_8wekyb3d8bbwe\\LocalState\\store.db\\\" /deny *S-1-1-0:F\""));

        AddTweak(dict, "WPFTweaksLocation", "Seguimiento de ubicación - Desactivar",
            "Desactiva el seguimiento de ubicación.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location", "Value", "Deny"),
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Sensor\Overrides\{BFA794E4-F964-4FDB-90F6-51056BFE4B44}", "SensorPermissionState", 0),
                (RegistryHive.LocalMachine, @"SYSTEM\Maps", "AutoUpdateEnabled", 0)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location", "Value", "Deny", RegistryValueKind.String),
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Sensor\Overrides\{BFA794E4-F964-4FDB-90F6-51056BFE4B44}", "SensorPermissionState", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SYSTEM\Maps", "AutoUpdateEnabled", 0, RegistryValueKind.DWord))));

        AddTweak(dict, "WPFTweaksServices", "Servicios - Configurar en Manual",
            "Configura algunos servicios en Manual y ajusta SvcHostSplitThresholdInKB para reducir significativamente la cantidad de procesos svchost.exe.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            // "Aplicado" = el efecto del tweak está presente: DiagTrack deshabilitado
            // (Start=4) o el umbral de división de svchost ajustado según la RAM real
            // (por defecto es 384000 KB; el tweak lo sube a la memoria del equipo).
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start", 4)
                || CheckRegistryValueGreaterThan(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "SvcHostSplitThresholdInKB", 384000),
            () => Task.Run(() =>
            {
                var regResult = SetRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "SvcHostSplitThresholdInKB", GetTotalMemoryKB(), RegistryValueKind.DWord);
                if (!regResult.Success) return regResult;
                return RunCommandAsync("powershell", "-Command \"Set-Service -Name CscService -StartupType Disabled; Set-Service -Name DiagTrack -StartupType Disabled; Set-Service -Name MapsBroker -StartupType Manual; Set-Service -Name StorSvc -StartupType Manual; Set-Service -Name SharedAccess -StartupType Disabled\"").Result;
            }));

        AddTweak(dict, "WPFTweaksBraveDebloat", "Brave Browser - Desbloat",
            "Desactiva varias molestias como Brave Rewards, Leo AI, Crypto Wallet y VPN.",
            "Requiere Brave Browser instalado", true, "Debloat", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveRewardsDisabled", 1),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveWalletDisabled", 1),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "MetricsReportingEnabled", 0)),
            () => RunCommandAsync("powershell", "-Command \"$regPath = 'HKLM:\\SOFTWARE\\Policies\\BraveSoftware\\Brave'; if (-not (Test-Path $regPath)) { New-Item -Path $regPath -Force }; Set-ItemProperty -Path $regPath -Name BraveRewardsDisabled -Value 1 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name BraveWalletDisabled -Value 1 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name BraveVPNDisabled -Value 1 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name BraveAIChatEnabled -Value 0 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name BraveStatsPingEnabled -Value 0 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name BraveNewsDisabled -Value 1 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name BraveTalkDisabled -Value 1 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name TorDisabled -Value 1 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name BraveP3AEnabled -Value 0 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name UrlKeyedAnonymizedDataCollectionEnabled -Value 0 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name SafeBrowsingExtendedReportingEnabled -Value 0 -Type DWord -Force; Set-ItemProperty -Path $regPath -Name MetricsReportingEnabled -Value 0 -Type DWord -Force; Write-Output 'Brave debloat aplicado'\""),
            () => Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BraveSoftware"))
                || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "BraveSoftware")));

        AddTweak(dict, "WPFTweaksChromeDebloat", "Google Chrome - Desbloat",
            "Desactiva telemetría, apps en segundo plano, avisos de navegador predeterminado y comentarios en Google Chrome.",
            "Requiere Google Chrome instalado", true, "Debloat", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "MetricsReportingEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "BackgroundModeEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "DefaultBrowserSettingEnabled", 0)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "MetricsReportingEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "BackgroundModeEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "DefaultBrowserSettingEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "UserFeedbackAllowed", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "SafeBrowsingExtendedReportingEnabled", 0, RegistryValueKind.DWord))),
            () => Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome"))
                || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome")));

        AddTweak(dict, "WPFTweaksFirefoxDebloat", "Mozilla Firefox - Desbloat",
            "Desactiva telemetría, estudios, Pocket, comandos de comentarios y avisos de navegador predeterminado en Firefox.",
            "Requiere Mozilla Firefox instalado", true, "Debloat", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Mozilla\Firefox", "DisableTelemetry", 1),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Mozilla\Firefox", "DisablePocket", 1)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Mozilla\Firefox", "DisableTelemetry", 1, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Mozilla\Firefox", "DisableFirefoxStudies", 1, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Mozilla\Firefox", "DisablePocket", 1, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Mozilla\Firefox", "DisableFeedbackCommands", 1, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Mozilla\Firefox", "DontCheckDefaultBrowser", 1, RegistryValueKind.DWord))),
            () => Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Mozilla Firefox"))
                || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Mozilla Firefox")));

        AddTweak(dict, "WPFTweaksOperaDebloat", "Opera - Desbloat",
            "Desactiva telemetría, apps en segundo plano, avisos de navegador predeterminado y comentarios en Opera.",
            "Requiere Opera instalado", true, "Debloat", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Opera Software\Opera Stable", "MetricsReportingEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Opera Software\Opera Stable", "BackgroundModeEnabled", 0)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Opera Software\Opera Stable", "MetricsReportingEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Opera Software\Opera Stable", "BackgroundModeEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Opera Software\Opera Stable", "DefaultBrowserSettingEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Opera Software\Opera Stable", "UserFeedbackAllowed", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Opera Software\Opera Stable", "SafeBrowsingExtendedReportingEnabled", 0, RegistryValueKind.DWord))),
            () => Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Opera"))
                || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Opera")));


        AddTweak(dict, "WPFTweaksDisableWarningForUnsignedRdp", "Advertencias de archivos RDP sin firmar - Desactivar",
            "Desactiva las advertencias al lanzar archivos RDP sin firmar introducidas en las últimas actualizaciones.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services\Client", "RedirectionWarningDialogVersion", 1),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Terminal Server Client", "RdpLaunchConsentAccepted", 1)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services\Client", "RedirectionWarningDialogVersion", 1, RegistryValueKind.DWord),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Terminal Server Client", "RdpLaunchConsentAccepted", 1, RegistryValueKind.DWord))));

        AddTweak(dict, "WPFTweaksEdgeDebloat", "Microsoft Edge - Desbloat",
            "Desactiva varias opciones de telemetría, popups y otras molestias en Edge.",
            "Requiere Microsoft Edge instalado", true, "Debloat", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\EdgeUpdate", "CreateDesktopShortcutDefault", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "PersonalizationReportingEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ShowRecommendationsEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "HideFirstRunExperience", 1),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "UserFeedbackAllowed", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ConfigureDoNotTrack", 1),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "AlternateErrorPagesEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeCollectionsEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeShoppingAssistantEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "MicrosoftEdgeInsiderPromotionEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ShowMicrosoftRewards", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "WebWidgetAllowed", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "DiagnosticData", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeAssetDeliveryServiceEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "WalletDonationEnabled", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "DefaultBrowserSettingsCampaignEnabled", 0)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\EdgeUpdate", "CreateDesktopShortcutDefault", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "PersonalizationReportingEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ShowRecommendationsEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "HideFirstRunExperience", 1, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "UserFeedbackAllowed", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ConfigureDoNotTrack", 1, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "AlternateErrorPagesEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeCollectionsEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeShoppingAssistantEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "MicrosoftEdgeInsiderPromotionEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ShowMicrosoftRewards", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "WebWidgetAllowed", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "DiagnosticData", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeAssetDeliveryServiceEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "WalletDonationEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "DefaultBrowserSettingsCampaignEnabled", 0, RegistryValueKind.DWord),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge\ExtensionInstallBlocklist", "1", "ofefcgjbeghpigppfmkologfjadafddi", RegistryValueKind.String))),
            () => Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge"))
                || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge")));

        AddTweak(dict, "WPFTweaksConsumerFeatures", "ConsumerFeatures - Desactivar",
            "Detiene instalaciones promocionadas de apps y reduce sugerencias de Microsoft Store.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksTelemetry", "Telemetría - Desactivar",
            "Desactiva la telemetría de Microsoft.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy", "HasAccepted", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Input\TIPC", "Enabled", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1),
                (RegistryHive.CurrentUser, @"Software\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1),
                (RegistryHive.CurrentUser, @"Software\Microsoft\InputPersonalization\TrainedDataStore", "HarvestContacts", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackProgs", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0)),
            () => Task.Run(() =>
            {
                var regResult = SetMultipleRegistryValues(
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy", "HasAccepted", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Input\TIPC", "Enabled", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\InputPersonalization\TrainedDataStore", "HarvestContacts", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0, RegistryValueKind.DWord),
                    (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackProgs", 0, RegistryValueKind.DWord),
                    (RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0, RegistryValueKind.DWord));
                if (!regResult.Success) return regResult;
                return RunCommandAsync("powershell", "-Command \"Set-MpPreference -SubmitSamplesConsent 2; Set-Service -Name diagtrack -StartupType Disabled; Set-Service -Name wermgr -StartupType Disabled; [Environment]::SetEnvironmentVariable('POWERSHELL_TELEMETRY_OPTOUT', '1', 'Machine'); Remove-ItemProperty -Path 'HKCU:\\Software\\Microsoft\\Siuf\\Rules' -Name PeriodInNanoSeconds -ErrorAction SilentlyContinue\"").Result;
            }));

        AddTweak(dict, "WPFTweaksDeliveryOptimization", "Optimización de entrega - Desactivar",
            "Evita que Windows use tu ancho de banda para subir actualizaciones a otros equipos en internet o red local.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksRemoveEdge", "Microsoft Edge - Eliminar",
            "Desinstala Microsoft Edge creando un archivo dummy MicrosoftEdge.exe que engaña al desinstalador oficial para una eliminación a nivel de sistema.",
            "Requiere precaución", true, "Debloat", true,
            () => false,
            () => RunCommandAsync("powershell", "-Command \"$Path = Resolve-Path -Path \\\"$Env:ProgramFiles (x86)\\Microsoft\\Edge\\Application\\*\\Installer\\setup.exe\\\" | Select-Object -Last 1; if (Test-Path $Path) { New-Item -Path \\\"$Env:SystemRoot\\SystemApps\\Microsoft.MicrosoftEdge_8wekyb3d8bbwe\\MicrosoftEdge.exe\\\" -Force; Start-Process -FilePath $Path -ArgumentList '--uninstall --system-level --force-uninstall --delete-profile' -Wait; Write-Output 'Microsoft Edge fue eliminado' } else { Write-Output 'Microsoft Edge no está instalado'; exit 1 }\""),
            () => Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge"))
                || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge")));

        AddTweak(dict, "WPFTweaksDisableBitLocker", "BitLocker - Desactivar",
            "Desactiva BitLocker.",
            "Solo si no usas cifrado de disco", true, "Tweaks esenciales", true,
 // Check real via WMI: "aplicado" = la protección BitLocker del volumen del
            // sistema está OFF (o BitLocker no existe en esta edición, p. ej. Home).
            // Antes era => false y el apply con -ErrorAction Stop fallaba con
            // HRESULT 0x80310008 cuando BitLocker ya estaba desactivado.
            IsBitLockerOff,
 // Idempotente: si Get-BitLockerVolume no existe (ediciones sin BitLocker)
 // o la protección no está On, sale 0; solo entonces corre Disable-BitLocker
 // con -ErrorAction Stop para que un fallo real se reporte como error.
            () => RunCommandAsync("powershell", "-Command \"try { $v = Get-BitLockerVolume -MountPoint $Env:SystemDrive -ErrorAction Stop } catch { Write-Output 'BitLocker no disponible en esta edicion'; exit 0 }; if ($v.ProtectionStatus -ne 'On') { Write-Output 'BitLocker ya esta desactivado'; exit 0 }; Disable-BitLocker -MountPoint $Env:SystemDrive -ErrorAction Stop\""));

        AddTweak(dict, "WPFTweaksUTC", "Fecha y hora - Configurar en UTC",
            "Esencial para equipos con dual-boot. Corrige la sincronización horaria con sistemas Linux.",
            "Solo dual-boot con Linux", true, "Tweaks avanzados", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\TimeZoneInformation", "RealTimeIsUniversal", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\TimeZoneInformation", "RealTimeIsUniversal", 1, RegistryValueKind.QWord)));

        AddTweak(dict, "WPFTweaksRemoveOneDrive", "Microsoft OneDrive - Eliminar",
            "Deniega permisos para eliminar archivos de usuario de OneDrive, usa su desinstalador para quitarlo y restaura los permisos.",
            "Requiere precaución", true, "Debloat", true,
            // "Aplicado" = OneDrive ya no está instalado: el exe por usuario es el marcador
            // definitivo (el desinstalador OneDriveSetup.exe del System32 queda aunque se quite).
            () => !File.Exists(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\OneDrive\OneDrive.exe")),
            () => RunCommandAsync("powershell", "-Command \"icacls $Env:OneDrive /deny '*S-1-5-32-544:(D,DC)'; Start-Process -FilePath (Join-Path $Env:SystemRoot 'System32\\OneDriveSetup.exe') -ArgumentList '/uninstall' -Wait; Stop-Process -Name FileCoAuth,Explorer -ErrorAction SilentlyContinue; Remove-Item \\\"$Env:LocalAppData\\Microsoft\\OneDrive\\\" -Recurse -Force -ErrorAction SilentlyContinue; Remove-Item \\\"$Env:ProgramData\\Microsoft OneDrive\\\" -Recurse -Force -ErrorAction SilentlyContinue; icacls $Env:OneDrive /grant '*S-1-5-32-544:(D,DC)'; if (-not (Get-ChildItem -Path $Env:OneDrive)) { Remove-Item -Path $Env:OneDrive -Recurse -Force; [Environment]::SetEnvironmentVariable('OneDrive', $null, 'User') }; Set-Service -Name OneSyncSvc -StartupType Disabled\""),
            () => File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\OneDrive\OneDrive.exe")));

        AddTweak(dict, "WPFTweaksRemoveHomeAndGallery", "Inicio y Galería del Explorador - Desactivar",
            "Elimina Inicio y Galería del Explorador y establece Este PC como predeterminado.",
            "Compatible con Windows 11", true, "Tweaks avanzados", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.CurrentUser, @"Software\Classes\CLSID\{f874310e-b6b7-47dc-bc84-b9e6b38f5903}", "System.IsPinnedToNameSpaceTree", 0),
                (RegistryHive.CurrentUser, @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}", "System.IsPinnedToNameSpaceTree", 0),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LaunchTo", 1)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.CurrentUser, @"Software\Classes\CLSID\{f874310e-b6b7-47dc-bc84-b9e6b38f5903}", "System.IsPinnedToNameSpaceTree", 0, RegistryValueKind.DWord),
                (RegistryHive.CurrentUser, @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}", "System.IsPinnedToNameSpaceTree", 0, RegistryValueKind.DWord),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LaunchTo", 1, RegistryValueKind.DWord))));

        AddTweak(dict, "WPFTweaksDisplay", "Efectos visuales - Configurar en Máximo rendimiento",
            "Configura las preferencias del sistema a rendimiento. Puedes hacerlo manualmente con sysdm.cpl.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.CurrentUser, @"Control Panel\Desktop", "DragFullWindows", "0"),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 3)),
            () => Task.Run(() =>
            {
                var regResult = SetMultipleRegistryValues(
                    (RegistryHive.CurrentUser, @"Control Panel\Desktop", "DragFullWindows", "0", RegistryValueKind.String),
                    (RegistryHive.CurrentUser, @"Control Panel\Desktop", "MenuShowDelay", "200", RegistryValueKind.String),
                    (RegistryHive.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0", RegistryValueKind.String),
                    (RegistryHive.CurrentUser, @"Control Panel\Keyboard", "KeyboardDelay", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ListviewAlphaSelect", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ListviewShadow", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAnimations", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 3, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\DWM", "EnableAeroPeek", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarMn", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", 0, RegistryValueKind.DWord),
                    (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 0, RegistryValueKind.DWord));
                if (!regResult.Success) return regResult;
                return RunCommandAsync("powershell", "-Command \"Set-ItemProperty -Path 'HKCU:\\Control Panel\\Desktop' -Name 'UserPreferencesMask' -Type Binary -Value ([byte[]](144,18,3,128,16,0,0,0))\"").Result;
            }));

        AddTweak(dict, "WPFTweaksReservedStorage", "Almacenamiento reservado - Desactivar",
            "Desactiva el almacenamiento reservado de Windows (7-10 GB para actualizaciones). Solo recomendado en discos pequeños. Re-activar antes de grandes actualizaciones.",
            "Solo en discos pequeños", true, "Tweaks avanzados", true,
            () => false,
            () => RunCommandAsync("powershell", "-Command \"DISM /Online /Set-ReservedStorageState /State:Disabled\""));

        AddTweak(dict, "WPFTweaksRestorePoint", "Punto de restauración - Crear",
            "Crea un punto de restauración en tiempo de ejecución por si se necesita revertir modificaciones.",
            "Requiere permisos de administrador", true, "Tweaks esenciales", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "SystemRestorePointCreationFrequency", 0),
            () => Task.Run(() =>
            {
                // escribe SystemRestorePointCreationFrequency=0 para que
                // Checkpoint-Computer no falle por el límite de un punto por día.
                var regResult = SetRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "SystemRestorePointCreationFrequency", 0, RegistryValueKind.DWord);
                if (!regResult.Success) return regResult;
                return RunCommandAsync("powershell", "-Command \"if (-not (Get-ComputerRestorePoint)) { Enable-ComputerRestore -Drive $Env:SystemDrive }; Checkpoint-Computer -Description 'System Restore Point created by WinForge' -RestorePointType MODIFY_SETTINGS; Write-Output 'System Restore Point Created Successfully'\"").Result;
            }));

        AddTweak(dict, "WPFTweaksEndTaskOnTaskbar", "Finalizar tarea con clic derecho - Activar",
            "Habilita la opción de finalizar tarea al hacer clic derecho en un programa de la barra de tareas.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", false,
            () => CheckRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", 1, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksStorage", "Storage Sense - Desactivar",
            "Storage Sense elimina archivos temporales automáticamente.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", false,
            () => CheckRegistryValue(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01", 0),
            () => Task.FromResult(SetRegistryValue(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01", 0, RegistryValueKind.DWord)));

 // NOTA: en el tweak combina una sección "registry" (políticas) con el
 // InvokeScript (desinstalación). Al portarlo, la parte de registro se perdió:
 // el apply no escribía las políticas que el check mira, y el check no
 // verificaba la desinstalación. Resultado: podía aparecer "aplicado" (claves
 // creadas por otra herramienta o por ) con los paquetes de IA aún
 // instalados, y al aplicar, la parte de registro quedaba sin hacer.
        AddTweak(dict, "WPFTweaksWindowsAI", "Windows AI - Desactivar y eliminar",
            "Elimina y desactiva todas las funciones y paquetes de IA.",
            "Compatible con Windows 11", true, "Debloat", true,
 // Aplicado = políticas escritas Y paquete CoreAI desinstalado.
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "SettingsPageVisibility", "hide:aicomponents"),
                (RegistryHive.LocalMachine, @"SOFTWARE\Policies\WindowsNotepad", "DisableAIFeatures", 1))
                && IsAppxPackageMissing("MicrosoftWindows.Client.CoreAI"),
            () => Task.Run(async () =>
            {
 // 1) Políticas que define el check: escribirlas aquí, no solo en el
 // comando, para que apply y check estén alineados. El aviso del paso va
 // ANTES de ejecutar (si el set cuelga, el último paso visto dice dónde).
                Report("STEP 1/5 ocultar IA en Configuracion");
                var reg1 = SetRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "SettingsPageVisibility", "hide:aicomponents", RegistryValueKind.String);
                if (!reg1.Success) return reg1;
                Report("STEP 2/5 desactivar IA en Notepad");
                var reg2 = SetRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\WindowsNotepad", "DisableAIFeatures", 1, RegistryValueKind.DWord);
                if (!reg2.Success) return reg2;

 // 2) Desinstalación por pasos con reporte: un solo comando gigante deja
 // la consola muda minutos (Get-AppxPackage -AllUsers + winget son lentos)
 // y si algo falla devuelve "Exit code 1:" sin decir qué paso fue.
                Report("STEP 3/5 desinstalar paquetes Copilot y OfficeHub");
                var copilot = await RunCommandAsync("powershell",
                    "-Command \"$ErrorActionPreference = 'SilentlyContinue'; Get-AppxPackage -AllUsers '*Copilot*' | Remove-AppxPackage -AllUsers; Get-AppxPackage -AllUsers Microsoft.MicrosoftOfficeHub | Remove-AppxPackage -AllUsers; Write-Output 'Copilot removido'\"");
                if (!copilot.Success) return copilot;

 // winget tarda y mete ruido en stderr aunque desinstale bien: sus errores
 // no son fatales (el check final decide por el paquete CoreAI real).
                Report("STEP 4/5 desinstalar Copilot via winget");
                await RunCommandAsync("winget",
                    "uninstall -e --id Microsoft.Copilot --silent --accept-source-agreements --accept-package-agreements");

 // Paso 5/5: CoreAI + servicio + Recall. Los errores por servicio/
 // feature ausente NO son fatales: se toleran con -ErrorAction y el
 // resultado lo decide el check final (¿sigue CoreAI instalado?).
                Report("STEP 5/5 desinstalar CoreAI y desactivar Recall");
                var coreAi = await RunCommandAsync("powershell",
                    "-Command \"$ErrorActionPreference = 'SilentlyContinue'; $Sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value; $Appx = (Get-AppxPackage -AllUsers MicrosoftWindows.Client.CoreAI).PackageFullName; if ($Appx) { New-Item \\\"HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Appx\\AppxAllUserStore\\EndOfLife\\$Sid\\$Appx\\\" -Force | Out-Null }; if ($Appx) { Get-AppxPackage -AllUsers MicrosoftWindows.Client.CoreAI | Remove-AppxPackage -AllUsers }; Set-Service -Name WSAIFabricSvc -StartupType Disabled -ErrorAction SilentlyContinue; Disable-WindowsOptionalFeature -FeatureName Recall -Online -NoRestart -ErrorAction SilentlyContinue | Out-Null; $left = Get-AppxPackage -AllUsers MicrosoftWindows.Client.CoreAI; if ($left) { Write-Output ('CoreAI sigue instalado: ' + $left.PackageFullName); exit 1 }; Write-Output 'Windows AI Disabled'\"");

 // El estado de los paquetes cambió: invalidar la caché para que los
 // badges reflejen el estado real sin esperar a que expire (10 s).
                InvalidateAppxCache("MicrosoftWindows.Client.CoreAI");
                InvalidateAppxCache("XP9CXNGPPJ97XX");
                return coreAi;
            }),
            () => !IsAppxPackageMissing("MicrosoftWindows.Client.CoreAI") || !IsAppxPackageMissing("XP9CXNGPPJ97XX"));
        _appxPackageIds.Add("MicrosoftWindows.Client.CoreAI");
        _appxPackageIds.Add("XP9CXNGPPJ97XX");

        AddTweak(dict, "WPFTweaksWPBT", "Tabla binaria de plataforma Windows (WPBT) - Desactivar",
            "WPBT permite que el fabricante ejecute programas al iniciar, como software antirrobo o instalaciones forzadas sin consentimiento. Riesgo de seguridad.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager", "DisableWpbtExecution", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager", "DisableWpbtExecution", 1, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksPreventDeviceMetadataFromNetwork", "Prevenir apps complementarias de dispositivos",
            "Evita que se instale software adicional al conectar dispositivos (ej. anuncios al conectar un monitor). Riesgo de seguridad.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Device Metadata", "PreventDeviceMetadataFromNetwork", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Device Metadata", "PreventDeviceMetadataFromNetwork", 1, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksRazerBlock", "Instalación automática de software Razer - Desactivar",
            "Bloquea TODAS las instalaciones de software Razer. El hardware funciona bien sin software.",
            "Solo hardware Razer", true, "Debloat", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching", "SearchOrderConfig", 0),
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Device Installer", "DisableCoInstallers", 1)),
            () => Task.Run(() =>
            {
                var regResult = SetMultipleRegistryValues(
                    (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching", "SearchOrderConfig", 0, RegistryValueKind.DWord),
                    (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Device Installer", "DisableCoInstallers", 1, RegistryValueKind.DWord));
                if (!regResult.Success) return regResult;
                return RunCommandAsync("powershell", "-Command \"$RazerPath = \\\"$Env:SystemRoot\\Installer\\Razer\\\"; if (Test-Path $RazerPath) { Remove-Item $RazerPath\\* -Recurse -Force } else { New-Item -Path $RazerPath -ItemType Directory }; icacls $RazerPath /deny '*S-1-1-0:(W)'\"").Result;
            }),
            () => IsProductInstalled("Razer"));

        AddTweak(dict, "WPFTweaksDisableNotifications", "Notificaciones del sistema y calendario - Desactivar",
            "Desactiva todas las notificaciones INCLUYENDO el calendario.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", false,
            () => CheckAnyRegistryValue(
                (RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableNotificationCenter", 1),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 0)),
            () => Task.FromResult(SetMultipleRegistryValues(
                (RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableNotificationCenter", 1, RegistryValueKind.DWord),
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 0, RegistryValueKind.DWord))));

        AddTweak(dict, "WPFTweaksBlockAdobeNet", "Lista de bloqueo de URL de Adobe - Activar",
            "Reduce interrupciones bloqueando selectivamente conexiones a servidores de activación y telemetría de Adobe.",
            "Requiere software Adobe", true, "Debloat", true,
            () => IsAdobeHostsBlocked(),
            () => RunCommandAsync("powershell", "-Command \"$hostsUrl = Invoke-RestMethod -Uri https://github.com/Ruddernation-Designs/Adobe-URL-Block-List/raw/refs/heads/master/hosts; Add-Content -Path \\\"$Env:SystemRoot\\System32\\drivers\\etc\\hosts\\\" -Value \"`n#New Ver Adobe Block List`n$hostsUrl\"; ipconfig /flushdns; Write-Output 'Added Adobe url block list from host file'\""),
            () => IsProductInstalled("Adobe"));

        AddTweak(dict, "WPFTweaksRightClickMenu", "Menú contextual anterior - Activar",
            "Restaura el menú contextual clásico del Explorador, reemplazando la versión simplificada de Windows 11.",
            "Compatible con Windows 11", true, "Tweaks avanzados", false,
            () => CheckRegistryValue(RegistryHive.CurrentUser, @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", "", ""),
            () => RunCommandAsync("powershell", "-Command \"New-Item -Path 'HKCU:\\Software\\Classes\\CLSID\\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}' -Name InprocServer32 -Value '' -Force; Stop-Process -Name explorer\""));

        AddTweak(dict, "WPFTweaksDiskCleanup", "Limpieza de disco - Ejecutar",
            "Abre el Liberador de espacio en disco de Windows para que elijas qué categorías limpiar.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", true,
            () => false,
            () => RunCommandAsync("cleanmgr.exe", "/d C:"));

        AddTweak(dict, "WPFTweaksDeleteTempFiles", "Archivos temporales - Eliminar",
            "Borra las carpetas TEMP.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", false,
            () => false,
            () => RunCommandAsync("powershell", "-Command \"Remove-Item -Path \\\"$Env:Temp\\*\\\" -Recurse -Force -ErrorAction SilentlyContinue; Remove-Item -Path \\\"$Env:SystemRoot\\Temp\\*\\\" -Recurse -Force -ErrorAction SilentlyContinue\""));

        AddTweak(dict, "WPFTweaksIPv46", "IPv6 - Configurar IPv4 como preferido",
            "Configurar la preferencia IPv4 puede tener beneficios de latencia y seguridad en redes privadas sin IPv6.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 32),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 32, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksTeredo", "Teredo - Desactivar",
            "Teredo es un túnel IPv6 que puede causar latencia adicional, aunque puede causar problemas con algunos juegos.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 1, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksDisableIPv6", "IPv6 - Desactivar",
            "Desactiva IPv6.",
            "Requiere precaución", true, "Tweaks avanzados", true,
            () => CheckRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 255),
            () => Task.FromResult(SetRegistryValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 255, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksDisableBGapps", "Apps en segundo plano - Desactivar",
            "Desactiva todas las apps de Microsoft Store en segundo plano, lo que debe hacerse individualmente desde Windows 11.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", true,
            () => CheckRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksDisableFSO", "Optimizaciones de pantalla completa - Desactivar",
            "Desactiva FSO en todas las aplicaciones. NOTA: Desactivará la gestión de color en pantalla completa exclusiva.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", false,
            () => CheckRegistryValue(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_DXGIHonorFSEWindowsCompatible", 1),
            () => Task.FromResult(SetRegistryValue(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_DXGIHonorFSEWindowsCompatible", 1, RegistryValueKind.DWord)));

        AddTweak(dict, "WPFTweaksGameBar", "Barra de juegos (Game Bar) - Desactivar",
            "Desactiva la barra de juegos de Xbox (Win+G) y la grabación en segundo plano (Game DVR), que pueden robar rendimiento en juegos.",
            "Compatible con Windows 10/11", true, "Tweaks avanzados", false,
            () => CheckRegistryValue(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0)
                && CheckRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0)
                && CheckRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "UseNexusForGameBarEnabled", 0),
            () => ApplyGameBarDisableAsync());

        AddTweak(dict, "WPFTweaksGameBarUninstall", "Barra de juegos (Game Bar) - Desinstalar",
            "Desinstala el paquete Microsoft.XboxGamingOverlay (la app de la barra de juegos), cerrando antes sus procesos. Windows puede reinstalarla con las actualizaciones.",
            "Requiere precaución", true, "Debloat", false,
            () => IsGameBarPackageMissing() && IsGameModeOff() && IsGameDvrOff(),
            () => UninstallGameBarAsync(),
            () => !IsGameBarPackageMissing());

        AddTweak(dict, "WPFTweaksDisableExplorerAutoDiscovery", "Detección automática de carpetas en Explorador - Desactivar",
            "El Explorador intenta adivinar el tipo de carpeta según su contenido, ralentizando la navegación. ¡ADVERTENCIA! Desactivará la agrupación del Explorador.",
            "Compatible con Windows 10/11", true, "Tweaks esenciales", false,
            () => CheckRegistryValue(RegistryHive.CurrentUser,
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\AllFolders\Shell",
                "FolderType", "NotSpecified"),
            () => RunCommandAsync("powershell", "-Command \"$bags = 'HKCU:\\Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\Shell\\Bags'; $bagMRU = 'HKCU:\\Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\Shell\\BagMRU'; Remove-Item -Path $bags -Recurse -Force -ErrorAction SilentlyContinue; Remove-Item -Path $bagMRU -Recurse -Force -ErrorAction SilentlyContinue; $allFolders = 'HKCU:\\Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\Shell\\Bags\\AllFolders\\Shell'; if (-not (Test-Path $allFolders)) { New-Item -Path $allFolders -Force }; New-ItemProperty -Path $allFolders -Name 'FolderType' -Value 'NotSpecified' -PropertyType String -Force; Write-Output 'Please sign out and back in, or restart your computer to apply the changes!' \""));

        // ===== BUTTONS AND COMBOBOX =====

        // La card muestra "- Ejecutar" si O&O está instalado y "- Instalar" si no
        // (NameWhenNotInstalled): aplicar sin estar instalado abre la página de
        // descarga oficial en vez de fallar.
        AddTweak(dict, "WPFOOSUbutton", "O&O ShutUp10++ - Ejecutar",
            "Ejecuta O&O ShutUp10++ para aplicar su colección de tweaks de privacidad. Si no está instalado, abre la página de descarga.",
            "Requiere descargar O&O ShutUp10++", true, "Tweaks avanzados", true,
            () => false,
            async () =>
            {
                if (!IsOosu10Installed())
                {
                    // Estado "- Instalar": abrir la página de descarga oficial.
                    var open = await RunCommandAsync("powershell",
                        "-Command \"Start-Process 'https://www.oo-software.com/en/shutup10'\"");
                    return new TweakResult(open.Success, open.Success
                        ? "O&O ShutUp10++ no está instalado: se abrió la página de descarga. Instalalo y volvé a ejecutar el tweak."
                        : "O&O ShutUp10++ no está instalado. Descargalo desde oo-software.com y volvé a intentar.");
                }
                return await RunCommandAsync("powershell",
                    "-Command \"$p = @('C:\\Program Files\\O&O ShutUp10\\OOSU10.exe','C:\\Program Files (x86)\\O&O ShutUp10\\OOSU10.exe') | Where-Object { Test-Path $_ } | Select-Object -First 1; if ($p) { Start-Process $p -ArgumentList '/quiet' } else { Write-Output 'O&O ShutUp10 no encontrado'; exit 1 }\"");
            },
            () => IsOosu10Installed(),
            "O&O ShutUp10++ - Instalar");

        // ===== DEBLOAT: apps preinstaladas (removibles; se reinstalan desde la Store) =====
        // Referencia: Win11Debloat (Raphire, https://github.com/Raphire/Win11Debloat) —
        // lista de apps preinstaladas removibles. Cada app se quita con Remove-AppxPackage
        // (usuario actual) y se puede reinstalar desde la Microsoft Store.

        AddAppxUninstallTweak(dict, "WPFDebloatCortana", "Cortana - Desinstalar",
            "Elimina el asistente de voz de Microsoft (discontinuado).",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.549981C3F5F10");

        AddAppxUninstallTweak(dict, "WPFDebloatCandyCrush", "Candy Crush Saga - Desinstalar",
            "Elimina el clásico juego de King preinstalado en Windows.",
            "Se puede reinstalar desde Microsoft Store", "king.com.CandyCrushSaga");

        AddAppxUninstallTweak(dict, "WPFDebloatClipchamp", "Clipchamp - Desinstalar",
            "Elimina el editor de video de Microsoft.",
            "Se puede reinstalar desde Microsoft Store", "Clipchamp.Clipchamp");

        AddAppxUninstallTweak(dict, "WPFDebloatSolitaire", "Colección Solitario - Desinstalar",
            "Elimina la colección de solitario de Microsoft.",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.MicrosoftSolitaireCollection");

        AddAppxUninstallTweak(dict, "WPFDebloatSkype", "Skype - Desinstalar",
            "Elimina la versión UWP de Skype (discontinuada).",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.SkypeApp");

        AddAppxUninstallTweak(dict, "WPFDebloatOneNote", "OneNote - Desinstalar",
            "Elimina la versión UWP de OneNote.",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.Office.OneNote");

        AddTweak(dict, "WPFDebloatTeams", "Teams - Desinstalar",
            "Elimina las versiones de Microsoft Teams (nueva y clásica).",
            "Se puede reinstalar desde Microsoft Store", true, "Debloat", false,
            () => AreAllAppxPackagesMissing(new[] { "MicrosoftTeams", "MSTeams" }),
            () =>
            {
                InvalidateAppxCache("MicrosoftTeams");
                InvalidateAppxCache("MSTeams");
                return RunCommandAsync("powershell",
                    "-Command \"Get-AppxPackage MicrosoftTeams -ErrorAction SilentlyContinue | Remove-AppxPackage; Get-AppxPackage MSTeams -ErrorAction SilentlyContinue | Remove-AppxPackage\"");
            },
            () => !AreAllAppxPackagesMissing(new[] { "MicrosoftTeams", "MSTeams" }));
        _appxPackageIds.Add("MicrosoftTeams");
        _appxPackageIds.Add("MSTeams");

        AddAppxUninstallTweak(dict, "WPFDebloatTikTok", "TikTok - Desinstalar",
            "Elimina la app preinstalada de TikTok.",
            "Se puede reinstalar desde Microsoft Store", "BytedancePte.Ltd.TikTok");

        AddAppxUninstallTweak(dict, "WPFDebloatSpotify", "Spotify - Desinstalar",
            "Elimina la app preinstalada de Spotify.",
            "Se puede reinstalar desde Microsoft Store", "SpotifyAB.SpotifyMusic");

        AddAppxUninstallTweak(dict, "WPFDebloatMailCalendar", "Correo y calendario - Desinstalar",
            "Elimina la app de correo y calendario (discontinuada, reemplazada por Outlook).",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.windowscommunicationsapps");

        AddTweak(dict, "WPFDebloatNews", "Noticias - Desinstalar",
            "Elimina la app de noticias de Microsoft.",
            "Se puede reinstalar desde Microsoft Store", true, "Debloat", false,
            () => AreAllAppxPackagesMissing(new[] { "Microsoft.BingNews", "Microsoft.News" }),
            () =>
            {
                InvalidateAppxCache("Microsoft.BingNews");
                InvalidateAppxCache("Microsoft.News");
                return RunCommandAsync("powershell",
                    "-Command \"Get-AppxPackage Microsoft.BingNews -ErrorAction SilentlyContinue | Remove-AppxPackage; Get-AppxPackage Microsoft.News -ErrorAction SilentlyContinue | Remove-AppxPackage\"");
            },
            () => !AreAllAppxPackagesMissing(new[] { "Microsoft.BingNews", "Microsoft.News" }));
        _appxPackageIds.Add("Microsoft.BingNews");
        _appxPackageIds.Add("Microsoft.News");

        AddAppxUninstallTweak(dict, "WPFDebloatFilmsTV", "Películas y TV - Desinstalar",
            "Elimina la app de video de Microsoft.",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.ZuneVideo");

        AddAppxUninstallTweak(dict, "WPFDebloatOfficeHub", "Office Hub - Desinstalar",
            "Elimina el hub de acceso a las aplicaciones de Office.",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.MicrosoftOfficeHub");

        AddAppxUninstallTweak(dict, "WPFDebloatPhoneLink", "Phone Link - Desinstalar",
            "Elimina la integración con el teléfono (antes Tu Teléfono).",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.YourPhone");

        AddAppxUninstallTweak(dict, "WPFDebloatXboxApp", "Xbox (app) - Desinstalar",
            "Elimina la app de Xbox. OJO: es necesaria para instalar algunos juegos de PC.",
            "Se puede reinstalar desde Microsoft Store", "Microsoft.GamingApp");

        AddAppxUninstallTweak(dict, "WPFDebloatCopilot", "Copilot - Desinstalar",
            "Elimina el asistente de IA integrado de Windows.",
            "Se puede reinstalar desde Microsoft Store", "XP9CXNGPPJ97XX");

        return dict;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MemoryStatusEx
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

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx lpBuffer);

    /// <summary>
    /// RAM física total en KB, igual que (Get-CimInstance Win32_PhysicalMemory ... / 1KB).
    /// Antes estaba hardcodeado a 384000 KB y el tweak "Servicios - Configurar en Manual"
    /// escribía el valor por defecto en vez del umbral según la memoria real.
    /// </summary>
    private static long GetTotalMemoryKB()
    {
        try
        {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(status) && status.ullTotalPhys > 0)
                return (long)(status.ullTotalPhys / 1024);
        }
        catch
        {
            // fall through al valor por defecto
        }
        return 384000; // Fallback: valor por defecto de Windows (384 MB en KB)
    }

    /// <summary>
    /// Aplica la desactivación de la barra de juegos: primero el registro (impide que
    /// se abra con Win+G y desactiva la grabación en segundo plano) y después cierra
    /// los procesos ya corriendo, para que el efecto sea inmediato sin reiniciar la
    /// sesión. La instancia actual no muere sola: el registro solo evita que vuelva
    /// a abrirse en el próximo arranque.
    /// </summary>
    private async Task<TweakResult> ApplyGameBarDisableAsync()
    {
        var result = SetMultipleRegistryValues(
            (RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0, RegistryValueKind.DWord),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, RegistryValueKind.DWord),
            (RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "UseNexusForGameBarEnabled", 0, RegistryValueKind.DWord));
        if (!result.Success) return result;

        var kill = await RunCommandAsync("powershell",
            "-Command \"Stop-Process -Name GameBar,GameBarPresenceWriter,GameDVR -Force -ErrorAction SilentlyContinue\"");
        if (!kill.Success) return kill;

        return new TweakResult(true, "Barra de juegos desactivada y procesos cerrados.");
    }

    // Caché corta para el check de desinstalación: consultar Appx vía PowerShell es
    // lento y el check se llama también desde la UI al abrir el diálogo de confirmación.
    private DateTime _gameBarCheckStamp;
    private bool _gameBarPackageMissing;

    /// <summary>
    /// true si Xbox Game Bar ya no está instalada para ningún usuario y tampoco
    /// queda aprovisionada. Se mira el paquete de TODOS los usuarios (y no solo el
    /// actual) porque quitarlo solo para el usuario actual dejaba el paquete
    /// aprovisionado y su registro de protocolos AppX (ms-gamingoverlay), que hacía
    /// aparecer el cartel «Seleccione una aplicación…» al abrir un juego.
    /// </summary>
    private bool IsGameBarPackageMissing()
    {
        lock (_checkStateLock)
        {
            if ((DateTime.Now - _gameBarCheckStamp).TotalSeconds < 10)
                return _gameBarPackageMissing;

            var result = RunCommandAsync("powershell",
                "-Command \"try { if (Get-AppxPackage -AllUsers Microsoft.XboxGamingOverlay) { exit 1 }; " +
                "if (Get-AppxProvisionedPackage -Online -ErrorAction Stop | Where-Object { $_.DisplayName -eq 'Microsoft.XboxGamingOverlay' }) { exit 1 }; " +
                "exit 0 } catch { exit 2 }\"").GetAwaiter().GetResult();
            _gameBarCheckStamp = DateTime.Now;
            _gameBarPackageMissing = result.Success; // exit 0 = no está instalado ni aprovisionado
            return _gameBarPackageMissing;
        }
    }

    /// <summary>
    /// true si el Modo de juego de Windows está apagado (AutoGameModeEnabled y
    /// AllowAutoGameMode en 0). El Modo de juego depende de Game Bar: con Game Bar
    /// desinstalada y el Modo de juego activo, Windows sigue pidiendo el overlay al
    /// abrir un juego y muestra el cartel de 'ms-gamingoverlay'.
    /// </summary>
    private static bool IsGameModeOff()
    {
        return CheckRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 0)
            && CheckRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 0);
    }

    /// <summary>
    /// true si Game DVR está apagado (GameDVR_Enabled y AppCaptureEnabled en 0).
    /// Con Game DVR activo, al abrir un juego Windows pide la barra de juegos
    /// (startup tips de ms-gamingoverlay) y, sin la app, abre el cartel «Elegir
    /// una aplicación» (OpenWith.exe).
    /// </summary>
    private static bool IsGameDvrOff()
    {
        return CheckRegistryValue(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0)
            && CheckRegistryValue(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
    }

    /// <summary>
    /// Desinstala el paquete de la barra de juegos (Microsoft.XboxGamingOverlay) para
    /// TODOS los usuarios y lo quita del aprovisionamiento, cerrando antes sus
    /// procesos: no se puede quitar un paquete que está en uso. Quitarlo solo para el
    /// usuario actual (Remove-AppxPackage a secas) dejaba el paquete aprovisionado y
    /// su registro de protocolos AppX (ms-gamingoverlay / ms-gamebar): Windows seguía
    /// resolviendo el overlay hacia una app ausente y mostraba el cartel «Seleccione
    /// una aplicación para abrir este vínculo de 'ms-gamingoverlay'» al abrir un
    /// juego o pedir el overlay (Win+G, botón Xbox). Con -AllUsers Windows limpia ese
    /// registro y el catch silencioso queda como único manejador del protocolo.
    /// También apaga el Modo de juego de Windows y Game DVR: sin Game Bar, con
    /// Modo de juego o Game DVR activos, Windows vuelve a pedir el overlay (startup
    /// tips) al abrir un juego y muestra el cartel «Elegir una aplicación».
    /// </summary>
    private async Task<TweakResult> UninstallGameBarAsync()
    {
        // El estado del paquete cambió: invalidar la caché del check para que el
        // badge refleje el estado nuevo sin esperar a que expire (10 s). Sin esto,
        // el check previo a la aplicación ("¿ya estaba aplicada?") cacheaba "paquete
        // presente" y el refresco posterior seguía mostrando el badge oculto.
        _gameBarCheckStamp = DateTime.MinValue;
        _gameBarPackageMissing = false;

        // Game Bar desinstalada pero Modo de juego o Game DVR activos = Windows
        // sigue pidiendo el overlay (startup tips de 'ms-gamingoverlay') al abrir un
        // juego y muestra el cartel «Elegir una aplicación». Se apagan los dos junto
        // con la desinstalación.
        var triggersOff = SetMultipleRegistryValues(
            (RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 0, RegistryValueKind.DWord),
            (RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 0, RegistryValueKind.DWord),
            (RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "UseNexusForGameBarEnabled", 0, RegistryValueKind.DWord),
            (RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0, RegistryValueKind.DWord),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, RegistryValueKind.DWord));
        if (!triggersOff.Success) return triggersOff;

        var result = await RunCommandAsync("powershell",
            "-Command \"Stop-Process -Name GameBar,GameBarPresenceWriter,GameDVR,GameBarFTServer,GameBarFullWindowProcess -Force -ErrorAction SilentlyContinue; " +
            "$pkgs = @(Get-AppxPackage -AllUsers Microsoft.XboxGamingOverlay); foreach ($p in $pkgs) { Remove-AppxPackage -Package $p.PackageFullName -AllUsers -ErrorAction Stop }; " +
            "Get-AppxProvisionedPackage -Online -ErrorAction Stop | Where-Object { $_.DisplayName -eq 'Microsoft.XboxGamingOverlay' } | ForEach-Object { Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName -ErrorAction Stop | Out-Null }; " +
            "if ((Get-AppxPackage -AllUsers Microsoft.XboxGamingOverlay) -or (Get-AppxProvisionedPackage -Online -ErrorAction Stop | Where-Object { $_.DisplayName -eq 'Microsoft.XboxGamingOverlay' })) { exit 1 } else { exit 0 }\"").ConfigureAwait(false);

        // Sin Game Bar, el protocolo ms-gamingoverlay queda huérfano y Windows
        // muestra «No existe aplicación para abrir...» al pedir el overlay.
        // Dejar el catch silencioso puesto ya mismo (sin tocar GameDVR).
        if (result.Success)
        {
            try { GameBarProtocolCatch.EnsureApplied(_loggingService); }
            catch (Exception ex) { _loggingService.LogWarning($"GameBarProtocolCatch: {ex.Message}"); }
            return new TweakResult(true, "Barra de juegos desinstalada, Modo de juego y Game DVR desactivados.");
        }

        return result;
    }

    // ====== DEBLOAT: helpers de desinstalación de apps (Appx) ======

    // Caché corta para los checks de desinstalación: consultar Appx vía PowerShell es
    // lento y el check se llama también desde la UI al abrir diálogos de confirmación.
    // El lock protege la caché porque los checks corren en background (refresco de
    // badges) a la vez que un lote aplica (que invalida la caché).
    private readonly object _checkStateLock = new();
    private readonly Dictionary<string, (DateTime Stamp, bool Missing)> _appxCheckCache = new();
    // Ids de paquetes Appx que usan los tweaks de debloat: se consultan EN LOTE
    // (un solo Get-AppxPackage) para que la detección sea rápida aunque haya muchas apps.
    private readonly HashSet<string> _appxPackageIds = new();

    private bool IsAppxPackageMissing(string packageId)
    {
        lock (_checkStateLock)
        {
            if (_appxCheckCache.TryGetValue(packageId, out var cached) && (DateTime.Now - cached.Stamp).TotalSeconds < 10)
                return cached.Missing;

            var result = RunCommandAsync("powershell",
                $"-Command \"if (Get-AppxPackage {packageId}) {{ exit 1 }} else {{ exit 0 }}\"").GetAwaiter().GetResult();
            _appxCheckCache[packageId] = (DateTime.Now, result.Success); // exit 0 = no está instalado
            return result.Success;
        }
    }

    private bool AreAllAppxPackagesMissing(string[] packageIds)
    {
        foreach (var id in packageIds)
        {
            if (!IsAppxPackageMissing(id)) return false;
        }
        return true;
    }

    private void InvalidateAppxCache(string packageId)
    {
        lock (_checkStateLock)
        {
            _appxCheckCache.Remove(packageId);
        }
    }

    /// <summary>
 /// Registra un tweak de debloat que desinstala un paquete Appx del usuario actual
 /// (Remove-AppxPackage). Se puede reinstalar desde la Microsoft Store.
 /// </summary>
    private void AddAppxUninstallTweak(
        Dictionary<string, TweakDefinition> dict,
        string id, string name, string description, string compatibility,
        string packageId)
    {
        _appxPackageIds.Add(packageId);
        AddTweak(dict, id, name, description, compatibility, true, "Debloat", false,
            () => IsAppxPackageMissing(packageId),
            () =>
            {
                InvalidateAppxCache(packageId);
                return RunCommandAsync("powershell",
                    $"-Command \"$pkg = Get-AppxPackage {packageId}; if ($pkg) {{ $pkg | Remove-AppxPackage }}\"");
            },
            () => !IsAppxPackageMissing(packageId)); // appInstalled: detecta si el paquete está instalado (scan de la página)
    }

    private void AddTweak(
        Dictionary<string, TweakDefinition> dict,
        string id, string name, string description, string compatibility,
        bool isReversible, string category, bool requiresAdmin,
        Func<bool> checkApplied,
        Func<Task<TweakResult>> applyAction,
        Func<bool>? appInstalled = null,
        string? nameWhenNotInstalled = null)
    {
        var support = SupportById.TryGetValue(id, out var s) ? s : WindowsSupport.Any;
        // La etiqueta sale del requisito cuando lo hay: una sola fuente de verdad
        // ("Solo Windows 11") para el servicio y las páginas.
        if (support != WindowsSupport.Any) compatibility = WindowsCapabilities.Label(support);
        dict[id] = new TweakDefinition(id, name, description, compatibility, isReversible, category, requiresAdmin, checkApplied, applyAction, appInstalled, nameWhenNotInstalled, support);
    }
}
