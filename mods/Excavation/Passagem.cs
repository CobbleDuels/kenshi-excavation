using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace Excavation;

/// Dá para entrar na caverna? O lugar é escolhido pelo relevo, mas as pedras grandes do mapa não são relevo e podem tapar a boca. Com a região
/// carregada, pede ao jogo um caminho de fora até a primeira sala; a conta é lenta e corre fora da simulação.
public sealed class Passagem
{
    const int Intervalo = 10_000; // ms de verdade: o jogo refaz os caminhos em segundo plano, e o chão recém-aberto demora
    Task<bool>? _conta;
    long _proxima = -1;
    int _falhas;

    /// true: entra-se nela; false: tapada; null: ainda não se sabe.
    public bool? Conferir(World world, Caverna c)
    {
        if (_conta is { IsCompleted: false }) return null;
        if (_conta is { } feita)
        {
            _conta = null;
            bool? passa = feita.IsCompletedSuccessfully ? feita.Result : null;
            if (passa == true) return true;
            if (passa == false && ++_falhas >= 3) return false;
            _proxima = Environment.TickCount64 + Intervalo;
        }
        if (_proxima < 0) _proxima = Environment.TickCount64 + Intervalo;
        var chao = world.Walkability;
        var sala = c.Salas[0];
        if (world.Tick % 20 != c.Semente % 20 || Environment.TickCount64 < _proxima || !Carregada(chao, c)) return null;
        _conta = Task.Run(() => Passa(chao, c, sala));
        return null;
    }

    static bool Passa(IWalkability chao, Caverna c, Vector3 sala)
    {
        if (!chao.IsWalkable(sala.X, sala.Z, sala.Y)) return false;
        for (int i = 0; i < 15; i++)
        {
            // Na frente da boca, cada vez mais longe e mais aberto.
            var p = c.Boca + Caverna.ParaFora(c.Frente, (i % 5 - 2) * 0.45f) * (500 + 350 * (i / 5));
            if (!chao.IsWalkable(p.X, p.Y)) continue;
            var caminho = chao.FindPath(new(p.X, chao.GroundHeight(p.X, p.Y), p.Y), sala);
            if (caminho is { Found: true, IsProvisional: false, Points: [.., var fim] } && Vector2.Distance(new(fim.X, fim.Z), new(sala.X, sala.Z)) < 40) return true;
        }
        return false;
    }

    /// Todas as zonas da caverna e da frente dela: na beira do que está carregado, todo caminho parece cortado.
    static bool Carregada(IWalkability chao, Caverna c)
    {
        if (((chao as NavAdapter)?.Navmesh ?? chao as NavmeshWalkability) is not { } malha) return false;
        Vector2 centro = new(c.Origem.X, c.Origem.Z), longe = c.Boca - c.Frente * 1300;
        var de = Vector2.Min(centro - new Vector2(c.Alcance), longe);
        var ate = Vector2.Max(centro + new Vector2(c.Alcance), longe);
        ZoneCoordinate a = WorldLayout.ZoneOf(de.X, de.Y), b = WorldLayout.ZoneOf(ate.X, ate.Y);
        for (int x = Math.Min(a.X, b.X); x <= Math.Max(a.X, b.X); x++)
            for (int z = Math.Min(a.Y, b.Y); z <= Math.Max(a.Y, b.Y); z++)
                if (!malha.World.Contains(new(x, z))) return false;
        return true;
    }
}
