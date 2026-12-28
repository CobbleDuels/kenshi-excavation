using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace Excavation;

/// Whatever happens to a child, whether robbed, caged, enslaved or dead, it keeps something on: a shirt and trousers, put back in the tick they were taken.
sealed class Wardrobe : ITickSystem
{
    const string Shirt = "1168-gamedata.base", Trousers = "551-gamedata.base"; // Cloth Shirt, Halfpants (ragged)
    CharacterAssembly? _assembly;

    readonly List<CharacterId> _small = [];
    bool _begun;

    /// Who is small is looked up once in 40 ticks; their clothes are looked at every tick.
    public void SlowWorld(World world)
    {
        var table = world.Characters;
        if (!_begun || world.Tick % 40 == 0)
        {
            _begun = true;
            _small.Clear();
            for (int s = 0; s < table.HighWater; s++)
                if (table.Cold(s) is { Stats: { } stats } && Families.Small.On(stats) is not null) _small.Add(table.IdOf(s));
        }
        foreach (var id in _small)
            if (table.TryResolveNext(id, out int slot) && table.Cold(slot) is { Stats: { } stats } cold && Families.Small.On(stats) is not null) Cover(world, cold);
    }

    internal void Cover(World world, CharacterId id, CharacterCold cold)
    {
        if (!_small.Contains(id)) _small.Add(id);
        Cover(world, cold);
    }

    void Cover(World world, CharacterCold cold)
    {
        if (cold.Inventory is not { } bag || world.SystemOf<PopulationSystem>() is not { Data: var data }) return;
        bool Bare(string section) => !bag.Items.Exists(i => i.Section == section);
        bool legs = Bare("legs"), chest = Bare("shirt") && Bare("armour");
        if (!legs && !chest) return;
        if (legs) Wear(Trousers);
        if (chest) Wear(Shirt);
        (_assembly ??= new(data)).RefreshEquipment(cold);

        void Wear(string record)
        {
            if (data.Items.Create(record, 1) is { } piece) InventoryCommands.TryEquip(bag, piece, cold);
        }
    }
}
