using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Ground;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Excavation;

public sealed record MarcarObra(Obra Obra) : SimCommand;
/// Um quadrado do mapa já sorteado, com a caverna que ganhou ou sem nenhuma.
public sealed record SemearCelula(int Celula, Caverna? Caverna, TerrainPatch? Vala) : SimCommand;
/// Some com a obra inteira.
public sealed record CancelarObra(string Id) : SimCommand;
/// Desiste do que falta; sem nada aberto, a obra some.
public sealed record EncerrarObra(string Id) : SimCommand;
/// Manda cavar uma peça, com o que falta para chegar nela, ou a planta toda.
public sealed record MandarEscavar(IReadOnlyList<CharacterId> Quem, string? Alvo = null) : SimCommand;

/// As obras, inclusive as prontas (o desenho do túnel precisa delas), e quem trabalha nelas. O trabalho "Dig" fica na lista de tarefas do personagem, como os do jogo;
/// só trabalha quem carrega a picareta. Tudo aqui roda no passo serial da simulação.
public sealed class Trabalho(string mod, Ajustes ajustes, Func<float, float, float> chao) : ITickSystem, IStateHashed, IModSaveData, IChooserOwner, IJobSource, INeedRateFilter
{
    public const TaskType Tipo = (TaskType)7310;
    const string Animacao = "stonemine";
    const string NaMao = "excavation-picareta";
    const float Perto = 22;
    const int Formato = 6; // do que vai no save
    const int Espera = 150; // ticks antes de tentar de novo um caminho que falhou

    public Meitou.Simulation.Population.PopulationData? Dados;
    readonly List<Obra> _obras = [];
    readonly Dictionary<CharacterId, long> _semCaminho = [];
    readonly Dictionary<CharacterId, long> _esperando = []; // desde quando a passagem recém-aberta ainda não é andável
    readonly Dictionary<CharacterId, TaskBar> _barras = []; // quem está com a picareta na mão

    readonly Dictionary<CharacterId, int> _falhas = [];
    readonly HashSet<CharacterId> _avisados = []; // de quem já se disse por que não cava

    /// Quem está batendo a picareta agora; a conta da fome lê de vários threads.
    volatile HashSet<CharacterId> _cavando = [];

    /// As obras em que já se pode bater: ordenadas, e com a passagem até elas aberta. Trocada inteira.
    volatile Obra[] _livres = [];
    readonly Dictionary<CharacterId, string> _alvos = []; // a peça a que cada um foi mandado
    readonly Dictionary<CharacterId, string> _onde = []; // em qual está, para não trocar no meio

    /// Recados para a linha de avisos do jogo.
    public readonly ConcurrentQueue<(string Texto, bool Erro)> Avisos = new();

    const string Agachado = "squat T";
    const float PorChapa = 20; // segundos de um leigo
    readonly Dictionary<CharacterId, (float Feito, TaskBar Barra)> _consertos = [];

    /// Alguém do jogador já conseguiu uma picareta.
    public volatile bool TemQuemCave;

    /// Cópia para a tela, trocada inteira a cada mudança.
    public volatile Obra[] Visiveis = [];

    /// As cavernas geradas, também trocadas inteiras.
    public volatile Caverna[] Cavernas = [];

    /// Os quadrados do mapa em que já se decidiu se há caverna.
    public volatile HashSet<int> Celulas = [];

