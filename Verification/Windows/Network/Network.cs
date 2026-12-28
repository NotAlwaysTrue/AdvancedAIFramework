using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using System.Net;
using System.Runtime.Loader;
[assembly:System.Runtime.CompilerServices.IgnoresAccessChecksTo("Barotrauma")]
[assembly:System.Runtime.CompilerServices.IgnoresAccessChecksTo("DedicatedServer")]
public sealed class NetworkProbe : IBarotraumaPlugin, IPolicy<ControlSnapshot,ControlIntent>
{
#if CLIENT
    const string side="Client";
#else
    const string side="Server";
#endif
    static readonly Harmony hook=new("local.joint.network");
    static void Log(string msg)=>File.AppendAllText("net"+side+".log",DateTime.UtcNow.ToString("HH:mm:ss.fff")+" "+msg+"\n");
    int stage, sample;
    string mode;
#if !CLIENT
    TrialSequence control;
    IEnumerator<int> traversal;
#endif
    static Type DebugService => AppDomain.CurrentDomain.GetAssemblies()
        .First(a=>a.GetName().Name=="PathFindingOverhaul"+side).GetType("PathFindingOverhaul.PathFindingOverhaul",true);
#if CLIENT
    bool selected,received,expired,restored;
    void ObserveTraversal()
    {
        var sub=Submarine.MainSub;
        if(sub==null || Hull.HullList.FirstOrDefault(h=>h.Submarine==sub && h.RoomName.StartsWith("B ")) is not { } room) return;
        var zero=room.WorldPosition-new Vector2(0,128);
        var gates=Item.ItemList.Where(i=>i.Submarine==sub && i.GetComponent<Barotrauma.Items.Components.Door>()!=null);
        Barotrauma.Items.Components.Door Find(Vector2 p)=>gates.MinBy(i=>Vector2.DistanceSquared(i.WorldPosition-zero,p)).GetComponent<Barotrauma.Items.Components.Door>();
        var door=Find(new(512,104));
        var hatch=Find(new(0,-24));
        var detector=Item.ItemList.Where(i=>i.Submarine==sub && i.GetComponent<Barotrauma.Items.Components.MotionSensor>()!=null)
            .MinBy(i=>Vector2.DistanceSquared(i.WorldPosition,door.Item.WorldPosition))
            .GetComponent<Barotrauma.Items.Components.MotionSensor>();
        foreach(var c in Character.CharacterList.Where(c=>c.IsOnPlayerTeam || c.SpeciesName=="mudraptor_pet"))
        {
            var p=c.WorldPosition-zero;
            var anim=c.AnimController;
            Log(FormattableString.Invariant($"REMOTE id={c.ID} species={c.SpeciesName} x={p.X:F2} y={p.Y:F2} hull={c.CurrentHull?.ID} hp={c.Vitality:F2} climb={c.IsClimbing} rot={anim.Collider.Rotation:F2} floor={anim.OnGround} target={detector.Target} door={door.Item.ID} open={door.LinkedGap.Open:F2} hatch={hatch.Item.ID} gap={hatch.LinkedGap.Open:F2}"));
        }
    }
    float menuTime;
    void ObserveDebug()
    {
        if(!selected && Character.CharacterList.FirstOrDefault(c=>c.IsBot && c.IsOnPlayerTeam) is Character watched)
        {
            HumanAIController.DebugAI=true;
            AccessTools.Method(DebugService,"Select").Invoke(null,[watched.ID]);
            selected=true;
            Log($"DEBUG select={watched.ID}");
        }
        if(!selected || restored)return;
        bool current=AccessTools.Field(DebugService,"remoteRoute").GetValue(null)!=null;
        if(!received && current){received=true;Log("DEBUG received");}
        if(received && !current && !expired){expired=true;Log("DEBUG expired");}
        if(expired && current){restored=true;Log("DEBUG resubscribed");HumanAIController.DebugAI=false;}
    }
#else
    bool inside;
    float inGameTime;
    static bool permission;
    static bool DebugPermission(ref bool __result)
    {
        // Isolated one-client server. Only the debug feed sees the simulated entitlement.
        __result=permission && GameMain.Server.ConnectedClients.Count==1;
        return false;
    }
#endif
    float time;
    IAgentHandle handle = null;
#if !CLIENT
    sealed class Delayed(INavigationService service) : INavigationService
    {
        public string Provider=>"DelayedPfo";
        public long RoundId=>service.RoundId;
        public long Frame=>service.Frame;
        public NavigationCapabilities Capabilities=>NavigationCapabilities.None;
        public readonly TaskCompletionSource Released=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<NavigationCost[]> CostsAsync(IReadOnlyList<NavigationRequest> r,CancellationToken t)
            =>service.CostsAsync(r,t);
        public async Task<NavigationResult> FindPathAsync(NavigationRequest r,CancellationToken token)
        {
            var result=await service.FindPathAsync(r,default);
            await Released.Task;
            Log($"LATE status={result.Status} cancelled={token.IsCancellationRequested} frame={Frame}");
            return result;
        }
    }
    long firstRound;
    bool secondRound;
    Delayed delayed;
    IDisposable registration;
    int before;
    int revokedSamples;
    CharacterAgent agent;
    AICharacter actor;
    Vector2 origin;
#endif
    public void Init()
    {
        AssemblyLoadContext.GetLoadContext(typeof(NetworkProbe).Assembly).Resolving+=(c,n)=>n.Name=="AdvancedAIFramework"+side?
            AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name==n.Name):null;
        Log("INIT "+side);
#if !CLIENT
        var peer=typeof(GameServer).Assembly.GetType("Barotrauma.Networking.LidgrenServerPeer",true);
        hook.Patch(AccessTools.Method(peer,"Start"),prefix:new HarmonyMethod(typeof(NetworkProbe),nameof(LocalOnly)));
#endif
    }
    static void LocalOnly(object __instance)
    {
        var config=Traverse.Create(__instance).Field("netPeerConfiguration").GetValue();
        AccessTools.Property(config.GetType(),"DualStack").SetValue(config,false);
        AccessTools.Property(config.GetType(),"LocalAddress").SetValue(config,IPAddress.Loopback);
        Log("LOOPBACK "+AccessTools.Property(config.GetType(),"LocalAddress").GetValue(config));
    }
    public void Dispose(){handle?.Dispose();hook.UnpatchSelf();}
    public void OnContentLoaded()
    {
        mode=File.Exists("networkmode.txt") ? File.ReadAllText("networkmode.txt").Trim() : "regression";
        Log("LOADED "+mode);
#if !QUALIFICATION
        if(mode=="dock")
            hook.Patch(AccessTools.Method(typeof(GameSession),nameof(GameSession.StartRound),[typeof(LevelData),typeof(bool)]),
                postfix:new HarmonyMethod(typeof(TerrainTrial),nameof(TerrainTrial.PrepareVessel)){priority=Priority.First});
#endif
#if CLIENT
        GameMain.waitForKeyHit=false;
#else
        if(mode=="regression") hook.Patch(AccessTools.Method(DebugService,"Authorized"),prefix:new HarmonyMethod(typeof(NetworkProbe),nameof(DebugPermission)));
#endif
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPreUpdateDelegate>(Tick);
        DebugConsole.MessageHandler.Register("jointlog".ToIdentifier(),m=>{if(m.IsError)Log("ERR "+m.Text);});
    }
    void Tick(float dt)
    {
        time+=dt;
        if(stage<0)return;
        try {
#if CLIENT
            if (DebugConsole.IsOpen || DebugConsole.Paused)
            {
                Log($"RESUME console={DebugConsole.IsOpen} paused={DebugConsole.Paused}");
                DebugConsole.IsOpen=DebugConsole.Paused=false;
            }
            if(stage==0 && Screen.Selected==GameMain.MainMenuScreen)menuTime+=dt;
            if(stage==0 && Screen.Selected==GameMain.MainMenuScreen && menuTime>3)
            {
                stage=1;
                var port = int.Parse(Environment.GetEnvironmentVariable("JOINT_TEST_PORT") ?? "38258");
                GameMain.Client=new GameClient(Environment.GetEnvironmentVariable("JOINT_TEST_NAME") ?? "JointTest",new LidgrenEndpoint(IPAddress.Loopback,port),"Joint",default);
                GameMain.Client.ClientPeer.AutomaticallyAttemptedPassword=Environment.GetEnvironmentVariable("JOINT_TEST_PASSWORD");
                Log("CONNECT");
            }
            if(mode=="traversal" && Screen.Selected==GameMain.GameScreen && Submarine.MainSub is { } sub &&
                Hull.HullList.FirstOrDefault(h=>h.Submarine==sub && h.RoomName.StartsWith("B ")) is { } room)
            {
                foreach(var c in Character.CharacterList)
                {
                    if(c.SpeciesName!="mudraptor_pet") continue;
                    var p=c.WorldPosition-room.WorldPosition+new Vector2(0,128);
                    if(Math.Abs(p.Y)>140 || Math.Abs(p.X)>65) continue;
                    var anim=c.AnimController;
                    var state=c.MemState.FirstOrDefault();
                    Log(FormattableString.Invariant($"SHAFT id={c.ID} x={p.X:F2} y={p.Y:F2} angle={anim.Collider.Rotation:F2} drop={anim.IgnorePlatforms} received={state?.Rotation:F2} ignore={state?.IgnorePlatforms} pet={c.AIController is EnemyAIController { PetBehavior:not null }} vy={anim.Collider.LinearVelocity.Y:F2}"));
                }
            }
            if(stage>=1 && (int)(time*10)>sample)
            {
                sample=(int)(time*10);
                if (GameMain.Client?.ClientPeer == null && GUIMessageBox.VisibleBox is GUIMessageBox box)
                    Log($"ERROR client disconnected {box.Header?.Text} {box.Text?.Text}");
                Log($"CLIENT peer={GameMain.Client?.ClientPeer!=null} dialog={GUIMessageBox.VisibleBox?.GetType().Name} screen={Screen.Selected?.GetType().Name} authority={AgentRuntime.IsRunning} crew={Character.CharacterList.Count}");
                if(mode=="traversal" && Screen.Selected==GameMain.GameScreen) { ObserveTraversal(); return; }
                if(mode=="regression" && Screen.Selected==GameMain.GameScreen) ObserveDebug();
                if(Screen.Selected==GameMain.GameScreen)
                    foreach(var c in Character.CharacterList.Where(c=>mode!="regression" || c.IsOnPlayerTeam))
                    {
                        Log($"ACTOR id={c.ID} position={c.Position} hp={c.Vitality} move={c.AnimController.TargetMovement} selected={c.SelectedItem?.ID} climb={c.IsClimbing}");
                        if (mode is "fire" or "ladder" or "ladderpair")
                            foreach (var item in c.HeldItems)
                                if (item.GetComponent<Barotrauma.Items.Components.RangedWeapon>() is { } gun)
                                    Log($"AMMO actor={c.ID} weapon={item.ID} rounds={item.OwnInventory?.AllItems.Count()} charge={gun.MaxChargeTime}");
                    }
            }
#else
            if(GameMain.Server==null)return;
            if(traversal!=null)
            {
                if(!AgentRuntime.IsRunning || GameMain.Server.ConnectedClients.Count(c=>c.InGame)!=
                    (Environment.GetEnvironmentVariable("JOINT_TEST_CLIENTS")=="2"?2:1))
                    throw new Exception("Lost traversal authority or observer");
                if(!traversal.MoveNext()) { stage=-1; Log("DONE traversal"); }
                return;
            }
            if(control!=null)
            {
                if(control.Tick())stage=-1;
                return;
            }
            if((int)time>sample)
            {
                sample=(int)time;
                Log($"SERVER stage={stage} clients={GameMain.Server.ConnectedClients.Count} screen={Screen.Selected?.GetType().Name} authority={AgentRuntime.IsRunning} bots={Character.CharacterList.Count}");
            }
            int expected = Environment.GetEnvironmentVariable("JOINT_TEST_CLIENTS") == "2" ? 2 : 1;
            if(stage==0 && GameMain.Server.ConnectedClients.Count==expected){stage=1;time=0;sample=0;Log("CONNECTED");}
            if(stage==1 && time>=4){
                foreach(var command in new[]{"gamemode 0","sub AAF-PFO-NavLab",mode=="regression"?"botcount 2":"botcount 3","seed IxdvI76f","startgame"}) DebugConsole.ExecuteCommand(command);
                stage=2;time=0;sample=0;
            }
            if(stage==2 && Screen.Selected==GameMain.GameScreen && Level.Loaded!=null)
            {permission=true;stage=3;time=0;sample=0;Submarine.LockX=Submarine.LockY=true;}
            if(stage==3 && GameMain.Server.ConnectedClients.Count(c=>c.InGame)==expected)inGameTime+=dt;
            if(stage==3 && time>3 && inGameTime>4)
            {
                var sub=Submarine.MainSub;
                origin=Hull.HullList.First(h=>h.Submarine==sub && h.RoomName.StartsWith("B ")).WorldPosition-new Vector2(0,128);
                if(mode=="traversal")
                {
                    var crew=Character.CharacterList.OfType<AICharacter>()
                        .Where(c=>c.IsBot && c.IsOnPlayerTeam && c.AIController is HumanAIController)
                        .OrderByDescending(c=>c.IsSecurity).ToArray();
                    Log($"AUTH traversal authority={AgentRuntime.IsRunning} clients={expected} bot={crew[0].ID}");
                    traversal=TraversalTrial.Run(crew,origin,Log,network:true);
                    return;
                }
                if(mode!="regression")
                {
                    if(mode is "ladder" or "ladderpair" or "fire" or "handoff" or "station" or "suite")
                    {
                        // The observer can spawn between the shooter and the second target.
                        int index = 0;
                        foreach (var client in GameMain.Server.ConnectedClients)
                        {
                            var observer = client.Character;
                            observer.TeleportTo(origin+(mode is "ladder" or "ladderpair" ? new Vector2(-2176+index++*70,622) : new Vector2(-400,110)));
                            Log($"OBSERVER id={observer.ID} pos={observer.WorldPosition-origin}");
                        }
                    }
                    control=new(mode, Log);
                    control.Start(Character.CharacterList.OfType<AICharacter>()
                        .Where(c=>c.IsBot && c.IsOnPlayerTeam && c.AIController is HumanAIController)
                        .OrderByDescending(c=>c.IsSecurity).ToArray(), origin);
                    return;
                }
                actor=Character.CharacterList.OfType<AICharacter>().First(c=>c.IsBot && c.IsOnPlayerTeam && c.AIController is HumanAIController);
                actor.TeleportTo(origin+new Vector2(-280,110));
                var current=NavigationServices.Current ?? throw new Exception("missing navigation");
                Log($"PROVIDER round={current.RoundId} name={current.Provider} version={NavigationServices.Version} capabilities={current.Capabilities}");
                if (secondRound && (current.RoundId==firstRound || current.Provider!="PFO"))
                    throw new Exception("stale provider after round change");
                if (!secondRound)
                {
                    firstRound=current.RoundId;
                    delayed=new(current);
                    registration=NavigationServices.Register(delayed);
                }
                agent=new CharacterAgent(actor){CoordinatePassages=true};
                CharacterAgent.Trace=line=>{
                    if(stage==8 && line.StartsWith($"inside actor={actor.ID} ")) {inside=true;Log(line);}
                };
                agent.SetGoal(origin+new Vector2(secondRound ? -210 : 780,110));
                if(!AgentRuntime.TryBind("Joint",actor,agent,this,new(),out handle,out var error))throw new Exception(error.ToString());
                stage=secondRound?10:4;time=0;sample=0;
                Log($"BOUND actor={actor.ID} binding={handle.Id} origin={origin} clientInGame=true");
            }
            if(stage>=4){
                var p=agent.Progress;
                if((stage==4 && p.State==NavigationState.Waiting && p.Request>0) ||
                   (stage==6 && p.State==NavigationState.Queued) ||
                   (stage==8 && inside))
                {
                    Log($"REVOKE step={handle.Context.SimulationStep} stage={stage} actor={actor.ID} gen={p.Generation} request={p.Request} state={p.State} pos={actor.Position}");
                    if(stage==4) {permission=false;Log("DEBUG revoked");}
                    if(stage==6) {permission=true;Log("DEBUG restored");}
                    before=agent.Commands;revokedSamples=0;
                    handle.Pause();
                    if (stage==4) { delayed.Released.TrySetResult(); }
                    Log($"STOP state={agent.Progress.State} selected={actor.SelectedItem?.ID} movement={actor.AnimController.TargetMovement} step={handle.Context.SimulationStep}");
                    stage++; time=0; sample=0;
                }
                if(stage is 5 or 7 or 9 && (int)(time*10)>revokedSamples)
                {
                    revokedSamples=(int)(time*10);
                    Log($"RELEASED actor={actor.ID} gen={p.Generation} state={p.State} staleCommands={agent.Commands-before} position={actor.Position} move={actor.AnimController.TargetMovement} selected={actor.SelectedItem?.ID} climb={actor.IsClimbing} vanilla={((HumanAIController)actor.AIController).ObjectiveManager.CurrentObjective?.GetType().Name}");
                }
                if(stage is 5 or 7 or 9 && time>(stage==5?2:10)){
                    Log($"PAUSED step={handle.Context.SimulationStep} staleCommands={agent.Commands-before} receipts={agent.Receipts.Read().Events.Count(e=>e.Value.Result==ActionStage.Completed)} reservations={((PassageCoordinator)CharacterAgent.PassageReservations).Count}");
                    if(stage==5)registration.Dispose();
                    // During a pause vanilla may take another task on the lower deck.
                    // Reset only the next trial's initial position before issuing its new order.
                    if(stage==5 || stage==7)
                    {
                        actor.TeleportTo(origin+new Vector2(stage==5?-280:290,110));
                        Log($"FIXTURE stage={stage+1} start={actor.WorldPosition-origin}");
                    }
                    var goal=origin+new Vector2(stage==9 && actor.WorldPosition.X>origin.X?-210:780,110);
                    Log($"REAUTHORIZE actor={actor.ID} world={actor.WorldPosition} goal={goal}");
                    agent.SetGoal(goal);
                    handle.Resume();stage++;time=0;sample=0;
                    Log($"NEW stage={stage}");
                }
                if(stage==6 && time>15)throw new Exception("No queue "+p);
                if(stage==8 && time>18)throw new Exception("No physical entry "+p);
                if(stage==10 && (time>22 || (time>10 && p.State==NavigationState.Holding)))
                {
                    Log($"FINAL state={p.State} position={actor.Position} gen={p.Generation} commands={agent.Commands}");
                    CharacterAgent.Trace=null;handle.Dispose();stage=11;time=0;DebugConsole.ExecuteCommand("endround");
                }
                if(stage==11 && (Screen.Selected!=GameMain.GameScreen || time>15))
                {
                    var pfo=AppDomain.CurrentDomain.GetAssemblies().First(a=>a.GetName().Name=="PathFindingOverhaulServer").GetType("PathFindingOverhaul.NavMeshQuery");
                    Log($"END screen={Screen.Selected?.GetType().Name} authority={AgentRuntime.IsRunning} reservations={((PassageCoordinator)CharacterAgent.PassageReservations).Count} searches={pfo.GetProperty("ActiveSearches").GetValue(null)} stats={pfo.GetProperty("Statistics").GetValue(null)}");
                    if (!secondRound)
                    {
                        secondRound=true;
                        stage=1;time=0;sample=0;inGameTime=0;
                    }
                    else { stage=-1;Log("DONE"); }
                }
            }
#endif
        }catch(Exception e){stage=-1;Log("ERROR "+e);}
    }
    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot s,CancellationToken token)
        =>ValueTask.FromResult(new ControlIntent(new(s.Movement.Version,Motion.Navigate,default){Goal=new(s.Movement.Goal,s.Movement.Version){SearchSlice=32}},s.Epoch));
}
