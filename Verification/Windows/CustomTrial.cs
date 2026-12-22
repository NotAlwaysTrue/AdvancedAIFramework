using System.Collections.Immutable;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Microsoft.Xna.Framework;
using Status = AdvancedAIFramework.Navigation.CustomActionStatus;

internal sealed class CustomTrial
{
    private readonly AICharacter[] crew;
    private readonly Action<string> log;
    private readonly Queue<string> cases = new(["scan","empty","delayed","create","tick","invalid","dispose",
        "unregister","unload","withdraw","expire","pause","validate","read","reset","instant","replace","spoof","target","actiononly","missing",
        "readswap","stale","selfrelease","return","heat","same","wrongtarget","validateout","createrevoke","v2","disabled","fake-scope","exclusive","shared","late","signal-first","stale-reading",
        "data-unload","skip","effect-revoke","unavailable","hidden","read-release","batch","split","group","groupfault","reject","commit","failure","independent"]);
    private Scenario current;
    public CustomTrial(AICharacter[] actors,Vector2 origin,Action<string> write)
    {
        crew = actors.Take(2).ToArray();
        log = write;
        for (int i=0;i<2;i++)
        {
            var actor = crew[i];
            actor.TeleportTo(origin+new Vector2(-200+400*i,366));
            actor.AnimController.Collider.ResetDynamics();
            actor.ClearInputs();
            actor.SelectedItem = actor.SelectedSecondaryItem = null;
        }
    }

    public bool Tick()
    {
        if (current != null && !current.Done()) return false;
        if (cases.Count==0)
        {
#if CLIENT
            current=null;
            if (File.Exists("custom-examples.txt") && File.ReadAllText("custom-examples.txt").Trim() is string order && order!="None")
            {
                samples ??= new Samples(crew,order,log);
                if (!samples.Done()) return false;
            }
#endif
            log("DONE custom");
            return true;
        }
        current = new(cases.Dequeue(),crew,log);
        return false;
    }

#if CLIENT
    private Samples samples;
    private sealed class Samples : IPolicy<ControlSnapshot,ControlIntent>
    {
        private readonly string order;
        private readonly Action<string> log;
        private readonly IAgentHandle probe;
        private static readonly CustomDataKey Heat=new("example.suit","heat-percent",1);
        private static readonly CustomDataKey Life=new("example.scanner","life-signals",1);
        private static readonly CustomDataKey Sonar=new("example.sonar","signals",1);
        private static readonly CustomActionKey Scan=new("example.sonar","scan",1);
        private CustomActionRequest? request;
        private volatile bool done;
        private readonly double start;
        public Samples(AICharacter[] crew,string order,Action<string> log)
        {
            this.order=order; this.log=log;
            start=AgentRuntime.Metrics.SimulationTime;
            DebugConsole.ExecuteCommand("aaf_custom_patrol "+crew[0].ID);
            if (!AgentRuntime.List().Any(h=>h.Context.OwnerId=="AAF.Patrol")) throw new Exception("Patrol not bound");
            var bot=crew[1];
            var agent=new CharacterAgent(bot){RequestedCustomData=[Heat,Life,Sonar],AllowedCustomActions=[Scan]};
            if (!AgentRuntime.TryBind("Samples",bot,agent,this,new(),out var handle)) throw new Exception("samples bind");
            probe=handle;
        }
        public ValueTask<ControlIntent> DecideAsync(ControlSnapshot s,CancellationToken token)
        {
            var stop=new ControlIntent(new(s.Movement.Version,Motion.Stop,default),s.Epoch);
            if (order=="Absent")
            {
                done=s.CustomActions.IsEmpty && s.CustomData.GetStatus(Sonar)==CustomDataStatus.Missing &&
                    s.CustomData.GetStatus(Heat)==CustomDataStatus.Missing;
                return new(stop);
            }
            if (!s.CustomData.TryGetNumber(Heat,out _) || !s.CustomData.TryGetSignals(Life,out var life) || life.Length!=1)
                throw new Exception("missing independent sensor");
            if (s.LastCustomTerminal is { } end)
            {
                done=end.Status==Status.Succeeded && s.CustomData.TryGetOrigin(Sonar,out var id) && id==end.Id &&
                    s.CustomData.TryGetSignals(Sonar,out var hits) && hits.Length==1;
                return new(stop);
            }
            request ??= new(s.CustomActions.Single(),1,s.SimulationTime+5,"short");
            return new(stop with { Custom=request });
        }
        public bool Done()
        {
            if (probe.Metrics.Failures>0 || AgentRuntime.Metrics.SimulationTime-start>7)
                throw new Exception("samples "+probe.Metrics);
            if (!done || !AgentRuntime.List().Any(h=>h.Context.OwnerId=="AAF.Patrol" && h.Metrics.Applied>0)) return false;
            DebugConsole.ExecuteCommand("aaf_custom_patrol stop");
            probe.Dispose();
            log("PASS independent samples order="+order);
            return true;
        }
    }
#endif

