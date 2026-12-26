using System.Collections.Immutable;
using Microsoft.Xna.Framework;
using Barotrauma;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    public ITaskProgressReader? TaskProgressReader { get; init; }
    public EventHistory<ActionReceipt> Receipts { get; } = new();
    public EventHistory<CombatFeedback> CombatEvents { get; } = new();
    public bool ObservePerception { get; init; }
    public bool EnablePrivilegedObservation { get; init; }
    public Func<NavigationDestruction>? AvailableTools { get; init; }
    private readonly Dictionary<ushort,(Character Actor,Sighting Last)> seen = [];
    private readonly Dictionary<ActionKind,(long Sequence,ActionStage Stage)> stages = [];
    private EventScope scope;
    private CombatFeedback? combatFeedback;

    private void RefreshScope()
    {
        EventScope current = new(context.RoundId,context.Id,context.EpisodeId);
        if (scope == current) return;
        scope = current;
        ResetPerception();
        ResetControl();
        Receipts.Reset(scope);
        CombatEvents.Reset(scope);
        stages.Clear();
        seen.Clear();
        combatFeedback = null;
    }
    private void Report(ActionKind kind,long sequence,ActionStage stage,ushort? targetId,string? reason = null)
    {
        if (generation == 0) return;
        RefreshScope();
        if (stages.TryGetValue(kind,out var old) && (sequence < old.Sequence ||
            sequence == old.Sequence && (old.Stage >= ActionStage.Completed || old.Stage == stage ||
            stage < old.Stage))) return;
        stages[kind] = (sequence,stage);
        Receipts.Add(new(scope,Progress.PlanId,generation,sequence,targetId,context.SimulationStep,kind,stage,reason));
    }
    private void ReportProgress()
    {
        if (Navigating(task.Motion))
        {
            var stage = Progress.State == NavigationState.Failed ? ActionStage.Failed :
                Progress.Arrived ? ActionStage.Completed : ActionStage.Working;
            Report(ActionKind.Navigation,task.Sequence,stage,task.Goal?.ItemId,Progress.Reason);
        }
        if (TaskProgressReader is { } reader)
        {
            var progress = reader.Read(Progress);
            Report(ActionKind.Task,task.Sequence,progress.Stage,task.Goal?.ItemId ?? task.Target,progress.Reason);
        }
    }
    // CanSeeTarget caches visibility across simulation steps. A stale positive
    // must never authorize reading a hidden character's current coordinates.
    private bool VisibleNow(Character other)
    {
        var animation = actor.AnimController;
        ISpatialEntity observer = animation.SimplePhysicsEnabled ? actor :
            animation.GetLimb(LimbType.Head) ?? animation.GetLimb(LimbType.Torso) ?? animation.MainLimb;
        return ISpatialEntity.IsCharacterVisible(other, observer);
    }

    private void RecordCombat()
    {
        if (source != CombatSource.Vanilla || !EnableVanillaCombat) return;
        ushort? visible = CombatTargetId is ushort id && Entity.FindEntityByID(id) is Character c &&
            VisibleNow(c) ? id : null;
        string? reason = CombatState switch
        {
            VanillaCombatState.Deferred when actor.IsClimbing => "Climbing",
            VanillaCombatState.Deferred when !CanWrite => "Control revoked",
            VanillaCombatState.Deferred => "Interaction or input busy",
            VanillaCombatState.Active when yieldedEnemy != null => "Vanilla owns movement and combat",
            VanillaCombatState.Active when visible == null => "Occluded",
            _ => null
        };
        var equipment = ReadCombatEquipment?.Invoke() ?? (null,null);
        combatFeedback = new(context.SimulationStep,CombatState,visible,reason,equipment.Item1,equipment.Item2,
            yieldedEnemy != null ? actor.IsKeyDown(InputType.Aim) : combatAim,
            yieldedEnemy != null ? actor.IsKeyDown(InputType.Shoot) : combatShoot);
        CombatEvents.Add(combatFeedback.Value);
    }
    public Func<(bool? WeaponReady,bool? AmmunitionReady)>? ReadCombatEquipment { get; init; }

    internal static Sighting? ObserveTarget(ushort observer,ushort id,Sighting? last,Vector2? visible,double now) =>
        visible is Vector2 point ? new(observer,id,true,point,now) :
        last is Sighting prior ? prior with { Visible=false } : null;

    private Perception ObserveSight()
    {
        foreach (var id in seen.Keys.ToArray())
            if (Entity.FindEntityByID(id) != seen[id].Actor) seen.Remove(id);
        foreach (var other in Character.CharacterList)
        {
            if (other == actor || other.Removed) continue;
            var contact = ObserveTarget(actor.ID,other.ID,seen.TryGetValue(other.ID,out var old) ? old.Last : null,
                VisibleNow(other) ? other.WorldPosition : null,context.SimulationTime);
            if (contact is Sighting sight) seen[other.ID] = (other,sight);
        }
        return new(actor.ID,[..seen.Values.Select(x => x.Last).OrderBy(x => x.Target)]);
    }
    /// <summary>Explicit training data, never included in Observe(). Only call on the simulation thread.</summary>
    public ImmutableArray<(ushort Id,Vector2 Position,Vector2? Goal)> ObservePrivileged()
    {
        if (!EnablePrivilegedObservation) throw new InvalidOperationException("Training observation disabled");
        return [..Character.CharacterList.Where(c => !c.Removed).Select(c => (c.ID,c.WorldPosition,
            c.AIController is { } ai && Active.TryGetValue(ai,out var agent) && agent.task.Goal != null
                ? (Vector2?)agent.destination.World : null))];
    }
}
