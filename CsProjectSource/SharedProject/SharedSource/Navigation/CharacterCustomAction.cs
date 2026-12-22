using AdvancedAIFramework.API;
using Barotrauma;
using System.Diagnostics;
using Entry = AdvancedAIFramework.Navigation.CustomRegistry<AdvancedAIFramework.Navigation.CustomActionKey,
    AdvancedAIFramework.Navigation.ICustomActionProvider>.Entry;
using Status = AdvancedAIFramework.Navigation.CustomActionStatus;
using Reason = AdvancedAIFramework.Navigation.CustomActionReason;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    private sealed class Execution(CustomActionRequest request,long epoch,Entry entry)
    {
        internal readonly CustomActionRequest Request = request;
        internal readonly CustomActionId Id = new(request.Action,epoch,request.Sequence);
        internal readonly Entry Registration = entry;
        internal ICustomActionExecution? Instance;
        internal bool Calling;
        internal long Attempt = -1;
        internal long? Plan;
        internal double Deadline;

        internal void Release(long step)
        {
            if (Calling || Instance == null) return;
            var instance = Instance;
            Instance = null;
            long start = Stopwatch.GetTimestamp();
            bool failed = false;
            try { instance.Dispose(); }
            catch (Exception) { failed = true; }
            Registration.Report("Dispose",Id.Action.Scope,step,start,failed);
        }
    }

    private Execution? executing;
    private long lastCustomSequence;
    private EventScope sequenceScope;
    private bool validatingCustom;
    private CustomActionFeedback? customFeedback,lastCustom;
    private EventHistory<CustomActionFeedback>? customEvents;
    public EventHistory<CustomActionFeedback> CustomActionEvents
    {
        get
        {
            if (customEvents == null)
            {
                customEvents = new();
                customEvents.Reset(scope);
            }
            return customEvents;
        }
    }

    private void ResetCustom()
    {
        CancelCustom(Reason.Revoked);
        episodeStart = context.SimulationStep;
        // EndEpisode can reset control before a new episode number is assigned.
        if (sequenceScope != scope)
        {
            sequenceScope = scope;
            lastCustomSequence = 0;
        }
        observedCustomDecision = -1;
        customGrants = directory = [];
        customTargets = [];
        cachedView = null;
        customFeedback = lastCustom = null;
        customEvents?.Reset(scope);
    }

    internal static void CustomUnregistered(long id)
    {
        foreach (var agent in Active.Values.ToArray())
            if (agent.executing?.Id.Action.RegistrationId == id) agent.CancelCustom(Reason.Unregistered);
    }

    private bool ResolveCustom(CustomActionRequest request,out Character? character,out Item? item)
    {
        character = null;
        item = null;
        if (request.Target is { } token)
        {
            character = Resolve(token);
            return character != null && VisibleNow(character);
        }
        if (request.ItemId is not ushort id) return true;
        if (!LiveItem(id) || !actor.CanInteract) return false;
        item = TrackedItem(id);
        return actor.CanInteractWith(item,false) && item.IsInteractable(actor);
    }

    private bool CanRequest(CustomActionRequest request)
    {
        var action = request.Action;
        if (validatingCustom || capturing || executing?.Calling == true ||
            !LiveBinding || !Able || returned || observedCustomDecision != context.DecisionId ||
            !request.Valid(context.SimulationTime) || action.Scope != scope || !customGrants.Contains(action) ||
            request.Target is { } target && !customTargets.Contains(target) ||
            request.Sequence < lastCustomSequence ||
            request.Sequence == lastCustomSequence && (executing?.Request != request || context.SimulationTime >= executing.Deadline) ||
            CustomActions.Registry.Find(action.Key) is not { } registration || registration.Id != action.RegistrationId ||
            !ResolveCustom(request,out _,out _)) return false;
        long start = Stopwatch.GetTimestamp();
        long before = epoch;
        var previous = executing;
        long? plan = context.ActivePlanId;
        int priorVersion = version;
        validatingCustom = true;
        bool ok = false, fault = false;
        try { ok = registration.Provider.Validate(request); }
        catch (Exception) { fault = true; }
        finally { validatingCustom = false; }
        registration.Report("Validate",scope,context.SimulationStep,start,fault);
        return ok && LiveBinding && Able && epoch == before && executing == previous &&
            observedCustomDecision == context.DecisionId && plan == context.ActivePlanId && priorVersion == version &&
            CustomActions.Registry.Find(action.Key) == registration && ResolveCustom(request,out _,out _);
    }

    private void PublishCustom(Execution run, Status status, Reason reason = Reason.None, int code = 0,string result = "")
    {
        if (executing != run) return;
        var next = new CustomActionFeedback(run.Id,run.Plan,context.SimulationStep,run.Deadline,status,reason,code,result);
        bool changed = customFeedback is not { } prior || prior.Id != run.Id || prior.Status != status ||
            prior.Reason != reason || prior.Code != code || prior.Result != result;
        customFeedback = next;
        if (changed) CustomActionEvents.Add(next);
        if (status is Status.Accepted or Status.Deferred or Status.Running) return;
        executing = null;
        lastCustom = next;
        run.Release(context.SimulationStep);
    }

    private void CancelCustom(Reason reason)
    {
        if (executing is not { } run) return;
        if (context.SimulationTime >= run.Deadline) PublishCustom(run,Status.Expired,Reason.Deadline);
        else PublishCustom(run,Status.Cancelled,reason);
    }

    private bool CheckCustom(Execution run,out Character? target,out Item? item)
    {
        target = null;
        item = null;
        if (executing != run) return false;
        if (context.SimulationTime >= run.Deadline || !Staged || !LiveBinding || !Able || returned ||
            epoch != run.Id.Epoch || scope != run.Id.Action.Scope || pending?.Action.Custom != run.Request ||
            CustomActions.Registry.Find(run.Id.Action.Key) != run.Registration)
            CancelCustom(Reason.Revoked);
        else if (!ResolveCustom(run.Request,out target,out item)) CancelCustom(Reason.TargetLost);
        return executing == run;
    }

    private bool CustomAuthorized(CustomActionRequest request)
    {
        if (executing is { } run && run.Request == request) return CheckCustom(run,out _,out _);
        return lastCustom is { Status: Status.Succeeded } done && done.Id == new CustomActionId(request.Action,epoch,request.Sequence);
    }

    private bool PrepareCustom()
    {
        var request = pending?.Action.Custom;
        if (executing is { } previous && request != previous.Request) CancelCustom(Reason.Replaced);
        if (request is not { } next)
        {
            customFeedback = null;
            return true;
        }
        if (!Staged || pending?.Action.Custom != next || !Able || returned) return false;
        if (executing is { } current)
        {
            // An expired lease cannot be revived by a late plan.
            if (!CheckCustom(current,out _,out _)) return false;
            current.Deadline = Math.Min(deadline,next.ExpiresAt);
            current.Plan = stagedPlan;
            if (customFeedback is { } feedback)
                customFeedback = feedback with { Plan = stagedPlan,Deadline = current.Deadline };
            return true;
        }
        if (next.Sequence <= lastCustomSequence) return CustomAuthorized(next);
        if (CustomActions.Registry.Find(next.Action.Key) is not { } entry || entry.Id != next.Action.RegistrationId)
            return false;
        lastCustomSequence = next.Sequence;
        var run = executing = new(next,epoch,entry) { Plan = stagedPlan, Deadline = Math.Min(deadline,next.ExpiresAt) };
        PublishCustom(run,Status.Accepted);
        return CheckCustom(run,out _,out _);
    }

    private void ExecuteCustom(float dt)
    {
        if (executing is not { } run || run.Calling || run.Attempt == context.SimulationStep || !CanWrite ||
            stepKey != InputKey || !CheckCustom(run,out var target,out var item)) return;
        if (!inputs.TryAction(InputBehavior.Custom,InputResource.Hands))
        {
            inputBlock = InputBlock.Resources;
            PublishCustom(run,Status.Deferred,Reason.Resources);
            return;
        }
        run.Attempt = context.SimulationStep;
        run.Calling = true;
        var provider = run.Registration;
        long start = Stopwatch.GetTimestamp();
        bool creating = run.Instance == null;
        try
        {
            if (creating)
            {
                run.Instance = provider.Provider.Create(run.Request) ?? throw new InvalidOperationException();
                provider.Report("Create",run.Id.Action.Scope,run.Attempt,start,false);
                if (!CheckCustom(run,out target,out item) || !CanWrite || stepKey != InputKey) return;
            }
            creating = false;
            var frame = new CustomActionContext(run.Id,actor,target,item,context.SimulationStep,
                context.SimulationTime,dt,run.Deadline-context.SimulationTime,run.Plan);
            start = Stopwatch.GetTimestamp();
            var result = run.Instance!.Tick(frame);
            bool invalid = !Enum.IsDefined(result.Progress) || result.Result is not { Length: <= 1024 };
            provider.Report("Tick",run.Id.Action.Scope,run.Attempt,start,invalid);
            if (!CheckCustom(run,out _,out _) || !CanWrite || stepKey != InputKey) return;
            if (invalid) { PublishCustom(run,Status.Faulted,Reason.InvalidResult); return; }
            var status = result.Progress switch
            {
                CustomActionProgress.Succeeded => Status.Succeeded,
                CustomActionProgress.Failed => Status.Failed,
                _ => Status.Running
            };
            PublishCustom(run,status,code:result.Code,result:result.Result);
        }
        catch (Exception)
        {
            provider.Report(creating ? "Create" : "Tick",run.Id.Action.Scope,run.Attempt,start,true);
            PublishCustom(run,Status.Faulted,creating ? Reason.CreateFault : Reason.TickFault);
        }
        finally
        {
            run.Calling = false;
            if (executing != run) run.Release(run.Attempt);
        }
    }
}
