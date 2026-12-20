using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;

namespace Excavation;

/// Quem mora numa caverna e o que há nela. Os bichos, os bandidos e as facções são os que o jogo já põe naquela região.
static class Moradores
{
    // Comportamentos do jogo: ataca quem aparecer, ou só inimigo; nos dois casos sem sair andando pelo mapa.
    const string AtacaTodos = "47957-rebirth.mod", AtacaInimigos = "96361-rebirth.mod";
    const string AranhasRobo = "62778-rebirth.mod", Segurancas = "55647-rebirth.mod", MaquinasAntigas = "42085-rebirth.mod", Selvagens = "3943-gamedata.base";
    const string BandidosDoPo = "1302-gamedata.base", FaccaoDoPo = "200-gamedata.base";

    static readonly HashSet<string> Bandidos =
    [
        FaccaoDoPo, "1305-gamedata.base", "1085-gamedata.base", "16860-gamedata.base", "96156-rebirth.mod", "42022-rebirth.mod", "54297-rebirth.mod",
        "42235-rebirth.mod", "96175-rebirth.mod", "1532482-__May 18 2.mod", "66292-rebirth.mod", "63028-Dialogue.mod", "95512-rebirth.mod",
    ];
    static readonly HashSet<string> Maiores =
    [
        "518-gamedata.base", "18893-rebirth.mod", "51638-rebirth.mod", "51652-rebirth.mod", "42257-rebirth.mod", "51357-rebirth.mod", // canibais, névoa, ninjas do pântano, sabres, berserkers, Kral
        "11624-Dialogue (10).mod", "1083-gamedata.base", "defaultEmpireFactionSID", "56777-Dialogue.mod", "57737-rebirth.mod", "56595-Dialogue.mod", // shek, nação sagrada, cidades unidas, colmeia do sul, legião, ossos
        "62805-rebirth.mod", "62806-rebirth.mod", "62792-rebirth.mod", "96261-rebirth.mod", "96359-rebirth.mod", "97613-rebirth.mod", // reavers, caranguejo, bandidos esqueleto, gorrillo, homens-peixe, thralls
        "55101-rebirth.mod", "54587-rebirth.mod", "49377-rebirth.mod", "18007-rebirth.mod", "16855-gamedata.base", "1084-gamedata.base", // caçadores de escravos, manhunters, flotsam, dragão negro, caça-canibais, escravagistas
    ];
    /// As donas de cidade, que se importam com o que há em volta: shek, nação sagrada, cidades unidas e suas fazendas, colmeias, caçadores de tecnologia,
    /// comerciantes, mongrel, pântano, antiescravagistas, flotsam.
    static readonly HashSet<string> Cidades =
    [
        "11624-Dialogue (10).mod", "1083-gamedata.base", "defaultEmpireFactionSID", "51646-Dialogue.mod", "56777-Dialogue.mod", "18000-gamedata.base",
        "1233-gamedata.base", "1088-gamedata.base", "18891-rebirth.mod", "41162-Dialogue.mod", "48814-Dialogue.mod", "58229-Dialogue.mod", "49377-rebirth.mod",
    ];
    static readonly string[] Feras = ["wolf", "spider", "skimmer", "gorillo", "beak", "crab", "bat", "raptor"];
    static readonly string[] ForaDaCaverna = ["caravan", "lost", "escape", "solo skeleton", "invasion", "dead", "alive", "broken", "override", "diaspora", "weakened", "robot", "massive", "elder", "mega"];

    const string Fogueira = "16848-nodes_otto1.mod", Cama = "16845-nodes_otto1.mod", Bau = "3466-otto.mod", Tocha = "5437-new_furniture_otto.mod", TochaGrande = "44905-rebirth.mod", Jaula = "1783-gamedata.base",
        Caixas = "5193-TwoStorey.mod", Trono = "56107-Newwworld.mod", Barris = "896-gamedata.base";
    static readonly string[] Tendas = ["18026-small_changes_otto.mod", "2330-Cannibals.mod", "2614-Cannibals.mod"];
    const string TendaGrande = "18028-small_changes_otto.mod";
    const string CasaAntiga = "3793-TwoStorey.mod", Maquina = "48455-rebirth.mod", CamaDeRobo = "64650-Newwworld.mod", Refinaria = "42169-gamedata.base", CaixaAntiga = "14394-Newwworld.mod";

