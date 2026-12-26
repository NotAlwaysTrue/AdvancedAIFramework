#if LOCAL_PROBE
using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Microsoft.Xna.Framework;
using PolicyProbe;

internal sealed class PerceptionExamples
{
    private readonly string order=File.ReadAllText("custom-examples.txt").Trim();
    private readonly Action<string> log;
    private readonly AICharacter actor;
    private readonly Recorder observer=new();
    private readonly float start;
    private Item sonar, suit;
    private IAgentHandle handle;
    private int ticks;
    private bool patrol;

    public PerceptionExamples(AICharacter[] crew,Vector2 origin,Action<string> log)
    {
        this.log=log;
        actor=crew[0];
        actor.TeleportTo(origin+new Vector2(-240,110));
        actor.AnimController.Collider.ResetDynamics();
        start=actor.WorldPosition.X;
        foreach (var item in actor.HeldItems.ToArray()) item.Drop(actor);
        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["handheldsonar".ToIdentifier()],actor.Inventory,
            slot:InvSlotType.RightHand,onSpawned:item=>sonar=item);
        Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["divingsuit".ToIdentifier()],actor.Inventory,
            slot:InvSlotType.OuterClothes,onSpawned:item=>suit=item);
        var controller=new CharacterAgent(actor){AllowedCustomActions=[new("example.sonar","scan",1)]};
        if (!CharacterPolicies.TryBind("examples",actor,controller,observer,new(),out handle,out var error))
            throw new Exception("examples "+error);
    }

    public bool Tick()
    {
        if (++ticks>490 || handle.State!=AgentState.Running || handle.Metrics.Failures!=0)
            throw new Exception($"examples {order} ticks={ticks} patrol={patrol} delta={actor.WorldPosition.X-start} {handle.Metrics.LastError}");
        if (!patrol)
        {
            if (ticks<35 || sonar==null || suit==null) return false;
            if (!actor.HasEquippedItem(suit) || !actor.HeldItems.Contains(sonar))
                throw new Exception("equipment fixture");
            var frame=observer.Frames.Last();
            bool heat=frame.Readings.Any(r=>r.Device=="divingsuit" && r.Field=="demo.heat");
            bool ready=frame.Readings.Any(r=>r.Device=="handheldsonar" && r.Field=="demo.beacon" && r.Value=="ready");
            bool granted=frame.Operations.Contains(new("example.sonar","scan",1));
            if (heat!=(order!="Absent") || ready!=heat || granted!=heat)
                throw new Exception($"provider {order} heat={heat} ready={ready} grant={granted}");
            handle.Dispose();
            suit.Drop(actor);
            DebugConsole.ExecuteCommand("aaf_custom_patrol "+actor.ID);
            handle=AgentRuntime.List().Single(h=>h.Context.OwnerId=="AAF.Patrol");
            log($"PASS examples {order} heat={heat} sonar={ready} grant={granted}");
            patrol=true;
            return false;
        }
        // The normal patrol turns at 120. A simulated sonar fix takes it 100 units farther.
        float delta=actor.WorldPosition.X-start;
        if (order=="Absent" ? delta>-65 : delta<185) return false;
        DebugConsole.ExecuteCommand("aaf_custom_patrol stop");
        if (handle.State!=AgentState.Stopped) throw new Exception("patrol remained bound");
        log($"PASS Patrol {order} delta={delta:F1} applied={handle.Metrics.Applied} release");
        log("DONE perceptionexamples");
        return true;
    }
}
#endif
