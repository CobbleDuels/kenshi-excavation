using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Excavation;

public enum WallWork : byte { Seal, Reinforce }
public sealed record WorkWall(WallWork Work, Vector2 Point, IReadOnlyList<CharacterId> Who) : SimCommand, IPausedCommand;

/// All distances are in game units. The defending floor starts at Join.
public readonly record struct BreachRamp(float From, float Join, float Floor)
{
    public float At(float x, float floor) => floor + (Floor - floor) * Math.Clamp((x - From) / MathF.Max(Join - From, 1), 0, 1);
}

sealed record Breakthrough(string Defense, int Defender, Vector2 Point, BreachRamp Ramp, float OpenEnd, HashSet<int> Protected, bool Sealed = false)
{
    public float End => Sealed ? Ramp.Join - 54 : OpenEnd;
    public float Cut => Ramp.Join + (Sealed ? -63 : 0);
}

sealed record BreachMark(string Dig, string Defense, int Attacker, int Defender, Vector2 Point, bool Sealed, bool Sealing);
sealed record WallMarks(BreachMark[] Marks);

static class BreachTerrain
{
    public static TerrainPatches? Without(TerrainPatches ground, string mod, IEnumerable<string> ids)
    {
        var prefix = mod + "/";
        var visible = ground;
        foreach (var id in ids) visible = visible.Without(prefix + id);
        return ReferenceEquals(visible, ground) ? null : visible;
    }
}

public sealed partial class DigWork
{
    internal const float WallReach = 120;
    const float SealSeconds = 30, JointHalfWidth = 18;
    const string HardRock = "The rock is too hard here";
    readonly HashSet<string> _reinforced = [];
    readonly Dictionary<string, (string Defense, float Row, float Done)> _wallHits = [];
    readonly Dictionary<string, SealJob> _seals = [];
    readonly HashSet<string> _pendingBreaches = [];
    WallMarks? _wallMarks;
    bool _wallMarksDirty = true;

    sealed record SealJob(CharacterId[] Workers, float Done);

    sealed record Defense(string Id, int Owner, DigView? Dig, Cave? Cave, TerrainPatch? Patch)
    {
        public bool At(Vector2 p)
        {
            if (Dig?.IsOpenAt(p) == true || Cave?.InPlan(p.X, p.Y) == true) return true;
            if (Patch is null) return false;
            var (x, z) = WorldLayout.ToSample(p.X, p.Y);
            return Patch.TryGet((int)Math.Round(x), (int)Math.Round(z), out _);
        }

        public float? Floor(Vector2 p)
        {
            if (Dig is { } d)
            {
                if (!d.IsOpenAt(p) || d.IsRamp || d.Downward || d.Tunnel is not { } tunnel || !tunnel.InPlan(p.X, p.Y)) return null;
                float y = tunnel.FloorAt(p.X, p.Y);
                return tunnel.Inside(new(p.X, y + 18, p.Y)) > 0 ? y : null;
            }
            if (Cave is not { } cave || !cave.InPlan(p.X, p.Y)) return null;
            float floor = cave.FloorAt(p.X, p.Y);
            return cave.Inside(new(p.X, floor + 18, p.Y)) > 0 ? floor : null;
        }
    }

    bool MayPlanBreach(World world, int attacker, int defender) => world.Settings.Server is not null
        && IsBreachWar(settings.Breaching, attacker, defender,
            world.SystemOf<PopulationSystem>()?.Data.Relations.Treaty(attacker, defender) ?? FactionTreaty.Neutral);

    internal static bool IsBreachWar(bool enabled, int attacker, int defender, FactionTreaty treaty) =>
        enabled && attacker >= 0 && defender >= 0 && attacker != defender && treaty == FactionTreaty.War;

    internal static bool CanBreach(bool war, int attackers, int defenders) => war && attackers > 0 && defenders > 0;

    int Present(World world, int faction) => world.Players.Of(faction) is { Exists: true } clan
        ? world.Players.PresentSeatsOf(clan) : 0;

