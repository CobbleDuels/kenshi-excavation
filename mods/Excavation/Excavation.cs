using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Game.Host.Input;
using Meitou.Modding;
using Meitou.Simulation;

namespace Excavation;

public sealed class Ajustes
{
    [Setting("Digging speed", Hint = "1 is meant to hurt: a tunnel takes one untrained digger most of a day.", Min = 0.25, Max = 20, Step = 0.25)]
    public float Speed { get; set; } = 1;

    [Setting("Hunger while digging", Hint = "How many times faster someone gets hungry while swinging the pickaxe.", Min = 1, Max = 20, Step = 1)]
    public float Hunger { get; set; } = 8;

    [Setting("Pickaxe wear", Hint = "At 1 a new pickaxe lasts about two tunnels in untrained hands. 0: it never breaks.", Min = 0, Max = 5, Step = 0.25)]
    public float Wear { get; set; } = 1;

    [Setting("Days until a cave changes hands", Hint = "How long a cleared cave usually stays empty before people or animals of the region move in. Rivals take longer to fight over an occupied one. 0: caves never change.", Min = 0, Max = 30, Step = 0.5)]
    public float Retake { get; set; } = 3;
}

/// Cava o terreno onde o cursor aponta. 10 unidades = 1 metro; o terreno tem um ponto a cada 18 unidades.
/// Cada obra é um TerrainPatch próprio, que o jogo guarda no save; desfazer remove o último.
public sealed class Excavation : IMod, IModDataPhase
{
    const float Camada = 30;          // 3 m; a picaretada desce metade
    const float AlcanceMaximo = 1500; // 150 m do personagem
    const float InclinacaoMaxima = 35; // o jogo só anda até 40 graus
    const float FundoMinimo = 110;    // a água fica em 100
    const float Passo = 18;
    const float HorasPorSegundo = 11f / 1200; // relógio do jogo

    ModContext _c = null!;
    readonly Ajustes _ajustes = new();
    volatile Trabalho? _trabalho; // o do mundo carregado
    (string Id, long Quando)? _pendente; // o jogo só desfaz no próximo tick
    readonly List<Obra> _marcadas = []; // obras pedidas que a simulação ainda não viu (jogo pausado)
    readonly HashSet<string> _canceladas = []; // as que ela ainda não viu cancelar
    string? _apontada;

    public void EditData(ModDataContext dados) => Picareta.Vender(dados);

    public void Initialize(ModContext c)
    {
        _c = c;
        c.AddSettings(_ajustes);
        c.AddJobType(Trabalho.Tipo, "Dig");
        c.AddSystem("digs", _ => _trabalho = new Trabalho(c.Id, _ajustes, (x, z) => c.Terrain.HeightAt(x, z)), SystemAnchor.AfterPart(StandardParts.Combat));
        Modo.Instalar(c);
        Guia.Instalar(c);
        Picareta.Instalar(c);
        c.AddItemUse(Picareta.Item, uso => _trabalho?.Consertar(uso) ?? false);
        Abrigo.Instalar(c, () => _trabalho);
        c.AddUi(new Mapa(() => _trabalho));
        Vista.Instalar(c);
        Holograma.Instalar(c);
        Pedras.Instalar(c, () => _trabalho);
        c.AddFrame(Quadro);
    }

    #region Mira

    /// O que sairia se clicasse agora. Motivo: por que não dá.
    sealed record Alvo(Planta Planta, float Piso, Obra? Obra, string? Motivo, float Sobe = 0, Obra? Vizinha = null);

    object? _mirado;
    Alvo? _alvo;

    float Chao(Vector2 p) => _c.Terrain.HeightAt(p.X, p.Y);

    static Vector2 NaGrade(Vector3 p)
    {
        var (coluna, linha) = WorldLayout.ToSample(p.X, p.Z);
        var (x, z) = WorldLayout.FromSample((int)Math.Round(coluna), (int)Math.Round(linha));
        return new((float)x, (float)z);
    }

