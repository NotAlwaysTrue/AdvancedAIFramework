using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Contracts = AdvancedAIFramework.Contracts;
using CombatAction = AdvancedAIFramework.Navigation.CombatAction;

// Editor only. Use real items, animations, ammunition and damage, with a stationary policy.
internal sealed partial class WeaponTrial : IPolicy<ControlSnapshot, ControlIntent>
{
    readonly AICharacter actor, target, guard;
    readonly Vector2 origin;
    readonly Action<string> log;
    readonly CharacterAgent agent;
    readonly IAgentHandle handle;
    readonly CharacterRef token;
    readonly string mode;
    readonly string[] cases;
    int index, tick, executions;
    Item weapon, fuel, bag;
    float initialHP, guardHP, initialFuel;
    EventCursor cursor;
    CombatReason reason;
    bool warmed, swung;
    sealed record Order(CombatRequest Request);
    readonly PolicyProbe.CommandPolicy reloadPolicy = new();
    volatile Order currentOrder;
    Order command
    {
        get => currentOrder;
        set
        {
            currentOrder = value;
            if (mode != "reload") return;
            if (value == null) { reloadPolicy.Send(default); return; }
            // Only use a currently observed contact in the fixture’s target lane.
            var mark = origin + new Vector2(160,0);
            var observed = agent.ObservedContacts
                .Where(c => Math.Abs(c.Position.X-mark.X)<48 && Math.Abs(c.Position.Y-mark.Y)<90)
                .OrderBy(c => Math.Abs(c.Position.X-mark.X)).FirstOrDefault();
            if (observed == default) throw new Exception("No visible contact in the reload test lane");
            var attack = value.Request.Action == CombatAction.Engage
                ? Contracts.Attack.Engage : Contracts.Attack.Once;
            reloadPolicy.Send(new(Contracts.Movement.Stop,Fire:new(attack,value.Request.Sequence,observed.Key)));
        }
    }

    public WeaponTrial(AICharacter[] crew, Vector2 origin, Action<string> log, string mode)
    {
        this.mode = mode;
        cases = mode switch
        {
            "inventory" => InventoryCases,
            "reload" => ReloadCases,
            "supply" => SupplyCases,
            "subclasses" => ["blade", "empty", "blocked", "repeat", "cancel", "charged", "tool", "sprayer"],
            "vce" => ["switchable", "backpack", "wrongammo"],
            _ => ["empty", "blocked", "dual", "repeat", "mixed", "cancel", "charged", "tool"]
        };
        this.origin = origin;
        this.log = log;
        actor = crew[0];
        target = crew[1];
        guard = crew[2];
        foreach (var other in crew.Skip(1))
        {
            other.AIController.Enabled = false;
            other.ClearInputs();
            other.AnimController.TargetMovement = Vector2.Zero;
            other.TeleportTo(origin - new Vector2(240, 0));
        }
        actor.Info.SetSkillLevel("weapons".ToIdentifier(), 100);
        actor.Info.SetSkillLevel("mechanical".ToIdentifier(), 100);
        if (mode=="reload")
        {
            agent = new(actor) { EnablePolicyCombat=true, Vision=new(1000,360,true,1) };
            if (!CharacterPolicies.TryBind("WeaponTrial",actor,agent,reloadPolicy,
                    new(){ ActionLifetime=TimeSpan.FromSeconds(2.1) },out handle,out var failure))
                throw new Exception(failure.ToString());
            return;
        }
        agent = new(actor) { EnablePolicyCombat = true };
        if (!AgentRuntime.TryBind("WeaponTrial", actor, agent, this,
                mode == "supply" ? new() : new() { ActionLifetime = TimeSpan.FromSeconds(3) }, out handle, out var error))
            throw new Exception(error.ToString());
        if (mode != "supply") token = agent.TrackCharacter(target);
    }

