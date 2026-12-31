using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Game.Building;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// A building too big for the space it is placed in gets a hall of its own: the mountain opens around it, joined to the room or cave it stands in.
/// Where the mountain is too low, or the floor too uneven, the hall goes deeper and slopes lead down to it: the building ends up wholly under the ground.
/// The hall belongs to the building. When that is gone and nothing is left inside, the rock closes again.
static class Halls
{
    const string Prefix = "hall:"; // before the building's id, where other digs keep who planned them
    const float Small = 60; // furniture and machines this size fit anywhere people walk
    const float Walkway = 24; // floor left free around the building
    const float Margin = 4, Crust = 10, Foundation = 10, Step = WorldLayout.SampleSpacing;
    const float Tallest = 12;
    const float MaxStep = 14; // between two points of the terrain, still a slope people climb
    const int Choices = 12; // halls looked at before giving up
    internal const float Deepest = 252;
    const float Lowest = 110; // water sits at 100
    const int MostWays = 3;
    internal const string TooLow = "The mountain is too low here for this building", Uneven = "The cave floor drops too much here for this building",
        CutsPassage = "This would cut off the cave's sloping passage: turn it or move it";

    internal static string? BuildingOf(string? planner) => planner?.StartsWith(Prefix, StringComparison.Ordinal) == true ? planner[Prefix.Length..] : null;
    internal static string PlannerOf(string building) => Prefix + building;

    /// Dig: what has to open, null when it already fits or can't. Reason: why it can't.
    internal readonly record struct Fit(Dig? Dig, string? Reason, Dig[]? Ways = null)
    {
        internal IEnumerable<Dig> All => Dig is null ? [] : [Dig, .. Ways ?? []];
    }

    /// Walls and gates are meant to touch the rock.
    static bool Wants(BuildingBuildData b, BuildingFootprint f) => !b.IsWallGate && !b.LinksTogether && b.WallSubsections.Count == 0
        && !b.Category.Equals("WALLS", StringComparison.OrdinalIgnoreCase)
        && (f.YMax > Small || f.Bounds.Max.X - f.Bounds.Min.X > Small || f.Bounds.Max.Y - f.Bounds.Min.Y > Small);

