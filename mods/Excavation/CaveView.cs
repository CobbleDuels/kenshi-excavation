using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Ogre;
using Meitou.Data.Textures;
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
public static class CaveView
{
    const string Prefix = "excavation|", OpenSky = "-outside.mesh", OutsideStone = "-stone-outside.mesh";

    static readonly TerrainEditLayer Layer = new(); // the terrain patches, minus the tunnels
    static readonly FieldInfo? Edits = AccessTools.Field(typeof(TerrainHeightmap), "<Edits>k__BackingField");
    static bool _drawCavities;
    static readonly string Root = Path.Combine(Path.GetTempPath(), "excavation-mod"), Folder = Path.Combine(Root, Environment.ProcessId.ToString()); // one per running game
    static readonly FieldInfo? Host = Hooks.UniqueField(typeof(CameraSync), typeof(GameHost));
    const int LoadingFrames = 600; // at most
    static readonly Vector2[] Sides = [new(5, 0), new(-5, 0), new(0, 5), new(0, -5)];

    /// The cavity of a dig as drawn now, and the next one, which waits for its mesh to load so nothing flickers.
    sealed class Drawing
    {
        public Rendered? Current, Next;
        public int Wait;
        public string? Requested; // the signature of the last one requested
        public volatile Tuple<Vector3, Vector3>? Tones;
        public Task<Rendered>? Making;
    }

    /// What one cavity gets in one go: the meshes of each tone, the two masks and the files of all that.
    sealed record Rendered((string Key, Tone Tone, ModMesh[] Meshes)[] Parts, string[] Files, InteriorVolume Hole, InteriorVolume InsideMask);

    enum Tone { Inside, Stone, Decoration }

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
    static volatile ICavity[] _tunnels = [];
    static readonly InteriorVolume Interior = new("excavation", [], 0, 0);
    internal static volatile (FloorGeometry Floor, bool Hidden)[] Floors = [];

