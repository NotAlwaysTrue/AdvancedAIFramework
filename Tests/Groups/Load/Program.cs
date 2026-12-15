using System.Diagnostics;
using System.Text.Json;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Runtime;

if (args.Length != 4) throw new ArgumentException("Expected batch|group members maxBatchSize steps");
var mode = args[0];
int count = int.Parse(args[1]), batch = int.Parse(args[2]), steps = int.Parse(args[3]);
if (count <= 0 || batch <= 0 || steps <= 0 || mode is not ("batch" or "group")) throw new ArgumentOutOfRangeException();
Run(60, false);
Run(steps, true);

void Run(int frames, bool report)
{
    var registry = new AgentRegistry { Log = Console.Error.WriteLine };
    registry.Begin();
    registry.Configure(new() { MaxBatchSize = batch, QueueCapacity = 256, MaxConcurrency = 2 });
    var data = new Load(count, frames);
    var policy = new Policy();
    var agents = Enumerable.Range(0, count).Select(i => new Bot(data, i)).ToArray();
#if !BASELINE
    IAgentGroupHandle<Sample, Choice>? group = null;
    if (mode == "group")
    {
        if (!registry.CreateGroup("load", new Master(), policy, new() { MaxMembers = count }, out group,
            out var error, null)) throw new Exception(error.ToString());
        foreach (var agent in agents)
            if (!group.TryBind(agent, agent, out _, out error)) throw new Exception(error.ToString());
    }
    else
#endif
    {
        if (mode != "batch") throw new ArgumentException("The baseline only supports batch mode.");
        foreach (var agent in agents)
            if (!registry.Bind("load", agent, agent, policy, new(), out _, out var error, null))
                throw new Exception(error.ToString());
    }
    var clock = Stopwatch.StartNew();
    for (int step = 0; step < frames; step++)
    {
        // Pace outside the measured region. Keep simulation delta fixed even if a tick ran late.
        double wait = step / 60d - clock.Elapsed.TotalSeconds;
        if (wait > .001) Thread.Sleep(TimeSpan.FromSeconds(wait));
        data.Step = step;
        long start = Stopwatch.GetTimestamp();
        registry.Tick(1f / 60);
        data.TickUs.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
    }
    double wall = clock.Elapsed.TotalSeconds;
    long expired = registry.List().Sum(h => h.Metrics.Expired);
#if !BASELINE
    if (group != null)
    {
        expired = group.Metrics.Expired * count;
        if (group.Metrics.Rejected != 0 || data.Conflicts > 0 || data.Ages.Count != group.Metrics.Committed * count)
            throw new Exception($"Inconsistent group output {group.Metrics}");
    }
#endif
    if (registry.Metrics.Errors > 0 || registry.Queue.Full > 0 || data.Ages.Count == 0)
        throw new Exception(registry.Metrics.ToString());
    if (report) Console.WriteLine(JsonSerializer.Serialize(new
    {
        mode, count, batch, frames, wall, calls = policy.Calls, data.Captured,
        applied = data.Ages.Count, expired, pending = data.Captured - data.Ages.Count - expired,
        data.Claims, data.Conflicts, data.TickUs, data.Ages, data.StepsToApply
    }));
    registry.End(AgentStopReason.Unloaded);
}

readonly record struct Sample(int Id, int Step, int Cost, long Started);
readonly record struct Choice(Sample Input, bool Claimed);

sealed class Load(int count, int frames)
{
    private readonly bool[] claimed = new bool[frames];
    public int Step, Captured, Claims, Conflicts;
    public readonly List<double> Ages = new(count * frames / 6);
    public readonly List<int> StepsToApply = new(count * frames / 6);
    public readonly List<double> TickUs = new(frames);

    public Sample Capture(int id)
    {
        Captured++;
        return new(id, Step, Math.Abs(id - Step / 6 % count), Stopwatch.GetTimestamp());
    }

    public void Apply(Choice choice)
    {
        var input = choice.Input;
        Ages.Add(Stopwatch.GetElapsedTime(input.Started).TotalMilliseconds);
        StepsToApply.Add(Step - input.Step);
        if (!choice.Claimed) return;
        Claims++;
        // Count every extra valid claim to the one shared task from the same simulation step.
        if (claimed[input.Step]) Conflicts++;
        claimed[input.Step] = true;
    }
}

sealed class Bot(Load data, int id) : IAgent<Sample, Choice>, ISimulationAgent
{
    public void OnAttached(AgentContext context) { }
    public bool IsValid => true;
    public Sample Observe() => data.Capture(id);
    public void ApplyAction(Choice choice)
    {
        if (choice.Input.Id != id) throw new InvalidOperationException("Misdelivered action.");
        data.Apply(choice);
    }
    public void OnActionInvalidated() { }
    public void OnSimulationStep(float dt) { }
    public void OnDetached(AgentStopReason reason) { }
}

sealed class Policy : IBatchPolicy<Sample, Choice>
#if !BASELINE
    , IGroupPolicy<int, Sample, Choice>
#endif
{
    public int Calls;
    public ValueTask<Choice> DecideAsync(Sample sample, CancellationToken token) => throw new NotSupportedException();
    public ValueTask<IReadOnlyList<Choice>> DecideBatchAsync(IReadOnlyList<Sample> items, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        var best = items.MinBy(s => (s.Cost, s.Id));
        return ValueTask.FromResult<IReadOnlyList<Choice>>(items.Select(s => new Choice(s, s.Id == best.Id)).ToArray());
    }
#if !BASELINE
    public ValueTask<GroupPlan<Choice>> DecideGroupAsync(GroupSnapshot<int, Sample> input, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        var best = input.Members.MinBy(m => (m.Observation.Cost, m.Observation.Id));
        return ValueTask.FromResult(new GroupPlan<Choice>(input.Frame,
            [.. input.Members.Select(m => new GroupAction<Choice>(m.Key, new(m.Observation, m.Key == best.Key),
                m.Key == best.Key ? "task" : null))]));
    }
#endif
}

#if !BASELINE
sealed class Master : IGroupAgent<int, Sample, Choice>
{
    public void OnAttached(GroupContext context) { }
    public bool IsValid => true;
    public long ResourceVersion => 0;
    public int Observe() => 0;
    public bool ValidatePlan(GroupSnapshot<int, Sample> snapshot, GroupPlan<Choice> plan) => true;
    public void OnPlanCommitted(GroupPlan<Choice> plan) { }
    public void OnPlanInvalidated(long decisionId, GroupInvalidation reason) { }
    public void OnDetached(AgentStopReason reason) { }
}
#endif
