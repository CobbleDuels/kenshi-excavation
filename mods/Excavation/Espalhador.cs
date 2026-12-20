using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Population;

namespace Excavation;

/// Põe cavernas no mundo todo: o mapa é dividido em quadrados e dois em cada cinco ganham uma, sorteada quando a câmera se aproxima pela primeira vez
/// e guardada no save. O lugar é onde o relevo daquele bioma comporta a caverna, longe das cidades.
sealed class Espalhador(ModContext c, Trabalho trabalho, Func<Caverna, TerrainPatch> vala)
{
    const float Celula = 8000, Alcance = 9000, Margem = 900, DaCidade = 1500, EntreGrandes = 20000;
    const int Lados = (int)(WorldLayout.WorldSize / Celula) + 1;

    public Trabalho Trabalho => trabalho;

    Task? _procura;
    int _quadro;

    public void Quadro(Vector3 olho)
    {
        if (++_quadro % 30 != 0 || _procura is { IsCompleted: false } || trabalho.Dados is not { } dados) return;
        var feitas = trabalho.Celulas;
        (int Id, float Longe) melhor = (-1, Alcance);
        int raio = (int)(Alcance / Celula) + 1, cx = Indice(olho.X), cz = Indice(olho.Z);
        for (int z = cz - raio; z <= cz + raio; z++)
            for (int x = cx - raio; x <= cx + raio; x++)
            {
                if (x < 0 || z < 0 || x >= Lados || z >= Lados || feitas.Contains(z * Lados + x)) continue;
                var canto = Canto(x, z);
                float longe = Vector2.Distance(new(olho.X, olho.Z), Vector2.Clamp(new(olho.X, olho.Z), canto, canto + new Vector2(Celula)));
                if (longe < melhor.Longe) melhor = (z * Lados + x, longe);
            }
        if (melhor.Id < 0) return;
        _procura = Task.Run(() =>
        {
            Caverna? caverna = null;
            try { caverna = Procurar(dados, Canto(melhor.Id % Lados, melhor.Id / Lados), new(olho.X, olho.Z), trabalho.Refazer.Contains(melhor.Id)); }
            finally { c.Enqueue(new SemearCelula(melhor.Id, caverna, caverna is null ? null : vala(caverna)) { Tick = 0 }); }
        });
    }

    public static int Quadrado(Vector2 p) => Indice(p.Y) * Lados + Indice(p.X);

    static int Indice(float v) => (int)MathF.Floor((v + WorldLayout.WorldSize / 2f) / Celula);
    static Vector2 Canto(int x, int z) => new(x * Celula - WorldLayout.WorldSize / 2f, z * Celula - WorldLayout.WorldSize / 2f);

    /// Dá para chegar andando pela frente? Num platô ou no meio de um paredão nenhum rumo serve.
    bool Chega(Vector2 p, Vector2 frente)
    {
        for (int lado = -2; lado <= 2; lado++)
        {
            var rumo = Caverna.ParaFora(frente, lado * 0.4f);
            float antes = c.Terrain.HeightAt(p.X, p.Y);
            bool livre = true;
            for (float longe = 40; longe <= 1600 && livre; longe += 40)
            {
                float agora = c.Terrain.HeightAt(p.X + rumo.X * longe, p.Y + rumo.Y * longe);
                livre = MathF.Abs(agora - antes) < 26 && agora > 105;
                antes = agora;
            }
            if (livre) return true;
        }
        return false;
    }

    Caverna? Procurar(PopulationData dados, Vector2 canto, Vector2 olho, bool certa)
    {
        var r = new Random();
        if (!certa && r.Next(5) < 3) return null;
        int semente = r.Next(1, 1_000_000);
        var tipo = Excavation.Sortear(semente);
        // Os últimos pontos aceitam uma caverna pequena, que cabe em quase todo relevo.
        for (int i = 0; i < 90; i++)
        {
            var p = canto + new Vector2(Margem) + new Vector2(r.NextSingle(), r.NextSingle()) * (Celula - 2 * Margem);
            if (c.Terrain.HeightAt(p.X, p.Y) < 125 || Vector2.Distance(p, olho) < Margem) continue;
            if (dados.Sites.Any(s => Vector2.Distance(new(s.Position.X, s.Position.Z), p) < s.Town.Radius + DaCidade)) continue;
            // De frente para a subida mais forte: uma parede, quando há uma.
            var frente = Enumerable.Range(0, 12).Select(a => new Vector2(MathF.Cos(a * MathF.PI / 6), MathF.Sin(a * MathF.PI / 6)))
                .MaxBy(d => c.Terrain.HeightAt(p.X + d.X * 260, p.Y + d.Y * 260));
            if (!Chega(p, frente)) continue;
            var t = Moradores.Cabe(dados, p, i < 44 ? tipo : i < 68 ? Tipo.Esconderijo : Tipo.Vazia);
            // Base e ruína são raras: duas nunca ficam na mesma vizinhança.
            if (t is Tipo.Base or Tipo.Ruina && trabalho.Cavernas.Any(o => o.Tipo is Tipo.Base or Tipo.Ruina && Vector2.Distance(o.Boca, p) < EntreGrandes))
                t = Moradores.Cabe(dados, p, Tipo.Covil);
            var alvo = p + frente * 140;
            if (new Gerador(semente, t, c.Terrain.HeightAt).Gerar($"caverna-{semente}", new(p.X, 0, p.Y), new(alvo.X, 0, alvo.Y)) is { } caverna) return caverna;
        }
        return null;
    }
}
