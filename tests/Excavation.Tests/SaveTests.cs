using System.Numerics;
using Meitou.Data.Save;
using Meitou.Simulation;
using Meitou.Simulation.Saving;

namespace Excavation.Tests;

/// A base is still there after loading and after importing a save.
static class SaveTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("save: load", g => Reopened(g, null)),
        ("save: import", g => Reopened(g, ImportOptions.Default)),
        ("save: import without the buildings", g => Reopened(g, ImportOptions.None)),
        ("save: import of an import", g => Reopened(g, ImportOptions.Default, twice: true)),
    ];

    sealed record Base(int Digs, int Finished, int Caves, int Cuts, float Floor, int Ore, bool Cleared);

    static void Reopened(Game game, ImportOptions? import, bool twice = false)
    {
        string folder;
        Base before;
        Vector2 inside;
        using (var world = game.NewWorld())
        {
            var work = world.SystemOf<DigWork>()!;
            var cave = game.FindCave(world, CaveKind.Empty, 7000001, c => Ore.AmountIn(c) > 0);
            var cleared = game.FindCave(world, CaveKind.Den, 9000001);
            (cleared.Populated, cleared.ClearedAt, cleared.ClearedFaction) = (true, 0.001, game.Player);
            work.Caves = [cave, cleared];
            var beside = cave.Mouth + new Vector2(-cave.Forward.Y, cave.Forward.X) * 1500;
            float ground = game.Height(beside);
            work._digs.Add(game.DigDown("1", beside, cave.Forward, game.Player, 60) ?? throw new TestFailed("nothing to dig"));
            (work._lastId, work._checkTerrain) = (1, true);
            inside = beside + cave.Forward * 60;
            game.AddPlayer(world, cave.Mouth - cave.Forward * 40);
            world.TellReady(false);
            game.Run(world, 200);
            var ore = world.SystemOf<Ore>()!;
            ore._rocks[cave.Id] = ore._rocks[cave.Id] with { Left = 77 };
            before = State(game, world, inside, cave.Id, cleared.Id);
            Check.True(before.Floor < ground - 20, $"the dig is not in the ground: {before.Floor} under {ground}");
            Check.Equal(77, before.Ore, "ore before the save");
            Check.True(before.Cleared, "the cave was not cleared before the save");
            folder = game.Save(world, "base");
            if (!twice) Compare(cave.Id, cleared.Id);
            else
            {
                using (var first = game.Open(folder, import))
                {
                    game.Run(first, 100);
                    folder = game.Save(first, "base-2");
                }
                Compare(cave.Id, cleared.Id);
            }
        }

        void Compare(string cave, string cleared)
        {
            using var world = game.Open(folder, import);
            // Before the first tick already: the rock is drawn from that ground.
            if (import is not null) Check.Equal(before.Floor, game.Height(inside), "floor of the dig before the first tick");
            game.Run(world, 200);
            Check.Equal(before, State(game, world, inside, cave, cleared), "the base");
        }
    }

    static Base State(Game game, World world, Vector2 inside, string cave, string cleared)
    {
        var work = world.SystemOf<DigWork>()!;
        return new(work._digs.Count, work._digs.Count(d => d.Finished), work.Caves.Length, world.Terrain.Patches.Count, game.Height(inside),
            world.SystemOf<Ore>()!._rocks.TryGetValue(cave, out var rock) ? rock.Left : -1, work.Caves.Any(c => c.Id == cleared && c.ClearedAt >= 0 && c.Groups.Count == 0));
    }
}
