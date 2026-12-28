using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Excavation;

static class TownFurnishing
{
    const string Torch = "5437-new_furniture_otto.mod", Fire = "16848-nodes_otto1.mod";
    internal const string Stall = "5248-TwoStorey.mod", Bench = "3461-otto.mod", Table = "3471-otto.mod", Bed = "16845-nodes_otto1.mod";
    internal const string Boxes = "5193-TwoStorey.mod", Barrels = "896-gamedata.base", Rack = "50520-Newwworld.mod";
    internal const string Workbench = "2262-gamedata.base";

    internal static IEnumerable<string> Records => [Torch, Fire, Stall, Bench, Table, Bed, Boxes, Barrels, Rack, Workbench, Residents.Cage];

    internal static void Place(World world, Cave cave, TownPlan town, ConstructionSystem construction, int owner)
    {
        foreach (var piece in Pieces(cave, town))
        {
            if (construction.Data(piece.Record) is not { } data) continue;
            var site = construction.NewSite(world, piece, data, true, owner, assignTown: false, townBuilt: true);
            cave.Furniture.Add(site.Id);
        }
    }

    internal static List<PlannedBuilding> Pieces(Cave cave, TownPlan town)
    {
        var pieces = new List<PlannedBuilding>();
        var placed = new List<(Vector2 Point, float Floor, float Radius)>();
        var preferredBank = town.Side * ((cave.Seed & 1) == 0 ? 1 : -1);

        foreach (var at in town.Lamps) Add(Torch, at, cave.FloorAt(at.X, at.Y), town.Axis);

        foreach (var lot in town.Lots)
        {
            // Keep the flame on the door's bank, to the side of the threshold and approach.
            foreach (var offset in new[] { 27f, -27f, 36f, -36f, 49f, -49f })
                if (Add(Torch, lot.Front + lot.Facing * 12 + town.Axis * offset, lot.Position.Y, lot.Facing, lot))
                    break;
        }

        for (int i = 0; i < town.Chambers.Length; i++)
        {
            var room = town.Chambers[i];
            var center = TownPlan.Street(room);
            int kind = town.Identity is { } identity ? identity.RoomUses[i]
                : room.WidthA == TownPlan.SquareWidth ? 0 : room.WidthA >= 100 ? (room == town.Chambers[1] ? 1 : 2)
                : (int)(room.WidthA - TownPlan.ChamberWidth);
            if (kind == 0)
            {
                Furnish(Fire, -65, 36);
                Furnish(Fire, 65, -36);
            }
            else Furnish(Fire, 0, kind is 1 or 2 ? -40 : 45);

            switch (kind)
            {
                case 0:
                    Furnish(Stall, -105, 105);
                    Furnish(Stall, 105, -105);
                    Furnish(Boxes, -134, 110);
                    Furnish(Barrels, 134, -110);
                    Furnish(Bench, -62, -46);
                    Furnish(Bench, 62, 46);
                    break;
                case 1:
                    Furnish(Table, -55, -63);
                    Furnish(Bench, -28, -59);
                    Furnish(Barrels, 56, -61);
                    Furnish(Bench, 30, -65);
                    break;
                case 2:
                    Furnish(Boxes, -62, -55);
                    Furnish(Barrels, 65, -55);
                    Furnish(Rack, 0, -69);
                    break;
                case 3:
                    Furnish(Bed, -30, 55);
                    Furnish(Bed, 30, 55);
                    Furnish(Bench, -28, -48);
                    break;
                case 4:
                    Furnish(Rack, -25, 56);
                    Furnish(Barrels, 38, 57);
                    Furnish(Boxes, 25, -52);
                    break;
                case 5:
                    Furnish(Residents.Cage, -32, 55);
                    Furnish(Residents.Cage, 32, 55);
                    Furnish(Bench, 25, -52);
                    break;
                case 6:
                    Furnish(Workbench, -32, 61);
                    Furnish(Boxes, 32, 55);
                    Furnish(Table, 23, -55);
                    break;
            }

            void Furnish(string record, float along, float across)
            {
                var facing = across > 0 ? -preferredBank : preferredBank;
                foreach (var (slide, shift) in new[] { (0, 0), (-12, 0), (12, 0), (0, 12), (-24, 10), (24, 10), (0, -10) })
                    if (Add(record, center + town.Axis * (along + slide) + preferredBank * (across + MathF.Sign(across) * shift),
                            room.FloorA, facing))
                        return;
            }
        }

        return pieces;

        bool Add(string record, Vector2 point, float floor, Vector2 facing, TownPlan.Lot? doorLamp = null)
        {
            if (Halls.TownSizeOf(record) is not { Hull.Length: > 0 } size) return false;
            float radius = MathF.Sqrt(size.Hull.Max(p => p.LengthSquared()));
            if (MathF.Abs(cave.FloorAt(point.X, point.Y) - floor) > 1 || cave.Clearance(point.X, point.Y) < radius + 5
                || cave.Field(new(point.X, floor + size.YMax + 3, point.Y)) < 4 || TownPlan.InWay(cave, point, radius + 5)
                || town.Lots.Any(l => MathF.Abs(l.Position.Y - floor) < 15 && l != doorLamp && TownPlan.NearLot(l, point, radius + 12))
                || placed.Any(p => MathF.Abs(p.Floor - floor) < 15 && Vector2.DistanceSquared(p.Point, point) < MathF.Pow(p.Radius + radius + 5, 2)))
                return false;
            var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(facing.X, facing.Y));
            pieces.Add(new(record, new(point.X, floor, point.Y), rotation));
            placed.Add((point, floor, radius));
            return true;
        }
    }
}
