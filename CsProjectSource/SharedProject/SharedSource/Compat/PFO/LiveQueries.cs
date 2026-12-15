using AdvancedAIFramework.Navigation;
using Microsoft.Xna.Framework;
using System.Collections;
using System.Reflection;

namespace AdvancedAIFramework.Compat.Pfo;

internal readonly record struct MeshEdge(long ToFaceId, bool Traversable, ushort? PassageId, ushort? InteractionPassage);
internal sealed record MeshFace(long FaceId, Vector2 A, Vector2 B, Vector2 C, RouteTag Tags,
    ushort? SubmarineId, ushort? HullId, bool Traversable, IReadOnlyList<MeshEdge> Edges);
internal sealed record QueryResponse(NavigationStatus Status, long RoundId, long SubmitFrame, long SnapshotFrame)
{
    public bool Success => Status == NavigationStatus.Success;
    public float Cost { get; init; } = float.PositiveInfinity;
    public Vector2? Point { get; init; }
    public IReadOnlyList<RouteNode> Path { get; init; } = [];
    public IReadOnlyList<MeshFace> Faces { get; init; } = [];
    public bool Truncated { get; init; }
}

// Bind only the public value API of the enabled plugin. No PFO type or assembly reference
// crosses this boundary. The round owns all references into the other plugin's load context.
internal sealed class LiveQueries : IQueries
{
    private readonly object humanoid, cost, path, mesh;
    private readonly ConstructorInfo profile, request;
    private readonly MethodInfo batch;
    private readonly Func<long> round, frame;
    private readonly IDisposable session;
    public long Round => round();
    public long Frame => frame();
    public void Dispose() => session.Dispose();

    public LiveQueries(Assembly assembly)
    {
        Type Api(string name) => assembly.GetType("PathFindingOverhaul." + name, throwOnError: true)!;
        void CheckEnum<T>(string name) where T : struct, Enum
        {
            foreach (var value in Enum.GetValues(Api(name)))
            {
                if (!Enum.TryParse<T>(value.ToString(), out var mapped) || Convert.ToInt32(mapped) != Convert.ToInt32(value))
                    throw new NotSupportedException($"{name}.{value}");
            }
        }
        CheckEnum<RouteTag>("NavTag");
        CheckEnum<RouteAction>("NavAction");
        CheckEnum<RouteOperation>("NavOperation");
        CheckEnum<NavigationStatus>("NavQueryStatus");

        var api = Api("NavMeshQuery");
        var type = Api("NavQueryType");
        var kind = Api("NavQueryKind");
        var caps = Api("NavQueryProfile");
        var query = Api("NavQueryRequest");
        humanoid = Enum.Parse(type, "Humanoid");
        cost = Enum.Parse(kind, "GetPathCost");
        path = Enum.Parse(kind, "FindPath");
        mesh = Enum.Parse(kind, "QueryLocalMesh");
        profile = caps.GetConstructor([type]) ?? throw new MissingMethodException(caps.Name);
        request = query.GetConstructor([kind, caps, typeof(Vector2), typeof(Vector2), typeof(float), typeof(int)])
            ?? throw new MissingMethodException(query.Name);
        round = api.GetProperty("CurrentRoundId")!.GetMethod!.CreateDelegate<Func<long>>();
        frame = api.GetProperty("CurrentFrame")!.GetMethod!.CreateDelegate<Func<long>>();
        batch = api.GetMethod("QueryBatchAsync", [typeof(IReadOnlyList<>).MakeGenericType(query),
            Api("NavQueryOptions"), typeof(CancellationToken)]) ?? throw new MissingMethodException("QueryBatchAsync");
        if (batch.ReturnType != typeof(Task<>).MakeGenericType(Api("NavQueryResult").MakeArrayType()))
            throw new NotSupportedException(batch.ReturnType.Name);
        Profile(default);
        session = (IDisposable)api.GetMethod("OpenSession", [Api("NavQuerySettings")])!.Invoke(null, [null])!;
    }

