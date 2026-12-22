using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    // A stored item's physics body has no useful aim. Estimate the minimum
    // distance here, then require the actual muzzle check once it is equipped.
    private static bool WithinBarrelReach(ItemComponent component, float distanceSquared)
    {
        float offset = component is RangedWeapon gun
            ? ConvertUnits.ToDisplayUnits(gun.TransformedBarrelPos.Length())
            : ((RepairTool)component).BarrelPos.Length();
        float minimum = Math.Max(0, component.Item.GetComponent<Holdable>()?.AimPos.X ?? 0) + offset;
        return distanceSquared > minimum * minimum;
    }

    private (ItemComponent? Weapon, InvSlotType Slot) FindUpgrade(Character? enemy, Vector2 delta, bool closing,
        Item? right, Item? left, WeaponRank? rightRank, WeaponRank? leftRank, bool gunsOnly, ShotPath? estimate)
    {
        var inventory = actor.Inventory;
        if (inventory.Locked) return default;
        float distanceSquared = ledger.Last.Aim == AimMode.Direction
            ? ledger.Last.Distance * ledger.Last.Distance : delta.LengthSquared();
        WeaponRank? best = leftRank is { } l && l.Beats(rightRank) ? l : rightRank;
        ItemComponent? choice = null;
        InvSlotType slot = InvSlotType.None;
        bool? clearLine = null;
        foreach (var item in inventory.AllItems)
        {
            if (item == right || item == left || item.Removed) continue;
            Consider(item);
            // Include accessible carried storage, never pull a magazine or its
            // contents out of another weapon or undress the character.
            if (CarriedStorage(item) is not { } storage) continue;
            foreach (var stored in storage.AllItems) Consider(stored);
        }
        return (choice, slot);

        void Consider(Item item)
        {
            if (item.Removed || item.Condition <= 0 || item.body == null || item.IsStuckInHandSlot) return;
            if (!gunsOnly && enemy != null && item.GetComponent<MeleeWeapon>() is { } melee && CanImprove(melee))
            {
                float reach = SwingReach(melee);
                if (distanceSquared <= reach * reach && melee.HasRequiredContainedItems(actor, false) &&
                    !SwingBlocked(enemy, reach, closing)) Choose(melee);
            }
            if (item.GetComponent<RangedWeapon>() is { } gun && CanImprove(gun) &&
                distanceSquared <= GunRange * GunRange && WithinBarrelReach(gun, distanceSquared))
            {
                bool reload = !Loaded(gun);
                var moves = reload && WeaponRank.Of(gun, stored: true, reload: true).Beats(best) ? PlanReload(gun) : null;
                if ((!reload || moves != null) && (ledger.Last.Extended
                    ? EstimateShot(gun, enemy, delta, ref estimate, moves) == CombatReason.None
                    : ClearLine())) Choose(gun, reload);
            }
            if (!gunsOnly && item.GetComponent<RepairTool>() is { } tool && CanImprove(tool) && UsableTool(tool))
            {
                float reach = tool.CalculateReach(actor);
                if (distanceSquared <= reach * reach && WithinBarrelReach(tool, distanceSquared) && ClearLine())
                    Choose(tool);
            }
        }

        bool CanImprove(ItemComponent component) => WeaponRank.Of(component, stored: true).Beats(best);

        bool ClearLine() => clearLine ??= CheckSegment(actor.AnimController.AimSourceSimPos,
            enemy == null ? actor.SimPosition + ConvertUnits.ToSimUnits(delta) :
                Submarine.GetRelativeSimPosition(actor, enemy), enemy) == CombatReason.None;

        void Choose(ItemComponent candidate, bool reload = false)
        {
            var item = candidate.Item;
            if (!item.IsInteractable(actor) || item.ParentInventory is not { } source) return;
            if (source == inventory ? actor.HasEquippedItem(item) : !actor.CanAccessInventory(source)) return;
            var target = ChooseHands(item, right, left, rightRank, leftRank);
            if (target == InvSlotType.None) return;
            best = WeaponRank.Of(candidate, stored: true, reload);
            choice = candidate;
            slot = target;
        }
    }

    private InvSlotType ChooseHands(Item item, Item? right, Item? left, WeaponRank? rightRank, WeaponRank? leftRank)
    {
        const InvSlotType r = InvSlotType.RightHand, l = InvSlotType.LeftHand;
        var inventory = actor.Inventory;
        bool canRight = actor.AnimController.GetLimb(LimbType.RightHand) != null && CanStow(right);
        bool canLeft = actor.AnimController.GetLimb(LimbType.LeftHand) != null && CanStow(left);
        bool singleRight = canRight && item.AllowedSlots.Contains(r);
        bool singleLeft = canLeft && item.AllowedSlots.Contains(l);
        if (item.GetComponent<MeleeWeapon>() is { DisableWhenRangedWeaponEquipped: true })
        {
            // The native swing cannot wind up beside a gun.
            singleRight &= left == right || left?.GetComponent<RangedWeapon>() == null;
            singleLeft &= left == right || right?.GetComponent<RangedWeapon>() == null;
        }
        if (singleRight && singleLeft)
        {
            if (right == null) return r;
            if (left == null) return l;
            // Preserve the better usable hand, and the right hand on a tie.
            return leftRank is { } rank && rank.Beats(rightRank) ? r : l;
        }
        if (singleRight) return r;
        if (singleLeft) return l;
        if (!canRight || !canLeft || !item.AllowedSlots.Contains(r | l)) return InvSlotType.None;
        if (right != null && left != null && right != left)
        {
            // TryPutItem stows each blocker before moving the new weapon. Do not
            // partially empty the hands if both blockers need the same last slot.
            int available = 0;
            for (int i = 0; i < inventory.Capacity; i++)
            {
                if (inventory.SlotTypes[i] != InvSlotType.Any) continue;
                if (inventory.CanBePutInSlot(right, i) || inventory.CanBePutInSlot(left, i))
                    if (++available == 2) break;
            }
            if (available < 2) return InvSlotType.None;
        }
        return r | l;

        bool CanStow(Item? held) => held == null ||
            !held.IsStuckInHandSlot && !inventory.IsInHealthInterfaceSlot(held) && held.IsInteractable(actor) &&
            held.AllowedSlots.Contains(InvSlotType.Any) &&
            inventory.CanBePut(held, InvSlotType.Any);
    }

    private bool EquipWeapon(Item item, InvSlotType slot)
    {
        var inventory = actor.Inventory;
        if (inventory.Locked || item.Removed || !actor.HasItem(item) || item.ParentInventory is not { Locked: false })
            return false;
        // Character.Unequip can drop items. Let the inventory perform a normal
        // move to the chosen hand(s) instead, including native equip delays.
        return inventory.TryPutItem(item, actor, [slot]) && inventory.IsInLimbSlot(item, slot);
    }
}
