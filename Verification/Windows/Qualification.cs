using AAFExample;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System.Reflection;
using System.Reflection.Emit;
using System.Collections;
using System.Collections.Immutable;
using BAction=AdvancedAIFramework.Navigation.CombatAction;

// Test-only replacement entry point for the two isolated qualification builds.
internal sealed class TrialSequence(string mode, Action<string> log):IPolicy<ControlSnapshot,ControlIntent>
{
    SafetyTrial safety;
    static readonly Harmony hook=new("AAF.R6.AdmissionTrial");
    static int injected;
    static bool omit,failB,failC;
    static void B(){if(failB){injected++;throw new InvalidOperationException("Injected B failure");}}
    static void C(){if(failC){injected++;throw new InvalidOperationException("Injected C failure");}}
    static bool Input()=>!omit;
    public static bool Handles(string mode)=>mode is "safety" or "qualify" or "lifecycle";
#if CLIENT
    Character replacement, previousPlayer;
    int lastCommands;
    bool staleRejected;
    private Character CreateTarget(ushort id=0)
    {
        var c=Character.Create(bots[0].SpeciesName,origin+new Vector2(200,110),"E6Identity",
            id:id,createNetworkEvent:false,spawnInitialItems:false);
        c.AIController.Enabled=false;
        c.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
        return c;
    }

