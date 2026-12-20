using System.Numerics;
using Meitou.Data.World;

namespace Excavation;

/// Um pedaço reto da caverna; corredores curvos são vários em sequência, e uma sala é um pedaço curto e largo.
public readonly record struct Trecho(Vector2 A, Vector2 B, float PisoA, float PisoB, float LarguraA, float LarguraB, float AlturaA, float AlturaB);

/// Uma caverna inteira como um volume só: os trechos se fundem, então curvas, salas e bifurcações não têm emenda.
/// "Altura" é meia altura da seção, como em Tunel: o teto fica a 1,55 dela.
public enum Tipo : byte { Covil, Vazia, Esconderijo, Base, Ruina }

/// "Ronda" anda entre as salas; os outros ficam de guarda onde estão.
public sealed record Grupo(string Etiqueta, string Comportamento, bool Ronda) { public int Pelotao = -1, Esquadrao = -1, Faltas; public bool Procurado; }

public sealed class Caverna : ICavidade
{
    const float Celula = 8, Corte = 0.55f, Fusao = 7, Margem = 16;
    static readonly float NoPiso = MathF.Sqrt(1 - Corte * Corte);

    public string Id { get; }
    public int Semente { get; }
    public Trecho[] Trechos { get; }
    public Vector2 Boca { get; }   // no nível do chão de fora
    public Vector2 Frente { get; } // para dentro da montanha
    public float Recuo { get; }    // da boca até onde a rocha começa a cobrir

    public Tipo Tipo { get; init; }
    public bool Povoada { get; set; }

    /// Os grupos que moram aqui, pelo id do pelotão.
    public List<Grupo> Grupos { get; } = [];

    /// Quem mora aqui agora; vazio, ninguém.
    public string Quem = "";
    public bool Bicho;

    /// O que o jogador sabe dela: null, não a achou; "?", só viu a entrada; vazio, ninguém; senão, quem viu da última vez.
    public string? Sabe;

    /// Hora do jogo em que ficou vazia, e quantas vezes já se sorteou quem viria depois.
    public double Limpa = -1;
    public int Levas;
    public bool PeloJogador; // quem a limpou
    public bool Acampada;    // já tem mobília de moradores
    public bool DoJogador;   // ele construiu aqui dentro; refeito a cada tanto
    public bool Livre;       // já se conferiu que dá para entrar
    public readonly Passagem Passagem = new();
    public int Sumida;       // conferências seguidas sem ninguém de pé

    IEnumerable<Trecho> Largos => Trechos.Where(t => t.LarguraA >= 60);

    /// O centro das salas, no piso.
    public Vector3[] Salas => [.. Largos.Select(t => Chao((t.A + t.B) / 2))];

    /// Meia largura de cada sala, na mesma ordem.
    public float[] Raios => [.. Largos.Select(t => t.LarguraA)];

    /// Por onde uma ronda passa: o meio dos corredores e o contorno das salas.
    public Vector3[] Rondas => [.. Trechos.Skip(2).Where(t => t.LarguraA < 60).Select(t => Chao((t.A + t.B) / 2)),
        .. Largos.SelectMany(t => Enumerable.Range(0, t.LarguraA > 110 ? 8 : 3).Select(i => Chao((t.A + t.B) / 2 + t.LarguraA * 0.62f * Volta(i * MathF.Tau / (t.LarguraA > 110 ? 8 : 3)))))];

    /// Para longe da boca, virado para um lado.
    public static Vector2 ParaFora(Vector2 frente, float giro)
    {
        var (seno, cosseno) = MathF.SinCos(giro);
        return new(-frente.X * cosseno + frente.Y * seno, -frente.X * seno - frente.Y * cosseno);
    }

    static Vector2 Volta(float a) => new(MathF.Cos(a), MathF.Sin(a));

    /// O fim do ramo sem saída.
    public Vector3 Beco => Chao(Trechos[^1].A);

