using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;

namespace Excavation;

/// How far somebody has grown. A baby is only known by name; a youth learns a trade.
enum Phase : byte { Adult, Baby, Child, Youth }

/// The children of a town of players: who has them, what they take after, and how they grow. Counted by whole days, whether anybody is near or not.
static class Families
{
    internal const float GrowDays = 24, WalksFrom = 0.1f, LearnsFrom = 0.5f, MostInherited = 35;
    const float ChildShare = 0.4f; // of what they will take after their parents, at the end of childhood
    const double FoodDays = 5;
    const int MostPerCouple = 2;

    /// Slower than the grown and eats less. Kept by the game with the character.
    internal static StatusEffect Small = null!;

    internal static void Install(ModContext c)
    {
        c.AddSystem("wardrobe", _ => new Wardrobe(), SystemAnchor.End);
        Small = c.AddStatusEffect(new("excavation-child", "Child")
    {
        Description = "Still growing.", Terms = [new(ModifierTarget.Of(BodyNumber.RunSpeed), ModifierOp.Multiply, 0.7f), new(ModifierTarget.Of(BodyNumber.HungerRate), ModifierOp.Multiply, 0.5f)],
        });
    }

    /// In a town of others the second of a family can be a child: one in so many of the people, and never one more than there would be.
    internal static float Young(Cave cave, int number, string post, Townsman one)
    {
        var folk = cave.Growth.Folk;
        if (Townsfolk.PeopleOf(one.Race) is not (RoomUse.Home or RoomUse.Yard) || !post.StartsWith("home-", StringComparison.Ordinal)
            || !folk.Any(f => f.Key != number && f.Value.Post == post && f.Value.Grown >= 1) || folk.Any(f => f.Value.Post == post && f.Value.Grown < 1)
            || folk.Values.Count(o => o.Grown < 1) >= Math.Min(Children.MostInTown, folk.Count / Children.OneIn)) return 1;
        var dice = new Random(unchecked(cave.Seed * 47 + number * 6151));
        return dice.Next(2) == 0 ? 1 : 0.15f + 0.7f * dice.NextSingle();
    }

    internal static Phase PhaseOf(Townsman one) => one.Grown >= 1 ? Phase.Adult : one.Grown < WalksFrom ? Phase.Baby : one.Grown < LearnsFrom ? Phase.Child : Phase.Youth;

    /// How much of what they take after their parents shows by now.
    internal static float Share(float grown) => grown >= 1 ? 1 : grown < WalksFrom ? 0 : grown < LearnsFrom ? ChildShare * (grown - WalksFrom) / (LearnsFrom - WalksFrom)
        : ChildShare + (1 - ChildShare) * (grown - LearnsFrom) / (1 - LearnsFrom);

    /// Skeletons are made and hivers come out of their queen.
    static bool Fertile(Townsman one) => one.Sex != 0 && one.Grown >= 1 && Townsfolk.PeopleOf(one.Race) is RoomUse.Home or RoomUse.Yard;

    static bool Related(int a, Townsman one, int b, Townsman other) => one.Father == b || one.Mother == b || other.Father == a || other.Mother == a
        || one.Father != 0 && (one.Father == other.Father || one.Mother == other.Mother);

    /// Each skill comes from the father or the mother and a little from the other, with some luck: a head start, and never more than that.
    internal static Townsman Child(int seed, int number, int fatherNumber, Townsman father, int motherNumber, Townsman mother)
    {
        var dice = new Random(unchecked(seed * 43 + number * 7907 + 86028121));
        var one = Townsfolk.Born(seed, number, father.Post, dice.Next(2) == 0 ? father.Race : mother.Race);
        (one.Father, one.Mother, one.Grown) = (fatherNumber, motherNumber, 0);
        double gift = dice.NextDouble();
        var drawn = one.Gift;
        if (gift < 0.9) one.Gift = gift < 0.45 ? father.Gift : mother.Gift;
        if (one.Gift == Vocation.None) one.Gift = drawn;
        if (one.Second == one.Gift) one.Second = Vocation.None;
        if (one.Weak == one.Gift || one.Weak == one.Second) one.Weak = Vocation.None;
        for (int i = 0; i < Townsman.Vocations; i++)
        {
            bool his = dice.Next(2) == 0;
            float most = his ? father.Skill[i] : mother.Skill[i], other = his ? mother.Skill[i] : father.Skill[i];
            float strong = father.Gift == mother.Gift && one.Gift == father.Gift && one.Gift == (Vocation)(i + 1) ? 1.15f : 1;
            // Never worse off than any stranger who comes asking for a place.
            one.Skill[i] = Math.Min(MostInherited, Math.Max(one.Skill[i], 0.4f * (0.75f * most + 0.25f * other) * (0.85f + 0.3f * dice.NextSingle()) * strong));
        }
        return one;
    }

