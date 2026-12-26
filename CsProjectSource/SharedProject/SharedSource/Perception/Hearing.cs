using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Perception;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using X = Microsoft.Xna.Framework.Vector2;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    private readonly Dictionary<AITarget,long> audible = [];
    private readonly List<AITarget> silent = [];
    private readonly List<Noise> currentSounds = [];

    private void ClearHearing()
    {
        audible.Clear();
        silent.Clear();
        currentSounds.Clear();
    }

    private bool Hear(AITarget target, X point,Hull? hull,SoundClass category,out Noise sound)
    {
        sound = default;
        float range = target.SoundRange * (controller is HumanAIController human ? human.Hearing : 1);
        var listener = actor.WorldPosition;
        if (!(range > 0 && float.IsFinite(range)) || X.DistanceSquared(point,listener) > range*range ||
            !target.IsWithinSector(listener)) return false;
        // Do not invent an acoustic path across hulls or between water and an air space.
        float path;
        if (actor.CurrentHull is { } room && hull != null)
            path = room == hull ? X.Distance(listener,point) :
                room.GetApproximateDistance(listener,point,hull,range,distanceMultiplierPerClosedDoor:2);
        else if (actor.CurrentHull == null && hull == null && actor.InWater)
            path = X.Distance(listener,point);
        else return false;
        if (!float.IsFinite(path) || path < 0 || path > range) return false;
        sound = Senses.Locate(Point(listener),Point(point),path,range,category);
        return true;
    }

    // The world list also contains silent machinery. Build a candidate list once
    // per step, never a list of sounds heard. Keep currently quiet emitters with
    // a nonzero maximum so they can start sounding later in this same step.
    private static readonly List<AITarget> emitters = [];
    private static long emitterStep = -1;
    private static int targetCount;

    private static List<AITarget> SoundCandidates(long step)
    {
        var targets = AITarget.List;
        if (targets.Count < 128) return targets;
        if (emitterStep == step && targetCount == targets.Count) return emitters;
        emitters.Clear();
        foreach (var target in targets)
            if ((target.MaxSoundRange > 0 || target.SoundRange > 0) && target.Entity is Character or Item)
                emitters.Add(target);
        emitterStep = step;
        targetCount = targets.Count;
        return emitters;
    }

    private void SampleHearing()
    {
        long step = context.SimulationStep;
        currentSounds.Clear();
        if (Able && !returned)
        foreach (var target in SoundCandidates(step))
        {
            if (target.SoundRange <= 0) continue;
            var entity = target.Entity;
            if (entity == actor || entity is not (Character or Item) || target.ShouldBeIgnored()) continue;
            if (entity is Item item && (item.GetComponent<RangedWeapon>() != null ||
                item.GetRootInventoryOwner() == actor)) continue; // A decaying gun signal must not follow the shooter.
            Hull? room = entity is Character c ? c.CurrentHull : ((Item)entity).CurrentHull;
            // Player voice and movement share an AI target. Classify only unambiguous moving NPCs.
            var category = entity is Character { IsPlayer:false, TextChatVolume: <= 0 } moving &&
                moving.AnimController.Collider.LinearVelocity.LengthSquared() > 0.25f
                ? SoundClass.Movement : SoundClass.Unknown;
            if (!Hear(target,target.WorldPosition,room,category,out var sound)) continue;
            currentSounds.Add(sound);
            if (!audible.ContainsKey(target)) RecordSound(sound);
            audible[target] = step;
        }
        foreach (var pair in audible) if (pair.Value != step) silent.Add(pair.Key);
        foreach (var target in silent) audible.Remove(target);
        silent.Clear();
        sounds = currentSounds.Count == 0 ? [] : [..currentSounds];
    }

    private void RecordSound(Noise sound) => inbox!.Add(new(0,AgentRuntime.Registry.Step,
        AgentRuntime.Registry.Time,Change.Sound,Source.Hearing,Sound:sound));

    // Hook the actual launch, not the trigger or the weapon's AI range increase (which can be a dry fire).
    [HarmonyPatch(typeof(Projectile),nameof(Projectile.Shoot))]
    private static class Shot
    {
        private sealed class Stamp { public long Round = -1, Step = -1; }
        private static readonly ConditionalWeakTable<Item,Stamp> launches = new();

        [HarmonyPostfix]
        private static void Fired(Projectile __instance, Character __0)
        {
            if (!AgentRuntime.IsRunning || Active.Count == 0 ||
                __instance.Launcher is not { AiTarget: { } source } weapon || weapon.GetComponent<RangedWeapon>() == null) return;
            var stamp = launches.GetOrCreateValue(weapon);
            var now = AgentRuntime.Metrics;
            if (stamp.Round == now.RoundId && stamp.Step == AgentRuntime.Registry.Step) return;
            stamp.Round = now.RoundId;
            stamp.Step = AgentRuntime.Registry.Step;
            if (source.SoundRange <= 0 || source.ShouldBeIgnored()) return;
            var point = weapon.WorldPosition;
            var room = __0?.CurrentHull ?? weapon.CurrentHull;
            foreach (var observer in Active.Values)
            {
                if (observer.inbox == null || observer.actor == __0 || observer.returned || !observer.Able ||
                    !observer.LiveBinding) continue;
                if (observer.Hear(source,point,room,
                    SoundClass.Gunshot,out var sound)) observer.RecordSound(sound);
            }
        }
    }
}
