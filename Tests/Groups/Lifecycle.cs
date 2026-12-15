static partial class Tests
{
    private static void Lifecycle()
    {
        Begin();
        var master = new Master();
        var group = Create(master);
        var a = new Member(1);
        var b = new Member(2);
        var first = Bind(group, a);
        Bind(group, b);
        Until(() => master.Commits == 1);
        long version = group.Context.RosterVersion;
        Check(first.Pause() && first.State == AgentState.Paused && master.Lease == null &&
            a.Clears == 1 && b.Clears == 1 && group.Context.RosterVersion > version, "member pause releases plan and reservations");
        Until(() => master.Commits == 2);
        Check(a.Applies == 1 && b.Applies == 2 && first.Resume() && first.StartEpisode(), "remaining roster recovers");
        Until(() => master.Commits == 3);
        Check(first.ResetEpisode() && first.Context.EpisodeId == 2 && group.Context.ActivePlanId == null &&
            first.EndEpisode(), "member episode changes invalidate the roster");
        Until(() => master.Commits == 4);
        Check(group.Pause() && master.Lease == null && group.Members.Count == 2, "group pause retains bindings");
        Runtime.Tick(.4f);
        Check(master.Commits == 4 && group.Resume(), "paused group never schedules");
        Until(() => master.Commits == 5);
        Check(group.Reset() && master.Lease == null && a.Context.ActivePlanId == null, "reset revokes plan immediately");
        Until(() => master.Commits == 6);
        a.IsValid = false;
        Runtime.Tick(.001f);
        Check(first.StopReason == AgentStopReason.InvalidTarget && group.Members.Count == 1 && a.Detaches == 1 &&
            master.Lease == null, "invalid target releases its binding");
        Until(() => master.Commits == 7);
        master.IsValid = false;
        Runtime.Tick(.001f);
        Check(group.StopReason == AgentStopReason.InvalidTarget && master.Detached == 1 &&
            b.Detaches == 1 && master.Lease == null, "invalid master releases group");
        a.IsValid = true;
        Solo(a, a).Dispose();
        Solo(b, b).Dispose();

        foreach (var kind in new[] { "join", "remove", "pause", "episode", "reset", "group pause", "owner" })
        {
            Begin();
            var gate = new TaskCompletionSource<Plan>(TaskCreationOptions.RunContinuationsAsynchronously);
            var policy = new Policy { Decide = (_, _) => new(gate.Task) };
            group = Create(policy: policy);
            var actor = new Member(1);
            var other = new Member(2);
            var h = Bind(group, actor);
            Bind(group, other);
            h.StartEpisode();
            Until(() => Volatile.Read(ref policy.Calls) == 1);
            var token = policy.Token;
            var old = policy.Last!;
            switch (kind)
            {
                case "join": Bind(group, new Member(3)); break;
                case "remove": h.Dispose(); break;
                case "pause": h.Pause(); break;
                case "episode": h.ResetEpisode(); break;
                case "reset": group.Reset(); break;
                case "group pause": group.Pause(); break;
                case "owner": AgentRuntime.UnbindOwner("group"); break;
            }
            group.Pause();
            gate.SetResult(Policy.Map(old));
            Until(() => Runtime.Metrics.Running == 0);
            Check(token.IsCancellationRequested && actor.Applies == 0 && other.Applies == 0 &&
                group.Metrics.Cancelled == 1, $"reject delayed inference after {kind}");
        }
        Begin();
        var pawn = new Pawn(42);
        var query = new MemberQuery();
        group = Create();
        var original = new Member(6);
        var previous = Bind(group, original, pawn, query);
        Runtime.Tick(.001f);
        Runtime.ValidTarget = target => !ReferenceEquals(target, pawn);
        Runtime.Tick(.001f);
        var replacement = new Member(7);
        var current = Bind(group, replacement, new Pawn(42));
        query.Gate.SetResult(new(ObservationStatus.Ready, 6));
        Until(() => replacement.Steps == 1);
        Check(query.Token.IsCancellationRequested && previous.Id != current.Id && original.Applies == 0 &&
            replacement.Applies == 1 && !replacement.Wrong, "same numeric ID, new reference and binding after removal");

        foreach (var reason in new[] { AgentStopReason.AuthorityLost, AgentStopReason.RoundEnded,
            AgentStopReason.ContentReloaded, AgentStopReason.Unloaded })
        {
            Begin();
            query = new MemberQuery();
            group = Create();
            a = new Member(1);
            var handle = Bind(group, a, query: query);
            Runtime.Tick(.01f);
            if (reason == AgentStopReason.AuthorityLost)
            {
                Runtime.Authority = () => false;
                Runtime.Tick(.01f);
            }
            else Runtime.End(reason);
            Begin();
            query.Gate.SetResult(new(ObservationStatus.Ready, 1));
            Runtime.Tick(.01f);
            Check(handle.StopReason == reason && group.StopReason == reason && query.Token.IsCancellationRequested &&
                a.Applies == 0 && Runtime.Metrics.Agents == 0 && AgentRuntime.ListGroups().Count == 0, $"no stale round after {reason}");
        }
    }

    private sealed record Pawn(int Id);

    private static void Contention()
    {
        Begin(new() { QueueCapacity = 1, MaxConcurrency = 1, MaxBatchSize = 2 });
        var blocker = new Policy();
        var gate = new TaskCompletionSource<Plan>(TaskCreationOptions.RunContinuationsAsynchronously);
        blocker.Decide = (_, _) => new(gate.Task);
        var first = Create(policy: blocker, options: new() { ActionLifetime = TimeSpan.FromSeconds(10) });
        Bind(first, new Member(1));
        Until(() => Volatile.Read(ref blocker.Calls) == 1);
        var a = Create();
        var b = Create();
        Bind(a, new Member(2));
        Bind(b, new Member(3));
        Runtime.Tick(.01f);
        Check(Runtime.Metrics is { Running: 1, Waiting: 1 } && a.Metrics.QueueFull + b.Metrics.QueueFull == 1 &&
            a.Metrics.Enqueued + b.Metrics.Enqueued == 1, "full queue drops an entire group");
        Runtime.Tick(.31f);
        Check(a.Metrics.Expired + b.Metrics.Expired == 1 && a.Metrics.Committed + b.Metrics.Committed == 0,
            "queue wait consumes simulation lifetime");
        first.Dispose();
        gate.SetResult(Policy.Map(blocker.Last!));
        Until(() => a.Metrics.Committed + b.Metrics.Committed > 0);

        Begin(new() { QueueCapacity = 8, MaxConcurrency = 2 });
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = new Policy { Decide = (_, _) => new(gate.Task) };
        var timed = Create(policy: shared, options: new() { InferenceTimeout = TimeSpan.FromMilliseconds(50) });
        var member = new Member(3);
        Bind(timed, member);
        Until(() => Volatile.Read(ref shared.Calls) == 1);
        var original = shared.Last!;
        var token = shared.Token;
        var other = Create(policy: shared);
        Bind(other, new Member(1));
        var ordinary = new Member(4);
        Solo(ordinary, ordinary, shared);
        var available = new Member(5);
        Solo(available, available);
        Until(() => timed.Metrics.Timeouts == 1 && available.Applies > 0 && token.IsCancellationRequested);
        Check(shared.Calls == 1 && shared.Individuals == 0 && !shared.Reentered &&
            Runtime.Metrics is { Running: 1, Waiting: 2 } && timed.Metrics.LastReason == "Inference timeout",
            "ignoring timeout retains slot and shared policy lock, unrelated agent progresses");
        timed.Dispose();
        shared.Decide = null;
        gate.SetResult(Policy.Map(original));
        Until(() => ordinary.Applies == 1 && other.Metrics.Committed == 1);
        Check(!shared.Reentered && shared.Calls == 2 && shared.Individuals == 1 && member.Applies == 0,
            "group and standalone share one lock until actual exit");
    }

    private static void FailureIsolation()
    {
        Begin();
        var guarded = new Member(2) { ActionValid = false };
        var companion = new Member(1);
        var guardMaster = new Master();
        var guardedGroup = Create(guardMaster);
        Bind(guardedGroup, companion);
        Bind(guardedGroup, guarded);
        Until(() => guardedGroup.Metrics.Rejected > 0);
        Check(companion.Applies == 0 && guarded.Applies == 0 && guardMaster.Commits == 0 &&
            guardedGroup.Metrics.Failures == 0, "member veto before publication prevents any writes");
        guarded.ActionValid = true;
        Runtime.Tick(.11f);
        Until(() => guarded.Steps == 1);
        guarded.ActionValid = false;
        Runtime.Tick(.01f);
        Check(guardMaster.Lease == null && companion.Steps == 1 && guarded.Steps == 1 &&
            guardedGroup.Members.Count == 2, "action lost during execution releases reservations before first step");

        Begin();
        var master = new Master { ThrowOnCommit = true, ThrowOnCleanup = true };
        var group = Create(master);
        var a = new Member(3);
        Bind(group, a);
        Until(() => group.State == AgentState.Stopped);
        Check(group.StopReason == AgentStopReason.Faulted && a.Applies == 0 && a.Detaches == 1 &&
            master.Lease == null && master.Detached == 1 && group.Metrics.Committed == 0, "master failure including cleanup exception");
        Solo(a, a).Dispose();

        Begin();
        master = new Master();
        group = Create(master);
        master.DuringValidation = () => group.Pause();
        Bind(group, a);
        Until(() => group.State == AgentState.Paused);
        Check(master.Commits == 0 && a.Applies == 0, "reentrant pause during validation prevents publication");
        Begin();
        group = Create();
        var bad = new Member(1) { ThrowOnObserve = true };
        var good = new Member(2);
        var broken = Bind(group, bad);
        Bind(group, good);
        for (int i = 0; i < 3; i++) Runtime.Tick(.11f);
        Check(broken.StopReason == AgentStopReason.Faulted && good.Applies == 0, "missing required capture isolates faulty member");
        Until(() => good.Applies == 1);
        bad = new Member(3) { ThrowOnApply = true };
        Bind(group, bad);
        Until(() => bad.Clears == 1);
        Check(group.Context.ActivePlanId == null && good.Clears >= 2 && bad.Applies == 0,
            "post-publication delivery failure revokes inputs and replans");
        bad.ThrowOnApply = false;
        bad.ThrowOnStep = true;
        Until(() => bad.Detaches == 1);
        Check(group.Members.Count == 1 && good.Detaches == 0 && group.State == AgentState.Running, "step failure isolates member");
        Begin();
        group = Create(policy: new Policy { Decide = (_, _) => throw new InvalidOperationException("inference") },
            options: new() { FailureThreshold = 2 });
        Bind(group, new Member(3));
        Until(() => group.Metrics.Failures == 1);
        Runtime.Tick(.11f);
        Until(() => group.StopReason != null);
        Check(group.Metrics.Failures == 2 && group.StopReason == AgentStopReason.Faulted &&
            Runtime.Metrics.Agents == 0, "repeated inference failures stop group");
    }
}
