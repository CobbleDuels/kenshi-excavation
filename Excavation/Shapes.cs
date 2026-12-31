using System.Numerics;

namespace Excavation;

/// Rectangle in the plane of the shape: X is "forward" from the entrance, Y is "sideways". Game units (10 = 1 m).
public readonly record struct Box(float X0, float X1, float HalfWidth);

/// A shape is a union of boxes, or a circle when it has a radius. Sizes are multiples of 18, the terrain step.
public sealed record Shape(string Name, Box[] Boxes, float CircleRadius = 0, float Scale = 1, float Tallness = 1)
{
    /// How much taller than usual the roof can be.
    public static readonly float[] Roofs = [1, 1.5f, 2];

    public static readonly Shape[] All =
    [
        new("Pick hit", [], 36), // 7 m: one swing, where pointed
        new("Tunnel", [new(0, 288, 45)]), // 9 m wide, 29 m deep
        new("Round room", [], 90), // 18 m across
        new("Square room", [new(0, 162, 81)]), // 16 x 16 m
        new("Small house", [new(0, 162, 45), new(162, 306, 81)]), // a corridor 9 m wide and a room of 14 x 16 m
    ];

    /// The halls that open around a building: not in the panel, nobody digs them by hand.
    static readonly Shape[] ForBuildings =
    [
        new("Hall", [new(0, 216, 81)]), // 4 long for each 3 wide
        new("Long hall", [new(0, 324, 81)]),
    ];

    /// The number a save or a message gives each shape: new ones only at the end.
    internal static readonly Shape[] Known = [.. All, .. ForBuildings];
    /// Those a building can have, the plain square one too.
    internal static readonly Shape[] AroundBuildings = [All[3], .. ForBuildings];

    /// The ramp is not in the list: its length is whatever the player points at.
    public const string RampName = "Ramp";
    public static Shape Ramp(float length) => new(RampName, [new(0, length, 45)]);

    /// Neither is the passage to another level: see Levels.
    public const string StairsName = "Stairs";
    public static Shape Stairs(float length, float width = 1) => new(StairsName, [new(0, length, MathF.Max(45 * width, Passage))], 0, width);
    /// What a save and a message keep in the place of the tallness: stairs have none, but have a width.
    internal float Second => IsStairs ? Scale : Tallness;
    public bool IsStairs => Name == StairsName;

    const float Passage = 27; // smallest half width people can walk in

    public Shape Scaled(float e, float tallness = 1) => new(Name, [.. Boxes.Select(c => new Box(c.X0 * e, c.X1 * e, MathF.Max(c.HalfWidth * e, Passage)))],
        CircleRadius == 0 ? 0 : MathF.Max(CircleRadius * e, Passage), e, tallness);

    // Small clearance: points exactly on the edge count on both sides, and the shape comes out symmetric.
    const float Clearance = 0.5f;

    /// "width" widens the shape to the sides.
    public bool Contains(Vector2 p, float width = 0)
    {
        if (CircleRadius > 0) return p.Length() <= CircleRadius + width + Clearance;
        foreach (var c in Boxes)
            if (p.X >= c.X0 - Clearance && p.X <= c.X1 + Clearance && MathF.Abs(p.Y) <= c.HalfWidth + width + Clearance) return true;
        return false;
    }

    /// Half width of the shape at that distance from the entrance (0 outside it).
    public float HalfWidthAt(float x)
    {
        if (CircleRadius > 0) return MathF.Sqrt(MathF.Max(0, CircleRadius * CircleRadius - x * x));
        float half = 0;
        foreach (var c in Boxes)
            if (x >= c.X0 - Clearance && x <= c.X1 + Clearance) half = MathF.Max(half, c.HalfWidth);
        return half;
    }

    /// As shown in the panel: width and depth in meters.
    public string Dimensions => CircleRadius > 0 ? FormattableString.Invariant($"{CircleRadius / 5:0.#} m across")
        : FormattableString.Invariant($"{Boxes.Max(c => c.HalfWidth) / 5:0} x {End / 10:0} m");

    // Asked for at every point of the rock: measured once.
    readonly float _reach = CircleRadius > 0 ? CircleRadius : Boxes.Max(c => new Vector2(c.X1, c.HalfWidth).Length());
    readonly float _end = CircleRadius > 0 ? CircleRadius : Boxes.Max(c => c.X1);

    public float Reach => _reach;

    public float Start => CircleRadius > 0 ? -CircleRadius : 0;

    /// How much of the front of a circle stays outside the wall it starts from, so the passage is wide enough.
    public float Outward => MathF.Round(CircleRadius * 0.6f / 18) * 18;
    public float End => _end;
}

/// The shape placed on the map: origin locked to the terrain step and facing locked to one of 4 sides, so walls come out straight.
/// Setback is how far before the wall the dig starts, so the entrance is level with the ground outside.
/// Link is above zero for a piece that starts from another one's wall: how far its drawing goes into the neighbor, so the two become a single space.
public readonly record struct Plan(Shape Shape, Vector2 Origin, Vector2 Forward, float Setback = 0, float Link = 0)
{
    /// Where the piece meets the neighbor's wall.
    public float Threshold => Link > 0 ? -Shape.Outward : Shape.Start;

    /// The map point, already in the neighbor, from which a linked piece is reached.
    public Vector2 Access => ToMap(new(Threshold - 12, 0));

    Vector2 Side => new(-Forward.Y, Forward.X);

    public Vector2 ToShape(float x, float z)
    {
        var p = new Vector2(x, z) - Origin;
        return new(Vector2.Dot(p, Forward), Vector2.Dot(p, Side));
    }

    public bool Contains(float x, float z) => Shape.Contains(ToShape(x, z));

    public Vector2 ToMap(Vector2 p) => Origin + Forward * p.X + Side * p.Y;

    /// The side of the map closest to the direction from the character to the target.
    public static Vector2 ForwardTo(Vector3 from, Vector3 target)
    {
        float x = target.X - from.X, z = target.Z - from.Z;
        return MathF.Abs(x) >= MathF.Abs(z) ? new(x < 0 ? -1 : 1, 0) : new(0, z < 0 ? -1 : 1);
    }
}
