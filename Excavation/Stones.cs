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
        (_digs, _data, _install) = (digs, c.Data, () => Halls.Install);
        Hooks.Part(c, "ZoneGeometryGatherer.AddFoliageObstacle", () => Hooks.Patch(c, typeof(ZoneGeometryGatherer), "AddFoliageObstacle", prefix: new(typeof(Stones), nameof(Stays))));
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

    /// One that stands beside a cave can be so large that its body reaches down into it and shuts the way.
    static bool Reaches(ZoneGeometryGatherer at, FoliageObstacles.FoliageObstacle o)
    {
        if (o.Collision is null || at._map.Edits?.Current is not { } edits) return false;
        var (column, row) = WorldLayout.ToSample(o.Position.X, o.Position.Z);
        const int far = (int)Far * 2 / WorldLayout.SampleSpacing;
        var ours = edits.All.Where(p => p.Id.StartsWith(_prefix, StringComparison.Ordinal)
            && p.Touches((int)column - far, (int)row - far, (int)column + far, (int)row + far)).ToArray();
        if (ours.Length == 0 || at._collision.Get(o.Collision) is not { } stone) return false;
        foreach (var chunk in stone.Shapes)
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (var v in chunk.Vertices)
            {
                var m = Vector3.Transform(v, o.Transform);
                (min, max) = (Vector3.Min(min, m), Vector3.Max(max, m));
            }
            if (min.X > max.X) continue;
            var (ax, az) = WorldLayout.ToSample(min.X, min.Z);
            var (bx, bz) = WorldLayout.ToSample(max.X, max.Z);
            int c0 = (int)MathF.Round((float)Math.Min(ax, bx)), c1 = (int)MathF.Round((float)Math.Max(ax, bx));
            int r0 = (int)MathF.Round((float)Math.Min(az, bz)), r1 = (int)MathF.Round((float)Math.Max(az, bz));
            foreach (var patch in ours)
            {
                if (!patch.Touches(c0, r0, c1 + 1, r1 + 1)) continue;
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        if (!patch.TryGet(c, r, out _)) continue;
                        var (wx, wz) = WorldLayout.FromSample(c, r);
                        var (x, z) = ((float)wx, (float)wz);
                        float floor = at.TerrainHeight(x, z);
                        if (min.Y < floor + 25 && max.Y > floor && at._map.HeightAt(x, z, TerrainPatches.Empty) - floor > 60) return true;
                    }
            }
        }
        return false;
    }

    static bool Stays(ZoneGeometryGatherer __instance, FoliageObstacles.FoliageObstacle o) =>
        !Fell(__instance, o.Position) && !Reaches(__instance, o) && !InTheWay(_digs(), o.Position, o.Transform, o.Walkable ? null : o.Collision, __instance._collision);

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
        const float step = 9;
        Vector2 a = plan.ToMap(new(plan.Shape.Start, -plan.Shape.Reach)), b = plan.ToMap(new(plan.Shape.End, plan.Shape.Reach));
        var near = RocksAt(Vector2.Min(a, b), Vector2.Max(a, b));
        if (near.Count == 0) return false;

        int free = 0, closed = 0;
        for (float x = plan.Shape.Start - 36; x <= plan.Shape.End; x += step)
        {
            float half = MathF.Max(plan.Shape.HalfWidthAt(MathF.Max(x, plan.Shape.Start)) - 9, 0), floor = floorAt(x);
            int open = 0;
            for (float y = -half; y <= half; y += step)
            {
                if (Closed(near, plan.ToMap(new(x, y)), floor)) closed++;
                else open++;
            }
            free += open;
            if (open < 2 && half >= step) return true; // no way past it
        }
        return closed > free;
    }

    /// The same for a town, before the world gets it: from the mouth, can people walk to every part of it around those rocks, and is there room
    /// for its houses? A town cut off would stand empty for good.
    internal static bool Blocks(Cave town)
    {
        const float step = 9;
        Vector2 low = new(float.MaxValue), high = new(float.MinValue);
        foreach (var s in town.Segments)
        {
            Vector2 wide = new(MathF.Max(s.WidthA, s.WidthB));
            low = Vector2.Min(low, Vector2.Min(s.A, s.B) - wide);
            high = Vector2.Max(high, Vector2.Max(s.A, s.B) + wide);
        }
        var near = RocksAt(low, high);
        if (near.Count == 0) return false;

        int columns = (int)((high.X - low.X) / step) + 3, rows = (int)((high.Y - low.Y) / step) + 3;
        var floors = new float[columns * rows];
        var depth = new float[columns * rows]; // how far inside a segment: the one that holds the point best gives its floor
        foreach (var s in town.Segments)
        {
            var line = s.B - s.A;
            float wide = MathF.Max(s.WidthA, s.WidthB), length = line.LengthSquared();
            var (i0, j0) = Cell(Vector2.Min(s.A, s.B) - new Vector2(wide));
            var (i1, j1) = Cell(Vector2.Max(s.A, s.B) + new Vector2(wide));
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    var p = Point(i, j);
                    float t = length < 1 ? 0 : Math.Clamp(Vector2.Dot(p - s.A, line) / length, 0, 1);
                    float inside = float.Lerp(s.WidthA, s.WidthB, t) * 0.8f - Vector2.Distance(p, s.A + line * t);
                    if (inside <= depth[j * columns + i]) continue;
                    depth[j * columns + i] = inside;
                    floors[j * columns + i] = float.Lerp(s.FloorA, s.FloorB, t);
                }
        }

        // 0 rock around the cave, 1 floor, 2 one of the huge rocks, 3 walked.
        var state = new byte[columns * rows];
        int floor = 0, closed = 0;
        for (int k = 0; k < state.Length; k++)
        {
            if (depth[k] <= 0) continue;
            floor++;
            bool shut = Closed(near, Point(k % columns, k / columns), floors[k]);
            if (shut) closed++;
            state[k] = (byte)(shut ? 2 : 1);
        }
        if (closed > floor / 10) return true;
        if (closed == 0) return false;

        var queue = new Queue<int>();
        Walk(Nearest(town.Segments[0].A));
        while (queue.TryDequeue(out int k))
        {
            Walk(k - 1);
            Walk(k + 1);
            Walk(k - columns);
            Walk(k + columns);
        }
        return !Array.TrueForAll(town.Segments, s => Reached(s.A) && Reached(s.B));

        (int, int) Cell(Vector2 p) => (Math.Clamp((int)((p.X - low.X) / step) + 1, 1, columns - 2), Math.Clamp((int)((p.Y - low.Y) / step) + 1, 1, rows - 2));
        Vector2 Point(int i, int j) => low + new Vector2(i - 1, j - 1) * step;
        bool Reached(Vector2 p) => state[Nearest(p)] == 3;

        // The free cell closest to the point, a few cells around it.
        int Nearest(Vector2 p)
        {
            var (i, j) = Cell(p);
            int best = j * columns + i;
            float far = float.MaxValue;
            for (int y = Math.Max(1, j - 5); y <= Math.Min(rows - 2, j + 5); y++)
                for (int x = Math.Max(1, i - 5); x <= Math.Min(columns - 2, i + 5); x++)
                    if (Free(y * columns + x) && Vector2.DistanceSquared(Point(x, y), p) is var d && d < far) (best, far) = (y * columns + x, d);
            return best;
        }

        // People keep some distance from a rock.
        bool Free(int k) => state[k] is 1 or 3 && state[k - 1] != 2 && state[k + 1] != 2 && state[k - columns] != 2 && state[k + columns] != 2;

        void Walk(int k)
        {
            if (state[k] != 1 || !Free(k)) return;
            state[k] = 3;
            queue.Enqueue(k);
        }
    }

    readonly record struct Rock(Vector2 Min, Vector2 Max, float Top, Vector3[] Faces);

    /// None when the game does not tell any more.
    static List<Rock> RocksAt(Vector2 low, Vector2 high) => Hooks.Run<List<Rock>>("the map's huge rocks", [], () => Rocks(low, high));

    static List<Rock> Rocks(Vector2 low, Vector2 high)
    {
        var near = new List<Rock>();
        if (_data is not { } data || _install() is not { } install) return near;
        var shapes = _shapes ??= new(install);
        var features = _features ??= MapFeatureFile.Open(install);
        ZoneCoordinate from = WorldLayout.ZoneOf(low.X, low.Y), to = WorldLayout.ZoneOf(high.X, high.Y);
        for (int z = Math.Min(from.Y, to.Y) - 1; z <= Math.Max(from.Y, to.Y) + 1; z++)
            for (int x = Math.Min(from.X, to.X) - 1; x <= Math.Max(from.X, to.X) + 1; x++)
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
                        if (points.Length == 0) continue;
                        Vector2 min = new(points.Min(p => p.X), points.Min(p => p.Z)), max = new(points.Max(p => p.X), points.Max(p => p.Z));
                        if (max.X < low.X || min.X > high.X || max.Y < low.Y || min.Y > high.Y) continue;
                        near.Add(new(min, max, points.Max(p => p.Y), [.. chunk.Indices.Select(i => points[i])]));
                    }
                }
            }
        return near;
    }

    static bool Closed(List<Rock> near, Vector2 at, float floor)
    {
        foreach (var rock in near)
            if (at.X >= rock.Min.X && at.X <= rock.Max.X && at.Y >= rock.Min.Y && at.Y <= rock.Max.Y && rock.Top > floor && Closed(rock.Faces, at, floor)) return true;
        return false;
    }

    // Straight up from the floor: under its top means inside it.
    static bool Closed(Vector3[] rock, Vector2 at, float floor)
    {
        const float head = 18; // what people need above the floor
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
