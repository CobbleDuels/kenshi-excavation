using System.Collections.Concurrent;
using Meitou.Data.World;

namespace Excavation;

/// The ground as the game draws it: two flat triangles between every four samples. The height the game answers is a smooth blend of the four instead,
/// and at the foot of a steep hill the two are many units apart: the slope was left standing over the floor of a tunnel's mouth.
sealed class DrawnGround(Func<float, float, float> height)
{
    const int Step = WorldLayout.SampleSpacing;

    readonly ConcurrentDictionary<(int, int), float> _samples = [];

    public float At(float x, float z)
    {
        float u = x / Step, v = z / Step;
        int i = (int)MathF.Floor(u), j = (int)MathF.Floor(v);
        (u, v) = (u - i, v - j);
        float right = Sample(i + 1, j), down = Sample(i, j + 1);
        if (u + v <= 1)
        {
            float near = Sample(i, j);
            return near + u * (right - near) + v * (down - near);
        }
        float far = Sample(i + 1, j + 1);
        return far + (1 - u) * (down - far) + (1 - v) * (right - far);
    }

    float Sample(int i, int j) => _samples.TryGetValue((i, j), out float h) ? h : _samples[(i, j)] = height(i * Step, j * Step);
}
