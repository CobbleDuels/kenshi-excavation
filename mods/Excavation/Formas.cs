using System.Numerics;

namespace Excavation;

/// Retângulo no plano da forma: X é "para a frente" a partir da entrada, Y é "para o lado". Unidades do jogo (10 = 1 m).
public readonly record struct Caixa(float X0, float X1, float MeiaLargura);

/// Uma forma é a união de caixas, ou um círculo quando há raio. Os tamanhos são múltiplos de 18, o passo do terreno.
public sealed record Forma(string Nome, Caixa[] Caixas, float RaioCirculo = 0, float Escala = 1)
{
    public static readonly Forma[] Todas =
    [
        new("Pick hit", [], 36),                                    // 7 m: um golpe, onde apontar
        new("Tunnel", [new(0, 288, 45)]),                              // 9 m de largura, 29 m de fundo
        new("Round room", [], 90),                                       // 18 m de diâmetro
        new("Square room", [new(0, 162, 81)]),                      // 16 x 16 m
        new("Small house", [new(0, 162, 45), new(162, 306, 81)]),         // corredor de 9 m de largura e sala de 14 x 16 m
    ];

    /// A rampa não está na lista: o comprimento é o que o jogador apontar.
    public const string NomeDaRampa = "Ramp";
    public static Forma Rampa(float comprimento) => new(NomeDaRampa, [new(0, comprimento, 45)]);

    const float Passagem = 27; // meia largura mínima para alguém andar lá dentro

    public Forma Escalar(float e) => new(Nome, [.. Caixas.Select(c => new Caixa(c.X0 * e, c.X1 * e, MathF.Max(c.MeiaLargura * e, Passagem)))],
        RaioCirculo == 0 ? 0 : MathF.Max(RaioCirculo * e, Passagem), e);

    // Folga pequena: pontos exatamente na borda entram dos dois lados, e a forma sai simétrica.
    const float Folga = 0.5f;

    /// "largura" alarga a forma para os lados.
    public bool Contem(Vector2 p, float largura = 0)
    {
        if (RaioCirculo > 0) return p.Length() <= RaioCirculo + largura + Folga;
        foreach (var c in Caixas)
            if (p.X >= c.X0 - Folga && p.X <= c.X1 + Folga && MathF.Abs(p.Y) <= c.MeiaLargura + largura + Folga) return true;
        return false;
    }

    /// Meia largura da forma naquela distância da entrada (0 fora dela).
    public float MeiaLarguraEm(float x)
    {
        if (RaioCirculo > 0) return MathF.Sqrt(MathF.Max(0, RaioCirculo * RaioCirculo - x * x));
        float meia = 0;
        foreach (var c in Caixas)
            if (x >= c.X0 - Folga && x <= c.X1 + Folga) meia = MathF.Max(meia, c.MeiaLargura);
        return meia;
    }

    /// Como aparece no painel: largura e fundo em metros.
    public string Medidas => RaioCirculo > 0 ? FormattableString.Invariant($"{RaioCirculo / 5:0.#} m across")
        : FormattableString.Invariant($"{Caixas.Max(c => c.MeiaLargura) / 5:0} x {Fim / 10:0} m");

    public float Alcance => RaioCirculo > 0 ? RaioCirculo : Caixas.Max(c => new Vector2(c.X1, c.MeiaLargura).Length());

    public float Inicio => RaioCirculo > 0 ? -RaioCirculo : 0;

    /// Quanto da frente de um círculo fica para fora da parede em que ele nasce, para a passagem ter largura.
    public float ParaFora => MathF.Round(RaioCirculo * 0.6f / 18) * 18;
    public float Fim => RaioCirculo > 0 ? RaioCirculo : Caixas.Max(c => c.X1);
}

/// A forma posta no mapa: origem presa ao passo do terreno e frente presa a um dos 4 lados, para as paredes saírem retas.
/// Recuo é quanto a obra começa antes da parede, para a entrada ficar no nível do chão de fora.
/// Liga é maior que zero na peça que nasce da parede de outra: quanto o desenho dela entra na vizinha, para as duas virarem um vão só.
public readonly record struct Planta(Forma Forma, Vector2 Origem, Vector2 Frente, float Recuo = 0, float Liga = 0)
{
    /// Onde a peça encontra a parede da vizinha.
    public float Soleira => Liga > 0 ? -Forma.ParaFora : Forma.Inicio;

    /// O ponto do mapa, já na vizinha, por onde se chega a uma peça ligada.
    public Vector2 Acesso => NoMapa(new(Soleira - 12, 0));

    Vector2 Lado => new(-Frente.Y, Frente.X);

    public Vector2 NaForma(float x, float z)
    {
        var p = new Vector2(x, z) - Origem;
        return new(Vector2.Dot(p, Frente), Vector2.Dot(p, Lado));
    }

    public bool Contem(float x, float z) => Forma.Contem(NaForma(x, z));

    public Vector2 NoMapa(Vector2 p) => Origem + Frente * p.X + Lado * p.Y;

    /// O lado do mapa mais próximo da direção personagem -> alvo.
    public static Vector2 FrentePara(Vector3 de, Vector3 alvo)
    {
        float x = alvo.X - de.X, z = alvo.Z - de.Z;
        return MathF.Abs(x) >= MathF.Abs(z) ? new(x < 0 ? -1 : 1, 0) : new(0, z < 0 ? -1 : 1);
    }
}
