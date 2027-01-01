using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Locks;

namespace Excavation;

/// A straight piece of the cave; curved corridors are several in a row, and a room is a short, wide one.
public readonly record struct Segment(Vector2 A, Vector2 B, float FloorA, float FloorB, float WidthA, float WidthB, float HeightA, float HeightB);

/// A whole cave as a single volume: its segments blend, so bends, rooms and forks have no seams.
/// "Height" is half the height of the section, as in Tunnel: the ceiling sits at 1.55 times it.
public enum CaveKind : byte { Den, Empty, Hideout, Base, Ruin, Town }

/// "Patrols" walks between the rooms; the others stand guard where they are.
public sealed record Group(string Tag, string Behavior, bool Patrols) { public int Platoon = -1, Squad = -1, Misses; public bool Searched; }

public sealed class Cave : ICavity
{
    const float Cell = 8, FloorCut = 0.55f, Blend = 7, Margin = 16;
    static readonly float FloorWidth = MathF.Sqrt(1 - FloorCut * FloorCut);

    public string Id { get; }
    public int Seed { get; }
    public Segment[] Segments { get; }
    public Vector2 Mouth { get; } // level with the ground outside
    public Vector2 Forward { get; } // into the mountain
    public float Setback { get; } // from the mouth to where the rock starts to cover it

    public CaveKind Kind { get; init; }
    public bool Populated { get; set; }

    /// The groups that live here, by platoon id.
    public List<Group> Groups { get; } = [];

    /// Who lives here now; empty for nobody.
    public string Who = "";
    public bool Animal;

    /// What each faction knows: absent until found; "?" outside; empty if deserted; otherwise the last residents seen.
    internal readonly SortedDictionary<int, string> Known = [];
    internal int Owner = -1, ClearedFaction = -1; // the player faction that holds it, and the one that last cleared it
    internal bool Gated; // the owner has a gate standing at the mouth: a base, and not just a camp
    string? _oldKnown;
    bool _oldCleared, _oldBuilt;

    /// Game hour when it was cleared, and how many times the next residents have been picked.
    public double ClearedAt = -1;
    internal bool IsTown => Kind == CaveKind.Town && ClearedAt < 0;
    internal Segment? TownHall => Kind == CaveKind.Town && Segments[^1].WidthA == TownPlan.HalfWidth ? Segments[^1] : null;
    // The square is the first of the wide segments at the end of a new town.
    // Old towns ended in one segment of width 450 and keep their original field.
    readonly int _square;
    internal bool Chambered => Kind == CaveKind.Town && _square >= 0;
    internal bool IndoorTown { get; set; }
    /// The hall that holds the whole town, and the segments as they are kept: with its mark after the others.
    internal ColossalHall? Colossal { get; }
    internal Segment[] Kept { get; }
    readonly int _outer; // the segments that lead to that hall; the others lie on its floor
    internal TownPlan? Town;
    byte[]? _townPayload;
    ulong? _townHash;
    internal byte[]? TownPayload => Town is { Identity: { } identity } plan ? _townPayload ??= TownLayoutData.Encode(plan, identity) : null;
    internal ulong? RegionalTownHash => TownPayload is { } payload ? _townHash ??= TownLayoutData.Hash(payload) : null;
    internal readonly SortedDictionary<string, double> TownPosts = new(StringComparer.Ordinal);
    /// How the town grows and who rules it, as it was in the save: kept whole, as up to 2.0 a clan could rule one.
    internal byte[]? TownData;
    internal readonly RoomState Digging = new();
    internal object? TownExtra = null; // what that mod makes of it
    internal double TownVisit, TownVisitUntil, TownRaid, TownRaidUntil;
    internal int TownVisits, TownRaids, TownPatrolLeg;
    public int Waves;
    public bool Furnished; // already has the residents' furniture
    public bool Accessible; // already checked that people can get in
    internal bool LegacyFurniture; // furnished by an older save, before the pieces were recorded one by one
    internal readonly List<string> Furniture = []; // ids of the residents' furniture placed in it
    internal int? LootWave; // loot of this wave still waits for the first visit
    internal int? Bringing; // this wave walked in with a player around: their things come once nobody is
    public readonly Passage Passage = new();
    public int EmptyChecks; // checks in a row with nobody standing
    internal long ClaimRevision = -1;

    Vector3[]? _rooms;
    float[]? _radii;
    Vector3[]? _patrolPoints;

    IEnumerable<Segment> WideSegments => Segments.Where(t => t.WidthA >= 60);

    /// The center of each room, on the floor.
    public Vector3[] Rooms => _rooms ??= [.. WideSegments.Select(t => FloorPoint(Chambered ? TownPlan.Street(t) : (t.A + t.B) / 2))];

    /// Half the width of each room, in the same order.
    public float[] Radii => _radii ??= [.. WideSegments.Select(t => t.WidthA)];

    /// Where a patrol walks: the middle of the corridors and around the rooms.
    public Vector3[] PatrolPoints => _patrolPoints ??= [.. Segments.Skip(2).Where(t => t.WidthA < 60).Select(t => FloorPoint((t.A + t.B) / 2)),
        .. WideSegments.SelectMany(t => Enumerable.Range(0, t.WidthA > 110 ? 8 : 3).Select(i => FloorPoint((t.A + t.B) / 2 + t.WidthA * 0.62f * AroundPoint(i * MathF.Tau / (t.WidthA > 110 ? 8 : 3)))))];

    /// Away from the mouth, turned to one side.
    public static Vector2 Outward(Vector2 forward, float spin)
    {
        var (sin, cos) = MathF.SinCos(spin);
        return new(-forward.X * cos + forward.Y * sin, -forward.X * sin - forward.Y * cos);
    }

    static Vector2 AroundPoint(float a) => new(MathF.Cos(a), MathF.Sin(a));

    /// The end of the branch that leads nowhere.
    public Vector3 DeadEnd => FloorPoint(Segments[^1].A);

