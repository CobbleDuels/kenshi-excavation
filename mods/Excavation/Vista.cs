using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Ogre;
using Meitou.Data.Textures;
using Meitou.Data.World;
using Meitou.Game;
using Meitou.Game.Host;
using Meitou.Game.Host.Cameras;
using Meitou.Game.Rendering.Characters;
using Meitou.Game.Rendering.Foliage;
using Meitou.Game.Rendering.Objects;
using Meitou.Game.Rendering.Terrain;
using Meitou.Game.Ui;
using Meitou.Modding;

namespace Excavation;

/// O terreno do jogo não tem teto. Então a vala da obra vale para andar, mas não é desenhada: a montanha aparece inteira,
/// com um furo redondo (a máscara que o jogo usa nos porões) e a rocha de dentro por malha própria.
/// Câmera, clique e pés seguem o mesmo volume: vale só o que foi cavado.
public static class Vista
{
    const string Prefixo = "excavation|", CeuAberto = "-fora.mesh", PedraDeFora = "-pedra-fora.mesh";

    static readonly TerrainEditLayer Camada = new(); // os remendos do terreno, menos os túneis
    static readonly FieldInfo Edits = AccessTools.Field(typeof(TerrainHeightmap), "<Edits>k__BackingField");
    static readonly string Raiz = Path.Combine(Path.GetTempPath(), "excavation-mod"), Pasta = Path.Combine(Raiz, Environment.ProcessId.ToString()); // uma por jogo aberto
    static readonly FieldInfo Anfitriao = AccessTools.GetDeclaredFields(typeof(CameraSync)).Single(f => f.FieldType == typeof(GameHost));
    const int QuadrosCarregando = 600; // no máximo
    static readonly Vector2[] Lados = [new(5, 0), new(-5, 0), new(0, 5), new(0, -5)];

    /// A cavidade de uma obra como desenhada agora, e a próxima, que espera a malha carregar para não piscar.
    sealed class Desenho
    {
        public Pronto? Atual, Proxima;
        public int Espera;
        public string? Pedida; // a assinatura da última que se mandou fazer
        public volatile Tuple<Vector3, Vector3>? Tons;
        public Task<Pronto>? Fazendo;
    }

    /// O que sai de uma vez para um vão: as malhas de cada tom, as duas máscaras e os arquivos de tudo isso.
    sealed record Pronto((string Chave, Tom Tom, ModMesh[] Malhas)[] Partes, string[] Arquivos, InteriorVolume Furo, InteriorVolume DeDentro);

    enum Tom { Dentro, Pedra, Enfeite }

    static readonly Dictionary<string, Desenho> Desenhos = [];

    /// Uma malha por vez, fora do quadro: a de uma caverna leva meio segundo.
    static Task _fila = Task.CompletedTask;
    static int _feitas;
    static TerrainRenderer? _terreno;
    static ModContext _c = null!;
    static TerrainHeightmap? _mapa;
    static FoliageBiomeMap? _biomas;
    static Dictionary<uint, BiomeTerrain>? _texturas;
    static (TerrainPatches? Jogo, GroundMaps? Mapas, Obra[]? Obras, Caverna[]? Cavernas) _visto;
    static Obra[] _obras = [];
    static Caverna[] _cavernas = [];
    static volatile (InteriorVolume Furo, InteriorVolume DeDentro, ICavidade Cavidade)[] _furos = [];
    static volatile ICavidade[] _tuneis = [];
    static readonly InteriorVolume Interior = new("excavation", [], 0, 0);

