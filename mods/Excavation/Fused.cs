using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Game.Building;
using Meitou.Game.Rendering.Objects;
using Meitou.Simulation.Navigation;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ground;

namespace Excavation;

/// A building set into a mountainside: a tower half in the rock, a gate at the mouth of a cave. It stands level on its lowest side and the mountain gives way
/// only where the building is, so the rock hugs its walls. The mark of it is its piece of terrain, which the game saves and sends; it goes when the building does.
sealed class Fused
{
    internal const string Prefix = "fused-", WayPrefix = "approach-";
    const float Worth = 40; // less rise than this the game's own rules take care of
    const float Steepest = 420, Skin = 3; // the rock reaches this far into the walls
    internal const string TooSteep = "The mountain is too steep here for this building", InTheWay = "There is a cave or a dig under here at another height",
        Drops = "The ground falls away too much in front of the mouth";

    public required string Id { get; init; }
    public required Vector2[] Hull { get; init; }
    public required float Floor { get; init; }
    public required float Top { get; init; }

    public Vector2 Center => new(Hull.Average(p => p.X), Hull.Average(p => p.Y));

    /// How far from the edge of the building, positive inside.
    float Depth(float x, float z) => Depth(Hull, new(x, z));

    static float Depth(Vector2[] hull, Vector2 p)
    {
        float turn = 0, least = float.MaxValue;
        for (int i = 0; i < hull.Length; i++)
        {
            Vector2 a = hull[i], b = hull[(i + 1) % hull.Length];
            turn += a.X * b.Y - a.Y * b.X;
        }
        for (int i = 0; i < hull.Length; i++)
        {
            Vector2 a = hull[i], along = hull[(i + 1) % hull.Length] - a;
            if (along.LengthSquared() < 1e-3f) continue;
            along = Vector2.Normalize(along);
            least = MathF.Min(least, (along.X * (p.Y - a.Y) - along.Y * (p.X - a.X)) * MathF.Sign(turn));
        }
        return least;
    }

    internal static bool InPlan(Vector2[] hull, Vector2 p) => hull.Length > 2 && Depth(hull, p) > 0;
    internal bool InPlan(float x, float z, float margin = 0) => Depth(x, z) > -margin;
    internal bool Holds(Vector3 p) => p.Y > Floor - 2 && p.Y < Top && InPlan(p.X, p.Z, -Skin);

    /// The buildings that may be set into the rock: houses, and gates.
    static BuildingFootprint? SizeOf(BuildingBuildData b, string record) => b.IsWallGate ? Halls.Measure(record) : Halls.SizeOf(record);

    /// null when the ground there needs nothing; a reason when it can't be done.
    static (Fused? Fits, string? Reason) Find(string id, BuildingFootprint footprint, Vector2 at, float? height, Quaternion rotation, Func<float, float, float> ground, Func<float, float, float> mountain, bool mouth = false)
    {
        var hull = footprint.Place(new(at.X, 0, at.Y), rotation);
        if (hull.Length < 3) return default;
        float low = float.MaxValue, high = float.MinValue;
        foreach (var p in Points(hull, 0))
        {
            float y = ground(p.X, p.Y);
            (low, high) = (MathF.Min(low, y), MathF.Max(high, y));
        }
        float floor = height ?? WorldLayout.RawToHeight(WorldLayout.HeightToRaw(low));
        if (high - floor < Worth) return default;
        // Some side of it has to be in the open; under the rock it is a hall that opens.
        if (!mouth && !hull.Any(p => mountain(p.X, p.Y) < floor + 30)) return default;
        return high - floor > Steepest ? (null, TooSteep) : (new() { Id = id, Hull = hull, Floor = floor, Top = floor + MathF.Max(footprint.YMax, 30) + 4 }, null);
    }

    /// A net over the plan of the building, half a terrain sample apart, edges included.
    static IEnumerable<Vector2> Points(Vector2[] hull, float margin)
    {
        const float step = WorldLayout.SampleSpacing / 2f;
        foreach (var p in hull) yield return p;
        for (float z = hull.Min(p => p.Y); z <= hull.Max(p => p.Y); z += step)
            for (float x = hull.Min(p => p.X); x <= hull.Max(p => p.X); x += step)
                if (Depth(hull, new(x, z)) > margin) yield return new(x, z);
    }

    #region In the simulation

