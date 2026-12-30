using System.Collections;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Ragdolls;

namespace Excavation;

/// Support for VehicleFramework, which Mad Beep's vehicles are built on. Its physics knows the ground, the buildings and the rocks, but not what this mod
/// only draws or keeps elsewhere: the mountain over a cave and the floor between two levels. Vehicles fell through both. It also keeps the ground it has read
/// for its routes, so drivers did not know of a new dig. Nothing here needs that mod to be there, and its files are not changed: it is given a ground with those things in it.
sealed class Vehicles(string mod, Func<float, float, float> baseHeight)
{
    const string TypeName = "VehicleFramework.Vehicles.VehicleSystem";
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    static ModContext? s_context;
    static bool s_patched;
    static volatile RockCover? s_cover; // for the searches, which run on other threads

    internal static void Install(ModContext context) => s_context = context;

    bool _looked;
    object? _system;
    FieldInfo? _environment, _vehicles, _paths, _position;
    VehicleGround? _ground;
    TerrainPatches? _patches;
    Cave[]? _caves;
    int _floors = -1;

    /// Before the vehicles move, every tick.
    internal void Follow(World world, IEnumerable<Dig> digs, Cave[] caves, IReadOnlyCollection<FloorGeometry> floors)
    {
        if (!_looked) Find(world);
        if (_system is null)
        {
            if (Surface.Asked) Cover(world, digs, caves, floors);
            return;
        }
        try
        {
            if (_ground is null || !ReferenceEquals(_environment!.GetValue(_system), _ground))
            {
                _ground = VehicleGround.Over((IRagdollEnvironment?)_environment!.GetValue(_system), world);
                _environment.SetValue(_system, _ground);
                (_patches, _caves) = (null, null);
            }
            var before = _patches;
            if (Cover(world, digs, caves, floors) is not { } cover) return;
            if (!ReferenceEquals(_patches, before)) Forget(_patches!, before ?? TerrainPatches.Empty);
            _ground.Put(cover);
            s_cover = cover;
        }
        catch (Exception e)
        {
            _system = null;
            Console.Error.WriteLine($"excavation  the support for vehicles is off: {e.GetBaseException().Message}");
        }
    }

    /// The rock over all that is dug, made again when that changed; null while it is the same.
    RockCover? Cover(World world, IEnumerable<Dig> digs, Cave[] caves, IReadOnlyCollection<FloorGeometry> floors)
    {
        var now = world.Terrain.Patches;
        if (ReferenceEquals(now, _patches) && ReferenceEquals(caves, _caves) && floors.Count == _floors) return null;
        (_patches, _caves, _floors) = (now, caves, floors.Count);
        var outside = Outside.Of(now, mod, digs.Select(d => d.View()), caves,
            d => caves.Any(c => LeadsOutOf(c, d)) ? null : d.Entrance(), (cave, trench) => cave.Entrance(trench));
        var cover = new RockCover(now, outside, baseHeight, [.. floors.SelectMany(f => f.Slabs.Append(f.Ramp))]);
        Surface.Put(cover);
        return cover;
    }

    static bool LeadsOutOf(Cave c, DigView d) => d.Plan.Link == 0 && new Tunnel(d.Plan, d.Floor, 0) is var t
        && Vector2.Distance(new(c.Origin.X, c.Origin.Z), d.Plan.Origin) < c.Reach + t.Reach && t.LeadOutOf(c).Throat is not null;

    /// Is there a vehicle at such a place? The point is the middle of its body.
    internal bool At(World world, Func<Vector3, bool> place)
    {
        if (!_looked) Find(world);
        if (_system is null) return false;
        foreach (object vehicle in (IEnumerable)_vehicles!.GetValue(_system)!)
            if (place((Vector3)_position!.GetValue(vehicle)!)) return true;
        return false;
    }

