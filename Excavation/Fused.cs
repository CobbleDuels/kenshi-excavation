using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Game.Building;
using Meitou.Game.Rendering.Objects;
using Meitou.Simulation.Navigation;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ground;

namespace Excavation;

/// A building set into a mountainside: a tower half in the rock, a gate at the mouth of a cave. It stands level on its lowest side and the mountain gives way
/// only where the building is, so the rock hugs its walls. The mark of it is its piece of terrain, which the game saves and sends; it goes when the building does.
sealed class Fused
{
    internal const string Prefix = "fused-", WayPrefix = "approach-";
    const float Worth = 40; // less rise than this the game's own rules take care of
    const float Steepest = 420, Skin = 3; // the rock reaches this far into the walls
    internal const string TooSteep = "The mountain is too steep here for this building", InTheWay = "There is a cave or a dig under here at another height",
        Drops = "The ground falls away too much in front of the mouth", Buried = "Its door would open into the rock. Turn it around";

    public required string Id { get; init; }
    Vector2[] _hull = [];
    float _radius;

    public required Vector2[] Hull
    {
        get => _hull;
        init
        {
            _hull = value;
            if (value.Length == 0)
            {
                Center = default;
                _radius = 0;
                return;
            }
            Vector2 sum = default;
            for (int i = 0; i < value.Length; i++) sum += value[i];
            Center = sum / value.Length;
            float maxD2 = 0;
            for (int i = 0; i < value.Length; i++)
                maxD2 = MathF.Max(maxD2, Vector2.DistanceSquared(value[i], Center));
            _radius = MathF.Sqrt(maxD2);
        }
    }
    public required float Floor { get; init; }
    public required float Top { get; init; }

    public Vector2 Center { get; private set; }
    public float Radius => _radius;

    /// How far from the edge of the building, positive inside.
    float Depth(float x, float z) => Depth(Hull, new(x, z));

    static float Depth(Vector2[] hull, Vector2 p)
    {
        float turn = 0, least = float.MaxValue;
        for (int i = 0; i < hull.Length; i++)
        {
            Vector2 a = hull[i], b = hull[(i + 1) % hull.Length];
            turn += a.X * b.Y - a.Y * b.X;
        }
        // A torch post is a point or a line on the ground: nothing is inside it, and what counts is how far it is.
        if (MathF.Abs(turn) < 1)
        {
            float gap = float.MaxValue;
            for (int i = 0; i < hull.Length; i++)
            {
                Vector2 a = hull[i], side = hull[(i + 1) % hull.Length] - a;
                gap = MathF.Min(gap, Vector2.Distance(p, a + side * Math.Clamp(Vector2.Dot(p - a, side) / MathF.Max(side.LengthSquared(), 1e-6f), 0, 1)));
            }
            return -gap;
        }
        for (int i = 0; i < hull.Length; i++)
        {
            Vector2 a = hull[i], along = hull[(i + 1) % hull.Length] - a;
            if (along.LengthSquared() < 1e-3f) continue;
            along = Vector2.Normalize(along);
            least = MathF.Min(least, (along.X * (p.Y - a.Y) - along.Y * (p.X - a.X)) * MathF.Sign(turn));
        }
        return least;
    }

    internal static bool InPlan(Vector2[] hull, Vector2 p, float margin = 0) => hull.Length > 2 && Depth(hull, p) > -margin;
    internal bool InPlan(float x, float z, float margin = 0) => Depth(x, z) > -margin;
    internal bool Holds(Vector3 p) => p.Y > Floor - 2 && p.Y < Top && InPlan(p.X, p.Z, -Skin);

    /// Whether the mountain gives way to buildings on this server; gates at a mouth always fit it.
    internal static bool Allowed = true;

    /// The buildings that may be set into the rock: houses, and gates.
    static BuildingFootprint? SizeOf(BuildingBuildData b, string record) => b.IsWallGate ? Halls.Measure(record) : Halls.SizeOf(record);

    /// null when the ground there needs nothing; a reason when it can't be done.
    static (Fused? Fits, string? Reason) Find(string id, BuildingFootprint footprint, Vector2 at, float? height, Quaternion rotation, Func<float, float, float> ground, Func<float, float, float> mountain, bool mouth = false)
    {
        var hull = footprint.Place(new(at.X, 0, at.Y), rotation);
        if (hull.Length < 3) return default;
        float low = float.MaxValue, high = float.MinValue;
        foreach (var p in Points(hull, 0))
        {
            float y = ground(p.X, p.Y);
            (low, high) = (MathF.Min(low, y), MathF.Max(high, y));
        }
        float floor = height ?? WorldLayout.RawToHeight(WorldLayout.HeightToRaw(low));
        if (!mouth && high - floor < Worth) return default;
        // Some side of it has to be in the open; under the rock it is a hall that opens.
        if (!mouth && !hull.Any(p => mountain(p.X, p.Y) < floor + 30)) return default;
        return high - floor > Steepest ? (null, TooSteep) : (new() { Id = id, Hull = hull, Floor = floor, Top = floor + MathF.Max(footprint.YMax, 30) + 4 }, null);
    }

    /// A net over the plan of the building, half a terrain sample apart, edges included.
    static IEnumerable<Vector2> Points(Vector2[] hull, float margin)
    {
        const float step = WorldLayout.SampleSpacing / 2f;
        foreach (var p in hull) yield return p;
        for (float z = hull.Min(p => p.Y); z <= hull.Max(p => p.Y); z += step)
            for (float x = hull.Min(p => p.X); x <= hull.Max(p => p.X); x += step)
                if (Depth(hull, new(x, z)) > margin) yield return new(x, z);
    }

    #region In the simulation

    /// The piece of terrain that goes down to the building's floor; null when there is nothing to take out.
    static TerrainPatch? Cut(Fused f, Func<int, int, int, int, ushort[]> read, bool always)
    {
        var (c0, r0) = WorldLayout.ToSample(f.Hull.Min(p => p.X), f.Hull.Min(p => p.Y));
        var (c1, r1) = WorldLayout.ToSample(f.Hull.Max(p => p.X), f.Hull.Max(p => p.Y));
        int column = (int)Math.Floor(c0), row = (int)Math.Floor(r0), columns = (int)Math.Ceiling(c1) - column + 1, rows = (int)Math.Ceiling(r1) - row + 1;
        var samples = read(column, row, columns, rows);
        var changed = new bool[samples.Length];
        ushort floor = WorldLayout.HeightToRaw(f.Floor);
        for (int n = 0; n < samples.Length; n++)
        {
            var (x, z) = WorldLayout.FromSample(column + n % columns, row + n / columns);
            if (samples[n] > floor && f.InPlan((float)x, (float)z)) (samples[n], changed[n]) = (floor, true);
            // By its patch it is known that the rock closed around it.
            else if (always && f.InPlan((float)x, (float)z)) changed[n] = true;
        }
        return Array.Exists(changed, c => c) ? new TerrainPatch(Prefix + f.Id, column, row, columns, rows, samples, changed) : null;
    }

    internal static TerrainPatch? For(World world, Meitou.Simulation.Construction.BuildSite b, ICavity? mouth, Func<int, int, int, int, ushort[]> read, Func<float, float, float> mountain) =>
        Halls.BuildData(b.Record) is { } data && SizeOf(data, b.Record) is { } size
            && Find(b.Id, size, new(b.Position.X, b.Position.Z), b.Position.Y, b.Rotation, world.Walkability.TerrainHeight, mountain,
                mouth is not null).Fits is { } fits ? Cut(fits, read, mouth is not null) : null;

    const float WayHalf = 52, WaySlope = 0.5f, WaySides = 0.95f, WayFlare = 0.3f, Longest = 420;

    /// Does it stand across this mouth? Gates of old versions stand a bit further in.
    internal static bool Across(Vector2[] hull, (Vector2 Point, Vector2 Forward) mouth)
    {
        // Its middle is close to the mouth it closes: a long gate reaches the mouth of another cave across a narrow valley.
        float near = float.MaxValue, far = float.MinValue;
        foreach (var p in hull)
        {
            float along = Vector2.Dot(p - mouth.Point, mouth.Forward);
            (near, far) = (MathF.Min(near, along), MathF.Max(far, along));
        }
        if ((near + far) / 2 is < Sunk - 60 or > 12 + 60) return false;
        for (float d = Sunk; d <= 12; d += 6)
            if (InPlan(hull, mouth.Point + mouth.Forward * d)) return true;
        return false;
    }

    /// The cave or the dig whose mouth it stands across, the closest one. A dig that starts from another or from a cave has no mouth of its own.
    internal static ICavity? MouthOf(Vector2[] hull, Cave[] caves, IEnumerable<Tunnel> digs)
    {
        if (hull.Length < 3) return null;
        var center = new Vector2(hull.Average(p => p.X), hull.Average(p => p.Y));
        return caves.Cast<ICavity>().Concat(digs.Where(t => t.Entrance is not null)).Where(m => Across(hull, m.Wall)).OrderBy(m => Vector2.DistanceSquared(m.Wall.Point, center))
            .FirstOrDefault(m => m is not Tunnel t || !Array.Exists(caves, c => Vector2.Distance(new(c.Origin.X, c.Origin.Z), t.Plan.Origin) < c.Reach + t.Reach && t.LeadOutOf(c).Throat is not null));
    }

