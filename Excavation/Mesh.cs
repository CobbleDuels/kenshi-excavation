using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Meitou.Data.Ogre;

namespace Excavation;

/// Triangles of a surface, written in the game's .mesh format (Ogre 1.8).
public sealed class Mesh
{
    public readonly record struct Vertex(Vector3 P, Vector3 Normal, Vector3 Tangent, Vector2 Uv)
    {
        public static Vertex Between(Vertex a, Vertex b, float t) => new(Vector3.Lerp(a.P, b.P, t), Vector3.Lerp(a.Normal, b.Normal, t),
            Vector3.Lerp(a.Tangent, b.Tangent, t), Vector2.Lerp(a.Uv, b.Uv, t));
    }

    readonly List<Vertex> _vertices = []; // three per triangle

    public bool Empty => _vertices.Count == 0;

    internal IEnumerable<(Vector3, Vector3, Vector3)> Triangles => Enumerable.Range(0, _vertices.Count / 3).Select(i => (_vertices[i * 3].P, _vertices[i * 3 + 1].P, _vertices[i * 3 + 2].P));

    public (Vector3 Min, Vector3 Max) Bounds => (_vertices.Aggregate(new Vector3(float.MaxValue), (m, v) => Vector3.Min(m, v.P)), _vertices.Aggregate(new Vector3(float.MinValue), (m, v) => Vector3.Max(m, v.P)));

    /// The triangle faces the side of the normal.
    public void Triangle(Vertex a, Vertex b, Vertex c)
    {
        var n = Vector3.Cross(b.P - a.P, c.P - a.P);
        if (n.LengthSquared() < 1e-4f) return;
        if (Vector3.Dot(n, a.Normal + b.Normal + c.Normal) < 0) (b, c) = (c, b);
        _vertices.AddRange([a, b, c]);
    }

    public void Quad(Vertex a, Vertex b, Vertex c, Vertex d)
    {
        Triangle(a, b, c);
        Triangle(a, c, d);
    }

    /// A box turned inside out, like the masks: starts at "start" and goes to "far" along "forward".
    public static Mesh Box(Vector2 start, Vector2 forward, float far, float left, float right, float bottom, float top)
    {
        var mesh = new Mesh();
        Vector2 side = new(-forward.Y, forward.X);
        Vector3 mid = new Vector3(far, (bottom + top) / 2, (left + right) / 2), half = new(far / 2, (top - bottom) / 2, (right - left) / 2);
        mid.X /= 2;
        for (int axis = 0; axis < 3; axis++)
            for (int s = -1; s <= 1; s += 2)
            {
                Vector3 n = default, u = default, v = default;
                (n[axis], u[(axis + 1) % 3], v[(axis + 2) % 3]) = (s, 1, 1);
                mesh.Quad(P(n - u - v), P(n + u - v), P(n + u + v), P(n - u + v));

                Vertex P(Vector3 corner) => new(At(mid + corner * half) + new Vector3(start.X, 0, start.Y), At(-n), Vector3.UnitX, default);
            }
        return mesh;

        Vector3 At(Vector3 p) => new(ToWorld(p).X, p.Y, ToWorld(p).Y);
        Vector2 ToWorld(Vector3 p) => forward * p.X + side * p.Z;
    }

    /// A model from the game.
    public static Mesh Load(string file)
    {
        var mesh = new Mesh();
        var ogre = OgreMeshReader.ReadFile(file);
        foreach (var sub in ogre.SubMeshes)
        {
            if (sub.Operation != OgreOperationType.TriangleList || (sub.VertexData ?? ogre.SharedVertexData) is not { } v || v.ReadPositions() is not { } p) continue;
            float[]? n = v.Find(OgreVertexSemantic.Normal) is { } en ? v.ReadFloats(en) : null;
            var self = v.Find(OgreVertexSemantic.TextureCoordinates);
            float[]? uv = self is null ? null : v.ReadFloats(self);
            int step = self?.Type.ComponentCount() ?? 2;
            var i = sub.Indices.Indices;
            for (int k = 0; k + 2 < i.Length; k += 3)
            {
                var face = Vector3.Cross(p[i[k + 1]] - p[i[k]], p[i[k + 2]] - p[i[k]]);
                if (face.LengthSquared() < 1e-9f) continue;
                for (int q = 0; q < 3; q++)
                {
                    int j = (int)i[k + q];
                    var normal = n is null ? Vector3.Normalize(face) : new Vector3(n[j * 3], n[j * 3 + 1], n[j * 3 + 2]);
                    var axis = MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
                    mesh._vertices.Add(new(p[j], normal, Vector3.Normalize(Vector3.Cross(axis, normal)), uv is null ? default : new(uv[j * step], uv[j * step + 1])));
                }
            }
        }
        return mesh;
    }

