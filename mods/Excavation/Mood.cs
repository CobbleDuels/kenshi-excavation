using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Data.World;

namespace Excavation;

/// How a cave looks and sounds in each region. The kind of region is the one the game already uses for its ambient sound.
sealed record Mood(string Name)
{
    public enum Cover { None, Moss, Drift, Dust, Tide, Lichen }
    public enum Spot { Floor, Wall, Ceiling }

    /// "Size" is the largest side in units; "Each" how many per 100 units of cave, and "Light" those that only grow near the mouth.
    public readonly record struct Plant(string Mesh, string Material, float Small, float Large, Spot Spot, float Each, bool Light = false, bool Glows = false);

    public Cover Covers { get; init; }
    public string Coat { get; init; } = ""; // texture and normal map of what covers the rock; empty: the ground of that place
    public float Amount { get; init; } = 0.5f;
    public Vector3 CoatTone { get; init; } = Vector3.One;
    public Vector3 Tone { get; init; } = Vector3.One;
    public float Wet { get; init; } // shine of the stone and puddles
    public float Gloom { get; init; } = 1; // how fast the daylight dies
    public float Fog { get; init; } = 1;
    public Vector3 Haze { get; init; } = new(0.42f, 0.44f, 0.46f); // the fog takes the light of the place
    public Plant[] Plants { get; init; } = [];
    public bool Flakes { get; init; }

    public float Drips { get; init; } = 4; // per minute, for a mid-size cave
    public float Wind { get; init; } = 0.6f;
    public float Drone { get; init; } = 0.6f;
    public float Insects { get; init; }
    public float Surf { get; init; }
    public float Trickle { get; init; } = 0.4f; // sand and pebbles falling, per minute
    public float Metal { get; init; } // creaks per minute
    public float Whispers { get; init; }

    const string Plants_ = "newland/Assets/Plants/", Things = "newland/Assets/Things/";
    static string Solid(string name) => $"{name}_DIF.dds|{name}_NML.dds";
    static string Leaf(string name, string? normal = null) => $"{name}_DIF.dds|{normal ?? name}_NML.dds|leaf";

    static readonly Plant Fern = new(Plants_ + "ForestFern01.mesh", Leaf("ForestFern"), 16, 32, Spot.Floor, 3, Light: true),
        Lichen = new(Plants_ + "LandLICHEN01.mesh", Solid("LandLICHEN01"), 6, 14, Spot.Floor, 2),
        Gunge = new(Plants_ + "VineGiant01.mesh", Leaf("Hanging_Gunge"), 28, 60, Spot.Ceiling, 2.5f),
        Roots = new(Plants_ + "RootTuft01.mesh", Decorations.Roots, 22, 46, Spot.Ceiling, 1.6f),
        Skull = new(Things + "Bleached_Skull01.mesh", Solid("Bleached_Skull01"), 9, 16, Spot.Floor, 0.5f),
        Glow = new(Plants_ + "Gulch_Glow-Plant01.mesh", Solid("Gulch_Glow-Plant") + "|glow", 10, 22, Spot.Floor, 0.9f, Glows: true),
        DryGrass = new(Plants_ + "DesertGrass02_BaseClump.mesh", Leaf("DesertGrass02"), 14, 26, Spot.Floor, 3, Light: true),
        Trumpet = new(Plants_ + "LandTrumpet01.mesh", Solid("LandTrumpet01"), 8, 20, Spot.Floor, 1.2f);
    static Plant Nodule(int n) => new(Plants_ + $"SwampNodule0{n}.mesh", Solid("SwampNodules"), 8, 22, n == 2 ? Spot.Wall : Spot.Floor, 1.1f);

