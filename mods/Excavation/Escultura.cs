using System.Numerics;

namespace Excavation;

/// Superfície de um campo (positivo dentro) por uma grade de cubos: um ponto por cubo que ela atravessa, um quadro por aresta atravessada.
public sealed class Escultura(Vector3 inicio, int nx, int ny, int nz, float celula)
{
    const float Textura = 140;

    public readonly float[] Campo = new float[nx * ny * nz];

    public int I(int i, int j, int k) => (k * ny + j) * nx + i;
    public Vector3 Em(int i, int j, int k) => inicio + new Vector3(i, j, k) * celula;

    /// Uma coluna de cada vez: "coluna" recebe x e z e devolve o campo em função da altura.
    public void Preencher(Func<float, float, Func<float, float>> coluna)
    {
        for (int k = 0; k < nz; k++)
            for (int i = 0; i < nx; i++)
            {
                var p = Em(i, 0, k);
                var campo = coluna(p.X, p.Z);
                for (int j = 0; j < ny; j++) Campo[I(i, j, k)] = campo(p.Y + j * celula);
            }
    }

    /// "minha" escolhe as faces pelo meio da aresta que atravessam, quando a superfície é repartida entre várias malhas.
    /// "paraDentro" vira as faces para o lado positivo, como as paredes de uma caverna; senão para fora, como uma pedra.
    public Malha Malha(Vector3 origem, bool paraDentro, Func<Vector3, Vector3, Vector3> normal, Func<Vector3, bool>? minha = null)
    {
        var pontos = new Vector3[Campo.Length];
        var tem = new bool[Campo.Length];
        Span<float> v = stackalloc float[8];
        for (int k = 0; k < nz - 1; k++)
            for (int j = 0; j < ny - 1; j++)
                for (int i = 0; i < nx - 1; i++)
                {
                    int dentro = 0;
                    for (int q = 0; q < 8; q++) if ((v[q] = Campo[I(i + (q & 1), j + (q >> 1 & 1), k + (q >> 2))]) > 0) dentro++;
                    if (dentro is 0 or 8) continue;
                    var soma = Vector3.Zero;
                    int n = 0;
                    for (int q = 0; q < 8; q++)
                        for (int e = 1; e < 8; e <<= 1)
                        {
                            int r = q | e;
                            if (r == q || v[q] > 0 == v[r] > 0) continue;
                            Vector3 a = new(q & 1, q >> 1 & 1, q >> 2), b = new(r & 1, r >> 1 & 1, r >> 2);
                            soma += Vector3.Lerp(a, b, v[q] / (v[q] - v[r]));
                            n++;
                        }
                    pontos[I(i, j, k)] = Em(i, j, k) + soma / n * celula - origem;
                    tem[I(i, j, k)] = true;
                }

        var malha = new Malha();
        float lado = paraDentro ? 1 : -1;
        for (int k = 1; k < nz - 1; k++)
            for (int j = 1; j < ny - 1; j++)
                for (int i = 1; i < nx - 1; i++)
                {
                    bool aqui = Campo[I(i, j, k)] > 0;
                    bool Minha(Vector3 eixo) => minha is null || minha(Em(i, j, k) + eixo * celula / 2);
                    if (aqui != Campo[I(i + 1, j, k)] > 0 && Minha(Vector3.UnitX)) Face(I(i, j, k), I(i, j - 1, k), I(i, j - 1, k - 1), I(i, j, k - 1), Vector3.UnitX * (aqui ? -lado : lado));
                    if (aqui != Campo[I(i, j + 1, k)] > 0 && Minha(Vector3.UnitY)) Face(I(i, j, k), I(i - 1, j, k), I(i - 1, j, k - 1), I(i, j, k - 1), Vector3.UnitY * (aqui ? -lado : lado));
                    if (aqui != Campo[I(i, j, k + 1)] > 0 && Minha(Vector3.UnitZ)) Face(I(i, j, k), I(i - 1, j, k), I(i - 1, j - 1, k), I(i, j - 1, k), Vector3.UnitZ * (aqui ? -lado : lado));
                }
        return malha;

        void Face(int a, int b, int c, int d, Vector3 frente)
        {
            if (!tem[a] || !tem[b] || !tem[c] || !tem[d]) return;
            var plana = Vector3.Cross(pontos[c] - pontos[a], pontos[d] - pontos[b]);
            if (Vector3.Dot(plana, frente) < 0) plana = -plana;
            var eixo = Vector3.Abs(plana);
            malha.Quadro(P(a), P(b), P(c), P(d));

            // A textura é projetada pelo lado que a face mais olha.
            Malha.Ponto P(int n)
            {
                var m = pontos[n] + origem;
                var (uv, tangente) = eixo.Y >= eixo.X && eixo.Y >= eixo.Z ? (new Vector2(m.X, m.Z), Vector3.UnitX)
                    : eixo.X > eixo.Z ? (new Vector2(m.Z, -m.Y), Vector3.UnitZ) : (new Vector2(m.X, -m.Y), Vector3.UnitX);
                return new(pontos[n], normal(m, plana), tangente, uv / Textura);
            }
        }
    }

    /// A normal lisa do campo, ou a da face quando as duas discordam.
    public static Vector3 Normal(Func<float, float, float, float> campo, Vector3 m, Vector3 plana, float sentido)
    {
        const float e = 4;
        var g = sentido * new Vector3(campo(m.X + e, m.Y, m.Z) - campo(m.X - e, m.Y, m.Z), campo(m.X, m.Y + e, m.Z) - campo(m.X, m.Y - e, m.Z),
            campo(m.X, m.Y, m.Z + e) - campo(m.X, m.Y, m.Z - e));
        return g.LengthSquared() < 1e-6f || Vector3.Dot(g, plana) <= 0 ? Vector3.Normalize(plana) : Vector3.Normalize(g);
    }
}
