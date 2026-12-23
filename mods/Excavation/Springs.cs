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
    }

    public const float Deep = 2.4f;
    public const string Falling = "falling|falling|falling";
    const float Piece = 48; // how much of the fall the texture covers: the mesh goes down by that much and starts again

    /// The one of this cave, if it has one: most do where the rock is wet. The same on every machine and in every session.
    public static Spring? Of(Cave c, Mood mood) => Found.GetOrAdd((c.Id, c.Mouth), _ => Find(c, mood));
    static readonly ConcurrentDictionary<(string, Vector2), Spring?> Found = [];

    static Spring? Find(Cave c, Mood mood)
    {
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

    /// Two bodies of water, one a little faster than the other.
    public static Mesh Fall(Spring s, Vector3 origin, bool fast)
    {
        var mesh = new Mesh();
        float bottom = s.Foot.Y - 6 - Piece, top = s.Top + 14 + Piece, wide = fast ? 3.4f : 5.2f;
        for (int k = 0; k < 3; k++)
        {
            float a = MathF.PI * k / 3 + (fast ? 0.5f : 0);
            Vector3 across = new(MathF.Cos(a), 0, MathF.Sin(a)), normal = new(-across.Z, 0, across.X), middle = new(s.Foot.X, 0, s.Foot.Z);
            for (float y = bottom; y < top; y += Piece / 4)
            {
                float over = MathF.Min(y + Piece / 4, top);
                mesh.Quad(V(-1, y), V(1, y), V(1, over), V(-1, over));
            }

            Mesh.Vertex V(int l, float y) => new(middle + across * (l * wide) + Vector3.UnitY * y - origin, normal, across, new((l + 1) / 2f, -y / Piece + k * 0.37f));
        }
        return mesh;
    }

    /// Where the two are now.
    public static ModMesh Moved(ModMesh mesh, int which, double clock) =>
        mesh with { Transform = mesh.Transform * Matrix4x4.CreateTranslation(0, -(float)(clock * (which == 0 ? 105 : 150) % Piece), 0) };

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
}