    /// Liga o chão de quem cava ao do cursor em linha reta, cortando e aterrando.
    Alvo MirarRampa(Vector3 de, Vector3 em)
    {
        Vector2 a = new(de.X, de.Z), b = new(em.X, em.Z);
        float piso = Chao(a), ate = Chao(b), longe = MathF.Max(Vector2.Distance(a, b), 1), alto = MathF.Abs(ate - piso);
        var planta = new Planta(Forma.Rampa(longe), a, (b - a) / longe);
        float sobe = (ate - piso) / longe, graus = MathF.Atan(MathF.Abs(sobe)) * 180 / MathF.PI;
        string? nao = longe < 36 ? "Point farther away" : longe > AlcanceMaximo ? "Too far from the selected person"
            : MathF.Min(piso, ate) < FundoMinimo ? "Too deep: water would flood it"
            : graus > InclinacaoMaxima ? $"{graus:0}° is too steep: stand at least {MathF.Ceiling(alto / MathF.Tan(InclinacaoMaxima * MathF.PI / 180) / 10):0} m away" : null;
        var obra = nao is null ? Obra.Criar("", planta, piso, false, _c.Terrain.ReadSamples, sobe) : null;
        return new(planta, piso, obra, obra is null ? nao ?? "Nothing left to dig here" : null, sobe);
    }

    Alvo Mirar(Vector3 de, Vector3 em)
    {
        if (Modo.Ferramenta == Ferramenta.Rampa) return MirarRampa(de, em);
        var forma = Modo.Forma;
        var p = NaGrade(em);
        bool descer = Modo.Ferramenta == Ferramenta.Descer;
        float piso;
        Vector2 frente;
        if (descer)
        {
            frente = Planta.FrentePara(de, em);
            piso = Chao(p) - (Modo.Indice == 0 ? Camada / 2 : Camada);
        }
        else
        {
            // Entra de frente para a parede; em chão quase plano, na direção de quem olha.
            Vector2 sobe = new(Chao(p + new Vector2(Passo, 0)) - Chao(p - new Vector2(Passo, 0)), Chao(p + new Vector2(0, Passo)) - Chao(p - new Vector2(0, Passo)));
            Vector2 olhar = new(em.X - de.X, em.Z - de.Z);
            if (olhar.LengthSquared() > 1) olhar = Vector2.Normalize(olhar);
            var rumo = olhar * 0.5f + (sobe.Length() > Passo ? Vector2.Normalize(sobe) : Vector2.Zero);
            frente = Planta.FrentePara(default, new(rumo.X, 0, rumo.Y));

            // A boca nasce no pé da parede, e não embaixo do ponto apontado: senão a obra começa enterrada.
            Vector2? Pe(float degrau)
            {
                var q = p;
                for (int n = 0; n < 24; n++, q -= frente * Passo)
                    if (Chao(q) - Chao(q - frente * 2 * Passo) < degrau) return q;
                return null;
            }
            if ((Pe(5) ?? Pe(13)) is not { } pe) return new(new(forma, p, frente), Chao(p), null, "Point lower, near the foot of the rock");
            p = pe;
            piso = Chao(p);
            for (int i = 0; i < 5 && Chao(p + frente * Passo) - piso < 5; i++) p += frente * Passo;
            float meu = Chao(new(de.X, de.Z));
            if (MathF.Abs(piso - meu) <= 8) piso = meu; // emenda no nível de quem cava
            p += frente * MathF.Round(forma.RaioCirculo * 0.6f / Passo) * Passo;
        }

        var planta = new Planta(forma, p, frente);
        Alvo Nao(string motivo) => new(planta, piso, null, motivo);
        if (piso < FundoMinimo) return Nao("Too deep: water would flood it");
        if (Conferir(planta, piso, descer) is { } motivo) return Nao(motivo);
        return Obra.Criar("", planta, piso, descer, _c.Terrain.ReadSamples) is { } obra ? new(planta, piso, obra, null) : Nao("Nothing left to dig here");
    }

