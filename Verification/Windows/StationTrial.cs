using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

// Hold an actual query result until the waiting-state check is finished.
internal sealed class StationTrial : IPolicy<ControlSnapshot,ControlIntent>
{
    readonly Harmony hook=new("AAF.Trial.RouteDelay");
    static bool waiting;
    static bool Deliver() => !waiting;

    readonly AICharacter actor,foe;
    readonly Vector2 origin;
    readonly Action<string> log;
    readonly NavigationState[] states=[NavigationState.Basic,NavigationState.Waiting,NavigationState.Holding,
        NavigationState.Arrived,NavigationState.Replanning];
    CharacterAgent agent;
    IAgentHandle handle;
    CharacterRef target;
    Item knife;

    int index,tick,hit,shot,stable;
    long sequence;
    bool contact,displaced,delayed;
    bool LeadIn => source==CombatSource.Vanilla && expected==NavigationState.Waiting && tick<180;
    NavigationState expected=>states[index%states.Length];
    CombatSource source=>index<states.Length?CombatSource.Policy:CombatSource.Vanilla;
    Vector2 goal=>origin+new Vector2(expected==NavigationState.Waiting?220:0,110);

    public StationTrial(AICharacter[] crew,Vector2 offset,Action<string> write)
    {
        actor=crew[0];foe=crew[1];origin=offset;log=write;
        foreach(var bot in crew.Skip(1))
        {
            bot.AIController.Enabled=false;
            bot.ClearInputs();
            bot.AnimController.TargetMovement=Vector2.Zero;
            bot.AnimController.Collider.ResetDynamics();
            bot.TeleportTo(origin+new Vector2(-720,110));
        }
        Prepare();
    }

