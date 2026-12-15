using AdvancedAIFramework.API;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework;

public partial class Plugin : IBarotraumaPlugin
{
    private IDebugConsole console = null!;
    private ISimpleHookService hooks = null!;
    private static readonly string[] Commands = ["aaf_list", "aaf_status", "aaf_stats", "aaf_info", "aaf_pause", "aaf_resume"];
    private GameSession? current;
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
        hooks.RegisterHook<PluginRoundStartedDelegate>(Start);
        hooks.RegisterHook<PluginGameModeUpdateDelegate>(Update);
        hooks.RegisterHook<PluginRoundEndedDelegate>(End);
        foreach (string name in Commands)
        {
            console.RegisterCommand(name, name + (name is "aaf_info" or "aaf_pause" or "aaf_resume" ? " <id>" : ""),
                CommandFlags.DoNotRelayToServer, args => Command(name, args)
#if SERVER
                , onCommandExecutedByClient: (_, _, _) => { }
#endif
                );
        }
        console.NewMessage("[AdvancedAIFramework] Loaded", Color.Lime);
    }

    public void OnContentLoaded()
    {
        if (loaded) { AgentRuntime.Registry.End(AgentStopReason.ContentReloaded); current = null; }
        loaded = true;
        if (GameMain.GameSession is { IsRunning: true } session) Start(session);
    }

    private void Start(GameSession session)
    {
        current = session;
        AgentRuntime.Registry.Begin();
    }

    private void Update(GameMode mode, float dt)
    {
        if (mode.Paused) return;
        if (current == null && GameMain.GameSession is { IsRunning: true } session) Start(session);
        AgentRuntime.Registry.Tick(dt);
    }

    private void End(GameSession session)
    {
        if (current != session) return;
        current = null;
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
                console.NewMessage($"Active={AgentRuntime.IsRunning} {AgentRuntime.Metrics} {AgentRuntime.Options}");
                break;
            case "aaf_stats":
                console.NewMessage(AgentRuntime.Metrics.ToString());
                foreach (var group in AgentRuntime.ListGroups()) console.NewMessage($"Group #{group.Id} {group.Metrics}");
                foreach (var a in AgentRuntime.List()) console.NewMessage($"#{a.Id} {a.Metrics}");
                break;
            default:
                if (!long.TryParse(args.FirstOrDefault(), out long id))
                { console.AddWarning("Expected an agent or group ID."); return; }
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
        hooks.DeregisterHook<PluginRoundStartedDelegate>(Start);
        hooks.DeregisterHook<PluginGameModeUpdateDelegate>(Update);
        hooks.DeregisterHook<PluginRoundEndedDelegate>(End);
        foreach (string name in Commands) console.DeregisterCommand(name);
        AgentRuntime.Registry.End(AgentStopReason.Unloaded);
        AgentRuntime.Registry.Log = null;
        console.NewMessage("[AdvancedAIFramework] Unloaded", Color.Red);
    }
}
