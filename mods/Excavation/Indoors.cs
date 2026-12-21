using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Perception;
using Meitou.Simulation.Production;

namespace Excavation;

/// Under the rock is indoors: dark by day, hidden from who is outside, close quarters for a fight, and dry.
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
        public readonly Dictionary<string, Dictionary<(int, int), Spot>> ByCave = [];
        public World World = null!;
    }

    static readonly ConditionalWeakTable<SightMap, Map> Maps = [];

    public static void Install(ModContext c)
    {
        Hooks.Patch(c, typeof(SightMap), nameof(SightMap.Update), prefix: new(typeof(Indoors), nameof(Refresh)), postfix: new(typeof(Indoors), nameof(Darken)));
        Hooks.Patch(c, typeof(SightMap), nameof(SightMap.Sees), prefix: new(typeof(Indoors), nameof(ShortSight)), postfix: new(typeof(Indoors), nameof(RockHides)));
        Hooks.Patch(c, typeof(CombatSystem), "IndoorsMod", postfix: new(typeof(Indoors), nameof(CloseQuarters)));
        Hooks.Patch(c, typeof(ProductionSystem), "JoinGrids", postfix: new(typeof(Indoors), nameof(KeepDry)));
    }

    #region Map

    static (int, int) Cell(float x, float z)
    {
        var (column, row) = WorldLayout.ToSample(x, z);
        return ((int)Math.Round(column), (int)Math.Round(row));
    }

    static bool Under(Map map, Vector3 p, out Spot spot) =>
        map.Spots.TryGetValue(Cell(p.X, p.Z), out spot) && p.Y < spot.Ceiling && p.Y > spot.Floor - 30;

    /// Is there rock over that point?
    public static bool Under(World world, Vector3 p) => Maps.TryGetValue(world.Sight, out var map) && Under(map, p, out _);

    /// Serial, before the game works out where everyone is.
    static void Refresh(SightMap __instance, World world)
    {
        if (world.SystemOf<DigWork>() is not { } work) return;
        var map = Maps.GetValue(__instance, _ => new());
        map.World = world;
        var (digs, caves) = (work.PublishedDigs, work.PublishedCaves);
        if (ReferenceEquals(digs, map.Digs) && ReferenceEquals(caves, map.Caves)) return;
        (map.Digs, map.Caves) = (digs, caves);

        var spots = new Dictionary<(int, int), Spot>();
        var ids = new HashSet<string>();
        foreach (var cave in caves)
        {
            ids.Add(cave.Signature);
            if (!map.ByCave.TryGetValue(cave.Signature, out var own)) map.ByCave[cave.Signature] = own = Survey(cave);
            foreach (var (cell, spot) in own) spots[cell] = spot;
        }
        foreach (string gone in map.ByCave.Keys.Except(ids).ToArray()) map.ByCave.Remove(gone);

        Survey(digs, spots, work.BaseHeight);
        map.Spots = spots;
    }

    static Dictionary<(int, int), Spot> Survey(Cave cave)
    {
        var roofed = new Dictionary<(int, int), Spot>();
        var open = new HashSet<(int, int)>();
        var (c0, r0) = Cell(cave.Origin.X - cave.Reach, cave.Origin.Z - cave.Reach);
        var (c1, r1) = Cell(cave.Origin.X + cave.Reach, cave.Origin.Z + cave.Reach);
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

    static void Survey(DigView[] digs, Dictionary<(int, int), Spot> spots, Func<float, float, float> ground)
    {
        var roofed = new Dictionary<(int, int), Spot>();
        var open = new HashSet<(int, int)>();
        // Pits and ramps are open to the sky, even where they cross a tunnel.
        foreach (var d in digs.Where(d => d.Started).OrderBy(d => d.Tunnel is null ? 0 : 1))
        {
            var tunnel = d.Tunnel;
            float covered = tunnel?.RoofStart(ground) ?? 0;
            for (int row = 0; row < d.Rows; row++)
                for (int column = 0; column < d.Columns; column++)
                {
                    var cell = (d.Column + column, d.Row + row);
                    var (x, z) = Position(cell.Item1, cell.Item2);
                    if (!d.IsOpenAt(new(x, z)) || open.Contains(cell) && tunnel is null) continue;
                    if (tunnel is null)
                    {
                        open.Add(cell);
                        continue;
                    }
                    float floor = tunnel.FloorAt(x, z), ceiling = MathF.Max(tunnel.Ceiling(x, z), floor + 30), above = ground(x, z);
                    bool roof = above >= ceiling || tunnel.Plan.ToShape(x, z).X >= covered && above > floor + 40;
                    if (roof && !open.Contains(cell))
                    {
                        if (!roofed.TryGetValue(cell, out var other) || other.Ceiling < ceiling) roofed[cell] = new(floor, ceiling, 0);
                    }
                    else if (!roof && !roofed.ContainsKey(cell)) open.Add(cell);
                }
        }
        foreach (var cell in open) spots.Remove(cell);
        Measure(roofed, open, spots);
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

        static IEnumerable<(int, int)> Around((int C, int R) p) => [(p.C + 1, p.R), (p.C - 1, p.R), (p.C, p.R + 1), (p.C, p.R - 1)];
    }

    #endregion

    #region Light and sight

    /// Daylight fades from the mouth inward; deeper in, only lamps, fires and lanterns count, at any hour.
    static void Darken(SightMap __instance, World world)
    {
        if (!Maps.TryGetValue(__instance, out var map) || map.Spots.Count == 0) return;
        var table = world.Characters;
        var inside = new List<(int Slot, Vector3 At, Spot Spot)>();
        for (int s = 0; s < __instance._count; s++)
        {
            // Someone in a house built inside a cave follows the rules of the house.
            var at = table.Previous[s].Position;
            if (table.Previous[s].Alive && __instance._place[s] < 0 && Under(map, at, out var spot)) inside.Add((s, at, spot));
        }
        if (inside.Count == 0) return;

        var carried = new List<(Vector3 At, WorldLight Light)>();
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

    /// Under the rock one sees as far as inside a building. Through the mouth, a guard still sees far outside.
    static void ShortSight(SightMap __instance, Vector3 eye, Vector3 at, ref float outdoor)
    {
        if (outdoor > SightMap.IndoorSight && Maps.TryGetValue(__instance, out var map) && Under(map, eye, out _) && Under(map, at, out _)) outdoor = SightMap.IndoorSight;
    }

    /// The simulation's ground is a trench with no roof: without this, whoever stands on the hill looks down into the base, and nobody controlled by the
    /// game needs a clear line to see through the mountain.
    static void RockHides(SightMap __instance, Vector3 eye, Vector3 at, ref float __result)
    {
        if (__result > 0 && Maps.TryGetValue(__instance, out var map) && (Under(map, eye, out _) || Under(map, at, out _)) && Blocked(map, eye, at)) __result = 0;
    }

    static bool Blocked(Map map, Vector3 eye, Vector3 at)
    {
        var from = eye + new Vector3(0, Eye, 0);
        var way = at + new Vector3(0, Body, 0) - from;
        int n = Math.Max(1, (int)MathF.Ceiling(way.Length() / (Step / 2)));
        for (int i = 1; i < n; i++)
        {
            var p = from + way * (i / (float)n);
            if (map.Spots.TryGetValue(Cell(p.X, p.Z), out var spot) && p.Y > spot.Ceiling || p.Y < map.World.Walkability.TerrainHeight(p.X, p.Z)) return true;
        }
        return false;
    }

    #endregion

    /// The weapon's indoors modifier: long blades have no room to swing, fists do.
    static void CloseQuarters(World world, int i, Fighter f, ref int __result)
    {
        if (__result == 0 && !world.Sight.Inside(i) && Under(world, world.Characters.Previous[i].Position))
            __result = (f.Weapon ?? f.Fists)?.Stats.IndoorsMod ?? 8;
    }

    /// Lamps work by day, no rain falls on crops and collectors, and no wind turns a generator.
    static void KeepDry(World world)
    {
        if (!Maps.TryGetValue(world.Sight, out var map) || map.Spots.Count == 0) return;
        foreach (var m in world.Machines.All)
        {
            if (world.Buildings.Find(m.Site) is not { Parent: null } site || !Under(map, site.Position + new Vector3(0, 4, 0), out _)
                || world.Offline.FrozenSite(world, m.Site)) continue;
            (m.Indoors, m.Rain) = (true, 0);
            if (m.Data.IsLight) m.Active = true;
            if (m.Data.IsWind) m.Wind = 0;
        }
    }
}
