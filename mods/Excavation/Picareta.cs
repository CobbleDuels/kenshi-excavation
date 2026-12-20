using HarmonyLib;
using Meitou.Data.Fcs;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Items;

namespace Excavation;

/// A Pickaxe do jogo, que nele não tem preço, não está em loja nenhuma e não gasta. A durabilidade é a carga do item, como nos kits de primeiros
/// socorros: o jogo já a desenha, guarda no save e desconta do preço.
public static class Picareta
{
    public const string Item = "46981-Newwworld.mod";
    public const float Dura = 3000; // m³: perto de dois túneis
    const int Preco = 1250; // no balcão sai a 60% disso, 750
    const float Aviso = 0.1f;
    public const string Chapa = "42159-gamedata.base"; // Iron Plates, 150 no balcão

    /// Listas de estoque do jogo e o peso da picareta no sorteio de cada uma.
    static readonly (string Lista, int Peso)[] Lojas =
    [
        ("1502-gamedata.base", 150),  // ferramentas e construção
        ("56178-rebirth.mod", 60),    // acampamento de pedra
        ("5286-gamedata.base", 60),   // campo de trabalho
        ("50386-rebirth.mod", 100),   // aventureiro
        ("1533537-__world reactions Slavers.mod", 100),
        ("43323-rebirth.mod", 150),   // colmeia
    ];

    public static void Vender(ModDataContext dados)
    {
        if (dados.Data.Find(Item) is null) return;
        var item = dados.Edit(Item);
        item.Ints["value"] = Preco;
        item.Floats["charges"] = Dura;
        (item.Ints["inventory footprint width"], item.Ints["inventory footprint height"]) = (2, 3);
        item.Floats["weight kg"] = 4;
        (item.Floats["icon zoom"], item.Floats["icon offset V"], item.Floats["icon offset yaw"]) = (3.1f, -4.5f, 25); // de frente, para se ver a ponta
        item.Strings["description"] = "Digs bases and tunnels into the land. It wears down with every swing, less in practised hands.";
        foreach (var (lista, peso) in Lojas)
            if (dados.Data.Find(lista) is not null) dados.Edit(lista).References["items"] = [new FcsReference(Item, peso, 0, 0)];
    }

    public static void Instalar(ModContext c) =>
        c.Harmony.Patch(AccessTools.Method(typeof(TooltipRuntime), "AddChargeRows"), postfix: new(typeof(Picareta), nameof(Dica)));

    /// Na dica do item, a carga vira durabilidade.
    static void Dica(List<TooltipLine> lines, TooltipRuntime.ItemTip t)
    {
        int i = t.Record == Item ? lines.FindLastIndex(l => l.Key == "-Charges") : -1;
        if (i < 0) return;
        lines[i] = lines[i] with { Key = "-Durability", Value = $"{MathF.Ceiling(100 * t.Charges / t.MaxCharges):0}%" };
        if (t.Charges < t.MaxCharges) lines.Insert(i + 1, lines[i] with { Key = "-Repair", Value = "Right-click, uses Iron Plates" });
    }

    /// A mais gasta que a pessoa carrega, para acabar uma antes de começar outra.
    public static ItemInstance? De(CharacterCold cold)
    {
        ItemInstance? melhor = null;
        foreach (var i in cold.Inventory?.All() ?? [])
            if (i.Record == Item)
            {
                if (i.Charges == 1) i.Charges = i.MaxCharges; // de um save em que ela ainda não gastava
                if (melhor is null || i.Charges < melhor.Charges) melhor = i;
            }
        return melhor;
    }

    /// Quanto uma chapa devolve: um quarto da vida, até metade nas mãos de um ferreiro de armas.
    public static float PorChapa(ItemInstance p, float ferreiro) => p.MaxCharges * (0.25f + 0.25f * ferreiro);

    /// Por que não dá para consertar agora; null quando dá.
    public static string? Impede(CharacterCold cold) =>
        De(cold) is not { } p || p.Charges >= p.MaxCharges ? "has no worn pickaxe"
        : !(cold.Inventory?.All().Any(i => i.Record == Chapa) ?? false) ? "needs Iron Plates to repair the pickaxe" : null;

    /// Gasta a picareta pelo que foi cavado; devolve o que avisar.
    public static string? Gastar(CharacterCold cold, float m3)
    {
        if (m3 <= 0 || De(cold) is not { MaxCharges: > 1 } p) return null;
        float antes = p.Charges, limite = p.MaxCharges * Aviso;
        p.Charges -= m3;
        if (p.Charges == 1) p.Charges = 0.99f; // 1 é a marca dos saves antigos
        if (p.Charges > 0) return antes > limite && p.Charges <= limite ? "has a pickaxe about to break: right-click it to repair" : null;

        bool pilha = p.Quantity > 1; // mochilas e lojas empilham: a unidade gasta sai e a próxima começa inteira
        cold.Inventory!.RemoveOne(p);
        if (pilha) p.Charges = p.MaxCharges;
        return De(cold) is null ? "broke their last pickaxe" : "broke a pickaxe and took out a spare";
    }
}
