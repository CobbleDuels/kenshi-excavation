using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Network;

namespace Excavation;

public sealed record PlanDig(Tool Tool, byte Shape, byte Scale, Vector2 Point, CharacterId From, string? Neighbor = null,
    byte Roof = 0, byte Turn = 0, sbyte Level = 0) : SimCommand, IPausedCommand
{
    /// The level of a room right under the one it is joined to.
    public const sbyte Under = -2;
    public bool Below => Level == Under;
}
public sealed record OrderDig(IReadOnlyList<CharacterId> Who, string? Target = null) : SimCommand, IPausedCommand;
public sealed record GiveUpDig(string Id) : SimCommand, IPausedCommand;
/// Cancels everything the faction planned and has not started.
public sealed record DropPlans : SimCommand, IPausedCommand;
public sealed record CancelDig : SimCommand, IPausedCommand;

[Flags]
enum LayoutFlags : byte { Downward = 1, Started = 2, Finished = 4, TunnelEnd = 8, Breach = 16, Below = 32 }

static class Net
{
    internal const int MaxDigs = 1000, MaxPeople = 256;
    const int MaxCaves = 1024, MaxRocks = 8192, MaxSegments = 1024, MaxFactions = 4096;
    // Old snapshots use only the low bits for CaveKind.
    const byte IndoorTownFlag = 128;
    const byte RegionalTownFlag = 64;
    const int MaxIdLength = 10; // digits of a dig id

    internal static void Install(ModContext c)
    {
        c.RegisterCommand("plan", PlanCodec, (world, order) => Valid(order) && DigWork.Seat(world, order) is not null);
        c.RegisterCommand("order", OrderCodec, (world, order) => Valid(order) && DigWork.CanOrder(world, order));
        c.RegisterCommand("give-up", GiveUpCodec, (world, order) => ValidId(order.Id) && DigWork.Seat(world, order) is not null);
        c.RegisterCommand("drop-plans", DropCodec, (world, order) => DigWork.Seat(world, order) is not null);
        c.RegisterCommand("undo", UndoCodec, (world, order) => DigWork.Seat(world, order) is not null);
        c.RegisterCommand("wall", WallCodec, (world, order) => DigWork.Valid(order) && DigWork.Seat(world, order) is not null);
        c.RegisterSnapshotExtra("layouts", LayoutCodec);
        c.RegisterSnapshotExtra("activity", ActivityCodec);
        c.RegisterSnapshotExtra("settings", OptionsCodec);
        c.RegisterSnapshotExtra("breaches", WallMarksCodec);
    }

    internal static bool Valid(PlanDig order) => order.Tool is Tool.Enter or Tool.Down or Tool.Ramp
        && order.Shape < Shape.All.Length && order.Scale is >= 2 and <= 10 && order.Roof < Shape.Roofs.Length && order.Turn < 4 && Planner.InWorld(order.Point)
        && (order.Neighbor is null || order.Tool != Tool.Ramp && ValidId(order.Neighbor))
        && (order.Level == 0 || order.Level is -1 or 1 or PlanDig.Under && order.Neighbor is not null && order.Tool == Tool.Enter)
        && (order.From == CharacterId.None || ValidCharacter(order.From));

    internal static bool Valid(OrderDig order) => order.Who.Count is > 0 and <= MaxPeople
        && order.Who.All(ValidCharacter) && (order.Target is null || ValidId(order.Target));

