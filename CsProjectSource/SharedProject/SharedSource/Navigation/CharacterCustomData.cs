using System.Collections.Immutable;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Runtime;
using Barotrauma;
using ActionView = System.Collections.Immutable.ImmutableDictionary<AdvancedAIFramework.Navigation.CustomActionKey,
    AdvancedAIFramework.Navigation.CustomRegistry<AdvancedAIFramework.Navigation.CustomActionKey,
        AdvancedAIFramework.Navigation.ICustomActionProvider>.Entry>;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent : IDecisionObserver<ControlSnapshot>
{
    private readonly ImmutableArray<CustomDataKey> subscriptions = [];
    private readonly ImmutableArray<CustomActionKey> allowedActions = [];
    public ImmutableArray<CustomDataKey> RequestedCustomData
    {
        get => subscriptions;
        init => subscriptions = CustomProtocol.Keys(value,k => (k.Provider,k.Name,k.Version),16);
    }
    public ImmutableArray<CustomActionKey> AllowedCustomActions
    {
        get => allowedActions;
        init => allowedActions = CustomProtocol.Keys(value,k => (k.Provider,k.Name,k.Version));
    }

    private long episodeStart, observedCustomDecision = -1;
    private ImmutableArray<CharacterRef> customTargets = [];
    private ImmutableArray<CustomActionRef> customGrants = [], directory = [];
    private WeakReference<ActionView>? cachedView;
    private bool capturing;
    private CustomDataContext reading;
    private Func<bool>? checkReading;
    private bool LiveBinding => AgentRuntime.IsRunning && Owns &&
        Active.GetValueOrDefault(controller) == this && AgentRuntime.Find(context.Id)?.State == AgentState.Running &&
        (context.GroupId is not long group || AgentRuntime.Registry.FindGroup(group)?.State == AgentState.Running);

    private bool CurrentRead() => LiveBinding && Able && !returned && scope == reading.Scope &&
        epoch == reading.Epoch && context.DecisionId == reading.DecisionId;

    private ImmutableArray<CustomActionRef> Directory(ActionView? view)
    {
        if (view == null || returned || !Able || controller is not HumanAIController) return [];
        var now = CustomActions.Registry.View;
        if (view == now && cachedView != null && cachedView.TryGetTarget(out var old) && old == view) return directory;
        var refs = ImmutableArray.CreateBuilder<CustomActionRef>();
        foreach (var key in allowedActions)
            if (view.TryGetValue(key,out var entry) && entry == now.GetValueOrDefault(key))
                refs.Add(new(key,entry.Id,scope));
        var result = refs.ToImmutable();
        if (view == now)
        {
            directory = result;
            cachedView = new(view);
        }
        return result;
    }

    bool IDecisionObserver<ControlSnapshot>.TryObserveForDecision(out ControlSnapshot snapshot)
    {
        snapshot = default;
        if (capturing || validatingCustom || executing?.Calling == true) return false;
        if (Restricted) return CaptureRestricted(out snapshot);
        if (subscriptions.IsEmpty && allowedActions.IsEmpty) { snapshot = ObserveBase(); return true; }
        capturing = true;
        try
        {
            var initialScope = scope;
            var initialEpoch = epoch;
            var decision = context.DecisionId;
            var view = allowedActions.IsEmpty ? null : CustomActions.Registry.View;
            snapshot = ObserveBase();
            if (!LiveBinding || initialScope != scope || initialEpoch != epoch || decision != context.DecisionId)
                return false;
            if (!subscriptions.IsEmpty)
            {
                reading = new(actor,scope,epoch,context.DecisionId,context.SimulationStep,context.SimulationTime,context.GroupId);
                if (!CustomDataSource.Capture(subscriptions,reading,episodeStart,Able && !returned,
                    checkReading ??= CurrentRead,out var data)) return false;
                snapshot = snapshot with { CustomData = data };
            }
            customTargets = snapshot.Targets;
            customGrants = Directory(view);
            observedCustomDecision = context.DecisionId;
            snapshot = snapshot with { CustomActions = customGrants, Custom = customFeedback, LastCustomTerminal = lastCustom };
            return true;
        }
        finally { reading = default; capturing = false; }
    }
}
