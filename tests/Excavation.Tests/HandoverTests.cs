using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Replication;

namespace Excavation.Tests;

/// A clan gives its base to another. The orders take the way of a connected player's: written, read and let through by the server's gate.
static class HandoverTests
{
    public static readonly (string, Action<Game>)[] All =
    [
        ("handover: an accepted offer moves the joined digs and what stands in them", g => With(g, Accepted)),
        ("handover: an outpost inside the base goes along whole", g => With(g, WholeOutpost)),
        ("handover: declined, withdrawn, run out and changed", g => With(g, NotAccepted)),
        ("handover: nobody gives or takes what is not theirs", g => With(g, NotTheirs)),
        ("handover: an admin gives any dig, and nobody can pose as one", g => With(g, Admins)),
        ("handover: not in the middle of a raid", g => With(g, Raid)),
        ("handover: digs follow an outpost the game gives away", g => With(g, GivenByTheGame)),
        ("handover: who joins a clan brings the digs", g => With(g, Joined)),
        ("handover: survives saving and loading", g => With(g, Saved)),
    ];

    /// Digs 1 and 2 are joined and 3 stands apart, all Ana's; 4 is Bia's. A house stands in 1 with a bed in it, and another one outside.
    sealed class Place(Game game, World world, int ana, int bia, int carl, int[] seats)
    {
        public readonly Game Game = game;
        public readonly World World = world;
        public readonly int Ana = ana, Bia = bia, Carl = carl, AnaSeat = seats[0], BiaSeat = seats[1], CarlSeat = seats[2];
        public BuildSite House = null!, Bed = null!, Outside = null!;
        public DigWork Work => World.SystemOf<DigWork>()!;
        readonly CommandGate _gate = new(new CommandWire(game.Commands));

        public void Say(int seat, SimCommand order, bool admin = false)
        {
            Check.True(Game.Commands.TryDecode(Game.Commands.Encode(order with { Tick = World.Tick })!, seat, out var read), $"{order} cannot be read");
            if (_gate.Admit(World, read!, admin, out var admitted) == CommandVerdict.Accepted) World.Commands.Enqueue(admitted);
            Game.Run(World, 3);
        }

        string N(int faction) => faction == Ana ? "A" : faction == Bia ? "B" : faction == Carl ? "C" : "-";

        public string Digs => string.Concat(Work._digs.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => N(d.Owner)));
        public string Sites => N(House.Owner) + N(Bed.Owner) + N(Outside.Owner);
        public int Offer => Work.Offers.Length == 0 ? 0 : Work.Offers[^1].Id;
        public Dig Dig(string id) => Work._digs.First(d => d.Id == id);

