static partial class Tests
{
    private static void CollectionEdges()
    {
        Begin();
        var team = new TeamQuery();
        var group = Create(team: team);
        var member = new MemberQuery();
        Bind(group, new Member(1), query: member);
        team.DuringSubmit = () => group.Dispose();
        Runtime.Tick(.01f);
        Check(member.Calls == 0 && group.Metrics.Cancelled == 1 && Runtime.Metrics.Agents == 0,
            "a synchronous detach during submission cannot start more queries");

        Begin();
        var master = new Master();
        var policy = new Policy();
        group = Create(master, policy);
        member = new MemberQuery();
        Bind(group, new Member(7), query: member);
        Runtime.Tick(.01f);
        master.ResourceVersion++;
        member.Gate.SetResult(new(ObservationStatus.Ready, 7));
        Until(() => group.Metrics.Rejected == 1);
        Check(policy.Calls == 0 && group.Metrics.ResourceConflicts == 1,
            "resource change while collecting discards the round before inference");

        Begin();
        member = new MemberQuery();
        group = Create(options: new() { ActionLifetime = TimeSpan.FromMilliseconds(40),
            CollectionTimeout = TimeSpan.FromMilliseconds(125), FailureThreshold = 1 });
        Bind(group, new Member(4), query: member);
        Runtime.Tick(.01f);
        Runtime.Tick(.11f);
        Runtime.Tick(.11f);
        Check(member.Token.IsCancellationRequested && member.Calls == 1 && group.Metrics is
            { Expired: 1, Timeouts: 0, Enqueued: 0 }, "simulation expiry cancels a hanging query without repeated submission");
        Until(() => group.StopReason != null);
        member.Gate.SetResult(new(ObservationStatus.Ready, 4));
        Check(group.StopReason == AgentStopReason.Faulted && group.Metrics is
            { Timeouts: 1, Committed: 0, LastCollectionMs: >= 120 }, "uncooperative collection still hits wall timeout after expiry");

        Begin(new() { QueueCapacity = 1, MaxConcurrency = 1 });
        var groups = new[] { Create(), Create() };
        var queries = new[] { new MemberQuery(), new MemberQuery() };
        for (int i = 0; i < groups.Length; i++) Bind(groups[i], new Member(i), query: queries[i]);
        for (int round = 1; round <= 4; round++)
        {
            // Inline continuations make both asynchronous completions visible on the very same tick.
            foreach (var query in queries) query.Gate = new();
            Runtime.Tick(.1f);
            for (int i = 0; i < queries.Length; i++) queries[i].Gate.SetResult(new(ObservationStatus.Ready, i));
            Until(() => groups.Sum(g => g.Metrics.Committed) >= round);
        }
        Check(groups.All(g => g.Metrics is { Committed: 2, QueueFull: 2 }),
            "two simultaneously ready groups alternate at capacity one");

        Begin();
        var inputs = new ReferenceInputs();
        var nullable = AgentRuntime.CreateGroup("nullable", inputs, inputs, new(), inputs);
        var bot = new ReferenceBot();
        if (!nullable.TryBind(bot, bot, out _, out var error, bot)) throw new InvalidOperationException(error.ToString());
        foreach (string missing in new[] { "global", "member", "global enrichment", "member enrichment" })
        {
            inputs.Missing = bot.Missing = missing;
            Runtime.Tick(.11f);
            Check(inputs.Calls == 0 && nullable.Metrics.Enqueued == 0 && nullable.Metrics.LastReason != null,
                $"require all rejects null {missing}");
        }
        inputs.Missing = bot.Missing = "";
        Runtime.Tick(.11f);
        Until(() => nullable.Metrics.Committed == 1);
        Check(inputs.Calls == 1 && nullable.Metrics.Skipped == 4, "clean recovery after missing observations");
    }

    private sealed class ReferenceInputs : IGroupAgent<string, string, string>,
        IGroupObservationEnricher<string, string>, IGroupPolicy<string, string, string>
    {
        internal string Missing = "";
        internal int Calls;
        public void OnAttached(GroupContext context) { }
        public bool IsValid => true;
        public long ResourceVersion => 1;
        public string Observe() => Missing == "global" ? null! : "global";
        public ValueTask<ObservationResult<string>> EnrichAsync(GroupSnapshot<string, string> snapshot,
            int queryBudget, CancellationToken token)
            => ValueTask.FromResult(new ObservationResult<string>(ObservationStatus.Ready,
                Missing == "global enrichment" ? null! : snapshot.Global));
        public ValueTask<GroupPlan<string>> DecideGroupAsync(GroupSnapshot<string, string> input, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult(new GroupPlan<string>(input.Frame, [new(input.Members[0].Key, "idle")]));
        }
        public bool ValidatePlan(GroupSnapshot<string, string> snapshot, GroupPlan<string> plan) => true;
        public void OnPlanCommitted(GroupPlan<string> plan) { }
        public void OnPlanInvalidated(long decisionId, GroupInvalidation reason) { }
        public void OnDetached(AgentStopReason reason) { }
    }

    private sealed class ReferenceBot : IAgent<string, string>, IObservationEnricher<string>
    {
        internal string Missing = "";
        public void OnAttached(AgentContext context) { }
        public bool IsValid => true;
        public string Observe() => Missing == "member" ? null! : "member";
        public ValueTask<ObservationResult<string>> EnrichAsync(string snapshot, CancellationToken token)
            => ValueTask.FromResult(new ObservationResult<string>(ObservationStatus.Ready,
                Missing == "member enrichment" ? null! : snapshot));
        public void ApplyAction(string value) { }
        public void OnDetached(AgentStopReason reason) { }
    }
}
