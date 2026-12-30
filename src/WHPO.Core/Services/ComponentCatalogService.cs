using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Services;

public enum ComponentStage { Downloading, Verifying, Extracting, Loading, Done }

/// <summary>Progreso de una instalación de componente (para la card del Workshop).</summary>
public sealed record ComponentProgress(ComponentStage Stage, int Percent);

/// <summary>Resultado de traer el catálogo (components.json) desde GitHub.</summary>
public sealed class CatalogFetchResult
{
    public ComponentCatalog? Catalog { get; init; }
    /// <summary>True si el catálogo salió de la copia local por no poder llegar a GitHub.</summary>
    public bool FromCache { get; init; }
    /// <summary>Fecha de la copia local (si FromCache).</summary>
    public DateTime? CachedAt { get; init; }
    public string? Error { get; init; }
    /// <summary>
    /// True si el fallo fue por no poder llegar a GitHub (sin internet, DNS, timeout).
    /// La UI usa esto para no decir «sin conexión» cuando el servidor respondió un error.
    /// </summary>
    public bool NoConnection { get; init; }
}

/// <summary>Resultado de una instalación.</summary>
public sealed class InstallOutcome
{
    public bool Success { get; init; }
    /// <summary>Mensaje de error (texto fuente en español, pasable por I18n.T).</summary>
    public string? Error { get; init; }
    public IWinForgeComponent? Component { get; init; }
}

/// <summary>
/// Workshop de WinForge: catálogo + instalación/desinstalación de componentes.
///
/// Cómo se descarga un componente (paso a paso):
///  1. El catálogo vive en el repo (ProjectEndpoints.ComponentCatalog, servido por
///     raw.githubusercontent para evitar el límite de 60 req/h de la API) y se
///     cachea localmente para modo offline.
///  2. "Instalar": descarga el asset zip de la Release indicado por la entrada,
///     verifica SHA-256 contra el manifest, extrae a
///     %LOCALAPPDATA%\WHPO\Modules\&lt;id&gt;\&lt;versión&gt; (atómico: temp → rename),
///     carga la DLL con un AssemblyLoadContext aislado y valida MinAppVersion.
///  3. "Desinstalar": quita el registro y renombra la carpeta a *.uninstalled-*;
///     el assembly queda en memoria hasta reiniciar la app (descarga final del ALC),
///     y esas carpetas se borran en el arranque siguiente.
/// Un update de la app JAMÁS crashea por un módulo viejo: si MinAppVersion no se
/// cumple, el componente no se carga (la UI muestra "requiere WinForge X.Y").
/// </summary>
public sealed class ComponentCatalogService
{
    // La URL del repositorio la define ProjectEndpoints (único lugar a tocar si el
    // proyecto se muda de repo).
    private readonly ILoggingService _logging;
    private readonly ISettingsService _settings;
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// URL del catálogo. Se puede sobrescribir con el setting "workshop.catalogUrl"
    /// (útil para probar el flujo contra un servidor local antes de publicar al repo).
    /// </summary>
    public string CatalogUrl =>
        _settings.Get("workshop.catalogUrl", ProjectEndpoints.ComponentCatalog);

    private static string RootDir => AppPaths.RootDir;
    private static string ModulesRoot => Path.Combine(RootDir, "Modules");
    private static string StorePath => Path.Combine(RootDir, "modules.json");
    private static string CachePath => Path.Combine(RootDir, "components.cache.json");

    // Última copia leída del disco: el arranque ya la carga para registrar los textos de
    // los componentes y el Workshop la reusa sin volver a leer ni deserializar el JSON.
    private readonly object _cacheLock = new();
    private ComponentCatalog? _memoryCache;