    /// The piece of terrain that goes down to the building's floor; null when there is nothing to take out.
    static TerrainPatch? Cut(Fused f, Func<int, int, int, int, ushort[]> read)
    {
        var (c0, r0) = WorldLayout.ToSample(f.Hull.Min(p => p.X), f.Hull.Min(p => p.Y));
        var (c1, r1) = WorldLayout.ToSample(f.Hull.Max(p => p.X), f.Hull.Max(p => p.Y));
        int column = (int)Math.Floor(c0), row = (int)Math.Floor(r0), columns = (int)Math.Ceiling(c1) - column + 1, rows = (int)Math.Ceiling(r1) - row + 1;
        var samples = read(column, row, columns, rows);
        var changed = new bool[samples.Length];
        ushort floor = WorldLayout.HeightToRaw(f.Floor);
        for (int n = 0; n < samples.Length; n++)
        {
            var (x, z) = WorldLayout.FromSample(column + n % columns, row + n / columns);
            if (samples[n] > floor && f.InPlan((float)x, (float)z)) (samples[n], changed[n]) = (floor, true);
        }
        return Array.Exists(changed, c => c) ? new TerrainPatch(Prefix + f.Id, column, row, columns, rows, samples, changed) : null;
    }

    internal static TerrainPatch? For(World world, Meitou.Simulation.Construction.BuildSite b, Cave[] caves, Func<int, int, int, int, ushort[]> read, Func<float, float, float> mountain) =>
        Halls.BuildData(b.Record) is { } data && SizeOf(data, b.Record) is { } size
            && Find(b.Id, size, new(b.Position.X, b.Position.Z), b.Position.Y, b.Rotation, world.Walkability.TerrainHeight, mountain,
                data.IsWallGate && Array.Exists(caves, c => Across(size.Place(b.Position, b.Rotation), c.Wall))).Fits is { } fits ? Cut(fits, read) : null;

    const float WayHalf = 52, WaySlope = 0.5f, WaySides = 1.6f, Longest = 420;

    internal static bool Across(Vector2[] hull, (Vector2 Point, Vector2 Forward) mouth) => InPlan(hull, mouth.Point + mouth.Forward * Sunk);

    /// The cut that leads down to a gate at the mouth of a natural cave, from where the ground outside is as low as the gate or the slope reaches it.
    internal static TerrainPatch? Way(Meitou.Simulation.Construction.BuildSite b, Cave[] caves, Func<int, int, int, int, ushort[]> read)
    {
        if (Halls.BuildData(b.Record) is not { IsWallGate: true } || Halls.Measure(b.Record) is not { } size) return null;
        var hull = size.Place(b.Position, b.Rotation);
        if (Array.Find(caves, c => Across(hull, c.Wall)) is not { } cave) return null;
        Vector2 start = cave.Wall.Point, outward = -cave.Forward, side = new(-outward.Y, outward.X);
        while (InPlan(hull, start)) start += outward * 3;
        Vector2[] corners = [start + side * 100, start - side * 100, start + side * 100 + outward * Longest, start - side * 100 + outward * Longest];
        var (c0, r0) = WorldLayout.ToSample(corners.Min(p => p.X), corners.Min(p => p.Y));
        var (c1, r1) = WorldLayout.ToSample(corners.Max(p => p.X), corners.Max(p => p.Y));
        int column = (int)Math.Floor(c0), row = (int)Math.Floor(r0), columns = (int)Math.Ceiling(c1) - column + 1, rows = (int)Math.Ceiling(r1) - row + 1;
        var samples = read(column, row, columns, rows);
        var changed = new bool[samples.Length];
        for (int n = 0; n < samples.Length; n++)
        {
            var (x, z) = WorldLayout.FromSample(column + n % columns, row + n / columns);
            var p = new Vector2((float)x, (float)z) - start;
            float along = Vector2.Dot(p, outward), aside = MathF.Abs(Vector2.Dot(p, side));
            if (along is < -20 or > Longest) continue;
            float height = b.Position.Y + MathF.Max(0, along) * WaySlope + MathF.Max(0, aside - WayHalf) * WaySides;
            ushort raw = WorldLayout.HeightToRaw(height);
            if (samples[n] > raw) (samples[n], changed[n]) = (raw, true);
        }
        return Array.Exists(changed, c => c) ? new TerrainPatch(WayPrefix + b.Id, column, row, columns, rows, samples, changed) : null;
    }

    #endregion

    #region While placing

    const float Sunk = 12; // from the start of the rock to the middle of a gate

