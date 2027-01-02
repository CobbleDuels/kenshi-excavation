using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Perception;

namespace Excavation;

/// Under the rock is indoors: dark by day and hidden from who is outside; RockShelter has the rest.
/// The game keeps no building there on purpose: furniture, doors, ownership and orders would all look for one. Only what depends on having a roof changes.
static class Indoors
{
    const float Step = WorldLayout.SampleSpacing;
    const float DaylightReach = 10; // terrain steps from the open sky to full darkness: 18 m
    const float Eye = 18, Body = 9; // where the game's own sight ray starts and ends, above the feet

    /// A terrain point under the rock. Depth: terrain steps to the closest one under the sky.
    readonly record struct Spot(float Floor, float Ceiling, int Depth);

    sealed class Map
    {
        public DigView[] Digs = [];
        public Cave[] Caves = [];
        public Dictionary<(int, int), Spot> Spots = [];
        public Dictionary<(int, int), Spot> Rock = []; // the caves alone
        public Base[] Bases = [];
        public readonly Dictionary<string, Dictionary<(int, int), Spot>> ByCave = [];
        public readonly List<(int Slot, Vector3 At, Spot Spot)> InsideScratch = [];
        public readonly List<(Vector3 At, WorldLight Light)> CarriedScratch = [];
        public readonly WeakReference<World> World = new(null!); // weak: a cached map must never root a previous World
    }

    /// Digs close enough to change each other's points, and every point they decided.
    sealed record Base(DigView[] Digs, (int, int)[] Cells);

    /// One immutable pair published atomically: parallel SightMap.Sees readers never see a torn (sight, map) pair.
    sealed class LastMap(SightMap sight, Map map)
    {
        public readonly WeakReference<SightMap> Sight = new(sight);
        public readonly Map Map = map;
    }

    static readonly ConditionalWeakTable<SightMap, Map> Maps = [];
    static LastMap? _last;

    static bool TryGetMap(SightMap sight, out Map map)
    {
        var last = Volatile.Read(ref _last);
        if (last is not null && last.Sight.TryGetTarget(out var lastSight) && ReferenceEquals(sight, lastSight))
        {
            map = last.Map;
            return true;
        }
        if (Maps.TryGetValue(sight, out map!))
        {
            Volatile.Write(ref _last, new LastMap(sight, map));
            return true;
        }
        return false;
    }
    /// What each dig opens, by itself: a bite only changes one of them. Null: open to the sky.
    static readonly ConditionalWeakTable<DigView, ((int, int) Cell, Spot? Roof)[]> Opened = [];

    public static void Install(ModContext c)
    {
        Hooks.Part(c, "SightMap.Update", () => Hooks.Patch(c, typeof(SightMap), nameof(SightMap.Update), prefix: new(typeof(Indoors), nameof(Refresh))));
        Hooks.Part(c, "darkness in caves", () => Hooks.Patch(c, "darkness in caves", () => AccessTools.Method(typeof(SightMap), nameof(SightMap.Update)), postfix: new(typeof(Indoors), nameof(Darken))));
        Hooks.Part(c, "SightMap.Sees", () => Hooks.Patch(c, typeof(SightMap), nameof(SightMap.Sees), prefix: new(typeof(Indoors), nameof(ShortSight)), postfix: new(typeof(Indoors), nameof(RockHides))));
        Hooks.Part(c, "CombatSystem.OtherFloor", () => Hooks.Patch(c, typeof(CombatSystem), nameof(CombatSystem.OtherFloor), postfix: new(typeof(Indoors), nameof(RockBetween))));
    }

    /// One in a cave and the other on the rock over it, or in the room above: they are as far apart as on two floors of a house. Out in the open
    /// the game only looks at the map, and both would stand there for good, each thinking the other in reach.
    static void RockBetween(World world, Vector3 from, Vector3 to, ref bool __result)
    {
        if (__result || MathF.Abs(to.Y - from.Y) <= CombatSystem.SameFloorHeight || !TryGetMap(world.Sight, out var map)) return;
        if (map.Spots.Count == 0 && map.Caves.Length == 0) return;
        if (Under(map, from, out _) || Under(map, to, out _)) { __result = true; return; }
        var caves = map.Caves;
        for (int i = 0; i < caves.Length; i++)
            if (caves[i].NearMouth(from) && caves[i].NearMouth(to)) { __result = true; return; }
    }

    #region Map

