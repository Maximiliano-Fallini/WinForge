using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using WinForge.Component.Benchmark.Assets;
using WinForge.Component.Benchmark.Graphics;
using WinForge.Component.Benchmark.Host;
using WinForge.Component.Benchmark.Metrics;
using WinForge.Component.Benchmark.Scenes;

namespace WinForge.Component.Benchmark;

/// <summary>
/// Página del componente: elegís API, escena, forma de presentación y duración, corrés la
/// escena (con las métricas en vivo) y quedás con un informe comparable.
///
/// Todo el texto sale de <see cref="AppBridge.T"/> y todos los pinceles de
/// <see cref="AppBridge.Brush"/>: la página se traduce y reacciona al tema como cualquier
/// otra pestaña de la app, aunque viva en un assembly cargado en caliente.
/// </summary>
public sealed class BenchmarkPage : Page
{
    // Presets de duración en SEGUNDOS (modelo 3DMark): la escena es un viaje y dos corridas de
    // la misma duración recorren exactamente el mismo camino, sin importar el FPS de la placa.
    private static readonly (string LabelKey, int Seconds)[] DurationPresets =
    {
        ("Muy corta (15 segundos)", 15),
        ("Corta (30 segundos)", 30),
        ("Media (45 segundos)", 45),
        ("Estándar (60 segundos)", 60),
        ("Larga (120 segundos)", 120)
    };

    // Los presets de calidad son GENERALES y viven en Graphics/SceneGraphicsPresets.cs: los comparte
    // cualquier escena y cualquier pantalla, y la página lo único que hace es aplicarlos sobre sus
    // combos. Antes vivían acá adentro, así que no se podían guardar ni comparar sin pasar por la UI.

    // Resolución de la VENTANA de la escena, escrita como la lista de resoluciones de cualquier juego:
    // las medidas en píxeles y, arriba, las dos que no son un número fijo. 0 = automática (la que entra
    // en el monitor); -1 = nativa (el área útil de la pantalla). Los números van pelados y no con el
    // apodo (720p, 1080p…): se elige la medida, y el apodo no cambia nada de lo que se corre.
    private static readonly (string LabelKey, int Width, int Height)[] ResolutionPresets =
    {
        ("Automática", 0, 0),
        ("Nativa", -1, -1),
        ("1280 × 720", 1280, 720),
        ("1600 × 900", 1600, 900),
        ("1920 × 1080", 1920, 1080),
        ("2560 × 1440", 2560, 1440),
        ("3840 × 2160", 3840, 2160)
    };

    // Forma de presentación. Por defecto la ventana sin bordes: se ve como pantalla completa sin
    // sacar el modo de video del monitor (el exclusivo queda para quien quiera medir sin el
    // compositor de Windows en el medio, y puede fallar si otra app lo tiene tomado).
    private static readonly (string LabelKey, PresentationMode Mode)[] PresentationPresets =
    {
        ("Ventana", PresentationMode.Windowed),
        ("Pantalla completa sin bordes", PresentationMode.BorderlessFullscreen),
        ("Pantalla completa exclusiva", PresentationMode.ExclusiveFullscreen)
    };

    private readonly DispatcherQueue _dispatcher;
    private readonly List<Action> _retranslate = new();
    private SceneDefinition _scene = SceneCatalog.Default;

    private readonly ComboBox _apiCombo = new() { MinWidth = 220 };
    private readonly ComboBox _sceneCombo = new() { MinWidth = 220 };
    private readonly ComboBox _adapterCombo = new() { MinWidth = 320 };
    private readonly ComboBox _presentationCombo = new() { MinWidth = 240 };
    private readonly ComboBox _durationCombo = new() { MinWidth = 240 };
    private readonly ComboBox _qualityCombo = new() { MinWidth = 300 };
    private readonly ComboBox _renderScaleCombo = new() { MinWidth = 240 };
    private readonly ComboBox _msaaCombo = new() { MinWidth = 240 };
    private readonly ComboBox _anisotropicCombo = new() { MinWidth = 240 };
    private readonly ComboBox _shadowFilterCombo = new() { MinWidth = 240 };
    private readonly ComboBox _textureQualityCombo = new() { MinWidth = 240 };
    private readonly ComboBox _shadowsCombo = new() { MinWidth = 240 };
    private readonly ComboBox _environmentCombo = new() { MinWidth = 240 };
    private readonly ComboBox _ambientOcclusionCombo = new() { MinWidth = 240 };
    private readonly ComboBox _resolutionCombo = new() { MinWidth = 240 };
    private readonly TextBlock _qualityText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _renderScaleText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _msaaText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _anisotropicText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _shadowFilterText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _textureQualityText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _shadowsText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _environmentText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _ambientOcclusionText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _resolutionText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    // ---- Diseño visual de la página (ver BenchmarkStyles.cs) ----
    private readonly BenchmarkUiStyle _style = BenchmarkUiStyles.Default;
    private readonly List<(StylePart Part, FrameworkElement Element)> _styled = new();
    private ScrollViewer? _scroll;
    private bool _loaded;
    private enum StylePart
    {
        PagePanel, HeaderIcon, Title, Subtitle, Card, SectionTitle, Row, RowLabel,
        RowLabelCell, RowControl, Indented, Hint, Button, Combo
    }
    private bool _applyingQuality;
    // True mientras se RESTAURA la configuración guardada: los combos cambian de valor
    // pero no es una decisión del usuario, así que no se marca "Personalizado" ni se guarda por esos
    // cambios (la restauración no toca lo guardado).
    private bool _restoringGraphics;
    private readonly Button _startButton = new() { MinWidth = 150 };
    private readonly Button _stopButton = new() { MinWidth = 150, IsEnabled = false };

    private readonly TextBlock _apiAvailabilityText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _statusText = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _reportPanel = new() { Spacing = 4 };
    private readonly StackPanel _warningsPanel = new() { Spacing = 4 };
    private readonly StackPanel _historyPanel = new() { Spacing = 6 };
    private readonly Button _copyButton = new() { IsEnabled = false };
    private readonly Button _openFolderButton = new();
    private readonly Button _deleteButton = new() { IsEnabled = false };
    private readonly Button _clearHistoryButton = new() { IsEnabled = false };
    private readonly StackPanel _comparePanel = new() { Spacing = 8 };
    private readonly TextBlock _compareStatus = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button _compareButton = new() { IsEnabled = false };
    private readonly Button _compareClearButton = new() { IsEnabled = false };
    private readonly HashSet<string> _compareSelection = new(StringComparer.OrdinalIgnoreCase);

    // Abre o cierra la card del resultado. La asigna BuildPestanas al armar la pestaña; la
    // página la usa para desplegar la card cuando un informe nuevo llega para verse (fin de
    // una corrida o "Ver" una guardada), sin tocar el estado del resto de las cards.
    private Action<bool>? _setReportCardExpanded;

    private BenchmarkReport? _lastReport;
    private CancellationTokenSource? _cancellation;
    private bool _running;
    private bool _startedMetrics;
    private Action? _unsubscribeUpdateState;

    public BenchmarkPage()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread() ?? throw new InvalidOperationException("La página necesita un DispatcherQueue.");
        RebuildLayout();

        _sceneCombo.SelectionChanged += (_, _) => SelectScene();

        Loaded += (_, _) =>
        {
            _loaded = true;
            _unsubscribeUpdateState ??= AppBridge.SubscribeToUpdateState(() =>
                _dispatcher.TryEnqueue(RefreshSceneAvailability));
            LoadApiOptions();
            LoadSceneOptions();
            LoadAdapterOptions();
            LoadPresentationOptions();
            LoadDurationOptions();
            LoadGraphicsOptions();
            ApplyStyle();
            RefreshHistory();
        };
        Unloaded += (_, _) =>
        {
            _unsubscribeUpdateState?.Invoke();
            _unsubscribeUpdateState = null;
        };

        AppBridge.OnLanguageChanged(() => _dispatcher.TryEnqueue(() =>
        {
            foreach (var action in _retranslate.ToArray()) action();
            if (_lastReport != null) BuildReport(_lastReport);
        }));