    /// Where a gate goes to stand across a mouth. Walls run along their own Z, so people walk through along X; the origin is at one end.
    internal static (Vector2 At, float Yaw) Across(BuildingFootprint size, Vector2 mouth, Vector2 forward, float yaw)
    {
        var (min, max) = size.Bounds;
        var now = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        // Of the two ways round, the one closer to how it is held.
        var wanted = now.X * forward.X + now.Z * forward.Y < 0 ? -forward : forward;
        yaw = -MathF.Atan2(wanted.Y, wanted.X);
        var middle = Vector3.Transform(new((min.X + max.X) / 2, 0, (min.Y + max.Y) / 2), Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        return (mouth + forward * Sunk - new Vector2(middle.X, middle.Z), yaw);
    }

    static (string Building, Vector2 At, float Yaw)? _asked;
    static long _askedAt, _until;
    static (Fused? Fits, string? Reason) _answer;

    /// What the mountain will open for the building in hand.
    internal static Fused? Opening => Environment.TickCount64 < _until ? _answer.Fits : null;

    internal static string? Ask(BuildingBuildData building, Vector2 at, float yaw)
    {
        long now = Environment.TickCount64;
        if (_asked != (building.Id, at, yaw) || now - _askedAt > 1000)
        {
            (_asked, _askedAt) = ((building.Id, at, yaw), now);
            _answer = SizeOf(building, building.Id) is { } size ? Look(size, at, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw), building.IsWallGate) : default;
        }
        _until = now + 400;
        return _answer.Reason;
    }

    static (Fused?, string?) Look(BuildingFootprint size, Vector2 at, Quaternion rotation, bool gate)
    {
        // At a mouth it stands on the floor that was dug, and its foundations reach the ground outside.
        float? dug = null;
        float low = float.MaxValue;
        var hull = size.Place(new(at.X, 0, at.Y), rotation);
        // The way into a natural cave goes down: a gate stands level with the middle of it, its steps bridge what falls away inside and a cut leads down to it outside.
        if (gate && CaveView.Spaces.Caves.FirstOrDefault(c => Across(hull, c.Wall)) is { } cave)
        {
            float floor = CaveView.Walked(cave.Wall.Point.X + cave.Forward.X * Sunk, cave.Wall.Point.Y + cave.Forward.Y * Sunk), deepest = float.MaxValue;
            for (float d = 0; InPlan(hull, cave.Wall.Point + cave.Forward * d); d += 6)
                deepest = MathF.Min(deepest, CaveView.Walked(cave.Wall.Point.X + cave.Forward.X * d, cave.Wall.Point.Y + cave.Forward.Y * d));
            return floor - deepest > -size.YMin + 8 ? (null, Drops) : Find("", size, at, floor, rotation, CaveView.Walked, Halls.Mountain, mouth: true);
        }
        foreach (var p in Points(hull, 0))
        {
            low = MathF.Min(low, CaveView.Walked(p.X, p.Y));
            if (CaveView.Dug(p.X, p.Y) is not { } floor) continue;
            if (MathF.Abs(floor - (dug ??= floor)) > 18) return (null, InTheWay);
        }
        var found = Find("", size, at, dug, rotation, CaveView.Walked, Halls.Mountain);
        return found.Fits is not null && dug - low > MathF.Max(10, -size.YMin) ? (null, Drops) : found;
    }

    internal static void Forget() => _until = 0;

    #endregion

    #region Drawing

    static int _made;
    static volatile Fused[] _standing = [];
    static readonly Dictionary<string, (Fused Fused, Task<Drawn> Drawn)> Holes = [];

    /// The one at this place, counting the building in hand.
    internal static Fused? At(float x, float z, float margin = 0)
    {
        if (Opening is { } hand && hand.InPlan(x, z, 90)) return hand; // the game also looks at the ground at the corners around it
        foreach (var f in _standing)
            if (f.InPlan(x, z, margin)) return f;
        return null;
    }

    internal static object Standing => _standing;

    /// The gate across the mouth of this cave.
    internal static Fused? GateOf(Cave c) => Array.Find(_standing, f => Across(f.Hull, c.Wall));

    /// Where stones and plants have no place: around the gate and on the way down to it.
    internal static Func<Vector3, bool> Taken(Cave c)
    {
        if (GateOf(c) is not { } gate) return _ => false;
        var (at, forward) = c.Wall;
        return p => gate.InPlan(p.X, p.Z, 8) || new Vector2(p.X, p.Z) - at is var q && -Vector2.Dot(q, forward) is > 0 and < 300 && MathF.Abs(q.X * forward.Y - q.Y * forward.X) < WayHalf + 34;
    }

