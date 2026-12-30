using System.Numerics;
using System.Text;
using WinForge.Component.Benchmark.Scenes.Styles;

namespace WinForge.Component.Benchmark.Scenes;

/// <summary>
/// Dónde viven los assets de una escena.
///
/// La DLL del componente NO lleva modelos ni texturas (ver README cinematográfico §7): cada escena
/// declara qué set necesita y el set viaja aparte. Se busca en este orden:
///
/// 1. <c>WHPO_BENCHMARK_ASSETS</c>: la carpeta de desarrollo (así se itera sin instalar nada).
/// 2. <c>%LOCALAPPDATA%\WHPO\BenchmarkAssets\&lt;set&gt;</c>: la carpeta de la app, donde el pack
///    queda cacheado al descargarlo (mismo patrón que los packs de idioma y los componentes).
///
/// Si no está en ninguno, la escena NO se puede armar y lo dice con un mensaje que explica cómo
/// conseguirlo (ver <see cref="NeonScene.Build"/>): fallar con "no encontré el modelo" a secas es
/// justo lo que hace perder una hora.
/// </summary>
internal static class SceneAssets
{
    internal const string OverrideVariable = "WHPO_BENCHMARK_ASSETS";

    internal static string Root(string set)
    {
        var candidates = new List<string>(3);

        string? overridePath = Environment.GetEnvironmentVariable(OverrideVariable);
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            candidates.Add(Path.Combine(overridePath, set));
            candidates.Add(overridePath);
        }

        string local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WHPO", "BenchmarkAssets", set);
        candidates.Add(local);

        foreach (var candidate in candidates)
        {
            if (Directory.Exists(candidate)) return candidate;
        }

        // OJO: la excepción lleva el camino de recuperación adentro. Fallar con "no encontré el
        // modelo" a secas es lo que hace perder una hora buscando dónde iba.
        throw new DirectoryNotFoundException(
            $"No están los assets del set '{set}'. Se buscó en: {string.Join(" · ", candidates)}. " +
            $"Para bajarlos: ./tools/benchmark-assets/fetch-assets.ps1 -Set {set} " +
            $"(y para la app, copiar la carpeta a {local}).");
    }
}

/// <summary>
/// Escena 3 — Calle nocturna con lluvia ("Neón"), el piloto de la Fase 0 del benchmark
/// cinematográfico: un diorama de cine a nivel de calle, con el auto héroe, faroles, carteles de
/// neón y fachadas de ladrillo, recorrido por un travelling sobre rieles.
///
/// Es la PRIMERA escena con assets REALES (modelos glTF de Poly Haven con sus texturas PBR): lo que
/// la distingue no es la geometría —el motor ya dibujaba mundos— sino que acá cada objeto trae su
/// material con albedo, normales y rugosidad, y la luz de la escena son las fuentes de la calle
/// (faroles y carteles) en vez de un sol compartido.
///
/// Perfil de carga (ver README §4): mide PÍXELES. Materiales con textura y mapa de normales, varias
/// luces puntuales por píxel, partículas de lluvia y el post fijo del estilo: es el trabajo de fill
/// rate y de costo de sombreado, opuesto al perfil de vértices del cañón.
///
/// NOTA de arquitectura (por qué la calle NO es una caja con una textura encima): un edificio de
/// mentira —un prisma con una foto de ladrillo pegada— se delata al primer plano que se acerca,
/// porque no tiene canto, ni sombra propia, ni profundidad. Acá el frente se arma POR FRANJAS
/// alrededor de cada hueco (ver <see cref="AddPerforatedFront"/>): el vano tiene jambas y dintel de
/// ladrillo, la ventana entra 30 cm en la pared, y el marco, el vidrio y el alféizar van adentro. Es
/// más geometría, pero es la diferencia entre una calle y un decorado pintado.
/// </summary>
public static class NeonScene
{
    // ---- Medidas del diorama (metros: los modelos vienen en escala real) ----
    private const float RoadHalfWidth = 5.0f;      // calzada
    private const float KerbHeight = 0.16f;
    private const float SidewalkWidth = 3.4f;
    private const float StreetStart = -18f;
    // 205 y no 170: con la calle corta, el fondo de la fila de edificios caía a 106 m de la cámara del
    // tramo 3 —donde la bruma todavía deja leer la silueta— y se veía el corte seco de la última
    // medianera contra el cielo. Con 35 m más de calle el final queda a 140 m, ya adentro de la bruma.
    private const float StreetLength = 205f;
    private const float FacadeOffset = RoadHalfWidth + SidewalkWidth;   // 8.4: donde arranca el frente
    private const float HeroCarZ = 11.5f;

    // ---- Proporciones de las fachadas ----
    private const float BuildingDepth = 14f;        // fondo de la manzana (hacia adentro de la cuadra)
    private const float CorniceHeight = 0.40f;      // cornisa
    private const float CorniceProud = 0.24f;
    private const float ParapetHeight = 0.75f;      // antepecho de azotea

    // ---- Repeticiones de textura (vueltas por metro) ----
    private const float BrickRepeat = 1f / 1.9f;     // el ladrillo vuelve cada 1,90 m
    private const float AsphaltRepeat = 1f / 4f;
    private const float ConcreteRepeat = 1f / 2.2f;
    private const float FittingRepeat = 1f / 1.2f;   // herrajes y unidades chicas

    /// <summary>Lo que la escena aporta al informe cuando algo del set no está (se llena al armar).</summary>
    private static readonly List<string> BuildNotes = new();

    internal static IReadOnlyList<string> Notes
    {
        get { lock (BuildNotes) return BuildNotes.ToArray(); }
    }

    private static void Note(string message)
    {
        lock (BuildNotes)
        {
            if (!BuildNotes.Contains(message)) BuildNotes.Add(message);
        }
    }

    /// <summary>Arma la escena. La geometría y las texturas quedan PEREZOSAS (ver
    /// <see cref="LazySceneMeshes"/>): el selector de escenas no paga nada hasta que se corre.</summary>
    public static SceneDefinition Build()
    {
        var meshes = new LazySceneMeshes(BuildMeshes);

        return new SceneDefinition
        {
            Id = "neon",
            Name = "Calle nocturna con lluvia",
            Description =
                "Diorama de calle a nivel de cine: autos estacionados, escaleras de incendio, azoteas " +
                "con tanques de agua y guirnaldas sobre asfalto mojado. Usa modelos y texturas reales " +
                "(CC0 y CC BY 4.0) y mide el trabajo por píxel: materiales con relieve, varias luces puntuales y lluvia.",
            Meshes = meshes,
            // El set que la escena necesita (README §7): el arranque de la corrida lo asegura en disco
            // antes de preparar la escena, así una instalación limpia no falla por assets.
            AssetSet = "neon",
            // ENTORNO IBL: el HDRI del set es la luz del lugar, no un color inventado (una calle de
            // noche: sodio cálido sobre asfalto mojado). La intensidad sale de MEDIR el HDRI —su
            // irradiancia difusa proyectada es ~5× el ambiente que tenía la escena, así que entra a
            // 0.20 para que la calle reciba luz de ciudad sin dejar de ser noche (ver
            // SceneEnvironment: se cambia acá y en ningún otro lado).
            Environment = SceneEnvironment.Lazy(
                () => Path.Combine(SceneAssets.Root("neon"), "hdri", "cobblestone_street_night_1k.hdr"),
                intensity: 0.10f,
                description: "HDRI 'cobblestone_street_night' (Poly Haven, CC0)"),
            // SOMBRAS: no hay nada que declarar. El volumen del shadow map se DEDUCE de la geometría
            // de la escena (ver SceneDefinition.ResolveShadowVolume), así que todos los objetos
            // proyectan solos y no hay que configurar esferas una por una como con las sombras
            // analíticas. La fuerza va en 1: la calle es de noche y la luna es la única luz que
            // proyecta, así que la sombra de los autos y de los faroles se tiene que leer entera.
            // Encenderla acá la enciende en las CUATRO APIs a la vez (el valor es dato de la escena,
            // no del backend).
            ShadowStrength = 1f,
            // La luna está a ~20°: con el sesgo por defecto (0,0016 ≈ 0,67 m en este volumen) el
            // desplazamiento en profundidad de un auto (1,6 m × sen 20° ≈ 0,54 m) quedaba por debajo
            // del sesgo y su sombra no aparecía. 0,00025 ≈ 0,10 m deja ver las sombras de los autos,
            // los faroles y las cajas sin acné en el asfalto.
            ShadowDepthBias = 0.00025f,
            CameraPath = CameraAt,
            Style = NeonStyle.Default,
            // Luna baja por delante del recorrido (la cámara viaja hacia +Z): a ~20° de altura se
            // VE en el hueco del cielo sobre la calle, y la luz baja en diagonal desde el fondo
            // hacia el ojo, así los autos y los faroles proyectan su sombra HACIA la cámara sobre la
            // calzada mojada. Las fachadas de costado solo sombrean su propia vereda; el centro de
            // la calle sigue iluminado (con la luna de costado, una fachada de 20 m sombreaba todo).
            LightDirection = Vector3.Normalize(new Vector3(0.05f, -0.34f, -0.94f)),
            FarPlane = 260f,
            DefaultDurationSeconds = 15,
            WarmupSeconds = 2.5,
            PointLights = NeonLights(),
            ShadowCasters = NeonShadowCasters()
        };
    }

    // =========================================================================================
    // Contenido
    // =========================================================================================

    private static IReadOnlyList<SceneMesh> BuildMeshes()
    {
        string root = SceneAssets.Root("neon");
        var materials = BuildMaterials(root);
        var street = new StreetBuilder();
        var rng = new Random(20260927);

        BuildRoadSurface(street);
        BuildGroundDetail(street, rng);
        var rows = LayoutBuildings(rng);
        // La planta baja comercial se decide ANTES de las fachadas: el generador de fachadas tiene que
        // saber qué celdas no lleva el kit porque las ocupa un local.
        var bays = LayoutGround(rows);
        foreach (var row in rows) AddMassing(street, row);
        BuildFacadeTrims(street, rows);
        BuildUrbanDetails(street, rows);
        BuildRooftops(street, rows);
        BuildOverheadWires(street);
        BuildSigns(street);
        BuildBackdrop(street);

        var meshes = new List<SceneMesh>(64)
        {
            new() { Name = "calzada", Vertices = street.Road.ToArray(), Instances = WetRoadInstances(), Material = materials.Asphalt }
        };

        // ---- FACHADAS: los MÓDULOS REALES del kit glTF del set (ver NeonFacade) ----
        // Esto es lo que reemplaza a la pared generada a mano: el frente se TESELA con las paredes de
        // 3 × 3 m del kit y sus ventanas/puertas, con su albedo, su mapa de normales y su ARM.
        //
        // Si el kit NO está (una instalación que todavía no bajó el pack de assets), el frente quedaría
        // ABIERTO —la masa no lleva esa cara, la pone el kit— y cada manzana se vería hueca por dentro:
        // por eso el camino de emergencia cierra el frente con un plano de ladrillo.
        var interior = new NeonFacade.InteriorMaterials(
            materials.Curtain, materials.RoomWarm, materials.RoomCool, materials.RoomTv,
            materials.RoomFurniture, materials.RoomLamp, materials.TvScreen,
            materials.RoomFloor, materials.Goods);
        var airCons = new List<NeonFacade.AirConSpot>();
        var facades = NeonFacade.Build(root, rows, FacadeOffset, bays, rng, Note, materials.BuildingWalls, interior, airCons);
        if (facades.Count == 0)
        {
            AddFlatFronts(street, rows);
            Add(meshes, "frentes de emergencia", street.FlatFronts, materials.Brick1);
        }
        else
        {
            // Los locales son geometría propia: van solo si el kit está, porque el frente de
            // emergencia es un plano ciego en el mismo plano y taparía la vidriera.
            BuildShopfronts(street, rows, bays);
        }
        foreach (var mesh in facades) meshes.Add(mesh);
        BuildAirConditioners(street, airCons);

        // ---- Superficie ----
        // Vereda MOJADA: usa el mismo shader que la calzada (charcos, reflejo de faroles y luna) con la
        // textura de hormigón. Antes iba con el shader de material común y, con el ambiente del HDRI
        // encima, se leía como una losa clara uniforme que no reaccionaba a las luces de la calle.
        meshes.Add(new SceneMesh
        {
            Name = "veredas",
            Vertices = street.Walk.ToArray(),
            Instances = WetRoadInstances(),
            Material = materials.Cement
        });
        Add(meshes, "herrajes", street.Metal, materials.Metal);
        Add(meshes, "juntas de vereda", street.SidewalkSeams, materials.Recess);
        Add(meshes, "mobiliario urbano", street.Furniture, materials.Metal);
        Add(meshes, "toldos de comercios", street.ShopAwnings, materials.Fabric);
        Add(meshes, "hidrantes", street.Hydrants, materials.Hydrant);
        Add(meshes, "zócalo de fachada", street.FacadeBase, materials.Brick2);
        Add(meshes, "ladrillo de locales", street.ShopBrick, materials.Brick1);
        Add(meshes, "marcos de local", street.ShopFrame, materials.ShopFrame);
        Add(meshes, "vidrieras cálidas", street.ShopGlassWarm, materials.ShopWarm);
        Add(meshes, "vidrieras frías", street.ShopGlassCool, materials.ShopCool);
        Add(meshes, "maderas de local y azotea", street.ShopWood, materials.Wood);
        Add(meshes, "interiores de local cálidos", street.ShopInteriorWarm, materials.ShopInteriorWarm);
        Add(meshes, "interiores de local fríos", street.ShopInteriorCool, materials.ShopInteriorCool);
        Add(meshes, "laterales de local cálidos", street.ShopSideWarm, materials.ShopSideWarm);
        Add(meshes, "laterales de local fríos", street.ShopSideCool, materials.ShopSideCool);
        Add(meshes, "pisos de local", street.ShopFloor, materials.ShopFloor);
        for (int g = 0; g < street.Goods.Length; g++)
            Add(meshes, $"mercadería {g}", street.Goods[g], materials.Goods[g]);

        // Los MUROS DE MANZANA (medianiles, fondo, azotea y cornisas) van en UNA malla de ladrillo: son
        // la masa que sostiene la fachada y, al no coincidir los cortes de una vereda con los de la
        // otra, los medianiles quedan a la vista entre dos alturas distintas. Con el ladrillo claro
        // (Brick2) se lee la textura también en esos tramos y en las pilastras de unión.
        Add(meshes, "muros de manzana", street.Walls[3], materials.MassBrick);

        // ---- Carteles: cuerpo de chapa oscuro + TUBOS DE NEÓN con letras (geometría emisiva).
        // Antes el panel era un rectángulo de color liso y se leía como una pantalla; ahora cada
        // cartel arma sus glifos con trazos de tubo (ver AddSignNeon) y van en una malla por color.
        Add(meshes, "letras de neón magenta", street.SignNeon[0], materials.SignNeon[0]);
        Add(meshes, "letras de neón cian", street.SignNeon[1], materials.SignNeon[1]);
        Add(meshes, "letras de neón ámbar", street.SignNeon[2], materials.SignNeon[2]);
        Add(meshes, "cuerpos de cartel", SignBodyVertices(horizontal: true), street.SignBodies, materials.Metal);
        Add(meshes, "cuerpos de cartel verticales", SignBodyVertices(horizontal: false), street.SignBodiesVertical, materials.Metal);

        // Guirnaldas: las bombillas son la única parte emisiva de los cables, así que van en su
        // propia malla instanciada (una por todas) con el material de neón.
        Add(meshes, "luces colgantes", BulbVertices(), street.Bulbs, materials.Sign);

        AddModel(meshes, root, "covered_car", "auto", CarPlacements(), groundOnRoad: true);
        // Autos estacionados: modelos PBR reales, uno por silueta y color (nada de cajas armadas a mano).
        foreach (var car in CarModels)
            AddModel(meshes, root, car.Slug, car.Label, new[] { Placed(car.Position, car.Yaw, 1f) }, groundOnRoad: true, skipInterior: true);
        // Props del set con un lugar CONCRETO en la cuadra (nada de cajas ni neumáticos sueltos):
        // tachos contra la fachada con sus bolsas de basura al lado, cajas de servicios de pared,
        // jardineras y bancos en el tramo de vidrieras, apliques y faroles.
        AddModel(meshes, root, "metal_trash_can", "tachos", TrashCanPlacements(), groundOnRoad: true);
        AddModel(meshes, root, "trashbag", "bolsas de basura", TrashBagPlacements(), groundOnRoad: true);
        AddModel(meshes, root, "utility_box_01", "cajas de servicios", UtilityBoxPlacements(), groundOnRoad: true);
        AddModel(meshes, root, "utility_box_02", "caja de servicios", UtilityBoxBigPlacements(), groundOnRoad: true);
        AddModel(meshes, root, "planter_box_01", "jardineras", PlanterPlacements(), groundOnRoad: true);
        AddModel(meshes, root, "modular_street_seating", "bancos", BenchPlacements(), groundOnRoad: true);
        AddModel(meshes, root, "industrial_wall_lamp", "apliques de pared", WallSconcePlacements());
        AddModel(meshes, root, "street_lamp_01", "farol", PostLampPlacements());
        AddModel(meshes, root, "street_lamp_02", "farol de pared", WallLampPlacements());
        // Props del mismo set que estaban sin usar: lo que se junta en una vereda de verdad.
        AddModel(meshes, root, "old_tyre", "gomas viejas", TyrePlacements(), groundOnRoad: true);
        AddModel(meshes, root, "plastic_crate_01", "cajones plásticos", CratePlacements(), groundOnRoad: true);
        AddModel(meshes, root, "cardboard_box_01", "cajas de cartón", CardboardPlacements(), groundOnRoad: true);
        AddModel(meshes, root, "concrete_road_barrier_02", "barrera de hormigón", BarrierPlacements(), groundOnRoad: true);
        // La escalera de incendio es del kit y estaba sin usar: es la pieza que le faltaba a la
        // fachada para leerse como una cuadra de departamentos y no como una pared con ventanas.
        AddModel(meshes, root, "modular_fire_escape", "escalera de incendio", FireEscapePlacements(rows), groundOnRoad: true);

        // ---- HALOS: resplandor blando de faroles y carteles (van con mezcla, después de lo opaco) ----
        meshes.Add(new SceneMesh
        {
            Name = "halos de luz",
            Vertices = HaloVertices(),
            Instances = HaloInstances(street.Halos).ToArray(),
            Blend = true
        });

        // ---- VAPOR: columnas que suben de dos rejillas de la calle ----
        meshes.Add(new SceneMesh
        {
            Name = "vapor de la calle",
            Vertices = SteamVertices(),
            Instances = SteamInstances().ToArray(),
            Blend = true
        });

        // ---- LLUVIA: la ÚLTIMA y con MEZCLA, después de todo lo opaco ----
        meshes.Add(new SceneMesh
        {
            Name = "lluvia",
            Vertices = RainVertices(),
            Instances = RainPlacements().ToArray(),
            Blend = true
        });

        return meshes;
    }

    // ---- Lluvia ----

    /// <summary>Cuántas estelas caen dentro de la caja que acompaña al ojo.</summary>
    private const int RainDropCount = 3600;

    /// <summary>Radio (m) de la caja de lluvia alrededor del ojo. Más ancho = se ve caer más lejos.</summary>
    private const float RainBoxRadius = 17f;

    /// <summary>
    /// El quad de una estela: ancho unitario (±1) y largo 0..1 en Y. El vertex shader los lee como
    /// (ancho, largo) y arma la estela con ellos, así que UNA malla local sirve para las 2.600 gotas.
    /// </summary>
    private static SceneVertex[] RainVertices()
    {
        var vertices = new List<SceneVertex>(6);
        AddQuad(vertices,
            new Vector3(-1f, 0f, 0f), new Vector3(1f, 0f, 0f),
            new Vector3(1f, 1f, 0f), new Vector3(-1f, 1f, 0f), Vector3.UnitZ);
        return vertices.ToArray();
    }

    /// <summary>
    /// Las gotas: desplazamiento horizontal FIJO respecto del ojo (la caja viaja con la cámara), fase
    /// del ciclo de caída, variación de velocidad y largo de la estela. Todo sale de una semilla fija:
    /// dos corridas de la misma duración ven exactamente la misma lluvia.
    /// </summary>
    private static IReadOnlyList<SceneInstance> RainPlacements()
    {
        var rng = new Random(20261002);
        var drops = new List<SceneInstance>(RainDropCount);
        for (int i = 0; i < RainDropCount; i++)
        {
            float dx = (float)(rng.NextDouble() * 2.0 - 1.0) * RainBoxRadius;
            float dz = (float)(rng.NextDouble() * 2.0 - 1.0) * RainBoxRadius;
            float phase = (float)rng.NextDouble();
            float speed = (float)rng.NextDouble();
            float length = 0.17f + (float)rng.NextDouble() * 0.40f;

            drops.Add(new SceneInstance(
                new Vector4(dx, 0f, dz, length),
                new Vector4(0f, phase, SceneDefinition.KindRain, speed)));
        }
        return drops;
    }

    /// <summary>Agrega una malla solo si tiene geometría: una lista vacía es una malla que no dibuja
    /// nada y que igual ocupa un draw call.</summary>
    private static void Add(List<SceneMesh> meshes, string name, List<SceneVertex> vertices, SceneMaterial material)
    {
        if (vertices.Count > 0) meshes.Add(new SceneMesh
        {
            Name = name,
            Vertices = vertices.ToArray(),
            Instances = One(),
            Material = material
        });
    }

    /// <summary>Igual que <see cref="Add(List{SceneMesh}, string, List{SceneVertex}, SceneMaterial)"/>
    /// pero para las unidades instanciadas: la malla local, una vez, con N colocaciones.</summary>
    private static void Add(List<SceneMesh> meshes, string name, SceneVertex[] vertices, List<SceneInstance> instances, SceneMaterial material)
    {
        if (instances.Count > 0) meshes.Add(new SceneMesh
        {
            Name = name,
            Vertices = vertices,
            Instances = instances.ToArray(),
            Material = material
        });
    }

    private static SceneInstance[] One() => new[] { Identity() };

    /// <summary>La calzada va con su propio tipo (ver SceneDefinition.KindWetRoad): el shader le
    /// agrega los charcos y sus reflejos. El material (asfalto) y la colocación son los de siempre.</summary>
    private static SceneInstance[] WetRoadInstances() => new[]
    {
        new SceneInstance(
            Vector4.Zero with { W = 1f },
            new Vector4(0f, 0f, SceneDefinition.KindWetRoad, 0f))
    };

