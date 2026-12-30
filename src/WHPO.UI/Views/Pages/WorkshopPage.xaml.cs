using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WHPO.Core.Components;
using WHPO.Core.Services;
using WHPO_UI.Components;
using WHPO_UI.Controls;

namespace WHPO_UI.Views.Pages;

/// <summary>
/// Workshop: catálogo de componentes de WinForge en grilla de cards. Cada card:
/// ícono + badge de categoría, título, descripción, y footer con estado y acción
/// (core fijo / integrado con switch / instalado con desinstalar (los componentes viajan con la app: sin canal propio) /
/// disponible con instalar). La descarga es real desde GitHub (SHA-256 + ALC).
/// </summary>
public sealed partial class WorkshopPage : Page
{
    private static readonly ComponentCategory[] CategoryOrder =
    {
        ComponentCategory.Juego, ComponentCategory.Rendimiento, ComponentCategory.Latencia, ComponentCategory.Monitoreo, ComponentCategory.Sistema
    };

    // Ancho de cada card: calculado en UpdateCardWidth() para que la grilla muestre
    // SIEMPRE 3 columnas con el mismo ancho horizontal que las cards de la
    // Biblioteca de juegos (misma fórmula: Max(230, (w - 48 - 14) / 3), donde w es
    // el ancho equivalente del scroll — la Biblioteca resta 48 de su margin, que
    // en el Workshop lo aporta el margin del RootPanel).
    private double _cardWidth = 360;
    private const double ScrollBarReserve = 14;
    private const double GridColumns = 3;
    private const double CardSpacing = 12;

    // Raíces de las cards construidas: se re-medien en cada resize.
    private readonly List<Border> _cardRoots = new();

    private readonly ComponentRegistry _registry;
    private readonly ComponentCatalogService _catalogService;
    private readonly WHPO.Core.Services.Interfaces.ILoggingService _logging;
    private readonly WHPO.Core.Services.Interfaces.ISettingsService _settings;

    // Aviso de versiones estables: se muestra una vez por sesión y el cierre se recuerda.
    private const string StableNoticeDismissedKey = "workshop.stableNoticeDismissed";
    private bool _stableNoticeIntroPlayed;
    private Storyboard? _stableNoticeIntro;

    private ComponentCatalog? _catalog;
    private string? _catalogFingerprint;
    private bool _loaded;
    // El catálogo no se pudo traer por falta de internet: la página muestra el
    // placeholder de "sin conexión" en vez de las cards (ver BuildOfflinePlaceholder).
    private bool _offline;
    private bool _fetching;
    // Catálogo en camino: la página muestra el esqueleto de carga en vez de la grilla.
    private bool _loading;
    // Revalidación en segundo plano con la copia local ya visible: la cabecera muestra
    // "Comprobando actualizaciones..." hasta que llega el resultado, para que la ausencia
    // de "Actualizar" no se lea como un estado final mientras se consulta.
    private bool _checkingUpdates;
    // El esqueleto se queda un mínimo en pantalla solo cuando no hay copia local (primer
    // arranque o reintento sin conexión). Con caché no se muestra: las cards salen al
    // instante y el catálogo se refresca en segundo plano.
    private const int MinSkeletonVisibleMs = 450;
    private long _loadingShownAtMs;
    // Barrido de brillo del esqueleto (se detiene al reconstruir la página).
    private readonly List<WHPO_UI.Controls.SkeletonShimmer.Handle> _loadingShimmers = new();
    private CancellationTokenSource? _installCts;

    // Instalados actuales (id → record), refrescado en cada render.
    private Dictionary<string, InstalledComponentRecord> _installed = new(StringComparer.OrdinalIgnoreCase);

    // Filtro por categoría (badges clicables del FilterBar): conjunto vacío = Todos.
    // Se pueden activar varias categorías a la vez: se muestran las secciones de
    // todas las elegidas. Se combina con el texto del buscador (BuildCard filtra
    // por búsqueda y RebuildSections por categoría).
    private readonly HashSet<ComponentCategory> _categoryFilters = new();

    public WorkshopPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
        _registry = App.Services.GetRequiredService<ComponentRegistry>();
        _catalogService = App.Services.GetRequiredService<ComponentCatalogService>();
        _logging = App.Services.GetRequiredService<WHPO.Core.Services.Interfaces.ILoggingService>();
        _settings = App.Services.GetRequiredService<WHPO.Core.Services.Interfaces.ISettingsService>();

