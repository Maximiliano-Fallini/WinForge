using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WHPO.Core.Services.Interfaces;
using Windows.Foundation;
using Color = System.Drawing.Color;
using Point = Windows.Foundation.Point;
using Size = System.Drawing.Size;

namespace WHPO_UI.Controls;

/// <summary>
/// Hardware chrome only. Hit testing, insertion coordinates and launching remain
/// owned by the library page. No theme transparency applies to this plastic.
/// </summary>
public static class CartridgeDock
{
    // Luz del dock: apagada mantiene el tamaño de siempre; encendida crece un poco
    // (LED completo, bisel incluido) para que el ojo la registre de reojo sin que
    // deje de ser un LED de consola.
    /// <summary>
    /// Tamaño ÚNICO del LED. Antes el apagado medía 16 y el encendido 20, así que la luz
    /// crecía al encenderse y empujaba el texto del pie 4 px. Lo que cambia es el color,
    /// no el tamaño.
    /// </summary>
    private const double LitLedSize = 20;

    // Geometría del pie flotante, tomada del Dock.qml de Carthage: radio 22, la
    // hendidura (saddle) de 11 px donde entra el cartucho y curvas de 22 px.
    private const double FloatingRadius = 22;
    public const double FloatingDip = 11;
    private const double FloatingCurve = 22;
    /// <summary>Costura moldeada del chasis (y=49). El contenido del pie se centra
    /// arriba de esta línea.</summary>
    public const double SeamY = 49;

