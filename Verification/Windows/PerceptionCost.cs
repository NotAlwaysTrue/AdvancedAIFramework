#if CLIENT
using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using AdvancedAIFramework.Contracts;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using PolicyProbe;
using System.Diagnostics;
using System.Collections.Immutable;
using System.Globalization;

// Probe-only counters. Measure game simulation and registry separately. Do not put I/O in a measured step.
internal sealed partial class PerceptionCost
{
    private readonly Action<string> log;
    private readonly List<AICharacter> crew;
    private readonly List<IAgentHandle> handles = [];
    private readonly Recorder recorder = new();
    private readonly Harmony timers = new("AAF.PerceptionCost");
    private readonly Vector2 origin;
    private readonly int[] sizes;
    private int warmup;
    private readonly string tag;
    private readonly bool team;
    private int size, repeat;
    private long missing, received;
    private int collections;
    private IAgentGroupHandle<ControlSnapshot,ControlIntent> group;

    private sealed class Orders : ITeamOrders, IGroupAgent<Orders,ControlSnapshot,ControlIntent>
    {
        public ImmutableArray<TeamTask> Tasks => [];
        public long Lease(string name) => 1;
        public bool IsValid => true;
        public long ResourceVersion => 1;
        public void OnAttached(GroupContext context) {}
        public Orders Observe() => this;
        public bool ValidatePlan(GroupSnapshot<Orders,ControlSnapshot> snapshot,GroupPlan<ControlIntent> plan) => true;
        public void OnPlanCommitted(GroupPlan<ControlIntent> plan) {}
        public void OnPlanInvalidated(long id,GroupInvalidation reason) {}
        public void OnDetached(AgentStopReason reason) {}
    }

    private struct Step
    {
        public long Registry, Game, Sight, Hearing, Devices, Capture, Execute, Dispatch, Alloc;
        public int Scans, Rays, Decisions, Launches;
        public long Shot, ShotBytes, Map, Characters, Plugin;
    }
    private static Step[] samples;
    private static Step current;
    private static int count;
    private static long start, allocation;
    private static bool measuring, scanning;
    private static double Us(long ticks) => ticks*(1000000d/Stopwatch.Frequency);