    Defense[] NearDefenses(World world, Dig dig)
    {
        if (world.Settings.Server is null) return [];
        bool Near(Vector2 p, float reach) =>
            Vector2.DistanceSquared(p, dig.Plan.Origin) <= MathF.Pow(reach + dig.Plan.Shape.Reach + 128, 2);
        var foreign = new List<Defense>();
        foreach (var other in _digs)
            if (other.Started && other.Owner >= 0 && !Share(world, dig.Owner, other.Owner) && Near(other.Plan.Origin, other.Plan.Shape.Reach))
                foreign.Add(new(other.Id, other.Owner, other.View(), null, world.Terrain.Patches.Find(mod + "/" + other.Id)));
        foreach (var cave in Caves)
            if (cave.Owner >= 0 && !Share(world, dig.Owner, cave.Owner) && Near(new(cave.Origin.X, cave.Origin.Z), cave.Reach))
                foreign.Add(new(cave.Id, cave.Owner, null, cave, world.Terrain.Patches.Find(mod + "/" + cave.Id)));
        return [.. foreign];
    }

    Defense? AtWall(Dig dig, Bite bite, Defense[] defenses)
    {
        if (defenses.Length == 0) return null;
        var face = dig.WallSamples(bite);
        var forward = dig.Plan.Forward * 18;
        var side = new Vector2(-forward.Y, forward.X);
        foreach (var other in defenses)
            foreach (var p in face)
                if (other.At(p) || other.At(p + forward) || other.At(p + side) || other.At(p - side)) return other;
        return null;
    }

    bool ProtectedClanAtJoint(World world, Dig dig, Breakthrough opening, Defense[] defenses)
    {
        foreach (var defense in defenses)
        {
            if (defense.Owner == opening.Defender
                || CanBreach(MayPlanBreach(world, dig.Owner, defense.Owner), Present(world, dig.Owner), Present(world, defense.Owner))) continue;
            for (float x = opening.Ramp.Join - 18; x <= opening.OpenEnd + 18; x += 9)
            {
                float half = dig.Plan.Shape.HalfWidthAt(x) + 9;
                for (float y = -half; y <= half; y += 9)
                    if (defense.At(dig.Plan.ToMap(new(x, y)))) return true;
            }
        }
        return false;
    }

    TerrainPatch? StrikeWall(World world, Dig dig, Bite bite, Defense defense, float work)
    {
        if (!CanBreach(MayPlanBreach(world, dig.Owner, defense.Owner), Present(world, dig.Owner), Present(world, defense.Owner)))
            return StopAtWall(world, dig);

        var hit = _wallHits.GetValueOrDefault(dig.Id);
        float done = hit.Defense == defense.Id && hit.Row == bite.Center.X ? hit.Done + work : work;
        float effort = dig.WallVolume(bite) * (_reinforced.Contains(defense.Id) ? 9 : 3);
        _wallHits[dig.Id] = (defense.Id, bite.Center.X, done);
        if (done >= effort) _pendingBreaches.Add(dig.Id);
        return null;
    }

    internal static Breakthrough? TryBreach(Dig dig, Bite bite, string defense, int owner,
        Func<Vector2, float?> defendedFloor, Func<Vector2, bool> defendedGround, Func<Vector2, bool> protectedGround)
    {
        if (dig.Downward || dig.IsRamp || dig.Tunnel is null) return null;
        var plan = dig.Plan;
        float join = MathF.Max(plan.Threshold + 36, bite.Center.X - 27);
        float limit = MathF.Min(plan.Shape.End - 24, bite.Center.X + 72);
        for (; join <= limit; join += 3)
        {
            Vector2 at = plan.ToMap(new(join, 0));
            if (defendedFloor(at) is not { } floor || !WideEnough(join, floor)) continue;
            // Use the first terrain sample of the defending floor as the end of the slope.
            float edge = join;
            while (edge > plan.Threshold + 18 && defendedGround(plan.ToMap(new(edge - 3, 0)))) edge -= 3;
            if (FitRamp(dig.Floor, floor, plan.Threshold + 18, edge) is not { } ramp
                || !dig.ClearApproach(ramp, protectedGround, out var protectedSamples)) return null;
            return new(defense, owner, at, ramp, join + 24, protectedSamples);

            bool WideEnough(float x, float y) =>
                Side(x, JointHalfWidth, y) && Side(x, -JointHalfWidth, y) && Side(x + 18, 0, y)
                && plan.Shape.HalfWidthAt(x) >= JointHalfWidth + 8;
            bool Side(float x, float y, float expected) => defendedFloor(plan.ToMap(new(x, y))) is { } height
                && MathF.Abs(height - expected) <= 5;
        }
        return null;
    }

