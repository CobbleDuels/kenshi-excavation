using System.Numerics;

namespace Excavation;

/// Going up or down inside the mountain: a sloped passage out of a wall, level at both ends, and the new room at its far end.
/// Close to the wall it comes out as steep as people can walk, farther away as a gentle ramp: where the player points sets the angle.
static class Levels
{
    internal const float Height = 108; // from one floor to the next: the usual roof and some rock fit between them
    internal const float Top = 18, Landing = 36; // level ground at each end; without it the paths of the two floors don't join
    internal const float Shortest = 216, Longest = 648;
    /// How wide the passage is, for each turn of the key that turns a shape: here the shape already faces away from the wall.
    internal static readonly float[] Widths = [1, 1.4f, 1.8f, 0.6f];
    internal const float Range = Longest + 200; // how far from the wall a room on another level can be placed

    internal static BreachRamp? Slope(Plan plan, float floor, float rise) =>
        plan.Shape.IsStairs ? new(Top, plan.Shape.End - Landing, floor + rise) : null;

    /// The passage that leaves the space the room needs where the player points.
    internal static float Length(float distance, Shape room) =>
        Math.Clamp(MathF.Round((distance - (room.End - room.Start) / 2) / 18) * 18, Shortest, Longest);

    internal static float Degrees(float length, float rise = Height) => MathF.Atan(MathF.Abs(rise) / (length - Top - Landing)) * 180 / MathF.PI;

    internal static bool IsFlight(Shape shape) => shape.IsStairs && Degrees(shape.End) > 25;

    /// Draw stone treads inside the tunnel while preserving the continuous walkable slope.
    internal static Mesh Treads(Tunnel tunnel)
    {
        var mesh = new Mesh();
        if (!IsFlight(tunnel.Plan.Shape) || tunnel.Ramp is not { } ramp) return mesh;
        const int count = 18;
        float run = (tunnel.Plan.Shape.End - Landing - Top) / count;
        float rise = (ramp.Floor - tunnel.Floor) / count;
        bool up = rise > 0;
        var forward = new Vector3(tunnel.Plan.Forward.X, 0, tunnel.Plan.Forward.Y);
        var side = new Vector3(-forward.Z, 0, forward.X);
        var face = up ? -forward : forward;
        float half = Tunnel.Walkable(tunnel.Plan.Shape.HalfWidthAt(0)) - 4;
        for (int i = 0; i < count; i++)
        {
            float start = Top + i * run, end = start + run;
            // Leave the working face clear until this whole tread has been dug.
            if (end > tunnel.End - 24) break;
            float high = rise * (up ? i + 1 : i) + 0.35f;
            float low = high - MathF.Abs(rise) - 0.35f;
            float edge = up ? start : end;
            mesh.Quad(Point(start, high, -half, Vector3.UnitY), Point(start, high, half, Vector3.UnitY),
                Point(end, high, half, Vector3.UnitY), Point(end, high, -half, Vector3.UnitY));
            mesh.Quad(Point(edge, low, -half, face), Point(edge, low, half, face),
                Point(edge, high, half, face), Point(edge, high, -half, face));
        }
        return mesh;

        Mesh.Vertex Point(float x, float y, float z, Vector3 normal) =>
            new(forward * x + Vector3.UnitY * y + side * z, normal, side, new(z / 36, (normal.Y > 0 ? x : y) / 36));
    }
}
