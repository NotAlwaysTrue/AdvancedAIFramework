using System.Diagnostics;

namespace AdvancedAIFramework.Navigation;

// Only value requests and results cross this boundary. The engine is supplied by the simulation pump.
internal sealed class VanillaNavigationService(long round) : INavigationService
{
    public string Provider => "WayPoint";
    public NavigationCapabilities Capabilities => NavigationCapabilities.Exclusions | NavigationCapabilities.SegmentConstraints;
    private const int Capacity = 256;
    private readonly object gate = new();
    private readonly Queue<Batch> pending = new();
    private int count;
    private bool suspended;
    private long frame;
    public long RoundId => round;
    public long Frame => Interlocked.Read(ref frame);

    private sealed class Batch(NavigationRequest[] requests, long round, long submitted)
    {
        internal readonly NavigationRequest[] Requests = requests;
        internal readonly NavigationResult[] Results = new NavigationResult[requests.Length];
        internal readonly long Submitted = submitted;
        internal readonly TaskCompletionSource<NavigationResult[]> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenRegistration Registration;
        internal int Next;

        internal void Finish(NavigationStatus status)
        {
            Registration.Unregister();
            if (status == NavigationStatus.Success) Completion.TrySetResult(Results);
            else
            {
                var failed = new NavigationResult[Requests.Length];
                Array.Fill(failed, new NavigationResult(status, round, Submitted, 0));
                Completion.TrySetResult(failed);
            }
        }
    }

    internal void Suspend(bool value)
    {
        lock (gate)
        {
            suspended = value;
            if (!value) return;
            while (pending.TryDequeue(out var batch)) batch.Finish(NavigationStatus.RoundEnded);
            count = 0;
        }
    }

    private Task<NavigationResult[]> Submit(NavigationRequest[] values, CancellationToken token)
    {
        lock (gate)
        {
            var batch = new Batch(values, round, Frame);
            if (token.IsCancellationRequested) batch.Finish(NavigationStatus.Cancelled);
            else if (suspended) batch.Finish(NavigationStatus.RoundEnded);
            else if (batch.Submitted == 0) batch.Finish(NavigationStatus.NotReady);
            else if (values.Length > Capacity - count) batch.Finish(NavigationStatus.QueueFull);
            else
            {
                batch.Registration = token.UnsafeRegister(static state =>
                    ((Batch)state!).Finish(NavigationStatus.Cancelled), batch);
                pending.Enqueue(batch);
                count += values.Length;
            }
            return batch.Completion.Task;
        }
    }

    public async Task<NavigationResult> FindPathAsync(NavigationRequest request, CancellationToken token) =>
        (await Submit([request], token).ConfigureAwait(false))[0];

    public async Task<NavigationCost[]> CostsAsync(IReadOnlyList<NavigationRequest> requests, CancellationToken token)
    {
        if (requests.Count == 0) return [];
        var results = await Submit(requests.ToArray(), token).ConfigureAwait(false);
        return Array.ConvertAll(results, r => new NavigationCost(r.Status, r.RoundId, r.SubmitFrame, r.SnapshotFrame, r.Cost, r.Point));
    }

    internal void Tick(Func<NavigationRequest, long, long, NavigationResult> search)
    {
        long now = Interlocked.Increment(ref frame);
        long start = Stopwatch.GetTimestamp();
        for (int n = 0; n < 8; n++)
        {
            Batch batch;
            lock (gate)
            {
                if (suspended || pending.Count == 0) break;
                batch = pending.Peek();
                if (batch.Completion.Task.IsCompleted)
                {
                    pending.Dequeue();
                    batch.Registration.Unregister();
                    count -= batch.Requests.Length;
                    continue;
                }
            }
            NavigationResult result;
            try { result = search(batch.Requests[batch.Next], batch.Submitted, now); }
            catch (Exception ex)
            {
                result = new(NavigationStatus.InternalError, round, batch.Submitted, now) { Reason = ex.Message };
            }
            lock (gate)
            {
                if (!pending.TryPeek(out var current) || current != batch) break;
                batch.Results[batch.Next++] = result;
                if (batch.Next == batch.Requests.Length)
                {
                    pending.Dequeue();
                    count -= batch.Requests.Length;
                    batch.Finish(NavigationStatus.Success);
                }
            }
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2) break;
        }
    }
}