    internal static BreachRamp? FitRamp(float floor, float target, float start, float join)
    {
        float distance = MathF.Max(18, MathF.Ceiling(MathF.Abs(target - floor) / MathF.Tan(Planner.MaxSlope * MathF.PI / 180) / 18) * 18);
        return join - distance >= start ? new(join - distance, join, target) : null;
    }

    bool FloorIsProtected(World world, Dig dig, Vector2 p) =>
        _digs.Any(other => other != dig && other.View().IsOpenAt(p))
        || Caves.Any(c => Vector2.DistanceSquared(p, new(c.Origin.X, c.Origin.Z)) < c.Reach * c.Reach && c.InPlan(p.X, p.Y))
        || world.Terrain.Patches.All.Any(patch => patch.Id.StartsWith(mod + "/", StringComparison.Ordinal)
            && patch.Id != mod + "/" + dig.Id && Owns(patch, p));

    static bool Owns(TerrainPatch patch, Vector2 p)
    {
        var (x, z) = WorldLayout.ToSample(p.X, p.Y);
        return patch.TryGet((int)Math.Round(x), (int)Math.Round(z), out _);
    }

    TerrainPatch? StopAtWall(World world, Dig dig)
    {
        _wallHits.Remove(dig.Id);
        dig.GiveUp();
        Notice(world, dig.Owner, HardRock);
        return null;
    }

    internal static bool Valid(WorkWall command) => command.Work is WallWork.Reinforce or WallWork.Seal
        && Planner.InWorld(command.Point) && command.Who.Count is > 0 and <= Net.MaxPeople
        && command.Who.All(id => id.Slot >= 0 && id.Generation >= 0);

    bool ApplyWallWork(World world, PlayerSeat seat, WorkWall command)
    {
        if (!Valid(command) || command.Who.Any(id => !MayOrder(world, seat, id))) return false;
        int faction = seat.Faction.Index;
        var point = command.Point;
        var attack = _digs.Where(d => d.Breakthrough is { Sealed: false } b && b.Defender == faction
                && Vector2.DistanceSquared(b.Point, point) <= WallReach * WallReach)
            .MinBy(d => Vector2.DistanceSquared(d.Breakthrough!.Point, point));
        if (command.Work == WallWork.Seal)
        {
            if (attack?.Breakthrough is not { } b) return WallNotice("Point at a breach in your base");
            if (Obstructed(world, attack, b)) return WallNotice("Clear the entrance before sealing the breach");
            if (_seals.ContainsKey(attack.Id)) return WallNotice("Seal work has already been ordered");
            var assigned = _seals.Values.SelectMany(job => job.Workers).ToHashSet();
            var workers = command.Who.Distinct().Where(id => !assigned.Contains(id) && AtWork(world, id, b.Point, b.Ramp.Floor)).ToArray();
            if (workers.Length == 0) return WallNotice("Bring selected workers within 12 m of the breach, on your side");
            _seals.Add(attack.Id, new(workers, 0));
            _wallMarksDirty = true;
            return WallNotice("Seal work ordered");
        }

        var room = _digs.FirstOrDefault(d => d.Owner == faction && d.Tunnel is not null && d.View().IsOpenAt(point));
        string? defense = room?.Id;
        var cave = defense is null ? Caves.FirstOrDefault(c => c.Owner == faction && c.InPlan(point.X, point.Y)) : null;
        defense ??= cave?.Id;
        if (defense is null) return WallNotice("Point at the floor by a wall of your base");
        if (_reinforced.Contains(defense)) return WallNotice("This room is already reinforced");
        float floor = cave?.FloorAt(point.X, point.Y) ?? room!.Tunnel!.FloorAt(point.X, point.Y);
        foreach (var id in command.Who)
        {
            if (!AtWork(world, id, point, floor) || world.Characters.Cold(id.Slot)?.Inventory is not { } inventory
                || inventory.All().FirstOrDefault(i => i.Record == Pickaxe.IronPlate) is not { } plate) continue;
            if (!inventory.RemoveOne(plate)) continue;
            _reinforced.Add(defense);
            return WallNotice("Reinforced with Iron Plates");
        }
        return WallNotice("Bring a selected worker carrying Iron Plates within 12 m of the wall");

        bool WallNotice(string line)
        {
            Notice(world, faction, line);
            return true;
        }
    }

