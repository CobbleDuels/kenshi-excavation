using System.Numerics;

namespace Excavation;

/// One hall far larger than a chamber, with a whole town inside. The cave keeps its measures in one extra segment of negative width,
/// so saves and packets hold it in the shape they already have; everything else follows from the seed.
sealed class ColossalHall
{
    internal const float HalfLength = 1500, HalfWidth = 1000, Spine = HalfLength - HalfWidth;
    internal const float Roof = 560, RoofEdge = 370, LedgeHeight = 240, LedgeReach = 112, WayInset = 86, WayHalf = 62;
    /// How steep the ground gets beside the way and the terraces: under 35 degrees, so all of it can be walked.
    internal const float Bank = 0.62f, Grade = 0.7f;
    /// How far past the plan of the hall its rock can be hollow, and how far above the vault.
    internal const float Bulge = 46, Lumps = 24;
    const float Coarse = 32;

    internal sealed record Pillar(Vector2 At, float Radius);
    internal readonly record struct Lit(Vector2 At, float Reach, float Top);

    internal Vector2 Center { get; }
    internal Vector2 Axis { get; }
    internal float Base { get; }
    internal float LedgeLevel { get; }
    internal Vector2 Ledge { get; }
    internal Pillar[] Pillars { get; private set; } = [];
    readonly Vector2 _side;
    readonly int _seed, _bank;
    readonly float _phase;
    Segment[] _ways = [], _shelves = [], _streets = [];

    /// Every other town looks for land that can hold it; most of the world cannot.
    internal static bool Chosen(int seed) => new Random(unchecked(seed * 59 + 40487)).Next(2) == 0;

    /// Nobody walks over the ground above a cave, so this much of it at most may be land where people would.
    internal const float WalkedAbove = 0.65f;

    internal static bool Marks(Segment s) => s.WidthA < 0;

    internal static Segment Mark(Vector2 center, Vector2 axis, float level, int outer) =>
        new(center - axis * Spine, center + axis * Spine, level, level + LedgeHeight, -HalfWidth, outer, Roof, RoofEdge);

    internal ColossalHall(Segment mark, int seed)
    {
        Center = (mark.A + mark.B) / 2;
        Axis = Vector2.Normalize(mark.B - mark.A);
        _side = new(-Axis.Y, Axis.X);
        (Base, LedgeLevel, _seed) = (mark.FloorA, mark.FloorB, seed);
        _bank = (seed & 1) == 0 ? 1 : -1;
        _phase = seed % 1000 * 0.37f;
        Ledge = Inset(Center - Axis * (HalfLength - 60), -Axis, 60);
    }

    internal ColossalHall(Segment mark, int seed, Segment[] segments) : this(mark, seed)
    {
        var inner = segments[(int)mark.WidthB..];
        _shelves = [.. inner.Where(t => t.WidthA >= TownPlan.ChamberWidth)];
        _ways = [.. inner.Where(t => t.WidthA < TownPlan.ChamberWidth && MathF.Max(t.FloorA, t.FloorB) > Base)];
        _streets = [.. inner.Where(t => t.WidthA < TownPlan.ChamberWidth)];
        Basin = Lake();
        Pillars = Stand();
    }

    const float Deep = 14, Bed = 105, Shore = 180;
    /// A hollow of the floor by the wall, on half of them: a lake where the cave is wet.
    internal (Vector2 At, Vector2 Wall)? Basin { get; }

    (Vector2, Vector2)? Lake()
    {
        if (new Random(unchecked(_seed * 71 + 3)).Next(3) == 0) return null;
        var outward = _side * _bank;
        for (float along = 80; along > -400; along -= 40)
        {
            var p = Inset(At(along, HalfWidth - 150), outward, 150);
            if (_shelves.All(s => Generator.Distance(s, p) > s.WidthA + Shore + 20) && _streets.All(s => Generator.Distance(s, p) > Shore + 20)) return (p, outward);
        }
        return null;
    }