    /// A few steps before it, clear of the ore.
    public Vector3 BeforeDeadEnd
    {
        get
        {
            var (end, before) = (Segments[^1].A, Segments[^2].A);
            return FloorPoint(Vector2.Distance(before, end) < 1 ? end : end + Vector2.Normalize(before - end) * 60);
        }
    }

    Vector3 FloorPoint(Vector2 p) => new(p.X, FloorAt(p.X, p.Y), p.Y);

    readonly Vector2 _min, _max;
    readonly float _phase;
    // The floor of a town has one height at every point, even around a fork.
    const float TownGrade = 0.57f;
    readonly (Vector2 Axis, float Length, float Slope, float Spread)[] _townGrades = [];

    public Cave(string id, int seed, Segment[] segments, Vector2 mouth, Vector2 forward, float setback)
    {
        Kept = segments;
        _outer = segments.Length;
        if (ColossalHall.Marks(segments[^1]))
        {
            var mark = segments[^1];
            segments = segments[..^1];
            _outer = (int)mark.WidthB;
            Colossal = new(mark, seed, segments);
        }
        (Id, Seed, Segments, Mouth, Forward, Setback) = (id, seed, segments, mouth, forward, setback);
        _square = Array.FindIndex(segments, t => t.WidthA == TownPlan.SquareWidth && t.WidthB == TownPlan.SquareEnd);
        if (_square >= 0)
            _townGrades = segments.Take(_square).Select(t =>
            {
                var delta = t.B - t.A;
                float length = delta.Length(), slope = (t.FloorB - t.FloorA) / length;
                return (delta / length, length, slope, slope / MathF.Sqrt(MathF.Max(0.0001f, TownGrade * TownGrade - slope * slope)));
            }).ToArray();
        _phase = seed % 1000 * 0.37f;
        (_min, _max) = (new(float.MaxValue), new(float.MinValue));
        foreach (var (from, to) in Boxes) (_min, _max) = (Vector2.Min(_min, from), Vector2.Max(_max, to));
        Origin = new((_min.X + _max.X) / 2, segments.Min(t => MathF.Min(t.FloorA, t.FloorB)) - 2, (_min.Y + _max.Y) / 2);
        Reach = Vector2.Distance(_min, _max) / 2;
        Heights = (Origin.Y - 2, segments.Max(t => MathF.Max(t.FloorA + 1.6f * t.HeightA, t.FloorB + 1.6f * t.HeightB)) + 30);
        if (Colossal is { } high) Heights = (Heights.Min, MathF.Max(Heights.Max, high.Base + ColossalHall.Roof + 60));
    }

    /// Seen from above, a box around each piece of the cave.
    internal IEnumerable<(Vector2 From, Vector2 To)> Boxes
    {
        get
        {
            foreach (var t in Segments) yield return Around(t, MathF.Max(t.WidthA, t.WidthB) * 1.35f + 34);
            if (Colossal is not null) yield return Around(Kept[^1], ColossalHall.HalfWidth + 110);

            static (Vector2, Vector2) Around(Segment t, float clearance) => (Vector2.Min(t.A, t.B) - new Vector2(clearance), Vector2.Max(t.A, t.B) + new Vector2(clearance));
        }
    }

    float _mouthFloor = float.NaN;

    /// Computed on first read, after Kind initializers ran: Chambered changes the floor model.
    internal float MouthFloor => float.IsNaN(_mouthFloor) ? (_mouthFloor = FloorAt(Mouth.X, Mouth.Y)) : _mouthFloor;

    string? _signature;
    public string Signature => _signature ??= $"{Id} {Seed}";
    public Vector3 Origin { get; }
    public float Reach { get; }
    internal (Vector2 Min, Vector2 Max) Bounds => (_min, _max);
    public (float Min, float Max) Heights { get; }

    /// Seen from above: distance to the wall (positive inside), floor, half width and half height.
    (float D, float Floor, float Width, float Height) TopView(float x, float z, bool planOnly = false, bool passagesOnly = false)
    {
        var p = new Vector2(x, z);
        float largest = float.MinValue;
        Span<float> d = stackalloc float[Segments.Length];
        Span<float> spot = stackalloc float[Segments.Length];
        for (int i = 0; i < _outer; i++)
        {
            ref readonly var s = ref Segments[i];
            var ab = s.B - s.A;
            float t = Math.Clamp(Vector2.Dot(p - s.A, ab) / MathF.Max(ab.LengthSquared(), 1e-3f), 0, 1);
            spot[i] = t;
            d[i] = s.WidthA + (s.WidthB - s.WidthA) * t - Vector2.Distance(p, s.A + ab * t);
            largest = MathF.Max(largest, d[i]);
        }
        float sum = 0, weights = 0, floor = 0, width = 0, height = 0;
        for (int i = 0; i < _outer; i++)
        {
            float missing = largest - d[i];
            if (missing > 120) continue;
            ref readonly var s = ref Segments[i];
            sum += MathF.Exp(-missing / Blend);
            float w = MathF.Exp(-missing / (Chambered ? 9 : 18));
            weights += w;
            floor += w * (s.FloorA + (s.FloorB - s.FloorA) * spot[i]);
            width += w * (s.WidthA + (s.WidthB - s.WidthA) * spot[i]);
            height += w * (s.HeightA + (s.HeightB - s.HeightA) * spot[i]);
        }
        float wrinkles = 4.5f * MathF.Sin(x * 0.071f + _phase) * MathF.Sin(z * 0.083f + _phase * 1.7f) + 2.5f * MathF.Sin(x * 0.17f + z * 0.13f + _phase);
        float ground = floor / weights + 1.3f * MathF.Sin(x * 0.083f + _phase) * MathF.Sin(z * 0.091f - _phase);
        if (TownHall is { } hall)
        {
            float level = Math.Clamp((d[^1] - 20) / 50, 0, 1);
            ground += (hall.FloorA - ground) * level * level * (3 - 2 * level);
        }
        if (Chambered)
        {
            if (!planOnly) ground = TownFloor(p);
            wrinkles += 10 * MathF.Sin(x * 0.023f + z * 0.017f + _phase) * MathF.Sin(z * 0.033f - _phase);
        }
        if (Chambered && largest > 0) wrinkles *= Math.Clamp(1 - largest / 45, 0, 1);
        if (Colossal is { } vast && !passagesOnly)
            return (MathF.Max(largest + Blend * MathF.Log(sum) + wrinkles, vast.Plan(p)), ground, width / weights, height / weights);
        return (largest + Blend * MathF.Log(sum) + wrinkles, ground, width / weights, height / weights);
    }

