using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace Excavation;

/// The chests, boxes and barrels of the camps can be opened and have something in them. The game gives an inventory only to the buildings of players, and brings back from a
/// save only theirs: for those of the others the mod does both.
sealed class Chests(string mod) : ITickSystem, IModSaveData, IKept, IWorldReady, IStateHashed, IGoodsTakenObserver
{
    const int Format = 1;
    const float Sight = 250; // of those in a town who look after their things

    readonly SortedDictionary<string, string> _saved = new(StringComparer.Ordinal); // site -> contents, until the world is ready
    readonly SortedSet<string> _filled = new(StringComparer.Ordinal); // sites that had their goods: an emptied chest stays empty
    readonly List<GoodsTaken> _taken = []; // out of these since the last tick
    World? _world;

    static Machine? Open(World world, BuildSite site) =>
        site is { Complete: true, Destroyed: false } && world.SystemOf<ProductionSystem>() is { } production && production.Data(site.Record) is { IsStorage: true }
            ? production.Ensure(world, site) : null;

    /// Somebody is about to see them.
    internal void Fill(World world, Cave cave, PopulationData data)
    {
        if (Kept.Asleep) return;
        BuildSite[]? furniture = null;
        foreach (string id in cave.LegacyFurniture ? Residents.FurnitureIn(world, cave).Select(s => s.Id) : cave.Furniture)
        {
            if (_filled.Contains(id) || world.Buildings.Find(id) is not { TownBuilt: true } site) continue;
            if (Open(world, site) is not { Storage: { } inside } store) continue;
            _filled.Add(site.Id);
            // Those who moved in later have their own things.
            int owner = cave.Groups.Select(g => world.Platoons.FindByTag(mod, g.Tag)?.Faction ?? -1).FirstOrDefault(f => f >= 0, site.Owner);
            Spoils.Fill(world, cave, site, store.Data, inside, furniture ??= Residents.FurnitureIn(world, cave), cave.Waves > 0 ? owner : site.Owner, data);
            world.Machines.Touch();
        }
    }

    /// New people moved in and nobody is near: what was emptied, or nearly, has something again. What was left in there stays.
    internal void Restock(World world, Cave cave)
    {
        var market = world.SystemOf<TradeSystem>()?.Market(world);
        var furniture = Residents.FurnitureIn(world, cave);
        foreach (var site in furniture)
        {
            if (!_filled.Contains(site.Id)) continue;
            var inside = world.Machines.Find(site.Id)?.Storage;
            if (inside is not { Items.Count: > 0 }
                || market is not null && Open(world, site) is { } store && inside.Items.Sum(i => (long)market.BaseValue(i) * i.Quantity) < Spoils.Leftovers(cave, site, store.Data, furniture))
                _filled.Remove(site.Id);
        }
    }

    public void GoodsTaken(World world, in GoodsTaken take)
    {
        if (take is { Caught: false, Units: > 0 } && _filled.Contains(take.Site)) _taken.Add(take);
    }

    /// In a town it is theft if somebody sees it. The game itself only looks after what stands in a house somebody lives in.
    public void SlowWorld(World world)
    {
        if (_taken.Count == 0) return;
        if (!Kept.Asleep && world.SystemOf<CrimeSystem>() is { } crime && world.SystemOf<DigWork>() is { } work)
            foreach (var take in _taken.DistinctBy(t => (t.Taker, t.Site)))
                if (world.Buildings.Find(take.Site) is { } site && Array.Find(work.Caves, c => c.IsTown && c.Furniture.Contains(site.Id)) is { } town)
                    Noticed(world, crime, town, site, take.Taker);
        _taken.Clear();
    }

    void Noticed(World world, CrimeSystem crime, Cave town, BuildSite site, CharacterId taker)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(taker, out int thief) || table.Cold(thief) is not { } cold || cold.Faction == site.Owner) return;
        var at = table.Next[thief].Position;
        (CharacterId Id, float Far) witness = (CharacterId.None, Sight);
        foreach (var group in town.Groups)
            if (world.Platoons.FindByTag(mod, group.Tag) is { } p && world.Squads.Find(p.SquadId) is { } squad)
                foreach (var id in squad.Members)
                    if (table.TryResolveNext(id, out int slot) && Rumours.Talks(table, slot) && Vector3.Distance(table.Next[slot].Position, at) is var far
                        && far < witness.Far && world.Walkability.LineOfSight(table.Next[slot].Position, at)) witness = (id, far);
        if (witness.Id.IsNone) return;
        crime.StealRoll(world, taker, witness.Id, CrimeSystem.StealChance(CrimeSystem.Thievery(cold), witness.Far, false, false), site.Owner, witness.Id);
    }

    /// The machines of the others are not in a loaded world yet.
    public void Ready(World world, bool fromSave)
    {
        _world = world;
        if (Kept.Asleep || world.SystemOf<PopulationSystem>() is not { Data: var data }) return;
        foreach (var (id, contents) in _saved)
        {
            if (world.Buildings.Find(id) is not { } site) continue;
            _filled.Add(id);
            // One that became a player's was brought back by the game.
            if (world.Players.Of(site.Owner) is not null || Open(world, site) is not { Storage: { Items.Count: 0 } inside }) continue;
            if (contents.Length > 0) ContainerSave.Read(contents, inside, data.Items, data.FactionIndex);
        }
        _saved.Clear();
        world.Machines.Touch();
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_filled.Count);
        foreach (string id in _filled) h.Add(Rng.StableHash(id));
        h.Add(_taken.Count);
    }

    public Kept Kept { get; } = new("chests");

    public void Write(Stream s) => Kept.Write(s, Save);
    public void Read(Stream s) => Kept.Read(s, Load);

    void Save(Stream s)
    {
        var all = new SortedDictionary<string, string>(_saved, StringComparer.Ordinal);
        if (_world is { } world)
        {
            List<string>? dead = null;
            foreach (string id in _filled)
            {
                if (world.Buildings.Find(id) is not null)
                    all[id] = world.Machines.Find(id)?.Storage is { } inside ? ContainerSave.Write(inside) ?? "" : "";
                else (dead ??= []).Add(id);
            }
            if (dead is not null)
                for (int i = 0; i < dead.Count; i++) _filled.Remove(dead[i]);
        }
        using var w = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Format);
        w.Write(all.Count);
        foreach (var (id, contents) in all) { w.Write(id); w.Write(contents); }
    }

    void Load(Stream s)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadInt32() != Format) throw new InvalidDataException("Unknown chests save format.");
        for (int n = r.ReadInt32(); n > 0; n--) _saved[r.ReadString()] = r.ReadString();
    }
}