    Vector3 Chao(Vector2 p) => new(p.X, PisoEm(p.X, p.Y), p.Y);

    readonly Vector2 _min, _max;
    readonly float _fase;

    public Caverna(string id, int semente, Trecho[] trechos, Vector2 boca, Vector2 frente, float recuo)
    {
        (Id, Semente, Trechos, Boca, Frente, Recuo) = (id, semente, trechos, boca, frente, recuo);
        _fase = semente % 1000 * 0.37f;
        (_min, _max) = (new(float.MaxValue), new(float.MinValue));
        foreach (var t in trechos)
        {
            var folga = new Vector2(MathF.Max(t.LarguraA, t.LarguraB) * 1.35f + 34);
            _min = Vector2.Min(_min, Vector2.Min(t.A, t.B) - folga);
            _max = Vector2.Max(_max, Vector2.Max(t.A, t.B) + folga);
        }
        Origem = new((_min.X + _max.X) / 2, trechos.Min(t => MathF.Min(t.PisoA, t.PisoB)) - 2, (_min.Y + _max.Y) / 2);
        Alcance = Vector2.Distance(_min, _max) / 2;
        Alturas = (Origem.Y - 2, trechos.Max(t => MathF.Max(t.PisoA + 1.6f * t.AlturaA, t.PisoB + 1.6f * t.AlturaB)) + 30);
    }

    public string Assinatura => $"{Id} {Semente}";
    public Vector3 Origem { get; }
    public float Alcance { get; }
    public (float Min, float Max) Alturas { get; }

    /// Vista de cima: distância até a parede (positiva dentro), piso, meia largura e meia altura.
    (float D, float Piso, float Largura, float Altura) Plano(float x, float z)
    {
        var p = new Vector2(x, z);
        float maior = float.MinValue;
        Span<float> d = stackalloc float[Trechos.Length];
        Span<float> onde = stackalloc float[Trechos.Length];
        for (int i = 0; i < Trechos.Length; i++)
        {
            ref readonly var s = ref Trechos[i];
            var ab = s.B - s.A;
            float t = Math.Clamp(Vector2.Dot(p - s.A, ab) / MathF.Max(ab.LengthSquared(), 1e-3f), 0, 1);
            onde[i] = t;
            d[i] = s.LarguraA + (s.LarguraB - s.LarguraA) * t - Vector2.Distance(p, s.A + ab * t);
            maior = MathF.Max(maior, d[i]);
        }
        float soma = 0, pesos = 0, piso = 0, largura = 0, altura = 0;
        for (int i = 0; i < Trechos.Length; i++)
        {
            float falta = maior - d[i];
            if (falta > 120) continue;
            ref readonly var s = ref Trechos[i];
            soma += MathF.Exp(-falta / Fusao);
            float w = MathF.Exp(-falta / 18);
            pesos += w;
            piso += w * (s.PisoA + (s.PisoB - s.PisoA) * onde[i]);
            largura += w * (s.LarguraA + (s.LarguraB - s.LarguraA) * onde[i]);
            altura += w * (s.AlturaA + (s.AlturaB - s.AlturaA) * onde[i]);
        }
        float rugas = 4.5f * MathF.Sin(x * 0.071f + _fase) * MathF.Sin(z * 0.083f + _fase * 1.7f) + 2.5f * MathF.Sin(x * 0.17f + z * 0.13f + _fase);
        return (maior + Fusao * MathF.Log(soma) + rugas, piso / pesos + 1.3f * MathF.Sin(x * 0.083f + _fase) * MathF.Sin(z * 0.091f - _fase), largura / pesos, altura / pesos);
    }

    public float ParaDentro(float x, float z) => Vector2.Dot(new Vector2(x, z) - Boca, Frente);

    /// Antes deste plano a entrada é céu aberto; nenhum ramo volta para lá.
    float Aberta(float x, float z) => ParaDentro(x, z) - MathF.Max(Recuo - 18, 0);

