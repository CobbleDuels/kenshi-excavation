using System.Numerics;
using Meitou.Data.World;

namespace Excavation;

public sealed partial class Generator
{
    // The hall is measured on a few samples of the terrain first, and on all of them once it fits.
    const float HallMargin = 14, LowPart = 150, WalkableSlope = 0.839f;

    /// A town in a single colossal hall: a crooked hole, a tunnel that gets low and tight, and a ledge high on the wall of the hall.
    IEnumerable<int> ColossalLayout(string id)
    {
        float width = Between(39, 46);
        if (_depth < MinFloor || !Covered(_inside, _depth, width, HoleHeight)) yield break;
        foreach (float run in new[] { 620f, 860f, 1100f })
            foreach (float turn in new[] { 0f, 0.4f, -0.4f, 0.8f, -0.8f })
            {
                _segments.Clear();
                Hole(width);
                var (sin, cos) = MathF.SinCos(turn);
                var axis = new Vector2(_forward.X * cos - _forward.Y * sin, _forward.X * sin + _forward.Y * cos);
                var center = _inside + axis * (run + ColossalHall.HalfLength);
                // No higher than the ledge can be reached from the hole, and lower where the land asks for it.
                float level = _depth - ColossalHall.LedgeHeight - 40;
                foreach (float step in new[] { 108f, WorldLayout.SampleSpacing })
                {
                    if (level < MinFloor + 6) break;
                    foreach (int row in HallLevel(center, axis, step, level, fresh => level = fresh)) yield return row;
                }
                if (level < MinFloor + 6) continue;
                level = MathF.Floor(level);
                int holes = _segments.Count;
                var probe = new ColossalHall(ColossalHall.Mark(center, axis, level, 0), seed);
                if (Descent(probe, level + ColossalHall.LedgeHeight, width) is not { } tunnel) continue;
                bool safe = true;
                foreach (var part in tunnel)
                {
                    // Past the door the hall itself has been measured.
                    if (probe.Outline(part.B) < -120 && !UnderRock(part)) { safe = false; break; }
                    yield return 2;
                }
                if (!safe) continue;

                _segments.AddRange(tunnel);
                int outer = _segments.Count;
                var way = probe.Way();
                var shelves = probe.Shelves();
                _segments.AddRange(way);
                _segments.AddRange(probe.Streets(shelves, way[^1].B));
                _segments.AddRange(shelves);
                _segments.Add(ColossalHall.Mark(center, axis, level, outer));
                yield return TownWorkPerTick;
                var cave = new Cave(id, seed, [.. _segments], _mouth, _forward, _setback) { Kind = CaveKind.Town, IndoorTown = true };
                yield return TownWorkPerTick;
                while (Halls.TownAssets is not { IsCompleted: true }) yield return TownWorkPerTick;
                if (Halls.TownAssets is not { IsCompletedSuccessfully: true } || (cave.Town = TownPlan.Fit(cave)) is not { } town) continue;
                yield return TownWorkPerTick;
                foreach (var lot in town.Lots)
                {
                    foreach (bool free in TownPlan.LotRows(cave, lot))
                    {
                        if (!free) { safe = false; break; }
                        yield return 4;
                    }
                    if (!safe) break;
                }
                if (!safe) continue;
                foreach (int row in cave.PrepareTownTrench()) yield return 6;
                _finishedTown = cave;
                yield break;
            }
    }

    /// Lowers the level of the hall until its vault, and the dark around it, stay under the ground everywhere.
    IEnumerable<int> HallLevel(Vector2 center, Vector2 axis, float step, float level, Action<float> set)
    {
        var shade = ColossalHall.Shade(center, axis, 0);
        var reach = new Vector2(1000 + shade[0].Reach);
        Vector2 a = center - axis * ColossalHall.Spine, b = center + axis * ColossalHall.Spine;
        var lo = Vector2.Min(a, b) - reach;
        var hi = Vector2.Max(a, b) + reach;
        int work = 0, above = 0, walked = 0;
        for (float z = MathF.Floor(lo.Y / step) * step; z <= hi.Y; z += step)
            for (float x = MathF.Floor(lo.X / step) * step; x <= hi.X; x += step)
            {
                var p = new Vector2(x, z);
                float needed = 0;
                foreach (var c in shade)
                    if (Vector2.DistanceSquared(p, c.At) < (c.Reach + step) * (c.Reach + step)) needed = MathF.Max(needed, c.Top);
                if (needed == 0) continue;
                level = MathF.Min(level, height(x, z) - needed - HallMargin);
                if (level < MinFloor + 6) { set(level); yield break; }
                if (step > 50 && work % 2 == 0 && Distance(new(a, b, 0, 0, 0, 0, 0, 0), p) < ColossalHall.HalfWidth)
                {
                    const float s = WorldLayout.SampleSpacing;
                    above++;
                    if (new Vector2(height(x + s, z) - height(x, z), height(x, z + s) - height(x, z)).Length() < s * WalkableSlope) walked++;
                }
                if (++work % 24 == 0) yield return step > 50 ? 3 : 2;
            }
        if (walked > above * ColossalHall.WalkedAbove) level = 0;
        set(level);
    }

    /// From the hole to the ledge: winding, then low and tight for its last stretch, which is level with the ledge.
    List<Segment>? Descent(ColossalHall hall, float ledge, float width)
    {
        Vector2 a = _inside, b = Vector2.Lerp(hall.Door, hall.Ledge, 0.5f);
        var delta = b - a;
        float length = delta.Length(), slope = length - 20 - LowPart - 40;
        if (slope < 100 || MathF.Abs(ledge - _depth) > slope * TownFall) return null;
        Vector2 across = new(-delta.Y / length, delta.X / length);
        float bend = Between(38, 62) * (_r.Next(2) == 0 ? -1 : 1);
        int steps = (int)MathF.Ceiling(length / 44);
        var path = new List<Segment>(steps);
        var from = new Tip(a, _depth, width, HoleHeight, 0);
        for (int i = 1; i <= steps; i++)
        {
            float t = i / (float)steps, left = length * (1 - t);
            bool low = left < LowPart + 40;
            var p = i == steps ? b : Vector2.Lerp(a, b, t) + across * (MathF.Sin(t * MathF.Tau * 1.5f) * bend * MathF.Min(1, left / 200));
            var to = new Tip(p, float.Lerp(_depth, ledge, Math.Clamp((t * length - 20) / slope, 0, 1)),
                low ? Between(32, 36) : Between(36, 48), low ? Between(29, 31) : Between(31, 42), 0);
            path.Add(Connect(from, to));
            from = to;
        }
        for (int i = 0; i < path.Count; i++)
            for (int k = 0; k < _segments.Count - 1; k++)
                if (i > 1 && Separation(path[i], _segments[k]) < 95) return null;
        return path;
    }

    bool UnderRock(Segment piece)
    {
        float step = WorldLayout.SampleSpacing;
        var min = Vector2.Min(piece.A, piece.B) - new Vector2(94);
        var max = Vector2.Max(piece.A, piece.B) + new Vector2(94);
        for (float z = MathF.Floor(min.Y / step) * step; z <= max.Y + step; z += step)
            for (float x = MathF.Floor(min.X / step) * step; x <= max.X + step; x += step)
                if (Roof(piece, new(x, z), 15) is > 0 and var roof && height(x, z) < MathF.Max(piece.FloorA, piece.FloorB) + roof + Rock) return false;
        return true;
    }
}