    /// Por que a planta não serve ali; null quando serve.
    string? Conferir(Planta planta, float piso, bool descer)
    {
        var f = planta.Forma;
        if (!descer)
        {
            float alto = 0;
            for (float x = MathF.Max(f.Inicio, 0); x <= f.Fim; x += Passo) alto = MathF.Max(alto, Chao(planta.NoMapa(new(x, 0))));
            if (alto < piso + 40) return planta.Liga > 0 ? "Not enough rock on this side" : "No rock wall here: point at one, or press Tab to dig down";
            int pontos = 0, repetidos = 0;
            var tuneis = Todas.Where(o => !o.ParaBaixo && !o.EmRampa).ToArray();
            for (float x = f.Inicio; x <= f.Fim; x += Passo)
                for (float y = -f.Alcance; y <= f.Alcance; y += Passo)
                {
                    if (!f.Contem(new(x, y))) continue;
                    var m = planta.NoMapa(new(x, y));
                    pontos++;
                    if (!tuneis.Any(o => o.Pega(m, 0))) continue;
                    if (tuneis.Any(o => MathF.Abs(o.Piso - piso) > 1 && o.Pega(m, 0))) return "This would break into another dig at a different level";
                    repetidos++;
                }
            if (repetidos > pontos * 0.7f) return "This spot is already part of your base";
        }
        return _c.Terrain.Ids.Count + Abertas.Count() >= 1000 ? "The land can't take more than 1000 digs" : null;
    }

    /// Alguma obra já abriu o chão neste ponto?
    bool Aberto(Vector2 p, Obra? menos = null) => Todas.Any(o => o != menos && o.AbertaEm(p));

    /// Peça ligada que perdeu a vizinha: ninguém chega nela.
    bool Solta(Obra o) => o.Planta.Liga > 0 && !Aberto(o.Planta.Acesso, o) && !Abertas.Any(n => n != o && n.Pega(o.Planta.Acesso, 0));

    /// A forma grudada na parede mais perto do cursor, quando há uma.
    Alvo? Encaixar((Vector3 Origem, Vector3 Rumo) raio)
    {
        if (Modo.Ferramenta == Ferramenta.Rampa || raio.Rumo.Y >= -1e-3f) return null;
        bool descer = Modo.Ferramenta == Ferramenta.Descer;
        (Planta Planta, float Distancia, Obra Vizinha)? melhor = null;
        foreach (var o in Todas)
        {
            if (o.EmRampa || descer && !o.ParaBaixo || _canceladas.Contains(o.Id)) continue;
            if (Encaixe.NoPiso(o, raio.Origem, raio.Rumo) is not { } onde || Vector2.Distance(onde, o.Planta.Origem) > o.Planta.Forma.Alcance + 130) continue;
            if (Encaixe.Achar(o, onde, Modo.Forma, p => NaGrade(new(p.X, 0, p.Y))) is { } e && (melhor is not { } m || e.Distancia < m.Distancia))
                melhor = (e.Planta, e.Distancia, o);
        }
        if (melhor is not { } achado) return null;
        var (planta, _, vizinha) = achado;
        if (descer) planta = planta with { Liga = 0 }; // a céu aberto chega-se por cima
        float piso = vizinha.Piso;
        object agora = (planta, piso, descer, Todas.Count(), _canceladas.Count);
        if (agora.Equals(_mirado)) return _alvo;
        _mirado = agora;
        string? nao = vizinha.Pronta && !vizinha.AbertaEm(planta.Acesso) ? "That part was never dug" : Conferir(planta, piso, descer);
        var obra = nao is null ? Obra.Criar("", planta, piso, descer, _c.Terrain.ReadSamples) : null;
        return new(planta, piso, obra, obra is null ? nao ?? "Nothing left to dig here" : null, 0, vizinha);
    }