    // =========================================================================================
    // Materiales
    // =========================================================================================

    /// <summary>
    /// Todos los materiales de la calle. Es una clase y no una lista suelta por una razón concreta:
    /// el atlas de materiales ranura por JUEGO DE TEXTURAS, así que los cuatro mapas de abajo se
    /// comparten entre todos los materiales (el ladrillo oscuro de los cantos de vano es el MISMO
    /// ladrillo, solo con otra tinta) y la escena entera entra en cuatro ranuras — que es lo que
    /// mantiene el atlas en 512² en vez de bajarlo a 384².
    /// </summary>
    private sealed record MaterialSet(
        SceneMaterial Asphalt,
        SceneMaterial Cement,
        SceneMaterial Metal,
        SceneMaterial Brick1,
        SceneMaterial Brick2,
        SceneMaterial Brick3,
        SceneMaterial MassBrick,
        SceneMaterial[] Brick,
        SceneMaterial[] BuildingWalls,
        SceneMaterial Recess,
        SceneMaterial Glass,
        SceneMaterial Wood,
        SceneMaterial Fabric,
        SceneMaterial Sign,
        SceneMaterial Hydrant,
        SceneMaterial ShopWarm,
        SceneMaterial ShopCool,
        SceneMaterial ShopFrame,
        SceneMaterial ShopInteriorWarm,
        SceneMaterial ShopInteriorCool,
        SceneMaterial ShopSideWarm,
        SceneMaterial ShopSideCool,
        SceneMaterial ShopFloor,
        SceneMaterial RoomFloor,
        SceneMaterial[] Goods,
        SceneMaterial[] SignNeon,
        SceneMaterial Curtain,
        SceneMaterial RoomWarm,
        SceneMaterial RoomCool,
        SceneMaterial RoomTv,
        SceneMaterial RoomFurniture,
        SceneMaterial RoomLamp,
        SceneMaterial TvScreen);

    private static MaterialSet BuildMaterials(string root)
    {
        // Cada archivo se decodifica UNA vez (SceneTexture.FromFile no cachea: pedirlo dos veces son
        // otros 4 MB de CPU y otro JPEG descomprimido por el camino).
        var asphaltAlbedo = Texture(root, "asphalt_01", "diff");
        var asphaltNormal = Texture(root, "asphalt_01", "nor_gl");
        var asphaltArm = Texture(root, "asphalt_01", "arm");
        var concreteAlbedo = Texture(root, "concrete_floor_02", "diff");
        var concreteNormal = Texture(root, "concrete_floor_02", "nor_gl");
        var concreteArm = Texture(root, "concrete_floor_02", "arm");
        var brickAlbedo = Texture(root, "brick_wall_001", "diff");
        var brickNormal = Texture(root, "brick_wall_001", "nor_gl");
        var brickArm = Texture(root, "brick_wall_001", "arm");
        var plasterAlbedo = Texture(root, "white_plaster_02", "diff");
        var plasterNormal = Texture(root, "white_plaster_02", "nor_gl");
        var plasterArm = Texture(root, "white_plaster_02", "arm");

        var asphalt = new SceneMaterial
        {
            Name = "asfalto mojado",
            Albedo = asphaltAlbedo,
            Normal = asphaltNormal,
            Arm = asphaltArm,
            // OSCURO de verdad: es la mitad del look de una calle nocturna —el asfalto mojado es casi
            // negro y lo que se ve encima es el reflejo de los faroles y los carteles (ver
            // ShadeWetRoad, que además le agrega charcos)—, y además es lo que separa la calzada de
            // la vereda. Con la tinta clara que tenía, calle y vereda eran el mismo gris y la calle
            // se leía como una explanada de hormigón.
            Tint = new Vector3(0.13f, 0.135f, 0.15f),
            RoughnessScale = 0.85f,
            MetallicScale = 0.0f,
            NormalStrength = 0.95f
        };

        var cement = new SceneMaterial
        {
            Name = "vereda y piedra",
            Albedo = concreteAlbedo,
            Normal = concreteNormal,
            Arm = concreteArm,
            Tint = new Vector3(0.52f, 0.52f, 0.545f),
            RoughnessScale = 0.78f
        };

        // Herrajes: marcos, barandas, bajantes y bolardos. Va con la textura del hormigón en tinta
        // oscura por una razón práctica: el camino perforado por cara del shader no tiene mano, así
        // que un material de color plano deja los marcos como alambre. La textura le da el grano que
        // hace que una baranda se vea de metal pintado y no de plástico.
        var metal = new SceneMaterial
        {
            Name = "herrajes",
            Albedo = concreteAlbedo,
            Normal = concreteNormal,
            Arm = concreteArm,
            Tint = new Vector3(0.26f, 0.27f, 0.30f),
            RoughnessScale = 0.55f
        };

        SceneMaterial Brick(string name, Vector3 tint, float roughness = 0.95f) => new()
        {
            Name = name,
            Albedo = brickAlbedo,
            Normal = brickNormal,
            Arm = brickArm,
            Tint = tint,
            RoughnessScale = roughness,
            NormalStrength = 1.0f
        };

        var brick1 = Brick("ladrillo", new Vector3(0.47f, 0.42f, 0.40f));
        // Ladrillo de remates de fachada (zócalo, pilastras y bandas): con la tinta oscura de antes
        // (0.38) la textura no se leía y las uniones entre edificios parecían paños planos sin
        // material. Ahora es un ladrillo claro que mantiene el dibujo del muro.
        var brick2 = Brick("ladrillo", new Vector3(0.72f, 0.64f, 0.60f));
        // Muros de manzana (medianeras, azoteas, cornisas): mismo ladrillo, un poco más claro y con
        // una luz propia mínima. Las medianeras que dan al fondo de la calle no reciben luz de las
        // luminarias y se leían como un bloque plano sin pared; así se ve el ladrillo y el volumen
        // del piso aunque no le dé ningún farol.
        var massBrick = new SceneMaterial
        {
            Name = "medianera",
            Albedo = brickAlbedo,
            Normal = brickNormal,
            Arm = brickArm,
            Tint = new Vector3(0.92f, 0.80f, 0.72f),
            RoughnessScale = 0.95f,
            NormalStrength = 1.0f,
            Emissive = new Vector3(0.92f, 0.80f, 0.72f),
            EmissiveStrength = 0.045f
        };
        var brick3 = Brick("ladrillo", new Vector3(0.52f, 0.43f, 0.35f));

        // Variantes de revestimiento de los EDIFICIOS (ver NeonFacade): todas las fachadas usaban el
        // yeso liso del kit, que a la distancia se lee como una pared sin textura. Cada variante es un
        // juego de texturas completo, repetido en la celda de 3 × 3 m del kit. Las texturas nuevas
        // son OPCIONALES: si el set todavía no las trae (pack viejo), esa variante no entra y el
        // edificio usa las que están; la escena nunca queda sin material.
        var buildingWalls = new List<SceneMaterial>();
        if (brickAlbedo != null)
        {
            buildingWalls.Add(new SceneMaterial
            {
                Name = "fachada de ladrillo viejo",
                Albedo = brickAlbedo,
                Normal = brickNormal,
                Arm = brickArm,
                Tint = Vector3.One,
                UvScale = NeonFacade.Cell / 1.9f,
                RoughnessScale = 0.95f,
                NormalStrength = 1.0f
            });
        }
        void AddWallVariant(string name, string slug, float tileMeters)
        {
            if (!Directory.Exists(Path.Combine(root, "textures", slug))) return;
            var albedo = Texture(root, slug, "diff");
            if (albedo == null) return;
            buildingWalls.Add(new SceneMaterial
            {
                Name = name,
                Albedo = albedo,
                Normal = Texture(root, slug, "nor_gl"),
                Arm = Texture(root, slug, "arm"),
                Tint = Vector3.One,
                UvScale = NeonFacade.Cell / tileMeters,
                RoughnessScale = 0.95f,
                NormalStrength = 1.0f
            });
        }
        AddWallVariant("fachada de ladrillo ocre", "brick_wall_003", 2.2f);
        AddWallVariant("fachada de ladrillo lavado", "whitewashed_brick", 2.2f);
        // El revoque liso (white_plaster_02) se sacó de las fachadas: a la luz de la calle se leía
        // como una pared sin textura, a medio terminar. Todas las fachadas van con mampostería.

        // Cantos de los vanos: el mismo ladrillo, mucho más oscuro. Es el truco más barato de todos
        // y el que más se ve: la jamba y el dintel en sombra hacen que la ventana sea un AGUJERO.
        var recess = Brick("canto de vano", new Vector3(0.14f, 0.125f, 0.14f), roughness: 1f);

        // Vidrio sin mapa: es un dieléctrico liso. La tinta la pone cada instancia (apagado = el cielo
        // de noche devuelto; encendido = una lámpara cálida detrás del marco).
        var glass = new SceneMaterial
        {
            Name = "vidrio",
            Tint = Vector3.One,
            RoughnessScale = 0.10f
        };

        var wood = new SceneMaterial
        {
            Name = "puerta",
            Tint = new Vector3(0.30f, 0.21f, 0.15f),
            RoughnessScale = 0.72f
        };

        var fabric = new SceneMaterial
        {
            Name = "toldo",
            Tint = Vector3.One,
            RoughnessScale = 0.85f
        };

        var sign = new SceneMaterial
        {
            Name = "neón",
            Tint = Vector3.One,
            RoughnessScale = 0.35f,
            Emissive = new Vector3(1f, 1f, 1f),
            EmissiveStrength = SignGlow
        };

        var hydrant = new SceneMaterial
        {
            Name = "hidrante pintado",
            Tint = new Vector3(0.58f, 0.13f, 0.075f),
            RoughnessScale = 0.58f
        };

        // Vidrieras de local: vidrio con luz adentro. El vidrio de la escena es OPACO (no hay pase de
        // transparencias), así que una vidriera "vacía" sería un espejo negro; lo que la hace leer como
        // un negocio abierto a la noche es la emisión cálida detrás del marco. Dos temperaturas —cálida
        // para la mayoría, fría para los locales de electrónica/bar— evitan que la vereda parezca una
        // hilera de luces clonadas.
        SceneMaterial Shopwindow(string name, Vector3 tint, float glow) => new()
        {
            Name = name,
            Tint = tint,
            // Rugoso y dieléctrico: un vidrio pulido devuelve el cielo nocturno y la vidriera se lee
            // AZUL, no como un local encendido (fue el primer intento). Con la rugosidad alta manda
            // el color propio y la emisión hace el resto. La emisión la toma el shader de la tinta
            // por instancia (`MaterialTint * glow`), no del material.
            RoughnessScale = 0.78f,
            MetallicScale = 0f,
            Emissive = Vector3.One,
            EmissiveStrength = glow
        };
        var shopWarm = Shopwindow("vidriera cálida", new Vector3(1.00f, 0.50f, 0.15f), 0.24f);
        var shopCool = Shopwindow("vidriera fría", new Vector3(0.32f, 0.55f, 0.88f), 0.15f);

        // Marco de local: acero pintado casi negro. El herraje de la calle es gris claro y con la luz
        // cálida se leía del mismo color que el ladrillo, así que las vidrieras no tenían marco.
        var shopFrame = new SceneMaterial
        {
            Name = "marco de local",
            Albedo = concreteAlbedo,
            Normal = concreteNormal,
            Arm = concreteArm,
            Tint = new Vector3(0.045f, 0.048f, 0.056f),
            // Sin metalicidad: con 0,35 el marco devolvía el HDRI cálido y se veía tan claro como el
            // ladrillo, así que las vidrieras parecían no tener marco.
            RoughnessScale = 0.52f,
            MetallicScale = 0f
        };

        // ---- Neón con letras: un material por color (el tubo emite su propio color) ----
        SceneMaterial Neon(string name, Vector3 color) => new()
        {
            Name = name,
            Tint = color,
            RoughnessScale = 0.35f,
            MetallicScale = 0f,
            Emissive = color,
            EmissiveStrength = 0.92f
        };
        var signNeon = new[]
        {
            Neon("neón magenta", SignColors[0]),
            Neon("neón cian", SignColors[1]),
            Neon("neón ámbar", SignColors[2])
        };
        // Paredes de los locales abiertos: el mismo hormigón como revoque, teñido y con emisión
        // propia. Es la luz que sale de la vidriera y contra la que se recortan estantes y mercadería.
        var shopInteriorWarm = Room("interior de local cálido", new Vector3(0.92f, 0.62f, 0.38f), 0.30f);
        var shopInteriorCool = Room("interior de local frío", new Vector3(0.62f, 0.64f, 0.70f), 0.26f);
        // Laterales y techo del local: más oscuros y con poca emisión. Antes emitían igual que el
        // fondo y, mirada la vidriera de costado, todo el hueco era un panel liso de luz.
        var shopSideWarm = Room("lateral de local cálido", new Vector3(0.50f, 0.38f, 0.28f), 0.14f);
        var shopSideCool = Room("lateral de local frío", new Vector3(0.38f, 0.41f, 0.47f), 0.13f);
        var shopFloor = Room("piso de local", new Vector3(0.36f, 0.30f, 0.25f), 0.16f);

        // Mercadería, telas y acentos de habitación: cinco tintas sobre el hormigón (mismo juego de
        // texturas que la vereda, así que no gastan ranuras nuevas del atlas). Emiten apenas para
        // leerse adentro de locales y piezas, donde no hay luces puntuales propias.
        SceneMaterial Good(string name, Vector3 tint, float glow) => new()
        {
            Name = name,
            Albedo = concreteAlbedo,
            Normal = concreteNormal,
            Arm = concreteArm,
            Tint = tint,
            NormalStrength = 0.45f,
            RoughnessScale = 0.90f,
            MetallicScale = 0f,
            Emissive = tint,
            EmissiveStrength = glow
        };
        var goods = new[]
        {
            Good("mercadería crema", new Vector3(0.80f, 0.72f, 0.56f), 0.16f),
            Good("mercadería roja", new Vector3(0.62f, 0.15f, 0.12f), 0.14f),
            Good("mercadería azul", new Vector3(0.17f, 0.32f, 0.54f), 0.14f),
            Good("mercadería verde", new Vector3(0.20f, 0.40f, 0.22f), 0.14f),
            Good("mercadería ocre", new Vector3(0.68f, 0.46f, 0.16f), 0.15f)
        };
        var roomFloor = Room("piso de habitación", new Vector3(0.38f, 0.26f, 0.17f), 0.14f);

        // ---- Interiores de ventana (ver NeonFacade.InteriorBuilder) ----
        // Cortina: tela mate con el grano y el relieve suave del yeso (mismo set de texturas que
        // ya está en el atlas). La tinta del material compensa el gris de la textura: el color de
        // cada cortina lo pone la instancia. Antes era un color plano y parecía un rectángulo.
        var curtain = new SceneMaterial
        {
            Name = "cortina",
            Albedo = plasterAlbedo,
            Normal = plasterNormal,
            Arm = plasterArm,
            Tint = new Vector3(1.85f, 1.80f, 1.65f),
            RoughnessScale = 0.95f,
            NormalStrength = 0.75f,
            MetallicScale = 0f,
            Emissive = Vector3.One,
            EmissiveStrength = 1f
        };
        // Paredes de habitación: el mismo hormigón de la vereda como revoque, teñido y con emisión
        // propia (la luz de la habitación sale de la pared: no hay luces puntuales adentro).
        SceneMaterial Room(string name, Vector3 tint, float glow) => new()
        {
            Name = name,
            Albedo = concreteAlbedo,
            Normal = concreteNormal,
            Arm = concreteArm,
            Tint = tint,
            NormalStrength = 0.55f,
            RoughnessScale = 0.90f,
            MetallicScale = 0f,
            Emissive = tint,
            EmissiveStrength = glow
        };
        var roomWarm = Room("habitación cálida", new Vector3(0.95f, 0.62f, 0.34f), 0.44f);
        var roomCool = Room("habitación fría", new Vector3(0.52f, 0.64f, 0.88f), 0.32f);
        var roomTv = Room("habitación con TV", new Vector3(0.42f, 0.55f, 0.85f), 0.24f);
        var roomFurniture = new SceneMaterial
        {
            Name = "muebles",
            Albedo = concreteAlbedo,
            Normal = concreteNormal,
            Arm = concreteArm,
            Tint = new Vector3(0.22f, 0.18f, 0.14f),
            NormalStrength = 0.5f,
            RoughnessScale = 0.88f,
            MetallicScale = 0f
        };
        var roomLamp = new SceneMaterial
        {
            Name = "lámpara de habitación",
            Tint = new Vector3(1.00f, 0.88f, 0.66f),
            RoughnessScale = 0.4f,
            MetallicScale = 0f,
            Emissive = new Vector3(1.00f, 0.88f, 0.66f),
            EmissiveStrength = 2.2f
        };
        var tvScreen = new SceneMaterial
        {
            Name = "pantalla de TV",
            Tint = new Vector3(0.42f, 0.60f, 1.00f),
            RoughnessScale = 0.3f,
            MetallicScale = 0f,
            Emissive = new Vector3(0.42f, 0.60f, 1.00f),
            EmissiveStrength = 1.6f
        };

        return new MaterialSet(
            asphalt, cement, metal,
            brick1, brick2, brick3, massBrick, new[] { brick1, brick2, brick3 },
            buildingWalls.ToArray(),
            recess, glass, wood, fabric, sign, hydrant, shopWarm, shopCool, shopFrame,
            shopInteriorWarm, shopInteriorCool, shopSideWarm, shopSideCool, shopFloor, roomFloor, goods,
            signNeon, curtain, roomWarm, roomCool, roomTv, roomFurniture, roomLamp, tvScreen);
    }

    // =========================================================================================
    // Calle: calzada, veredas y el detalle que la hace una calle y no un plano
    // =========================================================================================

    /// <summary>
    /// Acumuladores del armado. La calle se arma entera en una pasada y después se convierte en
    /// mallas: pasar catorce listas por parámetro es cómo se termina con una escena que nadie puede
    /// leer.
    /// </summary>
    private sealed class StreetBuilder
    {
        internal readonly List<SceneVertex> Road = new();
        internal readonly List<SceneVertex> Walk = new();
        internal readonly List<SceneVertex> Metal = new();
        internal readonly List<SceneVertex> SidewalkSeams = new();
        internal readonly List<SceneVertex> Furniture = new();
        internal readonly List<SceneVertex> ShopAwnings = new();
        internal readonly List<SceneVertex> Hydrants = new();

        // ---- Locales ----
        internal readonly List<SceneVertex> ShopBrick = new();      // pilastras y dinteles de ladrillo
        internal readonly List<SceneVertex> ShopFrame = new();      // marcos de acero de las vidrieras
        internal readonly List<SceneVertex> ShopWood = new();       // zócalos y hojas de puerta
        internal readonly List<SceneVertex> ShopGlassWarm = new();  // puertas y portales encendidos
        internal readonly List<SceneVertex> ShopGlassCool = new();
        internal readonly List<SceneVertex> ShopInteriorWarm = new(); // paredes de locales abiertos (cálidos)
        internal readonly List<SceneVertex> ShopInteriorCool = new();
        internal readonly List<SceneVertex> ShopSideWarm = new();   // laterales y techo de locales (cálidos)
        internal readonly List<SceneVertex> ShopSideCool = new();
        internal readonly List<SceneVertex> ShopFloor = new();      // piso de los locales
        /// <summary>Mercadería y telas por color (ver MaterialSet.Goods): 5 listas.</summary>
        internal readonly List<SceneVertex>[] Goods = { new(), new(), new(), new(), new() };
        internal readonly List<SceneVertex> FacadeBase = new();     // zócalo que cierra el pie de fachada

        /// <summary>Tres tintas de ladrillo (0-2) y los cantos de los vanos (3).</summary>
        internal readonly List<SceneVertex>[] Walls = { new(), new(), new(), new() };

        internal readonly List<SceneInstance> Signs = new();
        internal readonly List<SceneInstance> SignsVertical = new();
        /// <summary>Bombillas de las guirnaldas: instancias de una malla chica, material emisivo.</summary>
        internal readonly List<SceneInstance> Bulbs = new();
        /// <summary>Letras de neón (tubos) por color: magenta, cian y ámbar. Geometría de mundo.</summary>
        internal readonly List<SceneVertex>[] SignNeon = { new(), new(), new() };
        /// <summary>Halos de faroles y carteles (ver KindHalo): se suman a los de las luminarias.</summary>
        internal readonly List<SceneInstance> Halos = new();
        // El CUERPO del cartel (el marco oscuro que lo sostiene): el panel de neón va montado adentro.
        internal readonly List<SceneInstance> SignBodies = new();
        internal readonly List<SceneInstance> SignBodiesVertical = new();

        /// <summary>
        /// Camino de emergencia cuando el kit de fachadas no está: los frentes PLANOS de ladrillo que
        /// cierran las manzanas. Acá y no en <c>Walls</c> por el material: lleva el ladrillo CLARO
        /// (se ve de frente, es la superficie que se mira), mientras que <c>Walls[3]</c> es la masa
        /// oscura de medianiles, fondos y azoteas que va detrás.
        /// </summary>
        internal readonly List<SceneVertex> FlatFronts = new();
    }

    private static void BuildRoadSurface(StreetBuilder street)
    {
        // Calzada: un solo quad con la UV ya escalada (4 m por baldosa).
        AddQuad(street.Road,
            new Vector3(-RoadHalfWidth, 0f, StreetStart), new Vector3(RoadHalfWidth, 0f, StreetStart),
            new Vector3(RoadHalfWidth, 0f, StreetStart + StreetLength), new Vector3(-RoadHalfWidth, 0f, StreetStart + StreetLength),
            Vector3.UnitY, AsphaltRepeat);

        foreach (float side in new[] { -1f, 1f })
        {
            float inner = side * RoadHalfWidth;
            float outer = side * (RoadHalfWidth + SidewalkWidth);

            // Vereda CONTINUA: sin sendas peatonales no hay aberturas de cordón ni rampas. Las
            // rampas eran dos losas inclinadas que, vistas desde la cámara, devolvían otra luz que
            // el hormigón de al lado y se leían como un polígono gris pegado sobre la vereda.
            AddSidewalkSection(street, side, StreetStart, StreetStart + StreetLength);

            // Juntas finas entre paños de hormigón: a ras de vereda y regulares en metros.
            for (float z = StreetStart + 3f; z < StreetStart + StreetLength - 2f; z += 3f)
            {
                AddQuad(street.SidewalkSeams,
                    new Vector3(inner, KerbHeight + 0.002f, z), new Vector3(outer, KerbHeight + 0.002f, z),
                    new Vector3(outer, KerbHeight + 0.002f, z + 0.018f), new Vector3(inner, KerbHeight + 0.002f, z + 0.018f),
                    Vector3.UnitY, ConcreteRepeat);
            }
        }

        // Sin pintura de calle: las franjas del paso peatonal y la línea de eje eran quads planos
        // que, sin desgaste ni relieve, se leían como cinta blanca pegada sobre el asfalto. La
        // calzada queda desnuda y la escala la dan el cordón, las bocas de tormenta y los autos.
    }