    void Find(World world)
    {
        _looked = true;
        if (world.Systems.FirstOrDefault(s => s.GetType().FullName == TypeName) is not { } system) return;
        var type = system.GetType();
        (_environment, _vehicles, _paths) = (type.GetField("_environment", Any), type.GetField("_vehicles", Any), type.GetField("_paths", Any));
        _position = _vehicles?.FieldType.GetGenericArguments() is [var vehicle] ? vehicle.GetField("Position", Any) : null;
        if (_environment?.FieldType == typeof(IRagdollEnvironment) && _position?.FieldType == typeof(Vector3))
        {
            _system = system;
            if (!s_patched && s_context is { } context && type.Assembly.GetType("VehicleFramework.Vehicles.GoalFit") is { } fit)
                s_patched = Hooks.Part(context, "Find", () => Hooks.Patch(context, fit, "Find", prefix: new HarmonyMethod(typeof(Vehicles), nameof(StopInside))));
        }
        else Console.Error.WriteLine("excavation  this version of VehicleFramework is not known: vehicles can fall through caves and floors");
    }

    /// Where a vehicle sent into a dig stops. The other mod takes the walls for rough ground and keeps 4 m more away from them than the body needs:
    /// in a tunnel no place was good enough, and the vehicle stayed outside.
    static bool StopInside(Vector3 goal, float room, object? blocks, ref Vector3 __result)
    {
        if (s_cover is not { } cover || !cover.IsInside(goal)) return true;
        const float step = 10;
        const int reach = 12;
        var spots = from i in Enumerable.Range(-reach, 2 * reach + 1)
                    from j in Enumerable.Range(-reach, 2 * reach + 1)
                    orderby i * i + j * j
                    select goal + new Vector3(i * step, 0, j * step);
        foreach (var spot in spots)
        {
            if (cover.Room(spot, goal.Y, room) is not { } floor || Taken(blocks, spot, room)) continue;
            __result = spot with { Y = floor };
            return false;
        }
        return true;
    }

    /// Does another vehicle stand there?
    static bool Taken(object? blocks, Vector3 spot, float room)
    {
        foreach (object block in blocks as IEnumerable ?? Array.Empty<object>())
            if (block.GetType() is var type && type.GetProperty("At")?.GetValue(block) is Vector2 at && type.GetProperty("Radius")?.GetValue(block) is float radius
                && Vector2.Distance(at, new(spot.X, spot.Z)) < radius + room) return true;
        return false;
    }

    /// Has the routes read again the ground that changed. What cannot be found stays as it was: the routes are then late, but nothing falls.
    void Forget(TerrainPatches now, TerrainPatches before)
    {
        if (_paths?.GetValue(_system) is not { } paths) return;
        var changed = now.ChangedSince(before);
        if (changed.Count == 0) return;

        object? Field(object? of, string name) => of?.GetType().GetField(name, Any)?.GetValue(of);
        float Constant(object of, string name) => Convert.ToSingle(of.GetType().GetField(name, Any)?.GetValue(null) ?? of.GetType().DeclaringType?.GetField(name, Any)?.GetValue(null) ?? 0);

        if (Field(paths, "_terrain") is { } terrain && Constant(terrain, "BlockSamples") is > 0 and var samples)
            Drop(Field(terrain, "_blocks"), k => changed.Any(r => k.X * samples <= r.Column1 && k.Z * samples <= r.Row1 && (k.X + 1) * samples >= r.Column0 && (k.Z + 1) * samples >= r.Row0));

        IEnumerable<object?> far = [Field(paths, "_coarseMap"), .. (Field(paths, "_coarseMaps") as IDictionary)?.Values.Cast<object?>() ?? []];
        foreach (var map in far.OfType<object>().Distinct())
        {
            float side = Constant(map, "Cell") * (1 << (int)Constant(map, "Shift"));
            if (side <= 1) continue;
            Drop(Field(map, "_blocks"), k => changed.Any(r =>
            {
                var (x0, z0) = WorldLayout.FromSample(r.Column0 - 1, r.Row0 - 1);
                var (x1, z1) = WorldLayout.FromSample(r.Column1 + 1, r.Row1 + 1);
                return k.X * side <= x1 && k.Z * side <= z1 && (k.X + 1) * side >= x0 && (k.Z + 1) * side >= z0;
            }));
        }
    }

