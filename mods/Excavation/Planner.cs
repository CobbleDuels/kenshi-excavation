using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;

namespace Excavation;

/// What a click would dig now. Reason: why it can't.
sealed record Target(Plan Plan, float Floor, Dig? Dig, string? Reason, float Rise = 0, DigView? Neighbor = null, Dig? Way = null, Tunnel? Stairs = null);

/// Builds a dig from the current terrain, both for the preview and on the server.
sealed class Planner(ModTerrain terrain, IReadOnlyList<DigView> digs, TerrainPatches? visible = null)
{
    const float Layer = 30; // 3 m; a pick hit goes down half of it
    internal const float MaxReach = 1500; // 150 m from the character
    internal const float MaxSlope = 35; // the game only walks slopes up to 40 degrees
    const float LowestFloor = 110; // water sits at 100
    const float Step = WorldLayout.SampleSpacing;

    internal static bool InWorld(Vector2 p) => MathF.Abs(p.X) < WorldLayout.WorldSize / 2 - Step
        && MathF.Abs(p.Y) < WorldLayout.WorldSize / 2 - Step;

    float Ground(Vector2 p) => visible is null ? terrain.HeightAt(p.X, p.Y) : terrain._host.Patched.HeightAt(p.X, p.Y, visible);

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
        if (Check(plan, floor, down) is { } reason) return Refuse(reason);
        return Dig.Create("", plan, floor, down, Read) is { } dig ? new(plan, floor, dig, null) : Refuse("Nothing left to dig here");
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
        return new(plan, floor, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, 0, neighbor);
    }

    /// A room one level up or down, with the stairs or the ramp that leads to it.
    internal Target? SnapLevel(DigView neighbor, Vector2 point, int index, float scale, float tallness, int level)
    {
        var shape = Shape.All[index].Scaled(scale, tallness);
        if (neighbor.IsRamp || neighbor.Downward || Vector2.Distance(point, neighbor.Plan.Origin) > neighbor.Plan.Shape.Reach + Levels.Range
            || Snapping.Find(neighbor, point, Shape.Stairs(Levels.Shortest), ToGrid, Levels.Range) is not { } found) return null;
        float floor = neighbor.JoinFloor, rise = level * Levels.Height, to = WorldLayout.RawToHeight(WorldLayout.HeightToRaw(floor + rise));
        rise = to - floor;
        var way = found.Plan with { Shape = Shape.Stairs(Levels.Length(found.Distance, shape)) };
        var plan = new Plan(shape, ToGrid(way.ToMap(new(way.Shape.End - 10, 0))) + way.Forward * shape.Outward, way.Forward, 0, 18);
        var stairs = new Tunnel(way, floor, 0, Ramp: Levels.Slope(way, floor, rise));
        string? blocker = neighbor.Finished && !neighbor.IsOpenAt(way.Access) ? "That part was never dug"
            : to < LowestFloor ? "Too deep: water would flood it"
            : Check(way, floor, false, rise) ?? Check(plan, to, false)
            ?? (Roofed(way, floor, rise) && Roofed(plan, to) ? null : "The mountain is too low here for another level");
        var passage = blocker is null ? Dig.Create("", way, floor, false, Read, rise) : null;
        var dig = passage is null ? null : Dig.Create("", plan, to, false, Read);
        return new(plan, to, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, 0, neighbor, dig is null ? null : passage, stairs);
    }
}