    static readonly (string Item, int Maximo)[] Comum =
    [
        ("1866-gamedata.base", 6),      // ferro bruto
        ("42158-gamedata.base", 4),     // cobre
        ("42159-gamedata.base", 3),     // chapas de ferro
        ("42334-changes_otto.mod", 3),  // carne seca
        ("209-gamedata.base", 1),       // primeiros socorros
        ("5348-gamedata.base", 1),      // lanterna
        (Picareta.Item, 1),
    ];
    static readonly string[] Raro =
    [
        "43953-rebirth.mod",            // livro de ciência antiga
        "43951-rebirth.mod",            // pesquisa de engenharia
        "43395-changes_otto.mod",       // músculo de esqueleto
        "1359-gamedata.base",           // primeiros socorros avançado
    ];

    readonly record struct Turma(string Modelo, string Faccao);

    /// Quem vem ocupar uma caverna vazia. DeFora: nasce ali e vem andando; sem isso já está lá dentro. Ocupada: o jogador mora nela.
    public readonly record struct Leva(Vector2? DeFora, bool Ocupada);

    /// Como chamar um grupo: a facção, ou o nome do bicho.
    public static (string Nome, bool Bicho) Nome(PopulationData dados, string modelo, int faccao)
    {
        string dono = dados.Db.Find(dados.FactionId(faccao) ?? "")?.Name ?? "Somebody";
        if (dados.Db.Find(modelo) is not { } turma || turma.GetReferences("squad").Count + turma.GetReferences("leader").Count > 0) return (dono, false);
        string? bicho = turma.GetReferences("animals").Select(a => dados.Db.Find(a.TargetStringId)?.Name).FirstOrDefault(n => !string.IsNullOrEmpty(n));
        if (bicho is not null && !bicho.EndsWith('s')) bicho += "s";
        return (bicho ?? dono, bicho is not null);
    }

    public static string FaccaoDe(PopulationData dados, string nome) => Bandidos.Concat(Maiores).FirstOrDefault(f => dados.Db.Find(f)?.Name == nome) ?? "";

    /// Bandido não agradece por uma caverna limpa.
    public static bool TemCidade(string faccao) => Cidades.Contains(faccao);

