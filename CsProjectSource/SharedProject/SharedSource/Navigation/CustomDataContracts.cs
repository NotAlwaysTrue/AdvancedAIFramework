using System.Collections.Immutable;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public readonly record struct CustomDataKey(string Provider, string Name, int Version);
public readonly record struct CustomDataContext(AICharacter Actor, EventScope Scope, long Epoch,
    long DecisionId, long SimulationStep, double SimulationTime, long? GroupId);
public enum CustomDataStatus { NotRequested, Missing, Unavailable, Faulted, Ready }
public enum CustomSignalKind { Bearing, Position }
public readonly record struct CustomSignal(CustomSignalKind Kind, Vector2 Vector, float ErrorRadius,
    float Strength, long ObservedStep)
{
    public static CustomSignal Bearing(Vector2 direction, float strength, long observedStep) =>
        new(CustomSignalKind.Bearing,direction,0,strength,observedStep);
    public static CustomSignal Position(Vector2 worldPosition, float errorRadius,float strength,long observedStep) =>
        new(CustomSignalKind.Position,worldPosition,errorRadius,strength,observedStep);

    internal CustomSignal Freeze(long first, long step)
    {
        if (ObservedStep < first || ObservedStep > step || Strength is not (>= 0 and <= 1) ||
            !float.IsFinite(Vector.X) || !float.IsFinite(Vector.Y) || !float.IsFinite(ErrorRadius) || ErrorRadius < 0)
            throw new ArgumentException("Invalid signal.");
        if (Kind == CustomSignalKind.Position) return this;
        float scale = Math.Max(Math.Abs(Vector.X), Math.Abs(Vector.Y));
        if (Kind != CustomSignalKind.Bearing || scale == 0 || ErrorRadius != 0)
            throw new ArgumentException("Invalid bearing.");
        return this with { Vector = Vector2.Normalize(Vector / scale) };
    }
}

public readonly struct CustomDataValue
{
    internal enum Type { None, Number, Boolean, Text, Signals }
    internal readonly Type Kind;
    internal readonly double Scalar;
    internal readonly string? String;
    internal readonly ImmutableArray<CustomSignal> Items;
    internal readonly CustomActionId? Origin;

    private CustomDataValue(Type kind,double scalar = 0,string? text = null,
        ImmutableArray<CustomSignal> items = default,CustomActionId? origin = null) =>
        (Kind,Scalar,String,Items,Origin) = (kind,scalar,text,items,origin);

    public static CustomDataValue Unavailable => default;
    public static CustomDataValue Number(double value) => new(Type.Number,value);
    public static CustomDataValue Boolean(bool value) => new(Type.Boolean,value ? 1 : 0);
    public static CustomDataValue Text(string value) => new(Type.Text,text:value);
    public static CustomDataValue Signals(ImmutableArray<CustomSignal> signals) => new(Type.Signals,items:signals);
    public CustomDataValue WithOrigin(CustomActionId origin) => new(Kind,Scalar,String,Items,origin);

    internal CustomDataValue Freeze(in CustomDataContext c,long first)
    {
        if (Kind == Type.None) return default;
        if (Origin is { } id && (id.Epoch != c.Epoch || id.Action.Scope != c.Scope ||
            id.Sequence <= 0 || id.Action.RegistrationId <= 0 || !id.Action.Key.Valid))
            throw new ArgumentException("Invalid read origin.");
        if (!double.IsFinite(Scalar) || Kind == Type.Text && String is not { Length: <= 1024 })
            throw new ArgumentException("Invalid read.");
        if (Kind != Type.Signals) return this;
        if (Items.IsDefault || Items.Length > 32) throw new ArgumentException("Invalid signal count.");
        var copy = ImmutableArray.CreateBuilder<CustomSignal>(Items.Length);
        foreach (var item in Items) copy.Add(item.Freeze(first,c.SimulationStep));
        return new(Type.Signals,items:copy.MoveToImmutable(),origin:Origin);
    }
}

public readonly struct CustomDataSnapshot
{
    internal readonly record struct Entry(CustomDataKey Key,CustomDataStatus Status,CustomDataValue Value);
    private readonly Entry[]? entries;
    public long CapturedStep { get; }
    internal CustomDataSnapshot(long step,Entry[] values) => (CapturedStep,entries) = (step,values);
    private Entry Find(CustomDataKey key)
    {
        if (entries != null)
            foreach (ref readonly var entry in entries.AsSpan())
                if (entry.Key == key) return entry;
        return default;
    }
    public CustomDataStatus GetStatus(CustomDataKey key) => Find(key).Status;
    public bool TryGetNumber(CustomDataKey key,out double value)
    {
        var read = Find(key).Value;
        bool ok = read.Kind == CustomDataValue.Type.Number;
        value = ok ? read.Scalar : 0;
        return ok;
    }
    public bool TryGetBoolean(CustomDataKey key,out bool value)
    {
        var read = Find(key).Value;
        bool ok = read.Kind == CustomDataValue.Type.Boolean;
        value = ok && read.Scalar != 0;
        return ok;
    }
    public bool TryGetText(CustomDataKey key,out string value)
    {
        var read = Find(key).Value;
        value = read.String ?? "";
        return read.Kind == CustomDataValue.Type.Text;
    }
    public bool TryGetSignals(CustomDataKey key,out ImmutableArray<CustomSignal> signals)
    {
        var read = Find(key).Value;
        bool ok = read.Kind == CustomDataValue.Type.Signals;
        signals = ok ? read.Items : [];
        return ok;
    }
    public bool TryGetOrigin(CustomDataKey key,out CustomActionId origin)
    {
        var id = Find(key).Value.Origin;
        origin = id.GetValueOrDefault();
        return id.HasValue;
    }
}
