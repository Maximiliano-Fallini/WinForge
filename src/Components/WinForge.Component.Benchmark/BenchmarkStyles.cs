using System;
using System.Collections.Generic;
using System.Linq;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Benchmark;

/// <summary>
/// Cómo se ORDENA y se AGRUPA el contenido de la página. No es cosmética: cada tipo arma la página
/// con otra estructura (columnas, pestañas, barra de mando, pasos…) y cambia dónde queda cada
/// sección, no solo cuánto aire hay entre ellas. Las métricas en vivo no están en la página: se
/// muestran en la franja sobre la escena (ver Host/MetricsHud.cs).
/// </summary>
internal enum BenchmarkPageLayout
{
    /// <summary>Una columna con todas las tarjetas en el orden de siempre.</summary>
    Clasico,
    /// <summary>Dos columnas: configuración a la izquierda, resultado e historial a la derecha.</summary>
    PanelDoble,
    /// <summary>Pestañas: Corrida, Gráficos y Resultados; se ve solo la elegida.</summary>
    Pestanas,
    /// <summary>Barra arriba con lo esencial y el botón de iniciar; abajo el resto en dos columnas.</summary>
    BarraMando,
    /// <summary>Secciones numeradas como un asistente: 01 configuración, 02 gráficos…</summary>
    Pasos,
    /// <summary>Empieza por el resultado; la configuración y los gráficos van después.</summary>
    Instrumentos,
    /// <summary>Encabezado editorial y dos columnas tipo artículo con tipografía con remates.</summary>
    Revista,
    /// <summary>Hoja de datos: configuración y gráficos en una sola tabla densa.</summary>
    Ficha,
    /// <summary>Bloques de distinto tamaño: configuración y gráficos lado a lado, resultado a todo lo ancho.</summary>
    Mosaico,
    /// <summary>Monoespaciada y con títulos ›; empieza por el resultado y deja la configuración al final.</summary>
    Consola
}

/// <summary>
/// Tokens visuales de UN diseño de la página del componente: qué layout usa, radios, rellenos y
/// tipografía. NO hay colores acá: todos los pinceles siguen saliendo de
/// <see cref="AppBridge.Brush"/>, así que cualquier diseño respeta el tema claro/oscuro de la app.
/// </summary>
internal sealed record BenchmarkUiStyle(
    string Id,
    string LabelKey,
    string DescriptionKey,
    BenchmarkPageLayout Kind,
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
    string FontFamily,
    double ButtonPaddingX,
    double ButtonPaddingY);

/// <summary>
/// Los 10 diseños de la página del benchmark. Cada uno tiene una ESTRUCTURA distinta: cambia el
/// orden de las secciones, cómo se agrupan y cómo se acomodan las etiquetas. La página se rearma
/// al cambiar de diseño con los mismos controles, así que no se pierde lo elegido ni el idioma.
/// </summary>
internal static class BenchmarkUiStyles
{
    /// <summary>Diseño de siempre: el que la página tenía antes de existir esta lista.</summary>
    public const string DefaultId = "clasico";

