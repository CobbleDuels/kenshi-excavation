using System.Numerics;

namespace Excavation;

/// The cavity of a dig that goes into the mountain: rounded above, flat floor, domed end. It is what is seen;
/// the walkable ground is the trench of the TerrainPatch, hidden by CaveView.
/// In the plane of the dig, X goes into the mountain and Y is sideways.
/// Lid is the highest its roof can go above the floor, for a room with another one on top.
/// Throat is how far a piece dug from a cave moves back into it; null when it is entered from outside or from another piece.
public sealed record Tunnel(Plan Plan, float Floor, float End, float? Throat = null, BreachRamp? Ramp = null, float Lid = float.MaxValue) : ICavity
{
    public string Signature => $"{Plan} {Floor} {End} {Throat} {Ramp} {Lid}";
    public Vector3 Origin => new(Plan.Origin.X, Floor, Plan.Origin.Y);
    public float Reach => Plan.Shape.Reach + 20;
    public (float Min, float Max) Heights => (MathF.Min(Floor, Ramp?.Floor ?? Floor), MathF.Max(Floor, Ramp?.Floor ?? Floor) + MathF.Max(100, (1 + FloorCut) * MaxHeight * Plan.Shape.Tallness + 10));
    public float FloorAt(float x, float z) => FloorAlong(Plan.ToShape(x, z).X);
    float FloorAlong(float x) => Ramp?.At(x, Floor) ?? Floor;

    public Vector3 FloorNormal(float x, float z)
    {
        var center = Plan.ToShape(x, z).X;
        float rise = (FloorAlong(center + 1) - FloorAlong(center - 1)) * 0.5f;
        return Vector3.Normalize(new(-Plan.Forward.X * rise, 1, -Plan.Forward.Y * rise));
    }
    public bool NearMouth(Vector3 p) => true;

    const float MaxHeight = 54, Tip = 24;
    const float FloorCut = 0.55f;

    /// Before the wall: up to the terrain point the entrance lowered, or half a step when there is no entrance.
    public float Start => Plan.Shape.Start - (Plan.Setback > 0 ? MathF.Max(Plan.Link, 18) : 9) - (Throat ?? 0);

    /// Does it start from the wall of another piece or of a cave, and not from outside?
    bool Attached => Plan.Link > 0 || Throat is not null;

    /// The same piece, moved back until its whole mouth is inside the cave it leaves from, if it leaves from one.
    public Tunnel LeadOutOf(Cave c)
    {
        const float limit = 72;
        float width = Section(Plan.Shape.Start + 18).Width * 0.7f;
        float? mid = null;
        for (float setback = 0; setback <= limit; setback += 6)
        {
            if (!At(0)) continue;
            mid ??= setback + 12;
            if (At(width) && At(-width)) return this with { Throat = setback + 6 };

            bool At(float y)
            {
                var m = Plan.ToMap(new(Start - setback, y));
                return c.Field(new(m.X, Floor + 12, m.Y)) > 0;
            }
        }
        return mid is { } g ? this with { Throat = g } : this;
    }

    /// Half width and half height of the section at that distance. The corners of the shape are rounded and the end closes.
    public (float Width, float Height) Section(float x)
    {
        const float corner = 18;
        float half = 0, weight = 0;
        for (float d = -corner; d <= corner; d += 6)
        {
            float at = Math.Clamp(x + d, Plan.Shape.Start, Plan.Shape.End);
            half += Plan.Shape.HalfWidthAt(at);
            weight++;
        }
        half /= weight;
        // The width at the floor is the walkable one: what is seen is where people step.
        float width = MathF.Max(Plan.Shape.CircleRadius > 0 ? half : (Walkable(half) + 3) / MathF.Cos(MathF.Asin(FloorCut)), 4);
        float missing = Math.Clamp((End - x) / Tip, 0, 1);
        float tip = MathF.Sqrt(MathF.Max(0, 1 - (1 - missing) * (1 - missing)));
        return (width * tip, MathF.Min(MathF.Min(width, MaxHeight) * Plan.Shape.Tallness, Lid / (1 + FloorCut)) * tip);
    }

    static float CenterHeight(float height) => FloorCut * height; // height of the center above the floor: the floor cuts the circle

    /// How far people can walk sideways: the terrain has a point every 18, and navigation stops one point before the end of the trench.
    public static float Walkable(float halfWidth) => MathF.Floor((halfWidth + 9.5f) / 18) * 18 - 18;

    /// How high the roof gets in the middle, above the floor.
    public static float RoofOf(Shape shape)
    {
        var whole = new Tunnel(new(shape, default, new(1, 0)), 0, shape.End + Tip);
        float high = 0;
        for (float x = shape.Start; x <= shape.End; x += 18) high = MathF.Max(high, whole.Section(x).Height);
        return CenterHeight(high) + high;
    }

    /// How far from its origin it can hold a point, in plan.
    internal float Span
    {
        get
        {
            float half = Plan.Shape.CircleRadius > 0 ? Plan.Shape.CircleRadius : Plan.Shape.Boxes.Max(b => b.HalfWidth);
            return new Vector2(MathF.Max(MathF.Abs(Start), MathF.Abs(End)), 1.2f * half + 10).Length();
        }
    }