    static (int, int) Cell(float x, float z)
    {
        var (column, row) = WorldLayout.ToSample(x, z);
        return ((int)Math.Round(column), (int)Math.Round(row));
    }

    static bool Under(Map map, Vector3 p, out Spot spot)
    {
        if (map.Spots.Count == 0) { spot = default; return false; }
        return map.Spots.TryGetValue(Cell(p.X, p.Z), out spot) && p.Y < spot.Ceiling && p.Y > spot.Floor - 30;
    }

    /// Is there rock over that point?
    public static bool Under(World world, Vector3 p) => TryGetMap(world.Sight, out var map) && Under(map, p, out _);

    /// Serial, before the game works out where everyone is.
    static void Refresh(SightMap __instance, World world)
    {
        if (world.SystemOf<DigWork>() is not { } work) return;
        var map = Maps.GetValue(__instance, static _ => new Map());
        map.World.SetTarget(world);
        Volatile.Write(ref _last, new LastMap(__instance, map));
        var (digs, caves) = (work.PublishedDigs, work.PublishedCaves);
        if (ReferenceEquals(digs, map.Digs) && ReferenceEquals(caves, map.Caves)) return;
        if (!ReferenceEquals(caves, map.Caves)) Survey(map, caves);
        (map.Digs, map.Caves) = (digs, caves);
        Follow(map, digs, work.BaseHeight);
    }

    static void Survey(Map map, Cave[] caves)
    {
        var spots = new Dictionary<(int, int), Spot>();
        var ids = new HashSet<string>();
        foreach (var cave in caves)
        {
            ids.Add(cave.Signature);
            if (!map.ByCave.TryGetValue(cave.Signature, out var own)) map.ByCave[cave.Signature] = own = Survey(cave);
            foreach (var (cell, spot) in own) spots[cell] = spot;
        }
        foreach (string gone in map.ByCave.Keys.Except(ids).ToArray()) map.ByCave.Remove(gone);
        (map.Rock, map.Spots, map.Bases) = (spots, new(spots), []);
    }

    /// Only the bases that changed are worked out again: with a hundred digs, all of them took longer than a step of the simulation.
    static void Follow(Map map, DigView[] digs, Func<float, float, float> ground)
    {
        var bases = Together([.. digs.Where(d => d.Started)]);
        var before = new Dictionary<DigView, Base>(ReferenceEqualityComparer.Instance);
        foreach (var b in map.Bases) before[b.Digs[0]] = b;
        var now = new Base?[bases.Count];
        for (int i = 0; i < now.Length; i++)
            if (before.TryGetValue(bases[i][0], out var same) && same.Digs.SequenceEqual(bases[i], ReferenceEqualityComparer.Instance))
            {
                now[i] = same;
                before.Remove(bases[i][0]);
            }
        foreach (var gone in before.Values)
            foreach (var cell in gone.Cells)
                if (map.Rock.TryGetValue(cell, out var cave)) map.Spots[cell] = cave;
                else map.Spots.Remove(cell);
        for (int i = 0; i < now.Length; i++) now[i] ??= new(bases[i], Survey(bases[i], map.Spots, ground));
        map.Bases = now!;
    }

    /// Digs apart by more than a point do not change each other.
    static List<DigView[]> Together(DigView[] digs)
    {
        var found = new List<DigView[]>();
        var left = Enumerable.Range(0, digs.Length).ToList();
        while (left.Count > 0)
        {
            var group = new List<int> { left[0] };
            left.RemoveAt(0);
            for (int n = 0; n < group.Count; n++)
            {
                var d = digs[group[n]];
                left.RemoveAll(i =>
                {
                    var o = digs[i];
                    bool near = o.Column <= d.Column + d.Columns && d.Column <= o.Column + o.Columns && o.Row <= d.Row + d.Rows && d.Row <= o.Row + o.Rows;
                    if (near) group.Add(i);
                    return near;
                });
            }
            found.Add([.. group.Order().Select(i => digs[i])]);
        }
        return found;
    }

