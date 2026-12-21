using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;

internal sealed partial class WeaponTrial
{
    static readonly string[] ReloadCases =
    [
        "loose", "resupply", "magazine", "stacked", "pack", "stored", "dual-cost",
        "missing-cell", "coil", "wrong", "locked", "no-strip", "keep-loaded",
        "cancel-reload", "full-swap", "full-stack"
    ];
    Item spare, spent, secondary;
    int reloads;
    double reloadAt;

    Item ReloadKit(string name)
    {
        reloads = equips = 0;
        spare = spent = secondary = null;
        actor.Inventory.GetItemInLimbSlot(InvSlotType.Bag)?.Drop(actor);
        Item Place(string id, Inventory destination)
        {
            var item = new Item(ItemPrefab.Prefabs[id.ToIdentifier()], actor.Position, actor.Submarine);
            if (id == "smgmagazine" && item.OwnInventory.IsEmpty()) Place("smground", item.OwnInventory);
            if (!destination.TryPutItem(item, actor, [InvSlotType.Any])) throw new Exception("Place " + id);
            return item;
        }

        if (name is "magazine" or "stacked" or "full-swap" or "full-stack")
        {
            var smg = Equip("smg");
            spent = Place("smgmagazine", smg.OwnInventory);
            spent.Condition = 0;
            spare = Place("smgmagazine", actor.Inventory);
            if (name is "stacked" or "full-stack")
            {
                secondary = Place("smgmagazine", actor.Inventory);
                if (actor.Inventory.FindIndex(spare) != actor.Inventory.FindIndex(secondary))
                    throw new Exception("Expected stacked magazines");
            }
            if (name is "full-swap" or "full-stack")
            {
                int empty = Enumerable.Range(0, actor.Inventory.Capacity).Count(i =>
                    actor.Inventory.SlotTypes[i] == InvSlotType.Any && actor.Inventory.GetItemAt(i) == null);
                for (int i = 0; i < empty; i++) Place("rifle", actor.Inventory);
                if (actor.Inventory.CanBePut(spent, InvSlotType.Any)) throw new Exception("Expected full inventory");
            }
            return smg;
        }
        if (name is "missing-cell" or "coil")
        {
            var rifle = Equip("harpooncoilrifle");
            spare = Place("spear", actor.Inventory);
            if (name == "coil") secondary = Place("batterycell", actor.Inventory);
            return rifle;
        }
        var gun = name switch
        {
            "stored" => Place("revolver", actor.Inventory),
            "keep-loaded" or "resupply" => Equip("revolver", "revolverround"),
            _ => Equip("revolver")
        };
        Inventory source = actor.Inventory;
        if (name is "pack" or "locked")
        {
            bag = new Item(ItemPrefab.Prefabs["backpack".ToIdentifier()], actor.Position, actor.Submarine);
            if (!actor.Inventory.TryPutItem(bag, actor, [InvSlotType.Bag])) throw new Exception("Wear bag");
            source = bag.OwnInventory;
        }
        if (name == "no-strip")
        {
            secondary = Place("revolver", actor.Inventory);
            secondary.Condition = 0;
            source = secondary.OwnInventory;
        }
        spare = Place(name == "wrong" ? "riflebullet" : "revolverround", source);
        if (name == "locked") source.Locked = true;
        if (name == "dual-cost")
        {
            gun.GetComponent<RangedWeapon>().CombatPriority = 80;
            secondary = Equip("revolver", "revolverround");
            secondary.GetComponent<RangedWeapon>().CombatPriority = 60;
        }
        return gun;
    }

    void ObserveReload(string name, CombatRequestFeedback e)
    {
        if (e.Reason == CombatReason.Equipping) equips++;
        if (e.Reason == CombatReason.Reloading)
        {
            reloads++;
            reloadAt = handle.Context.SimulationTime;
            if (name == "cancel-reload") command = null;
            if (e.Status != CombatStatus.Deferred || (name != "resupply" && e.LastAttemptStep != 0) ||
                !actor.HeldItems.Contains(weapon) || spare.ParentInventory != weapon.OwnInventory)
                throw new Exception("Invalid reload " + name);
        }
        if (e.Status == CombatStatus.Executed && reloads > 0)
        {
            double delay = handle.Context.SimulationTime - reloadAt;
            log($"RELOAD {name} seconds={delay:F3}");
            if (delay < weapon.GetComponent<RangedWeapon>().Reload - .02) throw new Exception("Premature shot");
        }
    }

    bool CheckReload(string name, float loss)
    {
        if (name == "cancel-reload")
            return reloads == 1 && executions == 0 && loss == 0 && spare.ParentInventory == weapon.OwnInventory;
        if (name == "full-stack")
            return reloads == 0 && executions == 0 && loss == 0 && reason == CombatReason.NoWeapon &&
                spent.ParentInventory == weapon.OwnInventory && spare.ParentInventory == actor.Inventory &&
                secondary.ParentInventory == actor.Inventory;
        if (name is "missing-cell" or "wrong" or "locked" or "no-strip")
            return reloads == 0 && executions == 0 && loss == 0 && reason == CombatReason.NoWeapon &&
                spare.ParentInventory == (name == "locked" ? bag.OwnInventory :
                    name == "no-strip" ? secondary.OwnInventory : (Inventory)actor.Inventory);
        if (name is "dual-cost" or "keep-loaded")
            return reloads == 0 && executions == 1 && loss > 0 && spare.ParentInventory == actor.Inventory;
        if (reloads != 1 || executions != (name == "resupply" ? 2 : 1) ||
            equips != (name == "stored" ? 1 : 0) || loss <= 0) return false;
        if (name is "magazine" or "stacked" or "full-swap")
            return spent.ParentInventory == actor.Inventory && spare.ParentInventory == weapon.OwnInventory &&
                spare.Condition < spare.MaxCondition && (secondary == null || secondary.ParentInventory == actor.Inventory);
        if (name == "coil" && weapon.OwnInventory.GetItemAt(1) != secondary) return false;
        return !actor.HasItem(spare) && weapon.GetComponent<RangedWeapon>().FindProjectile(false) == null;
    }
}