    internal static int Number(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;

    internal static bool ValidId(string id) => id.Length is >= 1 and <= MaxIdLength && Number(id) > 0;
    static Stall Why(BinaryReader r) => (Stall)r.ReadByte() is var why && Enum.IsDefined(why) ? why : throw new InvalidDataException("Unknown reason");
    static bool ValidCharacter(CharacterId id) => id.Slot >= 0 && id.Generation >= 0;

    internal static readonly ICommandCodec<PlanDig> PlanCodec = new Command<PlanDig>((w, c) =>
    {
        w.Write((byte)c.Tool); w.Write(c.Shape); w.Write(c.Scale); Vector(w, c.Point); Character(w, c.From); w.Write(c.Roof); w.Write(c.Turn); w.Write(c.Level); w.Write(c.Neighbor ?? "");
    }, (r, tick) =>
    {
        var (tool, shape, scale, point, from) = ((Tool)r.ReadByte(), r.ReadByte(), r.ReadByte(), Vector(r), Character(r));
        var (roof, turn, level) = (r.ReadByte(), r.ReadByte(), r.ReadSByte());
        var order = new PlanDig(tool, shape, scale, point, from, OptionalId(r), roof, turn, level) { Tick = tick };
        return Valid(order) ? order : throw new InvalidDataException("Invalid excavation plan");
    });

    internal static readonly ICommandCodec<OrderDig> OrderCodec = new Command<OrderDig>((w, c) =>
    {
        w.Write((ushort)c.Who.Count);
        foreach (var id in c.Who) Character(w, id);
        w.Write(c.Target ?? "");
    }, (r, tick) =>
    {
        var who = new CharacterId[Count(r, MaxPeople)];
        for (int i = 0; i < who.Length; i++) who[i] = Character(r);
        var order = new OrderDig(who, OptionalId(r)) { Tick = tick };
        return Valid(order) ? order : throw new InvalidDataException("Invalid excavation workers");
    });

    internal static readonly ICommandCodec<GiveUpDig> GiveUpCodec = new Command<GiveUpDig>((w, c) => w.Write(c.Id),
        (r, tick) => new GiveUpDig(OptionalId(r) ?? throw new InvalidDataException("Missing excavation id")) { Tick = tick });
    internal static readonly ICommandCodec<DropPlans> DropCodec = new Command<DropPlans>((_, _) => { }, (_, tick) => new() { Tick = tick });
    internal static readonly ICommandCodec<CancelDig> UndoCodec = new Command<CancelDig>((_, _) => { }, (_, tick) => new() { Tick = tick });

    internal static readonly ICommandCodec<WorkWall> WallCodec = new Command<WorkWall>((w, c) =>
    {
        w.Write((byte)c.Work); Vector(w, c.Point); w.Write((ushort)c.Who.Count);
        foreach (var id in c.Who) Character(w, id);
    }, (r, tick) =>
    {
        var work = (WallWork)r.ReadByte();
        var point = Vector(r);
        var workers = new CharacterId[Count(r, MaxPeople)];
        for (int i = 0; i < workers.Length; i++) workers[i] = Character(r);
        var command = new WorkWall(work, point, workers) { Tick = tick };
        return DigWork.Valid(command) ? command : throw new InvalidDataException("Invalid wall work");
    });

    sealed class Command<T>(Action<BinaryWriter, T> write, Func<BinaryReader, long, T> read) : ICommandCodec<T> where T : SimCommand
    {
        public void Write(BinaryWriter w, T command) => write(w, command);
        public T Read(BinaryReader r, long tick)
        {
            try
            {
                var command = read(r, tick);
                return r.BaseStream.Position == r.BaseStream.Length ? command : null!;
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
            {
                // Unreadable requests are rejected by ModCommands without reporting a mod fault.
                return null!;
            }
        }
    }

    sealed class Extra<T>(Action<BinaryWriter, T> write, Func<BinaryReader, T> read) : ISnapshotExtraCodec<T> where T : class
    {
        public void Write(BinaryWriter w, T extra) => write(w, extra);
        public T Read(BinaryReader r) => read(r);
    }

    internal static readonly ISnapshotExtraCodec<DigLayouts> LayoutCodec = new Extra<DigLayouts>((w, value) =>
    {
        w.Write((ushort)value.Digs.Length);
        foreach (var d in value.Digs) WriteLayout(w, d);
        w.Write((ushort)value.Caves.Length);
        foreach (var c in value.Caves) WriteCave(w, c);
    }, r =>
    {
        var digs = new DigView[Count(r, MaxDigs)];
        for (int i = 0; i < digs.Length; i++) digs[i] = ReadLayout(r);
        var caves = new Cave[Count(r, MaxCaves)];
        for (int i = 0; i < caves.Length; i++) caves[i] = ReadCave(r);
        return new(digs, caves);
    });

    internal static void WriteOre(BinaryWriter w, OreRocks value)
    {
        w.Write((ushort)value.Rocks.Length);
        foreach (var o in value.Rocks) { w.Write(o.Cave); w.Write(o.At.X); w.Write(o.At.Y); w.Write(o.At.Z); w.Write(o.Turn); w.Write(o.Left); w.Write((byte)o.Kind); w.Write((ushort)o.Seen.Length); foreach (int f in o.Seen) w.Write(f); }
    }

    internal static OreRocks ReadOre(BinaryReader r) => ReadOre(r, false);

    /// Old: from a save of before the copper.
    internal static OreRocks ReadOre(BinaryReader r, bool old)
    {
        var rocks = new OreRock[Count(r, MaxRocks)];
        for (int i = 0; i < rocks.Length; i++) {
            var (cave, at, turn, left) = (r.ReadString(), new System.Numerics.Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), r.ReadSingle(), r.ReadInt32());
            var kind = old ? OreKind.Iron : (OreKind)r.ReadByte();
            if (!Enum.IsDefined(kind)) throw new InvalidDataException("Unknown ore");
            rocks[i] = new(cave, at, turn, left, [.. Enumerable.Range(0, r.ReadUInt16()).Select(_ => r.ReadInt32())], kind);
        }
        return new(rocks);
    }

    internal static readonly ISnapshotExtraCodec<OreRocks> OreCodec = new Extra<OreRocks>(WriteOre, ReadOre);

    internal static readonly ISnapshotExtraCodec<DigActivity> ActivityCodec = new Extra<DigActivity>((w, value) =>
    {
        w.Write((ushort)value.Progress.Count);
        foreach (var (id, p) in value.Progress)
        {
            w.Write(id); w.Write(p.Volume); w.Write(p.Done); w.Write(p.Pace); w.Write((ushort)p.People); w.Write(p.Ordered); w.Write((byte)p.Why);
        }
        w.Write((ushort)value.Workers.Count);
        foreach (var (id, worker) in value.Workers)
        {
            Character(w, id); w.Write(worker.Dig); Point(w, worker.At); w.Write(worker.LastWall);
        }
        w.Write((ushort)value.Residents.Count);
        foreach (var (squad, cave) in value.Residents) { w.Write(squad); w.Write(cave); }
        w.Write((ushort)value.Diggers.Length);
        foreach (int faction in value.Diggers) w.Write(faction);
    }, r =>
    {
        var progress = new Dictionary<string, DigProgress>();
        for (int n = Count(r, MaxDigs); n > 0; n--) progress.Add(r.ReadString(), new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadUInt16(), r.ReadBoolean(), Why(r)));
        var workers = new Dictionary<CharacterId, DigSound.Worker>();
        for (int n = Count(r, ushort.MaxValue); n > 0; n--) workers.Add(Character(r), new(r.ReadString(), Point(r), r.ReadBoolean()));
        var residents = new Dictionary<int, string>();
        for (int n = Count(r, ushort.MaxValue); n > 0; n--) residents.Add(r.ReadInt32(), r.ReadString());
        var diggers = new int[Count(r, MaxFactions)];
        for (int i = 0; i < diggers.Length; i++) diggers[i] = r.ReadInt32();
        return new(progress, workers, residents, diggers);
    });

