using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// What a click would dig now. Reason: why it can't.
sealed record Target(Plan Plan, float Floor, Dig? Dig, string? Reason, float Rise = 0, DigView? Neighbor = null, Dig? Way = null, Tunnel? Stairs = null);

/// Builds a dig from the current terrain, both for the preview and on the server.
sealed class Planner(ModTerrain terrain, IReadOnlyList<DigView> digs, TerrainPatches? visible = null, NavWorld? paths = null, IReadOnlyList<Cave>? caves = null)
{
    const float Layer = 30; // 3 m; a pick hit goes down half of it
    internal const float MaxReach = 1500; // 150 m from the character
    internal const float MaxSlope = 35; // the game only walks slopes up to 40 degrees
    internal const float LowestFloor = 110; // water sits at 100
    const float Step = WorldLayout.SampleSpacing;

    internal static bool InWorld(Vector2 p) => MathF.Abs(p.X) < WorldLayout.WorldSize / 2 - Step
        && MathF.Abs(p.Y) < WorldLayout.WorldSize / 2 - Step;

    CaveGround? _ground;
    float Ground(Vector2 p) => visible is null ? terrain.HeightAt(p.X, p.Y) : (_ground ??= CaveGround.Of(terrain, visible)).HeightAt(p.X, p.Y);

    ushort[] Read(int column, int row, int columns, int rows)
    {
        if (visible is null) return terrain.ReadSamples(column, row, columns, rows);
        var ground = terrain.ReadBaseSamples(column, row, columns, rows);
        for (int z = 0; z < rows; z++)
            for (int x = 0; x < columns; x++)
                if (visible.TryGet(column + x, row + z, out ushort sample)) ground[z * columns + x] = sample;
        return ground;
    }

    internal static Vector2 ToGrid(Vector2 p)
    {
        var (column, line) = WorldLayout.ToSample(p.X, p.Y);
        var (x, z) = WorldLayout.FromSample((int)Math.Round(column), (int)Math.Round(line));
        return new((float)x, (float)z);
    }

    /// Links the digger's ground to the cursor's in a straight line, cutting and filling.
    Target AimRamp(Vector3 from, Vector3 at)
    {
        Vector2 a = new(from.X, from.Z), b = new(at.X, at.Z);
        float floor = Ground(a), to = Ground(b), far = MathF.Max(Vector2.Distance(a, b), 1), high = MathF.Abs(to - floor);
        var plan = new Plan(Shape.Ramp(far), a, (b - a) / far);
        float rise = (to - floor) / far, degrees = MathF.Atan(MathF.Abs(rise)) * 180 / MathF.PI;
        string? blocker = far < 36 ? "Point farther away" : far > MaxReach ? "Too far from the selected person"
            : MathF.Min(floor, to) < LowestFloor ? "Too deep: water would flood it"
            : UnderRock(plan) ? "Ramps are for the open: this one would cut through your tunnel"
            : degrees > MaxSlope ? $"{degrees:0}° is too steep: stand at least {MathF.Ceiling(high / MathF.Tan(MaxSlope * MathF.PI / 180) / 10):0} m away" : null;
        var dig = blocker is null ? Dig.Create("", plan, floor, false, Read, rise) : null;
        return new(plan, floor, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, rise);
    }

    /// Would it cross a tunnel where there is still mountain on top? The ramp is open to the sky, and would open the mountain too.
    bool UnderRock(Plan plan)
    {
        const float roof = 30;
        for (float x = 0; x <= plan.Shape.End; x += Step / 2)
            for (float y = -36; y <= 36; y += Step)
            {
                var m = plan.ToMap(new(x, y));
                if (digs.Any(o => o.Tunnel is { } t && t.InPlan(m.X, m.Y) && terrain.BaseHeightAt(m.X, m.Y) > t.FloorAt(m.X, m.Y) + roof)) return true;
            }
        return false;
    }

    static Vector2 Turned(Vector2 forward, int quarters) => quarters == 0 ? forward : Turned(new(-forward.Y, forward.X), quarters - 1);

