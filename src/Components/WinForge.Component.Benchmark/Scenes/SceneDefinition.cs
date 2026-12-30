using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace WinForge.Component.Benchmark.Scenes;

/// <summary>Vértice de la malla: posición y normal (normales por cara, look facetado).</summary>
/// <summary>
/// Vértice del motor: posición, normal y UV. La UV la usan los materiales con texturas (las mallas
/// de los modelos glTF, el piso y las paredes de los dioramas); las mallas procedurales viejas la
/// dejan en cero y se texturan con el atlas de detalle por posición local (ver
/// <c>SceneDetailTexture</c>), así que no dependen de esta coordenada.
/// </summary>
public readonly record struct SceneVertex(Vector3 Position, Vector3 Normal, Vector2 Uv = default);

/// <summary>
/// Instancia. <see cref="PositionScale"/> lleva posición (xyz) y escala (w). En el corredor
/// infinito x e y son FIJOS (x = banda del corredor, y = altura sobre el terreno) y z es la
/// posición a lo largo del recorrido, que el vertex shader ENVUELVE alrededor de la cámara: por
/// eso el mundo no se termina nunca. En el cañón la posición es un DESPLAZAMIENTO respecto del
/// recorrido (el shader la vuelve mundo con la función del camino, que depende del tiempo).
///
/// <see cref="Orientation"/> lleva el giro inicial (x) y la velocidad de giro (y). Sus dos
/// componentes libres se usan como CONTRATO con los shaders:
/// <list type="bullet">
/// <item><c>z</c> = TIPO de malla (ver <see cref="SceneDefinition.KindCorridorRock"/> y
/// compañía). Los shaders son un solo programa con una rama por tipo: así una escena nueva no
/// obliga a pipeline nuevo en ninguna API (que es la parte que se paga cuatro veces).</item>
/// <item><c>w</c> = parámetro libre del tipo (en los cazas, la variante de pintura).</item>
/// </list>
/// Los dos vectores de 16 bytes alinean con el input layout.
/// </summary>
public readonly record struct SceneInstance(
    Vector4 PositionScale,
    Vector4 Orientation,
    Vector4 MaterialTint = default,
    Vector4 MaterialParams = default)
{
    /// <summary>
    /// Los parámetros del MATERIAL viajan por instancia (y no por malla) a propósito: el motor tiene
    /// un solo pipeline por rol en las cuatro APIs, así que una malla puede compartirse entre objetos
    /// con distinto tinte, escala de UV o fuerza de emisión sin tocar un constante por draw. Los dos
    /// vectores son <c>tint.rgb + uvScale</c> y <c>normalStrength, roughnessScale, metallicScale,
    /// emissiveStrength</c>: exactamente lo que necesita el camino texturado (ver el HLSL).
    /// </summary>
    public static SceneInstance WithMaterial(SceneInstance instance, in SceneMaterial material, float emissiveScale = 1f) =>
        instance with
        {
            MaterialTint = new Vector4(material.Tint, material.UvScale),
            MaterialParams = new Vector4(
                material.NormalStrength,
                material.RoughnessScale,
                material.MetallicScale,
                material.EmissiveStrength * emissiveScale)
        };
}

/// <summary>
/// Una luz puntual de la escena: posición, color, intensidad y radio de alcance. Es lo que hace que
/// una calle nocturna se lea iluminada por SUS fuentes (los faroles y los carteles) y no por un sol
/// compartido con las otras escenas.
///
/// <see cref="Radius"/> no es un corte duro: el shader atenúa con una caída suave hasta el radio,
/// así una luz no deja un borde visible donde se apaga.
/// </summary>
public readonly record struct ScenePointLight(Vector3 Position, Vector3 Color, float Intensity, float Radius);

/// <summary>
/// El volumen de una escena que PROYECTA sombra sobre sí misma (ver <c>README-SOMBRAS.md</c>): el
/// AABB del diorama, en metros, y las perillas de la pasada.
///
/// Por qué un volumen y no "toda la escena": el shadow map es de UNA cascada y con resolución FIJA
/// (2048²), así que la resolución por metro la fija el tamaño del volumen. Un diorama de 60 m sale con
/// 34 téxeles por metro y se ve nítido; el corredor de 420 m tendría 5 y se vería como una mancha. Ese
/// es exactamente el motivo por el que el cañón y el industrial (dioramas) lo van a poder usar y el
/// corredor viejo no.
/// </summary>
/// <param name="Center">Centro del volumen en el mundo.</param>
/// <param name="Extent">Semiextensión (la mitad del tamaño) por eje.</param>
/// <param name="DepthBias">Sesgo en espacio de luz: es lo que evita el "acné" de sombra (una
/// superficie sombreándose a sí misma por el error de cuantización de la profundidad).</param>
/// <param name="Penumbra">Ancho del PCF en téxeles: 1 = sombra dura, más = borde más suave.</param>
public readonly record struct SceneShadowVolume(
    Vector3 Center,
    Vector3 Extent,
    float DepthBias = 0.0016f,
    float Penumbra = 1.6f)
{
    // El tamaño de un téxel del mapa NO vive acá: la resolución del mapa es una perilla por corrida
    // (ver SceneGraphicsOptions.ShadowMapSize) y el PCF tiene que usar el tamaño EFECTIVO, o el borde
    // de la sombra sale con el paso de otra resolución. Lo calcula SceneGraphicsOptions.TexelSize.
}

