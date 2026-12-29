namespace Excavation;

/// What a save knows of a growing town while Excavation Towns is not there to read it. It goes back as it is, but the game may number its factions
/// anew in the meantime (see FactionNumbers): then the old and new numbers go in front of it, for whoever reads it.
static class KeptTowns
{
    internal const byte Clan = 1, Moved = 2; // the first byte: a clan rules it; it starts with a table of numbers

    internal static bool Ruled(byte[]? data) => data is { Length: > 0 } && (data[0] & Clan) != 0;

    /// The clan that rules it, under its number of now.
    internal static int? Ruler(byte[]? data)
    {
        if (!Ruled(data)) return null;
        var numbers = Numbers(data!, out int start);
        int founder = BitConverter.ToInt32(data!, start);
        return (uint)founder < (uint)numbers.Length ? numbers[founder] : founder;
    }

    /// The new number of each old one, and where the town begins.
    internal static int[] Numbers(byte[] data, out int start)
    {
        start = 1;
        if ((data[0] & Moved) == 0) return [];
        int n = BitConverter.ToInt32(data, 1);
        if (n < 0 || n > (data.Length - 5) / 4) throw new InvalidDataException("Invalid underground town data");
        start = 5 + n * 4;
        var numbers = new int[n];
        for (int i = 0; i < n; i++) numbers[i] = BitConverter.ToInt32(data, 5 + i * 4);
        return numbers;
    }

    /// The same town after the factions of this session were numbered anew. Above those counted nothing moved.
    internal static byte[] Renumber(byte[] data, int factions, Func<int, int> now)
    {
        var before = Numbers(data, out int start);
        using var all = new MemoryStream();
        using var w = new BinaryWriter(all);
        w.Write((byte)(data[0] | Moved));
        int n = Math.Max(factions, before.Length);
        w.Write(n);
        for (int i = 0; i < n; i++) w.Write((i < before.Length ? before[i] : i) is >= 0 and var number ? now(number) : -1);
        w.Write(data, start, data.Length - start);
        return all.ToArray();
    }
}