    void Prepare()
    {
        tick=hit=shot=stable=0;
        contact=displaced=delayed=false;
        actor.AIController.Enabled=false;
        foe.SetOriginalTeamAndChangeTeam(actor.TeamID,true);
        foreach(var bot in new[]{actor,foe})
        {
            bot.CharacterHealth.RemoveAllAfflictions();
            bot.ClearInputs();
            bot.AnimController.Collider.ResetDynamics();
            bot.AnimController.TargetMovement=Vector2.Zero;
        }
        actor.TeleportTo(origin+new Vector2(0,110));
        foe.TeleportTo(origin+new Vector2(42,110));
        if(!actor.HeldItems.Any(i=>i.Prefab.Identifier=="divingknife".ToIdentifier()))
            Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["divingknife".ToIdentifier()],actor.Inventory,
                onSpawned:item=>{
                    if(!actor.Inventory.TryPutItem(item,actor,item.AllowedSlots.Where(s=>
                        (s&(InvSlotType.RightHand|InvSlotType.LeftHand))!=0)))
                        throw new Exception("Station kit");
                });
    }

    Intent Movement(Snapshot m)=> expected==NavigationState.Basic || LeadIn ? new(m.Version,Motion.Stop,default)
        :new(m.Version,Motion.Navigate,default){Goal=new(m.Goal,m.Version,Hold:expected!=NavigationState.Arrived)};

    public bool Tick()
    {
        if(++tick<120)return false;
        if(tick==120)
        {
            knife=actor.HeldItems.First(i=>i.Prefab.Identifier=="divingknife".ToIdentifier());
            if(expected==NavigationState.Waiting)
            {
                var type=typeof(CharacterAgent).Assembly.GetType("AdvancedAIFramework.Navigation.RouteQuery",true);
                hook.Patch(AccessTools.Method(type,"Read"),prefix:new HarmonyMethod(typeof(StationTrial),nameof(Deliver)));
                waiting=true;
            }
            actor.AIController.Enabled=true;
            ((HumanAIController)actor.AIController).ObjectiveManager.CreateAutonomousObjectives();
            agent=new(actor){EnablePolicyCombat=true,EnableVanillaCombat=true};
            agent.SetGoal(goal);
            if(!AgentRuntime.TryBind("Station",actor,agent,this,new(),out handle,out var err))
                throw new Exception("Station bind "+err);
            target=agent.TrackCharacter(foe);
            var s=agent.Observe();
            agent.ApplyAction(new(Movement(s.Movement),s.Epoch));
            log($"STATION provider={NavigationServices.Current.Provider} actor={actor.ID} target={foe.ID} expected={expected} source={source} leadIn={LeadIn}");
            CharacterAgent.Trace=line=>{
                if(line.StartsWith("query ") || line.StartsWith("route "))log(line);
                if(!line.Contains("writer=AAF "))return;

                if(hit==0 && contact && agent.Progress.State==expected && line.Contains("motion=Stop") &&
                    line.Contains("shoot=True") && line.Contains("source="+source) &&
                    line.Contains(source==CombatSource.Policy?"target="+foe.ID+" ":"enemy="+foe.ID))
                    shot=tick;
                log($"GUARD tick={tick} pos={actor.WorldPosition-origin} hp={foe.Vitality} {line}");
            };
        }
        // A native update before the first claim can stow the prepared item.
        // Finish fixture setup before contact, respecting the real equip timer.
        if(tick==124 && source==CombatSource.Policy)
        {
            bool stowed=!actor.HeldItems.Contains(knife);
            if(stowed && (!actor.HasItem(knife) || !actor.Inventory.TryPutItem(knife,actor,
                knife.AllowedSlots.Where(s=>(s&(InvSlotType.RightHand|InvSlotType.LeftHand))!=0))))
                throw new Exception("Station lost prepared weapon");
            if(!actor.HeldItems.Contains(knife) || knife.Condition<=0)
                throw new Exception("Station knife unavailable");
            log($"STATIONKIT item={knife.ID} stowed={stowed} reload={knife.GetComponent<MeleeWeapon>().reloadTimer}");
        }
        if(expected==NavigationState.Replanning)
        {
            if(!displaced && tick>=150 && agent.Progress.State==NavigationState.Holding)
            {
                actor.TeleportTo(origin+new Vector2(-140,110));
                displaced=true;
                log($"DISPLACED tick={tick} pos={actor.WorldPosition-origin}");
            }
            // Let real displacement trigger Replan. Inject only a bounded retry
            // delay, leaving authority, state, movement and combat untouched.
            if(displaced && !delayed && agent.Progress.State==NavigationState.Replanning)
            {
                AccessTools.Field(typeof(CharacterAgent),"blocked").SetValue(agent,true);
                AccessTools.Field(typeof(CharacterAgent),"retryAt").SetValue(agent,handle.Context.SimulationTime+3.5);
                delayed=true;
                log($"RETRY tick={tick} state={agent.Progress.State} reason={agent.Progress.Reason}");
            }
        }
        // Let native perception and aiming begin while stopped. Only a shot
        // AND a hit during Waiting count. Do not extend the real query timeout.
        if(tick==180 && source==CombatSource.Vanilla && expected==NavigationState.Waiting)
        {
            if(!contact || foe.Vitality<99.5f)throw new Exception("Invalid pre-query contact");
            log($"WAITCONTACT tick={tick} hp={foe.Vitality}");
        }
        if(!contact && tick>135 && agent.Progress.State==(LeadIn?NavigationState.Basic:expected))
        {
            foe.TeleportTo(actor.WorldPosition+new Vector2(42*actor.AnimController.Dir,0));
            foe.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
            contact=true;
        }
        if(hit==0 && shot>0 && tick>shot && tick-shot<=30 && foe.Vitality<99.5f && agent.Progress.State==expected)
        {
            hit=tick;
            foe.SetOriginalTeamAndChangeTeam(actor.TeamID,true);
            foe.TeleportTo(origin+new Vector2(-180,110));
            waiting=false;
        }
        var error=Vector2.Distance(actor.WorldPosition,goal);
        stable=hit>0 && error<=12.01f && (expected==NavigationState.Basic || agent.Progress.Arrived)?stable+1:0;
        if(stable<60 && tick<690)return false;
        log($"RESULT case={source}{expected} ok={stable>=60} shot={shot} hit={hit} stable={stable} error={error} state={agent.Progress.State} reason={agent.Progress.Reason}");
        CharacterAgent.Trace=null;
        waiting=false;
        handle.Dispose();
        if(expected==NavigationState.Waiting)hook.UnpatchSelf();
        if(++index==2*states.Length){log("DONE station");return true;}
        Prepare();
        return false;
    }

    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot input,CancellationToken token)
    {
        var m=input.Movement;
        var result=new ControlIntent(Movement(m),input.Epoch);
        if(m.Progress.State==expected || LeadIn)
        {
            if(source==CombatSource.Vanilla)result=result with {Source=source};
            else if(input.Targets.Contains(target))result=result with {Source=source,
                Request=new(++sequence,AdvancedAIFramework.Navigation.CombatAction.Engage,target,input.SimulationTime+.25)};
        }
        return ValueTask.FromResult(result);
    }
}