    public static void Install(ModContext c)
    {
        _c = c;
        Directory.CreateDirectory(Root);
        foreach (string stale in Directory.GetDirectories(Root))
            if (!int.TryParse(Path.GetFileName(stale), out int game) || game == Environment.ProcessId || !IsOpen(game))
                try { Directory.Delete(stale, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // left for next time
        Directory.CreateDirectory(Folder);

        if (Edits?.FieldType != typeof(TerrainEditLayer)
            || AccessTools.Field(typeof(TerrainStreamer), "_terrain")?.FieldType != typeof(TerrainRenderer)
            || AccessTools.Field(typeof(TerrainStreamer), "_map")?.FieldType != typeof(TerrainHeightmap)
            || AccessTools.Field(typeof(ModTerrain), "_host")?.FieldType != typeof(ModTerrainHost))
            c.Log("Disabled cavity rendering: a required terrain field is unavailable.");
        else _drawCavities = Hooks.Patch(c, typeof(TerrainStreamer), "FollowPatches", prefix: new(typeof(CaveView), nameof(SwapLayer)));
        if (!_drawCavities) return;
        Hooks.Patch(c, typeof(WorldObjectRenderer), "InteriorMasks", postfix: new(typeof(CaveView), nameof(CutHoles)));
        Hooks.Patch(c, typeof(InteriorMaskRenderer), "HoldsEye", prefix: new(typeof(CaveView), nameof(EyeInside)));
        Hooks.Patch(c, typeof(MaterialResolver), "Candidates", postfix: new(typeof(CaveView), nameof(ApplyTexture)));
        // Indoor light from the game itself, with no lamps beyond those the characters carry.
        Hooks.Patch(c, typeof(WorldObjectRenderer), "IndoorFurniture", postfix: new(typeof(CaveView), nameof(RockInside)));
        Hooks.Patch(c, typeof(WorldObjectRenderer), "InteriorAt", postfix: new(typeof(CaveView), nameof(CharacterInside)),
            parameters: [typeof(Vector3), typeof(WorldObjectRenderer.InteriorMemo).MakeByRefType()]);
        Hooks.Patch(c, typeof(WorldObjectRenderer), "AppearWeight", postfix: new(typeof(CaveView), nameof(NoFade)));
        Hooks.Patch(c, typeof(CharacterRenderer), "CollectLamps", postfix: new(typeof(CaveView), nameof(LightLanterns)));
        Hooks.Patch(c, "IkGround.Sample", () => AccessTools.GetDeclaredMethods(typeof(IkGround))
            .SingleOrDefault(m => m.Name == nameof(IkGround.Sample) && m.GetParameters().Length == 8), postfix: new(typeof(CaveView), nameof(FeetOnFloor)));
        Hooks.Patch(c, "PlayerInterface constructor", () => AccessTools.GetDeclaredConstructors(typeof(PlayerInterface), searchForStatic: false)
            .SingleOrDefault(), prefix: new(typeof(CaveView), nameof(PlayerGround)));
        Hooks.Patch(c, typeof(GameHost), "ActiveGround", postfix: new(typeof(CaveView), nameof(GameGround)));
        Hooks.Patch(c, typeof(WorldPicking), nameof(WorldPicking.GroundHit), prefix: new(typeof(CaveView), nameof(ClickGround)));
        Hooks.Patch(c, typeof(CameraRig), nameof(CameraRig.GroundAt), postfix: new(typeof(CaveView), nameof(CameraGround)),
            parameters: [typeof(float), typeof(float), typeof(float)]);
        if (Host is null) c.Log("Disabled CameraSync.SendView: game host field unavailable.");
        else Hooks.Patch(c, typeof(CameraSync), "SendView", prefix: new(typeof(CaveView), nameof(StopAtRock)));
        Hooks.Patch(c, typeof(StrategyCamera), "ZoomBy", prefix: new(typeof(CaveView), nameof(ZoomInside)));
        Hooks.Patch(c, typeof(StrategyCamera), "Pan", prefix: new(typeof(CaveView), nameof(BeforePan)),
            postfix: new(typeof(CaveView), nameof(StayInsideWalls)));
        Hooks.Patch(c, typeof(FreeCamera), "KeepAboveGround", prefix: new(typeof(CaveView), nameof(FlyInside)));
        // Plants sit on the drawn terrain, not at the bottom of the trench.
        Hooks.Patch(c, typeof(FoliageWorld), nameof(FoliageWorld.LoadGrouped), prefix: new(typeof(CaveView), nameof(PlantOnTop)));
        foreach (string m in (string[])["FollowTerrain", "StartLayouts"])
            Hooks.Patch(c, typeof(FoliageRenderer), m, transpiler: new(typeof(CaveView), nameof(ReadLayer)));
    }

    static bool IsOpen(int game)
    {
        try { using var p = Process.GetProcessById(game); return true; }
        catch (ArgumentException) { return false; }
    }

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
        __result.Clear();
        __result.Add(new SurfaceMaterial { Description = "dug rock", Diffuse = p[1], Normal = p[2],
            Alpha = p.Length > 3 ? AlphaSource.DiffuseAlpha : AlphaSource.None, AlphaThreshold = 0.5f });
    }

    static void RockInside(ObjectStreamer.Instance inst, ref bool __result) =>
        __result = __result || (inst.Placed.MeshPath.StartsWith(Folder, StringComparison.Ordinal) ? !inst.Placed.MeshPath.EndsWith(OpenSky, StringComparison.Ordinal)
            : _tunnels.Length > 0 && Covered(inst.Transform.Translation + new Vector3(0, 4, 0)));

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

    /// In the tunnel and under the rock: the entrance is open to the sky.
    static bool Covered(Vector3 p) => InTunnel(p) && p.Y < Height(p.X, p.Z);

    static bool InTunnel(Vector3 p)
    {
        foreach (var t in _tunnels)
            if (t.Inside(p) > 0) return true;
        return false;
    }

    /// Where pieces join, one narrows down to nothing in the middle of the other: the roomiest one counts, or the camera would meet a wall there.
    static ICavity? TunnelAt(Vector3 p)
    {
        ICavity? best = null;
        float room = 0;
        foreach (var t in _tunnels)
            if (t.Inside(p) is var inside && inside > room) (best, room) = (t, inside);
        return best;
    }

    static ICavity? Under(float x, float z)
    {
        ICavity? best = null;
        float room = float.NegativeInfinity;
        foreach (var t in _tunnels)
            if (t.InPlan(x, z) && t.Inside(new(x, t.FloorAt(x, z) + 4, z)) is var inside && inside > room) (best, room) = (t, inside);
        return best;
    }

    /// Is there rock at this point?
    internal static bool Rock(Vector3 p, float clearance = 0) => p.Y + clearance < Height(p.X, p.Z) && !InTunnel(p);

    static void FeetOnFloor(float x, float z, float refY, ref float height, ref Vector3 normal, ref bool __result)
    {
        if (FloorNear(x, z, refY, out var level, out var n) && (!__result || MathF.Abs(level - refY) < MathF.Abs(height - refY)))
        {
            (height, normal, __result) = (level, n, true);
            return;
        }
        if (__result || TunnelAt(new(x, refY + 3, z)) is not { } t) return;
        (height, normal, __result) = (t.FloorAt(x, z), t.FloorNormal(x, z), true);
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
        if (!_onTop && Under(x, z) is { } t) __result = t.FloorAt(x, z);
    }

    /// The last point aimed at is on the mountain, above a tunnel: there the ground is the one on top.
    static volatile bool _onTop;

    static void PlayerGround(ref Func<float, float, float> __1)
    {
        var drawn = __1;
        __1 = (x, z) => !_onTop && Under(x, z) is { } t ? t.FloorAt(x, z) : drawn(x, z);
    }

    /// The mouse ray stops at the first visible rock, counting the hole; in a tunnel the floor counts.
    static bool ClickGround(WorldPicking __instance, Vector3 origin, Vector3 direction, float maxDistance, ref Vector3? __result)
    {
        if ((_tunnels.Length == 0 && Floors.Length == 0) || __instance.GroundHidden) return true;
        __result = AimPoint(origin, direction, maxDistance);
        return false;
    }

    internal static Vector3? AimPoint(Vector3 origin, Vector3 direction, float maxDistance = 40000)
    {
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
            if (inside is Tunnel && Floors.Any(f => f.Floor.Lower.Below?.Opens(new(p.X, p.Z), f.Floor.Lower.Plan.Forward) == true
                && MathF.Abs(f.Floor.Origin.Y - inside.FloorAt(p.X, p.Z)) < 5))
                return deck ?? p with { Y = Height(p.X, p.Z) };
            return p with { Y = inside?.FloorAt(p.X, p.Z) ?? Height(p.X, p.Z) };
        }
        if (deck is not null) _onTop = true;
        return deck;
    }

