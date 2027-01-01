using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using HarmonyLib;
using Meitou.Data.Ogre;
using Meitou.Data.Textures;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Game;
using Meitou.Game.Host;
using Meitou.Game.Host.Cameras;
using Meitou.Game.Rendering.Characters;
using Meitou.Game.Rendering.Foliage;
using Meitou.Game.Rendering.Objects;
using Meitou.Game.Rendering.Terrain;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// The game's terrain has no ceiling. So the dig's trench is there to walk on, but is not drawn: the mountain shows whole,
/// with a round hole (the mask the game uses for basements) and the rock inside as a mesh of its own.
/// Camera, click and feet follow the same volume: only what was dug counts.
static class CaveView
{
    internal const string Prefix = "excavation|", OpenSky = "-outside.mesh", OutsideStone = "-stone-outside.mesh";

    static readonly TerrainEditLayer Layer = new(); // the terrain patches, minus the tunnels
    static readonly FieldInfo? Edits = Hooks.Find(() => AccessTools.Field(typeof(TerrainHeightmap), "<Edits>k__BackingField"));
    static bool _drawCavities;
    internal static readonly string Root = Path.Combine(Path.GetTempPath(), "excavation-mod"), Folder = Path.Combine(Root, Environment.ProcessId.ToString()); // one per running game
    static readonly FieldInfo? Host = Hooks.Find(() => Hooks.UniqueField(typeof(CameraSync), typeof(GameHost)));
    static readonly Func<CameraSync, GameHost>? GetHost = CompileHostGetter();

    static Func<CameraSync, GameHost>? CompileHostGetter()
    {
        if (Host is null) return null;
        var param = Expression.Parameter(typeof(CameraSync), "sync");
        return Expression.Lambda<Func<CameraSync, GameHost>>(Expression.Field(param, Host), param).Compile();
    }
    const int LoadingFrames = 600; // at most
    static readonly Vector2[] Sides = [new(5, 0), new(-5, 0), new(0, 5), new(0, -5)];

    /// The cavity of a dig as drawn now, and the next one, which waits for its mesh to load so nothing flickers.
    sealed class Drawing
    {
        public Rendered? Current, Next;
        public int Wait;
        public string? Requested; // the signature of the last one requested
        public bool IsCave;
        public Task<Rendered>? Making;
    }

    /// What one cavity gets in one go: the meshes of each tone, the two masks and the files of all that.
    /// Screen is the part of the wall that stands in the open air, drawn only for an eye inside.
    /// From the settings: how dark corners and depths get.
    public static float Darkness = 1;

    /// The drawn cavity a point is in, for sound: null in the open.
    public static ICavity? Around(Vector3 p) => TunnelAt(p);

    public static Mood MoodOf(Cave c) => c.Town?.Identity is { } identity ? Mood.For(identity.Ambience) : Moods.GetOrAdd((c.Id, c.Mouth), _ => Mood.At(c.Mouth.X, c.Mouth.Y, () =>
    {
        var areas = WeatherAreas.Load(Halls.Install!);
        return Meitou.Data.Gameplay.BiomeMap.Create(Meitou.Data.Gameplay.BiomeGroupData.LoadAll(_c.Data), areas);
    }));
    static readonly ConcurrentDictionary<(string, Vector2), Mood> Moods = []; // another save can have a cave of the same name elsewhere

    sealed record Rendered((string Key, Vector3? Tint, ModMesh[] Meshes)[] Parts, string[] Files, InteriorVolume Hole, InteriorVolume InsideMask,
        (string Key, Vector3? Tint, ModMesh[] Shown, ModMesh[] Hidden)? Screen)
    {
        public Vector3[] Glows { get; init; } = [];
        public ModMesh[] Falls { get; init; } = [];

        /// What it was made from: as long as both stay the same, making it again gives the same rock.
        public string Signature { get; init; } = "";
        public TerrainPatches Ground { get; init; } = TerrainPatches.Empty;
    }

    static readonly Dictionary<string, Drawing> Drawings = [];

    /// One mesh at a time, off the frame: a cave's takes half a second.
    static Task _queue = Task.CompletedTask;
    static int _made;
    static TerrainRenderer? _terrain;
    static ModContext _c = null!;
    static TerrainHeightmap? _map;
    static FoliageBiomeMap? _biomes;
    static Dictionary<uint, BiomeTerrain>? _textures;
    static (TerrainPatches? Game, GroundMaps? Maps, DigView[]? Digs, Cave[]? Caves) _seen;
    static DigView[] _digs = [];
    static Cave[] _caves = [];
    static volatile (InteriorVolume Hole, InteriorVolume InsideMask, ICavity Cavity)[] _holes = [];
    static ICavity[] _tunnels { get => _spaces.All; set => _spaces = new(value); }
    static volatile Spaced _spaces = new([]);

    /// The cavities, and a circle around each one: the game asks about every lamp, object and person it draws, and nearly all are far from nearly all of them.
    sealed class Spaced(ICavity[] all)
    {
        public readonly ICavity[] All = all;
        public readonly CavePicking.Box3[] Bounds = Array.ConvertAll(all, CavePicking.CavityBounds);
        readonly (float X, float Z, float Reach)[] _circles = Array.ConvertAll(all, c => c is Tunnel t ? (t.Plan.Origin.X, t.Plan.Origin.Y, Square(t.Span)) : (c.Origin.X, c.Origin.Z, Square(c.Reach + 1)));

        /// The next one, from "i" on, that can hold a point there; as many as there are when none can.
        public int Next(int i, float x, float z)
        {
            for (; i < _circles.Length; i++)
            {
                ref readonly var c = ref _circles[i];
                if (Square(c.X - x) + Square(c.Z - z) <= c.Reach) break;
            }
            return i;
        }

        static float Square(float v) => v * v;
    }

    static volatile Cave[] _indoorTowns = [];
    static readonly InteriorVolume Interior = new("excavation", [], 0, 0);
    internal static volatile (FloorGeometry Floor, bool Hidden)[] Floors = [];

