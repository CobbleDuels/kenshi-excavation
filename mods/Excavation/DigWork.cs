using System.Collections.Concurrent;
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

public sealed record PlanDig(Dig Dig) : SimCommand;
/// A map square already drawn, with the cave it got or with none.
public sealed record SeedCell(int Cell, Cave? Cave, TerrainPatch? Trench) : SimCommand;
/// Removes the whole dig.
public sealed record CancelDig(string Id) : SimCommand;
/// Gives up on what is left; with nothing open, the dig disappears.
public sealed record GiveUpDig(string Id) : SimCommand;
/// Sends people to dig one piece, with whatever is missing to reach it, or the whole plan.
public sealed record OrderDig(IReadOnlyList<CharacterId> Who, string? Target = null) : SimCommand;

/// The digs, finished ones included (drawing the tunnel needs them), and who works on them. The "Dig" job sits in the character's job list, like the game's own;
/// only people carrying a pickaxe work. Everything here runs in the serial step of the simulation.
public sealed class DigWork(string mod, DigSettings settings, Func<float, float, float> ground) : ITickSystem, IStateHashed, IModSaveData, IChooserOwner, IJobSource, INeedRateFilter
{
    public const TaskType DigTask = (TaskType)7310;
    internal const string Animation = "stonemine";
    const string InHand = "excavation-pickaxe";
    const float Near = 22;
    const int Format = 6; // of what goes into the save
    const int Wait = 150; // ticks before trying a failed path again

    public Meitou.Simulation.Population.PopulationData? Data;
    readonly List<Dig> _digs = [];
    readonly Dictionary<CharacterId, long> _noPath = [];
    readonly Dictionary<CharacterId, long> _waiting = []; // since when the newly opened passage has not been walkable
    readonly Dictionary<CharacterId, TaskBar> _bars = []; // who has the pickaxe in hand

    readonly Dictionary<CharacterId, int> _failures = [];
    readonly HashSet<CharacterId> _warned = []; // who was already told why they are not digging

    /// Who is swinging the pickaxe right now; the hunger math reads it from several threads.
    volatile HashSet<CharacterId> _digging = [];

    // Presentation only. The host requests these copies when it has audio; the simulation never uses their contents.
    internal volatile bool ObserveSound;
    internal volatile IReadOnlyDictionary<CharacterId, DigSound.Worker> SoundWorkers = new Dictionary<CharacterId, DigSound.Worker>();
    internal volatile IReadOnlyDictionary<int, Cave> SoundResidents = new Dictionary<int, Cave>();

    /// The digs that can be worked on now: ordered, and with the way to them open. Replaced as a whole.
    volatile Dig[] _ready = [];
    readonly Dictionary<CharacterId, string> _targets = []; // the piece each one was sent to
    readonly Dictionary<CharacterId, string> _workplace = []; // which one they are on, so they don't switch halfway

    /// Messages for the game's notice line.
    public readonly ConcurrentQueue<(string Text, bool Error)> Notices = new();

    const string Squat = "squat T";
    const float SecondsPerPlate = 20; // seconds, for someone untrained
    readonly Dictionary<CharacterId, (float Done, TaskBar Bar)> _repairs = [];

    /// Someone of the player's has got a pickaxe.
    public volatile bool HasDigger;

    /// Copy for the screen, replaced as a whole at every change.
    public volatile Dig[] Visible = [];

    /// The generated caves, also replaced as a whole.
    public volatile Cave[] Caves = [];

    /// The map squares where it is already settled whether there is a cave.
    public volatile HashSet<int> Cells = [];

