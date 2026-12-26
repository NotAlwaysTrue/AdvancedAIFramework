using System.Diagnostics;
using System.Reflection;
using Barotrauma;
using HarmonyLib;
#if WITH_AAF
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using FarseerPhysics.Dynamics;
#endif

public sealed partial class Comparison
{
    private readonly record struct Volley(int Step,int Gun,long Start,long Made,long Loaded,long Fired,long End);
    private Volley[] volley;
    private int volleyCount;
    private Phase[] updates;
    private int updateCount;
    private void RecordUpdate(string name,long start,long end)
    {
        if(updates==null || (uint)step>=(uint)data.Length) return;
        if(updateCount>=updates.Length || Environment.CurrentManagedThreadId!=simulationThread)
        {
            failure??=new Exception("Unexpected update thread or capacity");
            return;
        }
        updates[updateCount++]=new(step+1,name,start,end);
    }
    private void SaveVolley(int expected)
    {
        if (volley==null) return;
        if (volleyCount!=expected) throw new Exception("Missing volley intervals");
        using var f=new StreamWriter(Path.Combine("..",tag+"-volley.csv"));
        f.WriteLine("step,gun,start,made,loaded,fired,end");
        foreach(var v in volley)
            f.WriteLine($"{v.Step},{v.Gun},{v.Start},{v.Made},{v.Loaded},{v.Fired},{v.End}");
        using var u=new StreamWriter(Path.Combine("..",tag+"-updates.csv"));
        u.WriteLine("step,kind,start,end");
        foreach(var p in updates.AsSpan(0,updateCount))
            u.WriteLine($"{p.Step},{p.Kind},{p.Start},{p.End}");
    }
#if WITH_AAF
    private Func<ObservationFrame,int> countReadings=static f=>f.Readings.Length;
    private ReviewTrace reviewTrace;

    // Only install inner hooks in an independent diagnostic process. A scope's
    // total includes its children. The self counters below subtract them once.
    private enum Part { Pass, Scan, Filter, Body, Ray, Query, Local, World, Fixture, Hit, Solid, Index, Disabled, Geometry, Count }
    private static Part Classify(string name)=>name switch
    {
        "ScanCharacters"=>Part.Scan, "InSight"=>Part.Filter, "CanSeeCharacter"=>Part.Body,
        "SightClear"=>Part.Ray, "QuerySight"=>Part.Query, "LocalSightClear"=>Part.Local,
        "WorldSightClear"=>Part.World, "BlocksRay"=>Part.Fixture, "SightHit"=>Part.Hit,
        "AllSectionsBlock"=>Part.Solid, "FindSectionIndex"=>Part.Index,
        "SectionBodyDisabled"=>Part.Disabled, "RayCast"=>Part.Geometry, _=>throw new Exception(name)
    };
    private void InstallReviewTrace()
    {
        void Patch(MethodInfo method,string enter,string exit)=>patches.Patch(method,
            prefix:new HarmonyMethod(typeof(Comparison),enter), postfix:new HarmonyMethod(typeof(Comparison),exit));
        foreach (string name in new[]{"ScanCharacters","InSight","CanSeeCharacter","SightClear","QuerySight",
            "LocalSightClear","WorldSightClear","BlocksRay","SightHit","AllSectionsBlock","FindSectionIndex",
            "SectionBodyDisabled","RayCast"})
        {
            Type type=name switch {
                "FindSectionIndex" or "SectionBodyDisabled"=>typeof(Structure),
                "RayCast"=>typeof(Fixture), _=>typeof(CharacterAgent)
            };
            var method=AccessTools.GetDeclaredMethods(type).Single(m=>m.Name==name &&
                (name!="InSight" || m.GetParameters().Length==3) && (name!="RayCast" || m.GetParameters().Length==3));
            Patch(method,nameof(PartStart),nameof(PartEnd));
        }
        Patch(AccessTools.Method(typeof(CharacterAgent),"SampleSight"),nameof(ReviewStart),nameof(ReviewEnd));
    }
    private static void ReviewStart(out long __state)
    {
        __state=Stopwatch.GetTimestamp();
        if(active is {} c) c.reviewTrace.Begin(__state);
    }
    private static void ReviewEnd(long __state,bool __0,bool __1)
    {
        long now=Stopwatch.GetTimestamp();
        if(active is not {} c) return;
        var kind=__0 ? __1 ? "both" : "discover" : "review";
        c.reviewTrace.Finish(c.step+1,kind,now);
        c.sight+=now-__state;
        c.scans++;
        c.RecordPhase(kind,__state,now);
    }
    private static void PartStart(MethodBase __originalMethod,out int __state)
    {
        __state=-1;
        if(active is not {} c || Environment.CurrentManagedThreadId!=c.simulationThread || !c.reviewTrace.Open) return;
        var part=Classify(__originalMethod.Name);
        __state=c.reviewTrace.Enter(part,Stopwatch.GetTimestamp());
        if (c.step<0) c.reviewTrace.Reference(part);
    }
    private static void PartEnd(int __state)
    {
        if(__state>=0) active.reviewTrace.Leave(__state,Stopwatch.GetTimestamp());
    }