    internal static ModMesh[] FloorMesh(FloorGeometry floor, NavBox[] boxes, string name)
    {
        if (boxes.Length == 0) return [];
        var mesh = new Mesh();
        foreach (var box in boxes)
        {
            var corners = box.Corners();
            var indices = NavBox.Indices;
            for (int i = 0; i < indices.Length; i += 3)
            {
                var a = corners[indices[i]] - floor.Origin;
                var b = corners[indices[i + 1]] - floor.Origin;
                var c = corners[indices[i + 2]] - floor.Origin;
                var normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
                var u = Vector3.Normalize(Vector3.Cross(normal, MathF.Abs(normal.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitY));
                var v = Vector3.Cross(normal, u);
                mesh.Triangle(Vertex(a), Vertex(b), Vertex(c));

                Mesh.Vertex Vertex(Vector3 p) => new(p, normal, u, new(Vector3.Dot(p, u) / 24, Vector3.Dot(p, v) / 24));
            }
        }
        string file = Path.Combine(Folder, $"{name}-{Interlocked.Increment(ref _made)}.mesh");
        mesh.Save(file, Material(floor.Origin.X, floor.Origin.Z));
        return [new(file, Matrix4x4.CreateTranslation(floor.Origin))];
    }

    internal static void RetireFloorMeshes(ModMesh[]? slab, ModMesh[]? ramp) =>
        Trash.Enqueue((Environment.TickCount64 + KeepFor, [.. (slab ?? []).Concat(ramp ?? []).Select(m => m.Mesh)]));

    static ICavity? CameraTunnel(StrategyCamera? c)
    {
        if (c is null) return null;
        var (x, z) = (c.PivotXz.X, c.PivotXz.Y);
        if (Under(x, z) is not { } t) return null;
        float floor = t.FloorAt(x, z);
        // Where pieces join, the highest ceiling of that level counts: the end of a small one is lower than the camera, which would come out over the mountain.
        return Height(x, z) > floor + 20
            && Array.Exists(_tunnels, v => v.InPlan(x, z) && MathF.Abs(v.FloorAt(x, z) - floor) < 10 && c._pivotY < v.Ceiling(x, z)) ? t : null;
    }

    /// Whoever is underground stays on the floor; whoever walks over the top stays on top.
    static void CameraGround(CameraRig __instance, float x, float z, float top, ref float __result)
    {
        if (__instance.Strategy is { } camera && FloorNear(x, z, camera._pivotY, out var level, out _))
        {
            __result = level;
            return;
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
        var game = (GameHost)Host!.GetValue(__instance)!;
        _fits = float.PositiveInfinity;
        if (_tunnels.Length == 0) return;
        var camera = game.Camera;
        if (game.Session.Camera.IsFree || CameraTunnel(game.Session.Camera.Strategy) is null || Under(camera.Target.X, camera.Target.Z) is not { } t) return;
        // The game has just lifted the camera over the mountain; here it looks at whoever is on the floor.
        var target = camera.Target with { Y = t.FloorAt(camera.Target.X, camera.Target.Z) + LookHeight };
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
            if (Under(p.X, p.Y) is not { } t) return terrain < __instance._pivotY + 12;
            float floor = t.FloorAt(p.X, p.Y);
            return terrain < floor + 12 || t.Inside(new(p.X, floor + 4, p.Y)) > 0;
        }
    }

    static IEnumerable<CodeInstruction> ReadLayer(IEnumerable<CodeInstruction> code) => code.MethodReplacer(
        AccessTools.PropertyGetter(typeof(TerrainEditLayer), nameof(TerrainEditLayer.Shared)), AccessTools.Method(typeof(CaveView), nameof(ViewLayer)));

    static TerrainEditLayer ViewLayer() => Layer;

    static void PlantOnTop(FoliageWorld __instance) => __instance.Terrain = Layer;

    #endregion

    static void Publish()
    {
        var game = TerrainEditLayer.Shared;
        var now = (game.Current, game.Maps, _digs, _caves);
        if (now == _seen) return;
        _seen = now;
        var patches = game.Current;
        foreach (var o in _digs)
            if (!o.Downward && !o.IsRamp)
            {
                patches = patches.Without(_c.Id + "/" + o.Id);
                // Coming out of a cave there is no mouth on the outside: the mountain above stays as it is.
                if (FromCave(new Tunnel(o.Plan, o.Floor, 0), _caves).Throat is null && o.Entrance() is { } entrance) patches = patches.With(entrance);
            }
        foreach (var cave in _caves)
        {
            string id = _c.Id + "/" + cave.Id;
            if (patches.Find(id) is { } trench) patches = patches.Without(id).With(cave.Entrance(trench));
        }
        Layer.Publish(patches);
        Layer.PublishMaps(game.Maps);
    }

    /// Height of the visible terrain.
    public static float Height(float x, float z)
    {
        if (_terrain is { } t) return t.HeightAt(x, z);
        if (!_drawCavities) return _c.Terrain.HeightAt(x, z);
        _map ??= TerrainHeightmap.Open(TerrainHeightmap.PathOf(_c.Terrain._host.Install!), Layer);
        return _map.HeightAt(x, z);
    }

    /// The terrain tints the cliff texture with the color map of that place; the stones outside match it.
    static Vector3 ToneAt(float x, float z)
    {
        const int side = TerrainMaps.OverlayTiles;
        float u = (x / (float)WorldLayout.WorldSize + 0.5f) * side, v = (z / (float)WorldLayout.WorldSize + 0.5f) * side;
        var leaf = (Math.Clamp((int)u, 0, side - 1), Math.Clamp((int)v, 0, side - 1));
        string file = TerrainMaps.OverlayTile(_c.Terrain._host.Install!, "colour", leaf.Item1, leaf.Item2);
        var map = File.Exists(file) ? TextureLoader.LoadImage(File.ReadAllBytes(file)) : null;
        if (map is null) return new(0.7f);
        int i = Math.Clamp((int)((u - leaf.Item1) * map.Width), 0, map.Width - 1), j = Math.Clamp((int)((v - leaf.Item2) * map.Height), 0, map.Height - 1);
        int p = (j * map.Width + i) * 4;
        var color = new Vector3(map.Pixels[p], map.Pixels[p + 1], map.Pixels[p + 2]) / 255;
        return color;
    }

    static readonly Dictionary<string, Vector3?> Averages = [];

    static Vector3? Average(string? entry)
    {
        if (entry is null) return null;
        if (Averages.TryGetValue(entry, out var finished)) return finished;
        string? file = Meitou.Data.Physics.CollisionPaths.Resolve(_c.Terrain._host.Install!, entry);
        if (file is null || !File.Exists(file)) return Averages[entry] = null;
        var smallest = TextureLoader.LoadFile(file).Levels[^1];
        var sum = Vector3.Zero;
        for (int p = 0; p < smallest.Pixels.Length; p += 4) sum += new Vector3(smallest.Pixels[p], smallest.Pixels[p + 1], smallest.Pixels[p + 2]);
        return Averages[entry] = sum / 255 / (smallest.Pixels.Length / 4);
    }

    /// The tone of the stone and that of the other decorations in the open: the stone sits between the cliff's color and the ground's, so the entrance does not stand out.
    static Tuple<Vector3, Vector3> Tones(Vector2 mouth, Vector3 origin)
    {
        var map = ToneAt(mouth.X, mouth.Y);
        if (!_textures!.TryGetValue(_biomes!.At(origin.X, origin.Z), out var b) || Average(b.Diffuse[(int)TerrainLayer.Cliff]) is not { } stone
            || Average(b.Diffuse[(int)TerrainLayer.Base]) is not { } ground) return new(map, map);
        var target = Vector3.Lerp(stone, ground, 0.5f) * 0.9f;
        var tone = Vector3.Clamp(target / Vector3.Max(stone, new(0.02f)), new(0.5f), new(2.2f)) * map;
        return new(tone, map);
    }

    const string Fog = "48446-Newwworld.mod", Flies = "55393-Newwworld.mod";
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
            foreach (var (s, radius) in rooms.Zip(c.Radii)) _c.KeepEffect(Fog, EffectAnchor.At(s + new Vector3(0, 6, 0)).Scaled(0.15f * radius / 80), 8);
            if (c.Kind is CaveKind.Den or CaveKind.Empty) _c.KeepEffect(Flies, EffectAnchor.At(rooms.MaxBy(s => Vector2.DistanceSquared(new(s.X, s.Z), c.Mouth)) + new Vector3(0, 10, 0)), 8);
        }
    }

    /// Terrain height before any digging.
    static float Original(float x, float z) => _c.Terrain.BaseHeightAt(x, z);

    /// Draws this frame's tunnels and caves.
    public static void Draw(DigView[] digs, Cave[] caves)
    {
        if (!_drawCavities) return;
        (_digs, _caves) = (digs, caves);
        Publish();
        (string Id, ICavity Cavity)[] openCavities = [.. digs.Where(o => o.Tunnel is not null).Select(o => (o.Id, (ICavity)FromCave(o.Tunnel!, caves))),
            .. caves.Where(c => Vector2.Distance(c.Mouth, new(_eye.X, _eye.Z)) < (Drawings.ContainsKey(c.Id) ? SeeUpTo + 600 : SeeUpTo)).OrderBy(c => Vector2.DistanceSquared(c.Mouth, new(_eye.X, _eye.Z))).Select(c => (c.Id, (ICavity)c))];
        foreach (string id in Drawings.Keys.Except(openCavities.Select(t => t.Id)).ToArray())
        {
            Drawings.Remove(id, out var outside);
            Discard(outside!.Current);
            Discard(outside.Next);
            outside.Making?.ContinueWith(t => Discard(t.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
        }
        CleanUp();
        Connect(openCavities);
        var holes = new List<(InteriorVolume, InteriorVolume, ICavity)>();
        foreach (var (id, cavity) in openCavities)
        {
            var (neighbors, group, signature) = _links[id];
            var floor = Floors.Select(f => f.Floor).FirstOrDefault(f => f.Lower.Below?.Parent == id);
            if (floor is not null) signature += "/floor-" + floor.Lower.Id;
            if (!Drawings.TryGetValue(id, out var d)) Drawings[id] = d = new();
            if (d.Next is null && d.Making is null && d.Requested != signature)
            {
                d.Requested = signature;
                _queue = d.Making = _queue.ContinueWith(_ => Make(id, cavity, neighbors, group, d, floor), TaskScheduler.Default);
            }
            if (d.Making is { IsCompleted: true } finished)
            {
                d.Making = null;
                if (finished.IsCompletedSuccessfully) (d.Next, d.Wait) = (finished.Result, LoadingFrames);
                else _c.Log($"could not build the rock of {id}: {finished.Exception?.InnerException?.Message}"); // the previous one stays until something changes there
            }
            if (d.Next is { } fresh && (--d.Wait <= 0 || d.Wait < LoadingFrames - 3 && IsLoaded(fresh.Files)))
            {
                Discard(d.Current);
                (d.Current, d.Next) = (fresh, null);
            }

            Show(d.Current, d);
            Show(d.Next, d);
            if (d.Current is { } current) holes.Add((current.Hole, current.InsideMask, cavity));
        }
        _holes = [.. holes];
        Air(caves);
        _tunnels = [.. openCavities.Select(t => t.Cavity)];

        static void Show(Rendered? rendered, Drawing d)
        {
            foreach (var (key, tone, meshes) in rendered?.Parts ?? [])
                _c.Meshes.Draw(key, meshes, tone switch { Tone.Stone => d.Tones?.Item1, Tone.Decoration => d.Tones?.Item2, _ => null });
        }
    }

    const int KeepFor = 60_000; // ms before deleting what left the scene: the game may still be reading it
    static readonly ConcurrentQueue<(long When, string[] Files)> Trash = [];

    static void Discard(Rendered? old)
    {
        if (old is not null) Trash.Enqueue((Environment.TickCount64 + KeepFor, old.Files));
    }

    /// Every bite redoes the rock, and a cave's takes more than 10 MB: without this an afternoon of digging would fill the disk.
    static void CleanUp()
    {
        while (Trash.TryPeek(out var old) && old.When < Environment.TickCount64 && Trash.TryDequeue(out old))
            foreach (string file in old.Files)
                try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // goes away with the folder
    }

    static (string Id, ICavity Cavity)[] _linked = [];
    static Dictionary<string, (ICavity[] Neighbors, ICavity[] Group, string Signature)> _links = [];

    /// For each cavity: who touches it and everything that can be reached from it inside, always in the same order. Only redone when something changes.
    static void Connect((string Id, ICavity Cavity)[] openCavities)
    {
        if (openCavities.SequenceEqual(_linked)) return;
        _linked = openCavities;
        _links = [];
        var touching = openCavities.ToDictionary(t => t.Id, t => openCavities.Where(v => v.Id != t.Id
            && Vector3.Distance(v.Cavity.Origin, t.Cavity.Origin) < v.Cavity.Reach + t.Cavity.Reach && Touches(t.Cavity, v.Cavity)).ToArray());
        var opening = openCavities.ToDictionary(t => t.Id, t => touching[t.Id].Where(v => Touches(t.Cavity, v.Cavity, 0)).Select(v => v.Id).ToArray());
        foreach (var (id, cavity) in openCavities)
        {
            var reached = new List<string> { id };
            for (int i = 0; i < reached.Count; i++) reached.AddRange(opening[reached[i]].Except(reached).ToArray());
            var group = openCavities.Where(t => reached.Contains(t.Id)).OrderBy(t => t.Cavity is Cave ? 1 : 0).ThenBy(t => t.Id, StringComparer.Ordinal).ToArray();
            _links[id] = ([.. touching[id].Select(t => t.Cavity)], [.. group.Select(t => t.Cavity)],
                string.Join(',', touching[id].Select(t => t.Cavity.Signature).Prepend(cavity.Signature).Append(string.Join('+', group.Select(t => t.Id)))));
        }
    }

    static readonly Dictionary<(Plan, float), float?> Throats = [];
    static Cave[] _throatsOf = [];

    /// A piece dug into a cave wall starts at the foot of the wall, a little past what is seen of it: it moves back so the two spaces meet.
    static Tunnel FromCave(Tunnel t, Cave[] caves)
    {
        if (t.Plan.Link > 0) return t;
        lock (Throats)
        {
            if (!caves.SequenceEqual(_throatsOf))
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

    static MovingMeshes? _loose;

    /// Are the meshes already on the graphics card?
    static bool IsLoaded(string[] files) => _loose is { } loose
        && loose._slots.Values.SelectMany(s => s.Instances).Where(i => files.Contains(i.Placed.MeshPath)).All(i => i.Gpu is not null);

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

    /// The game fades in what it loads; replaced rock has to be whole in the same frame.
    static void NoFade(WorldObjectRenderer __instance, ObjectStreamer.Instance inst, ref float __result)
    {
        _loose = __instance.Moving;
        if (inst.Placed.MeshPath.StartsWith(Folder, StringComparison.Ordinal)) __result = 1;
    }

    static Rendered Make(string id, ICavity cavity, ICavity[] neighbors, ICavity[] group, Drawing drawing, FloorGeometry? floor)
    {
        var origin = cavity.Origin;
        // The rock only exists underground, and does not cross another tunnel.
        var rock = cavity.Rock(neighbors).Clip(p =>
        {
            var m = p + origin;
            float f = float.MaxValue;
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
                // On a steep wall the drawn terrain strays further; and the end of an unfinished tunnel runs almost flush with it.
                if (cavity is Tunnel t) high += 0.5f * (high - low) + (t.End < t.Plan.Shape.End && t.Plan.ToShape(m.X, m.Z).X > t.End - 36 ? 8 : 0);
                // The drawn ramp goes past the mouth; there the rock closes the sides, up to the height the ground used to have.
                if (cavity is Cave) high = MathF.Max(high, Original(m.X, m.Z));
                f = high - m.Y + (m.Y < cavity.FloorAt(m.X, m.Z) + 0.5f ? 12 : 1);
            }
            // Between tunnels the rock already comes out shared; with caves, each one loses what falls well inside the other.
            foreach (var v in neighbors)
                if (cavity is not Tunnel || v is not Tunnel) f = MathF.Min(f, 2 - v.Field(m));
            if (floor is not null && floor.Lower.IsOpenAt(new(m.X, m.Z)))
                f = MathF.Min(f, MathF.Abs(m.Y - floor.Origin.Y) - 5);
            return f;
        });

        string name = $"{id}-{Interlocked.Increment(ref _made)}";
        string holeFile = Path.Combine(Folder, $"excavation-{name}-hole.mesh"),
            insideFile = Path.Combine(Folder, $"excavation-{name}-inside.mesh");
        var meshes = new List<string>();
        // One base, one stone: that of the cave it comes out of, or that of the entrance.
        var holder = cavity is Cave ? cavity : group.FirstOrDefault(v => v is Cave) ?? group.FirstOrDefault(v => v.Entrance is not null) ?? cavity;
        string cliff = Material(holder.Origin.X, holder.Origin.Z);
        Save(rock, cliff, true);
        if (cavity is Cave cave)
        {
            drawing.Tones ??= Tones(cave.Mouth, origin);
            foreach (var (mesh, material, inside) in Decorations.From(cave, Height, _c.Terrain._host.Install!.DataDirectory, cliff, (m, radius) => neighbors.Any(v => v is Tunnel && v.Field(m) > -radius)))
                Save(mesh, material.StartsWith(Prefix, StringComparison.Ordinal) ? material : Prefix + material, inside);
        }
        cavity.Mask().Save(holeFile, "");
        cavity.MaskFromInside(group).Save(insideFile, "");

        float a = cavity.Reach;
        Vector2 o = new(origin.X, origin.Z);
        var place = Matrix4x4.CreateTranslation(origin);
        var parts = meshes.GroupBy(m => !m.EndsWith(OpenSky, StringComparison.Ordinal) ? Tone.Inside : m.EndsWith(OutsideStone, StringComparison.Ordinal) ? Tone.Stone : Tone.Decoration)
            .Select(g => (Path.GetFileName(g.First()), g.Key, g.Select(m => new ModMesh(m, place)).ToArray()));
        return new([.. parts], [.. meshes, holeFile, insideFile], Volume(holeFile), Volume(insideFile));

        void Save(Mesh mesh, string material, bool inside)
        {
            if (mesh.Empty) return;
            meshes.Add(Path.Combine(Folder, $"excavation-{name}-{meshes.Count}{(inside ? ".mesh" : material == cliff ? OutsideStone : OpenSky)}"));
            mesh.Save(meshes[^1], material);
        }

        InteriorVolume Volume(string mask) =>
            new("excavation/" + id, [o + new Vector2(-a, -a), o + new Vector2(a, -a), o + new Vector2(a, a), o + new Vector2(-a, a)], cavity.Heights.Min, cavity.Heights.Max)
            {
                MaskMeshes = [mask], Node = Matrix4x4.CreateTranslation(origin),
            };
    }

    /// The cliff texture of the biome, the same the terrain uses on the wall.
    static string Material(float x, float z)
    {
        _biomes ??= FoliageBiomeMap.Open(_c.Terrain._host.Install!);
        _textures ??= BiomeTerrain.ByIndex(_c.Data);
        const int cliff = 2;
        if (!_textures.TryGetValue(_biomes.At(x, z), out var b) || b.Diffuse[cliff] is not { } color) return Prefix + "Cliffs01.dds|Cliffs01_n.dds";
        return $"{Prefix}{FileOnly(color)}|{FileOnly(b.Normal[cliff] ?? "")}";

        static string FileOnly(string path) => Path.GetFileName(path.Replace('\\', '/'));
    }
}
