using System.Collections.Immutable;
using System.Numerics;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AdvancedAIFrameworkClient")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AdvancedAIFrameworkServer")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Verification")]

namespace AdvancedAIFramework.Contracts;

public readonly record struct ObserverScope(long Round, long Binding, long Episode);
public readonly record struct ContactKey(Guid Value);
public enum Source { Vision, Thermal, Hearing, Oxygen, Water, Motion, Monitor, Medical, Extension, Command, Self }
public enum SoundClass { Unknown, Movement, Gunshot }
public enum Change { Detected, Lost, Sound, Reading, Order, Feedback }
public enum Feature { Room, Passage, FixedEquipment, Briefing }
public enum Outcome { None, Active, Performed, Unconfirmed }

/// <summary>Positions use display units. Map points are relative to the specified vessel.</summary>
public readonly record struct MapPoint(Feature Feature, string Vessel, string Label, Vector2 LocalPosition);
public readonly record struct Contact(ContactKey Key, Source Source, Vector2 Position, float ErrorRadius, long Step);
public readonly record struct Noise(SoundClass Category, float Strength, Vector2 Bearing, Vector2 Estimate, float ErrorRadius);
public readonly record struct Reading(Source Source, string Device, string Field, string Value, long Step);
public readonly record struct Order(string Instruction, string? Subject = null, Vector2? ReportedPosition = null);
public readonly record struct Receipt(long Sequence, Outcome Outcome);
public readonly record struct ObservationEvent(long Sequence, long Step, double Time, Change Change, Source Source,
    Contact? Contact = null, Noise? Sound = null, Reading? Reading = null, Order? Order = null, Receipt? Receipt = null)
{
    // Sound stays inline so each gunshot can notify many listeners without boxing.
    // The other payloads are normally mutually exclusive. Sharing immutable values
    // keeps reading pages small while preserving the public constructor and init API.
    private readonly object? payload = Pack(Contact,Reading,Order,Receipt);
    private sealed record Combined(Contact? Contact,Reading? Reading,Order? Order,Receipt? Receipt);

    // The worker has already boxed this reading for all recipients. Preserve
    // the public value and equality semantics without boxing it on each visit.
    private object SharedReading { init => payload=value; }
    internal ObservationEvent WithReading(long sequence,object reading) =>
        this with { Sequence=sequence, Source=((Reading)reading).Source, SharedReading=reading };

    private static object? Pack(Contact? contact,Reading? reading,Order? order,Receipt? receipt)
    {
        if (contact==null && order==null && receipt==null) return reading;
        if (reading==null)
        {
            if (order==null && receipt==null) return contact;
            if (contact==null && receipt==null) return order;
            if (contact==null && order==null) return receipt;
        }
        return new Combined(contact,reading,order,receipt);
    }
    public Contact? Contact
    {
        get => payload is Contact x ? x : (payload as Combined)?.Contact;
        init => payload=Pack(value,Reading,Order,Receipt);
    }
    public Reading? Reading
    {
        get => payload is Reading x ? x : (payload as Combined)?.Reading;
        init => payload=Pack(Contact,value,Order,Receipt);
    }
    public Order? Order
    {
        get => payload is Order x ? x : (payload as Combined)?.Order;
        init => payload=Pack(Contact,Reading,value,Receipt);
    }
    public Receipt? Receipt
    {
        get => payload is Receipt x ? x : (payload as Combined)?.Receipt;
        init => payload=Pack(Contact,Reading,Order,value);
    }
}
/// <summary>Immutable, observer-local delta. Enumerate directly to avoid flattening shared reading batches.</summary>
public sealed record EventDelta(ImmutableArray<ObservationEvent> Events, long? MissingFrom, long? MissingThrough)
{
    // The inbox and the delivered page use the same immutable segment layout.
    // Only the worker resolves a template. Release the frozen input and its
    // factory before publishing any page, even when several recipients race.
    internal interface IFrozenReadings
    {
        Reading At(int index);
    }

    internal sealed class Template(int count,IFrozenReadings input)
    {
        private IFrozenReadings? pending=input;
        internal int Count { get; }=count;
        private object[]? payloads;
        internal object Payload(int index) => payloads![index];

