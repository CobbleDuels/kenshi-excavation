using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Excavation;

/// The digs, finished ones included (drawing the tunnel needs them), and who works on them. The "Dig" job sits in the character's job list, like the game's own;
/// only people carrying a pickaxe work. Everything here runs in the serial step of the simulation.
public sealed partial class DigWork(string mod, DigSettings settings, ModTerrain terrain, TaskType job) : ISnapshotSource, IPausedCommandHandler, IStateHashed, IModSaveData, IKept, IChooserOwner, IJobSource, INeedRateFilter
{
    internal const string Animation = "stonemine";
    internal const string InHand = "excavation-pickaxe";
    internal const float Near = 22;
    internal const int Format = 18; // of what goes into the save
    const int Wait = 150; // ticks before trying a failed path again
    const int MaxOrdersPerTick = 16; // dig plans and wall orders, each
    internal const string CavePrefix = "cave-"; // ids of the natural caves

    internal Meitou.Simulation.Population.PopulationData? _data;
    Func<int, bool>? _waitsForTown;
    internal readonly List<Dig> _digs = [];
    internal IReadOnlyList<Dig> Digs => _digs;
    internal float Retake => settings.Retake;
    internal bool TownsGrow => settings.TownGrowth;
    internal DigSettings Settings => settings;
    internal ModTerrain Terrain => terrain;
    readonly List<SimCommand> _cuts = [];
    readonly Vehicles _vehicles = new(mod, terrain.BaseHeightAt);
    readonly Dictionary<CharacterId, long> _noPath = [];
    readonly Dictionary<CharacterId, long> _waiting = []; // since when the newly opened passage has not been walkable
    internal readonly Dictionary<CharacterId, TaskBar> _bars = []; // who has the pickaxe in hand

    readonly Dictionary<CharacterId, int> _failures = [];
    readonly HashSet<CharacterId> _warned = []; // who was already told why they are not digging

    /// Who is swinging the pickaxe right now; the hunger math reads it from several threads.
    volatile HashSet<CharacterId> _digging = [];

    readonly Scatterer _scatterer = new(terrain);
    Dictionary<CharacterId, DigSound.Worker> _workers = [];
    readonly Dictionary<CharacterId, DigSound.Worker> _townWorkers = []; // sim-only scratch: never published or handed out as _workers
    readonly HashSet<int> _diggers = [];

    /// The digs that can be worked on now: ordered, and with the way to them open. Replaced as a whole.
    internal volatile Dig[] _ready = [];
    readonly Dictionary<CharacterId, string> _targets = []; // the piece each one was sent to
    readonly Dictionary<CharacterId, string> _workplace = []; // which one they are on, so they don't switch halfway

    const string Squat = "squat T";
    const float SecondsPerPlate = 20; // seconds, for someone untrained
    readonly Dictionary<CharacterId, (float Done, TaskBar Bar)> _repairs = [];

    internal Cave[] Caves { get; private set; } = [];
    readonly HashSet<int> _cells = [];
    string? _loadNotice;
    bool _readDigs, _checkTerrain;
    bool _needsIdleCleanup = true;

    /// The id of the terrain patch this mod keeps for a dig or a cave.
    string PatchId(string id) => mod + "/" + id;

    internal void QueueCut(World world, TerrainPatch patch, string id) =>
        _cuts.Add(new SetTerrainPatch(patch.WithId(PatchId(id))) { Tick = world.Tick + 1 });