    static Dictionary<(int, int), Spot> Survey(Cave cave)
    {
        var roofed = new Dictionary<(int, int), Spot>();
        var open = new HashSet<(int, int)>();
        // The cave's own box holds every point that can be under its rock; the square of its half-diagonal is much larger for long caves.
        var (min, max) = cave.Bounds;
        var (c0, r0) = Cell(min.X - Step, min.Y - Step);
        var (c1, r1) = Cell(max.X + Step, max.Y + Step);
        for (int row = Math.Min(r0, r1); row <= Math.Max(r0, r1); row++)
            for (int column = Math.Min(c0, c1); column <= Math.Max(c0, c1); column++)
            {
                var (x, z) = Position(column, row);
                if (cave.Clearance(x, z) < -Step) continue;
                if (cave.Inward(x, z) <= cave.Setback) open.Add((column, row));
                else roofed[(column, row)] = new(cave.FloorAt(x, z), cave.Ceiling(x, z), 0);
            }
        Measure(roofed, open, roofed);
        return roofed;
    }

    static (int, int)[] Survey(DigView[] digs, Dictionary<(int, int), Spot> spots, Func<float, float, float> ground)
    {
        var roofed = new Dictionary<(int, int), Spot>();
        var open = new HashSet<(int, int)>();
        // Pits and ramps are open to the sky, even where they cross a tunnel.
        foreach (var d in digs.OrderBy(d => d.Tunnel is null ? 0 : 1))
            foreach (var (cell, roof) in Opened.GetValue(d, d => Open(d, ground)))
                if (roof is not { } spot)
                {
                    if (!roofed.ContainsKey(cell)) open.Add(cell);
                }
                else if (!open.Contains(cell) && (!roofed.TryGetValue(cell, out var other) || other.Ceiling < spot.Ceiling)) roofed[cell] = spot;
        foreach (var cell in open) spots.Remove(cell);
        Measure(roofed, open, spots);
        return [.. roofed.Keys, .. open];
    }

    static ((int, int), Spot?)[] Open(DigView d, Func<float, float, float> ground)
    {
        var cells = new List<((int, int), Spot?)>();
        var tunnel = d.Tunnel;
        float covered = tunnel?.RoofStart(ground) ?? 0;
        for (int row = 0; row < d.Rows; row++)
            for (int column = 0; column < d.Columns; column++)
            {
                var cell = (d.Column + column, d.Row + row);
                var (x, z) = Position(cell.Item1, cell.Item2);
                if (!d.IsOpenAt(new(x, z))) continue;
                Spot? roof = null;
                if (tunnel is not null)
                {
                    float floor = tunnel.FloorAt(x, z), ceiling = MathF.Max(tunnel.Ceiling(x, z), floor + 30), above = ground(x, z);
                    if (above >= ceiling || tunnel.Plan.ToShape(x, z).X >= covered && above > floor + 40) roof = new(floor, ceiling, 0);
                }
                cells.Add((cell, roof));
            }
        return [.. cells];
    }

    static (float X, float Z) Position(int column, int row)
    {
        var (x, z) = WorldLayout.FromSample(column, row);
        return ((float)x, (float)z);
    }

    /// How deep each point is, walking from the closest open sky. A dig that starts inside a cave goes on from the depth of the cave there.
    static void Measure(Dictionary<(int, int), Spot> roofed, HashSet<(int, int)> open, Dictionary<(int, int), Spot> into)
    {
        var depths = new Dictionary<(int, int), int>();
        var next = new PriorityQueue<(int, int), int>();
        foreach (var cell in roofed.Keys)
            foreach (var near in Around(cell))
                if (open.Contains(near)) Reach(cell, 1);
                else if (!ReferenceEquals(roofed, into) && !roofed.ContainsKey(near) && into.TryGetValue(near, out var cave)) Reach(cell, cave.Depth + 1);
        while (next.TryDequeue(out var cell, out int depth))
        {
            if (depths[cell] < depth) continue;
            foreach (var near in Around(cell))
                if (roofed.ContainsKey(near)) Reach(near, depth + 1);
        }
        foreach (var cell in roofed.Keys.ToArray()) into[cell] = roofed[cell] with { Depth = depths.GetValueOrDefault(cell, 99) };

        void Reach((int, int) cell, int depth)
        {
            if (depths.TryGetValue(cell, out int had) && had <= depth) return;
            depths[cell] = depth;
            next.Enqueue(cell, depth);
        }

        static (int, int)[] Around((int C, int R) p) => [(p.C + 1, p.R), (p.C - 1, p.R), (p.C, p.R + 1), (p.C, p.R - 1)];
    }

    #endregion

    #region Light and sight

