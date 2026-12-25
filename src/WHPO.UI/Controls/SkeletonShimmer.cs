using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace WHPO_UI.Controls;

/// <summary>
/// Barrido de luz para los esqueletos de carga: envuelve al esqueleto en un Grid y le
/// superpone una banda clara que lo cruza en bucle. Usa una animación de composición
/// (Offset del visual de la banda), que corre aunque el elemento todavía no tenga
/// namescope, y se recorta al tamaño del esqueleto (con sus esquinas redondeadas si es
/// una card). <see cref="Detach"/> devuelve el esqueleto a su lugar original.
/// </summary>
public static class SkeletonShimmer
{
    private const double BandWidth = 300;
    private const double SweepFrom = -200;
    private const double SweepTo = 2200;

    // Diagnóstico: solo escribe si el ajuste "Logs de desarrollo" está encendido, y con tope
    // de tamaño (se borra al pasar el tope) para no llenar el disco en producción.
    private const long MaxLogBytes = 128 * 1024;
    private static void Log(string message)
    {
        try
        {
            if (!WHPO.Core.Services.LoggingService.IsDeveloperLoggingEnabled()) return;
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WHPO");
            System.IO.Directory.CreateDirectory(dir);
            var path = System.IO.Path.Combine(dir, "shimmer.log");
            var fi = new System.IO.FileInfo(path);
            if (fi.Exists && fi.Length > MaxLogBytes) fi.Delete();
            System.IO.File.AppendAllText(path,
                $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    public sealed class Handle
    {
        internal FrameworkElement Host = null!;
        internal Grid Wrapper = null!;
        internal Border Sweep = null!;
        internal Visual? Visual;
        internal Thickness OriginalMargin;
        internal long VisibilityToken;
        internal bool Started;
        internal SizeChangedEventHandler? SizeChangedHandler;
        internal RoutedEventHandler? LoadedHandler;
    }

    public static Handle? Attach(FrameworkElement host)
    {
        try
        {
            if (host.Parent is not Panel parent) return null;
            Log($"Attach {host.GetType().Name} parent={parent.GetType().Name} parentLoaded={parent.IsLoaded}");
            int index = parent.Children.IndexOf(host);
            if (index < 0) return null;

            var wrapper = new Grid
            {
                HorizontalAlignment = host.HorizontalAlignment,
                VerticalAlignment = host.VerticalAlignment,
                Margin = host.Margin
            };
            Grid.SetRow(wrapper, Grid.GetRow(host));
            Grid.SetColumn(wrapper, Grid.GetColumn(host));
            Grid.SetRowSpan(wrapper, Grid.GetRowSpan(host));
            Grid.SetColumnSpan(wrapper, Grid.GetColumnSpan(host));

            var handle = new Handle
            {
                Host = host,
                Wrapper = wrapper,
                OriginalMargin = host.Margin
            };
            host.Margin = new Thickness(0);

            var sweep = new Border
            {
                Width = BandWidth,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                Opacity = 0.28,
                Background = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0.5),
                    EndPoint = new Windows.Foundation.Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop { Color = Microsoft.UI.Colors.Transparent, Offset = 0 },
                        new GradientStop { Color = Microsoft.UI.Colors.White, Offset = 0.5 },
                        new GradientStop { Color = Microsoft.UI.Colors.Transparent, Offset = 1 }
                    }
                }
            };
            handle.Sweep = sweep;

            // La banda sigue la visibilidad del esqueleto: si el esqueleto se oculta sin
            // detener el barrido, el destello no queda flotando sobre el contenido real.
            sweep.Visibility = host.Visibility;
            handle.VisibilityToken = host.RegisterPropertyChangedCallback(
                UIElement.VisibilityProperty,
                (_, _) => sweep.Visibility = host.Visibility);

            parent.Children.RemoveAt(index);
            wrapper.Children.Add(host);
            wrapper.Children.Add(sweep);
            parent.Children.Insert(index, wrapper);

            void UpdateClip(double width, double height)
            {
                if (width <= 0 || height <= 0)
                {
                    wrapper.Clip = null;
                    return;
                }
                wrapper.Clip = new RectangleGeometry
                {
                    Rect = new Windows.Foundation.Rect(0, 0, width, height)
                };
            }

            SizeChangedEventHandler sizeChanged = (_, e) =>
            {
                Log($"SizeChanged {e.NewSize.Width:F0}x{e.NewSize.Height:F0}");
                UpdateClip(e.NewSize.Width, e.NewSize.Height);
                // Si el primer intento de arranque falló (visual todavía no listo), el primer
                // tamaño real es un buen momento para reintentarlo.
                Start();
            };
            handle.SizeChangedHandler = sizeChanged;
            wrapper.SizeChanged += sizeChanged;

            // El barrido arranca cuando el esqueleto ya está cargado en la ventana: antes de
            // eso el elemento no tiene visual de composición y la animación no corre.
            void Start()
            {
                if (handle.Started) return;
                try
                {
                    var visual = ElementCompositionPreview.GetElementVisual(sweep);
                    var compositor = visual.Compositor;
                    var animation = compositor.CreateVector3KeyFrameAnimation();
                    animation.InsertKeyFrame(0f, new Vector3((float)SweepFrom, 0f, 0f));
                    animation.InsertKeyFrame(0.5f, new Vector3((float)SweepTo, 0f, 0f));
                    animation.InsertKeyFrame(1f, new Vector3((float)SweepTo, 0f, 0f));
                    animation.Duration = TimeSpan.FromSeconds(1.5);
                    animation.IterationBehavior = AnimationIterationBehavior.Forever;
                    visual.StartAnimation("Offset", animation);
                    handle.Visual = visual;
                    handle.Started = true;
                    Log("Start OK");
                }
                catch (Exception ex)
                {
                    Log($"Start FAIL: {ex.GetType().Name}: {ex.Message}");
                }
            }

            RoutedEventHandler loaded = (_, _) =>
            {
                Log($"Loaded wrapperSize={wrapper.ActualWidth:F0}x{wrapper.ActualHeight:F0}");
                UpdateClip(wrapper.ActualWidth, wrapper.ActualHeight);
                Start();
            };
            handle.LoadedHandler = loaded;
            wrapper.Loaded += loaded;
            if (wrapper.IsLoaded || parent.IsLoaded)
            {
                // El esqueleto ya está en la ventana: el visual de composición existe en el
                // acto y el barrido arranca ya, sin esperar un Loaded que puede no volver a
                // dispararse (el wrapper se acaba de crear).
                loaded(wrapper, new RoutedEventArgs());
            }
            return handle;
        }
        catch (Exception ex)
        {
            Log($"Attach FAIL: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Engancha el barrido a cada card y a cada grupo de esqueletos que haya dentro de
    /// <paramref name="root"/>, en vez de barrer todo el contenedor de una sola vez. Así
    /// la luz queda recortada dentro de cada div y de cada esqueleto, y no se ve sobre
    /// los huecos ni sobre el fondo de la página.
    /// </summary>
    public static List<Handle> AttachContent(FrameworkElement root)
    {
        var handles = new List<Handle>();
        var targets = new List<FrameworkElement>();
        try
        {
            foreach (var child in ChildrenOf(root))
                Collect(child);

            Log($"AttachContent root={root.GetType().Name} targets={targets.Count} [{string.Join(", ", targets.Select(t => t.GetType().Name))}]");
            foreach (var target in targets)
                if (Attach(target) is { } handle)
                    handles.Add(handle);
        }
        catch (Exception ex)
        {
            Log($"AttachContent FAIL: {ex.GetType().Name}: {ex.Message}");
            // Si falla el recorrido, se devuelven los handles ya creados para poder soltarlos.
        }
        return handles;

        void Collect(FrameworkElement element)
        {
            if (element.Visibility == Visibility.Collapsed) return;
            if (element is Border border && IsCard(border))
            {
                targets.Add(border);
                return;
            }
            if (element is Panel panel)
            {
                if (panel.Children.Count == 0) return;
                if (!ContainsCard(panel))
                {
                    targets.Add(panel);
                    return;
                }
                foreach (var child in ChildrenOf(panel))
                    Collect(child);
                return;
            }
            if (element is Border borderWithChild && borderWithChild.Child is FrameworkElement borderChild)
            {
                Collect(borderChild);
                return;
            }
            if (element is ContentControl contentControl && contentControl.Content is FrameworkElement content)
            {
                Collect(content);
                return;
            }
            if (element is ScrollViewer scrollViewer && scrollViewer.Content is FrameworkElement scrollContent)
                Collect(scrollContent);
        }
    }

    public static void Detach(Handle? handle)
    {
        if (handle == null) return;
        Log($"Detach started={handle.Started}");
        try { handle.Visual?.StopAnimation("Offset"); } catch { }
        try
        {
            handle.Host.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, handle.VisibilityToken);
            if (handle.SizeChangedHandler != null)
                handle.Wrapper.SizeChanged -= handle.SizeChangedHandler;
            if (handle.LoadedHandler != null)
                handle.Wrapper.Loaded -= handle.LoadedHandler;
            handle.Visual = null;
            handle.Wrapper.Children.Remove(handle.Host);
            handle.Host.Margin = handle.OriginalMargin;
            handle.Wrapper.Clip = null;
            if (handle.Wrapper.Parent is Panel parent)
            {
                int index = parent.Children.IndexOf(handle.Wrapper);
                handle.Wrapper.Children.Clear();
                if (index >= 0)
                {
                    parent.Children.RemoveAt(index);
                    parent.Children.Insert(index, handle.Host);
                }
            }
        }
        catch { }
    }

    private static bool IsCard(Border border)
    {
        if (border.Child == null || border.Background == null) return false;
        if (border.CornerRadius.TopLeft <= 0 && border.CornerRadius.TopRight <= 0
            && border.CornerRadius.BottomLeft <= 0 && border.CornerRadius.BottomRight <= 0)
            return false;
        return border.Background is not SolidColorBrush solid || solid.Color.A != 0;
    }

    private static bool ContainsCard(DependencyObject root)
    {
        foreach (var child in ChildrenOf(root))
        {
            if (child is Border border && IsCard(border)) return true;
            if (ContainsCard(child)) return true;
        }
        return false;
    }

    private static IEnumerable<FrameworkElement> ChildrenOf(DependencyObject node)
    {
        switch (node)
        {
            case Panel panel:
                foreach (var child in panel.Children.OfType<FrameworkElement>())
                    yield return child;
                break;
            case Border border when border.Child is FrameworkElement child:
                yield return child;
                break;
            case ContentControl contentControl when contentControl.Content is FrameworkElement content:
                yield return content;
                break;
            case ScrollViewer scrollViewer when scrollViewer.Content is FrameworkElement scrollContent:
                yield return scrollContent;
                break;
        }
    }

}
