using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Production;

namespace Excavation;

/// Ore in the rock where nobody can see it: a room dug over a vein uncovers it. Where the veins are follows from the seed of the world, so loading the
/// save again finds the same, and players are only told of one once it is out.
sealed partial class Ore
{
    const string Vein = "vein/";
    const float Cell = 200, Region = 9000; // one ore for each region
    const int OneIn = 3; // cells of the ground with a vein in them
    const float Narrow = 60, FromWall = 26, FromDoor = 70; // half width a room needs at that spot; how far the rock stands from the wall and from a way in

    readonly SortedDictionary<string, int> _covered = new(StringComparer.Ordinal); // vein -> what was left when its room was filled in

    static bool IsVein(string id) => id.StartsWith(Vein, StringComparison.Ordinal);

    static (Vector2 At, int Amount, OreKind Kind)? VeinIn(ulong seed, int column, int row)
    {
        var r = new Random(Mixed(seed, column, row, 71));
        if (r.Next(OneIn) != 0) return null;
        var at = new Vector2(column + r.NextSingle(), row + r.NextSingle()) * Cell;
        int amount = 50 + r.Next(11) * 10;
        bool copper = _looks[(int)OreKind.Copper] is not null && new Random(Mixed(seed, (int)MathF.Floor(at.X / Region), (int)MathF.Floor(at.Y / Region), 73)).Next(5) < 2;
        return (at, amount, copper ? OreKind.Copper : OreKind.Iron);
    }

    static int Mixed(ulong seed, int x, int z, int salt) => unchecked((int)(seed ^ seed >> 32) * 31 + x * 73856093 ^ z * 19349663 ^ salt * 83492791);

    void LookForVeins(World world, DigWork work)
    {
        var rooms = work.Digs.Where(d => d is { Finished: true, Downward: false, IsRamp: false, Building: null, Tunnel: not null } && !d.Plan.Shape.IsStairs).ToArray();
        foreach (var rock in _rocks.Values.Where(r => IsVein(r.Cave)).ToArray())
        {
            Vector2 at = new(rock.At.X, rock.At.Z);
            if (Array.Exists(rooms, d => d.IsOpenAt(at) && MathF.Abs(d.FloorAt(at) - rock.At.Y) < 5)) continue;
            // Its room is gone: the rest waits in there for the next one.
            _covered[rock.Cave] = Math.Max(rock.Left, 0);
            Drop(world, rock.Cave);
        }
        foreach (var room in rooms)
        {
            Vector2 middle = room.Plan.ToMap(new((room.Plan.Shape.Start + room.Plan.Shape.End) / 2, 0));
            float reach = room.Plan.Shape.Reach;
            for (int row = (int)MathF.Floor((middle.Y - reach) / Cell); row <= (int)MathF.Floor((middle.Y + reach) / Cell); row++)
                for (int column = (int)MathF.Floor((middle.X - reach) / Cell); column <= (int)MathF.Floor((middle.X + reach) / Cell); column++)
                {
                    string id = $"{Vein}{column}.{row}";
                    if (_rocks.ContainsKey(id) || _covered.TryGetValue(id, out int rest) && rest == 0 || VeinIn(world.Seed, column, row) is not { } vein) continue;
                    if (Spot(world, work, room, vein.At) is not { } at) continue;
                    bool known = _covered.Remove(id, out int left);
                    _rocks[id] = new(id, at, Math.Abs(column * 7 + row * 13) % 628 / 100f, known ? left : vein.Amount, room.Owner >= 0 ? [room.Owner] : [], vein.Kind);
                    _published = null;
                    if (!known && room.Owner >= 0) DigWork.Notice(world, room.Owner, $"The digging uncovered a vein of {NameOf(vein.Kind)}");
                }
        }
    }

    /// The vein shows in the wall of the room closest to it, clear of the ways in and of what stands there; null when it is not in this room.
    static Vector3? Spot(World world, DigWork work, Dig room, Vector2 vein)
    {
        if (!room.Covers(vein, 0) || !room.IsOpenAt(vein)) return null;
        var shape = room.Plan.Shape;
        var local = room.Plan.ToShape(vein.X, vein.Y);
        float half = shape.HalfWidthAt(local.X);
        if (half < Narrow || local.X < shape.Start + FromWall || local.X > shape.End - FromWall) return null;
        var at = room.Plan.ToMap(new(local.X, (half - FromWall) * (local.Y < 0 ? -1 : 1)));
        if (!room.IsOpenAt(at) || Vector2.Distance(room.Plan.Access, at) < FromDoor || Array.Exists(work.Caves, c => c.InPlan(at.X, at.Y))) return null;
        foreach (var other in work.Digs)
            if (other != room && (other.Covers(at, FromWall) || Vector2.Distance(other.Plan.Access, at) < FromDoor)) return null;
        Vector3 spot = new(at.X, room.FloorAt(at), at.Y);
        return world.Buildings.All.Any(b => Vector3.Distance(b.Position, spot) < Room + (Halls.SizeOf(b.Record) is { } f ? MathF.Max(f.Bounds.Max.Length(), f.Bounds.Min.Length()) : 0)) ? null : spot;
    }
}
