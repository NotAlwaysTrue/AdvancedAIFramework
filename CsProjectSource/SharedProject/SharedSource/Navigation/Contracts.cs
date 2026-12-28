using System.Collections.Immutable;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public enum NavigationActorKind { Humanoid, Creature, Vessel }
public readonly record struct NavigationBounds(float Left, float Bottom, float Right, float Top);

public readonly record struct NavigationProfile(Vector2 GroundedSize, Vector2 SwimSize, Vector2 CrouchSize,
    float GroundCenterHeight, float CrouchCenterHeight, bool CanWalk, bool CanSwim, bool CanCrouch,
    bool CanClimb, bool CanInteract, float InteractionRange, string Species)
{
    public NavigationActorKind Kind { get; init; }
    public NavigationBounds Bounds { get; init; }
    public NavigationBounds? DockedBounds { get; init; }
    public ushort? VesselId { get; init; }
    public float SafetyMargin { get; init; }
    /// <summary>Display units. Null leaves the corresponding landing unrestricted.</summary>
    public float? MaxSafeDrop { get; init; }
    public float? MaxSafePlatformDrop { get; init; }
    public bool AllowForcedDrops { get; init; }
    /// <summary>Walking creatures only. Open shafts may be used downhill without selecting a ladder.</summary>
    public bool CanDescendShaft { get; init; }
}

public enum NavigationStatus
{
    Success, NotReady, InvalidInput, NoProjection, Unreachable, QueueFull, BudgetExceeded,
    Cancelled, RoundEnded, InternalError, InProgress, QueueTimeout, Expired, Busy, ResourceLimit,
    MissingService, Denied, Unsupported, RecoveryTimeout
}
public enum RouteOperation { None, Manual, Button, Controller, Ladder, WaitForDoor }
[Flags]
public enum NavigationDestruction : byte
{
    None = 0, Door = 1, Wall = 2, Item = 4, LevelWall = 8, LevelObject = 16,
    All = Door | Wall | Item | LevelWall | LevelObject
}
public sealed record NavigationDestructionTarget(NavigationDestruction Kind, ushort? EntityId, int? Section, Vector2 AimPoint)
{
    internal bool ValidFor(NavigationDestruction allowed, ImmutableArray<ushort> denied) =>
        (allowed & Kind) != 0 && float.IsFinite(AimPoint.LengthSquared()) && Kind switch
        {
            NavigationDestruction.Door or NavigationDestruction.Item =>
                EntityId.HasValue && (denied.IsDefaultOrEmpty || !denied.Contains(EntityId.Value)) && Section == null,
            NavigationDestruction.Wall => EntityId.HasValue && Section >= 0,
            NavigationDestruction.LevelWall or NavigationDestruction.LevelObject => EntityId == null && Section == null,
            _ => false
        };
}
[Flags]
public enum RouteSegmentFlags : ushort
{
    None = 0, Ladder = 1, Interaction = 2, Gate = 4,
    Transition = 8, ForcedMovement = 16, PauseCandidate = 32
}

/// <summary>Incoming edge at Node. Only Ladder | PauseCandidate permits considering a pause
/// strictly between the normalized endpoints, subject to live validation.</summary>
public readonly record struct RouteSegmentConstraint(int Node, RouteSegmentFlags Flags, ushort? LadderId,
    float PauseFrom, float PauseTo);

public enum RouteAction { Walk, Swim, Steer, Climb, Stairs, Drop, Door, BreakDoor, Breach, Dock, Ascend, Crouch }
[Flags]
public enum RouteTag : ushort
{
    None = 0, Walk = 1, Climb = 2, Swim = 4, Floor = 8, Platform = 16, Stairs = 32,
    Sea = 64, Exterior = 128, Terrain = 256
}
public readonly record struct RouteInteraction(RouteOperation Method, Vector2 Position, ushort ObjectId, ushort PassageId);
public readonly record struct RouteNode(Vector2 Position, long FaceId, RouteTag Tags, RouteAction Action,
    ushort? SubmarineId = null, ushort? HullId = null, RouteInteraction? Interaction = null, float Cost = 0)
{
    public ushort? DropPlatformId { get; init; }
    public bool ForcedDrop { get; init; }
    // On an exterior face the vessel owns the mesh even when the swimmer is outside.
    internal bool MatchesSubmarine(ushort? current) =>
        SubmarineId == null || current == SubmarineId ||
        (current == null && HullId == null && (Tags & RouteTag.Exterior) != 0);
}