    public ComponentCatalogService(ISettingsService settings, ILoggingService logging)
    {
        _settings = settings;
        _logging = logging;
        // Descompresión automática: el catálogo viaja comprimido (gzip) desde GitHub y pesa
        // menos de la mitad; el JSON se lee igual. La conexión usa ConnectAsync para no
        // quedar esperando ~10 s cuando la red anuncia IPv6 pero no tiene salida IPv6.
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = ConnectAsync,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WinForge-Workshop/1.0");
    }

    private static readonly TimeSpan ConnectAttemptTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Conecta el socket priorizando IPv4. En algunas redes Windows anuncia IPv6 pero no
    /// hay ruta real: si se intenta IPv6 primero, la descarga tarda ~10 s en empezar hasta
    /// caer a IPv4. Se prueba cada dirección con un tope corto y se pasa a la siguiente.
    /// </summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = new[] { literal };
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }

        var ordered = addresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Concat(addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6))
            .ToArray();
        if (ordered.Length == 0)
            throw new HttpRequestException($"No se pudo resolver el host '{host}'.");

        Exception? lastError = null;
        foreach (var address in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(ConnectAttemptTimeout);
                await socket.ConnectAsync(new IPEndPoint(address, port), attempt.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
                lastError = new TimeoutException($"Tiempo de conexión agotado con {address}.");
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
            }
        }

        ct.ThrowIfCancellationRequested();
        throw lastError ?? new HttpRequestException($"No se pudo conectar con '{host}'.");
    }

    // =====================================================================
    // Catálogo
    // =====================================================================

    /// <summary>
    /// Componentes RETIRADOS: el filtro vive acá para que un catálogo viejo cacheado no los
    /// resucite: no se listan en el Workshop, no se pueden instalar y, si estaban instalados,
    /// se desinstalan solos.
    ///
    /// "latencia" es el medidor de DPC/ISR del kernel: dejó de ser una pestaña propia porque la
    /// medición de latencia de entrada vive ahora dentro de Overclock USB. "overlay" es el
    /// Overlay de métricas: se quitó del proyecto y del catálogo en la 0.8.7.
    /// </summary>
    private static readonly HashSet<string> RetiredComponentIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "latencia",
        "overlay"
    };

    /// <summary>
    /// Lee el catálogo de la copia en disco, SIN red. Se usa al arrancar para registrar los
    /// textos que traen los componentes (nombre, descripción y su propia UI) antes de que se
    /// construya la ventana: si eso dependiera de abrir el Workshop, una pestaña de componente
    /// abierta sin haber pasado por el Workshop quedaría sin traducir.
    /// Devuelve null si todavía no hay copia (primer arranque).
    /// </summary>
    public ComponentCatalog? ReadCachedCatalog()
    {
        lock (_cacheLock)
        {
            if (_memoryCache != null) return _memoryCache;
        }
        try
        {
            if (!File.Exists(CachePath)) return null;
            var catalog = JsonSerializer.Deserialize<ComponentCatalog>(File.ReadAllText(CachePath), _json);
            if (catalog != null)
            {
                DropRetiredComponents(catalog);
                lock (_cacheLock) { _memoryCache = catalog; }
            }
            return catalog;
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Workshop: no se pudo leer el catálogo cacheado: {ex.Message}");
            return null;
        }
    }

    /// <summary>Trae el catálogo desde el repo; si falla, devuelve la copia cacheada.</summary>
    public async Task<CatalogFetchResult> FetchCatalogAsync(CancellationToken ct = default)
    {
        try
        {
            // ConfigureAwait(false): el parseo del JSON y la escritura de la copia local corren
            // en un hilo de trabajo; la UI solo recibe el resultado final.
            // no-cache: raw.githubusercontent cachea el JSON ~5 min en el CDN; sin esto una
            // versión recién publicada tarda en aparecer aunque la copia local ya sea vieja.
            var json = await GetStringAsync(CatalogUrl, ct, bypassCache: true).ConfigureAwait(false);
            var catalog = JsonSerializer.Deserialize<ComponentCatalog>(json, _json);
            if (catalog == null) throw new InvalidDataException("components.json vacío o inválido.");
            DropRetiredComponents(catalog);
            lock (_cacheLock) { _memoryCache = catalog; }
            try
            {
                Directory.CreateDirectory(RootDir);
                await File.WriteAllTextAsync(CachePath, json, ct).ConfigureAwait(false);
            }
            catch (Exception ex) { _logging.LogWarning($"Workshop: no se pudo cachear el catálogo: {ex.Message}"); }
            return new CatalogFetchResult { Catalog = catalog };
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Workshop: no se pudo bajar el catálogo: {ex.Message}");
            // Fallback: última copia buena guardada en disco (modo offline). Suele estar ya
            // en memoria (la leyó el arranque o el propio Workshop), así que no se relee.
            try
            {
                var cached = ReadCachedCatalog();
                if (cached != null)
                {
                    DateTime? cachedAt = File.Exists(CachePath) ? File.GetLastWriteTime(CachePath) : null;
                    return new CatalogFetchResult
                    {
                        Catalog = cached,
                        FromCache = true,
                        CachedAt = cachedAt,
                        NoConnection = NetworkError.IsConnectionFailure(ex)
                    };
                }
            }
            catch (Exception ex2) { _logging.LogWarning($"Workshop: la copia cacheada tampoco se pudo leer: {ex2.Message}"); }
            return new CatalogFetchResult
            {
                Error = ex.Message,
                NoConnection = NetworkError.IsConnectionFailure(ex)
            };
        }
    }

    // =====================================================================
    // Retirados
    // =====================================================================

    /// <summary>
    /// Saca del catálogo los componentes retirados y desinstala los que estuvieran instalados en
    /// ESTA máquina (el registro vive en modules.json, así que la limpieza es idempotente: la
    /// segunda vez no encuentra nada). La carpeta se renombra a *.uninstalled-* y el arranque
    /// siguiente la borra, igual que una desinstalación normal.
    /// </summary>
    private void DropRetiredComponents(ComponentCatalog catalog)
    {
        try
        {
            catalog.Components.RemoveAll(entry => RetiredComponentIds.Contains(entry.Id ?? ""));
            foreach (var id in RetiredComponentIds)
            {
                if (GetInstalled().Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)))
                {
                    _logging.LogInfo($"Workshop: '{id}' está retirado: se desinstala solo.");
                    Uninstall(id);
                }
            }
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Workshop: no se pudieron filtrar los componentes retirados: {ex.Message}");
        }
    }

    // =====================================================================
    // Instalados (persistencia en modules.json)
    // =====================================================================

    /// <summary>Lista de componentes instalados (modules.json).</summary>
    public List<InstalledComponentRecord> GetInstalled()
    {
        try
        {
            if (!File.Exists(StorePath)) return new List<InstalledComponentRecord>();
            var store = JsonSerializer.Deserialize<InstalledStore>(File.ReadAllText(StorePath), _json);
            return store?.Installed ?? new List<InstalledComponentRecord>();
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Workshop: no se pudo leer modules.json: {ex.Message}");
            return new List<InstalledComponentRecord>();
        }
    }

    private void SaveInstalled(List<InstalledComponentRecord> list)
    {
        Directory.CreateDirectory(RootDir);
        File.WriteAllText(StorePath, JsonSerializer.Serialize(new InstalledStore { Installed = list }, _json));
    }

    private sealed class InstalledStore
    {
        public List<InstalledComponentRecord> Installed { get; set; } = new();
    }

    /// <summary>
    /// Al arrancar: borra carpetas de desinstalaciones pendientes (*.uninstalled-*).
    /// El DLL quedó cargado en la sesión anterior y no se podía borrar en caliente;
    /// ahora la app arrancó de nuevo y sí.
    /// </summary>
    public void CleanupPendingUninstalls()
    {
        try
        {
            if (!Directory.Exists(ModulesRoot)) return;
            foreach (var dir in Directory.GetDirectories(ModulesRoot, "*.uninstalled-*"))
            {
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception ex) { _logging.LogWarning($"Workshop: no se pudo borrar {dir}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { _logging.LogWarning($"Workshop: limpieza de desinstalaciones: {ex.Message}"); }
    }

    // =====================================================================
    // Carga de componentes (AssemblyLoadContext aislado)
    // =====================================================================

    /// <summary>
    /// Carga un componente instalado desde su carpeta. Devuelve null + error si el
    /// assembly no se puede cargar o si MinAppVersion no se cumple.
    /// </summary>
    public IWinForgeComponent? LoadInstalled(InstalledComponentRecord record, out string? error)
    {
        error = null;
        try
        {
            if (!Directory.Exists(record.Path))
            {
                error = "La carpeta del componente ya no existe.";
                return null;
            }
            var ctx = new ComponentLoadContext(record.Path);
            var component = FindComponentInContext(ctx, record.Path, out var loadError);
            if (component == null)
            {
                error = loadError;
                return null;
            }
            if (!IsVersionCompatible(component.MinAppVersion))
            {
                error = $"Incompatible: requiere WinForge {component.MinAppVersion} o superior.";
                return null;
            }
            return component;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logging.LogError($"Workshop: error cargando componente '{record.Id}': {ex.Message}", ex);
            return null;
        }
    }

    /// <summary>True si la versión actual de la app cumple el mínimo del componente.</summary>
    public static bool IsVersionCompatible(string minAppVersion)
    {
        if (string.IsNullOrWhiteSpace(minAppVersion)) return true;
        return CompareVersions(AppUpdateService.CurrentVersion(), minAppVersion) >= 0;
    }

    /// <summary>Compara versiones semver "X.Y.Z" (&gt;0 si a es más nueva que b).</summary>
    public static int CompareVersions(string a, string b)
    {
        var pa = ParseParts(a);
        var pb = ParseParts(b);
        for (int i = 0; i < 3; i++)
        {
            int d = pa[i].CompareTo(pb[i]);
            if (d != 0) return d;
        }
        return 0;
    }

    private static int[] ParseParts(string v)
    {
        var parts = new[] { 0, 0, 0 };
        var tokens = v.Trim().Split('.');
        for (int i = 0; i < tokens.Length && i < 3; i++)
            if (int.TryParse(tokens[i].Trim(), out var n)) parts[i] = n;
        return parts;
    }

    /// <summary>Carga los componentes instalados para registrarlos en el registry al arrancar.</summary>
    public List<IWinForgeComponent> LoadInstalledComponents()
    {
        var result = new List<IWinForgeComponent>();
        foreach (var record in GetInstalled())
        {
            // Retirado: no se registra (sin pestaña, sin UI usable) y se limpia acá
            // mismo, sin esperar a que se baje el catálogo: si no, el retirado se
            // cargaba igual y quedaba usable toda la sesión (DropRetiredComponents
            // limpiaba el registro y la carpeta, pero no el registry ya cargado).
            if (RetiredComponentIds.Contains(record.Id))
            {
                _logging.LogInfo($"Workshop: '{record.Id}' está retirado: no se carga y se desinstala.");
                Uninstall(record.Id);
                continue;
            }

            var component = LoadInstalled(record, out var error);
            if (component == null)
            {
                _logging.LogWarning($"Workshop: '{record.Id}' no se cargó ({error}).");
                continue;
            }
            result.Add(component);
            _logging.LogInfo($"Workshop: componente instalado cargado: {component.Id} v{component.Version}.");
        }
        return result;
    }

    // =====================================================================
    // Actualización de componentes instalados
    // =====================================================================

    /// <summary>
    /// Busca versiones nuevas en el catálogo y actualiza los componentes YA instalados.
    /// Cada actualización se valida igual que una instalación (SHA-256, extracción atómica,
    /// compatibilidad con la app). El registro de modules.json queda apuntando a la versión
    /// nueva, así el próximo arranque carga el componente actualizado.
    /// <paramref name="stableOnly"/>: solo instala versiones con la badge "Estable"
    /// (stable: true en components.json), como pide la actualización automática de
    /// Configuración → Actualizaciones. Con false toma la última publicada.
    /// Nunca baja de versión. Devuelve true si el catálogo se pudo leer de la red (aunque
    /// no hubiera nada para actualizar); false si se usó la copia cacheada o no hubo conexión.
    /// </summary>
    public async Task<bool> UpdateInstalledComponentsAsync(bool stableOnly, CancellationToken ct = default)
    {
        var installed = GetInstalled();
        if (installed.Count == 0) return true;

        var fetch = await FetchCatalogAsync(ct).ConfigureAwait(false);
        var catalog = fetch.Catalog;
        if (catalog == null || fetch.FromCache) return false;

        foreach (var record in installed)
        {
            try
            {
                var entry = catalog.Components.FirstOrDefault(c => string.Equals(c.Id, record.Id, StringComparison.OrdinalIgnoreCase));
                if (entry == null) continue;

                // Versión objetivo: con stableOnly, la más nueva que tenga la badge
                // "Estable" (el Workshop la marca con v.Stable); si no, la última publicada.
                var candidates = entry.AllVersions();
                var target = !stableOnly
                    ? candidates.FirstOrDefault()
                    : candidates
                        .Where(v => v.Stable)
                        .OrderByDescending(v => v.Version, Comparer<string>.Create(CompareVersions))
                        .FirstOrDefault();
                if (target == null || string.IsNullOrWhiteSpace(target.Url)) continue;
                if (CompareVersions(target.Version, record.Version) <= 0) continue;
                if (!IsVersionCompatible(target.MinAppVersion)) continue;

                var targetEntry = entry.WithVersion(target);
                _logging.LogInfo($"Workshop: actualización automática de '{entry.Id}': v{record.Version} → v{target.Version}.");
                var outcome = await InstallAsync(targetEntry, null, ct).ConfigureAwait(false);
                if (outcome.Success)
                    _logging.LogInfo($"Workshop: componente actualizado: {entry.Id} v{target.Version}.");
                else
                    _logging.LogWarning($"Workshop: no se pudo actualizar '{entry.Id}': {outcome.Error}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logging.LogWarning($"Workshop: error actualizando '{record.Id}': {ex.Message}"); }
        }
        return true;
    }

    // =====================================================================
    // Instalación / desinstalación
    // =====================================================================

    /// <summary>
    /// Descarga e instala el componente del catálogo. Reporta progreso (etapa +
    /// porcentaje). Al terminar, el componente queda registrado en modules.json.
    /// </summary>
    /// <param name="version">
    /// Versión concreta a instalar (para elegir una anterior desde el desplegable del
    /// Workshop). Null = la versión actual de la entrada del catálogo.
    /// </param>
    public async Task<InstallOutcome> InstallAsync(ComponentCatalogEntry entry, IProgress<ComponentProgress>? progress, CancellationToken ct = default, ComponentVersion? version = null)
    {
        var target = version != null ? entry.WithVersion(version) : entry;
        entry = target;
        if (string.IsNullOrWhiteSpace(entry.Url))
            return new InstallOutcome { Success = false, Error = "La entrada del catálogo no tiene URL de descarga." };
        if (!IsVersionCompatible(entry.MinAppVersion))
            return new InstallOutcome { Success = false, Error = $"Incompatible: requiere WinForge {entry.MinAppVersion} o superior." };

        string? tempZip = null;
        try
        {
            // 1) Descarga con progreso (a un temp antes de verificar).
            Directory.CreateDirectory(ModulesRoot);
            tempZip = Path.Combine(ModulesRoot, $"{entry.Id}-{entry.Version}.zip.tmp");
            progress?.Report(new ComponentProgress(ComponentStage.Downloading, 0));
            await DownloadToFileAsync(entry.Url, tempZip, entry.SizeBytes, progress, ct);

            // 2) Verificación de integridad: SHA-256 del archivo descargado vs manifest.
            progress?.Report(new ComponentProgress(ComponentStage.Verifying, 100));
            var actualHash = await ComputeSha256Async(tempZip, ct);
            var expected = (entry.Sha256 ?? "").Trim().ToLowerInvariant();
            if (expected.Length > 0 && !string.Equals(actualHash, expected, StringComparison.Ordinal))
            {
                _logging.LogWarning($"Workshop: fallo de integridad para '{entry.Id}': esperado {expected}, obtenido {actualHash}.");
                return new InstallOutcome { Success = false, Error = "Fallo de integridad: el archivo descargado no coincide con el manifest (SHA-256)." };
            }

            // 3) Extracción atómica: primero a una carpeta temp, luego rename.
            var destDir = Path.Combine(ModulesRoot, entry.Id, entry.Version);
            var tmpDir = destDir + ".tmp";
            progress?.Report(new ComponentProgress(ComponentStage.Extracting, 100));
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            ZipFile.ExtractToDirectory(tempZip, tmpDir, overwriteFiles: true);
            if (Directory.Exists(destDir)) Directory.Delete(destDir, recursive: true);
            Directory.Move(tmpDir, destDir);

            // 4) Carga y validación del componente.
            progress?.Report(new ComponentProgress(ComponentStage.Loading, 100));
            var record = new InstalledComponentRecord
            {
                Id = entry.Id,
                Version = entry.Version,
                Path = destDir,
                InstalledAt = DateTime.Now.ToString("O", CultureInfo.InvariantCulture)
            };
            var component = LoadInstalled(record, out var loadError);
            if (component == null)
            {
                try { Directory.Delete(destDir, recursive: true); } catch { }
                return new InstallOutcome { Success = false, Error = loadError ?? "El componente no se pudo cargar." };
            }

            // 5) Persistir en modules.json (reemplaza si ya estaba).
            var all = GetInstalled();
            var previous = all.FirstOrDefault(r => string.Equals(r.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
            all.RemoveAll(r => string.Equals(r.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
            all.Add(record);
            SaveInstalled(all);

            // Si se cambió de versión, la carpeta anterior queda cargada en memoria: se
            // renombra a *.uninstalled-* y el arranque siguiente la borra (igual que
            // Desinstalar).
            if (previous != null && !string.Equals(previous.Path, destDir, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(previous.Path))
            {
                try { Directory.Move(previous.Path, previous.Path + ".uninstalled-" + DateTime.UtcNow.Ticks); }
                catch (Exception ex) { _logging.LogWarning($"Workshop: no se pudo renombrar la versión anterior de '{entry.Id}': {ex.Message}"); }
            }

            _logging.LogInfo($"Workshop: componente instalado: {entry.Id} v{entry.Version} ({actualHash[..12]}…).");
            progress?.Report(new ComponentProgress(ComponentStage.Done, 100));
            return new InstallOutcome { Success = true, Component = component };
        }
        catch (OperationCanceledException)
        {
            return new InstallOutcome { Success = false, Error = "Instalación cancelada." };
        }
        catch (Exception ex)
        {
            _logging.LogError($"Workshop: error instalando '{entry.Id}': {ex.Message}", ex);
            // La descarga es el único paso de la instalación que sale a internet: si el
            // fallo fue de red, se dice eso (clave traducible) en vez de la excepción.
            return new InstallOutcome
            {
                Success = false,
                Error = NetworkError.IsConnectionFailure(ex)
                    ? "No se pudo descargar el componente. Verificá tu conexión a internet e intentá de nuevo."
                    : $"No se pudo instalar el componente: {ex.Message}"
            };
        }
        finally
        {
            try { if (tempZip != null && File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    /// <summary>
    /// Desinstala un componente: quita el registro de modules.json y renombra su
    /// carpeta (el DLL cargado no se puede borrar en caliente; la carpeta renombrada
    /// se borra en el próximo arranque).
    /// </summary>
    public bool Uninstall(string id)
    {
        try
        {
            var all = GetInstalled();
            var record = all.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            all.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            SaveInstalled(all);
            if (record != null && Directory.Exists(record.Path))
            {
                var graveyard = record.Path + ".uninstalled-" + DateTime.UtcNow.Ticks;
                try { Directory.Move(record.Path, graveyard); }
                catch (Exception ex) { _logging.LogWarning($"Workshop: no se pudo renombrar la carpeta de '{id}': {ex.Message}"); }
            }
            _logging.LogInfo($"Workshop: componente desinstalado: {id} (el DLL se libera por completo al reiniciar la app).");
            return true;
        }
        catch (Exception ex)
        {
            _logging.LogError($"Workshop: error desinstalando '{id}': {ex.Message}", ex);
            return false;
        }
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private async Task DownloadToFileAsync(string url, string destPath, long expectedSize, IProgress<ComponentProgress>? progress, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = File.Create(destPath);
        var buffer = new byte[64 * 1024];
        long total = expectedSize > 0 ? expectedSize : resp.Content.Headers.ContentLength ?? 0;
        long read = 0;
        int lastReported = -1;
        int n;
        while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            read += n;
            if (total > 0)
            {
                int pct = (int)Math.Min(100, read * 100 / total);
                if (pct != lastReported)
                {
                    lastReported = pct;
                    progress?.Report(new ComponentProgress(ComponentStage.Downloading, pct));
                }
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task<string> GetStringAsync(string url, CancellationToken ct, bool bypassCache = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (bypassCache)
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        using var resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Busca el primer tipo exportado que implemente IWinForgeComponent dentro de
    /// las DLLs de la carpeta, cargadas en el ALC dado. Los DLL que fallen (nativos,
    /// parciales) se saltan uno por uno.
    /// </summary>
    private static IWinForgeComponent? FindComponentInContext(ComponentLoadContext ctx, string folder, out string? error)
    {
        error = null;
        var dlls = Directory.GetFiles(folder, "*.dll")
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
        foreach (var dll in dlls)
        {
            if (Path.GetFileName(dll).EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase)) continue;
            Assembly asm;
            try { asm = ctx.LoadFromAssemblyPath(dll); }
            catch (BadImageFormatException) { continue; } // DLL nativa u otra arquitectura
            catch (FileLoadException) { continue; }
            IWinForgeComponent? component = null;
            try
            {
                var contract = typeof(IWinForgeComponent);
                foreach (var type in asm.GetExportedTypes())
                {
                    if (type.IsAbstract || type.IsInterface) continue;
                    if (!contract.IsAssignableFrom(type)) continue;
                    if (type.GetConstructor(Type.EmptyTypes) == null) continue;
                    component = (IWinForgeComponent)Activator.CreateInstance(type)!;
                    break;
                }
            }
            catch (Exception ex)
            {
                error = $"El ensamblado {Path.GetFileName(dll)} no se pudo inspeccionar: {ex.Message}";
                continue;
            }
            if (component != null) return component;
        }
        return null;
    }

    /// <summary>
    /// ALC aislado y collectible por componente: resuelve los DLL propios desde la
    /// carpeta del componente y delega TODO lo demás (WHPO.Core, WinAppSDK,
    /// dependencias del runtime) al contexto por defecto de la app.
    /// </summary>
    private sealed class ComponentLoadContext : AssemblyLoadContext
    {
        private readonly string _folder;

        public ComponentLoadContext(string folder) : base($"wf-comp-{Path.GetFileName(folder)}", isCollectible: true)
        {
            _folder = folder;
        }

        protected override Assembly? Load(AssemblyName name)
        {
            var candidate = Path.Combine(_folder, name.Name + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }
}