    public PerceptionCost(AICharacter[] actors,Vector2 origin,Action<string> write)
    {
        log=write;
        crew=[actors[0]];
        this.origin=origin;
        var args=File.ReadAllText("perceptioncost.txt").Trim().Split(' ');
        tag=Path.GetFileName(args[1]);
        team=args[0]=="team";
        sizes=args[0]=="quick" ? [1,8,32] : [32];
        warmup=args[0]=="long" ? 1800 : 60;
        samples=new Step[args[0]=="long" ? 7200 : 180];
        PrepareStress(args);
        var assembly=typeof(AgentRuntime).Assembly;
        var powerMode=Environment.GetEnvironmentVariable("AAF_NATIVE_POWER");
        if (powerMode is "1" or "voltage")
        {
            var patch=assembly.GetType("AdvancedAIFramework.NativePower",true);
            if (AccessTools.Property(patch,"VoltageApplied").GetValue(null) is not true)
                throw new Exception("Voltage optimization inactive");
            log("VOLTAGE query active");
            if (powerMode=="1")
            {
                if (AccessTools.Property(patch,"ConnectionsApplied").GetValue(null) is not true)
                    throw new Exception("Connection optimization inactive");
                log("CONNECTIONS query active");
            }
            if (args.Length>=13 && args[12]=="1")
            {
                CheckVoltage();
                if (powerMode=="1" && large) CheckConnections();
            }
        }
        void Hook(Type type,string method,string prefix,string postfix=null)
        {
            try
            {
                timers.Patch(AccessTools.Method(type,method),
                    prefix:new HarmonyMethod(typeof(PerceptionCost),prefix),
                    postfix:postfix==null ? null : new HarmonyMethod(typeof(PerceptionCost),postfix));
            }
            catch (Exception ex) when (type.Assembly!=assembly)
            {
                log($"UNAVAILABLE {type.Name}.{method} {ex.GetBaseException().Message}");
            }
            catch (Exception ex) { throw new Exception(type.Name+"."+method,ex); }
        }
        ConfigureWork(args,Hook);
        Hook(assembly.GetType("AdvancedAIFramework.Runtime.AgentRegistry",true),"Tick",nameof(Before),nameof(After));
        Hook(typeof(GameScreen),"Update",nameof(GameStart),nameof(Game));
        if (surge || details!=null)
        {
            Hook(typeof(MapEntity),"UpdateAll",details!=null ? nameof(MapStart) : nameof(Timer),details!=null ? nameof(MapFinish) : nameof(MapEnd));
            Hook(typeof(Character),"UpdateAll",nameof(Timer),nameof(CharactersEnd));
            Hook(typeof(AdvancedAIFramework.Plugin),"Update",nameof(Timer),nameof(PluginEnd));
        }
        if (firing) Hook(AccessTools.Inner(typeof(CharacterAgent),"Shot"),"Fired",nameof(ShotStart),nameof(ShotEnd));
        Hook(typeof(CharacterAgent),"SampleSight",nameof(SightStart),nameof(SightEnd));
        Hook(typeof(CharacterAgent),"SampleHearing",nameof(Timer),nameof(Hearing));
        Hook(typeof(CharacterAgent),"SampleDevices",nameof(Timer),nameof(Devices));
        Hook(typeof(CharacterAgent),"CaptureRestricted",nameof(Timer),nameof(Capture));
        Hook(assembly.GetType("AdvancedAIFramework.Runtime.AgentInstance",true),"Execute",nameof(Timer),nameof(Execute));
        Hook(assembly.GetType("AdvancedAIFramework.Scheduling.InferenceQueue",true),"Dispatch",paired ? nameof(PairDispatch) : nameof(Timer),nameof(Dispatch));
        if (details!=null)
        {
            Hook(typeof(Barotrauma.Items.Components.Powered),"UpdatePower",nameof(PowerStart),nameof(PowerFinish));
            if (args.Length>=13 && args[12]=="1") EnableItemTrace(Hook);
            Hook(typeof(Item),"UpdatePendingConditionUpdates",nameof(Timer),nameof(ConditionsEnd));
            Hook(typeof(MapEntity),"UpdateAllProjSpecific",nameof(ClientStart),nameof(ClientEnd));
            if (args.Length>=12 && args[11]=="1")
            {
                File.WriteAllText(Path.Combine("..",tag+".thread"),GetCurrentThreadId().ToString(CultureInfo.InvariantCulture));
                log($"CLOCK thread={GetCurrentThreadId()} hz={Stopwatch.Frequency}");
            }
            compareTargets=args.Length>=10 && args[9]=="1";
            compareRays=compareTargets || args.Length>=9 && args[8]=="1";
            if (compareRays && AccessTools.Method(typeof(CharacterAgent),"ScanCharacters")!=null)
                Hook(typeof(CharacterAgent),"ScanCharacters",nameof(ControlQuery));
            if (compareTargets)
            {
                Hook(typeof(CharacterAgent),"CanSeeCharacter",nameof(CompareTargetStart));
                log("COMPARE per-target vs per-pass");
            }
            Hook(typeof(CharacterAgent),"SightClear",compareRays && !compareTargets ? nameof(CompareStart) : nameof(RayStart),nameof(RayFinish));
            Hook(AccessTools.Inner(typeof(CharacterAgent),"DirectDisplay"),"Sample",nameof(Timer),nameof(DisplayFinish));
            Hook(assembly.GetType("AdvancedAIFramework.Perception.Inbox+Pending",true),"Expand",nameof(ExpandStart),nameof(ExpandFinish));
        }
        else if (args.Length>=8 && args[7]=="1")
        {
            var world=AccessTools.Method(typeof(CharacterAgent),"WorldSightClear");
            fullRay=(world ?? AccessTools.Method(typeof(CharacterAgent),"SightClear")).CreateDelegate<RayTest>();
            if (world!=null)
            {
                CheckRayFallbacks();
                Hook(typeof(CharacterAgent),"LocalSightClear",nameof(LocalStart));
            }
            Hook(typeof(CharacterAgent),"SightClear",nameof(VerifyStart),nameof(VerifyFinish));
            Hook(typeof(CharacterAgent),"BlocksRay",nameof(CandidateStart),nameof(CandidateFinish));
        }
        else if (AccessTools.Method(typeof(CharacterAgent),"SightClear")!=null)
            Hook(typeof(CharacterAgent),"SightClear",nameof(Ray));
        else Hook(typeof(Submarine),"CheckVisibility",nameof(Ray));
        log($"PROFILE {args[0]} warmup={warmup} steps={samples.Length} hz={1d/Timing.Step:F1}");
        Begin();
    }
    private static void Timer(out long __state) => __state=Stopwatch.GetTimestamp();
    private static void Game(long __state)
    {
        if (details!=null && count<=0) EndDetail(-1);
        if (count>0 && count<=samples.Length)
        {
            ref var step=ref samples[count-1];
            step.Game=Stopwatch.GetTimestamp()-__state;
            step.Shot=shotTime;
            step.Launches=launches;
            step.ShotBytes=shotBytes;
            step.Map=mapTime;
            step.Characters=characterTime;
            step.Plugin=pluginTime;
            if (details!=null) { detail.GameStart=__state; EndDetail(count-1); }
        }
    }
    private static void SightStart(out long __state)
    {
        scanning=measuring;
        __state=Stopwatch.GetTimestamp();
    }
    private static void SightEnd(long __state)
    {
        current.Sight+=Stopwatch.GetTimestamp()-__state;
        current.Scans++;
        scanning=false;
    }
    private static void Ray() { if (scanning) current.Rays++; }
    private static void Hearing(long __state) => current.Hearing+=Stopwatch.GetTimestamp()-__state;
    private static void Devices(long __state)
    {
        long elapsed=Stopwatch.GetTimestamp()-__state;
        current.Devices+=elapsed;
        if (details!=null && elapsed>detail.DevicePeak)
            (detail.DevicePeak,detail.DevicePeakStart)=(elapsed,__state);
    }
    private static void Capture(long __state)
    {
        current.Capture+=Stopwatch.GetTimestamp()-__state;
        current.Decisions++;
    }
    private static void Execute(long __state) => current.Execute+=Stopwatch.GetTimestamp()-__state;
    private static void Dispatch(long __state) => current.Dispatch+=Stopwatch.GetTimestamp()-__state;
    private static void Before()
    {
        if (details!=null) registryPause=Pause();
        current=default;
        measuring=true;
        allocation=GC.GetAllocatedBytesForCurrentThread();
        start=Stopwatch.GetTimestamp();
    }
    private static void After()
    {
        measuring=false;
        if (count<0) { count++; return; }
        if (count>=samples.Length) return;
        current.Registry=Stopwatch.GetTimestamp()-start;
        current.Alloc=GC.GetAllocatedBytesForCurrentThread()-allocation;
        if (details!=null) { detail.RegistryStart=start; detail.RegistryPause=Pause()-registryPause; }
        samples[count++]=current;
    }

