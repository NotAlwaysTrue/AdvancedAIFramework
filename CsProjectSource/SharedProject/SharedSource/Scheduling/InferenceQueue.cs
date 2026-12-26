using System.Diagnostics;
using AdvancedAIFramework.API;

namespace AdvancedAIFramework.Scheduling;

// The simulation owns the queue. Workers see snapshots, the policy and cancellation only.
internal abstract class Request(object policy, long sequence, double expires, TimeSpan timeout)
{
    internal readonly object Policy = policy;
    // Individual and team adapters can share one stateful strategy.
    internal readonly object PolicyIdentity = (policy as Perception.IRestricted)?.PolicyIdentity ?? policy;
    internal long Sequence { get; private set; } = sequence;
    internal double Expires { get; private set; } = expires;
    internal readonly TimeSpan Timeout = timeout;
    internal long Created { get; private set; } = Stopwatch.GetTimestamp();

    internal void Restart(long next, double deadline)
    {
        Debug.Assert(Work == null && !Cancelled);
        Sequence = next;
        Expires = deadline;
        Created = Stopwatch.GetTimestamp();
    }
    internal bool Cancelled;
    internal Work? Work;
    internal abstract bool Batchable { get; }
    internal abstract Task Infer(Request[] group, CancellationToken token);

    internal void Cancel()
    {
        Volatile.Write(ref Cancelled, true);
        Work?.CancelIfEmpty();
    }
}

// A frozen roster always occupies exactly one queue position and one policy invocation.
internal sealed class GroupRequest<G, T, A>(IGroupPolicy<G, T, A> policy, GroupFrame frame, TimeSpan timeout)
    : Request(policy, frame.GroupDecisionId, frame.ExpiresAt, timeout)
{
    internal long Enqueued;
    internal bool MissedPeriod;
    internal GroupSnapshot<G, T> Snapshot = null!;
    internal GroupPlan<A>? Plan;
    internal override bool Batchable => false;

    internal override async Task Infer(Request[] group, CancellationToken token)
    {
        if (Volatile.Read(ref Cancelled)) return;
        token.ThrowIfCancellationRequested();
        Plan = await ((IGroupPolicy<G, T, A>)Policy).DecideGroupAsync(Snapshot, token).ConfigureAwait(false);
    }
}

// Only framework adapters can consume queue slots. External strategies get
// immutable observations and must never see a request or its cancellation state.
internal interface IQueuedBatch<T,A>
{
    ValueTask InferAsync(Request<T,A>[] live, CancellationToken token);
}

internal sealed class Request<T,A>(IPolicy<T,A> policy, long sequence, double expires, TimeSpan timeout)
    : Request(policy, sequence, expires, timeout)
{
    internal T Observation = default!;
    internal A Action = default!;
    internal override bool Batchable => Policy is IBatchPolicy<T,A>;

    internal override async Task Infer(Request[] group, CancellationToken token)
    {
        // A member may have been unbound between dispatch and worker startup.
        var live = group.Cast<Request<T,A>>().Where(r => !Volatile.Read(ref r.Cancelled)).ToArray();
        if (live.Length == 0) return;
        token.ThrowIfCancellationRequested();
        if (Policy is IQueuedBatch<T,A> adapter)
            await adapter.InferAsync(live, token).ConfigureAwait(false);
        else if (Policy is IBatchPolicy<T,A> batch)
        {
            var results = await batch.DecideBatchAsync(live.Select(r => r.Observation).ToArray(), token)
                .ConfigureAwait(false);
            if (results.Count != live.Length) throw new InvalidOperationException("Batch result count mismatch.");
            for (int i = 0; i < live.Length; i++) live[i].Action = results[i];
        }
        else Action = await ((IPolicy<T,A>)Policy).DecideAsync(Observation, token).ConfigureAwait(false);
    }
}

// Keep a slot and the policy lock until the underlying operation really exits, even after timeout.
internal sealed class Work
{
    private readonly CancellationTokenSource source = new();
    private readonly long started = Stopwatch.GetTimestamp();
    internal long Started => started;
    private readonly TimeSpan timeout;
    private readonly Request[]? group;
    private long finished;
    private int cancelled;
    internal Task Completion { get; }
    internal Exception? Error { get; private set; }
    internal TimeSpan Duration
    {
        get
        {
            long end = Volatile.Read(ref finished);
            return Stopwatch.GetElapsedTime(started, end == 0 ? Stopwatch.GetTimestamp() : end);
        }
    }
    internal bool TimedOut => Duration >= timeout;

    internal Work(TimeSpan timeout, Func<CancellationToken, Task> operation, Request[]? group = null,
        SemaphoreSlim? permits = null, bool lowerPriority = false)
    {
        this.timeout = timeout;
        this.group = group;
        Completion = group == null ? Run(operation) :
            permits == null ? Task.Run(() => Run(operation, lowerPriority)) : RunLimited(operation, permits, lowerPriority);
        _ = Watch();
    }

