using System.Numerics;
using AdvancedAIFramework.Contracts;

namespace AdvancedAIFramework.Perception;

public sealed record VisionSettings(float Distance = 3000, float Angle = 150, bool Windows = true, int Period = 3)
{
    internal void Validate()
    {
        if (!(Distance > 0 && float.IsFinite(Distance)) || Angle is not (> 0 and <= 360) || Period < 1)
            throw new ArgumentOutOfRangeException(nameof(VisionSettings));
    }

    // Phase by observer, never by an unseen target's identity or the number of world entities.
    internal bool Discover(long step, long binding) => step % Period == binding % Period;

    internal bool Review(long step, long last, bool delivering) =>
        step != last && (delivering || last < 0 || step - last >= Period);

    // Angle and distance are constant throughout a scan. Keep the original
    // dot-product boundary, including wide cones and the tolerance at the edge.
    internal readonly struct Cone(VisionSettings settings)
    {
        private readonly float rangeSquared = settings.Distance * settings.Distance;
        private readonly bool full = settings.Angle == 360;
        private readonly float cosine = MathF.Cos(settings.Angle * MathF.PI / 360);

        internal bool Includes(Vector2 delta, float facing)
        {
            float d2 = delta.LengthSquared();
            if (!float.IsFinite(d2) || d2 > rangeSquared) return false;
            return d2 == 0 || full ||
                delta.X * MathF.Sign(facing) >= MathF.Sqrt(d2) * cosine - .0001f;
        }
    }

    public bool Includes(Vector2 delta, float facing) => new Cone(this).Includes(delta,facing);
}

internal static class Senses
{
    // Bin bearings and range rather than returning the true point with a confidence label.
    // Keep signed sectors, including both representations of the rear
    // direction. Rounding to a negative zero also preserves its sine.
    private static readonly Vector2[] nearBearings = Bearings(16);
    private static readonly Vector2[] farBearings = Bearings(8);

    private static Vector2[] Bearings(int sectors)
    {
        float slice = MathF.Tau / sectors;
        var table = new Vector2[sectors + 1];
        for (int i=0;i<table.Length;i++)
        {
            float angle=(i-sectors/2)*slice;
            table[i]=new(MathF.Cos(angle),MathF.Sin(angle));
        }
        return table;
    }

    internal static Noise Locate(Vector2 listener, Vector2 source, float path, float range, SoundClass category)
    {
        var delta = source - listener;
        float strength = Math.Clamp(1 - path / range,0,1);
        int sectors = strength >= .5f ? 16 : 8;
        float slice = MathF.Tau / sectors;
        float sector = MathF.Round(MathF.Atan2(delta.Y,delta.X)/slice);
        var bearing = sector==0 ? new Vector2(1,sector) :
            !float.IsFinite(sector) ? new Vector2(float.NaN,float.NaN) :
            (sectors==16 ? nearBearings : farBearings)[(int)sector+sectors/2];
        float bin = strength >= .5f ? 100 : 250;
        float distance = (MathF.Floor(delta.Length()/bin)+.5f)*bin;
        float radius = bin*.5f + distance*slice*.5f;
        return new(category,MathF.Round(strength*20)/20,bearing,listener+bearing*distance,radius);
    }

    internal static Vector2 HeatSpot(Vector2 point) => new(MathF.Round(point.X/32)*32,MathF.Round(point.Y/32)*32);
}
