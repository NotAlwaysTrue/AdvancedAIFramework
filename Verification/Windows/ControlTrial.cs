using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

// Fresh process per repetition. Each case starts with a new binding and reset crew.
internal sealed class TrialSequence(string mode, Action<string> log)
{
#if LOCAL_PROBE
    PerceptionExamples examples;
    PerceptionCost cost;
    PerceptionWorld world;
#endif
    PerceptionTrial perception;
    SafetyTrial safety;
    CustomTrial custom;
    LadderFireTrial ladder;
    int ladderIndex;
    bool ladderFailure;
    FireTrial fire;
    StationTrial station;
    SessionTrial session;
    TransitionTrial handoff;
    TerrainTrial terrain;
    AICharacter[] crew;
    Vector2 offset;
    ControlTrial current;
    Queue<string> cases;
    int nativeTicks, settling;
    static readonly string[] navigation = ["pure","control","preset","yield","yieldlock","parallel"];
    static readonly string[] boundaries = ["expire","cancel","identity","stun","rebind"];
    internal static bool Handles(string name) => name is "safety" or "perceptionexamples" or "perceptionworld" or "perceptiondock" or "perceptioncost" or "perception" or "custom" or "ladder" or "ladderpair" or "laddergroup" or "ladderbatch" or "fire" or "station" or "session" or "handoff" or "terrain" or "dock" or "suite" or "melee" or "boundary" or "native" ||
        navigation.Contains(name) || boundaries.Contains(name);

    public void Start(AICharacter[] actors, Vector2 origin)
    {
#if LOCAL_PROBE
        if (mode=="perceptionexamples") { examples=new(actors,origin,log); return; }
        if (mode is "perceptionworld" or "perceptiondock") { world=new(mode,actors,origin,log); return; }
        if (mode=="perceptioncost") { cost=new(actors,origin,log); return; }
#endif
        if (mode=="safety") { safety=new(actors,origin,log); return; }
        if (mode=="perception") { perception=new(actors,origin,log); return; }
        if (mode=="custom") { custom=new(actors,origin,log); return; }
        if (mode is "ladderbatch" or "laddergroup")
        {
            crew = actors;
            offset = origin;
            ladder = new(crew,offset,log,0);
            return;
        }
        if (mode=="ladderpair"){ladder=new(actors,origin,log,test:PolicyProbe.LadderCase.Pair);return;}
        if (mode=="ladder"){ladder=new(actors,origin,log);return;}
        if (mode=="fire"){fire=new(actors,origin + new Vector2(0,366),log);return;}
        if (mode=="station"){station=new(actors,origin,log);return;}
        if (mode=="session"){session=new(actors,origin,log);return;}
        if (mode=="handoff"){handoff=new(actors,origin,log);return;}
        if (mode is "terrain" or "dock")
        {
            terrain = new(mode, actors, origin, log);
            return;
        }
        crew = actors;
        if (mode == "suite")
        {
            // A spare bot can spawn exactly on the stationary enemy. Native AI
            // must remain free to withhold fire when a friendly is in the way.
            foreach (var spare in crew.Skip(2))
            {
                spare.AIController.Enabled = false;
                spare.ClearInputs();
                spare.AnimController.TargetMovement = Vector2.Zero;
                spare.AnimController.Collider.ResetDynamics();
                spare.TeleportTo(origin + new Vector2(-720,110));
                log($"BYSTANDER id={spare.ID} pos={spare.WorldPosition-origin}");
            }
            log("SUITE clearLane=True");
        }
        // The B room has a hatch at x=-64..64. Its PFO route may require
        // crouching between contacts. Use the continuous floor one deck up
        // for walking attacks, with the same distances and policy windows.
        offset = mode is "melee" or "directed" or "once" or "swap" or "crossing" or "mixed"
            ? origin + new Vector2(0,256) : origin;
        cases = new(mode switch
        {
            "suite" => navigation,
            "boundary" => boundaries,
            "melee" => actors.Length >= 3 ? ["crossing","once","directed","swap","mixed"] : ["once","directed","mixed"],
            _ => new[] { mode }
        });
        Prepare();
    }

