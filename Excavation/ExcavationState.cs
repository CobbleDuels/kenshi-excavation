using Meitou.Simulation.Network;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;

namespace Excavation;

/// The excavation visible at one tick. The open and entrance masks share the terrain sample grid.
public sealed record DigView(string Id, int Owner, string? Planner, Plan Plan, float Floor, float Rise, float Top,
    bool Downward, bool Started, bool Finished, float Advance, float? TunnelEnd,
    int Column, int Row, int Columns, int Rows, ReadOnlyMemory<byte> Open, ReadOnlyMemory<byte> Mouth, BreachRamp? Breach = null, FloorLink? Below = null)
{
    public bool IsRamp => Plan.Shape.Name == Shape.RampName;
    public string Name => Halls.BuildingOf(Planner) is not null && !Plan.Shape.IsStairs ? "Hall" : Below is not null ? $"{Plan.Shape.Name} (lower level)" : Downward ? $"{Plan.Shape.Name} (down)" : Plan.Shape.Name;
    public Tunnel? Tunnel => TunnelEnd is { } end ? new(Plan, Floor, end, Ramp: Breach ?? Slope) : null;

    /// The whole piece, whatever is dug of it.
    internal Tunnel Whole => new(Plan, Floor, 0, Ramp: Slope);
    internal BreachRamp? Slope => Levels.Slope(Plan, Floor, Rise);
    /// Where a new piece can join: the far end of the stairs is on the other level.
    internal float JoinFloor => Slope?.Floor ?? Floor;
    internal float FloorAt(Vector2 p) => Slope?.At(Plan.ToShape(p.X, p.Y).X, Floor) ?? Floor;

    public bool Covers(Vector2 map, float clearance) => Dig.Covers(Plan, map, clearance);

    public bool IsOpenAt(Vector2 p)
    {
        var (x, z) = WorldLayout.ToSample(p.X, p.Y);
        int column = (int)Math.Round(x) - Column, row = (int)Math.Round(z) - Row;
        return !Open.IsEmpty && column >= 0 && row >= 0 && column < Columns && row < Rows && Has(Open.Span, row * Columns + column);
    }

    public bool IsOpenInBox(Vector2 min, Vector2 max)
    {
        if (Open.IsEmpty) return false;
        var a = WorldLayout.ToSample(min.X, min.Y);
        var b = WorldLayout.ToSample(max.X, max.Y);
        for (int row = Math.Max(0, (int)Math.Ceiling(Math.Min(a.Item2, b.Item2)) - Row); row <= Math.Min(Rows - 1, (int)Math.Floor(Math.Max(a.Item2, b.Item2)) - Row); row++)
            for (int col = Math.Max(0, (int)Math.Ceiling(Math.Min(a.Item1, b.Item1)) - Column); col <= Math.Min(Columns - 1, (int)Math.Floor(Math.Max(a.Item1, b.Item1)) - Column); col++)
                if (Has(Open.Span, row * Columns + col)) return true;
        return false;
    }

    internal TerrainPatch? Entrance()
    {
        if (Mouth.IsEmpty) return null;
        var raw = new ushort[Columns * Rows];
        Array.Fill(raw, WorldLayout.HeightToRaw(Floor));
        var marks = new bool[raw.Length];
        for (int i = 0; i < marks.Length; i++) marks[i] = Has(Mouth.Span, i);
        return new(Id, Column, Row, Columns, Rows, raw, marks);
    }

    static bool Has(ReadOnlySpan<byte> bits, int i) => (bits[i / 8] & (1 << (i % 8))) != 0;
}

sealed record DigLayouts(DigView[] Digs, Cave[] Caves);

/// Why nobody is digging what was ordered. Of several, the player is told the first one here.
public enum Stall : byte { None, Walking, Repairing, NoPickaxe, Hungry, NoPath, Down, JobsOff, Busy, Nobody, Elsewhere, Blocked }

readonly record struct DigProgress(float Volume, float Done, float Pace, int People, bool Ordered, Stall Why = Stall.None)
{
    internal float Fraction => Volume <= 0 ? 1 : Math.Clamp(Done / Volume, 0, 1);
}

sealed record DigActivity(IReadOnlyDictionary<string, DigProgress> Progress, IReadOnlyDictionary<CharacterId, DigSound.Worker> Workers,
    IReadOnlyDictionary<int, string> Residents, int[] Diggers);

sealed record CaveKnowledge(string Id, int Owner, bool Gated, IReadOnlyDictionary<int, string> Known);
sealed record DigOptions(float Speed, float Hunger, float Wear, float Retake, float Sound, float Stone, bool Breaching, bool Slopes, CaveKnowledge[] Survey);

public sealed partial class DigWork
{
    volatile DigLayouts? _layouts;
    Cave[]? _publishedCaves;
    Dictionary<Cave, Cave> _copies = []; // of each cave, the one the screen knows: it stays the same while the cave does
    DigActivity? _activity;
    DigOptions? _options;
    internal bool _activityChanged = true;

