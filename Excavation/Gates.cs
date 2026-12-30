using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Excavation;

/// A gate that is shut and locked at the mouth of a cave or a dig holds, whoever leans on it. The game lets a body be shoved across a closed door now and then,
/// and one that slides off the rock beside the gate may land on the floor behind it.
public sealed partial class DigWork
{
    const float Leap = 60; // more than anybody covers in a tick: who moves further was put there

    (ICavity Space, BuildSite Site, float Leaf, float Half, float Top)[] _gates = [];
    long _gatesRev = -1;
    int _gatesDigs = -1, _gatesStarted = -1;
    Cave[]? _gatesCaves;

    void HoldGates(World world)
    {
        long rev = BuildingStamp.Of(world, tickBucket: 20);
        int digCount = _digs.Count, startedCount = 0;
        for (int i = 0; i < digCount; i++)
            if (_digs[i].Started) startedCount++;
        if (rev != _gatesRev || digCount != _gatesDigs || startedCount != _gatesStarted || !ReferenceEquals(Caves, _gatesCaves))
        {
            (_gatesRev, _gatesDigs, _gatesStarted, _gatesCaves) = (rev, digCount, startedCount, Caves);
            _gates = [.. from site in world.Buildings.All
                         where site.Complete && !site.Destroyed && !site.Stowed && site.Carried is null && Halls.BuildData(site.Record) is { IsWallGate: true }
                         let size = Halls.Measure(site.Record)
                         where size is not null
                         let hull = size.Place(site.Position, site.Rotation)
                         let space = MouthOf(hull)
                         where space is not null
                         let wall = space.Wall
                         let across = new Vector2(-wall.Forward.Y, wall.Forward.X)
                         let doors = Halls.Doors(site.Record).Select(d => Vector3.Transform(d.Centre, site.Rotation) + site.Position).ToArray()
                         where doors.Length > 0
                         select (space, site, doors.Max(d => Vector2.Dot(new Vector2(d.X, d.Z) - wall.Point, wall.Forward)), hull.Max(p => MathF.Abs(Vector2.Dot(p - wall.Point, across))), site.Position.Y + size.YMax)];
        }
        if (_gates.Length == 0) return;
        var before = world.Characters.Previous;
        var now = world.Characters.Next;
        int high = world.Characters.HighWater;
        foreach (var (space, site, leaf, half, top) in _gates)
        {
            if (!world.Fixtures.IsShut(site.Id) || site.Stowed || site.Carried is not null || site.Destroyed || !site.Complete) continue;
            var (at, forward) = space.Wall;
            var across = new Vector2(-forward.Y, forward.X);
            float reach = space.Reach + Leap + 64f;
            float ox = space.Origin.X, oz = space.Origin.Z;
            for (int s = 0; s < high; s++)
            {
                ref var n = ref now[s];
                ref readonly var p = ref before[s];
                if (n.Position == p.Position || !n.Alive || !p.Alive || n.Generation != p.Generation) continue;
                if (MathF.Abs(n.Position.X - ox) > reach || MathF.Abs(n.Position.Z - oz) > reach) continue;
                var step = new Vector2(n.Position.X - p.Position.X, n.Position.Z - p.Position.Z);
                if (step.LengthSquared() > Leap * Leap) continue;
                bool within = Behind(n.Position), was = Behind(p.Position);
                if (within == was || (within ? p : n).Position is var other && Inner(other)) continue;
                // The only way out is the gate.
                if (!within && Along(n.Position) > leaf) continue;
                (n.Position, n.Velocity) = (p.Position, Vector3.Zero);
            }

            // Joined to it on the inside: another dig, or a cave it leads to.
            bool Inner(Vector3 v) => _digs.Exists(d => (space is not Tunnel own || d.Plan != own.Plan) && d.Covers(new(v.X, v.Z), 6) && d.IsOpenAt(new(v.X, v.Z)) && Level(d, v))
                || Array.Exists(Caves, c => c != space && c.Holds(v));

            // One that only crosses over or under the gate is no way in.
            bool Level(Dig d, Vector3 v) => d.Below is null ? MathF.Abs(v.Y - d.FloorAt(new Vector2(v.X, v.Z))) < 25 : v.Y < site.Position.Y + 25;

            static bool Holds(ICavity c, Vector3 v) => c.InPlan(v.X, v.Z) && MathF.Abs(v.Y - c.FloorAt(v.X, v.Z)) < 25;

            // How far in, from the wall of the mouth; the leaf of the gate stands before it.
            float Along(Vector3 v) => Vector2.Dot(new Vector2(v.X, v.Z) - at, forward);

            bool Behind(Vector3 v) => Along(v) is var along && along > leaf && v.Y < top
                && (Holds(space, v) || along < 30 && MathF.Abs(Vector2.Dot(new Vector2(v.X, v.Z) - at, across)) < half && MathF.Abs(v.Y - site.Position.Y) < 30);
        }
    }
}
