#if CLIENT
using System.Diagnostics;
using System.Runtime.InteropServices;
using AdvancedAIFramework.Navigation;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

// Opt-in, since timing each individual line of sight perturbs the measurement.
internal sealed partial class PerceptionCost
{
    // Run each segment again without a candidate. Only the outer call counts as a
    // perception ray. The extra casts make these correctness runs unsuitable for timing.
    private delegate bool RayTest(CharacterAgent observer,Vector2 start,Vector2 end,ref Fixture candidate);
    private static RayTest fullRay;
    private static bool comparing;
    private static int checkedRays, localRays, testedCandidates, blockedRays, rayErrors;
    private static void LocalStart() => localRays++;
    private static void CandidateStart() => testedCandidates++;
    private static void CandidateFinish(bool __result) { if (__result) blockedRays++; }
    private static void VerifyStart() { if (!comparing) Ray(); }
    private static void VerifyFinish(CharacterAgent __instance,Vector2 start,Vector2 end,bool __result)
    {
        if (comparing) return;
        comparing=true;
        try
        {
            Fixture empty=null;
            if (fullRay(__instance,start,end,ref empty)!=__result) rayErrors++;
            checkedRays++;
        }
        finally { comparing=false; }
    }

    private void CheckRayFallbacks()
    {
        var world=Barotrauma.GameMain.World;
        var start=Barotrauma.Submarine.MainSub.SimPosition+new Vector2(100,100);
        var forward=new Vector2(crew[0].AnimController.Dir>0 ? 1 : -1,0);
        var cast=HarmonyLib.AccessTools.Method(typeof(CharacterAgent),"SightClear").CreateDelegate<RayTest>();
        var countdown=HarmonyLib.AccessTools.Field(typeof(CharacterAgent),"castsUntilQuery");
        var complete=HarmonyLib.AccessTools.Field(typeof(CharacterAgent),"completeQuery");
        var fixtures=new List<Body>();
        void Add(float distance,int count,bool sensor=false)
        {
            var body=world.CreateBody(start+forward*distance,0,FarseerPhysics.BodyType.Static,false);
            fixtures.Add(body);
            for (int i=0;i<count;i++)
                body.CreateFixture(new FarseerPhysics.Collision.Shapes.CircleShape(.2f,1),
                    Barotrauma.Physics.CollisionWall,Category.All).IsSensor=sensor;
        }
        void Check(float distance,bool visible,bool collected)
        {
            var observer=new CharacterAgent(crew[0]);
            countdown.SetValue(observer,1);
            Fixture candidate=null,reference=null;
            var end=start+forward*distance;
            if (cast(observer,start,end,ref candidate)!=visible ||
                fullRay(observer,start,end,ref reference)!=visible || (bool)complete.GetValue(observer)!=collected)
                throw new Exception($"Visibility fallback distance={distance} expected={visible} collected={collected}");
        }
        try
        {
            Add(1,1,true);
            Add(13,1);
            Check(3,true,true);
            Check(15,false,true);
            Add(2,1);
            Check(3,false,true);
            Add(4,24);
            Check(3,false,false);
            log("RAY FALLBACK sensor, out-of-bounds, local wall, overflow passed");
        }
        finally { foreach (var body in fixtures) world.Remove(body); }
    }

    private struct Detail
    {
        internal long Fire, BeforePower, Power, Rays, Display, MapBytes, GameBytes;
        internal long GameStart, RegistryStart, MapStart, ItemsStart, PowerStart, CharactersStart;
        internal long Conditions, Items, Client, ItemPause, ItemBytes, PowerBytes, DisplayFirst;
        internal long DevicePeak, DevicePeakStart, DisplayPeak, DisplayPeakStart;
        internal ulong MapCycles, PowerCycles, ItemCycles;
        internal long Pause, RegistryPause, MapPause, GapPause, ProcessBytes, Expanded;
        internal int Gen0, Gen1, Gen2;
        internal bool FullRay;
    }

