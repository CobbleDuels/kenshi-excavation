using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Game.Ui;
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
    const float SealedEnd = 54, SealedCut = 63; // a sealed tunnel stops this far before the joint, and its rock comes back a little further

    public float End => Sealed ? Ramp.Join - SealedEnd : OpenEnd;
    public float Cut => Ramp.Join - (Sealed ? SealedCut : 0);
}

sealed record BreachMark(int Defender, Vector2 Point, bool Sealed, bool Sealing);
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
    const float LastWall = 3, ReinforcedWall = 9; // times the work of plain rock
    const float Clearance = 18; // room a person needs above a floor
    const float FloorTolerance = 25; // how far above or below the floor a worker still counts as standing on it
    const string HardRock = "The rock is too hard here";
    const string NoWayIn = "No way in from here. Dig a tunnel or a room in from another side";
    readonly HashSet<string> _reinforced = [];
    readonly Dictionary<string, (string Defense, float Row, float Done)> _wallHits = [];
    readonly Dictionary<string, SealJob> _seals = [];
    readonly HashSet<string> _pendingBreaches = [];
    readonly HashSet<string> _oldStairs = []; // from 1.4.0, which let them open straight into an enemy base: closed once nobody is in there and nothing is built there
    WallMarks? _wallMarks;
    bool _wallMarksDirty = true;

    sealed record SealJob(CharacterId[] Workers, float Done);

    sealed record Defense(string Id, int Owner, DigView? Dig, Cave? Cave, TerrainPatch? Patch)
    {
        public bool At(Vector2 p) => Dig?.IsOpenAt(p) == true || Cave?.InPlan(p.X, p.Y) == true || Patch is not null && Owns(Patch, p);

        /// The floor a breach could join at this point, if there is room to stand on it.
        public float? Floor(Vector2 p)
        {
            ICavity? space = Dig is { } d ? (d.IsOpenAt(p) && !d.IsRamp && !d.Downward ? d.Tunnel : null) : Cave;
            if (space is null || !space.InPlan(p.X, p.Y)) return null;
            float floor = space.FloorAt(p.X, p.Y);
            return space.Inside(new(p.X, floor + Clearance, p.Y)) > 0 ? floor : null;
        }
    }

    bool MayPlanBreach(World world, int attacker, int defender) => world.Settings.Server is not null
        && IsBreachWar(settings.Breaching, attacker, defender,
            world.SystemOf<PopulationSystem>()?.Data.Relations.Treaty(attacker, defender) ?? FactionTreaty.Neutral);

    internal static bool IsBreachWar(bool enabled, int attacker, int defender, FactionTreaty treaty) =>
        enabled && attacker >= 0 && defender >= 0 && attacker != defender && treaty == FactionTreaty.War;

    internal static bool CanBreach(bool war, int attackers, int defenders) => war && attackers > 0 && defenders > 0;

    /// Breaking in needs Breaching on, a war between the two, and players of both sides online.
    bool MayBreak(World world, int attacker, int defender) =>
        CanBreach(MayPlanBreach(world, attacker, defender), Present(world, attacker), Present(world, defender));

    float WallEffort(Dig dig, Bite bite, string defense) => dig.WallVolume(bite) * (_reinforced.Contains(defense) ? ReinforcedWall : LastWall);

    static int Present(World world, int faction) => world.Players.Of(faction) is { Exists: true } clan
        ? world.Players.PresentSeatsOf(clan) : 0;

    Defense[] NearDefenses(World world, Dig dig)
    {
        if (world.Settings.Server is null) return [];
        bool Near(Vector2 p, float reach) =>
            Vector2.DistanceSquared(p, dig.Plan.Origin) <= MathF.Pow(reach + dig.Plan.Shape.Reach + 128, 2);
        var foreign = new List<Defense>();
        foreach (var other in _digs)
            if (other.Started && other.Owner >= 0 && !Share(world, dig.Owner, other.Owner) && Near(other.Plan.Origin, other.Plan.Shape.Reach))
                foreign.Add(new(other.Id, other.Owner, other.View(), null, world.Terrain.Patches.Find(PatchId(other.Id))));
        foreach (var cave in Caves)
            if (cave.Owner >= 0 && !Share(world, dig.Owner, cave.Owner) && Near(new(cave.Origin.X, cave.Origin.Z), cave.Reach))
                foreign.Add(new(cave.Id, cave.Owner, null, cave, world.Terrain.Patches.Find(PatchId(cave.Id))));
        return [.. foreign];
    }

    static Defense? AtWall(Dig dig, Bite bite, Defense[] defenses)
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
            if (defense.Owner == opening.Defender || MayBreak(world, dig.Owner, defense.Owner)) continue;
            for (float x = opening.Ramp.Join - 18; x <= opening.OpenEnd + 18; x += 9)
            {
                float half = dig.Plan.Shape.HalfWidthAt(x) + 9;
                for (float y = -half; y <= half; y += 9)
                    if (defense.At(dig.Plan.ToMap(new(x, y)))) return true;
            }
        }
        return false;
    }

    /// Work on the last wall of an enemy base only counts up: the wall opens all at once, after the terrain update.
    void StrikeWall(World world, Dig dig, Bite bite, Defense defense, float work)
    {
        if (!MayBreak(world, dig.Owner, defense.Owner))
        {
            PauseAtWall(world, dig);
            return;
        }
        if (dig.Plan.Shape.IsStairs)
        {
            StopAtWall(world, dig, NoWayIn); // it slopes to its own room and can't meet the defender's floor: only a tunnel or a room breaks in
            return;
        }
        var hit = _wallHits.GetValueOrDefault(dig.Id);
        bool started = hit.Defense == defense.Id && hit.Row == bite.Center.X;
        if (!started && Opening(world, dig, bite, defense, NearDefenses(world, dig)) is null)
        {
            StopAtWall(world, dig, NoWayIn); // said before the work, not after it
            return;
        }
        float done = started ? hit.Done + work : work;
        _wallHits[dig.Id] = (defense.Id, bite.Center.X, done);
        if (done >= WallEffort(dig, bite, defense.Id)) _pendingBreaches.Add(dig.Id);
    }

    /// How the wall opens; null when it can't from here.
    Breakthrough? Opening(World world, Dig dig, Bite bite, Defense defense, Defense[] defenses) =>
        TryBreach(dig, bite, defense.Id, defense.Owner, defense.Floor, defense.At, p => FloorIsProtected(world, dig, p)) is { } opening
            && !ProtectedClanAtJoint(world, dig, opening, defenses) ? opening : null;

    internal static Breakthrough? TryBreach(Dig dig, Bite bite, string defense, int owner,
        Func<Vector2, float?> defendedFloor, Func<Vector2, bool> defendedGround, Func<Vector2, bool> protectedGround)
    {
        if (dig.Downward || dig.IsRamp || dig.Plan.Shape.IsStairs || dig.Tunnel is null) return null;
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
        || world.Terrain.Patches.All.Any(patch => patch.Id.StartsWith(PatchId(""), StringComparison.Ordinal)
            && patch.Id != PatchId(dig.Id) && Owns(patch, p));

    static bool Owns(TerrainPatch patch, Vector2 p)
    {
        var (x, z) = WorldLayout.ToSample(p.X, p.Y);
        return patch.TryGet((int)Math.Round(x), (int)Math.Round(z), out _);
    }

    /// Breaking in is not allowed now (no war, or a side is offline): the diggers leave, and the plan waits for a new order.
    static void PauseAtWall(World world, Dig dig)
    {
        if (dig.Ordered) Notice(world, dig.Owner, HardRock);
        dig.Ordered = false;
    }

    /// The breach can never open here: the dig ends where it is.
    void StopAtWall(World world, Dig dig, string why)
    {
        _wallHits.Remove(dig.Id);
        dig.GiveUp();
        Notice(world, dig.Owner, why);
    }

    internal static bool Valid(WorkWall command) => command.Work is WallWork.Reinforce or WallWork.Seal
        && Planner.InWorld(command.Point) && command.Who.Count is > 0 and <= Net.MaxPeople
        && command.Who.All(id => id.Slot >= 0 && id.Generation >= 0);

    void ApplyWallWork(World world, PlayerSeat seat, WorkWall command)
    {
        if (!Valid(command) || command.Who.Any(id => !MayOrder(world, seat, id))) return;
        int faction = seat.Faction.Index;
        Notice(world, faction, command.Work == WallWork.Seal ? OrderSeal(world, faction, command) : Reinforce(world, faction, command));
    }

    /// Returns what the defender is told.
    string OrderSeal(World world, int faction, WorkWall command)
    {
        var point = command.Point;
        var attack = _digs.Where(d => d.Breakthrough is { Sealed: false } b && b.Defender == faction
                && Vector2.DistanceSquared(b.Point, point) <= WallReach * WallReach)
            .MinBy(d => Vector2.DistanceSquared(d.Breakthrough!.Point, point));
        if (attack?.Breakthrough is not { } b) return "Point at a breach in your base";
        if (Obstructed(world, attack, b)) return "Clear the entrance before sealing the breach";
        if (_seals.ContainsKey(attack.Id)) return "Seal work has already been ordered";
        var assigned = _seals.Values.SelectMany(job => job.Workers).ToHashSet();
        var workers = command.Who.Distinct().Where(id => !assigned.Contains(id) && AtWork(world, id, b.Point, b.Ramp.Floor)).ToArray();
        if (workers.Length == 0) return $"Bring selected workers within {WallReach / 10:0} m of the breach, on your side";
        _seals.Add(attack.Id, new(workers, 0));
        _wallMarksDirty = true;
        return "Seal work ordered";
    }

    /// Returns what the owner is told.
    string Reinforce(World world, int faction, WorkWall command)
    {
        var point = command.Point;
        var room = _digs.FirstOrDefault(d => d.Owner == faction && d.Tunnel is not null && d.View().IsOpenAt(point));
        string? defense = room?.Id;
        var cave = defense is null ? Caves.FirstOrDefault(c => c.Owner == faction && c.InPlan(point.X, point.Y)) : null;
        defense ??= cave?.Id;
        if (defense is null) return "Point at the floor by a wall of your base";
        if (_reinforced.Contains(defense)) return "This room is already reinforced";
        float floor = cave?.FloorAt(point.X, point.Y) ?? room!.Tunnel!.FloorAt(point.X, point.Y);
        foreach (var id in command.Who)
        {
            if (!AtWork(world, id, point, floor) || world.Characters.Cold(id.Slot)?.Inventory is not { } inventory
                || inventory.All().FirstOrDefault(i => i.Record == Pickaxe.IronPlate) is not { } plate) continue;
            if (!inventory.RemoveOne(plate)) continue;
            _reinforced.Add(defense);
            return "Reinforced with Iron Plates";
        }
        return $"Bring a selected worker carrying Iron Plates within {WallReach / 10:0} m of the wall";
    }

    static bool AtWork(World world, CharacterId id, Vector2 point, float floor)
    {
        if (!world.Characters.TryResolveNext(id, out int slot)) return false;
        ref var worker = ref world.Characters.Next[slot];
        return worker.Alive && world.Characters.Cold(slot) is { Medical: not { Incapacitated: true } }
            && MathF.Abs(worker.Position.Y - floor) < FloorTolerance
            && Vector2.DistanceSquared(new(worker.Position.X, worker.Position.Z), point) < WallReach * WallReach;
    }

    static bool Obstructed(World world, Dig tunnel, Breakthrough b)
    {
        for (int slot = 0; slot < world.Characters.HighWater; slot++)
            if (IsThere(world, slot) && BlocksSeal(tunnel, b, world.Characters.Next[slot].Position)) return true;
        return world.Buildings.All.Any(site => !site.Stowed && site.Carried is null && BlocksSeal(tunnel, b, site.Position));
    }

    /// Is this point in the stretch the seal fills back in, with some margin around it?
    internal static bool BlocksSeal(Dig tunnel, Breakthrough b, Vector3 p)
    {
        const float before = 81, after = 18, side = 24, height = 65;
        var q = tunnel.Plan.ToShape(p.X, p.Z);
        return q.X >= b.Ramp.Join - before && q.X <= tunnel.Plan.ToShape(b.Point.X, b.Point.Y).X + after
            && MathF.Abs(q.Y) < tunnel.Plan.Shape.HalfWidthAt(q.X) + side
            && MathF.Abs(p.Y - b.Ramp.At(q.X, tunnel.Floor)) < height;
    }

    /// Also whoever is out of the world while their player is offline: they come back at the same spot, which must not be rock by then.
    static bool IsThere(World world, int slot) => world.Characters.Next[slot].Alive || world.Characters.Cold(slot) is not null;

    static bool AnyoneAt(World world, Func<Vector3, bool> at) =>
        Enumerable.Range(0, world.Characters.HighWater).Any(s => IsThere(world, s) && at(world.Characters.Next[s].Position));

    void CloseOldStairs(World world)
    {
        foreach (var id in _oldStairs.Order(StringComparer.Ordinal).ToArray())
        {
            if (_digs.Find(d => d.Id == id) is not { Breakthrough: null } dig || OpenInto(world, dig) is not { } found)
            {
                _oldStairs.Remove(id);
                continue;
            }
            var (row, defense) = found;
            bool In(Vector3 p) => dig.IsOpenAt(new(p.X, p.Z)) && dig.Plan.ToShape(p.X, p.Z).X > row - 27
                && MathF.Abs(p.Y - dig.FloorAt(new Vector2(p.X, p.Z))) < 65;
            if (AnyoneAt(world, In)
                || world.Buildings.All.Any(b => !b.Stowed && b.Carried is null && In(b.Position))) continue;
            // What lies there, at least the stone of the dig itself, goes to the part that stays open.
            var kept = dig.Plan.ToMap(new(row - 36, 0));
            var at = new Vector3(kept.X, dig.FloorAt(kept), kept.Y);
            foreach (var item in world.GroundItems.All.Where(i => i.Slot is null && In(i.Position)).ToArray())
                world.GroundItems.Move(item.Id, at, item.Rotation);
            _oldStairs.Remove(id);
            dig.CloseFrom(row);
            QueueCut(world, dig.Terrain(), id);
            UpdateReady(world);
            _activityChanged = true;
            Notice(world, dig.Owner, "Your stairs opened into the base of another faction: that end has been closed");
            Notice(world, defense.Owner, "Stairs of another faction that opened into your base have been closed");
        }
    }

    /// The first row of the stairs that lies open against an enemy base that was there before them.
    (float Row, Defense Defense)? OpenInto(World world, Dig dig)
    {
        Defense[] defenses = [.. NearDefenses(world, dig).Where(d => d.Cave is not null || Net.Number(d.Id) < Net.Number(dig.Id))];
        foreach (var bite in dig.OpenRows())
            if (AtWall(dig, bite, defenses) is { } defense) return (bite.Center.X, defense);
        return null;
    }

    bool FinishWalls(World world)
    {
        if (_pendingBreaches.Count == 0 && _seals.Count == 0) return false;
        var changes = new List<SimCommand>();
        bool changed = OpenBreaches(world, changes);
        FinishSeals(world, changes);
        if (changes.Count > 0) ApplyTerrain(world, changes);
        return changed || changes.Count > 0;
    }

    /// The walls whose work was completed open now, if the rules still allow it.
    bool OpenBreaches(World world, List<SimCommand> changes)
    {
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
            if (hit.Defense != defense.Id || hit.Row != bite.Center.X || hit.Done < WallEffort(dig, bite, defense.Id)) continue;
            changed = true;
            if (!MayBreak(world, dig.Owner, defense.Owner))
            {
                PauseAtWall(world, dig);
                continue;
            }
            if (Opening(world, dig, bite, defense, defenses) is not { } opening)
            {
                StopAtWall(world, dig, NoWayIn);
                continue;
            }
            dig.OpenWall(opening);
            _wallMarksDirty = true;
            _wallHits.Remove(dig.Id);
            changes.Add(Recut(world, dig));
            Notice(world, dig.Owner, "Your dig has broken through to an enemy base");
            Notice(world, defense.Owner, "An enemy tunnel has broken into your base. To seal it, click on it in digging mode");
        }
        _pendingBreaches.Clear();
        return changed;
    }

    /// Seals whose time is up close the gap, unless someone is standing in it.
    void FinishSeals(World world, List<SimCommand> changes)
    {
        foreach (var (id, job) in _seals.ToArray())
        {
            if (job.Done < SealSeconds || _digs.Find(d => d.Id == id) is not { Breakthrough: { Sealed: false } b } dig
                || StoppedByObstruction(world, id, dig, b)) continue;
            StopSeal(id);
            dig.OpenWall(b with { Sealed = true });
            changes.Add(Recut(world, dig));
            Notice(world, b.Defender, "The breach has been sealed");
        }
    }

    /// The dig's terrain as it is now, replacing a cut still waiting for its tick.
    SetTerrainPatch Recut(World world, Dig dig)
    {
        string id = PatchId(dig.Id);
        _cuts.RemoveAll(c => c is SetTerrainPatch { Patch: var patch } && patch.Id == id);
        return new SetTerrainPatch(dig.Terrain().WithId(id)) { Tick = world.Tick };
    }

    bool StoppedByObstruction(World world, string id, Dig dig, Breakthrough b)
    {
        if (!Obstructed(world, dig, b)) return false;
        StopSeal(id);
        Notice(world, b.Defender, "Seal work stopped: clear the entrance");
        return true;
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
            if (StoppedByObstruction(world, id, dig, b)) continue;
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
            return new BreachMark(breach.Defender, breach.Point, breach.Sealed, _seals.ContainsKey(d.Id));
        })];
        if (_wallMarks is null || !marks.SequenceEqual(_wallMarks.Marks)) _wallMarks = new(marks);
        return _wallMarks;
    }

    void SaveWalls(BinaryWriter w)
    {
        w.Write(_oldStairs.Count);
        foreach (var id in _oldStairs.Order(StringComparer.Ordinal)) w.Write(id);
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

    void ReadWalls(BinaryReader r, int version)
    {
        if (version >= 11)
            for (int n = r.ReadInt32(); n > 0; n--) _oldStairs.Add(r.ReadString());
        else _oldStairs.UnionWith(_digs.Where(d => d.Plan.Shape.IsStairs && d.Started).Select(d => d.Id));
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
        foreach (var id in _oldStairs.Order(StringComparer.Ordinal)) hash.Add(Rng.StableHash(id));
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

    /// The dig and the breach in its wall under the new numbers of their factions.
    internal void Renumber(Func<int, int> now)
    {
        Owner = now(Owner);
        if (Breakthrough is { } b) Breakthrough = b with { Defender = now(b.Defender) };
    }

    /// One bite of each row already open, from the entrance on. The first row stays out: it is the way out of the room before it.
    internal IEnumerable<Bite> OpenRows() => _bites.GroupBy(m => m.Center.X).OrderBy(g => g.Key).Skip(1).Select(g => g.FirstOrDefault(m => m.Open)).OfType<Bite>();

    /// The rock comes back from that row on, for good.
    internal void CloseFrom(float row)
    {
        foreach (var m in _bites)
            if (m.Center.X >= row) (m.Done, m.Inherited) = (0, false);
        GiveUp();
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

sealed class BreachMap : IUiExtension
{
    public string Id => "excavation-breaches";

    public void Register(UiRegistration registration) => registration.AddMapMarkers(m => Markers(m.Snapshot));

    static IEnumerable<UiMapMarker> Markers(WorldSnapshot snapshot)
    {
        foreach (var mark in snapshot.Extra<WallMarks>()?.Marks ?? [])
            if (mark.Defender == snapshot.Viewer.Faction && !mark.Sealed)
                yield return new(mark.Point, "Nest", new(1, 0.35f, 0.25f, 1), Words.Of("Breach"), Words.Of(mark.Sealing ? "Seal work ordered" : "Enemy tunnel"), 0, 0.85f);
    }
}
