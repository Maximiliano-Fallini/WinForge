namespace WinForge.Component.Benchmark.Graphics;

/// <summary>
/// Código HLSL de la escena, COMPARTIDO por todos los backends (Direct3D 11 y Direct3D 12) y
/// fuente del SPIR-V que usa Vulkan.
///
/// Se compila en TIEMPO DE EJECUCIÓN contra el <c>d3dcompiler_47</c> del sistema: así el
/// componente no arrastra binarios de shaders en el zip ni depende de tener el SDK de Windows
/// instalado en la máquina del usuario.
///
/// Es HLSL de shader model 5.0 con un cbuffer en b0 y datos por instancia en el input layout:
/// las CUATRO APIs lo consumen igual, así que una escena nueva se escribe una sola vez. El GLSL del
/// backend OpenGL no es un port: se traduce del mismo SPIR-V en el build (ver <see cref="GlShaders"/>
/// y tools/SpirvGen), así que no hay una segunda fuente que pueda quedar desincronizada.
///
/// Los shaders son UN programa con una rama por TIPO de malla (ver
/// <c>SceneDefinition.KindCorridorRock</c> y compañía), y el tipo viaja en la instancia
/// (<c>Orientation.z</c>). Es a propósito: una escena nueva con varias mallas —el terreno y los materiales texturados, por ejemplo— no obliga a pipeline nuevo en ninguna API, que es la
/// parte que se paga cuatro veces. El costo es un salto por píxel, que en una escena que se mide no se nota al lado del
/// trabajo real (nubes marcheras, agua, sombreado con ruido).
///
/// Los colores de acá son CONTENIDO de la escena (el mundo que se mira), no UI: por eso no
/// salen de los pinceles del tema de la app. La franja de métricas, en cambio, sale del mismo
/// pixel shader pero SIN tonemapping: sus píxeles ya vienen listos para pantalla.
/// </summary>
internal static class SceneShaders
{
    /// <summary>Perfil del vertex shader de la escena (feature level 11_0 = shader model 5.0).</summary>
    internal const string VertexProfile = "vs_5_0";

    /// <summary>Perfil del pixel shader de la escena.</summary>
    internal const string PixelProfile = "ps_5_0";

    /// <summary>Largo del corredor: debe coincidir con <c>SceneDefinition.CorridorLength</c>.</summary>
    internal const float CorridorLength = 420f;

    /// <summary>Velocidad de vuelo del corredor: debe coincidir con <c>SceneDefinition.FlightSpeed</c>.</summary>
    internal const float FlightSpeed = 22f;

    /// <summary>
    /// Constantes por frame. El nombre <c>row_major</c> es lo que permite subir las matrices
    /// de System.Numerics tal cual (que son row-major) y multiplicarlas como
    /// <c>mul(vectorFila, matriz)</c>. Las constantes de la escena se anteponen en
    /// <see cref="Common"/> para que shader y C# no puedan divergir: salen de los mismos campos.
    /// </summary>
    internal static string Common => SceneConstants + CommonBody;

    /// <summary>Código HLSL completo (constantes de la escena + cbuffer + funciones).</summary>
    internal static string Full => Common;

    /// <summary>
    /// Constantes compartidas con C# (<c>SceneDefinition</c>): se interpolan acá para que no
    /// puedan divergir. Con cultura INVARIANTE a propósito: en una máquina con coma decimal
    /// (es-AR) un "420,5" en el shader no compila.
    /// </summary>
    private static string SceneConstants
    {
        get
        {
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            return
                $"static const float CorridorLength = {CorridorLength.ToString("R", invariant)};\n" +
                $"static const float FlightSpeed = {FlightSpeed.ToString("R", invariant)};\n" +
                $"static const float WaterLevel = {Scenes.SceneDefinition.WaterLevel.ToString("R", invariant)};\n" +

                $"static const int MaxShadowCasters = {Scenes.SceneDefinition.MaxShadowCasters};\n" +
                $"static const int MaxPointLights = {Scenes.SceneDefinition.MaxPointLights};\n" +
                $"static const int MaterialMapsPerSlot = {Scenes.SceneDefinition.MaterialMapsPerSlot};\n";
        }
    }