    internal static Fit Find(string building, BuildingFootprint footprint, Vector2 at, float? height, Quaternion rotation, DigView[] digs, Cave[] caves,
        Func<int, int, int, int, ushort[]> read, Func<float, float, float> mountain, Func<int, bool> share, Vector3[] buildings)
    {
        ICavity[] open = [.. digs.Where(d => !d.Plan.Shape.IsStairs).Select(d => d.Tunnel).OfType<Tunnel>(), .. caves];
        bool Stands(ICavity c) => c.InPlan(at.X, at.Y) && (height is not { } y || c.FloorAt(at.X, at.Y) - y is > -30 and < Deepest + 30);
        if (open.Where(Stands).OrderBy(c => height is { } y ? MathF.Round(MathF.Abs(c.FloorAt(at.X, at.Y) - y) / 30) : 0).ThenBy(c => c is Tunnel ? 0 : 1).FirstOrDefault() is not { } home) return default;
        float floor = home.FloorAt(at.X, at.Y);
        if (mountain(at.X, at.Y) < floor + 30) return default; // the mouth is open to the sky

        var hull = footprint.Place(new(at.X, floor, at.Y), rotation);
        if (hull.Length < 3) return default;
        // What only brushes the rock was never a problem: the corners of the plan say more than the building fills.
        bool rock = false;
        float dip = 0;
        foreach (var corner in hull.Append(at))
        {
            var p = Vector2.Lerp(at, corner, 0.85f);
            if (mountain(p.X, p.Y) < floor + 30) return default;
            foreach (var c in open)
                if (c.InPlan(p.X, p.Y) && c.FloorAt(p.X, p.Y) is var low && c.Inside(new(p.X, low + 4, p.Y)) > 0) dip = MathF.Max(dip, floor - low);
            foreach (float y in (float[])[8, footprint.YMax * 0.5f, footprint.YMax * 0.92f])
                rock |= y >= 8 && !Array.Exists(open, c => c.Inside(new(p.X, floor + y, p.Y)) > 0);
        }
        if (!rock) return default;
        // Digging levels what is higher; what is lower has to be within reach of the building's own foundations.
        bool uneven = dip > Foundation + MathF.Max(0, -footprint.YMin), sunk = height is { } placed && placed < floor - 9;

        Vector2 min = new(hull.Min(p => p.X), hull.Min(p => p.Y)), max = new(hull.Max(p => p.X), hull.Max(p => p.Y));
        var corners = hull.Select(p => p + Vector2.Normalize(p - at) * Margin).ToArray();
        var around = hull.Select(p => p + new Vector2(MathF.Sign(p.X - (min.X + max.X) / 2), MathF.Sign(p.Y - (min.Y + max.Y) / 2)) * Walkway).ToArray();
        var halls = new List<(Tunnel Hall, float Cost)>();
        string? reason = null;
        if (uneven) reason = Uneven;
        foreach (bool slides in uneven || sunk ? [] : (bool[])[false, true])
        {
            halls.Clear();
            foreach (var forward in (Vector2[])[new(1, 0), new(-1, 0), new(0, 1), new(0, -1)])
                foreach (var shape in Shape.AroundBuildings)
                    Fitting(shape, forward, slides);

            // The least rock first; when the mountain or something else is in the way, the next one.
            bool cuts = false;
            foreach (var (hall, _) in halls.OrderBy(h => h.Cost).Take(Choices))
            {
                if (Blocker(hall, home, digs, caves, mountain, share) is not { } blocked) return new(Dig.Hall(PlannerOf(building), hall.Plan, floor, read), null);
                cuts |= blocked == CutsPassage;
                reason ??= blocked;
            }
            if (!cuts) break; // sliding it a little only helps with a passage
        }
        return Deeper() ?? new(null, reason ?? TooLow);

        // The same halls, as deep as each needs for the mountain to cover it, with slopes from the floor there was.
        Fit? Deeper()
        {
            if (halls.Count == 0)
                foreach (var forward in (Vector2[])[new(1, 0), new(-1, 0), new(0, 1), new(0, -1)])
                    foreach (var shape in Shape.AroundBuildings)
                        Fitting(shape, forward, false);
            Ground? ground = null;
            // A rough look at the mountain puts them in order; only those tried are measured in full.
            foreach (var (hall, rough, _) in halls.OrderBy(h => h.Cost).Take(4 * Choices).Select(h => (h.Hall, Depth: height is { } y && sunk ? floor - y : Depth(h.Hall, 4), h.Cost)).Where(h => h.Depth <= Deepest)
                .OrderBy(h => h.Cost * (1 + h.Depth / 100)).Take(Choices))
            {
                float depth = height is not null && sunk ? rough : Depth(hall, 1);
                if (depth > Deepest) continue;
                float bottom = WorldLayout.RawToHeight(WorldLayout.HeightToRaw(floor - depth));
                if (bottom < Lowest) continue;
                var low = hall with { Floor = bottom };
                if (Blocker(low, home, digs, caves, mountain, share, floor) is { } blocked && blocked != CutsPassage) continue;
                if (depth > 1 && Array.Exists(buildings, b => low.InPlan(b.X, b.Z) && b.Y > bottom + 9)) continue;
                ground ??= new(at, open);
                if (ground.Join(low, floor, mountain, buildings, digs, share) is not { } ways)
                {
                    reason = CutsPassage;
                    continue;
                }
                return new(Dig.Hall(PlannerOf(building), low.Plan, bottom, read), null, [.. ways.Select(w => Dig.Hall(PlannerOf(building), w.Plan, w.Floor, read, w.Ramp!.Value.Floor - w.Floor))]);
            }
            return null;
        }

        float Depth(Tunnel hall, int coarse)
        {
            float missing = MathF.Max(uneven ? dip : 0, Missing(hall, mountain, coarse));
            return missing <= 0 ? 0 : MathF.Ceiling(missing / Step) * Step;
        }

        void Fitting(Shape kind, Vector2 forward, bool slides)
        {
            float width = 2 * kind.Boxes[0].HalfWidth, longer = kind.End / width;
            bool alongX = forward.X != 0;
            float length = alongX ? max.X - min.X : max.Y - min.Y, across = alongX ? max.Y - min.Y : max.X - min.X, tallest = Tallest;
            // Sides in steps of 36: walls fall on the terrain's own points.
            float side = MathF.Max(72, MathF.Ceiling(MathF.Max(across, length / longer) / 36) * 36);
            for (float most = side + 36 * 6; side <= most; side += 36)
            {
                float end = side * longer;
                var middle = Planner.ToGrid((min + max) / 2 - forward * (end / 2 - 9));
                float low = MathF.Max(1, MathF.Floor((footprint.YMax + Margin) / Tunnel.RoofOf(kind.Scaled(side / width)) * 4) / 4), least = tallest;
                // It slides as far as it has room to spare, to leave a passage alone.
                int spareAlong = (int)((end - length) / 2 / Step), spareAcross = (int)((side - across) / 2 / Step);
                foreach (int along in Slides(slides ? spareAlong : 0))
                    foreach (int aside in Slides(slides ? spareAcross : 0))
                    {
                        var origin = middle + (forward * along + new Vector2(-forward.Y, forward.X) * aside) * Step;
                        for (float tall = low; tall <= tallest; tall += 0.25f)
                        {
                            var hall = new Tunnel(new(kind.Scaled(side / width, tall), origin, forward, 18, 18), floor, end + 4);
                            if (!Array.TrueForAll(around, p => hall.Inside(new(p.X, floor + 2, p.Y)) > 0) || !Array.TrueForAll(corners, p => hall.Inside(new(p.X, floor + footprint.YMax / 2, p.Y)) > 0
                                && hall.Inside(new(p.X, floor + footprint.YMax + Margin, p.Y)) > 0)) continue;
                            // It starts where there is space already: that end is flat, the other one rounds off.
                            int ends = 0, inside = 0;
                            for (float y = -side / 2; y <= side / 2; y += Step, ends++)
                                if (hall.Plan.ToMap(new(0, y)) is var p && Array.Exists(open, c => c.Inside(new(p.X, floor + 10, p.Y)) > 0)) inside++;
                            halls.Add((hall, side * end * tall * (1 - 0.02f * inside / ends)));
                            least = MathF.Min(least, tall);
                            break;
                        }
                    }
                tallest = least; // a wider one is only worth it when no taller
            }
        }

        static int[] Slides(int spare) => spare < 1 ? [0] : spare == 1 ? [0, 1, -1] : [0, spare, -spare];
    }