    internal static bool Open(Vector3 p) => Array.Exists(_standing, f => f.Holds(p));

    internal static IEnumerable<InteriorVolume> Near(Vector3 eye, float range) =>
        _standing.Where(f => Vector2.Distance(f.Center, new(eye.X, eye.Z)) < range + 1000).Select(f => Holes[f.Id].Drawn)
            .Where(d => d.IsCompletedSuccessfully).Select(d => d.Result.Hole);

    /// The buildings whose piece of terrain is out, as this player's game has them.
    internal static void Follow(WorldSnapshot snapshot, TerrainPatches patches, string mod, string folder)
    {
        string prefix = mod + "/" + Prefix;
        if (!patches.All.Any(p => p.Id.StartsWith(prefix, StringComparison.Ordinal)))
        {
            if (_standing.Length > 0) _standing = [];
            return;
        }
        var ids = patches.All.Where(p => p.Id.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p.Id[prefix.Length..]).ToHashSet(StringComparer.Ordinal);
        if (_standing.Length == ids.Count && Array.TrueForAll(_standing, f => ids.Contains(f.Id))) return;
        var standing = new List<Fused>();
        foreach (var b in snapshot.Buildings)
        {
            if (!ids.Contains(b.Id) || Halls.BuildData(b.Record) is not { } data || SizeOf(data, b.Record) is not { } size) continue;
            var hull = size.Place(b.Position, b.Rotation);
            if (!Holes.TryGetValue(b.Id, out var made) || made.Fused.Floor != b.Position.Y || !made.Fused.Hull.SequenceEqual(hull))
            {
                var f = new Fused { Id = b.Id, Hull = hull, Floor = b.Position.Y, Top = b.Position.Y + MathF.Max(size.YMax, 30) + 4 };
                var (record, position, rotation) = (b.Record, b.Position, b.Rotation);
                Holes[b.Id] = made = (f, CaveView.Later(() => f.Carve(record, position, rotation, folder)));
            }
            standing.Add(made.Fused);
        }
        _standing = [.. standing];
    }

    const int Turns = 72; // directions the outline is taken in
    const float Layer = 12;

