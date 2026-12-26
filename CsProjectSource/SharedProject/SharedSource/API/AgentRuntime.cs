using AdvancedAIFramework.Runtime;
using System.Diagnostics.CodeAnalysis;

namespace AdvancedAIFramework.API;

/// <summary>Call on the simulation thread only. A binding lasts at most one game round.</summary>
public static class AgentRuntime
{
    internal static readonly AgentRegistry Registry = new();
    internal static readonly JitWarmup Warmup = new();
    /// <summary>Local preparation progress. Normal gameplay never waits for this worker.</summary>
    public static string JitWarmupStatus => Warmup.Status;
    public static bool IsRunning => Registry.Active && Registry.Authority();
    public static RuntimeMetrics Metrics => Registry.Metrics;
    public static RuntimeOptions Options => Registry.Queue.Options;
    public static void Configure(RuntimeOptions options) => Registry.Configure(options);
    public static IReadOnlyList<IAgentHandle> List() => Registry.List();
    public static IAgentHandle? Find(long id) => Registry.Find(id);
    public static int UnbindOwner(string ownerId) => Registry.UnbindOwner(ownerId);
    public static IReadOnlyList<IAgentGroupHandle> ListGroups() => Registry.ListGroups();
    public static IAgentGroupHandle? FindGroup(long id) => Registry.FindGroup(id);

    public static bool TryCreateGroup<TGlobal, TObservation, TAction>(string ownerId,
        IGroupAgent<TGlobal, TObservation, TAction> master, IGroupPolicy<TGlobal, TObservation, TAction> policy,
        GroupOptions options, [NotNullWhen(true)] out IAgentGroupHandle<TObservation, TAction>? handle,
        out BindError error, IGroupObservationEnricher<TGlobal, TObservation>? enricher = null)
        => Registry.CreateGroup(ownerId, master, policy, options, out handle, out error, enricher);

    public static IAgentGroupHandle<TObservation, TAction> CreateGroup<TGlobal, TObservation, TAction>(
        string ownerId, IGroupAgent<TGlobal, TObservation, TAction> master,
        IGroupPolicy<TGlobal, TObservation, TAction> policy, GroupOptions options,
        IGroupObservationEnricher<TGlobal, TObservation>? enricher = null)
        => TryCreateGroup(ownerId, master, policy, options, out var handle, out var error, enricher)
            ? handle : throw new InvalidOperationException($"Cannot create group ({error}).");

    public static bool TryBind<TObservation,TAction>(string ownerId, object target,
        IAgent<TObservation,TAction> agent, IPolicy<TObservation,TAction> policy,
        AgentOptions options, [NotNullWhen(true)] out IAgentHandle? handle, IObservationEnricher<TObservation>? enricher = null)
        => TryBind(ownerId, target, agent, policy, options, out handle, out _, enricher);

    public static bool TryBind<TObservation,TAction>(string ownerId, object target,
        IAgent<TObservation,TAction> agent, IPolicy<TObservation,TAction> policy,
        AgentOptions options, [NotNullWhen(true)] out IAgentHandle? handle, out BindError error,
        IObservationEnricher<TObservation>? enricher = null)
        => Registry.Bind(ownerId, target, agent, policy, options, out handle, out error, enricher);
}