    private void Prepare()
    {
        if (mode is not ("melee" or "once" or "swap" or "directed" or "crossing"))
        {
            Begin();
            return;
        }
        // Equal equipment and observation baseline for every repetition. Native AI
        // can stow the knife between cases. Do not alter the real equip cooldown.
        foreach (var bot in crew)
        {
            bot.AIController.Enabled = false;
            bot.SetOriginalTeamAndChangeTeam(crew[0].TeamID, true);
            bot.CharacterHealth.RemoveAllAfflictions();
            bot.ClearInputs();
            bot.AnimController.TargetMovement = Vector2.Zero;
        }
        var actor = crew[0];
        if (!actor.HeldItems.Any(i => i.Prefab.Identifier == "divingknife".ToIdentifier()))
            Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["divingknife".ToIdentifier()], actor.Inventory,
                onSpawned: item => {
                    if (!actor.Inventory.TryPutItem(item,actor,item.AllowedSlots.Where(s =>
                        (s & (InvSlotType.RightHand | InvSlotType.LeftHand)) != 0)))
                        throw new Exception("Unable to equip trial weapon");
                });
        settling = 120;
    }

    private void Begin()
    {
        string name = cases.Dequeue();
        log($"CASE {name}");
        foreach (var bot in crew)
        {
            if (bot.IsDead || bot.Removed) throw new Exception("Lost fixture actor");
            bot.SetOriginalTeamAndChangeTeam(crew[0].TeamID, true);
            bot.CharacterHealth.RemoveAllAfflictions();
            bot.SetStun(0, true);
            bot.ClearInputs();
            bot.AnimController.TargetMovement = Vector2.Zero;
            bot.AnimController.Collider.ResetDynamics();
        }
        if (name == "native")
        {
            crew[0].TeleportTo(offset + new Vector2(-276,110));
            crew[1].TeleportTo(offset + new Vector2(224,110));
            crew[1].SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
            return;
        }
        ((HumanAIController)crew[0].AIController).ObjectiveManager.CreateAutonomousObjectives();
        current = new(name, line => log(cases.Count == 0 || !line.StartsWith("DONE ") ? line : "END " + line[5..]));
        current.Start(crew, offset);
    }

    public bool Tick()
    {
#if LOCAL_PROBE
        if (examples != null) return examples.Tick();
        if (world != null) return world.Tick();
        if (cost != null) return cost.Tick();
#endif
        if (safety != null) return safety.Tick();
        if (perception != null) return perception.Tick();
        if (custom != null) return custom.Tick();
        if (ladder != null)
        {
            if (!ladder.Tick()) return false;
            if (mode is not ("ladderbatch" or "laddergroup")) return true;
            ladderFailure |= !ladder.Passed;
            if (++ladderIndex == (mode=="laddergroup" ? Enum.GetValues<PolicyProbe.LadderCase>().Length : 26))
            {
                log((ladderFailure ? "ERROR " : "DONE ") + mode);
                return true;
            }
            ladder = mode=="laddergroup" ? new(crew,offset,log,0,(PolicyProbe.LadderCase)ladderIndex) : new(crew,offset,log,ladderIndex);
            return false;
        }
        if (fire != null) return fire.Tick();
        if (station != null) return station.Tick();
        if (session != null) return session.Tick();
        if (handoff != null) return handoff.Tick();
        if (terrain != null) return terrain.Tick();
        if (mode == "native")
        {
            if (++nativeTicks % 30 == 0)
                log($"NATIVE tick={nativeTicks} x={crew[0].WorldPosition.X-offset.X} targetHP={crew[1].Vitality} objective={((HumanAIController)crew[0].AIController).ObjectiveManager.CurrentObjective?.GetType().Name}");
            if (nativeTicks < 420) return false;
            log("DONE native unbound");
            return true;
        }
        if (settling > 0)
        {
            if (--settling == 0)
            {
                var item = crew[0].HeldItems.First(i => i.Prefab.Identifier == "divingknife".ToIdentifier());
                var weapon = item.GetComponent<MeleeWeapon>();
                if (weapon.hitting || weapon.reloadTimer > 0) throw new Exception("Weapon not ready");
                log($"READY case={cases.Peek()} item={item.ID} reload={weapon.reloadTimer} hp={crew[1].Vitality}");
                crew[0].AIController.Enabled = true;
                Begin();
            }
            return false;
        }
        if (!current.Tick()) return false;
        if (cases.Count == 0) return true;
        Prepare();
        return false;
    }
}

// Runs in the isolated editor or on the loopback server. No client-side control in multiplayer.
internal sealed class ControlTrial(string mode, Action<string> log)
{
    private CharacterAgent agent;
    private IAgentHandle handle;
    private AICharacter actor, enemy, other;
    private CharacterRef first;
    private Vector2 origin;
    private double start;
    private bool contact, friendly, injected;
    private double yieldedAt;
    private EventCursor cursor;
    private double pausedAt;
    private int releasedCommands;

