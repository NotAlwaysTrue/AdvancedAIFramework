#if LOCAL_PROBE
using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using PolicyProbe;

// All mutations are made by the host fixture, never by the ordinary strategy assembly.
internal sealed class PerceptionWorld
{
    private readonly Action<string> log;
    private readonly AICharacter actor, other;
    private readonly Vector2 origin;
    private readonly bool docking;
    private readonly Door door;
    private DockingPort ownPort, foreignPort;
    private IAgentHandle handle;
    private Recorder recorder;
    private int ticks, age, phase;
    private ObservationFrame baseline;
    private float quiet;
    private Vector2 goal;
    private int reads;

    internal PerceptionWorld(string mode, AICharacter[] actors, Vector2 origin, Action<string> log)
    {
        this.log=log;
        this.origin=origin;
        docking=mode=="perceptiondock";
        actor=actors[0];
        other=actors[1];
        other.AIController.Enabled=false;
        if (!docking)
        {
            door=Item.ItemList.Single(i=>i.Submarine==actor.Submarine &&
                i.Prefab.Identifier=="windoweddoor").GetComponent<Door>();
            log($"FIXTURE window={door.Window} center={door.Item.WorldPosition-origin}");
            if (!door.HasWindow) throw new Exception("missing door window");
        }
        ResetPositions();
        Bind();
    }

    private void ResetPositions()
    {
        if (phase>=6) return;
        if (docking && phase>0)
        {
            ownPort.Door.IsOpen=phase!=1;
            foreignPort.Door.IsOpen=phase!=3;
            if (age==1)
            {
                actor.TeleportTo(ownPort.Item.WorldPosition-new Vector2(150,0));
                other.TeleportTo(foreignPort.Item.WorldPosition+new Vector2(150,0));
                actor.AnimController.Collider.ResetDynamics();
                other.AnimController.Collider.ResetDynamics();
            }
            return;
        }
        var center=docking ? origin+new Vector2(0,110) : door.Item.WorldPosition + new Vector2(0,phase==2 ? -64 : 20);
        if (age<=1 || phase==2)
        {
            actor.TeleportTo(center-new Vector2(90,0));
            other.TeleportTo(center+new Vector2(195,0));
            actor.AnimController.Collider.ResetDynamics();
            other.AnimController.Collider.ResetDynamics();
        }
        if (docking) return;
        door.IsOpen=phase==4;
        if (phase is 3 or 4)
        {
            var human=(HumanAIController)actor.AIController;
            human.Hearing=1;
            other.AiTarget.SoundRange=800;
        }
    }

    private void Bind()
    {
        handle?.Dispose();
        age=reads=0;
        recorder=new() { Action=phase==6 ? new(Movement.Navigate,new(goal.X,goal.Y)) : default };
        var c=new CharacterAgent(actor)
        {
            Vision=new(900,360,phase!=1,1),
            EnvironmentVisible=(_,target)=>target==other && phase<5
        };
        if (!CharacterPolicies.TryBind("world",actor,c,recorder,new(){DecisionFrequency=20},out handle,out var error))
            throw new Exception("world bind "+error);
    }

    private void Connect()
    {
        var home=Submarine.MainSub;
        var foreign=Submarine.Loaded.Single(v=>v!=home && v.Info.Name==home.Info.Name);
        DockingPort Port(Submarine sub,bool right) => Item.ItemList
            .Where(i=>i.Submarine==sub && i.GetComponent<DockingPort>()!=null)
            .MaxBy(i=>i.WorldPosition.X*(right?1:-1)).GetComponent<DockingPort>();
        var a=ownPort=Port(home,true);
        var b=foreignPort=Port(foreign,false);
        foreign.SetPosition(foreign.WorldPosition+a.Item.WorldPosition-b.Item.WorldPosition+
            new Vector2(a.DockedDistance*a.Item.Scale,0));
        a.Dock(b);
        a.Lock(false,false);
        if (!home.IsConnectedTo(foreign)) throw new Exception("did not dock");
        log($"FIXTURE docked own={home.ID} other={foreign.ID} rooms={Hull.HullList.Count(h=>h.Submarine==foreign)}");
    }

    private void ChangeHiddenWorld()
    {
        var cabinet=Item.ItemList.First(i=>i.Submarine==actor.Submarine &&
            i.Prefab.Identifier.Value.Contains("cabinet") && i.OwnInventory?.AllItems.Any(it=>it.body!=null)==true &&
            Vector2.DistanceSquared(actor.WorldPosition,i.WorldPosition)>1000*1000);
        var contents=cabinet.OwnInventory.AllItems.First(it=>it.body!=null);
        var old=contents.WorldPosition;
        contents.Drop(null,false);
        contents.SetTransform(cabinet.SimPosition+new Vector2(0.5f,0),0);
        if (contents.ParentInventory!=null || Vector2.DistanceSquared(old,contents.WorldPosition)<1)
            throw new Exception("item did not move");
        var remote=Item.ItemList.Where(i=>i.Submarine==actor.Submarine && i.GetComponent<Door>()!=null)
            .MaxBy(i=>Vector2.DistanceSquared(i.WorldPosition,actor.WorldPosition)).GetComponent<Door>();
        bool wasOpen=remote.IsOpen;
        remote.IsOpen=!wasOpen;
        if (remote.IsOpen==wasOpen || Vector2.DistanceSquared(remote.Item.WorldPosition,actor.WorldPosition)<1000*1000)
            throw new Exception("remote door unchanged");
        log($"FIXTURE removed item={contents.ID} cabinet={cabinet.ID} remote-door={remote.Item.ID}");
    }