    internal Target AimAt(Vector3 from, Vector2 point, Tool tool, int index, float scale, float tallness = 1, int turn = 0)
    {
        Vector3 at = new(point.X, 0, point.Y);
        if (tool == Tool.Ramp) return AimRamp(from, at);
        var shape = Shape.All[index].Scaled(scale, tool == Tool.Enter ? tallness : 1);
        var p = ToGrid(point);
        bool down = tool == Tool.Down;
        float floor;
        Vector2 forward;
        if (down)
        {
            forward = Turned(Plan.ForwardTo(from, at), turn);
            floor = Ground(p) - (index == 0 ? Layer / 2 : Layer);
        }
        else
        {
            // Goes in facing the wall; on nearly flat ground, the way the player is looking.
            Vector2 rise = new(Ground(p + new Vector2(Step, 0)) - Ground(p - new Vector2(Step, 0)), Ground(p + new Vector2(0, Step)) - Ground(p - new Vector2(0, Step)));
            Vector2 gaze = new(at.X - from.X, at.Z - from.Z);
            if (gaze.LengthSquared() > 1) gaze = Vector2.Normalize(gaze);
            var heading = gaze * 0.5f + (rise.Length() > Step ? Vector2.Normalize(rise) : Vector2.Zero);
            forward = Plan.ForwardTo(default, new(heading.X, 0, heading.Y));
            forward = Turned(forward, turn);

            // The mouth starts at the foot of the wall, not under the point aimed at: otherwise the dig would start buried.
            Vector2? Foot(float ledge)
            {
                var q = p;
                for (int n = 0; n < 24; n++, q -= forward * Step)
                    if (Ground(q) - Ground(q - forward * 2 * Step) < ledge) return q;
                return null;
            }
            if ((Foot(5) ?? Foot(13)) is not { } foot) return new(new(shape, p, forward), Ground(p), null, "Point lower, near the foot of the rock");
            p = foot;
            floor = Ground(p);
            for (int i = 0; i < 5 && Ground(p + forward * Step) - floor < 5; i++) p += forward * Step;
            if (shape.CircleRadius == 0)
                floor = Ground(p - forward * Step); // the center of the mouth is one terrain sample before the plan
            else
            {
                float ownFloor = Ground(new(from.X, from.Z));
                if (MathF.Abs(floor - ownFloor) <= 8) floor = ownFloor;
            }
            p += forward * MathF.Round(shape.CircleRadius * 0.6f / Step) * Step;
        }

        var plan = new Plan(shape, p, forward);
        Target Refuse(string reason) => new(plan, floor, null, reason);
        if (floor < LowestFloor) return Refuse("Too deep: water would flood it");
        // A tunnel dug from outside into a space that is higher or lower slopes to its floor: a second way in and out.
        if (!down && index == TunnelShape && Meeting(plan, floor) is var (edge, meets))
        {
            var way = plan with { Shape = Shape.Stairs(edge + Levels.Landing, scale) };
            float climb = meets - floor;
            if (MathF.Atan(MathF.Abs(climb) / MathF.Max(edge - Levels.Top, 1)) * 180 / MathF.PI > MaxSlope) return Refuse(TooSteepIn);
            if (Check(way, floor, false, climb) is { } no) return new(way, floor, null, no);
            if (Dig.Create("", way, floor, false, Read, climb) is not { } entry) return Refuse("Nothing left to dig here");
            if (!Even(entry)) return Refuse(TooSteepIn);
            if (!Leads(entry)) return Refuse("Too steep in front: people can't walk up to this spot");
            return Cuts(entry) ? Refuse(CutsOff) : new(way, floor, entry, null, climb);
        }
        if (Check(plan, floor, down) is { } reason) return Refuse(reason);
        if (Dig.Create("", plan, floor, down, Read) is not { } dig) return Refuse("Nothing left to dig here");
        if (!down && !Leads(dig)) return Refuse("Too steep in front: people can't walk up to this spot");
        return Cuts(dig) ? Refuse(CutsOff) : new(plan, floor, dig, null);
    }

