using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

// ETW providers are system-wide. Never write a raw ETL, command lines, raw addresses,
// or unrelated process/thread records. Optional scheduler detail retains only
// direct peers, game threads and anonymous CPU intervals. Stop our own sessions.
if (args.Length is <2 or >7) throw new ArgumentException("Expected trial PID, output prefix and optional allocation, scheduling, wait, display and profile flags");
bool allocations=args.Length>=3 && args[2]=="1";
bool scheduler=args.Length>=4 && args[3]=="1";
bool waits=args.Length>=5 && args[4]=="1";
bool display=args.Length>=6 && args[5]=="1";
bool profile=args.Length>=7 && args[6]=="1";
if (profile && waits) throw new ArgumentException("Do not mix switch and profile stacks");
bool self=args[0]=="self";
using var target=self ? Process.GetCurrentProcess() : Process.GetProcessById(int.Parse(args[0]));
var prefix=Path.GetFullPath(args[1]);
if (!self && (target.ProcessName!="Barotrauma" ||
    !StringComparer.OrdinalIgnoreCase.Equals(target.MainModule?.FileName,Path.Combine(Path.GetDirectoryName(prefix)!,"Game","Barotrauma.exe"))))
    throw new InvalidOperationException("Expected the isolated Barotrauma client");
int pid=target.Id;
int tid=0;
if (self) tid=GetCurrentThreadId();
else
{
    var limit=Stopwatch.StartNew();
    while (!target.HasExited && limit.Elapsed.TotalMinutes<3 && tid==0)
    {
        Thread.Sleep(100);
        if (!File.Exists(prefix+".thread")) continue;
        int.TryParse(File.ReadAllText(prefix+".thread"),out tid);
    }
    if (tid<=0 || target.HasExited || !target.Threads.Cast<ProcessThread>().Any(t=>t.Id==tid))
        throw new InvalidOperationException("No simulation thread in target");
}
var switches=new List<(long Qpc,string Op,int Cpu,int State,int Reason)>(32768);
var gc=new List<(long Qpc,string Op,int Count,int Gen,int Reason,int Type)>(16384);
var origins=new List<(long Qpc,int Tid,string Operation,string Detail)>();
var types=new List<(long Qpc,string Type)>();
var id="AAF-"+Guid.NewGuid().ToString("N");
using var kernel=new TraceEventSession(id+"-dispatch") { BufferSizeMB=waits || profile ? 192 : 64 };
using var runtime=new TraceEventSession(id+"-gc") { BufferSizeMB=16 };
var flags=KernelTraceEventParser.Keywords.ContextSwitch|KernelTraceEventParser.Keywords.Dispatcher;
if (scheduler) flags|=KernelTraceEventParser.Keywords.Thread|KernelTraceEventParser.Keywords.Process|
    KernelTraceEventParser.Keywords.Interrupt|KernelTraceEventParser.Keywords.DeferedProcedureCalls;
if (profile) flags|=KernelTraceEventParser.Keywords.Profile;
kernel.EnableKernelProvider(flags,waits ? KernelTraceEventParser.Keywords.ContextSwitch :
    profile ? KernelTraceEventParser.Keywords.Profile : 0);
if (waits) runtime.EnableProvider(ClrPrivateTraceEventParser.ProviderGuid,TraceEventLevel.Verbose,(ulong)ClrPrivateTraceEventParser.Keywords.GC);
runtime.EnableProvider(ClrTraceEventParser.ProviderGuid,allocations || display || profile ? TraceEventLevel.Verbose : TraceEventLevel.Informational,
    (ulong)(ClrTraceEventParser.Keywords.GC | (display || profile ? ClrTraceEventParser.Keywords.Jit : 0)));
var k=kernel.Source;
var c=runtime.Source;
var waitTrace=waits ? new WaitTrace(target,tid,k.Kernel,c) : null;
var stackTrace=profile ? new ProfileTrace(target,tid,k.Kernel,c) : null;
var dispatch=scheduler ? new DispatchTrace(k.Kernel,pid,tid) : null;
// Match Stopwatch.GetTimestamp across two ETW sessions. Relative timestamps
// would have different origins and lose precision for short intervals.
#pragma warning disable CS0618
k.Kernel.ThreadCSwitch+=e=>
{
    if (e.OldThreadID==tid) switches.Add((e.TimeStampQPC,"out",e.ProcessorNumber,(int)e.OldThreadState,(int)e.OldThreadWaitReason));
    if (e.NewThreadID==tid) switches.Add((e.TimeStampQPC,"in",e.ProcessorNumber,0,0));
};
k.Kernel.DispatcherReadyThread+=e=>
{
    if (e.AwakenedThreadID==tid) switches.Add((e.TimeStampQPC,"ready",e.ProcessorNumber,0,0));
};
if (allocations)
    c.Clr.GCAllocationTick+=e=>
    {
        if (e.ProcessID==pid && e.ThreadID==tid)
            types.Add((e.TimeStampQPC,e.TypeName ?? ""));
    };