    /// The same, as this player's game has them.
    static ICavity? MouthOf(Vector2[] hull) => MouthOf(hull, CaveView.Spaces.Caves, CaveView.Spaces.Digs.Where(d => d.Below is null).Select(d => d.Tunnel).OfType<Tunnel>());

    static (int Column, int Row, int Columns, int Rows) Around(Vector2[] hull, float margin)
    {
        var (c0, r0) = WorldLayout.ToSample(hull.Min(p => p.X) - margin, hull.Min(p => p.Y) - margin);
        var (c1, r1) = WorldLayout.ToSample(hull.Max(p => p.X) + margin, hull.Max(p => p.Y) + margin);
        int column = (int)Math.Floor(c0), row = (int)Math.Floor(r0);
        return (column, row, (int)Math.Ceiling(c1) - column + 1, (int)Math.Ceiling(r1) - row + 1);
    }

    /// Lumps, so that the rock that rises does not look cast in a mould. -1 to 1.
    static float Rough(float x, float z) => (MathF.Sin(x * 0.061f + 1.7f * MathF.Sin(z * 0.043f)) + MathF.Sin(z * 0.083f + 1.3f * MathF.Sin(x * 0.037f))) / 2;

    static float Smooth(float t) => Math.Clamp(t, 0, 1) is var c ? c * c * (3 - 2 * c) : 0;

    /// What the land around it becomes. A gate gets shoulders of rock on both sides and an open way down to it; a building gets the mountain around its back and flanks.
    /// Front is where whoever stands in the way of the rock goes. busy tells where the land has to stay as it is.
    internal static (TerrainPatch Patch, Vector2 Front)? Land(Meitou.Simulation.Construction.BuildSite b, ICavity? mouth, Cave[] caves, Func<Vector2, bool> busy, Func<int, int, int, int, ushort[]> read, Func<float, float, float> mountain)
    {
        if (Halls.BuildData(b.Record) is not { } data || SizeOf(data, b.Record) is not { } size) return null;
        var hull = size.Place(b.Position, b.Rotation);
        if (hull.Length < 3) return null;
        var center = new Vector2(hull.Average(p => p.X), hull.Average(p => p.Y));
        return !data.IsWallGate ? Flanks() : mouth is not null ? Portal(mouth) : null;

        (TerrainPatch, Vector2)? Portal(ICavity cave)
        {
            var (point, inward) = cave.Wall;
            Vector2 outward = -inward, side = new(-outward.Y, outward.X);
            var middle = point + inward * Sunk; // of the frame
            float half = hull.Max(p => MathF.Abs(Vector2.Dot(p - middle, side))), end = hull.Max(p => Vector2.Dot(p - middle, outward));
            var (column, row, columns, rows) = Around(hull, Longest);
            var samples = read(column, row, columns, rows);
            var changed = new bool[samples.Length];
            // Beside stairs the rock is a low wall that ends under them, too steep to get onto, and past it the ground lies out of a blow's reach.
            float? ledge = Stairs(b.Record) is { } foot ? b.Position.Y + MathF.Max(foot - Blow, MathF.Min(foot - Clearance, Barrier)) : null;
            float low = Stairs(b.Record) is { } first ? b.Position.Y + first - Blow : 0;
            for (int n = 0; n < samples.Length; n++)
            {
                var (x, z) = WorldLayout.FromSample(column + n % columns, row + n / columns);
                var at = new Vector2((float)x, (float)z);
                float along = Vector2.Dot(at - middle, outward), aside = MathF.Abs(Vector2.Dot(at - middle, side)), beside = aside - half;
                float now = WorldLayout.RawToHeight(samples[n]), then = now;
                if (InPlan(hull, at))
                {
                    if (along > Face - 18) then = MathF.Min(now, b.Position.Y); // its steps lie on open ground
                    else if (ledge is { } under && !cave.InPlan(at.X, at.Y)) then = MathF.Min(now, under);
                }
                else if (along > (beside < 0 ? Face - 18 : Face))
                {
                    if (along > end + Longest) continue;
                    float open = MathF.Max(0, aside - MathF.Max(half, WayHalf) - MathF.Max(0, along - end) * WayFlare);
                    then = MathF.Min(now, b.Position.Y + MathF.Max(0, along - end) * WaySlope + open * WaySides + (open > 12 ? 5 * Rough(at.X, at.Y) : 0));
                }
                else if (!busy(at) && !(along < Sunk + 9 && cave.InPlan(at.X, at.Y)) && !Array.Exists(caves, c => c != cave && Way(c, at)))
                {
                    // It goes on down until it meets the ground, however far that falls away.
                    float most = float.PositiveInfinity;
                    if (ledge is { } shelf)
                    {
                        float wall = shelf - (MathF.Max(0, beside - 28) + MathF.Max(0, -along - 110)) * Unwalkable;
                        if (beside > -9) then = wall;
                        most = MathF.Max(wall, low + MathF.Max(0, MathF.Max(beside - Apart, -along - 75)) * 1.6f);
                        if (beside > -9 && now > most && !cave.InPlan(at.X, at.Y))
                        {
                            (samples[n], changed[n]) = (WorldLayout.HeightToRaw(most), true);
                            continue;
                        }
                    }
                    else if (beside > -9) then = b.Position.Y + size.YMax * 0.72f - beside * 0.7f - MathF.Max(0, beside - 90) * 0.6f - MathF.Max(0, -along - 60) * 1.1f + 7 * Rough(at.X, at.Y);
                    // The hollow the cave had worn at its mouth closes up to the mountain that was there.
                    then = then > now || cave is Cave worn && worn.Hollow(at.X, at.Y) ? MathF.Max(now, MathF.Min(most, MathF.Max(then, mountain(at.X, at.Y)))) : now;
                }
                if (MathF.Abs(then - now) < 1) continue;
                (samples[n], changed[n]) = (WorldLayout.HeightToRaw(then), true);
            }
            return Array.Exists(changed, c => c) ? (new TerrainPatch(WayPrefix + b.Id, column, row, columns, rows, samples, changed), middle + outward * (end + 40)) : null;
        }

        // Another cave, or the way to its mouth.
        static bool Way(Cave c, Vector2 at) => c.InPlan(at.X, at.Y) || at - c.Wall.Point is var off && -Vector2.Dot(off, c.Forward) is > -20 and < 160 && MathF.Abs(off.X * c.Forward.Y - off.Y * c.Forward.X) < 70;

        (TerrainPatch, Vector2)? Flanks()
        {
            const float around = 150;
            float floor = b.Position.Y;
            var (column, row, columns, rows) = Around(hull, around);
            var samples = read(column, row, columns, rows);
            Vector2 up = default;
            Each((n, at, depth) =>
            {
                if (depth < 45) up += Vector2.Normalize(at - center) * MathF.Max(0, WorldLayout.RawToHeight(samples[n]) - floor);
            });
            up = up.LengthSquared() < 1 ? default : Vector2.Normalize(up);
            var back = new List<float>();
            Each((n, at, depth) =>
            {
                if (depth < 55 && Vector2.Dot(Vector2.Normalize(at - center), up) > 0.75f) back.Add(WorldLayout.RawToHeight(samples[n]) - floor);
            });
            back.Sort();
            float peak = back.Count == 0 ? 0 : MathF.Min(back[back.Count * 3 / 4], size.YMax * 0.8f);
            var (min, max) = size.Bounds;
            // Where each door is and the way out of it.
            var doors = Halls.Doors(b.Record).Select(d => (At: Turned(new(d.Centre.X, d.Centre.Z)) + new Vector2(b.Position.X, b.Position.Z),
                Way: Turned(Meitou.Simulation.Locks.DoorPoints.Away(d, new((min.X + max.X) / 2, 0, (min.Y + max.Y) / 2))), Half: d.HalfWidth)).ToArray();
            var changed = new bool[samples.Length];
            Each((n, at, depth) =>
            {
                var d = Vector2.Normalize(at - center);
                float turned = MathF.Acos(Math.Clamp(Vector2.Dot(d, up), -1, 1)) * 180 / MathF.PI, hold = peak < Worth ? 0 : 1 - Smooth((turned - 65) / 70);
                if (busy(at)) return;
                float now = WorldLayout.RawToHeight(samples[n]), then = now;
                if (hold > 0.02f) then = MathF.Max(now, floor + peak * hold - depth * (1.25f + 0.25f * Rough(at.Y, at.X)) + 14 * hold * Rough(at.X, at.Y));
                // Nobody's way out is closed: in front of a door the ground is level with it, and rises to both sides.
                foreach (var (door, way, half) in doors)
                    if (at - door is var off && Vector2.Dot(off, way) is > -12 and var ahead)
                        then = MathF.Min(then, floor + 0.9f * MathF.Max(0, MathF.Abs(off.X * way.Y - off.Y * way.X) - half - 26) + 0.9f * MathF.Max(0, ahead - Porch));
                if (MathF.Abs(then - now) < 1) return;
                (samples[n], changed[n]) = (WorldLayout.HeightToRaw(then), true);
            });
            // What is drawn still has the mountain where the building stands, and would lean out of its walls: where the land outside is open it goes down there too.
            for (int n = 0; n < samples.Length; n++)
            {
                int c = n % columns, r = n / columns;
                if (!Inside(c, r)) continue;
                var (x, z) = WorldLayout.FromSample(column + c, row + r);
                var at = new Vector2((float)x, (float)z);
                bool open = Array.Exists(doors, d => Vector2.Dot(at - d.At, d.Way) > -45 && MathF.Abs((at - d.At).X * d.Way.Y - (at - d.At).Y * d.Way.X) < d.Half + 26);
                // Two samples away: the walls stand further in than the plan goes.
                for (int k = 0; k < 25 && !open; k++)
                    open = c + k % 5 - 2 is var i && r + k / 5 - 2 is var j && i >= 0 && j >= 0 && i < columns && j < rows && !Inside(i, j)
                        && WorldLayout.RawToHeight(samples[j * columns + i]) < floor + 20;
                if (open) (samples[n], changed[n]) = (Math.Min(samples[n], WorldLayout.HeightToRaw(floor)), true);
            }
            bool Inside(int c, int r) => WorldLayout.FromSample(column + c, row + r) is var (x, z) && InPlan(hull, new((float)x, (float)z));
            float far = hull.Max(p => Vector2.Dot(p - center, -up));
            return Array.Exists(changed, c => c) ? (new TerrainPatch(WayPrefix + b.Id, column, row, columns, rows, samples, changed), center - up * (far + 40)) : null;

            Vector2 Turned(Vector2 v)
            {
                var t = Vector3.Transform(new(v.X, 0, v.Y), b.Rotation);
                return new(t.X, t.Z);
            }

            void Each(Action<int, Vector2, float> look)
            {
                for (int n = 0; n < samples.Length; n++)
                {
                    var (x, z) = WorldLayout.FromSample(column + n % columns, row + n / columns);
                    var at = new Vector2((float)x, (float)z);
                    if (-Depth(hull, at) is > 0 and < around and var depth) look(n, at, depth);
                }
            }
        }
    }

