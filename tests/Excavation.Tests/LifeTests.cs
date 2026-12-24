using Meitou.Simulation.Factions;

namespace Excavation.Tests;

/// The caves go on living for a while without an error.
static class LifeTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("life: a town fills up and a traveler comes", Town),
        ("life: the ore of a cave runs out", OreRunsOut),
        ("life: a guide makes his offer once and takes a no", Guide),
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

    static void Guide(Game game)
    {
        using var world = game.NewWorld();
        var town = game.FindCave(world, CaveKind.Town, 5000001, c => c.Chambered);
        world.SystemOf<DigWork>()!.Caves = [town];
        world.SystemOf<DigWork>()!._checkTerrain = true;
        game.AddPlayer(world, town.Mouth - town.Forward * 3000);
        world.TellReady(false);
        var guides = world.SystemOf<TownGuides>()!;
        bool offered = false;

        Until(3000, () => guides._turns.ContainsKey(game.Player), "no guide is due");
        var turn = guides._turns[game.Player];
        turn.Next = 0;
        Until(6000, () => turn.Guide?.Stage == TownGuides.Stage.Offering, "no guide came with an offer");
        var guide = turn.Guide!;
        double until = guide.Until;

        // Nobody answers. Left to himself he walks off, and has to come back without asking again.
        Until(3000, () => Gap() > TownGuides.Together, "the guide never walked off, so this test shows nothing");
        Until(3000, () => Gap() < 100, "the guide did not come back");
        Check.Equal(until, guide.Until, "the end of the offer");

        var person = TownGuides.Players(world)[0].Id;
        var no = new AnswerGuide(guides.Body(world, game.Player)!.Value.Id, person, GuideAnswer.Decline) { Tick = world.Tick };
        Check.True(game.Commands.TryDecode(game.Commands.Encode(no)!, 0, out var read) && read is AnswerGuide { Answer: GuideAnswer.Decline }, "the answer cannot be read");
        world.Commands.Enqueue(no);
        game.Run(world, 5);
        Check.Equal(TownGuides.Stage.Leaving, guide.Stage, "stage after a no");
        Check.True(world.SystemOf<Rumours>()!._heard.GetValueOrDefault(game.Player)?.Areas.Count is null or 0, "a no still marked the town");

        float Gap() => guides.Body(world, game.Player) is { } body ? System.Numerics.Vector3.Distance(body.At, TownGuides.Players(world)[0].At) : 0;

        void Until(int ticks, Func<bool> done, string problem)
        {
            for (int i = 0; i < ticks && !done(); i += 10)
            {
                game.Run(world, 10);
                if (Current() is { } g && offered && g.Stage != TownGuides.Stage.Offering) throw new TestFailed("the guide went back to make his offer again");
                offered |= Current()?.Stage == TownGuides.Stage.Offering;
            }
            Check.True(done(), problem);
        }

        TownGuides.Guide? Current() => guides._turns.GetValueOrDefault(game.Player)?.Guide;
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
