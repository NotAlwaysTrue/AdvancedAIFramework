using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Microsoft.Xna.Framework;
using PolicyProbe;

// Check each (binding, sequence) independently even when both actors share a policy.
internal sealed class BatchActionTrial : ICustomActionProvider
{
    const int Count = 20;
    static readonly CustomActionKey Key = new("trial","scan",1);
    readonly AICharacter[] bots;
    readonly Action<string> log;
    readonly IDisposable registration;
    readonly Dictionary<long,CharacterAgent> bindings = new();
    readonly List<IAgentHandle> handles = new();
    readonly Dictionary<long,EventCursor> cursors = new();
    readonly HashSet<(long,long)> created = new(), effects = new(), disposed = new(), receipts = new();
    readonly Dictionary<long,int> defers = new();
    IAgentGroupHandle<ControlSnapshot,ControlIntent> group;
    BatchPolicy policy;
    string fault;
    int frames, grace;
    bool team;
    double start;

    public BatchActionTrial(AICharacter[] actors,Vector2 origin,Action<string> write)
    {
        bots = actors.Take(2).ToArray();
        log = write;
        if (bots.Length != 2) throw new Exception("custombatch needs two AI crew");
        registration = CustomActions.Register(Key,this);
        for (int i=0; i<2; i++)
        {
            bots[i].TeleportTo(origin+new Vector2(-200+400*i,366));
            bots[i].AnimController.Collider.ResetDynamics();
            bots[i].ClearInputs();
            bots[i].SelectedItem = bots[i].SelectedSecondaryItem = null;
        }
        Bind();
    }

    void Bind()
    {
        policy = new(Count);
        if (team && !CharacterPolicies.TryCreateGroup("trial.team",new PerceptionTrial.Orders(),policy,
            new(){ DecisionFrequency=20, ActionLifetime=TimeSpan.FromSeconds(.6) },out group,out var reason))
            throw new Exception("team bind "+reason);
        foreach (var bot in bots)
        {
            var agent = new CharacterAgent(bot){ AllowedCustomActions=[Key] };
            IAgentHandle handle;
            BindError error;
            bool ok = team ? group.TryBind(bot,agent,out handle,out error) :
                CharacterPolicies.TryBind("trial.batch",bot,agent,policy,
                    new(){ DecisionFrequency=20, ActionLifetime=TimeSpan.FromSeconds(.6) },out handle,out error);
            if (!ok) throw new Exception("bind "+error);
            handles.Add(handle);
            bindings.Add(handle.Id,agent);
            _ = agent.CustomActionEvents;
        }
        frames = grace = 0;
        start = AgentRuntime.Metrics.SimulationTime;
        log($"BEGIN team={team} bindings={string.Join(",",bindings.Keys)}");
    }

    public bool Validate(in CustomActionRequest r) => r.Payload=="probe" && r.Sequence>0 && r.Sequence<=Count;
    public ICustomActionExecution Create(in CustomActionRequest r)
    {
        var key = (r.Action.Scope.Binding,r.Sequence);
        if (!created.Add(key)) fault = "duplicate create "+key;
        return new Run(this,key);
    }

    sealed class Run(BatchActionTrial owner,(long binding,long sequence) key) : ICustomActionExecution
    {
        int ticks;
        public CustomActionResult Tick(in CustomActionContext c)
        {
            if (c.Id.Action.Scope.Binding!=key.binding || c.Id.Sequence!=key.sequence)
                owner.fault = "incorrect binding or sequence "+key;
            if (++ticks < (key.sequence==1 ? 3 : 12)) return new(CustomActionProgress.Running);
            if (!owner.effects.Add(key)) owner.fault = "duplicate effect "+key;
            return new(CustomActionProgress.Succeeded);
        }
        public void Dispose()
        {
            if (!owner.disposed.Add(key)) owner.fault = "duplicate dispose "+key;
        }
    }

    public bool Tick()
    {
        ++frames;
        foreach (var (id,agent) in bindings)
        {
            var page = agent.CustomActionEvents.Read(cursors.GetValueOrDefault(id));
            if (page.MissingFrom.HasValue) throw new Exception("Lost action events for binding "+id);
            cursors[id] = page.Next;
            foreach (var entry in page.Events)
            {
                var ev = entry.Value;
                if (ev.Status == CustomActionStatus.Deferred) defers[id] = defers.GetValueOrDefault(id)+1;
                if (ev.Status is CustomActionStatus.Accepted or CustomActionStatus.Deferred or CustomActionStatus.Running) continue;
                log($"END binding={id} seq={ev.Id.Sequence} step={ev.Step} status={ev.Status} reason={ev.Reason} deferred={defers.GetValueOrDefault(id)}");
                if (ev.Status!=CustomActionStatus.Succeeded || !receipts.Add((id,ev.Id.Sequence)))
                    fault = $"terminal {id} / {ev.Id.Sequence} {ev.Status} {ev.Reason}";
            }
        }
        int done = policy.Successes.Count(p=>p.Value==Count && bindings.ContainsKey(p.Key.Binding));
        long failures = handles.Sum(h=>h.Metrics.Failures);
        string state = $"team={team} twoActorCalls={policy.TwoActorCalls} singles={policy.Singles} created={created.Count} effects={effects.Count} disposed={disposed.Count} succeeded={receipts.Count} observed={done} failures={failures}";
        if (fault!=null || failures!=0 || !policy.Errors.IsEmpty || frames>1800 || AgentRuntime.Metrics.SimulationTime-start>20)
            throw new Exception(state+" "+fault+" "+string.Join(" ",policy.Errors.Take(2)));
        // Keep reading after the last receipt to catch duplicate executions.
        if (done<2 || ++grace<15) return false;
        if (policy.TwoActorCalls==0 || policy.Singles!=0 || created.Count!=2*Count || !created.SetEquals(disposed)
            || !created.SetEquals(receipts) || !created.SetEquals(effects)
            || !bindings.Keys.All(id=>Enumerable.Range(1,Count).All(s=>receipts.Contains((id,s)))))
            throw new Exception(state);
        log("PASS "+state);
        if (team) group.Dispose(); else foreach (var h in handles) h.Dispose();
        if (team)
        {
            registration.Dispose();
            log("DONE custombatch");
            return true;
        }
        bindings.Clear(); handles.Clear(); created.Clear(); effects.Clear(); disposed.Clear();
        receipts.Clear(); defers.Clear(); cursors.Clear();
        team = true;
        Bind();
        return false;
    }
}