    const float Clearance = 14; // from the rock beside a gate up to its stairs
    const float Barrier = 34; // of rock that nobody gets over
    const float Unwalkable = 2.4f; // the game walks up to 40 degrees, and the samples of the land are far apart
    const float Blow = 38, Apart = 68; // a blow reaches 34 up or down; and how far to the side the ground stays that low
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, float?> _stairs = new();

    /// How high over its floor the stairs at the ends of a gate begin; null for one with nothing to stand on beside its passage.
    static float? Stairs(string record) => _stairs.GetOrAdd(record, static id =>
    {
        var doors = Halls.Doors(id).ToArray();
        if (doors.Length == 0 || Halls.Measure(id) is null) return null;
        var walks = Walks.From(Halls.Walls(id), Vector3.Zero, Quaternion.Identity, Vector2.UnitY, Vector2.UnitX, 0);
        return walks.Beside(doors.Max(d => d.HalfWidth - d.Centre.Z), doors.Max(d => d.HalfWidth + d.Centre.Z)) ? MathF.Min(walks.Lowest(false), walks.Lowest(true)) : null;
    });

    const float Porch = 90; // of level ground in front of a door
    const float Face = 34; // from the middle of a gate to the front of the rock beside it

    #endregion

    #region While placing

    internal const float Front = Sunk - 8, Behind = Sunk + 20; // from where on the rock is that of the cave, inside and outside
    const float Sunk = -48; // from the start of the rock to the middle of a gate: it stands in front of it, whole

