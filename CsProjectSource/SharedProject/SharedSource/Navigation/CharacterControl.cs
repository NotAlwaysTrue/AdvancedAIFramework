using AdvancedAIFramework.API;
using AdvancedAIFramework.Runtime;
using Barotrauma;
using Microsoft.Xna.Framework;
using System.Collections.Immutable;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    internal static bool ControlAvailable;
    private static long nextEpoch;
    private long epoch, revision;
    private bool returned, transitioned;
    private ControlOwner owner;
    private ControlResult lastControl;
    private GroupAction<ControlIntent>? pending;
    private Intent movement;
    private double deadline;
    private long? stagedPlan;
    private readonly Dictionary<ushort, (Character Entity, CharacterRef Token)> characters = [];
    private readonly HashSet<CharacterRef> issued = [];
    private ImmutableArray<CharacterRef> visibleTargets = [];
    private ImmutableArray<CombatContact> contacts = [], observedContacts = [];
    public EventHistory<ControlResult> ControlEvents { get; } = new();
    public EventHistory<CombatRequestFeedback> RequestEvents { get; } = new();

    private void ResetControl()
    {
        ResetCustom();
        epoch = Interlocked.Increment(ref nextEpoch);
        returned = transitioned = false;
        owner = ControlOwner.Unclaimed;
        lastControl = default;
        LastInput = default;
        pending = null;
        characters.Clear();
        issued.Clear();
        visibleTargets = [];
        contacts = observedContacts = [];
        ledger = default;
        selectedWeapon = null;
        activeSensor = SensorKind.None;
        ResetSupplies();
        source = CombatSource.Off;
        requestFeedback = lastTerminal = default;
        ControlEvents.Reset(scope);
        RequestEvents.Reset(scope);
    }

    void IEpisodeAgent.OnEpisodeStarted() => RefreshScope();
    void IEpisodeAgent.OnEpisodeReset() => RefreshScope();
    void IEpisodeAgent.OnEpisodeEnded()
    {
        if (Restricted && scope.Episode != context.EpisodeId) RefreshScope();
        else ResetControl();
    }

    private void RequireBinding()
    {
        AgentRuntime.Registry.CheckThread();
        if (!AgentRuntime.IsRunning || context == null || Active.GetValueOrDefault(controller) != this || !Owns)
            throw new InvalidOperationException("Requires a live character binding.");
        RefreshScope();
    }

    private static bool Current(Character value) => !value.Removed && !value.IsDead &&
        ReferenceEquals(Entity.FindEntityByID(value.ID), value);

    public CharacterRef TrackCharacter(Character value)
    {
        RequireBinding();
        if (value == actor || !Current(value)) throw new ArgumentException("Invalid character.", nameof(value));
        if (characters.TryGetValue(value.ID, out var old) && ReferenceEquals(old.Entity, value)) return old.Token;
        var token = new CharacterRef(scope, value.ID, ++revision);
        characters[value.ID] = (value, token);
        issued.Add(token);
        return token;
    }

    public bool UntrackCharacter(CharacterRef value)
    {
        RequireBinding();
        if (!characters.TryGetValue(value.EntityId, out var entry) || entry.Token != value) return false;
        characters.Remove(value.EntityId);
        if (Restricted) RetireContact(entry.Entity, value);
        return true;
    }

    private Character? Resolve(CharacterRef value) =>
        characters.TryGetValue(value.EntityId, out var entry) && entry.Token == value && Current(entry.Entity)
            ? entry.Entity : null;

    private void RefreshTargets()
    {
        ImmutableArray<CharacterRef>.Builder? changed = null;
        ImmutableArray<CombatContact>.Builder? detected = null;
        int i = 0;
        foreach (var (id, entry) in characters)
        {
            if (!Current(entry.Entity)) { characters.Remove(id); continue; }
            bool visible = VisibleNow(entry.Entity);
            var sensors = Detect(entry.Entity, AllowedSensors, visible, collectAll: true);
            if (sensors != SensorKind.None)
                (detected ??= ImmutableArray.CreateBuilder<CombatContact>(characters.Count)).Add(
                    new(entry.Token, sensors, entry.Entity.WorldPosition, context.SimulationStep));
            if (!visible) continue;
            if (changed == null && (i >= visibleTargets.Length || visibleTargets[i] != entry.Token))
            {
                changed = ImmutableArray.CreateBuilder<CharacterRef>();
                changed.AddRange(visibleTargets.AsSpan(0, i));
            }
            changed?.Add(entry.Token);
            i++;
        }
        contacts = detected == null ? [] : detected.Count == detected.Capacity
            ? detected.MoveToImmutable() : detected.ToImmutable();
        if (changed != null) visibleTargets = changed.ToImmutable();
        else if (i != visibleTargets.Length) visibleTargets = visibleTargets[..i];
    }

    public ControlSnapshot Observe()
    {
        if (capturing) throw new InvalidOperationException("Recursive observation.");
        var snapshot = ObserveBase();
        return allowedActions.IsEmpty ? snapshot : snapshot with
        {
            CustomActions = Directory(CustomActions.Registry.View),
            Custom = customFeedback, LastCustomTerminal = lastCustom
        };
    }

    private ControlSnapshot ObserveBase()
    {
        RequireBinding();
        bool capture = observedDecision != context.DecisionId;
        var snapshot = ObserveMovement();
        RefreshTargets();
        if (!Restricted && capture) observedContacts = contacts;
        var caps = ControlCapabilities.Return;
        if (controller is HumanAIController)
        {
            caps |= ControlCapabilities.Walk | ControlCapabilities.Stop;
            if (EnablePolicyCombat && !policyFault)
                caps |= ControlCapabilities.Policy | (EnableLadderFire ? ControlCapabilities.LadderFire : 0);
            if (enableCombat && !vanillaFault)
                caps |= ControlCapabilities.Vanilla | (YieldToVanillaCombat ? ControlCapabilities.Yield : 0);
        }
        return new(snapshot, epoch, owner, context.SimulationTime, caps, visibleTargets, requestFeedback, lastControl)
            { Input = LastInput, LastTerminal = lastTerminal, Returned = returned, Contacts = contacts,
              Firearms = caps.HasFlag(ControlCapabilities.Policy) ? ObserveFirearms() : [] };
    }

    private bool ArrivalMatches(ArrivalCheck check) =>
        generation != 0 && check.Generation == generation && check.GoalVersion == Progress.GoalVersion &&
        Progress.Arrived && Navigating(task.Motion) && StationValid && AtStation();

    public bool CanExecute(GroupAction<ControlIntent> assignment)
    {
        var command = assignment.Action;
        if (!command.ValidFor(epoch, returned, assignment.ExclusiveResource) ||
            !ValidMovement(command.Movement, assignment.ExclusiveResource) ||
            context.GroupId.HasValue && assignment.Key != new GroupMemberKey(context.Id, context.EpisodeId)) return false;
        if ((command.Order == ControlOrder.Return || returned && command.Order == ControlOrder.Keep) &&
            assignment.SharedResource != null) return false;
        if (command.Order == ControlOrder.Return && !returned &&
            (!Able || owner != ControlOwner.Framework && yieldedEnemy == null ||
             command.ReturnCondition is { } check && !ArrivalMatches(check))) return false;
        if (command.Order == ControlOrder.Retake && (!Able || !CanJoin(command.Movement))) return false;
        if (command.Custom is { } custom)
            return assignment.SharedResource == null && CanRequest(custom);
        if (command.Request is not { } request) return true;
        if (!ledger.Accepts(request)) return false;
        if (request.Action == CombatAction.Resupply && assignment.SharedResource != null) return false;
        if (!request.NeedsEnemy) return request.SupplyId is not { } id || LiveItem(id);
        if (!issued.Contains(request.Target)) return false;
        if (Restricted) return StillDetected(request);
        if (request == ledger.Last) return true;
        foreach (var contact in observedContacts)
            if (contact.Target == request.Target && (contact.Sources & request.AllowedSensors) != 0) return true;
        return false;
    }

    private bool CanJoin(Intent move)
    {
        if (move.Motion is not (Motion.FollowRoute or Motion.FollowPath)) return true;
        var first = preset[0];
        if (!first.Point.Valid || !CanApproach(first)) return false;
        var delta = first.Point.Delta(actor);
        if (!actor.AnimController.InWater && Math.Abs(delta.Y) > 64 && first.Node.Interaction == null)
            return false;
        return Submarine.CheckVisibility(actor.SimPosition,
            actor.SimPosition + FarseerPhysics.ConvertUnits.ToSimUnits(delta)) == null;
    }

    bool IStagedAction<ControlIntent>.StillAuthorized(GroupAction<ControlIntent> action) =>
        pending == action && stagedPlan == context.ActivePlanId &&
        ValidMovement(action.Action.Movement, action.ExclusiveResource) &&
        (action.Action.Custom is not { } custom || CustomAuthorized(custom));

    bool IStagedAction<ControlIntent>.Stage(GroupAction<ControlIntent> action, double expires) => Stage(action, expires);

    private bool Stage(GroupAction<ControlIntent> assignment, double expires)
    {
        if (!double.IsFinite(expires) || context.SimulationTime >= expires || !CanExecute(assignment))
        {
            if (assignment.Action.Order == ControlOrder.Retake && returned && !preset.IsDefaultOrEmpty &&
                !CanJoin(assignment.Action.Movement))
                ControlEvents.Add(new(epoch, ControlOrder.Retake, ControlReason.InvalidRoute,
                    context.SimulationStep, context.ActivePlanId, Progress));
            if (assignment.Action.Custom is { } rejected)
                Trace?.Invoke($"custom rejected binding={context.Id} step={context.SimulationStep} " +
                    $"registration={rejected.Action.RegistrationId} sequence={rejected.Sequence}");
            else if (assignment.Action.Request is { } invalid)
                RequestEvents.Add(new(CombatSource.Policy, invalid.Sequence, CombatStatus.Rejected,
                    !ledger.Accepts(invalid) ? CombatReason.Replay : CombatReason.InvalidPayload,
                    null, 0, 0, expires));
            return false;
        }
        var move = assignment.Action.Movement;
        if (move.Direction.LengthSquared() > 1) move = move with { Direction = Vector2.Normalize(move.Direction) };
        if (assignment.Action.Inspect is { } inspect && !returned && Able && inspect.Sequence > lastSequence)
        {
            ViewedPort = null;
            if (inspect.MapIndex == null)
                move = move with { Interaction=Interaction.Release, Sequence=inspect.Sequence };
            else if (instruments.TryGetValue(inspect.MapIndex.Value,out var device) &&
                !device.Removed && device.ParentInventory == null && actor.CanInteractWith(device,false) &&
                device.IsInteractable(actor) && ReferenceEquals(Entity.FindEntityByID(device.ID),device))
            {
                TrackItem(device);
                ViewedPort = inspect.Port;
                if (device != actor.SelectedItem && device != actor.SelectedSecondaryItem)
                    move = move with { Interaction=Interaction.Select, Target=device.ID, Sequence=inspect.Sequence };
                else lastSequence = inspect.Sequence;
            }
        }
        movement = Canonical(move);
        pending = assignment;
        stagedPlan = context.ActivePlanId;
        transitioned = false;
        deadline = expires;
        return true;
    }

    public void ApplyAction(ControlIntent action)
    {
        RequireBinding();
        if (context.GroupId.HasValue) throw new InvalidOperationException("Submit through the group plan.");
        if (capturing || validatingCustom || executing?.Calling == true)
            throw new InvalidOperationException("Cannot submit from a custom callback.");
        if (action.Custom.HasValue) throw new InvalidOperationException("Custom actions require a policy decision.");
        Stage(new(new(context.Id, context.EpisodeId), action), double.MaxValue);
    }

    private bool Staged => pending != null && stagedPlan == context.ActivePlanId &&
        context.SimulationTime < deadline && Active.GetValueOrDefault(controller) == this &&
        AgentRuntime.IsRunning && AgentRuntime.Registry.Authority() && Owns;

    private bool PrepareControl(out Intent next)
    {
        next = movement;
        if (!Staged || pending is not { } assignment || !ValidMovement(next, assignment.ExclusiveResource))
        {
            OnActionInvalidated();
            return false;
        }
        // An unavailable member may hold an authorized, resource-free Stop. Keep
        // the plan receipt for revalidation without claiming any controller step.
        if (!Able) return false;
        var command = assignment.Action;
        if (transitioned || command.Order == ControlOrder.Keep) return !returned;
        transitioned = true;
        if (command.Order == ControlOrder.Return && returned) return false;
        var previous = Progress;
        bool release = command.Order == ControlOrder.Return;
        if (release && command.ReturnCondition is { } check && !ArrivalMatches(check))
        {
            ControlEvents.Add(new(epoch, command.Order, ControlReason.Displaced, context.SimulationStep, stagedPlan, previous));
            if (context.GroupId.HasValue) { OnActionInvalidated(); return false; }
            next = movement = task;
            return true;
        }
        CancelCustom(CustomActionReason.Revoked);
        StopSource(CombatReason.Cancelled);
        RevokeControl();
        if (!Staged || pending != assignment || !Able) return false;
        if (release && previous.Arrived) Progress = previous;
        returned = release;
        owner = release ? ControlOwner.Vanilla : ControlOwner.Unclaimed;
        lastControl = new(epoch, command.Order, release ? previous.Arrived ? ControlReason.Arrived :
            ControlReason.Aborted : ControlReason.Retaken, context.SimulationStep, stagedPlan, previous) { Scope = scope, Command = command };
        ControlEvents.Add(lastControl);
        epoch = Interlocked.Increment(ref nextEpoch);
        return !release;
    }
}
