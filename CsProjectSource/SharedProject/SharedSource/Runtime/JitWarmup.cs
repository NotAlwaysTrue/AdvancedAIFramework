using System.Diagnostics;
using AdvancedAIFramework.Navigation;

namespace AdvancedAIFramework.Runtime;

// An optimization only. Normal execution never tests or waits for completion.
// Only the command and lifecycle code use the gate. The worker holds it for
// small state transitions, never during compilation or file access.
internal sealed class JitWarmup
{
    internal const string Variable="AAF_JIT_WARMUP";
    private readonly object gate=new();
    private readonly Action[] stages;
    private int next;
    private long ticks;
    private bool enabled, running;
    private string? problem;
    private string? file;
    private bool overridden;

    internal JitWarmup() : this(CharacterAgent.PrepareContactLoss,CharacterAgent.PrepareDisplays,
        CharacterAgent.PrepareSight,CharacterAgent.PrepareObservationDelivery) { }

    internal JitWarmup(params Action[] stages) => this.stages=stages;

    internal bool Enabled { get { lock(gate) return enabled; } }
    internal bool Running { get { lock(gate) return running; } }
    internal string Status
    {
        get
        {
            lock (gate)
            {
                string state=!enabled ? running ? "stopping" : "off" : running ? "running" :
                    problem==null ? "ready" : "partial";
                return $"JIT={state} stages={next}/{stages.Length} workerMs={1000.0*ticks/Stopwatch.Frequency:F2}"+
                    (overridden ? " startup=environment" : "")+(problem==null ? "" : $" error={problem}");
            }
        }
    }

    internal static bool? Parse(string? option) => option?.Trim().ToLowerInvariant() switch
    {
        "on" or "1" or "true" => true,
        "off" or "0" or "false" => false,
        _ => null
    };

    internal void Start(string directory,string? environment,Action<string> warn)
    {
        file=Path.Combine(directory,"AdvancedAIFramework","jit-warmup.txt");
        var setting=Parse(environment);
        overridden=setting.HasValue;
        if (!overridden)
        {
            if (!string.IsNullOrWhiteSpace(environment)) warn($"Ignoring invalid {Variable} value.");
            try
            {
                if (File.Exists(file))
                {
                    setting=Parse(File.ReadAllText(file));
                    if (!setting.HasValue) warn("Invalid AAF JIT setting. Using the default.");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { warn($"Could not read AAF JIT setting. {e.Message}"); }
        }
        Enable(setting ?? true);
    }

    internal void Configure(bool value,Action<string> warn)
    {
        Enable(value);
        if (file==null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file,value ? "on" : "off");
            if (overridden) warn($"{Variable} takes precedence over this saved preference on startup.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { warn($"JIT setting changed for this session only. {e.Message}"); }
    }

    internal void Enable(bool value)
    {
        lock (gate)
        {
            enabled=value;
            if (!value || running || next==stages.Length) return;
            running=true;
            _=Task.Run(Run);
        }
    }

    private void Run()
    {
        while (true)
        {
            Action stage;
            lock (gate)
            {
                if (!enabled || next==stages.Length) { running=false; return; }
                stage=stages[next];
            }
            long start=Stopwatch.GetTimestamp();
            string? error=null;
            try { stage(); }
            catch (Exception e)
            {
                // Optional preparation can be unsupported on a given runtime.
                // Leave the original code path intact and report the failed stage.
                error=stage.Method.Name+" ("+e.GetType().Name+")";
            }
            lock (gate)
            {
                ticks+=Stopwatch.GetTimestamp()-start;
                problem??=error;
                next++;
            }
        }
    }
}
