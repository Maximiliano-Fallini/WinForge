using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace WinForge.Component.ProcesosVivos;

/// <summary>
/// Barrido de luz para los esqueletos de carga: envuelve al esqueleto en un Grid y le
/// superpone una banda clara que lo cruza en bucle (el mismo efecto del esqueleto de la
/// Workshop). Usa una sola animación de transformación, barata para la GPU, y se recorta
/// al tamaño del esqueleto. <see cref="Detach"/> devuelve el esqueleto a su lugar original.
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

            var handle = new Handle { Host = host, Wrapper = wrapper, OriginalMargin = host.Margin };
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

            wrapper.SizeChanged += (_, e) =>
                wrapper.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };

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
            // Storyboard empieza antes (elemento todavía sin cargar), la animación no
            // corre y el skeleton queda sin brillo.
            if (wrapper.IsLoaded)
            {
                storyboard.Begin();
            }
            else
            {
                void OnLoaded(object sender, RoutedEventArgs e)
                {
                    wrapper.Loaded -= OnLoaded;
                    try { storyboard.Begin(); } catch { }
                }
                wrapper.Loaded += OnLoaded;
            }
            return handle;
        }
        catch
        {
            return null;
        }
    }

    internal static void Detach(Handle? handle)
    {
        if (handle == null) return;
        try { handle.Storyboard?.Stop(); } catch { }
        try
        {
            handle.Host.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, handle.VisibilityToken);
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
}
