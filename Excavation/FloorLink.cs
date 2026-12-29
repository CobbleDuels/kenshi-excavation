using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// Geometry agreed by the server. Plan.Forward is also the direction down the ramp.
public sealed record FloorLink(string Parent, Vector2 Head, float Run, float Upper)
{
    internal const float Depth = 72, Landing = 36, MaxDistance = 450;
    internal const float RampHalf = 45, CutHalf = 72;
    const float HalfThickness = 2, Step = 18;

    internal static Vector2 Center(Plan plan) => plan.ToMap(new((plan.Shape.Start + plan.Shape.End) / 2, 0));
    internal Vector2 Station(Vector2 forward) => Head - forward * Landing;
    internal Plan Ramp(Vector2 forward) => new(Shape.Ramp(Run), Head, forward);
    internal Plan Cut(Vector2 forward) => new(new Shape(Shape.RampName, [new(Step, Run + Landing, CutHalf)]), Head, forward);

    internal bool Opens(Vector2 p, Vector2 forward, float margin = 0)
    {
        var local = Local(p, forward);
        return local.X > 0 && local.X < Run + Landing && MathF.Abs(local.Y) < RampHalf + margin;
    }

    internal float Grade(Vector2 p, Vector2 forward, float low)
    {
        var local = Local(p, forward);
        // Keep a continuous strip of terrain at the top wherever the room extends behind the ramp.
        // A short raised lip leaves the ramp and the lower room in a disconnected Recast region.
        return local.X <= Run && MathF.Abs(local.Y) <= RampHalf + Step / 2 + 0.5f
            ? float.Lerp(Upper, low, Math.Clamp(local.X / Run, 0, 1)) : low;
    }

    const float Lid = Depth - 12;

    /// One shape per length. Shapes compare their boxes by reference, and a new one every frame would make the view link all the caves again every frame.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<float, Shape> Ways = [];

    /// What is seen of the room below and of the way down: rock carved like that of any other piece. The way down opens the floor above it.
    internal static IEnumerable<(string Id, Tunnel Piece)> Carved(DigView dig)
    {
        if (dig is not { Below: { } link, Started: true }) yield break;
        yield return (dig.Id, new(dig.Plan with { Link = 1 }, dig.Floor, dig.Plan.Shape.End + 4, Lid: Lid));
        float end = link.Run + Landing;
        yield return (dig.Id + "-way", new(new(Ways.GetOrAdd(end, x => new("Way down", [new(0, x, RampHalf)])), link.Head, dig.Plan.Forward, 0, 1), link.Upper, end + 4,
            Ramp: new(0, link.Run, dig.Floor)));
    }

    Vector2 Local(Vector2 p, Vector2 forward)
    {
        var d = p - Head;
        return new(Vector2.Dot(d, forward), Vector2.Dot(d, new(-forward.Y, forward.X)));
    }

    internal static bool Intersects(Plan plan, FloorLink link, DigView other) =>
        DigWork.Meets(plan, other.Plan) || DigWork.Meets(link.Cut(plan.Forward), other.Plan)
        || other.Below is { } floor && (DigWork.Meets(plan, floor.Cut(other.Plan.Forward))
            || DigWork.Meets(link.Cut(plan.Forward), floor.Cut(other.Plan.Forward)));

    internal static FloorLink Read(BinaryReader r) => new(r.ReadString(), new(r.ReadSingle(), r.ReadSingle()), r.ReadSingle(), r.ReadSingle());

    internal void Write(BinaryWriter w)
    {
        w.Write(Parent);
        w.Write(Head.X);
        w.Write(Head.Y);
        w.Write(Run);
        w.Write(Upper);
    }

    internal NavBox RampBox(Vector2 forward, float low)
    {
        float depth = Upper - low;
        var axis = new Vector3(-forward.Y, 0, forward.X);
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-forward.Y, forward.X));
        var rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis, -MathF.Atan2(depth, Run)) * yaw);
        var mid = Head + forward * (Run / 2);
        Vector3 top = new(mid.X, (Upper + low) / 2, mid.Y);
        return new(top - Vector3.Transform(Vector3.UnitY * HalfThickness, rotation), rotation,
            new(float.Hypot(Run, depth) / 2, HalfThickness, RampHalf), true);
    }

    internal NavBox[] Slabs(DigView lower, DigView parent)
    {
        // Merge runs of neighboring terrain samples into rectangles. Keep their edges on the same grid,
        // and carry the upper floor to the edge of the cut where it joins the remaining terrain.
        var rectangles = new List<(int Left, int Right, int Top, int Bottom)>();
        var active = new Dictionary<(int Left, int Right), int>();
        for (int row = lower.Row - 1; row <= lower.Row + lower.Rows; row++)
        {
            var next = new Dictionary<(int, int), int>();
            for (int col = lower.Column - 1; col <= lower.Column + lower.Columns;)
            {
                if (!SlabAt(col, row)) { col++; continue; }
                int left = col++;
                while (col <= lower.Column + lower.Columns && SlabAt(col, row)) col++;
                var span = (left, col - 1);
                if (active.TryGetValue(span, out int i))
                {
                    var rect = rectangles[i];
                    rectangles[i] = (rect.Left, rect.Right, rect.Top, row);
                    next.Add(span, i);
                }
                else
                {
                    next.Add(span, rectangles.Count);
                    rectangles.Add((left, col - 1, row, row));
                }
            }
            active = next;
        }
        return [.. rectangles.Select(r =>
        {
            var a = Point(r.Left, r.Top);
            var b = Point(r.Right, r.Bottom);
            Vector2 p = (a + b) / 2, half = Vector2.Abs(b - a) / 2 + new Vector2(Step / 2);
            return new NavBox(new(p.X, Upper - HalfThickness, p.Y), Quaternion.Identity, new(half.X, HalfThickness, half.Y), true);
        })];

        bool SlabAt(int col, int row)
        {
            var p = Point(col, row);
            var local = Local(p, lower.Plan.Forward);
            if (!parent.IsOpenAt(p) || local.X <= Run + Landing && MathF.Abs(local.Y) <= RampHalf + Step / 2 + 0.5f) return false;
            return lower.IsOpenAt(p) || lower.IsOpenAt(Point(col - 1, row)) || lower.IsOpenAt(Point(col + 1, row))
                || lower.IsOpenAt(Point(col, row - 1)) || lower.IsOpenAt(Point(col, row + 1));
        }
    }

    static Vector2 Point(int column, int row)
    {
        var (x, z) = WorldLayout.FromSample(column, row);
        return new((float)x, (float)z);
    }
}
