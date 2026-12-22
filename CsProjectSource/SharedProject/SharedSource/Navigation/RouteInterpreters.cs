using System.Collections.Immutable;

namespace AdvancedAIFramework.Navigation;

/// <summary>Interpret the supplied path on the simulation thread without changing any game state.</summary>
public interface IRouteInterpreter<in TPath>
{
    bool TryInterpret(NavigationRequest request, TPath path, out ImmutableArray<RouteNode> nodes);
}

public static class RouteInterpreters
{
    private sealed class Entry(Type type, object interpreter, int priority) : IDisposable
    {
        internal readonly Type Type = type;
        internal readonly object Interpreter = interpreter;
        internal readonly int Priority = priority;
        internal volatile bool Removed;
        public void Dispose()
        {
            lock (Gate)
            {
                Removed = true;
                entries = entries.Remove(this);
            }
        }
    }

    private static readonly object Gate = new();
    private static ImmutableArray<Entry> entries = [];
    private static object? builtIn;
    private static int thread;
    [ThreadStatic] private static bool interpreting;

    internal static void Begin(object interpreter) => builtIn = interpreter;
    internal static void Tick() => Volatile.Write(ref thread, Environment.CurrentManagedThreadId);
    internal static void End()
    {
        Volatile.Write(ref thread, 0);
        builtIn = null;
    }
    internal static void Clear()
    {
        End();
        lock (Gate)
        {
            foreach (var entry in entries) entry.Removed = true;
            entries = [];
        }
    }

    /// <summary>Exact TPath dispatch. Higher priorities go first, then earlier registrations. Dispose on unload.</summary>
    public static IDisposable Register<TPath>(IRouteInterpreter<TPath> interpreter, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(interpreter);
        var entry = new Entry(typeof(TPath), interpreter, priority);
        lock (Gate)
        {
            int index = 0;
            while (index < entries.Length && entries[index].Priority >= priority) index++;
            entries = entries.Insert(index, entry);
        }
        return entry;
    }

    private static bool Valid(ImmutableArray<RouteNode> nodes)
    {
        if (nodes.IsDefaultOrEmpty) return false;
        foreach (var n in nodes)
        {
            if (!float.IsFinite(n.Position.LengthSquared()) || !float.IsFinite(n.Cost) || n.Cost < 0 ||
                !Enum.IsDefined(n.Action)) return false;
            if (n.Interaction is { } op && (op.Method == RouteOperation.None || !Enum.IsDefined(op.Method) ||
                !float.IsFinite(op.Position.LengthSquared()) || op.ObjectId == 0 || op.PassageId == 0)) return false;
        }
        return true;
    }

    private static bool Try<TPath>(IRouteInterpreter<TPath> interpreter, NavigationRequest request,
        TPath path, out ImmutableArray<RouteNode> nodes)
    {
        try
        {
            if (interpreter.TryInterpret(request, path, out nodes) && Valid(nodes)) return true;
        }
        catch (Exception) { /* An optional interpreter may decline by throwing. */ }
        nodes = [];
        return false;
    }

    public static bool TryInterpretDefault<TPath>(NavigationRequest request, TPath path, out ImmutableArray<RouteNode> nodes)
    {
        nodes = [];
        return path != null && Environment.CurrentManagedThreadId == Volatile.Read(ref thread) &&
            builtIn is IRouteInterpreter<TPath> interpreter && Try(interpreter, request, path, out nodes);
    }

    public static bool TryInterpret<TPath>(NavigationRequest request, TPath path, out ImmutableArray<RouteNode> nodes)
        => TryInterpret(request,path,out nodes,out _);

    internal static bool TryInterpret<TPath>(NavigationRequest request, TPath path, out ImmutableArray<RouteNode> nodes,
        out bool usedDefault)
    {
        usedDefault = false;
        nodes = [];
        if (interpreting || path == null || Environment.CurrentManagedThreadId != Volatile.Read(ref thread)) return false;
        ImmutableArray<Entry> snapshot;
        lock (Gate) snapshot = entries;
        interpreting = true;
        try
        {
            foreach (var entry in snapshot)
                if (!entry.Removed && entry.Type == typeof(TPath) &&
                    Try((IRouteInterpreter<TPath>)entry.Interpreter, request, path, out nodes)) return true;
            usedDefault = true;
            return TryInterpretDefault(request, path, out nodes);
        }
        finally { interpreting = false; }
    }
}
