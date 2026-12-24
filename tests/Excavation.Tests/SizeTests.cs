using System.Diagnostics;
using System.Numerics;

namespace Excavation.Tests;

static class SizeTests
{
    public static readonly (string, Action<Game>)[] All = [("size: a base of hundreds of digs", Large)];

    static void Large(Game game)
    {
        Dictionary<string, byte[]> save;
        int digs;
        using (var world = game.NewWorld())
        {
            world.TellReady(false);
            var work = world.SystemOf<DigWork>()!;
            var cave = game.FindCave(world, CaveKind.Empty, 7000001);
            var side = new Vector2(-cave.Forward.Y, cave.Forward.X);
            for (int x = -10; x < 10; x++)
                for (int y = -10; y < 10; y++)
                    if (game.DigDown($"{work._digs.Count + 1}", cave.Mouth + (side * x + cave.Forward * y) * 1500, cave.Forward, game.Player) is { } dig) work._digs.Add(dig);
            (digs, work._lastId, work._checkTerrain) = (work._digs.Count, work._digs.Count, true);
            Check.True(digs > 300, $"only {digs} digs");
            game.Run(world, 50);
            save = game.ModData(world);
        }

        using var loaded = game.NewWorld();
        game.Restore(loaded, save);
        loaded.TellReady(true);
        game.Run(loaded, 200);
        Check.Equal(digs, loaded.SystemOf<DigWork>()!._digs.Count(d => d.Finished && d.Owner == game.Player), "digs after loading");
        Check.Equal(digs, loaded.Terrain.Patches.Count, "digs in the ground");
        // Generous: it is around 0.2 ms, and this only has to notice something that got many times slower.
        var clock = Stopwatch.StartNew();
        game.Run(loaded, 500);
        Check.True(clock.Elapsed.TotalMilliseconds / 500 < 10, $"a tick takes {clock.Elapsed.TotalMilliseconds / 500:0.0} ms");
    }
}
