using AdvancedAIFramework.API;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    public bool EnablePolicyCombat { get; init; }
    private bool policyFault, vanillaFault;
    private CombatSource source;
    private CombatLedger ledger;
    private SensorKind activeSensor;
    private ushort? selectedWeapon;
    private CombatRequestFeedback requestFeedback, lastTerminal;

    private void PublishCombat(CombatStatus status, CombatReason reason = CombatReason.None)
    {
        var policy = source == CombatSource.Policy;
        ushort? targetId = ledger.Last.NeedsEnemy ? ledger.Last.Target.EntityId :
            ledger.Last.Action == CombatAction.Resupply ? supplyStation?.ID : null;
        var result = new CombatRequestFeedback(source, policy ? ledger.Last.Sequence : 0, status, reason,
            policy ? targetId : null, policy ? ledger.Attempt : 0,
            policy ? ledger.Executed : 0, policy ? ledger.Deadline : deadline)
            { WeaponId = selectedWeapon ?? supplyGun?.Item.ID, Transferred = transferred, Sensor = activeSensor };
        if (result == requestFeedback) return;
        requestFeedback = result;
        RecordRestricted(result);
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
        ResetSupplies();
        activeSensor = SensorKind.None;
        selectedWeapon = null;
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
        if (fresh)
        {
            ResetSupplies();
            activeSensor = SensorKind.None;
            selectedWeapon = null;
        }
        ledger.Submit(request, deadline, context.SimulationTime);
        if (!ledger.Active) return;
        if (fresh) PublishCombat(CombatStatus.Accepted);
        if (context.SimulationTime >= ledger.Deadline) PublishCombat(CombatStatus.Ended, CombatReason.Expired);
        else if (!Authorized(request)) PublishCombat(CombatStatus.Unsupported, CombatReason.Unauthorized);
        else if (request.NeedsEnemy && Resolve(request.Target) == null)
            // Expired perception grants deliberately retire their entity reference. The host
            // should report loss of the authorized fix, including when the entity still exists.
            PublishCombat(CombatStatus.Ended, request.Authorization.HasValue ? CombatReason.SensorLost : CombatReason.InvalidTarget);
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
        // Supply travel keeps the navigator until the actual work point.
        if (policy && ledger.Last.Action == CombatAction.Resupply && Navigating(task.Motion))
        {
            PublishCombat(CombatStatus.Deferred, CombatReason.SeekingSupply);
            return;
        }
        bool climbing = actor.IsClimbing;
        bool busy = awaitingSupport || acted || actor.SelectedItem != null ||
            (!climbing && actor.SelectedSecondaryItem != null);
        if (HumanAIController.DisableCrewAI) inputBlock = InputBlock.Disabled;
        else if (!inputs.CombatAvailable(climbing ? selected?.ID : null)) inputBlock = InputBlock.Resources;
        else if (intent.Interaction != Interaction.None || busy || Progress.State == NavigationState.Clearing)
            inputBlock = InputBlock.Operation;
        else if (actor.AnimController.InWater || keepExternalCrouch || intent.Crouch)
            inputBlock = InputBlock.Posture;
        else if (climbing)
        {
            if (!policy || !EnableLadderFire || !ledger.Last.Attacking) inputBlock = InputBlock.Disabled;
            else inputBlock = LadderPermission();
        }
        else if (!CombatWindow(intent, Progress.State, !actor.AnimController.OnGround))
            inputBlock = InputBlock.Posture;
        if (inputBlock != InputBlock.None)
        {
            if (!policy) { CombatState = VanillaCombatState.Deferred; CombatTargetId = null; }
            PublishCombat(CombatStatus.Deferred, CombatReason.Conflict);
            return;
        }

        try
        {
            if (policy && ledger.Last.Action is CombatAction.TacticalReload or CombatAction.Resupply)
            {
                if (Grant(InputBehavior.Equipment)) ExecuteSupply();
            }
            else if (policy) Engage(human, dt, climbing);
            else if (Grant(InputBehavior.Vanilla))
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
            if (inputs.Action is InputBehavior.Aim or InputBehavior.Attack or InputBehavior.Vanilla &&
                Active.GetValueOrDefault(controller) == this && Owns && AgentRuntime.Registry.Authority())
            {
                combatAim = actor.IsKeyDown(InputType.Aim);
                combatShoot = actor.IsKeyDown(InputType.Shoot);
                // Character.Control runs after this prefix and forwards a held trigger to
                // EVERY shootable item. Keep the queued input, but do not fire again.
                if (policy && combatShoot) ReleaseKey(InputType.Shoot);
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

    internal readonly record struct MeleeOption(float Reach, float Priority, float Cooldown, bool RequiresAim, float Windup)
    {
        internal bool CanAim(float distanceSquared, bool closing)
        {
            float range = closing ? Reach + 60f : Reach;
            return distanceSquared <= range * range;
        }

        internal bool CanReplace(float distanceSquared, WeaponRank? best) =>
            distanceSquared <= Reach * Reach && Cooldown <= 0 && (!RequiresAim || Windup >= MathHelper.PiOver4) &&
            new WeaponRank(Priority).Beats(best);
    }

    private bool SwingBlocked(Character enemy, float reach, bool closing)
    {
        // A second body may intercept the swing. Check each candidate's own arc.
        foreach (var other in Character.CharacterList)
        {
            if (other == actor || other == enemy || other.Removed || other.IsDead || !VisibleNow(other)) continue;
            if (OccupiedReach(actor.WorldPosition, enemy.WorldPosition, other.WorldPosition, reach) ||
                (!closing || other.AnimController.Collider.LinearVelocity.LengthSquared() > .25f) &&
                Vector2.DistanceSquared(actor.WorldPosition, other.WorldPosition) <= (reach + 48) * (reach + 48))
                return true;
        }
        return false;
    }

    internal static bool Aligned(Vector2 toTarget, Vector2 forward)
    {
        // Limit both angular error while turning and lateral error at long range.
        float along = Vector2.Dot(toTarget, forward);
        float miss = MathF.Abs(toTarget.X * forward.Y - toTarget.Y * forward.X);
        return along > 0 && miss <= Math.Min(25f, along * .25f);
    }

    private CombatReason CheckFireLine(ItemComponent weapon, Character? enemy, Vector2 offset)
    {
        var item = weapon.Item;
        var muzzle = item.SimPosition;
        float angle = item.body.TransformedRotation;
        if (weapon is RangedWeapon gun)
            muzzle += gun.TransformedBarrelPos;
        else if (weapon is RepairTool tool)
        {
            muzzle += ConvertUnits.ToSimUnits(tool.TransformedBarrelPos);
            angle += MathHelper.ToRadians(tool.BarrelRotation);
        }
        // A direction travels parallel to the requested axis from the barrel.
        // The animation aims from the shoulder, above the character center.
        var target = enemy != null ? Submarine.GetRelativeSimPosition(item, enemy) :
            (ledger.Last.Aim == AimMode.Direction ? muzzle : actor.SimPosition) + ConvertUnits.ToSimUnits(offset);
        var delta = ConvertUnits.ToDisplayUnits(target - muzzle);
        var forward = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        if (!Aligned(delta, forward) || weapon is RepairTool beam && delta.LengthSquared() > beam.Range * beam.Range)
            return CombatReason.Conflict;

        var start = actor.AnimController.AimSourceSimPos;
        var end = muzzle + forward * Vector2.Dot(target - muzzle, forward);
        // Check the physical barrel and the projected shot, not just eye visibility.
        if (ledger.Last.Extended && weapon is RangedWeapon ranged)
        {
            if (item.Submarine != actor.Submarine || enemy != null && enemy.Submarine != actor.Submarine)
                return CombatReason.UnknownBallistics;
            if (HardLine(start, muzzle, null) != CombatReason.None) return CombatReason.MuzzleBlocked;
            ShotPath? path = null;
            if (OtherFrameOccupied(muzzle, end)) return CombatReason.OccupiedReach;
            return CheckShot(ranged, SelectedProjectile(ranged), enemy, muzzle, end, ref path);
        }
        var obstruction = CheckSegment(start, muzzle, enemy);
        return obstruction != CombatReason.None ? obstruction : CheckSegment(muzzle, end, enemy);
    }

    private CombatReason CheckSegment(Vector2 start, Vector2 end, Character? enemy)
    {
        if (Submarine.CheckVisibility(start, end) != null) return CombatReason.Occluded;
        foreach (var body in Submarine.PickBodies(start, end, actor.AnimController.LimbBodies,
                     Physics.CollisionCharacter, allowInsideFixture: true))
            if (body.UserData is Limb limb && limb.character != enemy && limb.character != actor)
                return CombatReason.OccupiedReach;
        return CombatReason.None;
    }

    private static bool NeedsCharge(ItemComponent weapon) =>
        weapon is RangedWeapon gun && gun.CurrentChargeTime < gun.MaxChargeTime;

    // FindProjectile is nonvirtual. A derived gun can hide it to select an ammo
    // slot or feed from an equipped pack. Cache the bound query for the gun's lifetime.
    private static readonly ConditionalWeakTable<RangedWeapon, Func<bool, Projectile?>> ProjectileQueries = new();

    private static Projectile? SelectedProjectile(RangedWeapon gun)
    {
        if (gun.GetType() == typeof(RangedWeapon)) return gun.FindProjectile(triggerOnUseOnContainers: false);
        var find = ProjectileQueries.GetValue(gun, static instance =>
        {
            var method = instance.GetType().GetMethod(nameof(RangedWeapon.FindProjectile), 0,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.ExactBinding, null, [typeof(bool)], null);
            if (method != null && typeof(Projectile).IsAssignableFrom(method.ReturnType))
                return method.CreateDelegate<Func<bool, Projectile?>>(instance);
            return instance.FindProjectile;
        });
        return find(false);
    }

    internal readonly record struct WeaponRank(float Priority, float DelaySeconds = 0)
    {
        // One second of preparation halves a positive rating. Never reward a
        // longer wait on a modded weapon with a non-positive rating.
        internal float Score => Priority > 0 ? Priority / (1f + DelaySeconds) : Priority;

        internal bool Beats(WeaponRank? other) => other is not { } current || Score > current.Score;

        // Native Equip raises the existing timer to a minimum, not by an additive delay.
        internal static float Cooldown(float timer, float reload, bool stored) =>
            Math.Max(timer, stored ? Math.Min(reload, 1f) : 0f);

        // Barrel rotation runs alongside cooldown. Charging starts only once
        // both have cleared, and any existing charge decays while waiting.
        internal static float GunDelay(float cooldown, float maximum, float current, float rotation = 0)
        {
            float wait = Math.Max(cooldown, rotation);
            return wait + Math.Max(0f, maximum - Math.Max(0f, current - wait));
        }

        private static float RotationRemaining(Item item, bool stored)
        {
            var hold = item.GetComponent<Holdable>();
            if (hold == null || hold.EquipRotationDegrees == 0) return 0f;
            return Math.Max(0f, hold.EquipRotationDuration - (stored ? 0f : hold.equipRotationTimer));
        }

        internal static float SwingDelay(float cooldown, bool requiresAim, float windup) =>
            cooldown + (requiresAim ? Math.Max(0f, MathHelper.PiOver4 - windup) / 3f : 0f);

        internal static WeaponRank Of(ItemComponent weapon, bool stored = false, bool reload = false) =>
            new(weapon.CombatPriority, weapon switch
            {
                RangedWeapon gun => GunDelay(reload ? ReloadWait(gun) : Cooldown(gun.ReloadTimer, gun.Reload, stored),
                    gun.MaxChargeTime, gun.CurrentChargeTime, RotationRemaining(gun.Item, stored)),
                RepairTool tool => RotationRemaining(tool.Item, stored),
                MeleeWeapon melee => SwingDelay(Cooldown(melee.reloadTimer, melee.Reload, stored),
                    melee.Item.RequireAimToUse, stored || melee.reloadTimer > 0 ? 0f : melee.hitPos),
                _ => 0f
            });
    }

    private bool Loaded(RangedWeapon gun) => gun.ProjectileCount > 0 && gun.HasRequiredContainedItems(actor, false) &&
        SelectedProjectile(gun) is { Item.Condition: > 0 };

    private bool UsableTool(RepairTool tool) =>
        tool is { CombatPriority: > 0, Range: > 0, DisallowUsingByCharacters: false } &&
        (tool.UsableIn == RepairTool.UseEnvironment.Both ||
         tool.UsableIn == (tool.Item.InWater ? RepairTool.UseEnvironment.Water : RepairTool.UseEnvironment.Air)) &&
        !tool.IsEmpty(actor);

    internal const float GunRange = 1000f;
    private static float SwingReach(MeleeWeapon melee) => Math.Clamp(melee.Range, 60f, 150f);

    private readonly record struct WeaponChoice(ItemComponent? Weapon, bool Aim, CombatReason Reason,
        InvSlotType Equip = InvSlotType.None, List<ReloadMove>? Reload = null);

    private WeaponChoice SelectWeapon(Character? enemy, Vector2 delta)
    {
        float distanceSquared = ledger.Last.Aim == AimMode.Direction
            ? ledger.Last.Distance * ledger.Last.Distance : delta.LengthSquared();
        bool gunsOnly = enemy == null || activeSensor != SensorKind.Visual || ledger.Last.AllowPenetration;
        ShotPath? estimate = null;
        bool closing = intent.Motion == Motion.Walk && Vector2.Dot(intent.Direction, delta) > 0;
        bool facing = Math.Abs(delta.X) <= 10 || Math.Sign(delta.X) == actor.AnimController.Dir;
        bool aim = false, swinging = false;
        var reason = CombatReason.NoWeapon;
        ItemComponent? weapon = null;
        WeaponRank? rightRank = null, leftRank = null, readyRank = null;
        var inventory = actor.Inventory;
        if (inventory == null) return new(null, false, CombatReason.NoWeapon);
        WeaponChoice reload = default;
        WeaponRank? reloadRank = null;
        var right = inventory.GetItemInLimbSlot(InvSlotType.RightHand);
        var left = inventory.GetItemInLimbSlot(InvSlotType.LeftHand);
        ConsiderHand(right);
        if (left != right) ConsiderHand(left);
        if (swinging) return new(null, aim, CombatReason.Conflict);

        bool shouldReload = reloadRank is { } candidate && candidate.Beats(rightRank) &&
            candidate.Beats(leftRank) && candidate.Beats(readyRank);
        if (shouldReload) Retain(reload.Weapon!, reloadRank!.Value);
        var upgrade = FindUpgrade(enemy, delta, closing, right, left, rightRank, leftRank, gunsOnly, estimate);
        if (upgrade.Weapon != null) return new(upgrade.Weapon, true, CombatReason.None, upgrade.Slot);
        return shouldReload ? reload : new(weapon, aim, reason);

        // Keep a usable equipped weapon through its own equip delay. The other
        // hand can still attack first, without a cycle of unequipping and rearming.
        void Retain(ItemComponent component, WeaponRank rank)
        {
            if (component.Item == right && rank.Beats(rightRank)) rightRank = rank;
            if (component.Item == left && rank.Beats(leftRank)) leftRank = rank;
        }

        void ConsiderHand(Item? item)
        {
            if (item == null) return;
            var melee = item.GetComponent<MeleeWeapon>();
            swinging |= melee is { hitting: true };
            if (item.Condition <= 0 || item.body == null) return;
            if (!gunsOnly && enemy != null && melee != null && (!melee.DisableWhenRangedWeaponEquipped ||
                right?.GetComponent<RangedWeapon>() == null && left?.GetComponent<RangedWeapon>() == null) &&
                melee.HasRequiredContainedItems(actor, false))
            {
                if (reason == CombatReason.NoWeapon) reason = CombatReason.Conflict;
                var option = new MeleeOption(SwingReach(melee), melee.CombatPriority,
                    melee.reloadTimer, item.RequireAimToUse, melee.hitPos);
                aim |= option.CanAim(distanceSquared, closing);
                if (distanceSquared <= option.Reach * option.Reach)
                {
                    if (SwingBlocked(enemy, option.Reach, closing)) reason = CombatReason.OccupiedReach;
                    else
                    {
                        var rank = WeaponRank.Of(melee);
                        Retain(melee, rank);
                        if (facing && !swinging && option.CanReplace(distanceSquared, readyRank))
                        {
                            weapon = melee;
                            readyRank = rank;
                        }
                    }
                }
            }
            if (item.GetComponent<RangedWeapon>() is { } gun)
            {
                if (ledger.Last.Extended && !WithinBarrelReach(gun, distanceSquared))
                {
                    reason = CombatReason.OutOfRange;
                    return;
                }
                if (Loaded(gun)) ConsiderFirearmOrTool(gun, GunRange, gun.ReloadTimer);
                else if (distanceSquared <= GunRange * GunRange && WithinBarrelReach(gun, distanceSquared))
                {
                    var rank = WeaponRank.Of(gun, reload: true);
                    if (rank.Beats(reloadRank) && PlanReload(gun) is { } moves)
                    {
                        if (ledger.Last.Extended)
                        {
                            var blocked = EstimateShot(gun, enemy, delta, ref estimate, moves);
                            if (blocked != CombatReason.None) { reason = blocked; return; }
                        }
                        reloadRank = rank;
                        reload = new(gun, true, CombatReason.Reloading, Reload: moves);
                    }
                }
            }
            if (!gunsOnly && item.GetComponent<RepairTool>() is { } tool && UsableTool(tool))
                ConsiderFirearmOrTool(tool, tool.CalculateReach(actor), 0);
        }

        void ConsiderFirearmOrTool(ItemComponent candidate, float reach, float cooldown)
        {
            if (reason == CombatReason.NoWeapon) reason = CombatReason.Conflict;
            if (distanceSquared > reach * reach) return;
            aim = true;
            var rank = WeaponRank.Of(candidate);
            bool readyNow = facing && !swinging && cooldown <= 0 && rank.Beats(readyRank);
            var blocked = readyNow ? CheckFireLine(candidate, enemy, delta) : CombatReason.Conflict;
            if (blocked != CombatReason.None)
            {
                if (ledger.Last.Extended && candidate is RangedWeapon gun)
                {
                    // A confirmed obstruction disqualifies this hand. While
                    // turning, use the same estimate as a stored gun.
                    if (blocked == CombatReason.Conflict) blocked = EstimateShot(gun, enemy, delta, ref estimate);
                    if (blocked == CombatReason.None) Retain(candidate, rank);
                }
                else if (WithinBarrelReach(candidate, distanceSquared)) Retain(candidate, rank);
                if (blocked is not (CombatReason.Conflict or CombatReason.None)) reason = blocked;
                return;
            }
            // An aligned gun can begin charging now. Compare it directly with
            // the other hand, even if that hand could shoot immediately.
            weapon = candidate;
            readyRank = rank;
            Retain(candidate, rank);
        }
    }

    private void Engage(HumanAIController human, float dt, bool climbing)
    {
        var request = ledger.Last;
        selectedWeapon = null;
        var enemy = request.NeedsEnemy ? Resolve(request.Target) : null;
        if (!Acquire()) return;
        if (actor.BothHandsDisabled || !actor.CanAim || !actor.CanInteract)
        { PublishCombat(CombatStatus.Deferred, CombatReason.Conflict); return; }
        var delta = enemy == null ? request.Delta(actor.WorldPosition) : enemy.WorldPosition - actor.WorldPosition;
        if (request.Extended && request.Aim != AimMode.Direction && !(delta.LengthSquared() is > 0 and <= GunRange * GunRange))
        { PublishCombat(CombatStatus.Deferred, CombatReason.OutOfRange); return; }
        var choice = climbing ? LadderWeapon(enemy,delta) : SelectWeapon(enemy, delta);
        var (weapon, aim, reason, equip, reload) = choice;
        selectedWeapon = weapon?.Item.ID;
        if (!aim) { PublishCombat(CombatStatus.Deferred, reason); return; }
        if (!CanWrite || !ledger.Active || ledger.Last != request || context.SimulationTime >= ledger.Deadline || request.NeedsEnemy && Resolve(request.Target) != enemy) return;
        if (equip != InvSlotType.None && weapon != null)
        {
            if (!Grant(InputBehavior.Equipment)) return;
            bool equipped = EquipWeapon(weapon.Item, equip);
            if (CanWrite && ledger.Active && ledger.Last == request)
                PublishCombat(CombatStatus.Deferred, equipped ? CombatReason.Equipping : CombatReason.Conflict);
            return;
        }
        if (reload != null && weapon is RangedWeapon gun)
        {
            if (!Grant(InputBehavior.Equipment)) return;
            bool loaded = ReloadGun(gun, reload);
            if (CanWrite && ledger.Active && ledger.Last == request)
                PublishCombat(CombatStatus.Deferred, loaded ? CombatReason.Reloading : CombatReason.Conflict);
            return;
        }
        if (climbing && !PreparePause((RangedWeapon)weapon!)) return;
        if (!Grant(weapon == null || climbing && !ladderReady ? InputBehavior.Aim : InputBehavior.Attack,
                weapon?.Item)) { pauseRequested = false; return; }
        actor.CursorPosition = (request.Aim == AimMode.Direction ? actor.AnimController.AimSourcePos : actor.Position) + delta;
        actor.SetInput(InputType.Aim, false, true);
        combatAim = true;
        if (weapon == null) { PublishCombat(CombatStatus.Deferred, reason); return; }
        if (climbing && !ladderReady)
        {
            PublishCombat(CombatStatus.Deferred, CombatReason.Conflict);
            return;
        }
        if ((climbing || request.Extended) && weapon is RangedWeapon ranged)
        {
            if (!Acquire())
            {
                ReleaseCombatInputs();
                return;
            }
            var blocked = !actor.HeldItems.Contains(ranged.Item) || ranged.Item.Condition <= 0 ||
                ranged.ReloadTimer > 0 || !Loaded(ranged) ? CombatReason.NoWeapon :
                CheckFireLine(ranged, enemy, delta);
            if (blocked != CombatReason.None)
            {
                if (climbing && blocked != CombatReason.Conflict) pauseRequested = false;
                PublishCombat(CombatStatus.Deferred, blocked);
                return;
            }
        }
        if (!CanWrite || !ledger.Active || ledger.Last != request || request.NeedsEnemy && Resolve(request.Target) != enemy ||
            context.SimulationTime >= ledger.Deadline) return;
        // Below MaxChargeTime native Use only requests another charge tick.
        // Reserve the single attempt for the actual trigger after warm-up.
        bool charging = NeedsCharge(weapon);
        if (climbing && (LadderPermission() != InputBlock.None || !pauseRequested)) { pauseRequested = false; return; }
        if (!charging && !ledger.Begin(context.SimulationStep, context.SimulationTime)) return;
        if (climbing) ladderPhase = LadderFirePhase.Firing;
        actor.SetInput(InputType.Shoot, false, true);
        combatShoot = true;
        bool used = weapon.Item.UseItemComponent(weapon, dt, actor);
        if (!CanWrite || !ledger.Active || ledger.Last != request) return;
        if (charging)
        {
            PublishCombat(CombatStatus.Watching);
            return;
        }
        // MeleeWeapon.Use returns false even when it starts a physics swing.
        if (weapon is MeleeWeapon swing) used = swing.hitting;
        if (used)
        {
            ledger.Confirm();
            PublishCombat(CombatStatus.Executed);
        }
        else PublishCombat(CombatStatus.Watching, CombatReason.Unconfirmed);
        if (request.Action == CombatAction.EngageOnce)
            PublishCombat(CombatStatus.Ended, used ? CombatReason.Completed : CombatReason.Unconfirmed);

        bool Acquire()
        {
            var failure = AcquireTarget(human, request, enemy);
            if (failure == CombatReason.None) return true;
            PublishCombat(failure == CombatReason.InvalidTarget ? CombatStatus.Ended : CombatStatus.Deferred, failure);
            return false;
        }
    }
}
