using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Ogre;
using Meitou.Modding;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Excavation;

/// A rock of iron or copper at the dead end of a cave, with a fixed amount of ore. The game mines it like any rock of the map: it only asks where the rocks are,
/// and the answer gets ours added. Once the ore is out and taken, the rock is gone for good.
/// Seen: the player factions that have been in there and know what is left.
sealed record OreRock(string Cave, Vector3 At, float Turn, int Left, int[] Seen, OreKind Kind = OreKind.Iron)
{
    static readonly ConditionalWeakTable<OreRock, string> SiteCache = new();
    public string Site => SiteCache.GetValue(this, static r => ProductionSystem.NaturalId(Ore.RecordOf(r.Kind), r.At));
}

enum OreKind : byte { Iron, Copper }

/// Who knows of the ore: a squad of theirs by record, the place where they heard it (empty for none), and the game hour from which they can be there.
readonly record struct Told(string Squad, string Place, double From);

sealed record OreRocks(OreRock[] Rocks);

/// Who lived with the ore and got away alive carries the news to the closest place of their faction. Once there, that faction comes back for it until it
/// runs out. Whoever stops the messenger on the way keeps the secret.
sealed partial class Ore : ISnapshotSource, IStateHashed, IModSaveData, IKept, IProductionHold
{
    const float Scale = 0.7f, Room = 45, Away = 900; // Away: from the mouth, far enough to have escaped
    const string Fled = "fled/";

    const float Arrived = 900, Farthest = 90000, Walk = 2700; // Walk: how far a squad gets in a game hour, at the pace the game moves them off screen
    const double Journey = 72, Meeting = 24; // hours: the longest trip, and how long those without a place on the map take to meet their own
    const string Nowhere = "?";

    /// How a kind is drawn and mined.
    sealed class Look
    {
        public required string Record, Mesh, Material;
        public required MachineData Machine;
        public string File = "";
        public RockShape? Shape;
    }

    static readonly Look?[] _looks = new Look?[2];
    static Func<string?> _install = null!;
    static string _mod = "";
    static volatile ResourceNode[] _nodes = [];

    readonly SortedDictionary<string, OreRock> _rocks = new(StringComparer.Ordinal); // one per cave that got one, also after it ran out
    readonly ConcurrentDictionary<string, string> _sites = new(StringComparer.Ordinal); // site of the rock -> cave
    const double HoursAPiece = 2; // what those who hold a cave take out themselves
    static long _simulated; // when this process last ran the world itself

    readonly SortedDictionary<string, SortedDictionary<string, Told>> _knowing = new(StringComparer.Ordinal); // cave -> faction by record id
    readonly SortedDictionary<string, double> _worked = new(StringComparer.Ordinal); // cave -> game hour up to which its holders have mined
    readonly SortedDictionary<string, Messenger> _fleeing = new(StringComparer.Ordinal); // by the tag of the group
    readonly SortedSet<string> _witnesses = new(StringComparer.Ordinal); // tags of the groups that have been in there with the ore
    OreRocks? _published;
    Cave[]? _caves; // the ones already looked at; the list is replaced when one opens or closes

    /// Place: where they are headed, empty while they are still near the cave, "?" when their faction has none. Until: when the trip ends anyway.
    readonly record struct Messenger(string Cave, string Place, double Until);

    internal static string RecordOf(OreKind kind) => _looks[(int)kind]?.Record ?? "";

    internal static string NameOf(OreKind kind) => kind == OreKind.Copper ? "copper" : "iron";

    /// What the rock of a cave is made of; iron while the game has no copper rock.
    internal string NameIn(string cave) => NameOf(_rocks.TryGetValue(cave, out var rock) ? rock.Kind : OreKind.Iron);

    static OreKind KindIn(Cave c) => _looks[(int)OreKind.Copper] is not null && (uint)c.Seed / 168 % 3 == 0 ? OreKind.Copper : OreKind.Iron;

