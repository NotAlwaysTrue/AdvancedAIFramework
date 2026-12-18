namespace AdvancedAIFramework.Navigation;

internal readonly record struct RouteKey(long Round, long Binding, long Episode, ushort Character, long Generation,
    string? Station, long GoalVersion, long Reservation, long Request);

// The continuation captures only the immutable submission context. The simulation thread owns all entity references.
internal sealed class RouteQuery : IDisposable
{
    private readonly CancellationTokenSource cancel = new();
    private readonly INavigationService service;
    private readonly RouteKey key;
    private readonly long round, frame;
    private readonly long version = NavigationServices.Version;
    private NavigationResult? result;
    private int disposed;
    private readonly int slice;
    private IDisposable? search;
    private readonly object sync = new();
    private bool claimed;
    internal bool Incremental => slice > 0;

    internal RouteQuery(INavigationService service, RouteKey key, NavigationRequest request,int expansions = 0,IDisposable? repair = null,int cursor = 0)
    {
        this.service = service;
        this.key = key;
        round = service.RoundId;
        frame = service.Frame;
        if (repair == null && service is IIncrementalNavigationService &&
            service.Capabilities.HasFlag(NavigationCapabilities.Incremental)) slice = Math.Max(0,expansions);
        _ = Submit(request,cancel.Token,repair,cursor);
    }

    private async Task Submit(NavigationRequest request,CancellationToken token,IDisposable? repair,int cursor)
    {
        NavigationResult value;
        IDisposable? next = null;
        try
        {
            if (!NavigationServices.Supports(service,request))
                value = new(NavigationStatus.Unsupported,round,frame,0) { Reason = "Required navigation capability unavailable" };
            else if (repair != null && service is IRouteRepairService local)
                value = (await local.RepairRouteAsync(repair,cursor,request,new(),token).ConfigureAwait(false)).Result;
            else if (Incremental && service is IIncrementalNavigationService incremental)
            {
                var step = search == null ?
                    await incremental.BeginSearchAsync(request,slice,new(),token).ConfigureAwait(false) :
                    await incremental.ContinueSearchAsync(search,slice,token).ConfigureAwait(false);
                next = step.Search;
                value = step.Result;
            }
            else value = await service.FindPathAsync(request, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { value = new(NavigationStatus.Cancelled, round, frame, 0); }
        catch (Exception ex) { value = new(NavigationStatus.InternalError, round, frame, 0) { Reason = ex.Message }; }
        lock (sync)
        {
            if (disposed != 0) { next?.Dispose(); value.Route?.Dispose(); }
            else search = next;
            Volatile.Write(ref result,value);
        }
    }

    internal bool Completed => Volatile.Read(ref result) != null;
    internal bool Replaced(INavigationService? current) =>
        current != service || version != NavigationServices.Version || service.RoundId != round;

    internal NavigationResult? Read(INavigationService? current, RouteKey expected)
    {
        if (expected != key || Volatile.Read(ref disposed) != 0)
            return new(NavigationStatus.Cancelled, round, frame, 0);
        if (Replaced(current))
            return new(NavigationStatus.RoundEnded, round, frame, 0);
        var value = Volatile.Read(ref result);
        if (value == null) return null;
        if (value.Status == NavigationStatus.InProgress && search != null && Incremental)
        {
            Volatile.Write(ref result,null);
            _ = Submit(default,cancel.Token,null,0);
            return null;
        }
        if (value.RoundId != round) return new(NavigationStatus.RoundEnded, round, frame, 0);
        if (value.Status == NavigationStatus.Success && (value.SubmitFrame != frame ||
            value.SnapshotFrame < frame || value.SnapshotFrame > service.Frame ||
            frame <= 0 || value.Nodes.IsDefaultOrEmpty))
            return new(NavigationStatus.Cancelled, round, frame, 0) { Reason = "Invalid route snapshot" };
        claimed = true;
        return value;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lock (sync)
        {
            search?.Dispose();
            if (!claimed) result?.Route?.Dispose();
        }
        cancel.Cancel();
        cancel.Dispose();
    }
}

internal struct RouteWait
{
    private float elapsed, delay;
    private int failures;
    internal static double RetryAt(double now) => now + .75;
    internal bool Expired => elapsed >= 2;
    internal bool TimedOut(bool incremental) => !incremental && Expired;
    internal bool Advance(float dt)
    {
        elapsed += dt;
        delay -= dt;
        return delay <= 0;
    }
    internal void BackOff() => delay = failures++ switch { 0 => .1f, 1 => .2f, 2 => .4f, _ => .5f };
}