    /// Adds another mesh, moved; "uv" repeats the texture.
    public void Append(Mesh other, Matrix4x4 place, float uv = 1)
    {
        foreach (var p in other._vertices)
            _vertices.Add(new(Vector3.Transform(p.P, place), Vector3.Normalize(Vector3.TransformNormal(p.Normal, place)),
                Vector3.Normalize(Vector3.TransformNormal(p.Tangent, place)), p.Uv * uv));
    }

    /// Pieces of about this size in plan, so that what is out of sight is not drawn.
    internal IEnumerable<Mesh> Split(float size)
    {
        var pieces = new Dictionary<(int, int), Mesh>();
        for (int i = 0; i < _vertices.Count; i += 3)
        {
            var middle = (_vertices[i].P + _vertices[i + 1].P + _vertices[i + 2].P) / 3;
            var key = ((int)MathF.Floor(middle.X / size), (int)MathF.Floor(middle.Z / size));
            if (!pieces.TryGetValue(key, out var piece)) pieces[key] = piece = new();
            piece._vertices.AddRange([_vertices[i], _vertices[i + 1], _vertices[i + 2]]);
        }
        return pieces.Values;
    }

    /// Apart, the triangles people could stand on, with a texture laid flat over them; "origin" keeps it in line with that of the meshes beside.
    internal (Mesh Flat, Mesh Steep) Ground(float tile, Vector3 origin)
    {
        var (ground, rest) = (new Mesh(), new Mesh());
        Vector2 shift = new(origin.X % tile, origin.Z % tile);
        for (int i = 0; i < _vertices.Count; i += 3)
        {
            bool flat = _vertices[i].Normal.Y > 0.76f && _vertices[i + 1].Normal.Y > 0.76f && _vertices[i + 2].Normal.Y > 0.76f;
            for (int k = i; k < i + 3; k++)
                if (flat) ground._vertices.Add(_vertices[k] with { Tangent = Vector3.UnitX, Uv = new((_vertices[k].P.X + shift.X) / tile, -(_vertices[k].P.Z + shift.Y) / tile) });
                else rest._vertices.Add(_vertices[k]);
        }
        return (ground, rest);
    }

    /// Apart, the triangles that hang overhead. They keep the texture's place, so it goes on into the wall.
    internal (Mesh Roof, Mesh Walls) Overhead()
    {
        var (roof, rest) = (new Mesh(), new Mesh());
        for (int i = 0; i < _vertices.Count; i += 3)
            (_vertices[i].Normal.Y < -0.3f && _vertices[i + 1].Normal.Y < -0.3f && _vertices[i + 2].Normal.Y < -0.3f ? roof : rest)._vertices.AddRange([_vertices[i], _vertices[i + 1], _vertices[i + 2]]);
        return (roof, rest);
    }

