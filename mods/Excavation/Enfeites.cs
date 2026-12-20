using System.Numerics;
using Meitou.Data.Ogre;
using Meitou.Game.Rendering.Objects;

namespace Excavation;

/// O que tira a cara de túnel da caverna: pedras, estalactites, raízes e ossos, sorteados pela semente dela.
/// As formas são do jogo; são copiadas para uma malha por textura e lado, porque malha solta de mod sai sem textura.
public static class Enfeites
{
    public readonly record struct Parte(Malha Malha, string Material, bool Dentro);

    public const string Ossos = "skeleton.dds|vurt_rib_n.dds", Soltos = "BoneLoop_DIF_WHITE.dds|BoneLoop_NML.dds", Arvores = "TreesAtlas01.dds|TreesAtlas01_N.dds|recorte",
        Concreto = "Concrete_Damaged_DIF.dds|Concrete_Damaged_NML.dds", Metal = "OutpostParts_Non-Concrete_DIF.dds|OutpostParts_Non-Concrete_NML.dds",
        Raizes = "RootCluster_DIF.dds|RootCluster_NML.dds|recorte";

    static readonly string[] Pedras = ["01", "04", "05", "06", "11", "12", "14", "big08", "big09", "big10", "big13"];
    static readonly string[] Seixos = ["02", "03", "16", "17", "small18", "small19", "small20", "small21"];
    static readonly Dictionary<string, Malha> Modelos = [];

