using System.Diagnostics;

static partial class Tests
{
    private static readonly AdvancedAIFramework.Runtime.AgentRegistry Runtime = AgentRuntime.Registry;
    private static readonly int SimulationThread = Environment.CurrentManagedThreadId;
    private static int passed;

    static void Main()
    {
        Runtime.Log = message => Console.WriteLine("DIAGNOSTIC " + message);
        Registration();
        WholeGroup();
        Collection();
        CollectionEdges();
        Rejections();
        Lifecycle();
        Contention();
        FailureIsolation();
        Begin();
        Runtime.End(AgentStopReason.Unloaded);
        Check(AgentRuntime.List().Count == 0 && AgentRuntime.ListGroups().Count == 0 &&
            Runtime.Metrics is { Running: 0, Waiting: 0 }, "no bindings, groups or workers left");
        Console.WriteLine($"PASS {passed} group checks");
    }

    private static void Check(bool result, string name)
    {
        if (!result) throw new InvalidOperationException($"{name} {Runtime.Metrics}");
        passed++;
        Console.WriteLine("PASS " + name);
    }

    private static void Begin(RuntimeOptions? options = null)
    {
        Runtime.Authority = () => true;
        Runtime.ValidTarget = _ => true;
        Runtime.Begin();
        Until(() => Runtime.Metrics.Running == 0);
        AgentRuntime.Configure(options ?? new());
    }

