using System.Diagnostics;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
using Microsoft.Diagnostics.Tracing.Session;

// CPU samples are a diagnostic pass only. Resolve target JIT ranges in memory,
// then export method names only. Never persist raw stack addresses or ETLs.
#pragma warning disable CS0618
internal sealed class ProfileTrace
{
    private readonly record struct Method(ulong Start,ulong End,string Name);
    private readonly List<Method> methods=[];
    private readonly List<Method> modules=[];
    private readonly List<(long Time,ulong Ip)> samples=[];
    private readonly Dictionary<long,ulong[]> stacks=[];
    private readonly ClrRundownTraceEventParser rundown;
    internal ProfileTrace(Process target,int tid,KernelTraceEventParser kernel,TraceEventSource runtime)
    {
        int pid=target.Id;
        foreach (ProcessModule m in target.Modules)
            if (m.ModuleName.ToLowerInvariant() is "coreclr.dll" or "clrjit.dll" or "ntdll.dll" or "kernelbase.dll" or
                "system.private.corelib.dll" or "barotrauma.dll" or "farseer.netstandard.dll" or "kernel32.dll")
                modules.Add(new((ulong)m.BaseAddress,(ulong)m.BaseAddress+(uint)m.ModuleMemorySize,m.ModuleName));
        void Register(MethodLoadUnloadVerboseTraceData e)
        {
            if (e.ProcessID!=pid || e.MethodSize<=0) return;
            string name=(e.MethodNamespace+"."+e.MethodName).Replace(',','_').Replace('|','_').Replace('\r',' ').Replace('\n',' ');
            methods.Add(new(e.MethodStartAddress,e.MethodStartAddress+(uint)e.MethodSize,name));
        }
        runtime.Clr.MethodLoadVerbose+=Register;
        rundown=new ClrRundownTraceEventParser(runtime);
        rundown.MethodDCStartVerbose+=Register;
        kernel.PerfInfoSample+=e=>{
            if (e.ThreadID==tid && e.ProcessID==pid) samples.Add((e.TimeStampQPC,e.InstructionPointer));
        };
        kernel.StackWalkStack+=e=>{
            if (e.ThreadID!=tid || e.ProcessID!=pid) return;
            var ips=new List<ulong>();
            for(int i=0;i<e.FrameCount;i++)
            {
                ulong ip=e.InstructionPointer(i);
                if(ip<0x800000000000UL) ips.Add(ip);
            }
            if (ips.Count!=0) stacks[e.EventTimeStampQPC]=ips.ToArray();
        };
    }
    internal static void Enumerate(TraceEventSession session,int pid) =>
        session.EnableProvider(ClrRundownTraceEventParser.ProviderGuid,TraceEventLevel.Verbose,
            (ulong)(ClrRundownTraceEventParser.Keywords.Jit|ClrRundownTraceEventParser.Keywords.StartEnumeration),
            new TraceEventProviderOptions { ProcessIDFilter=new List<int>{pid} });

    internal void Save(string prefix)
    {
        methods.Sort((x,y)=>x.Start.CompareTo(y.Start));
        string Resolve(ulong ip)
        {
            int l=0,h=methods.Count;
            while(l<h)
            {
                int mid=(l+h)/2;
                if (methods[mid].Start<=ip) l=mid+1;
                else h=mid;
            }
            if(l!=0 && ip<methods[l-1].End) return methods[l-1].Name;
            foreach (var m in modules)
                if(ip>=m.Start && ip<m.End) return m.Name;
            return "?";
        }
        using var f=new StreamWriter(prefix+"-profile.csv");
        f.WriteLine("qpc,leaf,stack");
        int matched=0;
        foreach(var (time,ip) in samples)
        {
            string frames="";
            if (stacks.TryGetValue(time,out var stack))
            {
                frames=string.Join('|',stack.Select(Resolve));
                matched++;
            }
            f.WriteLine($"{time},{Resolve(ip)},{frames}");
        }
        Console.WriteLine($"PROFILE samples={samples.Count} matched={matched} stacks={stacks.Count} ranges={methods.Count}");
    }
}
#pragma warning restore CS0618
