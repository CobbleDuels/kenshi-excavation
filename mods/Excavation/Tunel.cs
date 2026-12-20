using System.Numerics;

namespace Excavation;

/// A cavidade de uma obra que entra na montanha: arredondada por cima, piso reto, ponta em cúpula. É o que se vê;
/// o chão andável é a vala do TerrainPatch, escondida por Vista.
/// No plano da obra, X entra na montanha e Y é o lado.
/// Garganta é quanto a peça cavada a partir de uma caverna recua para dentro dela; null quando se entra por fora ou por outra peça.
public sealed record Tunel(Planta Planta, float Piso, float Fim, float? Garganta = null) : ICavidade
{
    public string Assinatura => $"{Planta} {Piso} {Fim} {Garganta}";
    public Vector3 Origem => new(Planta.Origem.X, Piso, Planta.Origem.Y);
    public float Alcance => Planta.Forma.Alcance + 20;
    public (float Min, float Max) Alturas => (Piso, Piso + 100);
    public float PisoEm(float x, float z) => Piso;
    public bool PertoDaBoca(Vector3 p) => true;

    const float AlturaMaxima = 54, Ponta = 24;
    const float CorteDoPiso = 0.55f;

    /// Antes da parede: até o ponto de terreno que a entrada rebaixou, ou meio passo quando não há entrada.
    public float Inicio => Planta.Forma.Inicio - (Planta.Recuo > 0 ? MathF.Max(Planta.Liga, 18) : 9) - (Garganta ?? 0);

    /// Nasce da parede de outra peça ou de uma caverna, e não do lado de fora?
    bool Presa => Planta.Liga > 0 || Garganta is not null;

    /// A mesma peça, recuada até ficar com a boca inteira dentro da caverna de onde sai, se sair de uma.
    public Tunel Sair(Caverna c)
    {
        const float maximo = 72;
        float largura = Secao(Planta.Forma.Inicio + 18).Largura * 0.7f;
        float? meio = null;
        for (float recuo = 0; recuo <= maximo; recuo += 6)
        {
            if (!Em(0)) continue;
            meio ??= recuo + 12;
            if (Em(largura) && Em(-largura)) return this with { Garganta = recuo + 6 };

            bool Em(float y)
            {
                var m = Planta.NoMapa(new(Inicio - recuo, y));
                return c.Campo(new(m.X, Piso + 12, m.Y)) > 0;
            }
        }
        return meio is { } g ? this with { Garganta = g } : this;
    }

    /// Meia largura e meia altura da seção naquela distância. Os cantos da forma ficam arredondados e a ponta fecha.
    public (float Largura, float Altura) Secao(float x)
    {
        const float canto = 18;
        float meia = 0, peso = 0;
        for (float d = -canto; d <= canto; d += 6)
        {
            float em = Math.Clamp(x + d, Planta.Forma.Inicio, Planta.Forma.Fim);
            meia += Planta.Forma.MeiaLarguraEm(em);
            peso++;
        }
        meia /= peso;
        // A largura no piso é a andável: o que se vê é onde se pisa.
        float largura = MathF.Max(Planta.Forma.RaioCirculo > 0 ? meia : (Andavel(meia) + 3) / MathF.Cos(MathF.Asin(CorteDoPiso)), 4);
        float falta = Math.Clamp((Fim - x) / Ponta, 0, 1);
        float ponta = MathF.Sqrt(MathF.Max(0, 1 - (1 - falta) * (1 - falta)));
        return (largura * ponta, MathF.Min(largura, AlturaMaxima) * ponta);
    }

    static float Meio(float altura) => CorteDoPiso * altura; // altura do centro acima do piso: o piso corta o círculo

    /// Até onde se anda para os lados: o terreno tem um ponto a cada 18, e a navegação para um ponto antes do fim da vala.
    public static float Andavel(float meiaLargura) => MathF.Floor((meiaLargura + 9.5f) / 18) * 18 - 18;

    /// Está sobre a planta do que já foi cavado?
    public bool NaPlanta(float x, float z)
    {
        var f = Planta.NaForma(x, z);
        return f.X > Inicio && f.X < Fim && MathF.Abs(f.Y) < Secao(f.X).Largura;
    }

    public float Teto(float x, float z)
    {
        float a = Secao(Planta.NaForma(x, z).X).Altura;
        return Piso + Meio(a) + a;
    }

    /// Positivo dentro da cavidade, aproximadamente em unidades.
    public float Dentro(Vector3 p)
    {
        var f = Planta.NaForma(p.X, p.Z);
        if (f.X <= Inicio || f.X >= Fim || p.Y < Piso - 1) return -1;
        var (l, a) = Secao(f.X);
        if (l < 1) return -1;
        float y = f.Y / l, h = (p.Y - Piso - Meio(a)) / a;
        return (1 - MathF.Sqrt(y * y + h * h)) * MathF.Min(l, a);
    }

    const float Celula = 6, AntesDaBoca = 12;

    /// Positivo dentro do vão, com as duas pontas em aberto só no que ainda não foi cavado. Só depende do ponto e da própria peça:
    /// vizinhas que fazem a conta no mesmo ponto chegam ao mesmo número, e é isso que fecha a emenda.
    float Campo(Vector2 f, (float Largura, float Altura) secao, float comeco, Vector3 m, bool piso = true)
    {
        var (l, a) = secao;
        float campo = Fim - f.X;
        if (l >= 0.5f)
        {
            float y = f.Y / l, h = (m.Y - Piso - Meio(a)) / a;
            float parede = (1 - MathF.Sqrt(y * y + h * h)) * MathF.Min(l, a);
            // As rugas só cavam para fora, para não tomar o lugar de quem anda rente à parede.
            if (parede is > -20 and < 20) parede += Rugas(m) * MathF.Min(1, l / 20);
            campo = MathF.Min(campo, parede);
        }
        else campo = MathF.Min(campo, -MathF.Abs(f.Y));
        campo = MathF.Min(campo, f.X - comeco);
        return piso ? MathF.Min(campo, m.Y - Piso) : campo;
    }