    /// How much ore a cave starts with. About one in three has none.
    internal static int AmountIn(Cave c) => c.Kind == CaveKind.Town || (uint)c.Seed / 7 % 3 == 0 ? 0 : 150 + (int)((uint)c.Seed / 21 % 8) * 50;

    internal bool HasOre(string cave) => _rocks.TryGetValue(cave, out var rock) && rock.Left > 0;

    static readonly SortedDictionary<string, Told> Nobody = [];

    /// The factions that want this cave for its ore.
    internal IReadOnlyDictionary<string, Told> Coveting(string cave) => HasOre(cave) && _knowing.TryGetValue(cave, out var who) ? who : Nobody;

    internal void Learn(string cave, string faction, Told told)
    {
        if (faction.Length == 0 || !HasOre(cave)) return;
        if (!_knowing.TryGetValue(cave, out var who)) _knowing[cave] = who = new(StringComparer.Ordinal);
        who.TryAdd(faction, told); // the first news counts
    }

    /// A player's faction has been in there.
    internal void See(string cave, int faction)
    {
        if (_rocks.TryGetValue(cave, out var rock) && !rock.Seen.Contains(faction))
        {
            _rocks[cave] = rock with { Seen = [.. rock.Seen, faction] };
            _published = null;
        }
    }

    /// The veins in these digs and caves are known to that faction from now on.
    internal void Show(IReadOnlyCollection<Dig> digs, IReadOnlyCollection<Cave> caves, int faction)
    {
        foreach (var rock in _rocks.Values.ToArray())
            if (caves.Any(c => c.Id == rock.Cave) || digs.Any(d => d.IsOpenAt(new(rock.At.X, rock.At.Z)))) See(rock.Cave, faction);
    }

    /// Whoever holds the cave takes the ore out little by little: a fight nobody else joins ends too.
    internal void Mine(World world, string cave, bool held)
    {
        if (!held || !HasOre(cave))
        {
            _worked.Remove(cave);
            return;
        }
        if (!_worked.TryGetValue(cave, out double since)) _worked[cave] = since = world.GameHours;
        int pieces = (int)((world.GameHours - since) / HoursAPiece);
        if (pieces <= 0) return;
        _worked[cave] = since + pieces * HoursAPiece;
        int left = _rocks[cave].Left - pieces;
        _rocks[cave] = _rocks[cave] with { Left = left > 0 ? left : -1 };
        _published = null;
    }

    internal bool IsSeen(string cave, int faction) => _rocks.TryGetValue(cave, out var rock) && rock.Seen.Contains(faction);

    internal void Witness(string tag) => _witnesses.Add(tag);

    internal bool Witnessed(string tag) => _witnesses.Contains(tag);

    /// A group leaves the cave: if it saw the ore, whoever gets away tells the others.
    internal void Leave(Cave c, Group g, Platoon p, string mod)
    {
        if (!_witnesses.Remove(g.Tag) || !HasOre(c.Id)) return;
        string tag = Fled + g.Tag;
        p.ModTags[mod] = tag;
        _fleeing[tag] = new(c.Id, "", 0);
    }

    /// Moves the messengers of a cave on their way. Off: called with the faction and the spot when one gets away from the cave.
    internal void Follow(World world, Cave c, PopulationData data, string mod, Action<int, Vector2> off)
    {
        _witnesses.RemoveWhere(tag => tag.StartsWith(c.Id + "/", StringComparison.Ordinal) && (!HasOre(c.Id) || !c.Groups.Exists(g => g.Tag == tag)));
        Follow(world, c.Id, c.Mouth, data, mod, off);
    }

