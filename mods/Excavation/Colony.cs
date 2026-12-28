using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Network;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace Excavation;

/// Somebody who came to ask for a place, until when they wait and what they want to stay.
sealed class Visitor
{
    public required Townsman Who;
    public double Until;
    public int Price;
}

/// A town players found in a cave of theirs. How it grows is in Cave.Growth like in any other town; this is what only such a town has.
sealed class Colony
{
    /// The clan that rules it, and the number of the settlers' faction of its people: each town has its own.
    public int Founder, Number;
    public string Name = "";
    public double NextVisitor;
    public readonly SortedDictionary<int, Visitor> Visitors = [];

    public int Beds;

    /// The digs joined to the cave, as they were last looked for; what to tell the clan; and who of the clan is about to live here. Neither saved nor hashed.
    internal Dig[] Digs = [];
    internal Dig? Open; // the one its diggers are at
    internal Bench[] Benches = [];
    internal Bench? Frame; // where a skeleton is being built
    /// What the clan built against attacks: turrets by their id, and pieces of wall at the mouth.
    internal string[] Turrets = [];
    internal int Walls;
    internal int Turn;
    internal readonly List<string> News = [];
    internal readonly Dictionary<int, CharacterId> Moving = [];
    /// Who needs a hand just now, and until when the goods for somebody are paid.
    internal List<Hurt> Wounded = [];
    internal readonly Dictionary<CharacterId, long> Paid = [];
    /// Where each one was when last sent somewhere.
    internal readonly Dictionary<int, Vector3> Nearest = [];

    public void Write(BinaryWriter w)
    {
        w.Write(Founder); w.Write(Number); w.Write(Name); w.Write(NextVisitor); w.Write(Beds);
        w.Write(Visitors.Count);
        foreach (var (id, v) in Visitors) { w.Write(id); v.Who.Write(w); w.Write(v.Until); w.Write(v.Price); }
    }

    public static Colony Read(BinaryReader r)
    {
        var one = new Colony { Founder = r.ReadInt32(), Number = r.ReadInt32(), Name = r.ReadString(), NextVisitor = r.ReadDouble(), Beds = r.ReadInt32() };
        if (one.Number is < 1 or > Settlers.Clans) throw new InvalidDataException("Unknown settlers of a town");
        int count = r.ReadInt32();
        if (count is < 0 or > 100) throw new InvalidDataException("Too many visitors of a town");
        for (; count > 0; count--) one.Visitors[r.ReadInt32()] = new() { Who = Townsman.Read(r), Until = r.ReadDouble(), Price = r.ReadInt32() };
        return one;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(Founder); h.Add(Number); h.Add(Rng.StableHash(Name)); h.Add(NextVisitor); h.Add(Beds); h.Add(Visitors.Count);
        foreach (var (id, v) in Visitors) { h.Add(id); v.Who.Hash(ref h); h.Add(v.Until); h.Add(v.Price); }
    }
}

/// What a clan tells its town to do. What A and B mean goes by it.
enum ColonyDo : byte { Found, Abandon, Recruit, SendAway, Work, Research, Improve, Use, Give, Take, Settle, Post, Alarm, PayOff, Haggle, Refuse, Assemble }
sealed record RunTown(string Cave, CharacterId By, ColonyDo What, int A = 0, int B = 0, string Room = "") : SimCommand;

/// Why a town cannot be founded.
enum FoundLack : byte { None, Outside, Town, Lived, Clans, Beds, Goods }

/// The towns of players: founding them, who comes, and what their people do all day.
static partial class TownLife
{
    internal const int MostPeople = 30, FoundMaterials = 2, FoundIron = 2; // what one person carries without a backpack
    static readonly string[] Names = ["Deepwell", "Stonehearth", "Hollowmere", "Lanternfall", "Undercross", "Greyvault", "Ironmaw", "Emberdeep", "Mossgate", "Dustward", "Pickhaven", "Longdark"];
    const double VisitorHours = 24, WaitHours = 48;
    /// Who comes asking, and how often.
    static readonly (string Race, int Weight)[] Comers =
        [("17-gamedata.quack", 34), ("18019-gamedata.base", 28), ("5276-chareditor.mod", 14), ("18960-gamedata.base", 12), ("18961-gamedata.base", 6), ("17946-stick_people.mod", 6)];

    static string OwnTag(Cave cave, int number) => cave.Id + "/colony/" + number;