    /// "cavado" diz se ali, com aquela folga, o jogador já abriu espaço: o que havia saiu junto com a pedra.
    public static Parte[] De(Caverna c, Func<float, float, float> terreno, string pasta, string penhasco, Func<Vector3, float, bool> cavado)
    {
        var r = new Random(c.Semente * 31 + 7);
        var partes = new Dictionary<(string, bool), Malha>();
        Vector2 frente = c.Frente, lado = new(-frente.Y, frente.X);
        float plano = MathF.Max(c.Recuo - 18, 0);

        float altura(float x, float z) => c.Solo(x, z, terreno);

        Corredores();
        Salas();
        Da(penhasco, false).Juntar(c.Afloramento(altura), Matrix4x4.Identity);
        RaizesNaBoca();
        Arredores();
        if (c.Tipo == Tipo.Ruina) Destrocos();
        return [.. partes.Where(p => !p.Value.Vazia).Select(p => new Parte(p.Value, p.Key.Item1, p.Key.Item2))];

        void Corredores()
        {
            foreach (var t in c.Trechos)
            {
                var ab = t.B - t.A;
                float comprimento = ab.Length();
                if (comprimento < 5) continue;
                Vector2 d = ab / comprimento, n = new(-d.Y, d.X);
                for (float s = Entre(0, 14); s < comprimento; s += Entre(12, 26))
                    for (int l = -1; l <= 1; l += 2)
                    {
                        var p = t.A + d * s;
                        if (c.ParaDentro(p.X, p.Y) < plano + 12 || Parede(p, n * l, 1.5f * MathF.Max(t.LarguraA, t.LarguraB)) is not { } parede) continue;
                        NaParede(parede, n * l);
                    }
            }
        }

        void Salas()
        {
            foreach (var (sala, raio) in c.Salas.Zip(c.Raios))
            {
                var centro = new Vector2(sala.X, sala.Z);
                float vezes = raio / 80;
                for (float a = Entre(0, 0.3f); a < MathF.Tau; a += Entre(0.12f, 0.3f) / vezes)
                    if (Parede(centro, Para(a), raio * 1.6f + 30) is { } parede) NaParede(parede, Para(a));
                for (int i = (int)(r.Next(5, 10) * vezes * vezes); i > 0; i--)
                {
                    var p = centro + Para(Entre(0, MathF.Tau)) * Entre(0, raio * 0.95f);
                    if (c.Folga(p.X, p.Y) > 14) Pingentes(p, 30);
                }
                for (int i = (int)(14 * vezes); i > 0; i--) Seixo(centro + Para(Entre(0, MathF.Tau)) * Entre(raio * 0.3f, raio), true);
            }

            var funda = c.Salas.MaxBy(s => Vector2.DistanceSquared(new(s.X, s.Z), c.Boca));
            if (c.Tipo is Tipo.Covil or Tipo.Vazia) Ossada(new(funda.X, funda.Z), 50);
            Ossada(new(c.Beco.X, c.Beco.Z), 12);
        }

        /// Pedra encostada, às vezes com estalagmite, coluna ou pingentes junto.
        void NaParede(Vector2 parede, Vector2 paraFora)
        {
            float sorte = r.NextSingle(), piso = c.PisoEm(parede.X, parede.Y);
            if (sorte < 0.55f)
            {
                float e = Entre(1f, 2.6f);
                Por(Pedra(Pedras), penhasco, true, No(parede + paraFora * Entre(1, 8), piso + Entre(-2, 4) * e), e, Giro());
                if (r.Next(2) == 0) Por(Pedra(Pedras), penhasco, true, No(parede - paraFora * 4 + Girar(paraFora) * Entre(-22, 22), piso), e * 0.5f, Giro());
            }
            else if (sorte < 0.7f)
                for (int i = r.Next(1, 4); i > 0; i--)
                {
                    var p = parede + Girar(paraFora) * Entre(-14, 14) + paraFora * Entre(-5, 4);
                    float alto = Entre(8, 30);
                    Cone(No(p, c.PisoEm(p.X, p.Y) - 3), alto, 3 + alto * 0.17f);
                }
            else if (sorte < 0.78f && c.TetoEm(parede.X - paraFora.X * 3, parede.Y - paraFora.Y * 3) is { } teto && teto - piso < 110)
            {
                float alto = teto - piso, grossa = Entre(6, 11);
                var p = parede + paraFora * 2;
                Cone(No(p, piso - 3), alto * 0.62f, grossa);
                Cone(No(p, teto + 4), -alto * 0.62f, grossa);
            }
            var perto = parede - paraFora * Entre(6, 26);
            if (r.Next(2) == 0) Pingentes(perto, 12);
            for (int i = r.Next(0, 4); i > 0; i--) Seixo(parede - paraFora * Entre(2, 20) + Girar(paraFora) * Entre(-12, 12), true);
        }

        void Pingentes(Vector2 p, float raio)
        {
            for (int i = r.Next(2, 6); i > 0; i--)
            {
                var q = p + Para(Entre(0, MathF.Tau)) * Entre(0, raio);
                if (c.ParaDentro(q.X, q.Y) < plano + 25 || c.Folga(q.X, q.Y) < 3 || c.TetoEm(q.X, q.Y) is not { } teto) continue;
                float cabe = teto - c.PisoEm(q.X, q.Y) - 34, alto = MathF.Min(Entre(6, 34), cabe);
                if (alto > 5) Cone(No(q, teto + 3), -alto, 2.5f + alto * 0.15f);
            }
        }

        void Seixo(Vector2 p, bool dentro)
        {
            float y;
            if (dentro)
            {
                if (c.ParaDentro(p.X, p.Y) < plano + 4 || c.Folga(p.X, p.Y) < -4) return;
                y = c.PisoEm(p.X, p.Y);
            }
            else y = altura(p.X, p.Y);
            Por(Pedra(Seixos), penhasco, dentro, No(p, y), Entre(0.6f, 2f), Giro());
        }

        void Ossada(Vector2 onde, float raio)
        {
            Osso("foliage/rocks/skeleton.mesh", Ossos, onde, raio, Entre(0.5f, 0.8f), 3);
            Osso("foliage/rocks/ribcage.mesh", Ossos, onde, raio, Entre(0.5f, 0.9f), 8);
            for (int i = 12; i > 0; i--) Osso($"newland/Assets/Things/Foliage_BoneSET_{r.Next(1, 13):00}.mesh", Soltos, onde, raio + 18, Entre(0.7f, 1.5f), 1);
        }

        void Osso(string modelo, string material, Vector2 onde, float raio, float escala, float acima)
        {
            var p = onde + Para(Entre(0, MathF.Tau)) * Entre(0, raio);
            if (c.Folga(p.X, p.Y) < 4) p = onde;
            var deitado = Alinhar(c.NormalDoPiso(p.X, p.Y)) is var q ? q * Quaternion.CreateFromAxisAngle(Vector3.UnitY, Entre(0, MathF.Tau)) : q;
            Por(Modelo(modelo), material, true, No(p, c.PisoEm(p.X, p.Y) + acima * escala), escala, deitado);
        }

        /// Raízes saindo do teto, logo depois da entrada.
        void RaizesNaBoca()
        {
            float meia = c.Trechos[0].LarguraA;
            for (int i = r.Next(3, 6); i > 0; i--)
            {
                var p = c.Boca + frente * (plano + Entre(8, 70)) + lado * Entre(-0.6f, 0.6f) * meia;
                if (c.TetoEm(p.X, p.Y) is { } teto)
                    Por(Modelo("newland/Assets/Plants/RootTuft01.mesh"), Raizes, true, No(p, teto + 2), Entre(0.18f, 0.3f),
                        Quaternion.CreateFromAxisAngle(Vector3.UnitY, Entre(0, MathF.Tau)));
            }
        }

        void Arredores()
        {
            // Entulho atravessado onde a luz de fora acaba, para o chão não mudar numa linha reta.
            for (int i = r.Next(12, 18); i > 0; i--)
            {
                var p = c.Boca + frente * (plano + Entre(-12, 14)) + lado * Entre(-1.05f, 1.05f) * c.Trechos[0].LarguraA;
                bool dentro = c.ParaDentro(p.X, p.Y) > plano;
                if (r.Next(3) == 0) Seixo(p, dentro);
                else
                {
                    float e = Entre(0.15f, 0.5f);
                    Por(Pedra(Pedras), penhasco, dentro, No(p, (dentro ? c.PisoEm(p.X, p.Y) : altura(p.X, p.Y)) - 2 * e), e, Giro());
                }
            }
            // Pedras que rolaram, meio enterradas e em tamanhos bem diferentes, e cascalho na rampa.
            for (int i = r.Next(5, 10); i > 0; i--)
            {
                var p = c.Boca + frente * Entre(-70, plano + 10) + lado * ((r.Next(2) * 2 - 1) * (c.Trechos[0].LarguraA + Entre(14, 90)));
                float sorte = r.NextSingle(), e = 0.4f + 2.2f * sorte * sorte * sorte;
                Por(Pedra(Pedras), penhasco, false, No(p, altura(p.X, p.Y) - 3 * e), e, Giro());
                for (int n = r.Next(0, 4); n > 0; n--) Seixo(p + Para(Entre(0, MathF.Tau)) * Entre(6, 20) * e, false);
            }
            for (int i = r.Next(10, 18); i > 0; i--) Seixo(c.Boca + frente * Entre(0, plano) + lado * Entre(-1, 1) * c.Trechos[0].LarguraA, false);
            for (int i = 24; i > 0; i--) Seixo(c.Boca + Para(Entre(0, MathF.Tau)) * Entre(20, 150), false);
            for (int i = r.Next(2, 4); i > 0; i--)
            {
                var p = c.Boca + frente * Entre(-90, plano * 0.6f) + lado * ((r.Next(2) * 2 - 1) * Entre(90, 150));
                Por(Modelo($"foliage/Trees/deadtree0{r.Next(1, 3)}.mesh"), Arvores, false, No(p, altura(p.X, p.Y) - 2), Entre(1.4f, 2.4f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, Entre(0, MathF.Tau)));
            }
            var osso = c.Boca - frente * Entre(10, 60) + lado * ((r.Next(2) * 2 - 1) * Entre(55, 85));
            Por(Modelo("foliage/rocks/ribcage.mesh"), Ossos, false, No(osso, altura(osso.X, osso.Y) + 4), Entre(0.7f, 1.1f),
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, Entre(0, MathF.Tau)));
        }