        _startButton.Click += async (_, _) => await StartRunAsync();
        _stopButton.Click += (_, _) => _cancellation?.Cancel();
        _copyButton.Click += (_, _) => CopyReport();
        _openFolderButton.Click += (_, _) => OpenReportsFolder();
        _deleteButton.Click += (_, _) => DeleteReport();
        _clearHistoryButton.Click += async (_, _) => await DeleteAllReportsAsync();
    }

    // =====================================================================
    // Armado de la interfaz
    // =====================================================================

    /// <summary>
    /// Arma la página (una vez): encabezado, pestañas de escena y el contenido debajo. Los
    /// controles son campos, así que se reutilizan sin perder lo elegido.
    /// </summary>
    private void RebuildLayout()
    {
        double offset = _scroll?.VerticalOffset ?? 0;
        if (_scroll?.Content is UIElement oldContent)
        {
            _scroll.Content = null;
            DetachTree(oldContent);
        }

        _styled.Clear();
        _retranslate.Clear();

        _scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = BuildMainPanel()
        };
        Content = _scroll;

        SetRunningUi(_running);
        ApplyStyle();
        // Traducir todo lo estático ahora (y en cada cambio de idioma).
        foreach (var action in _retranslate.ToArray()) action();

        if (_loaded)
        {
            RefreshHistory();
            if (_lastReport != null) BuildReport(_lastReport);
            if (offset > 0)
            {
                _scroll.UpdateLayout();
                _scroll.ChangeView(null, offset, null, true);
            }
        }
    }

    /// <summary>Saca todo el árbol viejo de sus padres: un control no puede estar en dos paneles.</summary>
    private static void DetachTree(UIElement element)
    {
        switch (element)
        {
            case Panel panel:
                foreach (var child in panel.Children.ToArray())
                {
                    panel.Children.Remove(child);
                    DetachTree(child);
                }
                break;
            case Border border when border.Child != null:
                var content = border.Child;
                border.Child = null;
                DetachTree(content);
                break;
            case ContentControl control when control.Content is UIElement inner:
                control.Content = null;
                DetachTree(inner);
                break;
            case ScrollViewer viewer when viewer.Content is UIElement view:
                viewer.Content = null;
                DetachTree(view);
                break;
        }
    }

    /// <summary>
    /// Arma la página: encabezado, pestañas de escena (cada pestaña elige la escena que se corre) y
    /// debajo la configuración, los gráficos, el resultado y las corridas guardadas. Los colores
    /// salen siempre de AppBridge.Brush.
    /// </summary>
    private StackPanel BuildMainPanel()
    {
        var panel = new StackPanel { Spacing = _style.PageSpacing, Margin = new Thickness(_style.PageMargin) };
        _styled.Add((StylePart.PagePanel, panel));
        BuildPestanas(panel);
        return panel;
    }

    private StackPanel BuildHeader()
    {
        // Mismo encabezado que el resto de las páginas de la app: ícono y título
        // centrados en una fila y el subtítulo debajo, con el ícono en el acento
        // del tema (cambia con la apariencia clara/oscura).
        var header = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 4) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var headerIcon = new FontIcon
        {
            Glyph = "\uE9D9",
            FontSize = 20,
            Foreground = AppBridge.Brush("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(headerIcon);
        _styled.Add((StylePart.HeaderIcon, headerIcon));
        var title = new TextBlock
        {
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(title);
        header.Children.Add(titleRow);
        var subtitle = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
        subtitle.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        _styled.Add((StylePart.Title, title));
        _styled.Add((StylePart.Subtitle, subtitle));
        header.Children.Add(subtitle);

        _retranslate.Add(() =>
        {
            title.Text = AppBridge.T("Benchmark de escenas 3D");
            subtitle.Text = AppBridge.T("Corré escenas 3D propias y mirá las métricas reales del equipo: FPS, percentiles, hitches, ms de GPU y de CPU por frame, temperaturas, frecuencias y potencias. Sin puntaje: cada número se explica solo.");
        });

        return header;
    }

    /// <summary>
    /// Pestañas del contenido: Corrida, Gráficos y Resultados; se ve solo la sección elegida. Arriba
    /// va la escena que se corre (selector), en el lugar que antes ocupaba el diseño.
    /// </summary>
    private void BuildPestanas(StackPanel panel)
    {
        panel.Children.Add(BuildHeader());
        panel.Children.Add(Card(BuildSceneRow()));

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        // Las dos cards de Resultados son desplegables y van cerradas por defecto: muestran el
        // título con el chevron y el contenido queda a un clic de distancia. La card del
        // resultado se abre sola cuando llega un informe para ver (fin de una corrida o "Ver"
        // una guardada), así el contenido nuevo nunca queda escondido detrás de una card cerrada.
        var (reportCard, setReportExpanded) = CollapsibleCard("Resultado de la última corrida", BuildReportContent());
        _setReportCardExpanded = setReportExpanded;
        var (historyCard, _) = CollapsibleCard("Corridas guardadas", BuildHistoryContent());
        var contents = new FrameworkElement[]
        {
            Card(BuildConfigurationContent()),
            Card(BuildGraphicsContent()),
            StackSections(reportCard, historyCard)
        };
        var keys = new[] { "Escenario", "Gráficos", "Resultados" };
        var buttons = new List<Button>();

        void Select(int index)
        {
            for (int i = 0; i < contents.Length; i++)
                contents[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            for (int i = 0; i < buttons.Count; i++)
            {
                if (i == index)
                {
                    buttons[i].Background = AppBridge.Brush("AccentBrush");
                    buttons[i].Foreground = AppBridge.Brush("AccentForegroundBrush");
                }
                else
                {
                    buttons[i].ClearValue(Control.BackgroundProperty);
                    buttons[i].ClearValue(Control.ForegroundProperty);
                }
            }
        }

        for (int i = 0; i < keys.Length; i++)
        {
            int index = i;
            var button = new Button();
            button.Click += (_, _) => Select(index);
            buttons.Add(button);
            tabs.Children.Add(button);
            _styled.Add((StylePart.Button, button));
        }
        _retranslate.Add(() =>
        {
            for (int i = 0; i < keys.Length; i++) buttons[i].Content = AppBridge.T(keys[i]);
        });

        panel.Children.Add(tabs);
        foreach (var content in contents) panel.Children.Add(content);
        Select(0);
    }

    /// <summary>Selector de escena de arriba: solo el combo de la escena que se corre.</summary>
    private StackPanel BuildSceneRow()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Row("Escena", _sceneCombo, "Escena",
            "El diorama que se dibuja mientras se mide. Cada escena tiene su propio peso (geometría, sombras, reflejos): dos corridas de escenas distintas no se comparan."));
        return panel;
    }

    private StackPanel StackSections(params UIElement[] children)
    {
        var stack = new StackPanel { Spacing = _style.PageSpacing };
        foreach (var child in children) stack.Children.Add(child);
        return stack;
    }

    private StackPanel BuildConfigurationContent()
    {
        var panel = new StackPanel { Spacing = 10 };

        var apiRow = Row("API gráfica", _apiCombo, "API gráfica",
            "Con qué API de Windows se dibuja la escena: Direct3D 11, Direct3D 12, Vulkan u OpenGL. Las que no estén disponibles en este equipo aparecen deshabilitadas.");
        panel.Children.Add(apiRow);
        _styled.Add((StylePart.Hint, _apiAvailabilityText));
        panel.Children.Add(Indented(_apiAvailabilityText));

        panel.Children.Add(Row("Placa de video", _adapterCombo, "Placa de video",
            "El adaptador con el que se dibuja. Automática usa la de más memoria: en un equipo con dos GPU (una integrada y una dedicada), conviene elegir la dedicada."));
        panel.Children.Add(Row("Presentación", _presentationCombo, "Presentación",
            "Cómo se abre la escena: en ventana, en pantalla completa sin bordes (se ve como pantalla completa sin cambiar el modo de video del monitor) o en pantalla completa exclusiva (menos intermediarios, pero puede fallar si otra app la tiene tomada)."));
        panel.Children.Add(Row("Duración", _durationCombo, "Duración",
            "Cuánto dura la MEDICIÓN después del calentamiento. Esc corta la corrida y el informe guarda lo medido hasta ahí."));
        // La franja de métricas sobre la escena no tiene switch: va siempre.

        var hint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        hint.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        _styled.Add((StylePart.Hint, hint));
        _retranslate.Add(() => hint.Text = AppBridge.T("Durante la corrida, Esc corta la medición y cierra la escena. El informe guarda lo medido hasta ahí."));
        panel.Children.Add(hint);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        buttons.Children.Add(_startButton);
        buttons.Children.Add(_stopButton);
        panel.Children.Add(buttons);

        _statusText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        _styled.Add((StylePart.Hint, _statusText));
        panel.Children.Add(_statusText);
        _retranslate.Add(() => { _startButton.Content = AppBridge.T("Iniciar escenario"); _stopButton.Content = AppBridge.T("Detener"); });

        _startButton.Background = AppBridge.Brush("AccentBrush");
        _startButton.Foreground = AppBridge.Brush("AccentForegroundBrush");
        _styled.Add((StylePart.Button, _startButton));
        _styled.Add((StylePart.Button, _stopButton));

        return panel;
    }

    /// <summary>
    /// Los ajustes gráficos de la corrida. Son los que cambian lo que se DIBUJA y por lo tanto lo que
    /// se mide, así que van antes de arrancar y quedan guardados en el informe (dos informes con
    /// distinta configuración no describen la misma escena).
    /// </summary>
    private StackPanel BuildGraphicsContent()
    {
        var panel = new StackPanel { Spacing = 10 };

        panel.Children.Add(SectionTitle("Gráficos de la escena"));

        // Cada opción tiene la misma forma que en el menú de videojuego: el título —con el "?" que la
        // explica—, el desplegable con los nombres de las opciones y, abajo, la línea que describe lo
        // que está elegido en ese momento.
        panel.Children.Add(Row("Calidad gráfica", _qualityCombo, "Calidad gráfica",
            "Un nivel preajustado que fija todas las opciones de abajo de un golpe. Si después tocás una opción suelta, la calidad pasa a Personalizado."));
        _qualityText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_qualityText));

        panel.Children.Add(Row("Escala de renderizado", _renderScaleCombo, "Escala de renderizado",
            "Se dibuja la escena a un porcentaje de la resolución de la ventana y después se escala a pantalla completa. Menos escala reduce el trabajo por píxel y ablanda la imagen; 100 % es la resolución nativa de siempre."));
        _renderScaleText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_renderScaleText));

        panel.Children.Add(Row("MSAA", _msaaCombo, "MSAA",
            "Muestras por píxel del antialiasing geométrico. Más muestras suavizan los bordes de la geometría y cuestan más memoria y ancho de banda; Desactivado es lo más liviano y 8x el ajuste de siempre."));
        _msaaText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_msaaText));

        panel.Children.Add(Row("Filtrado anisotrópico", _anisotropicCombo, "Filtrado anisotrópico",
            "Mejora la nitidez de las texturas vistas en ángulo rasante, como el piso y las calles. Cada nivel cuesta más muestreo de textura; Desactivado es el ajuste de siempre."));
        _anisotropicText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_anisotropicText));

        panel.Children.Add(Row("Filtro de sombras", _shadowFilterCombo, "Filtro de sombras",
            "Cantidad de muestras del filtro PCF que ablanda el borde de la sombra proyectada: Básico usa 1 muestra, Medio 3×3 y Alto 5×5. Más muestras dan un borde más suave y cuestan más por píxel."));
        _shadowFilterText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_shadowFilterText));

        panel.Children.Add(Row("Calidad de texturas", _textureQualityCombo, "Calidad de texturas",
            "Define el detalle del atlas de materiales y las texturas de la escena: Baja reduce el detalle y sesga los mips, Media es el punto intermedio y Alta es la calidad de siempre."));
        _textureQualityText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_textureQualityText));

        panel.Children.Add(Row("Sombras", _shadowsCombo, "Sombras",
            "Las sombras que proyectan los objetos. El nivel fija las dos cosas a la vez: si la pasada de sombras se dibuja y con cuánta resolución del mapa. Desactivadas la escena no cambia: se saca el costo de la pasada de profundidad y del muestreo, que es justo lo que la corrida mide."));
        _shadowsText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_shadowsText));

        panel.Children.Add(Row("Iluminación global", _environmentCombo, "Iluminación global",
            "La luz ambiente y los reflejos que reciben los materiales, tomados del cielo real de la escena (HDRI). Desactivada, la escena se ilumina solo con las luces de su estilo y el fondo pasa a ser un cielo procedural: cambia la luz y los reflejos, no solo el fondo."));
        _environmentText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_environmentText));

        panel.Children.Add(Row("Oclusión ambiental", _ambientOcclusionCombo, "Oclusión ambiental",
            "Oscurece la luz ambiente y los reflejos en los rincones y donde cada objeto se apoya contra el piso (autos, cajas, faroles, escaleras, carteles). Es la oclusión analítica con los ocultadores de la escena. Desactivada, la escena no se oscurece en los contactos y se ahorra ese costo por píxel."));
        _ambientOcclusionText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_ambientOcclusionText));

        panel.Children.Add(Row("Resolución", _resolutionCombo, "Resolución",
            "Resolución de la ventana de la escena; solo se aplica en modo ventana, porque en pantalla completa manda el monitor. Automática usa el tamaño que entra en el monitor y Nativa el área útil. Si lo pedido no entra, la corrida sale en la que entre y queda un aviso en el informe."));
        _resolutionText.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        panel.Children.Add(Indented(_resolutionText));

        foreach (var description in new[] { _qualityText, _renderScaleText, _msaaText, _anisotropicText, _shadowFilterText, _textureQualityText, _shadowsText, _environmentText, _ambientOcclusionText, _resolutionText })
            _styled.Add((StylePart.Hint, description));

        var hint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        hint.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        _styled.Add((StylePart.Hint, hint));
        _retranslate.Add(() => hint.Text = AppBridge.T("Cada escena guarda su propia configuración y lo elegido queda anotado en el informe de la corrida."));
        panel.Children.Add(hint);
        _retranslate.Add(RefreshGraphicsTexts);

        return panel;
    }

    private StackPanel BuildReportContent()
    {
        var panel = new StackPanel { Spacing = 10 };

        var empty = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        empty.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        _styled.Add((StylePart.Hint, empty));
        _retranslate.Add(() => empty.Text = AppBridge.T("Todavía no corriste ninguna escena en esta sesión."));
        panel.Children.Add(empty);
        _reportPanel.Tag = empty;   // se oculta cuando hay informe

        panel.Children.Add(_reportPanel);
        panel.Children.Add(_warningsPanel);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        _styled.Add((StylePart.Button, _copyButton));
        _styled.Add((StylePart.Button, _openFolderButton));
        _styled.Add((StylePart.Button, _deleteButton));
        _retranslate.Add(() =>
        {
            _copyButton.Content = AppBridge.T("Copiar informe");
            _openFolderButton.Content = AppBridge.T("Abrir carpeta de informes");
            _deleteButton.Content = AppBridge.T("Borrar informe");
        });
        buttons.Children.Add(_copyButton);
        buttons.Children.Add(_openFolderButton);
        buttons.Children.Add(_deleteButton);
        panel.Children.Add(buttons);

        return panel;
    }

    private StackPanel BuildHistoryContent()
    {
        var panel = new StackPanel { Spacing = 8 };
        var hint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        hint.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        _styled.Add((StylePart.Hint, hint));
        _retranslate.Add(() => hint.Text = AppBridge.T("Cada corrida se guarda sola como un informe con la huella del equipo. Marcá dos o más corridas para comparar sus resultados."));
        panel.Children.Add(hint);
        panel.Children.Add(_historyPanel);

        var compareRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        _styled.Add((StylePart.Button, _compareButton));
        _styled.Add((StylePart.Button, _compareClearButton));
        _compareButton.Click += (_, _) => BuildCompare();
        _compareClearButton.Click += (_, _) => { _compareSelection.Clear(); RefreshHistory(); };
        compareRow.Children.Add(_compareButton);
        compareRow.Children.Add(_compareClearButton);
        panel.Children.Add(compareRow);

        _compareStatus.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        _styled.Add((StylePart.Hint, _compareStatus));
        panel.Children.Add(_compareStatus);
        panel.Children.Add(_comparePanel);

        _styled.Add((StylePart.Button, _clearHistoryButton));
        _retranslate.Add(() => _clearHistoryButton.Content = AppBridge.T("Borrar todos los informes"));
        panel.Children.Add(_clearHistoryButton);

        // El historial se refresca también al cambiar de idioma y de diseño.
        _retranslate.Add(RefreshHistory);
        return panel;
    }

    /// <summary>
    /// Una card del componente: la superficie del tema (el mismo relleno que usan las cards de la app
    /// \u2014ver AppBridge.Brush, que pide el pincel de superficie\u2014) con su borde. El fondo NO es decorativo:
    /// es lo que le da al motor algo que desenfocar, as\u00ed que una card transparente se ver\u00eda con el
    /// borde pero sin vidrio.
    /// </summary>
    private Border Card(UIElement child)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(_style.CardRadius),
            Padding = new Thickness(_style.CardPadding),
            BorderThickness = new Thickness(0),
            Background = AppBridge.Brush("CardBackgroundBrush"),
            Child = child
        };
        _styled.Add((StylePart.Card, card));
        // El espaciado interno de la tarjeta lo fija el diseño (el panel hijo es un StackPanel).
        if (child is StackPanel panel) panel.Spacing = _style.CardSpacing;
        return card;
    }

    /// <summary>
    /// Una card desplegable: el título con su chevron queda siempre a la vista y el contenido se
    /// muestra solo cuando está abierta. Va CERRADA por defecto —la pestaña Resultados es larga y
    /// plegadas las dos cards dejan ver de un vistazo qué hay en cada una—. Es el mismo gesto y el
    /// mismo chevron que los grupos del monitor de sensores: apunta a la derecha cerrada y rota
    /// 90° al abrirse. El título sigue siendo un <see cref="SectionTitle"/>, así que los diseños
    /// lo reescalan junto con todos los demás.
    /// </summary>
    private (Border Card, Action<bool> SetExpanded) CollapsibleCard(string titleKey, UIElement content)
    {
        var chevron = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 10,
            Foreground = AppBridge.Brush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var headerContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        headerContent.Children.Add(chevron);
        var title = SectionTitle(titleKey);
        title.VerticalAlignment = VerticalAlignment.Center;
        headerContent.Children.Add(title);

        // El fondo hace que el espacio vacío de la fila también participe del hit test:
        // sin él, StackPanel solo recibe Tapped encima del chevron o del texto.
        var header = new Border
        {
            Background = AppBridge.Brush("CardBackgroundBrush"),
            Padding = new Thickness(0, 5, 0, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = headerContent
        };

        void SetExpanded(bool expanded)
        {
            content.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            chevron.RenderTransform = expanded
                ? new RotateTransform { Angle = 90, CenterX = 5, CenterY = 5 }
                : null;
        }

        header.Tapped += (_, _) => SetExpanded(content.Visibility == Visibility.Collapsed);

        content.Visibility = Visibility.Collapsed;   // cerrada por defecto
        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(content);
        return (Card(panel), SetExpanded);
    }

    /// <summary>
    /// Título de una sección ("Gráficos de la escena", "Resultado de la última corrida"…). Lo registra para que los 10 diseños
    /// cambien su tamaño y su tipografía juntos.
    /// </summary>
    private TextBlock SectionTitle(string key, double topMargin = 0)
    {
        var title = new TextBlock
        {
            FontSize = _style.SectionTitleSize,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, topMargin, 0, 0)
        };
        _styled.Add((StylePart.SectionTitle, title));
        _retranslate.Add(() => title.Text = AppBridge.T(key));
        return title;
    }

    /// <summary>
    /// Una fila de opción: el título en la columna fija de la izquierda y el control a la derecha. Si se
    /// pasa ayuda, al lado del título va el "?" con su tooltip (ver <see cref="InfoButton"/>): es el
    /// mismo recurso que usan las páginas de la app para explicar una opción sin meter la explicación en
    /// el desplegable, donde no entraría.
    /// </summary>
    private Grid Row(string labelKey, FrameworkElement control, string? helpTitle = null, string? helpText = null)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_style.LabelColumnWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _retranslate.Add(() => label.Text = AppBridge.T(labelKey));

        // El rótulo y el "?" van en una grilla propia —rótulo elástico, botón fijo— y no en un
        // StackPanel horizontal: ahí el rótulo se mediría con ancho infinito, no envolvería y se
        // saldría de la columna encima del control. Si no hay ayuda queda igual, con la celda sola.
        var labelCell = new Grid();
        labelCell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        labelCell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        labelCell.Children.Add(label);
        if (helpText != null)
        {
            var info = InfoButton(helpTitle ?? labelKey, helpText);
            Grid.SetColumn(info, 1);
            labelCell.Children.Add(info);
        }

        Grid.SetColumn(labelCell, 0);
        grid.Children.Add(labelCell);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);

        _styled.Add((StylePart.Row, grid));
        _styled.Add((StylePart.RowLabelCell, labelCell));
        _styled.Add((StylePart.RowLabel, label));
        _styled.Add((StylePart.RowControl, control));
        if (control is ComboBox combo) _styled.Add((StylePart.Combo, combo));
        return grid;
    }

    /// <summary>
    /// El "?" de ayuda de una opción, con el mismo estilo que el resto de la app: el icono apagado en un
    /// botón de 20 × 20 sin fondo ni borde, y el tooltip abajo con el título en seminegrita y el texto en
    /// tamaño chico (el mismo formato de los tooltips informativos de las páginas de fábrica).
    ///
    /// El tooltip se arma —y se rearma en cada cambio de idioma— con el texto FUENTE: la traducción se
    /// pide al construirlo, así que un idioma nuevo no deja el tooltip viejo pegado.
    /// </summary>
    private Button InfoButton(string titleKey, string textKey)
    {
        var button = new Button
        {
            Content = new FontIcon
            {
                Glyph = "\uE946",
                FontSize = 12,
                Foreground = AppBridge.Brush("TextFillColorSecondaryBrush")
            },
            Width = 20,
            Height = 20,
            MinWidth = 20,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };

        _retranslate.Add(() =>
        {
            var content = new StackPanel { Spacing = 4 };
            content.Children.Add(new TextBlock
            {
                Text = AppBridge.T(titleKey),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            var body = new TextBlock
            {
                Text = AppBridge.T(textKey),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            body.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
            content.Children.Add(body);

            ToolTipService.SetToolTip(button, new ToolTip
            {
                Content = content,
                Placement = Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Bottom,
                MaxWidth = 420,
                Padding = new Thickness(10, 7, 10, 7)
            });
        });

        return button;
    }

    private StackPanel Indented(FrameworkElement child)
    {
        var panel = new StackPanel { Margin = new Thickness(_style.LabelColumnWidth + 12, 0, 0, 0) };
        panel.Children.Add(child);
        _styled.Add((StylePart.Indented, panel));
        return panel;
    }

    // =====================================================================
    // Estilo visual de la página (ver BenchmarkStyles.cs)
    // =====================================================================

    /// <summary>
    /// Aplica el estilo sobre los controles ya creados: no reconstruye la página, así que no toca lo
    /// elegido en los combos ni pierde el foco. El color no se toca nunca: sigue saliendo de
    /// <see cref="AppBridge.Brush"/> y por lo tanto del tema de la app.
    /// </summary>
    private void ApplyStyle()
    {
        foreach (var (part, element) in _styled)
        {
            switch (part)
            {
                case StylePart.PagePanel when element is StackPanel pagePanel:
                    pagePanel.Spacing = _style.PageSpacing;
                    pagePanel.Margin = new Thickness(_style.PageMargin);
                    break;
                case StylePart.HeaderIcon when element is FontIcon icon:
                    icon.FontSize = 20;
                    icon.Foreground = AppBridge.Brush("AccentBrush");
                    icon.VerticalAlignment = VerticalAlignment.Center;
                    break;
                case StylePart.Title when element is TextBlock title:
                    title.FontSize = _style.TitleSize;
                    title.VerticalAlignment = VerticalAlignment.Center;
                    break;
                case StylePart.Subtitle when element is TextBlock subtitle:
                    subtitle.FontSize = _style.SubtitleSize;
                    break;
                case StylePart.Card when element is Border card:
                    card.CornerRadius = new CornerRadius(_style.CardRadius);
                    card.Padding = new Thickness(_style.CardPadding);
                    if (card.Child is StackPanel child) child.Spacing = _style.CardSpacing;
                    break;
                case StylePart.SectionTitle when element is TextBlock sectionTitle:
                    sectionTitle.FontSize = _style.SectionTitleSize;
                    break;
                case StylePart.Row when element is Grid row && row.Children.Count >= 2:
                    var labelCell = (FrameworkElement)row.Children[0];
                    var control = (FrameworkElement)row.Children[1];
                    if (_style.StackLabels)
                    {
                        // Etiqueta arriba, control abajo ocupando todo el ancho.
                        row.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                        Grid.SetColumn(labelCell, 0);
                        Grid.SetColumnSpan(labelCell, 2);
                        Grid.SetRow(labelCell, 0);
                        Grid.SetColumn(control, 0);
                        Grid.SetColumnSpan(control, 2);
                        Grid.SetRow(control, 1);
                    }
                    else
                    {
                        row.ColumnDefinitions[0].Width = new GridLength(_style.LabelColumnWidth);
                        Grid.SetColumn(labelCell, 0);
                        Grid.SetColumnSpan(labelCell, 1);
                        Grid.SetRow(labelCell, 0);
                        Grid.SetColumn(control, 1);
                        Grid.SetColumnSpan(control, 1);
                        Grid.SetRow(control, 0);
                    }
                    break;
                case StylePart.RowLabel when element is TextBlock rowLabel:
                    rowLabel.FontSize = _style.RowLabelSize;
                    break;
                case StylePart.Indented when element is StackPanel indented:
                    indented.Margin = _style.StackLabels
                        ? new Thickness(0)
                        : new Thickness(_style.LabelColumnWidth + 12, 0, 0, 0);
                    break;
                case StylePart.Hint when element is TextBlock hint:
                    hint.FontSize = _style.HintSize;
                    break;
                case StylePart.Button when element is Button button:
                    button.CornerRadius = new CornerRadius(_style.ControlRadius);
                    button.Padding = new Thickness(_style.ButtonPaddingX, _style.ButtonPaddingY, _style.ButtonPaddingX, _style.ButtonPaddingY);
                    button.FontSize = _style.BodySize + 1;
                    break;
                case StylePart.Combo when element is ComboBox combo:
                    combo.CornerRadius = new CornerRadius(_style.ControlRadius);
                    combo.FontSize = _style.BodySize + 1;
                    break;
            }
        }
    }

    // =====================================================================
    // Opciones
    // =====================================================================

    private void LoadApiOptions()
    {
        _apiCombo.Items.Clear();
        var availability = BackendRegistry.ProbeAll();

        foreach (var entry in availability)
        {
            var item = new ComboBoxItem
            {
                Content = entry.Available ? entry.ApiName : AppBridge.T("{0} (no disponible)", entry.ApiName),
                IsEnabled = entry.Available,
                Tag = entry.Api
            };
            _apiCombo.Items.Add(item);
            if (entry.Available) _apiCombo.SelectedItem ??= item;
        }

        // Lo que no está disponible se explica abajo: una opción gris sin motivo no se puede arreglar.
        var unavailable = availability.Where(a => !a.Available).ToList();
        _apiAvailabilityText.Text = unavailable.Count == 0
            ? AppBridge.T("Todas las APIs del plan están disponibles en este equipo.")
            : AppBridge.T("No disponibles en este equipo: {0}.", string.Join(" · ", unavailable.Select(a => $"{a.ApiName}: {a.Reason}")));
    }

    private void LoadSceneOptions()
    {
        _sceneCombo.Items.Clear();
        foreach (var scene in SceneCatalog.All)
        {
            var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            content.Children.Add(label);
            if (scene.InDevelopment)
            {
                content.Children.Add(new Border
                {
                    Background = AppBridge.Brush("WarningTintBrush"),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(8, 3, 8, 3),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Foreground = AppBridge.Brush("WarningBrush"),
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold
                    }
                });
            }
            _sceneCombo.Items.Add(new ComboBoxItem { Content = content, Tag = scene.Id });
        }
        TranslateSceneOptions();
        RefreshSceneAvailability();
        SelectByTag(_sceneCombo, SceneCatalog.Default.Id);
        SelectScene();
    }

    private void TranslateSceneOptions()
    {
        foreach (var item in _sceneCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is not string id || SceneCatalog.Find(id) is not { } scene ||
                item.Content is not StackPanel content) continue;
            if (content.Children[0] is TextBlock label) label.Text = AppBridge.T(scene.Name);
            if (scene.InDevelopment && content.Children[1] is Border { Child: TextBlock badge })
                badge.Text = AppBridge.T("En desarrollo");
        }
    }

    private static bool CanRunScene(SceneDefinition scene) => !scene.InDevelopment || AppBridge.IsDevelopmentBuild;

    private void RefreshSceneAvailability()
    {
        foreach (var item in _sceneCombo.Items.OfType<ComboBoxItem>())
            if (item.Tag is string id && SceneCatalog.Find(id) is { } scene)
                item.IsEnabled = CanRunScene(scene);

        if (!CanRunScene(_scene))
        {
            // No cambiar la escena mientras una corrida usa sus datos. Si dejó de ser
            // una build de desarrollo, cancelar y volver a la predeterminada al terminar.
            if (_running)
                _cancellation?.Cancel();
            else
                SelectByTag(_sceneCombo, SceneCatalog.Default.Id);
        }
    }

    private void SelectScene()
    {
        if (_sceneCombo.SelectedItem is ComboBoxItem { Tag: string id })
        {
            var next = SceneCatalog.Find(id) ?? SceneCatalog.Default;
            if (!CanRunScene(next))
            {
                // Una selección programática tampoco puede abrir escenas restringidas.
                SelectByTag(_sceneCombo, SceneCatalog.Default.Id);
                if (!_running)
                    SetStatus(AppBridge.T("Esta escena todavía está en desarrollo: por ahora solo se puede correr {0}.", AppBridge.T(SceneCatalog.Default.Name)), warning: true);
                return;
            }
            // La configuración gráfica es del usuario, no de la escena: cambiar de escena no la toca.
            _scene = next;
        }
    }

    private void LoadAdapterOptions()
    {
        _adapterCombo.Items.Clear();
        _adapterCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T("Automática (la de más memoria)"), Tag = -1 });
        foreach (var adapter in BackendRegistry.ListAdapters(GraphicsApi.D3D11))
        {
            // El nombre del adaptador no se traduce (es el que reporta el driver); el sufijo sí.
            string content = adapter.IsSoftware
                ? AppBridge.T("{0} (software)", adapter.Name)
                : AppBridge.T("{0} · {1} MB", adapter.Name, adapter.DedicatedVideoMemory / (1024 * 1024));
            _adapterCombo.Items.Add(new ComboBoxItem { Content = content, Tag = adapter.Index });
        }
        _adapterCombo.SelectedIndex = 0;
    }

    private void LoadPresentationOptions()
    {
        _presentationCombo.Items.Clear();
        foreach (var (labelKey, mode) in PresentationPresets)
        {
            _presentationCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T(labelKey), Tag = mode });
        }
        _presentationCombo.SelectedIndex = 1;
    }

    private void LoadDurationOptions()
    {
        _durationCombo.Items.Clear();
        foreach (var (labelKey, seconds) in DurationPresets)
        {
            _durationCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T(labelKey), Tag = seconds });
        }
        // 15 segundos por defecto: es el preset más corto.
        _durationCombo.SelectedIndex = 0;
    }

    /// <summary>
    /// Los ajustes gráficos de la corrida. Dos detalles de la interfaz que no son cosméticos:
    /// <list type="bullet">
    /// <item>El PRESET se aplica opción por opción sobre los combos, y no sobre un modelo aparte:
    /// los combos son la única fuente del pedido, así que lo que se ve en pantalla es lo que se corre.</item>
    /// <item>Las opciones que no aplican se APAGAN en vez de quedar ahí sin hacer nada: la resolución
    /// solo tiene sentido en modo ventana, porque en pantalla completa manda el monitor.</item>
    /// </list>
    /// </summary>
    private void LoadGraphicsOptions()
    {
        _qualityCombo.Items.Clear();
        foreach (var preset in SceneGraphicsPresets.All)
        {
            _qualityCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T(preset.LabelKey), Tag = preset });
        }
        // "Personalizado" no fija nada: se cae ahí solo cuando se toca una perilla suelta (ver
        // MarkCustomQuality). Por eso el ítem va sin Tag.
        _qualityCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T(SceneGraphicsPresets.CustomLabelKey) });
        // Arranca en el preset de SIEMPRE, que es el valor de los combos que se acaban de armar: la
        // configuración guardada de la escena, si hay una, se restaura al final de este método.
        SelectPresetItem(SceneGraphicsPresets.Default.Id);

        // El desplegable de sombras es UNO solo y con los nombres de cualquier menú de juego: el nivel
        // fija las dos perillas del dato de una vez (si la pasada se dibuja y el tamaño del mapa). Un
        // combo aparte para el tamaño obligaría a elegir un número que nadie elige por su nombre.
        LoadChoiceCombo(_renderScaleCombo, SceneRenderScale.All, SceneRenderScale.Default.Value);
        LoadChoiceCombo(_msaaCombo, SceneMsaaQuality.All, SceneMsaaQuality.Default.Value);
        LoadChoiceCombo(_anisotropicCombo, SceneAnisotropicQuality.All, SceneAnisotropicQuality.Default.Value);
        LoadChoiceCombo(_shadowFilterCombo, SceneShadowFilterQuality.All, SceneShadowFilterQuality.Default.Value);
        LoadChoiceCombo(_textureQualityCombo, SceneTextureQuality.All, SceneTextureQuality.Default.Value);

        _shadowsCombo.Items.Clear();
        foreach (var level in SceneShadowQuality.All)
        {
            _shadowsCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T(level.LabelKey), Tag = level });
        }
        SelectByTag(_shadowsCombo, SceneShadowQuality.Default);   // el de siempre

        _environmentCombo.Items.Clear();
        _environmentCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T("Activada"), Tag = true });
        _environmentCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T("Desactivada"), Tag = false });
        _environmentCombo.SelectedIndex = 0;

        _ambientOcclusionCombo.Items.Clear();
        _ambientOcclusionCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T("Activada"), Tag = true });
        _ambientOcclusionCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T("Desactivada"), Tag = false });
        _ambientOcclusionCombo.SelectedIndex = 0;

        _resolutionCombo.Items.Clear();
        foreach (var (labelKey, width, height) in ResolutionPresets)
        {
            _resolutionCombo.Items.Add(new ComboBoxItem { Content = AppBridge.T(labelKey), Tag = (width, height) });
        }
        _resolutionCombo.SelectedIndex = 0;

        RefreshGraphicsTexts();

        // El preset aplica sobre los combos; tocar una opción suelta saca al usuario del preset.
        // Todo cambio se guarda como preferencia del usuario (ver SceneGraphicsStore).
        _qualityCombo.SelectionChanged += (_, _) => ApplyQualityPreset();
        _renderScaleCombo.SelectionChanged += (_, _) => { RefreshRenderScaleText(); OnGraphicsChanged(); };
        _msaaCombo.SelectionChanged += (_, _) => { RefreshMsaaText(); OnGraphicsChanged(); };
        _anisotropicCombo.SelectionChanged += (_, _) => { RefreshAnisotropicText(); OnGraphicsChanged(); };
        _shadowFilterCombo.SelectionChanged += (_, _) => { RefreshShadowFilterText(); OnGraphicsChanged(); };
        _textureQualityCombo.SelectionChanged += (_, _) => { RefreshTextureQualityText(); OnGraphicsChanged(); };
        _shadowsCombo.SelectionChanged += (_, _) => { RefreshShadowsText(); OnGraphicsChanged(); };
        _environmentCombo.SelectionChanged += (_, _) => { RefreshEnvironmentText(); OnGraphicsChanged(); };
        _ambientOcclusionCombo.SelectionChanged += (_, _) => { RefreshAmbientOcclusionText(); OnGraphicsChanged(); };
        _resolutionCombo.SelectionChanged += (_, _) => { RefreshResolutionAvailability(); OnGraphicsChanged(); };
        _presentationCombo.SelectionChanged += (_, _) => RefreshResolutionAvailability();

        // Recién acá se puede restaurar la configuración guardada: los combos ya están
        // armados y los handlers puestos. Sin esto, cada visita arrancaría en el preset de siempre
        // aunque el usuario ya hubiera elegido otro.
        RestoreGraphics();
    }

    /// <summary>
    /// Las líneas de descripción de la tarjeta, todas juntas. Se rehacen al cambiar cualquier opción, al
    /// cambiar de idioma y al arrancar o terminar una corrida: son el único lugar donde vive el detalle de
    /// lo elegido —un desplegable cerrado solo muestra el nombre de la opción—, así que no pueden quedar
    /// contando lo que estaba elegido antes.
    /// </summary>
    private void RefreshGraphicsTexts()
    {
        RefreshQualityText();
        RefreshRenderScaleText();
        RefreshMsaaText();
        RefreshAnisotropicText();
        RefreshShadowFilterText();
        RefreshTextureQualityText();
        RefreshShadowsText();
        RefreshEnvironmentText();
        RefreshAmbientOcclusionText();
        RefreshResolutionAvailability();
    }

    /// <summary>Carga un desplegable de opciones cuyo Tag es el valor entero.</summary>
    private static void LoadChoiceCombo(ComboBox combo, IReadOnlyList<SceneGraphicsChoice> choices, int defaultTag)
    {
        combo.Items.Clear();
        foreach (var choice in choices)
        {
            combo.Items.Add(new ComboBoxItem { Content = AppBridge.T(choice.LabelKey), Tag = choice.Value });
        }
        SelectByTag(combo, defaultTag);
    }

    /// <summary>Qué fija el nivel de calidad elegido (y qué es "Personalizado").</summary>
    private void RefreshQualityText() =>
        _qualityText.Text = AppBridge.T(SelectedPreset()?.DescriptionKey ?? SceneGraphicsPresets.CustomDescriptionKey);

    private void RefreshRenderScaleText() =>
        _renderScaleText.Text = AppBridge.T(SceneRenderScale.From(SelectedRenderScale()).DescriptionKey);

    private void RefreshMsaaText() =>
        _msaaText.Text = AppBridge.T(SceneMsaaQuality.From(SelectedMsaa()).DescriptionKey);

    private void RefreshAnisotropicText() =>
        _anisotropicText.Text = AppBridge.T(SceneAnisotropicQuality.From(SelectedAnisotropic()).DescriptionKey);

    private void RefreshShadowFilterText() =>
        _shadowFilterText.Text = AppBridge.T(SceneShadowFilterQuality.From(SelectedShadowFilterLevel()).DescriptionKey);

    private void RefreshTextureQualityText() =>
        _textureQualityText.Text = AppBridge.T(SceneTextureQuality.From(SelectedTextureQuality()).DescriptionKey);

    /// <summary>Qué hace el nivel de sombras elegido, con el costo que tiene.</summary>
    private void RefreshShadowsText() =>
        _shadowsText.Text = AppBridge.T(SelectedShadowQuality().DescriptionKey);

    /// <summary>Qué ilumina la escena con la iluminación global encendida y apagada.</summary>
    private void RefreshEnvironmentText() =>
        _environmentText.Text = SelectedEnvironment()
            ? AppBridge.T("La luz ambiente y los reflejos salen del cielo real de la escena (HDRI). Es la iluminación de siempre.")
            : AppBridge.T("La escena se ilumina solo con las luces de su estilo y el fondo pasa a ser un cielo procedural: además de cambiar la luz y los reflejos, se saltea la lectura del .hdr al arrancar.");

    /// <summary>Qué hace la oclusión ambiental encendida y apagada.</summary>
    private void RefreshAmbientOcclusionText() =>
        _ambientOcclusionText.Text = SelectedAmbientOcclusion()
            ? AppBridge.T("La luz del cielo y los reflejos se oscurecen en los rincones y donde cada objeto se apoya contra el piso. Es el ajuste de siempre.")
            : AppBridge.T("Sin oclusión ambiental: los rincones y las bases de los objetos reciben toda la luz del cielo y no se apoyan contra el piso. Se ahorra el costo por píxel.");

    /// <summary>
    /// Aplica el preset elegido a las perillas sueltas. Se hace a través de los COMBOS y no escribiendo
    /// el modelo: los combos son la única fuente de lo que se corre, así que un preset que tocara otra
    /// cosa podría dejar la pantalla diciendo una cosa y la corrida haciendo otra.
    /// </summary>
    private void ApplyQualityPreset()
    {
        if (_applyingQuality || _qualityCombo.SelectedItem is not ComboBoxItem { Tag: SceneGraphicsPreset preset }) return;

        _applyingQuality = true;
        try
        {
            // El nivel de sombras se resuelve con el tamaño NORMALIZADO: si un preset pidiera un valor
            // raro, el combo tiene que quedar mostrando el que se corre (el mismo que arma la textura).
            SelectShadowQuality(preset.Shadows, preset.ShadowMapSize);
            SelectByTag(_renderScaleCombo, preset.RenderScalePercent);
            SelectByTag(_msaaCombo, preset.MsaaSamples);
            SelectByTag(_anisotropicCombo, preset.AnisotropicFiltering);
            SelectByTag(_shadowFilterCombo, preset.ShadowFilterLevel);
            SelectByTag(_textureQualityCombo, preset.TextureQualityLevel);
            SelectByTag(_environmentCombo, preset.Environment);
            SelectByTag(_ambientOcclusionCombo, preset.AmbientOcclusion);
            SelectByTag(_resolutionCombo, preset.Resolution);
            RefreshGraphicsTexts();
        }
        finally { _applyingQuality = false; }

        // Los cambios de arriba corrieron con el guard puesto (no se guardaron): el preset se guarda
        // UNA vez, ya con los valores finales.
        SaveGraphics();
    }

    /// <summary>
    /// Tocar una perilla suelta saca al usuario del preset: el preset deja de describir lo que hay
    /// elegido. Se cae a "Personalizado" en vez de seguir mostrando el nombre de un preset que ya no se
    /// cumple (un preset que miente es peor que no tener preset).
    /// </summary>
    private void MarkCustomQuality()
    {
        if (_applyingQuality || _qualityCombo.SelectedItem is ComboBoxItem { Tag: null }) return;
        foreach (var item in _qualityCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is null)
            {
                _qualityCombo.SelectedItem = item;
                return;
            }
        }
    }

    /// <summary>
    /// Elige el nivel de sombras que describe una configuración, con el tamaño ya normalizado por
    /// <see cref="SceneShadowQuality.From"/>: una configuración escrita a mano o por otro build tiene que
    /// caer en un nivel que exista, y tiene que ser el mismo que se va a crear en la placa.
    /// </summary>
    private void SelectShadowQuality(bool shadows, int shadowMapSize) =>
        SelectByTag(_shadowsCombo, SceneShadowQuality.From(shadows, shadowMapSize));

    /// <summary>Selecciona el ítem cuyo Tag es el valor pedido: los combos guardan el dato en el Tag.</summary>
    private static void SelectByTag<T>(ComboBox combo, T value)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is T tag && EqualityComparer<T>.Default.Equals(tag, value))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    /// <summary>Preset elegido en el combo de calidad (null = "Personalizado").</summary>
    private SceneGraphicsPreset? SelectedPreset() =>
        _qualityCombo.SelectedItem is ComboBoxItem { Tag: SceneGraphicsPreset preset } ? preset : null;

    /// <summary>Perillas gráficas elegidas, en la forma que reciben los cuatro backends.</summary>
    private SceneGraphicsOptions CurrentGraphicsOptions() => new()
    {
        Shadows = SelectedShadows(),
        ShadowMapSize = SelectedShadowMapSize(),
        Environment = SelectedEnvironment(),
        AmbientOcclusion = SelectedAmbientOcclusion(),
        RenderScalePercent = SelectedRenderScale(),
        MsaaSamples = SelectedMsaa(),
        AnisotropicFiltering = SelectedAnisotropic(),
        ShadowFilterLevel = SelectedShadowFilterLevel(),
        TextureQualityLevel = SelectedTextureQuality()
    };

    /// <summary>
    /// Preset elegido como TEXTO FUENTE (español) para el informe, o "Personalizado" si se tocó alguna
    /// perilla suelta. El informe guarda texto fuente y la página lo traduce al mostrarlo, igual que
    /// hace con el nombre de la escena.
    /// </summary>
    private string CurrentGraphicsPresetLabel() =>
        SelectedPreset()?.LabelKey ?? SceneGraphicsPresets.CustomLabelKey;

    /// <summary>Configuración gráfica elegida, en la forma que se guarda por escena.</summary>
    private SceneGraphicsConfig CurrentGraphicsConfig()
    {
        var resolution = SelectedRawResolution();
        return new SceneGraphicsConfig(
            SelectedPreset()?.Id ?? SceneGraphicsPresets.CustomId,
            SelectedShadows(), SelectedShadowMapSize(), SelectedEnvironment(),
            resolution.Width, resolution.Height, SelectedAmbientOcclusion(),
            SelectedRenderScale(), SelectedMsaa(), SelectedAnisotropic(),
            SelectedShadowFilterLevel(), SelectedTextureQuality());
    }

    /// <summary>
    /// Tamaño de ventana PEDIDO, tal como está en el combo (0 = automática, -1 = nativa). Es lo que se
    /// guarda y lo que se compara con los presets; la resolución EFECTIVA se resuelve al arrancar
    /// (ver SelectedResolution), porque "nativa" depende del monitor del momento.
    /// </summary>
    private (int Width, int Height) SelectedRawResolution() =>
        _resolutionCombo.SelectedItem is ComboBoxItem { Tag: (int width, int height) } ? (width, height) : (0, 0);

    /// <summary>
    /// Un cambio en una perilla suelta: sale del preset y se guarda.
    /// Lo que hace un preset (y lo que hace la restauración) corre con guard puesto: no son decisiones
    /// del usuario, y el preset se guarda aparte, UNA vez, con los valores finales.
    /// </summary>
    private void OnGraphicsChanged()
    {
        if (_applyingQuality || _restoringGraphics) return;
        MarkCustomQuality();
        SaveGraphics();
    }

    /// <summary>Guarda lo elegido como preferencia del usuario.</summary>
    private void SaveGraphics()
    {
        if (_restoringGraphics || _qualityCombo.Items.Count == 0) return;
        SceneGraphicsStore.Save(CurrentGraphicsConfig());
    }

    /// <summary>
    /// Aplica la configuración guardada, o el preset de siempre si nunca se configuró.
    /// Se aplica sobre los combos —la única fuente de lo que se corre— y con guard puesto, así que la
    /// restauración no se confunde con una decisión del usuario ni dispara un guardado.
    /// </summary>
    private void RestoreGraphics()
    {
        if (_qualityCombo.Items.Count == 0) return;   // la tarjeta todavía no se armó

        var config = SceneGraphicsStore.Load();
        _restoringGraphics = true;
        try
        {
            if (config == null)
            {
                // Sin configuración guardada: el look de SIEMPRE, el mismo punto de partida de
                // un primer arranque y el que hace comparables los informes que ya están en disco.
                SelectShadowQuality(SceneGraphicsPresets.Default.Shadows, SceneGraphicsPresets.Default.ShadowMapSize);
                SelectByTag(_renderScaleCombo, SceneGraphicsPresets.Default.RenderScalePercent);
                SelectByTag(_msaaCombo, SceneGraphicsPresets.Default.MsaaSamples);
                SelectByTag(_anisotropicCombo, SceneGraphicsPresets.Default.AnisotropicFiltering);
                SelectByTag(_shadowFilterCombo, SceneGraphicsPresets.Default.ShadowFilterLevel);
                SelectByTag(_textureQualityCombo, SceneGraphicsPresets.Default.TextureQualityLevel);
                SelectByTag(_environmentCombo, SceneGraphicsPresets.Default.Environment);
                SelectByTag(_ambientOcclusionCombo, SceneGraphicsPresets.Default.AmbientOcclusion);
                SelectByTag(_resolutionCombo, SceneGraphicsPresets.Default.Resolution);
                SelectPresetItem(SceneGraphicsPresets.Default.Id);
            }
            else
            {
                // El nivel de sombras se resuelve con el tamaño ya normalizado adentro de
                // SelectShadowQuality: una configuración escrita por otro build —o a mano— tiene que caer
                // en una opción que exista, y tiene que ser la MISMA que se va a crear en la placa.
                SelectShadowQuality(config.Shadows, config.ShadowMapSize);
                SelectByTag(_renderScaleCombo, config.RenderScalePercentValue);
                SelectByTag(_msaaCombo, config.MsaaSamplesValue);
                SelectByTag(_anisotropicCombo, config.AnisotropicFilteringValue);
                SelectByTag(_shadowFilterCombo, config.ShadowFilterLevelValue);
                SelectByTag(_textureQualityCombo, config.TextureQualityLevelValue);
                SelectByTag(_environmentCombo, config.Environment);
                SelectByTag(_ambientOcclusionCombo, config.AmbientOcclusionEnabled);
                SelectByTag(_resolutionCombo, (config.Width, config.Height));
                SelectPresetItem(config.ResolvedPresetId());
            }
            RefreshGraphicsTexts();
        }
        finally { _restoringGraphics = false; }
    }

    /// <summary>
    /// Selecciona el preset por id. Un id que ya no existe (configuración guardada por un build con
    /// otras perillas) cae a "Personalizado" en vez de mostrar el nombre de un preset que no describe
    /// lo que hay elegido.
    /// </summary>
    private void SelectPresetItem(string presetId)
    {
        foreach (var item in _qualityCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is SceneGraphicsPreset preset &&
                string.Equals(preset.Id, presetId, StringComparison.OrdinalIgnoreCase))
            {
                _qualityCombo.SelectedItem = item;
                return;
            }
        }

        // "Personalizado" es el ítem sin Tag (ver LoadGraphicsOptions).
        foreach (var item in _qualityCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is null)
            {
                _qualityCombo.SelectedItem = item;
                return;
            }
        }
    }

    /// <summary>
    /// La resolución se elige solo en modo ventana y solo con la corrida detenida: en pantalla completa
    /// la escena ocupa el monitor y lo pedido no se usa.
    /// </summary>
    private void RefreshResolutionAvailability()
    {
        bool windowed = SelectedPresentation() == PresentationMode.Windowed;
        _resolutionCombo.IsEnabled = windowed && !_running;
        _resolutionText.Text = windowed
            ? AppBridge.T("La ventana de la escena: Automática usa el tamaño que entra en el monitor y Nativa el área útil. Si lo pedido no entra, la corrida sale en la que entre y queda un aviso en el informe.")
            : AppBridge.T("En pantalla completa la escena usa la resolución del monitor y lo elegido acá no se usa.");
    }

    // =====================================================================
    // Corrida
    // =====================================================================

    private async Task StartRunAsync()
    {
        if (_running) return;

        // Verificar de nuevo al iniciar: la versión de la app pudo cambiar desde la selección.
        if (!CanRunScene(_scene))
        {
            SetStatus(AppBridge.T("Esta escena todavía está en desarrollo: por ahora solo se puede correr {0}.", AppBridge.T(SceneCatalog.Default.Name)), warning: true);
            return;
        }

        if (_apiCombo.SelectedItem is not ComboBoxItem { Tag: GraphicsApi api })
        {
            SetStatus(AppBridge.T("Elegí una API gráfica disponible."), warning: true);
            return;
        }
        var apiAvailability = BackendRegistry.Probe(api);
        if (!apiAvailability.Available)
        {
            AppBridge.LogWarning($"Benchmark: {BackendRegistry.NameOf(api)} no está disponible: {apiAvailability.Reason}");
            SetStatus(AppBridge.T("Esa API no está disponible en este equipo."), warning: true);
            return;
        }

        int durationSeconds = _durationCombo.SelectedItem is ComboBoxItem { Tag: int value } ? value : _scene.DefaultDurationSeconds;
        int adapterIndex = _adapterCombo.SelectedItem is ComboBoxItem { Tag: int index } ? index : -1;
        var presentation = SelectedPresentation();
        var resolution = SelectedResolution();

        _running = true;
        _cancellation = new CancellationTokenSource();
        SetRunningUi(true);
        SetStatus(AppBridge.T("Preparando la escena…"), warning: false);

        // El muestreo de sensores de la app tiene que estar vivo para que el HUD y el informe
        // tengan temperatura, frecuencia y potencia. Si lo arrancamos nosotros, lo apagamos.
        _startedMetrics = AppBridge.EnsureMetricsRunning();
        var fingerprint = AppBridge.BuildFingerprint();
        var token = _cancellation.Token;

        var request = new SceneHost.RunRequest
        {
            Api = api,
            Scene = _scene,
            Presentation = presentation,
            DurationSeconds = durationSeconds,
            WarmupSeconds = _scene.WarmupSeconds,
            // Sin sincronización vertical: la página no la ofrece porque un benchmark mide el techo del
            // equipo, no el refresco de la pantalla (con vsync, el FPS topea en la frecuencia del monitor
            // y lo que se mide es cuándo puede dibujar la pantalla, no cuánto da la placa). La perilla
            // sigue en el host porque el probador headless la usa para capturar frames completos.
            VSync = false,
            Graphics = CurrentGraphicsOptions(),
            GraphicsPreset = CurrentGraphicsPresetLabel(),
            WindowWidth = resolution.Width,
            WindowHeight = resolution.Height,
            ShowWindow = true,
            // La versión sale del componente (BenchmarkComponent), que es su única fuente:
            // escribirla a mano acá dejaba el informe con la versión vieja tras cada bump.
            ComponentVersion = new BenchmarkComponent().Version,
            AppVersion = AppBridge.AppVersion,
            SensorProvider = AppBridge.ReadSensors,
            ParkingProvider = AppBridge.ReadCoreParking,
            Fingerprint = fingerprint
        };

        AppBridge.LogInfo(
            $"Benchmark: iniciando corrida — escena={request.Scene.Id}, API={BackendRegistry.NameOf(request.Api)}, " +
            $"duración={request.DurationSeconds} s, presentación={request.Presentation}, ventana={request.WindowWidth}x{request.WindowHeight}.");

        try
        {
            // Assets de la escena (README cinematográfico §7): si el set no está en disco —o quedó
            // viejo y el catálogo publica un pack nuevo— se baja ANTES de preparar la escena. Es lo
            // que hace que una instalación limpia corra la escena por defecto en vez de morir con
            // "no encontré el modelo", y que las texturas nuevas lleguen a quien ya tenía el set.
            if (!string.IsNullOrEmpty(request.Scene.AssetSet) && BenchmarkAssetPacks.NeedsRefresh(request.Scene.AssetSet))
            {
                SetStatus(AppBridge.T("Descargando los assets de la escena…"), warning: false);
                var pack = await BenchmarkAssetPacks
                    .EnsureAsync(request.Scene.AssetSet, null, token)
                    .ConfigureAwait(true);
                if (!pack.Success)
                {
                    AppBridge.LogWarning(
                        $"Benchmark: no se pudieron preparar los assets de '{request.Scene.AssetSet}': " +
                        (pack.Offline ? "sin conexión a internet." : pack.Detail));
                    // Sin red no se muestra el detalle técnico de la excepción: el usuario necesita
                    // saber qué hacer, no el nombre del socket. Cualquier otro fallo sí lo conserva
                    // (hash que no coincide, pack no publicado, tamaño cambiado).
                    SetStatus(pack.Offline
                        ? AppBridge.T("No se pudieron preparar los assets de la escena: no hay conexión a internet. Revisá tu conexión e intentá de nuevo.")
                        : AppBridge.T("No se pudieron preparar los assets de la escena: {0}", pack.Detail),
                        warning: true);
                    return;
                }
                SetStatus(AppBridge.T("Preparando la escena…"), warning: false);
            }

            token.ThrowIfCancellationRequested();
            if (!CanRunScene(request.Scene))
            {
                SetStatus(AppBridge.T("Esta escena todavía está en desarrollo: por ahora solo se puede correr {0}.", AppBridge.T(SceneCatalog.Default.Name)), warning: true);
                return;
            }

            var result = await Task.Run(() => SceneHost.Run(request, null, token), token).ConfigureAwait(true);
            _lastReport = result;
            AppBridge.LogInfo(
                $"Benchmark: corrida {(result.Completed ? "completada" : "cortada")} — escena={result.SceneId}, API={result.Backend}, " +
                $"FPS promedio={result.Stats.AverageFps:F1}, 1% low={result.Stats.Low1Fps:F1}" +
                (result.Completed ? "" : $", motivo={result.AbortReason}") + ".");
            // Autoguardado: el informe va al disco apenas termina la corrida (también si se cortó),
            // sin esperar a que el usuario toque nada.
            EnsureReportSaved(result);
            BuildReport(result);
            _setReportCardExpanded?.Invoke(true);   // el informe es la novedad: la card se abre sola
            SetStatus(result.Completed
                    ? AppBridge.T("Corrida completa: el informe quedó guardado en la carpeta de informes.")
                    : AppBridge.T("Corrida cortada: {0}", result.AbortReason ?? ""),
                warning: !result.Completed);
        }
        catch (OperationCanceledException)
        {
            AppBridge.LogInfo("Benchmark: corrida cancelada por el usuario.");
            SetStatus(AppBridge.T("Corrida cancelada."), warning: true);
        }
        catch (Exception ex)
        {
            AppBridge.LogError($"Benchmark: falló la corrida — escena={_scene.Id}, API={BackendRegistry.NameOf(api)}.", ex);
            // Sin acumular: acá se cuenta qué falló exactamente, no un "error inesperado".
            SetStatus(AppBridge.T("No se pudo correr la escena: {0}", ex.Message), warning: true);
        }
        finally
        {
            _running = false;
            _cancellation?.Dispose();
            _cancellation = null;
            SetRunningUi(false);
            RefreshSceneAvailability();
            if (_startedMetrics) AppBridge.StopMetricsIfWeStarted();
            _startedMetrics = false;
            RefreshHistory();
        }
    }

    private PresentationMode SelectedPresentation() =>
        _presentationCombo.SelectedItem is ComboBoxItem { Tag: PresentationMode mode }
            ? mode
            : PresentationMode.Windowed;

    /// <summary>
    /// Nivel de sombras elegido. Cae al nivel de siempre solo si la tarjeta todavía no se armó: el combo
    /// nunca queda sin selección (se elige un nivel al construirlo y al restaurar la escena).
    /// </summary>
    private SceneShadowQuality SelectedShadowQuality() =>
        _shadowsCombo.SelectedItem is ComboBoxItem { Tag: SceneShadowQuality level } ? level : SceneShadowQuality.Default;

    private bool SelectedShadows() => SelectedShadowQuality().Shadows;

    private int SelectedShadowMapSize() => SelectedShadowQuality().ShadowMapSize;

    private bool SelectedEnvironment() =>
        _environmentCombo.SelectedItem is ComboBoxItem { Tag: bool environment } && environment;

    private bool SelectedAmbientOcclusion() =>
        _ambientOcclusionCombo.SelectedItem is ComboBoxItem { Tag: bool ambientOcclusion } && ambientOcclusion;

    private static int SelectedInt(ComboBox combo, int fallback) =>
        combo.SelectedItem is ComboBoxItem { Tag: int value } ? value : fallback;

    private int SelectedRenderScale() => SceneRenderScale.Normalize(SelectedInt(_renderScaleCombo, 100));
    private int SelectedMsaa() => SceneMsaaQuality.Normalize(SelectedInt(_msaaCombo, 8));
    private int SelectedAnisotropic() => SceneAnisotropicQuality.Normalize(SelectedInt(_anisotropicCombo, 1));
    private int SelectedShadowFilterLevel() => SceneShadowFilterQuality.Normalize(SelectedInt(_shadowFilterCombo, 1));
    private int SelectedTextureQuality() => SceneTextureQuality.Normalize(SelectedInt(_textureQualityCombo, 2));

    /// <summary>
    /// Tamaño pedido para la ventana: "automática" viaja como 0 (el host elige el que entra en el
    /// monitor) y "nativa" se resuelve acá con el área útil del monitor donde está el cursor, que es
    /// el monitor donde va a aparecer la ventana.
    /// </summary>
    private (int Width, int Height) SelectedResolution()
    {
        if (_resolutionCombo.SelectedItem is not ComboBoxItem { Tag: (int width, int height) }) return (0, 0);
        if (width == 0) return (0, 0);
        if (width < 0) return Win32Window.WorkAreaUnderCursor();
        return (width, height);
    }

    private void SetRunningUi(bool running)
    {
        _startButton.IsEnabled = !running;
        _stopButton.IsEnabled = running;
        _apiCombo.IsEnabled = !running;
        _sceneCombo.IsEnabled = !running;
        _adapterCombo.IsEnabled = !running;
        _presentationCombo.IsEnabled = !running;
        _durationCombo.IsEnabled = !running;
        _shadowsCombo.IsEnabled = !running;
        _qualityCombo.IsEnabled = !running;
        _renderScaleCombo.IsEnabled = !running;
        _msaaCombo.IsEnabled = !running;
        _anisotropicCombo.IsEnabled = !running;
        _shadowFilterCombo.IsEnabled = !running;
        _textureQualityCombo.IsEnabled = !running;
        _environmentCombo.IsEnabled = !running;
        _ambientOcclusionCombo.IsEnabled = !running;
        RefreshGraphicsTexts();
    }

    private void SetStatus(string text, bool warning)
    {
        _statusText.Text = text;
        _statusText.Foreground = warning ? AppBridge.Brush("WarningBrush") : AppBridge.Brush("TextFillColorSecondaryBrush");
    }

    // =====================================================================
    // Informe
    // =====================================================================

    private void BuildReport(BenchmarkReport report)
    {
        // Al terminar la corrida el informe queda en disco para poder compararlo después. Solo la
        // PRIMERA vez: esto también se llama al cambiar de idioma (para retraducir los rótulos) y
        // guardar de nuevo dejaba un informe duplicado por cada cambio de idioma.
        EnsureReportSaved(report);

        _copyButton.IsEnabled = true;
        _deleteButton.IsEnabled = true;
        if (_reportPanel.Tag is TextBlock empty) empty.Visibility = Visibility.Collapsed;

        var stats = report.Stats;
        _reportPanel.Children.Clear();

        if (!stats.HasData)
        {
            _reportPanel.Children.Add(Text(AppBridge.T("La corrida no dejó frames medidos.")));
            return;
        }

        // La escena y la presentación se guardan en español (texto fuente) y se traducen acá:
        // el mismo informe se puede volver a leer con otro idioma activo.
        string presentation = string.IsNullOrWhiteSpace(report.Presentation) ? "" : AppBridge.T(report.Presentation);
        AddReportRow("Escena", $"{AppBridge.T(report.SceneName)} · {report.Backend} · {report.Width}×{report.Height} · {presentation}");
        // La configuración gráfica va en su propio renglón: es lo que hace que dos informes se puedan
        // comparar entre sí (misma API, misma escena, mismo tamaño, mismos ajustes).
        // La sincronización vertical se nombra SOLO si se usó: la página no la ofrece —un benchmark se
        // corre sin vsync— y un renglón que dijera siempre "sin sincronización vertical" sería ruido. La
        // enciende únicamente el probador headless, y ahí sí importa que el informe lo deje anotado.
        AddReportRow("Gráficos", GraphicsText(report));
        // El preset va en su propio renglón, cuando existe: es lo que deja ver de un vistazo si dos
        // corridas se configuraron igual. Un informe guardado antes de que existiera el dato no inventa
        // un preset (el detalle de las perillas está igual en el renglón de arriba).
        if (!string.IsNullOrWhiteSpace(report.GraphicsPreset))
            AddReportRow("Preset gráfico", AppBridge.T(report.GraphicsPreset));
        AddReportRow("Adaptador", string.IsNullOrWhiteSpace(report.AdapterDetail) ? report.AdapterName : $"{report.AdapterName} ({report.AdapterDetail})");
        AddReportRow("Frames medidos", AppBridge.T("{0} en {1:F2} s", stats.Frames, stats.DurationSeconds));
        AddReportRow("Duración", AppBridge.T("{0:F2} s medidos de {1} pedidos", stats.DurationSeconds, report.DurationSeconds));
        // El calentamiento se dice EXPLÍCITAMENTE: es la parte de la corrida que no entra en los
        // números (compilado de shaders, subida de geometría y constantes, primer uso de las caches
        // del driver). Sin este renglón el informe no se puede auditar: no hay forma de saber si
        // "2,30 ms de mediana" incluye la carga o no.
        AddReportRow("Calentamiento", WarmupText(report));
        AddReportRow("FPS promedio", $"{stats.AverageFps:F1}");
        AddReportRow("FPS mediana", $"{stats.MedianFps:F1}");
        AddReportRow("FPS máximo / mínimo", $"{stats.MaxFps:F1} / {stats.MinFps:F1}");
        AddReportRow("1% low / 0.1% low", $"{stats.Low1Fps:F1} / {stats.Low01Fps:F1} FPS");
        AddReportRow("Frame mediana / p99 / peor", $"{stats.MedianFrameMs:F3} / {stats.P99FrameMs:F3} / {stats.WorstFrameMs:F3} ms");
        AddReportRow("Frame peor en el segundo", $"{stats.WorstFrameAtSeconds:F2} s");
        AddReportRow("Hitches", AppBridge.T("{0} (umbral {1:F2} ms) · {2:F1} por minuto", stats.Hitches, stats.HitchThresholdMs, stats.HitchesPerMinute));
        AddReportRow("Fuera de presupuesto", AppBridge.T("{0:F2} % sobre {1:F2} ms", stats.OutOfBudgetPercent, stats.BudgetMs));
        AddReportRow("Inicio → final", AppBridge.T("{0:F0} → {1:F0} FPS ({2:+0.0;-0.0;0.0} %)", stats.StartFps, stats.EndFps, stats.DecayPercent));
        // Sin muestras de GPU no hay número: 0,000 ms / 0 % se leería como "la placa no trabajó".
        AddReportRow("GPU por frame", stats.GpuSamples > 0
            ? AppBridge.T("mediana {0:F3} ms · p99 {1:F3} ms · ocupada {2:F1} %", stats.GpuMedianMs, stats.GpuP99Ms, stats.GpuBusyPercent)
            : AppBridge.T("sin datos: el driver no devolvió tiempos de GPU en esta corrida"));
        AddReportRow("CPU por frame (envío)", AppBridge.T("mediana {0:F3} ms · p99 {1:F3} ms", stats.CpuMedianMs, stats.CpuP99Ms));
        AddReportRow("Entrega del frame", AppBridge.T("mediana {0:F3} ms · p99 {1:F3} ms", stats.PresentMedianMs, stats.PresentP99Ms));
        if (stats.QueueWaitMedianMs > 0)
        {
            AddReportRow("Espera de la cola de la GPU", AppBridge.T("mediana {0:F3} ms · promedio {1:F3} ms", stats.QueueWaitMedianMs, stats.QueueWaitAverageMs));
        }
        AddReportRow("Límite detectado", AppBridge.T(stats.LimitingFactor));

        var sensors = report.Sensors;
        if (sensors.HasData)
        {
            AddReportRow("GPU (sensores)", AppBridge.T("uso {0:F0} % · temp {1:F0} °C (máx {2:F0}) · {3:F0} MHz · {4:F0} W", 
                sensors.GpuUsageAveragePercent, sensors.GpuTemperatureAverageCelsius, sensors.GpuTemperatureMaxCelsius,
                sensors.GpuClockAverageMHz, sensors.GpuWattsAverage));
            if (sensors.VramUsedMaxMb > 0)
                AddReportRow("VRAM", AppBridge.T("máx {0:F0} MB de {1:F0} MB", sensors.VramUsedMaxMb, sensors.VramTotalMb));
            AddReportRow("CPU (sensores)", AppBridge.T("uso {0:F0} % · temp {1:F0} °C (máx {2:F0}) · {3:F0} MHz", 
                sensors.CpuUsageAveragePercent, sensors.CpuTemperatureAverageCelsius, sensors.CpuTemperatureMaxCelsius, sensors.CpuClockAverageMHz));
            if (sensors.RamUsedMaxMb > 0)
                AddReportRow("RAM", AppBridge.T("máx {0:F1} GB de {1:F1} GB", sensors.RamUsedMaxMb / 1024.0, sensors.RamTotalMb / 1024.0));
        }
        else
        {
            AddReportRow("Sensores", AppBridge.T("sin datos: no se pudieron leer los sensores del equipo en esta corrida"));
        }

        // Core parking: solo se muestra si esta corrida lo buscó (los informes viejos no lo tienen).
        if (report.CoreParking != null && report.CoreParking.Checked)
        {
            AddReportRow("Core parking", ParkingText(report), warning: report.CoreParking.Detected);
        }

        _warningsPanel.Children.Clear();
        if (report.Warnings.Count > 0)
        {
            var warningsTitle = Text(AppBridge.T("A tener en cuenta"));
            warningsTitle.FontWeight = FontWeights.SemiBold;
            _warningsPanel.Children.Add(warningsTitle);
            foreach (var warning in report.Warnings)
            {
                var line = Text("· " + AppBridge.T(warning.Template, warning.Args));
                line.Foreground = AppBridge.Brush("WarningBrush");
                _warningsPanel.Children.Add(line);
            }
        }

        if (report.System.Count > 0)
        {
            var fingerprintTitle = Text(AppBridge.T("Huella del equipo (así se comparan dos informes)"));
            fingerprintTitle.FontWeight = FontWeights.SemiBold;
            fingerprintTitle.Margin = new Thickness(0, 8, 0, 0);
            _warningsPanel.Children.Add(fingerprintTitle);
            foreach (var pair in report.System)
            {
                // La clave del informe es un id estable: el rótulo se resuelve y se traduce acá.
                var line = Text($"{AppBridge.T(AppBridge.FingerprintLabel(pair.Key))}: {pair.Value}");
                line.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
                _warningsPanel.Children.Add(line);
            }
        }
    }

    /// <summary>
    /// Texto del calentamiento descartado. Un informe guardado antes de que existiera el dato cae
    /// al calentamiento pedido por la escena y va sin conteo de frames.
    /// </summary>
    private static string WarmupText(BenchmarkReport report)
    {
        double seconds = report.WarmupElapsedSeconds > 0 ? report.WarmupElapsedSeconds : report.WarmupSeconds;
        return report.WarmupFrames > 0
            ? AppBridge.T("{0:F1} s y {1} frames fuera de los números (compilado de shaders, subida de geometría y caches del driver)", seconds, report.WarmupFrames)
            : AppBridge.T("{0:F1} s fuera de los números (compilado de shaders, subida de geometría y caches del driver)", seconds);
    }

    private void AddReportRow(string labelKey, string value, bool warning = false)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_style.LabelColumnWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Text(AppBridge.T(labelKey));
        label.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        var valueText = Text(value);
        valueText.IsTextSelectionEnabled = true;
        if (warning) valueText.Foreground = AppBridge.Brush("WarningBrush");
        Grid.SetColumn(label, 0);
        Grid.SetColumn(valueText, 1);
        grid.Children.Add(label);
        grid.Children.Add(valueText);
        _reportPanel.Children.Add(grid);
    }

    /// <summary>Resumen de la configuración gráfica de un informe, igual en el resultado y en la comparación.</summary>
    private static string GraphicsText(BenchmarkReport report) => AppBridge.T(
        "{0} · {1} · {2} · escala {3} % · MSAA {4} · AF {5} · filtro de sombras {6} · texturas {7}{8}",
        report.Shadows ? AppBridge.T("sombras {0}²", report.ShadowMapSize) : AppBridge.T("sin sombras"),
        report.Environment ? AppBridge.T("entorno HDRI") : AppBridge.T("cielo procedural"),
        report.AmbientOcclusion ? AppBridge.T("oclusión ambiental") : AppBridge.T("sin oclusión ambiental"),
        report.RenderScalePercent,
        report.MsaaSamples <= 1 ? AppBridge.T("desactivado") : AppBridge.T("{0}x", report.MsaaSamples),
        report.AnisotropicFiltering <= 1 ? AppBridge.T("desactivado") : AppBridge.T("{0}x", report.AnisotropicFiltering),
        AppBridge.T(SceneShadowFilterQuality.From(report.ShadowFilterLevel).LabelKey),
        AppBridge.T(SceneTextureQuality.From(report.TextureQualityLevel).LabelKey),
        report.VSync ? AppBridge.T(" · con sincronización vertical") : "");

    /// <summary>Guarda el informe una sola vez (si ya tiene archivo, no hace nada) y recorta el historial.</summary>
    private static void EnsureReportSaved(BenchmarkReport report)
    {
        if (!string.IsNullOrEmpty(report.FileName)) return;
        try
        {
            report.Save();
            BenchmarkStore.Trim();
        }
        catch (Exception ex)
        {
            // Si no se pudo guardar, el informe igual está en pantalla, pero queda anotado.
            AppBridge.LogWarning($"Benchmark: no se pudo guardar el informe: {ex.Message}");
        }
    }

    /// <summary>Texto de core parking para el resultado y la comparación.</summary>
    private static string ParkingText(BenchmarkReport report)
    {
        var parking = report.CoreParking;
        if (parking == null || !parking.Checked)
            return AppBridge.T("sin datos en este informe (corrida anterior a la detección)");
        if (!parking.Available || parking.Samples == 0)
            return AppBridge.T("sin datos: no se pudo leer el estado de parking de los núcleos");
        if (parking.Detected)
            return AppBridge.T("detectado: hasta {0} de {1} procesadores lógicos estacionados · promedio {2:F1} · en {3:F0} % de las muestras",
                parking.MaxParked, parking.LogicalProcessors, parking.AverageParked, parking.ParkedSamplesPercent);
        return AppBridge.T("no detectado: los {0} procesadores lógicos estuvieron activos", parking.LogicalProcessors);
    }

    private TextBlock Text(string text) => new() { FontSize = _style.BodySize, TextWrapping = TextWrapping.Wrap, Text = text };

    private void CopyReport()
    {
        if (_lastReport == null) return;
        try
        {
            var package = new DataPackage();
            package.SetText(_lastReport.ToJson());
            Clipboard.SetContent(package);
            SetStatus(AppBridge.T("Informe copiado al portapapeles (JSON)."), warning: false);
        }
        catch (Exception ex)
        {
            AppBridge.LogWarning($"Benchmark: no se pudo copiar el informe al portapapeles: {ex.Message}");
            SetStatus(AppBridge.T("No se pudo copiar el informe: {0}", ex.Message), warning: true);
        }
    }

    private void OpenReportsFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(BenchmarkStore.Folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{BenchmarkStore.Folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppBridge.LogWarning($"Benchmark: no se pudo abrir la carpeta de informes: {ex.Message}");
        }
    }

    /// <summary>
    /// Borra el informe que está en pantalla: el archivo en disco Y lo que se ve, porque dejar la
    /// tabla llena con números de un informe que ya no existe es peor que no tener informe.
    /// </summary>
    private void DeleteReport()
    {
        if (_lastReport == null) return;

        string? failure = null;
        try
        {
            // El nombre lo puso Save(): si está vacío, el informe nunca llegó al disco y solo hay
            // que sacarlo de la pantalla.
            if (!string.IsNullOrWhiteSpace(_lastReport.FileName))
            {
                string path = System.IO.Path.Combine(BenchmarkStore.Folder, _lastReport.FileName);
                if (!BenchmarkStore.Delete(path)) failure = path;
            }
        }
        catch (Exception ex) { failure = ex.Message; }
        if (failure != null)
            AppBridge.LogWarning($"Benchmark: no se pudo borrar el informe: {failure}");

        ClearReport();
        RefreshHistory();
        SetStatus(failure == null
                ? AppBridge.T("Informe borrado.")
                : AppBridge.T("No se pudo borrar el informe: {0}", failure),
            warning: failure != null);
    }

    /// <summary>Saca el informe de la pantalla y vuelve a mostrar el cartel de "todavía no corriste".</summary>
    private void ClearReport()
    {
        _lastReport = null;
        _reportPanel.Children.Clear();
        _warningsPanel.Children.Clear();
        _copyButton.IsEnabled = false;
        _deleteButton.IsEnabled = false;
        if (_reportPanel.Tag is TextBlock empty) empty.Visibility = Visibility.Visible;
    }

    /// <summary>Borra TODO el historial guardado. Pide confirmación: no se puede deshacer.</summary>
    private async Task DeleteAllReportsAsync()
    {
        // Sin raíz visual (la página no está en el árbol todavía) no hay diálogo posible.
        if (XamlRoot == null) return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = AppBridge.T("¿Borrar los informes guardados?"),
            Content = AppBridge.T("Esto borra del disco todos los informes guardados y no se puede deshacer."),
            PrimaryButtonText = AppBridge.T("Borrar"),
            CloseButtonText = AppBridge.T("Cancelar"),
            // El cierre es la opción por defecto a propósito: borrar tiene que ser una decisión.
            DefaultButton = ContentDialogButton.Close
        };

        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        catch (Exception ex)
        {
            AppBridge.LogWarning($"Benchmark: no se pudo abrir la confirmación de borrado: {ex.Message}");
            SetStatus(AppBridge.T("No se pudo abrir la confirmación: {0}", ex.Message), warning: true);
            return;
        }
        if (result != ContentDialogResult.Primary) return;

        int deleted = BenchmarkStore.DeleteAll();
        AppBridge.LogInfo($"Benchmark: {deleted} informes guardados eliminados por el usuario.");
        ClearReport();
        RefreshHistory();
        SetStatus(AppBridge.T("Se borraron {0} informes guardados.", deleted), warning: false);
    }

    // =====================================================================
    // Sensores y historial
    // =====================================================================

    private void RefreshHistory()
    {
        _historyPanel.Children.Clear();
        _comparePanel.Children.Clear();
        _comparePanel.Visibility = Visibility.Collapsed;
        _compareStatus.Visibility = Visibility.Collapsed;
        _compareStatus.Text = "";

        var files = BenchmarkStore.ListRecent(20);
        _clearHistoryButton.IsEnabled = files.Count > 0;

        // Lo que ya no está en disco no puede seguir marcado para comparar.
        _compareSelection.RemoveWhere(path => !files.Contains(path, StringComparer.OrdinalIgnoreCase));
        _compareButton.Content = AppBridge.T("Comparar seleccionadas ({0})", _compareSelection.Count);
        _compareButton.IsEnabled = _compareSelection.Count >= 2;
        _compareClearButton.Content = AppBridge.T("Quitar selección");
        _compareClearButton.IsEnabled = _compareSelection.Count > 0;

        if (files.Count == 0)
        {
            var empty = Text(AppBridge.T("No hay informes guardados todavía."));
            empty.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
            _historyPanel.Children.Add(empty);
            return;
        }

        foreach (var file in files)
        {
            var report = BenchmarkStore.Load(file);
            if (report == null) continue;
            _historyPanel.Children.Add(BuildHistoryRow(file, report));
        }

        // Si ya había corridas marcadas, la tabla se vuelve a armar con lo que sigue en disco.
        if (_compareSelection.Count >= 2) BuildCompare();
    }

    /// <summary>
    /// Una corrida guardada: casilla para comparar, resumen, y los botones para verla en el
    /// resultado o borrarla del disco. Los botones no usan el pincel de acento: son acciones
    /// secundarias y siguen el estilo del diseño actual.
    /// </summary>
    private Grid BuildHistoryRow(string path, BenchmarkReport report)
    {
        var stats = report.Stats;
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            IsChecked = _compareSelection.Contains(path),
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(check, AppBridge.T("Marcar para comparar"));
        check.Checked += (_, _) => { _compareSelection.Add(path); UpdateCompareUi(); };
        check.Unchecked += (_, _) => { _compareSelection.Remove(path); UpdateCompareUi(); };

        string summary = AppBridge.T("{0} · {1} · {2} · {3:F0} FPS mediana · GPU {4:F2} ms · {5}",
            report.Timestamp.ToString("dd/MM HH:mm"),
            AppBridge.T(report.SceneName),
            report.Backend,
            stats.MedianFps,
            stats.GpuMedianMs,
            report.Completed ? AppBridge.T("completa") : AppBridge.T("cortada"));
        if (report.CoreParking != null && report.CoreParking.Detected)
            summary += " · " + AppBridge.T("core parking detectado ({0}/{1})", report.CoreParking.MaxParked, report.CoreParking.LogicalProcessors);
        var line = Text(summary);
        line.Foreground = AppBridge.Brush("TextFillColorSecondaryBrush");
        line.VerticalAlignment = VerticalAlignment.Center;

        var view = HistoryButton("Ver");
        view.Click += (_, _) => ViewSavedReport(path);
        var delete = HistoryButton("Borrar");
        delete.Click += (_, _) => DeleteSavedReport(path);

        Grid.SetColumn(check, 0);
        Grid.SetColumn(line, 1);
        Grid.SetColumn(view, 2);
        Grid.SetColumn(delete, 3);
        grid.Children.Add(check);
        grid.Children.Add(line);
        grid.Children.Add(view);
        grid.Children.Add(delete);
        return grid;
    }

    private Button HistoryButton(string labelKey)
    {
        var button = new Button
        {
            Content = AppBridge.T(labelKey),
            CornerRadius = new CornerRadius(_style.ControlRadius),
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = _style.BodySize,
            VerticalAlignment = VerticalAlignment.Center
        };
        return button;
    }

    /// <summary>Muestra en el resultado una corrida guardada (sin volver a guardarla).</summary>
    private void ViewSavedReport(string path)
    {
        var report = BenchmarkStore.Load(path);
        if (report == null)
        {
            AppBridge.LogWarning($"Benchmark: no se pudo leer el informe guardado '{System.IO.Path.GetFileName(path)}'.");
            SetStatus(AppBridge.T("No se pudo leer el informe guardado."), warning: true);
            return;
        }
        _lastReport = report;
        BuildReport(report);
        _setReportCardExpanded?.Invoke(true);   // "Ver" tiene que mostrarlo: abre la card del resultado
        SetStatus(AppBridge.T("Mostrando un informe guardado del {0}.", report.Timestamp.ToString("dd/MM/yyyy HH:mm")), warning: false);
    }

    /// <summary>Borra una corrida guardada del disco y refresca el historial.</summary>
    private void DeleteSavedReport(string path)
    {
        bool ok = BenchmarkStore.Delete(path);
        if (ok)
        {
            _compareSelection.Remove(path);
            if (_lastReport != null && string.Equals(_lastReport.FileName, System.IO.Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
                ClearReport();
        }
        if (!ok)
            AppBridge.LogWarning($"Benchmark: no se pudo borrar el informe guardado '{System.IO.Path.GetFileName(path)}'.");
        RefreshHistory();
        SetStatus(ok ? AppBridge.T("Informe borrado.") : AppBridge.T("No se pudo borrar el informe."), warning: !ok);
    }

    private void UpdateCompareUi()
    {
        _compareButton.Content = AppBridge.T("Comparar seleccionadas ({0})", _compareSelection.Count);
        _compareButton.IsEnabled = _compareSelection.Count >= 2;
        _compareClearButton.IsEnabled = _compareSelection.Count > 0;
        if (_compareSelection.Count >= 2)
        {
            BuildCompare();
        }
        else
        {
            _comparePanel.Children.Clear();
            _comparePanel.Visibility = Visibility.Collapsed;
            _compareStatus.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Compara las corridas marcadas en una tabla: una columna por corrida y un renglón por
    /// métrica. Si difieren en escena, API o configuración, lo dice arriba en vez de esconderlo:
    /// dos corridas con distinta configuración no describen la misma escena.
    /// </summary>
    private void BuildCompare()
    {
        var reports = new List<BenchmarkReport>();
        foreach (var file in BenchmarkStore.ListRecent(20))
        {
            if (!_compareSelection.Contains(file)) continue;
            var report = BenchmarkStore.Load(file);
            if (report != null) reports.Add(report);
        }

        _comparePanel.Children.Clear();
        if (reports.Count < 2)
        {
            _comparePanel.Visibility = Visibility.Collapsed;
            _compareStatus.Visibility = Visibility.Collapsed;
            return;
        }

        string? mismatch = ComparableMismatch(reports);
        // El estado comparable vive en la insignia de la card; el texto de detalle solo
        // aparece cuando las corridas no son comparables del todo.
        _compareStatus.Text = mismatch == null
            ? ""
            : AppBridge.T("No son comparables del todo: difieren en {0}.", mismatch);
        _compareStatus.Foreground = AppBridge.Brush("WarningBrush");
        _compareStatus.Visibility = mismatch == null ? Visibility.Collapsed : Visibility.Visible;
        _comparePanel.Visibility = Visibility.Visible;

        var muted = AppBridge.Brush("TextFillColorSecondaryBrush");
        var line = AppBridge.Brush("CardBorderBrush");
        var statusBrush = AppBridge.Brush(mismatch == null ? "SuccessBrush" : "WarningBrush");
        var statusFill = AppBridge.Brush(mismatch == null ? "SuccessTintBrush" : "WarningTintBrush");

        var card = new Border
        {
            Background = AppBridge.Brush("CardBackgroundBrush"),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(_style.CardRadius),
            Padding = new Thickness(18)
        };
        var content = new StackPanel { Spacing = 12 };
        card.Child = content;

        var heading = new Grid { ColumnSpacing = 12 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titles = new StackPanel { Spacing = 3 };
        var title = Text(AppBridge.T("Comparación de corridas"));
        title.FontSize = _style.SectionTitleSize;
        title.FontWeight = FontWeights.SemiBold;
        titles.Children.Add(title);
        var subtitle = Text($"{AppBridge.T(reports[0].SceneName)} · {reports[0].Backend} · {reports[0].Width}×{reports[0].Height}");
        subtitle.FontSize = Math.Max(10, _style.BodySize - 1);
        subtitle.Foreground = muted;
        titles.Children.Add(subtitle);
        heading.Children.Add(titles);

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        statusRow.Children.Add(new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            Background = statusBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        var statusText = Text(AppBridge.T(mismatch == null ? "Comparables" : "No comparables"));
        statusText.FontSize = Math.Max(10, _style.BodySize - 1);
        statusText.FontWeight = FontWeights.SemiBold;
        statusText.Foreground = statusBrush;
        statusRow.Children.Add(statusText);
        var statusBadge = new Border
        {
            Background = statusFill,
            BorderBrush = statusBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(_style.ControlRadius),
            Padding = new Thickness(9, 5, 9, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = statusRow
        };
        Grid.SetColumn(statusBadge, 1);
        heading.Children.Add(statusBadge);
        content.Children.Add(heading);

        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 0 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_style.LabelColumnWidth) });
        for (int i = 0; i < reports.Count; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Encabezado: una columna por corrida con la fecha y el estado, como en un parte.
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var headerLine = new Border { BorderBrush = line, BorderThickness = new Thickness(0, 0, 0, 1) };
        Grid.SetRow(headerLine, 0);
        Grid.SetColumnSpan(headerLine, reports.Count + 1);
        grid.Children.Add(headerLine);

        var metricHeader = Text(AppBridge.T("Métrica"));
        metricHeader.Margin = new Thickness(10, 6, 10, 10);
        metricHeader.Foreground = muted;
        metricHeader.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetRow(metricHeader, 0);
        Grid.SetColumn(metricHeader, 0);
        grid.Children.Add(metricHeader);

        for (int i = 0; i < reports.Count; i++)
        {
            var head = new StackPanel { Spacing = 1, Margin = new Thickness(10, 6, 10, 10) };
            var date = Text(reports[i].Timestamp.ToString("dd/MM · HH:mm"));
            date.FontWeight = FontWeights.SemiBold;
            date.TextAlignment = TextAlignment.Right;
            head.Children.Add(date);
            var state = Text(AppBridge.T(reports[i].Completed ? "completa" : "cortada"));
            state.FontSize = Math.Max(10, _style.BodySize - 2);
            state.Foreground = muted;
            state.TextAlignment = TextAlignment.Right;
            head.Children.Add(state);
            Grid.SetRow(head, 0);
            Grid.SetColumn(head, i + 1);
            grid.Children.Add(head);
        }

        int row = 1;

        void AddRow(
            string labelKey,
            Func<BenchmarkReport, string> value,
            Func<BenchmarkReport, double?>? metric = null,
            bool lowerIsBetter = false,
            string deltaFormat = "+0.0;-0.0;0.0",
            Func<BenchmarkReport, Brush?>? valueBrush = null,
            bool lastRow = false)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var stripe = new Border
            {
                Background = row % 2 == 0 ? AppBridge.Brush("CardBackgroundFillColorSecondaryBrush") : null,
                BorderBrush = line,
                BorderThickness = new Thickness(0, 0, 0, lastRow ? 0 : 1)
            };
            Grid.SetRow(stripe, row);
            Grid.SetColumnSpan(stripe, reports.Count + 1);
            grid.Children.Add(stripe);

            var label = Text(AppBridge.T(labelKey));
            label.Margin = new Thickness(10, 7, 10, 7);
            label.Foreground = muted;
            label.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(label, row);
            Grid.SetColumn(label, 0);
            grid.Children.Add(label);

            double? baseline = metric?.Invoke(reports[0]);
            for (int i = 0; i < reports.Count; i++)
            {
                var customBrush = valueBrush?.Invoke(reports[i]);
                double? metricValue = metric?.Invoke(reports[i]);
                if (metric != null && metricValue.HasValue)
                {
                    // La diferencia numérica se mide contra la primera corrida marcada y se
                    // muestra como píldora: verde si mejora, roja si empeora.
                    var cellPanel = new StackPanel { Spacing = 3, Margin = new Thickness(10, 7, 10, 7) };
                    var valueText = Text(value(reports[i]));
                    valueText.FontWeight = FontWeights.SemiBold;
                    valueText.TextAlignment = TextAlignment.Right;
                    valueText.IsTextSelectionEnabled = true;
                    if (customBrush != null) valueText.Foreground = customBrush;
                    cellPanel.Children.Add(valueText);

                    if (i > 0 && baseline.HasValue)
                    {
                        double delta = metricValue.Value - baseline.Value;
                        bool good = delta > 0 != lowerIsBetter;
                        var chipBrush = delta == 0
                            ? muted
                            : AppBridge.Brush(good ? "SuccessBrush" : "ErrorBrush");
                        var chipFill = delta == 0
                            ? AppBridge.Brush("CardBackgroundFillColorSecondaryBrush")
                            : AppBridge.Brush(good ? "SuccessTintBrush" : "ErrorTintBrush");
                        string number = AppBridge.T("{0:" + deltaFormat + "}", delta);
                        string text = delta > 0 ? "▲ " + number : delta < 0 ? "▼ " + number : number;
                        cellPanel.Children.Add(new Border
                        {
                            Background = chipFill,
                            BorderBrush = chipBrush,
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(10),
                            Padding = new Thickness(7, 2, 7, 2),
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Child = new TextBlock
                            {
                                Text = text,
                                FontSize = Math.Max(10, _style.BodySize - 1),
                                FontWeight = FontWeights.SemiBold,
                                Foreground = chipBrush,
                                TextWrapping = TextWrapping.NoWrap
                            }
                        });
                    }

                    Grid.SetRow(cellPanel, row);
                    Grid.SetColumn(cellPanel, i + 1);
                    grid.Children.Add(cellPanel);
                }
                else
                {
                    var cell = Text(value(reports[i]));
                    cell.Margin = new Thickness(10, 7, 10, 7);
                    cell.TextAlignment = TextAlignment.Right;
                    cell.VerticalAlignment = VerticalAlignment.Center;
                    cell.IsTextSelectionEnabled = true;
                    if (customBrush != null) cell.Foreground = customBrush;
                    Grid.SetRow(cell, row);
                    Grid.SetColumn(cell, i + 1);
                    grid.Children.Add(cell);
                }
            }
            row++;
        }

        AddRow("Fecha", r => r.Timestamp.ToString("dd/MM/yyyy HH:mm"));
        AddRow("Estado", r => r.Completed ? AppBridge.T("completa") : AppBridge.T("cortada"));
        AddRow("Escena", r => AppBridge.T(r.SceneName));
        AddRow("API gráfica", r => r.Backend);
        AddRow("Resolución", r => $"{r.Width}×{r.Height}");
        AddRow("Presentación", r => AppBridge.T(r.Presentation));
        AddRow("Gráficos", GraphicsText);
        AddRow("Preset gráfico", r => string.IsNullOrWhiteSpace(r.GraphicsPreset) ? "—" : AppBridge.T(r.GraphicsPreset));
        AddRow("FPS promedio", r => $"{r.Stats.AverageFps:F1}", r => r.Stats.AverageFps);
        AddRow("FPS mediana", r => $"{r.Stats.MedianFps:F1}", r => r.Stats.MedianFps);
        AddRow("1% low / 0.1% low", r => $"{r.Stats.Low1Fps:F1} / {r.Stats.Low01Fps:F1}", r => r.Stats.Low1Fps);
        AddRow("Frame mediana (ms)", r => $"{r.Stats.MedianFrameMs:F3}", r => r.Stats.MedianFrameMs, lowerIsBetter: true, deltaFormat: "+0.000;-0.000;0.000");
        AddRow("Frame p99 (ms)", r => $"{r.Stats.P99FrameMs:F3}", r => r.Stats.P99FrameMs, lowerIsBetter: true, deltaFormat: "+0.000;-0.000;0.000");
        AddRow("Frame peor (ms)", r => $"{r.Stats.WorstFrameMs:F3}", r => r.Stats.WorstFrameMs, lowerIsBetter: true, deltaFormat: "+0.000;-0.000;0.000");
        AddRow("Hitches", r => r.Stats.Hitches.ToString(), r => r.Stats.Hitches, lowerIsBetter: true, deltaFormat: "+0;-0;0");
        AddRow("GPU por frame (ms)", r => r.Stats.GpuSamples > 0 ? $"{r.Stats.GpuMedianMs:F3}" : AppBridge.T("sin datos"),
            r => r.Stats.GpuSamples > 0 ? r.Stats.GpuMedianMs : null, lowerIsBetter: true, deltaFormat: "+0.000;-0.000;0.000");
        AddRow("CPU por frame (ms)", r => $"{r.Stats.CpuMedianMs:F3}", r => r.Stats.CpuMedianMs, lowerIsBetter: true, deltaFormat: "+0.000;-0.000;0.000");
        AddRow("Límite detectado", r => AppBridge.T(r.Stats.LimitingFactor));
        AddRow("GPU temp media (°C)", r => r.Sensors.HasData ? $"{r.Sensors.GpuTemperatureAverageCelsius:F0}" : "—",
            r => r.Sensors.HasData ? r.Sensors.GpuTemperatureAverageCelsius : null, lowerIsBetter: true, deltaFormat: "+0;-0;0");
        AddRow("CPU temp media (°C)", r => r.Sensors.HasData ? $"{r.Sensors.CpuTemperatureAverageCelsius:F0}" : "—",
            r => r.Sensors.HasData ? r.Sensors.CpuTemperatureAverageCelsius : null, lowerIsBetter: true, deltaFormat: "+0;-0;0");
        AddRow("Core parking", ParkingText,
            valueBrush: r => r.CoreParking is { Checked: true, Detected: true } ? AppBridge.Brush("WarningBrush") : muted,
            lastRow: true);

        content.Children.Add(grid);
        _comparePanel.Children.Add(card);
    }

    /// <summary>Qué difiere entre las corridas marcadas (null si se pueden comparar de verdad).</summary>
    private static string? ComparableMismatch(IReadOnlyList<BenchmarkReport> reports)
    {
        var first = reports[0];
        var parts = new List<string>();
        bool Any(Func<BenchmarkReport, BenchmarkReport, bool> different)
        {
            for (int i = 1; i < reports.Count; i++)
                if (different(first, reports[i])) return true;
            return false;
        }

        // Las partes llevan artículo ("la escena", "las sombras") para que la frase se lea sola
        // y para no chocar con las etiquetas de los combos ("Escena", "Sombras"): el catálogo
        // se serializa con PowerShell, que no distingue mayúsculas de minúsculas en las claves.
        if (Any((a, b) => !string.Equals(a.SceneId, b.SceneId, StringComparison.OrdinalIgnoreCase))) parts.Add(AppBridge.T("la escena"));
        if (Any((a, b) => !string.Equals(a.Backend, b.Backend, StringComparison.OrdinalIgnoreCase))) parts.Add(AppBridge.T("la API gráfica"));
        if (Any((a, b) => a.Width != b.Width || a.Height != b.Height)) parts.Add(AppBridge.T("la resolución"));
        if (Any((a, b) => !string.Equals(a.Presentation, b.Presentation, StringComparison.OrdinalIgnoreCase))) parts.Add(AppBridge.T("la presentación"));
        if (Any((a, b) => a.Shadows != b.Shadows || a.ShadowMapSize != b.ShadowMapSize)) parts.Add(AppBridge.T("las sombras"));
        if (Any((a, b) => a.Environment != b.Environment)) parts.Add(AppBridge.T("la iluminación global"));
        if (Any((a, b) => a.AmbientOcclusion != b.AmbientOcclusion)) parts.Add(AppBridge.T("la oclusión ambiental"));
        if (Any((a, b) => a.RenderScalePercent != b.RenderScalePercent)) parts.Add(AppBridge.T("la escala de renderizado"));
        if (Any((a, b) => a.MsaaSamples != b.MsaaSamples)) parts.Add(AppBridge.T("el MSAA"));
        if (Any((a, b) => a.AnisotropicFiltering != b.AnisotropicFiltering)) parts.Add(AppBridge.T("el filtrado anisotrópico"));
        if (Any((a, b) => a.ShadowFilterLevel != b.ShadowFilterLevel)) parts.Add(AppBridge.T("el filtro de sombras"));
        if (Any((a, b) => a.TextureQualityLevel != b.TextureQualityLevel)) parts.Add(AppBridge.T("la calidad de texturas"));
        if (Any((a, b) => a.VSync != b.VSync)) parts.Add(AppBridge.T("la sincronización vertical"));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

}
