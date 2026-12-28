using System.Globalization;
using System.Numerics;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Network;
using Meitou.Simulation.Population;

namespace Excavation;

/// What the people of a town dug a room for.
enum RoomUse : byte { Home, Workshop, Shop, Guards, Study, Hive, Yard, Machines }

/// To the leader of a town: what they need, here it is, how they are doing, and what to dig next.
public enum CouncilAsk : byte { Need, Give, State, Home, Workshop, Shop, Guards, Study, Hive, Yard, Machines, Protect, Tribute }
public sealed record AskCouncil(CharacterId Npc, CharacterId By, CouncilAsk Ask) : SimCommand;
/// What the researchers of a town should take up next: a say earned by helping it.
public sealed record ChooseStudy(CharacterId Npc, CharacterId By, byte Study) : SimCommand;
/// Which room of a town should be improved next: a say as well.
public sealed record ImproveRoom(CharacterId Npc, CharacterId By, string Room) : SimCommand;
/// Goods given to a town, or bought from it where Count is below 0. For food, Count is in meals.
public sealed record TradeWithTown(CharacterId Npc, CharacterId By, byte Good, int Count) : SimCommand;

/// The leaders who can be spoken to. Next: the room that comes next, or -1 while there is nothing to choose. Voices: the factions who earned a say in it.
sealed record Council(CharacterId Npc, string Town, string Item, int Left, int Next, int[] Voices)
{
    public TownNumbers Numbers { get; init; } = new();
    /// By Good: how many there are, what one costs and how many they would sell.
    public int[] Stock { get; init; } = new int[TownEconomy.Kinds];
    public int[] Prices { get; init; } = new int[TownEconomy.Kinds];
    public int[] ForSale { get; init; } = new int[TownEconomy.Kinds];
    public (int Faction, int Trust)[] Trust { get; init; } = [];
    /// The clan that protects it, or -1, and the cats put by for them.
    public int Protector { get; init; } = -1;
    public int Tribute { get; init; }
    /// By Study: how much of it is done, in hundredths. Studying: which one they are at, or -1; Stuck: they have no study room, no researcher or no books.
    public int[] Studied { get; init; } = new int[TownStudies.Count];
    public int Studying { get; init; } = -1;
    public StudyLack Lack { get; init; }
    /// The rooms in the order they were dug. Done: hundredths of what they are at, digging or improving, or -1. Points: what the level of the town is counted from.
    public RoomTold[] Rooms { get; init; } = [];
    public int Points { get; init; }
    /// What its store of tools holds, and in hundredths how far the smith is with the next one.
    public ToolsTold Tools { get; init; }
    public DefenceTold Defence { get; init; } = new(0, 0, 0, 0, "", 0, 0, 0, false, GuardPost.Door, false, false, []);
    /// By TownLevels.Peoples: how many live there, and what their room still takes.
    public (int Living, PeopleLack Lack)[] Peoples { get; init; } = new (int, PeopleLack)[TownLevels.Peoples.Length];
}
/// Threat, Who, Size, Hours and Price are of the attack they know of; Who is empty without one.
sealed record DefenceTold(int Guards, int Armed, int Might, int Threat, string Who, int Size, int Hours, int Price, bool Here, GuardPost Post, bool Alarm, bool Gated, PastTold[] Past, Toll Kind = Toll.Cats, bool Asking = false, bool Haggled = false, CharacterId Asker = default)
{
    internal bool Same(DefenceTold o) => this with { Past = o.Past } == o && Past.AsSpan().SequenceEqual(o.Past);
}
readonly record struct ToolsTold(int Pickaxes, int Weapons, Making Making, int Done);
readonly record struct PastTold(int Days, string Who, RaidEnd End, int Dead);
readonly record struct RoomTold(string Id, RoomUse Use, int Level, int Done, RoomLack Lack);
/// What keeps a town from finding things out.
enum StudyLack : byte { None, Room, People, Books }
/// Deaths: from hunger, and in how many hours the next one, or -1. Food and what comes and goes in a day are in tenths of a meal. Hungry: whole days on less than a day of food. Caravan: hours until the next one.
readonly record struct TownNumbers(int People, int Away, int Eaten, int Grown, int Hungry, int Caravan, bool Came, int Rooms, int MostRooms, bool Digging, int Deaths, int NextDeath);
sealed record Councils(Council[] All);
/// The people of the towns, for the window: Level is of 100 at what they do now.
sealed record Neighbour(string Name, string Race, Job Job, int Level, Vocation Gift, Vocation Second, Vocation Weak);
sealed record Census((CharacterId Npc, int Stamp, Neighbour[] People)[] Towns);

/// The leader of an underground town asks for what the next room takes. A town alone gathers it in time; who brings it makes the town grow sooner,
/// and earns a say in what is dug next. All of it goes through a conversation, and all the state is kept with the posts of the town.
sealed class TownCouncil(string mod, DigSettings settings) : ISnapshotSource
{
    internal const string Leader = "leader", Talk = "town-leader-excavation.mod", TalkLine = "town-leader-line-excavation.mod", TalkLater = "town-leader-later-excavation.mod";
    const string BuildingMaterials = "580-gamedata.base", Fabrics = "584-gamedata.base";
    const float Asking = 250;
    const double Enough = 0.999; // a say earned in parts
    static readonly string[] Goods = [BuildingMaterials, Pickaxe.IronPlate, Fabrics, Pickaxe.IronPlate, BuildingMaterials, BuildingMaterials, Pickaxe.IronPlate, Pickaxe.IronPlate]; // by the use of the room

