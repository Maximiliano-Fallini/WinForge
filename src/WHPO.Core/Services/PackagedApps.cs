using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace WHPO.Core.Services;

/// <summary>
/// Detección de procesos empaquetados (MSIX/UWP) y de los procesos hospedados que
/// corren en nombre de una app (backgroundTaskHost.exe, RuntimeBroker.exe...).
///
/// El Administrador de tareas muestra esos procesos con el nombre de la app dueña
/// ("Microsoft Store"): el proceso es backgroundTaskHost.exe pero tiene la identidad
/// del paquete. Acá se resuelve esa identidad (GetPackageFullName) y el nombre visible
/// del paquete (repositorio AppModel del usuario + SHLoadIndirectString para los
/// nombres en ms-resource), así WinForge puede mostrar lo mismo que el Administrador
/// de tareas y las listas del Modo rendimiento pueden apuntar a la app con una
/// entrada "pkg:&lt;familia&gt;".
/// </summary>
public static class PackagedApps
{
    /// <summary>Prefijo de una entrada de lista que apunta a una app empaquetada.</summary>
    public const string EntryPrefix = "pkg:";

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;
    private const string RepositoryPackagesPath =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetPackageFullName(IntPtr hProcess, ref int packageFullNameLength, StringBuilder? packageFullName);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    // familia → nombre visible. El nombre de un paquete instalado no cambia en caliente.
    private static readonly ConcurrentDictionary<string, string> DisplayNameCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string?> LaunchIdCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string?> LogoPathCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> SystemFamilyCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Identidad de paquete del proceso: nombre completo (con versión) y familia
    /// (Nombre_PublisherId). False si el proceso no pertenece a un paquete.
    /// </summary>
    public static bool TryGetPackage(int pid, out string fullName, out string familyName)
    {
        fullName = string.Empty;
        familyName = string.Empty;
        if (pid <= 0) return false;
        IntPtr h = IntPtr.Zero;
        try
        {
            h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero) return false;
            int len = 0;
            int rc = GetPackageFullName(h, ref len, null);
            if (rc != ErrorInsufficientBuffer || len <= 0) return false;
            var sb = new StringBuilder(len);
            rc = GetPackageFullName(h, ref len, sb);
            if (rc != 0 || sb.Length == 0) return false;
            fullName = sb.ToString();
            familyName = FamilyFromFullName(fullName);
            return familyName.Length > 0;
        }
        catch { return false; }
        finally { if (h != IntPtr.Zero) CloseHandle(h); }
    }

    /// <summary>Familia de paquete del proceso (vacía si no es empaquetado).</summary>
    public static bool TryGetFamily(int pid, out string familyName)
    {
        if (TryGetPackage(pid, out _, out familyName)) return true;
        familyName = string.Empty;
        return false;
    }

    /// <summary>
    /// Nombre visible de la app dueña del paquete para ese proceso en ejecución
    /// ("Microsoft Store" para backgroundTaskHost.exe hospedando la Store).
    /// Null si el proceso no es empaquetado.
    /// </summary>
    public static string? GetDisplayNameForPid(int pid)
    {
        if (!TryGetPackage(pid, out var fullName, out var familyName)) return null;
        return ResolveDisplayName(fullName, familyName);
    }

    /// <summary>Nombre visible de una familia de paquete (p. ej. "Microsoft.WindowsStore_8wekyb3d8bbwe").</summary>
    public static string GetDisplayName(string familyName)
    {
        if (string.IsNullOrEmpty(familyName)) return string.Empty;
        if (DisplayNameCache.TryGetValue(familyName, out var cached)) return cached;

        string? fullName = null;
        try { fullName = FindInstalledFullName(familyName); } catch { }
        if (fullName != null) return ResolveDisplayName(fullName, familyName);
        return FallbackName(familyName);
    }

    /// <summary>AUMID (familia!AppId) para abrir la app por shell:AppsFolder; null si no se pudo resolver.</summary>
    public static string? GetAppUserModelId(string familyName)
    {
        if (string.IsNullOrEmpty(familyName)) return null;
        if (LaunchIdCache.TryGetValue(familyName, out var cached)) return cached;
        string? aumid = null;
        try
        {
            var root = GetPackageRoot(familyName);
            if (root != null)
            {
                var appId = ReadManifestAppId(root);
                if (!string.IsNullOrEmpty(appId)) aumid = familyName + "!" + appId;
            }
        }
        catch { }
        LaunchIdCache[familyName] = aumid;
        return aumid;
    }

    /// <summary>Destino shell:AppsFolder\... para lanzar la app empaquetada; null si no se pudo resolver.</summary>
    public static string? GetLaunchTarget(string familyName)
        => GetAppUserModelId(familyName) is { Length: > 0 } id ? "shell:AppsFolder\\" + id : null;

    /// <summary>
    /// Ruta del logo PNG de la app (PackageRootFolder + AppxManifest; si el
    /// manifiesto nombra un archivo base, resuelve la variante .scale-XXX.png).
    /// Null si el paquete no tiene logo legible.
    /// </summary>
    public static string? GetLogoPath(string familyName)
    {
        if (string.IsNullOrEmpty(familyName)) return null;
        if (LogoPathCache.TryGetValue(familyName, out var cached)) return cached;
        string? logo = null;
        try
        {
            var root = GetPackageRoot(familyName);
            if (root != null) logo = ResolveManifestLogo(root);
        }
        catch { }
        LogoPathCache[familyName] = logo;
        return logo;
    }

    /// <summary>
    /// ¿Paquete de componente del shell (Inicio, experiencia del shell, búsqueda…)?
    /// Viven en Windows\SystemApps y no son apps que el usuario elige: no se
    /// ofrecen en las listas de procesos de la Biblioteca ni del Modo rendimiento.
    /// </summary>
    public static bool IsSystemFamily(string familyName)
    {
        if (string.IsNullOrEmpty(familyName)) return false;
        return SystemFamilyCache.GetOrAdd(familyName, ComputeIsSystemFamily);
    }

    private static bool ComputeIsSystemFamily(string familyName)
    {
        try
        {
            var root = GetPackageRoot(familyName);
            if (root == null) return false;
            var systemApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps")
                .TrimEnd('\\') + "\\";
            return root.StartsWith(systemApps, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string? GetPackageRoot(string familyName)
    {
        var fullName = FindInstalledFullName(familyName);
        if (fullName == null) return null;
        using var key = Registry.CurrentUser.OpenSubKey(RepositoryPackagesPath + "\\" + fullName);
        return key?.GetValue("PackageRootFolder") is string root
            && !string.IsNullOrWhiteSpace(root) && Directory.Exists(root)
            ? root
            : null;
    }

    private static string? ReadManifestAppId(string root)
    {
        try
        {
            var path = Path.Combine(root, "AppxManifest.xml");
            if (!File.Exists(path)) return null;
            var doc = XDocument.Load(path);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            var app = doc.Root?.Element(ns + "Applications")?.Elements(ns + "Application").FirstOrDefault();
            var id = app?.Attribute("Id")?.Value;
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }
        catch { return null; }
    }

    private static string? ResolveManifestLogo(string root)
    {
        try
        {
            var path = Path.Combine(root, "AppxManifest.xml");
            if (!File.Exists(path)) return null;
            var doc = XDocument.Load(path);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            string? rel = null;
            foreach (var app in doc.Root?.Element(ns + "Applications")?.Elements(ns + "Application") ?? Enumerable.Empty<XElement>())
            {
                var sq = app.Attribute("Square44x44Logo")?.Value;
                if (!string.IsNullOrWhiteSpace(sq)) { rel = sq; break; }
            }
            rel ??= doc.Root?.Element(ns + "Properties")?.Element(ns + "Logo")?.Value;
            if (string.IsNullOrWhiteSpace(rel)) return null;
            var candidate = Path.Combine(root, rel.Replace('/', '\\'));
            if (File.Exists(candidate)) return candidate;
            var dir = Path.GetDirectoryName(candidate);
            var baseName = Path.GetFileNameWithoutExtension(candidate);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(baseName) || !Directory.Exists(dir)) return null;
            return Directory.EnumerateFiles(dir, baseName + ".*.png")
                .OrderByDescending(f =>
                {
                    try { return new FileInfo(f).Length; } catch { return 0L; }
                })
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>Familia de un nombre completo: "Nombre_Versión_Arq_IdEditor_PublisherId" → "Nombre_PublisherId".</summary>
    public static string FamilyFromFullName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return string.Empty;
        var parts = fullName.Split('_');
        if (parts.Length < 2 || parts[0].Length == 0 || parts[^1].Length == 0) return string.Empty;
        return parts[0] + "_" + parts[^1];
    }

    /// <summary>¿La entrada de una lista del Modo rendimiento apunta a una app empaquetada?</summary>
    public static bool IsEntry(string? entry)
        => !string.IsNullOrEmpty(entry) && entry.StartsWith(EntryPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Familia de paquete de una entrada "pkg:..."; null si la entrada es un exe común.</summary>
    public static string? FamilyFromEntry(string? entry)
        => IsEntry(entry) ? entry!.Substring(EntryPrefix.Length) : null;

    public static string EntryForFamily(string familyName) => EntryPrefix + familyName;

    /// <summary>Texto visible de una entrada: el nombre de la app para "pkg:...", el nombre tal cual para un exe.</summary>
    public static string LabelForEntry(string entry)
    {
        var family = FamilyFromEntry(entry);
        return string.IsNullOrEmpty(family) ? entry : GetDisplayName(family);
    }

    /// <summary>
    /// Pids vivos que pertenecen a la familia de paquete: la app y sus procesos
    /// hospedados (backgroundTaskHost, RuntimeBroker...).
    /// </summary>
    public static List<int> FindPidsForFamily(string familyName)
    {
        var pids = new List<int>();
        if (string.IsNullOrEmpty(familyName)) return pids;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (TryGetFamily(p.Id, out var family) && string.Equals(family, familyName, StringComparison.OrdinalIgnoreCase))
                        pids.Add(p.Id);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return pids;
    }

    private static string ResolveDisplayName(string fullName, string familyName)
    {
        if (DisplayNameCache.TryGetValue(familyName, out var cached)) return cached;
        if (ResolveDisplayNameFromRegistry(fullName) is { Length: > 0 } resolved)
        {
            DisplayNameCache[familyName] = resolved;
            return resolved;
        }
        return FallbackName(familyName);
    }

    /// <summary>"Microsoft.WindowsStore_8wekyb3d8bbwe" → "Microsoft.WindowsStore" (si el nombre no se pudo resolver).</summary>
    private static string FallbackName(string familyName)
    {
        int i = familyName.LastIndexOf('_');
        return i > 0 ? familyName[..i] : familyName;
    }

    /// <summary>Nombre completo instalado de una familia: subclave del repositorio AppModel del usuario.</summary>
    private static string? FindInstalledFullName(string familyName)
    {
        using var packages = Registry.CurrentUser.OpenSubKey(RepositoryPackagesPath);
        if (packages == null) return null;
        foreach (var name in packages.GetSubKeyNames())
            if (string.Equals(FamilyFromFullName(name), familyName, StringComparison.OrdinalIgnoreCase))
                return name;
        return null;
    }

    /// <summary>
    /// Valor DisplayName del paquete en el repositorio AppModel. Puede ser literal
    /// ("Microsoft Store") o una cadena indirecta ("@{...?ms-resource://...}") que se
    /// resuelve con SHLoadIndirectString, igual que hace el Administrador de tareas.
    /// </summary>
    private static string? ResolveDisplayNameFromRegistry(string fullName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RepositoryPackagesPath + "\\" + fullName);
            if (key?.GetValue("DisplayName") is not string raw || string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim();
            if (!raw.StartsWith("@", StringComparison.Ordinal)) return raw;
            var sb = new StringBuilder(512);
            if (SHLoadIndirectString(raw, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0)
                return sb.ToString().Trim();
            return null;
        }
        catch { return null; }
    }
}
