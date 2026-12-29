using System.Reflection;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace Excavation;

/// What the shops of the underground towns have besides the goods of their surface kind: things of the region, and in the first shop always a pickaxe.
/// It takes a Meitou that asks mods about new stock (0.49.0). On an older one the shops are as they were.
static class TownStock
{
    const string Asked = "Meitou.Simulation.Trading.IStockFillFilter";
    const int Shelves = Shop.Width * Shop.Height, Kinds = 3, Money = 14;

    const string Lantern = "5348-gamedata.base", RawIron = "1866-gamedata.base", Copper = "42158-gamedata.base", Water = "42304-changes_otto.mod",
        CactusRum = "1015-gamedata.base", Leather = "2292-gamedata.base", Skin = "42241-rebirth.mod", Horn = "42314-changes_otto.mod",
        Teeth = "42315-changes_otto.mod", Claw = "42313-changes_otto.mod", DriedFish = "50518-Newwworld.mod", Thinfish = "50517-Newwworld.mod",
        PearlCup = "42330-changes_otto.mod", DriedMeat = "42334-changes_otto.mod", Riceweed = "42307-changes_otto.mod", RiceBowl = "1016-gamedata.base",
        Sake = "42310-changes_otto.mod", Grog = "42311-changes_otto.mod", Greenfruit = "42309-changes_otto.mod", Bread = "1946-gamedata.base",
        Cotton = "42178-rebirth.mod", Fabrics = "584-gamedata.base", Fuel = "1514-gamedata.base", Carbon = "42328-changes_otto.mod",
        Gears = "42318-changes_otto.mod", Capacitor = "43393-changes_otto.mod", Motor = "43397-changes_otto.mod", Muscle = "43395-changes_otto.mod",
        Electrical = "42164-gamedata.base", RepairKit = "18020-gamedata.base", Medical = "582-gamedata.base", Bowl = "42316-changes_otto.mod";

    /// By the character of the land, the same that gives the caves their look.
    internal static readonly Dictionary<Ambience, (string Item, int Most)[]> Goods = new()
    {
        [Ambience.Ashlands] = [(Gears, 4), (Capacitor, 4), (Muscle, 3), (Motor, 2), (RepairKit, 2)],
        [Ambience.Boneyard] = [(Horn, 4), (Teeth, 8), (Claw, 5), (Skin, 3), (Leather, 4)],
        [Ambience.Canyons] = [(RawIron, 6), (Copper, 4), (DriedMeat, 6), (Leather, 4), (Bowl, 3)],
        [Ambience.Coast] = [(DriedFish, 5), (Thinfish, 4), (PearlCup, 2), (Sake, 4), (RiceBowl, 5)],
        [Ambience.Desert] = [(Water, 8), (CactusRum, 3), (DriedMeat, 6), (Fabrics, 4), (Bowl, 3)],
        [Ambience.Forest] = [(Skin, 3), (Greenfruit, 6), (DriedMeat, 6), (Medical, 3), (Leather, 4)],
        [Ambience.Jungle] = [(Greenfruit, 6), (Medical, 4), (Skin, 3), (Cotton, 5), (Claw, 4)],
        [Ambience.Plains] = [(Bread, 5), (Greenfruit, 6), (Cotton, 5), (Leather, 4), (Grog, 4)],
        [Ambience.Swamplands] = [(Riceweed, 8), (RiceBowl, 5), (Grog, 4), (Medical, 3), (DriedFish, 4)],
        [Ambience.Tarsands] = [(Fuel, 4), (Carbon, 5), (Copper, 4), (Electrical, 3), (Gears, 4)],
    };

    internal static void Install(ModContext c)
    {
        if (typeof(World).Assembly.GetType(Asked) is not { IsInterface: true } asked) return;
        c.AddSystem("town-stock", _ =>
        {
            var filter = (StockProxy)DispatchProxy.Create(asked, typeof(StockProxy));
            filter.Mod = c.Id;
            return (ITickSystem)(object)filter;
        }, SystemAnchor.AfterPart(StandardParts.Combat));
    }

