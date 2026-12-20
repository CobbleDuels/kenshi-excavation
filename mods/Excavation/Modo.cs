using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui.Hud;
using Meitou.Game.Ui.Kit;
using Meitou.Modding;

namespace Excavation;

public enum Ferramenta { Entrar, Descer, Rampa }

/// O modo de escavar: uma tecla liga e desliga. Ligado, o clique põe a forma na planta, e 1-5, Tab, F, Z, X e Shift+roda são do mod; desligado, tudo é do jogo.
public static class Modo
{
    const string Painel = "dig-bar";
    const float Largura = 660, Altura = 158;

    public static bool Ligado { get; private set; }
    public static Ferramenta Ferramenta { get; private set; }
    public static int Indice { get; private set; } = 1;
    public static float Escala { get; private set; } = 1;
    public static Forma Forma => Forma.Todas[Indice].Escalar(Escala);

    /// O que a pessoa pediu desde o último quadro; quem cava lê e limpa.
    public static bool Clicou, Desfazer, Cancelar, Mandar;
    /// O cursor está sobre alguém do jogador: o clique seleciona, como sempre.
    public static bool SobreAmigo;
    /// A linha que explica a mira, e as obras em andamento.
    public static (string Texto, bool Erro) Mira = ("", false);
    public static (string Nome, float Progresso, int Gente, float Horas)[] Obras = [];
    /// Quantas peças ainda não foram cavadas, e quanto falta.
    public static (int Pecas, float Volume, int Picaretas) Plano;

    static ModKeyAction _tecla = null!;
    static ModHudHost.ModDock? _dock;
    static readonly FieldInfo Tela = AccessTools.GetDeclaredFields(typeof(ModKitCanvasAdapter)).Single(f => f.FieldType == typeof(KitCanvas));

    public static void Instalar(ModContext c)
    {
        _tecla = c.AddKeyAction("dig-mode", "Digging mode on / off", _ => Alternar(), Key.G);
        c.MeitouUi.AddUtilityPill("dig", 0, (_, ui, r) =>
        {
            if (ui.Button("dig", r, $"Dig [{Tecla}]", Ligado, tooltip: "Dig bases, tunnels and pits into the land")) Alternar();
        });
        c.MeitouUi.AddHudDock(Painel, new MeitouDockOptions("Digging", Largura, Altura, HudAnchor.BottomCenter, 0, -172), Desenhar);
        c.Harmony.Patch(AccessTools.Method(typeof(ModHudHost), nameof(ModHudHost.DrawDocks)), prefix: new(typeof(Modo), nameof(MostrarPainel)));
        c.Harmony.Patch(AccessTools.Method(typeof(Meitou.Game.Building.BuildMode), "BuildClick"), prefix: new(typeof(Modo), nameof(Clique)));
        c.Harmony.Patch(AccessTools.Method(typeof(PlayerInterface), nameof(PlayerInterface.UiKey)), prefix: new(typeof(Modo), nameof(Tecou)));
        c.Harmony.Patch(AccessTools.Method(typeof(PlayerInterface), nameof(PlayerInterface.UiScroll)), prefix: new(typeof(Modo), nameof(Rodou)));
    }

    public static string Tecla => _tecla.Keys is [var k, ..] ? k.ToString() : "-";

    public static void Alternar() => Ligar(!Ligado);

    public static void Ligar(bool ligado)
    {
        Ligado = ligado;
        if (ligado) Guia.Apresentar();
        Clicou = Desfazer = Cancelar = Mandar = SobreAmigo = false;
    }

    static void Escolher(int indice)
    {
        Indice = indice;
        if (Ferramenta == Ferramenta.Rampa) Ferramenta = Ferramenta.Entrar;
    }

    static void Redimensionar(float quanto) => Escala = Math.Clamp(MathF.Round((Escala + quanto) * 4) / 4, 0.5f, 2.5f);

    #region Ganchos na entrada do jogo

    /// O clique esquerdo no mundo, depois que a interface não o quis.
    static bool Clique(Meitou.Game.Building.BuildMode __instance, ref bool __result)
    {
        if (!Ligado || __instance.Active || SobreAmigo) return true;
        Clicou = __result = true;
        return false;
    }

