using System.Reflection;
using HarmonyLib;
using Meitou.Modding;

namespace Excavation;

static class Hooks
{
    public static FieldInfo? UniqueField(Type owner, Type type) =>
        AccessTools.GetDeclaredFields(owner).Where(f => f.FieldType == type).ToArray() is [var field] ? field : null;

    public static bool Patch(ModContext c, Type owner, string name, HarmonyMethod? prefix = null,
        HarmonyMethod? postfix = null, HarmonyMethod? transpiler = null, Type[]? parameters = null)
    {
        return Patch(c, $"{owner.Name}.{name}", () => AccessTools.Method(owner, name, parameters), prefix, postfix, transpiler);
    }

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
            c.Log($"Disabled {name}: target unavailable.");
        }
        catch (Exception e)
        {
            c.Log($"Disabled {name}: {e.GetBaseException().Message.ReplaceLineEndings(" ")}");
        }
        return false;
    }
}
