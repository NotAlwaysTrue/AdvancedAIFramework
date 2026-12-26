using System.Diagnostics.CodeAnalysis;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Scheduling;

namespace AdvancedAIFramework.Runtime;

internal sealed partial class AgentGroup<G, T, A> : IRuntimeGroup, IAgentGroupHandle<T, A>
{
    bool IRuntimeGroup.Restricted => policy is Perception.IRestricted;
    private readonly AgentRegistry registry;
    private readonly IGroupAgent<G, T, A> master;
    private readonly IGroupPolicy<G, T, A> policy;
    private readonly IGroupObservationEnricher<G, T>? enricher;
    private readonly GroupOptions options;
    private readonly AgentOptions timing;
    private readonly List<AgentInstance<T, A>> members = new();
    private AgentInstance<T, A>[]? bound, roster;
    private AgentInstance<T, A>[] published = [];
    private Dictionary<GroupMemberKey, GroupAction<A>>? activeActions;
    private GroupRequest<G, T, A>? pending;
    private GroupCollection<G, T>? collection;
    private int attaching, memberQueries;
    private double next, expires;
    private bool firstGrantDeferred;
    private long resourceVersion;

    internal AgentGroup(AgentRegistry registry, GroupContext context, IGroupAgent<G, T, A> master,
        IGroupPolicy<G, T, A> policy, GroupOptions options, IGroupObservationEnricher<G, T>? enricher)
    {
        this.registry = registry;
        Context = context;
        this.master = master;
        this.policy = policy;
        this.options = options;
        timing = options.Timing;
        this.enricher = enricher;
    }

    public GroupContext Context { get; }
    public long Id => Context.Id;
    public AgentState State { get; private set; } = AgentState.Attaching;
    public AgentStopReason? StopReason { get; private set; }
    public GroupMetrics Metrics { get; private set; }
    public IReadOnlyList<IAgentHandle> Members { get { registry.CheckThread(); return members.ToArray(); } }
    private bool Running => State == AgentState.Running;
    private AgentInstance<T, A>[] Roster => roster ??= members.Where(m => m.State == AgentState.Running).ToArray();

    internal bool Attach()
    {
        try
        {
            master.OnAttached(Context);
            if (State != AgentState.Attaching) return false;
            State = AgentState.Running;
            if (!master.IsValid) Stop(AgentStopReason.InvalidTarget);
            return Running;
        }
        catch (Exception ex) { Failure(ex.Message, fatal: true); return false; }
    }

    public bool TryBind(object target, IAgent<T, A> agent, [NotNullWhen(true)] out IAgentHandle? handle,
        out BindError error, IObservationEnricher<T>? enricher = null)
    {
        handle = null;
        error = registry.RegistrationError();
        if (error != BindError.None) return false;
        if (State is AgentState.Attaching or AgentState.Stopped) error = BindError.GroupStopped;
        else if (members.Count + attaching >= options.MaxMembers) error = BindError.GroupFull;
        else if (enricher != null && memberQueries >= options.MaxQueriesPerDecision) error = BindError.QueryBudgetExceeded;
        if (error != BindError.None) return false;

        // Reserve capacity across reentrant OnAttached calls.
        attaching++;
        if (enricher != null) memberQueries++;
        try
        {
            if (!registry.Bind(Context.OwnerId, target, agent, null, timing, out var entry, out error, enricher, this))
                return false;
            if (State == AgentState.Stopped)
            {
                entry.Dispose();
                error = BindError.GroupStopped;
                return false;
            }
            members.Add((AgentInstance<T, A>)entry);
            handle = entry;
        }
        finally
        {
            attaching--;
            if (handle == null && enricher != null) memberQueries--;
        }
        ChangeRoster(GroupInvalidation.RosterChanged);
        if (handle.State != AgentState.Stopped) return true;
        handle = null;
        error = BindError.AttachFailed;
        return false;
    }

    public bool Remove(long bindingId)
    {
        registry.CheckThread();
        if (registry.Find(bindingId) is not AgentInstance member || member.Group != this) return false;
        member.Dispose();
        return true;
    }

    public void MemberChanged(AgentInstance member)
    {
        if (member.State == AgentState.Stopped)
        {
            if (!members.Remove((AgentInstance<T, A>)member)) return;
            if (((AgentInstance<T, A>)member).Enricher != null) memberQueries--;
        }
        if (State != AgentState.Stopped)
            ChangeRoster(member.StopReason == AgentStopReason.Faulted
                ? GroupInvalidation.ExecutionFailed : GroupInvalidation.RosterChanged,member.Id);
    }

    private void ChangeRoster(GroupInvalidation reason,long? memberId = null)
    {
        Context.RosterVersion++;
        bound = roster = null;
        firstGrantDeferred = false;
        next = 0;
        Cancel(reason.ToString());
        if (memberId == null || !RevokeAffected(memberId.Value,reason)) Revoke(reason);
    }