    /// false enquanto o chão da caverna ainda não é andável.
    public static bool Por(World world, Caverna caverna, string mod, Leva? leva = null)
    {
        var salas = caverna.Salas;
        if (!Array.TrueForAll(salas, s => world.Walkability.IsWalkable(s.X, s.Z, s.Y))) return false;
        if (world.SystemOf<PopulationSystem>() is not { } populacao || world.SystemOf<ConstructionSystem>() is not { } obras) return true;

        var dados = populacao._data;
        var r = new Random(unchecked(caverna.Semente + (leva is null ? 0 : 104729 * (caverna.Levas + 1))));
        var raios = caverna.Raios;
        int funda = Enumerable.Range(0, salas.Length).MaxBy(i => Vector2.DistanceSquared(Plano(salas[i]), caverna.Boca));
        int maior = Enumerable.Range(0, salas.Length).MaxBy(i => raios[i]);
        var (feras, gente, acampamento) = DaRegiao(dados, caverna.Boca);
        if (leva is { } vinda)
        {
            Chegar(vinda);
            return true;
        }

        caverna.Acampada = caverna.Tipo is not (Tipo.Covil or Tipo.Vazia);
        switch (caverna.Tipo)
        {
            case Tipo.Covil:
                var bicho = feras.Count > 0 ? feras[r.Next(feras.Count)] : new(AranhasRobo, MaquinasAntigas);
                Morar(bicho, funda, r.Next(3, 7), AtacaTodos, false);
                if (salas.Length > 2) Morar(bicho, 1 + r.Next(salas.Length - 1), r.Next(1, 4), AtacaTodos, true);
                break;

            case Tipo.Esconderijo:
            {
                var turma = Sortear(Bandidos, Sortear(Maiores, new(BandidosDoPo, FaccaoDoPo)));
                Morar(turma, maior, r.Next(4, 8), Jeito(turma), false);
                Morar(turma, maior, 2, Jeito(turma), true);
                Acampar(turma.Faccao, maior, r.Next(2, 4), false);
                break;
            }

            case Tipo.Base:
            {
                var turma = Sortear(Maiores, Sortear(Bandidos, new(BandidosDoPo, FaccaoDoPo)));
                string jeito = Jeito(turma);
                Morar(turma, maior, 8, jeito, false);
                for (int i = 0; i < 3; i++) Morar(turma, i == 0 ? 0 : maior, r.Next(3, 6), jeito, true);
                for (int i = 0; i < salas.Length; i++)
                {
                    if (i != maior) Morar(turma, i, r.Next(2, 5), jeito, false);
                    Acampar(turma.Faccao, i, i == maior ? 8 : 3, i == maior);
                }
                break;
            }

            case Tipo.Ruina:
                Morar(new(Segurancas, MaquinasAntigas), maior, r.Next(3, 6), AtacaTodos, false);
                Morar(new(AranhasRobo, MaquinasAntigas), maior, r.Next(2, 5), AtacaTodos, true);
                Laboratorio();
                break;
        }

        bool habitada = caverna.Tipo is Tipo.Esconderijo or Tipo.Base;
        for (int i = 0; i < salas.Length; i++)
            for (int n = r.Next(1, habitada ? 6 : 3); n > 0; n--)
            {
                var (item, maximo) = Comum[r.Next(Comum.Length)];
                Largar(item, r.Next(1, maximo + 1), salas[i], raios[i] * 0.5f);
            }
        for (int n = caverna.Tipo is Tipo.Ruina or Tipo.Base ? 4 : 1; n > 0; n--)
            Largar(Raro[r.Next(Raro.Length)], 1, n > 1 ? salas[maior] : caverna.Beco, n > 1 ? raios[maior] * 0.6f : 6);
        return true;

        // Robô antigo não volta; de resto, o tamanho da caverna puxa para quem cabe nela, e sempre gente ou bicho desta região.
        void Chegar(Leva vinda)
        {
            feras.RemoveAll(f => f.Faccao == MaquinasAntigas || dados.Db.Find(f.Modelo)?.Name.Contains("lone", StringComparison.OrdinalIgnoreCase) == true);
            // Rival, e não reforço: quem disputa é sempre outro.
            if (caverna.Grupos.Count > 0)
            {
                feras.RemoveAll(f => Nome(dados, f.Modelo, dados.FactionIndex(f.Faccao)).Nome == caverna.Quem);
                gente.RemoveAll(g => Nome(dados, g.Modelo, dados.FactionIndex(g.Faccao)).Nome == caverna.Quem);
            }
            bool disputa = caverna.Grupos.Count > 0;
            var (bicho, maiores) = caverna.Tipo switch { Tipo.Covil => (60, 8), Tipo.Vazia => (50, 10), Tipo.Esconderijo => (30, 15), Tipo.Ruina => (35, 25), _ => (20, 50) };
            int sorte = r.Next(100);
            Turma nenhuma = default;
            var turma = sorte < bicho && feras.Count > 0 ? feras[r.Next(feras.Count)]
                : sorte >= 100 - maiores ? Sortear(Maiores, Sortear(Bandidos, nenhuma)) : Sortear(Bandidos, Sortear(Maiores, nenhuma));
            if (turma.Modelo is null)
            {
                if (feras.Count == 0) return;
                turma = feras[r.Next(feras.Count)];
            }
            bool fera = feras.Contains(turma), grande = caverna.Tipo == Tipo.Base;
            string jeito = fera || disputa || vinda.Ocupada ? AtacaTodos : Jeito(turma);
            Morar(turma, maior, grande ? 8 : fera ? r.Next(3, 7) : r.Next(4, 8), jeito, false);
            Morar(turma, maior, r.Next(2, 4), jeito, true);
            if (grande && !fera)
                for (int i = 0; i < salas.Length; i++)
                    if (i != maior) Morar(turma, i, r.Next(2, 5), jeito, i % 2 == 0);
            if (vinda.DeFora is not null || caverna.Grupos.Count == 0) return; // com o jogador por perto nada aparece do nada
            if (!fera && !caverna.Acampada)
            {
                Acampar(turma.Faccao, maior, r.Next(2, 4), false);
                caverna.Acampada = true;
            }
            // O que trouxeram, ou o que sobrou de quem eles pegaram.
            for (int i = 0; i < salas.Length; i++)
                if (r.Next(3) > 0)
                {
                    var (item, maximo) = Comum[r.Next(Comum.Length)];
                    Largar(item, r.Next(1, maximo + 1), salas[i], raios[i] * 0.5f);
                }
            if (r.Next(grande ? 2 : 5) == 0) Largar(Raro[r.Next(Raro.Length)], 1, salas[maior], raios[maior] * 0.6f);
        }

        // Bandido e facção hostil atacam quem entrar; as outras só inimigo.
        string Jeito(Turma turma) => dados.Db.Find(turma.Faccao)?.GetInt("default relation") < 0 || Bandidos.Contains(turma.Faccao) ? AtacaTodos : AtacaInimigos;

        Turma Sortear(HashSet<string> faccoes, Turma senao)
        {
            var daqui = gente.FindAll(t => faccoes.Contains(t.Faccao));
            return daqui.Count > 0 ? daqui[r.Next(daqui.Count)] : senao;
        }

        void Morar(Turma turma, int sala, int quantos, string comportamento, bool ronda)
        {
            // Alguns grupos do jogo saem vazios do sorteio; aí vai outro da mesma facção.
            int id = -1;
            foreach (var t in feras.Concat(gente).Where(t => t.Faccao == turma.Faccao && feras.Contains(t) == feras.Contains(turma)).OrderBy(_ => r.Next()).Prepend(turma))
            {
                id = populacao.SpawnPlatoon(world, dados.FactionIndex(t.Faccao), t.Modelo, 0, leva?.DeFora ?? Plano(salas[sala]), 0, leva?.DeFora is null ? raios[sala] * 0.6f : 120, maxMembers: quantos);
                if (id < 0) continue;
                turma = t;
                break;
            }
            if (id >= 0)
            {
                // Seguro pelo mod, para o jogo não o mandar passear entre cidades fora da tela; a etiqueta o acha depois de carregar.
                string etiqueta = $"{caverna.Id}/{(leva is null ? "" : $"{caverna.Levas + 1}.")}{caverna.Grupos.Count}";
                if (caverna.Grupos.Count == 0) (caverna.Quem, caverna.Bicho) = Nome(dados, turma.Modelo, dados.FactionIndex(turma.Faccao));
                PopulationSystem.HoldPlatoon(world, id, mod, true);
                world.Platoons.Find(id)!.ModTags[mod] = etiqueta;
                caverna.Grupos.Add(new(etiqueta, comportamento, ronda) { Pelotao = id });
            }
        }

        void Acampar(string faccao, int sala, int camas, bool sede)
        {
            var centro = Plano(salas[sala]);
            float raio = raios[sala];
            Construir(Fogueira, centro, 0);
            string[] moveis = acampamento.TryGetValue(faccao, out var proprios) ? proprios : [];
            float a = r.NextSingle() * MathF.Tau;
            // Camas viradas para o fogo, depois o que ficar encostado nas paredes.
            for (int i = 0; i < camas; i++, a += MathF.Tau / camas) Construir(Cama, centro + Para(a) * MathF.Min(raio * 0.42f, 60), a);
            a += 0.4f;
            var resto = new List<string> { Bau, Tocha, Caixas };
            if (sede) resto.AddRange([Tocha, Bau, Tocha, Bau, TochaGrande, Barris, Tocha, Caixas, TochaGrande, Jaula, Tocha, Jaula, TochaGrande]);
            else if (raio > 70) resto.Add(TochaGrande);
            resto.AddRange(moveis.OrderBy(_ => r.Next()).Take(sede ? 6 : 2));
            for (int i = 0; i < resto.Count; i++) Construir(resto[i], centro + Para(a + i * MathF.Tau / resto.Count) * raio * 0.74f, a + i * MathF.Tau / resto.Count);
            if (raio < 85) return;
            for (int i = 0, n = sede ? 4 : 1; i < n; i++)
                Construir(sede && i == 0 ? TendaGrande : Tendas[r.Next(Tendas.Length)], centro + Para(a + 0.35f + i * MathF.Tau / n) * raio * 0.74f, a + i * MathF.Tau / n);
            // O fogo do jogo alcança 14 m e a tocha 7: um salão grande precisa de vários.
            for (int i = 0, n = sede ? 4 : 1; i < n; i++) Construir(Fogueira, centro + Para(a + 0.8f + i * MathF.Tau / n) * raio * 0.6f, 0);
            if (sede) Construir(Trono, centro + Para(a + 0.35f + 0.5f) * raio * 0.5f, a + 0.85f);

            void Construir(string peca, Vector2 onde, float giro) => Montar(peca, faccao, onde, giro, 12);
        }

        /// A estrutura antiga no meio do salão, máquinas em volta.
        void Laboratorio()
        {
            var centro = Plano(salas[maior]);
            float raio = raios[maior], a = r.NextSingle() * MathF.Tau;
            Montar(CasaAntiga, MaquinasAntigas, centro, a, 100);
            string[] pecas = [Refinaria, Maquina, CaixaAntiga, Maquina, CamaDeRobo, CaixaAntiga, Maquina, CamaDeRobo, Maquina, CaixaAntiga];
            for (int i = 0; i < pecas.Length; i++)
                Montar(pecas[i], MaquinasAntigas, centro + Para(a + 0.6f + i * MathF.Tau / pecas.Length) * raio * 0.8f, a + i * 1.3f, i == 0 ? 30 : 10);
        }

        void Montar(string peca, string faccao, Vector2 onde, float giro, float folga)
        {
            if (caverna.Folga(onde.X, onde.Y) < folga || obras.Data(peca) is not { } planta) return;
            var lugar = new Vector3(onde.X, caverna.PisoEm(onde.X, onde.Y), onde.Y);
            obras.NewSite(world, new PlannedBuilding(peca, lugar, Quaternion.CreateFromAxisAngle(Vector3.UnitY, giro)), planta, true, dados.FactionIndex(faccao),
                assignTown: false, townBuilt: true);
            world.Buildings.Touch();
        }

        void Largar(string item, int quantos, Vector3 onde, float raio)
        {
            if (dados.Items.Create(item, quantos) is not { } coisa) return;
            if (item == Picareta.Item) coisa.Charges = coisa.MaxCharges * (0.2f + 0.5f * r.NextSingle()); // abandonada, já usada
            var p = Plano(onde) + Para(r.NextSingle() * MathF.Tau) * r.NextSingle() * raio;
            world.GroundItems.Place(coisa, new(p.X, caverna.PisoEm(p.X, p.Y), p.Y), r.NextSingle() * MathF.Tau, null, -1);
        }
    }

