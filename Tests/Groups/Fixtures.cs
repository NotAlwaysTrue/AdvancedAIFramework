global using System.Collections.Immutable;
global using AdvancedAIFramework.API;
global using Frame = AdvancedAIFramework.API.GroupSnapshot<int, int>;
global using Plan = AdvancedAIFramework.API.GroupPlan<int>;
global using Group = AdvancedAIFramework.API.IAgentGroupHandle<int, int>;

sealed class Master : IGroupAgent<int, int, int>
{
    internal GroupContext Context = null!;
    internal int Commits, Releases, Detached, Observations;
    internal long? Lease;
    internal bool Reject, ThrowOnCommit, ThrowOnAttach, ThrowOnCleanup;
    internal Action? DuringValidation;
    public bool IsValid { get; set; } = true;
    public long ResourceVersion { get; set; }
    public void OnAttached(GroupContext context)
    {
        Context = context;
        if (ThrowOnAttach) throw new InvalidOperationException("attach");
    }
    public int Observe()
    {
        Observations++;
        return checked((int)Context.SimulationStep);
    }
    public bool ValidatePlan(Frame snapshot, Plan plan)
    {
        DuringValidation?.Invoke();
        return !Reject;
    }
    public void OnPlanCommitted(Plan plan)
    {
        Commits++;
        Lease = plan.Frame.GroupDecisionId;
        if (ThrowOnCommit) throw new InvalidOperationException("commit");
    }
    public void OnPlanInvalidated(long decisionId, GroupInvalidation reason)
    {
        if (Lease != decisionId) throw new InvalidOperationException("Wrong reservation released");
        Lease = null;
        Releases++;
        if (ThrowOnCleanup) throw new InvalidOperationException("cleanup");
    }
    public void OnDetached(AgentStopReason reason) => Detached++;
}

sealed class Member(int id) : IAgent<int, int>, ISimulationAgent, IPolicy<int, int>, IGroupActionValidator<int>
{
    internal AgentContext Context = null!;
    internal int Applies, Clears, Detaches, Steps, Observations, IndividualCalls;
    internal long CaptureStep, FirstStep;
    internal long? ReadPlan;
    internal bool Wrong, ThrowOnApply, ThrowOnStep, ThrowOnObserve;
    internal bool ActionValid = true;
    public bool CanExecute(GroupAction<int> action) => ActionValid;
    internal Action? DuringStep, DuringApply, DuringAttach;
    public bool IsValid { get; set; } = true;
    public void OnAttached(AgentContext context)
    {
        Context = context;
        DuringAttach?.Invoke();
    }
    public int Observe()
    {
        if (ThrowOnObserve) throw new InvalidOperationException("member observe");
        Observations++;
        CaptureStep = Context.SimulationStep;
        return id;
    }
    public void ApplyAction(int action)
    {
        if (ThrowOnApply) throw new InvalidOperationException("member apply");
        Applies++;
        Wrong |= action != id;
        ReadPlan = Context.ActivePlanId;
        DuringApply?.Invoke();
    }
    public void OnSimulationStep(float dt)
    {
        if (ThrowOnStep) throw new InvalidOperationException("member step");
        if (++Steps == 1) FirstStep = Context.SimulationStep;
        Wrong |= Context.ActivePlanId != ReadPlan;
        DuringStep?.Invoke();
    }
    public void OnActionInvalidated() => Clears++;
    public void OnDetached(AgentStopReason reason) => Detaches++;
    public ValueTask<int> DecideAsync(int value, CancellationToken token)
    {
        Interlocked.Increment(ref IndividualCalls);
        return ValueTask.FromResult(value);
    }
}

sealed class Policy : IGroupPolicy<int, int, int>, IPolicy<int, int>
{
    internal int Calls, Individuals, Worker, Active;
    internal bool Reentered;
    internal Frame? Last;
    internal Func<Frame, CancellationToken, ValueTask<Plan>>? Decide;
    internal CancellationToken Token;
    internal static Plan Map(Frame input) => new(input.Frame,
        [.. input.Members.Reverse().Select(m => new GroupAction<int>(m.Key, m.Observation))]);

    public async ValueTask<Plan> DecideGroupAsync(Frame snapshot, CancellationToken token)
    {
        if (Interlocked.Increment(ref Active) > 1) Reentered = true;
        try
        {
            Worker = Environment.CurrentManagedThreadId;
            Last = snapshot;
            Token = token;
            Interlocked.Increment(ref Calls);
            return Decide == null ? Map(snapshot) : await Decide(snapshot, token).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref Active); }
    }
    public ValueTask<int> DecideAsync(int observation, CancellationToken token)
    {
        if (Interlocked.Increment(ref Active) > 1) Reentered = true;
        Interlocked.Increment(ref Individuals);
        Interlocked.Decrement(ref Active);
        return ValueTask.FromResult(observation);
    }
}

sealed class MemberQuery : IObservationEnricher<int>
{
    internal TaskCompletionSource<ObservationResult<int>> Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Thread, Calls;
    internal CancellationToken Token;
    public ValueTask<ObservationResult<int>> EnrichAsync(int value, CancellationToken token)
    {
        Thread = Environment.CurrentManagedThreadId;
        Token = token;
        Calls++;
        return new(Gate.Task);
    }
}

sealed class TeamQuery : IGroupObservationEnricher<int, int>
{
    internal int Thread, Budget, Calls;
    internal Frame? Input;
    internal Action? DuringSubmit;
    internal ObservationStatus Status = ObservationStatus.Ready;
    public ValueTask<ObservationResult<int>> EnrichAsync(Frame value, int budget, CancellationToken token)
    {
        Thread = Environment.CurrentManagedThreadId;
        Input = value;
        Budget = budget;
        Calls++;
        DuringSubmit?.Invoke();
        return ValueTask.FromResult(new ObservationResult<int>(Status, value.Global + 100) { Reason = "team query" });
    }
}
