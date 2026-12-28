using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace Excavation;

/// What a town keeps in store. Food is counted in meals: one feeds a person for a day.
enum Good : byte { Materials, Iron, Fabrics, Food, Books }

/// What an underground town has, eats and gets. It lives by itself, just about: what it grows and the caravans feed its people, and what is left over
/// lets it dig. All of it is counted in whole game hours, one after the other, so that a year nobody saw gives the same as a year watched.
static class TownEconomy
{
    internal const int Kinds = 5;
    internal const double CaravanHours = 48, HungryHours = 120, LeaveHours = 48, ReturnHours = 72, FallHours = 240, StarveHours = 72, DeathHours = 24;
    internal const double ReserveDays = 3, FirstDays = 10, MostDays = 30, MostGoods = 40, PickaxeIron = 2;
    internal const double BuyTrust = 40, MostTrust = 100;
    const double Farm = 0.85, Load = 0.8, RoomFarm = 1, Robbed = 0.25, Scouts = 0.1, Farmers = 0.2; // of what those who first lived there eat in a day
    const double OwnFarmer = 4, HiveFood = 1.5, Scrap = 0.25; // meals and iron plates a day of one worker of a hive and one technician
    const int FirstGoods = 6;
    const double GatherHours = 6; // of one piece from the store to where the next room will be

    internal static string ItemOf(Good good) => good switch { Good.Materials => "580-gamedata.base", Good.Iron => Pickaxe.IronPlate, Good.Books => "16855-nodes_otto1.mod", _ => "584-gamedata.base" };

    /// The goods a room takes, by its use.
    internal static Good Takes(int use) => use switch { 0 or (int)RoomUse.Hive => Good.Materials, 2 => Good.Fabrics, _ => Good.Iron };

    internal static double Has(Cave cave, Good good) => cave.Growth.Stock.GetValueOrDefault((int)good);

    internal static double Most(Cave cave, Good good) => good == Good.Food ? MostDays * Math.Max(1, cave.Growth.People) : MostGoods;

    internal static double Add(Cave cave, Good good, double amount)
    {
        double had = Has(cave, good), now = Math.Clamp(had + amount, 0, Math.Max(had, Most(cave, good)));
        cave.Growth.Stock[(int)good] = now;
        return now - had;
    }

    /// Those who are there to eat.
    internal static int Eaters(Cave cave) => Math.Max(0, cave.Growth.People - 2 * cave.Growth.Away - cave.Growth.Missing);

    /// Those of the families who are still there. Guards, traders and the leader stay to the end.
    static int Left(Cave cave) => 2 * (cave.Growth.Families - cave.Growth.Away) - cave.Growth.Missing;

    /// A meal is what an ordinary human needs for a day. The others by the hunger of their race in the game, children half.
    static double Mouths(Cave cave)
    {
        var folk = cave.Growth.Folk;
        double eat = 0;
        foreach (var one in folk.Values) eat += Townsfolk.Appetite(one.Race) * (one.Grown < 1 ? 0.5 : 1);
        return folk.Count == 0 ? Eaters(cave) : eat * Eaters(cave) / (cave.Colony is null ? Math.Max(folk.Count, 1) : Math.Max(cave.Growth.People, 1));
    }

    internal static double EatenADay(Cave cave, float hardship) => hardship <= 0 ? 0 : Mouths(cave) * (0.85 + 0.15 * hardship)
        * (1.1 - 0.1 * Townsfolk.Cover(cave, Job.Cook)) * TownStudies.With(cave, Study.DryingRacks, 0.9); // a cook wastes less

    /// The caravans that come through count as well, spread over the days.
    internal static double GrownADay(Cave cave) => cave.Colony is not null ? GrownByOwn(cave) : TownStudies.With(cave, Study.MushroomBeds, 1.1) * cave.Growth.Home * (Farm - Farmers + Farmers * Townsfolk.Cover(cave, Job.Farmer)) + (cave.Growth.Homes + TownLevels.Extra(cave, RoomUse.Home)) * RoomFarm + HiveFood * TownLevels.Worth(cave, RoomUse.Hive);

    /// A town of players has nobody but its farmers: an ordinary one feeds four.
    static double GrownByOwn(Cave cave)
    {
        double farmers = 0;
        foreach (var one in cave.Growth.Folk.Values) if (one.Job == Job.Farmer) farmers += Townsfolk.Worth(one);
        return TownStudies.With(cave, Study.MushroomBeds, 1.1) * OwnFarmer * farmers + (cave.Growth.Homes > 0 ? TownLevels.Extra(cave, RoomUse.Home) * RoomFarm : 0) + HiveFood * TownLevels.Worth(cave, RoomUse.Hive);
    }

