using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;

namespace Excavation;

/// The game's own rule for building on a slope: what has to be in the ground is in it, and nothing else is. The mountain only gives way where that fails.
/// Worked out here because the simulation, which has no such check, must come to the same answer as the preview.
static class Footing
{
    const float Slack = 1.5f; // the ground is kept in steps, and the preview measures it as drawn
    const float LowestGround = 100, SteepestNormal = 0.2f, NoLimit = 1e8f;

    /// How the player leans the building in hand with the ground, 0 to 1; the game starts at 0.2.
    internal static float Tilt = 0.2f;

    /// Put on other things, not on the ground.
    internal static bool Snaps(BuildingBuildData b) => !b.SnapsToFoliage && (b.HasGunTurret || b.SnapsTo.Count > 0);

    /// Would the game refuse the building in hand there, at whatever height?
    internal static bool Refuses(BuildingBuildData b, Vector2 at, float yaw, (Vector2 Min, Vector2 Max) box, Func<float, float, float> ground)
    {
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        var normal = Normal(at, turn, box, ground);
        if (TooSteep(b, normal)) return true;
        float lean = MathF.Acos(Math.Clamp(normal.Y, -1, 1)) * (b.GhostMatchesSlope ? 1 : Tilt);
        if (b.MaxSlope > 0) lean = MathF.Min(lean, b.MaxSlope * MathF.PI / 180);
        var axis = Vector3.Cross(Vector3.UnitY, normal);
        if (axis.LengthSquared() > 1e-10f) turn = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), lean) * turn;
        var (over, under) = Room(b, new(at.X, 0, at.Y), turn, ground);
        return over + under < -0.002f;
    }

    /// Does the ground come up through a building that stands there?
    internal static bool Buried(BuildingBuildData b, Vector3 at, Quaternion rotation, (Vector2 Min, Vector2 Max) box, Func<float, float, float> ground)
    {
        var ahead = Vector3.Transform(Vector3.UnitX, rotation);
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-ahead.Z, ahead.X));
        return TooSteep(b, Normal(new(at.X, at.Z), turn, box, ground)) || Room(b, at, rotation, ground).Over < -Slack;
    }

    static bool TooSteep(BuildingBuildData b, Vector3 normal) => normal.Y < SteepestNormal
        || b.GhostMatchesSlope && b.MaxSlope > 0 && MathF.Acos(Math.Clamp(normal.Y, -1, 1)) * 180 / MathF.PI > b.MaxSlope;

    static Vector3 Normal(Vector2 at, Quaternion turn, (Vector2 Min, Vector2 Max) box, Func<float, float, float> ground)
    {
        Vector3 Corner(float x, float z)
        {
            var p = Vector3.Transform(new(x, 0, z), turn);
            return new(p.X + at.X, ground(p.X + at.X, p.Z + at.Y), p.Z + at.Y);
        }
        Vector3 a = Corner(box.Min.X, box.Min.Y), b = Corner(box.Max.X, box.Min.Y), c = Corner(box.Max.X, box.Max.Y), d = Corner(box.Min.X, box.Max.Y);
        var normal = Vector3.Cross(c - a, d - b);
        if (normal.LengthSquared() < 1e-9f) return Vector3.UnitY;
        normal = Vector3.Normalize(normal);
        return normal.Y < 0 ? -normal : normal;
    }

    /// How far it can go down before its floor meets the ground, and up before its foundations leave it. Below zero where that is so already.
    internal static (float Over, float Under) Room(BuildingBuildData b, Vector3 at, Quaternion rotation, Func<float, float, float> ground)
    {
        var parts = Halls.Feet(b, at);
        float over = NoLimit, under = NoLimit;
        foreach (var (above, corners) in parts)
            if (above) over = MathF.Min(over, Gap(corners, 0));
            else under = MathF.Min(under, -Gap(corners, 0, highest: true));
        // One with only floors or only foundations is given some play instead.
        if (parts.Length > 0 && b.VerticalPositionTolerance is var play && play != 0)
        {
            if (!Array.Exists(parts, p => p.Above)) over = MathF.Min(over, Gap(parts[0].Corners, play));
            if (Array.TrueForAll(parts, p => p.Above)) under = MathF.Min(under, -Gap(parts[0].Corners, -MathF.Abs(play), highest: true));
        }
        return (over, under);

        float Gap(Vector3[] corners, float shift, bool highest = false)
        {
            var lift = Vector3.Transform(new(0, shift * b.Scale, 0), rotation);
            var gaps = corners.Select(c => Vector3.Transform(c, rotation) + at + lift).Select(p => p.Y - MathF.Max(ground(p.X, p.Z), LowestGround));
            return highest ? gaps.Max() : gaps.Min();
        }
    }
}
