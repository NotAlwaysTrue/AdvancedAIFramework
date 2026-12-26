using AdvancedAIFramework.Contracts;

namespace PolicyProbe;

// Only an explicit intent crosses this test boundary. A missing or revoked key cannot
// be replaced by a nearby contact with the same position or type.
public sealed class CommandPolicy : ICharacterPolicy
{
    private sealed record Command(ActionIntent Intent);
    private volatile Command? current;
    public void Send(ActionIntent intent) => current=new(intent);

    public ValueTask<ActionIntent> DecideAsync(ObservationFrame frame,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var intent=current?.Intent ?? default;
        if (intent.Fire.Contact is { } key && !frame.Contacts.Any(c=>c.Key==key))
            return ValueTask.FromResult(default(ActionIntent));
        if (intent.Ownership==Ownership.Retake && !frame.Self.Returned)
            intent=intent with { Ownership=Ownership.Keep };
        return ValueTask.FromResult(intent);
    }
}
