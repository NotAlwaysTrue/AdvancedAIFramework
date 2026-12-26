using System.Collections.Immutable;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public enum ControlOrder { Keep, Return, Retake }
public enum ControlOwner { Unclaimed, Framework, Vanilla }
public enum CombatSource { Off, Policy, Vanilla }
public enum CombatAction { None, EngageOnce, Engage, TacticalReload, Resupply }
public enum CombatStatus { Disabled, Accepted, Watching, Deferred, Executed, Ended, Rejected, Unsupported, Faulted }
public enum CombatReason
{
    None, Conflict, OccupiedReach, InvalidTarget, Expired, Replaced, Cancelled, Unauthorized, Unsupported,
    MissingInputPhase, Fault, NoWeapon, Occluded, Completed, Unconfirmed, Replay, InvalidPayload, Equipping, Reloading,
    AlreadyLoaded, NoSupply, NoSpace, SeekingSupply, Resupplying, Unreachable,
    SensorLost, MuzzleBlocked, InsufficientPenetration, UnknownBallistics, OutOfRange
}
public enum ControlReason { None, Aborted, Arrived, Retaken, Displaced, InvalidRoute }

[Flags]
public enum ControlCapabilities { None = 0, Return = 1, Policy = 2, Vanilla = 4, Walk = 8, Stop = 16, Yield = 32, LadderFire = 64 }

public readonly record struct CharacterRef(EventScope Scope, ushort EntityId, long Revision);
[Flags]
public enum SensorKind { None = 0, Visual = 1, Thermal = 2 }
public enum AimMode { Character, Direction, Position }
public readonly record struct CombatContact(CharacterRef Target, SensorKind Sources, Vector2 WorldPosition, long Step);
/// <summary>Live loose rounds and the magazine condition (0–100), if observed.</summary>
public readonly record struct AmmoState(int LoadedRounds, float? MagazinePercent);
public readonly record struct FirearmState(ushort WeaponId, AmmoState Ammo, int Spares);
public readonly record struct CombatRequest(long Sequence, CombatAction Action, CharacterRef Target, double ExpiresAt)
{
    internal Contracts.ContactKey? Authorization { get; init; }
    public ushort? WeaponId { get; init; }
    public ushort? SupplyId { get; init; }
    public int Amount { get; init; } = 1;
    public AimMode Aim { get; init; }
    public Vector2 AimVector { get; init; }
    public float Distance { get; init; }
    public SensorKind AllowedSensors { get; init; } = SensorKind.Visual;
    public bool AllowPenetration { get; init; }

    public static CombatRequest FireDirection(long sequence, CombatAction action, Vector2 direction,
        float distance, double expiresAt)
    {
        // Scale before normalizing to avoid overflow and underflow for finite vectors.
        float scale = Math.Max(Math.Abs(direction.X), Math.Abs(direction.Y));
        if (scale > 0 && float.IsFinite(scale)) direction = Vector2.Normalize(direction / scale);
        return new(sequence, action, default, expiresAt)
            { Aim = AimMode.Direction, AimVector = direction, Distance = distance, AllowedSensors = SensorKind.None };
    }

    public static CombatRequest FireAtPosition(long sequence, CombatAction action, Vector2 worldPosition,
        double expiresAt) => new(sequence, action, default, expiresAt)
            { Aim = AimMode.Position, AimVector = worldPosition, AllowedSensors = SensorKind.None };

    public static CombatRequest TacticalReload(long sequence, double expiresAt, ushort? weaponId = null) =>
        new(sequence, CombatAction.TacticalReload, default, expiresAt) { WeaponId = weaponId };

    public static CombatRequest Resupply(long sequence, double expiresAt, int amount = 1,
        ushort? weaponId = null, ushort? supplyId = null) =>
        new(sequence, CombatAction.Resupply, default, expiresAt)
            { WeaponId = weaponId, SupplyId = supplyId, Amount = amount };

    internal bool Attacking => Action is CombatAction.Engage or CombatAction.EngageOnce;
    internal bool NeedsEnemy => Attacking && Aim == AimMode.Character;
    internal bool Directed => Aim is AimMode.Direction or AimMode.Position;
    internal bool Extended => Directed || AllowPenetration || AllowedSensors != SensorKind.Visual;
    internal Vector2 Delta(Vector2 origin) => Aim == AimMode.Direction ? AimVector * Distance : AimVector - origin;

    internal bool ValidAim()
    {
        if (Aim == AimMode.Character)
            return Target != default && AimVector == default && Distance == 0 && AllowedSensors != SensorKind.None &&
                (AllowedSensors & ~(SensorKind.Visual | SensorKind.Thermal)) == 0;
        if (Target != default || AllowedSensors != SensorKind.None || AllowPenetration) return false;
        return Aim switch
        {
            AimMode.Direction => Math.Abs(AimVector.LengthSquared() - 1) < 1e-5f &&
                Distance is > 0 and <= CharacterAgent.GunRange,
            AimMode.Position => Distance == 0 && float.IsFinite(AimVector.X) && float.IsFinite(AimVector.Y),
            _ => false
        };
    }
}
public readonly record struct ArrivalCheck(long Generation, long GoalVersion);
public readonly record struct ControlIntent(Intent Movement, long Epoch, ControlOrder Order = ControlOrder.Keep,
    CombatSource Source = CombatSource.Off, CombatRequest? Request = null)
{
    internal AdvancedAIFramework.Contracts.Inspect? Inspect { get; init; }
    public CustomActionRequest? Custom { get; init; }
    public ArrivalCheck? ReturnCondition { get; init; }

    internal bool ValidFor(long epoch, bool returned, string? resource)
    {
        if (epoch != Epoch || !Enum.IsDefined(Order) || !Enum.IsDefined(Source) ||
            ReturnCondition.HasValue && Order != ControlOrder.Return ||
            Order == ControlOrder.Retake && !returned) return false;
        if (Custom is { } custom)
            return Order == ControlOrder.Keep && !returned && resource == null &&
                Movement == new Intent(Movement.Version,Motion.Stop,default) && Source == CombatSource.Off &&
                Request == null && custom.Valid(double.NegativeInfinity);
        if (Order == ControlOrder.Return || returned && Order == ControlOrder.Keep)
            return resource == null && Movement == new Intent(Movement.Version, Motion.Stop, default)
                && Source == CombatSource.Off && Request == null;
        if (Source != CombatSource.Policy) return Request == null;
        if (Request is not { Sequence: > 0 } request || !double.IsFinite(request.ExpiresAt)) return false;
        if (request.Attacking) return request.WeaponId == null && request.SupplyId == null &&
            request.Amount == 1 && request.ValidAim();
        if (request.Target != default || request.Aim != AimMode.Character || request.AimVector != default ||
            request.Distance != 0 || request.Extended) return false;
        return request.Action switch
        {
            CombatAction.TacticalReload => request.SupplyId == null && request.Amount == 1,
            CombatAction.Resupply => request.Amount > 0 && resource == null &&
                Movement == new Intent(Movement.Version, Motion.Stop, default),
            _ => false
        };
    }
}