    public void Register(ChooserRegistry chooser) => chooser.Jobs(job, this);

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (Kept.Asleep)
        {
            Rest(world, commands);
            return;
        }
        Hooks.Run("vendors of towns", () => TownLife.CheckVendors(world, Caves, mod));
        if (_uncut is { } before)
        {
            Land(world, before);
            _uncut = null;
        }
        if (_cuts.Count > 0)
        {
            ApplyTerrain(world, _cuts);
            _cuts.Clear();
            SettleStones(world);
        }
        if (_checkTerrain) CheckTerrain(world);
        Migrate(world);
        RestoreJobs(world);
        (_pace, _hunger, _wear, _stone) = (settings.Speed, settings.Hunger, settings.Wear, settings.Stone);
        bool changed = Hooks.Run("breaches", false, () => FinishWalls(world)) | Hooks.Run("buildings in the rock", false, () => UpdateHalls(world));
        Hooks.Run("handing over a base", () => ExpireOffers(world));
        int plans = 0, walls = 0;
        foreach (var command in commands)
        {
            if (command is CleanCaves)
            {
                if (command.Seat == 0 && Seat(world, command) is { } local)
                {
                    _cleaning = local.Faction.Index;
                    Notice(world, local.Faction.Index, "Closing the natural caves. If the game is paused, let it run for a moment.");
                }
                continue;
            }
            if (command is not (PlanDig or CancelDig or GiveUpDig or DropPlans or OrderDig or WorkWall or GiveBase or AnswerBase) || Seat(world, command) is not { } seat) continue;
            int faction = seat.Faction.Index;
            switch (command)
            {
                case PlanDig plan when ++plans <= MaxOrdersPerTick:
                    changed |= ApplyPlan(world, seat, plan);
                    break;
                case CancelDig:
                    changed |= Undo(world, seat);
                    break;
                case WorkWall wall when world.Settings.Server is not null && ++walls <= MaxOrdersPerTick:
                    ApplyWallWork(world, seat, wall);
                    break;
                case GiveUpDig giveUp when Net.ValidId(giveUp.Id):
                    changed |= GiveUp(world, faction, giveUp.Id);
                    break;
                case DropPlans:
                    changed |= Drop(world, faction);
                    break;
                case GiveBase or AnswerBase:
                    changed |= ApplyHandover(world, seat, command);
                    break;
                case OrderDig order when Net.Valid(order) && CanOrder(world, order):
                    changed |= ApplyOrder(world, faction, order);
                    break;
            }
        }
        if (changed || _readDigs)
        {
            UpdateReady(world);
            _activityChanged = true;
            _readDigs = false;
        }
        PublishFloors(world);
        Hooks.Run("vehicles in digs", () => _vehicles.Follow(world, _digs, Caves, _floors.Values));
        if (_loadNotice is { } notice && world.Players.Seat(0) is { Faction.Exists: true } host)
        {
            Notice(world, host.Faction.Index, notice);
            _loadNotice = null;
        }
        if (!_toldTowns && world.Players.Seat(0) is { Faction.Exists: true })
        {
            _toldTowns = true;
            if (TownRules.Active is null)
                foreach (int clan in Caves.Select(c => KeptTowns.Ruler(c.TownData)).OfType<int>().Where(f => f >= 0).Distinct()) Notice(world, clan, NoTowns);
        }
    }

    internal const string NoTowns = "Your underground town is safe in the save, but it stands still: running a town has left Excavation";
    bool _toldTowns;

    internal const string Unread = "This save's digs could not be read: a newer Excavation made it. They stay safe in the save, but digging is off until you update the mod";

    /// With a save that could not be read: says so once, and to whoever tries to dig.
    void Rest(World world, IReadOnlyList<SimCommand> commands)
    {
        if (!_toldUnread && world.Players.Seat(0) is { Faction.Exists: true } host)
        {
            _toldUnread = true;
            Notice(world, host.Faction.Index, Unread);
        }
        foreach (int faction in commands.Where(c => c is PlanDig or CancelDig or GiveUpDig or DropPlans or OrderDig or WorkWall or GiveBase or AnswerBase or CleanCaves)
            .Select(c => Seat(world, c)?.Faction.Index).OfType<int>().Distinct()) Notice(world, faction, Unread);
    }

    bool _toldUnread;

    /// A save made right after a bite can miss its cut: the terrain only takes it on the next tick.
    void CheckTerrain(World world)
    {
        foreach (var dig in _digs.Where(o => o.Started && (o.Building is null || o.HasSoil)))
            if (dig.Terrain() is var cut && !(world.Terrain.Patches.Find(PatchId(dig.Id)) is { } made && made.Raw.SequenceEqual(cut.Raw)))
                QueueCut(world, cut, dig.Id);
        foreach (var cave in Caves)
            if (world.Terrain.Patches.Find(PatchId(cave.Id)) is null)
                QueueCut(world, cave.Trench(terrain.ReadSamples), cave.Id);
        // And one made right as the caves closed can still hold their trenches.
        foreach (var patch in world.Terrain.Patches.All)
            if (patch.Id.StartsWith(PatchId(CavePrefix), StringComparison.Ordinal) && !Array.Exists(Caves, c => PatchId(c.Id) == patch.Id))
                _cuts.Add(new RemoveTerrainPatch(patch.Id) { Tick = world.Tick + 1 });
        _checkTerrain = false;
    }

    /// Cancels an unfinished dig: what was dug stays, a dig not started yet goes away. A finished one is filled in.
    bool GiveUp(World world, int faction, string id)
    {
        if (_digs.Find(o => o.Id == id && o.Owner == faction) is not { } dig)
        {
            Notice(world, faction, "You can only cancel or fill in a dig of your faction");
            return false;
        }
        if (dig.Finished) return Fill(world, faction, dig, "filled in");
        (dig.People, dig.Pace) = (0, 0);
        if (dig.Started) dig.GiveUp();
        else _digs.Remove(dig);
        _wallHits.Remove(dig.Id);
        Notice(world, faction, dig.Started ? $"{dig.Name} canceled, what was dug stays" : $"{dig.Name} canceled");
        return true;
    }

    /// Planned and not touched yet. What the rock opens for a building goes with the building.
    internal static bool CanDrop(string? planner, bool started, bool finished) => !started && !finished && Halls.BuildingOf(planner) is null;

    /// Forgets the faction's plans nobody has started to dig.
    bool Drop(World world, int faction)
    {
        var plans = _digs.Where(o => o.Owner == faction && CanDrop(o.Planner, o.Started, o.Finished)).ToArray();
        if (plans.Length == 0)
        {
            Notice(world, faction, "There are no plans to cancel: what is started is canceled one by one, with X");
            return false;
        }
        foreach (var dig in plans)
        {
            _digs.Remove(dig);
            _wallHits.Remove(dig.Id);
        }
        Notice(world, faction, plans.Length == 1 ? $"{plans[0].Name} canceled" : $"{plans.Length} planned shapes canceled");
        return true;
    }

    /// Sends the people to dig: all the faction's digs, or the one named.
    bool ApplyOrder(World world, int faction, OrderDig order)
    {
        if (!Order(world, faction, order.Target))
        {
            Notice(world, faction, "There are no matching digs of your faction to order");
            return false;
        }
        _warned.ExceptWith(order.Who);
        foreach (var id in order.Who.Distinct())
        {
            int slot = id.Slot;
            var cold = world.Characters.Cold(slot)!;
            if (!cold.Jobs.Exists(j => j.Type == job)) cold.Jobs.Add(PermaJob.Untargeted(job));
            world.LastingIds.GetOrGive(id);
            cold.Orders |= CharacterOrders.Jobs;
            _noPath.Remove(id);
            _workplace.Remove(id);
            if (order.Target is { } target) _targets[id] = target;
            else _targets.Remove(id);
            if (!HasPickaxe(cold)) Warn(world, cold, id, "has no pickaxe to dig with");
            else if (Starving(cold)) Warn(world, cold, id, "is too hungry to dig");
            else if (cold.OrderQueue.Front is { Row: TaskType.Rest } rest)
            {
                // End floor rest without erasing the orders queued behind it.
                Hooks.Run("orders behind a rest", () => cold.OrderQueue.PopFront());
                if (ReferenceEquals(cold.OrderQueue.Front, rest)) cold.OrderQueue.Clear(); // better without those than without the dig
                if (cold.Running is { Row: TaskType.Rest, Source: TaskSource.Order })
                    TaskStart.End(world, slot, TaskEnd.Stopped);
            }
            DecisionSystem.Request(world, slot);
        }
        Notice(world, faction, order.Target is null ? "Digs ordered for your faction" : "Digger orders accepted");
        return true;
    }

    void ApplyTerrain(World world, IReadOnlyList<SimCommand> changes)
    {
        var before = world.Terrain.Patches;
        Cut(world, changes);
        PublishFloors(world);
        Land(world, before);
    }

    /// Changes the terrain now. Where the game does not let a mod do that, it does so itself on its next tick: false.
    static bool Cut(World world, IReadOnlyList<SimCommand> changes)
    {
        if (Hooks.Run("cuts in the same tick", false, () => { world.Terrain.Take(changes); return true; })) return true;
        foreach (var change in changes) world.Defer(change with { Tick = world.Tick + 1 });
        return false;
    }

    /// Whoever stood on the ground as it was goes down with it.
    void Land(World world, TerrainPatches before)
    {
        // A standing character on the new slab keeps the same height when the ground under it drops.
        var kept = new List<(int Slot, Vector3 At)>();
        if (_floors.Count > 0)
            for (int i = 0; i < world.Characters.HighWater; i++)
            {
                var p = world.Characters.Next[i].Position;
                if (world.Characters.Next[i].Alive && world.CarrierSpaces.OpenAt(p, 2)?.Carrier.Owner == _floorOwner) kept.Add((i, p));
            }
        if (!Hooks.Run("standing on ground that is cut", false, () => { world.Terrain.MoveStanding(world.Characters, before); return true; })) Lower(world, before);
        foreach (var (slot, at) in kept) world.Characters.Next[slot].Position = at;
    }

    /// What the game's WorldTerrain.MoveStanding does, for a game without it.
    static void Lower(World world, TerrainPatches before)
    {
        if (world.Terrain.Ground is not { } ground) return;
        for (int s = 0; s < world.Characters.HighWater; s++)
        {
            ref var n = ref world.Characters.Next[s];
            if (!n.Alive) continue;
            float was = ground(n.Position.X, n.Position.Z, before);
            if (MathF.Abs(n.Position.Y - was) <= WorldTerrain.StandSlack) n.Position.Y += ground(n.Position.X, n.Position.Z, world.Terrain.Patches) - was;
        }
    }

    /// Hired diggers begin what is planned around them by themselves. What was begun and stopped since waits for the player's word.
    void BeginAround(World world, int faction, Vector3 from)
    {
        bool begun = false;
        foreach (var o in _digs)
            if (o.Owner == faction && !o.Ordered && !o.Started && !o.Finished && o.Progress == 0 && InReach(o, from, false)) begun |= Order(world, faction, o.Id);
        if (!begun) return;
        UpdateReady(world);
        _activityChanged = true;
    }

    bool IsOpen(World world, Vector2 p, Dig except) => _digs.Exists(o => o != except && Share(world, o.Owner, except.Owner) && o.IsOpenAt(p));

    /// The piece still to be dug that this one depends on.
    Dig? Previous(Dig o) => _digs.Find(n => n != o && n.Owner == o.Owner && !n.Finished && n.Covers(o.Plan.Access, 0));

    /// Orders the faction's piece and the way to it, or the faction's whole plan.
    bool Order(World world, int faction, string? target)
    {
        if (target is null)
        {
            bool found = false;
            foreach (var pending in _digs.Where(o => o.Owner == faction && !o.Finished))
                pending.Ordered = found = true;
            return found;
        }
        var o = _digs.Find(o => o.Id == target && (o.Owner == faction || RoomWork.Welcomes(world, o, faction)) && !o.Finished);
        if (o is null) return false;
        for (int n = 0; o is not null && n < 50; n++)
        {
            o.Ordered = true;
            o = o.Plan.Link == 0 ? null : Previous(o);
        }
        return true;
    }

    /// Redoes what is inherited from neighbors and the list of what can already be dug.
    internal void UpdateReady(World world)
    {
        foreach (var o in _digs)
            if (!o.Finished) o.Inherit([.. _digs.Where(v => v != o && Share(world, v.Owner, o.Owner) && v.Started && !v.Downward && !v.IsRamp)]);
        _ready = [.. _digs.Where(o => o.Ordered && !o.Finished && (o.Plan.Link == 0 || o.Started || Reachable(world, o)))];
    }

    /// Has the neighbor opened this piece's door, all of its width? Otherwise the diggers would have nowhere to stand.
    internal bool Reachable(World world, Dig o)
    {
        if (!IsOpen(world, o.Plan.Access, o)) return false;
        if (Previous(o) is not { } neighbor) return true;
        float half = o.Plan.Shape.HalfWidthAt(o.Plan.Threshold) + 9.5f; // the entrance takes one more point on each side
        for (float x = -12; x >= -48; x -= 18)
            for (float y = 0; y <= half; y += 18)
                foreach (float side in (float[])[1, -1])
                {
                    var p = o.Plan.ToMap(new(o.Plan.Threshold + x, y * side));
                    if (neighbor.Plan.Contains(p.X, p.Y) && !neighbor.IsOpenAt(p)) return false;
                }
        return true;
    }

    /// A cave nobody can enter goes away, and its square is drawn again. false when the player is around.
    internal bool CloseCave(World world, Cave c)
    {
        if (Occupied(world, c, 200)) return false;
        if (c.Kind == CaveKind.Town && !TownLife.RemoveParties(world, c, mod)) return false;
        world.SystemOf<CaveGuests>()?.Remove(world, c);
        if (world.SystemOf<Meitou.Simulation.Population.PopulationSystem>() is { } population)
            foreach (var g in c.Groups)
                if (world.Platoons.FindByTag(mod, g.Tag) is { } p) population.DespawnPlatoon(world, p.Id);
        RemoveFurniture(world, Residents.FurnitureIn(world, c));
        Caves = [.. Caves.Where(o => o != c)];
        _reinforced.Remove(c.Id);
        world.Defer(new RemoveTerrainPatch(PatchId(c.Id)) { Tick = world.Tick + 1 });
        int square = Scatterer.SquareOf(c.Mouth);
        if (_cells.Contains(square) && (_redone[square] = _redone.GetValueOrDefault(square) + 1) <= 4)
            _cells.Remove(square);
        return true;
    }

    readonly Dictionary<int, int> _redone = [];

    /// Has the player built on, or is standing on, the place where the cave would open?
    bool Occupied(World world, Cave c, float clearance = 150)
    {
        bool Near(Vector3 p) => Vector2.Distance(new(p.X, p.Z), new(c.Origin.X, c.Origin.Z)) < c.Reach + clearance;
        bool IsPlayers(Meitou.Simulation.Construction.BuildSite b) => !b.TownBuilt || !Array.Exists(Caves, o => o == c); // the residents' furniture does not count
        if (world.Buildings.All.Any(b => IsPlayers(b) && Near(b.Position)) || Settled(world).Any(o => o != c && Vector3.Distance(o.Origin, c.Origin) < o.Reach + c.Reach + 100)) return true;
        for (int s = 0; s < world.Characters.HighWater; s++)
            if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { IsPlayer: true } && Near(world.Characters.Next[s].Position)) return true;
        return _vehicles.At(world, Near);
    }

    /// The right click on the pickaxe, inside the backpack: stops what they are doing and repairs it.
    public bool Repair(ItemUse use)
    {
        var characters = use.World.Characters;
        if (!characters.TryResolveNext(use.User, out int slot) || characters.Cold(slot) is not { IsPlayer: true } cold) return false;
        if (_repairs.ContainsKey(use.User)) return true;
        string? blocker = Pickaxe.Blocker(cold);
        if (blocker is not null)
        {
            Notice(use.World, cold.Faction, $"{cold.Name} {blocker}");
            return true;
        }
        TaskStart.End(use.World, slot, TaskEnd.Stopped);
        _repairs[use.User] = (0, new TaskBar("Repairing pickaxe", 0));
        return true;
    }

    /// Each repair in progress, one plate at a time, until it is new or the plates run out.
    void DoRepairs(World world)
    {
        foreach (var (id, (done, bar)) in _repairs.ToArray())
        {
            if (!world.Characters.TryResolveNext(id, out int slot) || world.Characters.Cold(slot) is not { } cold)
            {
                _repairs.Remove(id);
                continue;
            }
            ref var n = ref world.Characters.Next[slot];
            string? end = !n.Alive || cold.Medical is { Incapacitated: true } ? "" : done > 0 && n.Task != (byte)CharacterTask.Idle ? "stopped repairing the pickaxe" : Pickaxe.Blocker(cold);
            if (end is not null)
            {
                if (cold.ModTaskBar == bar) cold.ModTaskBar = null;
                _repairs.Remove(id);
                if (end.Length > 0 && end != "has no worn pickaxe") Notice(world, cold.Faction, $"{cold.Name} {end}");
                else if (end.Length > 0) Notice(world, cold.Faction, $"{cold.Name} repaired the pickaxe");
                continue;
            }
            float smithing = Math.Clamp(cold.Stats?[StatsEnumerated.SmithingWeapon] ?? 0, 0, 100) / 100;
            float now = done + world.Settings.TickSeconds * (1 + smithing) / SecondsPerPlate;
            cold.Stats?.Gain(StatsEnumerated.SmithingWeapon, 0.01f * world.Settings.TickSeconds);
            cold.ModClip = new ModClip(Squat, world.Tick);
            if (now >= 1)
            {
                now = 0.001f;
                var p = Pickaxe.CarriedBy(cold)!;
                cold.Inventory!.RemoveOne(cold.Inventory.All().First(i => i.Record == Pickaxe.IronPlate));
                p.Charges = MathF.Min(p.MaxCharges, p.Charges + Pickaxe.ChargePerPlate(p, smithing));
                // Almost there: another plate would be a waste.
                if (p.MaxCharges - p.Charges < 0.5f * Pickaxe.ChargePerPlate(p, smithing))
                {
                    cold.ModTaskBar = null;
                    _repairs.Remove(id);
                    Notice(world, cold.Faction, $"{cold.Name} repaired the pickaxe");
                    continue;
                }
            }
            var fresh = new TaskBar($"Repairing pickaxe {now * 100:0}%", now);
            cold.ModTaskBar = fresh;
            _repairs[id] = (now, fresh);
        }
    }

    internal static bool HasPickaxe(CharacterCold cold) => Pickaxe.CarriedBy(cold) is not null;

    /// Below 1 the game already counts it as real hunger: nobody digs like that.
    static bool Starving(CharacterCold cold) => cold.Medical is { Hunger: < 1 };

    internal float _pace = 1, _hunger = 1, _wear = 1, _stone = 1; // from the settings, copied in the serial step

    /// Digging makes people much hungrier; the character panel shows the same math.
    public float Rate(World world, in NeedRateAsk ask) => ask.Kind == NeedKind.Hunger && _digging.Contains(ask.Character) ? ask.Rate * _hunger : ask.Rate;

    void Warn(World world, CharacterCold cold, CharacterId id, string why)
    {
        if (_warned.Add(id)) Notice(world, cold.Faction, $"{cold.Name} {why}");
    }

    /// How far from where they are the people of a town find work by themselves. Those the player leads go wherever they are sent.
    const float Around = 2500;

    static bool InReach(Dig o, Vector3 from, bool led) => led || Vector2.DistanceSquared(Entrance(o), new(from.X, from.Z)) < Around * Around;

    bool HasWork(World world, int slot, CharacterCold cold) => HasWork(cold.Faction, world.Characters.IdOf(slot), world.Characters.Next[slot].Position, TownLife.Obeys(world, cold));

    bool HasWork(int faction, CharacterId id, Vector3 from, bool led) => Array.Exists(_ready, o => o.Owner == faction && InReach(o, from, led))
        || _targets.TryGetValue(id, out string? target) && Array.Exists(_ready, o => o.Id == target && TownOf(o.Planner) is not null);

    /// Where this person works now: the piece they were sent to, or the missing way to it; otherwise the closest open one with fewer people.
    Dig Choose(CharacterId id, int faction, Vector3 from, bool led, Dictionary<Dig, List<int>> teams)
    {
        if (_targets.TryGetValue(id, out string? target))
        {
            var o = _digs.Find(o => o.Id == target && (o.Owner == faction || TownOf(o.Planner) is not null) && !o.Finished);
            if (o is null) _targets.Remove(id);
            for (int n = 0; o is not null && n < 50; n++, o = Previous(o))
                if (_ready.Contains(o)) return o;
        }
        var chosen = (_workplace.TryGetValue(id, out string? spot) ? Array.Find(_ready, o => o.Id == spot && o.Owner == faction && InReach(o, from, led)) : null)
            ?? _ready.Where(o => o.Owner == faction && InReach(o, from, led)).MinBy(o => Vector2.Distance(Entrance(o), new(from.X, from.Z)) + 150 * (teams.TryGetValue(o, out var e) ? e.Count : 0))!;
        _workplace[id] = chosen.Id;
        return chosen;
    }

    static Vector2 Entrance(Dig o) => o.Station(o.BiteFor(0)!, 0);

    public DecisionCheck CanRun(World world, int slot, int k)
    {
        var cold = world.Characters.Cold(slot)!;
        if (!cold.IsPlayer || !HasWork(world, slot, cold)) return DecisionCheck.No("nothing is marked to dig");
        if (_repairs.ContainsKey(world.Characters.IdOf(slot))) return DecisionCheck.No("repairing the pickaxe");
        if (!HasPickaxe(cold)) return DecisionCheck.No("needs a pickaxe");
        if (_noPath.TryGetValue(world.Characters.IdOf(slot), out long to) && world.Tick < to) return DecisionCheck.No("can't reach the dig");
        if (Starving(cold)) return DecisionCheck.No("too hungry to dig");
        return cold.Running?.Row == job ? DecisionCheck.Runs : DecisionCheck.Run;
    }

    public void Start(World world, int slot, int k) => Halt(world, slot, k); // Step chooses where to walk

    void Halt(World world, int slot, int k) =>
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, job, TaskSource.Job) { Job = k });

    public void Stop(World world, int slot, int k) => TaskStart.End(world, slot, TaskEnd.Stopped);

    void Walk(World world, int slot, int k, Vector2 to) =>
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, job, TaskSource.Job) { Job = k, Goal = to, Mode = SpeedMode.Run });

    void Walk(World world, int slot, int k, Vector3 to) =>
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, job, TaskSource.Job) { Job = k, Point = to, Mode = SpeedMode.Run });

    public void SlowWorld(World world)
    {
        if (Kept.Asleep) return;
        Hooks.RunWith("gates", (Self: this, World: world), static s => s.Self.HoldGates(s.World));
        Migrate(world);
        LiveInCaves(world);
        DigOn(world);
    }

    (int Cell, Cave? Cave)? FindNewCave(World world, Meitou.Simulation.Population.PopulationData data) =>
        _scatterer.Find(world, data, _cells, _redone, Settled(world), _waitsForTown ??= WaitsForTown);

    /// New caves, and what goes on in all of them. Each part stops alone when the game lacks something it needs: the digs go on without it.
    void LiveInCaves(World world)
    {
        var population = world.SystemOf<Meitou.Simulation.Population.PopulationSystem>();
        _data ??= population?.Data;
        var guests = world.SystemOf<CaveGuests>();
        if (_cleaning is { } faction)
        {
            _cleaning = null;
            Hooks.RunWith("closing the caves", (Self: this, World: world, Faction: faction), static s => s.Self.Clean(s.World, s.Faction));
        }
        if (!_cavesDisabled && _data is { } data
            && Hooks.RunWith("new caves", (Self: this, World: world, Data: data), null, static s => s.Self.FindNewCave(s.World, s.Data)) is { } cell)
        {
            _cells.Add(cell.Cell);
            if (cell.Cave is { } fresh && !Occupied(world, fresh) && world.Terrain.Patches.Count < WorldTerrain.MaxPatches
                && !_digs.Any(d => (fresh.IsTown || d.Below is not null) && Meets(d.Plan, fresh)
                    || d.Below is { } floor && Meets(floor.Cut(d.Plan.Forward), fresh)))
            {
                Caves = [.. Caves, fresh];
                var trench = fresh.Trench(terrain.ReadSamples);
                QueueCut(world, trench, trench.Id);
            }
        }
        if (world.Tick % 60 == 0) UpdateReady(world);
        if (world.Tick % 120 == 17 && population is not null) DespawnReleased(world, population);
        (int Faction, Vector3 At)[]? townPlayers = null;
        SortedDictionary<int, List<Vector3>>? cavePlayers = null;
        void NoticeFaction(int faction, string line) => Notice(world, faction, line);
        Cave c = null!; // the one the parts below are for: made once a tick, not for each cave
        Action ruled = () => TownRules.Now.Live(world, c, population!, this, mod, NoticeFaction, ref townPlayers);
        Action town = () => TownLife.Update(world, c, population!, this, mod, NoticeFaction, ref townPlayers);
        Action residents = () => Residents.Update(world, c, mod);
        Func<bool> settle = () => Residents.Settle(world, c, mod);
        Func<bool?> passage = () => c.Passage.Check(world, c);
        Action life = () => CaveLife.Update(world, c, _data!, mod, settings.Retake, NoticeFaction, ref cavePlayers);
        Action guest = () => guests!.Update(world, c, population!);
        foreach (var cave in Caves)
        {
            c = cave;
            if (population is not null) Hooks.Run("towns", ruled);
            if (c.Kind == CaveKind.Town)
            {
                if (!c.IsTown && world.Tick % 60 == 0) InheritRooms(c);
                if (population is not null) Hooks.Run("towns", town);
                continue;
            }
            if (!c.Accessible)
            {
                if (c.Populated) Hooks.Run("residents of caves", residents);
                if (Hooks.Run("the way into caves", null, passage) is { } passes)
                {
                    c.Claim(world);
                    c.Accessible = passes || c.Owner >= 0 || !CloseCave(world, c); // someone lives in it: it is their gate that is in the way
                }
            }
            else if (!c.Populated) c.Populated = Hooks.Run("new residents", false, settle);
            else
            {
                Hooks.Run("residents of caves", residents);
                if (_data is not null) Hooks.Run("life of caves", life);
            }
            if (c.Populated && population is not null && guests is not null) Hooks.Run("guests of caves", guest);
        }
    }

    void DespawnReleased(World world, Meitou.Simulation.Population.PopulationSystem population)
    {
        List<int>? gone = null;
        foreach (var p in world.Platoons.All)
        {
            if (!p.ModSpawned || p.Campaign is not null || p.State != Meitou.Simulation.Factions.PlatoonState.Unloaded || p.Pinned || p.Captive || p.Held || p.HoldOwner is not null) continue;
            if (!p.ModTags.TryGetValue(mod, out string? tag) || tag != CaveLife.ReleasedTag) continue;
            (gone ??= []).Add(p.Id);
        }
        if (gone is null) return;
        for (int i = 0; i < gone.Count; i++)
            population.DespawnPlatoon(world, gone[i]);
    }

    void DigOn(World world)
    {
        DoRepairs(world);
        SealBreaches(world);
        if (_oldStairs.Count > 0) CloseOldStairs(world);

        var characters = world.Characters;
        if (_digs.Count == 0 && _repairs.Count == 0 && _seals.Count == 0 && _oldStairs.Count == 0 && _bars.Count == 0 && !_needsIdleCleanup)
        {
            if (world.Tick % 32 == 0)
                foreach (int s in TownLife.PlayersIn(characters))
                    if (characters.Next[s].Alive && characters.Cold(s) is { IsPlayer: true } cold && HasPickaxe(cold))
                        _diggers.Add(cold.Faction);
            // _workers may already belong to a published DigActivity: never clear or write into that instance in place.
            if (Array.Exists(Caves, static c => c.Kind == CaveKind.Town))
            {
                _townWorkers.Clear();
                DigTowns(world, _townWorkers);
                if (_townWorkers.Count > 0) _workers = new Dictionary<CharacterId, DigSound.Worker>(_townWorkers);
                else if (_workers.Count > 0) _workers = [];
            }
            else if (_workers.Count > 0) _workers = [];
            if (_digging.Count > 0) _digging = [];
            return;
        }
        var teams = new Dictionary<Dig, List<int>>();
        var sent = new List<(int Faction, int Slot, Stall Why)>();
        for (int s = 0; s < characters.HighWater; s++)
        {
            if (!characters.Next[s].Alive || characters.Cold(s) is not { } cold) continue;
            if (cold.IsPlayer && world.Tick % 32 == 0 && HasPickaxe(cold)) _diggers.Add(cold.Faction); // on the way, fixes the ones from old saves
            if (cold.IsPlayer && cold.Jobs.Exists(j => j.Type == job)) sent.Add((cold.Faction, s, WhyIdle(world, characters.IdOf(s), cold)));
            if (world.Tick % 32 == 0 && cold.IsPlayer && cold.Jobs.Exists(j => j.Type == job) && HasPickaxe(cold) && !TownLife.Obeys(world, cold))
                BeginAround(world, cold.Faction, characters.Next[s].Position);
            bool works = cold.IsPlayer && HasWork(world, s, cold) && cold.Running?.Row == job && cold.Jobs.Exists(j => j.Type == job) && HasPickaxe(cold) && !_repairs.ContainsKey(characters.IdOf(s));
            if (works && Starving(cold))
            {
                Warn(world, cold, characters.IdOf(s), "is too hungry to keep digging");
                works = false;
            }
            if (!works)
            {
                PutDown(cold, characters.IdOf(s));
                if (cold.Running?.Row == job) TaskStart.End(world, s, TaskEnd.Stopped);
                continue;
            }
            var dig = Choose(characters.IdOf(s), cold.Faction, characters.Next[s].Position, TownLife.Obeys(world, cold), teams);
            if (!teams.TryGetValue(dig, out var team)) teams[dig] = team = [];
            team.Add(s);
        }

        var digging = new HashSet<CharacterId>();
        var workers = new Dictionary<CharacterId, DigSound.Worker>();
        foreach (var dig in _digs.ToArray())
        {
            if (!teams.TryGetValue(dig, out var team))
            {
                (dig.People, dig.Pace) = (0, 0);
                continue;
            }
            TerrainPatch? terrain = null;
            var defenses = dig.Below is null ? NearDefenses(world, dig) : [];
            var front = float.NaN;
            Defense? wall = null;
            bool lastWall = false; // the sound of a wall that is about to give way
            int people = 0;
            float total = 0;
            int beside = TownOf(dig.Planner) is null ? 0 : RoomPeople; // the places of the people of the town
            for (int i = beside; i < team.Count + beside; i++)
            {
                if (dig.BiteFor(i) is not { } bite) break;
                if (bite.Center.X != front)
                {
                    front = bite.Center.X;
                    wall = AtWall(dig, bite, defenses);
                    lastWall = wall is not null && MayBreak(world, dig.Owner, wall.Owner);
                }
                int digger = team[i - beside];
                float m3 = Step(world, dig, digger, Station(world, dig, bite, i));
                if (m3 <= 0) continue;
                people++;
                total += m3;
                var id = characters.IdOf(digger);
                digging.Add(id);
                var feet = characters.Next[digger].Position;
                var face = dig.Plan.ToMap(bite.Center);
                var toward = new Vector2(face.X - feet.X, face.Y - feet.Z);
                // Place the impact near the face, on the side the pickaxe swings from.
                var offset = toward * MathF.Min(0.4f, 12 / MathF.Max(toward.Length(), 1));
                workers[id] = new(dig.Id, feet + new Vector3(offset.X, 12, offset.Y), lastWall);
                if (dig.Below is not null && dig.WillFinish(bite, m3) && FloorObstruction(world, dig, opening: true) is { } blocker)
                {
                    dig.Ordered = false;
                    Notice(world, dig.Owner, blocker);
                }
                else if (wall is null)
                {
                    terrain = dig.Strike(bite, m3) ?? terrain;
                    if (beside > 0) Rooms.Help(dig, characters.Cold(digger)!.Faction, m3);
                    if (_stone > 0 && dig.Quarry(m3 * _stone, RockPerStone)) DropStone(world, feet);
                }
                else StrikeWall(world, dig, bite, wall, m3);
                if (dig.Finished || !dig.Ordered || _pendingBreaches.Contains(dig.Id)) break;
            }
            (dig.People, dig.Pace) = dig.Ordered ? (people, total / world.Settings.TickSeconds) : (0, 0);
            if (terrain is not null || dig.Finished || !dig.Ordered) UpdateReady(world);
            if (dig.Finished && wall is null) Notice(world, dig.Owner, $"{dig.Name} finished");
            if (terrain is not null) QueueCut(world, terrain, terrain.Id);
        }
        foreach (var dig in _digs) dig.Why = dig.Finished || !dig.Ordered || dig.People > 0 ? Stall.None : WhyStopped(dig, sent, teams);
        DigTowns(world, workers);
        if (!digging.SetEquals(_digging)) _digging = digging;
        _workers = workers;
        _needsIdleCleanup = _digs.Count > 0 || _repairs.Count > 0 || _seals.Count > 0 || _oldStairs.Count > 0 || _bars.Count > 0 || _workers.Count > 0 || _digging.Count > 0;
    }

    /// The digs of the towns themselves, and the work of their people. All that is of towns has one name: it goes off together.
    void DigTowns(World world, Dictionary<CharacterId, DigSound.Worker> workers) => Hooks.Run("towns", () => TownRules.Now.Dig(world, this, workers));

    RoomWork? _rooms;
    internal RoomWork Rooms => _rooms ??= TownRules.Now.WorkFor(this);

    /// What keeps somebody with the job of digging from it.
    Stall WhyIdle(World world, CharacterId id, CharacterCold cold) =>
        cold.Medical is { Incapacitated: true } ? Stall.Down
        : _repairs.ContainsKey(id) ? Stall.Repairing
        : !HasPickaxe(cold) ? Stall.NoPickaxe
        : Starving(cold) ? Stall.Hungry
        : _failures.GetValueOrDefault(id) >= 4 ? Stall.NoPath
        : _noPath.TryGetValue(id, out long to) && world.Tick < to ? Stall.Walking
        : !cold.Orders.HasFlag(CharacterOrders.Jobs) ? Stall.JobsOff : Stall.Busy;

    /// Why nobody is digging an ordered piece: what the player can do something about comes first.
    Stall WhyStopped(Dig dig, List<(int Faction, int Slot, Stall Why)> sent, Dictionary<Dig, List<int>> teams)
    {
        if (!sent.Exists(p => p.Faction == dig.Owner)) return Stall.Nobody;
        if (!_ready.Contains(dig)) return Stall.Blocked;
        if (teams.TryGetValue(dig, out var team)) return team.TrueForAll(s => sent.Exists(p => p.Slot == s && p.Why == Stall.NoPath)) ? Stall.NoPath : Stall.Walking;
        var free = sent.Where(p => p.Faction == dig.Owner && !teams.Values.Any(t => t.Contains(p.Slot))).ToArray();
        return free.Length == 0 ? Stall.Elsewhere : free.Min(p => p.Why);
    }

    /// The station closest to the rock that can be stood on: the navigation mesh reads only one terrain point in two (36), and its edge can be well before the wall.
    /// The first bites of a piece are in the passage to its neighbor, and in a narrow one the usual distance lands past its other wall.
    internal Vector2 Station(World world, Dig dig, Bite m, int index)
    {
        if (dig.Below is not null) return dig.Station(m, index);
        foreach (float behind in (ReadOnlySpan<float>)[0, 9, 18, 27, 36, 45, -9, -18, -27, -36, -45])
            for (float side = 1; side >= 0; side -= 0.5f)
            {
                var p = dig.Station(m, index, behind, side);
                if (Stands(world, dig, p)) return p;
            }
        // On a mountain the ground in front of the mouth may be too steep, or under rocks that only leave with the first of the soil: the entrance is
        // struck from the closest footing.
        if (!dig.Downward && !dig.IsRamp && dig.Plan.Link == 0 && m.Center.X < dig.Plan.Shape.Start + 36)
            for (float far = 18; far <= 108; far += 9)
                for (int side = 0; side < 16; side++)
                {
                    var (sin, cos) = MathF.SinCos((side + index) * MathF.PI / 8);
                    var p = dig.Plan.ToMap(m.Center + new Vector2(cos, sin) * far);
                    float height = HeightAt(dig, p) ?? terrain.HeightAt(p.X, p.Y);
                    if (MathF.Abs(height - dig.Floor) < FloorTolerance && world.Walkability.IsWalkable(p.X, p.Y, height)) return p;
                }
        // In the open, people can strike from any side.
        if (dig.Downward || dig.IsRamp)
            for (float far = 18; far <= 72; far += 9)
                for (int side = 0; side < 8; side++)
                {
                    var (sin, cos) = MathF.SinCos((side + index) * MathF.PI / 4);
                    var p = dig.Plan.ToMap(m.Center + new Vector2(cos, sin) * far);
                    if (HeightAt(dig, p) is { } height && world.Walkability.IsWalkable(p.X, p.Y, height)) return p;
                }
        // Too deep to climb down: they work from the rim, on the closest side.
        if (dig.Downward)
        {
            var f = dig.Plan.Shape;
            Vector2 mid = new((f.Start + f.End) / 2, 0);
            Vector2? best = null;
            for (float far = 24; far <= 78 && best is null; far += 18)
                for (int side = 0; side < 24; side++)
                {
                    var (sin, cos) = MathF.SinCos((side + 0.5f * index) * MathF.PI / 12);
                    Vector2 heading = new(cos, sin), q = mid;
                    while (f.Contains(q)) q += heading * 9;
                    var p = dig.Plan.ToMap(q + heading * far);
                    if ((best is not { } b || Vector2.Distance(p, dig.Plan.ToMap(m.Center)) < Vector2.Distance(b, dig.Plan.ToMap(m.Center)))
                        && world.Walkability.IsWalkable(p.X, p.Y, HeightAt(dig, p) ?? terrain.HeightAt(p.X, p.Y))) best = p;
                }
            if (best is { } rim) return rim;
        }
        return dig.Downward || dig.IsRamp ? dig.Station(m, index) : dig.Plan.Link > 0 ? dig.Plan.Access : dig.Station(m, 0, 0, 0);
    }

    /// Can someone work from here? In a tunnel only from its own floor: beside a narrower one the closest ground is the top of the mountain.
    bool Stands(World world, Dig dig, Vector2 p)
    {
        float height = HeightAt(dig, p) ?? dig.Floor;
        return (dig.Downward || dig.IsRamp || height < dig.FloorAt(p) + FloorTolerance) && world.Walkability.IsWalkable(p.X, p.Y, height);
    }

    /// The ground as it is now: in the passage between two pieces, it was the neighbor that lowered it.
    internal float? HeightAt(Dig dig, Vector2 p) => dig.Below?.Upper
        ?? (!dig.IsOpenAt(p) && _digs.Find(o => o.IsOpenAt(p)) is { } other ? other.HeightAt(p) : dig.HeightAt(p));

    /// One worker in one tick: walks to the station or digs. Returns the m³ taken out.
    float Step(World world, Dig dig, int slot, Vector2 station)
    {
        ref var n = ref world.Characters.Next[slot];
        var cold = world.Characters.Cold(slot)!;
        var id = world.Characters.IdOf(slot);
        int k = cold.Jobs.FindIndex(j => j.Type == job);
        bool walking = n.Task == (byte)CharacterTask.GoTo;

        if (Vector2.Distance(new(n.Position.X, n.Position.Z), station) > Near
            || dig.Below is { } floor && MathF.Abs(n.Position.Y - floor.Upper) > 10)
        {
            if (walking)
            {
                PutDown(cold, id);
                return 0;
            }
            // Navigation is rebuilt a little after each bite; before that the path would go around over the top.
            if (HeightAt(dig, station) is not null && !Stands(world, dig, station))
            {
                if (!_waiting.TryGetValue(id, out long since)) _waiting[id] = since = world.Tick;
                if (world.Tick - since < Wait) return 0;
                cold.WalkEnd = WalkEnd.Failed;
            }
            _waiting.Remove(id);
            if (cold.WalkEnd == WalkEnd.Failed)
            {
                _noPath[id] = world.Tick + Wait;
                // Newly opened ground takes a while to become a path: only warns about people who fail several times in a row.
                if ((_failures[id] = _failures.GetValueOrDefault(id) + 1) >= 4) Warn(world, cold, id, "can't reach the dig");
                cold.WalkEnd = WalkEnd.None;
                TaskStart.End(world, slot, TaskEnd.Stopped);
                return 0;
            }
            if (dig.Below is { } below) Walk(world, slot, k, new Vector3(station.X, below.Upper, station.Y));
            else Walk(world, slot, k, station);
            return 0;
        }

        if (walking) Halt(world, slot, k);
        _failures.Remove(id);
        n.Yaw = MathF.Atan2(dig.Plan.Forward.X, dig.Plan.Forward.Y);
        cold.ModClip = new ModClip(Animation, world.Tick);
        if (!_bars.ContainsKey(id)) cold.SetBoneMesh(new BoneMesh(InHand, "Pickaxe.mesh", "Bip01 Prop2", Vector3.Zero, Quaternion.Identity));
        cold.ModTaskBar = _bars[id] = new TaskBar($"Digging {dig.Progress * 100:0}%", dig.Progress);

        float Level(StatsEnumerated s) => Math.Clamp(cold.Stats?[s] ?? 0, 0, 100) / 100;
        float weakness = Math.Clamp((cold.Medical?.Hunger ?? 3) - 1, 0.5f, 1); // hungry people yield down to half
        cold.Stats?.Gain(StatsEnumerated.Labouring, 0.01f * world.Settings.TickSeconds);
        // m³ per second: 1 untrained, 4 with practice and strength at 100. A tunnel has close to 1500.
        float m3 = (1 + 2 * Level(StatsEnumerated.Labouring) + Level(StatsEnumerated.Strength)) * weakness * _pace * world.Settings.TickSeconds;
        // Practiced hands wear it down to half as much.
        if (Pickaxe.WearDown(cold, m3 * _wear * (1 - 0.5f * Level(StatsEnumerated.Labouring))) is { } warning) Notice(world, cold.Faction, $"{cold.Name} {warning}");
        return m3;
    }

    internal const float RockPerStone = 100; // m³: a tunnel leaves about 15
    internal const string RawStone = "1515-gamedata.base";

    const int LooseStones = 200;

    /// It falls at the feet of whoever cut it, for someone to carry away. The game keeps only so many dropped items and forgets the oldest:
    /// stone nobody picks up must not push out somebody's loot.
    void DropStone(World world, Vector3 at)
    {
        var lying = world.GroundItems;
        int dropped = lying.All.Count(i => i.Item.Saved is null && i.Slot is null && i.Camp is null);
        if (dropped >= lying.Limit || lying.All.Count(i => i.Item.Record == RawStone) >= Math.Min(LooseStones, lying.Limit / 2)) return;
        if (_data?.Items.Create(RawStone, 1) is { } stone) lying.Drop(stone, at, world.Tick % 360 * MathF.PI / 180);
    }

    /// In a pit the ground goes down under what already fell.
    void SettleStones(World world)
    {
        var lying = world.GroundItems;
        for (int i = 0; i < lying.All.Count; i++)
        {
            var stone = lying.All[i];
            Vector2 p = new(stone.Position.X, stone.Position.Z);
            if (stone.Item.Record != RawStone || !_digs.Exists(o => (o.Downward || o.IsRamp) && o.IsOpenAt(p))) continue;
            float ground = terrain.HeightAt(p.X, p.Y);
            if (stone.Position.Y > ground + 1) lying.Move(stone.Id, stone.Position with { Y = ground }, stone.Rotation);
        }
    }

    internal void PutDown(CharacterCold cold, CharacterId id)
    {
        if (!_bars.Remove(id, out var bar)) return;
        cold.RemoveBoneMesh(InHand);
        if (cold.ModTaskBar == bar) cold.ModTaskBar = null;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_digs.Count);
        h.Add(Caves.Length);
        h.Add(_cavesDisabled ? 1 : 0);
        h.Add(_cleaning ?? -1);
        h.Add(_lastId);
        foreach (var o in Offers) { h.Add(o.Id); h.Add(o.From); h.Add(o.To); h.Add(o.Until); h.Add(o.Scope); }
        foreach (var o in _digs)
        {
            h.Add(Net.Number(o.Id));
            h.Add(o.Owner);
            if (o.Planner is { } who) h.Add(Rng.StableHash(who));
            h.Add(o.Plan.Origin.X);
            h.Add(o.Plan.Origin.Y);
            h.Add(o.Done);
            h.Add((o.Finished ? 1 : 0) + (o.Ordered ? 2 : 0));
            if (o.Below is { } below)
            {
                h.Add(Net.Number(below.Parent));
                h.Add(below.Head.X); h.Add(below.Head.Y); h.Add(below.Run); h.Add(below.Upper);
                h.Add(o.Floor);
                h.Add(o.Plan.Forward.X); h.Add(o.Plan.Forward.Y);
                h.Add(o.Plan.Shape.Scale);
                h.Add(Rng.StableHash(o.Plan.Shape.Name));
            }
        }
        foreach (var c in Caves)
        {
            h.Add(c.Seed);
            h.Add((int)c.Kind);
            h.Add(c.IsTown ? 1 : 0);
            h.Add(c.Owner);
            h.Add(c.Gated ? 1 : 0);
            h.Add(c.ClearedFaction);
            h.Add(c.Waves);
            TownRules.Now.Hash(c, ref h);
            if (c.Kind == CaveKind.Town) c.Digging.Hash(ref h);
            if (c.Kind == CaveKind.Town)
            {
                TownLife.Hash(c, ref h);
                h.Add(c.Accessible ? 1 : 0);
                h.Add(c.Furnished ? 1 : 0);
                h.Add(c.LegacyFurniture ? 1 : 0);
                h.Add(c.Furniture.Count);
                foreach (string site in c.Furniture) h.Add(Rng.StableHash(site));
                h.Add(c.Groups.Count);
                foreach (var group in c.Groups)
                {
                    h.Add(Rng.StableHash(group.Tag));
                    h.Add(Rng.StableHash(group.Behavior));
                    h.Add(group.Patrols ? 1 : 0);
                }
                if (c.IndoorTown) h.Add(1);
                if (c.RegionalTownHash is { } townHash)
                {
                    h.Add(townHash);
                    foreach (var s in c.Segments)
                    {
                        h.Add(s.A); h.Add(s.B); h.Add(s.FloorA); h.Add(s.FloorB);
                        h.Add(s.WidthA); h.Add(s.WidthB); h.Add(s.HeightA); h.Add(s.HeightB);
                    }
                }
            }
            h.Add(c.LootWave ?? -1);
            h.Add(c.Bringing ?? -1);
            foreach (var (faction, name) in c.Known)
            {
                h.Add(faction);
                h.Add(Rng.StableHash(name));
            }
        }
        foreach (int cell in _cells.Order()) h.Add(cell);
        HashWalls(ref h);
    }

    public Kept Kept { get; } = new("digs");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        var w = new BinaryWriter(s);
        w.Write(Format);
        w.Write(_digs.Count);
        foreach (var o in _digs) o.Save(w);
        w.Write(Caves.Length);
        foreach (var c in Caves) c.Save(w);
        w.Write(_cells.Count);
        foreach (int c in _cells.Order()) w.Write(c);
        w.Write(_lastId);
        w.Write(_scatterer.Salt);
        w.Write(_redone.Count);
        foreach (var (cell, count) in _redone.OrderBy(x => x.Key)) { w.Write(cell); w.Write(count); }
        w.Write(_cavesDisabled);
        WriteJobs(w);
        SaveWalls(w);
        w.Flush();
    }

    void Load(Stream s)
    {
        var r = new BinaryReader(s);
        int version = r.ReadInt32();
        if (version is not (>= 1 and <= Format)) throw new InvalidDataException("Unknown dig save format.");
        for (int n = r.ReadInt32(); n > 0; n--) _digs.Add(Dig.Read(r, version));
        if (version >= 2) Caves = [.. Enumerable.Range(0, r.ReadInt32()).Select(_ => Cave.Read(r, version))];
        if (version >= 3)
            for (int n = r.ReadInt32(); n > 0; n--) _cells.Add(r.ReadInt32());
        if (version >= 7)
        {
            _lastId = r.ReadInt32();
            // Format 7 was written both with and without the salt. Its tail is a count and pairs of ints.
            if (version >= 8 || (s.Length - s.Position) % (2 * sizeof(int)) == 0)
                _scatterer.Salt = r.ReadInt32();
            _checkTerrain = true;
            for (int n = r.ReadInt32(); n > 0; n--) _redone.Add(r.ReadInt32(), r.ReadInt32());
        }
        else _migrate = true;
        if (version >= 8)
        {
            _cavesDisabled = r.ReadBoolean();
            ReadJobs(r);
        }
        if (version >= 9) ReadWalls(r, version);
        _lastId = Math.Max(_lastId, _digs.Select(o => Net.Number(o.Id)).DefaultIfEmpty(0).Max());
        _readDigs = true;
    }
}