    static bool AtWork(World world, CharacterId id, Vector2 point, float floor)
    {
        if (!world.Characters.TryResolveNext(id, out int slot)) return false;
        ref var worker = ref world.Characters.Next[slot];
        return worker.Alive && world.Characters.Cold(slot) is { Medical: not { Incapacitated: true } }
            && MathF.Abs(worker.Position.Y - floor) < 25
            && Vector2.DistanceSquared(new(worker.Position.X, worker.Position.Z), point) < WallReach * WallReach;
    }

    static bool Obstructed(World world, Dig tunnel, Breakthrough b)
    {
        for (int slot = 0; slot < world.Characters.HighWater; slot++)
            if (world.Characters.Next[slot].Alive && BlocksSeal(tunnel, b, world.Characters.Next[slot].Position)) return true;
        return world.Buildings.All.Any(site => !site.Stowed && site.Carried is null && BlocksSeal(tunnel, b, site.Position));
    }

    internal static bool BlocksSeal(Dig tunnel, Breakthrough b, Vector3 p)
    {
        var q = tunnel.Plan.ToShape(p.X, p.Z);
        return q.X >= b.Ramp.Join - 81 && q.X <= tunnel.Plan.ToShape(b.Point.X, b.Point.Y).X + 18
            && MathF.Abs(q.Y) < tunnel.Plan.Shape.HalfWidthAt(q.X) + 24
            && MathF.Abs(p.Y - b.Ramp.At(q.X, tunnel.Floor)) < 65;
    }

    bool FinishWalls(World world)
    {
        if (_pendingBreaches.Count == 0 && _seals.Count == 0) return false;
        var changes = new List<SimCommand>();
        bool changed = false;
        foreach (var dig in _digs)
        {
            if (!_pendingBreaches.Contains(dig.Id) || dig.Finished || dig.BiteFor(0) is not { } bite) continue;
            var defenses = NearDefenses(world, dig);
            var defense = AtWall(dig, bite, defenses);
            // The defender could have left, declared peace or changed the tunnel between the hit and the terrain update.
            if (defense is null)
            {
                _wallHits.Remove(dig.Id);
                continue;
            }
            var hit = _wallHits.GetValueOrDefault(dig.Id);
            if (hit.Defense != defense.Id || hit.Row != bite.Center.X
                || hit.Done < dig.WallVolume(bite) * (_reinforced.Contains(defense.Id) ? 9 : 3)) continue;
            changed = true;
            if (!CanBreach(MayPlanBreach(world, dig.Owner, defense.Owner), Present(world, dig.Owner), Present(world, defense.Owner))
                || TryBreach(dig, bite, defense.Id, defense.Owner, defense.Floor, defense.At,
                    p => FloorIsProtected(world, dig, p)) is not { } opening
                || ProtectedClanAtJoint(world, dig, opening, defenses))
            {
                StopAtWall(world, dig);
                continue;
            }
            dig.OpenWall(opening);
            _wallMarksDirty = true;
            _wallHits.Remove(dig.Id);
            Cut(dig);
            Notice(world, dig.Owner, "Your dig has broken through to an enemy base");
            Notice(world, defense.Owner, "An enemy tunnel has broken into your base. To seal it, press V over it in digging mode");
        }
        _pendingBreaches.Clear();
        foreach (var (id, job) in _seals.ToArray())
        {
            if (job.Done < SealSeconds || _digs.Find(d => d.Id == id) is not { Breakthrough: { Sealed: false } b } dig) continue;
            StopSeal(id);
            if (Obstructed(world, dig, b))
            {
                Notice(world, b.Defender, "Seal work stopped: clear the entrance");
                continue;
            }
            dig.OpenWall(b with { Sealed = true });
            Cut(dig);
            Notice(world, b.Defender, "The breach has been sealed");
        }
        if (changes.Count > 0) ApplyTerrain(world, changes);
        return changed || changes.Count > 0;

        void Cut(Dig dig)
        {
            string id = mod + "/" + dig.Id;
            _cuts.RemoveAll(c => c is SetTerrainPatch { Patch: var patch } && patch.Id == id);
            changes.Add(new SetTerrainPatch(dig.Terrain().WithId(id)) { Tick = world.Tick });
        }
    }

