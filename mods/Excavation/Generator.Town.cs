using System.Numerics;
using Meitou.Data.World;

namespace Excavation;

public sealed partial class Generator
{
    const int TownAttempts = 4, TownSegments = 89;
    internal const int TownWorkPerTick = 24;
    const float TownFall = 0.45f, LevelGap = 16, Rock = 22, Overhang = 22;
    IEnumerator<int>? _townLayout;
    Cave? _finishedTown;
    internal Func<Vector2, TownRegion>? Region { get; init; }
    TownRegion? _townRegion;

    internal static int TownChambers(int seed)
    {
        var draw = new Random(unchecked(seed * 761 + 37));
        int size = draw.Next(100);
        return size < 62 ? draw.Next(2, 4) : size < 92 ? draw.Next(4, 7) : 7;
    }

    // Each step works on one row of terrain or one short stretch of passage.
    // The fixed allowance keeps search independent of the machine and the server load.
    bool AdvanceTown(string id, out Cave? cave)
    {
        cave = null;
        int work = TownWorkPerTick;
        while (work > 0)
        {
            if (_townLayout is null)
            {
                int wanted = TownChambers(seed);
                int tier = _tried / TownAttempts;
                int size = wanted == 7 && tier > 0 ? tier == 1 ? 5 : 3 : tier > 0 ? 3 : wanted;
                if (tier > (wanted == 7 ? 2 : wanted >= 4 ? 1 : 0)) return true;
                int attempt = _tried++ % TownAttempts;
                _townLayout = TownLayout(id, size == 3 && attempt >= 2 ? 2 : size, attempt).GetEnumerator();
            }
            if (_townLayout.MoveNext())
            {
                work -= _townLayout.Current;
                continue;
            }
            work--;
            _townLayout.Dispose();
            _townLayout = null;
            if (_finishedTown is null) continue;
            cave = _finishedTown;
            _finishedTown = null;
            return true;
        }
        return false;
    }

