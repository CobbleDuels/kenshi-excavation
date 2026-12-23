using System.Numerics;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Fcs;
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
    static string _prefix = "";
    static CollisionCache? _shapes;
    static GameDatabase? _data;
    static Func<GameInstall?> _install = null!;
    static MapFeatureFile? _features;

    public static void Install(ModContext c, Func<DigView[]> digs)
    {
        _prefix = c.Id + "/";
        (_digs, _data, _install) = (digs, c.Data, () => c.Terrain._host.Install);
        Hooks.Patch(c, typeof(ZoneGeometryGatherer), "AddFoliageObstacle", prefix: new(typeof(Stones), nameof(Stays)));
    }

    /// The engine sets rocks on the ground as it is now, so one that stands over a cave would end up inside it, unseen and in everybody's way.
    static bool Fell(ZoneGeometryGatherer at, Vector3 p)
    {
        if (at._map.HeightAt(p.X, p.Z, TerrainPatches.Empty) - at.TerrainHeight(p.X, p.Z) <= 60 || at._map.Edits?.Current is not { } edits) return false;
        var (column, row) = WorldLayout.ToSample(p.X, p.Z);
        int c = (int)Math.Round(column), r = (int)Math.Round(row);
        foreach (var patch in edits.All)
            if (patch.Id.StartsWith(_prefix, StringComparison.Ordinal) && patch.TryGet(c, r, out _)) return true;
        return false;
    }

    static bool Stays(ZoneGeometryGatherer __instance, FoliageObstacles.FoliageObstacle o) =>
        !Fell(__instance, o.Position) && !InTheWay(_digs(), o.Position, o.Transform, o.Walkable ? null : o.Collision, __instance._collision);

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

    /// Is one of the map's huge rocks (cliffs, stacks, statues) in the way of a dig? They are placed one by one, not scattered like the loose ones,
    /// and stand far beyond the dig, so they can't leave with the soil: their inside stays closed to people.
    internal static bool Blocks(Plan plan, Func<float, float> floorAt)
    {
        const float head = 18; // what people need above the floor
        const float step = 9;
        if (_data is not { } data || _install() is not { } install) return false;
        var shapes = _shapes ??= new(install);
        var middle = plan.ToMap(new((plan.Shape.Start + plan.Shape.End) / 2, 0));
        var features = _features ??= MapFeatureFile.Open(install);
        var zone = WorldLayout.ZoneOf(middle.X, middle.Y);
        Vector2 a = plan.ToMap(new(plan.Shape.Start, -plan.Shape.Reach)), b = plan.ToMap(new(plan.Shape.End, plan.Shape.Reach));
        Vector2 low = Vector2.Min(a, b), high = Vector2.Max(a, b);
        var near = new List<Vector3[]>();
        for (int z = zone.Y - 1; z <= zone.Y + 1; z++)
            for (int x = zone.X - 1; x <= zone.X + 1; x++)
            {
                int index = z * WorldLayout.ZoneCount + x;
                if (x < 0 || z < 0 || x >= WorldLayout.ZoneCount || z >= WorldLayout.ZoneCount || index >= features.Zones.Count) continue;
                foreach (var feature in features.Zones[index])
                {
                    if (data.Find(feature.StringId) is not { Type: FcsRecordType.MapFeatures } record
                        || record.GetPath("collision") is not { Length: > 0 } path || shapes.Get(path) is not { } rock) continue;
                    var place = WorldObjectLayout.InstanceTransform(feature.Position, feature.Rotation, feature.Scale);
                    foreach (var chunk in rock.Shapes)
                    {
                        var points = Array.ConvertAll(chunk.Vertices, v => Vector3.Transform(v, place));
                        if (points.Length == 0 || points.Max(p => p.X) < low.X || points.Min(p => p.X) > high.X
                            || points.Max(p => p.Z) < low.Y || points.Min(p => p.Z) > high.Y) continue;
                        near.Add([.. chunk.Indices.Select(i => points[i])]);
                    }
                }
            }
        if (near.Count == 0) return false;

        int free = 0, closed = 0;
        for (float x = plan.Shape.Start - 36; x <= plan.Shape.End; x += step)
        {
            float half = MathF.Max(plan.Shape.HalfWidthAt(MathF.Max(x, plan.Shape.Start)) - 9, 0), floor = floorAt(x);
            int open = 0;
            for (float y = -half; y <= half; y += step)
            {
                var at = plan.ToMap(new(x, y));
                if (near.Exists(rock => Closed(rock, at, floor))) closed++;
                else open++;
            }
            free += open;
            if (open < 2 && half >= step) return true; // no way past it
        }
        return closed > free;

        // Straight up from the floor: under its top means inside it.
        static bool Closed(Vector3[] rock, Vector2 at, float floor)
        {
            float nearest = float.MaxValue;
            bool top = false;
            for (int i = 0; i + 2 < rock.Length; i += 3)
            {
                Vector3 a = rock[i], b = rock[i + 1], c = rock[i + 2];
                float area = (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);
                if (MathF.Abs(area) < 1e-6f) continue;
                float u = ((b.X - at.X) * (c.Z - at.Y) - (b.Z - at.Y) * (c.X - at.X)) / area;
                float v = ((c.X - at.X) * (a.Z - at.Y) - (c.Z - at.Y) * (a.X - at.X)) / area;
                float w = 1 - u - v;
                if (u < 0 || v < 0 || w < 0) continue;
                float y = u * a.Y + v * b.Y + w * c.Y;
                if (y > floor + 1 && y < nearest) (nearest, top) = (y, area < 0);
            }
            return nearest < float.MaxValue && (top || nearest < floor + head);
        }
    }

    /// The zone without the grass and bushes that would come up through the floor of a gate or a tower. What the paths go around stays.
    public static GroupedFoliageZone Weed(GroupedFoliageZone zone, Vector2[][] floors)
    {
        const int side = FoliageGround.Size;
        const float cell = WorldLayout.ZoneSize / (side - 2f);
        var (x, z) = WorldLayout.ZoneOrigin(zone.Zone.Zone);
        Vector2 low = new((float)x, (float)z), high = low + new Vector2(WorldLayout.ZoneSize);
        floors = Array.FindAll(floors, hull => Array.Exists(hull, p => p.X > low.X - cell && p.Y > low.Y - cell && p.X < high.X + cell && p.Y < high.Y + cell));
        if (floors.Length == 0) return zone;

        var grass = zone.Zone.Grass;
        for (int g = 0; g < grass.Count; g++)
        {
            var patch = grass[g];
            var density = (byte[])patch.Density.Clone();
            for (int j = 0; j < side; j++)
                for (int i = 0; i < side; i++)
                {
                    // Between two points of the map it fades: a point just outside the floor still grows over its edge.
                    Vector2 at = new(patch.X0 + (i - 0.5f) * cell, patch.Z0 + (j - 0.5f) * cell);
                    if (density[j * side + i] != 0 && Array.Exists(floors, hull => Fused.InPlan(hull, at, 0.7f * cell))) density[j * side + i] = 0;
                }
            grass[g] = patch with { Density = density };
        }

        int gone = 0;
        var groups = new List<FoliageInstanceGroup>(zone.Groups.Count);
        foreach (var group in zone.Groups)
        {
            var record = group.Mesh.Record;
            if (record.GetPath("collision").Length > 0 || record.GetFloat("navmesh cutter") > 0)
            {
                groups.Add(group);
                continue;
            }
            var left = Array.FindAll(group.Instances, i => !Array.Exists(floors, hull => Fused.InPlan(hull, new(i.Transform.Translation.X, i.Transform.Translation.Z), 4)));
            gone += group.Instances.Length - left.Length;
            if (left.Length > 0) groups.Add(left.Length == group.Instances.Length ? group : group with { Instances = left });
        }
        return gone == 0 ? zone : new()
        {
            Zone = zone.Zone, Ground = zone.Ground, Groups = groups, InstanceCount = zone.InstanceCount - gone, MinY = zone.MinY, MaxY = zone.MaxY,
        };
    }

    /// The zone's rocks and trees without those a ramp or a pit took away.
    public static GroupedFoliageZone Clear(GroupedFoliageZone zone, DigView[] digs, GameInstall install)
    {
        var (x, z) = WorldLayout.ZoneOrigin(zone.Zone.Zone);
        Vector2 middle = new((float)x + WorldLayout.ZoneSize / 2f, (float)z + WorldLayout.ZoneSize / 2f);
        digs = Array.FindAll(digs, dig => dig.Started && dig.Below is null && (dig.IsRamp || dig.Downward)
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
