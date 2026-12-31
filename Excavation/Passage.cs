using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;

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
        if (!IsLoaded(ground, c, around: false))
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
        // Only what is loaded all around can tell that there is no way in: the way may go through the part that is missing.
        return !_provisional && IsLoaded(ground, c, around: true) && ++_failures >= 3 ? false : null;
    }

    /// Every zone of the cave and of the ground straight in front of it: at the edge of what is loaded, every path looks cut. A zone that only a square
    /// drawn around all of it touches is not waited for: nobody may ever come near enough to load that one. "Around" asks for those too.
    static bool IsLoaded(IWalkability ground, Cave c, bool around)
    {
        if (Route.Of(ground) is not { } paths) return false;
        var far = c.Mouth - c.Forward * 1300;
        if (around)
        {
            Vector2 center = new(c.Origin.X, c.Origin.Z), reach = new(c.Reach);
            return Ready(Vector2.Min(center - reach, far), Vector2.Max(center + reach, far));
        }
        return Ready(Vector2.Min(c.Mouth, far), Vector2.Max(c.Mouth, far)) && c.Boxes.All(b => Ready(b.From, b.To));

        bool Ready(Vector2 from, Vector2 to)
        {
            ZoneCoordinate a = WorldLayout.ZoneOf(from.X, from.Y), b = WorldLayout.ZoneOf(to.X, to.Y);
            for (int x = a.X; x <= b.X; x++)
                for (int z = a.Y; z <= b.Y; z++)
                    if (!paths.Contains(new(x, z))) return false;
            return true;
        }
    }
}
