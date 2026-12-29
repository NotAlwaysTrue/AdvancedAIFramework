using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Microsoft.Xna.Framework;
using PolicyProbe;

// Each phase keeps the same two actors and observation scopes for all 20 sequences.
internal sealed class BatchActionTrial : ICustomActionProvider
{
    const int Count = 20;
    static readonly CustomActionKey Key = new("trial","scan",1);
    readonly AICharacter[] bots;
    readonly Action<string> log;
    readonly IDisposable registration;
    sealed class Binding(AICharacter actor,CharacterAgent agent,IAgentHandle handle)
    {
        public readonly AICharacter Actor = actor;
        public readonly CharacterAgent Agent = agent;
        public readonly IAgentHandle Handle = handle;
        public readonly ObserverScope Scope = new(handle.Context.RoundId,handle.Id,handle.Context.EpisodeId);
        public EventScope Events => new(Scope.Round,Scope.Binding,Scope.Episode);
        public EventCursor Cursor;
        public int Defers;
    }

    readonly Dictionary<long,Binding> bindings = new();
    readonly HashSet<(EventScope scope,long sequence)> created = new(), effects = new(), disposed = new(), receipts = new();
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
        if (bots.Length != 2 || ReferenceEquals(bots[0],bots[1])) throw new Exception("custombatch needs two distinct AI crew");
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
            var binding = new Binding(bot,agent,handle);
            bindings.Add(handle.Id,binding);
            policy.Successes[binding.Scope] = 0;
            // Start recording now and check the scope even on the first read.
            _ = agent.CustomActionEvents;
            binding.Cursor = new(binding.Events,0);
        }
        frames = grace = 0;
        start = AgentRuntime.Metrics.SimulationTime;
        log($"BEGIN team={team} bindings={string.Join(",",bindings.Keys)}");
    }

    public bool Validate(in CustomActionRequest r) => r.Payload=="probe" && r.Sequence>0 && r.Sequence<=Count;
    public ICustomActionExecution Create(in CustomActionRequest r)
    {
        var scope = r.Action.Scope;
        if (!bindings.TryGetValue(scope.Binding,out var binding) || scope != binding.Events)
        {
            fault = "unexpected action scope "+scope;
            throw new InvalidOperationException(fault);
        }
        if (!created.Add((scope,r.Sequence))) fault = $"duplicate create {scope} / {r.Sequence}";
        return new Run(this,binding.Actor,r.Action,r.Sequence);
    }

    sealed class Run(BatchActionTrial owner,AICharacter actor,CustomActionRef action,long sequence) : ICustomActionExecution
    {
        readonly (EventScope,long) key = (action.Scope,sequence);
        int ticks;
        public CustomActionResult Tick(in CustomActionContext c)
        {
            if (c.Id.Action!=action || c.Id.Sequence!=sequence || !ReferenceEquals(c.Actor,actor))
            {
                owner.fault ??= "incorrect actor or action "+key;
                return new(CustomActionProgress.Failed);
            }
            if (++ticks < (sequence==1 ? 3 : 12)) return new(CustomActionProgress.Running);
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
        int done = 0;
        foreach (var (id,binding) in bindings)
        {
            var page = binding.Agent.CustomActionEvents.Read(binding.Cursor);
            if (page.ScopeChanged || page.MissingFrom.HasValue)
                throw new Exception($"Action history changed or lost events for {binding.Scope}, next={page.Next}");
            binding.Cursor = page.Next;
            foreach (var entry in page.Events)
            {
                var ev = entry.Value;
                if (ev.Id.Action.Scope != binding.Events)
                    throw new Exception($"Receipt for {ev.Id.Action.Scope} in history for {binding.Scope}");
                if (ev.Status == CustomActionStatus.Deferred) binding.Defers++;
                if (ev.Status is CustomActionStatus.Accepted or CustomActionStatus.Deferred or CustomActionStatus.Running) continue;
                log($"END binding={id} seq={ev.Id.Sequence} step={ev.Step} status={ev.Status} reason={ev.Reason} deferred={binding.Defers}");
                if (ev.Status!=CustomActionStatus.Succeeded || !receipts.Add((ev.Id.Action.Scope,ev.Id.Sequence)))
                    fault ??= $"terminal {id} / {ev.Id.Sequence} {ev.Status} {ev.Reason}";
            }
            if (policy.Successes.TryGetValue(binding.Scope,out var sequence) && sequence==Count) done++;
        }
        long failures = bindings.Values.Sum(b=>b.Handle.Metrics.Failures);
        int batchCalls = Volatile.Read(ref policy.BatchCalls), teamCalls = Volatile.Read(ref policy.TeamCalls);
        int singles = Volatile.Read(ref policy.Singles), oneMember = Volatile.Read(ref policy.SingleMemberBatches);
        string state = $"team={team} batchCalls={batchCalls} teamCalls={teamCalls} singles={singles} singleMemberBatches={oneMember} " +
            $"created={created.Count} effects={effects.Count} disposed={disposed.Count} succeeded={receipts.Count} observed={done} failures={failures}";
        if ((team ? batchCalls : teamCalls)!=0 || singles!=0 || oneMember!=0 ||
            fault!=null || failures!=0 || !policy.Errors.IsEmpty || frames>1800 || AgentRuntime.Metrics.SimulationTime-start>20)
            throw new Exception(state+" "+fault+" "+string.Join(" ",policy.Errors.Take(2)));
        // Keep reading after the last receipt to catch duplicate executions.
        if (done!=2) { grace=0; return false; }
        if (++grace<15) return false;
        if ((team ? teamCalls : batchCalls)==0 || created.Count!=2*Count || !created.SetEquals(disposed)
            || !created.SetEquals(receipts) || !created.SetEquals(effects)
            || !bindings.Values.All(b=>Enumerable.Range(1,Count).All(s=>receipts.Contains((b.Events,s)))))
            throw new Exception(state);
        log("PASS "+state);
        if (team) group.Dispose(); else foreach (var b in bindings.Values) b.Handle.Dispose();
        if (team)
        {
            registration.Dispose();
            log("DONE custombatch");
            return true;
        }
        bindings.Clear(); created.Clear(); effects.Clear(); disposed.Clear(); receipts.Clear();
        team = true;
        Bind();
        return false;
    }
}