    internal static double Days(Cave cave, float hardship) => EatenADay(cave, hardship) is > 0 and var eaten ? Has(cave, Good.Food) / eaten : MostDays;

    /// Digging takes strength: nobody starts a room on the last meals.
    internal static bool CanDig(Cave cave, float hardship) => cave.Growth.Counted is null
        || cave.Growth.AskLeft < 1 && cave.Growth.Away == 0 && cave.Growth.Short <= 0 && Days(cave, hardship) >= ReserveDays;

    /// Who lives there now, and all the hours since the last time.
    internal static void Count(double now, Cave cave, int home, int people, int families, int homes, float hardship)
    {
        var town = cave.Growth;
        (town.Home, town.People, town.Families, town.Homes) = (home, people, families, homes);
        if (town.Counted is null)
        {
            // A town the player finds, or one from an older save, has something put by.
            town.Counted = Math.Floor(now);
            town.NextCaravan = town.Counted + CaravanHours / 2 + (uint)cave.Seed % (int)(CaravanHours / 2);
            foreach (var good in (Good[])[Good.Materials, Good.Iron, Good.Fabrics]) Add(cave, good, FirstGoods);
            Add(cave, Good.Food, FirstDays * people);
            town.Armory.Stock(2);
            if (town.Next is null && town.NextRoom is null && town.Uses.Count == 0) TownCouncil.Plan(cave, []);
            while (town.AskLeft >= 1 && Gather(cave)) { }
        }
        while (town.Counted + 1 <= now) Hour(cave, hardship);
    }

    static void Hour(Cave cave, float hardship)
    {
        var town = cave.Growth;
        double hour = (town.Counted ?? 0) + 1;
        town.Counted = hour;
        if (cave.Colony is not null) (town.People, town.Families) = (town.Folk.Count, (town.Folk.Count + 1) / 2);
        if (hour >= town.NextCaravan) Caravan(cave, hour);
        double eat = EatenADay(cave, hardship) / 24, there = Has(cave, Good.Food) + GrownADay(cave) / 24;
        Add(cave, Good.Food, GrownADay(cave) / 24 - eat);
        if (there < eat) town.Short += (eat - there) / eat * TownStudies.With(cave, Study.Infirmary, 0.5);
        else if (Has(cave, Good.Food) >= 24 * eat) town.Short = Math.Max(0, town.Short - 1);
        // Three days without food, and from then on one more every day.
        if (town.Short >= StarveHours && Left(cave) > 0 && Townsfolk.AnyEats(cave))
        {
            town.Short -= DeathHours * (0.5 + 0.5 * Math.Min(1, Townsfolk.Cover(cave, Job.Medic))); // twice as fast with nobody to look after the weak
            town.Deaths++;
            town.Missing++;
        }
        if (Has(cave, Good.Food) < EatenADay(cave, hardship)) // living from one caravan to the next is hunger as well
        {
            town.Hungry = Math.Max(town.Hungry, 0) + 1;
            // Those of the newest rooms go first.
            if (GrownADay(cave) < EatenADay(cave, hardship) /* once they grow enough for who is left, nobody else has to go */ && town.Hungry >= HungryHours && (town.Hungry - HungryHours) % LeaveHours == 0 && Left(cave) >= 2 && Townsfolk.AnyEats(cave)) town.Away++;
        }
        else
        {
            town.Hungry = Math.Min(town.Hungry, 0) - 1;
            if (town.Hungry <= -ReturnHours && town.Away + town.Missing > 0)
            {
                town.Hungry = 0;
                if (town.Away > 0) town.Away--;
                else town.Missing = Math.Max(0, town.Missing - 2);
            }
        }
        if (hour % 24 == 0)
        {
            Townsfolk.Day(cave);
            Families.Day(cave);
            Peoples.Day(cave);
            TownPact.Day(cave);
            TownStudies.Day(cave);
            Add(cave, Good.Iron, Scrap * TownLevels.Worth(cave, RoomUse.Machines)); // out of what others throw away
        }
        TownLevels.Hour(cave, hour);
        Peoples.Hour(cave);
        Armory.Hour(cave, hour);
        if (hour % GatherHours == 0 && town.AskLeft >= 1) Gather(cave);
    }

    /// One more piece for the next room out of their own store.
    static bool Gather(Cave cave)
    {
        var good = Takes(cave.Growth.AskItem);
        if (Has(cave, good) < 1) return false;
        Add(cave, good, -1);
        cave.Growth.AskLeft--;
        return true;
    }