    /// How much rock is missing over the roof; none when negative.
    static float Missing(Tunnel hall, Func<float, float, float> mountain, int coarse = 1)
    {
        float most = float.MinValue;
        for (float x = 0; x <= hall.Plan.Shape.End; x += Step * coarse)
        {
            var (wide, high) = hall.Section(x);
            for (float side = -1; side <= 1; side += coarse > 1 ? 0.5f : 0.2f)
            {
                var p = hall.Plan.ToMap(new(x, side * wide));
                float roof = hall.Ceiling(p.X, p.Y) - high + high * MathF.Sqrt(MathF.Max(0, 1 - side * side));
                most = MathF.Max(most, roof + Crust - mountain(p.X, p.Y));
            }
        }
        return most;
    }

    /// Above: the floor a deeper hall is dug from, whose rooms it may cut into.
    static string? Blocker(Tunnel hall, ICavity home, DigView[] digs, Cave[] caves, Func<float, float, float> mountain, Func<int, bool> share, float? above = null)
    {
        var plan = hall.Plan;
        float end = plan.Shape.End, half = plan.Shape.Boxes[0].HalfWidth;
        if (!Planner.InWorld(plan.Origin) || !Planner.InWorld(plan.ToMap(new(end, 0)))) return "Too close to the edge of the map";
        if (Missing(hall, mountain) > 0) return TooLow;
        foreach (var d in digs)
        {
            if (!DigWork.Meets(plan, d.Plan)) continue;
            if (!share(d.Owner)) return DigWork.Foreign;
            if (d.Downward || d.IsRamp) return "An open pit is in the way";
            for (float x = 0; x <= end; x += Step / 2)
                for (float y = -half; y <= half; y += Step / 2)
                    if (plan.ToMap(new(x, y)) is var p && d.Covers(p, 9) && MathF.Abs(d.FloorAt(p) - hall.Floor) > 1 && !(above is { } from && MathF.Abs(d.FloorAt(p) - from) <= 1))
                        return "Another level of your base is in the way";
        }
        foreach (var cave in caves)
            if (!ReferenceEquals(cave, home) && DigWork.Meets(plan, cave))
                for (float x = 0; x <= end; x += Step)
                    for (float y = -half; y <= half; y += Step)
                        if (plan.ToMap(new(x, y)) is var p && cave.InPlan(p.X, p.Y) && MathF.Abs(cave.FloorAt(p.X, p.Y) - hall.Floor) > 15) return DigWork.CaveInTheWay;
        if (Array.Exists(caves, c => Ore.AmountIn(c) > 0 && hall.InPlan(c.DeadEnd.X, c.DeadEnd.Z))) return "The ore of this cave is in the way";
        if (Ore.InTheWay(plan, hall.Floor)) return Ore.MineFirst;
        // Where a cave goes on past the hall, people have to be able to step from one floor to the other.
        foreach (var cave in caves)
        {
            if (!DigWork.Meets(plan, cave)) continue;
            for (float x = -Step / 2; x <= end + Step / 2; x += Step / 2)
                if (Cut(cave, x, half + Step / 2) || Cut(cave, x, -half - Step / 2)) return CutsPassage;
            for (float y = -half; y <= half; y += Step / 2)
                if (Cut(cave, -Step / 2, y) || Cut(cave, end + Step / 2, y)) return CutsPassage;
        }
        return Stones.Blocks(plan, _ => hall.Floor) ? "One of the map's huge rocks is in the way" : null;

        bool Cut(Cave cave, float x, float y) => plan.ToMap(new(x, y)) is var p && cave.InPlan(p.X, p.Y) && cave.FloorAt(p.X, p.Y) is var other
            && cave.Inside(new(p.X, other + 4, p.Y)) > 6 && MathF.Abs(other - hall.Floor) > MaxStep;
    }

