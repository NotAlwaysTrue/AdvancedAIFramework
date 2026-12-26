using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace AdvancedAIFramework.API;

public enum GroupMode { Centralized }
public enum MissingMemberPolicy { RequireAll, Independent }

public sealed record GroupOptions
{
    public GroupMode Mode { get; init; } = GroupMode.Centralized;
    public MissingMemberPolicy MissingMemberPolicy { get; init; } = MissingMemberPolicy.RequireAll;
    public double DecisionFrequency { get; init; } = 10;
    public TimeSpan? ActionLifetime { get; init; }
    public TimeSpan CollectionTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan InferenceTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
    public int FailureThreshold { get; init; } = 3;
    public int MaxMembers { get; init; } = 128;
    public int MaxQueriesPerDecision { get; init; } = 256;

    internal AgentOptions Timing => new()
    {
        DecisionFrequency = DecisionFrequency, ActionLifetime = ActionLifetime,
        ObservationTimeout = CollectionTimeout, InferenceTimeout = InferenceTimeout,
        FailureThreshold = FailureThreshold
    };

    internal bool Valid => Mode == GroupMode.Centralized && Enum.IsDefined(MissingMemberPolicy)
        && MaxMembers > 0 && MaxQueriesPerDecision >= 0 && Timing.Valid;
}

/// <summary>Mutable simulation-thread state. Only the value snapshot travels to the policy.</summary>
public sealed class GroupContext
{
    internal GroupContext(long id, string owner, long round) => (Id, OwnerId, RoundId) = (id, owner, round);
    public long Id { get; }
    public string OwnerId { get; }
    public long RoundId { get; }
    public long RosterVersion { get; internal set; }
    public long GroupDecisionId { get; internal set; }
    public long SimulationStep { get; internal set; }
    public double SimulationTime { get; internal set; }
    public long? ActivePlanId { get; internal set; }
}

public readonly record struct GroupMemberKey(long BindingId, long EpisodeId);

public readonly record struct GroupFrame(long RoundId, long GroupId, long GroupDecisionId, long RosterVersion,
    long SimulationStep, double SimulationTime, long ResourceVersion, double ExpiresAt);

public readonly record struct GroupMember<TObservation>(GroupMemberKey Key, long DecisionId, TObservation Observation);

/// <summary>Global and member payloads must be self-contained, immutable values supplied by the caller.</summary>
public sealed record GroupSnapshot<TGlobal, TObservation>(GroupFrame Frame, TGlobal Global,
    ImmutableArray<GroupMember<TObservation>> Members)
{
    internal Perception.FrozenOrders? Orders { get; init; }
}

/// <summary>Resource keys are ordinal and exclusive within a plan. The master checks live ownership.</summary>
public readonly record struct GroupAction<TAction>(GroupMemberKey Key, TAction Action, string? ExclusiveResource = null)
{
    public ImmutableArray<GroupMemberKey> DependsOn { get; init; } = [];
    public string? SharedResource { get; init; }
}

public interface ILocalGroupRecovery
{
    void OnActionsRevoked(long decisionId, ImmutableArray<GroupMemberKey> affected, GroupInvalidation reason);
}

public sealed record GroupPlan<TAction>(GroupFrame Frame, ImmutableArray<GroupAction<TAction>> Actions)
{
    /// <summary>The policy can shorten the lifetime measured from capture, never extend it.</summary>
    public double ExpiresAt { get; init; } = Frame.ExpiresAt;
}

public enum GroupInvalidation { RosterChanged, Paused, Reset, Expired, ResourcesChanged, ExecutionFailed, Stopped }

/// <summary>Optional member check before publication and each subsequent step. Must be free of side effects.</summary>
public interface IGroupActionValidator<TAction>
{
    bool CanExecute(GroupAction<TAction> action);
}

/// <summary>All callbacks run on the simulation thread. Validation must be free of side effects.</summary>
public interface IGroupAgent<TGlobal, TObservation, TAction>
{
    void OnAttached(GroupContext context);
    bool IsValid { get; }
    long ResourceVersion { get; }
    TGlobal Observe();
    bool ValidatePlan(GroupSnapshot<TGlobal, TObservation> snapshot, GroupPlan<TAction> plan);
    /// <summary>Replace the previous reservations atomically before any member receives an action.</summary>
    void OnPlanCommitted(GroupPlan<TAction> plan);
    void OnPlanInvalidated(long decisionId, GroupInvalidation reason);
    void OnDetached(AgentStopReason reason);
}

public interface IGroupObservationEnricher<TGlobal, TObservation>
{
    /// <summary>
    /// Submit up to queryBudget queries before yielding. Input contains the base observations from
    /// this step. Return an enriched global value. The framework separately joins member enrichers.
    /// </summary>
    ValueTask<ObservationResult<TGlobal>> EnrichAsync(GroupSnapshot<TGlobal, TObservation> snapshot,
        int queryBudget, CancellationToken cancellationToken);
}

public interface IGroupPolicy<TGlobal, TObservation, TAction>
{
    ValueTask<GroupPlan<TAction>> DecideGroupAsync(GroupSnapshot<TGlobal, TObservation> snapshot,
        CancellationToken cancellationToken);
}

public interface IAgentGroupHandle : IDisposable
{
    GroupContext Context { get; }
    long Id { get; }
    AgentState State { get; }
    AgentStopReason? StopReason { get; }
    GroupMetrics Metrics { get; }
    IReadOnlyList<IAgentHandle> Members { get; }
    bool Remove(long bindingId);
    bool Pause();
    bool Resume();
    bool Reset();
}

public interface IAgentGroupHandle<TObservation, TAction> : IAgentGroupHandle
{
    /// <summary>Each optional member enricher reserves one query from the group's per-decision budget.</summary>
    bool TryBind(object target, IAgent<TObservation, TAction> agent,
        [NotNullWhen(true)] out IAgentHandle? handle, out BindError error,
        IObservationEnricher<TObservation>? enricher = null);
}

public readonly record struct GroupMetrics
{
    public long Captured { get; init; }
    public long Enqueued { get; init; }
    public long Committed { get; init; }
    public long Rejected { get; init; }
    public long Cancelled { get; init; }
    public long Skipped { get; init; }
    public long Expired { get; init; }
    public long QueueFull { get; init; }
    public long ResourceConflicts { get; init; }
    public long Timeouts { get; init; }
    public long Failures { get; init; }
    public int ConsecutiveFailures { get; init; }
    public int ExpectedMembers { get; init; }
    public int ReadyMembers { get; init; }
    public long CaptureStep { get; init; }
    public long RosterVersion { get; init; }
    public double LastCollectionMs { get; init; }
    public double LastQueueMs { get; init; }
    public double LastInferenceMs { get; init; }
    public double LastEndToEndMs { get; init; }
    public double LastObservationAgeMs { get; init; }
    public string? LastReason { get; init; }
}
