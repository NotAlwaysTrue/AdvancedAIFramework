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
    private readonly Type actorType, bounds;
    private readonly Type api,kind,options,mode;
    private readonly Func<bool> active,ready;
    public bool Active => active();
    public bool Ready => ready();
    internal static bool Compatible(Assembly assembly) =>
        assembly.GetType("PathFindingOverhaul.NavMeshQuery")?.GetField("ApiMajor")?.GetRawConstantValue() is 3;
    private readonly ConstructorInfo profile, request;
    private readonly Dictionary<string,MethodInfo> methods = new();
    private readonly PropertyInfo segments, segmentValidation;
    private readonly PropertyInfo exclusion, destruction, target, groundedHull, doorWait;
    private readonly Func<long> round, frame;
    private readonly IDisposable session;
    public long Round => round();
    public long Frame => frame();
    public void Dispose() => session.Dispose();

    public LiveQueries(Assembly assembly)
    {
        if (!Compatible(assembly)) throw new NotSupportedException("PFO API major must be 3");
        api = assembly.GetType("PathFindingOverhaul.NavMeshQuery",true)!;
        var core = ((Type)api.GetProperty("ContractType")!.GetValue(null)!).Assembly;
        Type Api(string name) => core.GetType("PathFindingOverhaul." + name, throwOnError: true)!;
        void CheckEnum<T>(string name) where T : struct, Enum
        {
            foreach (var value in Enum.GetValues(Api(name)))
            {
                if (!Enum.TryParse<T>(value.ToString(), out var mapped) || Convert.ToInt32(mapped) != Convert.ToInt32(value))
                    throw new NotSupportedException($"{name}.{value}");
            }
        }
        if (api.GetField("SegmentConstraintsVersion")?.GetRawConstantValue() is not 1)
            throw new NotSupportedException("PFO segment constraints V1 required");
        CheckEnum<RouteSegmentFlags>("NavSegmentFlags");
        segments = Api("RouteHandle").GetProperty("SegmentConstraints") ?? throw new MissingMemberException("SegmentConstraints");
        segmentValidation = Api("RouteValidation").GetProperty("SegmentConstraintsValid") ?? throw new MissingMemberException("SegmentConstraintsValid");
        CheckEnum<RouteTag>("NavTag");
        CheckEnum<RouteAction>("NavAction");
        CheckEnum<RouteOperation>("NavOperation");
        CheckEnum<NavigationStatus>("NavQueryStatus");

        options = Api("NavQueryOptions");
        mode = Api("NavQueryMode");
        var type = Api("NavQueryType");
        kind = Api("NavQueryKind");
        var caps = Api("NavQueryProfile");
        var query = Api("NavQueryRequest");
        groundedHull = query.GetProperty("GroundedHullId") ?? throw new MissingMemberException("GroundedHullId");
        doorWait = query.GetProperty("AllowDoorWait") ?? throw new MissingMemberException("AllowDoorWait");
        CheckEnum<NavigationActorKind>("NavQueryType");
        actorType = type;
        bounds = Api("NavBounds");
        exclusion = query.GetProperty("ExcludedPassages") ?? throw new MissingMemberException("ExcludedPassages");
        destruction = query.GetProperty("AllowedDestruction") ?? throw new MissingMemberException("AllowedDestruction");
        target = Api("NavQueryResult").GetProperty("DestructionTarget") ?? throw new MissingMemberException("DestructionTarget");
        CheckEnum<NavigationDestruction>("NavDestruction");
        profile = caps.GetConstructor([type]) ?? throw new MissingMethodException(caps.Name);
        request = query.GetConstructor([kind, caps, typeof(System.Numerics.Vector2), typeof(System.Numerics.Vector2), typeof(float), typeof(int)])
            ?? throw new MissingMethodException(query.Name);
        round = api.GetProperty("CurrentRoundId")!.GetMethod!.CreateDelegate<Func<long>>();
        frame = api.GetProperty("CurrentFrame")!.GetMethod!.CreateDelegate<Func<long>>();
        var list = typeof(IReadOnlyList<>).MakeGenericType(query);
        var route = Api("RouteHandle");
        var token = typeof(CancellationToken);
        void Bind(string name,Type result,params Type[] args)
        {
            var method = api.GetMethod(name,args) ?? throw new MissingMethodException(name);
            if (method.ReturnType != typeof(Task<>).MakeGenericType(result))
                throw new NotSupportedException(method.ReturnType.Name);
            methods.Add(name,method);
        }
        Bind("QueryBatchAsync",Api("NavQueryResult").MakeArrayType(),list,options,token);
        Bind("BeginSearchAsync",Api("SearchProgress"),query,typeof(int),options,token);
        Bind("ContinueSearchAsync",Api("SearchProgress"),Api("SearchHandle"),typeof(int),token);
        Bind("ValidateRouteAsync",Api("RouteValidation"),route,typeof(int),query,token);
        Bind("RepairRouteAsync",Api("RouteRepair"),route,typeof(int),query,options,token);
        Bind("EstimateRoutesAsync",Api("RouteEstimate").MakeArrayType(),list,options,token);
        Profile(default);
        session = (IDisposable)api.GetMethod("OpenSession",[Api("NavQuerySettings")])!.Invoke(null, [null])!;
        active = session.GetType().GetProperty("Active")!.GetMethod!.CreateDelegate<Func<bool>>(session);
        ready = session.GetType().GetProperty("Ready")!.GetMethod!.CreateDelegate<Func<bool>>(session);
    }

    private object Profile(NavigationProfile p)
    {
        var value = profile.Invoke([Enum.ToObject(actorType,(int)p.Kind)]);
        void Set(string key, object data) => value.GetType().GetProperty(key)!.SetValue(value, data is Vector2 v ? Numeric(v) : data);
        if (p.Kind == NavigationActorKind.Vessel)
        {
            object Box(NavigationBounds box) => Activator.CreateInstance(bounds,box.Left,box.Bottom,box.Right,box.Top)!;
            Set("Bounds",Box(p.Bounds));
            if (p.DockedBounds is { } docked) Set("DockedBounds",Box(docked));
            if (p.VesselId is { } id) Set("VesselId",id);
            Set("SafetyMargin",p.SafetyMargin);
            return value;
        }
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
        if (p.MaxSafeDrop is float floorLimit) Set("MaxSafeDrop",floorLimit);
        if (p.MaxSafePlatformDrop is float platformLimit) Set("MaxSafePlatformDrop",platformLimit);
        Set("AllowForcedDrops",p.AllowForcedDrops);
        Set("CanDescendShaft",p.CanDescendShaft);
        return value;
    }

    private static System.Numerics.Vector2 Numeric(Vector2 v) => new(v.X,v.Y);
    private static Vector2 Xna(System.Numerics.Vector2 v) => new(v.X,v.Y);
    private static Vector2 Vector(object value,string name) => Xna(Get<System.Numerics.Vector2>(value,name));
    private static Vector2? Optional(object value,string key) =>
        Get<System.Numerics.Vector2?>(value,key) is { } p ? Xna(p) : null;
    internal object Input(NavigationRequest r, NavigationQueryKind? forced = null)
    {
        var k = forced ?? r.Kind;
        var value = request.Invoke([Enum.Parse(kind,k.ToString()),Profile(r.Profile),Numeric(r.Start),Numeric(r.End),r.Radius,r.MaxFaces]);
        if (r.GroundedHullId is ushort deck) groundedHull.SetValue(value,deck);
        if (!r.ExcludedPassages.IsDefaultOrEmpty) exclusion.SetValue(value,r.ExcludedPassages);
        if (k == NavigationQueryKind.FindPath && r.AllowedDestruction != 0)
            destruction.SetValue(value,Enum.ToObject(destruction.PropertyType,(byte)r.AllowedDestruction));
        if (k == NavigationQueryKind.FindPath)
            doorWait.SetValue(value,r.AllowDoorWait);
        value.GetType().GetProperty("KeepRoute")!.SetValue(value,r.KeepRoute);
        value.GetType().GetProperty("RequestId")!.SetValue(value,r.RequestId);
        return value;
    }
    internal Array Inputs(IReadOnlyList<NavigationRequest> requests,NavigationQueryKind? forced = null)
    {
        var values = Array.CreateInstance(request.DeclaringType!,requests.Count);
        for (int i=0; i<requests.Count; i++) values.SetValue(Input(requests[i],forced),i);
        return values;
    }
    internal object Options(NavigationBudget budget) =>
        Activator.CreateInstance(options,Enum.ToObject(mode,budget.Throughput ? 1 : 0),budget.MaxExpansions,budget.Timeout)!;

    internal async Task<object> Call(string method, params object?[] args)
    {
        var task = (Task)methods[method].Invoke(null,args)!;
        await task.ConfigureAwait(false);
        return Get<object>(task,"Result");
    }

    internal async Task<NavigationResult[]> Submit(NavigationRequest[] requests,bool? findPath,CancellationToken token,
        NavigationBudget? budget = null)
    {
        var values = Inputs(requests,findPath == null ? null : findPath.Value ? NavigationQueryKind.FindPath : NavigationQueryKind.GetPathCost);
        var results = (Array)await Call("QueryBatchAsync",values,budget == null ? null : Options(budget),token).ConfigureAwait(false);
        var output = new NavigationResult[results.Length];
        for (int i=0; i<results.Length; i++) output[i] = Read(results.GetValue(i)!,findPath ?? requests[i].Kind == NavigationQueryKind.FindPath);
        return output;
    }

    internal NavigationValidation Validation(object v) => new(Get<bool>(v,"Valid"),Get<int>(v,"FirstInvalid"),
        Get<int>(v,"SafeThrough"),Get<int>(v,"SuffixStart"),Get<string?>(v,"Reason"),Get<ushort?>(v,"EntityId"),Get<long>(v,"SnapshotFrame"))
        { Status = (NavigationStatus)Code(v,"Status"), SegmentConstraintsValid = segmentValidation.GetValue(v) is true };
    internal static long SearchRequestId(IDisposable handle) => Get<long>(handle,"RequestId");
    internal NavigationSearch Search(object v) => new(Read(Get<object>(v,"Result"),true),Get<IDisposable?>(v,"Search"));
    internal NavigationRepair Repair(object v) => new(Get<object>(v,"Kind").ToString()!,Read(Get<object>(v,"Result"),true),Get<float>(v,"ReusedDistance"));
    internal static NavigationEstimate Estimate(object v)
    {
        var r = Get<object>(v,"Risk");
        return new((Reachability)Code(v,"Reachability"),Get<float>(v,"TravelDistance"),Get<float>(v,"EstimatedTime"),
            Get<int>(v,"InteractionCount"),new(Get<float>(r,"Fire"),Get<float>(r,"Pressure"),Get<float>(r,"Flooding"),
            Get<float>(r,"OxygenDeficit")),Get<float?>(v,"WorkPointCost"),Get<bool>(v,"RemainingUnknown"),
            (NavigationDestruction)Code(v,"RequiredCapability"),(NavigationStatus)Code(v,"Status"),
            Get<long>(v,"RoundId"),Get<long>(v,"SnapshotFrame"));
    }
    private static MeshFace Face(object f) => new(Get<long>(f,"FaceId"),Vector(f,"A"),Vector(f,"B"),Vector(f,"C"),
        (RouteTag)Code(f,"Tags"),Get<ushort?>(f,"SubmarineId"),Get<ushort?>(f,"HullId"),Get<bool>(f,"Traversable"),
        Get<IEnumerable>(f,"Edges").Cast<object>().Select(e => new MeshEdge(Get<long>(e,"ToFaceId"),Vector(e,"A"),
            Vector(e,"B"),Get<bool>(e,"Traversable"),(RouteAction)Code(e,"Action"),Get<ushort?>(e,"PassageId"),
            Get<ushort?>(e,"ArrivalPassageId"), Interaction(e))).ToImmutableArray());
    private static NavigationPassage Passage(object p) => new(Get<int>(p,"Node"),Get<ushort>(p,"Id"),Vector(p,"Entrance"),
        Vector(p,"Exit"),Optional(p,"WaitAt"),Get<float>(p,"Distance"));

    private static T Get<T>(object value, string key) => (T)value.GetType().GetProperty(key)!.GetValue(value)!;
    private static int Code(object value, string key) => Convert.ToInt32(Get<object>(value, key));

    private ImmutableArray<RouteSegmentConstraint> ReadSegments(IDisposable? route, ImmutableArray<RouteNode> nodes)
    {
        if (route == null || nodes.IsDefaultOrEmpty) return [];
        var items = ImmutableArray.CreateBuilder<RouteSegmentConstraint>(nodes.Length);
        foreach (object item in (IEnumerable)segments.GetValue(route)!)
        {
            int index = Get<int>(item,"Node");
            if (index != items.Count || index >= nodes.Length) return [];
            int flags = Code(item,"Flags");
            if ((flags & ~63) != 0) return [];
            var segment = new RouteSegmentConstraint(index,(RouteSegmentFlags)flags,Get<ushort?>(item,"LadderId"),
                Get<float>(item,"PauseFrom"),Get<float>(item,"PauseTo"));
            if ((segment.Flags & RouteSegmentFlags.PauseCandidate) != 0 &&
                (segment.Flags != (RouteSegmentFlags.Ladder | RouteSegmentFlags.PauseCandidate) ||
                 index == 0 || nodes[index].Action != RouteAction.Climb || nodes[index].Interaction != null ||
                 segment.LadderId is not > 0 || !(segment.PauseFrom >= 0 && segment.PauseTo <= 1 &&
                    segment.PauseFrom < segment.PauseTo))) return [];
            items.Add(segment);
        }
        return items.Count == nodes.Length ? items.MoveToImmutable() : [];
    }

    private NavigationResult Read(object value, bool findPath)
    {
        var handle = Get<IDisposable?>(value,"Route");
        try
        {
            var nodes = findPath ? Get<IEnumerable>(value,"Path").Cast<object>().Select(Node).ToImmutableArray() : [];
            return new((NavigationStatus)Code(value, "Status"), Get<long>(value, "RoundId"), Get<long>(value, "SubmitFrame"),
                Get<long>(value, "SnapshotFrame"), Get<float>(value, "Cost"), Optional(value, "Point"))
            {
                RequestId = Get<long>(value,"RequestId"),
                Route = handle,
                SegmentConstraints = ReadSegments(handle,nodes),
                Passages = handle != null ?
                    Get<IEnumerable>(handle,"Passages").Cast<object>().Select(Passage).ToImmutableArray() : [],
                Truncated = Get<bool>(value,"Truncated"),
                Expansions = Get<int>(value,"Expansions"),
                Faces = Get<IEnumerable>(value,"Faces").Cast<object>().Select(Face).ToImmutableArray(),
                Nodes = nodes,
                DestructionTarget = target.GetValue(value) is { } t
                    ? new((NavigationDestruction)Code(t, "Kind"), Get<ushort?>(t, "EntityId"),
                        Get<int?>(t, "Section"), Vector(t, "AimPoint")) : null
            };
        }
        catch
        {
            handle?.Dispose();
            throw;
        }
    }

    private static RouteNode Node(object n) => new(Vector(n, "Position"), Get<long>(n, "FaceId"),
        (RouteTag)Code(n, "Tags"), (RouteAction)Code(n, "Action"), Get<ushort?>(n, "SubmarineId"), Get<ushort?>(n, "HullId"),
        Interaction(n), Get<float>(n, "Cost"))
        { DropPlatformId = Get<ushort?>(n,"DropPlatformId"), ForcedDrop = Get<bool>(n,"ForcedDrop") };

    private static RouteInteraction? Interaction(object n) =>
        Get<object?>(n, "Interaction") is { } op ? new((RouteOperation)Code(op, "Method"), Vector(op, "Position"),
            Get<ushort>(op, "ObjectId"), Get<ushort>(op, "PassageId")) : null;
}