    /// The water that falls from the vault into it.
    internal Springs.Spring? Fall(Cave cave, Mood mood)
    {
        if (mood.Wet <= 0.3f || Basin is not { } lake) return null;
        var foot = Inset(lake.At, lake.Wall, 52);
        return cave.CeilingAt(foot.X, foot.Y) is { } top
            ? new(new(lake.At.X, Base - 5 - Springs.Deep, lake.At.Y), lake.Wall, top, 172) { Wide = 3.2f, Pour = new(foot.X, Base - 5, foot.Y) } : null;
    }

    /// Along the hall from its middle, and across it away from the wall the way follows.
    internal Vector2 At(float along, float across) => Center + Axis * along + _side * (_bank * across);

    #region Plan of the town

    /// The terraces of the hall: the square, the two shops and three camps in the order the rest of the town expects, then those of the other houses.
    internal Segment[] Shelves() =>
    [
        Form(0, 196, 245, 42), Form(1, -681, -327, 60), Form(2, 142, -654, 24), Form(3, 327, 798, 42), Form(4, 1093, -562, 60), Form(5, -407, 479, 42),
        Plot(Lodging.Long, 664, -550, 42), Plot(Lodging.Step, -273, 140, 42), Plot(Lodging.Storm, 918, 265, 42),
        Plot(Lodging.Shacks, -876, 408, 42), Plot(Lodging.Shacks, 583, 479, 42), Plot(Lodging.Shacks, -624, 470, 42), Plot(Lodging.Shacks, 1239, 94, 42),
    ];

    Segment Form(int form, float along, float across, float level) =>
        TownPlan.Form(form, At(along, across), Axis, _seed) with { FloorA = Base + level, FloorB = Base + level };

    /// Which houses a terrace carries. It is kept in the terrace, in the heights a hall has no use for: never renumber them.
    internal enum Lodging { Shacks, Storm, Step, Long }
    const float PlotMark = 61, FirstLodging = 62;

    /// Two shacks face each other over a lane; a large house has a terrace to itself, and the longest way from its street points to it.
    Segment Plot(Lodging what, float along, float across, float level)
    {
        var (width, from, to) = what switch
        {
            Lodging.Shacks => (110f, -242f, 242f), Lodging.Storm => (190f, -12f, 262f), Lodging.Step => (196f, 12f, -432f), _ => (290f, -12f, 312f),
        };
        return new(At(along, across + from), At(along, across + to), Base + level, Base + level, width, what == Lodging.Shacks ? width : width - 5,
            FirstLodging + (int)what, PlotMark);
    }

    static readonly string[] Shacks = ["4092-TwoStorey.mod", "778-gamedata.base"], Storms = ["3384-TwoStorey.mod", "3793-TwoStorey.mod"];
    const string Longhouse = "4028-TwoStorey.mod", Stephouse = "4063-TwoStorey.mod";
    internal static IEnumerable<string> Records => [.. Shacks, .. Storms, Longhouse, Stephouse];

    /// The houses of a terrace and the bank of its street each stands on. None for the terraces of older halls, which have one house of the usual kind.
    internal (string Record, int Bank)[] HousesOn(Segment plot)
    {
        if (plot.HeightB != PlotMark) return [];
        int bank = Vector2.Dot(plot.B - plot.A, _side) > 0 ? 1 : -1;
        int draw = new Random(unchecked(_seed * 97 + (int)MathF.Round(Vector2.Distance(plot.A, Center)))).Next(4);
        return (Lodging)(int)(plot.HeightA - FirstLodging) switch
        {
            Lodging.Shacks => [(Shacks[draw & 1], bank), (Shacks[draw >> 1], -bank)],
            Lodging.Storm => [(Storms[draw & 1], bank)],
            Lodging.Step => [(Stephouse, bank)],
            Lodging.Long => [(Longhouse, bank)],
            _ => [],
        };
    }

