using System.Numerics;
using Meitou.Data.World;

namespace Excavation;

/// A chunk that comes out in one go, like a pick hit in Enshrouded. Center in the plane of the shape.
public sealed class Bite(Vector2 center, float level)
{
    public Vector2 Center { get; } = center;
    public float Level { get; } = level; // height of the ground after it
    public List<int> Samples { get; } = [];
    public float Volume { get; set; }
    public float Done { get; set; }
    public bool Open => Done >= Volume;
    public bool Inherited { get; set; } // the neighboring piece had already removed this soil
}

/// A dig in progress: the shape is painted on the terrain and the hole opens bite by bite.
/// A single TerrainPatch per dig, replaced at every bite.
public sealed partial class Dig
{
    const float Step = 36; // each bite takes 2 x 2 terrain points
    const float LayerHeight = 10; // steps of 10 by 18 units (29 degrees): diggers can still walk between layers
    const float MaxNewPitDepth = 180; // a new pit is not planned where the ground above it is higher than this

    public string Id { get; internal set; } = "";
    internal int Owner { get; set; } = -1;
    internal string? Planner { get; set; }
    public Plan Plan { get; private set; }
    public bool Downward { get; private init; }
    public FloorLink? Below { get; private init; }
    public float Volume { get; private set; } // m³ of the whole dig, minus what came from the neighbor
    public float Done => _bites.Sum(m => m.Inherited ? 0 : m.Done);

    int _column, _row, _columns, _rows;
    ushort[] _ground = []; // as it was before the dig
    float _floor;
    float _rise; // how much the ramp floor rises per unit forward
    Bite[] _bites = []; // in digging order

    /// The cavity open so far; null while nothing came out, and for a downward dig, which is a hole open to the sky.
    public Tunnel? Tunnel
    {
        get
        {
            if (Downward || IsRamp || !Started) return null;
            if (Breakthrough is { } breach)
            {
                var opened = new Tunnel(Plan, _floor, MathF.Min(Plan.Shape.End + 4, breach.End), Ramp: breach.Ramp);
                return opened.End > opened.Start + 6 ? opened : null;
            }
            float end = Plan.Shape.End + 4;
            if (Array.Find(_bites, m => !m.Open) is { } forward)
            {
                var rank = _bites.Where(m => m.Center.X == forward.Center.X).ToArray();
                end = forward.Center.X - 9 + Step * rank.Count(m => m.Open) / rank.Length;
            }
            return new(Plan, _floor, end, Ramp: Slope);
        }
    }

    public float Floor => _floor;
    public bool IsRamp => Plan.Shape.Name == Shape.RampName;
    public float Rise => _rise;
    /// Stairs rise that much from one end to the other, a ramp that much per unit.
    BreachRamp? Slope => Levels.Slope(Plan, _floor, _rise);
    internal float FloorAt(Vector2 map) => FloorAt(Plan.ToShape(map.X, map.Y).X);

    /// How far forward the dig is already done.
    public float Advance => Array.Find(_bites, m => !m.Open) is { } m ? MathF.Max(0, m.Center.X - 18) : Plan.Shape.End;
    public float Top { get; private set; } // the highest ground inside the shape

    /// How many are digging and how many m³ they take out per second, for the panel.
    public volatile int People;
    internal volatile Stall Why;
    public volatile float Pace;
    public string Name => Building is not null && !Plan.Shape.IsStairs ? "Hall" : Below is not null ? $"{Plan.Shape.Name} (lower level)" : Downward ? $"{Plan.Shape.Name} (down)" : Plan.Shape.Name;
    public float Progress => Volume <= 0 ? 1 : Math.Clamp(Done / Volume, 0, 1);

    /// Placed is only a plan; ordered is work for the diggers.
    public volatile bool Ordered;
    public bool Finished => _givenUp || Array.TrueForAll(_bites, m => m.Open);
    volatile bool _givenUp; // the player gave up on the rest; what is already open stays open
    public bool Started => Building is not null || (Below is not null ? !_givenUp && Finished : Array.Exists(_bites, m => m.Open && !m.Inherited));