    /// The floors around a building as people walk them, a point every terrain sample, to know that nobody is cut off by a deeper hall.
    sealed class Ground
    {
        const int Radius = 36, Side = 2 * Radius + 1, Natural = 24, Slack = 8; // a few corners left over between two pieces don't matter
        readonly Vector2 _center;
        readonly float[] _before = new float[Side * Side];
        readonly bool[] _reached;
        readonly int[] _mouths; // the first point under the rock of every way in from outside

        public Ground(Vector2 at, ICavity[] open)
        {
            _center = Planner.ToGrid(at);
            for (int i = 0; i < _before.Length; i++)
            {
                var p = Point(i);
                float low = float.NaN;
                foreach (var c in open)
                    if (c.InPlan(p.X, p.Y) && c.FloorAt(p.X, p.Y) is var floor && !(floor >= low) && c.Inside(new(p.X, floor + 4, p.Y)) > 0) low = floor;
                _before[i] = low;
            }
            _reached = Walk(_before, Nearest(_before));
            _mouths = [.. open.Select(c => c.Entrance).OfType<(Vector2 Point, Vector2 Forward)>().Select(e => Enumerable.Range(0, 12).Select(n => CellOf(e.Point + e.Forward * n * Step / 2))
                .FirstOrDefault(i => i >= 0 && _reached[i], -1)).Where(i => i >= 0).Distinct()];
        }

        int CellOf(Vector2 p)
        {
            var cell = (p - _center) / Step;
            int x = (int)MathF.Round(cell.X) + Radius, z = (int)MathF.Round(cell.Y) + Radius;
            return x is >= 0 and < Side && z is >= 0 and < Side ? z * Side + x : -1;
        }

        Vector2 Point(int i) => _center + new Vector2(i % Side - Radius, i / Side - Radius) * Step;

        static int Nearest(float[] floors) => Enumerable.Range(0, floors.Length).Where(i => !float.IsNaN(floors[i]))
            .MinBy(i => (i % Side - Radius) * (i % Side - Radius) + (i / Side - Radius) * (i / Side - Radius));

        // A slope the cave always had is walked on even where it is steeper than what the mod would make.
        bool[] Walk(float[] floors, int from)
        {
            var seen = new bool[floors.Length];
            var queue = new Queue<int>([from]);
            seen[from] = !float.IsNaN(floors[from]);
            while (queue.TryDequeue(out int i))
            {
                if (i % Side > 0) Go(i - 1);
                if (i % Side < Side - 1) Go(i + 1);
                if (i >= Side) Go(i - Side);
                if (i < Side * (Side - 1)) Go(i + Side);
                void Go(int n)
                {
                    if (seen[n] || !(MathF.Abs(floors[n] - floors[i]) <= (floors[n] == _before[n] && floors[i] == _before[i] ? Natural : MaxStep))) return;
                    seen[n] = true;
                    queue.Enqueue(n);
                }
            }
            return seen;
        }

        float[] With(float[] floors, Tunnel piece)
        {
            var after = (float[])floors.Clone();
            var corners = piece.Corners.Select(p => (p - _center) / Step).ToArray();
            int x0 = Math.Max((int)corners.Min(p => p.X) + Radius - 1, 0), x1 = Math.Min((int)corners.Max(p => p.X) + Radius + 1, Side - 1);
            int z0 = Math.Max((int)corners.Min(p => p.Y) + Radius - 1, 0), z1 = Math.Min((int)corners.Max(p => p.Y) + Radius + 1, Side - 1);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    if (Point(z * Side + x) is var p && piece.InPlan(p.X, p.Y) && piece.FloorAt(p.X, p.Y) is var floor && !(floor >= after[z * Side + x])) after[z * Side + x] = floor;
            return after;
        }

        /// How many of the points people could walk to are out of reach now, and whether the hall can be left at all.
        int Lost(float[] floors, Tunnel hall)
        {
            var seen = Walk(floors, Nearest(floors));
            int lost = 0, left = 0;
            for (int i = 0; i < seen.Length; i++)
            {
                if (!_reached[i] || floors[i] != _before[i]) continue;
                if (seen[i]) left++;
                else lost++;
            }
            // However few points are left of it, nobody loses the way out.
            foreach (int i in _mouths)
                if (!seen[i] || floors[i] != _before[i]) lost += 1000;
            return left > 0 ? lost : int.MaxValue;
        }

