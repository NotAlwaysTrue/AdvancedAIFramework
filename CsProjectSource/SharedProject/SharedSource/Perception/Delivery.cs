using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using AdvancedAIFramework.Scheduling;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Segment = AdvancedAIFramework.Contracts.EventDelta.Segment;
using X = Microsoft.Xna.Framework.Vector2;

namespace AdvancedAIFramework.Perception;

internal interface IRestricted
{
    object PolicyIdentity { get; }
}

internal sealed record FrozenOrders(ImmutableArray<TeamTask> Tasks, ImmutableDictionary<string,long> Leases) : ITeamOrders
{
    public long Lease(string name) => Leases[name];

    internal static FrozenOrders Capture(ITeamOrders source)
    {
        var tasks = source.Tasks;
        var leases = ImmutableDictionary.CreateBuilder<string,long>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            if (string.IsNullOrWhiteSpace(task.Name) || !float.IsFinite(task.Point.LengthSquared()))
                throw new ArgumentException("Invalid team task");
            leases.Add(task.Name,source.Lease(task.Name));
        }
        return new(tasks,leases.ToImmutable());
    }
}

internal sealed class Inbox
{
    // One scope per inbox. Only simulation code touches this queue. A contiguous
    // immutable batch occupies one slot but consumes its full sequence
    // range, including when the oldest retained event falls inside a batch.
    private const int DefaultCapacity = 256, MaxBatchCapacity = 2048;
    private int capacity, batches;
    private readonly Queue<Segment> history = new();
    private Noise[]? burst;
    private int burstCount;
    private long burstStep;
    private double burstTime;
    private long written, delivered, earliest = 1;
    private static readonly EventDelta Empty = new([],null,null);

