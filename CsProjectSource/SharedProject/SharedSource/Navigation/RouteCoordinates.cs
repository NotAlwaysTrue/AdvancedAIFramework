using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System.Collections.Immutable;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    // Keep entity references on the simulation thread. A null vessel denotes the world.
    private readonly record struct PointOnVessel(Submarine? Vessel, Vector2 Local)
    {
        internal static PointOnVessel FromWorld(Vector2 world, Submarine? vessel) =>
            new(vessel, world - (vessel?.Position ?? default));
        internal Vector2 World => Local + (Vessel?.Position ?? default);
        internal bool Valid => Vessel == null || !Vessel.Removed &&
            ReferenceEquals(Entity.FindEntityByID(Vessel.ID), Vessel);
        internal (ushort, Vector2)? Frame => Vessel == null ? null : (Vessel.ID, Local);

        internal Vector2 Delta(Character actor)
        {
            if (actor.Submarine == Vessel) return Local - actor.Position;
            var target = Submarine.GetRelativeSimPosition(ConvertUnits.ToSimUnits(Local), actor.Submarine, Vessel);
            return ConvertUnits.ToDisplayUnits(target - actor.SimPosition);
        }
    }

    private readonly record struct BoundNode(RouteNode Node, PointOnVessel Point, PointOnVessel Approach);
    private readonly record struct ItemLocation(Item Item, PointOnVessel Point)
    {
        internal ItemLocation(Item item) : this(item, new(item.Submarine, item.Position)) { }
        internal bool Matches(ushort id) => !Item.Removed && ReferenceEquals(Entity.FindEntityByID(id), Item) &&
            Item.ParentInventory == null && Point.Valid && Item.Submarine == Point.Vessel &&
            Vector2.DistanceSquared(Item.Position, Point.Local) < 1;
    }

    private PointOnVessel? configured;
    private PointOnVessel destination, landingPoint;
    private bool usingDock;
    private Vector2 observedGoal;
    private readonly Dictionary<ushort, (Submarine Vessel, Vector2 Origin)> vessels = new();

    private void CaptureVessels()
    {
        vessels.Clear();
        foreach (var sub in Submarine.Loaded)
            if (!sub.Removed) vessels[sub.ID] = (sub, sub.Position);
    }

    private bool TryBindPoint(Vector2 world, ushort? id, ImmutableDictionary<ushort, Vector2>? origins, out PointOnVessel point)
    {
        point = new(null, world);
        if (!float.IsFinite(world.LengthSquared())) return false;
        if (id is not ushort key) return true;
        if (!vessels.TryGetValue(key, out var entry)) return false;
        var origin = entry.Origin;
        if (origins != null && !origins.TryGetValue(key, out origin)) return false;
        point = new(entry.Vessel, world - origin);
        return point.Valid && float.IsFinite(point.Local.LengthSquared());
    }

    private bool TryBindNodes(ImmutableArray<RouteNode> nodes, ImmutableDictionary<ushort, Vector2>? origins,
        bool supplied, out ImmutableArray<BoundNode> bound)
    {
        bound = [];
        var builder = ImmutableArray.CreateBuilder<BoundNode>(nodes.Length);
        foreach (var node in nodes)
        {
            var id = node.SubmarineId;
            if (id == null && node.HullId is ushort hullId)
            {
                if (Entity.FindEntityByID(hullId) is not Hull { Removed: false } hull) return false;
                id = hull.Submarine?.ID;
            }
            if (supplied && id == null && (node.Tags & (RouteTag.Sea | RouteTag.Exterior | RouteTag.Terrain)) == 0)
                id = Hull.FindHull(node.Position, actor.CurrentHull)?.Submarine?.ID;
            // A fixed world endpoint may temporarily sit inside a moving hull.
            if (!supplied && destination.Vessel == null && node.Position == destination.Local &&
                node.Interaction == null) id = null;
            if (!TryBindPoint(node.Position, id, origins, out var point)) return false;
            PointOnVessel approach = default;
            if (node.Interaction is { } op)
            {
                if (Entity.FindEntityByID(op.ObjectId) is not Item item ||
                    !TryBindPoint(op.Position, item.Submarine?.ID, origins, out approach)) return false;
            }
            builder.Add(new(node with { SubmarineId = id }, point, approach));
        }
        bound = builder.MoveToImmutable();
        return true;
    }

    // A policy may echo the observed world position. Keep the command identity stable as the vessel moves.
    private Intent Canonical(Intent action)
    {
        if (action.Motion == Motion.FollowPath) return action with { Goal = new NavigationGoal(goal, version) };
        if (configured.HasValue && action.Goal is { WorldFixed: false, SubmarineId: null } g &&
            g.Position == observedGoal && (g.ItemId == null || g.ItemId == target?.ID))
            return action with { Goal = g with { Position = goal } };
        return action;
    }

    private bool BindDestination(NavigationGoal g)
    {
        if (g.SubmarineId is ushort id)
        {
            if (Entity.FindEntityByID(id) is not Submarine sub) return false;
            destination = new(sub, g.Position);
        }
        else if (g.WorldFixed) destination = new(null, g.Position);
        else if (configured is { } point && g.Position == goal && (g.ItemId == null || g.ItemId == target?.ID))
            destination = point;
        else if (g.ItemId is ushort itemId && tracked.TryGetValue(itemId, out var station))
        {
            if (!station.Location.Matches(itemId)) return false;
            destination = g.Position == station.World ? station.Location.Point :
                PointOnVessel.FromWorld(g.Position, station.Location.Item.Submarine);
        }
        else destination = PointOnVessel.FromWorld(g.Position, Hull.FindHull(g.Position, actor.CurrentHull)?.Submarine);
        if (!destination.Valid) return false;
        usingDock = destination.Vessel is { } other && actor.Submarine is { } current &&
            current != other && current.IsConnectedTo(other);
        return true;
    }

    private bool StationValid => destination.Valid && (task.Goal?.ItemId is not ushort id ||
        LiveItem(id) && Usable(TrackedItem(id)) && TrackedItem(id).Submarine == destination.Vessel &&
        Vector2.DistanceSquared(TrackedItem(id).Position, destination.Local) <= 1);

    private bool CanApproach(BoundNode n)
    {
        if (!n.Point.Valid || !n.Approach.Valid) return false;
        if (n.Node.MatchesSubmarine(actor.Submarine?.ID)) return true;
        // Vanilla steers towards the next waypoint before the ragdoll changes frames at a gap.
        if (actor.Submarine is { } current)
            return (n.Node.Tags & RouteTag.Exterior) == 0 && current.IsConnectedTo(n.Point.Vessel!);
        return actor.AnimController.InWater && (n.Node.Tags & RouteTag.Exterior) == 0;
    }
}