        /// The slopes that keep the hall joined to every place around it; null when no way does.
        public List<Tunnel>? Join(Tunnel hall, float above, Func<float, float, float> mountain, Vector3[] buildings, DigView[] digs, Func<int, bool> share)
        {
            var ways = new List<Tunnel>();
            var floors = With(_before, hall);
            int lost = Lost(floors, hall);
            List<Tunnel> choices = lost <= Slack ? [] : [.. Slopes()];
            while (lost > Slack)
            {
                (Tunnel Way, float[] Floors, int Lost)? best = null;
                foreach (var way in choices)
                    if (With(floors, way) is var after && Lost(after, hall) is var still && still < (best?.Lost ?? lost)) best = (way, after, still);
                if (best is not { } found || ways.Count == MostWays) return null;
                choices.Remove(found.Way);
                if (Stones.Blocks(found.Way.Plan, x => found.Way.Ramp!.Value.At(x, found.Way.Floor))) continue; // slow to find out, so only for the one that would be dug
                ways.Add(found.Way);
                (floors, lost) = (found.Floors, found.Lost);
            }
            return ways;

            IEnumerable<Tunnel> Slopes()
            {
                var plan = hall.Plan;
                float end = plan.Shape.End, half = plan.Shape.Boxes[0].HalfWidth;
                var across = new Vector2(-plan.Forward.Y, plan.Forward.X);
                foreach (var (edge, outward, room) in ((Vector2, Vector2, float)[])[(new(0, 0), -plan.Forward, half), (new(end, 0), plan.Forward, half),
                    (new(end / 2, half), across, end / 2), (new(end / 2, -half), -across, end / 2)])
                {
                    var side = new Vector2(-outward.Y, outward.X);
                    int most = (int)((room - 45) / Step);
                    for (int n = 0; n <= 2 * most; n++)
                    {
                        var foot = Planner.ToGrid(plan.ToMap(edge) + side * ((n + 1) / 2 * (n % 2 == 0 ? 1 : -1)) * Step) - outward * Step;
                        // As steep as the stairs between levels at most, then gentler ones where there is room.
                        foreach (float gentle in (float[])[1, 1.5f])
                        {
                            float length = MathF.Ceiling((MathF.Abs(above - hall.Floor) / 0.65f * gentle + Levels.Top + Levels.Landing) / Step) * Step;
                            var start = foot + outward * length;
                            if (FloorOf(start) is not { } top || Math.Abs(top - hall.Floor) / (length - Levels.Top - Levels.Landing) > 0.7f) continue;
                            top = WorldLayout.RawToHeight(WorldLayout.HeightToRaw(top));
                            var shape = new Plan(Shape.Stairs(length), start, -outward, 18, 18);
                            var way = new Tunnel(shape, top, length + 4, Ramp: Levels.Slope(shape, top, hall.Floor - top));
                            if (Missing(way, mountain) > 0 || Array.Exists(buildings, b => way.InPlan(b.X, b.Z) && MathF.Abs(b.Y - way.FloorAt(b.X, b.Z)) > 3)
                                || Array.Exists(digs, d => DigWork.Meets(shape, d.Plan) && (!share(d.Owner) || d.Downward || d.IsRamp))) continue;
                            yield return way;
                            break;
                        }
                    }
                }
            }
        }

        float? FloorOf(Vector2 p)
        {
            return CellOf(p) is >= 0 and var i && _reached[i] ? _before[i] : null;
        }
    }

    static ModContext _c = null!;
    static readonly Lazy<Meitou.Content.GameInstall?> Found = new(Meitou.Content.GameInstall.Locate);

    /// The folder of the game, null until it is known. When the game no longer tells, it is looked for the way the game does.
    internal static Meitou.Content.GameInstall? Install =>
        Hooks.Run("the game's own folder", ((Meitou.Content.GameInstall?)null, false), static () => (_c?.Terrain._host.Install, true)) is (var folder, true) ? folder : Found.Value;

    static Lazy<BuildingFootprints>? _footprints;
    static Lazy<Meitou.Simulation.Navigation.NavDoorGeometry>? _doors;

    static Task? _townAssets;
    static readonly object TownAssetsGate = new();
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<(BuildingFootprint? Size, Meitou.Simulation.Locks.DoorSpot[] Doors)>>> TownLots = new();

    internal static Task<(BuildingFootprint? Size, Meitou.Simulation.Locks.DoorSpot[] Doors)> TownLot(string record) =>
        TownLots.GetOrAdd(record, static id => new(() => Task.Run(() => (TownSizeOf(id), TownDoors(id))))).Value;