    internal static readonly ISnapshotExtraCodec<DigOptions> OptionsCodec = new Extra<DigOptions>((w, value) =>
    {
        w.Write(value.Speed); w.Write(value.Hunger); w.Write(value.Wear); w.Write(value.Retake); w.Write(value.Sound); w.Write(value.Stone); w.Write(value.Breaching); w.Write(value.Slopes);
        w.Write((ushort)value.Survey.Length);
        foreach (var cave in value.Survey)
        {
            w.Write(cave.Id); w.Write(cave.Owner); w.Write(cave.Gated);
            w.Write((ushort)cave.Known.Count);
            foreach (var (faction, known) in cave.Known) { w.Write(faction); w.Write(known); }
        }
    }, r =>
    {
        float speed = r.ReadSingle(), hunger = r.ReadSingle(), wear = r.ReadSingle(), retake = r.ReadSingle(), sound = r.ReadSingle(), stone = r.ReadSingle();
        bool breaching = r.ReadBoolean(), slopes = r.ReadBoolean();
        var survey = new CaveKnowledge[Count(r, MaxCaves)];
        for (int i = 0; i < survey.Length; i++)
        {
            string id = r.ReadString();
            int owner = r.ReadInt32();
            bool gated = r.ReadBoolean();
            var known = new Dictionary<int, string>();
            for (int n = Count(r, MaxFactions); n > 0; n--) known.Add(r.ReadInt32(), r.ReadString());
            survey[i] = new(id, owner, gated, known);
        }
        return new(speed, hunger, wear, retake, sound, stone, breaching, slopes, survey);
    });

