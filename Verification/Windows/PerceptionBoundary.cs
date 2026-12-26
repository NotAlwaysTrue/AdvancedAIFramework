using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Microsoft.Xna.Framework;
using PolicyProbe;

// Exercise the ordinary path, including real scheduling and a worker consuming only contract values.
internal sealed class PerceptionBoundary
{
    private readonly AICharacter actor;
    private readonly Action<string> log;
    private Character target;
    private readonly Recorder policy = new();
    private CharacterAgent controller;
    private IAgentHandle handle;
    private int ticks, phase;
    private readonly PausedWorker worker=new();
    private int started;
    private bool hidden, offPhase;
    private long episode, lastStep;
    private ContactKey key;
    private const int Period=5;

    public PerceptionBoundary(AICharacter[] crew, Action<string> log)
    {
        this.log=log;
        actor=crew[0];
        target=crew[1];
        target.TeleportTo(actor.WorldPosition+new Vector2(125,0));
        target.AnimController.Collider.ResetDynamics();
        Bind();
    }

    private void Bind()
    {
        controller=new CharacterAgent(actor)
        {
            Vision=new(900,360,true,Period),
            EnvironmentVisible=(_,other)=>!hidden && other==target
        };
        if (!CharacterPolicies.TryBind("boundary",actor,controller,policy,
                new(){DecisionFrequency=20},out handle,out var error)) throw new Exception("boundary "+error);
        episode=handle.Context.EpisodeId;
    }

    private void Transition(Func<bool> transition)
    {
        controller.ReportOrder(new("discard-before-transition"));
        if (!transition() || handle.Context.EpisodeId<=episode || !controller.ObservedContacts.IsEmpty)
            throw new Exception("stale observer scope "+phase);
        episode=handle.Context.EpisodeId;
        controller.ReportOrder(new("explicit",ReportedPosition:new(17,19)));
        phase++;
    }

#if LOCAL_PROBE
    private void Spawn(ushort id=Entity.NullEntityID)
    {
        target=Character.Create(actor.SpeciesName,actor.WorldPosition+new Vector2(110,0),
            "perception-boundary",id:id,hasAi:false,createNetworkEvent:false,spawnInitialItems:false);
        target.SetOriginalTeamAndChangeTeam(actor.TeamID,true);
        if (id!=Entity.NullEntityID && (target.ID!=id || !ReferenceEquals(Entity.FindEntityByID(id),target)))
            throw new Exception("entity id reuse not exercised");
    }
#endif

    public bool Tick()
    {
        if (++ticks>260 || handle.State==AgentState.Stopped && phase!=7)
            throw new Exception($"boundary {phase} episode={episode} {handle.StopReason} {handle.Metrics.LastError}");
        if (phase==9)
        {
            if (worker.ThreadId==0) return false;
            if (worker.TimedOut || worker.ThreadId==Environment.CurrentManagedThreadId || handle.Metrics.Failures!=0)
                throw new Exception("slow policy stalled simulation");
            if (started==0)
            {
                controller.ReportOrder(new("during-wait"));
                started=ticks;
            }
            if (ticks-started<12) return false;
            worker.Release();
            if (!worker.Received || handle.Metrics.Applied<2) return false;
            if (handle.Metrics.Skipped==0) throw new Exception("missing backpressure");
            log($"PASS worker held for 12 steps, simulation advanced skipped={handle.Metrics.Skipped} order recovered");
            handle.Dispose();
            log("DONE perception");
            return true;
        }
        if (phase==7)
        {
            if (handle.State!=AgentState.Stopped) return false;
            if (handle.StopReason!=AgentStopReason.InvalidTarget || AgentRuntime.Find(handle.Id)!=null)
                throw new Exception("retained after losing control");
            actor.AIController.Enabled=true;
            Bind();
            phase=8;
        }
        while (policy.Frames.TryDequeue(out var frame))
        {
            if (frame.Scope.Binding!=handle.Id || frame.Scope.Episode!=episode) continue; // already in flight
            if (frame.Contacts.Any(c=>c.Step!=frame.Step) || frame.Delta.Events.Any(e=>e.Order?.Instruction=="discard-before-transition"))
                throw new Exception("stale frame "+phase);
            if (frame.Delta.Events.Any(e=>e.Order?.ReportedPosition==new System.Numerics.Vector2(17,19)))
                explicitCount++;
            var contact=frame.Contacts.SingleOrDefault();
            bool visible=contact!=default;
            switch (phase)
            {
                case 0 when visible:
                    key=contact.Key;
                    if (frame.Step%Period==handle.Id%Period) continue;
                    offPhase=true;
                    hidden=true;
                    lastStep=handle.Context.SimulationStep;
                    phase=1;
                    return false;
                case 1 when frame.Step>lastStep:
                    if (visible || !frame.Delta.Events.Any(e=>e.Change==Change.Lost && e.Contact?.Key==key))
                        throw new Exception("loss during stagger");
                    hidden=false;
                    if (!handle.Pause() || !handle.Resume()) throw new Exception("pause/resume");
                    Transition(handle.StartEpisode);
                    return false;
                case 2 or 3 or 4 when visible:
                    if (key==contact.Key || explicitCount!=phase-1 || !offPhase) throw new Exception("episode isolation");
                    key=contact.Key;
                    if (phase==2) Transition(handle.ResetEpisode);
                    else if (phase==3) Transition(handle.EndEpisode);
                    else
                    {
                        log("PASS phased discovery fresh off-phase delivery loss pause start reset end explicit coordinates");
#if LOCAL_PROBE
                        Spawn();
                        phase=5;
#else
                        Revoke();
#endif
                    }
                    return false;
#if LOCAL_PROBE
                case 5 when visible && key!=contact.Key:
                    key=contact.Key;
                    ushort id=target.ID;
                    target.Remove();
                    Spawn(id);
                    lastStep=handle.Context.SimulationStep;
                    phase=6;
                    return false;
                case 6 when frame.Step>lastStep:
                    removed |= frame.Delta.Events.Any(e=>e.Change==Change.Lost && e.Contact?.Key==key);
                    if (!visible) continue;
                    if (!removed || key==contact.Key) throw new Exception("old key reused");
                    log("PASS removed character ID reused new contact key and loss event");
                    target.Remove();
                    Revoke();
                    return false;
#endif
                case 8:
                    if (frame.Delta.Events.Any(e=>e.Order!=null) || frame.Contacts.Any(c=>c.Key==key))
                        throw new Exception("cross-binding carryover");
                    if (handle.Metrics.Applied==0) continue;
                    handle.Dispose();
                    log("PASS AI control loss detached and clean rebind");
                    controller=new CharacterAgent(actor);
                    if (!CharacterPolicies.TryBind("delayed",actor,controller,worker,
                        new(){DecisionFrequency=20,InferenceTimeout=TimeSpan.FromSeconds(4),ActionLifetime=TimeSpan.FromSeconds(2)},
                        out handle,out var error)) throw new Exception("delayed "+error);
                    phase=9;
                    return false;
            }
        }
        return false;
    }

    private int explicitCount;
#if LOCAL_PROBE
    private bool removed;
#endif
    private void Revoke()
    {
        actor.AIController.Enabled=false;
        phase=7;
    }
}
