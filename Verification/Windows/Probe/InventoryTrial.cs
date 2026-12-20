using Barotrauma;
using Barotrauma.Items.Components;

internal sealed partial class WeaponTrial
{
    static readonly string[] InventoryCases =
    [
        "quick-draw", "zero-draw", "rotation", "long-cooldown", "long-draw",
        "charge-stored", "charge-delay", "both-stored", "charge-better", "charge-held",
        "full-charge", "charge-fallback", "dual-charge", "dual-instant",
        "dual-upgrade", "two-handed", "one-handed", "tie", "skip-empty", "stored-only",
        "blade", "tool", "backpack-gun", "no-space", "dual-ready"
    ];
    readonly List<Item> kit = new();
    readonly List<Item> otherLoaded = new();
    int equips;
    double equippedAt;
    bool initiallyHeld;

    Item InventoryKit(string name)
    {
        const InvSlotType right = InvSlotType.RightHand, left = InvSlotType.LeftHand, both = right | left;
        kit.Clear();
        otherLoaded.Clear();
        equips = 0;
        Item Create(string id) => new(ItemPrefab.Prefabs[id.ToIdentifier()], actor.Position, actor.Submarine);
        Item Add(string id, float priority, InvSlotType slot = InvSlotType.Any, bool loaded = true, float charge = 0)
        {
            var item = id is "divingknife" or "weldingtool"
                ? DerivedWeapons.Create(ItemPrefab.Prefabs[id.ToIdentifier()], actor, name, log)
                : Create(id);
            kit.Add(item);
            var gun = item.GetComponent<RangedWeapon>();
            if (gun != null)
            {
                gun.CombatPriority = priority;
                if (charge > 0) gun.MaxChargeTime = charge;
                if (name is ("zero-draw" or "rotation") && id == "revolver") gun.Reload = 0;
            }
            string[] contents = id switch
            {
                "rifle" => ["riflebullet"],
                "revolver" => ["revolverround"],
                "harpooncoilrifle" => ["spear", "batterycell"],
                "weldingtool" => ["weldingfueltank"],
                _ => []
            };
            if (loaded)
                foreach (var part in contents)
                    if (!item.OwnInventory.TryPutItem(Create(part), actor)) throw new Exception("Load " + id);
            if (!actor.Inventory.TryPutItem(item, actor, [slot]) || !actor.Inventory.IsInLimbSlot(item, slot))
                throw new Exception("Place " + id);
            if (gun != null)
            {
                if ((gun.FindProjectile(false) != null) != loaded || (gun.MaxChargeTime > 0) != (id == "harpooncoilrifle" || charge > 0))
                    throw new Exception("Unexpected firearm setup " + id);
                if (loaded) otherLoaded.Add(item);
            }
            log($"ITEM {name} {id} id={item.ID} slot={slot} priority={gun?.CombatPriority} reload={gun?.Reload} charge={gun?.MaxChargeTime}");
            return item;
        }

        Item expected;
        switch (name)
        {
            case "quick-draw":
                Add("rifle", 36, both);
                expected = Add("revolver", 70, charge: .25f); // 70 / (1 + .5 + .25) = 40
                break;
            case "zero-draw":
                Add("rifle", 49, both);
                expected = Add("revolver", 70, charge: .25f); // 70 / (1 + .15 + .25) = 50
                break;
            case "rotation":
                expected = Add("rifle", 51, both);
                Add("revolver", 70, charge: .25f);
                break;
            case "long-cooldown":
                expected = Add("rifle", 40, both);
                Add("harpooncoilrifle", 99); // 99 / (1 + 1.5 + .25) = 36
                break;
            case "long-draw":
                Add("rifle", 34, both);
                expected = Add("harpooncoilrifle", 99);
                break;
            case "dual-upgrade":
                Add("revolver", 10, right);
                Add("revolver", 40, left);
                expected = Add("rifle", 95);
                break;
            case "two-handed":
                Add("rifle", 10, both);
                expected = Add("rifle", 95);
                break;
            case "one-handed":
                Add("revolver", 10, right, false);
                Add("revolver", 40, left, false);
                expected = Add("revolver", 95);
                break;
            case "tie":
                expected = Add("rifle", 40, both);
                Add("rifle", 80); // 80 / (1 + 1) = 40
                break;
            case "skip-empty":
                Add("rifle", 100, loaded: false);
                Add("rifle", 20);
                expected = Add("rifle", 40);
                break;
            case "stored-only":
                expected = Add("rifle", 95);
                break;
            case "charge-held":
                Add("harpooncoilrifle", 40, both); // 32 while uncharged
                expected = Add("rifle", 70); // 35 after draw
                break;
            case "full-charge":
                expected = Add("harpooncoilrifle", 40, both);
                Add("rifle", 70);
                break;
            case "charge-stored":
                Add("rifle", 40, both);
                expected = Add("harpooncoilrifle", 99); // 99 / (1 + 1 + .25) = 44
                break;
            case "charge-delay":
                expected = Add("rifle", 45, both);
                Add("harpooncoilrifle", 99);
                break;
            case "both-stored":
                Add("harpooncoilrifle", 70);
                expected = Add("rifle", 70);
                break;
            case "charge-better":
                Add("rifle", 70);
                expected = Add("harpooncoilrifle", 90);
                break;
            case "dual-charge":
                expected = Add("revolver", 80, right, charge: .25f);
                Add("revolver", 60, left);
                break;
            case "dual-instant":
                Add("revolver", 80, right, charge: .5f);
                expected = Add("revolver", 60, left);
                break;
            case "charge-fallback":
                Add("rifle", 100, both, false);
                expected = Add("harpooncoilrifle", 1);
                break;
            case "backpack-gun":
                actor.Inventory.GetItemInLimbSlot(InvSlotType.Bag)?.Drop(actor);
                bag = Create("backpack");
                expected = Add("revolver", 40);
                if (!actor.Inventory.TryPutItem(bag, actor, [InvSlotType.Bag]) ||
                    !bag.OwnInventory.TryPutItem(expected, actor)) throw new Exception("Pack gun");
                break;
            case "no-space":
                expected = Add("revolver", 40, right);
                Add("revolver", 10, left);
                Add("rifle", 95);
                // Leave just one free storage slot for two occupied hands.
                int empty = Enumerable.Range(0, actor.Inventory.Capacity).Count(i =>
                    actor.Inventory.SlotTypes[i] == InvSlotType.Any && actor.Inventory.GetItemAt(i) == null);
                for (int i = 1; i < empty; i++) Add("rifle", 0, loaded: false);
                break;
            case "dual-ready":
                Add("revolver", 10, right);
                expected = Add("revolver", 40, left);
                break;
            case "blade": expected = Add("divingknife", 0); break;
            case "tool": expected = Add("weldingtool", 0); break;
            default: throw new ArgumentException(name);
        }
        initiallyHeld = actor.HeldItems.Contains(expected);
        otherLoaded.Remove(expected);
        return expected;
    }