    const int TunnelShape = 1;
    internal const string TooSteepIn = "Too steep to reach the space inside: use a bigger size and start farther from it";

    /// Is there no step on the way, up to the space it opens into? The floor of a cave rises and falls by itself.
    bool Even(Dig way)
    {
        float most = Step * MathF.Tan(MaxSlope * MathF.PI / 180);
        foreach (float aside in (float[])[-Step, 0, Step])
        {
            float? last = null;
            for (float x = -Step; x <= way.Plan.Shape.End - Step; x += Step)
            {
                var m = way.Plan.ToMap(new(x, aside));
                float height = way.Digs(m) ? MathF.Min(Ground(m), way.FloorAt(m)) : Ground(m);
                if (last is { } before && MathF.Abs(height - before) > most) return false;
                last = height;
            }
        }
        return true;
    }

    /// Where a tunnel that goes straight in from this mouth meets a finished dig or a cave with its floor at another height, and that floor. null when it meets none,
    /// or one on the same level, which needs no slope.
    (float Edge, float Floor)? Meeting(Plan plan, float floor)
    {
        float beside = plan.Shape.HalfWidthAt(0) + Step / 2;
        for (float x = Levels.Top + Step; x <= plan.Shape.End; x += Step)
        {
            // A wall that is not straight touches one side of the tunnel first: the slope ends there, or a step would be left beside it.
            float? touched = null;
            for (float y = -beside; y <= beside && touched is null; y += Step / 2) touched = FloorIn(x, y) ?? FloorIn(x - Step / 2, y);
            if (touched is not { } found) continue;
            // And from there on it has to be open where people walk.
            foreach (var (ahead, aside) in ((float, float)[])[(Step, 0), (Levels.Landing, 0), (Levels.Landing, Step), (Levels.Landing, -Step)])
                if (FloorIn(x + ahead, aside) is not { } next || MathF.Abs(next - found) > 5) return null;
            return MathF.Abs(found - floor) <= 1 ? null : (x, found);
        }
        return null;

        float? FloorIn(float x, float y = 0)
        {
            var m = plan.ToMap(new(x, y));
            foreach (var o in digs)
                if (o is { Finished: true, Downward: false, IsRamp: false, Below: null, Breach: null, Tunnel: { } space } && o.IsOpenAt(m) && space.InPlan(m.X, m.Y)) return space.FloorAt(m.X, m.Y);
            foreach (var c in (caves ?? []).Where(o => !o.IsTown))
                if (Vector2.DistanceSquared(m, new(c.Origin.X, c.Origin.Z)) < c.Reach * c.Reach && c.InPlan(m.X, m.Y)) return c.FloorAt(m.X, m.Y);
            return null;
        }
    }

    const string CutsOff = "This would cut the only way to part of the land";
    bool Cuts(Dig dig) => paths is not null && Route.Cuts(paths, dig, digs);

