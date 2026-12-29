using System.Collections.Concurrent;
using System.Collections.Immutable;
using AdvancedAIFramework.Contracts;

namespace PolicyProbe;

// Shared across two actors. Each actor numbers requests only within its own binding.
public sealed class BatchPolicy(int count) : IBatchCharacterPolicy, ITeamPolicy
{
    public readonly ConcurrentDictionary<ObserverScope,long> Successes = new();
    public readonly ConcurrentQueue<string> Errors = new();
    public int BatchCalls, TeamCalls, Singles, SingleMemberBatches;

    private ActionIntent Act(ObservationFrame frame)
    {
        var stop = new ActionIntent(Movement.Stop);
        // The host seeds just the two original scopes before the first decision.
        if (!Successes.ContainsKey(frame.Scope))
        {
            Errors.Enqueue($"unexpected observer {frame.Scope}");
            return stop;
        }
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
        Interlocked.Increment(ref BatchCalls);
        if (frames.Length == 1) Interlocked.Increment(ref SingleMemberBatches);
        return Decide(frames);
    }

    public ValueTask<ImmutableArray<ActionIntent>> DecideTeamAsync(TeamFrame team,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref TeamCalls);
        return Decide(team.Members);
    }

    private ValueTask<ImmutableArray<ActionIntent>> Decide(ImmutableArray<ObservationFrame> frames)
    {
        if (frames.Length != 2 || frames[0].Scope == frames[1].Scope)
            Errors.Enqueue($"expected two distinct observers, got {string.Join(", ",frames.Select(f=>f.Scope))}");
        return new(frames.Select(Act).ToImmutableArray());
    }
}