    void Follow(World world, string where, Vector2 mouth, PopulationData data, string mod, Action<int, Vector2> off)
    {
        double now = world.GameHours;
        foreach (var (tag, run) in _fleeing.Where(f => f.Value.Cave == where).ToArray())
        {
            var p = world.Platoons.FindByTag(mod, tag);
            if (p is null || p.Dead || !HasOre(where) || !IsAlive(world, p, mouth, out var at))
            {
                End(world, tag, p, mod);
                continue;
            }
            if (run.Place.Length > 0 && now >= run.Until)
            {
                if (run.Place == Nowhere && at is not null) Learn(where, data.FactionId(p.Faction) ?? "", new(p.TemplateId, "", now));
                if (run.Place != Nowhere || at is not null) End(world, tag, p, mod);
                continue;
            }
            if (at is not { } here) continue; // down, carried or locked up: later, if ever
            var site = run.Place.Length == 0 ? null : data.Sites.FirstOrDefault(s => s.InstanceId == run.Place && data.FactionOfSite(s.Index) == p.Faction);
            if (site is null && run.Place != Nowhere)
            {
                bool first = run.Place.Length == 0;
                if (first && p.State == PlatoonState.Loaded && Vector2.Distance(here, mouth) <= Away) continue;
                site = data.Sites.Where(s => data.FactionOfSite(s.Index) == p.Faction && Vector2.Distance(OnMap(s.Position), here) < Farthest)
                    .MinBy(s => (Vector2.DistanceSquared(OnMap(s.Position), here), s.Index));
                PopulationSystem.HoldPlatoon(world, p.Id, mod, true);
                PopulationSystem.SendPlatoon(world, p.Id, mod, site is null ? null : OnMap(site.Position));
                _fleeing[tag] = new(where, site?.InstanceId ?? Nowhere, first ? now + (site is null ? Meeting : Journey) : run.Until);
                if (first) off(p.Faction, here);
            }
            if (site is null) continue;
            var goal = OnMap(site.Position);
            if (Vector2.Distance(here, goal) < Arrived)
            {
                Learn(where, data.FactionId(p.Faction) ?? "", new(p.TemplateId, site.InstanceId, now + Vector2.Distance(goal, mouth) / Walk));
                End(world, tag, p, mod);
            }
            else if (p.State == PlatoonState.Loaded) SendHome(world, p, goal);
        }
    }

    /// Back to a life of their own.
    void End(World world, string tag, Platoon? p, string mod)
    {
        _fleeing.Remove(tag);
        if (p is null) return;
        p.ModTags.Remove(mod);
        CaveLife.ReleasePlatoon(world, p, mod);
    }

    static void SendHome(World world, Platoon p, Vector2 goal)
    {
        if (world.Squads.Find(p.SquadId) is not { } squad) return;
        Vector3 to = new(goal.X, world.Walkability.GroundHeight(goal.X, goal.Y), goal.Y);
        foreach (var id in squad.Members)
        {
            if (!world.Characters.TryResolveNext(id, out int s) || !Rumours.Talks(world.Characters, s) || world.Characters.Cold(s) is not { } cold) continue;
            if (cold.Running?.Row == TaskType.MoveCusOrdered && cold.OrderQueue.Front?.Point is { } old && Vector3.DistanceSquared(old, to) < 60 * 60) continue;
            world.GiveOrder(id, TaskType.MoveCusOrdered, point: to);
        }
    }

    static Vector2 OnMap(Vector3 p) => new(p.X, p.Z);

    /// False when nobody is left to tell. At: where the one farthest from the cave is who can walk, null while none can.
    static bool IsAlive(World world, Platoon p, Vector2 mouth, out Vector2? at)
    {
        at = null;
        if (p.State != PlatoonState.Loaded)
        {
            if (p.State == PlatoonState.Unloaded) at = p.Position;
            return true;
        }
        bool alive = false;
        foreach (var id in world.Squads.Find(p.SquadId)?.Members ?? [])
        {
            if (!world.Characters.TryResolveNext(id, out int s) || !world.Characters.Next[s].Alive || world.Characters.Cold(s) is not { IsPlayer: false, Medical: not { Dead: true } } cold) continue;
            alive = true;
            if (cold.InSomething != Meitou.Simulation.Locks.HeldState.None || !cold.CarriedBy.IsNone || cold.Medical is { Incapacitated: true }) continue;
            var spot = OnMap(world.Characters.Next[s].Position);
            if (at is not { } best || Vector2.DistanceSquared(spot, mouth) > Vector2.DistanceSquared(best, mouth)) at = spot;
        }
        return alive;
    }


