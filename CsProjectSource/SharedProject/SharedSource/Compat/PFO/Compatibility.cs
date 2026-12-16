using AdvancedAIFramework.Compat.Pfo;
using Barotrauma;
using System.Runtime.Loader;

namespace AdvancedAIFramework;

public partial class Plugin
{
    private PfoModule? pfo;

    private bool PfoEnabled => ContentPackageManager.EnabledPackages.Regular.Any(p => p.NameMatches("PathFinding Overhaul"));

    private void StartCompatibility()
    {
        // At round start all enabled plugin assemblies are already loaded. Never load a DLL from disk.
        try
        {
#if CLIENT
            const string target = "Client";
#else
            const string target = "Server";
#endif
            var assembly = AssemblyLoadContext.All.SelectMany(c => c.Assemblies)
                .SingleOrDefault(a => !a.IsDynamic && a.GetName().Name == "PathFindingOverhaul" + target);
            if (assembly == null) throw new InvalidOperationException("PFO enabled but its assembly was not loaded.");
            pfo = new(assembly);
            pfo.Start(message => console.NewMessage(message));
        }
        catch (Exception ex) { StopCompatibility(ex); }
    }

    private void UpdateCompatibility()
    {
        try { pfo?.Update(); }
        catch (Exception ex) { StopCompatibility(ex); }
    }

    private void StopCompatibility(Exception? error = null)
    {
        var active = pfo;
        pfo = null;
        try { active?.Dispose(); }
        catch (Exception ex) { error ??= ex; }
        if (error != null) console.AddWarning($"[AAF.Compat.PFO] Disabled: {error.GetBaseException().Message}");
    }
}