    private sealed class Scenario : CustomDataSource, ICustomActionProvider,
        IBatchPolicy<ControlSnapshot,ControlIntent>, IObservationEnricher<ControlSnapshot>,
        IGroupAgent<int,ControlSnapshot,ControlIntent>, IGroupPolicy<int,ControlSnapshot,ControlIntent>,
        IGroupObservationEnricher<int,ControlSnapshot>, ILocalGroupRecovery
    {
        static readonly CustomActionKey Scan = new("trial","scan",1);
        static readonly CustomDataKey ReadKey = new("trial","scan",1);
        static readonly CustomDataKey Heat = new("trial","heat",1);
        readonly string mode;
        readonly Action<string> log;
        readonly int thread = Environment.CurrentManagedThreadId;
        readonly IDisposable action, data, heat;
        readonly CharacterAgent[] agents;
        readonly AICharacter[] crew;
        readonly List<IAgentHandle> handles = new();
        readonly IAgentGroupHandle<ControlSnapshot,ControlIntent> group;
        readonly Dictionary<long,CustomActionRequest> requests = new();
        readonly Dictionary<long,CustomActionId> records = new();
        readonly HashSet<(long,long)> seen = new();
        readonly HashSet<(long,long)> attempts = new();
        int ticks,creates,disposes,effects,reads,validated,frames,plans,revokes,partial,batches,global,enriched;
        int consumed,observed;
        readonly HashSet<CustomActionId> handled = new();
        volatile string error;
        bool paused,reset,swapped;
        CharacterRef tracked;
        IDisposable replacement;
        volatile bool resumed,recover;
        bool walked,stunned;
        volatile bool observedUnavailable;
        readonly ushort otherId;
        int returnedFrames,cycle,expected=-1;
        readonly double started;
        long sampled;
        public Scenario(string name, AICharacter[] bots, Action<string> write)
        {
            mode=name; log=write; crew=bots;
            otherId=bots[1].ID;
            started=AgentRuntime.Metrics.SimulationTime;
            action=CustomActions.Register(mode=="v2"?Scan with { Version=2 }:Scan,this);
            if (mode=="missing") action.Dispose();
            data=Register(ReadKey,this);
            heat=Register(Heat,new HeatSource(this));
            if (mode is "group" or "groupfault" or "shared" or "exclusive" or "reject" or "commit" or "failure" or "independent")
                group=AgentRuntime.CreateGroup<int,ControlSnapshot,ControlIntent>("custom",this,this,
                    new() { DecisionFrequency=20,ActionLifetime=TimeSpan.FromSeconds(.6),
                        MissingMemberPolicy=mode=="independent"?MissingMemberPolicy.Independent:MissingMemberPolicy.RequireAll },this);
            agents=crew.Take(group!=null || name is "batch" or "split"?2:1).Select(actor=>new CharacterAgent(actor)
                { RequestedCustomData=mode is "actiononly" or "disabled"?[]:[ReadKey,Heat,ReadKey],AllowedCustomActions=mode=="disabled"?[]:[Scan,Scan] }).ToArray();
            for (int i=0;i<agents.Length;i++)
            {
                IAgentHandle handle;
                BindError failure;
                bool ok=group!=null?group.TryBind(crew[i],agents[i],out handle,out failure,this):
                    AgentRuntime.TryBind("custom",crew[i],agents[i],this,new(){DecisionFrequency=20,ActionLifetime=TimeSpan.FromSeconds(.6)},
                        out handle,out failure,this);
                if (!ok) throw new Exception("bind "+failure);
                handles.Add(handle);
                handle.StartEpisode();
                if (name=="target") tracked=agents[i].TrackCharacter(crew[1]);
                if (name=="spoof")
                {
                    var s = agents[i].Observe();
                    try
                    {
                        agents[i].ApplyAction(new ControlIntent(new(s.Movement.Version,Motion.Stop,default),s.Epoch)
                            { Custom=new(s.CustomActions.Single(),1,s.SimulationTime+2,"short") });
                        throw new Exception("direct custom command");
                    }
                    catch (InvalidOperationException) { }
                }
            }
            if (mode is "create" or "validate" or "tick" or "invalid" or "dispose")
                CharacterAgent.Trace=line=>
                {
                    if (recover && line.Contains($"binding={handles[0].Id} ") && line.Contains("writer=AAF ") &&
                        line.Contains("motion=Walk ")) walked=true;
                };
            if (mode=="heat")
            {
                CharacterAgent.Trace=line=>
                {
                    if (!line.Contains($"binding={handles[0].Id} ") || !line.Contains("writer=AAF")) return;
                    int phase=Volatile.Read(ref cycle);
                    if (phase!=Volatile.Read(ref expected)) return;
                    bool walk=phase is not (1 or 2);
                    if (line.Contains(walk?"motion=Walk ":"motion=Stop "))
                    {
                        log($"HEAT phase={phase} walk={walk}");
                        Interlocked.Increment(ref cycle);
                    }
                };
            }
            log($"START custom {name} binding={handles[0].Id}");
        }

        sealed class HeatSource(Scenario owner) : CustomDataSource
        {
            public override CustomDataValue Read(in CustomDataContext c)
            {
                if (owner.mode=="heat")
                    return owner.cycle switch
                    {
                        0=>CustomDataValue.Number(89),1=>CustomDataValue.Number(90),2=>CustomDataValue.Number(100),
                        3=>CustomDataValue.Unavailable,4=>throw new Exception("private-heat"),_=>CustomDataValue.Number(99)
                    };
                if (owner.mode=="read" || owner.mode=="groupfault" && c.Actor==owner.crew[0]) throw new Exception("private-read");
                return CustomDataValue.Number(c.Actor==owner.crew[0]?95:25);
            }
        }
        public override CustomDataValue Read(in CustomDataContext c)
        {
            reads++;
            if (!seen.Add((c.Scope.Binding,c.DecisionId)) || thread!=Environment.CurrentManagedThreadId)
                error="duplicate/wrong thread";
            if (mode=="read-release") { handles[0].Dispose(); return default; }
            if (mode=="hidden") return CustomDataValue.Text(otherId.ToString());
            if (mode=="readswap" && !swapped)
            {
                swapped=true;
                action.Dispose();
                replacement=CustomActions.Register(Scan,this);
            }
            if (mode=="reset" && !reset) { reset=true; handles[0].ResetEpisode(); }
            if (mode=="stale-reading" && records.TryGetValue(c.Scope.Binding,out var recorded) && c.SimulationStep<sampled+12)
                return CustomDataValue.Signals([]).WithOrigin(recorded with { Sequence=1 });
            if (!records.TryGetValue(c.Scope.Binding,out var id) || mode=="delayed" && c.SimulationStep<sampled+12)
                return CustomDataValue.Unavailable;
            return CustomDataValue.Signals(mode=="empty"?[]:[CustomSignal.Position(Vector2.Zero,2,1,sampled)]).WithOrigin(id);
        }
        public bool Validate(in CustomActionRequest r)
        {
            validated++;
            if (mode=="validateout") action.Dispose();
            if (mode=="validate") throw new Exception("private-validate");
            return r.Payload=="short";
        }
        public ICustomActionExecution Create(in CustomActionRequest request)
        {
            creates++;
            if (mode=="createrevoke") action.Dispose();
            if (mode=="create") throw new Exception("private-create");
            return new Run(this);
        }
        sealed class Run(Scenario o) : ICustomActionExecution
        {
            int steps;
            bool inside;
            public CustomActionResult Tick(in CustomActionContext c)
            {
                inside=true;
                try
                {
                    if (!o.attempts.Add((c.Id.Action.Scope.Binding,c.SimulationStep)) ||
                        o.thread!=Environment.CurrentManagedThreadId || c.Remaining<=0) o.error="attempt";
                    o.ticks++;
                    if (o.mode=="selfrelease") { o.handles[0].Dispose(); return new(CustomActionProgress.Succeeded); }
                    if (o.mode=="replace" && c.Id.Sequence==1) return new(CustomActionProgress.Running);
                    if (o.mode=="signal-first" && steps==0)
                    {
                        o.sampled=c.SimulationStep;
                        o.records[c.Id.Action.Scope.Binding]=c.Id;
                    }
                    if (o.mode=="split" && c.Actor==o.crew[0]) return new(CustomActionProgress.Running);
                    if (o.mode=="same" && steps++ < 45) return new(CustomActionProgress.Running);
                    if (o.mode=="target") return new(CustomActionProgress.Running);
                    if (o.mode=="tick") throw new Exception("private-tick");
                    if (o.mode=="invalid") return default;
                    if (o.mode=="unregister") { o.action.Dispose(); return new(CustomActionProgress.Succeeded); }
                    if (o.mode is "unavailable" or "pause" or "late" or "expire" or "withdraw" or "unload") return new(CustomActionProgress.Running);
                    if (++steps < (o.mode=="instant"?1:o.group!=null || o.mode=="signal-first"?14:3)) return new(CustomActionProgress.Running);
                    if (o.mode is "failure" or "independent") return new(CustomActionProgress.Failed,42);
                    o.effects++;
                    if (o.mode=="effect-revoke") o.action.Dispose();
                    o.sampled=c.SimulationStep;
                    o.records[c.Id.Action.Scope.Binding]=c.Id;
                    return new(CustomActionProgress.Succeeded,0,"ok");
                }
                finally { inside=false; }
            }
            public void Dispose()
            {
                if (inside) o.error="reentrant disposal";
                o.disposes++;
                if (o.mode=="dispose") throw new Exception("private-dispose");
            }
        }
        ControlIntent Decide(ControlSnapshot s)
        {
            var stop=new ControlIntent(new(s.Movement.Version,Motion.Stop,default),s.Epoch);
            if (recover) return new(new(s.Movement.Version,Motion.Walk,Vector2.UnitX),s.Epoch);
            if (mode=="unavailable" && !s.Movement.Available)
            {
                if (s.CustomData.GetStatus(Heat)!=CustomDataStatus.Unavailable || !s.CustomActions.IsEmpty) error="unavailable";
                observedUnavailable=true;
                return stop;
            }
            if (mode=="heat")
            {
                int phase=s.CustomData.GetStatus(Heat) switch
                {
                    CustomDataStatus.Unavailable=>3, CustomDataStatus.Faulted=>4, CustomDataStatus.Missing=>5,
                    _=>ReadHeat(s) switch { 89=>0,90=>1,100=>2,_=>-1 }
                };
                Volatile.Write(ref expected,phase);
                return ReadHeat(s)>=90?stop:new(new(s.Movement.Version,Motion.Walk,Vector2.UnitX),s.Epoch);
            }
            if (mode=="groupfault" && s.CustomData.GetStatus(Heat)==CustomDataStatus.Faulted) return stop;
            if (mode=="return" && !resumed)
            {
                if (s.Returned)
                {
                    if (s.CustomData.GetStatus(Heat)!=CustomDataStatus.Unavailable || !s.CustomActions.IsEmpty) error="returned data";
                    if (++returnedFrames>=2) { resumed=true; return stop with { Order=ControlOrder.Retake }; }
                    return stop;
                }
                return s.Owner==ControlOwner.Framework ? stop with { Order=ControlOrder.Return } : stop;
            }
            if (s.CustomActions.IsEmpty) return stop;
            var a=s.CustomActions.Single();
            if (mode=="hidden")
            {
                if (!s.CustomData.TryGetText(ReadKey,out string id) || id!=otherId.ToString() ||
                    s.Contacts.Any(x=>x.Target.EntityId==otherId) || s.Targets.Any(x=>x.EntityId==otherId))
                    error="untrusted target";
                return stop with { Source=CombatSource.Policy,Request=new CombatRequest(1,
                    AdvancedAIFramework.Navigation.CombatAction.EngageOnce,new(a.Scope,otherId,1),s.SimulationTime+1) };
            }
            if (mode=="read" && s.CustomData.GetStatus(Heat)!=CustomDataStatus.Faulted) error="fault isolation";
            if (s.LastCustomTerminal is { } end && (mode!="replace" || end.Id.Sequence==2))
            {
                if (end.Status==Status.Succeeded && s.CustomData.TryGetOrigin(ReadKey,out var id) && end.Id==id &&
                    s.CustomData.TryGetSignals(ReadKey,out var values) && values.Length==(mode=="empty"?0:1))
                {
                    if (handled.Add(id)) Interlocked.Increment(ref consumed);
                    Interlocked.Increment(ref observed);
                }
                if (mode is not ("scan" or "late")) return stop;
            }
            if (mode=="withdraw" && s.Custom.HasValue) return stop;
            if (group!=null && s.CustomData.TryGetNumber(Heat,out var heatValue) && heatValue>90 && mode!="reject") return stop;
            if (!requests.TryGetValue(a.Scope.Binding,out var request))
                requests[a.Scope.Binding]=request=new(a,mode is "same" or "stale-reading"?2:1,s.SimulationTime+(mode=="expire"?.18:4),
                    mode=="reject" && ReadHeat(s)>90?"bad":"short");
            if (mode=="fake-scope") request=request with { Action=a with { Scope=a.Scope with { Episode=99 } } };
            if (mode=="target") request=request with { Target=tracked };
            if (mode=="wrongtarget") request=request with { Target=new CharacterRef(a.Scope,42,2) };
            if (mode=="same" && s.Custom.HasValue && cycle++>=10)
                request=(cycle%4) switch
                {
                    0=>request with { ExpiresAt=request.ExpiresAt+1 },
                    1=>request with { Payload="changed" },
                    2=>request with { Sequence=1 },
                    _=>request with { Action = a with { RegistrationId=0 } }
                };
            if (mode=="replace" && s.Custom.HasValue) request=request with { Sequence=2 };
            if (mode=="stale" && request.Action!=a) return stop with { Custom=request };
            return stop with { Custom=request };
        }

        static double ReadHeat(ControlSnapshot s) => s.CustomData.TryGetNumber(Heat,out var heat)?heat:0;
        public ValueTask<ControlIntent> DecideAsync(ControlSnapshot s,CancellationToken t) => new(Decide(s));
        public ValueTask<IReadOnlyList<ControlIntent>> DecideBatchAsync(IReadOnlyList<ControlSnapshot> input,CancellationToken t)
        {
            if (input.Count==2)
            {
                batches++;
                if (input.Select(ReadHeat).Sum()!=120) error="mixed bindings";
            }
            return new(input.Select(Decide).ToArray());
        }
        public ValueTask<ObservationResult<ControlSnapshot>> EnrichAsync(ControlSnapshot s,CancellationToken token)
        {
            enriched++;
            if (mode=="skip" && enriched<=2) return ValueTask.FromResult(new ObservationResult<ControlSnapshot>(
                enriched==1?ObservationStatus.Skip:ObservationStatus.Cancelled,s));
            if (mode=="late" && s.Custom.HasValue && s.LastCustomTerminal==null)
                return ValueTask.FromResult(new ObservationResult<ControlSnapshot>(ObservationStatus.Skip,s));
            if (mode is not ("actiononly" or "disabled") && s.CustomData.GetStatus(ReadKey)==CustomDataStatus.NotRequested) error="missing data";
            if (mode=="readswap" && enriched==1 && !s.CustomActions.IsEmpty) error="swapped during capture";
            if (mode=="stale" && !swapped)
            {
                swapped=true;
                action.Dispose();
                replacement=CustomActions.Register(Scan,this);
            }
            if (mode=="data-unload" && !swapped)
            {
                swapped=true; data.Dispose();
                if (s.CustomData.GetStatus(ReadKey)!=CustomDataStatus.Unavailable) error="in-flight data";
            }
            else if (mode=="data-unload" && s.CustomData.GetStatus(ReadKey)!=CustomDataStatus.Missing) error="stale data";
            if (mode=="spoof") s=s with { CustomActions=[s.CustomActions.Single() with { RegistrationId=-1 }] };
            return ValueTask.FromResult(new ObservationResult<ControlSnapshot>(ObservationStatus.Ready,s with { Owner=s.Owner }));
        }
        public ValueTask<ObservationResult<int>> EnrichAsync(GroupSnapshot<int,ControlSnapshot> s,int budget,CancellationToken token)
        {
            global++;
            if (s.Members.Sum(m=>ReadHeat(m.Observation))!=(mode=="groupfault"?25:120)) error="team snapshot";
            return ValueTask.FromResult(new ObservationResult<int>(ObservationStatus.Ready,1));
        }
        public ValueTask<GroupPlan<ControlIntent>> DecideGroupAsync(GroupSnapshot<int,ControlSnapshot> s,CancellationToken token) =>
            ValueTask.FromResult(new GroupPlan<ControlIntent>(s.Frame,s.Members.Select(m=>
                new GroupAction<ControlIntent>(m.Key,Decide(m.Observation),mode=="exclusive" && ReadHeat(m.Observation)<90?"station":null)
                { SharedResource=mode=="shared"?"team":null }).ToImmutableArray()));
        public bool IsValid=>true;
        public long ResourceVersion=>1;
        public void OnAttached(GroupContext c) { }
        public int Observe()=>0;
        public bool ValidatePlan(GroupSnapshot<int,ControlSnapshot> s,GroupPlan<ControlIntent> p)=>true;
        public void OnPlanCommitted(GroupPlan<ControlIntent> plan) { plans++; if (mode=="commit") action.Dispose(); }
        public void OnPlanInvalidated(long id,GroupInvalidation reason) { if(reason==GroupInvalidation.ExecutionFailed) revokes++; }
        public void OnActionsRevoked(long id,ImmutableArray<GroupMemberKey> keys,GroupInvalidation reason) { partial+=keys.Length; }
        public void OnDetached(AgentStopReason reason) { }

        public bool Done()
        {
            frames++;
            int before=reads;
            var snapshots=handles.Select((h,i)=>h.State==AgentState.Stopped?default:agents[i].Observe()).ToArray();
            if (mode=="split" && effects==1 && !paused) { paused=true; handles[0].Pause(); }
            if (mode=="target" && ticks>0) agents[0].UntrackCharacter(tracked);
            if (mode=="heat" && cycle>=5) heat.Dispose();
            if (before!=reads || snapshots.Any(s=>s.CustomData.GetStatus(ReadKey)!=CustomDataStatus.NotRequested)) error="debug read";
            if (mode=="unavailable" && ticks>0 && !stunned) { stunned=true; crew[0].SetStun(.35f); }
            if (mode=="pause" && ticks>0 && !paused) { paused=true; handles[0].Pause(); handles[0].Resume(); }
            if (mode=="unload" && ticks>0) action.Dispose();
            var end=snapshots.Last().LastCustomTerminal;
            string detail=$"{mode} reads={reads} enriched={enriched} global={global} batch={batches} create={creates} tick={ticks} effect={effects} dispose={disposes} consumed={consumed} plans={plans} revoke={revokes} partial={partial} end={end?.Status}/{end?.Reason} failures={handles.Sum(h=>h.Metrics.Failures)}";
            if (error!=null || AgentRuntime.Metrics.SimulationTime-started>6 || frames>4000)
                throw new Exception(detail+" "+error+" "+handles[0].Metrics.LastError);
            bool success=mode switch
            {
                "unavailable"=>observedUnavailable && snapshots[0].Movement.Available && end?.Status==Status.Cancelled && disposes==1,
                "hidden"=>enriched>=4 && handles[0].Metrics.Skipped>=3 && handles[0].Metrics.Applied==0 && creates==0,
                "read-release"=>handles[0].State==AgentState.Stopped && enriched==0 && reads==1,
                "disabled"=>enriched>=3 && reads==0 && validated==0 && creates==0,
                "effect-revoke"=>end?.Status==Status.Cancelled && effects==1 && disposes==1 && consumed==0,
                "data-unload"=>end?.Status==Status.Succeeded && effects==1 && reads==1 && consumed==0,
                "signal-first"=>end?.Status==Status.Succeeded && effects==1 && consumed==1 && ticks==14,
                "late"=>end?.Status==Status.Expired && creates==1 && disposes==1 && handles[0].Metrics.Skipped>=11,
                "split"=>batches>=1 && creates==2 && disposes==2 && effects==1 &&
                    snapshots[0].LastCustomTerminal?.Status==Status.Cancelled && end?.Status==Status.Succeeded,
                "heat"=>cycle>=6 && reads>=6 && creates==0,
                "same"=>end?.Status==Status.Succeeded && creates==1 && disposes==1 && effects==1 && handles[0].Metrics.Skipped>=2,
                "validateout"=>validated==1 && creates==0 && enriched>=3,
                "createrevoke"=>end?.Status==Status.Cancelled && ticks==0 && creates==1 && disposes==1,
                "stale" or "spoof" or "missing" or "wrongtarget" or "fake-scope" or "v2"=>enriched>4 && creates==0 && validated==0,
                "selfrelease"=>handles[0].State==AgentState.Stopped && ticks==1 && disposes==1,
                "replace"=>creates==2 && disposes==2 && effects==1 && end?.Id.Sequence==2,
                "instant"=>ticks==1 && effects==1 && consumed==1 && agents[0].LastExecutionStep>0,
                "target"=>end?.Reason==CustomActionReason.TargetLost && disposes==1,
                "actiononly"=>reads==0 && effects==1 && disposes==1,
                "validate"=>validated>1 && creates==0,
                "reject" or "shared" or "exclusive"=>group.Metrics.Rejected>1 && creates==0,
                "commit"=>revokes>0 && creates==0,
                "create"=>end?.Status==Status.Faulted && disposes==0,
                "tick" or "invalid"=>end?.Status==Status.Faulted && disposes==1,
                "unload" or "pause" or "withdraw" or "unregister"=>end?.Status==Status.Cancelled && disposes==1,
                "expire"=>end?.Status==Status.Expired && disposes==1,
                "failure"=>revokes>0 && end?.Status==Status.Failed,
                "independent"=>partial==1 && end?.Status==Status.Failed,
                "group" or "groupfault"=>plans>=2 && consumed>0 && effects==1 && creates==1 && disposes==1,
                "batch"=>batches>0 && effects==2 && disposes==2 && snapshots.All(s=>s.LastCustomTerminal?.Status==Status.Succeeded),
                _=>consumed==1 && observed>=(mode=="scan"?3:1) && creates==1 && ticks==3 && disposes==1 && effects==1
            };
            if (!success) return false;
            if (mode is "create" or "validate" or "tick" or "invalid" or "dispose")
            {
                recover=true;
                if (!walked) return false;
                CharacterAgent.Trace=null;
                log("RECOVER walk "+mode);
            }
            if (handles.Any(h=>h.Metrics.Failures!=0) || enriched==0 && mode!="read-release") throw new Exception(detail);
            if (mode=="heat") CharacterAgent.Trace=null;
            log("PASS "+detail);
            group?.Dispose();
            foreach (var h in handles) h.Dispose();
            action.Dispose(); replacement?.Dispose(); data.Dispose(); heat.Dispose();
            return true;
        }
    }
}