        internal void Prepare()
        {
            if (Volatile.Read(ref pending)==null) return;
            lock (this)
            {
                if (pending==null) return;
                var items=new object[Count];
                for (int i=0;i<items.Length;i++) items[i]=pending.At(i);
                payloads=items;
                Volatile.Write(ref pending,null);
            }
        }
    }

    // The first occurrence carries the common timestamp. A sound burst
    // stores only the remaining noises, a reading segment shares its template.
    internal readonly struct Segment(ObservationEvent first, Template? batch=null)
    {
        internal readonly ObservationEvent First=first;
        private readonly object? block=batch;
        internal Segment(ObservationEvent first,ReadOnlySpan<Noise> tail) : this(first)
            => block=tail.ToArray();
        internal bool Grouped => block!=null;
        internal int Count => block switch { Template t => t.Count, Noise[] s => s.Length+1, _ => 1 };
        internal long Last => First.Sequence+Count-1;
        internal void Prepare() => (block as Template)?.Prepare();
        internal ObservationEvent At(int index)
        {
            if (block is Template t) return First.WithReading(First.Sequence+index,t.Payload(index));
            if (index==0) return First;
            return First with { Sequence=First.Sequence+index, Sound=((Noise[])block!)[index-1] };
        }
    }

    private sealed class Page(ImmutableArray<Segment> segments,int skip,int count)
    {
        internal readonly ImmutableArray<Segment> Segments=segments;
        internal readonly int Skip=skip;
        private ObservationEvent[]? flattened;

        internal ImmutableArray<ObservationEvent> Array(EventDelta owner)
        {
            var result=Volatile.Read(ref flattened);
            if (result==null)
            {
                result=new ObservationEvent[count];
                int i=0;
                foreach (var e in owner) result[i++]=e;
                result=Interlocked.CompareExchange(ref flattened,result,null) ?? result;
            }
            return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(result);
        }
    }

    private readonly Page? page;
    private readonly ImmutableArray<ObservationEvent> flat=Events;
    public ImmutableArray<ObservationEvent> Events
    {
        get => page?.Array(this) ?? flat;
        init { flat=value; page=null; }
    }

    internal EventDelta(ImmutableArray<Segment> segments,long from,int count,EventDelta gap)
        : this([],gap.MissingFrom,gap.MissingThrough)
    {
        for (int i=0;i<segments.Length;i++) segments.ItemRef(i).Prepare();
        // The queue has already discarded preceding whole segments. Only
        // the first remaining batch can be truncated by the observer's cursor.
        page=new(segments,checked((int)(from-segments[0].First.Sequence)),count);
    }

    // Keep the original positional record's equality, init and deconstruction semantics.
    public bool Equals(EventDelta? other) => ReferenceEquals(this,other) ||
        other!=null && MissingFrom==other.MissingFrom && MissingThrough==other.MissingThrough && Events==other.Events;
    public override int GetHashCode() => HashCode.Combine(Events,MissingFrom,MissingThrough);

    public Enumerator GetEnumerator() => new(this);

    public struct Enumerator
    {
        private readonly ImmutableArray<ObservationEvent> flat;
        private readonly ImmutableArray<Segment> segments;
        private readonly int skip;
        private int index,slot,length;

        internal Enumerator(EventDelta delta)
        {
            flat=delta.flat;
            segments=delta.page?.Segments ?? default;
            skip=delta.page?.Skip ?? 0;
            index=slot=-1;
            length=0;
        }

        public bool MoveNext()
        {
            if (segments.IsDefault) return !flat.IsDefault && ++index<flat.Length;
            if (++slot<length) return true;
            if (++index>=segments.Length) return false;
            length=segments.ItemRef(index).Count;
            slot=index==0 ? skip : 0;
            return true;
        }

        public readonly ObservationEvent Current
        {
            get
            {
                if (segments.IsDefault) return flat[index];
                return segments.ItemRef(index).At(slot);
            }
        }
    }
}
public readonly record struct SelfState(Vector2 Position, bool Available, bool Returned, bool Arrived, int Skill,
    bool Swimming, bool Climbing, ImmutableArray<int> LoadedRounds);