    /// Daylight fades from the mouth inward; deeper in, only lamps, fires and lanterns count, at any hour.
    static void Darken(SightMap __instance, World world)
    {
        if (!TryGetMap(__instance, out var map) || map.Spots.Count == 0) return;
        var table = world.Characters;
        var inside = map.InsideScratch;
        inside.Clear();
        for (int s = 0; s < __instance._count; s++)
        {
            // Someone in a house built inside a cave follows the rules of the house.
            var at = table.Previous[s].Position;
            if (table.Previous[s].Alive && __instance._place[s] < 0 && Under(map, at, out var spot)) inside.Add((s, at, spot));
        }
        if (inside.Count == 0) return;

        var carried = map.CarriedScratch;
        carried.Clear();
        foreach (var (slot, at, _) in inside)
            if (table.Cold(slot)?.Appearance is { Lights.Count: > 0 } look)
                foreach (var l in look.Lights)
                    if (l.Light.Intensity > 0 && l.Light.Radius > 0) carried.Add((at + new Vector3(0, l.Light.Position.Y, 0), l.Light));

        float sky = __instance.Daylight > SightMap.LitDaylight ? 1 : 2 * __instance.Daylight;
        foreach (var (slot, at, spot) in inside)
        {
            float day = Math.Clamp(1 - (spot.Depth - 1) / DaylightReach, 0, 1), sum = sky * day * day;
            if (__instance._siteCells.TryGetValue((SightMap.CellOf(at.X), SightMap.CellOf(at.Z)), out var lamps))
                foreach (int k in lamps)
                {
                    var lamp = __instance._siteLamps[k];
                    if (lamp.Room < 0 && Under(map, lamp.Light.Position with { Y = lamp.Light.Position.Y - 20 }, out _))
                        sum += Gain(lamp.Light, lamp.Light.Position, at) * __instance.PowerFactor(lamp);
                }
            foreach (var (from, light) in carried) sum += Gain(light, from, at);
            __instance._light[slot] = sum;
            __instance._brightest = MathF.Max(__instance._brightest, sum);
        }
    }

    static float Gain(WorldLight light, Vector3 from, Vector3 at)
    {
        float near = 1 - Vector3.DistanceSquared(from, at) / (light.Radius * light.Radius);
        return near > 0 ? SightMap.LampGain * light.Intensity * near : 0;
    }

    readonly record struct SeesState(Map? Map, sbyte EyeUnder, sbyte AtUnder);

    /// Under the rock one sees as far as inside a building. Through the mouth, a guard still sees far outside.
    static void ShortSight(SightMap __instance, Vector3 eye, Vector3 at, ref float outdoor, out SeesState __state)
    {
        if (!TryGetMap(__instance, out var map) || map.Spots.Count == 0)
        {
            __state = default;
            return;
        }
        if (outdoor <= SightMap.IndoorSight)
        {
            __state = new(map, -1, -1);
            return;
        }
        bool eyeUnder = Under(map, eye, out _);
        if (!eyeUnder)
        {
            __state = new(map, 0, -1);
            return;
        }
        bool atUnder = Under(map, at, out _);
        if (atUnder) outdoor = SightMap.IndoorSight;
        __state = new(map, 1, atUnder ? (sbyte)1 : (sbyte)0);
    }

    /// The simulation's ground is a trench with no roof: without this, whoever stands on the hill looks down into the base, and nobody controlled by the
    /// game needs a clear line to see through the mountain.
    static void RockHides(Vector3 eye, Vector3 at, ref float __result, SeesState __state)
    {
        if (__result <= 0 || __state.Map is not { } map) return;
        bool eyeUnder = __state.EyeUnder >= 0 ? __state.EyeUnder == 1 : Under(map, eye, out _);
        bool atUnder = __state.AtUnder >= 0 ? __state.AtUnder == 1 : Under(map, at, out _);
        if ((eyeUnder || atUnder) && Blocked(map, eye, at)) __result = 0;
    }

    static bool Blocked(Map map, Vector3 eye, Vector3 at)
    {
        var from = eye + new Vector3(0, Eye, 0);
        var way = at + new Vector3(0, Body, 0) - from;
        int n = Math.Max(1, (int)MathF.Ceiling(way.Length() / (Step / 2)));
        for (int i = 1; i < n; i++)
        {
            var p = from + way * (i / (float)n);
            if (map.Spots.TryGetValue(Cell(p.X, p.Z), out var spot) && p.Y > spot.Ceiling || (map.World.TryGetTarget(out var w) && p.Y < w.Walkability.TerrainHeight(p.X, p.Z))) return true;
        }
        return false;
    }

    #endregion
}