public readonly record struct NavigationRequest(NavigationProfile Profile, Vector2 Start, Vector2 End,
    ImmutableArray<ushort> ExcludedPassages = default, long DeniedFrame = 0)
{
    public bool Excludes(ushort id) => !ExcludedPassages.IsDefaultOrEmpty && ExcludedPassages.Contains(id);
    /// <summary>Validation and repair only. Set for a humanoid settled on a dry, level deck.</summary>
    public ushort? GroundedHullId { get; init; }
    public long RequestId { get; init; }
    public float Radius { get; init; } = 256;
    public int MaxFaces { get; init; } = 512;
    public NavigationQueryKind Kind { get; init; } = NavigationQueryKind.FindPath;
    public bool KeepRoute { get; init; }
    /// <summary>FindPath may end at a closed door for a live trigger attempt.</summary>
    public bool AllowDoorWait { get; init; }
    /// <summary>FindPath only. Costs always describe complete, ordinary routes.</summary>
    public NavigationDestruction AllowedDestruction { get; init; }
    // Only the queued WayPoint search needs to refresh endpoints on its simulation tick.
    internal (ushort Id, Vector2 Local)? StartFrame { get; init; }
    internal (ushort Id, Vector2 Local)? EndFrame { get; init; }
}
public readonly record struct NavigationCost(NavigationStatus Status, long RoundId, long SubmitFrame, long SnapshotFrame,
    float Cost = float.PositiveInfinity, Vector2? Point = null);
public sealed record NavigationResult(NavigationStatus Status, long RoundId, long SubmitFrame, long SnapshotFrame,
    float Cost = float.PositiveInfinity, Vector2? Point = null)
{
    public IDisposable? Route { get; init; }
    public ImmutableArray<RouteSegmentConstraint> SegmentConstraints { get; init; } = [];
    public ImmutableArray<NavigationPassage> Passages { get; init; } = [];
    public ImmutableArray<MeshFace> Faces { get; init; } = [];
    public bool Truncated { get; init; }
    public int Expansions { get; init; }
    public long RequestId { get; init; }
    public ImmutableArray<RouteNode> Nodes { get; init; } = [];
    /// <summary>When present, the route, point and cost end at the working position.</summary>
    public NavigationDestructionTarget? DestructionTarget { get; init; }
    public bool RequiresDoorWait => !Nodes.IsDefaultOrEmpty && Nodes[^1].Interaction?.Method == RouteOperation.WaitForDoor;
    public bool IsPartial => DestructionTarget != null || RequiresDoorWait;
    /// <summary>Vessel offsets at node capture, if different from the submission frame.</summary>
    public ImmutableDictionary<ushort, Vector2>? SubmarineOrigins { get; init; }
    public string? Reason { get; init; }
}

[Flags]
public enum NavigationCapabilities
{
    None = 0, Exclusions = 1, Destruction = 2, Validation = 4, Incremental = 8, Repair = 16,
    Estimation = 32, Queries = 64, Passages = 128, SegmentConstraints = 256, DoorWait = 512, DropPolicy = 1024
}
public enum NavigationQueryKind { ProjectPoint, CanTraverse, IsReachable, GetPathCost, FindPath, QueryLocalMesh }
public sealed record NavigationBudget(int MaxExpansions = 0,TimeSpan Timeout = default,bool Throughput = false);
public readonly record struct MeshEdge(long ToFaceId,Vector2 A,Vector2 B,bool Traversable,RouteAction Action,
    ushort? PassageId,ushort? ArrivalPassageId, RouteInteraction? Interaction = null);
public sealed record MeshFace(long FaceId,Vector2 A,Vector2 B,Vector2 C,RouteTag Tags,ushort? SubmarineId,
    ushort? HullId,bool Traversable,ImmutableArray<MeshEdge> Edges);