    static readonly Dictionary<string, int> Kinds = new() { ["Iron Resource"] = (int)OreKind.Iron, ["Copper Resource"] = (int)OreKind.Copper, ["Small Copper Resource"] = (int)OreKind.Copper };

    public static void Install(ModContext c)
    {
        var data = c.Data!;
        foreach (var mesh in data.OfType(FcsRecordType.FoliageMesh))
        {
            if (mesh.GetReferences("building type") is not [var first, ..] || data.Find(first.TargetStringId) is not { } building
                || Kinds.GetValueOrDefault(building.Name, -1) is not (>= 0 and var kind) || _looks[kind] is not null || MachineData.From(data, building) is not { } machine) continue;
            _looks[kind] = new()
            {
                Record = building.StringId, Mesh = mesh.GetPath("mesh"), Machine = machine,
                Material = $"{CaveView.Prefix}{Path.GetFileName(mesh.GetPath("texture map").Replace('\\', '/'))}|{Path.GetFileName(mesh.GetPath("normal map").Replace('\\', '/'))}",
            };
        }
        foreach (var kind in Enum.GetValues<OreKind>()) c.Log($"Ore: {NameOf(kind)} {(_looks[(int)kind] is { } l ? $"{l.Record} drawn as {l.Mesh} with {l.Material}" : "not in the game data")}");
        if (_looks[0] is null) return;
        _mod = c.Id;
        c.AddSystem("ore", _ => new Ore(), SystemAnchor.AfterPart(StandardParts.Combat));
        c.RegisterSnapshotExtra("ore", Net.OreCodec);
        Hooks.Part(c, "FoliageResourceNodes.Near", () => Hooks.Patch(c, typeof(FoliageResourceNodes), nameof(FoliageResourceNodes.Near), postfix: new(typeof(Ore), nameof(AddOurs))));
        Hooks.Part(c, "ProductionSystem.ProduceStep", () => Hooks.Patch(c, typeof(ProductionSystem), "ProduceStep", prefix: new(typeof(Ore), nameof(Before)), postfix: new(typeof(Ore), nameof(After))));
        OreRock[]? drawnRocks = null;
        (string Key, ModMesh[] Meshes, OreKind Kind, Vector3 At)[] drawnMeshes = [];
        c.AddFrame(frame =>
        {
            if (frame.TitleOpen || frame.Snapshot.Extra<OreRocks>() is not { } ore) return;
            var rocks = ore.Rocks;
            // Where the world runs here, it already told: a frame may still show a rock that is gone.
            if (Environment.TickCount64 - Interlocked.Read(ref _simulated) > 2000) Show(rocks);
            if (!ReferenceEquals(rocks, drawnRocks))
            {
                bool complete = true;
                var list = new List<(string Key, ModMesh[] Meshes, OreKind Kind, Vector3 At)>(rocks.Length);
                for (int i = 0; i < rocks.Length; i++)
                {
                    var rock = rocks[i];
                    if (rock.Left == 0 || _looks[(int)rock.Kind] is not { } look) continue;
                    if (look.File.Length == 0 && _install() is { } folder && Directory.CreateDirectory(CaveView.Folder).Exists) // a loose mesh of the game comes out untextured: it is saved again with its texture
                        Mesh.Load(Path.Combine(folder, Local(look.Mesh))).Save(look.File = Path.Combine(CaveView.Folder, $"excavation-ore-{NameOf(rock.Kind)}.mesh"), look.Material);
                    if (look.File.Length > 0) list.Add(("ore-" + rock.Cave, [new ModMesh(look.File, Place(rock))], rock.Kind, rock.At));
                    else complete = false;
                }
                drawnMeshes = [.. list];
                drawnRocks = complete ? rocks : null;
            }
            if (drawnMeshes.Length == 0) return;
            var eye = frame.CameraEye;
            var target = frame.CameraTarget;
            for (int i = 0; i < drawnMeshes.Length; i++)
                if (Near(drawnMeshes[i].At, eye) || Near(drawnMeshes[i].At, target))
                    c.Meshes.Draw(drawnMeshes[i].Key, drawnMeshes[i].Meshes);
        });
        Func<string?> find = () => c.Terrain._host.Install?.DataDirectory; // not known yet while mods start
        _install = () => Hooks.Run("ore rocks", null, find);
    }