    void SealBreaches(World world)
    {
        foreach (var (id, job) in _seals.ToArray())
        {
            if (_digs.Find(d => d.Id == id) is not { Breakthrough: { Sealed: false } b } dig)
            {
                StopSeal(id);
                continue;
            }
            if (Obstructed(world, dig, b))
            {
                StopSeal(id);
                Notice(world, b.Defender, "Seal work stopped: clear the entrance");
                continue;
            }
            int people = 0;
            foreach (var worker in job.Workers)
                if (AtWork(world, worker, b.Point, b.Ramp.Floor) && world.Characters.Cold(worker.Slot) is { } cold
                    && cold.Faction == b.Defender && world.Characters.Next[worker.Slot].Task == (byte)CharacterTask.Idle)
                {
                    cold.ModClip = new ModClip(Squat, world.Tick);
                    people++;
                }

            if (people > 0) _seals[id] = job with { Done = job.Done + people * world.Settings.TickSeconds };
            else
            {
                StopSeal(id);
                Notice(world, b.Defender, "Seal work stopped: send idle workers from your side");
            }
        }
    }

    void StopSeal(string id)
    {
        _seals.Remove(id);
        _wallMarksDirty = true;
    }

    internal WallMarks Marks()
    {
        if (!_wallMarksDirty && _wallMarks is not null) return _wallMarks;
        _wallMarksDirty = false;
        BreachMark[] marks = [.. _digs.Where(d => d.Breakthrough is not null).Select(d =>
        {
            var breach = d.Breakthrough!;
            return new BreachMark(d.Id, breach.Defense, d.Owner, breach.Defender, breach.Point, breach.Sealed, _seals.ContainsKey(d.Id));
        })];
        if (_wallMarks is null || !marks.SequenceEqual(_wallMarks.Marks)) _wallMarks = new(marks);
        return _wallMarks;
    }

    void SaveWalls(BinaryWriter w)
    {
        w.Write(_reinforced.Count);
        foreach (var id in _reinforced.Order(StringComparer.Ordinal)) w.Write(id);
        w.Write(_wallHits.Count);
        foreach (var (id, hit) in _wallHits.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            w.Write(id); w.Write(hit.Defense); w.Write(hit.Row); w.Write(hit.Done); w.Write(_pendingBreaches.Contains(id));
        }
        var opened = _digs.Where(d => d.Breakthrough is not null).ToArray();
        w.Write(opened.Length);
        foreach (var dig in opened)
        {
            var b = dig.Breakthrough!;
            w.Write(dig.Id); w.Write(b.Defense); w.Write(b.Defender); w.Write(b.Point.X); w.Write(b.Point.Y);
            w.Write(b.Ramp.From); w.Write(b.Ramp.Join); w.Write(b.Ramp.Floor); w.Write(b.OpenEnd); w.Write(b.Sealed);
            w.Write(b.Protected.Count);
            foreach (var index in b.Protected.Order()) w.Write(index);
        }
        w.Write(_seals.Count);
        foreach (var (id, job) in _seals.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            w.Write(id); w.Write(job.Done); w.Write(job.Workers.Length);
            foreach (var worker in job.Workers) { w.Write(worker.Slot); w.Write(worker.Generation); }
        }
    }

