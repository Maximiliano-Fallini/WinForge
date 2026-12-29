using System;
using System.Collections.Generic;
using System.Threading;
using WHPO.Core.Services.Interfaces;

namespace WHPO_UI.Controls;

/// <summary>
/// Acabado del chasis del pie flotante de la biblioteca 3D (ajuste
/// <c>biblioteca.footer.style</c>). Son los materiales de la preview de estilos ya
/// fusionados: los recubrimientos que solo cambiaban de color quedaron como un único
/// material que toma el color de <see cref="CardSkin"/> (cartuchos + consola):
/// <list type="bullet">
/// <item><c>piano</c>: Negro piano (01), laca brillante arriba y frente satinado. Por defecto.</item>
/// <item><c>brushed</c>: Cepillado (02 grafito + 08 bronce): metal con cepillado horizontal.</item>
/// <item><c>titanium</c>: Titanio arenado (03): metal mate con grano fino tipo chorro de arena.</item>
/// <item><c>forged</c>: Carbono forjado (04): escamas irregulares bajo laca.</item>
/// <item><c>twill</c>: Fibra de carbono 2×2: tejido diagonal de celdas horizontales y verticales.</item>
/// <item><c>forged-outline</c>: Carbono forjado · Contorno técnico: X, cuadrados, triángulos y círculos en contorno fino.</item>
/// <item><c>satin</c>: Plástico satinado (07 verde consola + 10 hueso retro): plástico con grano.</item>
/// <item><c>glass</c>: Vidrio ahumado (09): cristal con bandas de reflejo y borde iluminado.</item>
/// </list>
/// El valor se lee desde la UI con <see cref="Refresh"/> antes de pintar la biblioteca o
/// la configuración; los pintores en segundo plano usan <see cref="CurrentId"/>.
/// </summary>
public static class FooterStyle
{
    /// <summary>Ajuste persistido con el id del material (ver <see cref="Options"/>).</summary>
    public const string SettingKey = "biblioteca.footer.style";

    /// <summary>Material por defecto: Negro piano.</summary>
    public const string DefaultId = "piano";

    /// <summary>Opciones del selector, en el orden en que se muestran.</summary>
    public static IReadOnlyList<Option> Options { get; } = new[]
    {
        new Option("piano", "Negro piano"),
        new Option("brushed", "Cepillado"),
        new Option("titanium", "Titanio arenado"),
        new Option("forged", "Carbono forjado"),
        new Option("twill", "Fibra de carbono · Tejido 2×2 diagonal"),
        new Option("forged-outline", "Carbono forjado · Contorno técnico"),
        new Option("satin", "Plástico satinado"),
        new Option("glass", "Vidrio ahumado")
    };

    private static string _currentId = DefaultId;

    /// <summary>Id del material vigente (inmutable y seguro de leer desde cualquier hilo).</summary>
    public static string CurrentId => Volatile.Read(ref _currentId);

    /// <summary>
    /// Guarda el material elegido y lo publica en el acto. La biblioteca lo relee al
    /// volver y la vista previa de Apariencia lo usa al repintar el chasis.
    /// </summary>
    public static void Set(string id)
    {
        string canonical = Normalize(id);
        Volatile.Write(ref _currentId, canonical);
        try
        {
            if (WHPO_UI.App.Services?.GetService(typeof(ISettingsService)) is ISettingsService settings)
            {
                settings.Set(SettingKey, canonical);
                settings.Save();
            }
        }
        catch { }
    }

    /// <summary>Relee el ajuste y lo publica. Llamar desde la UI antes de pintar.</summary>
    public static void Refresh()
    {
        string id = DefaultId;
        try
        {
            if (WHPO_UI.App.Services?.GetService(typeof(ISettingsService)) is ISettingsService settings)
                id = settings.Get(SettingKey, DefaultId) ?? DefaultId;
        }
        catch { }
        Volatile.Write(ref _currentId, Normalize(id));
    }

    /// <summary>
    /// Id canónico del material. Los ids de estilos que se fusionaron por ser el mismo
    /// material en otro color (y valores viejos o escritos a mano) caen en su material.
    /// </summary>
    public static string Normalize(string? id)
    {
        string key = (id ?? string.Empty).Trim().ToLowerInvariant();
        return key switch
        {
            "piano" or "gloss" or "black-piano" or "negro-piano" => "piano",
            "brushed" or "cepillado" or "graphite" or "bronze" or "grafito" or "bronce" => "brushed",
            "titanium" or "arenado" or "titanio" or "titanio-arenado" => "titanium",
            "forged" or "carbon" or "carbono" or "carbono-forjado" => "forged",
            "twill" or "fibra" or "fibra-carbono" or "carbono-fibra" or "carbon-fiber" or "tejido" or "tejido-2x2" => "twill",
            "forged-outline" or "outline" or "contorno" or "contorno-tecnico" or "carbono-contorno" => "forged-outline",
            "satin" or "plastic" or "console" or "bone" or "hueso" or "verde" or "plastico-satinado" => "satin",
            "glass" or "vidrio" or "vidrio-ahumado" or "smoked" => "glass",
            _ => DefaultId
        };
    }

    /// <summary>Una opción del selector: id persistido y etiqueta en español (la traduce I18n).</summary>
    public sealed record Option(string Id, string Label);
}