    /// Carves the surface: "depth" says how far a point goes along its normal, and "weight" how much of that counts there.
    /// The slopes come from the depth itself, so pieces made apart still match.
    internal void Relief(Func<Vector3, Vector3, float> depth, Func<Vector3, float> weight)
    {
        const float step = 2;
        var facing = new Dictionary<Vector3, Vector3>(_vertices.Count / 5);
        foreach (var v in _vertices) facing[v.P] = facing.GetValueOrDefault(v.P) + v.Normal;
        var moved = new Dictionary<Vector3, (Vector3 By, Vector3 Slope)>(facing.Count);
        foreach (var (p, sum) in facing)
        {
            if (sum.LengthSquared() < 1e-6f || weight(p) is not (> 0.01f and var much)) continue;
            var n = Vector3.Normalize(sum);
            Vector3 slope = new(depth(p + new Vector3(step, 0, 0), n) - depth(p - new Vector3(step, 0, 0), n), depth(p + new Vector3(0, step, 0), n) - depth(p - new Vector3(0, step, 0), n),
                depth(p + new Vector3(0, 0, step), n) - depth(p - new Vector3(0, 0, step), n));
            moved[p] = (n * depth(p, n) * much, slope * much / (2 * step));
        }
        for (int i = 0; i < _vertices.Count; i++)
            if (_vertices[i] is var v && moved.TryGetValue(v.P, out var to))
                _vertices[i] = v with { P = v.P + to.By, Normal = Vector3.Normalize(v.Normal - (to.Slope - v.Normal * Vector3.Dot(to.Slope, v.Normal))) };
    }

    public void Move(Func<Vector3, Vector3> to)
    {
        for (int i = 0; i < _vertices.Count; i++) _vertices[i] = _vertices[i] with { P = to(_vertices[i].P) };
    }

    /// Only what lies where "inside" is positive, cut at the boundary.
    public Mesh Clip(Func<Vector3, float> inside)
    {
        var fresh = new Mesh();
        var polygon = new List<Vertex>(4);
        // Every corner is shared by about six triangles, and "inside" is most of the work.
        var known = new Dictionary<Vector3, float>(_vertices.Count / 5);
        float At(Vector3 p) => known.TryGetValue(p, out float f) ? f : known[p] = inside(p);
        for (int i = 0; i < _vertices.Count; i += 3)
        {
            polygon.Clear();
            for (int k = 0; k < 3; k++)
            {
                Vertex a = _vertices[i + k], b = _vertices[i + (k + 1) % 3];
                float fa = At(a.P), fb = At(b.P);
                if (fa >= 0) polygon.Add(a);
                if (fa >= 0 != fb >= 0) polygon.Add(Vertex.Between(a, b, Boundary(a.P, b.P, fa, fb)));
            }
            for (int k = 2; k < polygon.Count; k++) fresh.Triangle(polygon[0], polygon[k - 1], polygon[k]);
        }
        return fresh;

        // The field is not straight between the two points: close in step by step, or the edge comes out jagged.
        float Boundary(Vector3 a, Vector3 b, float fa, float fb)
        {
            float ta = 0, tb = 1;
            for (int n = 0; n < 5; n++)
            {
                float t = Math.Clamp(fa / (fa - fb), 0.05f, 0.95f) * (tb - ta) + ta, f = inside(Vector3.Lerp(a, b, t));
                if (MathF.Abs(f) < 0.05f) return t;
                if (f >= 0 == fa >= 0) (ta, fa) = (t, f); else (tb, fb) = (t, f);
            }
            return ta + (tb - ta) * fa / (fa - fb);
        }
    }

    /// "paint" gives each point a colour the texture is multiplied by; its fourth number is how much of the first texture shows over the second.
    public void Save(string file, string material, Func<Vector3, Vector3, Vector4>? paint = null) => File.WriteAllBytes(file, Write(material, paint));

