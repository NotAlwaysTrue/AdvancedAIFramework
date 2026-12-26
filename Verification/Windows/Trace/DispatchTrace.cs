using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;

// Optional real-time aggregation. Never save raw ETLs, command lines, driver
// addresses, or the identities of processes that did not switch with the target.
// All sources share QPC. Session-relative milliseconds have different origins.
#pragma warning disable CS0618
internal sealed class DispatchTrace
{
    private readonly Dictionary<int,int> owner=new();
    private readonly Dictionary<int,string> names=new();
    private readonly HashSet<int> compilers=new();
    private readonly HashSet<int> hosts=new();
    private readonly HashSet<int> otherGames=new();
    private readonly HashSet<int> python=new();
    private readonly List<(long Start,long End,int Cpu)> pythonCpu=new();
    private readonly List<(long Start,long End,int Cpu)> gameNoise=new();
    private readonly List<(long Start,long End,int Cpu,bool Host)> buildCpu=new();
    private static readonly HashSet<string> buildTools=new(StringComparer.OrdinalIgnoreCase)
    {
        "csc","vbc","VBCSCompiler","MSBuild","cl","clang","clang++","clang-cl",
        "link","lld-link","ninja","cmake","rustc","cargo","javac","gcc","g++","cc1","cc1plus"
    };

    private void Remember(int id,string name,bool buildHost=false)
    {
        names[id]=name;
        if (name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)) name=name[..^4];
        hosts.Remove(id);
        if (id!=pid && (name.StartsWith("python",StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("pypy",StringComparison.OrdinalIgnoreCase) || name.Equals("py",StringComparison.OrdinalIgnoreCase)))
            python.Add(id);
        else python.Remove(id);
        if (id!=pid && (name.Equals("Barotrauma",StringComparison.OrdinalIgnoreCase) ||
            name.Equals("DedicatedServer",StringComparison.OrdinalIgnoreCase))) otherGames.Add(id);
        else otherGames.Remove(id);
        bool managed=name.Equals("dotnet",StringComparison.OrdinalIgnoreCase);
        if (managed && !buildHost && id!=pid && id!=Environment.ProcessId) hosts.Add(id);
        if (id!=pid && id!=Environment.ProcessId && (buildTools.Contains(name) || managed && buildHost)) compilers.Add(id);
        else compilers.Remove(id);
    }
    private readonly List<(long Time,int Cpu,int Out,int OutPid,string From,int OldPri,int In,int InPid,string To,int NewPri)> peers=new(65536);
    private readonly List<(long Begin,long End,int Cpu,int Tid,int Priority)> game=new(65536);
    private readonly Dictionary<int,(long Start,int Tid)> active=new();
    private long bad, invalid;
    private readonly int pid, tid;
    // Compact interval stream. 0 = scheduled non-idle, 1 = DPC, 2 = ISR.
    // Intervals can nest. The analyzer takes unions before computing occupancy.
    [StructLayout(LayoutKind.Sequential,Pack=1)]
    private readonly record struct Interval(long End, int Duration, ushort Cpu, ushort Kind);
    private readonly List<Interval[]> chunks=[];
    private const int Size=65536;
    private int pos=Size;