    static bool Tecou(PlayerInterface __instance, Key key, bool ctrl, ref bool __result)
    {
        if (!Ligado || ctrl || !__instance.UiVisible || __instance.UiEditing || __instance.ModalOpen || __instance.Build.Active) return true;
        if (key >= Key.D1 && key < Key.D1 + Forma.Todas.Length) Escolher(key - Key.D1);
        else if (key == Key.Tab) Ferramenta = (Ferramenta)(((int)Ferramenta + 1) % 3);
        else if (key == Key.Z) Desfazer = true;
        else if (key == Key.X) Cancelar = true;
        else if (key == Key.F) Mandar = true;
        else if (key is Key.Equal or Key.KeypadAdd) Redimensionar(0.25f);
        else if (key is Key.Minus or Key.KeypadSubtract) Redimensionar(-0.25f);
        else if (key == Key.Escape) { if (!Guia.Fechar()) Ligar(false); }
        else return true;
        __result = true;
        return false;
    }

    static bool Rodou(PlayerInterface __instance, float steps, ref bool __result)
    {
        if (!Ligado || !__instance.UiVisible || __instance.ModalOpen || !__instance.HeldModifiers.HasFlag(KeyModifiers.Shift)) return true;
        Redimensionar(steps > 0 ? 0.25f : -0.25f);
        __result = true;
        return false;
    }

    static void MostrarPainel(ModHudHost __instance, HudLayoutConfig layout)
    {
        _dock ??= __instance._docks.Find(d => d.FullId.EndsWith(":" + Painel, StringComparison.Ordinal));
        if (_dock is not { Options: var o } dock) return;
        layout.GetOrCreate(dock.FullId, new HudDockPlacement { Anchor = o.Anchor, OffsetX = o.OffsetX, OffsetY = o.OffsetY }).Visible = Ligado;
    }

    #endregion