    /// How far the building reaches at each height, in every direction from its middle: what the rock closes around. Where it is open, a gate's passage or a door, the plan counts.
    float[][] Outline(string record, Vector3 position, Quaternion rotation)
    {
        var plan = Enumerable.Range(0, Turns).Select(t => Ray(t)).ToArray();
        int layers = Math.Max(2, (int)MathF.Ceiling((Top - Floor) / Layer) + 1);
        var found = new float[layers][];
        for (int l = 0; l < layers; l++) found[l] = new float[Turns];
        foreach (var (vertices, indices) in Halls.Walls(record))
        {
            var world = Array.ConvertAll(vertices, v => Vector3.Transform(v, rotation) + position - new Vector3(Center.X, Floor, Center.Y));
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                Vector3 a = world[indices[i]], b = world[indices[i + 1]], c = world[indices[i + 2]];
                float low = MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), high = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                for (int l = Math.Max(0, (int)MathF.Ceiling(low / Layer - 0.5f)); l < layers && (l + 0.5f) * Layer <= high; l++)
                {
                    float y = (l + 0.5f) * Layer;
                    Vector2? from = null;
                    foreach (var (p, q) in ((Vector3, Vector3)[])[(a, b), (b, c), (c, a)])
                    {
                        if (p.Y < y == q.Y < y) continue;
                        var at = Vector3.Lerp(p, q, (y - p.Y) / (q.Y - p.Y));
                        if (from is { } f) Reach(found[l], f, new(at.X, at.Z));
                        else from = new(at.X, at.Z);
                    }
                }
            }
        }
        for (int l = 0; l < layers; l++)
        {
            var row = found[l];
            if (row.Count(r => r > 0) < Turns * 0.4f)
            {
                found[l] = l > 0 ? found[l - 1] : plan;
                continue;
            }
            // Beams and poles that stick out go into the rock.
            var smooth = new float[Turns];
            for (int t = 0; t < Turns; t++)
            {
                var near = Enumerable.Range(-2, 5).Select(k => (t + k + Turns) % Turns).Select(k => row[k] > 0 ? row[k] : plan[k]).Order().ToArray();
                smooth[t] = MathF.Min(near[2], plan[t]);
            }
            found[l] = smooth;
        }
        return found;

        float Ray(int turn)
        {
            var d = Toward(turn);
            float near = 0, far = 4000;
            for (int n = 0; n < 20; n++)
                if ((near + far) / 2 is var mid && InPlan(Center.X + d.X * mid, Center.Y + d.Y * mid)) near = mid; else far = mid;
            return near;
        }

        static void Reach(float[] row, Vector2 a, Vector2 b)
        {
            int steps = Math.Clamp((int)(Vector2.Distance(a, b) / 3) + 1, 1, 400);
            for (int n = 0; n <= steps; n++)
            {
                var p = Vector2.Lerp(a, b, (float)n / steps);
                int turn = (int)MathF.Round(MathF.Atan2(p.Y, p.X) / MathF.Tau * Turns + Turns) % Turns;
                row[turn] = MathF.Max(row[turn], p.Length());
            }
        }
    }

    static Vector2 Toward(int turn) => new(MathF.Cos(turn * MathF.Tau / Turns), MathF.Sin(turn * MathF.Tau / Turns));

    /// The hole in the mountain, and the rock seen where the building does not fill it.
    Drawn Carve(string record, Vector3 position, Quaternion rotation, string folder)
    {
        const float below = -40;
        var outline = Outline(record, position, rotation);
        Mesh hole = new(), rock = new();
        for (int l = -1; l < outline.Length; l++)
            for (int t = 0; t < Turns; t++)
            {
                int u = (t + 1) % Turns;
                var (low, high) = (outline[Math.Max(l, 0)], outline[Math.Min(l + 1, outline.Length - 1)]);
                float y0 = l < 0 ? below : (l + 0.5f) * Layer, y1 = l + 1 >= outline.Length ? Top - Floor : (l + 1.5f) * Layer;
                if (y1 <= y0) continue;
                var inward = -(Toward(t) + Toward(u)) / 2;
                var n = Vector3.Normalize(new(inward.X, 0, inward.Y));
                Mesh.Vertex a = V(t, low[t], y0), b = V(u, low[u], y0, t + 1), c = V(u, high[u], y1, t + 1), d = V(t, high[t], y1);
                hole.Quad(a, b, c, d);
                rock.Quad(a, b, c, d);
                if (l < 0) hole.Triangle(Flat(a, 1), Flat(b, 1), new(new(0, below, 0), Vector3.UnitY, Vector3.UnitX, default));
                if (l == outline.Length - 1) hole.Triangle(Flat(c, -1), Flat(d, -1), new(new(0, Top - Floor, 0), -Vector3.UnitY, Vector3.UnitX, default));

                Mesh.Vertex V(int turn, float reach, float y, int? along = null)
                {
                    var p = Toward(turn) * MathF.Max(reach - Skin, 2);
                    return new(new(p.X, y, p.Y), n, Vector3.Normalize(new(-n.Z, 0, n.X)), new((along ?? turn) * MathF.Tau / Turns * 90 / 70, -y / 70));
                }
            }
        static Mesh.Vertex Flat(Mesh.Vertex v, float up) => v with { Normal = new(0, up, 0) };

        // Only under the mountain: over the slope there is nothing to line, and a tunnel that starts here stays open.
        var cave = CaveView.Spaces.Caves.FirstOrDefault(c => Across(Hull, c.Wall));
        float tip = 0;
        while (cave is not null && InPlan(Hull, cave.Wall.Point - cave.Forward * tip)) tip += 3;
        rock = rock.Clip(p =>
        {
            var beyond = Vector2.Normalize(new(p.X, p.Z)) * 9;
            float under = MathF.Min(CaveView.Height(p.X + Center.X, p.Z + Center.Y) - Floor - p.Y, p.Y + 6);
            if (cave is not null && new Vector2(p.X + Center.X, p.Z + Center.Y) - cave.Wall.Point is var q && -Vector2.Dot(q, cave.Forward) > tip - 9) // where the way down comes in
                under = MathF.Min(under, MathF.Abs(q.X * cave.Forward.Y - q.Y * cave.Forward.X) - WayHalf + 8 - MathF.Max(0, p.Y) / WaySides);
            return MathF.Min(under, -CaveView.Room(new(p.X + beyond.X + Center.X, p.Y + Floor, p.Z + beyond.Y + Center.Y)));
        });
        if (cave is not null)
        {
            // The ground beside the steps, outside: the hole took what was drawn there.
            Vector2 at = cave.Wall.Point - Center, outward = -cave.Forward, side = new(-outward.Y, outward.X);
            Mesh.Vertex Ground(float along, float aside)
            {
                var p = at + outward * along + side * aside;
                return new(new(p.X, -1.5f, p.Y), Vector3.UnitY, Vector3.UnitX, new(p.X / 70, p.Y / 70));
            }
            for (float along = 0; along < tip + 10; along += 20)
                for (float aside = -80; aside < 80; aside += 20)
                {
                    Mesh.Vertex a = Ground(along, aside), b = Ground(along + 20, aside), c = Ground(along + 20, aside + 20), d = Ground(along, aside + 20);
                    rock.Quad(a, b, c, d);
                    rock.Quad(d, c, b, a);
                }
        }
        string name = Path.Combine(folder, $"excavation-fused-{Interlocked.Increment(ref _made)}");
        hole.Save(name + "-hole.mesh", "");
        var place = Matrix4x4.CreateTranslation(new(Center.X, Floor, Center.Y));
        var volume = new InteriorVolume("excavation/" + Prefix + Id, Hull, Floor + below, Top) { MaskMeshes = [name + "-hole.mesh"], Node = place };
        if (rock.Empty) return new(volume, null, null);
        var (material, tint, suffix) = CaveView.RockAt(Center);
        rock.Save(name + suffix, material);
        return new(volume, new(name + suffix, place), tint);
    }

    sealed record Drawn(InteriorVolume Hole, ModMesh? Rock, Vector3? Tint);

    /// The rock around each, every frame.
    internal static void Draw(ModContext c)
    {
        foreach (var f in _standing)
            if (Holes.TryGetValue(f.Id, out var made) && made.Drawn is { IsCompletedSuccessfully: true, Result: { Rock: { } rock, Tint: var tint } }) c.Meshes.Draw(Path.GetFileName(rock.Mesh), [rock], tint);
    }

    #endregion
}