    private sealed class ReviewTrace
    {
        private const int K=(int)Part.Count, Keep=96, Limit=4096;
        private readonly record struct Span(Part Part,long Start,long End);
        private readonly record struct Scan(int Step,string Kind,long Start,long End);
        private readonly Span[] current=new Span[Limit];
        private readonly Span[][] tails=new Span[Keep][];
        private readonly (int Index,int Count,long Ticks)[] slow=new (int,int,long)[Keep];
        private readonly Scan[] scans;
        private readonly long[] self;
        private readonly int[] calls;
        private readonly string[] references=new string[K];
        private readonly int[] nested=new int[32];
        private int depth,used,index,min;
        private long last;
        internal bool Open=>depth!=0;
        internal ReviewTrace(int steps)
        {
            scans=new Scan[checked(steps*64)];
            self=new long[checked(scans.Length*K)];
            calls=new int[self.Length];
            for(int i=0;i<Keep;i++) tails[i]=new Span[Limit];
        }
        internal void Reference(Part part)
        {
            // Representative managed caller chains in warm-up only. The actual
            // execution samples in the measurement come from the ETW collector.
            if(references[(int)part]==null) references[(int)part]=string.Join("|",
                new StackTrace(1,false).GetFrames().Select(f=>f.GetMethod()).Where(m=>m!=null)
                    .Select(m=>m.DeclaringType?.Name+"."+m.Name));
        }
        internal void Begin(long start)
        {
            if(Open || index>=scans.Length) throw new InvalidOperationException("Overlapping sight passes");
            current[0]=new(Part.Pass,start,0);
            nested[0]=0;
            depth=used=1;
            last=start;
            calls[index*K]=1;
        }
        private void Tick(long now)
        {
            self[index*K+(int)current[nested[depth-1]].Part]+=now-last;
            last=now;
        }
        internal int Enter(Part part,long now)
        {
            if(used>=Limit || depth>=nested.Length) throw new InvalidOperationException("Review trace capacity");
            Tick(now);
            calls[index*K+(int)part]++;
            nested[depth++]=used;
            current[used]=new(part,now,0);
            return used++;
        }
        internal void Leave(int slot,long now)
        {
            if(depth==0 || nested[depth-1]!=slot) throw new InvalidOperationException("Unbalanced review timing");
            Tick(now);
            current[slot]=current[slot] with { End=now };
            depth--;
        }
        internal void Finish(int step,string kind,long now)
        {
            Leave(0,now);
            if(step<1)
            {
                Array.Clear(calls,0,K);
                Array.Clear(self,0,K);
                return;
            }
            long start=current[0].Start;
            scans[index]=new(step,kind,start,now);
            if (now-start>slow[min].Ticks)
            {
                Array.Copy(current,tails[min],used);
                slow[min]=(index,used,now-start);
                for(int i=0;i<Keep;i++) if(slow[i].Ticks<slow[min].Ticks) min=i;
            }
            index++;
        }
        internal void Save(string tag,int expected)
        {
            if (index!=expected || Open) throw new InvalidOperationException("Incomplete review timings");
            using var f=new StreamWriter(Path.Combine("..",tag+"-review.csv"));
            f.Write("step,kind,start,end");
            for(int j=0;j<K;j++) f.Write($",{(Part)j},{(Part)j}Calls");
            f.WriteLine();
            for(int i=0;i<index;i++)
            {
                var s=scans[i];
                f.Write($"{s.Step},{s.Kind},{s.Start},{s.End}");
                long sum=0;
                for(int j=i*K;j<(i+1)*K;j++)
                {
                    f.Write($",{self[j]},{calls[j]}");
                    sum+=self[j];
                }
                if(sum!=s.End-s.Start) throw new Exception("Missing scope time");
                f.WriteLine();
            }
            using var t=new StreamWriter(Path.Combine("..",tag+"-inner.csv"));
            t.WriteLine("scan,part,start,end");
            for(int i=0;i<Keep;i++)
                for(int j=0;j<slow[i].Count;j++)
                {
                    var x=tails[i][j];
                    t.WriteLine($"{scans[slow[i].Index].Start},{x.Part},{x.Start},{x.End}");
                }
            using var r=new StreamWriter(Path.Combine("..",tag+"-callers.txt"));
            for(int j=1;j<K;j++) r.WriteLine($"{(Part)j} {references[j]}");
            Log($"REVIEW scans={index} detailed={Keep}");
        }
    }
#endif
}
