using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using System.Collections.Immutable;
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
    // immutable instrument batch occupies one slot but consumes its full sequence
    // range, including when the oldest retained event falls inside a batch.
    private const int DefaultCapacity = 256, MaxBatchCapacity = 2048;
    private int capacity, batches;
    private readonly Queue<Segment> history = new();
    private long written, delivered, earliest = 1;
    private static readonly EventDelta Empty = new([],null,null);

    internal Inbox(int capacity = DefaultCapacity)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
    }

    // The only data shared between authorized operators are immutable reading
    // payloads. No observer ID, sequence, grant or per-observer event is shared.
    internal sealed class ReadingBatch
    {
        internal readonly ImmutableArray<Reading> Values;
        private readonly Lazy<ImmutableArray<ObservationEvent>> templates;

        internal ReadingBatch(ImmutableArray<Reading> values)
        {
            Values=values;
            templates=new(Build);
        }

        // Only workers expand frozen batches. The simulation never waits for
        // publication, even if the display changes while a batch is in flight.
        private ImmutableArray<ObservationEvent> Build()
        {
            var result=ImmutableArray.CreateBuilder<ObservationEvent>(Values.Length);
            foreach (var value in Values)
                result.Add(new(0,0,0,Change.Reading,value.Source,Reading:value));
            return result.MoveToImmutable();
        }

        internal ImmutableArray<ObservationEvent> Templates => templates.Value;
    }

    internal readonly record struct Segment(ObservationEvent First, ReadingBatch? Batch)
    {
        internal long Last => Batch==null ? First.Sequence : First.Sequence + Batch.Values.Length - 1;
    }

    // The worker never reads live history or mutable game objects. Expanding the
    // frozen segments here keeps large panel connections off the simulation thread.
    internal sealed record Pending(Segment[] Segments, long From, int Count)
    {
        internal EventDelta Expand(EventDelta delta)
        {
            var events = ImmutableArray.CreateBuilder<ObservationEvent>(Count);
            foreach (var part in Segments)
            {
                if (part.Batch==null) { events.Add(part.First); continue; }
                var templates=part.Batch.Templates;
                int start = (int)Math.Max(0,From - part.First.Sequence);
                for (int i=start; i<templates.Length; i++)
                    events.Add(templates[i] with
                    {
                        Sequence=part.First.Sequence+i, Step=part.First.Step, Time=part.First.Time
                    });
            }
            return delta with { Events = events.MoveToImmutable() };
        }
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
            if (history.Dequeue().Batch!=null) batches--;
    }

    internal void Add(ObservationEvent value)
    {
        history.Enqueue(new(value with { Sequence = ++written },default));
        earliest = Math.Max(earliest,written - capacity + 1);
        Trim(earliest);
    }

    internal void AddReadings(long step,double time,ImmutableArray<Reading> values)
    {
        if (!values.IsDefaultOrEmpty) AddReadings(step,time,new ReadingBatch(values));
    }

    internal void AddReadings(long step,double time,ReadingBatch batch)
    {
        var values=batch.Values;
        if (values.IsDefaultOrEmpty) return;
        ReserveReadings(values.Length);
        int discard = Math.Max(0,values.Length-capacity);
        if (discard > 0)
        {
            values = values.Slice(discard,capacity);
            batch = new(values);
        }
        written += discard;
        history.Enqueue(new(new(written+1,step,time,Change.Reading,values[0].Source),batch));
        batches++;
        written += values.Length;
        earliest = Math.Max(earliest,written - capacity + 1);
        Trim(earliest);
    }

    internal (EventDelta Delta,long Through,Pending? Batch) Read()
    {
        long cursor = Interlocked.Read(ref delivered);
        long first = Math.Max(cursor + 1,earliest);
        Trim(first);
        if (cursor >= written) return (Empty,written,null);
        int count = (int)(written - first + 1);
        var delta = first > cursor + 1 ? new EventDelta([],cursor+1,first-1) : Empty;
        if (batches > 0) return (delta,written,new(history.ToArray(),first,count));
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
    Inbox.Pending? Batch)
{
    public static Delivery Require(ControlSnapshot s) => s.Delivery ?? throw new InvalidOperationException("No observation");
    internal ObservationFrame Receive()
    {
        var result = Batch == null ? Frame : Frame with { Delta = Batch.Expand(Frame.Delta) };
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

internal sealed class Batch(IBatchCharacterPolicy policy) : Single(policy), IBatchPolicy<ControlSnapshot,ControlIntent>
{
    public async ValueTask<IReadOnlyList<ControlIntent>> DecideBatchAsync(IReadOnlyList<ControlSnapshot> values,CancellationToken token)
    {
        var deliveries = values.Select(Delivery.Require).ToArray();
        token.ThrowIfCancellationRequested();
        var actions = await policy.DecideBatchAsync([..deliveries.Select(d => d.Receive())],token).ConfigureAwait(false);
        if (actions.Length != values.Count) throw new InvalidOperationException("Batch size mismatch");
        return actions.Select((a,i) => deliveries[i].Translate(values[i],a)).ToArray();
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
