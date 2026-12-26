using AdvancedAIFramework.API;
using PolicyProbe;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

// T1 continuous ladder in AAF-PFO-NavLab. A real projectile must leave the gun while attached.
internal sealed class LadderFireTrial
{
    readonly AICharacter actor;
    readonly Vector2 origin;
    readonly Action<string> log;
    readonly CharacterAgent agent;
    readonly IDisposable handle;
    readonly LadderCase test;
    readonly CharacterAgent peer;
    readonly PerceptionTrial.HostAction work;
    readonly IDisposable registration;
    readonly HashSet<long> pausePlans = [];
    int peerUpdates;
    EventCursor cursor;
    Projectile round;
    RangedWeapon gun;
    readonly int sample;
    readonly Vector2 direction;
    readonly bool sweep;
    readonly bool descending;
    readonly AICharacter obstruction;
    bool injected, blocked;
    bool entered, confirmed;
    internal bool Passed { get; private set; }
    int tick, attempts, uses, pauses;
    long lastAttempt;
    bool requested, resumed, aimed, climbed;
    InputDecision previous;
    public LadderFireTrial(AICharacter[] crew, Vector2 origin, Action<string> log, int sample = -1, LadderCase test = LadderCase.Solo)
    {
        this.test = test;
        this.sample = sample;
        sweep = sample >= 0;
        direction = (sample % 4) switch { 1 => -Vector2.UnitX, 2 => Vector2.UnitY, 3 => -Vector2.UnitY, _ => Vector2.UnitX };
        this.origin = origin;
        this.log = log;
        actor = crew[0];
        foreach (var other in crew.Skip(1))
        {
            other.AIController.Enabled = false;
            other.TeleportTo(origin + new Vector2(200,110));
        }
        descending = sample >= 16;
        if (sample == 13) obstruction = crew[1];
        actor.TeleportTo(origin + new Vector2(-2416,descending ? 1134 : 622));
        actor.AnimController.Collider.ResetDynamics();
        actor.Info.SetSkillLevel("weapons".ToIdentifier(),100);
        foreach (var item in actor.HeldItems.ToArray()) item.Drop(actor);
        agent = new(actor) { EnablePolicyCombat = true, EnableDirectedFire = true, EnableLadderFire = sample != 10 };
        CharacterAgent.Trace = s => { if (s.StartsWith("route") || s.Contains("writer=AAF")) log(s); };
        var goal = origin + new Vector2(-2416,descending ? 622 : 1134);
        agent.SetGoal(goal);
        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs[(sample == 11 ? "aaffirecharged" : "aaffirestandard").ToIdentifier()],actor.Inventory,
            onSpawned: item =>
            {
                gun = item.GetComponent<RangedWeapon>();
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["aaffirenormal".ToIdentifier()],
                    item.OwnInventory,onSpawned: ammo => round = ammo.GetComponent<Projectile>());
            },slot: InvSlotType.RightHand);
        var policy = new LadderPolicy(new(goal.X,goal.Y),origin.Y,new(direction.X,direction.Y),test);
        var lifetime = TimeSpan.FromSeconds(sample == 12 ? .12 : test is LadderCase.Expire or LadderCase.ExpireOnce ? .3 : 3);
        if (test == LadderCase.Solo)
        {
            if (!CharacterPolicies.TryBind("Ladder",actor,agent,policy,new() { ActionLifetime=lifetime },
                out var single,out var error)) throw new Exception(error.ToString());
            handle = single;
        }
        else
        {
            if (!CharacterPolicies.TryCreateGroup("Ladder",new PerceptionTrial.Orders(),policy,
                new() { DecisionFrequency=test==LadderCase.Team4 ? 4 : 10, ActionLifetime=lifetime },
                out var group,out var error)) throw new Exception(error.ToString());
            handle = group;
            if (!group.TryBind(actor,agent,out _,out error)) throw new Exception(error.ToString());
            if (test == LadderCase.Pair)
            {
                crew[1].AIController.Enabled = true;
                var key = new CustomActionKey("trial","sample",1);
                work = new();
                registration = CustomActions.Register(key,work);
                peer = new(crew[1]) { AllowedCustomActions=[key] };
                if (!group.TryBind(crew[1],peer,out _,out error)) throw new Exception(error.ToString());
            }
        }
        log($"LADDER provider={NavigationServices.Current?.Provider} actor={actor.ID} test={test}");
    }

    public bool Tick()
    {
        tick++;
        var d = agent.LastInput;
        entered |= actor.IsClimbing && actor.WorldPosition.Y-origin.Y > 700;
        if (gun != null && round != null && gun.LastProjectile == round) confirmed = true;
        if (sample == 13 && (d.Stopped || injected))
        {
            injected = true;
            obstruction.TeleportTo(origin + new Vector2(-2416,615));
            blocked |= d.Reason == InputBlock.Traffic;
        }
        if (sample == 14 && d.Stopped && !injected)
        {
            injected = true;
            gun.Item.Drop(actor);
        }
        if (sample == 15 && d.Stopped && !injected)
        {
            injected = true;
            actor.SetInput(InputType.Use,false,true);
        }
        else if (sample == 15 && injected && !blocked)
        {
            blocked = d.Blocker == InputBehavior.External;
            actor.SetInput(InputType.Use,false,false);
        }
        var p = agent.Progress;
        if (d.Step != previous.Step)
        {
            if (d.Stopped)
            {
                pauses++;
                if (p.PlanId is long plan && pausePlans.Add(plan) && peer?.Progress.PlanId == plan) peerUpdates++;
            }
            if (d.LadderPhase == LadderFirePhase.Aiming) aimed = true;
            if (actor.IsClimbing && !d.Stopped && actor.AnimController.TargetMovement.Y * (descending ? -1 : 1) > 0)
            {
                climbed = true;
                resumed |= uses > 0;
            }
            if (tick%10 == 0 || d.Stopped || d.Reason != previous.Reason)
                log($"L pos={actor.WorldPosition-origin} vy={actor.AnimController.movement.Y} simple={actor.AnimController.SimplePhysicsEnabled} {d}");
            previous = d;
        }
        var page = agent.RequestEvents.Read(cursor);
        cursor = page.Next;
        foreach (var entry in page.Events)
        {
            var e = entry.Value;
            log($"L event={e} climbing={actor.IsClimbing} stopped={d.Stopped}");
            if (e.Status == CombatStatus.Rejected) throw new Exception("Unexpected rejection "+e);
            requested |= e.Status == CombatStatus.Accepted;
            if (e.LastAttemptStep > lastAttempt) { lastAttempt = e.LastAttemptStep; attempts++; }
            if (e.Status == CombatStatus.Executed)
            {
                if (!actor.IsClimbing || !d.Stopped || !aimed || d.LadderPhase != LadderFirePhase.Firing)
                    throw new Exception("Shot outside stable hold");
                uses++;
            }
        }
        if (!p.Arrived && p.State != NavigationState.Failed && tick < 1000) return false;
        bool spent = round != null && (round.Item.Removed || round.Item.ParentInventory == null);
        bool expected = (sample < 10 || descending) && test is not (LadderCase.Redirect or LadderCase.Expire or LadderCase.ExpireOnce or LadderCase.Cancel);
        Passed = requested && climbed && entered && p.Arrived &&
            (peer == null || peerUpdates >= 2 && work is { Ticks:12, Effects:1, Disposals:1 } &&
                work.Plans.Count(pausePlans.Contains) >= 2) &&
            (test is LadderCase.Solo or LadderCase.Redirect or LadderCase.Cancel || pausePlans.Count >= 2) && (expected
            ? aimed && resumed && pauses > 2 && uses == 1 && attempts == 1 && spent && confirmed
            : uses == 0 && attempts == 0 && !spent && !confirmed && (sample switch
              {
                  12 => pauses > 0,
                  _ when test != LadderCase.Solo => pauses > 0,
                  13 or 15 => injected && blocked,
                  14 => injected,
                  _ => pauses == 0
              }));
        CharacterAgent.Trace = null;
        if (work != null) log($"PEER plans={work.Plans.Count} overlap={work.Plans.Count(pausePlans.Contains)} ticks={work.Ticks} effects={work.Effects} disposals={work.Disposals}");
        handle.Dispose();
        registration?.Dispose();
        log($"{(sweep ? "RESULT" : Passed ? "DONE" : "ERROR")} ladder case={sample} pass={Passed} test={test} plans={pausePlans.Count} peer={peerUpdates} descending={descending} injected={injected} blocked={blocked} direction={direction} projectile={confirmed} requested={requested} climbed={climbed} aimed={aimed} paused={pauses} resumed={resumed} uses={uses} attempts={attempts} spent={spent} state={p.State} reason={p.Reason}");
        return true;
    }
}
