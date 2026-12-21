using System.Numerics;
using Meitou.Content;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// The map's loose rocks that stood where people dug leave together with the soil: without this the navigation mesh keeps a hole where they were,
/// and over a ramp or a pit, which have no rock of their own to hide them, they would still be drawn.
/// The game builds the mesh and lays out the rocks on other threads, so only published copies are read.
static class Stones
{
    const float Clearance = 24; // half a rock
    const float Far = 500; // the largest pile of rocks
    const float Body = 9;
    static Func<DigView[]> _digs = null!;
    static CollisionCache? _shapes;

    public static void Install(ModContext c, Func<DigView[]> digs)
    {
        _digs = digs;
        Hooks.Patch(c, typeof(ZoneGeometryGatherer), "AddFoliageObstacle", prefix: new(typeof(Stones), nameof(Stays)));
    }

    static bool Stays(ZoneGeometryGatherer __instance, FoliageObstacles.FoliageObstacle o) =>
        !InTheWay(_digs(), o.Position, o.Transform, o.Walkable ? null : o.Collision, __instance._collision);

    static bool InTheWay(DigView[] digs, Vector3 at, in Matrix4x4 transform, string? collision, CollisionCache shapes)
    {
        Vector2 p = new(at.X, at.Z);
        if (Array.Exists(digs, dig => dig.Started && dig.Covers(p, Clearance))) return true;
        // Large piles of rock reach far from their own center: what counts is the size of each chunk.
        var near = Array.FindAll(digs, dig => dig.Started && dig.Covers(p, Far));
        if (near.Length == 0 || collision is null || shapes.Get(collision) is not { } stone) return false;
        foreach (var chunk in stone.Shapes)
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (var v in chunk.Vertices)
            {
                var m = Vector3.Transform(v, transform);
                (min, max) = (Vector3.Min(min, m), Vector3.Max(max, m));
            }
            if (Array.Exists(near, dig => Meets(dig, min, max))) return true;
        }
        return false;
    }

    static bool Meets(DigView dig, Vector3 min, Vector3 max)
    {
        Vector2 a = new(min.X - Body, min.Z - Body), b = new(max.X + Body, max.Z + Body);
        float low = dig.Floor, high = dig.Floor;
        if (dig.IsRamp)
        {
            float[] ends = [Level(a), Level(b), Level(new(a.X, b.Y)), Level(new(b.X, a.Y))];
            (low, high) = (ends.Min(), ends.Max());
        }
        return min.Y < high + 25 && max.Y > low && dig.IsOpenInBox(a, b);

        float Level(Vector2 corner) => dig.Floor + dig.Rise * Math.Clamp(dig.Plan.ToShape(corner.X, corner.Y).X, 0, dig.Plan.Shape.End);
    }

    /// The zone's rocks and trees without those a ramp or a pit took away.
    public static GroupedFoliageZone Clear(GroupedFoliageZone zone, DigView[] digs, GameInstall install)
    {
        var (x, z) = WorldLayout.ZoneOrigin(zone.Zone.Zone);
        Vector2 middle = new((float)x + WorldLayout.ZoneSize / 2f, (float)z + WorldLayout.ZoneSize / 2f);
        digs = Array.FindAll(digs, dig => dig.Started && (dig.IsRamp || dig.Downward)
            && Vector2.Distance(dig.Plan.Origin, middle) < WorldLayout.ZoneSize + dig.Plan.Shape.Reach + Far);
        if (digs.Length == 0) return zone;

        var shapes = _shapes ??= new(install);
        int gone = 0;
        var groups = new List<FoliageInstanceGroup>(zone.Groups.Count);
        foreach (var group in zone.Groups)
        {
            var record = group.Mesh.Record;
            string path = record.GetPath("collision");
            bool rock = path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
            if (!rock && record.GetFloat("navmesh cutter") <= 0)
            {
                groups.Add(group);
                continue;
            }
            string? collision = rock && !record.GetBool("walkable") ? path : null;
            var left = Array.FindAll(group.Instances, i => !InTheWay(digs, i.Transform.Translation, i.Transform, collision, shapes));
            gone += group.Instances.Length - left.Length;
            if (left.Length > 0) groups.Add(left.Length == group.Instances.Length ? group : group with { Instances = left });
        }
        return gone == 0 ? zone : new()
        {
            Zone = zone.Zone, Ground = zone.Ground, Groups = groups, InstanceCount = zone.InstanceCount - gone, MinY = zone.MinY, MaxY = zone.MaxY,
        };
    }
}
