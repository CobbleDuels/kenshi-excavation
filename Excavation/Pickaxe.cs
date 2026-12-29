using Meitou.Data.Fcs;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Items;

namespace Excavation;

/// The game's own Pickaxe, which has no price there, is in no shop and never wears. Its durability is the item's charge, as in first aid
/// kits: the game already draws it, keeps it in the save and takes it off the price.
public static class Pickaxe
{
    public const string Item = "46981-Newwworld.mod";
    public const float Durability = 3000; // m³: close to two tunnels
    const int Price = 1250; // the shop sells it at 60% of this, 750
    const float Warning = 0.1f;
    public const string IronPlate = "42159-gamedata.base"; // Iron Plates, 150 in a shop

    /// The game's stock lists and the weight of the pickaxe in the draw of each.
    static readonly (string StockList, int Weight)[] Shops =
    [
        ("1502-gamedata.base", 150), // tools and construction
        ("56178-rebirth.mod", 60), // stone camp
        ("5286-gamedata.base", 60), // labour camp
        ("50386-rebirth.mod", 100), // adventurer
        ("1533537-__world reactions Slavers.mod", 100),
        ("43323-rebirth.mod", 150), // hive
    ];

    public static void StockShops(ModDataContext data)
    {
        if (data.Data.Find(Item) is null) return;
        var item = data.Edit(Item);
        item.Ints["value"] = Price;
        item.Floats["charges"] = Durability;
        (item.Ints["inventory footprint width"], item.Ints["inventory footprint height"]) = (2, 3);
        item.Floats["weight kg"] = 4;
        (item.Floats["icon zoom"], item.Floats["icon offset V"], item.Floats["icon offset yaw"]) = (3.1f, -4.5f, 25); // seen from the front, so the point shows
        item.Strings["description"] = "Digs bases and tunnels into the land. It wears down with every swing, less in practised hands.";
        foreach (var (list, weight) in Shops)
            if (data.Data.Find(list) is not null) data.Edit(list).References["items"] = [new FcsReference(Item, weight, 0, 0)];
    }

    public static void Install(ModContext c) =>
        Hooks.Part(c, "TooltipRuntime.AddChargeRows", () => Hooks.Patch(c, typeof(TooltipRuntime), "AddChargeRows", postfix: new(typeof(Pickaxe), nameof(Tooltip))));

    /// In the item tooltip, the charge becomes durability.
    static void Tooltip(List<TooltipLine> lines, TooltipRuntime.ItemTip t)
    {
        int i = t.Record == Item ? lines.FindLastIndex(l => l.Key == "-Charges") : -1;
        if (i < 0) return;
        lines[i] = lines[i] with { Key = Words.Of("-Durability"), Value = $"{MathF.Ceiling(100 * t.Charges / t.MaxCharges):0}%" };
        if (t.Charges < t.MaxCharges) lines.Insert(i + 1, lines[i] with { Key = Words.Of("-Repair"), Value = Words.Of("Right-click, uses Iron Plates") });
    }

    /// The most worn one the person carries, to finish one before starting another.
    public static ItemInstance? CarriedBy(CharacterCold cold)
    {
        ItemInstance? best = null;
        foreach (var i in cold.Inventory?.All() ?? [])
            if (i.Record == Item)
            {
                if (i.Charges == 1) i.Charges = i.MaxCharges; // from a save where it did not wear yet
                if (best is null || i.Charges < best.Charges) best = i;
            }
        return best;
    }

    /// How much one plate gives back: a quarter of its life, up to half in the hands of a weapon smith.
    public static float ChargePerPlate(ItemInstance p, float smithing) => p.MaxCharges * (0.25f + 0.25f * smithing);

    /// Why it can't be repaired now; null when it can.
    public static string? Blocker(CharacterCold cold) =>
        CarriedBy(cold) is not { } p || p.Charges >= p.MaxCharges ? "has no worn pickaxe"
        : !(cold.Inventory?.All().Any(i => i.Record == IronPlate) ?? false) ? "needs Iron Plates to repair the pickaxe" : null;

    /// Wears the pickaxe by what was dug; returns what to warn about.
    public static string? WearDown(CharacterCold cold, float m3)
    {
        if (m3 <= 0 || CarriedBy(cold) is not { MaxCharges: > 1 } p) return null;
        float before = p.Charges, limit = p.MaxCharges * Warning;
        p.Charges -= m3;
        if (p.Charges == 1) p.Charges = 0.99f; // 1 is the mark of old saves
        if (p.Charges > 0) return before > limit && p.Charges <= limit ? "has a pickaxe about to break: right-click it to repair" : null;

        bool stacked = p.Quantity > 1; // backpacks and shops stack them: the worn one goes and the next starts whole
        cold.Inventory!.RemoveOne(p);
        if (stacked) p.Charges = p.MaxCharges;
        return CarriedBy(cold) is null ? "broke their last pickaxe" : "broke a pickaxe and took out a spare";
    }
}
