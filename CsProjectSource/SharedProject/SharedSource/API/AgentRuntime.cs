using AdvancedAIFramework.Runtime;

namespace AdvancedAIFramework.API;

/// <summary>Call on the simulation thread only. A binding lasts at most one game round.</summary>
public static class AgentRuntime
{
    internal static readonly AgentRegistry Registry = new();
    public static bool IsRunning => Registry.Active && Registry.Authority();
    public static RuntimeMetrics Metrics => Registry.Metrics;
    public static RuntimeOptions Options => Registry.Queue.Options;
    public static void Configure(RuntimeOptions options) => Registry.Configure(options);
    public static IReadOnlyList<IAgentHandle> List() => Registry.List();
    public static IAgentHandle? Find(long id) => Registry.Find(id);
    public static int UnbindOwner(string ownerId) => Registry.UnbindOwner(ownerId);

    public static bool TryBind<TObservation,TAction>(string ownerId, object target,
        IAgent<TObservation,TAction> agent, IPolicy<TObservation,TAction> policy,
        AgentOptions options, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IAgentHandle? handle, IObservationEnricher<TObservation>? enricher = null)
        => TryBind(ownerId, target, agent, policy, options, out handle, out _, enricher);

    public static bool TryBind<TObservation,TAction>(string ownerId, object target,
        IAgent<TObservation,TAction> agent, IPolicy<TObservation,TAction> policy,
        AgentOptions options, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IAgentHandle? handle, out BindError error,
        IObservationEnricher<TObservation>? enricher = null)
        => Registry.Bind(ownerId, target, agent, policy, options, out handle, out error, enricher);
}
