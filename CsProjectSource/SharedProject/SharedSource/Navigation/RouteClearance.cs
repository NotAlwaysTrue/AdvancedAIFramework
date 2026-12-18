using Barotrauma;
using Barotrauma.Items.Components;

namespace AdvancedAIFramework.Navigation;

public enum ClearanceResult { Denied, Working, Cleared }

public sealed partial class CharacterAgent
{
    /// <summary>Runs once per authorized control tick at the working position. The handler must
    /// verify live line of sight, tool, supplies, target and permissions before applying an action.</summary>
    public Func<AICharacter, NavigationDestructionTarget, float, ClearanceResult>? ClearObstacle { get; init; }

    private Dictionary<ushort, Structure>? walls;
    private long obstacleVersion;
    private PointOnVessel aim;
    private Dictionary<(NavigationDestruction, ushort?), float>? clearanceTimes;

    // A partial route cannot prove a complete interior docking transfer.
    private NavigationDestruction AllowedDestruction =>
        task.Motion == Motion.Navigate && !usingDock && profile.CanInteract && ClearObstacle != null
            ? Destination.AllowedDestruction & (AvailableTools?.Invoke() ?? NavigationDestruction.All)
            : NavigationDestruction.None;

    private bool BindObstacle(NavigationDestructionTarget obstacle, NavigationResult result)
    {
        if (!obstacle.ValidFor(AllowedDestruction, denied) || result.Point != result.Nodes[^1].Position)
            return false;
        Submarine? vessel = null;
        if (obstacle.EntityId is ushort id)
        {
            if (id == Destination.ItemId || id == target?.ID) return false;
            if (obstacle.Kind == NavigationDestruction.Wall)
            {
                if (walls == null || !walls.TryGetValue(id, out var wall) || wall.Removed ||
                    Entity.FindEntityByID(id) != wall || obstacle.Section >= wall.SectionCount) return false;
                vessel = wall.Submarine;
            }
            else
            {
                if (!SameItem(id)) return false;
                var item = candidates[id].Item;
                if ((item.GetComponent<Door>() != null) != (obstacle.Kind == NavigationDestruction.Door)) return false;
                vessel = item.Submarine;
            }
        }
        if (!TryBindPoint(obstacle.AimPoint, vessel?.ID, result.SubmarineOrigins, out aim)) return false;
        obstacleVersion = NavigationServices.Version;
        Progress = Progress with { DestructionTarget = obstacle, Arrived = false };
        return true;
    }

    private bool AtWorkPoint => aim.Valid && !actor.IsClimbing && route[^1].Point.Valid &&
        route[^1].Point.Delta(actor).LengthSquared() <= 32*32;

    private Intent PrepareClearance(float dt)
    {
        if (!AtWorkPoint) return Replan("Displaced from working position");
        // Keep the same allowance across retries and multiple sections of one wall.
        var obstacle = Progress.DestructionTarget!;
        var key = (obstacle.Kind, obstacle.EntityId);
        clearanceTimes ??= new();
        float elapsed = clearanceTimes.GetValueOrDefault(key) + dt;
        if (elapsed > 20) return Fail("Obstacle clearance timeout");
        clearanceTimes[key] = elapsed;
        Progress = Progress with { State = NavigationState.Clearing, Arrived = false };
        return Stop with { Crouch = route[^1].Node.Action == RouteAction.Crouch };
    }

    internal static bool MayWork(long version,long current,bool contact,bool interactive,
        NavigationDestructionTarget obstacle,NavigationDestruction allowed,System.Collections.Immutable.ImmutableArray<ushort> denied) =>
        version == current && contact && interactive && obstacle.ValidFor(allowed,denied);

    private void ApplyClearance(float dt)
    {
        var obstacle = Progress.DestructionTarget!;
        if (!MayWork(obstacleVersion,NavigationServices.Version,AtWorkPoint,actor.CanInteract,
            obstacle,AllowedDestruction,denied))
        {
            Replan("Clearance authorization changed");
            return;
        }
        if (obstacle.EntityId is ushort id)
        {
            if (obstacle.Kind == NavigationDestruction.Wall)
            {
                var wall = walls![id];
                if (wall.Removed || Entity.FindEntityByID(id) != wall || wall.Submarine != aim.Vessel ||
                    wall.IsDisabled || wall.Indestructible || wall.Submarine?.GodMode == true || wall.Prefab.MinHealth > 0 ||
                    obstacle.Section is not int section || section >= wall.SectionCount ||
                    wall.Sections[section].NoPhysicsBody || wall.SectionBodyDisabled(section))
                {
                    Replan("Wall changed");
                    return;
                }
            }
            else
            {
                var item = candidates[id].Item;
                if (!SameItem(id) || !Usable(item) || !item.IsInteractable(actor) || item.Indestructible ||
                    item.InvulnerableToDamage || !item.Prefab.DamagedByRepairTools || item.Submarine?.GodMode == true ||
                    obstacle.Kind == NavigationDestruction.Door && item.GetComponent<Door>() is not
                        { IsFullyClosed: true, IsBroken: false, Impassable: false, LinkedGap: { Removed: false, IsDisabled: false } })
                {
                    Replan("Obstacle changed");
                    return;
                }
            }
        }
        if (obstacle.AimPoint != aim.World)
        {
            obstacle = obstacle with { AimPoint = aim.World };
            Progress = Progress with { DestructionTarget = obstacle };
        }
        var result = ClearObstacle!(actor, obstacle, dt);
        if (!CanWrite) return;
        Report(ActionKind.Clearance,Progress.Request,result switch
        {
            ClearanceResult.Working => ActionStage.Working,
            ClearanceResult.Cleared => ActionStage.Completed,
            _ => ActionStage.Rejected
        },obstacle.EntityId);
        if (result == ClearanceResult.Working) return;
        if (result == ClearanceResult.Cleared) Replan("Obstacle cleared", cleared: true);
        else if (obstacle.Kind == NavigationDestruction.Door) Replan("Clearance denied", obstacle.EntityId);
        else Fail("Clearance denied");
    }
}