    /// Where a gate goes to stand across a mouth. Walls run along their own Z, so people walk through along X; the origin is at one end.
    internal static (Vector2 At, float Yaw) Across(BuildingFootprint size, Vector2 mouth, Vector2 forward, float yaw)
    {
        var (min, max) = size.Bounds;
        var now = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        // Of the two ways round, the one closer to how it is held.
        var wanted = now.X * forward.X + now.Z * forward.Y < 0 ? -forward : forward;
        yaw = -MathF.Atan2(wanted.Y, wanted.X);
        var middle = Vector3.Transform(new((min.X + max.X) / 2, 0, (min.Y + max.Y) / 2), Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        return (mouth + forward * Sunk - new Vector2(middle.X, middle.Z), yaw);
    }

    /// The turn that shows a gate's outer face to whoever comes to the mouth: its stairs and doors are for those inside. As held, when it has no such face.
    internal static float Facing(string record, Vector2 forward, float yaw)
    {
        float outer = Halls.Doors(record).Select(d => d.Outward.X).FirstOrDefault(x => MathF.Abs(x) > 0.5f);
        return outer == 0 ? yaw : outer > 0 ? -MathF.Atan2(-forward.Y, -forward.X) : -MathF.Atan2(forward.Y, forward.X);
    }

    static (string Building, Vector2 At, float Yaw, float Tilt, bool Allowed)? _asked;
    static long _askedAt, _until;
    static (Fused? Fits, string? Reason) _answer;

    /// What the mountain will open for the building in hand.
    internal static Fused? Opening => Environment.TickCount64 < _until ? _answer.Fits : null;

    internal static string? Ask(BuildingBuildData building, Vector2 at, float yaw)
    {
        long now = Environment.TickCount64;
        if (_asked != (building.Id, at, yaw, Footing.Tilt, Allowed) || now - _askedAt > 1000)
        {
            (_asked, _askedAt) = ((building.Id, at, yaw, Footing.Tilt, Allowed), now);
            _answer = SizeOf(building, building.Id) is { } size ? Look(building, size, at, yaw) : default;
        }
        _until = now + 400;
        return _answer.Reason;
    }

    static (Fused?, string?) Look(BuildingBuildData building, BuildingFootprint size, Vector2 at, float yaw)
    {
        var (record, gate, rotation) = (building.Id, building.IsWallGate, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
        // At a mouth it stands on the floor that was dug, and its foundations reach the ground outside.
        float? dug = null;
        float low = float.MaxValue;
        var hull = size.Place(new(at.X, 0, at.Y), rotation);
        // The way into a natural cave goes down: a gate stands level with its start, its steps bridge what falls away inside and a cut leads down to it outside.
        if (gate && MouthOf(hull) is { } mouth)
        {
            var (point, inward) = mouth.Wall;
            float floor = CaveView.Walked(point.X + inward.X * 12, point.Y + inward.Y * 12), deepest = float.MaxValue;
            for (float d = 0; InPlan(hull, point + inward * d); d += 6)
                deepest = MathF.Min(deepest, CaveView.Walked(point.X + inward.X * d, point.Y + inward.Y * d));
            return floor - deepest > -size.YMin + 8 ? (null, Drops) : Find("", size, at, floor, rotation, CaveView.Walked, Halls.Mountain, mouth: true);
        }
        // Where the game takes it as it is, the land stays as it is.
        if (!Allowed || gate || Footing.Snaps(building) || !Footing.Refuses(building, at, yaw, size.Bounds, CaveView.Walked)) return default;
        foreach (var p in Points(hull, 0))
        {
            low = MathF.Min(low, CaveView.Walked(p.X, p.Y));
            if (CaveView.Dug(p.X, p.Y) is not { } floor) continue;
            if (MathF.Abs(floor - (dug ??= floor)) > 18) return (null, InTheWay);
        }
        var found = Find("", size, at, dug, rotation, CaveView.Walked, Halls.Mountain);
        if (found.Fits is null) return found;
        if (dug - low > MathF.Max(10, -size.YMin)) return (null, Drops);
        var doors = Halls.Doors(record).ToArray();
        return doors.Length > 0 && Array.TrueForAll(doors, d => Shut(d, size, found.Fits, at, rotation)) ? (null, Buried) : found;
    }

    /// Is there rock right in front of that door? The mountain is only opened where the building itself stands.
    static bool Shut(Meitou.Simulation.Locks.DoorSpot door, BuildingFootprint size, Fused place, Vector2 at, Quaternion rotation)
    {
        var (min, max) = size.Bounds;
        var away = Meitou.Simulation.Locks.DoorPoints.Away(door, new((min.X + max.X) / 2, 0, (min.Y + max.Y) / 2));
        Vector3 from = Vector3.Transform(door.Centre, rotation), way = Vector3.Transform(new(away.X, 0, away.Y), rotation);
        float outside = 0;
        for (float d = 6; outside < 48 && d < 300; d += 6)
        {
            Vector2 p = new(at.X + from.X + way.X * d, at.Y + from.Z + way.Z * d);
            if (place.InPlan(p.X, p.Y)) continue;
            outside += 6;
            if (CaveView.Walked(p.X, p.Y) > place.Floor + MathF.Max(door.Foot, 0) + 8 + outside * 0.7f) return true;
        }
        return false;
    }

    internal static void Forget() => _until = 0;

    #endregion

    #region Drawing

    static volatile Fused[] _standing = [];
    static readonly Dictionary<string, (Fused Fused, Task<Drawn> Drawn, TerrainPatch? Land, ICavity? Mouth, Tunnel[] Neighbors)> Holes = [];
    static (TerrainPatches? Patches, long Buildings, DigView[]? Digs, Cave[]? Caves) _followed;

    /// The one at this place, counting the building in hand.
    internal static Fused? At(float x, float z, float margin = 0)
    {
        if (Opening is { } hand && hand.InPlan(x, z, 90)) return hand; // the game also looks at the ground at the corners around it
        foreach (var f in _standing)
            if (f.InPlan(x, z, margin)) return f;
        return null;
    }

    internal static object Standing => _standing;

    /// The plans of what stands on ground of its own.
    internal static Vector2[][] Floors(TerrainPatches patches, string mod) =>
        [.. _standing.Where(f => patches.Find(mod + "/" + Prefix + f.Id) is not null || patches.Find(mod + "/" + WayPrefix + f.Id) is not null).Select(f => f.Hull)];

    /// The gate across the mouth of this cave.
    internal static Fused? GateOf(ICavity c) => c.Entrance is { } mouth ? Array.Find(_standing, f => Across(f.Hull, mouth)) : null;

    /// Where stones and plants have no place: around the gate and on the way down to it.
    internal static Func<Vector3, bool> Taken(Cave c)
    {
        if (GateOf(c) is not { } gate) return _ => false;
        var (at, forward) = c.Wall;
        return p => gate.InPlan(p.X, p.Z, 8) || new Vector2(p.X, p.Z) - at is var q && -Vector2.Dot(q, forward) is > 0 and < 300 && MathF.Abs(q.X * forward.Y - q.Y * forward.X) < WayHalf + 70;
    }

    internal static Fused[] StandingList => _standing;

    internal static bool Open(Vector3 p)
    {
        var standing = _standing;
        for (int i = 0; i < standing.Length; i++)
            if (standing[i].Holds(p)) return true;
        return false;
    }

    internal static void AddNear(Vector3 eye, float range, List<InteriorVolume> into)
    {
        var standing = _standing;
        if (standing.Length == 0) return;
        var eye2 = new Vector2(eye.X, eye.Z);
        float limit = range + 1000;
        float limit2 = limit * limit;
        for (int i = 0; i < standing.Length; i++)
        {
            var f = standing[i];
            if (Vector2.DistanceSquared(f.Center, eye2) >= limit2 || CaveView.Bare(f.Hull)) continue;
            if (Holes.TryGetValue(f.Id, out var entry) && entry.Drawn.IsCompletedSuccessfully)
                into.Add(entry.Drawn.Result.Hole);
        }
    }

    /// The buildings whose piece of terrain is out, as this player's game has them.
    internal static void Follow(WorldSnapshot snapshot, TerrainPatches patches, TerrainPatches visible, string mod, DigView[] digs, Cave[] caves)
    {
        var now = (patches, snapshot.BuildingsRevision, digs, caves);
        if (_followed == now) return;
        _followed = now;
        string prefix = mod + "/" + Prefix;
        if (!patches.All.Any(p => p.Id.StartsWith(prefix, StringComparison.Ordinal)))
        {
            if (_standing.Length > 0) _standing = [];
            Prune();
            return;
        }
        var ids = patches.All.Where(p => p.Id.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p.Id[prefix.Length..]).ToHashSet(StringComparer.Ordinal);
        var tunnels = digs.Where(d => d.Below is null).Select(d => d.Tunnel).OfType<Tunnel>().ToArray();
        var standing = new List<Fused>();
        foreach (var b in snapshot.Buildings)
        {
            if (!ids.Contains(b.Id) || Halls.BuildData(b.Record) is not { } data || SizeOf(data, b.Record) is not { } size) continue;
            if (data.IsWallGate && (b.Destroyed || b.Stowed || b.Carrier is not null)) continue;
            var hull = size.Place(b.Position, b.Rotation);
            var land = patches.Find(mod + "/" + WayPrefix + b.Id);
            var mouth = MouthOf(hull, caves, tunnels);
            var (host, neighbors) = data.IsWallGate && mouth is not null ? RoofSpaces(hull, mouth, tunnels) : (mouth, []);
            if (!Holes.TryGetValue(b.Id, out var made) || !ReferenceEquals(made.Land, land) || !Equals(made.Mouth, host)
                || !made.Neighbors.SequenceEqual(neighbors)
                || made.Fused.Floor != b.Position.Y || !made.Fused.Hull.SequenceEqual(hull))
            {
                var f = new Fused { Id = b.Id, Hull = hull, Floor = b.Position.Y, Top = b.Position.Y + MathF.Max(size.YMax, 30) + 4 };
                var (record, position, rotation) = (b.Record, b.Position, b.Rotation);
                bool gate = data.IsWallGate;
                if (made.Drawn is { } before) Discard(before);
                Holes[b.Id] = made = (f, CaveView.Later(() => f.Carve(record, position, rotation, land, host, gate, visible, neighbors)), land, host, neighbors);
            }
            standing.Add(made.Fused);
        }
        if (!standing.SequenceEqual(_standing)) _standing = [.. standing];
        Prune();
    }

    /// Lets go of the rock of gates and buildings that are gone.
    static void Prune()
    {
        if (Holes.Count == _standing.Length) return;
        foreach (var (id, made) in Holes.Where(h => !Array.Exists(_standing, f => f.Id == h.Key)).ToArray())
        {
            Holes.Remove(id);
            Discard(made.Drawn);
        }
    }

    /// The game may still be reading its files, and it may not even be made yet.
    static void Discard(Task<Drawn> old) => old.ContinueWith(d => CaveView.Discard([.. d.Result.Parts.SelectMany(p => p.Meshes.Select(m => m.Mesh)), .. d.Result.Hole.MaskMeshes ?? []]),
        CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    const int Turns = 72; // directions the outline is taken in
    const float Layer = 12;

    /// How far the building reaches at each height, in every direction from its middle: what the rock closes around. Where it is open, a gate's passage or a door, the plan counts.
    float[][] Outline(string record, Vector3 position, Quaternion rotation)
    {
        var (found, plan) = Reaches(record, position, rotation);
        int layers = found.Length;
        for (int l = 0; l < layers; l++)
        {
            var row = found[l];
            if (row.Count(r => r > 0) < Turns * 0.4f)
            {
                found[l] = l > 0 ? found[l - 1] : plan;
                continue;
            }
            // Beams and poles that stick out go into the rock. Where this height has no wall, the one below goes on.
            var under = l > 0 ? found[l - 1] : plan;
            var smooth = new float[Turns];
            for (int t = 0; t < Turns; t++)
            {
                var near = Enumerable.Range(-2, 5).Select(k => (t + k + Turns) % Turns).Select(k => row[k] > 0 ? row[k] : under[k]).Order().ToArray();
                smooth[t] = MathF.Min(near[2], plan[t]);
            }
            found[l] = smooth;
        }
        return found;
    }

    /// How far from the middle its walls stand at each height (0: nothing there), and how far the plan goes.
    (float[][] Found, float[] Plan) Reaches(string record, Vector3 position, Quaternion rotation)
    {
        var plan = Enumerable.Range(0, Turns).Select(t => Ray(t)).ToArray();
        int layers = Math.Max(2, (int)MathF.Ceiling((Top - Floor) / Layer) + 1);
        var found = new float[layers][];
        for (int l = 0; l < layers; l++) found[l] = new float[Turns];
        foreach (var (vertices, indices) in Halls.Walls(record))
        {
            var world = Array.ConvertAll(vertices, v => Vector3.Transform(v, rotation) + position - new Vector3(Center.X, Floor, Center.Y));
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                Vector3 a = world[indices[i]], b = world[indices[i + 1]], c = world[indices[i + 2]];
                float low = MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), high = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                for (int l = Math.Max(0, (int)MathF.Ceiling(low / Layer - 0.5f)); l < layers && (l + 0.5f) * Layer <= high; l++)
                {
                    float y = (l + 0.5f) * Layer;
                    Vector2? from = null;
                    foreach (var (p, q) in ((Vector3, Vector3)[])[(a, b), (b, c), (c, a)])
                    {
                        if (p.Y < y == q.Y < y) continue;
                        var at = Vector3.Lerp(p, q, (y - p.Y) / (q.Y - p.Y));
                        if (from is { } f) Reach(found[l], f, new(at.X, at.Z));
                        else from = new(at.X, at.Z);
                    }
                }
            }
        }
        return (found, plan);

        float Ray(int turn)
        {
            var d = Toward(turn);
            float near = 0, far = 4000;
            for (int n = 0; n < 20; n++)
                if ((near + far) / 2 is var mid && InPlan(Center.X + d.X * mid, Center.Y + d.Y * mid)) near = mid; else far = mid;
            return near;
        }

        static void Reach(float[] row, Vector2 a, Vector2 b)
        {
            int steps = Math.Clamp((int)(Vector2.Distance(a, b) / 3) + 1, 1, 400);
            for (int n = 0; n <= steps; n++)
            {
                var p = Vector2.Lerp(a, b, (float)n / steps);
                int turn = (int)MathF.Round(MathF.Atan2(p.Y, p.X) / MathF.Tau * Turns + Turns) % Turns;
                row[turn] = MathF.Max(row[turn], p.Length());
            }
        }
    }

    static Vector2 Toward(int turn) => new(MathF.Cos(turn * MathF.Tau / Turns), MathF.Sin(turn * MathF.Tau / Turns));

    const float StairFoot = 58; // from the end of the walks inwards
    const float RoofCell = 7, RoofShoulder = 54, RoofTail = 132, RoofBury = 18, RoofRelief = 8;

    // In gate coordinates, keep each level until width has been tested. A thin rail above a deck
    // cannot hide the deck, and adjacent treads can give a shallow step enough depth to stand on.
    sealed class Walks(Vector2 start, int width, int depth, float[] low)
    {
        const float Step = 2, HalfFoot = 4, Riser = 6;
        internal const float RoofStep = RoofCell / 2;
        const float Pad = 2 * RoofStep + Step, Blend = 24;
        internal float Front => start.Y - Blend;
        internal float Left => start.X - Blend;
        internal float Right => start.X + (width - 1) * Step + Blend;
        internal float Back => start.Y + Array.FindLastIndex(low, float.IsFinite) / width * Step;

        internal static Walks From(IReadOnlyList<(Vector3[] Vertices, int[] Indices)> model,
            Vector3 position, Quaternion rotation, Vector2 side, Vector2 into, float floor)
        {
            var faces = new List<(Vector3 A, Vector3 B, Vector3 C, float Area)>();
            Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
            foreach (var (vertices, indices) in model)
            {
                var placed = Array.ConvertAll(vertices, v =>
                {
                    var p = Vector3.Transform(v, rotation) + position;
                    Vector2 xz = new(p.X, p.Z);
                    return new Vector3(Vector2.Dot(xz, side), p.Y, Vector2.Dot(xz, into));
                });
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    Vector3 a = placed[indices[i]], b = placed[indices[i + 1]], c = placed[indices[i + 2]];
                    var normal = Vector3.Cross(b - a, c - a);
                    // (side, up, into) reverses handedness.
                    float up = -normal.Y;
                    if (up <= 1e-4f || up < 0.7660444f * normal.Length() || MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) <= floor + 4) continue;
                    faces.Add((a, b, c, up));
                    min = Vector2.Min(min, Vector2.Min(Plan(a), Vector2.Min(Plan(b), Plan(c))));
                    max = Vector2.Max(max, Vector2.Max(Plan(a), Vector2.Max(Plan(b), Plan(c))));
                }
            }
            if (faces.Count == 0) return new(default, 0, 0, []);

            var start = new Vector2(MathF.Floor(min.X / Step), MathF.Floor(min.Y / Step)) * Step;
            int width = (int)MathF.Ceiling((max.X - start.X) / Step) + 1, depth = (int)MathF.Ceiling((max.Y - start.Y) / Step) + 1;
            var levels = new List<float>?[width * depth];
            foreach (var (a, b, c, area) in faces)
            {
                Vector2 origin = (Plan(a) - start) / Step, bGrid = (Plan(b) - start) / Step, cGrid = (Plan(c) - start) / Step;
                Vector2 first = Vector2.Min(origin, Vector2.Min(bGrid, cGrid)), last = Vector2.Max(origin, Vector2.Max(bGrid, cGrid));
                Vector2 ab = Plan(b - a), ac = Plan(c - a);
                for (int k = (int)MathF.Ceiling(first.Y); k <= last.Y; k++)
                    for (int i = (int)MathF.Ceiling(first.X); i <= last.X; i++)
                    {
                        Vector2 offset = (new Vector2(i, k) - origin) * Step;
                        float u = Cross(offset, ac) / area, v = Cross(ab, offset) / area;
                        if (u < -0.0001f || v < -0.0001f || u + v > 1.0001f) continue;
                        float y = a.Y + u * (b.Y - a.Y) + v * (c.Y - a.Y);
                        if (y > floor + 4) (levels[k * width + i] ??= []).Add(y);
                    }
            }

            const int radius = (int)(HalfFoot / Step);
            var disk = new List<(int X, int Z)>();
            for (int z = -radius; z <= radius; z++)
                for (int x = -radius; x <= radius; x++)
                    if (x * x + z * z <= radius * radius) disk.Add((x, z));
            var low = new float[levels.Length];
            Array.Fill(low, float.PositiveInfinity);
            for (int k = radius; k < depth - radius; k++)
                for (int i = radius; i < width - radius; i++)
                {
                    if (levels[k * width + i] is not { } sample) continue;
                    foreach (float y in sample)
                    {
                        if (!disk.All(d => levels[(k + d.Z) * width + i + d.X]?.Exists(h => MathF.Abs(h - y) <= Riser) == true)) continue;
                        foreach (var (x, z) in disk)
                        {
                            int n = (k + z) * width + i + x;
                            foreach (float h in levels[n]!)
                                if (MathF.Abs(h - y) <= Riser) low[n] = MathF.Min(low[n], h);
                        }
                    }
                }
            return new(start, width, depth, low);

            static Vector2 Plan(Vector3 p) => new(p.X, p.Z);
            static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
        }

