using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Barotrauma")]

public sealed class Probe : IBarotraumaPlugin, IPolicy<ControlSnapshot,ControlIntent>, IObservationEnricher<ControlSnapshot>, ITaskProgressReader
{
    Item device,cutter,tank,screwdriver;
    Door barrier;
    bool authorized,started;
    long beforeReset;
    int cuts;
    string fault;
    static bool withholding;
    float resetAt;
    bool stopped, resumed;
    int priorCuts, fallbacks, terminalCommands=-1;
    static bool PublishSnapshot() => !withholding;
    public TaskProgress Read(NavigationProgress p) =>
        new(device.Condition >= 55 ? ActionStage.Completed : ActionStage.Working);
    ClearanceResult Cut(AICharacter bot,NavigationDestructionTarget target,float dt)
    {
        if(!authorized || barrier.Item.ID!=target.EntityId || !actor.HasItem(cutter))return ClearanceResult.Denied;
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
            Log($"CLEARED step={handle.Context.SimulationStep} door={barrier.Item.ID} hits={cuts} tank={tank.Condition} arrived={agent.Progress.Arrived}");
            return ClearanceResult.Cleared;
        }
        return ClearanceResult.Working;
    }
    static AICharacter actor;
    static Character enemy;
    static CharacterAgent agent;
    readonly PolicyProbe.CommandPolicy resetPolicy = new();
    static IAgentHandle handle;
    static Vector2 origin;
    static int acts, updates, overlap, aim, shoot, concurrentAttack;
    static long lastAction;
    static long lastAct;
    static float lastX;
    int stage, second=-1;
    float time;
    string mode;
    TrialSequence control;
    IEnumerator<int> apiTrial;
    WeaponTrial weapons;
    BatchActionTrial batch;
    bool WeaponMode => mode is "inventory" or "reload" or "supply" or "weapons" or "subclasses" or "vce";
    bool ControlledTrial => mode is "api3" or "traversal" or "custombatch" || WeaponMode || TrialSequence.Handles(mode) || mode is "control" or "directed" or "crossing" or "once" or "mixed" or "swap" or "pure" or "parallel" or "yield";
    readonly Harmony patch = new("Test.CombatTrial");
    static void Log(string line) => File.AppendAllText("trial.log",line+"\n");
    static void Act(AIObjectiveCombat __instance)
    {
        if (__instance.character!=actor) return; ObserveCombat(__instance);
        acts++;
        lastAct=handle?.Context.SimulationStep??-1;
        if(actor.IsKeyDown(InputType.Aim)) aim++;
        if(actor.IsKeyDown(InputType.Shoot)) {shoot++; lastAction=lastAct;}
    }
    static void Updated(HumanAIController __instance)
    {
        if(__instance.Character==actor) updates++;
    }
    static int aafCalls,legacyQueries,legacyNative;
    static void CountLegacy(System.Reflection.MethodBase __originalMethod)
    {
        if (__originalMethod.DeclaringType.Name=="Navigator") Interlocked.Increment(ref legacyNative);
        else Interlocked.Increment(ref legacyQueries);
        if(new System.Diagnostics.StackTrace().GetFrames().Any(f=>f.GetMethod()?.DeclaringType?.Assembly==typeof(NavigationServices).Assembly))
            Interlocked.Increment(ref aafCalls);
    }
    public void Init()
    {
        Log("INIT");
        if (File.ReadAllText("mode.txt").Trim() is "subclasses" or "inventory")
            PluginServiceProvider.GetService<IItemComponentRegistrar>().RegisterItemComponents(
                typeof(TrialBlade), typeof(TrialGun), typeof(TrialTorch));
        patch.Patch(AccessTools.Method(typeof(AIObjectiveCombat),"Act"),postfix:new HarmonyMethod(typeof(Probe),"Act"));
        patch.Patch(AccessTools.Method(typeof(HumanAIController),"Update"),prefix:new HarmonyMethod(typeof(Probe),"Updated"));
    }
    public void Dispose()=>patch.UnpatchSelf();
    public void OnContentLoaded()
    {
        mode=File.ReadAllText("mode.txt").Trim();
#if !QUALIFICATION
        if(mode is "dock" or "perceptiondock")
            patch.Patch(AccessTools.Method(typeof(SubEditorScreen),"TestSubmarine"),
                postfix:new HarmonyMethod(typeof(TerrainTrial),nameof(TerrainTrial.PrepareVessel)){priority=Priority.First});
#endif
        Log("START "+mode);
        if(mode is "timeout" or "slices" or "reservation" or "cutreset" or "revoke" or "transfer" or "pending" or "fault")
        {
            fault=mode;
            mode=fault=="cutreset"?"cut":"fault";
        }
        var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name=="PathFindingOverhaulClient");
        if(assembly?.GetType("PathFindingOverhaul.NavMeshQuery") is Type api && api.GetField("ApiMajor")==null)
        {
            var native=assembly.GetType("PathFindingOverhaul.Navigator");
            var methods=AccessTools.GetDeclaredMethods(api).Where(m=>m.Name.Contains("Query")||m.Name=="OpenSession")
                .Concat(AccessTools.GetDeclaredMethods(native).Where(m=>m.Name=="Find")).ToArray();
            foreach(var method in methods) patch.Patch(method,prefix:new HarmonyMethod(typeof(Probe),"CountLegacy"));
            Log($"PFO {assembly.ManifestModule.ModuleVersionId} counters={methods.Length}");
        }
        if(fault!=null)
            patch.Patch(AccessTools.Method(assembly.GetType("PathFindingOverhaul.QueryPool"),"Publish"),
                prefix:new HarmonyMethod(typeof(Probe),"PublishSnapshot"));
        GameMain.waitForKeyHit=false;
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPreUpdateDelegate>(Tick);
    }
    void Tick(float dt)
    {
        // An editor clock warning can open the console and stop the offline simulation.
        // Preserve the message before closing it in the isolated automated fixture.
        if (DebugConsole.IsOpen || DebugConsole.Paused)
        {
            Log($"UNPAUSE console={DebugConsole.IsOpen} paused={DebugConsole.Paused} last={DebugConsole.Messages.LastOrDefault().Text}");
            DebugConsole.IsOpen = DebugConsole.Paused = false;
        }
        if(stage>=2 && GUI.PauseMenuOpen) { Log("RESUME editor pause"); GUI.TogglePauseMenu(); }
        time+=dt; if(stage>=3 && !ControlledTrial) Cruise();
        if(stage<0)return;
        try
        {
            if (apiTrial != null)
            {
                if (time > 100) throw new TimeoutException("API 3 trial");
                if (!apiTrial.MoveNext()) { stage=-1; Log("DONE "+mode); }
                return;
            }
            if (batch != null)
            {
                if (batch.Tick()) stage=-1;
                return;
            }
            if(control!=null || weapons!=null)
            {
                if(GUI.PauseMenuOpen) { Log("RESUME editor pause"); GUI.TogglePauseMenu(); }
                if(weapons?.Tick() ?? control.Tick()) stage=-1;
                else if(time>(mode=="perceptioncost"?2100:190)) throw new Exception("Simulation stalled");
                return;
            }
            if(stage==0 && GameMain.MainMenuScreen!=null && GameMain.SubEditorScreen!=null && Screen.Selected==GameMain.MainMenuScreen && time>1)
            {
                stage++;time=0;
                var info=SubmarineInfo.SavedSubmarines.First(i=>i.Name=="AAF-PFO-NavLab");
                GameMain.SubEditorScreen.Select(false,false);
                GameMain.SubEditorScreen.LoadSub(info);
            }
            else if(stage==1 && time>1)
            {
                stage++;time=0;
                AccessTools.Method(typeof(SubEditorScreen),"TestSubmarine").Invoke(GameMain.SubEditorScreen,[null,null]);
                Log($"EDITOR {GameMain.GameSession?.GameMode} crew={Character.CharacterList.Count}");
            }
            else if(stage==2 && time>3)
            {
                stage++;time=0;

                sub=Submarine.MainSub;
                if(ControlledTrial || mode is "still" or "staticnav" or "repair" or "cut")sub.PhysicsBody.BodyType=FarseerPhysics.BodyType.Static;
                else if(mode!="rise")Submarine.LockY=true;
                hull=Hull.HullList.First(h=>h.Submarine==sub&&h.RoomName.StartsWith("B "));
                origin=Origin;
                if(!ControlledTrial) Cruise();
                var crew=Character.CharacterList.OfType<AICharacter>().Where(c=>c.IsOnPlayerTeam && c!=Character.Controlled && c.AIController is HumanAIController).OrderByDescending(c=>c.IsSecurity).ToArray();
                if (mode=="custombatch")
                {
                    batch = new(crew,origin,Log);
                    return;
                }
                if (mode=="traversal")
                {
                    apiTrial = TraversalTrial.Run(crew,origin,Log);
                    return;
                }
                if (mode=="api3")
                {
                    apiTrial = PfoApiTrial.Run(crew[0],origin,Log);
                    return;
                }
                if(ControlledTrial)
                {
                    if (mode is ("laddergroup" or "ladderbatch" or "ladder" or "fire" or "station" or "suite") && Character.Controlled is { } observer)
                    {
                        var spawn=observer.WorldPosition-origin;
                        observer.AnimController.TargetMovement=Vector2.Zero;
                        observer.AnimController.Collider.ResetDynamics();
                        observer.TeleportTo(origin+(mode is "laddergroup" or "ladderbatch" or "ladder" ? new Vector2(-2176,622) : new Vector2(-400,110)));
                        Log($"OBSERVER id={observer.ID} spawn={spawn} pos={observer.WorldPosition-origin}");
                    }
                    if (crew.Length == 2 && (WeaponMode || mode is "fire" or "melee" or "directed" or "swap" or "crossing"))
                    {
                        var bot = Character.Create(crew[0].SpeciesName,origin+new Vector2(-150,110),
                            "third-bot",createNetworkEvent:false,spawnInitialItems:false);
                        crew = [..crew,(AICharacter)bot];
                        Log($"THIRD actor={bot.ID}");
                    }
                    if (WeaponMode)
                    {
                        weapons = new(crew, origin + new Vector2(0, 366), Log, mode);
                        return;
                    }
                    control = new(mode, Log);
                    control.Start(crew, origin);
                    return;
                }
                actor=crew[0];enemy=crew[1];
                if(mode=="engage") actor.ForceOffensiveCombatBehavior=true;
                enemy.AIController.Enabled=false;
                actor.TeleportTo(origin+new Vector2(mode is "hold" or "still" or "engage"?175:-276,110));
                enemy.TeleportTo(origin+new Vector2(224,110));
                lastX=Local.X;
                if(mode is "repair" or "cut")
                {
                    actor=crew.OrderByDescending(c=>c.GetSkillLevel("electrical".ToIdentifier())).First(c=>c!=enemy);
                    actor.TeleportTo(origin+(mode=="repair"?new Vector2(140,-466):new Vector2(-228,110)));
                    Item Equip(string id) {
                        var item=new Item(ItemPrefab.Prefabs[id.ToIdentifier()],actor.WorldPosition,null);
                        if(!actor.Inventory.TryPutItem(item,actor,new[]{InvSlotType.Any})) throw new Exception("Kit failed "+id);
                        return item;
                    }
                    if(mode=="repair")
                    {
                        device=new Item(ItemPrefab.Prefabs["junctionbox".ToIdentifier()],origin+new Vector2(-260,110)-sub.Position,sub);
                        device.Condition=50;
                        // Keep the worker qualification fixed across randomized editor crews.
                        actor.Info.SetSkillLevel("electrical".ToIdentifier(),100);
                        var tool=screwdriver=Equip("screwdriver");
                        if (!actor.Inventory.TryPutItem(tool,actor,tool.AllowedSlots.Where(s=>(s&(InvSlotType.RightHand|InvSlotType.LeftHand))!=0)))throw new Exception("No hand");
                        Log($"KIT device={device.ID} at={device.WorldPosition-Origin} tool={tool.ID} skill={actor.GetSkillLevel("electrical".ToIdentifier())} initial={device.Condition}");
                    }
                    else
                    {
                        cutter=Equip("plasmacutter");
                        tank=new Item(ItemPrefab.Prefabs["oxygentank".ToIdentifier()],actor.WorldPosition,null);
                        cutter.OwnInventory.TryPutItem(tank,0,true,false,actor);
                        var doors=Item.ItemList.Where(i=>i.Submarine==sub).Select(i=>i.GetComponent<Door>()).Where(d=>d!=null).ToArray();
                        barrier=doors.MinBy(d=>Vector2.DistanceSquared(d.Item.WorldPosition,origin+new Vector2(-512,104)));
                        foreach(var d in doors) d.IsJammed=true;
                        Log($"KIT door={barrier.Item.ID} point={barrier.Item.WorldPosition-Origin} closed={barrier.IsFullyClosed} initial={barrier.Item.Condition} cutter={cutter.ID} tank={tank.Condition}");
                    }
                }
                if(fault=="pending") withholding=true;
                agent=new CharacterAgent(actor){CoordinatePassages=fault=="reservation",EnableVanillaCombat=mode is not ("repair" or "cut"),TaskProgressReader=mode=="repair"?this:null,
                    AvailableTools=()=>NavigationDestruction.Door,ClearObstacle=mode=="cut"?Cut:null,YieldToVanillaCombat=mode=="yield",ObservePerception=true,EnablePrivilegedObservation=mode=="staticnav"};
                agent.SetGoal(origin+(mode=="repair"?new Vector2(-260,110):mode=="cut"?new Vector2(-730,110):new Vector2(fault!=null?780:234,110)));
                if (mode=="controllerreset")
                {
                    SendResetGoal();
                    if (!CharacterPolicies.TryBind("MovingTrial",actor,agent,resetPolicy,new(),out handle,out var resetError))
                        throw new Exception(resetError.ToString());
                }
                else if(!AgentRuntime.TryBind("MovingTrial",actor,agent,this,new(),out handle,out var error,mode=="local"?this:null))throw new Exception(error.ToString());
                if(mode=="staticnav")CompareObservations();
                CharacterAgent.Trace=line=>{
                    if(line.StartsWith("query ") || line.StartsWith("route ")) Log(line);
                    if(!line.Contains("writer=AAF "))return;
                    if(mode=="repair" && (agent.LastExecutionStep%20==0 || agent.Progress.State==NavigationState.Operating)) Log(line);
                    float x=Local.X;
                    if(lastAct==agent.LastExecutionStep && x-lastX>.01f && actor.AnimController.TargetMovement.X>0)
                    {
                        overlap++;
                        if(lastAction==lastAct){concurrentAttack++; Log($"ATTACK step={lastAct} x={x} dx={x-lastX} v={enemy.Vitality}");}
                    }
                    lastX=x;
                };
                Log($"SELECTION {NavigationServices.SelectionReason}");
                Log($"BIND actor={actor.ID} enemy={enemy.ID} origin={origin} hull={hull.ID} version={typeof(Character).Assembly.GetName().Version} provider={NavigationServices.Current?.GetType().FullName} mode={mode} body={sub.PhysicsBody.BodyType}");
            }
            else if(stage>=3)
            {
                if(mode=="nav" && contrast==null && time>.35f && NavigationServices.Current is { Provider:"WayPoint" } service)
                {
                    var request=new NavigationRequest(agent.Profile,actor.WorldPosition,origin+new Vector2(-730,110));
                    ushort[] excluded=Item.ItemList.Where(i=>i.Submarine==sub && i.GetComponent<Door>()!=null).Select(i=>i.ID).ToArray();
                    Log($"CONTROL doors={string.Join(",",excluded)} provider={service.Provider} caps={service.Capabilities}");
                    contrast=Task.WhenAll(service.FindPathAsync(request,default),
                        service.FindPathAsync(request with { ExcludedPassages=[..excluded] },default),
                        service.FindPathAsync(request with { End=origin+new Vector2(50000,50000) },default),
                        service.FindPathAsync(request with { AllowedDestruction=NavigationDestruction.Door },default));
                }
                if(contrast is { IsCompleted:true } && !loggedContrast)
                {
                    loggedContrast=true;
                    var r=contrast.GetAwaiter().GetResult();
                    Log($"CONTRAST ordinary={r[0].Status} exclude={r[1].Status} distant={r[2].Status} destructive={r[3].Status}");
                }
                if(mode=="repair" && agent.Progress.Arrived && !started)
                {
                    if(!actor.HeldItems.Contains(screwdriver) &&
                        (!actor.HasItem(screwdriver) || !actor.Inventory.TryPutItem(screwdriver,actor,
                            screwdriver.AllowedSlots.Where(s=>(s&(InvSlotType.RightHand|InvSlotType.LeftHand))!=0))))
                        throw new Exception("Carried screwdriver unavailable at station");
                    var component=device.GetComponent<Repairable>();
                    bool tools=component.HasRequiredItems(actor,false);
                    if(!tools)throw new Exception("Missing required repair tool at station");
                    bool selected=device.TryInteract(actor,forceSelectKey:true);
                    started=actor.SelectedItem==device && component.StartRepairing(actor,Repairable.FixActions.Repair);
                    Log($"REPAIR tools={tools} selected={selected} started={started} condition={device.Condition} step={handle.Context.SimulationStep}");
                }
                if(mode=="cut" && time>3 && !authorized)
                {
                    Log($"CONTROL calls={cuts} condition={barrier.Item.Condition} tank={tank.Condition} arrived={agent.Progress.Arrived} reason={agent.Progress.Reason}");
                    authorized=true;
                    agent.SetGoal(origin+new Vector2(-730,110));
                }
                if(fault!=null)
                {
                    var api=AppDomain.CurrentDomain.GetAssemblies().First(a=>a.GetName().Name=="PathFindingOverhaulClient").GetType("PathFindingOverhaul.NavMeshQuery");
                    var p=agent.Progress;
                    var live=api.GetProperty("ActiveSearches").GetValue(null);
                    int held=((PassageCoordinator)CharacterAgent.PassageReservations).Count;
                    if(NavigationServices.Current?.Provider=="WayPoint")fallbacks++;
                    if(stage==3 && (fault switch {
                        "cutreset"=>cuts>2,
                        "slices"=>Convert.ToInt32(live)>0,
                        "pending"=>p.Request>0 && p.State==NavigationState.Waiting,
                        "reservation"=>held>0,
                        _=>time>.5f }))
                    {
                        stage=4;
                        resetAt=time;
                        priorCuts=cuts;
                        Log($"POOL {api.GetProperty("Statistics").GetValue(null)}");
                        Log($"RESET case={fault} step={handle.Context.SimulationStep} old={NavigationServices.Current?.Provider} state={p.State} generation={p.Generation} frame={NavigationServices.Current?.Frame} searches={live} held={held} request={p.Request} cuts={cuts} pos={Local}");
                        withholding=true;
                        AccessTools.Method(api,"Reset").Invoke(null,null);
                    }
                    else if(stage==4)
                    {
                        float age=time-resetAt;
                        if(!stopped && NavigationServices.Current==null && p.State==NavigationState.Waiting){
                            stopped=true;
                            Log($"STOP elapsed={age:F3} step={handle.Context.SimulationStep} state={p.State} searches={live} held={held} movement={actor.AnimController.TargetMovement} selected={actor.SelectedItem?.ID} cuts={cuts-priorCuts}");
                            if(fault=="revoke")handle.Pause();
                            if(fault=="transfer")agent.SetGoal(origin+new Vector2(-180,110));
                        }
                        if(terminalCommands>=0 && (agent.Commands!=terminalCommands || cuts!=priorCuts || held!=0))
                            throw new Exception("Navigation resumed after terminal timeout");
                        if(NavigationServices.Current==null && stopped && p.State!=NavigationState.Failed && fault is not ("revoke" or "transfer") &&
                            (cuts!=priorCuts || held>0 || actor.AnimController.TargetMovement!=Vector2.Zero))
                            throw new Exception("Control continued while session unavailable");
                        if(withholding && age>=1 && fault!="timeout"){
                            withholding=false;
                            Log($"AVAILABLE elapsed={age:F3} searches={live} held={held} cuts={cuts-priorCuts} pos={Local}");
                        }
                        if(stopped && !resumed && (NavigationServices.Current!=null || p.QueryStatus==NavigationStatus.RecoveryTimeout)){
                            resumed=true;
                            if(p.QueryStatus==NavigationStatus.RecoveryTimeout)terminalCommands=agent.Commands;
                            Log($"OUTCOME elapsed={age:F3} reason={NavigationServices.SelectionReason} pos={Local} request={p.Request} state={p.State} status={p.QueryStatus} generation={p.Generation}");
                        }
                    }
                }
                if (mode == "controllerreset") SendResetGoal();
                if (mode == "controllerreset" && stage == 3 &&
                    agent.Progress is { State: NavigationState.Following, ValidatedFrame: > 0 } progress)
                {
                    stage++;
                    beforeReset = progress.Request;
                    ((HumanAIController)actor.AIController).Reset();
                    Log($"CONTROLLER reset request={beforeReset} node={progress.Node} pos={Local}");
                }
                if(stage==3 && time>.18f && mode is not ("cut" or "repair" or "fault" or "controllerreset"))
                {
                    stage++;
                    enemy.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
                    Log($"CONTACT {enemy.TeamID} friendly={((HumanAIController)actor.AIController).IsFriendly(enemy)}");
                }
                if(mode=="yield" && stage==4 && agent.Progress.State==NavigationState.Yielded)
                {
                    stage++;
                    finishTime=time;
                    Log($"YIELD step={handle.Context.SimulationStep} {Summary()}");
                }
                if(mode=="yield" && stage==5 && time>finishTime+1.2f)
                {
                    stage++;
                    enemy.SetOriginalTeamAndChangeTeam(actor.TeamID,true);
                    Log($"FRIENDLY step={handle.Context.SimulationStep} {Summary()}");
                }
                if(mode=="yield" && stage==6 && agent.Progress.State!=NavigationState.Yielded)
                {
                    stage++;
                    Log($"RESUME step={handle.Context.SimulationStep} {Summary()}");
                }
                if(!actor.Removed && (actor.Submarine!=sub||enemy.Submarine!=sub)) offBoard++;
                if(agent.Progress.Arrived && !firstArrival){
                    firstArrival=true; Log($"ARRIVE {Summary()}");
                }
                if(agent.Progress.State==NavigationState.Failed && !failed){
                    failed=true; Log($"FAIL {Summary()} reason={agent.Progress.Reason}");
                }
                if(time>.3f && updates>1 && !lost){lost=true;Log($"RETURN {Summary()}");}
                if(enemy.Vitality<99.99f && firstHit<0){firstHit=time;Log($"HIT {Summary()}");}
                if((int)time!=second){
                    second=(int)time;
                    if(second<=10 || second%5==0) Log($"SAMPLE {Summary()} condition={device?.Condition} door={barrier?.Item.Condition} uses={cuts} tank={tank?.Condition} reason={agent.Progress.Reason} selection={NavigationServices.SelectionReason}");
                }
                if(time>(mode is "repair" or "cut"?30:mode=="engage"?185:mode is "hold" or "still" or "local" or "staticnav"?95:14) || completed>0 && (mode!="local" || eliminated) && time>finishTime+3)
                {
                    stage=-1;
                    if (mode == "controllerreset" && (beforeReset == 0 || agent.Progress.Request <= beforeReset ||
                        !firstArrival || failed || !agent.Progress.Arrived))
                        throw new Exception($"Reset did not recover a fresh route: before={beforeReset} {Summary()}");
                    var events=agent.Receipts.Read();
                    Log($"EVENTS count={events.Events.Length} missing={events.MissingFrom} verified={agent.Progress.ValidatedFrame} generation={agent.Progress.Generation} request={agent.Progress.Request} attempts={agent.CombatEvents.Read().Events.Count(e=>e.Value.Shooting)}");
                    foreach(var ev in events.Events) Log($"EVENT {ev}");
                    Log($"FAULT case={fault} stopped={stopped} resolved={resumed} fallback={fallbacks} commandsAfterTerminal={(terminalCommands>=0?agent.Commands-terminalCommands:0)}"); Log($"COUNTERS legacyPublic={legacyQueries} legacyNative={legacyNative} AAF={aafCalls}"); Log($"DONE {Summary()} completed={completed} abandoned={abandoned} hit={firstHit:F2} firstArrival={firstArrival} failed={failed} offBoard={offBoard} overlap={overlap} concurrentAttack={concurrentAttack}");
                }
            }
        }
        catch(Exception ex){stage=-1;Log("ERROR "+ex);}
    }
    static Submarine sub;
    static Hull hull;
    static int completed, abandoned, offBoard;
    static bool eliminated;
    static float finishTime, firstHit=-1;
    static Probe self;
    bool loggedContrast;
    Task<NavigationResult[]> contrast;
    bool firstArrival,failed,lost;
    static Vector2 Origin=>hull.WorldPosition-new Vector2(0,128);
    static Vector2 Local=>actor.WorldPosition-Origin;
    static HashSet<AIObjectiveCombat> seen=new();
    string Summary(){
        var ai=(HumanAIController)actor.AIController;
        return $"t={time:F2} hullShift={Origin-origin} local={Local} foe={enemy.WorldPosition-Origin} v={enemy.Vitality:F1} unconscious={enemy.IsUnconscious} dead={enemy.IsDead} state={agent.Progress.State} target={agent.CombatTargetId} combat={agent.CombatState} root={ai.ObjectiveManager.CurrentObjective?.GetType().Name} commands={agent.Commands} updates={updates} acts={acts} inputs={shoot} status={handle?.State}";
    }
    // Sample twice on one simulation step. Keep history, hearing, task and event cursors fixed.
    void CompareObservations()
    {
        var previous=enemy.WorldPosition;
        var team=enemy.TeamID;
        enemy.SetOriginalTeamAndChangeTeam(CharacterTeamType.Team2,true);
        try
        {
            enemy.TeleportTo(actor.WorldPosition+new Vector2(42,0));
            var cached=actor.CanSeeTarget(enemy);
            var visible=agent.Observe().Movement.Perception.Targets.Single(s=>s.Target==enemy.ID && s.Visible);
            var savedActions=agent.Receipts.Read();
            var savedCombat=agent.CombatEvents.Read();
            Snapshot? baseline=null;
            Vector2 privileged=default;
            foreach(var offset in new[]{new Vector2(-730,110),new Vector2(-780,110),new Vector2(140,-466),new Vector2(-150,-466)})
            {
                enemy.TeleportTo(origin+offset);
                var anim=actor.AnimController;
                ISpatialEntity eye=anim.SimplePhysicsEnabled?actor:anim.GetLimb(LimbType.Head)??anim.GetLimb(LimbType.Torso)??anim.MainLimb;
                if(ISpatialEntity.IsCharacterVisible(enemy,eye))continue;
                Log($"OCCLUDED point={offset} initial={cached} cached={actor.CanSeeTarget(enemy)}");
                var sample=agent.Observe().Movement;
                var actual=agent.ObservePrivileged().Single(s=>s.Id==enemy.ID).Position;
                if(actual!=enemy.WorldPosition || !sample.Perception.Targets.Contains(visible with {Visible=false}))
                    throw new Exception("invalid observation precondition");
                if(baseline is not Snapshot first)
                {
                    baseline=sample;
                    privileged=actual;
                    continue;
                }
                if(actual==privileged || first!=(sample with {Perception=first.Perception})
                    || first.Perception.Observer!=sample.Perception.Observer
                    || !first.Perception.Targets.SequenceEqual(sample.Perception.Targets)
                    || !savedActions.Events.SequenceEqual(agent.Receipts.Read().Events)
                    || !savedCombat.Events.SequenceEqual(agent.CombatEvents.Read().Events))
                    throw new Exception("hidden contact leaked");
                Log($"OBSERVE I step={handle.Context.SimulationStep} enemy={enemy.ID} last={visible.LastPosition} hiddenA={privileged} hiddenB={actual} equal=True privilegedChanged=True");
                return;
            }
            throw new Exception("need two occluded locations");
        }
        finally
        {
            enemy.SetOriginalTeamAndChangeTeam(team,true);
            enemy.TeleportTo(previous);
        }
    }
    static void ObserveCombat(AIObjectiveCombat obj){
        if(!seen.Add(obj))return;
        int id=seen.Count;
        Log($"BEGIN objective={id} enemy={obj.Enemy?.ID} mode={obj.Mode} {self.Summary()}");
        obj.Completed+=()=>{completed++;eliminated|=obj.TargetEliminated;finishTime=self.time; Log($"COMPLETE objective={id} eliminated={obj.TargetEliminated} {self.Summary()}");};
        obj.Abandoned+=()=>{abandoned++;Log($"ABANDON objective={id} {self.Summary()}");};
    }
    void SendResetGoal()
    {
        // Publish the same local waypoint as the hull moves between decisions.
        var p = Origin + new Vector2(234,110);
        resetPolicy.Send(new(AdvancedAIFramework.Contracts.Movement.Navigate,new(p.X,p.Y)));
    }
    void Cruise(){
        self=this;
        if(mode is not ("rise" or "still" or "staticnav" or "repair" or "cut")) sub.Velocity=new Vector2(mode=="slow"?.25f:1f,0);
    }
    public ValueTask<ObservationResult<ControlSnapshot>> EnrichAsync(ControlSnapshot s,CancellationToken token) =>
        ValueTask.FromResult(new ObservationResult<ControlSnapshot>(ObservationStatus.Ready,s with{Movement=s.Movement with{Position=s.Movement.Position-Origin}}));
    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot input,CancellationToken token)
    {
        var s = input.Movement;
        var movement = mode switch{
           "hold" or "still" or "engage" => new Intent(s.Version,Motion.Stop,default),
           "local" => new Intent(s.Version,s.Position.X<176?Motion.Walk:Motion.Stop,Vector2.UnitX),
           _ => new Intent(s.Version, Motion.Navigate, default){Goal=new NavigationGoal(s.Goal,s.Version){SearchSlice=fault=="slices" && !resumed ? 1 : 0, AllowedDestruction=authorized?NavigationDestruction.Door:0}}
        };
        return ValueTask.FromResult(new ControlIntent(movement, input.Epoch,
            Source: mode is "repair" or "cut" or "fault" or "controllerreset" ? CombatSource.Off : CombatSource.Vanilla));
    }
}