    /// Is it over the plan of what was already dug?
    public bool InPlan(float x, float z)
    {
        var f = Plan.ToShape(x, z);
        return f.X > Start && f.X < End && MathF.Abs(f.Y) < Section(f.X).Width;
    }

    public float Ceiling(float x, float z)
    {
        float a = Section(Plan.ToShape(x, z).X).Height;
        return FloorAt(x, z) + CenterHeight(a) + a;
    }

    /// Positive inside the cavity, roughly in units.
    public float Inside(Vector3 p)
    {
        var f = Plan.ToShape(p.X, p.Z);
        float floor = FloorAlong(f.X);
        if (f.X <= Start || f.X >= End || p.Y < floor - 1) return -1;
        var (l, a) = Section(f.X);
        if (l < 1) return -1;
        float y = f.Y / l, h = (p.Y - floor - CenterHeight(a)) / a;
        return (1 - MathF.Sqrt(y * y + h * h)) * MathF.Min(l, a);
    }

    const float Cell = 6, BeforeMouth = 12;

    /// Where the ground has already covered the roof for a while. From there on, dips in the surface make no new mouths.
    internal float RoofStart(Func<float, float, float> height)
    {
        const float enough = 24;
        if (Attached) return Start;
        float since = float.PositiveInfinity;
        for (float x = Start; x <= End - Tip; x += Cell)
        {
            var p = Plan.ToMap(new(x, 0));
            bool covered = height(p.X, p.Y) >= Ceiling(p.X, p.Y);
            if (!covered) since = float.PositiveInfinity;
            else if (x - (since = MathF.Min(since, x)) >= enough) return x;
        }
        return float.PositiveInfinity;
    }

    /// Where the hill begins to stand over the floor. The ground before that is level, and the walls of the mouth would stand on it by themselves.
    internal float Foot(Func<float, float, float> height)
    {
        for (float x = Start; x <= End - Tip; x += 0.5f)
        {
            float half = Section(x).Width * 0.7f;
            for (int i = -4; i <= 4; i++)
            {
                var p = Plan.ToMap(new(x, half * i / 4));
                if (height(p.X, p.Y) >= FloorAlong(x) + 1.2f) return x;
            }
        }
        return Start;
    }

    /// Positive inside the space, with both ends open except for what is not dug yet. Depends only on the point and on the piece itself:
    /// neighbors that do the math at the same point get the same number, and that is what closes the seam.
    float Field(Vector2 f, (float Width, float Height) section, float begin, Vector3 m, bool floor = true)
    {
        var (l, a) = section;
        float ground = FloorAlong(f.X);
        float fieldAt = End - f.X;
        if (l >= 0.5f)
        {
            float y = f.Y / l, h = (m.Y - ground - CenterHeight(a)) / a;
            float wall = (1 - MathF.Sqrt(y * y + h * h)) * MathF.Min(l, a);
            // Wrinkles only carve outward, so they take no room from people walking along the wall.
            if (wall is > -20 and < 20) wall += Wrinkles(m) * MathF.Min(1, l / 20);
            fieldAt = MathF.Min(fieldAt, wall);
        }
        else fieldAt = MathF.Min(fieldAt, -MathF.Abs(f.Y));
        fieldAt = MathF.Min(fieldAt, f.X - begin);
        return floor ? MathF.Min(fieldAt, m.Y - ground) : fieldAt;
    }

    public float Field(Vector3 m)
    {
        var (f, section) = Column(m.X, m.Z);
        return Field(f, section, Start, m);
    }

    static float Wrinkles(Vector3 m) => 1.5f + 0.9f * MathF.Sin(m.X * 0.11f + m.Y * 0.07f) * MathF.Sin(m.Z * 0.12f - m.Y * 0.09f)
        + 0.6f * MathF.Sin(m.X * 0.23f - m.Z * 0.19f + m.Y * 0.21f);

    /// Closed volume that cuts the terrain.
    public Mesh Mask() => Sculpt([this], true);

    /// The same, but it leaves out ground that lies under the curve of the wall: the game also cuts what is right below a mask,
    /// and next to the mouth there is no rock behind that ground to show in its place.
    /// "within" is positive where the hill stands over the plan: before that there is nothing to cut.
    public Mesh Mask(Func<float, float, float> height, Func<float, float, float> within) => Sculpt([this], true, (x, z) =>
    {
        const float gap = 4;
        var f = Plan.ToShape(x, z);
        var (l, a) = Section(f.X);
        // One step ahead: a cliff climbs past the curve between two points of this grid, and a strip of it stayed beside the wall.
        float above = MathF.Max(height(x, z), height(x + Plan.Forward.X * Cell, z + Plan.Forward.Y * Cell)) - FloorAlong(f.X);
        float h = a < 1 ? 0 : (Math.Clamp(above, 0, CenterHeight(a)) - CenterHeight(a)) / a;
        return MathF.Min(within(x, z), l * MathF.Sqrt(1 - h * h) - gap - MathF.Abs(f.Y) + MathF.Max(0, above - 2 * gap));
    });

