using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

// Offline and loopback only. Exercise a real PFO reset while a tool is in use,
// then withhold snapshots on a fresh order through the recovery deadline.
internal sealed class SessionTrial : IPolicy<ControlSnapshot,ControlIntent>
{
    readonly AICharacter actor;
    readonly Action<string> log;
    readonly Vector2 origin;
    readonly Type api;
    readonly Door barrier;
    readonly Harmony hook=new("AAF.Trial.Session");
    static bool withholding;
    static bool PublishSnapshot() => !withholding;
    IAgentHandle handle;
    CharacterAgent agent;
    Item cutter,tank;
    int tick,cuts,stage,reset,previousCuts,stable,terminal,commands,deferrals;
    bool stopped,cleared,unsafeInput;
    long initialRequest;

    public SessionTrial(AICharacter[] crew,Vector2 offset,Action<string> write)
    {
        actor=crew[0]; origin=offset; log=write;
        if (NavigationServices.Current?.Provider!="PFO") throw new Exception("PFO required");
        var assembly=AppDomain.CurrentDomain.GetAssemblies().Single(a=>
            a.GetName().Name is "PathFindingOverhaulClient" or "PathFindingOverhaulServer");
        api=assembly.GetType("PathFindingOverhaul.NavMeshQuery",true);
        hook.Patch(AccessTools.Method(assembly.GetType("PathFindingOverhaul.QueryPool"),"Publish"),
            prefix:new HarmonyMethod(typeof(SessionTrial),nameof(PublishSnapshot)));
        actor.AIController.Enabled=false;
        actor.TeleportTo(origin+new Vector2(-228,110));
        foreach(var bot in crew.Skip(1))
        {
            bot.AIController.Enabled=false;
            bot.TeleportTo(origin+new Vector2(180,110));
        }
        var doors=Item.ItemList.Where(i=>i.Submarine==actor.Submarine)
            .Select(i=>i.GetComponent<Door>()).Where(d=>d!=null).ToArray();
        barrier=doors.MinBy(d=>Vector2.DistanceSquared(d.Item.WorldPosition,origin+new Vector2(-512,104)));
        foreach(var door in doors)door.IsJammed=true;
        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["plasmacutter".ToIdentifier()],actor.Inventory,
            onSpawned: item=>{
                cutter=item;
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["oxygentank".ToIdentifier()],item.OwnInventory,
                    onSpawned: oxygen=>tank=oxygen);
            });
        log($"SESSION provider=PFO actor={actor.ID} door={barrier.Item.ID} initial={barrier.Item.Condition}");
    }

    ClearanceResult Cut(AICharacter bot,NavigationDestructionTarget target,float dt)
    {
        if(barrier.Item.ID!=target.EntityId || !actor.HasItem(cutter))return ClearanceResult.Denied;
        var tool=cutter.GetComponent<RepairTool>();
        if(!tool.HasRequiredContainedItems(actor,false))return ClearanceResult.Denied;
        if(!actor.HeldItems.Contains(cutter) && !actor.Inventory.TryPutItem(cutter,actor,
            cutter.AllowedSlots.Where(s=>(s&(InvSlotType.RightHand|InvSlotType.LeftHand))!=0)))return ClearanceResult.Denied;
        var dir=Vector2.Normalize(target.AimPoint-actor.AnimController.AimSourceWorldPos);
        actor.CursorPosition=actor.AnimController.AimSourcePos+dir*250;
        actor.SetInput(InputType.Aim,false,true);
        if(cutter.body!=null && Vector2.Dot(VectorExtensions.Forward(cutter.body.TransformedRotation),dir)>.85f)
        {
            cutter.UseItemComponent(tool,dt,actor);
            cuts++;
        }
        if(barrier.IsBroken || barrier.Item.Condition<=0)
        {
            actor.SetInput(InputType.Aim,false,false);
            log($"CLEARED step={handle.Context.SimulationStep} door={barrier.Item.ID} hits={cuts} tank={tank.Condition} arrived={agent.Progress.Arrived}");
            cleared=true;
            return ClearanceResult.Cleared;
        }
        return ClearanceResult.Working;
    }

    void Reset(int next)
    {
        stage=next;
        reset=tick;
        stopped=false;
        previousCuts=cuts;
        initialRequest=agent.Progress.Request;
        withholding=true;
        AccessTools.Method(api,"Reset").Invoke(null,null);
        log($"RESET stage={stage} tick={tick} cuts={cuts} request={initialRequest}");
    }

    public bool Tick()
    {
        if(++tick>3300)throw new Exception($"Session stalled stage={stage} cuts={cuts} state={agent?.Progress.State} reason={agent?.Progress.Reason}");
        if(tick<90)return false;
        if(tick==90)
        {
            if(tank==null || !barrier.IsFullyClosed)throw new Exception("Missing kit or barrier");
            actor.AIController.Enabled=true;
            agent=new(actor){EnableVanillaCombat=true,AvailableTools=()=>NavigationDestruction.Door,ClearObstacle=Cut};
            agent.SetGoal(origin+new Vector2(-730,110));
            if(!AgentRuntime.TryBind("Session",actor,agent,this,new(),out handle,out var err))
                throw new Exception("Session bind "+err);
            CharacterAgent.Trace=line=>{
                if(!line.Contains("writer=AAF "))return;
                if(agent.Progress.State==NavigationState.Clearing)
                {
                    if(line.Contains("result=Deferred"))deferrals++;
                    else unsafeInput=true;
                }
                log($"SESSION tick={tick} pos={actor.WorldPosition-origin} {line}");
            };
        }
        var p=agent.Progress;
        if(NavigationServices.Current?.Provider=="WayPoint") throw new Exception("Unexpected fallback");
        if(stage==0 && cuts>2)Reset(1);
        else if(stage is 1 or 4)
        {
            if(NavigationServices.Current==null && p.State==NavigationState.Waiting)
            {
                if(actor.AnimController.TargetMovement!=Vector2.Zero || cuts!=previousCuts)
                    throw new Exception("Writes during outage");
                if(!stopped)log($"STOP stage={stage} tick={tick} cuts={cuts}");
                stopped=true;
            }
            if(stage==1 && tick-reset>=60)
            {
                if(!stopped)throw new Exception("Did not stop");
                withholding=false;
                stage=2;
            }
            if(stage==4 && p.State==NavigationState.Failed && p.QueryStatus==NavigationStatus.RecoveryTimeout)
            {
                terminal=tick;
                commands=agent.Commands;
                stage=5;
                withholding=false;
            }
        }
        else if(stage==2)
        {
            stable=p.Arrived && p.State==NavigationState.Holding && Vector2.Distance(actor.WorldPosition,origin+new Vector2(-730,110))<=12.01f?stable+1:0;
            if(stable>=60)
            {
                bool ok=cleared && cuts>previousCuts && p.Request>initialRequest && deferrals>0 &&
                    !unsafeInput && NavigationServices.Current?.Provider=="PFO";
                log($"RESULT case=clearRecover ok={ok} tick={tick} request={p.Request} stable={stable} cuts={cuts} deferred={deferrals} unsafe={unsafeInput}");
                agent.SetGoal(origin+new Vector2(-210,110));
                stage=3;
            }
        }
        else if(stage==3 && p.State==NavigationState.Following)Reset(4);
        else if(stage==5 && tick-terminal>=90)
        {
            bool ok=stopped && commands==agent.Commands && cuts==previousCuts && p.State==NavigationState.Failed &&
                p.QueryStatus==NavigationStatus.RecoveryTimeout;
            log($"RESULT case=sessionTimeout ok={ok} tick={tick} elapsed={terminal-reset} commands={agent.Commands-commands} status={p.QueryStatus}");
            CharacterAgent.Trace=null;
            handle.Dispose();
            hook.UnpatchSelf();
            log("DONE session");
            return true;
        }
        return false;
    }

    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot input,CancellationToken token)
    {
        var m=input.Movement;
        return ValueTask.FromResult(new ControlIntent(new(m.Version,Motion.Navigate,default)
            {Goal=new NavigationGoal(m.Goal,m.Version){AllowedDestruction=NavigationDestruction.Door}},
            input.Epoch,Source:CombatSource.Vanilla));
    }
}