    internal byte[] Write(string material, Func<Vector3, Vector3, Vector4>? paint = null)
    {
        int perPoint = paint is null ? 44 : 48;
        // Each corner once, on a few cores: the rock repeats every point about six times.
        int[] which = [];
        uint[] colours = [];
        if (paint is not null)
        {
            var points = new List<(Vector3 P, Vector3 Normal)>(_vertices.Count / 4);
            var seen = new Dictionary<(Vector3, Vector3), int>(_vertices.Count / 4);
            which = new int[_vertices.Count];
            for (int i = 0; i < which.Length; i++)
            {
                var point = (_vertices[i].P, _vertices[i].Normal);
                if (!seen.TryGetValue(point, out which[i]))
                {
                    seen[point] = which[i] = points.Count;
                    points.Add(point);
                }
            }
            colours = new uint[points.Count];
            Parallel.For(0, points.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 3, 1, 4) }, i =>
            {
                var c = Vector4.Clamp(paint(points[i].P, Vector3.Normalize(points[i].Normal)), Vector4.Zero, Vector4.One) * 255;
                colours[i] = (uint)c.X | (uint)c.Y << 8 | (uint)c.Z << 16 | (uint)c.W << 24;
            });
        }
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var p in _vertices) (min, max) = (Vector3.Min(min, p.P), Vector3.Max(max, p.P));

        byte[] layout = Bytes(d =>
        {
            Element(d, 2, 1, 0); // position
            Element(d, 2, 4, 12); // normal
            Element(d, 2, 9, 24); // tangent
            Element(d, 1, 7, 36); // texture
            if (paint is not null) Element(d, 11, 5, 44); // colour
        });
        // Every chunk starts with its size, header included. Known from the start, all of it is written once, in place.
        const int head = 6;
        int count = _vertices.Count, points1 = head + count * perPoint, buffer = head + 4 + points1, geometry = head + 4 + head + layout.Length + buffer;
        int sub = head + material.Length + 1 + 1 + 4 + 1 + 4 * count + geometry + head + 2, bounds = head + 28, mesh = head + 1 + sub + bounds;
        const string version = "[MeshSerializer_v1.8]";
        var content = new byte[2 + version.Length + 1 + mesh];
        var stream = new MemoryStream(content);
        var w = new BinaryWriter(stream);
        w.Write((ushort)0x1000);
        Text(w, version);
        Head(0x3000, mesh);
        w.Write(false); // no skeleton
        Head(0x4000, sub);
        Text(w, material);
        w.Write(false); // own vertices
        w.Write(count);
        w.Write(true); // 32-bit indices
        var indices = MemoryMarshal.Cast<byte, int>(Room(4 * count));
        for (int i = 0; i < count; i++) indices[i] = i;
        Head(0x5000, geometry);
        w.Write(count);
        Chunk(w, 0x5100, layout);
        Head(0x5200, buffer);
        w.Write((ushort)0); w.Write((ushort)perPoint);
        Head(0x5210, points1);
        var numbers = MemoryMarshal.Cast<byte, float>(Room(count * perPoint));
        for (int i = 0; i < count; i++)
        {
            var p = _vertices[i];
            var to = numbers.Slice(i * perPoint / 4, perPoint / 4);
            p.P.CopyTo(to);
            Vector3.Normalize(p.Normal).CopyTo(to[3..]);
            Vector3.Normalize(p.Tangent).CopyTo(to[6..]);
            p.Uv.CopyTo(to[9..]);
            if (paint is not null) MemoryMarshal.Cast<float, uint>(to)[11] = colours[which[i]];
        }
        Chunk(w, 0x4010, [4, 0]); // triangle list
        Head(0x9000, bounds);
        Vector(w, min); Vector(w, max);
        w.Write(MathF.Max(min.Length(), max.Length()));
        return content;

        void Head(ushort id, int size) { w.Write(id); w.Write(size); }

        Span<byte> Room(int size)
        {
            int at = (int)stream.Position;
            stream.Position += size;
            return content.AsSpan(at, size);
        }

        static void Element(BinaryWriter w, ushort kind, ushort use, ushort spot)
        {
            Chunk(w, 0x5110, Bytes(e => { e.Write((ushort)0); e.Write(kind); e.Write(use); e.Write(spot); e.Write((ushort)0); }));
        }
    }

    static byte[] Bytes(Action<BinaryWriter> write)
    {
        var m = new MemoryStream();
        write(new BinaryWriter(m));
        return m.ToArray();
    }

    static void Chunk(BinaryWriter w, ushort id, byte[] content)
    {
        w.Write(id); w.Write(content.Length + 6); w.Write(content);
    }

    static void Text(BinaryWriter w, string s) => w.Write(Encoding.ASCII.GetBytes(s + "\n"));

    static void Vector(BinaryWriter w, Vector3 v) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }
}
