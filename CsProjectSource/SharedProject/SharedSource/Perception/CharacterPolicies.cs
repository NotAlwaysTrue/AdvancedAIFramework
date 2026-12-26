using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Reflection;
using N = System.Numerics;
using X = Microsoft.Xna.Framework;
using P = AdvancedAIFramework.Perception;

namespace AdvancedAIFramework.API;

/// <summary>The host supplies explicit task information, never an inferred live target position.</summary>
public interface ITeamOrders
{
    ImmutableArray<TeamTask> Tasks { get; }
    long Lease(string name);
}

public static class CharacterPolicies
{
    private static readonly ConditionalWeakTable<ICharacterPolicy, P.Single> singles = new();
    private static readonly ConditionalWeakTable<ITeamPolicy, P.Team> teams = new();

    // References of a loaded, non-dynamic assembly are fixed. Avoid repeated file probes on mass bind.
    private sealed record Admission(bool Allowed);
    private static readonly ConditionalWeakTable<Assembly,Admission> admissions = new();

    // Assembly admission protects the supported development path, not arbitrary in-process code.
    public static bool IsIsolated(Type type)
    {
        var contract = typeof(ObservationFrame).Assembly;
        if (type.IsGenericType || type.Assembly == contract || type.Assembly.IsDynamic) return false;
        return admissions.GetValue(type.Assembly, static assembly => new(CheckReferences(assembly))).Allowed;
    }

    private static bool CheckReferences(Assembly assembly)
    {
        var contract = typeof(ObservationFrame).Assembly;
        var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        foreach (var reference in assembly.GetReferencedAssemblies())
        {
            if (reference.Name == contract.GetName().Name) continue;
            if (reference.Name is not string name || Path.GetFileName(name) != name ||
                !File.Exists(Path.Combine(runtime, name + ".dll"))) return false;
            // A self-contained game can place mod and framework DLLs in the same directory.
            if (reference.GetPublicKeyToken() is not { Length: 8 } token ||
                Convert.ToHexString(token) is not ("B03F5F7F11D50A3A" or "7CEC85D7BEA7798E" or
                    "B77A5C561934E089" or "CC7B13FFCD2DDD51" or "31BF3856AD364E35")) return false;
        }
        return true;
    }

    public static bool TryBind(string owner, Barotrauma.AICharacter target, CharacterAgent agent,
        ICharacterPolicy policy, AgentOptions options, [NotNullWhen(true)] out IAgentHandle? handle, out BindError error)
    {
        if (policy == null || !IsIsolated(policy.GetType()))
        {
            handle = null;
            error = BindError.RestrictedPolicyRequired;
            return false;
        }
        var adapter = singles.GetValue(policy, static p => p is IBatchCharacterPolicy batch ? new P.Batch(batch) : new P.Single(p));
        return AgentRuntime.Registry.Bind(owner, target, agent, adapter, options, out handle, out error, null);
    }

    public static bool TryCreateGroup<G>(string owner, IGroupAgent<G,ControlSnapshot,ControlIntent> master,
        ITeamPolicy policy, GroupOptions options, [NotNullWhen(true)] out IAgentGroupHandle<ControlSnapshot,ControlIntent>? handle,
        out BindError error) where G : ITeamOrders
    {
        if (policy == null || !IsIsolated(policy.GetType()))
        {
            handle = null;
            error = BindError.RestrictedPolicyRequired;
            return false;
        }
        var adapter = teams.GetValue(policy, static p => new P.Team(p)).For<G>();
        return AgentRuntime.Registry.CreateGroup(owner,master,adapter,options,out handle,out error,null);
    }
}