    /// From the ledge down along the wall to the floor of the hall, always at the same grade.
    internal List<Segment> Way()
    {
        var points = new List<Vector2> { Ledge };
        // The wall turns a quarter of a circle and then runs straight, on the side the houses do not use.
        const float radius = HalfWidth - WayInset;
        for (float a = 0.16f; a < MathF.PI / 2; a += 0.12f)
        {
            var (sin, cos) = MathF.SinCos(a);
            var outward = -Axis * cos - _side * (_bank * sin);
            points.Add(Inset(Center - Axis * Spine + outward * radius, outward, WayInset));
        }
        for (float along = -Spine; along <= 160; along += 110)
            points.Add(Inset(At(along, -radius), -_side * _bank, WayInset));
        float total = 0, done = 0;
        for (int i = 1; i < points.Count; i++) total += Vector2.Distance(points[i - 1], points[i]);
        var way = new List<Segment>();
        for (int i = 1; i < points.Count; i++)
        {
            float next = done + Vector2.Distance(points[i - 1], points[i]);
            way.Add(new(points[i - 1], points[i], Level(done), Level(next), 40, 40, 39, 39));
            done = next;
        }
        return way;

        float Level(float at) => float.Lerp(LedgeLevel, Base, at / total);
    }

    /// Lanes over the floor of the hall, only where people pass: nothing is built on them and torches stand beside them.
    /// They leave each terrace by an end of its street, so none runs into a house.
    internal List<Segment> Streets(Segment[] shelves, Vector2 foot)
    {
        var streets = new List<Segment>();
        Pieces(foot, End(2, 1));
        foreach (var (a, endA, b, endB) in new[] { (5, -1, 11, 1), (4, -1, 6, 1), (9, 1, 11, -1), (0, -1, 7, 1), (2, 1, 6, -1), (8, 1, 12, -1), (8, -1, 10, 1),
            (0, 1, 10, -1), (3, 1, 10, -1), (5, -1, 7, -1), (1, 1, 7, -1), (4, 1, 12, -1) }) Pieces(End(a, endA), End(b, endB));
        return streets;

        Vector2 End(int shelf, int end) => TownPlan.Street(shelves[shelf]) + Axis * (end * (shelves[shelf].WidthA - 20));
        void Pieces(Vector2 a, Vector2 b)
        {
            int n = Math.Max(1, (int)MathF.Round(Vector2.Distance(a, b) / 120));
            for (int i = 0; i < n; i++)
                streets.Add(new(Vector2.Lerp(a, b, i / (float)n), Vector2.Lerp(a, b, (i + 1f) / n), Base, Base, 40, 40, 39, 39));
        }
    }

    /// Where the houses beyond the usual four stand.
    internal IEnumerable<Segment> Plots => _shelves.Any(s => s.HeightB == PlotMark) ? _shelves.Where(s => s.HeightB == PlotMark) : _shelves.Skip(7);

    /// Halls made since 1.16.0 hold a city; the older ones have six houses.
    internal bool IsCity => _shelves.Any(s => s.HeightB == PlotMark);

    /// Natural pillars from floor to vault: the first ones as thick and as near the square as the streets let them.
    Pillar[] Stand()
    {
        var r = new Random(unchecked(_seed * 83 + 5));
        var pillars = new List<Pillar>();
        for (int i = 0; i < 700 && pillars.Count < 10; i++)
        {
            bool near = pillars.Count < 3 && i < 300;
            float radius = float.Lerp(near ? 74 : 52, near ? 118 : 100, r.NextSingle()) * (near ? 1 - i / 900f : 1);
            float spin = r.NextSingle() * MathF.Tau, far = near ? 330 + 420 * r.NextSingle() : 0;
            var p = near ? At(100, 40) + far * new Vector2(MathF.Cos(spin), MathF.Sin(spin))
                : At((2 * r.NextSingle() - 1) * HalfLength, (2 * r.NextSingle() - 1) * HalfWidth);
            float foot = radius * 1.45f + 8;
            if (Outline(p) < foot + 190 || Basin is { } lake && Vector2.Distance(p, lake.At) < Shore + foot + 30 || Vector2.Distance(p, Ledge) < LedgeReach + foot + 260
                || _shelves.Any(s => Generator.Distance(s, p) < s.WidthA + foot + 34)
                || _streets.Any(s => Generator.Distance(s, p) < foot + 44)
                || pillars.Any(o => Vector2.Distance(o.At, p) < (o.Radius + radius) * 1.45f + 120)) continue;
            pillars.Add(new(p, radius));
        }
        return [.. pillars];
    }

    #endregion

    #region Shape