    float Secao((float D, float Piso, float Largura, float Altura) c, float x, float y, float z)
    {
        float s = NoPiso * MathF.Max(0, (c.Largura - c.D) / c.Largura), h = (y - c.Piso - Corte * c.Altura) / c.Altura;
        float f = (1 - MathF.Sqrt(s * s + h * h)) * MathF.Min(c.Largura, c.Altura);
        return f < -30 || f > 30 ? f : f + Relevo(x, y - c.Piso, z);
    }

    /// Saliências, nichos e camadas na rocha. Quase sempre cava para fora, para não tomar o lugar de quem anda rente à parede.
    float Relevo(float x, float y, float z)
    {
        float grande = MathF.Sin(x * 0.047f + y * 0.031f + _fase) * MathF.Sin(z * 0.053f - y * 0.04f + _fase * 2.3f);
        float medio = MathF.Sin(x * 0.11f - z * 0.06f + _fase * 1.3f) * MathF.Sin(y * 0.13f + z * 0.09f) * MathF.Sin(z * 0.12f + x * 0.05f);
        float camada = MathF.Abs(MathF.Sin(y * 0.085f + 0.7f * MathF.Sin(x * 0.021f + _fase) + 0.7f * MathF.Sin(z * 0.018f)));
        return 4 + 7 * grande + 6 * medio - 5 * camada * Math.Clamp(y / 25, 0, 1);
    }

    /// Distância até a parede, no plano: positiva onde se anda.
    public float Folga(float x, float z) => Plano(x, z).D;

    /// O teto como foi esculpido.
    public float? TetoEm(float x, float z)
    {
        var c = Plano(x, z);
        if (Secao(c, x, c.Piso + Corte * c.Altura, z) <= 0) return null;
        float y = c.Piso + Corte * c.Altura;
        while (y < Alturas.Max && Secao(c, x, y, z) > 0) y += 2;
        return y;
    }

    bool Fora(float x, float z) => x < _min.X || z < _min.Y || x > _max.X || z > _max.Y;

    public float Dentro(Vector3 p)
    {
        if (Fora(p.X, p.Z) || p.Y < Alturas.Min || p.Y > Alturas.Max || Aberta(p.X, p.Z) <= 0) return -1;
        var c = Plano(p.X, p.Z);
        return p.Y < c.Piso - 1 ? -1 : Secao(c, p.X, p.Y, p.Z);
    }

    public float Campo(Vector3 m)
    {
        if (Fora(m.X, m.Z)) return -50;
        var c = Plano(m.X, m.Z);
        return MathF.Min(MathF.Min(Secao(c, m.X, m.Y, m.Z), m.Y - c.Piso), Aberta(m.X, m.Z));
    }

    public bool NaPlanta(float x, float z) => !Fora(x, z) && Aberta(x, z) > 0 && Plano(x, z).D > 0;
    public float PisoEm(float x, float z) => Plano(x, z).Piso;

    public Vector3 NormalDoPiso(float x, float z) =>
        Vector3.Normalize(new(PisoEm(x - 4, z) - PisoEm(x + 4, z), 8, PisoEm(x, z - 4) - PisoEm(x, z + 4)));

    public float Teto(float x, float z)
    {
        var c = Plano(x, z);
        return c.Piso + (1 + Corte) * c.Altura;
    }

    public bool PertoDaBoca(Vector3 p) => Vector2.Distance(new(p.X, p.Z), Boca) < Recuo + 200;