    /// Os bichos, os grupos armados e a mobília dos acampamentos da região, tirados dos dados do jogo.
    static (List<Turma> Feras, List<Turma> Gente, Dictionary<string, string[]> Acampamento) DaRegiao(PopulationData dados, Vector2 onde)
    {
        List<Turma> feras = [], gente = [];
        var moveis = new Dictionary<string, string[]>();
        if (dados.BiomeGroupAt(onde) is not { } id || dados.Db.Find(id) is not { } regiao) return (feras, gente, moveis);

        foreach (var ninho in regiao.GetReferences("nests"))
        {
            if (dados.Db.Find(ninho.TargetStringId) is not { } lugar) continue;
            string? dono = lugar.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault();
            if (dono is not null && lugar.GetReferences("debris building") is { Count: > 0 } m) moveis[dono] = [.. m.Select(x => x.TargetStringId)];
            foreach (var morador in lugar.GetReferences("roaming squads")) Ver(morador.TargetStringId, dono);
        }
        foreach (var andarilho in regiao.GetReferences("homeless spawns")) Ver(andarilho.TargetStringId, null);
        return (feras, gente, moveis);

        void Ver(string modelo, string? dono)
        {
            if (dados.Db.Find(modelo) is not { Type: FcsRecordType.SquadTemplate } turma) return;
            string nome = turma.Name.ToLowerInvariant();
            string faccao = turma.GetReferences("faction").Select(f => f.TargetStringId).LastOrDefault() ?? dono ?? Selvagens;
            bool pessoas = turma.GetReferences("squad").Count + turma.GetReferences("leader").Count > 0;
            if (!pessoas)
            {
                bool robo = faccao == MaquinasAntigas;
                if (turma.GetReferences("animals").Count > 0 && (robo || Array.Exists(Feras, nome.Contains)) && !nome.Contains("massive") && !nome.Contains("levi") && !nome.Contains("army")) feras.Add(new(modelo, faccao));
            }
            else if ((Bandidos.Contains(faccao) || Maiores.Contains(faccao)) && !Array.Exists(ForaDaCaverna, nome.Contains)) gente.Add(new(modelo, faccao));
        }
    }