    internal object Profile(NavigationProfile p)
    {
        var value = profile.Invoke([humanoid]);
        void Set(string key, object data) => value.GetType().GetProperty(key)!.SetValue(value, data);
        bool interact = p.CanInteract && p.InteractionRange > 0 && float.IsFinite(p.InteractionRange);
        Set("Width", p.GroundedSize.X);
        Set("Height", p.GroundedSize.Y);
        Set("GroundedSize", p.GroundedSize);
        Set("SwimSize", p.SwimSize);
        Set("CrouchSize", p.CrouchSize);
        Set("GroundCenterHeight", p.GroundCenterHeight);
        Set("CrouchCenterHeight", p.CrouchCenterHeight);
        Set("CanWalk", p.CanWalk);
        Set("CanSwim", p.CanSwim);
        Set("CanCrouch", p.CanWalk && p.CanCrouch);
        Set("CanInteract", interact);
        Set("CanOpenDoors", interact);
        Set("CanUseButtons", interact);
        Set("CanUseControllers", interact);
        Set("CanClimb", interact && p.CanClimb);
        Set("InteractionRange", interact ? p.InteractionRange : 0);
        Set("Species", p.Species);
        return value;
    }

    public Task<QueryResponse[]> Costs(NavigationRequest[] requests, CancellationToken token) =>
        Submit(cost, requests, token);

    public async Task<QueryResponse> Path(NavigationProfile profile, Vector2 start, Vector2 end, CancellationToken token) =>
        (await Submit(path, [new(profile, start, end)], token).ConfigureAwait(false))[0];

    public async Task<QueryResponse> Mesh(NavigationProfile profile, Vector2 center, float radius, CancellationToken token) =>
        (await Submit(mesh, [new(profile, center, default)], token, radius, 4096).ConfigureAwait(false))[0];

    private async Task<QueryResponse[]> Submit(object kind, NavigationRequest[] requests, CancellationToken token,
        float radius = 256, int limit = 512)
    {
        var values = Array.CreateInstance(request.DeclaringType!, requests.Length);
        for (int i = 0; i < requests.Length; i++)
        {
            var r = requests[i];
            values.SetValue(request.Invoke([kind, Profile(r.Profile), r.Start, r.End, radius, limit]), i);
        }
        var task = (Task)batch.Invoke(null, [values, null, token])!;
        await task.ConfigureAwait(false);
        return Items(task, "Result").Select(Read).ToArray();
    }

    private static T Get<T>(object value, string key) => (T)value.GetType().GetProperty(key)!.GetValue(value)!;
    private static IEnumerable<object> Items(object value, string key) => Get<IEnumerable>(value, key).Cast<object>();
    private static int Code(object value, string key) => Convert.ToInt32(Get<object>(value, key));

    internal static QueryResponse Read(object value) => new((NavigationStatus)Code(value, "Status"),
        Get<long>(value, "RoundId"), Get<long>(value, "SubmitFrame"), Get<long>(value, "SnapshotFrame"))
    {
        Cost = Get<float>(value, "Cost"), Point = Get<Vector2?>(value, "Point"),
        Path = Items(value, "Path").Select(Node).ToArray(),
        Faces = Items(value, "Faces").Select(Face).ToArray(),
        Truncated = Get<bool>(value, "Truncated")
    };

    private static RouteNode Node(object n) => new(Get<Vector2>(n, "Position"), Get<long>(n, "FaceId"),
        (RouteTag)Code(n, "Tags"), (RouteAction)Code(n, "Action"), Get<ushort?>(n, "SubmarineId"), Get<ushort?>(n, "HullId"),
        Get<object?>(n, "Interaction") is { } op ? new((RouteOperation)Code(op, "Method"), Get<Vector2>(op, "Position"),
            Get<ushort>(op, "ObjectId"), Get<ushort>(op, "PassageId")) : null, Get<float>(n, "Cost"));

    private static MeshFace Face(object f) => new(Get<long>(f, "FaceId"), Get<Vector2>(f, "A"), Get<Vector2>(f, "B"),
        Get<Vector2>(f, "C"), (RouteTag)Code(f, "Tags"), Get<ushort?>(f, "SubmarineId"), Get<ushort?>(f, "HullId"),
        Get<bool>(f, "Traversable"), Items(f, "Edges").Select(e => new MeshEdge(Get<long>(e, "ToFaceId"),
            Get<bool>(e, "Traversable"), Get<ushort?>(e, "PassageId"),
            Get<object?>(e, "Interaction") is { } op ? Get<ushort>(op, "PassageId") : null)).ToArray());
}