// Only authorized rows for this revision. No callback, room object, or link
// to an earlier (possibly unobserved) version crosses the policy boundary.
internal readonly record struct MonitorRow(string Room,int Oxygen,int Water);
internal sealed class MonitorSnapshot(ImmutableArray<MonitorRow> rows,long step)
{
    private Reading[]? values;
    internal int Count => rows.Length*2;
    internal bool Expanded => Volatile.Read(ref values)!=null;
    internal Reading At(int index)
    {
        if ((uint)index>=(uint)Count) throw new IndexOutOfRangeException();
        if (Volatile.Read(ref values) is { } ready) return ready[index];
        ref readonly var row=ref rows.ItemRef(index/2);
        bool water=(index&1)!=0;
        return new(Source.Monitor,row.Room,water ? "water" : "oxygen",
            (water ? row.Water : row.Oxygen).ToString(System.Globalization.CultureInfo.InvariantCulture),step);
    }

    internal ImmutableArray<Reading> Values
    {
        get
        {
            var result=Volatile.Read(ref values);
            if (result==null)
            {
                result=new Reading[Count];
                for (int i=0;i<result.Length;i++) result[i]=At(i);
                result=Interlocked.CompareExchange(ref values,result,null) ?? result;
            }
            return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(result);
        }
    }
}

public sealed record ObservationFrame(ObserverScope Scope, long Step, double Time, SelfState Self,
    ImmutableArray<MapPoint> Knowledge, ImmutableArray<Contact> Contacts, ImmutableArray<Reading> Readings,
    ImmutableArray<Noise> Sounds, EventDelta Delta, Receipt Combat, ImmutableArray<Operation> Operations,
    OperationResult? LastOperation)
{
    private readonly ImmutableArray<Reading> direct=Readings;
    internal MonitorSnapshot? Display { get; init; }
    /// <summary>The complete frozen table, materialized on first explicit access.</summary>
    public ImmutableArray<Reading> Readings
    {
        get => Display?.Values ?? direct;
        init { direct=value; Display=null; }
    }
    /// <summary>Count the readings without expanding a status monitor.</summary>
    public int ReadingCount => Display?.Count ?? (direct.IsDefault ? 0 : direct.Length);
    /// <summary>Access one reading at its original sample step, in Readings order.</summary>
    public Reading ReadingAt(int index) => Display?.At(index) ?? direct[index];
}

public enum Movement { Stop, Walk, Navigate, FollowPath }
public enum Ownership { Keep, Return, ReturnOnArrival, Retake }
public enum Attack { None, Once, Engage, Reload, Resupply, Vanilla }
public readonly record struct Operation(string Provider, string Name, int Version);
public readonly record struct OperationResult(Operation Operation, long Sequence, bool Succeeded);
public readonly record struct OperationRequest(Operation Operation, long Sequence, string Payload);
public readonly record struct Fire(Attack Attack, long Sequence, ContactKey? Contact = null,
    bool AllowPenetration = false, Vector2? Point = null, Vector2? Direction = null, float Distance = 0);
/// <summary>Index into this frame's Knowledge. A null index releases the current device.</summary>
public readonly record struct Inspect(int? MapIndex, long Sequence, string? Port = null);
public readonly record struct ActionIntent(Movement Movement, Vector2 Destination = default, Ownership Ownership = Ownership.Keep,
    Fire Fire = default, OperationRequest? Operation = null, string? Station = null, bool Run = false, bool Crouch = false, Inspect? Inspect = null);
public readonly record struct TeamTask(string Name, Vector2 Point, int Priority, int Skill, long? ReservedBy);
public sealed record TeamFrame(ImmutableArray<ObservationFrame> Members, ImmutableArray<TeamTask> Tasks);

public interface ICharacterPolicy
{
    ValueTask<ActionIntent> DecideAsync(ObservationFrame observation, CancellationToken cancellationToken);
}

public interface IBatchCharacterPolicy : ICharacterPolicy
{
    ValueTask<ImmutableArray<ActionIntent>> DecideBatchAsync(ImmutableArray<ObservationFrame> observations,
        CancellationToken cancellationToken);
}

public interface ITeamPolicy
{
    /// <summary>One action per member, in input order. Task names are exclusive per plan.</summary>
    ValueTask<ImmutableArray<ActionIntent>> DecideTeamAsync(TeamFrame team, CancellationToken cancellationToken);
}