    private bool RevokeAffected(long id,GroupInvalidation reason)
    {
        if (options.MissingMemberPolicy != MissingMemberPolicy.Independent ||
            master is not ILocalGroupRecovery recovery || Context.ActivePlanId is not long decision ||
            activeActions == null || master.ResourceVersion != resourceVersion || registry.Time >= expires) return false;
        var affected = activeActions.Keys.Where(k => k.BindingId == id).ToHashSet();
        if (affected.Count == 0) return false;
        bool changed;
        do
        {
            changed = false;
            foreach (var (key,action) in activeActions)
            {
                if (affected.Contains(key)) continue;
                if (action.DependsOn.Any(affected.Contains) || action.SharedResource is { } shared &&
                    affected.Any(k => activeActions[k].SharedResource == shared))
                    changed |= affected.Add(key);
            }
        } while (changed);
        if (affected.Count == activeActions.Count) return false;
        var removed = published.Where(m => affected.Any(k => k.BindingId == m.Id)).ToArray();
        published = published.Except(removed).ToArray();
        foreach (var key in affected) activeActions.Remove(key);
        foreach (var member in removed) member.Context.ActivePlanId = null;
        try
        {
            recovery.OnActionsRevoked(decision,[..affected.OrderBy(k => k.BindingId)],reason);
            resourceVersion = master.ResourceVersion;
        }
        catch (Exception ex) { Failure(ex.Message,fatal:true); }
        finally { foreach (var member in removed) member.Revoke(); }
        return true;
    }

    public bool Pause()
    {
        registry.CheckThread();
        if (!Running) return false;
        State = AgentState.Paused;
        ChangeRoster(GroupInvalidation.Paused);
        return State == AgentState.Paused;
    }

    public bool Resume()
    {
        registry.CheckThread();
        if (State != AgentState.Paused) return false;
        State = AgentState.Running;
        ChangeRoster(GroupInvalidation.RosterChanged);
        return Running;
    }

    public bool Reset()
    {
        registry.CheckThread();
        if (State is AgentState.Attaching or AgentState.Stopped) return false;
        ChangeRoster(GroupInvalidation.Reset);
        Metrics = Metrics with { ConsecutiveFailures = 0 };
        return State != AgentState.Stopped;
    }

    public void Dispose() { registry.CheckThread(); Stop(AgentStopReason.Released); }

    public void Stop(AgentStopReason reason)
    {
        if (State == AgentState.Stopped) return;
        State = AgentState.Stopped;
        StopReason = reason;
        Cancel(reason.ToString());
        Revoke(GroupInvalidation.Stopped);
        foreach (var member in members.ToArray()) member.Stop(reason);
        bound = roster = null;
        try { master.OnDetached(reason); }
        catch (Exception ex) { Failure(ex.Message); }
        finally { registry.Remove(this, master); }
    }

    private void Revoke(GroupInvalidation reason)
    {
        if (Context.ActivePlanId is not { } decision) return;
        var previous = published;
        published = [];
        activeActions = null;
        Context.ActivePlanId = null;
        foreach (var member in previous) member.Context.ActivePlanId = null;
        try { master.OnPlanInvalidated(decision, reason); }
        catch (Exception ex) { Failure(ex.Message, fatal: true); }
        foreach (var member in previous) member.Revoke();
    }

    public void Update(float dt)
    {
        if (State == AgentState.Stopped) return;
        Context.SimulationTime = registry.Time;
        Context.SimulationStep = registry.Step;
        try
        {
            if (!master.IsValid) { Stop(AgentStopReason.InvalidTarget); return; }
            // Use a stable copy because a validity check or callback can release a binding.
            foreach (var member in bound ??= members.ToArray())
            {
                member.Refresh();
                if (Running && member.State == AgentState.Running && member.Agent is Navigation.CharacterAgent c && c.Restricted)
                    c.SamplePerception();
                if (activeActions == null || member.State != AgentState.Running ||
                    !activeActions.TryGetValue(member.Key,out var action) ||
                    member.Agent is not IGroupActionValidator<A> || member.CanExecute(action, published: true)) continue;
                Cancel($"Action invalidated by member #{member.Id}");
                if (!RevokeAffected(member.Id,GroupInvalidation.ExecutionFailed)) Revoke(GroupInvalidation.ExecutionFailed);
                next = 0;
            }
            if (!Running) return;
            if (Context.ActivePlanId.HasValue)
            {
                if (registry.Time >= expires) Revoke(GroupInvalidation.Expired);
                else if (master.ResourceVersion != resourceVersion) Revoke(GroupInvalidation.ResourcesChanged);
            }
            if (Running && pending != null) Poll(pending, dt);
            // Publication, including every ApplyAction call, precedes the first simulation callback.
            foreach (var member in published)
            {
                if (!Running || !Context.ActivePlanId.HasValue) break;
                if (member.Context.ActivePlanId == Context.ActivePlanId) member.Execute(dt);
            }
        }
        catch (Exception ex) { Failure(ex.Message, fatal: true); }
    }

    private void Failure(string message, bool timeout = false, bool fatal = false)
    {
        registry.Errors++;
        if (timeout) registry.Timeouts++;
        Metrics = Metrics with
        {
            Failures = Metrics.Failures + 1, LastReason = message,
            ConsecutiveFailures = Metrics.ConsecutiveFailures + 1,
            Timeouts = Metrics.Timeouts + (timeout ? 1 : 0)
        };
        registry.Log?.Invoke($"Group #{Id} {Context.OwnerId} decision {Context.GroupDecisionId} {message}");
        if (fatal || Metrics.ConsecutiveFailures >= timing.FailureThreshold) Stop(AgentStopReason.Faulted);
    }
}
