using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Modding;

namespace Excavation;

/// Water that comes out of the ceiling of a wet cave and falls in a pool by the wall. Only drawn and heard: nobody's path changes.
static class Springs
{
    /// "Foot" is on the floor under the fall, "Wall" the way to the rock behind it.
    public sealed record Spring(Vector3 Foot, Vector2 Wall, float Top, float Reach)
    {
        public float Level => Foot.Y + Deep;
        /// How much wider than usual it falls.
        public float Wide { get; init; } = 1;
        /// Where the water meets the pool, nearer to the rock than the middle of it.
        public Vector3 Pour { get => field == default ? new(Foot.X + Wall.X * 5, Level, Foot.Z + Wall.Y * 5) : field; init; }
    }

    public const float Deep = 2.4f;
    public const string Falling = "falling|falling|falling", Foaming = "foam|foam|falling";
    const float Piece = 48; // how much of the fall the texture covers: the mesh goes down by that much and starts again

    /// The one of this cave, if it has one: most do where the rock is wet. The same on every machine and in every session.
    public static Spring? Of(Cave c, Mood mood) => Found.GetOrAdd((c.Id, c.Mouth), _ => Find(c, mood));
    static readonly ConcurrentDictionary<(string, Vector2), Spring?> Found = [];

    static Spring? Find(Cave c, Mood mood)
    {
        if (c.Colossal is { } hall) return hall.Fall(c, mood);
        if (c.Chambered) return null; // Towns leave the lanes to the walkers and keep water in the wall pockets.
        var r = new Random(c.Seed * 131 + 29);
        float often = mood.Covers == Mood.Cover.Dust ? 0 : mood.Wet > 0.3f ? 0.35f + 0.5f * mood.Wet : 0.15f; // in dry land, a find
        if (r.NextSingle() >= often || c.Rooms.Length == 0) return null;
        for (int i = 0; i < 24; i++)
        {
            int n = r.Next(c.Rooms.Length);
            var middle = new Vector2(c.Rooms[n].X, c.Rooms[n].Z);
            float a = r.NextSingle() * MathF.Tau, reach = 20 + 9 * r.NextSingle();
            Vector2 d = new(MathF.Cos(a), MathF.Sin(a));
            float s = 0;
            while (s < 260 && c.Clearance(middle.X + d.X * s, middle.Y + d.Y * s) > 13) s += 2;
            if (s is < 45 or >= 260) continue; // it leaves the middle of the room free
            var p = middle + d * s;
            if (c.Inward(p.X, p.Y) < c.Setback + 40 || Vector2.Distance(p, new(c.DeadEnd.X, c.DeadEnd.Z)) < 70) continue;
            float floor = c.FloorAt(p.X, p.Y);
            if (c.CeilingAt(p.X, p.Y) is not { } top || top - floor is < 42 or > 220) continue;
            // On even ground, or the pool would hang over the lower side.
            bool even = true;
            for (int k = 0; k < 8 && even; k++)
            {
                var q = p + new Vector2(MathF.Cos(k * MathF.PI / 4), MathF.Sin(k * MathF.PI / 4)) * reach;
                even = c.Clearance(q.X, q.Y) < 2 || MathF.Abs(c.FloorAt(q.X, q.Y) - floor) < 1.6f;
            }
            if (even) return new(new(p.X, floor, p.Y), d, top, reach);
        }
        return null;
    }

    /// Everything of the fall that moves: two curtains, a ring on the pool and the splash where the water breaks.
    public static (Mesh Mesh, Vector3 At)[] Water(Spring s) =>
        [(Curtain(s, 7.5f * s.Wide, 3.4f, 0), s.Pour), (Curtain(s, 4.6f * s.Wide, 2.2f, 0.4f), s.Pour), (Ring(s), s.Pour), (Splash(s), s.Pour)];

    /// A curtain bent around the rock behind it. The same at every height, so it can go down and start again unseen.
    static Mesh Curtain(Spring s, float half, float bend, float shift)
    {
        const int parts = 8;
        var mesh = new Mesh();
        Vector3 wall = new(s.Wall.X, 0, s.Wall.Y), across = new(-wall.Z, 0, wall.X);
        float bottom = -6 - Piece, top = s.Top - s.Level + 14 + Piece;
        for (int k = 0; k < parts; k++)
            for (float y = bottom; y < top; y += Piece / 4)
            {
                float over = MathF.Min(y + Piece / 4, top);
                mesh.Quad(V(k, y), V(k + 1, y), V(k + 1, over), V(k, over));
            }
        return mesh;

        Mesh.Vertex V(int at, float y)
        {
            float l = 2f * at / parts - 1;
            return new(across * (l * half) + wall * (bend * (l * l - 0.5f) + shift * 4) + Vector3.UnitY * y,
                Vector3.Normalize(-wall + across * (l * 0.8f)), across, new((l + 1) / 2, -y / Piece + shift));
        }
    }

