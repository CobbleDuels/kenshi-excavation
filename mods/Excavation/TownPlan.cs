using System.Numerics;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Navigation;

namespace Excavation;

sealed partial record TownPlan(Vector2 Center, Vector2 Axis, TownPlan.Lot[] Lots)
{
    const float Way = 26, Frontage = 104, Bay = 310;
    internal const float HalfWidth = 450, SectionHeight = 144, Spine = 2 * Bay;
    const string Saloon = "611-gamedata.base", Tallhouse = "758-gamedata.base";
    static readonly string[][] Houses =
    [
        ["772-gamedata.base", "778-gamedata.base"],
        ["3384-TwoStorey.mod", "4092-TwoStorey.mod"],
    ];

    internal sealed record Lot(string Record, Vector3 Position, Quaternion Rotation, Vector2 Door, Vector2 Facing, Vector2 Front,
        Vector2 Min = default, Vector2 Max = default, float Top = 0, Vector2 Along = default)
    {
        internal Vector2 Inward(float distance) => Door - Facing * distance;
    }

    internal Vector2 Side => new(-Axis.Y, Axis.X);
    internal Vector2 At(float along, float across) => Center + Axis * along + Side * across;

    internal static TownPlan? Fit(Cave cave)
    {
        if (cave.Chambered) return FitChambers(cave);
        if (cave.TownHall is not { } hall) return null;
        var center = (hall.A + hall.B) / 2;
        var axis = Vector2.Normalize(hall.B - hall.A);
        var side = new Vector2(-axis.Y, axis.X);
        var dice = new Random(unchecked(cave.Seed * 43 + 11));
        var houses = Houses[dice.Next(Houses.Length)];
        int hand = dice.Next(2) * 2 - 1;
        var lots = new List<Lot>(6);
        var used = new List<(Vector2 Min, Vector2 Max)>(6);
        if (!Place(Saloon, 0, hand) || !Place(Tallhouse, 0, -hand)
            || !Place(houses[0], -Bay, hand) || !Place(houses[1], -Bay, -hand)) return null;
        if (!Place(houses[1], Bay, hand)) Place(houses[0], Bay, hand);
        if (!Place(houses[0], Bay, -hand)) Place(houses[1], Bay, -hand);
        return lots.Count >= 5 ? new(center, axis, [.. lots]) : null;

        bool Place(string record, float along, int bank)
        {
            if (Halls.TownSizeOf(record) is not { } size) return false;
            DoorSpot door = Halls.TownDoors(record).FirstOrDefault();
            if (door.HalfWidth <= 0) return false;
            var outward = new Vector2(door.Outward.X, door.Outward.Z);
            if (outward.LengthSquared() < 0.5f) return false;
            var facing = -bank * side;
            float yaw = Heading(facing) - Heading(outward);
            float turn = (dice.NextSingle() - 0.5f) * 0.14f;
            var mark = new Vector2(door.Centre.X, door.Centre.Z);
            foreach (var (slide, spin) in new[] { ((dice.NextSingle() - 0.5f) * 20, turn), (0f, turn), (-18f, 0f), (18f, 0f), (0f, 0f) })
            {
                var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw + spin);
                var turnedDoor = Turn(mark, rotation);
                var bounds = Bounds(size, rotation);
                float front = bank > 0 ? bounds.Min.Y : -bounds.Max.Y;
                var shift = new Vector2(along + slide - Vector2.Dot(turnedDoor, axis), bank * (Frontage - front));
                var box = (Min: bounds.Min + shift, Max: bounds.Max + shift);
                if (used.Exists(b => box.Min.X < b.Max.X + Way && box.Max.X > b.Min.X - Way
                    && box.Min.Y < b.Max.Y + Way && box.Max.Y > b.Min.Y - Way)) continue;
                if (!Fits(box.Min, box.Max, size.YMax)) continue;

                var point = Map(shift);
                var threshold = point + turnedDoor;
                var frontPoint = Map(new(along + slide, bank * Frontage));
                var normal = Turn(outward, rotation);
                if (Vector2.Dot(frontPoint - threshold, normal) < -2) continue;
                used.Add(box);
                lots.Add(new(record, new(point.X, hall.FloorA, point.Y), rotation, threshold, normal, frontPoint));
                return true;
            }
            return false;
        }

        bool Fits(Vector2 min, Vector2 max, float top)
        {
            // Include a walkable strip around the whole lot and sample the roof over the entire box.
            var lo = min - new Vector2(Way);
            var hi = max + new Vector2(Way);
            int nx = (int)MathF.Ceiling((hi.X - lo.X) / 10), nz = (int)MathF.Ceiling((hi.Y - lo.Y) / 10);
            for (int z = 0; z <= nz; z++)
                for (int x = 0; x <= nx; x++)
                {
                    var local = Vector2.Lerp(lo, hi, new Vector2(x / (float)nx, z / (float)nz));
                    var p = Map(local);
                    if (MathF.Abs(cave.FloorAt(p.X, p.Y) - hall.FloorA) > 0.25f || cave.Field(new(p.X, hall.FloorA + 20, p.Y)) < 9) return false;
                    if (local.X < min.X - 8 || local.X > max.X + 8 || local.Y < min.Y - 8 || local.Y > max.Y + 8) continue;
                    if (cave.Field(new(p.X, hall.FloorA + top + 10, p.Y)) < 9) return false;
                }
            return true;
        }

