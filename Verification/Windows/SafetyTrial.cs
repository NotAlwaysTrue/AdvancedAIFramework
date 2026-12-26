using System.Reflection.Emit;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using PolicyProbe;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Framework = AdvancedAIFramework.Plugin;

// The isolated fixture changes lifecycle state. Only Recorder decides how to move.
internal sealed class SafetyTrial
{
    sealed class Unsupported(Character actor):AIController(actor)
    {
        public override bool Escape(float dt)=>false;
        public override bool TryGetAttackTarget<T>(out T target){target=default;return false;}
    }

    static readonly Harmony capture=new("AAF.Trial.Capture");
    static readonly Harmony fixture=new("AAF.Trial.ChangedDispatch");
    static Framework plugin;
    static void Capture(Framework __instance)=>plugin=__instance;
    static void Forward(AIController ai,float dt)=>ai.Update(dt);
    // Preserve behavior but change the virtual call site before installing AAF.
    static IEnumerable<CodeInstruction> Shift(IEnumerable<CodeInstruction> instructions)
    {
        var method=AccessTools.Method(typeof(AIController),"Update",[typeof(float)]);
        foreach(var code in instructions)
        {
            if(code.Calls(method)){code.opcode=OpCodes.Call;code.operand=AccessTools.Method(typeof(SafetyTrial),"Forward");}
            yield return code;
        }
    }

    readonly AICharacter actor;
    readonly Vector2 origin;
    readonly Action<string> log;
    readonly object registry=AccessTools.Field(typeof(AgentRuntime),"Registry").GetValue(null);
    readonly string provider=NavigationServices.Current.Provider;
    CharacterAgent agent;
    IAgentHandle handle;
    int step,prior,passed;
    Recorder strategy;
    long lastRound;
    void CheckScope()
    {
        if (!strategy.Frames.TryPeek(out var frame) || frame.Scope.Binding!=handle.Id ||
            frame.Scope.Round<=lastRound || frame.Delta.Events.Any(e=>e.Order!=null))
            throw new Exception("stale or missing observation after lifecycle transition");
        lastRound=frame.Scope.Round;
        agent.ReportOrder(new("must not survive"));
    }
    Func<bool> authority;
    Character previous;
    const string owner="AdvancedAIFramework.CharacterControl";
    static int Installed()=>Harmony.GetAllPatchedMethods().Count(m=>Harmony.GetPatchInfo(m).Owners.Contains(owner));
    static bool Gate=>(bool)AccessTools.Field(typeof(CharacterAgent),"ControlAvailable").GetValue(null);

    public SafetyTrial(AICharacter[] bots,Vector2 offset,Action<string> write)
    {
        actor=bots[0]; origin=offset; log=write;
        foreach(var bot in bots.Skip(1))bot.AIController.Enabled=false;
        capture.Patch(AccessTools.Method(typeof(Framework),"Update"),prefix:new HarmonyMethod(typeof(SafetyTrial),"Capture"));
        log($"SAFETY provider={provider} actor={actor.ID}");
        Bind();
    }

    void Bind()
    {
        actor.TeleportTo(origin+new Vector2(-260,110));
        agent=new(actor);
        var goal=origin+new Vector2(210,110);
        strategy=new(){Action=new(Movement.Navigate,new(goal.X,goal.Y))};
        if(!CharacterPolicies.TryBind("Safety",actor,agent,strategy,new(),out handle,out var error))
            throw new Exception($"bind {error} gate={Gate} provider={NavigationServices.Current?.Provider}");
    }

    bool Reject()
    {
        bool success=CharacterPolicies.TryBind("Denied",actor,new CharacterAgent(actor),strategy,new(),out var invalid,out var error);
        if(success)invalid.Dispose();
        return !success && error==BindError.AttachFailed;
    }
    void Check(string label,bool ok)
    {
        log($"PROOF {label} ok={ok} tick={step} commands={agent.Commands} before={prior} state={handle.State} gate={Gate} patches={Installed()} service={NavigationServices.Current?.Provider}");
        if(!ok)throw new Exception(label);
        passed++;
    }
    bool Stopped=>prior>0 && agent.Commands==prior && handle.State.ToString()=="Stopped";

    public bool Tick()
    {
        step++;
        var field=AccessTools.Field(registry.GetType(),"Authority");
        switch(step)
        {
            case 45:
                capture.UnpatchSelf();
                CheckScope();
                prior=agent.Commands;
                plugin.OnContentLoaded();
                break;
            case 55:
                Check("contentReload",Stopped && NavigationServices.Current?.Provider==provider);
                Bind();break;
            case 100:
                CheckScope();
                prior=agent.Commands;
                authority=(Func<bool>)field.GetValue(registry);
                field.SetValue(registry,(Func<bool>)(()=>false));
                break;
            case 110:
                field.SetValue(registry,authority);
                Check("authorityLost",Stopped && !AgentRuntime.IsRunning);
                plugin.OnContentLoaded();
                var controller=AccessTools.Field(typeof(AICharacter),"aiController");
                var old=actor.AIController;
                try
                {
                    controller.SetValue(actor,new Unsupported(actor));
                    Check("unsupported",Reject());
                }
                finally{controller.SetValue(actor,old);}
                Bind();break;
            case 155:
                CheckScope();
                prior=agent.Commands;
                plugin.Dispose();
                Check("unload",Stopped && !Gate && Installed()==0);
                fixture.Patch(AccessTools.Method(typeof(AICharacter),"Update",[typeof(float),typeof(Camera)]),
                    transpiler:new HarmonyMethod(typeof(SafetyTrial),"Shift"){priority=Priority.First});
                plugin.Init();
                plugin.OnContentLoaded();
                Check("coreMismatch",!Gate && Installed()==0 && Reject());
                break;
            case 175:
                plugin.Dispose();
                fixture.UnpatchSelf();
                plugin.Init();
                plugin.OnContentLoaded();
                break;
            case 195:
                Check("reinstall",Gate && Installed()>=2 && NavigationServices.Current?.Provider==provider);
                Bind();break;
            case 235:
                CheckScope();
                prior=agent.Commands;
#if CLIENT
                previous=Character.Controlled;
                Character.Controlled=actor;
#else
                var client=GameMain.Server.ConnectedClients.Single();
                previous=client.Character;
                GameMain.Server.SetClientCharacter(client,actor);
#endif
                break;
            case 275:
                Check("player",Stopped && (actor.IsPlayer || actor.IsRemotelyControlled || Character.Controlled==actor));
#if CLIENT
                Character.Controlled=previous;
#else
                GameMain.Server.SetClientCharacter(GameMain.Server.ConnectedClients.Single(),previous);
#endif
                log($"DONE safety completed={passed}/7");
                return true;
        }
        return false;
    }
}