    public void Register(ChooserRegistry chooser) => chooser.Jobs(Tipo, this);

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        (_ritmo, _fome, _desgaste) = (ajustes.Speed, ajustes.Hunger, ajustes.Wear);
        bool mudou = false;
        foreach (var comando in commands)
            switch (comando)
            {
                case MarcarObra m when !_obras.Exists(o => o.Id == m.Obra.Id): _obras.Add(m.Obra); break;
                case SemearCelula s when !Celulas.Contains(s.Celula):
                    Celulas = [.. Celulas, s.Celula];
                    if (s.Caverna is not { } nova || Ocupado(world, nova)) break;
                    Cavernas = [.. Cavernas, nova];
                    world.Defer(new SetTerrainPatch(s.Vala!.WithId(mod + "/" + s.Vala.Id)) { Tick = world.Tick + 1 });
                    break;
                case CancelarObra c: _obras.RemoveAll(o => o.Id == c.Id); break;
                case EncerrarObra e when _obras.Find(o => o.Id == e.Id) is { } obra:
                    (obra.Gente, obra.Ritmo) = (0, 0);
                    if (obra.Comecou) obra.Encerrar();
                    else _obras.Remove(obra);
                    mudou = true;
                    break;
                case MandarEscavar e:
                    mudou = true;
                    Ordenar(e.Alvo);
                    _avisados.ExceptWith(e.Quem);
                    foreach (var id in e.Quem)
                        if (world.Characters.TryResolveNext(id, out int slot) && world.Characters.Cold(slot) is { IsPlayer: true } cold)
                        {
                            if (!cold.Jobs.Exists(j => j.Type == Tipo)) cold.Jobs.Add(PermaJob.Untargeted(Tipo));
                            cold.Orders |= CharacterOrders.Jobs;
                            _semCaminho.Remove(id);
                            _onde.Remove(id);
                            if (e.Alvo is { } alvo) _alvos[id] = alvo;
                            else _alvos.Remove(id);
                            if (!TemPicareta(cold)) Avisar(cold, id, "has no pickaxe to dig with");
                            else if (Faminto(cold)) Avisar(cold, id, "is too hungry to dig");
                            DecisionSystem.Request(world, slot);
                        }
                    break;
                default: continue;
            }
        if (!mudou && Visiveis.Length == _obras.Count) return;
        Visiveis = [.. _obras];
        Liberar();
    }

    bool Aberto(Vector2 p, Obra menos) => _obras.Exists(o => o != menos && o.AbertaEm(p));

    /// A peça ainda por cavar de que esta depende.
    Obra? Anterior(Obra o) => _obras.Find(n => n != o && !n.Pronta && n.Pega(o.Planta.Acesso, 0));

    /// Marca a peça e o caminho até ela, ou tudo.
    void Ordenar(string? alvo)
    {
        if (alvo is null) _obras.ForEach(o => o.Ordenada = true);
        var o = alvo is null ? null : _obras.Find(o => o.Id == alvo);
        for (int n = 0; o is not null && n < 50; n++)
        {
            o.Ordenada = true;
            o = o.Planta.Liga == 0 || Aberto(o.Planta.Acesso, o) ? null : Anterior(o);
        }
    }

    /// Refaz o que se herda das vizinhas e a lista do que já dá para cavar.
    void Liberar()
    {
        foreach (var o in _obras)
            if (!o.Pronta) o.Herdar([.. _obras.Where(v => v != o && v.Comecou && !v.ParaBaixo && !v.EmRampa && MathF.Abs(v.Piso - o.Piso) < 1)]);
        _livres = [.. _obras.Where(o => o.Ordenada && !o.Pronta && (o.Planta.Liga == 0 || o.Comecou || Chega(o)))];
    }

    /// A vizinha já abriu a porta desta peça, na largura toda: senão quem cava ficaria sem onde pisar.
    bool Chega(Obra o)
    {
        if (!Aberto(o.Planta.Acesso, o)) return false;
        if (Anterior(o) is not { } vizinha) return true;
        float meia = o.Planta.Forma.MeiaLarguraEm(o.Planta.Soleira) + 9.5f; // a entrada pega um ponto a mais de cada lado
        for (float x = -12; x >= -48; x -= 18)
            for (float y = 0; y <= meia; y += 18)
                foreach (float lado in (float[])[1, -1])
                {
                    var p = o.Planta.NoMapa(new(o.Planta.Soleira + x, y * lado));
                    if (vizinha.Planta.Contem(p.X, p.Y) && !vizinha.AbertaEm(p)) return false;
                }
        return true;
    }

    /// Uma caverna em que não se entra some, e o quadrado dela é sorteado de novo. false quando o jogador está por ali.
    bool Tapar(World world, Caverna c)
    {
        if (Ocupado(world, c, 200)) return false;
        if (world.SystemOf<Meitou.Simulation.Population.PopulationSystem>() is { } populacao)
            foreach (var g in c.Grupos)
                if (world.Platoons.FindByTag(mod, g.Etiqueta) is { } p) populacao.DespawnPlatoon(world, p.Id);
        foreach (var b in world.Buildings.All.Where(b => b.TownBuilt && c.NaPlanta(b.Position.X, b.Position.Z)).ToList()) world.Buildings.Remove(b);
        Cavernas = [.. Cavernas.Where(o => o != c)];
        world.Defer(new RemoveTerrainPatch(mod + "/" + c.Id) { Tick = world.Tick + 1 });
        int quadrado = Espalhador.Quadrado(c.Boca);
        if (Celulas.Contains(quadrado) && (_refeitas[quadrado] = _refeitas.GetValueOrDefault(quadrado) + 1) <= 4)
        {
            Refazer = [.. Refazer, quadrado];
            Celulas = [.. Celulas.Where(q => q != quadrado)];
        }
        return true;
    }

    readonly Dictionary<int, int> _refeitas = [];

    /// Quadrados que perderam a caverna para uma pedra: neles a próxima não depende de sorte.
    public volatile HashSet<int> Refazer = [];

    /// O jogador construiu ou está em cima de onde a caverna abriria?
    bool Ocupado(World world, Caverna c, float folga = 150)
    {
        bool Perto(Vector3 p) => Vector2.Distance(new(p.X, p.Z), new(c.Origem.X, c.Origem.Z)) < c.Alcance + folga;
        bool Dele(Meitou.Simulation.Construction.BuildSite b) => !b.TownBuilt || !Array.Exists(Cavernas, o => o == c); // a mobília dos moradores não conta
        if (world.Buildings.All.Any(b => Dele(b) && Perto(b.Position)) || Cavernas.Any(o => o != c && Vector3.Distance(o.Origem, c.Origem) < o.Alcance + c.Alcance + 100)) return true;
        for (int s = 0; s < world.Characters.HighWater; s++)
            if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { IsPlayer: true } && Perto(world.Characters.Next[s].Position)) return true;
        return false;
    }

    /// O clique direito na picareta, dentro da mochila: para o que está fazendo e conserta.
    public bool Consertar(ItemUse uso)
    {
        var tabela = uso.World.Characters;
        if (!tabela.TryResolveNext(uso.User, out int slot) || tabela.Cold(slot) is not { IsPlayer: true } cold) return false;
        if (_consertos.ContainsKey(uso.User)) return true;
        string? nao = Picareta.Impede(cold);
        if (nao is not null)
        {
            Avisos.Enqueue(($"{cold.Name} {nao}", true));
            return true;
        }
        TaskStart.End(uso.World, slot, TaskEnd.Stopped);
        _consertos[uso.User] = (0, new TaskBar("Repairing pickaxe", 0));
        return true;
    }

    /// Cada conserto em andamento, uma chapa de cada vez, até ficar nova ou as chapas acabarem.
    void Consertos(World world)
    {
        foreach (var (id, (feito, barra)) in _consertos.ToArray())
        {
            if (!world.Characters.TryResolveNext(id, out int slot) || world.Characters.Cold(slot) is not { } cold)
            {
                _consertos.Remove(id);
                continue;
            }
            ref var n = ref world.Characters.Next[slot];
            string? fim = !n.Alive || cold.Medical is { Incapacitated: true } ? "" : feito > 0 && n.Task != (byte)CharacterTask.Idle ? "stopped repairing the pickaxe" : Picareta.Impede(cold);
            if (fim is not null)
            {
                if (cold.ModTaskBar == barra) cold.ModTaskBar = null;
                _consertos.Remove(id);
                if (fim.Length > 0 && fim != "has no worn pickaxe") Avisos.Enqueue(($"{cold.Name} {fim}", true));
                else if (fim.Length > 0) Avisos.Enqueue(($"{cold.Name} repaired the pickaxe", false));
                continue;
            }
            float ferreiro = Math.Clamp(cold.Stats?[StatsEnumerated.SmithingWeapon] ?? 0, 0, 100) / 100;
            float agora = feito + world.Settings.TickSeconds * (1 + ferreiro) / PorChapa;
            cold.Stats?.Gain(StatsEnumerated.SmithingWeapon, 0.01f * world.Settings.TickSeconds);
            cold.ModClip = new ModClip(Agachado, world.Tick);
            if (agora >= 1)
            {
                agora = 0.001f;
                var p = Picareta.De(cold)!;
                cold.Inventory!.RemoveOne(cold.Inventory.All().First(i => i.Record == Picareta.Chapa));
                p.Charges = MathF.Min(p.MaxCharges, p.Charges + Picareta.PorChapa(p, ferreiro));
                // Falta pouco: outra chapa seria desperdício.
                if (p.MaxCharges - p.Charges < 0.5f * Picareta.PorChapa(p, ferreiro))
                {
                    cold.ModTaskBar = null;
                    _consertos.Remove(id);
                    Avisos.Enqueue(($"{cold.Name} repaired the pickaxe", false));
                    continue;
                }
            }
            var nova = new TaskBar($"Repairing pickaxe {agora * 100:0}%", agora);
            cold.ModTaskBar = nova;
            _consertos[id] = (agora, nova);
        }
    }

    static bool TemPicareta(CharacterCold cold) => Picareta.De(cold) is not null;

    /// Abaixo de 1 o jogo já conta como fome de verdade: ninguém cava assim.
    static bool Faminto(CharacterCold cold) => cold.Medical is { Hunger: < 1 };

    float _ritmo = 1, _fome = 1, _desgaste = 1; // dos ajustes, copiados no passo serial

    /// Cavar dá muito mais fome; o painel do personagem mostra a mesma conta.
    public float Rate(World world, in NeedRateAsk ask) => ask.Kind == NeedKind.Hunger && _cavando.Contains(ask.Character) ? ask.Rate * _fome : ask.Rate;

    void Avisar(CharacterCold cold, CharacterId id, string porque)
    {
        if (_avisados.Add(id)) Avisos.Enqueue(($"{cold.Name} {porque}", true));
    }

    bool Falta => _livres.Length > 0;

    /// Onde esta pessoa trabalha agora: a peça a que foi mandada, ou a passagem que falta até ela; sem isso, a livre mais perto com menos gente.
    Obra Escolher(CharacterId id, Vector3 de, Dictionary<Obra, List<int>> equipes)
    {
        if (_alvos.TryGetValue(id, out string? alvo))
        {
            var o = _obras.Find(o => o.Id == alvo && !o.Pronta);
            if (o is null) _alvos.Remove(id);
            for (int n = 0; o is not null && n < 50; n++, o = Anterior(o))
                if (_livres.Contains(o)) return o;
        }
        var escolhida = (_onde.TryGetValue(id, out string? onde) ? Array.Find(_livres, o => o.Id == onde) : null)
            ?? _livres.MinBy(o => Vector2.Distance(Entrada(o), new(de.X, de.Z)) + 150 * (equipes.TryGetValue(o, out var e) ? e.Count : 0))!;
        _onde[id] = escolhida.Id;
        return escolhida;
    }

    static Vector2 Entrada(Obra o) => o.Posto(o.Para(0)!, 0);

    public DecisionCheck CanRun(World world, int slot, int k)
    {
        var cold = world.Characters.Cold(slot)!;
        if (!Falta) return DecisionCheck.No("nothing is marked to dig");
        if (_consertos.ContainsKey(world.Characters.IdOf(slot))) return DecisionCheck.No("repairing the pickaxe");
        if (!TemPicareta(cold)) return DecisionCheck.No("needs a pickaxe");
        if (_semCaminho.TryGetValue(world.Characters.IdOf(slot), out long ate) && world.Tick < ate) return DecisionCheck.No("can't reach the dig");
        if (Faminto(cold)) return DecisionCheck.No("too hungry to dig");
        return cold.Running is { Row: Tipo } ? DecisionCheck.Runs : DecisionCheck.Run;
    }

    public void Start(World world, int slot, int k) => Parar(world, slot, k); // Passo escolhe para onde andar

    static void Parar(World world, int slot, int k) =>
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, Tipo, TaskSource.Job) { Job = k });

    public void Stop(World world, int slot, int k) => TaskStart.End(world, slot, TaskEnd.Stopped);

    static void Andar(World world, int slot, int k, Vector2 ate) =>
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, Tipo, TaskSource.Job) { Job = k, Goal = ate, Mode = SpeedMode.Run });

    public void SlowWorld(World world)
    {
        Dados ??= world.SystemOf<Meitou.Simulation.Population.PopulationSystem>()?._data;
        foreach (var c in Cavernas)
            if (!c.Livre)
            {
                if (c.Povoada) Moradores.Cuidar(world, c, mod);
                if (c.Passagem.Conferir(world, c) is { } passa) c.Livre = passa || !Tapar(world, c);
            }
            else if (!c.Povoada) c.Povoada = Moradores.Por(world, c, mod);
            else
            {
                Moradores.Cuidar(world, c, mod);
                if (Dados is not null) Vida.Cuidar(world, c, Dados, mod, ajustes.Retake, (texto, erro) => Avisos.Enqueue((texto, erro)));
            }
        Consertos(world);

        var tabela = world.Characters;
        var equipes = new Dictionary<Obra, List<int>>();
        for (int s = 0; s < tabela.HighWater; s++)
        {
            if (!tabela.Next[s].Alive || tabela.Cold(s) is not { } cold) continue;
            if (cold.IsPlayer && world.Tick % 32 == 0 && TemPicareta(cold)) TemQuemCave = true; // de passagem, acerta as de saves antigos
            bool trabalha = Falta && cold.Running is { Row: Tipo } && cold.Jobs.Exists(j => j.Type == Tipo) && TemPicareta(cold) && !_consertos.ContainsKey(tabela.IdOf(s));
            if (trabalha && Faminto(cold))
            {
                Avisar(cold, tabela.IdOf(s), "is too hungry to keep digging");
                trabalha = false;
            }
            if (!trabalha)
            {
                Largar(cold, tabela.IdOf(s));
                if (cold.Running is { Row: Tipo }) TaskStart.End(world, s, TaskEnd.Stopped);
                continue;
            }
            var obra = Escolher(tabela.IdOf(s), tabela.Next[s].Position, equipes);
            if (!equipes.TryGetValue(obra, out var equipe)) equipes[obra] = equipe = [];
            equipe.Add(s);
        }

        var cavando = new HashSet<CharacterId>();
        foreach (var obra in _obras.ToArray())
        {
            if (!equipes.TryGetValue(obra, out var equipe))
            {
                (obra.Gente, obra.Ritmo) = (0, 0);
                continue;
            }
            TerrainPatch? terreno = null;
            int gente = 0;
            float total = 0;
            for (int i = 0; i < equipe.Count; i++)
            {
                if (obra.Para(i) is not { } mordida) break;
                float m3 = Passo(world, obra, equipe[i], Posto(world, obra, mordida, i));
                if (m3 <= 0) continue;
                gente++;
                total += m3;
                cavando.Add(tabela.IdOf(equipe[i]));
                terreno = obra.Bater(mordida, m3) ?? terreno;
            }
            (obra.Gente, obra.Ritmo) = (gente, total / world.Settings.TickSeconds);
            if (terreno is not null) Liberar();
            if (obra.Pronta) Avisos.Enqueue(($"{obra.Nome} finished", false));
            if (terreno is not null) world.Defer(new SetTerrainPatch(terreno.WithId(mod + "/" + terreno.Id)) { Tick = world.Tick + 1 });
        }
        if (!cavando.SetEquals(_cavando)) _cavando = cavando;
    }

    /// O posto mais perto da rocha que dá para pisar: a malha de navegação só lê um ponto do terreno a cada dois (36), e a borda dela pode ficar bem antes da parede.
    Vector2 Posto(World world, Obra obra, Mordida m, int indice)
    {
        foreach (float atras in (ReadOnlySpan<float>)[0, 9, 18, 27, 36, 45, -9, -18])
            for (float lado = 1; lado >= 0; lado -= 0.5f)
            {
                var p = obra.Posto(m, indice, atras, lado);
                if (world.Walkability.IsWalkable(p.X, p.Y, AlturaEm(obra, p) ?? obra.Piso)) return p;
            }
        // A céu aberto dá para bater de qualquer lado.
        if (obra.ParaBaixo || obra.EmRampa)
            for (float longe = 18; longe <= 72; longe += 9)
                for (int lado = 0; lado < 8; lado++)
                {
                    var (seno, cosseno) = MathF.SinCos((lado + indice) * MathF.PI / 4);
                    var p = obra.Planta.NoMapa(m.Centro + new Vector2(cosseno, seno) * longe);
                    if (AlturaEm(obra, p) is { } altura && world.Walkability.IsWalkable(p.X, p.Y, altura)) return p;
                }
        // Fundo demais para descer: trabalha-se da beirada, no lado mais perto.
        if (obra.ParaBaixo)
        {
            var f = obra.Planta.Forma;
            Vector2 meio = new((f.Inicio + f.Fim) / 2, 0);
            Vector2? melhor = null;
            for (float longe = 24; longe <= 78 && melhor is null; longe += 18)
                for (int lado = 0; lado < 24; lado++)
                {
                    var (seno, cosseno) = MathF.SinCos((lado + 0.5f * indice) * MathF.PI / 12);
                    Vector2 rumo = new(cosseno, seno), q = meio;
                    while (f.Contem(q)) q += rumo * 9;
                    var p = obra.Planta.NoMapa(q + rumo * longe);
                    if ((melhor is not { } b || Vector2.Distance(p, obra.Planta.NoMapa(m.Centro)) < Vector2.Distance(b, obra.Planta.NoMapa(m.Centro)))
                        && world.Walkability.IsWalkable(p.X, p.Y, AlturaEm(obra, p) ?? chao(p.X, p.Y))) melhor = p;
                }
            if (melhor is { } beirada) return beirada;
        }
        return obra.Posto(m, indice);
    }

    /// O chão de agora: na passagem entre duas peças, quem o rebaixou foi a vizinha.
    float? AlturaEm(Obra obra, Vector2 p) => !obra.AbertaEm(p) && _obras.Find(o => o.AbertaEm(p)) is { } outra ? outra.AlturaEm(p) : obra.AlturaEm(p);

    /// Um trabalhador num tick: anda até o posto ou cava. Devolve os m³ que tirou.
    float Passo(World world, Obra obra, int slot, Vector2 posto)
    {
        ref var n = ref world.Characters.Next[slot];
        var cold = world.Characters.Cold(slot)!;
        var id = world.Characters.IdOf(slot);
        int k = cold.Jobs.FindIndex(j => j.Type == Tipo);
        bool andando = n.Task == (byte)CharacterTask.GoTo;

        if (Vector2.Distance(new(n.Position.X, n.Position.Z), posto) > Perto)
        {
            if (andando)
            {
                Largar(cold, id);
                return 0;
            }
            // A navegação se refaz um pouco depois de cada mordida; antes disso o caminho daria a volta por cima.
            if (AlturaEm(obra, posto) is { } altura && !world.Walkability.IsWalkable(posto.X, posto.Y, altura))
            {
                if (!_esperando.TryGetValue(id, out long desde)) _esperando[id] = desde = world.Tick;
                if (world.Tick - desde < Espera) return 0;
                cold.WalkEnd = WalkEnd.Failed;
            }
            _esperando.Remove(id);
            if (cold.WalkEnd == WalkEnd.Failed)
            {
                _semCaminho[id] = world.Tick + Espera;
                // O chão recém-aberto leva um pouco para virar caminho: só avisa quem falha várias vezes seguidas.
                if ((_falhas[id] = _falhas.GetValueOrDefault(id) + 1) >= 4) Avisar(cold, id, "can't reach the dig");
                cold.WalkEnd = WalkEnd.None;
                TaskStart.End(world, slot, TaskEnd.Stopped);
                return 0;
            }
            Andar(world, slot, k, posto);
            return 0;
        }

        if (andando) Parar(world, slot, k);
        _falhas.Remove(id);
        n.Yaw = MathF.Atan2(obra.Planta.Frente.X, obra.Planta.Frente.Y);
        cold.ModClip = new ModClip(Animacao, world.Tick);
        if (!_barras.ContainsKey(id)) cold.SetBoneMesh(new BoneMesh(NaMao, "Pickaxe.mesh", "Bip01 Prop2", Vector3.Zero, Quaternion.Identity));
        cold.ModTaskBar = _barras[id] = new TaskBar($"Digging {obra.Progresso * 100:0}%", obra.Progresso);

        float Nivel(StatsEnumerated s) => Math.Clamp(cold.Stats?[s] ?? 0, 0, 100) / 100;
        float fraqueza = Math.Clamp((cold.Medical?.Hunger ?? 3) - 1, 0.5f, 1); // com fome rende até a metade
        cold.Stats?.Gain(StatsEnumerated.Labouring, 0.01f * world.Settings.TickSeconds);
        // m³ por segundo: 1 sem prática, 4 com prática e força no 100. Um túnel tem perto de 1500.
        float m3 = (1 + 2 * Nivel(StatsEnumerated.Labouring) + Nivel(StatsEnumerated.Strength)) * fraqueza * _ritmo * world.Settings.TickSeconds;
        // Quem tem prática estraga até a metade.
        if (Picareta.Gastar(cold, m3 * _desgaste * (1 - 0.5f * Nivel(StatsEnumerated.Labouring))) is { } aviso) Avisos.Enqueue(($"{cold.Name} {aviso}", true));
        return m3;
    }

    void Largar(CharacterCold cold, CharacterId id)
    {
        if (!_barras.Remove(id, out var barra)) return;
        cold.RemoveBoneMesh(NaMao);
        if (cold.ModTaskBar == barra) cold.ModTaskBar = null;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_obras.Count);
        h.Add(Cavernas.Length);
        foreach (var o in _obras)
        {
            h.Add(o.Feito);
            h.Add((o.Pronta ? 1 : 0) + (o.Ordenada ? 2 : 0));
        }
    }

    public void Write(Stream s)
    {
        var w = new BinaryWriter(s);
        w.Write(Formato);
        w.Write(_obras.Count);
        foreach (var o in _obras) o.Gravar(w);
        w.Write(Cavernas.Length);
        foreach (var c in Cavernas) c.Gravar(w);
        w.Write(Celulas.Count);
        foreach (int c in Celulas.Order()) w.Write(c);
        w.Flush();
    }

    public void Read(Stream s)
    {
        var r = new BinaryReader(s);
        int versao = r.ReadInt32();
        if (versao is not (>= 1 and <= Formato))
        {
            Avisos.Enqueue(("This save was made with a newer Excavation. Update the mod before you save, or its digs are lost", true));
            return;
        }
        for (int n = r.ReadInt32(); n > 0; n--) _obras.Add(Obra.Ler(r, versao));
        if (versao >= 2) Cavernas = [.. Enumerable.Range(0, r.ReadInt32()).Select(_ => Caverna.Ler(r, versao))];
        if (versao >= 3) Celulas = [.. Enumerable.Range(0, r.ReadInt32()).Select(_ => r.ReadInt32())];
        Visiveis = [.. _obras];
        Liberar();
    }
}