    static readonly Dictionary<Meitou.Data.World.Ambience, Mood> All = new()
    {
        [Meitou.Data.World.Ambience.Swamplands] = new("Swamp") { Covers = Cover.Moss, Coat = "moss|moss", Amount = 0.62f, Tone = new(0.88f, 1, 0.86f), Wet = 1, Gloom = 1.25f, Fog = 1.5f,
            Plants = [Nodule(1), Nodule(2), Nodule(3), new(Plants_ + "SwampFloor_Leaf01.mesh", Leaf("SwampFloor_Leaf02", "SwampFloor_Leaf01"), 14, 28, Spot.Floor, 2.5f), Fern with { Each = 1.5f }, Gunge, Roots,
                new(Plants_ + "Spore01.mesh", Leaf("Spore01"), 10, 22, Spot.Floor, 1), Glow with { Each = 0.35f }],
            Drips = 26, Wind = 0.25f, Drone = 0.7f, Insects = 1, Trickle = 0.1f },
        [Meitou.Data.World.Ambience.Jungle] = new("Jungle") { Covers = Cover.Moss, Coat = "moss|moss", Amount = 0.55f, Tone = new(0.92f, 1, 0.92f), Wet = 0.7f, Fog = 1.2f,
            Plants = [Fern, Gunge with { Each = 1.5f }, Roots, Glow with { Each = 1 }, new(Plants_ + "Spore02.mesh", "Spore02[Blister]_DIF.dds|Spore02_NML.dds|leaf", 10, 24, Spot.Floor, 1), Lichen],
            Drips = 16, Wind = 0.35f, Insects = 0.7f, Trickle = 0.2f },
        [Meitou.Data.World.Ambience.Forest] = new("Forest") { Covers = Cover.Moss, Coat = "moss|moss", Amount = 0.45f, Wet = 0.45f,
            Plants = [Fern, Roots with { Each = 2.4f }, Lichen, Glow with { Each = 0.4f }], Drips = 12, Wind = 0.5f, Insects = 0.35f, Trickle = 0.3f },
        [Meitou.Data.World.Ambience.Coast] = new("Coast") { Covers = Cover.Tide, Coat = "SeaWeedPlane_DIF.dds|SeaWeedPlane_NML.dds", Amount = 0.52f, CoatTone = new(0.42f, 0.55f, 0.55f), Tone = new(0.9f, 0.97f, 1), Wet = 0.9f, Fog = 1.1f,
            Plants = [Trumpet with { Each = 2 }, new(Plants_ + "LandUrchin01.mesh", Solid("LandUrchin01"), 6, 14, Spot.Floor, 1.4f), new(Plants_ + "Spong_Plant.mesh", Solid("Spong_Plant"), 8, 18, Spot.Wall, 1.2f)],
            Drips = 20, Wind = 0.5f, Surf = 1, Trickle = 0.1f },
        [Meitou.Data.World.Ambience.Desert] = new("Desert") { Covers = Cover.Drift, Coat = "DesertSands_DIF.dds|DesertSands_NML.dds", Amount = 0.6f, CoatTone = new(0.8f), Tone = new(1, 0.98f, 0.94f), Gloom = 0.8f, Fog = 0.25f,
            Plants = [DryGrass, Skull, Trumpet with { Each = 0.4f }], Drips = 0.6f, Wind = 1, Drone = 0.5f, Trickle = 3 },
        [Meitou.Data.World.Ambience.Canyons] = new("Canyon") { Covers = Cover.Drift, Coat = "DesertSands_DIF.dds|DesertSands_NML.dds", Amount = 0.42f, CoatTone = new(0.62f, 0.52f, 0.46f), Fog = 0.5f,
            Plants = [DryGrass with { Each = 1.5f }, Trumpet, Lichen with { Each = 0.8f }, Skull], Drips = 3, Wind = 0.9f, Trickle = 2 },
        [Meitou.Data.World.Ambience.Plains] = new("Plains") { Covers = Cover.Lichen, Coat = "Lichen_Rock_DIF.dds|Lichen_Rock_NML.dds", Amount = 0.42f, CoatTone = new(0.52f, 0.55f, 0.46f), Wet = 0.2f, Fog = 0.7f,
            Plants = [DryGrass with { Each = 2 }, Roots, Lichen], Drips = 6, Wind = 0.6f, Insects = 0.15f, Trickle = 0.8f },
        [Meitou.Data.World.Ambience.Boneyard] = new("Boneyard") { Covers = Cover.Lichen, Coat = "Lichen_Rock_DIF.dds|Lichen_Rock_NML.dds", Amount = 0.58f, CoatTone = new(0.6f, 0.62f, 0.64f), Tone = new(0.9f, 0.93f, 0.97f), Wet = 0.35f, Gloom = 1.3f, Fog = 2.4f,
            Plants = [Skull with { Each = 1.6f }, new(Plants_ + "Sticky_Plant01.mesh", Leaf("Sticky_Plant01"), 10, 22, Spot.Floor, 0.8f), Glow with { Each = 0.25f }],
            Drips = 7, Wind = 0.4f, Drone = 1, Trickle = 0.4f, Whispers = 1 },
        [Meitou.Data.World.Ambience.Ashlands] = new("Ashlands") { Covers = Cover.Dust, Coat = "Ashland_Ash_DIF.dds|Ashland_Ash_NML.dds", Amount = 0.8f, CoatTone = new(0.8f), Tone = new(0.85f, 0.87f, 0.9f), Gloom = 1.2f, Fog = 0.8f, Flakes = true,
            Plants = [Skull], Drips = 0, Wind = 0.8f, Drone = 1, Trickle = 1.4f, Metal = 1.6f },
        [Meitou.Data.World.Ambience.Tarsands] = new("Tarsands") { Covers = Cover.Tide, Coat = "SeaWeed-Tarsand_DIF.dds|SeaWeedPlane_NML.dds", Amount = 0.55f, Tone = new(0.85f, 0.84f, 0.84f), Wet = 0.8f, Gloom = 1.2f, Fog = 1.2f,
            Plants = [new(Plants_ + "Sticky_Plant01.mesh", Leaf("Sticky_Plant01"), 10, 24, Spot.Floor, 1.2f), Skull], Drips = 9, Wind = 0.6f, Drone = 1, Metal = 1.2f, Trickle = 0.6f },
    };