    internal static void Fill(World world, string mod, int squad, List<ItemInstance> units)
    {
        if (squad < 0 || world.SystemOf<PopulationSystem>() is not { } population
            || world.Platoons.All.FirstOrDefault(p => p.SquadId == squad)?.ModTags.GetValueOrDefault(mod) is not { } tag
            || tag.IndexOf(Residents.TownTag, StringComparison.Ordinal) is not (> 0 and var end)
            || world.SystemOf<DigWork>()?.Caves.FirstOrDefault(c => tag.AsSpan(0, end).SequenceEqual(c.Id)) is not { } cave
            || PostOf(cave, tag[(end + Residents.TownTag.Length)..]) is not { } shop) return;

        var dice = new Random(unchecked(cave.Seed * 31 + shop.Index * 7919 + (int)world.Tick));
        var ours = new List<ItemInstance>();
        if (shop.First)
        {
            Add(Pickaxe.Item, 1);
            if (dice.Next(2) == 0) Add(Pickaxe.Item, 1);
            Add(Lantern, dice.Next(1, 4));
        }
        if (Goods.TryGetValue(Land(population.Data, cave), out var goods))
        {
            // A shop keeps to its trade, and the next one has something else.
            int start = (cave.Seed & 0xffff) + shop.Index * Kinds;
            for (int i = 0; i < Kinds; i++)
            {
                var (item, most) = goods[(start + i) % goods.Length];
                Add(item, dice.Next((most + 1) / 2, most + 1));
            }
        }

        // The game puts the dearest things on the shelves first and throws away what no longer fits. Room is made with the second and third of what
        // takes the most of it, so that there is still some of everything. Where that is not enough, the bulkiest piece goes.
        var kinds = units.Where(u => !u.Unique && u.ItemFunction != Money).GroupBy(u => u.Record).Select(g => g.ToList()).ToList();
        for (int over = kinds.Sum(Taken) + ours.Sum(Space) - Shelves * 3 / 4; over > 0;)
        {
            if (kinds.Where(k => k.Count > 1 && !Stacks(k[0])).MaxBy(Taken) is not { } most)
            {
                if (kinds.Count <= Kinds || kinds.Where(k => !Stacks(k[0])).MaxBy(Taken) is not { } bulky) break;
                kinds.Remove(most = bulky);
            }
            over -= Space(most[^1]);
            units.Remove(most[^1]);
            most.RemoveAt(most.Count - 1);
        }
        units.AddRange(ours);

        void Add(string item, int count)
        {
            if (population.Data.Items.Create(item, count) is { } made) ours.Add(made);
        }
    }

    /// A town in one great hall does not keep it.
    internal static Ambience Land(PopulationData data, Cave cave) => (Ambience)(cave.Town?.Identity?.Ambience
        ?? data.Db.Find(data.BiomeGroupAt(new(cave.Mouth.X, cave.Mouth.Y)) ?? "")?.GetInt("ambience", 4) ?? 4);

    static readonly Inventory Shelf = new(Shop.Width, Shop.Height) { StackBonusMult = Shop.StockStackMult };

    static bool Stacks(ItemInstance i) => Shelf.LimitOf(i) > 1;

    static int Taken(List<ItemInstance> kind) => Stacks(kind[0]) ? Space(kind[0]) : kind.Sum(Space);

    static int Space(ItemInstance i) => i.Width * i.Height;

    /// Which shop of the town it is. Null for a bar and for all who are no shopkeepers.
    static (int Index, bool First)? PostOf(Cave cave, string post)
    {
        if (post is "equipment") return (0, true);
        if (post is "supplies") return (1, false);
        int dash = post.IndexOf('-');
        if (dash < 0 || post[..dash] is not ("shop" or "stall") || !int.TryParse(post.AsSpan(dash + 1), out int lot)) return null;
        return (lot, cave.Town?.Identity is not { } town || Array.FindIndex(town.Posts, p => p.Use == TownUse.Shop) == lot);
    }
}

/// Stands in for the interface that older versions of Meitou do not have.
public class StockProxy : DispatchProxy
{
    internal string Mod = "";

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "Filter" && args is [World world, { } fill, List<ItemInstance> units]
            && fill.GetType().GetProperty("Squad")?.GetValue(fill) is int squad) TownStock.Fill(world, Mod, squad, units);
        return null;
    }
}