/// <summary>
/// Una malla de la escena con sus instancias. Una escena tiene VARIAS (terreno, cazas): cada una
/// se sube a su propio vertex buffer y se dibuja con su propio <c>DrawInstanced</c>.
/// </summary>
public sealed class SceneMesh
{
    /// <summary>Nombre para diagnósticos (no se muestra en la UI).</summary>
    public required string Name { get; init; }

    public required SceneVertex[] Vertices { get; init; }

    public required SceneInstance[] Instances { get; init; }

    /// <summary>
    /// Malla de PARTÍCULAS: se dibuja al final, con mezcla y sin escribir profundidad. Es una
    /// propiedad de la malla y no del shader porque el estado lo fija cada API antes de dibujarla
    /// (y el orden importa: lo transparente va después de todo lo opaco).
    /// </summary>
    public bool Blend { get; init; }

    /// <summary>
    /// Material PBR con texturas reales (ver <see cref="SceneMaterial"/>). Cuando está, la malla se
    /// dibuja por el camino de MATERIAL y el shader usa su albedo, su mapa de normales y su ARM: es
    /// lo que hace que un modelo traído de afuera se vea como el objeto real y no como una silueta
    /// de color. Cuando es <c>null</c> la malla usa el camino procedural de siempre (una rama por
    /// tipo de malla, con el atlas de detalle y los colores del shader).
    /// </summary>
    public SceneMaterial? Material { get; init; }

    /// <summary>
    /// Ranura del material en el <see cref="MaterialAtlas"/> de la escena (-1 = sin material). La
    /// asigna <see cref="MaterialAtlas.Build"/> la primera vez que alguien pide el atlas: es el índice
    /// que viaja por instancia para que el shader sepa qué rebanadas muestrear.
    /// </summary>
    public int MaterialSlot { get; internal set; } = -1;

    private SceneInstance[]? _renderInstances;

    /// <summary>
    /// Las instancias tal como se suben a la GPU: a cada una se le dejan puestos los parámetros del
    /// material de la malla (tinta, escala de UV, fuerzas y la RANURA del atlas) en los dos vectores
    /// de material, salvo que la instancia ya traiga los suyos (un cartel de neón con su color).
    ///
    /// Se hace acá y no en cada backend para que los cuatro suban exactamente lo mismo: el formato de
    /// instancia (4 × <c>float4</c>) no cambia, así que el camino de subida tampoco.
    /// </summary>
    public SceneInstance[] RenderInstances
    {
        get
        {
            if (_renderInstances != null) return _renderInstances;
            _renderInstances = Bake(Instances, Material, MaterialSlot);
            return _renderInstances;
        }
    }

    private static SceneInstance[] Bake(SceneInstance[] instances, SceneMaterial? material, int slot)
    {
        if (material == null) return instances;

        // La ranura del material viaja tal cual (0, 1, 2…): el shader arma con ella la rebanada
        // RGBA (ranura × 2: albedo y ARM) y la del arreglo BC5 de normales (ranura), ver MaterialAtlas.
        float slice = slot >= 0 ? slot : MaterialAtlas.NeutralSlot;
        var tint = new Vector4(material.Tint, material.UvScale);
        var parameters = new Vector4(
            material.NormalStrength, material.RoughnessScale, material.MetallicScale, material.EmissiveStrength);

        var baked = new SceneInstance[instances.Length];
        for (int i = 0; i < baked.Length; i++)
        {
            var instance = instances[i];
            // Los dos vectores de material son OPCIONALES por instancia: el que los deja en cero usa
            // los del material de la malla (ver SceneInstance.WithMaterial). El índice del tipo se
            // reescribe con la ranura del atlas porque es lo que el camino texturado espera en w.
            var orientation = instance.Orientation;
            // La calzada mojada conserva su tipo (el shader le agrega charcos y reflejos); todo lo
            // demás con material entra por el camino texturado común.
            float kind = orientation.Z == SceneDefinition.KindWetRoad
                ? SceneDefinition.KindWetRoad
                : SceneDefinition.KindTextured;
            baked[i] = instance with
            {
                Orientation = new Vector4(orientation.X, orientation.Y, kind, slice),
                MaterialTint = instance.MaterialTint == default ? tint : instance.MaterialTint,
                MaterialParams = instance.MaterialParams == default ? parameters : instance.MaterialParams
            };
        }
        return baked;
    }
}

/// <summary>
/// Una escena descrita como DATOS: mallas, instancias, luz y recorrido de cámara. Deliberadamente
/// no sabe nada de Direct3D ni de Vulkan — así una API nueva no obliga a redefinir la escena,
/// y el mismo mundo se puede renderizar con cualquier backend y comparar de igual a igual.
///
/// Todo lo que cambia con el tiempo es función del TIEMPO (no del frame): dos corridas con la
/// misma duración recorren exactamente el mismo mundo. La cámara AVANZA (como en 3DMark): no es
/// una órbita sobre un campo estático.
/// </summary>
public sealed class SceneDefinition
{
    public required string Id { get; init; }