    Item Equip(string id, params string[] contents)
    {
        Item Create(string name) => new(ItemPrefab.Prefabs[name.ToIdentifier()], actor.Position, actor.Submarine);
        var item = mode is "weapons" or "reload" or "supply" || id == "sprayer" ? Create(id) :
            DerivedWeapons.Create(ItemPrefab.Prefabs[id.ToIdentifier()], actor, cases[index], log);
        if (cases[index] == "backpack")
        {
            actor.Inventory.GetItemInLimbSlot(InvSlotType.Bag)?.Drop(actor);
            bag = Create("backpack");
            if (!actor.Inventory.TryPutItem(bag, actor, new[] { InvSlotType.Bag }) ||
                !bag.OwnInventory.TryPutItem(Create("revolverround"), actor))
                throw new Exception("Backpack setup");
        }
        foreach (string name in contents)
            if (!item.OwnInventory.TryPutItem(Create(name), actor))
                throw new Exception($"Load {id} with {name}");
        if (!actor.Inventory.TryPutItem(item, actor, item.AllowedSlots.Where(slot =>
                (slot & (InvSlotType.RightHand | InvSlotType.LeftHand)) != 0)))
            throw new Exception($"Equip {id}");
        return item;
    }

    public bool Tick()
    {
        if (mode == "supply") return SupplyTick();
        string name = cases[index];
        if (++tick == 30)
        {
            foreach (var item in actor.Inventory.AllItems.Distinct().Where(i =>
                actor.HeldItems.Contains(i) || actor.Inventory.IsInLimbSlot(i, InvSlotType.Any)).ToArray())
                item.Drop(actor);
            foreach (var bot in new[] { actor, target, guard })
            {
                bot.CharacterHealth.RemoveAllAfflictions();
                bot.SetStun(0, true);
                bot.AnimController.Collider.ResetDynamics();
            }
            actor.TeleportTo(origin + new Vector2(name == "mixed" ? 160 : -160, 0));
            guard.TeleportTo(origin + new Vector2(name == "blocked" ? 0 : -280, 0));
            target.TeleportTo(origin + new Vector2(name switch
            {
                "blade" => -118, "tool" => 0, "mixed" => -160, _ => 160
            }, 0));
            target.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2, true);
            weapon = mode == "inventory" ? InventoryKit(name) : mode == "reload" ? ReloadKit(name) : name switch
            {
                "blade" => Equip("divingknife"),
                "sprayer" => Equip("sprayer", "ethanol"),
                "empty" or "backpack" => Equip("revolver"),
                "charged" or "cancel" => Equip("harpooncoilrifle", "spear", "batterycell"),
                "tool" => Equip("weldingtool", "weldingfueltank"),
                _ => Equip("revolver", "revolverround", "revolverround")
            };
            if (name == "dual") Equip("revolver", "revolverround", "revolverround");
            if (name == "mixed") Equip("divingknife");
            fuel = name is "tool" or "sprayer" ? weapon.OwnInventory.AllItems.First() : null;
            initialFuel = fuel?.Condition ?? 0;
            log($"KIT {name} weapon={weapon.ID}");
        }
        if (name == "full-charge" && tick >= 30 && actor.HeldItems.Contains(kit[0]))
        {
            // Drive the native charge timer without firing before the request.
            var gun = kit[0].GetComponent<RangedWeapon>();
            HarmonyLib.AccessTools.Field(typeof(RangedWeapon), "tryingToCharge").SetValue(gun, true);
            if (tick == 120)
            {
                log($"PRECHARGE {gun.CurrentChargeTime}/{gun.MaxChargeTime}");
                if (gun.CurrentChargeTime < gun.MaxChargeTime) throw new Exception("Precharge failed");
            }
        }
        if (tick == 120)
        {
            if (name is "long-cooldown" or "long-draw")
            {
                // Simulate a recently fired stowed gun just before selection.
                var reserve = kit[1].GetComponent<RangedWeapon>();
                reserve.ReloadTimer = 1.5f;
                log($"TIMER {name} remaining={reserve.ReloadTimer}");
            }
            if (mode == "vce")
            {
                var gun = weapon.GetComponent<RangedWeapon>();
                bool vanilla = gun.FindProjectile(false) != null;
                bool selected = gun.GetType().GetMethod("FindProjectile", [typeof(bool)]).Invoke(gun, [false]) != null;
                log($"AMMO {name} vanilla={vanilla} selected={selected}");
                if (vanilla != (name != "backpack") || selected != (name != "wrongammo"))
                    throw new Exception("Unexpected VCE ammunition setup");
            }
            initialHP = target.Vitality;
            guardHP = guard.Vitality;
            executions = 0;
            warmed = swung = false;
            reason = CombatReason.None;
            var action = name is "repeat" or "tool" or "resupply" ? CombatAction.Engage : CombatAction.EngageOnce;
            command = new(new(index + 1, action, token, handle.Context.SimulationTime + (mode is "inventory" or "reload" ? 2.1 : 1.6)));
        }
        if (tick >= 120)
        {
            swung |= actor.HeldItems.Any(item => item.GetComponent<MeleeWeapon>() is { hitting: true });
            warmed |= weapon.GetComponent<RangedWeapon>() is { CurrentChargeTime: > 0 };
            if (name == "cancel" && warmed) command = null;
        }
        var page = agent.RequestEvents.Read(cursor);
        cursor = page.Next;
        foreach (var record in page.Events)
        {
            var e = record.Value;
            if (e.Status == CombatStatus.Faulted) throw new Exception(e.ToString());
            if (e.Status == CombatStatus.Executed) executions++;
            if (mode == "reload") ObserveReload(name, e);
            if (mode == "inventory" && e.Status == CombatStatus.Executed && executions == 1 && equips > 0)
                CheckDrawTime(name, handle.Context.SimulationTime - equippedAt);
            if (mode == "inventory" && e.Reason == CombatReason.Equipping)
            {
                equips++;
                equippedAt = handle.Context.SimulationTime;
                if (e.LastAttemptStep != 0 || !actor.HeldItems.Contains(weapon))
                    throw new Exception("Unexpected equip " + name);
            }
            if (e.Reason is CombatReason.OccupiedReach or CombatReason.NoWeapon) reason = e.Reason;
            if (e.Status != CombatStatus.Executed || executions <= 2) log($"{name} {e}");
        }
        int stop = mode is "inventory" or "reload" ? 250 : 220;
        if (tick == stop) command = null;
        if (tick < stop + 30) return false;
        int rounds = actor.HeldItems.Sum(i => i.OwnInventory?.AllItems.Count(a => a.GetComponent<Projectile>() != null) ?? 0);
        if (name == "backpack") rounds += bag.OwnInventory.AllItems.Count();
        var probe = weapon.GetComponents<ItemComponent>().OfType<ITrialWeapon>().SingleOrDefault();
        float loss = initialHP - target.Vitality;
        bool ok = mode == "inventory" ? CheckInventory(name, loss) : mode == "reload" ? CheckReload(name, loss) : name switch
        {
            "blade" => executions == 1 && swung && loss > 0,
            "sprayer" => weapon.GetComponent<RangedWeapon>() is Sprayer && executions == 0 &&
                reason == CombatReason.NoWeapon && fuel.Condition == initialFuel,
            "switchable" => executions == 1 && rounds == 1 && loss > 0,
            "backpack" => executions == 1 && rounds == 0 && loss > 0,
            "wrongammo" => executions == 0 && reason == CombatReason.NoWeapon && rounds == 2 && loss == 0,
            "empty" => executions == 0 && reason == CombatReason.NoWeapon && loss == 0,
            "blocked" => executions == 0 && reason == CombatReason.OccupiedReach && rounds == 2 && loss == 0,
            "dual" => executions == 1 && rounds == 3,
            "repeat" => executions == 2 && rounds == 0,
            "mixed" => executions == 1 && rounds == 1 && !swung,
            "cancel" => warmed && executions == 0 && rounds == 1 && loss == 0,
            "charged" => warmed && executions == 1 && rounds == 0,
            _ => executions > 1 && fuel.Condition < initialFuel
        };
        if (mode == "subclasses" && name != "sprayer")
        {
            ok &= probe != null && (warmed ? probe.Calls > executions : probe.Calls == executions);
            if (executions > 0) ok &= loss > 0;
        }
        ok &= guard.Vitality == guardHP && !actor.IsKeyDown(InputType.Shoot) && !actor.IsKeyDown(InputType.Aim);
        log($"RESULT {name} ok={ok} uses={executions} rounds={rounds} loss={loss} guardLoss={guardHP-guard.Vitality} fuel={initialFuel-fuel?.Condition} charged={warmed} swung={swung} calls={probe?.Calls}");
        if (!ok) throw new Exception("Failed " + name);
        tick = 0;
        if (++index < cases.Length) return false;
        handle.Dispose();
        log("DONE " + mode);
        return true;
    }

    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot s, CancellationToken ct)
    {
        var stop = new Intent(s.Movement.Version, Motion.Stop, default);
        return ValueTask.FromResult(command is { Request: var request } && (mode == "supply" || s.Targets.Contains(token))
            ? new ControlIntent(stop, s.Epoch, Source: CombatSource.Policy, Request: request)
            : new ControlIntent(stop, s.Epoch));
    }
}
