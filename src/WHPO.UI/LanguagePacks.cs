using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WHPO.Core.Services;
using WHPO.Core.Services.Interfaces;

namespace WHPO_UI;

/// <summary>
/// Puente entre el servicio de paquetes de idioma (Core) y el motor de
/// traducciones (UI): carga los packs instalados al arrancar, activa un idioma
/// descargado en caliente y expone el catálogo para el selector del navbar y el
/// paso de idioma del onboarding.
///
/// Flujo completo de un idioma descargable:
///   1. Al arrancar, <see cref="Initialize"/> mergea los packs instalados en
///      Translations y registra sus códigos en I18n (selector y banderas).
///   2. El catálogo (languages.json del repo, cacheado local) dice qué idiomas hay,
///      su versión, peso y SHA-256.
///   3. <see cref="DownloadAsync"/> baja el pack, lo verifica y lo activa.
///   4. Los packs no se actualizan a mano: si cambian los textos fuente, el pack queda
///      viejo y se refresca solo. Al usuario no se le pide nada por idiomas, a propósito.
/// </summary>
public static class LanguagePacks
{
    private static readonly object Sync = new();
    private static readonly List<InstalledLanguageRecord> Installed = new();
    private static LanguagePackService? _service;
    private static LanguageCatalog? _catalog;

    /// <summary>
    /// Idiomas que la app conoce, ya definidos acá: la lista del selector (navbar y
    /// onboarding) sale de esta tabla y se muestra al instante, sin pedir nada al repo.
    /// Son los mismos códigos y endónimos que publica languages.json; los datos del pack
    /// (versión, URL y SHA-256) se buscan en el catálogo recién al instalar.
    /// </summary>
    private static readonly LanguageCatalogEntry[] KnownLanguages =
    [
        new() { Code = "es-AR", Endonym = "Español (Argentina)", EnglishName = "Spanish (Argentina)", Builtin = true },
        new() { Code = "en-US", Endonym = "English (US)", EnglishName = "English (US)", Builtin = true },
        new() { Code = "pt-BR", Endonym = "Português (Brasil)", EnglishName = "Portuguese (Brazil)" },
        new() { Code = "de-DE", Endonym = "Deutsch", EnglishName = "German" },
        new() { Code = "fr-FR", Endonym = "Français", EnglishName = "French" },
        new() { Code = "zh-CN", Endonym = "简体中文", EnglishName = "Chinese (Simplified)" },
        new() { Code = "ru-RU", Endonym = "Русский", EnglishName = "Russian" },
        new() { Code = "pl-PL", Endonym = "Polski", EnglishName = "Polish" },
        new() { Code = "id-ID", Endonym = "Bahasa Indonesia", EnglishName = "Indonesian" },
        new() { Code = "tr-TR", Endonym = "Türkçe", EnglishName = "Turkish" },
        new() { Code = "vi-VN", Endonym = "Tiếng Việt", EnglishName = "Vietnamese" },
        new() { Code = "it-IT", Endonym = "Italiano", EnglishName = "Italian" },
        new() { Code = "ja-JP", Endonym = "日本語", EnglishName = "Japanese" },
        new() { Code = "ko-KR", Endonym = "한국어", EnglishName = "Korean" },
        new() { Code = "zh-TW", Endonym = "繁體中文", EnglishName = "Chinese (Traditional)" },
        new() { Code = "uk-UA", Endonym = "Українська", EnglishName = "Ukrainian" },
        new() { Code = "th-TH", Endonym = "ไทย", EnglishName = "Thai" },
        new() { Code = "cs-CZ", Endonym = "Čeština", EnglishName = "Czech" },
        new() { Code = "nl-NL", Endonym = "Nederlands", EnglishName = "Dutch" },
        new() { Code = "pt-PT", Endonym = "Português (Portugal)", EnglishName = "Portuguese (Portugal)" },
    ];

    private static LanguageCatalogEntry? FindKnown(string code)
        => KnownLanguages.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>True si el servicio ya está inicializado (los packs ya se mergearon).</summary>
    public static bool Initialized => _service != null;