public readonly record struct NavigationPassage(int Node,ushort Id,Vector2 Entrance,Vector2 Exit,Vector2? WaitAt,float Distance);
public sealed record NavigationValidation(bool Valid,int FirstInvalid,int SafeThrough,int SuffixStart,
    string? Reason,ushort? EntityId,long SnapshotFrame)
{
    public NavigationStatus Status { get; init; } = NavigationStatus.Success;
    public bool SegmentConstraintsValid { get; init; }
}
public sealed record NavigationSearch(NavigationResult Result,IDisposable? Search);
public sealed record NavigationRepair(string Kind,NavigationResult Result,float ReusedDistance);
public enum Reachability { Complete, WorkPoint, Unknown, Unreachable }
public readonly record struct RouteRisk(float Fire,float Pressure,float Flooding,float OxygenDeficit);
public sealed record NavigationEstimate(Reachability Reachability,float TravelDistance,float EstimatedTime,
    int InteractionCount,RouteRisk Risk,float? WorkPointCost,bool RemainingUnknown,NavigationDestruction RequiredCapability,
    NavigationStatus Status,long RoundId = 0,long SnapshotFrame = 0);

public interface IRouteValidationService
{
    Task<NavigationValidation> ValidateRouteAsync(IDisposable route,int cursor,NavigationRequest request,CancellationToken token);
}
public interface IIncrementalNavigationService
{
    Task<NavigationSearch> BeginSearchAsync(NavigationRequest request,int slice,NavigationBudget budget,CancellationToken token);
    Task<NavigationSearch> ContinueSearchAsync(IDisposable handle,int slice,CancellationToken token);
}
public interface IRouteRepairService
{
    Task<NavigationRepair> RepairRouteAsync(IDisposable route,int cursor,NavigationRequest request,NavigationBudget budget,CancellationToken token);
}
public interface IRouteEstimationService
{
    Task<NavigationEstimate[]> EstimateRoutesAsync(IReadOnlyList<NavigationRequest> requests,NavigationBudget budget,CancellationToken token);
}
public interface INavigationQueryService
{
    Task<NavigationResult[]> QueryBatchAsync(IReadOnlyList<NavigationRequest> requests,NavigationBudget budget,CancellationToken token);
    async Task<NavigationResult> ProjectPointAsync(NavigationRequest request,NavigationBudget budget,CancellationToken token)
        => (await QueryBatchAsync([request with { Kind = NavigationQueryKind.ProjectPoint }],budget,token).ConfigureAwait(false))[0];
    async Task<NavigationResult> CanTraverseAsync(NavigationRequest request,NavigationBudget budget,CancellationToken token)
        => (await QueryBatchAsync([request with { Kind = NavigationQueryKind.CanTraverse }],budget,token).ConfigureAwait(false))[0];
    async Task<NavigationResult> QueryLocalMeshAsync(NavigationRequest request,NavigationBudget budget,CancellationToken token)
        => (await QueryBatchAsync([request with { Kind = NavigationQueryKind.QueryLocalMesh }],budget,token).ConfigureAwait(false))[0];
}

public interface INavigationService
{
    string Provider { get; }
    NavigationCapabilities Capabilities { get; }
    long RoundId { get; }
    long Frame { get; }
    Task<NavigationCost[]> CostsAsync(IReadOnlyList<NavigationRequest> requests, CancellationToken token);
    Task<NavigationResult> FindPathAsync(NavigationRequest request, CancellationToken token);
}

public static class NavigationServices
{
    private static readonly object Gate = new();
    private static INavigationService? preferred, fallback;
    private static Action<bool>? suspend;
    private static long version;
    internal static volatile bool Recovering = false;
    internal static volatile bool RecoveryFailed = false;
    public static float RecoveryTimeoutSeconds { get; set; } = 5;
    public static string SelectionReason { get; internal set; } = "No session";
    public static bool Supports(INavigationService service,NavigationRequest request) =>
        (request.ExcludedPassages.IsDefaultOrEmpty || service.Capabilities.HasFlag(NavigationCapabilities.Exclusions)) &&
        (!request.AllowDoorWait || service.Capabilities.HasFlag(NavigationCapabilities.DoorWait)) &&
        (request.AllowedDestruction == 0 || service.Capabilities.HasFlag(NavigationCapabilities.Destruction));
    public static INavigationService? Current { get { lock (Gate) return preferred ?? fallback; } }
    public static long Version { get { lock (Gate) return version; } }

