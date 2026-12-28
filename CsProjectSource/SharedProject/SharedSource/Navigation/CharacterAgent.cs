using AdvancedAIFramework.API;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System.Collections.Immutable;

namespace AdvancedAIFramework.Navigation;

/// <summary>Simulation-thread controller. ApplyAction stages the plan until every member has accepted it.</summary>
public sealed partial class CharacterAgent : IAgent<ControlSnapshot, ControlIntent>, ISimulationAgent,
    IGroupActionValidator<ControlIntent>, Runtime.IStagedAction<ControlIntent>, IEpisodeAgent
{
    private static readonly Dictionary<AIController, CharacterAgent> Active = new(ReferenceEqualityComparer.Instance);
    private static long nextGeneration;
    private readonly AICharacter actor;
    private readonly AIController controller;
    private readonly Dictionary<ushort, (ItemLocation Location, Vector2 World)> tracked = new();
    private AgentContext context = null!;
    private int version, node;
    private long generation, lastSequence = -1, preparedStep;
    private long observedDecision = -1;
    private Vector2 goal;
    private Item? target;
    private ImmutableArray<BoundNode> preset = [];
    private Intent task, intent;
    private bool ready, disabled, fault;
    private string feedback = "waiting";
    public static Action<string>? Trace { get; set; }
    public int Commands { get; private set; }
    public int Attempts { get; private set; }
    public int Skill { get; init; }
    public long? LastExecutedPlanId { get; private set; }
    public long LastExecutionStep { get; private set; }
    public string Feedback => feedback;
    public NavigationProgress Progress { get; private set; }

    public CharacterAgent(AICharacter actor)
    {
        this.actor = actor;
        controller = actor.AIController;
    }

    /// <summary>Permit a door approach followed by a fresh query after the door opens.</summary>
    public bool EnableDoorWait { get; init; } = true;
    public bool AllowForcedDrops { get; init; }
    public bool EnablePetShaftDescent { get; init; }

    // Reserve a physics step for ground contact. One-way platforms have a shorter probe.
    internal static float SafeDropHeight(float tolerance, float gravity, float speed, bool platform)
    {
        const float dt = (float)Timing.Step;
        float limit = platform ? Math.Min(tolerance,ConvertUnits.ToSimUnits(16f)/dt) : tolerance;
        limit = Math.Max(0,limit - gravity*dt);
        float height = (limit*limit - speed*speed) / (2*Math.Max(.01f,gravity));
        return ConvertUnits.ToDisplayUnits(Math.Clamp(height,0,tolerance/2));
    }

    public NavigationProfile Profile
    {
        get
        {
            var anim = actor.AnimController;
            var body = anim.TryGetCollider(0, out var main) && main != null ? main : anim.Collider;
            var size = ConvertUnits.ToDisplayUnits(body.GetSize());
            float floor = ConvertUnits.ToDisplayUnits(anim.ColliderHeightFromFloor);
            Vector2 crouch = default;
            if (anim is HumanoidAnimController && anim.TryGetCollider(1, out var low) && low != null)
                crouch = ConvertUnits.ToDisplayUnits(low.GetSize());
            bool interact = actor.CanInteract;
            return new(size, size, crouch, floor + size.Y / 2, floor + crouch.Y / 2,
                anim.CanWalk, anim.SwimSlowParams != null, anim.CanWalk && actor.SelectedBy == null &&
                crouch.Y > 0 && crouch.Y < size.Y, actor.CanClimb, interact, interact ? 120 : 0,
                actor.SpeciesName.Value)
            {
                Kind = controller is HumanAIController ? NavigationActorKind.Humanoid : NavigationActorKind.Creature,
                MaxSafeDrop = anim is HumanoidAnimController
                    ? SafeDropHeight(anim.ImpactTolerance,Math.Max(0,-GameMain.World.Gravity.Y),0,false) : null,
                MaxSafePlatformDrop = anim is HumanoidAnimController
                    ? SafeDropHeight(anim.ImpactTolerance,Math.Max(0,-GameMain.World.Gravity.Y),anim.ImpactTolerance/3,true) : null,
                AllowForcedDrops = AllowForcedDrops,
                CanDescendShaft = EnablePetShaftDescent && anim.CanWalk && !actor.CanClimb &&
                    controller is EnemyAIController { PetBehavior: not null }
            };
        }
    }

    private bool Owns => !actor.Removed && !actor.IsDead && !actor.IsPlayer && Character.Controlled != actor
        && !actor.IsRemotelyControlled && ReferenceEquals(actor.AIController, controller)
        && controller is { Enabled: true } && ReferenceEquals(controller.Character, actor);
    private bool Able => actor.Enabled && !actor.IsUnconscious && !actor.IsIncapacitated
        && !actor.IsKnockedDownOrRagdolled && actor.Stun <= 0;
    public bool IsValid
    {
        get
        {
            if (!AgentRuntime.IsRunning || !Owns || fault) return false;
            if (disabled == Able)
            {
                disabled = !disabled;
                version++;
                OnActionInvalidated();
            }
            return true;
        }
    }

    public void TrackItem(Item item)
    {
        if (item.Removed || !ReferenceEquals(Entity.FindEntityByID(item.ID), item))
            throw new ArgumentException("Item is no longer in this round.");
        if (tracked.TryGetValue(item.ID, out var old) && !ReferenceEquals(old.Location.Item, item))
            throw new ArgumentException("Item ID changed identity.");
        tracked.TryAdd(item.ID, (new(item), item.WorldPosition));
    }

    private Item TrackedItem(ushort id) => tracked[id].Location.Item;

    private bool LiveItem(ushort id) => tracked.TryGetValue(id, out var entry) &&
        !entry.Location.Item.Removed && ReferenceEquals(Entity.FindEntityByID(id), entry.Location.Item);

    public void SetGoal(Vector2 position, Item? interactionTarget = null)
        => ConfigureGoal(position, interactionTarget, interactionTarget != null
            ? interactionTarget.Submarine : Hull.FindHull(position, actor.CurrentHull)?.Submarine);

    public void SetWorldGoal(Vector2 position) => ConfigureGoal(position, null, null);

    private void ConfigureGoal(Vector2 position, Item? interactionTarget, Submarine? vessel)
    {
        if (!float.IsFinite(position.LengthSquared())) throw new ArgumentException("Invalid position.");
        if (interactionTarget != null) TrackItem(interactionTarget);
        if (context != null) OnActionInvalidated();
        version++;
        configured = PointOnVessel.FromWorld(position, vessel);
        goal = observedGoal = position;
        target = interactionTarget;
        preset = [];
        node = 0;
    }

    public void SetPath(ReadOnlySpan<Vector2> points)
    {
        var nodes = ImmutableArray.CreateBuilder<RouteNode>(points.Length);
        foreach (var point in points) nodes.Add(new(point, 0, RouteTag.None, RouteAction.Walk));
        SetRoute(nodes.MoveToImmutable());
    }

    public void SetRoute(IEnumerable<RouteNode> nodes)
    {
        var route = nodes.ToImmutableArray();
        if (route.IsDefaultOrEmpty || route.Any(n => !float.IsFinite(n.Position.LengthSquared())))
            throw new ArgumentException("Invalid path.");
        CaptureVessels();
        if (!TryBindNodes(route, null, true, out var bound)) throw new ArgumentException("Invalid route frame.");
        ConfigureGoal(route[^1].Position, null, bound[^1].Point.Vessel);
        preset = bound;
    }

    public void OnAttached(AgentContext value)
    {
        context = value;
        RefreshScope();
        observedDecision = -1;
        if (!ControlAvailable || !AgentRuntime.IsRunning || !Owns || controller is not (HumanAIController or EnemyAIController))
            throw new InvalidOperationException("Requires a live local AI controller.");
        Active.Add(controller, this);
    }

    private Snapshot ObserveMovement()
    {
        RefreshScope();
        var currentGoal = configured is { Valid: true } point ? point.World : goal;
        // The runtime increments DecisionId immediately before capturing a policy snapshot.
        // Later status reads must not replace the coordinates echoed by that in-flight decision.
        if (context != null && observedDecision != context.DecisionId)
        {
            observedDecision = context.DecisionId;
            observedGoal = currentGoal;
        }
        return new(version, actor.WorldPosition, currentGoal, actor.AnimController.InWater,
            actor.IsClimbing, target?.ID, actor.SelectedSecondaryItem?.ID ?? actor.SelectedItem?.ID, node, feedback)
            { Available = Owns && Able, Skill = Skill, Profile = Profile, Progress = Progress,
              Tools = ClearObstacle != null ? AvailableTools?.Invoke() ?? 0 : 0,
              Perception = ObservePerception ? ObserveSight() : null, Combat = combatFeedback };
    }

    private static bool Navigating(Motion motion) =>
        motion is Motion.Navigate or Motion.FollowRoute or Motion.FollowPath;

    private bool ValidMovement(Intent action, string? resource)
    {
        if (!Owns || fault || action.Version != version || Active.GetValueOrDefault(controller) != this ||
            !float.IsFinite(action.Direction.LengthSquared()) || !Enum.IsDefined(action.Motion) ||
            !Enum.IsDefined(action.Interaction) || action.Target is { } id && !LiveItem(id)) return false;
        if (Navigating(action.Motion))
        {
            if (action.Motion != Motion.Navigate && preset.IsDefaultOrEmpty) return false;
            if (action.Motion != Motion.FollowPath && action.Goal == null) return false;
            if (action.Goal is { } g && (!float.IsFinite(g.Position.LengthSquared()) ||
                g.SearchSlice < 0 || !(g.TrackingTolerance >= 0 && float.IsFinite(g.TrackingTolerance)) ||
                !(g.TrackingInterval >= 0 && float.IsFinite(g.TrackingInterval)) ||
                !float.IsFinite(g.Tolerance) || g.Tolerance <= 0 || g.ItemId is { } item && !LiveItem(item))) return false;
            if (action.Goal is { WorldFixed: true, SubmarineId: not null }) return false;
            if (action.Goal is { } goal && (goal.AllowedDestruction & ~NavigationDestruction.All) != 0) return false;
            if (Progress.State == NavigationState.Failed && Canonical(action) == task) return false;
        }
        return Able || (resource == null && action.Motion == Motion.Stop &&
            action.Interaction == Interaction.None && !action.Crouch);
    }

    public void OnSimulationStep(float dt)
    {
        ready = false;
        climbStep = false;
        BeginInputStep();
        ReleaseCombatInputs();
        if (!PrepareControl(out var next)) return;
        PrepareSource();
        if (source == CombatSource.Policy && ledger.Active && ledger.Last.Action == CombatAction.Resupply)
            next = SupplyMovement();
        if (generation != 0 && next.Motion == Motion.Navigate && task.Motion == next.Motion &&
            next.Goal is { } moving && task.Goal is { } old && old != moving &&
            (old with { Position = moving.Position }) == moving && task.Version == next.Version &&
            next.ReservationVersion == task.ReservationVersion && next.Station == task.Station)
        {
            var previous = destination;
            if (BindDestination(moving))
            {
                task = task with { Goal = moving };
                var offset = destination.Local-plannedGoal;
                if (previous.Vessel != destination.Vessel || Math.Abs(offset.Y) > moving.TrackingTolerance ||
                    Hull.FindHull(previous.World) != Hull.FindHull(destination.World) ||
                    (offset.Length() > moving.TrackingTolerance && context.SimulationTime >= trackingAt))
                {
                    plannedGoal = destination.Local;
                    trackingAt = context.SimulationTime+Math.Max(0,moving.TrackingInterval);
                    blocked = false;
                    Replan("Tracked goal moved",cleared:true);
                }
            }
        }
        if (generation == 0 || next.Motion != task.Motion || next.Version != task.Version ||
            next.Station != task.Station || next.Goal != task.Goal || next.ReservationVersion != task.ReservationVersion ||
            next.AllowReplan != task.AllowReplan)
        {
            RevokeControl();
            if (!Staged || !Able) return;
            task = next;
            generation = Interlocked.Increment(ref nextGeneration);
            lastSequence = -1;
            Progress = new() { Generation = generation, Station = task.Station, GoalVersion = task.Goal?.Version ?? 0,
                ReservationVersion = task.ReservationVersion, PlanId = context.ActivePlanId, State = NavigationState.Basic };
            RefreshScope();
            stages.Clear();
            if (Navigating(task.Motion))
            {
                Report(ActionKind.Navigation,task.Sequence,ActionStage.Requested,task.Goal?.ItemId);
                StartNavigation(task,preset);
                if (!Staged || !Able || generation == 0) return;
            }
        }
        task = next;
        Progress = Progress with { PlanId = context.ActivePlanId };
        if (!allowedActions.IsEmpty && (!PrepareCustom() || !Staged)) return;
        if (YieldCombat()) return;
        // A handed-back human can start climbing while native AI owns it. Resolve
        // the exact item before planning, but transfer selection only on Claim.
        if (Navigating(task.Motion) && actor.IsClimbing && actor.SelectedSecondaryItem is { Removed: false } ladder &&
            Writes.TryGetValue(controller, out var stamp) && stamp.Previous && stamp.NativeLadder == ladder &&
            !tracked.ContainsKey(ladder.ID) && ReferenceEquals(Entity.FindEntityByID(ladder.ID), ladder))
            TrackItem(ladder);
        intent = Navigating(task.Motion) ? StepNavigation(dt) : task;
        if (!Staged || !Able || generation == 0) return;
        ReportProgress();
        node = Progress.Node;
        if (Progress.State == NavigationState.Failed)
        {
            if (ledger.Active && ledger.Last.Action == CombatAction.Resupply)
                PublishCombat(CombatStatus.Ended, CombatReason.Unreachable);
            OnActionInvalidated();
            return;
        }
        if (!Staged || !Able) return;
        preparedStep = context.SimulationStep;
        ready = true;
    }

    public bool Cancel(long authorization)
    {
        if (authorization == 0 || Progress.Generation != authorization) return false;
        if (generation == authorization)
        {
            version++;
            OnActionInvalidated();
        }
        return true;
    }

    private void RevokeControl()
    {
        ready = false;
        EndLadderPause();
        if (generation == 0) return;
        foreach (var (kind,action) in stages.ToArray())
            Report(kind,action.Sequence,ActionStage.Interrupted,task.Goal?.ItemId ?? task.Target,"Authorization ended");
        yieldedEnemy = null;
        generation = 0;
        if (Progress.State != NavigationState.Failed)
            Progress = Progress with { State = NavigationState.Cancelled, Arrived = false, DestructionTarget = null };
        try { if (Navigating(task.Motion)) StopNavigation(); }
        finally { Release(); }
    }

    public void OnActionInvalidated()
    {
        pending = null;
        CancelCustom(CustomActionReason.Revoked);
        StopSource(CombatReason.Cancelled);
        if (!returned) owner = ControlOwner.Unclaimed;
        RevokeControl();
    }

    public void OnDetached(AgentStopReason reason)
    {
        try { OnActionInvalidated(); }
        finally
        {
            if (controller != null && Active.GetValueOrDefault(controller) == this) Active.Remove(controller);
            ResetControl();
            ClearPerception();
        }
    }
}
