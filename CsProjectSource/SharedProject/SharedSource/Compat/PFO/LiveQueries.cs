using AdvancedAIFramework.Navigation;
using Microsoft.Xna.Framework;
using System.Collections;
using System.Collections.Immutable;
using System.Reflection;

namespace AdvancedAIFramework.Compat.Pfo;

// Bind only the public value API of the enabled plugin. No PFO type or assembly reference
// crosses this boundary. The round owns all references into the other plugin's load context.
internal sealed class LiveQueries : IDisposable
{
    private readonly object humanoid, cost, path;
    private readonly ConstructorInfo profile, request;
    private readonly MethodInfo batch;
    private readonly PropertyInfo? exclusion, destruction, target;
    internal bool CanExclude => exclusion != null;
    internal bool CanDestroy => destruction != null;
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
        // The original 1.1.10 assemblies have the same constructors without these properties.
        exclusion = query.GetProperty("ExcludedPassageId");
        destruction = query.GetProperty("AllowedDestruction");
        target = Api("NavQueryResult").GetProperty("DestructionTarget");
        if (exclusion != null && (!exclusion.CanWrite || exclusion.PropertyType != typeof(ushort?)))
            throw new NotSupportedException(exclusion.Name);
        if (destruction != null || target != null)
        {
            CheckEnum<NavigationDestruction>("NavDestruction");
            if (destruction?.CanWrite != true || destruction.PropertyType != Api("NavDestruction") ||
                target?.PropertyType != Api("NavDestructionTarget"))
                throw new NotSupportedException("Incomplete PFO destruction API");
        }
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

    private object Profile(NavigationProfile p)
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

    internal async Task<NavigationResult[]> Submit(NavigationRequest[] requests, bool findPath, CancellationToken token)
    {
        var values = Array.CreateInstance(request.DeclaringType!, requests.Length);
        for (int i = 0; i < requests.Length; i++)
        {
            var r = requests[i];
            var value = request.Invoke([findPath ? path : cost, Profile(r.Profile), r.Start, r.End, 256f, 512]);
            if (r.DeniedPassage is ushort id) exclusion!.SetValue(value, id);
            if (findPath && r.AllowedDestruction != NavigationDestruction.None && destruction != null)
                destruction.SetValue(value, Enum.ToObject(destruction.PropertyType, (byte)r.AllowedDestruction));
            values.SetValue(value, i);
        }
        var task = (Task)batch.Invoke(null, [values, null, token])!;
        await task.ConfigureAwait(false);
        var results = Get<Array>(task, "Result");
        var output = new NavigationResult[results.Length];
        for (int i = 0; i < results.Length; i++) output[i] = Read(results.GetValue(i)!, findPath);
        return output;
    }

    private static T Get<T>(object value, string key) => (T)value.GetType().GetProperty(key)!.GetValue(value)!;
    private static int Code(object value, string key) => Convert.ToInt32(Get<object>(value, key));

    private NavigationResult Read(object value, bool findPath) =>
        new((NavigationStatus)Code(value, "Status"), Get<long>(value, "RoundId"), Get<long>(value, "SubmitFrame"),
            Get<long>(value, "SnapshotFrame"), Get<float>(value, "Cost"), Get<Vector2?>(value, "Point"))
        {
            Nodes = findPath ? Get<IEnumerable>(value, "Path").Cast<object>().Select(Node).ToImmutableArray() : [],
            DestructionTarget = target?.GetValue(value) is { } t
                ? new((NavigationDestruction)Code(t, "Kind"), Get<ushort?>(t, "EntityId"),
                    Get<int?>(t, "Section"), Get<Vector2>(t, "AimPoint")) : null
        };

    private static RouteNode Node(object n) => new(Get<Vector2>(n, "Position"), Get<long>(n, "FaceId"),
        (RouteTag)Code(n, "Tags"), (RouteAction)Code(n, "Action"), Get<ushort?>(n, "SubmarineId"), Get<ushort?>(n, "HullId"),
        Get<object?>(n, "Interaction") is { } op ? new((RouteOperation)Code(op, "Method"), Get<Vector2>(op, "Position"),
            Get<ushort>(op, "ObjectId"), Get<ushort>(op, "PassageId")) : null, Get<float>(n, "Cost"));
}