    internal static void SetDefault(INavigationService? service, Action<bool>? onSuspend)
    {
        lock (Gate)
        {
            suspend?.Invoke(true);
            fallback = service;
            suspend = onSuspend;
            if (preferred != null) suspend?.Invoke(true);
            else version++;
        }
    }

    public static IDisposable Register(INavigationService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        lock (Gate)
        {
            if (preferred != null || service == fallback)
                throw new InvalidOperationException("A navigation service is already registered.");
            suspend?.Invoke(true);
            preferred = service;
            version++;
            return new Registration(service);
        }
    }

    private sealed class Registration(INavigationService service) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            lock (Gate)
            {
                if (released != 0 || preferred != service) return;
                released = 1;
                preferred = null;
                suspend?.Invoke(false);
                version++;
            }
        }
    }
}

public enum Motion { Stop, Walk, Swim, Climb, Drop, FollowPath, Navigate, FollowRoute }
public enum Interaction { None, Select, Use, HoldUse, Release }
public enum NavigationState
{
    Idle, Basic, Waiting, Following, Operating, Climbing, Leaving, Replanning, Arrived, Holding, Failed, Cancelled, Clearing, Blocked, Queued, Yielded
}
public readonly record struct NavigationGoal(Vector2 Position, long Version, ushort? ItemId = null,
    float Tolerance = 12, bool Hold = true)
{
    /// <summary>When set, Position is local to this submarine, in display units.</summary>
    public ushort? SubmarineId { get; init; }
    /// <summary>Maximum expansions per step. Zero selects ordinary navigation.</summary>
    public int SearchSlice { get; init; }
    public float TrackingTolerance { get; init; } = 24;
    public float TrackingInterval { get; init; } = .25f;
    /// <summary>Keep an absolute world point even when it initially lies in a hull.</summary>
    public bool WorldFixed { get; init; }
    /// <summary>Opt in per goal. The agent also needs a ClearObstacle handler.</summary>
    public NavigationDestruction AllowedDestruction { get; init; }
}
public readonly record struct NavigationProgress
{
    public long SubmitFrame { get; init; }
    public long SnapshotFrame { get; init; }
    public long ValidatedFrame { get; init; }
    public int Expansions { get; init; }
    public long Generation { get; init; }
    public long Request { get; init; }
    public long? PlanId { get; init; }
    public string? Station { get; init; }
    public long ReservationVersion { get; init; }
    public long GoalVersion { get; init; }
    public NavigationState State { get; init; }
    public int Node { get; init; }
    public ushort? ObjectId { get; init; }
    public ushort? PassageId { get; init; }
    public NavigationStatus? QueryStatus { get; init; }
    public int Retries { get; init; }
    public string? Reason { get; init; }
    public bool Arrived { get; init; }
    public NavigationDestructionTarget? DestructionTarget { get; init; }
}
public readonly record struct Snapshot(int Version, Vector2 Position, Vector2 Goal, bool InWater,
    bool Climbing, ushort? Target, ushort? Selected, int Node, string Feedback)
{
    public CombatFeedback? Combat { get; init; }
    public Perception? Perception { get; init; }
    public NavigationDestruction Tools { get; init; }
    public bool Available { get; init; } = true;
    public int Skill { get; init; }
    public NavigationProfile Profile { get; init; }
    public NavigationProgress Progress { get; init; }
}
public readonly record struct Intent(int Version, Motion Motion, Vector2 Direction, bool Run = false,
    bool Crouch = false, Interaction Interaction = Interaction.None, ushort? Target = null, long Sequence = 0)
{
    public NavigationGoal? Goal { get; init; }
    public string? Station { get; init; }
    public long ReservationVersion { get; init; }
    public bool AllowReplan { get; init; }
}
