using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using PolicyProbe;

internal sealed class PerceptionTrial
{
    private readonly Action<string> log;
    private readonly AICharacter[] crew;
    private readonly Recorder policy = new() { TestThermal=true };
    private readonly List<IAgentHandle> handles = [];
    private readonly Dictionary<ObserverScope,long> cursors = [];
    private readonly HashSet<ObserverScope> commands = [];
    private int ticks;
    private bool blind;
    private bool seen, lost, again;
    private ContactKey key;
    private ObserverScope tracked;
    private int phase, started, held;
    private Item goggles;
    private ContactKey heat;
    private bool extension, medical, revoked, accepted;
    private readonly Recorder team = new();
    private IAgentGroupHandle<ControlSnapshot,ControlIntent> group;
    private IDisposable reader;
    private CharacterAgent observer;
    private readonly Recorder ports = new();
    private readonly List<Item> devices = [];
    private int deviceIndex;
    private readonly Recorder peerPorts = new();
    private IAgentHandle peerHandle;
    private Item peerMonitor;
    private bool simultaneous, peerAfterPowerLoss;
    private bool read, denied;
    private int stale;
    private Item weapon;
    private int heard;
    private readonly InstrumentPolicy instrument = new();
    private readonly HostAction hostAction = new();
    private IDisposable registration;
    private float startX;
    private PerceptionBoundary boundary;

    internal sealed class HostAction : ICustomActionProvider, ICustomActionExecution
    {
        public int Effects, Disposals, Ticks;
        public readonly HashSet<long> Plans = [];
        public bool Validate(in CustomActionRequest request) => request.Payload=="sample" && request.ItemId==null && request.Target==null;
        public ICustomActionExecution Create(in CustomActionRequest request) => this;
        public CustomActionResult Tick(in CustomActionContext context)
        {
            if (context.Plan is long plan) Plans.Add(plan);
            if (++Ticks<12) return new(CustomActionProgress.Running);
            Effects++;
            return new(CustomActionProgress.Succeeded,123,"private details");
        }
        public void Dispose() => Disposals++;
    }
    private bool loaded;
    private readonly string[] names = ["oxygendetector","waterdetector","motiondetector","statusmonitor"];
    private readonly Source[] sources = [Source.Oxygen,Source.Water,Source.Motion,Source.Monitor];