    readonly Dictionary<Cave, (CharacterId Id, long Seen)> _leaders = [];
    Councils _published = new([]);
    long _told = -1;

    internal static void Install(ModContext c, DigSettings settings)
    {
        c.AddSystem("town-council", _ => new TownCouncil(c.Id, settings), SystemAnchor.AfterPart(StandardParts.Combat));
        c.RegisterCommand("ask-council", AskCodec, (world, ask) => DigWork.Seat(world, ask) is { } seat && DigWork.MayOrder(world, seat, ask.By));
        c.RegisterCommand("choose-study", StudyCodec, (world, choice) => DigWork.Seat(world, choice) is { } seat && DigWork.MayOrder(world, seat, choice.By));
        c.RegisterCommand("improve-room", ImproveCodec, (world, choice) => DigWork.Seat(world, choice) is { } seat && DigWork.MayOrder(world, seat, choice.By));
        c.RegisterCommand("trade-with-town", TradeCodec, (world, trade) => DigWork.Seat(world, trade) is { } seat && DigWork.MayOrder(world, seat, trade.By));
        c.RegisterSnapshotExtra("councils", CouncilsCodec);
        c.AddSystem("town-census", _ => new TownCensus(), SystemAnchor.AfterPart(StandardParts.Combat));
        c.RegisterSnapshotExtra("town-census", TownCensus.Codec);
        c.AddUi(new CouncilUi());
        ColonyDesk.Install(c, settings);
        Families.Install(c);
        TownScreen.Install(c);
    }

    #region State of a town

    internal static RoomUse UseOf(Cave cave, Dig room) => cave.Growth.Uses.GetValueOrDefault(room.Id);

    internal static bool Has(Cave cave, IEnumerable<Dig> rooms, RoomUse use) => rooms.Any(r => r.Finished && UseOf(cave, r) == use);

    /// A room is done: what comes next, and what it takes.
    internal static void Plan(Cave cave, Dig[] rooms)
    {
        cave.Growth.Forget();
        if (rooms.Length >= DigWork.MostRooms(cave) && !DigWork.CanGrow(cave)) return;
        // What there is least of; which one of those, each town has its own mind.
        int next = Enumerable.Range(0, 5).Concat(TownLevels.Peoples.Where(p => TownLevels.LackOf(cave, p) == PeopleLack.None).Select(p => (int)p)).OrderBy(u => rooms.Count(r => (int)UseOf(cave, r) == u)).ThenBy(u => (u + (cave.Seed & 0xffff)) % 8).First();
        (cave.Growth.Next, cave.Growth.AskItem) = ((RoomUse)next, next);
        cave.Growth.AskLeft = cave.Growth.AskMost = Math.Min(12, 4 + 2 * rooms.Length);
    }

    internal static void Earn(Cave cave, int faction, double part)
    {
        cave.Growth.Voices[faction] = cave.Growth.Voices.GetValueOrDefault(faction) + part;
    }

    /// Pickaxes come first: without them nobody digs.
    static (string Item, int Left) Need(Cave cave, DigWork digs) =>
        digs.MissingPickaxes(cave) is > 0 and var bare ? (Pickaxe.Item, bare)
        : cave.Growth.AskLeft is >= 1 and var left ? (Goods[Math.Clamp(cave.Growth.AskItem, 0, Goods.Length - 1)], left) : ("", 0);

    static bool Starving(Cave cave) => cave.Growth.Counted is not null && (cave.Growth.Hungry > 0 || cave.Growth.Away > 0);

    static bool Waits(Cave cave, DigWork digs) => cave.Growth.Next is not null && digs.RoomsOf(cave).All(r => r.Finished);

    #endregion

    /// The leader is there and can be spoken to.
    internal void Seen(World world, Cave cave, CharacterId id)
    {
        _leaders[cave] = (id, world.Tick);
        if (world.Characters.Cold(id.Slot) is { } cold && $"Leader of {TownName(cave)}" is var name && cold.Name != name) cold.Name = name;
        TownGuides.Hear(world, id, Talk);
    }

    internal DigSettings Settings => settings;
    internal List<(Cave Cave, CharacterId Id)> Leaders { get { var all = new List<(Cave, CharacterId)>(_leaders.Count); foreach (var (cave, (id, _)) in _leaders) all.Add((cave, id)); return all; } }
    internal CharacterId? LeaderOf(Cave cave) => _leaders.TryGetValue(cave, out var leader) ? leader.Id : null;
    internal static string TownName(Cave cave) => cave.Colony?.Name ?? cave.Town?.Identity?.Name ?? TownPlaces.NameOf(cave.Seed);

