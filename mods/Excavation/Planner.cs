using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;

namespace Excavation;

/// What a click would dig now. Reason: why it can't.
sealed record Target(Plan Plan, float Floor, Dig? Dig, string? Reason, float Rise = 0, DigView? Neighbor = null);

/// Builds a dig from the current terrain, both for the preview and on the server.
sealed class Planner(ModTerrain terrain, IReadOnlyList<DigView> digs, TerrainPatches? visible = null)
{
    const float Layer = 30; // 3 m; a pick hit goes down half of it
    internal const float MaxReach = 1500; // 150 m from the character
    internal const float MaxSlope = 35; // the game only walks slopes up to 40 degrees
    internal const float LowestFloor = 110; // water sits at 100
    const float Step = 18;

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
            : degrees > MaxSlope ? $"{degrees:0}° is too steep: stand at least {MathF.Ceiling(high / MathF.Tan(MaxSlope * MathF.PI / 180) / 10):0} m away" : null;
        var dig = blocker is null ? Dig.Create("", plan, floor, false, Read, rise) : null;
        return new(plan, floor, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, rise);
    }

    internal Target AimAt(Vector3 from, Vector2 point, Tool tool, int index, float scale)
    {
        Vector3 at = new(point.X, 0, point.Y);
        if (tool == Tool.Ramp) return AimRamp(from, at);
        var shape = Shape.All[index].Scaled(scale);
        var p = ToGrid(point);
        bool down = tool == Tool.Down;
        float floor;
        Vector2 forward;
        if (down)
        {
            forward = Plan.ForwardTo(from, at);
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
            float ownFloor = Ground(new(from.X, from.Z));
            if (MathF.Abs(floor - ownFloor) <= 8) floor = ownFloor; // lines up with the digger's own floor
            p += forward * MathF.Round(shape.CircleRadius * 0.6f / Step) * Step;
        }

        var plan = new Plan(shape, p, forward);
        Target Refuse(string reason) => new(plan, floor, null, reason);
        if (floor < LowestFloor) return Refuse("Too deep: water would flood it");
        if (Check(plan, floor, down) is { } reason) return Refuse(reason);
        return Dig.Create("", plan, floor, down, Read) is { } dig ? new(plan, floor, dig, null) : Refuse("Nothing left to dig here");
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
        float distance = Vector2.Dot(center - head, forward);
        float run = MathF.Floor((distance - FloorLink.Landing) / Step) * Step;
        if (run <= 0 || MathF.Atan((upper.Floor - floor) / run) > MaxSlope * MathF.PI / 180)
            return Refuse("Too steep for a ramp: move it further out");
        if (distance > FloorLink.MaxDistance) return Refuse("Move closer to the upper excavation");
        if (!AtUpper(station) || !AtUpper(head - forward * Step))
            return Refuse("Line up the ramp with a clear floor in the upper excavation");

        var link = new FloorLink(upper.Id, head, run, upper.Floor);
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

        bool AtUpper(Vector2 p) => upper.IsOpenAt(p) && MathF.Abs(Ground(p) - upper.Floor) <= 3;
    }

    /// Why the plan does not work there; null when it does.
    string? Check(Plan plan, float floor, bool down)
    {
        var f = plan.Shape;
        if (!InWorld(plan.Origin) || !InWorld(plan.ToMap(new(plan.Shape.End, 0)))) return "Too close to the edge of the map";
        if (!down)
        {
            float high = 0;
            for (float x = MathF.Max(f.Start, 0); x <= f.End; x += Step) high = MathF.Max(high, Ground(plan.ToMap(new(x, 0))));
            if (high < floor + 40) return plan.Link > 0 ? "Not enough rock on this side" : "No rock wall here: point at one, or press Tab to dig down";
            int points = 0, repeated = 0;
            var tunnels = digs.Where(o => !o.Downward && !o.IsRamp).ToArray();
            for (float x = f.Start; x <= f.End; x += Step)
                for (float y = -f.Reach; y <= f.Reach; y += Step)
                {
                    if (!f.Contains(new(x, y))) continue;
                    var m = plan.ToMap(new(x, y));
                    points++;
                    if (!tunnels.Any(o => o.Covers(m, 0))) continue;
                    if (tunnels.Any(o => MathF.Abs(o.Floor - floor) > 1 && o.Covers(m, 0))) return "This would break into another dig at a different level";
                    repeated++;
                }
            if (repeated > points * 0.7f) return "This spot is already part of your base";
        }
        return null;
    }

    internal Target? Snap(DigView neighbor, Vector2 point, Tool tool, int index, float scale)
    {
        bool down = tool == Tool.Down;
        if (tool == Tool.Ramp || neighbor.IsRamp || down && !neighbor.Downward
            || Vector2.Distance(point, neighbor.Plan.Origin) > neighbor.Plan.Shape.Reach + Snapping.Range
            || Snapping.Find(neighbor, point, Shape.All[index].Scaled(scale), ToGrid) is not { } found) return null;
        var plan = down ? found.Plan with { Link = 0 } : found.Plan;
        float floor = neighbor.Floor;
        string? blocker = neighbor.Finished && !neighbor.IsOpenAt(plan.Access) ? "That part was never dug" : Check(plan, floor, down);
        var dig = blocker is null ? Dig.Create("", plan, floor, down, Read) : null;
        return new(plan, floor, dig, dig is null ? blocker ?? "Nothing left to dig here" : null, 0, neighbor);
    }
}