    /// Intersect the grades allowed by the passages and the flat shelves of the chambers.
    /// The midpoint of these two envelopes has the same slope bound as either envelope.
    float TownFloor(Vector2 p)
    {
        // The ground of a colossal hall is its own; at the ledge both are level.
        float own = Colossal is { } hall ? Mood.Step(-70, -20, hall.Outline(p)) : 0;
        if (own >= 1) return Colossal!.Ground(p);
        float low = float.NegativeInfinity, high = float.PositiveInfinity;
        for (int i = _square; i < Segments.Length && Colossal is null; i++)
        {
            var t = Segments[i];
            var ab = t.B - t.A;
            float u = Math.Clamp(Vector2.Dot(p - t.A, ab) / ab.LengthSquared(), 0, 1);
            float outside = MathF.Max(0, Vector2.Distance(p, t.A + u * ab) - (MathF.Min(t.WidthA, t.WidthB) - 10));
            float rise = TownGrade * outside;
            low = MathF.Max(low, t.FloorA - rise);
            high = MathF.Min(high, t.FloorA + rise);
        }
        for (int i = 0; i < Math.Min(_square, _outer); i++)
        {
            var t = Segments[i];
            var (axis, length, slope, spread) = _townGrades[i];
            var delta = p - t.A;
            float along = Vector2.Dot(delta, axis);
            float across = MathF.Abs(delta.X * axis.Y - delta.Y * axis.X);
            float reach = TownGrade * across;
            if (MathF.Max(t.FloorA, t.FloorB) - reach <= low && MathF.Min(t.FloorA, t.FloorB) + reach >= high) continue;

            float up = Math.Clamp(along - across * spread, 0, length);
            float down = Math.Clamp(along + across * spread, 0, length);
            high = MathF.Min(high, t.FloorA + slope * up + TownGrade * new Vector2(along - up, across).Length());
            low = MathF.Max(low, t.FloorA + slope * down - TownGrade * new Vector2(along - down, across).Length());
        }
        return own > 0 ? float.Lerp((low + high) / 2, Colossal!.Ground(p), own) : (low + high) / 2;
    }

    public float Inward(float x, float z) => Vector2.Dot(new Vector2(x, z) - Mouth, Forward);

    /// In front of this plane the entrance is open to the sky; no branch comes back there.
    float OpenSkyDepth(float x, float z) => Inward(x, z) - MathF.Max(Setback - 18, 0);

    float Section((float D, float Floor, float Width, float Height) c, float x, float y, float z)
    {
        float f = Passages(c, x, y, z);
        return Colossal is { } hall && hall.Outline(new(x, z)) is var outline && outline > -ColossalHall.Bulge
            ? MathF.Max(f, hall.Hollow(outline, x, y, z, c.Floor)) : f;
    }

    float Passages((float D, float Floor, float Width, float Height) c, float x, float y, float z)
    {
        float s = FloorWidth * MathF.Max(0, (c.Width - c.D) / c.Width), h = (y - c.Floor - FloorCut * c.Height) / c.Height;
        float f = (1 - MathF.Sqrt(s * s + h * h)) * MathF.Min(c.Width, c.Height);
        return f < -30 || f > 30 ? f : f + Relief(x, y - c.Floor, z);
    }

    /// Ledges, niches and layers in the rock. Almost always carved outward, so they take no room from people walking along the wall.
    float Relief(float x, float y, float z)
    {
        float large = MathF.Sin(x * 0.047f + y * 0.031f + _phase) * MathF.Sin(z * 0.053f - y * 0.04f + _phase * 2.3f);
        float middle = MathF.Sin(x * 0.11f - z * 0.06f + _phase * 1.3f) * MathF.Sin(y * 0.13f + z * 0.09f) * MathF.Sin(z * 0.12f + x * 0.05f);
        float layer = MathF.Abs(MathF.Sin(y * 0.085f + 0.7f * MathF.Sin(x * 0.021f + _phase) + 0.7f * MathF.Sin(z * 0.018f)));
        return 4 + 7 * large + 6 * middle - 5 * layer * Math.Clamp(y / 25, 0, 1);
    }

    /// Distance to the wall, in plan: positive where people walk.
    public float Clearance(float x, float z) => TopView(x, z, planOnly: true).D;

    /// The ceiling as sculpted.
    public float? CeilingAt(float x, float z)
    {
        var c = TopView(x, z);
        if (Section(c, x, c.Floor + FloorCut * c.Height, z) <= 0) return null;
        float y = c.Floor + FloorCut * c.Height;
        while (y < Heights.Max && Section(c, x, y, z) > 0) y += 2;
        return y;
    }

    bool Outside(float x, float z) => x < _min.X || z < _min.Y || x > _max.X || z > _max.Y;

    public float Inside(Vector3 p)
    {
        if (Outside(p.X, p.Z) || p.Y < Heights.Min || p.Y > Heights.Max || OpenSkyDepth(p.X, p.Z) <= 0) return -1;
        var c = TopView(p.X, p.Z);
        return p.Y < c.Floor - 1 ? -1 : Section(c, p.X, p.Y, p.Z);
    }

    public float Field(Vector3 m)
    {
        if (Outside(m.X, m.Z)) return -50;
        var c = TopView(m.X, m.Z);
        return MathF.Min(MathF.Min(Section(c, m.X, m.Y, m.Z), m.Y - c.Floor), OpenSkyDepth(m.X, m.Z));
    }

    internal bool LotColumn(Vector2 p, float floor, float? top)
    {
        var c = TopView(p.X, p.Y);
        if (MathF.Abs(c.Floor - floor) > 0.25f || OpenSkyDepth(p.X, p.Y) < 5
            || Section(c, p.X, floor + 20, p.Y) < 5) return false;
        return top is not { } roof || Section(c, p.X, floor + roof + 8, p.Y) >= 5;
    }