    /// The building this space opened for; null for a dig made by hand.
    internal string? Building => Halls.BuildingOf(Planner);
    /// False for a hall that only needed a higher roof.
    internal bool HasSoil => _bites.Length > 0;
    public void GiveUp()
    {
        _givenUp = true;
        _view = null;
    }

    /// null when there is nothing to take out.
    public static Dig? Create(string id, Plan plan, float floor, bool downward, Func<int, int, int, int, ushort[]> read, float rise = 0, FloorLink? below = null) =>
        Lay(id, plan, floor, downward, read, rise, below) is { Volume: >= 1 } o ? o : null;

    /// The space a building needs, open from the start.
    internal static Dig Hall(string planner, Plan plan, float floor, Func<int, int, int, int, ushort[]> read, float rise = 0)
    {
        var o = Lay("", plan, floor, false, read, rise);
        o.Planner = planner;
        foreach (var m in o._bites) m.Done = m.Volume;
        return o;
    }

    static Dig Lay(string id, Plan plan, float floor, bool downward, Func<int, int, int, int, ushort[]> read, float rise, FloorLink? below = null)
    {
        // The smallest rectangle that holds the shape and the entrance: the game rebuilds the paths of everything it touches.
        var corners = below is null ? Corners(plan).ToArray() : Corners(plan).Concat(Corners(below.Cut(plan.Forward))).ToArray();
        var (c0, r0) = WorldLayout.ToSample(corners.Min(p => p.X), corners.Min(p => p.Y));
        var (c1, r1) = WorldLayout.ToSample(corners.Max(p => p.X), corners.Max(p => p.Y));
        int max = WorldLayout.HeightmapSize - 1;
        int column = Math.Clamp((int)Math.Floor(c0), 0, max), row = Math.Clamp((int)Math.Floor(r0), 0, max);
        int columns = Math.Clamp((int)Math.Ceiling(c1), 0, max) - column + 1, rows = Math.Clamp((int)Math.Ceiling(r1), 0, max) - row + 1;
        var o = new Dig { Id = id, Plan = plan, Downward = downward, Below = below };
        (o._column, o._row, o._columns, o._rows, o._floor, o._rise) = (column, row, columns, rows, floor, rise);
        o._ground = read(column, row, columns, rows);
        o.SplitIntoBites(newPlan: true);
        return o;

        static IEnumerable<Vector2> Corners(Plan p)
        {
            var f = p.Shape;
            float side = (f.CircleRadius > 0 ? f.CircleRadius : f.Boxes.Max(c => c.HalfWidth)) + 30;
            return from x in new[] { f.Start - 90, f.End + 30 } from y in new[] { -side, side } select p.ToMap(new(x, y));
        }
    }

    /// At the foot of the mountain the ground rises before the wall: goes back to the row of points (every 18) already level with the floor.
    float Setback()
    {
        if (Plan.Shape.CircleRadius > 0) return 0; // the circle already starts half outside
        if (Plan.Link > 0) return 18;
        Span<float> high = stackalloc float[5];
        float half = Plan.Shape.HalfWidthAt(0);
        for (int n = 0; n < _ground.Length; n++)
        {
            var at = SamplePoint(n);
            var p = Plan.ToShape(at.X, at.Y);
            int rank = (int)MathF.Round(-p.X / 18);
            if (rank is > 0 and < 5 && MathF.Abs(p.Y) <= half) high[rank] = MathF.Max(high[rank], WorldLayout.RawToHeight(_ground[n]));
        }
        int best = 1;
        for (int i = 1; i < 5; i++)
        {
            if (high[i] < high[best]) best = i;
            if (high[i] <= _floor + 0.5f) break;
        }
        return best * 18;
    }

