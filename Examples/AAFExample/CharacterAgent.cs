using AdvancedAIFramework.API;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AAFExample;

public enum Motion { Stop, Walk, Swim, Climb, Drop, FollowPath }
public enum Interaction { None, Select, Use, HoldUse, Release }
public readonly record struct Snapshot(int Version, Vector2 Position, Vector2 Goal, bool InWater,
    bool Climbing, ushort? Target, ushort? Selected, int Node, string Feedback);
public readonly record struct Intent(int Version, Motion Motion, Vector2 Direction, bool Run = false,
    bool Crouch = false, Interaction Interaction = Interaction.None, ushort? Target = null, long Sequence = 0);

public sealed class CharacterAgent(AICharacter actor) : IAgent<Snapshot, Intent>, ISimulationAgent
{
    private static readonly Dictionary<AIController, CharacterAgent> Active = new(ReferenceEqualityComparer.Instance);
    private AICharacter Actor => actor;
    private readonly AIController controller = actor.AIController;
    private AgentContext context = null!;
    private int version, node;
    private long lastSequence = -1;
    private Item? target, selected;
    private Vector2 goal, applied;
    private Vector2[] route = [];
    private float best = float.MaxValue, stalled;
    private Intent intent;
    private bool ready, ownsMove, ownsCrouch, ownsDown, ownsUse, fault, disabled;
    private string feedback = "waiting";
    public int Commands { get; private set; }
    public int Attempts { get; private set; }
    public string Feedback => feedback;
    private bool Owns => !actor.Removed && !actor.IsDead && !actor.IsPlayer
        && !actor.IsRemotelyControlled && actor.AIController == controller && controller is { Enabled: true };
    private bool Able => actor.Enabled && !actor.IsUnconscious && !actor.IsIncapacitated
        && !actor.IsKnockedDownOrRagdolled && actor.Stun <= 0;
    public bool IsValid
    {
        get
        {
            if (!AgentRuntime.IsRunning || !Owns || fault) return false;
            if (!Able && !disabled) { disabled = true; version++; OnActionInvalidated(); }
            if (Able && disabled) { disabled = false; version++; }
            return true;
        }
    }

    public void SetGoal(Vector2 position, Item? interactionTarget = null)
    {
        version++;
        goal = position;
        target = interactionTarget;
        route = [];
        node = 0;
        best = float.MaxValue;
        stalled = 0;
        if (context != null) OnActionInvalidated();
    }

    public void SetPath(ReadOnlySpan<Vector2> points)
    {
        if (points.IsEmpty || points.ContainsAnyInvalid()) throw new ArgumentException("Invalid path.");
        SetGoal(points[^1]);
        route = points.ToArray();
    }

    public void OnAttached(AgentContext value)
    {
        context = value;
        if (!AgentRuntime.IsRunning || !Owns || controller is not (HumanAIController or EnemyAIController))
            throw new InvalidOperationException("Requires a live local AI controller.");
        Active.Add(controller, this);
    }

    public Snapshot Observe() => new(version, actor.WorldPosition, goal, actor.AnimController.InWater,
        actor.IsClimbing, target?.ID, actor.SelectedSecondaryItem?.ID ?? actor.SelectedItem?.ID, node, feedback);

    public void ApplyAction(Intent action)
    {
        if (!Owns || !Able || action.Version != version || action.Target != null && action.Target != target?.ID)
        { OnActionInvalidated(); return; }
        if (!float.IsFinite(action.Direction.LengthSquared()) || !Enum.IsDefined(action.Motion)
            || !Enum.IsDefined(action.Interaction)) throw new ArgumentException("Invalid intent.");
        if (action.Direction.LengthSquared() > 1) action = action with { Direction = Vector2.Normalize(action.Direction) };
        intent = action;
    }

    public void OnSimulationStep(float dt)
    {
        ready = false;
        if (!Owns || !Able || intent.Version != version) { Release(); return; }
        if (intent.Target != null && (target is not { Removed: false } || Entity.FindEntityByID(intent.Target.Value) != target))
        {
            feedback = "removed";
            Release();
            return;
        }
        if (intent.Motion == Motion.FollowPath)
        {
            while (node < route.Length && Vector2.Distance(actor.WorldPosition, route[node]) < 24)
            { node++; best = float.MaxValue; stalled = 0; }
            if (node == route.Length) { feedback = "arrived"; intent = intent with { Motion = Motion.Stop }; }
            else
            {
                var delta = route[node] - actor.WorldPosition;
                if (delta.Length() < best - 2) { best = delta.Length(); stalled = 0; }
                else if ((stalled += dt) > 2) { feedback = "stalled"; Release(); return; }
                intent = intent with { Direction = Vector2.Normalize(delta) };
            }
        }
        ready = true;
    }

    private bool CanWrite => ready && AgentRuntime.IsRunning && Owns && Able && context.SimulationTime == AgentRuntime.Metrics.SimulationTime
        && intent.Version == version && Active.GetValueOrDefault(controller) == this;