    /// <summary>
    /// Barra flotante del pie: el chasis plástico realista (material, grano, costura,
    /// rejillas y tornillos de la consola clásica) con la silueta de Carthage —radio 22 y
    /// hendidura de 11 donde entra el cartucho—. El contenido se centra en el cuerpo
    /// visible debajo de la hendidura.
    /// </summary>
    public static FrameworkElement CreateFloatingShell(Grid controls, double height, double width, double portWidth, bool connected = false)
    {
        double barWidth = Math.Max(320, width);
        // El contenido se centra en la PARTE VISIBLE del chasis, no en los 66 DIP
        // completos: la hendidura se come los primeros 11 y si no el bloque queda
        // 5,5 DIP alto respecto del cuerpo de la barra. El margen lateral deja aire
        // contra las curvas.
        controls.Margin = new Thickness(22, FloatingDip, 22, 0);
        var content = new Grid { Width = barWidth, Height = height, Children = { controls } };
        var mouth = CreateFloatingMouth(height, portWidth, connected);
        var host = new Grid { Width = barWidth, Height = height };
        // Chasis moldeado: el bitmap ya trae material, grano, costura, rejillas y
        // tornillos, así que no lleva rellenos extra.
        host.Children.Add(CreateFloatingPlasticBack(barWidth, height, portWidth));
        host.Children.Add(content);
        host.Children.Add(mouth);
        // Sombra de contacto: la MISMA silueta del chasis (hendidura incluida),
        // corrida hacia abajo, detrás de la barra. No es un blur (WinUI no lo trae
        // acá), pero separa la barra del fondo. Con una placa rectangular la sombra
        // asomaba por la boca —una banda oscura dentro de la hendidura, encima del
        // cartucho—; recortarla con la silueta deja la hendidura limpia, con y sin
        // cartucho puesto.
        var shadow = new Microsoft.UI.Xaml.Shapes.Path
        {
            Width = barWidth,
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 0, 0),
            Data = FloatingSilhouetteGeometry(barWidth, height, portWidth),
            Stretch = Stretch.None,
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x24, 0x00, 0x00, 0x00)),
            IsHitTestVisible = false
        };
        return new Grid { Height = height, Children = { shadow, host } };
    }

    /// <summary>
    /// Boca del pie flotante: la hendidura es el hueco de la silueta (el chasis se mete
    /// para adentro) y el cartucho entra detrás de él. Con cartucho puesto no se dibuja
    /// nada encima: la pieza asoma por la boca sin que nada se le pinte por delante.
    /// Sin cartucho queda solo el filo del asiento en el oro de los contactos. Antes
    /// había además una placa casi negra dentro de la hendidura y, como el fondo de la
    /// página también es negro, se leía como una barra negra/transparente pegada al
    /// conector; esa placa ya no está.
    /// </summary>
    private static FrameworkElement CreateFloatingMouth(double height, double portWidth, bool connected)
    {
        double width = Math.Max(88, portWidth + 24);
        var mouth = new Grid
        {
            Width = width,
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };

        if (connected)
        {
            // Nada encima del cartucho: el cartucho asoma por la hendidura.
            return mouth;
        }

        // Filo del asiento según la apariencia elegida: era un oro fijo que no seguía
        // el tema. Se toma el acento actual y se aclara hacia el blanco, así se lee
        // como el brillo del contacto metálico y no como una línea de neón.
        var lipColor = Lighten(AccentUiColor(), 0.3);
        const byte lipAlpha = 0x9A;
        const byte lipEnd = 0x00;
        var lip = new Border
        {
            Width = Math.Max(72, portWidth - 10),
            Height = 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, FloatingDip, 0, 0),
            Background = new Microsoft.UI.Xaml.Media.LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0),
                GradientStops =
                {
                    new GradientStop { Offset = 0, Color = Windows.UI.Color.FromArgb(lipEnd, lipColor.R, lipColor.G, lipColor.B) },
                    new GradientStop { Offset = 0.2, Color = Windows.UI.Color.FromArgb(lipAlpha, lipColor.R, lipColor.G, lipColor.B) },
                    new GradientStop { Offset = 0.8, Color = Windows.UI.Color.FromArgb(lipAlpha, lipColor.R, lipColor.G, lipColor.B) },
                    new GradientStop { Offset = 1, Color = Windows.UI.Color.FromArgb(lipEnd, lipColor.R, lipColor.G, lipColor.B) }
                }
            }
        };
        mouth.Children.Add(lip);
        return mouth;
    }

    public static Grid CreateLed(bool connected, bool running, bool failed)
    {
        // Verde en cuanto hay un cartucho puesto (insertado o ya corriendo): es la señal de
        // "la consola tiene un juego". Negro apagado en espera y rojo si el último lanzamiento falló.
        string core = failed ? "#FFE07059" : running || connected ? "#FF83E8AE" : "#FF0D1014";
        string shade = failed ? "#FF4B211C" : running || connected ? "#FF1E4A38" : "#FF020305";
        return BuildLed(core, shade, LitLedSize);
    }

    /// <summary>
    /// Luz del estado de la regla del juego. Es un LED distinto del de la consola:
    /// la consola dice "hay un juego montado"; esta dice qué pasó con su regla.
    /// Amarillo mientras se espera el proceso real (verde solo cuando se aplicó),
    /// ámbar cuando se aplicó con limitaciones y rojo si venció la espera.
    /// </summary>
    public static Grid CreateRuleLed(GameRuleState state, bool limited, double size = LitLedSize)
    {
        string core = state switch
        {
            GameRuleState.Applied when limited => "#FFE0A85C",
            GameRuleState.Applied => "#FF83E8AE",
            GameRuleState.Waiting => "#FFF2C230",
            GameRuleState.Failed => "#FFE07059",
            _ => "#FF62746B"
        };
        string shade = state switch
        {
            GameRuleState.Applied when limited => "#FF4A3A1B",
            GameRuleState.Applied => "#FF1E4A38",
            GameRuleState.Waiting => "#FF4A3A1B",
            GameRuleState.Failed => "#FF4B211C",
            _ => "#FF213C32"
        };
        return BuildLed(core, shade, size);
    }

    /// <summary>
    /// Estado que muestra la luz de la ficha de un emulador en la biblioteca.
    /// </summary>
    public enum DeviceStatus
    {
        /// <summary>No hay proceso: la máquina está apagada.</summary>
        Idle,
        /// <summary>Se lanzó y el proceso todavía no apareció.</summary>
        Starting,
        /// <summary>El juego/emulador está corriendo.</summary>
        Running,
        /// <summary>No se encontró el ejecutable: no se puede iniciar.</summary>
        Missing
    }

    /// <summary>
    /// Luz de estado de la ficha de un emulador, con el mismo bisel que los LED del pie
    /// (apagada gris, ámbar mientras arranca, verde encendida, roja sin ejecutable).
    /// </summary>
    public static Grid CreateDeviceStatusLed(DeviceStatus state, double size = 14)
    {
        (string core, string shade) = state switch
        {
            DeviceStatus.Running => ("#FF83E8AE", "#FF1E4A38"),
            DeviceStatus.Starting => ("#FFF2C230", "#FF4A3A1B"),
            DeviceStatus.Missing => ("#FFE07059", "#FF4B211C"),
            _ => ("#FF62746B", "#FF213C32")
        };
        return BuildLed(core, shade, size);
    }

    /// <summary>
    /// LED biselado del dock. <paramref name="size"/> permite ajustar la luz de la
    /// regla manteniendo las proporciones; las luces encendidas usan el tamaño grande
    /// para no encogerse cuando el dock pasa del estado de consola al de la regla.
    /// </summary>
    private static Grid BuildLed(string core, string shade, double size = 16)
    {
        double s = size / 16.0;
        return new Grid
        {
            Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Border
                {
                    CornerRadius = new CornerRadius(size / 2),
                    Background = Gradient((0, "#FF101319"), (1, "#FF636A76")),
                    Padding = new Thickness(3 * s),
                    Child = new Border
                    {
                        CornerRadius = new CornerRadius(5 * s), Background = Gradient((0, core), (1, shade)),
                        BorderBrush = Brush("#FF080A0D"), BorderThickness = new Thickness(0.5)
                    }
                },
                new Border
                {
                    Width = 4 * s, Height = 2 * s, CornerRadius = new CornerRadius(1 * s),
                    Margin = new Thickness(5 * s, 4 * s, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Background = Brush("#A0FFFFFF"), IsHitTestVisible = false
                }
            }
        };
    }

    /// <summary>
    /// Botón del pie: una pieza moldeada del MISMO plástico del chasis, un escalón más
    /// oscura que la cara donde apoya para leerse como tecla empotrada. Antes era un
    /// degradé grafito fijo, así que en cualquier apariencia que no fuera la Oscura el
    /// botón quedaba como un chip de otro material encima de la consola.
    /// </summary>
    public static void StyleButton(Button button, bool eject = false)
    {
        var skin = CardSkin.Current;
        float sheen = Sheen(skin);
        bool light = skin.IsLight;

        SolidColorBrush Solid(Color color) => new(CardSkin.ToUi(color));

        button.CornerRadius = new CornerRadius(5);
        // Cara de la tecla: arriba el plástico casi puro (brillo de canto), abajo hundido.
        button.Background = Gradient(
            (0, light ? skin.Dark(0.05f) : skin.Light(sheen * 1.15f)),
            (0.55, light ? skin.Dark(0.12f) : skin.Dark(0.20f)),
            (1, light ? skin.Dark(0.20f) : skin.Dark(0.46f)));
        // Filo: aclarado arriba, sombra abajo (el borde inferior de 2 px es el que da el relieve).
        button.BorderBrush = Gradient(
            (0, light ? skin.Dark(0.28f) : skin.Light(sheen * 1.9f)),
            (1, light ? skin.Dark(0.46f) : skin.Dark(0.66f)));
        button.BorderThickness = new Thickness(1, 1, 1, 2);
        button.Foreground = TextBrush(secondary: eject);
        button.Resources["ButtonBackgroundPointerOver"] = Gradient(
            (0, light ? skin.Dark(0.03f) : skin.Light(sheen * 2.1f)),
            (1, light ? skin.Dark(0.16f) : skin.Dark(0.32f)));
        button.Resources["ButtonBackgroundPressed"] = Gradient(
            (0, light ? skin.Dark(0.24f) : skin.Dark(0.62f)),
            (1, light ? skin.Dark(0.15f) : skin.Dark(0.34f)));
        button.Resources["ButtonBorderBrushPointerOver"] = Solid(light ? skin.Dark(0.42f) : skin.Light(sheen * 2.6f));
        button.Resources["ButtonBorderBrushPressed"] = Solid(light ? skin.Dark(0.55f) : skin.Dark(0.75f));
        button.Resources["ButtonForegroundPointerOver"] = TextBrush();
        button.Resources["ButtonForegroundPressed"] = TextBrush();
    }

    /// <summary>
    /// Dial "Modo rendimiento" cuando vive en el pie: la perilla se pinta con el
    /// plástico del chasis (antes era un disco grafito fijo en cualquier apariencia),
    /// el tick pasa al acento del tema y las etiquetas Off/On usan la tinta del dock
    /// en vez de la del tema —necesario con un color exacto claro, donde la tinta
    /// clara del tema quedaba invisible sobre el plástico—.
    /// Los nombres son los del template (PerformanceSwitchStyle en Toggles.xaml).
    /// </summary>
    public static void StyleSwitch(ToggleButton dial)
    {
        // El template puede no estar instanciado si la card se mueve al pie antes del
        // primer layout (arranque directo en modo 3D): ApplyTemplate lo resuelve sin
        // esperar a que la ventana mida.
        dial.ApplyTemplate();
        var skin = CardSkin.Current;
        bool light = skin.IsLight;
        float sheen = Sheen(skin);

        if (FindPart(dial, "DialRing") is Border ring)
            ring.Background = new SolidColorBrush(CardSkin.ToUi(skin.Dark(light ? 0.55f : 0.80f)));
        if (FindPart(dial, "Face") is Border face)
            face.Background = Gradient(
                (0, light ? skin.Dark(0.12f) : skin.Light(sheen * 1.55f)),
                (1, light ? skin.Dark(0.40f) : skin.Dark(0.55f)));
        if (FindPart(dial, "Indicator") is Border tick)
            tick.Background = ThemeBrushes.Get("AccentBrush");
        if (FindPart(dial, "OffLabel") is TextBlock off)
            off.Foreground = TextBrush();
        if (FindPart(dial, "OnLabel") is TextBlock on)
            on.Foreground = TextBrush();
        LocalizeSwitch(dial);
    }

    /// <summary>
    /// Escribe las etiquetas Off/On del dial en el idioma activo. Son literales del
    /// template (<c>PerformanceSwitchStyle</c>): nacen escritos en el XAML y el recorrido
    /// de I18n no los re-traduce al cambiar de idioma, así que quedaban clavados en el
    /// idioma con el que se armó el control. Se llaman desde los dos estilos del dial y
    /// al cambiar de idioma (ver la página de la biblioteca).
    /// </summary>
    public static void LocalizeSwitch(ToggleButton dial)
    {
        dial.ApplyTemplate();
        if (FindPart(dial, "OffLabel") is TextBlock off) off.Text = I18n.T("Off");
        if (FindPart(dial, "OnLabel") is TextBlock on) on.Text = I18n.T("On");
    }

    /// <summary>Devuelve el dial a los colores del mock (header): mismo código que el template.</summary>
    public static void ResetSwitch(ToggleButton dial)
    {
        dial.ApplyTemplate();
        if (FindPart(dial, "DialRing") is Border ring)
            ring.Background = Brush("#FF17171B");
        if (FindPart(dial, "Face") is Border face)
            face.Background = Gradient((0, "#FF3A3A3E"), (1, "#FF1D1D20"));
        if (FindPart(dial, "Indicator") is Border tick)
            tick.Background = Brush("#FF3B7FAA");
        if (FindPart(dial, "OffLabel") is TextBlock off) off.Foreground = ThemeBrushes.Get("PrimaryTextBrush");
        if (FindPart(dial, "OnLabel") is TextBlock on) on.Foreground = ThemeBrushes.Get("PrimaryTextBrush");
        LocalizeSwitch(dial);
    }

    /// <summary>Busca una parte del template por x:Name en el árbol visual ya aplicado.</summary>
    private static FrameworkElement? FindPart(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (FindPart(child, name) is { } nested) return nested;
        }
        return null;
    }

    public static void StyleWell(Border well)
    {
        well.Tag = "no-reveal";
        well.CornerRadius = new CornerRadius(0);
        well.Padding = new Thickness(0);
        well.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        well.BorderThickness = new Thickness(0);
        well.ClearValue(Border.BorderBrushProperty);
    }

    public static void ClearDockResources(FrameworkElement element)
    {
        element.Resources.Clear();
    }

    /// <summary>
    /// Vista previa de la apariencia 3D para Configuración → Apariencia: la card de la
    /// biblioteca (la misma cara de muestra) junto al pie REAL —chasis plástico, hendidura,
    /// LED y textos de <see cref="CartridgeDock"/>— con el material vigente de
    /// <see cref="CardSkin"/>. Es el mismo código del dock de la biblioteca, a escala.
    /// </summary>
    public static FrameworkElement CreateAppearancePreview(ImageSource? card, double previewHeight = 320)
    {
        // Tamaño REAL del dock de la biblioteca: ancho de la card 3D en la ventana
        // estándar y alto del pie. Todo el escenario se dibuja a esa escala y después se
        // reduce con un Viewbox, así las proporciones quedan idénticas.
        const double cardWidth = 197; // MaxCardWidth3D (205) - 8
        const double stageWidth = 760;
        const double footerHeight = 66;
        const double barWidth = 520;
        const double stageHeight = 250;
        double cardHeight = Math.Ceiling(cardWidth * CartridgeModel.Aspect);
        double portWidth = cardWidth + 18; // LipWall (9) por lado

        var line1 = new TextBlock
        {
            Text = "WINFORGE", FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE1, 0xE6, 0xEE)),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var line2 = new TextBlock
        {
            Text = "GAME CARD", FontSize = 9, CharacterSpacing = 60,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9D, 0xA5, 0xB1)),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var status = new StackPanel
        {
            Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children = { line1, line2 }
        };
        var leftWing = new Grid
        {
            ColumnSpacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            // Misma cara útil que la biblioteca: arriba de la costura.
            Margin = new Thickness(0, 0, 0, footerHeight - SeamY)
        };
        leftWing.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftWing.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leftWing.Children.Add(CreateLed(connected: true, running: false, failed: false));
        Grid.SetColumn(status, 1);
        leftWing.Children.Add(status);

        var port = new Grid { Width = portWidth + 24, Height = 44 };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(leftWing, 0);
        Grid.SetColumn(port, 1);
        row.Children.Add(leftWing);
        row.Children.Add(port);

        double barTop = stageHeight - 14 - footerHeight;
        var shell = CreateFloatingShell(row, footerHeight, barWidth, portWidth, card != null);

        // La torre del cartucho asoma por la boca: la card se recorta en la línea del
        // asiento, así no queda un hueco entre la pieza y el chasis.
        var seatedClip = new Grid
        {
            Width = cardWidth,
            Height = 50 + FloatingDip,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, barTop - 50, 0, 0),
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, cardWidth, 50 + FloatingDip) }
        };
        if (card != null)
            seatedClip.Children.Add(new Microsoft.UI.Xaml.Controls.Image
            {
                Source = card, Width = cardWidth, Height = cardHeight,
                Stretch = Stretch.Fill, VerticalAlignment = VerticalAlignment.Top
            });

        var stage = new Grid { Width = stageWidth, Height = stageHeight };
        stage.Children.Add(seatedClip);
        var dock = new Grid
        {
            Width = barWidth,
            Height = footerHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 14),
            Children = { shell }
        };
        stage.Children.Add(dock);
        return new Viewbox
        {
            Child = stage,
            Stretch = Stretch.Uniform,
            Height = previewHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static SolidColorBrush TextBrush(bool secondary = false)
    {
        // En plástico claro (Blanco) el texto del dock va en oscuro: el gris claro de
        // siempre quedaría casi invisible sobre la consola blanca.
        if (CardSkin.Current.IsLight)
            return Brush(secondary ? "#FF4A5059" : "#FF1A1D22");
        return Brush(secondary ? "#FF9DA5B1" : "#FFE1E6EE");
    }

    private static SolidColorBrush Brush(string hex) => new(ToUiColor(hex));

    /// <summary>Acento del tema activo; si todavía no hay temas cargados, el oro de siempre.</summary>
    private static Windows.UI.Color AccentUiColor()
    {
        try
        {
            if (ThemeBrushes.Get("AccentBrush") is SolidColorBrush accent) return accent.Color;
        }
        catch { }
        return ToUiColor("#FFC8A96A");
    }

    /// <summary>Mezcla un color con blanco: conserva el tono y sube el brillo sin saturarlo más.</summary>
    private static Windows.UI.Color Lighten(Windows.UI.Color color, double amount) => Windows.UI.Color.FromArgb(
        color.A,
        (byte)(color.R + (255 - color.R) * amount),
        (byte)(color.G + (255 - color.G) * amount),
        (byte)(color.B + (255 - color.B) * amount));

    private static Windows.UI.Color ToUiColor(string hex)
    {
        uint argb = Convert.ToUInt32(hex.TrimStart('#'), 16);
        return Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }
    private static Microsoft.UI.Xaml.Media.LinearGradientBrush Gradient(params (double Offset, string Color)[] stops)
    {
        var brush = new Microsoft.UI.Xaml.Media.LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        foreach (var (offset, color) in stops)
            brush.GradientStops.Add(new GradientStop { Offset = offset, Color = ToUiColor(color) });
        return brush;
    }

    private static Microsoft.UI.Xaml.Media.LinearGradientBrush Gradient(params (double Offset, Color Color)[] stops)
    {
        var brush = new Microsoft.UI.Xaml.Media.LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        foreach (var (offset, color) in stops)
            brush.GradientStops.Add(new GradientStop { Offset = offset, Color = CardSkin.ToUi(color) });
        return brush;
    }

    /// <summary>
    /// Aclarado del canto superior del chasis, proporcional al plástico: un negro
    /// (luminancia ~27) se aclara apenas un 5 %, un blanco (~223) el ~13 % de siempre.
    /// Antes era un 14 % fijo y en la apariencia Oscura la consola salía gris plateada
    /// —ni el negro de las cards ni el del fondo—, como si fuera de otro material:
    /// un negro anodizado tiene brillo de CANTO, no de superficie.
    /// </summary>
    private static float Sheen(CardSkin.Palette skin) => 0.04f + 0.10f * (skin.Luminance / 255f);

    /// <summary>Profundidad del degradé del chasis: cuanto más oscuro el plástico, más negro abajo.</summary>
    private static float Depth(CardSkin.Palette skin) => 0.55f + 0.15f * (1f - skin.Luminance / 255f);

    /// <summary>Opacidad del reflejo de los cantos laterales (0..255).</summary>
    private static int SideGlowAlpha(CardSkin.Palette skin) => (int)(14 + 24 * (skin.Luminance / 255f));

    // =====================================================================
    // CHASIS DEL PIE FLOTANTE: la silueta despegada de Carthage pintada con el mismo
    // plástico moldeado de la consola clásica (material, grano, costura, rejillas y
    // tornillos). Es el único estilo del pie.
    // =====================================================================

    private static readonly Dictionary<(int W, int H, int Port, string Skin), BitmapImage> FloatingPlasticCache = new();

    /// <summary>
    /// Fondo del pie: se rasteriza una sola vez por tamaño y apariencia y se reusa entre
    /// rebuilds.
    /// </summary>
    private static FrameworkElement CreateFloatingPlasticBack(double width, double height, double portWidth)
    {
        var image = new Microsoft.UI.Xaml.Controls.Image
        {
            Width = width,
            Height = height,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        void Refresh()
        {
            if (image.ActualWidth <= 0) return;
            double scale = image.XamlRoot?.RasterizationScale ?? 1;
            int w = Math.Max(1, (int)Math.Ceiling(image.ActualWidth * scale));
            int h = Math.Max(1, (int)Math.Ceiling(height * scale));
            int port = Math.Max(1, (int)Math.Round(portWidth * scale));
            var key = (w, h, port, CardSkin.Current.Key);
            if (!FloatingPlasticCache.TryGetValue(key, out var bitmap))
            {
                using var body = PaintFloatingPlastic(w, h, portWidth);
                using var png = new MemoryStream();
                body.Save(png, ImageFormat.Png);
                png.Position = 0;
                using var stream = png.AsRandomAccessStream();
                bitmap = new BitmapImage();
                bitmap.SetSource(stream);
                if (FloatingPlasticCache.Count >= 4) FloatingPlasticCache.Clear();
                FloatingPlasticCache[key] = bitmap;
            }
            image.Source = bitmap;
        }
        image.Loaded += (_, _) => Refresh();
        image.SizeChanged += (_, _) => Refresh();
        return image;
    }

    private static Bitmap PaintFloatingPlastic(int pixelWidth, int pixelHeight, double portWidth)
    {
        var bmp = new Bitmap(pixelWidth, pixelHeight, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        float scale = pixelHeight / 66f;
        float width = pixelWidth / scale;
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var skin = CardSkin.Current;
        float dipWidth = (float)Math.Max(portWidth + 8, 88);
        float flat = Math.Max(80f, Math.Min(dipWidth, width - 2f * (float)(FloatingRadius + FloatingCurve)));
        using var silhouette = FloatingSilhouette(new RectangleF(0.5f, 0.5f, width - 1f, 65f), flat);

        using (var body = new System.Drawing.Drawing2D.LinearGradientBrush(
            new RectangleF(0, 0, width, 66), skin.Light(Sheen(skin)), skin.Dark(Depth(skin)), 90f))
            g.FillPath(body, silhouette);

        var state = g.Save();
        g.SetClip(silhouette);
        var random = new Random(42);
        using (var lightGrain = new SolidBrush(Color.FromArgb(9, 226, 232, 244)))
        using (var darkGrain = new SolidBrush(Color.FromArgb(16, 0, 0, 0)))
            for (int i = 0; i < width * 4; i++)
                g.FillRectangle(i % 2 == 0 ? lightGrain : darkGrain,
                    (float)random.NextDouble() * width, (float)random.NextDouble() * 65, 0.6f, 0.6f);
        // Cara inferior moldeada y costura, igual que el chasis anclado. El contenido del
        // pie se centra ARRIBA de esta línea (ver GestionarProcesosPage: DockSeamGap).
        using (var face = new System.Drawing.Drawing2D.LinearGradientBrush(new RectangleF(0, 48, width, 18),
            skin.Dark(0.08f), skin.Dark(Math.Min(0.9f, Depth(skin) + 0.10f)), 90f))
            g.FillRectangle(face, 0, (float)SeamY, width, 18);
        using (var seamPen = new Pen(Color.FromArgb(170, 8, 10, 14), 1))
            g.DrawLine(seamPen, 18, (float)SeamY, width - 18, (float)SeamY);
        using (var faceLight = new Pen(Color.FromArgb(46, 164, 175, 193), 1))
            g.DrawLine(faceLight, 21, (float)SeamY + 1, width - 21, (float)SeamY + 1);
        // Rejillas laterales: dos bancos cortos pegados a los cantos.
        for (int side = -1; side <= 1; side += 2)
        {
            float start = side < 0 ? 27f : width - 27f - 7 * 8f;
            for (int i = 0; i < 7; i++)
            {
                float x = start + i * 8f;
                using var vent = Rounded(new RectangleF(x, 54, 4, 5), 1);
                using var hole = new SolidBrush(Color.FromArgb(8, 10, 14));
                g.FillPath(hole, vent);
                using var lip = new Pen(Color.FromArgb(50, 125, 137, 154), 0.6f);
                g.DrawLine(lip, x + 1, 59, x + 3, 59);
            }
        }
        // Tornillos embutidos en los hombros.
        foreach (float x in new[] { 13f, width - 13 })
        {
            using var recess = new SolidBrush(Color.FromArgb(13, 16, 22));
            g.FillEllipse(recess, x - 4, 27, 8, 8);
            using var screw = new System.Drawing.Drawing2D.LinearGradientBrush(new RectangleF(x - 3, 28, 6, 6),
                Color.FromArgb(88, 94, 107), Color.FromArgb(29, 33, 41), 90f);
            g.FillEllipse(screw, x - 3, 28, 6, 6);
            using var slot = new Pen(Color.FromArgb(11, 14, 20), 1);
            g.DrawLine(slot, x - 1.6f, 31, x + 1.6f, 31);
            g.DrawLine(slot, x, 29.4f, x, 32.6f);
        }
        g.Restore(state);

        // Sin filo trazado sobre la silueta: el contorno lo define el propio degradé del
        // plástico. El reborde claro alrededor de la barra se leía como un aro pegado.
        using (var sideGlow = new Pen(Color.FromArgb(SideGlowAlpha(skin), 216, 226, 244), 1))
        {
            g.DrawLine(sideGlow, 6, 22, 6, 44);
            g.DrawLine(sideGlow, width - 6, 22, width - 6, 44);
        }
        return bmp;
    }

    /// <summary>
    /// Misma silueta que <see cref="FloatingSilhouette"/>, en geometría XAML: la usa la
    /// sombra de contacto para no asomar por la hendidura de la boca.
    /// </summary>
    private static PathGeometry FloatingSilhouetteGeometry(double width, double height, double portWidth)
    {
        const double radius = FloatingRadius;
        const double dip = FloatingDip;
        const double curve = FloatingCurve;
        double flat = Math.Max(80, Math.Min(Math.Max(portWidth + 8, 88), width - 2 * (radius + curve)));
        double left = 0.5, top = 0.5, right = width - 0.5, bottom = top + height - 1;
        double x0 = left + (width - 1 - flat) / 2;
        double x1 = x0 + flat;

        var figure = new PathFigure
        {
            StartPoint = new Point(left, top + radius),
            IsClosed = true,
            IsFilled = true
        };

        void Arc(Point to) => figure.Segments.Add(new ArcSegment
        {
            Point = to,
            Size = new Windows.Foundation.Size(radius, radius),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = false
        });

        Arc(new Point(left + radius, top));
        figure.Segments.Add(new LineSegment { Point = new Point(x0 - curve, top) });
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(x0 - curve / 2, top),
            Point2 = new Point(x0 - curve / 2, top + dip),
            Point3 = new Point(x0, top + dip)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(x1, top + dip) });
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(x1 + curve / 2, top + dip),
            Point2 = new Point(x1 + curve / 2, top),
            Point3 = new Point(x1 + curve, top)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(right - radius, top) });
        Arc(new Point(right, top + radius));
        figure.Segments.Add(new LineSegment { Point = new Point(right, bottom - radius) });
        Arc(new Point(right - radius, bottom));
        figure.Segments.Add(new LineSegment { Point = new Point(left + radius, bottom) });
        Arc(new Point(left, bottom - radius));

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    /// <summary>Silueta flotante para System.Drawing (misma geometría que el dock).</summary>
    private static GraphicsPath FloatingSilhouette(RectangleF r, float flat)
    {
        float radius = (float)FloatingRadius, dip = (float)FloatingDip, curve = (float)FloatingCurve;
        float x0 = r.Left + (r.Width - flat) / 2f, x1 = x0 + flat;
        var p = new GraphicsPath();
        p.AddArc(r.Left, r.Top, radius * 2, radius * 2, 180, 90);
        p.AddLine(r.Left + radius, r.Top, x0 - curve, r.Top);
        p.AddBezier(new PointF(x0 - curve, r.Top), new PointF(x0 - curve / 2, r.Top),
            new PointF(x0 - curve / 2, r.Top + dip), new PointF(x0, r.Top + dip));
        p.AddLine(x0, r.Top + dip, x1, r.Top + dip);
        p.AddBezier(new PointF(x1, r.Top + dip), new PointF(x1 + curve / 2, r.Top + dip),
            new PointF(x1 + curve / 2, r.Top), new PointF(x1 + curve, r.Top));
        p.AddLine(x1 + curve, r.Top, r.Right - radius, r.Top);
        p.AddArc(r.Right - radius * 2, r.Top, radius * 2, radius * 2, 270, 90);
        p.AddLine(r.Right, r.Top + radius, r.Right, r.Bottom - radius);
        p.AddArc(r.Right - radius * 2, r.Bottom - radius * 2, radius * 2, radius * 2, 0, 90);
        p.AddLine(r.Right - radius, r.Bottom, r.Left + radius, r.Bottom);
        p.AddArc(r.Left, r.Bottom - radius * 2, radius * 2, radius * 2, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
