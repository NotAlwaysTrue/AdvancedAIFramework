using AdvancedAIFramework.Contracts;

namespace PolicyProbe;

// The host releases the first decision only after observing further simulation steps.
// A synchronous dispatch on the simulation thread would hit the independent timeout.
public sealed class PausedWorker : ICharacterPolicy
{
    private readonly ManualResetEventSlim release=new();
    private int started;
    public int ThreadId => Volatile.Read(ref started);
    public volatile bool TimedOut;
    public volatile bool Received;
    public void Release() => release.Set();

    public ValueTask<ActionIntent> DecideAsync(ObservationFrame frame,CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref started,Environment.CurrentManagedThreadId,0)==0)
            TimedOut=!release.Wait(TimeSpan.FromSeconds(3),token);
        if (frame.Delta.Events.Any(e=>e.Order?.Instruction=="during-wait")) Received=true;
        return ValueTask.FromResult(default(ActionIntent));
    }
}
