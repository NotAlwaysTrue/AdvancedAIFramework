using System.Collections.Immutable;
using System.Numerics;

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
public sealed record EventDelta(ImmutableArray<ObservationEvent> Events, long? MissingFrom, long? MissingThrough);
public readonly record struct SelfState(Vector2 Position, bool Available, bool Returned, bool Arrived, int Skill,
    bool Swimming, bool Climbing, ImmutableArray<int> LoadedRounds);
public sealed record ObservationFrame(ObserverScope Scope, long Step, double Time, SelfState Self,
    ImmutableArray<MapPoint> Knowledge, ImmutableArray<Contact> Contacts, ImmutableArray<Reading> Readings,
    ImmutableArray<Noise> Sounds, EventDelta Delta, Receipt Combat, ImmutableArray<Operation> Operations,
    OperationResult? LastOperation);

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