    /// <summary>Nombre visible, texto fuente en español (se traduce con el motor de la app).</summary>
    public required string Name { get; init; }

    /// <summary>Qué mide la escena, texto fuente en español.</summary>
    public required string Description { get; init; }

    /// <summary>
    /// Las escenas en desarrollo aparecen marcadas y solo se pueden correr desde una build de
    /// desarrollo de la app. Hoy ninguna escena lleva la marca (el corredor salió de desarrollo).
    /// </summary>
    public bool InDevelopment { get; init; }

    /// <summary>Mallas de la escena. La primera es la principal (la que reportan los informes).</summary>
    public required IReadOnlyList<SceneMesh> Meshes { get; init; }

    /// <summary>
    /// Dirección de la luz (hacia dónde VIAJA la luz, normalizada). Cada escena elige su sol: el
    /// corredor lo tiene alto (luz de día, sin sombras dramáticas) y el cañón lo tiene naciente y
    /// de frente sobre el recorrido, que es lo que hace que la escena se vuele hacia el sol.
    /// </summary>
    public Vector3 LightDirection { get; init; } = Vector3.Normalize(new Vector3(-0.45f, -0.8f, 0.4f));

    /// <summary>
    /// Luces puntuales de la escena (faroles, carteles de neón, lámparas del interior industrial).
    /// Son DATO y no una pasada aparte: viajan en el bloque por frame, así que las cuatro APIs
    /// iluminan igual y una escena de interiores no necesita un pipeline nuevo. Hasta
    /// <see cref="MaxPointLights"/>.
    /// </summary>
    public IReadOnlyList<ScenePointLight> PointLights { get; init; } = Array.Empty<ScenePointLight>();

    /// <summary>
    /// Set de assets que necesita la escena, o vacío si se arma sin modelos ni texturas (ver README
    /// cinematográfico §7: la DLL NO lleva assets, cada escena declara su set).
    ///
    /// Lo usa el arranque de la corrida: si la carpeta del set no está en disco, la baja ANTES de
    /// preparar la escena (ver <c>BenchmarkAssetPacks</c>) en vez de tumbar la corrida con "no
    /// encontré el modelo" cuando el usuario recién instaló el componente.
    /// </summary>
    public string AssetSet { get; init; } = "";

    /// <summary>
    /// Recorrido de la cámara: devuelve (ojo, objetivo) para un instante. Función pura del tiempo,
    /// así la corrida es repetible.
    /// </summary>
    public required Func<double, (Vector3 Eye, Vector3 Target)> CameraPath { get; init; }

    /// <summary>
    /// Cámara LIBRE (modo foto / inspección): cuando está puesta, reemplaza el recorrido del
    /// benchmark y la escena se mira desde ese punto fijo. La usa el probador con <c>--cam</c>
    /// para sacar capturas desde ángulos que el travelling no muestra. En una corrida normal
    /// queda en null y el recorrido determinista no cambia.
    /// </summary>
    public Func<double, (Vector3 Eye, Vector3 Target)>? CameraOverride { get; set; }

    /// <summary>
    /// Plano lejano de la cámara, en unidades de mundo. Es de la ESCENA y no una constante del
    /// backend a propósito: el corredor mide 420 unidades de largo y con 400 de plano lejano el
    /// rango de profundidad queda apretado (más precisión), mientras que el cañón necesita ver
    /// kilómetros de terreno y de nubes. Un plano lejano corto no "recorta mal": borra el mundo
    /// lejano entero, y con él las paredes del valle y el horizonte.
    /// </summary>
    public float FarPlane { get; init; } = 400f;

    /// <summary>Presupuesto de frame con el que se cuenta "frames fuera de presupuesto".</summary>
    public double FrameBudgetMs { get; init; } = 1000.0 / 60.0;

    /// <summary>Segundos que se corren antes de empezar a medir (compilado de shaders, caches de driver).</summary>
    public double WarmupSeconds { get; init; } = 2.0;

    /// <summary>Duración medida por defecto de la corrida, en segundos.</summary>
    public int DefaultDurationSeconds { get; init; } = 15;

    /// <summary>Malla principal (compatibilidad: los informes y el probador hablan de "la" malla).</summary>
    public SceneVertex[] Vertices => Meshes[0].Vertices;

    /// <summary>Instancias de la malla principal.</summary>
    public SceneInstance[] Instances => Meshes[0].Instances;

    private MaterialAtlas? _materials;

    /// <summary>
    /// Texturas de material de la escena empaquetadas en un solo arreglo (ver <see cref="MaterialAtlas"/>).
    /// Se arma la primera vez que un backend PREPARA la escena: decodifica las imágenes, las
    /// redimensiona y genera los mips, así que el selector de escenas no lo paga. Las mallas quedan
    /// con su ranura asignada (<see cref="SceneMesh.MaterialSlot"/>).
    /// </summary>
    public MaterialAtlas Materials => _materials ??= MaterialAtlas.Build(this);

