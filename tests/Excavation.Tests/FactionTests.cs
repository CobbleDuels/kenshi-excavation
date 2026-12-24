using System.Numerics;
using Meitou.Simulation;

namespace Excavation.Tests;

/// Clans come after the factions of the game data, so their numbers move when a mod with a faction comes or goes. What the mod keeps must follow them.
static class FactionTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("factions: same mods", g => Numbers(g, (ids, n) => (ids, n, n + 1, -1))),
        ("factions: a mod with a faction was added", g => Numbers(g, (ids, n) => ([.. ids.Where((_, i) => i != n - 1)], n - 1, n, -1))),
        ("factions: a mod with a faction was removed", g => Numbers(g, (ids, n) => ([.. ids[..n], "10-gone.mod", .. ids[n..]], n + 1, n + 2, n))),
        ("factions: clans in another order", g => Numbers(g, (ids, n) => ([.. ids[..n], "clan_2", "clan_1"], n + 1, n, -1))),
        ("factions: a save from before 1.7.4", g => Numbers(g, (ids, n) => (null, n, n + 1, -1))),
        ("factions: each clan commands its own digs", Orders),
    ];

    static string[] AddClans(Game game)
    {
        var relations = game.Data.Relations;
        relations.AddClan("clan_1", "Ana");
        relations.AddClan("clan_2", "Bia");
        return [.. Enumerable.Range(0, relations.Total).Select(i => relations.Record(i).Id)];
    }

    /// The ids of the factions as the mod writes them; null as an older version did, without them.
    static void Renumber(Dictionary<string, byte[]> save, string[]? ids)
    {
        save.Remove("factions");
        if (ids is null) return;
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write(1);
        w.Write(ids.Length);
        foreach (string id in ids) w.Write(id);
        w.Flush();
        save["factions"] = s.ToArray();
    }

    /// Everything that keeps a faction, written under the old numbers of clans A and B, and of X that no longer exists.
    static void Numbers(Game game, Func<string[], int, (string[]? Ids, int A, int B, int X)> saved)
    {
        int first = game.Data.Relations.Count;
        var (ids, a, b, x) = saved(AddClans(game), first);
        Dictionary<string, byte[]> save;
        using (var world = game.NewWorld())
        {
            world.TellReady(false);
            Fill(game, world, a, b, x);
            save = game.ModData(world);
        }
        Renumber(save, ids);

        using var loaded = game.NewWorld();
        game.Restore(loaded, save);
        loaded.TellReady(true);
        string both = "[AaBb]", third = x < 0 ? "B" : "-";
        Check.Equal($"digs A/B B/A {third}/A, cave AB{both}, hidden -A{both}, rumors A1B2, guides A1B2, visits A1B2, crimes A1B2, thefts A1B2", Show(loaded, first), "the owners");
        game.Run(loaded, 60);
    }

    static void Fill(Game game, World world, int a, int b, int x)
    {
        var work = world.SystemOf<DigWork>()!;
        var cave = game.FindCave(world, CaveKind.Empty, 7000001);
        var town = game.FindCave(world, CaveKind.Town, 5000001, c => c.Chambered);
        var side = new Vector2(-cave.Forward.Y, cave.Forward.X);
        int[] owners = [a, b, x < 0 ? b : x], defenders = [b, a, a];
        for (int i = 0; i < 3; i++)
        {
            var dig = game.DigDown($"{i + 1}", cave.Mouth + side * (1500 + i * 900), cave.Forward, owners[i]) ?? throw new TestFailed("nothing to dig");
            dig.OpenWall(new("9", defenders[i], default, new(0, 1, 2), 1, [], Sealed: true));
            work._digs.Add(dig);
        }
        work._lastId = 3;
        foreach (var c in new[] { cave, town })
        {
            (c.Owner, c.ClearedFaction) = c == cave ? (a, b) : (-1, a);
            (c.Known[a], c.Known[b]) = ("a", "b");
            if (x >= 0) c.Known[x] = "x";
        }
        work.Caves = [cave];
        world.SystemOf<TownPlaces>()!._places.Add(5, new(5, 1, town.Mouth) { Hidden = town });

        foreach (var (faction, n) in new[] { (a, 1), (b, 2), (x, 3) })
        {
            if (faction < 0) continue;
            world.SystemOf<Rumours>()!.Of(faction).Count = n;
            world.SystemOf<TownGuides>()!._turns.Add(faction, new() { Count = n });
            var thieves = world.SystemOf<Thieves>()!;
            thieves._visits.Add((7, faction), new(n, 1));
            thieves._seen.Add((ulong)n, new(7, default, faction));
            thieves._heists.Add(new() { Town = n, Faction = faction, Thief = default, Victim = default, Until = 0 });
        }
    }

    static string Show(World world, int first)
    {
        string N(int faction) => faction < 0 ? "-" : faction == first ? "A" : faction == first + 1 ? "B" : $"?{faction}";
        string C(Cave c) => N(c.Owner) + N(c.ClearedFaction) + "[" + string.Concat(c.Known.Select(k => N(k.Key) + k.Value)) + "]";
        var work = world.SystemOf<DigWork>()!;
        var thieves = world.SystemOf<Thieves>()!;
        return $"digs {string.Join(" ", work._digs.Select(d => N(d.Owner) + "/" + N(d.Breakthrough!.Defender)))}, cave {string.Concat(work.Caves.Select(C))}, "
            + $"hidden {string.Concat(world.SystemOf<TownPlaces>()!.Hidden.Select(C))}, rumors {string.Concat(world.SystemOf<Rumours>()!._heard.Select(h => N(h.Key) + h.Value.Count))}, "
            + $"guides {string.Concat(world.SystemOf<TownGuides>()!._turns.Select(t => N(t.Key) + t.Value.Count))}, visits {string.Concat(thieves._visits.Select(v => N(v.Key.Faction) + v.Value.Thefts))}, "
            + $"crimes {string.Concat(thieves._seen.Select(c => N(c.Value.Faction) + c.Key))}, thefts {string.Concat(thieves._heists.Select(h => N(h.Faction) + h.Town))}";
    }

    /// A mod with a faction was added, and then each clan tries to fill in a dig of the other's and its own.
    static void Orders(Game game)
    {
        int first = game.Data.Relations.Count;
        var ids = AddClans(game);
        Dictionary<string, byte[]> save;
        using (var world = game.NewWorld())
        {
            world.TellReady(false);
            var work = world.SystemOf<DigWork>()!;
            var cave = game.FindCave(world, CaveKind.Empty, 7000001);
            var side = new Vector2(-cave.Forward.Y, cave.Forward.X);
            for (int i = 0; i < 2; i++) work._digs.Add(game.DigDown($"{i + 1}", cave.Mouth + side * (1500 + i * 2500), cave.Forward, first - 1 + i) ?? throw new TestFailed("nothing to dig"));
            work._lastId = 2;
            save = game.ModData(world);
        }
        Renumber(save, [.. ids.Where((_, i) => i != first - 1)]);

        using var loaded = game.NewWorld();
        game.Restore(loaded, save);
        int ana = loaded.Players.AddSeat(loaded.Players.AddFaction(first)).Id, bia = loaded.Players.AddSeat(loaded.Players.AddFaction(first + 1)).Id;
        loaded.TellReady(true);
        game.Run(loaded, 10);

        void FillIn(int seat, string dig, string left, string what)
        {
            loaded.Commands.Enqueue(new GiveUpDig(dig) { Tick = loaded.Tick, Seat = seat });
            game.Run(loaded, 5);
            Check.Equal(left, string.Join(" ", loaded.SystemOf<DigWork>()!._digs.Select(d => d.Id)), what);
        }
        FillIn(bia, "1", "1 2", "digs after Bia tried to fill in Ana's");
        FillIn(ana, "2", "1 2", "digs after Ana tried to fill in Bia's");
        FillIn(ana, "1", "2", "digs after Ana filled in her own");
        FillIn(bia, "2", "", "digs after Bia filled in her own");
    }
}
