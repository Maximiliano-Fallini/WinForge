namespace WinForge.Component.Benchmark;

/// <summary>
/// Tokens visuales de la página del componente: un solo diseño fijo, de pestañas (una pestaña por
/// escena) con el contenido debajo. NO hay colores acá: todos los pinceles salen de
/// <see cref="AppBridge.Brush"/> y del tema claro/oscuro de la app. La tipografía es siempre la de
/// la app; el diseño no se elige desde la página.
/// </summary>
internal sealed record BenchmarkUiStyle(
    double CardRadius,
    double ControlRadius,
    double CardPadding,
    double PageMargin,
    double PageSpacing,
    double CardSpacing,
    double LabelColumnWidth,
    double TitleSize,
    double SubtitleSize,
    double SectionTitleSize,
    double BodySize,
    double HintSize,
    double RowLabelSize,
    double CardBorder,
    bool StackLabels,
    double ButtonPaddingX,
    double ButtonPaddingY);

internal static class BenchmarkUiStyles
{
    public static BenchmarkUiStyle Default { get; } = new(
        CardRadius: 8, ControlRadius: 6, CardPadding: 16, PageMargin: 22, PageSpacing: 12, CardSpacing: 10,
        LabelColumnWidth: 200, TitleSize: 22, SubtitleSize: 13, SectionTitleSize: 14,
        BodySize: 12, HintSize: 12, RowLabelSize: 13, CardBorder: 1,
        StackLabels: false, ButtonPaddingX: 14, ButtonPaddingY: 7);
}