    public bool InPlan(float x, float z) => !Outside(x, z) && OpenSkyDepth(x, z) > 0 && TopView(x, z, planOnly: true).D > 0;

    internal bool CoversBuilding(Vector3 root, Vector3 center)
    {
        if (Outside(root.X, root.Z) || Inward(root.X, root.Z) < Setback + 52 || OpenSkyDepth(root.X, root.Z) <= 0) return false;
        var column = TopView(root.X, root.Z, planOnly: true);
        if (column.D <= 0) return false;
        if (root.Y >= Heights.Min && root.Y <= Heights.Max)
        {
            if (Chambered) column.Floor = TownFloor(new(root.X, root.Z));
            if (root.Y >= column.Floor - 1 && Section(column, root.X, root.Y, root.Z) > 0) return true;
        }
        return Inside(center) > 0;
    }

    public float FloorAt(float x, float z) => TopView(x, z).Floor;

    public Vector3 FloorNormal(float x, float z) =>
        Vector3.Normalize(new(FloorAt(x - 4, z) - FloorAt(x + 4, z), 8, FloorAt(x, z - 4) - FloorAt(x, z + 4)));

    public float Ceiling(float x, float z)
    {
        var c = TopView(x, z);
        if (Colossal is { } hall && hall.Outline(new(x, z)) is > 0 and var outline) return hall.Base + ColossalHall.Vault(outline);
        return c.Floor + (1 + FloorCut) * c.Height;
    }

    public bool NearMouth(Vector3 p) => Vector2.Distance(new(p.X, p.Z), Mouth) < Setback + 200;

    ushort[]? _townCut;

    /// Calculate the new town's cut during search. The patch still reads the current terrain when applied.
    internal IEnumerable<int> PrepareTownTrench()
    {
        var (column, row, columns, rows) = TrenchFrame();
        var cut = new ushort[columns * rows];
        Array.Fill(cut, ushort.MaxValue);
        for (int z = 0; z < rows; z++)
        {
            for (int x = 0; x < columns; x++)
            {
                if (CutHeight(column + x, row + z) is { } raw) cut[z * columns + x] = raw;
                if (Colossal is not null && x % 32 == 31) yield return z;
            }
            yield return z;
        }
        _townCut = cut;
    }

    /// The trench people walk in.
    public TerrainPatch Trench(Func<int, int, int, int, ushort[]> read)
    {
        var (column, row, columns, rows) = TrenchFrame();
        var samples = read(column, row, columns, rows);
        var changed = new bool[samples.Length];
        var cut = _townCut;
        _townCut = null;
        for (int n = 0; n < samples.Length; n++)
        {
            ushort? raw = cut is not null ? cut[n] : CutHeight(column + n % columns, row + n / columns);
            if (raw is not { } fresh || fresh >= samples[n]) continue;
            (samples[n], changed[n]) = (fresh, true);
        }
        return new TerrainPatch(Id, column, row, columns, rows, samples, changed);
    }

    (int Column, int Row, int Columns, int Rows) TrenchFrame()
    {
        var clearance = new Vector2(IsRamp ? SlopeReach : 0);
        var (c0, l0) = WorldLayout.ToSample(MathF.Min(_min.X, Mouth.X - clearance.X), MathF.Min(_min.Y, Mouth.Y - clearance.Y));
        var (c1, l1) = WorldLayout.ToSample(MathF.Max(_max.X, Mouth.X + clearance.X), MathF.Max(_max.Y, Mouth.Y + clearance.Y));
        int column = (int)Math.Floor(c0), row = (int)Math.Floor(l0);
        return (column, row, (int)Math.Ceiling(c1) - column + 1, (int)Math.Ceiling(l1) - row + 1);
    }

    ushort? CutHeight(int column, int row)
    {
        var (x, z) = WorldLayout.FromSample(column, row);
        var point = new Vector2((float)x, (float)z);
        if (Inward(point.X, point.Y) < -1) return null;
        // Outside the blended cut there is no floor to calculate.
        if (Chambered && Inward(point.X, point.Y) > Setback + 52)
        {
            bool near = false;
            float reach = Margin + 17 + Blend * MathF.Log(Segments.Length);
            foreach (var t in Segments)
                if (NearCut(t, point, reach)) { near = true; break; }
            near |= Colossal?.Outline(point) >= -Margin;
            if (!near) return null;
        }
        var p = TopView(point.X, point.Y, planOnly: Chambered);
        float? height = p.D >= -Margin ? Chambered ? TownFloor(point) : p.Floor : null;
        if (Crumbled(point.X, point.Y) is { } soil) height = height is { } a ? MathF.Min(a, soil) : soil;
        return height is { } fresh ? WorldLayout.HeightToRaw(fresh) : null;

        static bool NearCut(Segment t, Vector2 p, float margin)
        {
            var ab = t.B - t.A;
            float u = Math.Clamp(Vector2.Dot(p - t.A, ab) / ab.LengthSquared(), 0, 1);
            float reach = MathF.Max(t.WidthA, t.WidthB) + margin;
            return Vector2.DistanceSquared(p, t.A + u * ab) <= reach * reach;
        }
    }

    /// Only the part of the trench open to the sky in front of the mouth, which is also drawn.
    public TerrainPatch Entrance(TerrainPatch trench)
    {
        var changed = new bool[trench.Raw.Length];
        for (int n = 0; n < changed.Length; n++)
        {
            int i = n % trench.Columns, j = n / trench.Columns;
            var (x, z) = WorldLayout.FromSample(trench.Column0 + i, trench.Row0 + j);
            changed[n] = trench.TryGet(trench.Column0 + i, trench.Row0 + j, out _)
                && (OpenSkyDepth((float)x, (float)z) < Seam || Crumbled((float)x, (float)z) is not null);
        }
        return new TerrainPatch(trench.Id, trench.Column0, trench.Row0, trench.Columns, trench.Rows, trench.Raw, changed);
    }