    /// Distance to the wall of the hall in plan, positive inside, without the pillars.
    internal float Outline(Vector2 p)
    {
        var d = p - Center;
        float along = Vector2.Dot(d, Axis), over = MathF.Max(0, MathF.Abs(along) - Spine), across = Vector2.Dot(d, _side);
        float inside = HalfWidth - MathF.Sqrt(over * over + across * across);
        return inside < -160 ? inside
            : inside + 40 * MathF.Sin(p.X * 0.0045f + _phase) * MathF.Sin(p.Y * 0.004f + 1.7f * _phase) + 11 * MathF.Sin(p.X * 0.012f + p.Y * 0.01f + _phase);
    }

    /// Moves a point along "outward" until it stands this far from the wall.
    Vector2 Inset(Vector2 p, Vector2 outward, float inset)
    {
        for (int i = 0; i < 8; i++) p += outward * (Outline(p) - inset);
        return p;
    }

    internal Vector2 Door => Inset(Ledge, -Axis, 0);

    /// Distance to the nearest pillar at that height above the ground, positive outside it; "vault" is how far below the roof.
    float Columns(Vector2 p, float above, float vault)
    {
        float nearest = float.MaxValue;
        foreach (var o in Pillars)
        {
            float far = Vector2.DistanceSquared(p, o.At), limit = 2.6f * o.Radius + 60;
            if (far > limit * limit) { nearest = MathF.Min(nearest, MathF.Sqrt(far) - 1.9f * o.Radius); continue; }
            float a = MathF.Atan2(p.Y - o.At.Y, p.X - o.At.X);
            float thick = o.Radius * (0.94f + 0.45f * MathF.Exp(-MathF.Max(0, above) / 70) + 0.85f * MathF.Exp(-MathF.Max(0, vault) / 90)
                + 0.045f * MathF.Sin(3 * a + o.Radius) + 0.035f * MathF.Sin(7 * a + 0.012f * above));
            nearest = MathF.Min(nearest, MathF.Sqrt(far) - thick);
        }
        return nearest;
    }

    /// Where people can walk in it: positive between the walls and the pillars.
    internal float Plan(Vector2 p)
    {
        float wall = Outline(p);
        return wall < -60 ? wall : MathF.Min(wall, Columns(p, 0, 1000));
    }

    /// The vault above the base level.
    internal static float Vault(float outline) => RoofEdge + (Roof - RoofEdge) * Mood.Step(0, 760, outline);

    internal float Ground(Vector2 p)
    {
        float ground = Base + 2.5f * MathF.Sin(p.X * 0.011f + _phase) * MathF.Sin(p.Y * 0.013f - _phase);
        if (Basin is { } lake) ground -= Deep * (1 - Mood.Step(Bed, Shore, Vector2.Distance(p, lake.At)));
        float raised = LedgeLevel - Bank * MathF.Max(0, Vector2.Distance(p, Ledge) - LedgeReach);
        foreach (var t in _ways)
        {
            var ab = t.B - t.A;
            float u = Math.Clamp(Vector2.Dot(p - t.A, ab) / ab.LengthSquared(), 0, 1);
            raised = MathF.Max(raised, float.Lerp(t.FloorA, t.FloorB, u) - Bank * MathF.Max(0, Vector2.Distance(p, t.A + u * ab) - WayHalf));
        }
        ground = Over(ground, raised);
        foreach (var t in _shelves)
            ground = Over(ground, t.FloorA - Bank * MathF.Max(0, Generator.Distance(t, p) - t.WidthA + 8));
        return ground;

        // The higher of the two, rounded where they meet and exact where one is well above the other.
        static float Over(float a, float b)
        {
            float mix = MathF.Max(0, 10 - MathF.Abs(a - b)) / 10;
            return MathF.Max(a, b) + mix * mix * 2.5f;
        }
    }