    static void Caravan(Cave cave, double hour)
    {
        var town = cave.Growth;
        if (cave.Colony is not null && !town.Folk.Values.Any(o => o.Job == Job.Trader)) // nobody to trade with
        {
            (town.NextCaravan, town.Came) = (hour + CaravanHours, 0);
            return;
        }
        var dice = new Random(unchecked(cave.Seed * 31 + town.Caravans++ * 7919 + 52361));
        town.NextCaravan = hour + CaravanHours;
        bool robbed = dice.NextDouble() < (Robbed - Scouts * Townsfolk.Cover(cave, Job.Scout)) * TownStudies.With(cave, Study.RoadWatch, 0.5);
        double trade = 0.7 + 0.3 * Townsfolk.Cover(cave, Job.Trader);
        trade *= TownStudies.With(cave, Study.PackFrames, 1.35) * (1 + 0.1 * TownLevels.Extra(cave, RoomUse.Shop));
        if (cave.Colony is not null) trade *= Math.Clamp(town.Folk.Count / 20.0, 0.2, 1); // few people have little to sell
        if (town.Lost > 0) { town.Lost--; robbed = true; }
        town.Came = robbed ? 0 : 1;
        if (robbed) return;
        Add(cave, Good.Food, town.Home * Load);
        Add(cave, Good.Materials, dice.Next(2, 5) * trade);
        Add(cave, Good.Iron, dice.Next(2, 5) * trade);
        Add(cave, Good.Fabrics, dice.Next(1, 4) * trade);
        if (dice.NextDouble() < 0.35) Add(cave, Good.Books, 1);
        Armory.Buy(cave);
    }

    /// The last family is dead or gone, and there is still nothing to eat.
    internal static bool Fell(Cave cave) => Left(cave) < 2 && cave.Growth.Short > StarveHours + FallHours;

    /// Hours until the next one dies if no food comes at all. -1 while nobody goes without.
    internal static int NextDeath(Cave cave) => cave.Growth.Short <= 0 || Left(cave) <= 0 ? -1 : (int)Math.Ceiling(Math.Max(0, StarveHours - cave.Growth.Short));

    /// Iron for a piece of a smith, if they have it. A good one wastes less.
    internal static bool Forge(Cave cave, double iron)
    {
        iron *= (1.5 - 0.5 * Townsfolk.Cover(cave, Job.Smith)) * TownStudies.With(cave, Study.BetterForge, 2 / 3.0) * Math.Max(0.6, 1 - 0.1 * TownLevels.Extra(cave, RoomUse.Workshop));
        if (Has(cave, Good.Iron) < iron) return false;
        Add(cave, Good.Iron, -iron);
        return true;
    }

    #region Trust and trade

    internal static double Trust(Cave cave, int faction) => cave.Growth.Trust.GetValueOrDefault(faction);

    /// Slow to earn.
    internal static void Earn(Cave cave, int faction, double amount) =>
        cave.Growth.Trust[faction] = Math.Min(MostTrust, Trust(cave, faction) + amount);

    /// And lost at once. Returns who lost it.
    internal static int[] Betrayed(Cave cave, Func<int, bool> hostile)
    {
        int[] lost = [.. cave.Growth.Trust.Keys.Union(cave.Growth.Voices.Keys).Where(hostile)];
        foreach (int faction in lost) { cave.Growth.Trust.Remove(faction); cave.Growth.Voices.Remove(faction); cave.Growth.Shield.Remove(faction); }
        return lost;
    }

    /// What one costs. They are far from any road, and the price says so.
    internal static int Price(PopulationData data, Good good) => good == Good.Food ? 0 : Math.Max(1, (data.Items.Info(ItemOf(good))?.Value ?? 0) * 3 / 2);

    /// They do not sell what the next room takes.
    internal static int ForSale(Cave cave, Good good) => good == Good.Food ? 0
        : (int)Math.Max(0, Has(cave, good) - (cave.Growth.Next is not null && Takes(cave.Growth.AskItem) == good ? cave.Growth.AskLeft : 0) - PickaxeIron * (good == Good.Iron ? 2 : 0));

    /// In the game a level of hunger lasts 60 hours, a little longer for who rests: a day takes 0.36 of one.
    internal static double Meals(ItemInstance food) => food.Nutrition / 0.36;

    /// Food into the store, the smallest pieces first, up to so many meals.
    internal static double Feed(Cave cave, int faction, Inventory bag, double most)
    {
        double gave = 0;
        while (gave < most && Has(cave, Good.Food) + 0.5 < Most(cave, Good.Food)
            && bag.All().Where(i => i.IsFood && i.Nutrition > 0).MinBy(i => i.Nutrition) is { } piece)
        {
            double meals = Meals(piece);
            bag.RemoveOne(piece);
            Add(cave, Good.Food, meals);
            gave += meals;
        }
        // A day of food for the whole town is worth as much as the goods of half a room.
        if (gave > 0) Earn(cave, faction, 2.5 * gave / Math.Max(1, Eaters(cave)));
        return gave;
    }

    #endregion
}