    private static void AddSidewalkSection(StreetBuilder street, float side, float start, float end)
    {
        float inner = side * RoadHalfWidth;
        float outer = side * (RoadHalfWidth + SidewalkWidth);
        AddQuad(street.Walk, new Vector3(inner, KerbHeight, start), new Vector3(outer, KerbHeight, start),
            new Vector3(outer, KerbHeight, end), new Vector3(inner, KerbHeight, end), Vector3.UnitY, ConcreteRepeat);
        AddQuad(street.Walk, new Vector3(inner, 0f, start), new Vector3(inner, 0f, end),
            new Vector3(inner, KerbHeight, end), new Vector3(inner, KerbHeight, start),
            new Vector3(-side, 0f, 0f), ConcreteRepeat);
    }

    /// <summary>
    /// El detalle que hace que la calle sea una calle: bocas de tormenta contra el cordón, tapas de
    /// inspección y bolardos. Todo geometría propia (una malla por material) y ningún asset nuevo.
    /// </summary>
    private static void BuildGroundDetail(StreetBuilder street, Random rng)
    {
        for (float z = StreetStart + 4f; z < StreetStart + StreetLength - 4f; z += 27f)
        {
            foreach (float side in new[] { -1f, 1f })
            {
                // Boca de tormenta: una reja hundida contra el cordón (y el hueco que se ve debajo).
                float x = side * (RoadHalfWidth - 0.42f);
                AddQuad(street.SidewalkSeams,
                    new Vector3(x - 0.34f, 0.002f, z - 0.60f), new Vector3(x + 0.34f, 0.002f, z - 0.60f),
                    new Vector3(x + 0.34f, 0.002f, z + 0.60f), new Vector3(x - 0.34f, 0.002f, z + 0.60f), Vector3.UnitY);
                for (int bar = 0; bar < 5; bar++)
                {
                    float bz = z - 0.44f + bar * 0.22f;
                    AddSlab(street.Metal,
                        new Vector3(x - 0.30f, 0.002f, bz - 0.035f), new Vector3(x + 0.30f, 0.008f, bz + 0.035f), FittingRepeat);
                }
            }
        }

        // Tapas de inspección sobre la calzada.
        for (float z = StreetStart + 12f; z < StreetStart + StreetLength - 10f; z += 31f)
        {
            float x = (float)(rng.NextDouble() * 6.0 - 3.0);
            // Ninguna tapa en el tramo 21,2–28,0: una caía justo en el medio del paso peatonal y se
            // leía como un cuadrado gris pegado sobre las franjas. La tirada de x se hace igual
            // para no correr el resto del RNG.
            if (z > 21.2f && z < 28.0f) continue;
            AddSlab(street.Metal,
                new Vector3(x - 0.42f, 0.004f, z - 0.42f), new Vector3(x + 0.42f, 0.026f, z + 0.42f), FittingRepeat);
        }

        // Bolardos contra el cordón: marcan la vereda y dan ritmo vertical en primer plano. Solo en el
        // tramo que recorre la cámara, que es donde se ven.
        for (float z = HeroCarZ - 16f; z < HeroCarZ + 52f; z += 4.4f)
        {
            if (MathF.Abs(z - (HeroCarZ + 18f)) < 1.8f || MathF.Abs(z - (HeroCarZ + 52f)) < 1.8f) continue;
            foreach (float side in new[] { -1f, 1f })
            {
                float x = side * (RoadHalfWidth + 0.55f);
                AddTube(street.Metal, new Vector3(x, KerbHeight, z), new Vector3(x, KerbHeight + 0.78f, z), 0.075f);
                AddTube(street.Metal, new Vector3(x, KerbHeight + 0.74f, z), new Vector3(x, KerbHeight + 0.90f, z), 0.055f);
            }
        }

        // Rejillas de las que sube el vapor (ver SteamInstances): una tapa oscura en la calzada.
        foreach (var vent in SteamSources)
        {
            // Marco oscuro de hierro y duelas apenas más claras: se lee como rejilla de calle y no
            // como una placa clara apoyada en el asfalto.
            AddSlab(street.ShopFrame,
                new Vector3(vent.X - 0.42f, 0.003f, vent.Z - 0.42f), new Vector3(vent.X + 0.42f, 0.016f, vent.Z + 0.42f), FittingRepeat);
            for (float dz = -0.32f; dz <= 0.321f; dz += 0.08f)
            {
                AddSlab(street.Metal,
                    new Vector3(vent.X - 0.36f, 0.016f, vent.Z + dz - 0.016f), new Vector3(vent.X + 0.36f, 0.024f, vent.Z + dz + 0.016f), FittingRepeat);
            }
        }
    }

    /// <summary>Elementos urbanos deterministas para vestir las fachadas y las veredas del recorrido.</summary>
    private static void BuildUrbanDetails(StreetBuilder street, IReadOnlyList<NeonFacade.FacadeRow> rows)
    {
        var rng = new Random(20261028);
        foreach (var row in rows)
        {
            if (row.Z1 < HeroCarZ - 12f || row.Z0 > HeroCarZ + 70f) continue;

            // Los gabinetes van junto al medianil, fuera del paso del local.
            float serviceZ = row.Z0 + 0.62f;
            float serviceX = row.Side * (FacadeOffset - 0.30f);
            // Contra el medianil y chico: pegado a la vidriera y en tamaño grande tapaba el local
            // entero y se leía como un pilar sin terminar.
            AddBox(street.Furniture, new Vector3(serviceX, KerbHeight + 0.46f, serviceZ),
                new Vector3(0.14f, 0.46f, 0.22f), FittingRepeat);
            AddTube(street.Furniture, new Vector3(serviceX, KerbHeight + 0.92f, serviceZ),
                new Vector3(serviceX, KerbHeight + 2.4f, serviceZ), 0.032f);

            // Los toldos NO se cuelgan por edificio: van por local y los arma BuildShopfronts. Un toldo
            // sobre una ventana de departamento era justamente el negocio sin puerta que se veía.
        }

        // Hidrantes de varias secciones y bocas laterales, junto al cordón.
        foreach (var point in HydrantPoints)
        {
            var basePoint = new Vector3(point.Side * (RoadHalfWidth + 0.42f), KerbHeight, point.Z);
            AddRoundTube(street.Hydrants, basePoint, basePoint + Vector3.UnitY * 0.78f, 0.12f, 12);
            AddRoundTube(street.Hydrants, basePoint + Vector3.UnitY * 0.72f, basePoint + Vector3.UnitY * 0.86f, 0.16f, 12);
            AddRoundTube(street.Hydrants, basePoint + Vector3.UnitY * 0.50f - Vector3.UnitZ * 0.22f,
                basePoint + Vector3.UnitY * 0.50f + Vector3.UnitZ * 0.22f, 0.075f, 10);
        }

    }

    /// <summary>
    /// Equipos de aire acondicionado de fachada. Las posiciones las anota el generador de fachadas
    /// (ver <see cref="NeonFacade.AirConSpot"/>): caen siempre en un paño de pared libre al costado
    /// de una ventana, a la altura del vidrio, nunca encima del marco ni tapando el hueco.
    /// </summary>
    private static void BuildAirConditioners(StreetBuilder street, IReadOnlyList<NeonFacade.AirConSpot> spots)
    {
        const float halfDepth = 0.17f, halfHeight = 0.21f, halfWidth = 0.36f;
        foreach (var spot in spots)
        {
            if (spot.Z < HeroCarZ - 12f || spot.Z > HeroCarZ + 70f) continue;
            float side = spot.Side;
            float cx = side * (FacadeOffset - halfDepth);
            float frontX = side * (FacadeOffset - halfDepth * 2f - 0.012f);
            float armY = spot.Y - halfHeight - 0.02f;
            AddBox(street.Furniture, new Vector3(cx, spot.Y, spot.Z), new Vector3(halfDepth, halfHeight, halfWidth), FittingRepeat);
            // Rejilla frontal: cuatro barritas horizontales en la cara que mira a la calle.
            for (int slat = 0; slat < 4; slat++)
            {
                float sy = spot.Y - 0.13f + slat * 0.085f;
                AddTube(street.Metal, new Vector3(frontX, sy, spot.Z - halfWidth + 0.07f),
                    new Vector3(frontX, sy, spot.Z + halfWidth - 0.07f), 0.010f);
            }
            // Ménsulas: dos apoyos horizontales bajo el equipo, contra la pared.
            foreach (float dz in new[] { -0.24f, 0.24f })
            {
                AddTube(street.Furniture, new Vector3(side * (FacadeOffset - halfDepth * 2f), armY, spot.Z + dz),
                    new Vector3(side * FacadeOffset, armY, spot.Z + dz), 0.022f);
            }
        }
    }

    // =========================================================================================
    // Azoteas y aire: lo que se lee en los planos altos y en la silueta contra el cielo
    // =========================================================================================

    /// <summary>
    /// Viste las azoteas del tramo que recorre la cámara: caseta de escalera, tanque de agua sobre
    /// patas, antenas, respiraderos y equipos de aire. No es decorado suelto: son las formas que
    /// hacen que la línea del techo deje de ser un antepecho repetido y pase a leerse como una
    /// cuadra habitada. Todo va a las mallas que ya existen (masa oscura y herrajes), así que no
    /// agrega ni un draw call.
    /// </summary>
    private static void BuildRooftops(StreetBuilder street, IReadOnlyList<NeonFacade.FacadeRow> rows)
    {
        var rng = new Random(20261103);

        foreach (var row in rows)
        {
            if (row.Z1 < HeroCarZ - 16f || row.Z0 > HeroCarZ + 118f) continue;

            float face = row.Side * FacadeOffset;
            float roof = row.Height + 0.06f;           // sobre la losa de alquitrán, no dentro
            float zMin = row.Z0 + 1.3f;
            float zMax = row.Z1 - 1.3f;
            if (zMax - zMin < 2f) continue;

            // Caseta de escalera: una masa al fondo que corta la línea del techo.
            if (rng.NextDouble() < 0.52)
            {
                float cz = zMin + 1.2f + (float)rng.NextDouble() * MathF.Max(0.4f, zMax - zMin - 2.4f);
                float cx = face + row.Side * (row.Depth - 3.1f);
                AddBox(street.Walls[3], new Vector3(cx, roof + 1.05f, cz),
                    new Vector3(1.25f, 1.05f, 1.45f), BrickRepeat);
            }

            // Tanque de agua: el remate más neoyorquino de la silueta. Solo en edificios altos.
            if (row.Floors >= 4 && rng.NextDouble() < 0.5)
            {
                float radius = 0.85f + (float)rng.NextDouble() * 0.30f;
                float tx = face + row.Side * (2.2f + radius + (float)rng.NextDouble() * 1.2f);
                float tz = zMin + 1.2f + (float)rng.NextDouble() * MathF.Max(0.4f, zMax - zMin - 2.4f);
                AddWaterTank(street, new Vector3(tx, roof, tz), radius, 2.4f + (float)rng.NextDouble() * 0.5f);
            }

            // Antenas: tres travesaños y un mástil, apenas más finos que un poste.
            int antennas = rng.Next(0, 3);
            for (int i = 0; i < antennas; i++)
            {
                float ax = face + row.Side * (1.8f + (float)rng.NextDouble() * MathF.Max(0.5f, row.Depth - 3.6f));
                float az = zMin + (float)rng.NextDouble() * (zMax - zMin);
                float height = 1.4f + (float)rng.NextDouble() * 2.6f;
                var foot = new Vector3(ax, roof, az);
                AddTube(street.Metal, foot, foot + Vector3.UnitY * height, 0.024f);
                for (int bar = 0; bar < 3; bar++)
                {
                    float y = roof + height * (0.62f + bar * 0.12f);
                    AddTube(street.Metal, new Vector3(ax - 0.30f, y, az), new Vector3(ax + 0.30f, y, az), 0.012f);
                }
            }

            // Respiraderos: caño con sombrerete, el detalle que se ve desde el plano alto.
            if (rng.NextDouble() < 0.55)
            {
                float vx = face + row.Side * (2f + (float)rng.NextDouble() * MathF.Max(0.5f, row.Depth - 4f));
                float vz = zMin + (float)rng.NextDouble() * (zMax - zMin);
                var foot = new Vector3(vx, roof, vz);
                AddRoundTube(street.Metal, foot, foot + Vector3.UnitY * 0.70f, 0.14f, 8);
                AddRoundTube(street.Metal, foot + Vector3.UnitY * 0.70f, foot + Vector3.UnitY * 0.80f, 0.19f, 8);
            }

            // Equipo de aire acondicionado de azotea.
            if (rng.NextDouble() < 0.42)
            {
                float ux = face + row.Side * (2.4f + (float)rng.NextDouble() * MathF.Max(0.5f, row.Depth - 4.8f));
                float uz = zMin + (float)rng.NextDouble() * (zMax - zMin);
                AddBox(street.Metal, new Vector3(ux, roof + 0.30f, uz),
                    new Vector3(0.50f, 0.30f, 0.68f), FittingRepeat);
            }

            // Chimenea de ladrillo con corona: silueta extra en los techos altos.
            if (row.Floors >= 4 && rng.NextDouble() < 0.45)
            {
                float chz = zMin + 0.8f + (float)rng.NextDouble() * MathF.Max(0.4f, zMax - zMin - 1.6f);
                float chx = face + row.Side * (2.6f + (float)rng.NextDouble() * MathF.Max(0.5f, row.Depth - 5.5f));
                AddBox(street.ShopBrick, new Vector3(chx, roof + 0.85f, chz),
                    new Vector3(0.42f, 0.85f, 0.42f), BrickRepeat);
                AddSlab(street.ShopBrick,
                    new Vector3(chx - 0.52f, roof + 1.70f, chz - 0.52f),
                    new Vector3(chx + 0.52f, roof + 1.86f, chz + 0.52f), BrickRepeat);
            }
        }
    }

    /// <summary>Tanque de madera sobre cuatro patas, con zunchos y tapa cónica.</summary>
    private static void AddWaterTank(StreetBuilder street, Vector3 anchor, float radius, float height)
    {
        float legHeight = height * 0.34f;
        float bodyHeight = height * 0.55f;
        float inset = radius * 0.62f;
        var feet = new[]
        {
            new Vector3(-inset, 0f, -inset), new Vector3(inset, 0f, -inset),
            new Vector3(-inset, 0f, inset), new Vector3(inset, 0f, inset)
        };

        foreach (var foot in feet)
        {
            AddTube(street.Metal, anchor + foot, anchor + foot + Vector3.UnitY * legHeight, 0.055f);
        }
        // Arriostramiento en las dos caras que dan a la calle.
        AddTube(street.Metal, anchor + feet[0] + Vector3.UnitY * 0.10f,
            anchor + feet[1] + Vector3.UnitY * (legHeight * 0.78f), 0.024f);
        AddTube(street.Metal, anchor + feet[2] + Vector3.UnitY * (legHeight * 0.78f),
            anchor + feet[3] + Vector3.UnitY * 0.10f, 0.024f);

        var bodyBase = anchor + Vector3.UnitY * legHeight;
        AddRoundTube(street.ShopWood, bodyBase, bodyBase + Vector3.UnitY * bodyHeight, radius, 14);
        for (int band = 0; band < 2; band++)
        {
            float y = bodyHeight * (0.28f + band * 0.44f);
            AddRoundTube(street.Metal, bodyBase + Vector3.UnitY * y,
                bodyBase + Vector3.UnitY * (y + 0.06f), radius + 0.022f, 14);
        }
        AddCone(street.Metal, bodyBase + Vector3.UnitY * bodyHeight, radius + 0.045f, 0.30f, 14);

        // Caño de venteo pegado al tanque, para que la silueta no sea un cilindro solo.
        var vent = anchor + new Vector3(radius * 0.55f, 0f, -radius * 0.55f);
        AddTube(street.Metal, vent, vent + Vector3.UnitY * (legHeight + bodyHeight + 0.55f), 0.034f);
    }

    /// <summary>Cono de caras triangulares (tapa del tanque): no hay primitiva de cono en el set.</summary>
    private static void AddCone(List<SceneVertex> vertices, Vector3 baseCenter, float radius, float height, int segments)
    {
        var apex = baseCenter + Vector3.UnitY * height;
        for (int i = 0; i < segments; i++)
        {
            float a = MathF.Tau * i / segments;
            float b = MathF.Tau * (i + 1) / segments;
            var p0 = baseCenter + new Vector3(MathF.Cos(a) * radius, 0f, MathF.Sin(a) * radius);
            var p1 = baseCenter + new Vector3(MathF.Cos(b) * radius, 0f, MathF.Sin(b) * radius);
            var normal = Vector3.Normalize(Vector3.Cross(apex - p0, p1 - p0));
            vertices.Add(new SceneVertex(p0, normal));
            vertices.Add(new SceneVertex(p1, normal));
            vertices.Add(new SceneVertex(apex, normal));
        }
    }

    /// <summary>
    /// Cables cruzando la calle con guirnaldas de bombillas cálidas. Son el gesto más barato de
    /// inmersión que le faltaba al diorama: una calle nocturna no es solo fachadas iluminadas, es
    /// también el cableado aéreo y la luz que cuelga por encima de la cabeza. La catenaria es una
    /// parábola (no una recta) y las bombillas van instanciadas en una sola malla.
    /// </summary>
    private static void BuildOverheadWires(StreetBuilder street)
    {
        var spans = new (float Z, float LeftY, float RightY, bool Lights)[]
        {
            (10f, 7.10f, 6.85f, true),
            (16f, 6.90f, 7.20f, false),
            (27f, 7.25f, 6.95f, true),
            (51f, 6.85f, 7.15f, true),
            (57f, 7.15f, 6.80f, false),
            (70f, 6.95f, 7.20f, true)
        };

        const int segments = 12;
        const float sag = 0.50f;

        foreach (var span in spans)
        {
            var left = new Vector3(-(FacadeOffset - 0.10f), span.LeftY, span.Z);
            var right = new Vector3(FacadeOffset - 0.10f, span.RightY, span.Z);

            var previous = left;
            for (int i = 1; i <= segments; i++)
            {
                float t = i / (float)segments;
                var point = Vector3.Lerp(left, right, t);
                point.Y -= sag * 4f * t * (1f - t);
                AddTube(street.Metal, previous, point, 0.017f);
                previous = point;
            }

            // Placas de anclaje contra las dos fachadas. El centro va MEDIO ESPESOR hacia la pared
            // respecto del extremo del cable, así la placa apoya en el ladrillo y no queda flotando.
            AddBox(street.Metal, left - new Vector3(0.05f, 0f, 0f), new Vector3(0.05f, 0.15f, 0.09f), FittingRepeat);
            AddBox(street.Metal, right + new Vector3(0.05f, 0f, 0f), new Vector3(0.05f, 0.15f, 0.09f), FittingRepeat);

            if (!span.Lights) continue;

            float length = Vector3.Distance(left, right);
            int bulbs = Math.Max(3, (int)(length * 0.82f / 0.62f));
            for (int i = 0; i <= bulbs; i++)
            {
                float t = 0.09f + 0.82f * i / bulbs;
                var point = Vector3.Lerp(left, right, t);
                point.Y -= sag * 4f * t * (1f - t) + 0.085f;
                street.Bulbs.Add(Tinted(
                    Placed(point, 0f, 1f),
                    new Vector3(1.00f, 0.66f, 0.34f), roughness: 0.35f, glow: 1.35f));
            }
        }
    }

    /// <summary>Bombilla: un cilindro corto de seis caras; a la distancia de la calle se lee redonda.</summary>
    private static SceneVertex[] BulbVertices()
    {
        var vertices = new List<SceneVertex>(36);
        AddRoundTube(vertices, new Vector3(0f, -0.045f, 0f), new Vector3(0f, 0.045f, 0f), 0.038f, 6);
        return vertices.ToArray();
    }