    private const string CommonBody =
        """
        cbuffer FrameConstants : register(b0)
        {
            row_major float4x4 ViewProjection;
            float4 CameraPositionWS;   // xyz = posición de la cámara
            float4 LightDirectionWS;   // xyz = dirección normalizada de la luz (hacia dónde viaja)
            // x = segundos desde el inicio de la escena; y = cantidad de luces puntuales de la
            // escena (0 = el bucle de luces se saltea); z = ALTO del render target en píxeles, y
            // solo cuando la API numera las filas desde ABAJO (OpenGL). En Direct3D y Vulkan va en
            // 0, que es "el origen del fragmento ya viene como el shader lo espera" (ver
            // ScreenPixel); w = sin uso.
            float4 TimeAndParams;
            // Rectángulo de la franja de métricas en NDC (xy = esquina mínima, zw = máxima).
            // Va en el MISMO bloque por frame a propósito: es un dato del frame, no del objeto.
            float4 OverlayRect;
            // Tamaño de la franja en píxeles (xy; zw sin uso): es lo que convierte la Uv en el
            // índice del píxel que hay que leer.
            float4 OverlaySize;
            // Inversa de ViewProjection: la necesita el fondo para reconstruir el RAYO de cada
            // píxel (cielo direccional + nubes marcheras). Se agrega al FINAL del bloque para no
            // mover el offset de nada de lo de arriba (la franja y el sombreado ya contaban con
            // ese orden).
            row_major float4x4 InverseViewProjection;
            // Esferas de sombra del primer plano (xyz = centro, w = radio). Ver
            // SceneDefinition.ShadowCasters: sin pasada de sombras aparte, esto es lo que apoya los
            // objetos grandes en el suelo. Las que están en cero se saltean.
            float4 ShadowCasters[MaxShadowCasters];

            // =================================================================
            // ESTILO de la escena (ver SceneDefinition.Style y Graphics.SceneStyleConstants)
            // =================================================================
            // Cielo, sol, atmósfera, nubes y grading de ESTA escena. Va al final del bloque para no
            // mover el offset de nada de arriba, y son TODOS float4 para que la alineación sea la
            // misma en el cbuffer de HLSL y en el std140 de GLSL.
            float4 StyleSkyHorizon;   // rgb = horizonte, w = exponente del degradado
            float4 StyleSkyMid;       // rgb = color medio, w = inicio de la ventana del cenit
            float4 StyleSkyZenith;    // rgb = cenit, w = fin de la ventana del cenit
            float4 StyleSunGlow;      // rgb = halo, w = fuerza
            float4 StyleSunDisk;      // rgb = disco, w = fuerza
            float4 StyleSunCore;      // rgb = núcleo, w = fuerza
            float4 StyleSunShape;     // x = potencia del halo, y = potencia del disco, z/w = centro y semiancho del núcleo
            float4 StyleSunLight;     // rgb = luz directa del PBR, w = intensidad
            float4 StyleAmbient;      // rgb = ambiente del cielo, w = exposición
            float4 StyleAerial;       // x = densidad de bruma, y/z = altura base y escala, w = resplandor
            float4 StyleCloudBand;    // x/y = base y tope de la banda, z/w = anchos de los bordes
            float4 StyleCloudShape;   // x/y = peso de forma y detalle, z/w = umbral y contraste
            float4 StyleCloudLight;   // x = peso de fase, y = sesgo, z = peso del ambiente, w = absorción
            float4 StyleCloudNoise;   // x/y/z = escala del ruido, del detalle y vertical del detalle
            float4 StyleMisc;         // x = nubes en el reflejo, y = fuerza de la viñeta (post), z = oclusión ambiental activa
            float4 StyleGroundTint;   // rgb = tinte del material de roca, w = fuerza

            // =================================================================
            // LUCES PUNTUALES de la escena (ver SceneDefinition.PointLights y
            // Graphics.SceneLightConstants)
            // =================================================================
            // Los faroles y carteles de una calle nocturna: xyz = posición, w = radio de alcance; y
            // rgb = color, w = intensidad. También al final del bloque y también todos float4, por la
            // misma razón que el estilo: no mover offsets y alinear igual en las cuatro APIs. Las que
            // no usa la escena vienen en cero y el bucle las saltea (el contador va en
            // TimeAndParams.y), así que una escena de día no paga el bucle.
            float4 PointLightPositionRadius[MaxPointLights];
            float4 PointLightColorIntensity[MaxPointLights];

            // =================================================================
            // ENTORNO IBL de la escena (ver Scenes.SceneEnvironment y
            // Graphics.SceneEnvironmentConstants)
            // =================================================================
            // La luz que llega de TODO alrededor, medida en el lugar (el HDRI del set) y proyectada a
            // 9 armónicos esféricos de radiancia. El shader los evalúa con el kernel que corresponda:
            // el del coseno para el difuso y uno que se afila con la rugosidad para el reflejo. Son
            // constantes y no un cubemap a propósito: así el IBL viaja por el MISMO bloque por frame
            // que ya comparten las cuatro APIs y no agrega textura, sampler ni descriptor en
            // ninguna (ver la nota del porqué en SceneEnvironment).
            //
            // Van al final del bloque, después del estilo y de las luces, y son todos float4 para que
            // la alineación sea idéntica en el cbuffer de HLSL y en el std140 de GLSL. Sin entorno
            // (EnvParams.x = 0) todo esto se saltea y la escena se queda con su cielo procedural.
            // Mundo → espacio de luz de la pasada de SOMBRAS (ver README-SOMBRAS.md): una proyección
            // ortográfica fija (1 cascada, resolución fija) armada con el volumen que la escena deduce
            // de su propia geometría. El sol no se mueve (es dato del estilo), así que la matriz se
            // calcula una vez y no cambia por frame: el costo por frame queda igual, que es lo que el
            // benchmark necesita para que dos corridas comparen.
            row_major float4x4 LightViewProjection;

            float4 EnvSh[9];     // rgb = coeficiente de radiancia, w = sin uso
            float4 EnvParams;    // x = entorno activo; y/z/w reservados

            // Sombra proyectada: x = fuerza (0 = apagada), y = sesgo en profundidad, z = tamaño del
            // téxel, w = ancho del PCF. Con x = 0 la función sale en la primera línea y NO muestrea el
            // shadow map, así que el camino sin sombras queda intacto (y es idéntico en las cuatro
            // APIs porque el valor viene de la escena, no del backend).
            float4 ShadowParams;
        };

        // (Acá vivían Exposure, CloudBase y CloudTop como constantes de compilación: eran el
        // interruptor global de estilo. Ahora los tres son datos de la escena, en el bloque de
        // arriba, así que una escena no puede cambiar el look de otra.)

        // Franja de métricas: un uint por píxel con el color RGBA8 premultiplicado (fila 0 =
        // arriba). Es un BUFFER y no una textura a propósito: se sube con una copia de memoria
        // desde el hilo de render (sin staging, sin layout de imagen, sin sampler) y en el
        // shader se indexa por píxel, que es exactamente lo que hace falta para un panel que se
        // dibuja 1:1 sobre la pantalla. El "sampling" por índice deja el texto nítido, sin
        // interpolación que lo emborrone.
        //
        // t1 y NO t0: en Vulkan, dxc traduce el número de registro al binding del set 0, y b0 y
        // t0 caerían los dos en el binding 0 — un descriptor set layout con dos tipos distintos
        // en el mismo binding es inválido. Con t1 el cbuffer queda en el binding 0 y la franja en
        // el 1, que son los números con los que el backend arma el layout.
        StructuredBuffer<uint> OverlayPixels : register(t1);

        // ---- Textura de detalle ----
        // Un atlas de 4×4 celdas de 64×64 (ver SceneDetailTexture): UNA textura atada da "ocho
        // materiales" eligiendo la celda con un offset constante y envolviendo la uv con frac. La uv
        // va SIEMPRE fraccionaria (el muestreo repite la celda, que es lo que permite cubrir el
        // mundo sin que la textura se vea estirada) y el nivel se pide EXPLÍCITO: la textura no
        // tiene mips y el derivado de una uv con frac salta en cada celda.
        Texture2D DetailTexture : register(t0);
        SamplerState DetailSampler : register(s0);

        // ---- Texturas de MATERIAL (ver Scenes.MaterialAtlas) ----
        // TODOS los materiales de la escena en DOS arreglos de texturas: MaterialMaps (RGBA8, dos
        // rebanadas por material: albedo y ARM) y NormalMaps (BC5, una rebanada por material). La
        // ranura del material viaja por instancia. Se atan una vez por frame —igual que el atlas de
        // detalle— y el material es un índice: así una escena con doce materiales no cuesta doce
        // ataduras por dibujo ni un descriptor por material y por frame en Vulkan, que es exactamente
        // lo que haría una textura por material.
        //
        // t4/s1 y no t2/s2: en Vulkan el número de registro se corre con -fvk-t-shift/-fvk-s-shift y
        // los bindings 0..4 ya están tomados (cbuffer, detalle, franja, sampler del detalle); con t4
        // la imagen cae en el binding 6 y con s1 el sampler en el 5.
        Texture2DArray MaterialMaps : register(t4);
        SamplerState MaterialSampler : register(s1);

        // ---- Mapas de NORMALES en BC5 (RG, sin la Z) ----
        // Una rebanada por material (la misma ranura que MaterialMaps) y el mismo sampler. BC5 guarda
        // solo U y V en dos bloques BC4 por bloque de 4×4 (1 byte por téxel, la mitad que RGBA8) y la
        // Z se reconstruye acá: es lo que hacen los juegos con sus mapas de normales.
        // t7 y no t5: en Vulkan t5 cae en el binding 7, que ya es el sampler de sombras (s3), y el
        // layout no admite dos tipos en un binding. t7 cae en el 9, libre.
        Texture2DArray NormalMaps : register(t7);

        // ---- Shadow map (ver README-SOMBRAS.md) ----
        // La profundidad de la escena vista DESDE EL SOL (1 cascada, 2048² fijo), más un sampler de
        // COMPARACIÓN: el shader no compara a mano, le pasa la profundidad del píxel al sampler y la
        // placa devuelve 0/1 con el filtrado hecho (y en el PCF el filtro lineal promedia 4 téxeles
        // por muestra, que es lo que ablanda el borde sin costar 4 muestras).
        //
        // t6/s3 y no t5/s2: en Vulkan el número de registro se corre con -fvk-t-shift 2 y
        // -fvk-s-shift 4, y los bindings vacantes no se pisan entre imagen y sampler (ver la tabla en
        // README-SOMBRAS.md: es la parte que no se deduce leyendo este archivo).
        Texture2D ShadowMap : register(t6);
        SamplerComparisonState ShadowSampler : register(s3);

        /// <summary>Origen en el atlas de cada celda (en unidades de celda, sobre una grilla de 4×4).</summary>
        float2 DetailUv(float2 surface, float tileScale, float2 tile)
        {
            return (tile + frac(surface * tileScale)) * 0.25;
        }

        /// <summary>Detalle de una celda, como escalar (luminancia). El que llama lo apaga con la distancia.</summary>
        float DetailSample(float2 surface, float tileScale, float2 tile)
        {
            float3 value = DetailTexture.SampleLevel(DetailSampler, DetailUv(surface, tileScale, tile), 0.0).rgb;
            return dot(value, float3(0.299, 0.587, 0.114));
        }

        /// <summary>Detalle de una celda, con color (para modular un albedo).</summary>
        float3 DetailSampleColor(float2 surface, float tileScale, float2 tile)
        {
            return DetailTexture.SampleLevel(DetailSampler, DetailUv(surface, tileScale, tile), 0.0).rgb;
        }

        /// <summary>Celda del atlas: 0 pasto · 1 piedra · 2 agua · 3 nube · 4 hoja · 5 corteza · 6 tierra · 7 chispa.</summary>
        // HLSL clásico (no expresión corporal): dxc lo exige igual que fxc.
        float2 DetailTile(float index) { return float2(fmod(index, 4.0), floor(index * 0.25)); }

        // Cada campo lleva su semántica: sin ella HLSL no sabe de dónde sacarlo y el
        // compilador tira X3502. Los nombres coinciden con el input layout del backend
        // (INSTANCE0 e INSTANCE1, por instancia).
        struct InstanceData
        {
            float4 PositionScale : INSTANCE0;   // xyz = banda/desplazamiento, w = escala
            float4 Orientation   : INSTANCE1;   // x = giro, y = velocidad de giro, z = tipo de malla, w = parámetro
            // Material del objeto, cuando lo tiene (ver SceneMesh.RenderInstances): rgb = tinta,
            // w = repeticiones de UV por unidad de mundo; y xyz = fuerza del mapa de normales,
            // multiplicadores de rugosidad y de metalicidad, w = fuerza de emisión.
            float4 MaterialTint   : INSTANCE2;
            float4 MaterialParams : INSTANCE3;
        };

        // =====================================================================
        // Ruido
        // =====================================================================

        // Hash ENTERO (no senos): con coordenadas grandes —el vuelo llega a decenas de miles de
        // unidades— un hash basado en sin pierde precisión y el terreno se llena de bandas.
        // Mismo camino que SceneDefinition.Lattice: los tres idiomas dan el mismo valor.
        float LatticeNoise(int x, int y)
        {
            uint hash = (uint)(x * 374761393 + y * 668265263);
            hash = (hash ^ (hash >> 13)) * 1274126177u;
            hash ^= hash >> 16;
            return (hash & 0xFFFFFF) / 16777215.0;
        }

        // Valor de ruido suave en [0,1] de la retícula entera.
        float ValueNoise2(float2 p)
        {
            int ix = (int)floor(p.x);
            int iy = (int)floor(p.y);
            float fx = p.x - ix;
            float fy = p.y - iy;
            float ux = fx * fx * (3.0 - 2.0 * fx);
            float uy = fy * fy * (3.0 - 2.0 * fy);

            float a = LatticeNoise(ix, iy);
            float b = LatticeNoise(ix + 1, iy);
            float c = LatticeNoise(ix, iy + 1);
            float d = LatticeNoise(ix + 1, iy + 1);
            float top = a + (b - a) * ux;
            float bottom = c + (d - c) * ux;
            return top + (bottom - top) * uy;
        }

        float Fbm2(float2 p, int octaves)
        {
            float sum = 0.0;
            float amplitude = 0.5;
            float total = 0.0;
            for (int i = 0; i < octaves; i++)
            {
                sum += ValueNoise2(p) * amplitude;
                total += amplitude;
                p *= 2.03;
                amplitude *= 0.5;
            }
            return sum / max(1e-6, total);
        }

        float Hash13(float3 p)
        {
            p = frac(p * 0.1031);
            p += dot(p, p.yzx + 33.33);
            return frac((p.x + p.y) * p.z);
        }

        float3 RotateY(float3 value, float angle)
        {
            float s, c;
            sincos(angle, s, c);
            return float3(c * value.x + s * value.z, value.y, -s * value.x + c * value.z);
        }

        float3 RotateZ(float3 value, float angle)
        {
            float s, c;
            sincos(angle, s, c);
            return float3(c * value.x - s * value.y, s * value.x + c * value.y, value.z);
        }

        // =====================================================================
        // Corredor infinito (tipo 0)
        // =====================================================================

        // Mismo criterio que SceneDefinition.TerrainHeight: si se cambia uno, cambiar el otro.
        float TerrainHeight(float2 xz)
        {
            return 5.5 * sin(xz.x * 0.06) + 4.0 * cos(xz.y * 0.05) + 2.0 * sin((xz.x + xz.y) * 0.021);
        }

        // CORREDOR INFINITO: las instancias viven en una banda fija del recorrido (su PositionScale.z
        // es una posición cualquiera dentro del corredor). El vértice se ENVUELVE en una ventana de
        // CorridorLength de largo que acompaña a la cámara: el terreno se repite pero el CONTENIDO
        // que se ve siempre es nuevo, y el buffer de instancias es chico y fijo.
        //
        // OJO con fmod(): en HLSL devuelve el resto con el signo del DIVIDENDO. Cuando la cámara
        // avanza lo suficiente, (placement.z - windowStart + CorridorLength*0.5) se vuelve NEGATIVO
        // y fmod devuelve negativo: la instancia cae DETRÁS de windowStart (detrás de la cámara) y
        // desaparece. Por eso el wrap usa floor() (módulo matemático, siempre en [0, CorridorLength)).
        // Si se toca esta fórmula, regenerar los dos archivos de shaders con tools/SpirvGen: el GLSL
        // del backend OpenGL sale de este MISMO HLSL, así que se actualiza solo.
        float3 WrapInstance(float3 local, float4 placement)
        {
            float camZ = CameraPositionWS.z;
            float windowStart = camZ - CorridorLength * 0.5;
            float offset = placement.z - windowStart + CorridorLength * 0.5;
            float z = windowStart + (offset - floor(offset / CorridorLength) * CorridorLength);

            float2 xz = float2(placement.x, z);
            return local * placement.w + float3(placement.x, placement.y + TerrainHeight(xz), z);
        }

        // =====================================================================
        // Cañón (tipos 1 y 2)
        // =====================================================================

        // Mismo valor que SceneDefinition.ValleyCenterX: de acá sale el terreno que se dibuja y de
        // allá la cámara del corredor. Si se cambia uno, cambiar el otro (el GLSL
        // sale de este archivo, no hay nada que replicar).
        float ValleyCenterX(float z)
        {
            return 260.0 * sin(z * 0.00060) + 120.0 * sin(z * 0.00170 + 1.7);
        }

        // Semiancho del valle: la pared arranca pasado el 62% de este valor. El valle es ANCHO a
        // propósito (620 a 970 unidades): con las paredes pegadas al recorrido, el cañón tapaba el
        // cielo entero y la escena era un túnel blanco de niebla.
        float ValleyHalfWidth(float z)
        {
            return 480.0 + 220.0 * sin(z * 0.00090) + 80.0 * sin(z * 0.00310 + 2.2);
        }

        // Perfil del valle: vega casi plana con el CAUCE del río en el medio y paredes que suben
        // hasta la cresta. El agua la decide WaterLevel: el cauce queda por debajo y la vega por
        // encima, así el río es una franja y no todo el piso del valle.
        float CanyonHeight(float2 xz)
        {
            float distanceToCenter = abs(xz.x - ValleyCenterX(xz.y));
            float width = max(1.0, ValleyHalfWidth(xz.y));

            // Vega y cauce: el ancho del cauce acompaña el del valle, así el río no queda metido en
            // una zanja de ancho fijo cuando el valle se ensancha.
            float plateau = 4.0 + 7.0 * Fbm2(xz * 0.0026, 3);
            float channel = 1.0 - smoothstep(width * 0.10, width * 0.28, distanceToCenter);
            float bed = WaterLevel - 5.0 - 3.0 * Fbm2(xz * 0.018, 2);
            float floorHeight = lerp(plateau, bed, channel);

            // Paredes: empiezan fuera de la vega y llegan a la cresta en el borde del semiancho.
            float t = saturate((distanceToCenter - width * 0.62) / (width * 0.38));
            t = t * t * (3.0 - 2.0 * t);
            float ridge = 250.0 + 180.0 * Fbm2(xz * 0.0012, 4) + 60.0 * sin(xz.y * 0.0022 + xz.x * 0.0006);
            // Detalle en DOS escalas: el fino (ondulación de la ladera) y el medio (contrafuertes y
            // quebradas que le dan relieve a la pared, que si no queda una duna lisa). El medio va
            // multiplicado por t: en la vega no se ve, en la pared sí.
            float detail = 6.0 * Fbm2(xz * 0.0300, 3) + 70.0 * Fbm2(xz * 0.0095, 3) * t;

            return floorHeight + (ridge + detail - floorHeight) * t;
        }

        // =====================================================================
        // Cielo, nubes y color
        // =====================================================================

        float3 SunDirection() { return normalize(-LightDirectionWS.xyz); }

        // Sol, ambiente y cielo de ESTA escena: no hay ninguna variante por mundo acá — los tres
        // salen del bloque de estilo, así que el mismo código dibuja el anochecer azul del corredor
        // y el mediodía de la postal sin saber que son escenas distintas.
        float3 SunColor() { return StyleSunLight.rgb; }

        float3 SkyAmbient() { return StyleAmbient.rgb; }

        // Modelo de cielo analítico: degradado de TRES paradas por elevación (horizonte → medio →
        // cenit) con halo, disco y núcleo del sol. No pretende ser un modelo de dispersión real
        // (Preetham/Hosek) — a esta escala el ojo no distingue, y este se evalúa miles de veces por
        // píxel en las nubes. Todo lo que lo define es dato del estilo: colores, exponente y
        // ventana del cenit, más las tres capas del sol con sus fuerzas y potencias.
        float3 SkyColor(float3 direction)
        {
            float elevation = saturate(direction.y);
            float3 color = lerp(StyleSkyHorizon.rgb, StyleSkyMid.rgb, pow(elevation, StyleSkyHorizon.w));
            color = lerp(color, StyleSkyZenith.rgb, smoothstep(StyleSkyMid.w, StyleSkyZenith.w, elevation));

            float sunDot = saturate(dot(direction, SunDirection()));
            color += StyleSunGlow.rgb * pow(sunDot, StyleSunShape.x) * StyleSunGlow.w;
            color += StyleSunDisk.rgb * pow(sunDot, StyleSunShape.y) * StyleSunDisk.w;
            color += StyleSunCore.rgb
                   * smoothstep(StyleSunShape.z - StyleSunShape.w, StyleSunShape.z + StyleSunShape.w, sunDot)
                   * StyleSunCore.w;
            return color;
        }

        // Densidad de la capa de nubes: perfil vertical por bandas + ruido fractal. TODO lo que
        // distingue los cúmulos de la postal de los jirones del anochecer es dato del estilo (banda,
        // bordes, mezcla de ruido, umbral, contraste y escala): el código es uno.
        float CloudDensity(float3 position)
        {
            float profile = smoothstep(StyleCloudBand.x, StyleCloudBand.x + StyleCloudBand.z, position.y)
                          * (1.0 - smoothstep(StyleCloudBand.y - StyleCloudBand.w, StyleCloudBand.y, position.y));
            if (profile <= 0.0) return 0.0;

            float2 xz = position.xz * StyleCloudNoise.x;
            float shape = Fbm2(xz, 4);
            float detail = Fbm2(xz * StyleCloudNoise.y + position.y * StyleCloudNoise.z, 3);
            // El umbral decide CUÁNTA nube hay y el contraste cómo de definido es su borde: con
            // contraste bajo la marcha acumula densidad en todo el cielo y sale una sábana gris que
            // lava el azul; con contraste alto la densidad es 0 o 1 (cúmulos con borde definido).
            float density = saturate((shape * StyleCloudShape.x + detail * StyleCloudShape.y
                                      - StyleCloudShape.z) * StyleCloudShape.w);
            return density * profile;
        }

        // Marcha dentro de la capa de nubes: dispersión simple con 4 pasos hacia el sol. El
        // resultado se compone sobre el cielo. Es el trabajo por píxel más pesado del componente
        // (y por eso la escena es un buen banco: escala con la resolución y con la placa).
        float4 CloudLayer(float3 origin, float3 direction)
        {
            if (direction.y <= 0.008) return float4(0.0, 0.0, 0.0, 0.0);

            // La banda (base y tope) es del estilo: el cielo del corredor la tiene
            // distinta sin que el marcher sepa de qué escena se trata.
            float bandBase = StyleCloudBand.x;
            float bandTop = StyleCloudBand.y;

            // Cerca del horizonte la banda se comprime en unos pocos píxeles y el ruido de la marcha
            // sale como cortinas verticales sobre el suelo. Se apaga ahí, que es justo donde la
            // neblina por distancia ya la taparía: el cielo bajo queda limpio.
            float horizonFade = smoothstep(0.010, 0.070, direction.y);
            if (horizonFade <= 0.002) return float4(0.0, 0.0, 0.0, 0.0);

            float t0 = (bandBase - origin.y) / direction.y;
            float t1 = (bandTop - origin.y) / direction.y;
            if (t1 <= t0) return float4(0.0, 0.0, 0.0, 0.0);
            t0 = max(t0, 0.0);

            // El espesor marchado se TOPEA. Sin tope, cerca del horizonte la visual atraviesa miles
            // de unidades de capa, la absorbancia satura y el cielo bajo entero queda blanco opaco:
            // una banda de leche de lado a lado, que es exactamente lo que salía y lo que más
            // alejaba el render de la referencia. Con el tope, un cúmulo tiene la misma opacidad
            // arriba y cerca del horizonte.
            const float maxPath = 900.0;
            t1 = min(t1, t0 + maxPath);

            const int steps = 26;
            const int lightSteps = 4;
            float dt = (t1 - t0) / steps;

            // El desplazamiento inicial es por píxel (dither determinista): sin esto, 26 pasos
            // dejan escalones visibles en el degradado de la nube.
            float jitter = Hash13(float3(origin.xz * 0.5, direction.x * 37.0));
            float t = t0 + dt * jitter;

            float3 scatter = float3(0.0, 0.0, 0.0);
            float transmittance = 1.0;
            float3 sun = SunDirection();

            for (int i = 0; i < steps; i++)
            {
                float3 position = origin + direction * t;
                float density = CloudDensity(position);
                if (density > 0.002)
                {
                    // Transmitancia hacia el sol: 4 pasos gruesos alcanzan para el auto-sombreado
                    // (que es lo que da el relieve de la nube).
                    float shadow = 0.0;
                    for (int j = 0; j < lightSteps; j++)
                    {
                        shadow += CloudDensity(position + sun * (28.0 * (j + 1)));
                    }
                    float sunTransmittance = exp(-shadow * 1.15);

                    float cosAngle = dot(direction, sun);
                    // Fase de Henyey-Greenstein con un lóbulo frontal fuerte: el sol "enciende" el
                    // borde de las nubes cuando está adelante (el efecto del amanecer).
                    float g = 0.62;
                    float phase = (1.0 - g * g) / pow(1.0 + g * g - 2.0 * g * cosAngle, 1.5);

                    // La nube se enciende con el sol de ESTA escena: el peso de la fase hacia el sol,
                    // su sesgo y el peso del ambiente salen del estilo (mediodía brillante contra
                    // anochecer apagado).
                    float3 lit = SunColor() * (phase * StyleCloudLight.x + StyleCloudLight.y) * sunTransmittance
                               + SkyAmbient() * StyleCloudLight.z;
                    float stepAlpha = 1.0 - exp(-density * dt * StyleCloudLight.w);
                    scatter += transmittance * lit * stepAlpha;
                    transmittance *= 1.0 - stepAlpha;
                    if (transmittance < 0.02) break;
                }
                t += dt;
            }

            // Algodón: 26 pasos de marcher dan la FORMA de la nube (el ruido de la densidad tiene la
            // escala del cúmulo), pero la superficie queda lisa. El atlas pone el grano con la
            // posición del medio de la capa: ~45 unidades por celda, que visto desde el suelo es el
            // tamaño de un puff.
            float3 cloudSurface = origin + direction * (t0 + (t1 - t0) * 0.5);
            float puff = DetailSample(cloudSurface.xz, 0.022, float2(3.0, 0.0));
            scatter *= 0.78 + 0.46 * puff;

            return float4(scatter, (1.0 - transmittance) * horizonFade);
        }

        // Mezcla de la capa de nubes sobre el cielo. <paramref name="clouds"/> viene PREMULTIPLICADO
        // (scatter ya trae la transmitancia y el paso adentro), así que el compuesto es
        // fondo*(1-alfa) + scatter. Antes se hacía lerp(cielo, scatter, alfa), que trata al scatter
        // como si fuera un color: en los bordes semiopacos eso apaga la nube.
        float3 CompositeClouds(float3 sky, float4 clouds)
        {
            float alpha = saturate(clouds.a);
            return sky * (1.0 - alpha) + clouds.rgb;
        }

        // Exposición fija y tonemapping ACES (aproximación de Narkowicz). Todo el mundo de la
        // escena pasa por acá: sin esto la escena escribe luz lineal cruda al back buffer y se ve
        // "de demo técnica" por más geometría que tenga. El panel NO pasa por acá: sus píxeles ya
        // vienen listos para pantalla.
        float3 Tonemap(float3 color)
        {
            color *= StyleAmbient.w;
            const float a = 2.51;
            const float b = 0.03;
            const float c = 2.43;
            const float d = 0.59;
            const float e = 0.14;
            color = saturate((color * (a * color + b)) / (color * (c * color + d) + e));
            // El back buffer es UNORM (no sRGB): la transferencia la hace el shader.
            return pow(color, 1.0 / 2.2);
        }

        // Post de pantalla: VIÑETA. Oscurece las esquinas sin tocar el centro, con la posición
        // normalizada del píxel (NDC, de -1 a 1 en los dos ejes). Se aplica sobre el color YA en
        // pantalla (después del tonemap), igual en la geometría y en el cielo, así no hay costura
        // entre el horizonte y el fondo. El panel de métricas no pasa por acá (es UI terminada).
        float3 Vignette(float3 display, float2 ndc)
        {
            float amount = smoothstep(0.55, 1.30, length(ndc)) * StyleMisc.y;
            return display * (1.0 - saturate(amount));
        }
        """;

