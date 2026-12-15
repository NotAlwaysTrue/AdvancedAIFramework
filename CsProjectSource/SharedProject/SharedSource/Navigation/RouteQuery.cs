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

    internal RouteQuery(INavigationService service, RouteKey key, NavigationRequest request)
    {
        this.service = service;
        this.key = key;
        round = service.RoundId;
        frame = service.Frame;
        _ = Submit(request, cancel.Token);
    }

    private async Task Submit(NavigationRequest request, CancellationToken token)
    {
        NavigationResult value;
        try { value = await service.FindPathAsync(request, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { value = new(NavigationStatus.Cancelled, round, frame, 0); }
        catch (Exception ex) { value = new(NavigationStatus.InternalError, round, frame, 0) { Reason = ex.Message }; }
        Volatile.Write(ref result, value);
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
        if (value.RoundId != round) return new(NavigationStatus.RoundEnded, round, frame, 0);
        if (value.Status == NavigationStatus.Success && (value.SubmitFrame != frame ||
            value.SnapshotFrame < frame || value.SnapshotFrame > service.Frame ||
            frame <= 0 || value.Nodes.IsDefaultOrEmpty))
            return new(NavigationStatus.Cancelled, round, frame, 0) { Reason = "Invalid route snapshot" };
        return value;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        cancel.Cancel();
        cancel.Dispose();
    }
}

internal struct RouteWait
{
    private float elapsed, delay;
    private int failures;
    internal bool Expired => elapsed >= 2;
    internal bool Advance(float dt)
    {
        elapsed += dt;
        delay -= dt;
        return delay <= 0;
    }
    internal void BackOff() => delay = failures++ switch { 0 => .1f, 1 => .2f, 2 => .4f, _ => .5f };
}
