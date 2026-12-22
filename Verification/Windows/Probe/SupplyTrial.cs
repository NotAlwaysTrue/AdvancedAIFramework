using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class WeaponTrial
{
    static readonly string[] SupplyCases =
    [
        "top-up", "partial-mag", "keep-better", "tactical-empty", "walk", "automatic",
        "locked-source", "cancel-trip", "lock-trip", "shortage", "no-room", "wrong-stock",
        "expire-trip", "two-lockers", "bag-reserve", "mag-reserve", "full-gun"
    ];
    Item locker, original, backup, secondLocker;
    Vector2 start;
    CombatRequestFeedback terminal;
    bool seeking;
    int endedAt;

    Item PutSupply(string id, Inventory destination)
    {
        var item = new Item(ItemPrefab.Prefabs[id.ToIdentifier()], actor.Position, actor.Submarine);
        if (id == "smgmagazine" && item.OwnInventory.IsEmpty()) PutSupply("smground", item.OwnInventory);
        if (!destination.TryPutItem(item, actor, [InvSlotType.Any])) throw new Exception("Place " + id);
        return item;
    }

    void PrepareSupply(string name)
    {
        if (locker != null) locker.OwnInventory.Locked = true;
        if (secondLocker != null) secondLocker.OwnInventory.Locked = true;
        actor.Inventory.GetItemInLimbSlot(InvSlotType.Bag)?.Drop(actor);
        locker = original = backup = secondLocker = null;
        terminal = default;
        executions = endedAt = 0;
        seeking = false;
        foreach (var item in actor.Inventory.AllItems.Distinct().Where(i =>
            actor.HeldItems.Contains(i) || actor.Inventory.IsInLimbSlot(i, InvSlotType.Any)).ToArray()) item.Drop(actor);
        actor.AnimController.Collider.ResetDynamics();
        actor.TeleportTo(origin + new Vector2(-160, 0));
        if (name is "partial-mag" or "keep-better")
        {
            weapon = Equip("smg");
            original = PutSupply("smgmagazine", weapon.OwnInventory);
            original.Condition = 40;
            backup = PutSupply("smgmagazine", actor.Inventory);
            backup.Condition = 20;
            if (name == "partial-mag") spare = PutSupply("smgmagazine", actor.Inventory);
        }
        else if (name == "full-gun")
        {
            weapon = Equip("revolver", Enumerable.Repeat("revolverround", 6).ToArray());
            spare = PutSupply("revolverround", actor.Inventory);
        }
        else if (name is "top-up" or "tactical-empty")
        {
            weapon = name == "top-up" ? Equip("revolver", "revolverround") : Equip("revolver");
            for (int j = 0; j < 7; j++) PutSupply("revolverround", actor.Inventory);
        }
        else
        {
            weapon = name == "mag-reserve" ? Equip("smg") : Equip("revolver", "revolverround");
            bool far = name is "walk" or "automatic" or "cancel-trip" or "lock-trip" or "expire-trip";
            locker = new Item(ItemPrefab.Prefabs["steelcabinet".ToIdentifier()],
                origin + new Vector2(far ? 160 : -125, 0) - actor.Submarine.Position, actor.Submarine);
            for (int j = 0; j < (name is "shortage" or "two-lockers" ? 1 : 4); j++)
                PutSupply(name switch { "wrong-stock" => "riflebullet", "mag-reserve" => "smgmagazine",
                    _ => "revolverround" }, locker.OwnInventory);
            if (name == "two-lockers")
            {
                secondLocker = new Item(ItemPrefab.Prefabs["steelcabinet".ToIdentifier()],
                    origin + new Vector2(160, 0) - actor.Submarine.Position, actor.Submarine);
                PutSupply("revolverround", secondLocker.OwnInventory);
            }
            if (name == "locked-source") locker.OwnInventory.Locked = true;
            if (name is not ("automatic" or "two-lockers")) agent.TrackItem(locker);
            if (name == "bag-reserve")
            {
                bag = new Item(ItemPrefab.Prefabs["backpack".ToIdentifier()], actor.Position, actor.Submarine);
                if (!actor.Inventory.TryPutItem(bag, actor, [InvSlotType.Bag])) throw new Exception("Wear bag");
            }
            if (name is "no-room" or "bag-reserve")
                while (Enumerable.Range(0, actor.Inventory.Capacity).Any(i =>
                    actor.Inventory.SlotTypes[i] == InvSlotType.Any && actor.Inventory.GetItemAt(i) == null))
                    PutSupply("rifle", actor.Inventory);
        }
        log($"KIT {name} weapon={weapon.ID} station={locker?.ID} team={actor.TeamID}/{actor.Submarine.TeamID}");
    }

    bool SupplyTick()
    {
        string name = cases[index];
        if (++tick == 20) PrepareSupply(name);
        if (tick == 90)
        {
            start = actor.WorldPosition;
            var state = agent.Observe().Firearms.Single(f => f.WeaponId == weapon.ID);
            log($"STATE {name} {state}");
            if (name == "top-up" && (state.Ammo != new AmmoState(1, null) || state.Spares != 7) ||
                name == "partial-mag" && state.Ammo != new AmmoState(0, 40) ||
                name == "tactical-empty" && state.Ammo != new AmmoState(0, null)) throw new Exception("Snapshot");
            double expires = handle.Context.SimulationTime + (name == "expire-trip" ? .3 : 8);
            command = new(locker == null ? CombatRequest.TacticalReload(index + 1, expires, state.WeaponId) :
                CombatRequest.Resupply(index + 1, expires, 2, state.WeaponId,
                    name is "automatic" or "two-lockers" ? null : locker.ID));
        }
        var page = agent.RequestEvents.Read(cursor);
        cursor = page.Next;
        foreach (var record in page.Events)
        {
            var e = record.Value;
            log($"{name} {e} state={agent.Progress.State} distance={Vector2.Distance(start, actor.WorldPosition):F1}");
            if (e.Status is CombatStatus.Faulted or CombatStatus.Unsupported or CombatStatus.Rejected)
                throw new Exception(e.ToString());
            if (e.Reason == CombatReason.SeekingSupply)
            {
                seeking = true;
                if (name == "cancel-trip") command = null;
                if (name == "lock-trip") locker.OwnInventory.Locked = true;
            }
            if (e.Status == CombatStatus.Executed)
            {
                executions++;
                var station = secondLocker != null && executions == 2 ? secondLocker : locker;
                if (station != null && (!actor.CanInteractWith(station, false) || e.TargetId != station.ID))
                    throw new Exception("Remote transfer");
            }
            if (e.Status == CombatStatus.Ended)
            {
                if (endedAt != 0) throw new Exception("Duplicate execution");
                terminal = e;
                endedAt = tick;
            }
        }
        if (tick > 640) throw new Exception($"Timeout {name} {agent.Progress}");
        // Keep submitting the identical request briefly after it ends to catch replays.
        if (endedAt == 0 || tick < endedAt + 25) return false;
        command = null;
        int rounds = weapon.OwnInventory.AllItems.Count();
        int left = locker?.OwnInventory.AllItems.Count() ?? 0;
        int reserve = actor.Inventory.AllItems.Count(i => i.Prefab.Identifier == "revolverround".ToIdentifier());
        bool ok = name switch
        {
            "top-up" => rounds == 6 && reserve == 2 && terminal.Transferred == 5,
            "tactical-empty" => rounds == 6 && reserve == 1 && terminal.Transferred == 6,
            "partial-mag" => spare.ParentInventory == weapon.OwnInventory && original.ParentInventory == actor.Inventory &&
                original.Condition == 40 && backup.ParentInventory == actor.Inventory && terminal.Transferred == 1,
            "keep-better" => original.ParentInventory == weapon.OwnInventory && backup.ParentInventory == actor.Inventory &&
                executions == 0 && terminal.Reason == CombatReason.NoSupply,
            "walk" or "automatic" => seeking && left == 2 && reserve == 2 && terminal.Transferred == 2 &&
                Vector2.Distance(start, actor.WorldPosition) > 80 && terminal.Reason == CombatReason.Completed,
            "cancel-trip" => seeking && left == 4 && terminal.Reason == CombatReason.Cancelled,
            "expire-trip" => seeking && left == 4 && terminal.Reason == CombatReason.Expired,
            "two-lockers" => seeking && left == 0 && secondLocker.OwnInventory.IsEmpty() &&
                reserve == 2 && terminal.Transferred == 2 && terminal.Reason == CombatReason.Completed,
            "bag-reserve" => left == 2 && reserve == 0 && bag.OwnInventory.AllItems.Count() == 2 &&
                agent.Observe().Firearms.Single().Spares == 2,
            "mag-reserve" => left == 2 && rounds == 0 && agent.Observe().Firearms.Single().Spares == 2,
            "full-gun" => reserve == 1 && rounds == 6 && executions == 0 && terminal.Reason == CombatReason.AlreadyLoaded,
            "lock-trip" => seeking && left == 4 && terminal.Reason == CombatReason.NoSupply,
            "shortage" => left == 0 && reserve == 1 && terminal.Transferred == 1 && terminal.Reason == CombatReason.NoSupply,
            "no-room" => left == 4 && terminal.Reason == CombatReason.NoSpace,
            _ => left == 4 && terminal.Reason == CombatReason.NoSupply
        };
        ok &= !actor.IsKeyDown(InputType.Shoot) && !actor.IsKeyDown(InputType.Aim) &&
            (locker == null || name == "mag-reserve" || rounds == 1);
        log($"RESULT {name} ok={ok} uses={executions} rounds={rounds} reserve={reserve} left={left} reason={terminal.Reason}");
        if (!ok) throw new Exception("Failed " + name);
        tick = 0;
        if (++index < cases.Length) return false;
        handle.Dispose();
        log("DONE supply");
        return true;
    }
}