    /// A prévia sob o cursor e o clique.
    void Cavar(ModFrame quadro, List<Holograma.Figura> figuras)
    {
        bool clicou = Modo.Clicou;
        Modo.Clicou = false;
        Modo.SobreAmigo = quadro.Hovered is { } quem && quadro.Snapshot.Characters.FirstOrDefault(p => p.Id == quem)?.IsPlayer == true;
        Modo.Mira = ("", false);
        if (Modo.Desfazer)
        {
            Modo.Desfazer = false;
            quadro.Notify(Desfazer());
            _alvo = null;
        }

        bool cancelar = Modo.Cancelar, mandar = Modo.Mandar;
        Modo.Cancelar = Modo.Mandar = false;
        _apontada = null;
        if (quadro.ModalOpen) return;
        if (mandar) Mandar(quadro, null);
        var em = quadro.MovePoint(quadro.Pointer);
        var raio = quadro.Ray(quadro.Pointer);
        bool livre = quadro.Ctrl, rampa = Modo.Ferramenta == Ferramenta.Rampa, descer = Modo.Ferramenta == Ferramenta.Descer;
        Obra? sob = null;
        if (!livre || cancelar)
        {
            // Apontar o piso pega a peça; apontar a parede encaixa outra nela.
            if (raio is { } r)
                sob = Abertas.Where(o => !o.EmRampa && Encaixe.NoPiso(o, r.Origin, r.Direction) is { } p && o.Planta.Contem(p.X, p.Y)
                    && (cancelar || Encaixe.Achar(o, p, Modo.Forma, q => q) is not { Distancia: < 16 })).MaxBy(o => o.Piso);
            if (em is { } chao) sob ??= Abertas.FirstOrDefault(o => (o.EmRampa || o.ParaBaixo) && o.Pega(new(chao.X, chao.Z), 0));
        }
        if (cancelar)
        {
            quadro.Notify(sob is null ? "Point at a marked dig to cancel it" : Cancelar(sob), error: sob is null);
            (sob, _alvo, _mirado) = (null, null, null);
        }

        int gente = quadro.Selected.Count;
        if (sob is not null)
        {
            _apontada = sob.Id;
            bool solta = Solta(sob);
            Modo.Mira = (solta ? $"{sob.Nome}: nothing connects to it, X removes it"
                : gente == 0 ? $"{sob.Nome}: select people and click to dig it, X removes it"
                : $"{sob.Nome}: click to send {Pessoas(gente)} here, X removes it", solta);
            if (!clicou) return;
            if (solta) quadro.Notify($"{sob.Nome}: nothing connects to it", error: true);
            else Mandar(quadro, sob);
            return;
        }

        var personagem = gente == 0 ? null : quadro.Snapshot.Characters.FirstOrDefault(p => p.Id == quadro.Selected[0]);
        if (rampa && personagem is null)
        {
            Modo.Mira = ("Select the person the ramp starts from", true);
            return;
        }
        var mira = livre || raio is not { } cursor ? null : Encaixar(cursor);
        if (mira is null)
        {
            if (em is not { } alvo)
            {
                Modo.Mira = ("Point at the ground or a rock wall", false);
                return;
            }
            // De quem está perto, ou de onde se olha.
            var de = personagem is { Position: var ali } && (rampa || Vector3.Distance(ali, alvo) < AlcanceMaximo) ? ali : quadro.CameraEye;
            // Reler o terreno só quando a mira muda de lugar.
            static Vector3 Perto(Vector3 p) => new(MathF.Round(p.X / 6), MathF.Round(p.Y / 6), MathF.Round(p.Z / 6));
            object agora = (Perto(de), Perto(alvo), Modo.Ferramenta, Modo.Indice, Modo.Escala, HashCode.Combine(_c.Terrain.Ids.Count, Abertas.Count(), Todas.Count()));
            mira = _alvo is null || !agora.Equals(_mirado) ? Mirar(de, alvo) : _alvo;
            _mirado = agora;
        }
        _alvo = mira;

        if (mira.Obra is { } obra)
        {
            float horas = obra.Volume / (_ajustes.Speed * Math.Max(gente, 1)) * HorasPorSegundo;
            string medidas = obra.EmRampa ? FormattableString.Invariant($"{obra.Planta.Forma.Fim / 10:0} m long, {MathF.Atan(MathF.Abs(obra.Sobe)) * 180 / MathF.PI:0}°") : obra.Planta.Forma.Medidas;
            Modo.Mira = (FormattableString.Invariant($"{obra.Nome}, {medidas}{(mira.Vizinha is { } v ? $", joined to {v.Nome}" : "")}: {obra.Volume:#,0} m³, up to {Modo.Horas(horas)} for {Pessoas(Math.Max(gente, 1))}"), false);
        }
        else Modo.Mira = (mira.Motivo!, true);

        var cor = mira.Obra is null ? Holograma.Vermelho : Holograma.Azul;
        figuras.Insert(0, (rampa ? Holograma.Rampa(mira.Planta, mira.Piso, mira.Sobe, 0, cor, 1)
            : descer ? Holograma.De(mira.Planta, mira.Piso, mira.Obra?.Topo ?? mira.Piso + 60, cor, 1, 1)
            : Holograma.De(new Tunel((mira.Obra?.Planta ?? mira.Planta), mira.Piso, 0), Comeco(mira.Planta), cor, 1, 1)) with { Onda = 1 });
        if (!clicou) return;
        if (mira.Obra is null)
        {
            quadro.Notify(mira.Motivo!, error: true);
            return;
        }
        if (Obra.Criar(ProximoId(), mira.Planta, mira.Piso, descer, _c.Terrain.ReadSamples, mira.Sobe) is not { } nova) return;
        _marcadas.Add(nova);
        _c.Enqueue(new MarcarObra(nova) { Tick = 0 });
        (_alvo, _mirado) = (null, null);
    }