        /// Pedaços de concreto e metal do mundo antigo, encostados nas paredes do salão.
        void Destrocos()
        {
            int maior = Array.IndexOf(c.Raios, c.Raios.Max());
            var centro = new Vector2(c.Salas[maior].X, c.Salas[maior].Z);
            for (float a = Entre(0, 0.3f); a < MathF.Tau; a += Entre(0.25f, 0.5f))
            {
                if (Parede(centro, Para(a), 400) is not { } parede) continue;
                bool metal = r.Next(3) == 0;
                int qual = metal ? 1 : r.Next(1, 12);
                float e = qual is 1 or 3 ? Entre(0.35f, 0.6f) : Entre(0.6f, 1.1f);
                var p = parede - Para(a) * Entre(0, 12);
                Por(Modelo(metal ? "newland/Assets/Buildings/Outpost01_RUIN_METAL_Junk01.mesh" : $"newland/Assets/Buildings/Outpost01_RUIN_CONCRETE_Junk{qual:00}.mesh"),
                    metal ? Metal : Concreto, true, No(p, c.PisoEm(p.X, p.Y) + Entre(4, 16)), e, Giro());
            }
        }

        /// Primeiro ponto, indo de dentro para fora, em que a planta acaba. null onde há uma passagem.
        Vector2? Parede(Vector2 de, Vector2 d, float ate)
        {
            for (float s = 0; s < ate; s += 4)
                if (c.Folga(de.X + d.X * s, de.Y + d.Y * s) <= 0) return de + d * s;
            return null;
        }

