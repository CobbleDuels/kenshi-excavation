using Meitou.Simulation;

namespace Excavation;

/// A system of the mod with something in the save.
public interface IKept
{
    Kept Kept { get; }
}

/// What a system had in the save, as it was. When any of it cannot be read, most likely because a newer version of the mod wrote it, the whole mod
/// rests in that world and every save gets back exactly what was there. A version that adds a system or changes a format raises that format:
/// that is how the older ones notice.
public sealed class Kept(string system)
{
    sealed class Group { public bool Asleep; }

    Group _group = new();
    byte[]? _raw;

    internal bool Asleep => _group.Asleep;

    /// Before the first tick: from here on, what one cannot read stops them all.
    internal static void Join(World world)
    {
        var all = world.Systems.OfType<IKept>().Select(s => s.Kept).ToArray();
        var group = new Group { Asleep = all.Any(k => k.Asleep) };
        foreach (var k in all) k._group = group;
    }

    internal void Read(Stream s, Action<Stream> read)
    {
        using var all = new MemoryStream();
        s.CopyTo(all);
        _raw = all.ToArray();
        try { read(new MemoryStream(_raw, writable: false)); }
        catch (Exception e)
        {
            _group.Asleep = true;
            Console.Error.WriteLine($"mod       excavation: '{system}' of the save not read, it stays in the save as it is: {e.Message}");
        }
    }

    internal void Write(Stream s, Action<Stream> write)
    {
        if (Asleep && _raw is not null) s.Write(_raw);
        else write(s);
    }
}