    // A cave is drawn while its mouth is within CaveView.SeeUpTo (+600 once its rock is loaded). A long cave can stretch thousands of units from
    // its mouth, so keep a wide margin before dropping its ore rock; far rocks only feed the frame's draw list.
    const float DrawReach = 10000;

    static bool Near(Vector3 at, Vector3 eye)
    {
        float dx = at.X - eye.X, dz = at.Z - eye.Z;
        return dx * dx + dz * dz < DrawReach * DrawReach;
    }

    static string Local(string path) => path.Replace('\\', '/').Replace("./data/", "");

    static Matrix4x4 Place(OreRock rock) => Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateRotationY(rock.Turn) * Matrix4x4.CreateTranslation(rock.At);

    static OreRock[]? _shown;

    static void Show(OreRock[] rocks)
    {
        if (ReferenceEquals(rocks, _shown)) return;
        _shown = rocks;
        if (_install() is { } folder)
            foreach (var look in _looks)
                if (look is { Shape: null }) look.Shape = RockShape.Of(OgreMeshReader.ReadFile(Path.Combine(folder, Local(look.Mesh))));
        _nodes = [.. rocks.Where(r => r.Left != 0 && _looks[(int)r.Kind] is not null).Select(r =>
        {
            var place = Place(r);
            var look = _looks[(int)r.Kind]!;
            var (centre, radius) = look.Shape is { } s ? (Vector3.Transform((s.Min + s.Max) / 2, place), MathF.Max(25, (s.Max - s.Min).Length() / 2 * Scale)) : (r.At, 25);
            return new ResourceNode(r.At, look.Machine.Resource, radius, look.Record, centre, look.Shape, place) { Function = look.Machine.Function, Operable = look.Machine.Operable };
        })];
    }

    static void AddOurs(int resource, float x, float z, float range, ref IReadOnlyList<ResourceNode> __result)
    {
        var ours = Array.FindAll(_nodes, n => (resource == 0 || n.Resource == resource) && Vector2.DistanceSquared(new(n.Position.X, n.Position.Z), new(x, z)) <= range * range);
        if (ours.Length > 0) __result = [.. __result, .. ours];
    }

    static void Before(Machine m, out int __state) => __state = m.Output?.Count ?? 0;

    static void After(World world, Machine m, int __state)
    {
        if (m.Output is not { } o || o.Count <= __state || world.SystemOf<Ore>() is not { } ore || !ore._sites.TryGetValue(m.Site, out var cave)) return;
        int left = ore._rocks[cave].Left - (o.Count - __state);
        ore._rocks[cave] = ore._rocks[cave] with { Left = left > 0 ? left : -1 };
        ore._published = null;
    }

