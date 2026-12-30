using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

namespace Excavation;

/// The mountain as the mods named here find it. In the game's ground a cave and a tunnel are trenches, and people need them so; but the boats of Sailor of
/// Dust float at the height of the terrain, got the floor of the cave, and fell in. What such a mod asks is answered with the mountain as it is drawn:
/// whole over caves and tunnels, open at pits, ramps and ways in. None of its files are changed, and no other mod is touched.
static class Surface
{
    static volatile RockCover? s_cover; // read from any thread, replaced as a whole
    static ModContext? s_context;
    static bool s_looked;

    // Only mods seen to need it: one that puts people or things into caves needs the real ground. VehicleFramework has a way of its own (Vehicles).
    static readonly string[] s_carriers = ["SailorOfDust.Meitou"];

    static readonly MethodInfo?
        s_walk = Hooks.Find(() => AccessTools.Method(typeof(IWalkability), nameof(IWalkability.TerrainHeight), [typeof(float), typeof(float)])),
        s_land = Hooks.Find(() => AccessTools.Method(typeof(ModTerrain), nameof(ModTerrain.HeightAt), [typeof(float), typeof(float)])),
        s_near = Hooks.Find(() => AccessTools.Method(typeof(CharacterPlacement), nameof(CharacterPlacement.WalkableNear), [typeof(World), typeof(Vector2), typeof(ulong)]));

    /// Whether some mod is answered here: nothing has to be worked out for nobody.
    internal static bool Asked { get; private set; }

    internal static void Install(ModContext context) => s_context = context;

    internal static void Put(RockCover? cover) => s_cover = cover;

    /// For each new world, before any mod runs in it: the first time, all being loaded, finds the mods that need it.
    internal static void Look()
    {
        s_cover = null; // that of the world before
        if (s_looked || s_context is not { } context) return;
        s_looked = true;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (Array.IndexOf(s_carriers, assembly.GetName().Name) >= 0) Hooks.Part(context, $"Surface for {assembly.GetName().Name}", () => Answer(context, assembly));
    }

    static void Answer(ModContext context, Assembly assembly)
    {
        int asks = 0;
        foreach (var module in assembly.GetModules())
        {
            var tokens = Tokens(module);
            if (tokens.Count == 0) continue;
            foreach (var method in Methods(module))
                if (Names(method, tokens) && Hooks.Patch(context, $"{assembly.GetName().Name} {method.DeclaringType?.Name}.{method.Name}", () => method,
                    transpiler: new HarmonyMethod(typeof(Surface), nameof(Ask)))) asks++;
        }
        if (asks == 0) return;
        Asked = true;
        context.Log($"{assembly.GetName().Name} is given the mountain over caves and tunnels ({asks} places)");
    }

    /// The numbers under which a module names the questions.
    static List<int> Tokens(Module module)
    {
        var found = new List<int>();
        for (int token = 0x0A000001; ; token++)
            try
            {
                if (module.ResolveMember(token) is MethodInfo m && IsQuestion(m)) found.Add(token);
            }
            catch (ArgumentOutOfRangeException) { return found; }
            catch (Exception) { } // needs type arguments, or names something that is not there
    }

    static bool IsQuestion(MethodInfo m) => m.Name == s_land?.Name && m.DeclaringType == s_land.DeclaringType && m.GetParameters().Length == 2
        || m.Name == s_walk?.Name && m.GetParameters().Length == 2 && typeof(IWalkability).IsAssignableFrom(m.DeclaringType)
        || IsLanding(m);

    static bool IsLanding(MethodInfo m) => m.Name == s_near?.Name && m.DeclaringType == s_near.DeclaringType && m.GetParameters().Length == 3;

    static IEnumerable<MethodBase> Methods(Module module)
    {
        for (int token = 0x06000001; ; token++)
        {
            MethodBase? method = null;
            try { method = module.ResolveMethod(token); }
            catch (ArgumentOutOfRangeException) { yield break; }
            catch (Exception) { }
            if (method is { IsAbstract: false, ContainsGenericParameters: false }) yield return method;
        }
    }

    static bool Names(MethodBase method, List<int> tokens)
    {
        byte[]? code;
        try { code = method.GetMethodBody()?.GetILAsByteArray(); }
        catch (Exception) { return false; }
        if (code is null) return false;
        for (int i = 0; i + 5 <= code.Length; i++)
            if (code[i] is 0x28 or 0x6F && tokens.Contains(BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(i + 1)))) return true; // call, callvirt
        return false;
    }

    static IEnumerable<CodeInstruction> Ask(IEnumerable<CodeInstruction> code)
    {
        foreach (var step in code)
        {
            if (step.operand is MethodInfo m && (step.opcode == OpCodes.Call || step.opcode == OpCodes.Callvirt) && IsQuestion(m))
                (step.opcode, step.operand) = (OpCodes.Call, AccessTools.Method(typeof(Surface),
                    IsLanding(m) ? nameof(OfLanding) : m.DeclaringType == typeof(ModTerrain) ? nameof(OfLand) : nameof(OfWalk)));
            yield return step;
        }
    }

    static float OfWalk(IWalkability ground, float x, float z) => Over(x, z, ground.TerrainHeight(x, z));

    static float OfLand(ModTerrain ground, float x, float z) => Over(x, z, ground.HeightAt(x, z));

    /// Where somebody is set down. Nobody walks on the rock over a cave, so the game would take the cave's floor under it: they get the nearest open ground.
    static Vector2? OfLanding(World world, Vector2 centre, ulong key) =>
        CharacterPlacement.WalkableNear(world, centre, key) is not { } spot ? null : IsUnderRock(spot) ? OpenNear(world, centre) ?? spot : spot;

    const float Step = 30, Farthest = 3000;

    internal static Vector2? OpenNear(World world, Vector2 centre)
    {
        for (float far = Step; far <= Farthest; far += Step)
        {
            int around = Math.Max(8, (int)(MathF.Tau * far / (Step * 2)));
            for (int i = 0; i < around; i++)
            {
                var (sin, cos) = MathF.SinCos(MathF.Tau * i / around);
                var p = centre + new Vector2(cos, sin) * far;
                if (!IsUnderRock(p) && world.Walkability.IsWalkable(p.X, p.Y)) return p;
            }
        }
        return null;
    }

    static bool IsUnderRock(Vector2 p) => s_cover?.Top(p.X, p.Y) is not null;

    /// The height of the mountain where rock lies over a cave or a tunnel, and elsewhere the ground that was asked for.
    internal static float Over(float x, float z, float ground) => s_cover?.Top(x, z) is { } top && top > ground ? top : ground;
}
