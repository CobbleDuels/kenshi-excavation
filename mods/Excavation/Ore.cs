using System.Collections.Concurrent;
using System.Numerics;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Ogre;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Excavation;

/// An iron rock at the dead end of a cave, with a fixed amount of ore. The game mines it like any rock of the map: it only asks where the rocks are,
/// and the answer gets ours added. Once the ore is out and taken, the rock is gone for good.
/// Seen: the player factions that have been in there and know what is left.
sealed record OreRock(string Cave, Vector3 At, float Turn, int Left, int[] Seen)
{
    public string Site => ProductionSystem.NaturalId(Ore.Record, At);
}

sealed record OreRocks(OreRock[] Rocks);

/// Who lived with the iron and got away alive knows about it, and that faction comes back for it until it runs out.
sealed class Ore : ISnapshotSource, IStateHashed, IModSaveData, IProductionHold
{
    const float Scale = 0.7f, Room = 45, Away = 900; // Away: from the mouth, far enough to have escaped
    const string Fled = "fled/";

    internal static string Record { get; private set; } = "";
    static string _mesh = "", _material = "", _look = "";
    static RockShape? _shape;
    static Func<string?> _install = null!;
    static MachineData? _machine;
    static volatile ResourceNode[] _nodes = [];

    readonly SortedDictionary<string, OreRock> _rocks = new(StringComparer.Ordinal); // one per cave that got one, also after it ran out
    readonly ConcurrentDictionary<string, string> _sites = new(StringComparer.Ordinal); // site of the rock -> cave
    const double HoursAPiece = 2; // what those who hold a cave take out themselves
    static long _simulated; // when this process last ran the world itself

    readonly SortedDictionary<string, SortedDictionary<string, string>> _knowing = new(StringComparer.Ordinal); // cave -> faction -> the squad that told, both by record id
    readonly SortedDictionary<string, double> _worked = new(StringComparer.Ordinal); // cave -> game hour up to which its holders have mined
    readonly SortedDictionary<string, string> _fleeing = new(StringComparer.Ordinal); // tag of the group -> cave
    readonly SortedSet<string> _witnesses = new(StringComparer.Ordinal); // tags of the groups that have been in there with the iron
    OreRocks? _published;

    /// How much iron a cave starts with. About one in three has none.
    internal static int AmountIn(Cave c) => c.Kind == CaveKind.Town || (uint)c.Seed / 7 % 3 == 0 ? 0 : 150 + (int)((uint)c.Seed / 21 % 8) * 50;

    internal bool HasIron(string cave) => _rocks.TryGetValue(cave, out var rock) && rock.Left > 0;

    static readonly SortedDictionary<string, string> Nobody = [];

    /// The factions that want this cave for its iron, and a squad of each.
    internal IReadOnlyDictionary<string, string> Coveting(string cave) => HasIron(cave) && _knowing.TryGetValue(cave, out var who) ? who : Nobody;

    internal void Learn(string cave, string faction, string squad)
    {
        if (faction.Length == 0 || !HasIron(cave)) return;
        if (!_knowing.TryGetValue(cave, out var who)) _knowing[cave] = who = new(StringComparer.Ordinal);
        who[faction] = squad;
    }

    /// A player's faction has been in there.
    internal void See(string cave, int faction)
    {
        if (_rocks.TryGetValue(cave, out var rock) && !rock.Seen.Contains(faction)) _rocks[cave] = rock with { Seen = [.. rock.Seen, faction] };
    }

    /// Whoever holds the cave takes the iron out little by little: a fight nobody else joins ends too.
    internal void Mine(World world, string cave, bool held)
    {
        if (!held || !HasIron(cave))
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
    }

    internal void Witness(string tag) => _witnesses.Add(tag);

    internal bool Witnessed(string tag) => _witnesses.Contains(tag);

    /// A group leaves the cave: if it saw the iron, whoever gets away tells the others.
    internal void Leave(Cave c, Group g, Platoon p, string mod)
    {
        if (!_witnesses.Remove(g.Tag) || !HasIron(c.Id)) return;
        string tag = Fled + g.Tag;
        p.ModTags[mod] = tag;
        _fleeing[tag] = c.Id;
    }

    /// The factions of the groups that got away since the last time. Forgets the groups that are no more.
    internal List<int> Escaped(World world, Cave c, PopulationData data, string mod)
    {
        var told = new List<int>();
        _witnesses.RemoveWhere(tag => tag.StartsWith(c.Id + "/", StringComparison.Ordinal) && (!HasIron(c.Id) || !c.Groups.Exists(g => g.Tag == tag)));
        foreach (var (tag, _) in _fleeing.Where(f => f.Value == c.Id).ToArray())
        {
            var p = world.Platoons.FindByTag(mod, tag);
            bool? free = p is null || p.Dead || !HasIron(c.Id) ? null : IsAway(world, c, p);
            if (free == false) continue;
            _fleeing.Remove(tag);
            p?.ModTags.Remove(mod);
            if (free is null || data.FactionId(p!.Faction) is not { } faction) continue;
            Learn(c.Id, faction, p.TemplateId);
            told.Add(p.Faction);
        }
        return told;
    }