    internal static void Day(Cave cave)
    {
        var (town, folk) = (cave.Growth, cave.Growth.Folk);
        foreach (var one in folk.Values.Where(o => o.Grown < 1 && town.Hungry <= 0)) // hunger holds them back
        {
            var before = PhaseOf(one);
            one.Grown = one.Grown + 1 / GrowDays >= 0.999f ? 1 : one.Grown + 1 / GrowDays;
            // They pick up something wherever there is work to look at.
            if (before == Phase.Youth)
                foreach (var (use, v) in Schools)
                    if (town.Rooms(use) > 0 && one.Skill[(int)v - 1] is var now && now < MostInherited) one.Skill[(int)v - 1] = Math.Min(MostInherited, now + 0.3f);
            if (one.Grown >= 1)
            {
                if (one.Job != Job.None) one.Chosen = true; // what they were taught
                cave.Colony?.News.Add($"{one.Name} of {cave.Colony.Name} is grown up");
            }
        }

        if (cave.Colony is not { } colony) return; // elsewhere others come to live in place of who is gone
        foreach (var one in folk.Values) if (one.Partner != 0 && !folk.ContainsKey(one.Partner)) one.Partner = 0;
        var dice = new Random(unchecked(cave.Seed * 59 + (int)Math.Floor((town.Counted ?? 0) / 24) * 6869));
        var free = folk.Where(f => Fertile(f.Value) && f.Value.Partner == 0).ToArray();
        if (dice.NextDouble() < 0.3)
            foreach (var (id, she) in free.Where(f => f.Value.Sex == 2))
                if (free.Where(f => f.Value.Sex == 1 && !Related(id, she, f.Key, f.Value)).Select(f => f.Key).ToArray() is { Length: > 0 } men)
                {
                    int he = men[dice.Next(men.Length)];
                    (she.Partner, folk[he].Partner) = (he, id);
                    break; // one couple a day
                }

        foreach (var (id, she) in folk.Where(f => f.Value is { Sex: 2, Partner: not 0 } && Fertile(f.Value)).ToArray())
        {
            // A home, a bed, and food for more than today.
            if (town.Homes == 0 || folk.Count >= Math.Min(TownLife.MostPeople, colony.Beds) || town.Hungry > 0 || TownEconomy.Has(cave, Good.Food) < FoodDays * (folk.Count + 1)
                || folk.Values.Count(o => o.Mother == id && o.Grown < 1) >= MostPerCouple || dice.NextDouble() >= 0.12) continue;
            int number = ++town.LastFolk;
            var born = folk[number] = Child(cave.Seed, number, she.Partner, folk[she.Partner], id, she);
            colony.News.Add($"{born.Name} was born in {colony.Name}");
        }
    }

    static readonly (RoomUse Use, Vocation Of)[] Schools =
        [(RoomUse.Study, Vocation.Scholar), (RoomUse.Guards, Vocation.Warrior), (RoomUse.Guards, Vocation.Archer), (RoomUse.Workshop, Vocation.Builder), (RoomUse.Workshop, Vocation.Artisan)];

    /// What a youth can be taught. Nothing with a pickaxe or a weapon in it, and nothing outside.
    internal static bool CanLearn(Job job) => job is Job.Smith or Job.Cook or Job.Farmer or Job.Trader or Job.Medic or Job.Scholar;

    /// The body goes with the age: its size, its pace, clothes and empty hands.
    internal static void Dress(World world, Meitou.Simulation.Population.PopulationData data, CharacterId id, CharacterCold cold, float grown)
    {
        if (grown >= 1)
        {
            if (Small.On(world, id) is not null) Small.Remove(world, id);
            if (!Stature.IsGrown(cold)) Stature.Set(data, cold, 1);
            return;
        }
        if (cold.Inventory is { } bag && bag.All().Where(i => i.Type is FcsRecordType.Weapon or FcsRecordType.Crossbow || i.Record == Pickaxe.Item).ToArray() is { Length: > 0 } theirs)
        {
            foreach (var item in theirs) bag.Remove(item);
            Armory.Hands(data, cold);
        }
        if (Small.On(world, id) is null) Small.Apply(world, id, double.PositiveInfinity);
        world.SystemOf<Wardrobe>()?.Cover(world, id, cold);
        float size = MathF.Floor(grown * 20) / 20; // drawn anew twenty times in all
        if (!Stature.IsAt(cold, size)) Stature.Set(data, cold, size);
    }
}
