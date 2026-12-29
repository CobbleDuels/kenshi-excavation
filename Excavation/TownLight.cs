using System.Numerics;
using Meitou.Modding;

namespace Excavation;

/// Tells underground.glsl where the chambers near the camera are, so the day's light stays out of them.
static class TownLight
{
    const int Places = 7;
    const float Near = 3200;
    sealed record Room(Vector2 At, float Reach, float Top);
    static readonly Dictionary<string, Room[]> Known = new(StringComparer.Ordinal);
    static float? _level;
    static readonly string[] X = Names("x"), Z = Names("z"), Radius = Names("r"), Top = Names("t");
    static readonly int[] Shown = new int[Places];
    static string? _shown;

    public static void Reset() { Known.Clear(); _shown = null; }

    public static void Hide(ModContext c)
    {
        if (c.Lighting is { Enabled: true } light) light.Enabled = false;
        _shown = null;
    }

    static float Away(Cave town, Vector2 eye) => MathF.Min(Vector2.Distance(eye, town.Mouth), town.Colossal is { } hall ? MathF.Max(0, -hall.Outline(eye)) : float.MaxValue);

    public static void Frame(ModContext c, IReadOnlyList<Cave> caves, Vector3 camera)
    {
        if (c.Lighting is not { } light) return;
        var eye = new Vector2(camera.X, camera.Z);
        Cave? town = null;
        float best = Near;
        foreach (var cave in caves)
            if (cave.IndoorTown && Away(cave, eye) is var d && d < best) (town, best) = (cave, d);
        if (town is null)
        {
            Hide(c);
            return;
        }

        if (!Known.TryGetValue(town.Id, out var rooms)) Known[town.Id] = rooms = Measure(town);
        Span<int> near = stackalloc int[Places];
        near.Fill(-1);
        for (int i = 0; i < Math.Min(Places, rooms.Length); i++)
        {
            near[i] = i;
            if (rooms.Length <= Places) continue;
            best = float.PositiveInfinity;
            for (int j = 0; j < rooms.Length; j++)
            {
                float distance = Vector2.DistanceSquared(eye, rooms[j].At);
                if (distance >= best || near[..i].Contains(j)) continue;
                (near[i], best) = (j, distance);
            }
        }
        if (town.Id != _shown || !near.SequenceEqual(Shown))
        {
            _shown = town.Id;
            near.CopyTo(Shown);
            _level ??= light.Get("level") ?? 0.55f;
            // Wet and dark ground gives little of the light back.
            light.Set("level", _level.Value * (1 + 1.6f * CaveView.MoodOf(town).Wet) * (town.Colossal is null ? 1 : 2.5f));
            light.Set("mouthX", town.Mouth.X);
            light.Set("mouthZ", town.Mouth.Y);
            for (int i = 0; i < Places; i++)
            {
                var r = near[i] >= 0 ? rooms[near[i]] : null;
                light.Set(X[i], r?.At.X ?? 0);
                light.Set(Z[i], r?.At.Y ?? 0);
                light.Set(Radius[i], r?.Reach ?? 0);
                light.Set(Top[i], r?.Top ?? 0);
            }
        }
        if (!light.Enabled) light.Enabled = true;
    }

    static string[] Names(string prefix) => [.. Enumerable.Range(0, Places).Select(i => prefix + i)];

    /// As wide as the hill above allows, which takes in the tunnels between the chambers and never the ground on top.
    static Room[] Measure(Cave town)
    {
        var centers = town.Rooms;
        var radii = town.Radii;
        if (town.Colossal is not { } hall) return Around();
        // The hall has circles of its own; two more follow the tunnel that leads to it.
        Vector2 from = town.Mouth + town.Forward * (town.Setback + 60), way = hall.Door - from;
        centers = [.. new[] { 0.45f, 0.82f }.Select(t => from + way * t).Select(p => new Vector3(p.X, town.FloorAt(p.X, p.Y), p.Y))];
        radii = [40, 40];
        return [.. hall.Shade().Select(l => new Room(l.At, l.Reach, l.Top)), .. Around()];

        Room[] Around() => [.. centers.Select((p, i) =>
        {
            float ceiling = town.Ceiling(p.X, p.Z) + 8, reach = radii[i] + 40, top = ceiling;
            for (float r = radii[i] + 40; r <= radii[i] + 340; r += 30)
            {
                float ground = Lowest(p, r);
                if (r > radii[i] + 40 && ground - 6 < ceiling) break;
                (reach, top) = (r, MathF.Max(ceiling, ground - 6));
            }
            return new Room(new(p.X, p.Z), reach, top);
        })];
    }

    static float Lowest(Vector3 p, float reach)
    {
        float low = CaveView.Height(p.X, p.Z);
        for (float r = 30; r <= reach; r += 30)
            for (int k = 0; k < 24; k++)
            {
                var (sin, cos) = MathF.SinCos(k * MathF.Tau / 24);
                low = MathF.Min(low, CaveView.Height(p.X + cos * r, p.Z + sin * r));
            }
        return low;
    }
}