    static string Pessoas(int n) => n == 1 ? "1 person" : $"{n} people";

    /// De onde desenhar: a peça ligada a um vão já aberto começa na parede, para não sobrar no ar lá dentro.
    float Comeco(Planta p) => p.Liga > 0 && Aberto(p.Acesso) ? p.Soleira - 2 : float.MinValue;

    /// Manda os selecionados cavarem uma peça, ou a planta toda.
    void Mandar(ModFrame quadro, Obra? alvo)
    {
        int gente = quadro.Selected.Count;
        bool ha = Abertas.Any();
        quadro.Notify(!ha ? "Nothing is planned yet: click to place a shape" : gente == 0 ? "Select who is going to dig first"
            : alvo is null ? $"{Pessoas(gente)} sent to dig the whole plan" : $"{Pessoas(gente)} sent to the {alvo.Nome}", error: !ha || gente == 0);
        if (ha && gente > 0) _c.Enqueue(new MandarEscavar([.. quadro.Selected], alvo?.Id) { Tick = 0 });
    }

    #endregion

    /// De cada dez: três covis, três vazias, dois esconderijos, uma base de facção e uma ruína. Onde a grande não cabe, abre uma pequena.
    internal static Tipo Sortear(int semente) => new Random(semente * 13 + 5).Next(10) switch
    {
        < 3 => Tipo.Covil, < 6 => Tipo.Vazia, < 8 => Tipo.Esconderijo, 8 => Tipo.Base, _ => Tipo.Ruina,
    };

    Espalhador? _espalhador;

    Obra[] Obras => _trabalho?.Visiveis ?? [];

    IEnumerable<Obra> Todas => Obras.Concat(_marcadas);
    IEnumerable<Obra> Abertas => Todas.Where(o => !o.Pronta && !_canceladas.Contains(o.Id));

    string ProximoId() => (_c.Terrain.Ids.Concat(Todas.Select(o => o.Id)).Select(Numero).DefaultIfEmpty(0).Max() + 1)
        .ToString("D5", CultureInfo.InvariantCulture);

