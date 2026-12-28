using System;
using System.Collections.Generic;
using System.Linq;

namespace WinForge.Component.Benchmark.Graphics;

/// <summary>Una opción de un desplegable gráfico: el valor que entiende el backend y su texto fuente.</summary>
public sealed record SceneGraphicsChoice(int Value, string LabelKey, string DescriptionKey);

/// <summary>Escala de renderizado: porcentaje de la resolución de la ventana al que se dibuja la escena.</summary>
public static class SceneRenderScale
{
    public static IReadOnlyList<SceneGraphicsChoice> All { get; } = new[]
    {
        new SceneGraphicsChoice(50, "50 %",
            "La escena se dibuja a 50 % de la resolución de la ventana y se escala a pantalla completa: es la opción más liviana para la placa y la que más ablanda la imagen."),
        new SceneGraphicsChoice(67, "67 %",
            "La escena se dibuja a 67 % de la resolución de la ventana y se escala a pantalla completa: bastante más liviana que la nativa, con algo más de detalle que 50 %."),
        new SceneGraphicsChoice(75, "75 %",
            "La escena se dibuja a 75 % de la resolución de la ventana y se escala a pantalla completa: equilibrio entre costo y nitidez."),
        new SceneGraphicsChoice(100, "100 %",
            "La escena se dibuja a la resolución nativa de la ventana, sin escalado. Es el ajuste de siempre.")
    };

    public static SceneGraphicsChoice Default => All.First(c => c.Value == 100);

    public static int Normalize(int value)
    {
        if (value <= 50) return 50;
        if (value <= 67) return 67;
        if (value <= 75) return 75;
        return 100;
    }

    public static SceneGraphicsChoice From(int value)
    {
        int normalized = Normalize(value);
        return All.First(c => c.Value == normalized);
    }
}

/// <summary>MSAA: muestras por píxel del render target de la escena.</summary>
public static class SceneMsaaQuality
{
    public static IReadOnlyList<SceneGraphicsChoice> All { get; } = new[]
    {
        new SceneGraphicsChoice(1, "Desactivado",
            "Sin antialiasing geométrico: los bordes de la geometría quedan con escalones. Es lo más liviano y lo que menos memoria de video usa."),
        new SceneGraphicsChoice(2, "2x",
            "Dos muestras por píxel: suaviza los bordes con un costo bajo de memoria y ancho de banda."),
        new SceneGraphicsChoice(4, "4x",
            "Cuatro muestras por píxel: el equilibrio clásico entre suavizado de bordes y costo."),
        new SceneGraphicsChoice(8, "8x",
            "Ocho muestras por píxel: el borde más suave y el ajuste de siempre. Si la placa no lo soporta, la corrida usa el máximo disponible y lo avisa en el informe.")
    };

    public static SceneGraphicsChoice Default => All.First(c => c.Value == 8);

    public static int Normalize(int value)
    {
        if (value <= 1) return 1;
        if (value <= 2) return 2;
        if (value <= 4) return 4;
        return 8;
    }

    public static SceneGraphicsChoice From(int value)
    {
        int normalized = Normalize(value);
        return All.First(c => c.Value == normalized);
    }
}

/// <summary>Filtrado anisotrópico de las texturas de material y normales.</summary>
public static class SceneAnisotropicQuality
{
    public static IReadOnlyList<SceneGraphicsChoice> All { get; } = new[]
    {
        new SceneGraphicsChoice(1, "Desactivado",
            "Sin filtrado anisotrópico: es el ajuste de siempre. Las texturas vistas en ángulo rasante se ven más borrosas a lo lejos."),
        new SceneGraphicsChoice(4, "4x",
            "Hasta 4 muestras por píxel a lo largo de la dirección de la textura: mejora la nitidez en ángulos rasantes con poco costo."),
        new SceneGraphicsChoice(8, "8x",
            "Hasta 8 muestras por píxel: texturas más nítidas en el piso y las calles vistas en ángulo, con un costo moderado."),
        new SceneGraphicsChoice(16, "16x",
            "Hasta 16 muestras por píxel: la máxima nitidez de texturas en ángulo rasante. Es la opción más costosa; si la placa no la soporta se usa el máximo disponible y se avisa en el informe.")
    };

    public static SceneGraphicsChoice Default => All.First(c => c.Value == 1);

    public static int Normalize(int value)
    {
        if (value <= 1) return 1;
        if (value <= 4) return 4;
        if (value <= 8) return 8;
        return 16;
    }

    public static SceneGraphicsChoice From(int value)
    {
        int normalized = Normalize(value);
        return All.First(c => c.Value == normalized);
    }

    /// <summary>Mayor nivel soportado por la placa que no supere el pedido (1 si no hay anisotropía).</summary>
    public static int ClampToHardware(int requested, float maxSupported, bool supported)
    {
        if (!supported || maxSupported < 2f) return 1;
        int normalized = Normalize(requested);
        foreach (int candidate in new[] { 16, 8, 4, 1 })
        {
            if (candidate <= normalized && candidate <= (int)Math.Floor(maxSupported)) return candidate;
        }
        return 1;
    }
}

/// <summary>Filtro PCF de las sombras proyectadas: radio del kernel (0 = 1 muestra, 1 = 3×3, 2 = 5×5).</summary>
public static class SceneShadowFilterQuality
{
    public static IReadOnlyList<SceneGraphicsChoice> All { get; } = new[]
    {
        new SceneGraphicsChoice(0, "Básico",
            "Una sola muestra por píxel: el borde de la sombra es el más duro y la opción más barata."),
        new SceneGraphicsChoice(1, "Medio",
            "PCF de 3×3 (9 muestras): el borde suave de siempre."),
        new SceneGraphicsChoice(2, "Alto",
            "PCF de 5×5 (25 muestras): un borde más amplio y suave, con más costo por píxel.")
    };

    public static SceneGraphicsChoice Default => All.First(c => c.Value == 1);

    public static int Normalize(int value) => Math.Clamp(value, 0, 2);

    public static SceneGraphicsChoice From(int value)
    {
        int normalized = Normalize(value);
        return All.First(c => c.Value == normalized);
    }
}

/// <summary>Calidad de texturas: resolución del atlas de detalle y sesgo de mips de los materiales.</summary>
public static class SceneTextureQuality
{
    public static IReadOnlyList<SceneGraphicsChoice> All { get; } = new[]
    {
        new SceneGraphicsChoice(0, "Baja",
            "Atlas de detalle de 64² y un nivel de mip extra en los materiales: la opción más liviana y la de aspecto más blando."),
        new SceneGraphicsChoice(1, "Media",
            "Atlas de detalle de 128² y un nivel de mip de más en los materiales: equilibrio entre nitidez y costo."),
        new SceneGraphicsChoice(2, "Alta",
            "Atlas de detalle de 256² y todos los mips de los materiales: la calidad de siempre.")
    };

    public static SceneGraphicsChoice Default => All.First(c => c.Value == 2);

    public static int Normalize(int value) => Math.Clamp(value, 0, 2);

    public static SceneGraphicsChoice From(int value)
    {
        int normalized = Normalize(value);
        return All.First(c => c.Value == normalized);
    }

    /// <summary>Sesgo de LOD de los mipmaps de materiales: Baja +2, Media +1, Alta 0.</summary>
    public static float LodBiasFor(int level) => Normalize(level) switch
    {
        0 => 2f,
        1 => 1f,
        _ => 0f
    };
}
