using AdvancedAIFramework.Navigation;
using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.Xna.Framework;


namespace AdvancedAIFramework.Compat.Pfo;

internal interface IQueries : IDisposable
{
    long Round { get; }
    long Frame { get; }
    Task<QueryResponse[]> Costs(NavigationRequest[] requests, CancellationToken token);
    Task<QueryResponse> Path(NavigationProfile profile, Vector2 start, Vector2 end, CancellationToken token);
    Task<QueryResponse> Mesh(NavigationProfile profile, Vector2 center, float radius, CancellationToken token);
}

internal sealed class QueryService(IQueries queries, Action<string> log) : INavigationService, IDisposable
{
    private readonly long opened = queries.Frame;
    private int disposed, costs, paths, meshes;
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
            $"costs={costs} paths={paths} meshes={meshes}");
    }

    private NavigationStatus Ready(long frame, CancellationToken token)
    {
        if (token.IsCancellationRequested) return NavigationStatus.Cancelled;
        if (!Active) return NavigationStatus.RoundEnded;
        // Even if opened halfway through a frame, one entire subsequent update must have completed.
        return frame >= opened + 2 ? NavigationStatus.Success : NavigationStatus.NotReady;
    }

    private NavigationStatus Validate(QueryResponse result, long before, long after, CancellationToken token)
    {
        var status = Ready(before, token);
        if (status != NavigationStatus.Success) return status;
        if (result.RoundId != round) return NavigationStatus.RoundEnded;
        if (!result.Success && result.SnapshotFrame == 0) return result.Status;
        // A worker can submit across a frame boundary. Capture both sides of the call, never the completion frame.
        if (result.SubmitFrame < before || result.SubmitFrame > after || result.SnapshotFrame != result.SubmitFrame)
            return NavigationStatus.Cancelled;
        return result.Status;
    }

    private static bool ValidCost(QueryResponse result) =>
        result.Cost >= 0 && float.IsFinite(result.Cost) && result.Point is { } p && float.IsFinite(p.LengthSquared());

    public async Task<NavigationCost[]> CostsAsync(IReadOnlyList<NavigationRequest> requests, CancellationToken token)
    {
        if (requests.Count == 0) return [];
        var batch = requests.ToArray();
        var output = new NavigationCost[batch.Length];
        long before = Frame;
        var status = Ready(before, token);
        if (status != NavigationStatus.Success)
        {
            Array.Fill(output, new NavigationCost(status, round, 0, 0));
            return output;
        }
        Interlocked.Add(ref costs, batch.Length);
        var pending = queries.Costs(batch, token);
        long after = Frame;
        var results = await pending.ConfigureAwait(false);
        if (results.Length != batch.Length)
        {
            Array.Fill(output, new NavigationCost(NavigationStatus.InternalError, round, 0, 0));
            return output;
        }
        for (int i = 0; i < results.Length; i++)
        {
            var r = results[i];
            status = Validate(r, before, after, token);
            if (status == NavigationStatus.Success && !ValidCost(r)) status = NavigationStatus.InternalError;
            output[i] = status == NavigationStatus.Success
                ? new(NavigationStatus.Success, round, r.SubmitFrame, r.SnapshotFrame, r.Cost, r.Point)
                : new(status, round, r.SubmitFrame, r.SnapshotFrame);
        }
        return output;
    }

    private async Task<QueryResponse> Query(NavigationProfile profile, Vector2 start, Vector2 end, CancellationToken token,
        float meshRadius = 0)
    {
        long before = Frame;
        var ready = Ready(before, token);
        if (ready != NavigationStatus.Success) return new(ready, round, 0, 0);
        Task<QueryResponse> pending;
        if (meshRadius > 0)
        {
            Interlocked.Increment(ref meshes);
            pending = queries.Mesh(profile, start, meshRadius, token);
        }
        else
        {
            Interlocked.Increment(ref paths);
            pending = queries.Path(profile, start, end, token);
        }
        long after = Frame;
        var result = await pending.ConfigureAwait(false);
        var status = Validate(result, before, after, token);
        if (status == NavigationStatus.Success && meshRadius == 0 && (!ValidCost(result) || result.Path.Count == 0))
            status = NavigationStatus.InternalError;
        return status == NavigationStatus.Success ? result : new(status, round, result.SubmitFrame, result.SnapshotFrame);
    }

    private static NavigationResult Map(QueryResponse r) =>
        new(r.Status, r.RoundId, r.SubmitFrame, r.SnapshotFrame, r.Cost, r.Point)
        {
            Nodes = r.Path.ToImmutableArray()
        };

    public async Task<NavigationResult> FindPathAsync(NavigationRequest request, CancellationToken token)
    {
        var profile = request.Profile;
        var start = request.Start;
        var end = request.End;
        if (request.DeniedPassage.HasValue && Frame <= request.DeniedFrame && Active && !token.IsCancellationRequested)
            return new(NavigationStatus.NotReady, round, 0, 0);
        var direct = await Query(profile, start, end, token).ConfigureAwait(false);
        if (!direct.Success || request.DeniedPassage is not ushort denied) return Map(direct);

        float radius = Math.Clamp(Vector2.Distance(start, end) + 512, 1200, 3072);
        var mesh = await Query(profile, start, end, token, radius).ConfigureAwait(false);
        if (!mesh.Success) return Map(mesh);
        var detour = new Detour(mesh.Faces, denied);
        if (detour.Allows(direct.Path)) return Map(direct);
        int attempts = 0;
        foreach (var via in detour.Candidates(direct.Path[0].FaceId, start, end))
        {
            attempts++;
            var first = await Query(profile, start, via, token).ConfigureAwait(false);
            if (first.Status is NavigationStatus.Unreachable or NavigationStatus.NoProjection) continue;
            if (!first.Success) return Map(first);
            if (!detour.Allows(first.Path)) continue;
            var second = await Query(profile, first.Path[^1].Position, end, token).ConfigureAwait(false);
            if (second.Status is NavigationStatus.Unreachable or NavigationStatus.NoProjection) continue;
            if (!second.Success) return Map(second);
            if (!detour.Allows(second.Path) || !Detour.Connected(first.Path[^1], second.Path[0])) continue;
            return Map(direct with
            {
                Cost = first.Cost + second.Cost, Point = second.Point,
                Path = first.Path.Concat(second.Path.Select(n => n with { Cost = first.Cost + n.Cost })).ToArray()
            });
        }
        return new(NavigationStatus.Denied, round, direct.SubmitFrame, direct.SnapshotFrame)
        {
            Reason = $"Passage {denied}: no verified detour after {attempts} candidates (truncated={mesh.Truncated})"
        };
    }
}