public sealed partial class DigWork
{
    /// Sets a new building into the mountainside it was placed on.
    bool Fuse(World world, Meitou.Simulation.Construction.BuildSite b)
    {
        if (world.Terrain.Patches.Count >= WorldTerrain.MaxPatches || Fused.For(world, b, Caves, terrain.ReadSamples, terrain.BaseHeightAt) is not { } cut) return false;
        QueueCut(world, cut, cut.Id);
        if (Fused.Way(b, Caves, terrain.ReadSamples) is { } way)
        {
            QueueCut(world, way, way.Id);
            _lowered.Add(PatchId(way.Id));
        }
        Notice(world, b.Owner, $"The rock closed around {b.Name}");
        return true;
    }

    readonly List<string> _lowered = []; // the ways down to gates being cut

    /// The game keeps those who stand still where they were: they go down with the ground.
    void Settle(World world)
    {
        foreach (string id in _lowered)
        {
            if (world.Terrain.Patches.Find(id) is not { } way) continue;
            for (int s = 0; s < world.Characters.HighWater; s++)
            {
                ref var n = ref world.Characters.Next[s];
                if (!n.Alive) continue;
                var (c, r) = WorldLayout.ToSample(n.Position.X, n.Position.Z);
                float ground = world.Walkability.TerrainHeight(n.Position.X, n.Position.Z);
                if (way.TryGet((int)Math.Round(c), (int)Math.Round(r), out _) && n.Position.Y - ground is > 6 and < 120) n.Position = n.Position with { Y = ground };
            }
        }
        _lowered.RemoveAll(id => world.Terrain.Patches.Find(id) is not null);
    }

    /// The mountain takes back the place of a building that is gone, once nobody stands in it.
    void Unfuse(World world)
    {
        foreach (var patch in world.Terrain.Patches.All)
        {
            if (Array.Find([PatchId(Fused.Prefix), PatchId(Fused.WayPrefix)], p => patch.Id.StartsWith(p, StringComparison.Ordinal)) is not { } prefix || world.Buildings.Find(patch.Id[prefix.Length..]) is not null) continue;
            var people = world.Characters;
            bool stands = false;
            for (int s = 0; s < people.HighWater && !stands; s++)
                stands = people.Next[s].Alive && people.Next[s].Position is var p && WorldLayout.ToSample(p.X, p.Z) is var (c, r)
                    && patch.TryGet((int)Math.Round(c), (int)Math.Round(r), out _);
            if (!stands) _cuts.Add(new RemoveTerrainPatch(patch.Id) { Tick = world.Tick + 1 });
        }
    }
}