    public float Campo(Vector3 m)
    {
        var (f, secao) = Coluna(m.X, m.Z);
        return Campo(f, secao, Inicio, m);
    }

    static float Rugas(Vector3 m) => 1.5f + 0.9f * MathF.Sin(m.X * 0.11f + m.Y * 0.07f) * MathF.Sin(m.Z * 0.12f - m.Y * 0.09f)
        + 0.6f * MathF.Sin(m.X * 0.23f - m.Z * 0.19f + m.Y * 0.21f);

    /// Volume fechado que recorta o terreno.
    public Malha Mascara() => Esculpir([this], true);

    /// A rocha que se vê por dentro. Peças que se tocam são um vão só: cada uma desenha a parte da parede em que é a mais funda,
    /// na mesma grade, e as bordas coincidem ponto por ponto.
    public Malha Rocha(ICavidade[] vizinhos) => Esculpir([.. vizinhos.OfType<Tunel>().Append(this).OrderBy(t => t.Planta.Origem.X).ThenBy(t => t.Planta.Origem.Y)
        .ThenBy(t => t.Planta.Frente.X).ThenBy(t => t.Planta.Frente.Y).ThenBy(t => t.Piso).ThenBy(t => t.Fim)], false);

    Malha Esculpir(Tunel[] pecas, bool fechada)
    {
        // A boca de quem vem de fora fica aberta: passa um pouco e é cortada reta depois.
        float[] comecos = [.. pecas.Select(t => t.Inicio - (fechada || t.Presa ? 0 : AntesDaBoca))];
        int eu = Array.IndexOf(pecas, this);

        float lado = 0, alto = 0;
        for (float x = Inicio; x <= Fim; x += Celula) (lado, alto) = (MathF.Max(lado, Secao(x).Largura), MathF.Max(alto, Secao(x).Altura));
        Vector2 a = Planta.NoMapa(new(comecos[eu], -lado)), b = Planta.NoMapa(new(Fim, lado));
        Vector3 min = new(MathF.Min(a.X, b.X), Piso, MathF.Min(a.Y, b.Y)), max = new(MathF.Max(a.X, b.X), Piso + Meio(alto) + alto, MathF.Max(a.Y, b.Y));
        var inicio = new Vector3(Grade(min.X), Grade(min.Y), Grade(min.Z));
        var obra = new Escultura(inicio, Casas(max.X - inicio.X), Casas(max.Y - inicio.Y), Casas(max.Z - inicio.Z), Celula);

        obra.Preencher((x, z) =>
        {
            var p = new Vector3(x, 0, z);
            var colunas = new (Vector2 F, (float, float) Secao)[pecas.Length];
            for (int i = 0; i < pecas.Length; i++) colunas[i] = pecas[i].Coluna(x, z);
            return y =>
            {
                float maior = float.MinValue;
                for (int i = 0; i < pecas.Length; i++) maior = MathF.Max(maior, pecas[i].Campo(colunas[i].F, colunas[i].Secao, comecos[i], p with { Y = y }));
                return maior;
            };
        });
        if (fechada) return obra.Malha(Origem, true, (_, plana) => plana);

        var malha = obra.Malha(Origem, true, Normal, m => MaisFunda(m) == eu);
        return Presa ? malha : malha.Recortar(p => Planta.NaForma(p.X + Origem.X, p.Z + Origem.Z).X - Inicio);

        static float Grade(float v) => (MathF.Floor(v / Celula) - 3) * Celula;
        static int Casas(float v) => (int)MathF.Ceiling(v / Celula) + 5;

        float De(int i, Vector3 m, bool piso)
        {
            var (f, secao) = pecas[i].Coluna(m.X, m.Z);
            return pecas[i].Campo(f, secao, comecos[i], m, piso);
        }

        int MaisFunda(Vector3 m)
        {
            int qual = 0;
            float maior = float.MinValue;
            for (int i = 0; i < pecas.Length; i++)
                if (De(i, m, true) is var d && d > maior) (qual, maior) = (i, d);
            return qual;
        }

        Vector3 Normal(Vector3 m, Vector3 plana) => plana.Y > 0.7f * plana.Length() ? Vector3.UnitY : Escultura.Normal((x, y, z) =>
        {
            float maior = float.MinValue;
            for (int i = 0; i < pecas.Length; i++) maior = MathF.Max(maior, De(i, new(x, y, z), false));
            return maior;
        }, m, plana, 1);
    }

    (Vector2 F, (float, float) Secao) Coluna(float x, float z)
    {
        var f = Planta.NaForma(x, z);
        return (f, Secao(f.X));
    }

    public (Vector2 Ponto, Vector2 Frente) Parede => (Planta.NoMapa(new(Inicio, 0)), Planta.Frente);
    public (Vector2 Ponto, Vector2 Frente)? Entrada => Presa ? null : Parede;

    public IEnumerable<Vector2> Cantos
    {
        get
        {
            var f = Planta.Forma;
            float lado = (f.RaioCirculo > 0 ? f.RaioCirculo : f.Caixas.Max(c => c.MeiaLargura)) + 24;
            foreach (float x in (float[])[Inicio, f.Fim])
                foreach (float y in (float[])[-lado, lado]) yield return Planta.NoMapa(new(x, y));
        }
    }
}