        /// How high the outermost steps are, at that end.
        internal float Lowest(bool right)
        {
            float edge = right ? float.NegativeInfinity : float.PositiveInfinity, lowest = float.PositiveInfinity;
            for (int i = 0; i < low.Length; i++)
                if (float.IsFinite(low[i])) edge = right ? MathF.Max(edge, start.X + i % width * Step) : MathF.Min(edge, start.X + i % width * Step);
            for (int i = 0; i < low.Length; i++)
                if (float.IsFinite(low[i]) && MathF.Abs(start.X + i % width * Step - edge) < 12) lowest = MathF.Min(lowest, low[i]);
            return lowest;
        }

        internal bool Beside(float left, float right)
        {
            float area = 0;
            for (int i = 0; i < low.Length; i++)
            {
                float s = start.X + i % width * Step;
                if (float.IsFinite(low[i]) && (s < -left - HalfFoot || s > right + HalfFoot)) area += Step * Step;
            }
            return area > 1200; // the top of a frame is no walk
        }

        internal float At(float across, float along)
        {
            Vector2 at = new(across, along);
            var first = (at - start - new Vector2(Blend)) / Step;
            var last = (at - start + new Vector2(Blend)) / Step;
            float limit = float.PositiveInfinity;
            for (int k = Math.Max(0, (int)MathF.Ceiling(first.Y)); k < depth && k <= last.Y; k++)
                for (int i = Math.Max(0, (int)MathF.Ceiling(first.X)); i < width && i <= last.X; i++)
                {
                    float y = low[k * width + i];
                    if (!float.IsFinite(y)) continue;
                    float d = Vector2.Distance(at, start + new Vector2(i, k) * Step);
                    if (d >= Blend) continue;
                    // The mesh can cross a whole grid cell between samples. The cap stays below
                    // the lowest deck throughout that band, leaving all the space above it open.
                    float t = Math.Clamp((d - Pad) / (Blend - Pad), 0, 1);
                    limit = MathF.Min(limit, y - 2 + 140 * Smooth(t));
                }
            return limit;
        }
    }

    /// Keep only the stretch of each dig that can reach the arch.
    static (ICavity Host, Tunnel[] Neighbors) RoofSpaces(Vector2[] hull, ICavity mouth, Tunnel[] tunnels)
    {
        var center = new Vector2(hull.Average(p => p.X), hull.Average(p => p.Y));
        float reach = hull.Max(p => Vector2.Distance(center, p)) + Vector2.Distance(center, mouth.Wall.Point) + RoofTail + RoofShoulder;
        var neighbors = new List<Tunnel>();
        foreach (var dig in tunnels)
        {
            if (Equals(dig, mouth)) continue;
            var p = dig.Plan.ToShape(center.X, center.Y);
            var shape = dig.Plan.Shape;
            float half = shape.CircleRadius > 0 ? shape.CircleRadius : shape.Boxes.Max(b => b.HalfWidth);
            if (MathF.Abs(p.Y) < reach + half && p.X + reach > dig.Start && p.X - reach < dig.End)
                neighbors.Add(Limit(dig));
        }
        return (mouth is Tunnel host ? Limit(host) : mouth, [.. neighbors]);

        Tunnel Limit(Tunnel dig)
        {
            float end = MathF.Min(dig.End, dig.Plan.ToShape(center.X, center.Y).X + reach + 4 * RoofCell);
            return end < dig.End ? dig with { End = end } : dig;
        }
    }

    /// The arch above the passage, with its feet and tail in the terrain.
    Mesh Roof(string record, Vector3 position, Quaternion rotation, float[][] outline, ICavity mouth, Func<float, float, float> height, Vector2 tiling, Tunnel[] tunnels, out Walks? walks)
    {
        const float cell = RoofCell, shoulder = RoofShoulder, tail = RoofTail, bury = RoofBury, relief = RoofRelief;
        walks = null;
        var doors = Halls.Doors(record).ToArray();
        if (doors.Length == 0) return new();
        var center = Center;
        var (point, into) = mouth.Wall;
        Vector2 side = new(-into.Y, into.X);
        float header = float.MinValue, leaf = float.MaxValue, left = 0, right = 0;
        foreach (var door in doors)
        {
            var at = position + Vector3.Transform(door.Centre, rotation);
            var offset = new Vector2(at.X, at.Z) - center;
            float across = Vector2.Dot(offset, side);
            left = MathF.Max(left, door.HalfWidth - across);
            right = MathF.Max(right, door.HalfWidth + across);
            leaf = MathF.Min(leaf, Vector2.Dot(offset, into));
            header = MathF.Max(header, at.Y + door.HalfHeight);
        }
        float clear = header + 2;
        var profile = outline[Math.Clamp((int)((header - Floor) / Layer), 0, outline.Length - 1)];
        var rim = Enumerable.Range(0, Turns).Select(t => Toward(t) * profile[t]).ToArray();
        float front = MathF.Max(leaf - Skin, rim.Min(p => Vector2.Dot(p, into)) + Skin);
        float wall = Vector2.Dot(point - center, into);
        float back = MathF.Max(wall, rim.Max(p => Vector2.Dot(p, into)));
        float crown = clear + Math.Clamp(16 + (Top - header) * 0.18f, 18, 31);
        float leftEdge = MathF.Max(left + 2 * cell, Hull.Max(p => Vector2.Dot(center - p, side))) + shoulder;
        float rightEdge = MathF.Max(right + 2 * cell, Hull.Max(p => Vector2.Dot(p - center, side))) + shoulder;
        var surfaces = Walks.From(Halls.Walls(record), position - new Vector3(center.X, 0, center.Y),
            rotation, side, into, Floor);
        if (surfaces.Beside(left, right))
        {
            walks = surfaces;
            return RoofUnderWalks(surfaces, mouth, tunnels, height, tiling, into, side,
                front, wall, MathF.Max(wall, MathF.Min(back, surfaces.Back)), crown, clear, left, right, leftEdge, rightEdge);
        }

        float end = back + tail;
        for (float a = back; a <= end - 4 * cell; a += cell)
        {
            var p = center + into * a;
            if (height(p.X, p.Y) >= crown + bury) { end = a + 4 * cell; break; }
        }
        Vector2[] corners = [At(front, -leftEdge), At(front, rightEdge), At(end, -leftEdge), At(end, rightEdge)];
        float x0 = corners.Min(p => p.X) - 2 * cell, z0 = corners.Min(p => p.Y) - 2 * cell;
        int nx = Span(corners.Max(p => p.X) + 2 * cell - x0), nz = Span(corners.Max(p => p.Y) + 2 * cell - z0);
        var columns = new (float Edge, float Bottom, float Top, float Noise, float Headroom, Tunnel[]? Digs)[nx * nz];
        float lo = clear, hi = crown;
        for (int k = 0; k < nz; k++)
            for (int i = 0; i < nx; i++)
            {
                Vector2 p = new(x0 + i * cell, z0 + k * cell);
                float a = Vector2.Dot(p - center, into), s = Vector2.Dot(p - center, side);
                if (a <= front || a >= end || s <= -leftEdge || s >= rightEdge) continue;
                float passage = s < 0 ? left : right, edge = s < 0 ? leftEdge : rightEdge;
                float bank = MathF.Abs(s) - passage - cell;
                float flank = Smooth(bank / (edge - passage - cell - shoulder * 0.4f));
                float rear = Smooth((a - back) / (end - back));
                float ground = height(p.X, p.Y);
                float noise = Rough(p.X, p.Y);
                float lip = front + relief * (0.5f + 0.5f * noise);
                float border = MathF.Min(a - lip, MathF.Min(end - a, edge - MathF.Abs(s)));
                bool host = a >= wall && mouth.InPlan(p.X, p.Y);
                float backClear = host ? mouth.FloorAt(p.X, p.Y) + clear - Floor : ground - bury;
                float bottom = float.Lerp(float.Lerp(clear, backClear, rear), MathF.Min(ground - bury, clear - bury), flank);
                float foot = ground - bury * 0.5f;
                float top = float.Lerp(crown + noise * relief, foot, flank * flank);
                float headroom = host ? MathF.Max(backClear, MathF.Min(mouth.Ceiling(p.X, p.Y), foot)) : float.NegativeInfinity;
                top = float.Lerp(top, foot, rear);
                if (host) top = MathF.Max(top, headroom + 2 * cell);
                var nearby = tunnels.Length == 0 ? [] : tunnels.Where(t => t.InPlan(p.X, p.Y)).ToArray();
                columns[k * nx + i] = (border, bottom, top, noise, headroom, nearby);
                (lo, hi) = (MathF.Min(lo, bottom), MathF.Max(hi, top));
            }
        float y0 = lo - 2 * cell;
        int ny = Span(hi + 2 * cell - y0);
        var stone = new Sculpture(new(x0, y0, z0), nx, ny, nz, cell);
        for (int k = 0; k < nz; k++)
            for (int i = 0; i < nx; i++)
            {
                var (edge, bottom, top, noise, headroom, nearby) = columns[k * nx + i];
                for (int j = 0; j < ny; j++)
                {
                    var p = stone.At(i, j, k);
                    float f = -cell;
                    if (nearby is not null)
                    {
                        float strata = relief * 0.45f * MathF.Sin(p.Y * 0.15f + 2 * noise);
                        f = MathF.Min(MathF.Min(edge, edge + strata), MathF.Min(p.Y - bottom, top - p.Y + strata));
                        if (f > -cell && p.Y < headroom + cell) f = MathF.Min(f, MathF.Max(-mouth.Field(p), p.Y - headroom));
                        if (f > -cell)
                            foreach (var dig in nearby) f = MathF.Min(f, -dig.Field(p));
                    }
                    stone.Field[stone.I(i, j, k)] = f;
                }
            }
        return stone.Mesh(new(center.X, Floor, center.Y), false, (p, flat) => Sculpture.Normal(stone.Sample, p, flat, -1), tiling: tiling);

        Vector2 At(float along, float across) => center + into * along + side * across;
        static int Span(float width) => (int)MathF.Ceiling(width / cell) + 1;
    }

    Mesh RoofUnderWalks(Walks walks, ICavity mouth, Tunnel[] tunnels, Func<float, float, float> height, Vector2 tiling,
        Vector2 into, Vector2 side, float front, float wall, float back, float crown, float clear,
        float left, float right, float leftEdge, float rightEdge)
    {
        const float cell = Walks.RoofStep;
        Vector2 center = Center;
        float end = back + RoofTail;
        float start = MathF.Min(front, walks.Front), west = MathF.Min(-leftEdge, walks.Left), east = MathF.Max(rightEdge, walks.Right);
        Vector2[] corners = [At(start, west), At(start, east), At(end, west), At(end, east)];
        float x0 = corners.Min(p => p.X) - 2 * cell, z0 = corners.Min(p => p.Y) - 2 * cell;
        int nx = Span(corners.Max(p => p.X) + 2 * cell - x0), nz = Span(corners.Max(p => p.Y) + 2 * cell - z0);
        var columns = new (float Edge, float Bottom, float Top, bool Host, Tunnel[]? Digs)[nx * nz];
        float lo = clear, hi = crown;
        for (int k = 0; k < nz; k++)
            for (int i = 0; i < nx; i++)
            {
                Vector2 p = new(x0 + i * cell, z0 + k * cell);
                float a = Vector2.Dot(p - center, into), s = Vector2.Dot(p - center, side);
                if (a <= start || a >= end || s <= west || s >= east) continue;

                float ground = height(p.X, p.Y);
                float aside = MathF.Abs(s), passage = s < 0 ? left : right;
                // It comes down before the stairs at the ends: nothing of it stands by them.
                float edge = MathF.Max(passage + 4 * cell, MathF.Min(s < 0 ? leftEdge : rightEdge, (s < 0 ? -walks.Left : walks.Right) - StairFoot));
                float rib = MathF.Sin(a * 0.052f + s * 0.031f) * MathF.Cos(s * 0.048f - a * 0.017f);
                float border = MathF.Min(a - front - 2 - 2 * rib, MathF.Min(end - a, edge - aside));
                float flank = Smooth((aside - passage) / (edge - passage));
                // Where the ground is as high as the rock there is little left to cover.
                float rear = Smooth((a - back) / Math.Clamp(2 * cell + 0.35f * (crown - ground), 5 * cell, RoofTail - 4 * cell));
                float fade = 1 - (1 - flank) * (1 - rear);
                float top = float.Lerp(crown + 4 * rib, ground - 3 * cell, fade);
                float foot = ground - RoofBury;
                float bottom = float.Lerp(clear, foot, fade);
                float limit = walks.At(s, a);
                top = MathF.Min(top, limit);
                if (border <= 0 || top <= bottom) continue;
                var nearby = tunnels.Length == 0 ? [] : tunnels.Where(t => t.InPlan(p.X, p.Y)).ToArray();
                columns[k * nx + i] = (border, bottom, top, a > wall - cell, nearby);
                (lo, hi) = (MathF.Min(lo, bottom), MathF.Max(hi, top));
            }
        float y0 = lo - 2 * cell;
        int ny = Span(hi + 2 * cell - y0);
        var stone = new Sculpture(new(x0, y0, z0), nx, ny, nz, cell);
        for (int k = 0; k < nz; k++)
            for (int i = 0; i < nx; i++)
            {
                var (edge, bottom, top, host, nearby) = columns[k * nx + i];
                for (int j = 0; j < ny; j++)
                {
                    var p = stone.At(i, j, k);
                    float field = nearby is null ? -cell : MathF.Min(edge, MathF.Min(p.Y - bottom, top - p.Y));
                    if (nearby is not null && field > -cell)
                    {
                        if (host) field = MathF.Min(field, -mouth.Field(p));
                        foreach (var dig in nearby) field = MathF.Min(field, -dig.Field(p));
                    }
                    stone.Field[stone.I(i, j, k)] = field;
                }
            }
        // Use Sculpture's dominant-face projection. Flat skirts get both horizontal axes;
        // steep faces still use the same world-height phase as the cliff.
        return stone.Mesh(new(center.X, Floor, center.Y), false,
            (p, flat) => Sculpture.Normal(stone.Sample, p, flat, -1, RoofCell), tiling: tiling);

        Vector2 At(float a, float s) => center + into * a + side * s;
        static int Span(float width) => (int)MathF.Ceiling(width / cell) + 1;
    }

    /// The hole in the mountain, and the rock seen where the building does not fill it.
    Drawn Carve(string record, Vector3 position, Quaternion rotation, TerrainPatch? land, ICavity? mouth, bool gate, TerrainPatches visible, Tunnel[] tunnels)
    {
        const float below = -40;
        var outline = Outline(record, position, rotation);
        var (material, tint, tiling, suffix) = CaveView.RockAt(Center);
        float VisibleHeight(float x, float z) => CaveView.Height(x, z, visible);
        Walks? walks = null;
        var crown = gate && mouth is not null ? Roof(record, position, rotation, outline, mouth, VisibleHeight, tiling, tunnels, out walks) : new Mesh();
        var (point, into) = mouth?.Wall ?? default;
        if (walks is not null)
        {
            // Behind its lookouts the way is that of the cave, which opens its own rock: the land over the gate's floor stays.
            float last = MathF.Max(Vector2.Dot(point - Center, into), walks.Back) + 2 * Skin;
            foreach (var row in outline.Distinct().ToArray())
                for (int t = 0; t < Turns; t++)
                    if (Vector2.Dot(Toward(t), into) is > 0.05f and var inwards) row[t] = MathF.Min(row[t], last / inwards);
        }
        const float front = Face + 8;
        if (mouth is not null)
        {
            // In front of the rock a gate stands on open ground, which stays: the hole ends there, and goes that far whatever wall or grate stands behind it.
            var outward = -into;
            float ahead = front - Vector2.Dot(Center - (point - outward * Sunk), outward);
            var across = new Vector2(-outward.Y, outward.X);
            foreach (var row in outline.Distinct().ToArray())
            {
                // No wider at any height than the building is there, or a dark slot is left between its towers and the mountain.
                float left = 0, right = 0;
                for (int t = 0; t < Turns; t++)
                {
                    float aside = Vector2.Dot(Toward(t) * row[t], across);
                    (left, right) = (MathF.Max(left, -aside), MathF.Max(right, aside));
                }
                for (int t = 0; t < Turns; t++)
                    if (Vector2.Dot(Toward(t), outward) is > 0.05f and var facing)
                    {
                        float aside = Vector2.Dot(Toward(t), across), side = (aside < 0 ? left : right) + Skin;
                        row[t] = MathF.Min(MathF.Min(Edge(t).Length(), side / MathF.Max(MathF.Abs(aside), 0.001f)), MathF.Max(ahead, 12) / facing + Skin);
                    }
            }
        }
        var soil = CaveView.SoilAt(Center);
        bool portal = gate && mouth is not null;
        Mesh hole = new(), rock = new(), ground = new();
        for (int l = -1; l < outline.Length; l++)
            for (int t = 0; t < Turns; t++)
            {
                int u = (t + 1) % Turns;
                var (low, high) = (outline[Math.Max(l, 0)], outline[Math.Min(l + 1, outline.Length - 1)]);
                float y0 = l < 0 ? below : (l + 0.5f) * Layer, y1 = l + 1 >= outline.Length ? Top - Floor : (l + 1.5f) * Layer;
                float upper = portal ? MathF.Min(y1, Top - Floor) : y1;
                if (upper <= y0) continue;
                float slice = (upper - y0) / (y1 - y0);
                var inward = -(Toward(t) + Toward(u)) / 2;
                var n = Vector3.Normalize(new(inward.X, 0, inward.Y));
                Mesh.Vertex a = V(t, low[t], y0), b = V(u, low[u], y0);
                Mesh.Vertex c = V(u, float.Lerp(low[u], high[u], slice), upper), d = V(t, float.Lerp(low[t], high[t], slice), upper);
                hole.Quad(a, b, c, d);
                rock.Quad(a, b, c, d);
                if (l < 0) hole.Triangle(Flat(a, 1), Flat(b, 1), new(new(0, below, 0), Vector3.UnitY, Vector3.UnitX, default));
                if (portal ? upper == Top - Floor : l == outline.Length - 1)
                    hole.Triangle(Flat(c, -1), Flat(d, -1), new(new(0, upper, 0), -Vector3.UnitY, Vector3.UnitX, default));

                Mesh.Vertex V(int turn, float reach, float y)
                {
                    var p = Toward(turn) * MathF.Max(reach - Skin, 2);
                    // Laid out as the terrain lays its cliffs, so the grain goes on from one to the other.
                    float across = MathF.Abs(n.X) >= MathF.Abs(n.Z) ? Center.Y + p.Y : Center.X + p.X;
                    return new(new(p.X, y, p.Y), n, Vector3.Normalize(new(-n.Z, 0, n.X)), new Vector2(across, -(Floor + y)) * tiling);
                }
            }
        static Mesh.Vertex Flat(Mesh.Vertex v, float up) => v with { Normal = new(0, up, 0) };

        // Only under the mountain: over the slope there is nothing to line, and a tunnel that starts here stays open.
        float tip = mouth is null ? 0 : front - Sunk;
        rock = rock.Clip(p =>
        {
            var radial = Vector2.Normalize(new(p.X, p.Z));
            var beyond = radial * 9;
            float under = MathF.Min(Ground(land, p.X + Center.X, p.Z + Center.Y) - Floor - p.Y, p.Y + 6);
            Vector3 here = new(p.X + Center.X, p.Y + Floor, p.Z + Center.Y);
            Vector3 outside = here + new Vector3(beyond.X, 0, beyond.Y);
            if (!gate || mouth is null) return MathF.Min(under, -CaveView.Room(outside));

            // The terrain mask and lining are separate meshes. Let the side lining overlap the drawn ground
            // and the cavity wall, including where the two surfaces cross between samples.
            float shoulder = Smooth((Vector2.Dot(radial, into) + 0.65f) / 0.3f);
            if (shoulder > 0)
            {
                // Beside a walk the taller overlap is visible as a pale strip above the shoulder.
                float bank = VisibleHeight(here.X, here.Z);
                if (walks is null) bank = MathF.Max(bank, VisibleHeight(outside.X, outside.Z));
                float overlap = MathF.Min(bank + (walks is null ? RoofCell : 1) - here.Y, p.Y + 6);
                under = float.Lerp(under, MathF.Max(under, overlap), shoulder);
            }
            float clear = OpenSpace(mouth);
            foreach (var tunnel in tunnels) clear = MathF.Min(clear, OpenSpace(tunnel));
            if (walks is not null)
            {
                var local = new Vector2(p.X, p.Z);
                float limit = walks.At(Vector2.Dot(local, new(-into.Y, into.X)), Vector2.Dot(local, into));
                under = MathF.Min(under, MathF.Min(limit, MathF.Min(VisibleHeight(here.X, here.Z), VisibleHeight(outside.X, outside.Z)) + 1) - here.Y);
            }
            return MathF.Min(under, clear);

            float OpenSpace(ICavity cavity) => 4 - MathF.Min(cavity.Field(here), cavity.Field(outside));
        });
        if (mouth is not null)
        {
            // The ground beside the steps, outside: the hole took what was drawn there.
            Vector2 at = point - Center, outward = -into, side = new(-outward.Y, outward.X);
            Mesh.Vertex Ground(float along, float aside)
            {
                var p = at + outward * along + side * aside;
                // On a slope it goes down with the land, just under what is drawn of it.
                float y = MathF.Min(0, Fused.Ground(land, p.X + Center.X, p.Y + Center.Y) - Floor) - 1.5f;
                return new(new(p.X, y, p.Y), Vector3.UnitY, Vector3.UnitX, (Center + p) * soil.Tiling);
            }
            float half = Hull.Max(p => MathF.Abs(Vector2.Dot(p - Center - at, side))), run = tip / MathF.Ceiling(tip / 20), wide = half / 4;
            for (float along = 0; along < tip + 24; along += run)
                for (float aside = -half - wide; aside < half + wide - 1; aside += wide)
                {
                    Mesh.Vertex a = Ground(along, aside), b = Ground(along + run, aside), c = Ground(along + run, aside + wide), d = Ground(along, aside + wide);
                    ground.Quad(a, b, c, d);
                    ground.Quad(d, c, b, a);
                }
        }
        else
            // The hole takes the ground too: without a floor under it the sky shows through while it is being built.
            for (int t = 0; t < Turns; t++)
            {
                Mesh.Vertex middle = Under(default), a = Under(Wall(t)), b = Under(Wall(t + 1)); // no further than the walls: outside it would lie on the ground
                ground.Triangle(middle, a, b);
                ground.Triangle(middle, b, a);
            }
        Vector2 Wall(int turn) => Toward(turn % Turns) * outline[0][turn % Turns];
        Vector2 Edge(int turn)
        {
            var d = Toward(turn % Turns);
            float reach = 0;
            while (reach < 2000 && InPlan(Center.X + d.X * (reach + 2), Center.Y + d.Y * (reach + 2), 2)) reach += 2;
            return d * reach;
        }
        Mesh.Vertex Under(Vector2 p) => new(new(p.X, -1.5f, p.Y), Vector3.UnitY, Vector3.UnitX, (Center + p) * soil.Tiling);
        var place = Matrix4x4.CreateTranslation(new(Center.X, Floor, Center.Y));
        var volume = new InteriorVolume("excavation/" + Prefix + Id, Hull, Floor + below, Top) { MaskMeshes = [CaveView.Store(hole, "")], Node = place };
        var parts = new List<(string Key, ModMesh[] Meshes, Vector3 Tint)>();
        if (!rock.Empty)
            parts.Add(($"fused-{Id}-{parts.Count}", [new(CaveView.Store(rock, material, suffix), place)], tint));
        parts.Add(($"fused-{Id}-{parts.Count}", [new(CaveView.Store(ground, soil.Material, suffix), place)], soil.Tint));
        if (!crown.Empty)
            parts.Add(($"fused-{Id}-{parts.Count}", [new(CaveView.Store(crown, material, suffix), place)], tint));
        return new(volume, [.. parts]);
    }

    /// The ground with the land around the building as it was made. What is drawn may still show how it was before: a loaded game gets it a moment later.
    static float Ground(TerrainPatch? land, float x, float z)
    {
        if (land is null) return CaveView.Height(x, z);
        var (column, row) = WorldLayout.ToSample(x, z);
        int c = (int)Math.Floor(column), r = (int)Math.Floor(row);
        float u = (float)(column - c), v = (float)(row - r);
        return float.Lerp(float.Lerp(At(c, r), At(c + 1, r), u), float.Lerp(At(c, r + 1), At(c + 1, r + 1), u), v);

        float At(int c, int r)
        {
            if (land.TryGet(c, r, out var raw)) return WorldLayout.RawToHeight(raw);
            var (sx, sz) = WorldLayout.FromSample(c, r);
            return CaveView.Height((float)sx, (float)sz);
        }
    }

    sealed record Drawn(InteriorVolume Hole, (string Key, ModMesh[] Meshes, Vector3 Tint)[] Parts);

    /// The rock around each, every frame.
    internal static void Draw(ModContext c)
    {
        var standing = _standing;
        for (int s = 0; s < standing.Length; s++)
            if (Holes.TryGetValue(standing[s].Id, out var made) && made.Drawn is { IsCompletedSuccessfully: true, Result.Parts: var parts })
                for (int i = 0; i < parts.Length; i++) c.Meshes.Draw(parts[i].Key, parts[i].Meshes, parts[i].Tint);
    }

    #endregion
}