    /// The drawn terrain stays dug this far past the mouth: a sample and a half, so the floor meets the rock.
    const float Seam = 28;

    /// The ground seen from outside, ramp included.
    public float VisibleGround(float x, float z, Func<float, float, float> height)
    {
        float outside = height(x, z), inside = Inward(x, z);
        if (Crumbled(x, z) is { } soil) outside = MathF.Min(outside, soil);
        if (inside < 0 || OpenSkyDepth(x, z) > Seam - 9) return outside;
        var c = TopView(x, z);
        return c.D > -8 ? MathF.Min(outside, c.Floor) : outside;
    }

    public Mesh Mask() => Surface(true);
    public Mesh Rock(ICavity[] neighbors) => Surface(false);

    public (Vector2 Point, Vector2 Forward) Wall => (Mouth + Forward * MathF.Max(Setback - 18, 0), Forward);
    (Vector2 Point, Vector2 Forward)? ICavity.Entrance => Wall;

    public IEnumerable<Vector2> Corners
    {
        get
        {
            foreach (var t in Segments)
                foreach (var (p, l) in new[] { (t.A, t.WidthA), (t.B, t.WidthB) })
                    for (int x = -1; x <= 1; x += 2)
                        for (int y = -1; y <= 1; y += 2) yield return p + new Vector2(x, y) * (l * 1.35f + 24);
            if (Colossal is not null)
                for (int i = 0; i < 4; i++) yield return new(i % 2 == 0 ? _min.X : _max.X, i < 2 ? _min.Y : _max.Y);
        }
    }

    Mesh Surface(bool closed)
    {
        if (Chambered) return TownSurface(closed);
        float cell = TownHall is null ? Cell : 12;
        int nx = (int)((_max.X - _min.X) / cell) + 2, nz = (int)((_max.Y - _min.Y) / cell) + 2;
        int ny = (int)((Heights.Max - Heights.Min + 2 * cell) / cell) + 2;
        var sculpture = new Sculpture(new(_min.X, Heights.Min - cell, _min.Y), nx, ny, nz, cell);
        for (int k = 0; k < nz; k++)
            for (int i = 0; i < nx; i++)
            {
                var p = sculpture.At(i, 0, k);
                var c = TopView(p.X, p.Z);
                float open = closed ? OpenSkyDepth(p.X, p.Z) : float.MaxValue;
                for (int j = 0; j < ny; j++)
                {
                    float y = p.Y + j * cell;
                    sculpture.Field[sculpture.I(i, j, k)] = MathF.Min(MathF.Min(Section(c, p.X, y, p.Z), y - c.Floor), open);
                }
            }
        var slopes = new Dictionary<Vector3, (bool Floor, Vector3 Slope)>();
        // The lid over the mouth exists only in the mask; the rock is cut straight there.
        return closed ? sculpture.Mesh(Origin, true, (_, flat) => flat)
            : sculpture.Mesh(Origin, true, Normal).Clip(p => OpenSkyDepth(p.X + Origin.X, p.Z + Origin.Z));

        Vector3 Normal(Vector3 m, Vector3 flat)
        {
            if (!slopes.TryGetValue(m, out var at))
            {
                var here = TopView(m.X, m.Z);
                slopes[m] = at = m.Y < here.Floor + 2 ? (true, FloorNormal(m.X, m.Z))
                    : (false, Sculpture.Slope((x, y, z) => Section(x == m.X && z == m.Z ? here : TopView(x, z), x, y, z), m, 1));
            }
            return at.Floor ? at.Slope : Sculpture.Normal(at.Slope, flat);
        }
    }

    internal const float TownCell = 16;

    /// Each tile owns its edges; the two extra columns let adjacent tiles compute the same vertices.
    Mesh TownSurface(bool closed)
    {
        const int tile = 12, halo = 1;
        const float cell = TownCell, span = tile * cell;
        var mesh = new Mesh();
        var first = new Vector2(MathF.Floor(_min.X / span), MathF.Floor(_min.Y / span));
        var last = new Vector2(MathF.Floor(_max.X / span), MathF.Floor(_max.Y / span));
        const int samples = tile + 1 + 2 * halo;
        var columns = new (float D, float Floor, float Width, float Height)[samples, samples];
        for (int z = (int)first.Y; z <= last.Y; z++)
            for (int x = (int)first.X; x <= last.X; x++)
            {
                var lo = new Vector2(x * span, z * span);
                var mid = lo + new Vector2(span / 2);
                if (!Segments.Take(_outer).Any(s => Close(s, mid, span * 0.708f + cell * 1.5f))) continue;
                float low = float.MaxValue, high = float.MinValue;
                for (int k = 0; k < samples; k++)
                    for (int i = 0; i < samples; i++)
                    {
                        var p = lo + cell * new Vector2(i - halo, k - halo);
                        var c = columns[i, k] = TopView(p.X, p.Y, passagesOnly: true);
                        if (c.D < -(c.Width * 0.48f + 32)) continue;
                        low = MathF.Min(low, c.Floor);
                        high = MathF.Max(high, c.Floor + 1.55f * c.Height + 28);
                    }
                if (low > high) continue;
                low = MathF.Floor(low / cell) * cell - 2 * cell;
                int ny = (int)MathF.Ceiling((high - low) / cell) + 2;
                var sculpture = new Sculpture(new(lo.X - cell, low, lo.Y - cell), samples, ny, samples, cell);
                for (int k = 0; k < samples; k++)
                    for (int i = 0; i < samples; i++)
                    {
                        var p = sculpture.At(i, 0, k);
                        var c = columns[i, k];
                        float open = closed ? OpenSkyDepth(p.X, p.Z) : float.MaxValue;
                        for (int j = 0; j < ny; j++)
                        {
                            float y = low + j * cell;
                            sculpture.Field[sculpture.I(i, j, k)] = MathF.Min(MathF.Min(Passages(c, p.X, y, p.Z), y - c.Floor), open);
                        }
                    }
                mesh.Append(sculpture.Mesh(Origin, true, closed ? (_, flat) => flat : Normal, Owns, ownLowerEdge: true), Matrix4x4.Identity);

                Vector3 Normal(Vector3 m, Vector3 flat) => Sculpture.Normal(sculpture.Sample, m, flat, 1);
                // A crossed edge belongs to the tile containing its lower grid endpoint.
                bool Owns(Vector3 p) => p.X >= lo.X && p.X < lo.X + span && p.Z >= lo.Y && p.Z < lo.Y + span;
            }
        if (Colossal is { } hall)
        {
            if (closed) mesh.Append(hall.Walls(Origin, true), Matrix4x4.Identity);
            else
            {
                // The passages and the walls of the hall end a little inside each other; the ground of the hall lies whole under both.
                mesh = mesh.Clip(p => 6 - hall.Hollow(p + Origin));
                mesh.Append(hall.Walls(Origin).Clip(p => Vector2.DistanceSquared(new Vector2(p.X + Origin.X, p.Z + Origin.Z), hall.Door) > 300 * 300 ? 1
                    : Overlap(p + Origin)), Matrix4x4.Identity);
                mesh.Append(hall.Floor(Origin), Matrix4x4.Identity);

                // The grids of the two differ, and over the door the sky showed between them: the wall of the hall hangs lower there.
                float Overlap(Vector3 m)
                {
                    var c = TopView(m.X, m.Z, passagesOnly: true);
                    return 4 + 8 * Mood.Step(0.7f, 1.2f, (m.Y - c.Floor) / MathF.Max(c.Height, 1)) - Passages(c, m.X, m.Y, m.Z);
                }
            }
        }
        return closed ? mesh : mesh.Clip(p => OpenSkyDepth(p.X + Origin.X, p.Z + Origin.Z));

        static bool Close(Segment t, Vector2 p, float padding)
        {
            var ab = t.B - t.A;
            float u = Math.Clamp(Vector2.Dot(p - t.A, ab) / MathF.Max(ab.LengthSquared(), 0.001f), 0, 1);
            float reach = MathF.Max(t.WidthA, t.WidthB) * 1.55f + 65 + padding;
            return Vector2.DistanceSquared(p, t.A + u * ab) <= reach * reach;
        }

    }

