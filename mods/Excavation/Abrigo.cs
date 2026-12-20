using System.Numerics;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation.Weather;

namespace Excavation;

/// Embaixo da rocha não chove ácido nem chega areia: cavernas e túneis abrigam do tempo, como as construções do jogo.
static class Abrigo
{
    static Func<Trabalho?> _trabalho = () => null;

    public static void Instalar(ModContext c, Func<Trabalho?> trabalho)
    {
        _trabalho = trabalho;
        foreach (string efeito in (string[])["RegionWeather", "LocalEffects"])
            c.Harmony.Patch(AccessTools.Method(typeof(WeatherSystem), efeito), prefix: new(typeof(Abrigo), nameof(Passa)));
        c.Harmony.Patch(AccessTools.Method(typeof(WeatherSystem), "AcidUnderfoot"), prefix: new(typeof(Abrigo), nameof(Pisa)));
    }

    static bool Passa(Vector3 at) => !Coberto(at);

    static void Pisa(Meitou.Simulation.World world, int i, ref bool outdoors)
    {
        if (outdoors && Coberto(world.Characters.Next[i].Position)) outdoors = false;
    }

    public static bool Coberto(Vector3 p)
    {
        if (_trabalho() is not { } t) return false;
        foreach (var c in t.Cavernas)
            if (Vector2.DistanceSquared(new(p.X, p.Z), new(c.Origem.X, c.Origem.Z)) < c.Alcance * c.Alcance && c.ParaDentro(p.X, p.Z) > c.Recuo && c.NaPlanta(p.X, p.Z)) return true;
        foreach (var o in t.Visiveis)
            if (!o.ParaBaixo && !o.EmRampa && Vector2.Distance(new(p.X, p.Z), o.Planta.Origem) < o.Planta.Forma.Alcance * 2 + 100 && o.AbertaEm(new(p.X, p.Z))) return true;
        return false;
    }
}