    /// Os túneis abertos, o que falta de cada obra, a prévia e os avisos.
    void Quadro(ModFrame quadro)
    {
        if (quadro.TitleOpen || quadro.BuildModeActive || quadro.PhotoModeActive) Modo.Ligar(false);
        if (quadro.TitleOpen || _trabalho is not { } trabalho)
        {
            _marcadas.Clear();
            Holograma.Figuras = [];
            return;
        }
        Vista.Desenhar(Obras, trabalho.Cavernas);
        if (trabalho.TemQuemCave) Guia.Apresentar();
        if (_espalhador?.Trabalho != trabalho)
        {
            _espalhador = new(_c, trabalho, caverna => caverna.Vala(_c.Terrain.ReadSamples));
            _marcadas.Clear();
            _alvo = null;
        }
        if (Vista.Olho is { } olho)
        {
            _espalhador.Quadro(olho);
            Vista.Olho = null;
        }
        _marcadas.RemoveAll(m => Array.Exists(Obras, o => o.Id == m.Id));
        _canceladas.RemoveWhere(id => !Array.Exists(Obras, o => o.Id == id && !o.Pronta));
        while (trabalho.Avisos.TryDequeue(out var aviso)) quadro.Notify(aviso.Texto, aviso.Erro);

        // Fora do modo, só um desenho fraco no chão e na rocha; no modo, a base inteira através dela, com o que já está pronto bem de leve.
        var centro = quadro.CameraTarget;
        float Longe(Obra o) => Vector2.Distance(o.Planta.Origem, new(centro.X, centro.Z));
        var abertas = Abertas.OrderBy(Longe).ToArray();
        var figuras = new List<Holograma.Figura>();
        float raioX = Modo.Ligado ? 0.7f : 0;
        foreach (var o in abertas)
        {
            if (figuras.Count == Holograma.Vagas - 1) break;
            float forca = !Modo.Ligado ? 0.25f : o.Id == _apontada ? 1 : o.Ordenada ? 0.85f : 0.7f; // a apontada brilha: é a que o clique e o X pegam
            var cor = Solta(o) ? Holograma.Vermelho : Holograma.Azul;
            figuras.Add((o.EmRampa ? Holograma.Rampa(o.Planta, o.Piso, o.Sobe, o.Avanco, cor, forca)
                : o.ParaBaixo ? Holograma.De(o.Planta, o.Piso, o.Topo, cor, forca, raioX)
                : Holograma.De(new Tunel(o.Planta, o.Piso, 0), o.Tunel is { } t ? t.Fim + 8 : Comeco(o.Planta), cor, forca, raioX)) with { Onda = o.Gente > 0 ? 1 : 0 });
        }
        if (Modo.Ligado)
            foreach (var o in Obras.Where(o => o is { Pronta: true, Tunel: not null } && Longe(o) < 1500).OrderBy(Longe))
            {
                if (figuras.Count == Holograma.Vagas - 1) break;
                figuras.Add(Holograma.De(o.Tunel!, float.MinValue, Holograma.Azul, 0.35f, 0.5f) with { Aberta = true, Ate = o.Tunel!.Fim });
            }
        var ordenadas = abertas.Where(o => o.Ordenada).OrderByDescending(o => o.Gente);
        Modo.Obras = [.. ordenadas.Select(o => (o.Nome, o.Progresso, o.Gente, o.Ritmo <= 0 ? 0 : (o.Volume - o.Feito) / o.Ritmo * HorasPorSegundo))];
        float falta = abertas.Sum(o => o.Volume - o.Feito);
        Modo.Plano = (abertas.Length, falta, (int)MathF.Ceiling(falta * _ajustes.Wear / Picareta.Dura));
        if (Modo.Ligado) Cavar(quadro, figuras);
        Holograma.Figuras = [.. figuras];
    }

    /// O último desfazer ainda não foi aplicado: outro agora leria um estado velho. Expira em 2 s (troca de mundo).
    bool Ocupado() => _pendente is { } p && Stopwatch.GetElapsedTime(p.Quando).TotalSeconds < 2
        && _c.Terrain.Find(p.Id) is not null;

    /// Tira só esta obra; o que já foi cavado fica.
    string Cancelar(Obra obra)
    {
        if (!_marcadas.Remove(obra)) _canceladas.Add(obra.Id);
        _c.Enqueue(new EncerrarObra(obra.Id) { Tick = 0 });
        return obra.Comecou ? $"{obra.Nome} canceled, what was dug stays" : $"{obra.Nome} canceled";
    }

    string Desfazer()
    {
        if (Ocupado()) return "Wait for the last one to finish";
        var ids = _c.Terrain.Ids.Where(i => Numero(i) > 0).ToArray(); // as cavernas também são remendos do terreno, e essas ficam
        // A última obra, mesmo a que ainda não abriu nada, se nada foi feito depois dela.
        if (Todas.LastOrDefault() is { } obra && !ids.Any(i => Numero(i) > Numero(obra.Id)))
        {
            if (!_marcadas.Remove(obra)) _canceladas.Add(obra.Id);
            _c.Enqueue(new CancelarObra(obra.Id) { Tick = 0 });
            if (ids.Contains(obra.Id)) _c.Terrain.Remove(obra.Id);
            return $"{obra.Nome} undone";
        }
        if (ids.Length == 0) return "Nothing to undo";
        string id = ids.MaxBy(Numero)!;
        _c.Terrain.Remove(id);
        _pendente = (id, Stopwatch.GetTimestamp());
        return "Last dig undone";
    }

    static int Numero(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;
}