    /// <summary>Vértices totales de la escena (suma de sus mallas).</summary>
    public long VertexCount => Meshes.Sum(m => (long)m.Vertices.Length);

    /// <summary>Instancias totales de la escena (suma de sus mallas).</summary>
    public long InstanceCount => Meshes.Sum(m => (long)m.Instances.Length);

    /// <summary>Cámara en el instante indicado (ver <see cref="CameraPath"/>).</summary>
    public (Vector3 Eye, Vector3 Target) CameraAt(double seconds) =>
        CameraOverride != null ? CameraOverride(seconds) : CameraPath(seconds);

    // =====================================================================
    // Tipos de malla (el contrato con los shaders)
    // =====================================================================

    /// <summary>Rocas facetadas del corredor: se envuelven alrededor de la cámara.</summary>
    public const float KindCorridorRock = 0f;

    /// <summary>
    /// Malla con MATERIAL de verdad: se dibuja por el camino texturado (albedo, normales, ARM y
    /// luces puntuales) y su colocación es posición + giro en Y + escala. Es el tipo que usan los
    /// modelos glTF y la geometría propia de los dioramas (piso, paredes, carteles): a diferencia de
    /// los tipos procedurales, estos no llevan una rama de código por forma — el shader es el mismo
    /// y lo que cambia es el dato del material.
    /// </summary>
    public const float KindTextured = 17f;

    /// <summary>
    /// Estela de lluvia: un quad ALARGADO que el vertex shader orienta hacia la cámara y hace caer
    /// dentro de una caja que ACOMPAÑA al ojo (si la caja quedara fija en el mundo, el travelling la
    /// dejaría atrás y el cuadro se secaría a los pocos segundos). Se dibuja con MEZCLA y después de
    /// todo lo opaco, y no proyecta sombra.
    /// </summary>
    public const float KindRain = 18f;

    /// <summary>
    /// Calzada MOJADA (la calle nocturna): misma colocación que el camino texturado, pero el pixel
    /// shader le agrega charcos con reflejos, riego y rugosidad de agua (ver <c>ShadeWetRoad</c>).
    /// Es un tipo propio y no un parámetro del asfalto para que el efecto quede aislado de las demás
    /// escenas: una escena nueva sin lluvia no paga nada y no puede cambiar de aspecto.
    /// </summary>
    public const float KindWetRoad = 19f;

    /// <summary>Halo blando alrededor de faroles y carteles (sprite que mira a la cámara, con mezcla).</summary>
    public const float KindHalo = 20f;

    /// <summary>Vapor que sube desde una rejilla o tapa: sprite alargado con mezcla y ruido animado.</summary>
    public const float KindSteam = 21f;

    /// <summary>
    /// ESTILO de la escena (cielo, sol, atmósfera, nubes, exposición, tinte del suelo). Es el único
    /// lugar del motor donde vive el look de cada escena: los shaders son uno solo y se configuran
    /// con esto, así que dos escenas no comparten ni un número de estilo y tocar una no puede
    /// cambiar la otra. Cada escena arma el suyo en su archivo (ver <c>Scenes/Styles</c>).
    /// </summary>
    public required SceneStyle Style { get; init; }

    /// <summary>
    /// ENTORNO IBL de la escena (ver <see cref="SceneEnvironment"/>): la luz que llega de todo
    /// alrededor, medida con un HDRI del lugar y proyectada a 9 armónicos esféricos, y no el ambiente
    /// que el estilo tenga que inventar.
    ///
    /// Null (lo normal en una escena que todavía no declara su HDRI) deja el ambiente EXACTAMENTE
    /// como estaba: el cielo procedural del estilo. Es decir que declarar el entorno es lo único que
    /// hace falta para que una escena tenga IBL, y ninguna escena cambia por el hecho de que otra lo
    /// declare.
    /// </summary>
    public SceneEnvironment? Environment { get; init; }

    /// <summary>
    /// Volumen que proyecta sombra (ver <see cref="SceneShadowVolume"/>), <b>solo si hace falta
    /// ajustarlo a mano</b>. Es una perilla de dirección de arte: achicarlo da sombras más nítidas a
    /// costa de recortar lo que queda afuera.
    ///
    /// Dejarlo en <c>null</c> (lo normal) es lo que hace que esto sea SOMBRAS DINÁMICAS y sin
    /// configurar nada por objeto ni por escena: el volumen se deduce de la geometría de la propia
    /// escena (ver <see cref="ResolveShadowVolume"/>).
    /// </summary>
    public SceneShadowVolume? ShadowVolume { get; init; }

    /// <summary>
    /// Cuánto pesa la sombra proyectada (1 = negra del todo, 0 = sin sombra). Es la perilla que
    /// enciende la función en las cuatro APIs a la vez: por eso vive en la ESCENA y no en un backend
    /// (una API con sombras y otra sin ellas daría dos imágenes distintas del mismo mundo).
    /// </summary>
    public float ShadowStrength { get; init; }