    /// Read the town buildings once an install is available.
    internal static Task? TownAssets
    {
        get
        {
            if (Install is null) return null;
            lock (TownAssetsGate) return _townAssets ??= Task.Run(() =>
            {
                foreach (string record in TownPlan.Records)
                {
                    TownSizeOf(record);
                    TownDoors(record);
                }
                foreach (string record in TownFurnishing.Records) TownSizeOf(record);
            });
        }
    }

    static readonly ConcurrentDictionary<string, BuildingBuildData?> BuildDataCache = new(StringComparer.Ordinal);

    internal static void Prepare(ModContext c)
    {
        _c = c;
        _townAssets = null;
        TownLots.Clear();
        BuildDataCache.Clear();
        _footprints = new(() => new(Install!, c.Data, null));
        _doors = new(() => new(Install!, c.Data));
    }

    /// The size of a building that may need a hall; null for the rest.
    internal static BuildingFootprint? SizeOf(string record) => BuildData(record) is { } data && _footprints!.Value.Wait(record) is { } f && Wants(data, f) ? f : null;

    /// Any building's size, once the game has it.
    internal static BuildingFootprint? Measure(string record) => _footprints!.Value.Wait(record);

    internal static BuildingFootprint? TownSizeOf(string record)
    {
        if (Install is null || _c.Data.Find(record) is not { Type: Meitou.Data.Fcs.FcsRecordType.Building }) return null;
        try { return Measure(record); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Meitou.Data.Ogre.OgreFormatException)
        {
            return null;
        }
    }

    internal static Meitou.Simulation.Locks.DoorSpot[] TownDoors(string record)
    {
        if (Install is null) return [];
        try { return Doors(record).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Meitou.Data.Ogre.OgreFormatException)
        {
            return [];
        }
    }
    internal static BuildingBuildData? BuildData(string record) =>
        BuildDataCache.GetOrAdd(record, static id => _c.Data.Find(id) is { } r ? BuildingBuildData.From(r) : null);
    internal static IReadOnlyList<(Vector3[] Vertices, int[] Indices)> Walls(string record) => _footprints!.Value.Mesh(record, false);
    /// The doors of a building, seen from its own origin.
    internal static IEnumerable<Meitou.Simulation.Locks.DoorSpot> Doors(string record) =>
        Enumerable.Range(0, _c.Data.Find(record)?.GetReferences("doors").Count ?? 0).Select(i => _doors!.Value.Spot(record, i)).OfType<Meitou.Simulation.Locks.DoorSpot>();
    /// The corners of what the game measures against the ground, seen from the building's origin: floors, which stay over it, and foundations, which stay in it.
    internal static (bool Above, Vector3[] Corners)[] Feet(BuildingBuildData b, Vector3 at)
    {
        if (_c.Data.Find(b.Id) is not { } record) return [];
        var feet = new List<(bool, Vector3[])>();
        foreach (var part in WorldObjectLayout.Building(_c.Data, record, "excavation:" + b.Id, Vector3.Zero, Quaternion.Identity, new BuildingState { SeedPosition = at }))
            if (part.Source.GetBool("affects footprint") && _footprints!.Value.PartBounds(part.MeshPath) is var (min, max))
            {
                float y = part.Source.GetFloat("footprint vertical") * b.Scale;
                var node = part.Transform.Translation;
                Vector3 Corner(float x, float z) => new Vector3(x * b.Scale, y, z * b.Scale) + node;
                feet.Add((part.Source.GetBool("above ground"), [Corner(min.X, min.Z), Corner(max.X, min.Z), Corner(max.X, max.Z), Corner(min.X, max.Z)]));
            }
        return [.. feet];
    }
    internal static float Mountain(float x, float z) => _c.Terrain.BaseHeightAt(x, z);

    #region While placing

    static (string Building, Vector2 At, float Yaw, DigView[] Digs, Cave[] Caves)? _asked;
    static Fit _answer;
    static Tunnel? _opening;
    static Tunnel[] _ways = [];
    static Vector3[] _buildings = [];
    static (int World, long Revision) _standingAt = (-1, -1);
    static long _until, _rest;
    static Func<int, bool> _share = _ => true;

    internal static void InstallRules(ModContext c)
    {
        Hooks.Part(c, "BuildMode.PlaceGhost", () => Hooks.Patch(c, typeof(BuildMode), "PlaceGhost", prefix: new(typeof(Halls), nameof(BeforeGhost))));
        Hooks.Part(c, "BuildMode.GhostTilt", () => Hooks.Patch(c, typeof(BuildMode), "GhostTilt", prefix: new(typeof(Halls), nameof(BeforeTilt))));
        Hooks.Part(c, "AgentOrders.ControlBuildQuery", () => Hooks.Patch(c, typeof(Meitou.Game.DevTools.Agents.AgentOrders), "ControlBuildQuery", prefix: new(typeof(Halls), nameof(BeforeQuery))));
        Hooks.Part(c, "PlacementCheck.Settle", () => Hooks.Patch(c, typeof(PlacementCheck), nameof(PlacementCheck.Settle), prefix: new(typeof(Halls), nameof(BeforeSettle))));
        c.AddPlacementRule(new() { Waive = Explain, Refuse = ask => Ask(ask).Reason ?? Set(ask.Building, ask.Position, ask.Yaw, ask.Parent is not null || ask.WallPiece) });
    }

