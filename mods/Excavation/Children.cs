using Meitou.Data.Gameplay;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;

namespace Excavation;

/// Children in the towns of the surface. None is one more in the world: here and there one of a family the game makes for a town is young instead. The
/// game keeps them with the town like anybody else, and those who were there before stay as they are.
sealed class Children(DigSettings settings) : ITickSystem
{
    internal const int OneIn = 8, MostInTown = 6;
    static readonly string[] Races = ["17-gamedata.quack", "18019-gamedata.base", "5276-chareditor.mod"]; // Greenlanders, Scorchlanders and shek

    int _seen = -1; // squads up to this number were looked at; those a save brings back are marked as such by the game
    readonly Queue<(CharacterId Id, float Grown)> _next = [];

    public void SlowWorld(World world)
    {
        if (world.SystemOf<PopulationSystem>() is not { Data: var data }) return;
        // One body a tick: a town that comes into the world brings enough work of its own.
        if (_next.TryDequeue(out var next))
        {
            if (world.Characters.TryResolveNext(next.Id, out int slot) && world.Characters.Next[slot].Alive && world.Characters.Cold(slot) is { IsPlayer: false } cold)
            {
                    Families.Dress(world, data, next.Id, cold, next.Grown);
                cold.Name = Townsfolk.NameOf((int)(next.Grown * 1e6f)); // nobody that small is called a warrior
            }
            return;
        }
        if (world.Tick % 40 != 7) return;
        Dictionary<int, List<Squad>>? fresh = null;
        int most = _seen;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Id <= _seen) continue;
            most = Math.Max(most, squad.Id);
            if (!settings.Children || squad.Restored || data.IsPlayerFaction(world, squad.Faction) || !IsFamily(world, squad)) continue;
            fresh ??= [];
            if (!fresh.TryGetValue(squad.Town, out var list)) fresh[squad.Town] = list = [];
            list.Add(squad);
        }
        _seen = most;
        foreach (var (town, squads) in fresh ?? []) Choose(world, data, town, squads);
    }

    /// The families of a town: those who live in a house of it, keep no shop and guard nothing. In most towns of the game they are few.
    static bool IsFamily(World world, Squad squad)
    {
        if (!squad.TownOwn || squad.Shop is not null || squad.ShopOwner is not null || squad.HomeBuilding is null or { IsShop: true } or { IsBar: true } || squad.ModTags.Count > 0) return false;
        bool civil = false;
        foreach (var id in squad.Members)
            if (world.Characters.TryResolveNext(id, out int slot) && world.Characters.Cold(slot) is { } cold)
            {
                if (cold.NpcClass is not (FundamentalType.Civilian or FundamentalType.None)) return false;
                civil |= cold.NpcClass == FundamentalType.Civilian;
            }
        return civil;
    }

    void Choose(World world, PopulationData data, int town, List<Squad> squads)
    {
        int there = 0, small = 0;
        foreach (var squad in world.Squads.All)
            if (squad.Town == town && IsFamily(world, squad))
                foreach (var id in squad.Members)
                    if (world.Characters.TryResolveNext(id, out int slot) && world.Characters.Cold(slot) is { } cold)
                    {
                        there++;
                        if (cold.Stats is { } stats && Families.Small.On(stats) is not null) small++;
                    }
        int left = Math.Min(MostInTown, (there + OneIn - 1) / OneIn) - small;
        foreach (var squad in squads.OrderBy(s => s.Id))
            for (int i = 0; i < squad.Members.Count && left > 0; i++) // one in a family at the most, and never who leads it
            {
                var id = squad.Members[i];
                if (id == squad.Leader || !world.Characters.TryResolveNext(id, out int slot) || !world.Characters.Next[slot].Alive || !CanBe(data, world.Characters.Cold(slot))) continue;
                var dice = new Random(unchecked((int)Rng.StableHash(squad.TemplateId) * 31 + town * 7919 + squad.Index * 104729 + i));
                _next.Enqueue((id, 0.15f + 0.7f * dice.NextSingle()));
                left--;
                break;
            }
    }

    static bool CanBe(PopulationData data, CharacterCold? cold) => cold is { IsPlayer: false, SlaveState: 0, Bounties: null, Appearance.Animal: null, Race: { } race }
        && Array.IndexOf(Races, race.StringId) >= 0 && data.Db.Find(cold.RecordId)?.GetBool("unique") != true;
}
