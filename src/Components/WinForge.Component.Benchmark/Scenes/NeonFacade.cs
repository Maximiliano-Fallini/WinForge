using System.Numerics;

namespace WinForge.Component.Benchmark.Scenes;

/// <summary>
/// La fachada de la calle, armada con los MÓDULOS REALES del kit glTF del set
/// (<c>modular_urban_apartments_facade</c>, Poly Haven CC0) en vez de generar la geometría a mano.
///
/// Cómo es el kit: cada pieza es una PARED de 3 × 3 m autorada en su propia celda de plantilla, y
/// las que tienen un hueco vienen acompañadas por la pieza que lo RELLENA (la ventana o la puerta)
/// con el MISMO sufijo de nombre que la pared (<c>wall_window_centered_large_01</c> ↔
/// <c>window_centered_large_01</c>). Por eso el armado es:
/// <list type="number">
/// <item>cargar el modelo y agrupar las primitivas por NODO (cada nodo es una pieza);</item>
/// <item>quedarse con las paredes PLANAS de 3 × 3 —las esquineras y anguladas traen profundidad y
/// sirven para armar volúmenes, no la superficie del frente— y emparejar cada una con su relleno;</item>
/// <item>teselar la cuadra: una celda de 3 × 3 por columna y por piso, eligiendo un módulo distinto
/// por celda.</item>
/// </list>
///
/// Las piezas se PIVOTAN por la esquina mínima de su pared, así que el relleno cae exactamente en el
/// hueco de esa pared sin que haya que saber de antemano dónde está el agujero: se DESCUBRE agrupando
/// nodos, no con una tabla escrita a mano (si el kit cambia de nombres, el emparejado sigue valiendo
/// para todo lo que respete el prefijo <c>wall_</c>).
///
/// El giro es el MISMO que aplica el vertex shader al colocar (<c>RotateY</c>): por eso la pieza
/// autorada en el plano XY termina siendo la pared del frente, mirando a la calle.
/// </summary>
internal static class NeonFacade
{
    /// <summary>Lado de la celda del kit: las paredes planas miden 3 × 3 m.</summary>
    internal const float Cell = 3f;

    /// <summary>Carpeta del modelo dentro del set (ver <see cref="SceneDefinition.AssetSet"/>).</summary>
    private const string Slug = "modular_urban_apartments_facade";

    /// <summary>
    /// Una fila de fachada: uno de los dos frentes de un edificio, entre sus medianiles. El alto sale
    /// de los pisos (cada piso es una celda del kit), así que la pared nunca queda cortada a mitad.
    /// </summary>
    internal readonly record struct FacadeRow(float Side, float Z0, float Z1, int Floors, float Depth)
    {
        internal float Height => Floors * Cell;
    }

    /// <summary>Equipo de aire acondicionado de fachada: lado de la calle, altura y posición a lo
    /// largo de la cuadra. Solo se anota en un paño de pared libre al lado de una ventana.</summary>
    internal readonly record struct AirConSpot(float Side, float Z, float Y);

    /// <summary>Qué ocupa una celda de planta baja (ver <see cref="Shop"/>).</summary>
    internal enum GroundKind
    {
        /// <summary>Local con vidriera y puerta propia (ver <c>NeonScene.BuildShopfronts</c>).</summary>
        Shop,
        /// <summary>Portal de viviendas: puerta de edificio, escalón y farol (ver <c>BuildPortal</c>).</summary>
        Portal,
        /// <summary>Garaje con persiana metálica (ver <c>BuildGarage</c>).</summary>
        Garage
    }

    /// <summary>
    /// Una pieza de planta baja, en coordenadas de la fila de fachada: qué celdas ocupa, cuál es la de
    /// la puerta y qué estilo tiene. El GENERADOR de fachadas lo necesita para no poner muros del kit
    /// en esas celdas —ahí va la geometría armada a mano (local, portal o garaje)—; el mismo dato lo
    /// usa el armado para saber dónde cae cada celda.
    /// </summary>
    internal readonly record struct Shop(
        int Row, int FirstColumn, int Columns, int DoorColumn, int Style,
        GroundKind Kind = GroundKind.Shop);

    /// <summary>Una pieza del kit: la pared (y su relleno, si lo tiene) con su pivote y su medida.</summary>
    private sealed class Module
    {
        public required string Name { get; init; }
        public required Vector3 Pivot { get; init; }
        public required List<GltfPart> Parts { get; init; }
        public required bool IsDoor { get; init; }
        /// <summary>False solo para los muros CIEGOS del kit: en una calle de noche se leen como un
        /// hueco sin terminar, así que no entran al pool de ventanas (ver <see cref="Build"/>).</summary>
        public bool HasOpening { get; init; }
        public float DoorBottom { get; init; }
        /// <summary>Caja del VIDRIO de la ventana, relativa a la esquina mínima de la pared (la celda):
        /// es lo que necesitan las habitaciones y las cortinas para encajar en el hueco.</summary>
        public bool HasGlass { get; init; }
        public Vector3 GlassMin { get; init; }
        public Vector3 GlassMax { get; init; }
        /// <summary>Ancho que ocupa el relleno de la ventana (marco, alféizar, postigos) dentro de la
        /// celda de 3 m: lo que queda a los costados es pared libre para colgar un equipo de aire.</summary>
        public float BlockMinX { get; init; }
        public float BlockMaxX { get; init; }
    }

    /// <summary>
    /// Materiales que la escena presta para el interior de las ventanas: cortinas, paredes de
    /// habitación por temperatura de luz, muebles en silueta, lámpara y pantalla de TV. Van
    /// agrupados para que <see cref="Build"/> no tenga que conocer el armado de materiales.
    /// </summary>
    internal sealed record InteriorMaterials(
        SceneMaterial Curtain,
        SceneMaterial RoomWarm,
        SceneMaterial RoomCool,
        SceneMaterial RoomTv,
        SceneMaterial Furniture,
        SceneMaterial RoomLamp,
        SceneMaterial TvScreen,
        SceneMaterial RoomFloor,
        SceneMaterial[] Accents);

