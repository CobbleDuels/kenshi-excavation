using System.Numerics;

namespace Excavation;

/// Como uma forma nova gruda na parede de outra: mesmo piso, de frente para fora da parede apontada.
public static class Encaixe
{
    const float Longe = 110, Dentro = 45; // a que distância da parede o cursor ainda a escolhe, por fora e por dentro

    /// A parede mais perto de um ponto do mapa, e a planta da forma nova saindo dela. null: longe de todas.
    public static (Planta Planta, float Distancia)? Achar(Obra vizinha, Vector2 ponto, Forma nova, Func<Vector2, Vector2> naGrade)
    {
        var a = vizinha.Planta;
        var f = a.Forma;
        var p = a.NaForma(ponto.X, ponto.Y);
        float meia = nova.RaioCirculo > 0 ? nova.RaioCirculo * 0.8f : nova.MeiaLarguraEm(0); // meia largura da passagem
        (Planta Planta, float Distancia)? melhor = null;

        if (f.RaioCirculo > 0)
        {
            float maximo = f.RaioCirculo * 0.9f;
            foreach (var fora in (Vector2[])(vizinha.ParaBaixo ? [new(1, 0), new(0, 1), new(0, -1), new(-1, 0)] : [new(1, 0), new(0, 1), new(0, -1)]))
                Tentar(fora, -maximo, maximo, s => MathF.Sqrt(f.RaioCirculo * f.RaioCirculo - MathF.Pow(MathF.Min(MathF.Abs(s) + meia, maximo), 2)), 27);
        }
        else
        {
            foreach (var c in f.Caixas)
                foreach (float lado in (float[])[1, -1])
                    Tentar(new(0, lado), c.X0, c.X1, _ => c.MeiaLargura, Math.Clamp(c.MeiaLargura * 0.6f, 27, 45));
            Tentar(new(1, 0), -f.Caixas[^1].MeiaLargura, f.Caixas[^1].MeiaLargura, _ => f.Fim, 27);
            // Um poço não tem boca: o quarto lado também é parede.
            if (vizinha.ParaBaixo) Tentar(new(-1, 0), -f.Caixas[0].MeiaLargura, f.Caixas[0].MeiaLargura, _ => -f.Inicio, 27);
        }
        return melhor;

        void Tentar(Vector2 fora, float de, float ate, Func<float, float> parede, float liga)
        {
            Vector2 aolongo = new(fora.Y == 0 ? 0 : 1, fora.Y == 0 ? 1 : 0);
            float s = Vector2.Dot(p, aolongo);
            if (s < de - 20 || s > ate + 20) return;
            bool cabe = ate - de > 2 * meia;
            s = cabe ? Math.Clamp(s, de + meia, ate - meia) : (de + ate) / 2;
            float distancia = Vector2.Dot(p, fora) - parede(s);
            if (distancia is > Longe or < -Dentro || melhor is { } m && MathF.Abs(distancia) >= m.Distancia) return;
            // Um pouco para dentro da vizinha: a grade do terreno arredonda, e as duas têm de se tocar.
            var origem = naGrade(a.NoMapa(fora * (parede(s) - 10) + aolongo * s));
            var frente = a.NoMapa(fora) - a.Origem;
            frente = new(MathF.Round(frente.X), MathF.Round(frente.Y));
            melhor = (new(nova, origem + frente * nova.ParaFora, frente, 0, ate - de >= 2 * meia - 1 ? liga : 18), MathF.Abs(distancia));
        }
    }

    /// Onde o raio do cursor toca o plano do piso desta obra.
    public static Vector2? NoPiso(Obra o, Vector3 olho, Vector3 rumo)
    {
        float t = (o.Piso - olho.Y) / rumo.Y;
        return t is > 0 and < 20000 ? new(olho.X + rumo.X * t, olho.Z + rumo.Z * t) : null;
    }
}
