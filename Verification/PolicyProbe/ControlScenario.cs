using AdvancedAIFramework.Contracts;
using System.Numerics;

namespace PolicyProbe;

// Test coordinates designate two marked lanes. Only contacts in the current frame
// can become targets. The fixture's entities, ownership, path and diagnoses stay on the host.
public sealed class ControlScenario(string mode, Vector2 destination, double start) : ICharacterPolicy
{
    private ContactKey? near, far;
    private Fire? once;
    private long sequence;
    private double? returnedAt;

    public ValueTask<ActionIntent> DecideAsync(ObservationFrame frame,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Decide(frame));
    }

    private ActionIntent Decide(ObservationFrame frame)
    {
        double age=frame.Time-start;
        if (age<0) return default;
        var move=new ActionIntent(mode=="preset" ? Movement.FollowPath : Movement.Navigate,destination);
        if (frame.Self.Returned)
        {
            returnedAt ??= frame.Time;
            return frame.Time-returnedAt < (mode=="yieldlock" ? 2 : 1)
                ? default : move with { Ownership=Ownership.Retake };
        }
        if (returnedAt==null && (mode is "control" or "preset" && age>1 ||
            mode=="yieldlock" && age>.4 ||
            mode is "directed" or "swap" or "mixed" && frame.Self.Arrived))
            return new(Movement.Stop,Ownership:frame.Self.Arrived ? Ownership.ReturnOnArrival : Ownership.Return);

        if (mode is "yield" or "yieldlock" or "parallel" ||
            mode=="mixed" && (age<.35 || age is >=2.25 and <4))
            return move with { Fire=new(Attack.Vanilla,0) };

        foreach (var c in frame.Contacts)
        {
            if (c.Source!=Source.Vision || Math.Abs(c.Position.Y-destination.Y)>95) continue;
            float dx=c.Position.X-destination.X;
            if (Math.Abs(dx+342)<22) near ??= c.Key;
            if (Math.Abs(dx+126)<22) far ??= c.Key;
        }
        var key=mode is "swap" or "directed" && age>=1.65 ? far ?? near : near;
        if (!key.HasValue || !frame.Contacts.Any(c=>c.Key==key)) return move;
        if (mode is "directed" or "swap" && age is >.25 and <4 ||
            mode=="crossing" && age>.25 || mode=="mixed" && age is >=.35 and <1.65)
            return move with { Fire=new(Attack.Engage,++sequence,key) };
        if (mode=="once" && age>.55 || mode is "identity" or "expire" && age>.25 ||
            mode=="cancel" && age is >.25 and <.55)
        {
            once ??= new(Attack.Once,++sequence,key);
            return move with { Fire=once.Value };
        }
        return move;
    }
}