public sealed partial class DigWork
{
    /// The cave or dig whose mouth a gate there closes.
    ICavity? MouthOf(Vector2[] hull) => Fused.MouthOf(hull, Caves, _digs.Where(d => d.Below is null).Select(d => d.Tunnel).OfType<Tunnel>());

    /// Sets a new building into the mountainside it was placed on.
    bool Fuse(World world, Meitou.Simulation.Construction.BuildSite b)
    {
        var mouth = Halls.BuildData(b.Record) is { IsWallGate: true } && Halls.Measure(b.Record) is { } frame ? MouthOf(frame.Place(b.Position, b.Rotation)) : null;
        if (mouth is Cave { IsTown: true }) return false;
        if (mouth is null && !GivesWay(world, b)) return false;
        if (world.Terrain.Patches.Count >= WorldTerrain.MaxPatches || Fused.For(world, b, mouth, terrain.ReadSamples, terrain.BaseHeightAt) is not { } cut) return false;
        QueueCut(world, cut, cut.Id);
        Vector2[][] others = [.. world.Buildings.All.Where(o => o != b && !o.Stowed && o.Carried is null && Vector3.Distance(o.Position, b.Position) < 900)
            .Select(o => Halls.Measure(o.Record)?.Place(o.Position, o.Rotation)).OfType<Vector2[]>().Where(h => h.Length > 2)];
        // The land stays as it is by other buildings, over what was dug and at the caves. The dig it closes has the rock right up to its walls.
        var host = mouth is Tunnel dug ? _digs.Find(d => d.Plan == dug.Plan) : null;
        bool Busy(Vector2 p) => Array.Exists(others, h => Fused.InPlan(h, p, 45)) || _digs.Exists(d => d.Covers(p, d == host ? 6 : 36)) || !(Halls.BuildData(b.Record)?.IsWallGate ?? false) && Array.Exists(Caves, c => c.InPlan(p.X, p.Y));
        if (world.Terrain.Patches.Count + 1 < WorldTerrain.MaxPatches && Fused.Land(b, mouth, Caves, Busy, terrain.ReadSamples, terrain.BaseHeightAt) is var (land, front))
        {
            QueueCut(world, land, land.Id);
            _landed.Add((PatchId(land.Id), b.Id, front, world.Tick + 600));
        }
        Notice(world, b.Owner, $"The rock closed around {b.Name}");
        return true;
    }

