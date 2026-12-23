using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Excavation;

/// A gate that is shut and locked at the mouth of a cave holds, whoever leans on it. The game lets a body be shoved across a closed door now and then,
/// and one that slides off the rock beside the gate may land on the floor behind it.
public sealed partial class DigWork
{
    const float Leap = 60; // more than anybody covers in a tick: who moves further was put there

    (Cave Cave, BuildSite Site, float Leaf, float Half, float Top)[] _gates = [];

    void HoldGates(World world)
    {
        if (world.Tick % 10 == 0)
            _gates = [.. from site in world.Buildings.All
                         where site.Complete && !site.Destroyed && !site.Stowed && site.Carried is null && Halls.BuildData(site.Record) is { IsWallGate: true }
                         let cave = Array.Find(Caves, c => c.Across(site))
                         where cave is not null && Halls.Measure(site.Record) is not null
                         let size = Halls.Measure(site.Record)
                         let across = new Vector2(-cave.Forward.Y, cave.Forward.X)
                         let doors = Halls.Doors(site.Record).Select(d => Vector3.Transform(d.Centre, site.Rotation) + site.Position).ToArray()
                         where doors.Length > 0
                         select (cave, site, doors.Max(d => Vector2.Dot(new Vector2(d.X, d.Z) - cave.Wall.Point, cave.Forward)), size.Place(site.Position, site.Rotation).Max(p => MathF.Abs(Vector2.Dot(p - cave.Wall.Point, across))), site.Position.Y + size.YMax)];
        foreach (var (cave, site, leaf, half, top) in _gates)
        {
            if (!world.Fixtures.IsShut(site.Id)) continue;
            var (at, forward) = cave.Wall;
            var across = new Vector2(-forward.Y, forward.X);
            var before = world.Characters.Previous;
            var now = world.Characters.Next;
            for (int s = 0; s < now.Length; s++)
            {
                ref var n = ref now[s];
                ref readonly var p = ref before[s];
                if (n.Position == p.Position || !n.Alive || !p.Alive || n.Generation != p.Generation) continue;
                var step = new Vector2(n.Position.X - p.Position.X, n.Position.Z - p.Position.Z);
                if (step.LengthSquared() > Leap * Leap) continue;
                bool within = Behind(n.Position), was = Behind(p.Position);
                if (within == was || (within ? p : n).Position is var other && _digs.Exists(d => d.Covers(new(other.X, other.Z), 6) && d.IsOpenAt(new(other.X, other.Z)))) continue;
                // The only way out is the gate.
                if (!within && Along(n.Position) > leaf) continue;
                (n.Position, n.Velocity) = (p.Position, Vector3.Zero);
            }

            // How far in, from the wall of the mouth; the leaf of the gate stands before it.
            float Along(Vector3 v) => Vector2.Dot(new Vector2(v.X, v.Z) - at, forward);

            bool Behind(Vector3 v) => Along(v) is var along && along > leaf && v.Y < top
                && (cave.Holds(v) || along < 30 && MathF.Abs(Vector2.Dot(new Vector2(v.X, v.Z) - at, across)) < half && MathF.Abs(v.Y - site.Position.Y) < 30);
        }
    }
}
