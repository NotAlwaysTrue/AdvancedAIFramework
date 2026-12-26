using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;
using HarmonyLib;

namespace AdvancedAIFramework;

public partial class Plugin : IBarotraumaPlugin
{
    private readonly Harmony harmony = new("AdvancedAIFramework.CharacterControl");
    private IDebugConsole console = null!;
    private ISimpleHookService hooks = null!;
    private static readonly string[] Commands = ["aaf_list", "aaf_status", "aaf_stats", "aaf_info", "aaf_pause", "aaf_resume", "aaf_combat", "aaf_jit"];
    private GameSession? current;
    private VanillaNavigationService? vanilla;
    private VanillaPathFinder? pathFinder;
    private bool loaded;
    private partial void InitProjectSpecific();

    private static bool Authority()
    {
#if CLIENT
        return GameMain.NetworkMember == null;
#else
        return true;
#endif
    }

    public void Init()
    {
        console = PluginServiceProvider.GetService<IDebugConsole>();
        hooks = PluginServiceProvider.GetService<ISimpleHookService>();
        InitProjectSpecific();
        AgentRuntime.Registry.Authority = Authority;
        AgentRuntime.Registry.ValidTarget = obj => obj is not Entity { Removed: true };
        AgentRuntime.Registry.Log = message => console.AddWarning(message);
        try
        {
            harmony.PatchAll(typeof(Plugin).Assembly);
            CharacterAgent.ControlAvailable = true;
        }
        catch (Exception error)
        {
            CharacterAgent.ControlAvailable = false;
            harmony.UnpatchSelf();
            console.AddWarning($"AAF character control unavailable: {error.Message}");
        }
        if (CharacterAgent.ControlAvailable) NativePower.Install(harmony,message => console.AddWarning(message));
        hooks.RegisterHook<PluginRoundStartedDelegate>(Start);
        hooks.RegisterHook<PluginGameModeUpdateDelegate>(Update);
        hooks.RegisterHook<PluginRoundEndedDelegate>(End);
        foreach (string name in Commands)
        {
            console.RegisterCommand(name, name + (name switch
                {
                    "aaf_combat" => " <binding id> [on|off]",
                    "aaf_jit" => " [status|on|off]",
                    "aaf_info" or "aaf_pause" or "aaf_resume" => " <id>",
                    _ => ""
                }),
                CommandFlags.DoNotRelayToServer, args => Command(name, args)
#if SERVER
                , onCommandExecutedByClient: (_, _, _) => { }
#endif
                );
        }
        AgentRuntime.Warmup.Start(SaveUtil.DefaultSaveFolder,Environment.GetEnvironmentVariable(Runtime.JitWarmup.Variable),
            message=>console.AddWarning(message));
        console.NewMessage("[AdvancedAIFramework] Loaded", Color.Lime);
    }

    public void OnContentLoaded()
    {
        if (loaded) { StopNavigation(); AgentRuntime.Registry.End(AgentStopReason.ContentReloaded); current = null; }
        loaded = true;
        if (GameMain.GameSession is { IsRunning: true } session) Start(session);
    }

    private void Start(GameSession session)
    {
        if (current == session) return;
        StopNavigation();
        current = session;
        AgentRuntime.Registry.Begin();
        if (!AgentRuntime.IsRunning) return;
        CharacterAgent.CaptureCharts();
        bool enabled = PfoEnabled;
        if (enabled && StartCompatibility()) return;
        NavigationServices.SelectionReason = enabled ? "PFO API incompatible or unavailable" : "PFO disabled or missing";
        console.NewMessage($"[AAF] WayPoint: {NavigationServices.SelectionReason}, isolated graph={enabled}");
        vanilla = new(AgentRuntime.Metrics.RoundId);
        pathFinder = new(vanilla.RoundId,enabled,message => console.NewMessage(message));
        RouteInterpreters.Begin(new WayPointInterpreter());
        NavigationServices.SetDefault(vanilla, vanilla.Suspend);
    }

    private void StopNavigation()
    {
        CharacterAgent.PassageReservations.Clear();
        CharacterAgent.ClearCharts();
        StopCompatibility();
        NavigationServices.SetDefault(null, null);
        RouteInterpreters.End();
        vanilla = null;
        pathFinder = null;
    }

    private void Update(GameMode mode, float dt)
    {
        if (mode.Paused) return;
        if (current == null && GameMain.GameSession is { IsRunning: true } session) Start(session);
        if (vanilla != null || pfo != null)
        {
            if (!Authority() || !AgentRuntime.IsRunning) StopNavigation();
            else
            {
                RouteInterpreters.Tick();
                UpdateCompatibility(dt);
                vanilla?.Tick(pathFinder!.Search);
            }
        }
        AgentRuntime.Registry.Tick(dt);
    }

