using Barotrauma;

namespace AdvancedAIFramework.Navigation;

public readonly record struct CustomActionKey(string Provider,string Name,int Version)
{
    internal bool Valid => CustomProtocol.Valid(Provider,Name,Version);
}
public readonly record struct CustomActionRef(CustomActionKey Key,long RegistrationId,EventScope Scope);
public readonly record struct CustomActionId(CustomActionRef Action,long Epoch,long Sequence);
public readonly record struct CustomActionRequest(CustomActionRef Action,long Sequence,double ExpiresAt,
    string Payload = "",CharacterRef? Target = null,ushort? ItemId = null)
{
    internal bool Valid(double now) => Sequence > 0 && double.IsFinite(ExpiresAt) && now < ExpiresAt &&
        Payload is { Length: <= 1024 } && !(Target.HasValue && ItemId.HasValue);
}

public interface ICustomActionProvider
{
    bool Validate(in CustomActionRequest request);
    ICustomActionExecution Create(in CustomActionRequest request);
}

public interface ICustomActionExecution : IDisposable
{
    CustomActionResult Tick(in CustomActionContext context);
}

public enum CustomActionProgress { Running, Succeeded, Failed }
public readonly record struct CustomActionResult(CustomActionProgress Progress,int Code = 0,string Result = "");
public readonly record struct CustomActionContext(CustomActionId Id,AICharacter Actor,Character? Target,Item? Item,
    long SimulationStep,double SimulationTime,float DeltaTime,double Remaining,long? Plan);
public enum CustomActionStatus { Accepted, Deferred, Running, Succeeded, Failed, Cancelled, Expired, Faulted }
public enum CustomActionReason
{
    None, Resources, MissingPhase, Replaced, Revoked, TargetLost, Unregistered,
    Deadline, InvalidResult, CreateFault, TickFault
}
public readonly record struct CustomActionFeedback(CustomActionId Id,long? Plan,long Step,double Deadline,
    CustomActionStatus Status,CustomActionReason Reason,int Code,string Result);

public static class CustomActions
{
    internal static readonly CustomRegistry<CustomActionKey,ICustomActionProvider> Registry =
        new(CharacterAgent.CustomUnregistered);

    public static IDisposable Register(CustomActionKey key,ICustomActionProvider provider)
    {
        if (!key.Valid) throw new ArgumentException("Invalid custom action key.",nameof(key));
        return Registry.Add(key,provider);
    }
}
