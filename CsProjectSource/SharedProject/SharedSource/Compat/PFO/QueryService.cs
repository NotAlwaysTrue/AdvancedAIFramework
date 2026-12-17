using AdvancedAIFramework.Navigation;
using System.Diagnostics;

namespace AdvancedAIFramework.Compat.Pfo;

internal sealed class QueryService(LiveQueries queries, Action<string> log) : INavigationService, IDisposable
{
    private readonly long opened = queries.Frame;
    private int disposed, costs, paths;
    private IDisposable? registration;
    private readonly long round = queries.Round;
    public long RoundId => queries.Round;
    public long Frame => queries.Frame;
    internal bool Active => Volatile.Read(ref disposed) == 0 && queries.Round == round;
    internal void Register() => registration = NavigationServices.Register(this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        registration?.Dispose();
        long start = Stopwatch.GetTimestamp();
        queries.Dispose();
        log($"[AAF.Compat.PFO] round={round} disposeMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} " +
            $"costs={costs} paths={paths}");
    }

    private NavigationStatus Ready(long frame, CancellationToken token)
    {
        if (token.IsCancellationRequested) return NavigationStatus.Cancelled;
        if (!Active) return NavigationStatus.RoundEnded;
        // Even if opened halfway through a frame, one entire subsequent update must have completed.
        return frame >= opened + 2 ? NavigationStatus.Success : NavigationStatus.NotReady;
    }

    private NavigationStatus Validate(NavigationResult result, long before, long after, CancellationToken token)
    {
        var status = Ready(before, token);
        if (status != NavigationStatus.Success) return status;
        if (result.RoundId != round) return NavigationStatus.RoundEnded;
        if (result.Status != NavigationStatus.Success && result.SnapshotFrame == 0) return result.Status;
        // A worker can submit across a frame boundary. Capture both sides of the call, never the completion frame.
        if (result.SubmitFrame < before || result.SubmitFrame > after || result.SnapshotFrame != result.SubmitFrame)
            return NavigationStatus.Cancelled;
        return result.Status;
    }

    private NavigationStatus Check(NavigationRequest request, long frame, bool findPath)
    {
        if (request.DeniedPassage.HasValue)
        {
            if (frame <= request.DeniedFrame) return NavigationStatus.NotReady;
            if (!queries.CanExclude) return NavigationStatus.Denied;
        }
        if (findPath && (request.AllowedDestruction & ~NavigationDestruction.All) != 0)
            return NavigationStatus.InvalidInput;
        return NavigationStatus.Success;
    }

    private async Task<NavigationResult[]> Submit(NavigationRequest[] batch, bool findPath, CancellationToken token)
    {
        long before = Frame;
        var ready = Ready(before, token);
        // Compact only when an entry must wait or the installed API cannot enforce its exclusion.
        NavigationResult[]? output = null;
        int count = 0;
        for (int i = 0; i < batch.Length; i++)
        {
            var status = ready == NavigationStatus.Success ? Check(batch[i], before, findPath) : ready;
            if (status == NavigationStatus.Success) batch[count++] = batch[i];
            else
            {
                output ??= new NavigationResult[batch.Length];
                output[i] = new(status, round, 0, 0)
                {
                    Reason = status == NavigationStatus.Denied ? "PFO lacks passage exclusion" : null
                };
            }
        }
        if (count == 0) return output ?? [];
        if (count < batch.Length) Array.Resize(ref batch, count);
        if (findPath) Interlocked.Add(ref paths, count);
        else Interlocked.Add(ref costs, count);
        var pending = queries.Submit(batch, findPath, token);
        long after = Frame;
        var results = await pending.ConfigureAwait(false);
        output ??= results.Length == count ? results : new NavigationResult[count];
        for (int i = 0, j = 0; i < output.Length; i++)
        {
            if (output != results && output[i] != null) continue;
            if (results.Length != count)
            {
                output[i] = new(NavigationStatus.InternalError, round, 0, 0);
                continue;
            }
            var request = batch[j];
            var r = results[j++];
            var status = Validate(r, before, after, token);
            if (status == NavigationStatus.Unreachable && request.DeniedPassage.HasValue)
                status = NavigationStatus.Denied;
            if (status == NavigationStatus.Success && !Valid(r, request, findPath))
                status = NavigationStatus.InternalError;
            output[i] = status == NavigationStatus.Success ? r : new(status, round, r.SubmitFrame, r.SnapshotFrame);
        }
        return output;
    }

    private static bool Valid(NavigationResult r, NavigationRequest request, bool findPath)
    {
        if (r.Cost < 0 || !float.IsFinite(r.Cost) || r.Point is not { } p || !float.IsFinite(p.LengthSquared()))
            return false;
        if (!findPath) return !r.IsPartial;
        if (r.Nodes.IsDefaultOrEmpty) return false;
        if (r.DestructionTarget is { } target && (!request.Profile.CanInteract ||
            !target.ValidFor(request.AllowedDestruction, request.DeniedPassage) || r.Nodes[^1].Position != p))
            return false;
        for (int i = 0; i < r.Nodes.Length; i++)
        {
            var n = r.Nodes[i];
            if (n.Interaction is { } op && op.PassageId == request.DeniedPassage) return false;
            if (n.Action == RouteAction.BreakDoor && (i != r.Nodes.Length - 1 || n.Interaction != null)) return false;
        }
        return (r.Nodes[^1].Action == RouteAction.BreakDoor) ==
            (r.DestructionTarget?.Kind == NavigationDestruction.Door);
    }

    public async Task<NavigationCost[]> CostsAsync(IReadOnlyList<NavigationRequest> requests, CancellationToken token)
    {
        var results = await Submit(requests.ToArray(), false, token).ConfigureAwait(false);
        return Array.ConvertAll(results, static r =>
            new NavigationCost(r.Status, r.RoundId, r.SubmitFrame, r.SnapshotFrame, r.Cost, r.Point));
    }

    public async Task<NavigationResult> FindPathAsync(NavigationRequest request, CancellationToken token) =>
        (await Submit([request], true, token).ConfigureAwait(false))[0];
}
