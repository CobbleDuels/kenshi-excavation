using System.Numerics;
using System.Text;
using Meitou.Data.Ogre;

namespace Excavation;

/// Triângulos de uma superfície, gravados no formato .mesh do jogo (Ogre 1.8).
public sealed class Malha
{
    public readonly record struct Ponto(Vector3 P, Vector3 Normal, Vector3 Tangente, Vector2 Uv)
    {
        public static Ponto Entre(Ponto a, Ponto b, float t) => new(Vector3.Lerp(a.P, b.P, t), Vector3.Lerp(a.Normal, b.Normal, t),
            Vector3.Lerp(a.Tangente, b.Tangente, t), Vector2.Lerp(a.Uv, b.Uv, t));
    }

    readonly List<Ponto> _pontos = []; // três por triângulo

    public bool Vazia => _pontos.Count == 0;

    /// O triângulo fica de frente para o lado da normal.
    public void Triangulo(Ponto a, Ponto b, Ponto c)
    {
        var n = Vector3.Cross(b.P - a.P, c.P - a.P);
        if (n.LengthSquared() < 1e-4f) return;
        if (Vector3.Dot(n, a.Normal + b.Normal + c.Normal) < 0) (b, c) = (c, b);
        _pontos.AddRange([a, b, c]);
    }

    public void Quadro(Ponto a, Ponto b, Ponto c, Ponto d)
    {
        Triangulo(a, b, c);
        Triangulo(a, c, d);
    }

    /// Caixa virada para dentro, como as máscaras: começa em "inicio" e vai até "longe" na direção "frente".
    public static Malha Caixa(Vector2 inicio, Vector2 frente, float longe, float esquerda, float direita, float baixo, float cima)
    {
        var malha = new Malha();
        Vector2 lado = new(-frente.Y, frente.X);
        Vector3 meio = new Vector3(longe, (baixo + cima) / 2, (esquerda + direita) / 2), meia = new(longe / 2, (cima - baixo) / 2, (direita - esquerda) / 2);
        meio.X /= 2;
        for (int eixo = 0; eixo < 3; eixo++)
            for (int s = -1; s <= 1; s += 2)
            {
                Vector3 n = default, u = default, v = default;
                (n[eixo], u[(eixo + 1) % 3], v[(eixo + 2) % 3]) = (s, 1, 1);
                malha.Quadro(P(n - u - v), P(n + u - v), P(n + u + v), P(n - u + v));

                Ponto P(Vector3 canto) => new(No(meio + canto * meia) + new Vector3(inicio.X, 0, inicio.Y), No(-n), Vector3.UnitX, default);
            }
        return malha;

        Vector3 No(Vector3 p) => new(Mundo(p).X, p.Y, Mundo(p).Y);
        Vector2 Mundo(Vector3 p) => frente * p.X + lado * p.Z;
    }

    /// Um modelo do jogo.
    public static Malha Abrir(string arquivo)
    {
        var malha = new Malha();
        var ogre = OgreMeshReader.ReadFile(arquivo);
        foreach (var sub in ogre.SubMeshes)
        {
            if (sub.Operation != OgreOperationType.TriangleList || (sub.VertexData ?? ogre.SharedVertexData) is not { } v || v.ReadPositions() is not { } p) continue;
            float[]? n = v.Find(OgreVertexSemantic.Normal) is { } en ? v.ReadFloats(en) : null;
            var eu = v.Find(OgreVertexSemantic.TextureCoordinates);
            float[]? uv = eu is null ? null : v.ReadFloats(eu);
            int passo = eu?.Type.ComponentCount() ?? 2;
            var i = sub.Indices.Indices;
            for (int k = 0; k + 2 < i.Length; k += 3)
            {
                var face = Vector3.Cross(p[i[k + 1]] - p[i[k]], p[i[k + 2]] - p[i[k]]);
                if (face.LengthSquared() < 1e-9f) continue;
                for (int q = 0; q < 3; q++)
                {
                    int j = (int)i[k + q];
                    var normal = n is null ? Vector3.Normalize(face) : new Vector3(n[j * 3], n[j * 3 + 1], n[j * 3 + 2]);
                    var eixo = MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
                    malha._pontos.Add(new(p[j], normal, Vector3.Normalize(Vector3.Cross(eixo, normal)), uv is null ? default : new(uv[j * passo], uv[j * passo + 1])));
                }
            }
        }
        return malha;
    }

    /// Acrescenta outra malha, movida; "uv" repete a textura.
    public void Juntar(Malha outra, Matrix4x4 lugar, float uv = 1)
    {
        foreach (var p in outra._pontos)
            _pontos.Add(new(Vector3.Transform(p.P, lugar), Vector3.Normalize(Vector3.TransformNormal(p.Normal, lugar)),
                Vector3.Normalize(Vector3.TransformNormal(p.Tangente, lugar)), p.Uv * uv));
    }

