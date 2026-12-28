using System;
using WHPO.Core.Services.Interfaces;
using WinForge.Component.Benchmark.Graphics;

namespace WinForge.Component.Benchmark;

/// <summary>
/// Configuración gráfica GUARDADA: el preset elegido y las perillas tal como quedaron, para que haya
/// que volver a armarla en cada visita. Es UNA sola para todas las escenas: cambiar de escena no
/// toca el preset.
///
/// Vive al lado de la PÁGINA y no en Graphics/ —donde viven los presets y las perillas— porque la
/// persistencia necesita los servicios de la app (<see cref="AppBridge"/>) y Graphics/ es la carpeta
/// que el probador headless compila sin WinUI: con el store adentro, el probador dejaba de compilar.
///
/// Se guarda el preset APARTE de las perillas aunque el preset las fije: el usuario puede haber
/// arrancado de "Medio" y tocado una sola perilla, y en ese caso el id queda en "personalizado"
/// mientras los valores describen lo que realmente se corre. La corrida se arma SIEMPRE con las
/// perillas; el id es la etiqueta que resume la configuración (y la que va al informe).
///
/// Es un dato puro y serializable: nada que se pueda reconstruir entra al archivo de ajustes.
/// </summary>
internal sealed record SceneGraphicsConfig(
    string PresetId,
    bool Shadows,
    int ShadowMapSize,
    bool Environment,
    int Width,
    int Height,
    bool? AmbientOcclusion = null,
    int? RenderScalePercent = null,
    int? MsaaSamples = null,
    int? AnisotropicFiltering = null,
    int? ShadowFilterLevel = null,
    int? TextureQualityLevel = null)
{
    /// <summary>
    /// Oclusión ambiental efectiva. Es anulable porque las configuraciones guardadas antes de que
    /// existiera la perilla no traen el campo: sin esto, un JSON viejo la dejaría apagada al
    /// deserializar en vez de conservar el look de siempre (encendida).
    /// </summary>
    public bool AmbientOcclusionEnabled => AmbientOcclusion ?? true;

    // Las cinco perillas nuevas son anulables por el mismo motivo: un settings.json viejo no las
    // trae y tiene que conservar el look de siempre (100 %, 8x, AF desactivado, filtro medio, textura alta).
    public int RenderScalePercentValue => SceneRenderScale.Normalize(RenderScalePercent ?? 100);
    public int MsaaSamplesValue => SceneMsaaQuality.Normalize(MsaaSamples ?? 8);
    public int AnisotropicFilteringValue => SceneAnisotropicQuality.Normalize(AnisotropicFiltering ?? 1);
    public int ShadowFilterLevelValue => SceneShadowFilterQuality.Normalize(ShadowFilterLevel ?? 1);
    public int TextureQualityLevelValue => SceneTextureQuality.Normalize(TextureQualityLevel ?? 2);

    /// <summary>
    /// Id del preset que se debe mostrar. Es el guardado cuando todavía existe; si no existe (una
    /// configuración escrita por un build con otros presets), uno que describa EXACTAMENTE los valores
    /// guardados, y si ninguno lo hace, "Personalizado".
    ///
    /// Elegir "Personalizado" a mano se respeta aunque los valores coincidan con un preset: es una
    /// decisión del usuario, no un id roto.
    /// </summary>
    public string ResolvedPresetId()
    {
        if (SceneGraphicsPresets.Find(PresetId) != null) return PresetId;
        if (string.Equals(PresetId, SceneGraphicsPresets.CustomId, StringComparison.OrdinalIgnoreCase))
            return SceneGraphicsPresets.CustomId;
        return SceneGraphicsPresets.Match(Shadows, ShadowMapSize, Environment, AmbientOcclusionEnabled, Width, Height,
                   RenderScalePercentValue, MsaaSamplesValue, AnisotropicFilteringValue, ShadowFilterLevelValue, TextureQualityLevelValue)?.Id
               ?? SceneGraphicsPresets.CustomId;
    }
}

/// <summary>
/// Guarda y recupera la configuración gráfica en los ajustes de la app
/// (<c>settings.json</c>, clave <c>benchmark.graphics</c>).
///
/// Por qué en los ajustes de la app y no en el informe: el informe es el RESULTADO de una corrida y se
/// guarda al terminar; esto es la INTENCIÓN del usuario y tiene que sobrevivir a cerrar la app sin
/// haber corrido nada. Por qué una sola configuración: es una preferencia del usuario, no de la
/// escena; cambiar de escena no debe tocar el preset elegido.
///
/// Sin app anfitriona (el harness headless) no hay ajustes: se devuelve null y no se guarda nada, que
/// es el mismo comportamiento de un primer arranque.
/// </summary>
internal static class SceneGraphicsStore
{
    private const string Key = "benchmark.graphics";

    private static ISettingsService? Settings => AppBridge.GetService<ISettingsService>();

    /// <summary>Configuración guardada (null si nunca se configuró o no hay app).</summary>
    public static SceneGraphicsConfig? Load()
    {
        try { return Settings?.Get<SceneGraphicsConfig>(Key); }
        catch { return null; }
    }

    /// <summary>
    /// Guarda la configuración elegida. Se persiste en el acto (Save) y no al cerrar: la app se
    /// puede cerrar con la X o desde la bandeja sin pasar por ningún cierre ordenado, y una
    /// configuración que solo vive en memoria se perdería.
    /// </summary>
    public static void Save(SceneGraphicsConfig config)
    {
        try
        {
            var settings = Settings;
            if (settings == null) return;
            settings.Set(Key, config);
            settings.Save();
        }
        catch { /* la configuración es una comodidad: si no se puede guardar, la corrida sigue igual */ }
    }
}