    void ReadWalls(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--) _reinforced.Add(r.ReadString());
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string id = r.ReadString();
            _wallHits.Add(id, (r.ReadString(), r.ReadSingle(), r.ReadSingle()));
            if (r.ReadBoolean()) _pendingBreaches.Add(id);
        }
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string id = r.ReadString(), defense = r.ReadString();
            int defender = r.ReadInt32();
            Vector2 point = new(r.ReadSingle(), r.ReadSingle());
            BreachRamp ramp = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float end = r.ReadSingle();
            bool sealedWall = r.ReadBoolean();
            var indices = new HashSet<int>();
            for (int i = r.ReadInt32(); i > 0; i--) indices.Add(r.ReadInt32());
            _digs.Find(d => d.Id == id)?.OpenWall(new(defense, defender, point, ramp, end, indices, sealedWall));
        }
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string id = r.ReadString();
            float done = r.ReadSingle();
            var workers = new CharacterId[r.ReadInt32()];
            for (int i = 0; i < workers.Length; i++) workers[i] = new(r.ReadInt32(), r.ReadInt32());
            _seals.Add(id, new(workers, done));
        }
    }

    void HashWalls(ref StateHasher hash)
    {
        foreach (var id in _reinforced.Order(StringComparer.Ordinal)) hash.Add(Rng.StableHash(id));
        foreach (var (id, hit) in _wallHits.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            hash.Add(Rng.StableHash(id)); hash.Add(Rng.StableHash(hit.Defense)); hash.Add(hit.Row); hash.Add(hit.Done);
            hash.Add(_pendingBreaches.Contains(id) ? 1 : 0);
        }
        foreach (var d in _digs)
            if (d.Breakthrough is { } b)
            {
                hash.Add(Net.Number(d.Id)); hash.Add(Rng.StableHash(b.Defense)); hash.Add(b.Defender);
                hash.Add(b.Point.X); hash.Add(b.Point.Y); hash.Add(b.Ramp.From); hash.Add(b.Ramp.Join); hash.Add(b.Ramp.Floor);
                hash.Add(b.OpenEnd); hash.Add(b.Sealed ? 1 : 0);
                foreach (int index in b.Protected.Order()) hash.Add(index);
            }
        foreach (var (id, job) in _seals.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            hash.Add(Net.Number(id)); hash.Add(job.Done);
            foreach (var worker in job.Workers) { hash.Add(worker.Slot); hash.Add(worker.Generation); }
        }
    }
}

public sealed partial class Dig
{
    internal Breakthrough? Breakthrough { get; private set; }

    internal void OpenWall(Breakthrough b)
    {
        Breakthrough = b;
        GiveUp();
    }

    Vector2 SamplePoint(int index)
    {
        var (x, z) = WorldLayout.FromSample(_column + index % _columns, _row + index / _columns);
        return new((float)x, (float)z);
    }

    internal Vector2[] WallSamples(Bite bite) => [.. _bites.Where(m => m.Center.X == bite.Center.X && m.Level == bite.Level)
        .SelectMany(m => m.Samples).Distinct().Select(SamplePoint)];

    internal float WallVolume(Bite bite) => _bites.Where(m => m.Center.X == bite.Center.X && m.Level == bite.Level && !m.Open)
        .Sum(m => m.Volume - m.Done);

    internal bool ClearApproach(BreachRamp ramp, Func<Vector2, bool> protectedFloor, out HashSet<int> excluded)
    {
        excluded = [];
        foreach (int n in _bites.SelectMany(m => m.Samples).Distinct())
        {
            var p = SamplePoint(n);
            var q = Plan.ToShape(p.X, p.Y);
            if (q.X > ramp.Join || !protectedFloor(p)) continue;
            if (q.X < ramp.Join - 18 && q.X >= ramp.From && MathF.Abs(ramp.Floor - Floor) > 1) return false;
            excluded.Add(n);
        }
        return true;
    }

    bool BreachSample(Breakthrough breach, int n, out float floor)
    {
        var p = SamplePoint(n);
        float x = Plan.ToShape(p.X, p.Y).X;
        floor = breach.Ramp.At(x, Floor);
        return x < breach.Cut && !breach.Protected.Contains(n);
    }