public readonly record struct ControlResult(long Epoch, ControlOrder Order, ControlReason Reason,
    long Step, long? Plan, NavigationProgress Previous)
{
    public EventScope Scope { get; init; }
    public ControlIntent Command { get; init; }
}
public readonly record struct CombatRequestFeedback(CombatSource Source, long Sequence, CombatStatus Status,
    CombatReason Reason, ushort? TargetId, long LastAttemptStep, long LastExecutedStep, double Deadline)
{
    public ushort? WeaponId { get; init; }
    public int Transferred { get; init; }
    public SensorKind Sensor { get; init; }
}
public readonly record struct ControlSnapshot(Snapshot Movement, long Epoch, ControlOwner Owner, double SimulationTime,
    ControlCapabilities Capabilities, ImmutableArray<CharacterRef> Targets, CombatRequestFeedback Combat,
    ControlResult LastControl)
{
    internal AdvancedAIFramework.Perception.Delivery? Delivery { get; init; }
    internal (long Sequence, double ExpiresAt) LastRequest { get; init; }
    internal CustomActionRequest? PendingOperation { get; init; }
    private readonly ImmutableArray<CustomActionRef> customActions;
    public ImmutableArray<CustomActionRef> CustomActions
    {
        get => customActions.IsDefault ? [] : customActions;
        init => customActions = value;
    }
    public CustomDataSnapshot CustomData { get; init; }
    public CustomActionFeedback? Custom { get; init; }
    public CustomActionFeedback? LastCustomTerminal { get; init; }
    public bool Returned { get; init; }
    public InputDecision Input { get; init; }
    public CombatRequestFeedback LastTerminal { get; init; }
    public ImmutableArray<FirearmState> Firearms { get; init; } = [];
    public ImmutableArray<CombatContact> Contacts { get; init; } = [];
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
    internal void Submit(CombatRequest request, double expires, double now)
    {
        if (Last == request)
        {
            // A trip can span several consecutive movement authorizations.
            // Neither a gap in authority nor a repeated order can restart it.
            bool continuingTrip = Active && request.Action == CombatAction.Resupply && now < Deadline;
            Deadline = Math.Min(continuingTrip ? request.ExpiresAt : Deadline, expires);
            return;
        }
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
