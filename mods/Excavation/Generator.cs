using System.Numerics;
using Meitou.Data.World;

namespace Excavation;

/// Picks the layout of a cave by its kind: one entrance, rooms on branches and a dead end, going down curved corridors.
/// On a mountain wall the mouth opens in the wall; on open ground a ramp goes down until there is rock above.
/// Only accepts what has enough rock above it and does not touch a branch already placed.
public sealed class Generator(int seed, CaveKind kind, Func<float, float, float> height)
{
    const int Attempts = 400;
    const float CorridorStep = 30, Cover = 22, Wall = 44, MinFloor = 110, Ramp = 0.5f;

    readonly record struct Tip(Vector2 P, float Floor, float Width, float Height, float Heading);

    readonly Random _r = new(seed);
    readonly List<Segment> _segments = [];
    Vector2 _face, _forward, _mouth, _inside;
    float _floor, _depth, _setback;
    int _tried;

    /// "target" is the point aimed at, "outside" is where it is seen from. false when the mountain can't hold a cave there.
    internal bool Begin(Vector2 outside, Vector2 target)
    {
        var forward = Vector2.Normalize(target - outside);
        float HeightAhead(float along) => height(target.X + forward.X * along, target.Y + forward.Y * along);

        // The face of the mountain, and behind it the point where the ground is already level with the viewer.
        float floor = height(outside.X, outside.Y), face = -90, setback = 18, descends = 0;
        while (face < 150 && HeightAhead(face) < floor + 30) face += 3;
        bool wall = face < 150;
        if (wall && kind == CaveKind.Town)
        {
            // A hillside too gentle to hold a mouth has a hole in its ground instead.
            float back = 18;
            for (float r = 18; r <= 108; r += 6)
                if (HeightAhead(face - r) < HeightAhead(face - back)) back = r;
            (_face, _forward) = (target + forward * face, forward);
            wall = Covered(target + forward * (face + 60), MathF.Max(floor, HeightAhead(face - back)), 48, 48);
        }
        if (wall)
        {
            for (float r = 18; r <= 108; r += 6)
            {
                if (HeightAhead(face - r) < HeightAhead(face - setback)) setback = r;
                if (HeightAhead(face - r) <= floor + 0.5f) break;
            }
            floor = MathF.Max(floor, HeightAhead(face - setback));
        }
        else if (kind == CaveKind.Town)
        {
            // Not the ramp of a digger: a short steep hole that the ground closes over as soon as it can.
            (face, setback, descends) = (0, 48, Steepest);
            floor = HeightAhead(0);
            while (setback < 200 && HeightAhead(setback - 18) < floor - Steepest * (setback - 18) + 1.55f * HoleHeight + 8) setback += 6;
            if (setback >= 200) return false;
            face = setback;
        }
        else
        {
            (face, setback, descends) = (0, 60, Ramp);
            floor = HeightAhead(0);
            while (setback < 300 && HeightAhead(setback - 18) < floor - Ramp * (setback - 18) + 1.55f * 48 + 8) setback += 6;
            if (setback >= 300) return false;
            face = setback; // from here on it is underground
        }
        (_face, _forward, _mouth) = (target + forward * face, forward, target + forward * (face - setback));
        (_floor, _setback) = (floor, setback);
        (_inside, _depth) = (_mouth + forward * (setback + 60), floor - descends * (setback + 60));
        return true;
    }

    /// Tries a few more layouts. true when it is over, with the cave or with none.
    internal bool Advance(string id, int layouts, out Cave? cave)
    {
        cave = null;
        int attempts = kind == CaveKind.Town ? 64 : Attempts;
        for (; layouts > 0 && _tried < attempts; layouts--, _tried++)
        {
            _segments.Clear();
            float width = Between(40, 48);
            // The start is straight, so the whole mouth comes out of the wall.
            _segments.Add(new(_mouth, _inside, _floor, _depth, width, width, width, width));
            float high = kind == CaveKind.Town ? HoleHeight : width;
            if (!Covered(_inside, _depth, width, high)) return true;
            if (kind == CaveKind.Town) Hole(width);

            if (!LayOut(new(_inside, _depth, width, high, MathF.Atan2(_forward.Y, _forward.X)))) continue;
            var built = new Cave(id, seed, [.. _segments], _mouth, _forward, _setback) { Kind = kind };
            if (kind == CaveKind.Town && (built.Town = TownPlan.Fit(built)) is null) continue;
            cave = built;
            return true;
        }
        return _tried == attempts;
    }

