using System;
using System.Collections.Generic;
using System.Linq;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Benchmark;

/// <summary>
/// Tokens visuales de UN diseño de la página del componente: radios, rellenos, tipografía y cómo se
/// acomodan las etiquetas de cada opción. NO hay colores acá: todos los pinceles siguen saliendo de
/// <see cref="AppBridge.Brush"/>, así que cualquier diseño respeta el tema claro/oscuro de la app.
/// </summary>
/// <param name="Id">Id estable (el que se guarda en los ajustes).</param>
/// <param name="LabelKey">Nombre visible (texto fuente, lo traduce el motor i18n).</param>
/// <param name="DescriptionKey">Explicación corta del diseño, para la línea de abajo del desplegable.</param>
internal sealed record BenchmarkUiStyle(
    string Id,
    string LabelKey,
    string DescriptionKey,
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
    double LiveValueSize,
    double LiveLabelSize,
    double BodySize,
    double HintSize,
    double RowLabelSize,
    double CardBorder,
    bool StackLabels,
    string FontFamily,
    double ButtonPaddingX,
    double ButtonPaddingY);

/// <summary>
/// Los 10 diseños de la página del benchmark. Son datos: la página los aplica sobre los mismos
/// controles (no se reconstruye nada), así que cambiar de diseño no toca la configuración elegida,
/// ni el idioma, ni una corrida en curso.
/// </summary>
internal static class BenchmarkUiStyles
{
    /// <summary>Diseño de siempre: el que la página tenía antes de existir esta lista.</summary>
    public const string DefaultId = "clasico";

