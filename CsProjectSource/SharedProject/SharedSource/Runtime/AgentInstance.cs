using System.Diagnostics;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Scheduling;

namespace AdvancedAIFramework.Runtime;

internal interface IDecisionObserver<T>
{
    bool TryObserveForDecision(out T snapshot);
}

// Admission runs before the current lifetime or applied count can change.
internal interface IStagedAction<A>
{
    bool Stage(GroupAction<A> assignment, double expires);
    bool StillAuthorized(GroupAction<A> assignment);
}

internal abstract class AgentInstance(AgentRegistry registry, object target, AgentContext context,
    object agent, AgentOptions options, IRuntimeGroup? group) : IAgentHandle, IScheduled
{
    internal readonly object Target = target;
    internal readonly IRuntimeGroup? Group = group;
    internal GroupMemberKey Key => new(Id, Context.EpisodeId);
    internal object Agent => agent;
    protected readonly AgentRegistry Registry = registry;
    protected readonly AgentOptions Options = options;
    protected Request? Pending;
    protected double Expires;
    protected AgentMetrics Stats;
    private double next;
    private bool action, transitioning;
    public AgentContext Context { get; } = context;
    public long Id => Context.Id;
    public AgentState State { get; private set; } = AgentState.Attaching;
    public AgentStopReason? StopReason { get; private set; }
    public AgentMetrics Metrics => Stats;
    protected bool Running => State == AgentState.Running;

    protected abstract void Attached();
    protected abstract bool Valid { get; }
    protected abstract void Detached(AgentStopReason reason);
    protected abstract void Observe();
    protected abstract void Poll();

    internal bool Attach()
    {
        try
        {
            Attached();
            if (State != AgentState.Attaching) return false;
            State = AgentState.Running;
            if (!Valid) Stop(AgentStopReason.InvalidTarget);
            return Running;
        }
        catch (Exception ex) { Fail(ex.Message, fatal: true); return false; }
    }

    internal void Refresh()
    {
        if (State == AgentState.Stopped) return;
        Context.SimulationTime = Registry.Time;
        Context.SimulationStep = Registry.Step;
        try
        {
            if (!Registry.ValidTarget(Target) || !Valid) Stop(AgentStopReason.InvalidTarget);
        }
        catch (Exception ex) { Fail(ex.Message, fatal: true); }
    }

    public void Update(float dt)
    {
        Refresh();
        try
        {
            if (Pending is { Cancelled: true } cancelled && cancelled.Work?.Completion.IsCompleted != false)
                Pending = null;
            if (!Running) return;
            if (agent is Navigation.CharacterAgent character && character.Restricted)
                character.SamplePerception();
            if (action && Registry.Time >= Expires) Invalidate();
            if (Running && Pending is { Cancelled: false }) Poll();
            Execute(dt);
        }
        catch (Exception ex) { Fail(ex.Message, fatal: true); }
    }

    internal void Execute(float dt)
    {
        if (!Running || !action || agent is not ISimulationAgent sim) return;
        try { sim.OnSimulationStep(dt); }
        catch (Exception ex) { Fail(ex.Message, fatal: true); }
    }

    internal void Revoke()
    {
        Context.ActivePlanId = null;
        try { Invalidate(); }
        catch (Exception ex) { Fail(ex.Message, fatal: true); }
    }

    public void Schedule()
    {
        if (!Running || Registry.Time + 1e-8 < next) return;
        next = next == 0 ? Registry.Time + Options.Period : next + Options.Period;
        if (next <= Registry.Time) next = Registry.Time + Options.Period;
        if (Pending != null) { Skip(); return; }
        Context.DecisionId++;
        try
        {
            if (!Registry.ValidTarget(Target)) { Stop(AgentStopReason.InvalidTarget); return; }
            Observe();
        }
        catch (Exception ex) { Pending = null; Fail(ex.Message); }
    }

    protected bool Deliver<T, A>(IAgent<T, A> receiver, GroupAction<A> assignment, Request request, double deadline)
    {
        var staged = receiver as IStagedAction<A>;
        if (staged != null && !staged.Stage(assignment, deadline)) { Skip(); return false; }
        action = true;
        Expires = deadline;
        try { if (staged == null) receiver.ApplyAction(assignment.Action); }
        catch (Exception ex) { Safe(Invalidate); Fail(ex.Message); return false; }
        if (Group != null && (!Running || !action)) return false;
        Stats = Stats with { Applied = Stats.Applied + 1, ConsecutiveFailures = 0,
            LastEndToEndMs = Stopwatch.GetElapsedTime(request.Created).TotalMilliseconds };
        return true;
    }