    internal Inbox(int capacity = DefaultCapacity)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
    }

    // The only data shared between authorized operators are immutable reading
    // payloads. No observer ID, sequence, grant or per-observer event is shared.
    internal sealed class ReadingBatch : EventDelta.IFrozenReadings
    {
        private readonly ImmutableArray<Reading> values;
        private readonly ImmutableArray<CharacterAgent.MonitorSample> changes;
        private readonly long sampledAt;
        private readonly CharacterAgent.DisplayFrame? display;
        internal int Count { get; }
        internal Source FirstSource => values.IsDefault ? Source.Monitor : values[0].Source;
        internal EventDelta.Template Template { get; }

        internal ReadingBatch(ImmutableArray<Reading> values)
        {
            this.values=values;
            Count=values.Length;
            Template=new(Count,this);
        }

        internal ReadingBatch(ImmutableArray<CharacterAgent.MonitorSample> changes,long sampledAt)
        {
            this.changes=changes;
            this.sampledAt=sampledAt;
            Count=changes.Length;
            Template=new(Count,this);
        }

        // A direct monitor has two slots per frozen room. Recording the
        // sequence range needs neither a Reading[] nor any formatted strings.
        internal ReadingBatch(CharacterAgent.DisplayFrame frame) : this(frame,frame.Count*2) { }

        private ReadingBatch(CharacterAgent.DisplayFrame frame,int count)
        {
            display=frame;
            Count=count;
            Template=new(Count,this);
        }

        internal ReadingBatch Tail(int count) => display!=null ? new(display,count) :
            !changes.IsDefault ? new(changes.Slice(Count-count,count),sampledAt) :
            new(values.Slice(Count-count,count));

        // The first display and its initial events share one conversion.
        Reading EventDelta.IFrozenReadings.At(int index) => display!=null
            ? display.EventValue(display.Count*2-Count+index)
            : !changes.IsDefault ? changes.ItemRef(index).ToReading(sampledAt) : values[index];
    }

    // The queue copy belongs exclusively to this snapshot. Retained frames,
    // retries and concurrent readers can all use it without returning a buffer.
    internal sealed record Pending(ImmutableArray<Segment> Segments, long From, int Count)
    {
        internal EventDelta Expand(EventDelta delta) => new(Segments,From,Count,delta);
    }

    internal void ReserveReadings(int count)
    {
        if (count <= DefaultCapacity / 2) return;
        int needed = Math.Min(count,MaxBatchCapacity - DefaultCapacity) + DefaultCapacity;
        while (capacity < needed) capacity = Math.Min(MaxBatchCapacity,capacity * 2);
    }

    private void Trim(long before)
    {
        while (history.Count > 0 && history.Peek().Last < before)
            if (history.Dequeue().Grouped) batches--;
    }

    // Each noise is already observer-local. Store consecutive occurrences
    // with the same timestamp together, without deduplicating them. Advance
    // the cursor immediately so a later capacity increase cannot undo a gap.
    internal void AddSound(long step,double time,Noise sound)
    {
        burst ??= new Noise[32];
        if (burstCount!=0 && (burstStep!=step || burstTime!=time || burstCount==burst.Length))
            FlushSounds();
        burstStep=step;
        burstTime=time;
        burst[burstCount++]=sound;
        written++;
        earliest=Math.Max(earliest,written-capacity+1);
    }

    private void FlushSounds()
    {
        if (burstCount==0) return;
        long first=Math.Max(written-burstCount+1,earliest);
        int start=burstCount-1-(int)(written-first);
        var head=new ObservationEvent(first,burstStep,burstTime,Change.Sound,Source.Hearing,Sound:burst![start]);
        if (first==written) history.Enqueue(new(head));
        else
        {
            history.Enqueue(new(head,burst.AsSpan(start+1,burstCount-start-1)));
            batches++;
        }
        burstCount=0;
        Trim(earliest);
    }

    internal void Add(ObservationEvent value)
    {
        FlushSounds();
        history.Enqueue(new(value with { Sequence = ++written }));
        earliest = Math.Max(earliest,written - capacity + 1);
        Trim(earliest);
    }

    internal void AddReadings(long step,double time,ImmutableArray<Reading> values)
    {
        if (!values.IsDefaultOrEmpty) AddReadings(step,time,new ReadingBatch(values));
    }

    internal void AddReadings(long step,double time,ReadingBatch batch)
    {
        if (batch.Count==0) return;
        FlushSounds();
        ReserveReadings(batch.Count);
        int discard = Math.Max(0,batch.Count-capacity);
        if (discard > 0) batch=batch.Tail(capacity);
        written += discard;
        history.Enqueue(new(new(written+1,step,time,Change.Reading,batch.FirstSource),batch.Template));
        batches++;
        written += batch.Count;
        earliest = Math.Max(earliest,written - capacity + 1);
        Trim(earliest);
    }

    internal (EventDelta Delta,long Through,Pending? Batch) Read()
    {
        FlushSounds();
        long cursor = Interlocked.Read(ref delivered);
        long first = Math.Max(cursor + 1,earliest);
        Trim(first);
        if (cursor >= written) return (Empty,written,null);
        int count = (int)(written - first + 1);
        var delta = first > cursor + 1 ? new EventDelta([],cursor+1,first-1) : Empty;
        if (batches > 0)
            return (delta,written,new(ImmutableCollectionsMarshal.AsImmutableArray(history.ToArray()),first,count));
        var events = ImmutableArray.CreateBuilder<ObservationEvent>(count);
        foreach (var part in history) events.Add(part.First);
        return (delta with { Events = events.MoveToImmutable() },written,null);
    }

    // A cancelled request that never reaches a policy must not drain the inbox.
    internal void Acknowledge(long through)
    {
        long previous;
        do
        {
            previous = Interlocked.Read(ref delivered);
            if (previous >= through) return;
        } while (Interlocked.CompareExchange(ref delivered,through,previous) != previous);
    }
}

internal readonly record struct Grant(ContactKey Key, CharacterRef Target, SensorKind Sensor);

