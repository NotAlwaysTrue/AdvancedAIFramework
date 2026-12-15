static partial class Tests
{
    private static void Collection()
    {
        Begin();
        var policy = new Policy();
        var team = new TeamQuery();
        var group = Create(policy: policy, options: new() { MaxQueriesPerDecision = 2 }, team: team);
        var late = new MemberQuery();
        var early = new MemberQuery();
        var a = new Member(1);
        var b = new Member(2);
        Bind(group, a, query: late);
        Bind(group, b, query: early);
        Bind(group, new Member(3));
        Check(!group.TryBind(new object(), new Member(4), out _, out var error, new MemberQuery())
            && error == BindError.QueryBudgetExceeded, "reserved query budget");
        Runtime.Tick(.01f);
        early.Gate.SetResult(new(ObservationStatus.Ready, 2));
        Until(() => group.Metrics.ReadyMembers == 2);
        Runtime.Tick(.11f);
        Check(team.Thread == SimulationThread && early.Thread == team.Thread && late.Thread == team.Thread
            && team.Input!.Frame.SimulationStep == a.CaptureStep && team.Budget == 0 && team.Calls == 1,
            "all queries submitted in capture step, member budget deducted");
        Check(group.Metrics is { Captured: 1, ExpectedMembers: 3, ReadyMembers: 2, Skipped: > 0 } &&
            Runtime.Metrics.Running == 0 && policy.Calls == 0 && a.Observations == 1,
            "late required input holds one roster across due points without occupying inference");
        late.Gate.SetResult(new(ObservationStatus.Ready, 1));
        Until(() => group.Metrics.Committed == 1);
        Check(policy.Last!.Global == team.Input!.Global + 100 && policy.Last.Frame == team.Input.Frame &&
            policy.Calls == 1 && a.Applies == 1 && !a.Wrong && !b.Wrong, "one complete enriched round, no mixing");
        group.Dispose();

        Begin();
        policy = new Policy();
        group = Create(policy: policy, options: new() { CollectionTimeout = TimeSpan.FromMilliseconds(40) });
        var lost = new MemberQuery();
        var id = Bind(group, new Member(7), query: lost).Id;
        var independent = new Member(9);
        Solo(independent, independent);
        Runtime.Tick(.001f);
        long start = Runtime.Step;
        Until(() => group.Metrics.Timeouts == 1 && independent.Applies > 0 && lost.Token.IsCancellationRequested);
        Check(Runtime.Step > start && group.Metrics.LastReason == $"Collection timeout waiting for member #{id}" &&
            policy.Calls == 0 && group.Metrics.Failures == 1, "never-ready input times out by member while other decisions execute");
        lost.Gate.SetResult(new(ObservationStatus.Ready, 7));
        Runtime.Tick(.001f);
        Check(policy.Calls == 0, "late result discarded");

        Begin();
        policy = new Policy();
        team = new TeamQuery { Status = ObservationStatus.Skip };
        group = Create(policy: policy, team: team);
        Bind(group, new Member(8));
        Runtime.Tick(.01f);
        Check(group.Metrics is { Skipped: 1, Failures: 0, LastReason: "team query" } && policy.Calls == 0,
            "transient collection skip");
        team.Status = ObservationStatus.Failed;
        for (int i = 0; i < 3; i++) Runtime.Tick(.11f);
        Check(group.StopReason == AgentStopReason.Faulted && group.Metrics.Failures == 3 &&
            AgentRuntime.List().Count == 0, "collection failure threshold releases control");
    }

    private static void Rejections()
    {
        void Invalid(string name, Func<Plan, Plan> mutate, bool conflict = false)
        {
            Begin();
            var policy = new Policy { Decide = (input, _) => ValueTask.FromResult(mutate(Policy.Map(input))) };
            var master = new Master();
            var group = Create(master, policy);
            var members = new Member[] { new(1), new(2), new(3) };
            foreach (var m in members) Bind(group, m);
            Until(() => group.Metrics.Rejected > 0);
            Check(group.Metrics.Committed == 0 && master.Commits == 0 && members.All(m => m.Applies == 0 && m.Steps == 0)
                && group.Metrics.ResourceConflicts == (conflict ? 1 : 0), $"reject atomically, {name}");
        }
        Invalid("wrong binding", p => p with { Actions = p.Actions.SetItem(1, new(new(-1, 0), 0)) });
        Invalid("wrong episode", p => p with { Actions = p.Actions.SetItem(1,
            p.Actions[1] with { Key = p.Actions[1].Key with { EpisodeId = 99 } }) });
        Invalid("duplicate", p => p with { Actions = p.Actions.SetItem(0, p.Actions[1]) });
        Invalid("missing", p => p with { Actions = p.Actions.RemoveAt(2) });
        Invalid("extra", p => p with { Actions = p.Actions.Add(new(new(-1, 0), 0)) });
        Invalid("default array", p => p with { Actions = default });
        Invalid("wrong round", p => p with { Frame = p.Frame with { RoundId = 0 } });
        Invalid("wrong group", p => p with { Frame = p.Frame with { GroupId = 0 } });
        Invalid("wrong decision", p => p with { Frame = p.Frame with { GroupDecisionId = 0 } });
        Invalid("wrong roster", p => p with { Frame = p.Frame with { RosterVersion = 0 } });
        Invalid("wrong simulation step", p => p with { Frame = p.Frame with { SimulationStep = -1 } });
        Invalid("wrong resource version", p => p with { Frame = p.Frame with { ResourceVersion = -1 } });
        Invalid("extended lifetime", p => p with { ExpiresAt = p.ExpiresAt + 1 });
        Invalid("NaN deadline", p => p with { ExpiresAt = double.NaN });
        Invalid("double claim", p => p with
            { Actions = [.. p.Actions.Select(a => a with { ExclusiveResource = "pump" })] }, true);

        Begin();
        var master = new Master { Reject = true };
        var group = Create(master);
        var actor = new Member(1);
        Bind(group, actor);
        Until(() => group.Metrics.Rejected > 0);
        master.Reject = false;
        Runtime.Tick(.11f);
        master.ResourceVersion++;
        Until(() => group.Metrics.Rejected == 2);
        Check(group.Metrics.ResourceConflicts == 2 && actor.Applies == 0, "master veto and live ownership change");
        Runtime.Tick(.11f);
        Until(() => actor.Steps == 1);
        master.ResourceVersion++;
        Runtime.Tick(.001f);
        Check(master.Lease == null && actor.Clears == 1 && actor.Steps == 1, "resource loss revokes an active plan");
        Begin();
        var expired = new Policy
        {
            Decide = (input, _) => ValueTask.FromResult(Policy.Map(input) with { ExpiresAt = input.Frame.SimulationTime })
        };
        group = Create(policy: expired);
        Bind(group, new Member(1));
        Until(() => group.Metrics.Expired > 0);
        Check(group.Metrics.Committed == 0, "policy-shortened expiry checked before publication");
        Begin();
        var query = new TeamQuery();
        group = Create(team: query);
        actor = new(1);
        Bind(group, actor);
        Until(() => actor.Applies > 0);
        query.Status = ObservationStatus.Skip;
        Runtime.Tick(.15f);
        Runtime.Tick(.16f);
        Check(group.Metrics.Skipped == 2 && actor.Clears == 1 && actor.Applies == 1 &&
            group.Context.ActivePlanId == null, "skips cannot renew a previous plan");
    }
}
