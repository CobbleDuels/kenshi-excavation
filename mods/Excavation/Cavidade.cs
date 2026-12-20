using System.Numerics;

namespace Excavation;

/// Um vazio embaixo da montanha: o que a obra já abriu ou uma caverna. Vista desenha e faz câmera, cliques e luz seguirem este volume.
public interface ICavidade
{
    /// Muda quando o desenho precisa ser refeito.
    string Assinatura { get; }

    /// As malhas são relativas a este ponto.
    Vector3 Origem { get; }
    float Alcance { get; }
    (float Min, float Max) Alturas { get; }

    /// Positivo dentro, aproximadamente em unidades.
    float Dentro(Vector3 p);
    /// Como Dentro, mas sem saltos e contando o piso: zero é a superfície que se vê, inclusive o chão.
    float Campo(Vector3 m);
    bool NaPlanta(float x, float z);
    float PisoEm(float x, float z);
    float Teto(float x, float z);
    Vector3 NormalDoPiso(float x, float z) => Vector3.UnitY;

    /// Perto da superfície, onde a rocha de dentro precisa ser aparada pelo terreno?
    bool PertoDaBoca(Vector3 p);

    /// Volume fechado que recorta o terreno.
    Malha Mascara();

    /// O recorte para quando o olho está dentro: uma caixa da boca para o fundo. Com as curvas do volume, um raio que sai e volta a entrar
    /// faria o jogo recortar só a partir da volta, e as pedras do mapa que estão dentro da montanha apareceriam.
    Malha MascaraDeDentro(ICavidade[] grupo)
    {
        // Só a máscara que segura o olho é desenhada: ela tem de cobrir tudo o que se alcança com a vista, a partir da boca do conjunto.
        var (inicio, frente) = Entrada ?? grupo.FirstOrDefault(c => c.Entrada is not null)?.Entrada ?? Parede;
        var lado = new Vector2(-frente.Y, frente.X);
        float longe = 0, esquerda = 0, direita = 0, baixo = Alturas.Min, cima = Alturas.Max;
        foreach (var c in grupo)
        {
            (baixo, cima) = (MathF.Min(baixo, c.Alturas.Min), MathF.Max(cima, c.Alturas.Max));
            foreach (var p in c.Cantos)
            {
                float aoLado = Vector2.Dot(p - inicio, lado);
                longe = MathF.Max(longe, Vector2.Dot(p - inicio, frente));
                (esquerda, direita) = (MathF.Min(esquerda, aoLado), MathF.Max(direita, aoLado));
            }
        }
        return Malha.Caixa(inicio - new Vector2(Origem.X, Origem.Z), frente, longe + 20, esquerda - 20, direita + 20, baixo - 30 - Origem.Y, cima + 10 - Origem.Y);
    }

    /// Por onde se vem de fora e para que lado se entra; null na peça que nasce de outra.
    (Vector2 Ponto, Vector2 Frente)? Entrada { get; }

    /// O mesmo para qualquer peça, mesmo a que nasce de outra.
    (Vector2 Ponto, Vector2 Frente) Parede { get; }

    /// Pontos do mapa que cercam a peça inteira, depois de pronta.
    IEnumerable<Vector2> Cantos { get; }

    /// A rocha que se vê por dentro.
    Malha Rocha(ICavidade[] vizinhos);
}