    /// Prende cada grupo à caverna assim que ele aparece e faz as rondas.
    public static void Cuidar(World world, Caverna caverna, string mod)
    {
        if (caverna.Grupos.Count == 0 || world.Tick % 40 != caverna.Semente % 40) return;
        Vector3[]? rondas = null;
        // Um dia sim, outro não, quem faz ronda sai de dia para caçar ou assaltar em volta; de noite todos voltam.
        int hora = world.Hour, dia = (int)(world.GameHours / 24);
        bool saida = caverna.Tipo != Tipo.Ruina && hora is >= 8 and < 18 && (caverna.Semente + dia) % 2 == 0;
        // Numa disputa, cada lado procura quem do outro ainda está de pé.
        var rivais = new List<(int Faccao, Vector3 Onde)>();
        var donos = caverna.Grupos.Select(g => world.Platoons.Find(g.Pelotao)).OfType<Meitou.Simulation.Factions.Platoon>().ToList();
        if (donos.Exists(p => p.Faction != donos[0].Faction))
            foreach (var p in donos)
                foreach (var id in world.Squads.Find(p.SquadId)?.Members ?? [])
                    if (world.Characters.TryResolveNext(id, out int s) && world.Characters.Next[s].Alive && world.Characters.Cold(s) is { Medical: not { Incapacitated: true } })
                        rivais.Add((p.Faction, world.Characters.Next[s].Position));
        foreach (var grupo in caverna.Grupos)
        {
            if (grupo.Pelotao < 0 && !grupo.Procurado) (grupo.Pelotao, grupo.Procurado) = (world.Platoons.FindByTag(mod, grupo.Etiqueta)?.Id ?? -1, true);
            // Fora da tela, quem se afastou volta para casa.
            if (world.Platoons.Find(grupo.Pelotao) is { State: Meitou.Simulation.Factions.PlatoonState.Unloaded, ModGoal: null } longe && Vector2.Distance(longe.Position, caverna.Boca) > caverna.Alcance * 2 + 300)
                PopulationSystem.SendPlatoon(world, longe.Id, mod, caverna.Boca);
            if (world.Platoons.Find(grupo.Pelotao) is not { SquadId: >= 0 } pelotao || world.Squads.Find(pelotao.SquadId) is not { } esquadrao) continue;
            if (grupo.Esquadrao != esquadrao.Id)
            {
                grupo.Esquadrao = esquadrao.Id;
                world.Defer(new SetSquadPackages(esquadrao.Id, [new SquadPackage(0, grupo.Comportamento)]) { Tick = world.Tick + 1 });
            }
            foreach (var id in esquadrao.Members)
            {
                if (!world.Characters.TryResolveNext(id, out int slot)) continue;
                ref var n = ref world.Characters.Next[slot];
                if (!n.Alive || n.Task != (byte)CharacterTask.Idle || world.Characters.Cold(slot) is null) continue;
                var sorte = new Random(unchecked((int)(world.Tick * 31 + slot * 7919 + caverna.Semente)));
                if (rivais.Where(v => v.Faccao != pelotao.Faction).Select(v => (Vector3?)v.Onde).MinBy(v => Vector3.Distance(v!.Value, world.Characters.Next[slot].Position)) is { } rival)
                {
                    world.GiveOrder(id, TaskType.MoveCusOrdered, point: rival);
                    continue;
                }
                // Na ronda para um pouco em cada ponto; os de guarda só voltam quando uma briga os levou para fora.
                bool saiu = caverna.Folga(n.Position.X, n.Position.Z) < 0;
                bool fora = saida && grupo.Ronda;
                if ((!saiu || fora) && (!grupo.Ronda || sorte.Next(5) != 0)) continue;
                if (fora && Arredores(world, caverna, sorte) is { } ali)
                {
                    world.GiveOrder(id, TaskType.MoveCusOrdered, point: ali);
                    continue;
                }
                rondas ??= [.. caverna.Rondas, .. caverna.Salas];
                var ate = rondas[sorte.Next(rondas.Length)];
                world.GiveOrder(id, TaskType.MoveCusOrdered, point: ate);
            }
        }
    }