if (display)
{
    c.Clr.GCSuspendEEStart+=e=> { if (e.ProcessID==pid) origins.Add((e.TimeStampQPC,e.ThreadID,"suspend",e.Reason.ToString())); };
    c.Clr.GCStart+=e=> { if (e.ProcessID==pid) origins.Add((e.TimeStampQPC,e.ThreadID,"gc",e.Reason.ToString())); };
    c.Clr.GCAllocationTick+=e=> { if (e.ProcessID==pid) origins.Add((e.TimeStampQPC,e.ThreadID,"alloc",e.TypeName ?? "")); };
    c.Clr.MethodJittingStarted+=e=> { if (e.ProcessID==pid && e.ThreadID==tid)
        origins.Add((e.TimeStampQPC,e.ThreadID,"jit",e.MethodNamespace+"."+e.MethodName)); };
    c.Clr.MethodLoadVerbose+=e=> { if (e.ProcessID==pid && e.ThreadID==tid)
        origins.Add((e.TimeStampQPC,e.ThreadID,"load",e.MethodNamespace+"."+e.MethodName)); };
}
c.Clr.GCStart+=e=>{ if (e.ProcessID==pid) gc.Add((e.TimeStampQPC,"start",e.Count,e.Depth,(int)e.Reason,(int)e.Type)); };
c.Clr.GCStop+=e=>{ if (e.ProcessID==pid) gc.Add((e.TimeStampQPC,"end",e.Count,e.Depth,0,0)); };
c.Clr.GCSuspendEEStart+=e=>{ if (e.ProcessID==pid) gc.Add((e.TimeStampQPC,"suspend",e.Count,0,(int)e.Reason,0)); };
c.Clr.GCSuspendEEStop+=e=>{ if (e.ProcessID==pid) gc.Add((e.TimeStampQPC,"suspended",0,0,0,0)); };
c.Clr.GCRestartEEStart+=e=>{ if (e.ProcessID==pid) gc.Add((e.TimeStampQPC,"restart",0,0,0,0)); };
c.Clr.GCRestartEEStop+=e=>{ if (e.ProcessID==pid) gc.Add((e.TimeStampQPC,"resumed",0,0,0,0)); };
#pragma warning restore CS0618
var a=Task.Factory.StartNew(k.Process,TaskCreationOptions.LongRunning);
var b=Task.Factory.StartNew(c.Process,TaskCreationOptions.LongRunning);
if (profile) ProfileTrace.Enumerate(runtime,pid);
long start=Stopwatch.GetTimestamp();
Console.WriteLine($"BEGIN pid={pid} tid={tid} hz={Stopwatch.Frequency} qpc={start}");
if (self)
{
    for (int i=0;i<10;i++)
    {
        if (profile) Thread.SpinWait(300000);
        Thread.Sleep(80);
        GC.Collect(0);
    }
}
else if (!target.WaitForExit(1800000)) throw new TimeoutException();
long end=Stopwatch.GetTimestamp();
kernel.Flush();
runtime.Flush();
Thread.Sleep(250);
int lost=kernel.EventsLost+runtime.EventsLost;
kernel.Stop();
runtime.Stop();
if (!Task.WaitAll([a,b],10000)) throw new TimeoutException("ETW readers");
using (var f=new StreamWriter(prefix+"-switch.csv"))
{
    f.WriteLine("qpc,op,cpu,state,reason");
    foreach (var s in switches) f.WriteLine($"{s.Qpc},{s.Op},{s.Cpu},{s.State},{s.Reason}");
}
using (var f=new StreamWriter(prefix+"-gc.csv"))
{
    f.WriteLine("qpc,op,count,gen,reason,type");
    foreach (var s in gc) f.WriteLine($"{s.Qpc},{s.Op},{s.Count},{s.Gen},{s.Reason},{s.Type}");
}
if (allocations)
{
    using var f=new StreamWriter(prefix+"-types.csv");
    f.WriteLine("qpc,type");
    foreach (var s in types) f.WriteLine($"{s.Qpc},\"{s.Type.Replace("\"","\"\"")}\"");
}
if (display)
{
    using var f=new StreamWriter(prefix+"-origins.csv");
    f.WriteLine("qpc,tid,op,detail");
    foreach (var e in origins) f.WriteLine($"{e.Qpc},{e.Tid},{e.Operation},\"{e.Detail.Replace("\"","\"\"")}\"");
}
waitTrace?.Save(prefix);
stackTrace?.Save(prefix);
bool valid=dispatch?.Save(prefix) ?? true;
Console.WriteLine($"END qpc={end} switches={switches.Count} ready={switches.Count(x=>x.Op=="ready")} gc={gc.Count} lost={lost}");
return !valid || switches.Count==0 || gc.Count==0 || lost!=0 ? 1 : 0;

[DllImport("kernel32.dll")]
static extern int GetCurrentThreadId();