    /// Só o que está onde "dentro" é positivo, cortado na divisa.
    public Malha Recortar(Func<Vector3, float> dentro)
    {
        var nova = new Malha();
        var poligono = new List<Ponto>(4);
        for (int i = 0; i < _pontos.Count; i += 3)
        {
            poligono.Clear();
            for (int k = 0; k < 3; k++)
            {
                Ponto a = _pontos[i + k], b = _pontos[i + (k + 1) % 3];
                float fa = dentro(a.P), fb = dentro(b.P);
                if (fa >= 0) poligono.Add(a);
                if (fa >= 0 != fb >= 0) poligono.Add(Ponto.Entre(a, b, Divisa(a.P, b.P, fa, fb)));
            }
            for (int k = 2; k < poligono.Count; k++) nova.Triangulo(poligono[0], poligono[k - 1], poligono[k]);
        }
        return nova;

        // O campo não é reto entre os dois pontos: aproxima aos poucos, senão a borda sai serrilhada.
        float Divisa(Vector3 a, Vector3 b, float fa, float fb)
        {
            float ta = 0, tb = 1;
            for (int n = 0; n < 5; n++)
            {
                float t = Math.Clamp(fa / (fa - fb), 0.05f, 0.95f) * (tb - ta) + ta, f = dentro(Vector3.Lerp(a, b, t));
                if (MathF.Abs(f) < 0.05f) return t;
                if (f >= 0 == fa >= 0) (ta, fa) = (t, f); else (tb, fb) = (t, f);
            }
            return ta + (tb - ta) * fa / (fa - fb);
        }
    }

    public void Gravar(string arquivo, string material)
    {
        const int porPonto = 44;
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var p in _pontos) (min, max) = (Vector3.Min(min, p.P), Vector3.Max(max, p.P));

        byte[] vertices = Bytes(w =>
        {
            foreach (var p in _pontos)
            {
                Vetor(w, p.P);
                Vetor(w, Vector3.Normalize(p.Normal));
                Vetor(w, Vector3.Normalize(p.Tangente));
                w.Write(p.Uv.X); w.Write(p.Uv.Y);
            }
        });
        byte[] geometria = Bytes(w =>
        {
            w.Write(_pontos.Count);
            Bloco(w, 0x5100, Bytes(d =>
            {
                Elemento(d, 2, 1, 0);  // posição
                Elemento(d, 2, 4, 12); // normal
                Elemento(d, 2, 9, 24); // tangente
                Elemento(d, 1, 7, 36); // textura
            }));
            Bloco(w, 0x5200, Bytes(b =>
            {
                b.Write((ushort)0); b.Write((ushort)porPonto);
                Bloco(b, 0x5210, vertices);
            }));
        });
        byte[] malha = Bytes(w =>
        {
            w.Write(false); // sem esqueleto
            Bloco(w, 0x4000, Bytes(s =>
            {
                Texto(s, material);
                s.Write(false); // vértices próprios
                s.Write(_pontos.Count);
                s.Write(true);  // índices de 32 bits
                for (int i = 0; i < _pontos.Count; i++) s.Write(i);
                Bloco(s, 0x5000, geometria);
                Bloco(s, 0x4010, [4, 0]); // lista de triângulos
            }));
            Bloco(w, 0x9000, Bytes(b =>
            {
                Vetor(b, min); Vetor(b, max);
                b.Write(MathF.Max(min.Length(), max.Length()));
            }));
        });
        File.WriteAllBytes(arquivo, Bytes(w =>
        {
            w.Write((ushort)0x1000);
            Texto(w, "[MeshSerializer_v1.8]");
            Bloco(w, 0x3000, malha);
        }));

        static void Elemento(BinaryWriter w, ushort tipo, ushort uso, ushort onde)
        {
            Bloco(w, 0x5110, Bytes(e => { e.Write((ushort)0); e.Write(tipo); e.Write(uso); e.Write(onde); e.Write((ushort)0); }));
        }
    }

    static byte[] Bytes(Action<BinaryWriter> escrever)
    {
        var m = new MemoryStream();
        escrever(new BinaryWriter(m));
        return m.ToArray();
    }

    static void Bloco(BinaryWriter w, ushort id, byte[] conteudo)
    {
        w.Write(id); w.Write(conteudo.Length + 6); w.Write(conteudo);
    }

    static void Texto(BinaryWriter w, string s) => w.Write(Encoding.ASCII.GetBytes(s + "\n"));

    static void Vetor(BinaryWriter w, Vector3 v) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }
}