    /// <summary>
    /// Arma las mallas de las fachadas. Devuelve una lista vacía (y lo anota) si el kit no está: la
    /// escena sigue dibujando el resto en vez de tumbar la corrida por un asset.
    /// </summary>
    internal static IReadOnlyList<SceneMesh> Build(
        string root, IReadOnlyList<FacadeRow> rows, float facadeOffset,
        IReadOnlyList<Shop> shops, Random rng, Action<string> note,
        IReadOnlyList<SceneMaterial>? wallVariants = null, InteriorMaterials? interior = null,
        List<AirConSpot>? airCons = null)
    {
        var meshes = new List<SceneMesh>();
        if (rows.Count == 0) return meshes;

        string path = Path.Combine(root, "models", Slug, Slug + "_1k.gltf");
        if (!File.Exists(path))
        {
            note($"Falta el kit de fachada '{Slug}': la cuadra se arma sin fachadas.");
            return meshes;
        }

        GltfModel model;
        try
        {
            model = GltfModel.Load(path);
        }
        catch (Exception exception)
        {
            note($"No se pudo cargar el kit de fachada '{Slug}' ({exception.GetType().Name}): la cuadra va sin fachadas.");
            return meshes;
        }

        var skipped = new List<string>();
        var modules = MatchModules(GroupByNode(model), skipped);
        if (modules.Count == 0)
        {
            note($"El kit de fachada '{Slug}' no trajo ninguna pared plana de 3 × 3.");
            return meshes;
        }
        if (skipped.Count > 0)
        {
            note($"El kit de fachada trae paredes con hueco y sin relleno ({string.Join(", ", skipped)}): " +
                 $"no entran en la fachada, porque dejarían el interior del edificio a la vista.");
        }

        // Las entradas que trae el kit deben terminar cerca del piso de la celda;
        // algunos módulos llamados door son balcones o tienen el umbral elevado.
        var doors = modules.Where(m => m.IsDoor && MathF.Abs(m.DoorBottom) < 0.20f).ToList();
        // Solo muros CON hueco: el muro ciego (wall_standard_standard_01) deja una pared lisa de 3 × 3
        // en medio de una fachada de ventanas, y a la luz de la calle eso no se lee como un muro a
        // propósito sino como un edificio sin terminar. Si el kit no trajera ninguno con hueco, se
        // cae al pool completo para no quedarse sin fachada.
        var windows = modules.Where(m => !m.IsDoor && m.HasOpening).ToList();
        if (windows.Count == 0) windows = modules.Where(m => m.HasOpening).ToList();
        if (windows.Count == 0) windows = modules;

        // Celdas de planta baja que ocupa un local: no llevan módulo del kit (la vidriera y la puerta
        // las arma NeonScene.BuildShopfronts, en el mismo plano y con el mismo alto de celda).
        var reserved = new HashSet<(int Row, int Column)>();
        var withBays = new bool[rows.Count];
        foreach (var shop in shops)
        {
            if (shop.Row < 0 || shop.Row >= rows.Count) continue;
            withBays[shop.Row] = true;
            for (int column = 0; column < shop.Columns; column++)
                reserved.Add((shop.Row, shop.FirstColumn + column));
        }

        // Una lista de colocaciones por PIEZA Y REVESTIMIENTO: cada primitiva es una malla del motor
        // (dibuja sin índice y con un material por malla) y todas sus celdas viajan como instancias
        // suyas. La pared lleva el revestimiento elegido por el edificio, así que dos edificios con
        // distinto revestimiento usan la misma geometría en dos mallas (una por material).
        var placements = new Dictionary<(GltfPart Part, SceneMaterial? Wall), List<SceneInstance>>();
        InteriorBuilder? interiorBuilder = interior != null ? new InteriorBuilder(interior) : null;

        // El kit trae el vidrio con alphaMode BLEND y una textura oscura. Este motor dibuja los
        // materiales opacos (no hay pase de transparencias), así que ese vidrio salía NEGRO y las
        // ventanas se leían como agujeros vacíos. Acá se reemplaza solo para las piezas de vidrio
        // por un material nocturno: refleja el entorno y, en las ventanas encendidas, emite la
        // tinta cálida o fría que le toca a cada celda. Los marcos y las paredes no se tocan.
        var windowGlass = new SceneMaterial
        {
            Name = "vidrio de fachada",
            Tint = Vector3.One,
            RoughnessScale = 0.10f,
            MetallicScale = 0.50f,
            NormalStrength = 0f,
            Emissive = Vector3.One,
            EmissiveStrength = 0f
        };

        // Revestimientos de pared: el kit trae UN solo material de muro (yeso liso, casi sin detalle)
        // y por eso todos los frentes se leían como paredes planas. Si la escena pasa variantes
        // (ladrillo viejo, ocre, lavado, revoque), cada edificio elige UNA con un hash de su fila;
        // ventanas, marcos y puertas no se tocan.
        var wallMaterials = wallVariants != null && wallVariants.Count > 0 ? wallVariants : null;

        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            // El giro deja el +Z local (el frente de la pieza) mirando al centro de la calle.
            float yaw = row.Side > 0f ? -MathF.PI * 0.5f : MathF.PI * 0.5f;
            float x = row.Side * facadeOffset;
            int columns = Math.Max(1, (int)MathF.Round((row.Z1 - row.Z0) / Cell));
            // Cada edificio conserva un lenguaje de ventanas: variación entre edificios,
            // no una pieza distinta al azar en cada piso y columna.
            var upperModules = new Module[columns];
            for (int column = 0; column < columns; column++)
                upperModules[column] = windows[rng.Next(windows.Count)];
            // Paleta SUAVE: las texturas de pared ya traen su color (ladrillo rojo, ocre, lavado,
            // revoque claro), así que la tinta solo da brillo y temperatura; pintar de verde o azul
            // una pared de ladrillo la aleja de una calle real. Se sigue tomando del RNG para no
            // correr la secuencia con la que se eligen los módulos de ventana.
            Vector3[] palette =
            {
                new(1.05f, 1.00f, 0.94f), new(0.92f, 0.96f, 1.02f),
                new(1.00f, 0.96f, 0.91f), new(0.88f, 0.90f, 0.92f),
                new(1.08f, 1.04f, 0.98f), new(0.96f, 0.94f, 0.92f),
                new(0.97f, 1.00f, 0.96f), new(0.90f, 0.92f, 0.95f)
            };
            var facadeTint = palette[rng.Next(palette.Length)];
            // Revestimiento por EDIFICIO: rotación pareja entre las variantes (ladrillo viejo,
            // ocre, lavado y revoque) para que la cuadra no quede toda del mismo ladrillo. El hash
            // de la fila elegía casi siempre las dos de ladrillo.
            // Rotación pareja entre las tres mamposterías (ladrillo viejo, ocre y lavado). Con el
            // paso 3 y tres variantes, cada lado quedaba siempre con la misma; el paso 1 alterna.
            SceneMaterial? wallMaterial = wallMaterials == null
                ? null
                : wallMaterials[(rowIndex + (row.Side > 0f ? 1 : 0)) % wallMaterials.Count];
            // Edificios de revoque o ladrillo lavado: algunos van pintados (crema, verde agua,
            // salmón, oliva, gris azulado). El ladrillo visto queda con la tinta suave de siempre.
            Vector3 wallTint = facadeTint;
            if (wallMaterial != null && (wallMaterial.Name.Contains("revoque") || wallMaterial.Name.Contains("lavado")))
            {
                Vector3[] paints =
                {
                    new(0.98f, 0.93f, 0.80f), new(0.55f, 0.78f, 0.74f), new(0.88f, 0.66f, 0.58f),
                    new(0.66f, 0.74f, 0.48f), new(0.60f, 0.68f, 0.88f), new(0.94f, 0.74f, 0.48f)
                };
                wallTint *= paints[(int)(Hash01(row.Z0 * 0.53f + row.Side * 1.3f + row.Floors * 0.61f) * paints.Length) % paints.Length];
            }

            for (int floor = 0; floor < row.Floors; floor++)
            {
                float baseY = floor * Cell;

                for (int column = 0; column < columns; column++)
                {
                    // La celda de un local no lleva módulo: la ocupa la vidriera.
                    if (floor == 0 && reserved.Contains((rowIndex, column))) continue;

                    // La planta baja la arma NeonScene (local, portal o garaje) en las celdas
                    // reservadas; las que quedan libres son ventanas, nunca un muro ciego. Solo una
                    // fila sin NINGUNA pieza cae a la puerta del kit como entrada de emergencia.
                    bool ground = floor == 0;
                    Module module;
                    if (ground && !withBays[rowIndex] && doors.Count > 0 && column == columns / 2)
                    {
                        module = doors[rng.Next(doors.Count)];
                    }
                    else if (!ground && rng.NextDouble() < 0.12)
                    {
                        // Un piso suelto cambia de módulo en una celda: rompe la retícula perfecta
                        // de ventanas repetidas sin que cada celda sea distinta.
                        module = windows[rng.Next(windows.Count)];
                    }
                    else
                    {
                        module = upperModules[column];
                    }

                    // Ancla de la celda. La vereda de la IZQUIERDA crece hacia −Z (con ese giro su +X
                    // local apunta ahí), así que su celda se ancla desde Z1.
                    float z = row.Side > 0f ? row.Z0 + column * Cell : row.Z1 - column * Cell;
                    var target = new Vector3(x, baseY + 0.16f, z);

                    // Aire acondicionado: solo en un paño de PARED LIBRE al costado de la ventana
                    // (nunca arriba ni sobre el marco, que era lo que se veía mal). La posición se
                    // anota acá, donde se conoce el módulo y el ancho real de su marco; NeonScene
                    // arma después la caja, la rejilla y las ménsulas.
                    if (!ground && airCons != null && module.HasGlass)
                    {
                        float pierLeft = MathF.Max(0f, module.BlockMinX);
                        float pierRight = MathF.Max(0f, Cell - module.BlockMaxX);
                        bool leftOk = pierLeft >= 0.92f, rightOk = pierRight >= 0.92f;
                        float acRoll = Hash01(row.Z0 * 0.37f + floor * 1.91f + column * 0.73f + row.Side * 2.3f + 7.7f);
                        if ((leftOk || rightOk) && acRoll < 0.45f)
                        {
                            bool pickLeft = leftOk && (!rightOk || Hash01(acRoll * 31f + 2.1f) < 0.5f);
                            float localX = pickLeft ? pierLeft * 0.5f : Cell - pierRight * 0.5f;
                            float localY = 1.50f + 0.10f * Hash01(acRoll * 17f + 5.3f);
                            Vector3 acWorld = target + RotateY(new Vector3(localX, localY, 0f), yaw);
                            airCons.Add(new AirConSpot(row.Side, acWorld.Z, acWorld.Y));
                        }
                    }

                    // Pivote: la pieza se corre por su esquina mínima para que su celda arranque en el
                    // ancla (mismo criterio para la pared y para su relleno, que vive en la misma celda).
                    var origin = target - RotateY(module.Pivot, yaw);
                    var instance = new SceneInstance(
                        new Vector4(origin, 1f),
                        new Vector4(yaw, 0f, SceneDefinition.KindTextured, 0f));

                    // La luz de cada ventana se decide con un hash de la celda, no con el RNG del
                    // armado: agregar una tirada acá cambiaría la elección de módulos y todo el
                    // frente. Casi la mitad de las ventanas queda encendida, con mayoría cálida.
                    uint windowHash = (uint)(rowIndex * 73856093) ^ (uint)(floor * 19349663) ^
                                      (uint)(column * 83492791) ^ (row.Side > 0f ? 0x9E3779B9u : 0u);
                    // Las puertas del kit son entradas de vivienda: el vidrio de la hoja va SIEMPRE
                    // encendido, aunque la ventana de al lado esté apagada. Si no, la puerta queda
                    // como un rectángulo negro en la planta baja y se lee como un hueco.
                    bool entrance = module.IsDoor;
                    bool litWindow = entrance || windowHash % 100u < 48u;
                    bool coolWindow = !entrance && (windowHash / 100u) % 100u < 30u;
                    // Tinte por CELDA y planta: el ladrillo del kit repetido idéntico en cada celda se
                    // leía como un tablero de azulejos; con una variación chica de brillo (y la planta
                    // baja más castigada) cada paño parece puesto a mano.
                    float cellShade = 0.92f + 0.14f * (((windowHash >> 8) & 0x3Fu) / 63f);
                    if (floor == 0) cellShade *= 0.88f;
                    // El vidrio APAGADO va casi negro y poco espejado: antes devolvía el cielo azul
                    // como un panel plano y las ventanas parecían huecos sin terminar.
                    var glassTint = litWindow
                        ? (coolWindow ? new Vector3(0.55f, 0.72f, 1.00f) : new Vector3(1.00f, 0.66f, 0.36f))
                        : new Vector3(0.070f, 0.080f, 0.100f);
                    var glassParams = litWindow
                        ? new Vector4(0f, 0.55f, 0f, coolWindow ? 0.18f : 0.24f)
                        : new Vector4(0f, 0.26f, 0.34f, 0f);

                    // HABITACIÓN + CORTINA: las ventanas de departamento (no las puertas) eligen
                    // cortina por hash —cerrada, media, abierta o persiana— con su color. Si la
                    // ventana está encendida, el vidrio se cambia por una habitación de verdad:
                    // paredes, piso, techo, muebles en silueta, lámpara colgante y, a veces, TV.
                    bool curtained = interiorBuilder != null && interiorBuilder.AddWindow(windowHash, litWindow, module, target, yaw);

                    foreach (var part in module.Parts)
                    {
                        bool isWall = part.Name.StartsWith("wall_", StringComparison.Ordinal);
                        SceneMaterial? wallOverride = isWall ? wallMaterial : null;
                        var key = (part, wallOverride);
                        if (!placements.TryGetValue(key, out var list))
                        {
                            list = new List<SceneInstance>();
                            placements[key] = list;
                        }

                        if (isWall)
                        {
                            var wall = wallOverride ?? part.Material;
                            list.Add(instance with
                            {
                                MaterialTint = new Vector4(wall.Tint * wallTint * cellShade, wall.UvScale)
                            });
                        }
                        else if (IsGlass(part))
                        {
                            // La ventana con cortina ya no lleva el vidrio del kit: en su hueco
                            // va la cortina por delante (ver InteriorBuilder) y, si está apagada,
                            // un vidrio nocturno propio detrás de la tela. Así el marco y los
                            // travesaños del kit quedan a la vista, delante de la cortina.
                            if (curtained) continue;
                            list.Add(instance with
                            {
                                MaterialTint = new Vector4(glassTint, 1f),
                                MaterialParams = glassParams
                            });
                        }
                        else
                        {
                            // Puertas y marcos conservan su material y su textura.
                            list.Add(instance);
                        }
                    }
                }
            }
        }

