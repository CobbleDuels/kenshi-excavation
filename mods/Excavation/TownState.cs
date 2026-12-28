using Meitou.Simulation;

namespace Excavation;

/// How an underground town is growing, whoever owns it: its rooms, what it asks for and what each faction did for it.
/// Who lives there is kept apart, in the posts of the cave. Every field goes through Write, Read and Hash.
sealed class TownState
{
    const byte Version = 1; // of what follows in the save
    const int MostEntries = 4096;

    /// The game hour from which the next room can be started. Null until the last one is settled.
    public double? NextRoom;
    /// The game hour up to which the open room was dug.
    public double? Worked;
    /// Since when somebody of the open room has no pickaxe; -1 while all do, null when they have just come.
    public double? Bare;
    /// How many of them have a pickaxe, and how many do not.
    public int Hands, Lacking;
    /// The m³ dug unseen that still have to wear their pickaxes.
    public double Worn;
    /// How many rooms players had a real part in.
    public int Helped;
    /// What the next room is for. Null while there is nothing to choose.
    public RoomUse? Next;
    /// What they ask for: which goods, how many are missing, and how many it was at first.
    public int AskItem, AskLeft, AskMost;
    /// The game hour up to which the store was counted, and that of the next caravan. Null before anybody saw the town.
    public double? Counted, NextCaravan;
    /// How many caravans were due, how many of the next ones were robbed by players, and whether the last one came (1).
    public int Caravans, Lost, Came;
    /// Hours with less than a day of food left; below 0, hours with more.
    public double Hungry;
    /// Hours of meals nobody had, which is what kills: a day on half rations counts half. It goes down again once there is food.
    public double Short;
    /// Who starved to death: all of them, those whose place is still empty, and how many were seen to. Told: whether players were warned (1).
    public int Deaths, Missing, Buried, Told;
    /// Who first lived there, who does now, in how many families, how many rooms are homes, and how many families went away hungry.
    public int Home, People, Families, Homes, Away;
    /// What is in store, by Good.
    public readonly SortedDictionary<int, double> Stock = [];
    /// By faction, 0 to 100.
    public readonly SortedDictionary<int, double> Trust = [];
    /// The clan that protects it, if there is one, and the cats put by for them.
    public readonly SortedDictionary<int, double> Shield = [];
    /// By Study: the days of work put into it. Studying: what they are at now. Learned: what they found out and nobody was told of yet.
    public readonly SortedDictionary<int, double> Studied = [];
    public int? Studying, Learned;
    /// How many finished rooms there are of each use, by the hour they were last counted. Neither saved nor hashed.
    internal readonly int[] Done = new int[Enum.GetValues<RoomUse>().Length];
    internal int Rooms(RoomUse use) => Done[(int)use];
    /// By the id of a room: its levels past the first. Improving: which one is being improved, with so many hours of work left. Improved: which one was, and nobody was told of yet.
    public readonly SortedDictionary<string, int> Levels = new(StringComparer.Ordinal);
    public string? Improving, Improved;
    public double ImproveLeft;
    /// The hours of work left on the skeleton they are building, or 0.
    public double FrameLeft;
    /// The finished rooms, in the order they were dug, by the hour they were last counted. Neither saved nor hashed.
    internal readonly List<(string Id, RoomUse Use)> Ready = [];
    /// Its people by a number of their own, and the last number given.
    public readonly SortedDictionary<int, Townsman> Folk = [];
    public int LastFolk;
    /// Goes up with each change of its people. Neither saved nor hashed.
    internal int Stamp;
    /// What each room is for, by the id of its dig.
    public readonly SortedDictionary<string, RoomUse> Uses = new(StringComparer.Ordinal);
    /// Its guards, and those who come to take from it.
    public readonly Defences Defence = new();
    public readonly Armory Armory = new();
    /// By faction: the m³ dug of the open room, and the say it has earned.
    public readonly SortedDictionary<int, double> Help = [], Voices = [];