    /// The game sees the rock around the ghost as steep ground: when there is a better reason, that is the one shown.
    static bool Explain(PlacementAsk ask, PlacementFailure failure) => failure == PlacementFailure.NotLevel && (Ask(ask).Reason is not null || Fused.Opening is not null
        || Set(ask.Building, ask.Position, ask.Yaw, ask.Parent is not null || ask.WallPiece) is not null);

    internal static void Friends(Func<int, bool> share) => _share = share;

    /// What stands around, for the preview: a deeper hall must not take the ground from under it.
    internal static void Standing(WorldSnapshot snapshot, int worldNumber)
    {
        if (_standingAt == (worldNumber, snapshot.BuildingsRevision)) return;
        _standingAt = (worldNumber, snapshot.BuildingsRevision);
        _buildings = [.. snapshot.Buildings.Select(b => b.Position)];
    }

    /// Whether a building stands within that distance, counting its size roughly.
    internal static bool Near(Vector3 at, float reach) => Array.Exists(_buildings, b => MathF.Abs(b.Y - at.Y) < 60 && Vector2.Distance(new(b.X, b.Z), new(at.X, at.Z)) < reach);

    /// What will open around the building in hand. The ground under it already counts as open, so it stands level on the floor of the hall.
    internal static Tunnel? Opening => Environment.TickCount64 < _until ? _opening : null;
    internal static Tunnel[] Ways => Opening is null ? [] : _ways;

    const float Drawn = 70; // a gate this close to a mouth goes to the middle of it

    /// A gate held over the mouth of a cave stands across it by itself, its outer face to the outside.
    static void BeforeGhost(BuildMode __instance, BuildingBuildData __1, ref Vector3 __3)
    {
        if (!__1.IsWallGate || CaveView.OnTop || CaveView.MouthNear(new(__3.X, __3.Z), Drawn) is not { } mouth || Measure(__1.Id) is not { } size) return;
        var (at, yaw) = Fused.Across(size, mouth.Point, mouth.Forward, Fused.Facing(__1.Id, mouth.Forward, __instance._ghostYaw));
        __instance._ghostYaw = yaw;
        __3 = new(at.X, __3.Y, at.Y);
    }

    /// The ghost leans with the ground and finds its height before any rule is asked: by then it has to know that the rock beside it will give way.
    static void BeforeTilt(BuildMode __instance, BuildingBuildData __1, Vector3? __3, Vector2 __4)
    {
        bool open = Opening is not null || Fused.Opening is not null;
        Footing.Tilt = __instance._ghostTilt;
        Ask(__1, new(__4.X, 0, __4.Y), __instance._ghostYaw, __3 is not null);
        if (!open && (Opening is not null || Fused.Opening is not null)) __instance._ghostLift = 0; // what it climbed over the rock on the way here
    }

    static void BeforeQuery(BuildingBuildData __1, float __2, float __3, float __4) => Ask(__1, new(__2, 0, __3), __4 * MathF.PI / 180, false);

    static void BeforeSettle(PlacementQuery q) => Ask(q.Building, q.Position, q.Yaw, q.Carrier is not null || q.WallPiece);

    static Fit Ask(PlacementAsk ask) => Ask(ask.Building, ask.Position, ask.Yaw, ask.Parent is not null || ask.WallPiece);

    /// On a slope, outside: the mountain opens just for the building.
    static string? Set(BuildingBuildData building, Vector3 position, float yaw, bool attached)
    {
        if (attached || CaveView.OnTop || Opening is not null)
        {
            Fused.Forget();
            return null;
        }
        return Fused.Ask(building, new(position.X, position.Z), yaw);
    }

    static Fit Ask(BuildingBuildData building, Vector3 position, float yaw, bool attached)
    {
        var fit = Fitting(building, position, yaw, attached);
        Set(building, position, yaw, attached);
        return fit;
    }

