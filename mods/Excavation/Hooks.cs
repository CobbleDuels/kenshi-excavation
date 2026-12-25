using System.Reflection;
using HarmonyLib;
using Meitou.Modding;

namespace Excavation;

/// Harmony patches into the game. When the game has changed and a target is gone, the feature is switched off and logged instead of breaking the mod.
static class Hooks
{
    static readonly List<string> s_off = [];

    /// The features switched off while the mod loaded.
    internal static IReadOnlyList<string> Off => s_off;

    /// What the player is told once, or null when all is as it should be. The log has the names.
    internal static string? Warning(int off, string game) => off == 0 ? null
        : $"Excavation: {(off == 1 ? "a feature does" : $"{off} features do")} not work with MeitouClient {game}. Look for an update of the mod";

    internal static void Disable(ModContext c, string name, string why)
    {
        s_off.Add(name);
        c.Log($"Disabled {name}: {why}");
    }

    /// The only field of that type, or null when there is none or more than one.
    public static FieldInfo? UniqueField(Type owner, Type type) =>
        AccessTools.GetDeclaredFields(owner).Where(f => f.FieldType == type).ToArray() is [var field] ? field : null;

    public static bool Patch(ModContext c, Type owner, string name, HarmonyMethod? prefix = null,
        HarmonyMethod? postfix = null, HarmonyMethod? transpiler = null, Type[]? parameters = null) =>
        Patch(c, $"{owner.Name}.{name}", () => AccessTools.Method(owner, name, parameters), prefix, postfix, transpiler);

    public static bool Patch(ModContext c, string name, Func<MethodBase?> find, HarmonyMethod? prefix = null,
        HarmonyMethod? postfix = null, HarmonyMethod? transpiler = null)
    {
        try
        {
            if (find() is { } target)
            {
                c.Harmony.Patch(target, prefix, postfix, transpiler);
                return true;
            }
            Disable(c, name, "target unavailable.");
        }
        catch (Exception e)
        {
            Disable(c, name, e.GetBaseException().Message.ReplaceLineEndings(" "));
        }
        return false;
    }
}
