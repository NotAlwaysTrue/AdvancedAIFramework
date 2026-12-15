using AdvancedAIFramework.API;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AAFExample;

public sealed class Plugin : IBarotraumaPlugin
{
    private readonly Harmony harmony = new("AdvancedAIFramework.Example");
    private IDebugConsole console = null!;
    internal const string Owner = "AAFExample";
    internal static Action<string>? Warn;

    public void Init()
    {
        console = PluginServiceProvider.GetService<IDebugConsole>();
        Warn = message => console.AddWarning(message);
        harmony.PatchAll(typeof(Plugin).Assembly);
        console.RegisterCommand("aaf_walk", "aaf_walk <bot id> <signed distance>", CommandFlags.DoNotRelayToServer,
            args =>
            {
                if (!AgentRuntime.IsRunning || args.Length != 2 || !ushort.TryParse(args[0], out var id)
                    || !int.TryParse(args[1], out var distance) || Entity.FindEntityByID(id) is not AICharacter bot)
                { console.AddWarning("Expected a local bot ID and distance."); return; }
                var actor = new CharacterAgent(bot);
                actor.SetGoal(bot.WorldPosition + new Vector2(distance, 0));
                if (AgentRuntime.TryBind(Owner, bot, actor, new WalkPolicy(), new(), out var handle, out var error))
                    console.NewMessage($"Binding #{handle!.Id}. Use aaf_release {handle.Id} to hand back control.");
                else console.AddWarning(error.ToString());
            }
#if SERVER
            , onCommandExecutedByClient: (_,_,_)=>{}
#endif
        );
        console.RegisterCommand("aaf_release", "aaf_release <binding id>", CommandFlags.DoNotRelayToServer,
            args =>
            {
                if (AgentRuntime.IsRunning && long.TryParse(args.FirstOrDefault(), out long id)
                    && AgentRuntime.Find(id) is { Context.OwnerId: Owner } h) h.Dispose();
            }
#if SERVER
            , onCommandExecutedByClient: (_,_,_)=>{}
#endif
        );
    }
    public void OnContentLoaded() => AgentRuntime.UnbindOwner(Owner);
    public void Dispose()
    {
        AgentRuntime.UnbindOwner(Owner);
        console.DeregisterCommand("aaf_walk");
        console.DeregisterCommand("aaf_release");
        harmony.UnpatchSelf();
        Warn = null;
    }
}

public sealed class WalkPolicy : IPolicy<Snapshot, Intent>
{
    public ValueTask<Intent> DecideAsync(Snapshot value, CancellationToken token)
    {
        var delta = value.Goal - value.Position;
        return ValueTask.FromResult(new Intent(value.Version,
            Math.Abs(delta.X) < 12 ? Motion.Stop : Motion.Walk, new(Math.Sign(delta.X), 0)));
    }
}