        (Vector2 Min, Vector2 Max) Bounds(BuildingFootprint size, Quaternion rotation)
        {
            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            foreach (var p in size.Hull)
            {
                var q = Turn(p, rotation);
                var local = new Vector2(Vector2.Dot(q, axis), Vector2.Dot(q, side));
                min = Vector2.Min(min, local);
                max = Vector2.Max(max, local);
            }
            return (min, max);
        }

        Vector2 Map(Vector2 p) => center + axis * p.X + side * p.Y;
    }

    internal const float ChamberWidth = 80, SquareWidth = 220, SquareEnd = 211, SquareHeight = 138;
    internal static IEnumerable<string> Records => new[] { Saloon, Tallhouse, Houses[0][1], Houses[1][1] }.Union(ColossalHall.Records);

    internal static Segment Form(int index, Vector2 center, Vector2 axis, int seed)
    {
        var side = new Vector2(-axis.Y, axis.X);
        int bank = (seed & 1) == 0 ? 1 : -1;
        return index switch
        {
            0 => new(center - side * 213, center + side * 213, 0, 0, SquareWidth, SquareEnd, SquareHeight, SquareHeight),
            1 => House(bank, 133, 74),
            2 => House(bank, 133, 80),
            _ => new(center - side * 24, center + side * 24, 0, 0, ChamberWidth + index, ChamberWidth - 4 + index, 40, 43)
        };

        Segment House(int hand, float wide, float high) =>
            new(center - side * (hand * 12), center + side * (hand * 275), 0, 0, wide, wide - 5, high, high);
    }

    internal Segment[] Chambers { get; init; } = [];
    internal Vector2[] Circuit { get; init; } = [];
    internal Vector2[] Lamps { get; init; } = [];

    static TownPlan? FitChambers(Cave cave)
    {
        var rooms = cave.Segments.Where(t => t.WidthA >= ChamberWidth).ToArray();
        if (rooms.Length < 3) return null;
        var square = rooms[0];
        var center = (square.A + square.B) / 2;
        var side = Vector2.Normalize(square.B - square.A);
        var axis = new Vector2(side.Y, -side.X);
        int hand = (cave.Seed & 1) == 0 ? 1 : -1;
        var lots = new List<Lot>(4);
        if (!Place(Saloon, center, square.FloorA, hand, 73)
            || !Place(Tallhouse, center, square.FloorA, -hand, 73)
            || !Place(Houses[cave.IndoorTown ? 1 : 0][1], Street(rooms[1]), rooms[1].FloorA, hand, 51)
            || !Place(Houses[1][1], Street(rooms[2]), rooms[2].FloorA, hand, 51)) return null;
        foreach (var plot in cave.Colossal?.Plots ?? [])
        {
            var houses = cave.Colossal!.HousesOn(plot);
            if (houses.Length == 0 && !Place(Houses[1][1], Street(plot), plot.FloorA, hand, 51)) return null;
            // A mod may have taken one of these houses out of the game.
            foreach (var (record, bank) in houses)
                if (!Place(record, Street(plot), plot.FloorA, bank, 51) && !Place(Houses[1][1], Street(plot), plot.FloorA, bank, 51)) return null;
        }

        var patrol = rooms.Select(Street).ToArray();
        var circuit = patrol.Concat(patrol.Skip(1).SkipLast(1).Reverse()).ToArray();
        var lamps = new List<Vector2>();
        float since = 85;
        foreach (var t in cave.Segments)
        {
            if (t.WidthA >= ChamberWidth) break;
            float length = Vector2.Distance(t.A, t.B);
            since += length;
            if (since < 158 || length < 15) continue;
            var p = (t.A + t.B) / 2;
            if (cave.Inward(p.X, p.Y) < cave.Setback + 35) continue;
            var direction = (t.B - t.A) / length;
            var bank = new Vector2(-direction.Y, direction.X) * (lamps.Count % 2 == 0 ? 1 : -1);
            p += bank * 27;
            if (lamps.Any(l => Vector2.DistanceSquared(l, p) < 125 * 125) || !Light(p)) continue;
            since = 0;
        }
        if (!cave.IndoorTown)
        {
            Light(center - axis * 118 + side * 36);
            Light(center + axis * 118 - side * 36);
        }

        return new(center, axis, [.. lots]) { Chambers = rooms, Circuit = circuit, Lamps = [.. lamps] };

        bool Light(Vector2 p)
        {
            if (cave.Clearance(p.X, p.Y) < 13 || InWay(cave, p, 8) || lots.Any(l => NearLot(l, p, 12))) return false;
            lamps.Add(p);
            return true;
        }

        bool Place(string record, Vector2 street, float floor, int bank, float frontage)
        {
            if (Halls.TownSizeOf(record) is not { } size) return false;
            var door = Halls.TownDoors(record).FirstOrDefault();
            if (door.HalfWidth <= 0) return false;
            var outward = new Vector2(door.Outward.X, door.Outward.Z);
            if (outward.LengthSquared() < 0.5f) return false;
            var facing = -bank * side;
            var spin = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Heading(facing) - Heading(outward));
            var turnedDoor = Turn(new(door.Centre.X, door.Centre.Z), spin);
            var min = new Vector2(float.MaxValue);
            var max = new Vector2(float.MinValue);
            foreach (var p in size.Hull)
            {
                var q = Turn(p, spin);
                var local = new Vector2(Vector2.Dot(q, axis), Vector2.Dot(q, side));
                min = Vector2.Min(min, local);
                max = Vector2.Max(max, local);
            }
            float front = bank > 0 ? min.Y : -max.Y;
            var offset = new Vector2(-Vector2.Dot(turnedDoor, axis), bank * (frontage - front));
            var pos = street + axis * offset.X + side * offset.Y;
            lots.Add(new(record, new(pos.X, floor, pos.Y), spin, pos + turnedDoor, facing, street - facing * frontage, min, max, size.YMax, axis));
            return true;
        }
    }

    internal static Vector2 Street(Segment room) => room.WidthA == SquareWidth || room.WidthA < 100 || room.WidthA == room.WidthB
        ? (room.A + room.B) / 2 : room.A + Vector2.Normalize(room.B - room.A) * 12;

    internal static IEnumerable<bool> LotRows(Cave cave, Lot lot)
    {
        var axis = lot.Along;
        var side = new Vector2(-axis.Y, axis.X);
        var at = new Vector2(lot.Position.X, lot.Position.Z);
        var lo = lot.Min - new Vector2(Way);
        var hi = lot.Max + new Vector2(Way);
        int nx = (int)MathF.Ceiling((hi.X - lo.X) / 12), nz = (int)MathF.Ceiling((hi.Y - lo.Y) / 12);
        for (int z = 0; z <= nz; z++)
        {
            for (int x = 0; x <= nx; x++)
            {
                var local = Vector2.Lerp(lo, hi, new Vector2(x / (float)nx, z / (float)nz));
                var p = at + axis * local.X + side * local.Y;
                bool within = local.X >= lot.Min.X - 5 && local.X <= lot.Max.X + 5
                    && local.Y >= lot.Min.Y - 5 && local.Y <= lot.Max.Y + 5;
                if (!cave.LotColumn(p, lot.Position.Y, within ? lot.Top : null))
                {
                    yield return false;
                    yield break;
                }
            }
            yield return true;
        }
    }

    internal static bool NearLot(Lot lot, Vector2 p, float padding)
    {
        var axis = lot.Along;
        var side = new Vector2(-axis.Y, axis.X);
        var offset = p - new Vector2(lot.Position.X, lot.Position.Z);
        // The bounds are in the town's frame, independently of which way the door faces.
        var q = new Vector2(Vector2.Dot(offset, axis), Vector2.Dot(offset, side));
        return Vector2.DistanceSquared(p, lot.Door) < (padding + 27) * (padding + 27)
            || Vector2.DistanceSquared(p, lot.Front) < (padding + 27) * (padding + 27)
            || q.X >= lot.Min.X - padding && q.X <= lot.Max.X + padding
                && q.Y >= lot.Min.Y - padding && q.Y <= lot.Max.Y + padding;
    }

    internal static bool KeepClear(Cave cave, Vector2 point, float radius)
    {
        if (!cave.Chambered) return false;
        float clearance = cave.Clearance(point.X, point.Y);
        if (clearance > 26 || clearance < -radius - 8) return true;
        if (cave.Town is { } town && town.Lots.Any(l => NearLot(l, point, radius + Way))) return true;
        return InWay(cave, point, radius);
    }

    internal static bool InWay(Cave cave, Vector2 point, float radius)
    {
        float reach = 13 + radius;
        foreach (var t in cave.Segments)
        {
            if (t.WidthA >= ChamberWidth)
            {
                var center = Street(t);
                var axis = Vector2.Normalize(new Vector2(t.B.Y - t.A.Y, t.A.X - t.B.X));
                if (Near(center - axis * t.WidthA, center + axis * t.WidthA)) return true;
            }
            else if (Near(t.A, t.B)) return true;
        }
        return false;

        bool Near(Vector2 a, Vector2 b)
        {
            var ab = b - a;
            float along = Math.Clamp(Vector2.Dot(point - a, ab) / ab.LengthSquared(), 0, 1);
            return Vector2.DistanceSquared(point, a + along * ab) < reach * reach;
        }
    }

    static float Heading(Vector2 p) => MathF.Atan2(p.X, p.Y);

    static Vector2 Turn(Vector2 p, Quaternion rotation)
    {
        var turned = Vector3.Transform(new Vector3(p.X, 0, p.Y), rotation);
        return new(turned.X, turned.Z);
    }
}
