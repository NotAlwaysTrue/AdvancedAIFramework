using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

internal sealed class TransitionTrial : IPolicy<ControlSnapshot, ControlIntent>
{
    readonly AICharacter actor, first;
    readonly Character second;
    readonly Vector2 origin;
    readonly Action<string> log;
    readonly Harmony hook = new("AAF.Trial.ReturnLadder");
    static AICharacter native;
    static Item ladder;
    static bool selected;
    int step,quiet;
    bool combat,switched,removed,climbed,seenFirst,seenSecond;
    IAgentHandle handle;
    CharacterAgent agent;

    public TransitionTrial(AICharacter[] bots,Vector2 offset,Action<string> write)
    {
        actor=bots[0]; first=bots[1]; origin=offset; log=write;
        second=bots.Length>2? bots[2] : Character.Create(actor.SpeciesName,origin+new Vector2(-150,110),
            "handoff",createNetworkEvent:false,spawnInitialItems:false);
        first.AIController.Enabled=second.AIController.Enabled=false;
        first.SetOriginalTeamAndChangeTeam(actor.TeamID,true);
        second.SetOriginalTeamAndChangeTeam(actor.TeamID,true);
        actor.TeleportTo(origin+new Vector2(-2416,622));
        ladder=Item.ItemList.Where(i=>i.Submarine==actor.Submarine && i.GetComponent<Ladder>()!=null)
            .MinBy(i=>Vector2.DistanceSquared(i.WorldPosition,origin+new Vector2(-2416,870)));
        hook.Patch(AccessTools.Method(typeof(HumanAIController),"Update",[typeof(float)]),
            postfix:new HarmonyMethod(typeof(TransitionTrial),"SelectLadder"));
        log($"HANDOFF provider={NavigationServices.Current.Provider} actor={actor.ID} ladder={ladder.ID}");
        Bind(new(-2416,1134));
    }

    // Force the previously intermittent native selection inside a real native update.
    static void SelectLadder(HumanAIController __instance)
    {
        if(native==null || native.AIController!=__instance || selected)return;
        if(!native.IsClimbing)ladder.TryInteract(native,forceSelectKey:true);
        selected=native.IsClimbing && native.SelectedSecondaryItem==ladder;
    }

    void Bind(Vector2 goal)
    {
        agent=new(actor){EnableVanillaCombat=true};
        agent.SetGoal(origin+goal);
        if(!AgentRuntime.TryBind("Transition",actor,agent,this,new(),out handle,out var error))
            throw new Exception("bind "+error);
        CharacterAgent.Trace=line=>{
            if(!line.Contains("writer=AAF ") && !line.Contains("writer=vanilla "))return;
            if(actor.IsClimbing && selected && line.Contains("writer=AAF "))climbed=true;
            if(agent.CombatTargetId==first.ID)seenFirst=true;
            if(switched && agent.CombatTargetId==second.ID)seenSecond=true;
            log($"TRANSITION tick={step} pos={actor.WorldPosition-origin} first={first.Vitality} second={second.Vitality} {line}");
        };
    }

    public bool Tick()
    {
        step++;
        if(!combat)
        {
            if(step==45)
            {
                var s=agent.Observe();
                agent.ApplyAction(new(new(s.Movement.Version,Motion.Stop,default),s.Epoch,ControlOrder.Return));
                native=actor;
            }
            if(step==65)log($"NATIVE selected={selected} climb={actor.IsClimbing} returned={agent.Observe().Returned}");
            if(step<700 && !(climbed && agent.Progress.Arrived))return false;
            var ok=selected && climbed && agent.Progress.Arrived && !actor.IsClimbing && !agent.Observe().Returned;
            log($"RESULT case=ladderRetake ok={ok} selected={selected} climbed={climbed} state={agent.Progress.State} reason={agent.Progress.Reason}");
            handle.Dispose();native=null;hook.UnpatchSelf();
            combat=true;step=0;
            if(actor.IsClimbing)actor.StopClimbing();
            foreach (var bot in new Character[]{actor,first,second})
            {
                bot.ClearInputs();
                bot.AnimController.TargetMovement=Vector2.Zero;
                bot.AnimController.Collider.ResetDynamics();
            }
            actor.TeleportTo(origin+new Vector2(-276,110));
            first.TeleportTo(origin+new Vector2(224,110));
            second.TeleportTo(origin+new Vector2(-180,110));
            ((HumanAIController)actor.AIController).ObjectiveManager.CreateAutonomousObjectives();
            Bind(new(234,110));
            return false;
        }
        if(step==15)first.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
        if(!switched && seenFirst && first.Vitality<99.5f)
        {
            switched=true;
            float distance=Math.Abs(first.WorldPosition.X-actor.WorldPosition.X);
            first.SetOriginalTeamAndChangeTeam(actor.TeamID,true);
            first.TeleportTo(origin+new Vector2(-180,110));
            // Keep the replacement threat in the native field of view even if the
            // first hit occurred after passing the target and turning around.
            float facing=actor.AnimController.Dir;
            // Match a ranged first encounter with a ranged replacement. Preserve
            // the same short reach on either side for a close combat encounter.
            float x=234+facing*(distance>100 ? Math.Min(distance,200) : 28);
            second.ClearInputs();
            second.AnimController.TargetMovement=Vector2.Zero;
            second.AnimController.Collider.ResetDynamics();
            second.TeleportTo(origin+new Vector2(x,110));
            second.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
            log($"CHANGE first={first.ID} next={second.ID} tick={step} facing={facing} x={x} firstDistance={distance} held={string.Join(",",actor.HeldItems.Select(i=>i.Prefab.Identifier))}");
        }
        if(switched && !removed && step%60==0)
            log($"SENSE dx={second.WorldPosition.X-actor.WorldPosition.X} facing={actor.AnimController.Dir} visible={actor.CanSeeTarget(second)} friendly={((HumanAIController)actor.AIController).IsFriendly(second)} hull={actor.CurrentHull==second.CurrentHull} controller={((HumanAIController)actor.AIController).ObjectiveManager.CurrentObjective?.GetType().Name}");
        if(!removed && seenSecond && second.Vitality<99.5f)
        {
            removed=true;
            second.SetOriginalTeamAndChangeTeam(actor.TeamID,true);
            second.TeleportTo(origin+new Vector2(-140,110));
            log($"GONE tick={step}");
        }
        quiet=removed && !agent.CombatTargetId.HasValue && agent.Progress.Arrived ? quiet+1:0;
        if(quiet<60 && step<1150)return false;
        log($"RESULT case=change ok={quiet>=60} tick={step} first={seenFirst} second={seenSecond} removed={removed} quiet={quiet} state={agent.Progress.State}");
        CharacterAgent.Trace=null;
        handle.Dispose();
        log("DONE handoff");
        return true;
    }

    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot s,CancellationToken token)
    {
        var m=s.Movement;
        if (!combat && (!selected))
            return ValueTask.FromResult(new ControlIntent(new(m.Version,Motion.Stop,default),s.Epoch));
        return ValueTask.FromResult(new ControlIntent(new(m.Version,Motion.Navigate,default){Goal=new(m.Goal,m.Version)},
            s.Epoch,s.Returned?ControlOrder.Retake:ControlOrder.Keep,combat?CombatSource.Vanilla:CombatSource.Off));
    }
}
