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
using GdiLinearGradientBrush = System.Drawing.Drawing2D.LinearGradientBrush;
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
    /// para adentro) y el cartucho entra detrás de él. El filo del asiento (la luz del
    /// conector, en el acento de los contactos) se dibuja siempre, con o sin cartucho
    /// puesto. Antes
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

        // Filo del asiento según la apariencia elegida: era un oro fijo que no seguía
        // el tema. Se toma el acento actual y se aclara hacia el blanco, así se lee
        // como el brillo del contacto metálico y no como una línea de neón.
        // Se dibuja también con el cartucho montado: la luz del conector queda encendida
        // siempre, aunque el aviso de la boca ya no esté.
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

    /// <summary>
    /// Pocillo empotrado del bloque «Modo rendimiento» del footer (estilo compacto):
    /// en el dock el módulo queda hundido en una cavidad oscura de 32 px con LED de
    /// acento y botones circulares, centrado en la cara útil como el ala izquierda.
    /// En el header vuelve a ser una fila lisa sin fondo ni LED.
    /// </summary>
    public static void StyleCompactWell(Border well, Border led, bool compact)
    {
        var skin = CardSkin.Current;
        if (!compact)
        {
            well.CornerRadius = new CornerRadius(0);
            well.Padding = new Thickness(0);
            well.ClearValue(FrameworkElement.HeightProperty);
            well.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            well.BorderThickness = new Thickness(0);
            well.ClearValue(Border.BorderBrushProperty);
            led.Visibility = Visibility.Collapsed;
            return;
        }

        bool light = skin.IsLight;
        string style = FooterStyle.Normalize(FooterStyle.CurrentId);
        var material = BuildFooterMaterial(style, skin);
        well.CornerRadius = new CornerRadius(9);
        well.Padding = new Thickness(9, 0, 4, 0);
        well.Height = 32;
        well.BorderThickness = new Thickness(1);
        if (light)
        {
            well.Background = Gradient((0, skin.Dark(0.12f)), (1, skin.Dark(0.03f)));
            well.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x8C, 0x22, 0x24, 0x28));
        }
        else
        {
            // El pocillo es una versión hundida del material del footer, no un negro fijo:
            // cepillado queda grafito, titanio queda gris metálico, el plástico verde queda
            // verde oscuro y el vidrio queda azul profundo, todos con el color elegido.
            Color upper = MixC(material.Body[2], material.FaceTop, 0.35f);
            Color top = DarkC(upper, 0.55f);
            Color bottom = DarkC(MixC(material.Body[2], material.FaceTop, 0.20f), 0.35f);
            well.Background = Gradient((0, top), (1, bottom));
            well.BorderBrush = new SolidColorBrush(style == "glass"
                ? CardSkin.ToUi(WithAlpha(material.Edge, 56))
                : CardSkin.ToUi(WithAlpha(DarkC(upper, 0.75f), 232)));
        }
        led.Visibility = Visibility.Visible;
        led.Background = ThemeBrushes.Get("AccentBrush");
    }

    /// <summary>
    /// Botón circular de 22 px del módulo empotrado (ayuda y tuerca): una tecla
    /// moldeada del plástico del chasis, un escalón más oscura que el pocillo.
    /// </summary>
    public static void StyleCompactButton(Button button)
    {
        var skin = CardSkin.Current;
        bool light = skin.IsLight;
        SolidColorBrush Solid(Color color) => new(CardSkin.ToUi(color));
        button.CornerRadius = new CornerRadius(11);
        button.Width = 22;
        button.Height = 22;
        button.Padding = new Thickness(0);
        button.BorderThickness = new Thickness(1);
        if (light)
        {
            button.Background = Gradient((0, skin.Light(0.30f)), (1, skin.Dark(0.08f)));
            button.BorderBrush = Gradient((0, skin.Light(0.60f)), (1, skin.Dark(0.30f)));
            button.Resources["ButtonBackgroundPointerOver"] = Gradient((0, skin.Light(0.45f)), (1, skin.Dark(0.04f)));
            button.Resources["ButtonBorderBrushPointerOver"] = Solid(skin.Dark(0.34f));
            button.Resources["ButtonBackgroundPressed"] = Gradient((0, skin.Dark(0.14f)), (1, skin.Dark(0.04f)));
            button.Resources["ButtonBorderBrushPressed"] = Solid(skin.Dark(0.45f));
        }
        else
        {
            // Teclas del mismo material que el chasis: más claras que el pocillo para
            // leerse como botones moldeados, con el tono del acabado elegido.
            var material = BuildFooterMaterial(FooterStyle.Normalize(FooterStyle.CurrentId), skin);
            Color mid = MixC(material.Body[2], material.FaceTop, 0.25f);
            Color top = LightC(mid, 0.10f);
            Color bottom = DarkC(MixC(material.FaceTop, material.Body[2], 0.35f), 0.10f);
            button.Background = Gradient((0, top), (1, bottom));
            button.BorderBrush = Gradient(
                (0, WithAlpha(material.Edge, 46)),
                (1, Color.FromArgb(235, 0, 0, 0)));
            button.Resources["ButtonBackgroundPointerOver"] = Gradient((0, LightC(top, 0.10f)), (1, LightC(bottom, 0.04f)));
            button.Resources["ButtonBorderBrushPointerOver"] = Solid(WithAlpha(material.Edge, 96));
            button.Resources["ButtonBackgroundPressed"] = Gradient((0, DarkC(top, 0.25f)), (1, bottom));
            button.Resources["ButtonBorderBrushPressed"] = Solid(DarkC(bottom, 0.40f));
        }
        button.Foreground = TextBrush();
        button.Resources["ButtonForegroundPointerOver"] = TextBrush();
        button.Resources["ButtonForegroundPressed"] = TextBrush();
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
        const double cardWidth = 197; // ancho de la card de muestra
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
        // El conector se clava en el centro exacto de la barra: el puerto va superpuesto
        // y centrado en la fila, y el ala reserva su franja central.
        double portClearance = (portWidth + 24) * 0.5;
        var leftWing = new Grid
        {
            ColumnSpacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            // Misma cara superior que la biblioteca: centrada entre el borde de arriba y
            // la costura (el margen negativo compensa el FloatingDip del contenido).
            Margin = new Thickness(0, -FloatingDip, portClearance, footerHeight - SeamY)
        };
        leftWing.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftWing.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leftWing.Children.Add(CreateLed(connected: true, running: false, failed: false));
        Grid.SetColumn(status, 1);
        leftWing.Children.Add(status);

        var port = new Grid
        {
            Width = portWidth + 24,
            Height = 44,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };
        var wings = new Grid { ColumnSpacing = 24 };
        wings.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        wings.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(leftWing, 0);
        wings.Children.Add(leftWing);
        var row = new Grid { Children = { wings, port } };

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

    private static readonly Dictionary<(int W, int H, int Port, string Skin, string Style), BitmapImage> FloatingPlasticCache = new();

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
            int w = Math.Max(1, (int)Math.Ceiling(image.ActualWidth * scale - 0.001));
            int h = Math.Max(1, (int)Math.Ceiling(height * scale - 0.001));
            int port = Math.Max(1, (int)Math.Round(portWidth * scale));
            // Mostrar el bitmap a escala 1:1 de píxeles físicos: si se estira a 66 DIP
            // exactos, en escalas como 125 % o 175 % el borde se remuestrea y se ve
            // escalonado. El tamaño lógico cambia menos de un píxel físico.
            double logicalW = w / scale, logicalH = h / scale;
            if (Math.Abs(image.Width - logicalW) > 0.001) image.Width = logicalW;
            if (Math.Abs(image.Height - logicalH) > 0.001) image.Height = logicalH;
            var key = (w, h, port, CardSkin.Current.Key, FooterStyle.CurrentId);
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
        float scale = pixelHeight / 66f;
        float width = pixelWidth / scale;

        var skin = CardSkin.Current;
        string style = FooterStyle.Normalize(FooterStyle.CurrentId);
        var material = BuildFooterMaterial(style, skin);
        float dipWidth = (float)Math.Max(portWidth + 8, 88);
        float flat = Math.Max(80f, Math.Min(dipWidth, width - 2f * (float)(FloatingRadius + FloatingCurve)));
        using var silhouette = FloatingSilhouette(new RectangleF(0.5f, 0.5f, width - 1f, 65f), flat);

        // Todo el material se pinta en una capa SIN recorte: el clip de GDI+ es de borde
        // duro y dejaba el filo inferior en escalones ("dientes de sierra"). Después la
        // capa se multiplica por una máscara de la silueta dibujada con antialias.
        using var layer = new Bitmap(pixelWidth, pixelHeight, PixelFormat.Format32bppArgb);
        using (var lg = Graphics.FromImage(layer))
        {
            lg.ScaleTransform(scale, scale);
            lg.SmoothingMode = SmoothingMode.AntiAlias;
            using (var body = BodyBrush(new RectangleF(0, 0, width, 66), material))
                lg.FillRectangle(body, 0, 0, width, 66);
            PaintFooterExtras(lg, style, material, width, 66f, skin);

            // Cara inferior moldeada y costura, igual que el chasis anclado. El contenido del
            // pie se centra ARRIBA de esta línea (ver GestionarProcesosPage: DockSeamGap).
            using (var face = new System.Drawing.Drawing2D.LinearGradientBrush(new RectangleF(0, (float)SeamY - 1, width, 18),
                material.FaceTop, material.FaceBottom, 90f))
                lg.FillRectangle(face, 0, (float)SeamY, width, 18);
            using (var seamPen = new Pen(material.SeamDark, 1))
                lg.DrawLine(seamPen, 18, (float)SeamY, width - 18, (float)SeamY);
            using (var faceLight = new Pen(material.SeamLight, 1))
                lg.DrawLine(faceLight, 21, (float)SeamY + 1, width - 21, (float)SeamY + 1);
            // Rejillas laterales: dos bancos cortos pegados a los cantos.
            for (int side = -1; side <= 1; side += 2)
            {
                // Espejo exacto: la última rejilla derecha termina a 27 px del canto.
                float start = side < 0 ? 27f : width - 27f - (6 * 8f + 4f);
                for (int i = 0; i < 7; i++)
                {
                    float x = start + i * 8f;
                    using var vent = Rounded(new RectangleF(x, 54, 4, 5), 1);
                    using var hole = new SolidBrush(material.Vent);
                    lg.FillPath(hole, vent);
                    using var lip = new Pen(material.VentLip, 0.6f);
                    lg.DrawLine(lip, x + 1, 59, x + 3, 59);
                }
            }
            // Tornillos embutidos en los hombros.
            foreach (float x in new[] { 13f, width - 13 })
            {
                using var recess = new SolidBrush(material.ScrewRecess);
                lg.FillEllipse(recess, x - 4, 27, 8, 8);
                using var screw = new System.Drawing.Drawing2D.LinearGradientBrush(new RectangleF(x - 3, 28, 6, 6),
                    material.ScrewTop, material.ScrewBottom, 90f);
                lg.FillEllipse(screw, x - 3, 28, 6, 6);
                using var slot = new Pen(material.ScrewSlot, 1);
                lg.DrawLine(slot, x - 1.6f, 31, x + 1.6f, 31);
                lg.DrawLine(slot, x, 29.4f, x, 32.6f);
            }
        }

        using (var mask = new Bitmap(pixelWidth, pixelHeight, PixelFormat.Format32bppArgb))
        {
            using (var mg = Graphics.FromImage(mask))
            {
                mg.ScaleTransform(scale, scale);
                mg.SmoothingMode = SmoothingMode.AntiAlias;
                mg.Clear(Color.Transparent);
                using var white = new SolidBrush(Color.White);
                mg.FillPath(white, silhouette);
            }
            CompositeMasked(bmp, layer, mask);
        }

        using var g = Graphics.FromImage(bmp);
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // Sin contorno claro en todo el perímetro: el filo se lee por el propio material.
        // Solo queda el reflejo corto de los laterales.
        using (var sideGlow = new Pen(WithAlpha(material.Edge, material.SideGlowAlpha), 1))
        {
            g.DrawLine(sideGlow, 6, 22, 6, 44);
            g.DrawLine(sideGlow, width - 6, 22, width - 6, 44);
        }
        return bmp;
    }

    /// <summary>
    /// Copia la capa sobre el destino multiplicando su alfa por la máscara suavizada.
    /// </summary>
    private static void CompositeMasked(Bitmap target, Bitmap layer, Bitmap mask)
    {
        var rect = new Rectangle(0, 0, target.Width, target.Height);
        var ld = layer.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var md = mask.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var td = target.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int len = ld.Stride * ld.Height;
            byte[] pixels = new byte[len];
            byte[] maskBytes = new byte[len];
            System.Runtime.InteropServices.Marshal.Copy(ld.Scan0, pixels, 0, len);
            System.Runtime.InteropServices.Marshal.Copy(md.Scan0, maskBytes, 0, len);
            for (int i = 3; i < len; i += 4)
                pixels[i] = (byte)((pixels[i] * maskBytes[i] + 127) / 255);
            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, td.Scan0, len);
        }
        finally
        {
            layer.UnlockBits(ld);
            mask.UnlockBits(md);
            target.UnlockBits(td);
        }
    }

    /// <summary>
    /// Muestra del material del footer para el selector de Configuración → Apariencia:
    /// un tramo de chasis (96×36 lógicos, PNG al doble) pintado con el mismo material y
    /// el color vigente de CardSkin, incluida la costura que separa cara y frente.
    /// </summary>
    public static byte[] PaintFooterStyleSwatchPng(string styleId, int pixelWidth = 192, int pixelHeight = 72)
    {
        int wpx = Math.Max(8, pixelWidth), hpx = Math.Max(8, pixelHeight);
        string style = FooterStyle.Normalize(styleId);
        var skin = CardSkin.Current;
        var material = BuildFooterMaterial(style, skin);
        using var bmp = new Bitmap(wpx, hpx, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            const float lw = 96f, lh = 36f;
            g.ScaleTransform(wpx / lw, hpx / lh);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var shape = Rounded(new RectangleF(0.5f, 0.5f, lw - 1f, lh - 1f), 8f);
            using (var body = BodyBrush(new RectangleF(0, 0, lw, lh), material))
                g.FillPath(body, shape);
            var state = g.Save();
            g.SetClip(shape, CombineMode.Intersect);
            PaintFooterExtras(g, style, material, lw, lh, skin);
            float seam = lh * (float)(SeamY / 66.0);
            using (var face = new GdiLinearGradientBrush(new RectangleF(0, seam - 0.5f, lw, lh - seam + 0.5f), material.FaceTop, material.FaceBottom, 90f))
                g.FillRectangle(face, 0, seam, lw, lh - seam);
            using (var seamDark = new Pen(material.SeamDark, 0.9f))
                g.DrawLine(seamDark, 9, seam, lw - 9, seam);
            using (var seamLight = new Pen(material.SeamLight, 0.8f))
                g.DrawLine(seamLight, 11, seam + 0.9f, lw - 11, seam + 0.9f);
            g.Restore(state);
            using var rim = new Pen(WithAlpha(material.Edge, Math.Min(190, material.EdgeAlpha + 28)), 1f);
            g.DrawPath(rim, shape);
        }
        using var png = new MemoryStream();
        bmp.Save(png, ImageFormat.Png);
        return png.ToArray();
    }

    // ===== Materiales del chasis del pie =====
    private sealed class FooterMaterial
    {
        public Color[] Body = Array.Empty<Color>();
        public float[] BodyPositions = { 0f, 0.08f, 0.36f, 0.62f, 0.745f, 1f };
        public Color FaceTop, FaceBottom, SeamDark, SeamLight, Vent, VentLip;
        public Color ScrewRecess, ScrewTop, ScrewBottom, ScrewSlot;
        public Color Edge, TintLight;
        public int EdgeAlpha, SideGlowAlpha, GrainLight, GrainDark;
    }

    private static FooterMaterial BuildFooterMaterial(string style, CardSkin.Palette skin)
    {
        Color p = skin.Plastic;
        float lum = Math.Clamp(skin.Luminance / 255f, 0f, 1f);
        // Los oscurecimientos se acortan en plásticos claros: un blanco no puede terminar
        // en negro al 90 % o dejaría de leerse como el color elegido.
        float df = 1f - 0.45f * lum;
        Color coolDark = Color.FromArgb(12, 17, 26);
        var m = new FooterMaterial();
        switch (style)
        {
            case "brushed":
                m.Body = new[]
                {
                    LightC(p, 0.29f), LightC(p, 0.18f), LightC(p, 0.06f),
                    DarkC(p, 0.05f * df), DarkC(p, 0.15f * df), DarkC(p, 0.26f * df)
                };
                m.FaceTop = DarkC(LightC(p, 0.06f), 0.20f * df);
                m.FaceBottom = DarkC(p, 0.48f * df);
                m.SeamDark = WithAlpha(DarkC(p, 0.86f), 185);
                m.SeamLight = WithAlpha(MixC(LightC(p, 0.6f), Color.FromArgb(210, 220, 235), 0.35f), 62);
                m.Vent = DarkC(p, 0.86f);
                m.VentLip = WithAlpha(MixC(LightC(p, 0.5f), Color.FromArgb(170, 180, 195), 0.25f), 64);
                m.ScrewRecess = WithAlpha(DarkC(p, 0.86f), 210);
                m.ScrewTop = LightC(p, 0.48f);
                m.ScrewBottom = DarkC(p, 0.52f);
                m.ScrewSlot = WithAlpha(DarkC(p, 0.95f), 235);
                m.Edge = MixC(LightC(p, 0.55f), Color.FromArgb(228, 236, 248), 0.35f);
                m.EdgeAlpha = 78;
                m.SideGlowAlpha = 46;
                m.GrainLight = 7; m.GrainDark = 12;
                break;
            case "titanium":
                m.Body = new[]
                {
                    LightC(p, 0.40f), LightC(p, 0.28f), LightC(p, 0.15f), LightC(p, 0.05f),
                    DarkC(LightC(p, 0.02f), 0.08f + 0.12f * lum),
                    DarkC(LightC(p, 0.01f), 0.18f + 0.14f * lum)
                };
                m.FaceTop = DarkC(LightC(p, 0.10f), 0.08f * df);
                m.FaceBottom = DarkC(LightC(p, 0.03f), 0.22f * df + 0.06f * lum);
                m.SeamDark = WithAlpha(DarkC(p, 0.76f), 172);
                m.SeamLight = WithAlpha(MixC(LightC(p, 0.62f), Color.White, 0.25f), 78);
                m.Vent = DarkC(p, 0.72f);
                m.VentLip = WithAlpha(LightC(p, 0.55f), 66);
                m.ScrewRecess = WithAlpha(DarkC(p, 0.62f), 195);
                m.ScrewTop = LightC(p, 0.55f);
                m.ScrewBottom = DarkC(p, 0.42f);
                m.ScrewSlot = WithAlpha(DarkC(p, 0.9f), 230);
                m.Edge = MixC(LightC(p, 0.58f), Color.FromArgb(235, 240, 248), 0.30f);
                m.EdgeAlpha = 82;
                m.SideGlowAlpha = 44;
                m.GrainLight = 21; m.GrainDark = 19;
                break;
            case "forged":
                m.Body = new[]
                {
                    MixC(LightC(p, 0.14f), Color.FromArgb(14, 16, 20), 0.35f),
                    LightC(p, 0.04f), DarkC(p, 0.28f * df), DarkC(p, 0.46f * df),
                    DarkC(p, 0.62f * df), DarkC(p, 0.78f * df)
                };
                m.FaceTop = MixC(DarkC(p, 0.42f * df), coolDark, 0.35f);
                m.FaceBottom = MixC(DarkC(p, 0.82f * df), Color.Black, 0.2f);
                m.SeamDark = WithAlpha(DarkC(p, 0.95f), 205);
                m.SeamLight = WithAlpha(LightC(p, 0.5f), 48);
                m.Vent = DarkC(p, 0.90f);
                m.VentLip = WithAlpha(LightC(p, 0.5f), 52);
                m.ScrewRecess = WithAlpha(DarkC(p, 0.92f), 228);
                m.ScrewTop = LightC(p, 0.38f);
                m.ScrewBottom = DarkC(p, 0.58f);
                m.ScrewSlot = WithAlpha(DarkC(p, 0.97f), 235);
                m.Edge = MixC(LightC(p, 0.5f), Color.FromArgb(205, 220, 240), 0.30f);
                m.EdgeAlpha = 62;
                m.SideGlowAlpha = 40;
                m.GrainLight = 6; m.GrainDark = 12;
                break;
            case "twill":
            {
                // Fibra de carbono 2×2: cuerpo más frío y un punto más claro que el forjado,
                // con el tejido encima (PaintTwillWeave). En colores claros el tinte frío se
                // acorta para que el chasis siga leyéndose del color elegido.
                float twillCool = 1f - lum;
                m.Body = new[]
                {
                    MixC(LightC(p, 0.14f), Color.FromArgb(52, 59, 68), 0.25f * twillCool),
                    MixC(LightC(p, 0.06f), Color.FromArgb(44, 52, 62), 0.22f * twillCool),
                    MixC(p, Color.FromArgb(30, 36, 44), 0.35f * twillCool),
                    MixC(DarkC(p, 0.32f * df), Color.FromArgb(22, 26, 32), 0.35f * twillCool),
                    MixC(DarkC(p, 0.50f * df), Color.FromArgb(16, 19, 24), 0.40f * twillCool),
                    MixC(DarkC(p, 0.72f * df), Color.FromArgb(7, 9, 12), 0.38f * twillCool)
                };
                m.FaceTop = MixC(DarkC(p, 0.42f * df), coolDark, 0.35f);
                m.FaceBottom = MixC(DarkC(p, 0.85f * df), Color.FromArgb(4, 5, 7), 0.30f);
                m.SeamDark = WithAlpha(DarkC(p, 0.93f), 210);
                m.SeamLight = WithAlpha(LightC(p, 0.55f), 50);
                m.Vent = DarkC(p, 0.90f);
                m.VentLip = WithAlpha(MixC(LightC(p, 0.5f), Color.FromArgb(170, 190, 220), 0.35f * twillCool), 56);
                m.ScrewRecess = WithAlpha(DarkC(p, 0.92f), 228);
                m.ScrewTop = LightC(p, 0.38f);
                m.ScrewBottom = DarkC(p, 0.58f);
                m.ScrewSlot = WithAlpha(DarkC(p, 0.97f), 235);
                m.Edge = MixC(LightC(p, 0.52f), Color.FromArgb(200, 220, 245), 0.32f * twillCool);
                m.EdgeAlpha = 64;
                m.SideGlowAlpha = 42;
                m.TintLight = MixC(LightC(p, 0.55f), Color.FromArgb(190, 210, 236), 0.35f * twillCool);
                m.GrainLight = 6; m.GrainDark = 11;
                break;
            }
            case "forged-outline":
            {
                // Carbono forjado con motivos geométricos en contorno (PaintForgedOutline):
                // mismo cuerpo oscuro que el forjado, con un dejo más frío en el frente.
                float foCool = 1f - lum;
                m.Body = new[]
                {
                    MixC(LightC(p, 0.14f), Color.FromArgb(20, 27, 36), 0.40f),
                    MixC(LightC(p, 0.04f), Color.FromArgb(30, 38, 48), 0.30f * foCool),
                    DarkC(p, 0.28f * df), DarkC(p, 0.46f * df),
                    DarkC(p, 0.62f * df), DarkC(p, 0.78f * df)
                };
                m.FaceTop = MixC(DarkC(p, 0.44f * df), coolDark, 0.40f);
                m.FaceBottom = MixC(DarkC(p, 0.84f * df), Color.FromArgb(3, 5, 8), 0.25f);
                m.SeamDark = WithAlpha(DarkC(p, 0.95f), 205);
                m.SeamLight = WithAlpha(MixC(LightC(p, 0.5f), Color.FromArgb(190, 212, 244), 0.30f * foCool), 50);
                m.Vent = DarkC(p, 0.90f);
                m.VentLip = WithAlpha(MixC(LightC(p, 0.5f), Color.FromArgb(158, 180, 210), 0.30f * foCool), 54);
                m.ScrewRecess = WithAlpha(DarkC(p, 0.92f), 228);
                m.ScrewTop = LightC(p, 0.38f);
                m.ScrewBottom = DarkC(p, 0.58f);
                m.ScrewSlot = WithAlpha(DarkC(p, 0.97f), 235);
                m.Edge = MixC(LightC(p, 0.50f), Color.FromArgb(196, 220, 250), 0.36f * foCool);
                m.EdgeAlpha = 58;
                m.SideGlowAlpha = 40;
                m.TintLight = MixC(LightC(p, 0.55f), Color.FromArgb(200, 222, 250), 0.40f * foCool);
                m.GrainLight = 5; m.GrainDark = 10;
                break;
            }
            case "satin":
                m.Body = new[]
                {
                    LightC(p, 0.11f), LightC(p, 0.045f), p,
                    DarkC(p, 0.10f * df), DarkC(p, 0.19f * df), DarkC(p, 0.32f * df)
                };
                m.FaceTop = DarkC(LightC(p, 0.04f), 0.24f * df);
                m.FaceBottom = DarkC(p, 0.56f * df);
                m.SeamDark = WithAlpha(DarkC(p, 0.88f), 195);
                m.SeamLight = WithAlpha(MixC(LightC(p, 0.55f), Color.FromArgb(205, 235, 212), 0.15f), 52);
                m.Vent = DarkC(p, 0.88f);
                m.VentLip = WithAlpha(LightC(p, 0.45f), 52);
                m.ScrewRecess = WithAlpha(DarkC(p, 0.86f), 210);
                m.ScrewTop = LightC(p, 0.34f);
                m.ScrewBottom = DarkC(p, 0.52f);
                m.ScrewSlot = WithAlpha(DarkC(p, 0.95f), 235);
                m.Edge = MixC(LightC(p, 0.5f), Color.FromArgb(220, 238, 228), 0.20f);
                m.EdgeAlpha = 54;
                m.SideGlowAlpha = 36;
                m.GrainLight = 12; m.GrainDark = 20;
                break;
            case "glass":
                float cool = 1f - 0.55f * lum;
                Color g1 = Color.FromArgb(160, 192, 238), g2 = Color.FromArgb(125, 160, 210), g3 = Color.FromArgb(70, 100, 145);
                Color g4 = Color.FromArgb(22, 33, 48), g5 = Color.FromArgb(17, 26, 40), g6 = Color.FromArgb(8, 14, 23);
                m.Body = new[]
                {
                    MixC(LightC(p, 0.05f), g1, 0.24f * cool),
                    MixC(LightC(p, 0.01f), g2, 0.22f * cool),
                    MixC(p, g3, 0.18f * cool),
                    MixC(DarkC(p, 0.22f * df), g4, 0.35f),
                    MixC(DarkC(p, 0.45f * df), g5, 0.40f),
                    MixC(DarkC(p, 0.70f * df), g6, 0.45f)
                };
                m.FaceTop = MixC(DarkC(p, 0.45f * df), Color.FromArgb(13, 22, 34), 0.40f);
                m.FaceBottom = MixC(DarkC(p, 0.85f * df), Color.FromArgb(4, 8, 14), 0.35f);
                m.SeamDark = WithAlpha(DarkC(p, 0.95f), 195);
                m.SeamLight = WithAlpha(MixC(LightC(p, 0.5f), Color.FromArgb(190, 220, 255), 0.55f * cool), 66);
                m.Vent = DarkC(p, 0.92f);
                m.VentLip = WithAlpha(MixC(LightC(p, 0.5f), Color.FromArgb(175, 205, 245), 0.40f * cool), 58);
                m.ScrewRecess = WithAlpha(DarkC(p, 0.93f), 222);
                m.ScrewTop = LightC(p, 0.36f);
                m.ScrewBottom = DarkC(p, 0.60f);
                m.ScrewSlot = WithAlpha(DarkC(p, 0.97f), 235);
                m.Edge = MixC(LightC(p, 0.5f), Color.FromArgb(185, 220, 255), 0.62f * cool);
                m.EdgeAlpha = 132;
                m.SideGlowAlpha = 70;
                m.TintLight = MixC(LightC(p, 0.55f), Color.FromArgb(191, 215, 255), 0.5f * cool);
                m.GrainLight = 5; m.GrainDark = 9;
                break;
            default: // piano
                m.Body = new[]
                {
                    LightC(p, 0.075f), LightC(p, 0.012f), DarkC(p, 0.32f * df),
                    DarkC(p, 0.58f * df), DarkC(p, 0.76f * df), DarkC(p, 0.86f * df)
                };
                m.FaceTop = MixC(DarkC(p, 0.52f * df), coolDark, 0.35f);
                m.FaceBottom = MixC(DarkC(p, 0.90f * df), Color.FromArgb(3, 4, 5), 0.25f);
                m.SeamDark = WithAlpha(DarkC(p, 0.96f), 220);
                m.SeamLight = WithAlpha(MixC(LightC(p, 0.7f), Color.FromArgb(200, 222, 255), 0.45f), 52);
                m.Vent = DarkC(p, 0.92f);
                m.VentLip = WithAlpha(MixC(LightC(p, 0.55f), Color.FromArgb(170, 195, 230), 0.35f), 56);
                m.ScrewRecess = WithAlpha(DarkC(p, 0.97f), 232);
                m.ScrewTop = LightC(p, 0.42f);
                m.ScrewBottom = DarkC(p, 0.60f);
                m.ScrewSlot = WithAlpha(DarkC(p, 0.98f), 235);
                m.Edge = MixC(LightC(p, 0.65f), Color.FromArgb(240, 245, 255), 0.40f);
                m.EdgeAlpha = 42;
                m.SideGlowAlpha = 44;
                m.GrainLight = 5; m.GrainDark = 10;
                break;
        }
        return m;
    }

    private static GdiLinearGradientBrush BodyBrush(RectangleF rect, FooterMaterial m)
    {
        return new GdiLinearGradientBrush(rect, m.Body[0], m.Body[m.Body.Length - 1], 90f)
        {
            InterpolationColors = new ColorBlend { Colors = m.Body, Positions = m.BodyPositions }
        };
    }

    /// <summary>
    /// Capa de material entre el degradé del cuerpo y la cara inferior: grano, reflejo de
    /// laca (piano), cepillado horizontal (cepillado), arenado mate (titanio), escamas y
    /// brillo de laca (carbono forjado), plástico con grano (satinado) o cristal con
    /// bandas de reflejo y bordes iluminados (vidrio ahumado).
    /// </summary>
    private static void PaintFooterExtras(Graphics g, string style, FooterMaterial m, float w, float h, CardSkin.Palette skin)
    {
        var random = new Random(42);
        Color grainTint = m.TintLight.IsEmpty
            ? MixC(LightC(skin.Plastic, 0.55f), Color.FromArgb(226, 232, 244), 0.30f)
            : m.TintLight;
        Color lightGrainColor = WithAlpha(grainTint, m.GrainLight);
        Color darkGrainColor = WithAlpha(DarkC(skin.Plastic, 0.85f), m.GrainDark);
        int grainCount = Math.Max(1, (int)(w * 4f));
        using (var lightGrain = new SolidBrush(lightGrainColor))
        using (var darkGrain = new SolidBrush(darkGrainColor))
            for (int i = 0; i < grainCount; i++)
                g.FillRectangle(i % 2 == 0 ? lightGrain : darkGrain,
                    (float)random.NextDouble() * w, (float)random.NextDouble() * h, 0.6f, 0.6f);

        switch (style)
        {
            case "brushed":
            {
                // Cepillado horizontal: líneas finas y largas, claras y oscuras.
                var r = new Random(21);
                Color streakLight = MixC(LightC(skin.Plastic, 0.55f), Color.White, 0.25f);
                Color streakDark = DarkC(skin.Plastic, 0.70f);
                int lines = Math.Max(36, (int)(w * 0.24f));
                for (int i = 0; i < lines; i++)
                {
                    float y = 1f + (float)r.NextDouble() * (h - 2f);
                    float x0 = (float)r.NextDouble() * w - 40f;
                    float len = 30f + (float)r.NextDouble() * Math.Min(260f, w * 0.45f);
                    bool isLight = r.NextDouble() < 0.55;
                    int alpha = 7 + (int)(r.NextDouble() * 13);
                    using var pen = new Pen(WithAlpha(isLight ? streakLight : streakDark, alpha), 0.55f + (float)r.NextDouble() * 0.6f);
                    g.DrawLine(pen, x0, y, Math.Min(w + 30f, x0 + len), y + ((float)r.NextDouble() - 0.5f) * 0.8f);
                }
                TopSheen(g, w, h, Color.FromArgb(24, 255, 255, 255), 0.42f);
                break;
            }
            case "titanium":
            {
                // Arenado mate: grano más denso (ya dibujado) + luz de arriba y caída abajo.
                TopSheen(g, w, h, Color.FromArgb(28, 255, 255, 255), 0.36f);
                using var fall = new GdiLinearGradientBrush(new RectangleF(0, h * 0.45f, w, h * 0.55f), Color.FromArgb(0, 0, 0, 0), Color.FromArgb(26, 0, 0, 0), 90f);
                g.FillRectangle(fall, 0, h * 0.45f, w, h * 0.55f);
                break;
            }
            case "forged":
            {
                // Escamas irregulares repetidas en una trama de 100×50 lógicos, bajo laca.
                float lum = Math.Clamp(skin.Luminance / 255f, 0f, 1f);
                // En colores claros las escamas bajan de contraste: si no, un blanco se lee
                // como mármol oscuro en vez de carbono del color elegido.
                float contrast = 0.55f + 0.45f * (1f - lum);
                Color flakeLight = MixC(LightC(skin.Plastic, 0.50f), Color.FromArgb(185, 208, 240), 0.35f * (1f - lum));
                Color flakeDark = DarkC(skin.Plastic, 0.55f + 0.33f * (1f - lum));
                using var tile = new Bitmap(100, 50, PixelFormat.Format32bppArgb);
                using (var tg = Graphics.FromImage(tile))
                {
                    tg.SmoothingMode = SmoothingMode.AntiAlias;
                    var r = new Random(44);
                    for (int i = 0; i < 150; i++)
                    {
                        float x = (float)r.NextDouble() * 100f, y = (float)r.NextDouble() * 50f;
                        float fw = 3.2f + (float)r.NextDouble() * 5.6f, fh = 1.4f + (float)r.NextDouble() * 2.6f;
                        float rot = (float)(r.NextDouble() * 180.0);
                        bool isLight = r.NextDouble() < 0.42;
                        int rawAlpha = isLight ? 16 + (int)(r.NextDouble() * 22) : 36 + (int)(r.NextDouble() * 50);
                        int alpha = Math.Max(8, (int)(rawAlpha * (isLight ? 0.72f + 0.28f * (1f - lum) : contrast)));
                        using var flake = Rounded(new RectangleF(-fw / 2f, -fh / 2f, fw, fh), 0.8f);
                        using var brush = new SolidBrush(WithAlpha(isLight ? flakeLight : flakeDark, alpha));
                        var st = tg.Save();
                        tg.TranslateTransform(x, y);
                        tg.RotateTransform(rot);
                        tg.FillPath(brush, flake);
                        tg.Restore(st);
                    }
                }
                using (var tex = new TextureBrush(tile, WrapMode.Tile))
                    g.FillRectangle(tex, 0, 0, w, h);
                // Brillo suave de laca arriba a la derecha.
                using (var path = new GraphicsPath())
                {
                    float cx = w * 0.62f, cy = h * 0.08f, rx = w * 0.34f, ry = Math.Max(h * 0.75f, 26f);
                    path.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);
                    using var clearcoat = new PathGradientBrush(path)
                    {
                        CenterColor = Color.FromArgb(36, 219, 233, 255),
                        SurroundColors = new[] { Color.FromArgb(0, 255, 255, 255) }
                    };
                    g.FillPath(clearcoat, path);
                }
                TopSheen(g, w, h, Color.FromArgb(22, 255, 255, 255), 0.40f);
                break;
            }
            case "twill":
            {
                PaintTwillWeave(g, m, w, h, skin);
                break;
            }
            case "forged-outline":
            {
                PaintForgedOutline(g, m, w, h, skin);
                break;
            }
            case "glass":
            {
                Color coolLight = m.TintLight;
                using (var band = new SolidBrush(WithAlpha(coolLight, 15)))
                {
                    g.FillPolygon(band, new[]
                    {
                        new PointF(-0.041f * w, 0), new PointF(0.158f * w, 0),
                        new PointF(0.036f * w, h), new PointF(-0.163f * w, h)
                    });
                }
                using (var band = new SolidBrush(WithAlpha(coolLight, 9)))
                {
                    g.FillPolygon(band, new[]
                    {
                        new PointF(0.209f * w, 0), new PointF(0.316f * w, 0),
                        new PointF(0.194f * w, h), new PointF(0.087f * w, h)
                    });
                    g.FillPolygon(band, new[]
                    {
                        new PointF(0.776f * w, 0), new PointF(0.862f * w, 0),
                        new PointF(0.740f * w, h), new PointF(0.653f * w, h)
                    });
                }
                using (var topEdge = new GdiLinearGradientBrush(new RectangleF(0, 0, w, h * 0.32f),
                    WithAlpha(coolLight, 44), WithAlpha(coolLight, 2), 90f))
                    g.FillRectangle(topEdge, 0, 0, w, h * 0.32f);
                using (var bottomEdge = new GdiLinearGradientBrush(new RectangleF(0, h * 0.84f, w, h * 0.16f),
                    WithAlpha(coolLight, 0), WithAlpha(coolLight, 32), 90f))
                    g.FillRectangle(bottomEdge, 0, h * 0.84f, w, h * 0.16f);
                using (var path = new GraphicsPath())
                {
                    float cx = w * 0.50f, cy = h * 0.18f, rx = w * 0.16f, ry = Math.Max(h * 0.28f, 12f);
                    path.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);
                    using var shine = new PathGradientBrush(path)
                    {
                        CenterColor = WithAlpha(coolLight, 38),
                        SurroundColors = new[] { WithAlpha(coolLight, 0) }
                    };
                    g.FillPath(shine, path);
                }
                TopSheen(g, w, h, Color.FromArgb(18, 255, 255, 255), 0.40f);
                break;
            }
            case "satin":
            {
                TopSheen(g, w, h, Color.FromArgb(22, 255, 255, 255), 0.40f);
                // Leve sombra en los extremos laterales, como el plástico moldeado.
                using var left = new GdiLinearGradientBrush(new RectangleF(0, 0, w * 0.06f, h), Color.FromArgb(26, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 0f);
                g.FillRectangle(left, 0, 0, w * 0.06f, h);
                using var right = new GdiLinearGradientBrush(new RectangleF(w * 0.94f, 0, w * 0.06f, h), Color.FromArgb(0, 0, 0, 0), Color.FromArgb(26, 0, 0, 0), 0f);
                g.FillRectangle(right, w * 0.94f, 0, w * 0.06f, h);
                break;
            }
            default: // piano
            {
                // Reflejo de laca en la cara superior: se apaga antes de la costura, así el
                // frente queda como una pieza satinada distinta (el corte que se busca).
                using (var gloss = new GraphicsPath())
                {
                    gloss.StartFigure();
                    gloss.AddLine(0, 0, w, 0);
                    gloss.AddLine(w, 0, w, h * 0.5758f);
                    gloss.AddBezier(w, h * 0.5758f, w * 0.7755f, h * 0.3788f, w * 0.5306f, h * 0.3182f, w * 0.3061f, h * 0.4545f);
                    gloss.AddBezier(w * 0.3061f, h * 0.4545f, w * 0.1837f, h * 0.5303f, w * 0.0816f, h * 0.5152f, 0, h * 0.4394f);
                    gloss.CloseFigure();
                    using var sheen = new GdiLinearGradientBrush(new RectangleF(0, 0, w, h * 0.58f), Color.FromArgb(46, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f)
                    {
                        InterpolationColors = new ColorBlend
                        {
                            Colors = new[] { Color.FromArgb(46, 255, 255, 255), Color.FromArgb(8, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) },
                            Positions = new[] { 0f, 0.45f, 1f }
                        }
                    };
                    g.FillPath(sheen, gloss);
                }
                using (var cool = new GdiLinearGradientBrush(new RectangleF(0, 0, w, h * 0.7273f), Color.FromArgb(0, 207, 226, 255), Color.FromArgb(0, 207, 226, 255), 0f)
                {
                    InterpolationColors = new ColorBlend
                    {
                        Colors = new[]
                        {
                            Color.FromArgb(0, 207, 226, 255), Color.FromArgb(24, 207, 226, 255),
                            Color.FromArgb(4, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)
                        },
                        Positions = new[] { 0f, 0.28f, 0.55f, 1f }
                    }
                })
                    g.FillRectangle(cool, 0, 0, w, h * 0.7273f);
                TopSheen(g, w, h, Color.FromArgb(20, 255, 255, 255), 0.34f);
                break;
            }
        }
    }

    /// <summary>
    /// Tejido 2×2 de fibra de carbono: celdas de 6 px lógicos que alternan dos hebras
    /// horizontales (claras, con brillo arriba) y dos verticales (más oscuras), con la
    /// laca y la caída de luz de la preview F1. El color sale de CardSkin.
    /// </summary>
    private static void PaintTwillWeave(Graphics g, FooterMaterial m, float w, float h, CardSkin.Palette skin)
    {
        Color p = skin.Plastic;
        float lum = Math.Clamp(skin.Luminance / 255f, 0f, 1f);
        float df = 1f - 0.45f * lum;
        float cool = 1f - lum;
        Color hi = MixC(LightC(p, 0.62f), Color.FromArgb(205, 220, 240), 0.50f * cool);
        Color hMid = MixC(LightC(p, 0.20f), Color.FromArgb(126, 141, 161), 0.38f * cool);
        Color hDark = MixC(DarkC(p, 0.36f * df), Color.FromArgb(32, 38, 47), 0.35f * cool);
        Color vMid = MixC(LightC(p, 0.06f), Color.FromArgb(96, 109, 126), 0.36f * cool);
        Color vDark = MixC(DarkC(p, 0.22f * df), Color.FromArgb(18, 22, 28), 0.32f * cool);

        const float cell = 6f;
        int cols = (int)Math.Ceiling(w / cell) + 1;
        int rows = (int)Math.Ceiling(h / cell) + 1;
        for (int row = 0; row < rows; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                bool horizontal = ((col + row) % 4) < 2;
                float x = col * cell, y = row * cell;
                if (horizontal)
                {
                    using (var fiber = Rounded(new RectangleF(x + 0.35f, y + 1.08f, 5.3f, 3.84f), 1.15f))
                    using (var brush = new SolidBrush(WithAlpha(hMid, 215)))
                        g.FillPath(brush, fiber);
                    using (var light = Rounded(new RectangleF(x + 0.8f, y + 1.48f, 4.4f, 1.1f), 0.55f))
                    using (var brush = new SolidBrush(WithAlpha(hi, 92)))
                        g.FillPath(brush, light);
                    using (var shade = new SolidBrush(WithAlpha(hDark, 150)))
                        g.FillRectangle(shade, x + 0.75f, y + 4.15f, 4.5f, 0.7f);
                }
                else
                {
                    using (var fiber = Rounded(new RectangleF(x + 1.08f, y + 0.35f, 3.84f, 5.3f), 1.15f))
                    using (var brush = new SolidBrush(WithAlpha(vMid, 200)))
                        g.FillPath(brush, fiber);
                    using (var light = Rounded(new RectangleF(x + 1.45f, y + 0.8f, 1.0f, 4.4f), 0.5f))
                    using (var brush = new SolidBrush(WithAlpha(hi, 58)))
                        g.FillPath(brush, light);
                    using (var shade = new SolidBrush(WithAlpha(vDark, 140)))
                        g.FillRectangle(shade, x + 4.2f, y + 0.75f, 0.65f, 4.5f);
                }
            }
        }
        using (var fall = new GdiLinearGradientBrush(new RectangleF(0, 0, w, h),
            Color.FromArgb(0, 0, 0, 0), Color.FromArgb(72, 0, 0, 0), 90f))
            g.FillRectangle(fall, 0, 0, w, h);
        using (var path = new GraphicsPath())
        {
            float cx = w * 0.62f, cy = h * 0.08f, rx = w * 0.34f, ry = Math.Max(h * 0.75f, 26f);
            path.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);
            using var clearcoat = new PathGradientBrush(path)
            {
                CenterColor = WithAlpha(MixC(LightC(p, 0.55f), Color.FromArgb(220, 234, 255), 0.40f * cool), 40),
                SurroundColors = new[] { Color.FromArgb(0, 255, 255, 255) }
            };
            g.FillPath(clearcoat, path);
        }
        TopSheen(g, w, h, Color.FromArgb(22, 255, 255, 255), 0.38f);
    }

    /// <summary>
    /// Contorno técnico del carbono forjado: X, cuadrados, triángulos y círculos finos,
    /// plateados y azul hielo, con una sombra corta para que floten sobre el chasis y la
    /// laca de la preview G2. En colores claros los trazos pasan a azul pizarra oscuro.
    /// </summary>
    private static void PaintForgedOutline(Graphics g, FooterMaterial m, float w, float h, CardSkin.Palette skin)
    {
        Color p = skin.Plastic;
        float lum = Math.Clamp(skin.Luminance / 255f, 0f, 1f);
        float cool = 1f - lum;
        bool lightSkin = skin.IsLight;
        Color silver = lightSkin
            ? MixC(DarkC(p, 0.42f), Color.FromArgb(62, 78, 102), 0.40f)
            : MixC(LightC(p, 0.60f), Color.FromArgb(214, 229, 251), 0.42f * cool);
        Color ice = lightSkin
            ? MixC(DarkC(p, 0.50f), Color.FromArgb(42, 88, 156), 0.55f)
            : MixC(LightC(p, 0.50f), Color.FromArgb(170, 206, 255), 0.75f * cool);
        Color deep = lightSkin
            ? MixC(DarkC(p, 0.58f), Color.FromArgb(30, 58, 105), 0.50f)
            : MixC(LightC(p, 0.25f), Color.FromArgb(126, 166, 228), 0.55f * cool);
        Color shadowColor = WithAlpha(Color.Black, lightSkin ? 34 : 78);

        float k = h / 66f;
        float top = 2.5f * k;
        float bottom = Math.Max(top + 4f * k, h * (float)(SeamY / 66.0) - 2f * k);
        int cols = Math.Max(2, (int)Math.Round(w / (74f * k)));
        const int rows = 4;
        float cw = w / cols;
        float ch = Math.Max(6f * k, (bottom - top) / rows);
        var rnd = new Random(829);
        using var shadowPen = new Pen(shadowColor, 1f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var mainPen = new Pen(Color.White, 1f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        for (int row = 0; row < rows; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                int count = rnd.NextDouble() < 0.22 ? 2 : 1;
                for (int n = 0; n < count; n++)
                {
                    float x = (col + 0.5f) * cw + ((float)rnd.NextDouble() - 0.5f) * cw * 0.6f;
                    float y = top + (row + 0.5f) * ch + ((float)rnd.NextDouble() - 0.5f) * ch * 0.55f;
                    float size = (n == 0 ? 4.8f + (float)rnd.NextDouble() * 6.8f : 2.8f + (float)rnd.NextDouble() * 3.2f) * k;
                    size = Math.Max(2.2f, size);
                    float rot = (float)(rnd.NextDouble() * 360.0);
                    float qKind = (float)rnd.NextDouble();
                    int kind = qKind < 0.27f ? 0 : qKind < 0.52f ? 1 : qKind < 0.76f ? 2 : 3;
                    float qColor = (float)rnd.NextDouble();
                    Color color = qColor < 0.50f ? silver : qColor < 0.86f ? ice : deep;
                    int alpha = (int)((0.22f + (float)rnd.NextDouble() * 0.28f) * 255f);
                    float stroke = Math.Max(0.6f, (0.82f + (float)rnd.NextDouble() * 0.34f) * k);
                    if (lightSkin) alpha = Math.Min(255, alpha + 18);
                    x = Math.Clamp(x, 4f * k, Math.Max(4f * k, w - 4f * k));
                    y = Math.Clamp(y, top, bottom);
                    shadowPen.Width = stroke;
                    DrawOutlineMotif(g, kind, x, y + 0.9f * k, size, rot, shadowPen);
                    mainPen.Color = WithAlpha(color, alpha);
                    mainPen.Width = stroke;
                    DrawOutlineMotif(g, kind, x, y, size, rot, mainPen);
                }
            }
        }
        using (var path = new GraphicsPath())
        {
            float cx = w * 0.62f, cy = h * 0.08f, rx = w * 0.34f, ry = Math.Max(h * 0.75f, 26f);
            path.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);
            using var clearcoat = new PathGradientBrush(path)
            {
                CenterColor = WithAlpha(MixC(LightC(p, 0.55f), Color.FromArgb(220, 236, 255), 0.45f * cool), lightSkin ? 24 : 30),
                SurroundColors = new[] { Color.FromArgb(0, 255, 255, 255) }
            };
            g.FillPath(clearcoat, path);
        }
        TopSheen(g, w, h, Color.FromArgb(lightSkin ? 12 : 19, 255, 255, 255), 0.36f);
    }

    /// <summary>Dibuja un motivo de contorno (0 X, 1 cuadrado, 2 triángulo, 3 círculo) centrado en x,y.</summary>
    private static void DrawOutlineMotif(Graphics g, int kind, float x, float y, float size, float rotation, Pen pen)
    {
        var state = g.Save();
        try
        {
            g.TranslateTransform(x, y);
            if (rotation != 0f) g.RotateTransform(rotation);
            switch (kind)
            {
                case 1:
                    using (var path = Rounded(new RectangleF(-size / 2f, -size / 2f, size, size), size * 0.14f))
                        g.DrawPath(pen, path);
                    break;
                case 2:
                    using (var path = new GraphicsPath())
                    {
                        float th = size * 0.56f;
                        path.AddPolygon(new[]
                        {
                            new PointF(0, -th),
                            new PointF(th * 0.92f, th * 0.72f),
                            new PointF(-th * 0.92f, th * 0.72f)
                        });
                        g.DrawPath(pen, path);
                    }
                    break;
                case 3:
                    g.DrawEllipse(pen, -size / 2f, -size / 2f, size, size);
                    break;
                default:
                    float a = size * 0.45f;
                    g.DrawLine(pen, -a, -a, a, a);
                    g.DrawLine(pen, a, -a, -a, a);
                    break;
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    private static void TopSheen(Graphics g, float w, float h, Color top, float heightFraction)
    {
        using var sheen = new GdiLinearGradientBrush(new RectangleF(0, 0, w, h * heightFraction), top, WithAlpha(top, 0), 90f);
        g.FillRectangle(sheen, 0, 0, w, h * heightFraction);
    }

    private static Color MixC(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(255,
            (int)MathF.Round(a.R + (b.R - a.R) * t),
            (int)MathF.Round(a.G + (b.G - a.G) * t),
            (int)MathF.Round(a.B + (b.B - a.B) * t));
    }

    /// <summary>Mezcla hacia un blanco frío: los brillos del chasis no amarillean.</summary>
    private static Color LightC(Color c, float t) => MixC(c, Color.FromArgb(238, 242, 250), t);

    /// <summary>Mezcla hacia negro puro (no multiplica: un claro se oscurece de forma pareja).</summary>
    private static Color DarkC(Color c, float t) => MixC(c, Color.Black, t);

    private static Color WithAlpha(Color c, int alpha) =>
        Color.FromArgb(Math.Clamp(alpha, 0, 255), c.R, c.G, c.B);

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
