using System.Collections.Immutable;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    private readonly Dictionary<ushort, ItemLocation> candidates = new();
    private ImmutableArray<BoundNode> route;
    private RouteQuery? query, retiring;
    private NavigationProfile profile;
    private RouteWait wait;
    private ImmutableArray<ushort> denied = [];
    private readonly Dictionary<ushort,(double Until,string Reason)> refusals = [];
    private IDisposable? routeHandle;
    private long routeVersion, routeRevision;
    private ImmutableArray<RouteSegmentConstraint> constraints = [];
    private double validationStarted, constraintsUntil;
    private int validationCursor;
    private bool climbStep;
    private int safeThrough;
    private long? unavailableFrame;
    private Structure? releasingPlatform;
    private bool DoorWaitEnabled => EnableDoorWait && profile.Kind == NavigationActorKind.Humanoid &&
        NavigationServices.Current?.Capabilities.HasFlag(NavigationCapabilities.DoorWait) == true;
    private Task<NavigationValidation>? validation;
    private CancellationTokenSource? validationCancel;
    private double retryAt;
    private bool blocked;
    private ImmutableArray<NavigationPassage> passages = [];
    private double trackingAt;
    private Vector2 plannedGoal;
    private long refreshFrame, refreshVersion;
    private bool acted, awaitingSupport;
    private float landingTime;
    private float bestDistance, stalled, operating;
    private float bestGoalDistance;
    private NavigationGoal Destination => task.Goal!.Value;
    private Intent Stop => new(version, Motion.Stop, default);

    private void StartNavigation(Intent action, ImmutableArray<BoundNode> nodes)
    {
        if (!BindDestination(Destination)) { Fail("Invalid destination frame"); return; }
        awaitingSupport = false;
        denied = [];
        refusals.Clear();
        blocked = false;
        plannedGoal = destination.Local;
        trackingAt = context.SimulationTime;
        refreshFrame = 0;
        clearanceTimes?.Clear();
        profile = Profile;
        bestGoalDistance = destination.Delta(actor).Length();
        wait = default;
        route = [];
        if (action.Motion == Motion.Navigate)
            Progress = Progress with { State = NavigationState.Waiting };
        else
        {
            candidates.Clear();
            foreach (var (id, entry) in tracked) candidates[id] = entry.Location;
            Accept(nodes);
        }
    }

    private void StopNavigation()
    {
        Retire();
        DropRoute();
        candidates.Clear();
        walls?.Clear();
        vessels.Clear();
    }

    private void DropRoute()
    {
        validationCancel?.Cancel();
        validationCancel?.Dispose();
        validationCancel = null;
        validation = null;
        routeHandle?.Dispose();
        routeRevision++;
        constraints = [];
        constraintsUntil = 0;
        routeHandle = null;
        unavailableFrame = null;
        releasingPlatform = null;
        route = [];
        passages = [];
        ReleasePassage();
    }

    private void Retire()
    {
        if (query == null) return;
        if (!query.Completed) retiring = query;
        query.Dispose();
        query = null;
    }

    private RouteKey Key => new(context.RoundId, context.Id, context.EpisodeId, actor.ID, generation,
        task.Station, Destination.Version, task.ReservationVersion, Progress.Request);

    private Intent Fail(string reason)
    {
        Progress = Progress with { State = NavigationState.Failed, Reason = reason, Arrived = false, DestructionTarget = null };
        return Stop;
    }

    private Intent Replan(string reason, ushort? passage = null, bool cleared = false)
    {
        if ((task.Motion != Motion.Navigate && !task.AllowReplan) || (!cleared && Progress.Retries >= 3))
            return Fail(reason);
        if (passage.HasValue || cleared)
        {
            if (passage is ushort id)
            {
                refusals[id] = (context.SimulationTime+15,reason);
                denied = [..refusals.Keys];
            }
            refreshVersion = NavigationServices.Version;
            refreshFrame = NavigationServices.Current?.Frame ?? 0;
        }
        Retire();
        DropRoute();
        awaitingSupport = false;
        profile = Profile;
        wait = default;
        Progress = Progress with { State = NavigationState.Replanning, Retries = cleared ? 0 : Progress.Retries + 1,
            Reason = reason, Arrived = false, DestructionTarget = null };
        return Stop;
    }

    private bool SameItem(ushort id) => candidates.TryGetValue(id, out var entry) &&
        entry.Matches(id) &&
        (!tracked.TryGetValue(id, out var original) || ReferenceEquals(original.Location.Item, entry.Item));

    private void Accept(ImmutableArray<BoundNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (n.Node.Interaction is not { } op) continue;
            if (!SameItem(op.ObjectId) || !SameItem(op.PassageId))
            {
                Fail("Interaction identity changed");
                return;
            }
            TrackItem(candidates[op.ObjectId].Item);
            TrackItem(candidates[op.PassageId].Item);
        }
        route = nodes;
        Trace?.Invoke($"route binding={context.Id} generation={generation} request={Progress.Request} " +
            string.Join(" ", nodes.Select(b => $"{b.Point.Local}@{b.Node.SubmarineId}/{b.Node.Action}/{b.Node.Tags}/{b.Node.Interaction?.ObjectId}/{b.Node.Interaction?.PassageId}")));
        AdvanceTo(0);
    }

    private void AdvanceTo(int index)
    {
        acted = false;
        releasingPlatform = null;
        bestDistance = float.PositiveInfinity;
        stalled = operating = 0;
        var operation = index < route.Length ? route[index].Node.Interaction : null;
        Progress = Progress with { Node = index, State = NavigationState.Following,
            ObjectId = operation?.ObjectId, PassageId = operation?.PassageId };
    }

    private Intent AwaitRoute(float dt)
    {
        var service = NavigationServices.Current;
        if (blocked)
        {
            if (context.SimulationTime < retryAt) return Stop;
            blocked = false;
            wait = default;
        }
        if (query?.Replaced(service) == true)
        {
            query.Dispose();
            query = null;
            refreshFrame = 0;
            wait = default;
        }
        if (service == null)
        {
            Progress = Progress with { QueryStatus = NavigationStatus.MissingService };
            return Fail("Missing navigation service");
        }
        bool readyToSubmit = wait.Advance(dt);
        if (wait.TimedOut(query?.Incremental == true)) return Fail($"Route timeout ({Progress.QueryStatus})");
        if (query == null)
        {
            // Service frame counters have different origins. Keep the refused door across
            // a provider change, but never wait for the replacement to catch the old frame.
            if (refreshVersion != NavigationServices.Version) refreshFrame = 0;
            if (!readyToSubmit || retiring is { Completed: false } || refreshFrame > 0 && service.Frame <= refreshFrame) return Stop;
            retiring = null;
            var allowed = AllowedDestruction;
            candidates.Clear();
            foreach (var item in Item.ItemList)
            {
                if (item.Removed || item.ParentInventory != null) continue;
                if ((allowed & NavigationDestruction.Item) != 0 && item.Prefab.DamagedByRepairTools ||
                    item.GetComponent<Door>() != null || item.GetComponent<Ladder>() != null ||
                    item.GetComponent<Controller>() != null) candidates[item.ID] = new(item);
            }
            walls?.Clear();
            if ((allowed & NavigationDestruction.Wall) != 0)
            {
                walls ??= new();
                foreach (var wall in Structure.WallList)
                    if (!wall.Removed) walls[wall.ID] = wall;
            }
            Progress = Progress with { State = NavigationState.Waiting, Request = Progress.Request + 1 };
            CaptureVessels();
            Trace?.Invoke($"query binding={context.Id} generation={generation} request={Progress.Request} " +
                $"service={service.GetType().Name} docked={usingDock}");
            foreach (var id in denied)
                if (refusals[id].Until <= context.SimulationTime ||
                    candidates.GetValueOrDefault(id).Item?.GetComponent<Door>() is { IsFullyOpen:true } or { IsBroken:true })
                    refusals.Remove(id);
            if (refusals.Count != denied.Length) denied = [..refusals.Keys];
            query = new(service, Key, new(profile, actor.WorldPosition, destination.World, denied, refreshFrame)
            {
                RequestId = Progress.Request,
                KeepRoute = service.Capabilities.HasFlag(NavigationCapabilities.Validation),
                AllowedDestruction = allowed, AllowDoorWait = DoorWaitEnabled,
                StartFrame = actor.Submarine is { } sub ? (sub.ID, actor.Position) : null,
                EndFrame = destination.Frame
            },Destination.SearchSlice);
        }
        var result = query.Read(service, Key);
        if (result == null) return Stop;
        Retire();
        Progress = Progress with { QueryStatus = result.Status, SubmitFrame = result.SubmitFrame,
            SnapshotFrame = result.SnapshotFrame, Expansions = result.Expansions };
        routeHandle = result.Route;
        routeVersion = NavigationServices.Version;
        passages = result.Passages;
        BindConstraints(result,service);
        safeThrough = routeHandle == null ? int.MaxValue : -1;
        switch (result.Status)
        {
            case NavigationStatus.Success:
                if (!TryBindNodes(result.Nodes, result.SubmarineOrigins, false, out var bound))
                    return Fail("Invalid route frame");
                if (result.DestructionTarget is { } obstacle)
                {
                    if (!BindObstacle(obstacle, result)) return Fail("Invalid destruction target");
                    Accept(bound);
                    break;
                }
                if (result.RequiresDoorWait)
                {
                    if (!DoorWaitEnabled || usingDock && result.Nodes.Any(n =>
                        (n.Tags & (RouteTag.Sea | RouteTag.Exterior | RouteTag.Terrain)) != 0))
                        return Fail("Invalid door approach");
                    Accept(bound);
                    break;
                }
                // A mesh snapshot can lag a newly loaded or docked vessel. Never operate a door
                // on the strength of a path that projected an interior station into open water.
                if (destination.Vessel != null && Hull.FindHull(destination.World)?.Submarine == destination.Vessel &&
                    (bound[^1].Point.Vessel != destination.Vessel ||
                     (bound[^1].Node.Tags & (RouteTag.Exterior | RouteTag.Sea)) != 0))
                {
                    Progress = Progress with { QueryStatus = NavigationStatus.NoProjection };
                    DropRoute();
                    wait.BackOff();
                    break;
                }
                // A valid interior endpoint alone does not prove the route uses the dock.
                // Reject an outside detour before operating even the first door.
                if (usingDock && service is Compat.Pfo.QueryService &&
                    (!result.Nodes.Any(n => n.Action == RouteAction.Dock) ||
                     result.Nodes.Any(n => (n.Tags & (RouteTag.Sea | RouteTag.Exterior | RouteTag.Terrain)) != 0)))
                {
                    Progress = Progress with { QueryStatus = NavigationStatus.Unreachable };
                    DropRoute();
                    wait.BackOff();
                    break;
                }
                Accept(bound);
                break;
            case NavigationStatus.Denied:
            case NavigationStatus.Unreachable:
                blocked = true;
                retryAt = RouteWait.RetryAt(context.SimulationTime);
                Progress = Progress with { State = NavigationState.Blocked, Reason = result.Status.ToString() };
                break;
            case NavigationStatus.QueueTimeout:
            case NavigationStatus.QueueFull:
            case NavigationStatus.NotReady:
            case NavigationStatus.BudgetExceeded:
                wait.BackOff();
                break;
            default:
                return Fail(result.Reason ?? result.Status.ToString());
        }
        return Stop;
    }

    private Intent StepNavigation(float dt)
    {
        if (Progress.State == NavigationState.Failed) return Stop;
        if (resetGeneration == generation && generation != 0)
        {
            resetGeneration = 0;
            EndLadderPause();
            denied = [];
            refusals.Clear();
            blocked = false;
            bestGoalDistance = destination.Delta(actor).Length();
            return Replan("Controller reset",cleared:true);
        }
        if (task.Motion == Motion.Navigate && NavigationServices.Current == null)
        {
            if (NavigationServices.RecoveryFailed)
            {
                Progress = Progress with { QueryStatus = NavigationStatus.RecoveryTimeout };
                return Fail("PFO session recovery timed out");
            }
            if (NavigationServices.Recovering)
            {
                Retire();
                DropRoute();
                wait = default;
                Progress = Progress with { State = NavigationState.Waiting, DestructionTarget = null, Arrived = false };
                return Stop;
            }
        }
        if (task.Motion == Motion.Navigate && !route.IsDefaultOrEmpty && routeVersion != NavigationServices.Version)
            return Replan("Service replaced",cleared:true);
        if (!StationValid)
            return Fail("Station identity or position changed");
        if (usingDock && actor.Submarine is { } current)
        {
            if (current == destination.Vessel) usingDock = false;
            else if (!current.IsConnectedTo(destination.Vessel!))
            {
                usingDock = false;
                if (task.Motion == Motion.Navigate && NavigationServices.Current is Compat.Pfo.QueryService)
                {
                    Retire();
                    Progress = Progress with { QueryStatus = NavigationStatus.Unreachable };
                    return Fail("Docking connection lost");
                }
                return Replan("Docking connection lost");
            }
        }
        if (Profile != profile)
        {
            denied = [];
            refusals.Clear();
            return Replan("Capabilities changed");
        }
        if (Progress.DestructionTarget != null && obstacleVersion != NavigationServices.Version)
            return Replan("Navigation service changed");

        if (route.IsDefaultOrEmpty) return AwaitRoute(dt);
        // The current operation owns its live checks while the hatch is moving.
        // Revalidate before crossing, even if the next node was previously safe.
        if (acted && Progress.Node < route.Length && route[Progress.Node].Node.Interaction is { } pendingOp &&
            pendingOp.Method != RouteOperation.Ladder)
        {
            if (!SameItem(pendingOp.ObjectId) || !SameItem(pendingOp.PassageId)) return Fail("Interaction identity changed");
            if (Operate(pendingOp, route[Progress.Node].Approach.Delta(actor), dt) is { } command) return command;
            AdvanceTo(Progress.Node + 1);
            if (routeHandle != null) safeThrough = Progress.Node - 1;
        }
        if (Progress.Node < route.Length && route[Progress.Node].Node.Interaction is
            { Method: RouteOperation.WaitForDoor } pendingWait && SameItem(pendingWait.PassageId) &&
            TrackedItem(pendingWait.PassageId).GetComponent<Door>() is { } opening &&
            (opening.IsOpen || opening.IsBroken))
        {
            if ((opening.IsFullyOpen || opening.IsBroken) && opening.LinkedGap is { Open: > .95f })
                return Replan("Door opened",cleared:true);
            // A moving door has no usable controls in the snapshot. Hold on this side
            // until the sensor finishes opening it instead of repairing through it.
            Progress = Progress with { State = NavigationState.Operating, Reason = "Door opening" };
            return (operating += dt) >= 5 ? Replan("Door wait timeout",pendingWait.PassageId) : Stop;
        }
        if (routeHandle != null && Progress.Node < route.Length && !CheckRoute()) return Stop;
        if (awaitingSupport)
        {
            if (!landingPoint.Valid) return Replan("Landing frame removed");
            float landingDelta = landingPoint.Delta(actor).Y;
            if (actor.AnimController.InWater || (!actor.IsClimbing && actor.AnimController.OnGround &&
                Math.Abs(landingDelta) < 30)) awaitingSupport = false;
            else if (landingDelta > 40 || (landingTime += dt) > 1)
            {
                awaitingSupport = false;
                return Replan("Failed to land on the requested floor");
            }
            else return Stop;
        }
        while (Progress.Node < route.Length)
        {
            if (routeHandle != null && Progress.Node > safeThrough) return Stop;
            if (AwaitPassage(dt)) return Stop;
            var n = route[Progress.Node];
            if (!CanApproach(n)) return Replan("Wrong submarine");
            if (n.Node.Interaction is { } op)
            {
                if (!SameItem(op.ObjectId) || !SameItem(op.PassageId)) return Fail("Interaction identity changed");
                if (Operate(op, n.Approach.Delta(actor), dt) is { } command) return command;
            }
            else if (Follow(n, dt) is { } movement) return movement;
            AdvanceTo(Progress.Node + 1);
        }
        ReleasePassage();
        if (Progress.DestructionTarget != null) return PrepareClearance(dt);
        if (AtStation())
        {
            Progress = Progress with { Arrived = true, State = Destination.Hold ? NavigationState.Holding : NavigationState.Arrived,
                Reason = null, Retries = 0 };
            return Stop;
        }
        if (Progress.Arrived) return Replan("Displaced from station");
        if (actor.IsClimbing) return Leave(destination, dt);
        var delta = destination.Delta(actor);
        if (delta.LengthSquared() > 64 * 64) return Replan("Projected endpoint outside station");
        return Move(delta, actor.AnimController.InWater ? RouteAction.Swim : RouteAction.Walk, dt);
    }

    private static bool Usable(Item item) => !item.Removed && !item.IsHidden && !item.NonInteractable &&
        !item.IsDisabled && item.ParentInventory == null && item.Condition > 0;

    private bool AtStation()
    {
        if (actor.IsClimbing || (!actor.AnimController.InWater && !actor.AnimController.OnGround)) return false;
        if (destination.Vessel != null && actor.Submarine != destination.Vessel) return false;
        if (Destination.ItemId is ushort id)
            return actor.CanSeeTarget(TrackedItem(id)) && actor.CanInteractWith(TrackedItem(id), checkLinked: false);
        var delta = destination.Delta(actor);
        var tolerance = Math.Min(12, Destination.Tolerance);
        if (delta.LengthSquared() > tolerance * tolerance ||
            Hull.FindHull(destination.World, actor.CurrentHull) != actor.CurrentHull) return false;
        var sim = actor.SimPosition;
        return Submarine.CheckVisibility(sim, sim + ConvertUnits.ToSimUnits(delta)) == null;
    }

    private bool ContinuesLadder()
    {
        // A walkable landing may interrupt one continuous ladder in the mesh.
        // Stay attached only if the very next operation selects that same ladder.
        if (actor.SelectedSecondaryItem is not { } ladder || !SameItem(ladder.ID)) return false;
        for (int i = Progress.Node; i < route.Length; i++)
        {
            var n = route[i].Node;
            if (route[i].Point.Vessel != ladder.Submarine ||
                Math.Abs(route[i].Point.Local.X - ladder.Position.X) > profile.GroundedSize.X) return false;
            if (n.Interaction is { } op)
                return op.Method == RouteOperation.Ladder && op.ObjectId == ladder.ID;
            if (n.Action is not (RouteAction.Walk or RouteAction.Crouch or RouteAction.Climb)) break;
        }
        return false;
    }

    private Intent? Follow(BoundNode bound, float dt)
    {
        var n = bound.Node;
        var delta = bound.Point.Delta(actor);
        if (actor.IsClimbing && n.Action != RouteAction.Climb)
        {
            if (!ContinuesLadder()) return Leave(bound.Point, dt);
            n = n with { Action = RouteAction.Climb };
        }
        if (profile.CanDescendShaft && n.Action == RouteAction.Drop && (n.Tags & RouteTag.Climb) != 0)
        {
            // Shaft samples are mesh heights. A horizontal pet can already be
            // below several of them on entry. Keep dropping to the lower lip.
            if (delta.Y >= -6 && Math.Abs(delta.X) <= 24) return null;
            return Move(delta,RouteAction.Drop,dt);
        }
        if (n.Action == RouteAction.Drop && n.DropPlatformId is ushort platform &&
            actor.AnimController is HumanoidAnimController human && !human.InWater)
            return FollowPlatformDrop(n,delta,human,platform,dt);
        if (n.Action == RouteAction.Climb && !actor.IsClimbing)
            return Replan("Lost ladder");
        if (delta.LengthSquared() <= 18 * 18 ||
            (n.Action == RouteAction.Climb && Math.Abs(delta.Y) <= 12) ||
            (n.Action is RouteAction.Walk or RouteAction.Stairs or RouteAction.Crouch &&
             Math.Abs(delta.X) < 12 && Math.Abs(delta.Y) < 55)) return null;
        climbStep = bound.Node.Action == RouteAction.Climb;
        return Move(delta, n.Action, dt);
    }

    private Intent? FollowPlatformDrop(RouteNode node, Vector2 delta, HumanoidAnimController anim,
        ushort id, float dt)
    {
        if (Entity.FindEntityByID(id) is not Structure { Removed:false, IsDisabled:false, IsPlatform:true } platform ||
            platform.Submarine != actor.Submarine || releasingPlatform != null && releasingPlatform != platform)
            return Replan("Drop platform changed");
        if (releasingPlatform != null)
        {
            if (delta.Y > 32) return Replan("Missed platform landing");
            if (anim.OnGround && anim.floorFixture?.Body.UserData != platform && Math.Abs(delta.Y) < 24 &&
                (node.HullId == null || actor.CurrentHull?.ID == node.HullId)) return null;
            // Restore collisions as soon as the feet clear the departure platform.
            if (anim.GetColliderBottom().Y < ConvertUnits.ToSimUnits(platform.Rect.Y-16))
            {
                if ((operating += dt) > 2) return Replan("Platform landing timeout");
                return Stop;
            }
        }
        else
        {
            if (!anim.OnGround || anim.floorFixture?.Body.UserData != platform || Math.Abs(delta.X) > 12)
            {
                if ((operating += dt) > 2) return Replan("Drop platform unavailable");
                return Move(new(delta.X,0),RouteAction.Walk,dt);
            }
            float speed = Math.Max(0,-anim.Collider.LinearVelocity.Y);
            float gravity = Math.Max(.01f,-GameMain.World.Gravity.Y);
            bool oneWay = (node.Tags & (RouteTag.Platform | RouteTag.Floor)) == RouteTag.Platform;
            if (delta.Y >= -1 || node.ForcedDrop && !AllowForcedDrops ||
                !node.ForcedDrop && -delta.Y > SafeDropHeight(anim.ImpactTolerance,gravity,speed,oneWay))
                return Replan("Unsafe platform landing");
            float flight = MathF.Sqrt(2*ConvertUnits.ToSimUnits(-delta.Y)/gravity);
            if (speed >= anim.ImpactTolerance/3 ||
                Math.Abs(delta.X-ConvertUnits.ToDisplayUnits(anim.Collider.LinearVelocity.X*flight)) > 12)
            {
                if ((operating += dt) > 2) return Replan("Unstable drop approach");
                return Stop;
            }
            releasingPlatform = platform;
            operating = 0;
        }
        return Move(delta,RouteAction.Drop,dt);
    }

    private Intent Move(Vector2 delta, RouteAction action, float dt)
    {
        float distance = delta.Length();
        if (distance < bestDistance - 5)
        {
            bestDistance = distance;
            stalled = 0;
            if (!actor.IsClimbing && (actor.AnimController.OnGround || actor.AnimController.InWater) &&
                destination.Delta(actor).Length() < bestGoalDistance - 32)
            {
                bestGoalDistance = destination.Delta(actor).Length();
                Progress = Progress with { Retries = 0, Reason = null };
            }
        }
        if ((stalled += StallElapsed(dt)) >= 2) return Replan("No movement progress");
        if (actor.IsClimbing)
        {
            Progress = Progress with { State = NavigationState.Climbing };
            return new(version, Motion.Climb, new(0, Math.Sign(delta.Y)), Target: actor.SelectedSecondaryItem?.ID);
        }
        if (actor.AnimController.InWater)
            return new(version, Motion.Swim, delta / Math.Max(32, distance));
        bool crouch = action == RouteAction.Crouch;
        // Stair contact depends on upward input even if the mesh selected a crouched posture.
        float vertical = action == RouteAction.Drop ? -1 : delta.Y > 20 ? 1 :
            action == RouteAction.Stairs && delta.Y < -20 ? -1 : 0;
        var direction = new Vector2(Math.Clamp(delta.X / 32, -1, 1), vertical);
        return new(version, action == RouteAction.Drop ? Motion.Drop : Motion.Walk, direction, Crouch: crouch);
    }

    private Intent Leave(PointOnVessel landing, float dt)
    {
        float shift = actor.AnimController.InWater ? 0 : 20;
        float dy = landing.Delta(actor).Y + shift;
        if (Math.Abs(dy) > 6) return Move(new(0, dy), RouteAction.Climb, dt);
        Progress = Progress with { State = NavigationState.Leaving };
        if ((operating += dt) > 2) return Replan("Unable to leave ladder");
        if (actor.SelectedSecondaryItem is not { } ladder || !LiveItem(ladder.ID)) return Replan("Ladder replaced");
        if (!actor.AnimController.InWater)
        {
            var sim = actor.SimPosition;
            float height = ConvertUnits.ToSimUnits(profile.GroundCenterHeight);
            if (Submarine.CheckVisibility(sim, sim + Vector2.UnitY * height * .65f) != null ||
                Submarine.PickBody(sim - Vector2.UnitY * height * .7f, sim - Vector2.UnitY * height * 1.25f,
                    collisionCategory: Physics.CollisionWall | Physics.CollisionPlatform) == null) return Stop;
        }
        landingPoint = landing;
        landingTime = 0;
        return new(version, Motion.Stop, default, Interaction: Interaction.Release, Target: ladder.ID, Sequence: lastSequence + 1);
    }

    private Intent? Operate(RouteInteraction op, Vector2 delta, float dt)
    {
        var item = TrackedItem(op.ObjectId);
        var movement = actor.IsClimbing ? RouteAction.Climb : RouteAction.Walk;
        if (op.Method == RouteOperation.Ladder)
        {
            if (item.GetComponent<Ladder>() == null || !Usable(item) || !actor.CanClimb) return Replan("Ladder unavailable");
            if (actor.SelectedSecondaryItem == item && actor.IsClimbing) return null;
            if (Math.Abs(delta.X) > 14 || !actor.CanInteractWith(item, checkLinked: false)) return Move(delta, movement, dt);
            if ((operating += dt) > 2) return Replan("Ladder selection failed");
            if (acted || actor.SelectedSecondaryItem == item) return Stop;
        }
        else
        {
            var door = TrackedItem(op.PassageId).GetComponent<Door>();
            if (door?.LinkedGap is not { Removed: false } gap || gap.ConnectedDoor != door ||
                gap.IsDisabled || door.Impassable) return Replan("Invalid passage", op.PassageId);
            if (op.Method == RouteOperation.WaitForDoor)
            {
                if (!DoorWaitEnabled || Progress.Node != route.Length-1 || item != door.Item ||
                    door.IsJammed || door.IsStuck) return Replan("Door wait unavailable",op.PassageId);
                if ((door.IsFullyOpen || door.IsBroken) && gap.Open > .95f)
                    return Replan("Door opened",cleared:true);
                if (actor.IsClimbing ? Math.Abs(delta.Y) > 12 : delta.LengthSquared() > 12*12)
                    return Move(delta,movement,dt);
                Progress = Progress with { State = NavigationState.Operating, Reason = "Waiting for door" };
                return (operating += dt) >= 5 ? Replan("Door wait timeout",op.PassageId) : Stop;
            }
            if ((door.IsFullyOpen || door.IsBroken) && gap.Open > .95f) return null;
            if (!acted && !door.IsOpen)
            {
                if (!Usable(item) || door.IsJammed || door.IsStuck || !Connected(item, door, op.Method))
                    return Replan("Door access denied", op.PassageId);
                // A climber is constrained to the ladder axis. Mesh samples can be on
                // the opposite edge of the ladder, outside the horizontal arrival band.
                bool aligned = actor.IsClimbing ? Math.Abs(delta.Y) <= 20 : delta.LengthSquared() <= 20 * 20;
                if (!aligned) return Move(delta, movement, dt);
                if (!actor.CanInteractWith(item, checkLinked: false))
                {
                    if (actor.IsClimbing)
                    {
                        var toward = item.WorldPosition - actor.WorldPosition;
                        return Move(new(0,toward.Y), movement, dt);
                    }
                    return Move(delta, movement, dt);
                }
            }
            if ((operating += dt) >= 5) return Replan("Door operation timeout", op.PassageId);
            if (acted || door.IsOpen || door.IsBroken) return Stop;
        }
        // Commit acted only once the input prefix has actually handled this operation.
        Progress = Progress with { State = NavigationState.Operating };
        return new(version, Motion.Stop, default, Interaction: Interaction.Select, Target: item.ID, Sequence: lastSequence + 1);
    }

    private bool ValidateInteraction(ushort id)
    {
        if (!Navigating(task.Motion) || intent.Interaction != Interaction.Select) return true;
        if (!SameItem(id) || !Usable(TrackedItem(id)) || Progress.PassageId is not ushort passage || !SameItem(passage))
            return false;
        var op = route[Progress.Node].Node.Interaction!.Value;
        if (op.Method == RouteOperation.Ladder) return actor.CanClimb && actor.SelectedSecondaryItem != TrackedItem(id);
        return TrackedItem(passage).GetComponent<Door>() is
            { IsOpen: false, IsBroken: false, IsJammed: false, IsStuck: false, Impassable: false,
              LinkedGap: { Removed: false, IsDisabled: false } } door &&
            Connected(TrackedItem(id), door, op.Method);
    }

    private bool Connected(Item item, Door door, RouteOperation method)
    {
        if (method == RouteOperation.Manual)
            return door.Item == item && door.HasIntegratedButtons && door.ToggleWhenClicked && door.HasRequiredItems(actor, false);
        if (method is not (RouteOperation.Button or RouteOperation.Controller) || door.Item.Connections == null ||
            item.GetComponent<Controller>() is not { } button || button.IsOutOfPower() || !button.HasRequiredItems(actor, false))
            return false;
        var output = button.IsToggle && button.State ? button.FalseOutput : button.Output;
        if (string.IsNullOrEmpty(output) || output == "0") return false;
        return door.Item.Connections.Any(input => !input.IsOutput && input.Name is "toggle" or "set_state" &&
            !(button.IsToggle && input.Name == "toggle") && input.Recipients.Any(source =>
                source.IsOutput && source.Item == item && source.Name is "signal_out" or "trigger_out"));
    }
}