    /// <summary>
    /// Sesgo de profundidad del shadow map cuando el volumen se DEDUCE de la geometría (ver
    /// <see cref="ResolveShadowVolume"/>). El valor por defecto (0,0016) está pensado para un sol
    /// alto; con una luz rasante el desplazamiento en profundidad de un objeto bajo (un auto) es
    /// menor que ese sesgo y su sombra desaparece. La escena lo baja cuando su luz es baja.
    /// </summary>
    public float? ShadowDepthBias { get; init; }

    private SceneShadowVolume? _resolvedVolume;
    private bool _volumeResolved;

    /// <summary>
    /// El volumen de sombra REAL de la escena: el declarado a mano si lo hay, y si no el que se
    /// DEDUCE de la geometría (el AABB de todas las mallas colocadas), así que no hay que configurar
    /// nada por objeto ni por escena.
    ///
    /// Cómo se deduce, y por qué así:
    /// <list type="number">
    /// <item>Se calcula la caja LOCAL de cada malla UNA vez (una pasada sobre sus vértices) y después
    /// se transforman solo sus 8 esquinas por instancia. Recorrer todos los vértices de todas las
    /// instancias costaría miles de millones de operaciones en una escena con vegetación instanciada;
    /// con la caja local son 8 por instancia, o sea nada.</item>
    /// <item>Se saltean las mallas que DEFORMA el vertex shader (los tipos del corredor y de la grilla
    /// del terreno, ver los <c>Kind*</c>): su posición en el CPU no es la del mundo —el shader las
    /// envuelve alrededor de la cámara o las levanta con el campo de altura—, así que meterlas en la
    /// caja daría un volumen que no tiene nada que ver con lo que se ve. El corredor
    /// se queda con las sombras analíticas de siempre, que es lo que su perfil necesita.</item>
    /// <item>El resultado se centra y se le suma la extensión mínima para que el volumen nunca sea
    /// plano, y si no quedó ninguna malla útil se devuelve <c>null</c> (sin pasada de sombras).</item>
    /// </list>
    /// </summary>
    public SceneShadowVolume? ResolveShadowVolume()
    {
        if (_volumeResolved) return _resolvedVolume;
        _volumeResolved = true;

        if (ShadowVolume is { } declared)
        {
            _resolvedVolume = declared;
            return _resolvedVolume;
        }
        if (ShadowStrength <= 0f) return null;   // apagada: no hay nada que calcular

        var minimum = new Vector3(float.MaxValue);
        var maximum = new Vector3(float.MinValue);
        bool any = false;

        // Fuera del bucle: un stackalloc adentro se acumularía en cada vuelta (CA2014).
        Span<Vector3> corners = stackalloc Vector3[8];

        foreach (var mesh in Meshes)
        {
            // Las mallas con MEZCLA no definen el volumen: una partícula o una gota de lluvia no
            // proyecta sombra (tampoco lo hace en la vida real) y su colocación en el CPU —la caja que
            // ACOMPAÑA a la cámara, en el caso de la lluvia— no describe nada del mundo.
            if (mesh.Blend) continue;
            if (!TryLocalBounds(mesh, out var localMin, out var localMax)) continue;

            for (int i = 0; i < 8; i++)
            {
                corners[i] = new Vector3(
                    (i & 1) == 0 ? localMin.X : localMax.X,
                    (i & 2) == 0 ? localMin.Y : localMax.Y,
                    (i & 4) == 0 ? localMin.Z : localMax.Z);
            }

            foreach (var instance in mesh.Instances)
            {
                if (IsShaderDisplaced(instance.Orientation.Z)) continue;

                var origin = new Vector3(
                    instance.PositionScale.X,
                    instance.PositionScale.Y,
                    instance.PositionScale.Z);
                float scale = instance.PositionScale.W;
                float yaw = instance.Orientation.X;

                foreach (var corner in corners)
                {
                    var world = origin + RotateY(corner * scale, yaw);
                    minimum = Vector3.Min(minimum, world);
                    maximum = Vector3.Max(maximum, world);
                }
                any = true;
            }
        }

        // Sin geometría colocada no hay pasada de sombras: mejor las analíticas de siempre que una
        // matriz inventada.
        if (!any) return null;

        var center = (minimum + maximum) * 0.5f;
        var extent = Vector3.Max((maximum - minimum) * 0.5f, new Vector3(1f));
        _resolvedVolume = ShadowDepthBias is { } bias
            ? new SceneShadowVolume(center, extent, bias)
            : new SceneShadowVolume(center, extent);
        return _resolvedVolume;
    }