    private void Interact()
    {
        if (intent.Interaction != Interaction.HoldUse && ownsUse)
        { ReleaseKey(InputType.Use); ownsUse = false; }
        if (intent.Interaction == Interaction.None) return;
        if (intent.Interaction != Interaction.HoldUse && intent.Sequence <= lastSequence) return;
        lastSequence = Math.Max(lastSequence, intent.Sequence);
        if (intent.Interaction == Interaction.Release) { Deselect(); return; }
        if (target is not { Removed: false } item || item.ID != intent.Target || Entity.FindEntityByID(item.ID) != item
            || !actor.CanInteract || !actor.CanInteractWith(item, false) || !item.IsInteractable(actor))
        { feedback = "denied"; if (ownsUse) { ReleaseKey(InputType.Use); ownsUse = false; } return; }
        if (intent.Interaction == Interaction.HoldUse)
        {
            if (actor.SelectedItem == item || actor.SelectedSecondaryItem == item)
            { actor.SetInput(InputType.Use, false, true); ownsUse = true; }
            else if (ownsUse) { ReleaseKey(InputType.Use); ownsUse = false; }
            return;
        }
        Attempts++;
        bool select = intent.Interaction == Interaction.Select;
        bool alreadySelected = actor.SelectedItem == item || actor.SelectedSecondaryItem == item;
        bool ok = item.TryInteract(actor, forceSelectKey: select, forceUseKey: !select);
        if (!alreadySelected && (actor.SelectedItem == item || actor.SelectedSecondaryItem == item)) selected = item;
        feedback = selected == item ? "selected" : ok ? "attempted" : "rejected";
    }

    private void Drive()
    {
        var anim = actor.AnimController;
        var d = intent.Direction;
        switch (intent.Motion)
        {
            case Motion.Stop: d = Vector2.Zero; break;
            case Motion.Walk when !anim.CanWalk: d = Vector2.Zero; break;
            case Motion.Swim when !anim.InWater: d = Vector2.Zero; break;
            case Motion.Climb:
                d = actor.CanClimb && actor.IsClimbing && actor.SelectedSecondaryItem == target && target != null
                    ? new Vector2(0, Math.Sign(d.Y)) : Vector2.Zero;
                break;
            case Motion.Drop: d = -Vector2.UnitY; break;
        }
        if (!anim.InWater && anim is HumanoidAnimController human)
        {
            if (Math.Abs(d.X) > .1f) human.TargetDir = d.X > 0 ? Direction.Right : Direction.Left;
            human.Crouching = intent.Crouch;
            ownsCrouch = intent.Crouch;
        }
        anim.IgnorePlatforms = ownsDown = intent.Motion == Motion.Drop;
        applied = actor.ApplyMovementLimits(d, anim.GetCurrentSpeed(intent.Run && actor.CanRun));
        anim.TargetMovement = applied;
        ownsMove = true;
        Commands++;
    }

    private void Deselect()
    {
        if (selected == null) return;
        if (actor.SelectedSecondaryItem == selected)
        {
            if (actor.IsClimbing) actor.StopClimbing();
            else actor.SelectedSecondaryItem = null;
        }
        if (actor.SelectedItem == selected) actor.SelectedItem = null;
        selected = null;
    }
    private void ReleaseKey(InputType key)
    {
        if (actor.IsKeyDown(key) && !actor.IsKeyHit(key)) actor.SetInput(key, false, false);
    }
    private void Release()
    {
        ready = false;
        if (Owns)
        {
            var anim = actor.AnimController;
            if (ownsMove && anim.TargetMovement == applied) anim.TargetMovement = Vector2.Zero;
            if (ownsDown) anim.IgnorePlatforms = false;
            if (ownsUse) ReleaseKey(InputType.Use);
            if (ownsCrouch)
            {
                ReleaseKey(InputType.Crouch);
                if (anim is HumanoidAnimController human) human.Crouching = false;
            }
            Deselect();
        }
        ownsCrouch = ownsMove = ownsDown = ownsUse = false;
        selected = null;
    }
    public void OnActionInvalidated() { intent = new(-1, Motion.Stop, default); Release(); }
    public void OnDetached(AgentStopReason reason)
    {
        try { Release(); }
        finally { if (controller != null && Active.GetValueOrDefault(controller) == this) Active.Remove(controller); }
    }
    private void Fail(string message)
    {
        fault = true;
        Release();
        Plugin.Warn?.Invoke($"#{context.Id} {message}");
    }

    [HarmonyPatch(typeof(Character), nameof(Character.Control))]
    private static class InputPatch
    {
        static void Prefix(Character __instance)
        {
            if (__instance.AIController is not { } ai || !Active.TryGetValue(ai, out var a) || a.Actor != __instance) return;
            try
            {
                if (!a.CanWrite) return;
                if (a.ownsCrouch || a.intent.Crouch)
                {
                    a.Actor.SetInput(InputType.Crouch, false, a.intent.Crouch);
                    a.ownsCrouch = a.intent.Crouch;
                }
                a.Interact();
            }
            catch (Exception ex) { a.Fail(ex.Message); }
        }
    }
    [HarmonyPatch]
    private static class ControllerPatch
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(HumanAIController), "Update", [typeof(float)]);
            yield return AccessTools.Method(typeof(EnemyAIController), "Update", [typeof(float)]);
        }
        [HarmonyPriority(Priority.First)]
        static bool Prefix(AIController __instance, out CharacterAgent? __state)
        {
            __state = null;
            if (!Active.TryGetValue(__instance, out var a)) return true;
            try
            {
                if (!a.CanWrite) return true;
                a.Drive();
                a.ready = false;
                __state = a;
                return false;
            }
            catch (Exception ex) { a.Fail(ex.Message); return true; }
        }
        [HarmonyPriority(Priority.Last)]
        static void Postfix(CharacterAgent? __state)
        {
            if (__state is { Owns: true } a && a.Actor.AnimController.TargetMovement != a.applied)
                a.Fail("Movement overwritten by another controller.");
        }
    }
}
internal static class PathValidation
{
    internal static bool ContainsAnyInvalid(this ReadOnlySpan<Vector2> points)
    {
        foreach (var p in points) if (!float.IsFinite(p.LengthSquared())) return true;
        return false;
    }
}