    // Keep the path fixed when swapping which registered actor is encountered first.
    public void Start(AICharacter[] crew, Vector2 offset)
    {
        origin = offset;
        actor = crew[0];
        enemy = crew[1];
        // A spare security bot must not attack the fixture and contaminate Off or C.
        foreach (var bystander in crew.Skip(1))
        {
            bystander.AIController.Enabled = false;
            bystander.AnimController.TargetMovement = Vector2.Zero;
        }
        bool directed = mode is "expire" or "cancel" or "identity" or "directed" or "swap" or "mixed" or "once" or "crossing";
        if (mode is "swap" or "crossing" && crew.Length < 3) throw new Exception("Three bots required");
        actor.TeleportTo(origin + new Vector2(-276,110));
        enemy.TeleportTo(origin + new Vector2(!directed ? 224 : mode == "swap" ? 108 : -108,110));
        if (directed)
        {
            if (crew.Length > 2)
            {
                other = crew[2];
                other.TeleportTo(origin + new Vector2(mode == "crossing" ? -78 : mode == "swap" ? -108 : 108,110));
            }
            var held = actor.HeldItems.FirstOrDefault(i => i.Prefab.Identifier == "divingknife".ToIdentifier());
            if (held != null) log($"KIT item={held.ID} equipped=True");
            else Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["divingknife".ToIdentifier()], actor.Inventory,
                onSpawned: knife =>
                {
                    bool equipped = actor.Inventory.TryPutItem(knife,actor,knife.AllowedSlots.Where(slot =>
                        (slot & (InvSlotType.RightHand | InvSlotType.LeftHand)) != 0));
                    log($"KIT item={knife.ID} equipped={equipped}");
                });
        }
        Bind();
    }

    private Item initialKnife;
    private bool checkedKit, readyKit;

    private void Bind()
    {
        agent = new(actor)
        {
            EnableVanillaCombat = true, EnablePolicyCombat = true,
            YieldToVanillaCombat = mode is "yield" or "yieldlock",
            Vision = new(1000,360,true,1)
        };
        if (mode == "preset") agent.SetPath([origin + new Vector2(-60,110),origin + new Vector2(234,110)]);
        else agent.SetGoal(origin + new Vector2(234,110));
        if (start == 0) start = AgentRuntime.Metrics.SimulationTime;
        bool prime = mode is "once" or "directed" or "swap" or "crossing" or "mixed";
        if (prime) start += 2;
        var strategy = new PolicyProbe.ControlScenario(mode,new(origin.X+234,origin.Y+110),start);
        if (!CharacterPolicies.TryBind("ControlTrial",actor,agent,strategy,
            new() { ActionLifetime = TimeSpan.FromSeconds(mode=="expire" ? .05 : .6) },out handle,out var error))
            throw new Exception(error.ToString());
        if (mode=="identity")
        {
            first = agent.TrackCharacter(enemy);
            if (agent.TrackCharacter(enemy) != first) throw new Exception("Unstable identity");
        }
        // Keep the prepared kit equipped across the initial asynchronous decision.
        // Only movement is staged here. Attack requests still come from the policy.
        if (prime)
        {
            initialKnife = actor.HeldItems.FirstOrDefault(i => i.Prefab.Identifier == "divingknife".ToIdentifier());
            // Complete the native-to-framework handoff at rest. Equip cooldown
            // must have expired before starting the timed walk and combat window.
            var initial = agent.Observe();
            agent.ApplyAction(new(new(initial.Movement.Version,Motion.Stop,default),initial.Epoch));
            log($"PRIME mode={mode} source=Off");
        }
        CharacterAgent.Trace = line => log((handle.Context.SimulationTime < start ? "PREP " : "") + $"TRACE x={actor.WorldPosition.X-origin.X} hp={enemy.Vitality} other={other?.Vitality} enemyX={enemy.WorldPosition.X-origin.X} otherX={other?.WorldPosition.X-origin.X} grounded={actor.AnimController.OnGround} water={actor.AnimController.InWater} keyAim={actor.IsKeyDown(InputType.Aim)} keyShoot={actor.IsKeyDown(InputType.Shoot)} keyUse={actor.IsKeyDown(InputType.Use)} disabled={HumanAIController.DisableCrewAI} canAim={actor.CanAim} canInteract={actor.CanInteract} {line}");
        log($"BIND mode={mode} actor={actor.ID} enemy={enemy.ID} other={other?.ID} provider={NavigationServices.Current?.Provider} version={NavigationServices.Version} round={NavigationServices.Current?.RoundId} reason={NavigationServices.SelectionReason} game={typeof(Character).Assembly.GetName().Version}");
    }

    public bool Tick()
    {
        double time = handle.Context.SimulationTime - start;
        // One native update can run before the asynchronous binding first owns input.
        // Finish equipping the fixture during the neutral setup window only.
        if (!checkedKit && initialKnife != null && time > -1.98 && time < -1.75)
        {
            checkedKit = true;
            bool stowed = !actor.HeldItems.Contains(initialKnife);
            if (stowed && (!actor.HasItem(initialKnife) ||
                !actor.Inventory.TryPutItem(initialKnife,actor,initialKnife.AllowedSlots.Where(slot =>
                    (slot & (InvSlotType.RightHand | InvSlotType.LeftHand)) != 0))))
                throw new Exception("Lost prepared weapon before contact");
            log($"SETUP item={initialKnife.ID} stowed={stowed} time={time} condition={initialKnife.Condition}");
        }
        if (time < 0) return false;
        if (initialKnife != null && !readyKit)
        {
            var weapon = initialKnife.GetComponent<MeleeWeapon>();
            if (!checkedKit || !actor.HeldItems.Contains(initialKnife) || weapon.hitting || weapon.reloadTimer > 0)
                throw new Exception("Knife not ready at walk start");
            readyKit = true;
            log($"WALKREADY item={initialKnife.ID} reload={weapon.reloadTimer} time={time} lane=center");
        }
        if (!contact && time > .18 && mode is not ("control" or "preset" or "rebind" or "stun"))
        {
            contact = true;
            enemy.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
            other?.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
            log("CONTACT");
        }
        if (yieldedAt == 0 && agent.Progress.State == NavigationState.Yielded)
        { yieldedAt = time; log("YIELD"); }
        if (yieldedAt > 0 && !friendly && time > yieldedAt + 1.2)
        { friendly = true; enemy.SetOriginalTeamAndChangeTeam(actor.TeamID,true); log("FRIENDLY"); }
        if (!injected && time > .55)
        {
            injected = true;
            if (mode == "stun") { actor.SetStun(.45f); log($"STUN step={handle.Context.SimulationStep}"); }
            if (mode == "identity")
            {
                var previous = first;
                var before = agent.ObservedContacts;
                if (!agent.UntrackCharacter(previous)) throw new Exception("Unknown token");
                var remaining = agent.ObservedContacts;
                if (remaining.Length != before.Length - 1) throw new Exception("Stale contact after revoke");
                var current = agent.TrackCharacter(enemy);
                if (!remaining.SequenceEqual(agent.ObservedContacts)) throw new Exception("Tracking bypassed vision");
                if (current == previous || agent.UntrackCharacter(previous)) throw new Exception("Reused token");
                log($"IDENTITY old={previous.Revision} new={current.Revision} id={current.EntityId} contacts={before.Length}->{remaining.Length}");
            }
            if (mode == "rebind")
            {
                var old = agent.Observe();
                var step = handle.Context.SimulationStep;
                handle.Dispose();
                Bind();
                var fresh = agent.Observe();
                if (fresh.Epoch == old.Epoch || old.Targets.Intersect(fresh.Targets).Any())
                    throw new Exception("Rebound stale scope");
                agent.ApplyAction(new(new(fresh.Movement.Version,Motion.Stop,default),old.Epoch));
                log($"REBIND old={old.Epoch} new={fresh.Epoch} step={step} now={handle.Context.SimulationStep}");
            }
        }
        var page = agent.ControlEvents.Read(cursor);
        foreach (var entry in page.Events)
        {
            log($"CONTROL {entry.Value}");
            if (entry.Value.Order != ControlOrder.Return) continue;
            if (mode=="yieldlock" && entry.Value.Previous.State!=NavigationState.Yielded)
                throw new Exception("Return did not exercise a yielded controller");
            var current = agent.Observe();
            if (!current.Returned || current.Epoch == entry.Value.Epoch) throw new Exception("Return lock missing");
            // An old command must not displace the acknowledged handoff.
            agent.ApplyAction(new(new(current.Movement.Version,Motion.Walk,Vector2.UnitX),entry.Value.Epoch));
            releasedCommands = agent.Commands;
            if (!handle.Pause()) throw new Exception("Pause failed");
            pausedAt = time;
        }
        if (pausedAt > 0 && time >= pausedAt + .25)
        {
            if (!handle.Resume() || !agent.Observe().Returned || agent.Commands != releasedCommands)
                throw new Exception("Lost return lock across pause");
            log($"RESUME locked=True commands={agent.Commands}");
            pausedAt = 0;
        }
        cursor = page.Next;
        // Native AI can sprint away during Return. Keep combat deadlines fixed
        // and observe the post-Retake journey for two additional seconds.
        if (time < (mode is "directed" or "swap" or "mixed" ? 10 : 8)) return false;
        log($"DONE mode={mode} arrived={agent.Progress.Arrived} state={agent.Progress.State} yielded={yieldedAt} hp={enemy.Vitality} other={other?.Vitality} commands={agent.Commands} controls={cursor.Sequence}");
        CharacterAgent.Trace = null;
        handle.Dispose();
        return true;
    }
}
