using AdvancedAIFramework.Navigation;
using System.Diagnostics;

namespace AdvancedAIFramework.Compat.Pfo;

internal sealed class QueryService(LiveQueries queries, Action<string> log) : INavigationService, IDisposable,
    IRouteValidationService,IIncrementalNavigationService,IRouteRepairService,IRouteEstimationService,INavigationQueryService
{
    public string Provider => "PFO";
    public NavigationCapabilities Capabilities => NavigationCapabilities.Exclusions | NavigationCapabilities.Destruction |
        NavigationCapabilities.Validation | NavigationCapabilities.Incremental | NavigationCapabilities.Repair |
        NavigationCapabilities.Estimation | NavigationCapabilities.Queries | NavigationCapabilities.Passages |
        NavigationCapabilities.SegmentConstraints | NavigationCapabilities.DoorWait | NavigationCapabilities.DropPolicy;
    internal bool HasSnapshot => queries.Ready;
    private NavigationStatus Admission(NavigationRequest request,CancellationToken token)
    {
        long frame = Frame;
        var status = Ready(frame,token);
        return status == NavigationStatus.Success ? Check(request,frame,true) : status;
    }

    public async Task<NavigationValidation> ValidateRouteAsync(IDisposable route,int cursor,NavigationRequest r,CancellationToken token)
    {
        var status = Admission(r,token);
        if (status != NavigationStatus.Success) return new(false,cursor,cursor-1,0,status.ToString(),null,0) { Status = status };
        var result = queries.Validation(await queries.Call("ValidateRouteAsync",route,cursor,queries.Input(r),token).ConfigureAwait(false));
        if (Active && !token.IsCancellationRequested) return result;
        status = Ready(Frame,token);
        return new(false,cursor,cursor-1,0,status.ToString(),null,0) { Status = status };
    }

    public async Task<NavigationRepair> RepairRouteAsync(IDisposable route,int cursor,NavigationRequest r,NavigationBudget budget,CancellationToken token)
    {
        var status = Admission(r,token);
        if (status != NavigationStatus.Success) return new("Failed",new(status,round,Frame,0) { RequestId = r.RequestId },0);
        var result = queries.Repair(await queries.Call("RepairRouteAsync",route,cursor,queries.Input(r),queries.Options(budget),token).ConfigureAwait(false));
        if (Active && !token.IsCancellationRequested) return result;
        result.Result.Route?.Dispose();
        return new("Failed",new(Ready(Frame,token),round,Frame,0) { RequestId = r.RequestId },0);
    }

    private NavigationSearch CheckedSearch(object response,CancellationToken token)
    {
        var step = queries.Search(response);
        if (Active && !token.IsCancellationRequested) return step;
        step.Search?.Dispose();
        step.Result.Route?.Dispose();
        return new(new(Ready(Frame,token),round,Frame,0) { RequestId = step.Result.RequestId },null);
    }

    public async Task<NavigationSearch> BeginSearchAsync(NavigationRequest r,int slice,NavigationBudget budget,CancellationToken token)
    {
        var status = Admission(r,token);
        if (status != NavigationStatus.Success) return new(new(status,round,Frame,0) { RequestId = r.RequestId },null);
        return CheckedSearch(await queries.Call("BeginSearchAsync",queries.Input(r),slice,queries.Options(budget),token).ConfigureAwait(false),token);
    }

    public async Task<NavigationSearch> ContinueSearchAsync(IDisposable handle,int slice,CancellationToken token)
    {
        if (!Active) return new(new(NavigationStatus.RoundEnded,round,Frame,0) { RequestId = LiveQueries.SearchRequestId(handle) },null);
        return CheckedSearch(await queries.Call("ContinueSearchAsync",handle,slice,token).ConfigureAwait(false),token);
    }

    public async Task<NavigationEstimate[]> EstimateRoutesAsync(IReadOnlyList<NavigationRequest> requests,NavigationBudget budget,CancellationToken token)
    {
        var input = requests.ToArray();
        var output = new NavigationEstimate[input.Length];
        var indices = new List<int>(input.Length);
        NavigationEstimate Unknown(NavigationStatus status) => new(Reachability.Unknown,float.PositiveInfinity,
            float.PositiveInfinity,0,default,null,true,0,status,round,0);
        for (int i=0;i<input.Length;i++)
        {
            var status = Admission(input[i],token);
            if (status == NavigationStatus.Success) indices.Add(i);
            else output[i] = Unknown(status);
        }
        if (indices.Count == 0) return output;
        var results = (Array)await queries.Call("EstimateRoutesAsync",queries.Inputs(indices.ConvertAll(i => input[i])),
            queries.Options(budget),token).ConfigureAwait(false);
        for (int i=0;i<indices.Count;i++)
            output[indices[i]] = !Active || token.IsCancellationRequested ? Unknown(Ready(Frame,token)) :
                LiveQueries.Estimate(results.GetValue(i)!);
        return output;
    }

    public Task<NavigationResult[]> QueryBatchAsync(IReadOnlyList<NavigationRequest> requests,NavigationBudget budget,CancellationToken token)
        => Submit(requests.ToArray(),null,token,budget);

    private readonly long opened = queries.Frame;
    private int disposed, costs, paths;
    private readonly long round = queries.Round;
    public long RoundId => queries.Round;
    public long Frame => queries.Frame;
    internal bool Active => Volatile.Read(ref disposed) == 0 && queries.Active && queries.Round == round;
    internal void Register() => NavigationServices.SetDefault(this,null);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (NavigationServices.Current == this) NavigationServices.SetDefault(null,null);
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
        if (!request.ExcludedPassages.IsDefaultOrEmpty)
        {
            if (frame <= request.DeniedFrame) return NavigationStatus.NotReady;
        }
        if (findPath && (request.AllowedDestruction & ~NavigationDestruction.All) != 0)
            return NavigationStatus.InvalidInput;
        return NavigationStatus.Success;
    }

    private async Task<NavigationResult[]> Submit(NavigationRequest[] batch, bool? findPath, CancellationToken token, NavigationBudget? budget = null)
    {
        long before = Frame;
        var ready = Ready(before, token);
        // Keep the original index and ID for entries rejected before submission.
        NavigationResult[]? output = null;
        int count = 0;
        for (int i = 0; i < batch.Length; i++)
        {
            var status = ready == NavigationStatus.Success ? Check(batch[i], before, findPath ?? batch[i].Kind == NavigationQueryKind.FindPath) : ready;
            if (status == NavigationStatus.Success) batch[count++] = batch[i];
            else
            {
                output ??= new NavigationResult[batch.Length];
                output[i] = new(status, round, 0, 0)
                {
                    RequestId = batch[i].RequestId
                };
            }
        }
        if (count == 0) return output ?? [];
        if (count < batch.Length) Array.Resize(ref batch, count);
        if (findPath != false) Interlocked.Add(ref paths, count);
        else Interlocked.Add(ref costs, count);
        var pending = queries.Submit(batch, findPath, token,budget);
        long after = Frame;
        var results = await pending.ConfigureAwait(false);
        output ??= results.Length == count ? results : new NavigationResult[count];
        for (int i = 0, j = 0; i < output.Length; i++)
        {
            if (output != results && output[i] != null) continue;
            if (results.Length != count)
            {
                output[i] = new(NavigationStatus.InternalError, round, 0, 0) { RequestId = batch[j++].RequestId };
                continue;
            }
            var request = batch[j];
            var r = results[j++];
            var status = Validate(r, before, after, token);
            if (status == NavigationStatus.Unreachable && !request.ExcludedPassages.IsDefaultOrEmpty)
                status = NavigationStatus.Denied;
            if (status == NavigationStatus.Success && (findPath != null || request.Kind == NavigationQueryKind.FindPath) &&
                !Valid(r, request, findPath ?? true))
                status = NavigationStatus.InternalError;
            if (status != NavigationStatus.Success) r.Route?.Dispose();
            output[i] = status == NavigationStatus.Success ? r : new(status, round, r.SubmitFrame, r.SnapshotFrame)
                { RequestId = request.RequestId, Expansions = r.Expansions };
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
            !target.ValidFor(request.AllowedDestruction, request.ExcludedPassages) || r.Nodes[^1].Position != p))
            return false;
        for (int i = 0; i < r.Nodes.Length; i++)
        {
            var n = r.Nodes[i];
            if (n.Interaction is { } op && request.Excludes(op.PassageId)) return false;
            if (n.Interaction is { Method: RouteOperation.WaitForDoor } wait &&
                (!request.AllowDoorWait || i != r.Nodes.Length-1 || n.Action != RouteAction.Door ||
                 wait.ObjectId != wait.PassageId || n.Position != p || r.DestructionTarget != null)) return false;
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