    /// <summary>Vertex shader de la geometría: una rama por tipo de malla.</summary>
    internal const string GeometryVertexShader =
        """
        struct VSInput
        {
            float3 Position : POSITION;
            float3 Normal   : NORMAL;
            float2 Uv       : TEXCOORD;   // coordenada de textura del modelo (los procedurales la dejan en 0)
        };

        struct VSOutput
        {
            float4 Position      : SV_POSITION;
            float3 Normal        : NORMAL;
            float3 WorldPosition : TEXCOORD0;
            float3 Local         : TEXCOORD1;   // posición local del modelo (briznas: doblez por el viento)
            float4 Params        : TEXCOORD2;   // x = tipo, y = altura del terreno, z = fase, w = parámetro
            float2 Uv            : TEXCOORD3;   // textura del material
            float4 MaterialTint  : TEXCOORD4;   // tinta y escala de UV (ver InstanceData)
            float4 MaterialParams : TEXCOORD5;  // fuerzas del material (ver InstanceData)
            noperspective float2 Ndc : TEXCOORD6;   // posición de pantalla normalizada (-1..1), para la viñeta
        };

        VSOutput VSMain(VSInput input, InstanceData instance)
        {
            float kind = instance.Orientation.z;
            float3 world;
            float3 normal;
            float3 local = input.Position;
            float height = 0.0;
            // La UV del sprite de partícula GIRA con su cuadro (ver la rama de abajo); el resto de los
            // tipos pasa la del vértice tal cual.
            float2 uv = input.Uv;

            if (kind < 0.5)
            {
                // ---- Rocas del corredor ----
                float angle = instance.Orientation.x + TimeAndParams.x * instance.Orientation.y;
                world = WrapInstance(RotateY(input.Position, angle), instance.PositionScale);
                normal = RotateY(input.Normal, angle);
            }
            else if (kind > 17.5 && kind < 18.5)
            {
                // ---- LLUVIA (kind 18): estelas que ACOMPAÑAN a la cámara ----
                // La caja de gotas viaja con el ojo: el travelling se mueve y, si la caja quedara fija
                // en el mundo, la dejaría atrás y el cuadro se secaría a los pocos segundos. Cada gota
                // cae con una función PURA del tiempo y de su fase (un frac que cicla), así que dos
                // corridas de la misma duración ven exactamente la misma lluvia.
                float phase = instance.Orientation.y;
                float fallSpeed = 0.55 + instance.Orientation.w * 0.55;   // vueltas por segundo
                float cycle = 1.0 - frac(phase + TimeAndParams.x * fallSpeed);
                const float rainHeight = 26.0;

                // Ancla: el desplazamiento horizontal de la gota (fijo, relativo al ojo) y su altura,
                // QUE CAE. La caja va de −9 a +17 m sobre el ojo: cubre la calle y el cielo de arriba.
                float3 anchor = CameraPositionWS.xyz
                              + float3(instance.PositionScale.x, cycle * rainHeight - 9.0, instance.PositionScale.z);

                // El quad local es (x = ancho unitario ±1, y = largo 0..1). Se orienta con el ARRIBA
                // DEL MUNDO (la lluvia cae vertical) y la derecha de la vista, así que la estela
                // siempre se ve de canto y nunca de perfil. El viento la inclina apenas.
                float3 toCamera = CameraPositionWS.xyz - anchor;
                float horizontalDistance = max(length(toCamera.xz), 0.0001);
                float3 right = float3(toCamera.z / horizontalDistance, 0.0, -toCamera.x / horizontalDistance);
                // El viento sigue la misma dirección en el mundo: el extremo superior de la
                // estela queda contra el viento, detrás de la gota que cae.
                float3 windDirection = float3(0.14, 0.0, 0.09);
                world = anchor
                      + right * (input.Position.x * 0.013)
                      - windDirection * input.Position.y
                      + float3(0.0, 1.0, 0.0) * (input.Position.y * instance.PositionScale.w);

                normal = -toCamera / max(length(toCamera), 0.0001);
                height = 0.0;
            }
            else if (kind > 19.5 && kind < 21.5)
            {
                // ---- HALO (kind 20) y VAPOR (kind 21): sprites que miran a la cámara ----
                // El halo es un quad centrado; el vapor, un quad apoyado en el piso que crece
                // hacia arriba. La derecha sale del vector a la cámara y el arriba es el del mundo:
                // así el vapor siempre se ve de pie y el halo siempre de frente.
                float3 anchor = instance.PositionScale.xyz;
                float3 toCamera = CameraPositionWS.xyz - anchor;
                float horizontalDistance = max(length(toCamera.xz), 0.0001);
                float3 right = float3(toCamera.z / horizontalDistance, 0.0, -toCamera.x / horizontalDistance);
                float3 up = float3(0.0, 1.0, 0.0);
                if (kind < 20.5)
                {
                    float size = instance.PositionScale.w;
                    world = anchor + right * (input.Position.x * size) + up * (input.Position.y * size);
                }
                else
                {
                    float width = instance.PositionScale.w;
                    float plumeHeight = instance.Orientation.x;
                    world = anchor + right * (input.Position.x * width) + up * (input.Position.y * plumeHeight);
                }
                normal = -toCamera / max(length(toCamera), 0.0001);
                height = 0.0;
            }
            else
            {
                // ---- Material texturado (modelos glTF y geometría propia de los dioramas) ----
                // Colocación pura: giro en Y, escala y traslación. No hay animación por tipo porque
                // acá el TIPO no es una forma: lo que distingue un objeto de otro es su MATERIAL (las
                // texturas del atlas y los cuatro números de la instancia).
                float yaw = instance.Orientation.x;
                world = instance.PositionScale.xyz + RotateY(input.Position, yaw) * instance.PositionScale.w;
                normal = RotateY(input.Normal, yaw);
                height = 0.0;
            }
            VSOutput output;
            output.Position = mul(float4(world, 1.0), ViewProjection);
            // Posición normalizada de pantalla para la viñeta. Si el vértice queda detrás de la
            // cámara (w <= 0) se deja en cero: el recorte del triángulo ya no lo dibuja.
            output.Ndc = output.Position.xy * (output.Position.w > 0.00001 ? 1.0 / output.Position.w : 0.0);
            output.Normal = normal;
            output.WorldPosition = world;
            output.Local = local;
            output.Params = float4(kind, height, instance.Orientation.y, instance.Orientation.w);
            output.Uv = uv;
            output.MaterialTint = instance.MaterialTint;
            output.MaterialParams = instance.MaterialParams;
            return output;
        }
        """;

