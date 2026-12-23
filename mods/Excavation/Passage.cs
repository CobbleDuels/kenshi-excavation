using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// Can people get into the cave? The place is picked by the relief, but the map's large rocks are not relief and can block the mouth. Once the region
/// is loaded, tries one approach per tick and decides at the end of the scheduled window.
public sealed class Passage
{
    const int Approaches = 15;
    const float Window = 10; // seconds between checks, at least
    long _next = -1, _start = -1;
    bool _passed, _provisional;
    Vector3 _room;
    int _failures;

    /// true: people can get in; false: blocked; null: not known yet.
    public bool? Check(World world, Cave c)
    {
        int interval = Math.Max(Approaches + 1, (int)MathF.Ceiling(Window / world.TickSeconds));
        if (_next < 0)
            _next = c.IsTown ? world.Tick + 1 : world.Tick + interval + (uint)c.Seed % (uint)interval; // people wait for a town to come to life
        if (world.Tick < _next) return null;

        var ground = world.Walkability;
        if (!IsLoaded(ground, c))
        {
            _start = -1;
            _next = world.Tick + (c.IsTown ? Approaches : interval);
            return null;
        }

        if (_start < 0)
        {
            _start = world.Tick;
            _room = c.Rooms[0];
            _passed = _provisional = false;
        }

        long step = world.Tick - _start;
        if (step < Approaches)
        {
            // In front of the mouth, farther and wider each time.
            int i = (int)step;
            var p = c.Mouth + Cave.Outward(c.Forward, (i % 5 - 2) * 0.45f) * (500 + 350 * (i / 5));
            if (!_passed && ground.IsWalkable(_room.X, _room.Z, _room.Y) && ground.IsWalkable(p.X, p.Y))
            {
                var path = ground.FindPath(new(p.X, ground.GroundHeight(p.X, p.Y), p.Y), _room);
                _provisional |= path.IsProvisional;
                _passed = path is { Found: true, IsProvisional: false, Points: [.., var end] }
                    && Vector2.DistanceSquared(new(end.X, end.Z), new(_room.X, _room.Z)) < 40 * 40;
            }
            return null;
        }
        _next = _start + interval;
        _start = -1;
        if (_passed) return true;
        return !_provisional && ++_failures >= 3 ? false : null;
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