    /// A vala por onde se anda.
    public TerrainPatch Vala(Func<int, int, int, int, ushort[]> ler)
    {
        var folga = new Vector2(EmRampa ? Ladeira : 0);
        var (c0, l0) = WorldLayout.ToSample(MathF.Min(_min.X, Boca.X - folga.X), MathF.Min(_min.Y, Boca.Y - folga.Y));
        var (c1, l1) = WorldLayout.ToSample(MathF.Max(_max.X, Boca.X + folga.X), MathF.Max(_max.Y, Boca.Y + folga.Y));
        int coluna = (int)Math.Floor(c0), linha = (int)Math.Floor(l0);
        int colunas = (int)Math.Ceiling(c1) - coluna + 1, linhas = (int)Math.Ceiling(l1) - linha + 1;
        var amostras = ler(coluna, linha, colunas, linhas);
        var mudou = new bool[amostras.Length];
        for (int n = 0; n < amostras.Length; n++)
        {
            var (x, z) = WorldLayout.FromSample(coluna + n % colunas, linha + n / colunas);
            if (ParaDentro((float)x, (float)z) < -1) continue;
            var p = Plano((float)x, (float)z);
            float? altura = p.D >= -Margem ? p.Piso : null;
            if (Desmoronado((float)x, (float)z) is { } terra) altura = altura is { } a ? MathF.Min(a, terra) : terra;
            if (altura is not { } nova) continue;
            ushort bruto = WorldLayout.HeightToRaw(nova);
            if (bruto >= amostras[n]) continue;
            (amostras[n], mudou[n]) = (bruto, true);
        }
        return new TerrainPatch(Id, coluna, linha, colunas, linhas, amostras, mudou);
    }

    /// Da vala, só a parte a céu aberto na frente da boca, que também se desenha.
    public TerrainPatch Entrada(TerrainPatch vala)
    {
        var mudou = new bool[vala.Raw.Length];
        for (int n = 0; n < mudou.Length; n++)
        {
            int i = n % vala.Columns, j = n / vala.Columns;
            var (x, z) = WorldLayout.FromSample(vala.Column0 + i, vala.Row0 + j);
            mudou[n] = vala.TryGet(vala.Column0 + i, vala.Row0 + j, out _)
                && (Aberta((float)x, (float)z) < Emenda || Desmoronado((float)x, (float)z) is not null);
        }
        return new TerrainPatch(vala.Id, vala.Column0, vala.Row0, vala.Columns, vala.Rows, vala.Raw, mudou);
    }

    /// O terreno desenhado segue cavado até aqui depois da boca: uma amostra e meia, para o piso emendar com a rocha.
    const float Emenda = 28;

    /// O chão que se vê do lado de fora, contando a rampa.
    public float Solo(float x, float z, Func<float, float, float> altura)
    {
        float fora = altura(x, z), dentro = ParaDentro(x, z);
        if (Desmoronado(x, z) is { } terra) fora = MathF.Min(fora, terra);
        if (dentro < 0 || Aberta(x, z) > Emenda - 9) return fora;
        var c = Plano(x, z);
        return c.D > -8 ? MathF.Min(fora, c.Piso) : fora;
    }

    public Malha Mascara() => Superficie(true);
    public Malha Rocha(ICavidade[] vizinhos) => Superficie(false);

    public (Vector2 Ponto, Vector2 Frente) Parede => (Boca + Frente * MathF.Max(Recuo - 18, 0), Frente);
    (Vector2 Ponto, Vector2 Frente)? ICavidade.Entrada => Parede;

    public IEnumerable<Vector2> Cantos
    {
        get
        {
            foreach (var t in Trechos)
                foreach (var (p, l) in new[] { (t.A, t.LarguraA), (t.B, t.LarguraB) })
                    for (int x = -1; x <= 1; x += 2)
                        for (int y = -1; y <= 1; y += 2) yield return p + new Vector2(x, y) * (l * 1.35f + 24);
        }
    }