    private static void Until(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds > 5000)
                throw new TimeoutException(Runtime.Metrics + " " + string.Join(" ", AgentRuntime.ListGroups().Select(g => g.Metrics)));
            Thread.Sleep(1);
            Runtime.Tick(.0001f);
        }
    }

    private static Group Create(Master? master = null, Policy? policy = null, GroupOptions? options = null,
        TeamQuery? team = null) => AgentRuntime.CreateGroup("group", master ?? new(), policy ?? new(), options ?? new(), team);

    private static IAgentHandle Bind(Group group, Member member, object? target = null, MemberQuery? query = null)
    {
        if (!group.TryBind(target ?? member, member, out var handle, out var error, query))
            throw new InvalidOperationException(error.ToString());
        return handle;
    }

    private static IAgentHandle Solo(object target, Member member, IPolicy<int, int>? policy = null)
    {
        if (!AgentRuntime.TryBind("solo", target, member, policy ?? member, new(), out var handle, out var error))
            throw new InvalidOperationException(error.ToString());
        return handle;
    }

    private static void Registration()
    {
        var master = new Master();
        var policy = new Policy();
        Check(!AgentRuntime.TryCreateGroup("test", master, policy, new(), out _, out var error) &&
            error == BindError.NoRound, "no round");
        Begin();
        Runtime.Authority = () => false;
        Check(!AgentRuntime.TryCreateGroup("test", master, policy, new(), out _, out error) &&
            error == BindError.NoAuthority, "no authority");
        Runtime.Authority = () => true;
        Check(new GroupOptions[] { new() { DecisionFrequency = double.NaN }, new() { CollectionTimeout = default },
            new() { MaxMembers = 0 }, new() { MaxQueriesPerDecision = -1 }, new() { Mode = (GroupMode)1 },
            new() { MissingMemberPolicy = (MissingMemberPolicy)1 } }.All(o =>
                !AgentRuntime.TryCreateGroup("test", master, policy, o, out _, out var e) && e == BindError.InvalidArgument),
            "reject invalid settings and unsupported modes");
        var group = Create(master, policy);
        Runtime.Tick(.01f);
        Check(master.Observations == 0 && policy.Calls == 0 && AgentRuntime.FindGroup(group.Id) == group &&
            AgentRuntime.List().Count == 0, "empty master has no pawn or inference");
        Check(!AgentRuntime.TryCreateGroup("other", master, policy, new(), out _, out error) &&
            error == BindError.AgentOccupied, "master reference uniqueness");
        Check(Task.Run(() => !group.TryBind(new object(), new Member(0), out _, out var e) && e == BindError.WrongThread
            && !AgentRuntime.TryCreateGroup("other", new Master(), policy, new(), out _, out e)
            && e == BindError.WrongThread).Result, "simulation thread for master and member registration");
        var pawn = new object();
        var member = new Member(2);
        var standalone = Solo(pawn, member);
        Check(!group.TryBind(pawn, new Member(1), out _, out error) && error == BindError.TargetOccupied &&
            !group.TryBind(new object(), member, out _, out error) && error == BindError.AgentOccupied, "solo first");
        standalone.Dispose();
        var binding = Bind(group, member, pawn);
        Check(!AgentRuntime.TryBind("other", pawn, new Member(2), policy, new(), out _, out error) &&
            error == BindError.TargetOccupied && !AgentRuntime.TryBind("other", new object(), member, policy,
                new(), out _, out error) && error == BindError.AgentOccupied, "group first");
        Check(group.Remove(binding.Id) && !group.Remove(binding.Id) && member.Detaches == 2 &&
            AgentRuntime.Find(binding.Id) == null, "remove through group releases registry indices");
        Solo(pawn, member).Dispose();
        var invalid = new Member(1) { IsValid = false };
        Check(!group.TryBind(pawn, invalid, out _, out error) && error == BindError.InvalidTarget &&
            invalid.Detaches == 1 && group.Members.Count == 0, "invalid member rolls back");
        Bind(group, member, pawn);
        var empty = Create();
        Check(AgentRuntime.UnbindOwner("group") == 1 && empty.State == AgentState.Stopped &&
            AgentRuntime.ListGroups().Count == 0 && master.Detached == 1 && member.Detaches == 4, "owner also releases empty groups");
        group.Dispose();
        Check(!group.TryBind(pawn, member, out _, out error) && error == BindError.GroupStopped &&
            master.Detached == 1, "idempotent group shutdown");
        var bad = new Master { ThrowOnAttach = true };
        Check(!AgentRuntime.TryCreateGroup("test", bad, policy, new(), out _, out error) &&
            error == BindError.AttachFailed && bad.Detached == 1, "failed master attachment rolls back");
        bad.ThrowOnAttach = false;
        Create(bad).Dispose();
        var limited = Create(options: new() { MaxMembers = 1 });
        bool refused = false;
        Bind(limited, new Member(3) { DuringAttach = () => refused =
            !limited.TryBind(new object(), new Member(4), out _, out var e) && e == BindError.GroupFull });
        Check(refused && limited.Members.Count == 1, "reentrant attach respects group capacity");
    }

    private static void WholeGroup()
    {
        Begin(new() { MaxBatchSize = 2, QueueCapacity = 1, MaxConcurrency = 1 });
        var policy = new Policy();
        var master = new Master();
        var group = Create(master, policy, new() { MaxMembers = 100 });
        var members = Enumerable.Range(0, 100).Select(i => new Member(i)).ToArray();
        foreach (var member in members) Bind(group, member);
        Check(!group.TryBind(new object(), new Member(100), out _, out var error) && error == BindError.GroupFull,
            "explicit group size limit");
        bool allPublished = false, allDelivered = false;
        members[0].DuringApply = () => allPublished = members.All(m => m.Context.ActivePlanId == 1) && master.Lease == 1;
        members[0].DuringStep = () => allDelivered = members.All(m => m.Applies == 1);
        Until(() => members[^1].Steps > 0);
        Check(policy.Calls == 1 && policy.Last is { Members.Length: 100 } && group.Metrics is
            { Enqueued: 1, Committed: 1, ExpectedMembers: 100, ReadyMembers: 100, Rejected: 0 } &&
            policy.Worker != SimulationThread && members.All(m => m.IndividualCalls == 0),
            "100 independent bindings, batch limit 2, one background group call, zero individual calls");
        Check(members.All(m => m.CaptureStep == policy.Last!.Global && m.CaptureStep == policy.Last.Frame.SimulationStep
            && m.Applies == 1 && !m.Wrong && m.Context.GroupId == group.Id), "same-step capture, reverse keyed delivery");
        Check(allPublished && allDelivered && members.All(m => m.ReadPlan == 1 && m.FirstStep == members[0].FirstStep),
            $"all 100 read plan 1 at step {members[0].FirstStep} after full publication");
        Runtime.Tick(.01f);
        Check(members.All(m => m.Applies == 1 && m.Steps == 2), "continuous execution without redelivery");
        group.Dispose();
        Check(members.All(m => m.Clears == 1 && m.Detaches == 1) && master.Lease == null, "full release");
    }
}
