using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services;

/// <summary>
/// Catch para el cartel «No existe aplicación para abrir ms-gamingoverlay» que
/// muestra Windows cuando la app Xbox Game Bar fue desinstalada pero algún juego,
/// el botón Xbox del controlador o Win+G siguen pidiendo el overlay.
///
/// No apaga GameDVR, la captura ni el Modo Juego de Windows: deja que Windows
/// intente abrir el protocolo y le da un manejador silencioso (<c>systray.exe</c>)
/// en HKCU\Software\Classes\&lt;protocolo&gt;\shell\open\command. Así la activación
/// termina sin hacer nada y el shell no muestra el diálogo de «falta una app».
///
/// Seguridad:
/// · Solo escribe en HKCU (no requiere administrador extra).
/// · Solo actúa si el paquete Microsoft.XboxGamingOverlay NO está instalado.
///   Si está instalado —o el chequeo no es concluyente— no toca nada y, si el
///   catch había quedado de una desinstalación anterior, lo retira.
/// · Nunca pisa un manejador que ya exista y no sea el propio.
/// </summary>
public static class GameBarProtocolCatch
{
    private static readonly string[] Protocols =
    {
        "ms-gamingoverlay",
        "ms-gamebar",
        "ms-gamebarservices",
        "ms-xbox-overlay",
    };

    private const string PackageName = "Microsoft.XboxGamingOverlay";
    private const string ClassesRoot = @"Software\Classes";

    // El mismo no-op que usan los fixes conocidos de Game Bar: systray.exe es
    // una app GUI de Windows que, invocada con el URI, sale al instante sin
    // consola ni ventana. El "%1" es el enlace que Windows pasa al protocolo.
    private static string StubCommand
    {
        get
        {
            string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            return "\"" + Path.Combine(system, "systray.exe") + "\" \"%1\"";
        }
    }

    /// <summary>
    /// Consulta el estado real del paquete y deja el catch en el estado que
    /// corresponde: activo si Game Bar falta, retirado si está instalada.
    /// Pensado para llamarse en segundo plano (no bloquea el arranque).
    /// </summary>
    public static async Task SyncWithPackageAsync(ILoggingService? logging = null)
    {
        bool? installed = await IsGameBarInstalledAsync().ConfigureAwait(false);
        if (installed == null)
        {
            // Sin respuesta del chequeo no se decide nada: mejor dejar todo como está.
            return;
        }

        if (installed.Value)
        {
            RemoveStubIfOurs(logging);
            return;
        }

        EnsureApplied(logging);
    }

    /// <summary>
    /// Registra el manejador silencioso para los protocolos de Game Bar si no
    /// hay uno ajeno. Idempotente: si ya está puesto, no cambia nada.
    /// Devuelve cuántos protocolos quedaron con el catch.
    /// </summary>
    public static int EnsureApplied(ILoggingService? logging = null)
    {
        int applied = 0;
        string stub = StubCommand;

        foreach (string protocol in Protocols)
        {
            try
            {
                string keyPath = ClassesRoot + "\\" + protocol;
                using var root = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
                if (root == null) continue;

                string? current = ReadOpenCommand(root);
                if (!string.IsNullOrWhiteSpace(current)
                    && !string.Equals(current.Trim(), stub, StringComparison.OrdinalIgnoreCase))
                {
                    // Hay otro manejador (Game Bar reinstalada, un fix ajeno, etc.):
                    // no se pisa.
                    continue;
                }

                bool changed = false;
                if (current == null || !string.Equals(current.Trim(), stub, StringComparison.OrdinalIgnoreCase))
                {
                    // Descripción del protocolo (la usa el shell al mostrarlo).
                    if (string.IsNullOrEmpty(root.GetValue("") as string))
                    {
                        root.SetValue("", "URL:" + protocol, RegistryValueKind.String);
                        changed = true;
                    }
                    if (root.GetValue("URL Protocol") == null)
                    {
                        root.SetValue("URL Protocol", "", RegistryValueKind.String);
                        changed = true;
                    }
                    // NoOpenWith hacía que el shell mostrara «no existe aplicación»:
                    // se quita solo de la clave del usuario.
                    if (root.GetValue("NoOpenWith") != null)
                    {
                        root.DeleteValue("NoOpenWith", throwOnMissingValue: false);
                        changed = true;
                    }

                    using var cmdKey = root.CreateSubKey(@"shell\open\command", writable: true);
                    if (cmdKey != null)
                    {
                        cmdKey.SetValue("", stub, RegistryValueKind.String);
                        changed = true;
                    }
                }

                applied++;
                if (changed)
                    logging?.LogInfo($"GameBarProtocolCatch: manejador silencioso registrado para {protocol}.");
            }
            catch (Exception ex)
            {
                logging?.LogWarning($"GameBarProtocolCatch: no se pudo registrar {protocol}: {ex.Message}");
            }
        }

        return applied;
    }

    /// <summary>
    /// Retira la clave de protocolo SOLO si su manejador es exactamente el
    /// nuestro. Si hay otro (o Game Bar ya lo volvió a registrar), no la toca.
    /// </summary>
    public static void RemoveStubIfOurs(ILoggingService? logging = null)
    {
        string stub = StubCommand;
        foreach (string protocol in Protocols)
        {
            try
            {
                string keyPath = ClassesRoot + "\\" + protocol;
                using var root = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
                if (root == null) continue;

                string? current = ReadOpenCommand(root);
                if (current == null
                    || !string.Equals(current.Trim(), stub, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                root.Close();
                Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
                logging?.LogInfo($"GameBarProtocolCatch: catch retirado de {protocol} (Game Bar instalada).");
            }
            catch (Exception ex)
            {
                logging?.LogWarning($"GameBarProtocolCatch: no se pudo retirar {protocol}: {ex.Message}");
            }
        }
    }

    private static string? ReadOpenCommand(RegistryKey root)
    {
        using var cmdKey = root.OpenSubKey(@"shell\open\command");
        return cmdKey?.GetValue("") as string;
    }

    /// <summary>
    /// true = Game Bar instalada; false = no instalada; null = no se pudo saber.
    /// </summary>
    private static async Task<bool?> IsGameBarInstalledAsync()
    {
        try
        {
            string powershell = Path.Combine(
                RepairService.NativeSystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powershell)) powershell = "powershell.exe";

            var psi = new ProcessStartInfo
            {
                FileName = powershell,
                // Códigos: 0 = instalada, 2 = ausente, 3 = error. Cualquier otro
                // valor se trata como desconocido para no decidir a ciegas.
                Arguments = "-NoProfile -NonInteractive -Command \"try { " +
                            "$p = Get-AppxPackage " + PackageName + " -ErrorAction Stop; " +
                            "if ($p) { exit 0 } else { exit 2 } } catch { exit 3 }\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process == null) return null;

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);

            return process.ExitCode switch
            {
                0 => true,
                2 => false,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }
}