    Malha Superficie(bool fechada)
    {
        int nx = (int)((_max.X - _min.X) / Celula) + 2, nz = (int)((_max.Y - _min.Y) / Celula) + 2;
        int ny = (int)((Alturas.Max - Alturas.Min + 2 * Celula) / Celula) + 2;
        var obra = new Escultura(new(_min.X, Alturas.Min - Celula, _min.Y), nx, ny, nz, Celula);
        for (int k = 0; k < nz; k++)
            for (int i = 0; i < nx; i++)
            {
                var p = obra.Em(i, 0, k);
                var c = Plano(p.X, p.Z);
                float aberta = fechada ? Aberta(p.X, p.Z) : float.MaxValue;
                for (int j = 0; j < ny; j++)
                {
                    float y = p.Y + j * Celula;
                    obra.Campo[obra.I(i, j, k)] = MathF.Min(MathF.Min(Secao(c, p.X, y, p.Z), y - c.Piso), aberta);
                }
            }
        // A tampa da boca só existe na máscara; a rocha é cortada reta ali.
        return fechada ? obra.Malha(Origem, true, (_, plana) => plana)
            : obra.Malha(Origem, true, Normal).Recortar(p => Aberta(p.X + Origem.X, p.Z + Origem.Z));

        Vector3 Normal(Vector3 m, Vector3 plana) => m.Y < Plano(m.X, m.Z).Piso + 2 ? NormalDoPiso(m.X, m.Z)
            : Escultura.Normal((x, y, z) => Secao(Plano(x, z), x, y, z), m, plana, 1);
    }

    #region Entrada em chão aberto

    /// A entrada desce por uma rampa, e não por uma parede de montanha?
    public bool EmRampa => Trechos[0].PisoA - Trechos[0].PisoB > 5;

    /// Até onde a ladeira dos lados da rampa pode chegar.
    const float Ladeira = 130;

    /// Altura da terra que escorregou em volta da rampa. null onde o chão fica como era.
    float? Desmoronado(float x, float z)
    {
        if (!EmRampa) return null;
        float a = Aberta(x, z), dentro = ParaDentro(x, z);
        if (a > 70 || dentro < -1) return null;
        var t = Trechos[0];
        float largo = t.LarguraA, aoLado = MathF.Abs(Vector2.Dot(new Vector2(x, z) - Boca, new(-Frente.Y, Frente.X)));
        // Em cima da caverna a terra fica; ali só desce dos lados.
        if (a > 0 && aoLado < largo * 1.3f + 22) return null;
        float longe = new Vector2(MathF.Max(a, 0), MathF.Max(aoLado - largo + 6, 0)).Length();
        if (longe <= 0 || longe > Ladeira) return null;
        float piso = t.PisoA + (t.PisoB - t.PisoA) * Math.Clamp(dentro / Vector2.Distance(t.A, t.B), 0, 1);
        float torta = 0.95f + 0.25f * MathF.Sin(x * 0.031f + z * 0.022f + _fase) + 0.12f * MathF.Sin(x * 0.083f - z * 0.067f + _fase * 2);
        return piso + longe * torta;
    }

