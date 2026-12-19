using System.Numerics;

namespace WinForge.Component.Benchmark.Scenes.Styles;

/// <summary>
/// Estilo de la CALLE NOCTURNA CON LLUVIA (el piloto de la Fase 0).
///
/// ESTE ARCHIVO ES EL ÚNICO LUGAR donde se define el cielo, la bruma, las nubes y la exposición de
/// esta escena (ver <see cref="SceneStyle"/>): los shaders son uno solo y se configuran con esto.
///
/// Dirección de arte: noche de ciudad con lluvia fina. El cielo NO es negro —en una ciudad llueve
/// sobre un cielo que devuelve la luz de las calles—, así que el horizonte tiene un resplandor
/// cálido de sodio que sube a un azul casi negro; las nubes son una sábana baja y sucia que atrapa
/// ese resplandor; la bruma es densa y baja, que es lo que hace que los faroles tengan halo.
/// </summary>
internal static class NeonStyle
{
    /// <summary>Noche urbana con lluvia: horizonte de sodio, cenit azul profundo, bruma densa.</summary>
    internal static SceneStyle Default { get; } = new()
    {
        // El resplandor de la ciudad vive en el horizonte (naranja sucio, no amarillo puro: el sodio
        // tira a ámbar) y a los pocos grados se va a un azul nocturno saturado.
        SkyHorizon = new Vector3(0.135f, 0.110f, 0.100f),
        SkyMid = new Vector3(0.045f, 0.052f, 0.074f),
        SkyZenith = new Vector3(0.014f, 0.019f, 0.032f),
        SkyMidExponent = 0.34f,
        SkyZenithStart = 0.16f,
        SkyZenithEnd = 0.62f,

        // No hay luna visible: la luz que llega es la de la ciudad rebotada en las nubes. Un halo
        // amplio y muy tenue en el cenit evita que el cielo quede en un plano sin lectura.
        SunGlowColor = new Vector3(0.34f, 0.43f, 0.62f),
        SunGlowStrength = 0.06f,
        SunGlowPower = 12.0f,
        // Luna: es la luz DIRECCIONAL de la escena. Antes el disco y la luz eran tan débiles que no
        // se veía ni la luna ni su sombra; ahora hay una luna fría entre las nubes (halo + disco +
        // núcleo) y su reflejo cae en los charcos, que devuelven el cielo procedural.
        SunDiskColor = new Vector3(0.62f, 0.72f, 0.92f),
        SunDiskStrength = 0.14f,
        SunDiskPower = 900.0f,
        SunCoreColor = new Vector3(0.80f, 0.86f, 0.95f),
        SunCoreStrength = 0.9f,
        SunCoreCenter = 0.99985f,
        SunCoreHalfWidth = 0.00015f,

        // Luz directa de la luna: MUY débil (0,28). Antes en 2,3 actuaba como un sol: toda la calle
        // tenía un lado iluminado y sombras alargadas y nítidas saliendo de la misma dirección. De
        // noche la luz que manda es la de los faroles, los carteles y el HDRI de la ciudad; la luna
        // solo deja una silueta suave para que los objetos no floten sin contacto.
        SunLightColor = new Vector3(0.52f, 0.64f, 0.90f),
        SunLightStrength = 0.28f,

        // Ambiente de ciudad: sube respecto de la versión con luna fuerte para compensar esa luz
        // directa y que las fachadas sigan leyéndose sin volver a la calle uniforme de día.
        SkyAmbient = new Vector3(0.150f, 0.170f, 0.215f),

        // Bruma densa y baja: es lo que hace que los faroles del fondo tengan halo y que la calle se
        // pierda en la lluvia en vez de cortarse contra el cielo.
        //
        // El número tiene que ser DENSO de verdad, que es lo que dice la línea de arriba: con 0,00042
        // —que era el valor que tenía, cien veces menos que esto— la bruma no llegaba a 20 m y la
        // punta de la calle se veía como un corte seco contra el cielo (las fachadas terminan de golpe
        // y no hay nada detrás). Una densidad moderada conserva la profundidad de la calle sin
        // borrar las fachadas lejanas ni dejar un corte seco en el horizonte.
        AerialDensity = 0.0075f,
        AerialHeightBase = 18f,
        AerialHeightScale = 420f,

        // Noche: hace falta exposición para que la escena no quede en un plano oscuro, pero no tanta
        // como para que el cielo deje de ser noche.
        Exposure = 1.18f,

        // Sin resplandor de lente de sol: el de esta escena son los halos de los carteles, que los
        // hace el material emisivo y la bruma, no el destello de cámara.
        GlareStrength = 0f,

        // Nubes: sábana baja, con el contraste medio de una noche lluviosa (ni cúmulos definidos ni
        // un cielo limpio).
        CloudBandBase = 620f,
        CloudBandTop = 1600f,
        CloudFadeIn = 260f,
        CloudFadeOut = 420f,
        CloudShapeWeight = 0.72f,
        CloudDetailWeight = 0.28f,
        CloudThreshold = 0.52f,
        CloudContrast = 4.4f,
        // La nube NO se enciende con el ambiente del cielo (que es de noche) sino apenas con el
        // resplandor de la ciudad: con los pesos altos que tenía —pensados para un cielo de día— la
        // sábana salía a 200 de luminancia y el cielo nocturno quedaba más claro que la calle.
        CloudPhaseWeight = 0.10f,
        CloudPhaseBias = 0.06f,
        CloudAmbientWeight = 0.20f,
        CloudAbsorption = 0.0078f,
        CloudNoiseScale = 0.00048f,
        CloudDetailScale = 3.4f,
        CloudDetailYScale = 0.0013f,

        // El asfalto mojado refleja el cielo con nubes: es la mitad del look de una calle bajo lluvia.
        CloudReflectionStrength = 0.55f,

        // El terreno de esta escena es una calle plana: no hay campo de altura que marchar (el
        // shader no hace sombra de terreno acá), pero el selector usa el valle del cañón para que
        // el resto de la geometría (si la hubiera) caiga en un campo conocido.
        TerrainFieldSelector = 0f,

        // Materiales propios: el piso y las paredes traen sus texturas, así que acá no se tiñe nada.
        GroundTint = Vector3.One,
        GroundTintStrength = 0f
    };
}