    /// The mouth of a town: the same way in, but crooked, now narrow and now wide, as nobody digs.
    void Hole(float width)
    {
        _segments.Clear();
        var across = new Vector2(-_forward.Y, _forward.X);
        float length = _setback + 60, side = RandomSide() > 0 ? 1 : -1;
        int pieces = Math.Max(3, (int)(length / 34));
        var from = new Tip(_mouth, _floor, Between(30, 38), HoleHeight, 0);
        for (int i = 1; i <= pieces; i++)
        {
            float t = (float)i / pieces;
            bool last = i == pieces;
            var to = new Tip(_mouth + _forward * (length * t) + across * (last ? 0 : side * Between(5, 17)), _floor + (_depth - _floor) * t,
                last ? width : Between(28, 54), last ? HoleHeight : Between(HoleHeight - 3, HoleHeight + 5), 0);
            _segments.Add(Connect(from, to));
            (from, side) = (to, -side);
        }
    }

    /// The rooms and corridors of each kind. The dead end is always the last segment.
    bool LayOut(Tip entrance)
    {
        switch (kind)
        {
            case CaveKind.Empty:
                if (Corridor(entrance, _r.Next(3, 8), 0.6f) is not { } v1 || Room(v1) is not { } v2) return false;
                if (_r.Next(2) == 0) return DeadEnd(Leave(v2, null));
                return Corridor(Leave(v2, null), _r.Next(4, 10), 0.7f) is { } v3 && Room(v3) is { } v4 && DeadEnd(Leave(v4, null));

            case CaveKind.Hideout:
                return Corridor(entrance, _r.Next(3, 7), 0.5f) is { } e1 && Room(e1, Between(88, 104), Between(54, 64)) is { } e2 && DeadEnd(Leave(e2, null));

            case CaveKind.Base:
                // Guardhouse, the hall, and the quarters around it.
                return Corridor(entrance, _r.Next(3, 6), 0.4f) is { } b1 && Room(b1) is { } guardhouse
                    && Corridor(Leave(guardhouse, Between(-0.8f, 0.8f)), _r.Next(5, 10), 0.5f) is { } b2 && Room(b2, Between(145, 165), Between(78, 88)) is { } hall
                    && Corridor(Leave(hall, Between(0.7f, 1.6f)), _r.Next(3, 6), 0.5f) is { } b3 && Room(b3) is not null
                    && Corridor(Leave(hall, -Between(0.7f, 1.6f)), _r.Next(3, 6), 0.5f) is { } b4 && Room(b4) is not null
                    && DeadEnd(Leave(hall, Between(-0.3f, 0.3f)));

            case CaveKind.Town:
                return Town(entrance);

            case CaveKind.Ruin:
                return Corridor(entrance, _r.Next(6, 12), 0.5f) is { } r1 && Room(r1, Between(185, 205), Between(92, 100)) is { } gallery
                    && Corridor(Leave(gallery, RandomSide()), _r.Next(3, 7), 0.6f) is { } r2 && Room(r2) is not null && DeadEnd(Leave(gallery, null));

            default:
                return Corridor(entrance, _r.Next(3, 7), 0.5f) is { } c1 && Room(c1) is { } s1
                    && Corridor(Leave(s1, RandomSide()), _r.Next(5, 11), 0.6f) is { } c2 && Room(c2) is { } s2
                    && Corridor(Leave(s1, null), _r.Next(5, 11), 0.6f) is { } c3 && Room(c3) is { } s3
                    && DeadEnd(Leave(_r.Next(2) == 0 ? s2 : s3, null));
        }
    }