    private static void AddRoundTube(List<SceneVertex> vertices, Vector3 from, Vector3 to, float radius, int segments)
    {
        Vector3 axis = to - from;
        if (axis.LengthSquared() < 1e-9f) return;
        axis = Vector3.Normalize(axis);
        Vector3 helper = MathF.Abs(axis.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY;
        Vector3 u = Vector3.Normalize(Vector3.Cross(axis, helper));
        Vector3 v = Vector3.Normalize(Vector3.Cross(axis, u));
        for (int i = 0; i < segments; i++)
        {
            float a = MathF.Tau * i / segments, b = MathF.Tau * (i + 1) / segments;
            Vector3 na = u * MathF.Cos(a) + v * MathF.Sin(a);
            Vector3 nb = u * MathF.Cos(b) + v * MathF.Sin(b);
            AddQuad(vertices, from + na * radius, to + na * radius, to + nb * radius, from + nb * radius,
                Vector3.Normalize(na + nb), FittingRepeat);
        }
    }

    // =========================================================================================
    // Edificios: el reparto de la cuadra y la masa de cada manzana
    // =========================================================================================

    /// <summary>
    /// Reparte los edificios a lo largo de la cuadra. Son CONTIGUOS (medianiles compartidos, como una
    /// manzana de verdad) y el ancho va en MÚLTIPLOS de la celda del kit de fachada: así las paredes
    /// de dos vecinos se tocan y no queda una franja sin pared al final de cada edificio.
    /// </summary>
    private static List<NeonFacade.FacadeRow> LayoutBuildings(Random rng)
    {
        var rows = new List<NeonFacade.FacadeRow>(42);
        const float Cell = NeonFacade.Cell;
        float end = StreetStart + StreetLength - 2f;
        float start = StreetStart + 2f;

        // Cada VEREDA se reparte por separado: anchos, altos y cortes no coinciden de un lado al
        // otro, así las medianeras no quedan enfrentadas y la calle deja de verse simétrica.
        foreach (float side in new[] { -1f, 1f })
        {
            for (float z = start; z + Cell <= end;)
            {
                double widthRoll = rng.NextDouble();
                int columns = widthRoll < 0.20 ? 2 : widthRoll < 0.55 ? 3 : widthRoll < 0.82 ? 4 : 5;
                if (z + columns * Cell > end) columns = (int)((end - z) / Cell);
                if (columns < 1) break;
                float width = columns * Cell;

                double heightRoll = rng.NextDouble();
                int floors = heightRoll < 0.14 ? 2 : heightRoll < 0.34 ? 3 : heightRoll < 0.58 ? 4
                           : heightRoll < 0.80 ? 5 : heightRoll < 0.93 ? 6 : 7;
                // Fondo uniforme: con fondos distintos, el edificio más retrasado dejaba al descubierto
                // la medianera entera del vecino, que de noche se leía como un bloque negro enorme.
                float depth = BuildingDepth;

                rows.Add(new NeonFacade.FacadeRow(side, z, z + width, floors, depth));
                z += width;
            }
        }

        return rows;
    }

    /// <summary>Hash determinista 0..1: variaciones de arquitectura sin tocar el RNG del armado.</summary>
    private static float Hash01(float value)
    {
        float x = MathF.Sin(value * 12.9898f) * 43758.5453f;
        return x - MathF.Floor(x);
    }

    /// <summary>
    /// Remates que rompen la pared lisa: pilastras de ladrillo en las medianeras de cada edificio y
    /// bandas de piso (cornisas finas) en algunos. Son lo que separa un edificio del vecino y lo que
    /// evita que la fachada se lea como una única cuadrícula de 3 × 3 m.
    /// </summary>
    private static void BuildFacadeTrims(StreetBuilder street, IReadOnlyList<NeonFacade.FacadeRow> rows)
    {
        foreach (var row in rows)
        {
            float side = row.Side;
            float face = side * FacadeOffset;
            float variant = Hash01(row.Z0 * 0.37f + side * 1.7f + row.Floors * 0.71f);
            float variant2 = Hash01(row.Z0 * 0.19f + side * 3.1f + row.Depth * 0.43f);

            // Pilastras en los dos bordes: 0,48 m de ancho y 0,16 m de vuelo.
            foreach (float edge in new[] { row.Z0 + 0.24f, row.Z1 - 0.24f })
            {
                AddSpan(street.FacadeBase, face - side * 0.16f, face,
                    KerbHeight, row.Height - 0.02f, edge - 0.24f, edge + 0.24f, BrickRepeat);
            }

            // Bandas de piso: no todas las fachadas las llevan.
            if (variant < 0.62f)
            {
                int step = variant2 < 0.35f ? 2 : 1;
                for (int floor = step; floor < row.Floors; floor += step)
                {
                    float y = floor * NeonFacade.Cell + 0.16f;
                    AddSpan(street.FacadeBase, face - side * 0.10f, face,
                        y - 0.10f, y + 0.08f, row.Z0 + 0.02f, row.Z1 - 0.02f, BrickRepeat);
                }
            }
        }
    }

    /// <summary>
    /// Reparte la PLANTA BAJA de cada edificio. Todo edificio tiene un PORTAL de viviendas; según el
    /// edificio se suman un garaje y/o locales. Antes cada fila con locales se llenaba entera de
    /// vidrieras, así que la calle quedaba sin una sola entrada normal ni un garaje: una calle de
    /// centros comerciales, no una calle. Ahora la mezcla es explícita y la semilla es fija.
    /// </summary>
    private static List<NeonFacade.Shop> LayoutGround(IReadOnlyList<NeonFacade.FacadeRow> rows)
    {
        var rng = new Random(20261029);
        var bays = new List<NeonFacade.Shop>(96);

        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            int columns = Math.Max(1, (int)MathF.Round((row.Z1 - row.Z0) / NeonFacade.Cell));
            if (columns < 2) continue;

            var taken = new bool[columns];

            // Portal: SIEMPRE hay uno. Es la entrada de viviendas del edificio y lo que hace que la
            // planta baja no sea una hilera de vidrieras.
            int portal = rng.Next(columns);
            taken[portal] = true;
            bays.Add(new NeonFacade.Shop(rowIndex, portal, 1, 0, 0, NeonFacade.GroundKind.Portal));

            // Garaje: en frentes anchos y cada tanto. La persiana metálica es una lectura distinta de
            // la vidriera aun de lejos, que es justo lo que faltaba.
            if (columns >= 4 && rng.NextDouble() < 0.30)
            {
                int garage;
                do { garage = rng.Next(columns); } while (taken[garage]);
                taken[garage] = true;
                bays.Add(new NeonFacade.Shop(rowIndex, garage, 1, 0, 0, NeonFacade.GroundKind.Garage));
            }

            // Una de cada cuatro plantas bajas es solo viviendas (portal + ventanas).
            if (rng.NextDouble() < 0.26) continue;

            // Locales en los tramos LIBRES de al menos dos celdas. Los tramos de una sola celda se
            // quedan como ventana del kit: un local de 3 m con puerta no entra.
            int column = 0;
            while (column < columns)
            {
                if (taken[column]) { column++; continue; }
                int run = 0;
                while (column + run < columns && !taken[column + run]) run++;
                if (run < 2) { column++; continue; }

                int width = Math.Min(run, rng.NextDouble() < 0.52 ? 2 : 3);
                int door = rng.Next(width);
                // Dos tercios de los locales con luz cálida: la calle tiene que verse de sodio, con
                // algún local frío suelto (electrónica, farmacia) que rompa la hilera.
                bays.Add(new NeonFacade.Shop(rowIndex, column, width, door, rng.Next(3) == 0 ? 1 : 0));
                column += width;
            }
        }
        return bays;
    }

    // ---- Medidas del local (metros desde el plano del frente del kit) ----
    private const float ShopProud = 0.05f;        // lo que el marco sobresale hacia la vereda
    private const float ShopDepth = 0.30f;         // fondo del marco: cierra el canto del hueco
    private const float ShopRecess = 0.16f;        // dónde queda la vidriera respecto del frente
    private const float ShopBulkhead = 0.66f;      // remate del zócalo bajo la vidriera
    private const float ShopGlassTop = 2.52f;      // dintel: de acá al techo de la celda
    private const float ShopCellTop = NeonFacade.Cell + KerbHeight;

    /// <summary>
    /// Los locales de planta baja: puerta propia, vidriera encendida, marco de metal, pilastras de
    /// ladrillo y cartel. Sin esto la planta baja era una fila de ventanas de departamento con un
    /// toldo colgado encima: el "negocio" no tenía puerta ni vidriera.
    ///
    /// Todo se arma con la MISMA convención de la fachada (celda de 3 m, +Z local hacia la calle),
    /// así el local encaja en las celdas que <see cref="NeonFacade.Build"/> dejó libres. El vidrio es
    /// opaco en este motor (no hay pase de transparencias): la vidriera se lee por su EMISIÓN cálida
    /// y por las siluetas de mercadería delante, no por lo que se ve detrás.
    /// </summary>
    private static void BuildShopfronts(
        StreetBuilder street, IReadOnlyList<NeonFacade.FacadeRow> rows, IReadOnlyList<NeonFacade.Shop> bays)
    {
        var rng = new Random(20261031);

        // Zócalo continuo al pie de TODAS las fachadas: la celda del kit arranca a 0,16 m (la vereda) y
        // el frente de la manzana no tiene cara a esa altura, así que sin este listón se veía una
        // ranura oscura al pie de cada edificio —el hueco por el que se miraba el interior vacío—.
        foreach (var row in rows)
        {
            float face = row.Side * FacadeOffset;
            AddSpan(street.FacadeBase, face - row.Side * 0.05f, face + row.Side * 0.30f,
                0f, KerbHeight, row.Z0, row.Z1, BrickRepeat);
        }

        foreach (var shop in bays)
        {
            var row = rows[shop.Row];
            float side = row.Side;
            float zA = side > 0f
                ? row.Z0 + shop.FirstColumn * NeonFacade.Cell
                : row.Z1 - shop.FirstColumn * NeonFacade.Cell;
            float zB = side > 0f ? zA + shop.Columns * NeonFacade.Cell : zA - shop.Columns * NeonFacade.Cell;
            float zMin = MathF.Min(zA, zB), zMax = MathF.Max(zA, zB);

            float face = side * FacadeOffset;
            float xOut = face - side * ShopProud;               // cara del local
            float xBack = face + side * ShopDepth;              // fondo del marco
            float xGlass = face + side * ShopRecess;            // vidriera
            float zLeft = zMin + 0.14f, zRight = zMax - 0.14f;

            // Pilastras: el medianil del local, de ladrillo, del frente al fondo del marco.
            AddSpan(street.ShopBrick, xOut, xBack, KerbHeight, ShopCellTop, zMin, zLeft, BrickRepeat);
            AddSpan(street.ShopBrick, xOut, xBack, KerbHeight, ShopCellTop, zRight, zMax, BrickRepeat);

            // Portal y garaje tienen su propia puerta, su propio dintel y no llevan cartel de local.
            if (shop.Kind == NeonFacade.GroundKind.Portal)
            {
                BuildPortal(street, side, xOut, xGlass, xBack, zMin, zMax);
                continue;
            }
            if (shop.Kind == NeonFacade.GroundKind.Garage)
            {
                BuildGarage(street, side, xOut, xBack, zMin, zMax);
                continue;
            }

            // Dintel de pared a pared: cierra el frente por encima de la vidriera y es el fondo del
            // cartel. Va en el MISMO ladrillo de la fachada: el marco oscuro de la vidriera termina
            // en el vidrio, y el cartel se monta sobre la franja de ladrillo, como en un local real.
            AddSpan(street.ShopBrick, xOut, xBack, ShopGlassTop, ShopCellTop, zLeft, zRight, BrickRepeat);

            // Divisiones entre celdas del mismo local: tapan el canto de la celda y dan el ritmo de
            // montantes de una vidriera de verdad.
            for (int cell = 1; cell < shop.Columns; cell++)
            {
                float z = zMin + cell * NeonFacade.Cell;
                AddSpan(street.ShopFrame, xOut, xBack, KerbHeight, ShopCellTop, z - 0.07f, z + 0.07f, FittingRepeat);
            }

            // Tipo de local por hash de la celda inicial (no toca el RNG): 0 almacén, 1 ropa,
            // 2 electrónica, 3 panadería.
            uint baySeed = MixSign((uint)(shop.Row * 73856093) ^ (uint)(shop.FirstColumn * 19349663) ^
                                   (uint)(shop.Columns * 83492791) ^ (side > 0f ? 0x9E3779B9u : 0u));
            int kind = (int)(baySeed % 4u);

            // UN solo ambiente por local, continuo detrás de todas las celdas. Antes cada celda era
            // una cajita de 1,4 m con sus propias paredes laterales a la vista y la puerta eran
            // paneles emisivos lisos: se veía como un local a medio construir.
            BuildShopInterior(street, shop.Style, kind, side, xGlass, zLeft, zRight,
                new Random((int)(baySeed & 0x7FFFFFFFu)));

            for (int cell = 0; cell < shop.Columns; cell++)
            {
                float czA = side > 0f
                    ? row.Z0 + (shop.FirstColumn + cell) * NeonFacade.Cell
                    : row.Z1 - (shop.FirstColumn + cell) * NeonFacade.Cell;
                float czB = side > 0f ? czA + NeonFacade.Cell : czA - NeonFacade.Cell;
                float czMin = MathF.Min(czA, czB), czMax = MathF.Max(czA, czB);
                uint cellSeed = MixSign(baySeed ^ (uint)(cell * 2654435761u));
                var cellRng = new Random((int)(cellSeed & 0x7FFFFFFFu));

                if (cell == shop.DoorColumn)
                    BuildShopDoor(street, shop.Style, side, xOut, xGlass, xBack, czMin, czMax, cellRng);
                else
                    BuildShopWindow(street, shop.Style, kind, side, xOut, xGlass, czMin, czMax, cellRng);
            }

            // Cartel del local: paneles de neón sobre el dintel, uno por cada 2,4 m de frente. Reusan
            // el mismo panel de 1,20 × 0,38 m de los carteles grandes, así el local pertenece a la
            // misma calle y no a un kit distinto.
            int color = rng.Next(SignColors.Length);
            var colorVector = SignColors[color];
            float yaw = side > 0f ? -MathF.PI * 0.5f : MathF.PI * 0.5f;
            int panels = Math.Max(1, (int)MathF.Round((zMax - zMin - 0.7f) / 2.4f));
            float span = zMax - zMin - 0.7f;
            float signX = side * (FacadeOffset - 0.10f);
            for (int panel = 0; panel < panels; panel++)
            {
                float z = zMin + 0.35f + span * (panel + 0.5f) / panels;
                var position = new Vector3(signX, 2.86f, z);
                var bodyTint = new Vector3(0.050f, 0.053f, 0.062f) + colorVector * 0.14f;
                street.SignBodies.Add(Tinted(Placed(position, yaw, 1f), bodyTint, roughness: 0.55f, metallic: 0.35f));
                AddSignNeon(street, position, yaw, color, false, (uint)(shop.Row * 131 + shop.FirstColumn * 17 + panel * 7 + 3));
                AddHalo(street.Halos, InFrontOfSign(position), 0.68f, colorVector, 0.20f);
            }
        }
    }

    /// <summary>Una celda de VIDRIERA: zócalo, marco, plataforma de exhibición y mercadería del rubro.</summary>
    private static void BuildShopWindow(
        StreetBuilder street, int style, int kind, float side, float xOut, float xGlass,
        float zMin, float zMax, Random rng)
    {
        float z0 = zMin + 0.09f, z1 = zMax - 0.09f;

        // Zócalo: del frente a la vidriera, cierra el hueco por abajo.
        AddSpan(street.ShopWood, xOut, xGlass, KerbHeight, ShopBulkhead, z0, z1, FittingRepeat);

        // Plataforma de exhibición: tabla de madera detrás del zócalo, a la altura del alféizar.
        // Sostiene la mercadería del primer plano y tapa el canto de la vidriera.
        AddSpan(street.ShopWood, xGlass - side * 0.02f, xGlass + side * 0.48f, ShopBulkhead - 0.05f, ShopBulkhead,
            z0, z1, FittingRepeat);
        AddSpan(street.ShopWood, xGlass, xGlass + side * 0.48f, KerbHeight, ShopBulkhead - 0.05f, z0, z0 + 0.03f, FittingRepeat);
        AddSpan(street.ShopWood, xGlass, xGlass + side * 0.48f, KerbHeight, ShopBulkhead - 0.05f, z1 - 0.03f, z1, FittingRepeat);

        // Marco: travesaño inferior y superior, jambas y dos montantes.
        AddSpan(street.ShopFrame, xGlass - side * 0.04f, xGlass + side * 0.04f,
            ShopBulkhead, ShopBulkhead + 0.07f, z0, z1, FittingRepeat);
        AddSpan(street.ShopFrame, xGlass - side * 0.04f, xGlass + side * 0.04f,
            ShopGlassTop - 0.07f, ShopGlassTop, z0, z1, FittingRepeat);
        foreach (float z in new[] { z0, z1 - 0.07f })
        {
            AddSpan(street.ShopFrame, xGlass - side * 0.04f, xGlass + side * 0.04f,
                ShopBulkhead, ShopGlassTop, z, z + 0.07f, FittingRepeat);
        }
        for (int mullion = 1; mullion <= 2; mullion++)
        {
            float z = z0 + (z1 - z0) * mullion / 3f;
            AddSpan(street.ShopFrame, xGlass - side * 0.05f, xGlass + side * 0.02f,
                ShopBulkhead + 0.07f, ShopGlassTop - 0.07f, z - 0.025f, z + 0.025f, FittingRepeat);
        }

        // Exhibición en la vidriera: piezas del rubro apoyadas en la plataforma.
        DisplayCell(street, kind, side, xGlass, z0 + 0.12f, z1 - 0.12f, rng);
    }

