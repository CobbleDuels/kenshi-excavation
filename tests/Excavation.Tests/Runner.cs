using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo("Excavation")]

namespace Excavation.Tests;

sealed class TestFailed(string message) : Exception(message);

static class Check
{
    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new TestFailed($"{what}: expected {expected}, got {actual}");
    }

    public static void True(bool ok, string what)
    {
        if (!ok) throw new TestFailed(what);
    }
}

static class Runner
{
    public static int Run(string kenshi, string mod, string? only, string? vehicles)
    {
        var clock = Stopwatch.StartNew();
        using var game = new Game(kenshi, mod, vehicles);
        Console.WriteLine($"Excavation {game.Version} on Meitou {typeof(Meitou.Simulation.World).Assembly.GetName().Version}, loaded in {clock.Elapsed.TotalSeconds:0.0} s");
        return RunTests(game, only);
    }

    static int RunTests(Game game, string? only)
    {
        int failed = 0, ran = 0;
        foreach (var (name, test) in (IEnumerable<(string, Action<Game>)>)[.. LifeTests.All, .. GuideTests.All, .. SaveTests.All, .. FactionTests.All, .. HandoverTests.All, .. SizeTests.All, .. SlopeTests.All, .. EntryTests.All, .. StockTests.All, .. RegressionTests.All, .. game.HasVehicles ? VehicleTests.All : []])
        {
            if (only is not null && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
            ran++;
            var clock = Stopwatch.StartNew();
            string? problem = null;
            try
            {
                game.Reset();
                test(game);
                if (game.Faults.Count > 0) problem = $"the mod failed: {string.Join("; ", game.Faults.Distinct())}";
            }
            catch (Exception e)
            {
                problem = e is TestFailed ? e.Message : e.ToString();
                if (game.Faults.Count > 0) problem += $"\n     the mod failed: {string.Join("; ", game.Faults.Distinct())}";
            }
            if (problem is not null) failed++;
            Console.WriteLine($"{(problem is null ? "ok  " : "FAIL")} {name} ({clock.Elapsed.TotalSeconds:0.0} s){(problem is null ? "" : "\n     " + problem)}");
        }
        Console.WriteLine(ran == 0 ? $"No test has '{only}' in its name" : $"{ran - failed} of {ran} passed");
        return ran == 0 || failed > 0 ? 1 : 0;
    }
}