    readonly HashSet<string> _old = []; // the buildings that were there before this world was loaded

    /// Only for a new building, and only where the game would have refused it: any other was placed on the land as it is.
    bool GivesWay(World world, Meitou.Simulation.Construction.BuildSite b)
    {
        // One not begun yet may have been saved in the moment between its placing and its cut.
        if (!settings.Slopes || _old.Contains(b.Id) && (b.Complete || b.Progress > 0)) return false;
        return Halls.BuildData(b.Record) is { IsWallGate: false } data && !Footing.Snaps(data) && Halls.SizeOf(b.Record) is { } size
            && Footing.Buried(data, b.Position, b.Rotation, size.Bounds, world.Walkability.TerrainHeight);
    }

    readonly List<(string Id, string Building, Vector2 Front, long Until)> _landed = []; // the land being changed around buildings

    /// The game keeps those who stand still where they were: they go with the ground, and out of the way of the rock.
    void Settle(World world)
    {
        foreach (var (id, building, front, _) in _landed)
        {
            if (world.Terrain.Patches.Find(id) is not { } land || world.Buildings.Find(building) is not { } b || Halls.Measure(b.Record)?.Place(b.Position, b.Rotation) is not { } hull) continue;
            for (int s = 0; s < world.Characters.HighWater; s++)
            {
                ref var n = ref world.Characters.Next[s];
                if (!n.Alive) continue;
                var (c, r) = WorldLayout.ToSample(n.Position.X, n.Position.Z);
                float ground = world.Walkability.TerrainHeight(n.Position.X, n.Position.Z);
                if (!land.TryGet((int)Math.Round(c), (int)Math.Round(r), out _) || Fused.InPlan(hull, new(n.Position.X, n.Position.Z), 6)) continue;
                if (n.Position.Y - ground is > 6 and < 120) n.Position = n.Position with { Y = ground };
                else if (n.Position.Y - ground is < -6 and > -400) n.Position = new(front.X, world.Walkability.TerrainHeight(front.X, front.Y), front.Y);
            }
        }
        _landed.RemoveAll(l => world.Tick > l.Until); // the ground people walk on follows the terrain a moment later
    }

    /// The mountain takes back the place of a building that is gone, once nobody stands in it.
    void Unfuse(World world)
    {
        string fusedPrefix = PatchId(Fused.Prefix), wayPrefix = PatchId(Fused.WayPrefix);
        foreach (var patch in world.Terrain.Patches.All)
        {
            string? prefix = patch.Id.StartsWith(fusedPrefix, StringComparison.Ordinal) ? fusedPrefix
                : patch.Id.StartsWith(wayPrefix, StringComparison.Ordinal) ? wayPrefix : null;
            // Up to 2.1.2 the rock also closed around ruins bought in a town: those get their land back.
            if (prefix is null || world.Buildings.Find(patch.Id[prefix.Length..]) is { LevelPlacement: null }) continue;
            var people = world.Characters;
            bool stands = false;
            for (int s = 0; s < people.HighWater && !stands; s++)
                stands = people.Next[s].Alive && people.Next[s].Position is var p && WorldLayout.ToSample(p.X, p.Z) is var (c, r)
                    && patch.TryGet((int)Math.Round(c), (int)Math.Round(r), out _);
            if (!stands) _cuts.Add(new RemoveTerrainPatch(patch.Id) { Tick = world.Tick + 1 });
        }
    }
}