        void Cone(Vector3 pe, float alto, float raio)
        {
            const int lados = 7, aneis = 6;
            var malha = Da(penhasco, true);
            float torto = Entre(0, MathF.Tau), gira = Entre(0, MathF.Tau);
            var pontos = new Vector3[(aneis + 1) * lados];
            for (int j = 0; j <= aneis; j++)
            {
                float t = j / (float)aneis, grossura = raio * MathF.Pow(1 - t, 0.8f) * Entre(0.85f, 1.15f) + 0.15f;
                var meio = pe + new Vector3(MathF.Cos(torto) * raio * 0.5f * t * t, alto * t, MathF.Sin(torto) * raio * 0.5f * t * t);
                for (int i = 0; i < lados; i++)
                {
                    var d = Para(gira + i * MathF.Tau / lados) * grossura * Entre(0.8f, 1.2f);
                    pontos[j * lados + i] = meio + new Vector3(d.X, 0, d.Y);
                }
            }
            if (cavado(pe + new Vector3(0, alto * 0.2f, 0), raio) || cavado(pe + new Vector3(0, alto * 0.7f, 0), raio)) return;
            for (int j = 0; j < aneis; j++)
                for (int i = 0; i < lados; i++)
                {
                    int k = (i + 1) % lados;
                    malha.Quadro(P(j, i), P(j, k), P(j + 1, k), P(j + 1, i));

                    Malha.Ponto P(int anel, int n)
                    {
                        var m = pontos[anel * lados + n];
                        var fora = m - pe;
                        var normal = Vector3.Normalize(new Vector3(fora.X, 0, fora.Z) + new Vector3(0.001f, MathF.Sign(alto) * 0.2f, 0));
                        float volta = (n < i ? n + lados : n) / (float)lados;
                        return new(m - c.Origem, normal, Vector3.Normalize(new(-normal.Z, 0, normal.X)), new(volta * raio * 6 / 140, -m.Y / 140));
                    }
                }
        }

        void Por(Malha modelo, string material, bool dentro, Vector3 onde, float escala, Quaternion giro)
        {
            if (dentro && cavado(onde + new Vector3(0, 6, 0), material == penhasco ? 14 * escala : 6)) return;
            Da(material, dentro).Juntar(modelo, Matrix4x4.CreateScale(escala) * Matrix4x4.CreateFromQuaternion(giro) * Matrix4x4.CreateTranslation(onde - c.Origem),
                material == penhasco ? escala * 0.35f : 1);
        }

        Malha Da(string material, bool dentro) => partes.TryGetValue((material, dentro), out var m) ? m : partes[(material, dentro)] = new();
        Malha Pedra(string[] quais) => Modelo($"newland/Assets/Rocks/Boulder{quais[r.Next(quais.Length)]}.mesh");
        Malha Modelo(string nome) => Modelos.TryGetValue(nome, out var m) ? m : Modelos[nome] = Malha.Abrir(Path.Combine(pasta, nome));
        Quaternion Giro() => Quaternion.CreateFromYawPitchRoll(Entre(0, MathF.Tau), Entre(-0.6f, 0.6f), Entre(-0.6f, 0.6f));
        float Entre(float a, float b) => a + (b - a) * r.NextSingle();
    }

    static Vector3 No(Vector2 p, float y) => new(p.X, y, p.Y);
    static Vector2 Para(float a) => new(MathF.Cos(a), MathF.Sin(a));
    static Vector2 Girar(Vector2 d) => new(-d.Y, d.X);

    static Quaternion Alinhar(Vector3 normal)
    {
        var eixo = Vector3.Cross(Vector3.UnitY, normal);
        return eixo.Length() < 1e-4f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.Normalize(eixo), MathF.Acos(Math.Clamp(normal.Y, -1, 1)));
    }
}
