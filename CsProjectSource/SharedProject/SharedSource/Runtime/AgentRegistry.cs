using System.Diagnostics.CodeAnalysis;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Scheduling;

namespace AdvancedAIFramework.Runtime;

internal interface IScheduled
{
    void Update(float dt);
    void Schedule();
}

internal interface IRuntimeGroup : IAgentGroupHandle, IScheduled
{
    bool Restricted { get; }
    void MemberChanged(AgentInstance member);
    void Stop(AgentStopReason reason);
}

internal sealed class AgentRegistry
{
    private readonly Dictionary<object, AgentInstance> targets = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> attached = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<long, AgentInstance> agents = new();
    private readonly Dictionary<long, IRuntimeGroup> groups = new();
    private readonly List<IScheduled> snapshot = new();
    internal readonly InferenceQueue Queue = new();
    internal Func<bool> Authority = () => true;
    internal Func<object, bool> ValidTarget = _ => true;
    internal Action<string>? Log;
    private long round, nextId;
    private int thread, offset;
    internal long Errors, Timeouts;
    internal bool Active { get; private set; }
    internal double Time { get; private set; }
    internal long Step { get; private set; }
    internal RuntimeMetrics Metrics => new(round, Time, agents.Count, Queue.Waiting, Queue.Running,
        Queue.Batches, Queue.Full, Errors, Timeouts);

    internal void Begin()
    {
        End(AgentStopReason.RoundEnded);
        thread = Environment.CurrentManagedThreadId;
        Time = 0;
        Step = 0;
        round++;
        Active = Authority();
    }

    internal void End(AgentStopReason reason)
    {
        Active = false;
        foreach (var group in groups.Values.ToArray()) group.Stop(reason);
        foreach (var a in agents.Values.ToArray()) a.Stop(reason);
        Queue.Prune();
    }

