using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System.Diagnostics;
using System.Runtime.InteropServices;
#if WITH_AAF
using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using FarseerPhysics.Dynamics;
using PolicyProbe;
#endif

[assembly:System.Runtime.CompilerServices.IgnoresAccessChecksTo("Barotrauma")]

public sealed partial class Comparison : IBarotraumaPlugin
{
    private readonly Harmony patches=new("AAF.Trial.CostComparison");
    private static Comparison active;
    private readonly List<AICharacter> crew=[];
    private readonly List<Item> panels=[];
    private readonly List<RangedWeapon> guns=[];
    private Hull[] varying;
    private string tag,mode;
    private int stage,step,warmup,simulationThread=-1;
    private long allocatedStart;
    private int gen0,gen1,gen2;
    private float time;
    private Sample[] data;
    private int shots,ai;
    private long map,actors,gameStart,allocated,plugin,shot,sight;
    private long pluginStart,pluginBytes;
    private bool cycleAll,traceDisplay,traceSight,compareReview,traceAllocations;
    private int mainCpu=-1,drawEvery=-1,lastDrawSlot=-1,drawAttempts,draws;
    private long workerMask,drawBytes,drawTicks;
    private SpanSample[] drawn;
    private long allocationBegin,simulationBytesAtStart;
    private AllocationSpan[] allocationSpans;
    private int allocationCount;
    private readonly record struct AllocationSpan(string Name,int Tid,long Start,long End,long Bytes);
    private readonly record struct Phase(int Step,string Kind,long Start,long End);
    private Phase[] phases;
    private int phaseCount;
    private int scans,targets,rays,local,world,fixtures;
    private readonly record struct Scope(long Start,long Bytes);
    private readonly record struct SpanSample(int Step,string Name,long Begin,long End,long Bytes);
    private List<SpanSample> spans;
    private Exception failure;
    private readonly record struct Sample(long Start,long Duration,long Map,long Characters,long Bytes,int Shots,int Native,int InRange,long Plugin,long Shot,long Sight,long PluginStart,long PluginBytes,int Scans,int Targets,int Rays,int Local,int World,int Fixtures);
#if WITH_AAF
    private delegate bool RayTest(CharacterAgent observer,Vector2 start,Vector2 end,ref Fixture candidate);
    private RayTest referenceRay;
    private int verified,solidHits,mismatches;
    private readonly Recorder recorder=new(){ScanEvents=true};
    private long expandedBytes,expands;
    private int delayedReviews,earlyReviews;
    private readonly List<IAgentHandle> handles=[];
    private int frames,readings;
    private bool contactLoss;
    private readonly List<AICharacter> hiddenForTest=new(4);
    private int hiddenPasses,lostEvents;
#endif
    [DllImport("kernel32.dll")] private static extern int GetCurrentThreadId();
    private static void Log(string line)=>File.AppendAllText("trial.log",line+"\n");

    public void Init() => Log("INIT");
    public void Dispose() { active=null; patches.UnpatchSelf(); }
    public void OnContentLoaded()
    {
        var args=File.ReadAllText("perceptioncost.txt").Trim().Split(' ');
        tag=Path.GetFileName(args[1]);
        mode=File.ReadAllText("compare.txt").Trim();
        warmup=int.Parse(args[2]);
        cycleAll=args[10]=="1";
#if WITH_AAF
        if (args[7]=="1")
            referenceRay=AccessTools.Method(typeof(CharacterAgent),"WorldSightClear").CreateDelegate<RayTest>();
#endif
        traceDisplay=args.Length>20 && args[20]=="1";
        traceSight=args.Length>21 && args[21]=="1";
        compareReview=args.Length>22 && args[22]=="1";
        traceAllocations=args.Length>23 && args[23]=="1";
        if (args.Length>26)
        {
            mainCpu=int.Parse(args[24]);
            workerMask=long.Parse(args[25]);
            drawEvery=int.Parse(args[26]);
        }
        if (traceDisplay) spans=new(16384);
        Log($"POWER cycleAll={cycleAll} detail={traceDisplay} warmup={warmup}");
        data=new Sample[int.Parse(args[3])];
        if (drawEvery>0) drawn=new SpanSample[data.Length/drawEvery+1];
        // Store timestamps in a preallocated log. Never write files or format
        // strings in the measured callbacks. Allow a periodic and a forced
        // scan per observer and the eight independently timed shots.
        if (args.Length>27 && args[27]=="1") phases=new Phase[checked(data.Length*72)];
        if (args.Length>30 && args[30]=="1")
        {
            volley=new Volley[data.Length*2];
            updates=new Phase[data.Length*4];
        }
#if WITH_AAF
        if (args.Length>28 && args[28]=="1") reviewTrace=new ReviewTrace(data.Length);
        if (args.Length>29 && args[29]=="1") recorder.FullReadings=true;
        contactLoss=args.Length>31 && args[31]=="1";
        // The same probe runs on both frozen APIs. Only count rows here.
        var getter=typeof(AdvancedAIFramework.Contracts.ObservationFrame).GetProperty("ReadingCount")?.GetMethod;
        if (getter!=null) countReadings=getter.CreateDelegate<Func<AdvancedAIFramework.Contracts.ObservationFrame,int>>();
        Log($"READINGS indexed={getter!=null} full={recorder.FullReadings}");
#endif
        // Diagnostic runs also capture nested snapshot, template and display scopes.
        if (traceAllocations)
        {
            allocationCount=0;
            allocationSpans=new AllocationSpan[checked(data.Length*80)];
        }
        GameMain.waitForKeyHit=false;
        PluginServiceProvider.GetService<ISimpleHookService>().RegisterHook<PluginOnPreUpdateDelegate>(Tick);
    }

