using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services;

/// <summary>
/// Puente al Liberador de espacio en disco de Windows. No borra archivos por su
/// cuenta: delega en cleanmgr, que ya conoce qué paquetes de controladores son
/// viejos, qué definiciones de Defender sobran y cómo tratar Windows.old.
/// </summary>
public sealed class DiskCleanupService : IDiskCleanupService
{
    // Clave donde cleanmgr registra una subclave por categoría (Temporary Files,
    // Device Driver Packages, etc.) y guarda StateFlags<perfil> con la selección.
    private const string VolumeCachesKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";

    // Perfil propio de WinForge. cleanmgr usa 4 dígitos: StateFlags4242.
    // No se usa 0/1 para no mezclarse con perfiles que el usuario ya tenga.
    private const int ProfileId = 4242;

    // Categorías que la app no limpia por su cuenta y que el usuario puede marcar
    // directamente, sin abrir el diálogo de Windows. Los IDs son los nombres de
    // subclave de VolumeCaches (en inglés, estables entre idiomas).
    private static readonly (string Id, string Name)[] KnownCategories =
    [
        ("Device Driver Packages", "Paquetes de controladores de dispositivos"),
        ("Windows Defender", "Microsoft Defender (definiciones viejas)"),
        ("Previous Installations", "Instalaciones anteriores (Windows.old)"),
        ("Windows ESD installation files", "Archivos de instalación ESD de Windows"),
        ("Update Cleanup", "Limpieza de actualizaciones de Windows"),
        ("Windows Upgrade Log Files", "Registros de actualización de Windows"),
        ("Upgrade Discarded Files", "Archivos descartados de la actualización"),
        ("Windows Reset Log Files", "Registros de restablecimiento de Windows"),
        ("Temporary Setup Files", "Archivos temporales de instalación"),
        ("Temporary Sync Files", "Archivos temporales de sincronización")
    ];

    private readonly ILoggingService _logging;

    public DiskCleanupService(ILoggingService loggingService)
    {
        _logging = loggingService;
    }

    public IReadOnlyList<DiskCleanupCategory> GetCategories()
    {
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(VolumeCachesKey);
            if (root != null)
            {
                foreach (var name in root.GetSubKeyNames())
                    available.Add(name);
            }
        }
        catch (Exception ex)
        {
            // Sin permiso para leer el registro se muestran todas: cleanmgr ignora
            // las que no existan en esta versión de Windows.
            _logging.LogWarning($"No se pudieron enumerar las categorías del Liberador de espacio: {ex.Message}");
        }

        return KnownCategories
            .Where(c => available.Count == 0 || available.Contains(c.Id))
            .Select(c => new DiskCleanupCategory(c.Id, c.Name))
            .ToList();
    }

    public async Task<CommandResult> CleanCategoriesAsync(IReadOnlyCollection<string> categoryIds)
    {
        if (categoryIds.Count == 0)
            return new CommandResult(false, "Marcá al menos una categoría para limpiar.",
                "Marcá al menos una categoría para limpiar.");

        try
        {
            var selected = new HashSet<string>(categoryIds, StringComparer.OrdinalIgnoreCase);
            string valueName = $"StateFlags{ProfileId:0000}";

            using (var root = Registry.LocalMachine.OpenSubKey(VolumeCachesKey, writable: true))
            {
                if (root is null)
                    return new CommandResult(false, "No se pudo abrir la configuración del Liberador de espacio.",
                        "No se pudo abrir la configuración del Liberador de espacio.");

                // Se pone 0 en TODAS las categorías y 2 solo en las marcadas: así
                // sagerun no arrastra una selección vieja del diálogo.
                foreach (var name in root.GetSubKeyNames())
                {
                    using var subKey = root.OpenSubKey(name, writable: true);
                    if (subKey is null) continue;
                    subKey.SetValue(valueName, selected.Contains(name) ? 2 : 0, RegistryValueKind.DWord);
                }
            }

            _logging.LogInfo($"Liberador de espacio: limpiando {selected.Count} categorías seleccionadas en la app.");
            return await RunCleanmgrAsync($"/sagerun:{ProfileId}");
        }
        catch (Exception ex)
        {
            _logging.LogError("No se pudo preparar la limpieza por categorías", ex);
            return new CommandResult(false,
                $"No se pudo preparar la limpieza: {ex.Message}",
                "No se pudo preparar la limpieza: {0}",
                new object?[] { ex.Message });
        }
    }

    public bool HasSavedSelection()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(VolumeCachesKey);
            if (root is null) return false;

            string valueName = $"StateFlags{ProfileId:0000}";
            foreach (var category in root.GetSubKeyNames())
            {
                using var subKey = root.OpenSubKey(category);
                if (subKey?.GetValue(valueName) is int flags && flags != 0)
                    return true;
            }
        }
        catch (Exception ex)
        {
            // Sin permiso para leer el registro no se puede saber si hay selección;
            // se informa y se deja que el usuario vuelva a elegir categorías.
            _logging.LogWarning($"No se pudo leer la selección del Liberador de espacio: {ex.Message}");
        }
        return false;
    }

    public Task<CommandResult> OpenCategoryPickerAsync()
        => RunCleanmgrAsync($"/sageset:{ProfileId}");

    public Task<CommandResult> RunSelectedAsync()
    {
        if (!HasSavedSelection())
        {
            const string message = "Primero elegí qué limpiar con \"Elegir categorías...\".";
            return Task.FromResult(new CommandResult(false, message, message));
        }

        return RunCleanmgrAsync($"/sagerun:{ProfileId}");
    }

    /// <summary>
    /// Lanza cleanmgr y espera a que cierre. UseShellExecute=false para tener el
    /// handle del proceso y poder esperarlo; la app ya corre elevada por manifest,
    /// así que cleanmgr hereda la elevación y ve todas las categorías.
    /// </summary>
    private async Task<CommandResult> RunCleanmgrAsync(string arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "cleanmgr.exe",
                Arguments = arguments,
                UseShellExecute = false
            };

            using var process = Process.Start(startInfo);
            if (process is null)
                return new CommandResult(false, "No se pudo iniciar el Liberador de espacio.",
                    "No se pudo iniciar el Liberador de espacio.");

            await process.WaitForExitAsync();
            _logging.LogInfo($"Liberador de espacio: cleanmgr {arguments} terminó con código {process.ExitCode}.");

            return new CommandResult(true, "El Liberador de espacio terminó.",
                "El Liberador de espacio terminó.");
        }
        catch (Exception ex)
        {
            _logging.LogError($"No se pudo ejecutar cleanmgr {arguments}", ex);
            return new CommandResult(false,
                $"No se pudo ejecutar el Liberador de espacio: {ex.Message}",
                "No se pudo ejecutar el Liberador de espacio: {0}",
                new object?[] { ex.Message });
        }
    }
}
