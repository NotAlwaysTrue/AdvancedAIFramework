using Barotrauma;
using Barotrauma.Items.Components;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    // The temporary hull between locked ports may be outside the baked mesh.
    // Repair from the adjacent threshold only after its own door has cleared.
    private NavigationRequest DockRepairStart(NavigationRequest input)
    {
        int i = Progress.Node;
        if (NavigationServices.Current is not Compat.Pfo.QueryService ||
            i <= 0 || i >= route.Length || route[i].Node.Action != RouteAction.Dock ||
            route[i].Point.Vessel == null || actor.Submarine == null ||
            route[i - 1].Node.Action != RouteAction.Door ||
            route[i - 1].Node.Interaction is not { } op || !SameItem(op.PassageId) ||
            actor.AnimController.InWater || !actor.AnimController.OnGround ||
            !CanApproach(route[i]) || route[i].Point.Delta(actor).LengthSquared() > 32 * 32)
            return input;
        var item = TrackedItem(op.PassageId);
        if (item.Submarine != route[i].Point.Vessel ||
            item.GetComponent<Door>() is not { IsFullyOpen: true, Impassable: false,
                LinkedGap: { Removed: false, IsDisabled: false, Open: > 0.95f } })
            return input;
        return input with { Start = route[i].Point.World };
    }

    private ushort? GroundedHull()
    {
        if (usingDock || awaitingSupport || actor.IsClimbing || actor.CurrentHull is not { Removed: false } hull ||
            actor.AnimController is not HumanoidAnimController { OnGround: true, InWater: false, Stairs: null } anim ||
            anim.floorFixture?.Body.UserData is not Structure { StairDirection: Direction.None } floor ||
            floor.Submarine != actor.Submarine || Math.Abs(anim.Collider.LinearVelocity.Y) >= anim.ImpactTolerance / 3)
            return null;
        return hull.ID;
    }

    private bool CheckRoute()
    {
        var service = NavigationServices.Current;
        if (service is not IRouteValidationService validator || service is not INavigationService provider)
        { Replan("Validation service lost"); return false; }
        if (unavailableFrame is long blockedFrame && provider.Frame <= blockedFrame) return false;
        unavailableFrame = null;
        bool WaitForSnapshot()
        {
            safeThrough = Progress.Node-1;
            constraintsUntil = 0;
            unavailableFrame = provider.Frame;
            Progress = Progress with { QueryStatus = NavigationStatus.NotReady, ValidatedFrame = 0 };
            return false;
        }
        var input = new NavigationRequest(profile,actor.WorldPosition,destination.World,denied)
        {
            KeepRoute = true, AllowedDestruction = AllowedDestruction, RequestId = Progress.Request,
            GroundedHullId = GroundedHull(), AllowDoorWait = DoorWaitEnabled
        };
        if (query != null)
        {
            var repaired = query.Read(provider,Key);
            if (repaired == null) return Progress.Node <= safeThrough;
            Retire();
            if (repaired.Status == NavigationStatus.NotReady)
            {
                repaired.Route?.Dispose();
                return WaitForSnapshot();
            }
            if (repaired.Status != NavigationStatus.Success || repaired.DestructionTarget != null ||
                repaired.RequiresDoorWait && (!DoorWaitEnabled || usingDock) ||
                !TryBindNodes(repaired.Nodes,repaired.SubmarineOrigins,false,out var bound))
            {
                repaired.Route?.Dispose();
                Replan("Repair could not reconnect");
                return false;
            }
            // A prefix may have advanced while the repair was running. Never steer back to the submission point.
            if (bound[0].Point.Delta(actor).LengthSquared() > 32 * 32)
            {
                repaired.Route?.Dispose();
                Replan("Repair start passed",cleared:true);
                return false;
            }
            DropRoute();
            routeHandle = repaired.Route;
            passages = repaired.Passages;
            BindConstraints(repaired,provider);
            safeThrough = -1;
            Accept(bound);
            return false;
        }
        if (validation is { IsCompleted:true } done)
        {
            validation = null;
            if (!done.IsCompletedSuccessfully)
            {
                _ = done.Exception;
                Replan("Route validation unavailable");
                return false;
            }
            var result = done.Result;
            if (result.Status == NavigationStatus.NotReady) return WaitForSnapshot();
            if (result.Status != NavigationStatus.Success)
            {
                Replan(result.Reason ?? "Route validation unavailable");
                return false;
            }
            safeThrough = result.SafeThrough;
            constraintsUntil = result.Valid && result.SegmentConstraintsValid && Progress.Node >= validationCursor
                ? validationStarted + .25 : 0;
            Progress = Progress with { ValidatedFrame = result.SnapshotFrame, QueryStatus = result.Status };
            if (!result.Valid)
            {
                if (service is not IRouteRepairService || !service.Capabilities.HasFlag(NavigationCapabilities.Repair) ||
                    Progress.DestructionTarget != null)
                { Replan(result.Reason ?? "Route invalid"); return false; }
                Progress = Progress with { Request = Progress.Request+1, Reason = result.Reason };
                query = new(provider,Key,DockRepairStart(input) with { RequestId = Progress.Request },repair:routeHandle,cursor:Progress.Node);
                return Progress.Node <= safeThrough;
            }
        }
        if (validation == null)
        {
            validationCancel ??= new();
            validationStarted = context.SimulationTime;
            validationCursor = Progress.Node;
            validation = validator.ValidateRouteAsync(routeHandle!,Progress.Node,input,validationCancel.Token);
        }
        return Progress.Node <= safeThrough;
    }
}