    /// A winding, uneven cave that goes down for as long as the town has to lie deep, and the great cavern at its end.
    bool Town(Tip entrance)
    {
        const float wide = TownPlan.HalfWidth, tall = TownPlan.SectionHeight, landing = 65;
        var way = new List<Tip> { entrance };
        float bend = 0, turn = 0;
        int from = _r.Next(9, 15), chamber = _r.Next(4, 8);
        Vector2 a = default, b = default;
        float floor = 0;
        for (int n = 1; ; n++)
        {
            if (n > LongestWay) return false;
            // It wanders to both sides of its course, narrows, widens and now and then opens into a chamber.
            turn = Math.Clamp(turn + Between(-0.55f, 0.55f), -0.65f, 0.65f);
            bend += turn;
            if (MathF.Abs(bend) > 1.15f) (bend, turn) = (MathF.CopySign(1.15f, bend), -turn / 2);
            var last = way[^1];
            float heading = entrance.Heading + bend, width = Between(36, 56), high = Between(34, 50);
            if (n == chamber) (width, high, chamber) = (Between(62, 80), Between(48, 60), n + _r.Next(6, 11));
            way.Add(new(last.P + Toward(heading) * CorridorStep, 0, width, high, heading));
            if (n < from) continue;

            var end = way[^1];
            var axis = Toward(end.Heading);
            a = end.P + axis * (landing + wide);
            b = a + axis * TownPlan.Spine;
            if (Vector2.Dot(a - _face, _forward) < wide + 65 || Vector2.Dot(b - _face, _forward) < wide + 65) continue;
            // A coarse look finds the place; only the place that fits is looked at sample by sample.
            float reached = entrance.Floor - n * CorridorStep * TownSlope;
            if (Deepest(a, b, 4) is not { } rough) return false;
            if (rough < reached) continue;
            if (Deepest(a, b, 1) is not { } level) return false;
            if (level < reached) continue;
            floor = level;
            break;
        }

        // The descent is uneven too: steep stretches and near landings that add up to the depth of the town.
        int steps = way.Count - 1;
        float drop = entrance.Floor - floor, most = CorridorStep * Steepest;
        if (drop > steps * most) return false;
        var falls = new float[steps];
        float sum = 0;
        for (int i = 0; i < steps; i++) sum += falls[i] = Between(0.25f, 1.6f);
        for (int pass = 0; pass < 8; pass++)
        {
            float scale = drop / sum;
            sum = 0;
            for (int i = 0; i < steps; i++) sum += falls[i] = MathF.Min(falls[i] * scale, most);
            if (drop - sum < 0.5f) break;
        }

        var hall = new Segment(a, b, floor, floor, wide, wide, tall, tall);
        var tip = entrance;
        for (int i = 1; i <= steps; i++)
        {
            var to = way[i] with { Floor = i == steps ? floor : MathF.Max(floor, tip.Floor - falls[i - 1]) };
            if (!Covered(to.P, to.Floor, to.Width, to.Height)) return false;
            if (i < steps - 1 && Distance(hall, to.P) < wide + to.Width + 20) return false;
            _segments.Add(Connect(tip, to));
            tip = to;
        }
        _segments.Add(Connect(tip, tip with { P = tip.P + Toward(tip.Heading) * (landing + 80), Width = 50, Height = 44 }));
        _segments.Add(hall);
        return true;
    }

    const float TownSlope = 0.46f, Steepest = 0.58f, HoleHeight = 36;
    const int LongestWay = 42;

    /// The highest level floor the great cavern can have there with its rock whole; null when that is under water.
    float? Deepest(Vector2 a, Vector2 b, int skip)
    {
        const float wide = TownPlan.HalfWidth, tall = TownPlan.SectionHeight;
        float step = WorldLayout.SampleSpacing * skip, floor = _depth;
        float Roof(float distance)
        {
            // Allow for the sculpted relief, blended edges and the terrain cell around a sample.
            float s = MathF.Sqrt(1 - 0.55f * 0.55f) * MathF.Max(0, distance - 52) / wide;
            float cap = 1 + 17 / tall;
            return s >= cap ? -1 : tall * (0.55f + MathF.Sqrt(cap * cap - s * s));
        }

        bool Lower(Vector2 p, float roof)
        {
            floor = MathF.Min(floor, height(p.X, p.Y) - roof - Cover);
            return floor >= MinFloor + 1;
        }

        if (!Lower(a, Roof(0)) || !Lower(b, Roof(0)) || !Lower((a + b) / 2, Roof(0))) return null;
        float reach = (1 + 17 / tall) * wide / MathF.Sqrt(1 - 0.55f * 0.55f) + 52;
        var min = Vector2.Min(a, b) - new Vector2(reach);
        var max = Vector2.Max(a, b) + new Vector2(reach);
        var hall = new Segment(a, b, 0, 0, wide, wide, tall, tall);
        for (float z = MathF.Floor(min.Y / step) * step; z <= max.Y; z += step)
            for (float x = MathF.Floor(min.X / step) * step; x <= max.X; x += step)
            {
                var p = new Vector2(x, z);
                float roof = Roof(Distance(hall, p));
                if (roof >= 0 && !Lower(p, roof)) return null;
            }
        return WorldLayout.RawToHeight(WorldLayout.HeightToRaw(floor - 1));
    }

    bool DeadEnd(Tip from) => Corridor(from, _r.Next(2, 4), 0.7f, closes: true) is not null;

