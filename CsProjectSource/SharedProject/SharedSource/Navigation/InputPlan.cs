using AdvancedAIFramework.API;
using Barotrauma;
using R = AdvancedAIFramework.Navigation.InputResource;
using B = AdvancedAIFramework.Navigation.InputBehavior;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    private readonly record struct StepKey(long Step, long Epoch, long Generation, long? Plan,
        long RouteRevision, long Sequence, long CustomRegistration);

    // Kept on the bound agent only. Stamp and CanWrite also check round, binding and owner.
    private StepKey InputKey
    {
        get
        {
            // Keep the command's identity through Drive even if Tick completed the instance.
            var custom = allowedActions.IsEmpty ? null : pending?.Action.Custom;
            return new(context.SimulationStep,epoch,generation,context.ActivePlanId,routeRevision,
                source == CombatSource.Policy ? ledger.Last.Sequence : custom?.Sequence ?? 0,
                custom?.Action.RegistrationId ?? 0);
        }
    }
    private StepKey stepKey;
    private InputArbiter inputs;
    private InputBlock inputBlock;
    private bool operate, pauseRequested, keepExternalCrouch;
    public InputDecision LastInput { get; private set; }

    private void BeginInputStep()
    {
        stepKey = default;
        pauseRequested = operate = false;
        if (pausedLadder == null) ladderPhase = LadderFirePhase.None;
        if (!actor.IsClimbing && (pausedLadder != null || EnableLadderFire))
        {
            if (pausedLadder != null) EndLadderPause();
            if (actor.AnimController.OnGround || actor.AnimController.InWater)
                LadderVisits.Remove(actor);
        }
    }

    private R ExternalInputs()
    {
        R mask = R.None;
        if (actor.IsKeyDown(InputType.Aim)) mask |= R.Aim | R.Cursor | R.Facing;
        if (actor.IsKeyDown(InputType.Shoot)) mask |= R.Shoot;
        if (!ownsUse && actor.IsKeyDown(InputType.Use)) mask |= R.Use;
        if (!ownsCrouch && actor.IsKeyDown(InputType.Crouch)) mask |= R.Crouch;
        if (actor.SelectedItem is { } primary && primary != selected) mask |= R.PrimarySelection;
        if (actor.SelectedSecondaryItem is { } secondary && secondary != selected) mask |= R.SecondarySelection;
        return mask;
    }

    private void PlanInputs(bool missing = false)
    {
        stepKey = InputKey;
        inputBlock = missing ? InputBlock.MissingPhase : InputBlock.None;
        var external = ExternalInputs();
        keepExternalCrouch = (external & R.Crouch) != 0;
        inputs = new(external);
        bool interaction = intent.Interaction != Interaction.None;
        inputs.Navigate((intent.Crouch || ownsCrouch) && !keepExternalCrouch, !interaction && actor.IsClimbing ?
            actor.SelectedSecondaryItem?.ID : null);
        if (!missing && (interaction || Progress.State == NavigationState.Clearing))
        {
            var release = R.None;
            if (intent.Interaction == Interaction.Release && selected != null)
            {
                if (actor.SelectedItem == selected) release |= R.PrimarySelection;
                if (actor.SelectedSecondaryItem == selected) release |= R.SecondarySelection;
            }
            operate = inputs.Operate(interaction ? B.Interaction : B.Clearance, release);
            if (!operate) inputBlock = InputBlock.Resources;
        }
    }

    private bool Grant(B action, Item? item = null)
    {
        if (!CanWrite || stepKey != InputKey) { inputBlock = InputBlock.LostAuthority; return false; }
        R hands = R.None;
        if (item != null && actor.Inventory is { } inventory)
        {
            if (inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == item) hands |= R.LeftHand;
            if (inventory.GetItemInLimbSlot(InvSlotType.RightHand) == item) hands |= R.RightHand;
        }
        if (inputs.TryAction(action,hands == 0 ? R.Hands : hands, pauseRequested ? selected?.ID : null)) return true;
        inputBlock = InputBlock.Resources;
        PublishCombat(CombatStatus.Deferred,CombatReason.Conflict);
        return false;
    }

    private void RecordInputs(bool stopped)
    {
        var owner = inputs.Action != B.None ? inputs.Action : operate ?
            (intent.Interaction != Interaction.None ? B.Interaction : B.Clearance) : B.Navigation;
        LastInput = new(stepKey.Step,stepKey.Generation,stepKey.Plan,stepKey.Sequence,owner,
            inputs.Blocker,inputs.Granted,inputs.Conflict,inputBlock,ladderPhase,stopped)
        {
            External = inputs.External, Navigation = inputs.Movement,
            Operation = inputs.Operation, Action = inputs.ActionWrites
        };
    }
}