    /// Foam that runs outwards on the pool, one unit wide: it is made larger as it goes. Wider along the curtain than across it.
    static Mesh Ring(Spring s) => Around(s, 0.62f * s.Wide, s.Wide, 0, 3, _ => 0, 0.72f);

    /// The water thrown up around the foot of the curtain.
    static Mesh Splash(Spring s) => Around(s, 6.5f * s.Wide, 10 * s.Wide, 4.6f * s.Wide, 4, k => 1.9f * Mood.Noise(new(k * 1.7f + 0.3f, 5.5f, 0)), 0.55f);

    static Mesh Around(Spring s, float near, float far, float high, int turns, Func<int, float> more, float flat)
    {
        const int parts = 28;
        var mesh = new Mesh();
        Vector3 wall = new(s.Wall.X, 0, s.Wall.Y), across = new(-wall.Z, 0, wall.X);
        for (int k = 0; k < parts; k++) mesh.Quad(V(k, 0), V(k + 1, 0), V(k + 1, 1), V(k, 1));
        return mesh;

        Mesh.Vertex V(int k, int up)
        {
            float a = k * MathF.Tau / parts;
            var d = across * MathF.Cos(a) + wall * (MathF.Sin(a) * flat);
            return new(d * (up > 0 ? far : near) + Vector3.UnitY * (up * (high + more(k % parts))), Vector3.UnitY, Vector3.Normalize(d), new(up, (float)turns * k / parts));
        }
    }

    /// Where all of it is now: the curtains fall, three rings open and sink into the pool, the splash never holds still.
    public static IEnumerable<(string Part, ModMesh Mesh)> Moving(ModMesh[] water, double clock)
    {
        for (int i = 0; i < 2; i++)
            yield return ($"{i}", water[i] with { Transform = water[i].Transform * Matrix4x4.CreateTranslation(0, -(float)(clock * (i == 0 ? 105 : 150) % Piece), 0) });
        for (int i = 0; i < 3; i++)
        {
            float t = (float)((clock / 2.4 + i / 3.0) % 1), wide = 8 + 10 * t;
            yield return ($"ring{i}", water[2] with { Transform = Matrix4x4.CreateScale(wide, 1, wide) * Matrix4x4.CreateTranslation(0, 0.3f - 0.4f * t * t, 0) * water[2].Transform });
        }
        for (int i = 0; i < 2; i++)
        {
            float beat = 0.8f + 0.25f * MathF.Sin((float)(clock * (7 + 4 * i) % MathF.Tau)), size = i == 0 ? 1 : 0.7f;
            yield return ($"splash{i}", water[3] with { Transform = Matrix4x4.CreateScale(size * (2 - beat), beat, size * (2 - beat)) * water[3].Transform });
        }
    }

    /// Threads of water: seamless from top to bottom, gone at the sides.
    public static Vector4 Threads(int i, int side)
    {
        float x = (i % side + 0.5f) / side, y = (i / side + 0.5f) / side;
        float edge = 1 - MathF.Pow(MathF.Abs(2 * x - 1), 2.2f);
        float bend = 0.012f * MathF.Sin(MathF.Tau * (y + 2 * x)), thread = 0;
        for (int k = 0; k < 9; k++)
        {
            float at = Mood.Noise(new(k * 7.3f + 0.5f, 3.1f, 0)), thin = 0.012f + 0.03f * Mood.Noise(new(k * 3.7f + 0.5f, 9.4f, 0));
            float broken = 0.5f + 0.5f * MathF.Sin(MathF.Tau * ((1 + k % 3) * y + at * 5));
            thread = MathF.Max(thread, MathF.Exp(-MathF.Pow((x + bend - 0.1f - 0.8f * at) / thin, 2)) * (0.35f + 0.65f * broken));
        }
        float body = edge * Math.Clamp(0.22f + 0.7f * thread, 0, 1), light = 0.5f + 0.42f * thread;
        return new(light * 0.92f, light * 0.98f, light, body);
    }

    /// Foam in flakes: seamless around, gone at both edges.
    public static Vector4 Foam(int i, int side)
    {
        float x = (i % side + 0.5f) / side, a = (i / side + 0.5f) / side * MathF.Tau;
        Vector3 at = new(x * 5, 3.2f * MathF.Cos(a) + 9, 3.2f * MathF.Sin(a) + 9);
        float flakes = 0.6f * Mood.Noise(at) + 0.4f * Mood.Noise(at * 2.7f), edge = MathF.Sin(MathF.PI * x);
        float body = edge * Mood.Step(0.36f, 0.7f, flakes) * 0.75f, light = 0.62f + 0.3f * flakes;
        return new(light * 0.95f, light * 0.99f, light, body);
    }
}
