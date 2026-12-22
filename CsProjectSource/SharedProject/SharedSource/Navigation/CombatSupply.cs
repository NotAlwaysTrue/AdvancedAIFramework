using System.Collections.Immutable;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    private RangedWeapon? supplyGun;
    private Item? supplyStation;
    private int transferred;

    private void ResetSupplies()
    {
        supplyGun = null;
        supplyStation = null;
        transferred = 0;
    }

    private bool FitsAmmo(RangedWeapon gun, Item item, int slot = -1)
    {
        if (!ProvidesProjectile(gun, item) || !AvailableSupply(item) ||
            !gun.RequiredItems.TryGetValue(RelatedItem.RelationType.Contained, out var requirements)) return false;
        var target = gun.Item.OwnInventory;
        foreach (var requirement in requirements)
        {
            if (!MatchesSupply(requirement, item)) continue;
            if (slot >= 0 && requirement.TargetSlot >= 0 && slot != requirement.TargetSlot) continue;
            int index = slot >= 0 ? slot : requirement.TargetSlot;
            if (index < 0 ? target.Container.CanBeContained(item) : target.Container.CanBeContained(item, index))
                return true;
        }
        return false;
    }

    private ImmutableArray<FirearmState> ObserveFirearms()
    {
        ImmutableArray<FirearmState>.Builder? result = null;
        foreach (var item in actor.HeldItems)
        {
            if (item.GetComponent<RangedWeapon>() is not { ProjectileCount: > 0 } gun ||
                item.OwnInventory is not { } target || item.Condition <= 0) continue;
            int rounds = 0, spares = 0;
            float? magazine = null;
            foreach (var part in target.AllItems)
            {
                if (part.GetComponent<Projectile>() is { } projectile && gun.IsSuitableProjectile(projectile))
                {
                    if (part.Condition > 0) rounds++;
                }
                else if (part.OwnInventory != null && ProvidesProjectile(gun, part))
                    magazine = part.ConditionPercentage;
            }
            foreach (var spare in CarriedSupplies())
                if (FitsAmmo(gun, spare)) spares++;
            (result ??= ImmutableArray.CreateBuilder<FirearmState>()).Add(new(item.ID, new(rounds, magazine), spares));
        }
        return result?.ToImmutable() ?? [];
    }

    // Pin the actual component for the whole request, including the trip to a locker.
    private bool SelectSupplyGun()
    {
        if (supplyGun == null)
        {
            foreach (var item in actor.HeldItems)
            {
                if (ledger.Last.WeaponId is ushort id && item.ID != id) continue;
                if (item.Condition > 0 && item.GetComponent<RangedWeapon>() is { ProjectileCount: > 0 } gun &&
                    item.OwnInventory is { Container.DrawInventory: true } &&
                    gun.RequiredItems.ContainsKey(RelatedItem.RelationType.Contained) &&
                    (supplyGun == null || gun.CombatPriority > supplyGun.CombatPriority)) supplyGun = gun;
            }
        }
        if (supplyGun?.Item is { Removed: false, Condition: > 0 } chosen && actor.HeldItems.Contains(chosen) &&
            ReferenceEquals(Entity.FindEntityByID(chosen.ID), chosen)) return true;
        PublishCombat(CombatStatus.Ended, CombatReason.NoWeapon);
        return false;
    }

    // Preserve the selected ammunition type and all attachments. A partial
    // magazine may only be exchanged for a strictly fuller one of the same type.
    private List<ReloadMove>? TacticalMoves(RangedWeapon gun, out CombatReason reason)
    {
        reason = CombatReason.NoSupply;
        if (!Loaded(gun)) return PlanReload(gun);
        var target = gun.Item.OwnInventory;
        if (SelectedProjectile(gun)?.Item is not { } round) return null;
        var current = round.ParentInventory == target ? round : round.Container;
        if (current?.ParentInventory != target) return null;
        int slot = target.FindIndex(current);
        bool magazine = current != round;
        if (magazine ? current.IsFullCondition : !target.CanBePut(current))
        {
            reason = CombatReason.AlreadyLoaded;
            return null;
        }
        ReloadMove? best = null;
        foreach (var spare in CarriedSupplies())
        {
            if (spare.Prefab != current.Prefab) continue;
            if (!magazine)
            {
                int next = target.FindAllowedSlot(spare);
                if (next >= 0 && FitsAmmo(gun, spare, next)) return [new(spare, next, null, false, true)];
                continue;
            }
            if (spare.ConditionPercentage <= (best?.Supply.ConditionPercentage ?? current.ConditionPercentage) ||
                !FitsAmmo(gun, spare, slot)) continue;
            if (Exchange(target, slot, spare, current, true) is { } move) best = move;
            else reason = CombatReason.NoSpace;
        }
        return best is { } exchange ? [exchange] : null;
    }

    private bool SupplyAccess(Item item) =>
        Usable(item) && item.Submarine is { } sub && sub == actor.Submarine && actor.IsOnFriendlyTeam(sub.TeamID) &&
        !item.HasTag(Tags.DontTakeItems) && !item.HasTag(Tags.DontTakeItemsUnlessEmergency) &&
        item.IsInteractable(actor) && CarriedStorage(item) is { Container.DrawInventory: true, Container.CanBeSelected: true } storage &&
        storage.Container.HasRequiredItems(actor, false);

    private Item? Stock(Item station)
    {
        foreach (var item in station.OwnInventory.AllItems)
            if ((!actor.IsOnPlayerTeam || !item.Illegitimate) && FitsAmmo(supplyGun!, item)) return item;
        return null;
    }

    private Item? FindStation()
    {
        if (ledger.Last.SupplyId is ushort id)
            return LiveItem(id) && tracked[id].Location.Matches(id) ? TrackedItem(id) : null;

        Item? closest = null;
        float best = float.PositiveInfinity;
        foreach (var item in Item.ContainerItems)
        {
            if (item.ParentInventory != null || !item.HasTag(Tags.FallbackLocker) || !SupplyAccess(item) ||
                tracked.TryGetValue(item.ID, out var existing) && !existing.Location.Matches(item.ID)) continue;
            float distance = Vector2.DistanceSquared(item.WorldPosition, actor.WorldPosition);
            if (distance >= best || Stock(item) == null) continue;
            closest = item;
            best = distance;
        }
        if (closest != null) TrackItem(closest);
        return closest;
    }

    private bool InSupplyRange(Item station) => actor.CanInteractWith(station, checkLinked: false) &&
        actor.CanSeeTarget(station) && actor.CanAccessInventory(station.OwnInventory);

    private Inventory? ReserveSpace(Item spare)
    {
        if (actor.Inventory.CanBePut(spare, InvSlotType.Any)) return actor.Inventory;
        foreach (var bag in SupplyBags())
            if (bag.Container.Item.HasTag("mobilecontainer".ToIdentifier()) && bag.CanBePut(spare)) return bag;
        return null;
    }

    // Only an explicit, resource-free Stop grants the request its own route.
    // Route generation, collision checks and cancellation use the normal navigator.
    private Intent SupplyMovement()
    {
        if (!EnablePolicyCombat || policyFault || controller is not HumanAIController ||
            HumanAIController.DisableCrewAI || !SelectSupplyGun()) return Stop;
        // Retain the destination while walking. Only an automatic request may
        // choose another locker after a shortage or a change of access.
        if (supplyStation is { } previous && ledger.Last.SupplyId == null &&
            (!ValidStation(previous) || Stock(previous) == null)) supplyStation = null;
        supplyStation ??= FindStation();
        if (supplyStation is not { } station || !ValidStation(station) ||
            ledger.Last.SupplyId.HasValue && Stock(station) == null)
        {
            PublishCombat(CombatStatus.Ended, CombatReason.NoSupply);
            return Stop;
        }
        if (!actor.IsClimbing && actor.AnimController.OnGround && InSupplyRange(station)) return Stop;
        return new Intent(version, Motion.Navigate, default)
        {
            Goal = new NavigationGoal(station.Position, ledger.Last.Sequence, station.ID)
                { SubmarineId = station.Submarine.ID }
        };
    }

    private bool ValidStation(Item station) => tracked.TryGetValue(station.ID, out var entry) &&
        ReferenceEquals(entry.Location.Item, station) && entry.Location.Matches(station.ID) && SupplyAccess(station);

    private void ExecuteSupply()
    {
        var request = ledger.Last;
        if (actor.BothHandsDisabled || !actor.CanInteract || actor.Inventory.Locked)
        { PublishCombat(CombatStatus.Deferred, CombatReason.Conflict); return; }
        if (!SelectSupplyGun()) return;
        var gun = supplyGun!;
        bool collecting = request.Action == CombatAction.Resupply;
        int count;
        if (collecting)
        {
            if (supplyStation is not { } station || !ValidStation(station) || !InSupplyRange(station)) return;
            if (Stock(station) is not { } spare)
            { PublishCombat(CombatStatus.Ended, CombatReason.NoSupply); return; }
            if (ReserveSpace(spare) is not { } destination)
            { PublishCombat(CombatStatus.Ended, CombatReason.NoSpace); return; }
            if (!ledger.Begin(context.SimulationStep, context.SimulationTime)) return;
            if (!destination.TryPutItem(spare, actor, [InvSlotType.Any]) || spare.ParentInventory != destination)
            { PublishCombat(CombatStatus.Ended, CombatReason.Unconfirmed); return; }
            count = 1;
        }
        else
        {
            if (!actor.CanAccessInventory(gun.Item.OwnInventory))
            { PublishCombat(CombatStatus.Deferred, CombatReason.Conflict); return; }
            if (TacticalMoves(gun, out var reason) is not { } moves)
            {
                PublishCombat(CombatStatus.Ended, transferred > 0 ? CombatReason.Completed : reason);
                return;
            }
            if (!ledger.Begin(context.SimulationStep, context.SimulationTime)) return;
            if (!ReloadGun(gun, moves))
            { PublishCombat(CombatStatus.Ended, CombatReason.Unconfirmed); return; }
            count = moves.Count;
        }
        if (!CanWrite || !ledger.Active || ledger.Last != request) return;
        transferred += count;
        ledger.Confirm();
        PublishCombat(CombatStatus.Executed, collecting ? CombatReason.Resupplying : CombatReason.Reloading);
        if (collecting && transferred >= request.Amount) PublishCombat(CombatStatus.Ended, CombatReason.Completed);
    }
}
