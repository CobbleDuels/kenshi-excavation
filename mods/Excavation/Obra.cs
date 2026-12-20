using System.Numerics;
using Meitou.Data.World;

namespace Excavation;

/// Um pedaço que sai de uma vez, como uma picaretada do Enshrouded. Centro no plano da forma.
public sealed class Mordida(Vector2 centro, float nivel)
{
    public Vector2 Centro { get; } = centro;
    public float Nivel { get; } = nivel;         // altura do chão depois dela
    public List<int> Amostras { get; } = [];
    public float Volume { get; set; }
    public float Feito { get; set; }
    public bool Aberta => Feito >= Volume;
    public bool Herdada { get; set; }            // a peça vizinha já tinha tirado esta terra
}

/// Uma escavação em andamento: a forma fica pintada no terreno e o buraco abre mordida por mordida.
/// Um único TerrainPatch por obra, trocado a cada mordida.
public sealed class Obra
{
    const float Passo = 36;        // cada mordida pega 2 x 2 pontos do terreno
    const float AlturaCamada = 10; // degrau de 10 por 18 unidades (29 graus): quem cava ainda consegue andar entre camadas

    public string Id { get; private init; } = "";
    public Planta Planta { get; private set; }
    public bool ParaBaixo { get; private init; }
    public float Volume { get; private set; } // m³ da obra inteira, sem o que veio da vizinha
    public float Feito => _mordidas.Sum(m => m.Herdada ? 0 : m.Feito);

    int _coluna, _linha, _colunas, _linhas;
    ushort[] _chao = []; // como estava antes da obra
    float _piso;
    float _sobe; // quanto o piso da rampa sobe por unidade para a frente
    Mordida[] _mordidas = []; // na ordem de cavar

    /// A cavidade aberta até agora; null enquanto nada saiu, e em obra para baixo, que é buraco a céu aberto.
    public Tunel? Tunel
    {
        get
        {
            if (ParaBaixo || EmRampa || !Comecou) return null;
            float fim = Planta.Forma.Fim + 4;
            if (Array.Find(_mordidas, m => !m.Aberta) is { } frente)
            {
                var fileira = _mordidas.Where(m => m.Centro.X == frente.Centro.X).ToArray();
                fim = frente.Centro.X - 9 + Passo * fileira.Count(m => m.Aberta) / fileira.Length;
            }
            return new(Planta, _piso, fim);
        }
    }

    public float Piso => _piso;
    public bool EmRampa => Planta.Forma.Nome == Forma.NomeDaRampa;
    public float Sobe => _sobe;

    /// Até onde, para a frente, a obra já está pronta.
    public float Avanco => Array.Find(_mordidas, m => !m.Aberta) is { } m ? MathF.Max(0, m.Centro.X - 18) : Planta.Forma.Fim;
    public float Topo { get; private set; } // o chão mais alto dentro da forma

    /// Quem está cavando e quantos m³ tiram por segundo, para o painel.
    public volatile int Gente;
    public volatile float Ritmo;
    public string Nome => ParaBaixo ? $"{Planta.Forma.Nome} (down)" : Planta.Forma.Nome;
    public float Progresso => Volume <= 0 ? 1 : Math.Clamp(Feito / Volume, 0, 1);

    /// Marcada é só plano; ordenada é trabalho para quem cava.
    public volatile bool Ordenada;
    public bool Pronta => _encerrada || Array.TrueForAll(_mordidas, m => m.Aberta);
    volatile bool _encerrada; // o jogador desistiu do que faltava; o que já abriu continua aberto
    public bool Comecou => Array.Exists(_mordidas, m => m.Aberta && !m.Herdada);
    public void Encerrar() => _encerrada = true;

    /// null quando não há nada para tirar.
    public static Obra? Criar(string id, Planta planta, float piso, bool paraBaixo, Func<int, int, int, int, ushort[]> ler, float sobe = 0)
    {
        // O menor retângulo que pega a forma e a entrada: o jogo refaz os caminhos de tudo que ele toca.
        var f = planta.Forma;
        float lado = (f.RaioCirculo > 0 ? f.RaioCirculo : f.Caixas.Max(c => c.MeiaLargura)) + 30;
        Vector2[] cantos = [.. from x in new[] { f.Inicio - 90, f.Fim + 30 } from y in new[] { -lado, lado } select planta.NoMapa(new(x, y))];
        var (c0, r0) = WorldLayout.ToSample(cantos.Min(p => p.X), cantos.Min(p => p.Y));
        var (c1, r1) = WorldLayout.ToSample(cantos.Max(p => p.X), cantos.Max(p => p.Y));
        int max = WorldLayout.HeightmapSize - 1;
        int coluna = Math.Clamp((int)Math.Floor(c0), 0, max), linha = Math.Clamp((int)Math.Floor(r0), 0, max);
        int colunas = Math.Clamp((int)Math.Ceiling(c1), 0, max) - coluna + 1, linhas = Math.Clamp((int)Math.Ceiling(r1), 0, max) - linha + 1;
        var o = new Obra { Id = id, Planta = planta, ParaBaixo = paraBaixo };
        (o._coluna, o._linha, o._colunas, o._linhas, o._piso, o._sobe) = (coluna, linha, colunas, linhas, piso, sobe);
        o._chao = ler(coluna, linha, colunas, linhas);
        o.Repartir();
        return o.Volume < 1 ? null : o;
    }

