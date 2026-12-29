using System.Collections.Concurrent;
using System.Collections.Immutable;
using AdvancedAIFramework.Contracts;

namespace PolicyProbe;

// Shared across two actors. Each actor numbers requests only within its own binding.
public sealed class BatchPolicy(int count) : IBatchCharacterPolicy, ITeamPolicy
{
    public readonly ConcurrentDictionary<ObserverScope,long> Successes = new();
    public readonly ConcurrentQueue<string> Errors = new();
    public int TwoActorCalls, Singles;

    private ActionIntent Act(ObservationFrame frame)
    {
        var stop = new ActionIntent(Movement.Stop);
        if (frame.Operations.Length != 1) return stop;
        var op = frame.Operations[0];
        long done = 0;
        if (frame.LastOperation is { } last)
        {
            if (last.Operation != op || !last.Succeeded)
            {
                Errors.Enqueue($"unsuccessful receipt binding={frame.Scope.Binding} seq={last.Sequence}");
                return stop;
            }
            done = last.Sequence;
            Successes[frame.Scope] = done;
        }
        return done >= count ? stop : stop with { Operation = new(op, done + 1, "probe") };
    }

    public ValueTask<ActionIntent> DecideAsync(ObservationFrame frame,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref Singles);
        return new(Act(frame));
    }

    public ValueTask<ImmutableArray<ActionIntent>> DecideBatchAsync(ImmutableArray<ObservationFrame> frames,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frames.Length == 2) Interlocked.Increment(ref TwoActorCalls);
        return new(frames.Select(Act).ToImmutableArray());
    }

    public ValueTask<ImmutableArray<ActionIntent>> DecideTeamAsync(TeamFrame team,CancellationToken ct)
        => DecideBatchAsync(team.Members,ct);
}