    IEnumerable<int> TownLayout(string id, int wanted, int attempt)
    {
        if (attempt == 0 && ColossalHall.Chosen(seed))
        {
            foreach (int work in ColossalLayout(id)) yield return work;
            _tried = TownAttempts * 3; // a hall or nothing: most places are too low for one
            yield break;
        }
        _segments.Clear();
        var side = new Vector2(-_forward.Y, _forward.X);
        var axis = Vector2.Normalize(_forward + side * Between(-0.13f, 0.13f));
        side = new(-axis.Y, axis.X);
        float width = Between(39, 46);
        if (_depth < MinFloor || !Covered(_inside, _depth, width, HoleHeight)) yield break;
        Hole(width);
        int mouthPieces = _segments.Count;

        float relief = height(_inside.X, _inside.Y);
        float squareHeight = wanted <= 3 ? 91 : TownPlan.SquareHeight;
        float crown = 1.55f * squareHeight + Rock + 27;
        float search = wanted <= 3 ? 485 : wanted == 7 ? 740 : 620;
        float run = Math.Clamp((_depth - relief + crown) / 0.4f + 90, 235, search) + attempt * 55;
        var rooms = new List<Segment>(7);
        var centers = new List<Vector2>(7);
        var entries = new List<Vector2>(7);
        var exits = new List<Vector2>(7);
        int spine = Math.Min(wanted, 4);
        float hand = (seed & 1) == 0 ? -1 : 1;

        for (int i = 0; i < wanted; i++)
        {
            bool branch = i >= 4;
            int parent = i switch { 4 => 1, 5 => 2, 6 => 3, _ => i - 1 };
            var center = i switch
            {
                0 => _inside + axis * (run + TownPlan.SquareWidth),
                1 => centers[0] + axis * Between(590, 625) + side * Between(-55, 55),
                2 => centers[1] + axis * Between(470, 500) + side * Between(-60, 60),
                3 => centers[2] + axis * Between(410, 440) + side * Between(-48, 48),
                6 => centers[3] + axis * Between(375, 405) + side * (hand * Between(55, 90)),
                _ => centers[parent] + axis * Between(-38, 38) + side * (hand * Between(468, 498)),
            };
            var form = TownPlan.Form(i, center, axis, seed);
            if (i == 0) form = form with { HeightA = squareHeight, HeightB = squareHeight };
            var room = form with { FloorA = _depth, FloorB = _depth };
            float reach = RoomReach(room);
            if (rooms.Any(other => Separation(room, other) < reach + RoomReach(other) + 32))
            {
                if (branch) break;
                yield break;
            }
            // The roof is checked against the real terrain grid. Every chamber can use its own level.
            float level = _depth - LevelGap * i;
            var lo = Vector2.Min(room.A, room.B) - new Vector2(reach);
            var hi = Vector2.Max(room.A, room.B) + new Vector2(reach);
            float step = WorldLayout.SampleSpacing;
            for (float z = MathF.Floor(lo.Y / step) * step; z <= hi.Y + step && level >= MinFloor; z += step)
            {
                for (float x = MathF.Floor(lo.X / step) * step; x <= hi.X + step; x += step)
                {
                    float roof = Roof(room, new(x, z), Overhang);
                    if (roof > 0) level = MathF.Min(level, height(x, z) - roof - Rock);
                }
                yield return 1;
            }
            if (level < MinFloor + 1)
            {
                if (branch) break;
                yield break;
            }
            level = WorldLayout.RawToHeight(WorldLayout.HeightToRaw(level - 1));
            rooms.Add(room with { FloorA = level, FloorB = level });
            centers.Add(center);
            // Leave the street through its ends, clear of the buildings on either bank.
            entries.Add(center - axis * (room.WidthA - 25));
            exits.Add(center + axis * (room.WidthA - 25));
        }

        float Level(int index) => index < 0 ? _depth : rooms[index].FloorA;

        // Lower an isolated high chamber when its neighbors cannot reach it.
        for (int pass = 0; pass < 5; pass++)
            for (int to = 1; to < spine; to++)
            {
                int from = to - 1;
                float reach = (Vector2.Distance(exits[from], entries[to]) - 88) * TownFall - 2;
                if (Level(from) > Level(to) + reach) Lower(from, Level(to) + reach);
                if (Level(to) > Level(from) + reach) Lower(to, Level(from) + reach);
            }
        float lastLevel = float.PositiveInfinity;
        foreach (int i in Enumerable.Range(0, rooms.Count).OrderByDescending(Level))
        {
            if (Level(i) > lastLevel - LevelGap) Lower(i, lastLevel - LevelGap);
            lastLevel = Level(i);
        }
        if (rooms.Take(spine).Any(t => t.FloorA < MinFloor)) yield break;

        // The main route is always a tree. The side rooms leave from the bank without buildings.
        var accepted = new bool[rooms.Count];
        Array.Fill(accepted, true, 0, spine);
        var ranges = new List<(int From, int To, int Start, int End)>();
        for (int to = 0; to < spine; to++)
        {
            int from = to - 1, start = _segments.Count;
            var a = from < 0 ? _inside : exits[from];
            if (Passage(a, entries[to], Level(from), Level(to), from, to, width) is not { } path) yield break;
            foreach (var part in path)
            {
                if (!Roofed(part)) yield break;
                yield return 1;
            }
            _segments.AddRange(path);
            ranges.Add((from, to, start, _segments.Count));
        }

        for (int i = 4; i < rooms.Count; i++)
        {
            if (Level(i) < MinFloor) continue;
            int parent = i - 3;
            var bank = side * hand;
            var a = i == 6 ? exits[3] : centers[parent] + bank * (rooms[parent].WidthA - 25);
            var b = i == 6 ? entries[i] : centers[i] - bank * (rooms[i].WidthA - 10);
            var path = Passage(a, b, Level(parent), Level(i), parent, i, 44);
            if (path is null || _segments.Count + path.Count + rooms.Count > TownSegments) continue;
            bool safe = true;
            foreach (var part in path)
            {
                if (!Roofed(part)) { safe = false; break; }
                yield return 1;
            }
            if (!safe) continue;
            ranges.Add((parent, i, _segments.Count, _segments.Count + path.Count));
            _segments.AddRange(path);
            accepted[i] = true;
        }

        for (int i = 4, loops = 0; i + 1 < rooms.Count && loops < 2; i++)
        {
            if (!accepted[i] || !accepted[i + 1]) continue;
            if (Passage(exits[i], entries[i + 1], Level(i), Level(i + 1), i, i + 1, width) is not { } path
                || _segments.Count + path.Count + rooms.Count > TownSegments) continue;
            bool safe = true;
            foreach (var part in path)
            {
                if (!Roofed(part)) { safe = false; break; }
                yield return 1;
            }
            if (!safe) continue;
            ranges.Add((i, i + 1, _segments.Count, _segments.Count + path.Count));
            _segments.AddRange(path);
            loops++;
        }

        if (wanted == 7 && (rooms.Count < 7 || accepted.Any(ok => !ok))) yield break;
        for (int i = 0; i < rooms.Count; i++)
            if (accepted[i]) _segments.Add(rooms[i]);
        if (_segments.Count > TownSegments) yield break;
        var cave = new Cave(id, seed, [.. _segments], _mouth, _forward, _setback) { Kind = CaveKind.Town, IndoorTown = true };
        if (Halls.TownAssets is not { } assets) yield break;
        while (!assets.IsCompleted)
            yield return TownWorkPerTick;
        if (!assets.IsCompletedSuccessfully) yield break;
        _townRegion ??= Region?.Invoke(_mouth) ?? TownRegion.Default;
        foreach (int work in TownPlan.FitRegional(cave, _townRegion, TownChambers(seed)))
            yield return work;
        if (cave.Town is null) yield break;
        foreach (int row in cave.PrepareTownTrench())
            yield return 2;
        _finishedTown = cave;

        void Lower(int i, float floor)
        {
            floor = MathF.Floor(floor);
            rooms[i] = rooms[i] with { FloorA = floor, FloorB = floor };
        }

        List<Segment>? Passage(Vector2 a, Vector2 b, float fa, float fb, int from, int to, float first)
        {
            var delta = b - a;
            float length = delta.Length();
            float before = from >= 0 ? 44 : 16, after = 44;
            float slopeLength = length - before - after;
            if (slopeLength <= 0 || MathF.Abs(fb - fa) > slopeLength * TownFall) return null;
            Vector2 across = new(-delta.Y / length, delta.X / length);
            float bend = Between(12, MathF.Min(40, length * 0.19f)) * (_r.Next(2) == 0 ? -1 : 1);
            int steps = Math.Max(3, (int)MathF.Ceiling(length / 48));
            var path = new List<Segment>(steps);
            var p = a;
            float y = fa, w = from == -1 ? first : 44, h = from == -1 ? HoleHeight : 39;
            for (int j = 1; j <= steps; j++)
            {
                float t = j / (float)steps;
                var q = j == steps ? b : Vector2.Lerp(a, b, t) + across * (MathF.Sin(t * MathF.Tau) * bend);
                float u = Math.Clamp((t * length - before) / slopeLength, 0, 1);
                float next = float.Lerp(fa, fb, u), wide = j == steps ? 44 : Between(39, 49), tall = j == steps ? 39 : Between(33, 43);
                var part = new Segment(p, q, y, next, w, wide, h, tall);
                for (int room = 0; room < (from >= 4 || to >= 4 ? rooms.Count : spine); room++)
                    if (room != from && room != to && Separation(part, rooms[room]) < RoomReach(rooms[room]) + 45) return null;
                foreach (var range in ranges)
                {
                    bool shares = (from >= 0 && (range.From == from || range.To == from)) || range.From == to || range.To == to;
                    for (int k = range.Start; k < range.End; k++)
                    {
                        var other = _segments[k];
                        if (shares && ((from != -1 && NearEnd(a, other)) || NearEnd(b, other))) continue;
                        if (Separation(part, other) < 99) return null;
                    }
                }
                if (from != -1)
                    for (int k = 0; k < mouthPieces; k++)
                        if (Separation(part, _segments[k]) < 100) return null;
                path.Add(part);
                (p, y, w, h) = (q, next, wide, tall);
            }
            return path;

            static bool NearEnd(Vector2 p, Segment s) => Distance(s, p) < 180;
        }

        bool Roofed(Segment piece)
        {
            float step = WorldLayout.SampleSpacing;
            const float reach = 94;
            var min = Vector2.Min(piece.A, piece.B) - new Vector2(reach);
            var max = Vector2.Max(piece.A, piece.B) + new Vector2(reach);
            for (float z = MathF.Floor(min.Y / step) * step; z <= max.Y + step; z += step)
                for (float x = MathF.Floor(min.X / step) * step; x <= max.X + step; x += step)
                {
                    var p = new Vector2(x, z);
                    float roof = Roof(piece, p, 15);
                    if (roof > 0 && height(x, z) < MathF.Max(piece.FloorA, piece.FloorB) + roof + Rock) return false;
                }
            return true;
        }
    }

    static float RoomReach(Segment room) => MathF.Max(room.WidthA, room.WidthB) * 1.35f + 34;

    static float Roof(Segment t, Vector2 p, float padding)
    {
        float tall = MathF.Max(t.HeightA, t.HeightB), wide = MathF.Max(t.WidthA, t.WidthB);
        float d = 0.835f * MathF.Max(0, Distance(t, p) - padding) / wide;
        float cap = 1 + 16 / tall;
        return d >= cap ? 0 : tall * (0.55f + MathF.Sqrt(cap * cap - d * d));
    }

    internal static float Separation(Segment a, Segment b)
    {
        Vector2 u = a.B - a.A, v = b.B - b.A, w = b.A - a.A;
        float cross = Cross(u, v);
        if (MathF.Abs(cross) > 0.001f)
        {
            float t = Cross(w, v) / cross, s = Cross(w, u) / cross;
            if (t >= 0 && t <= 1 && s >= 0 && s <= 1) return 0;
        }
        return MathF.Min(MathF.Min(Distance(a, b.A), Distance(a, b.B)), MathF.Min(Distance(b, a.A), Distance(b, a.B)));

        static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
    }
}
