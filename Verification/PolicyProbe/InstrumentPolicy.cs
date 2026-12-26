using System.Numerics;
using AdvancedAIFramework.Contracts;

namespace PolicyProbe;

public sealed class InstrumentPolicy : ICharacterPolicy
{
    public volatile bool Complete;
    public volatile bool Revoked;
    public ValueTask<ActionIntent> DecideAsync(ObservationFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (frame.LastOperation is { Succeeded:true, Sequence:1 }) Complete=true;
        if (Complete)
        {
            Revoked=frame.Operations.IsEmpty;
            return ValueTask.FromResult(new ActionIntent(Movement.Walk,Vector2.UnitX));
        }
        return ValueTask.FromResult(frame.Operations.IsEmpty ? default :
            new ActionIntent(Movement.Stop,Operation:new(frame.Operations.Single(),1,"sample")));
    }
}
