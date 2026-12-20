using System.Numerics;

namespace Excavation;

/// An empty space under the mountain: what a dig has opened so far, or a cave. CaveView draws it and makes the camera, clicks and light follow this volume.
public interface ICavity
{
    /// Changes when the drawing has to be redone.
    string Signature { get; }

    /// The meshes are relative to this point.
    Vector3 Origin { get; }
    float Reach { get; }
    (float Min, float Max) Heights { get; }

    /// Positive inside, roughly in units.
    float Inside(Vector3 p);
    /// Like Inside, but without jumps and counting the floor: zero is the visible surface, ground included.
    float Field(Vector3 m);
    bool InPlan(float x, float z);
    float FloorAt(float x, float z);
    float Ceiling(float x, float z);
    Vector3 FloorNormal(float x, float z) => Vector3.UnitY;

    /// Close to the surface, where the terrain has to trim the rock inside?
    bool NearMouth(Vector3 p);

    /// Closed volume that cuts the terrain.
    Mesh Mask();

    /// The cut for when the eye is inside: a box from the mouth to the far end. With the curves of the volume, a ray that leaves and enters again
    /// would make the game cut only from the second entry on, and the map's rocks inside the mountain would show up.
    Mesh MaskFromInside(ICavity[] group)
    {
        // Only the mask that holds the eye is drawn: it has to cover everything in sight, starting at the mouth of the whole set.
        var (start, forward) = Entrance ?? group.FirstOrDefault(c => c.Entrance is not null)?.Entrance ?? Wall;
        var side = new Vector2(-forward.Y, forward.X);
        float far = 0, left = 0, right = 0, bottom = Heights.Min, top = Heights.Max;
        foreach (var c in group)
        {
            (bottom, top) = (MathF.Min(bottom, c.Heights.Min), MathF.Max(top, c.Heights.Max));
            foreach (var p in c.Corners)
            {
                float sideways = Vector2.Dot(p - start, side);
                far = MathF.Max(far, Vector2.Dot(p - start, forward));
                (left, right) = (MathF.Min(left, sideways), MathF.Max(right, sideways));
            }
        }
        return Mesh.Box(start - new Vector2(Origin.X, Origin.Z), forward, far + 20, left - 20, right + 20, bottom - 30 - Origin.Y, top + 10 - Origin.Y);
    }

    /// Where people come in from outside and which way they face; null for a piece that starts from another one.
    (Vector2 Point, Vector2 Forward)? Entrance { get; }

    /// The same for any piece, even one that starts from another.
    (Vector2 Point, Vector2 Forward) Wall { get; }

    /// Map points that surround the whole piece once it is finished.
    IEnumerable<Vector2> Corners { get; }

    /// The rock seen from inside.
    Mesh Rock(ICavity[] neighbors);
}