    /// A room is started: nothing of the wait before it is left.
    public void Start(string room, double now)
    {
        Uses[room] = Next ?? RoomUse.Home;
        (NextRoom, Bare, Worked) = (null, null, now);
        (Hands, Lacking, Worn) = (0, 0, 0);
        Forget();
    }

    /// Nothing is asked for and nothing comes next.
    public void Forget()
    {
        Next = null;
        (AskItem, AskLeft, AskMost) = (0, 0, 0);
    }

    public void Clear()
    {
        (NextRoom, Worked, Bare) = (null, null, null);
        (Hands, Lacking, Worn, Helped) = (0, 0, 0, 0);
        (Counted, NextCaravan, Hungry) = (null, null, 0);
        (Caravans, Lost, Came) = (0, 0, 0);
        (Short, Deaths, Missing, Buried, Told) = (0, 0, 0, 0, 0);
        (Home, People, Families, Homes, Away) = (0, 0, 0, 0, 0);
        Uses.Clear(); Help.Clear(); Voices.Clear(); Stock.Clear(); Trust.Clear(); Shield.Clear(); Folk.Clear(); Studied.Clear();
        (Studying, Learned) = (null, null);
        Array.Clear(Done);
        Levels.Clear(); Ready.Clear();
        (Improving, Improved, ImproveLeft, FrameLeft) = (null, null, 0, 0);
        LastFolk = 0;
        Defence.Clear();
        Armory.Clear();
        Stamp++;
        Forget();
    }

    public void Renumber(Func<int, int> now)
    {
        FactionNumbers.Renumber(Help, now);
        FactionNumbers.Renumber(Voices, now);
        FactionNumbers.Renumber(Trust, now);
        FactionNumbers.Renumber(Shield, now);
    }

    public void Write(BinaryWriter w)
    {
        w.Write(Version);
        // No hour is ever NaN.
        w.Write(NextRoom ?? double.NaN); w.Write(Worked ?? double.NaN); w.Write(Bare ?? double.NaN);
        w.Write(Hands); w.Write(Lacking); w.Write(Worn); w.Write(Helped);
        w.Write((sbyte)(Next is { } next ? (int)next : -1));
        w.Write(AskItem); w.Write(AskLeft); w.Write(AskMost);
        w.Write(Counted ?? double.NaN); w.Write(NextCaravan ?? double.NaN); w.Write(Hungry);
        w.Write(Caravans); w.Write(Lost); w.Write(Came);
        w.Write(Short); w.Write(Deaths); w.Write(Missing); w.Write(Buried); w.Write(Told);
        w.Write(Home); w.Write(People); w.Write(Families); w.Write(Homes); w.Write(Away);
        w.Write(Improving ?? ""); w.Write(Improved ?? ""); w.Write(ImproveLeft); w.Write(FrameLeft);
        w.Write(Levels.Count);
        foreach (var (room, level) in Levels) { w.Write(room); w.Write(level); }
        w.Write(Studying ?? -1); w.Write(Learned ?? -1);
        w.Write(LastFolk);
        w.Write(Folk.Count);
        foreach (var (number, one) in Folk) { w.Write(number); one.Write(w); }
        w.Write(Uses.Count);
        foreach (var (room, use) in Uses) { w.Write(room); w.Write((byte)use); }
        foreach (var table in (SortedDictionary<int, double>[])[Help, Voices, Stock, Trust, Studied, Shield])
        {
            w.Write(table.Count);
            foreach (var (faction, value) in table) { w.Write(faction); w.Write(value); }
        }
        Defence.Write(w);
        Armory.Write(w);
    }