    static void Drop(object? blocks, Func<(int X, int Z), bool> stale)
    {
        if (blocks is not IDictionary kept) return;
        foreach (var key in kept.Keys.OfType<ValueTuple<int, int>>().Where(k => stale(k)).ToArray()) kept.Remove(key);
    }
}

/// The ground the vehicles are given: the game's, and with its buildings the rock and the floors of this mod. The game asks more of a ground
/// with each version, so whatever is asked goes on to its own.
public class VehicleGround : DispatchProxy
{
    IRagdollEnvironment _game = null!;
    bool _plain; // the simple one, which does not tell when the ground changes
    sealed record State(RockCover? Cover, int Turn);
    volatile State _state = new(null, 0);

    internal static VehicleGround Over(IRagdollEnvironment? game, World world)
    {
        var ground = (VehicleGround)(object)Create<IRagdollEnvironment, VehicleGround>();
        (ground._game, ground._plain) = (game ?? new WalkabilityEnvironment(world.Walkability), game is null);
        return ground;
    }

    internal void Put(RockCover cover) => _state = new(cover, _state.Turn + 1);

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var state = _state;
        object? answer = method!.Invoke(_game, BindingFlags.DoNotWrapExceptions, null, args, null);
        switch (method.Name)
        {
            case nameof(IRagdollEnvironment.Buildings) or nameof(IRagdollEnvironment.Roofs) when answer is true && args is [Vector3 min, Vector3 max, List<Vector3> triangles]:
                state.Cover?.Add(min, max, triangles);
                return answer;
            case "get_Generation": return (int)answer! + state.Turn;
            case "get_GroundGeneration" when _plain: return state.Turn;
            default: return answer;
        }
    }
}

/// What lies over the holes: the rock as it is drawn, and the floors between levels. Read from any thread, and never changed.
sealed record RockCover(TerrainPatches Ground, TerrainPatches Outside, Func<float, float, float> BaseHeight, NavBox[] Floors)
{
    const float Least = 45; // a dip shallower than this is no hole, and rock that low over a way in would be a wall to a vehicle