    internal static readonly ISnapshotExtraCodec<WallMarks> WallMarksCodec = new Extra<WallMarks>((w, value) =>
    {
        w.Write((ushort)value.Marks.Length);
        foreach (var m in value.Marks)
        {
            w.Write(m.Defender); Vector(w, m.Point); w.Write(m.Sealed); w.Write(m.Sealing);
        }
    }, r =>
    {
        var marks = new BreachMark[Count(r, MaxDigs)];
        for (int i = 0; i < marks.Length; i++)
            marks[i] = new(r.ReadInt32(), Vector(r), r.ReadBoolean(), r.ReadBoolean());
        return new(marks);
    });

    static void WriteLayout(BinaryWriter w, DigView d)
    {
        w.Write(d.Id); w.Write(d.Owner); w.Write(d.Planner ?? "");
        var p = d.Plan;
        w.Write(p.Shape.IsStairs ? (sbyte)-2 : (sbyte)Array.FindIndex(Shape.Known, f => f.Name == p.Shape.Name));
        w.Write(d.IsRamp || p.Shape.IsStairs ? p.Shape.End : p.Shape.Scale);
        w.Write(p.Shape.Second);
        Vector(w, p.Origin); Vector(w, p.Forward);
        w.Write(p.Setback); w.Write(p.Link); w.Write(d.Floor); w.Write(d.Rise); w.Write(d.Top); w.Write(d.Advance);
        w.Write((byte)((d.Downward ? LayoutFlags.Downward : 0) | (d.Started ? LayoutFlags.Started : 0) | (d.Finished ? LayoutFlags.Finished : 0)
            | (d.TunnelEnd is not null ? LayoutFlags.TunnelEnd : 0) | (d.Breach is not null ? LayoutFlags.Breach : 0)
            | (d.Below is not null ? LayoutFlags.Below : 0)));
        if (d.TunnelEnd is { } end) w.Write(end);
        if (d.Breach is { } ramp) { w.Write(ramp.From); w.Write(ramp.Join); w.Write(ramp.Floor); }
        d.Below?.Write(w);
        w.Write((ushort)d.Column); w.Write((ushort)d.Row); w.Write((ushort)d.Columns); w.Write((ushort)d.Rows);
        Mask(w, d.Open); Mask(w, d.Mouth);
    }

    // A layout comes whole each time. What did not change keeps its object, because the rock drawn is compared by reference.
    static readonly ConcurrentDictionary<(int, float, float), Shape> Shapes = [];
    static readonly ConcurrentDictionary<string, Cave> KnownCaves = new(StringComparer.Ordinal);

    static V Same<K, V>(ConcurrentDictionary<K, V> known, K key, V fresh) where K : notnull
    {
        if (known.Count >= 4096) known.Clear();
        return known.GetOrAdd(key, fresh);
    }

