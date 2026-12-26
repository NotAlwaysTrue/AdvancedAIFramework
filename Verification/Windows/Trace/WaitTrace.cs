using System.Diagnostics;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;

// Target-only diagnostics. Use module-relative offsets for the runtime. Do
// not persist absolute addresses, unrelated process stacks or command lines.
#pragma warning disable CS0618
internal sealed class WaitTrace
{
    private readonly List<(long Time,int Thread,string Op,int Reason)> events=new();
    private readonly Dictionary<long,string> stacks=new();
    private readonly HashSet<long> delays=new();
    private long seen,matchedTime,matchedThread;
    private readonly Dictionary<long,long> resumes=new();
    private long pending;
    private readonly HashSet<long> returnTimes=new();

    public WaitTrace(Process target,int tid,KernelTraceEventParser kernel,TraceEventSource clr)
    {
        int pid=target.Id;
        var modules=new List<(ulong Start,ulong End,string Name)>();
        foreach (ProcessModule m in target.Modules)
        {
            string name=m.ModuleName.ToLowerInvariant();
            if (name is "coreclr.dll" or "ntdll.dll" or "kernelbase.dll" or "clrjit.dll" or "system.private.corelib.dll" or "kernel32.dll")
                modules.Add(((ulong)m.BaseAddress,(ulong)m.BaseAddress+(uint)m.ModuleMemorySize,name));
        }
        var priv=new ClrPrivateTraceEventParser(clr);
        priv.GCBGCAllocWaitStart+=e=> { if(e.ProcessID==pid) events.Add((e.TimeStampQPC,e.ThreadID,"wait",e.Reason)); };
        priv.GCBGCAllocWaitStop+=e=> { if(e.ProcessID==pid) events.Add((e.TimeStampQPC,e.ThreadID,"resume",e.Reason)); };
        priv.GCBGCStart+=e=> { if(e.ProcessID==pid) events.Add((e.TimeStampQPC,e.ThreadID,"bgc",0)); };
        priv.GCBGCSweepStop+=e=> { if(e.ProcessID==pid) events.Add((e.TimeStampQPC,e.ThreadID,"swept",0)); };
        kernel.ThreadCSwitch+=e=>
        {
            if(e.OldThreadID==tid && (int)e.OldThreadState==5 && (int)e.OldThreadWaitReason==4)
            {
                pending=e.TimeStampQPC;
                delays.Add(pending);
            }
            if (e.NewThreadID==tid && pending!=0)
            {
                resumes[pending]=e.TimeStampQPC;
                returnTimes.Add(e.TimeStampQPC);
                pending=0;
            }
        };
        // CSwitch stack events can describe the incoming thread. Join by
        // the original switch QPC, including the return from DelayExecution.
        kernel.StackWalkStack+=e=>
        {
            seen++;
            if (e.ThreadID!=tid) return;
            matchedThread++;
            if (!(returnTimes.Contains(e.EventTimeStampQPC) || delays.Contains(e.EventTimeStampQPC))) return;
            matchedTime++;
            var frames=new List<string>();
            for(int i=0;i<e.FrameCount;i++)
            {
                ulong ip=e.InstructionPointer(i);
                var m=modules.Find(m=>ip>=m.Start && ip<m.End);
                if (m.Name!=null) frames.Add($"{m.Name}+{ip-m.Start:x}");
                else if(ip<0x800000000000UL) frames.Add("other");
            }
            if (frames.Count>0) stacks[e.EventTimeStampQPC]=string.Join("|",frames);
        };
    }

    public void Save(string prefix)
    {
        using var log=new StreamWriter(prefix+"-bgc.csv");
        log.WriteLine("qpc,tid,op,reason");
        foreach(var e in events) log.WriteLine($"{e.Time},{e.Thread},{e.Op},{e.Reason}");
        using var details=new StreamWriter(prefix+"-delays.csv");
        details.WriteLine("qpc,frames,resume,return_frames");
        foreach(var q in delays.Order())
        {
            var b=resumes.GetValueOrDefault(q);
            details.WriteLine($"{q},{stacks.GetValueOrDefault(q,"")},{b},{stacks.GetValueOrDefault(b,"")}");
        }
        Console.WriteLine($"WAITS seen={seen} atTime={matchedTime} atThread={matchedThread} bgcEvents={events.Count} delays={delays.Count} stacks={stacks.Count}");
    }
}
#pragma warning restore CS0618