    internal void Add(Vector3 min, Vector3 max, List<Vector3> triangles)
    {
        foreach (var floor in Floors)
        {
            var corners = floor.Corners();
            if (corners.Max(c => c.X) < min.X || corners.Min(c => c.X) > max.X || corners.Max(c => c.Z) < min.Z || corners.Min(c => c.Z) > max.Z) continue;
            foreach (int i in NavBox.Indices) triangles.Add(corners[i]);
        }

        var (c0, r0) = WorldLayout.ToSample(min.X, min.Z);
        var (c1, r1) = WorldLayout.ToSample(max.X, max.Z);
        int column = Math.Max(0, (int)Math.Floor(c0)), row = Math.Max(0, (int)Math.Floor(r0));
        int right = Math.Min(WorldLayout.HeightmapSize - 1, (int)Math.Floor(c1) + 1), bottom = Math.Min(WorldLayout.HeightmapSize - 1, (int)Math.Floor(r1) + 1);
        int columns = right - column + 1, rows = bottom - row + 1;
        if (columns < 2 || rows < 2 || !Ground.All.Any(p => p.Column0 <= right && p.Row0 <= bottom && p.Column1 > column && p.Row1 > row)) return;

        var points = new (Vector3 At, bool Covered, bool Open)[columns * rows];
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < columns; i++) points[j * columns + i] = Point(column + i, row + j);
        for (int j = 0; j + 1 < rows; j++)
            for (int i = 0; i + 1 < columns; i++)
            {
                var (a, b) = (points[j * columns + i], points[j * columns + i + 1]);
                var (c, d) = (points[(j + 1) * columns + i], points[(j + 1) * columns + i + 1]);
                if (!(a.Covered || b.Covered || c.Covered || d.Covered)) continue;
                // Over the way in the rock ends, and none may hang down in front of it: its edge goes on level, or a vehicle on top falls in there.
                float edge = float.MaxValue;
                foreach (var p in (ReadOnlySpan<(Vector3 At, bool Covered, bool Open)>)[a, b, c, d])
                    if (p.Covered) edge = MathF.Min(edge, p.At.Y);
                Vector3 Top((Vector3 At, bool Covered, bool Open) p) => p.Open ? p.At with { Y = MathF.Max(p.At.Y, edge) } : p.At;
                triangles.AddRange([Top(a), Top(b), Top(c), Top(b), Top(d), Top(c)]);
            }
    }

    /// How high the mountain stands over a dig or a cave, between its points as the game's own ground; null where none is over it.
    internal float? Top(float x, float z)
    {
        var (column, row) = WorldLayout.ToSample(x, z);
        int c = Math.Clamp((int)column, 0, WorldLayout.HeightmapSize - 2), r = Math.Clamp((int)row, 0, WorldLayout.HeightmapSize - 2);
        if (!Ground.All.Any(p => p.Column0 <= c + 1 && p.Row0 <= r + 1 && p.Column1 > c && p.Row1 > r)) return null;
        var (a, b, d, e) = (Point(c, r), Point(c + 1, r), Point(c, r + 1), Point(c + 1, r + 1));
        if (!(a.Covered || b.Covered || d.Covered || e.Covered)) return null;
        // As in Add: over the way in the rock goes on level to its edge.
        float edge = float.MaxValue;
        foreach (var p in (ReadOnlySpan<(Vector3 At, bool Covered, bool Open)>)[a, b, d, e])
            if (p.Covered) edge = MathF.Min(edge, p.At.Y);
        float High((Vector3 At, bool Covered, bool Open) p) => p.Open ? MathF.Max(p.At.Y, edge) : p.At.Y;
        float u = Math.Clamp((float)column - c, 0, 1), v = Math.Clamp((float)row - r, 0, 1);
        return (High(a) * (1 - u) + High(b) * u) * (1 - v) + (High(d) * (1 - u) + High(e) * u) * v;
    }

    /// On the floor of a dig or a cave, not on the mountain over it.
    internal bool IsInside(Vector3 p) => Floor(p.X, p.Z) is { } floor && MathF.Abs(p.Y - floor) < 40 && Point(p.X, p.Z).Covered;

    /// The floor of a place with that much of it free all round, or null when a wall is nearer.
    internal float? Room(Vector3 at, float near, float room)
    {
        if (Floor(at.X, at.Z) is not { } middle || MathF.Abs(middle - near) > 40) return null;
        foreach (float distance in (float[])[room / 2, room])
            for (int i = 0; i < 16; i++)
            {
                var (sin, cos) = MathF.SinCos(MathF.Tau * i / 16);
                if (Floor(at.X + cos * distance, at.Z + sin * distance) is not { } floor || MathF.Abs(floor - middle) > 4 + 0.3f * distance) return null;
            }
        return middle;
    }

    /// Null where nothing is dug.
    float? Floor(float x, float z)
    {
        var (column, row) = WorldLayout.ToSample(x, z);
        return Ground.TryGet((int)Math.Round(column), (int)Math.Round(row), out ushort raw) ? WorldLayout.RawToHeight(raw) : null;
    }

    (Vector3 At, bool Covered, bool Open) Point(float x, float z)
    {
        var (column, row) = WorldLayout.ToSample(x, z);
        return Point((int)Math.Round(column), (int)Math.Round(row));
    }

    (Vector3 At, bool Covered, bool Open) Point(int column, int row)
    {
        var (x, z) = WorldLayout.FromSample(column, row);
        bool dug = Ground.TryGet(column, row, out ushort low), seen = Outside.TryGet(column, row, out ushort high);
        float natural = !dug || !seen ? BaseHeight((float)x, (float)z) : 0;
        float ground = dug ? WorldLayout.RawToHeight(low) : natural, top = seen ? WorldLayout.RawToHeight(high) : natural;
        bool covered = top - ground > Least;
        return (new((float)x, top, (float)z), covered, dug && !covered && BaseHeight((float)x, (float)z) - ground > 2);
    }
}
