using Barotrauma;
using Barotrauma.Items.Components;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    private static ItemInventory? CarriedStorage(Item item) =>
        item.OwnInventory is { Locked: false } storage &&
        item.GetComponent<RangedWeapon>() == null && item.GetComponent<MeleeWeapon>() == null &&
        item.GetComponent<RepairTool>() == null && item.GetComponent<Projectile>() == null
            ? storage : null;

    // Reloading overlaps any remaining shot or draw cooldown. Keep the timer on the
    // actual gun so a renewed request, hand swap or change of target cannot skip it.
    private static float ReloadWait(RangedWeapon gun) => Math.Max(gun.ReloadTimer, gun.Reload);

    private readonly record struct ReloadMove(Item Supply, int Slot, Item? Spent, bool Swap, bool ProvidesProjectile);

    // Only missing contained requirements authorize an inventory change. In
    // particular, a selector returning null on an otherwise loaded mod gun does
    // not authorize replacing its contents or changing its selected ammo type.
    private List<ReloadMove>? PlanReload(RangedWeapon gun)
    {
        if (gun.ProjectileCount <= 0 || actor.Inventory.Locked ||
            gun.Item.OwnInventory is not { Locked: false, Container.DrawInventory: true } target ||
            !gun.RequiredItems.TryGetValue(RelatedItem.RelationType.Contained, out var requirements) ||
            !actor.CanAccessInventory(target)) return null;

        List<ReloadMove>? moves = null;
        bool hasProjectile = SelectedProjectile(gun) is { Item.Condition: > 0 } selected &&
            selected.Item.Container is not { Condition: <= 0 };
        foreach (var requirement in requirements)
        {
            if (requirement.CheckRequirements(actor, gun.Item)) continue;
            if (requirement.RequireEmpty || FindSupply(gun, requirement, moves) is not { } move) return null;
            hasProjectile |= move.ProvidesProjectile;
            (moves ??= new()).Add(move);
        }
        return hasProjectile ? moves : null;
    }

    private IEnumerable<ItemInventory> SupplyBags()
    {
        foreach (var item in actor.Inventory.AllItems)
            if (!item.Removed && CarriedStorage(item) is { Container.DrawInventory: true } storage &&
                !item.HasTag(Tags.MobileRadio) && !item.HasTag("handheldammo".ToIdentifier()) &&
                actor.CanAccessInventory(storage)) yield return storage;
    }

    private IEnumerable<Item> CarriedSupplies()
    {
        var inventory = actor.Inventory;
        if (inventory == null || inventory.Locked) yield break;
        foreach (var item in inventory.GetItemsInLimbSlot(InvSlotType.Any))
            if (!actor.HasEquippedItem(item)) yield return item;
        foreach (var storage in SupplyBags())
            foreach (var content in storage.AllItems) yield return content;
    }

    private static bool ProvidesProjectile(RangedWeapon gun, Item supply) => SupplyProjectile(gun, supply) != null;

    private static Projectile? SupplyProjectile(RangedWeapon gun, Item supply)
    {
        if (supply.GetComponent<Projectile>() is { } round && gun.IsSuitableProjectile(round)) return round;
        if (supply.OwnInventory is { } magazine)
            foreach (var child in magazine.AllItems)
                if (child.Condition > 0 && child.GetComponent<Projectile>() is { } projectile &&
                    gun.IsSuitableProjectile(projectile)) return projectile;
        return null;
    }

    private bool AvailableSupply(Item item) => !item.Removed && item.Condition > 0 && !item.IsStuckInHandSlot &&
        item.ParentInventory is { Locked: false } && item.IsInteractable(actor);

    private static bool MatchesSupply(RelatedItem requirement, Item item) =>
        !requirement.RequireEmpty && (!requirement.ExcludeFullCondition || !item.IsFullCondition) &&
        requirement.MatchesItem(item);

    private ReloadMove? Exchange(ItemInventory target, int slot, Item supply, Item old, bool providesProjectile)
    {
        if (!old.IsInteractable(actor) || old.IsStuckInHandSlot || target.GetItemsAt(slot).Count() != 1) return null;
        var source = supply.ParentInventory;
        int index = source.FindIndex(supply);
        bool swap = target.AllowSwappingContainedItems && source.GetItemsAt(index).Count() == 1 &&
            (source == actor.Inventory ? old.AllowedSlots.Contains(InvSlotType.Any) :
                source is ItemInventory bag && bag.Container.CanBeContained(old, index));
        return swap || actor.Inventory.CanBePut(old, InvSlotType.Any)
            ? new(supply, slot, old, swap, providesProjectile) : null;
    }

    private ReloadMove? FindSupply(RangedWeapon gun, RelatedItem requirement, List<ReloadMove>? planned)
    {
        var target = gun.Item.OwnInventory;
        foreach (var supply in CarriedSupplies())
        {
            if (!MatchesSupply(requirement, supply) || !AvailableSupply(supply)) continue;
            bool providesProjectile = ProvidesProjectile(gun, supply);
            if (!providesProjectile && (supply.GetComponent<Projectile>() != null || supply.OwnInventory != null))
                continue;
            for (int slot = 0; slot < target.Capacity; slot++)
            {
                if (requirement.TargetSlot >= 0 && requirement.TargetSlot != slot ||
                    Reserved(planned, slot, supply) ||
                    !target.Container.CanBeContained(supply, slot)) continue;
                if (target.GetItemAt(slot) == null && target.CanBePutInSlot(supply, slot))
                    return new(supply, slot, null, false, providesProjectile);

                // Never evict a live round, attachment or a stack. Only swap
                // single items when the source slot can take the spent item.
                if (target.GetItemAt(slot) is { Condition: <= 0 } spent && requirement.MatchesItem(spent) &&
                    Exchange(target, slot, supply, spent, providesProjectile) is { } move) return move;
            }
        }
        return null;

        static bool Reserved(List<ReloadMove>? moves, int slot, Item supply)
        {
            if (moves != null)
                foreach (var move in moves)
                    if (move.Slot == slot || move.Supply == supply) return true;
            return false;
        }
    }

    private bool ReloadGun(RangedWeapon gun, List<ReloadMove> moves)
    {
        var target = gun.Item.OwnInventory;
        foreach (var move in moves)
        {
            if (!CanWrite || !actor.HeldItems.Contains(gun.Item) || !actor.CanAccessInventory(target) ||
                !actor.HasItem(move.Supply) || !actor.CanInteractWith(move.Supply) || move.Supply.Condition <= 0 ||
                (move.Spent == null ? !target.CanBePutInSlot(move.Supply, move.Slot) :
                    target.GetItemAt(move.Slot) != move.Spent)) return false;
            if (move.Spent != null && !move.Swap &&
                !actor.Inventory.TryPutItem(move.Spent, actor, [InvSlotType.Any])) return false;
            if (!CanWrite || !actor.HeldItems.Contains(gun.Item) || gun.Item.OwnInventory != target ||
                !target.TryPutItem(move.Supply, move.Slot, allowSwapping: move.Swap, allowCombine: false, user: actor) ||
                move.Supply.ParentInventory != target) return false;
        }
        if (!CanWrite) return false;
        gun.ReloadTimer = ReloadWait(gun);
        gun.IsActive = true;
        return Loaded(gun);
    }
}