        foreach (var pair in placements)
        {
            if (pair.Value.Count == 0) continue;
            var part = pair.Key.Part;
            meshes.Add(new SceneMesh
            {
                Name = pair.Key.Wall != null ? $"fachada · {part.Name} · {pair.Key.Wall.Name}" : $"fachada · {part.Name}",
                Vertices = part.Vertices,
                Instances = pair.Value.ToArray(),
                Material = IsGlass(part) ? windowGlass : pair.Key.Wall ?? part.Material
            });
        }

        interiorBuilder?.AppendTo(meshes, windowGlass);
        return meshes;
    }

    /// <summary>Si la primitiva es el VIDRIO del kit (paños de ventana o de puerta).</summary>
    private static bool IsGlass(GltfPart part) =>
        part.Material.Name.Contains("glass", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Agrupa las primitivas del modelo por NODO. <see cref="GltfModel.Load"/> nombra cada primitiva
    /// <c>nodo/índice</c>, así que el nodo se recupera cortando por el último separador.
    /// </summary>
    private static List<(string Name, List<GltfPart> Parts, Vector3 Min, Vector3 Max)> GroupByNode(GltfModel model)
    {
        var order = new List<string>();
        var map = new Dictionary<string, (List<GltfPart> Parts, Vector3 Min, Vector3 Max)>(StringComparer.Ordinal);

        foreach (var part in model.Parts)
        {
            int cut = part.Name.LastIndexOf('/');
            string node = cut >= 0 ? part.Name[..cut] : part.Name;

            if (!map.TryGetValue(node, out var entry))
            {
                entry = (new List<GltfPart>(), new Vector3(float.MaxValue), new Vector3(float.MinValue));
                order.Add(node);
            }

            entry.Parts.Add(part);
            foreach (var vertex in part.Vertices)
            {
                entry.Min = Vector3.Min(entry.Min, vertex.Position);
                entry.Max = Vector3.Max(entry.Max, vertex.Position);
            }
            map[node] = entry;
        }

        var pieces = new List<(string, List<GltfPart>, Vector3, Vector3)>(order.Count);
        foreach (var node in order)
        {
            var entry = map[node];
            pieces.Add((node, entry.Parts, entry.Min, entry.Max));
        }
        return pieces;
    }

    /// <summary>
    /// Empareja cada PARED con el relleno de su hueco. La regla es el nombre: a
    /// <c>wall_&lt;resto&gt;</c> le corresponde <c>&lt;resto&gt;</c> si existe. Las paredes SIN hueco
    /// (una lisa como <c>wall_standard_standard_01</c>) son módulos completos por sí mismas.
    ///
    /// La pared que tiene un hueco y NO tiene relleno en el kit se DESCARTA, y eso que se saltea no
    /// es un detalle: el kit 1k trae <c>wall_door_window_small_013</c> —una puerta y una ventana
    /// recortadas— sin su pieza <c>door_window_small_013</c>. Elegida en una celda dejaba dos AGUJEROS
    /// al descubierto: mirando la fachada se veía el interior vacío de la manzana, que es exactamente
    /// lo que hace que un edificio se lea hueco. El hueco se detecta por GEOMETRÍA (el área proyectada
    /// de sus triángulos contra el área de su caja, ver <see cref="HasOpening"/>) y no por el nombre: si
    /// el kit cambia de nombres, el emparejado sigue valiendo.
    /// </summary>
    private static List<Module> MatchModules(
        List<(string Name, List<GltfPart> Parts, Vector3 Min, Vector3 Max)> pieces, List<string> skipped)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < pieces.Count; i++) index[pieces[i].Name] = i;

        var modules = new List<Module>();
        foreach (var piece in pieces)
        {
            if (!piece.Name.StartsWith("wall_", StringComparison.Ordinal)) continue;

            var size = piece.Max - piece.Min;
            // Solo las paredes PLANAS de 3 × 3: una esquina o una angulada trae profundidad (su caja en
            // Z es grande) y es para armar volúmenes, no la superficie del frente.
            if (MathF.Abs(size.X - Cell) > 0.6f || MathF.Abs(size.Y - Cell) > 0.6f || size.Z > 0.6f) continue;

            var parts = new List<GltfPart>(piece.Parts);
            string insertName = piece.Name["wall_".Length..];
            if (index.TryGetValue(insertName, out int insert))
            {
                parts.AddRange(pieces[insert].Parts);
            }
            else if (HasOpening(piece.Parts, size))
            {
                // Hueco sin relleno: la celda no se puede cerrar, así que el módulo no entra al pool.
                skipped.Add(piece.Name);
                continue;
            }

            Vector3 glassMin = new(float.MaxValue), glassMax = new(float.MinValue);
            bool hasGlass = false;
            foreach (var part in parts)
            {
                if (!IsGlass(part)) continue;
                hasGlass = true;
                foreach (var vertex in part.Vertices)
                {
                    Vector3 local = vertex.Position - piece.Min;
                    glassMin = Vector3.Min(glassMin, local);
                    glassMax = Vector3.Max(glassMax, local);
                }
            }

            // Ancho que ocupa el relleno (marco, alféizar, postigos): sirve para saber cuánta pared
            // libre queda a cada lado de la ventana.
            float blockMinX = hasGlass ? glassMin.X : 0f;
            float blockMaxX = hasGlass ? glassMax.X : 0f;
            if (hasGlass && index.TryGetValue(insertName, out int insertBlock))
            {
                foreach (var bodyPart in pieces[insertBlock].Parts)
                {
                    foreach (var vertex in bodyPart.Vertices)
                    {
                        float lx = vertex.Position.X - piece.Min.X;
                        if (lx < blockMinX) blockMinX = lx;
                        if (lx > blockMaxX) blockMaxX = lx;
                    }
                }
            }
            modules.Add(new Module
            {
                Name = piece.Name,
                Pivot = piece.Min,
                Parts = parts,
                IsDoor = piece.Name.Contains("door", StringComparison.Ordinal),
                // Con relleno emparejado el hueco existe seguro; sin relleno, la geometría lo confirma
                // (los muros ciegos son los únicos que llegan acá sin hueco).
                HasOpening = index.TryGetValue(insertName, out _) || HasOpening(piece.Parts, size),
                DoorBottom = index.TryGetValue(insertName, out int doorInsert)
                    ? pieces[doorInsert].Min.Y - piece.Min.Y
                    : float.PositiveInfinity,
                HasGlass = hasGlass,
                GlassMin = glassMin,
                GlassMax = glassMax,
                BlockMinX = blockMinX,
                BlockMaxX = blockMaxX
            });
        }
        return modules;
    }

    /// <summary>
    /// ¿La pared tiene un hueco? Se responde con el ÁREA PROYECTADA: una pared lisa cubre toda su caja
    /// (3 × 3 m), y una con una ventana o una puerta recortada cubre menos, porque los triángulos no
    /// pasan por el agujero. Es la única comprobación que no depende de cómo se llame la pieza.
    /// </summary>
    private static bool HasOpening(IReadOnlyList<GltfPart> parts, Vector3 size)
    {
        double covered = 0.0;
        foreach (var part in parts)
        {
            var vertices = part.Vertices;
            // Sin índice (el motor dibuja listas de triángulos): cada tres vértices son un triángulo.
            for (int i = 0; i + 2 < vertices.Length; i += 3)
            {
                var a = vertices[i].Position;
                var b = vertices[i + 1].Position;
                var c = vertices[i + 2].Position;
                covered += Math.Abs((double)(b.X - a.X) * (c.Y - a.Y) - (double)(c.X - a.X) * (b.Y - a.Y)) * 0.5;
            }
        }

        double box = (double)size.X * size.Y;
        return box > 0.01 && covered < box * 0.98;
    }

    /// <summary>Hash 0..1 determinista (el mismo de NeonScene): elige la variante de pared sin tocar el RNG del armado.</summary>
    private static float Hash01(float value)
    {
        float x = MathF.Sin(value * 12.9898f) * 43758.5453f;
        return x - MathF.Floor(x);
    }

    /// <summary>
    /// Giro en Y, EXACTAMENTE el mismo que aplica el vertex shader al colocar (<c>RotateY</c> en el
    /// HLSL): <c>(x·cos + z·sen, y, −x·sen + z·cos)</c>. Si acá cambiara un signo, la fachada saldría
    /// girada y las piezas no caerían en su hueco.
    /// </summary>
    private static Vector3 RotateY(Vector3 value, float angle)
    {
        float cos = MathF.Cos(angle);
        float sin = MathF.Sin(angle);
        return new Vector3(value.X * cos + value.Z * sin, value.Y, -value.X * sin + value.Z * cos);
    }

    // =========================================================================================
    // Interiores: habitaciones y cortinas
    // =========================================================================================

    /// <summary>
    /// Arma lo que se ve ADENTRO de cada ventana. Las cortinas son mallas instanciadas (una
    /// geometría por tamaño y estilo, N colocaciones con su color) y las habitaciones se funden en
    /// unas pocas mallas por temperatura de luz para no multiplicar los dibujos. Todo se elige con
    /// hash de la celda (no con el RNG del armado): agregar interiores no corre las ventanas, los
    /// módulos ni las fachadas, y dos corridas con la misma semilla ven lo mismo.
    /// </summary>
    private sealed class InteriorBuilder
    {
        // Paleta de telas: tonos apagados de verdad (lino, castaño, óxido, oliva, noche). Antes el
        // crema y el beige claros, con la emisión encima, salían casi blancos y las ventanas parecían
        // papeles pegados en la pared.
        private static readonly Vector3[] CurtainPalette =
        {
            new(0.62f, 0.57f, 0.49f),   // lino
            new(0.48f, 0.42f, 0.34f),   // beige tostado
            new(0.50f, 0.32f, 0.25f),   // terracota
            new(0.34f, 0.26f, 0.20f),   // marrón
            new(0.30f, 0.34f, 0.26f),   // verde oliva
            new(0.23f, 0.29f, 0.37f),   // azul noche
            new(0.38f, 0.38f, 0.39f),   // gris humo
            new(0.55f, 0.44f, 0.24f)    // mostaza
        };

        private sealed class CurtainGroup
        {
            internal required List<SceneVertex> Vertices { get; init; }
            internal List<SceneInstance> Instances { get; } = new();
        }

        private readonly InteriorMaterials _materials;
        private readonly Dictionary<(int W, int H, int Style), CurtainGroup> _curtains = new();
        private readonly List<SceneVertex> _roomWarm = new();
        private readonly List<SceneVertex> _roomCool = new();
        private readonly List<SceneVertex> _roomTv = new();
        private readonly List<SceneVertex> _roomFloor = new();
        private readonly List<SceneVertex>[] _accents = { new(), new(), new(), new(), new() };
        private readonly List<SceneVertex> _furniture = new();
        private readonly List<SceneVertex> _lamps = new();
        private readonly List<SceneVertex> _tvScreens = new();
        private readonly List<SceneVertex> _nightGlass = new();

        internal InteriorBuilder(InteriorMaterials materials) => _materials = materials;

        /// <summary>Decide cortina y habitación para una celda de ventana. Devuelve true si puso cortina.</summary>
        internal bool AddWindow(uint windowHash, bool litWindow, Module module, Vector3 target, float yaw)
        {
            if (!module.HasGlass || module.IsDoor) return false;
            uint mix = Mix(windowHash);
            float width = module.GlassMax.X - module.GlassMin.X;
            float height = module.GlassMax.Y - module.GlassMin.Y;
            if (width < 0.2f || height < 0.2f) return false;

            // Todas las ventanas de departamento llevan cortina: el vidrio apagado pelado se leía
            // como un agujero negro en la pared. La variedad la dan el estilo, el color y el ancho.
            bool wantCurtain = true;
            if (wantCurtain)
            {
                // Las ventanas encendidas abren bastante más seguido (se ve la habitación); las
                // apagadas reparten entre cerrada, media, abierta y persiana. Dos tiradas del hash:
                // la misma semilla da siempre la misma cortina.
                int roll = litWindow ? (int)((mix >> 24) % 100u) : (int)(mix % 100u);
                // Encendidas: la mayoría con la cortina abierta para que se VEA la habitación.
                // Apagadas: casi todas con cortina cerrada, media o persiana (antes una de cada
                // cuatro quedaba abierta y mostraba el vidrio oscuro como un parche).
                // Encendidas: nunca con la cortina cerrada del todo (tapaba la habitación). La
                // mayoría queda abierta, con paños recogidos a los costados; a veces, media
                // persiana. Apagadas: reparto parejo entre cerrada, media y persiana.
                int style = litWindow
                    ? (roll < 8 ? 1 : roll < 16 ? 2 : roll < 97 ? 3 : 4)
                    : (roll < 30 ? 0 : roll < 46 ? 1 : roll < 62 ? 2 : roll < 84 ? 4 : 5);
                int colorIndex = (int)((mix >> 8) % (uint)CurtainPalette.Length);
                // En ventanas apagadas se evitan los tonos azulados: una cortina cerrada azul de noche
                // a la luz del cielo se leía como una pantalla plana pegada al hueco.
                if (!litWindow) colorIndex = new[] { 6, 0, 1, 3 }[colorIndex & 3];
                Vector3 baseColor = CurtainPalette[colorIndex];
                float shade = 0.80f + 0.25f * (((mix >> 20) & 0x1Fu) / 31f);
                float glow;
                Vector3 tint;
                if (litWindow)
                {
                    // La tela recibe la luz de la habitación desde atrás: se tiñe con su color y
                    // emite lo justo para leerse como cortina iluminada sin quemarse.
                    bool blind = style >= 4;
                    // La tela encendida se aclara hacia un tono pastel: los colores oscuros de la
                    // paleta, a plena luz, se leían como planchas de color en vez de cortinas.
                    Vector3 soft = Vector3.Lerp(baseColor, new Vector3(0.86f, 0.80f, 0.68f), 0.40f);
                    tint = soft * (shade * (blind ? 0.56f : 0.62f));
                    glow = (blind ? 0.26f : 0.36f) + 0.04f * ((mix >> 26) & 1u);
                }
                else
                {
                    // Una cortina en una ventana apagada igual recibe luz del farol: la tela no
                    // puede quedar negra entre pliegue y pliegue. Se desatura hacia gris cálido
                    // para que una persiana cerrada no se lea como un panel de color plano.
                    Vector3 neutral = Vector3.Lerp(baseColor, new Vector3(0.34f, 0.33f, 0.31f), 0.40f);
                    tint = neutral * (0.78f * shade);
                    glow = 0.19f + 0.02f * ((mix >> 26) & 1u);
                }

                int wKey = (int)MathF.Round(width * 100f);
                int hKey = (int)MathF.Round(height * 100f);
                var key = (wKey, hKey, style);
                if (!_curtains.TryGetValue(key, out var group))
                {
                    group = new CurtainGroup { Vertices = CurtainGeometry(wKey / 100f, hKey / 100f, style) };
                    _curtains[key] = group;
                }

                float cx = (module.GlassMin.X + module.GlassMax.X) * 0.5f;
                float cy = (module.GlassMin.Y + module.GlassMax.Y) * 0.5f;
                // La cortina va DENTRO del hueco, detrás del vidrio y del marco del kit: antes se
                // ponía delante del vidrio y en varios módulos quedaba por fuera de la ventana,
                // tapando el marco y los travesaños. Ahora el marco queda a la vista.
                float cz = module.GlassMin.Z - 0.020f;
                Vector3 world = World(target, yaw, new Vector3(cx, cy, cz));
                group.Instances.Add(new SceneInstance(
                    new Vector4(world, 1f),
                    new Vector4(yaw, 0f, SceneDefinition.KindTextured, 0f),
                    new Vector4(tint, 1f),
                    new Vector4(0.8f, 0.95f, 0f, glow)));

                if (!litWindow)
                {
                    // Vidrio nocturno propio, detrás de la tela: el vidrio del kit se quitó para
                    // que la cortina quede a la vista, y este paño ocupa su lugar en la parte del
                    // hueco que la cortina no cubre.
                    float gz = cz - 0.05f;
                    float gx0 = module.GlassMin.X - 0.03f, gx1 = module.GlassMax.X + 0.03f;
                    float gy0 = module.GlassMin.Y - 0.03f, gy1 = module.GlassMax.Y + 0.03f;
                    QuadLocal(_nightGlass, target, yaw,
                        new Vector3(gx0, gy0, gz), new Vector3(gx1, gy0, gz),
                        new Vector3(gx1, gy1, gz), new Vector3(gx0, gy1, gz), Vector3.UnitZ, 0f);
                }
            }

            if (litWindow) AddRoom(mix, module, target, yaw);
            return true;
        }

        /// <summary>
        /// Habitación detrás del hueco: piso de madera, paredes, lámpara y muebles con sentido
        /// según el cuarto (dormitorio, living, cocina o estudio). Todo se arma con cajas, cilindros
        /// y esferas simples; se lee a contraluz desde la calle y cada ventana cuenta algo distinto.
        /// </summary>
        private void AddRoom(uint mix, Module module, Vector3 target, float yaw)
        {
            Vector3 gmin = module.GlassMin;
            Vector3 gmax = module.GlassMax;
            // La caja es un poco más grande que el vidrio para que sus cantos queden escondidos
            // detrás de la pared y del marco: así no se ve la unión ni queda luz por las rendijas.
            float x0 = gmin.X - 0.14f, x1 = gmax.X + 0.14f;
            float y0 = gmin.Y - 0.12f, y1 = gmax.Y + 0.12f;
            float zFront = gmax.Z + 0.015f;
            float depth = 1.70f + ((mix >> 3) & 0x3Fu) / 63f * 0.90f;
            float zBack = zFront - depth;

            uint pal = (mix >> 12) % 100u;
            bool coolRoom = pal >= 66u && pal < 86u;
            bool tvRoom = pal >= 86u;
            var shell = tvRoom ? _roomTv : coolRoom ? _roomCool : _roomWarm;

            // Fondo, laterales y techo (las caras miran ADENTRO); el piso va en madera.
            QuadLocal(shell, target, yaw,
                new Vector3(x0, y0, zBack), new Vector3(x1, y0, zBack), new Vector3(x1, y1, zBack), new Vector3(x0, y1, zBack), Vector3.UnitZ, 0.85f);
            QuadLocal(shell, target, yaw,
                new Vector3(x0, y0, zFront), new Vector3(x0, y0, zBack), new Vector3(x0, y1, zBack), new Vector3(x0, y1, zFront), Vector3.UnitX, 0.85f);
            QuadLocal(shell, target, yaw,
                new Vector3(x1, y0, zBack), new Vector3(x1, y0, zFront), new Vector3(x1, y1, zFront), new Vector3(x1, y1, zBack), -Vector3.UnitX, 0.85f);
            QuadLocal(shell, target, yaw,
                new Vector3(x0, y1, zBack), new Vector3(x1, y1, zBack), new Vector3(x1, y1, zFront), new Vector3(x0, y1, zFront), -Vector3.UnitY, 0.85f);
            QuadLocal(_roomFloor, target, yaw,
                new Vector3(x0, y0, zFront), new Vector3(x1, y0, zFront), new Vector3(x1, y0, zBack), new Vector3(x0, y0, zBack), Vector3.UnitY, 1.2f);

            float w = x1 - x0;
            float h = y1 - y0;
            float cx = (x0 + x1) * 0.5f;
            float D(float d) => zBack + d;          // distancia desde la pared del fondo hacia la ventana

            // Generador determinista propio: la misma celda da siempre los mismos muebles.
            uint state = mix ^ 0x9E3779B9u;
            float Rand()
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                return (state & 0xFFFFFFu) / 16777216f;
            }

            int accent = (int)((mix >> 8) % 5u);
            List<SceneVertex> Acc(int index) => _accents[((index % 5) + 5) % 5];

            void Box(List<SceneVertex> list, float xa, float xb, float ya, float yb, float za, float zb, float uv = 1.2f)
            {
                if (xb <= xa || yb <= ya || zb <= za) return;
                BoxLocal(list, target, yaw,
                    new Vector3((xa + xb) * 0.5f, (ya + yb) * 0.5f, (za + zb) * 0.5f),
                    new Vector3((xb - xa) * 0.5f, (yb - ya) * 0.5f, (zb - za) * 0.5f), uv);
            }

            void Cyl(List<SceneVertex> list, float x, float z, float ya, float yb, float radius, int segments = 8)
            {
                if (yb <= ya) return;
                Vector3 baseCenter = new(x, ya, z);
                float height = yb - ya;
                for (int i = 0; i < segments; i++)
                {
                    float a0 = MathF.Tau * i / segments, a1 = MathF.Tau * (i + 1) / segments;
                    Vector3 p0 = baseCenter + new Vector3(MathF.Cos(a0) * radius, 0f, MathF.Sin(a0) * radius);
                    Vector3 p1 = baseCenter + new Vector3(MathF.Cos(a1) * radius, 0f, MathF.Sin(a1) * radius);
                    Vector3 normal = Vector3.Normalize(new Vector3(MathF.Cos((a0 + a1) * 0.5f), 0f, MathF.Sin((a0 + a1) * 0.5f)));
                    QuadLocal(list, target, yaw, p0, p1, p1 + Vector3.UnitY * height, p0 + Vector3.UnitY * height, normal, 1.2f);
                }
            }

            void Ball(List<SceneVertex> list, Vector3 c, Vector3 radii, int seg = 6, int rings = 4)
            {
                Vector3 P(float v, float u) => c + new Vector3(
                    MathF.Sin(v) * MathF.Cos(u) * radii.X, MathF.Cos(v) * radii.Y, MathF.Sin(v) * MathF.Sin(u) * radii.Z);
                for (int r = 0; r < rings; r++)
                {
                    float v0 = MathF.PI * r / rings, v1 = MathF.PI * (r + 1) / rings;
                    for (int s = 0; s < seg; s++)
                    {
                        float u0 = MathF.Tau * s / seg, u1 = MathF.Tau * (s + 1) / seg;
                        Vector3 a = P(v0, u0), b = P(v1, u0), cc = P(v1, u1), d = P(v0, u1);
                        Vector3 n = Vector3.Normalize((a + b + cc + d) * 0.25f - c);
                        QuadLocal(list, target, yaw, a, b, cc, d, n, 2f);
                    }
                }
            }

            void Picture(float xa, float xb, float ya, float yb, int color)
            {
                Box(_furniture, xa - 0.025f, xb + 0.025f, ya - 0.025f, yb + 0.025f, zBack + 0.012f, zBack + 0.036f);
                Box(Acc(color), xa, xb, ya, yb, zBack + 0.036f, zBack + 0.044f, 0.8f);
            }

            void Bookshelf(float xa, float xb, float topY)
            {
                if (xb - xa < 0.30f || topY - y0 < 0.60f) return;
                float za = D(0.05f), zb = D(0.34f);
                Box(_furniture, xa, xa + 0.035f, y0, topY, za, zb);
                Box(_furniture, xb - 0.035f, xb, y0, topY, za, zb);
                Box(_furniture, xa, xb, topY - 0.035f, topY, za, zb);
                int shelves = Math.Max(2, (int)((topY - y0 - 0.10f) / 0.34f));
                for (int s = 0; s <= shelves; s++)
                {
                    float sy = y0 + 0.08f + (topY - y0 - 0.16f) * s / shelves;
                    Box(_furniture, xa, xb, sy - 0.018f, sy + 0.018f, za, zb);
                    if (s == shelves) break;
                    float cursor = xa + 0.05f;
                    while (cursor < xb - 0.07f)
                    {
                        float bw = 0.026f + Rand() * 0.024f;
                        if (cursor + bw > xb - 0.05f) break;
                        float bh = 0.16f + Rand() * 0.10f;
                        int bc = (int)(Rand() * 5f);
                        Box(Acc(bc), cursor, cursor + bw, sy + 0.018f, MathF.Min(sy + 0.018f + bh, topY - 0.05f),
                            za + 0.05f, zb - 0.03f, 1.6f);
                        cursor += bw + 0.006f;
                    }
                }
            }

            // Lámpara colgante del techo: cordón oscuro y pantalla que brilla.
            float lampD = MathF.Min(depth * 0.45f, 1.10f);
            float lampDrop = MathF.Min(0.30f, h * 0.20f);
            Box(_furniture, cx - 0.010f, cx + 0.010f, y1 - lampDrop, y1, D(lampD) - 0.010f, D(lampD) + 0.010f);
            Cyl(_lamps, cx, D(lampD), y1 - lampDrop - 0.13f, y1 - lampDrop, 0.095f, 10);

            int roomType = (int)((mix >> 16) % 4u);   // 0 dormitorio, 1 living, 2 cocina, 3 estudio
            if (tvRoom) roomType = 1;

            if (roomType == 0)
            {
                // Dormitorio: placard, cama con cabecera, almohadas y cobija, mesa de luz con lámpara.
                float ww = MathF.Min(0.46f, w * 0.32f);
                float wxa = x0 + 0.03f, wxb = wxa + ww;
                float bedW = MathF.Min(0.95f, w - ww - 0.36f);
                float bedXa = wxb + 0.03f, bedXb = bedXa + bedW;
                float nsXa = bedXb + 0.04f, nsXb = MathF.Min(x1 - 0.04f, nsXa + 0.30f);
                float bedTop = y0 + 0.42f;
                float headTop = MathF.Min(y1 - 0.06f, y0 + 0.95f);

                // Placard con dos puertas y tiradores.
                float whTop = MathF.Min(y1 - 0.04f, y0 + 1.55f);
                Box(_furniture, wxa, wxb, y0, whTop, D(0.06f), D(0.42f));
                float wmid = (wxa + wxb) * 0.5f;
                Box(Acc(4), wxa + 0.03f, wmid - 0.012f, y0 + 0.05f, whTop - 0.05f, D(0.42f), D(0.445f));
                Box(Acc(4), wmid + 0.012f, wxb - 0.03f, y0 + 0.05f, whTop - 0.05f, D(0.42f), D(0.445f));
                float handleY0 = y0 + (whTop - y0) * 0.52f;
                Box(_furniture, wmid - 0.030f, wmid - 0.012f, handleY0, handleY0 + 0.14f, D(0.445f), D(0.47f));
                Box(_furniture, wmid + 0.012f, wmid + 0.030f, handleY0, handleY0 + 0.14f, D(0.445f), D(0.47f));

                // Cama: base de madera, colchón, almohadas, cobija y manta al pie.
                Box(_furniture, bedXa + 0.04f, bedXb - 0.04f, y0, y0 + 0.10f, D(0.14f), D(1.08f));
                Box(_furniture, bedXa, bedXb, y0 + 0.10f, y0 + 0.30f, D(0.10f), D(1.12f));
                Box(Acc(0), bedXa, bedXb, y0 + 0.30f, bedTop, D(0.10f), D(1.12f));
                Box(Acc(accent), bedXa - 0.02f, bedXb + 0.02f, bedTop, bedTop + 0.055f, D(0.46f), D(1.10f));
                Box(Acc((accent + 2) % 5), bedXa - 0.02f, bedXb + 0.02f, bedTop, bedTop + 0.085f, D(0.96f), D(1.12f));
                float bedMid = (bedXa + bedXb) * 0.5f;
                Box(Acc(0), bedXa + 0.05f, bedMid - 0.02f, bedTop, bedTop + 0.105f, D(0.16f), D(0.38f));
                Box(Acc(0), bedMid + 0.02f, bedXb - 0.05f, bedTop, bedTop + 0.105f, D(0.16f), D(0.38f));
                Box(_furniture, bedXa - 0.04f, bedXb + 0.04f, y0, headTop, D(0.05f), D(0.12f));

                // Mesa de luz con lámpara encendida.
                if (nsXb - nsXa > 0.16f)
                {
                    float nsCx = (nsXa + nsXb) * 0.5f;
                    Box(_furniture, nsXa, nsXb, y0, y0 + 0.44f, D(0.10f), D(0.42f));
                    Box(_furniture, nsXa - 0.01f, nsXb + 0.01f, y0 + 0.44f, y0 + 0.47f, D(0.09f), D(0.43f));
                    Cyl(_furniture, nsCx, D(0.26f), y0 + 0.47f, y0 + 0.56f, 0.035f, 7);
                    Cyl(_lamps, nsCx, D(0.26f), y0 + 0.56f, y0 + 0.67f, 0.075f, 9);
                }

                // Alfombra a los pies de la cama y cuadro sobre la cabecera.
                float rugZ0 = D(0.95f), rugZ1 = MathF.Min(zFront - 0.10f, D(1.65f));
                if (rugZ1 > rugZ0 + 0.2f)
                    Box(Acc((accent + 1) % 5), bedXa - 0.05f, bedXb + 0.05f, y0 + 0.004f, y0 + 0.018f, rugZ0, rugZ1, 1.5f);
                float picY0 = MathF.Min(y1 - 0.40f, bedTop + 0.22f);
                Picture(bedMid - 0.16f, bedMid + 0.16f, picY0, picY0 + 0.30f, (accent + 3) % 5);

                // Cómoda con espejo si el cuarto es ancho.
                if (x1 - 0.06f - nsXb > 0.42f)
                {
                    float dxa = x1 - 0.52f, dxb = x1 - 0.06f;
                    Box(_furniture, dxa, dxb, y0, y0 + 0.58f, D(0.08f), D(0.38f));
                    Box(Acc(4), dxa + 0.03f, dxb - 0.03f, y0 + 0.06f, y0 + 0.52f, D(0.38f), D(0.405f));
                    Box(_furniture, dxa + 0.05f, dxb - 0.05f, y0 + 0.34f, y0 + 0.38f, D(0.405f), D(0.43f));
                    Picture((dxa + dxb) * 0.5f - 0.15f, (dxa + dxb) * 0.5f + 0.15f, y0 + 0.72f, y0 + 1.14f, (accent + 4) % 5);
                }
            }
            else if (roomType == 1)
            {
                // Living: sofá con cojines, alfombra, mesa baja; según la celda, TV o biblioteca.
                bool withTv = tvRoom || ((mix >> 22) & 1u) == 0u;
                float seatTop = y0 + 0.44f;
                float backTop = MathF.Min(y1 - 0.08f, seatTop + 0.42f);
                float sofaW = withTv ? MathF.Min(1.00f, w * 0.50f) : MathF.Min(1.35f, w * 0.72f);
                float sofaXa = x0 + 0.08f, sofaXb = sofaXa + sofaW;
                float sofaZb = D(0.10f), sofaZf = D(0.66f);

                Box(_furniture, sofaXa, sofaXb, y0 + 0.08f, seatTop - 0.10f, sofaZb, sofaZf);
                Box(_furniture, sofaXa + 0.04f, sofaXb - 0.04f, y0, y0 + 0.08f, sofaZb + 0.04f, sofaZf - 0.04f);
                Box(Acc(accent), sofaXa + 0.12f, sofaXb - 0.12f, seatTop - 0.10f, seatTop, sofaZb + 0.02f, sofaZf);
                Box(Acc(accent), sofaXa + 0.12f, sofaXb - 0.12f, seatTop, backTop, sofaZb, sofaZb + 0.16f);
                int cushions = sofaW > 1.02f ? 3 : 2;
                for (int i = 0; i < cushions; i++)
                {
                    float cxa = sofaXa + 0.12f + (sofaW - 0.24f) * i / cushions + 0.012f;
                    float cxb = sofaXa + 0.12f + (sofaW - 0.24f) * (i + 1) / cushions - 0.012f;
                    Box(Acc((accent + i + 1) % 5), cxa, cxb, seatTop - 0.10f, seatTop + 0.025f, sofaZb + 0.18f, sofaZf - 0.01f);
                    Box(Acc((accent + i + 2) % 5), cxa + 0.03f, cxb - 0.03f, seatTop + 0.025f, MathF.Min(backTop - 0.02f, seatTop + 0.32f),
                        sofaZb + 0.16f, sofaZb + 0.26f);
                }
                Box(_furniture, sofaXa, sofaXa + 0.12f, y0 + 0.08f, MathF.Min(backTop - 0.05f, seatTop + 0.22f), sofaZb, sofaZf);
                Box(_furniture, sofaXb - 0.12f, sofaXb, y0 + 0.08f, MathF.Min(backTop - 0.05f, seatTop + 0.22f), sofaZb, sofaZf);

                // Alfombra y mesa baja delante del sofá.
                float rugZ0 = D(0.74f), rugZ1 = MathF.Min(zFront - 0.12f, D(1.55f));
                if (rugZ1 > rugZ0 + 0.20f)
                    Box(Acc((accent + 2) % 5), sofaXa - 0.06f, sofaXb + 0.06f, y0 + 0.004f, y0 + 0.018f, rugZ0, rugZ1, 1.4f);
                float tx = sofaXa + sofaW * 0.5f;
                float tZb = D(0.86f), tZf = MathF.Min(zFront - 0.16f, D(1.18f));
                if (tZf > tZb + 0.12f)
                {
                    Box(_furniture, tx - 0.34f, tx + 0.34f, y0 + 0.36f, y0 + 0.40f, tZb, tZf);
                    foreach (float lx in new[] { -0.29f, 0.29f })
                        foreach (float lz in new[] { 0.05f, -0.05f })
                            Box(_furniture, tx + lx - 0.02f, tx + lx + 0.02f, y0, y0 + 0.36f,
                                (tZb + tZf) * 0.5f + lz - 0.02f, (tZb + tZf) * 0.5f + lz + 0.02f);
                    Box(Acc(1), tx - 0.16f, tx + 0.02f, y0 + 0.40f, y0 + 0.425f, tZb + 0.07f, tZf - 0.10f, 1.6f);
                    Cyl(Acc(0), tx + 0.16f, (tZb + tZf) * 0.5f, y0 + 0.40f, y0 + 0.49f, 0.045f, 7);
                }

                // Cuadros sobre el sofá.
                float picY0 = MathF.Min(y1 - 0.36f, backTop + 0.10f);
                Picture(sofaXa + sofaW * 0.18f - 0.15f, sofaXa + sofaW * 0.18f + 0.15f, picY0, picY0 + 0.26f, (accent + 3) % 5);
                Picture(sofaXa + sofaW * 0.66f - 0.12f, sofaXa + sofaW * 0.66f + 0.12f, picY0 + 0.04f, picY0 + 0.24f, (accent + 1) % 5);

                if (withTv)
                {
                    // Televisor sobre una mesa baja contra la pared del fondo, a un costado.
                    float tvXa = MathF.Max(sofaXb + 0.06f, x1 - 0.74f);
                    float tvXb = x1 - 0.07f;
                    if (tvXb - tvXa > 0.34f)
                    {
                        Box(_furniture, tvXa, tvXb, y0, y0 + 0.34f, D(0.08f), D(0.44f));
                        float scrY0 = y0 + 0.46f, scrY1 = MathF.Min(y1 - 0.08f, y0 + 0.86f);
                        Box(_furniture, tvXa + 0.05f, tvXb - 0.05f, scrY0 - 0.03f, scrY1 + 0.03f, D(0.18f), D(0.24f));
                        QuadLocal(_tvScreens, target, yaw,
                            new Vector3(tvXa + 0.08f, scrY0, D(0.244f)), new Vector3(tvXb - 0.08f, scrY0, D(0.244f)),
                            new Vector3(tvXb - 0.08f, scrY1, D(0.244f)), new Vector3(tvXa + 0.08f, scrY1, D(0.244f)),
                            Vector3.UnitZ, 0f);
                    }
                }
                else
                {
                    Bookshelf(MathF.Max(sofaXb + 0.12f, x1 - 0.58f), x1 - 0.06f, MathF.Min(y1 - 0.06f, y0 + 1.45f));

                    // Lámpara de pie a un lado del sofá y planta en el rincón.
                    float flX = sofaXb + 0.16f;
                    if (flX < x1 - 0.10f)
                    {
                        float flTop = MathF.Min(y1 - 0.16f, y0 + 1.32f);
                        Cyl(_furniture, flX, D(0.28f), y0, flTop, 0.022f, 6);
                        Cyl(_furniture, flX, D(0.28f), y0, y0 + 0.03f, 0.11f, 8);
                        Cyl(_lamps, flX, D(0.28f), flTop - 0.02f, flTop + 0.14f, 0.095f, 9);
                    }
                    float px = x1 - 0.18f;
                    if (px > sofaXb + 0.12f)
                    {
                        float pz = D(0.52f);
                        Cyl(Acc(4), px, pz, y0, y0 + 0.22f, 0.09f, 8);
                        Cyl(Acc(3), px, pz, y0 + 0.22f, y0 + 0.62f, 0.030f, 5);
                        Ball(Acc(3), new Vector3(px, y0 + 0.70f, pz), new Vector3(0.16f, 0.15f, 0.13f), 6, 4);
                        Ball(Acc(3), new Vector3(px + 0.10f, y0 + 0.58f, pz + 0.03f), new Vector3(0.11f, 0.11f, 0.10f), 6, 3);
                    }
                }
            }
            else if (roomType == 2)
            {
                // Cocina: muebles bajos con mesada, azulejos, alacena, bacha y heladera.
                float kxa = x0 + 0.06f, kxb = x1 - 0.60f;
                float counterY = y0 + 0.84f;
                if (kxb - kxa > 0.35f)
                {
                    Box(_furniture, kxa, kxb, y0, counterY - 0.04f, D(0.05f), D(0.60f));
                    for (int d = 0; d < 4; d++)
                    {
                        float dxa = kxa + (kxb - kxa) * d / 4f + 0.03f;
                        float dxb = kxa + (kxb - kxa) * (d + 1) / 4f - 0.03f;
                        Box(Acc((accent + 4) % 5), dxa, dxb, y0 + 0.05f, counterY - 0.09f, D(0.60f), D(0.625f));
                    }
                    Box(Acc(0), kxa - 0.02f, kxb + 0.02f, counterY - 0.04f, counterY, D(0.03f), D(0.64f));
                    // Salpicadero claro y alacena.
                    Box(Acc(0), kxa, kxb, counterY + 0.02f, counterY + 0.38f, zBack + 0.012f, zBack + 0.03f, 0.8f);
                    float upTop = MathF.Min(y1 - 0.08f, counterY + 0.68f);
                    if (upTop - (counterY + 0.42f) > 0.12f)
                    {
                        Box(_furniture, kxa, kxb, counterY + 0.42f, upTop, D(0.05f), D(0.36f));
                        for (int d = 0; d < 3; d++)
                        {
                            float dxa = kxa + (kxb - kxa) * d / 3f + 0.025f;
                            float dxb = kxa + (kxb - kxa) * (d + 1) / 3f - 0.025f;
                            Box(Acc((accent + 4) % 5), dxa, dxb, counterY + 0.47f, upTop - 0.05f, D(0.36f), D(0.385f));
                        }
                    }
                    // Bacha y canilla.
                    float sinkX = kxa + (kxb - kxa) * 0.62f;
                    Box(_furniture, sinkX - 0.20f, sinkX + 0.20f, counterY, counterY + 0.012f, D(0.20f), D(0.50f));
                    Cyl(_furniture, sinkX, D(0.10f), counterY, counterY + 0.16f, 0.015f, 5);
                    Box(_furniture, sinkX - 0.015f, sinkX + 0.015f, counterY + 0.14f, counterY + 0.17f, D(0.10f), D(0.26f));
                    // Frascos y paquetes sobre la mesada.
                    int n = Math.Min(5, Math.Max(2, (int)((kxb - kxa) / 0.24f)));
                    for (int i = 0; i < n; i++)
                    {
                        float ix = kxa + (kxb - kxa) * (i + 0.5f) / (n + 0.6f);
                        if (MathF.Abs(ix - sinkX) < 0.28f) continue;
                        int c = (int)(Rand() * 5f);
                        float ih = 0.10f + Rand() * 0.14f;
                        Cyl(Acc(c), ix, D(0.30f), counterY, counterY + ih, 0.045f + Rand() * 0.02f, 7);
                    }
                }
                // Heladera a la derecha, con manija.
                float fx0 = MathF.Max(kxb + 0.06f, x1 - 0.58f), fx1 = x1 - 0.06f;
                float fTop = MathF.Min(y1 - 0.06f, y0 + 1.50f);
                if (fx1 - fx0 > 0.30f)
                {
                    Box(Acc(0), fx0, fx1, y0, fTop, D(0.06f), D(0.62f));
                    Box(_furniture, fx0 + 0.04f, fx1 - 0.04f, fTop - 0.48f, fTop - 0.45f, D(0.62f), D(0.635f));
                    Box(_furniture, fx1 - 0.13f, fx1 - 0.09f, y0 + 0.62f, y0 + 1.02f, D(0.635f), D(0.67f));
                }
                // Mesa con dos sillas si el cuarto es hondo.
                float tZb = D(1.00f), tZf = MathF.Min(zFront - 0.32f, D(1.46f));
                if (depth > 2.0f && tZf - tZb > 0.32f)
                {
                    float tcx = cx;
                    Box(_furniture, tcx - 0.34f, tcx + 0.34f, y0 + 0.54f, y0 + 0.58f, tZb, tZf);
                    Box(_furniture, tcx - 0.03f, tcx + 0.03f, y0, y0 + 0.54f, (tZb + tZf) * 0.5f - 0.03f, (tZb + tZf) * 0.5f + 0.03f);
                    Box(_furniture, tcx - 0.20f, tcx + 0.20f, y0, y0 + 0.025f, (tZb + tZf) * 0.5f - 0.18f, (tZb + tZf) * 0.5f + 0.18f);
                    foreach (float sideSign in new[] { -1f, 1f })
                    {
                        float chx = tcx + sideSign * 0.52f;
                        Box(_furniture, chx - 0.16f, chx + 0.16f, y0 + 0.32f, y0 + 0.36f, tZb + 0.04f, tZb + 0.34f);
                        Box(_furniture, chx - 0.16f, chx + 0.16f, y0 + 0.36f, y0 + 0.78f, tZb + 0.02f, tZb + 0.07f);
                        Box(Acc((accent + 1) % 5), chx - 0.14f, chx + 0.14f, y0 + 0.36f, y0 + 0.40f, tZb + 0.06f, tZb + 0.32f);
                    }
                }
            }
            else
            {
                // Estudio: biblioteca de pared, escritorio con lámpara, silla y alfombra.
                float shelfTop = MathF.Min(y1 - 0.06f, y0 + 1.55f);
                float bxa = x0 + 0.10f, bxb = x1 - 0.10f;
                Bookshelf(bxa, bxb, shelfTop);
                float deskW = MathF.Min(0.95f, w - 0.40f);
                float dxa = cx - deskW * 0.5f, dxb = cx + deskW * 0.5f;
                float dZb = D(0.52f), dZf = MathF.Min(zFront - 0.36f, D(1.00f));
                if (dZf - dZb > 0.26f)
                {
                    float dTop = y0 + 0.52f;
                    Box(_furniture, dxa, dxb, dTop - 0.04f, dTop, dZb, dZf);
                    Box(_furniture, dxa + 0.02f, dxa + 0.07f, y0, dTop - 0.04f, dZb + 0.03f, dZf - 0.03f);
                    Box(_furniture, dxb - 0.07f, dxb - 0.02f, y0, dTop - 0.04f, dZb + 0.03f, dZf - 0.03f);
                    Box(Acc(4), dxb - 0.42f, dxb - 0.09f, dTop - 0.34f, dTop - 0.06f, dZf - 0.06f, dZf + 0.01f);
                    // Lámpara de escritorio encendida.
                    float lx = dxa + 0.18f;
                    Cyl(_furniture, lx, D(0.72f), dTop, dTop + 0.16f, 0.022f, 6);
                    Cyl(_furniture, lx, D(0.72f), dTop, dTop + 0.02f, 0.08f, 8);
                    Cyl(_lamps, lx + 0.06f, D(0.72f), dTop + 0.16f, dTop + 0.27f, 0.075f, 9);
                    // Libros y papeles sobre el escritorio.
                    Box(Acc(2), cx - 0.08f, cx + 0.20f, dTop, dTop + 0.03f, D(0.66f), D(0.90f), 1.6f);
                    Box(Acc(1), cx - 0.06f, cx + 0.18f, dTop + 0.03f, dTop + 0.055f, D(0.68f), D(0.88f), 1.6f);
                    // Silla mirando al escritorio.
                    float chz = dZf + 0.08f;
                    if (chz + 0.34f < zFront - 0.04f)
                    {
                        Box(Acc((accent + 1) % 5), cx - 0.20f, cx + 0.20f, y0 + 0.40f, y0 + 0.45f, chz, chz + 0.34f);
                        Box(_furniture, cx - 0.20f, cx + 0.20f, y0 + 0.45f, y0 + 0.86f, chz + 0.29f, chz + 0.34f);
                        Box(_furniture, cx - 0.17f, cx - 0.13f, y0, y0 + 0.40f, chz + 0.04f, chz + 0.08f);
                        Box(_furniture, cx + 0.13f, cx + 0.17f, y0, y0 + 0.40f, chz + 0.04f, chz + 0.08f);
                        Box(_furniture, cx - 0.17f, cx - 0.13f, y0, y0 + 0.40f, chz + 0.26f, chz + 0.30f);
                        Box(_furniture, cx + 0.13f, cx + 0.17f, y0, y0 + 0.40f, chz + 0.26f, chz + 0.30f);
                    }
                }
                float rugZ0 = D(1.02f), rugZ1 = MathF.Min(zFront - 0.08f, D(1.55f));
                if (rugZ1 > rugZ0 + 0.18f)
                    Box(Acc((accent + 2) % 5), cx - MathF.Min(0.45f, w * 0.30f), cx + MathF.Min(0.45f, w * 0.30f), y0 + 0.004f, y0 + 0.018f, rugZ0, rugZ1, 1.4f);
            }
        }

        /// <summary>Geometría local de una cortina (centrada en el hueco, +Z hacia la calle).</summary>
        private static List<SceneVertex> CurtainGeometry(float width, float height, int style)
        {
            var verts = new List<SceneVertex>(2048);
            float w = MathF.Max(0.1f, width - 0.06f);
            float h = MathF.Max(0.1f, height - 0.05f);
            float xL = -w * 0.5f, xR = w * 0.5f, yB = -h * 0.5f, yT = h * 0.5f;
            const float uv = 1.9f;
            switch (style)
            {
                case 0:   // cerrada: paño completo con pliegues suaves
                    AddDrapery(verts, xL, xR, yB, yT, Math.Max(4, (int)MathF.Round(w / 0.17f)), 0.012f, 0.6f, 0.012f, uv);
                    break;
                case 1:   // media: paño recogido con atadura, a la izquierda
                    AddTiedCurtain(verts, xL, w * 0.40f, true, yB, yT, 0.009f, 0.3f, 0.010f, uv);
                    break;
                case 2:   // media: paño recogido con atadura, a la derecha
                    AddTiedCurtain(verts, xR, w * 0.40f, false, yB, yT, 0.009f, 0.3f, 0.010f, uv);
                    break;
                case 3:   // abierta: dos paños angostos recogidos a los costados
                    AddTiedCurtain(verts, xL, w * 0.16f, true, yB, yT, 0.008f, 0.3f, 0.008f, uv);
                    AddTiedCurtain(verts, xR, w * 0.16f, false, yB, yT, 0.008f, 0.3f, 0.008f, uv);
                    break;
                case 4:   // persiana enrollable a media altura
                    AddBlindPanel(verts, xL + 0.01f, xR - 0.01f, yT - h * 0.46f, yT, 7, 0.008f);
                    AddBlindBar(verts, xL + 0.01f, xR - 0.01f, yT - h * 0.46f);
                    break;
                default:  // persiana enrollable cerrada
                    AddBlindPanel(verts, xL + 0.01f, xR - 0.01f, yB + 0.02f, yT, 16, 0.007f);
                    AddBlindBar(verts, xL + 0.01f, xR - 0.01f, yB + 0.02f);
                    break;
            }
            return verts;
        }

        /// <summary>Paño de tela colgado: pliegues que se abren hacia abajo, dobladillo ondulado y
        /// normales suaves calculadas de la propia onda (sombreado continuo, no bandas).</summary>
        private static void AddDrapery(
            List<SceneVertex> verts, float xStart, float xEnd, float yBottom, float yTop,
            int folds, float amplitude, float phase, float hem, float uvPerMeter)
        {
            float span = xEnd - xStart;
            float height = yTop - yBottom;
            int cols = Math.Max(12, (int)MathF.Round(span * 36f));
            const int rows = 6;

            Vector3 P(float t, float s)
            {
                float ph = t * folds * MathF.PI * 2f + phase;
                float amp = amplitude * (0.30f + 0.70f * (1f - s));
                float z = amp * (MathF.Sin(ph) + 0.28f * MathF.Sin(ph * 2.1f + 0.9f));
                float x = xStart + span * t;
                float y = yBottom + height * s + hem * (1f - s) * (1f - s) * MathF.Sin(ph + 0.6f);
                return new Vector3(x, y, z);
            }
            Vector3 NormalAt(float t, float s)
            {
                const float e = 0.015f;
                Vector3 dt = P(MathF.Min(1f, t + e), s) - P(MathF.Max(0f, t - e), s);
                Vector3 ds = P(t, MathF.Min(1f, s + e)) - P(t, MathF.Max(0f, s - e));
                Vector3 n = Vector3.Cross(ds, dt);
                if (n.LengthSquared() < 1e-12f) return Vector3.UnitZ;
                n = Vector3.Normalize(n);
                return n.Z < 0f ? -n : n;
            }
            void Put(float t, float s)
            {
                Vector3 p = P(t, s);
                verts.Add(new SceneVertex(p, NormalAt(t, s))
                {
                    Uv = new Vector2(t * span * uvPerMeter, s * height * uvPerMeter)
                });
            }
            for (int j = 0; j < rows; j++)
            {
                float s0 = j / (float)rows, s1 = (j + 1) / (float)rows;
                for (int i = 0; i < cols; i++)
                {
                    float t0 = i / (float)cols, t1 = (i + 1) / (float)cols;
                    Put(t0, s0); Put(t1, s0); Put(t1, s1);
                    Put(t0, s0); Put(t1, s1); Put(t0, s1);
                }
            }
        }

        /// <summary>Paño recogido con atadura: angosto a media altura, suelto arriba y con caída
        /// corta abajo. Los pliegues se juntan en la atadura, como una cortina real.</summary>
        private static void AddTiedCurtain(
            List<SceneVertex> verts, float xEdge, float width, bool fromLeft, float yBottom, float yTop,
            float amplitude, float phase, float hem, float uvPerMeter)
        {
            float height = yTop - yBottom;
            int cols = Math.Max(10, (int)MathF.Round(width * 42f));
            const int rows = 10;
            int folds = Math.Max(2, (int)MathF.Round(width / 0.075f));

            static float Smooth(float a, float b, float x)
            {
                float t = Math.Clamp((x - a) / (b - a), 0f, 1f);
                return t * t * (3f - 2f * t);
            }
            float Profile(float s)
            {
                float pinch = MathF.Exp(-MathF.Pow((s - 0.42f) / 0.17f, 2f));
                float baseW = 0.70f + 0.30f * Smooth(0.10f, 1f, s);
                return baseW * (1f - 0.42f * pinch);
            }
            Vector3 P(float u, float s)
            {
                float wp = width * Profile(s);
                float ph = u * folds * MathF.PI * 2f + phase + s * 0.9f;
                float amp = amplitude * (0.40f + 0.60f * (1f - s));
                float z = amp * (MathF.Sin(ph) + 0.25f * MathF.Sin(ph * 2.1f + 0.7f));
                float y = yBottom + height * s + hem * (1f - s) * (1f - s) * MathF.Sin(ph + 0.4f);
                float x = fromLeft ? xEdge + wp * u : xEdge - wp * u;
                return new Vector3(x, y, z);
            }
            Vector3 NormalAt(float u, float s)
            {
                const float e = 0.012f;
                Vector3 du = P(MathF.Min(1f, u + e), s) - P(MathF.Max(0f, u - e), s);
                Vector3 ds = P(u, MathF.Min(1f, s + e)) - P(u, MathF.Max(0f, s - e));
                Vector3 n = Vector3.Cross(ds, du);
                if (n.LengthSquared() < 1e-12f) return Vector3.UnitZ;
                n = Vector3.Normalize(n);
                return n.Z < 0f ? -n : n;
            }
            void Put(float u, float s)
            {
                Vector3 p = P(u, s);
                verts.Add(new SceneVertex(p, NormalAt(u, s))
                {
                    Uv = new Vector2(u * width * uvPerMeter, s * height * uvPerMeter)
                });
            }
            for (int j = 0; j < rows; j++)
            {
                float s0 = j / (float)rows, s1 = (j + 1) / (float)rows;
                for (int i = 0; i < cols; i++)
                {
                    float u0 = i / (float)cols, u1 = (i + 1) / (float)cols;
                    Put(u0, s0); Put(u1, s0); Put(u1, s1);
                    Put(u0, s0); Put(u1, s1); Put(u0, s1);
                }
            }
        }

        /// <summary>Persiana de duelas: bandas horizontales con una ondulación mínima para que
        /// las tablillas se lean en el reflejo y no como un rectángulo plano.</summary>
        private static void AddBlindPanel(
            List<SceneVertex> verts, float x0, float x1, float yBottom, float yTop, int slats, float amplitude)
        {
            float span = yTop - yBottom;
            for (int i = 0; i < slats; i++)
            {
                float t0 = i / (float)slats;
                float t1 = (i + 1) / (float)slats;
                float ya = yBottom + span * t0;
                float yb = yBottom + span * t1;
                float za = ((i & 1) == 0 ? amplitude : -amplitude);
                float zb = ((i & 1) == 0 ? -amplitude : amplitude);
                var a = new Vector3(x0, ya, za);
                var b = new Vector3(x1, ya, za);
                var c = new Vector3(x1, yb, zb);
                var d = new Vector3(x0, yb, zb);
                // En la persiana la normal inclinada sí conviene: las luces llegan de costado y
                // las duelas se leen como bandas horizontales suaves.
                var n = Vector3.Normalize(new Vector3(0f, -(zb - za), yb - ya));
                verts.Add(new SceneVertex(a, n));
                verts.Add(new SceneVertex(b, n));
                verts.Add(new SceneVertex(c, n));
                verts.Add(new SceneVertex(a, n));
                verts.Add(new SceneVertex(c, n));
                verts.Add(new SceneVertex(d, n));
            }
        }

        /// <summary>Barra inferior de la persiana: frente y canto de abajo, apenas salida del plano.</summary>
        private static void AddBlindBar(List<SceneVertex> verts, float x0, float x1, float y)
        {
            float yb = y - 0.035f, yt = y + 0.012f, zFront = 0.035f, zBack = -0.02f;
            AddFlatQuad(verts, new Vector3(x0, yb, zFront), new Vector3(x1, yb, zFront),
                new Vector3(x1, yt, zFront), new Vector3(x0, yt, zFront), Vector3.UnitZ);
            AddFlatQuad(verts, new Vector3(x0, yb, zBack), new Vector3(x1, yb, zBack),
                new Vector3(x1, yb, zFront), new Vector3(x0, yb, zFront), -Vector3.UnitY);
        }

        internal void AppendTo(List<SceneMesh> meshes, SceneMaterial windowGlass)
        {
            foreach (var pair in _curtains)
            {
                if (pair.Value.Instances.Count == 0) continue;
                meshes.Add(new SceneMesh
                {
                    Name = $"cortinas · {pair.Key.W}×{pair.Key.H} cm · estilo {pair.Key.Style}",
                    Vertices = pair.Value.Vertices.ToArray(),
                    Instances = pair.Value.Instances.ToArray(),
                    Material = _materials.Curtain
                });
            }
            if (_nightGlass.Count > 0)
            {
                meshes.Add(new SceneMesh
                {
                    Name = "vidrio nocturno de ventanas",
                    Vertices = _nightGlass.ToArray(),
                    Instances = new[]
                    {
                        new SceneInstance(Vector4.Zero with { W = 1f }, Vector4.Zero,
                            new Vector4(0.070f, 0.080f, 0.100f, 1f), new Vector4(0f, 0.26f, 0.34f, 0f))
                    },
                    Material = windowGlass
                });
            }
            AddMerged(meshes, "habitaciones cálidas", _roomWarm, _materials.RoomWarm);
            AddMerged(meshes, "habitaciones frías", _roomCool, _materials.RoomCool);
            AddMerged(meshes, "habitaciones con TV", _roomTv, _materials.RoomTv);
            AddMerged(meshes, "pisos de habitación", _roomFloor, _materials.RoomFloor);
            for (int a = 0; a < _accents.Length; a++)
                AddMerged(meshes, $"telas y acentos {a}", _accents[a], _materials.Accents[a]);
            AddMerged(meshes, "muebles de habitación", _furniture, _materials.Furniture);
            AddMerged(meshes, "lámparas de habitación", _lamps, _materials.RoomLamp);
            AddMerged(meshes, "pantallas de TV", _tvScreens, _materials.TvScreen);
        }

        private static void AddMerged(List<SceneMesh> meshes, string name, List<SceneVertex> verts, SceneMaterial material)
        {
            if (verts.Count == 0) return;
            meshes.Add(new SceneMesh
            {
                Name = name,
                Vertices = verts.ToArray(),
                // Geometría ya en coordenadas de mundo: una sola instancia identidad.
                Instances = new[] { new SceneInstance(Vector4.Zero with { W = 1f }, Vector4.Zero) },
                Material = material
            });
        }

        private static Vector3 World(Vector3 target, float yaw, Vector3 local) => target + RotateY(local, yaw);

        private static void QuadLocal(List<SceneVertex> verts, Vector3 target, float yaw,
            Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normalLocal, float uvPerMeter)
        {
            Vector3 wa = World(target, yaw, a);
            Vector3 wb = World(target, yaw, b);
            Vector3 wc = World(target, yaw, c);
            Vector3 wd = World(target, yaw, d);
            AddQuadUv(verts, wa, wb, wc, wd, RotateY(normalLocal, yaw), uvPerMeter);
        }

        private static void BoxLocal(List<SceneVertex> verts, Vector3 target, float yaw,
            Vector3 center, Vector3 half, float uvPerMeter)
        {
            float x = half.X, y = half.Y, z = half.Z;
            Vector3 c0 = center + new Vector3(-x, -y, -z);
            Vector3 c1 = center + new Vector3(x, -y, -z);
            Vector3 c2 = center + new Vector3(x, y, -z);
            Vector3 c3 = center + new Vector3(-x, y, -z);
            Vector3 c4 = center + new Vector3(-x, -y, z);
            Vector3 c5 = center + new Vector3(x, -y, z);
            Vector3 c6 = center + new Vector3(x, y, z);
            Vector3 c7 = center + new Vector3(-x, y, z);
            QuadLocal(verts, target, yaw, c4, c5, c6, c7, Vector3.UnitZ, uvPerMeter);
            QuadLocal(verts, target, yaw, c1, c0, c3, c2, -Vector3.UnitZ, uvPerMeter);
            QuadLocal(verts, target, yaw, c0, c4, c7, c3, -Vector3.UnitX, uvPerMeter);
            QuadLocal(verts, target, yaw, c5, c1, c2, c6, Vector3.UnitX, uvPerMeter);
            QuadLocal(verts, target, yaw, c7, c6, c2, c3, Vector3.UnitY, uvPerMeter);
            QuadLocal(verts, target, yaw, c0, c1, c5, c4, -Vector3.UnitY, uvPerMeter);
        }

        /// <summary>Quad con UV derivada de la posición en el plano (misma convención que NeonScene).</summary>
        private static void AddQuadUv(List<SceneVertex> verts, Vector3 a, Vector3 b, Vector3 c, Vector3 d,
            Vector3 normal, float uvPerMeter)
        {
            Vector2 uvA = Vector2.Zero, uvB = Vector2.Zero, uvC = Vector2.Zero, uvD = Vector2.Zero;
            if (uvPerMeter > 0f)
            {
                Vector3 right = Vector3.Normalize(Safe(b - a));
                Vector3 up = Vector3.Normalize(Safe(c - b));
                uvA = new Vector2(Vector3.Dot(a, right), -Vector3.Dot(a, up)) * uvPerMeter;
                uvB = new Vector2(Vector3.Dot(b, right), -Vector3.Dot(b, up)) * uvPerMeter;
                uvC = new Vector2(Vector3.Dot(c, right), -Vector3.Dot(c, up)) * uvPerMeter;
                uvD = new Vector2(Vector3.Dot(d, right), -Vector3.Dot(d, up)) * uvPerMeter;
            }
            verts.Add(new SceneVertex(a, normal) { Uv = uvA });
            verts.Add(new SceneVertex(b, normal) { Uv = uvB });
            verts.Add(new SceneVertex(c, normal) { Uv = uvC });
            verts.Add(new SceneVertex(a, normal) { Uv = uvA });
            verts.Add(new SceneVertex(c, normal) { Uv = uvC });
            verts.Add(new SceneVertex(d, normal) { Uv = uvD });
        }

        private static void AddFlatQuad(List<SceneVertex> verts, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal)
        {
            verts.Add(new SceneVertex(a, normal));
            verts.Add(new SceneVertex(b, normal));
            verts.Add(new SceneVertex(c, normal));
            verts.Add(new SceneVertex(a, normal));
            verts.Add(new SceneVertex(c, normal));
            verts.Add(new SceneVertex(d, normal));
        }

        private static Vector3 Safe(Vector3 value) => value.LengthSquared() < 1e-8f ? Vector3.UnitX : value;

        /// <summary>Hash entero determinista (mismo estilo que usa el shader): no toca el RNG del armado.</summary>
        private static uint Mix(uint x)
        {
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }
    }
}