    // Current simulation thread only. Cycles help distinguish time off CPU from
    // work on the thread, but clock frequency varies. Never convert cycles to ms.
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")]
    private static extern int GetCurrentThreadId();
    [DllImport("kernel32.dll")]
    private static extern bool QueryThreadCycleTime(IntPtr thread,out ulong cycles);
    private static ulong Cycles()
    {
        if (!QueryThreadCycleTime(GetCurrentThread(),out ulong value))
            throw new InvalidOperationException("Missing simulation thread cycle counter");
        return value;
    }
    private static ulong mapCycles,powerCycles,itemCycles;
    private static long itemPause,itemBytes,powerBytes,itemStart;
    private static bool compareRays, compareTargets;
    private static Detail[] details;
    private static Detail detail;
    private static long gameBytes, mapBytes, mapStart, gamePause, registryPause, mapPause;
    private static long expanded, prevExpanded, prevPause, prevBytes;
    private static int prev0, prev1, prev2;
    private static long Pause() => GC.GetTotalPauseDuration().Ticks;

    private static void BeginDetail()
    {
        detail=default;
        // Each block contains three synchronized volleys and two policy decisions.
        detail.FullRay=compareRays && (count / 12 & 3) is 0 or 3;
        gameBytes=GC.GetAllocatedBytesForCurrentThread();
        gamePause=Pause();
    }

    // Include the interval between updates for process-wide counter deltas. Keep
    // measuring throughout warm-up so the first recorded row has a valid baseline.
    private static void EndDetail(int index)
    {
        long end=Pause(), bytes=GC.GetTotalAllocatedBytes(false), worker=Interlocked.Read(ref expanded);
        int g0=GC.CollectionCount(0), g1=GC.CollectionCount(1), g2=GC.CollectionCount(2);
        detail.GameBytes=GC.GetAllocatedBytesForCurrentThread()-gameBytes;
        detail.Pause=end-gamePause;
        detail.GapPause=gamePause-prevPause;
        detail.Gen0=g0-prev0;
        detail.Gen1=g1-prev1;
        detail.Gen2=g2-prev2;
        detail.ProcessBytes=bytes-prevBytes;
        detail.Expanded=worker-prevExpanded;
        if (index>=0) details[index]=detail;
        if (itemFrames!=null && index>=0) itemFrames[index]=itemFrame;
        (prevPause,prevBytes,prevExpanded,prev0,prev1,prev2)=(end,bytes,worker,g0,g1,g2);
    }

    private static void MapStart(out long __state)
    {
        mapCycles=Cycles();
        mapPause=Pause();
        mapBytes=GC.GetAllocatedBytesForCurrentThread();
        detail.MapStart=mapStart=__state=Stopwatch.GetTimestamp();
    }

    private static void PowerStart(out long __state)
    {
        powerBytes=GC.GetAllocatedBytesForCurrentThread();
        powerCycles=Cycles();
        __state=Stopwatch.GetTimestamp();
        detail.PowerStart=__state;
        detail.BeforePower=__state-mapStart;
    }
    private static void PowerFinish(long __state)
    {
        detail.Power=Stopwatch.GetTimestamp()-__state;
        detail.PowerCycles=Cycles()-powerCycles;
        detail.PowerBytes=GC.GetAllocatedBytesForCurrentThread()-powerBytes;
    }

    // On this client the native item loop runs between these two calls. Avoid
    // patching Item.Update thousands of times per step.
    private static void ConditionsEnd(long __state)
    {
        detail.Conditions=Stopwatch.GetTimestamp()-__state;
        if (itemFrames!=null) { itemFrame=default; tracingItems=true; }
        itemPause=Pause();
        itemBytes=GC.GetAllocatedBytesForCurrentThread();
        itemCycles=Cycles();
        detail.ItemsStart=itemStart=Stopwatch.GetTimestamp();
    }
    private static void ClientStart(out long __state)
    {
        detail.Items=Stopwatch.GetTimestamp()-itemStart;
        tracingItems=false;
        detail.ItemCycles=Cycles()-itemCycles;
        detail.ItemBytes=GC.GetAllocatedBytesForCurrentThread()-itemBytes;
        detail.ItemPause=Pause()-itemPause;
        __state=Stopwatch.GetTimestamp();
    }
    private static void ClientEnd(long __state) => detail.Client=Stopwatch.GetTimestamp()-__state;
    private static void MapFinish(long __state)
    {
        MapEnd(__state);
        detail.MapCycles=Cycles()-mapCycles;
        detail.MapPause=Pause()-mapPause;
        detail.MapBytes=GC.GetAllocatedBytesForCurrentThread()-mapBytes;
    }

