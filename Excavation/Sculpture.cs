using System.Numerics;

namespace Excavation;

/// Surface of a field (positive inside) over a grid of cubes: one point per cube it crosses, one quad per edge crossed.
public sealed class Sculpture(Vector3 start, int nx, int ny, int nz, float cell)
{
    const float TextureSize = 140;

    public readonly float[] Field = new float[nx * ny * nz];

    public int I(int i, int j, int k) => (k * ny + j) * nx + i;
    public Vector3 At(int i, int j, int k) => start + new Vector3(i, j, k) * cell;

    /// One column at a time: "column" takes x and z and returns the field as a function of height.
    public void Fill(Func<float, float, Func<float, float>> column)
    {
        for (int k = 0; k < nz; k++)
            for (int i = 0; i < nx; i++)
            {
                var p = At(i, 0, k);
                var fieldAt = column(p.X, p.Z);
                for (int j = 0; j < ny; j++) Field[I(i, j, k)] = fieldAt(p.Y + j * cell);
            }
    }

    /// "belongs" picks the faces by the inner end of the edge they cross, when the surface is shared between meshes: the piece that holds that point
    /// always reaches it. Tiles on one grid can use "ownLowerEdge" to pick the same end regardless of the field.
    /// "inward" turns the faces to the positive side, like the walls of a cave; otherwise outward, like a stone.
    public Mesh Mesh(Vector3 origin, bool inward, Func<Vector3, Vector3, Vector3> normal, Func<Vector3, bool>? belongs = null,
        Vector2? tiling = null, Func<Vector3, Vector3, (Vector2 Uv, Vector3 Tangent)>? project = null, bool ownLowerEdge = false)
    {
        var points = new Vector3[Field.Length];
        var has = new bool[Field.Length];
        Span<float> v = stackalloc float[8];
        for (int k = 0; k < nz - 1; k++)
            for (int j = 0; j < ny - 1; j++)
                for (int i = 0; i < nx - 1; i++)
                {
                    int inside = 0;
                    for (int q = 0; q < 8; q++) if ((v[q] = Field[I(i + (q & 1), j + (q >> 1 & 1), k + (q >> 2))]) > 0) inside++;
                    if (inside is 0 or 8) continue;
                    var sum = Vector3.Zero;
                    int n = 0;
                    for (int q = 0; q < 8; q++)
                        for (int e = 1; e < 8; e <<= 1)
                        {
                            int r = q | e;
                            if (r == q || v[q] > 0 == v[r] > 0) continue;
                            Vector3 a = new(q & 1, q >> 1 & 1, q >> 2), b = new(r & 1, r >> 1 & 1, r >> 2);
                            sum += Vector3.Lerp(a, b, v[q] / (v[q] - v[r]));
                            n++;
                        }
                    points[I(i, j, k)] = At(i, j, k) + sum / n * cell - origin;
                    has[I(i, j, k)] = true;
                }

        var mesh = new Mesh();
        float side = inward ? 1 : -1;
        for (int k = 1; k < nz - 1; k++)
            for (int j = 1; j < ny - 1; j++)
                for (int i = 1; i < nx - 1; i++)
                {
                    bool here = Field[I(i, j, k)] > 0;
                    bool IsMine(Vector3 axis) => belongs is null || belongs(here || ownLowerEdge ? At(i, j, k) : At(i, j, k) + axis * cell);
                    if (here != Field[I(i + 1, j, k)] > 0 && IsMine(Vector3.UnitX)) Face(I(i, j, k), I(i, j - 1, k), I(i, j - 1, k - 1), I(i, j, k - 1), Vector3.UnitX * (here ? -side : side));
                    if (here != Field[I(i, j + 1, k)] > 0 && IsMine(Vector3.UnitY)) Face(I(i, j, k), I(i - 1, j, k), I(i - 1, j, k - 1), I(i, j, k - 1), Vector3.UnitY * (here ? -side : side));
                    if (here != Field[I(i, j, k + 1)] > 0 && IsMine(Vector3.UnitZ)) Face(I(i, j, k), I(i - 1, j, k), I(i - 1, j - 1, k), I(i, j - 1, k), Vector3.UnitZ * (here ? -side : side));
                }
        return mesh;

        void Face(int a, int b, int c, int d, Vector3 forward)
        {
            if (!has[a] || !has[b] || !has[c] || !has[d]) return;
            var flat = Vector3.Cross(points[c] - points[a], points[d] - points[b]);
            if (Vector3.Dot(flat, forward) < 0) flat = -flat;
            // The texture is projected from the side the rock looks at the most there: single faces that turn away would stand out as splinters.
            Vector3 na = normal(points[a] + origin, flat), nb = normal(points[b] + origin, flat), nc = normal(points[c] + origin, flat), nd = normal(points[d] + origin, flat);
            var axis = Vector3.Abs(na + nb + nc + nd);
            mesh.Quad(P(a, na), P(b, nb), P(c, nc), P(d, nd));

            Mesh.Vertex P(int n, Vector3 nrm)
            {
                var m = points[n] + origin;
                var (uv, tangent) = project is not null ? project(m, nrm)
                    : axis.Y >= axis.X && axis.Y >= axis.Z ? (new Vector2(m.X, m.Z), Vector3.UnitX)
                    : axis.X > axis.Z ? (new Vector2(m.Z, -m.Y), Vector3.UnitZ) : (new Vector2(m.X, -m.Y), Vector3.UnitX);
                return new(points[n], nrm, tangent, tiling is { } scale ? uv * scale : uv / TextureSize);
            }
        }
    }

    public float Sample(float x, float y, float z)
    {
        var p = (new Vector3(x, y, z) - start) / cell;
        int i = Math.Clamp((int)MathF.Floor(p.X), 0, nx - 2), j = Math.Clamp((int)MathF.Floor(p.Y), 0, ny - 2), k = Math.Clamp((int)MathF.Floor(p.Z), 0, nz - 2);
        float u = Math.Clamp(p.X - i, 0, 1), v = Math.Clamp(p.Y - j, 0, 1), w = Math.Clamp(p.Z - k, 0, 1);
        return float.Lerp(Row(k), Row(k + 1), w);

        float Row(int z) => float.Lerp(float.Lerp(Field[I(i, j, z)], Field[I(i + 1, j, z)], u),
            float.Lerp(Field[I(i, j + 1, z)], Field[I(i + 1, j + 1, z)], u), v);
    }

    /// The smooth normal of the field, or that of the face when the two disagree.
    public static Vector3 Normal(Func<float, float, float, float> fieldAt, Vector3 m, Vector3 flat, float sense, float e = 4) => Normal(Slope(fieldAt, m, sense, e), flat);

    /// Where the field grows. It is the same for every face around a point.
    public static Vector3 Slope(Func<float, float, float, float> fieldAt, Vector3 m, float sense, float e = 4) =>
        sense * new Vector3(fieldAt(m.X + e, m.Y, m.Z) - fieldAt(m.X - e, m.Y, m.Z), fieldAt(m.X, m.Y + e, m.Z) - fieldAt(m.X, m.Y - e, m.Z),
            fieldAt(m.X, m.Y, m.Z + e) - fieldAt(m.X, m.Y, m.Z - e));

    public static Vector3 Normal(Vector3 g, Vector3 flat)
    {
        return g.LengthSquared() < 1e-6f || Vector3.Dot(g, flat) <= 0 ? Vector3.Normalize(flat) : Vector3.Normalize(g);
    }
}