    TerrainPatch BreachedTerrain(Breakthrough breach)
    {
        var samples = (ushort[])_ground.Clone();
        var changed = new bool[samples.Length];
        foreach (int n in _bites.SelectMany(m => m.Samples))
            if (BreachSample(breach, n, out float floor))
            {
                ushort raw = WorldLayout.HeightToRaw(floor);
                if (raw < samples[n]) (samples[n], changed[n]) = (raw, true);
            }
        return new(Id, _column, _row, _columns, _rows, samples, changed);
    }
}

sealed class BreachSource : ISnapshotSource
{
    public object? Publish(World world) => world.SystemOf<DigWork>()?.Marks();
}

sealed class BreachView
{
    object? _seen;
    public DigView[] VisibleDigs { get; private set; } = [];
    public Cave[] VisibleCaves { get; private set; } = [];
    public string[] HiddenPatches { get; private set; } = [];

    public static bool AtWar(WorldSnapshot snapshot, int faction, int other) =>
        snapshot.Treaties.Any(t => t.Treaty == FactionTreaty.War
            && (t.First == faction && t.Second == other || t.Second == faction && t.First == other));

    public void Clear()
    {
        _seen = null;
        VisibleDigs = [];
        VisibleCaves = [];
        HiddenPatches = [];
    }

    public void Update(WorldSnapshot snapshot, DigLayouts layout, DigOptions? options, Func<int, bool> share)
    {
        int faction = snapshot.Viewer.Faction;
        var marks = snapshot.Extra<WallMarks>();
        var version = (layout, options, marks, snapshot.Treaties, snapshot.Coalitions, faction);
        if (version.Equals(_seen)) return;
        _seen = version;
        var discovered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in marks?.Marks ?? [])
        {
            if (m.Attacker == faction) discovered.Add(m.Defense);
            if (m.Defender == faction) discovered.Add(m.Dig);
        }
        bool Show(string id, int owner) => owner < 0 || share(owner) || !AtWar(snapshot, faction, owner) || discovered.Contains(id);
        var digs = layout.Digs.Where(d => Show(d.Id, d.Owner)).ToArray();
        var caves = layout.Caves.Where((c, i) => options is null || i >= options.Survey.Length || options.Survey[i].Id != c.Id
            || Show(c.Id, options.Survey[i].Owner)).ToArray();
        var hidden = layout.Digs.Except(digs).Select(d => d.Id).Concat(layout.Caves.Except(caves).Select(c => c.Id)).ToArray();
        if (!digs.SequenceEqual(VisibleDigs)) VisibleDigs = digs;
        if (!caves.SequenceEqual(VisibleCaves)) VisibleCaves = caves;
        if (!hidden.SequenceEqual(HiddenPatches)) HiddenPatches = hidden;
    }

    public bool Defend(ModContext context, ModFrame frame, Vector3? at)
    {
        WallWork? work = DigMode.Wall;
        DigMode.Wall = null;
        if (work is null) return false;
        if (frame.Selected.Count is 0 or > Net.MaxPeople || at is null)
            frame.Notify("Select workers and point at the wall or breach", error: true);
        else
            context.Enqueue(new WorkWall(work.Value, new(at.Value.X, at.Value.Z), [.. frame.Selected]) { Tick = 0 });
        return true;
    }
}

sealed class BreachMap : IUiExtension
{
    public string Id => "excavation-breaches";

    public void Register(UiRegistration registration) => registration.AddMapMarkers(m => Markers(m.Snapshot));

    static IEnumerable<UiMapMarker> Markers(WorldSnapshot snapshot)
    {
        foreach (var mark in snapshot.Extra<WallMarks>()?.Marks ?? [])
            if (mark.Defender == snapshot.Viewer.Faction && !mark.Sealed)
                yield return new(mark.Point, "Nest", new(1, 0.35f, 0.25f, 1), "Breach", mark.Sealing ? "Seal work ordered" : "Enemy tunnel", 0, 0.85f);
    }
}
