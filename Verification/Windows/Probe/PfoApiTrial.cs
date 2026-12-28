using AdvancedAIFramework.Navigation;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

// Exercise actual published frames in the isolated editor trial without binding a legacy policy.
internal static class PfoApiTrial
{
    internal static IEnumerator<int> Run(AICharacter actor,Vector2 origin,Action<string> log)
    {
        var service = NavigationServices.Current ?? throw new Exception("No navigation service");
        if (service.Provider != "PFO" || !service.Capabilities.HasFlag(NavigationCapabilities.DropPolicy))
            throw new Exception("PFO API 3 required");
        var api = AppDomain.CurrentDomain.GetAssemblies().Single(a=>a.GetName().Name=="PathFindingOverhaulClient")
            .GetType("PathFindingOverhaul.NavMeshQuery",true)!;
        var input = new NavigationRequest(new CharacterAgent(actor).Profile,origin+new Vector2(140,-466),
            origin+new Vector2(-260,110)) { KeepRoute=true,RequestId=73 };
        var incremental = (IIncrementalNavigationService)service;
        var first = incremental.BeginSearchAsync(input,1,new(),default);
        while (!first.IsCompleted) yield return 0;
        var step = first.GetAwaiter().GetResult();
        using var suspended = step.Search;
        if (suspended==null || step.Result.Status!=NavigationStatus.InProgress || step.Result.RequestId!=73)
            throw new Exception($"Expected a suspended search, got {step.Result.Status}");
        var before = service.RoundId;
        log($"SUSPENDED round={before} request={step.Result.RequestId} frame={step.Result.SubmitFrame}");
        AccessTools.Method(api,"Reset").Invoke(null,null);
        var late = incremental.ContinueSearchAsync(suspended,1,default);
        while (!late.IsCompleted) yield return 0;
        if (late.GetAwaiter().GetResult().Result is not { Status:NavigationStatus.RoundEnded, RequestId:73 })
            throw new Exception("Stale search did not retain its request ID");
        while (NavigationServices.Current == null || NavigationServices.Current == service) yield return 0;
        var next = NavigationServices.Current;
        if (next.Provider!="PFO" || next.RoundId==before) throw new Exception("Unexpected fallback or round");
        var pending = next.FindPathAsync(input with { RequestId=74 },default);
        while (!pending.IsCompleted) yield return 0;
        var result = pending.GetAwaiter().GetResult();
        using var route = result.Route;
        if (route==null || result is not { Status:NavigationStatus.Success,RequestId:74,IsPartial:false })
            throw new Exception($"Replacement route failed {result.Status}");
        var check = ((IRouteValidationService)next).ValidateRouteAsync(route,0,input with { RequestId=74 },default);
        while (!check.IsCompleted) yield return 0;
        var validation = check.GetAwaiter().GetResult();
        if (!validation.Valid || validation.Status!=NavigationStatus.Success)
            throw new Exception($"New route invalid {validation.Status} {validation.Reason}");
        log($"PASS API 3 recovered round={next.RoundId} nodes={result.Nodes.Length} frame={validation.SnapshotFrame}");
    }
}