    /// Um ponto andável em volta da boca, do lado de fora.
    static Vector3? Arredores(World world, Caverna c, Random sorte)
    {
        for (int i = 0; i < 6; i++)
        {
            var p = c.Boca - c.Frente * 700 + Para(sorte.NextSingle() * MathF.Tau) * sorte.NextSingle() * 900;
            if (c.ParaDentro(p.X, p.Y) < 0 && world.Walkability.IsWalkable(p.X, p.Y)) return new(p.X, world.Walkability.GroundHeight(p.X, p.Y), p.Y);
        }
        return null;
    }

    /// O tipo sorteado, trocado quando ninguém da região poderia morar ali: sem facção nem bandido vira ruína ou covil, sem bicho fica vazia.
    public static Tipo Cabe(PopulationData? dados, Vector2 onde, Tipo tipo)
    {
        if (dados is null) return tipo;
        var (feras, gente, _) = DaRegiao(dados, onde);
        bool bandidos = gente.Exists(t => Bandidos.Contains(t.Faccao)), maiores = gente.Exists(t => Maiores.Contains(t.Faccao));
        return tipo switch
        {
            Tipo.Base when !bandidos && !maiores => Tipo.Ruina,
            Tipo.Esconderijo when !bandidos && !maiores => feras.Count > 0 ? Tipo.Covil : Tipo.Vazia,
            Tipo.Covil when feras.Count == 0 => maiores || bandidos ? Tipo.Esconderijo : Tipo.Vazia,
            _ => tipo,
        };
    }

    static Vector2 Plano(Vector3 p) => new(p.X, p.Z);
    static Vector2 Para(float a) => new(MathF.Cos(a), MathF.Sin(a));
}