    /// The hollow of the hall, walls, vault and pillars but not its ground. About one per unit, positive inside.
    internal float Hollow(float outline, float x, float y, float z, float ground)
    {
        var p = new Vector2(x, z);
        float above = MathF.Max(0, y - ground), vault = Base + Vault(outline) - y;
        if (outline < -Bulge - 40) return outline + Bulge;
        float wall = outline + 26 * MathF.Sin(MathF.PI * Math.Clamp(above / 330, 0, 1));
        // The wall turns into the vault along a wide curve.
        const float curve = 130;
        float corner = MathF.Max(0, curve - MathF.Abs(wall - vault)) / curve;
        float hollow = MathF.Min(MathF.Min(wall, vault) - corner * corner * curve / 4, Columns(p, above, vault));
        if (MathF.Abs(hollow) > 60) return hollow;
        float large = MathF.Sin(x * 0.021f + y * 0.013f + _phase) * MathF.Sin(z * 0.024f - y * 0.017f + 2.3f * _phase);
        float layer = MathF.Abs(MathF.Sin(y * 0.027f + 0.8f * MathF.Sin(x * 0.008f + _phase) + 0.8f * MathF.Sin(z * 0.007f)));
        return hollow + (5 + 10 * large - 9 * layer) * Mood.Step(6, 70, above);
    }

    internal float Hollow(Vector3 p) => Outline(new(p.X, p.Z)) is var o && o < -Bulge - 40 ? o + Bulge : Hollow(o, p.X, p.Y, p.Z, Ground(new(p.X, p.Z)));

    #endregion

    #region Light

    /// Circles that keep daylight out: wide ones up to the foot of the vault, and two under its middle.
    internal static Lit[] Shade(Vector2 center, Vector2 axis, float level) =>
    [
        new(center - axis * 500, 1270, level + 470), new(center, 1270, level + 470), new(center + axis * 500, 1270, level + 470),
        new(center - axis * 400, 930, level + Roof + Lumps + 10), new(center + axis * 400, 930, level + Roof + Lumps + 10),
    ];

    internal Lit[] Shade() => Shade(Center, Axis, Base);

    #endregion

    #region Mesh

    (Vector2 Min, Vector2 Max) Bounds
    {
        get
        {
            var reach = new Vector2(HalfWidth + 130);
            Vector2 a = Center - Axis * Spine, b = Center + Axis * Spine;
            return (Vector2.Min(a, b) - reach, Vector2.Max(a, b) + reach);
        }
    }

    /// Walls, vault and pillars on a grid twice as coarse as a chamber's. They go on under the ground, which is a mesh of its own.
    /// Closed on request, for the mask that opens the mountain.
    internal Mesh Walls(Vector3 origin, bool closed = false)
    {
        const int tile = 12, halo = 1, samples = tile + 1 + 2 * halo;
        const float span = tile * Coarse;
        var (min, max) = Bounds;
        var mesh = new Mesh();
        for (float z = MathF.Floor(min.Y / span) * span; z <= max.Y; z += span)
            for (float x = MathF.Floor(min.X / span) * span; x <= max.X; x += span)
            {
                var lo = new Vector2(x, z);
                if (Outline(lo + new Vector2(span / 2)) < -span * 0.708f - 110) continue;
                var outlines = new float[samples, samples];
                var grounds = new float[samples, samples];
                float low = float.MaxValue;
                for (int k = 0; k < samples; k++)
                    for (int i = 0; i < samples; i++)
                    {
                        var p = lo + Coarse * new Vector2(i - halo, k - halo);
                        outlines[i, k] = Outline(p);
                        low = MathF.Min(low, grounds[i, k] = Ground(p));
                    }
                low = MathF.Floor(low / Coarse) * Coarse - 2 * Coarse;
                int ny = (int)MathF.Ceiling((Base + Roof + 60 - low) / Coarse) + 2;
                var sculpture = new Sculpture(new(x - Coarse, low, z - Coarse), samples, ny, samples, Coarse);
                for (int k = 0; k < samples; k++)
                    for (int i = 0; i < samples; i++)
                    {
                        var p = sculpture.At(i, 0, k);
                        for (int j = 0; j < ny; j++)
                        {
                            float y = low + j * Coarse, f = Hollow(outlines[i, k], p.X, y, p.Z, grounds[i, k]);
                            sculpture.Field[sculpture.I(i, j, k)] = closed ? MathF.Min(f, y - grounds[i, k]) : f;
                        }
                    }
                mesh.Append(sculpture.Mesh(origin, true, closed ? (_, flat) => flat : (m, flat) => Sculpture.Normal(sculpture.Sample, m, flat, 1, 12),
                    p => p.X >= x && p.X < x + span && p.Z >= z && p.Z < z + span, ownLowerEdge: true), Matrix4x4.Identity);
            }
        return mesh;
    }

