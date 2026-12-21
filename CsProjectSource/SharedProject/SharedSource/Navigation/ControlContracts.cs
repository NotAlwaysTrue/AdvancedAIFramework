using System.Collections.Immutable;

namespace AdvancedAIFramework.Navigation;

public enum ControlOrder { Keep, Return, Retake }
public enum ControlOwner { Unclaimed, Framework, Vanilla }
public enum CombatSource { Off, Policy, Vanilla }
public enum CombatAction { None, EngageOnce, Engage }
public enum CombatStatus { Disabled, Accepted, Watching, Deferred, Executed, Ended, Rejected, Unsupported, Faulted }
public enum CombatReason
{
    None, Conflict, OccupiedReach, InvalidTarget, Expired, Replaced, Cancelled, Unauthorized, Unsupported,
    MissingInputPhase, Fault, NoWeapon, Occluded, Completed, Unconfirmed, Replay, InvalidPayload, Equipping, Reloading
}
public enum ControlReason { None, Aborted, Arrived, Retaken, Displaced, InvalidRoute }

[Flags]
public enum ControlCapabilities { None = 0, Return = 1, Policy = 2, Vanilla = 4, Walk = 8, Stop = 16, Yield = 32 }

public readonly record struct CharacterRef(EventScope Scope, ushort EntityId, long Revision);
public readonly record struct CombatRequest(long Sequence, CombatAction Action, CharacterRef Target, double ExpiresAt);
public readonly record struct ArrivalCheck(long Generation, long GoalVersion);
public readonly record struct ControlIntent(Intent Movement, long Epoch, ControlOrder Order = ControlOrder.Keep,
    CombatSource Source = CombatSource.Off, CombatRequest? Request = null)
{
    public ArrivalCheck? ReturnCondition { get; init; }

    internal bool ValidFor(long epoch, bool returned, string? resource)
    {
        if (epoch != Epoch || !Enum.IsDefined(Order) || !Enum.IsDefined(Source) ||
            ReturnCondition.HasValue && Order != ControlOrder.Return ||
            Order == ControlOrder.Retake && !returned) return false;
        if (Order == ControlOrder.Return || returned && Order == ControlOrder.Keep)
            return resource == null && Movement == new Intent(Movement.Version, Motion.Stop, default)
                && Source == CombatSource.Off && Request == null;
        return Source == CombatSource.Policy
            ? Request is { Sequence: > 0, Action: CombatAction.Engage or CombatAction.EngageOnce } request
                && double.IsFinite(request.ExpiresAt)
            : Request == null;
    }
}

public readonly record struct ControlResult(long Epoch, ControlOrder Order, ControlReason Reason,
    long Step, long? Plan, NavigationProgress Previous)
{
    public EventScope Scope { get; init; }
    public ControlIntent Command { get; init; }
}
public readonly record struct CombatRequestFeedback(CombatSource Source, long Sequence, CombatStatus Status,
    CombatReason Reason, ushort? TargetId, long LastAttemptStep, long LastExecutedStep, double Deadline);
public readonly record struct ControlSnapshot(Snapshot Movement, long Epoch, ControlOwner Owner, double SimulationTime,
    ControlCapabilities Capabilities, ImmutableArray<CharacterRef> Targets, CombatRequestFeedback Combat,
    ControlResult LastControl)
{
    public bool Returned { get; init; }
    public CombatRequestFeedback LastTerminal { get; init; }
}

// The high-water mark survives cancellation, navigation changes and plan renewal.
internal struct CombatLedger
{
    internal CombatRequest Last { get; private set; }
    internal double Deadline { get; private set; }
    internal bool Active { get; private set; }
    internal long Attempt { get; private set; }
    internal long Executed { get; private set; }
    internal bool Accepts(CombatRequest request) => request.Sequence > Last.Sequence ||
        request.Sequence > 0 && request == Last;
    internal void Submit(CombatRequest request, double expires)
    {
        if (Last == request) { Deadline = Math.Min(Deadline, expires); return; }
        Last = request;
        Deadline = Math.Min(request.ExpiresAt, expires);
        Active = true;
        Attempt = Executed = 0;
    }
    internal bool Begin(long step, double now)
    {
        if (!Active || now >= Deadline || Attempt == step ||
            Attempt != 0 && Last.Action == CombatAction.EngageOnce) return false;
        Attempt = step;
        return true;
    }
    internal void Confirm() => Executed = Attempt;
    internal void End() => Active = false;
}