    public static void Install(ModContext c)
    {
        _c = c;
        Mood.Install(c);
        Directory.CreateDirectory(Root);
        foreach (string stale in Directory.GetDirectories(Root))
            if (!int.TryParse(Path.GetFileName(stale), out int game) || game == Environment.ProcessId || !IsOpen(game))
                try { Directory.Delete(stale, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // left for next time
        Directory.CreateDirectory(Folder);

        if (Hooks.Find<object>(() => HasFields()) is not true)
            Hooks.Disable(c, "cavity rendering", "a required terrain field is unavailable.");
        else _drawCavities = Hooks.Part(c, "TerrainStreamer.FollowPatches", () => Hooks.Patch(c, typeof(TerrainStreamer), "FollowPatches", prefix: new(typeof(CaveView), nameof(SwapLayer))));
        if (!_drawCavities) return;
        c.AddPlacementRule(new() { Waive = FurnishRock });
        Hooks.Part(c, "halls around buildings", () => Halls.InstallRules(c));
        Hooks.Part(c, "WorldObjectRenderer.InteriorMasks", () => Hooks.Patch(c, typeof(WorldObjectRenderer), "InteriorMasks", postfix: new(typeof(CaveView), nameof(CutHoles))));
        Hooks.Part(c, "CollisionPaths.Resolve", () => Hooks.Patch(c, typeof(Meitou.Data.Physics.CollisionPaths), "Resolve", postfix: new(typeof(CaveView), nameof(OwnFile))));
        Hooks.Part(c, "InteriorMaskRenderer.HoldsEye", () => Hooks.Patch(c, typeof(InteriorMaskRenderer), "HoldsEye", prefix: new(typeof(CaveView), nameof(EyeInside))));
        Overlaps.Install(c);
        Hooks.Part(c, "MaterialResolver.Candidates", () => Hooks.Patch(c, typeof(MaterialResolver), "Candidates", postfix: new(typeof(CaveView), nameof(ApplyTexture))));
        // Indoor light from the game itself, with no lamps beyond those the characters carry.
        Hooks.Part(c, "WorldObjectRenderer.IndoorFurniture", () => Hooks.Patch(c, typeof(WorldObjectRenderer), "IndoorFurniture", postfix: new(typeof(CaveView), nameof(RockInside))));
        Hooks.Part(c, "WorldObjectRenderer.InteriorAt", () => Hooks.Patch(c, typeof(WorldObjectRenderer), "InteriorAt", postfix: new(typeof(CaveView), nameof(CharacterInside)),
            parameters: [typeof(Vector3), typeof(WorldObjectRenderer.InteriorMemo).MakeByRefType()]));
        Hooks.Part(c, "WorldObjectRenderer.InteriorUnder", () => Hooks.Patch(c, typeof(WorldObjectRenderer), "InteriorUnder", postfix: new(typeof(CaveView), nameof(HallSound))));
        _dry = Hooks.Part(c, "dry buildings in towns", DryRooms.Check);
        Hooks.Part(c, "WorldObjectRenderer.AppearWeight", () => Hooks.Patch(c, typeof(WorldObjectRenderer), "AppearWeight", postfix: new(typeof(CaveView), nameof(NoFade))));
        Hooks.Part(c, "CharacterRenderer.CollectLamps", () => Hooks.Patch(c, typeof(CharacterRenderer), "CollectLamps", postfix: new(typeof(CaveView), nameof(LightLanterns))));
        Hooks.Part(c, "WorldLamps.ConsiderCandidate", () => Hooks.Patch(c, typeof(WorldLamps), "ConsiderCandidate", prefix: new(typeof(CaveView), nameof(LightLamp))));
        Hooks.Part(c, "WorldLamps.EmissiveDark", () => Hooks.Patch(c, typeof(WorldLamps), nameof(WorldLamps.EmissiveDark), postfix: new(typeof(CaveView), nameof(GlowLamp))));
        Hooks.Part(c, "IkGround.Sample", () => Hooks.Patch(c, "IkGround.Sample", () => AccessTools.GetDeclaredMethods(typeof(IkGround))
            .SingleOrDefault(m => m.Name == nameof(IkGround.Sample) && m.GetParameters().Length == 8), postfix: new(typeof(CaveView), nameof(FeetOnFloor))));
        Hooks.Part(c, "PlayerInterface constructor", () => Hooks.Patch(c, "PlayerInterface constructor", () => AccessTools.GetDeclaredConstructors(typeof(PlayerInterface), searchForStatic: false)
            .SingleOrDefault(), prefix: new(typeof(CaveView), nameof(PlayerGround))));
        Hooks.Part(c, "GameHost.ActiveGround", () => Hooks.Patch(c, typeof(GameHost), "ActiveGround", postfix: new(typeof(CaveView), nameof(GameGround))));
        Hooks.Part(c, "WorldPicking.GroundHit", () => Hooks.Patch(c, typeof(WorldPicking), nameof(WorldPicking.GroundHit), prefix: new(typeof(CaveView), nameof(ClickGround))));
        Hooks.Part(c, "CameraRig.GroundAt", () => Hooks.Patch(c, typeof(CameraRig), nameof(CameraRig.GroundAt), postfix: new(typeof(CaveView), nameof(CameraGround)),
            parameters: [typeof(float), typeof(float), typeof(float)]));
        if (Host is null) Hooks.Disable(c, "CameraSync.SendView", "game host field unavailable.");
        else Hooks.Part(c, "CameraSync.SendView", () => Hooks.Patch(c, typeof(CameraSync), "SendView", prefix: new(typeof(CaveView), nameof(StopAtRock))));
        Hooks.Part(c, "StrategyCamera.ZoomBy", () => Hooks.Patch(c, typeof(StrategyCamera), "ZoomBy", prefix: new(typeof(CaveView), nameof(ZoomInside))));
        Hooks.Part(c, "StrategyCamera.Pan", () => Hooks.Patch(c, typeof(StrategyCamera), "Pan", prefix: new(typeof(CaveView), nameof(BeforePan)),
            postfix: new(typeof(CaveView), nameof(StayInsideWalls))));
        Hooks.Part(c, "FreeCamera.KeepAboveGround", () => Hooks.Patch(c, typeof(FreeCamera), "KeepAboveGround", prefix: new(typeof(CaveView), nameof(FlyInside))));
        // Plants sit on the drawn terrain, not at the bottom of the trench.
        Hooks.Part(c, "FoliageWorld.LoadGrouped", () => Hooks.Patch(c, typeof(FoliageWorld), nameof(FoliageWorld.LoadGrouped), prefix: new(typeof(CaveView), nameof(PlantOnTop)),
            postfix: new(typeof(CaveView), nameof(ClearRocks))));
        foreach (string m in (string[])["FollowTerrain", "StartLayouts"])
            Hooks.Part(c, $"FoliageRenderer.{m}", () => Hooks.Patch(c, typeof(FoliageRenderer), m, transpiler: new(typeof(CaveView), nameof(ReadLayer))));
    }

    static bool HasFields() => Edits?.FieldType == typeof(TerrainEditLayer)
        && AccessTools.Field(typeof(TerrainStreamer), "_terrain")?.FieldType == typeof(TerrainRenderer)
        && AccessTools.Field(typeof(TerrainStreamer), "_map")?.FieldType == typeof(TerrainHeightmap)
        && AccessTools.Field(typeof(ModTerrain), "_host")?.FieldType == typeof(ModTerrainHost);

    static bool IsOpen(int game)
    {
        try { using var p = Process.GetProcessById(game); return true; }
        catch (ArgumentException) { return false; }
    }

    /// Interior furniture goes under the rock as it does under a roof. Indoors makes the game count it as indoors where that matters.
    static bool FurnishRock(PlacementAsk ask, PlacementFailure failure) =>
        failure == PlacementFailure.MustBeInside && Covered(ask.Position + new Vector3(0, 4, 0));

    #region Hooks into the game's rendering

    static void SwapLayer(TerrainStreamer __instance)
    {
        Publish();
        _terrain = __instance._terrain;
        if (!ReferenceEquals(__instance._map.Edits, Layer)) Edits!.SetValue(__instance._map, Layer);
    }

    static void CutHoles(Vector3 eye, float range, List<InteriorVolume> into)
    {
        _eye = eye;
        foreach (var (hole, insideMask, behind) in _holes)
            if (Vector3.Distance(hole.Node.Translation, eye) < range + 1000) into.Add(behind.Inside(eye) > 0 ? insideMask : hole);
        Fused.AddNear(eye, range, into);
    }

    /// The game takes the path of a mask as one inside its own folder and drops the slash it starts with. On Linux and Android that slash is what makes
    /// it a full path: the mask was not found there, and no hole was cut in the mountain.
    static void OwnFile(string? recordPath, ref string? __result)
    {
        if (__result is null && recordPath?.StartsWith(Folder, StringComparison.Ordinal) == true && File.Exists(recordPath)) __result = recordPath;
    }

    internal static bool IsCave(InteriorVolume volume)
    {
        var holes = _holes;
        for (int i = 0; i < holes.Length; i++)
            if (ReferenceEquals(holes[i].Hole, volume) || ReferenceEquals(holes[i].InsideMask, volume)) return true;
        return false;
    }

    /// The game decides whether the eye is inside by the convex outline; here the cavity decides.
    static bool EyeInside(InteriorVolume volume, Vector3 eye, ref bool __result)
    {
        foreach (var (hole, insideMask, _) in _holes)
            if (ReferenceEquals(hole, volume) || ReferenceEquals(insideMask, volume))
            {
                __result = ReferenceEquals(insideMask, volume);
                return false;
            }
        return true;
    }

    static void ApplyTexture(OgreSubMesh subMesh, List<SurfaceMaterial> __result)
    {
        if (!subMesh.MaterialName.StartsWith(Prefix, StringComparison.Ordinal)) return;
        string[] p = subMesh.MaterialName.Split('|');
        string kind = p.Length > 3 ? p[3] : "";
        __result.Clear();
        var material = new SurfaceMaterial { Description = "dug rock", Diffuse = p[1], Normal = p[2], VertexColours = true, AlphaThreshold = 0.5f };
        __result.Add(kind switch
        {
            "cutout" => material with { Alpha = AlphaSource.DiffuseAlpha },
            "leaf" => material with { Alpha = AlphaSource.NormalAlpha, AlphaThreshold = 0.4f, DoubleSided = true, Foliage = true },
            "glow" => material with { Emissive = true },
            "water" => material with { SpecularMult = 5 },
            "falling" => material with { Diffuse = WaterTexture(p[1], false), Normal = null, Alpha = AlphaSource.Opacity, Opacity = WaterTexture(p[1], true), DoubleSided = true, SpecularMult = 2 },
            "web" => material with { Diffuse = WebTexture(), Normal = null, Alpha = AlphaSource.DiffuseAlpha, AlphaThreshold = 0.3f, DoubleSided = true },
            "coat" => material with { Diffuse2 = p[4] == "moss" ? MossTexture(false) : p[4], Normal2 = p[5] == "moss" ? MossTexture(true) : p[5], SpecularMult = float.Parse(p[6], CultureInfo.InvariantCulture) },
            _ => material,
        });
    }

    static readonly ConcurrentDictionary<(string, bool), string> WaterTextures = [];

    /// The threads of falling water or the flakes of foam: their colour, or how clear they are.
    static string WaterTexture(string kind, bool clear)
    {
        const int side = 256;
        if (WaterTextures.TryGetValue((kind, clear), out string? done) && File.Exists(done)) return done;
        Func<int, int, Vector4> of = kind == "foam" ? Springs.Foam : Springs.Threads;
        return WaterTextures[(kind, clear)] = Picture(clear ? kind + "-clear" : kind, side, i => clear ? new(new Vector3(of(i, side).W), 1) : of(i, side) with { W = 1 });
    }

    static string? _web;

    /// A spider's web drawn once: threads from the middle and a spiral, on nothing.
    static string WebTexture()
    {
        if (_web is { } done && File.Exists(done)) return done;
        const int side = 512;
        var alpha = new float[side * side];
        var r = new Random(5);
        const int spokes = 15;
        var turns = new float[spokes];
        for (int i = 0; i < spokes; i++) turns[i] = (i + 0.7f * (r.NextSingle() - 0.5f)) * MathF.Tau / spokes;
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                Vector2 d = new Vector2(x + 0.5f, y + 0.5f) / side * 2 - Vector2.One;
                float far = d.Length(), a = (MathF.Atan2(d.Y, d.X) + MathF.Tau) % MathF.Tau, thread = 0;
                int next = Array.FindIndex(turns, t => t > a);
                float from = next <= 0 ? turns[^1] - (next == 0 ? MathF.Tau : 0) : turns[next - 1], to = next < 0 ? turns[0] + MathF.Tau : turns[next];
                float near = MathF.Min(a - from, to - a) * far * side / 2;
                thread = MathF.Max(thread, 1.6f - MathF.Abs(near));
                // Between two spokes the thread hangs towards the middle.
                float across = (a - from) / (to - from), sag = far * (1 + 0.16f * 4 * across * (1 - across));
                float ring = sag * 15 + across / spokes * 0;
                float gap = MathF.Abs(ring - MathF.Round(ring)) / 15 * side / 2;
                if (far is > 0.05f and < 0.96f && (Mood.Noise(new(MathF.Round(ring) * 3.1f, next * 1.7f, 0)) > 0.24f)) thread = MathF.Max(thread, 1.5f - gap);
                alpha[y * side + x] = Math.Clamp(thread, 0, 1);
            }
        return _web = Picture("web", side, i => new(0.8f, 0.78f, 0.77f, alpha[i]));
    }

    static readonly Lock MossLock = new();
    static string? _moss, _mossRelief;

    /// Cushions of moss, seamless: dark between them, lighter and drier on top.
    static string MossTexture(bool relief)
    {
        lock (MossLock)
        {
            if (_moss is null || !File.Exists(_moss))
            {
                const int side = 512;
                var high = new float[side * side];
                Parallel.For(0, side, y =>
                {
                    for (int x = 0; x < side; x++)
                    {
                        // Round cushions of three sizes; the cells wrap, so the edges meet.
                        float h = 0;
                        foreach (var (cells, part) in ((int, float)[])[(13, 0.4f), (37, 0.35f), (96, 0.25f)]) h += part * Cushion(x * cells / (float)side, y * cells / (float)side, cells);
                        high[y * side + x] = h;
                    }
                });
                static float Cushion(float x, float y, int cells)
                {
                    float near = 4;
                    int cx = (int)x, cy = (int)y;
                    for (int j = -1; j <= 1; j++)
                        for (int i = -1; i <= 1; i++)
                        {
                            uint h = unchecked((uint)((cx + i + cells) % cells * 374761393 + (cy + j + cells) % cells * 668265263 + cells * 1440662683));
                            h = (h ^ (h >> 13)) * 1274126177;
                            h ^= h >> 16;
                            float dx = cx + i + (h & 255) / 255f - x, dy = cy + j + (h >> 8 & 255) / 255f - y;
                            near = MathF.Min(near, dx * dx + dy * dy);
                        }
                    return MathF.Max(0, 1 - near);
                }
                float H(int x, int y) => high[(y + side) % side * side + (x + side) % side];
                _mossRelief = Picture("moss-relief", side, i =>
                {
                    int x = i % side, y = i / side;
                    var n = Vector3.Normalize(new((H(x - 1, y) - H(x + 1, y)) * 5, (H(x, y - 1) - H(x, y + 1)) * 5, 1));
                    return new(n.X * 0.5f + 0.5f, n.Y * 0.5f + 0.5f, n.Z * 0.5f + 0.5f, 1);
                });
                _moss = Picture("moss", side, i =>
                {
                    float t = Mood.Step(0.5f, 0.95f, high[i]), u = i % side * MathF.Tau / side, v = i / side * MathF.Tau / side;
                    float dry = Mood.Step(-0.1f, 1.3f, MathF.Sin(u + 1.7f * MathF.Sin(v)) + MathF.Sin(2 * v + 1.3f * MathF.Sin(2 * u + 1)));
                    var c = Vector3.Lerp(new(0.045f, 0.055f, 0.026f), Vector3.Lerp(new(0.17f, 0.21f, 0.09f), new(0.25f, 0.24f, 0.12f), dry), t);
                    return new(c, 0.06f); // hardly any shine
                });
            }
            return relief ? _mossRelief! : _moss;
        }
    }

    static string Picture(string name, int side, Func<int, Vector4> at)
    {
        string file = Path.Combine(Folder, $"excavation-{name}.tga");
        var pixels = new byte[side * side * 4];
        for (int i = 0; i < side * side; i++)
        {
            var c = Vector4.Clamp(at(i), Vector4.Zero, Vector4.One) * 255;
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = ((byte)c.Z, (byte)c.Y, (byte)c.X, (byte)c.W);
        }
        using var w = new BinaryWriter(File.Create(file));
        w.Write([0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(side & 255), (byte)(side >> 8), (byte)(side & 255), (byte)(side >> 8), 32, 8]);
        w.Write(pixels);
        return file;
    }

    static readonly InteriorVolume Hall = new("excavation-hall", [], 0, 0) { Ambience = 2, Cavernous = true, Integrity = 100 };

    /// In a cave the game plays what it plays in a large stone building: the outside goes dull and distant, the indoor echo comes on.
    static void HallSound(ref InteriorVolume? __result)
    {
        if (__result is null && _tunnels.Length > 0 && Covered(_eye)) __result = Hall;
    }

    /// What the mod puts in the open is lit by the sun, even where a gate or tower sunk in the mountain counts as an interior.
    static void RockInside(ObjectStreamer.Instance inst, ref bool __result)
    {
        if (inst.Placed.MeshPath.StartsWith(Folder, StringComparison.Ordinal))
        {
            __result = !inst.Placed.MeshPath.EndsWith(OpenSky, StringComparison.Ordinal);
            return;
        }

        __result = __result || InTownRock(inst) || _tunnels.Length > 0 && Covered(inst.Transform.Translation + new Vector3(0, 4, 0));
    }

    static bool InTownRock(ObjectStreamer.Instance inst)
    {
        if (inst.Placed.Kind is not (PlacedKind.BuildingPart or PlacedKind.BuildingDistant)) return false;
        var root = inst.Placed.Transform.Translation + new Vector3(0, 4, 0);
        foreach (var town in _indoorTowns)
            if (town.CoversBuilding(root, inst.Centre)) return true;
        return false;
    }

    static void CharacterInside(Vector3 p, ref InteriorVolume? __result)
    {
        if (__result is null && Covered(p)) __result = Interior;
    }

    /// The game's lantern only lights up at night; inside a tunnel it always does.
    static void LightLanterns(List<WorldLight> into)
    {
        for (int i = 0; i < into.Count; i++)
            if (into[i].Rule == WorldLightRule.Night && Covered(into[i].Position)) into[i] = into[i] with { Rule = WorldLightRule.WhenBuildingOn };
    }

    /// The same for lamps built inside, which the game would switch off by day.
    static void LightLamp(ref WorldLight l)
    {
        if (l.Rule == WorldLightRule.Night && Covered(l.Position)) l = l with { Rule = WorldLightRule.WhenBuildingOn };
    }

    static void GlowLamp(WorldLamps __instance, string placement, ref bool __result)
    {
        if (!__result || _tunnels.Length == 0) return;
        foreach (int i in __instance._byPlacement[placement])
            if (__instance.PowerFactor(i) > 0 && Covered(__instance._lamps![i].Position)) __result = false;
    }

    /// In the tunnel and under the rock: the entrance is open to the sky.
    static bool Covered(Vector3 p) => InTunnel(p) && p.Y < Height(p.X, p.Z);

    static bool InTunnel(Vector3 p)
    {
        var s = _spaces;
        for (int i = s.Next(0, p.X, p.Z); i < s.All.Length; i = s.Next(i + 1, p.X, p.Z))
            if (s.All[i].Inside(p) > 0) return true;
        return false;
    }

    /// Where pieces join, one narrows down to nothing in the middle of the other: the roomiest one counts, or the camera would meet a wall there.
    static ICavity? TunnelAt(Vector3 p)
    {
        ICavity? best = null;
        float room = 0;
        var s = _spaces;
        for (int i = s.Next(0, p.X, p.Z); i < s.All.Length; i = s.Next(i + 1, p.X, p.Z))
        {
            var t = s.All[i];
            if (t.Inside(p) is var inside && inside > room) (best, room) = (t, inside);
        }
        return best;
    }

    static ICavity? Under(float x, float z)
    {
        ICavity? best = null;
        float room = float.NegativeInfinity;
        var s = _spaces;
        for (int i = s.Next(0, x, z); i < s.All.Length; i = s.Next(i + 1, x, z))
        {
            var t = s.All[i];
            if (t.InPlan(x, z) && t.Inside(new(x, t.FloorAt(x, z) + 4, z)) is var inside && inside > room) (best, room) = (t, inside);
        }
        return best;
    }

    /// The same for someone at that height, where one room is under another.
    static ICavity? CavityAt(float x, float z, float y)
    {
        if (Floors.Length == 0) return Under(x, z);
        ICavity? best = null;
        float highest = float.NegativeInfinity;
        var s = _spaces;
        for (int i = s.Next(0, x, z); i < s.All.Length; i = s.Next(i + 1, x, z))
        {
            var t = s.All[i];
            if (t.InPlan(x, z) && t.FloorAt(x, z) is var floor && y >= floor - 24 && floor > highest && t.Inside(new(x, floor + 4, z)) > 0) (best, highest) = (t, floor);
        }
        return best ?? Under(x, z);
    }

    /// Is there rock at this point?
    internal static bool Rock(Vector3 p, float clearance = 0) => p.Y + clearance < Height(p.X, p.Z) && !InTunnel(p) && !Fused.Open(p);

    static void FeetOnFloor(float x, float z, float refY, ref float height, ref Vector3 normal, ref bool __result)
    {
        if (FloorNear(x, z, refY, out var level, out var n) && (!__result || MathF.Abs(level - refY) < MathF.Abs(height - refY)))
        {
            (height, normal, __result) = (level, n, true);
            return;
        }
        if (__result) return;
        if (Fused.At(x, z) is { } set && refY > set.Floor - 12 && refY < set.Floor + 12)
        {
            (height, normal, __result) = (set.Floor, Vector3.UnitY, true);
            return;
        }
        if (TunnelAt(new(x, refY + 3, z)) is not { } t) return;
        (height, normal, __result) = (Lowest(t, x, z), t.FloorNormal(x, z), true);
    }

    /// The ground of a room under another, or of the ramp to it, for someone at that height; null on the floor above.
    static float? LowerFloor(float x, float z, float y)
    {
        foreach (var (floor, _) in Floors)
            if (LowerFloor(floor, x, z, y) is { } low) return low;
        return null;
    }

    static float? LowerFloor(FloorGeometry floor, float x, float z, float y)
    {
        var link = floor.Lower.Below!;
        if (y > floor.Origin.Y - 12 || y < floor.Lower.Floor - 24) return null;
        if (link.Cut(floor.Lower.Plan.Forward).Contains(x, z)) return FloorView.Surface(floor.Ramp, x, z) ?? link.Grade(new(x, z), floor.Lower.Plan.Forward, floor.Lower.Floor);
        return floor.Lower.IsOpenAt(new(x, z)) ? floor.Lower.Floor : null;
    }

    static bool FloorNear(float x, float z, float y, out float height, out Vector3 normal)
    {
        (height, normal) = (float.NaN, Vector3.UnitY);
        float best = 18;
        foreach (var (floor, _) in Floors)
        {
            if (MathF.Abs(x - floor.Origin.X) > 700 || MathF.Abs(z - floor.Origin.Z) > 700) continue;
            if (floor.Slab.Holds(new(x, y, z), best))
                (height, normal, best) = (floor.Origin.Y, Vector3.UnitY, MathF.Abs(y - floor.Origin.Y));
            if (FloorView.Surface(floor.Ramp, x, z) is { } low && MathF.Abs(y - low) < best)
                (height, normal, best) = (low, FloorView.Normal(floor.Ramp), MathF.Abs(y - low));
        }
        return float.IsFinite(height);
    }

    static void GameGround(float x, float z, ref float __result)
    {
        if (!_onTop && Floor(x, z) is { } floor) __result = floor;
    }

    /// The closest mouth of a cave or a dig: where the rock starts, and the way in.
    internal static (Vector2 Point, Vector2 Forward)? MouthNear(Vector2 at, float reach) => _tunnels.Select(t => t.Entrance).OfType<(Vector2 Point, Vector2 Forward)>()
        .Where(e => Vector2.Distance(e.Point, at) < reach).OrderBy(e => Vector2.Distance(e.Point, at)).Select(e => ((Vector2, Vector2)?)e).FirstOrDefault();

    /// The floor under the rock, counting what the building in hand is about to open. Where a hall and a cave share the ground, the lower one is walked on.
    static float? Floor(float x, float z) => Fused.At(x, z) is { } set ? set.Floor : Dug(x, z);

    /// Where people walk there, inside or out.
    internal static float Walked(float x, float z) => Dug(x, z) ?? Height(x, z);

    internal static float? Dug(float x, float z)
    {
        if (Halls.Opening is { } hall && hall.InPlan(x, z)) return hall.Floor;
        foreach (var way in Halls.Ways)
            if (way.InPlan(x, z)) return way.FloorAt(x, z);
        return Under(x, z) is { } under ? Lowest(under, x, z) : null;
    }

    static float Lowest(ICavity cavity, float x, float z)
    {
        float floor = cavity.FloorAt(x, z);
        var s = _spaces;
        for (int i = s.Next(0, x, z); i < s.All.Length; i = s.Next(i + 1, x, z))
        {
            var t = s.All[i];
            if (t != cavity && t.InPlan(x, z) && t.FloorAt(x, z) is var other && other < floor && t.Inside(new(x, other + 4, z)) > 0) floor = other;
        }
        return floor;
    }

    internal static bool OnTop => _onTop;
    internal static (DigView[] Digs, Cave[] Caves) Spaces => (_digs, _caves);

    /// The last point aimed at is on the mountain, above a tunnel: there the ground is the one on top.
    static volatile bool _onTop;

    static void PlayerGround(ref Func<float, float, float> __1)
    {
        var drawn = __1;
        __1 = (x, z) => !_onTop && Floor(x, z) is { } floor ? floor : drawn(x, z);
    }

    /// The mouse ray stops at the first visible rock, counting the hole; in a tunnel the floor counts.
    static bool ClickGround(WorldPicking __instance, Vector3 origin, Vector3 direction, float maxDistance, ref Vector3? __result)
    {
        if ((_tunnels.Length == 0 && Floors.Length == 0) || __instance.GroundHidden || !RayHitsAny(origin, direction, maxDistance))
        {
            _onTop = false;
            return true;
        }
        __result = AimPoint(origin, direction, maxDistance);
        return false;
    }

    static bool RayHitsAny(Vector3 origin, Vector3 direction, float maxDistance)
    {
        if (direction.LengthSquared() <= 1e-8f) return true;
        var bounds = _spaces.Bounds;
        for (int i = 0; i < bounds.Length; i++)
            if (CavePicking.RayHitsBox(origin, direction, maxDistance, bounds[i])) return true;
        var floors = Floors;
        for (int i = 0; i < floors.Length; i++)
            if (CavePicking.RayHitsBox(origin, direction, maxDistance, CavePicking.FloorBounds(floors[i].Floor))) return true;
        var fused = Fused.StandingList;
        for (int i = 0; i < fused.Length; i++)
            if (CavePicking.RayHitsBox(origin, direction, maxDistance, CavePicking.FusedBounds(fused[i]))) return true;
        return false;
    }

    internal static Vector3? AimPoint(Vector3 origin, Vector3 direction, float maxDistance = 40000)
    {
        _onTop = false;
        Vector3? deck = null;
        foreach (var (floor, hidden) in Floors)
        {
            if (!hidden && direction.Y < -1e-4f)
            {
                float t = (floor.Origin.Y - origin.Y) / direction.Y;
                if (t > 0 && t < maxDistance && floor.Slab.HoldsFlat(new(origin.X + t * direction.X, origin.Z + t * direction.Z)))
                    (deck, maxDistance) = (origin + direction * t, t);
            }
            var normal = FloorView.Normal(floor.Ramp);
            float heading = Vector3.Dot(direction, normal);
            if (heading >= -1e-4f) continue;
            float step = Vector3.Dot(floor.Ramp.Centre + normal * floor.Ramp.Half.Y - origin, normal) / heading;
            if (step <= 0 || step >= maxDistance) continue;
            var point = origin + direction * step;
            if (FloorView.Surface(floor.Ramp, point.X, point.Z) is not null) (deck, maxDistance) = (point, step);
        }
        float before = 0;
        for (float t = 2; t <= maxDistance; t += MathF.Max(2, t * 0.01f))
        {
            if (!Rock(origin + direction * t))
            {
                before = t;
                continue;
            }
            float after = t;
            for (int i = 0; i < 16; i++)
            {
                float mid = (before + after) / 2;
                if (Rock(origin + direction * mid)) after = mid; else before = mid;
            }
            var p = origin + direction * before;
            var inside = TunnelAt(p);
            _onTop = inside is null && Under(p.X, p.Z) is not null;
            return p with { Y = inside?.FloorAt(p.X, p.Z) ?? Height(p.X, p.Z) };
        }
        return deck;
    }

    static ICavity? CameraTunnel(StrategyCamera? c)
    {
        if (c is null) return null;
        var (x, z) = (c.PivotXz.X, c.PivotXz.Y);
        if (CavityAt(x, z, c._pivotY) is not { } t) return null;
        float floor = t.FloorAt(x, z);
        // Where pieces join, the highest ceiling of that level counts: the end of a small one is lower than the camera, which would come out over the mountain.
        if (Height(x, z) <= floor + 20) return null;
        var s = _spaces;
        for (int i = s.Next(0, x, z); i < s.All.Length; i = s.Next(i + 1, x, z))
        {
            var v = s.All[i];
            if (v.InPlan(x, z) && MathF.Abs(v.FloorAt(x, z) - floor) < 10 && c._pivotY < v.Ceiling(x, z)) return t;
        }
        return null;
    }

    /// Whoever is underground stays on the floor; whoever walks over the top stays on top.
    static void CameraGround(CameraRig __instance, float x, float z, float top, ref float __result)
    {
        if (__instance.Strategy is { } camera && Floors.Length > 0)
        {
            // Placed over someone, the height asked from is theirs; the ground under the eye goes with that of the point looked at.
            var pivot = camera.PivotXz;
            float from = x == pivot.X && z == pivot.Y && !float.IsNegativeInfinity(top) ? top - KenshiCamera.FeatureRayLift : camera._pivotY;
            if (LowerFloor(pivot.X, pivot.Y, from) is { } low)
            {
                __result = low;
                return;
            }
            if (FloorNear(x, z, from, out var level, out _))
            {
                __result = level;
                return;
            }
        }
        if (_tunnels.Length == 0) return;
        if (CameraTunnel(__instance.Strategy) is { } inside)
        {
            // Also for the ground under the eye: in a corridor going down it is higher, and would take the camera into the ceiling.
            __result = inside.FloorAt(__instance.Strategy.PivotXz.X, __instance.Strategy.PivotXz.Y);
            return;
        }
        if (Under(x, z) is not { } t) return;
        float y = top - KenshiCamera.FeatureRayLift, high = Height(x, z), floor = t.FloorAt(x, z);
        __result = float.IsNegativeInfinity(top) || MathF.Abs(y - floor) < MathF.Abs(y - high) ? floor : high;
    }

    /// Camera distance that fit in the tunnel this frame.
    static float _fits = float.PositiveInfinity;

    /// Inside the tunnel the camera stays between the walls: it shortens the distance instead of entering the rock. It is the last step before drawing,
    /// so it also works for the camera that follows a character.
    static void StopAtRock(CameraSync __instance)
    {
        var game = GetHost!(__instance);
        _fits = float.PositiveInfinity;
        if (_tunnels.Length == 0) return;
        var camera = game.Camera;
        if (game.Session.Camera.IsFree || game.Session.Camera.Strategy is not { } looking || CameraTunnel(looking) is null
            || CavityAt(camera.Target.X, camera.Target.Z, looking._pivotY) is not { } t) return;
        // The game has just lifted the camera over the mountain; here it looks at whoever is on the floor.
        var target = camera.Target with { Y = (LowerFloor(camera.Target.X, camera.Target.Z, looking._pivotY) ?? t.FloorAt(camera.Target.X, camera.Target.Z)) + LookHeight };
        if (!InTunnel(target)) return;

        camera.Target = target;
        var to = -camera.Forward;
        // The wall can't get too close to the eye, not even sideways. With someone right against it the clearance is smaller.
        float clearance = MathF.Min(TunnelAt(target)!.Inside(target) * 0.9f, Clearance);
        bool TooTight(Vector3 p) => p.Y < Height(p.X, p.Z) && !(TunnelAt(p) is { } v && v.Inside(p) >= clearance && p.Y >= v.FloorAt(p.X, p.Z) + clearance);
        float before = 0;
        for (float d = 3; d < camera.Distance + Clearance; before = d, d += 3)
        {
            if (!TooTight(target + to * d)) continue;
            for (int i = 0; i < 8; i++)
            {
                float mid = (before + d) / 2;
                if (TooTight(target + to * mid)) d = mid; else before = mid;
            }
            camera.Distance = _fits = MathF.Max(before - 2, 2);
            return;
        }
    }

    const float Clearance = 8, LookHeight = 12; // from the camera to the rock; from the floor to the point it looks at

    /// Zoom starts from the distance on screen, not from the one the rock shortened.
    static bool ZoomInside(StrategyCamera __instance, float input)
    {
        if (_fits >= __instance.Distance) return true;
        if (input < 0) return false;
        __instance.Distance = MathF.Max(_fits, KenshiCamera.MinDistance);
        return true;
    }

    static Vector3 _wasFlying;
    const float FreeClearance = 3;

    /// The free camera and the photo mode one go in too: the game would lift them over the mountain. When they hit rock, they stay where they were.
    static bool FlyInside(FreeCamera __instance)
    {
        var p = __instance.Position;
        bool Fits(Vector3 q) => TunnelAt(q) is { } v && v.Inside(q) >= FreeClearance;
        if (_tunnels.Length == 0 || p.Y >= Height(p.X, p.Z) + FreeClearance) return true;
        if (!Fits(p))
        {
            if (Vector3.DistanceSquared(p, _wasFlying) > 150 * 150 || !Fits(_wasFlying)) return true;
            __instance.Position = _wasFlying;
            __instance.Velocity = Vector3.Zero;
            return false;
        }
        _wasFlying = p;
        return false;
    }

    const float PanZoom = 300;

    /// The game pans the camera in proportion to the zoom, and between walls the zoom is short: there it pans as if it were farther away.
    static void BeforePan(StrategyCamera __instance, ref float h, out (Vector2 From, bool Inside) __state)
    {
        var from = __instance.PivotXz;
        __state = (from, _tunnels.Length > 0 && CameraTunnel(__instance) is not null);
        if (__state.Inside || Array.Exists(_tunnels, t => t.NearMouth(__instance.Pivot) && Vector2.Distance(from, new(t.Origin.X, t.Origin.Z)) < t.Reach + 60)) h *= MathF.Max(PanZoom / __instance.Distance, 1);
    }

    /// The point the camera follows slides along the tunnel wall.
    static void StayInsideWalls(StrategyCamera __instance, (Vector2 From, bool Inside) __state)
    {
        var from = __state.From;
        if (!__state.Inside)
        {
            // Coming over the dug ground of the entrance, it goes in. Height alone would not do: with the eye still over the ground outside,
            // the game holds the camera high, and it would go on over the mountain.
            var updated = __instance.PivotXz;
            if (_tunnels.Length > 0 && Under(updated.X, updated.Y) is { } enters && Height(from.X, from.Y) < enters.FloorAt(updated.X, updated.Y) + 25)
                __instance._pivotY = enters.FloorAt(updated.X, updated.Y);
            return;
        }
        var step = __instance.PivotXz - from;
        if (IsFree(step)) return;
        // Turns the step to whichever side is free, dropping what went against the wall.
        for (float detour = 0.25f; detour < 1.5f; detour += 0.25f)
            for (int side = -1; side <= 1; side += 2)
            {
                var d = Vector2.Transform(step, Matrix3x2.CreateRotation(detour * side)) * MathF.Cos(detour);
                if (!IsFree(d)) continue;
                __instance.PivotXz = from + d;
                return;
            }
        __instance.PivotXz = from;

        bool IsFree(Vector2 d)
        {
            // Follows the cavity floor, or leaves through the mouth to ground on the same level.
            var p = from + d;
            float terrain = Height(p.X, p.Y);
            if (CavityAt(p.X, p.Y, __instance._pivotY) is not { } t) return terrain < __instance._pivotY + 12;
            float floor = t.FloorAt(p.X, p.Y);
            return terrain < floor + 12 || t.Inside(new(p.X, floor + 4, p.Y)) > 0;
        }
    }

    static IEnumerable<CodeInstruction> ReadLayer(IEnumerable<CodeInstruction> code) => code.MethodReplacer(
        AccessTools.PropertyGetter(typeof(TerrainEditLayer), nameof(TerrainEditLayer.Shared)), AccessTools.Method(typeof(CaveView), nameof(ViewLayer)));

    static TerrainEditLayer ViewLayer() => Layer;

    static void PlantOnTop(FoliageWorld __instance) => __instance.Terrain = Layer;

    static void ClearRocks(ref GroupedFoliageZone __result) => __result = Stones.Weed(Stones.Clear(__result, _digs, Halls.Install!), Fused.Floors(TerrainEditLayer.Shared.Current, _c.Id));

    #endregion

    // What is seen of a trench and of a dig from outside. Neither changes, and there are many more of them than what a bite touches.
    static readonly ConditionalWeakTable<TerrainPatch, Tuple<Cave, TerrainPatch>> Trenches = new();
    static readonly ConditionalWeakTable<DigView, Tuple<TerrainPatch?>> Mouths = new();

    static TerrainPatch EntranceOf(Cave cave, TerrainPatch trench)
    {
        if (Trenches.TryGetValue(trench, out var made) && ReferenceEquals(made.Item1, cave)) return made.Item2;
        var entrance = cave.Entrance(trench);
        Trenches.AddOrUpdate(trench, new(cave, entrance));
        return entrance;
    }

    static void Publish()
    {
        var game = TerrainEditLayer.Shared;
        var now = (game.Current, game.Maps, _digs, _caves);
        if (now == _seen) return;
        _seen = now;
        var patches = game.Current;
        if (!_drawCavities) // given up: the trenches show as they are, open to the sky
        {
            Layer.Publish(patches);
            Layer.PublishMaps(game.Maps);
            return;
        }
        // After loading, the soil comes before the digs. It waits for them, or the rocks would be laid out with nothing dug yet.
        foreach (var early in patches.All)
            if (early.Id.StartsWith(_c.Id + "/", StringComparison.Ordinal) && char.IsAsciiDigit(early.Id[_c.Id.Length + 1])
                && !Array.Exists(_digs, o => early.Id.EndsWith("/" + o.Id, StringComparison.Ordinal))) patches = patches.Without(early.Id);
        // The rock drawn stays up to the walls of what is set into it: a hole in it shows the building.
        foreach (var set in patches.All)
            if (set.Id.StartsWith(_c.Id + "/" + Fused.Prefix, StringComparison.Ordinal)) patches = patches.Without(set.Id);
        // Coming out of a cave there is no mouth on the outside: the mountain above stays as it is.
        patches = Outside.Of(patches, _c.Id, _digs, _caves,
            o => FromCave(new Tunnel(o.Plan, o.Floor, 0), _caves).Throat is null ? Mouths.GetValue(o, d => new(d.Entrance())).Item1 : null, EntranceOf);
        Layer.Publish(patches);
        Layer.PublishMaps(game.Maps);
    }

    internal static void Follow(Meitou.Simulation.WorldSnapshot snapshot, DigView[] digs, Cave[] caves)
    {
        if (!_drawCavities) return;
        (_digs, _caves) = (digs, caves);
        Publish();
        Fused.Follow(snapshot, TerrainEditLayer.Shared.Current, Layer.Current, _c.Id, digs, caves);
    }

    /// Height of the visible terrain.
    public static float Height(float x, float z)
    {
        if (_terrain is { } t) return t.HeightAt(x, z);
        if (!_drawCavities) return _c.Terrain.HeightAt(x, z);
        _map ??= TerrainHeightmap.Open(TerrainHeightmap.PathOf(Halls.Install!), Layer);
        return _map.HeightAt(x, z);
    }

    internal static float Height(float x, float z, TerrainPatches visible) => _c.Terrain._host.Patched.HeightAt(x, z, visible);

    // Meshing is serial, but the rocks people place ask too. The last colour tile is usually shared by nearby caves and successive digs.
    static readonly Lock ToneLock = new();
    static ((int X, int Z) Tile, RgbaImage? Image)? _colourTile;

    static Vector3? ToneAt(float x, float z)
    {
        lock (ToneLock) return Read();

        Vector3? Read()
        {
            const int side = TerrainMaps.OverlayTiles;
            float u = (x / (float)WorldLayout.WorldSize + 0.5f) * side, v = (z / (float)WorldLayout.WorldSize + 0.5f) * side;
            var leaf = (Math.Clamp((int)u, 0, side - 1), Math.Clamp((int)v, 0, side - 1));
            if (_colourTile is not { } cached || cached.Tile != leaf)
            {
                string file = TerrainMaps.OverlayTile(Halls.Install!, "colour", leaf.Item1, leaf.Item2);
                _colourTile = (leaf, File.Exists(file) ? TextureLoader.LoadImage(File.ReadAllBytes(file)) : null);
            }
            if (_colourTile.Value.Image is not { } map) return null;
            int i = Math.Clamp((int)((u - leaf.Item1) * map.Width), 0, map.Width - 1), j = Math.Clamp((int)((v - leaf.Item2) * map.Height), 0, map.Height - 1);
            int p = (j * map.Width + i) * 4;
            return new Vector3(map.Pixels[p], map.Pixels[p + 1], map.Pixels[p + 2]) / 255;
        }
    }

    /// The terrain shader tints the cliff from the local colour map and applies the biome's brightness.
    static Vector3? CliffTint(BiomeTerrain? biome, Vector3? colour) => biome is null ? null
        : Vector3.Lerp(Vector3.One, colour is { } map ? map * 1.2f : Vector3.One, biome.OverlayMult.X) * biome.BrightnessFix;

    static readonly Dictionary<string, Vector3?> Averages = [];

    static Vector3? Average(string? entry)
    {
        if (entry is null) return null;
        if (Averages.TryGetValue(entry, out var finished)) return finished;
        string? file = Meitou.Data.Physics.CollisionPaths.Resolve(Halls.Install!, entry);
        if (file is null || !File.Exists(file)) return Averages[entry] = null;
        var smallest = TextureLoader.LoadFile(file).Levels[^1];
        var sum = Vector3.Zero;
        for (int p = 0; p < smallest.Pixels.Length; p += 4) sum += new Vector3(smallest.Pixels[p], smallest.Pixels[p + 1], smallest.Pixels[p + 2]);
        return Averages[entry] = sum / 255 / (smallest.Pixels.Length / 4);
    }

    /// The tone of the stone and that of the other decorations in the open: the stone sits between the cliff's color and the ground's, so the entrance does not stand out.
    static (Vector3 Stone, Vector3 Decoration) Tones(Vector3 map, BiomeTerrain? biome)
    {
        if (biome is null || Average(biome.Diffuse[(int)TerrainLayer.Cliff]) is not { } stone
            || Average(biome.Diffuse[(int)TerrainLayer.Base]) is not { } ground) return (map, map);
        var target = Vector3.Lerp(stone, ground, 0.5f) * 0.9f;
        var tone = Vector3.Clamp(target / Vector3.Max(stone, new(0.02f)), new(0.5f), new(2.2f)) * map;
        return (tone, map);
    }

    const string Fog = "48446-Newwworld.mod", Flies = "55393-Newwworld.mod", Flakes = "48459-Newwworld.mod";
    static int _airFrame;
    /// Where the world was last drawn from.
    static Vector3 _eye;
    const float SeeUpTo = 5000;

    /// Low fog in the rooms and flies over the bones, only in nearby caves.
    static void Air(Cave[] caves)
    {
        if (++_airFrame % 120 != 1 || _terrain is null) return;
        foreach (var c in caves)
        {
            var rooms = c.Rooms;
            if (Vector3.Distance(c.Origin, _eye) > c.Reach + 1200) continue;
            var mood = MoodOf(c);
            float fog = (c.Kind == CaveKind.Town ? 0.06f : 0.15f) * MathF.Sqrt(mood.Fog);
            foreach (var (s, radius) in rooms.Zip(c.Radii).Where(o => !Halls.Near(o.First, 170))) _c.KeepEffect(Fog, EffectAnchor.At(s + new Vector3(0, 6, 0)).Scaled(fog * radius / 80), 8, mood.Haze);
            if (MoodOf(c).Flakes)
                foreach (var s in rooms) _c.KeepEffect(Flakes, EffectAnchor.At(s + new Vector3(0, 60, 0)).Scaled(0.7f), 8);
            if (c.Kind is CaveKind.Den or CaveKind.Empty) _c.KeepEffect(Flies, EffectAnchor.At(rooms.MaxBy(s => Vector2.DistanceSquared(new(s.X, s.Z), c.Mouth)) + new Vector3(0, 10, 0)), 8);
        }
    }

    /// Meshes are made one at a time, off the frame.
    internal static Task<T> Later<T>(Func<T> make)
    {
        var made = _queue.ContinueWith(_ => make(), TaskScheduler.Default);
        _queue = made;
        return made;
    }

    /// How far inside a tunnel or cave, negative in the rock.
    internal static float Room(Vector3 p)
    {
        var s = _spaces;
        if (s.All.Length == 0) return -100;
        float best = -100;
        for (int i = s.Next(0, p.X, p.Z); i < s.All.Length; i = s.Next(i + 1, p.X, p.Z))
        {
            var t = s.All[i];
            if (t.InPlan(p.X, p.Z) && t.Inside(p) is var inside && inside > best) best = inside;
        }
        return best;
    }

    /// What the mountain is made of there, for rock that is seen in the open.
    /// The level ground there, like the terrain draws it.
    internal static (string Material, Vector3 Tint, Vector2 Tiling) SoilAt(Vector2 p)
    {
        var biome = BiomeAt(p.X, p.Y);
        return (Material(biome, TerrainLayer.Base), (ToneAt(p.X, p.Y) is { } map ? map * 1.2f : Vector3.One) * (biome?.BrightnessFix ?? 1), (biome?.Tiling[(int)TerrainLayer.Base] ?? new(20, 20)) / 5000);
    }

    /// Like the terrain beside it is drawn: the same texture, tint and scale.
    internal static (string Material, Vector3 Tint, Vector2 Tiling, string Suffix) RockAt(Vector2 p)
    {
        var biome = BiomeAt(p.X, p.Y);
        return (Material(biome), CliffTint(biome, ToneAt(p.X, p.Y)) ?? Vector3.One, (biome?.Tiling[(int)TerrainLayer.Cliff] ?? new(20, 20)) / 5000, OpenSky);
    }

    /// Terrain height before any digging.
    static float Original(float x, float z) => _c.Terrain.BaseHeightAt(x, z);

    static double _waterClock;

    /// The water that falls in this cave right now: digging through its place ends it.
    public static Springs.Spring? SpringOf(Cave c) => Drawings.TryGetValue(c.Id, out var d) && d.Current is { Falls.Length: > 0 } ? Springs.Of(c, MoodOf(c)) : null;

    /// Water stands still while the game is paused.
    public static void Flow(float seconds) => _waterClock = (_waterClock + seconds) % 3600;

    /// Draws this frame's tunnels and caves.
    /// A room of a town shows once its passage is well past the wall: the wall of a large hall is too coarse for a shallow one to close behind it.
    static bool Shows(DigView o) => o.TunnelEnd is { } end && (o.Finished || end - o.Plan.Shape.Start >= 60 || DigWork.TownOf(o.Planner) is null);

    public static void Draw(DigView[] digs, Cave[] caves)
    {
        if (!_drawCavities) return;
        if (!Hooks.RunWith("the rock of caves", (Digs: digs, Caves: caves), false, static s => { Render(s.Digs, s.Caves); return true; })) GiveUp();
    }

    /// Without the rock nothing else of it may stay: the hidden trench would be a hole nobody sees.
    static void GiveUp()
    {
        _drawCavities = false;
        (_holes, _tunnels, _undrawn, _indoorTowns, _seen) = ([], [], [], [], default);
        (_renderDigs, _renderCaves, _renderWorkPending) = (null, null, true);
        (_prevVisibleCaves, _prevVisibleWho, _prevVisibleAnimal, _openCavities) = ([], [], [], []);
    }

    static DigView[]? _renderDigs;
    static Cave[]? _renderCaves;
    static float _renderDarkness = float.NaN;
    static object? _renderFused;
    static bool _renderWorkPending = true;
    static readonly List<Cave> VisibleCaveBuf = [];
    static Cave[] _prevVisibleCaves = [];
    static string[] _prevVisibleWho = [];
    static bool[] _prevVisibleAnimal = [];
    static (string Id, ICavity Cavity)[] _openCavities = [];
    static readonly List<WorldLight> LampBuf = [];
    static readonly HashSet<string> LoadedMeshes = new(StringComparer.Ordinal);
    static int _renderFrame, _loadedFrame = -1;

    static void Render(DigView[] digs, Cave[] caves)
    {
        _renderFrame++;
        Fused.Draw(_c);

        var eye2 = new Vector2(_eye.X, _eye.Z);
        VisibleCaveBuf.Clear();
        for (int i = 0; i < caves.Length; i++)
        {
            var c = caves[i];
            float reach = Drawings.ContainsKey(c.Id) ? SeeUpTo + 600 : SeeUpTo;
            if (Vector2.DistanceSquared(c.Mouth, eye2) < reach * reach) VisibleCaveBuf.Add(c);
        }
        // Nearest first, as before: the background meshing queue takes this order. Id breaks ties deterministically.
        VisibleCaveBuf.Sort(static (a, b) =>
        {
            var eye = new Vector2(_eye.X, _eye.Z);
            int d = Vector2.DistanceSquared(a.Mouth, eye).CompareTo(Vector2.DistanceSquared(b.Mouth, eye));
            return d != 0 ? d : string.CompareOrdinal(a.Id, b.Id);
        });

        bool visibleChanged = VisibleCaveBuf.Count != _prevVisibleCaves.Length;
        if (!visibleChanged)
            for (int i = 0; i < VisibleCaveBuf.Count; i++)
                if (!ReferenceEquals(VisibleCaveBuf[i], _prevVisibleCaves[i]) || VisibleCaveBuf[i].Who != _prevVisibleWho[i] || VisibleCaveBuf[i].Animal != _prevVisibleAnimal[i]) { visibleChanged = true; break; }

        bool inputsChanged = visibleChanged
            || !ReferenceEquals(digs, _renderDigs)
            || !ReferenceEquals(caves, _renderCaves)
            || _renderDarkness != Darkness
            || !ReferenceEquals(Fused.Standing, _renderFused);

        if (inputsChanged || _renderWorkPending)
        {
            (_renderDigs, _renderCaves, _renderDarkness, _renderFused) = (digs, caves, Darkness, Fused.Standing);
            if (visibleChanged)
            {
                _prevVisibleCaves = [.. VisibleCaveBuf];
                var who = new string[VisibleCaveBuf.Count];
                var animals = new bool[VisibleCaveBuf.Count];
                for (int i = 0; i < who.Length; i++) { who[i] = VisibleCaveBuf[i].Who; animals[i] = VisibleCaveBuf[i].Animal; }
                (_prevVisibleWho, _prevVisibleAnimal) = (who, animals);
            }

            if (inputsChanged)
            {
                _openCavities = [.. digs.Where(Shows).Select(o => (o.Id, (ICavity)FromCave(o.Tunnel!, caves))),
                    .. digs.SelectMany(FloorLink.Carved).Select(p => (p.Id, (ICavity)p.Piece)),
                    .. Joints.Between(digs).Select(j => (j.Id, (ICavity)j.Piece)),
                    .. VisibleCaveBuf.Select(c => (c.Id, (ICavity)c))];
                foreach (string id in Drawings.Keys.Except(_openCavities.Select(t => t.Id)).ToArray())
                {
                    Drawings.Remove(id, out var outside);
                    var last = outside!.Next ?? outside.Current;
                    if (outside.Next is not null) Discard(outside.Current);
                    if (last is not null && outside.IsCave) Keep(id, last);
                    else Discard(last);
                    outside.Making?.ContinueWith(t => Discard(t.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
                }
                Connect(_openCavities);
            }

            var holes = new List<(InteriorVolume, InteriorVolume, ICavity)>();
            bool pending = false;
            for (int i = 0; i < _openCavities.Length; i++)
            {
                var (id, cavity) = _openCavities[i];
                var (neighbors, group, signature) = _links[id];
                if (!Drawings.TryGetValue(id, out var d)) Drawings[id] = d = new() { IsCave = cavity is Cave };
                if (d.Next is null && d.Making is null && d.Requested != signature)
                {
                    d.Requested = signature;
                    var ground = GroundOf(cavity);
                    if (d.IsCave && Back(id, signature, ground) is { } same) (d.Next, d.Wait) = (same, LoadingFrames);
                    else _queue = d.Making = _queue.ContinueWith(_ => Make(id, cavity, neighbors, group, ground) with { Signature = signature, Ground = ground }, TaskScheduler.Default);
                }
                if (d.Making is { IsCompleted: true } finished)
                {
                    d.Making = null;
                    if (finished.IsCompletedSuccessfully) (d.Next, d.Wait) = (finished.Result, LoadingFrames);
                    else _c.Log($"could not build the rock of {id}: {finished.Exception?.InnerException?.Message}"); // the previous one stays until something changes there
                }
                if (d.Next is { } fresh && (--d.Wait <= 0 || d.Wait < LoadingFrames - 3 && Hooks.RunWith("waiting for the rock to load", fresh, false, static f => IsLoaded(f))))
                {
                    Discard(d.Current);
                    (d.Current, d.Next) = (fresh, null);
                }
                if (d.Making is not null || d.Next is not null || d.Requested != signature) pending = true;
                if (d.Current is { } current) holes.Add((current.Hole, current.InsideMask, cavity));
            }
            _renderWorkPending = pending;
            _holes = [.. holes];
            _undrawn = Array.FindAll(caves, c => !Drawings.TryGetValue(c.Id, out var d) || d.Current is null);
            _tunnels = [.. _openCavities.Select(t => t.Cavity)];
            _indoorTowns = [.. _tunnels.OfType<Cave>().Where(c => c.IndoorTown)];
        }

        CleanUp();
        LampBuf.Clear();
        for (int i = 0; i < _openCavities.Length; i++)
        {
            var (id, cavity) = _openCavities[i];
            if (!Drawings.TryGetValue(id, out var d)) continue;
            // Finished digs and floors all over the world stay in the links; only those near the eye are drawn this frame.
            if (cavity is not Cave)
            {
                float reach = SeeUpTo + 600 + cavity.Reach, dx = cavity.Origin.X - eye2.X, dz = cavity.Origin.Z - eye2.Y;
                if (dx * dx + dz * dz > reach * reach) continue;
            }
            var group = _links[id].Group;
            bool within = cavity is Tunnel && Array.Exists(group, c => c.Inside(_eye) > 0);
            Show(d.Current, within);
            if (d.Current is { Falls.Length: > 0 } wet && Vector3.Distance(cavity.Origin, _eye) < cavity.Reach + 900)
                foreach (var (part, water) in Springs.Moving(wet.Falls, _waterClock)) _c.Meshes.Draw($"{id}-fall-{part}", [water], null);
            Show(d.Next, within);
            if (d.Current is { Glows.Length: > 0 } lit && Vector3.Distance(cavity.Origin, _eye) < cavity.Reach + 900)
                foreach (var g in lit.Glows) LampBuf.Add(new WorldLight(g + new Vector3(0, 5, 0), new Vector3(0.35f, 0.85f, 0.8f), 0.55f, 75, WorldLightType.Point, -Vector3.UnitY, 0, 0, 1,
                    WorldLightEffect.Pulse, WorldLightRule.WhenBuildingOn, true, 0, "excavation-glow", "excavation", "excavation/" + id));
        }
        if (LampBuf.Count > 0) _c.Meshes.Lamps([.. LampBuf.OrderBy(l => Vector3.DistanceSquared(l.Position, _eye)).Take(10)]);
        Air(caves);

        static void Show(Rendered? rendered, bool within)
        {
            foreach (var (key, tint, meshes) in rendered?.Parts ?? [])
                _c.Meshes.Draw(key, meshes, tint);
            // Out of sight it waits far below instead of being unloaded, so it is there the moment the eye goes in.
            if (rendered?.Screen is { } screen)
                _c.Meshes.Draw(screen.Key, within ? screen.Shown : screen.Hidden, screen.Tint);
        }
    }

    const int MostKept = 6;
    const long MostBytes = 400L << 20;
    static readonly List<(string Id, Rendered Rock, long Bytes)> Kept = []; // the last one left is at the end

    /// The rock of a cave out of sight stays on the disk for when the eye comes back.
    static void Keep(string id, Rendered rock)
    {
        Kept.Add((id, rock, rock.Files.Sum(f => new FileInfo(f) is { Exists: true } file ? file.Length : 0)));
        while (Kept.Count > MostKept || Kept.Sum(k => k.Bytes) > MostBytes)
        {
            Discard(Kept[0].Rock);
            Kept.RemoveAt(0);
        }
    }

    /// The rock kept of this cave, when it would come out the same now.
    static Rendered? Back(string id, string signature, TerrainPatches ground)
    {
        int at = Kept.FindIndex(k => k.Id == id);
        if (at < 0) return null;
        var rock = Kept[at].Rock;
        Kept.RemoveAt(at);
        if (rock.Signature == signature && rock.Ground.All.SequenceEqual(ground.All)) return rock;
        Discard(rock);
        return null;
    }

    /// The visible ground around a cavity: only the patches that reach it, because each height asked for looks through all of them.
    static TerrainPatches GroundOf(ICavity c)
    {
        float reach = c.Reach + 200;
        var (c0, r0) = WorldLayout.ToSample(c.Origin.X - reach, c.Origin.Z - reach);
        var (c1, r1) = WorldLayout.ToSample(c.Origin.X + reach, c.Origin.Z + reach);
        var near = TerrainPatches.Empty;
        foreach (var p in Layer.Current.All)
            if (p.Column0 <= c1 && p.Column0 + p.Columns >= c0 && p.Row0 <= r1 && p.Row0 + p.Rows >= r0) near = near.With(p);
        return near;
    }

    static readonly Dictionary<string, int> Used = new(StringComparer.OrdinalIgnoreCase); // how many drawings hold each file

    /// Writes a mesh under a name made from what is in it. The game simplifies each new name for drawing at a distance, which takes seconds,
    /// so rock that comes out the same has to be the same file. Each call is one use, that Discard gives back.
    internal static string Store(Mesh mesh, string material, string suffix = ".mesh", Func<Vector3, Vector3, Vector4>? paint = null)
    {
        byte[] content = mesh.Write(material, paint);
        string file = Path.Combine(Folder, $"excavation-{Convert.ToHexStringLower(SHA256.HashData(content))[..24]}{suffix}");
        lock (Used)
        {
            int uses = Used.GetValueOrDefault(file);
            Used[file] = uses + 1;
            if (uses > 0) return file;
        }
        // Meshes are made one at a time, and nobody else knows the name yet.
        if (!File.Exists(file) || new FileInfo(file).Length != content.Length) File.WriteAllBytes(file, content);
        return file;
    }

    const int KeepFor = 60_000; // ms before deleting what left the scene: the game may still be reading it
    static readonly ConcurrentQueue<(long When, string[] Files)> Trash = [];

    static void Discard(Rendered? old)
    {
        if (old is not null) Discard(old.Files);
    }

    internal static void Discard(string[] files) => Trash.Enqueue((Environment.TickCount64 + KeepFor, files));

    /// Every bite redoes the rock, and a cave's takes more than 10 MB: without this an afternoon of digging would fill the disk.
    static void CleanUp()
    {
        while (Trash.TryPeek(out var old) && old.When < Environment.TickCount64 && Trash.TryDequeue(out old))
            foreach (string file in old.Files)
                lock (Used)
                {
                    int uses = Used.GetValueOrDefault(file) - 1;
                    if (uses > 0) Used[file] = uses; // something drawn or kept has the same rock
                    else
                    {
                        Used.Remove(file);
                        try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // goes away with the folder
                    }
                }
    }

    static (string Id, ICavity Cavity)[] _linked = [];
    static float _linkedDarkness;
    static object? _linkedSet;
    static Dictionary<string, (ICavity[] Neighbors, ICavity[] Group, string Signature)> _links = [];

    /// For each cavity: who touches it and everything that can be reached from it inside, always in the same order. Only redone when something changes.
    static void Connect((string Id, ICavity Cavity)[] openCavities)
    {
        if (_linkedDarkness == Darkness && _linkedSet == Fused.Standing && openCavities.SequenceEqual(_linked)) return;
        (_linked, _linkedDarkness, _linkedSet) = (openCavities, Darkness, Fused.Standing);
        _links = [];
        if (Touching.Count > 50_000) Touching.Clear(); // pieces of worlds and shapes long gone
        var touching = openCavities.ToDictionary(t => t.Id, t => openCavities.Where(v => v.Id != t.Id
            && Vector3.Distance(v.Cavity.Origin, t.Cavity.Origin) < v.Cavity.Reach + t.Cavity.Reach && Touches(t.Cavity, v.Cavity)).ToArray());
        var opening = openCavities.ToDictionary(t => t.Id, t => touching[t.Id].Where(v => Touches(t.Cavity, v.Cavity, 0)).Select(v => v.Id).ToArray());
        foreach (var (id, cavity) in openCavities)
        {
            var reached = new HashSet<string>(StringComparer.Ordinal) { id };
            var next = new Queue<string>([id]);
            while (next.TryDequeue(out var here))
                foreach (string other in opening[here])
                    if (reached.Add(other)) next.Enqueue(other);
            var group = openCavities.Where(t => reached.Contains(t.Id)).OrderBy(t => t.Cavity is Cave ? 1 : 0).ThenBy(t => t.Id, StringComparer.Ordinal).ToArray();
            _links[id] = ([.. touching[id].Select(t => t.Cavity)], [.. group.Select(t => t.Cavity)],
                string.Join(',', touching[id].Select(t => t.Cavity is Tunnel dug ? AsSeenFrom(cavity, dug).Signature : t.Cavity.Signature).Prepend(cavity.Signature).Append(string.Join('+', group.Select(t => t.Id))))
                    + $" {Darkness} {(cavity is Cave c ? $"{MoodOf(c).Name} {Decorations.Of(c)} {Fused.GateOf(c)?.Id}" : Fused.GateOf(cavity)?.Id)}");
        }
    }

    static readonly Dictionary<(ICavity, Tunnel), (float From, float To)> Reaches = [];

    /// The tunnel as far as it changes the rock of the cave or tunnel it leaves from. Each bite moves its end, but what is dug away from there changes nothing,
    /// and rock takes long to make. When the tunnel is done it is made once more, for the light.
    internal static Tunnel AsSeenFrom(ICavity near, Tunnel t)
    {
        if (t.End >= t.Plan.Shape.End || near is Tunnel && t.Ramp is not null || near is Tunnel { Ramp: not null }) return t;
        if (near is Tunnel other) near = other with { End = other.Plan.Shape.End + 4 };
        if (Reaches.Count > 5_000) Reaches.Clear();
        var whole = t with { End = t.Plan.Shape.End + 4 };
        if (!Reaches.TryGetValue((near, whole), out var reach)) Reaches[(near, whole)] = reach = ReachIn(near, whole);
        return t with { End = Math.Clamp(t.End, reach.From, reach.To) };
    }

    const float Nearing = 34; // how far from another space the relief of the rock starts to fade: only an end closer than that changes it

    /// Where along the tunnel its end can be for the other one to notice.
    static (float From, float To) ReachIn(ICavity near, Tunnel t)
    {
        const float step = 12, beside = 48, closing = 40; // how far the light of a wall looks; the rounded end and a little more
        float first = float.MaxValue, last = float.MinValue;
        for (float x = t.Start - step; x <= t.End + step; x += step)
        {
            float width = t.Section(Math.Clamp(x, t.Start, t.Plan.Shape.End - 24)).Width + beside;
            for (float y = -width; y <= width; y += step)
            {
                var m = t.Plan.ToMap(new(x, y));
                if (near is Cave cave && cave.Clearance(m.X, m.Y) < -step) continue;
                float floor = t.FloorAt(m.X, m.Y), top = t.Ceiling(m.X, m.Y) + beside;
                for (float h = floor - beside; h <= top; h += step)
                {
                    if (near.Field(new(m.X, h, m.Y)) <= -step) continue;
                    (first, last) = (MathF.Min(first, x), MathF.Max(last, x));
                    break;
                }
            }
        }
        return first > last ? (t.End, t.End) : (first - Nearing - step, last + step + closing);
    }

    static readonly Dictionary<(Plan, float), float?> Throats = [];
    static Cave[] _throatsOf = [];

    /// A piece dug into a cave wall starts at the foot of the wall, a little past what is seen of it: it moves back so the two spaces meet.
    static Tunnel FromCave(Tunnel t, Cave[] caves)
    {
        if (t.Plan.Link > 0) return t;
        lock (Throats)
        {
            if (!ReferenceEquals(caves, _throatsOf) && !caves.SequenceEqual(_throatsOf))
            {
                _throatsOf = caves;
                Throats.Clear();
            }
            if (!Throats.TryGetValue((t.Plan, t.Floor), out var throat))
                Throats[(t.Plan, t.Floor)] = throat = caves.Where(c => Vector2.Distance(new(c.Origin.X, c.Origin.Z), t.Plan.Origin) < c.Reach + t.Reach)
                    .Select(c => t.LeadOutOf(c).Throat).FirstOrDefault(g => g is not null);
            return throat is null ? t : t with { Throat = throat };
        }
    }

    static volatile Cave[] _undrawn = [];

    /// Is a cave behind it still without its rock? A hole made there now would show the sky.
    internal static bool Bare(Vector2[] hull) => Array.Exists(_undrawn, c => Fused.Across(hull, c.Wall));

    static MovingMeshes? _loose;

    /// Are the meshes already on the graphics card?
    static bool IsLoaded(Rendered fresh)
    {
        if (_loose is not { } loose) return false;
        if (_loadedFrame != _renderFrame)
        {
            _loadedFrame = _renderFrame;
            LoadedMeshes.Clear();
            foreach (var slot in loose._slots.Values)
            {
                var instances = slot.Instances;
                for (int i = 0; i < instances.Count; i++)
                    if (instances[i].Gpu is not null) LoadedMeshes.Add(instances[i].Placed.MeshPath);
            }
        }
        for (int i = 0; i < fresh.Parts.Length; i++)
        {
            var meshes = fresh.Parts[i].Meshes;
            for (int j = 0; j < meshes.Length; j++)
                if (!LoadedMeshes.Contains(meshes[j].Mesh)) return false;
        }
        return true;
    }

    static readonly Dictionary<(ICavity, ICavity, float), bool> Touching = [];

    /// A tunnel only redoes the rock of whatever it will touch once finished. With "near" at 0, only when one really opens into the other.
    static bool Touches(ICavity a, ICavity b, float near = 25)
    {
        bool breach = a is Tunnel { Ramp: not null } || b is Tunnel { Ramp: not null };
        if (!breach)
        {
            if (a is Tunnel ta) a = ta with { End = ta.Plan.Shape.End + 4 };
            if (b is Tunnel tb) b = tb with { End = tb.Plan.Shape.End + 4 };
        }
        if (a is not Tunnel && b is not Tunnel) return near > 0;
        if (Touching.TryGetValue((a, b, near), out bool sim)) return sim;
        var (tunnel, other) = a is Tunnel t ? (t, b) : ((Tunnel)b, a);
        float reach = tunnel.Plan.Shape.Reach + near;
        for (float x = tunnel.Start - near; x <= tunnel.End + near && !sim; x += 12)
            for (float y = -reach; y <= reach && !sim; y += 12)
            {
                if (!tunnel.Plan.Shape.Contains(new(x, y), near)) continue;
                var m = tunnel.Plan.ToMap(new(x, y));
                for (float h = -near; h <= 85 + near && !sim; h += 12)
                {
                    var point = new Vector3(m.X, tunnel.FloorAt(m.X, m.Y) + h, m.Y);
                    sim = (!breach || near > 0 || tunnel.Inside(point) > 0) && other.Inside(point) > 0;
                }
            }
        return Touching[(a, b, near)] = sim;
    }

    static bool _dry;

    /// Building material sets are shared with surface copies. Keep their textures and cache a dry variant for the town.
    static class DryRooms
    {
        /// Fails when the game no longer has what this needs.
        internal static void Check()
        {
            RuntimeHelpers.PrepareMethod(((Delegate)DryMaterials).Method.MethodHandle);
            RuntimeHelpers.PrepareMethod(((Delegate)Follow).Method.MethodHandle);
        }

        static readonly ConditionalWeakTable<ObjectMaterialSet, ObjectMaterialSet> DrySets = new();
        static readonly ConditionalWeakTable<ObjectMaterialSet, ObjectMaterialSet> OriginalSets = new();
        static readonly Func<ObjectPartMaterial, object> CopyPart = AccessTools.Method(typeof(object), "MemberwiseClone")
            .CreateDelegate<Func<ObjectPartMaterial, object>>();
        static readonly Action<ObjectPartMaterial, bool> SetDust = AccessTools.PropertySetter(typeof(ObjectPartMaterial), nameof(ObjectPartMaterial.Dust))
            .CreateDelegate<Action<ObjectPartMaterial, bool>>();
        static readonly Action<ObjectPartMaterial, bool> SetGroundBlend = AccessTools.PropertySetter(typeof(ObjectPartMaterial), nameof(ObjectPartMaterial.GroundBlend))
            .CreateDelegate<Action<ObjectPartMaterial, bool>>();

        static ObjectMaterialSet DryMaterials(ObjectMaterialSet original)
        {
            var parts = original.Parts.Select(part =>
            {
                var dry = (ObjectPartMaterial)CopyPart(part);
                SetDust(dry, false);
                SetGroundBlend(dry, false);
                return dry;
            }).ToArray();
            var set = new ObjectMaterialSet(parts);
            OriginalSets.Add(set, original);
            return set;
        }

        internal static void Follow(ObjectStreamer.Instance inst)
        {
            if (inst.Materials is not { } materials) return;
            bool dry = OriginalSets.TryGetValue(materials, out var original);
            if (InTownRock(inst))
            {
                if (!dry) inst.Materials = DrySets.GetValue(materials, DryMaterials);
            }
            else if (dry) inst.Materials = original;
        }
    }

    /// The game fades in what it loads; replaced rock has to be whole in the same frame.
    static void NoFade(WorldObjectRenderer __instance, ObjectStreamer.Instance inst, ref float __result)
    {
        _loose = __instance.Moving;
        if (inst.Placed.MeshPath.StartsWith(Folder, StringComparison.Ordinal)) __result = 1;
        if (_dry && inst.Placed.Kind is PlacedKind.BuildingPart or PlacedKind.BuildingDistant) DryRooms.Follow(inst);
    }

    static Rendered Make(string id, ICavity cavity, ICavity[] neighbors, ICavity[] group, TerrainPatches ground)
    {
        // Not the terrain as it is drawn right now: until the game has loaded it whole it is coarser, and the rock would stay cut to that.
        var land = new DrawnGround((x, z) => CaveView.Height(x, z, ground));
        float Height(float x, float z) => land.At(x, z);
        var origin = cavity.Origin;
        float roofStart = cavity is Tunnel tunnel ? tunnel.RoofStart(Height) : float.PositiveInfinity;
        float foot = cavity is Tunnel { Entrance: not null } entered ? entered.Foot(Height) : float.NegativeInfinity;
        // The terrain shapes the entrance, and the rock does not cross another tunnel.
        var whole = cavity.Rock(neighbors);
        bool gated = cavity is Cave shut && Fused.GateOf(shut) is not null; // the ground in front of it is the gate's
        // Ledges in the walls and blocks in the roof. Only the picture: walls give way and never close in on people.
        var hall = (cavity as Cave)?.Colossal;
        // Uneven ground, with rubble that came down along the walls. Low where people walk: they step on the smooth shape under it.
        if (cavity is Tunnel { Plan.Shape.IsStairs: false } or Cave { Kind: not CaveKind.Town }) whole.Relief((p, n) => Rubble(p + origin), p =>
        {
            var m = p + origin;
            if (MathF.Abs(m.Y - cavity.FloorAt(m.X, m.Z)) > 5) return 0;
            float wall = cavity is Cave c ? c.Clearance(m.X, m.Z) : cavity is Tunnel t && t.Plan.ToShape(m.X, m.Z) is var f ? 0.84f * t.Section(f.X).Width - MathF.Abs(f.Y) : 0;
            return Free(m) * (cavity is Cave ? 1 + 5 * (1 - Mood.Step(4, 46, wall)) : 0.8f + 1.4f * (1 - Mood.Step(2, 16, wall)));
        });
        whole.Relief((p, n) => Carved(p + origin, n, hall?.Outline(new(p.X + origin.X, p.Z + origin.Z)) > -80 ? 1.8f : 1) * (cavity is Tunnel low && n.Y < 0 ? Math.Clamp((low.Ceiling(p.X + origin.X, p.Z + origin.Z) - low.FloorAt(p.X + origin.X, p.Z + origin.Z)) / 70, 0.3f, 1) : 1), p =>
        {
            var m = p + origin;
            float much = Mood.Step(6, 26, m.Y - Level(cavity, m.X, m.Z)); // whole where the wall meets the floor
            return much > 0 ? much * Free(m) : 0;
        });

        float Free(Vector3 m)
        {
            float much = 1;
            if (much > 0 && cavity is Cave c) much *= Mood.Step(40, 110, Vector2.Distance(new(m.X, m.Z), c.Wall.Point));
            if (much > 0 && cavity.NearMouth(m)) much *= Mood.Step(15, 60, Height(m.X, m.Z) - m.Y);
            // The passage and the hall are two surfaces that overlap around the door.
            if (much > 0 && hall is not null) much *= Mood.Step(310, 430, Vector2.Distance(new(m.X, m.Z), hall.Door));
            // Also whole where two spaces meet, or there would be gaps between them.
            foreach (var v in neighbors) if (much > 0) much *= 1 - Mood.Step(-Nearing, -12, v.Field(m));
            return much;
        }
        // What is dug from inside a cave comes out level with its floor, which goes on up to the wall.
        var host = cavity is Tunnel { Throat: not null } ? neighbors.OfType<Cave>().FirstOrDefault() : null;
        if (host is not null) whole.Move(p =>
        {
            float x = p.X + origin.X, z = p.Z + origin.Z, above = p.Y + origin.Y - cavity.FloorAt(x, z), clearance;
            if (MathF.Abs(above) > 4 || (clearance = host.Clearance(x, z)) < -70) return p;
            float there = Level(host, x, z), change = there + (host.Kind == CaveKind.Town ? 0.2f : -0.3f) - cavity.FloorAt(x, z);
            return MathF.Abs(change) > 8 ? p : p with { Y = p.Y + change * Mood.Step(-70, -10, clearance) * (1 - MathF.Abs(above) / 4) };
        });
        // The first of the floor goes under the ground it comes out of, except for its edge, which hides the cut from those inside.
        if (cavity is Tunnel { Entrance: not null } ramp) whole.Move(p =>
        {
            float over = Height(p.X + origin.X, p.Z + origin.Z) - origin.Y;
            return p.Y > 0.5f || p.Y + 1.2f < over || ramp.Plan.ToShape(p.X + origin.X, p.Z + origin.Z).X < ramp.Start + 1 ? p : p with { Y = MathF.Min(p.Y, over - 0.5f) };
        });
        var rock = whole.Clip(p => MathF.Min(Sheltered(p + origin), Apart(p + origin)));
        // From inside, the wide cut would show the sky wherever the wall is missing: there the tunnel is closed up to its mouth.
        var screen = cavity is Tunnel ? whole.Clip(p => MathF.Min(-Sheltered(p + origin), Apart(p + origin))) : new();

        float Sheltered(Vector3 m)
        {
            float f = float.MaxValue;
            if (gated && cavity is Cave { Wall: var (wall, inward) } && Vector2.Dot(new Vector2(m.X, m.Z) - wall, inward) is var along && along < Fused.Front) return along - Fused.Front;
            if (cavity.NearMouth(m))
            {
                // Goes a little past the surface, so no gap is left between the cut terrain and the rock; the floor goes further,
                // because the game's mask also cuts what is right below it.
                float high = Height(m.X, m.Z), low = high;
                foreach (var l in Sides)
                {
                    float h = Height(m.X + l.X, m.Z + l.Y);
                    (high, low) = (MathF.Max(high, h), MathF.Min(low, h));
                }
                float pastRoofStart = float.NegativeInfinity;
                if (cavity is Tunnel t)
                {
                    float x = t.Plan.ToShape(m.X, m.Z).X;
                    // On a steep wall the drawn terrain strays further; an unfinished end runs almost flush with it.
                    high += 0.5f * (high - low) + (t.End < t.Plan.Shape.End && x > t.End - 36 ? 8 : 0);
                    pastRoofStart = x - roofStart;
                    if (pastRoofStart < 0 && t.Entrance is not null) return m.Y < cavity.FloorAt(m.X, m.Z) + 0.5f ? MathF.Min(MathF.Min(Beyond(t, m.X, m.Z, -2), x - foot + 5), high - m.Y + 12) : MathF.Min(x - foot + 1, high - m.Y + 1);
                }
                // The drawn ramp goes past the mouth; there the rock closes the sides, up to the height the ground used to have.
                if (cavity is Cave) high = MathF.Max(high, Original(m.X, m.Z));
                f = MathF.Max(high - m.Y + (m.Y < cavity.FloorAt(m.X, m.Z) + 0.5f ? 12 : 1), pastRoofStart);
            }
            return f;
        }

        // In front of the hill the ground goes on up to the foot of the slope, at the height people walk on, so the entrance has no edge of its own.
        // The cut begins a little before that foot: a cliff rises more than its own height within a single step of the mask, and its bottom stayed uncut.
        // The floor goes further than the cut, and neither goes where the ground lies under them.
        float Beyond(Tunnel t, float x, float z, float step)
        {
            float high = Height(x, z);
            if (step < -1.5f) foreach (var l in Sides) high = MathF.Max(high, Height(x + l.X, z + l.Y));
            return Math.Clamp(high - t.FloorAt(x, z) - step, -6, 6);
        }

        // Tunnels share a mesh grid. Where a tunnel meets a cave's coarser grid, each keeps more of its wall inside the other
        // so that the two independently cut surfaces overlap even where a cave triangle strays from its field.
        // The floor of a tunnel goes on a little under that of the cave, whose edge is uneven.
        float Apart(Vector3 m) => neighbors.Where(v => cavity is not Tunnel || v is not Tunnel)
            .Select(v => (cavity is Tunnel != v is Tunnel ? v == host && host is { Kind: not CaveKind.Town } && m.Y < Level(host, m.X, m.Z) + 1.5f ? 20 : 4 : 2) - v.Field(OffTheGround(v, m))).DefaultIfEmpty(float.MaxValue).Min();

        // The ground of a cave counts as its edge too: without this the foot of the walls of what is dug from it would stand on it as a low rim.
        Vector3 OffTheGround(ICavity other, Vector3 m) => ((cavity as Cave ?? other as Cave) is { Kind: CaveKind.Town } || (cavity as Tunnel ?? other as Tunnel) is { Throat: not null }) && (cavity is Tunnel || m.Y > Level(cavity, m.X, m.Z) + (cavity is Cave { Kind: CaveKind.Town } ? 0.3f : 3))
            && Level(other, m.X, m.Z) + 8 is var over && m.Y < over ? m with { Y = over } : m;

        string name = $"{id}-{Interlocked.Increment(ref _made)}"; // two drawings can share files, but not what the game knows them by
        var meshes = new List<(string File, Vector3? Tint)>();
        // One base, one stone: that of the cave it comes out of, or that of the entrance.
        var holder = cavity is Cave ? cavity : group.FirstOrDefault(v => v is Cave) ?? group.FirstOrDefault(v => v.Entrance is not null) ?? cavity;
        var biome = BiomeAt(holder.Origin.X, holder.Origin.Z);
        string bare = Material(biome), cliff = $"{bare}|coat|{Broken}|0.5";
        var mood = cavity is Cave self ? MoodOf(self) : null;
        // In the large walls of a town one stone alone repeats itself too plainly: another breaks it up.
        bool quarry = mood is null || cavity is Cave { Kind: CaveKind.Town } && mood.Covers is Mood.Cover.None or Mood.Cover.Lichen;
        if (mood is not null)
        {
            string coat = mood.Coat.Length > 0 ? mood.Coat : Material(biome, TerrainLayer.Base)[Prefix.Length..];
            if (quarry) coat = Broken;
            cliff = $"{bare}|coat|{coat}|{(0.5f + 2 * mood.Wet).ToString(CultureInfo.InvariantCulture)}";
        }
        var glows = new List<Vector3>();
        var falls = new List<ModMesh>();
        var mouth = holder is Cave natural ? natural.Mouth : holder.Entrance?.Point ?? new(holder.Origin.X, holder.Origin.Z);
        var colour = ToneAt(mouth.X, mouth.Y);
        var rockTint = CliffTint(biome, colour);
        var exterior = cavity is Cave ? Tones(colour ?? new(0.7f), biome) : default;
        // Under people's feet: slabs with gravel between them, where the place has no sand, ash or moss of its own over them.
        bool paved = mood is null || cavity is Cave { Kind: CaveKind.Town } || mood.Covers is Mood.Cover.None or Mood.Cover.Lichen;
        string slabs = $"{Slabs}|coat|{bare[Prefix.Length..]}|0.4";
        foreach (var piece in cavity is Cave { Colossal: not null } ? rock.Split(900) : [rock])
        {
            var (flat, rest) = paved ? piece.Ground(SlabTile, origin) : (new(), piece);
            // Moss and what hangs with it goes on over the roof; elsewhere that is another stone, cracked all over.
            var (roof, walls) = mood is { Covers: Mood.Cover.Moss } ? (new(), rest) : rest.Overhead();
            Save(walls, cliff, true);
            if (!roof.Empty) meshes.Add((Store(roof, $"{Prefix}{Broken}|coat|{bare[Prefix.Length..]}|{(0.4f + (mood?.Wet ?? 0)).ToString(CultureInfo.InvariantCulture)}", paint: (p, n) =>
                Paint(p + origin, n, true) with { W = Mood.Step(0.34f, 0.7f, -n.Y) * (1 - 0.6f * Mood.Step(0.55f, 0.72f, Mood.Noise((p + origin) / 44))) }), rockTint));
            if (!flat.Empty) meshes.Add((Store(flat, slabs, paint: (p, n) => Paint(p + origin, n, true, true)), rockTint));
        }
        if (cavity is Tunnel { Plan.Shape.IsStairs: true } stairs) Save(Levels.Treads(stairs), cliff, true);
        if (cavity is Cave cave)
        {
            foreach (var (mesh, material, inside) in Decorations.From(cave, Height, Halls.Install!.DataDirectory, cliff, (m, radius) => neighbors.Any(v => v is Tunnel && v.Field(m) > -radius), Fused.Taken(cave), mood!, Decorations.Of(cave), glows))
                Save(mesh, material.StartsWith(Prefix, StringComparison.Ordinal) ? material : Prefix + material, inside);
            if (Springs.Of(cave, mood!) is { } spring && !neighbors.Any(v => v is Tunnel && v.Field(spring.Foot + new Vector3(0, 8, 0)) > -spring.Reach))
                foreach (var (water, at) in Springs.Water(spring))
                {
                    string file = Store(water, Prefix + (falls.Count < 2 ? Springs.Falling : Springs.Foaming), paint: (p, n) => new Vector4(0.62f, 0.66f, 0.68f, 1));
                    falls.Add(new(file, Matrix4x4.CreateTranslation(at)));
                }
        }
        string holeFile = Store(cavity is Tunnel dug ? dug.Mask(Height, (x, z) => dug.Entrance is null || dug.Plan.ToShape(x, z).X >= roofStart ? float.MaxValue : MathF.Min(Beyond(dug, x, z, -1.2f), dug.Plan.ToShape(x, z).X - foot + 3)) : cavity.Mask(), ""), insideFile = Store(cavity.MaskFromInside(group), "");

        float a = cavity.Reach;
        Vector2 o = new(origin.X, origin.Z);
        var place = Matrix4x4.CreateTranslation(origin);
        var parts = meshes.GroupBy(m => m.Tint)
            .Select((g, i) => ($"{name}-{i}", g.Key, g.Select(m => new ModMesh(m.File, place)).ToArray()));
        string? screenFile = screen.Empty ? null : Store(screen, bare);
        (string Key, Vector3? Tint, ModMesh[] Shown, ModMesh[] Hidden)? screenPart = screenFile is null
            ? null
            : ($"{name}-screen", rockTint, [new ModMesh(screenFile, place)], [new ModMesh(screenFile, place * Matrix4x4.CreateTranslation(0, -5000, 0))]);
        return new([.. parts], [.. meshes.Select(m => m.File), .. falls.Select(f => f.Mesh), holeFile, insideFile, .. screenFile is null ? Array.Empty<string>() : [screenFile]], Volume(holeFile), Volume(insideFile),
            screenPart) { Glows = [.. glows], Falls = [.. falls] };

        void Save(Mesh mesh, string material, bool inside)
        {
            if (mesh.Empty) return;
            bool stone = material == cliff;
            string suffix = inside ? ".mesh" : stone ? OutsideStone : OpenSky;
            Vector3? tint = inside ? (stone ? rockTint : null) : (stone ? exterior.Stone : exterior.Decoration);
            var dim = material.EndsWith("|glow", StringComparison.Ordinal) ? new Vector4(0.1f, 0.36f, 0.33f, 1) : material.EndsWith("|water", StringComparison.Ordinal) ? new(0.2f, 0.25f, 0.26f, 1) : Vector4.One;
            var coarse = Coarse();
            meshes.Add((Store(mesh, material, suffix, !inside ? stone && mood is not null ? (p, n) => Outer(p + origin, n) : null : stone ? (p, n) => Paint(p + origin, n, true) : dim == Vector4.One ? coarse : (p, n) => dim), tint));
        }

        // Plants and bones have many tiny faces close together: they share the light of the spot they stand on.
        Func<Vector3, Vector3, Vector4> Coarse()
        {
            var spots = new ConcurrentDictionary<(int, int, int), Vector4>();
            return (p, _) => spots.GetOrAdd(((int)MathF.Floor(p.X / 7), (int)MathF.Floor(p.Y / 7), (int)MathF.Floor(p.Z / 7)), k =>
                Paint(new Vector3(k.Item1 + 0.5f, k.Item2 + 0.5f, k.Item3 + 0.5f) * 7 + origin, Vector3.UnitY, false));
        }

        // Around the mouth the hill takes on some of what is inside, and gives way to bare stone further off.
        Vector4 Outer(Vector3 p, Vector3 n)
        {
            float far = Vector2.Distance(new(p.X, p.Z), ((Cave)cavity).Wall.Point), grown = mood!.Grown(p, n, MathF.Max(0, p.Y - Height(p.X, p.Z)), far) * (1 - Mood.Step(70, 210, far));
            // Sand and ash lie on ledges only, and in the sun they need no help to look bright.
            bool loose = mood.Covers is Mood.Cover.Drift or Mood.Cover.Dust;
            if (loose) grown *= Mood.Step(0.6f, 0.9f, n.Y);
            var undo = (loose ? 0.62f : 1) * Vector3.Min(Vector3.One / Vector3.Max(exterior.Stone, new(0.3f)), new Vector3(1.6f));
            float lip = 1 - 0.3f * Darkness * (1 - Mood.Step(0, 70, far));
            return new(lip * Vector3.Lerp(Vector3.One, undo * mood.CoatTone, grown), 1 - grown);
        }

        /// How much light gets to a point of the rock, and what grew or settled on it.
        Vector4 Paint(Vector3 p, Vector3 n, bool rock, bool underfoot = false)
        {
            float light = 1, far = float.MaxValue, natural = 0, open = 0;
            float darkness = cavity is Cave { Kind: CaveKind.Town } ? Darkness * 0.45f : Darkness;
            foreach (var v in group)
            {
                if (v.Entrance is { } e) far = MathF.Min(far, Vector2.Distance(new(p.X, p.Z), e.Point));
                if (v is not Cave cave) continue;
                far = MathF.Min(far, Vector2.Distance(new(p.X, p.Z), cave.Mouth));
                natural = MathF.Max(natural, Mood.Step(-45, 0, cave.Field(p)));
            }
            if (darkness > 0)
            {
                // Corners: how much of the way out from the wall is still empty, at three distances.
                Span<float> reach = [7, 20, 48];
                Span<float> weight = [0.34f, 0.36f, 0.3f];
                for (int i = 0; i < 3; i++)
                {
                    var q = p + n * reach[i];
                    float room = -1000;
                    foreach (var v in group)
                        if (Vector3.DistanceSquared(v.Origin, q) < (v.Reach + 60) * (v.Reach + 60) + 90000) room = MathF.Max(room, v.Inside(q));
                    open += weight[i] * Math.Clamp(room / (0.75f * reach[i]), 0, 1);
                }
                float corner = 0.4f + 0.6f * open, crack = 0.86f + 0.14f * Mood.Noise(p / 9);
                float day = MathF.Exp(-MathF.Max(0, far - 90) * (mood?.Gloom ?? 1) / 330);
                light = Math.Clamp(1 + darkness * (corner * crack * (1 - natural * 0.36f * (1 - day)) - 1), 0.12f, 1);
            }
            var tone = new Vector3(light);
            if (underfoot)
            {
                // The rock comes through where it gets steep, and here and there.
                float bed = Mood.Step(0.77f, 0.92f, n.Y) * (1 - Mood.Step(1.5f, 6, p.Y - Level(cavity, p.X, p.Z))) * (1 - 0.55f * Mood.Step(0.6f, 0.75f, Mood.Noise(p / 38)));
                var own = rockTint is { } r ? Vector3.Min(Vector3.One / Vector3.Max(r, new(0.3f)), new Vector3(1.6f)) : Vector3.One;
                return new(tone * Vector3.Lerp((mood?.Tone ?? Vector3.One) * Layers(p, n, mood?.Wet ?? 0.2f) * 0.9f, (host is { Kind: CaveKind.Town } ? 0.62f : 0.8f) * Vector3.Lerp(Vector3.One, own, 0.6f), bed), bed);
            }
            // The foot of the wall is in the same shade, and of the same stone, as the edge of the floor.
            float foot = 1 - Mood.Step(2, 20, p.Y - Level(cavity, p.X, p.Z));
            if (rock) tone *= Layers(p, n, mood?.Wet ?? 0.2f) * (1 - 0.35f * foot);
            if (rock && quarry) return new(tone * (mood?.Tone ?? Vector3.One), 1 - 0.85f * (1 - foot) * Mood.Step(0.44f, 0.6f, 0.65f * Mood.Noise(p / 85) + 0.35f * Mood.Noise(p / 24)));
            if (mood is null) return new(tone, 1);
            float above = p.Y - cavity.FloorAt(p.X, p.Z);
            if (!rock) return new(tone * (0.6f + 0.4f * Mood.Step(-1, 9, above)), 1);
            float grown = cavity is Cave { IndoorTown: true } town && town.Inward(p.X, p.Z) >= town.Setback + 52
                && mood.Covers is Mood.Cover.Drift or Mood.Cover.Dust ? 0
                : mood.Grown(p, n, above, MathF.Max(0, far - Vector2.Distance(((Cave)cavity).Wall.Point, ((Cave)cavity).Mouth)));
            // A dug tunnel is bare rock: what grows here thins out before it.
            float dug = 0;
            foreach (var v in group) if (v is Tunnel) dug = MathF.Max(dug, Mood.Step(-45, -3, v.Field(p)));
            grown *= 1 - dug;
            // The rock's own tint is for the rock: what covers it keeps its colour.
            var undo = rockTint is { } t ? Vector3.Min(Vector3.One / Vector3.Max(t, new(0.3f)), new Vector3(1.6f)) : Vector3.One;
            return new(tone * Vector3.Lerp(Vector3.Lerp(mood.Tone, Vector3.One, dug), undo * mood.CoatTone, grown), 1 - grown);
        }

        InteriorVolume Volume(string mask) =>
            new("excavation/" + id, [o + new Vector2(-a, -a), o + new Vector2(a, -a), o + new Vector2(a, a), o + new Vector2(-a, a)], cavity.Heights.Min, cavity.Heights.Max)
            {
                MaskMeshes = [mask], Node = Matrix4x4.CreateTranslation(origin),
            };
    }

    /// The ground of a colossal hall also under and behind its walls, where that of the cave is about its passages.
    static float Level(ICavity cavity, float x, float z) => (cavity as Cave)?.Colossal is { } hall && hall.Outline(new(x, z)) > -110 ? hall.Ground(new(x, z)) : cavity.FloorAt(x, z);

    /// How far the rock stands out from the smooth shape of the space, in units; "size" makes it coarser in a hall.
    static float Carved(Vector3 p, Vector3 n, float size)
    {
        float roof = Mood.Step(0.3f, 0.8f, -n.Y), carved = 0;
        if (roof < 1)
        {
            // Beds of rock, not quite level: each stands back towards its top, under the edge of the next one.
            float bed = (p.Y + 34 * size * Mood.Noise(p / (120 * size))) / (25 * size), up = bed - MathF.Floor(bed);
            float back = Mood.Step(0, 0.7f, up) - Mood.Step(0.72f, 1, up);
            carved -= (1 - roof) * size * (5 * back * (0.35f + 0.65f * Mood.Noise(p / (42 * size))) + 4.5f * Mood.Noise(p / (21 * size)));
        }
        if (roof > 0)
        {
            float block = 1 - MathF.Abs(2 * Mood.Noise(p / (34 * size)) - 1);
            carved += roof * size * (7 * block * block + 2.5f * Mood.Noise(p / (15 * size)));
        }
        return carved;
    }

    /// How high loose stones and hardened earth stand at a point of the ground, in units.
    static float Rubble(Vector3 p) => 1.1f * Mood.Noise(p / 17) + 0.5f * Mood.Noise(p / 7.3f) - 0.25f;

    /// The colours of the rock: beds of another shade, wide stains, and the dark trails of water coming down the walls.
    static Vector3 Layers(Vector3 p, Vector3 n, float wet)
    {
        float wall = 1 - Mood.Step(0.4f, 0.8f, MathF.Abs(n.Y)), level = p.Y + 30 * Mood.Noise(p / 130);
        float bed = 0.6f * Mood.Noise(new(0.5f, level / 19, 0.5f)) + 0.4f * Mood.Noise(new(7.5f, level / 7, 3.5f)), stain = Mood.Noise(p / 95);
        float trail = wall * Mood.Step(0.56f, 0.76f, Mood.Noise(new(p.X / 9, p.Y / 110, p.Z / 9))) * (0.35f + 0.65f * wet);
        var shade = Vector3.Lerp(new(0.84f, 0.92f, 1), new(1, 0.93f, 0.84f), Mood.Step(0.3f, 0.7f, stain));
        return (1.18f - 0.34f * Mood.Step(0.4f, 0.8f, -n.Y)) * shade * (1 - 0.3f * wall * Mood.Step(0.4f, 0.68f, bed)) * (1 - 0.42f * trail);
    }

    const string Broken = "Fractured_Rock_DIF.dds|Fractured_Rock_NML.dds"; // the stone of roofs
    const string Slabs = Prefix + "NewGround_DIF.dds|NewGround_NML.dds";
    const float SlabTile = 72; // units one copy of the picture covers: its slabs come out about as long as a stride

    static BiomeTerrain? BiomeAt(float x, float z)
    {
        _biomes ??= FoliageBiomeMap.Open(Halls.Install!);
        _textures ??= BiomeTerrain.ByIndex(_c.Data);
        return _textures.GetValueOrDefault(_biomes.At(x, z));
    }

    /// The cliff texture of the biome, the same the terrain uses on the wall.
    /// The color the walls have there.
    internal static Vector3? StoneTint(Vector3 at) => CliffTint(BiomeAt(at.X, at.Z), ToneAt(at.X, at.Z));

    /// The stone of the cliffs there, as on the walls of a cave.
    internal static string StoneAt(Vector3 at) => $"{Material(BiomeAt(at.X, at.Z))}|coat|{Broken}|0.5";

    static string Material(BiomeTerrain? biome, TerrainLayer layer = TerrainLayer.Cliff)
    {
        int cliff = (int)layer;
        if (biome?.Diffuse[cliff] is not { } color) return Prefix + "Cliffs01.dds|Cliffs01_n.dds";
        return $"{Prefix}{FileOnly(color)}|{FileOnly(biome.Normal[cliff] ?? "")}";

        static string FileOnly(string path) => Path.GetFileName(path.Replace('\\', '/'));
    }
}
