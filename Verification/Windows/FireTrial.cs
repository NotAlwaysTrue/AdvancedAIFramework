using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using HarmonyLib;
using System.Diagnostics;
using AdvancedAIFramework.Contracts;
using PolicyProbe;
using Attack = AdvancedAIFramework.Contracts.Attack;
using Shot = AdvancedAIFramework.Contracts.Fire;

// Same lane and live weapon components in the editor and on the private server.
internal sealed class FireTrial
{
    static readonly string[] Cases = ["right", "left", "point", "repeat", "occupied", "wall",
        "native-stop", "native-pass", "stop", "pass", "limit", "two-stop", "two-pass",
        "before", "behind", "tail", "no-permission", "lose", "upgrade", "mixed",
        "no-goggles", "multi", "physical", "broken-goggles", "reload", "too-far", "cancel", "diagonal",
        "cost-visual", "cost-direction", "cost-sensor", "cost-cover"];
    readonly AICharacter actor, target, guard;
    readonly Vector2 origin;
    readonly Action<string> log;
    readonly CharacterAgent agent;
    readonly IAgentHandle handle;
    readonly List<Projectile> rounds = [];
    ContactKey? token;
    EventCursor cursor;
    int index, tick, uses, attempts;
    bool failed, charged, acquired, directed;
    long lastAttempt;
    readonly FireCost cost = new();
    float hp, guardHP;
    Item head, weapon, spare;
    CombatReason reason;
    readonly CommandPolicy policy = new();

    internal FireTrial(AICharacter[] crew, Vector2 origin, Action<string> log)
    {
        this.origin = origin;
        this.log = log;
        actor = crew[0];
        target = crew[1];
        guard = crew[2];
        foreach (var bot in crew.Skip(1))
        {
            bot.AIController.Enabled = false;
            bot.ClearInputs();
            bot.AnimController.TargetMovement = Vector2.Zero;
            bot.TeleportTo(origin - new Vector2(780, 0));
        }
        actor.Info.SetSkillLevel("weapons".ToIdentifier(), 100);
        agent = new(actor) { EnablePolicyCombat = true, EnableDirectedFire = true, EnableCoverFire = true,
            Vision = new(1000,360,true,1),
            EnvironmentVisible = (_,_) => index < Cases.Length && Cases[index] != "cost-sensor",
            AllowedSensors = SensorKind.Visual | SensorKind.Thermal
        };
        if (!CharacterPolicies.TryBind("FireTrial", actor, agent, policy,
            new() { ActionLifetime = TimeSpan.FromSeconds(3) }, out handle, out var error))
            throw new Exception(error.ToString());
        var hud = typeof(StatusHUD);
        log($"F game={typeof(Character).Assembly.GetName().Version} AAF={typeof(CharacterAgent).Assembly.GetName().Version} " +
            $"HUD.range={hud.GetProperty("Range") != null} HUD.thermal={hud.GetProperty("ThermalGoggles") != null} target={target.ID}");
    }

    void Setup(string name)
    {
        foreach (var item in actor.Inventory.AllItems.Distinct().Where(i => actor.HeldItems.Contains(i) ||
            actor.Inventory.IsInLimbSlot(i, InvSlotType.Any) || actor.Inventory.IsInLimbSlot(i, InvSlotType.Head)).ToArray())
            item.Drop(actor);
        foreach (var bot in new[] { actor, target, guard })
        {
            bot.CharacterHealth.RemoveAllAfflictions();
            bot.SetStun(0, true);
            bot.AnimController.Collider.ResetDynamics();
        }
        bool clear = name is "right" or "left" or "point" or "occupied" or "repeat" or "diagonal" or
            "cancel" or "cost-direction" or "cost-visual" or "cost-sensor";
        actor.TeleportTo(origin + new Vector2(clear ? -500 : -180, 0));
        target.TeleportTo(origin + new Vector2(name.StartsWith("two") ? 490 :
            name is "cost-visual" or "cost-sensor" ? -180 : 160, 0));
        guard.TeleportTo(origin + new Vector2(name switch
        {
            "occupied" => -340, "before" => -77, "behind" => 74, "tail" => 250, _ => clear ? 240 : -340
        }, 0));
        target.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2, true);
        lastAttempt = uses = attempts = 0;
        reason = CombatReason.None;
        charged = acquired = false;
        rounds.Clear();
        head = weapon = spare = null;
        token = null;
        if (!clear && name is not ("wall" or "too-far") || name is "cost-visual" or "cost-sensor")
        {
            if (name is not ("no-goggles" or "cost-visual"))
                Spawn("thermalgoggles", actor.Inventory, InvSlotType.Head, item => head = item);
        }

