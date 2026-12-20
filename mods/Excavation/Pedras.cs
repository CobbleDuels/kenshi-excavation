using System.Numerics;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// As pedras soltas do mapa que ficavam onde se cavou saem do caminho junto com a terra: sem isto a malha de navegação guarda um buraco onde elas estavam.
/// O jogo monta a malha em outros threads, por isso só se leem as cópias públicas do Trabalho.
static class Pedras
{
    const float Folga = 24; // meia pedra
    const float Longe = 500; // a maior pilha de pedras
    const float Corpo = 9;
    static Func<Trabalho?> _trabalho = null!;

    static Obra[] Obras => _trabalho()?.Visiveis ?? [];

    public static void Instalar(ModContext c, Func<Trabalho?> trabalho)
    {
        _trabalho = trabalho;
        c.Harmony.Patch(AccessTools.Method(typeof(ZoneGeometryGatherer), "AddFoliageObstacle"), prefix: new(typeof(Pedras), nameof(Fica)));
    }

    static bool Fica(ZoneGeometryGatherer __instance, FoliageObstacles.FoliageObstacle o)
    {
        Vector2 p = new(o.Position.X, o.Position.Z);
        var perto = Obras.Where(obra => obra.Progresso > 0 && obra.Pega(p, Folga)).ToArray();
        if (perto.Length > 0) return false;
        // As pilhas grandes de pedra chegam longe do próprio centro: vale o tamanho de cada pedaço.
        perto = [.. Obras.Where(obra => obra.Progresso > 0 && obra.Pega(p, Longe))];
        if (perto.Length == 0 || o.Collision is null || o.Walkable || __instance._collision.Get(o.Collision) is not { } pedra) return true;
        foreach (var pedaco in pedra.Shapes)
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (var v in pedaco.Vertices)
            {
                var m = Vector3.Transform(v, o.Transform);
                (min, max) = (Vector3.Min(min, m), Vector3.Max(max, m));
            }
            if (Array.Exists(perto, obra => min.Y < obra.Piso + 25 && max.Y > obra.Piso && obra.AbertaNaCaixa(new(min.X - Corpo, min.Z - Corpo), new(max.X + Corpo, max.Z + Corpo)))) return false;
        }
        return true;
    }
}
