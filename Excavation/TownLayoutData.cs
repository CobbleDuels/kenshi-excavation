using System.Numerics;
using Meitou.Simulation;

namespace Excavation;

// The same payload travels in the save and in the layout snapshot. No asset lookup is needed to read it.
static class TownLayoutData
{
    const int MaxLots = 8;

    internal static byte[] Encode(TownPlan plan, TownIdentity identity)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write((byte)identity.Size); w.Write((byte)identity.RequestedRooms);
        w.Write(identity.Region); w.Write(identity.Ambience); w.Write(identity.Faction); w.Write(identity.Market);
        w.Write(identity.Style); w.Write(identity.Name); w.Write(identity.Guard);
        w.Write((byte)plan.Lots.Length);
        for (int i = 0; i < plan.Lots.Length; i++)
        {
            var lot = plan.Lots[i];
            w.Write((byte)identity.Posts[i].Use); w.Write(identity.Posts[i].Template);
            w.Write(lot.Record); w.Write(lot.Position.X); w.Write(lot.Position.Y); w.Write(lot.Position.Z);
            w.Write(lot.Rotation.X); w.Write(lot.Rotation.Y); w.Write(lot.Rotation.Z); w.Write(lot.Rotation.W);
            Vector(lot.Door); Vector(lot.Facing); Vector(lot.Front); Vector(lot.Min); Vector(lot.Max);
            w.Write(lot.Top); Vector(lot.Along);
        }
        w.Write((byte)identity.RoomUses.Length);
        w.Write(identity.RoomUses);
        w.Write((byte)plan.Lamps.Length);
        foreach (var p in plan.Lamps) Vector(p);
        Crews(identity.Raiders);
        Crews(identity.Animals);
        return stream.ToArray();

        void Vector(Vector2 p) { w.Write(p.X); w.Write(p.Y); }
        void Crews(TownCrew[] crews)
        {
            w.Write((ushort)crews.Length);
            foreach (var crew in crews) { w.Write(crew.Faction); w.Write(crew.Template); }
        }
    }

    internal static void Read(Cave cave, BinaryReader r)
    {
        if (!cave.Chambered || !cave.IndoorTown) throw new InvalidDataException("Unexpected underground town layout");
        var size = (TownSize)r.ReadByte();
        int wanted = Count(r.ReadByte(), 7);
        string region = r.ReadString();
        int ambience = r.ReadInt32();
        string faction = r.ReadString(), market = r.ReadString(), style = r.ReadString(), name = r.ReadString(), guard = r.ReadString();
        int count = Count(r.ReadByte(), MaxLots);
        if (size > TownSize.City || count < 2 || wanted < 2) throw new InvalidDataException("Invalid underground town size");
        var lots = new TownPlan.Lot[count];
        var posts = new TownLotUse[count];
        for (int i = 0; i < count; i++)
        {
            posts[i] = new((TownUse)Count(r.ReadByte(), (int)TownUse.Tower), r.ReadString());
            string record = r.ReadString();
            var position = new Vector3(Scalar(), Scalar(), Scalar());
            var rotation = new Quaternion(Scalar(), Scalar(), Scalar(), Scalar());
            if (!(rotation.LengthSquared() is > 0.5f and < 1.5f))
                throw new InvalidDataException("Invalid underground town rotation");
            lots[i] = new(record, position, rotation, Vector(), Vector(), Vector(), Vector(), Vector(), Scalar(), Vector());
        }
        int rooms = Count(r.ReadByte(), 7);
        if (rooms < 2 || rooms != cave.Segments.Count(t => t.WidthA >= TownPlan.ChamberWidth))
            throw new InvalidDataException("Invalid underground town chambers");
        var uses = new byte[rooms];
        for (int i = 0; i < rooms; i++) uses[i] = (byte)Count(r.ReadByte(), 6);
        var lamps = new Vector2[Count(r.ReadByte(), 89)];
        for (int i = 0; i < lamps.Length; i++) lamps[i] = Vector();
        var identity = new TownIdentity(size, region, ambience, faction, market, style, name, guard, posts, uses, Crews(), Crews(), wanted);
        cave.Town = TownPlan.RegionalPlan(cave, identity, lots, lamps);

        Vector2 Vector() => new(Scalar(), Scalar());
        float Scalar()
        {
            float value = r.ReadSingle();
            return float.IsFinite(value) ? value : throw new InvalidDataException("Invalid underground town coordinate");
        }
        TownCrew[] Crews()
        {
            var crews = new TownCrew[Count(r.ReadUInt16(), 1024)];
            for (int i = 0; i < crews.Length; i++) crews[i] = new(r.ReadString(), r.ReadString());
            return crews;
        }
    }

    internal static ulong Hash(byte[] payload)
    {
        var h = new StateHasher();
        h.Add(payload.Length);
        foreach (byte value in payload) h.Add((int)value);
        return h.Value;
    }

    static int Count(int count, int max) => count <= max ? count : throw new InvalidDataException("Underground town data exceeds its limit");
}