    /// Ao pé da montanha o chão sobe antes da parede: volta até a fileira de pontos (de 18 em 18) que já está no nível do piso.
    float Recuo()
    {
        if (Planta.Forma.RaioCirculo > 0) return 0; // o círculo já começa meio para fora
        if (Planta.Liga > 0) return 18;
        Span<float> alto = stackalloc float[5];
        float meia = Planta.Forma.MeiaLarguraEm(0);
        for (int n = 0; n < _chao.Length; n++)
        {
            var (x, z) = WorldLayout.FromSample(_coluna + n % _colunas, _linha + n / _colunas);
            var p = Planta.NaForma((float)x, (float)z);
            int fileira = (int)MathF.Round(-p.X / 18);
            if (fileira is > 0 and < 5 && MathF.Abs(p.Y) <= meia) alto[fileira] = MathF.Max(alto[fileira], WorldLayout.RawToHeight(_chao[n]));
        }
        int melhor = 1;
        for (int i = 1; i < 5; i++)
        {
            if (alto[i] < alto[melhor]) melhor = i;
            if (alto[i] <= _piso + 0.5f) break;
        }
        return melhor * 18;
    }

    /// Divide a terra em mordidas: cada ponto vai para o centro mais próximo de uma grade em colmeia.
    void Repartir()
    {
        if (!ParaBaixo && !EmRampa) Planta = Planta with { Recuo = Recuo() };
        var pontos = new List<(int N, Vector2 P, float Altura)>();
        float topo = _piso;
        for (int n = 0; n < _chao.Length; n++)
        {
            var (x, z) = WorldLayout.FromSample(_coluna + n % _colunas, _linha + n / _colunas);
            float altura = WorldLayout.RawToHeight(_chao[n]);
            // No túnel a vala vai meio passo além da parede, para o chão andável terminar onde ela se vê (Tunel.Andavel).
            var p = Planta.NaForma((float)x, (float)z);
            bool entrada = p.X < 0 && p.X > -Planta.Recuo - 1 && MathF.Abs(p.Y) < Planta.Forma.MeiaLarguraEm(0) + 9.5f;
            // A rampa corta o que passa dela e aterra o que falta.
            bool sobra = EmRampa ? MathF.Abs(altura - PisoEm(p.X)) > 0.5f : altura > _piso;
            if (!sobra || !entrada && !Planta.Forma.Contem(p, ParaBaixo || EmRampa ? 0 : 9)) continue;
            pontos.Add((n, p, altura));
            topo = MathF.Max(topo, altura);
        }

        Topo = topo;

        // Num túnel só sai a cavidade, não a montanha que fica por cima.
        float Cavidade(Vector2 p) => ParaBaixo || EmRampa ? float.MaxValue : 1.3f * MathF.Min(MathF.Max(Planta.Forma.MeiaLarguraEm(MathF.Max(p.X, Planta.Forma.Inicio)), 18), 54);

        int camadas = ParaBaixo ? Math.Max(1, (int)MathF.Ceiling((topo - _piso) / AlturaCamada)) : 1;
        var todas = new Dictionary<(int, int, int), Mordida>();
        foreach (var (n, p, altura) in pontos)
        {
            int fileira = (int)MathF.Floor((p.X + 1) / Passo); // + 1: folga de arredondamento
            float desvio = fileira % 2 == 0 ? 0 : Passo / 2;
            int lado = (int)MathF.Floor((p.Y - desvio + 1) / Passo);
            for (int c = 1; c <= camadas; c++)
            {
                float nivel = ParaBaixo ? topo + (_piso - topo) * c / camadas : _piso;
                float antes = ParaBaixo && c > 1 ? MathF.Min(altura, topo + (_piso - topo) * (c - 1) / camadas) : altura;
                if (EmRampa) antes = nivel + MathF.Abs(altura - PisoEm(p.X));
                if (antes <= nivel) continue;
                if (!todas.TryGetValue((c, fileira, lado), out var m))
                    todas[(c, fileira, lado)] = m = new(new(fileira * Passo + 9, lado * Passo + desvio + 9), nivel);
                m.Amostras.Add(n);
                m.Volume += MathF.Min(antes - nivel, Cavidade(p)) * 0.1f * 1.8f * 1.8f;
            }
        }
        _mordidas = [.. todas.OrderBy(m => m.Key.Item1).ThenBy(m => m.Key.Item2).ThenBy(m => MathF.Abs(m.Value.Centro.Y)).ThenBy(m => m.Key.Item3).Select(m => m.Value)];
        Volume = _mordidas.Sum(m => m.Volume);
    }

