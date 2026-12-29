namespace Excavation;

/// The towns of version 2.0 (format 17) were written with no length before them. This walks over one without understanding it, so that it can be
/// kept whole for the mod that does: first whether a clan rules the town, what only such a town has, and then how it grows.
static class OldTowns
{
    const int Most = 4096, Vocations = 8, Tables = 6;

    /// "ruled": the part of a town of a clan. Returns what was read.
    internal static byte[] Take(BinaryReader r, bool ruled)
    {
        long from = r.BaseStream.Position;
        if (ruled) Ruled(r);
        else Growth(r);
        int length = checked((int)(r.BaseStream.Position - from));
        r.BaseStream.Position = from;
        return r.ReadBytes(length) is { } all && all.Length == length ? all : throw new EndOfStreamException();
    }

    /// What such a town knew of the rooms its people dig, which is not up to the second mod.
    internal static void Rooms(byte[] growth, RoomState state)
    {
        var r = new BinaryReader(new MemoryStream(growth, writable: false));
        r.ReadByte();
        state.Clear();
        state.ReadHead(r);
        r.BaseStream.Position = 0;
        Growth(r, state);
    }

    static void Ruled(BinaryReader r)
    {
        Skip(r, 8); r.ReadString(); Skip(r, 12); // founder, number, name, next visitor, beds
        for (int n = Count(r); n > 0; n--) { Skip(r, 4); Person(r); Skip(r, 12); }
    }

    static void Person(BinaryReader r)
    {
        for (int i = 0; i < 3; i++) r.ReadString();
        Skip(r, 4 + 1 + 4 + 1 + 12 + 4 * Vocations);
    }

    static void Growth(BinaryReader r, RoomState? state = null)
    {
        if (r.ReadByte() != 1) throw new InvalidDataException("Unknown underground town state");
        Skip(r, 24 + 8 + 8 + 4 + 1 + 12 + 24 + 12 + 8 + 16 + 20);
        r.ReadString(); r.ReadString(); Skip(r, 16);
        for (int n = Count(r); n > 0; n--) { r.ReadString(); Skip(r, 4); }
        Skip(r, 12);
        for (int n = Count(r); n > 0; n--) { Skip(r, 4); Person(r); }
        for (int n = Count(r); n > 0; n--) { r.ReadString(); Skip(r, 1); }
        for (int table = 0; table < Tables; table++)
            if (table == 0 && state is not null) state.ReadHelp(r); // the first of them
            else Skip(r, 12 * Count(r));
        // Its guards, and who comes for it.
        Skip(r, 8 + 4 + 1 + 1);
        Skip(r, 4 * Count(r));
        for (int n = r.ReadByte(); n > 0; n--) { Skip(r, 8); r.ReadString(); Skip(r, 5); }
        if (r.ReadBoolean())
        {
            for (int i = 0; i < 3; i++) r.ReadString();
            Skip(r, 8 + 24 + 2 + 1 + 3 + 8);
        }
        // Its tools and weapons.
        Skip(r, 9); r.ReadString();
        for (int n = r.ReadByte(); n > 0; n--) { r.ReadString(); Skip(r, 4); r.ReadString(); r.ReadString(); Skip(r, 4); }
    }

    static int Count(BinaryReader r) => r.ReadInt32() is >= 0 and <= Most and var n ? n : throw new InvalidDataException("Invalid underground town state");

    static void Skip(BinaryReader r, int bytes)
    {
        if (r.BaseStream.Length - r.BaseStream.Position < bytes) throw new EndOfStreamException();
        r.BaseStream.Position += bytes;
    }
}