    /// A pedra de onde a boca sai, uma massa só com o buraco por baixo: um afloramento em chão aberto, a própria encosta numa montanha.
    public Malha Afloramento(Func<float, float, float> chao)
    {
        var r = new Random(Semente * 17 + 3);
        Vector2 lado = new(-Frente.Y, Frente.X), plano = Boca + Frente * MathF.Max(Recuo - 18, 0);
        float largo = Trechos[0].LarguraA, alta = Trechos[0].AlturaA, piso = PisoEm(plano.X, plano.Y), arco = piso + 1.55f * alta;
        float topo = EmRampa ? MathF.Max(chao((plano + Frente * 60).X, (plano + Frente * 60).Y), arco + 6) + Entre(14, 26) : arco + 40;
        float torto = Entre(-18, 18), grosso = Entre(26, 36);
        // Centro (para dentro, para o lado, altura) e tamanho de cada bloco.
        var blocos = new List<(Vector3 C, Vector3 R)>
        {
            (new(44, Entre(-10, 10), piso + 0.5f * alta), new(Entre(58, 72), largo * 1.35f + Entre(48, 66), topo - piso - 0.5f * alta)),
            (new(30, -(largo + Entre(48, 66)), piso + Entre(8, 24)), new(Entre(44, 58), Entre(48, 64), Entre(48, 74))),
            (new(30, largo + Entre(48, 66), piso + Entre(8, 24)), new(Entre(44, 58), Entre(48, 64), Entre(48, 74))),
            (new(Entre(8, 20), Entre(-24, 24), topo - 14), new(Entre(30, 40), Entre(40, 62), Entre(14, 22))),
            (new(Entre(60, 90), Entre(-50, 50), topo - 22), new(Entre(40, 60), Entre(40, 60), Entre(24, 34))),
        };
        for (int i = r.Next(2, 5); i > 0; i--)
            blocos.Add((new(Entre(-34, 0), (r.Next(2) * 2 - 1) * (largo + Entre(22, 60)), piso + Entre(-4, 10)), new(Entre(14, 26), Entre(14, 26), Entre(14, 34))));

        float Campo(float x, float y, float z)
        {
            var p = new Vector2(x, z);
            float a = Vector2.Dot(p - plano, Frente), l = Vector2.Dot(p - plano, lado), f = -1000;
            if (!EmRampa)
            {
                // Na parede é a própria encosta, engrossada em volta do buraco e mais ainda por cima dele.
                var d = new Vector2(l - torto, (y - piso - 0.7f * alta) * 1.15f);
                float longe = (d.Length() + 16 * MathF.Sin(l * 0.037f + _fase) + 12 * MathF.Sin(y * 0.061f + 2 * _fase)) / (largo + 78);
                float casca = (grosso + (y > arco - 12 ? 10 : 0)) * Math.Clamp(1.5f - 1.5f * longe, 0, 1) - 5;
                var atras = p + Frente * casca;
                f = MathF.Min(Math.Clamp((chao(atras.X, atras.Y) - y) * 0.6f, -24, 24), 60 - a);
                if (casca <= -5) f = MathF.Min(f, -2);
            }
            else foreach (var (c, tam) in blocos)
            {
                var d = new Vector3(a, l, y) - c;
                float novo = (1 - (d / tam).Length()) * MathF.Min(tam.X, MathF.Min(tam.Y, tam.Z)), k = Math.Clamp(0.5f + (novo - f) / 40, 0, 1);
                f = f + (novo - f) * k + 20 * k * (1 - k);
            }
            if (f < -30) return f;
            // Camadas quebradas e fendas, como nas paredes de dentro.
            float camada = MathF.Abs(MathF.Sin(y * 0.1f + 0.8f * MathF.Sin(x * 0.023f + _fase) + 0.8f * MathF.Sin(z * 0.019f)));
            float fenda = MathF.Abs(MathF.Sin(x * 0.052f + z * 0.037f + 0.6f * MathF.Sin(y * 0.05f) + _fase));
            float antes = f;
            f += 5 - 7 * camada + 6 * MathF.Sin(x * 0.061f + y * 0.043f + _fase) * MathF.Sin(z * 0.057f - y * 0.03f) - 7 * MathF.Pow(1 - fenda, 6)
                + 3 * MathF.Sin(x * 0.17f + y * 0.11f) * MathF.Sin(z * 0.19f + _fase);
            if (!EmRampa && antes <= -2 && f > 0) f = -0.5f;
            // A boca, mais aberta para fora, com pontas de rocha penduradas no alto para não virar um arco perfeito.
            var plana = Plano(x, z);
            float ponta = MathF.Max(0, MathF.Sin(l * 0.11f + _fase) + 0.8f * MathF.Sin(l * 0.23f + a * 0.06f + 2 * _fase) + 0.4f)
                * 9 * Math.Clamp((y - plana.Piso - 30) / 18, 0, 1) * Math.Clamp((45 - MathF.Abs(a + 6)) / 20, 0, 1);
            return MathF.Min(f, -Secao(plana, x, MathF.Max(y, plana.Piso + 2), z) - 1 - Math.Clamp(-a, 0, 50) * (0.3f + 0.2f * MathF.Sin(l * 0.045f + _fase)) + ponta);
        }

        const float celula = 6;
        float raio = largo + (EmRampa ? 150 : 100);
        var centro = plano + Frente * 30;
        int n = (int)(2 * raio / celula) + 2, ny = (int)((topo + 50 - (piso - 30)) / celula) + 2;
        var obra = new Escultura(new(centro.X - raio, piso - 30, centro.Y - raio), n, ny, n, celula);
        for (int k = 0; k < n; k++)
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < n; i++)
                {
                    var p = obra.Em(i, j, k);
                    obra.Campo[obra.I(i, j, k)] = Campo(p.X, p.Y, p.Z);
                }
        return obra.Malha(Origem, false, (m, plana) => Escultura.Normal(Campo, m, plana, -1));