    internal void CheckThread()
    {
        if (Active && thread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Use the simulation thread.");
    }

    internal void Configure(RuntimeOptions options)
    {
        CheckThread();
        if (options is not { MaxConcurrency: > 0, MaxBatchSize: > 0, QueueCapacity: > 0, InferencePrefetch: >= 0 })
            throw new ArgumentOutOfRangeException(nameof(options));
        Queue.Prune();
        if (agents.Count != 0 || groups.Count != 0 || Queue.Running > 0) throw new InvalidOperationException("Runtime busy.");
        Queue.Options = options;
    }

    internal IAgentHandle[] List() { CheckThread(); return agents.Values.ToArray(); }
    internal IAgentHandle? Find(long id) { CheckThread(); return agents.GetValueOrDefault(id); }
    internal IAgentGroupHandle[] ListGroups() { CheckThread(); return groups.Values.ToArray(); }
    internal IAgentGroupHandle? FindGroup(long id) { CheckThread(); return groups.GetValueOrDefault(id); }
    internal string Target(long id) => agents[id].Target.GetType().Name + "@" +
        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(agents[id].Target).ToString("x");

    internal BindError RegistrationError()
    {
        if (Active && thread != Environment.CurrentManagedThreadId) return BindError.WrongThread;
        if (!Authority()) return BindError.NoAuthority;
        return Active ? BindError.None : BindError.NoRound;
    }

    internal bool CreateGroup<G, T, A>(string owner, IGroupAgent<G, T, A> master, IGroupPolicy<G, T, A> policy,
        GroupOptions options, [NotNullWhen(true)] out IAgentGroupHandle<T, A>? handle, out BindError error,
        IGroupObservationEnricher<G, T>? enricher)
    {
        handle = null;
        error = RegistrationError();
        if (error != BindError.None) return false;
        if (typeof(T) == typeof(Navigation.ControlSnapshot) && policy is not Perception.IRestricted)
        {
            error = BindError.RestrictedPolicyRequired;
            return false;
        }
        if (string.IsNullOrWhiteSpace(owner) || master == null || policy == null || options is not { Valid: true })
            error = BindError.InvalidArgument;
        else if (!attached.Add(master)) error = BindError.AgentOccupied;
        else
        {
            var context = new GroupContext(++nextId, owner, round) { SimulationTime = Time, SimulationStep = Step };
            var group = new AgentGroup<G, T, A>(this, context, master, policy, options, enricher);
            groups.Add(context.Id, group);
            if (group.Attach())
            {
                handle = group;
                return true;
            }
            error = group.StopReason == AgentStopReason.InvalidTarget ? BindError.InvalidTarget : BindError.AttachFailed;
        }
        return false;
    }

    internal void Remove(IRuntimeGroup group, object master)
    {
        groups.Remove(group.Id);
        attached.Remove(master);
    }

    internal bool Bind<T,A>(string owner, object target, IAgent<T,A> agent, IPolicy<T,A>? policy,
        AgentOptions options, [NotNullWhen(true)] out IAgentHandle? handle, out BindError error,
        IObservationEnricher<T>? enricher, IRuntimeGroup? group = null)
    {
        handle = null;
        error = RegistrationError();
        if (error != BindError.None) return false;
        if (string.IsNullOrWhiteSpace(owner) || target is null || target.GetType().IsValueType ||
            agent is null || (policy == null) == (group == null) || options is not { Valid: true }) error = BindError.InvalidArgument;
        else if ((agent is Navigation.CharacterAgent || target is Barotrauma.Character || typeof(T) == typeof(Navigation.ControlSnapshot))
            && (agent is not Navigation.CharacterAgent character || !character.IsActor(target) ||
                enricher != null || !(policy is Perception.IRestricted || group is { Restricted: true })))
            error = BindError.RestrictedPolicyRequired;
        else if (targets.ContainsKey(target)) error = BindError.TargetOccupied;
        else if (attached.Contains(agent)) error = BindError.AgentOccupied;
        else if (!ValidTarget(target)) error = BindError.InvalidTarget;
        else
        {
            var context = new AgentContext(++nextId, owner, round)
                { SimulationTime = Time, SimulationStep = Step, GroupId = group?.Id };
            if (agent is Navigation.CharacterAgent controlled) controlled.Restricted = true;
            var entry = new AgentInstance<T,A>(this, target, context, agent, policy, options, enricher, group);
            targets.Add(target, entry);
            attached.Add(agent);
            agents.Add(entry.Id, entry);
            if (entry.Attach())
            {
                handle = entry;
                error = BindError.None;
                return true;
            }
            error = entry.StopReason == AgentStopReason.InvalidTarget ? BindError.InvalidTarget : BindError.AttachFailed;
        }
        return false;
    }

    internal void Remove(AgentInstance a)
    {
        agents.Remove(a.Id);
        targets.Remove(a.Target);
        attached.Remove(a.Agent);
    }

    internal int UnbindOwner(string owner)
    {
        CheckThread();
        var matches = agents.Values.Where(a => a.Context.OwnerId == owner).ToArray();
        foreach (var group in groups.Values.Where(g => g.Context.OwnerId == owner).ToArray()) group.Dispose();
        foreach (var a in matches) a.Dispose();
        return matches.Length;
    }

    internal void Tick(float dt)
    {
        Queue.Prune();
        if (!Active) return;
        if (!Authority()) { End(AgentStopReason.AuthorityLost); return; }
        if (dt <= 0 || !float.IsFinite(dt)) return;
        thread = Environment.CurrentManagedThreadId; // Loading hooks can run on a different thread.
        Time += dt;
        Step++;
        if (agents.Count == 0 && groups.Count == 0) return;
        // A group takes one turn in the same admission rotation as a standalone agent.
        foreach (var a in agents.Values) if (a.Group == null) snapshot.Add(a);
        foreach (var group in groups.Values) snapshot.Add(group);
        try
        {
            foreach (var a in snapshot) a.Update(dt);
            // Rotate admission priority so a small queue cannot starve later entries.
            long full = Queue.Full;
            offset %= snapshot.Count;
            for (int i = 0; i < snapshot.Count; i++)
                snapshot[(offset + i) % snapshot.Count].Schedule();
            if (Queue.Full != full) offset++;
            Queue.Dispatch();
        }
        finally { snapshot.Clear(); }
    }
}
