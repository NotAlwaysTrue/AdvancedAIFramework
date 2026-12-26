using System.Collections.Immutable;
using System.Diagnostics;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Scheduling;

namespace AdvancedAIFramework.Runtime;

internal sealed partial class AgentGroup<G, T, A>
{
    public void Schedule()
    {
        if (!Running || Roster.Length == 0) return;
        try
        {
            if (registry.Time + 1e-8 >= next)
            {
                next = next == 0 ? registry.Time + timing.Period : next + timing.Period;
                if (next <= registry.Time) next = registry.Time + timing.Period;
                if (pending != null)
                {
                    pending.MissedPeriod = true;
                    Metrics = Metrics with { Skipped = Metrics.Skipped + 1 };
                }
                else Capture(Roster);
            }
            // Async collections that became ready during Update join the same admission rotation.
            if (pending is { Work: null, Enqueued: 0 } ready) Enqueue(ready);
        }
        catch (Exception ex) { Failure(ex.Message, fatal: true); }
    }

    private void Capture(AgentInstance<T, A>[] frozen)
    {
        var frame = new GroupFrame(Context.RoundId, Id, ++Context.GroupDecisionId, Context.RosterVersion,
            registry.Step, registry.Time, master.ResourceVersion, registry.Time + timing.Lifetime);
        var request = new GroupRequest<G, T, A>(policy, frame, timing.InferenceTimeout);
        pending = request;
        Metrics = Metrics with
        {
            Captured = Metrics.Captured + 1, CaptureStep = frame.SimulationStep,
            RosterVersion = frame.RosterVersion, ExpectedMembers = frozen.Length, ReadyMembers = 0
        };
        var global = master.Observe();
        if (pending != request) return;
        if (global is null) { Skip("Missing global observation"); return; }
        var observations = ImmutableArray.CreateBuilder<GroupMember<T>>(frozen.Length);
        var queries = memberQueries == 0 && enricher == null ? null : new IObservationEnricher<T>?[frozen.Length];
        int budget = options.MaxQueriesPerDecision;
        for (int i = 0; i < frozen.Length; i++)
        {
            var member = frozen[i];
            if (!member.Capture(out var value))
            {
                if (pending == request) Skip($"Missing observation from member #{member.Id}");
                return;
            }
            if (pending != request) return;
            observations.Add(value);
            if (member.Enricher != null)
            {
                queries![i] = member.Enricher;
                budget--;
            }
        }
        request.Snapshot = new(frame, global, observations.MoveToImmutable())
        {
            Orders = policy is Perception.IRestricted && global is ITeamOrders orders
                ? Perception.FrozenOrders.Capture(orders) : null
        };
        var elapsed = Stopwatch.GetElapsedTime(request.Created);
        if (elapsed >= timing.ObservationTimeout)
        {
            Abort("Collection timeout during capture", timeout: true);
            return;
        }
        if (queries == null)
        {
            Metrics = Metrics with { ReadyMembers = frozen.Length };
            return;
        }

        var inputs = new GroupCollection<G, T>(request.Snapshot);
        collection = inputs;
        request.Work = new Work(timing.ObservationTimeout - elapsed, token => inputs.Collect(request, enricher, budget, queries, token));
        if (pending != request) request.Cancel();
        else Poll(request);
    }

    private void Enqueue(GroupRequest<G, T, A> request)
    {
        if (master.ResourceVersion != request.Snapshot.Frame.ResourceVersion)
        {
            Reject("Resource version changed during collection", resource: true);
            return;
        }
        if (pending != request) return;
        request.Enqueued = Stopwatch.GetTimestamp();
        Metrics = Metrics with { LastCollectionMs = Stopwatch.GetElapsedTime(request.Created, request.Enqueued).TotalMilliseconds };
        if (!registry.Queue.Offer(request))
        {
            Metrics = Metrics with { QueueFull = Metrics.QueueFull + 1 };
            Skip("Queue full");
            return;
        }
        Metrics = Metrics with { Enqueued = Metrics.Enqueued + 1 };
    }

