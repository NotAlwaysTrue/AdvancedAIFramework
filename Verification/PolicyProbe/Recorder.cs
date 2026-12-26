using System.Collections.Immutable;
using System.Collections.Concurrent;
using AdvancedAIFramework.Contracts;

namespace PolicyProbe;

public sealed class Recorder : IBatchCharacterPolicy, ITeamPolicy
{
    public ConcurrentQueue<ObservationFrame> Frames { get; } = new();
    public int BatchCalls;
    public int TeamCalls;
    public bool ScanEvents { get; init; }
    public bool FullReadings { get; set; }
    public long FullSamples;
    public long EventsSeen,MonitorEvents;
    public bool TestThermal { get; init; }
    public ActionIntent Action { get; init; }

    private ActionIntent Record(ObservationFrame frame)
    {
        if (FullReadings) Interlocked.Add(ref FullSamples,frame.Readings.Length);
        if (ScanEvents)
        {
            long last=0;
            int events=0,monitor=0;
            foreach (var e in frame.Delta)
            {
                if (events>0 && last+1!=e.Sequence) throw new InvalidOperationException("Event order");
                last=e.Sequence;
                events++;
                if (e.Reading is { Source:Source.Monitor }) monitor++;
            }
            Interlocked.Add(ref EventsSeen,events);
            Interlocked.Add(ref MonitorEvents,monitor);
        }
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
