using AdvancedAIFramework.API;
using Barotrauma;

namespace AdvancedAIFramework.Navigation;


public sealed partial class CharacterAgent
{
    /// <summary>Opt into vanilla human combat objectives while AAF owns movement.</summary>
    public bool EnableVanillaCombat { get => enableCombat; init => enableCombat = value; }
    /// <summary>When native combat selects an enemy, relinquish movement too until combat ends.</summary>
    public bool YieldToVanillaCombat { get; init; }
    private Character? yieldedEnemy;

    private bool YieldCombat()
    {
        if (!YieldToVanillaCombat || !enableCombat || controller is not HumanAIController human) return false;
        if (yieldedEnemy == null && CombatState == VanillaCombatState.Active && CombatTargetId is ushort target &&
            Entity.FindEntityByID(target) is Character enemy)
        {
            Release();
            ReleasePassage();
            Retire();
            DropRoute();
            yieldedEnemy = enemy;
        }
        if (yieldedEnemy == null) return false;
        if (yieldedEnemy is { Removed:false, IsDead:false, IsIncapacitated:false } threat &&
            !human.IsFriendly(threat) && human.ObjectiveManager.CurrentObjective is AIObjectiveCombat or AIObjectiveFightIntruders)
        {
            CombatState = VanillaCombatState.Active;
            CombatTargetId = threat.ID;
            Progress = Progress with { State = NavigationState.Yielded, Reason = "Vanilla combat", Arrived = false };
            return true;
        }
        yieldedEnemy = null;
        CombatTargetId = null;
        CombatState = VanillaCombatState.Watching;
        if (Navigating(task.Motion)) Replan("Combat ended",cleared:true);
        else Progress = Progress with { State = NavigationState.Basic, Reason = "Combat ended" };
        return false;
    }

    public VanillaCombatState CombatState { get; private set; }
    public ushort? CombatTargetId { get; private set; }

    private bool enableCombat, combatAim, combatShoot;
    private float scanTimer;

    internal void SetVanillaCombat(bool enabled)
    {
        if (enableCombat == enabled) return;
        ReleaseCombatInputs();
        enableCombat = enabled;
        CombatState = VanillaCombatState.Disabled;
        CombatTargetId = null;
        scanTimer = 0;
    }

    // Native animations also consume combat input after Character.Control. Keep it
    // through the step and clear only the keys we introduced before the next one.
    private void PrepareCombat(float dt)
    {
        if (!EnableVanillaCombat || CombatState == VanillaCombatState.Faulted) return;
        ReleaseCombatInputs();
        CombatTargetId = null;
        if (controller is not HumanAIController human)
        {
            CombatState = VanillaCombatState.Unsupported;
            return;
        }
        CombatState = VanillaCombatState.Deferred;
        if (!CanWrite || HumanAIController.DisableCrewAI || actor.IsClimbing || Progress.State == NavigationState.Clearing ||
            actor.SelectedItem != null || actor.SelectedSecondaryItem != null ||
            intent.Interaction != Interaction.None || intent.Motion is not (Motion.Walk or Motion.Stop or Motion.Swim) ||
            actor.IsKeyDown(InputType.Aim) || actor.IsKeyDown(InputType.Shoot)) return;

        try { RunCombat(human, dt); }
        catch (Exception error)
        {
            CombatState = VanillaCombatState.Faulted;
            CombatTargetId = null;
            AgentRuntime.Registry.Log?.Invoke($"#{context.Id} vanilla combat disabled: {error.Message}");
        }
        finally
        {
            combatAim = actor.IsKeyDown(InputType.Aim);
            combatShoot = actor.IsKeyDown(InputType.Shoot);
            if (!CanWrite || CombatState == VanillaCombatState.Faulted) ReleaseCombatInputs();
        }
    }

    private void RunCombat(HumanAIController human, float dt)
    {
        var manager = human.ObjectiveManager;
        CombatState = VanillaCombatState.Watching;
        // The full controller also updates steering, orders and item interactions. Only
        // advance perception and objective selection, never dispatch a movement child.
        var previous = human.steeringManager;
        var steering = previous?.steering ?? default;
        try
        {
            human.steeringManager ??= human.PathSteering;
            scanTimer -= dt;
            if (scanTimer <= 0)
            {
                scanTimer = human.enemyCheckInterval;
                human.VisibleHulls = actor.GetVisibleHulls();
                if (!actor.IsEscorted) human.SpotEnemies();
            }
            if (!CanWrite) return;
            if (human.SortTimer <= 0)
            {
                manager.SortObjectives();
                human.SortTimer = HumanAIController.sortObjectiveInterval;
            }
            else human.SortTimer -= dt;
            if (!CanWrite) return;
            manager.UpdateObjectives(dt);
            if (!CanWrite || manager.WaitTimer > 0) return;
            var root = manager.CurrentObjective;
            if (root is not (AIObjectiveCombat or AIObjectiveFightIntruders) ||
                root.CheckState() || !root.CanBeCompleted || !CanWrite) return;
            var combat = root as AIObjectiveCombat ?? root.CurrentSubObjective as AIObjectiveCombat;
            if (combat == null || !combat.CanBeCompleted || combat.IsCompleted ||
                combat.Enemy is not { Removed: false, IsDead: false } enemy ||
                !ReferenceEquals(manager.CurrentObjective, root) || !CanWrite) return;
            if (human.IsFriendly(enemy))
            {
                combat.Abandon = true;
                return;
            }

            // Combat normally runs concurrently with chase/retreat. TryComplete would
            // execute those children too, overriding the assigned route.
            if (!YieldToVanillaCombat) combat.Act(dt);
            if (!CanWrite) return;
            CombatTargetId = enemy.ID;
            CombatState = VanillaCombatState.Active;
            if (YieldToVanillaCombat) YieldCombat();
        }
        finally
        {
            if (previous != null) previous.steering = steering;
            human.steeringManager = previous;
        }
    }

    private void ReleaseCombatInputs()
    {
        if ((combatAim || combatShoot) && Owns && AgentRuntime.Registry.Authority() &&
            Active.GetValueOrDefault(controller) == this)
        {
            if (combatAim) ReleaseKey(InputType.Aim);
            if (combatShoot) ReleaseKey(InputType.Shoot);
        }
        combatAim = combatShoot = false;
    }
}