    // Reserve a permit before queueing CPU work. Never execute inference inline
    // on the simulation thread, even if WaitAsync completes synchronously.
    private async Task RunLimited(Func<CancellationToken, Task> operation, SemaphoreSlim permits, bool lowerPriority)
    {
        try
        {
            await permits.WaitAsync(source.Token).ConfigureAwait(false);
            try
            {
                source.Token.ThrowIfCancellationRequested();
                await Task.Run(() => Run(operation, lowerPriority)).ConfigureAwait(false);
            }
            finally { permits.Release(); }
        }
        catch (Exception ex)
        {
            Error = ex;
            Volatile.Write(ref finished, Stopwatch.GetTimestamp());
        }
    }

    // Do not keep a pooled thread at a different priority across an await.
    // Only the synchronous entry into the policy runs in this scope.
    private Task InvokeBelowNormal(Func<CancellationToken, Task> operation)
    {
        var worker = Thread.CurrentThread;
        if (worker.Priority != ThreadPriority.Normal) return operation(source.Token);
        worker.Priority = ThreadPriority.BelowNormal;
        try { return operation(source.Token); }
        finally { worker.Priority = ThreadPriority.Normal; }
    }

    private async Task Run(Func<CancellationToken, Task> operation, bool lowerPriority = false)
    {
        try
        {
            var pending = lowerPriority && OperatingSystem.IsWindows()
                ? InvokeBelowNormal(operation) : operation(source.Token);
            await pending.ConfigureAwait(false);
        }
        catch (Exception ex) { Error = ex; }
        finally { Volatile.Write(ref finished, Stopwatch.GetTimestamp()); }
    }

    private async Task Watch()
    {
        try { await Completion.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { Cancel(); }
        // The cancellation path owns disposal once it starts signalling callbacks.
        if (Interlocked.CompareExchange(ref cancelled, 1, 0) == 0) source.Dispose();
    }

    internal void CancelIfEmpty()
    {
        // After completion each agent can reuse its own request independently.
        // A late cancellation from a sibling must never inspect the next batch.
        if (Completion.IsCompleted) return;
        if (group == null || group.All(r => r.Cancelled)) Cancel();
    }

    private void Cancel()
    {
        if (Completion.IsCompleted || Interlocked.Exchange(ref cancelled, 1) != 0) return;
        _ = Signal();
        async Task Signal()
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { /* User token callbacks cannot fault the game loop. */ }
            await Completion.ConfigureAwait(false);
            source.Dispose();
        }
    }
}

internal sealed class InferenceQueue
{
    private readonly List<Request> waiting = new();
    private readonly Dictionary<object, Work> running = new(ReferenceEqualityComparer.Instance);
    private RuntimeOptions options = new();
    private SemaphoreSlim? permits;
    internal RuntimeOptions Options
    {
        get => options;
        set
        {
            // Configure is only allowed after the last admitted work has exited.
            permits = value.InferencePrefetch == 0 ? null : new(value.MaxConcurrency, value.MaxConcurrency);
            options = value;
        }
    }
    internal long Batches, Full;
    internal int Waiting => waiting.Count;
    internal int Running => running.Count;

    internal bool Offer(Request request)
    {
        if (waiting.Count >= Options.QueueCapacity)
        {
            waiting.RemoveAll(r => r.Cancelled);
            if (waiting.Count >= Options.QueueCapacity) { Full++; return false; }
        }
        waiting.Add(request);
        return true;
    }

    internal void Prune()
    {
        waiting.RemoveAll(r => r.Cancelled);
        foreach (var pair in running)
            if (pair.Value.Completion.IsCompleted) running.Remove(pair.Key);
    }

    internal void Dispatch()
    {
        Prune();
        // Each admitted identity stays exclusive until completion, including
        // cancellation and the time spent awaiting a permit.
        long limit = (long)Options.MaxConcurrency + Options.InferencePrefetch;
        while (running.Count < limit)
        {
            int next = waiting.FindIndex(r => !running.ContainsKey(r.PolicyIdentity));
            if (next < 0) break;
            var head = waiting[next];
            waiting.RemoveAt(next);
            var group = new List<Request> { head };
            if (head.Batchable)
            {
                for (int i = next; i < waiting.Count && group.Count < Options.MaxBatchSize;)
                {
                    var other = waiting[i];
                    if (ReferenceEquals(head.Policy, other.Policy) && head.GetType() == other.GetType()
                        && head.Timeout == other.Timeout)
                    {
                        group.Add(other);
                        waiting.RemoveAt(i);
                    }
                    else i++;
                }
                Batches++;
            }
            var batch = group.ToArray();
            var work = new Work(head.Timeout, token => head.Infer(batch, token), batch, permits, Options.LowerInferencePriority);
            running.Add(head.PolicyIdentity, work);
            foreach (var member in group) member.Work = work;
        }
    }
}