    /// <summary>
    /// Interior completo de un local: un solo ambiente continuo detrás de todas las celdas de la
    /// vidriera, con piso, cielo raso, mostrador, estantería de fondo surtida y adornos propios del
    /// rubro (almacén, ropa, electrónica o panadería). La pared del fondo emite la luz cálida o
    /// fría; todo lo demás se recorta contra ella y da profundidad.
    /// </summary>
    private static void BuildShopInterior(
        StreetBuilder street, int style, int kind, float side, float xGlass,
        float z0, float z1, Random rng)
    {
        float floorY = KerbHeight + 0.06f;
        float ceilY = ShopGlassTop + 0.20f;
        float depth = 2.30f + 0.55f * (float)rng.NextDouble();
        float xBackIn = xGlass + side * depth;
        var interior = (style & 1) == 0 ? street.ShopInteriorWarm : street.ShopInteriorCool;
        var sideMat = (style & 1) == 0 ? street.ShopSideWarm : street.ShopSideCool;
        var glowMat = (style & 1) == 0 ? street.ShopGlassWarm : street.ShopGlassCool;
        float X(float d) => xGlass + side * d;
        float zi0 = z0 + 0.03f, zi1 = z1 - 0.03f;

        // Caja del local: fondo, laterales, techo y piso (las caras miran adentro).
        AddSpan(interior, xBackIn, xBackIn + side * 0.06f, floorY - 0.06f, ceilY, zi0 - 0.03f, zi1 + 0.03f, ConcreteRepeat);
        AddSpan(sideMat, xGlass - side * 0.03f, xBackIn + side * 0.06f, floorY - 0.06f, ceilY, zi0, zi0 + 0.05f, ConcreteRepeat);
        AddSpan(sideMat, xGlass - side * 0.03f, xBackIn + side * 0.06f, floorY - 0.06f, ceilY, zi1 - 0.05f, zi1, ConcreteRepeat);
        AddSpan(sideMat, xGlass - side * 0.03f, xBackIn + side * 0.06f, ceilY - 0.06f, ceilY, zi0, zi1);
        AddSpan(street.ShopFloor, xGlass - side * 0.03f, xBackIn + side * 0.06f, floorY - 0.08f, floorY, zi0, zi1, ConcreteRepeat);

        // Zócalo interior a lo largo de las paredes laterales.
        AddSpan(street.ShopWood, X(0.06f), X(depth - 0.06f), floorY, floorY + 0.10f, zi0 + 0.05f, zi0 + 0.08f, FittingRepeat);
        AddSpan(street.ShopWood, X(0.06f), X(depth - 0.06f), floorY, floorY + 0.10f, zi1 - 0.08f, zi1 - 0.05f, FittingRepeat);

        // Paredes laterales terminadas: friso de madera, cuadro y repisa con mercadería. Se ven de
        // costado por la puerta y las vidrieras de las celdas del extremo; sin esto quedaba a la
        // vista un paño liso de hormigón que parecía pared sin completar.
        foreach (int end in new[] { 0, 1 })
        {
            float zf = end == 0 ? zi0 + 0.05f : zi1 - 0.05f;
            float d = end == 0 ? 1f : -1f;
            // Retorno revestido de madera junto a la entrada: tapa el canto de hormigón que se veía
            // por los vanos laterales de la puerta.
            AddSpan(street.ShopWood, X(0.05f), X(0.38f), floorY, ceilY, zf, zf + d * 0.03f, FittingRepeat);
            AddSpan(street.ShopWood, X(0.10f), X(depth - 0.10f), floorY, floorY + 0.92f, zf, zf + d * 0.03f, FittingRepeat);
            AddSpan(street.ShopFrame, X(0.40f), X(1.08f), floorY + 1.26f, floorY + 1.86f, zf, zf + d * 0.025f, FittingRepeat);
            AddSpan(street.Goods[(kind + end + 2) % 5], X(0.45f), X(1.03f), floorY + 1.31f, floorY + 1.81f, zf + d * 0.025f, zf + d * 0.04f, FittingRepeat);
            AddSpan(street.ShopWood, X(1.40f), X(depth - 0.32f), floorY + 1.40f, floorY + 1.43f, zf, zf + d * 0.16f, FittingRepeat);
            AddSpan(street.Goods[(kind + end + 1) % 5], X(1.50f), X(1.78f), floorY + 1.43f, floorY + 1.66f, zf + d * 0.02f, zf + d * 0.13f, FittingRepeat);
            AddSpan(street.Goods[(kind + end + 3) % 5], X(depth - 0.74f), X(depth - 0.48f), floorY + 1.43f, floorY + 1.60f, zf + d * 0.02f, zf + d * 0.12f, FittingRepeat);
        }

        // Tiras de luz bajo el techo, a lo largo del local.
        foreach (float t in new[] { 0.16f, 0.50f, 0.84f })
        {
            float z = zi0 + (zi1 - zi0) * t;
            AddSpan(glowMat, X(0.28f), X(depth - 0.30f), ceilY - 0.10f, ceilY - 0.06f, z - 0.055f, z + 0.055f);
        }

        // Lámparas colgantes: cordón, pantalla metálica y bombilla cálida.
        int lampCount = Math.Max(2, (int)MathF.Round((zi1 - zi0) / 1.9f));
        float lampX = X(depth * 0.56f);
        for (int i = 0; i < lampCount; i++)
        {
            float z = zi0 + (zi1 - zi0) * (i + 0.5f) / lampCount;
            float y = ceilY - 0.38f - 0.06f * (i % 2);
            AddTube(street.ShopFrame, new Vector3(lampX, ceilY, z), new Vector3(lampX, y, z), 0.010f);
            AddRoundTube(street.ShopFrame, new Vector3(lampX, y - 0.16f, z), new Vector3(lampX, y, z), 0.15f, 10);
            AddRoundTube(street.ShopGlassWarm, new Vector3(lampX, y - 0.17f, z), new Vector3(lampX, y - 0.14f, z), 0.035f, 8);
            street.Bulbs.Add(Tinted(Placed(new Vector3(lampX, y - 0.20f, z), 0f, 1.5f),
                new Vector3(1.00f, 0.70f, 0.40f), roughness: 0.35f, glow: 1.5f));
        }

        // Estantería de fondo: montantes oscuros, tablas de madera y mercadería del rubro.
        float zs0 = zi0 + 0.20f, zs1 = zi1 - 0.20f;
        float shelfFront = depth - 0.44f, shelfBack = depth - 0.05f;
        float[] levels = { floorY + 0.52f, floorY + 0.99f, floorY + 1.46f, floorY + 1.93f };
        int sections = Math.Max(2, (int)MathF.Round((zs1 - zs0) / 1.15f));
        for (int b = 0; b <= sections; b++)
        {
            float z = zs0 + (zs1 - zs0) * b / sections;
            AddSpan(street.ShopFrame, X(shelfFront), X(shelfBack), floorY, ceilY - 0.14f, z - 0.025f, z + 0.025f, FittingRepeat);
        }
        foreach (float ly in levels)
        {
            AddSpan(street.ShopWood, X(shelfFront), X(shelfBack), ly, ly + 0.035f, zs0, zs1, FittingRepeat);
            StockShelf(street, kind, side, xGlass, shelfFront, ly + 0.035f, zs0 + 0.05f, zs1 - 0.05f, rng);
        }

        // Mostrador de madera con tapa oscura, a un costado y a media profundidad.
        bool counterAtLow = rng.Next(2) == 0;
        float counterZ = counterAtLow ? zi0 + 0.85f : zi1 - 0.85f;
        float counterHalf = 0.50f + 0.10f * (float)rng.NextDouble();
        float cf0 = 0.70f, cf1 = 1.12f;
        float counterTop = floorY + 0.92f;
        AddSpan(street.ShopWood, X(cf0), X(cf1), floorY, counterTop, counterZ - counterHalf, counterZ + counterHalf, FittingRepeat);
        AddSpan(street.ShopFrame, X(cf0 - 0.03f), X(cf1 + 0.03f), counterTop, counterTop + 0.05f,
            counterZ - counterHalf - 0.03f, counterZ + counterHalf + 0.03f, FittingRepeat);
        for (int drawer = -1; drawer <= 1; drawer += 2)
        {
            float hz = counterZ + drawer * counterHalf * 0.48f;
            AddSpan(street.ShopFrame, X(cf0 - 0.035f), X(cf0 - 0.015f), counterTop - 0.30f, counterTop - 0.26f,
                hz - 0.09f, hz + 0.09f, FittingRepeat);
        }
        float topY = counterTop + 0.05f;

        switch (kind)
        {
            case 1: // ropa: pilas de prendas dobladas sobre el mostrador
                for (int s = 0; s < 3; s++)
                {
                    float zc = counterZ - 0.25f + 0.25f * s;
                    int c0 = rng.Next(5);
                    float yy = topY;
                    for (int l = 0; l < 4; l++)
                    {
                        AddSpan(street.Goods[(c0 + l) % 5], X(cf0 + 0.08f), X(cf1 - 0.10f), yy, yy + 0.045f,
                            zc - 0.16f, zc + 0.16f, FittingRepeat);
                        yy += 0.045f;
                    }
                }
                break;
            case 2: // electrónica: televisor chico encendido sobre el mostrador
                AddSpan(street.ShopFrame, X(cf0 + 0.12f), X(cf1 - 0.16f), topY + 0.07f, topY + 0.42f,
                    counterZ - 0.28f, counterZ + 0.16f, FittingRepeat);
                AddSpan(street.ShopGlassCool, X(cf0 + 0.085f), X(cf0 + 0.12f), topY + 0.11f, topY + 0.38f,
                    counterZ - 0.24f, counterZ + 0.12f, FittingRepeat);
                AddSpan(street.ShopFrame, X(cf0 + 0.16f), X(cf0 + 0.22f), topY, topY + 0.07f,
                    counterZ - 0.12f, counterZ + 0.0f, FittingRepeat);
                break;
            case 3: // panadería: bandejas con panes y tortas
                for (int s = 0; s < 2; s++)
                {
                    float zc = counterZ - 0.28f + 0.52f * s;
                    AddSpan(street.ShopFrame, X(cf0 + 0.05f), X(cf1 - 0.12f), topY, topY + 0.018f,
                        zc - 0.19f, zc + 0.19f, FittingRepeat);
                    for (int p = 0; p < 2; p++)
                    {
                        float pz = zc - 0.085f + 0.17f * p;
                        AddSphere(street.Goods[p == 0 ? 4 : 0],
                            new Vector3(X((cf0 + cf1) * 0.5f), topY + 0.072f, pz),
                            new Vector3(0.062f, 0.055f, 0.100f), 8, 4);
                    }
                }
                break;
            default: // almacén: caja registradora, balanza y cajas
                AddSpan(street.ShopFrame, X(cf0 + 0.08f), X(cf0 + 0.32f), topY, topY + 0.15f,
                    counterZ - 0.34f, counterZ - 0.06f, FittingRepeat);
                AddSpan(street.ShopFrame, X(cf0 + 0.10f), X(cf0 + 0.24f), topY + 0.15f, topY + 0.34f,
                    counterZ - 0.30f, counterZ - 0.10f, FittingRepeat);
                AddSpan(street.ShopGlassCool, X(cf0 + 0.075f), X(cf0 + 0.10f), topY + 0.22f, topY + 0.32f,
                    counterZ - 0.28f, counterZ - 0.12f, FittingRepeat);
                AddSpan(street.ShopFrame, X(cf0 + 0.12f), X(cf0 + 0.26f), topY, topY + 0.03f,
                    counterZ + 0.06f, counterZ + 0.26f, FittingRepeat);
                AddSpan(street.ShopFrame, X(cf0 + 0.17f), X(cf0 + 0.21f), topY + 0.03f, topY + 0.14f,
                    counterZ + 0.14f, counterZ + 0.18f, FittingRepeat);
                AddSpan(street.ShopFrame, X(cf0 + 0.10f), X(cf0 + 0.28f), topY + 0.14f, topY + 0.17f,
                    counterZ + 0.04f, counterZ + 0.28f, FittingRepeat);
                break;
        }

        if (kind == 1)
        {
            // Perchero contra la pared lateral: barra, postes y prendas colgadas.
            float railZ = zi1 - 0.23f;
            float railY = floorY + 1.76f;
            AddTube(street.ShopFrame, new Vector3(X(0.42f), railY, railZ), new Vector3(X(depth - 0.55f), railY, railZ), 0.020f);
            AddTube(street.ShopFrame, new Vector3(X(0.42f), floorY, railZ), new Vector3(X(0.42f), railY, railZ), 0.022f);
            AddTube(street.ShopFrame, new Vector3(X(depth - 0.55f), floorY, railZ), new Vector3(X(depth - 0.55f), railY, railZ), 0.022f);
            float hx = 0.62f;
            while (hx < depth - 0.72f)
            {
                float gw = 0.34f;
                float gh = 0.62f + 0.32f * (float)rng.NextDouble();
                int c = rng.Next(5);
                AddSpan(street.Goods[c], X(hx - 0.03f), X(hx + 0.03f), railY - 0.08f - gh, railY - 0.08f,
                    railZ - gw * 0.5f, railZ + gw * 0.5f, FittingRepeat);
                hx += 0.15f;
            }
        }
        else if (kind == 3)
        {
            // Mesa redonda y dos banquitos junto a la vidriera, del lado opuesto al mostrador.
            float tz = counterAtLow ? zi1 - 0.80f : zi0 + 0.80f;
            float tx = X(0.95f);
            AddRoundTube(street.ShopWood, new Vector3(tx, floorY + 0.70f, tz), new Vector3(tx, floorY + 0.74f, tz), 0.28f, 12);
            AddRoundTube(street.ShopFrame, new Vector3(tx, floorY, tz), new Vector3(tx, floorY + 0.70f, tz), 0.035f, 8);
            AddRoundTube(street.ShopFrame, new Vector3(tx, floorY, tz), new Vector3(tx, floorY + 0.03f, tz), 0.20f, 10);
            foreach (float dz in new[] { -0.48f, 0.48f })
            {
                float sz = tz + dz;
                if (sz < zi0 + 0.20f || sz > zi1 - 0.20f) continue;
                AddRoundTube(street.Goods[1], new Vector3(tx, floorY + 0.44f, sz), new Vector3(tx, floorY + 0.49f, sz), 0.15f, 9);
                AddRoundTube(street.ShopFrame, new Vector3(tx, floorY, sz), new Vector3(tx, floorY + 0.44f, sz), 0.028f, 7);
                AddRoundTube(street.ShopFrame, new Vector3(tx, floorY, sz), new Vector3(tx, floorY + 0.02f, sz), 0.14f, 8);
            }
        }
    }

    /// <summary>Surte una tabla de la estantería de fondo según el rubro del local.</summary>
    private static void StockShelf(
        StreetBuilder street, int kind, float side, float xGlass, float front, float y,
        float za, float zb, Random rng)
    {
        float X(float d) => xGlass + side * d;
        float z = za + 0.03f;
        while (true)
        {
            float w;
            switch (kind)
            {
                case 1: w = 0.26f + 0.14f * (float)rng.NextDouble(); break;   // ropa
                case 2: w = 0.30f + 0.12f * (float)rng.NextDouble(); break;   // electrónica
                case 3: w = 0.24f + 0.10f * (float)rng.NextDouble(); break;   // panadería
                default: w = 0.12f + 0.12f * (float)rng.NextDouble(); break;  // almacén
            }
            if (z + w > zb - 0.02f) break;

            switch (kind)
            {
                case 1:
                {
                    // Pila de prendas dobladas.
                    int c0 = rng.Next(5);
                    int layers = 2 + rng.Next(3);
                    float yy = y;
                    for (int l = 0; l < layers; l++)
                    {
                        float th = 0.045f + 0.015f * l;
                        AddSpan(street.Goods[(c0 + l + rng.Next(2)) % 5], X(front + 0.05f), X(front + 0.31f),
                            yy, yy + th, z + 0.02f + 0.012f * l, z + w - 0.02f - 0.012f * l, FittingRepeat);
                        yy += th;
                    }
                    z += w + 0.06f;
                    break;
                }
                case 2:
                {
                    // Caja de equipo con pantalla chica encendida.
                    float h = 0.20f + 0.12f * (float)rng.NextDouble();
                    var body = rng.Next(4) == 0 ? street.Goods[rng.Next(5)] : street.ShopFrame;
                    AddSpan(body, X(front + 0.06f), X(front + 0.28f), y, y + h, z + 0.02f, z + w - 0.02f, FittingRepeat);
                    if (rng.NextDouble() < 0.65)
                    {
                        float sw = (w - 0.04f) * 0.55f, sh = h * 0.52f;
                        AddSpan(rng.Next(2) == 0 ? street.ShopGlassCool : street.Goods[2],
                            X(front + 0.035f), X(front + 0.062f), y + h * 0.26f, y + h * 0.26f + sh,
                            z + 0.02f + (w - 0.04f) * 0.22f, z + 0.02f + (w - 0.04f) * 0.22f + sw, FittingRepeat);
                    }
                    z += w + 0.07f;
                    break;
                }
                case 3:
                {
                    if (rng.NextDouble() < 0.32)
                    {
                        // Caja de tortas o paquete.
                        float h = 0.14f + 0.10f * (float)rng.NextDouble();
                        AddSpan(street.Goods[rng.Next(2) == 0 ? 0 : 4], X(front + 0.06f), X(front + 0.30f),
                            y, y + h, z + 0.01f, z + w - 0.01f, FittingRepeat);
                    }
                    else
                    {
                        // Bandeja con panes alargados (uno o dos, con lugar libre alrededor).
                        AddSpan(street.ShopFrame, X(front + 0.04f), X(front + 0.32f), y, y + 0.018f, z, z + w, FittingRepeat);
                        int pieces = 1 + rng.Next(2);
                        for (int p = 0; p < pieces; p++)
                        {
                            float pz = z + w * (p + 0.5f) / pieces;
                            AddSphere(street.Goods[p % 3 == 0 ? 0 : 4],
                                new Vector3(X(front + 0.18f), y + 0.072f, pz),
                                new Vector3(0.062f, 0.055f, 0.105f), 8, 4);
                        }
                    }
                    z += w + 0.05f;
                    break;
                }
                default:
                {
                    if (rng.NextDouble() < 0.55)
                    {
                        // Botella o frasco con tapa clara.
                        float h = 0.20f + 0.10f * (float)rng.NextDouble();
                        float rad = w * 0.19f;
                        int c = new[] { 3, 4, 1, 0 }[rng.Next(4)];
                        Vector3 bp = new(X(front + 0.18f), y, z + w * 0.5f);
                        AddRoundTube(street.Goods[c], bp, bp + Vector3.UnitY * h, rad, 7);
                        AddRoundTube(street.Goods[0], bp + Vector3.UnitY * h, bp + Vector3.UnitY * (h + 0.05f), rad * 0.5f, 6);
                    }
                    else
                    {
                        // Caja o paquete.
                        float h = 0.12f + 0.14f * (float)rng.NextDouble();
                        int c = rng.Next(5);
                        AddSpan(street.Goods[c], X(front + 0.07f), X(front + 0.30f), y, y + h,
                            z, z + w, FittingRepeat);
                    }
                    z += w + 0.05f;
                    break;
                }
            }
        }
    }

    /// <summary>Mercadería de exhibición detrás del vidrio, según el rubro del local.</summary>
    private static void DisplayCell(
        StreetBuilder street, int kind, float side, float xGlass, float za, float zb, Random rng)
    {
        float X(float d) => xGlass + side * d;
        float y = ShopBulkhead;
        float span = zb - za;
        switch (kind)
        {
            case 1: // ropa: dos pilas de prendas dobladas
                for (int s = 0; s < 2; s++)
                {
                    float zc = za + span * (0.30f + 0.40f * s);
                    float halfW = 0.16f + 0.04f * (float)rng.NextDouble();
                    int c0 = rng.Next(5);
                    float yy = y;
                    int layers = 4 + rng.Next(2);
                    for (int l = 0; l < layers; l++)
                    {
                        AddSpan(street.Goods[(c0 + l) % 5], X(0.10f), X(0.34f), yy, yy + 0.045f,
                            zc - halfW, zc + halfW, FittingRepeat);
                        yy += 0.045f;
                    }
                }
                break;
            case 2: // electrónica: dos televisores encendidos
                for (int s = 0; s < 2; s++)
                {
                    float zc = za + span * (0.30f + 0.40f * s);
                    float w = 0.44f + 0.06f * s, h = 0.29f + 0.04f * s;
                    AddSpan(street.ShopFrame, X(0.10f), X(0.18f), y + 0.05f, y + 0.05f + h, zc - w * 0.5f, zc + w * 0.5f, FittingRepeat);
                    AddSpan(street.ShopFrame, X(0.12f), X(0.16f), y, y + 0.05f, zc - 0.09f, zc - 0.05f, FittingRepeat);
                    AddSpan(street.ShopFrame, X(0.12f), X(0.16f), y, y + 0.05f, zc + 0.05f, zc + 0.09f, FittingRepeat);
                    AddSpan(street.ShopGlassCool, X(0.085f), X(0.10f), y + 0.08f, y + 0.05f + h - 0.03f,
                        zc - w * 0.5f + 0.03f, zc + w * 0.5f - 0.03f, FittingRepeat);
                }
                break;
            case 3: // panadería: bandejas con panes
                for (int s = 0; s < 2; s++)
                {
                    float zc = za + span * (0.28f + 0.44f * s);
                    AddSpan(street.ShopFrame, X(0.08f), X(0.38f), y, y + 0.02f, zc - 0.20f, zc + 0.20f, FittingRepeat);
                    for (int p = 0; p < 2; p++)
                    {
                        float pz = zc - 0.09f + 0.18f * p;
                        AddSphere(street.Goods[(p + s) % 2 == 0 ? 4 : 0], new Vector3(X(0.23f), y + 0.075f, pz),
                            new Vector3(0.068f, 0.058f, 0.115f), 8, 4);
                    }
                }
                break;
            default: // almacén: cajón de fruta y una fila de botellas
            {
                float zc = za + span * 0.30f;
                AddSpan(street.ShopWood, X(0.08f), X(0.40f), y, y + 0.24f, zc - 0.26f, zc + 0.26f, FittingRepeat);
                for (int f = 0; f < 8; f++)
                {
                    float fz = zc - 0.18f + (f % 4) * 0.12f;
                    float fx = 0.16f + (f / 4) * 0.13f;
                    int c = f % 4 == 0 ? 1 : f % 4 == 1 ? 3 : f % 4 == 2 ? 4 : 1;
                    AddSphere(street.Goods[c], new Vector3(X(fx), y + 0.27f, fz),
                        new Vector3(0.058f, 0.055f, 0.058f), 6, 3);
                }
                float bz = za + span * 0.74f;
                for (int b = 0; b < 4; b++)
                {
                    float z = bz - 0.18f + b * 0.12f;
                    float h = 0.24f + 0.03f * (b % 2);
                    Vector3 bp = new(X(0.22f), y, z);
                    AddRoundTube(street.Goods[b % 2 == 0 ? 3 : 4], bp, bp + Vector3.UnitY * h, 0.036f, 7);
                    AddRoundTube(street.Goods[0], bp + Vector3.UnitY * h, bp + Vector3.UnitY * (h + 0.05f), 0.015f, 6);
                }
                break;
            }
        }
    }

    /// <summary>Esfera o elipsoide de pocos segmentos (frutas, panes, adornos).</summary>
    private static void AddSphere(
        List<SceneVertex> vertices, Vector3 center, Vector3 radii, int segments = 8, int rings = 4)
    {
        Vector3 Point(float v, float u) => center + new Vector3(
            MathF.Sin(v) * MathF.Cos(u) * radii.X,
            MathF.Cos(v) * radii.Y,
            MathF.Sin(v) * MathF.Sin(u) * radii.Z);
        for (int ring = 0; ring < rings; ring++)
        {
            float v0 = MathF.PI * ring / rings, v1 = MathF.PI * (ring + 1) / rings;
            for (int seg = 0; seg < segments; seg++)
            {
                float u0 = MathF.Tau * seg / segments, u1 = MathF.Tau * (seg + 1) / segments;
                Vector3 a = Point(v0, u0), b = Point(v1, u0), c = Point(v1, u1), d = Point(v0, u1);
                Vector3 normal = Vector3.Normalize((a + b + c + d) * 0.25f - center);
                AddQuad(vertices, a, b, c, d, normal, FittingRepeat);
            }
        }
    }

    /// <summary>
    /// La celda de la PUERTA: marco, laterales de zócalo con vano abierto al local y hoja de madera
    /// con un gran paño vidriado (sin panel emisivo liso: se ve el interior encendido detrás).
    /// </summary>
    private static void BuildShopDoor(
        StreetBuilder street, int style, float side, float xOut, float xGlass, float xBack,
        float zMin, float zMax, Random rng)
    {
        float zCenter = (zMin + zMax) * 0.5f;
        float zDoorA = zCenter - 0.55f, zDoorB = zCenter + 0.55f;
        float z0 = zMin + 0.09f, z1 = zMax - 0.09f;

        // Laterales de la puerta: zócalo de madera, vano abierto al local y marco fino con travesaño.
        foreach (var (a, b) in new[] { (z0, zDoorA - 0.09f), (zDoorB + 0.09f, z1) })
        {
            if (b - a < 0.10f) continue;
            AddSpan(street.ShopWood, xOut, xGlass, KerbHeight, ShopBulkhead, a, b, FittingRepeat);
            AddSpan(street.ShopFrame, xGlass - side * 0.04f, xGlass + side * 0.04f,
                ShopBulkhead, ShopBulkhead + 0.07f, a, b, FittingRepeat);
            AddSpan(street.ShopFrame, xGlass - side * 0.04f, xGlass + side * 0.04f,
                ShopGlassTop - 0.07f, ShopGlassTop, a, b, FittingRepeat);
            AddSpan(street.ShopFrame, xGlass - side * 0.04f, xGlass + side * 0.04f,
                ShopBulkhead, ShopGlassTop, a, a + 0.06f, FittingRepeat);
            AddSpan(street.ShopFrame, xGlass - side * 0.04f, xGlass + side * 0.04f,
                ShopBulkhead, ShopGlassTop, b - 0.06f, b, FittingRepeat);
            float mid = ShopBulkhead + (ShopGlassTop - ShopBulkhead) * 0.52f;
            AddSpan(street.ShopFrame, xGlass - side * 0.04f, xGlass + side * 0.04f,
                mid, mid + 0.045f, a, b, FittingRepeat);
        }

        // Marco de la puerta: dos jambas y el dintel, del piso al dintel del local.
        AddSpan(street.ShopFrame, xOut, xBack, KerbHeight, ShopGlassTop, zDoorA - 0.09f, zDoorA, FittingRepeat);
        AddSpan(street.ShopFrame, xOut, xBack, KerbHeight, ShopGlassTop, zDoorB, zDoorB + 0.09f, FittingRepeat);
        AddSpan(street.ShopFrame, xOut, xBack, ShopGlassTop - 0.07f, ShopGlassTop,
            zDoorA - 0.09f, zDoorB + 0.09f, FittingRepeat);

        // Hoja: panel macizo abajo, largueros y travesaño arriba, y un vidrio grande al medio que
        // deja ver el local. Antes la hoja era un panel liso con un rectángulo emisivo encima.
        AddSpan(street.ShopWood, xGlass - side * 0.03f, xGlass + side * 0.05f,
            KerbHeight, ShopGlassTop - 0.07f, zDoorA + 0.02f, zDoorA + 0.13f, FittingRepeat);
        AddSpan(street.ShopWood, xGlass - side * 0.03f, xGlass + side * 0.05f,
            KerbHeight, ShopGlassTop - 0.07f, zDoorB - 0.13f, zDoorB - 0.02f, FittingRepeat);
        AddSpan(street.ShopWood, xGlass - side * 0.03f, xGlass + side * 0.05f,
            KerbHeight, 1.12f, zDoorA + 0.13f, zDoorB - 0.13f, FittingRepeat);
        AddSpan(street.ShopWood, xGlass - side * 0.03f, xGlass + side * 0.05f,
            ShopGlassTop - 0.20f, ShopGlassTop - 0.07f, zDoorA + 0.02f, zDoorB - 0.02f, FittingRepeat);
        AddSpan(street.ShopWood, xGlass - side * 0.03f, xGlass + side * 0.05f,
            1.12f, ShopGlassTop - 0.20f, zCenter - 0.025f, zCenter + 0.025f, FittingRepeat);

        // Patada de la puerta y picaporte.
        AddSpan(street.ShopFrame, xGlass - side * 0.06f, xGlass - side * 0.01f,
            KerbHeight, KerbHeight + 0.26f, zDoorA + 0.13f, zDoorB - 0.13f, FittingRepeat);
        AddSpan(street.ShopFrame, xGlass - side * 0.13f, xGlass - side * 0.04f,
            1.04f, 1.12f, zDoorB - 0.22f, zDoorB - 0.14f, FittingRepeat);

        // Umbral de piedra, un escalón por encima de la vereda.
        AddSpan(street.Walk, xOut - side * 0.14f, xGlass, KerbHeight, KerbHeight + 0.05f,
            zDoorA - 0.10f, zDoorB + 0.10f, ConcreteRepeat);
    }

