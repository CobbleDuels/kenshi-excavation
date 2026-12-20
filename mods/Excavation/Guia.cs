using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Content;
using Meitou.Localisation;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Tutorials;
using Meitou.Game.Ui;
using Meitou.Modding;

namespace Excavation;

/// O guia de quem chega agora: uma linha na lista de tutoriais do jogo e a janela dela, com as páginas do mod. O botão "?" abre direto nas teclas.
/// Não entra no catálogo do jogo porque o arquivo dos tutoriais só aceita os números dele: sem o mod, ele zeraria todos.
public static class Guia
{
    const int Id = 900; // fora dos números do jogo
    const string Titulo = "How to dig a base", Arquivo = "excavation-guide.txt";

    enum Estado { Esperando, NaLista, Dispensado }

    static Estado _estado;
    static bool _aberto, _soTeclas;
    static int _pagina;
    static long _clarao;
    static readonly FieldInfo Jogador = AccessTools.GetDeclaredFields(typeof(TutorialPanel)).Single(f => f.FieldType == typeof(PlayerInterface));

    static string Caminho => DataFolder.Folder(Arquivo);

    public static void Instalar(ModContext c)
    {
        try { _estado = Enum.TryParse(File.ReadAllText(Caminho), out Estado e) ? e : Estado.Esperando; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _estado = Estado.Esperando; }
        c.Harmony.Patch(AccessTools.Method(typeof(TutorialPanel), nameof(TutorialPanel.AddTutorialPanel)), postfix: new(typeof(Guia), nameof(Desenhar)));
        c.Harmony.Patch(AccessTools.Method(typeof(TutorialPanel), nameof(TutorialPanel.TutorialAction)), prefix: new(typeof(Guia), nameof(Clicou)));
    }