    /// Três linhas: o jeito de cavar; as formas e o tamanho; o que a mira diz e como vai a obra.
    static void Desenhar(MeitouHudContext ctx, IMeitouCanvas ui)
    {
        if (_dock is not { LastBounds: var b }) return;
        var tela = (KitCanvas)Tela.GetValue(ui)!;
        var cores = ui.Tokens;
        float s = ui.Scale;
        UiRect R(float x, float y, float w, float h) => new(b.X + x * s, b.Y + y * s, w * s, h * s);

        (string Nome, string Dica)[] jeitos =
        [
            ("Into rock", "Dig into the wall you point at, level with its foot"),
            ("Down", "Dig a pit below the ground you point at"),
            ("Ramp", "Cut and fill a straight ramp from the selected person to the cursor"),
        ];
        for (int i = 0; i < jeitos.Length; i++)
            if (ui.Button("way" + i, R(12 + i * 104, 10, 98, 24), jeitos[i].Nome, (int)Ferramenta == i, tooltip: jeitos[i].Dica + " [Tab]")) Ferramenta = (Ferramenta)i;
        if (ui.Button("send", R(330, 10, 114, 24), "Dig it all [F]", disabled: Plano.Pecas == 0, tooltip: "Send the selected people to dig everything planned")) Mandar = true;
        if (ui.Button("undo", R(450, 10, 84, 24), "Undo [Z]", tooltip: "Undo the last shape")) Desfazer = true;
        if (ui.Button("exit", R(540, 10, 78, 24), $"Exit [{Tecla}]", tooltip: "Back to exploring [Esc]")) Ligar(false);
        if (ui.Button("help", R(624, 10, 24, 24), "?", tooltip: "Keys and how digging works")) Guia.AlternarTeclas();

        bool rampa = Ferramenta == Ferramenta.Rampa;
        for (int i = 0; i < Forma.Todas.Length; i++)
        {
            var r = R(12 + i * 96, 40, 90, 66);
            bool esta = i == Indice && !rampa;
            if (ui.Button("shape" + i, r, "", esta, tooltip: $"{Forma.Todas[i].Nome}, {Forma.Todas[i].Escalar(Escala).Medidas} [{i + 1}]")) Escolher(i);
            Icone(tela, Forma.Todas[i], new(r.X, r.Y + 4 * s, r.Width, 42 * s), esta ? new(0.45f, 0.75f, 1, 1) : cores.PaperLight with { W = rampa ? 0.35f : 0.8f });
            tela.DrawCenteredText(Forma.Todas[i].Nome, new(r.X, r.Y + 47 * s, r.Width, 16 * s), 10.5f * s, esta ? cores.PaperLight : cores.Main);
            tela.Renderer.DrawText((i + 1).ToString(), r.X + 6 * s, r.Y + 4 * s, 10.5f * s, cores.Main with { W = 0.8f });
        }

        tela.DrawCenteredText("Size", R(498, 40, 150, 16), 10.5f * s, cores.Main);
        if (ui.Button("smaller", R(498, 60, 34, 30), "-", disabled: rampa || Escala <= 0.5f, tooltip: "Smaller [-] or [Shift + wheel]")) Redimensionar(-0.25f);
        tela.DrawCenteredText($"{Escala * 100:0}%", R(532, 60, 82, 30), 15 * s, cores.PaperLight);
        if (ui.Button("bigger", R(614, 60, 34, 30), "+", disabled: rampa || Escala >= 2.5f, tooltip: "Bigger [=] or [Shift + wheel]")) Redimensionar(0.25f);

        string texto = tela.Renderer.FitText(Mira.Texto, 636 * s, 12 * s);
        ui.Text(texto, b.X + 12 * s, b.Y + 112 * s, 12, Mira.Erro ? cores.BadBright : cores.PaperLight);
        if (Obras is [var obra, ..])
        {
            string resto = (obra.Gente == 0 ? "nobody digging" : $"{obra.Gente} digging, {Horas(obra.Horas)} left") + (Obras.Length > 1 ? $"  (+{Obras.Length - 1} more)" : "");
            ui.Text($"{obra.Nome} {obra.Progresso * 100:0}%: {resto}", b.X + 12 * s, b.Y + 133 * s, 11, cores.Main);
            ui.ProgressBar("work", R(400, 136, 248, 10), obra.Progresso);
        }
        else ui.Text(Plano.Pecas > 0 ? FormattableString.Invariant($"Planned: {Plano.Pecas} {(Plano.Pecas == 1 ? "shape" : "shapes")}, {Plano.Volume:#,0} m³{(Plano.Picaretas > 0 ? $", up to {Plano.Picaretas} {(Plano.Picaretas == 1 ? "pickaxe" : "pickaxes")}" : "")}. Select people, then F digs it all, or click one shape.")
            : "Click places a shape. Near another one it snaps to the wall; hold Ctrl to place it freely.", b.X + 12 * s, b.Y + 133 * s, 11, cores.Main);
    }

    /// Horas do jogo, curto.
    public static string Horas(float h) => h < 1 ? $"{MathF.Max(1, h * 60):0} min" : $"{h:0.#} h";

    /// A forma vista de cima, com a entrada embaixo.
    static void Icone(KitCanvas tela, Forma forma, UiRect r, Vector4 cor)
    {
        const int faixas = 20;
        float fundo = forma.Fim - forma.Inicio, largo = 0;
        for (int i = 0; i < faixas; i++) largo = MathF.Max(largo, 2 * forma.MeiaLarguraEm(forma.Inicio + fundo * (i + 0.5f) / faixas));
        float u = MathF.Min(r.Height / 320, MathF.Min(r.Height * 0.94f / fundo, r.Width * 0.8f / largo)), alto = fundo * u / faixas;
        float baixo = r.Y + (r.Height + fundo * u) / 2;
        for (int i = 0; i < faixas; i++)
        {
            float meia = forma.MeiaLarguraEm(forma.Inicio + fundo * (i + 0.5f) / faixas) * u;
            float y0 = MathF.Round(baixo - (i + 1) * alto), y1 = MathF.Round(baixo - i * alto); // pixels inteiros: faixas sem emenda
            tela.Renderer.Rect(new(r.X + r.Width / 2 - meia, y0, 2 * meia, y1 - y0), cor);
        }
    }
}