    private void End(GameSession session)
    {
        if (current != session) return;
        current = null;
        StopNavigation();
        AgentRuntime.Registry.End(AgentStopReason.RoundEnded);
    }

    private void Command(string name, string[] args)
    {
        if (!Authority()) { console.AddWarning("Local single-player or server console only."); return; }
        switch (name)
        {
            case "aaf_list":
                foreach (var group in AgentRuntime.ListGroups())
                    console.NewMessage($"Group #{group.Id} {group.Context.OwnerId} {group.State} members={group.Members.Count} plan={group.Context.ActivePlanId}");
                foreach (var a in AgentRuntime.List())
                    console.NewMessage($"#{a.Id} {a.Context.OwnerId} {AgentRuntime.Registry.Target(a.Id)} {a.State}" +
                        (a.Context.GroupId is long groupId ? $" group=#{groupId}" : ""));
                break;
            case "aaf_status":
                console.NewMessage($"Active={AgentRuntime.IsRunning} {AgentRuntime.Metrics} {AgentRuntime.Options} {AgentRuntime.JitWarmupStatus}");
                break;
            case "aaf_jit":
                if (args.Length==1 && Runtime.JitWarmup.Parse(args[0]) is bool enabled)
                    AgentRuntime.Warmup.Configure(enabled,message=>console.AddWarning(message));
                else if (args.Length>1 || args.Length==1 && !args[0].Equals("status",StringComparison.OrdinalIgnoreCase))
                { console.AddWarning("aaf_jit [status|on|off]"); return; }
                console.NewMessage(AgentRuntime.JitWarmupStatus);
                break;
            case "aaf_stats":
                console.NewMessage(AgentRuntime.Metrics.ToString());
                foreach (var group in AgentRuntime.ListGroups()) console.NewMessage($"Group #{group.Id} {group.Metrics}");
                foreach (var a in AgentRuntime.List()) console.NewMessage($"#{a.Id} {a.Metrics}");
                break;
            default:
                if (!long.TryParse(args.FirstOrDefault(), out long id))
                { console.AddWarning("Expected an agent or group ID."); return; }
                if (name == "aaf_combat")
                {
                    if (AgentRuntime.Find(id) is not Runtime.AgentInstance { Agent: CharacterAgent agent })
                    { console.AddWarning("Expected a CharacterAgent binding ID."); return; }
                    if (args.Length > 2 || args.Length == 2 && args[1] is not ("on" or "off"))
                    { console.AddWarning("aaf_combat <binding id> [on|off]"); return; }
                    if (args.Length == 2) agent.SetVanillaCombat(args[1] == "on");
                    console.NewMessage($"#{id} vanilla combat enabled={agent.EnableVanillaCombat} state={agent.CombatState} target={agent.CombatTargetId}");
                    return;
                }
                if (AgentRuntime.FindGroup(id) is { } team)
                {
                    if (name == "aaf_pause") team.Pause();
                    if (name == "aaf_resume") team.Resume();
                    console.NewMessage($"Group #{id} {team.Context.OwnerId} {team.State} {team.Metrics}");
                    break;
                }
                if (AgentRuntime.Find(id) is not { } entry)
                { console.AddWarning("Unknown agent ID."); return; }
                if (name == "aaf_pause") entry.Pause();
                if (name == "aaf_resume") entry.Resume();
                console.NewMessage($"#{id} {entry.Context.OwnerId} {entry.State} {entry.Metrics}");
                break;
        }
    }

    public void Dispose()
    {
        AgentRuntime.Warmup.Enable(false);
        hooks.DeregisterHook<PluginRoundStartedDelegate>(Start);
        hooks.DeregisterHook<PluginGameModeUpdateDelegate>(Update);
        hooks.DeregisterHook<PluginRoundEndedDelegate>(End);
        foreach (string name in Commands) console.DeregisterCommand(name);
        StopNavigation();
        RouteInterpreters.Clear();
        AgentRuntime.Registry.End(AgentStopReason.Unloaded);
        CustomDataSource.Registry.Clear();
        CustomActions.Registry.Clear();
        DeviceReaders.Clear();
        CharacterAgent.ControlAvailable = false;
        harmony.UnpatchSelf();
        Navigation.CharacterAgent.Trace = null;
        AgentRuntime.Registry.Log = null;
        console.NewMessage("[AdvancedAIFramework] Unloaded", Color.Red);
    }
}
