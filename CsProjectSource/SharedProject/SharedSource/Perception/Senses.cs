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

    public bool Includes(Vector2 delta, float facing)
    {
        float d2 = delta.LengthSquared();
        if (!float.IsFinite(d2) || d2 > Distance * Distance) return false;
        return d2 == 0 || Angle == 360 ||
            delta.X * MathF.Sign(facing) >= MathF.Sqrt(d2) * MathF.Cos(Angle * MathF.PI / 360) - .0001f;
    }
}

internal static class Senses
{
    // Bin bearings and range rather than returning the true point with a confidence label.
    internal static Noise Locate(Vector2 listener, Vector2 source, float path, float range, SoundClass category)
    {
        var delta = source - listener;
        float strength = Math.Clamp(1 - path / range,0,1);
        int sectors = strength >= .5f ? 16 : 8;
        float slice = MathF.Tau / sectors;
        float angle = MathF.Round(MathF.Atan2(delta.Y,delta.X)/slice)*slice;
        var bearing = new Vector2(MathF.Cos(angle),MathF.Sin(angle));
        float bin = strength >= .5f ? 100 : 250;
        float distance = (MathF.Floor(delta.Length()/bin)+.5f)*bin;
        float radius = bin*.5f + distance*slice*.5f;
        return new(category,MathF.Round(strength*20)/20,bearing,listener+bearing*distance,radius);
    }

    internal static Vector2 HeatSpot(Vector2 point) => new(MathF.Round(point.X/32)*32,MathF.Round(point.Y/32)*32);
}