    private void Lifecycle()
    {
        if(GameMain.NetworkMember!=null)throw new Exception("Offline test only");
        var gate=AccessTools.Field(typeof(CharacterAgent),"ControlAvailable");
        bool enabled=(bool)gate.GetValue(null);
        try
        {
            gate.SetValue(null,false);
            if(AgentRuntime.TryBind("Blocked",bots[0],new CharacterAgent(bots[0]),this,new(),out var h,out var err))
            {
                h.Dispose();
                throw new Exception("Core availability gate bypassed");
            }
            log($"GATE result={err} previous={enabled}");
        }
        finally { gate.SetValue(null,enabled); }
        label="lifecycle";
        bots[0].TeleportTo(origin+new Vector2(-276,110));
        Bind();
        replacement=CreateTarget();
        enemy=agents[0].TrackCharacter(replacement);
        log($"START lifecycle provider={NavigationServices.Current?.Provider} id={enemy.EntityId}");
    }
    private bool LifeTick()
    {
        var agent=agents[0];
        if(step==27)
        {
            if(!agent.Observe().Targets.Contains(enemy))throw new Exception("Original invisible");
            ushort id=enemy.EntityId;
            replacement.Remove();
            replacement=CreateTarget(id);
            if(!ReferenceEquals(Entity.FindEntityByID(id),replacement))throw new Exception("No ID reuse");
            var fresh=agent.TrackCharacter(replacement);
            if(agent.UntrackCharacter(enemy)||fresh==enemy||fresh.EntityId!=id)
                throw new Exception("Token alias");
            log($"REUSED id={id} old={enemy.Revision} new={fresh.Revision}");
        }
        if(step==80)
        {
            var feedback=agent.RequestEvents.Read(default).Events;
            staleRejected=feedback.Any(x=>x.Value.Reason==CombatReason.InvalidTarget) &&
                !feedback.Any(x=>x.Value.LastAttemptStep!=0) && agent.Progress.Request==1;
            log($"STALE rejected={staleRejected} requests={agent.Progress.Request} commands={agent.Commands}");
            replacement.Remove();
        }
        if(step==100)
        {
            previousPlayer=Character.Controlled;
            lastCommands=agent.Commands;
            Character.Controlled=bots[0];
        }
        if(step<125)return false;
        bool player=Character.Controlled==bots[0] && lastCommands>0 && lastCommands==agent.Commands && members[0].State==AgentState.Stopped;
        Character.Controlled=previousPlayer;
        log($"DONE lifecycle rejected={staleRejected} player={player} before={lastCommands} after={agent.Commands} state={members[0].State}");
        members[0].Dispose();
        return true;
    }
#endif
    AICharacter[] bots;
    Vector2 origin;
    int phase=-1,step,owner,swaps,orders;
    string label;
    TeamReservations book;
    readonly MasterAgent[] masters=new MasterAgent[2];
    readonly IAgentGroupHandle<ControlSnapshot,ControlIntent>[] groups=new IAgentGroupHandle<ControlSnapshot,ControlIntent>[2];
    readonly CharacterAgent[] agents=new CharacterAgent[2];
    readonly IAgentHandle[] members=new IAgentHandle[2];
    CharacterRef enemy;
    long sequence;
    bool ready,reentered,delivered;
    int before,completed;
    static readonly string[] names=["RequireAll","Independent","external","missing","policyFault","vanillaFault","unauthorized","reentry","disabled"];
    public void Start(AICharacter[] crew,Vector2 offset)
    {
        bots=crew; origin=offset;
        if(mode=="safety"){safety=new(crew,offset,log);return;}
#if CLIENT
        if(mode=="lifecycle"){Lifecycle();return;}
#endif
        var type=typeof(CharacterAgent);
        var transpiler=AccessTools.Method(AccessTools.Inner(type,"ControllerPatch"),"Transpiler");
        foreach(int count in new[]{0,2})
        {
            var method=AccessTools.Method(typeof(AIController),"Update",[typeof(float)]);
            var input=Enumerable.Range(0,count).Select(_=>new CodeInstruction(OpCodes.Callvirt,method)).ToArray();
            try{
                var output=(IEnumerable)transpiler.Invoke(null,[input]);
                foreach(var _ in output){}
                throw new Exception("Unexpected dispatch count accepted");
            }catch(InvalidOperationException){log($"MISMATCH rejected={count}");}
        }
        hook.Patch(AccessTools.Method(type,"Engage"),prefix:new HarmonyMethod(typeof(TrialSequence),"B"));
        hook.Patch(AccessTools.Method(type,"RunCombat"),prefix:new HarmonyMethod(typeof(TrialSequence),"C"));
        hook.Patch(AccessTools.Method(AccessTools.Inner(type,"InputPatch"),"Prefix"),prefix:new HarmonyMethod(typeof(TrialSequence),"Input"));
        log($"QUAL provider={NavigationServices.Current?.Provider} actors={bots[0].ID},{bots[1].ID}");
        Next();
    }
    void Next()
    {
        label=names[++phase];step=0;ready=false;injected=orders=swaps=0;owner=-1;
        log($"BEGIN {label}");
        for(int i=0;i<bots.Length;i++)
        {
            var bot=bots[i];bot.AIController.Enabled=i==0||i==1&&phase<2;
            bot.SetOriginalTeamAndChangeTeam(bots[0].TeamID,true);
            bot.ClearInputs();bot.AnimController.TargetMovement=Vector2.Zero;bot.AnimController.Collider.ResetDynamics();
            bot.TeleportTo(origin+new Vector2(i==0?-250:i==1?210:420,110));
        }
        if(phase<2)
        {
            book=new();
            for(int i=0;i<2;i++)
            {
                var master=masters[i]=new([new TeamTask("shared",origin+new Vector2(-45,110),QueryPath:false)],book);
                if(!AgentRuntime.TryCreateGroup("Test",master,new TeamPolicy(),new(){MissingMemberPolicy=phase==0?MissingMemberPolicy.RequireAll:MissingMemberPolicy.Independent},out var group,out var error))throw new Exception("group "+error);
                groups[i]=group;
                var agent=agents[i]=new(bots[i]);
                if(!group.TryBind(bots[i],agent,out members[i],out error))throw new Exception("member "+error);
                master.Track(members[i].Id,()=>agent.Progress);
            }
        }
        else
        {
            omit=label=="missing";failB=label=="policyFault";failC=label=="vanillaFault";
            Bind();
            if(label=="reentry")CharacterAgent.Trace=line=>{
                if(reentered||!line.Contains("writer=input"))return;
                reentered=true;long old=members[0].Context.SimulationStep;
                var prior=agents[0];members[0].Dispose();Bind();
                log($"REENTER old={old} new={members[0].Context.SimulationStep} prior={prior.Commands}");
            };
        }
    }
    void Bind()
    {
        var agent=agents[0]=new(bots[0]){EnablePolicyCombat=label!="unauthorized",EnableVanillaCombat=true};
        agent.SetGoal(origin+new Vector2(234,110));
        if(!AgentRuntime.TryBind("Qualification",bots[0],agent,this,new(),out members[0],out var error))throw new Exception("bind "+error);
        enemy=agent.TrackCharacter(bots[1]);
    }
    void GroupStep()
    {
        var lease=book.Owner("shared");
        var current=lease==null?-1:lease.Value.BindingId==members[0].Id?0:1;
        if(current!=owner){log($"LEASE case={label} tick={step} old={owner} new={current} version={book.Version}");owner=current;}
        int active=0;
        for(int i=0;i<2;i++)
        {
            var p=agents[i].Progress;
            if(p.Station=="shared" && p.State!=NavigationState.Cancelled && agents[i].LastExecutionStep==members[i].Context.SimulationStep && !agents[i].Observe().Returned)
            {
                if(i!=current)throw new Exception("Execution without lease");
                active++;
            }
        }
        if(active>1)throw new Exception("Duplicate lease");
        if(!ready && current>=0 && agents[current].Progress.Arrived)
        {
            before=current;ready=true;masters[current].SetOrder(members[current].Id,ControlOrder.Return);
            log($"ORDER at={step} winner={current} arrived=True");
        }
        if(ready && current==1-before && agents[before].Observe().Returned && swaps==0)
        {
            swaps++;log($"TRANSFER tick={step} to={current} released={before}");
        }
        if(swaps==1 && current==1-before && agents[current].Progress.Arrived)
        {
            masters[current].SetOrder(members[current].Id,ControlOrder.Return);
            swaps=2;
        }
        if(swaps==2 && lease==null && agents[1-before].Observe().Returned)
        {
            masters[before].SetOrder(members[before].Id,ControlOrder.Retake);
            swaps=3;
        }
        if(swaps==3 && current==before && !agents[before].Observe().Returned && agents[before].Progress.Arrived)swaps=4;
    }
    public bool Tick()
    {
        if(safety!=null)return safety.Tick();
        step++;
#if CLIENT
        if(mode=="lifecycle")return LifeTick();
#endif
        if(phase<2)
        {
            GroupStep();
            if(step<660 && swaps<4)return false;
            var commits=groups[0].Metrics.Committed+groups[1].Metrics.Committed;
            foreach(var g in groups)g.Dispose();
            bool released=book.Owner("shared")==null;
            bool ok=swaps==4&&released&&commits>=3;
            if(ok)completed++;
            log($"CHECK {label} ok={ok} progress={swaps} released={released} commits={commits}");
        }
        else
        {
            var bot=bots[0];
            if(label=="external" && step==15)bot.SetInput(InputType.Aim,false,true);
            if(label=="external" && step==45){delivered=bot.IsKeyDown(InputType.Aim);bot.SetInput(InputType.Aim,false,false);}
            if(label=="disabled" && step==35){before=agents[0].Commands;bot.AIController.Enabled=false;}
            if(step<245)return false;
            var agent=agents[0];
            var feedback=agent.RequestEvents.Read(default).Events.Select(x=>x.Value).ToArray();
            bool ok=label switch{
                "disabled"=>agent.Commands==before,
                "external"=>delivered && feedback.Any(x=>x.Status==CombatStatus.Deferred && x.Reason==CombatReason.Conflict),
                "missing"=>feedback.Any(x=>x.Reason==CombatReason.MissingInputPhase) && injected==0,
                "policyFault" or "vanillaFault"=>injected==1 && feedback.Any(x=>x.Status==CombatStatus.Faulted),
                "unauthorized"=>feedback.Any(x=>x.Reason==CombatReason.Unauthorized),
                "reentry"=>reentered,
                _=>false
            };
            if(label!="disabled")ok&=agent.Progress.Arrived && agent.Commands>150;
            log($"CHECK {label} ok={ok} injected={injected} commands={agent.Commands} arrived={agent.Progress.Arrived} state={agent.Progress.State} external={delivered} reasons={string.Join(",",feedback.Select(x=>x.Reason).Distinct())}");
            if(ok)completed++;
            CharacterAgent.Trace=null;omit=failB=failC=false;members[0].Dispose();bot.AIController.Enabled=true;
        }
        if(phase+1==names.Length){hook.UnpatchSelf();log($"DONE qualify completed={completed}/{names.Length}");return true;}
        Next();return false;
    }
    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot s,CancellationToken cancel)
    {
        var m=s.Movement;
        var value=new ControlIntent(new(m.Version,Motion.Navigate,default){Goal=new(m.Goal,m.Version)},s.Epoch);
        if(label=="lifecycle" && s.Targets.Contains(enemy))
            value=value with{Source=CombatSource.Policy,Request=new(++sequence,BAction.Engage,enemy,s.SimulationTime+.3)};
        if(label is "external" or "missing" or "vanillaFault")value=value with{Source=CombatSource.Vanilla};
        if(label is "policyFault" or "unauthorized" && s.Targets.Contains(enemy))
            value=value with{Source=CombatSource.Policy,Request=new(++sequence,BAction.Engage,enemy,s.SimulationTime+.3)};
        return ValueTask.FromResult(value);
    }
}
