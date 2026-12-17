using AdvancedAIFramework.Navigation;
using System.Reflection;

namespace AdvancedAIFramework.Compat.Pfo;

internal sealed class PfoModule(Assembly assembly) : IDisposable
{
    private Action<string> log = null!;
    private QueryService? service;

    public void Start(Action<string> log)
    {
        this.log = log;
        Connect();
    }

    public void Update()
    {
        // Round hooks can run before PFO advances its round counter.
        if (service?.Active != true) Connect();
    }

    private void Connect()
    {
        Dispose();
        var queries = new LiveQueries(assembly);
        service = new QueryService(queries, log);
        service.Register();
        log($"[AAF.Compat.PFO] round={service.RoundId} " +
            $"exclusion={queries.CanExclude} destruction={queries.CanDestroy} " +
            $"pfo={assembly.ManifestModule.ModuleVersionId} " +
            $"aaf={typeof(NavigationServices).Assembly.ManifestModule.ModuleVersionId}");
    }

    public void Dispose()
    {
        var active = service;
        service = null;
        active?.Dispose();
    }
}
