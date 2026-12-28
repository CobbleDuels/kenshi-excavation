using Meitou.Data.Characters;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Excavation;

/// The body of somebody who still grows. The game draws people at one size whatever their age, so the shape of the body does it. The measures of
/// the grown body stay in the look under keys of their own, and go away once it is reached.
static class Stature
{
    const string Kept = "excavation grown ";

    /// What changes, and how much of the grown measure a newborn's body would have. Limbs and girth are short of it more than the head, as in any child.
    static readonly (string Slider, float Least)[] Parts = [("Height", 0.35f), ("Frame", 0.5f), ("Head size", 0.72f), ("Shoulders", 0.85f), ("Hands", 0.85f), ("Feet", 0.85f), ("Neck", 0.85f)];

    /// Grown is 0 to 1. Returns false where the body cannot be made.
    internal static bool Set(PopulationData data, CharacterCold cold, float grown)
    {
        if (cold.Appearance is not { Animal: null, Loadout: { } kit } || data.Appearances is not { } maker) return false;
        var look = CharacterDraft.Copy(kit.Appearance.Record);
        foreach (var (slider, least) in Parts)
        {
            float full = look.Floats.TryGetValue(Kept + slider, out float kept) ? kept : look.Floats.TryGetValue(slider, out float now) ? now : 100;
            look.Floats[slider] = full * (least + (1 - least) * Math.Clamp(grown, 0, 1));
            if (grown < 1) look.Floats[Kept + slider] = full;
            else look.Floats.Remove(Kept + slider);
        }
        var fresh = new Loadout
        {
            Seed = kit.Seed, Character = kit.Character, Faction = kit.Faction, Race = kit.Race, Female = kit.Female, Generated = kit.Generated, MorphIndex = kit.MorphIndex,
            Appearance = new() { Record = look }, Backpack = kit.Backpack, Crossbow = grown >= 1 ? kit.Crossbow : null, Decapitated = kit.Decapitated,
        };
        fresh.Clothing.AddRange(kit.Clothing);
        fresh.Carried.AddRange(kit.Carried);
        if (grown >= 1) fresh.Weapons.AddRange(kit.Weapons); // they do not shrink, and are nothing for a child
        kit.Limbs.CopyTo(fresh.Limbs, 0);
        if (maker.Create(cold.RecordId, fresh, cold.Shaved) is not { } made) return false;
        cold.Appearance = made;
        cold.OwnAppearance = null;
        cold.LookEdited = true; // so that the game saves it
        return true;
    }

    internal static bool IsGrown(CharacterCold cold) => cold.Appearance?.Loadout?.Appearance.Record is not { } look || !look.Floats.ContainsKey(Kept + Parts[0].Slider);

    /// Whether the body is the one of somebody grown so far.
    internal static bool IsAt(CharacterCold cold, float grown) => cold.Appearance?.Loadout?.Appearance.Record is { } look && look.Floats.TryGetValue(Kept + Parts[0].Slider, out float full)
        && MathF.Abs(look.Floats[Parts[0].Slider] - full * (Parts[0].Least + (1 - Parts[0].Least) * grown)) < 0.05f;

    /// The height as it is, in the game's measure: 100 is an ordinary adult.
    internal static float Height(CharacterCold cold) => cold.Appearance?.Body is { } body && body.Floats.TryGetValue("Height", out float height) ? height : 100;
}
