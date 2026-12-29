using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Gameplay.Economy;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace Excavation;

/// What the camps in the caves keep. Chests hold what the faction has in its own bases in the game's data, up to a worth that goes with the place, and money.
/// Boxes hold supplies of the land, barrels what goes into them.
static class Spoils
{
    const string HeadquartersLoot = "44870-rebirth.mod"; // of the bandits' headquarters: for factions with nothing of their own in the data
    const int Camp = 900, Main = 3500, Other = 700, Supplies = 250; // in cats
    const int Junk = 40, Most = 6;

    static readonly ConditionalWeakTable<PopulationData, Dictionary<string, (string List, int Weight)[]>> s_lists = [];

    /// By faction: the item lists of those who live in its towns, without the shops, and how many homes have each.
    static Dictionary<string, (string List, int Weight)[]> Lists(PopulationData data) => s_lists.GetValue(data, static data =>
    {
        var all = new Dictionary<string, SortedDictionary<string, int>>();
        foreach (var town in data.Db.OfType(FcsRecordType.Town))
        {
            string? owner = town.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault();
            foreach (var home in town.GetReferences("residents").Concat(town.GetReferences("bar squads")))
            {
                if (data.Db.Find(home.TargetStringId) is not { Type: FcsRecordType.SquadTemplate } squad || SquadTemplate.From(squad).IsTrader) continue;
                if ((squad.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault() ?? owner) is not { } faction) continue;
                foreach (var list in squad.GetReferences("vendors"))
                {
                    if (data.Db.Find(list.TargetStringId) is not { Type: FcsRecordType.VendorList }) continue;
                    if (!all.TryGetValue(faction, out var theirs)) all[faction] = theirs = new(StringComparer.Ordinal);
                    theirs[list.TargetStringId] = theirs.GetValueOrDefault(list.TargetStringId) + 1;
                }
            }
        }
        return all.ToDictionary(f => f.Key, f => f.Value.Select(l => (l.Key, l.Value)).ToArray());
    });

    internal static (string List, int Weight)[] ListsOf(PopulationData data, string faction) =>
        Lists(data).TryGetValue(faction, out var own) ? own : [(HeadquartersLoot, 1)];

    internal static bool IsChest(BuildSite site) => site.Record is Residents.Chest or Residents.AncientCrate;

    /// What such a chest is worth. The one farthest from the mouth has the most. Those who came later have not gathered much yet.
    internal static int Worth(Cave cave, BuildSite site, IEnumerable<BuildSite> furniture)
    {
        float Depth(BuildSite s) => Vector2.DistanceSquared(new(s.Position.X, s.Position.Z), cave.Mouth);
        int worth = cave.Kind is not (CaveKind.Base or CaveKind.Ruin) ? Camp
            : furniture.Where(IsChest).MaxBy(Depth)?.Id == site.Id ? Main : Other;
        return cave.Waves > 0 ? worth / 2 : worth;
    }

    /// Worth less than this, what is in there is only what somebody did not want. A barrel has one kind of thing: it is empty or not.
    internal static int Leftovers(Cave cave, BuildSite site, MachineData store, IEnumerable<BuildSite> furniture) =>
        store.StorageLimit.Count > 0 ? 0 : (IsChest(site) ? Worth(cave, site, furniture) : Supplies) / 4;

    /// Always the same for the same one and the same residents.
    internal static void Fill(World world, Cave cave, BuildSite site, MachineData store, Inventory inside, IEnumerable<BuildSite> furniture, int owner, PopulationData data)
    {
        if (world.SystemOf<TradeSystem>()?.Market(world) is not { } market) return;
        var rng = new RandomStream(world.Seed, Rng.StableHash(site.Id) ^ (ulong)(uint)cave.Seed ^ (ulong)(uint)cave.Waves << 32, RngPurpose.Loot);
        if (store.StorageLimit.Count > 0)
        {
            if (data.Items.Create(store.StorageLimit[rng.NextInt(store.StorageLimit.Count)], 1 + rng.NextInt(3)) is { } only) inside.Add(only);
            return;
        }
        if (store.ItemTypeLimit != FcsRecordType.Item) return;
        if (!IsChest(site))
        {
            Supply(Supplies, 3, ref rng);
            return;
        }

        int budget = (int)(Worth(cave, site, furniture) * (0.65f + 0.7f * rng.NextFloat())), left = budget;
        string faction = data.FactionId(owner) ?? "";
        if (faction != Residents.AncientMachines)
            foreach (var cats in data.Items.MoneyStacks((int)(budget * (0.15f + 0.2f * rng.NextFloat()))))
                if (inside.Add(cats)) left -= market.BaseValue(cats) * cats.Quantity;
        var lists = ListsOf(data, faction);
        int things = 0;
        for (int tries = 0; tries < 60 && things < Most && left > budget / 8; tries++)
        {
            int draw = rng.NextInt(lists.Sum(l => l.Weight));
            string chosen = lists.First(l => (draw -= l.Weight) < 0).List;
            var list = VendorList.From(data.Db, data.Db.Find(chosen)!);
            if (ItemSlots.Roll(data, list, world.VendorTables.Fetch(data, list, owner), owner, ref rng).Item is not { } item) continue;
            // Nothing worthless, nothing far better than the place deserves, and not the same over and over.
            int worth = market.BaseValue(item) * item.Quantity;
            if (worth < Math.Max(Junk, budget / 25) || worth > left || worth > budget * 0.6f) continue;
            if (inside.Items.Where(i => i.Record == item.Record).Sum(i => i.Quantity) >= 2 || !inside.Add(item)) continue;
            left -= worth;
            things++;
        }
        if (things == 0) Supply(budget / 2, 2, ref rng);

        void Supply(int worth, int most, ref RandomStream rng)
        {
            TownStock.Goods.TryGetValue(TownStock.Land(data, cave), out var land);
            for (int n = 0; n < most; n++)
            {
                var from = land is { Length: > 0 } && rng.NextInt(2) == 0 ? land : Residents.Common;
                var (record, limit) = from[rng.NextInt(from.Length)];
                if (data.Items.Create(record, 1) is not { } item) continue;
                int each = Math.Max(1, market.BaseValue(item)), count = Math.Min(1 + rng.NextInt(limit), Math.Max(n == 0 ? 1 : 0, worth / each));
                if (count == 0 || data.Items.Create(record, count) is not { } stack) continue;
                if (record == Pickaxe.Item) stack.Charges = stack.MaxCharges * (0.2f + 0.5f * rng.NextFloat()); // already used
                if (inside.Add(stack)) worth -= each * count;
            }
        }
    }
}
