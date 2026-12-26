using System.Collections.Immutable;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public enum VanillaCombatState { Disabled, Unsupported, Deferred, Watching, Active, Faulted }
public enum ActionStage { Requested, Attempted, Working, Completed, Rejected, Interrupted, Failed }
public enum ActionKind { Navigation, Interaction, Clearance, Task }
public readonly record struct EventScope(long Round,long Binding,long Episode);
public readonly record struct EventCursor(EventScope Scope,long Sequence);
public readonly record struct RecordedEvent<T>(long Sequence,T Value);
public sealed record EventPage<T>(ImmutableArray<RecordedEvent<T>> Events,EventCursor Next,long Earliest,
    long? MissingFrom,long? MissingThrough,bool ScopeChanged);

/// <summary>One producer, independent reader cursors. A stale scope never reads the next episode.</summary>
public sealed class EventHistory<T>
{
    private readonly RecordedEvent<T>[] items;
    private long last;
    private EventScope scope;
    public EventHistory(int capacity = 256)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        items = new RecordedEvent<T>[capacity];
    }
    internal void Reset(EventScope value)
    {
        lock (items) { scope = value; Array.Clear(items); last = 0; }
    }
    internal void Add(T value)
    {
        lock (items)
        {
            long sequence = ++last;
            items[(sequence - 1) % items.Length] = new(sequence, value);
        }
    }
    public EventPage<T> Read(EventCursor cursor = default)
    {
        lock (items)
        {
            long earliest = Math.Max(1,last-items.Length+1);
            if (cursor != default && (cursor.Scope != scope || cursor.Sequence > last || cursor.Sequence < 0))
                return new([],new(scope,0),earliest,null,null,true);
            long from = cursor.Sequence+1;
            var values = ImmutableArray.CreateBuilder<RecordedEvent<T>>((int)(last-Math.Max(from,earliest)+1));
            for (long i = Math.Max(from,earliest); i <= last; i++) values.Add(items[(i-1)%items.Length]);
            return new(values.MoveToImmutable(),new(scope,last),earliest,from < earliest ? from : null,
                from < earliest ? earliest-1 : null,false);
        }
    }
}

public readonly record struct ActionReceipt(EventScope Scope,long? Plan,long Generation,long Sequence,ushort? Target,
    long Frame,ActionKind Kind,ActionStage Result,string? Reason);
public readonly record struct TaskProgress(ActionStage Stage,string? Reason = null);
public interface ITaskProgressReader
{
    TaskProgress Read(NavigationProgress progress);
}
public readonly record struct CombatFeedback(long Frame,VanillaCombatState State,ushort? Target,string? Reason,
    bool? WeaponReady,bool? AmmunitionReady,bool Aiming,bool Shooting,bool? Fired = null,float? Damage = null);
public readonly record struct Sighting(ushort Observer,ushort Target,bool Visible,Vector2 LastPosition,double LastSeen);
public sealed record Perception(ushort Observer,ImmutableArray<Sighting> Targets);