    public static IReadOnlyList<BenchmarkUiStyle> All { get; } = new BenchmarkUiStyle[]
    {
        new("clasico", "Clásico",
            "El diseño de siempre: tarjetas redondeadas, etiquetas a la izquierda y tipografía del sistema.",
            CardRadius: 10, ControlRadius: 6, CardPadding: 16, PageMargin: 24, PageSpacing: 14, CardSpacing: 10,
            LabelColumnWidth: 220, TitleSize: 18, SubtitleSize: 12, SectionTitleSize: 14, LiveValueSize: 26,
            LiveLabelSize: 12, BodySize: 12, HintSize: 12, RowLabelSize: 13, CardBorder: 1,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 16, ButtonPaddingY: 8),

        new("compacto", "Compacto",
            "Mismo orden que el clásico pero con menos aire: ideal para ventanas chicas. Todo entra de un vistazo.",
            CardRadius: 6, ControlRadius: 4, CardPadding: 10, PageMargin: 12, PageSpacing: 8, CardSpacing: 6,
            LabelColumnWidth: 170, TitleSize: 15, SubtitleSize: 11, SectionTitleSize: 12, LiveValueSize: 20,
            LiveLabelSize: 11, BodySize: 11, HintSize: 11, RowLabelSize: 12, CardBorder: 1,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 10, ButtonPaddingY: 5),

        new("amplio", "Amplio",
            "Tarjetas grandes, muy redondeadas y con aire: se lee cómodo en monitores grandes.",
            CardRadius: 18, ControlRadius: 10, CardPadding: 26, PageMargin: 34, PageSpacing: 24, CardSpacing: 16,
            LabelColumnWidth: 280, TitleSize: 26, SubtitleSize: 14, SectionTitleSize: 18, LiveValueSize: 34,
            LiveLabelSize: 13, BodySize: 14, HintSize: 13, RowLabelSize: 14, CardBorder: 1,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 20, ButtonPaddingY: 12),

        new("plano", "Plano",
            "Sin bordes ni esquinas: secciones lisas separadas solo por el espacio, al estilo de un panel moderno.",
            CardRadius: 0, ControlRadius: 0, CardPadding: 12, PageMargin: 18, PageSpacing: 10, CardSpacing: 8,
            LabelColumnWidth: 200, TitleSize: 17, SubtitleSize: 12, SectionTitleSize: 13, LiveValueSize: 24,
            LiveLabelSize: 12, BodySize: 12, HintSize: 12, RowLabelSize: 13, CardBorder: 0,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 14, ButtonPaddingY: 7),

        new("contorno", "Contorno",
            "Tarjetas casi rectas con borde marcado (2 px): look técnico y firme, sin rellenos visuales extra.",
            CardRadius: 4, ControlRadius: 2, CardPadding: 14, PageMargin: 20, PageSpacing: 12, CardSpacing: 8,
            LabelColumnWidth: 230, TitleSize: 19, SubtitleSize: 12, SectionTitleSize: 14, LiveValueSize: 26,
            LiveLabelSize: 12, BodySize: 12, HintSize: 12, RowLabelSize: 13, CardBorder: 2,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 14, ButtonPaddingY: 7),

        new("terminal", "Terminal",
            "Tipografía monoespaciada y esquinas rectas: se lee como un panel de diagnóstico.",
            CardRadius: 0, ControlRadius: 0, CardPadding: 12, PageMargin: 16, PageSpacing: 8, CardSpacing: 6,
            LabelColumnWidth: 200, TitleSize: 15, SubtitleSize: 11, SectionTitleSize: 12, LiveValueSize: 22,
            LiveLabelSize: 11, BodySize: 12, HintSize: 11, RowLabelSize: 12, CardBorder: 1,
            StackLabels: false, FontFamily: "Cascadia Mono, Consolas", ButtonPaddingX: 10, ButtonPaddingY: 5),

        new("revista", "Revista",
            "Título grande con tipografía con remates, etiquetas arriba de cada control y mucho aire: portada de revista.",
            CardRadius: 16, ControlRadius: 8, CardPadding: 24, PageMargin: 40, PageSpacing: 28, CardSpacing: 18,
            LabelColumnWidth: 260, TitleSize: 34, SubtitleSize: 15, SectionTitleSize: 20, LiveValueSize: 40,
            LiveLabelSize: 13, BodySize: 13, HintSize: 13, RowLabelSize: 13, CardBorder: 1,
            StackLabels: true, FontFamily: "Georgia", ButtonPaddingX: 20, ButtonPaddingY: 10),

        new("minimal", "Minimal",
            "Lo justo: sin bordes, rellenos chicos y texto chico. La configuración ocupa casi toda la pantalla.",
            CardRadius: 0, ControlRadius: 0, CardPadding: 6, PageMargin: 14, PageSpacing: 8, CardSpacing: 4,
            LabelColumnWidth: 190, TitleSize: 16, SubtitleSize: 11, SectionTitleSize: 12, LiveValueSize: 22,
            LiveLabelSize: 11, BodySize: 11, HintSize: 11, RowLabelSize: 11, CardBorder: 0,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 12, ButtonPaddingY: 6),

        new("ficha", "Ficha técnica",
            "Columna de etiquetas ancha y filas apretadas: cada número del informe y cada opción quedan alineados como una ficha.",
            CardRadius: 8, ControlRadius: 4, CardPadding: 14, PageMargin: 18, PageSpacing: 10, CardSpacing: 6,
            LabelColumnWidth: 300, TitleSize: 17, SubtitleSize: 11, SectionTitleSize: 13, LiveValueSize: 24,
            LiveLabelSize: 11, BodySize: 11, HintSize: 11, RowLabelSize: 12, CardBorder: 1,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 12, ButtonPaddingY: 6),

        new("apilado", "Apilado",
            "Etiquetas arriba de cada control, tarjetas angostas y compactas: todo se lee de arriba hacia abajo.",
            CardRadius: 4, ControlRadius: 3, CardPadding: 10, PageMargin: 16, PageSpacing: 8, CardSpacing: 6,
            LabelColumnWidth: 200, TitleSize: 16, SubtitleSize: 11, SectionTitleSize: 12, LiveValueSize: 22,
            LiveLabelSize: 11, BodySize: 11, HintSize: 11, RowLabelSize: 11, CardBorder: 1,
            StackLabels: true, FontFamily: "", ButtonPaddingX: 10, ButtonPaddingY: 5)
    };

    public static BenchmarkUiStyle Default => Find(DefaultId) ?? All[0];

    public static BenchmarkUiStyle? Find(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Guarda el diseño elegido en los ajustes de la app (clave <c>benchmark.uistyle</c>). Sin app
/// anfitriona no hay ajustes y la página arranca con el diseño de siempre.
/// </summary>
internal static class BenchmarkUiStyleStore
{
    private const string Key = "benchmark.uistyle";

    public static BenchmarkUiStyle Load()
    {
        try
        {
            string? id = AppBridge.GetService<ISettingsService>()?.Get<string>(Key);
            return BenchmarkUiStyles.Find(id) ?? BenchmarkUiStyles.Default;
        }
        catch { return BenchmarkUiStyles.Default; }
    }

    public static void Save(BenchmarkUiStyle style)
    {
        try
        {
            var settings = AppBridge.GetService<ISettingsService>();
            if (settings == null) return;
            settings.Set(Key, style.Id);
            settings.Save();
        }
        catch { }
    }
}
