using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace WinForge.Component.ProcesosVivos;

/// <summary>
/// Barrido de luz para los esqueletos de carga: envuelve al esqueleto en un Grid y le
/// superpone una banda clara que lo cruza en bucle (el mismo efecto del esqueleto de la
/// Workshop). Usa una sola animación de transformación, barata para la GPU, y se recorta
/// al tamaño del esqueleto (con sus esquinas redondeadas si es una card). <see cref="Detach"/>
/// devuelve el esqueleto a su lugar original.
/// </summary>
internal static class SkeletonShimmer
{
    internal sealed class Handle
    {
        internal FrameworkElement Host = null!;
        internal Grid Wrapper = null!;
        internal Border Sweep = null!;
        internal Storyboard? Storyboard;
        internal Thickness OriginalMargin;
        internal long VisibilityToken;
        internal bool Started;
        internal SizeChangedEventHandler? SizeChangedHandler;
        internal RoutedEventHandler? LoadedHandler;
    }

    internal static Handle? Attach(FrameworkElement host)
    {
        try
        {
            if (host.Parent is not Panel parent) return null;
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
                Width = 240,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                Opacity = 0.16,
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
            var transform = new TranslateTransform();
            sweep.RenderTransform = transform;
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

            SizeChangedEventHandler sizeChanged = (_, e) => UpdateClip(e.NewSize.Width, e.NewSize.Height);
            handle.SizeChangedHandler = sizeChanged;
            wrapper.SizeChanged += sizeChanged;

            var animation = new DoubleAnimation
            {
                From = -120,
                To = 1800,
                Duration = new Duration(TimeSpan.FromSeconds(1.2)),
                RepeatBehavior = RepeatBehavior.Forever
            };
            Storyboard.SetTarget(animation, transform);
            Storyboard.SetTargetProperty(animation, "X");
            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            handle.Storyboard = storyboard;

            // El barrido solo arranca con el esqueleto ya cargado en la ventana. Si el
            // Storyboard empieza antes (primer ingreso a la página, elemento todavía sin
            // cargar), la animación no corre y el skeleton queda sin brillo hasta el
            // siguiente ingreso. El clip se aplica antes del primer cuadro visible.
            RoutedEventHandler loaded = (_, _) =>
            {
                UpdateClip(wrapper.ActualWidth, wrapper.ActualHeight);
                if (handle.Started) return;
                handle.Started = true;
                try { storyboard.Begin(); } catch { }
            };
            handle.LoadedHandler = loaded;
            wrapper.Loaded += loaded;
            if (wrapper.IsLoaded) loaded(wrapper, new RoutedEventArgs());
            return handle;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Engancha el barrido a cada card y a cada grupo de esqueletos que haya dentro de
    /// <paramref name="root"/>, en vez de barrer todo el contenedor de una sola vez. Así
    /// la luz queda recortada dentro de cada div y de cada esqueleto, y no se ve sobre
    /// los huecos ni sobre el fondo de la página.
    /// </summary>
    internal static List<Handle> AttachContent(FrameworkElement root)
    {
        var handles = new List<Handle>();
        var targets = new List<FrameworkElement>();
        try
        {
            foreach (var child in ChildrenOf(root))
                Collect(child);

            foreach (var target in targets)
                if (Attach(target) is { } handle)
                    handles.Add(handle);
        }
        catch
        {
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

    internal static void Detach(Handle? handle)
    {
        if (handle == null) return;
        try { handle.Storyboard?.Stop(); } catch { }
        try
        {
            handle.Host.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, handle.VisibilityToken);
            if (handle.SizeChangedHandler != null)
                handle.Wrapper.SizeChanged -= handle.SizeChangedHandler;
            if (handle.LoadedHandler != null)
                handle.Wrapper.Loaded -= handle.LoadedHandler;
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