    public static IReadOnlyList<BenchmarkUiStyle> All { get; } = new BenchmarkUiStyle[]
    {
        new("clasico", "Clásico",
            "Una columna con todas las secciones en orden: configuración, gráficos, resultado e historial. Etiquetas a la izquierda.",
            BenchmarkPageLayout.Clasico,
            CardRadius: 10, ControlRadius: 6, CardPadding: 16, PageMargin: 24, PageSpacing: 14, CardSpacing: 10,
            LabelColumnWidth: 220, TitleSize: 18, SubtitleSize: 12, SectionTitleSize: 14,
            BodySize: 12, HintSize: 12, RowLabelSize: 13, CardBorder: 1,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 16, ButtonPaddingY: 8),

        new("panel", "Panel doble",
            "Dos columnas fijas: a la izquierda se configura la corrida y se eligen los gráficos; a la derecha se ve el resultado y el historial.",
            BenchmarkPageLayout.PanelDoble,
            CardRadius: 8, ControlRadius: 5, CardPadding: 14, PageMargin: 20, PageSpacing: 12, CardSpacing: 8,
            LabelColumnWidth: 150, TitleSize: 17, SubtitleSize: 12, SectionTitleSize: 13,
            BodySize: 12, HintSize: 11, RowLabelSize: 12, CardBorder: 1,
            StackLabels: true, FontFamily: "", ButtonPaddingX: 12, ButtonPaddingY: 6),

        new("pestanas", "Pestañas",
            "Tres pestañas arriba (Corrida, Gráficos, Resultados): se ve solo la sección elegida, sin bajar por toda la página.",
            BenchmarkPageLayout.Pestanas,
            CardRadius: 8, ControlRadius: 6, CardPadding: 16, PageMargin: 22, PageSpacing: 12, CardSpacing: 10,
            LabelColumnWidth: 200, TitleSize: 18, SubtitleSize: 12, SectionTitleSize: 14,
            BodySize: 12, HintSize: 12, RowLabelSize: 13, CardBorder: 1,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 14, ButtonPaddingY: 7),

        new("barra", "Barra de mando",
            "Arriba, una barra con API, escena, duración, presentación y el botón de iniciar. Abajo, gráficos a la izquierda y resultado con historial a la derecha.",
            BenchmarkPageLayout.BarraMando,
            CardRadius: 6, ControlRadius: 4, CardPadding: 12, PageMargin: 16, PageSpacing: 10, CardSpacing: 8,
            LabelColumnWidth: 170, TitleSize: 16, SubtitleSize: 11, SectionTitleSize: 13,
            BodySize: 11, HintSize: 11, RowLabelSize: 11, CardBorder: 1,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 12, ButtonPaddingY: 6),

        new("pasos", "Pasos",
            "Secciones numeradas de arriba hacia abajo como un asistente: 01 configuración, 02 gráficos, 03 resultado y 04 historial, con el número grande al costado.",
            BenchmarkPageLayout.Pasos,
            CardRadius: 10, ControlRadius: 6, CardPadding: 16, PageMargin: 24, PageSpacing: 12, CardSpacing: 8,
            LabelColumnWidth: 210, TitleSize: 18, SubtitleSize: 12, SectionTitleSize: 15,
            BodySize: 12, HintSize: 12, RowLabelSize: 13, CardBorder: 1,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 14, ButtonPaddingY: 7),

        new("instrumentos", "Instrumentos",
            "Empieza por el resultado de la última corrida; después la configuración y los gráficos con las etiquetas arriba de cada control, y el historial al final.",
            BenchmarkPageLayout.Instrumentos,
            CardRadius: 4, ControlRadius: 4, CardPadding: 16, PageMargin: 20, PageSpacing: 12, CardSpacing: 10,
            LabelColumnWidth: 200, TitleSize: 17, SubtitleSize: 12, SectionTitleSize: 13,
            BodySize: 12, HintSize: 12, RowLabelSize: 12, CardBorder: 1,
            StackLabels: true, FontFamily: "", ButtonPaddingX: 14, ButtonPaddingY: 7),

        new("revista", "Revista",
            "Encabezado grande con tipografía con remates y dos columnas tipo artículo: gráficos, resultado e historial a la izquierda; configuración y selector de diseño a la derecha.",
            BenchmarkPageLayout.Revista,
            CardRadius: 14, ControlRadius: 8, CardPadding: 22, PageMargin: 36, PageSpacing: 22, CardSpacing: 14,
            LabelColumnWidth: 200, TitleSize: 38, SubtitleSize: 15, SectionTitleSize: 19,
            BodySize: 13, HintSize: 12, RowLabelSize: 12, CardBorder: 0,
            StackLabels: true, FontFamily: "Georgia", ButtonPaddingX: 18, ButtonPaddingY: 9),

        new("ficha", "Ficha técnica",
            "Hoja de datos: configuración y gráficos juntos en una sola tabla con etiquetas anchas, filas apretadas y filetes finos; el resultado y el historial van debajo.",
            BenchmarkPageLayout.Ficha,
            CardRadius: 2, ControlRadius: 2, CardPadding: 14, PageMargin: 18, PageSpacing: 8, CardSpacing: 6,
            LabelColumnWidth: 260, TitleSize: 18, SubtitleSize: 11, SectionTitleSize: 13,
            BodySize: 11, HintSize: 11, RowLabelSize: 12, CardBorder: 0,
            StackLabels: false, FontFamily: "", ButtonPaddingX: 12, ButtonPaddingY: 5),

        new("mosaico", "Mosaico",
            "Bloques de distinto tamaño: configuración y gráficos van lado a lado arriba, el resultado ocupa todo el ancho y el historial comparte fila con el selector de diseño.",
            BenchmarkPageLayout.Mosaico,
            CardRadius: 10, ControlRadius: 5, CardPadding: 14, PageMargin: 18, PageSpacing: 10, CardSpacing: 8,
            LabelColumnWidth: 160, TitleSize: 17, SubtitleSize: 12, SectionTitleSize: 13,
            BodySize: 12, HintSize: 11, RowLabelSize: 12, CardBorder: 1,
            StackLabels: true, FontFamily: "", ButtonPaddingX: 12, ButtonPaddingY: 6),

        new("consola", "Consola",
            "Monoespaciada, sin esquinas y con los títulos precedidos por ›. Empieza por el resultado, sigue con gráficos e historial, y deja la configuración y el diseño al final.",
            BenchmarkPageLayout.Consola,
            CardRadius: 0, ControlRadius: 0, CardPadding: 12, PageMargin: 16, PageSpacing: 8, CardSpacing: 6,
            LabelColumnWidth: 190, TitleSize: 15, SubtitleSize: 11, SectionTitleSize: 12,
            BodySize: 12, HintSize: 11, RowLabelSize: 12, CardBorder: 1,
            StackLabels: false, FontFamily: "Cascadia Mono, Consolas", ButtonPaddingX: 10, ButtonPaddingY: 5)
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
