using System.Runtime.CompilerServices;
using System.Runtime.Loader;

// Excavation.Tests [--kenshi <folder>] [--meitou <folder>] [--mod <folder>] [--vehicles <folder with VehicleFramework and MadBeep>] [part of a test's name]
string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;

string built = typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
    .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "MeitouVersion")?.Value ?? "";
string kenshi = Option("--kenshi") ?? Environment.GetEnvironmentVariable("KENSHI_PATH") ?? @"C:\Program Files (x86)\Steam\steamapps\common\Kenshi";
string meitou = Path.GetFullPath(Option("--meitou") ?? Environment.GetEnvironmentVariable("MEITOU_PATH")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meitou", "versions", built));
string mod = Path.GetFullPath(Option("--mod") ?? Path.Combine(AppContext.BaseDirectory, "mod", "Excavation"));
string? only = args.Where((a, i) => !a.StartsWith("--") && (i == 0 || !args[i - 1].StartsWith("--"))).FirstOrDefault();

foreach (var (what, option, file) in new[] { ("Kenshi", "--kenshi", Path.Combine(kenshi, "data", "gamedata.base")), ("Meitou", "--meitou", Path.Combine(meitou, "Meitou.Simulation.dll")), ("The mod", "--mod", Path.Combine(mod, "Excavation.dll")) })
    if (!File.Exists(file))
    {
        Console.Error.WriteLine($"{what} was not found: no {file}. Give its folder with {option}.");
        return 2;
    }

// The game's files come from its own folder, and the mod from where the game's loader put it.
AssemblyLoadContext.Default.Resolving += (context, name) =>
    name.Name == "Excavation" ? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Excavation")
    : Path.Combine(meitou, name.Name + ".dll") is var path && File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
return Start(kenshi, mod, only, Option("--vehicles") is { } others ? Path.GetFullPath(others) : null);

[MethodImpl(MethodImplOptions.NoInlining)] // the types of the game can only be found from here on
static int Start(string kenshi, string mod, string? only, string? vehicles) => Excavation.Tests.Runner.Run(kenshi, mod, only, vehicles);
