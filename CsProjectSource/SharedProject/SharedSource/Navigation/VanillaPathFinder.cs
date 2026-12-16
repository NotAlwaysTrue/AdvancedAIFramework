using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System.Collections.Immutable;

namespace AdvancedAIFramework.Navigation;

internal sealed class VanillaPathFinder(long round)
{
    private PathFinder? finder;
    private long built;

    private PathFinder Graph(long frame)
    {
        if (finder != null && built == frame) return finder;
        var points = WayPoint.WayPointList.FindAll(w => !w.Removed && w.SpawnType == SpawnType.Path);
        // PathFinder subscribes to each waypoint in its constructor. This graph only serves
        // the current simulation update and must never retain subscriptions or change vanilla AI paths.
        var previous = points.Select(w => w.OnLinksChanged).ToArray();
        try { finder = new PathFinder(points, isCharacter: true); }
        finally
        {
            for (int i = 0; i < points.Count; i++) points[i].OnLinksChanged = previous[i];
        }
        built = frame;
        return finder;
    }

    internal NavigationResult Search(NavigationRequest request, long submitted, long frame)
    {
        NavigationResult Failed(NavigationStatus status) => new(status, round, submitted, frame);
        Submarine? host = null;
        if (request.StartFrame is { } a)
        {
            if (Entity.FindEntityByID(a.Id) is not Submarine { Removed: false } source)
                return Failed(NavigationStatus.InvalidInput);
            request = request with { Start = a.Local + source.Position };
            host = source;
        }
        if (request.EndFrame is { } b)
        {
            if (Entity.FindEntityByID(b.Id) is not Submarine { Removed: false } destination)
                return Failed(NavigationStatus.InvalidInput);
            request = request with { End = b.Local + destination.Position };
        }
        var p = request.Profile;
        if (!float.IsFinite(request.Start.LengthSquared()) || !float.IsFinite(request.End.LengthSquared()) ||
            (!p.CanWalk && !p.CanSwim) || (p.CanWalk && !Sized(p.GroundedSize)) ||
            (p.CanSwim && !Sized(p.SwimSize))) return Failed(NavigationStatus.InvalidInput);
        if (request.DeniedPassage.HasValue && frame <= request.DeniedFrame) return Failed(NavigationStatus.NotReady);
        var start = Hull.FindHull(request.Start);
        var end = Hull.FindHull(request.End);
        var sub = host ?? start?.Submarine;
        var offset = sub?.Position ?? Vector2.Zero;
        var graph = Graph(frame);
        graph.InsideSubmarine = sub != null && !sub.Info.IsRuin;
        graph.ApplyPenaltyToOutsideNodes = sub != null && end != null;
        graph.GetSingleNodePenalty = node =>
        {
            var w = node.Waypoint;
            if (w.Removed || !w.IsTraversable || w.IsInWater && !p.CanSwim ||
                !w.IsInWater && !p.CanWalk || node.IsBlocked()) return null;
            if (w.ConnectedDoor is not { } door) return 0;
            if (request.DeniedPassage == door.Item.ID || door.Impassable) return null;
            if (door.IsFullyOpen || door.IsBroken) return 0;
            return p.CanInteract && p.InteractionRange > 0 && !door.IsStuck && !door.IsJammed &&
                (!door.HasIntegratedButtons || !door.Item.NonInteractable) ? 1 : null;
        };
        graph.GetNodePenalty = (from, to) =>
        {
            var delta = to.Waypoint.WorldPosition - from.Waypoint.WorldPosition;
            if (delta.Y > 55 && delta.Y > Math.Abs(delta.X) &&
                from.Waypoint.Stairs == null && to.Waypoint.Stairs == null &&
                !to.Waypoint.IsInWater && (!p.CanClimb || !p.CanInteract)) return null;
            return graph.GetSingleNodePenalty(to);
        };
        var path = graph.FindPath(ConvertUnits.ToSimUnits(request.Start - offset),
            ConvertUnits.ToSimUnits(request.End - offset), sub, "AAF",
            minGapSize: p.CanWalk ? p.GroundedSize.X : p.SwimSize.X,
            startNodeFilter: n => n.Waypoint.CurrentHull == start,
            endNodeFilter: n => n.Waypoint.CurrentHull == end, startHull: start);
        if (path.Unreachable || path.Nodes.Count == 0)
            return Failed(request.DeniedPassage.HasValue ? NavigationStatus.Denied : NavigationStatus.Unreachable);
        if (!RouteInterpreters.TryInterpret<IReadOnlyList<WayPoint>>(request, path.Nodes, out var nodes))
            return Failed(NavigationStatus.Unreachable);
        float cost = 0;
        Vector2 position = request.Start;
        foreach (var n in nodes)
        {
            cost += Vector2.Distance(position, n.Position);
            position = n.Position;
        }
        if (!float.IsFinite(cost)) return Failed(NavigationStatus.InvalidInput);
        return new(NavigationStatus.Success, round, submitted, frame, cost, position)
        {
            Nodes = nodes,
            SubmarineOrigins = request.StartFrame != null || request.EndFrame != null
                ? Submarine.Loaded.ToImmutableDictionary(s => s.ID, s => s.Position) : null
        };
    }

    private static bool Sized(Vector2 size) => size.X > 0 && size.Y > 0 && float.IsFinite(size.LengthSquared());
}