    /// <summary>
    /// Pixel shader de la geometría, con una rama por tipo de malla: rocas del corredor,
    /// lluvia y geometría con material. Todo pasa por <c>Tonemap</c> y por la perspectiva
    /// aérea (que usa el mismo cielo que el fondo, así el horizonte funde en vez de cortar).
    /// </summary>
    internal const string GeometryPixelShader =
        """
        // Bruma por distancia: devuelve CUÁNTO cielo se mezcla, no un color para sumar a lo que ya
        // hay. La niebla aditiva satura cualquier geometría lejana a un blanco plano —con el
        // horizonte amaneciendo, el cañón entero terminaba del color del cielo y no se veían ni las
        // paredes ni el río—; mezclando, lo lejano se acerca al color del cielo sin perder la forma.
        //
        // Se apoya en el suelo (heightFalloff): mirando hacia abajo desde el aire el valle se ve
        // nítido, y mirando al horizonte todo se funde con él, que es como se ve un amanecer.
        float AerialDensity(float3 worldPosition, float distanceToCamera)
        {
            // La bruma es del ESTILO: el aire limpio de la postal y el del anochecer azul tienen
            // densidades y alturas distintas, y ninguna escena toca la de la otra.
            float heightFalloff = exp(-max(0.0, worldPosition.y - StyleAerial.y) / StyleAerial.z);

            // Con mucho cielo mezclado la escena se ve como una duna de yeso: por eso la densidad es
            // baja y el peso lo pone la distancia, no el color.
            return saturate(1.0 - exp(-distanceToCamera * StyleAerial.x * heightFalloff));
        }

        float3 ShadeRock(VSOutput input, float3 n, float3 view, float3 light)
        {
            float diffuse = saturate(dot(n, light));
            float3 half3 = normalize(light + view);
            float specular = pow(saturate(dot(n, half3)), 42.0);
            float rim = pow(1.0 - saturate(dot(n, view)), 3.0);

            float phase = frac(sin(dot(input.Local, float3(12.9898, 78.233, 37.719))) * 43758.5453);
            float3 cool = float3(0.16, 0.55, 0.95);
            float3 warm = float3(0.95, 0.42, 0.66);
            float3 albedo = lerp(cool, warm, phase) * (0.55 + 0.45 * saturate(input.Params.w));

            // El tinte del material es del ESTILO: la misma piedra se lee de amanecer o de noche
            // azul sin que el material (esta función) tenga una rama por escena.
            albedo *= lerp(float3(1.0, 1.0, 1.0), StyleGroundTint.rgb, StyleGroundTint.w);

            float3 q = input.WorldPosition * 1.7 + TimeAndParams.x * 0.35;
            float noise = 0.0;
            // [loop] y NO [unroll]: fxc desenrolla 96 iteraciones de una cadena SERIAL (no gana
            // nada) y con el inlining del PBR el optimizador entra en un acantilado de minutos:
            // medido con [unroll], el PS de geometría no terminaba de compilar en 150 s (el VS:
            // 278 ms). Con forma de bucle la matemática es idéntica y compila en segundos.
            [loop]
            for (int i = 0; i < 96; i++)
            {
                noise += Hash13(q);
                q = q * 1.61 + float3(noise, noise, noise) * 0.37;
            }
            noise /= 96.0;

            float3 color = albedo * (0.09 + 0.91 * diffuse);
            color += specular * 0.55;
            color += rim * 0.35 * float3(0.45, 0.72, 1.0);
            // Grano de piedra: el ruido de arriba (96 iteraciones de hash) es del TERRENO, la textura
            // es de la CARA. Sin esto las rocas del corredor se ven como plástico facetado.
            float gravel = DetailSample(input.WorldPosition.xz + input.Local.xy * 0.6, 0.95, float2(1.0, 0.0));
            return color * (0.78 + 0.44 * noise) * (0.80 + 0.42 * gravel);
        }

        // Normal SIEMPRE del lado del ojo: las chapas (pétalos, alas, paneles del emblema) no tienen
        // espesor y el culling está apagado en las cuatro APIs; sin esto, media cara se sombrea con
        // la normal al revés y sale negra.
        float3 FaceNormal(float3 n, float3 view)
        {
            // Sin ternario (condición escalar + ramas float3): el validador de SPIR-V del dxc
            // rechaza ese OpSelect. lerp/step es exactamente lo mismo y pasa limpio.
            return lerp(n, -n, step(dot(n, view), 0.0));
        }

        // =====================================================================
        // Materiales: PBR (GGX), ambiente del cielo y sombras
        // =====================================================================
        // Un solo motor de sombreado para TODOS los materiales: albedo + metalicidad + rugosidad.
        // Cambiar un material es cambiar tres números, no escribir otro sombreado — y es lo que
        // separa el vidrio del cromo, del agua, de la tela y de la hoja sin fórmulas ad-hoc por
        // objeto (que es lo que hacía que todo se viera "de colores planos").

        float DistributionGgx(float nDotH, float roughness)
        {
            float alpha = max(0.0025, roughness * roughness);
            float alpha2 = alpha * alpha;
            float denominator = nDotH * nDotH * (alpha2 - 1.0) + 1.0;
            return alpha2 / (3.14159265 * denominator * denominator);
        }

        float GeometrySmith(float nDotV, float nDotL, float roughness)
        {
            float k = (roughness + 1.0) * (roughness + 1.0) / 8.0;
            float viewTerm = nDotV / (nDotV * (1.0 - k) + k);
            float lightTerm = nDotL / (nDotL * (1.0 - k) + k);
            return viewTerm * lightTerm;
        }

        float3 FresnelSchlick(float cosTheta, float3 f0)
        {
            return f0 + (1.0 - f0) * pow(saturate(1.0 - cosTheta), 5.0);
        }

        // =================================================================
        // Entorno del HDRI (IBL)
        // =================================================================

        /// <summary>
        /// Evalúa los 9 armónicos esféricos del entorno con un kernel por banda: bands.x/y/z pesan las
        /// bandas 0, 1 y 2.
        ///
        /// OJO: es el MISMO polinomio y los MISMOS ejes que usa la proyección en C# (ver
        /// <c>SceneEnvironment.EvaluateBasis</c>): el componente "z" de la base es el ARRIBA del
        /// mundo, o sea que se evalúa con los ejes permutados (x, z, y). Si acá cambia un signo, un
        /// orden o un eje, el entorno entra girado y la luz viene del lado equivocado — sin ningún
        /// error visible más que un ambiente raro.
        /// </summary>
        float3 EnvShEval(float3 direction, float3 bands)
        {
            float ux = direction.x;
            float uy = direction.z;
            float uz = direction.y;
            return bands.x * (EnvSh[0].rgb * 0.282095)
                 + bands.y * (EnvSh[1].rgb * (0.488603 * uy)
                            + EnvSh[2].rgb * (0.488603 * uz)
                            + EnvSh[3].rgb * (0.488603 * ux))
                 + bands.z * (EnvSh[4].rgb * (1.092548 * ux * uy)
                            + EnvSh[5].rgb * (1.092548 * uy * uz)
                            + EnvSh[6].rgb * (0.315392 * (3.0 * uz * uz - 1.0))
                            + EnvSh[7].rgb * (1.092548 * ux * uz)
                            + EnvSh[8].rgb * (0.546274 * (ux * ux - uy * uy)));
        }

        /// <summary>
        /// Irradiancia difusa del entorno en una dirección: el kernel del COSENO, que en armónicos son
        /// los pesos 1, 2/3 y 1/4 (Ramamoorthi &amp; Hanrahan). Es la luz que recibe una superficie que
        /// mira a <paramref name="direction"/>.
        ///
        /// El <c>max(0)</c> no es decorativo: un HDRI es una función MUY picuda (una calle de noche son
        /// unos faroles sobre negro) y la banda 2 de su reconstrucción puede pasar por debajo de cero
        /// en la dirección opuesta a la fuente. Sin el recorte eso daría un ambiente NEGATIVO —una
        /// superficie restando luz— en los planos que miran al lado oscuro.
        /// </summary>
        float3 EnvIrradiance(float3 direction)
        {
            return max(EnvShEval(direction, float3(1.0, 0.6666667, 0.25)), 0.0);
        }

        /// <summary>
        /// Reflejo del entorno con RUGOSIDAD: el mismo polinomio con un kernel que se AFILA con la
        /// rugosidad (exp(-l(l+1)α), con α = rugosidad²). La banda 0 (el promedio del entorno) nunca se
        /// afila, así que un material muy rugoso cae al promedio y no a negro.
        /// </summary>
        float3 EnvReflection(float3 direction, float roughness)
        {
            float alpha = roughness * roughness;
            return max(EnvShEval(direction, float3(1.0, exp(-2.0 * alpha), exp(-6.0 * alpha))), 0.0);
        }

        // Irradiancia del cielo en una dirección: promedio hemisférico del MISMO cielo que se ve de
        // fondo (azul del cenit arriba, claro del horizonte al ras). Es lo que hace que un objeto se
        // vea al aire libre en vez de sombreado con una constante.
        //
        // Con entorno (EnvParams.x) la fuente cambia de "lo que inventó el estilo" a "lo que se midió
        // en el lugar": la misma arquitectura de una sola función, configurada por datos, que el resto
        // del motor. La escena sin HDRI (o con el HDRI ilegible) conserva el camino procedural tal
        // cual, así que esto no cambia NINGUNA escena que no declare su entorno.
        float3 SkyIrradiance(float3 n)
        {
            float3 upColor = SkyColor(float3(0.0, 1.0, 0.0));
            float3 horizonColor = SkyColor(normalize(float3(n.x, 0.10, n.z)));
            float3 procedural = lerp(horizonColor, upColor, saturate(n.y * 0.5 + 0.5)) * 0.60;
            if (EnvParams.x <= 0.0) return procedural;
            return EnvIrradiance(n);
        }

        // Reflejo del entorno con RUGOSIDAD: espejo se lleva el cielo nítido (y las NUBES, con una
        // muestra de la capa), rugoso se cae al promedio del cielo. Es lo que hace que el agua y el
        // vidrio reflejen el mundo en vez de un color.
        float3 SkyReflection(float3 direction, float roughness)
        {
            // Cuánto detalle direccional del cielo (degradado, luna, nubes) se ve en el reflejo:
            // solo las superficies LISAS lo muestran; las rugosas devuelven el promedio.
            float detail = saturate(1.0 - roughness * 2.4);

            float3 sharp = SkyColor(direction);
            // Las nubes en el reflejo se pagan solo si la escena las quiere y la superficie es lo
            // bastante lisa para verse: es una marcha DENTRO del specular.
            if (detail > 0.01 && StyleMisc.x > 0.0 && direction.y > 0.02)
            {
                float toLayer = (StyleCloudBand.x - CameraPositionWS.y) / direction.y;
                if (toLayer > 0.0)
                {
                    float density = CloudDensity(CameraPositionWS.xyz + direction * toLayer);
                    sharp = lerp(sharp, float3(1.05, 1.05, 1.05), saturate(density * StyleMisc.x));
                }
            }

            float3 blurry = SkyIrradiance(float3(0.0, 1.0, 0.0)) * 1.5;
            float3 procedural = lerp(sharp, blurry, saturate(roughness * 0.9));
            if (EnvParams.x <= 0.0) return procedural;

            // Con HDRI, los 9 armónicos dan la luz MEDIA del lugar pero no tienen detalle: en un
            // charco o un vidrio el reflejo salía como un plano de color. A las superficies lisas
            // se les suma el cielo procedural (degradado + luna + nubes) sobre el promedio del
            // entorno: es lo que devuelve la luna y las nubes en el agua.
            float3 env = EnvReflection(direction, roughness);
            return env * lerp(1.0, 0.72, detail) + sharp * (detail * 0.85);
        }

        /// <summary>
        /// Altura del TERRENO del shader para esta escena: el campo del valle/cauce del corredor.
        /// </summary>
        float TerrainFieldHeight(float2 xz)
        {
            return CanyonHeight(xz);
        }

        /// <summary>
        /// Sombra del TERRENO: marcha del campo de altura hacia el sol. Las lomas se dan sombra entre
        /// sí, que es lo que pone los valles en penumbra y le da profundidad al campo.
        /// </summary>
        float TerrainShadow(float3 worldPosition)
        {
            float3 sun = SunDirection();
            if (sun.y <= 0.03) return 0.0;

            float t = 2.5;
            float shadow = 1.0;
            // [loop]: las copias del campo de altura inlineadas por cada sitio de llamada
            // multiplicaban el trabajo del optimizador sin cambiar el resultado.
            [loop]
            for (int i = 0; i < 12; i++)
            {
                float3 samplePosition = worldPosition + sun * t;
                float ground = TerrainFieldHeight(samplePosition.xz);
                shadow = min(shadow, saturate((samplePosition.y - ground) * 0.30));
                t *= 1.6;
            }
            return shadow;
        }

        /// <summary>
        /// Sombra de los OBJETOS del primer plano: un rayo-esfera por caster contra el sol. Sin
        /// pasada de sombras (que costaría pipeline nuevo en las cuatro APIs), es lo que hace que el
        /// árbol y las flores se APOYEN en el pasto. Con penumbra: el borde se abre con la distancia
        /// porque el sol no es un punto.
        /// </summary>
        float ObjectShadow(float3 worldPosition)
        {
            float3 toSun = SunDirection();
            float shadow = 1.0;
            [loop]
            for (int i = 0; i < MaxShadowCasters; i++)
            {
                float4 caster = ShadowCasters[i];
                if (caster.w <= 0.0) continue;

                float3 toCenter = caster.xyz - worldPosition;
                float along = dot(toCenter, toSun);
                if (along <= 0.0) continue;

                float3 perpendicular = toCenter - toSun * along;
                float radius = caster.w + along * 0.045;
                shadow = min(shadow, smoothstep(radius * 0.5, radius, length(perpendicular)));
            }
            return shadow;
        }

        /// <summary>
        /// Oclusión AMBIENTAL de la escena: cuánto del HEMISFERIO que mira una superficie está
        /// tapado por los objetos cercanos (las esferas de ShadowCasters: autos, cajas, postes) y
        /// por el propio piso. Se aplica SOLO a la luz indirecta (cielo/IBL y reflejos): las luces
        /// directas ya traen su sombra (shadow map / sombra analítica) y no se tocan. Es lo que
        /// apoya los objetos contra la calle y oscurece las esquinas y la base de las paredes.
        ///
        /// No es un pase SSAO (el motor dibuja en un solo pase y no lee el búfer de color): es una
        /// oclusión analítica con los ocultadores que la escena ya declara, así que cuesta un bucle
        /// corto por píxel y sale igual en las cuatro APIs sin agregar recursos.
        /// </summary>
        float AmbientOcclusion(float3 worldPosition, float3 normal)
        {
            // Apagada desde los gráficos de la corrida (StyleMisc.z = 0): sale en la primera línea,
            // sin recorrer los ocultadores, y no oscurece rincones ni contactos.
            if (StyleMisc.z < 0.5) return 1.0;

            float occlusion = 1.0;
            [loop]
            for (int i = 0; i < MaxShadowCasters; i++)
            {
                float4 caster = ShadowCasters[i];
                if (caster.w <= 0.0) continue;

                float3 toCenter = caster.xyz - worldPosition;
                float distSq = dot(toCenter, toCenter);
                float reach = caster.w * 2.4;
                if (distSq >= reach * reach) continue;

                float distance = sqrt(distSq);
                float direction = dot(normal, toCenter / max(1e-4, distance)) * 0.5 + 0.5;
                float blob = saturate((caster.w * caster.w) / max(1e-4, distSq));
                float falloff = 1.0 - saturate(distance / reach);
                occlusion *= 1.0 - 0.85 * blob * direction * falloff;
            }

            // El piso tapa el hemisferio de lo que está pegado a él (base de paredes, ruedas,
            // cajas). Las superficies que miran al cielo no se tocan; las verticales se oscurecen
            // solo en el primer metro y medio.
            float contact = saturate(1.0 - worldPosition.y / 1.6);
            float facing = saturate(normal.y * 0.5 + 0.5);
            occlusion *= lerp(1.0, lerp(0.55, 1.0, facing), contact);

            return saturate(occlusion);
        }

        /// <summary>
        /// Suma de las LUCES PUNTUALES de la escena sobre un punto: faroles, carteles de neón y
        /// lámparas. Cada una es una esfera (posición + radio) con caída suave hasta el radio, así que
        /// una luz no deja un borde visible donde se apaga. Es el MISMO motor PBR que el sol (GGX +
        /// Fresnel): lo único distinto es que la dirección va del punto a la luz y que hay atenuación
        /// por distancia, así que un metal reacciona igual con el sol que con un cartel.
        /// </summary>
        float3 PointLightSum(float3 albedo, float metallic, float roughness, float3 n, float3 view, float3 worldPosition)
        {
            // El contador va en TimeAndParams.y (ver los backends): una escena sin luces puntuales
            // sale del bucle en la primera vuelta y no paga nada.
            int count = (int)TimeAndParams.y;
            if (count <= 0) return float3(0.0, 0.0, 0.0);

            float3 f0 = lerp(float3(0.045, 0.045, 0.045), albedo, metallic);
            float nDotV = saturate(dot(n, view)) + 1e-4;
            float3 sum = float3(0.0, 0.0, 0.0);

            // [loop] y NO [unroll]: el cuerpo es el PBR completo, y desenrollar ocho copias multiplica
            // el trabajo del optimizador sin cambiar el resultado (misma nota que en ShadeRock).
            [loop]
            for (int i = 0; i < MaxPointLights; i++)
            {
                if (i >= count) break;

                float4 positionRadius = PointLightPositionRadius[i];
                if (positionRadius.w <= 0.0) continue;

                float3 toLight = positionRadius.xyz - worldPosition;
                float distance = length(toLight);
                if (distance >= positionRadius.w) continue;

                float3 direction = toLight / max(1e-4, distance);
                float nDotL = saturate(dot(n, direction));
                if (nDotL <= 0.0) continue;

                // Caída: la ventana (1 - d/r)² apaga la luz justo en el radio (sin salto visible) y el
                // 1/(1 + d²·k) es la ley de cuadrado inverso con un piso, que evita el infinito sobre
                // la fuente. La k la elige el estilo de la escena.
                float window = saturate(1.0 - distance / positionRadius.w);
                float attenuation = window * window / (1.0 + distance * distance * 0.22);

                float3 halfway = normalize(direction + view);
                float nDotH = saturate(dot(n, halfway));
                float vDotH = saturate(dot(view, halfway));
                float3 fresnel = FresnelSchlick(vDotH, f0);
                float shape = DistributionGgx(nDotH, roughness) * GeometrySmith(nDotV, nDotL, roughness);
                float3 specular = shape * fresnel / max(1e-4, 4.0 * nDotV * nDotL);
                float3 diffuse = (1.0 - fresnel) * (1.0 - metallic) * albedo * (1.0 / 3.14159265);

                float4 colorIntensity = PointLightColorIntensity[i];
                sum += (diffuse + specular) * colorIntensity.rgb * colorIntensity.w * nDotL * attenuation;
            }
            return sum;
        }

        /// <summary>
        /// Sombra proyectada del SOL en un punto del mundo (ver README-SOMBRAS.md): proyecta el punto
        /// al espacio de luz y compara su profundidad contra el shadow map, con un PCF de 3×3.
        ///
        /// Es la diferencia con las sombras analíticas de esfera (<see cref="ObjectShadow"/>): acá la
        /// geometría proyecta SOLA —no hay que declarar una esfera por objeto— y las paredes, los autos
        /// y las cajas proyectan su forma real y no una mancha redonda.
        ///
        /// Devuelve 1 (sin sombra) fuera del volumen: si el volumen no cubriera todo, es preferible el
        /// borde del mapa a una sombra negra donde el mapa se termina.
        /// </summary>
        float ShadowFactor(float3 worldPosition)
        {
            if (ShadowParams.x <= 0.0) return 1.0;

            float4 lightClip = mul(float4(worldPosition, 1.0), LightViewProjection);
            float3 lightUv = lightClip.xyz / lightClip.w;
            lightUv.xy = lightUv.xy * 0.5 + 0.5;
            if (any(lightUv.xy < 0.0) || any(lightUv.xy > 1.0)) return 1.0;

            // El sesgo va en profundidad y en espacio de luz: es lo que evita el acné de sombra (una
            // superficie sombreándose a sí misma por el error de cuantización del mapa).
            lightUv.z -= ShadowParams.y;

            // 'texelStep' y no 'step': 'step' es una función intrínseca del lenguaje y taparla con una
            // variable es pedirle problemas al compilador (y al que lea el shader después).
            float texelStep = ShadowParams.z * ShadowParams.w;
            // Radio del PCF: 0 = una muestra, 1 = 3×3 (look de siempre), 2 = 5×5. Viaja en
            // EnvParams.y (ver SceneEnvironmentConstants). El paso se reparte sobre el radio para
            // que el ancho total del filtro no cambie al subir la calidad.
            int radius = (int)(EnvParams.y + 0.5);
            float total = 0.0;
            if (radius <= 0)
            {
                total = ShadowMap.SampleCmpLevelZero(ShadowSampler, lightUv.xy, lightUv.z);
                return lerp(1.0, total, ShadowParams.x);
            }
            if (radius == 1)
            {
                [unroll]
                for (int y = -1; y <= 1; y++)
                {
                    [unroll]
                    for (int x = -1; x <= 1; x++)
                    {
                        total += ShadowMap.SampleCmpLevelZero(
                            ShadowSampler, lightUv.xy + float2(x, y) * texelStep, lightUv.z);
                    }
                }
                // La fuerza mezcla contra 1 (sin sombra), así una escena puede pedir sombras suaves.
                return lerp(1.0, total * (1.0 / 9.0), ShadowParams.x);
            }
            float step5 = texelStep * 0.5;
            [unroll]
            for (int y = -2; y <= 2; y++)
            {
                [unroll]
                for (int x = -2; x <= 2; x++)
                {
                    total += ShadowMap.SampleCmpLevelZero(
                        ShadowSampler, lightUv.xy + float2(x, y) * step5, lightUv.z);
                }
            }
            return lerp(1.0, total * (1.0 / 25.0), ShadowParams.x);
        }

        /// <summary>
        /// Motor de sombreado. <paramref name="occlusion"/> llega ya calculada desde el sitio que
        /// llama: el terreno recibe también la sombra de los objetos y los objetos no (si no, una
        /// copa se haría sombra a sí misma y quedaría negra).
        /// </summary>
        float3 ShadePbr(float3 albedo, float metallic, float roughness, float3 n, float3 view, float3 light,
                        float3 worldPosition, float occlusion, float3 emissive)
        {
            float3 halfway = normalize(light + view);
            float nDotL = saturate(dot(n, light));
            float nDotV = saturate(dot(n, view)) + 1e-4;
            float nDotH = saturate(dot(n, halfway));
            float vDotH = saturate(dot(view, halfway));

            // f0 = 0,045 en dieléctricos (plástico, agua, hoja) y el ALBEDO en metales (cromo, vidrio
            // espejado): es lo que hace que el metal se vea metálico y no blanco.
            float3 f0 = lerp(float3(0.045, 0.045, 0.045), albedo, metallic);
            float3 fresnel = FresnelSchlick(vDotH, f0);
            float specularShape = DistributionGgx(nDotH, roughness) * GeometrySmith(nDotV, nDotL, roughness);
            float3 specular = specularShape * fresnel / max(1e-4, 4.0 * nDotV * nDotL);

            float3 diffuse = (1.0 - fresnel) * (1.0 - metallic) * albedo * (1.0 / 3.14159265);
            // El término DIRECTO del sol lleva la sombra proyectada; el ambiente y el IBL no (una
            // superficie en sombra sigue recibiendo el cielo, que es justamente lo que la hace leer
            // como sombra y no como un agujero negro).
            float3 color = (diffuse + specular) * SunColor() * StyleSunLight.w * nDotL * occlusion
                         * ShadowFactor(worldPosition);

            // Ambiente: el cielo ilumina el difuso y el reflejo del entorno va con la rugosidad.
            // La oclusión ambiental (mapa ARM × ocultadores de la escena) pesa acá y NO en las
            // luces directas: es luz indirecta la que falta en un rincón o debajo de un auto.
            float ambientOcclusion = occlusion * AmbientOcclusion(worldPosition, n);
            color += albedo * (1.0 - metallic) * SkyIrradiance(n) * lerp(0.35, 1.0, ambientOcclusion);
            color += SkyReflection(reflect(-view, n), roughness) * FresnelSchlick(nDotV, f0)
                   * (1.0 - roughness * 0.75) * lerp(0.50, 1.0, ambientOcclusion);

            // Luces PUNTUALES de la escena (faroles, carteles, lámparas): una calle de noche se lee
            // por sus fuentes, no por el sol. El contador viaja en TimeAndParams.y y una escena sin
            // luces sale del bucle en la primera vuelta (no cuesta). El término se suma acá —y no en
            // cada material— porque es el mismo motor para todos: metal, vidrio, asfalto y tela
            // responden a la misma luz.
            color += PointLightSum(albedo, metallic, roughness, n, view, worldPosition) * occlusion;
            return color + emissive;
        }

        /// <summary>
        /// Material con TEXTURAS: el camino que usan los modelos glTF y la geometría de los dioramas.
        /// Albedo, mapa de normales y ARM (oclusión, rugosidad, metalicidad) salen del atlas de
        /// materiales (ver <c>Scenes.MaterialAtlas</c>) por la ranura que trae la instancia, y la
        /// tinta, la escala de UV y las fuerzas del material viajan con ella.
        ///
        /// El marco tangente se arma por DERIVADAS en vez de por vértice: las mallas del motor no
        /// traen tangentes, y agregarlas engordaría cada vértice un 40% para todos los modelos —incluso
        /// los que no tienen mapa de normales—. Con el gradiente de la posición de mundo y de la UV
        /// (el marco de Mikkelsen) el relieve sale igual de bien y sobrevive al instanciado.
        /// </summary>
        float3 ShadeTextured(VSOutput input, float3 nRaw, float3 view, float3 light)
        {
            float3 n = FaceNormal(nRaw, view);
            float slot = input.Params.w;
            float2 uv = input.Uv;

            // El albedo se decodifica a mano: el arreglo RGBA8 es UNO para todos los materiales, así
            // que no puede ser sRGB por rebanada (el ARM va lineal). El albedo es la rebanada par de
            // la ranura y el ARM la impar (ver MaterialAtlas.RgbaMapsPerSlot).
            float rgbaSlice = slot * 2.0;
            float3 albedo = pow(saturate(MaterialMaps.Sample(MaterialSampler, float3(uv, rgbaSlice)).rgb), 2.2)
                          * input.MaterialTint.rgb;
            float3 arm = MaterialMaps.Sample(MaterialSampler, float3(uv, rgbaSlice + 1.0)).rgb;
            // El normal llega en BC5 (U,V): la Z se reconstruye del par, que la normal es unitaria.
            float2 normalPacked = NormalMaps.Sample(MaterialSampler, float3(uv, slot)).rg;

            float3 dpdx = ddx(input.WorldPosition);
            float3 dpdy = ddy(input.WorldPosition);
            float2 duvdx = ddx(uv);
            float2 duvdy = ddy(uv);
            float3 tangent = dpdx * duvdy.y - dpdy * duvdx.y;
            float3 bitangent = dpdy * duvdx.x - dpdx * duvdy.x;
            float inverse = rsqrt(max(1e-12, max(dot(tangent, tangent), dot(bitangent, bitangent))));

            float2 normalXY = normalPacked * 2.0 - 1.0;
            float3 mapped = float3(normalXY, sqrt(saturate(1.0 - dot(normalXY, normalXY))));
            mapped.xy *= input.MaterialParams.x;
            n = normalize(mul(float3x3(tangent * inverse, bitangent * inverse, n), mapped));

            float occlusion = arm.r;
            float roughness = saturate(arm.g * input.MaterialParams.y);
            float metallic = saturate(arm.b * input.MaterialParams.z);
            // Emisión: el objeto BRILLA con su propia tinta (carteles de neón, ventanas encendidas,
            // pantallas). Un material con fuerza cero es un objeto común y no paga nada por esto.
            float3 emissive = input.MaterialTint.rgb * input.MaterialParams.w;

            return ShadePbr(albedo, metallic, roughness, n, view, light,
                            input.WorldPosition, occlusion, emissive);
        }

        /// <summary>
        /// Calzada y vereda MOJADAS (kind 19): el material real (asfalto u hormigón) con el agua de
        /// la lluvia encima. La vereda (|x| > 5) se trata distinto de la calzada: hormigón húmedo con
        /// brillo parejo y charcos chicos y poco profundos donde todavía se ve el paño; la calzada
        /// tiene charcos más marcados en la cuneta. El agua no es una mancha pintada: cambia
        /// rugosidad, normal y albedo, y devuelve el reflejo de las luces y del cielo.
        /// </summary>
        float3 ShadeWetRoad(VSOutput input, float3 nRaw, float3 view, float3 light)
        {
            float3 n = FaceNormal(nRaw, view);
            float slot = input.Params.w;
            float2 uv = input.Uv;

            // Mismo muestreo y mismo marco tangente que ShadeTextured: el material conserva su textura
            // y su grano debajo del agua (albedo y ARM en el arreglo RGBA8, normal en BC5).
            float rgbaSlice = slot * 2.0;
            float3 albedo = pow(saturate(MaterialMaps.Sample(MaterialSampler, float3(uv, rgbaSlice)).rgb), 2.2)
                          * input.MaterialTint.rgb;
            float3 arm = MaterialMaps.Sample(MaterialSampler, float3(uv, rgbaSlice + 1.0)).rgb;
            float2 normalPacked = NormalMaps.Sample(MaterialSampler, float3(uv, slot)).rg;

            float3 dpdx = ddx(input.WorldPosition);
            float3 dpdy = ddy(input.WorldPosition);
            float2 duvdx = ddx(uv);
            float2 duvdy = ddy(uv);
            float3 tangent = dpdx * duvdy.y - dpdy * duvdx.y;
            float3 bitangent = dpdy * duvdx.x - dpdx * duvdy.x;
            float inverse = rsqrt(max(1e-12, max(dot(tangent, tangent), dot(bitangent, bitangent))));

            float2 normalXY = normalPacked * 2.0 - 1.0;
            float3 mapped = float3(normalXY, sqrt(saturate(1.0 - dot(normalXY, normalXY))));
            mapped.xy *= input.MaterialParams.x;
            float3 surfaceNormal = normalize(mul(float3x3(tangent * inverse, bitangent * inverse, n), mapped));

            float3 world = input.WorldPosition;
            float2 p = world.xz;
            float time = TimeAndParams.x;
            float distanceToCamera = distance(world, CameraPositionWS.xyz);
            float sidewalk = smoothstep(5.02, 5.12, abs(p.x));

            // ---- Charcos: DOS recetas según la superficie ----
            // Calzada: dos escalas de ruido (mancha grande alargada + borde) y la cuneta junto al
            // cordón. Vereda: menos cobertura, umbral más alto y charcos chicos; el agua se junta
            // apenas contra el cordón. Un campo de ruido suave con transición ancha producía manchas
            // gigantes de espejo oscuro que parecían baba; acá la transición es corta (línea de agua)
            // y el hormigón sigue vivo debajo.
            float broad = Fbm2(p * float2(0.16, 0.085) + float2(4.1, 2.3), 2);
            float fine = Fbm2(p * float2(0.75, 0.42) + float2(9.7, 1.3), 1);
            float gutter = smoothstep(2.9, 4.9, abs(p.x)) * (1.0 - smoothstep(5.0, 5.6, abs(p.x)));
            float crown = 1.0 - smoothstep(0.0, 3.2, abs(p.x));
            float roadField = broad * 0.66 + fine * 0.34 + gutter * 0.16 - crown * 0.03;
            float roadPuddle = smoothstep(0.535, 0.575, roadField);

            float walkBroad = Fbm2(p * float2(0.26, 0.15) + float2(1.7, 5.9), 2);
            float walkFine = Fbm2(p * float2(1.15, 0.72) + float2(8.3, 2.7), 1);
            float curbEdge = 1.0 - smoothstep(5.05, 6.1, abs(p.x));
            float walkField = walkBroad * 0.72 + walkFine * 0.28 + curbEdge * 0.07;
            float walkPuddle = smoothstep(0.585, 0.625, walkField);

            float puddle = lerp(roadPuddle, walkPuddle, sidewalk);

            // ---- Agua quieta: normal plana y ondulación suave ----
            // Las ondas de viento son analíticas (dos senos por eje) en vez de un gradiente de ruido
            // de 8 octavas: mismo movimiento, una fracción del costo por píxel. Los anillos de gota
            // solo se calculan EN charco y cerca de la cámara.
            float3 ripple = float3(0.0, 0.0, 0.0);
            if (puddle > 0.02)
            {
                float2 ruv = p * 1.9 + float2(time * 0.42, -time * 0.28);
                float rx = sin(ruv.x * 2.1 + sin(ruv.y * 1.4) * 1.6) + 0.5 * sin(ruv.x * 4.3 - ruv.y * 2.9);
                float rz = sin(ruv.y * 2.4 + sin(ruv.x * 1.7) * 1.5) + 0.5 * sin(ruv.y * 4.7 + ruv.x * 2.3);
                ripple = float3(rx, 0.0, rz) * 0.045;

                if (distanceToCamera < 26.0)
                {
                    float2 cellUv = p * 1.45;
                    float2 cell = floor(cellUv);
                    float2 cellLocal = frac(cellUv) - 0.5;
                    float dropSeed = Hash13(float3(cell, 3.7));
                    float2 dropCenter = (float2(Hash13(float3(cell, 17.3)), Hash13(float3(cell, 41.1))) - 0.5) * 0.55;
                    float2 dropDelta = cellLocal - dropCenter;
                    float dropDist = length(dropDelta);
                    float dropPhase = frac(time * 0.85 + dropSeed);
                    float ringSign = dropDist - dropPhase * 0.42;
                    float ringWidth = 0.040;
                    float ringFade = (1.0 - dropPhase) * (1.0 - dropPhase)
                                   * saturate(1.0 - distanceToCamera / 26.0);
                    float ringWave = ringSign * exp(-(ringSign * ringSign) / (ringWidth * ringWidth)) * ringFade;
                    ripple += (float3(dropDelta.x, 0.0, dropDelta.y) / max(0.05, dropDist)) * (ringWave * 2.2);
                }
            }

            // La vereda tiene relieve de hormigón más fino: el charco lo aplana casi del todo, pero
            // conserva algo de textura para no leerse como una lámina pegada.
            float flatten = puddle * lerp(1.0, 0.82, sidewalk);
            float3 wetNormal = normalize(lerp(surfaceNormal, n, flatten) + ripple * puddle);

            // ---- Rugosidad ----
            // Vereda: película de agua pareja (brillo ancho y suave) incluso fuera del charco, para
            // que los faroles dejen un reflejo alargado sobre el hormigón. Calzada: asfalto mojado.
            float texRough = saturate(arm.g * input.MaterialParams.y);
            float roadRough = clamp(texRough * 0.85, 0.38, 1.0);
            float walkRough = clamp(texRough * 0.72, 0.32, 1.0);
            float wetRough = lerp(roadRough, walkRough, sidewalk);
            float specRough = lerp(wetRough, 0.10, puddle);

            // ---- Albedo: lo mojado se oscurece, el charco deja ver el paño ----
            // Antes el charco iba a un casi-negro verdoso opaco: sobre el hormigón claro eso se veía
            // como una mancha de baba. Ahora el agua es una capa fina: oscurece el material, no lo
            // borra, y el color lo termina de poner el reflejo.
            float3 roadAlbedo = albedo * lerp(0.52, 0.24, puddle);
            roadAlbedo = lerp(roadAlbedo, float3(0.010, 0.010, 0.011), puddle * 0.90);
            float3 walkAlbedo = albedo * lerp(0.64, 0.34, puddle);
            walkAlbedo = lerp(walkAlbedo, float3(0.030, 0.030, 0.032), puddle * 0.55);
            float3 wetAlbedo = lerp(roadAlbedo, walkAlbedo, sidewalk);

            // ---- Pintura de calle GASTADA (solo calzada) ----
            // Queda solo la línea de eje amarilla a trazos, comida por el uso: el desgaste sale de
            // un ruido de dos escalas, así quedan parches enteros y bordes despintados. El paso
            // peatonal se sacó: la cuadra no tiene ninguna bocacalle y una zebra en mitad de la
            // cuadra no significaba nada (además una tapa de inspección caía sobre ella).
            float wearMacro = smoothstep(0.26, 0.72, Fbm2(p * 0.45 + float2(3.1, 7.7), 3));
            float wearFine = smoothstep(0.18, 0.58, ValueNoise2(p * 5.0));
            float paintWear = saturate(wearMacro * 0.78 + wearFine * 0.42 - 0.16);
            float lineMask = 1.0 - smoothstep(0.050, 0.075, abs(p.x));
            float dashMask = step(frac((p.y + 1.5) * (1.0 / 7.0)), 0.56);
            float centerLine = lineMask * dashMask * paintWear;
            float roadOnly = 1.0 - sidewalk;
            float3 lineColor = float3(0.46, 0.40, 0.22) * lerp(0.55, 0.90, puddle);
            wetAlbedo = lerp(wetAlbedo, lineColor, centerLine * 0.62 * roadOnly);

            // ---- Sombreado propio (y NO ShadePbr) ----
            float nDotV = saturate(dot(wetNormal, view)) + 1e-4;
            float ao = arm.r;
            float ambientAo = ao * AmbientOcclusion(world, wetNormal);
            float fresnelWater = 0.02 + 0.98 * pow(1.0 - nDotV, 5.0);
            float3 reflected = reflect(-view, wetNormal);

            // Ambiente difuso del cielo.
            float3 color = wetAlbedo * SkyIrradiance(wetNormal) * lerp(0.35, 1.0, ambientAo);

            // Luna / luz directa (muy débil; solo deja una silueta suave).
            float3 lightDir = normalize(light);
            float nDotL = saturate(dot(wetNormal, lightDir));
            float ndlSafe = max(nDotL, 1e-3);
            float3 halfway = normalize(lightDir + view);
            float nDotH = saturate(dot(wetNormal, halfway));
            float vDotH = saturate(dot(view, halfway));
            float3 fresnelSun = FresnelSchlick(vDotH, float3(0.02, 0.02, 0.02));
            float specShape = DistributionGgx(nDotH, specRough) * GeometrySmith(nDotV, ndlSafe, specRough);
            color += (wetAlbedo * (1.0 / 3.14159265)
                    + specShape * fresnelSun / max(1e-4, 4.0 * nDotV * ndlSafe) * 0.60)
                   * SunColor() * StyleSunLight.w * nDotL * ShadowFactor(world) * ao;

            // Faroles y carteles: reflejo directo y brillo sobre el agua.
            color += PointLightSum(wetAlbedo, 0.0, specRough, wetNormal, view, world) * ao;

            // Reflejo del entorno y del cielo. En el asfalto mojado pesa poco; en el charco de la
            // calzada casi entero. En la vereda se deja más apagado y más difuso: un espejo perfecto
            // sobre hormigón claro es justo lo que hacía ver el agua como una mancha pegada.
            float roadEnvWeight = lerp(0.22, 0.72, puddle);
            float walkEnvWeight = lerp(0.28, 0.50, puddle);
            float envWeight = lerp(roadEnvWeight, walkEnvWeight, sidewalk);
            float roadEnvRough = lerp(0.82, 0.07, puddle);
            float walkEnvRough = lerp(0.70, 0.20, puddle);
            float envRough = lerp(roadEnvRough, walkEnvRough, sidewalk);
            float3 envReflection = SkyReflection(reflected, envRough);
            color += envReflection * fresnelWater * envWeight * lerp(0.55, 1.0, ambientAo);

            return color;
        }

        float4 PSMain(VSOutput input) : SV_Target
        {
            float3 n = normalize(input.Normal);
            float3 view = normalize(CameraPositionWS.xyz - input.WorldPosition);
            float3 light = normalize(-LightDirectionWS.xyz);
            float distanceToCamera = length(CameraPositionWS.xyz - input.WorldPosition);

            float kind = input.Params.x;
            float3 color;
            // Alfa: 1 en todo lo opaco (la mezcla está apagada) y la máscara del cuadro en el polen.
            float alpha = 1.0;   // 1 = opaco (todo menos polen y burbujas, que lo bajan)
            if (kind < 0.5)
            {
                color = ShadeRock(input, n, view, light);
            }
            else if (kind > 17.5 && kind < 18.5)
            {
                // ---- LLUVIA (kind 18): estela fina y translúcida ----
                // La forma la pone la GEOMETRÍA (un quad alargado, ver el VS), así que acá no hace
                // falta un sprite: el alfa baja hacia las puntas y hacia los bordes, y el color es el
                // del agua que ILUMINAN las fuentes de la escena (los faroles y los carteles). Sin esa
                // luz la lluvia sería una rejilla gris: es la luz la que la hace visible de noche.
                float across = saturate(abs(input.Local.x));
                float along = saturate(input.Local.y);
                float edge = 1.0 - across;
                // Cabeza abajo (along = 0, nítida) y cola que se apaga hacia arriba: así la gota se
                // lee CAYENDO incluso en un cuadro quieto, no como una raya simétrica.
                float head = smoothstep(0.0, 0.10, along);
                float tail = 1.0 - smoothstep(0.30, 1.0, along);
                float heightFade = smoothstep(0.0, 0.55, input.WorldPosition.y);
                alpha = saturate(edge * edge * head * tail) * 0.42 * heightFade;

                float3 rainAlbedo = float3(0.62, 0.72, 0.86);
                float3 rainLight = SkyAmbient() * 0.65
                                 + PointLightSum(rainAlbedo, 0.0, 0.20, n, view, input.WorldPosition) * 2.2;
                color = rainLight * rainAlbedo;
            }
            else if (kind > 19.5 && kind < 20.5)
            {
                // ---- HALO (kind 20): resplandor blando de faroles y carteles ----
                // Un sprite sin bloom de post (no hay pase aparte): el núcleo y las dos caídas
                // dan el mismo efecto de luz que moja el aire, y el color sale de la instancia.
                float r = length(input.Local.xy);
                float glow = saturate(1.0 - r);
                float shape = pow(glow, 2.4) * 0.65 + pow(glow, 7.0) * 0.35;
                alpha = saturate(shape * input.MaterialTint.w);
                color = input.MaterialTint.rgb;
            }
            else if (kind > 20.5 && kind < 21.5)
            {
                // ---- VAPOR (kind 21): columna que sube desde una rejilla ----
                // El ruido se desplaza hacia arriba con el tiempo (función pura del reloj, como
                // la lluvia) y se ensancha al subir. La luz que lo ilumina es la de la calle:
                // ambiente más las puntuales del mismo bucle que usan la lluvia y el piso.
                float2 uv = float2(input.Local.x * 0.5 + 0.5, saturate(input.Local.y));
                float t = TimeAndParams.x;
                float seed = input.MaterialParams.x;
                float speed = 0.18 + input.MaterialParams.y * 0.22;
                float rise = uv.y;
                float2 flowLow = float2((uv.x - 0.5) * 2.6 + seed, rise * 3.0 - t * speed * 2.2 + seed * 5.1);
                float2 flowHigh = float2((uv.x - 0.5) * 4.4 - seed * 1.7, rise * 5.2 - t * speed * 3.1 + seed * 9.3);
                float plumeNoise = Fbm2(flowLow * float2(1.6, 1.0), 3) * 0.68 + ValueNoise2(flowHigh) * 0.32;
                float plumeWidth = lerp(0.30, 0.85, rise);
                float core = saturate(1.0 - abs(uv.x - 0.5) / max(0.06, plumeWidth));
                float wisp = smoothstep(0.38, 0.76, plumeNoise);
                float fade = smoothstep(0.0, 0.10, rise) * pow(saturate(1.0 - rise), 1.35);
                float density = wisp * core * core * fade;
                alpha = saturate(density * input.MaterialTint.w);
                float3 billboardNormal = normalize(input.Normal);
                float3 steamLight = SkyAmbient() * 0.7
                                  + PointLightSum(float3(0.80, 0.76, 0.72), 0.0, 0.55, billboardNormal, view, input.WorldPosition) * 0.9;
                color = steamLight * input.MaterialTint.rgb;
            }
            else if (kind > 18.5)
            {
                color = ShadeWetRoad(input, n, view, light);
            }
            else
            {
                color = ShadeTextured(input, n, view, light);
            }

            // Bruma aérea para lo OPACO (los modelos con material también: el asfalto lejano se
            // funde con el aire igual que el terreno). Las mallas con mezcla (burbujas y partículas)
            // se funden por ALFA: mezclarlas además contra el cielo duplicaría el desvanecido (la
            // partícula lejana quedaba doblemente transparente y desaparecía a mitad de cuadro).
            //
            // Las mallas con mezcla son las de kind 4 (burbuja), 14 (partículas) y 18 (lluvia): se dice
            // por KIND y no por rango porque el rango viejo (kind < 13.5 || kind > 16.5) metía a las
            // partículas en el camino opaco y dejaba a la ciudad sin bruma.
            bool blended = (kind > 17.5 && kind < 18.5) || (kind > 19.5 && kind < 21.5);
            if (!blended)
            {
                color = lerp(color, SkyColor(-view), AerialDensity(input.WorldPosition, distanceToCamera));
            }
            else
            {
                // El fundido a distancia de lo transparente se hace con el ALFA, no con la bruma:
                // es lo que permite que el pasto y las partículas lleguen vivas hasta la ciudad sin
                // que nada se borre antes de tiempo.
                alpha *= saturate(1.0 - (distanceToCamera - 260.0) / 240.0);
            }
            // El polen se entrega PREMULTIPLICADO y en espacio de PANTALLA: la mezcla ocurre DESPUÉS
            // del tonemap, así que el alfa tiene que multiplicar al color ya convertido. En lineal
            // el borde de la mota cambiaría de brillo al desvanecerse.
            float3 display = Vignette(Tonemap(color), input.Ndc);
            return float4(display * alpha, alpha);
        }
        """;

