using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System.Runtime.CompilerServices;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    public bool EnableDirectedFire { get; init; }
    public bool EnableCoverFire { get; init; }
    public SensorKind AllowedSensors { get; init; } = SensorKind.Visual;

    // StatusHUD.Range and ThermalGoggles are client-only. Use the resolved
    // prefab on both authorities, including inherited equipment variants.
    private sealed record ThermalConfig(float Range);
    private static readonly ConditionalWeakTable<ItemPrefab, ThermalConfig> ThermalRanges = new();

    internal static bool InThermalRange(float range, float distanceSquared) =>
        range > 0 && float.IsFinite(range * range) && distanceSquared <= range * range;

    private bool ThermalNow(Character target)
    {
        if (target.Params.HideInThermalGoggles ||
            actor.Inventory?.GetItemInLimbSlot(InvSlotType.Head) is not { Removed: false, Condition: > 0 } head ||
            head.GetComponent<Wearable>() is not { IsActive: true } || !actor.HasEquippedItem(head)) return false;
        var config = ThermalRanges.GetValue(head.Prefab, static prefab =>
        {
            foreach (var hud in prefab.ConfigElement.GetChildElements("StatusHUD"))
                if (hud.GetAttributeBool("thermalgoggles", false))
                    return new(hud.GetAttributeFloat("range", 0));
            return new(0);
        });
        return InThermalRange(config.Range, Vector2.DistanceSquared(actor.WorldPosition, target.WorldPosition));
    }

    private SensorKind Detect(Character target, SensorKind allowed, bool visual, bool collectAll)
    {
        allowed &= AllowedSensors;
        var result = visual ? allowed & SensorKind.Visual : SensorKind.None;
        if (!target.Enabled) return SensorKind.None;
        if (!EnablePolicyCombat || !collectAll && result != 0) return result;
        if ((allowed & SensorKind.Thermal) != 0)
        {
            try { if (ThermalNow(target)) result |= SensorKind.Thermal; }
            catch (Exception) { /* A malformed wearable grants no fix. */ }
        }
        return result;
    }

    private bool Authorized(CombatRequest request) =>
        (!request.Directed || EnableDirectedFire) && (!request.AllowPenetration || EnableCoverFire) &&
        (!request.NeedsEnemy || (request.AllowedSensors & AllowedSensors) != 0);

    private CombatReason AcquireTarget(HumanAIController human, CombatRequest request, Character? enemy)
    {
        activeSensor = SensorKind.None;
        if (request.Directed) return CombatReason.None;
        if (Restricted && !StillDetected(request)) return CombatReason.SensorLost;
        if (enemy == null || Resolve(request.Target) != enemy || !enemy.Enabled || enemy.IsIncapacitated ||
            human.IsFriendly(enemy) || enemy.IsEscorted || !AIObjectiveFightIntruders.IsValidTarget(enemy, actor, false))
            return CombatReason.InvalidTarget;
        bool visible = VisibleNow(enemy);
        activeSensor = Detect(enemy, request.AllowedSensors, visible, collectAll: false);
        if (activeSensor == SensorKind.None)
            return request.AllowedSensors == SensorKind.Visual ? CombatReason.Occluded : CombatReason.SensorLost;
        if (!visible && !request.AllowPenetration) return CombatReason.Occluded;
        return CombatReason.None;
    }
}