        void Gun(bool ordinary)
        {
            string model = name.StartsWith("cost-") ? "slow" :
                name is "lose" or "cancel" or "broken-goggles" ? "charged" : "standard";
            string ammoType = clear ? "short" : ordinary || name is "stop" or "native-stop" ? "normal" : name switch
            {
                "limit" => "limited", "two-stop" => "double", "two-pass" => "through",
                "tail" or "multi" or "physical" => name, _ => "piercing"
            };
            Spawn("aaffire" + model, actor.Inventory, ordinary ? InvSlotType.RightHand :
                name is "upgrade" or "reload" ? InvSlotType.Any : InvSlotType.RightHand, item =>
            {
                var gun = item.GetComponent<RangedWeapon>();
                if (ordinary) spare = item;
                else weapon = item;
                gun.CombatPriority = ordinary ? 99 : 20;
                for (int i = 0; i < (name is "mixed" or "repeat" ? 2 : 1); i++)
                    Spawn("aaffire" + ammoType, name == "reload" ? actor.Inventory : item.OwnInventory,
                        InvSlotType.None, ammo => rounds.Add(ammo.GetComponent<Projectile>()));
            });
        }
        if (name == "upgrade") Gun(true);
        Gun(false);
        static void Spawn(string id, Inventory bag, InvSlotType slot, Action<Item> ready) =>
            Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs[id.ToIdentifier()], bag, onSpawned: ready, slot: slot);
    }

    internal bool Tick()
    {
        string name = Cases[index];
        if (++tick == 15) Setup(name);
        if (tick < 85) return false;
        var gun = weapon.GetComponent<RangedWeapon>();
        bool native = name.StartsWith("native");
        if (tick == 85)
        {
            hp = target.Vitality;
            guardHP = guard.Vitality;
            var contacts=agent.ObservedContacts;
            directed=name is "right" or "left" or "point" or "repeat" or "occupied" or "wall" or
                "too-far" or "cancel" or "diagonal" or "cost-direction";
            if (!directed && !native)
            {
                // The host issues a contact from the marked lane only. No entity reference is passed to a worker.
                var mark=origin+new Vector2(name.StartsWith("two") ? 490 :
                    name is "cost-visual" or "cost-sensor" ? -180 : 160,0);
                var fix=contacts.Where(c=>Math.Abs(c.Position.X-mark.X)<48 && Math.Abs(c.Position.Y-mark.Y)<90)
                    .OrderBy(c=>Math.Abs(c.Position.X-mark.X)).FirstOrDefault();
                if (fix!=default) token=fix.Key;
                acquired=fix.Source==Source.Thermal;
            }
            if (name.StartsWith("cost-")) cost.Start();
            var round = name == "reload" ? rounds.Single() :
                gun.FindProjectile(false) ?? throw new Exception("Unloaded " + name);
            if (name == "mixed") rounds.Single(p => p != round).MaxTargetsToHit = 1;
            log($"CASE {name} actor={actor.ID} weapon={weapon.ID} held={actor.HeldItems.Contains(weapon)} " +
                $"visual={contacts.Count(c=>c.Source==Source.Vision)} thermal={acquired} total={round.MaxTargetsToHit} structures={round.MaxStructuresToHit}");
            int seq = index + 1;
            var action = name is "repeat" or "mixed" ? Attack.Engage : Attack.Once;
            if (native)
                round.Shoot(actor, actor.SimPosition, actor.SimPosition, 0,
                    actor.AnimController.GetAllPhysicsBodies().ToList(), true);
            else
            {
                var position=actor.WorldPosition;
                Shot fire=name switch
                {
                    "point" or "wall" or "too-far" => new(action,seq,Point:new(position.X+(name=="too-far"?1001:320),position.Y)),
                    "diagonal" => new(action,seq,Direction:new(1,.1f),Distance:320),
                    _ when directed => new(action,seq,Direction:new(name=="left"?-1:1,0),Distance:320),
                    _ when token!=null => new(action,seq,token,acquired && name is not ("no-permission" or "cost-sensor")),
                    _ => default
                };
                policy.Send(new(Movement.Stop,Fire:fire));
            }
        }
        if (name is "lose" or "broken-goggles" or "cancel" && !charged && gun.CurrentChargeTime > 0)
        {
            charged = true;
            if (name == "cancel") policy.Send(default);
            else if (name == "lose") head.Drop(actor);
            else head.Condition = 0;
        }
        if (name.StartsWith("cost-")) cost.PeakCharge = Math.Max(cost.PeakCharge, gun.CurrentChargeTime);
        var page = agent.RequestEvents.Read(cursor);
        cursor = page.Next;
        foreach (var entry in page.Events)
        {
            var e = entry.Value;
            if (e.Status == CombatStatus.Faulted || token == default && e.TargetId != null)
                throw new Exception(e.ToString());
            if (e.Status == CombatStatus.Executed) uses++;
            if (e.LastAttemptStep > lastAttempt) { attempts++; lastAttempt = e.LastAttemptStep; }
            if (e.Status == CombatStatus.Deferred && e.Reason != CombatReason.Conflict ||
                e.Status == CombatStatus.Ended && e.Reason == CombatReason.SensorLost) reason = e.Reason;
            log($"{name} {e}");
        }
        if (tick == 198)
        {
            policy.Send(default);
            if (name.StartsWith("cost-")) cost.Report(name, log);
        }
        if (tick < 213) return false;
        int spent = rounds.Count(p => p.Item.ParentInventory == null || p.Item.Removed);
        int walls = rounds.Sum(p => p.hits.Count(b => b.UserData is Structure));
        float loss = hp - target.Vitality;
        bool hit = name is "pass" or "native-pass" or "two-pass" or "mixed" or "upgrade" or "reload";
        int expected = name == "repeat" ? 2 : hit || native || name is "left" or "right" or "point" or "diagonal" ? 1 : 0;
        bool ok = uses == (native ? 0 : expected) && spent == expected && guard.Vitality == guardHP &&
            (hit ? loss > 0 : loss == 0) && (expected > 0 || attempts == 0) &&
            (!hit && !native || walls == (name == "two-pass" ? 2 : 1)) &&
            (directed || native || acquired || name=="no-goggles" || name=="cost-visual" && token.HasValue) &&
            attempts == (native ? 0 : expected) && !actor.IsKeyDown(InputType.Aim) && !actor.IsKeyDown(InputType.Shoot);
        if (name is "lose" or "broken-goggles")
            ok &= charged && reason == CombatReason.SensorLost && !agent.ObservedContacts.Any(c=>c.Key==token);
        if (name == "no-goggles") ok &= !acquired && token==null && !agent.ObservedContacts.Any(c=>c.Source==Source.Thermal);
        if (name == "cancel") ok &= charged;
        if (name is "multi" or "physical") ok &= reason == CombatReason.UnknownBallistics;
        if (name == "too-far") ok &= reason == CombatReason.OutOfRange;
        if (name is "stop" or "limit" or "two-stop" or "mixed") ok &= reason == CombatReason.InsufficientPenetration;
        if (name is "before" or "behind" or "tail" or "occupied") ok &= reason == CombatReason.OccupiedReach;
        if (name.StartsWith("cost-")) ok &= cost.Count > 50 && cost.PeakCharge > 0;
        if (name == "upgrade") ok &= actor.HeldItems.Contains(weapon) && spare.OwnInventory.AllItems.Any();
        log($"RESULT {name} ok={ok} attempted={attempts} uses={uses} spent={spent} walls={walls} loss={loss} " +
            $"guardLoss={guardHP-guard.Vitality} reason={reason} charged={charged}");
        failed |= !ok;
        tick = 0;
        if (++index < Cases.Length) return false;
        cost.Dispose();
        handle.Dispose();
        log(failed ? "ERROR fire cases" : "DONE fire");
        return true;
    }

}

