namespace AdvancedAIFramework.API;

public interface IAgent<TObservation, TAction>
{
    void OnAttached(AgentContext context);
    bool IsValid { get; }
    TObservation Observe();
    void ApplyAction(TAction action);
    void OnDetached(AgentStopReason reason);
}

public interface ISimulationAgent
{
    void OnSimulationStep(float deltaTime);
    void OnActionInvalidated();
}

public interface IEpisodeAgent
{
    void OnEpisodeStarted();
    void OnEpisodeEnded();
    void OnEpisodeReset();
}

public enum ObservationStatus { Ready, Skip, Cancelled, Failed }
public readonly record struct ObservationResult<T>(ObservationStatus Status, T Observation)
{
    public string? Reason { get; init; }
}

public interface IObservationEnricher<T>
{
    // Called on the simulation thread. Submit same-frame queries before yielding.
    ValueTask<ObservationResult<T>> EnrichAsync(T snapshot, CancellationToken cancellationToken);
}

public interface IPolicy<TObservation, TAction>
{
    ValueTask<TAction> DecideAsync(TObservation observation, CancellationToken cancellationToken);
}

public interface IBatchPolicy<TObservation, TAction> : IPolicy<TObservation, TAction>
{
    ValueTask<IReadOnlyList<TAction>> DecideBatchAsync(
        IReadOnlyList<TObservation> observations, CancellationToken cancellationToken);
}

public enum AgentStopReason { Released, InvalidTarget, Faulted, RoundEnded, ContentReloaded, Unloaded, AuthorityLost }
public enum AgentState { Attaching, Running, Paused, Stopped }
public enum BindError
{
    None, NoRound, NoAuthority, InvalidArgument, TargetOccupied, InvalidTarget, AttachFailed,
    WrongThread, AgentOccupied, GroupFull, GroupStopped, QueryBudgetExceeded, RestrictedPolicyRequired
}

public sealed record AgentOptions
{
    public double DecisionFrequency { get; init; } = 10;
    public TimeSpan? ActionLifetime { get; init; }
    public TimeSpan ObservationTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan InferenceTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
    public int FailureThreshold { get; init; } = 3;
    internal double Period => 1 / DecisionFrequency;
    internal double Lifetime => ActionLifetime?.TotalSeconds ?? 3 * Period;
    internal bool Valid => double.IsFinite(DecisionFrequency) && DecisionFrequency > 0 &&
        double.IsFinite(Period * 3) && Lifetime > 0 && FailureThreshold > 0 &&
        ObservationTimeout.TotalMilliseconds is >= 1 and <= int.MaxValue &&
        InferenceTimeout.TotalMilliseconds is >= 1 and <= int.MaxValue;
}

public sealed record RuntimeOptions
{
    public int QueueCapacity { get; init; } = 256;
    public int MaxConcurrency { get; init; } = Math.Max(1, Environment.ProcessorCount / 2);
    public int MaxBatchSize { get; init; } = 32;
    /// <summary>Additional independent batches to admit for asynchronous handoff.
    /// Zero preserves tick-based admission. Inference timeout includes the handoff wait.</summary>
    public int InferencePrefetch { get; init; }
    /// <summary>On Windows, lower a normal worker to BelowNormal only while
    /// entering a policy. The original priority is restored before awaiting it.</summary>
    public bool LowerInferencePriority { get; init; }
}

public sealed class AgentContext
{
    internal AgentContext(long id, string owner, long round)
        => (Id, OwnerId, RoundId) = (id, owner, round);
    public long Id { get; }
    public string OwnerId { get; }
    public long RoundId { get; }
    public long DecisionId { get; internal set; }
    public long EpisodeId { get; internal set; }
    public bool InEpisode { get; internal set; }
    public double SimulationTime { get; internal set; }
    public long SimulationStep { get; internal set; }
    public long? GroupId { get; internal init; }
    /// <summary>The committed group decision, or null when no group action is active.</summary>
    public long? ActivePlanId { get; internal set; }
}

public readonly record struct AgentMetrics(long Applied, long Skipped, long Expired, long Failures,
    int ConsecutiveFailures, long Timeouts, double LastObservationMs, double LastInferenceMs,
    double LastEndToEndMs, string? LastError);

public readonly record struct RuntimeMetrics(long RoundId, double SimulationTime, int Agents,
    int Waiting, int Running, long Batches, long QueueFull, long Errors, long Timeouts);

public interface IAgentHandle : IDisposable
{
    AgentContext Context { get; }
    long Id { get; }
    AgentState State { get; }
    AgentStopReason? StopReason { get; }
    AgentMetrics Metrics { get; }
    bool Pause();
    bool Resume();
    bool StartEpisode();
    bool ResetEpisode();
    bool EndEpisode();
}