    /// <summary>
    /// PORTAL de viviendas: la entrada normal de un edificio, entre los locales. Una puerta de madera
    /// con paño de vidrio, jambas y dintel de ladrillo, dos escalones, un pequeño refugio con luz y
    /// buzón. Es deliberadamente MÁS BAJO y MÁS ANGOSTO que una vidriera —y de una sola hoja, no de
    /// dos—: se lee como acceso desde lejos, no como otro negocio.
    /// </summary>
    private static void BuildPortal(
        StreetBuilder street, float side, float xOut, float xGlass, float xBack, float zMin, float zMax)
    {
        float zCenter = (zMin + zMax) * 0.5f;
        float zDoorA = zCenter - 0.58f, zDoorB = zCenter + 0.58f;
        float z0 = zMin + 0.14f, z1 = zMax - 0.14f;
        float xDoor = xGlass + side * 0.10f;

        // Dintel de ladrillo sobre el portal (lo común con el local son las pilastras laterales).
        AddSpan(street.ShopBrick, xOut, xBack, 2.80f, ShopCellTop, z0, z1, BrickRepeat);

        // Paños de ladrillo a los lados de la puerta, del piso al dintel: la puerta va metida 0,26 m y
        // entre la jamba y la pilastra quedaba una franja abierta por la que se veía el interior
        // vacío de la manzana. Cierran el frente de lado a lado, en el mismo plano de obra.
        AddSpan(street.ShopBrick, xOut, xBack, KerbHeight, 2.80f, z0, zDoorA - 0.17f, BrickRepeat);
        AddSpan(street.ShopBrick, xOut, xBack, KerbHeight, 2.80f, zDoorB + 0.17f, z1, BrickRepeat);

        // Jambas y dintel de ladrillo alrededor del hueco: el mismo ladrillo del edificio le da el
        // marco de obra al portal y evita que un material claro devuelva el cielo y se vea verde.
        AddSpan(street.ShopBrick, xOut, xDoor + side * 0.02f, KerbHeight, 2.62f, zDoorA - 0.17f, zDoorA, BrickRepeat);
        AddSpan(street.ShopBrick, xOut, xDoor + side * 0.02f, KerbHeight, 2.62f, zDoorB, zDoorB + 0.17f, BrickRepeat);
        AddSpan(street.ShopBrick, xOut, xDoor + side * 0.02f, 2.62f, 2.80f, zDoorA - 0.17f, zDoorB + 0.17f, BrickRepeat);

        // La puerta va 0.26 m adentro: el escalón y la profundidad son lo que la distinguen de una
        // vidriera pegada al plano de la calle.
        AddSpan(street.ShopFrame, xDoor - side * 0.02f, xDoor + side * 0.06f, KerbHeight, 2.40f,
            zDoorA - 0.05f, zDoorA, FittingRepeat);
        AddSpan(street.ShopFrame, xDoor - side * 0.02f, xDoor + side * 0.06f, KerbHeight, 2.40f,
            zDoorB, zDoorB + 0.05f, FittingRepeat);
        AddSpan(street.ShopFrame, xDoor - side * 0.02f, xDoor + side * 0.06f, 2.34f, 2.40f,
            zDoorA, zDoorB, FittingRepeat);

        // Una sola hoja de madera con paño de vidrio arriba y picaporte: es la lectura de "entrada
        // de edificio" que la doble puerta ancha no daba (parecía otro local).
        float leafA = zDoorA, leafB = zDoorB;
        AddSpan(street.ShopWood, xDoor, xDoor + side * 0.05f, KerbHeight, 2.34f, leafA, leafB, FittingRepeat);
        float glassZ0 = leafA + 0.14f, glassZ1 = leafB - 0.14f;
        float glassY0 = 1.16f, glassY1 = 2.16f;
        AddSpan(street.ShopGlassWarm, xDoor - side * 0.025f, xDoor - side * 0.005f, glassY0, glassY1, glassZ0, glassZ1);
        // Travesaños y montante del vidrio: seis vidrios chicos. Antes era un rectángulo amarillo
        // liso que parecía una pared sin terminar.
        for (int bar = 1; bar < 3; bar++)
        {
            float gy = glassY0 + (glassY1 - glassY0) * bar / 3f;
            AddSpan(street.ShopFrame, xDoor - side * 0.045f, xDoor - side * 0.005f, gy - 0.018f, gy + 0.018f,
                glassZ0, glassZ1, FittingRepeat);
        }
        AddSpan(street.ShopFrame, xDoor - side * 0.045f, xDoor - side * 0.005f, glassY0, glassY1,
            zCenter - 0.018f, zCenter + 0.018f, FittingRepeat);
        AddSpan(street.ShopFrame, xDoor - side * 0.05f, xDoor - side * 0.01f, 1.02f, 1.10f,
            leafB - 0.22f, leafB - 0.12f, FittingRepeat);
        // Travesaño bajo el vidrio, para que la hoja no sea un panel liso.
        AddSpan(street.ShopFrame, xDoor - side * 0.045f, xDoor + side * 0.05f, 1.10f, 1.16f,
            leafA, leafB, FittingRepeat);

        // Vidrio de abanico sobre la puerta, debajo del dintel de ladrillo. Cubre TODO el ancho entre
        // jambas y arranca en el dintel del marco: antes quedaban rendijas por los costados y abajo.
        AddSpan(street.ShopGlassWarm, xDoor, xDoor + side * 0.02f, 2.40f, 2.62f, zDoorA, zDoorB);
        AddSpan(street.ShopFrame, xDoor - side * 0.03f, xDoor + side * 0.02f, 2.40f, 2.62f,
            zCenter - 0.022f, zCenter + 0.022f, FittingRepeat);

        // Escalones: dos, anchos, con el umbral por encima de la vereda.
        AddSpan(street.Walk, xOut - side * 0.55f, xDoor, KerbHeight, 0.19f, zDoorA - 0.22f, zDoorB + 0.22f, ConcreteRepeat);
        AddSpan(street.Walk, xOut - side * 0.30f, xDoor, 0.19f, 0.23f, zDoorA - 0.14f, zDoorB + 0.14f, ConcreteRepeat);

        // Refugio: losa sobre la puerta, dos tirantes y una luz cálida abajo. Es lo que hace que el
        // portal se lea desde el otro lado de la calle.
        AddSpan(street.ShopFrame, xOut - side * 0.62f, xOut, 2.80f, 2.86f, zDoorA - 0.28f, zDoorB + 0.28f, FittingRepeat);
        foreach (float z in new[] { zDoorA - 0.24f, zDoorB + 0.24f })
        {
            AddTube(street.Furniture, new Vector3(xOut - side * 0.58f, 2.86f, z),
                new Vector3(xOut, 3.14f, z), 0.022f);
        }
        AddSpan(street.ShopFrame, xOut - side * 0.36f, xOut - side * 0.12f, 2.76f, 2.80f,
            zCenter - 0.22f, zCenter + 0.22f, FittingRepeat);
        AddSpan(street.ShopGlassWarm, xOut - side * 0.36f, xOut - side * 0.12f, 2.73f, 2.76f,
            zCenter - 0.22f, zCenter + 0.22f);

        // Buzón y placa junto a la jamba.
        AddSpan(street.ShopFrame, xOut - side * 0.06f, xOut + side * 0.02f, 1.30f, 1.62f,
            zDoorB + 0.20f, zDoorB + 0.52f, FittingRepeat);
        AddSpan(street.ShopFrame, xOut - side * 0.05f, xOut + side * 0.01f, 1.38f, 1.46f,
            zDoorB + 0.26f, zDoorB + 0.46f, FittingRepeat);
    }

    /// <summary>
    /// GARAJE: persiana metálica de duelas, guías, dintel de ladrillo y un cartel sobre la boca. La
    /// persiana cerrada es la lectura más distinta de una vidriera, que es lo que la calle necesitaba
    /// además del portal: no todo local está abierto a la noche.
    /// </summary>
    private static void BuildGarage(
        StreetBuilder street, float side, float xOut, float xBack, float zMin, float zMax)
    {
        float z0 = zMin + 0.14f, z1 = zMax - 0.14f;
        float zCenter = (zMin + zMax) * 0.5f;

        // Dintel de ladrillo sobre la boca de 2,50 m.
        AddSpan(street.ShopBrick, xOut, xBack, 2.50f, ShopCellTop, z0, z1, BrickRepeat);

        // Guías laterales.
        AddSpan(street.ShopFrame, xOut, xBack, KerbHeight, 2.50f, z0, z0 + 0.08f, FittingRepeat);
        AddSpan(street.ShopFrame, xOut, xBack, KerbHeight, 2.50f, z1 - 0.08f, z1, FittingRepeat);

        // Duelas de la persiana: doce fajas horizontales con una junta oscura entre ellas.
        const int slats = 12;
        const float bottom = 0.22f, top = 2.42f;
        float pitch = (top - bottom) / slats;
        for (int slat = 0; slat < slats; slat++)
        {
            float y = bottom + slat * pitch;
            AddSpan(street.ShopFrame, xOut - side * 0.02f, xOut + side * 0.02f,
                y, y + pitch - 0.025f, z0 + 0.06f, z1 - 0.06f, FittingRepeat);
        }
        // Remate superior: cierra la luz entre la última duela y el dintel de ladrillo.
        AddSpan(street.ShopFrame, xOut - side * 0.02f, xOut + side * 0.03f, top, 2.50f,
            z0 + 0.06f, z1 - 0.06f, FittingRepeat);

        // Remate inferior de la persiana. Sin la franja de hormigón que hacía de rampa sobre la
        // vereda: se veía como un cuadrado gris pegado delante del garaje.
        AddSpan(street.ShopFrame, xOut - side * 0.04f, xOut + side * 0.02f, bottom - 0.06f, bottom,
            z0 + 0.06f, z1 - 0.06f, FittingRepeat);

        // Cartel de garaje, un solo panel ámbar sobre la boca, y una luz de aviso junto a la guía.
        var amber = SignColors[2];
        float yaw = side > 0f ? -MathF.PI * 0.5f : MathF.PI * 0.5f;
        var position = new Vector3(side * (FacadeOffset - 0.10f), 2.78f, zCenter);
        street.SignBodies.Add(Tinted(Placed(position, yaw, 1f), new Vector3(0.05f, 0.053f, 0.062f) + amber * 0.14f,
            roughness: 0.55f, metallic: 0.35f));
        AddSignNeon(street, position, yaw, 2, false, 9001u);
        AddHalo(street.Halos, InFrontOfSign(position), 0.68f, amber, 0.20f);
        AddSpan(street.ShopGlassWarm, xOut - side * 0.06f, xOut + side * 0.01f, 2.56f, 2.66f,
            z0 + 0.12f, z0 + 0.24f, FittingRepeat);
    }

    /// <summary>
    /// La MASA del edificio: fondo, medianiles, azotea, zócalo y cornisa. Es lo que hay DETRÁS de la
    /// fachada —la que arma <see cref="NeonFacade"/> con los módulos glTF reales—, así que va en tinta
    /// oscura y sin detalle: se ve como silueta contra el cielo en el plano alto y como sombra en el
    /// hueco de un vano.
    ///
    /// Antes acá se generaba la FACHADA entera, perforando el frente vano por vano con marcos, vidrios,
    /// alféizares, toldos y balcones armados a mano. Eso se fue: el frente son modelos del kit glTF.
    /// </summary>
    private static void AddMassing(StreetBuilder street, NeonFacade.FacadeRow row)
    {
        float side = row.Side;
        float face = side * FacadeOffset;                 // plano del frente
        float back = face + side * row.Depth;             // fondo de la manzana
        var mass = street.Walls[3];                       // muros de manzana: UNA malla oscura

        // ---- Volumen: cinco caras, SIN la del frente (el frente es la fachada de módulos) ----
        float xa = MathF.Min(face, back), xb = MathF.Max(face, back);

        AddQuad(mass, new Vector3(back, 0f, row.Z0), new Vector3(back, 0f, row.Z1),
            new Vector3(back, row.Height, row.Z1), new Vector3(back, row.Height, row.Z0), new Vector3(side, 0f, 0f), BrickRepeat);
        AddQuad(mass, new Vector3(xa, 0f, row.Z0), new Vector3(xb, 0f, row.Z0),
            new Vector3(xb, row.Height, row.Z0), new Vector3(xa, row.Height, row.Z0), -Vector3.UnitZ, BrickRepeat);
        AddQuad(mass, new Vector3(xb, 0f, row.Z1), new Vector3(xa, 0f, row.Z1),
            new Vector3(xa, row.Height, row.Z1), new Vector3(xb, row.Height, row.Z1), Vector3.UnitZ, BrickRepeat);

        // Azotea: una losa oscura (alquitrán), que es lo que se ve desde el plano alto del tramo 3.
        AddSlab(street.Metal, new Vector3(xa, row.Height, row.Z0), new Vector3(xb, row.Height + 0.06f, row.Z1), FittingRepeat);

        // ---- Cornisa y antepecho de azotea: el remate de la línea del techo ----
        // Altura y vuelo VARIABLES por edificio: dos vecinos con la misma cornisa leen como una
        // sola pieza repetida; con remates distintos la cuadra tiene ritmo.
        float variant = Hash01(row.Z0 * 0.53f + side * 2.3f + row.Floors * 0.89f);
        float corniceHeight = 0.30f + variant * 0.40f;
        float corniceProud = 0.14f + Hash01(variant * 31.7f) * 0.28f;
        float parapetHeight = 0.45f + Hash01(variant * 17.3f) * 0.65f;

        float corniceFace = face - side * corniceProud;
        AddSlab(mass,
            new Vector3(MathF.Min(corniceFace, back), row.Height - corniceHeight, row.Z0 - 0.02f),
            new Vector3(MathF.Max(corniceFace, back), row.Height, row.Z1 + 0.02f), BrickRepeat);
        AddSlab(mass,
            new Vector3(MathF.Min(corniceFace, back), row.Height, row.Z0 - 0.02f),
            new Vector3(MathF.Max(corniceFace, back), row.Height + parapetHeight, row.Z1 + 0.02f), BrickRepeat);
    }

    /// <summary>
    /// Camino de emergencia cuando el kit de fachadas glTF no está en disco: cierra cada frente con un
    /// plano de ladrillo en el mismo plano y con el mismo alto que llevaría la fachada de módulos, para
    /// que la manzana no quede hueca por dentro. Es solo eso —un plano ciego— y por eso los carteles y
    /// los faroles de pared igual se colocan encima: la calle sigue iluminada aunque no haya vanos.
    /// </summary>
    private static void AddFlatFronts(StreetBuilder street, IReadOnlyList<NeonFacade.FacadeRow> rows)
    {
        foreach (var row in rows)
        {
            float face = row.Side * FacadeOffset;
            var normal = new Vector3(-row.Side, 0f, 0f);

            AddQuad(street.FlatFronts,
                new Vector3(face, 0f, row.Z0), new Vector3(face, 0f, row.Z1),
                new Vector3(face, row.Height, row.Z1), new Vector3(face, row.Height, row.Z0),
                normal, BrickRepeat);
        }
    }

    /// <summary>
    /// El FONDO que cierra la calle en sus dos extremos: sin él se ve el corte seco de la última
    /// medianera contra el cielo en el plano alto del tramo 3. Son dos manzanas transversales a lo
    /// ancho de la calle (calzada + veredas + frentes) —una antes del arranque y otra pasando el
    /// final— con el MISMO alto de azotea que el vecino más alto, así la silueta continúa en vez de
    /// cortarse. Van en <c>Walls[3]</c>: es masa oscura que se lee contra el cielo, no superficie.
    /// </summary>
    private static void BuildBackdrop(StreetBuilder street)
    {
        float minX = -(FacadeOffset + BuildingDepth) - 4f;
        float maxX = -minX;
        const float depth = 12f;

        // El vecino más alto posible son 7 pisos de la celda del kit: 21 m, más el antepecho de
        // azotea para que la silueta del fondo no quede por debajo de la de la cuadra.
        float maxHeight = NeonFacade.Cell * 8f + ParapetHeight;

        foreach (var end in new[] { StreetStart - depth, StreetStart + StreetLength })
        {
            AddSlab(street.Walls[3],
                new Vector3(minX, 0f, end),
                new Vector3(maxX, maxHeight, end + depth), BrickRepeat);
        }
    }

    // ---- Medidas del cartel (metros). El panel es la cara que enciende; el cuerpo es el marco ----
    private const float SignPanelHalfWidth = 0.60f;    // 1,20 m de ancho
    private const float SignPanelHalfHeight = 0.19f;   // 0,38 m de alto
    private const float SignBodyHalfWidth = 0.68f;
    private const float SignBodyHalfHeight = 0.26f;
    /// <summary>Cuánto sobresale el panel por delante de la cara del cuerpo: el cuerpo tiene 0,075 de
    /// medio fondo, así que el panel —de 0,02 de medio fondo— queda montado y con un reborde visible.</summary>
    private const float SignPanelProud = 0.095f;

    /// <summary>
    /// Panel luminoso del cartel: la cara que enciende. Va MONTADO ADENTRO del cuerpo
    /// (<see cref="SignBodyVertices"/>), un poco adelantado, así el cartel se lee como un aviso
    /// retroiluminado y no como un rectángulo de color pegado a la pared.
    /// </summary>
    /// <remarks>
    /// El tamaño es de CARTAEL de verdad —1,20 × 0,38 m—, y no los 3,9 × 1,16 m que tenía: a ese
    /// tamaño el cartel tapaba media fachada, se leía como un bloque de color plano y por eso la calle
    /// se veía de plástico. Los ejes locales son (ancho a lo largo de la calle, alto, salida de la
    /// pared) porque la colocación gira ±90°.
    /// </remarks>
    private static SceneVertex[] SignPanelVertices(bool horizontal)
    {
        var vertices = new List<SceneVertex>(36);
        AddBox(vertices, new Vector3(0f, 0f, SignPanelProud), horizontal
            ? new Vector3(SignPanelHalfWidth, SignPanelHalfHeight, 0.02f)
            : new Vector3(SignPanelHalfHeight, SignPanelHalfWidth, 0.02f));
        return vertices.ToArray();
    }

    /// <summary>
    /// Cuerpo del cartel: el marco oscuro que lo sostiene, con el panel por delante. Es lo que le da
    /// el borde y el espesor que un cartel necesita para leerse como objeto; sin él el panel flota
    /// sobre el ladrillo como una calcomanía.
    /// </summary>
    private static SceneVertex[] SignBodyVertices(bool horizontal)
    {
        var vertices = new List<SceneVertex>(36);
        AddBox(vertices, Vector3.Zero, horizontal
            ? new Vector3(SignBodyHalfWidth, SignBodyHalfHeight, 0.075f)
            : new Vector3(SignBodyHalfHeight, SignBodyHalfWidth, 0.075f));
        return vertices.ToArray();
    }

    /// <summary>
    /// Carga un modelo glTF del set y lo agrega como una malla POR PRIMITIVA, todas con las mismas
    /// instancias: el motor dibuja sin índice y con un material por malla, así que la carrocería y
    /// las ruedas del auto (que traen materiales distintos) son mallas distintas con la misma
    /// colocación. Un modelo que no está se saltea con una nota en vez de tumbar la escena.
    /// </summary>
    private static void AddModel(
        List<SceneMesh> meshes, string root, string slug, string label, IReadOnlyList<SceneInstance> instances,
        bool groundOnRoad = false, bool skipInterior = false)
    {
        if (instances.Count == 0) return;

        // Se acepta el glTF con texturas aparte (modelos de Poly Haven) o un GLB con las texturas
        // embebidas (autos de vinish.dev): SharpGLTF lee los dos con la misma API.
        string gltfPath = Path.Combine(root, "models", slug, slug + "_1k.gltf");
        string glbPath = Path.Combine(root, "models", slug, slug + ".glb");
        string path = File.Exists(gltfPath) ? gltfPath : glbPath;
        if (!File.Exists(path))
        {
            Note($"Falta el modelo '{slug}': la escena corre sin {label}.");
            return;
        }

        try
        {
            var model = GltfModel.Load(path, 1f, skipInterior ? KeepCarExterior : null);
            // El glTF ya tiene horneadas las transformaciones de sus nodos. Ajustar cada
            // instancia por su mínimo real y su escala, no por una altura supuesta del eje.
            var placements = groundOnRoad
                ? instances.Select(instance => instance with
                {
                    PositionScale = instance.PositionScale with
                    {
                        Y = instance.PositionScale.Y - model.Min.Y * instance.PositionScale.W
                    }
                }).ToArray()
                : instances.ToArray();
            foreach (var part in model.Parts)
            {
                meshes.Add(new SceneMesh
                {
                    Name = $"{label} · {part.Name}",
                    Vertices = part.Vertices,
                    Instances = placements,
                    Material = part.Material
                });
            }
        }
        catch (Exception exception)
        {
            Note($"No se pudo cargar '{slug}' ({exception.GetType().Name}): la escena corre sin {label}.");
        }
    }

    // =========================================================================================
    // Colocación de los objetos de la calle
    // =========================================================================================

    // ---- Props chicos del set (Poly Haven): lo que se junta en una vereda de verdad ----

    private static IReadOnlyList<SceneInstance> TyrePlacements() => new[]
    {
        Placed(new Vector3(7.22f, KerbHeight, 19.4f), 0.55f, 1f),
        Placed(new Vector3(-7.98f, KerbHeight, 52.6f), -0.35f, 1f)
    };

    private static IReadOnlyList<SceneInstance> CratePlacements() => new[]
    {
        Placed(new Vector3(-7.52f, KerbHeight, 45.9f), 0.12f, 1f),
        Placed(new Vector3(7.58f, KerbHeight, 82.6f), -0.30f, 1f)
    };