    float Between(float a, float b) => a + (b - a) * _r.NextSingle();
    float RandomSide() => (_r.Next(2) == 0 ? -1 : 1) * Between(0.5f, 1.5f);

    /// Leaves the room to any side but the one it came in from; the corridor starts at the wall of the room.
    Tip Leave(Tip room, float? turn)
    {
        float heading = room.Heading + (turn ?? Between(-2.2f, 2.2f));
        return room with { Heading = heading, P = room.P + Toward(heading) * (room.Width - 10), Width = Between(36, 46), Height = Between(34, 46) };
    }

    int _branch; // where the last corridor starts in _segments

    Tip? Corridor(Tip from, int steps, float bend, bool closes = false)
    {
        _branch = _segments.Count;
        var exit = from.P;
        float slope = 0, turns = Between(-bend, bend) / 2;
        var added = new List<Segment>();
        for (int i = 0; i < steps; i++)
        {
            // Goes down most of the time, with landings and sometimes a climb, and winds; the steeper, the wider the bend.
            slope = Math.Clamp(slope + Between(-0.35f, 0.2f), -0.5f, 0.15f);
            if (i == steps - 1) slope /= 2;
            turns = Math.Clamp(turns + Between(-bend, bend) / 2, -0.5f, 0.5f) * (1 - MathF.Abs(slope));
            float heading = from.Heading + turns;
            float width = closes && i == steps - 1 ? 26 : Math.Clamp(from.Width + Between(-5, 5), 36, 50);
            var to = new Tip(from.P + Toward(heading) * CorridorStep, from.Floor + slope * CorridorStep, width,
                closes && i == steps - 1 ? 24 : Math.Clamp(from.Height + Between(-5, 5), 32, 50), heading);
            if (to.Floor < MinFloor || !Covered(to.P, to.Floor, to.Width, to.Height)) return null;
            if (Touches(to.P, to.Width, exit)) return null;
            added.Add(Connect(from, to));
            from = to;
        }
        _segments.AddRange(added);
        return from;
    }

    Tip? Room(Tip from) => Room(from, Between(66, 92), Between(50, 66));

    Tip? Room(Tip from, float width, float tall)
    {
        float heading = from.Heading + Between(-0.4f, 0.4f);
        var center = from.P + Toward(heading) * (width * 0.8f);
        var axis = Toward(heading + Between(-1.5f, 1.5f)) * Between(0, 34);
        if (!Covered(center + axis, from.Floor, width, tall) || !Covered(center - axis, from.Floor, width, tall)) return null;
        if (Touches(center, width, null)) return null;
        _segments.Add(new(center - axis, center + axis, from.Floor, from.Floor, width, width, tall, tall));
        return new(center, from.Floor, width, tall, heading);
    }

    static Segment Connect(Tip a, Tip b) => new(a.P, b.P, a.Floor, b.Floor, a.Width, b.Width, a.Height, b.Height);

    static Vector2 Toward(float heading) => new(MathF.Cos(heading), MathF.Sin(heading));

    bool Covered(Vector2 p, float floor, float width, float tall)
    {
        if (Vector2.Dot(p - _face, _forward) < width + 30 && _segments.Count > 0 && p != _inside) return false; // no branch comes back outside
        float ceiling = floor + 1.55f * tall + Cover;
        if (height(p.X, p.Y) < ceiling) return false;
        for (int i = 0; i < 12; i++)
        {
            var q = p + Toward(i * MathF.Tau / 12) * (width * 1.2f + 14);
            if (Vector2.Dot(q - _face, _forward) < 25) continue; // at the entrance the outside really is uncovered
            if (height(q.X, q.Y) < floor + tall + Cover) return false;
        }
        return true;
    }

    /// Too close to what was there before this branch? A corridor does not count the place it leaves from.
    bool Touches(Vector2 p, float width, Vector2? exit)
    {
        for (int i = 0; i < _branch; i++)
        {
            float half = MathF.Max(_segments[i].WidthA, _segments[i].WidthB);
            if (exit is { } s && Distance(_segments[i], s) < half + 5) continue;
            if (Distance(_segments[i], p) < width + half + Wall) return true;
        }
        return false;
    }

    static float Distance(Segment t, Vector2 p)
    {
        var ab = t.B - t.A;
        return Vector2.Distance(p, t.A + ab * Math.Clamp(Vector2.Dot(p - t.A, ab) / MathF.Max(ab.LengthSquared(), 1e-3f), 0, 1));
    }
}