    /// Can people walk from the mouth to open ground? The game makes paths from one terrain point in two, cut into triangles, and only over the edges
    /// between two of them that are not too steep. On a mountain the ground in front may be a cliff: the dig would open onto nothing.
    bool Leads(Dig dig)
    {
        const int step = 2, cells = 48, side = cells + 1; // 86 m to each side of the mouth
        float flat = MathF.Cos(40 * MathF.PI / 180);
        var plan = dig.Plan;
        var mouth = plan.ToMap(new(plan.Shape.Start, 0));
        var (c, r) = WorldLayout.ToSample(mouth.X, mouth.Y);
        int First(double middle) => Math.Clamp((int)middle - cells, 0, WorldLayout.HeightmapSize - 1 - cells * step) / step * step;
        int column = First(c), row = First(r);
        var ground = Read(column, row, cells * step + 1, cells * step + 1);
        var points = new Vector3[side * side];
        for (int i = 0; i < points.Length; i++)
        {
            int dx = i % side * step, dz = i / side * step;
            var (x, z) = WorldLayout.FromSample(column + dx, row + dz);
            Vector2 p = new((float)x, (float)z);
            float height = WorldLayout.RawToHeight(ground[dz * (cells * step + 1) + dx]);
            points[i] = new(p.X, dig.Digs(p) ? MathF.Min(height, dig.FloorAt(p)) : height, p.Y);
        }

        // Triangles 2n and 2n + 1 share the diagonal of cell n.
        (int A, int B, int C) Corners(int t)
        {
            int a = t / 2 / cells * side + t / 2 % cells;
            return t % 2 == 0 ? (a, a + side, a + side + 1) : (a, a + side + 1, a + 1);
        }
        bool Walkable(int t)
        {
            var (a, b, d) = Corners(t);
            return MathF.Abs(Vector3.Normalize(Vector3.Cross(points[b] - points[a], points[d] - points[a])).Y) >= flat;
        }
        Vector2 Ahead(int t)
        {
            var (a, b, d) = Corners(t);
            var middle = (points[a] + points[b] + points[d]) / 3;
            return plan.ToShape(middle.X, middle.Z);
        }

        var seen = new bool[cells * cells * 2];
        var queue = new Queue<int>();
        float doorstep = plan.Shape.Start + plan.Shape.Outward + 36;
        void Enter(int t)
        {
            // Not through the dig itself: it may come out on the other side of the mountain.
            if (seen[t] || !Walkable(t) || Ahead(t) is var p && p.X > doorstep && plan.Shape.Contains(p, 9)) return;
            seen[t] = true;
            queue.Enqueue(t);
        }
        for (int t = 0; t < seen.Length; t++)
            if (Ahead(t) is var p && p.X <= doorstep && p.X > -plan.Setback + plan.Shape.Start - 9 && MathF.Abs(p.Y) <= plan.Shape.HalfWidthAt(MathF.Max(p.X, plan.Shape.Start)) + 9) Enter(t);
        while (queue.TryDequeue(out int t))
        {
            int n = t / 2, i = n % cells, j = n / cells;
            if (i == 0 || j == 0 || i == cells - 1 || j == cells - 1) return true;
            Enter(t ^ 1);
            Enter(t % 2 == 0 ? 2 * (n + cells) + 1 : 2 * (n - cells));
            Enter(t % 2 == 0 ? 2 * (n - 1) + 1 : 2 * (n + 1));
        }
        return false;
    }