internal sealed record Delivery(ObservationFrame Frame, Inbox Inbox, long Through, ImmutableArray<Grant> Grants,
    Inbox.Pending? Batch, CharacterAgent.DisplayFrame? Display = null)
{
    public static Delivery Require(ControlSnapshot s) => s.Delivery ?? throw new InvalidOperationException("No observation");
    internal ObservationFrame Receive()
    {
        var result = Batch==null && Display==null ? Frame : Frame with
        {
            Display=Display?.Snapshot,
            Delta=Batch?.Expand(Frame.Delta) ?? Frame.Delta
        };
        Inbox.Acknowledge(Through);
        return result;
    }

    internal ControlIntent Translate(ControlSnapshot s, ActionIntent action, ITeamOrders? orders = null)
    {
        var m = s.Movement;
        var point = action.Destination;
        var motion = action.Movement switch
        {
            Movement.Stop => Motion.Stop, Movement.Walk => Motion.Walk, Movement.FollowPath => Motion.FollowPath,
            Movement.Navigate => Motion.Navigate, _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var movement = new Intent(m.Version,motion,motion == Motion.Walk ? new X(point.X,point.Y) : default,
            action.Run,action.Crouch);
        if (action.Station is string name)
        {
            if (orders == null || motion != Motion.Navigate || !orders.Tasks.Any(t => t.Name == name && t.Point == point))
                throw new InvalidOperationException("Unknown task");
            movement = movement with { Station=name, ReservationVersion=orders.Lease(name), AllowReplan=true,
                Goal=new NavigationGoal(new(point.X,point.Y),1) };
        }
        else if (motion == Motion.Navigate)
            movement = movement with { Goal=new NavigationGoal(new(point.X,point.Y),m.Version,Tolerance:32) };
        var order = action.Ownership switch
        {
            Ownership.Return or Ownership.ReturnOnArrival => ControlOrder.Return,
            Ownership.Retake => ControlOrder.Retake, Ownership.Keep => ControlOrder.Keep,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var result = new ControlIntent(movement,s.Epoch,order)
        {
            ReturnCondition = action.Ownership == Ownership.ReturnOnArrival
                ? new(m.Progress.Generation,m.Progress.GoalVersion) : null
        };
        if (action.Inspect is { } inspect)
        {
            if (motion != Motion.Stop || order != ControlOrder.Keep || inspect.Sequence <= 0 ||
                inspect.Port is { Length: > 128 } || inspect.MapIndex is int index &&
                ((uint)index >= (uint)Frame.Knowledge.Length || Frame.Knowledge[index].Feature != Feature.FixedEquipment))
                throw new InvalidOperationException("Unknown instrument");
            return result with { Inspect = inspect };
        }
        double until = s.SimulationTime + 2.5;
        if (action.Operation is { } op)
        {
            var grant = s.CustomActions.FirstOrDefault(x => new Operation(x.Key.Provider,x.Key.Name,x.Key.Version) == op.Operation);
            if (grant == default) throw new InvalidOperationException("Operation not granted");
            if (s.PendingOperation is { } previous && previous.Action==grant && previous.Sequence==op.Sequence)
                until=previous.ExpiresAt;
            return result with { Custom=new(grant,op.Sequence,until,op.Payload) };
        }
        var fire = action.Fire;
        if (fire.Attack == Attack.None) return result;
        if (fire.Attack == Attack.Vanilla) return result with { Source=CombatSource.Vanilla };
        // A repeated terminal request is an acknowledgement. Giving it a new
        // expiry changes its identity and rejects the accompanying movement.
        if (s.LastRequest.Sequence==fire.Sequence) until=s.LastRequest.ExpiresAt;
        var kind = fire.Attack == Attack.Once ? CombatAction.EngageOnce : CombatAction.Engage;
        CombatRequest request;
        switch (fire.Attack)
        {
            case Attack.Resupply: request=CombatRequest.Resupply(fire.Sequence,until); break;
            case Attack.Reload: request=CombatRequest.TacticalReload(fire.Sequence,until); break;
            case Attack.Once:
            case Attack.Engage:
                if (fire.Contact is { } key)
                {
                    var grant = Grants.FirstOrDefault(g => g.Key == key);
                    if (grant == default) return result;
                    request = new(fire.Sequence,kind,grant.Target,until)
                    {
                        AllowedSensors=grant.Sensor, Authorization=key, AllowPenetration=fire.AllowPenetration
                    };
                }
                else if (fire.Direction is { } direction)
                    request = CombatRequest.FireDirection(fire.Sequence,kind,new(direction.X,direction.Y),fire.Distance,until);
                else if (fire.Point is { } position)
                    request = CombatRequest.FireAtPosition(fire.Sequence,kind,new(position.X,position.Y),until);
                else return result;
                break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
        return result with { Source=CombatSource.Policy, Request=request };
    }
}

internal class Single(ICharacterPolicy policy) : IPolicy<ControlSnapshot,ControlIntent>, IRestricted
{
    public object PolicyIdentity => policy;
    public async ValueTask<ControlIntent> DecideAsync(ControlSnapshot snapshot,CancellationToken token)
    {
        var delivery = Delivery.Require(snapshot);
        token.ThrowIfCancellationRequested();
        var action = await policy.DecideAsync(delivery.Receive(),token).ConfigureAwait(false);
        return delivery.Translate(snapshot,action);
    }
}

internal sealed class Batch(IBatchCharacterPolicy policy) : Single(policy), IBatchPolicy<ControlSnapshot,ControlIntent>,
    IQueuedBatch<ControlSnapshot,ControlIntent>
{
    // Work owns all live slots through completion, including across cancellation
    // and awaits. A failed translation faults the entire work before publication.
    async ValueTask IQueuedBatch<ControlSnapshot,ControlIntent>.InferAsync(
        Request<ControlSnapshot,ControlIntent>[] live, CancellationToken token)
    {
        foreach (var item in live) Delivery.Require(item.Observation);
        token.ThrowIfCancellationRequested();
        var frames = new ObservationFrame[live.Length];
        for (int i=0;i<live.Length;i++) frames[i]=live[i].Observation.Delivery!.Receive();
        var actions = await policy.DecideBatchAsync(ImmutableCollectionsMarshal.AsImmutableArray(frames),token)
            .ConfigureAwait(false);
        if (actions.Length!=live.Length) throw new InvalidOperationException("Batch size mismatch");
        for (int i=0;i<live.Length;i++)
        {
            var item=live[i];
            item.Action=item.Observation.Delivery!.Translate(item.Observation,actions.ItemRef(i));
        }
    }

    public async ValueTask<IReadOnlyList<ControlIntent>> DecideBatchAsync(IReadOnlyList<ControlSnapshot> values,CancellationToken token)
    {
        var deliveries = new Delivery[values.Count];
        for (int i=0;i<deliveries.Length;i++) deliveries[i]=Delivery.Require(values[i]);
        token.ThrowIfCancellationRequested();
        var frames = new ObservationFrame[deliveries.Length];
        for (int i=0;i<frames.Length;i++) frames[i]=deliveries[i].Receive();
        var actions = await policy.DecideBatchAsync(ImmutableCollectionsMarshal.AsImmutableArray(frames),token).ConfigureAwait(false);
        if (actions.Length != values.Count) throw new InvalidOperationException("Batch size mismatch");
        var results = new ControlIntent[actions.Length];
        for (int i=0;i<results.Length;i++) results[i]=deliveries[i].Translate(values[i],actions.ItemRef(i));
        return results;
    }
}

internal sealed class Team(ITeamPolicy policy)
{
    private readonly Dictionary<Type,object> adapters = new();
    internal IGroupPolicy<G,ControlSnapshot,ControlIntent> For<G>() where G : ITeamOrders
    {
        if (!adapters.TryGetValue(typeof(G),out var adapter))
            adapters[typeof(G)] = adapter = new Adapter<G>(policy);
        return (Adapter<G>)adapter;
    }

    private sealed class Adapter<G>(ITeamPolicy strategy) : IGroupPolicy<G,ControlSnapshot,ControlIntent>, IRestricted
        where G : ITeamOrders
    {
        public object PolicyIdentity => strategy;
        public async ValueTask<GroupPlan<ControlIntent>> DecideGroupAsync(GroupSnapshot<G,ControlSnapshot> s,CancellationToken token)
        {
            var deliveries = s.Members.Select(m => Delivery.Require(m.Observation)).ToArray();
            var orders = s.Orders ?? throw new InvalidOperationException("Missing frozen orders");
            var tasks = orders.Tasks;
            token.ThrowIfCancellationRequested();
            var actions = await strategy.DecideTeamAsync(new([..deliveries.Select(d => d.Receive())],tasks),token)
                .ConfigureAwait(false);
            if (actions.Length != deliveries.Length) throw new InvalidOperationException("Team size mismatch");
            var result = ImmutableArray.CreateBuilder<GroupAction<ControlIntent>>(actions.Length);
            for (int i=0; i<actions.Length; i++)
            {
                var member = s.Members[i];
                result.Add(new(member.Key,deliveries[i].Translate(member.Observation,actions[i],orders),actions[i].Station));
            }
            return new(s.Frame,result.MoveToImmutable());
        }
    }
}
