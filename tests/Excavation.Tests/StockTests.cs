using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace Excavation.Tests;

/// What the shops of the underground towns sell. Older versions of Meitou cannot be told.
static class StockTests
{
    public static readonly (string, Action<Game>)[] All = typeof(World).Assembly.GetType("Meitou.Simulation.Trading.IStockFillFilter") is null ? [] :
    [
        ("stock: all goods exist", Exist),
        ("stock: a town sells pickaxes and what its land gives", g => Sells(g, 5000001, true)),
        ("stock: another town does too", g => Sells(g, 5300001, true)),
        ("stock: one in a great hall does too", g => Sells(g, 5000001, false)),
        ("stock: other traders keep their goods", Others),
    ];

    static void Exist(Game game)
    {
        Check.Equal(Enum.GetValues<Ambience>().Length, TownStock.Goods.Count, "lands with goods");
        foreach (var (land, goods) in TownStock.Goods)
            foreach (var (item, most) in goods)
                Check.True(game.Data.Items.Create(item, most) is not null, $"{land}: there is no {item}");
    }

    static void Sells(Game game, int seed, bool chambers)
    {
        using var world = game.NewWorld();
        var town = game.FindCave(world, CaveKind.Town, seed, c => chambers ? c.Town?.Identity is not null : c.Colossal is not null);
        world.SystemOf<DigWork>()!.Caves = [town];
        world.SystemOf<DigWork>()!._checkTerrain = true;
        var at = town.Mouth - town.Forward * 1500;
        game.AddPlayer(world, at);
        world.TellReady(false);
        // The houses have no inside here, and so no counter and no keeper: they come to the player, by the way the mod calls them.
        var posts = town.Town?.Identity?.Posts.Select((p, i) => (p.Use, Name: $"shop-{i}", p.Template)).Where(p => p.Use == TownUse.Shop).Select(p => (p.Name, p.Template)).ToArray()
            ?? [("equipment", Residents.TownShop), ("supplies", TownLife.Supplies)];
        var home = game.Data.Sites.MinBy(s => Vector2.DistanceSquared(new(s.Position.X, s.Position.Z), at))!;
        int faction = game.Data.FactionIndex(town.Town?.Identity?.Faction ?? Residents.TownFaction);
        foreach (var (name, template) in posts)
            Check.True(TownLife.Spawn(world, world.SystemOf<PopulationSystem>()!, game.Mod, town.Id + Residents.TownTag + name, faction, template,
                home.Index, new(at.X + 60, game.Height(at), at.Y), 1) is not null, $"{name} did not come");
        for (int i = 0; i < 1500 && Keepers().Length < posts.Length; i += 20) game.Run(world, 20);
        Check.Equal(posts.Length, Keepers().Length, "open shops");
        Look("when it opened");

        foreach (var s in Keepers()) (s.Shop!.RestockMidnight, s.Shop.NextRestockTick) = (null, world.Tick);
        int[] fills = [.. Keepers().Select(s => s.Shop!.Fills)];
        for (int i = 0; i < 1200 && Keepers().Select(s => s.Shop!.Fills).SequenceEqual(fills); i += 20) game.Run(world, 20);
        Check.True(!Keepers().Select(s => s.Shop!.Fills).SequenceEqual(fills), "no shop was stocked again");
        Look("when it was stocked again");

        // Room is made with what there is plenty of. The money and the last of a kind stay.
        string[] few = ["54546-Newwworld.mod", "209-gamedata.base", "1359-gamedata.base"];
        List<Meitou.Simulation.Items.ItemInstance> units = [.. few.Select(i => game.Data.Items.Create(i, 1)!)];
        for (int i = 0; i < 40; i++) units.Add(game.Data.Items.Create(Bag(), 1)!);
        TownStock.Fill(world, game.Mod, Keepers()[0].Id, units);
        Check.True(few.All(f => units.Any(u => u.Record == f)), "money or the last of a kind was thrown out");
        Check.True(units.Count(u => u.Record == Bag()) is > 0 and < 20, $"{units.Count(u => u.Record == Bag())} of 40 backpacks stayed");

        string Bag() => game.Db.OfType(Meitou.Data.Fcs.FcsRecordType.Container).First(r => r.Name == "Garru Backpack").StringId;

        Squad[] Keepers() => [.. world.Platoons.All.Where(p => p.ModTags.GetValueOrDefault(game.Mod) is { } tag
                && new[] { "shop-", "stall-", "equipment", "supplies" }.Any(post => tag.StartsWith(town.Id + Residents.TownTag + post)))
            .OrderBy(p => p.ModTags[game.Mod], StringComparer.Ordinal)
            .Select(p => world.Squads.Find(p.SquadId)).OfType<Squad>().Where(s => s.Shop is { Fills: > 0 })];

        void Look(string when)
        {
            var land = TownStock.Goods[TownStock.Land(game.Data, town)].Select(g => g.Item).ToHashSet();
            var stocks = Keepers().Select(s => s.Shop!.Stock.Items.ToArray()).ToArray();
            Check.True(stocks[0].Any(i => i.Record == Pickaxe.Item), $"no pickaxe in the first shop {when}");
            for (int i = 0; i < stocks.Length; i++)
            {
                int kinds = stocks[i].Select(x => x.Record).Where(land.Contains).Distinct().Count();
                Check.True(kinds >= 3, $"shop {i} has {kinds} kinds of the land's goods {when}");
                Check.True(stocks[i].Any(x => !land.Contains(x.Record) && x.Record != Pickaxe.Item), $"shop {i} lost its own goods {when}");
            }
        }
    }

    /// Whoever is not of ours is asked about too, and left alone.
    static void Others(Game game)
    {
        using var world = game.NewWorld();
        List<Meitou.Simulation.Items.ItemInstance> units = [game.Data.Items.Create("1946-gamedata.base", 1)!];
        world.StockFillFilters.Pass(world, new StockFill(1, -1, 0, 0, Residents.TownShop, true), units);
        world.StockFillFilters.Pass(world, new StockFill(1, 12345, 0, 0, Residents.TownShop, false), units);
        Check.Equal(1, units.Count, "goods of somebody else's shop");
    }
}