    internal Target AimBelow(Vector2 point, int index, float scale, DigView? upper, int owner)
    {
        var shape = Shape.All[index].Scaled(scale);
        var center = ToGrid(point);
        var middle = upper is null ? center : FloorLink.Center(upper.Plan);
        Vector2 forward = Plan.ForwardTo(new(middle.X, 0, middle.Y), new(center.X, 0, center.Y));
        var plan = new Plan(shape, center - forward * ((shape.Start + shape.End) / 2), forward);
        float floor = WorldLayout.RawToHeight(WorldLayout.HeightToRaw((upper?.Floor ?? Ground(center)) - FloorLink.Depth));
        Target Refuse(string reason) => new(plan, floor, null, reason, Neighbor: upper);

        if (upper is not { Finished: true, Started: true, Below: null, Breach: null, IsRamp: false } || upper.Owner != owner)
            return Refuse("Point near a finished excavation of your faction");
        if (floor < LowestFloor) return Refuse("Too deep: water would flood it");

        // Keep the run parallel to the terrain grid and in line with the cursor.
        Vector2 head = ToGrid(center + forward * Vector2.Dot(middle - center, forward));
        Vector2 station = head - forward * FloorLink.Landing;
        float distance = Vector2.Dot(center - head, forward), run = Run();
        // From the middle of the room the ramp backs up towards the far wall until people can walk it.
        while (upper is not null && (run <= 0 || Slope() > MaxSlope) && AtUpper(station - forward * Step))
        {
            (head, station, distance) = (head - forward * Step, station - forward * Step, distance + Step);
            run = Run();
        }
        float Run() => MathF.Floor((distance - FloorLink.Landing) / Step) * Step;
        float Slope() => MathF.Atan((upper!.Floor - floor) / run) * 180 / MathF.PI;
        if (run <= 0 || Slope() > MaxSlope)
            return Refuse("This room is too small for a ramp to the floor below: point at the end of a longer one");
        if (distance > FloorLink.MaxDistance) return Refuse("Move closer to the upper excavation");
        if (!AtUpper(station) || !AtUpper(head - forward * Step))
            return Refuse("Line up the ramp with a clear floor in the upper excavation");

        var link = new FloorLink(upper!.Id, head, run, upper.Floor);
        float half = shape.CircleRadius > 0 ? shape.CircleRadius : shape.Boxes.Max(b => b.HalfWidth);
        if (!InWorld(station) || !InWorld(plan.ToMap(new(shape.Start, -half))) || !InWorld(plan.ToMap(new(shape.Start, half)))
            || !InWorld(plan.ToMap(new(shape.End, -half))) || !InWorld(plan.ToMap(new(shape.End, half))))
            return Refuse("Too close to the edge of the map");
        if (digs.Any(d => d.Id != upper.Id && (d.Below?.Parent == upper.Id
            || FloorLink.Intersects(plan, link, d))))
            return Refuse("The lower excavation or ramp would cut into another dig");

        Vector2 side = new(-forward.Y, forward.X);
        for (float x = 0; x <= run + FloorLink.Landing; x += Step)
            foreach (float offset in new[] { -Step, 0, Step })
            {
                var p = head + forward * x + side * offset;
                if (Ground(p) < link.Grade(p, forward, floor) - 2)
                    return Refuse("Move the ramp away from the drop in the ground");
            }
        return Dig.Create("", plan, floor, true, Read, below: link) is { } dig
            ? new(plan, floor, dig, null, Neighbor: upper) : Refuse("Nothing left to dig here");

        bool AtUpper(Vector2 p) => upper!.IsOpenAt(p) && MathF.Abs(Ground(p) - upper.Floor) <= 3;
    }

    /// Why the plan does not work there; null when it does.
    string? Check(Plan plan, float floor, bool down, float rise = 0)
    {
        var f = plan.Shape;
        if (!InWorld(plan.Origin) || !InWorld(plan.ToMap(new(plan.Shape.End, 0)))) return "Too close to the edge of the map";
        if (!down)
        {
            float high = 0;
            for (float x = MathF.Max(f.Start, 0); x <= f.End; x += Step) high = MathF.Max(high, Ground(plan.ToMap(new(x, 0))));
            if (high < floor + 40) return plan.Link > 0 ? "Not enough rock on this side" : "No rock wall here: point at one, or press Tab to dig down";
            if (f.Tallness > 1 && !Roofed(plan, floor, rise)) return "The mountain is too low here for that roof";
            int points = 0, repeated = 0;
            var tunnels = digs.Where(o => !o.Downward && !o.IsRamp).ToArray();
            for (float x = f.Start; x <= f.End; x += Step)
                for (float y = -f.Reach; y <= f.Reach; y += Step)
                {
                    if (!f.Contains(new(x, y))) continue;
                    var m = plan.ToMap(new(x, y));
                    points++;
                    if (!tunnels.Any(o => o.Covers(m, 0))) continue;
                    if (tunnels.Any(o => MathF.Abs(o.FloorAt(m) - (Levels.Slope(plan, floor, rise)?.At(x, floor) ?? floor)) > 1 && o.Covers(m, 0))) return "This would break into another dig at a different level";
                    repeated++;
                }
            if (repeated > points * 0.7f) return "This spot is already part of your base";
            var slope = Levels.Slope(plan, floor, rise);
            if (Stones.Blocks(plan, x => slope?.At(x, floor) ?? floor)) return "One of the map's huge rocks is in the way";
        }
        return null;
    }