        float Entre(float a, float b) => a + (b - a) * r.NextSingle();
    }

    #endregion

    public void Gravar(BinaryWriter w)
    {
        w.Write(Id); w.Write(Semente); w.Write(Povoada); w.Write((byte)Tipo);
        w.Write(Grupos.Count);
        foreach (var g in Grupos) { w.Write(g.Etiqueta); w.Write(g.Comportamento); w.Write(g.Ronda); }
        w.Write(Quem); w.Write(Bicho); w.Write(Sabe is not null); w.Write(Sabe ?? ""); w.Write(Limpa); w.Write(Levas); w.Write(PeloJogador); w.Write(Acampada); w.Write(DoJogador); w.Write(Livre);
        w.Write(Boca.X); w.Write(Boca.Y); w.Write(Frente.X); w.Write(Frente.Y); w.Write(Recuo);
        w.Write(Trechos.Length);
        foreach (var t in Trechos)
            foreach (float f in (float[])[t.A.X, t.A.Y, t.B.X, t.B.Y, t.PisoA, t.PisoB, t.LarguraA, t.LarguraB, t.AlturaA, t.AlturaB]) w.Write(f);
    }

    public static Caverna Ler(BinaryReader r, int versao)
    {
        string id = r.ReadString();
        int semente = r.ReadInt32();
        bool povoada = r.ReadBoolean();
        var tipo = versao >= 3 ? (Tipo)r.ReadByte() : Tipo.Covil;
        Grupo[] grupos = versao >= 3 ? [.. Enumerable.Range(0, r.ReadInt32()).Select(_ => new Grupo(r.ReadString(), r.ReadString(), r.ReadBoolean()))] : [];
        var vida = versao >= 6
            ? (Quem: r.ReadString(), Bicho: r.ReadBoolean(), Viu: r.ReadBoolean(), Sabe: r.ReadString(), Limpa: r.ReadDouble(), Levas: r.ReadInt32(), Pelo: r.ReadBoolean(), Acampada: r.ReadBoolean(), Dele: r.ReadBoolean(), Livre: r.ReadBoolean())
            : ("", false, false, "", -1, 0, false, tipo is not (Tipo.Covil or Tipo.Vazia), false, false);
        Vector2 boca = V(), frente = V();
        float recuo = r.ReadSingle();
        var trechos = new Trecho[r.ReadInt32()];
        for (int i = 0; i < trechos.Length; i++)
            trechos[i] = new(V(), V(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        var caverna = new Caverna(id, semente, trechos, boca, frente, recuo)
        {
            Tipo = tipo, Povoada = povoada, Quem = vida.Quem, Bicho = vida.Bicho, Sabe = vida.Viu ? vida.Sabe : null, Limpa = vida.Limpa, Levas = vida.Levas,
            PeloJogador = vida.Pelo, Acampada = vida.Acampada, DoJogador = vida.Dele, Livre = vida.Livre,
        };
        caverna.Grupos.AddRange(grupos);
        return caverna;

        Vector2 V() => new(r.ReadSingle(), r.ReadSingle());
    }
}