    /// Splits the soil into bites: each point goes to the closest center of a honeycomb grid.
    void SplitIntoBites(bool newPlan = false)
    {
        if (!Downward && !IsRamp) Plan = Plan with { Setback = Setback() };
        var corridor = Below?.Cut(Plan.Forward);
        var points = new List<(int N, Vector2 P, float Height, float Bottom)>();
        float top = _floor;
        for (int n = 0; n < _ground.Length; n++)
        {
            var at = SamplePoint(n);
            float height = WorldLayout.RawToHeight(_ground[n]);
            // In a tunnel the trench goes half a step past the wall, so the walkable ground ends where the wall is seen (Tunnel.Walkable).
            var p = Plan.ToShape(at.X, at.Y);
            bool entrance = p.X < 0 && p.X > -Plan.Setback - 1 && MathF.Abs(p.Y) < Plan.Shape.HalfWidthAt(0) + 9.5f;
            // A ramp cuts what is above it and fills what is missing.
            float bottom = Below?.Grade(at, Plan.Forward, _floor) ?? FloorAt(p.X);
            bool excess = IsRamp ? MathF.Abs(height - FloorAt(p.X)) > 0.5f : height > bottom;
            if (!excess || !entrance && !Plan.Shape.Contains(p, Downward || IsRamp ? 0 : 9)
                && corridor?.Contains(at.X, at.Y) != true) continue;
            points.Add((n, p, height, bottom));
            top = MathF.Max(top, height);
        }

        Top = top;
        if (newPlan && Downward && Below is null && top - _floor > MaxNewPitDepth) return;

        // In a tunnel only the cavity comes out, not the mountain above it.
        float Cavity(Vector2 p) => Downward || IsRamp ? float.MaxValue : 1.3f * MathF.Min(MathF.Max(Plan.Shape.HalfWidthAt(MathF.Max(p.X, Plan.Shape.Start)), 18), 54) * Plan.Shape.Tallness;

        int layers = Downward && Below is null ? Math.Max(1, (int)MathF.Ceiling((top - _floor) / LayerHeight)) : 1;
        var all = new Dictionary<(int, int, int), Bite>();
        foreach (var (n, p, height, below) in points)
        {
            int rank = (int)MathF.Floor((p.X + 1) / Step); // + 1: rounding slack
            float detour = rank % 2 == 0 ? 0 : Step / 2;
            int side = (int)MathF.Floor((p.Y - detour + 1) / Step);
            for (int c = 1; c <= layers; c++)
            {
                float level = Downward && Below is null ? top + (_floor - top) * c / layers : Below is null ? _floor : below;
                float bottom = Slope is null ? level : FloorAt(p.X);
                float before = Downward && c > 1 ? MathF.Min(height, top + (_floor - top) * (c - 1) / layers) : height;
                if (IsRamp) before = level + MathF.Abs(height - FloorAt(p.X));
                if (before <= bottom) continue;
                if (!all.TryGetValue((c, rank, side), out var m))
                    all[(c, rank, side)] = m = new(new(rank * Step + 9, side * Step + detour + 9), level);
                m.Samples.Add(n);
                m.Volume += MathF.Min(before - bottom, Cavity(p)) * 0.1f * 1.8f * 1.8f;
            }
        }
        _bites = [.. all.OrderBy(m => m.Key.Item1).ThenBy(m => m.Key.Item2).ThenBy(m => MathF.Abs(m.Value.Center.Y)).ThenBy(m => m.Key.Item3).Select(m => m.Value)];
        Volume = _bites.Sum(m => m.Volume);
    }

    /// The bite of each worker: only from the front row, so nobody strikes behind the rock.
    public Bite? BiteFor(int index)
    {
        int first = Array.FindIndex(_bites, m => !m.Open);
        if (first < 0) return null;
        var forward = _bites[first];
        var available = _bites.Where(m => !m.Open && m.Level == forward.Level && m.Center.X == forward.Center.X).ToArray();
        return available[index % available.Length];
    }