    /// A taller roof needs mountain over it all the way from where it starts: a low hill would open holes in it.
    bool Roofed(Plan plan, float floor, float rise = 0)
    {
        const float crust = 10;
        var whole = new Tunnel(plan, floor, plan.Shape.End + 4, Ramp: Levels.Slope(plan, floor, rise));
        float High(float x, float z) => Ground(new(x, z));
        for (float x = whole.RoofStart(High); x <= plan.Shape.End; x += Step)
        {
            var (wide, high) = whole.Section(x);
            if (high <= 18) continue;
            float middle = whole.Ceiling(plan.ToMap(new(x, 0)).X, plan.ToMap(new(x, 0)).Y) - high;
            // On a slope the side of the roof comes out before the middle does.
            foreach (float side in (float[])[-0.9f, -0.6f, -0.3f, 0, 0.3f, 0.6f, 0.9f])
            {
                var m = plan.ToMap(new(x, side * wide));
                if (terrain.BaseHeightAt(m.X, m.Y) < middle + high * MathF.Sqrt(1 - side * side) + crust) return false;
            }
        }
        return whole.RoofStart(High) < plan.Shape.End;
    }

    internal Target? Snap(DigView neighbor, Vector2 point, Tool tool, int index, float scale, float tallness = 1)
    {
        bool down = tool == Tool.Down;
        if (tool == Tool.Ramp || neighbor.IsRamp || down && !neighbor.Downward
            || Vector2.Distance(point, neighbor.Plan.Origin) > neighbor.Plan.Shape.Reach + Snapping.Range
            || Snapping.Find(neighbor, point, Shape.All[index].Scaled(scale, down ? 1 : tallness), ToGrid) is not { } found) return null;
        var plan = down ? found.Plan with { Link = 0 } : found.Plan;
        float floor = neighbor.JoinFloor;
        string? blocker = neighbor.Finished && !neighbor.IsOpenAt(plan.Access) ? "That part was never dug" : Check(plan, floor, down);
        var dig = blocker is null ? Dig.Create("", plan, floor, down, Read) : null;
        if (dig is not null && Cuts(dig)) (dig, blocker) = (null, CutsOff);
        return new(plan, floor, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, 0, neighbor);
    }

    /// A room one level up or down, with the stairs or the ramp that leads to it.
    internal Target? SnapLevel(DigView neighbor, Vector2 point, int index, float scale, float tallness, int level, int turn = 0)
    {
        var shape = Shape.All[index].Scaled(scale, tallness);
        if (neighbor.IsRamp || neighbor.Downward || Vector2.Distance(point, neighbor.Plan.Origin) > neighbor.Plan.Shape.Reach + Levels.Range
            || Snapping.Find(neighbor, point, Shape.Stairs(Levels.Shortest, Levels.Widths[turn]), ToGrid, Levels.Range) is not { } found) return null;
        float floor = neighbor.JoinFloor, rise = level * Levels.Height, to = WorldLayout.RawToHeight(WorldLayout.HeightToRaw(floor + rise));
        rise = to - floor;
        var way = found.Plan with { Shape = Shape.Stairs(Levels.Length(found.Distance, shape), Levels.Widths[turn]) };
        var plan = new Plan(shape, ToGrid(way.ToMap(new(way.Shape.End - 10, 0))) + way.Forward * shape.Outward, way.Forward, 0, 18);
        var stairs = new Tunnel(way, floor, 0, Ramp: Levels.Slope(way, floor, rise));
        string? blocker = neighbor.Finished && !neighbor.IsOpenAt(way.Access) ? "That part was never dug"
            : to < LowestFloor ? "Too deep: water would flood it"
            : Check(way, floor, false, rise) ?? Check(plan, to, false)
            ?? (Roofed(way, floor, rise) && Roofed(plan, to) ? null : "The mountain is too low here for another level");
        var passage = blocker is null ? Dig.Create("", way, floor, false, Read, rise) : null;
        var dig = passage is null ? null : Dig.Create("", plan, to, false, Read);
        if (dig is not null && (Cuts(passage!) || Cuts(dig))) (dig, blocker) = (null, CutsOff);
        return new(plan, to, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, 0, neighbor, dig is null ? null : passage, stairs);
    }
}