    /// A mordida de cada trabalhador: só da fileira da frente, para ninguém bater atrás da pedra.
    public Mordida? Para(int indice)
    {
        int primeira = Array.FindIndex(_mordidas, m => !m.Aberta);
        if (primeira < 0) return null;
        var frente = _mordidas[primeira];
        var livres = _mordidas.Where(m => !m.Aberta && m.Nivel == frente.Nivel && m.Centro.X == frente.Centro.X).ToArray();
        return livres[indice % livres.Length];
    }

    /// Soma trabalho; devolve o terreno novo quando a mordida sai.
    public TerrainPatch? Bater(Mordida m, float m3)
    {
        if (m.Aberta) return null;
        m.Feito = MathF.Min(m.Volume, m.Feito + m3);
        return m.Aberta ? Terreno() : null;
    }

    float PisoEm(float x) => _piso + _sobe * Math.Clamp(x, 0, Planta.Forma.Fim);

    /// Altura do chão naquele ponto do terreno depois da mordida.
    float Nivel(Mordida m, int n)
    {
        if (!EmRampa) return m.Nivel;
        var (x, z) = WorldLayout.FromSample(_coluna + n % _colunas, _linha + n / _colunas);
        return PisoEm(Planta.NaForma((float)x, (float)z).X);
    }

    TerrainPatch Terreno()
    {
        var amostras = (ushort[])_chao.Clone();
        var mudou = new bool[amostras.Length];
        foreach (var m in _mordidas.Where(m => m.Aberta))
            foreach (int n in m.Amostras)
            {
                ushort bruto = WorldLayout.HeightToRaw(Nivel(m, n));
                if (bruto < amostras[n] || EmRampa) (amostras[n], mudou[n]) = (bruto, true);
            }
        return new TerrainPatch(Id, _coluna, _linha, _colunas, _linhas, amostras, mudou);
    }

    /// O chão rebaixado na frente da boca. É a única parte da vala de um túnel que se desenha como terreno.
    public TerrainPatch? Entrada()
    {
        if (ParaBaixo || EmRampa || Planta.Recuo == 0 || Planta.Liga > 0) return null;
        var amostras = (ushort[])_chao.Clone();
        var mudou = new bool[amostras.Length];
        ushort bruto = WorldLayout.HeightToRaw(_piso);
        foreach (int n in _mordidas.Where(m => m.Aberta && m.Centro.X < 0).SelectMany(m => m.Amostras))
            if (bruto < amostras[n]) (amostras[n], mudou[n]) = (bruto, true);
        return Array.IndexOf(mudou, true) < 0 ? null : new TerrainPatch(Id, _coluna, _linha, _colunas, _linhas, amostras, mudou);
    }

    /// Altura do chão num ponto do mapa, com as mordidas já tiradas (o ponto de terreno mais próximo); null fora da área da obra.
    public float? AlturaEm(Vector2 mapa)
    {
        var (c, l) = WorldLayout.ToSample(mapa.X, mapa.Y);
        int coluna = (int)Math.Round(c) - _coluna, linha = (int)Math.Round(l) - _linha;
        if (coluna < 0 || linha < 0 || coluna >= _colunas || linha >= _linhas) return null;
        int n = linha * _colunas + coluna;
        float altura = WorldLayout.RawToHeight(_chao[n]);
        foreach (var m in _mordidas)
            if (m.Aberta && (m.Nivel < altura || EmRampa) && m.Amostras.Contains(n)) altura = Nivel(m, n);
        return altura;
    }

    /// O ponto de terreno mais próximo já foi cavado por esta obra?
    public bool AbertaEm(Vector2 mapa)
    {
        var (c, l) = WorldLayout.ToSample(mapa.X, mapa.Y);
        int coluna = (int)Math.Round(c) - _coluna, linha = (int)Math.Round(l) - _linha;
        return coluna >= 0 && linha >= 0 && coluna < _colunas && linha < _linhas
            && Array.Exists(_mordidas, m => m.Aberta && m.Amostras.Contains(linha * _colunas + coluna));
    }