    public static string? Forced; // prototype only: the cave-theme command
    public static string Names => string.Join(", ", All.Values.Select(a => a.Name));
    static BiomeMap? _regions;
    static GameDatabaseLookup? _find;
    delegate int GameDatabaseLookup(string region);

    public static void Install(Meitou.Modding.ModContext c) => _find = id => c.Data?.Find(id)?.GetInt("ambience", 4) ?? 4;

    public static Mood At(float x, float z, Func<BiomeMap?> open)
    {
        if (Forced is not null && All.Values.FirstOrDefault(a => a.Name == Forced) is { } chosen) return chosen;
        _regions ??= open();
        int group = -1;
        if (_regions is { } map)
        {
            var (cx, cz) = WeatherAreas.CellOf(x, z);
            group = map.GroupOf(cx, cz);
        }
        int kind = group < 0 || _find is null ? 4 : _find(_regions!.Groups[group].Id);
        return All.GetValueOrDefault((Meitou.Data.World.Ambience)kind) ?? All[Meitou.Data.World.Ambience.Desert];
    }

    /// Smooth random values from 0 to 1, the same on every machine.
    public static float Noise(Vector3 p)
    {
        int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y), z = (int)MathF.Floor(p.Z);
        Vector3 f = p - new Vector3(x, y, z);
        f = f * f * (new Vector3(3) - 2 * f);
        float Row(int j, int k) => float.Lerp(Hash(x, y + j, z + k), Hash(x + 1, y + j, z + k), f.X);
        return float.Lerp(float.Lerp(Row(0, 0), Row(1, 0), f.Y), float.Lerp(Row(0, 1), Row(1, 1), f.Y), f.Z);

        static float Hash(int a, int b, int c)
        {
            uint h = unchecked((uint)(a * 374761393 + b * 668265263 + c * 1440662683));
            h = (h ^ (h >> 13)) * 1274126177;
            return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
        }
    }

    public static float Step(float from, float to, float x)
    {
        float t = Math.Clamp((x - from) / (to - from), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// How much of the rock is covered at a point: "above" the floor, "far" from daylight.
    public float Grown(Vector3 p, Vector3 n, float above, float far)
    {
        float noise = 0.6f * Noise(p / 46) + 0.28f * Noise(p / 17) + 0.12f * Noise(p / 6), near = MathF.Exp(-far / 320), first = 0.12f * MathF.Exp(-far / 130);
        noise += first; // thickest where the outside gets in
        return Covers switch
        {
            Cover.Moss => Step(0.42f, 0.62f, noise + (Amount - 0.5f) + 0.16f * n.Y + 0.14f * near - 0.08f * Step(30, 90, above)),
            Cover.Drift => Step(0.35f, 0.8f, n.Y) * Step(0.34f, 0.6f, noise * 0.8f + near * 0.45f + (Amount - 0.5f)),
            Cover.Dust => Step(0.15f, 0.7f, n.Y) * Step(0.1f, 0.5f, noise + Amount - 0.6f) * 0.95f,
            Cover.Tide => (1 - Step(14, 52, above + 26 * (noise - 0.5f))) * Step(0.35f, 0.6f, noise + Amount - 0.5f),
            Cover.Lichen => Step(0.5f, 0.68f, noise + (Amount - 0.5f) * 0.6f),
            _ => 0,
        };
    }
}