    /// Null when nobody is left to tell.
    static bool? IsAway(World world, Cave c, Platoon p)
    {
        if (p.State == PlatoonState.Unloaded) return Vector2.Distance(p.Position, c.Mouth) > Away;
        if (p.State != PlatoonState.Loaded || world.Squads.Find(p.SquadId) is not { } squad) return false;
        bool alive = false;
        foreach (var id in squad.Members)
        {
            if (!world.Characters.TryResolveNext(id, out int s) || !world.Characters.Next[s].Alive || world.Characters.Cold(s) is not { Medical: not { Dead: true } } cold) continue;
            alive = true;
            if (cold.InSomething != Meitou.Simulation.Locks.HeldState.None || !cold.CarriedBy.IsNone || cold.Medical is { Incapacitated: true }) continue;
            var at = world.Characters.Next[s].Position;
            if (Vector2.Distance(new(at.X, at.Z), c.Mouth) > Away) return true;
        }
        return alive ? false : null;
    }

    internal IEnumerable<OreRock> Rocks => _rocks.Values;

    public static void Install(ModContext c)
    {
        var data = c.Data!;
        foreach (var mesh in data.OfType(FcsRecordType.FoliageMesh))
        {
            if (mesh.GetReferences("building type") is not [var first, ..] || data.Find(first.TargetStringId) is not { Name: "Iron Resource" } building) continue;
            (_material, _look) = ($"{CaveView.Prefix}{Path.GetFileName(mesh.GetPath("texture map").Replace('\\', '/'))}|{Path.GetFileName(mesh.GetPath("normal map").Replace('\\', '/'))}", "");
            (Record, _mesh, _machine) = (building.StringId, mesh.GetPath("mesh"), MachineData.From(data, building));
            break;
        }
        c.Log($"Ore: {Record} drawn as {_mesh} with {_material}");
        if (Record.Length == 0) return;
        c.AddSystem("ore", _ => new Ore(), SystemAnchor.AfterPart(StandardParts.Combat));
        c.RegisterSnapshotExtra("ore", Net.OreCodec);
        Hooks.Patch(c, typeof(FoliageResourceNodes), nameof(FoliageResourceNodes.Near), postfix: new(typeof(Ore), nameof(AddOurs)));
        Hooks.Patch(c, typeof(ProductionSystem), "ProduceStep", prefix: new(typeof(Ore), nameof(Before)), postfix: new(typeof(Ore), nameof(After)));
        c.AddFrame(frame =>
        {
            if (frame.TitleOpen || frame.Snapshot.Extra<OreRocks>() is not { } ore) return;
            // Where the world runs here, it already told: a frame may still show a rock that is gone.
            if (Environment.TickCount64 - Interlocked.Read(ref _simulated) > 2000) Show(ore.Rocks);
            if (_look.Length == 0 && _install() is { } folder && Directory.CreateDirectory(CaveView.Folder).Exists) // a loose mesh of the game comes out untextured: it is saved again with its texture
                Mesh.Load(Path.Combine(folder, Local(_mesh))).Save(_look = Path.Combine(CaveView.Folder, "excavation-ore.mesh"), _material);
            foreach (var rock in ore.Rocks.Where(r => r.Left != 0)) c.Meshes.Draw("ore-" + rock.Cave, [new ModMesh(_look, Place(rock))]);
        });
        _install = () => c.Terrain._host.Install?.DataDirectory; // not known yet while mods start
    }

    static string Local(string path) => path.Replace('\\', '/').Replace("./data/", "");

    static Matrix4x4 Place(OreRock rock) => Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateRotationY(rock.Turn) * Matrix4x4.CreateTranslation(rock.At);

    static OreRock[]? _shown;