    private void Poll(GroupRequest<G, T, A> request, float dt = 0)
    {
        var work = request.Work;
        if (collection != null) Metrics = Metrics with { ReadyMembers = collection.ReadyMembers };
        if (work is { TimedOut: true })
        {
            Abort(collection == null ? "Inference timeout" : $"Collection timeout waiting for {collection.Missing}", timeout: true);
            return;
        }
        if (request.Cancelled)
        {
            // Simulation expiry can precede the wall deadline. Do not start the next collection
            // while the previous query is still unwinding. Its result is never eligible again.
            if (work == null || work.Completion.IsCompleted) ClearPending();
            return;
        }
        if (registry.Time >= request.Expires)
        {
            Expire(collection == null ? "Decision expired" : $"Expired waiting for {collection.Missing}");
            return;
        }
        if (work == null || !work.Completion.IsCompleted) return;
        if (work.Error != null)
        {
            if (work.Error is OperationCanceledException) Skip("Operation cancelled");
            else Abort(work.Error.Message);
            return;
        }
        if (collection != null)
        {
            if (collection.Status == ObservationStatus.Ready)
            {
                request.Snapshot = collection.Snapshot;
                collection = null;
                request.Work = null;
            }
            else if (collection.Status is ObservationStatus.Skip or ObservationStatus.Cancelled)
                Skip(collection.Reason ?? $"Collection {collection.Status}");
            else Abort(collection.Reason ?? "Collection failed");
            return;
        }
        Metrics = Metrics with
        {
            LastQueueMs = Stopwatch.GetElapsedTime(request.Enqueued, work.Started).TotalMilliseconds,
            LastInferenceMs = work.Duration.TotalMilliseconds
        };
        Publish(request, dt);
    }

    private void ClearPending()
    {
        if (pending is { } request)
        {
            if (request.Enqueued == 0)
                Metrics = Metrics with { LastCollectionMs = Stopwatch.GetElapsedTime(request.Created).TotalMilliseconds };
            else if (request.Work == null)
                Metrics = Metrics with { LastQueueMs = Stopwatch.GetElapsedTime(request.Enqueued).TotalMilliseconds };
            else
                Metrics = Metrics with
                {
                    LastQueueMs = Stopwatch.GetElapsedTime(request.Enqueued, request.Work.Started).TotalMilliseconds,
                    LastInferenceMs = request.Work.Duration.TotalMilliseconds
                };
            request.Cancel();
        }
        pending = null;
        collection = null;
    }

    private void Cancel(string reason)
    {
        if (pending == null) return;
        ClearPending();
        Metrics = Metrics with { Cancelled = Metrics.Cancelled + 1, LastReason = reason };
    }

    private void Skip(string reason)
    {
        ClearPending();
        Metrics = Metrics with { Skipped = Metrics.Skipped + 1, LastReason = reason };
    }

    private void Abort(string reason, bool timeout = false)
    {
        ClearPending();
        Failure(reason, timeout);
    }

    private void Expire(string reason)
    {
        if (pending?.Work is { Completion.IsCompleted: false }) pending.Cancel();
        else ClearPending();
        Metrics = Metrics with { Expired = Metrics.Expired + 1, LastReason = reason };
    }

    private void Reject(string reason, bool resource = false)
    {
        ClearPending();
        Metrics = Metrics with
        {
            Rejected = Metrics.Rejected + 1, LastReason = reason,
            ResourceConflicts = Metrics.ResourceConflicts + (resource ? 1 : 0)
        };
        if (!resource) Failure(reason);
    }

