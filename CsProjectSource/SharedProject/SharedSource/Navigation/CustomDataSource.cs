using System.Collections.Immutable;
using System.Diagnostics;
using Entry = AdvancedAIFramework.Navigation.CustomDataSnapshot.Entry;

namespace AdvancedAIFramework.Navigation;

public abstract class CustomDataSource
{
    internal static readonly CustomRegistry<CustomDataKey,CustomDataSource> Registry = new();
    public abstract CustomDataValue Read(in CustomDataContext context);
    public static IDisposable Register(CustomDataKey key,CustomDataSource source)
    {
        if (!CustomProtocol.Valid(key.Provider,key.Name,key.Version))
            throw new ArgumentException("Invalid custom data key.",nameof(key));
        return Registry.Add(key,source);
    }

    internal static bool Capture(ImmutableArray<CustomDataKey> keys, in CustomDataContext context,
        long firstStep,bool available,Func<bool> current,out CustomDataSnapshot result)
    {
        result = default;
        if (keys.IsDefaultOrEmpty) return true;
        var view = Registry.View;
        var entries = new Entry[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            if (!available) { entries[i] = new(key,CustomDataStatus.Unavailable,default); continue; }
            if (!view.TryGetValue(key,out var source) || Registry.Find(key) != source)
            {
                entries[i] = new(key,CustomDataStatus.Missing,default);
                continue;
            }
            long start = Stopwatch.GetTimestamp();
            try
            {
                var value = source.Provider.Read(context).Freeze(context,firstStep);
                entries[i] = new(key,value.Kind == CustomDataValue.Type.None
                    ? CustomDataStatus.Unavailable : CustomDataStatus.Ready,value);
            }
            catch (Exception) { entries[i] = new(key,CustomDataStatus.Faulted,default); }
            source.Report("Read",context.Scope,context.SimulationStep,start,entries[i].Status == CustomDataStatus.Faulted);
            if (!current()) return false;
        }
        // A later callback may have removed an earlier key.
        if (available && view != Registry.View)
            for (int i = 0; i < keys.Length; i++)
                if (Registry.Find(keys[i]) != view.GetValueOrDefault(keys[i]))
                    entries[i] = new(keys[i],CustomDataStatus.Missing,default);
        result = new(context.SimulationStep,entries);
        return true;
    }
}
