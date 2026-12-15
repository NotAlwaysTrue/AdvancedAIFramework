using AdvancedAIFramework.API;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System.Collections.Immutable;

namespace AdvancedAIFramework.Navigation;

/// <summary>Simulation-thread controller. ApplyAction stages the plan until every member has accepted it.</summary>
public sealed partial class CharacterAgent : IAgent<Snapshot, Intent>, ISimulationAgent, IGroupActionValidator<Intent>
{
    private static readonly Dictionary<AIController, CharacterAgent> Active = new(ReferenceEqualityComparer.Instance);
    private static long nextGeneration;
    private readonly AICharacter actor;
    private readonly AIController controller;
    private readonly Dictionary<ushort, Item> tracked = new();
    private AgentContext context = null!;
    private int version, node;
    private long generation, lastSequence = -1, preparedStep;
    private Vector2 goal;
    private Item? target;
    private ImmutableArray<RouteNode> preset = [];
    private Intent? pending;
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
                actor.SpeciesName.Value);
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
        if (tracked.TryGetValue(item.ID, out var old) && !ReferenceEquals(old, item))
            throw new ArgumentException("Item ID changed identity.");
        tracked[item.ID] = item;
    }

    private bool LiveItem(ushort id) => tracked.TryGetValue(id, out var item) &&
        !item.Removed && ReferenceEquals(Entity.FindEntityByID(id), item);

    public void SetGoal(Vector2 position, Item? interactionTarget = null)
    {
        if (!float.IsFinite(position.LengthSquared())) throw new ArgumentException("Invalid position.");
        if (interactionTarget != null) TrackItem(interactionTarget);
        if (context != null) OnActionInvalidated();
        version++;
        goal = position;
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
        SetGoal(route[^1].Position);
        preset = route;
    }

    public void OnAttached(AgentContext value)
    {
        context = value;
        if (!AgentRuntime.IsRunning || !Owns || controller is not (HumanAIController or EnemyAIController))
            throw new InvalidOperationException("Requires a live local AI controller.");
        Active.Add(controller, this);
    }

    public Snapshot Observe() => new(version, actor.WorldPosition, goal, actor.AnimController.InWater,
        actor.IsClimbing, target?.ID, actor.SelectedSecondaryItem?.ID ?? actor.SelectedItem?.ID, node, feedback)
        { Available = Owns && Able, Skill = Skill, Profile = Profile, Progress = Progress };

    private static bool Navigating(Motion motion) =>
        motion is Motion.Navigate or Motion.FollowRoute or Motion.FollowPath;

    public bool CanExecute(GroupAction<Intent> assignment)
    {
        var action = assignment.Action;
        if (!Owns || fault || action.Version != version || Active.GetValueOrDefault(controller) != this ||
            !float.IsFinite(action.Direction.LengthSquared()) || !Enum.IsDefined(action.Motion) ||
            !Enum.IsDefined(action.Interaction) || action.Target is { } id && !LiveItem(id)) return false;
        if (Navigating(action.Motion))
        {
            if (action.Motion != Motion.Navigate && preset.IsDefaultOrEmpty) return false;
            if (action.Motion != Motion.FollowPath && action.Goal == null) return false;
            if (action.Goal is { } g && (!float.IsFinite(g.Position.LengthSquared()) ||
                !float.IsFinite(g.Tolerance) || g.Tolerance <= 0 || g.ItemId is { } item && !LiveItem(item))) return false;
            if (Progress.State == NavigationState.Failed && action == task) return false;
        }
        return Able || (assignment.ExclusiveResource == null && action.Motion == Motion.Stop &&
            action.Interaction == Interaction.None && !action.Crouch);
    }

    public void ApplyAction(Intent action)
    {
        if (!CanExecute(new(default, action)))
        {
            pending = null;
            if (context.GroupId.HasValue) throw new InvalidOperationException("Member changed during plan publication.");
            return;
        }
        if (action.Direction.LengthSquared() > 1) action = action with { Direction = Vector2.Normalize(action.Direction) };
        pending = action.Motion == Motion.FollowPath ? action with { Goal = new NavigationGoal(goal, version) } : action;
    }

    public void OnSimulationStep(float dt)
    {
        ready = false;
        if (pending is not { } next || !Owns || !Able || !CanExecute(new(default, next)))
        {
            OnActionInvalidated();
            return;
        }
        if (generation == 0 || next.Motion != task.Motion || next.Version != task.Version ||
            next.Station != task.Station || next.Goal != task.Goal || next.ReservationVersion != task.ReservationVersion ||
            next.AllowReplan != task.AllowReplan)
        {
            RevokeControl();
            task = next;
            generation = Interlocked.Increment(ref nextGeneration);
            lastSequence = -1;
            Progress = new() { Generation = generation, Station = task.Station, GoalVersion = task.Goal?.Version ?? 0,
                ReservationVersion = task.ReservationVersion, PlanId = context.ActivePlanId, State = NavigationState.Basic };
            if (Navigating(task.Motion)) StartNavigation(task, preset);
        }
        task = next;
        Progress = Progress with { PlanId = context.ActivePlanId };
        intent = Navigating(task.Motion) ? StepNavigation(dt) : task;
        node = Progress.Node;
        if (Progress.State == NavigationState.Failed) { RevokeControl(); return; }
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
        if (generation == 0) return;
        generation = 0;
        if (Progress.State != NavigationState.Failed)
            Progress = Progress with { State = NavigationState.Cancelled, Arrived = false };
        try { if (Navigating(task.Motion)) StopNavigation(); }
        finally { Release(); }
    }

    public void OnActionInvalidated()
    {
        pending = null;
        RevokeControl();
    }

    public void OnDetached(AgentStopReason reason)
    {
        try { OnActionInvalidated(); }
        finally { if (controller != null && Active.GetValueOrDefault(controller) == this) Active.Remove(controller); }
    }
}
