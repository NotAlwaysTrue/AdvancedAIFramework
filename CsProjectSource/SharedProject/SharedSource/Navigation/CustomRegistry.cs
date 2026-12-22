using System.Collections.Immutable;
using System.Diagnostics;
using AdvancedAIFramework.API;

namespace AdvancedAIFramework.Navigation;

internal static class CustomProtocol
{
    private static long next;
    internal static long Next() => Interlocked.Increment(ref next);
    internal static bool Valid(string provider, string name, int version) =>
        version > 0 && Part(provider) && Part(name);
    private static bool Part(string s) => s is { Length: > 0 and <= 64 } &&
        s.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-');

    internal static ImmutableArray<K> Keys<K>(ImmutableArray<K> keys,
        Func<K,(string Provider,string Name,int Version)> parts, int limit = int.MaxValue) where K : struct
    {
        if (keys.IsDefaultOrEmpty) return [];
        var set = new HashSet<K>();
        foreach (var key in keys)
        {
            var (provider,name,version) = parts(key);
            if (!Valid(provider,name,version)) throw new ArgumentException("Invalid custom protocol key.");
            if (set.Add(key) && set.Count > limit) throw new ArgumentException("Too many custom keys.");
        }
        return set.OrderBy(k => parts(k).Provider,StringComparer.Ordinal)
            .ThenBy(k => parts(k).Name,StringComparer.Ordinal).ThenBy(k => parts(k).Version).ToImmutableArray();
    }
}

// Readers hold a stable view for a single observation. Handles never retain a provider.
internal sealed class CustomRegistry<K,T>(Action<long>? removed = null) where K : struct where T : class
{
    internal sealed class Entry(K key,T provider)
    {
        internal readonly long Id = CustomProtocol.Next();
        internal readonly T Provider = provider;
        private long lastFault, lastSlow;
        internal void Report(string stage, EventScope scope, long step, long start, bool fault)
        {
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!fault && ms < 5) return;
            ref long last = ref (fault ? ref lastFault : ref lastSlow);
            if (last != 0 && Stopwatch.GetElapsedTime(last).TotalSeconds < 5) return;
            last = Stopwatch.GetTimestamp();
            AgentRuntime.Registry.Log?.Invoke($"AAF {key} registration={Id} binding={scope.Binding} step={step} stage={stage} fault={fault} ms={ms:F2}");
        }
    }

    private sealed class Handle(CustomRegistry<K,T> registry,K key,long id) : IDisposable
    {
        public void Dispose() => registry.Remove(key,id);
    }

    private readonly object gate = new();
    private volatile ImmutableDictionary<K,Entry> entries = ImmutableDictionary<K,Entry>.Empty;
    internal ImmutableDictionary<K,Entry> View => entries;
    internal Entry? Find(K key) => entries.GetValueOrDefault(key);

    internal IDisposable Add(K key,T provider)
    {
        AgentRuntime.Registry.CheckThread();
        ArgumentNullException.ThrowIfNull(provider);
        lock (gate)
        {
            if (entries.ContainsKey(key)) throw new InvalidOperationException("Duplicate custom protocol key.");
            var entry = new Entry(key,provider);
            entries = entries.Add(key,entry);
            return new Handle(this,key,entry.Id);
        }
    }

    private void Remove(K key,long id)
    {
        AgentRuntime.Registry.CheckThread();
        lock (gate)
        {
            if (Find(key)?.Id != id) return;
            entries = entries.Remove(key);
        }
        removed?.Invoke(id);
    }

    internal void Clear()
    {
        lock (gate) entries = ImmutableDictionary<K,Entry>.Empty;
    }
}