    static string NameOf(PopulationData data, string item) => data.Db.Find(item)?.Name ?? "?";

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        foreach (var command in commands)
            if (command is AskCouncil ask && DigWork.Seat(world, ask) is { } seat && DigWork.MayOrder(world, seat, ask.By)) Answer(world, seat.Faction.Index, ask);
            else if (command is ChooseStudy choice && DigWork.Seat(world, choice) is { } student && DigWork.MayOrder(world, student, choice.By)) Choose(world, student.Faction.Index, choice);
            else if (command is ImproveRoom better && DigWork.Seat(world, better) is { } builder && DigWork.MayOrder(world, builder, better.By)) Improve(world, builder.Faction.Index, better);
            else if (command is TradeWithTown trade && DigWork.Seat(world, trade) is { } trader && DigWork.MayOrder(world, trader, trade.By)) Trade(world, trader.Faction, trade);
    }

    /// The town of that leader, if this one stands before them and they are no enemies.
    (Cave Cave, DigWork Digs, PopulationData Data, int Town, CharacterCold By)? Before(World world, int faction, CharacterId leader, CharacterId who)
    {
        var table = world.Characters;
        if (!settings.TownGrowth || world.SystemOf<DigWork>() is not { } digs || world.SystemOf<PopulationSystem>() is not { Data: var data }
            || _leaders.FirstOrDefault(l => l.Value.Id == leader).Key is not { IsTown: true } cave || Array.IndexOf(digs.Caves, cave) < 0
            || !table.TryResolveNext(leader, out int npc) || !table.TryResolveNext(who, out int by) || !Rumours.Talks(table, npc) || !Rumours.Talks(table, by)
            || Vector3.Distance(table.Next[npc].Position, table.Next[by].Position) > Asking) return null;
        int town = table.Cold(npc)!.Faction;
        return data.Relations.IsHostile(town, faction) || data.Relations.IsHostile(faction, town) ? null : (cave, digs, data, town, table.Cold(by)!);
    }

    /// Like the choice of a room, it costs a say.
    void Choose(World world, int faction, ChooseStudy choice)
    {
        if (Before(world, faction, choice.Npc, choice.By) is not { } at) return;
        var (cave, study) = (at.Cave, (Study)choice.Study);
        void Say(string line) => Rumours.Say(world, choice.Npc, choice.By, line, free: false);
        double voice = TownPact.Voice(cave, faction);
        if (!TownStudies.Open(cave, study)) Say("Not now. First things first.");
        else if (voice < Enough) Say("You have done nothing for us yet. Why should we listen to you?");
        else if (cave.Growth.Studying != choice.Study)
        {
            TownStudies.Take(cave, study);
            TownPact.Spend(cave, faction);
            Say($"You helped us, so we listen. Our researchers take up this: {TownStudies.All[(int)study].Name}.");
        }
    }

    void Improve(World world, int faction, ImproveRoom choice)
    {
        if (Before(world, faction, choice.Npc, choice.By) is not { } at) return;
        var cave = at.Cave;
        void Say(string line) => Rumours.Say(world, choice.Npc, choice.By, line, free: false);
        double voice = TownPact.Voice(cave, faction);
        if (voice < Enough) Say("You have done nothing for us yet. Why should we listen to you?");
        else if (!TownLevels.Improve(cave, choice.Room)) Say("Not now. First things first.");
        else
        {
            TownPact.Spend(cave, faction);
            Say($"You helped us, so we listen. We improve {Called(cave.Growth.Uses.GetValueOrDefault(choice.Room))}.");
        }
    }

    static IEnumerable<Dig> Rooms(Cave cave, DigWork digs) => cave.Colony is { } own ? own.Digs.Where(d => d is { IsRamp: false, Downward: false }) : digs.RoomsOf(cave);

    static RoomTold[] RoomsOf(Cave cave, DigWork digs) => [.. Rooms(cave, digs).Select(r => new RoomTold(r.Id, UseOf(cave, r), TownLevels.Of(cave, r.Id),
        !r.Finished ? Math.Min(99, (int)(100 * r.Progress)) : cave.Growth.Improving == r.Id ? (int)(100 * Math.Clamp(1 - cave.Growth.ImproveLeft / TownLevels.Cost(TownLevels.Of(cave, r.Id)).Hours, 0, 0.99)) : -1,
        r.Finished ? TownLevels.Lack(cave, r.Id) : RoomLack.Busy))];

    static StudyLack LackOf(Cave cave) => cave.Growth.Rooms(RoomUse.Study) == 0 ? StudyLack.Room : Townsfolk.Hands(cave, Job.Scholar) <= 0 ? StudyLack.People
        : TownStudies.Current(cave) is { } now && !cave.Growth.Studied.ContainsKey((int)now) && TownEconomy.Has(cave, Good.Books) < TownStudies.Books(now) ? StudyLack.Books : StudyLack.None;

    void Trade(World world, Meitou.Simulation.Player.PlayerFaction player, TradeWithTown trade)
    {
        if (trade.Count == 0 || Before(world, player.Index, trade.Npc, trade.By) is not { } at || at.By.Inventory is not { } bag || at.Cave.Growth.Counted is null) return;
        var (cave, digs, data, town, by) = at;
        var good = (Good)trade.Good;
        void Say(string line) => Rumours.Say(world, trade.Npc, trade.By, line, free: false);
        if (good == Good.Food)
        {
            if (trade.Count < 0) return;
            double gave = TownEconomy.Feed(cave, player.Index, bag, trade.Count);
            Say(gave > 0 ? $"Food for {Math.Round(gave)} meals. Nobody here forgets that." : bag.All().Any(i => i.IsFood) ? "Our stores are full. Keep it." : "You carry no food.");
            return;
        }
        string item = TownEconomy.ItemOf(good), name = NameOf(data, item);
        if (trade.Count > 0)
        {
            // What the next room waits for comes first.
            int gave = 0;
            if (cave.Growth.AskLeft >= 1 && TownEconomy.Takes(cave.Growth.AskItem) == good)
            {
                int left = cave.Growth.AskLeft;
                Give(world, digs, data, cave, player.Index, town, by, item, left, Say, trade.Count);
                return;
            }
            while (gave < trade.Count && TownEconomy.Has(cave, good) + 1 <= TownEconomy.MostGoods && bag.All().FirstOrDefault(i => i.Record == item) is { } piece)
            {
                bag.RemoveOne(piece);
                TownEconomy.Add(cave, good, 1);
                gave++;
            }
            if (gave > 0) TownEconomy.Earn(cave, player.Index, 0.4 * gave);
            Say(gave > 0 ? "We will find a use for it. Thank you." : bag.All().Any(i => i.Record == item) ? "Our stores are full. Keep it." : $"You carry no {name}.");
            return;
        }
        if (TownEconomy.Trust(cave, player.Index) < TownEconomy.BuyTrust)
        {
            Say("Our stores are not for strangers. Help us first.");
            return;
        }
        int price = TownEconomy.Price(data, good), sold = 0, most = Math.Min(-trade.Count, TownEconomy.ForSale(cave, good));
        while (sold < most && player.Money >= price && data.Items.Create(item, 1) is { } piece && bag.Add(piece))
        {
            player.Money -= price;
            TownEconomy.Add(cave, good, -1);
            sold++;
        }
        Say(sold > 0 ? $"{sold} {name}. Use it well." : most == 0 ? "We need what we have." : player.Money < price ? "You cannot pay for it." : "You cannot carry it.");
    }

    void Answer(World world, int faction, AskCouncil ask)
    {
        if (Before(world, faction, ask.Npc, ask.By) is not { } at) return;
        var (cave, digs, data, town, by) = at;
        void Say(string line) => Rumours.Say(world, ask.Npc, ask.By, line, free: false);

        var (item, left) = Need(cave, digs);
        switch (ask.Ask)
        {
            case CouncilAsk.Need:
                Say(item == Pickaxe.Item ? $"Our diggers have no pickaxe. We need {left}: without one nobody digs."
                    : Starving(cave) ? cave.Growth.Short > 0 ? "Food. There is nothing left, and people are starving to death." : "Food. Our stores are empty, and people are leaving."
                    : left > 0 ? $"For the next room we need {left} {NameOf(data, item)}. Bring them and we start soon."
                    : digs.RoomsOf(cave).Any(r => !r.Finished) ? "Hands. A room is being dug: send your people with their pickaxes."
                    : "Nothing now. We have all we need.");
                break;
            case CouncilAsk.Give:
                if (left > 0) Give(world, digs, data, cave, faction, town, by, item, left, Say);
                else Say("Nothing now. We have all we need.");
                break;
            case CouncilAsk.State:
                var rooms = digs.RoomsOf(cave).ToArray();
                int done = rooms.Count(r => r.Finished);
                string now = $"We dug {done} of the {DigWork.MostRooms(cave)} rooms we can hold.";
                if (Starving(cave)) Say("We are hungry. Nobody digs on an empty stomach.");
                else Say(Array.Find(rooms, r => !r.Finished) is { } open ? $"{now} Now we dig {Called(UseOf(cave, open))}."
                    : cave.Growth.Next is { } next ? $"{now} Next comes {Called(next)}." : now);
                break;
            case CouncilAsk.Protect:
                Say(TownPact.Of(cave) == faction ? "We already count on you." : TownPact.Of(cave) >= 0 ? "Somebody else watches over us already."
                    : TownPact.Offer(cave, faction) ? "Then it is agreed. We stay our own people, we listen to you, and we put something by for you. When they come for us, you stand with us."
                    : "We hardly know you. Do more for us first, and ask again.");
                break;
            case CouncilAsk.Tribute:
                int cats = TownPact.Collect(cave, faction);
                if (cats > 0 && world.Players.Of(faction) is { } clan) clan.Money += cats;
                Say(cats > 0 ? $"Here is what we put by for you: c.{cats}." : "There is nothing put by yet.");
                break;
            default:
                double voice = TownPact.Voice(cave, faction);
                if (!Waits(cave, digs)) Say("Not now. First things first.");
                else if (voice < Enough) Say("You have done nothing for us yet. Why should we listen to you?");
                else
                {
                    var use = (RoomUse)(ask.Ask - CouncilAsk.Home);
                    if (TownLevels.ForPeople(use) && TownLevels.LackOf(cave, use) != PeopleLack.None)
                    {
                        Say("Not now. First things first.");
                        break;
                    }
                    cave.Growth.Next = use;
                    TownPact.Spend(cave, faction);
                    Say($"You helped us, so we listen. Next comes {Called(use)}.");
                }
                break;
        }
    }

    internal static string Called(RoomUse use) => use switch
    {
        RoomUse.Workshop => "a workshop", RoomUse.Shop => "a shop", RoomUse.Guards => "a guard room", RoomUse.Study => "a study", RoomUse.Hive => "a hive", RoomUse.Yard => "a shek yard", RoomUse.Machines => "a skeleton workshop", _ => "a home",
    };

    void Give(World world, DigWork digs, PopulationData data, Cave cave, int faction, int town, CharacterCold giver, string item, int left, Action<string> say, int most = int.MaxValue)
    {
        string name = NameOf(data, item);
        int gave = 0;
        while (gave < Math.Min(left, most) && giver.Inventory?.All().Where(i => i.Record == item).MaxBy(i => i.Charges) is { } piece)
        {
            if (item == Pickaxe.Item && !digs.HandPickaxe(world, cave, mod, piece)) break;
            giver.Inventory.RemoveOne(piece);
            gave++;
        }
        if (gave == 0)
        {
            say(giver.Inventory?.All().Any(i => i.Record == item) == true ? "Our diggers are not here now. Come back later." : $"You carry no {name}.");
            return;
        }

        float thanks;
        if (item == Pickaxe.Item)
        {
            thanks = gave * 2;
            Earn(cave, faction, gave * 0.25);
            TownEconomy.Earn(cave, faction, 2 * gave);
        }
        else
        {
            double all = Math.Max(1, cave.Growth.AskMost), before = all - left;
            thanks = (float)(Math.Floor(5 * (before + gave) / all) - Math.Floor(5 * before / all)); // in parts it is not worth more
            Earn(cave, faction, gave / all);
            TownEconomy.Earn(cave, faction, 5 * gave / all);
            cave.Growth.AskLeft = left - gave;
            digs.Sooner(world, cave, gave / (double)left);
        }
        if (thanks > 0 && data.Relations.Get(town, faction) < 50)
        {
            PlayerRelations.Add(world, data.Relations, town, faction, thanks, new(RelationCauseType.Deed), "goods brought to a town");
            DigWork.Notice(world, faction, $"You helped {TownName(cave)}: {data.Db.Find(data.FactionId(town) ?? "")?.Name} relations +{thanks:0}");
        }
        say(gave < left ? $"Good. We still need {left - gave} {name}." : item == Pickaxe.Item ? "Now they can dig. Thank you." : "That is all of it. Tell me what you would dig next, or leave it to us.");
    }

    /// Changes only when something in it did, so that it is not sent again.
    public object Publish(World world)
    {
        if (_leaders.Count + _published.All.Length == 0 || _told >= 0 && world.Tick >= _told && world.Tick < _told + 15) return _published;
        _told = world.Tick;
        foreach (var (cave, (_, seen)) in _leaders.ToArray())
            if (world.Tick - seen > 200 || !cave.IsTown) _leaders.Remove(cave);
        if (!settings.TownGrowth || world.SystemOf<DigWork>() is not { } digs || world.SystemOf<PopulationSystem>() is not { Data: var data }) return _published = new([]);
        var fresh = _leaders.OrderBy(l => l.Key.Seed).Select(l => Describe(world, l.Key, digs, data, l.Value.Id)).ToArray();
        if (fresh.Length != _published.All.Length || fresh.Zip(_published.All).Any(p => !Same(p.First, p.Second))) _published = new(fresh);
        return _published;
    }

    /// All that players may know of a town. One of their own has no leader.
    internal static Council Describe(World world, Cave cave, DigWork digs, PopulationData data, CharacterId npc)
    {
        var (item, left) = Need(cave, digs);
        return new Council(npc, TownName(cave), left > 0 ? NameOf(data, item) : "", left, Waits(cave, digs) ? (int)cave.Growth.Next! : -1,
            [.. cave.Growth.Voices.Where(v => v.Value >= Enough).Select(v => v.Key).Union(cave.Growth.Shield.Keys)])
        {
            Numbers = Tell(world, cave, digs),
            Stock = [.. Enumerable.Range(0, TownEconomy.Kinds).Select(g => (int)TownEconomy.Has(cave, (Good)g))],
            Prices = [.. Enumerable.Range(0, TownEconomy.Kinds).Select(g => TownEconomy.Price(data, (Good)g))],
            ForSale = [.. Enumerable.Range(0, TownEconomy.Kinds).Select(g => TownEconomy.ForSale(cave, (Good)g))],
            Studied = [.. Enumerable.Range(0, TownStudies.Count).Select(s => (int)(100 * cave.Growth.Studied.GetValueOrDefault(s) / TownStudies.Days((Study)s)))],
            Studying = cave.Growth.Studying ?? -1,
            Lack = LackOf(cave),
            Rooms = RoomsOf(cave, digs),
            Points = TownLevels.Points(cave),
            Peoples = [.. TownLevels.Peoples.Select(p => (TownLevels.Living(cave, p), TownLevels.LackOf(cave, p)))],
            Tools = new(cave.Growth.Armory.Pickaxes, cave.Growth.Armory.Weapons, cave.Growth.Armory.Making, (int)(20 * cave.Growth.Armory.Done) * 5), Defence = Guarded(world, cave), Protector = TownPact.Of(cave), Tribute = (int)cave.Growth.Shield.Values.Sum(), Trust = [.. cave.Growth.Trust.Select(t => (t.Key, (int)t.Value))],
        };
    }

    static DefenceTold Guarded(World world, Cave cave)
    {
        var d = cave.Growth.Defence;
        var known = d.Coming is { Told: true } coming ? coming : null;
        var guards = cave.Growth.Folk.Where(f => f.Value is { Job: Job.Guard, Grown: >= 1 }).Select(f => f.Key).ToArray();
        return new(guards.Length, cave.Colony is null ? guards.Length : guards.Count(d.Arms.Contains), (int)Math.Round(TownLife.Might(world, cave) * 10), known is null ? 0 : (int)Math.Round(TownLife.Threat(known) * 10), known?.Who ?? "",
            known?.Size ?? 0, known is null ? 0 : (int)Math.Max(0, Math.Ceiling(known.At - world.GameHours)), known?.Price ?? 0, known?.Here ?? false, d.Post, d.Alarm, cave.Gated,
            [.. d.Past.Select(p => new PastTold((int)((world.GameHours - p.Hour) / 24), p.Who, p.End, p.Dead))], known?.Kind ?? Toll.Cats, known?.Asking ?? false, known?.Haggled ?? false, TownLife.SpeakerOf(world, cave));
    }

    static TownNumbers Tell(World world, Cave cave, DigWork digs)
    {
        var town = cave.Growth;
        var rooms = Rooms(cave, digs).ToArray();
        return new(town.Folk.Count > 0 ? town.Folk.Count : TownEconomy.Eaters(cave), town.Away, (int)Math.Round(TownEconomy.EatenADay(cave, digs.Hardship) * 10), (int)Math.Round(TownEconomy.GrownADay(cave) * 10),
            (int)Math.Ceiling(Math.Max(0, town.Hungry) / 24), (int)Math.Max(0, Math.Ceiling((town.NextCaravan ?? 0) - world.GameHours)), town.Came == 1 || town.Caravans == 0,
            rooms.Count(r => r.Finished), DigWork.MostRooms(cave), rooms.Any(r => !r.Finished), town.Deaths, TownEconomy.NextDeath(cave));
    }

    internal static bool Same(Council a, Council b) => a.Tools == b.Tools && a.Defence.Same(b.Defence) && a.Protector == b.Protector && a.Tribute == b.Tribute && a.Points == b.Points && a.Rooms.AsSpan().SequenceEqual(b.Rooms) && a.Peoples.AsSpan().SequenceEqual(b.Peoples) && a.Studying == b.Studying && a.Lack == b.Lack && a.Studied.AsSpan().SequenceEqual(b.Studied) && a.Numbers == b.Numbers && a.Stock.AsSpan().SequenceEqual(b.Stock) && a.Prices.AsSpan().SequenceEqual(b.Prices)
        && a.ForSale.AsSpan().SequenceEqual(b.ForSale) && a.Trust.AsSpan().SequenceEqual(b.Trust) && (a.Npc, a.Town, a.Item, a.Left, a.Next) == (b.Npc, b.Town, b.Item, b.Left, b.Next) && a.Voices.AsSpan().SequenceEqual(b.Voices);

    internal static readonly ICommandCodec<AskCouncil> AskCodec = Net.CodecOf<AskCouncil>((w, c) => { Net.Character(w, c.Npc); Net.Character(w, c.By); w.Write((byte)c.Ask); },
        (r, tick) => new(Net.Character(r), Net.Character(r), r.ReadByte() is <= (byte)CouncilAsk.Tribute and var ask ? (CouncilAsk)ask : throw new InvalidDataException("Unknown question to a town")) { Tick = tick });

    internal static readonly ICommandCodec<ChooseStudy> StudyCodec = Net.CodecOf<ChooseStudy>((w, c) => { Net.Character(w, c.Npc); Net.Character(w, c.By); w.Write(c.Study); },
        (r, tick) => new(Net.Character(r), Net.Character(r), r.ReadByte() is < TownStudies.Count and var study ? study : throw new InvalidDataException("Unknown study")) { Tick = tick });

    internal static readonly ICommandCodec<ImproveRoom> ImproveCodec = Net.CodecOf<ImproveRoom>((w, c) => { Net.Character(w, c.Npc); Net.Character(w, c.By); w.Write(c.Room); },
        (r, tick) => new(Net.Character(r), Net.Character(r), r.ReadString() is { Length: <= 200 } room ? room : throw new InvalidDataException("Unknown room")) { Tick = tick });

    internal static readonly ICommandCodec<TradeWithTown> TradeCodec = Net.CodecOf<TradeWithTown>((w, c) => { Net.Character(w, c.Npc); Net.Character(w, c.By); w.Write(c.Good); w.Write(c.Count); },
        (r, tick) => new(Net.Character(r), Net.Character(r), r.ReadByte() is < TownEconomy.Kinds and var good ? good : throw new InvalidDataException("Unknown goods"),
            r.ReadInt32() is >= -1000 and <= 1000 and var count ? count : throw new InvalidDataException("Too many goods")) { Tick = tick });

    internal static readonly ISnapshotExtraCodec<Councils> CouncilsCodec = Net.ExtraOf<Councils>((w, all) =>
    {
        w.Write((byte)1); // version
        w.Write((ushort)all.All.Length);
        foreach (var c in all.All) Write(w, c);
    }, r =>
    {
        if (r.ReadByte() != 1) throw new InvalidDataException("Unknown council format");
        var all = new Council[r.ReadUInt16()];
        for (int i = 0; i < all.Length; i++) all[i] = Read(r);
        return new(all);
    });

    internal static void Write(BinaryWriter w, Council c)
    {
        Net.Character(w, c.Npc); w.Write(c.Town); w.Write(c.Item); w.Write(c.Left); w.Write((sbyte)c.Next);
        w.Write((ushort)c.Voices.Length);
        foreach (int faction in c.Voices) w.Write(faction);
        var n = c.Numbers;
        foreach (int value in (int[])[n.People, n.Away, n.Eaten, n.Grown, n.Hungry, n.Caravan, n.Rooms, n.MostRooms, n.Deaths, n.NextDeath]) w.Write(value);
        w.Write(n.Came); w.Write(n.Digging);
        for (int g = 0; g < TownEconomy.Kinds; g++) { w.Write(c.Stock[g]); w.Write(c.Prices[g]); w.Write(c.ForSale[g]); }
        foreach (int done in c.Studied) w.Write((byte)done);
        w.Write((sbyte)c.Studying); w.Write((byte)c.Lack);
        w.Write((byte)c.Rooms.Length);
        foreach (var room in c.Rooms) { w.Write(room.Id); w.Write((byte)room.Use); w.Write((byte)room.Level); w.Write((sbyte)room.Done); w.Write((byte)room.Lack); }
        w.Write((ushort)c.Points);
        foreach (var (living, lack) in c.Peoples) { w.Write((ushort)living); w.Write((byte)lack); }
        w.Write(c.Protector); w.Write(c.Tribute);
        w.Write((byte)c.Tools.Pickaxes); w.Write((byte)c.Tools.Weapons); w.Write((byte)c.Tools.Making); w.Write((byte)c.Tools.Done);
        var d = c.Defence;
        foreach (int value in (int[])[d.Guards, d.Armed, d.Might, d.Threat, d.Size, d.Hours, d.Price]) w.Write(value);
        w.Write(d.Who); w.Write(d.Here); w.Write((byte)d.Post); w.Write(d.Alarm); w.Write(d.Gated);
        w.Write((byte)d.Past.Length); w.Write((byte)d.Kind); w.Write(d.Asking); w.Write(d.Haggled); Net.Character(w, d.Asker);
        foreach (var p in d.Past) { w.Write(p.Days); w.Write(p.Who); w.Write((byte)p.End); w.Write(p.Dead); }
        w.Write((ushort)c.Trust.Length);
        foreach (var (faction, trust) in c.Trust) { w.Write(faction); w.Write((byte)trust); }
    }

    internal static Council Read(BinaryReader r)
    {
        var (npc, town, item, left, next) = (Net.Character(r), r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadSByte());
        var voices = new int[r.ReadUInt16()];
        for (int k = 0; k < voices.Length; k++) voices[k] = r.ReadInt32();
        var v = new int[10];
        for (int k = 0; k < v.Length; k++) v[k] = r.ReadInt32();
        var numbers = new TownNumbers(v[0], v[1], v[2], v[3], v[4], v[5], r.ReadBoolean(), v[6], v[7], r.ReadBoolean(), v[8], v[9]);
        var (stock, prices, sale) = (new int[TownEconomy.Kinds], new int[TownEconomy.Kinds], new int[TownEconomy.Kinds]);
        for (int g = 0; g < stock.Length; g++) (stock[g], prices[g], sale[g]) = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        var studied = new int[TownStudies.Count];
        for (int k = 0; k < studied.Length; k++) studied[k] = r.ReadByte();
        var (studying, lack) = (r.ReadSByte(), (StudyLack)r.ReadByte());
        var rooms = new RoomTold[r.ReadByte()];
        for (int k = 0; k < rooms.Length; k++) rooms[k] = new(r.ReadString(), (RoomUse)r.ReadByte(), r.ReadByte(), r.ReadSByte(), (RoomLack)r.ReadByte());
        int points = r.ReadUInt16();
        var peoples = new (int, PeopleLack)[TownLevels.Peoples.Length];
        for (int k = 0; k < peoples.Length; k++) peoples[k] = (r.ReadUInt16(), (PeopleLack)r.ReadByte());
        var (protector, tribute) = (r.ReadInt32(), r.ReadInt32());
        var tools = new ToolsTold(r.ReadByte(), r.ReadByte(), (Making)r.ReadByte(), r.ReadByte());
        var g7 = new int[7];
        for (int k = 0; k < g7.Length; k++) g7[k] = r.ReadInt32();
        var defence = new DefenceTold(g7[0], g7[1], g7[2], g7[3], r.ReadString(), g7[4], g7[5], g7[6], r.ReadBoolean(), (GuardPost)r.ReadByte(), r.ReadBoolean(), r.ReadBoolean(), new PastTold[r.ReadByte()], (Toll)r.ReadByte(), r.ReadBoolean(), r.ReadBoolean(), Net.Character(r));
        for (int k = 0; k < defence.Past.Length; k++) defence.Past[k] = new(r.ReadInt32(), r.ReadString(), (RaidEnd)r.ReadByte(), r.ReadInt32());
        var trust = new (int, int)[r.ReadUInt16()];
        for (int k = 0; k < trust.Length; k++) trust[k] = (r.ReadInt32(), r.ReadByte());
        return new Council(npc, town, item, left, next, voices) { Tools = tools, Defence = defence, Numbers = numbers, Stock = stock, Prices = prices, ForSale = sale, Trust = trust, Protector = protector, Tribute = tribute, Studied = studied, Studying = studying, Lack = lack, Rooms = rooms, Points = points, Peoples = peoples };
    }
}