    /// <summary>
    /// Fondo y franja de métricas: los dos son triángulos generados por SV_VertexID (sin buffer de
    /// vértices), con UN entry point cada uno. El fondo es la pasada que se dibuja primero, sin
    /// profundidad; la franja va última, encima de la escena y con blend premultiplicado.
    /// </summary>
    /// <remarks>
    /// El fondo y la franja son DOS entry points y no dos ramas del mismo vertex shader a
    /// propósito. Distinguirlos por "desde qué vértice arranca el dibujo" se rompe en Direct3D:
    /// <c>SV_VertexID</c> NO incluye <c>StartVertexLocation</c> (lo dice el propio HLSL), mientras
    /// que <c>gl_VertexIndex</c> de Vulkan SÍ incluye <c>firstVertex</c> y <c>gl_VertexID</c> de
    /// OpenGL SÍ incluye <c>first</c>. Discriminar por instance id también queda afuera: dibujar
    /// como instancia 1 exige <c>baseInstance</c>, que en Vulkan solo existe en la 1.1 y en
    /// OpenGL 3.3 core no existe (llegó con ARB_base_instance, de 4.2). Dos entry points no
    /// dependen de nada de eso: los cuatro backends dibujan SIEMPRE desde el vértice 0.
    ///
    /// Los dos comparten el MISMO pixel shader (<see cref="SkyPixelShader"/>), que elige la rama
    /// por la Uv del caso: un cambio de formato del panel no se escribe dos veces.
    /// </remarks>
    internal const string SkyVertexShader =
        """
        struct SkyOutput
        {
            float4 Position : SV_POSITION;
            float2 Uv       : TEXCOORD0;
            float  IsOverlay : TEXCOORD1;   // 1 = franja de métricas, 0 = fondo
        };

        SkyOutput VSSky(uint vertexId : SV_VertexID)
        {
            float2 uv = float2((vertexId << 1) & 2, vertexId & 2);

            SkyOutput output;
            output.Position = float4(uv * 2.0 - 1.0, 1.0, 1.0);
            output.Uv = uv;
            output.IsOverlay = 0.0;
            return output;
        }
        """;

