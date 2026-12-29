using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Weather;

namespace Excavation;

/// Under the rock is closed in: no rain, sand, gas or wind gets there, lamps work by day and a fight is at close quarters.
sealed class RockShelter : IShelterSource
{
    public Shelter ShelterAt(World world, in ShelterAsk ask) =>
        Indoors.Under(world, ask.Position + new Vector3(0, 4, 0)) ? Shelter.Enclosed : Shelter.None;
}