    // CompareTargets isolates candidate reuse. The full-ray control must also
    // disable the per-pass query, otherwise it no longer measures world casts.
    private static void ControlQuery(ref int ___castsUntilQuery)
    {
        if (compareTargets || detail.FullRay) ___castsUntilQuery=0;
    }

    private static void CompareTargetStart(ref Fixture candidate)
    {
        if (detail.FullRay) candidate=null;
    }

    private static void CompareStart(ref Fixture candidate,out long __state)
    {
        if (detail.FullRay) candidate=null;
        RayStart(out __state);
    }

    private static void RayStart(out long __state)
    {
        Ray();
        __state=scanning ? Stopwatch.GetTimestamp() : 0;
    }
    private static void RayFinish(long __state)
    {
        if (__state!=0) detail.Rays+=Stopwatch.GetTimestamp()-__state;
    }
    private static void DisplayFinish(long __state)
    {
        long elapsed=Stopwatch.GetTimestamp()-__state;
        if (elapsed>detail.DisplayPeak) (detail.DisplayPeak,detail.DisplayPeakStart)=(elapsed,__state);
        if (detail.Display==0) detail.DisplayFirst=elapsed;
        detail.Display+=elapsed;
    }
    private static void ExpandStart(out long __state) => __state=GC.GetAllocatedBytesForCurrentThread();
    private static void ExpandFinish(long __state) =>
        Interlocked.Add(ref expanded,GC.GetAllocatedBytesForCurrentThread()-__state);

    private void WriteDetail()
    {
        using var file=new StreamWriter(Path.Combine("..",$"detail-{tag}-{crew.Count}-{repeat+1}.csv"));
        file.WriteLine("fire_us,before_power_us,power_us,after_power_us,rays_us,display_us,pause_us,registry_pause_us,map_pause_us,gap_pause_us,gc0,gc1,gc2,game_bytes,map_bytes,expanded_bytes,process_bytes,full_ray,conditions_us,items_us,client_us,tail_us,map_cycles,power_cycles,items_cycles,items_pause_us,power_bytes,items_bytes,first_display_us,game_qpc,registry_qpc,map_qpc,items_qpc,power_qpc,characters_qpc,device_peak_us,device_peak_qpc,display_peak_us,display_peak_qpc");
        for (int i=0;i<details.Length;i++)
        {
            ref var d=ref details[i];
            long tail=samples[i].Map-d.BeforePower-d.Power;
            long remaining=tail-d.Conditions-d.Items-d.Client;
            if (d.BeforePower<=0 || d.Power<=0 || remaining<0 || d.Items<=0 || d.ItemCycles==0 ||
                d.MapCycles<d.PowerCycles+d.ItemCycles || samples[i].Rays>0 && d.Rays<=0)
                throw new Exception($"Missing detailed timing at {i}");
            file.WriteLine(FormattableString.Invariant($"{Us(d.Fire):F2},{Us(d.BeforePower):F2},{Us(d.Power):F2},{Us(tail):F2},{Us(d.Rays):F2},{Us(d.Display):F2},{d.Pause/10d:F1},{d.RegistryPause/10d:F1},{d.MapPause/10d:F1},{d.GapPause/10d:F1},{d.Gen0},{d.Gen1},{d.Gen2},{d.GameBytes},{d.MapBytes},{d.Expanded},{d.ProcessBytes},{(d.FullRay ? 1 : 0)},{Us(d.Conditions):F2},{Us(d.Items):F2},{Us(d.Client):F2},{Us(remaining):F2},{d.MapCycles},{d.PowerCycles},{d.ItemCycles},{d.ItemPause/10d:F1},{d.PowerBytes},{d.ItemBytes},{Us(d.DisplayFirst):F2},{d.GameStart},{d.RegistryStart},{d.MapStart},{d.ItemsStart},{d.PowerStart},{d.CharactersStart},{Us(d.DevicePeak):F2},{d.DevicePeakStart},{Us(d.DisplayPeak):F2},{d.DisplayPeakStart}"));
        }
    }
}
#endif
