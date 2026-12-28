namespace Excavation;

/// What a town can find out, in three branches of four, and one more past the crafts. The number is what the save and the network know it by.
enum Study : byte
{
    Props, SharperPicks, Timbering, GreatHalls,
    MushroomBeds, DryingRacks, BetterForge, PackFrames,
    Drill, RoadWatch, SecondWatch, Infirmary,
    Assembly,
}

/// The research of a town: its researchers work on one thing at a time, in a study they dug, and books run out on it.
static class TownStudies
{
    internal const int Count = 13, Depth = 4;
    internal static readonly string[] Branches = ["Digging", "Crafts", "Defence"];

    internal static readonly (string Name, string Does)[] All =
    [
        ("Props", "Room for one more room."),
        ("Sharper picks", "Rooms are dug a quarter faster."),
        ("Timbering", "The next room starts a quarter sooner."),
        ("Great halls", "Room for one more room."),
        ("Mushroom beds", "A tenth more food is grown."),
        ("Drying racks", "A tenth less food is eaten."),
        ("Better forge", "Pickaxes take a third less iron."),
        ("Pack frames", "Caravans bring a third more goods."),
        ("Drill", "Guards learn twice as fast."),
        ("Road watch", "Fewer caravans are robbed."),
        ("Second watch", "One more guard at each guard room."),
        ("Infirmary", "The hungry hold out twice as long."),
        ("Assembly", "Technicians can build a skeleton."),
    ];

    internal static int BranchOf(Study s) => s == Study.Assembly ? 1 : (int)s / Depth;
    internal static int Level(Study s) => s == Study.Assembly ? Depth : (int)s % Depth;
    /// In days of one ordinary researcher.
    internal static double Days(Study s) => 6 + 6 * Level(s);
    internal static int Books(Study s) => 1 + Level(s);

    /// The one before it; and for the last of a branch, also the second of the next branch.
    internal static Study[] Before(Study s) => Level(s) switch
    {
        0 => [], Depth => [Study.PackFrames], Depth - 1 => [s - 1, (Study)((BranchOf(s) + 1) % Branches.Length * Depth + 1)], _ => [s - 1],
    };

    internal static bool Knows(Cave cave, Study s) => cave.Growth.Studied.TryGetValue((int)s, out double done) && done >= Days(s);

    internal static bool Open(Cave cave, Study s) => !Knows(cave, s) && Array.TrueForAll(Before(s), b => Knows(cave, b));

    /// 1, or that much once they know it.
    internal static double With(Cave cave, Study s, double factor) => Knows(cave, s) ? factor : 1;

    internal static Study? Current(Cave cave) => cave.Growth.Studying is { } now ? (Study)now : null;

    /// The town takes something up. What was begun before is kept, books and all.
    internal static void Take(Cave cave, Study s) => cave.Growth.Studying = (int)s;

    /// A day of it. Nothing happens without a study, a researcher and books.
    internal static void Day(Cave cave)
    {
        var town = cave.Growth;
        if (town.Rooms(RoomUse.Study) == 0) return;
        if (Current(cave) is not { } now || !Open(cave, now))
        {
            // Left alone, a town goes for the easiest, and among those each has its own mind.
            var open = Enumerable.Range(0, Count).Select(i => (Study)i).Where(s => Open(cave, s)).OrderBy(Level).ThenBy(s => (BranchOf(s) + (cave.Seed & 0xffff)) % Branches.Length).ToArray();
            town.Studying = open.Length > 0 ? (int)open[0] : null;
            if (open.Length == 0) return;
            now = open[0];
        }
        double work = Townsfolk.Hands(cave, Job.Scholar) * (1 + 0.2 * TownLevels.Extra(cave, RoomUse.Study));
        if (work <= 0) return;
        if (!town.Studied.TryGetValue((int)now, out double done))
        {
            if (TownEconomy.Has(cave, Good.Books) < Books(now)) return;
            TownEconomy.Add(cave, Good.Books, -Books(now));
        }
        town.Studied[(int)now] = done = Math.Min(Days(now), done + Math.Min(work, 3));
        if (done >= Days(now)) (town.Studying, town.Learned) = (null, (int)now);
    }
}
