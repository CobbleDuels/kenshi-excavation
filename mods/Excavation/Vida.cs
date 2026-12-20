using System.Numerics;
using Meitou.Game.Ui;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace Excavation;

/// A caverna faz parte do mundo: limpa, ela fica vazia uns dias e então vem gente ou bicho da região; ocupada, de tempos em tempos um rival a
/// disputa, com o jogador por perto ou não. Quem mora ou constrói nela recebe essa visita como um ataque, vindo de fora.
static class Vida
{
    const float Vizinhanca = 1500, Fuga = 3000, AteACidade = 25000;

    public static void Cuidar(World world, Caverna c, PopulationData dados, string mod, float dias, Action<string, bool> avisar)
    {
        if (world.Tick % 40 != c.Semente % 40) return;
        var gente = Jogador(world);
        bool dentro = gente.Exists(p => Dentro(c, p)), perto = gente.Exists(p => Vector2.Distance(new(p.X, p.Z), c.Boca) < Vizinhanca);
        if (world.Tick % 400 < 40) c.DoJogador = Construiu(world, c, dados);

        Desempatar(world, c, dados, mod, perto || dentro, avisar);
        // Numa disputa, a caverna é de quem ainda está lá.
        bool vencida = true;
        foreach (var g in c.Grupos)
            if (!Vencido(world, c, g, mod, dentro))
            {
                if (vencida && Pelotao(world, g, mod) is { } dono) (c.Quem, c.Bicho) = Moradores.Nome(dados, dono.TemplateId, dono.Faction);
                vencida = false;
            }

        // O mapa só mostra o que já se viu: de fora, que há uma caverna; de dentro, de quem ela é.
        if (dentro) c.Sabe = c.Quem;
        else if (c.Sabe is null && gente.Exists(p => Vector2.Distance(new(p.X, p.Z), c.Boca) < 450))
        {
            c.Sabe = "?";
            avisar("Found a cave. It is marked on the map", false);
        }

        bool ocupada = c.Grupos.Count > 0;
        if (ocupada)
        {
            c.Sumida = vencida ? c.Sumida + 1 : 0;
            // Um grupo que o jogo já tirou do mundo não conta mais, quando sobra outro.
            foreach (var g in c.Grupos) g.Faltas = Pelotao(world, g, mod) is null ? g.Faltas + 1 : 0;
            if (!vencida) c.Grupos.RemoveAll(g => g.Faltas >= 4);
            if (c.Sumida >= 4) Esvaziar(world, c, dados, mod, perto || dentro, avisar);
            if (vencida) return;
        }
        if (c.Limpa < 0) c.Limpa = world.GameHours;
        if (dias <= 0) return;
        var r = new Random(unchecked(c.Semente * 31 + c.Levas * 7919));
        if (world.GameHours - c.Limpa < dias * (ocupada ? 72 : 24) * (0.6 + r.NextDouble())) return; // tomar de alguém é mais raro
        if (ocupada && !dentro && !perto)
        {
            // Longe dos olhos a disputa já acabou: metade das vezes quem morava perdeu.
            if (r.Next(2) == 0 || !c.Grupos.TrueForAll(g => Pelotao(world, g, mod) is not { State: not PlatoonState.Unloaded }))
            {
                (c.Limpa, c.Levas) = (world.GameHours, c.Levas + 1);
                return;
            }
            var populacao = world.SystemOf<PopulationSystem>()!;
            foreach (var g in c.Grupos)
                if (Pelotao(world, g, mod) is { } velho) populacao.DespawnPlatoon(world, velho.Id);
            c.Grupos.Clear();
            c.Quem = "";
            ocupada = false;
        }

        bool sua = c.DoJogador = Construiu(world, c, dados);
        if (!sua && !ocupada && !dentro && r.Next(100) < 35)
        {
            // Desta vez ninguém quis.
            (c.Limpa, c.Levas) = (world.GameHours, c.Levas + 1);
            return;
        }
        Vector2? deFora = sua || perto || dentro ? LaFora(world, c, gente, r) : null;
        if ((sua || perto || dentro) && deFora is null || !Moradores.Por(world, c, mod, new(deFora, sua))) return; // sem chão pronto: tenta de novo já já
        (c.Limpa, c.Levas, c.Sumida) = (world.GameHours, c.Levas + 1, 0);
        if (c.Grupos.Count == 0) return;
        if (ocupada)
        {
            avisar("Fighting over a cave nearby: rivals are coming for it", false);
            return;
        }

        string onde = Cidade(world, dados, c.Boca) is { } s ? $" near {s.Town.Name}" : "";
        if (sua || dentro) avisar($"{c.Quem} are {(c.Bicho ? "prowling toward" : "coming to take")} {(sua ? "your" : "this")} cave{onde}", true);
        else if (c.PeloJogador) avisar(c.Bicho ? $"{c.Quem} moved into the cave you cleared{onde}" : $"{c.Quem} took over the cave you cleared{onde}", true);
        else return;
        c.Sabe = c.Quem;
    }