/// Tells players who lives in the towns near them. Sent again only when that changes, about once a game day.
sealed class TownCensus : ISnapshotSource
{
    Census _published = new([]);

    public object Publish(World world)
    {
        if (world.SystemOf<TownCouncil>() is not { } council || world.SystemOf<PopulationSystem>() is not { Data: var data }) return _published;
        var towns = council.Leaders;
        if (towns.Count == _published.Towns.Length)
        {
            bool same = true;
            foreach (var (cave, npc) in towns) same &= Array.Exists(_published.Towns, t => t.Npc == npc && t.Stamp == cave.Growth.Stamp);
            if (same) return _published;
        }
        return _published = new([.. towns.OrderBy(t => t.Cave.Seed).Select(t => (t.Id, t.Cave.Growth.Stamp, t.Cave.Growth.Folk.Values.OrderBy(o => o.Job).ThenByDescending(o => o.Of(Townsfolk.Needs(o.Job)))
            .Select(o => new Neighbour(o.Name, data.Db.Find(o.Race)?.Name ?? "?", o.Job, (int)o.Of(Townsfolk.Needs(o.Job)), o.Gift, o.Second, o.Weak)).ToArray()))]);
    }

    internal static readonly ISnapshotExtraCodec<Census> Codec = Net.ExtraOf<Census>((w, all) =>
    {
        w.Write((byte)1); // version
        w.Write((ushort)all.Towns.Length);
        foreach (var (npc, stamp, people) in all.Towns)
        {
            Net.Character(w, npc); w.Write(stamp); w.Write((ushort)people.Length);
            foreach (var p in people) { w.Write(p.Name); w.Write(p.Race); w.Write((byte)p.Job); w.Write((byte)p.Level); w.Write((byte)p.Gift); w.Write((byte)p.Second); w.Write((byte)p.Weak); }
        }
    }, r =>
    {
        if (r.ReadByte() != 1) throw new InvalidDataException("Unknown census format");
        var towns = new (CharacterId, int, Neighbour[])[r.ReadUInt16()];
        for (int i = 0; i < towns.Length; i++)
        {
            var (npc, stamp) = (Net.Character(r), r.ReadInt32());
            var people = new Neighbour[r.ReadUInt16()];
            for (int k = 0; k < people.Length; k++) people[k] = new(r.ReadString(), r.ReadString(), (Job)r.ReadByte(), r.ReadByte(), (Vocation)r.ReadByte(), (Vocation)r.ReadByte(), (Vocation)r.ReadByte());
            towns[i] = (npc, stamp, people);
        }
        return new(towns);
    });
}