    private void Begin()
    {
        count=-warmup;
        missing=received=0;
        while (crew.Count<sizes[size])
        {
            var bot=(AICharacter)Character.Create(crew[0].SpeciesName,origin+new Vector2(0,366),
                "observer-"+crew.Count,createNetworkEvent:false,spawnInitialItems:false);
            bot.SetOriginalTeamAndChangeTeam(crew[0].TeamID,true);
            crew.Add(bot);
        }
        if (team && !CharacterPolicies.TryCreateGroup("cost",new Orders(),recorder,new(),out group,out var failure))
            throw new Exception("team "+failure);
        for (int i=0;i<crew.Count;i++)
        {
            var actor=crew[i];
            actor.TeleportTo(origin+new Vector2(-420+55*(i%16),366-256*(i/16)));
            actor.AnimController.Collider.ResetDynamics();
            var controller=new CharacterAgent(actor);
            IAgentHandle handle;
            BindError error;
            if (!(team ? group.TryBind(actor,controller,out handle,out error)
                       : CharacterPolicies.TryBind("cost",actor,controller,policies[i%policies.Length],new(),out handle,out error)))
                throw new Exception($"bind {i} {error}");
            handles.Add(handle);
        }
        BeginStress();
        collections=GC.CollectionCount(0);
    }

