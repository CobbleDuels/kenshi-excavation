using System.Numerics;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Navigation;

namespace Excavation;

sealed record TownPlan(Vector2 Center, Vector2 Axis, TownPlan.Lot[] Lots)
{
    const float Way = 26, Frontage = 104, Bay = 310;
    internal const float HalfWidth = 450, SectionHeight = 144, Spine = 2 * Bay;
    const string Saloon = "611-gamedata.base", Tallhouse = "758-gamedata.base";
    static readonly string[][] Houses =
    [
        ["772-gamedata.base", "778-gamedata.base"],
        ["3384-TwoStorey.mod", "4092-TwoStorey.mod"],
    ];

    internal sealed record Lot(string Record, Vector3 Position, Quaternion Rotation, Vector2 Door, Vector2 Facing, Vector2 Front)
    {
        internal Vector2 Inward(float distance) => Door - Facing * distance;
    }

    internal Vector2 Side => new(-Axis.Y, Axis.X);
    internal Vector2 At(float along, float across) => Center + Axis * along + Side * across;

    internal static TownPlan? Fit(Cave cave)
    {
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
            if (Halls.Measure(record) is not { } size) return false;
            DoorSpot door = Halls.Doors(record).FirstOrDefault();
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

    static float Heading(Vector2 p) => MathF.Atan2(p.X, p.Y);

    static Vector2 Turn(Vector2 p, Quaternion rotation)
    {
        var turned = Vector3.Transform(new Vector3(p.X, 0, p.Y), rotation);
        return new(turned.X, turned.Z);
    }
}
