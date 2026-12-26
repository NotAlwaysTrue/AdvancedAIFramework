#if CLIENT
using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using HarmonyLib;
using PolicyProbe;
using System.Collections.Immutable;
using System.Diagnostics;

// Probe-only. Measure synchronous Recorder batches on the worker that actually
// runs them. Do not attribute a pooled thread's other tasks to the framework.
internal sealed partial class PerceptionCost
{
    private Recorder[] policies;
    private static bool paired;
    private static int matrix;
    private static readonly int[] order = [0,1,5,2,4,3];
    private static RuntimeOptions[] modes;
    [ThreadStatic] private static int priority;
    private static RuntimeOptions limited,full;
    private static System.Reflection.PropertyInfo queueOptions;
    private static int pairMode;
    private static int workSize, simulationTid, recorded, asyncWork;
    private static WorkerSample[] workers;
    private readonly record struct WorkerSample(long Step,long Start,long End,int Tid,int Members,int Iterations,int Mode,int Priority);
    [ThreadStatic] private static int members;
    [ThreadStatic] private static long decisionStep;
    [ThreadStatic] private static int iterations;
    [ThreadStatic] private static float output;

    private void ConfigureWork(string[] args,Action<Type,string,string,string> hook)
    {
        policies=[recorder];
        if (args.Length<17 || args[13]!="1") return;
        int width=int.Parse(args[14]);
        int cap=int.Parse(args[15]);
        workSize=int.Parse(args[16]);
        var options=new RuntimeOptions { InferencePrefetch=args.Length>17 ? int.Parse(args[17]) : 0 };
        if (cap>0) options=options with { MaxConcurrency=cap };
        AgentRuntime.Configure(options);
        matrix=args.Length>19 ? int.Parse(args[19]) : 0;
        paired=matrix>0 || args.Length>18 && args[18]=="1";
        pairMode=0;
        if (paired)
        {
            if (matrix>0)
                modes=Enumerable.Range(0,6).Select(i=>
                {
                    int limit=12>>(i%3);
                    return options with { MaxConcurrency=limit, InferencePrefetch=12-limit, LowerInferencePriority=i>=3 };
                }).ToArray();
            limited=options;
            full=options with { MaxConcurrency=width, InferencePrefetch=0 };
            var queue=typeof(AgentRuntime).Assembly.GetType("AdvancedAIFramework.Scheduling.InferenceQueue",true);
            queueOptions=AccessTools.Property(queue,"Options") ?? throw new MissingMemberException("Options");
            if (samples.Length%240!=0 || warmup%60!=0) throw new ArgumentException("Invalid pair window");
        }
        policies=Enumerable.Range(0,width).Select(i=>i==0 ? recorder : new Recorder()).ToArray();
        simulationTid=GetCurrentThreadId();
        recorded=asyncWork=0;
        workers=new WorkerSample[(samples.Length+warmup+12)*width];
        hook(typeof(AgentRuntime).Assembly.GetType("AdvancedAIFramework.Scheduling.Work",true),
            "Run",nameof(WorkerBegin),nameof(WorkerEnd));
        hook(typeof(Recorder),nameof(Recorder.DecideBatchAsync),nameof(BatchWork),null);
        log($"SCHED policies={width} limit={options.MaxConcurrency} processors={Environment.ProcessorCount} iterations={workSize} prefetch={options.InferencePrefetch} paired={paired} matrix={matrix}");
    }

    // Test-only crossover on the simulation thread. Alternate configurations
    // only between drained decision waves. Never change live permits.
    private static void PairDispatch(object __instance,out long __state)
    {
        if (count%60==0)
        {
            if (AgentRuntime.Metrics.Running!=0) throw new Exception("Undrained crossover");
            if (matrix>0)
            {
                // Six balanced sequences, with reversed order on replication.
                int block=((count/60)%36+36)%36;
                if (matrix==2) block=35-block;
                int i=(order[block%6]+block/6)%6;
                pairMode=10+i;
                queueOptions.SetValue(__instance,modes[i]);
            }
            else
            {
                pairMode=((count/60)&3) is 1 or 2 ? 2 : 1;
                queueOptions.SetValue(__instance,pairMode==1 ? full : limited);
            }
        }
        __state=Stopwatch.GetTimestamp();
    }

    private static void WorkerBegin(out long __state)
    {
        __state=Stopwatch.GetTimestamp();
        members=iterations=0;
    }

    // Repeating 60-step light/heavy/heavy/light blocks. The extra arithmetic
    // uses no world data and never changes decisions or recorder throughput.
    private static void BatchWork(ImmutableArray<ObservationFrame> __0)
    {
        var cost=activeStress;
        decisionStep=__0[0].Step-cost.anchor-cost.warmup;
        members=__0.Length;
        if (matrix>0) priority=(int)Thread.CurrentThread.Priority;
        if (!paired && (((decisionStep-1)/60)&3) is not (1 or 2)) return;
        iterations=workSize;
        float value=1f+(float)(decisionStep&63);
        for (int i=0;i<iterations;i++) value=MathF.Sqrt(value+1.01f);
        output=value;
    }

    private static void WorkerEnd(long __state,Task __result)
    {
        long end=Stopwatch.GetTimestamp();
        int tid=GetCurrentThreadId();
        if (tid==simulationTid) return;
        if (matrix>0 && Thread.CurrentThread.Priority!=ThreadPriority.Normal)
            Interlocked.Increment(ref asyncWork);
        if (!__result.IsCompleted || members==0 || iterations>0 && !float.IsFinite(output))
        {
            Interlocked.Increment(ref asyncWork);
            return;
        }
        int index=Interlocked.Increment(ref recorded)-1;
        workers[index]=new(decisionStep,__state,end,tid,members,iterations,pairMode,priority);
    }

    private void SaveWorkers()
    {
        if (workers==null) return;
        if (recorded==0 || asyncWork!=0)
            throw new Exception($"Incomplete synchronous worker trace jobs={recorded} async={asyncWork}");
        using var f=new StreamWriter(Path.Combine("..",$"workers-{tag}.csv"));
        f.WriteLine("step,start,end,tid,members,iterations,mode,priority");
        foreach (var w in workers.AsSpan(0,recorded))
            f.WriteLine($"{w.Step},{w.Start},{w.End},{w.Tid},{w.Members},{w.Iterations},{w.Mode},{w.Priority}");
        log($"WORKERS jobs={recorded} async={asyncWork}");
        workers=null;
    }
}
#endif