    /// Squares of 64, 32 or 16 units, each no larger than the relief allows; every one takes in the corners of its finer neighbors, so there are no cracks.
    internal Mesh Floor(Vector3 origin)
    {
        const int fine = 16, large = 4;
        const float under = -30, allowed = 0.45f;
        var (min, max) = Bounds;
        int x0 = (int)MathF.Floor(min.X / (fine * large)) * large, z0 = (int)MathF.Floor(min.Y / (fine * large)) * large;
        int nx = (int)MathF.Ceiling((max.X / fine - x0) / large) * large, nz = (int)MathF.Ceiling((max.Y / fine - z0) / large) * large;
        var heights = new float[nx + 1, nz + 1];
        var inside = new float[nx + 1, nz + 1];
        for (int k = 0; k <= nz; k++)
            for (int i = 0; i <= nx; i++)
            {
                var p = new Vector2(x0 + i, z0 + k) * fine;
                if ((inside[i, k] = Plan(p)) > under - 6 * fine) heights[i, k] = Ground(p);
            }
        var squares = new List<(int X, int Z, int Size)>();
        var corners = new bool[nx + 1, nz + 1];
        for (int k = 0; k < nz; k += large)
            for (int i = 0; i < nx; i += large) Divide(i, k, large);

        var mesh = new Mesh();
        var rim = new List<Mesh.Vertex>();
        foreach (var (x, z, size) in squares)
        {
            rim.Clear();
            Side(x, z, 1, 0); Side(x + size, z, 0, 1); Side(x + size, z + size, -1, 0); Side(x, z + size, 0, -1);
            if (rim.Count == 4) { mesh.Quad(rim[0], rim[1], rim[2], rim[3]); continue; }
            var middle = V(x + size / 2, z + size / 2);
            for (int i = 0; i < rim.Count; i++) mesh.Triangle(middle, rim[i], rim[(i + 1) % rim.Count]);

            void Side(int i, int k, int di, int dk)
            {
                for (int n = 0; n < size; n++)
                    if (corners[i + n * di, k + n * dk]) rim.Add(V(i + n * di, k + n * dk));
            }
        }
        return mesh;

        void Divide(int x, int z, int size)
        {
            float most = float.MinValue, least = float.MaxValue, off = 0;
            for (int k = 0; k <= size; k++)
                for (int i = 0; i <= size; i++)
                {
                    float d = inside[x + i, z + k];
                    (most, least) = (MathF.Max(most, d), MathF.Min(least, d));
                    if (size == 1) continue;
                    float u = i / (float)size, v = k / (float)size;
                    float flat = float.Lerp(float.Lerp(heights[x, z], heights[x + size, z], u), float.Lerp(heights[x, z + size], heights[x + size, z + size], u), v);
                    off = MathF.Max(off, MathF.Abs(heights[x + i, z + k] - flat));
                }
            if (most < under) return;
            if (size > 1 && (off > allowed || least < under && size > 2))
            {
                int half = size / 2;
                Divide(x, z, half); Divide(x + half, z, half); Divide(x, z + half, half); Divide(x + half, z + half, half);
                return;
            }
            squares.Add((x, z, size));
            corners[x, z] = corners[x + size, z] = corners[x, z + size] = corners[x + size, z + size] = true;
        }

        Mesh.Vertex V(int i, int k)
        {
            var p = new Vector2(x0 + i, z0 + k) * fine;
            float y = Ground(p);
            const float e = 5;
            var n = Vector3.Normalize(new(Ground(p - new Vector2(e, 0)) - Ground(p + new Vector2(e, 0)), 2 * e, Ground(p - new Vector2(0, e)) - Ground(p + new Vector2(0, e))));
            return new(new Vector3(p.X, y, p.Y) - origin, n, Vector3.UnitX, p / 140);
        }
    }

    #endregion
}