    public bool Tick()
    {
        // The sealed test rooms have no life support. Keep the load constant throughout a long run.
        foreach (var actor in crew)
            if (actor.CurrentHull is { } room) room.Oxygen=room.Volume;
        DrivePanels();
        foreach (var policy in policies)
        while (policy.Frames.TryDequeue(out var frame))
        {
            received++;
            CheckStress(frame);
            if (frame.Delta.MissingFrom is { } from) missing+=frame.Delta.MissingThrough.Value-from+1;
        }
        if (count<samples.Length) return false;
        int gc=GC.CollectionCount(0)-collections;
        var applied=handles.Sum(h=>h.Metrics.Applied);
        var errors=handles.Sum(h=>h.Metrics.Failures);
        double P(Func<Step,long> get,double p=.95) =>
            Us(samples.Select(get).Order().ElementAt((int)Math.Ceiling(p*count)-1));
        log(FormattableString.Invariant($"COST n={crew.Count} repeat={repeat+1} steps={count} median_us={P(s=>s.Registry,.5):F1} p95_us={P(s=>s.Registry):F1} p99_us={P(s=>s.Registry,.99):F1} max_us={P(s=>s.Registry,1):F1} B_step={samples.Average(s=>s.Alloc):F0} gc0={gc} applied={applied} received={received} skipped={handles.Sum(h=>h.Metrics.Skipped)} faults={errors} timeouts={handles.Sum(h=>h.Metrics.Timeouts)} lost={missing}"));
        log(FormattableString.Invariant($"P95 game={P(s=>s.Game):F1} sight={P(s=>s.Sight):F1} hear={P(s=>s.Hearing):F1} devices={P(s=>s.Devices):F1} capture={P(s=>s.Capture):F1} execute={P(s=>s.Execute):F1} dispatch={P(s=>s.Dispatch):F1} peak_scans={samples.Max(s=>s.Scans)} peak_los={samples.Max(s=>s.Rays)} peak_decisions={samples.Max(s=>s.Decisions)} los_member_step={samples.Average(s=>s.Rays)/crew.Count:F2} mean_us={samples.Average(s=>Us(s.Registry)):F1}"));
        using (var file=new StreamWriter(Path.Combine("..",$"{tag}-{crew.Count}-{repeat+1}.csv")))
        {
            file.WriteLine("registry_us,game_us,sight_us,hearing_us,devices_us,capture_us,execute_us,dispatch_us,bytes,scans,los,decisions,shot_us,shots,shot_bytes,map_us,characters_us,plugin_us");
            foreach (var s in samples)
                file.WriteLine(FormattableString.Invariant($"{Us(s.Registry):F2},{Us(s.Game):F2},{Us(s.Sight):F2},{Us(s.Hearing):F2},{Us(s.Devices):F2},{Us(s.Capture):F2},{Us(s.Execute):F2},{Us(s.Dispatch):F2},{s.Alloc},{s.Scans},{s.Rays},{s.Decisions},{Us(s.Shot):F2},{s.Launches},{s.ShotBytes},{Us(s.Map):F2},{Us(s.Characters):F2},{Us(s.Plugin):F2}"));
        }
        if (fullRay!=null)
        {
            log($"RAYS checked={checkedRays} local={localRays} candidates={testedCandidates} blocked={blockedRays} mismatches={rayErrors}");
            if (checkedRays==0 || testedCandidates==0 || blockedRays==0 || rayErrors!=0)
                throw new Exception("Incomplete or inconsistent ray validation");
            checkedRays=localRays=testedCandidates=blockedRays=rayErrors=0;
        }
        if (details!=null) WriteDetail();
        if (itemFrames!=null) WriteItems();
        SaveWorkers();
        FinishStress();
        if (handles.Any(h=>h.State!=AgentState.Running || h.Metrics.Applied==0) || errors>0 || missing!=initialOverflow ||
            samples.All(s=>s.Scans==0) || received==0)
            throw new Exception("inactive observer or incomplete measurement: "+string.Join(",",
                handles.Where(h=>h.State!=AgentState.Running || h.Metrics.Applied==0)
                    .Select(h=>$"{h.Id}/{h.StopReason}/{h.Metrics.LastError}")));
        group?.Dispose();
        foreach (var handle in handles) handle.Dispose();
        handles.Clear();
        if (++repeat==repetitions) { repeat=0; size++; }
        if (size<sizes.Length) { Begin(); return false; }
        activeStress=null;
        details=null;
        fullRay=null;
        timers.UnpatchSelf();
        log("DONE perceptioncost");
        return true;
    }
}
#endif