    private void Publish(GroupRequest<G, T, A> request, float dt)
    {
        var snapshot = request.Snapshot;
        var frame = snapshot.Frame;
        var plan = request.Plan;
        if (!registry.Active || !registry.Authority()) { Stop(AgentStopReason.AuthorityLost); return; }
        if (plan == null || plan.Frame != frame || frame.RoundId != Context.RoundId || frame.GroupId != Id ||
            frame.GroupDecisionId != Context.GroupDecisionId || frame.RosterVersion != Context.RosterVersion)
        {
            Reject("Group frame mismatch");
            return;
        }
        if (!double.IsFinite(plan.ExpiresAt) || plan.ExpiresAt > frame.ExpiresAt)
        {
            Reject("Invalid plan lifetime");
            return;
        }
        if (registry.Time >= plan.ExpiresAt) { Expire("Plan expired"); return; }

        var frozen = Roster;
        if (plan.Actions.IsDefault || plan.Actions.Length != frozen.Length || snapshot.Members.Length != frozen.Length)
        {
            Reject("Member count mismatch");
            return;
        }
        var actions = new Dictionary<GroupMemberKey, GroupAction<A>>(frozen.Length);
        HashSet<string>? resources = null;
        foreach (var item in plan.Actions)
        {
            if (item.Action is null || !actions.TryAdd(item.Key, item))
            {
                Reject("Duplicate member or missing action");
                return;
            }
            if (item.ExclusiveResource is { } key &&
                (string.IsNullOrWhiteSpace(key) || !(resources ??= new(StringComparer.Ordinal)).Add(key)))
            {
                Reject($"Exclusive resource conflict ({key})", resource: true);
                return;
            }
        }
        for (int i = 0; i < frozen.Length; i++)
        {
            var member = frozen[i];
            if (member.Key != snapshot.Members[i].Key || member.Context.DecisionId != snapshot.Members[i].DecisionId || !actions.TryGetValue(member.Key, out var action))
            {
                Reject($"Wrong member key for #{member.Id}");
                return;
            }
            if (action.DependsOn.IsDefault || action.DependsOn.Any(k => !actions.ContainsKey(k)))
            {
                Reject("Unknown action dependency");
                return;
            }
            bool allowed = member.CanExecute(action);
            if (pending != request) return;
            if (!allowed)
            {
                ClearPending();
                Metrics = Metrics with { Rejected = Metrics.Rejected + 1, LastReason = $"Stale action for member #{member.Id}" };
                return;
            }
        }

        bool valid = master.ResourceVersion == frame.ResourceVersion && master.ValidatePlan(snapshot, plan)
            && master.ResourceVersion == frame.ResourceVersion;
        if (pending != request) return; // A callback may have paused or reset this group.
        if (!valid) { Reject("Resource version or master validation failed", resource: true); return; }

        bool missedRenewal = request.MissedPeriod && next + 1e-8 >= plan.ExpiresAt;
        // Budget one update each for fresh enrichment, queue admission and publication.
        // Expiry runs before publication. Avoid opening an exclusive lease only to lose
        // it during that window. A second late result must still be allowed to commit.
        double renewalWindow = 3d * dt;
        if (missedRenewal && !firstGrantDeferred && Context.ActivePlanId == null && resources != null &&
            (enricher != null || memberQueries != 0) && plan.ExpiresAt == frame.ExpiresAt &&
            timing.Lifetime >= timing.Period + renewalWindow && plan.ExpiresAt - registry.Time <= renewalWindow + 1e-8)
        {
            firstGrantDeferred = true;
            Skip("Deferred first exclusive grant for a fresh observation");
            next = 0;
            return;
        }

        firstGrantDeferred = false;
        pending = null;
        published = frozen;
        activeActions = actions;
        Context.ActivePlanId = frame.GroupDecisionId;
        expires = plan.ExpiresAt;
        foreach (var member in frozen) member.Context.ActivePlanId = frame.GroupDecisionId;
        master.OnPlanCommitted(plan);
        if (Context.ActivePlanId != frame.GroupDecisionId) return;
        // A slow decision may have occupied every renewal slot before its deadline.
        // Coalesce those misses into one normal admission and start a full period from there.
        if (missedRenewal) next = 0;
        resourceVersion = master.ResourceVersion;
        Metrics = Metrics with
        {
            Committed = Metrics.Committed + 1, ConsecutiveFailures = 0,
            LastEndToEndMs = Stopwatch.GetElapsedTime(request.Created).TotalMilliseconds,
            LastObservationAgeMs = (registry.Time - frame.SimulationTime) * 1000
        };

        // From here onward side effects may already have happened. Revoke and replan on failure.
        foreach (var member in frozen)
        {
            if (Context.ActivePlanId != frame.GroupDecisionId) break;
            if (!actions.TryGetValue(member.Key, out var assignment)) continue;
            if (member.Apply(assignment, request, plan.ExpiresAt)) continue;
            if (!RevokeAffected(member.Id,GroupInvalidation.ExecutionFailed))
                Revoke(GroupInvalidation.ExecutionFailed);
            next = 0;
            if (Context.ActivePlanId != frame.GroupDecisionId) break;
        }
    }
}