    private static IReadOnlyList<SceneInstance> CardboardPlacements() => new[]
    {
        Placed(new Vector3(7.50f, KerbHeight, 17.1f), 0.30f, 1f),
        Placed(new Vector3(-7.55f, KerbHeight, 50.3f), -0.20f, 1f),
        Placed(new Vector3(7.60f, KerbHeight, 86.3f), 0.80f, 1f)
    };

    private static IReadOnlyList<SceneInstance> BarrierPlacements() => new[]
    {
        Placed(new Vector3(4.28f, 0f, 64.5f), 1.55f, 1f)
    };

    // ---- Vapor y halos ----

    /// <summary>Rejillas de la calzada de las que sube vapor (ver <see cref="SteamInstances"/>).</summary>
    private static readonly Vector3[] SteamSources =
    {
        new(-1.6f, 0f, 28.6f),
        new(2.2f, 0f, 72.5f)
    };

    /// <summary>Quad local de un sprite: el vertex shader lo orienta hacia la cámara (halo) o lo
    /// apoya en el piso y lo estira hacia arriba (vapor).</summary>
    private static SceneVertex[] HaloVertices()
    {
        var verts = new List<SceneVertex>(6);
        AddQuad(verts, new Vector3(-1f, -1f, 0f), new Vector3(1f, -1f, 0f),
            new Vector3(1f, 1f, 0f), new Vector3(-1f, 1f, 0f), Vector3.UnitZ);
        return verts.ToArray();
    }

    private static SceneVertex[] SteamVertices()
    {
        var verts = new List<SceneVertex>(6);
        AddQuad(verts, new Vector3(-1f, 0f, 0f), new Vector3(1f, 0f, 0f),
            new Vector3(1f, 1f, 0f), new Vector3(-1f, 1f, 0f), Vector3.UnitZ);
        return verts.ToArray();
    }

    private static SceneInstance HaloInstance(Vector3 position, float size, Vector3 color, float alpha) =>
        new(new Vector4(position, size),
            new Vector4(0f, 0f, SceneDefinition.KindHalo, 0f),
            new Vector4(color, alpha));

    private static void AddHalo(List<SceneInstance> halos, Vector3 position, float size, Vector3 color, float alpha) =>
        halos.Add(HaloInstance(position, size, color, alpha));

    /// <summary>El cartel emite desde su cara; el halo se corre un poco hacia la calle para que el
    /// cuerpo de chapa no le tape el centro al sprite.</summary>
    private static Vector3 InFrontOfSign(Vector3 position) =>
        position - new Vector3(MathF.Sign(position.X) * 0.30f, 0f, 0f);

    /// <summary>Halos de todos los faroles más los que ya juntó el armado de carteles.</summary>
    private static IReadOnlyList<SceneInstance> HaloInstances(List<SceneInstance> signHalos)
    {
        var halos = new List<SceneInstance>(signHalos.Count + 40);
        halos.AddRange(signHalos);
        var warm = new Vector3(1.00f, 0.78f, 0.50f);

        // Faroles de poste: sobre la linterna, que es donde está la luz.
        for (float z = StreetStart + 12f; z < StreetStart + StreetLength - 12f; z += PostLampSpacing)
        {
            foreach (float side in new[] { -1f, 1f })
            {
                halos.Add(HaloInstance(
                    new Vector3(side * (RoadHalfWidth + PostLampInset), PostLampLanternHeight, z + (side > 0 ? 6f : 0f)),
                    0.95f, warm, 0.50f));
            }
        }

        // Faroles de pared: la linterna cuelga 0,39 m por debajo del anclaje y 0,81 m hacia la calle.
        for (float z = StreetStart + 12f + 8.5f; z < StreetStart + StreetLength - 12f; z += WallLampSpacing)
        {
            foreach (float side in new[] { -1f, 1f })
            {
                halos.Add(HaloInstance(
                    new Vector3(side * (FacadeOffset - 0.86f), WallLampHeight - 0.42f, z + (side > 0 ? 6f : 0f)),
                    0.62f, warm, 0.36f));
            }
        }
        return halos;
    }

    /// <summary>Columnas de vapor: tres capas por rejilla con fase y velocidad distintas.</summary>
    private static IReadOnlyList<SceneInstance> SteamInstances()
    {
        var instances = new List<SceneInstance>(SteamSources.Length * 3);
        var warm = new Vector3(1.00f, 0.92f, 0.80f);
        for (int s = 0; s < SteamSources.Length; s++)
        {
            Vector3 source = SteamSources[s];
            for (int layer = 0; layer < 3; layer++)
            {
                float phase = layer / 3f;
                float width = 0.70f + 0.10f * ((s + layer) % 2);
                float height = 4.00f + 0.40f * ((s * 2 + layer) % 3);
                instances.Add(new SceneInstance(
                    new Vector4(source.X + (layer - 1) * 0.07f, source.Y + 0.03f, source.Z + (layer == 1 ? 0.08f : -0.04f), width),
                    new Vector4(height, phase, SceneDefinition.KindSteam, 0f),
                    new Vector4(warm, 0.55f),
                    new Vector4(0.37f * s + 0.23f * layer, 0.55f + 0.25f * ((layer + s) % 2), 0f, 0f)));
            }
        }
        return instances;
    }

    // ---- Carteles de neón: letras armadas con tubos geométricos ----

    private static Vector3 RotateYLocal(Vector3 value, float angle)
    {
        float cos = MathF.Cos(angle);
        float sin = MathF.Sin(angle);
        return new Vector3(value.X * cos + value.Z * sin, value.Y, -value.X * sin + value.Z * cos);
    }

    private static uint MixSign(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }

    /// <summary>
    /// Agrega un cartel de neón con LETRAS: un marco de tubo y glifos de siete segmentos elegidos
    /// por hash de la semilla. Los trazos son quads emisivos montados sobre la cara del cuerpo
    /// (z local +0,084). El cartel horizontal escribe 5 o 6 caracteres a lo ancho; el vertical
    /// apila 4 caracteres. Todo el neón de un color va a la misma lista: un solo dibujo por color.
    /// </summary>
    private static void AddSignNeon(StreetBuilder street, Vector3 position, float yaw, int colorIndex, bool vertical, uint seed)
    {
        var verts = street.SignNeon[colorIndex];
        float usableW = vertical ? 0.30f : 1.08f;
        float usableH = vertical ? 1.08f : 0.30f;
        float halfW = usableW * 0.5f, halfH = usableH * 0.5f;
        const float z = 0.084f;
        Vector3 normal = RotateYLocal(Vector3.UnitZ, yaw);

        void Stroke(float cx, float cy, float hx, float hy)
        {
            Vector3 a = position + RotateYLocal(new Vector3(cx - hx, cy - hy, z), yaw);
            Vector3 b = position + RotateYLocal(new Vector3(cx + hx, cy - hy, z), yaw);
            Vector3 c = position + RotateYLocal(new Vector3(cx + hx, cy + hy, z), yaw);
            Vector3 d = position + RotateYLocal(new Vector3(cx - hx, cy + hy, z), yaw);
            AddQuad(verts, a, b, c, d, normal);
        }

        // Marco de tubo, apenas adentro del borde.
        const float frameT = 0.014f;
        Stroke(0f, halfH - frameT, halfW - frameT, frameT);
        Stroke(0f, -halfH + frameT, halfW - frameT, frameT);
        Stroke(-halfW + frameT, 0f, frameT, halfH - frameT * 4f);
        Stroke(halfW - frameT, 0f, frameT, halfH - frameT * 4f);

        int chars = vertical ? 4 : 5 + (int)(seed % 2u);
        float padW = vertical ? 0.045f : 0.075f;
        float padH = vertical ? 0.075f : 0.045f;
        float areaW = usableW - padW * 2f - frameT * 2f;
        float areaH = usableH - padH * 2f - frameT * 2f;
        float cellW = vertical ? areaW : areaW / chars;
        float cellH = vertical ? areaH / chars : areaH;
        float strokeT = MathF.Max(0.016f, MathF.Min(cellW, cellH) * 0.085f);
        float ht = strokeT * 0.5f;

        for (int ch = 0; ch < chars; ch++)
        {
            float ccx = vertical ? 0f : -areaW * 0.5f + cellW * (ch + 0.5f);
            float ccy = vertical ? areaH * 0.5f - cellH * (ch + 0.5f) : 0f;
            uint mask = MixSign(seed ^ ((uint)ch * 2654435761u + 0x9E3779B9u)) & 0x7Fu;
            if (BitOperations.PopCount(mask) < 3) mask |= 0x09u;
            float gx = cellW * 0.34f, gy = cellH * 0.34f;

            void Seg(float x0, float y0, float x1, float y1)
            {
                if (MathF.Abs(y0 - y1) < 1e-4f)
                    Stroke(ccx + (x0 + x1) * 0.5f * gx, ccy + y0 * gy, MathF.Abs(x1 - x0) * gx * 0.5f + ht, ht);
                else
                    Stroke(ccx + x0 * gx, ccy + (y0 + y1) * 0.5f * gy, ht, MathF.Abs(y1 - y0) * gy * 0.5f + ht);
            }

            if ((mask & 0x01u) != 0) Seg(-0.78f, 0.82f, 0.78f, 0.82f);    // arriba
            if ((mask & 0x02u) != 0) Seg(0.82f, 0.82f, 0.82f, 0.04f);     // derecha arriba
            if ((mask & 0x04u) != 0) Seg(0.82f, 0.04f, 0.82f, -0.82f);    // derecha abajo
            if ((mask & 0x08u) != 0) Seg(-0.78f, -0.82f, 0.78f, -0.82f);  // abajo
            if ((mask & 0x10u) != 0) Seg(-0.82f, -0.82f, -0.82f, 0.04f);  // izquierda abajo
            if ((mask & 0x20u) != 0) Seg(-0.82f, 0.04f, -0.82f, 0.82f);   // izquierda arriba
            if ((mask & 0x40u) != 0) Seg(-0.78f, 0.04f, 0.78f, 0.04f);    // medio
        }
    }

    private static IReadOnlyList<SceneInstance> CarPlacements() => new[]
    {
        // El auto héroe: estacionado contra la vereda derecha, apenas abierto hacia la calle. Está a
        // la DERECHA del recorrido del tramo 1 a propósito: la cámara pasa por el carril izquierdo y
        // el auto entra en cuadro de costado, sin que el travelling se le meta adentro (ver CameraAt).
        Placed(new Vector3(3.2f, 0f, HeroCarZ), 0.30f, 1f)
    };

    /// <summary>
    /// El resto de los autos: modelos glTF reales con sus texturas PBR (sedán, furgoneta, compacto
    /// claro, taxi y compacto azul), cada uno con su propia silueta y su propio color. Reemplazan al
    /// auto cubierto repetido cuatro veces.
    /// </summary>
    private static readonly (string Slug, string Label, Vector3 Position, float Yaw)[] CarModels =
    {
        ("car_sedan", "sedán", new Vector3(-3.05f, 0f, HeroCarZ + 24f), 0f),
        ("car_van", "furgoneta", new Vector3(3.15f, 0f, HeroCarZ + 46f), MathF.PI),
        ("car_hot_hatch", "compacto rojo", new Vector3(-3.10f, 0f, HeroCarZ + 70.5f), 0f),
        ("car_taxi", "taxi", new Vector3(3.20f, 0f, HeroCarZ + 93f), MathF.PI),
        ("car_fastback", "fastback", new Vector3(-3.10f, 0f, HeroCarZ + 113f), 0f),
        ("car_fastback", "fastback gris", new Vector3(-3.08f, 0f, HeroCarZ + 36.5f), 0f)
    };

    // ---- Optimización de los autos: el interior no se ve ----

    /// <summary>Materiales del interior de los autos de vinish.dev (asientos, tablero, alfombras,
    /// fundas, volante). El vidrio del motor es opaco (no usa el alfa del glTF), así que nada de eso
    /// se ve: dibujarlo costaba ~15-20 % de los triángulos de cada auto y una docena de dibujos
    /// extra por auto en la pasada principal y en la de sombras.</summary>
    private static readonly HashSet<string> CarInteriorMaterials = new(StringComparer.OrdinalIgnoreCase)
    {
        "Skin", "Carpet", "Headliner", "Headliner_Dark", "Seat", "Seat_Insert", "Seat_Cloth", "Seat_Cream",
        "Seat_Insert_Cream", "Wood", "Screens", "Screen_Edge", "Speaker", "Belt", "Belt_Red", "Pedal",
        "Floor", "Ply", "Carton", "Crate", "Tape", "Labels", "Lining", "Lining_Grey", "Lining_Dark",
        "Grab"
    };

    private static bool KeepCarExterior(string nodeName, string materialName) =>
        !nodeName.StartsWith("Steering", StringComparison.OrdinalIgnoreCase) &&
        !CarInteriorMaterials.Contains(materialName);

    // ---- Props del set (Poly Haven, CC0): detalles reales sobre la vereda y la calzada ----

    /// <summary>Fila de tachos de metal contra la fachada: el modelo mide 1,85 m de ancho, así que
    /// gira 90° para correr a lo largo de la vereda.</summary>
    private static IReadOnlyList<SceneInstance> TrashCanPlacements() => new[]
    {
        Placed(new Vector3(7.72f, KerbHeight, 14.6f), MathF.PI * 0.5f, 1f),
        Placed(new Vector3(-7.72f, KerbHeight, 48.2f), -MathF.PI * 0.5f, 1f),
        Placed(new Vector3(7.72f, KerbHeight, 84.5f), MathF.PI * 0.5f, 1f),
        Placed(new Vector3(-7.72f, KerbHeight, 121f), -MathF.PI * 0.5f, 1f)
    };

    private static IReadOnlyList<SceneInstance> UtilityBoxPlacements() => new[]
    {
        Placed(new Vector3(7.98f, KerbHeight, 21.5f), 0f, 1f),
        Placed(new Vector3(-7.98f, KerbHeight, 57.5f), 0f, 1f),
        Placed(new Vector3(7.98f, KerbHeight, 72.0f), 0f, 1f)
    };

    private static IReadOnlyList<SceneInstance> UtilityBoxBigPlacements() => new[]
    {
        Placed(new Vector3(-7.92f, KerbHeight, 33.5f), 0f, 1f),
        Placed(new Vector3(7.92f, KerbHeight, 106.5f), 0f, 1f)
    };

    private static IReadOnlyList<SceneInstance> PlanterPlacements() => new[]
    {
        Placed(new Vector3(7.85f, KerbHeight, 9.2f), 0f, 1f),
        Placed(new Vector3(-7.85f, KerbHeight, 28.5f), 0f, 1f),
        Placed(new Vector3(7.85f, KerbHeight, 60.5f), 0f, 1f),
        Placed(new Vector3(-7.85f, KerbHeight, 92.5f), 0f, 1f)
    };

    /// <summary>Bancos contra la fachada: el modelo mide 4,3 m de ancho, así que corre a lo largo.</summary>
    private static IReadOnlyList<SceneInstance> BenchPlacements() => new[]
    {
        Placed(new Vector3(7.72f, KerbHeight, 41.5f), MathF.PI * 0.5f, 1f),
        Placed(new Vector3(-7.72f, KerbHeight, 66.5f), -MathF.PI * 0.5f, 1f)
    };

    /// <summary>Bolsas de basura SIEMPRE junto a un tacho (ver <see cref="TrashCanPlacements"/>):
    /// una o dos al lado de cada fila, apoyadas contra la fachada, nunca sueltas en medio de la vereda.</summary>
    private static IReadOnlyList<SceneInstance> TrashBagPlacements() => new[]
    {
        Placed(new Vector3(7.45f, KerbHeight, 16.1f), 0.3f, 1f),
        Placed(new Vector3(7.35f, KerbHeight, 16.6f), 1.4f, 0.9f),
        Placed(new Vector3(-7.48f, KerbHeight, 49.7f), -0.5f, 1f),
        Placed(new Vector3(7.40f, KerbHeight, 86.0f), 0.9f, 0.95f),
        Placed(new Vector3(-7.40f, KerbHeight, 122.5f), 0.4f, 1f)
    };

    /// <summary>Apliques industriales en la pared, por encima de las vidrieras y lejos de carteles.</summary>
    private static IReadOnlyList<SceneInstance> WallSconcePlacements()
    {
        var instances = new List<SceneInstance>();
        float[] zs = { 12.5f, 21.5f, 38.5f, 57.5f, 69.5f, 81.5f, 99.5f, 108.5f };
        for (int i = 0; i < zs.Length; i++)
        {
            float side = i % 2 == 0 ? 1f : -1f;
            float yaw = side > 0 ? -MathF.PI * 0.5f : MathF.PI * 0.5f;
            instances.Add(Placed(new Vector3(side * (FacadeOffset - 0.02f), 2.95f, zs[i]), yaw, 1f));
        }
        return instances;
    }

    /// <summary>
    /// Escaleras de incendio del kit, montadas sobre cuatro frentes del recorrido. Se eligen filas de
    /// cuatro pisos o más para que la escalera (9,2 m con el escalado) no asome por encima del
    /// antepecho, y posiciones Z lejos de los carteles, los faroles de pared y los cables: una
    /// escalera atravesando un cartel de neón se lee como un error de armado, no como una calle.
    /// </summary>
    private static IReadOnlyList<SceneInstance> FireEscapePlacements(IReadOnlyList<NeonFacade.FacadeRow> rows)
    {
        var placements = new List<SceneInstance>(FireEscapeTargets.Length);
        const float scale = 0.94f;

        foreach (var target in FireEscapeTargets)
        {
            var row = rows
                .Where(r => r.Side == target.Side && r.Floors >= 4 &&
                            target.Z > r.Z0 + 2.3f && target.Z < r.Z1 - 2.3f)
                .OrderBy(r => MathF.Abs((r.Z0 + r.Z1) * 0.5f - target.Z))
                .FirstOrDefault();
            if (row.Floors < 4) continue;

            float yaw = row.Side > 0f ? -MathF.PI * 0.5f : MathF.PI * 0.5f;
            // El fondo de la escalera (z local −0,78) queda apenas dentro del plano del frente; el
            // resto vuela sobre la vereda, como una escalera de verdad.
            float x = row.Side * (FacadeOffset - 0.78f * scale);
            placements.Add(Placed(new Vector3(x, 2.35f, target.Z), yaw, scale));
        }
        return placements;
    }

    /// <summary>
    /// Posiciones elegidas contra el plano real de la cuadra (ver los centros de fila en
    /// LayoutBuildings): lejos de los carteles, los faroles de pared y los cables que cruzan. Se
    /// usan para colocar las escaleras y, en <see cref="NeonShadowCasters"/>, para su oclusión.
    /// </summary>
    private static readonly (float Side, float Z)[] FireEscapeTargets =
        { (-1f, 6f), (1f, 33.5f), (-1f, 47f), (1f, 67.5f) };

    /// <summary>Hidrantes junto al cordón (los mismos que arma <see cref="BuildUrbanDetails"/>).</summary>
    private static readonly (float Side, float Z)[] HydrantPoints =
        { (-1f, HeroCarZ + 2f), (1f, HeroCarZ + 39f) };

    // ---- Faroles: poste sobre la vereda y lámpara de pared sobre la fachada ----
    //
    // Son DOS modelos distintos y hasta ahora se colocaban como si fueran el mismo. street_lamp_01 es un
    // poste con su linterna arriba (caja local de 0 a 3,87 m, con su base). street_lamp_02 es un farol
    // DE PARED: su caja cuelga 0,39 m POR DEBAJO del anclaje y su brazo sale 0,81 m hacia su +Z. Plantado
    // a nivel de calle —como estaba, y encima en el mismo z que un poste— el brazo entraba en la vereda y
    // la atravesaba de lado a lado. Acá el poste va en la vereda y la lámpara va montada en el frente.

    /// <summary>Cuánto entra el poste en la vereda (que va de 5,0 a 8,4 m del eje).</summary>
    private const float PostLampInset = 1.15f;
    private const float PostLampSpacing = 17f;

    /// <summary>Altura a la que se ancla el brazo de la lámpara de pared, y cada cuánto se repite.</summary>
    private const float WallLampSpacing = 34f;
    private const float WallLampHeight = 3.30f;

    /// <summary>Anclaje apenas por delante del plano del frente: pegado a la pared la placa del brazo
    /// pelearía z con el ladrillo (las dos superficies en el mismo plano).</summary>
    private const float WallLampOffset = FacadeOffset - 0.04f;

    /// <summary>Altura de la linterna del POSTE en el mundo: el modelo la tiene a 3,32 m sobre su base,
    /// que va apoyada en la vereda.</summary>
    private const float PostLampLanternHeight = KerbHeight + 3.32f;

    /// <summary>
    /// Los postes de la calle. Van sobre la vereda cada 17 m y alternando la vereda (el de la derecha
    /// corre 6 m): dos hileras enfrentadas a la misma altura delatarían la simetría desde el primer plano.
    /// </summary>
    private static IReadOnlyList<SceneInstance> PostLampPlacements()
    {
        var instances = new List<SceneInstance>();
        for (float z = StreetStart + 12f; z < StreetStart + StreetLength - 12f; z += PostLampSpacing)
        {
            foreach (float side in new[] { -1f, 1f })
            {
                float x = side * (RoadHalfWidth + PostLampInset);
                float yaw = side > 0 ? MathF.PI * 0.5f : -MathF.PI * 0.5f;
                instances.Add(Placed(new Vector3(x, KerbHeight, z + (side > 0 ? 6f : 0f)), yaw, 1f));
            }
        }
        return instances;
    }

    /// <summary>
    /// Faroles de PARED montados en el frente, entre los postes y por encima de la cabeza del que pasa.
    /// El giro deja el +Z del modelo (su brazo) apuntando al CENTRO de la calle, así que la linterna
    /// queda colgando sobre la vereda a 2,9 m del piso y no atravesada en el paso.
    /// </summary>
    private static IReadOnlyList<SceneInstance> WallLampPlacements()
    {
        var instances = new List<SceneInstance>();
        for (float z = StreetStart + 12f + 8.5f; z < StreetStart + StreetLength - 12f; z += WallLampSpacing)
        {
            foreach (float side in new[] { -1f, 1f })
            {
                // Para la vereda izquierda el centro de la calle cae hacia +X (giro +90°) y para la
                // derecha hacia −X (giro −90°).
                float yaw = side > 0 ? -MathF.PI * 0.5f : MathF.PI * 0.5f;
                instances.Add(Placed(
                    new Vector3(side * WallLampOffset, WallLampHeight, z + (side > 0 ? 6f : 0f)), yaw, 1f));
            }
        }
        return instances;
    }