    internal bool Tick()
    {
        if (++ticks>950 || handle.State!=AgentState.Running || handle.Metrics.Failures!=0)
            throw new Exception($"world phase={phase} age={age} {handle.StopReason} {handle.Metrics.LastError}");
        age++;
        ResetPositions();
        if (age==20 || age==110) log($"world phase={phase} step={handle.Context.SimulationStep} age={age} frames={recorder.Frames.Count} metrics={handle.Metrics}");
        while (recorder.Frames.TryDequeue(out var frame))
        {
            if (age<16) continue;
            if (frame.Contacts.Any(c=>c.Step!=frame.Step)) throw new Exception("stale contact");
            if (docking)
            {
                int own=Hull.HullList.Count(h=>h.Submarine==Submarine.MainSub);
                if (phase==0)
                {
                    if (frame.Knowledge.Count(k=>k.Feature==Feature.Room)!=own || own==0)
                        throw new Exception("incorrect starting chart");
                    baseline=frame;
                    Connect();
                    phase++;
                    Bind();
                    return false;
                }
                if (!baseline.Knowledge.SequenceEqual(frame.Knowledge)) throw new Exception("chart mutated on docking");
                if (!frame.Self.Available || !other.Enabled || actor.Submarine!=ownPort.Item.Submarine ||
                    other.Submarine!=foreignPort.Item.Submarine || actor.Submarine==other.Submarine ||
                    Vector2.DistanceSquared(actor.WorldPosition,other.WorldPosition)>900*900)
                    throw new Exception("invalid cross-vessel positions");
                log($"DOORS own={ownPort.Door.IsOpen} foreign={foreignPort.Door.IsOpen} contacts={frame.Contacts.Length}");
                if (phase==2 ? frame.Contacts.Length!=1 : !frame.Contacts.IsEmpty)
                    throw new Exception("cross-vessel detection phase="+phase);
                if (phase<3)
                {
                    phase++;
                    Bind();
                    return false;
                }
                // The docking port creates temporary connection hulls on lock. None belong on the starting chart.
                log($"PASS docking frozen home chart initial={baseline.Knowledge.Count(k=>k.Feature==Feature.Room)} current={own} points={frame.Knowledge.Length} after rebind");
                handle.Dispose();
                log("DONE perceptiondock");
                return true;
            }

            if (phase==6)
            {
                if (!frame.Self.Arrived || Vector2.DistanceSquared(actor.WorldPosition,goal)>80*80) continue;
                log($"PASS restricted navigation arrival provider={NavigationServices.Current?.Provider}");
                handle.Dispose();
                log("DONE perceptionworld");
                return true;
            }
            if (++reads<3) continue;
            if (phase<=2)
            {
                if (!frame.Self.Available || !other.Enabled || !door.IsFullyClosed || (phase==0 ? frame.Contacts.Length!=1 : !frame.Contacts.IsEmpty))
                    throw new Exception($"window phase={phase} open={door.OpenState} contacts={frame.Contacts.Length} head={actor.AnimController.GetLimb(LimbType.Head).WorldPosition-door.Item.WorldPosition} target={other.WorldPosition-door.Item.WorldPosition}");
                if (phase==2) log("PASS same closed window visible through glass denied without windows and through panel");
            }
            if (phase is 3 or 4)
            {
                var sound=frame.Sounds.Where(s=>s.Bearing.X>.9f && s.Estimate.X>frame.Self.Position.X+175)
                    .MaxBy(s=>s.Strength);
                log($"SOUND closed={door.IsClosed} strength={sound.Strength:F2} error={sound.ErrorRadius:F1}");
                if (actor.CurrentHull==other.CurrentHull || sound.ErrorRadius<=0) throw new Exception("sound path");
                if (phase==3) quiet=sound.Strength;
                else
                {
                    if (!door.IsFullyOpen || sound.Strength<=quiet) throw new Exception("no closed-door attenuation");
                    log("PASS neighboring hull closed/open attenuation");
                }
            }
            if (phase==5)
            {
                if (!frame.Contacts.IsEmpty || !frame.Readings.IsEmpty) throw new Exception("hidden world visible");
                if (baseline==null)
                {
                    baseline=frame;
                    ChangeHiddenWorld();
                    age=reads=0;
                    return false;
                }
                if (!baseline.Knowledge.SequenceEqual(frame.Knowledge) || baseline.Combat!=frame.Combat ||
                    frame.Delta.Events.Any(e=>e.Change is Change.Reading or Change.Detected or Change.Feedback))
                    throw new Exception("unobserved mutations changed public data");
                log("PASS hidden inventory item movement and remote door no map, feedback, contact or device changes");
                actor.TeleportTo(origin+new Vector2(-260,110));
                other.TeleportTo(origin+new Vector2(-370,110));
                goal=origin+new Vector2(250,110);
            }
            phase++;
            ResetPositions();
            Bind();
            return false;
        }
        return false;
    }
}
#endif