    /// <summary>
    /// ¿Esta malla entra en la pasada de profundidad del shadow map? (ver <c>README-SOMBRAS.md</c>)
    ///
    /// Sí para toda la geometría que el vertex shader coloca con una transformación PURA (la de los
    /// dioramas y los modelos glTF): esa misma transformación, con la matriz de luz en lugar de la de
    /// la cámara, da la profundidad vista desde el sol. Las DOS excepciones son las mismas que saltea
    /// <see cref="ResolveShadowVolume"/> y por la misma razón:
    /// <list type="bullet">
    /// <item>Las mallas de PARTÍCULAS (<see cref="SceneMesh.Blend">): son transparentes y el shader
    /// las orienta hacia la CÁMARA, así que en espacio de luz quedarían de canto proyectando manchas
    /// que no corresponden a nada. El polen y las hojas no proyectan sombra (tampoco lo hace una mota
    /// de polvo en la vida real).</item>
    /// <item>Los tipos que el shader DESPLAZA (la grilla del terreno y las rocas del corredor): su
    /// posición en el CPU no es la del mundo, así que entrarían al mapa en un lugar equivocado. Esas
    /// escenas se quedan con las sombras analíticas de <c>ShadowCasters</c>, que es lo que su perfil
    /// necesita.</item>
    /// </list>
    /// Se mira la instancia 0 y no todas: el tipo es del TIPO de malla (todas las instancias de una
    /// malla son de la misma clase; lo que cambia entre ellas es la colocación, no la rama del shader).
    /// </summary>
    public bool MeshCastsShadow(SceneMesh mesh)
    {
        if (mesh.Blend) return false;
        var instances = mesh.RenderInstances;
        if (instances.Length == 0) return false;
        return !IsShaderDisplaced(instances[0].Orientation.Z);
    }

    /// <summary>Caja LOCAL de una malla (una pasada sobre sus vértices), o <c>false</c> si no tiene.</summary>
    private static bool TryLocalBounds(SceneMesh mesh, out Vector3 minimum, out Vector3 maximum)
    {
        minimum = new Vector3(float.MaxValue);
        maximum = new Vector3(float.MinValue);
        if (mesh.Vertices.Length == 0) return false;

        foreach (var vertex in mesh.Vertices)
        {
            minimum = Vector3.Min(minimum, vertex.Position);
            maximum = Vector3.Max(maximum, vertex.Position);
        }
        return true;
    }

    /// <summary>Giro en Y alrededor del origen, el MISMO que aplica el vertex shader al colocar.
    /// Para una caja envolvente el signo del giro no cambia el resultado útil (la caja ya se toma
    /// como esfera envolvente al armar la matriz de luz), así que no hace falta más precisión.</summary>
    private static Vector3 RotateY(Vector3 value, float angle)
    {
        float cos = MathF.Cos(angle);
        float sin = MathF.Sin(angle);
        return new Vector3(value.X * cos + value.Z * sin, value.Y, -value.X * sin + value.Z * cos);
    }

    /// <summary>True para los tipos de malla cuya posición de mundo la decide el vertex shader
    /// (el corredor que envuelve alrededor de la cámara y la grilla del terreno): su caja en el CPU
    /// no describe nada de lo que se ve.</summary>
    private static bool IsShaderDisplaced(float kind) => kind < 3.5f;

    /// <summary>
    /// Cuántas esferas de sombra entran en el bloque por frame. Es un límite DURO del layout (tiene
    /// que dar lo mismo en C#, HLSL y GLSL): con una pasada de sombras de verdad cada objeto
    /// cercano proyecta la suya, así que además de los árboles y las flores del primer plano entran
    /// las rosas del prado y las copas de la línea de árboles.
    /// </summary>
    public const int MaxShadowCasters = 64;

    /// <summary>
    /// Resolución POR DEFECTO del shadow map, en téxeles por lado. Es fija en el sentido de que no se
    /// adapta sola a la escena ni al hardware —el benchmark mide trabajo por frame, y una resolución
    /// que cambiara sin que nadie la pida haría que dos corridas del mismo equipo no midieran lo
    /// mismo—, pero la configuración de la corrida la puede cambiar a propósito y a la vista
    /// (ver <see cref="Graphics.SceneGraphicsOptions.ShadowMapSize"/>): este número es el valor con el
    /// que corren las escenas cuando nadie toca nada.
    /// </summary>
    public const int ShadowMapSize = 2048;

    /// <summary>
    /// Cuántas luces puntuales entran en el bloque por frame. Es un límite DURO del layout (tiene
    /// que dar lo mismo en C#, HLSL y GLSL) y también el presupuesto de la escena: cada luz se evalúa
    /// por píxel, así que subirlo mucho convierte el benchmark en una prueba de luces y no de escena.
    /// </summary>
    public const int MaxPointLights = 16;

    /// <summary>
    /// Cuántos mapas tiene cada material en el atlas de texturas de la escena (ver
    /// <see cref="MaterialAtlas"/>): albedo, normales y ARM, en ese orden. Es un contrato con el
    /// SHADER (<c>rebanada = ranura * mapas + mapa</c>), así que vive acá y no en el atlas: las
    /// constantes que el HLSL interpola salen de este archivo (ver <c>SceneShaders.SceneConstants</c>).
    /// </summary>
    public const int MaterialMapsPerSlot = MaterialAtlas.MapsPerSlot;

    /// <summary>
    /// Casters de sombra de la escena (xyz = centro, w = radio, en unidades de mundo). Vacío = la
    /// escena no proyecta sombras de objeto (el corredor y el cañón se apoyan solo en la niebla).
    /// </summary>
    public IReadOnlyList<Vector4> ShadowCasters { get; init; } = Array.Empty<Vector4>();

    // =====================================================================
    // Corredor infinito
    // =====================================================================