    /// The rock seen from inside. Pieces that touch are a single space: each draws the part of the wall where it is the deepest,
    /// on the same grid, and the edges match point by point.
    public Mesh Rock(ICavity[] neighbors) => Sculpt([.. neighbors.OfType<Tunnel>().Append(this).OrderBy(t => t.Plan.Origin.X).ThenBy(t => t.Plan.Origin.Y)
        .ThenBy(t => t.Plan.Forward.X).ThenBy(t => t.Plan.Forward.Y).ThenBy(t => t.Floor).ThenBy(t => t.End)], false);

    Mesh Sculpt(Tunnel[] pieces, bool closed, Func<float, float, float>? limit = null)
    {
        // The mouth for people coming from outside stays open: it goes a little past and is cut straight afterwards.
        float[] begins = [.. pieces.Select(t => t.Start - (closed || t.Attached ? 0 : BeforeMouth))];
        int self = Array.IndexOf(pieces, this);

        float side = 0, high = 0;
        for (float x = Start; x <= End; x += Cell) (side, high) = (MathF.Max(side, Section(x).Width), MathF.Max(high, Section(x).Height));
        Vector2 a = Plan.ToMap(new(begins[self], -side)), b = Plan.ToMap(new(End, side));
        float endFloor = FloorAlong(End);
        Vector3 min = new(MathF.Min(a.X, b.X), MathF.Min(Floor, endFloor), MathF.Min(a.Y, b.Y)),
            max = new(MathF.Max(a.X, b.X), MathF.Max(Floor, endFloor) + CenterHeight(high) + high, MathF.Max(a.Y, b.Y));
        var start = new Vector3(SnapToGrid(min.X), SnapToGrid(min.Y), SnapToGrid(min.Z));
        var sculpture = new Sculpture(start, CellCount(max.X - start.X), CellCount(max.Y - start.Y), CellCount(max.Z - start.Z), Cell);

        sculpture.Fill((x, z) =>
        {
            var p = new Vector3(x, 0, z);
            var columns = new (Vector2 F, (float, float) Section)[pieces.Length];
            for (int i = 0; i < pieces.Length; i++) columns[i] = pieces[i].Column(x, z);
            float most = limit?.Invoke(x, z) ?? float.MaxValue;
            return y =>
            {
                float largest = float.MinValue;
                for (int i = 0; i < pieces.Length; i++) largest = MathF.Max(largest, pieces[i].Field(columns[i].F, columns[i].Section, begins[i], p with { Y = y }));
                return MathF.Min(largest, most);
            };
        });
        if (closed) return sculpture.Mesh(Origin, true, (_, flat) => flat);

        var slopes = new Dictionary<Vector3, Vector3>();
        var mesh = sculpture.Mesh(Origin, true, Normal, m => Deepest(m) == self);
        return Attached ? mesh : mesh.Clip(p => Plan.ToShape(p.X + Origin.X, p.Z + Origin.Z).X - Start);

        static float SnapToGrid(float v) => (MathF.Floor(v / Cell) - 3) * Cell;
        static int CellCount(float v) => (int)MathF.Ceiling(v / Cell) + 5;

        float From(int i, Vector3 m, bool floor)
        {
            var (f, section) = pieces[i].Column(m.X, m.Z);
            return pieces[i].Field(f, section, begins[i], m, floor);
        }

        int Deepest(Vector3 m)
        {
            int pick = 0;
            float largest = float.MinValue;
            for (int i = 0; i < pieces.Length; i++)
                if (From(i, m, true) is var d && d > largest) (pick, largest) = (i, d);
            return pick;
        }

        Vector3 Normal(Vector3 m, Vector3 flat)
        {
            if (flat.Y > 0.7f * flat.Length()) return FloorNormal(m.X, m.Z);
            if (!slopes.TryGetValue(m, out var slope)) slopes[m] = slope = Sculpture.Slope(Largest, m, 1);
            return Sculpture.Normal(slope, flat);
        }

        float Largest(float x, float y, float z)
        {
            float largest = float.MinValue;
            for (int i = 0; i < pieces.Length; i++) largest = MathF.Max(largest, From(i, new(x, y, z), false));
            return largest;
        }
    }

    (Vector2 F, (float, float) Section) Column(float x, float z)
    {
        var f = Plan.ToShape(x, z);
        return (f, Section(f.X));
    }

    public (Vector2 Point, Vector2 Forward) Wall => (Plan.ToMap(new(Start, 0)), Plan.Forward);
    public (Vector2 Point, Vector2 Forward)? Entrance => Attached ? null : Wall;

    public IEnumerable<Vector2> Corners
    {
        get
        {
            var f = Plan.Shape;
            float side = (f.CircleRadius > 0 ? f.CircleRadius : f.Boxes.Max(c => c.HalfWidth)) + 24;
            foreach (float x in (float[])[Start, f.End])
                foreach (float y in (float[])[-side, side]) yield return Plan.ToMap(new(x, y));
        }
    }
}