// Test process only. Count AAF calls into the native ray helpers, excluding
// editor rendering, other controllers, setup and idle frames.
internal sealed class FireCost : IDisposable
{
    static FireCost current;
    readonly Harmony hook = new("local.fire.measure");
    readonly List<(double Us, long Bytes, int Rays)> samples = new(128);
    bool installed, measuring;
    long start, bytes;
    int rays;
    internal int Count => samples.Count;
    internal float PeakCharge;

    internal void Start()
    {
        if (!installed)
        {
            hook.Patch(AccessTools.Method(typeof(CharacterAgent), "PrepareCombat"),
                prefix: new HarmonyMethod(typeof(FireCost), nameof(Begin)),
                postfix: new HarmonyMethod(typeof(FireCost), nameof(End)));
            foreach (var (type, method) in new[] { (typeof(Submarine), "PickBodies"),
                (typeof(Submarine), "CheckVisibility"), (typeof(Projectile), "DoRayCast") })
                hook.Patch(AccessTools.Method(type, method), prefix: new HarmonyMethod(typeof(FireCost), nameof(Ray)));
            installed = true;
        }
        samples.Clear();
        PeakCharge = 0;
        current = this;
    }

    static void Begin()
    {
        if (current == null) return;
        current.rays = 0;
        current.measuring = true;
        current.bytes = GC.GetAllocatedBytesForCurrentThread();
        current.start = Stopwatch.GetTimestamp();
    }

    static void Ray()
    {
        if (current?.measuring == true) current.rays++;
    }

    static void End()
    {
        if (current?.measuring != true) return;
        current.measuring = false;
        current.samples.Add((Stopwatch.GetElapsedTime(current.start).TotalMicroseconds,
            GC.GetAllocatedBytesForCurrentThread() - current.bytes, current.rays));
    }

    internal void Report(string name, Action<string> log)
    {
        current = null;
        var warm = samples.Skip(15).OrderBy(s => s.Us).ToArray();
        if (warm.Length == 0) throw new Exception("No samples");
        log($"COST {name} n={warm.Length} calls={warm.Average(s => s.Rays):F2} bytes={warm.Average(s => s.Bytes):F0} " +
            $"medianUs={warm[warm.Length/2].Us:F2} p95Us={warm[(int)(warm.Length*.95)].Us:F2} charge={PeakCharge:F2}");
    }

    public void Dispose()
    {
        current = null;
        hook.UnpatchSelf();
    }
}