    /// <summary>
    /// Vertex shader de la franja (ver <see cref="SkyVertexShader"/> y el comentario de la clase):
    /// 6 vértices que cubren <c>OverlayRect</c>, con la Uv invertida en Y porque la fila 0 de los
    /// píxeles es la de ARRIBA. Las esquinas van en el orden (abajo-izq, abajo-der, arriba-izq /
    /// arriba-izq, abajo-der, arriba-der), que es el de los dos triángulos.
    /// </summary>
    internal const string SkyOverlayVertexShader =
        """
        struct SkyOutput
        {
            float4 Position : SV_POSITION;
            float2 Uv       : TEXCOORD0;
            float  IsOverlay : TEXCOORD1;   // 1 = franja de métricas, 0 = fondo
        };

        SkyOutput VSSkyOverlay(uint vertexId : SV_VertexID)
        {
            float2 corner = float2(
                (vertexId == 1 || vertexId == 4 || vertexId == 5) ? 1.0 : 0.0,
                (vertexId == 2 || vertexId == 3 || vertexId == 5) ? 1.0 : 0.0);

            SkyOutput output;
            output.Position = float4(lerp(OverlayRect.xy, OverlayRect.zw, corner), 0.0, 1.0);
            output.Uv = float2(corner.x, 1.0 - corner.y);
            output.IsOverlay = 1.0;
            return output;
        }
        """;