    internal DigView[] PublishedDigs => _layouts?.Digs ?? [];
    internal Cave[] PublishedCaves => _layouts?.Caves ?? [];
    internal float BaseHeight(float x, float z) => terrain.BaseHeightAt(x, z);

    public object Publish(World world)
    {
        Migrate(world);
        if (_digs.Count == 0 && _layouts is { Digs.Length: 0 } empty && ReferenceEquals(_publishedCaves, Caves))
            return empty;
        var digs = _digs.Select(o => o.View()).ToArray();
        bool cavesChanged = !ReferenceEquals(_publishedCaves, Caves);
        if (_layouts is not { } old || cavesChanged || !digs.SequenceEqual(old.Digs))
        {
            if (cavesChanged)
                _copies = Caves.ToDictionary(c => c, c => _copies.TryGetValue(c, out var same) && ReferenceEquals(same.Kept, c.Kept) && same.Kind == c.Kind && same.IndoorTown == c.IndoorTown
                    && (c.Town is null || ReferenceEquals(same.Town, c.Town)) ? same
                    : new Cave(c.Id, c.Seed, c.Kept, c.Mouth, c.Forward, c.Setback) { Kind = c.Kind, IndoorTown = c.IndoorTown, Town = c.Town });
            Cave[] caves = cavesChanged ? [.. Caves.Select(c => _copies[c])] : _layouts?.Caves ?? [];
            _layouts = new(digs, caves);
            _publishedCaves = Caves;
        }
        return _layouts!;
    }

    internal DigActivity Activity(World world)
    {
        if (!_activityChanged && _activity is not null && world.Tick % 4 != 0) return _activity;
        _activityChanged = false;
        var progress = _digs.Where(d => !d.Finished).ToDictionary(d => d.Id, d => new DigProgress(d.Volume, d.Done, d.Pace, d.People, d.Ordered, d.Why));
        var residents = new Dictionary<int, string>();
        foreach (var cave in Caves)
            foreach (var group in cave.Groups)
                if (group.Squad >= 0) residents[group.Squad] = cave.Id;
        var diggers = _diggers.Order().ToArray();
        if (_activity is not { } old || !progress.SequenceEqual(old.Progress) || !_workers.SequenceEqual(old.Workers)
            || !residents.SequenceEqual(old.Residents) || !diggers.SequenceEqual(old.Diggers))
            _activity = new(progress, _workers, residents, diggers);
        return _activity;
    }

    internal DigOptions Options(World world)
    {
        bool breaching = settings.Breaching && world.Settings.Server is not null;
        bool changed = _options is not { } old
            || old.Speed != settings.Speed || old.Hunger != settings.Hunger || old.Wear != settings.Wear
            || old.Retake != settings.Retake || old.Sound != settings.Sound || old.Stone != settings.Stone
            || old.Breaching != breaching || old.Slopes != settings.Slopes || old.Survey.Length != Caves.Length;
        if (!changed)
        {
            var survey = _options!.Survey;
            for (int i = 0; i < Caves.Length; i++)
            {
                var c = Caves[i];
                var s = survey[i];
                if (c.Id != s.Id || c.Owner != s.Owner || c.Gated != s.Gated || !c.Known.SequenceEqual(s.Known))
                {
                    changed = true;
                    break;
                }
            }
        }
        if (changed)
            _options = new(settings.Speed, settings.Hunger, settings.Wear, settings.Retake, settings.Sound, settings.Stone, breaching, settings.Slopes,
                [.. Caves.Select(c => new CaveKnowledge(c.Id, c.Owner, c.Gated, new SortedDictionary<int, string>(c.Known)))]);
        return _options!;
    }
}

sealed class DigActivitySource : ISnapshotSource
{
    public object? Publish(World world) => world.SystemOf<DigWork>()?.Activity(world);
}

sealed class DigOptionsSource : ISnapshotSource
{
    public object? Publish(World world) => world.SystemOf<DigWork>()?.Options(world);
}

/// People of players who carry no pickaxe, for the text at the cursor.
sealed record BareHands(CharacterId[] Who);

sealed class BareHandsSource : ISnapshotSource
{
    const int Every = 30;
    BareHands _now = new([]);
    long _seen = -1;

    public object Publish(World world)
    {
        if (_seen >= 0 && world.Tick >= _seen && world.Tick < _seen + Every) return _now;
        _seen = world.Tick;
        var table = world.Characters;
        var who = new List<CharacterId>();
        foreach (int i in TownLife.PlayersIn(table))
            if (table.Next[i].Alive && table.Cold(i) is { IsPlayer: true } cold && Pickaxe.CarriedBy(cold) is null) who.Add(table.IdOf(i));
        if (!who.SequenceEqual(_now.Who)) _now = new([.. who]);
        return _now;
    }

    internal static readonly ISnapshotExtraCodec<BareHands> Codec = Net.ExtraOf<BareHands>((w, bare) =>
    {
        w.Write((ushort)bare.Who.Length);
        foreach (var id in bare.Who) Net.Character(w, id);
    }, r =>
    {
        var who = new CharacterId[r.ReadUInt16()];
        for (int i = 0; i < who.Length; i++) who[i] = Net.Character(r);
        return new(who);
    });
}