    float _stone; // m³ dug since the last good stone

    /// Most of the rock comes out as rubble. true when a stone worth keeping came out whole.
    public bool Quarry(float m3, float perStone)
    {
        _stone += m3;
        if (_stone < perStone) return false;
        _stone -= perStone;
        return true;
    }

    /// Adds work; returns the new terrain when the bite comes out.
    public TerrainPatch? Strike(Bite m, float m3)
    {
        if (m.Open) return null;
        m.Done = MathF.Min(m.Volume, m.Done + m3);
        if (!m.Open) return null;
        _view = null;
        return Below is null || Started ? Terrain() : null;
    }

    float FloorAt(float x) => Slope?.At(x, _floor) ?? (IsRamp ? _floor + _rise * Math.Clamp(x, 0, Plan.Shape.End) : _floor);
    internal bool WillFinish(Bite bite, float amount) => bite.Done + amount >= bite.Volume
        && Array.FindLast(_bites, b => !b.Open) == bite && _bites.Count(b => !b.Open) == 1;


    /// Ground height at that terrain point after the bite.
    float Level(Bite m, int n)
    {
        if (Below is { } link) return link.Grade(SamplePoint(n), Plan.Forward, _floor);
        if (!IsRamp && !Plan.Shape.IsStairs) return m.Level;
        var at = SamplePoint(n);
        return FloorAt(Plan.ToShape(at.X, at.Y).X);
    }

    internal TerrainPatch Terrain()
    {
        if (Breakthrough is { } breach) return BreachedTerrain(breach);
        var samples = (ushort[])_ground.Clone();
        var changed = new bool[samples.Length];
        foreach (var m in _bites.Where(m => m.Open))
            foreach (int n in m.Samples)
            {
                ushort raw = WorldLayout.HeightToRaw(Level(m, n));
                if (raw < samples[n] || IsRamp) (samples[n], changed[n]) = (raw, true);
            }
        return new TerrainPatch(Id, _column, _row, _columns, _rows, samples, changed);
    }

    /// The leveled ground in front of the mouth. It is the only part of a tunnel's trench drawn as terrain.
    byte[] EntranceMask()
    {
        if (Downward || IsRamp || Plan.Setback == 0 || Plan.Link > 0) return [];
        byte[] marks = [];
        ushort raw = WorldLayout.HeightToRaw(_floor);
        foreach (int n in _bites.Where(m => m.Open && m.Center.X < Step).SelectMany(m => m.Samples).Where(AtMouth))
            if (raw != _ground[n]) SetBit(ref marks, n);
        return marks;
    }

    /// Up to half a step past the wall: where the foot of the hill runs at an angle, the points on the wall itself already stand over the floor, and the
    /// mouth began earlier at one side than in the middle.
    bool AtMouth(int n) => SamplePoint(n) is var at && Plan.ToShape(at.X, at.Y).X < 9;

    /// One bit per terrain point; the array is only made once a bit is set.
    void SetBit(ref byte[] bits, int n)
    {
        if (bits.Length == 0) bits = new byte[(_ground.Length + 7) / 8];
        bits[n / 8] |= (byte)(1 << (n % 8));
    }

    /// Will the closest terrain point come out?
    internal bool Digs(Vector2 map)
    {
        var (c, l) = WorldLayout.ToSample(map.X, map.Y);
        int column = (int)Math.Round(c) - _column, row = (int)Math.Round(l) - _row;
        return column >= 0 && row >= 0 && column < _columns && row < _rows && Array.Exists(_bites, m => m.Samples.Contains(row * _columns + column));
    }

    Vector2 SamplePoint(int index)
    {
        var (x, z) = WorldLayout.FromSample(_column + index % _columns, _row + index / _columns);
        return new((float)x, (float)z);
    }

    DigView? _view;