    /// Left: ore in the rock; -1 none left but the last pieces not taken yet; 0 gone.
    public bool Holds(World world, in ProductionHoldAsk ask) => _sites.TryGetValue(ask.Site, out var cave) && _rocks[cave].Left <= 0;

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (Kept.Asleep) return;
        if (world.SystemOf<DigWork>() is not { } work) return;
        Interlocked.Exchange(ref _simulated, Environment.TickCount64);
        if (!ReferenceEquals(work.Caves, _caves)) LookAtCaves(world, _caves = work.Caves);
        if (world.Tick % 30 == 7) LookForVeins(world, work);
        if (world.Tick % 40 == 13 && world.SystemOf<PopulationSystem>()?.Data is { } data) GuardVeins(world, work, data);
        bool anyDepleted = false;
        foreach (var rock in _rocks.Values)
        {
            if (rock.Left != 0) _sites.TryAdd(rock.Site, rock.Cave);
            if (rock.Left == -1) anyDepleted = true;
        }
        if (anyDepleted)
        {
            bool changed = false;
            foreach (var rock in _rocks.Values.ToArray())
            {
                if (rock.Left != -1 || world.Machines.Find(rock.Site) is { Output.Count: > 0 }) continue;
                _rocks[rock.Cave] = rock with { Left = 0 };
                _sites.TryRemove(rock.Site, out _);
                Forget(world, rock.Site);
                changed = true;
            }
            if (changed) _published = null;
        }
        // Publish can fill _published before Inputs runs; compare against what was shown rather than against _published nullness.
        Show((_published ??= new([.. _rocks.Values])).Rocks);
    }

    /// Every cave has its rock, or none, from the moment it is there.
    void LookAtCaves(World world, Cave[] caves)
    {
        var open = caves.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string gone in _rocks.Keys.Where(id => !IsVein(id) && !open.Contains(id)).ToArray()) Drop(world, gone);
        foreach (var cave in caves)
        {
            if (_rocks.ContainsKey(cave.Id) || AmountIn(cave) is not (> 0 and var amount)) continue;
            // A save from before the ore may already have something built there: that cave goes without.
            var at = cave.DeadEnd;
            if (world.Buildings.All.Any(b => Vector3.Distance(b.Position, at) < Room + (Halls.SizeOf(b.Record) is { } f ? MathF.Max(f.Bounds.Max.Length(), f.Bounds.Min.Length()) : 0))) amount = 0;
            var rock = new OreRock(cave.Id, at, (uint)cave.Seed % 628 / 100f, amount, [], KindIn(cave));
            _rocks[cave.Id] = rock;
            _published = null;
        }
    }

    /// A cave that closed takes its rock along, and everything known about it.
    void Drop(World world, string cave)
    {
        string site = _rocks[cave].Site;
        _rocks.Remove(cave);
        _sites.TryRemove(site, out _);
        _knowing.Remove(cave);
        _worked.Remove(cave);
        if (_raids.TryGetValue(cave, out var raid)) Disband(world, cave, raid);
        _raids.Remove(cave);
        foreach (string tag in _fleeing.Where(f => f.Value.Cave == cave).Select(f => f.Key).ToArray()) End(world, tag, world.Platoons.FindByTag(_mod, tag), _mod);
        _witnesses.RemoveWhere(tag => tag.StartsWith(cave + "/", StringComparison.Ordinal));
        _published = null;
        Show(Snapshot().Rocks);
        Forget(world, site);
    }

    /// Read by name: Meitou 0.47 made these dictionaries concurrent, and code compiled for one type does not find the field of the other.
    static readonly System.Reflection.FieldInfo?[] RockFields = [.. new[] { "_naturalSites", "_restoredRocks", "_naturalBounds", "_naturalYields" }
        .Select(name => AccessTools.Field(typeof(ProductionSystem), name))];

    /// The game remembers a rock for good: it has to be told that this one left, and drops its machine and orders by itself.
    static void Forget(World world, string site)
    {
        if (world.SystemOf<ProductionSystem>() is not { } production) return;
        foreach (var known in RockFields) (known?.GetValue(production) as System.Collections.IDictionary)?.Remove(site);
        production.SiteSourcesChanged();
    }

    OreRocks Snapshot() => _published is { } old && old.Rocks.SequenceEqual(_rocks.Values) ? old : _published = new([.. _rocks.Values]);

    public object Publish(World world) => Snapshot();

    public void Hash(ref StateHasher h)
    {
        foreach (var r in _rocks.Values) { h.Add(Rng.StableHash(r.Cave)); h.Add(r.Left); h.Add((int)r.Kind); }
        foreach (var (cave, who) in _knowing)
            foreach (var (faction, told) in who)
            {
                h.Add(Rng.StableHash(cave)); h.Add(Rng.StableHash(faction)); h.Add(Rng.StableHash(told.Squad)); h.Add(Rng.StableHash(told.Place)); h.Add((float)told.From);
            }
        foreach (var (cave, hour) in _worked) { h.Add(Rng.StableHash(cave)); h.Add((float)hour); }
        foreach (var (tag, run) in _fleeing) { h.Add(Rng.StableHash(tag)); h.Add(Rng.StableHash(run.Place)); h.Add((float)run.Until); }
        foreach (string tag in _witnesses) h.Add(Rng.StableHash(tag));
        foreach (var (vein, left) in _covered) { h.Add(Rng.StableHash(vein)); h.Add(left); }
        foreach (var (vein, raid) in _raids) { h.Add(Rng.StableHash(vein)); h.Add((float)raid.Next); h.Add((float)raid.Until); h.Add(raid.Count); }
        foreach (string room in _searched) h.Add(Rng.StableHash(room));
    }

    public Kept Kept { get; } = new("ore");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        var w = new BinaryWriter(s);
        w.Write(2);
        Net.WriteOre(w, new([.. _rocks.Values]));
        w.Write(_knowing.Count);
        foreach (var (cave, who) in _knowing)
        {
            w.Write(cave);
            w.Write(who.Count);
            foreach (var (faction, told) in who) { w.Write(faction); w.Write(told.Squad); w.Write(told.Place); w.Write(told.From); }
        }
        w.Write(_fleeing.Count);
        foreach (var (tag, run) in _fleeing) { w.Write(tag); w.Write(run.Cave); w.Write(run.Place); w.Write(run.Until); }
        w.Write(_witnesses.Count);
        foreach (string tag in _witnesses) w.Write(tag);
        w.Write(_worked.Count);
        foreach (var (cave, hour) in _worked) { w.Write(cave); w.Write(hour); }
        w.Write(_covered.Count);
        foreach (var (vein, left) in _covered) { w.Write(vein); w.Write(left); }
        w.Write(_raids.Count);
        foreach (var (vein, raid) in _raids) { w.Write(vein); w.Write(raid.Next); w.Write(raid.Until); w.Write(raid.Count); }
        w.Write(!_fromOldSave);
        w.Write(_searched.Count);
        foreach (string room in _searched) w.Write(room);
        w.Flush();
    }

    void Load(Stream s)
    {
        var r = new BinaryReader(s);
        int version = r.ReadInt32();
        if (version is not (1 or 2)) throw new InvalidDataException("Unknown ore save format.");
        bool old = version == 1; // only iron, and the news was there at once
        foreach (var rock in Net.ReadOre(r, old).Rocks) _rocks[rock.Cave] = rock;
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var who = _knowing[r.ReadString()] = new(StringComparer.Ordinal);
            for (int k = r.ReadInt32(); k > 0; k--) who.Add(r.ReadString(), old ? new(r.ReadString(), "", 0) : new(r.ReadString(), r.ReadString(), r.ReadDouble()));
        }
        for (int n = r.ReadInt32(); n > 0; n--) _fleeing.Add(r.ReadString(), old ? new(r.ReadString(), "", 0) : new(r.ReadString(), r.ReadString(), r.ReadDouble()));
        for (int n = r.ReadInt32(); n > 0; n--) _witnesses.Add(r.ReadString());
        for (int n = r.ReadInt32(); n > 0; n--) _worked.Add(r.ReadString(), r.ReadDouble());
        if (!old)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _covered.Add(r.ReadString(), r.ReadInt32());
            for (int n = r.ReadInt32(); n > 0; n--) _raids.Add(r.ReadString(), new(r.ReadDouble(), r.ReadDouble(), r.ReadInt32()));
            _fromOldSave = !r.ReadBoolean();
            for (int n = r.ReadInt32(); n > 0; n--) _searched.Add(r.ReadString());
        }
        (_published, _caves) = (null, null);
    }
}
