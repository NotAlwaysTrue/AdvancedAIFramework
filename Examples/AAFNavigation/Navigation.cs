using System.Collections.Immutable;
using AdvancedAIFramework.API;
using Barotrauma.Plugins;
using PathFindingRework;

namespace AAFNavigation;

public readonly record struct NavigationObservation<T>(T Snapshot, ImmutableArray<NavQueryRequest> Requests,
    ImmutableArray<NavQueryResult> Results = default);

/// <summary>Owns one PFR lease per live binding. PFR shares the underlying worker pool and snapshot.</summary>
public abstract class NavigationAgent<T, A> : IAgent<NavigationObservation<T>, A>,
    IObservationEnricher<NavigationObservation<T>>
{
    private NavQuerySession? session;
    private long round;
    public AgentContext Context { get; private set; } = null!;
    public abstract bool IsValid { get; }
    public abstract NavigationObservation<T> Observe();
    public abstract void ApplyAction(A action);
    protected virtual void Detached(AgentStopReason reason) { }

    public void OnAttached(AgentContext context)
    {
        if (session != null) throw new InvalidOperationException("Already attached.");
        Context = context;
        session = NavMeshQuery.OpenSession();
        round = NavMeshQuery.CurrentRoundId;
    }

    public void OnDetached(AgentStopReason reason)
    {
        try { Detached(reason); }
        finally { session?.Dispose(); session = null; }
    }

    public static ObservationStatus Map(NavQueryStatus status) => status switch
    {
        NavQueryStatus.Success or NavQueryStatus.NoProjection or NavQueryStatus.Unreachable => ObservationStatus.Ready,
        NavQueryStatus.NotReady or NavQueryStatus.QueueFull or NavQueryStatus.BudgetExceeded => ObservationStatus.Skip,
        NavQueryStatus.Cancelled or NavQueryStatus.RoundEnded => ObservationStatus.Cancelled,
        _ => ObservationStatus.Failed
    };

    public async ValueTask<ObservationResult<NavigationObservation<T>>> EnrichAsync(
        NavigationObservation<T> value, CancellationToken token)
    {
        long expected = round, frame = NavMeshQuery.CurrentFrame;
        if (session == null || expected != NavMeshQuery.CurrentRoundId || token.IsCancellationRequested)
            return new(ObservationStatus.Cancelled, default);
        if (value.Requests.IsDefaultOrEmpty) return new(ObservationStatus.Failed, default);
        var results = await NavMeshQuery.QueryBatchAsync(value.Requests,
            new NavQueryOptions(NavQueryMode.LowLatency), token).ConfigureAwait(false);
        if (results.Length != value.Requests.Length) return new(ObservationStatus.Failed, default);
        var status = ObservationStatus.Ready;
        foreach (var result in results)
        {
            var mapped = Map(result.Status);
            if (token.IsCancellationRequested || result.RoundId != expected || mapped == ObservationStatus.Cancelled)
                return new(ObservationStatus.Cancelled, default);
            if (mapped == ObservationStatus.Failed) return new(ObservationStatus.Failed, default);
            if (mapped == ObservationStatus.Skip) { status = mapped; continue; }
            if (result.SubmitFrame != frame || result.SnapshotFrame != frame)
                return new(ObservationStatus.Cancelled, default);
        }
        return new(status, status == ObservationStatus.Ready ? value with { Results = [.. results] } : default);
    }
}

// The optional bridge is delivered as a separate dependency. No session starts at plugin load.
public sealed class Plugin : IBarotraumaPlugin
{
    public void Init() { }
    public void OnContentLoaded() { }
    public void Dispose() { }
}