    internal DigView View()
    {
        if (_view is { } cached && cached.Id == Id && cached.Owner == Owner && cached.Planner == Planner) return cached;
        byte[] open = [];
        if (Breakthrough is { } breach)
        {
            var patch = BreachedTerrain(breach);
            for (int n = 0; n < _ground.Length; n++)
                if (patch.Owns(n % _columns, n / _columns)) SetBit(ref open, n);
        }
        else if (Below is null || Started) foreach (var bite in _bites)
            if (bite.Open)
                foreach (int n in bite.Samples) SetBit(ref open, n);
        return _view = new(Id, Owner, Planner, Plan, Floor, Rise, Top, Downward, Started, Finished, Advance, Tunnel?.End,
            _column, _row, _columns, _rows, open, EntranceMask(), Breakthrough?.Ramp, Below);
    }

    /// Ground height at a map point, with the bites already taken out (closest terrain point); null outside the dig's area.
    public float? HeightAt(Vector2 map)
    {
        var (c, l) = WorldLayout.ToSample(map.X, map.Y);
        int column = (int)Math.Round(c) - _column, row = (int)Math.Round(l) - _row;
        if (column < 0 || row < 0 || column >= _columns || row >= _rows) return null;
        int n = row * _columns + column;
        float height = WorldLayout.RawToHeight(_ground[n]);
        if (Breakthrough is { } breach) return BreachSample(breach, n, out float ramp) ? MathF.Min(height, ramp) : height;
        foreach (var m in _bites)
            if (m.Open && m.Samples.Contains(n) && Level(m, n) is var level && (level < height || IsRamp)) height = level;
        return height;
    }

    /// Has this dig already opened the closest terrain point?
    public bool IsOpenAt(Vector2 map)
    {
        if (Below is not null) return Started && View().IsOpenAt(map);
        if (Breakthrough is not null) return View().IsOpenAt(map);
        var (c, l) = WorldLayout.ToSample(map.X, map.Y);
        int column = (int)Math.Round(c) - _column, row = (int)Math.Round(l) - _row;
        return column >= 0 && row >= 0 && column < _columns && row < _rows
            && Array.Exists(_bites, m => m.Open && m.Samples.Contains(row * _columns + column));
    }

    /// Has any terrain point inside this map box been dug yet?
    public bool IsOpenInBox(Vector2 min, Vector2 max) => Breakthrough is not null || Below is not null ? View().IsOpenInBox(min, max) : Array.Exists(_bites, m => m.Open && m.Samples.Exists(n =>
    {
        var (x, z) = WorldLayout.FromSample(_column + n % _columns, _row + n / _columns);
        return x >= min.X && x <= max.X && z >= min.Y && z <= max.Y;
    }));

    /// Marks as dug the bites that neighbors on the same level already took out whole.
    public void Inherit(Dig[] neighbors)
    {
        if (Downward || IsRamp || neighbors.Length == 0) return;
        foreach (var m in _bites)
        {
            if (m.Open || !m.Samples.TrueForAll(n => Array.Exists(neighbors, v => v.IsOpenAt(SamplePoint(n)) && MathF.Abs(v.FloorAt(SamplePoint(n)) - FloorAt(SamplePoint(n))) < 1))) continue;
            (m.Done, m.Inherited) = (m.Volume, true);
            _view = null;
        }
        Volume = _bites.Sum(m => m.Inherited ? 0 : m.Volume);
    }

    /// Is the map point in the dig's plan, or in its entrance?
    public bool Covers(Vector2 map, float clearance) => Covers(Plan, map, clearance);

    internal static bool Covers(Plan plan, Vector2 map, float clearance)
    {
        var p = plan.ToShape(map.X, map.Y);
        return plan.Shape.Contains(p, clearance) || p.X < 0 && p.X > -plan.Setback - clearance && MathF.Abs(p.Y) < plan.Shape.HalfWidthAt(0) + clearance;
    }