    static List<Vector3> Jogador(World world)
    {
        var gente = new List<Vector3>();
        for (int s = 0; s < world.Characters.HighWater; s++)
            if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { IsPlayer: true }) gente.Add(world.Characters.Next[s].Position);
        return gente;
    }

    static bool Dentro(Caverna c, Vector3 p) => c.NaPlanta(p.X, p.Z) && MathF.Abs(p.Y - c.PisoEm(p.X, p.Z)) < 25;

    static bool Construiu(World world, Caverna c, PopulationData dados) =>
        world.Buildings.All.Any(b => dados.IsPlayerFaction(world, b.Owner) && c.NaPlanta(b.Position.X, b.Position.Z));

    static Platoon? Pelotao(World world, Grupo g, string mod) => world.Platoons.Find(g.Pelotao) ?? world.Platoons.FindByTag(mod, g.Etiqueta);

    /// Ninguém do grupo defende mais a caverna: mortos, presos, longe demais, ou todos no chão com o jogador lá dentro.
    static bool Vencido(World world, Caverna c, Grupo g, string mod, bool jogadorDentro)
    {
        if (Pelotao(world, g, mod) is not { Dead: false } p) return true;
        if (p.State != PlatoonState.Loaded || world.Squads.Find(p.SquadId) is not { Members.Count: > 0 } esquadrao) return false;
        foreach (var id in esquadrao.Members)
        {
            if (!world.Characters.TryResolveNext(id, out int s) || !world.Characters.Next[s].Alive || world.Characters.Cold(s) is not { } cold) continue;
            if (cold.InSomething != HeldState.None || !cold.CarriedBy.IsNone || jogadorDentro && cold.Medical is { Incapacitated: true }) continue;
            var em = world.Characters.Next[s].Position;
            if (Vector2.Distance(new(em.X, em.Z), c.Boca) < Fuga) return false;
        }
        return true;
    }

    /// Quem perdeu vai embora quando acordar, com o comportamento que o grupo tinha no mundo.
    static void Soltar(World world, Platoon p, string mod)
    {
        p.ModTags.Remove(mod);
        PopulationSystem.HoldPlatoon(world, p.Id, mod, false);
        if (p is { SquadId: >= 0, Package: { } pacote }) world.Defer(new SetSquadPackages(p.SquadId, [new SquadPackage(0, pacote)]) { Tick = world.Tick + 1 });
    }

    /// Dois donos: perde a facção que ficou sem ninguém de pé enquanto a outra ainda tem.
    static void Desempatar(World world, Caverna c, PopulationData dados, string mod, bool perto, Action<string, bool> avisar)
    {
        var lados = c.Grupos.Select(g => (Grupo: g, Pelotao: Pelotao(world, g, mod))).Where(x => x.Pelotao is not null).GroupBy(x => x.Pelotao!.Faction).ToList();
        if (lados.Count < 2 || !c.Grupos.TrueForAll(g => Pelotao(world, g, mod) is null or { State: PlatoonState.Loaded })) return;
        var caidos = lados.Where(l => l.All(x => DePe(world, x.Pelotao!) == 0)).ToList();
        if (caidos.Count == 0 || caidos.Count == lados.Count) return;
        var dono = lados.First(l => !caidos.Contains(l)).First().Pelotao!;
        foreach (var lado in caidos)
        {
            if (perto) avisar($"{Moradores.Nome(dados, dono.TemplateId, dono.Faction).Nome} beat {Moradores.Nome(dados, lado.First().Pelotao!.TemplateId, lado.Key).Nome} and hold the cave", false);
            foreach (var (g, p) in lado)
            {
                Soltar(world, p!, mod);
                c.Grupos.Remove(g);
            }
        }
    }

    public static int DePe(World world, Platoon p) => world.Squads.Find(p.SquadId)?.Members.Count(id =>
        world.Characters.TryResolveNext(id, out int s) && world.Characters.Next[s].Alive && world.Characters.Cold(s) is { Medical: not { Incapacitated: true }, InSomething: HeldState.None }) ?? 0;

    static void Esvaziar(World world, Caverna c, PopulationData dados, string mod, bool jogador, Action<string, bool> avisar)
    {
        int antiga = -1;
        foreach (var g in c.Grupos)
            if (Pelotao(world, g, mod) is { } p)
            {
                antiga = p.Faction;
                Soltar(world, p, mod);
            }
        string quem = c.Quem;
        bool bicho = c.Bicho;
        c.Grupos.Clear();
        (c.Quem, c.Bicho, c.Limpa, c.Sumida, c.PeloJogador) = ("", false, world.GameHours, 0, jogador);
        if (!jogador) return;
        c.Sabe = "";
        avisar(c.DoJogador ? $"Your cave is safe again: {quem} beaten" : $"Cave cleared: {quem} beaten", false);

        // Uma caverna a menos para roubar caravana: a cidade mais perto fica sabendo.
        if (Cidade(world, dados, c.Boca) is not { } cidade) return;
        int dona = dados.FactionOfSite(cidade.Index), eu = dados.PlayerFactionOf(world);
        if (antiga < 0) antiga = dados.FactionIndex(Moradores.FaccaoDe(dados, quem));
        var relacoes = dados.Relations;
        if (dona == antiga || antiga >= 0 && !bicho && relacoes.Get(dona, antiga) > 0) return;
        float quanto = bicho ? 2 : c.Tipo == Tipo.Base ? 8 : 4;
        if (relacoes.Get(dona, eu) >= 50) return;
        PlayerRelations.Add(world, relacoes, dona, eu, quanto, new(RelationCauseType.Deed), "a cave cleared");
        avisar($"{cidade.Town.Name} is safer now: {dados.Db.Find(dados.FactionId(dona) ?? "")?.Name} relations +{quanto:0}", false);
    }

    /// A cidade habitada mais perto.
    static TownSite? Cidade(World world, PopulationData dados, Vector2 de)
    {
        (TownSite? Site, float Longe) melhor = (null, AteACidade);
        foreach (var s in dados.Sites)
        {
            int dona = dados.FactionOfSite(s.Index);
            if (dona < 0 || dados.IsPlayerFaction(world, dona) || !Moradores.TemCidade(dados.FactionId(dona) ?? "") || s.Town.Name.Length == 0) continue;
            float longe = Vector2.Distance(new(s.Position.X, s.Position.Z), de);
            if (longe < melhor.Longe) melhor = (s, longe);
        }
        return melhor.Site;
    }

    /// Um ponto andável do lado de fora, longe dos olhos do jogador.
    static Vector2? LaFora(World world, Caverna c, List<Vector3> gente, Random r)
    {
        for (int i = 0; i < 24; i++)
        {
            // Na frente da boca, abrindo para os lados quando não há chão.
            float lado = (r.NextSingle() - 0.5f) * MathF.PI * (0.5f + i / 24f);
            var p = c.Boca + Caverna.ParaFora(c.Frente, lado) * (1400 + 900 * r.NextSingle());
            if (world.Walkability.IsWalkable(p.X, p.Y) && !gente.Exists(g => Vector2.Distance(new(g.X, g.Z), p) < 700)) return p;
        }
        return null;
    }
}

/// As cavernas que o jogador já achou, no mapa-múndi do jogo.
sealed class Mapa(Func<Trabalho?> trabalho) : IUiExtension
{
    static readonly Vector4 Vermelho = new(0.95f, 0.45f, 0.35f, 1), Verde = new(0.55f, 0.9f, 0.5f, 1), Cinza = new(0.75f, 0.75f, 0.7f, 1), Amarelo = new(0.95f, 0.85f, 0.45f, 1);

    public string Id => "excavation-map";

    public void Register(UiRegistration registration) => registration.AddMapMarkers(_ => Marcas());

    IEnumerable<UiMapMarker> Marcas()
    {
        foreach (var c in trabalho()?.Cavernas ?? [])
        {
            if (c.Sabe is not { } sabe) continue;
            var (grupo, cor, linha) = c.DoJogador ? ("Outpost", Verde, "Yours") : sabe switch
            {
                "" => ("SmallPlace", Cinza, "Empty"), "?" => ("SmallPlace", Amarelo, "Unexplored"), _ => ("Nest", Vermelho, sabe),
            };
            yield return new(c.Boca, grupo, cor, "Cave", $"Cave\nLast seen\t{linha}", 0, 0.8f);
        }
    }
}
