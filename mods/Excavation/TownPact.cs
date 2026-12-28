namespace Excavation;

/// A town of strangers under the protection of a clan: it stays its own, always listens to them, and puts something by for them every day it eats.
/// It is asked for in a talk, never taken with a click, and only a town that really trusts them says yes.
static class TownPact
{
    internal const int Asks = 80; // the trust it takes
    const int Ends = 50, PerHead = 4, MostDays = 30;

    /// The clan that protects it, or -1.
    internal static int Of(Cave cave) => cave.Growth.Shield.Count > 0 ? cave.Growth.Shield.Keys.First() : -1;

    internal static bool Offer(Cave cave, int faction)
    {
        if (Of(cave) >= 0 || TownEconomy.Trust(cave, faction) < Asks) return false;
        cave.Growth.Shield[faction] = 0;
        return true;
    }

    /// What they put by, handed over whole.
    internal static int Collect(Cave cave, int faction)
    {
        int cats = (int)cave.Growth.Shield.GetValueOrDefault(faction);
        if (cats > 0) cave.Growth.Shield[faction] -= cats;
        return cats;
    }

    internal static void Day(Cave cave)
    {
        if (Of(cave) is not (>= 0 and var faction)) return;
        if (Lapse(cave)) return;
        if (cave.Growth.Hungry <= 0) cave.Growth.Shield[faction] = Math.Max(cave.Growth.Shield[faction], Math.Min(cave.Growth.Shield[faction] + PerHead * cave.Growth.People, MostDays * PerHead * cave.Growth.People));
    }

    /// Over once they trust the clan too little.
    internal static bool Lapse(Cave cave)
    {
        if (Of(cave) is not (>= 0 and var faction) || TownEconomy.Trust(cave, faction) >= Ends) return false;
        cave.Growth.Shield.Clear();
        return true;
    }

    /// Those who protect a town always have a say; others earn theirs and use it up.
    internal static double Voice(Cave cave, int faction) => Of(cave) == faction ? 1 : cave.Growth.Voices.GetValueOrDefault(faction);

    internal static void Spend(Cave cave, int faction)
    {
        if (Of(cave) == faction) return;
        double left = Voice(cave, faction) - 1;
        if (left < 0.01) cave.Growth.Voices.Remove(faction);
        else cave.Growth.Voices[faction] = left;
    }
}