    /// Já se cavou algum ponto de terreno dentro desta caixa do mapa?
    public bool AbertaNaCaixa(Vector2 min, Vector2 max) => Array.Exists(_mordidas, m => m.Aberta && m.Amostras.Exists(n =>
    {
        var (x, z) = WorldLayout.FromSample(_coluna + n % _colunas, _linha + n / _colunas);
        return x >= min.X && x <= max.X && z >= min.Y && z <= max.Y;
    }));

    /// Dá por cavadas as mordidas que as vizinhas do mesmo nível já tiraram inteiras.
    public void Herdar(Obra[] vizinhas)
    {
        if (ParaBaixo || EmRampa || vizinhas.Length == 0) return;
        foreach (var m in _mordidas)
        {
            if (m.Aberta || !m.Amostras.TrueForAll(n =>
            {
                var (x, z) = WorldLayout.FromSample(_coluna + n % _colunas, _linha + n / _colunas);
                return Array.Exists(vizinhas, v => v.AbertaEm(new((float)x, (float)z)));
            })) continue;
            (m.Feito, m.Herdada) = (m.Volume, true);
        }
        Volume = _mordidas.Sum(m => m.Herdada ? 0 : m.Volume);
    }

    /// O ponto do mapa está na planta da obra ou na entrada dela?
    public bool Pega(Vector2 mapa, float folga)
    {
        var p = Planta.NaForma(mapa.X, mapa.Y);
        return Planta.Forma.Contem(p, folga) || p.X < 0 && p.X > -Planta.Recuo - folga && MathF.Abs(p.Y) < Planta.Forma.MeiaLarguraEm(0) + folga;
    }

    /// Onde pisa quem bate na mordida; quem divide a mesma fica ao lado.
    public Vector2 Posto(Mordida m, int indice, float atras = 0, float doLado = 1)
    {
        float x = m.Centro.X - (ParaBaixo ? 16 : 42) - atras;
        float meia = Planta.Forma.MeiaLarguraEm(MathF.Max(x, Planta.Forma.Inicio));
        meia = MathF.Max(0, ParaBaixo ? meia - 30 : Tunel.Andavel(meia) - 4);
        float y = m.Centro.Y + (indice % 3 - 1) * 14 * MathF.Min(1, indice);
        return Planta.NoMapa(new(x, Math.Clamp(y, -meia, meia) * doLado));
    }

    public void Gravar(BinaryWriter w)
    {
        w.Write(Id);
        w.Write(Array.FindIndex(Forma.Todas, f => f.Nome == Planta.Forma.Nome));
        w.Write(EmRampa ? Planta.Forma.Fim : Planta.Forma.Escala);
        w.Write(Planta.Origem.X); w.Write(Planta.Origem.Y); w.Write(Planta.Frente.X); w.Write(Planta.Frente.Y);
        w.Write(ParaBaixo); w.Write(_piso);
        if (EmRampa) w.Write(_sobe);
        w.Write(Planta.Liga); w.Write(Ordenada);
        w.Write(_coluna); w.Write(_linha); w.Write(_colunas); w.Write(_linhas);
        foreach (ushort s in _chao) w.Write(s);
        w.Write(_mordidas.Length);
        foreach (var m in _mordidas) w.Write(m.Herdada ? -1 : m.Feito);
        w.Write(_encerrada);
    }

    public static Obra Ler(BinaryReader r, int versao)
    {
        string id = r.ReadString();
        int qual = r.ReadInt32(); // -1: rampa, e o tamanho é o comprimento
        float tamanho = r.ReadSingle();
        var forma = qual < 0 ? Forma.Rampa(tamanho) : Forma.Todas[qual].Escalar(tamanho);
        var planta = new Planta(forma, new(r.ReadSingle(), r.ReadSingle()), new(r.ReadSingle(), r.ReadSingle()));
        var o = new Obra { Id = id, Planta = planta, ParaBaixo = r.ReadBoolean() };
        o._piso = r.ReadSingle();
        if (qual < 0) o._sobe = r.ReadSingle();
        if (versao >= 5) o.Planta = planta with { Liga = r.ReadSingle() };
        o.Ordenada = versao < 5 || r.ReadBoolean();
        (o._coluna, o._linha, o._colunas, o._linhas) = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        o._chao = new ushort[o._colunas * o._linhas];
        for (int n = 0; n < o._chao.Length; n++) o._chao[n] = r.ReadUInt16();
        o.Repartir();
        int mordidas = r.ReadInt32();
        for (int i = 0; i < mordidas; i++)
        {
            float feito = r.ReadSingle();
            if (i >= o._mordidas.Length) continue;
            var m = o._mordidas[i];
            (m.Feito, m.Herdada) = feito < 0 ? (m.Volume, true) : (feito, false);
        }
        o.Volume = o._mordidas.Sum(m => m.Herdada ? 0 : m.Volume);
        if (versao >= 4) o._encerrada = r.ReadBoolean();
        return o;
    }
}