    /// <summary>
    /// Largo del corredor (unidades de mundo). El vertex shader envuelve las instancias en una
    /// ventana de este largo alrededor de la cámara: el terreno se repite pero el CONTENIDO que
    /// se ve siempre es nuevo. Debe coincidir con <c>CorridorLength</c> en <c>SceneShaders</c>.
    /// </summary>
    public const float CorridorLength = 420f;

    /// <summary>Velocidad de avance de la cámara del corredor, en unidades por segundo.</summary>
    public const float FlightSpeed = 22f;

    /// <summary>
    /// Terreno del corredor. VIVE DUPLICADO a propósito: acá para la cámara y en
    /// <c>SceneShaders.Common</c> para envolver las instancias. Si se cambia uno, cambiar el otro —
    /// si no, las rocas quedan flotando o enterradas.
    /// </summary>
    public static float TerrainHeight(float x, float z) =>
        5.5f * MathF.Sin(x * 0.06f) + 4.0f * MathF.Cos(z * 0.05f) + 2.0f * MathF.Sin((x + z) * 0.021f);

    // =====================================================================
    // Terreno del valle
    // =====================================================================

    /// <summary>Nivel del agua de la vega (unidades de mundo). Debajo de acá el terreno es agua.</summary>
    public const float WaterLevel = 0f;

    /// <summary>
    /// Centro del valle en la coordenada z: el río serpentea. Debe coincidir EXACTAMENTE con
    /// <c>ValleyCenterX</c> de <c>SceneShaders</c> y <c>GlShaders</c>: de allá sale el terreno que
    /// se dibuja (el corredor vuela por este valle).
    /// </summary>
    public static float ValleyCenterX(float z) =>
        260f * MathF.Sin(z * 0.00060f) + 120f * MathF.Sin(z * 0.00170f + 1.7f);

    // La FORMA del terreno (semiancho del valle, cauce del río, crestas) vive SOLO en los shaders:
    // la malla del terreno la genera el vertex shader a partir del campo de altura y el C# no
    // necesita esa altura para nada más que la cámara del corredor. Tenerla además acá era
    // duplicarla en tres idiomas sin que nadie la use.


}

/// <summary>Catálogo de escenas del componente.</summary>
public static class SceneCatalog
{
    public static IReadOnlyList<SceneDefinition> All { get; } = new[]
    {
        // El piloto cinematográfico primero: es la escena que se muestra por defecto. Su contenido
        // (geometría de los modelos y texturas) es PEREZOSO, así que enumerar el catálogo para
        // llenar el selector no cuesta nada (ver LazySceneMeshes).
        NeonScene.Build(),
        BuildCorridorScene()
    };

    public static SceneDefinition Default => All[0];

    public static SceneDefinition? Find(string id) =>
        All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    /// Escena 2 — Corredor infinito: vuelo hacia adelante sobre un terreno procedural, con
    /// ~16.000 rocas facetadas de 1.280 caras envueltas alrededor de la cámara (el vertex shader
    /// las recicla al wrapped del corredor, así el mundo no se acaba nunca). Iluminación,
    /// especular, niebla por distancia y ruido procedural por píxel.
    ///
    /// El peso NO es decorativo: se busca que una placa de gama media quede en unos cientos de
    /// FPS y que una integrada todavía dé un número útil.
    /// </summary>
    private static SceneDefinition BuildCorridorScene()
    {
        const int seed = 20260924;   // fija: la misma escena, siempre
        // Tres subdivisiones (1.280 caras, 3.840 vértices por roca). El número sale de la
        // medición: con geometría más liviana el cuello era la ENTREGA del frame y no la placa,
        // es decir se medía otra cosa. Con 3.840 el trabajo de vértices domina.
        var vertices = BuildFacetedIcosphere(subdivisions: 3);

        // Densidad a lo largo del corredor: 40 columnas (banda de ±140 en X) × 60 filas que
        // cubren el largo del corredor, 7 rocas por celda ≈ 16.800 instancias. Se superponen a
        // propósito para que la escena cargue el RELLENO además de los vértices.
        const int columns = 40;
        const int rows = 60;
        const int perCell = 7;
        var instances = new List<SceneInstance>(columns * rows * perCell);
        var rng = new Random(seed);

        float halfSpan = SceneDefinition.CorridorLength * 0.5f;
        for (int cx = 0; cx < columns; cx++)
        {
            for (int cz = 0; cz < rows; cz++)
            {
                for (int i = 0; i < perCell; i++)
                {
                    // x: banda del corredor. z: posición a lo largo del recorrido (el shader la
                    // envuelve alrededor de la cámara, así que acá es una posición cualquiera
                    // dentro del largo del corredor).
                    float x = -140f + (cx + 0.5f) * (280f / columns) + Jitter(rng, 3.2f);
                    float z = -halfSpan + (cz + 0.5f) * (SceneDefinition.CorridorLength / rows) + Jitter(rng, 3.2f);

                    // y = altura sobre el terreno (el terreno lo agrega el shader al envolver):
                    // casi todas cerca del piso, algunas flotando un poco más arriba.
                    float heightOffset = 2.2f + Jitter(rng, 1.8f);

                    float scale = 0.45f + (float)rng.NextDouble() * 0.70f;
                    float yaw = (float)(rng.NextDouble() * Math.PI * 2.0);
                    float spin = (float)(rng.NextDouble() * 0.6 - 0.3);

                    instances.Add(new SceneInstance(
                        new Vector4(x, heightOffset, z, scale),
                        new Vector4(yaw, spin, SceneDefinition.KindCorridorRock, 0f)));
                }
            }
        }

        return new SceneDefinition
        {
            Id = "corredor",
            Name = "Corredor infinito",
            Description = "Vuelo hacia adelante sobre un terreno procedural con ~16.000 rocas facetadas de 1.280 caras: mide el trabajo de vértices y de relleno de la placa mientras el escenario avanza.",
            Meshes = new[]
            {
                new SceneMesh { Name = "rocas", Vertices = vertices, Instances = instances.ToArray() }
            },
            CameraPath = CorridorCamera,
            // El look del corredor vive entero en su archivo (noche azul).
            Style = Styles.CorridorStyle.Default
        };
    }

