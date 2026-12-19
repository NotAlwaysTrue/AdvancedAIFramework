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
        if (controller is not HumanAIController human) return false;
        bool enabled = source == CombatSource.Vanilla && YieldToVanillaCombat && enableCombat && !vanillaFault;
        if (!enabled && yieldedEnemy == null) return false;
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
        if (enabled && yieldedEnemy is { Removed:false, IsDead:false, IsIncapacitated:false } threat &&
            !human.IsFriendly(threat) && human.ObjectiveManager.CurrentObjective is AIObjectiveCombat or AIObjectiveFightIntruders)
        {
            owner = ControlOwner.Vanilla;
            CombatState = VanillaCombatState.Active;
            CombatTargetId = threat.ID;
            Progress = Progress with { State = NavigationState.Yielded, Reason = "Vanilla combat", Arrived = false };
            return true;
        }
        yieldedEnemy = null;
        owner = ControlOwner.Unclaimed;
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
        if (source != CombatSource.Vanilla) { enableCombat = enabled; return; }
        ReleaseCombatInputs();
        enableCombat = enabled;
        CombatState = VanillaCombatState.Disabled;
        CombatTargetId = null;
        scanTimer = 0;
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
                if (CanWrite && !actor.IsEscorted) human.SpotEnemies();
            }
            if (!CanWrite) return;
            if (human.SortTimer <= 0)
            {
                manager.SortObjectives();
                if (!CanWrite) return;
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
            if (Owns && AgentRuntime.Registry.Authority() && Active.GetValueOrDefault(controller) == this)
            {
                if (previous != null) previous.steering = steering;
                human.steeringManager = previous;
            }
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