    static Fit Fitting(BuildingBuildData building, Vector3 position, float yaw, bool attached)
    {
        var at = new Vector2(position.X, position.Z);
        if (attached || CaveView.OnTop)
        {
            _opening = null;
            return default;
        }
        var (digs, caves) = CaveView.Spaces;
        var key = (building.Id, at, yaw, digs, caves);
        // A hard one takes a good part of a second: with the mouse on the move the last answer holds for a while.
        bool still = _asked is { } last && last.Building == building.Id && last.Yaw == yaw && last.Digs == digs && last.Caves == caves
            && Vector2.Distance(last.At, at) < 30 && Environment.TickCount64 < _rest;
        if (_asked != key && !still)
        {
            long began = Environment.TickCount64;
            _answer = SizeOf(building.Id) is { } shape
                ? Find("", shape, at, null, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw), digs, caves, _c.Terrain.ReadSamples, _c.Terrain.BaseHeightAt, _share, _buildings) : default;
            _asked = key;
            _opening = _answer.Dig?.Tunnel;
            _ways = [.. (_answer.Ways ?? []).Select(w => w.Tunnel).OfType<Tunnel>()];
            long now = Environment.TickCount64;
            _rest = now + 3 * (now - began);
        }
        _until = Environment.TickCount64 + 400;
        return _answer;
    }

    #endregion
}

public sealed partial class DigWork
{
    readonly HashSet<string> _fitted = []; // the buildings already looked at
    long _hallsRev = -1;
    bool _hallsPending; // a pass stopped at a cap with work left: keep resuming on the cadence even if no stamp changed

    /// Opens the halls new buildings need and closes those of buildings that are gone.
    bool UpdateHalls(World world)
    {
        bool changed = false;
        if (world.Tick % 60 == 0)
        {
            foreach (var pieces in _digs.Where(d => d.Building is { } id && world.Buildings.Find(id) is null).GroupBy(d => d.Building).ToArray())
                // The slopes stay for as long as the hall does.
                foreach (var hall in pieces.OrderBy(d => d.Plan.Shape.IsStairs))
                {
                    if (!Fill(world, hall.Owner, hall, "closed", quiet: true)) break;
                    changed = true;
                }
            if (_fitted.Count > world.Buildings.All.Count + 64)
                _fitted.RemoveWhere(id => world.Buildings.Find(id) is null);
        }
        if (world.Tick % 60 == 0) Unfuse(world);
        if (_landed.Count > 0) Settle(world);
        if (world.Tick % 10 != 0) return changed;
        long rev = BuildingStamp.Of(world, tickBucket: 30);
        if (rev == _hallsRev && !_hallsPending) return changed;

        DigView[]? views = null;
        bool capped = false;
        foreach (var b in world.Buildings.All)
        {
            // A house of a town that somebody bought was always there: its land stays as the map has it.
            if (b.LevelPlacement is not null || b.TownBuilt || b.Stowed || b.Carried is not null || b.Container is not null || !_fitted.Add(b.Id) || _digs.Exists(d => d.Building == b.Id)) continue;
            var at = new Vector2(b.Position.X, b.Position.Z);
            if (!_digs.Exists(d => d.Covers(at, 9)) && !Array.Exists(Caves, c => c.InPlan(at.X, at.Y)) || Halls.SizeOf(b.Record) is not { } shape)
            {
                Fuse(world, b);
                continue;
            }
            views ??= [.. _digs.Select(d => d.View())];
            var fit = Halls.Find(b.Id, shape, at, b.Position.Y, b.Rotation, views, Caves, terrain.ReadSamples, terrain.BaseHeightAt, other => Share(world, b.Owner, other),
                [.. world.Buildings.All.Where(o => o != b && !o.Stowed && o.Carried is null).Select(o => o.Position)]);
            if (fit.Dig is null)
            {
                Fuse(world, b);
                continue;
            }
            var pieces = fit.All.ToArray();
            if (pieces.Any(piece => Caves.Any(c => c.IsTown && Meets(piece.Plan, c))))
            {
                Notice(world, b.Owner, "The rock cannot be opened into an underground town");
                continue;
            }
            if (_digs.Count + pieces.Length > Net.MaxDigs || world.Terrain.Patches.Count + _digs.Count(o => !o.Started) + pieces.Length > WorldTerrain.MaxPatches)
            {
                Notice(world, b.Owner, "The land can't take more digs");
                _fitted.Remove(b.Id); // this building was not fitted: retry it once room frees up
                capped = true;
                break;
            }
            foreach (var piece in pieces)
            {
                piece.Id = (++_lastId).ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
                piece.Owner = b.Owner;
                _digs.Add(piece);
                if (piece.HasSoil) QueueCut(world, piece.Terrain(), piece.Id);
            }
            Notice(world, b.Owner, $"The rock opened to make room for {b.Name}");
            (views, changed) = (null, true);
        }
        if (capped) _hallsPending = true;
        else
        {
            _hallsPending = false;
            _hallsRev = rev;
        }
        return changed;
    }
}
