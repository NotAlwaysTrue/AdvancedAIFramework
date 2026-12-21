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

    private ReloadMove? FindSupply(RangedWeapon gun, RelatedItem requirement, List<ReloadMove>? planned)
    {
        var target = gun.Item.OwnInventory;
        var inventory = actor.Inventory;
        foreach (var item in inventory.AllItems)
        {
            if (Match(item) is { } move) return move;
        }
        foreach (var item in inventory.AllItems)
        {
            if (item.Removed || CarriedStorage(item) is not { Container.DrawInventory: true } storage ||
                item.HasTag(Tags.MobileRadio) || item.HasTag("handheldammo".ToIdentifier()) ||
                !actor.CanAccessInventory(storage)) continue;
            foreach (var content in storage.AllItems)
                if (Match(content) is { } move) return move;
        }
        return null;

        ReloadMove? Match(Item supply)
        {
            if (supply.Removed || supply.Condition <= 0 || supply.IsStuckInHandSlot ||
                requirement.ExcludeFullCondition && supply.IsFullCondition || !requirement.MatchesItem(supply) ||
                !supply.IsInteractable(actor) || supply.ParentInventory is not { } source) return null;
            if (source == inventory && (!inventory.IsInLimbSlot(supply, InvSlotType.Any) ||
                actor.HasEquippedItem(supply))) return null;

            // A magazine must already carry a live projectile. Batteries and
            // other non-projectile requirements may accompany a separate round.
            bool providesProjectile = supply.GetComponent<Projectile>() is { } round && gun.IsSuitableProjectile(round);
            if (!providesProjectile && supply.OwnInventory is { } magazine)
            {
                foreach (var child in magazine.AllItems)
                    if (child.Condition > 0 && child.GetComponent<Projectile>() is { } projectile &&
                        gun.IsSuitableProjectile(projectile)) { providesProjectile = true; break; }
            }
            if (!providesProjectile && (supply.GetComponent<Projectile>() != null || supply.OwnInventory != null))
                return null;
            for (int slot = 0; slot < target.Capacity; slot++)
            {
                if (requirement.TargetSlot >= 0 && requirement.TargetSlot != slot ||
                    Reserved(planned, slot, supply) ||
                    !target.Container.CanBeContained(supply, slot)) continue;
                if (target.GetItemAt(slot) == null && target.CanBePutInSlot(supply, slot))
                    return new(supply, slot, null, false, providesProjectile);

                // Never evict a live round, attachment or a stack. Only swap
                // single items when the source slot can take the spent item.
                if (target.GetItemAt(slot) is not { Condition: <= 0 } spent || !requirement.MatchesItem(spent) ||
                    !spent.IsInteractable(actor) || target.GetItemsAt(slot).Count() != 1) continue;
                int index = source.FindIndex(supply);
                bool swap = target.AllowSwappingContainedItems && source.GetItemsAt(index).Count() == 1 &&
                    (source == inventory ? spent.AllowedSlots.Contains(InvSlotType.Any) :
                        source is ItemInventory bag && bag.Container.CanBeContained(spent, index));
                if (swap || inventory.CanBePut(spent, InvSlotType.Any))
                    return new(supply, slot, spent, swap, providesProjectile);
            }
            return null;
        }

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
                target.GetItemAt(move.Slot) != move.Spent) return false;
            if (move.Spent != null && !move.Swap &&
                !actor.Inventory.TryPutItem(move.Spent, actor, [InvSlotType.Any])) return false;
            if (!target.TryPutItem(move.Supply, move.Slot, allowSwapping: move.Swap, allowCombine: false, user: actor) ||
                move.Supply.ParentInventory != target) return false;
        }
        gun.ReloadTimer = ReloadWait(gun);
        gun.IsActive = true;
        return Loaded(gun);
    }
}
