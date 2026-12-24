using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;

namespace Excavation.Tests;

/// The caves go on living for a while without an error.
static class LifeTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("life: a town fills up and a traveler comes", Town),
        ("life: the ore of a cave runs out", OreRunsOut),
        ("life: a guide makes his offer once, talks and takes a no", Guide),
        ("life: a paid guide leads the way", Led),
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

        // Nobody answers: he waits beside them.
        float farthest = 0;
        for (int i = 0; i < 120; i++)
        {
            game.Run(world, 10);
            farthest = Math.Max(farthest, Gap());
        }
        Check.True(farthest < 100, $"the guide walked off, {farthest:0} away");

        // He can be spoken to, more than once.
        var person = TownGuides.Players(world)[0].Id;
        var npc = guides.Body(world, game.Player)!.Value.Id;
        var dialogue = world.SystemOf<DialogueSystem>()!;
        for (int time = 1; time <= 2; time++)
        {
            world.Commands.Enqueue(new TalkOrder(person, npc) { Tick = world.Tick });
            Until(600, () => dialogue.PublishConversation()?.Npc == npc, $"no conversation opened, time {time}");
            game.Run(world, 60);
            Check.True(dialogue.PublishConversation()?.Npc == npc, "the conversation closed by itself");
            Check.Equal("Let me think about it.", string.Join("|", dialogue._opens[0].Choices.Select(c => c.Text)), "the game's own replies");
            world.Commands.Enqueue(new DialogueChoice(0) { Tick = world.Tick });
            Until(100, () => dialogue.PublishConversation() is null, "the conversation did not close");
            Check.Equal(TownGuides.Stage.Offering, guide.Stage, "stage after thinking about it");
            game.Run(world, 60);
        }

        // They go on, he comes along without asking again.
        var from = TownGuides.Players(world)[0].At;
        world.GiveOrder(person, TaskType.MoveCusOrdered, point: from + new System.Numerics.Vector3(600, 0, 0));
        Until(3000, () => System.Numerics.Vector3.Distance(TownGuides.Players(world)[0].At, from) > 400, "the player did not walk");
        Until(3000, () => Gap() < 100, "the guide did not come along");
        Check.Equal(until, guide.Until, "the end of the offer");

        var no = new AnswerGuide(npc, person, GuideAnswer.Decline) { Tick = world.Tick };
        Check.True(game.Commands.TryDecode(game.Commands.Encode(no)!, 0, out var read) && read is AnswerGuide { Answer: GuideAnswer.Decline }, "the answer cannot be read");
        world.Commands.Enqueue(no);
        game.Run(world, 5);
        Check.Equal(TownGuides.Stage.Leaving, guide.Stage, "stage after a no");
        Check.True(!dialogue.HasInterrupt(npc), "he still speaks of his offer");
        Check.True(guides.Body(world, game.Player) is not { } gone || gone.Cold.OrderQueue.Front?.Row != TaskType.StayCloseToTarget, "he still follows");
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

    static void Led(Game game)
    {
        using var world = game.NewWorld();
        var town = game.FindCave(world, CaveKind.Town, 5000001, c => c.Chambered);
        world.SystemOf<DigWork>()!.Caves = [town];
        world.SystemOf<DigWork>()!._checkTerrain = true;
        game.AddPlayer(world, town.Mouth - town.Forward * 3000);
        world.TellReady(false);
        var guides = world.SystemOf<TownGuides>()!;
        for (int i = 0; i < 300 && !guides._turns.ContainsKey(game.Player); i++) game.Run(world, 10);
        var turn = guides._turns[game.Player];
        turn.Next = 0;
        for (int i = 0; i < 600 && turn.Guide?.Stage != TownGuides.Stage.Offering; i++) game.Run(world, 10);
        Check.Equal(TownGuides.Stage.Offering, turn.Guide?.Stage, "stage of the guide");

        var person = TownGuides.Players(world)[0].Id;
        var body = guides.Body(world, game.Player)!.Value;
        var clan = world.Players.Of(game.Player)!;
        clan.Money = 5000;
        world.Commands.Enqueue(new AnswerGuide(body.Id, person, GuideAnswer.Lead) { Tick = world.Tick });
        game.Run(world, 5);
        Check.Equal(TownGuides.Stage.Leading, turn.Guide!.Stage, "stage after the pay");
        Check.True(clan.Money < 5000, "he was not paid");
        Check.True(!world.SystemOf<DialogueSystem>()!.HasInterrupt(body.Id), "he still speaks of his offer");

        // They follow him, and he takes them nearer.
        float before = Left();
        for (int i = 0; i < 40; i++)
        {
            if (guides.Body(world, game.Player) is { } now) world.GiveOrder(person, TaskType.MoveCusOrdered, point: now.At);
            game.Run(world, 30);
        }
        Check.True(Left() < before - 300, $"he did not lead: {before:0} away, then {Left():0}");

        float Left() => guides.Body(world, game.Player) is { } b ? System.Numerics.Vector2.Distance(new(b.At.X, b.At.Z), town.Mouth) : float.MaxValue;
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