    #region Entrance on open ground

    /// Does the entrance go down a ramp instead of through a mountain wall?
    public bool IsRamp => Segments[0].FloorA - Segments[0].FloorB > 5;

    /// How far the slope beside the ramp can reach.
    const float SlopeReach = 130;

    /// Height of the soil that slid around the ramp. null where the ground stays as it was.
    float? Crumbled(float x, float z)
    {
        if (!IsRamp) return null;
        float a = OpenSkyDepth(x, z), inside = Inward(x, z);
        if (a > 70 || inside < -1) return null;
        var t = Segments[0];
        float wide = t.WidthA, sideways = MathF.Abs(Vector2.Dot(new Vector2(x, z) - Mouth, new(-Forward.Y, Forward.X)));
        // On top of the cave the soil stays; there it only slopes down at the sides.
        if (a > 0 && sideways < wide * 1.3f + 22) return null;
        float far = new Vector2(MathF.Max(a, 0), MathF.Max(sideways - wide + 6, 0)).Length();
        if (far <= 0 || far > SlopeReach) return null;
        // The hole of a town is made of many pieces that go down alike.
        float floor = TownHall is null && !Chambered ? t.FloorA + (t.FloorB - t.FloorA) * Math.Clamp(inside / Vector2.Distance(t.A, t.B), 0, 1)
            : t.FloorA + (t.FloorB - t.FloorA) * Math.Clamp(inside, 0, Setback + 60) / Vector2.Dot(t.B - t.A, Forward);
        float skewed = 0.95f + 0.25f * MathF.Sin(x * 0.031f + z * 0.022f + _phase) + 0.12f * MathF.Sin(x * 0.083f - z * 0.067f + _phase * 2);
        return floor + far * skewed;
    }

    /// Worn by the slide beside the ramp, and not part of what people walk in.
    internal bool Hollow(float x, float z) => Crumbled(x, z) is not null && TopView(x, z).D < -30;