    public void Register(ChooserRegistry chooser) => chooser.Jobs(DigTask, this);

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        (_pace, _hunger, _wear) = (settings.Speed, settings.Hunger, settings.Wear);
        bool changed = false;
        foreach (var command in commands)
            switch (command)
            {
                case PlanDig m when !_digs.Exists(o => o.Id == m.Dig.Id): _digs.Add(m.Dig); break;
                case SeedCell s when !Cells.Contains(s.Cell):
                    Cells = [.. Cells, s.Cell];
                    if (s.Cave is not { } fresh || Occupied(world, fresh)) break;
                    Caves = [.. Caves, fresh];
                    world.Defer(new SetTerrainPatch(s.Trench!.WithId(mod + "/" + s.Trench.Id)) { Tick = world.Tick + 1 });
                    break;
                case CancelDig c: _digs.RemoveAll(o => o.Id == c.Id); break;
                case GiveUpDig e when _digs.Find(o => o.Id == e.Id) is { } dig:
                    (dig.People, dig.Pace) = (0, 0);
                    if (dig.Started) dig.GiveUp();
                    else _digs.Remove(dig);
                    changed = true;
                    break;
                case OrderDig e:
                    changed = true;
                    Order(e.Target);
                    _warned.ExceptWith(e.Who);
                    foreach (var id in e.Who)
                        if (world.Characters.TryResolveNext(id, out int slot) && world.Characters.Cold(slot) is { IsPlayer: true } cold)
                        {
                            if (!cold.Jobs.Exists(j => j.Type == DigTask)) cold.Jobs.Add(PermaJob.Untargeted(DigTask));
                            cold.Orders |= CharacterOrders.Jobs;
                            _noPath.Remove(id);
                            _workplace.Remove(id);
                            if (e.Target is { } target) _targets[id] = target;
                            else _targets.Remove(id);
                            if (!HasPickaxe(cold)) Warn(cold, id, "has no pickaxe to dig with");
                            else if (Starving(cold)) Warn(cold, id, "is too hungry to dig");
                            DecisionSystem.Request(world, slot);
                        }
                    break;
                default: continue;
            }
        if (!changed && Visible.Length == _digs.Count) return;
        Visible = [.. _digs];
        UpdateReady();
    }

    bool IsOpen(Vector2 p, Dig except) => _digs.Exists(o => o != except && o.IsOpenAt(p));

    /// The piece still to be dug that this one depends on.
    Dig? Previous(Dig o) => _digs.Find(n => n != o && !n.Finished && n.Covers(o.Plan.Access, 0));

    /// Orders the piece and the way to it, or everything.
    void Order(string? target)
    {
        if (target is null) _digs.ForEach(o => o.Ordered = true);
        var o = target is null ? null : _digs.Find(o => o.Id == target);
        for (int n = 0; o is not null && n < 50; n++)
        {
            o.Ordered = true;
            o = o.Plan.Link == 0 || IsOpen(o.Plan.Access, o) ? null : Previous(o);
        }
    }

    /// Redoes what is inherited from neighbors and the list of what can already be dug.
    void UpdateReady()
    {
        foreach (var o in _digs)
            if (!o.Finished) o.Inherit([.. _digs.Where(v => v != o && v.Started && !v.Downward && !v.IsRamp && MathF.Abs(v.Floor - o.Floor) < 1)]);
        _ready = [.. _digs.Where(o => o.Ordered && !o.Finished && (o.Plan.Link == 0 || o.Started || Reachable(o)))];
    }

    /// Has the neighbor opened this piece's door, all of its width? Otherwise the diggers would have nowhere to stand.
    bool Reachable(Dig o)
    {
        if (!IsOpen(o.Plan.Access, o)) return false;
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
    bool Seal(World world, Cave c)
    {
        if (Occupied(world, c, 200)) return false;
        if (world.SystemOf<Meitou.Simulation.Population.PopulationSystem>() is { } population)
            foreach (var g in c.Groups)
                if (world.Platoons.FindByTag(mod, g.Tag) is { } p) population.DespawnPlatoon(world, p.Id);
        foreach (var b in world.Buildings.All.Where(b => b.TownBuilt && c.InPlan(b.Position.X, b.Position.Z)).ToList()) world.Buildings.Remove(b);
        Caves = [.. Caves.Where(o => o != c)];
        world.Defer(new RemoveTerrainPatch(mod + "/" + c.Id) { Tick = world.Tick + 1 });
        int square = Scatterer.SquareOf(c.Mouth);
        if (Cells.Contains(square) && (_redone[square] = _redone.GetValueOrDefault(square) + 1) <= 4)
        {
            Redo = [.. Redo, square];
            Cells = [.. Cells.Where(q => q != square)];
        }
        return true;
    }

    readonly Dictionary<int, int> _redone = [];

    /// Squares that lost their cave to a rock: there the next one does not depend on luck.
    public volatile HashSet<int> Redo = [];

    /// Has the player built on, or is standing on, the place where the cave would open?
    bool Occupied(World world, Cave c, float clearance = 150)
    {
        bool Near(Vector3 p) => Vector2.Distance(new(p.X, p.Z), new(c.Origin.X, c.Origin.Z)) < c.Reach + clearance;
        bool IsPlayers(Meitou.Simulation.Construction.BuildSite b) => !b.TownBuilt || !Array.Exists(Caves, o => o == c); // the residents' furniture does not count
        if (world.Buildings.All.Any(b => IsPlayers(b) && Near(b.Position)) || Caves.Any(o => o != c && Vector3.Distance(o.Origin, c.Origin) < o.Reach + c.Reach + 100)) return true;
        for (int s = 0; s < world.Characters.HighWater; s++)
            if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { IsPlayer: true } && Near(world.Characters.Next[s].Position)) return true;
        return false;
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
            Notices.Enqueue(($"{cold.Name} {blocker}", true));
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
                if (end.Length > 0 && end != "has no worn pickaxe") Notices.Enqueue(($"{cold.Name} {end}", true));
                else if (end.Length > 0) Notices.Enqueue(($"{cold.Name} repaired the pickaxe", false));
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
                    Notices.Enqueue(($"{cold.Name} repaired the pickaxe", false));
                    continue;
                }
            }
            var fresh = new TaskBar($"Repairing pickaxe {now * 100:0}%", now);
            cold.ModTaskBar = fresh;
            _repairs[id] = (now, fresh);
        }
    }

    static bool HasPickaxe(CharacterCold cold) => Pickaxe.CarriedBy(cold) is not null;

    /// Below 1 the game already counts it as real hunger: nobody digs like that.
    static bool Starving(CharacterCold cold) => cold.Medical is { Hunger: < 1 };

    float _pace = 1, _hunger = 1, _wear = 1; // from the settings, copied in the serial step

    /// Digging makes people much hungrier; the character panel shows the same math.
    public float Rate(World world, in NeedRateAsk ask) => ask.Kind == NeedKind.Hunger && _digging.Contains(ask.Character) ? ask.Rate * _hunger : ask.Rate;

    void Warn(CharacterCold cold, CharacterId id, string why)
    {
        if (_warned.Add(id)) Notices.Enqueue(($"{cold.Name} {why}", true));
    }

    bool HasWork => _ready.Length > 0;

    /// Where this person works now: the piece they were sent to, or the missing way to it; otherwise the closest open one with fewer people.
    Dig Choose(CharacterId id, Vector3 from, Dictionary<Dig, List<int>> teams)
    {
        if (_targets.TryGetValue(id, out string? target))
        {
            var o = _digs.Find(o => o.Id == target && !o.Finished);
            if (o is null) _targets.Remove(id);
            for (int n = 0; o is not null && n < 50; n++, o = Previous(o))
                if (_ready.Contains(o)) return o;
        }
        var chosen = (_workplace.TryGetValue(id, out string? spot) ? Array.Find(_ready, o => o.Id == spot) : null)
            ?? _ready.MinBy(o => Vector2.Distance(Entrance(o), new(from.X, from.Z)) + 150 * (teams.TryGetValue(o, out var e) ? e.Count : 0))!;
        _workplace[id] = chosen.Id;
        return chosen;
    }

    static Vector2 Entrance(Dig o) => o.Station(o.BiteFor(0)!, 0);

    public DecisionCheck CanRun(World world, int slot, int k)
    {
        var cold = world.Characters.Cold(slot)!;
        if (!HasWork) return DecisionCheck.No("nothing is marked to dig");
        if (_repairs.ContainsKey(world.Characters.IdOf(slot))) return DecisionCheck.No("repairing the pickaxe");
        if (!HasPickaxe(cold)) return DecisionCheck.No("needs a pickaxe");
        if (_noPath.TryGetValue(world.Characters.IdOf(slot), out long to) && world.Tick < to) return DecisionCheck.No("can't reach the dig");
        if (Starving(cold)) return DecisionCheck.No("too hungry to dig");
        return cold.Running is { Row: DigTask } ? DecisionCheck.Runs : DecisionCheck.Run;
    }

    public void Start(World world, int slot, int k) => Halt(world, slot, k); // Step chooses where to walk

    static void Halt(World world, int slot, int k) =>
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, DigTask, TaskSource.Job) { Job = k });

    public void Stop(World world, int slot, int k) => TaskStart.End(world, slot, TaskEnd.Stopped);

    static void Walk(World world, int slot, int k, Vector2 to) =>
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, DigTask, TaskSource.Job) { Job = k, Goal = to, Mode = SpeedMode.Run });

    public void SlowWorld(World world)
    {
        bool withSound = ObserveSound;
        Data ??= world.SystemOf<Meitou.Simulation.Population.PopulationSystem>()?._data;
        foreach (var c in Caves)
            if (!c.Accessible)
            {
                if (c.Populated) Residents.Update(world, c, mod);
                if (c.Passage.Check(world, c) is { } passes) c.Accessible = passes || !Seal(world, c);
            }
            else if (!c.Populated) c.Populated = Residents.Settle(world, c, mod);
            else
            {
                Residents.Update(world, c, mod);
                if (Data is not null) CaveLife.Update(world, c, Data, mod, settings.Retake, (text, error) => Notices.Enqueue((text, error)));
            }
        DoRepairs(world);

        var characters = world.Characters;
        var teams = new Dictionary<Dig, List<int>>();
        for (int s = 0; s < characters.HighWater; s++)
        {
            if (!characters.Next[s].Alive || characters.Cold(s) is not { } cold) continue;
            if (cold.IsPlayer && world.Tick % 32 == 0 && HasPickaxe(cold)) HasDigger = true; // on the way, fixes the ones from old saves
            bool works = HasWork && cold.Running is { Row: DigTask } && cold.Jobs.Exists(j => j.Type == DigTask) && HasPickaxe(cold) && !_repairs.ContainsKey(characters.IdOf(s));
            if (works && Starving(cold))
            {
                Warn(cold, characters.IdOf(s), "is too hungry to keep digging");
                works = false;
            }
            if (!works)
            {
                PutDown(cold, characters.IdOf(s));
                if (cold.Running is { Row: DigTask }) TaskStart.End(world, s, TaskEnd.Stopped);
                continue;
            }
            var dig = Choose(characters.IdOf(s), characters.Next[s].Position, teams);
            if (!teams.TryGetValue(dig, out var team)) teams[dig] = team = [];
            team.Add(s);
        }

        var digging = new HashSet<CharacterId>();
        Dictionary<CharacterId, DigSound.Worker>? workers = withSound ? new() : null;
        foreach (var dig in _digs.ToArray())
        {
            if (!teams.TryGetValue(dig, out var team))
            {
                (dig.People, dig.Pace) = (0, 0);
                continue;
            }
            TerrainPatch? terrain = null;
            int people = 0;
            float total = 0;
            for (int i = 0; i < team.Count; i++)
            {
                if (dig.BiteFor(i) is not { } bite) break;
                float m3 = Step(world, dig, team[i], Station(world, dig, bite, i));
                if (m3 <= 0) continue;
                people++;
                total += m3;
                var id = characters.IdOf(team[i]);
                digging.Add(id);
                if (workers is not null)
                {
                    var feet = characters.Next[team[i]].Position;
                    var face = dig.Plan.ToMap(bite.Center);
                    var toward = new Vector2(face.X - feet.X, face.Y - feet.Z);
                    // Place the impact near the face, on the side the pickaxe swings from.
                    var offset = toward * MathF.Min(0.4f, 12 / MathF.Max(toward.Length(), 1));
                    workers[id] = new(dig.Id, feet + new Vector3(offset.X, 12, offset.Y));
                }
                terrain = dig.Strike(bite, m3) ?? terrain;
            }
            (dig.People, dig.Pace) = (people, total / world.Settings.TickSeconds);
            if (terrain is not null) UpdateReady();
            if (dig.Finished) Notices.Enqueue(($"{dig.Name} finished", false));
            if (terrain is not null) world.Defer(new SetTerrainPatch(terrain.WithId(mod + "/" + terrain.Id)) { Tick = world.Tick + 1 });
        }
        if (!digging.SetEquals(_digging)) _digging = digging;
        if (workers is not null)
        {
            SoundWorkers = workers;
            if (world.Tick % 16 == 0)
            {
                var residents = new Dictionary<int, Cave>();
                foreach (var cave in Caves)
                    foreach (var group in cave.Groups)
                        if (group.Squad >= 0) residents[group.Squad] = cave;
                SoundResidents = residents;
            }
        }
    }

    /// The station closest to the rock that can be stood on: the navigation mesh reads only one terrain point in two (36), and its edge can be well before the wall.
    Vector2 Station(World world, Dig dig, Bite m, int index)
    {
        foreach (float behind in (ReadOnlySpan<float>)[0, 9, 18, 27, 36, 45, -9, -18])
            for (float side = 1; side >= 0; side -= 0.5f)
            {
                var p = dig.Station(m, index, behind, side);
                if (world.Walkability.IsWalkable(p.X, p.Y, HeightAt(dig, p) ?? dig.Floor)) return p;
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
                        && world.Walkability.IsWalkable(p.X, p.Y, HeightAt(dig, p) ?? ground(p.X, p.Y))) best = p;
                }
            if (best is { } rim) return rim;
        }
        return dig.Station(m, index);
    }

    /// The ground as it is now: in the passage between two pieces, it was the neighbor that lowered it.
    float? HeightAt(Dig dig, Vector2 p) => !dig.IsOpenAt(p) && _digs.Find(o => o.IsOpenAt(p)) is { } other ? other.HeightAt(p) : dig.HeightAt(p);

    /// One worker in one tick: walks to the station or digs. Returns the m³ taken out.
    float Step(World world, Dig dig, int slot, Vector2 station)
    {
        ref var n = ref world.Characters.Next[slot];
        var cold = world.Characters.Cold(slot)!;
        var id = world.Characters.IdOf(slot);
        int k = cold.Jobs.FindIndex(j => j.Type == DigTask);
        bool walking = n.Task == (byte)CharacterTask.GoTo;

        if (Vector2.Distance(new(n.Position.X, n.Position.Z), station) > Near)
        {
            if (walking)
            {
                PutDown(cold, id);
                return 0;
            }
            // Navigation is rebuilt a little after each bite; before that the path would go around over the top.
            if (HeightAt(dig, station) is { } height && !world.Walkability.IsWalkable(station.X, station.Y, height))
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
                if ((_failures[id] = _failures.GetValueOrDefault(id) + 1) >= 4) Warn(cold, id, "can't reach the dig");
                cold.WalkEnd = WalkEnd.None;
                TaskStart.End(world, slot, TaskEnd.Stopped);
                return 0;
            }
            Walk(world, slot, k, station);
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
        if (Pickaxe.WearDown(cold, m3 * _wear * (1 - 0.5f * Level(StatsEnumerated.Labouring))) is { } warning) Notices.Enqueue(($"{cold.Name} {warning}", true));
        return m3;
    }

    void PutDown(CharacterCold cold, CharacterId id)
    {
        if (!_bars.Remove(id, out var bar)) return;
        cold.RemoveBoneMesh(InHand);
        if (cold.ModTaskBar == bar) cold.ModTaskBar = null;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_digs.Count);
        h.Add(Caves.Length);
        foreach (var o in _digs)
        {
            h.Add(o.Done);
            h.Add((o.Finished ? 1 : 0) + (o.Ordered ? 2 : 0));
        }
    }

    public void Write(Stream s)
    {
        var w = new BinaryWriter(s);
        w.Write(Format);
        w.Write(_digs.Count);
        foreach (var o in _digs) o.Save(w);
        w.Write(Caves.Length);
        foreach (var c in Caves) c.Save(w);
        w.Write(Cells.Count);
        foreach (int c in Cells.Order()) w.Write(c);
        w.Flush();
    }

    public void Read(Stream s)
    {
        var r = new BinaryReader(s);
        int version = r.ReadInt32();
        if (version is not (>= 1 and <= Format))
        {
            Notices.Enqueue(("This save was made with a newer Excavation. Update the mod before you save, or its digs are lost", true));
            return;
        }
        for (int n = r.ReadInt32(); n > 0; n--) _digs.Add(Dig.Read(r, version));
        if (version >= 2) Caves = [.. Enumerable.Range(0, r.ReadInt32()).Select(_ => Cave.Read(r, version))];
        if (version >= 3) Cells = [.. Enumerable.Range(0, r.ReadInt32()).Select(_ => r.ReadInt32())];
        Visible = [.. _digs];
        UpdateReady();
    }
}