    public static InstalledLanguageRecord? Record(string code)
        => Installed.FirstOrDefault(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));

    public static bool IsInstalled(string code) => Record(code) != null;

    /// <summary>
    /// Mergea los packs ya instalados en el motor de traducciones y los registra
    /// como idiomas disponibles. Se llama UNA vez al arrancar, antes de crear las
    /// ventanas (el idioma guardado tiene que poder resolverse ya).
    /// </summary>
    public static void Initialize(LanguagePackService service, ILoggingService logging)
    {
        _service = service;
        ApplyInstalled(logging);
    }

    private static void ApplyInstalled(ILoggingService? logging = null)
    {
        lock (Sync)
        {
            Installed.Clear();
            if (_service != null)
            {
                foreach (var (record, pack) in _service.LoadInstalledPacks())
                {
                    Translations.AddPack(record.Code, pack.Strings);
                    Installed.Add(record);
                }
                int count = Installed.Count;
                if (count > 0)
                    logging?.LogInfo($"Idiomas: {count} pack(s) instalado(s) cargado(s): {string.Join(", ", Installed.Select(r => $"{r.Code} v{r.Version}"))}.");
                // El hash de las claves de la app es contra lo que se compara el de cada
                // pack ("traducción desactualizada"): dejarlo en el log simplifica el
                // diagnóstico cuando un pack queda viejo.
                logging?.LogInfo($"Idiomas: {Translations.KeyCount} claves | sourceHash {Translations.SourceHash[..12]}…");
                foreach (var record in Installed)
                {
                    var state = LanguagePackService.IsOutdated(record.SourceHash, Translations.SourceHash)
                        ? "DESACTUALIZADO"
                        : "al día";
                    logging?.LogInfo($"Idiomas: pack {record.Code} v{record.Version}: {record.KeyCount} textos, {state}.");
                }
            }
            I18n.SetExtraLanguages(Installed.Select(r => r.Code));
        }
    }

    // =====================================================================
    // Catálogo
    // =====================================================================

    /// <summary>
    /// Catálogo publicado de packs de idioma: solo aporta los datos de cada pack
    /// (versión, URL, SHA-256) al instalar, al refrescar packs instalados y al recuperar
    /// el idioma guardado. La lista visible de idiomas NO sale de acá: ya está definida
    /// en <see cref="KnownLanguages"/> y se muestra sin consultar la red.
    ///
    /// La copia en memoria vence a los <see cref="CatalogTtl"/> para que un pack
    /// republicado se baje con sus datos vigentes sin reiniciar la app; el vencimiento es
    /// generoso para no pedir el catálogo en cada instalación.
    /// </summary>
    private static readonly TimeSpan CatalogTtl = TimeSpan.FromMinutes(15);
    private static DateTime _catalogFetchedAt = DateTime.MinValue;

    /// <summary>Pedido de catálogo en curso, compartido por todos los que lo esperan.</summary>
    private static Task<LanguageCatalog?>? _catalogFetch;

    public static async Task<LanguageCatalog?> GetCatalogAsync(ILoggingService? logging = null, bool force = false, CancellationToken ct = default)
    {
        Task<LanguageCatalog?> fetch;
        lock (Sync)
        {
            // Con la copia vencida hay que volver a pedirla (force no hace falta: el
            // vencimiento ya dispara el refetch).
            if (_catalog != null && !force && DateTime.UtcNow - _catalogFetchedAt < CatalogTtl) return _catalog;
            if (_service == null) return null;
            // Un solo pedido a la vez: una descarga del menú o del onboarding, el refresco
            // del arranque y la recuperación del idioma guardado pueden pedir el catálogo
            // al mismo tiempo; todos esperan el mismo viaje en vez de disparar una
            // descarga por cada uno.
            if (_catalogFetch == null || _catalogFetch.IsCompleted)
                _catalogFetch = FetchCatalogCoreAsync(_service, logging);
            fetch = _catalogFetch;
        }
        try
        {
            // La cancelación del que espera no cancela el viaje compartido: si otro lo
            // estaba esperando, igual recibe el catálogo cuando llegue.
            return await fetch.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return _catalog;
        }
    }

    private static async Task<LanguageCatalog?> FetchCatalogCoreAsync(LanguagePackService service, ILoggingService? logging)
    {
        try
        {
            var result = await service.FetchCatalogAsync();
            if (result.Catalog != null)
            {
                lock (Sync)
                {
                    _catalog = result.Catalog;
                    // Se marca también cuando vino de la copia local: si no, sin red
                    // se reintentaría en cada apertura del menú.
                    _catalogFetchedAt = DateTime.UtcNow;
                }
                if (result.FromCache)
                    logging?.LogInfo($"Idiomas: catálogo desde la copia local ({result.CachedAt:g}).");
            }
        }
        catch (Exception ex)
        {
            logging?.LogWarning($"Idiomas: no se pudo traer el catálogo: {ex.Message}");
        }
        return _catalog;
    }

    /// <summary>
    /// Nombre para mostrar de un idioma: el endónimo de la tabla local (Deutsch,
    /// Português (Brasil)…), si el código no está en ella el del catálogo, si no el que
    /// se guardó al instalar el pack, y por último el código.
    /// </summary>
    public static string DisplayName(string code)
    {
        var known = FindKnown(code);
        if (known != null && !string.IsNullOrWhiteSpace(known.DisplayName)) return known.DisplayName;
        var entry = _catalog?.Languages
            .FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase));
        if (entry != null && !string.IsNullOrWhiteSpace(entry.DisplayName)) return entry.DisplayName;
        var record = Record(code);
        if (record != null && !string.IsNullOrWhiteSpace(record.Endonym)) return record.Endonym;
        return code;
    }

    /// <summary>
    /// Idiomas que la app NO trae y que todavía no están instalados (los que se ofrecen
    /// para descargar, atenuados en el selector).
    ///
    /// Salen de la tabla local <see cref="KnownLanguages"/>, no del catálogo remoto: la
    /// lista está completa desde el arranque y se muestra sin hacer ninguna solicitud. La
    /// app solo trae es-AR (fuente) y en-US, así que acá cae todo el resto. Es un solo
    /// idioma por fila: apenas se descarga, IsSupported pasa a true, el ítem sale de esta
    /// lista y se suma a los disponibles (cambia de estancia).
    /// </summary>
    public static List<LanguageCatalogEntry> Downloadable()
        => KnownLanguages
            .Where(l => !l.Builtin && !I18n.IsSupported(l.Code))
            .Select(l => new LanguageCatalogEntry
            {
                Code = l.Code,
                Endonym = l.Endonym,
                EnglishName = l.EnglishName,
                Builtin = false
            })
            .ToList();

    // =====================================================================
    // Descarga / activación / desinstalación
    // =====================================================================

    /// <summary>
    /// Descarga e instala el pack de un idioma, y lo deja listo para activar
    /// (queda registrado en I18n.Languages, así que el selector ya lo muestra).
    /// </summary>
    public static async Task<LanguagePackOutcome> DownloadAsync(LanguageCatalogEntry entry, IProgress<LanguageProgress>? progress = null, CancellationToken ct = default)
    {
        if (_service == null)
            return new LanguagePackOutcome { Success = false, Error = "El servicio de idiomas no está inicializado." };

        // La entrada del selector sale de la tabla local (código y endónimo, sin versión ni
        // URL): los datos del pack publicado se buscan en el catálogo recién acá, al
        // instalar. Así la lista no depende de la red y un pack republicado se baja con su
        // versión y hash vigentes. Las llamadas internas (refresco del arranque, idioma
        // guardado) ya traen la entrada completa del catálogo y no piden nada.
        var fullEntry = entry;
        if (string.IsNullOrWhiteSpace(entry.Version) || string.IsNullOrWhiteSpace(entry.Url))
        {
            var catalog = await GetCatalogAsync(ct: ct);
            var published = catalog?.Languages.FirstOrDefault(l => !l.Builtin
                && string.Equals(l.Code, entry.Code, StringComparison.OrdinalIgnoreCase));
            if (published == null)
                return new LanguagePackOutcome { Success = false, Error = NetworkError.ConnectionHint };
            fullEntry = published;
        }

        var outcome = await _service.InstallAsync(fullEntry, progress, ct);
        if (outcome.Success && outcome.Record != null)
        {
            var pack = _service.ReadPack(outcome.Record.Path);
            if (pack != null) Translations.AddPack(outcome.Record.Code, pack.Strings);
            lock (Sync)
            {
                Installed.RemoveAll(r => string.Equals(r.Code, entry.Code, StringComparison.OrdinalIgnoreCase));
                Installed.Add(outcome.Record);
                I18n.SetExtraLanguages(Installed.Select(r => r.Code));
            }
        }
        return outcome;
    }

    /// <summary>
    /// Re-descarga los packs instalados que están atrás de lo publicado en el
    /// catálogo. Es el cierre del circuito que el arranque siempre prometió ("los
    /// packs se refrescan solos"): con una app nueva, el pack viejo degradaba a la
    /// tabla embebida para siempre porque el chequeo de desactualización solo
    /// escribía en el log. La autoridad es la VERSIÓN del catálogo: se re-baja si el
    /// catálogo publica una versión más nueva que la instalada, sin importar el
    /// sourceHash. El hash sólo detecta que cambiaron los textos en español, y un
    /// pack se puede republicar sin que eso pase —por ejemplo cuando se completan
    /// traducciones que faltaban—: atarse al hash dejaba a esos usuarios con el pack
    /// incompleto para siempre. Si la versión instalada ya es la publicada no se
    /// baja nada, así que el arranque no repite la descarga. Se corre junto al
    /// chequeo de actualizaciones de la app: un solo flujo de actualización al abrir,
    /// todo silencioso. Si no hay red, no hace nada y queda para el próximo arranque.
    ///
    /// No se pisa con la recuperación del idioma guardado: esa cubre idiomas SIN
    /// pack instalado; acá solo se miran packs ya instalados (conjuntos disjuntos).
    /// </summary>
    public static async Task RefreshOutdatedAsync(ILoggingService? logging = null, CancellationToken ct = default)
    {
        if (_service == null) return;

        var catalog = await GetCatalogAsync(logging, force: false, ct);
        if (catalog == null)
        {
            logging?.LogInfo("Idiomas: refresco de packs omitido (sin catálogo; se reintenta en el próximo arranque).");
            return;
        }

        List<(InstalledLanguageRecord Record, LanguageCatalogEntry Entry)> stale = new();
        lock (Sync)
        {
            foreach (var record in Installed)
            {
                var entry = catalog.Languages.FirstOrDefault(l => !l.Builtin
                    && string.Equals(l.Code, record.Code, StringComparison.OrdinalIgnoreCase));
                if (entry == null) continue;
                // Solo si hay una versión más nueva publicada que la instalada.
                if (ComponentCatalogService.CompareVersions(entry.Version, record.Version) <= 0) continue;
                stale.Add((record, entry));
            }
        }

        foreach (var (record, entry) in stale)
        {
            try
            {
                var outcome = await DownloadAsync(entry, null, ct);
                if (outcome.Success)
                    logging?.LogInfo($"Idiomas: pack {record.Code} refrescado a v{entry.Version} (sourceHash {Translations.SourceHash[..12]}…).");
                else
                    logging?.LogWarning($"Idiomas: refresco de {record.Code} falló: {outcome.Error}");
            }
            catch (Exception ex)
            {
                logging?.LogWarning($"Idiomas: refresco de {record.Code}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Recupera el idioma guardado cuando su pack no está instalado (por ejemplo
    /// pt-BR/de-DE/fr-FR elegidos en una versión anterior, cuando esos idiomas venían
    /// embebidos en la app y ahora son descargables).
    ///
    /// Se llama UNA vez al arrancar, en segundo plano y sin bloquear: si hay catálogo
    /// y red, baja el pack del idioma que el usuario ya tenía elegido y lo activa (la
    /// UI se re-traduce sola al dispararse LanguageChanged). Si no hay red, no hace
    /// nada: el menú de idioma muestra la descarga atenuada y el usuario decide.
    /// </summary>
    /// <returns>True si descargó y activó el idioma guardado.</returns>
    public static async Task<bool> RestoreSavedLanguageAsync(
        ISettingsService settings, ILoggingService? logging = null, CancellationToken ct = default)
    {
        if (_service == null) return false;

        var saved = settings.Get("app.language", "");
        if (string.IsNullOrWhiteSpace(saved)) return false;
        // Ya está cubierto: embebido, o con un pack instalado (ResolveSupported también
        // matchea por idioma base, así que pt-PT/de-AT/fr-CA no disparan nada).
        if (I18n.ResolveSupported(saved) != null) return false;

        var catalog = await GetCatalogAsync(logging, force: false, ct);
        if (catalog == null) return false;

        var baseLang = saved.Split('-')[0];
        var entry = catalog.Languages.FirstOrDefault(l => !l.Builtin
            && (string.Equals(l.Code, saved, StringComparison.OrdinalIgnoreCase)
                || string.Equals(l.Code.Split('-')[0], baseLang, StringComparison.OrdinalIgnoreCase)));
        if (entry == null) return false;

        logging?.LogInfo($"Idiomas: el idioma guardado ({saved}) no está instalado: se descarga {entry.Code} en segundo plano.");
        var outcome = await DownloadAsync(entry, null, ct);
        if (!outcome.Success)
        {
            logging?.LogWarning($"Idiomas: no se pudo recuperar el idioma guardado ({entry.Code}): {outcome.Error}");
            return false;
        }

        I18n.SetLanguage(entry.Code, settings);
        logging?.LogInfo($"Idiomas: {entry.Code} descargado y activado (idioma guardado recuperado).");
        return true;
    }

    /// <summary>
    /// Quita un pack descargado. Si era el idioma activo, vuelve al predeterminado
    /// ANTES de desinstalarlo (si no, la UI quedaría en un idioma sin traducciones).
    /// </summary>
    public static bool Remove(string code, ISettingsService settings)
    {
        if (_service == null) return false;
        if (string.Equals(I18n.Current, code, StringComparison.OrdinalIgnoreCase))
            I18n.SetLanguage(I18n.DefaultLanguage, settings);
        if (!_service.Uninstall(code)) return false;
        Translations.RemovePack(code);
        lock (Sync)
        {
            Installed.RemoveAll(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));
            I18n.SetExtraLanguages(Installed.Select(r => r.Code));
        }
        // Re-pasada inmediata de la UI: el mapa inverso acaba de perder las
        // traducciones del pack y los textos que lo mostraban en la página en pantalla
        // quedarían huérfanos hasta la próxima navegación. Las páginas cacheadas se
        // recuperan solas al visitarlas de nuevo (el motor recuerda lo último que
        // aplicó a cada nodo); la actual necesita este empujón.
        I18n.Reapply();
        return true;
    }
}
