using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// Can people get into the cave? The place is picked by the relief, but the map's large rocks are not relief and can block the mouth. Once the region
/// is loaded, asks the game for a path from outside to the first room; that is slow and runs outside the simulation.
public sealed class Passage
{
    const int Interval = 10_000; // real ms: the game rebuilds paths in the background, and newly opened ground takes a while
    Task<bool>? _query;
    long _next = -1;
    int _failures;

    /// true: people can get in; false: blocked; null: not known yet.
    public bool? Check(World world, Cave c)
    {
        if (_query is { IsCompleted: false }) return null;
        if (_query is { } finished)
        {
            _query = null;
            bool? passes = finished.IsCompletedSuccessfully ? finished.Result : null;
            if (passes == true) return true;
            if (passes == false && ++_failures >= 3) return false;
            _next = Environment.TickCount64 + Interval;
        }
        if (_next < 0) _next = Environment.TickCount64 + Interval;
        var ground = world.Walkability;
        var room = c.Rooms[0];
        if (world.Tick % 20 != c.Seed % 20 || Environment.TickCount64 < _next || !IsLoaded(ground, c)) return null;
        _query = Task.Run(() => Passes(ground, c, room));
        return null;
    }

    static bool Passes(IWalkability ground, Cave c, Vector3 room)
    {
        if (!ground.IsWalkable(room.X, room.Z, room.Y)) return false;
        for (int i = 0; i < 15; i++)
        {
            // In front of the mouth, farther and wider each time.
            var p = c.Mouth + Cave.Outward(c.Forward, (i % 5 - 2) * 0.45f) * (500 + 350 * (i / 5));
            if (!ground.IsWalkable(p.X, p.Y)) continue;
            var path = ground.FindPath(new(p.X, ground.GroundHeight(p.X, p.Y), p.Y), room);
            if (path is { Found: true, IsProvisional: false, Points: [.., var end] } && Vector2.Distance(new(end.X, end.Z), new(room.X, room.Z)) < 40) return true;
        }
        return false;
    }

    /// Every zone of the cave and of the ground in front of it: at the edge of what is loaded, every path looks cut.
    static bool IsLoaded(IWalkability ground, Cave c)
    {
        if (((ground as NavAdapter)?.Navmesh ?? ground as NavmeshWalkability) is not { } mesh) return false;
        Vector2 center = new(c.Origin.X, c.Origin.Z), far = c.Mouth - c.Forward * 1300;
        var from = Vector2.Min(center - new Vector2(c.Reach), far);
        var to = Vector2.Max(center + new Vector2(c.Reach), far);
        ZoneCoordinate a = WorldLayout.ZoneOf(from.X, from.Y), b = WorldLayout.ZoneOf(to.X, to.Y);
        for (int x = Math.Min(a.X, b.X); x <= Math.Max(a.X, b.X); x++)
            for (int z = Math.Min(a.Y, b.Y); z <= Math.Max(a.Y, b.Y); z++)
                if (!mesh.World.Contains(new(x, z))) return false;
        return true;
    }
}
