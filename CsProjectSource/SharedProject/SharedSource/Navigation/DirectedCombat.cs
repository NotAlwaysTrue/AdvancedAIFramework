using AdvancedAIFramework.API;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    public bool EnablePolicyCombat { get; init; }
    private bool policyFault, vanillaFault;
    private CombatSource source;
    private CombatLedger ledger;
    private CombatRequestFeedback requestFeedback, lastTerminal;

    private void PublishCombat(CombatStatus status, CombatReason reason = CombatReason.None)
    {
        var policy = source == CombatSource.Policy;
        var result = new CombatRequestFeedback(source, policy ? ledger.Last.Sequence : 0, status, reason,
            policy ? ledger.Last.Target.EntityId : null, policy ? ledger.Attempt : 0,
            policy ? ledger.Executed : 0, policy ? ledger.Deadline : deadline);
        if (result == requestFeedback) return;
        requestFeedback = result;
        RequestEvents.Add(result);
        if (policy && status is CombatStatus.Ended or CombatStatus.Faulted or CombatStatus.Unsupported)
        {
            lastTerminal = result;
            ledger.End();
        }
    }

    private void StopSource(CombatReason reason)
    {
        if (ledger.Active) PublishCombat(CombatStatus.Ended, reason);
        ReleaseCombatInputs();
        source = CombatSource.Off;
        scanTimer = 0;
        CombatTargetId = null;
        combatFeedback = null;
        CombatState = VanillaCombatState.Disabled;
        requestFeedback = default;
    }

    private void PrepareSource()
    {
        var command = pending!.Value.Action;
        if (command.Source != source)
        {
            StopSource(CombatReason.Cancelled);
            source = command.Source;
        }
        if (command.Request is not { } request) return;
        bool fresh = request != ledger.Last;
        if (fresh && ledger.Active) PublishCombat(CombatStatus.Ended, CombatReason.Replaced);
        ledger.Submit(request, deadline);
        if (!ledger.Active) return;
        if (fresh) PublishCombat(CombatStatus.Accepted);
        if (context.SimulationTime >= ledger.Deadline) PublishCombat(CombatStatus.Ended, CombatReason.Expired);
        else if (Resolve(request.Target) == null) PublishCombat(CombatStatus.Ended, CombatReason.InvalidTarget);
    }

    internal static bool CombatWindow(Intent step, NavigationState state, bool busy) =>
        !busy && !step.Crouch && step.Interaction == Interaction.None &&
        step.Motion is Motion.Walk or Motion.Stop &&
        state is NavigationState.Basic or NavigationState.Following or NavigationState.Holding or
            NavigationState.Arrived or NavigationState.Waiting or NavigationState.Replanning;

    private void PrepareCombat(float dt)
    {
        if (!CanWrite || source == CombatSource.Off || source == CombatSource.Policy && !ledger.Active) return;
        bool policy = source == CombatSource.Policy;
        if (controller is not HumanAIController human || (policy ? !EnablePolicyCombat : !enableCombat))
        {
            if (!policy) CombatState = VanillaCombatState.Unsupported;
            PublishCombat(CombatStatus.Unsupported, controller is HumanAIController ?
                CombatReason.Unauthorized : CombatReason.Unsupported);
            return;
        }
        if (policy ? policyFault : vanillaFault) { PublishCombat(CombatStatus.Faulted, CombatReason.Fault); return; }
        if (!CombatWindow(intent, Progress.State, HumanAIController.DisableCrewAI || actor.IsClimbing ||
            !actor.AnimController.OnGround || actor.AnimController.InWater || awaitingSupport || acted ||
            actor.SelectedItem != null || actor.SelectedSecondaryItem != null || actor.IsKeyDown(InputType.Use) ||
            actor.IsKeyDown(InputType.Aim) || actor.IsKeyDown(InputType.Shoot)))
        {
            if (!policy) { CombatState = VanillaCombatState.Deferred; CombatTargetId = null; }
            PublishCombat(CombatStatus.Deferred, CombatReason.Conflict);
            return;
        }

        try
        {
            if (policy) Engage(human, dt);
            else
            {
                CombatTargetId = null;
                RunCombat(human, dt);
                if (CanWrite) PublishCombat(CombatStatus.Watching);
            }
        }
        catch (Exception error)
        {
            if (Active.GetValueOrDefault(controller) != this) return;
            if (policy) policyFault = true;
            else { vanillaFault = true; CombatState = VanillaCombatState.Faulted; CombatTargetId = null; }
            PublishCombat(CombatStatus.Faulted, CombatReason.Fault);
            AgentRuntime.Registry.Log?.Invoke($"#{context.Id} {source} combat disabled: {error.Message}");
        }
        finally
        {
            if (Active.GetValueOrDefault(controller) == this && Owns && AgentRuntime.Registry.Authority())
            {
                combatAim = actor.IsKeyDown(InputType.Aim);
                combatShoot = actor.IsKeyDown(InputType.Shoot);
                if (!CanWrite || (policy ? policyFault : vanillaFault)) ReleaseCombatInputs();
            }
        }
    }

    internal static bool OccupiedReach(Vector2 origin, Vector2 target, Vector2 other, float reach)
    {
        const float margin = 48;
        if (Vector2.DistanceSquared(target, other) <= margin * margin) return true;
        var offset = other - origin;
        var forward = target - origin;
        // Keep the side and wind-up arcs clear. A distant bystander directly behind
        // the wielder cannot intercept a forward swing as we walk away from them.
        float projection = Vector2.Dot(offset, forward);
        bool behind = forward.LengthSquared() > 100 && projection < 0 &&
            projection * projection > .8f * offset.LengthSquared() * forward.LengthSquared();
        float clearance = behind ? Math.Max(reach, margin * 1.5f) : reach + margin;
        return offset.LengthSquared() <= clearance * clearance;
    }

    // Only the held melee component may act. No native orders, inventory search or chase objective.
    private void Engage(HumanAIController human, float dt)
    {
        var request = ledger.Last;
        var enemy = Resolve(request.Target);
        if (enemy == null || enemy.IsIncapacitated || human.IsFriendly(enemy))
        { PublishCombat(CombatStatus.Ended, CombatReason.InvalidTarget); return; }
        if (!VisibleNow(enemy)) { PublishCombat(CombatStatus.Deferred, CombatReason.Occluded); return; }
        if (!AIObjectiveFightIntruders.IsValidTarget(enemy, actor, false) || enemy.IsEscorted)
        { PublishCombat(CombatStatus.Ended, CombatReason.InvalidTarget); return; }
        if (actor.BothHandsDisabled || !actor.CanAim || !actor.CanInteract)
        { PublishCombat(CombatStatus.Deferred, CombatReason.Conflict); return; }
        MeleeWeapon? weapon = null;
        foreach (var item in actor.HeldItems)
        {
            if (item.Condition > 0 && item.GetComponent<MeleeWeapon>() is { } melee)
            { weapon = melee; break; }
        }
        if (weapon == null) { PublishCombat(CombatStatus.Deferred, CombatReason.NoWeapon); return; }
        var delta = enemy.WorldPosition - actor.WorldPosition;
        float reach = Math.Clamp(weapon.Range, 60f, 150f);
        // Begin the wind-up while closing on the target, without extending strike range.
        // Waiting for contact before raising a knife can put the target behind a walking actor.
        bool closing = intent.Motion == Motion.Walk && Vector2.Dot(intent.Direction, delta) > 0;
        float aimRange = closing ? reach + 60f : reach;
        if (delta.LengthSquared() > aimRange * aimRange)
        { PublishCombat(CombatStatus.Deferred, CombatReason.Conflict); return; }
        if (!CanWrite || !ledger.Active || context.SimulationTime >= ledger.Deadline || Resolve(request.Target) != enemy) return;
        actor.CursorPosition = actor.Position + delta;
        actor.SetInput(InputType.Aim, false, true);
        combatAim = true;
        if (delta.LengthSquared() > reach * reach || weapon.reloadTimer > 0 || weapon.hitting || weapon.Item.RequireAimToUse && weapon.hitPos < MathHelper.PiOver4 ||
            Math.Abs(delta.X) > 10 && Math.Sign(delta.X) != actor.AnimController.Dir)
        { PublishCombat(CombatStatus.Deferred, CombatReason.Conflict); return; }
        // A swing is a physics action. A second body can intercept it even when the
        // cursor points directly at the authorized target. Leave room for the wind-up.
        foreach (var other in Character.CharacterList)
        {
            if (other == actor || other == enemy || other.Removed || other.IsDead || !VisibleNow(other)) continue;
            if (OccupiedReach(actor.WorldPosition, enemy.WorldPosition, other.WorldPosition, reach) ||
                (!closing || other.AnimController.Collider.LinearVelocity.LengthSquared() > .25f) &&
                Vector2.DistanceSquared(actor.WorldPosition, other.WorldPosition) <= (reach + 48) * (reach + 48))
            {
                PublishCombat(CombatStatus.Deferred, CombatReason.OccupiedReach);
                return;
            }
        }
        if (!CanWrite || Resolve(request.Target) != enemy || !ledger.Begin(context.SimulationStep, context.SimulationTime)) return;
        actor.SetInput(InputType.Shoot, false, true);
        combatShoot = true;
        // MeleeWeapon.Use returns false even when it starts the physics swing.
        // hitting was false immediately above. This transition proves the swing, not a hit.
        if (!CanWrite || !ledger.Active || ledger.Last != request || Resolve(request.Target) != enemy ||
            context.SimulationTime >= ledger.Deadline) return;
        weapon.Item.UseItemComponent(weapon, dt, actor);
        if (!CanWrite || !ledger.Active || ledger.Last != request) return;
        bool used = weapon.hitting;
        if (used)
        {
            ledger.Confirm();
            PublishCombat(CombatStatus.Executed);
        }
        else PublishCombat(CombatStatus.Watching, CombatReason.Unconfirmed);
        if (request.Action == CombatAction.EngageOnce)
            PublishCombat(CombatStatus.Ended, used ? CombatReason.Completed : CombatReason.Unconfirmed);
    }
}
