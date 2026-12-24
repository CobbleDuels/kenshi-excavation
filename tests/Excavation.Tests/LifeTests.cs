using Meitou.Simulation.Factions;

namespace Excavation.Tests;

/// The caves go on living for a while without an error.
static class LifeTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("life: a town fills up and a traveler comes", Town),
        ("life: the ore of a cave runs out", OreRunsOut),
    ];

    static void Town(Game game)
    {
        using var world = game.NewWorld();
        var town = game.FindCave(world, CaveKind.Town, 5000001, c => c.Chambered);
        world.SystemOf<DigWork>()!.Caves = [town];
        world.SystemOf<DigWork>()!._checkTerrain = true;
        game.AddPlayer(world, town.Mouth - town.Forward * 40);
        world.TellReady(false);

        bool traveled = false;
        game.Run(world, 3000, _ =>
        {
            // Nobody waits here for the day or more until the next one comes.
            if (town.Groups.Count > 0 && town.TownVisit > world.GameHours && !traveled) town.TownVisit = world.GameHours;
            traveled |= world.Platoons.FindByTag(game.Mod, town.Id + Residents.TownTag + TownLife.Visit) is { State: PlatoonState.Loaded };
        });
        Check.True(town.Populated && town.Groups.Count > 0, "nobody lives in the town");
        Check.True(traveled, "no traveler came to the town");
    }

    static void OreRunsOut(Game game)
    {
        using var world = game.NewWorld();
        var cave = game.FindCave(world, CaveKind.Empty, 7000001, c => Ore.AmountIn(c) > 0);
        world.SystemOf<DigWork>()!.Caves = [cave];
        world.SystemOf<DigWork>()!._checkTerrain = true;
        world.TellReady(false);
        game.Run(world, 300);
        var ore = world.SystemOf<Ore>()!;
        Check.True(ore._rocks.ContainsKey(cave.Id), "the cave has no ore");
        ore._rocks[cave.Id] = ore._rocks[cave.Id] with { Left = -1 };
        game.Run(world, 100);
        Check.Equal(0, ore._rocks[cave.Id].Left, "ore left");
    }
}