    public void Read(BinaryReader r)
    {
        if (r.ReadByte() != Version) throw new InvalidDataException("Unknown underground town state");
        Clear();
        (NextRoom, Worked, Bare) = (Hour(), Hour(), Hour());
        (Hands, Lacking, Worn, Helped) = (r.ReadInt32(), r.ReadInt32(), r.ReadDouble(), r.ReadInt32());
        Next = r.ReadSByte() is >= 0 and var next ? Use(next) : null;
        (AskItem, AskLeft, AskMost) = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        (Counted, NextCaravan, Hungry) = (Hour(), Hour(), r.ReadDouble());
        (Caravans, Lost, Came) = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        (Short, Deaths, Missing, Buried, Told) = (r.ReadDouble(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        (Home, People, Families, Homes, Away) = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        (Improving, Improved, ImproveLeft, FrameLeft) = (Room(), Room(), r.ReadDouble(), r.ReadDouble());
        for (int n = Count(); n > 0; n--) Levels[r.ReadString()] = r.ReadInt32() is >= 0 and < TownLevels.MostRoom and var level ? level : throw new InvalidDataException("Invalid level of a room");
        (Studying, Learned) = (Study(), Study());
        LastFolk = r.ReadInt32();
        for (int n = Count(); n > 0; n--) Folk[r.ReadInt32()] = Townsman.Read(r);
        for (int n = Count(); n > 0; n--) Uses[r.ReadString()] = Use(r.ReadByte());
        foreach (var table in (SortedDictionary<int, double>[])[Help, Voices, Stock, Trust, Studied, Shield])
            for (int n = Count(); n > 0; n--) table[r.ReadInt32()] = r.ReadDouble();
        Defence.Read(r);
        Armory.Read(r);

        string? Room() => r.ReadString() is { Length: > 0 } room ? room : null;
        int? Study() => r.ReadInt32() is var study && study < 0 ? null : study < TownStudies.Count ? study : throw new InvalidDataException("Unknown study of an underground town");
        double? Hour() => r.ReadDouble() is var hour && double.IsNaN(hour) ? null : hour;
        int Count() => r.ReadInt32() is >= 0 and <= MostEntries and var n ? n : throw new InvalidDataException("Invalid underground town state");
        static RoomUse Use(int use) => use <= (int)RoomUse.Machines ? (RoomUse)use : throw new InvalidDataException("Unknown use of a room");
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(NextRoom ?? -2); h.Add(Worked ?? -2); h.Add(Bare ?? -2);
        h.Add(Hands); h.Add(Lacking); h.Add(Worn); h.Add(Helped);
        h.Add(Next is { } next ? (int)next : -1);
        h.Add(AskItem); h.Add(AskLeft); h.Add(AskMost);
        h.Add(Counted ?? -2); h.Add(NextCaravan ?? -2); h.Add(Hungry);
        h.Add(Caravans); h.Add(Lost); h.Add(Came);
        h.Add(Short); h.Add(Deaths); h.Add(Missing); h.Add(Buried); h.Add(Told);
        h.Add(Home); h.Add(People); h.Add(Families); h.Add(Homes); h.Add(Away);
        h.Add(Rng.StableHash(Improving ?? "")); h.Add(Rng.StableHash(Improved ?? "")); h.Add(ImproveLeft); h.Add(FrameLeft);
        h.Add(Levels.Count);
        foreach (var (room, level) in Levels) { h.Add(Rng.StableHash(room)); h.Add(level); }
        h.Add(Studying ?? -1); h.Add(Learned ?? -1);
        h.Add(LastFolk);
        h.Add(Folk.Count);
        foreach (var (number, one) in Folk) { h.Add(number); one.Hash(ref h); }
        h.Add(Uses.Count);
        foreach (var (room, use) in Uses) { h.Add(Rng.StableHash(room)); h.Add((int)use); }
        foreach (var table in (SortedDictionary<int, double>[])[Help, Voices, Stock, Trust, Studied, Shield])
        {
            h.Add(table.Count);
            foreach (var (faction, value) in table) { h.Add(faction); h.Add(value); }
        }
        Defence.Hash(ref h);
        Armory.Hash(ref h);
    }
}
