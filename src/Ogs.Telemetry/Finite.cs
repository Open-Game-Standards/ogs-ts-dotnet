using System.Numerics;

namespace Ogs.Telemetry
{

static class Finite
{
    public static bool Number(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    public static bool Number(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    public static float OrZero(float v) => Number(v) ? v : 0f;
    public static bool Vector(Vector3 v) => Number(v.X) && Number(v.Y) && Number(v.Z);
    public static bool Rotation(Quaternion q) => Number(q.X) && Number(q.Y) && Number(q.Z) && Number(q.W);
    public static bool Pose(double time, Vector3 position, Quaternion orientation) =>
        Number(time) && Vector(position) && Rotation(orientation);
}
}