    // =========================================================================================
    // Luces y sombras de la escena
    // =========================================================================================

    /// <summary>
    /// Luces puntuales: los faroles (cálidos, colgando sobre la calle) y los carteles de neón
    /// (saturados, pegados al frente de las fachadas). Son DATO de la escena, y el shader las aplica
    /// igual en las cuatro APIs. Máximo <see cref="SceneDefinition.MaxPointLights"/>.
    /// </summary>
    private static IReadOnlyList<ScenePointLight> NeonLights()
    {
        var lights = new List<ScenePointLight>();

        // Los faroles alumbran desde DONDE ESTÁN: cada luz cae en la linterna de un poste de verdad
        // (ver PostLampPlacements: los postes de la izquierda están en z = -6 + 17k y los de la derecha
        // en z = 0 + 17k). Antes había solo TRES luces en los primeros 55 m: el resto de la vereda
        // quedaba solo con luz ambiente (sin charcos de luz ni reflejos de farol), que es por lo que
        // el piso parecía una textura plana sin iluminación dinámica. Ahora va una luz por parada,
        // alternando vereda, de punta a punta de la calle.
        for (int i = 0; i < 11 && lights.Count < SceneDefinition.MaxPointLights - 4; i++)
        {
            float z = StreetStart + 12f + i * PostLampSpacing;
            float side = i % 2 == 0 ? -1f : 1f;
            float lampZ = z + (side > 0 ? 6f : 0f);
            lights.Add(new ScenePointLight(
                new Vector3(side * (RoadHalfWidth + PostLampInset), PostLampLanternHeight, lampZ),
                new Vector3(1.0f, 0.80f, 0.58f), 27f, 27f));
        }

        // Los carteles tiran su color sobre el frente: son la mitad de la identidad de la calle.
        for (int i = 0; i < SignLayout.Length && lights.Count < SceneDefinition.MaxPointLights; i++)
        {
            var sign = SignLayout[i];
            if (sign.Z > HeroCarZ + 30f) continue;      // los del fondo no entran en el presupuesto
            lights.Add(new ScenePointLight(
                new Vector3(sign.Side * (FacadeOffset - 0.85f), sign.Y, sign.Z),
                SignColors[sign.Color], 13f - i * 0.9f, 14f));
        }

        return lights;
    }

    /// <summary>
    /// Ocultadores de la oclusión ambiental (y sombras analíticas de respaldo): esferas
    /// (xyz = centro, w = radio) de los objetos que apoyan contra el piso. El shader las usa en
    /// <c>AmbientOcclusion</c> para tapar el cielo que recibe el piso alrededor de los autos, las
    /// cajas y los postes: es lo que los apoya en el mundo en vez de dejarlos flotar.
    /// Cupo: SceneDefinition.MaxShadowCasters (16).
    /// </summary>
    private static IReadOnlyList<Vector4> NeonShadowCasters()
    {
        var casters = new List<Vector4>(SceneDefinition.MaxShadowCasters);
        void Add(Vector3 center, float radius)
        {
            if (casters.Count < SceneDefinition.MaxShadowCasters) casters.Add(new Vector4(center, radius));
        }

        // Autos estacionados: el cubierto y los cinco modelos PBR. Son seis esferas; el cupo de 64
        // queda justo con el resto de los ocultadores.
        foreach (var car in CarPlacements())
            Add(new Vector3(car.PositionScale.X, 1.0f, car.PositionScale.Z), 2.6f);
        foreach (var car in CarModels)
            Add(car.Position + new Vector3(0f, 1.0f, 0f), car.Slug == "car_van" ? 2.8f : 2.5f);

        // Faroles de poste: la base y el fuste tapan cielo contra la vereda y la pared de atrás.
        foreach (var lamp in PostLampPlacements())
            Add(new Vector3(lamp.PositionScale.X, 1.9f, lamp.PositionScale.Z), 0.50f);

        // Faroles de pared: el brazo y la linterna hacen contacto contra el frente.
        foreach (var lamp in WallLampPlacements())
            Add(new Vector3(lamp.PositionScale.X, 2.6f, lamp.PositionScale.Z), 0.55f);

        // Escaleras de incendio montadas sobre la fachada.
        foreach (var target in FireEscapeTargets)
            Add(new Vector3(target.Side * (FacadeOffset - 0.9f), 3.2f, target.Z), 1.60f);

        // Carteles de neón: el cuerpo y el panel oscurecen el ladrillo que tienen detrás.
        foreach (var sign in SignLayout)
        {
            float x = sign.Side * (FacadeOffset - (sign.Projecting ? 0.80f : 0.28f));
            Add(new Vector3(x, sign.Y, sign.Z), sign.Projecting ? 0.85f : 0.75f);
        }

        // Hidrantes junto al cordón.
        foreach (var hydrant in HydrantPoints)
            Add(new Vector3(hydrant.Side * (RoadHalfWidth + 0.42f), 0.55f, hydrant.Z), 0.38f);

        return casters;
    }

    // ---- Carteles de neón: dónde y de qué color (es la identidad de la calle) ----

    private static readonly (float Z, float Side, float Y, int Color, bool Vertical, bool Projecting)[] SignLayout =
    {
        // La Y los pone a la altura de un cartel DE VERDAD: arriba de la vidriera del local (que llega a
        // 3,05 m) y abajo del primer piso. Los verticales salen un poco más arriba porque van montados
        // contra la fachada y se leen desde lejos. Antes colgaban a media pared, a 5 o 6 m, y a ese
        // tamaño flotaban sobre el ladrillo sin pertenecer a nada.
        // El último campo es "sobresale": el cartel va PERPENDICULAR al frente, colgado sobre la
        // vereda. Son los que leen una calle comercial de verdad desde cualquier punto —de costado
        // se ve el canto, así que no se leen como un rectángulo pintado sobre el ladrillo— y son la
        // razón de que los verticales vayan más arriba: cuelgan por encima de la cabeza del que pasa.
        (-6.5f, -1f, 4.00f, 0, false, false),
        (3.0f, 1f, 3.60f, 1, false, false),
        (9.5f, 1f, 5.60f, 2, true, true),
        (17.0f, -1f, 4.20f, 0, false, false),
        (26.0f, 1f, 4.40f, 1, true, false),
        (33.0f, -1f, 3.80f, 2, false, false),
        (44.0f, 1f, 4.30f, 0, false, false),
        (52.0f, -1f, 5.40f, 1, true, true),
        (62.0f, 1f, 3.90f, 2, false, false),
        (74.0f, -1f, 4.10f, 0, false, false)
    };

    private static readonly Vector3[] SignColors =
    {
        new(1.00f, 0.06f, 0.55f),   // magenta
        new(0.10f, 0.72f, 1.00f),   // cian
        new(1.00f, 0.52f, 0.08f)    // ámbar
    };

    /// <summary>
    /// Cuelga los carteles del frente: el CUERPO oscuro contra la pared y el PANEL encendido montado
    /// adentro, separados lo suficiente como para que su propia sombra los despegue del ladrillo, con
    /// dos tirantes que los sostienen (los tirantes van a la malla de herrajes: un cartel que flota se
    /// lee como un error).
    /// </summary>
    private static void BuildSigns(StreetBuilder street)
    {
        for (int signIndex = 0; signIndex < SignLayout.Length; signIndex++)
        {
            var sign = SignLayout[signIndex];
            float yaw = sign.Side > 0f ? -MathF.PI * 0.5f : MathF.PI * 0.5f;
            // Los que sobresalen giran 90° más: el panel pasa a mirar a lo largo de la calle y su ancho
            // sale del frente hacia la vereda.
            if (sign.Projecting) yaw += MathF.PI * 0.5f;
            float x = sign.Side * (FacadeOffset - (sign.Projecting ? 0.80f : 0.28f));
            var color = SignColors[sign.Color];
            var position = new Vector3(x, sign.Y, sign.Z);

            // El cuerpo: chapa oscura que se tiñe apenas con el color del cartel, como si la luz del
            // propio aviso cayera sobre su marco.
            var bodyTint = new Vector3(0.050f, 0.053f, 0.062f) + color * 0.14f;
            (sign.Vertical ? street.SignBodiesVertical : street.SignBodies).Add(
                Tinted(Placed(position, yaw, 1f), bodyTint, roughness: 0.55f, metallic: 0.35f));

            // Las letras de neón: tubos geométricos sobre la cara del cuerpo (ver AddSignNeon).
            AddSignNeon(street, position, yaw, sign.Color, sign.Vertical, (uint)(signIndex * 7919 + 17));
            AddHalo(street.Halos, InFrontOfSign(position), sign.Vertical ? 0.85f : 0.80f, color, 0.20f);

            if (sign.Projecting)
            {
                // Sobresale: una ménsula que sale de la pared por arriba del cartel y una varilla
                // diagonal de refuerzo, que es lo que sostiene un cartel colgado de verdad.
                float armY = sign.Y + SignBodyHalfHeight + 0.10f;
                AddTube(street.Metal,
                    new Vector3(sign.Side * FacadeOffset, armY, sign.Z),
                    new Vector3(x + sign.Side * 0.10f, armY, sign.Z), 0.03f);
                AddTube(street.Metal,
                    new Vector3(sign.Side * (FacadeOffset - 0.06f), sign.Y, sign.Z),
                    new Vector3(sign.Side * (FacadeOffset - 0.52f), armY, sign.Z), 0.022f);
            }
            else
            {
                // Tirantes: dos por cartel, del borde de arriba a la pared. Van POR DETRÁS del cuerpo, así
                // que lo que se ve es la ménsula, no el tubo colgado del aire.
                float half = sign.Vertical ? 0.20f : 0.44f;
                foreach (float offset in new[] { -half, half })
                {
                    AddTube(street.Metal,
                        new Vector3(sign.Side * FacadeOffset, sign.Y + 0.22f, sign.Z + offset),
                        new Vector3(x - sign.Side * 0.06f, sign.Y + 0.22f, sign.Z + offset), 0.026f);
                }
            }
        }
    }

    // =========================================================================================
    // Cámara: un plano secuencia en tres planos encadenados
    // =========================================================================================

    /// <summary>
    /// Travelling de 60 s en TRES planos encadenados, función pura del tiempo (dos corridas de la
    /// misma duración recorren exactamente el mismo camino, que es lo que permite comparar):
    ///
    /// 1. 0–17 s · dolly bajo a 1,15 m POR EL CARRIL IZQUIERDO, que pasa al auto héroe por la izquierda
    ///    y lo deja de costado en cuadro (el auto está en x = +3,2 y la cámara no pasa de x = -1,4).
    /// 2. 17–38 s · sube a 5,4 m y se abre hacia las fachadas, que es donde se ve el trabajo de
    ///    ventanas, balcones y cornisas.
    /// 3. 38–60 s · plano general alto y lento calle abajo, con los faroles en fila y las azoteas.
    ///
    /// La trayectoria se mantiene dentro de |x| ≤ 5,6 (fuera de faroles a 6,15 y de fachadas a 8,4) y
    /// arriba de los autos desde el tramo 2: ningún plano puede atravesar geometría, que era el
    /// defecto del recorrido viejo (entraba en el auto a los ~9 s).
    /// </summary>
    private static (Vector3 Eye, Vector3 Target) CameraAt(double seconds)
    {
        float t = (float)Math.Clamp(seconds, 0, 120);

        // Tramo 1: junto al auto, por el carril izquierdo.
        if (t < 17f)
        {
            float k = Ease(t / 17f);
            var eye = new Vector3(Lerp(-2.5f, -1.4f, k), Lerp(1.05f, 1.30f, k), Lerp(-4.5f, 19f, k));
            var target = new Vector3(Lerp(1.7f, 0.8f, k), Lerp(0.95f, 1.20f, k), Lerp(8f, 34f, k));
            return (eye, target);
        }

        // Tramo 2: sube y se abre a las fachadas.
        if (t < 38f)
        {
            float k = Ease((t - 17f) / 21f);
            var eye = new Vector3(Lerp(-1.4f, 1.1f, k), Lerp(1.30f, 5.40f, k), Lerp(19f, 33f, k));
            var target = new Vector3(Lerp(0.8f, -3.4f, k), Lerp(1.20f, 6.30f, k), Lerp(34f, 45f, k));
            return (eye, target);
        }

        // Tramo 3: plano general calle abajo.
        float w = Ease(Math.Min(1f, (t - 38f) / 22f));
        var wide = new Vector3(Lerp(1.1f, 0.3f, w), Lerp(5.40f, 7.20f, w), Lerp(33f, 46f, w));
        var aim = new Vector3(Lerp(-3.4f, -0.9f, w), Lerp(6.30f, 3.60f, w), Lerp(45f, 98f, w));
        return (wide, aim);
    }

    /// <summary>Arranque y frenada suaves (smoothstep): un travelling lineal se siente a máquina.</summary>
    private static float Ease(float k)
    {
        k = Math.Clamp(k, 0f, 1f);
        return k * k * (3f - 2f * k);
    }

    private static float Lerp(float from, float to, float k) => from + (to - from) * k;

    // =========================================================================================
    // Geometría propia (con UV: es lo que permite texturizar con materiales reales)
    // =========================================================================================

    private static SceneInstance Identity() => new(Vector4.Zero with { W = 1f }, Vector4.Zero);

    /// <summary>Instancia en el piso: la altura la pone el que llama (los modelos se apoyan con su
    /// caja local, ver <see cref="GltfModel.Min"/>).</summary>
    private static SceneInstance Placed(Vector3 position, float yaw, float scale, float parameter = 0f) =>
        new(new Vector4(position, scale), new Vector4(yaw, 0f, SceneDefinition.KindTextured, parameter));

    /// <summary>
    /// Fuerza de emisión de los carteles. BAJA a propósito: el tonemapping es ACES, que desatura lo
    /// que le entra saturado —a 3,2 el magenta salía blanco—, así que el neón no se hace más brillante
    /// subiéndole la emisión sino dejándola cerca de 1 y dándole el color puro.
    /// </summary>
    private const float SignGlow = 0.68f;

    /// <summary>
    /// Instancia con tinta propia y fuerzas de material EXPLÍCITAS. Ojo con la trampa: el horneado de
    /// la malla solo completa los vectores que quedaron en cero (ver <c>SceneDefinition.Bake</c>), y
    /// cero es un valor válido — un material con la rugosidad en cero es un espejo.
    /// </summary>
    private static SceneInstance Tinted(
        SceneInstance instance, Vector3 tint, float roughness = 1f, float metallic = 0f, float glow = 0f) =>
        instance with
        {
            MaterialTint = new Vector4(tint, 1f),
            MaterialParams = new Vector4(1f, roughness, metallic, glow)
        };

    /// <summary>Quad con normal y UV: la UV se escala por <paramref name="uvPerMeter"/> repeticiones
    /// por metro (el material repite su textura).</summary>
    private static void AddQuad(
        List<SceneVertex> vertices, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal, float uvPerMeter = 0f)
    {
        Vector2 uvA = Vector2.Zero, uvB = Vector2.Zero, uvC = Vector2.Zero, uvD = Vector2.Zero;
        if (uvPerMeter > 0f)
        {
            // La UV se deriva de la posición en el PLANO del quad: así una pared texturada repite la
            // textura cada 1/uvPerMeter metros sin que nadie tenga que numerar los tramos.
            // La V va CONTRA el eje "arriba" del quad a propósito: el bitmap se sube con la fila 0
            // = V 0 = ARRIBA de la imagen, así que con la V hacia arriba la foto de un ladrillo
            // quedaba cabeza abajo. Con la V hacia abajo la textura se lee en el mismo orden en el
            // que se mira la pared (y es la convención de las UV de glTF, que es la que asumen los
            // mapas de normales de los modelos).
            Vector3 right = Vector3.Normalize(SafeDirection(a, b));
            Vector3 up = Vector3.Normalize(SafeDirection(b, c));
            uvA = new Vector2(Vector3.Dot(a, right), -Vector3.Dot(a, up)) * uvPerMeter;
            uvB = new Vector2(Vector3.Dot(b, right), -Vector3.Dot(b, up)) * uvPerMeter;
            uvC = new Vector2(Vector3.Dot(c, right), -Vector3.Dot(c, up)) * uvPerMeter;
            uvD = new Vector2(Vector3.Dot(d, right), -Vector3.Dot(d, up)) * uvPerMeter;
        }

        vertices.Add(new SceneVertex(a, normal) { Uv = uvA });
        vertices.Add(new SceneVertex(b, normal) { Uv = uvB });
        vertices.Add(new SceneVertex(c, normal) { Uv = uvC });
        vertices.Add(new SceneVertex(a, normal) { Uv = uvA });
        vertices.Add(new SceneVertex(c, normal) { Uv = uvC });
        vertices.Add(new SceneVertex(d, normal) { Uv = uvD });
    }

    /// <summary>Caja centrada con las seis caras texturadas (UV por cara, en metros).</summary>
    private static void AddBox(List<SceneVertex> vertices, Vector3 center, Vector3 halfExtents, float uvPerMeter = 0f)
    {
        float x = halfExtents.X, y = halfExtents.Y, z = halfExtents.Z;
        Vector3 c0 = center + new Vector3(-x, -y, -z);
        Vector3 c1 = center + new Vector3(x, -y, -z);
        Vector3 c2 = center + new Vector3(x, y, -z);
        Vector3 c3 = center + new Vector3(-x, y, -z);
        Vector3 c4 = center + new Vector3(-x, -y, z);
        Vector3 c5 = center + new Vector3(x, -y, z);
        Vector3 c6 = center + new Vector3(x, y, z);
        Vector3 c7 = center + new Vector3(-x, y, z);

        AddQuad(vertices, c4, c5, c6, c7, Vector3.UnitZ, uvPerMeter);      // frente (+Z)
        AddQuad(vertices, c1, c0, c3, c2, -Vector3.UnitZ, uvPerMeter);     // atrás (-Z)
        AddQuad(vertices, c0, c4, c7, c3, -Vector3.UnitX, uvPerMeter);     // izquierda (-X)
        AddQuad(vertices, c5, c1, c2, c6, Vector3.UnitX, uvPerMeter);      // derecha (+X)
        AddQuad(vertices, c7, c6, c2, c3, Vector3.UnitY, uvPerMeter);      // arriba (+Y)
        AddQuad(vertices, c0, c1, c5, c4, -Vector3.UnitY, uvPerMeter);     // abajo (-Y)
    }

    /// <summary>Caja entre dos esquinas. Al armar fachadas se piensa en "de acá hasta allá", no en
    /// centro y semiextensión.</summary>
    private static void AddSlab(List<SceneVertex> vertices, Vector3 min, Vector3 max, float uvPerMeter = 0f) =>
        AddBox(vertices, (min + max) * 0.5f, (max - min) * 0.5f, uvPerMeter);

    /// <summary>Igual que <see cref="AddSlab"/> pero por CARAS: evita armar el mínimo/máximo a mano en
    /// los locales, donde el eje X cambia de signo según la vereda y es fácil equivocarse.</summary>
    private static void AddSpan(
        List<SceneVertex> vertices, float xA, float xB, float y0, float y1, float z0, float z1,
        float uvPerMeter = 0f) =>
        AddSlab(vertices,
            new Vector3(MathF.Min(xA, xB), y0, MathF.Min(z0, z1)),
            new Vector3(MathF.Max(xA, xB), y1, MathF.Max(z0, z1)), uvPerMeter);

    /// <summary>
    /// Tubo recto de cuatro caras entre dos puntos: bajantes, cables y bolardos. Es lo que da líneas
    /// VERTICALES y horizontales largas, que es de lo que está hecha una calle de verdad.
    /// </summary>
    private static void AddTube(List<SceneVertex> vertices, Vector3 from, Vector3 to, float radius)
    {
        var axis = to - from;
        if (axis.LengthSquared() < 1e-9f) return;
        axis = Vector3.Normalize(axis);

        var helper = MathF.Abs(axis.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY;
        var u = Vector3.Normalize(Vector3.Cross(axis, helper)) * radius;
        var v = Vector3.Normalize(Vector3.Cross(axis, u)) * radius;

        Span<Vector3> ring = stackalloc Vector3[4];
        ring[0] = u;
        ring[1] = v;
        ring[2] = -u;
        ring[3] = -v;

        for (int i = 0; i < 4; i++)
        {
            var offsetA = ring[i];
            var offsetB = ring[(i + 1) & 3];
            if (offsetA.LengthSquared() < 1e-12f || offsetB.LengthSquared() < 1e-12f) continue;

            var normal = Vector3.Normalize(offsetA + offsetB);
            AddQuad(vertices, from + offsetA, to + offsetA, to + offsetB, from + offsetB, normal, FittingRepeat);
        }
    }

    private static Vector3 SafeDirection(Vector3 from, Vector3 to)
    {
        var delta = to - from;
        return delta.LengthSquared() < 1e-8f ? Vector3.UnitX : delta;
    }

    private static SceneTextureSource? Texture(string root, string slug, string channel)
    {
        string directory = Path.Combine(root, "textures", slug);
        if (!Directory.Exists(directory)) return null;

        // El nombre del archivo lo pone Poly Haven con el canal adentro ("asphalt_01_diff_1k.jpg",
        // "brick_wall_001_diffuse_1k.jpg", ...): se busca por el canal en vez de adivinar el sufijo.
        foreach (var file in Directory.EnumerateFiles(directory, "*.jpg"))
        {
            string name = Path.GetFileName(file).ToLowerInvariant();
            bool matches = channel switch
            {
                "diff" => name.Contains("diff"),
                "nor_gl" => name.Contains("nor"),
                "arm" => name.Contains("arm"),
                _ => name.Contains(channel)
            };
            if (matches) return SceneTextureSource.FromFile(file, srgb: channel == "diff");
        }

        Note($"Falta la textura '{slug}' ({channel}) en el set de assets.");
        return null;
    }

    /// <summary>Descripción de la escena para el informe: qué set de assets usa y de dónde salió.</summary>
    internal static string DescribeAssets()
    {
        var text = new StringBuilder();
        text.Append("assets: set 'neon' (Poly Haven, CC0)");
        return text.ToString();
    }
}