    static DigView ReadLayout(BinaryReader r)
    {
        string id = r.ReadString();
        int owner = r.ReadInt32();
        string planner = r.ReadString();
        int index = r.ReadSByte();
        if (index < -2 || index >= Shape.Known.Length) throw new InvalidDataException("Unknown excavation shape");
        float size = r.ReadSingle();
        float tallness = r.ReadSingle();
        var shape = index == -2 ? Shape.Stairs(size, tallness) : index == -1 ? Shape.Ramp(size) : Shape.Known[index].Scaled(size, tallness);
        shape = Same(Shapes, (index, size, tallness), shape);
        var plan = new Plan(shape, Vector(r), Vector(r), r.ReadSingle(), r.ReadSingle());
        float floor = r.ReadSingle(), rise = r.ReadSingle(), top = r.ReadSingle(), advance = r.ReadSingle();
        var flags = (LayoutFlags)r.ReadByte();
        float? end = flags.HasFlag(LayoutFlags.TunnelEnd) ? r.ReadSingle() : null;
        BreachRamp? ramp = flags.HasFlag(LayoutFlags.Breach) ? new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()) : null;
        var below = flags.HasFlag(LayoutFlags.Below) ? FloorLink.Read(r) : null;
        int col = r.ReadUInt16(), row = r.ReadUInt16(), cols = Count(r, TerrainPatch.MaxSide), rows = Count(r, TerrainPatch.MaxSide);
        int bytes = (cols * rows + 7) / 8;
        return new(id, owner, planner.Length == 0 ? null : planner, plan, floor, rise, top, flags.HasFlag(LayoutFlags.Downward),
            flags.HasFlag(LayoutFlags.Started), flags.HasFlag(LayoutFlags.Finished), advance, end, col, row, cols, rows, Mask(r, bytes), Mask(r, bytes), ramp, below);
    }

    static void WriteCave(BinaryWriter w, Cave c)
    {
        var payload = c.TownPayload;
        w.Write(c.Id); w.Write(c.Seed);
        w.Write((byte)((byte)c.Kind | (c.IndoorTown ? IndoorTownFlag : 0) | (payload is null ? 0 : RegionalTownFlag)));
        Vector(w, c.Mouth); Vector(w, c.Forward); w.Write(c.Setback);
        w.Write((ushort)c.Kept.Length);
        foreach (var s in c.Kept)
        {
            Vector(w, s.A); Vector(w, s.B);
            w.Write(s.FloorA); w.Write(s.FloorB); w.Write(s.WidthA); w.Write(s.WidthB); w.Write(s.HeightA); w.Write(s.HeightB);
        }
        if (payload is not null) w.Write(payload);
    }

    static Cave ReadCave(BinaryReader r)
    {
        string id = r.ReadString();
        int seed = r.ReadInt32();
        byte flags = r.ReadByte();
        var kind = (CaveKind)(flags & ~(IndoorTownFlag | RegionalTownFlag));
        bool indoor = (flags & IndoorTownFlag) != 0, regional = (flags & RegionalTownFlag) != 0;
        if (kind > CaveKind.Town || kind != CaveKind.Town && (indoor || regional) || regional && !indoor)
            throw new InvalidDataException("Invalid excavation cave kind");
        var mouth = Vector(r);
        var forward = Vector(r);
        float setback = r.ReadSingle();
        if (!MapPoint(mouth) || !(forward.LengthSquared() is > 0.5f and < 1.5f) || !(setback is >= 0 and <= 1024))
            throw new InvalidDataException("Invalid excavation cave entrance");
        var segments = new Segment[Count(r, MaxSegments)];
        if (segments.Length == 0) throw new InvalidDataException("Empty excavation cave");
        for (int i = 0; i < segments.Length; i++)
        {
            var s = new Segment(Vector(r), Vector(r), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            // The mark of a colossal hall: a negative width, and which of the others lie outside of it.
            bool hall = indoor && i == segments.Length - 1 && s.WidthA == -ColossalHall.HalfWidth && s.WidthB >= 1 && s.WidthB <= i && s.WidthB == MathF.Floor(s.WidthB);
            if (!MapPoint(s.A) || !MapPoint(s.B) || s.A == s.B
                || Vector2.DistanceSquared(s.A, mouth) > 8192 * 8192 || Vector2.DistanceSquared(s.B, mouth) > 8192 * 8192
                || !Height(s.FloorA) || !Height(s.FloorB) || !(hall || Dimension(s.WidthA) && Dimension(s.WidthB))
                || !Dimension(s.HeightA) || !Dimension(s.HeightB))
                throw new InvalidDataException("Invalid excavation cave segment");
            segments[i] = s;
        }
        var cave = new Cave(id, seed, segments, mouth, forward, setback) { Kind = kind, IndoorTown = indoor };
        if (regional)
        {
            TownLayoutData.Read(cave, r);
            return cave;
        }
        if (KnownCaves.TryGetValue(id, out var known) && known.Seed == seed && known.Kind == kind && known.IndoorTown == indoor && known.Mouth == mouth
            && known.Forward == forward && known.Setback == setback && known.Kept.AsSpan().SequenceEqual(segments)) return known;
        if (KnownCaves.Count >= 4096) KnownCaves.Clear();
        return KnownCaves[id] = cave;

        static bool MapPoint(Vector2 p) => MathF.Abs(p.X) <= WorldLayout.WorldSize && MathF.Abs(p.Y) <= WorldLayout.WorldSize;
        static bool Height(float value) => MathF.Abs(value) <= WorldLayout.MaxHeight;
        static bool Dimension(float value) => value is > 0 and <= 1024;
    }

    static void Mask(BinaryWriter w, ReadOnlyMemory<byte> mask)
    {
        w.Write(!mask.IsEmpty);
        if (!mask.IsEmpty) w.Write(mask.Span);
    }

    static byte[] Mask(BinaryReader r, int bytes)
    {
        if (!r.ReadBoolean()) return [];
        var mask = r.ReadBytes(bytes);
        return mask.Length == bytes ? mask : throw new EndOfStreamException();
    }

    static int Count(BinaryReader r, int max)
    {
        int n = r.ReadUInt16();
        return n <= max ? n : throw new InvalidDataException("Excavation count is too large");
    }

    internal static string? OptionalId(BinaryReader r)
    {
        // The command writes only ASCII digits (max ten), so its string prefix is a single byte.
        int size = r.ReadByte();
        if (size == 0) return null;
        if (size > MaxIdLength) throw new InvalidDataException("Invalid excavation id length");
        Span<char> digits = stackalloc char[size];
        for (int i = 0; i < size; i++)
        {
            byte digit = r.ReadByte();
            if (digit is < (byte)'0' or > (byte)'9') throw new InvalidDataException("Invalid excavation id");
            digits[i] = (char)digit;
        }
        string id = new(digits);
        return ValidId(id) ? id : throw new InvalidDataException("Invalid excavation id");
    }

    internal static ICommandCodec<T> CodecOf<T>(Action<BinaryWriter, T> write, Func<BinaryReader, long, T> read) where T : SimCommand => new Command<T>(write, read);
    internal static ISnapshotExtraCodec<T> ExtraOf<T>(Action<BinaryWriter, T> write, Func<BinaryReader, T> read) where T : class => new Extra<T>(write, read);

    internal static void Character(BinaryWriter w, CharacterId id) { w.Write(id.Slot); w.Write(id.Generation); }
    internal static CharacterId Character(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32());
    static void Vector(BinaryWriter w, Vector2 p) { w.Write(p.X); w.Write(p.Y); }
    static Vector2 Vector(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle());
    static void Point(BinaryWriter w, Vector3 p) { w.Write(p.X); w.Write(p.Y); w.Write(p.Z); }
    static Vector3 Point(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
}