    protected void Skip() => Stats = Stats with { Skipped = Stats.Skipped + 1 };

    protected void Fail(string error, bool timeout = false, bool fatal = false)
    {
        Registry.Errors++;
        if (timeout) Registry.Timeouts++;
        Stats = Stats with { Failures = Stats.Failures + 1, LastError = error,
            ConsecutiveFailures = Stats.ConsecutiveFailures + 1, Timeouts = Stats.Timeouts + (timeout ? 1 : 0) };
        Registry.Log?.Invoke($"#{Id} {Context.OwnerId} {error}");
        if (fatal || Stats.ConsecutiveFailures >= Options.FailureThreshold) Stop(AgentStopReason.Faulted);
    }

    private void Invalidate()
    {
        if (!action) return;
        action = false;
        (agent as ISimulationAgent)?.OnActionInvalidated();
    }

    private void Clear()
    {
        Pending?.Cancel();
        if (Pending?.Work?.Completion.IsCompleted != false) Pending = null;
        next = 0;
        Invalidate();
    }

    private bool Change(Action change)
    {
        Registry.CheckThread();
        if (transitioning || State is AgentState.Stopped or AgentState.Attaching) return false;
        transitioning = true;
        try
        {
            change();
            if (State != AgentState.Stopped) Group?.MemberChanged(this);
            return State != AgentState.Stopped;
        }
        catch (Exception ex) { Fail(ex.Message, fatal: true); return false; }
        finally { transitioning = false; }
    }

    public bool Pause() => Running && Change(() =>
    {
        Clear();
        if (Running) State = AgentState.Paused;
    });
    public bool Resume() => State == AgentState.Paused && Change(() => State = AgentState.Running);
    public bool StartEpisode() => !Context.InEpisode && Change(() =>
    {
        Clear();
        if (State == AgentState.Stopped) return;
        Context.EpisodeId++;
        Context.InEpisode = true;
        (agent as IEpisodeAgent)?.OnEpisodeStarted();
    });
    public bool ResetEpisode() => Context.InEpisode && Change(() =>
    {
        Clear();
        if (State == AgentState.Stopped) return;
        Context.EpisodeId++;
        (agent as IEpisodeAgent)?.OnEpisodeReset();
    });
    public bool EndEpisode() => Context.InEpisode && Change(() => { Clear(); CloseEpisode(); });
    private void CloseEpisode()
    {
        if (!Context.InEpisode) return;
        Context.InEpisode = false;
        // A binding can keep deciding outside an episode. Never reuse the completed
        // episode's event cursor or authorization scope for those observations.
        if (State != AgentState.Stopped && agent is Navigation.CharacterAgent { Restricted:true })
            Context.EpisodeId++;
        (agent as IEpisodeAgent)?.OnEpisodeEnded();
    }

    public void Dispose() { Registry.CheckThread(); Stop(AgentStopReason.Released); }
    internal void Stop(AgentStopReason reason)
    {
        if (State == AgentState.Stopped) return;
        State = AgentState.Stopped;
        StopReason = reason;
        Group?.MemberChanged(this);
        Safe(Clear);
        Safe(CloseEpisode);
        Safe(() => Detached(reason));
        Registry.Remove(this);
    }
    private void Safe(Action callback)
    {
        try { callback(); }
        catch (Exception ex) { Registry.Errors++; Registry.Log?.Invoke($"#{Id} cleanup {ex.Message}"); }
    }
}