    /// The stone the mouth opens from, a single mass with the hole under it: an outcrop on open ground, the hillside itself on a mountain.
    public Mesh Outcrop(Func<float, float, float> ground)
    {
        var r = new Random(Seed * 17 + 3);
        Vector2 side = new(-Forward.Y, Forward.X), plane = Mouth + Forward * MathF.Max(Setback - 18, 0);
        float wide = Segments[0].WidthA, tall = Segments[0].HeightA, floor = FloorAt(plane.X, plane.Y), arch = floor + 1.55f * tall;
        float top = IsRamp ? MathF.Max(ground((plane + Forward * 60).X, (plane + Forward * 60).Y), arch + 6) + Between(14, 26) : arch + 40;
        float skew = Between(-18, 18), thickness = Between(26, 36);
        // Center (inward, sideways, height) and size of each block.
        var blocks = new List<(Vector3 C, Vector3 R)>
        {
            (new(44, Between(-10, 10), floor + 0.5f * tall), new(Between(58, 72), wide * 1.35f + Between(48, 66), top - floor - 0.5f * tall)),
            (new(30, -(wide + Between(48, 66)), floor + Between(8, 24)), new(Between(44, 58), Between(48, 64), Between(48, 74))),
            (new(30, wide + Between(48, 66), floor + Between(8, 24)), new(Between(44, 58), Between(48, 64), Between(48, 74))),
            (new(Between(8, 20), Between(-24, 24), top - 14), new(Between(30, 40), Between(40, 62), Between(14, 22))),
            (new(Between(60, 90), Between(-50, 50), top - 22), new(Between(40, 60), Between(40, 60), Between(24, 34))),
        };
        for (int i = r.Next(2, 5); i > 0; i--)
            blocks.Add((new(Between(-34, 0), (r.Next(2) * 2 - 1) * (wide + Between(22, 60)), floor + Between(-4, 10)), new(Between(14, 26), Between(14, 26), Between(14, 34))));

        float Field(float x, float y, float z)
        {
            var p = new Vector2(x, z);
            float a = Vector2.Dot(p - plane, Forward), l = Vector2.Dot(p - plane, side), f = -1000;
            if (!IsRamp)
            {
                // On a wall it is the hillside itself, thickened around the hole and more so above it.
                var d = new Vector2(l - skew, (y - floor - 0.7f * tall) * 1.15f);
                float far = (d.Length() + 16 * MathF.Sin(l * 0.037f + _phase) + 12 * MathF.Sin(y * 0.061f + 2 * _phase)) / (wide + 78);
                float shell = (thickness + (y > arch - 12 ? 10 : 0)) * Math.Clamp(1.5f - 1.5f * far, 0, 1) - 5;
                var behind = p + Forward * shell;
                f = MathF.Min(Math.Clamp((ground(behind.X, behind.Y) - y) * 0.6f, -24, 24), 60 - a);
                if (shell <= -5) f = MathF.Min(f, -2);
            }
            else foreach (var (c, size) in blocks)
            {
                var d = new Vector3(a, l, y) - c;
                float updated = (1 - (d / size).Length()) * MathF.Min(size.X, MathF.Min(size.Y, size.Z)), k = Math.Clamp(0.5f + (updated - f) / 40, 0, 1);
                f = f + (updated - f) * k + 20 * k * (1 - k);
            }
            if (f < -30) return f;
            // Broken layers and cracks, like the walls inside.
            float layer = MathF.Abs(MathF.Sin(y * 0.1f + 0.8f * MathF.Sin(x * 0.023f + _phase) + 0.8f * MathF.Sin(z * 0.019f)));
            float crack = MathF.Abs(MathF.Sin(x * 0.052f + z * 0.037f + 0.6f * MathF.Sin(y * 0.05f) + _phase));
            float before = f;
            f += 5 - 7 * layer + 6 * MathF.Sin(x * 0.061f + y * 0.043f + _phase) * MathF.Sin(z * 0.057f - y * 0.03f) - 7 * MathF.Pow(1 - crack, 6)
                + 3 * MathF.Sin(x * 0.17f + y * 0.11f) * MathF.Sin(z * 0.19f + _phase);
            if (!IsRamp && before <= -2 && f > 0) f = -0.5f;
            // The mouth, flared outward, with rock hanging from the top so it is not a perfect arch.
            var flat = TopView(x, z);
            float tip = MathF.Max(0, MathF.Sin(l * 0.11f + _phase) + 0.8f * MathF.Sin(l * 0.23f + a * 0.06f + 2 * _phase) + 0.4f)
                * 9 * Math.Clamp((y - flat.Floor - 30) / 18, 0, 1) * Math.Clamp((45 - MathF.Abs(a + 6)) / 20, 0, 1);
            return MathF.Min(f, -Section(flat, x, MathF.Max(y, flat.Floor + 2), z) - 1 - Math.Clamp(-a, 0, 50) * (0.3f + 0.2f * MathF.Sin(l * 0.045f + _phase)) + tip);
        }

        const float cell = 6;
        float radius = wide + (IsRamp ? 150 : 100);
        var center = plane + Forward * 30;
        int n = (int)(2 * radius / cell) + 2, ny = (int)((top + 50 - (floor - 30)) / cell) + 2;
        var sculpture = new Sculpture(new(center.X - radius, floor - 30, center.Y - radius), n, ny, n, cell);
        for (int k = 0; k < n; k++)
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < n; i++)
                {
                    var p = sculpture.At(i, j, k);
                    sculpture.Field[sculpture.I(i, j, k)] = Field(p.X, p.Y, p.Z);
                }
        return sculpture.Mesh(Origin, false, (m, flat) => Sculpture.Normal(Field, m, flat, -1));

