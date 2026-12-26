using System.Collections.Immutable;
using System.Collections.Concurrent;
using AdvancedAIFramework.Contracts;

namespace PolicyProbe;

public sealed class Recorder : IBatchCharacterPolicy, ITeamPolicy
{
    public ConcurrentQueue<ObservationFrame> Frames { get; } = new();
    public int BatchCalls;
    public int TeamCalls;
    public bool TestThermal { get; init; }
    public ActionIntent Action { get; init; }

    private ActionIntent Record(ObservationFrame frame)
    {
        Frames.Enqueue(frame);
        if (TestThermal && frame.Contacts.FirstOrDefault(c=>c.Source==Source.Thermal) is { Source:Source.Thermal } heat)
            return new(Movement.Stop,Fire:new(Attack.Once,1,heat.Key,true));
        return Action;
    }
    public ValueTask<ActionIntent> DecideAsync(ObservationFrame observation,CancellationToken token)
        => ValueTask.FromResult(Record(observation));

    public ValueTask<ImmutableArray<ActionIntent>> DecideBatchAsync(ImmutableArray<ObservationFrame> observations,CancellationToken token)
    {
        Interlocked.Increment(ref BatchCalls);
        return ValueTask.FromResult(observations.Select(Record).ToImmutableArray());
    }

    public ValueTask<ImmutableArray<ActionIntent>> DecideTeamAsync(TeamFrame team,CancellationToken token)
    {
        Interlocked.Increment(ref TeamCalls);
        return ValueTask.FromResult(team.Members.Select(Record).ToImmutableArray());
    }
}