        public BuildSite Build(string id, Vector2 at, float y, string? parent = null)
        {
            var site = new BuildSite
            {
                Id = id, Record = Game.Db.OfType(FcsRecordType.Building).First(r => r.Name.Contains("Shack", StringComparison.OrdinalIgnoreCase)).StringId, Name = id, Position = new(at.X, y, at.Y),
                Parent = parent, Owner = Ana, Materials = [], Complete = true,
            };
            Work._fitted.Add(id);
            World.Buildings.Add(site);
            return site;
        }
    }

    static void With(Game game, Action<Place> test)
    {
        int first = game.Data.Relations.Count;
        foreach (var (id, name) in new[] { ("clan_1", "Ana"), ("clan_2", "Bia"), ("clan_3", "Carl") }) game.Data.Relations.AddClan(id, name);
        using var world = game.NewWorld();
        int[] seats = [.. Enumerable.Range(first, 3).Select(f => world.Players.AddSeat(world.Players.AddFaction(f)).Id)];
        world.TellReady(false);
        var p = new Place(game, world, first, first + 1, first + 2, seats);
        var cave = game.FindCave(world, CaveKind.Empty, 7000001);
        var side = new Vector2(-cave.Forward.Y, cave.Forward.X);
        Dig At(string id, float along, int owner) => game.DigDown(id, cave.Mouth + side * along, cave.Forward, owner) ?? throw new TestFailed("nothing to dig");
        var one = At("1", 1500, p.Ana);
        Dig two = one;
        for (float gap = 900; gap > 0 && !DigWork.Meets(one.Plan, two.Plan) || two == one; gap -= 20) two = At("2", 1500 + gap, p.Ana);
        p.Work._digs.AddRange([one, two, At("3", 4500, p.Ana), At("4", 6500, p.Bia)]);
        p.Work._lastId = 4;
        var middle = one.Plan.ToMap(new((one.Plan.Shape.Start + one.Plan.Shape.End) / 2, 0));
        p.House = p.Build("house", middle, one.FloorAt(middle));
        p.Bed = p.Build("bed", middle, one.FloorAt(middle) + 20, "house");
        var far = cave.Mouth - side * 3000;
        p.Outside = p.Build("outside", far, game.Height(far));
        game.Run(world, 3);
        test(p);
        game.Run(world, 70);
    }

    static void Accepted(Place p)
    {
        p.Dig("2").Ordered = true;
        p.Say(p.AnaSeat, new GiveBase("2", p.Bia) { Tick = 0 });
        Check.Equal("AAAB AAA", $"{p.Digs} {p.Sites}", "before the answer");
        Check.Equal((2, 1), (p.Work.Offers[0].Digs, p.Work.Offers[0].Buildings), "what is offered");
        p.Say(p.BiaSeat, new AnswerBase(p.Offer, BaseAnswer.Accept) { Tick = 0 });
        Check.Equal("BBAB BBA", $"{p.Digs} {p.Sites}", "after the answer");
        Check.Equal(0, p.Offer, "open offers");
        Check.True(!p.Dig("2").Ordered, "the new owner's people were sent to dig");
        p.Say(p.AnaSeat, new GiveUpDig("2") { Tick = 0 });
        Check.Equal(4, p.Work._digs.Count, "digs after Ana tried to fill in what she gave");
        p.Say(p.BiaSeat, new GiveUpDig("2") { Tick = 0 });
        Check.Equal(3, p.Work._digs.Count, "digs after Bia filled in one she got");
    }

    static void WholeOutpost(Place p)
    {
        var reg = p.World.Buildings;
        var town = reg.AddTown(p.House.Position, p.Ana, "Inside");
        (p.House.Town, p.Bed.Town) = (town.Number, town.Number);
        p.Say(p.AnaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        p.Say(p.BiaSeat, new AnswerBase(p.Offer, BaseAnswer.Accept) { Tick = 0 });
        Check.Equal("BBAB BBA", $"{p.Digs} {p.Sites}", "the base");
        Check.Equal(p.Bia, town.Owner, "the owner of the outpost");
        // The same outpost with a building outside: only what stands in the base goes.
        (p.Outside.Owner, p.Outside.Town) = (p.Bia, town.Number);
        p.Say(p.BiaSeat, new GiveBase("1", p.Carl) { Tick = 0 });
        p.Say(p.CarlSeat, new AnswerBase(p.Offer, BaseAnswer.Accept) { Tick = 0 });
        Check.Equal("CCAB CCB", $"{p.Digs} {p.Sites}", "the base given on");
        Check.Equal(p.Bia, town.Owner, "the owner of an outpost that is partly outside");
    }

    static void NotAccepted(Place p)
    {
        void Same(string what) => Check.Equal("AAAB AAA 0", $"{p.Digs} {p.Sites} {p.Offer}", what);
        p.Say(p.AnaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        int old = p.Offer;
        p.Say(p.BiaSeat, new AnswerBase(old, BaseAnswer.Decline) { Tick = 0 });
        Same("declined");
        p.Say(p.BiaSeat, new AnswerBase(old, BaseAnswer.Accept) { Tick = 0 });
        Same("accepted after declining");
        p.Say(p.AnaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        old = p.Offer;
        p.Say(p.AnaSeat, new AnswerBase(old, BaseAnswer.Withdraw) { Tick = 0 });
        p.Say(p.BiaSeat, new AnswerBase(old, BaseAnswer.Accept) { Tick = 0 });
        Same("withdrawn");
        p.Say(p.AnaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        old = p.Offer;
        p.Say(p.AnaSeat, new GiveBase("1", p.Carl) { Tick = 0 });
        Check.Equal(1, p.Work.Offers.Length, "a new offer takes the place of the last one");
        p.Say(p.BiaSeat, new AnswerBase(old, BaseAnswer.Accept) { Tick = 0 });
        Check.Equal("AAAB AAA", $"{p.Digs} {p.Sites}", "the replaced offer");
        p.Build("new", new(p.House.Position.X + 20, p.House.Position.Z), p.House.Position.Y);
        p.Say(p.CarlSeat, new AnswerBase(p.Offer, BaseAnswer.Accept) { Tick = 0 });
        Same("accepted after something was built in it");
        p.Say(p.AnaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        old = p.Offer;
        p.Work.Offers = [p.Work.Offers[0] with { Until = p.World.Tick + 2 }];
        p.Game.Run(p.World, 5);
        p.Say(p.BiaSeat, new AnswerBase(old, BaseAnswer.Accept) { Tick = 0 });
        Same("run out");
    }

    static void NotTheirs(Place p)
    {
        p.Say(p.BiaSeat, new GiveBase("1", p.Carl) { Tick = 0 });
        p.Say(p.BiaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        p.Say(p.AnaSeat, new GiveBase("1", p.Ana) { Tick = 0 });
        p.Say(p.AnaSeat, new GiveBase("99", p.Bia) { Tick = 0 });
        p.Say(p.AnaSeat, new GiveBase("1", 3) { Tick = 0 });
        p.Say(p.AnaSeat, new GiveBase("1", int.MaxValue) { Tick = 0 });
        p.Say(p.AnaSeat, new GiveBase("1", -1) { Tick = 0 });
        Check.Equal(0, p.Offer, "offers that should not be");
        p.Say(p.AnaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        foreach (int seat in new[] { p.CarlSeat, p.AnaSeat })
        {
            p.Say(seat, new AnswerBase(p.Offer, BaseAnswer.Accept) { Tick = 0 });
            p.Say(seat, new AnswerBase(p.Offer, BaseAnswer.Decline) { Tick = 0 });
        }
        p.Say(p.BiaSeat, new AnswerBase(p.Offer, BaseAnswer.Withdraw) { Tick = 0 });
        Check.True(p.Offer > 0, "somebody else answered the offer");
        Check.Equal("AAAB AAA", $"{p.Digs} {p.Sites}", "the owners");
    }

    static void Admins(Place p)
    {
        p.Say(p.CarlSeat, new GiveBase("1", p.Carl, Admin: true) { Tick = 0 });
        Check.Equal("AAAB AAA", $"{p.Digs} {p.Sites}", "after somebody posed as an admin");
        p.Say(p.CarlSeat, new GiveBase("1", p.Bia, Admin: true) { Tick = 0 }, admin: true);
        Check.Equal("BBAB BBA", $"{p.Digs} {p.Sites}", "after an admin gave Ana's base to Bia");
        // Nobody's digs, and what the clan that should have them built inside.
        (p.Dig("1").Owner, p.Dig("2").Owner) = (-1, -1);
        p.Say(p.CarlSeat, new GiveBase("2", p.Bia, Admin: true) { Tick = 0 }, admin: true);
        Check.Equal("BBAB BBA", $"{p.Digs} {p.Sites}", "after an admin gave digs of nobody");
    }

    static void Raid(Place p)
    {
        p.Dig("4").OpenWall(new("2", p.Ana, default, new(0, 1, 2), 1, []));
        p.Say(p.AnaSeat, new GiveBase("1", p.Carl) { Tick = 0 });
        Check.Equal(0, p.Offer, "offers of a base that is broken into");
        p.Say(p.BiaSeat, new GiveBase("1", p.Carl, Admin: true) { Tick = 0 }, admin: true);
        Check.Equal("CCAB CCA", $"{p.Digs} {p.Sites}", "the owners");
        Check.Equal(p.Carl, p.Dig("4").Breakthrough!.Defender, "who can seal the breach");
    }

    static void GivenByTheGame(Place p)
    {
        var town = p.World.Buildings.AddTown(p.House.Position, p.Ana, "Inside");
        (p.House.Town, p.Bed.Town) = (town.Number, town.Number);
        var other = p.Build("other", new(p.House.Position.X + 20, p.House.Position.Z), p.House.Position.Y);
        void Give(int from, int to) => PropertyTransfers.Give(p.World, PropertyScope.Of(p.World, PropertyRef.Outpost(town.Number), from)!, to);
        Give(p.Ana, p.Bia);
        Check.Equal("AAAB BBA", $"{p.Digs} {p.Sites}", "something of Ana's still stands in the base");
        Give(p.Bia, p.Ana);
        other.Town = town.Number;
        Give(p.Ana, p.Bia);
        Check.Equal("BBAB BBA", $"{p.Digs} {p.Sites}", "the whole outpost was given");
    }

    static void Joined(Place p)
    {
        p.Say(p.AnaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        PropertyTransfers.TransferAll(p.World, p.Ana, p.Carl);
        Check.Equal("CCCB CCC", $"{p.Digs} {p.Sites}", "the owners");
        Check.Equal(0, p.Offer, "offers of the clan that was left");
    }

    static void Saved(Place p)
    {
        p.Say(p.AnaSeat, new GiveBase("1", p.Bia) { Tick = 0 });
        p.Say(p.BiaSeat, new AnswerBase(p.Offer, BaseAnswer.Accept) { Tick = 0 });
        p.Say(p.AnaSeat, new GiveBase("3", p.Bia) { Tick = 0 });
        var save = p.Game.ModData(p.World);
        using var loaded = p.Game.NewWorld();
        p.Game.Restore(loaded, save);
        loaded.TellReady(true);
        p.Game.Run(loaded, 30);
        var work = loaded.SystemOf<DigWork>()!;
        Check.Equal($"{p.Bia} {p.Bia} {p.Ana} {p.Bia}", string.Join(" ", work._digs.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => d.Owner)), "the owners");
        Check.Equal(0, work.Offers.Length, "offers after loading");
    }
}