    /// <summary>
    /// Blit de escalado (escala de renderizado): triángulo de pantalla completa que muestrea la
    /// escena ya resuelta con el sampler de detalle (t0/s0) y la estira al tamaño de la ventana.
    /// </summary>
    internal const string BlitVertexShader =
        """
        struct BlitOutput
        {
            float4 Position : SV_POSITION;
            float2 Uv       : TEXCOORD0;
        };

        BlitOutput VSBlit(uint vertexId : SV_VertexID)
        {
            float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
            BlitOutput output;
            output.Position = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
            output.Uv = uv;
            return output;
        }
        """;

    internal const string BlitPixelShader =
        """
        float4 PSBlit(BlitOutput input) : SV_Target
        {
            return float4(DetailTexture.Sample(DetailSampler, input.Uv).rgb, 1.0);
        }
        """;

    internal const string SkyPixelShader =
        """
        float4 PSSky(SkyOutput input) : SV_Target
        {
            // ---- Franja de métricas ----
            // Se indexa el píxel exacto (el panel se dibuja 1:1): sin interpolación, el texto
            // sale nítido. El color ya viene premultiplicado, que es lo que espera el blend, y NO
            // pasa por el tonemapping: es UI terminada, no mundo.
            if (input.IsOverlay > 0.5)
            {
                float2 size = float2(OverlaySize.x, OverlaySize.y);
                int2 pixel = int2(floor(input.Uv * size));
                int index = pixel.y * (int)size.x + pixel.x;
                uint packed = OverlayPixels[index];
                return float4(
                    ((packed >> 0) & 0xFF) / 255.0,
                    ((packed >> 8) & 0xFF) / 255.0,
                    ((packed >> 16) & 0xFF) / 255.0,
                    ((packed >> 24) & 0xFF) / 255.0);
            }

            // ---- Fondo ----
            // Rayo por píxel: se des-proyecta la punta del far clip y se le resta el ojo. Es lo que
            // permite que el cielo sea DIRECCIONAL (sol, halo y nubes siguen a la cámara cuando
            // vira), cosa que un degradado vertical no puede.
            //
            // La Uv del triángulo de pantalla completa vale 0 en el borde de ABAJO y 1 en el de
            // ARRIBA EN LAS CUATRO APIs (los backends de Vulkan y OpenGL ya están "dados vuelta"
            // para que el NDC caiga igual que en Direct3D), así que la Y del NDC sale directa: si
            // se la invierte, el cielo se des-proyecta espejado y se ve el degradado del cenit
            // abajo —y las nubes, que solo existen con el rayo hacia arriba, desaparecen.
            float2 ndc = float2(input.Uv.x * 2.0 - 1.0, input.Uv.y * 2.0 - 1.0);
            float4 farPoint = mul(float4(ndc, 1.0, 1.0), InverseViewProjection);
            float3 direction = normalize(farPoint.xyz / farPoint.w - CameraPositionWS.xyz);

            float3 sky = SkyColor(direction);

            float4 clouds = CloudLayer(CameraPositionWS.xyz, direction);
            sky = CompositeClouds(sky, clouds);

            return float4(Vignette(Tonemap(sky), ndc), 1.0);
        }
        """;
}
