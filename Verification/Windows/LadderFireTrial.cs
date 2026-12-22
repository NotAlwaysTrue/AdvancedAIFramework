using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

// T1 continuous ladder in AAF-PFO-NavLab. A real projectile must leave the gun while attached.
internal sealed class LadderFireTrial : IPolicy<ControlSnapshot,ControlIntent>
{
    readonly AICharacter actor;
    readonly Vector2 origin;
    readonly Action<string> log;
    readonly CharacterAgent agent;
    readonly IAgentHandle handle;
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
    public LadderFireTrial(AICharacter[] crew, Vector2 origin, Action<string> log, int sample = -1)
    {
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
        agent.SetGoal(origin + new Vector2(-2416,descending ? 622 : 1134));
        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs[(sample == 11 ? "aaffirecharged" : "aaffirestandard").ToIdentifier()],actor.Inventory,
            onSpawned: item =>
            {
                gun = item.GetComponent<RangedWeapon>();
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["aaffirenormal".ToIdentifier()],
                    item.OwnInventory,onSpawned: ammo => round = ammo.GetComponent<Projectile>());
            },slot: InvSlotType.RightHand);
        if (!AgentRuntime.TryBind("Ladder",actor,agent,this,new() { ActionLifetime = TimeSpan.FromSeconds(3) },
            out handle,out var error)) throw new Exception(error.ToString());
        log($"LADDER provider={NavigationServices.Current?.Provider} actor={actor.ID}");
    }

    readonly AAFExample.ControlPolicy control = new(new AAFExample.NavigatePolicy());
    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot s, CancellationToken token)
    {
        var m = s.Movement;
        if (m.Climbing && m.Position.Y-origin.Y is > 700 and < 1000)
        {
            order ??= CombatRequest.FireDirection(1,AdvancedAIFramework.Navigation.CombatAction.EngageOnce,
                direction,90,s.SimulationTime + (sample == 12 ? .12 : 3));
            control.Current = new("once",order);
        }
        else control.Current = new("off");
        return control.DecideAsync(s,token);
    }
    CombatRequest? order;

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
            if (d.Stopped) pauses++;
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
        bool expected = sample < 10 || descending;
        Passed = requested && climbed && entered && p.Arrived && (expected
            ? aimed && resumed && pauses > 2 && uses == 1 && attempts == 1 && spent && confirmed
            : uses == 0 && attempts == 0 && !spent && !confirmed && (sample switch
              {
                  12 => pauses > 0,
                  13 or 15 => injected && blocked,
                  14 => injected,
                  _ => pauses == 0
              }));
        CharacterAgent.Trace = null;
        handle.Dispose();
        log($"{(sweep ? "RESULT" : Passed ? "DONE" : "ERROR")} ladder case={sample} pass={Passed} descending={descending} injected={injected} blocked={blocked} direction={direction} projectile={confirmed} requested={requested} climbed={climbed} aimed={aimed} paused={pauses} resumed={resumed} uses={uses} attempts={attempts} spent={spent} state={p.State} reason={p.Reason}");
        return true;
    }
}
