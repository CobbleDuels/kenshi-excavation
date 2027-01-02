using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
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
        lock (s_off) s_off.Add(name);
        c.Log($"Disabled {name}: {why}");
    }

    /// Installs one part of the mod. What the game no longer has only shows when the code that names it runs: "install" is that code, so its failure
    /// stays in here and turns off this part alone.
    public static bool Part(ModContext c, string name, Func<bool> install)
    {
        try { return install(); }
        catch (Exception e)
        {
            Disable(c, name, Reason(e));
            return false;
        }
    }

    public static bool Part(ModContext c, string name, Action install) => Part(c, name, () => { install(); return true; });

    /// The same for what is looked up in the game while a class starts: null when it is gone.
    public static T? Find<T>(Func<T?> find) where T : class
    {
        try { return find(); }
        catch (Exception e) when (IsGone(e)) { return null; }
    }

    /// Whether this says that the game no longer has something the mod was made for. Any other error is a fault of the mod, and is not hidden.
    internal static bool IsGone(Exception e) => e switch
    {
        MissingMemberException or TypeLoadException => true,
        TypeInitializationException or TargetInvocationException => e.InnerException is { } inner && IsGone(inner),
        _ => false,
    };

    static string Reason(Exception e) => e.GetBaseException().Message.ReplaceLineEndings(" ");

    static readonly ConcurrentDictionary<string, bool> s_stopped = new();

    /// Runs one part of what the mod does each tick or frame. When the game lacks something it needs, that part stops for good and the others go on.
    /// "run" is a lambda, so that a missing thing fails in here. In the simulation: only around whole steps that leave nothing half done.
    public static void Run(string name, Action run)
    {
        if (!s_stopped.IsEmpty && s_stopped.ContainsKey(name)) return;
        try { run(); }
        catch (Exception e) when (IsGone(e)) { Stop(name, e); }
    }

    /// The same for a part that answers something: "without" is the answer while it is off.
    public static T Run<T>(string name, T without, Func<T> run)
    {
        if (!s_stopped.IsEmpty && s_stopped.ContainsKey(name)) return without;
        try { return run(); }
        catch (Exception e) when (IsGone(e))
        {
            Stop(name, e);
            return without;
        }
    }

    /// Runs <paramref name="run"/> with <paramref name="state"/>: hot frame and tick paths pass their locals in a tuple and a static
    /// lambda, which the compiler caches, instead of allocating a closure and a delegate on every call.
    public static void RunWith<TState>(string name, TState state, Action<TState> run)
    {
        if (!s_stopped.IsEmpty && s_stopped.ContainsKey(name)) return;
        try { run(state); }
        catch (Exception e) when (IsGone(e)) { Stop(name, e); }
    }

    /// The same for a part that answers something.
    public static T RunWith<TState, T>(string name, TState state, T without, Func<TState, T> run)
    {
        if (!s_stopped.IsEmpty && s_stopped.ContainsKey(name)) return without;
        try { return run(state); }
        catch (Exception e) when (IsGone(e))
        {
            Stop(name, e);
            return without;
        }
    }

    static readonly ConcurrentDictionary<string, bool> s_own = new();

    /// Asks the game, and once the game no longer has that, does it the mod's own way. Nothing is lost then, so only the log says it.
    public static T Either<T>(string name, Func<T> game, Func<T> own)
    {
        if (s_own.IsEmpty || !s_own.ContainsKey(name))
            try { return game(); }
            catch (Exception e) when (IsGone(e))
            {
                if (s_own.TryAdd(name, true)) Console.Error.WriteLine($"mod       excavation: {name} done by the mod itself: {Reason(e)}");
            }
        return own();
    }

    static void Stop(string name, Exception e)
    {
        if (!s_stopped.TryAdd(name, true)) return;
        lock (s_off) s_off.Add(name);
        Console.Error.WriteLine($"mod       excavation: Disabled {name}: {Reason(e)}");
    }

    static readonly Lazy<bool> s_complete = new(() =>
    {
        var module = typeof(Hooks).Module;
        foreach (int table in (int[])[0x01000000, 0x0A000000])
            for (int token = table + 1; ; token++)
                try { module.ResolveMember(token); }
                catch (ArgumentOutOfRangeException)
                {
                    if (table == 0x0A000000 && IsNamed(module, token)) return false; // a field that is gone gives the same error as the end of the list
                    break;
                }
                catch (Exception e) when (IsGone(e) || e is FileNotFoundException) { return false; }
                catch (Exception e) when (e is ArgumentException or BadImageFormatException) { } // needs the type arguments of where it is used
        return true;
    });

    /// Whether the mod names a member with that number, there or gone.
    static bool IsNamed(Module module, int token)
    {
        try { return module.ResolveSignature(token) is not null; }
        catch (ArgumentException) { return false; }
    }

    /// Whether the game has all the mod names. Then nothing below has to watch over the patches, and they cost what they always did.
    internal static bool Complete => s_complete.Value;

    /// An error of a patch would come out in the game's own method. When that is about something the game no longer has, the patch goes and the game goes on without it.
    static Exception? Fall(Exception? __exception, MethodBase __originalMethod)
    {
        if (__exception is null || !IsGone(__exception) || s_harmony is not { } harmony) return __exception;
        lock (s_off)
        {
            if (Harmony.GetPatchInfo(__originalMethod)?.Owners.Contains(harmony.Id) != true) return null; // another thread was here
            harmony.Unpatch(__originalMethod, HarmonyPatchType.All, harmony.Id);
        }
        Stop($"{__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}", __exception);
        return null;
    }

    /// Follows what that method calls in the mod, and fails when any of it names something that is gone. What Run and Part watch over is in lambdas, and stays out.
    static void Reach(MethodBase method, HashSet<MethodBase> seen)
    {
        if (!seen.Add(method) || method.Module != typeof(Hooks).Module || method.GetMethodBody() is null) return;
        KeyValuePair<OpCode, object>[] body;
        try { body = [.. PatchProcessor.ReadMethodBody(method)]; }
        catch (Exception e) when (!IsGone(e)) { return; } // one Harmony cannot read: Fall is still there
        foreach (var (code, operand) in body)
            if (code.FlowControl == FlowControl.Call && operand is MethodBase next) Reach(next, seen);
    }

    static Harmony? s_harmony;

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
                HarmonyMethod? fall = null;
                if (!Complete)
                {
                    // What a patch names itself shows now; what it reaches further on, when it gets there.
                    foreach (var patch in (HarmonyMethod?[])[prefix, postfix, transpiler]) if (patch is not null) RuntimeHelpers.PrepareMethod(patch.method.MethodHandle);
                    // A prefix that fails would leave the game's own method undone that once.
                    if (prefix is not null) Reach(prefix.method, []);
                    (s_harmony, fall) = (c.Harmony, new(typeof(Hooks), nameof(Fall)));
                }
                c.Harmony.Patch(target, prefix, postfix, transpiler, fall);
                return true;
            }
            Disable(c, name, "target unavailable.");
        }
        catch (Exception e)
        {
            Disable(c, name, Reason(e));
        }
        return false;
    }
}