internal sealed class AgentInstance<T,A>(AgentRegistry registry, object target, AgentContext context,
    IAgent<T,A> agent, IPolicy<T,A>? policy, AgentOptions options, IObservationEnricher<T>? enricher,
    IRuntimeGroup? group)
    : AgentInstance(registry, target, context, agent, options, group)
{
    internal IObservationEnricher<T>? Enricher => enricher;
    private bool ObserveDecision(out T value)
    {
        if (agent is IDecisionObserver<T> observer) return observer.TryObserveForDecision(out value);
        value = agent.Observe();
        return true;
    }

    internal bool Capture(out GroupMember<T> member)
    {
        try
        {
            if (!Registry.ValidTarget(Target))
            {
                member = default;
                Stop(AgentStopReason.InvalidTarget);
                return false;
            }
            long decision = ++Context.DecisionId;
            if (!ObserveDecision(out var observation)) { member = default; return false; }
            member = new(Key,decision,observation);
            return Running && member.Observation is not null;
        }
        catch (Exception ex)
        {
            member = default;
            Fail(ex.Message);
            return false;
        }
    }

    internal bool Apply(GroupAction<A> action, Request request, double deadline) =>
        Deliver(agent, action, request, deadline);

    internal bool CanExecute(GroupAction<A> action, bool published = false)
    {
        try
        {
            if (published && agent is IStagedAction<A> staged) return staged.StillAuthorized(action);
            return agent is not IGroupActionValidator<A> guard || guard.CanExecute(action);
        }
        catch (Exception ex) { Fail(ex.Message, fatal: true); return false; }
    }

    // Only the agent owns this slot. Poll has observed completion of the entire
    // batch and delivered this member successfully before clearing its payload.
    // Never recycle a queued, cancelled, failed or timed-out request.
    private Request<T,A>? idleRequest;
    private bool enriching;
    private ObservationResult<T> result;
    protected override void Attached() => agent.OnAttached(Context);
    protected override bool Valid => agent.IsValid;
    protected override void Detached(AgentStopReason reason) => agent.OnDetached(reason);

    protected override void Observe()
    {
        var request = idleRequest;
        idleRequest = null;
        double expires = Registry.Time + Options.Lifetime;
        if (request == null) request = new Request<T,A>(policy!, Context.DecisionId, expires, Options.InferenceTimeout);
        else request.Restart(Context.DecisionId, expires);
        Pending = request;
        if (!ObserveDecision(out var observation))
        {
            if (Pending == request) { Pending = null; Skip(); }
            return;
        }
        request.Observation = observation;
        if (request.Cancelled) return;
        enriching = enricher != null;
        if (enricher == null) { Enqueue(request); return; }
        request.Work = new Work(Options.ObservationTimeout, async token =>
            result = await enricher.EnrichAsync(request.Observation, token).ConfigureAwait(false));
        if (request.Cancelled) request.Cancel();
        else Poll();
    }

    private void Enqueue(Request<T,A> request)
    {
        enriching = false;
        request.Work = null;
        if (!Registry.Queue.Offer(request)) { Pending = null; Skip(); }
    }

    protected override void Poll()
    {
        var request = (Request<T,A>)Pending!;
        if (request.Sequence != Context.DecisionId || request.Cancelled || !Running) return;
        var work = request.Work;
        if (work != null && work.TimedOut)
        {
            request.Cancel();
            if (work.Completion.IsCompleted) Pending = null;
            Fail(enriching ? "Observation timeout" : "Inference timeout", timeout: true);
            return;
        }
        if (work != null && !work.Completion.IsCompleted) return;
        if (work != null)
        {
            double ms = work.Duration.TotalMilliseconds;
            Stats = enriching ? Stats with { LastObservationMs = ms } : Stats with { LastInferenceMs = ms };
            if (work.Error != null)
            {
                Pending = null;
                if (work.Error is OperationCanceledException) Skip();
                else Fail(work.Error.Message);
                return;
            }
        }
        if (Registry.Time >= request.Expires)
        {
            request.Cancel();
            Pending = null;
            Stats = Stats with { Expired = Stats.Expired + 1 };
            return;
        }
        if (work == null) return;
        if (enriching && result.Status == ObservationStatus.Ready)
        {
            request.Observation = result.Observation;
            Enqueue(request);
            return;
        }
        Pending = null;
        if (!enriching)
        {
            if (Apply(new(Key, request.Action), request, request.Expires) && !request.Cancelled)
            {
                request.Work = null;
                request.Observation = default!;
                request.Action = default!;
                idleRequest = request;
            }
        }
        else if (result.Status is ObservationStatus.Skip or ObservationStatus.Cancelled) Skip();
        else Fail("Observation failed");
    }
}