    /// Where whoever strikes the bite stands; people sharing one stand side by side.
    public Vector2 Station(Bite m, int index, float behind = 0, float sideways = 1)
    {
        if (Below is { } link) return link.Station(Plan.Forward);
        float x = m.Center.X - (Downward ? 16 : 42) - behind;
        float half = Plan.Shape.HalfWidthAt(MathF.Max(x, Plan.Shape.Start));
        half = MathF.Max(0, Downward ? half - 30 : Tunnel.Walkable(half) - 4);
        float y = m.Center.Y + (index % 3 - 1) * 14 * MathF.Min(1, index);
        return Plan.ToMap(new(x, Math.Clamp(y, -half, half) * sideways));
    }

    public void Save(BinaryWriter w)
    {
        w.Write(Id);
        w.Write(Plan.Shape.IsStairs ? -2 : Array.FindIndex(Shape.Known, f => f.Name == Plan.Shape.Name));
        w.Write(IsRamp || Plan.Shape.IsStairs ? Plan.Shape.End : Plan.Shape.Scale);
        w.Write(Plan.Shape.Tallness);
        w.Write(Plan.Origin.X); w.Write(Plan.Origin.Y); w.Write(Plan.Forward.X); w.Write(Plan.Forward.Y);
        w.Write(Downward); w.Write(_floor);
        if (IsRamp || Plan.Shape.IsStairs) w.Write(_rise);
        w.Write(Plan.Link); w.Write(Ordered);
        w.Write(Below is not null);
        Below?.Write(w);
        w.Write(_column); w.Write(_row); w.Write(_columns); w.Write(_rows);
        foreach (ushort s in _ground) w.Write(s);
        w.Write(_bites.Length);
        foreach (var m in _bites) w.Write(m.Inherited ? -1 : m.Done);
        w.Write(_givenUp);
        w.Write(Owner);
        w.Write(Planner ?? "");
        w.Write(_stone);
    }

    public static Dig Read(BinaryReader r, int version)
    {
        string id = r.ReadString();
        int pick = r.ReadInt32(); // -1: ramp, -2: stairs, and the size is their length
        float size = r.ReadSingle();
        float tallness = version >= 10 ? r.ReadSingle() : 1;
        var shape = pick == -2 ? Shape.Stairs(size) : pick < 0 ? Shape.Ramp(size) : Shape.Known[pick].Scaled(size, tallness);
        var plan = new Plan(shape, new(r.ReadSingle(), r.ReadSingle()), new(r.ReadSingle(), r.ReadSingle()));
        bool downward = r.ReadBoolean();
        float floor = r.ReadSingle(), rise = pick < 0 ? r.ReadSingle() : 0;
        if (version >= 5) plan = plan with { Link = r.ReadSingle() };
        bool ordered = version < 5 || r.ReadBoolean();
        var below = version >= 13 && r.ReadBoolean() ? FloorLink.Read(r) : null;
        var o = new Dig { Id = id, Plan = plan, Downward = downward, _floor = floor, _rise = rise, Ordered = ordered, Below = below };
        (o._column, o._row, o._columns, o._rows) = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        o._ground = new ushort[o._columns * o._rows];
        for (int n = 0; n < o._ground.Length; n++) o._ground[n] = r.ReadUInt16();
        o.SplitIntoBites();
        int bites = r.ReadInt32();
        for (int i = 0; i < bites; i++)
        {
            float done = r.ReadSingle();
            if (i >= o._bites.Length) continue;
            var m = o._bites[i];
            (m.Done, m.Inherited) = done < 0 ? (m.Volume, true) : (done, false);
        }
        o.Volume = o._bites.Sum(m => m.Inherited ? 0 : m.Volume);
        if (version >= 4) o._givenUp = r.ReadBoolean();
        if (version >= 7)
        {
            o.Owner = r.ReadInt32();
            string planner = r.ReadString();
            o.Planner = planner.Length == 0 ? null : planner;
        }
        if (version >= 10) o._stone = r.ReadSingle();
        return o;
    }
}