    public DispatchTrace(KernelTraceEventParser kernel,int processId,int threadId)
    {
        pid=processId;
        tid=threadId;
        // Cover pre-existing threads even when a kernel rundown is incomplete.
        foreach (var process in Process.GetProcesses())
        using (process)
        {
            try
            {
                Remember(process.Id,process.ProcessName);
                foreach (ProcessThread t in process.Threads) owner[t.Id]=process.Id;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        names[0]="Idle";
        names[4]="System";
        names[pid]="Target";
        names[Environment.ProcessId]="SimTrace";
        owner[tid]=pid;
        kernel.ProcessStartGroup+=e=>
        {
            if (e.ProcessID>0)
            {
                string exe=Path.GetFileName(e.ImageFileName ?? "");
                // Classify CLI verbs in memory. Do not retain command lines.
                bool building=exe.StartsWith("dotnet",StringComparison.OrdinalIgnoreCase) &&
                    System.Text.RegularExpressions.Regex.IsMatch(e.CommandLine ?? "",
                        @"(?i)\s(build|msbuild|publish|restore|pack|test|run|watch|clean|build-server)\b|\b(csc|vbc|msbuild|VBCSCompiler)\.dll\b");
                Remember(e.ProcessID,exe,building);
            }
        };
        kernel.ThreadStartGroup+=e=> { if (e.ProcessID>=0) owner[e.ThreadID]=e.ProcessID; };
        // ThreadStop may precede the final switch-out. Keep the owner until
        // a subsequent ThreadStartGroup reports reuse of the thread ID.
        kernel.ThreadCSwitch+=Switch;
        kernel.PerfInfoISR+=e=>Interrupt(e.TimeStampQPC,e.ElapsedTimeMSec,e.ProcessorNumber,2);
        kernel.PerfInfoDPC+=e=>Interrupt(e.TimeStampQPC,e.ElapsedTimeMSec,e.ProcessorNumber,1);
        kernel.PerfInfoTimerDPC+=e=>Interrupt(e.TimeStampQPC,e.ElapsedTimeMSec,e.ProcessorNumber,1);
        kernel.PerfInfoThreadedDPC+=e=>Interrupt(e.TimeStampQPC,e.ElapsedTimeMSec,e.ProcessorNumber,1);
    }

    private void Add(long end,long ticks,int cpu,ushort kind)
    {
        if (ticks==0) return;
        if (ticks<0 || ticks>int.MaxValue || (uint)cpu>ushort.MaxValue) { invalid++; return; }
        if (pos==Size)
        {
            chunks.Add(new Interval[Size]);
            pos=0;
        }
        chunks[^1][pos++]=new(end,(int)ticks,(ushort)cpu,kind);
    }

    private void Interrupt(long end,double ms,int cpu,ushort kind) =>
        Add(end,(long)Math.Round(ms*(Stopwatch.Frequency/1000d)),cpu,kind);

    private int Pid(int thread) => thread==0 ? 0 : owner.GetValueOrDefault(thread,-1);
    private void Switch(CSwitchTraceData e)
    {
        int cpu=e.ProcessorNumber, old=e.OldThreadID, next=e.NewThreadID;
        long end=e.TimeStampQPC;
        int from=Pid(old);
        if (active.TryGetValue(cpu,out var prev))
        {
            if (prev.Tid!=old) bad++;
            else if (old!=0)
            {
                Add(end,end-prev.Start,cpu,0);
                if (compilers.Contains(from)) buildCpu.Add((prev.Start,end,cpu,false));
                else if (hosts.Contains(from)) buildCpu.Add((prev.Start,end,cpu,true));
                if (python.Contains(from)) pythonCpu.Add((prev.Start,end,cpu));
                if (otherGames.Contains(from)) gameNoise.Add((prev.Start,end,cpu));
                if (from==pid) game.Add((prev.Start,end,cpu,old,e.OldThreadPriority));
            }
        }
        active[cpu]=(end,next);
        if (old!=tid && next!=tid) return;
        int to=Pid(next);
        if (from<0) from=e.OldProcessID;
        if (to<0) to=e.NewProcessID;
        peers.Add((end,cpu,old,from,names.GetValueOrDefault(from,""),e.OldThreadPriority,
            next,to,names.GetValueOrDefault(to,""),e.NewThreadPriority));
    }

    public bool Save(string prefix)
    {
        static string Escape(string s) => "\"" + s.Replace("\"","\"\"") + "\"";
        using (var f=new StreamWriter(prefix+"-peers.csv"))
        {
            f.WriteLine("qpc,cpu,out_tid,out_pid,out_name,out_priority,in_tid,in_pid,in_name,in_priority");
            foreach (var e in peers)
                f.WriteLine($"{e.Time},{e.Cpu},{e.Out},{e.OutPid},{Escape(e.From)},{e.OldPri},{e.In},{e.InPid},{Escape(e.To)},{e.NewPri}");
        }
        using (var f=new StreamWriter(prefix+"-gamecpu.csv"))
        {
            f.WriteLine("start,end,cpu,tid,priority");
            foreach(var e in game)
                f.WriteLine($"{e.Begin},{e.End},{e.Cpu},{e.Tid},{e.Priority}");
        }
        // Store only time ranges for known build tools, including execution
        // that never directly displaced the main thread.
        using (var f=new StreamWriter(prefix+"-buildcpu.csv"))
        {
            f.WriteLine("start,end,cpu,host");
            foreach (var e in buildCpu) f.WriteLine($"{e.Start},{e.End},{e.Cpu},{(e.Host ? 1 : 0)}");
        }
        // Other clients or servers can contend on any processor. Keep no identifiers.
        using (var f=new StreamWriter(prefix+"-othergame.csv"))
        {
            f.WriteLine("start,end,cpu");
            foreach (var e in gameNoise) f.WriteLine($"{e.Start},{e.End},{e.Cpu}");
        }
        using (var f=new StreamWriter(prefix+"-python.csv"))
        {
            f.WriteLine("start,end,cpu");
            foreach (var e in pythonCpu) f.WriteLine($"{e.Start},{e.End},{e.Cpu}");
        }
        using(var stream=File.Create(prefix+"-activity.bin"))
        {
            for (int i=0;i<chunks.Count;i++)
                stream.Write(MemoryMarshal.AsBytes(chunks[i].AsSpan(0,i==chunks.Count-1 ? pos : Size)));
        }
        long unknown=peers.Count(p=>p.InPid<0 || p.OutPid<0);
        Console.WriteLine($"SCHED python_slices={pythonCpu.Count} other_game_slices={gameNoise.Count} build_slices={buildCpu.Count(e=>!e.Host)} host_slices={buildCpu.Count(e=>e.Host)} peers={peers.Count} unknown={unknown} gamecpu={game.Count} cpu={active.Count} discontinuities={bad} invalid={invalid}");
        return game.Count!=0 && peers.Count!=0 && invalid==0;
    }
}
#pragma warning restore CS0618
