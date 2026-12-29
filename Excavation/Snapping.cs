using System.Numerics;

namespace Excavation;

/// How a new shape sticks to the wall of another: same floor, facing out of the wall pointed at.
public static class Snapping
{
    internal const float Range = 130; // how far past its reach a shape is still a candidate to snap to
    const float Far = 110, Inside = 45; // how far from the wall the cursor still picks it, from outside and from inside

    /// The wall closest to a map point, and the plan of the new shape coming out of it. null: far from all of them.
    public static (Plan Plan, float Distance)? Find(DigView neighbor, Vector2 point, Shape fresh, Func<Vector2, Vector2> toGrid, float far = Far)
    {
        var a = neighbor.Plan;
        var f = a.Shape;
        var p = a.ToShape(point.X, point.Y);
        float half = fresh.CircleRadius > 0 ? fresh.CircleRadius * 0.8f : fresh.HalfWidthAt(0); // half the width of the passage
        (Plan Plan, float Distance)? best = null;

        if (f.CircleRadius > 0)
        {
            float limit = f.CircleRadius * 0.9f;
            foreach (var outside in (Vector2[])(neighbor.Downward ? [new(1, 0), new(0, 1), new(0, -1), new(-1, 0)] : [new(1, 0), new(0, 1), new(0, -1)]))
                Try(outside, -limit, limit, s => MathF.Sqrt(f.CircleRadius * f.CircleRadius - MathF.Pow(MathF.Min(MathF.Abs(s) + half, limit), 2)), 27);
        }
        else
        {
            foreach (var c in f.IsStairs ? [] : f.Boxes)
                foreach (float side in (float[])[1, -1])
                    Try(new(0, side), c.X0, c.X1, _ => c.HalfWidth, Math.Clamp(c.HalfWidth * 0.6f, 27, 45));
            Try(new(1, 0), -f.Boxes[^1].HalfWidth, f.Boxes[^1].HalfWidth, _ => f.End, 27);
            // A pit has no mouth: its fourth side is a wall too.
            if (neighbor.Downward) Try(new(-1, 0), -f.Boxes[0].HalfWidth, f.Boxes[0].HalfWidth, _ => -f.Start, 27);
        }
        return best;

        void Try(Vector2 outside, float from, float to, Func<float, float> wall, float link)
        {
            Vector2 alongside = new(outside.Y == 0 ? 0 : 1, outside.Y == 0 ? 1 : 0);
            float s = Vector2.Dot(p, alongside);
            if (s < from - 20 || s > to + 20) return;
            bool available = to - from > 2 * half;
            s = available ? Math.Clamp(s, from + half, to - half) : (from + to) / 2;
            float distance = Vector2.Dot(p, outside) - wall(s);
            if (distance > far || distance < -Inside || best is { } m && MathF.Abs(distance) >= m.Distance) return;
            // Slightly inside the neighbor: the terrain grid rounds, and the two have to touch.
            var origin = toGrid(a.ToMap(outside * (wall(s) - 10) + alongside * s));
            var forward = a.ToMap(outside) - a.Origin;
            forward = new(MathF.Round(forward.X), MathF.Round(forward.Y));
            best = (new(fresh, origin + forward * fresh.Outward, forward, 0, to - from >= 2 * half - 1 ? link : 18), MathF.Abs(distance));
        }
    }

    /// Where the cursor ray meets the floor plane of this dig.
    public static Vector2? OnFloor(DigView o, Vector3 eye, Vector3 heading)
    {
        float t = (o.JoinFloor - eye.Y) / heading.Y;
        return t is > 0 and < 20000 ? new(eye.X + heading.X * t, eye.Z + heading.Z * t) : null;
    }
}