    /// Whether somebody stands in a cave where their clan could live, and what is missing.
    internal static (Cave Cave, FoundLack Lack)? Place(World world, DigWork digs, int clan, Vector3 at, IEnumerable<ItemInstance> carried)
    {
        if (Array.Find(digs.Caves, c => c.Holds(at)) is not { } cave) return null;
        if (cave.Colony is not null || cave.IsTown) return (cave, FoundLack.Town);
        if (cave.Groups.Count > 0 || cave.ClearedAt < 0) return (cave, FoundLack.Lived);
        if (NumberFor(digs) < 0) return (cave, FoundLack.Clans);
        if (Beds(world, digs, cave, clan) == 0) return (cave, FoundLack.Beds);
        var bag = carried.ToArray();
        return (cave, Carried(bag, Good.Materials) < FoundMaterials || Carried(bag, Good.Iron) < FoundIron ? FoundLack.Goods : FoundLack.None);

        static int Carried(ItemInstance[] bag, Good good) => bag.Where(i => i.Record == TownEconomy.ItemOf(good)).Sum(i => i.Quantity);
    }

    /// Somebody the player gives orders to. Other mods (Fiefdom) have people of the player's faction who run themselves.
    internal static bool Obeys(World world, CharacterCold cold) => cold.IsPlayer && world.Squads.Find(cold.SquadId) is not { Independent: true };

