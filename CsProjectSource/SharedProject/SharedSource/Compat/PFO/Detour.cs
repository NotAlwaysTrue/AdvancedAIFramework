using AdvancedAIFramework.Navigation;
using Microsoft.Xna.Framework;


namespace AdvancedAIFramework.Compat.Pfo;

internal sealed class Detour(IReadOnlyList<MeshFace> mesh, ushort denied)
{
    private readonly Dictionary<long, MeshFace> faces = mesh.ToDictionary(f => f.FaceId);

    public bool Allows(IReadOnlyList<RouteNode> path)
    {
        for (int i = 0; i < path.Count; i++)
        {
            var n = path[i];
            if (n.Interaction?.PassageId == denied || !faces.ContainsKey(n.FaceId)) return false;
            if (i == 0) continue;
            var prev = faces[path[i - 1].FaceId];
            // An already open gate carries no interaction on the path. Also check the actual mesh transition.
            if (prev.Edges.Any(e => e.ToFaceId == n.FaceId && e.PassageId == denied)) return false;
        }
        return true;
    }

    public static bool Connected(RouteNode a, RouteNode b)
    {
        const RouteTag layers = RouteTag.Exterior | RouteTag.Terrain | RouteTag.Sea;
        if (a.SubmarineId != b.SubmarineId || a.HullId != b.HullId || (a.Tags & layers) != (b.Tags & layers))
            return false;
        // Terrain has no owner ID. Two moving surfaces can overlap at the same world point.
        if ((a.Tags & RouteTag.Terrain) != 0 && a.FaceId != b.FaceId) return false;
        return Vector2.DistanceSquared(a.Position, b.Position) < 0.01f;
    }

    public IEnumerable<Vector2> Candidates(long source, Vector2 start, Vector2 end)
    {
        if (!faces.TryGetValue(source, out var origin)) return [];
        var visited = new HashSet<long> { source };
        var queue = new Queue<MeshFace>();
        var candidates = new List<(ushort? Room, Vector2 Point)>();
        queue.Enqueue(origin);
        while (queue.TryDequeue(out var face))
        {
            foreach (var edge in face.Edges)
            {
                if (!edge.Traversable || edge.PassageId == denied || edge.InteractionPassage == denied ||
                    !faces.TryGetValue(edge.ToFaceId, out var next) || !next.Traversable ||
                    next.SubmarineId != origin.SubmarineId || !visited.Add(next.FaceId)) continue;
                queue.Enqueue(next);
                if ((next.Tags & (RouteTag.Walk | RouteTag.Swim)) == 0) continue;
                var point = (next.A + next.B + next.C) / 3;
                if (Vector2.DistanceSquared(point, start) > 64 * 64 && Vector2.DistanceSquared(point, end) > 64 * 64)
                    candidates.Add((next.HullId, point));
            }
        }
        // Sample a different room first, including routes that initially lead away from the goal.
        return candidates.OrderBy(c => c.Room == origin.HullId)
            .ThenBy(c => Vector2.Distance(c.Point, start) + Vector2.Distance(c.Point, end))
            .GroupBy(c => c.Room).SelectMany(group => group.Take(2)).Take(8).Select(c => c.Point);
    }
}