    private void SpawnNext()
    {
        var user=crew[0];
        user.SelectedItem=user.SelectedSecondaryItem=null;
        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs[names[deviceIndex].ToIdentifier()],
            user.Position+new Vector2(25,0),user.Submarine,onSpawned:item=>
            {
                item.GetComponent<Holdable>()?.AttachToWall();
                devices.Add(item);
            });
        read=denied=false;
        Next();
    }

    // Both panels receive a signal for the very same room. A cache keyed by room
    // alone would leak the peer's value, including after the first panel loses power.
    private void StartPeerMonitor()
    {
        var peer=crew[1];
        peer.TeleportTo(crew[0].WorldPosition+new Vector2(75,0));
        peer.AnimController.Collider.ResetDynamics();
        if (!CharacterPolicies.TryBind("peer",peer,new CharacterAgent(peer),peerPorts,new(){DecisionFrequency=20},
            out peerHandle,out var error)) throw new Exception("peer bind "+error);
        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["statusmonitor".ToIdentifier()],
            peer.Position+new Vector2(25,0),peer.Submarine,onSpawned:item=>
            {
                item.GetComponent<Holdable>()?.AttachToWall();
                peerMonitor=item;
            });
    }

    private void TestPeerMonitor(int age)
    {
        if (peerMonitor == null) return;
        var display=peerMonitor.GetComponent<MiniMap>();
        display.PoweredByTinkering=true;
        display.RequireOxygenDetectors=display.RequireWaterDetectors=true;
        Connection.SendSignalIntoConnection(new Signal("79",source:devices[0]),
            peerMonitor.Connections.First(c=>c.Name=="oxygen_data_in"));
        crew[1].SelectedItem=peerMonitor;
        while (peerPorts.Frames.TryDequeue(out var frame))
        foreach (var value in frame.Readings.Where(r=>r.Source==Source.Monitor))
        {
            if (value.Field!="oxygen" || value.Value!="79") throw new Exception("peer monitor cross-talk");
            if (phase==11 && age>25 && read) simultaneous=true;
            if (phase==12 && age>20) peerAfterPowerLoss=true;
        }
    }

    private void TestInstrument()
    {
        if (devices.Count<=deviceIndex) return;
        var item=devices[deviceIndex];
        var user=crew[0];
        var source=sources[deviceIndex];
        var display=item.GetComponent<MiniMap>();
        int age=ticks-started;
        if (display!=null) TestPeerMonitor(age);
        if (phase==12 && stale==0) display.Voltage=0;
        if (phase%2==1 && age>=20)
        {
            if (display!=null)
            {
                display.PoweredByTinkering=true;
                display.RequireOxygenDetectors=display.RequireWaterDetectors=true;
                Connection.SendSignalIntoConnection(new Signal("23",source:devices[0]),
                    item.Connections.First(c=>c.Name=="oxygen_data_in"));
            }
            else
            {
                var panel=item.GetComponent<ConnectionPanel>();
                if (panel.User!=user) panel.Select(user);
                observer.ViewedPort=source==Source.Motion?"state_out":"signal_out";
                item.Connections.First(c=>c.Name==observer.ViewedPort).SendSignal(new Signal("23",source:item));
            }
            user.SelectedItem=item;
        }
        while (ports.Frames.TryDequeue(out var f))
        {
            var values=f.Readings.Where(r=>r.Source==source).ToArray();
            if (display!=null && values.Any(r=>r.Value=="79")) throw new Exception("primary monitor cross-talk");
            if (phase%2==1)
            {
                if (age<20 && values.Length>0) throw new Exception("passive read "+source);
                if (values.Any(r=>r.Value=="23")) read=true;
                if (display!=null && values.Any(r=>r.Field=="water")) throw new Exception("invented input");
            }
            else if (age>15)
            {
                if (values.Length==0) denied=true;
                else if (stale>=65) throw new Exception("stale monitor reading");
                else if (stale==0) throw new Exception("access after revocation "+source);
            }
        }
        if (phase%2==1 && age>40 && read && (display==null || simultaneous))
        {
            if (display!=null)
            {
                display.PoweredByTinkering=false;
                display.Voltage=0;
                if (display.HasPower) throw new Exception("monitor still powered");
            }
            else item.Condition=0;
            Next();
        }
        else if (phase%2==0 && age>=30 && denied)
        {
            if (display!=null)
            {
                display.PoweredByTinkering=true;
                if (++stale<75) return;
                if (!peerAfterPowerLoss) throw new Exception("peer revoked by first panel");
                crew[1].SelectedItem=null;
                peerHandle.Dispose();
                log("PASS two concurrent monitors same room distinct signals=23,79 independent power");
            }
            log("PASS instrument "+source+" denied proximity signal=23 revoked");
            if (++deviceIndex<names.Length)
            {
                if (sources[deviceIndex]==Source.Monitor) StartPeerMonitor();
                SpawnNext();
            }
            else
            {
                user.SelectedItem=null;
                var shooter=crew[1];
                shooter.AIController.Enabled=false;
                shooter.TeleportTo(user.WorldPosition+new Vector2(220,0));
                foreach (var heldItem in shooter.HeldItems.ToArray()) heldItem.Drop(shooter);
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["revolver".ToIdentifier()],shooter.Inventory,
                    slot:InvSlotType.RightHand,onSpawned:gun=>
                    {
                        weapon=gun;
                        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["revolverround".ToIdentifier()],
                            gun.OwnInventory,onSpawned:_=>loaded=true);
                    });
                Next();
            }
        }
        if (age==80 && !read) log($"DIAG {source} equipped={user.HasEquippedItem(goggles)} selected={user.SelectedItem==item} interact={user.CanInteractWith(item,false)} panel={item.GetComponent<ConnectionPanel>()?.User==user} required={item.GetComponent<ConnectionPanel>()?.HasRequiredItems(user,false)} hull={item.CurrentHull!=null} power={display?.HasPower}");
    }

    private sealed class Device : IDeviceReader
    {
        public bool CanRead(in DeviceContext c) => c.User.HasEquippedItem(c.Device);
        public bool TryRead(in DeviceContext c,out string value) { value="fixture"; return true; }
    }

    internal sealed class Orders : ITeamOrders, IGroupAgent<Orders,ControlSnapshot,ControlIntent>
    {
        public System.Collections.Immutable.ImmutableArray<TeamTask> Tasks => [];
        public long Lease(string name) => 1;
        public bool IsValid => true;
        public long ResourceVersion => 1;
        public void OnAttached(GroupContext context) {}
        public Orders Observe() => this;
        public bool ValidatePlan(GroupSnapshot<Orders,ControlSnapshot> snapshot, GroupPlan<ControlIntent> plan) => true;
        public void OnPlanCommitted(GroupPlan<ControlIntent> plan) {}
        public void OnPlanInvalidated(long id, GroupInvalidation reason) {}
        public void OnDetached(AgentStopReason reason) {}
    }

    private sealed class Old : IPolicy<ControlSnapshot,ControlIntent>
    {
        public ValueTask<ControlIntent> DecideAsync(ControlSnapshot s,CancellationToken token) => throw new Exception("raw");
    }

    private void Wear(string name)
    {
        foreach (var item in crew[0].Inventory.AllItems.Distinct().Where(i =>
            crew[0].Inventory.IsInLimbSlot(i, InvSlotType.Head)).ToArray()) item.Drop(crew[0]);
        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs[name.ToIdentifier()],crew[0].Inventory,
            onSpawned:item=>goggles=item,slot:InvSlotType.Head);
    }
    private void Next() { phase++; started=ticks; }

    public PerceptionTrial(AICharacter[] actors,Vector2 origin,Action<string> write)
    {
        log=write;
        crew=actors.Take(2).ToArray();
        if (!CharacterPolicies.IsIsolated(typeof(Recorder))) throw new Exception("policy references rejected");
        if (CharacterPolicies.IsIsolated(typeof(PerceptionTrial))) throw new Exception("host admitted");
        for (int i=0;i<2;i++)
        {
            var actor=crew[i];
            actor.TeleportTo(origin+new Vector2(-80+160*i,366));
            actor.AnimController.Collider.ResetDynamics();
            actor.ClearInputs();
            var agent=new CharacterAgent(actor)
            {
                EnablePolicyCombat=true, EnableCoverFire=true,
                AllowedSensors=SensorKind.Visual|SensorKind.Thermal,
                Vision=new(1000,360,true,1),
                EnvironmentVisible=(user,other)=> !blind && crew.Contains(other),
                InitialKnowledge=[new(Feature.Briefing,"fixture","static",default)]
            };
            if (AgentRuntime.TryBind("legacy",actor,agent,new Old(),new(),out _,out var rejection) ||
                rejection!=BindError.RestrictedPolicyRequired) throw new Exception("old policy admitted");
            if (!CharacterPolicies.TryBind("perception",actor,agent,policy,new(){DecisionFrequency=20},
                out var handle,out var error)) throw new Exception("Bind "+error);
            handles.Add(handle);
            agent.ReportOrder(new("observe","explicit-"+i));
        }
        log($"PASS isolated registration provider={NavigationServices.Current?.Provider}");
    }

    public bool Tick()
    {
        if (boundary != null) return boundary.Tick();
        if (++ticks>1000) throw new Exception($"timeout phase={phase} heat={held} extension={extension} medical={medical} revoked={revoked} team={team.TeamCalls} seen={seen} lost={lost} again={again} members={cursors.Count} commands={commands.Count}");
        while (policy.Frames.TryDequeue(out var f))
        {
            if (!f.Knowledge.Any(k=>k.Feature==Feature.Briefing) || !f.Knowledge.Any(k=>k.Feature==Feature.Room))
                throw new Exception("no map");
            if (phase > 0 && f.Scope.Binding == handles[0].Id)
            {
                if (phase==1 && f.Contacts.FirstOrDefault(c=>c.Source==Source.Thermal) is { Source:Source.Thermal } hit)
                {
                    if (held>0 && heat!=hit.Key || hit.ErrorRadius<=0) throw new Exception("thermal discontinuity");
                    if (f.Combat is { Sequence:1, Outcome:Outcome.Active }) accepted=true;
                    if (f.Combat.Outcome==Outcome.Performed) throw new Exception("friendly target");
                    held++;
                    heat=hit.Key;
                    extension |= f.Readings.Any(r=>r.Source==Source.Extension && r.Value=="fixture");
                }
                if (phase==2 && f.Contacts.All(c=>c.Source!=Source.Thermal) && f.Readings.All(r=>r.Source!=Source.Extension))
                    revoked=true;
                if (phase==3 && f.Readings.Any(r=>r.Source==Source.Medical && r.Field=="focus"))
                    medical=true;
            }
            if (f.Scope.Binding==handles[1].Id && f.Readings.Any(r=>r.Source==Source.Extension)) throw new Exception("shared device");
            long last=cursors.GetValueOrDefault(f.Scope);
            foreach (var e in f.Delta.Events)
            {
                if (e.Sequence<=last || e.Step>f.Step) throw new Exception("event delivery");
                last=e.Sequence;
                if (e.Order is { } order && (!commands.Add(f.Scope) || order.ReportedPosition!=null ||
                    !order.Subject.StartsWith("explicit-"))) throw new Exception("command enrichment");
                if (e.Change==Change.Detected && e.Contact is { } contact && contact.Source==Source.Vision)
                {
                    if (!seen) { tracked=f.Scope; key=contact.Key; seen=true; }
                    else if (lost && f.Scope==tracked && key!=contact.Key) again=true;
                }
                if (e.Change==Change.Lost && f.Scope==tracked && e.Contact?.Key==key && f.Contacts.IsEmpty) lost=true;
            }
            cursors[f.Scope]=last;
        }
        switch (phase)
        {
            case 0:
                if (ticks>=30 && seen && !lost) blind=true;
                if (lost) blind=false;
                if (!again || commands.Count!=2 || ticks<90) break;
                log($"PASS map order event scope loss reacquisition batch={policy.BatchCalls} ticks={ticks}");
                blind=true;
                reader=DeviceReaders.Register("thermalgoggles","demo.test",new Device());
                Wear("thermalgoggles");
                Next();
                break;
            case 1 when held>=3 && extension && accepted && ticks-started>30:
                goggles.Condition=0;
                Next();
                break;
            case 2 when revoked && ticks-started>30:
                reader.Dispose();
                log("PASS thermal continuity request accepted safety broken revocation extension isolated");
                blind=false;
                Wear("healthscanner");
                Next();
                break;
            case 3 when medical && ticks-started>30:
                log("PASS medical HUD");
                foreach (var handle in handles) handle.Dispose();
                if (!CharacterPolicies.TryCreateGroup("perception",new Orders(),team,new(),out group,out var error))
                    throw new Exception("team bind "+error);
                foreach (var bot in crew)
                    if (!group.TryBind(bot,new CharacterAgent(bot),out _,out error)) throw new Exception("team member "+error);
                Next();
                break;
            case 4 when team.TeamCalls>=3 && ticks-started>30:
                var frames=team.Frames.ToArray();
                if (frames.Any(f=>cursors.ContainsKey(f.Scope) || f.Delta.Events.Any(e=>e.Order!=null)) ||
                    frames.Select(f=>f.Scope).Distinct().Count()!=2) throw new Exception("team stale");
                group.Dispose();
                log($"PASS team rebind fresh scopes calls={team.TeamCalls}");
                var user=crew[0];
                observer=new CharacterAgent(user);
                if (!CharacterPolicies.TryBind("ports",user,observer,ports,new(){DecisionFrequency=20},
                    out var next,out var fault)) throw new Exception("ports bind "+fault);
                handles.Add(next);
                foreach (var heldItem in user.HeldItems.ToArray()) heldItem.Drop(user);
                Wear("electriciansgoggles");
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["screwdriver".ToIdentifier()],
                    user.Inventory,slot:InvSlotType.RightHand);
                SpawnNext();
                break;
            case >=5 and <=12:
                TestInstrument();
                break;
            case 13 when loaded && ticks-started>50:
                crew[1].SetInput(InputType.Aim,false,true);
                weapon.GetComponent<RangedWeapon>().Use(1f/60,crew[1]);
                log($"fired range={weapon.AiTarget?.SoundRange} ammo={weapon.OwnInventory.AllItems.Count()}");
                Next();
                break;
            case 14:
                while (ports.Frames.TryDequeue(out var packet))
                    foreach (var e in packet.Delta.Events)
                        if (e.Sound is { Category:SoundClass.Gunshot } sound)
                        {
                            if (sound.ErrorRadius<=0 || e.Step>packet.Step) throw new Exception("shot timestamp");
                            heard++;
                        }
                if (ticks-started<30) break;
                if (heard!=1) throw new Exception("gunshot count "+heard);
                handles[^1].Dispose();
                log("PASS single shot approximate hearing");
                var op=new CustomActionKey("trial","sample",1);
                registration=CustomActions.Register(op,hostAction);
                startX=crew[0].WorldPosition.X;
                var executor=new CharacterAgent(crew[0]) { AllowedCustomActions=[op] };
                if (!CharacterPolicies.TryBind("operation",crew[0],executor,instrument,
                    new(){ DecisionFrequency=20, ActionLifetime=TimeSpan.FromSeconds(1) },
                    out var single,out var failure)) throw new Exception("single bind "+failure);
                handles.Add(single);
                Next();
                break;
            case 15 when instrument.Complete:
                registration.Dispose();
                Next();
                break;
            case 16 when instrument.Revoked && crew[0].WorldPosition.X>startX+20:
                if (hostAction.Effects!=1 || hostAction.Disposals!=1 || hostAction.Ticks!=12)
                    throw new Exception("operation replay");
                handles[^1].Dispose();
                log("PASS isolated single operation effect=1 dispose=1 unregister movement");
#if LOCAL_PROBE
                DebugConsole.ExecuteCommand("aafexample_walk "+crew[0].ID+" 110");
                var binding=AgentRuntime.List().Single(h=>h.Context.OwnerId=="AAFExample");
                handles.Add(binding);
                startX=crew[0].WorldPosition.X;
                Next();
                break;
            case 17 when handles[^1].Metrics.Applied>=3 && crew[0].WorldPosition.X>startX+30:
                DebugConsole.ExecuteCommand("aafexample_release "+handles[^1].Id);
                if (AgentRuntime.Find(handles[^1].Id)!=null) throw new Exception("template release");
                log("PASS template walk release");
#endif
                boundary=new(crew,log);
                break;
        }
        return false;
    }
}
