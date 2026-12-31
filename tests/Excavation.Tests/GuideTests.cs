using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Network;
using Meitou.Simulation.Player;

namespace Excavation.Tests;

/// The guides on the way: they talk, they answer, and some of them lie.
static class GuideTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("guide: talks on the way and answers", Road),
        ("guide: rests with those who rest", Rested),
        ("guide: an honest one is called a liar", g => Accused(g, lies: false)),
        ("guide: a shady one keeps his word", Rogue),
        ("guide: a liar is called out", g => Accused(g, lies: true)),
        ("guide: trap, a lair", g => Trapped(g, CaveKind.Hideout, TownGuides.Trick.Lair)),
        ("guide: trap, a den", g => Trapped(g, CaveKind.Den, TownGuides.Trick.Beasts)),
        ("guide: trap, a gang behind them", g => Trapped(g, CaveKind.Empty, TownGuides.Trick.Gang)),
        ("guide: trap, the purse", g => Trapped(g, CaveKind.Empty, TownGuides.Trick.Purse)),
        ("guide: how often they lie", Chance),
        ("guide: nobody saves him on the way", Killed),
        ("guide: saved on the way", Saved),
    ];

    /// They stand for two hours and a half. He does not walk to and fro, and does not complain each time.
    static void Rested(Game game)
    {
        using var trip = new Trip(game, liars: 0);
        trip.Pay();
        int apart = 0, all = 0, leaves = 0;
        bool away = false;
        double from = trip.World.GameHours;
        while (trip.World.GameHours < from + 2.5)
        {
            trip.Run(50);
            float gap = Vector3.Distance(trip.Him.At, trip.At);
            all++;
            if (gap > 220) apart++;
            if (gap > 300 != away && (away = !away)) leaves++;
            Check.True(gap < 700, $"he is {gap:0} away");
        }
        int fuss = trip.Said.Count(s => TownGuides.Left.Any(s.EndsWith)), again = trip.Said.Count(s => TownGuides.Again.Any(s.EndsWith));
        string seen = $"left {leaves} times, away {100 * apart / all}% of the time, complained {fuss} times, welcomed {again} times";
        Check.True(fuss is 1 or 2 && again <= fuss, seen);
        Check.True(leaves <= 6 && apart * 100 < all * 45, seen);
        // They walk again, and he leads at once.
        trip.Until(4000, () => trip.Turn.Guide!.Waiting && Vector3.Distance(trip.Him.At, trip.At) < 200, "he did not come back");
        var goal = TownGuides.Goal(trip.World, trip.Turn.Guide!)!.Mouth;
        float Left() => Vector2.Distance(new(trip.Him.At.X, trip.Him.At.Z), goal);
        float left = Left();
        var step = Vector2.Normalize(goal - new Vector2(trip.At.X, trip.At.Z)) * 150;
        trip.World.GiveOrder(trip.Person, TaskType.MoveCusOrdered, point: trip.At + new Vector3(step.X, 0, step.Y));
        trip.Follow(1500, () => Left() < left - 500, "he did not go on with them");
    }

    /// One trip: a town, a cave to be led into, and somebody 1500 from its mouth.
    sealed class Trip : IDisposable
    {
        public readonly Game Game;
        public readonly World World;
        public readonly TownGuides Guides;
        public readonly Cave? Trap;
        public readonly List<string> Said = [];
        public CharacterId Person => TownGuides.Players(World)[0].Id;
        public Vector3 At => TownGuides.Players(World)[0].At;
        public TownGuides.Turn Turn => Guides._turns[Game.Player];
        public PlayerFaction Clan => World.Players.Of(Game.Player)!;
        public (CharacterId Id, CharacterCold Cold, Vector3 At) Him => Guides.Body(World, Game.Player) ?? throw new TestFailed("the guide is gone");
        readonly Dictionary<CharacterId, string> _shown = [];

        public Trip(Game game, float liars, CaveKind? kind = null)
        {
            Game = game;
            World = game.NewWorld();
            Settings(World).Liars = liars;
            Trap = kind is { } k ? game.FindCave(World, k, 7000001, c => !CaveGuests.HasGuest(c) && c.Rooms.Length > 0) : null;
            var town = Town(game, World, Trap);
            var work = World.SystemOf<DigWork>()!;
            work.Caves = Trap is null ? [town] : [Trap, town];
            work._checkTerrain = true;
            var goal = Trap ?? town;
            game.AddPlayer(World, goal.Mouth - goal.Forward * (Trap is null ? 10000 : 1500));
            World.TellReady(false);
            ((ISnapshotSource)work).Publish(World); // the tests publish nothing, and without it those in the cave see out through the rock
            Guides = World.SystemOf<TownGuides>()!;
            Until(3000, () => Guides._turns.ContainsKey(game.Player) && (Trap is null || Trap.Populated), "no guide is due, or nobody settled the cave");
        }

        static Cave? _town;
        static Cave? _of;
        /// Looking for one takes long, and it is the same each time.
        static Cave Town(Game game, World world, Cave? near)
        {
            if (_town is { } known && (near is null || _of?.Seed == near.Seed)) return Copy(known);
            _of = near;
            return Copy(_town = game.FindCave(world, CaveKind.Town, 5000001, c => c.Chambered && (near is null || Vector2.Distance(c.Mouth, near.Mouth) is > 6000 and < 60000)));
        }

        static Cave Copy(Cave c) => new(c.Id, c.Seed, c.Kept, c.Mouth, c.Forward, c.Setback) { Kind = c.Kind, Accessible = true };

        public static DigSettings Settings(World world) => world.SystemOf<TownGuides>()!.Settings;

        public void Run(int ticks)
        {
            for (int i = 0; i < ticks; i += 5)
            {
                Game.Run(World, 5);
                foreach (var bubble in World.SystemOf<DialogueSystem>()!.PublishSpeech())
                    if (_shown.GetValueOrDefault(bubble.Speaker) != bubble.Text)
                    {
                        _shown[bubble.Speaker] = bubble.Text;
                        Said.Add($"{(World.Characters.Cold(bubble.Speaker.Slot)?.IsPlayer == true ? "P" : "G")}: {bubble.Text}");
                    }
            }
        }

        public void Until(int ticks, Func<bool> done, string problem, Func<string>? more = null)
        {
            for (int i = 0; i < ticks && !done(); i += 10) Run(10);
            Check.True(done(), problem + $" (stage {Guides._turns.GetValueOrDefault(Game.Player)?.Guide?.Stage}; said: {string.Join(" / ", Said.TakeLast(4))}){(done() ? "" : more?.Invoke())}");
        }

        public void Offer()
        {
            Turn.Next = 0;
            Until(6000, () => Turn.Guide?.Stage == TownGuides.Stage.Offering, "no offer");
        }

        public void Tell(GuideAnswer answer)
        {
            World.Commands.Enqueue(new AnswerGuide(Him.Id, Person, answer) { Tick = World.Tick });
            Run(5);
        }

        public void Pay()
        {
            Offer();
            Clan.Money = 5000;
            Tell(GuideAnswer.Lead);
            Check.Equal(TownGuides.Stage.Leading, Turn.Guide!.Stage, "stage after the pay");
            Check.True(Clan.Money < 5000 && Turn.Guide.Paid == 5000 - Clan.Money, "the pay");
        }

        public void Follow(int ticks, Func<bool> done, string problem, Func<string>? more = null) => Until(ticks, () =>
        {
            if (done()) return true;
            if (Guides.Body(World, Game.Player) is { } him && Vector3.Distance(him.At, At) > 80) World.GiveOrder(Person, TaskType.MoveCusOrdered, point: him.At);
            return false;
        }, problem, more);

        public void Dispose() => World.Dispose();
    }

    static void Road(Game game)
    {
        using var trip = new Trip(game, 0);
        trip.Pay();
        var guide = trip.Turn.Guide!;
        Check.Equal(0, guide.Trap, "an honest guide's trap");
        guide.Shady = false;
        trip.Said.Clear();
        float before = Left();
        trip.Follow(9000, () => guide.Chat >= 2 && guide.Step == 0, "he does not talk on the way");
        Console.WriteLine("     " + string.Join("\n     ", trip.Said));
        Check.True(trip.Said.Count(l => l.StartsWith("G")) >= 3 && trip.Said.Any(l => l.StartsWith("P")), "nobody answered him");
        Check.True(Left() < before - 300, "he did not lead the way");

        // Somebody has a question: he stops, and the window opens.
        var dialogue = trip.World.SystemOf<DialogueSystem>()!;
        for (int time = 1; time <= 2; time++)
        {
            trip.World.Commands.Enqueue(new TalkOrder(trip.Person, trip.Him.Id) { Tick = trip.World.Tick });
            trip.Until(900, () => dialogue.PublishConversation()?.Npc == trip.Him.Id, $"no conversation on the way, time {time}",
                () => $" order {trip.World.Characters.Cold(trip.Person.Slot)?.OrderQueue.Front?.Row}, his {trip.Him.Cold.OrderQueue.Front?.Row}, {Vector3.Distance(trip.Him.At, trip.At):0} apart");
            Check.Equal("Nothing. Go on.", string.Join("|", dialogue._opens[0].Choices.Select(c => c.Text)), "the replies on the way");
            var at = trip.Him.At;
            trip.Run(200);
            Check.True(Vector3.Distance(trip.Him.At, at) < 60, "he walked on in the middle of a talk");
            trip.World.Commands.Enqueue(new DialogueChoice(0) { Tick = trip.World.Tick });
            trip.Until(100, () => dialogue.PublishConversation() is null, "the conversation did not close");
            trip.Run(40); // he is ready for the next one within a second
        }
        trip.Said.Clear();
        trip.Tell(GuideAnswer.Far);
        trip.Run(20);
        Check.True(trip.Said.Any(l => l.Contains("of here")), "no distance: " + string.Join(" / ", trip.Said));
        trip.Tell(GuideAnswer.Life);
        trip.Run(20);
        Check.True(trip.Said.Count >= 2, "nothing about the town");
        trip.Tell(GuideAnswer.Lead);
        Check.Equal(guide.Paid, 5000 - trip.Clan.Money, "paid twice");
        // And goes on afterwards.
        float left = Left();
        trip.Follow(1500, () => Left() < left - 200, "he did not go on after the talk");

        var offers = (GuideOffers)trip.Guides.Publish(trip.World);
        trip.Until(60, () => (offers = (GuideOffers)trip.Guides.Publish(trip.World)).Offers.Length == 1, "nothing to answer on the way");
        Check.True(offers.Offers[0].Road, "the offer is not on the road");

        float Left() => Vector2.Distance(new(trip.Him.At.X, trip.Him.At.Z), trip.World.SystemOf<DigWork>()!.Caves[0].Mouth);
    }

    static void Rogue(Game game)
    {
        using var trip = new Trip(game, 0);
        trip.Offer();
        var guide = trip.Turn.Guide!;
        guide.Shady = true;
        Check.Equal(0, guide.Trap, "a rogue's trap");
        trip.Tell(GuideAnswer.Tell);
        Check.Equal(TownGuides.Stage.Offering, guide.Stage, "stage after asking a rogue to just tell");
        trip.Pay();
        trip.Follow(6000, () => guide.Chat >= 2 && guide.Step == 0, "he does not talk on the way");
        var topics = TownGuides.Topics(game.Player, trip.Turn.Count, guide).Select(t => t[0]).ToArray();
        Check.Equal(TownGuides.Suspicious.Length, topics.Intersect(TownGuides.Suspicious.Select(t => t[0])).Count(), "what he says like a liar");
        // What he knows is true all the same.
        trip.Tell(GuideAnswer.Far);
        trip.Run(20);
        Check.True(trip.Said.Any(l => l.Contains("of here")), "no distance: " + string.Join(" / ", trip.Said));
        trip.Follow(12000, () => guide.Stage != TownGuides.Stage.Leading, "he did not arrive");
        var town = trip.World.SystemOf<DigWork>()!.Caves[0];
        Check.Equal(guide.Town, town.Seed, "the town");
        Check.True(Vector2.Distance(new(trip.Him.At.X, trip.Him.At.Z), town.Mouth) < 250, "he left before the town");
        Check.True(trip.Said.Any(l => l.Contains("did you think I would rob you")), "his last words: " + string.Join(" / ", trip.Said.TakeLast(3)));
        Check.Equal(guide.Paid, 5000 - trip.Clan.Money, "the pay");
        Console.WriteLine("     " + string.Join("\n     ", trip.Said));
    }

    static void Accused(Game game, bool lies)
    {
        using var trip = new Trip(game, lies ? 100 : 0, lies ? CaveKind.Empty : null);
        trip.Offer();
        var guide = trip.Turn.Guide!;
        Check.Equal(lies, guide.Trap != 0, "a liar");
        Check.True(!lies || guide.Shady, "a liar who does not talk like one");
        if (lies)
        {
            trip.Tell(GuideAnswer.Tell);
            Check.Equal(TownGuides.Stage.Offering, guide.Stage, "stage after asking a liar to just tell");
            Check.True(Areas() == 0, "a liar marked a town");
        }
        trip.Pay();
        long money = trip.Clan.Money;
        trip.Run(200);
        trip.Tell(GuideAnswer.Accuse);
        Check.Equal(TownGuides.Stage.Leaving, guide.Stage, "stage after the accusation");
        Check.Equal(lies ? 5000 : money, trip.Clan.Money, "the money");
        Check.Equal(lies ? 0 : 1, Areas(), "areas marked");
        Check.True(!trip.World.SystemOf<DialogueSystem>()!.HasInterrupt(trip.Him.Id), "he can still be asked");

        int Areas() => trip.World.SystemOf<Rumours>()!._heard.GetValueOrDefault(game.Player)?.Areas.Count ?? 0;
    }

    static void Trapped(Game game, CaveKind kind, TownGuides.Trick trick)
    {
        using var trip = new Trip(game, 100, kind);
        trip.Offer();
        var guide = trip.Turn.Guide!;
        Check.Equal(trip.Trap!.Seed, guide.Trap, "the cave he has in mind");
        if (trick is TownGuides.Trick.Gang or TownGuides.Trick.Purse) guide.Trick = trick; // the dice choose between these two
        Check.Equal(trick, guide.Trick, "the trick");
        trip.Pay();
        int pay = guide.Paid;
        trip.Follow(9000, () => guide.Stage != TownGuides.Stage.Leading, "he did not reach the cave", Where);
        Check.Equal(trick, guide.Trick, "the trick at the mouth" + (guide.Trick == trick ? "" : Where()));
        // Those who live there may come out by themselves; the others wait. They may also be done with him before the end.
        var id = trip.Him.Id;
        var tags = trip.Trap.Groups.Select(g => g.Tag).ToArray();
        bool after = AfterHim();
        for (int i = 0; i < 60; i++)
        {
            trip.Run(5);
            after |= AfterHim();
        }
        if (trick is TownGuides.Trick.Gang or TownGuides.Trick.Purse) Check.Equal(TownGuides.Stage.Luring, guide.Stage, "stage with everybody still outside");
        var gang = trip.World.Platoons.FindByTag(game.Mod, TownGuides.GangTag(game.Player));
        Check.Equal(trick == TownGuides.Trick.Gang, gang is not null, "a gang");
        if (gang is not null) Check.True(Vector2.Distance(gang.Position, new(trip.At.X, trip.At.Z)) > 600, "the gang is in sight");

        var room = trip.Trap.Rooms.MaxBy(r => Vector2.Distance(new(r.X, r.Z), trip.Trap.Mouth));
        Check.True(TownGuides.IsDeep(trip.Trap, room), "the last room is not deep");
        // The test's ground is the surface: nobody can stand in a cave for longer than it takes to look, so the guide is told where they are.
        if (guide.Stage == TownGuides.Stage.Luring)
        {
            var him = trip.Him;
            if (trick == TownGuides.Trick.Purse) him.At = room + new Vector3(20, 0, 0);
            trip.Guides.Lure(trip.World, game.Player, trip.Turn, guide, him, [(trip.Person, room)], trip.Trap);
        }
        Check.Equal(TownGuides.Stage.Leaving, guide.Stage, "stage after the trap");
        Check.True(trip.World.Characters.Cold(id.Slot) is { Inventory: { } pocket }
            && pocket.All().Where(i => i.ItemFunction == Meitou.Simulation.Player.PlayerSystem.MoneyFunction).Sum(i => i.Quantity * game.Data.Items!.Info(i.Record)!.Value) >= pay, "the pay is not in his pocket");
        Console.WriteLine("     " + string.Join("\n     ", trip.Said.TakeLast(4)));
        if (trick == TownGuides.Trick.Purse)
        {
            // He runs for it: a walk is 17 a second.
            trip.Run(60);
            var start = trip.World.Characters.Next[id.Slot].Position;
            trip.Run(60);
            float pace = Vector3.Distance(trip.World.Characters.Next[id.Slot].Position, start) / 2;
            Check.True(pace > 45, $"he strolls away, {pace:0} a second");
            // And does not come back.
            float From() => trip.Guides.Body(trip.World, game.Player) is { } him ? Vector3.Distance(him.At, trip.At) : float.MaxValue;
            float most = 0;
            for (int i = 0; i < 40; i++)
            {
                trip.Run(50);
                Check.True(From() > most - 400, $"he comes back: {most:0} away, and then {From():0}");
                most = Math.Max(most, From());
            }
            Check.True(most > 2500, $"he stopped {most:0} away");
            return;
        }
        if (trick is TownGuides.Trick.Lair or TownGuides.Trick.Beasts)
        {
            // Those who live there may go for him too.
            if (!after && !AfterHim()) Check.True(trip.Guides.TurnOn(trip.World, tags, id, trip.World.Characters.Next[id.Slot].Position), "nobody there could turn on him");
            Check.True(after || AfterHim(), "nobody goes for him");
        }
        if (gang is null) return;
        Check.True(trip.Turn.Hunting, "the gang does not come");
        float far = Vector2.Distance(gang.Position, trip.Trap.Mouth);
        trip.Until(3000, () => Near() < far - 300, $"the gang stays where it is, {far:0} away");
        trip.Turn.GangUntil = trip.World.GameHours;
        trip.Run(60);
        Check.True(trip.Turn.GangUntil == 0 && !gang.Held && !gang.ModTags.ContainsKey(game.Mod), "the gang still belongs to the mod");

        string Where()
        {
            var cave = trip.Trap!;
            if (trip.Guides.Body(trip.World, game.Player) is not { } him) return "\n     he is gone";
            return $"\n     them {trip.At}, him {him.At}, mouth {cave.Mouth}, room {cave.Rooms[^1]}, holds {cave.Holds(trip.At)}, floor {cave.FloorAt(trip.At.X, trip.At.Z)}, "
                + $"order {him.Cold.OrderQueue.Front?.Row} {him.Cold.OrderQueue.Front?.Point}, runs {him.Cold.Running?.Row}, talks {Rumours.Talks(trip.World.Characters, him.Id.Slot)}, waiting {guide.Waiting}, "
                + $"groups {cave.Groups.Count} {cave.Who}, them down {trip.World.Characters.Cold(trip.Person.Slot)?.Medical?.Incapacitated}, "
                + $"hostile {game.Data.Relations.IsHostile(game.Data.FactionIndex(Residents.DustFaction), game.Player)}";
        }

        float Near() => trip.World.Squads.Find(gang.SquadId)?.Members.Where(m => trip.World.Characters.TryResolveNext(m, out _))
            .Select(m => trip.World.Characters.Next[m.Slot].Position).Min(p => Vector2.Distance(new(p.X, p.Z), trip.Trap!.Mouth)) ?? float.MaxValue;

        bool AfterHim() => tags.Select(t => trip.World.Platoons.FindByTag(game.Mod, t)).SelectMany(p => trip.World.Squads.Find(p?.SquadId ?? -1)?.Members ?? [])
            .Any(m => trip.World.Characters.TryResolveNext(m, out int s) && trip.World.Characters.Cold(s)?.OrderQueue.Front is { Row: TaskType.FocusedMeleeAttack } o && o.Target == id);
    }

    /// The road has no mercy on a guide: dead, he is nobody's guide any more, and the pay is on him.
    static void Killed(Game game)
    {
        using var trip = new Trip(game, 0);
        trip.Pay();
        var him = trip.Him;
        var platoon = trip.World.Platoons.FindByTag(game.Mod, TownGuides.Tag(game.Player))!;
        var body = trip.World.SystemOf<Meitou.Simulation.Bodies.BodySystem>()!;
        var context = new Meitou.Simulation.Bodies.MedicalContext(body.Constants, body.Options, him.Cold.Race!);
        for (int i = 0; i < 400 && him.Cold.DiedTick < 0; i++)
        {
            him.Cold.Medical!.ApplyHit(i % him.Cold.Medical.Parts.Count, new(60, 60, 0), context);
            trip.Run(5);
        }
        Check.True(him.Cold.DiedTick >= 0, "he does not die");
        trip.Until(200, () => trip.Turn.Guide is null, "a dead guide still leads");
        Check.True(!platoon.Held && !platoon.ModTags.ContainsKey(game.Mod), "the dead one still belongs to the mod");
        Check.True(trip.Turn.Next > trip.World.GameHours, "the next one comes at once");
        Check.True(him.Cold.Inventory!.All().Where(i => i.ItemFunction == PlayerSystem.MoneyFunction).Sum(i => i.Quantity * game.Data.Items!.Info(i.Record)!.Value) >= 5000 - trip.Clan.Money, "the pay is not on him");
    }

    static void Chance(Game game)
    {
        using var trip = new Trip(game, 0, CaveKind.Empty);
        var population = trip.World.SystemOf<Meitou.Simulation.Population.PopulationSystem>()!;
        var from = new Vector2(trip.At.X, trip.At.Z);
        Check.Equal(0, Lies(0), "lies at 0");
        Check.Equal(400, Lies(100), "lies at 100");
        Check.True(Lies(25) is > 60 and < 140, $"lies at 25: {Lies(25)} of 400");
        Trip.Settings(trip.World).Liars = 100;
        trip.Trap!.Known[game.Player] = "";
        Check.Equal(0, Lies(100), "lies with a cave they know");
        trip.Trap.Known.Clear();
        trip.Trap.Owner = game.Player;
        Check.Equal(0, Lies(100), "lies with a cave of a player");

        int Lies(float percent)
        {
            Trip.Settings(trip.World).Liars = percent;
            return Enumerable.Range(0, 400).Count(n => trip.Guides.PickTrap(trip.World, population.Data, trip.World.SystemOf<DigWork>()!, game.Player, n, from) is not null);
        }
    }

    static void Saved(Game game)
    {
        using var trip = new Trip(game, 100, CaveKind.Empty);
        trip.Pay();
        var guide = trip.Turn.Guide!;
        trip.Follow(6000, () => guide.Chat > 0 || guide.Said != 0, "he said nothing");
        (trip.Turn.GangUntil, trip.Turn.Hunting) = (77, true);
        // The factions may have other numbers after an import: he and his gang are still found.
        var his = trip.World.Platoons.FindByTag(game.Mod, TownGuides.Tag(game.Player))!;
        trip.Guides.Renumber(trip.World, f => f + 1);
        Check.True(trip.Guides._turns.ContainsKey(game.Player + 1) && trip.World.Platoons.FindByTag(game.Mod, TownGuides.Tag(game.Player + 1)) == his, "he was lost under the new number");
        trip.Guides.Renumber(trip.World, f => f - 1);
        using var file = new MemoryStream();
        trip.Guides.Write(file);
        file.Position = 0;
        var read = new TownGuides(game.Mod, new());
        read.Read(file);
        Check.Equal(Hash(trip.Guides), Hash(read), "what was read");
        Check.Equal(guide.Trap, read._turns[game.Player].Guide!.Trap, "the trap");
        Check.Equal(file.Length, file.Position, "read to the end");

        // As 1.8.2 wrote it.
        using var old = new MemoryStream();
        using (var w = new BinaryWriter(old, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(1); w.Write(1);
            w.Write(game.Player); w.Write(12.5); w.Write(3); w.Write(true);
            w.Write(guide.Town); w.Write((byte)TownGuides.Stage.Leading); w.Write(60.0); w.Write(0.0); w.Write(true);
        }
        old.Position = 0;
        var before = new TownGuides(game.Mod, new());
        before.Read(old);
        Check.True(before._turns[game.Player] is { Next: 12.5, Count: 3, GangUntil: 0, Guide: { Trap: 0, Waiting: true, Stage: TownGuides.Stage.Leading, Until: 60 } }, "a trip from 1.8.2");

        var question = new AnswerGuide(trip.Him.Id, trip.Person, GuideAnswer.Accuse) { Tick = trip.World.Tick };
        Check.True(game.Commands.TryDecode(game.Commands.Encode(question)!, 0, out var sent) && sent is AnswerGuide { Answer: GuideAnswer.Accuse }, "the accusation cannot be read");

        static ulong Hash(TownGuides guides)
        {
            var h = new StateHasher();
            guides.Hash(ref h);
            return h.Value;
        }
    }
}
