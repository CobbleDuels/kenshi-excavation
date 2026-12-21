using System.Numerics;

namespace Excavation;

/// Going up or down inside the mountain: a sloped passage out of a wall, level at both ends, and the new room at its far end.
/// Close to the wall it comes out as steep as people can walk, farther away as a gentle ramp.
static class Levels
{
    internal const float Height = 108; // from one floor to the next: the usual roof and some rock fit between them
    internal const float Top = 18, Landing = 36; // level ground at each end; without it the paths of the two floors don't join
    internal const float Shortest = 216, Longest = 432;
    internal const float Range = Longest + 200; // how far from the wall a room on another level can be placed

    internal static BreachRamp? Slope(Plan plan, float floor, float rise) =>
        plan.Shape.IsStairs ? new(Top, plan.Shape.End - Landing, floor + rise) : null;

    /// The passage that leaves the space the room needs where the player points.
    internal static float Length(float distance, Shape room) =>
        Math.Clamp(MathF.Round((distance - (room.End - room.Start) / 2) / 18) * 18, Shortest, Longest);

    internal static float Degrees(float length) => MathF.Atan(Height / (length - Top - Landing)) * 180 / MathF.PI;
}