/// What can be said to the leader of a town.
sealed class CouncilUi : IUiExtension
{
    public string Id => "excavation-council";

    public void Register(UiRegistration registration) => registration.AddDialogueReplies(Replies);

    internal static Council? Of(WorldSnapshot snapshot, CharacterId npc) => snapshot.Extra<Councils>()?.All.FirstOrDefault(c => c.Npc == npc);

    static IEnumerable<UiDialogueReply> Replies(UiDialogueContext talk)
    {
        var npc = talk.Conversation.Npc;
        if (talk.Player is not { } player || Of(talk.Snapshot, npc) is not { } council) yield break;
        yield return new($"Show me {council.Town}. (stores and trade)", () => { TownScreen.Open(npc); talk.Leave(); });
        yield return new($"What does {council.Town} need?", () => Send(CouncilAsk.Need));
        if (council.Left > 0) yield return new($"Take what I carry. ({council.Left} {council.Item})", () => Send(CouncilAsk.Give));
        int mine = talk.Snapshot.Viewer.Faction;
        if (council.Protector == mine) yield return new($"We came for our share. (c.{council.Tribute})", () => Send(CouncilAsk.Tribute));
        else if (council.Protector < 0 && council.Trust.Any(t => t.Faction == mine && t.Trust >= TownPact.Asks)) yield return new("Let us protect this town.", () => Send(CouncilAsk.Protect));
        yield return new("How is the town doing?", () => Send(CouncilAsk.State));
        if (council.Next < 0 || !council.Voices.Contains(talk.Snapshot.Viewer.Faction)) yield break;
        if (council.Next != (int)RoomUse.Home) yield return new("Dig a home next.", () => Send(CouncilAsk.Home));
        if (council.Next != (int)RoomUse.Workshop) yield return new("Dig a workshop next: pickaxes sooner.", () => Send(CouncilAsk.Workshop));
        if (council.Next != (int)RoomUse.Shop) yield return new("Dig a shop next: one more trader.", () => Send(CouncilAsk.Shop));
        if (council.Next != (int)RoomUse.Guards) yield return new("Dig a guard room next: two more guards.", () => Send(CouncilAsk.Guards));

        if (council.Next != (int)RoomUse.Study) yield return new("Dig a study next: a place for research.", () => Send(CouncilAsk.Study));
        for (int i = 0; i < TownLevels.Peoples.Length; i++)
        {
            var use = TownLevels.Peoples[i];
            if (council.Peoples[i].Lack == PeopleLack.None && council.Next != (int)use) yield return new($"Dig {TownCouncil.Called(use)} next.", () => Send((CouncilAsk)((int)CouncilAsk.Home + (int)use)));
        }

        void Send(CouncilAsk ask)
        {
            talk.Enqueue(new AskCouncil(npc, player.Id, ask) { Tick = talk.Tick });
            talk.Leave();
        }
    }
}
