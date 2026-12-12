
namespace Atheriz.Core.Utils;

// Shortest-hop pathfinding
public static class Pathfind
{
    private static List<Node> GetPath(PathNode currentNode)
    {
        List<Node> path = [];
        var current = currentNode;
        while (current is not null)
        {
            path.Add(current.Position);
            current = current.Parent;
        }
        path.Reverse();
        return path;
    }

    // Shared NodeLock snapshot + resolve core for both GetLinkNodes variants.
    // Door filtering stays on the caller path — the two variants filter
    // differently, so only the snapshot + resolve is shared.
    private static List<NodeLink> SnapshotLinks(Node node)
    {
        node.NodeLock.EnterReadLock();
        try { return node.Links is not null ? new List<NodeLink>(node.Links) : []; }
        finally { node.NodeLock.ExitReadLock(); }
    }

    // Shared override-or-global-or-50000 cap resolution for AStar + FindPath.
    private static int ResolveMaxIterations(int? maxIterationsOverride)
    {
        if (maxIterationsOverride.HasValue) return maxIterationsOverride.Value;
        try { return AtherizSettings.Global.MaxAstarIterations; }
        catch { return 50000; }
    }

    private static List<Node> GetLinkNodes(Node node, NodeHandler handler)
    {
        var links = SnapshotLinks(node);
        List<Node> result = [];
        foreach (var l in links)
        {
            var n = handler.GetNode(l.Coord);
            if (n is not null) result.Add(n);
        }
        return result;
    }

    private static List<Node> GetLinkNodesCaller(Node node, NodeHandler handler, GameObject? caller)
    {
        var links = SnapshotLinks(node);
        if (links.Count == 0) return [];
        var doors = handler.GetDoors(node.Coord);
        List<Node> result = [];
        foreach (var l in links)
        {
            if (doors is not null)
            {
                if (doors.TryGetValue(l.Name, out var d) && d is not null)
                {
                    bool closed, locked;
                    try
                    {
                        d.Lock.EnterReadLock();
                        try { closed = d.Closed; locked = d.Locked; }
                        finally { d.Lock.ExitReadLock(); }
                    }
                    catch { closed = d.Closed; locked = d.Locked; }
                    if (closed)
                    {
                        if (locked && !d.Access(caller, "unlock")) continue;
                        if (!d.Access(caller, "open")) continue;
                    }
                }
            }
            var n = handler.GetNode(l.Coord);
            if (n is not null) result.Add(n);
        }
        return result;
    }

    public static (bool Found, List<Node> Path, List<Coord> ClosedSet) AStar(Node start, Node end, GameObject? caller = null, NodeHandler? handler = null, int? maxIterationsOverride = null)
    {
        List<Coord> visited = [];
        handler ??= NodeHandler.GetCurrent();
        if (handler is null || !ReferenceEquals(handler.GetNode(start.Coord), start))
            return (false, [], visited);
        var path = Search(start, end, caller, handler, maxIterationsOverride, visited);
        return (path is not null, path ?? [], visited);
    }

    private static List<Node>? Search(Node start, Node end, GameObject? caller, NodeHandler handler,
        int? maxIterationsOverride, List<Coord>? visited = null)
    {
        // All exits cost one hop. Coordinate distance can overestimate the
        // remaining cost because an exit can connect distant rooms.
        Queue<PathNode> frontier = new();
        HashSet<Coord> seen = [start.Coord];
        int count = 0;
        int maxIterations = ResolveMaxIterations(maxIterationsOverride);
        frontier.Enqueue(new PathNode(null, start));
        while (frontier.TryDequeue(out var current))
        {
            var position = current.Position;
            count++;
            visited?.Add(position.Coord);
            if (position.Coord.Equals(end.Coord))
                return GetPath(current);
            if (count > maxIterations)
                break;

            var neighbors = caller is null ? GetLinkNodes(position, handler) : GetLinkNodesCaller(position, handler, caller);
            foreach (var neighbor in neighbors)
                if (seen.Add(neighbor.Coord))
                    frontier.Enqueue(new PathNode(current, neighbor));
        }
        return null;
    }

    public static List<Coord>? FindPath(Coord start, Coord goal, NodeHandler handler, int? maxIterations = null)
        => FindPath(start, goal, handler, null, maxIterations);

    // Overload with caller for door-aware pathfind — preserves pathfind.py:39 caller param
    public static List<Coord>? FindPath(Coord start, Coord goal, NodeHandler handler, GameObject? caller, int? maxIterations = null)
    {
        var nh = handler ?? NodeHandler.GetCurrent();
        if (nh is null) return null;
        var s = nh.GetNode(start);
        var e = nh.GetNode(goal);
        if (s is null || e is null) return null;
        return Search(s, e, caller, nh, maxIterations)?.Select(n => n.Coord).ToList();
    }

    // Neighbor listing shares AStar's caller dispatch (blind for
    // caller=None, door-aware otherwise) so the two never diverge.
    public static List<Coord> GetNeighbors(Coord c, NodeHandler? handler = null, GameObject? caller = null)
    {
        var nh = handler ?? NodeHandler.GetCurrent();
        if (nh is null) return [];
        var node = nh.GetNode(c);
        if (node is null) return [];
        var neighbors = caller is null
            ? GetLinkNodes(node, nh)
            : GetLinkNodesCaller(node, nh, caller);
        return neighbors.Select(n => n.Coord).ToList();
    }

    // ClosedSet lists the coordinates visited by the search
}