    /// How many of a clan take orders.
    static int Led(World world, int faction)
    {
        int led = 0;
        for (int s = 0; s < world.Characters.HighWater; s++)
            if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { DiedTick: < 0, Medical: not { Dead: true } } cold && cold.Faction == faction && Obeys(world, cold)) led++;
        return led;
    }

    internal static bool IsIn(Cave cave, Vector3 at) => cave.Holds(at) || cave.Colony is { } own && Array.Exists(own.Digs, d => d.IsOpenAt(Map(at)) && MathF.Abs(at.Y - d.FloorAt(Map(at))) < 40);

    internal static bool HasPickaxe(World world, Cave cave, string mod, int number) =>
        world.Platoons.FindByTag(mod, OwnTag(cave, number)) is { State: PlatoonState.Loaded } p && Members(world, p).Any(m => DigWork.Armed(m.Cold));

    /// The first settlers' faction no town has.
    static int NumberFor(DigWork digs)
    {
        for (int n = 1; n <= Settlers.Clans; n++) if (!Array.Exists(digs.Caves, c => c.Colony?.Number == n)) return n;
        return -1;
    }

    /// Finished beds of the clan in the cave and in the rooms that open into it.
    static int Beds(World world, DigWork digs, Cave cave, int clan)
    {
        if (world.SystemOf<PopulationSystem>() is not { Data: var data }) return 0;
        var rooms = cave.Colony?.Digs ?? digs.JoinedTo(cave, clan);
        return world.Buildings.All.Count(s => s.Owner == clan && s is { Complete: true, Destroyed: false, Stowed: false } && data.Db.Find(s.Record) is { } record && FixtureRegistry.BedFunctionOf(data.Db, record) is not null
            && IsInTown(cave, rooms, s.Position));
    }

    internal static bool IsInTown(Cave cave, Dig[] rooms, Vector3 p) =>
        cave.Holds(p) || Array.Exists(rooms, d => d.IsOpenAt(Map(p)) && MathF.Abs(p.Y - d.FloorAt(Map(p))) < 40);

    #region Orders

    internal static void Order(World world, DigWork digs, string mod, Meitou.Simulation.Player.PlayerFaction clan, RunTown order)
    {
        if (!world.Characters.TryResolveNext(order.By, out int by) || world.Characters.Cold(by) is not { Inventory: { } bag } || world.SystemOf<PopulationSystem>() is not { } population) return;
        var at = world.Characters.Next[by].Position;
        void Say(string line) => DigWork.Notice(world, clan.Index, line);
        if (order.What == ColonyDo.Found)
        {
            if (!digs.TownsGrow || Place(world, digs, clan.Index, at, bag.All()) is not { Lack: FoundLack.None, Cave: var place }) return;
            Pay(bag, Good.Materials, FoundMaterials);
            Pay(bag, Good.Iron, FoundIron);
            place.Growth.Clear();
            place.Colony = new() { Founder = clan.Index, Number = NumberFor(digs), Name = Names[(int)((uint)place.Seed % Names.Length)], NextVisitor = world.GameHours + 2 };
            place.Owner = clan.Index;
            (place.Growth.Counted, place.Growth.NextCaravan) = (Math.Floor(world.GameHours), Math.Floor(world.GameHours) + TownEconomy.CaravanHours);
            TownEconomy.Add(place, Good.Food, 0);
            Say($"You founded {place.Colony.Name}. It needs beds and food, and people will come to ask for a place");
            return;
        }
        if (Array.Find(digs.Caves, c => c.Id == order.Cave) is not { Colony: { } town } cave || town.Founder != clan.Index) return;
        bool here = IsIn(cave, at);
        switch (order.What)
        {
            case ColonyDo.Abandon:
                foreach (int n in cave.Growth.Folk.Keys.Concat(town.Visitors.Keys).ToArray()) Depart(world, cave, mod, n);
                Dismiss(world, cave, mod);
                Say($"{town.Name} is no more");
                cave.Colony = null;
                cave.Growth.Clear();
                break;
            case ColonyDo.Recruit when town.Visitors.TryGetValue(order.A, out var visitor):
                if (cave.Growth.Folk.Count >= Math.Min(MostPeople, town.Beds)) Say("There is no free bed for one more");
                else if (clan.Money < visitor.Price) Say("You cannot pay for it.");
                else
                {
                    clan.Money -= visitor.Price;
                    town.Visitors.Remove(order.A);
                    cave.Growth.Folk[order.A] = visitor.Who;
                    Townsfolk.Assign(cave);
                    cave.Growth.Stamp++;
                    Say($"{visitor.Who.Name} lives in {town.Name} now");
                }
                break;
            case ColonyDo.SendAway when cave.Growth.Folk.TryGetValue(order.A, out var leaves) && leaves.Grown >= 1 || town.Visitors.ContainsKey(order.A):
                Depart(world, cave, mod, order.A);
                break;
            case ColonyDo.Settle when IsIn(cave, at):
                if (Led(world, clan.Index) - town.Moving.Count <= 1) Say("The last one of yours cannot stay behind");
                else if (cave.Growth.Folk.Count + town.Moving.Count >= Math.Min(MostPeople, town.Beds)) Say("There is no free bed for one more");
                else if (!town.Moving.ContainsValue(order.By) && world.Characters.Cold(by)!.Race is { } race
                    && Come(world, cave, population, mod, Settlers.Faction(population.Data, town.Number), cave.Growth.LastFolk + 1, race.StringId, at) is not null) town.Moving[++cave.Growth.LastFolk] = order.By;
                break;
            case ColonyDo.Work when cave.Growth.Folk.TryGetValue(order.A, out var worker) && Townsfolk.CanWork(cave, worker, (Job)order.B):
                (worker.Job, worker.Chosen) = ((Job)order.B, true);
                cave.Growth.Stamp++;
                break;
            case ColonyDo.Post: cave.Growth.Defence.Post = (GuardPost)order.A; break;
            case ColonyDo.Alarm: cave.Growth.Defence.Alarm = order.A == 1; break;
            case ColonyDo.PayOff or ColonyDo.Haggle or ColonyDo.Refuse: Settle(world, cave, population, mod, clan, order.What, order.By, Say); break;
            case ColonyDo.Research when TownStudies.Open(cave, (Study)order.A): TownStudies.Take(cave, (Study)order.A); break;
            case ColonyDo.Assemble: Peoples.Build(cave); break;
            case ColonyDo.Improve: TownLevels.Improve(cave, order.Room); break;
            case ColonyDo.Use when Array.Exists(town.Digs, d => d.Id == order.Room) && (!TownLevels.ForPeople((RoomUse)order.A) || TownLevels.LackOf(cave, (RoomUse)order.A) == PeopleLack.None):
                if (cave.Growth.Uses.GetValueOrDefault(order.Room, RoomUse.Home) == (RoomUse)order.A) break;
                cave.Growth.Uses[order.Room] = (RoomUse)order.A;
                cave.Growth.Levels.Remove(order.Room); // what it was improved for is of no use now
                if (cave.Growth.Improving == order.Room) (cave.Growth.Improving, cave.Growth.ImproveLeft) = (null, 0);
                break;
            case ColonyDo.Give when here && order.A == (int)Good.Food: TownEconomy.Feed(cave, clan.Index, bag, Math.Max(1, order.B)); break;
            case ColonyDo.Give when here && order.A is (ColonyDesk.Pickaxes or ColonyDesk.Weapons):
                var piece1 = order.A == ColonyDesk.Pickaxes ? bag.All().FirstOrDefault(i => i.Record == Pickaxe.Item) : bag.All().FirstOrDefault(i => Armory.IsWeapon(i) && !InventoryCommands.IsEquipmentSection(i.Section));
                if (piece1 is null) Say(order.A == ColonyDesk.Pickaxes ? "They carry no pickaxe" : "They carry no weapon in the bag");
                else if (cave.Growth.Armory.Put(piece1)) bag.RemoveOne(piece1);
                break;
            case ColonyDo.Take when here && order.A is (ColonyDesk.Pickaxes or ColonyDesk.Weapons):
                if (cave.Growth.Armory.Take(population.Data, order.A == ColonyDesk.Pickaxes) is { } tool && !bag.Add(tool)) cave.Growth.Armory.Put(tool);
                break;
            case ColonyDo.Give when here:
                for (int n = 0; n < order.B && TownEconomy.Has(cave, (Good)order.A) + 1 <= TownEconomy.MostGoods && Pay(bag, (Good)order.A, 1); n++) TownEconomy.Add(cave, (Good)order.A, 1);
                break;
            case ColonyDo.Take when here && order.A != (int)Good.Food:
                for (int n = 0; n < order.B && TownEconomy.Has(cave, (Good)order.A) >= 1 && population.Data.Items.Create(TownEconomy.ItemOf((Good)order.A), 1) is { } piece && bag.Add(piece); n++) TownEconomy.Add(cave, (Good)order.A, -1);
                break;
        }

        static bool Pay(Inventory bag, Good good, int count)
        {
            string item = TownEconomy.ItemOf(good);
            if (bag.All().Where(i => i.Record == item).Sum(i => i.Quantity) < count) return false;
            for (; count > 0; count--) bag.RemoveOne(bag.All().First(i => i.Record == item));
            return true;
        }
    }

    /// Goes away for good: walks out if anybody could see it.
    static void Depart(World world, Cave cave, string mod, int number)
    {
        HandBack(world, cave, mod, number);
        cave.Growth.Folk.Remove(number);
        cave.Colony?.Visitors.Remove(number);
        cave.Growth.Stamp++;
        if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is not { } p) return;
        if (p.State == PlatoonState.Loaded && Roadside(world, cave, 320) is { } road)
            foreach (var m in Members(world, p).ToArray())
                if (CanWalk(m.Cold)) world.GiveOrder(m.Id, Meitou.Data.Gameplay.Ai.TaskType.MoveCusOrdered, point: road);
        Release(world, p, mod);
    }

    #endregion

    /// Once in 40 ticks, and only with somebody near. The hours nobody was there are counted then, the same as if they had been.
    internal static void UpdateColony(World world, Cave cave, PopulationSystem population, DigWork digs, string mod, Action<int, string> notice, ref (int Faction, Vector3 At)[]? playerSpots)
    {
        if (cave.Colony is not { } colony) return;
        if (world.Tick % 40 != ((uint)cave.Seed + 20) % 40) return;
        var data = population.Data;
        int people = Settlers.Faction(data, colony.Number);
        if (people < 0 || world.Players.Of(colony.Founder) is null || !digs.TownsGrow) return;
        cave.Owner = colony.Founder;
        var viewers = playerSpots ??= Players(world);
        if (!viewers.Any(p => FlatDistance(p.At, cave.Mouth) <= Nearby || IsIn(cave, p.At))) return;

        var town = cave.Growth;
        if (colony.Turn++ % 5 == 0)
        {
            Settlers.Side(world, data, people, colony.Founder);
            colony.Digs = digs.JoinedTo(cave, colony.Founder);
            colony.Beds = Beds(world, digs, cave, colony.Founder);
            colony.Benches = DigWork.Benches(world, cave, colony.Digs, colony.Founder);
            (colony.Turrets, colony.Walls) = Works(world, data, cave, colony);
            foreach (string gone in town.Uses.Keys.Where(id => !Array.Exists(colony.Digs, d => d.Id == id)).ToArray()) { town.Uses.Remove(gone); town.Levels.Remove(gone); }
        }
        colony.Open = Array.Find(colony.Digs, d => digs.IsReady(world, d));
        Array.Clear(town.Done);
        town.Ready.Clear();
        foreach (var room in colony.Digs)
        {
            if (!room.Finished || room.IsRamp || room.Downward) continue;
            town.Uses.TryAdd(room.Id, RoomUse.Home);
            town.Done[(int)town.Uses[room.Id]]++;
            town.Ready.Add((room.Id, town.Uses[room.Id]));
        }

        if (colony.Turn == 1) SendStrangers(world, cave, colony, population, mod);
        foreach (var (number, who) in colony.Moving.ToArray()) MoveIn(world, cave, colony, population, mod, people, number, who, notice);

        var (folk, dead) = (town.Folk, new List<string>());
        foreach (int number in folk.Keys.Concat(colony.Visitors.Keys).ToArray())
            if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is { } p ? !Living(world, p) : colony.Visitors.ContainsKey(number))
            {
                if (folk.Remove(number, out var lost)) dead.Add(lost.Name);
                town.Defence.Arms.Remove(number); // what they had lies with them
                colony.Visitors.Remove(number);
                if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is { } body) Release(world, body, mod); // whoever finds them may bury them
                town.Stamp++;
            }
        if (dead.Count > 0) notice(colony.Founder, $"The town of {colony.Name} lost {string.Join(", ", dead)}");

        double before = town.Counted ?? world.GameHours;
        TownEconomy.Count(world.GameHours, cave, 0, folk.Count, (folk.Count + 1) / 2, town.Rooms(RoomUse.Home), digs.Hardship);
        DigAway(world, cave, colony, digs, world.GameHours - before);
        if (town is { Short: <= 0, Told: 1 }) town.Told = 0;
        if (town is { Short: > 0, Told: 0 })
        {
            town.Told = 1;
            notice(colony.Founder, $"{colony.Name} has nothing left to eat. Without food people will starve to death");
        }
        // Those who died of hunger, and those who would not wait for it: the last to come are the first to go.
        int starved = 0;
        for (; town.Buried < town.Deaths; town.Buried++)
            if (Townsfolk.WhoEat(cave) is { Length: > 0 } hungry)
            {
                Starve(world, cave, mod, hungry[new Random(unchecked(cave.Seed * 73 + town.Buried * 6271)).Next(hungry.Length)]); // hunger does not choose, not even by age
                starved++;
            }
            else town.Deaths = town.Buried; // nobody was left to die
        if (starved > 0) notice(colony.Founder, $"{colony.Name}: {starved} starved to death. There is no food");
        int leave = Math.Min(Townsfolk.WhoEat(cave).Length, 2 * town.Away);
        for (int i = 0; i < leave; i++) Depart(world, cave, mod, Townsfolk.WhoEat(cave)[^1]);
        if (leave > 0) notice(colony.Founder, $"{leave} left {colony.Name}: they were hungry for too long");
        (town.Away, town.Missing, town.People) = (0, 0, folk.Count);
        foreach (string line in colony.News) notice(colony.Founder, line);
        if (colony.News.Count > 0) town.Stamp++;
        colony.News.Clear();
        if (town.Learned is { } learned)
        {
            town.Learned = null;
            notice(colony.Founder, $"{colony.Name} found out something new: {TownStudies.All[learned].Name}");
        }
        if (town.Improved is { } better)
        {
            town.Improved = null;
            notice(colony.Founder, $"{colony.Name} improved a room to level {TownLevels.Of(cave, better)}: {TownCouncil.Called(town.Uses.GetValueOrDefault(better))}");
        }

        foreach (var (number, v) in colony.Visitors.ToArray()) if (world.GameHours > v.Until) Depart(world, cave, mod, number);
        if (world.GameHours >= colony.NextVisitor) Welcome(world, cave, colony, population, mod, people, viewers, digs.Hardship, notice);
        bool raided = cave.Groups.Count > 0 || town.Defence.Coming is { Here: true, Asking: false };
        colony.Wounded = raided ? [] : Wounded(world, cave, mod);
        if (colony.Wounded.Count == 0) colony.Paid.Clear();
        int index = 0;
        foreach (var (number, one) in folk) if (Body(world, cave, colony, population, mod, people, number, one, viewers)) Live(world, cave, colony, digs, mod, number, one, index++, raided);
        ShowFrame(world, cave, colony, population, mod, people);
        foreach (var (number, v) in colony.Visitors) Live(world, cave, colony, digs, mod, number, v.Who, index++, raided);
    }

    /// Somebody new asks for a place where there is a bed free and food for them. One at a time.
    static void Welcome(World world, Cave cave, Colony colony, PopulationSystem population, string mod, int people, (int Faction, Vector3 At)[] viewers, float hardship, Action<int, string> notice)
    {
        var town = cave.Growth;
        if (colony.Visitors.Count > 0 || cave.Groups.Count > 0 || town.Folk.Count >= Math.Min(MostPeople, colony.Beds) || town.Hungry > 0
            || TownEconomy.Has(cave, Good.Food) < Math.Max(10, 3 * TownEconomy.EatenADay(cave, hardship)))
        {
            colony.NextVisitor = world.GameHours + 2;
            return;
        }
        int number = town.LastFolk + 1;
        var dice = new Random(unchecked(cave.Seed * 17 + number * 6151));
        int at = dice.Next(Comers.Sum(c => c.Weight));
        string race = Comers[0].Race;
        foreach (var (r, weight) in Comers) if ((at -= weight) < 0) { race = r; break; }
        if (Peoples.PrinceComes(cave, number)) race = Townsfolk.Prince;
        if (OutsideSpawn(world, cave, viewers, Eyes(world), dice) is not { } from) return; // nobody appears before somebody's eyes: next turn
        var who = Townsfolk.Born(cave.Seed, number, "home-own", race);
        if (Come(world, cave, population, mod, people, number, race, from) is null) return;
        town.LastFolk = number;
        town.Stamp++;
        int price = (150 + 25 * (int)who.Skill.Max()) * (race == Townsfolk.Prince ? 3 : 1);
        colony.Visitors[number] = new() { Who = who, Until = world.GameHours + WaitHours, Price = price };
        colony.NextVisitor = world.GameHours + VisitorHours * (0.6 + 0.8 * dice.NextDouble());
        notice(colony.Founder, $"{who.Name} comes to {colony.Name} to ask for a place");
    }

    static Platoon? Come(World world, Cave cave, PopulationSystem population, string mod, int people, int number, string race, Vector3 from)
    {
        return Spawn(world, population, mod, OwnTag(cave, number), people, Residents.TownFolk, HomeOf(population.Data, cave), from, 1, race);
    }

    static int HomeOf(PopulationData data, Cave cave) => data.Sites.Where(s => s.Town.RoamingSquads.Count == 0).MinBy(s => FlatDistance(s.Position, cave.Mouth))?.Index ?? -1;

    /// The game's own death by hunger where they are seen; out of sight they are gone.
    static void Starve(World world, Cave cave, string mod, int number)
    {
        var p = world.Platoons.FindByTag(mod, OwnTag(cave, number));
        cave.Growth.Folk.Remove(number);
        cave.Growth.Stamp++;
        if (p is null) return;
        if (p.State == PlatoonState.Loaded && Members(world, p).FirstOrDefault(m => m.Cold.Medical is not null) is { Cold.Medical: { } body }) body.Hunger = -0.1f;
        else world.SystemOf<PopulationSystem>()!.DespawnPlatoon(world, p.Id);
        if (world.Platoons.Find(p.Id) is { } left) Release(world, left, mod);
    }

    /// The digs of the clan that its diggers worked on while nobody was there to see, with the pickaxes the town had.
    static void DigAway(World world, Cave cave, Colony colony, DigWork digs, double hours)
    {
        if (hours <= 1 || cave.Growth.Hungry > 0 || cave.Growth.Hands == 0 || colony.Open is not { } open) return;
        digs.Advance(world, open, (float)(Math.Min(hours, 1000) * DigWork.AwayPace / DigWork.RoomPeople * cave.Growth.Hands * DigWork.Diggers(cave)));
    }

    #region Children and those who move in

    /// Whether there is a body to do something with. A baby has none. A child has one like everybody else, and what happens to it happens to the child.
    static bool Body(World world, Cave cave, Colony colony, PopulationSystem population, string mod, int people, int number, Townsman one, (int Faction, Vector3 At)[] viewers)
    {
        var phase = Families.PhaseOf(one);
        if (phase == Phase.Baby) return false;
        if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is not null) return true;
        if (Peoples.IsSkeleton(one.Race) && cave.Growth.FrameLeft <= 0 && WakeFrame(world, cave, population, mod, number)) return true;
        // A skeleton comes out of the workshop it was built in, a hiver from outside.
        var home = Spot(cave, 0.75f);
        var workshop = Peoples.IsSkeleton(one.Race) ? Array.Find(colony.Digs, d => d.Finished && cave.Growth.Uses.TryGetValue(d.Id, out var use) && use == RoomUse.Machines) : null;
        if (workshop is not null) home = DigWork.Middle(workshop);
        if ((Townsfolk.PeopleOf(one.Race) == RoomUse.Hive ? OutsideSpawn(world, cave, viewers, Eyes(world), new Random(unchecked(cave.Seed + number + (int)world.Tick)))
            : workshop is not null ? world.Walkability.FloorNear(home.X, home.Y, workshop.Floor, 14) : Floor(world, cave, home)) is { } at) Come(world, cave, population, mod, people, number, one.Race, at);
        return false;
    }

    /// Whoever came for somebody whose move was cut short by a save.
    static void SendStrangers(World world, Cave cave, Colony colony, PopulationSystem population, string mod)
    {
        string prefix = cave.Id + "/colony/";
        foreach (var p in world.Platoons.All.Where(p => p.ModTags.GetValueOrDefault(mod)?.StartsWith(prefix, StringComparison.Ordinal) == true).ToArray())
            if (int.TryParse(p.ModTags[mod][prefix.Length..], out int number) && !cave.Growth.Folk.ContainsKey(number) && !colony.Visitors.ContainsKey(number) && !colony.Moving.ContainsKey(number)) population.DespawnPlatoon(world, p.Id);
    }

    /// Somebody of the clan takes the place that was made for them among the settlers, with all they are and have. There is no way back.
    static void MoveIn(World world, Cave cave, Colony colony, PopulationSystem population, string mod, int people, int number, CharacterId who, Action<int, string> notice)
    {
        var table = world.Characters;
        if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is not { } p || !table.TryResolveNext(who, out int slot) || table.Cold(slot) is not { IsPlayer: true } cold || cold.Faction != colony.Founder || !IsIn(cave, table.Next[slot].Position))
        {
            colony.Moving.Remove(number);
            if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is { } left) population.DespawnPlatoon(world, left.Id);
            return;
        }
        if (p.State != PlatoonState.Loaded || world.Squads.Find(p.SquadId) is not { Members.Count: > 0 } squad || world.Players.Of(colony.Founder) is not { } clan) return;
        colony.Moving.Remove(number);
        SquadManagement.Dismiss(world, clan, population.Data, who);
        if (cold.IsPlayer || world.Squads.Find(cold.SquadId) is not { } alone)
        {
            population.DespawnPlatoon(world, p.Id);
            return;
        }
        foreach (var standIn in squad.Members.ToArray()) table.Remove(standIn);
        squad.Members.Clear();
        alone.Members.Remove(who);
        world.Squads.Remove(alone.Id);
        squad.Members.Add(who);
        squad.Leader = who;
        (cold.Faction, cold.SquadId, cold.RoadPreference) = (people, squad.Id, population.Data.RoadPreferenceOf(people));
        var one = Townsfolk.Known(cave.Seed, number, cold);
        cave.Growth.Folk[number] = one;
        Townsfolk.Assign(cave);
        cave.Growth.Stamp++;
        notice(colony.Founder, $"{one.Name} lives in {colony.Name} now");
    }

    #endregion

    /// By day at their work, by night near the beds, and at the back of the cave while somebody attacks it.
    static void Live(World world, Cave cave, Colony colony, DigWork digs, string mod, int number, Townsman one, int index, bool raided)
    {
        if (world.Platoons.FindByTag(mod, OwnTag(cave, number)) is not { State: PlatoonState.Loaded } p || world.Squads.Find(p.SquadId) is not { } squad) return;
        bool visitor = colony.Visitors.ContainsKey(number), guard = one.Job == Job.Guard && !visitor && one.Grown >= 1;
        var data = world.SystemOf<PopulationSystem>()!.Data;
        var door = cave.Mouth + cave.Forward * (cave.Setback + 70);
        var deep = Spot(cave, 0.85f);
        if (squad.HomeCentre != (guard ? door : deep))
        {
            (squad.HomeCentre, squad.HomeRadius) = (guard ? door : deep, guard ? 120 : cave.Reach);
            world.Defer(new SetSquadPackages(squad.Id, [new SquadPackage(0, guard ? Residents.AttackEnemies : Residents.TownIdle)]) { Tick = world.Tick + 1 });
        }
        foreach (var (id, cold, at) in Members(world, p))
        {
            if (colony.Turn % 8 == index % 8 || cold.Name != one.Name)
            {
                cold.Name = one.Name;
                Townsfolk.Teach(one, cold);
            }
            if (one.Sex == 0 && !visitor) one.Sex = Townsfolk.PeopleOf(one.Race) is RoomUse.Hive or RoomUse.Machines || cold.Appearance?.Loadout is not { } kit ? (byte)0 : kit.Female ? (byte)2 : (byte)1;
            if (one.Grown < 1 || !Stature.IsGrown(cold)) Families.Dress(world, data, id, cold, one.Grown);
            if (AtTurret(world, cave, colony, number, id, cold, at, guard && (raided || cave.Growth.Defence.Coming is { Here: true }))) continue; // also while they talk
            if (cold is { InSomething: HeldState.Bed, Medical: { Incapacitated: false } well } && Peoples.IsSkeleton(one.Race) && well.Parts.All(part => part.Flesh >= part.MaxHp - 1)) world.Fixtures.LeaveBed(world, id); // nothing to mend, and it does not sleep
            if (!CanWalk(cold) || cold.SlaveOwner >= 0) continue; // a slave does not come home because it is told to
            bool alarm = raided && cave.Growth.Defence.Alarm && one.Grown >= 1 && !visitor;
            if (!visitor) Outfit(cave, data, number, one, cold);
            else if (cold.Inventory is { } empty && empty.All().Where(i => Armory.IsWeapon(i) || i.Record == Pickaxe.Item).ToArray() is { Length: > 0 } brought) // they come with nothing
            {
                foreach (var item in brought) empty.Remove(item);
                Armory.Hands(data, cold);
            }
            if ((guard || alarm) && Fight(world, cave, data, mod, id, cold, at)) continue;
            if (!raided && !visitor && Tends(world, cave, colony, data, one, id, cold, at)) continue;
            bool day = Peoples.AtWork(one.Race, world.Hour, 7, 20);
            Vector2 to;
            Bench? bench = null;
            if (visitor) to = door + new Vector2(-cave.Forward.Y, cave.Forward.X) * 30;
            else if (raided && !guard && !alarm) to = deep;
            else if (guard && cave.Growth.Defence.Post == GuardPost.Inside || alarm) to = Spot(cave, 0.45f) + new Vector2(-cave.Forward.Y, cave.Forward.X) * (index % 5 - 2) * 12;
            else if (guard && cave.Growth.Defence.Post == GuardPost.Rounds) to = Spot(cave, 0.1f + 0.2f * ((index + (int)(world.GameHours * 2)) % 5));
            else if (one.Grown < Families.LearnsFrom) to = Spot(cave, 0.45f + 0.1f * ((index + (int)world.GameHours) % 5)); // about the cave, never near the mouth
            else if (one.Job == Job.Digger && day && cave.Growth.Hungry <= 0 && colony.Open is { Finished: false } open)
            {
                if (!DigWork.Armed(cold)) to = Spot(cave, 0.5f); // waits for a pickaxe
                else
                {
                    if (digs.SendToRoom(world, open, id, open.People + index) is { } rock && Vector3.DistanceSquared(at, rock) > 16 * 16) world.GiveOrder(id, TaskType.MoveCusOrdered, point: rock);
                    continue;
                }
            }
            else if (guard || one.Job == Job.Scout && day) to = door + new Vector2(-cave.Forward.Y, cave.Forward.X) * (index % 5 - 2) * 22;
            else if (day && BenchOf(colony, one.Job, index) is { } own)
            {
                bench = own;
                var way = Vector2.Normalize(new Vector2(at.X, at.Z) - own.At + new Vector2(0.01f, 0)); // from the side they come from
                to = own.At + way * 22 + new Vector2(-way.Y, way.X) * (index % 3 - 1) * 8;
            }
            else if (day && Array.Find(colony.Digs, d => d.Finished && cave.Growth.Uses.TryGetValue(d.Id, out var use) && use == Townsfolk.RoomFor(one.Job)) is { } room) to = DigWork.Middle(room, index % 3 * 16 - 16, index % 2 * 40 - 20);
            else if (day) to = Spot(cave, 0.35f + 0.12f * ((index + (int)world.GameHours / 2) % 5));
            else to = colony.Digs.Where(d => d.Finished && cave.Growth.Uses.GetValueOrDefault(d.Id) == RoomUse.Home && d is { IsRamp: false, Downward: false }).ToArray() is { Length: > 0 } homes
                ? DigWork.Middle(homes[index % homes.Length], index % 4 * 14 - 20, index % 2 * 40 - 20) : Spot(cave, 0.6f + 0.08f * (index % 4));
            if (bench is { } tool) digs.AtWork(world, cave, one.Job, id, cold, at, tool.At, tool.Clip);
            if (cold.Running?.Row == TaskType.MoveCusOrdered) continue;
            float level = Array.Find(colony.Digs, d => d.Finished && d.IsOpenAt(to))?.Floor ?? cave.FloorAt(to.X, to.Y);
            if (world.Walkability.FloorNear(to.X, to.Y, level, 14) is not { } goal || Vector3.DistanceSquared(at, goal) <= (bench is null ? 24 * 24 : 10 * 10)) continue;
            if (bench is not null && colony.Nearest.TryGetValue(number, out var stood) && Vector3.DistanceSquared(at, stood) < 2 * 2) continue; // the furniture lets nobody any closer
            colony.Nearest[number] = at;
            world.GiveOrder(id, TaskType.MoveCusOrdered, point: goal);
        }
        if (one.Job == Job.Digger && !visitor) CountHands(world, cave, mod);
    }

    /// The machine somebody works at: those of a trade share what there is.
    static Bench? BenchOf(Colony colony, Job job, int who)
    {
        if (job == Job.HiveWorker) job = Job.Farmer;
        if (job == Job.Technician && colony.Frame is { } frame) return frame;
        int count = colony.Benches.Count(b => b.Job == job);
        return count == 0 ? null : colony.Benches.Where(b => b.Job == job).ElementAt(who % count);
    }

    static (string[] Turrets, int Walls) Works(World world, PopulationData data, Cave cave, Colony colony)
    {
        var turrets = new List<string>();
        int walls = 0;
        var production = world.SystemOf<Meitou.Simulation.Production.ProductionSystem>();
        foreach (var s in world.Buildings.All)
        {
            if (s.Owner != colony.Founder || s is not { Complete: true, Destroyed: false, Stowed: false } || FlatDistance(s.Position, cave.Mouth) > 450 && !IsInTown(cave, colony.Digs, s.Position)) continue;
            if (production?.Data(s.Record)?.Function == Meitou.Data.World.ObjectRanges.TurretFunction) turrets.Add(s.Id);
            else if (data.Db.Find(s.Record)?.GetString("building group", "") == "Defensive Wall") walls++;
        }
        turrets.Sort(StringComparer.Ordinal);
        return ([.. turrets], walls);
    }

    static void CountHands(World world, Cave cave, string mod) => cave.Growth.Hands = cave.Growth.Folk.Count(f => f.Value.Job == Job.Digger
        && world.Platoons.FindByTag(mod, OwnTag(cave, f.Key)) is { State: PlatoonState.Loaded } p && Members(world, p).Any(m => DigWork.Armed(m.Cold)));

    /// A point of the cave, by how far in it is: 0 at the mouth, 1 at the end of the first way in.
    static Vector2 Spot(Cave cave, float part)
    {
        float at = Math.Clamp(part, 0, 0.999f) * cave.Segments.Length;
        var s = cave.Segments[(int)at];
        return Vector2.Lerp(s.A, s.B, at - (int)at);
    }
}