    /// <summary>
    /// Cámara del corredor: vuelo hacia adelante a <see cref="FlightSpeed"/> con una curva suave
    /// en X, siempre a una altura fija sobre el terreno, mirando un punto del recorrido que está
    /// adelante. Determinista: la misma corrida de la misma duración recorre el mismo camino.
    /// </summary>
    private static (Vector3 Eye, Vector3 Target) CorridorCamera(double seconds)
    {
        const double lookaheadSeconds = 2.4;   // ~53 unidades por delante: la curva se ve venir

        return (CorridorPath(seconds), CorridorPath(seconds + lookaheadSeconds));
    }

    private static Vector3 CorridorPath(double seconds)
    {
        float z = (float)(seconds * SceneDefinition.FlightSpeed);
        float x = 26f * MathF.Sin((float)seconds * 0.11f);
        float y = SceneDefinition.TerrainHeight(x, z) + 9f;
        return new Vector3(x, y, z);
    }

    private static float Jitter(Random rng, float amplitude) =>
        (float)(rng.NextDouble() * 2.0 - 1.0) * amplitude;

    /// <summary>
    /// Icosaedro subdividido con normales PLANAS por cara (look low-poly). Se devuelve sin
    /// índices a propósito: cada cara tiene sus tres vértices propios, así el color y la normal
    /// son de la cara y no hace falta buffer de índices.
    /// </summary>
    private static SceneVertex[] BuildFacetedIcosphere(int subdivisions)
    {
        float t = (1f + MathF.Sqrt(5f)) / 2f;
        var p = new[]
        {
            new Vector3(-1f,  t,  0f), new Vector3( 1f,  t,  0f),
            new Vector3(-1f, -t,  0f), new Vector3( 1f, -t,  0f),
            new Vector3( 0f, -1f,  t), new Vector3( 0f,  1f,  t),
            new Vector3( 0f, -1f, -t), new Vector3( 0f,  1f, -t),
            new Vector3( t,  0f, -1f), new Vector3( t,  0f,  1f),
            new Vector3(-t,  0f, -1f), new Vector3(-t,  0f,  1f)
        };
        for (int i = 0; i < p.Length; i++) p[i] = Vector3.Normalize(p[i]);

        var faces = new (int A, int B, int C)[]
        {
            (0, 11, 5), (0, 5, 1), (0, 1, 7), (0, 7, 10), (0, 10, 11),
            (1, 5, 9), (5, 11, 4), (11, 10, 2), (10, 7, 6), (7, 1, 8),
            (3, 9, 4), (3, 4, 2), (3, 2, 6), (3, 6, 8), (3, 8, 9),
            (4, 9, 5), (2, 4, 11), (6, 2, 10), (8, 6, 7), (9, 8, 1)
        };

        var triangles = faces.Select(f => (A: p[f.A], B: p[f.B], C: p[f.C])).ToList();
        for (int s = 0; s < subdivisions; s++)
        {
            var next = new List<(Vector3 A, Vector3 B, Vector3 C)>(triangles.Count * 4);
            foreach (var (a, b, c) in triangles)
            {
                var ab = Vector3.Normalize((a + b) * 0.5f);
                var bc = Vector3.Normalize((b + c) * 0.5f);
                var ca = Vector3.Normalize((c + a) * 0.5f);
                next.Add((a, ab, ca));
                next.Add((ab, b, bc));
                next.Add((ca, bc, c));
                next.Add((ab, bc, ca));
            }
            triangles = next;
        }

        var vertices = new List<SceneVertex>(triangles.Count * 3);
        foreach (var (a, b, c) in triangles)
        {
            var normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            // El signo de la normal se decide por el centro de la cara (que cae del lado de
            // afuera de la esfera): así el sombreado no depende del orden de los vértices.
            var centroid = (a + b + c) / 3f;
            if (Vector3.Dot(normal, centroid) < 0) normal = -normal;
            vertices.Add(new SceneVertex(a, normal));
            vertices.Add(new SceneVertex(b, normal));
            vertices.Add(new SceneVertex(c, normal));
        }
        return vertices.ToArray();
    }
}