    private void Tick(float dt)
    {
        if (stage<0) return;
        try
        {
            if (DebugConsole.IsOpen || DebugConsole.Paused) DebugConsole.IsOpen=DebugConsole.Paused=false;
            if (stage>=2 && GUI.PauseMenuOpen) GUI.TogglePauseMenu();
            time+=dt;
            if (stage==0 && Screen.Selected==GameMain.MainMenuScreen && time>1)
            {
                stage++;time=0;
                var sub=SubmarineInfo.SavedSubmarines.First(x=>x.Name=="AAF-PFO-NavLab");
                GameMain.SubEditorScreen.Select(false,false);
                GameMain.SubEditorScreen.LoadSub(sub);
            }
            else if(stage==1 && time>1)
            {
                stage++;time=0;
                AccessTools.Method(typeof(SubEditorScreen),"TestSubmarine").Invoke(GameMain.SubEditorScreen,[null,null]);
            }
            else if(stage==2 && time>3)
            {
                stage++;
                Begin();
            }
            else if(stage==3)
            {
                if (failure!=null) throw failure;
#if WITH_AAF
                while(recorder.Frames.TryDequeue(out var frame))
                {
                    frames++;
                    readings+=countReadings(frame);
                    if (contactLoss && step>0)
                        foreach (var e in frame.Delta)
                            if (e.Change==AdvancedAIFramework.Contracts.Change.Lost) lostEvents++;
                }
#endif
                if(step>=data.Length) Finish();
                else Prepare();
            }
        }
        catch(Exception e) { active=null;stage=-1;Log("ERROR "+e); }
    }