        UpdateStableNoticeText();
        StableNoticeClip.SizeChanged += (_, e) =>
            StableNoticeClip.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
            };
        WorkshopRoot.SizeChanged += (_, e) => UpdateStableNoticeWidth(e.NewSize.Width);

        // La banda de la cabecera (título + buscador + badges) se pinta a mano, IGUAL que el
        // navbar interno de Configuración (ver RepaintHeaderCard): WinUI cachea el
        // {ThemeResource} del Border y no lo vuelve a resolver cuando el ajuste REEMPLAZA la
        // instancia del diccionario, así que con el XAML solo la banda quedaba opaca y sin
        // seguir el vidrio/transparencia del tema. La página usa caché de navegación, así que
        // la suscripción y la baja se atan a Loaded/Unloaded para no dejar el handler colgado.
        Loaded += (_, _) =>
        {
            // Baja antes del alta: la página se carga más de una vez (caché de navegación)
            // y no puede quedar suscrita dos veces.
            WHPO_UI.PanelAppearance.Applied -= RepaintHeaderCard;
            WHPO_UI.PanelAppearance.Applied += RepaintHeaderCard;
            RepaintHeaderCard();
            ShowStableNotice();
        };
        Unloaded += (_, _) =>
        {
            WHPO_UI.PanelAppearance.Applied -= RepaintHeaderCard;
            StopStableNoticeAnimations();
        };
    }

    /// <summary>
    /// Relleno de la banda de cabecera, reusado entre pasadas: con el vidrio encendido es el
    /// ACRÍLICO de la plataforma (ver <see cref="WHPO_UI.PanelAppearance.SurfaceFill"/>) y con
    /// el desenfoque apagado el sólido de siempre.
    /// </summary>
    private Brush? _headerFill;

    /// <summary>
    /// Pinta la banda de cabecera (HeaderCard) con el relleno del panel del menú, ya con la
    /// transparencia vigente y el vidrio que esté en juego (ver
    /// <see cref="WHPO_UI.PanelAppearance.PaneBarFill"/>): la misma pieza que el navbar de la
    /// izquierda, así que la banda se lee como continuación del panel y no como un bloque
    /// aparte cortado sobre el fondo.
    /// </summary>
    private void RepaintHeaderCard()
    {
        try
        {
            _headerFill = WHPO_UI.PanelAppearance.PaneBarFill(_headerFill);
            HeaderCard.Background = _headerFill;
        }
        catch { /* arranque temprano */ }
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        I18n.LanguageChanged += OnLanguageChanged;
        // Instalar o desinstalar desde el navbar (menú ⋮) o desde otra pantalla cambia el
        // registro de componentes sin navegar: sin esta suscripción las cards quedaban
        // viejas hasta salir y volver a entrar al Workshop.
        _registry.Changed -= OnRegistryChanged;
        _registry.Changed += OnRegistryChanged;
        RefreshInstalledRecords();

        if (!_loaded)
        {
            _loaded = true;

            // Primero la copia local: si existe, las cards salen al instante y el catálogo
            // se refresca desde GitHub en segundo plano (sin esqueleto ni espera de red).
            var cached = _catalogService.ReadCachedCatalog();
            if (cached != null)
            {
                _catalog = cached;
                _catalogFingerprint = CatalogFingerprint(cached);
                _offline = false;
                _loading = false;
                _checkingUpdates = true;
                SetStatus(null, false);
                Translations.SetComponentStrings(cached.Components.SelectMany(c => c.Translations()));
                RebuildSections();
                _ = FetchCatalogAsync(background: true);
                return;
            }

            // Sin copia local (primer arranque): esqueleto mientras baja el catálogo.
            _checkingUpdates = false;
            _loading = true;
            _loadingShownAtMs = Environment.TickCount64;
            RebuildSections();
            _ = FetchCatalogAsync();
            return;
        }

        // Se reintenta al volver a la página si la última carga quedó sin conexión.
        if (_offline)
        {
            _checkingUpdates = false;
            _loading = true;
            _loadingShownAtMs = Environment.TickCount64;
            RebuildSections();
            _ = FetchCatalogAsync();
            return;
        }

        RebuildSections();
    }

    /// <summary>Huella estable del catálogo para evitar reconstruir las cards si no cambió.</summary>
    private static string CatalogFingerprint(ComponentCatalog catalog)
        => System.Text.Json.JsonSerializer.Serialize(catalog);

    protected override void OnNavigatedFrom(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        I18n.LanguageChanged -= OnLanguageChanged;
        _registry.Changed -= OnRegistryChanged;
    }

    private void OnLanguageChanged()
    {
        UpdateStableNoticeText();
        RebuildSections();
    }

    /// <summary>
    /// El registro de componentes cambió (instalación o desinstalación desde el navbar o desde
    /// otra pantalla): se releen los instalados y se rehacen las cards sin salir de la página.
    /// Se despacha al hilo de UI porque el evento puede llegar desde otro hilo.
    /// </summary>
    private void OnRegistryChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
            RefreshFromRegistry();
        else
            DispatcherQueue.TryEnqueue(RefreshFromRegistry);
    }

    private void RefreshFromRegistry()
    {
        if (!IsLoaded) return;
        RefreshInstalledRecords();
        RebuildSections();
    }

    private void RefreshInstalledRecords()
    {
        _installed = new Dictionary<string, InstalledComponentRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in _catalogService.GetInstalled())
            _installed[record.Id] = record;
    }

    // =====================================================================
    // Catálogo
    // =====================================================================

    /// <param name="background">
    /// True cuando ya se muestran las cards de la copia local: no se activa el esqueleto y,
    /// si el catálogo remoto es igual, no se re-traduce la UI; la grilla se reconstruye una
    /// vez para quitar el estado "Comprobando..." de las cards.
    /// </param>
    private async Task FetchCatalogAsync(bool background = false)
    {
        if (_fetching) return;
        _fetching = true;
        if (background && _catalog != null)
        {
            _checkingUpdates = true;
            UpdateCheckingIndicator();
        }
        else if (!background)
        {
            _checkingUpdates = false;
            UpdateCheckingIndicator();
        }
        if (!background && !_loading)
        {
            _loading = true;
            _loadingShownAtMs = Environment.TickCount64;
            RebuildSections();
        }
        try
        {
            var result = await _catalogService.FetchCatalogAsync();
            bool catalogChanged = false;

            if (result.Catalog != null && !result.FromCache)
            {
                string fingerprint = CatalogFingerprint(result.Catalog);
                catalogChanged = _catalog == null
                    || !string.Equals(fingerprint, _catalogFingerprint, StringComparison.Ordinal);
                _catalog = result.Catalog;
                _catalogFingerprint = fingerprint;
                _offline = false;
                SetStatus(null, false);
                if (catalogChanged)
                {
                    // Los textos que trae el propio catálogo (bloque "i18n" de cada componente) se
                    // registran ANTES de armar las cards: así el nombre y la descripción salen en el
                    // idioma activo sin que el componente tenga que ser una clave de la tabla de la
                    // app. Ver reglas_de_desarollo_.
                    Translations.SetComponentStrings(result.Catalog.Components.SelectMany(c => c.Translations()));
                }
            }
            else if (result.Catalog != null)
            {
                // Sin red, pero hay copia guardada: se muestran (o se mantienen) sus cards y
                // se avisa en la cabecera que no se pudo actualizar. Antes se tapaba todo con
                // el placeholder de "sin conexión" aunque hubiera datos locales.
                bool hadCatalog = _catalog != null;
                _offline = false;
                if (!hadCatalog)
                {
                    _catalog = result.Catalog;
                    _catalogFingerprint = CatalogFingerprint(result.Catalog);
                    Translations.SetComponentStrings(result.Catalog.Components.SelectMany(c => c.Translations()));
                    catalogChanged = true;
                }
                SetStatus(I18n.T("No se pudo actualizar el catálogo: se muestra la copia guardada."), true);
            }
            else if (_catalog != null)
            {
                // Ya hay cards visibles: un fallo del refresco no las tapa.
                _offline = false;
                SetStatus(I18n.T("No se pudo actualizar el catálogo: se muestra la copia guardada."), true);
            }
            else
            {
                // Sin catálogo ni copia local (primer arranque): placeholder de sin conexión
                // o aviso de error, según el motivo.
                _offline = result.NoConnection;
                if (_offline)
                {
                    // El placeholder ya explica el motivo; el aviso de la cabecera sobra.
                    SetStatus(null, false);
                }
                else if (result.Error?.Contains("404") == true)
                {
                    SetStatus(I18n.T("El catálogo de componentes todavía no fue publicado en el repo. Se muestran los componentes instalados."), true);
                }
                else
                {
                    SetStatus(I18n.T("No se pudo cargar el catálogo de componentes. Se muestran los componentes instalados."), true);
                }
            }

            // El esqueleto no se va antes de MinSkeletonVisibleMs: si no, con el catálogo en
            // caché desaparece en milisegundos y el barrido de luz no llegaría a verse.
            if (!background && _loading)
            {
                long skeletonShownMs = Environment.TickCount64 - _loadingShownAtMs;
                if (skeletonShownMs < MinSkeletonVisibleMs)
                    await Task.Delay((int)(MinSkeletonVisibleMs - skeletonShownMs));
            }

            _loading = false;
            _checkingUpdates = false;

            if (catalogChanged)
            {
                // Reapply traduce el navbar y avisa a la página activa (OnLanguageChanged →
                // RebuildSections): las cards se arman una sola vez con el catálogo nuevo y
                // los textos ya registrados.
                I18n.Reapply();
            }
            else if (!background)
            {
                // Primer arranque sin catálogo o reintento: hay que salir del esqueleto y
                // mostrar el placeholder o el aviso de error.
                RebuildSections();
            }
            else
            {
                // El catálogo remoto es igual al de la copia local: hay que reconstruir la
                // grilla para cambiar "Comprobando..." por las acciones finales de cada card.
                RebuildSections();
            }
        }
        finally
        {
            // Si algo falló antes del Rebuild normal, el esqueleto no puede quedar pegado.
            bool stuckLoading = _loading;
            _loading = false;
            _checkingUpdates = false;
            _fetching = false;
            UpdateCheckingIndicator();
            if (stuckLoading) RebuildSections();
        }
    }

    /// <summary>
    /// Muestra u oculta el aviso "Comprobando actualizaciones..." de la cabecera mientras
    /// se revalida el catálogo en segundo plano.
    /// </summary>
    private void UpdateCheckingIndicator()
    {
        CheckingUpdatesPanel.Visibility = _checkingUpdates ? Visibility.Visible : Visibility.Collapsed;
        CheckingUpdatesRing.IsActive = _checkingUpdates;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RebuildSections();

    private void SetStatus(string? text, bool warning)
    {
        if (string.IsNullOrEmpty(text))
        {
            StatusText.Visibility = Visibility.Collapsed;
            return;
        }
        StatusText.Text = text;
        StatusText.Foreground = warning ? Feedback.WarningBrush : ThemeBrushes.Get("SecondaryTextBrush");
        StatusText.Visibility = Visibility.Visible;
    }

    // =====================================================================
    // Render de secciones (grilla de cards por categoría)
    // =====================================================================

    private void RebuildSections()
    {
        UpdateCheckingIndicator();
        DetachLoadingShimmers();
        SectionsHost.Children.Clear();
        _cardRoots.Clear();

        // Catálogo en camino: la cabecera queda con el buscador y chips fantasma, y el contenido
        // con el esqueleto de dos secciones (encabezado + tres cards cada una). No se arma nada
        // que después haya que tirar (ni cards reales, ni el aviso de búsqueda).
        if (_loading)
        {
            SearchHost.Visibility = Visibility.Visible;
            FilterBar.Visibility = Visibility.Visible;
            BuildSkeletonFilterChips();
            SetStatus(null, false);
            var placeholder = BuildLoadingPlaceholder();
            bool shimmerAttached = false;
            void AttachShimmers()
            {
                // Recién con el placeholder cargado en la ventana: antes de eso los
                // elementos no tienen Parent y el barrido no se puede enganchar.
                if (shimmerAttached || !_loading) return;
                shimmerAttached = true;
                _loadingShimmers.AddRange(WHPO_UI.Controls.SkeletonShimmer.AttachContent(placeholder));
            }
            placeholder.Loaded += (_, _) => AttachShimmers();
            SectionsHost.Children.Add(placeholder);
            if (placeholder.IsLoaded) AttachShimmers();
            return;
        }

        BuildFilterBadges();

        // Sin conexión no hay catálogo que buscar o filtrar: la cabecera queda solo con el
        // título y el contenido muestra el placeholder (ver BuildOfflinePlaceholder).
        var headerVisibility = _offline ? Visibility.Collapsed : Visibility.Visible;
        SearchHost.Visibility = headerVisibility;
        FilterBar.Visibility = headerVisibility;
        if (_offline)
        {
            SectionsHost.Children.Add(BuildOfflinePlaceholder());
            return;
        }

        var search = (SearchBox.Text ?? "").Trim();
        var cards = BuildCardModels();

        // Si hay filtros activos, solo se recorren esas categorías: las demás
        // secciones ni siquiera se crean (no esconder con Visibility: no existen).
        var order = _categoryFilters.Count == 0
            ? CategoryOrder
            : CategoryOrder.Where(_categoryFilters.Contains).ToArray();

        foreach (var category in order)
        {
            var inCategory = cards.Where(c => c.Category == category).ToList();
            if (inCategory.Count == 0) continue;

            var visible = new List<UIElement>();
            foreach (var card in inCategory)
            {
                var element = BuildCard(card, search);
                if (element != null) visible.Add(element);
            }
            if (visible.Count == 0) continue;

            var section = new StackPanel { Spacing = 12 };

            // Encabezado de sección: punto del color de la categoría + nombre + cantidad.
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            header.Children.Add(new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(5),
                Background = CategoryColor(category),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0)
            });
            header.Children.Add(MakeSectionHeader(I18n.T(CategoryName(category))));
            header.Children.Add(new TextBlock
            {
                Text = I18n.T("{0} componentes", visible.Count),
                FontSize = 11,
                Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 3)
            });
            section.Children.Add(header);

            // Grilla de cards: el WrapPanel envuelve a la fila siguiente.
            var grid = new WrapPanel { Spacing = CardSpacing };
            foreach (var element in visible)
                grid.Children.Add(element);
            section.Children.Add(grid);

            SectionsHost.Children.Add(section);
        }

        if (SectionsHost.Children.Count == 0)
        {
            SectionsHost.Children.Add(new TextBlock
            {
                Text = I18n.T("No hay componentes que coincidan con la búsqueda."),
                FontSize = 12,
                Foreground = ThemeBrushes.Get("SecondaryTextBrush")
            });
        }

        // Ajusta el ancho de las cards al contenedor (3 columnas como la Biblioteca).
        UpdateCardWidth();
    }

    /// <summary>
    /// Estado de carga del catálogo (propuesta "esqueleto por secciones"): chips de filtro
    /// fantasma en la cabecera y, en el contenido, dos secciones con su encabezado (punto de
    /// categoría + título + contador) y tres cards fantasma cada una. Un único barrido de brillo
    /// recorre todo el esqueleto; los bloques usan los pinceles del tema.
    /// </summary>
    private FrameworkElement BuildLoadingPlaceholder()
    {
        var root = new Grid();

        var content = new StackPanel { Spacing = 18 };
        content.Children.Add(BuildSkeletonSection(ComponentCategory.Rendimiento));
        content.Children.Add(new Border { Height = 1, Background = ThemeBrushes.Get("CardBorderBrush"), Margin = new Thickness(0, 4, 0, 0) });
        content.Children.Add(BuildSkeletonSection(ComponentCategory.Juego));
        root.Children.Add(content);

        // El barrido se engancha cuando el placeholder carga en la ventana (ver RebuildSections):
        // antes de eso los elementos todavía no tienen Parent.

        // Mismo ajuste de ancho que las cards reales (y se re-mide en cada resize vía _cardRoots).
        UpdateCardWidth();
        return root;
    }

    private void DetachLoadingShimmers()
    {
        foreach (var handle in _loadingShimmers)
            WHPO_UI.Controls.SkeletonShimmer.Detach(handle);
        _loadingShimmers.Clear();
    }

    /// <summary>Chips de filtro fantasma de la cabecera mientras carga el catálogo.</summary>
    private void BuildSkeletonFilterChips()
    {
        FilterBar.Children.Clear();
        foreach (double width in new[] { 96d, 104d, 152d, 100d, 138d })
        {
            FilterBar.Children.Add(new Border
            {
                Width = width,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Background = ThemeBrushes.Get("ChipBackgroundBrush")
            });
        }
    }

    /// <summary>Una sección fantasma: encabezado con el color de su categoría + tres cards.</summary>
    private UIElement BuildSkeletonSection(ComponentCategory category)
    {
        var section = new StackPanel { Spacing = 12 };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(5),
            Background = CategoryColor(category),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0)
        });
        header.Children.Add(SkeletonBar(150, 17));
        header.Children.Add(SkeletonBar(82, 10));
        section.Children.Add(header);

        var grid = new WrapPanel { Spacing = CardSpacing };
        for (int i = 0; i < 3; i++) grid.Children.Add(BuildSkeletonCard());
        section.Children.Add(grid);

        return section;
    }

    /// <summary>Barra redondeada del esqueleto. Con doble.NaN se estira a lo ancho del contenedor.</summary>
    private static Border SkeletonBar(double width, double height) => new()
    {
        Width = width,
        Height = height,
        CornerRadius = new CornerRadius(height / 2),
        Background = ThemeBrushes.Get("CardBorderBrush"),
        HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left
    };

    /// <summary>Card fantasma del estado de carga: la silueta de una card real, sin contenido.</summary>
    private Border BuildSkeletonCard()
    {
        var titles = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(SkeletonBar(140, 13));
        titles.Children.Add(SkeletonBar(70, 9));

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 11 };
        header.Children.Add(new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(9),
            Background = ThemeBrushes.Get("CardBorderBrush")
        });
        header.Children.Add(titles);

        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(15, 15, 16, 14) };
        panel.Children.Add(header);
        panel.Children.Add(SkeletonBar(double.NaN, 10));
        panel.Children.Add(SkeletonBar(double.NaN, 10));
        panel.Children.Add(SkeletonBar(160, 10));
        panel.Children.Add(new Border { Height = 1, Background = ThemeBrushes.Get("CardBorderBrush"), Margin = new Thickness(0, 2, 0, 0) });
        panel.Children.Add(new Border
        {
            Width = 74,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Background = ThemeBrushes.Get("CardBorderBrush"),
            HorizontalAlignment = HorizontalAlignment.Right
        });

        var card = new Border
        {
            Width = _cardWidth,
            Background = ThemeBrushes.GetSurface("CardBackgroundBrush"),
            CornerRadius = new CornerRadius(12),
            Child = panel
        };
        _cardRoots.Add(card);
        return card;
    }

    /// <summary>
    /// Placeholder de la página cuando no hay conexión a internet: en vez de cards (que sin
    /// catálogo quedarían incompletas) se muestra un aviso centrado con el motivo y un botón
    /// para volver a intentar la descarga del catálogo.
    /// </summary>
    private UIElement BuildOfflinePlaceholder()
    {
        var accent = ThemeBrushes.Get("AccentBrush");
        var secondary = ThemeBrushes.Get("SecondaryTextBrush");

        var retryBtn = new Button
        {
            Content = I18n.T("Reintentar"),
            FontSize = ActionFontSize,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(16, 8, 16, 8),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        if (Application.Current.Resources["AccentButtonStyle"] is Style accentStyle)
            retryBtn.Style = accentStyle;
        retryBtn.Click += async (s, e) =>
        {
            retryBtn.IsEnabled = false;
            await FetchCatalogAsync();
            retryBtn.IsEnabled = true;
        };

        var title = new TextBlock
        {
            Text = I18n.T("Sin conexión a internet"),
            FontSize = 20,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var hint = new TextBlock
        {
            Text = I18n.T("El Workshop necesita conexión a internet para mostrar los componentes. Revisá tu conexión y volvé a intentar."),
            FontSize = 13.5,
            Foreground = secondary,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 400,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var content = new StackPanel
        {
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new Border
                {
                    Width = 64,
                    Height = 64,
                    CornerRadius = new CornerRadius(32),
                    Background = new SolidColorBrush(accent.Color) { Opacity = 0.12 },
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new FontIcon
                    {
                        Glyph = "\uE753", // nube
                        FontSize = 28,
                        Foreground = accent,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                },
                title,
                hint,
                retryBtn
            }
        };

        return new Border
        {
            Background = ThemeBrushes.GetSurface("CardBackgroundBrush"),
            BorderBrush = ThemeBrushes.Get("CardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(36, 32, 36, 34),
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 36, 0, 0),
            Child = content
        };
    }

    // =====================================================================
    // Filtro por categoría (badges clicables sobre el buscador)
    // =====================================================================

    /// <summary>
    /// Arma la fila de badges del filtro: "Todos" + una badge por categoría
    /// (Juego, Rendimiento, Latencia, Monitoreo). La badge activa va
    /// con fondo de acento y texto sobre acento; las inactivas con el estilo de
    /// badge de las cards (tinte tenue). Clic en una badge = filtrar solo esa
    /// sección; clic en la activa (o en "Todos") = volver a mostrar todo.
    /// Se reconstruye en cada RebuildSections para que los textos sigan a
    /// I18n.LanguageChanged igual que las cards (sin XAML estático que el
    /// recorrido tenga que recordar).
    /// </summary>
    private void BuildFilterBadges()
    {
        FilterBar.Children.Clear();

        BuildFilterBadges_Add(null, I18n.T("Todos"));
        // "Sistema" no tiene componentes publicados: un filtro sin resultados no se muestra.
        foreach (var category in CategoryOrder)
            if (category != ComponentCategory.Sistema)
                BuildFilterBadges_Add(category, I18n.T(CategoryName(category)));
    }

    private void BuildFilterBadges_Add(ComponentCategory? category, string label)
    {
        bool active = category == null ? _categoryFilters.Count == 0 : _categoryFilters.Contains(category.Value);
        // Cada filtro usa el color de su categoría; "Todos" usa el acento de la app.
        var color = category is ComponentCategory cat ? CategoryColor(cat) : ThemeBrushes.Get("AccentBrush");

        // La etiqueta es un CHIP de la app: el cuerpo es la superficie del tema —la misma clave
        // que los chips de Núcleos y Overclock USB— y el tinte del color va encima, en una capa
        // propia. Así el ajuste de apariencia la alcanza como a cualquier card (alfa del
        // deslizador de transparencia y vidrio del desenfoque: ver PanelAppearance.SurfaceKeys)
        // y el color de la categoría queda como detalle (0,14 normal / 0,28 hover; la activa,
        // sólida con el texto sobre el color).
        var tint = new Border
        {
            Background = new SolidColorBrush(color.Color) { Opacity = active ? 1.0 : 0.14 },
            CornerRadius = new CornerRadius(BadgeCornerRadius),
            Padding = new Thickness(BadgeHPadding + 2, BadgeVPadding + 2, BadgeHPadding + 2, BadgeVPadding + 3),
            Child = new TextBlock
            {
                Text = label.ToUpperInvariant(),
                FontSize = BadgeFontSize,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = active
                    ? ThemeBrushes.Get("AccentForegroundBrush")
                    : color
            }
        };

        var badge = new Border
        {
            Background = ThemeBrushes.GetSurface("ChipBackgroundBrush"),
            CornerRadius = new CornerRadius(BadgeCornerRadius),
            Child = tint
        };

        // Hacerla clicable: el Border no es botón, así que se le da feedback
        // de hover y el Tapped cambia el filtro. El cursor de mano no se toca:
        // WinUI no expone ProtectedCursor en Border sin hacks de interop.
        badge.PointerEntered += (s, e) =>
        {
            if (!active)
                tint.Background = new SolidColorBrush(color.Color) { Opacity = 0.28 };
        };
        badge.PointerExited += (s, e) =>
        {
            if (!active)
                tint.Background = new SolidColorBrush(color.Color) { Opacity = 0.14 };
        };
        badge.Tapped += (s, e) =>
        {
            // Selección múltiple: cada categoría se prende y apaga por separado.
            // "Todos" limpia la selección.
            if (category is ComponentCategory c)
            {
                if (!_categoryFilters.Add(c)) _categoryFilters.Remove(c);
            }
            else
            {
                _categoryFilters.Clear();
            }
            e.Handled = true;
            RebuildSections();
        };

        FilterBar.Children.Add(badge);
    }

    /// <summary>Color de la categoría (definido en los recursos de la página).</summary>
    private SolidColorBrush CategoryColor(ComponentCategory category) => (SolidColorBrush)Resources[category switch
    {
        ComponentCategory.Juego => "CategoryJuegoBrush",
        ComponentCategory.Rendimiento => "CategoryRendimientoBrush",
        ComponentCategory.Latencia => "CategoryLatenciaBrush",
        ComponentCategory.Monitoreo => "CategoryMonitoreoBrush",
        _ => "CategorySistemaBrush"
    }];

    /// <summary>Degradado del recuadro del ícono de la categoría.</summary>
    private Brush CategoryTileBrush(ComponentCategory category) => (Brush)Resources[category switch
    {
        ComponentCategory.Juego => "CategoryJuegoTileBrush",
        ComponentCategory.Rendimiento => "CategoryRendimientoTileBrush",
        ComponentCategory.Latencia => "CategoryLatenciaTileBrush",
        ComponentCategory.Monitoreo => "CategoryMonitoreoTileBrush",
        _ => "CategorySistemaTileBrush"
    }];

    /// <summary>
    /// Mismo cálculo que la Biblioteca de juegos: 3 columnas exactas y cada card
    /// con el ancho que sale de repartir el ancho disponible en 3. El WrapPanel
    /// envuelve a la 4ª card, así que la grilla queda fija en 3 columnas.
    /// </summary>
    private void UpdateCardWidth()
    {
        // Ancho usable real: el ScrollViewer ocupa toda la página; se restan los
        // 48 del margin del RootPanel (24 por lado) y la reserva de la canaleta
        // del scrollbar (14). Las cards + el espaciado llenan ESE ancho justo,
        // así que el hueco derecho queda igual al margen izquierdo (simétrico).
        double w = WorkshopScroll.ActualWidth - 48 - ScrollBarReserve;
        if (w <= 0) return;
        double cardWidth = Math.Max(230, (w - 2 * CardSpacing) / GridColumns);
        _cardWidth = cardWidth;
        foreach (var root in _cardRoots)
            root.Width = cardWidth;
    }

    private void WorkshopScroll_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateCardWidth();

    // =====================================================================
    // Helpers de estilo (compartidos por todas las cards)
    // =====================================================================

    private static TextBlock MakeSectionHeader(string text) => new()
    {
        Text = text,
        FontSize = 20,
        FontWeight = Microsoft.UI.Text.FontWeights.Bold
    };

    private const double SectionIconSize = 26;
    private const double CardIconSize = 34;   // tamaño del ícono de las cards del Workshop
    private const double CardTitleSize = 16;
    private const double CardDescSize = 13;
    private const double CardDescMinHeight = 54;
    private const double BadgeFontSize = 11.5;
    private const double BadgeHPadding = 13;
    private const double BadgeVPadding = 4;
    private const double BadgeCornerRadius = 12;
    private const double ActionFontSize = 13.5;
    private const double FooterFontSize = 12.5;
    // Alto único de todas las acciones del pie: un botón normal, los dos tramos del
    // split y el panel de progreso miden lo mismo. Así la card no cambia de alto al
    // empezar una descarga ni al pasar de "Disponible" a "Instalado".
    private const double ActionButtonHeight = 34;

    // Componentes marcados como "En desarrollo": la card muestra un badge amarillo
    // adicional junto al de categoría hasta que el componente salga de esa etapa.
    // TCP / Red avanzado salió de desarrollo: ya es instalable por todos en build
    // estable. Los componentes descargables no usan esta lista: se marcan con
    // "inDevelopment": true en components.json y los detecta IsInDevelopment vía card.Entry.
    //
    // «Overlay de métricas» está de vuelta en desarrollo: se marca con
    // "inDevelopment": true en components.json (badge "En desarrollo" y sin
    // instalar en build estable). Esta lista queda para futuros built-ins.
    private static readonly HashSet<string> InDevelopmentIds = new(StringComparer.OrdinalIgnoreCase);

    private static string CategoryName(ComponentCategory category) => category switch
    {
        ComponentCategory.Juego => "Juego",
        ComponentCategory.Rendimiento => "Rendimiento",
        ComponentCategory.Latencia => "Latencia",
        ComponentCategory.Monitoreo => "Monitoreo",
        _ => "Sistema"
    };

    private sealed class CardModel
    {
        public required string Id;
        public required string Name;
        public required string Description;
        public required string IconGlyph;
        public required ComponentCategory Category;
        public IWinForgeComponent? Instance;          // componente cargado (built-in o descargado)
        public ComponentCatalogEntry? Entry;          // entrada del catálogo (si existe)
        public InstalledComponentRecord? Installed;   // registro de instalación (descargados)
        public bool IsCore;
        public bool IsNew;
    }

    private List<CardModel> BuildCardModels()
    {
        var models = new Dictionary<string, CardModel>(StringComparer.OrdinalIgnoreCase);

        // 1) Componentes en el registro (integrados y descargados cargados). Los
        // core (Sistema, Red, Núcleos, Biblioteca, Workshop) NO se listan: son
        // parte de la app, no se pueden desinstalar ni ocultar. Tampoco se listan
        // los que se absorbieron en el hub de Optimizaciones (TCP, Debloat,
        // Reparación…): ahora son cards del hub, no componentes del Workshop.
        foreach (var comp in _registry.All)
        {
            if (comp.IsCore) continue;
            if (ComponentRegistry.HubIntegratedIds.Contains(comp.Id)) continue;
            models[comp.Id] = new CardModel
            {
                Id = comp.Id,
                Name = comp.Name,
                Description = comp.Description,
                IconGlyph = comp.IconGlyph,
                Category = comp.Category,
                Instance = comp,
                Entry = null,
                IsCore = comp.IsCore
            };
        }

        // 2) Entradas del catálogo que no están instaladas (descargables).
        if (_catalog != null)
        {
            foreach (var entry in _catalog.Components)
            {
                if (models.ContainsKey(entry.Id)) continue;
                if (ComponentRegistry.HubIntegratedIds.Contains(entry.Id)) continue;
                models[entry.Id] = new CardModel
                {
                    Id = entry.Id,
                    Name = entry.Name,
                    Description = entry.Description,
                    IconGlyph = Glyph(entry.Icon),
                    Category = ParseCategory(entry.Category),
                    Entry = entry
                };
            }
        }

        // 3) Registros de instalación para los descargados cargados y su entrada del
        // catálogo: sin la entrada la card instalada no sabe si hay una versión más nueva
        // (botón Actualizar).
        foreach (var model in models.Values)
        {
            if (!_installed.TryGetValue(model.Id, out var record)) continue;
            model.Installed = record;
            if (model.Entry == null && _catalog != null)
                model.Entry = _catalog.Components.FirstOrDefault(e =>
                    string.Equals(e.Id, model.Id, StringComparison.OrdinalIgnoreCase));
        }

        // 4) Componentes que el catálogo ofrece pero que NO cargaron (instalados
        // según modules.json): cards "Instalar" (dll roto/eliminado a mano).
        if (_catalog != null)
        {
            foreach (var entry in _catalog.Components)
            {
                if (models.ContainsKey(entry.Id)) continue;
                if (ComponentRegistry.HubIntegratedIds.Contains(entry.Id)) continue;
                if (!_installed.TryGetValue(entry.Id, out var rec)) continue;
                models[entry.Id] = new CardModel
                {
                    Id = entry.Id,
                    Name = entry.Name,
                    Description = entry.Description,
                    IconGlyph = Glyph(entry.Icon),
                    Category = ParseCategory(entry.Category),
                    Entry = entry,
                    Installed = rec
                };
            }

            // 5) Fallback de integrados: si un integrado de fábrica tiene versión
            // en el catálogo pero no cargó la copia descargada del repo (por ejemplo
            // arranque sin internet con la copia corrupta), la card del Workshop
            // permite volver a instalarla; la pestaña sigue funcionando con la
            // copia del exe (nunca se borra, solo hace de fallback).
            foreach (var entry in _catalog.Components)
            {
                if (models.ContainsKey(entry.Id)) continue;
                if (!_registry.IsBuiltin(entry.Id)) continue;
                models[entry.Id] = new CardModel
                { 
                    Id = entry.Id,
                    Name = entry.Name,
                    Description = entry.Description,
                    IconGlyph = Glyph(entry.Icon),
                    Category = ParseCategory(entry.Category),
                    Entry = entry
                }; 
            }

            // 6) Instalados según modules.json cuyo componente NO cargó ni es
            // integrado: card "Instalar" (dll roto o carpeta borrada a mano).
            foreach (var kv in _installed)
            {
                if (models.ContainsKey(kv.Key)) continue;
                var brokenEntry = _catalog.Components.FirstOrDefault(e => string.Equals(e.Id, kv.Key, StringComparison.OrdinalIgnoreCase));
                if (brokenEntry == null) continue; // sin entrada no hay nada que reinstalar
                models[kv.Key] = new CardModel
                {
                    Id = kv.Key,
                    Name = kv.Key,
                    Description = "El componente no se pudo cargar en esta sesión.",
                    IconGlyph = "\uE7BA",
                    Category = ComponentCategory.Sistema,
                    Entry = brokenEntry
                };
            }
        }

        // 7) Badge "Nuevo": lo marca la entrada del catálogo, también en la card ya instalada.
        if (_catalog != null)
            foreach (var model in models.Values)
                model.IsNew = _catalog.Components.Any(e =>
                    string.Equals(e.Id, model.Id, StringComparison.OrdinalIgnoreCase) && e.IsNew);

        // Orden estable por nombre visible: instalar, actualizar o desinstalar un
        // componente no cambia su posición en la grilla. Antes el orden dependía de
        // si la card venía del registro (instalada) o del catálogo (disponible), así
        // que al instalarla saltaba de lugar.
        return models.Values
            .OrderBy(m => I18n.T(m.Name), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Convierte el ícono del catálogo en un glifo real: components.json guarda el
    /// código como texto escapado ("\\uE9D9") y FontIcon necesita el carácter. También
    /// acepta "U+E9D9", "E9D9" o el carácter ya listo.
    /// </summary>
    private static string Glyph(string glyph)
    {
        if (string.IsNullOrWhiteSpace(glyph)) return "\uE7C3";
        var g = glyph.Trim();
        if (g.StartsWith("\\u", StringComparison.OrdinalIgnoreCase)) g = g.Substring(2);
        else if (g.StartsWith("U+", StringComparison.OrdinalIgnoreCase)) g = g.Substring(2);
        if (g.Length is >= 4 and <= 6
            && int.TryParse(g, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int code)
            && code >= 0xE000 && code <= 0xF8FF)
            return char.ConvertFromUtf32(code);
        return glyph;
    }

    private static ComponentCategory ParseCategory(string category) => category?.ToLowerInvariant() switch
    {
        "juego" => ComponentCategory.Juego,
        "rendimiento" => ComponentCategory.Rendimiento,
        "latencia" => ComponentCategory.Latencia,
        "monitoreo" => ComponentCategory.Monitoreo,
        _ => ComponentCategory.Sistema
    };

    // =====================================================================
    // Modo desarrollo (builds adelantadas a la release)
    // =====================================================================

    /// <summary>
    /// True si ESTA build de la app está por delante de la última release
    /// publicada en GitHub (AppUpdateStatus.DevelopmentBuild), o si el setting
    /// "workshop.devMode" lo fuerza (para probar sin depender del chequeo).
    /// Los componentes marcados "inDevelopment" solo se pueden instalar en este modo.
    /// </summary>
    private static bool IsDevBuild()
    {
        var settings = App.Services.GetRequiredService<WHPO.Core.Services.Interfaces.ISettingsService>();
        if (settings.Get("workshop.devMode", false)) return true;
        var update = App.MainWindowInstance?.LatestUpdate;
        return update?.Status == AppUpdateStatus.DevelopmentBuild;
    }

    /// <summary>
    /// El componente es "en desarrollo" si el id está en la lista interna (built-ins
    /// en progreso) o la entrada del catálogo lo marca ("inDevelopment": true).
    /// </summary>
    private static bool IsInDevelopment(CardModel card)
        => InDevelopmentIds.Contains(card.Id) || (card.Entry?.InDevelopment ?? false);

    /// <summary>
    /// La card representa un componente instalado: descargado con registro de
    /// instalación, o integrado no core sin desinstalar. Es el mismo criterio que
    /// pinta el estado "Instalado" en verde del pie de la card.
    /// </summary>
    private bool IsInstalledCard(CardModel card)
    {
        if (card.Instance != null && card.Installed != null) return true;
        if (card.Entry != null) return false; // descargable sin instalar
        if (card.Instance != null)
        {
            var settings = App.Services.GetRequiredService<WHPO.Core.Services.Interfaces.ISettingsService>();
            return !settings.Get("builtin.removed." + card.Id, _registry.RequiresInstall(card.Id));
        }
        return false;
    }

    // =====================================================================
    // Card (grilla)
    // =====================================================================

    private UIElement? BuildCard(CardModel card, string search)
    {
        if (search.Length > 0
            && !(card.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                 || card.Description.Contains(search, StringComparison.OrdinalIgnoreCase)
                 || card.Id.Contains(search, StringComparison.OrdinalIgnoreCase)))
            return null;

        var accent = ThemeBrushes.Get("AccentBrush");
        var transparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        var root = new Border
        {
            Width = _cardWidth,
            // Sin reborde en reposo (mismo estilo que la Biblioteca), pero con
            // BorderThickness 1 y pincel transparente para que al pasar el mouse
            // aparezca el borde de acento sin mover el layout. Lo instalado ya no
            // lleva reborde verde: el estado va en el pie de la card.
            Background = ThemeBrushes.GetSurface("CardBackgroundBrush"),
            BorderBrush = transparentBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(0)
        };
        _cardRoots.Add(root);

        // Hover: borde de acento en todas las cards, instaladas o no.
        root.PointerEntered += (s, e) => root.BorderBrush = accent;
        root.PointerExited += (s, e) => root.BorderBrush = transparentBrush;

        var catBrush = CategoryColor(card.Category);

        // Línea del color de la categoría a la izquierda de la card (3 px, con las
        // esquinas izquierdas redondeadas). Va en su propia columna para que el
        // relleno de la card siga siendo la superficie del tema.
        var edge = new Border
        {
            Width = 3,
            Background = catBrush,
            CornerRadius = new CornerRadius(11, 0, 0, 11)
        };

        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(15, 15, 16, 14) };

        // ===== Encabezado: ícono en tile del color de la categoría + nombre + categoría =====
        var header = new Grid { ColumnSpacing = 11 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var glyphBrush = (SolidColorBrush)Resources["CategoryGlyphBrush"];
        var tile = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(9),
            Background = CategoryTileBrush(card.Category),
            VerticalAlignment = VerticalAlignment.Top
        };
        // Recuadro con el degradado de la categoría y el glifo en blanco, como en
        // la vista previa. El PathIcon del ventilador necesita alineación explícita:
        // sin ella se estira y queda centrado fuera de lugar.
        if (string.Equals(card.Id, "ventiladores", StringComparison.OrdinalIgnoreCase))
        {
            var fanIcon = FanIcon.CreatePathIcon(20, glyphBrush);
            fanIcon.HorizontalAlignment = HorizontalAlignment.Center;
            fanIcon.VerticalAlignment = VerticalAlignment.Center;
            tile.Child = fanIcon;
        }
        else
        {
            tile.Child = new FontIcon
            {
                Glyph = card.IconGlyph,
                FontSize = 20,
                Foreground = glyphBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        header.Children.Add(tile);

        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock
        {
            Text = I18n.T(card.Name),
            FontSize = CardTitleSize,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var meta = I18n.T(CategoryName(card.Category)).ToUpperInvariant();
        if (IsInDevelopment(card)) meta += " · " + I18n.T("En desarrollo").ToUpperInvariant();
        var metaRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        metaRow.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 9.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            CharacterSpacing = 50,
            Foreground = catBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        // Badge "Nuevo": pastilla del color de acento al lado de la categoría, sin quitarle
        // lugar al título de la card.
        if (card.IsNew)
        {
            var badgeContent = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center
            };
            // Estrella de texto plano (U+2605): se dibuja con la fuente del sistema, sin
            // depender de Segoe Fluent Icons (el rayo E945 salía vacío en algunos equipos).
            badgeContent.Children.Add(new TextBlock
            {
                Text = "★",
                FontSize = 8,
                Foreground = ThemeBrushes.Get("AccentForegroundBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            badgeContent.Children.Add(new TextBlock
            {
                Text = I18n.T("Nuevo").ToUpperInvariant(),
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                CharacterSpacing = 60,
                Foreground = ThemeBrushes.Get("AccentForegroundBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            metaRow.Children.Add(new Border
            {
                Background = accent,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Child = badgeContent
            });
        }
        titles.Children.Add(metaRow);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);
        panel.Children.Add(header);

        // ===== Descripción (máximo 3 líneas, altura mínima uniforme) =====
        panel.Children.Add(new TextBlock
        {
            Text = I18n.T(card.Description),
            FontSize = CardDescSize,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 3,
            MinHeight = CardDescMinHeight
        });

        // ===== Pie: separación entre el texto y el pie de la card =====
        panel.Children.Add(new Border
        {
            Height = 1,
            Background = ThemeBrushes.Get("CardBorderBrush"),
            Margin = new Thickness(0, 2, 0, 0)
        });

        // ===== Footer: estado a la izquierda + peso y acción a la derecha =====
        var footer = BuildFooter(card);
        panel.Children.Add(footer);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(edge);
        Grid.SetColumn(panel, 1);
        body.Children.Add(panel);

        root.Child = body;
        return root;
    }

    private FrameworkElement BuildFooter(CardModel card)
    {
        var footer = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center, MinHeight = ActionButtonHeight };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        FrameworkElement left = new TextBlock
        {
            Text = "",
            FontSize = FooterFontSize,
            VerticalAlignment = VerticalAlignment.Center
        };

        // 1) Core: incluido siempre, sin acciones.
        if (card.IsCore)
        {
            left = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            ((StackPanel)left).Children.Add(new FontIcon
            {
                Glyph = "\uE73E", // CheckMark
                FontSize = 14,
                Foreground = Feedback.SuccessBrush
            });
            ((StackPanel)left).Children.Add(new TextBlock
            {
                Text = I18n.T("Incluido siempre"),
                FontSize = FooterFontSize,
                Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        // 2) Descargado e instalado: estado + desinstalar.
        else if (card.Instance != null && card.Installed != null)
        {
            // La versión instalada se ve siempre al lado de "Instalado", sin abrir nada.
            // La marca "Estable" va solo en la lista de versiones, no en este estado.
            left = new TextBlock
            {
                Text = I18n.T("Instalado · v{0}", card.Installed.Version),
                FontSize = FooterFontSize,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Feedback.SuccessBrush,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (_checkingUpdates)
            {
                // Mientras se consulta el catálogo, la card muestra la comprobación en el
                // lugar de las acciones: no parece "al día" sin haberlo confirmado.
                right.Children.Add(BuildCheckingAction());
            }
            else
            {
                // Si el catálogo publica una versión más nueva que la instalada, la acción
                // principal es "Actualizar": baja e instala la última. Desinstalar sigue al
                // lado. El desplegable de versiones es parte del botón Instalar (split), no un
                // botón suelto en las cards instaladas.
                if (HasUpdate(card) && card.Entry != null)
                {
                    var updateBtn = CreateActionButton(I18n.T("Actualizar"));
                    if (!ComponentCatalogService.IsVersionCompatible(card.Entry.MinAppVersion))
                    {
                        // La última publicada pide una app más nueva: se muestra igual, pero
                        // deshabilitada, para que el motivo no quede oculto.
                        updateBtn.IsEnabled = false;
                        ToolTipService.SetToolTip(updateBtn, I18n.T("Requiere WinForge {0} o superior", card.Entry.MinAppVersion));
                    }
                    else
                    {
                        ToolTipService.SetToolTip(updateBtn, I18n.T("Actualizar a {0}", $"v{card.Entry.Version}"));
                        updateBtn.Click += async (s, e) => await InstallAsync(card, updateBtn);
                    }
                    right.Children.Add(updateBtn);
                }
                var uninstallBtn = CreateActionButton(I18n.T("Desinstalar"));
                uninstallBtn.Foreground = Feedback.ErrorBrush; // acción destructiva: en rojo
                uninstallBtn.Click += async (s, e) => await UninstallAsync(card, uninstallBtn);
                right.Children.Add(uninstallBtn);
            }
        }
        // 3) Integrado (de fábrica, no core): desinstalable (la pestaña sale del
        // navbar hasta reinstalarlo desde acá) y, mientras está instalado, switch de
        // visibilidad en el navbar.
        else if (card.Instance != null)
        {
            var settings = App.Services.GetRequiredService<WHPO.Core.Services.Interfaces.ISettingsService>();
            // Integrado no core sin instalar: la card muestra "Disponible" +
            // "Instalar", igual que un descargable.
            bool removed = settings.Get("builtin.removed." + card.Id, _registry.RequiresInstall(card.Id));
            if (removed)
            {
                bool gated = InDevelopmentIds.Contains(card.Id) && !IsDevBuild();
                left = new TextBlock
                {
                    // Componente en desarrollo fuera de build dev: sin texto de
                    // estado, solo el botón deshabilitado (no se revela el motivo).
                    Text = gated ? "" : I18n.T("Disponible"),
                    FontSize = FooterFontSize,
                    Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                // El botón dice siempre "Instalar": el integrado está desinstalado,
                // así que instalarlo es lo que hay que hacer. "Reinstalar" sonaba a
                // que el componente estaba roto.
                var reinstallBtn = CreateActionButton(I18n.T("Instalar"));
                AddWeight(right, card);
                if (gated) reinstallBtn.IsEnabled = false;
                else reinstallBtn.Click += (s, e) => ReinstallBuiltin(card);
                right.Children.Add(reinstallBtn);
            }
            else
            {
                left = new TextBlock
                {
                    Text = I18n.T("Instalado"),
                    FontSize = FooterFontSize,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = Feedback.SuccessBrush, // estado OK: en verde
                    VerticalAlignment = VerticalAlignment.Center
                };
                // Una pestaña instalada siempre se ve: no hay forma de ocultarla, así
                // que en la card queda únicamente el botón Desinstalar.
                var uninstallBtn = CreateActionButton(I18n.T("Desinstalar"));
                uninstallBtn.Foreground = Feedback.ErrorBrush; // acción destructiva: en rojo
                uninstallBtn.Click += async (s, e) => await UninstallBuiltinAsync(card);
                right.Children.Add(uninstallBtn);

                // Sin canal de actualización individual: el integrado viaja con la app
                // y se actualiza cuando ella (la copia del exe es la fuente; el
                // catálogo remoto solo ofrece el componente a quien no lo tiene).
            }
        }
        // 4) Disponible para instalar (entrada del catálogo, no instalado).
        else if (card.Entry != null)
        {
            // Estaba instalado según modules.json pero no cargó (dll roto, carpeta
            // borrada a mano) o es un integrado cuya copia del repo no cargó en
            // este arranque: el botón dice "Instalar" igual (instalar de nuevo
            // repara el componente).
            bool dev = IsInDevelopment(card);
            left = new TextBlock
            {
                Text = dev ? I18n.T("En desarrollo") : I18n.T("Disponible"),
                FontSize = FooterFontSize,
                FontWeight = dev ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = dev ? Feedback.WarningBrush : ThemeBrushes.Get("SecondaryTextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };

            if (_checkingUpdates)
            {
                // La versión publicada todavía se está comprobando: no se ofrece instalar
                // una versión de la copia local hasta confirmar cuál es la última.
                right.Children.Add(BuildCheckingAction());
            }
            else
            {
                // El peso del paquete va al lado del botón Instalar.
                AddWeight(right, card);
                var installBtn = CreateActionButton(I18n.T("Instalar"));
                var installSlot = BuildInstallActionWithVersions(card, installBtn);
                if (!ComponentCatalogService.IsVersionCompatible(card.Entry.MinAppVersion))
                {
                    installBtn.IsEnabled = false;
                    right.Children.Add(new TextBlock
                    {
                        Text = I18n.T("Requiere WinForge {0} o superior", card.Entry.MinAppVersion),
                        FontSize = FooterFontSize,
                        Foreground = Feedback.WarningBrush,
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 170,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                // Componente "en desarrollo": solo instalable desde una build adelantada
                // a la release (modo desarrollo). En estable el botón queda deshabilitado,
                // sin texto explicativo.
                else if (IsInDevelopment(card) && !IsDevBuild())
                {
                    installBtn.IsEnabled = false;
                }
                else
                {
                    installBtn.Click += async (s, e) => await InstallAsync(card, installSlot);
                }
                right.Children.Add(installSlot);
            }
        }

        Grid.SetColumn(left, 0);
        footer.Children.Add(left);
        Grid.SetColumn(right, 1);
        footer.Children.Add(right);
        return footer;
    }

    /// <summary>
    /// Indicador de la card mientras se consulta el catálogo en segundo plano: spinner +
    /// "Comprobando..." en el lugar donde después van las acciones (Actualizar/Instalar).
    /// </summary>
    private static FrameworkElement BuildCheckingAction()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(new ProgressRing
        {
            Width = 14,
            Height = 14,
            IsActive = true,
            Foreground = ThemeBrushes.Get("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        panel.Children.Add(new TextBlock
        {
            Text = I18n.T("Comprobando..."),
            FontSize = FooterFontSize,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        ToolTipService.SetToolTip(panel, I18n.T("Comprobando actualizaciones..."));
        return panel;
    }

    /// <summary>
    /// Botón "Instalar" con el desplegable de versiones pegado (split button, opción 05): el
    /// tramo principal instala la última y el chevron abre la lista de versiones publicadas
    /// para instalar una anterior. Sin más de una versión, devuelve el botón solo.
    /// </summary>
    private FrameworkElement BuildInstallActionWithVersions(CardModel card, Button installBtn)
    {
        var versions = card.Entry?.AllVersions() ?? new List<ComponentVersion>();
        if (versions.Count <= 1) return installBtn;

        // Mismo alto en los dos tramos y sin borde derecho en "Instalar": el tramo del
        // chevron aporta la línea del medio, como en la vista previa 05.
        var split = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        installBtn.Height = ActionButtonHeight;
        installBtn.MinHeight = ActionButtonHeight;
        installBtn.Padding = new Thickness(12, 0, 12, 0);
        installBtn.VerticalContentAlignment = VerticalAlignment.Center;
        installBtn.CornerRadius = new CornerRadius(6, 0, 0, 6);
        installBtn.BorderThickness = new Thickness(1, 1, 0, 1);
        split.Children.Add(installBtn);
        var chevron = new Button
        {
            Content = new FontIcon { Glyph = "\uE70D", FontSize = 11 },
            Height = ActionButtonHeight,
            MinHeight = ActionButtonHeight,
            Padding = new Thickness(9, 0, 9, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Flyout = BuildVersionsFlyout(card, split)
        };
        ToolTipService.SetToolTip(chevron, I18n.T("Instalar versión"));
        if (IsInDevelopment(card) && !IsDevBuild()) chevron.IsEnabled = false;
        split.Children.Add(chevron);
        return split;
    }

    /// <summary>
    /// True si el catálogo publica una versión más nueva que la instalada de este componente.
    /// Solo aplica a componentes descargados: los integrados viajan con la app.
    /// </summary>
    private static bool HasUpdate(CardModel card)
    {
        if (card.Entry == null || card.Installed == null) return false;
        string latest = card.Entry.Version ?? "";
        string current = card.Installed.Version ?? "";
        if (string.IsNullOrWhiteSpace(latest) || string.IsNullOrWhiteSpace(current)) return false;
        return ComponentCatalogService.CompareVersions(latest, current) > 0;
    }

    /// <summary>
    /// Badge de "Estable" (opción 02): punto verde + texto, sin fondo. Confirma que esa
    /// versión fue probada y funciona, sin que parezca un botón.
    /// </summary>
    private static FrameworkElement BuildStableBadge()
    {
        var badge = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        badge.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = Feedback.SuccessBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        badge.Children.Add(new TextBlock
        {
            Text = I18n.T("Estable").ToUpperInvariant(),
            FontSize = 9.5,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            CharacterSpacing = 60,
            Foreground = Feedback.SuccessBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        return badge;
    }

    /// <summary>
    /// Desplegable de versiones con el estilo visual de la opción 05: panel oscuro de
    /// 232 px con título, versión a la izquierda y su peso a la derecha. La versión
    /// marcada como estable lleva la badge verde "Estable".
    /// </summary>
    private Flyout BuildVersionsFlyout(CardModel card, FrameworkElement anchor)
    {
        var secondary = ThemeBrushes.Get("SecondaryTextBrush");
        var primary = ThemeBrushes.Get("PrimaryTextBrush");

        var list = new StackPanel { Spacing = 0 };
        list.Children.Add(new TextBlock
        {
            Text = I18n.T("Instalar versión").ToUpperInvariant(),
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            CharacterSpacing = 50,
            Foreground = secondary,
            Margin = new Thickness(9, 6, 9, 4)
        });

        var flyout = new Flyout();
        var entry = card.Entry;
        if (entry != null)
        {
            foreach (var v in entry.AllVersions())
            {
                bool compatible = ComponentCatalogService.IsVersionCompatible(v.MinAppVersion);

                var left = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center
                };
                left.Children.Add(new TextBlock
                {
                    Text = $"v{v.Version}",
                    FontSize = 12.5,
                    Foreground = primary,
                    VerticalAlignment = VerticalAlignment.Center
                });
                if (v.Stable) left.Children.Add(BuildStableBadge());

                string metaText = v.SizeBytes > 0
                    ? I18n.T("{0} KB", Math.Max(1, (int)Math.Round(v.SizeBytes / 1024.0)))
                    : "";
                if (!compatible) metaText = I18n.T("Requiere WinForge {0} o superior", v.MinAppVersion);

                var right = new TextBlock
                {
                    Text = metaText,
                    FontSize = 10.5,
                    Foreground = secondary,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(12, 0, 0, 0),
                    MaxWidth = 120,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(left, 0);
                Grid.SetColumn(right, 1);
                grid.Children.Add(left);
                grid.Children.Add(right);

                var row = new Button
                {
                    Content = grid,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(9, 7, 9, 7),
                    CornerRadius = new CornerRadius(5),
                    IsEnabled = compatible
                };
                var chosen = v;
                row.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await InstallAsync(card, anchor, chosen);
                };
                list.Children.Add(row);
            }
        }

        var panel = new Border
        {
            Width = 232,
            Background = ThemeBrushes.Get("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = ThemeBrushes.Get("CardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(5),
            Child = list
        };

        // El Flyout por defecto trae su propio fondo/borde/padding: se anula para que
        // el panel de arriba sea el que se ve, igual que en la vista previa 05.
        var presenterStyle = new Style(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Microsoft.UI.Colors.Transparent)));
        presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        presenterStyle.Setters.Add(new Setter(Control.MinWidthProperty, 0d));
        presenterStyle.Setters.Add(new Setter(Control.MaxWidthProperty, double.PositiveInfinity));

        flyout.Content = panel;
        flyout.FlyoutPresenterStyle = presenterStyle;
        flyout.Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight;
        return flyout;
    }

    private static Button CreateActionButton(string text) => new()
    {
        Content = text,
        FontSize = ActionFontSize,
        Height = ActionButtonHeight,
        MinHeight = ActionButtonHeight,
        CornerRadius = new CornerRadius(6),
        // Sin padding vertical: el alto lo fija ActionButtonHeight y el texto se centra.
        Padding = new Thickness(16, 0, 16, 0),
        VerticalContentAlignment = VerticalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    /// <summary>
    /// Peso del paquete al lado del botón Instalar (solo los componentes que tienen
    /// tamaño de descarga en el catálogo; los integrados viven dentro de WinForge.exe
    /// y no tienen paquete propio).
    /// </summary>
    private static void AddWeight(Panel right, CardModel card)
    {
        // Peso real del paquete del catálogo. Los integrados viven dentro de
        // WinForge.exe y no tienen paquete propio: no muestran peso.
        if (card.Entry == null || card.Entry.SizeBytes <= 0) return;
        right.Children.Add(new TextBlock
        {
            Text = I18n.T("{0} KB", Math.Max(1, (int)Math.Round(card.Entry.SizeBytes / 1024.0))),
            FontSize = FooterFontSize - 1,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
    }

    // =====================================================================
    // Instalar / desinstalar
    // =====================================================================

    private async Task InstallAsync(CardModel card, FrameworkElement anchor, ComponentVersion? version = null)
    {
        var entry = card.Entry;
        if (entry == null)
        {
            if (card.Installed == null) return;
            // Actualizar sin entry (no debería pasar): nada que hacer.
            return;
        }

        // El Workshop NO instala drivers: cada componente explica su dependencia en su
        // propia puerta y el driver se administra (e instala) desde Configuración →
        // Drivers, que es el único lugar que puede reiniciar la app sin cortar nada.
        var owner = anchor.Parent as Panel;
        if (anchor is Control anchorControl) anchorControl.IsEnabled = false;

        // Estado de progreso dentro de la card: porcentaje de descarga + barra fina.
        var progressText = new TextBlock
        {
            Text = I18n.T("Descargando..."),
            FontSize = FooterFontSize - 1,
            MaxWidth = 150,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrushes.Get("SecondaryTextBrush")
        };
        var bar = new ProgressBar
        {
            Width = 56,
            Height = 4,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Foreground = ThemeBrushes.Get("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        // Mismo alto que el botón que reemplaza: si el pie se achica, el alto de la card
        // cambia y toda la grilla salta al empezar la descarga.
        double slotHeight = Math.Max(anchor.ActualHeight, ActionButtonHeight);
        var busy = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
            MinHeight = slotHeight
        };
        busy.Children.Add(progressText);
        busy.Children.Add(bar);

        int actionsIndex = owner == null ? -1 : owner.Children.IndexOf(anchor);
        if (owner != null && actionsIndex >= 0)
            owner.Children[actionsIndex] = busy;

        _installCts = new CancellationTokenSource();
        var progress = new Progress<ComponentProgress>(p =>
        {
            progressText.Text = p.Stage switch
            {
                ComponentStage.Downloading => I18n.T("Descargando... {0}%", p.Percent),
                ComponentStage.Verifying => I18n.T("Verificando integridad..."),
                ComponentStage.Extracting => I18n.T("Extrayendo..."),
                ComponentStage.Loading => I18n.T("Cargando componente..."),
                _ => I18n.T("Listo.")
            };
            if (p.Stage == ComponentStage.Downloading)
            {
                bar.Value = p.Percent;
                bar.Visibility = Visibility.Visible;
            }
            else
            {
                bar.Visibility = Visibility.Collapsed;
            }
        });

        var outcome = await _catalogService.InstallAsync(entry, progress, _installCts.Token, version);

        if (owner != null && actionsIndex >= 0)
            owner.Children[actionsIndex] = anchor;

        if (outcome.Success && outcome.Component != null)
        {
            _registry.Register(outcome.Component); // dispara Changed → el navbar se reconcilia
        }
        else
        {
            Feedback.Error(StatusText, I18n.T(outcome.Error ?? "No se pudo instalar el componente."));
        }

        if (anchor is Control anchorControl2) anchorControl2.IsEnabled = true;
        RebuildSections();
    }

    // =====================================================================
    // Desinstalar / reinstalar integrados (built-in no core)
    // =====================================================================

    /// <summary>
    /// Desinstala un componente integrado de fábrica: la pestaña sale del navbar
    /// ("builtin.removed.<id>" = true) y la card pasa a mostrar
    /// "Disponible" con el botón "Instalar". No borra nada del exe (los
    /// integrados viven dentro de WinForge.exe), solo lo quita de la UI.
    /// </summary>
    private async Task UninstallBuiltinAsync(CardModel card)
    {
        if (XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = I18n.T("Desinstalar componente"),
            Content = I18n.T("¿Desinstalar “{0}”? La pestaña desaparece del navbar. Podés volver a instalarla desde el Workshop cuando quieras.", I18n.T(card.Name)),
            PrimaryButtonText = I18n.T("Desinstalar"),
            CloseButtonText = I18n.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBuiltinRemoved(card.Id, removed: true);
        // Changed + Removed: MainWindow cierra la pestaña abierta (si era la de este
        // componente) y reconcilia el navbar. Sin esto, la vista seguía funcional
        // aunque la pestaña ya no exista.
        _registry.NotifyRemoved(card.Id);
        RebuildSections();
    }

    /// <summary>
    /// Vuelve a instalar un integrado: la pestaña reaparece en el navbar. No toca
    /// drivers: si el componente los necesita, su propia puerta lo explica al abrirlo.
    /// </summary>
    private void ReinstallBuiltin(CardModel card)
    {
        try
        {
            SetBuiltinRemoved(card.Id, removed: false);
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Workshop: no se pudo reinstalar {card.Id}: {ex.Message}");
        }
        RebuildSections();
    }

    private static void SetBuiltinRemoved(string id, bool removed)
    {
        var settings = App.Services.GetRequiredService<WHPO.Core.Services.Interfaces.ISettingsService>();
        // Única fuente de verdad de la pestaña: desinstalado = sin pestaña.
        settings.Set("builtin.removed." + id, removed);
        settings.Save();
        App.MainWindowInstance?.ApplyNavigationVisibility();
    }

    // =====================================================================
    // Aviso de versiones estables (card acoplada, abajo a la derecha)
    // =====================================================================

    /// <summary>Traduce y arma el texto del aviso, con «estables» resaltado en verde.</summary>
    private void UpdateStableNoticeText()
    {
        StableNoticeEyebrow.Text = I18n.T("Consejo").ToUpperInvariant();

        const string key = "Recomendamos instalar versiones {0} ya que fueron testeadas para el uso cotidiano.";
        string template = I18n.T(key);
        string highlight = I18n.T("«estables»");

        StableNoticeText.Inlines.Clear();
        int marker = template.IndexOf("{0}", StringComparison.Ordinal);
        if (marker >= 0)
        {
            StableNoticeText.Inlines.Add(new Run { Text = template.Substring(0, marker) });
            StableNoticeText.Inlines.Add(new Run
            {
                Text = highlight,
                Foreground = ThemeBrushes.Get("StableNoticeAccentTextBrush"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            StableNoticeText.Inlines.Add(new Run { Text = template.Substring(marker + 3) });
        }
        else
        {
            StableNoticeText.Inlines.Add(new Run { Text = template });
        }

        string closeLabel = I18n.T("Cerrar aviso");
        ToolTipService.SetToolTip(StableNoticeCloseButton, closeLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StableNoticeCloseButton, closeLabel);
    }

    /// <summary>
    /// El aviso mide 400 px como máximo y se angosta con la página: en ventanas angostas
    /// el texto baja de línea y el banner sigue entrando completo, pegado a la derecha.
    /// </summary>
    private void UpdateStableNoticeWidth(double availableWidth)
    {
        if (availableWidth <= 0) return;
        StableNotice.Width = Math.Min(400, availableWidth);
    }

    /// <summary>Muestra el aviso si el usuario no lo cerró; la animación corre una vez por sesión.</summary>
    private void ShowStableNotice()
    {
        if (_settings.Get(StableNoticeDismissedKey, false))
        {
            StopStableNoticeAnimations();
            StableNotice.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateStableNoticeWidth(WorkshopRoot.ActualWidth);
        StableNotice.Visibility = Visibility.Visible;
        if (_stableNoticeIntroPlayed)
        {
            StopStableNoticeAnimations();
            StableNotice.Opacity = 1;
            StableNoticeTransform.X = 0;
            StableNoticeSheenTransform.TranslateX = -260;
            return;
        }

        _stableNoticeIntroPlayed = true;
        PlayStableNoticeIntro();
    }

    /// <summary>
    /// Animación 06 del preview: el banner entra deslizándose desde la derecha con fundido
    /// (360 ms) y, a los 180 ms, un brillo verde lo cruza de izquierda a derecha (900 ms).
    /// </summary>
    private void PlayStableNoticeIntro()
    {
        StopStableNoticeAnimations();
        double slideFrom = StableNotice.Width > 0 ? StableNotice.Width * 0.85 : 340;
        StableNotice.Opacity = 0;
        StableNoticeTransform.X = slideFrom; // 85 % del ancho de la card
        StableNoticeSheenTransform.TranslateX = -260;

        var intro = new Storyboard();

        var slide = new DoubleAnimation
        {
            From = slideFrom,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(360),
            EasingFunction = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, StableNoticeTransform);
        Storyboard.SetTargetProperty(slide, nameof(TranslateTransform.X));
        intro.Children.Add(slide);

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(300),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, StableNotice);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
        intro.Children.Add(fade);

        var sheen = new DoubleAnimation
        {
            From = -260,
            To = 460,
            BeginTime = TimeSpan.FromMilliseconds(180),
            Duration = TimeSpan.FromMilliseconds(900),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(sheen, StableNoticeSheenTransform);
        Storyboard.SetTargetProperty(sheen, nameof(CompositeTransform.TranslateX));
        intro.Children.Add(sheen);

        _stableNoticeIntro = intro;
        try
        {
            intro.Begin();
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Workshop: animación del aviso de versiones estables: {ex.Message}");
            StableNotice.Opacity = 1;
            StableNoticeTransform.X = 0;
            StableNoticeSheenTransform.TranslateX = -260;
        }
    }

    private void StopStableNoticeAnimations()
    {
        try { _stableNoticeIntro?.Stop(); } catch { }
        _stableNoticeIntro = null;
    }

    private void StableNoticeClose_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _settings.Set(StableNoticeDismissedKey, true);
            _settings.Save();
        }
        catch (Exception ex)
        {
            _logging.LogWarning($"Workshop: no se pudo guardar el cierre del aviso: {ex.Message}");
        }
        StopStableNoticeAnimations();
        StableNotice.Visibility = Visibility.Collapsed;
    }

    private async Task UninstallAsync(CardModel card, Button button)
    {
        if (XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = I18n.T("Desinstalar componente"),
            Content = I18n.T("¿Desinstalar “{0}”? La pestaña desaparece del navbar y el componente se libera por completo al reiniciar la app. Podés reinstalarlo desde acá cuando quieras.", I18n.T(card.Name)),
            PrimaryButtonText = I18n.T("Desinstalar"),
            CloseButtonText = I18n.T("Cancelar"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        _catalogService.Uninstall(card.Id);
        _registry.Unregister(card.Id); // dispara Changed → el navbar se reconcilia
        RefreshInstalledRecords();
        RebuildSections();
    }
}