    static void Mudar(Estado para)
    {
        _estado = para;
        try { File.WriteAllText(Caminho, para.ToString()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // só volta a aparecer na próxima vez
    }

    /// Entrou no modo de cavar ou conseguiu uma picareta: a linha aparece, uma vez só.
    public static void Apresentar()
    {
        if (_estado == Estado.Esperando) Mudar(Estado.NaLista);
    }

    public static bool Fechar()
    {
        bool estava = _aberto;
        _aberto = false;
        return estava;
    }

    /// O botão "?": abre nas teclas; PREVIOUS volta para o resto do guia.
    public static void AlternarTeclas()
    {
        if (Fechar()) return;
        (_aberto, _soTeclas, _pagina) = (true, true, Paginas().Length - 1);
    }

    static string[] Paginas()
    {
        static string T(string tecla) => $"[{tecla}]";
        string g = T(Modo.Tecla);
        return
        [
            $"The land itself can be your base: halls inside a mountain, pits in the ground, ramps between levels.\n\nEveryone who digs must carry a Pickaxe. It does not need to be equipped. Mechanical shops, adventure shops and stone camps sell them; caves sometimes hide a worn one.\n\nPress {g} or the Dig button to start.",
            $"PLAN\n\nPick a shape, point at a rock wall and click to place it. Blue shows exactly what will be dug.\n\n{T("Tab")} changes the way to dig: into rock, straight down, or a ramp from the selected person to the cursor.\n\nPlanning is free and nobody digs yet.",
            $"CONNECT\n\nPoint at the wall of a shape, planned or already dug, and the next one snaps to it. Rooms and tunnels become one base.\n\nHold {T("Ctrl")} to place a shape freely. A red shape lost its connection: {T("X")} removes it.",
            $"SEND PEOPLE\n\nSelect people and click a planned shape. They open the way to it first, then dig it.\n\nOr press {T("F")} to dig everything planned. A team splits up between the shapes it can reach.",
            "IT IS HARD WORK\n\nOne untrained person may need most of a day for a tunnel. Labouring and Strength make it faster.\n\nPickaxes wear down and break. Right-click a worn one in the backpack to repair it with Iron Plates.\n\nDigging makes people hungry very quickly, and the starving stop working. Bring food, and lanterns: it is dark in there.",
            "CAVES\n\nThe map marks the caves you find and who was last seen there.\n\nClear one and the nearest town thanks you, but in a few days bandits or animals of the region move in. Build inside and you must defend it.\n\nBy day its people hunt and rob nearby. Deep rock shelters from acid rain and dust.",
            $"{g}  Digging mode on / off\n{T("1 - 5")}  Shape\n{T("Tab")}  Into rock, down or ramp\n{T("Shift + wheel")}  Size\n{T("Click")}  Place a shape, or send people to a planned one\n{T("Ctrl + click")}  Place without snapping\n{T("F")}  Dig everything planned\n{T("X")}  Remove the shape under the cursor\n{T("Z")}  Undo the last shape",
        ];
    }

    #region Ganchos no painel de tutoriais

    static void Desenhar(TutorialPanel __instance, List<UiControl> controls)
    {
        var jogador = (PlayerInterface)Jogador.GetValue(__instance)!;
        if (__instance.TutorialLineLayout is null || __instance.TutorialPanelLayout is not { } layout || !jogador.Viewer.Exists || jogador.CharacterEditor.EditorOpen) return;
        if (__instance.TutorialShown is not null) _aberto = false;

        if (_estado == Estado.NaLista && __instance._tutorials is { Enabled: true } lista)
        {
            float alto = MathF.Round(TutorialPanel.TutorialLineHeight * jogador.UiScale), largo = MathF.Round(jogador.Width * TutorialPanel.TutorialListWidth);
            float y = jogador.Height * TutorialPanel.TutorialListHeight - (lista.Active.Count + 1) * alto;
            controls.AddRange(__instance.TutorialLine(new(Id, Titulo, largo, alto, y, jogador.UiScale, __instance.TutorialLineLayout, jogador.UiResources.Layers, Loc.Language)));
            if (_clarao == 0)
            {
                _clarao = Environment.TickCount64;
                jogador.InterfaceSounds.Sound("Thing_Complete");
            }
            float brilho = 1 - (Environment.TickCount64 - _clarao) / 1000f;
            if (brilho > 0) controls.Add(new($"tutorial-{Id}-flash", "Widget", new UiRect(0, y, largo, alto), "", "", "", true, new Dictionary<string, string>(), new Vector4(1, 1, 1, brilho), Pickable: false));
        }

        if (!_aberto) return;
        string[] paginas = Paginas();
        bool ultima = _pagina == paginas.Length - 1;
        var b = new UiBindings { TextHeight = c => jogador.UiTextHeight(c, jogador.StandardPixels) };
        b.Hidden.Add("TooltipsPanel");
        b.Text["TutorialWindow"] = ultima ? "Digging keys" : Titulo;
        b.Text["TutorialDescription"] = paginas[_pagina];
        b.Text["PagingText"] = $"{_pagina + 1} / {paginas.Length}";
        b.Text["NextTutorialButton"] = !ultima ? "CONTINUE" : _soTeclas ? "CLOSE" : "FINISH";
        b.Text["DismissButton"] = "DISMISS";
        if (ultima || _soTeclas) b.Hidden.Add("DismissButton");
        if (_pagina == 0) b.Disabled.Add("PrevTutorialButton");
        foreach (var c in MyGuiPresentation.Arrange(layout, jogador.Width, jogador.Height, b, jogador.UiResources.Layers))
        {
            string? botao = c.Name switch { "NextTutorialButton" => "next", "PrevTutorialButton" => "prev", "DismissButton" => "dismiss", _ => null };
            if (botao is null && c.Action.StartsWith("mygui:close", StringComparison.Ordinal)) botao = "hide";
            var controle = c with { Name = c.Name.Length > 0 ? "tutorial-window-" + c.Name : c.Name };
            if (botao is not null) controle = controle with { Action = "meitou:tutorial", Argument = botao };
            else if (c.Name == "Root") controle = controle with { Pickable = false };
            controls.Add(controle);
        }
    }

    static bool Clicou(TutorialPanel __instance, string argument)
    {
        bool nossa = argument.EndsWith($":{Id}", StringComparison.Ordinal);
        if (!nossa && (!_aberto || argument.Contains(':'))) return true; // do jogo
        ((PlayerInterface)Jogador.GetValue(__instance)!).InterfaceSounds.Sound("General_Click");
        switch (nossa ? argument[..argument.IndexOf(':')] : argument)
        {
            case "open":
                __instance.TutorialShown = null;
                (_aberto, _soTeclas, _pagina) = (true, false, 0);
                break;
            case "next" when _pagina < Paginas().Length - 1: _pagina++; break;
            case "next" when _soTeclas: _aberto = false; break;
            case "prev": _pagina = Math.Max(0, _pagina - 1); break;
            case "hide": _aberto = false; break;
            default: // FINISH, DISMISS ou o X da linha
                _aberto = false;
                Mudar(Estado.Dispensado);
                break;
        }
        return false;
    }

    #endregion
}