    private void Begin()
    {
        bool loaded=AppDomain.CurrentDomain.GetAssemblies().Any(a=>a.GetName().Name=="AdvancedAIFrameworkClient");
        Log($"RUNMODE {mode} AAF={loaded}");
#if WITH_AAF
        if (!loaded || mode!="On") throw new Exception("Expected AAF");
        if (contactLoss) Log("WARMUP "+(typeof(AgentRuntime).GetProperty("JitWarmupStatus")?.GetValue(null) ?? "legacy"));
#else
        if (loaded || mode is not ("Native" or "Fixed")) throw new Exception("Expected unloaded AAF");
#endif
        var sub=Submarine.MainSub;
        sub.PhysicsBody.BodyType=FarseerPhysics.BodyType.Static;
        var origin=Hull.HullList.First(h=>h.Submarine==sub && h.RoomName.StartsWith("B ")).WorldPosition-new Vector2(0,128);
        crew.Add(Character.CharacterList.OfType<AICharacter>().Where(c=>c.IsOnPlayerTeam &&
            c!=Character.Controlled && c.AIController is HumanAIController).OrderByDescending(c=>c.IsSecurity).First());
        while(crew.Count<32)
        {
            var bot=(AICharacter)Character.Create(crew[0].SpeciesName,origin+new Vector2(0,366),
                "observer-"+crew.Count,createNetworkEvent:false,spawnInitialItems:false);
            bot.SetOriginalTeamAndChangeTeam(crew[0].TeamID,true);
            crew.Add(bot);
        }
        for(int i=0;i<crew.Count;i++)
        {
            var actor=crew[i];
            actor.TeleportTo(origin+new Vector2(-420+55*(i%16),366-256*(i/16)));
            actor.AnimController.Collider.ResetDynamics();
#if WITH_AAF
            if (!CharacterPolicies.TryBind("cost",actor,new CharacterAgent(actor),recorder,new(),out var handle,out var error))
                throw new Exception("Bind "+error);
            handles.Add(handle);
#endif
        }
        varying=Hull.HullList.Where(h=>h.Submarine==sub && h.RoomName.StartsWith("Annex "))
            .OrderBy(h=>h.RoomName,StringComparer.Ordinal).Take(16).ToArray();
        int rooms=Hull.HullList.Count(h=>h.Submarine==sub && !h.Removed);
        int boxes=Item.ItemList.Count(i=>i.Submarine==sub && i.CurrentHull?.RoomName.StartsWith("Annex ")==true &&
            i.Prefab.Identifier=="junctionbox");
        if (rooms!=557 || boxes!=2048 || varying.Length!=16) throw new Exception("Map load");
        foreach(var actor in crew)
        {
            var panel=New("statusmonitor",actor);
            panel.GetComponent<Holdable>()?.AttachToWall();
            var display=panel.GetComponent<MiniMap>();
            display.RequireWaterDetectors=display.RequireOxygenDetectors=false;
            if(panel.GetComponent<Repairable>() is {} repairable) repairable.DeteriorationSpeed=0;
            panels.Add(panel);
        }
        for(int i=0;i<8;i++)
        {
            var actor=crew[2*i];
            foreach(var held in actor.HeldItems.ToArray()) held.Drop(actor);
            var item=New("revolver",actor);
            var gun=item.GetComponent<RangedWeapon>();
            gun.Reload=gun.ReloadSkillRequirement=0;
            if(!actor.Inventory.TryPutItem(item,actor,[InvSlotType.RightHand],false))
                throw new Exception("Equip");
            guns.Add(gun);
        }
        void Hook(Type type,string name,string before,string after=null)
            =>patches.Patch(AccessTools.Method(type,name),
                prefix:new HarmonyMethod(typeof(Comparison),before),
                postfix:after==null?null:new HarmonyMethod(typeof(Comparison),after));
        Hook(typeof(GameScreen),"Update",nameof(Start),nameof(End));
        Hook(typeof(MapEntity),"UpdateAll",nameof(Clock),nameof(MapEnd));
        Hook(typeof(Character),"UpdateAll",nameof(Clock),nameof(ActorEnd));
        Hook(typeof(HumanAIController),"Update",nameof(Native));
        simulationThread=Environment.CurrentManagedThreadId;
        if (drawEvery>=0 || traceAllocations)
            patches.Patch(AccessTools.Method(typeof(GameMain),"Draw",[typeof(GameTime)]),
                prefix:new HarmonyMethod(typeof(Comparison),nameof(DrawStart)),
                postfix:new HarmonyMethod(typeof(Comparison),nameof(DrawEnd)));
#if WITH_AAF
        // Measure whole passes. No per-ray hooks on the comparison path.
        if (contactLoss)
            Hook(typeof(AdvancedAIFramework.Plugin),"Update",nameof(LossStart),nameof(LossEnd));
        else Hook(typeof(AdvancedAIFramework.Plugin),"Update",nameof(PluginStart),nameof(PluginEnd));
        if (traceAllocations)
        {
            Hook(typeof(CharacterAgent).Assembly.GetType("AdvancedAIFramework.Perception.Delivery",true),
                "Receive",nameof(PluginStart),nameof(ReceiveEnd));
            var inbox=typeof(CharacterAgent).Assembly.GetType("AdvancedAIFramework.Perception.Inbox",true);
            Hook(inbox,"Read",nameof(PluginStart),nameof(SnapshotEnd));
            // Earlier builds stored every noise directly in the queue.
            if (inbox.GetMethod("FlushSounds",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!=null)
                Hook(inbox,"FlushSounds",nameof(PluginStart),nameof(BurstEnd));
            Hook(AccessTools.Inner(typeof(AdvancedAIFramework.Contracts.EventDelta),"Template"),
                "Prepare",nameof(PluginStart),nameof(TemplateEnd));
            var frozen=AccessTools.Inner(typeof(CharacterAgent),"DisplayFrame");
            Hook(frozen,AccessTools.PropertyGetter(frozen,"Snapshot")!=null ? "get_Snapshot" : "get_Values",
                nameof(PluginStart),nameof(DisplayEnd));
        }
        if (traceDisplay)
        {
            var display=AccessTools.Inner(typeof(CharacterAgent),"DirectDisplay");
            var frozen=AccessTools.Inner(typeof(CharacterAgent),"DisplayFrame");
            var change=AccessTools.Inner(typeof(CharacterAgent),"DisplayChanges");
            foreach (var pair in new[]{(typeof(CharacterAgent),"SampleDevices"),(typeof(CharacterAgent),"CaptureRestricted"),
                (display,"Sample"),(display,"Publish"),(change,"Compare"),(frozen,"get_Values"),(display,"get_Initial")})
                Hook(pair.Item1,pair.Item2,nameof(DetailedStart),nameof(DetailedEnd));
        }
        Hook(AccessTools.Inner(typeof(CharacterAgent).Assembly.GetType("AdvancedAIFramework.Perception.Inbox",true),"Pending"),
            "Expand",nameof(PluginStart),nameof(ExpandEnd));
        if (referenceRay!=null)
        {
            Hook(typeof(CharacterAgent),"SightClear",nameof(Ray),nameof(CheckRay));
            Hook(typeof(CharacterAgent),"BlocksRay",nameof(StartCandidate),nameof(CheckCandidate));
        }
        else if (traceSight)
        {
            Hook(typeof(CharacterAgent),"CanSeeCharacter",nameof(Target));
            Hook(typeof(CharacterAgent),"SightClear",nameof(Ray));
            Hook(typeof(CharacterAgent),"LocalSightClear",nameof(LocalRay));
            Hook(typeof(CharacterAgent),"WorldSightClear",nameof(WorldRay));
            Hook(typeof(CharacterAgent),"BlocksRay",nameof(FixtureTest));
        }
        if (compareReview) Hook(typeof(CharacterAgent),"ScanCharacters",nameof(ReviewThreshold));
        if (reviewTrace==null) Hook(typeof(CharacterAgent),"SampleSight",nameof(Clock),nameof(SightEnd));
        else InstallReviewTrace();
        Hook(AccessTools.Inner(typeof(CharacterAgent),"Shot"),"Fired",nameof(Clock),nameof(ShotEnd));
#endif
        step=-warmup;
        Prepare();
        if (mainCpu>=0) PinThreads();
        File.WriteAllText(Path.Combine("..",tag+".thread"),GetCurrentThreadId().ToString());
        Log($"CLOCK thread={GetCurrentThreadId()} hz={Stopwatch.Frequency} rooms={rooms} boxes={boxes} steps={data.Length} crew={crew.Count}");
        active=this;
    }

    // Only the isolated test client is affected. Repeat before measurement
    // for pool threads created during warm-up. ETW verifies actual placement.
    private void PinThreads()
    {
        if (!OperatingSystem.IsWindows() || Environment.CurrentManagedThreadId!=simulationThread)
            throw new InvalidOperationException("Expected the Windows simulation thread");
        using var process=Process.GetCurrentProcess();
        long mainMask=1L<<mainCpu;
        int main=GetCurrentThreadId(), workers=0;
        if (step==-warmup) process.ProcessorAffinity=(nint)(mainMask|workerMask);
        if (process.ProcessorAffinity.ToInt64()!=(mainMask|workerMask))
            throw new InvalidOperationException("Unexpected test process affinity");
        bool pinned=false;
        foreach (ProcessThread thread in process.Threads)
        using (thread)
        {
            try
            {
                thread.ProcessorAffinity=(nint)(thread.Id==main ? mainMask : workerMask);
                if (thread.Id==main) pinned=true;
                else workers++;
            }
            catch (InvalidOperationException) when (thread.Id!=main) { } // exited during enumeration
            catch (System.ComponentModel.Win32Exception e) when (thread.Id!=main && e.NativeErrorCode==87) { }
        }
        if (!pinned || workers==0) throw new InvalidOperationException("Incomplete test affinity");
        Log($"PIN step={step} main={mainCpu} others={workerMask} workers={workers}");
    }
    private static Item New(string name,Character actor)=>
        new(ItemPrefab.Prefabs[name.ToIdentifier()],actor.Position+new Vector2(12,0),actor.Submarine);

    private void Prepare()
    {
        for (int i=0;i<crew.Count;i++)
        {
            if(crew[i].CurrentHull is {} room) room.Oxygen=room.Volume;
            crew[i].SelectedItem=panels[i];
            var display=panels[i].GetComponent<MiniMap>();
            display.PoweredByTinkering=step>=30 && !((cycleAll || i==0) && step%300 is >=150 and <168);
            if(!display.PoweredByTinkering) display.Voltage=0;
        }
        foreach(var room in varying) room.OxygenPercentage=20+(step%40+40)%40;
    }

    private void Fire()
    {
        for (int i=0;i<guns.Count;i++)
        {
            var actor=crew[2*i];
            var gun=guns[i];
            long start=volley!=null ? Stopwatch.GetTimestamp() : 0;
            var round=New("revolverround",actor);
            var projectile=round.GetComponent<Projectile>();
            projectile.Hitscan=false;
            long made=volley!=null ? Stopwatch.GetTimestamp() : 0;
            if(!gun.Item.OwnInventory.TryPutItem(round,actor,createNetworkEvent:false)) throw new Exception("Reload");
            actor.SetInput(InputType.Aim,false,true);
            long loaded=volley!=null ? Stopwatch.GetTimestamp() : 0;
            if(!gun.Use(1f/60,actor) || gun.LastProjectile!=projectile || projectile.User!=actor)
                throw new Exception($"Launch {step}/{i}");
            long fired=volley!=null ? Stopwatch.GetTimestamp() : 0;
            round.Remove();
            if (volley!=null && step>=0)
                volley[volleyCount++]=new(step+1,i,start,made,loaded,fired,Stopwatch.GetTimestamp());
            shots++;
        }
    }

    private static bool Native(HumanAIController __instance)
    {
        var c=active;
        if(c==null || !c.crew.Contains(__instance.Character)) return true;
        if(c.mode=="Fixed") return false;
        c.ai++;
        return true;
    }
    private static void Clock(out long __state)=>__state=Stopwatch.GetTimestamp();
    private static void MapEnd(long __state)
    {
        long end=Stopwatch.GetTimestamp();
        if (active is not {} c) return;
        c.map+=end-__state;
        c.RecordUpdate("map",__state,end);
    }
    private static void ActorEnd(long __state)
    {
        long end=Stopwatch.GetTimestamp();
        if (active is not {} c) return;
        c.actors+=end-__state;
        c.RecordUpdate("actors",__state,end);
    }
    private static void PluginStart(out Scope __state) =>
        __state=new(Stopwatch.GetTimestamp(),GC.GetAllocatedBytesForCurrentThread());
    private static void PluginEnd(Scope __state)
    {
        long end=Stopwatch.GetTimestamp();
        if(active==null) return;
        active.pluginStart=__state.Start;
        active.plugin+=end-__state.Start;
        active.pluginBytes+=GC.GetAllocatedBytesForCurrentThread()-__state.Bytes;
    }
    // Diagnostics only. Keep all formatting and I/O outside the measured steps.
    private static void DetailedStart(out Scope __state) => PluginStart(out __state);
    private static void DetailedEnd(Scope __state,System.Reflection.MethodBase __originalMethod)
    {
        long end=Stopwatch.GetTimestamp();
        // The same immutable frame can now be materialized by several workers.
        // Only the simulation thread owns this diagnostic buffer.
        if (active is not { } c || Environment.CurrentManagedThreadId!=c.simulationThread ||
            !(c.step is >=24 and <=39 or >=162 and <=174)) return;
        c.spans.Add(new(c.step+1,__originalMethod.Name,__state.Start,end,GC.GetAllocatedBytesForCurrentThread()-__state.Bytes));
    }
    private void RecordPhase(string kind,long start,long end)
    {
        if (phases==null || (uint)step>=(uint)data.Length) return;
        if (phaseCount>=phases.Length || Environment.CurrentManagedThreadId!=simulationThread)
        {
            failure??=new Exception("Invalid timing phase coverage");
            return;
        }
        phases[phaseCount++]=new(step+1,kind,start,end);
    }
    private static void ShotEnd(long __state)
    {
        long end=Stopwatch.GetTimestamp();
        if (active is not {} c) return;
        c.shot+=end-__state;
        c.RecordPhase("shot",__state,end);
    }
    // Throttle only the Draw body. Never fabricate a draw or alter simulation
    // steps. Report actual counts so a missed rendering interval is visible.
    private static bool DrawStart(out Scope __state)
    {
        __state=default;
        if (active is not {} c) return true;
        if (c.step>0) c.drawAttempts++;
        if (c.drawEvery==0) return false;
        if (c.drawEvery>0)
        {
            int slot=(c.step+c.warmup-1)/c.drawEvery;
            if (slot==c.lastDrawSlot) return false;
            c.lastDrawSlot=slot;
        }
        if (c.step>0) PluginStart(out __state);
        return true;
    }
    private static void DrawEnd(Scope __state)
    {
        if (__state.Start==0 || active is not {} c) return;
        long end=Stopwatch.GetTimestamp();
        c.drawTicks+=end-__state.Start;
        long bytes=GC.GetAllocatedBytesForCurrentThread()-__state.Bytes;
        if (c.drawn!=null && c.draws<c.drawn.Length)
            c.drawn[c.draws]=new(c.step,"draw",__state.Start,end,bytes);
        c.draws++;
        c.drawBytes+=bytes;
        if (c.traceAllocations) c.RecordAllocation("draw",__state,bytes);
    }
    // Separate diagnostic run only. Exclude the warm-up and any operation
    // straddling the start. Receive includes the nested Pending.Expand.
    private void RecordAllocation(string name,Scope scope,long bytes)
    {
        long end=Stopwatch.GetTimestamp();
        long begin=Volatile.Read(ref allocationBegin);
        if (begin==0 || scope.Start<begin) return;
        int i=Interlocked.Increment(ref allocationCount)-1;
        if (i<allocationSpans.Length)
            allocationSpans[i]=new(name,GetCurrentThreadId(),scope.Start,end,bytes);
    }
#if WITH_AAF
    // Dedicated cold-path test in the isolated editor only. Hide four test
    // characters for one review. Do not count the setup or reset as plugin work.
    private static void LossStart(out Scope __state)
    {
        if (active is {} c && c.step>=0 && c.step%120==3)
        {
            ReadOnlySpan<int> targets=[7,11,23,27];
            foreach(int i in targets)
            {
                var actor=c.crew[i];
                if(actor.InDetectable) continue;
                c.hiddenForTest.Add(actor);
                actor.InDetectable=true;
            }
            if(c.hiddenForTest.Count>0) c.hiddenPasses++;
        }
        PluginStart(out __state);
    }
    private static void LossEnd(Scope __state)
    {
        PluginEnd(__state);
        if(active is not {} c || c.hiddenForTest.Count==0) return;
        foreach(var actor in c.hiddenForTest) actor.InDetectable=false;
        c.hiddenForTest.Clear();
    }
    private static void CheckRay(CharacterAgent __instance,Vector2 start,Vector2 end,bool __result)
    {
        if (active is not {} c) return;
        Fixture empty=null;
        if (c.referenceRay(__instance,start,end,ref empty)!=__result) c.mismatches++;
        c.verified++;
    }
    private static void StartCandidate(Fixture candidate,Fixture ___inspectedWall,bool ___wholeWallBlocks,out bool __state)
        => __state=___wholeWallBlocks && candidate==___inspectedWall;
    private static void CheckCandidate(bool __state,bool __result)
    {
        if (active is {} c && __state && __result) c.solidHits++;
    }
    private static void SnapshotEnd(Scope __state) =>
        active?.RecordAllocation("snapshot",__state,GC.GetAllocatedBytesForCurrentThread()-__state.Bytes);
    private static void DisplayEnd(Scope __state) =>
        active?.RecordAllocation("display",__state,GC.GetAllocatedBytesForCurrentThread()-__state.Bytes);
    private static void TemplateEnd(Scope __state) =>
        active?.RecordAllocation("template",__state,GC.GetAllocatedBytesForCurrentThread()-__state.Bytes);
    private static void BurstEnd(Scope __state)
    {
        long bytes=GC.GetAllocatedBytesForCurrentThread()-__state.Bytes;
        if (bytes>0) active?.RecordAllocation("burst",__state,bytes);
    }
    private static void ReceiveEnd(Scope __state) =>
        active?.RecordAllocation("receive",__state,GC.GetAllocatedBytesForCurrentThread()-__state.Bytes);
    private static void ExpandEnd(Scope __state)
    {
        if (active is not {} c) return;
        long bytes=GC.GetAllocatedBytesForCurrentThread()-__state.Bytes;
        Interlocked.Add(ref c.expandedBytes,bytes);
        Interlocked.Increment(ref c.expands);
        if (c.traceAllocations) c.RecordAllocation("expand",__state,bytes);
    }
    // Only change the dense-review countdown, after SampleSight has checked
    // eligibility. Hold the world, bindings and all other code constant.
    private static void ReviewThreshold(ref int ___castsUntilQuery)
    {
        if (active is not {} c || ___castsUntilQuery!=1) return;
        int phase=((c.step%48)+48)%48;
        if (phase<12 || phase>=36)
        {
            ___castsUntilQuery=3;
            if (c.step>=0) c.delayedReviews++;
        }
        else if (c.step>=0) c.earlyReviews++;
    }
    private static void Target() { if (active!=null) active.targets++; }
    private static void Ray() { if (active!=null) active.rays++; }
    private static void LocalRay() { if (active!=null) active.local++; }
    private static void WorldRay() { if (active!=null) active.world++; }
    private static void FixtureTest() { if (active!=null) active.fixtures++; }
#endif
    private static void SightEnd(long __state,bool __0,bool __1)
    {
        long end=Stopwatch.GetTimestamp();
        if (active is not {} c) return;
        c.sight+=end-__state;
        c.scans++;
        c.RecordPhase(__0 ? __1 ? "both" : "discover" : "review",__state,end);
    }
    private static void Start()
    {
        var c=active;
        if(c==null || c.step>=c.data.Length) return;
        if (c.step==-60 && c.mainCpu>=0) c.PinThreads();
        if (c.step==0)
        {
            if (c.traceAllocations)
            {
                if (Environment.CurrentManagedThreadId!=c.simulationThread) throw new Exception("Simulation thread changed");
                c.simulationBytesAtStart=GC.GetAllocatedBytesForCurrentThread();
                Volatile.Write(ref c.allocationBegin,Stopwatch.GetTimestamp());
            }
            c.allocatedStart=GC.GetTotalAllocatedBytes(false);
            c.gen0=GC.CollectionCount(0);
            c.gen1=GC.CollectionCount(1);
            c.gen2=GC.CollectionCount(2);
        }
        c.shots=c.ai=0;
        c.scans=c.targets=c.rays=c.local=c.world=c.fixtures=0;
        c.map=c.actors=c.plugin=c.shot=c.sight=c.pluginStart=c.pluginBytes=0;
        c.allocated=GC.GetAllocatedBytesForCurrentThread();
        c.gameStart=Stopwatch.GetTimestamp();
        if(c.step%4==0)
            try { c.Fire(); } catch(Exception e){ c.failure=e; }
    }
    private static void End()
    {
        long end=Stopwatch.GetTimestamp();
        var c=active;
        if(c==null || c.step>=c.data.Length) return;
        if(c.step>=0)
        {
            long bytes=GC.GetAllocatedBytesForCurrentThread()-c.allocated;
            int range=0;
            for(int i=0;i<c.crew.Count;i++)
                if (Vector2.DistanceSquared(c.crew[i].WorldPosition,c.panels[i].WorldPosition)<150*150) range++;
            c.data[c.step]=new(c.gameStart,end-c.gameStart,c.map,c.actors,bytes,c.shots,c.ai,range,c.plugin,c.shot,c.sight,c.pluginStart,c.pluginBytes,c.scans,c.targets,c.rays,c.local,c.world,c.fixtures);
        }
        c.step++;
    }
    private void Finish()
    {
        active=null;
        stage=-1;
        long processBytes=GC.GetTotalAllocatedBytes(false)-allocatedStart;
        int g0=GC.CollectionCount(0)-gen0,g1=GC.CollectionCount(1)-gen1,g2=GC.CollectionCount(2)-gen2;
        if (traceAllocations)
        {
            long simulationBytes=GC.GetAllocatedBytesForCurrentThread()-simulationBytesAtStart;
            long end=Stopwatch.GetTimestamp();
            long inside=data.Sum(x=>x.Bytes);
            int count=Volatile.Read(ref allocationCount);
            if (Environment.CurrentManagedThreadId!=simulationThread || simulationBytes<inside ||
                count==0 || count>allocationSpans.Length) throw new Exception("Invalid allocation coverage");
            Log($"ALLOC simulation={simulationBytes} update={inside} outside={simulationBytes-inside} otherApprox={processBytes-simulationBytes} start={allocationBegin} end={end}");
            using var output=new StreamWriter(Path.Combine("..",tag+"-allocations.csv"));
            output.WriteLine("name,tid,start,end,bytes");
            for (int i=0;i<count;i++)
            {
                var s=allocationSpans[i];
                if (s.Name==null || s.End>end || s.Bytes<0) throw new Exception("Incomplete allocation span");
                output.WriteLine($"{s.Name},{s.Tid},{s.Start},{s.End},{s.Bytes}");
            }
        }
        Log($"PROCESS bytes={processBytes} g0={g0} g1={g1} g2={g2}");
        if (drawEvery>=0 || traceAllocations)
            Log($"DRAW every={drawEvery} attempted={drawAttempts} executed={draws} bytes={drawBytes} ticks={drawTicks}");
        if (drawn!=null)
        {
            if (draws>drawn.Length) throw new Exception("Draw log overflow");
            using var drawLog=new StreamWriter(Path.Combine("..",tag+"-draw.csv"));
            drawLog.WriteLine("after,start,end,bytes");
            foreach(var x in drawn.AsSpan(0,draws)) drawLog.WriteLine($"{x.Step},{x.Begin},{x.End},{x.Bytes}");
        }
        int total=data.Sum(x=>x.Shots);
        if(total!=data.Length*2 || data.Any(x=>x.Map<=0 || x.Characters<=0) ||
            crew.Any(c=>c.Removed || c.IsDead)) throw new Exception("Invalid fixture");
        Log($"MEASURE shots={total} ai={data.Sum(x=>x.Native)} range={data.Average(x=>x.InRange):F1}");
        SaveVolley(total);
#if WITH_AAF
        reviewTrace?.Save(tag,data.Sum(x=>x.Scans));
        if (contactLoss)
        {
            Log($"LOSS passes={hiddenPasses} events={lostEvents}");
            if(hiddenForTest.Count!=0 || hiddenPasses==0 || lostEvents==0)
                throw new Exception("Missing contact loss coverage");
        }
        if (recorder.FullReadings) Log($"FULL sampled={recorder.FullSamples}");
        if (referenceRay!=null)
        {
            Log($"VERIFY rays={verified} intactHits={solidHits} mismatches={mismatches}");
            if (verified==0 || mismatches!=0) throw new Exception("Visibility comparison failed");
        }
        if (compareReview)
        {
            Log($"REVIEW ABBA block=12 delayed={delayedReviews} early={earlyReviews}");
            if (delayedReviews==0 || earlyReviews==0) throw new Exception("Review thresholds not exercised");
        }
        Log($"EVENTS seen={recorder.EventsSeen} monitor={recorder.MonitorEvents} bytes={expandedBytes} calls={expands} traceSight={traceSight}");
        if (recorder.MonitorEvents==0 || expands==0) throw new Exception("Missing monitor events");
        Log($"AAF frames={frames} readings={readings} errors={handles.Sum(h=>h.Metrics.Failures)} skipped={handles.Sum(h=>h.Metrics.Skipped)}");
        if(data.Any(x=>x.Plugin<=0 || x.Native!=0 || x.Shots>0 && x.Shot<=0) || data.All(x=>x.Sight==0) ||
            frames==0 || readings==0 || handles.Any(h=>h.Metrics.Failures!=0 || h.Metrics.Timeouts!=0)) throw new Exception("Binding failed");
        foreach(var h in handles)h.Dispose();
#endif
        if (traceDisplay)
        {
            using var detail=new StreamWriter(Path.Combine("..",tag+"-display.csv"));
            detail.WriteLine("step,name,start,end,bytes");
            foreach(var s in spans) detail.WriteLine($"{s.Step},{s.Name},{s.Begin},{s.End},{s.Bytes}");
        }
        if (phases!=null)
        {
            if (phaseCount==0 || phaseCount!=data.Sum(r=>r.Shots+r.Scans))
                throw new Exception("Incomplete sight or shot timing");
            using var detail=new StreamWriter(Path.Combine("..",tag+"-phases.csv"));
            detail.WriteLine("step,kind,start,end");
            for (int i=0;i<phaseCount;i++)
            {
                var p=phases[i];
                detail.WriteLine($"{p.Step},{p.Kind},{p.Start},{p.End}");
            }
            Log($"PHASES count={phaseCount}");
        }
        using(var f=new StreamWriter(Path.Combine("..",tag+"-compare.csv")))
        {
            f.WriteLine("step,qpc,duration,map,actors,bytes,shots,ai,range,plugin,shot,sight,plugin_qpc,plugin_bytes,scans,targets,rays,local,world,fixtures");
            int i=0;
            foreach(var r in data)
                f.WriteLine($"{++i},{r.Start},{r.Duration},{r.Map},{r.Characters},{r.Bytes},{r.Shots},{r.Native},{r.InRange},{r.Plugin},{r.Shot},{r.Sight},{r.PluginStart},{r.PluginBytes},{r.Scans},{r.Targets},{r.Rays},{r.Local},{r.World},{r.Fixtures}");
        }
        Log("DONE perceptioncost");
    }
}