        float Between(float a, float b) => a + (b - a) * r.NextSingle();
    }

    #endregion

    const int MostTownData = 4 << 20;

    /// A clan has a town of its own in it: known from the save too, when the mod that rules it is not there.
    internal bool Ruled => TownRules.Now.Rules(this);

    public void Save(BinaryWriter w)
    {
        w.Write(Id); w.Write(Seed); w.Write(Populated); w.Write((byte)Kind);
        w.Write(Groups.Count);
        foreach (var g in Groups) { w.Write(g.Tag); w.Write(g.Behavior); w.Write(g.Patrols); }
        // The blanks are the fields of format 6 (Seen, Known, ByPlayer, PlayerBuilt): the faction data now follows the segments.
        w.Write(Who); w.Write(Animal); w.Write(false); w.Write(""); w.Write(ClearedAt); w.Write(Waves); w.Write(false); w.Write(Furnished); w.Write(false); w.Write(Accessible);
        w.Write(Mouth.X); w.Write(Mouth.Y); w.Write(Forward.X); w.Write(Forward.Y); w.Write(Setback);
        w.Write(Kept.Length);
        foreach (var t in Kept)
        {
            w.Write(t.A.X); w.Write(t.A.Y); w.Write(t.B.X); w.Write(t.B.Y);
            w.Write(t.FloorA); w.Write(t.FloorB);
            w.Write(t.WidthA); w.Write(t.WidthB);
            w.Write(t.HeightA); w.Write(t.HeightB);
        }
        w.Write(Owner); w.Write(ClearedFaction);
        w.Write(Known.Count);
        foreach (var (faction, seen) in Known) { w.Write(faction); w.Write(seen); }
        w.Write(LegacyFurniture);
        w.Write(Furniture.Count);
        foreach (string site in Furniture) w.Write(site);
        w.Write(LootWave ?? (Bringing is { } wave ? -2 - wave : -1));
        w.Write(Gated);
        if (Kind == CaveKind.Town)
        {
            TownLife.Write(this, w);
            w.Write(IndoorTown);
            w.Write(TownPayload is not null);
            if (TownPayload is { } payload) w.Write(payload);
        }
        var data = TownRules.Now.Save(this);
        w.Write(data?.Length ?? 0);
        if (data is not null) w.Write(data);
        Digging.Write(w);
    }

    public static Cave Read(BinaryReader r, int version)
    {
        string id = r.ReadString();
        int seed = r.ReadInt32();
        bool populated = r.ReadBoolean();
        var kind = version >= 3 ? (CaveKind)r.ReadByte() : CaveKind.Den;
        Group[] groups = version >= 3 ? [.. Enumerable.Range(0, r.ReadInt32()).Select(_ => new Group(r.ReadString(), r.ReadString(), r.ReadBoolean()))] : [];
        var life = version >= 6
            ? (Who: r.ReadString(), Animal: r.ReadBoolean(), Seen: r.ReadBoolean(), Known: r.ReadString(), ClearedAt: r.ReadDouble(), Waves: r.ReadInt32(), ByPlayer: r.ReadBoolean(), Furnished: r.ReadBoolean(), PlayerBuilt: r.ReadBoolean(), Accessible: r.ReadBoolean())
            : ("", false, false, "", -1, 0, false, kind is not (CaveKind.Den or CaveKind.Empty), false, false);
        Vector2 mouth = V(), forward = V();
        float setback = r.ReadSingle();
        var segments = new Segment[r.ReadInt32()];
        for (int i = 0; i < segments.Length; i++)
            segments[i] = new(V(), V(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        var cave = new Cave(id, seed, segments, mouth, forward, setback)
        {
            Kind = kind, Populated = populated, Who = life.Who, Animal = life.Animal, _oldKnown = life.Seen ? life.Known : null, ClearedAt = life.ClearedAt, Waves = life.Waves,
            _oldCleared = life.ByPlayer, Furnished = life.Furnished, _oldBuilt = life.PlayerBuilt, Accessible = life.Accessible,
        };
        cave.Groups.AddRange(groups);
        if (version >= 7)
        {
            cave.Owner = r.ReadInt32();
            cave.ClearedFaction = r.ReadInt32();
            for (int n = r.ReadInt32(); n > 0; n--) cave.Known.Add(r.ReadInt32(), r.ReadString());
        }
        cave.LegacyFurniture = version < 8 ? cave.Furnished : r.ReadBoolean();
        if (version >= 8)
        {
            for (int n = r.ReadInt32(); n > 0; n--) cave.Furniture.Add(r.ReadString());
            int wave = r.ReadInt32();
            if (wave >= 0) cave.LootWave = wave;
            else if (wave < -1) cave.Bringing = -2 - wave; // older versions read it as none
        }
        cave.Gated = version >= 12 && r.ReadBoolean();
        byte[] growth = [];
        if (version >= 14 && kind == CaveKind.Town)
        {
            TownLife.Read(cave, r);
            if (version == 17) growth = OldTowns.Take(r, ruled: false);
            cave.IndoorTown = version >= 15 && r.ReadBoolean();
            if (version >= 16 && r.ReadBoolean()) TownLayoutData.Read(cave, r);
        }
        if (version == 17)
        {
            byte[] ruled = r.ReadBoolean() ? OldTowns.Take(r, ruled: true) : [];
            if (ruled.Length > 0 && kind != CaveKind.Town) growth = OldTowns.Take(r, ruled: false);
            if (growth.Length > 0) OldTowns.Rooms(growth, cave.Digging);
            cave.TownData = growth.Length == 0 ? null : [(byte)(ruled.Length > 0 ? 1 : 0), .. ruled, .. growth];
        }
        else if (version >= 18 && r.ReadInt32() is var length && length != 0)
            cave.TownData = length is > 0 and <= MostTownData && r.ReadBytes(length) is { } all && all.Length == length ? all : throw new InvalidDataException("Invalid underground town data");
        TownRules.Now.Load(cave);
        if (version >= 18) cave.Digging.Read(r); // after what the second mod kept, which may be older
        return cave;

        Vector2 V() => new(r.ReadSingle(), r.ReadSingle());
    }

    /// Hands what a single player save knew about the cave to the faction that now plays it.
    internal void Migrate(int faction)
    {
        if (_oldKnown is { } seen) Known[faction] = seen;
        if (_oldCleared) ClearedFaction = faction;
        if (_oldBuilt) Owner = faction;
        (_oldKnown, _oldCleared, _oldBuilt) = (null, false, false);
    }

    /// Standing on the cave floor, give or take a step.
    internal bool Holds(Vector3 p) => InPlan(p.X, p.Z) && MathF.Abs(p.Y - FloorAt(p.X, p.Z)) < 25;

    /// Is it a gate across the mouth? Its origin is at one end of it, so it may be well to the side.
    internal bool Across(BuildSite site) => Vector2.Distance(new(site.Position.X, site.Position.Z), Wall.Point) < 180 && Halls.BuildData(site.Record) is { IsWallGate: true } && Halls.Measure(site.Record) is { } size
        && Fused.Across(size.Place(site.Position, site.Rotation), Wall);

    IEnumerable<BuildSite> Gates(World world) => Owner < 0 ? [] : world.Buildings.All.Where(site => site.Owner == Owner && !site.TownBuilt && !site.Stowed && site.Carried is null
        && site.Complete && !site.Destroyed && Across(site));

    /// true when that changed.
    internal bool LookForGate(World world) => Gated != (Gated = Gates(world).Any());

    /// Locked and whole: animals give up, people have to break it down.
    internal bool Barred(World world) => ShutGate(world) is not null;
    internal string? ShutGate(World world) => Gated ? Gates(world).FirstOrDefault(site => world.Fixtures.IsShut(site.Id))?.Id : null;

    /// The cave belongs to the first faction of players that builds in it, for as long as something of theirs stands there.
    internal void Claim(World world)
    {
        if (IsTown || Ruled) return;
        int heir = -1;
        foreach (var site in world.Buildings.All)
        {
            var p = site.Position;
            if (site.TownBuilt || site.Stowed || site.Carried is not null || !Holds(p) && !Across(site)
                || world.Players.Of(site.Owner) is null) continue;
            if (site.Owner == Owner) return;
            if (heir < 0) heir = site.Owner;
        }
        Owner = heir;
        if (Owner >= 0) Known.TryAdd(Owner, "?");
    }
}
