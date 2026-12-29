namespace Excavation;

enum TownKind { Ordinary, Dangerous, Lawless }

/// What a town is like. A pure function of its seed: nothing to save or to send.
static class TownCharacter
{
    /// Sells what the cities forbid: hashish and hemp.
    const string DrugShop = "51762-rebirth.mod";

    /// Towns of worlds saved before there were characters stay ordinary.
    public static TownKind Of(int seed)
    {
        if (!TownPlaces.IsPlaced(seed)) return TownKind.Ordinary;
        uint h = unchecked((uint)seed * 2654435761u);
        h = unchecked((h ^ h >> 15) * 2246822519u);
        return ((h ^ h >> 13) % 100) switch { < 50 => TownKind.Ordinary, < 78 => TownKind.Dangerous, _ => TownKind.Lawless };
    }

    /// One sentence for a rumour and for whoever walks in, empty for an ordinary town.
    public static string Hint(int seed) => Of(seed) switch
    {
        TownKind.Dangerous => " Mind your purse there.",
        TownKind.Lawless => " They sell anything there, but steal or fight and the guards will bury you.",
        _ => "",
    };

    public static string Supplies(int seed, string ordinary) => Of(seed) == TownKind.Lawless ? DrugShop : ordinary;

    public static int Guards(int seed) => Of(seed) == TownKind.Lawless ? 3 : 2;
}
