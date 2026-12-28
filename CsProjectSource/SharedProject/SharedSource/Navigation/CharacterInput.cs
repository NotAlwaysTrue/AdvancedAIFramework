using AdvancedAIFramework.API;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    // The stamp outlives an individual binding. A replacement cannot write again in the same tick.
    private sealed class Stamp
    {
        public long Round, Step, Generation;
        public bool Driven;
        public bool NativeAim, NativeShoot, NativeUse;
        public Item? NativeLadder;
        public bool Previous => Round == AgentRuntime.Metrics.RoundId && Step + 1 == AgentRuntime.Registry.Step;
        public bool Current => AgentRuntime.IsRunning && Round == AgentRuntime.Metrics.RoundId && Step == AgentRuntime.Registry.Step;
    }
    private static readonly ConditionalWeakTable<AIController, Stamp> Writes = new();
    private bool ownsMove, ownsDown, ownsCrouch, ownsUse;
    private Item? selected;

    private bool CanWrite => ControlAvailable && !returned && ready && generation != 0 && Staged && Able &&
        preparedStep == AgentRuntime.Registry.Step && context.SimulationStep == preparedStep &&
        (context.GroupId == null || context.ActivePlanId.HasValue && context.ActivePlanId == Progress.PlanId) &&
        task.Version == version &&
        (Navigating(task.Motion) ? StationValid : task.Goal?.ItemId is not { } id || LiveItem(id));

    private bool Claim(Stamp stamp)
    {
        if (!CanWrite || stamp.Current) return false;
        // HumanAIController clears held input on its next Update. When we take that
        // step instead, retire only the keys pressed by its immediately preceding update.
        if (stamp.Previous && stamp.Generation == 0 && controller is HumanAIController)
        {
            if (Navigating(task.Motion) && actor.IsClimbing && stamp.NativeLadder is { } ladder &&
                actor.SelectedSecondaryItem == ladder && LiveItem(ladder.ID) && TrackedItem(ladder.ID) == ladder)
                selected = ladder;
            if (stamp.NativeAim) ReleaseKey(InputType.Aim);
            if (stamp.NativeShoot) ReleaseKey(InputType.Shoot);
            if (stamp.NativeUse) ReleaseKey(InputType.Use);
        }
        stamp.NativeAim = stamp.NativeShoot = stamp.NativeUse = false;
        stamp.NativeLadder = null;
        stamp.Round = context.RoundId;
        stamp.Step = preparedStep;
        stamp.Generation = generation;
        stamp.Driven = false;
        owner = ControlOwner.Framework;
        return true;
    }

    private void Interact()
    {
        if (intent.Interaction != Interaction.HoldUse && ownsUse)
        { ReleaseKey(InputType.Use); ownsUse = false; }
        if (intent.Interaction == Interaction.None) return;
        if (intent.Interaction != Interaction.HoldUse && intent.Sequence <= lastSequence) return;
        if (Navigating(task.Motion) && intent.Interaction == Interaction.Select) acted = true;
        Report(ActionKind.Interaction,intent.Sequence,ActionStage.Requested,intent.Target);
        lastSequence = Math.Max(lastSequence, intent.Sequence);
        if (intent.Interaction == Interaction.Release)
        {
            bool matches = intent.Target == null || selected?.ID == intent.Target;
            if (matches)
            {
                if (Progress.State == NavigationState.Leaving && selected != null &&
                    actor.SelectedSecondaryItem == selected && actor.IsClimbing)
                    awaitingSupport = true;
                Deselect();
            }
            Report(ActionKind.Interaction,intent.Sequence,matches ? ActionStage.Completed : ActionStage.Rejected,intent.Target);
            return;
        }
        if (intent.Target is not { } id || !LiveItem(id) || !actor.CanInteract || !ValidateInteraction(id) ||
            !actor.CanInteractWith(TrackedItem(id), false) || !TrackedItem(id).IsInteractable(actor))
        { Report(ActionKind.Interaction,intent.Sequence,ActionStage.Rejected,intent.Target,"Access denied"); feedback = "denied"; if (ownsUse) { ReleaseKey(InputType.Use); ownsUse = false; } return; }
        Report(ActionKind.Interaction,intent.Sequence,ActionStage.Attempted,id);
        var item = TrackedItem(id);
        if (intent.Interaction == Interaction.HoldUse)
        {
            if (actor.SelectedItem == item || actor.SelectedSecondaryItem == item)
            { actor.SetInput(InputType.Use, false, true); ownsUse = true;
              Report(ActionKind.Interaction,intent.Sequence,ActionStage.Working,id); }
            else
            {
                if (ownsUse) { ReleaseKey(InputType.Use); ownsUse = false; }
                Report(ActionKind.Interaction,intent.Sequence,ActionStage.Rejected,id,"Item not selected");
            }
            return;
        }
        Attempts++;
        bool select = intent.Interaction == Interaction.Select;
        bool alreadySelected = actor.SelectedItem == item || actor.SelectedSecondaryItem == item;
        bool ok = item.TryInteract(actor, forceSelectKey: select, forceUseKey: !select);
        if (!CanWrite) return;
        if (!alreadySelected && (actor.SelectedItem == item || actor.SelectedSecondaryItem == item)) selected = item;
        Report(ActionKind.Interaction,intent.Sequence,ok || selected == item ? ActionStage.Completed : ActionStage.Rejected,id);
        feedback = selected == item ? "selected" : ok ? "attempted" : "rejected";
    }

    private void Drive(float dt)
    {
        var anim = actor.AnimController;
        var d = intent.Direction;
        switch (intent.Motion)
        {
            case Motion.Stop: d = Vector2.Zero; break;
            case Motion.Walk when !anim.CanWalk: d = Vector2.Zero; break;
            case Motion.Swim when !anim.InWater: d = Vector2.Zero; break;
            case Motion.Climb:
                d = actor.CanClimb && actor.IsClimbing && intent.Target is { } id && LiveItem(id) &&
                    actor.SelectedSecondaryItem == TrackedItem(id) ? new Vector2(0, Math.Sign(d.Y)) : Vector2.Zero;
                break;
            case Motion.Drop: d.Y = -1; break;
        }
        bool paused = (pauseRequested || pausedLadder != null) && CommitPause(dt);
        if (inputBlock == InputBlock.Budget && ladderPhase == LadderFirePhase.None)
            ladderPhase = LadderFirePhase.Cooldown;
        if (paused) d = Vector2.Zero;
        if (!anim.InWater && anim is HumanoidAnimController human)
        {
            // In simple physics UpdateAnim returns before ticking its swim-to-walk latch.
            // Let the native collider and rotation code handle the resulting dry posture.
            if (intent.Motion == Motion.Walk && human.SimplePhysicsEnabled && human.swimming &&
                human.OnGround && human.CanWalk && actor.CanMove && !human.Frozen &&
                human.Anim == AnimController.Animation.None && !human.AnimationTestPose)
            {
                human.swimmingStateLockTimer -= dt;
                if (human.swimmingStateLockTimer <= 0)
                {
                    human.swimming = false;
                    human.swimmingStateLockTimer = .5f;
                }
            }
            if (inputs.AimFacing && combatAim && Math.Abs(actor.CursorPosition.X - actor.Position.X) > 10)
                human.TargetDir = actor.CursorPosition.X > actor.Position.X ? Direction.Right : Direction.Left;
            else if (Math.Abs(d.X) > .1f && inputs.TrySteer()) human.TargetDir = d.X > 0 ? Direction.Right : Direction.Left;
            if ((inputs.Movement & InputResource.Crouch) != 0)
            {
                human.Crouching = intent.Crouch;
                ownsCrouch = intent.Crouch;
            }
        }
        anim.IgnorePlatforms = ownsDown = intent.Motion == Motion.Drop ||
            (actor.IsClimbing && selected != null && actor.SelectedSecondaryItem == selected);
        anim.TargetMovement = actor.ApplyMovementLimits(d, anim.GetCurrentSpeed(intent.Run && actor.CanRun));
        RecordInputs(paused);
        ownsMove = true;
        Commands++;
        LastExecutedPlanId = context.ActivePlanId;
        LastExecutionStep = context.SimulationStep;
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
        ReleaseCombatInputs();
        CombatTargetId = null;
        if (CombatState != VanillaCombatState.Faulted) CombatState = VanillaCombatState.Disabled;
        if (Owns && AgentRuntime.Registry.Authority() && Active.GetValueOrDefault(controller) == this)
        {
            var anim = actor.AnimController;
            // Animation can normalize or clamp our command between writes. Ownership
            // is established by the binding, authority and controller checks above.
            if (ownsMove) anim.TargetMovement = Vector2.Zero;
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
        LogWrite("release");
    }

    private void LogWrite(string stage)
    {
        if (Trace == null || actor.Removed) return;
        var anim = actor.AnimController;
        Trace($"step={AgentRuntime.Registry.Step} group={context.GroupId} binding={context.Id} episode={context.EpisodeId} " +
            $"actor={actor.ID} plan={context.ActivePlanId} station={Progress.Station} lease={Progress.ReservationVersion} " +
            $"epoch={epoch} owner={owner} source={source} seq={requestFeedback.Sequence} target={requestFeedback.TargetId} deadline={requestFeedback.Deadline} " +
            $"attempt={requestFeedback.LastAttemptStep} executed={requestFeedback.LastExecutedStep} aim={combatAim} shoot={combatShoot} result={requestFeedback.Status} conflict={requestFeedback.Reason} " +
            $"generation={Progress.Generation} request={Progress.Request} node={Progress.Node} object={Progress.ObjectId} " +
            $"passage={Progress.PassageId} state={Progress.State} writer={stage} vanilla={stage == "vanilla"} " +
            $"motion={intent.Motion} move={anim.TargetMovement} crouch={(anim as HumanoidAnimController)?.Crouching} " +
            $"drop={anim.IgnorePlatforms} use={actor.IsKeyDown(InputType.Use)} selected={actor.SelectedSecondaryItem?.ID ?? actor.SelectedItem?.ID} " +
            $"inputBlock={inputBlock} mask={(int)inputs.Granted} conflictMask={(int)inputs.Conflict} ladderPhase={ladderPhase} " +
            $"attempts={Attempts} feedback={feedback} reason={Progress.Reason} combat={CombatState} enemy={CombatTargetId}");
    }

    private void FailControl(Exception error)
    {
        fault = true;
        Progress = Progress with { State = NavigationState.Failed, Reason = error.Message };
        OnActionInvalidated();
        AgentRuntime.Registry.Log?.Invoke($"#{context.Id} {error.Message}");
    }

    // A player can take and return control between two simulation samples.
    // Stop the prepared write immediately and retire this generation's route
    // on the next authorized step, outside the game's controller reset.
    private long resetGeneration;

    // Fish walking reapplies the horizontal stance every animation step, including
    // on remote pets between server snapshots.
    [HarmonyPatch(typeof(FishAnimController), "UpdateAnim")]
    private static class ShaftPosture
    {
        static void Postfix(FishAnimController __instance, float __0)
        {
            if (__0 <= 0 || __instance.InWater ||
                __instance.Character.AIController is not EnemyAIController { PetBehavior: not null } ai ||
                __instance.CurrentGroundedParams is not { } walk) return;
            var collider = __instance.Collider;
            var actor = __instance.Character;
#if CLIENT
            if (GameMain.NetworkMember is { IsClient:true })
            {
                // IgnorePlatforms comes from the server's character state. Do not
                // run navigation, change input or move the remote character here.
                if (!__instance.IgnorePlatforms || actor == Character.Controlled || actor.IsPlayer ||
                    actor.CanClimb || !actor.CanMove || actor.IsRagdolled || actor.IsIncapacitated ||
                    collider.LinearVelocity.Y >= 0 || actor.CurrentHull is not { } room) return;
                foreach (var gap in room.ConnectedGaps)
                {
                    if (gap is { Removed:false, IsDisabled:false, IsRoomToRoom:true,
                        ConnectedDoor: { IsHorizontal:true, CanBeTraversed:true } } &&
                        gap.Submarine == actor.Submarine && Align(gap,remote:true)) return;
                }
                return;
            }
#endif
            if (!Active.TryGetValue(ai,out var a) || !a.profile.CanDescendShaft ||
                !a.ownsDown || a.intent.Motion != Motion.Drop || !a.Able || !a.Owns ||
                !Writes.TryGetValue(ai,out var stamp) || !stamp.Current || !stamp.Driven ||
                stamp.Generation == 0 || stamp.Generation != a.generation || a.route.IsDefaultOrEmpty ||
                a.Progress.Node >= a.route.Length || a.route[a.Progress.Node].Node is not { Action:RouteAction.Drop } node ||
                (node.Tags & RouteTag.Climb) == 0) return;
            foreach (var passage in a.passages)
            {
                if (passage.Node < a.Progress.Node || Entity.FindEntityByID(passage.Id) is not Item item ||
                    item.Submarine != a.actor.Submarine || item.GetComponent<Barotrauma.Items.Components.Door>() is not
                        { IsHorizontal:true, CanBeTraversed:true, LinkedGap: { IsRoomToRoom:true } gap }) continue;
                if (Align(gap)) return;
            }

            bool Align(Gap gap,bool remote=false)
            {
                var offset = actor.Position-gap.Position;
                var size = FarseerPhysics.ConvertUnits.ToDisplayUnits(collider.GetSize());
                float center = FarseerPhysics.ConvertUnits.ToDisplayUnits(__instance.ColliderHeightFromFloor)+size.Y/2;
                if (Math.Abs(offset.X)+size.X/2 >= gap.Size/2 || offset.Y < 0 ||
                    offset.Y > center+gap.Rect.Height) return false;
                float width = 2*collider.Radius+collider.Height*Math.Abs(MathF.Sin(walk.ColliderStandAngleInRadians));
                if (collider.Height <= 0 || FarseerPhysics.ConvertUnits.ToDisplayUnits(width) < gap.Size) return false;
                collider.FarseerBody.FixedRotation = false;
                // A client can still face the opposite way when the first drop
                // update arrives. Catch up in the remaining approach to the lip.
                float limit = remote ? 20 : 8;
                collider.AngularVelocity = Math.Clamp(MathUtils.GetShortestAngle(collider.Rotation,0)/__0,-limit,limit);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(HumanAIController), nameof(HumanAIController.Reset))]
    private static class ControllerResetPatch
    {
        static void Postfix(HumanAIController __instance)
        {
            if (!Active.TryGetValue(__instance,out var agent) || !agent.actor.IsOnPlayerTeam ||
                agent.generation == 0 || agent.task.Motion != Motion.Navigate) return;
            agent.ready = false;
            agent.resetGeneration = agent.generation;
        }
    }

    [HarmonyPatch(typeof(Character), nameof(Character.Control), typeof(float), typeof(Camera))]
    private static class InputPatch
    {
        static void Prefix(Character __instance, float __0)
        {
            if (__instance.AIController is not { } ai || !Active.TryGetValue(ai, out var a) || a.actor != __instance) return;
            try
            {
                if (!a.Claim(Writes.GetOrCreateValue(ai))) return;
                a.PlanInputs();
                if (!a.keepExternalCrouch && (a.ownsCrouch || a.intent.Crouch))
                {
                    a.actor.SetInput(InputType.Crouch, false, a.intent.Crouch);
                    a.ownsCrouch = a.intent.Crouch;
                }
                if (!a.CanWrite) return;
                if (a.operate || a.intent.Interaction == Interaction.None) a.Interact();
                else if (a.ownsUse) { a.ReleaseKey(InputType.Use); a.ownsUse = false; }
                if (!a.CanWrite) return;
                if (a.executing != null) a.ExecuteCustom(__0);
                else
                {
                    a.PrepareCombat(__0);
                    if (a.CanWrite) a.RecordCombat();
                }
                a.LogWrite("input");
            }
            catch (Exception ex) { a.FailControl(ex); }
        }
    }

    // Replace the virtual call at its caller so other mods' controller postfixes cannot run on an AAF tick.
    [HarmonyPatch(typeof(AICharacter), nameof(AICharacter.Update), typeof(float), typeof(Camera))]
    private static class ControllerPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var update = AccessTools.Method(typeof(AIController), nameof(AIController.Update), [typeof(float)]);
            var dispatch = AccessTools.Method(typeof(ControllerPatch), nameof(Dispatch));
            int replaced = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(update))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = dispatch;
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced != 1) throw new InvalidOperationException($"Expected one AI controller update, found {replaced}.");
        }

        private static void Dispatch(AIController ai, float dt)
        {
            if (!AgentRuntime.IsRunning) { ai.Update(dt); return; }
            var stamp = Writes.GetOrCreateValue(ai);
            Active.TryGetValue(ai, out var a);
            if (!stamp.Current)
            {
                if (a == null || !a.Claim(stamp))
                {
                    // Mark before invoking native code. Its callbacks can replace the binding.
                    var character = a?.actor;
                    bool capture = character != null && ai is HumanAIController && a!.Owns && AgentRuntime.Registry.Authority();
                    bool previous = stamp.Previous && stamp.Generation == 0;
                    bool aim = capture && (previous && stamp.NativeAim || !character!.IsKeyDown(InputType.Aim));
                    bool shoot = capture && (previous && stamp.NativeShoot || !character!.IsKeyDown(InputType.Shoot));
                    bool use = capture && (previous && stamp.NativeUse || !character!.IsKeyDown(InputType.Use));
                    stamp.NativeAim = stamp.NativeShoot = stamp.NativeUse = false;
                    stamp.NativeLadder = null;
                    stamp.Round = AgentRuntime.Metrics.RoundId;
                    stamp.Step = AgentRuntime.Registry.Step;
                    stamp.Generation = 0;
                    stamp.Driven = true;
                    ai.Update(dt);
                    if (a != null && Active.GetValueOrDefault(ai) == a)
                    {
                        if (capture && a.Owns && AgentRuntime.Registry.Authority())
                        {
                            if (a.actor.IsClimbing) stamp.NativeLadder = a.actor.SelectedSecondaryItem;
                            stamp.NativeAim = aim && a.actor.IsKeyDown(InputType.Aim);
                            stamp.NativeShoot = shoot && a.actor.IsKeyDown(InputType.Shoot);
                            stamp.NativeUse = use && a.actor.IsKeyDown(InputType.Use);
                        }
                        if (a.yieldedEnemy != null) a.RecordCombat();
                        a.LogWrite("vanilla");
                    }
                    return;
                }
                a.PlanInputs(missing:true);
                if (a.executing is { } run)
                    a.PublishCustom(run,CustomActionStatus.Deferred,CustomActionReason.MissingPhase);
                else if (a.source == CombatSource.Vanilla || a.ledger.Active)
                    a.PublishCombat(CombatStatus.Deferred, CombatReason.MissingInputPhase);
            }
            if (a == null) return;
            if (stamp.Driven || stamp.Generation != a.generation || !a.CanWrite) return;
            stamp.Driven = true;
            try
            {
                if (a.yieldedEnemy != null)
                {
                    a.ready = false;
                    a.LogWrite("yield");
                    return;
                }
                if (a.stepKey != a.InputKey) return;
                a.Drive(dt);
                if (a.CanWrite && a.operate && a.Progress.State == NavigationState.Clearing) a.ApplyClearance(dt);
                a.ready = false;
                a.LogWrite("AAF");
            }
            catch (Exception ex) { a.FailControl(ex); }
        }
    }
}
