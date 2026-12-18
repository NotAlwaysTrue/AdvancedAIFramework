using AdvancedAIFramework.Navigation;
using System.Reflection;

namespace AdvancedAIFramework.Compat.Pfo;

internal sealed class PfoModule(Assembly assembly) : IDisposable
{
    private Action<string> log = null!;
    private QueryService? service;
    private float elapsed, next;
    private int attempts;
    private bool bound;

    public void Start(Action<string> logger)
    {
        log = logger;
        NavigationServices.RecoveryFailed = false;
        Update(0);
    }

    public void Update(float dt)
    {
        if (NavigationServices.RecoveryFailed || (bound && service?.Active == true)) return;
        if (!NavigationServices.Recovering)
        {
            NavigationServices.Recovering = true;
            NavigationServices.SelectionReason = bound ? "PFO session invalidated" : "Waiting for first PFO snapshot";
            NavigationServices.SetDefault(null,null);
            bound = false;
            elapsed = next = 0;
            attempts = 0;
        }
        else elapsed += dt;
        if (elapsed + 1e-5f >= NavigationServices.RecoveryTimeoutSeconds)
        {
            service?.Dispose();
            service = null;
            NavigationServices.RecoveryFailed = true;
            NavigationServices.Recovering = false;
            NavigationServices.SelectionReason = "PFO session recovery timed out";
            log($"[AAF] {NavigationServices.SelectionReason} seconds={elapsed:F3} attempts={attempts}");
            return;
        }
        if (elapsed + 1e-5f < next) return;
        next = elapsed + (++attempts switch { 1 => .1f, 2 => .2f, 3 => .4f, _ => .5f });
        try
        {
            if (service?.Active != true)
            {
                service?.Dispose();
                service = new(new LiveQueries(assembly),log);
            }
            if (!service.HasSnapshot) return;
            service.Register();
            bound = true;
            NavigationServices.Recovering = false;
            NavigationServices.SelectionReason = "PFO API 2";
            log($"[AAF] PFO round={service.RoundId} seconds={elapsed:F3} attempts={attempts} capabilities={service.Capabilities}");
        }
        catch (Exception e) { log($"[AAF] PFO attempt {attempts} failed: {e.GetBaseException().Message}"); }
    }

    public void Dispose()
    {
        NavigationServices.Recovering = NavigationServices.RecoveryFailed = false;
        service?.Dispose();
        service = null;
    }
}