    static void Show(OreRock[] rocks)
    {
        if (ReferenceEquals(rocks, _shown)) return;
        _shown = rocks;
        if (_shape is null && _install() is { } folder) _shape = RockShape.Of(OgreMeshReader.ReadFile(Path.Combine(folder, Local(_mesh))));
        _nodes = [.. rocks.Where(r => r.Left != 0).Select(r =>
        {
            var place = Place(r);
            var (centre, radius) = _shape is { } s ? (Vector3.Transform((s.Min + s.Max) / 2, place), MathF.Max(25, (s.Max - s.Min).Length() / 2 * Scale)) : (r.At, 25);
            return new ResourceNode(r.At, _machine!.Resource, radius, Record, centre, _shape, place) { Function = _machine.Function, Operable = _machine.Operable };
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
    }

    /// Left: ore in the rock; -1 none left but the last pieces not taken yet; 0 gone.
    public bool Holds(World world, in ProductionHoldAsk ask) => _sites.TryGetValue(ask.Site, out var cave) && _rocks[cave].Left <= 0;

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (world.SystemOf<DigWork>() is not { } work) return;
        Interlocked.Exchange(ref _simulated, Environment.TickCount64);
        foreach (string gone in _rocks.Keys.Where(id => !Array.Exists(work.Caves, c => c.Id == id)).ToArray()) Drop(world, gone);
        foreach (var cave in work.Caves)
        {
            if (_rocks.ContainsKey(cave.Id) || AmountIn(cave) is not (> 0 and var amount)) continue;
            // A save from before the iron may already have something built there: that cave goes without.
            var at = cave.DeadEnd;
            if (world.Buildings.All.Any(b => Vector3.Distance(b.Position, at) < Room + (Halls.SizeOf(b.Record) is { } f ? MathF.Max(f.Bounds.Max.Length(), f.Bounds.Min.Length()) : 0))) amount = 0;
            var rock = new OreRock(cave.Id, at, (uint)cave.Seed % 628 / 100f, amount, []);
            _rocks[cave.Id] = rock;
            _published = null;
        }
        foreach (var rock in _rocks.Values.ToArray())
        {
            if (rock.Left != 0) _sites.TryAdd(rock.Site, rock.Cave);
            if (rock.Left != -1 || world.Machines.Find(rock.Site) is { Output.Count: > 0 }) continue;
            _rocks[rock.Cave] = rock with { Left = 0 };
            _sites.TryRemove(rock.Site, out _);
            Show(Snapshot().Rocks);
            Forget(world, rock.Site);
        }
        Show(Snapshot().Rocks);
    }

    /// A cave that closed takes its rock along, and everything known about it.
    void Drop(World world, string cave)
    {
        string site = _rocks[cave].Site;
        _rocks.Remove(cave);
        _sites.TryRemove(site, out _);
        _knowing.Remove(cave);
        _worked.Remove(cave);
        foreach (string tag in _fleeing.Where(f => f.Value == cave).Select(f => f.Key).ToArray()) _fleeing.Remove(tag);
        _witnesses.RemoveWhere(tag => tag.StartsWith(cave + "/", StringComparison.Ordinal));
        _published = null;
        Show(Snapshot().Rocks);
        Forget(world, site);
    }

    /// The game remembers a rock for good: it has to be told that this one left, and drops its machine and orders by itself.
    static void Forget(World world, string site)
    {
        if (world.SystemOf<ProductionSystem>() is not { } production) return;
        production._naturalSites.Remove(site);
        production._restoredRocks.Remove(site);
        production._naturalBounds.Remove(site);
        production._naturalYields.Remove(site);
        production.SiteSourcesChanged();
    }

    OreRocks Snapshot() => _published is { } old && old.Rocks.SequenceEqual(_rocks.Values) ? old : _published = new([.. _rocks.Values]);

    public object Publish(World world) => Snapshot();

    public void Hash(ref StateHasher h)
    {
        foreach (var r in _rocks.Values) { h.Add(Rng.StableHash(r.Cave)); h.Add(r.Left); }
        foreach (var (cave, who) in _knowing)
            foreach (var (faction, squad) in who) { h.Add(Rng.StableHash(cave)); h.Add(Rng.StableHash(faction)); h.Add(Rng.StableHash(squad)); }
        foreach (var (cave, hour) in _worked) { h.Add(Rng.StableHash(cave)); h.Add((float)hour); }
        foreach (string tag in _fleeing.Keys) h.Add(Rng.StableHash(tag));
        foreach (string tag in _witnesses) h.Add(Rng.StableHash(tag));
    }

    public void Write(Stream s)
    {
        var w = new BinaryWriter(s);
        w.Write(1);
        Net.WriteOre(w, new([.. _rocks.Values]));
        w.Write(_knowing.Count);
        foreach (var (cave, who) in _knowing)
        {
            w.Write(cave);
            w.Write(who.Count);
            foreach (var (faction, squad) in who) { w.Write(faction); w.Write(squad); }
        }
        w.Write(_fleeing.Count);
        foreach (var (tag, cave) in _fleeing) { w.Write(tag); w.Write(cave); }
        w.Write(_witnesses.Count);
        foreach (string tag in _witnesses) w.Write(tag);
        w.Write(_worked.Count);
        foreach (var (cave, hour) in _worked) { w.Write(cave); w.Write(hour); }
        w.Flush();
    }

    public void Read(Stream s)
    {
        var r = new BinaryReader(s);
        if (r.ReadInt32() != 1) return;
        foreach (var rock in Net.ReadOre(r).Rocks) _rocks[rock.Cave] = rock;
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var who = _knowing[r.ReadString()] = new(StringComparer.Ordinal);
            for (int k = r.ReadInt32(); k > 0; k--) who.Add(r.ReadString(), r.ReadString());
        }
        for (int n = r.ReadInt32(); n > 0; n--) _fleeing.Add(r.ReadString(), r.ReadString());
        for (int n = r.ReadInt32(); n > 0; n--) _witnesses.Add(r.ReadString());
        for (int n = r.ReadInt32(); n > 0; n--) _worked.Add(r.ReadString(), r.ReadDouble());
        _published = null;
    }
}