    void CheckDrawTime(string name, double seconds)
    {
        log($"DRAW {name} seconds={seconds:F3}");
        double expected = name switch
        {
            "quick-draw" => .75,
            "zero-draw" => .4,
            "long-draw" => 1.75,
            "charge-stored" => 1.25,
            _ => 0
        };
        // Allow a simulation step of rounding and time for the barrel to align.
        if (expected > 0 && (seconds < expected - .02 || seconds > expected + .3))
            throw new Exception($"Unexpected time to first shot for {name}");
    }

    bool CheckInventory(string name, float loss)
    {
        log($"INVENTORY {name} equips={equips} held={string.Join(",", actor.HeldItems.Select(i => i.ID))}");
        if (equips != (initiallyHeld ? 0 : 1) || !actor.HeldItems.Contains(weapon) ||
            kit.Any(i => !actor.HasItem(i)) || otherLoaded.Any(i => i.GetComponent<RangedWeapon>().FindProjectile(false) == null))
            return false;
        if (name == "one-handed" && !actor.HeldItems.Contains(kit[0])) return false;
        if (name == "no-space" && !actor.HeldItems.Contains(kit[1])) return false;
        if (name == "backpack-gun" && !actor.HasEquippedItem(bag)) return false;
        if (name == "blade") return executions == 1 && swung && loss > 0;
        if (name == "tool") return executions > 1 && fuel.Condition < initialFuel && loss > 0;
        var gun = weapon.GetComponent<RangedWeapon>();
        return executions == 1 && warmed == (gun.MaxChargeTime > 0) && gun.FindProjectile(false) == null && loss > 0;
    }
}