    public static void Instalar(ModContext c)
    {
        _c = c;
        Directory.CreateDirectory(Raiz);
        foreach (string velha in Directory.GetDirectories(Raiz))
            if (!int.TryParse(Path.GetFileName(velha), out int jogo) || jogo == Environment.ProcessId || !Aberto(jogo))
                try { Directory.Delete(velha, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // fica para a próxima
        Directory.CreateDirectory(Pasta);

        c.Harmony.Patch(AccessTools.Method(typeof(TerrainStreamer), "FollowPatches"), prefix: new(typeof(Vista), nameof(TrocarCamada)));
        c.Harmony.Patch(AccessTools.Method(typeof(WorldObjectRenderer), "InteriorMasks"), postfix: new(typeof(Vista), nameof(Furar)));
        c.Harmony.Patch(AccessTools.Method(typeof(InteriorMaskRenderer), "HoldsEye"), prefix: new(typeof(Vista), nameof(OlhoDentro)));
        c.Harmony.Patch(AccessTools.Method(typeof(MaterialResolver), "Candidates"), postfix: new(typeof(Vista), nameof(Texturizar)));
        // Luz de interior do próprio jogo, sem lâmpada nenhuma além das que os personagens carregam.
        c.Harmony.Patch(AccessTools.Method(typeof(WorldObjectRenderer), "IndoorFurniture"), postfix: new(typeof(Vista), nameof(RochaDentro)));
        c.Harmony.Patch(AccessTools.Method(typeof(WorldObjectRenderer), "InteriorAt", [typeof(Vector3), typeof(WorldObjectRenderer.InteriorMemo).MakeByRefType()]),
            postfix: new(typeof(Vista), nameof(PersonagemDentro)));
        c.Harmony.Patch(AccessTools.Method(typeof(WorldObjectRenderer), "AppearWeight"), postfix: new(typeof(Vista), nameof(SemEsmaecer)));
        c.Harmony.Patch(AccessTools.Method(typeof(CharacterRenderer), "CollectLamps"), postfix: new(typeof(Vista), nameof(AcenderLanternas)));
        c.Harmony.Patch(AccessTools.GetDeclaredMethods(typeof(IkGround)).Single(m => m.Name == nameof(IkGround.Sample) && m.GetParameters().Length == 8), postfix: new(typeof(Vista), nameof(PisarNoPiso)));
        c.Harmony.Patch(AccessTools.GetDeclaredConstructors(typeof(PlayerInterface), searchForStatic: false).Single(), prefix: new(typeof(Vista), nameof(ChaoDoJogador)));
        c.Harmony.Patch(AccessTools.Method(typeof(GameHost), "ActiveGround"), postfix: new(typeof(Vista), nameof(ChaoDoJogo)));
        c.Harmony.Patch(AccessTools.Method(typeof(WorldPicking), nameof(WorldPicking.GroundHit)), prefix: new(typeof(Vista), nameof(Clicar)));
        c.Harmony.Patch(AccessTools.Method(typeof(CameraRig), nameof(CameraRig.GroundAt), [typeof(float), typeof(float), typeof(float)]),
            postfix: new(typeof(Vista), nameof(ChaoDaCamera)));
        c.Harmony.Patch(AccessTools.Method(typeof(CameraSync), "SendView"), prefix: new(typeof(Vista), nameof(PararNaRocha)));
        c.Harmony.Patch(AccessTools.Method(typeof(StrategyCamera), "ZoomBy"), prefix: new(typeof(Vista), nameof(ZoomDentro)));
        c.Harmony.Patch(AccessTools.Method(typeof(StrategyCamera), "Pan"), prefix: new(typeof(Vista), nameof(AntesDeAndar)),
            postfix: new(typeof(Vista), nameof(NaoAtravessarParede)));
        c.Harmony.Patch(AccessTools.Method(typeof(FreeCamera), "KeepAboveGround"), prefix: new(typeof(Vista), nameof(VoarDentro)));
        // As plantas ficam no terreno desenhado, não no fundo da vala.
        c.Harmony.Patch(AccessTools.Method(typeof(FoliageWorld), nameof(FoliageWorld.LoadGrouped)), prefix: new(typeof(Vista), nameof(PlantarPorCima)));
        foreach (string m in (string[])["FollowTerrain", "StartLayouts"])
            c.Harmony.Patch(AccessTools.Method(typeof(FoliageRenderer), m), transpiler: new(typeof(Vista), nameof(LerCamada)));
    }

    static bool Aberto(int jogo)
    {
        try { using var p = Process.GetProcessById(jogo); return true; }
        catch (ArgumentException) { return false; }
    }

    #region Ganchos no desenho do jogo

    static void TrocarCamada(TerrainStreamer __instance)
    {
        Publicar();
        _terreno = __instance._terrain;
        if (!ReferenceEquals(__instance._map.Edits, Camada)) Edits.SetValue(__instance._map, Camada);
    }

    static void Furar(Vector3 eye, float range, List<InteriorVolume> into)
    {
        _olho = eye;
        Olho = eye;
        foreach (var (furo, deDentro, cavidade) in _furos)
            if (Vector3.Distance(furo.Node.Translation, eye) < range + 1000) into.Add(cavidade.Dentro(eye) > 0 ? deDentro : furo);
    }

    /// O jogo acha que o olho está dentro pelo contorno convexo; aqui vale a cavidade.
    static bool OlhoDentro(InteriorVolume volume, Vector3 eye, ref bool __result)
    {
        foreach (var (furo, deDentro, _) in _furos)
            if (ReferenceEquals(furo, volume) || ReferenceEquals(deDentro, volume))
            {
                __result = ReferenceEquals(deDentro, volume);
                return false;
            }
        return true;
    }

    static void Texturizar(OgreSubMesh subMesh, List<SurfaceMaterial> __result)
    {
        if (!subMesh.MaterialName.StartsWith(Prefixo, StringComparison.Ordinal)) return;
        string[] p = subMesh.MaterialName.Split('|');
        __result.Clear();
        __result.Add(new SurfaceMaterial { Description = "dug rock", Diffuse = p[1], Normal = p[2],
            Alpha = p.Length > 3 ? AlphaSource.DiffuseAlpha : AlphaSource.None, AlphaThreshold = 0.5f });
    }

    static void RochaDentro(ObjectStreamer.Instance inst, ref bool __result) =>
        __result = __result || (inst.Placed.MeshPath.StartsWith(Pasta, StringComparison.Ordinal) ? !inst.Placed.MeshPath.EndsWith(CeuAberto, StringComparison.Ordinal)
            : _tuneis.Length > 0 && Coberto(inst.Transform.Translation + new Vector3(0, 4, 0)));

    static void PersonagemDentro(Vector3 p, ref InteriorVolume? __result)
    {
        if (__result is null && Coberto(p)) __result = Interior;
    }

    /// A lanterna do jogo só acende à noite; dentro do túnel acende sempre.
    static void AcenderLanternas(List<WorldLight> into)
    {
        for (int i = 0; i < into.Count; i++)
            if (into[i].Rule == WorldLightRule.Night && Coberto(into[i].Position)) into[i] = into[i] with { Rule = WorldLightRule.WhenBuildingOn };
    }

    /// No túnel e embaixo da rocha: a entrada fica a céu aberto.
    static bool Coberto(Vector3 p) => NumTunel(p) && p.Y < Altura(p.X, p.Z);

    static bool NumTunel(Vector3 p) => TunelEm(p) is not null;

    static ICavidade? TunelEm(Vector3 p)
    {
        foreach (var t in _tuneis)
            if (t.Dentro(p) > 0) return t;
        return null;
    }

    static ICavidade? Sob(float x, float z)
    {
        foreach (var t in _tuneis)
            if (t.NaPlanta(x, z)) return t;
        return null;
    }

    /// Há rocha neste ponto?
    static bool Rocha(Vector3 p) => p.Y < Altura(p.X, p.Z) && !NumTunel(p);

    static void PisarNoPiso(float x, float z, float refY, ref float height, ref Vector3 normal, ref bool __result)
    {
        if (__result || TunelEm(new(x, refY + 3, z)) is not { } t) return;
        (height, normal, __result) = (t.PisoEm(x, z), t.NormalDoPiso(x, z), true);
    }

    static void ChaoDoJogo(float x, float z, ref float __result)
    {
        if (!_porCima && Sob(x, z) is { } t) __result = t.PisoEm(x, z);
    }

    /// O último ponto apontado fica na montanha, acima de um túnel: ali o chão é o de cima.
    static volatile bool _porCima;

    static void ChaoDoJogador(ref Func<float, float, float> __1)
    {
        var desenhado = __1;
        __1 = (x, z) => !_porCima && Sob(x, z) is { } t ? t.PisoEm(x, z) : desenhado(x, z);
    }

    /// O raio do mouse para na primeira rocha que se vê, contando o furo; num túnel vale o piso.
    static bool Clicar(WorldPicking __instance, Vector3 origin, Vector3 direction, float maxDistance, ref Vector3? __result)
    {
        if (_tuneis.Length == 0 || __instance.GroundHidden) return true;
        __result = null;
        float antes = 0;
        for (float t = 2; t <= maxDistance; t += MathF.Max(2, t * 0.01f))
        {
            if (!Rocha(origin + direction * t))
            {
                antes = t;
                continue;
            }
            float depois = t;
            for (int i = 0; i < 16; i++)
            {
                float meio = (antes + depois) / 2;
                if (Rocha(origin + direction * meio)) depois = meio; else antes = meio;
            }
            var p = origin + direction * antes;
            var dentro = TunelEm(p);
            _porCima = dentro is null && Sob(p.X, p.Z) is not null;
            __result = p with { Y = dentro?.PisoEm(p.X, p.Z) ?? Altura(p.X, p.Z) };
            break;
        }
        return false;
    }

    static ICavidade? TunelDaCamera(StrategyCamera? c) =>
        c is not null && Sob(c.PivotXz.X, c.PivotXz.Y) is { } t && c._pivotY < t.Teto(c.PivotXz.X, c.PivotXz.Y)
        && Altura(c.PivotXz.X, c.PivotXz.Y) > t.PisoEm(c.PivotXz.X, c.PivotXz.Y) + 20 ? t : null;

    /// Quem está embaixo da terra continua no piso; quem passa por cima continua em cima.
    static void ChaoDaCamera(CameraRig __instance, float x, float z, float top, ref float __result)
    {
        if (_tuneis.Length == 0) return;
        if (TunelDaCamera(__instance.Strategy) is { } dentro)
        {
            // Também para o chão embaixo do olho: num corredor em descida ele é mais alto, e levaria a câmera para dentro do teto.
            __result = dentro.PisoEm(__instance.Strategy.PivotXz.X, __instance.Strategy.PivotXz.Y);
            return;
        }
        if (Sob(x, z) is not { } t) return;
        float y = top - KenshiCamera.FeatureRayLift, alto = Altura(x, z), piso = t.PisoEm(x, z);
        __result = float.IsNegativeInfinity(top) || MathF.Abs(y - piso) < MathF.Abs(y - alto) ? piso : alto;
    }

    /// Distância da câmera que coube no túnel neste quadro.
    static float _cabe = float.PositiveInfinity;

    /// Dentro do túnel a câmera fica entre as paredes: encurta a distância em vez de entrar na rocha. É o último passo antes do desenho,
    /// então vale também para a câmera que segue um personagem.
    static void PararNaRocha(CameraSync __instance)
    {
        var jogo = (GameHost)Anfitriao.GetValue(__instance)!;
        _cabe = float.PositiveInfinity;
        if (_tuneis.Length == 0) return;
        var camera = jogo.Camera;
        if (jogo.Session.Camera.IsFree || TunelDaCamera(jogo.Session.Camera.Strategy) is null || Sob(camera.Target.X, camera.Target.Z) is not { } t) return;
        // O jogo acabou de erguer a câmera para cima da montanha; aqui ela olha para quem está no piso.
        var alvo = camera.Target with { Y = t.PisoEm(camera.Target.X, camera.Target.Z) + AlturaDoOlhar };
        if (!NumTunel(alvo)) return;

        camera.Target = alvo;
        var ate = -camera.Forward;
        // A parede não pode chegar perto demais do olho, nem de lado. Com quem está encostado nela a folga é menor.
        float folga = MathF.Min(TunelEm(alvo)!.Dentro(alvo) * 0.9f, Folga);
        bool Aperta(Vector3 p) => p.Y < Altura(p.X, p.Z) && !(TunelEm(p) is { } v && v.Dentro(p) >= folga && p.Y >= v.PisoEm(p.X, p.Z) + folga);
        float antes = 0;
        for (float d = 3; d < camera.Distance + Folga; antes = d, d += 3)
        {
            if (!Aperta(alvo + ate * d)) continue;
            for (int i = 0; i < 8; i++)
            {
                float meio = (antes + d) / 2;
                if (Aperta(alvo + ate * meio)) d = meio; else antes = meio;
            }
            camera.Distance = _cabe = MathF.Max(antes - 2, 2);
            return;
        }
    }

    const float Folga = 8, AlturaDoOlhar = 12; // da câmera até a rocha; do piso até o ponto que ela olha

    /// O zoom parte da distância que se vê, e não da que a rocha encurtou.
    static bool ZoomDentro(StrategyCamera __instance, float input)
    {
        if (_cabe >= __instance.Distance) return true;
        if (input < 0) return false;
        __instance.Distance = MathF.Max(_cabe, KenshiCamera.MinDistance);
        return true;
    }

    static Vector3 _voava;
    const float FolgaLivre = 3;

    /// A câmera livre e a do modo foto também entram: o jogo as ergueria para cima da montanha. Batendo na rocha, ficam onde estavam.
    static bool VoarDentro(FreeCamera __instance)
    {
        var p = __instance.Position;
        bool Cabe(Vector3 q) => TunelEm(q) is { } v && v.Dentro(q) >= FolgaLivre;
        if (_tuneis.Length == 0 || p.Y >= Altura(p.X, p.Z) + FolgaLivre) return true;
        if (!Cabe(p))
        {
            if (Vector3.DistanceSquared(p, _voava) > 150 * 150 || !Cabe(_voava)) return true;
            __instance.Position = _voava;
            __instance.Velocity = Vector3.Zero;
            return false;
        }
        _voava = p;
        return false;
    }

    const float ZoomParaAndar = 300;

    /// O jogo anda com a câmera na proporção do zoom, e entre as paredes o zoom é curto: ali ela anda como se estivesse mais longe.
    static void AntesDeAndar(StrategyCamera __instance, ref float h, out (Vector2 De, bool Dentro) __state)
    {
        var de = __instance.PivotXz;
        __state = (de, _tuneis.Length > 0 && TunelDaCamera(__instance) is not null);
        if (__state.Dentro || Array.Exists(_tuneis, t => t.PertoDaBoca(__instance.Pivot) && Vector2.Distance(de, new(t.Origem.X, t.Origem.Z)) < t.Alcance + 60)) h *= MathF.Max(ZoomParaAndar / __instance.Distance, 1);
    }

    /// O ponto que a câmera segue desliza pela parede do túnel.
    static void NaoAtravessarParede(StrategyCamera __instance, (Vector2 De, bool Dentro) __state)
    {
        var de = __state.De;
        if (!__state.Dentro)
        {
            // Vindo pelo chão cavado da entrada, passa para dentro. Só pela altura não daria: com o olho ainda sobre o chão de fora,
            // o jogo segura a câmera alta, e ela seguiria por cima da montanha.
            var novo = __instance.PivotXz;
            if (_tuneis.Length > 0 && Sob(novo.X, novo.Y) is { } entra && Altura(de.X, de.Y) < entra.PisoEm(novo.X, novo.Y) + 25)
                __instance._pivotY = entra.PisoEm(novo.X, novo.Y);
            return;
        }
        var passo = __instance.PivotXz - de;
        if (Livre(passo)) return;
        // Desvia o passo para o lado que estiver livre, perdendo o que ia contra a parede.
        for (float desvio = 0.25f; desvio < 1.5f; desvio += 0.25f)
            for (int lado = -1; lado <= 1; lado += 2)
            {
                var d = Vector2.Transform(passo, Matrix3x2.CreateRotation(desvio * lado)) * MathF.Cos(desvio);
                if (!Livre(d)) continue;
                __instance.PivotXz = de + d;
                return;
            }
        __instance.PivotXz = de;

        bool Livre(Vector2 d)
        {
            // Segue pelo piso da cavidade, ou sai pela boca para um chão no mesmo nível.
            var p = de + d;
            float terreno = Altura(p.X, p.Y);
            if (Sob(p.X, p.Y) is not { } t) return terreno < __instance._pivotY + 12;
            float piso = t.PisoEm(p.X, p.Y);
            return terreno < piso + 12 || t.Dentro(new(p.X, piso + 4, p.Y)) > 0;
        }
    }

    static IEnumerable<CodeInstruction> LerCamada(IEnumerable<CodeInstruction> codigo) => codigo.MethodReplacer(
        AccessTools.PropertyGetter(typeof(TerrainEditLayer), nameof(TerrainEditLayer.Shared)), AccessTools.Method(typeof(Vista), nameof(CamadaVista)));

    static TerrainEditLayer CamadaVista() => Camada;

    static void PlantarPorCima(FoliageWorld __instance) => __instance.Terrain = Camada;

    #endregion

    static void Publicar()
    {
        var jogo = TerrainEditLayer.Shared;
        var agora = (jogo.Current, jogo.Maps, _obras, _cavernas);
        if (agora == _visto) return;
        _visto = agora;
        var patches = jogo.Current;
        foreach (var o in _obras)
            if (!o.ParaBaixo && !o.EmRampa)
            {
                patches = patches.Without(_c.Id + "/" + o.Id);
                // Saindo de uma caverna não há boca do lado de fora: a montanha em cima fica como está.
                if (DaCaverna(new Tunel(o.Planta, o.Piso, 0), _cavernas).Garganta is null && o.Entrada() is { } entrada) patches = patches.With(entrada);
            }
        foreach (var caverna in _cavernas)
        {
            string id = _c.Id + "/" + caverna.Id;
            if (patches.Find(id) is { } vala) patches = patches.Without(id).With(caverna.Entrada(vala));
        }
        Camada.Publish(patches);
        Camada.PublishMaps(jogo.Maps);
    }

    /// Altura do terreno que se vê.
    public static float Altura(float x, float z)
    {
        if (_terreno is { } t) return t.HeightAt(x, z);
        _mapa ??= TerrainHeightmap.Open(_c.Terrain._host.PathOf(), Camada);
        return _mapa.HeightAt(x, z);
    }

    static readonly Dictionary<(int, int), RgbaImage?> TonsDoMapa = [];

    /// O terreno tinge a textura do penhasco com o mapa de cores daquele lugar; as pedras de fora acompanham.
    static Vector3 TomEm(float x, float z)
    {
        const int lado = TerrainMaps.OverlayTiles;
        float u = (x / (float)WorldLayout.WorldSize + 0.5f) * lado, v = (z / (float)WorldLayout.WorldSize + 0.5f) * lado;
        var folha = (Math.Clamp((int)u, 0, lado - 1), Math.Clamp((int)v, 0, lado - 1));
        if (!TonsDoMapa.TryGetValue(folha, out var mapa))
        {
            string arquivo = TerrainMaps.OverlayTile(_c.Terrain._host.Install!, "colour", folha.Item1, folha.Item2);
            TonsDoMapa[folha] = mapa = File.Exists(arquivo) ? TextureLoader.LoadImage(File.ReadAllBytes(arquivo)) : null;
        }
        if (mapa is null) return new(0.7f);
        int i = Math.Clamp((int)((u - folha.Item1) * mapa.Width), 0, mapa.Width - 1), j = Math.Clamp((int)((v - folha.Item2) * mapa.Height), 0, mapa.Height - 1);
        int p = (j * mapa.Width + i) * 4;
        var cor = new Vector3(mapa.Pixels[p], mapa.Pixels[p + 1], mapa.Pixels[p + 2]) / 255;
        return cor;
    }

    static readonly Dictionary<string, Vector3?> Medias = [];

    static Vector3? Media(string? registro)
    {
        if (registro is null) return null;
        if (Medias.TryGetValue(registro, out var pronta)) return pronta;
        string? arquivo = Meitou.Data.Physics.CollisionPaths.Resolve(_c.Terrain._host.Install!, registro);
        if (arquivo is null || !File.Exists(arquivo)) return Medias[registro] = null;
        var menor = TextureLoader.LoadFile(arquivo).Levels[^1];
        var soma = Vector3.Zero;
        for (int p = 0; p < menor.Pixels.Length; p += 4) soma += new Vector3(menor.Pixels[p], menor.Pixels[p + 1], menor.Pixels[p + 2]);
        return Medias[registro] = soma / 255 / (menor.Pixels.Length / 4);
    }

    /// O tom da pedra e o dos outros enfeites ao ar livre: a pedra fica entre a cor do paredão e a do chão do lugar, para a entrada não gritar.
    static Tuple<Vector3, Vector3> Tons(Vector2 boca, Vector3 origem)
    {
        var mapa = TomEm(boca.X, boca.Y);
        if (!_texturas!.TryGetValue(_biomas!.At(origem.X, origem.Z), out var b) || Media(b.Diffuse[(int)TerrainLayer.Cliff]) is not { } pedra
            || Media(b.Diffuse[(int)TerrainLayer.Base]) is not { } chao) return new(mapa, mapa);
        var alvo = Vector3.Lerp(pedra, chao, 0.5f) * 0.9f;
        var tom = Vector3.Clamp(alvo / Vector3.Max(pedra, new(0.02f)), new(0.5f), new(2.2f)) * mapa;
        return new(tom, mapa);
    }

    const string Nevoa = "48446-Newwworld.mod", Moscas = "55393-Newwworld.mod";
    static int _quadroDoAr;
    static Vector3 _olho;
    /// De onde o mundo foi desenhado por último; quem usa apaga.
    public static Vector3? Olho;
    const float VerAte = 5000;

    /// Névoa rasteira nas salas e moscas na ossada, só nas cavernas perto.
    static void Ar(Caverna[] cavernas)
    {
        if (++_quadroDoAr % 120 != 1 || _terreno is null) return;
        foreach (var c in cavernas)
        {
            var salas = c.Salas;
            if (Vector3.Distance(c.Origem, _olho) > c.Alcance + 1200) continue;
            foreach (var (s, raio) in salas.Zip(c.Raios)) _c.KeepEffect(Nevoa, EffectAnchor.At(s + new Vector3(0, 6, 0)).Scaled(0.15f * raio / 80), 8);
            if (c.Tipo is Tipo.Covil or Tipo.Vazia) _c.KeepEffect(Moscas, EffectAnchor.At(salas.MaxBy(s => Vector2.DistanceSquared(new(s.X, s.Z), c.Boca)) + new Vector3(0, 10, 0)), 8);
        }
    }

    static TerrainHeightmap? _intacto;

    /// Altura do terreno antes de qualquer escavação.
    static float Original(float x, float z) => (_intacto ??= TerrainHeightmap.Open(_c.Terrain._host.PathOf(), new())).HeightAt(x, z);

    /// Desenha os túneis e as cavernas deste quadro.
    public static void Desenhar(Obra[] obras, Caverna[] cavernas)
    {
        (_obras, _cavernas) = (obras, cavernas);
        Publicar();
        (string Id, ICavidade Vazio)[] abertas = [.. obras.Where(o => o.Tunel is not null).Select(o => (o.Id, (ICavidade)DaCaverna(o.Tunel!, cavernas))),
            .. cavernas.Where(c => Vector2.Distance(c.Boca, new(_olho.X, _olho.Z)) < (Desenhos.ContainsKey(c.Id) ? VerAte + 600 : VerAte)).OrderBy(c => Vector2.DistanceSquared(c.Boca, new(_olho.X, _olho.Z))).Select(c => (c.Id, (ICavidade)c))];
        foreach (string id in Desenhos.Keys.Except(abertas.Select(t => t.Id)).ToArray())
        {
            Desenhos.Remove(id, out var fora);
            Descartar(fora!.Atual);
            Descartar(fora.Proxima);
            fora.Fazendo?.ContinueWith(t => Descartar(t.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
        }
        Limpar();
        Ligar(abertas);
        var furos = new List<(InteriorVolume, InteriorVolume, ICavidade)>();
        foreach (var (id, vazio) in abertas)
        {
            var (vizinhos, grupo, assinatura) = _ligacoes[id];
            if (!Desenhos.TryGetValue(id, out var d)) Desenhos[id] = d = new();
            if (d.Proxima is null && d.Fazendo is null && d.Pedida != assinatura)
            {
                d.Pedida = assinatura;
                _fila = d.Fazendo = _fila.ContinueWith(_ => Fazer(id, vazio, vizinhos, grupo, d), TaskScheduler.Default);
            }
            if (d.Fazendo is { IsCompleted: true } feita)
            {
                d.Fazendo = null;
                if (feita.IsCompletedSuccessfully) (d.Proxima, d.Espera) = (feita.Result, QuadrosCarregando);
                else _c.Log($"could not build the rock of {id}: {feita.Exception?.InnerException?.Message}"); // fica a de antes, até algo mudar ali
            }
            if (d.Proxima is { } nova && (--d.Espera <= 0 || d.Espera < QuadrosCarregando - 3 && Carregada(nova.Arquivos)))
            {
                Descartar(d.Atual);
                (d.Atual, d.Proxima) = (nova, null);
            }

            Mostrar(d.Atual, d);
            Mostrar(d.Proxima, d);
            if (d.Atual is { } atual) furos.Add((atual.Furo, atual.DeDentro, vazio));
        }
        _furos = [.. furos];
        Ar(cavernas);
        _tuneis = [.. abertas.Select(t => t.Vazio)];

        static void Mostrar(Pronto? pronto, Desenho d)
        {
            foreach (var (chave, tom, malhas) in pronto?.Partes ?? [])
                _c.Meshes.Draw(chave, malhas, tom switch { Tom.Pedra => d.Tons?.Item1, Tom.Enfeite => d.Tons?.Item2, _ => null });
        }
    }

    const int Guardar = 60_000; // ms até apagar o que saiu de cena: o jogo ainda pode estar lendo
    static readonly ConcurrentQueue<(long Quando, string[] Arquivos)> Lixo = [];

    static void Descartar(Pronto? velho)
    {
        if (velho is not null) Lixo.Enqueue((Environment.TickCount64 + Guardar, velho.Arquivos));
    }

    /// Cada mordida refaz a rocha, e a de uma caverna passa de 10 MB: sem isto uma tarde cavando encheria o disco.
    static void Limpar()
    {
        while (Lixo.TryPeek(out var velho) && velho.Quando < Environment.TickCount64 && Lixo.TryDequeue(out velho))
            foreach (string arquivo in velho.Arquivos)
                try { File.Delete(arquivo); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // sai com a pasta
    }

    static (string Id, ICavidade Vazio)[] _ligadas = [];
    static Dictionary<string, (ICavidade[] Vizinhos, ICavidade[] Grupo, string Assinatura)> _ligacoes = [];

    /// De cada vão: quem está encostado nele e tudo o que se alcança dele por dentro, sempre na mesma ordem. Só refaz quando algo muda.
    static void Ligar((string Id, ICavidade Vazio)[] abertas)
    {
        if (abertas.SequenceEqual(_ligadas)) return;
        _ligadas = abertas;
        _ligacoes = [];
        var tocam = abertas.ToDictionary(t => t.Id, t => abertas.Where(v => v.Id != t.Id
            && Vector3.Distance(v.Vazio.Origem, t.Vazio.Origem) < v.Vazio.Alcance + t.Vazio.Alcance && Encosta(t.Vazio, v.Vazio)).ToArray());
        var abrem = abertas.ToDictionary(t => t.Id, t => tocam[t.Id].Where(v => Encosta(t.Vazio, v.Vazio, 0)).Select(v => v.Id).ToArray());
        foreach (var (id, vazio) in abertas)
        {
            var alcancadas = new List<string> { id };
            for (int i = 0; i < alcancadas.Count; i++) alcancadas.AddRange(abrem[alcancadas[i]].Except(alcancadas).ToArray());
            var grupo = abertas.Where(t => alcancadas.Contains(t.Id)).OrderBy(t => t.Vazio is Caverna ? 1 : 0).ThenBy(t => t.Id, StringComparer.Ordinal).ToArray();
            _ligacoes[id] = ([.. tocam[id].Select(t => t.Vazio)], [.. grupo.Select(t => t.Vazio)],
                string.Join(',', tocam[id].Select(t => t.Vazio.Assinatura).Prepend(vazio.Assinatura).Append(string.Join('+', grupo.Select(t => t.Id)))));
        }
    }

    static readonly Dictionary<(Planta, float), float?> Gargantas = [];
    static Caverna[] _gargantasDe = [];

    /// Uma peça cavada na parede de uma caverna começa no pé da parede, um pouco depois do que se vê dela: recua para os dois vãos se encontrarem.
    static Tunel DaCaverna(Tunel t, Caverna[] cavernas)
    {
        if (t.Planta.Liga > 0) return t;
        lock (Gargantas)
        {
            if (!cavernas.SequenceEqual(_gargantasDe))
            {
                _gargantasDe = cavernas;
                Gargantas.Clear();
            }
            if (!Gargantas.TryGetValue((t.Planta, t.Piso), out var garganta))
                Gargantas[(t.Planta, t.Piso)] = garganta = cavernas.Where(c => Vector2.Distance(new(c.Origem.X, c.Origem.Z), t.Planta.Origem) < c.Alcance + t.Alcance)
                    .Select(c => t.Sair(c).Garganta).FirstOrDefault(g => g is not null);
            return garganta is null ? t : t with { Garganta = garganta };
        }
    }

    static MovingMeshes? _soltas;

    /// As malhas já estão na placa de vídeo?
    static bool Carregada(string[] arquivos) => _soltas is { } soltas
        && soltas._slots.Values.SelectMany(s => s.Instances).Where(i => arquivos.Contains(i.Placed.MeshPath)).All(i => i.Gpu is not null);

    static readonly Dictionary<(ICavidade, ICavidade, float), bool> Encostam = [];

    /// Um túnel só refaz a rocha de quem ele, depois de pronto, chega a tocar. Com "perto" em 0, só quando um abre mesmo para o outro.
    static bool Encosta(ICavidade a, ICavidade b, float perto = 25)
    {
        if (a is Tunel ta) a = ta with { Fim = ta.Planta.Forma.Fim + 4 };
        if (b is Tunel tb) b = tb with { Fim = tb.Planta.Forma.Fim + 4 };
        if (a is not Tunel && b is not Tunel) return perto > 0;
        if (Encostam.TryGetValue((a, b, perto), out bool sim)) return sim;
        var (tunel, outro) = a is Tunel t ? (t, b) : ((Tunel)b, a);
        float alcance = tunel.Planta.Forma.Alcance + perto;
        for (float x = tunel.Inicio - perto; x <= tunel.Fim + perto && !sim; x += 12)
            for (float y = -alcance; y <= alcance && !sim; y += 12)
            {
                if (!tunel.Planta.Forma.Contem(new(x, y), perto)) continue;
                var m = tunel.Planta.NoMapa(new(x, y));
                for (float h = -perto; h <= 85 + perto && !sim; h += 12) sim = outro.Dentro(new(m.X, tunel.Piso + h, m.Y)) > 0;
            }
        return Encostam[(a, b, perto)] = sim;
    }

    /// O jogo faz aparecer aos poucos o que carrega; a rocha trocada tem de estar inteira no mesmo quadro.
    static void SemEsmaecer(WorldObjectRenderer __instance, ObjectStreamer.Instance inst, ref float __result)
    {
        _soltas = __instance.Moving;
        if (inst.Placed.MeshPath.StartsWith(Pasta, StringComparison.Ordinal)) __result = 1;
    }

    static Pronto Fazer(string id, ICavidade vazio, ICavidade[] vizinhos, ICavidade[] grupo, Desenho desenho)
    {
        var origem = vazio.Origem;
        // A rocha só existe embaixo da terra, e não atravessa outro túnel.
        var rocha = vazio.Rocha(vizinhos).Recortar(p =>
        {
            var m = p + origem;
            float f = float.MaxValue;
            if (vazio.PertoDaBoca(m))
            {
                // Passa um pouco da superfície, para não sobrar fresta entre o terreno recortado e a rocha; o piso passa mais,
                // porque a máscara do jogo corta também o que está logo abaixo dele.
                float alto = Altura(m.X, m.Z), baixo = alto;
                foreach (var l in Lados)
                {
                    float h = Altura(m.X + l.X, m.Z + l.Y);
                    (alto, baixo) = (MathF.Max(alto, h), MathF.Min(baixo, h));
                }
                // Em parede íngreme o terreno desenhado foge mais da conta; e a ponta de um túnel inacabado corre quase rente a ele.
                if (vazio is Tunel t) alto += 0.5f * (alto - baixo) + (t.Fim < t.Planta.Forma.Fim && t.Planta.NaForma(m.X, m.Z).X > t.Fim - 36 ? 8 : 0);
                // A rampa desenhada passa da boca; ali quem fecha os lados é a rocha, até a altura que o chão tinha.
                if (vazio is Caverna) alto = MathF.Max(alto, Original(m.X, m.Z));
                f = alto - m.Y + (m.Y < vazio.PisoEm(m.X, m.Z) + 0.5f ? 12 : 1);
            }
            // Entre túneis a rocha já sai repartida; com as cavernas, cada uma perde o que cai bem dentro da outra.
            foreach (var v in vizinhos)
                if (vazio is not Tunel || v is not Tunel) f = MathF.Min(f, 2 - v.Campo(m));
            return f;
        });

        string nome = $"{id}-{++_feitas}";
        string arquivoFuro = Path.Combine(Pasta, $"excavation-{nome}-furo.mesh"),
            arquivoDeDentro = Path.Combine(Pasta, $"excavation-{nome}-dentro.mesh");
        var malhas = new List<string>();
        // Uma base só, uma pedra só: a da caverna de onde ela sai, ou a da entrada.
        var dona = vazio is Caverna ? vazio : grupo.FirstOrDefault(v => v is Caverna) ?? grupo.FirstOrDefault(v => v.Entrada is not null) ?? vazio;
        string penhasco = Material(dona.Origem.X, dona.Origem.Z);
        Gravar(rocha, penhasco, true);
        if (vazio is Caverna caverna)
        {
            desenho.Tons ??= Tons(caverna.Boca, origem);
            foreach (var (malha, material, dentro) in Enfeites.De(caverna, Altura, _c.Terrain._host.Install!.DataDirectory, penhasco, (m, raio) => vizinhos.Any(v => v is Tunel && v.Campo(m) > -raio)))
                Gravar(malha, material.StartsWith(Prefixo, StringComparison.Ordinal) ? material : Prefixo + material, dentro);
        }
        vazio.Mascara().Gravar(arquivoFuro, "");
        vazio.MascaraDeDentro(grupo).Gravar(arquivoDeDentro, "");

        float a = vazio.Alcance;
        Vector2 o = new(origem.X, origem.Z);
        var lugar = Matrix4x4.CreateTranslation(origem);
        var partes = malhas.GroupBy(m => !m.EndsWith(CeuAberto, StringComparison.Ordinal) ? Tom.Dentro : m.EndsWith(PedraDeFora, StringComparison.Ordinal) ? Tom.Pedra : Tom.Enfeite)
            .Select(g => (Path.GetFileName(g.First()), g.Key, g.Select(m => new ModMesh(m, lugar)).ToArray()));
        return new([.. partes], [.. malhas, arquivoFuro, arquivoDeDentro], Volume(arquivoFuro), Volume(arquivoDeDentro));

        void Gravar(Malha malha, string material, bool dentro)
        {
            if (malha.Vazia) return;
            malhas.Add(Path.Combine(Pasta, $"excavation-{nome}-{malhas.Count}{(dentro ? ".mesh" : material == penhasco ? PedraDeFora : CeuAberto)}"));
            malha.Gravar(malhas[^1], material);
        }

        InteriorVolume Volume(string mascara) =>
            new("excavation/" + id, [o + new Vector2(-a, -a), o + new Vector2(a, -a), o + new Vector2(a, a), o + new Vector2(-a, a)], vazio.Alturas.Min, vazio.Alturas.Max)
            {
                MaskMeshes = [mascara], Node = Matrix4x4.CreateTranslation(origem),
            };
    }

    /// A textura de penhasco do bioma, a mesma que o terreno usa na parede.
    static string Material(float x, float z)
    {
        _biomas ??= FoliageBiomeMap.Open(_c.Terrain._host.Install!);
        _texturas ??= BiomeTerrain.ByIndex(_c.Data);
        const int penhasco = 2;
        if (!_texturas.TryGetValue(_biomas.At(x, z), out var b) || b.Diffuse[penhasco] is not { } cor) return Prefixo + "Cliffs01.dds|Cliffs01_n.dds";
        return $"{Prefixo}{Nome(cor)}|{Nome(b.Normal[penhasco] ?? "")}";

        static string Nome(string caminho) => Path.GetFileName(caminho.Replace('\\', '/'));
    }
}
