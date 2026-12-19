using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

// Windows only. Commands always go through the public binding and policy path.
internal sealed class TerrainTrial : IPolicy<ControlSnapshot, ControlIntent>
{
    private static Submarine prepared;
    public static void PrepareVessel()
    {
        if (Submarine.MainSub == null || prepared is {Removed:false}) return;
        prepared=new Submarine(Submarine.MainSub.Info);
        prepared.SetPosition(Submarine.MainSub.WorldPosition+new Vector2(1800,0));
    }

    private readonly record struct Course(string Name, Vector2 Start, Vector2 Goal);
    private readonly Course[] routes = [
        new("door", new(-1000,110),new(1000,110)),
        new("ladder", new(-2416,622),new(-2416,1134)),
        new("beam", new(1280,110),new(1992,110)),
        new("descent", new(1800,366),new(1280,110)),
        new("water", new(-700,-240),new(-1890,-300)),
        new("queue", new(-700,110),new(-100,110)),
        new("moving",new(-276,110),new(234,110))
    ];
    private readonly Action<string> log;
    private readonly AICharacter[] crew;
    private readonly AICharacter actor;
    private readonly Submarine sub;
    private readonly Hull anchor;
    private readonly Submarine other;
    private readonly Vector2 dockGoal;
    private Vector2 Origin => anchor.WorldPosition - new Vector2(0,128);
    private Vector2 Goal => other == null ? Origin + routes[index].Goal : other.WorldPosition + dockGoal;
    private int index,tick,stable,completed,queued;
    private Vector2 begin;
    private CharacterAgent agent;
    private IAgentHandle binding;
    private bool unsafeInput;
    private readonly HashSet<string> evidence = new();
    private readonly HashSet<long> writes = new();

    public TerrainTrial(string mode, AICharacter[] crew, Vector2 origin, Action<string> log)
    {
        this.log=log;
        this.crew=crew;
        actor=crew[0];
        anchor=Hull.HullList.First(h=>h.Submarine==Submarine.MainSub && h.RoomName.StartsWith("B "));
        sub=anchor.Submarine;
        foreach (var bot in crew.Skip(1)) bot.AIController.Enabled=false;
        if (mode=="dock")
        {
            other=prepared ?? throw new Exception("No pre-baked docking vessel");
            var a=Item.ItemList.First(i=>i.Submarine==sub && i.GetComponent<DockingPort>()!=null &&
                i.WorldPosition.X>origin.X).GetComponent<DockingPort>();
            var b=Item.ItemList.Where(i=>i.Submarine==other && i.GetComponent<DockingPort>()!=null)
                .MinBy(i=>i.WorldPosition.X).GetComponent<DockingPort>();
            other.SetPosition(other.WorldPosition+a.Item.WorldPosition-b.Item.WorldPosition+new Vector2(a.DockedDistance*a.Item.Scale,0));
            a.Dock(b);
            a.Lock(false,false);
            var room=Hull.HullList.First(h=>h.Submarine==other && h.RoomName.StartsWith("B "));
            dockGoal=room.WorldPosition-other.WorldPosition-new Vector2(0,18);
            routes=[new("dock",new(-276,110),default)];
            log($"DOCK src={sub.ID} dest={other.ID} linked={sub.IsConnectedTo(other)}");
        }
        Start();
    }

    private void Start()
    {
        var route=routes[index];
        stable=tick=queued=0;
        unsafeInput=false;
        evidence.Clear();
        writes.Clear();
        begin=Origin;
        for(int i=0;i<crew.Length;i++)
        {
            var bot=crew[i];
            bot.ClearInputs();
            if (bot.IsClimbing) bot.StopClimbing();
            bot.CharacterHealth.RemoveAllAfflictions();
            bot.SetStun(0,true);
            bot.AnimController.Collider.ResetDynamics();
            bot.AnimController.TargetMovement=Vector2.Zero;
            var start=i==0 ? route.Start : i==1 && route.Name=="queue" ? new Vector2(-512,110) : new Vector2(-300+i*40,110);
            bot.TeleportTo(Origin+start);
        }
        log($"TERRAIN case={route.Name} provider={NavigationServices.Current?.Provider} actor={actor.ID} start={route.Start} goal={Goal-Origin}");
        actor.AIController.Enabled=false;
    }

    private void Record(string line)
    {
        if (!line.Contains("writer=AAF "))
        {
            if (line.StartsWith("route ") || line.StartsWith("query ")) log(line);
            return;
        }
        var state=agent.Progress.State;
        evidence.Add(state.ToString());
        if (!writes.Add(agent.LastExecutionStep)) unsafeInput=true;
        if (line.Contains("crouch=True")) evidence.Add("Crouch");
        foreach (string kind in new[]{"Drop","Swim","Climb"})
            if (line.Contains("motion="+kind)) evidence.Add(kind);
        if (state==NavigationState.Queued) queued++;
        bool busy=state is NavigationState.Queued or NavigationState.Climbing or NavigationState.Leaving
            or NavigationState.Operating or NavigationState.Clearing || line.Contains("crouch=True") ||
            line.Contains("motion=Drop") || line.Contains("motion=Swim") || line.Contains("motion=Climb");
        if (busy && (line.Contains("shoot=True") || line.Contains("aim=True") || !line.Contains("result=Deferred"))) unsafeInput=true;
        log($"PATH tick={tick} pos={actor.WorldPosition-Origin} {line}");
    }

    public bool Tick()
    {
        tick++;
        var route=routes[index];
        if (tick<60) return false;
        if (tick==60)
        {
            actor.AIController.Enabled=true;
            agent=new(actor){EnableVanillaCombat=true,CoordinatePassages=route.Name=="queue"};
            agent.SetGoal(Goal);
            if(!AgentRuntime.TryBind("Terrain",actor,agent,this,new(),out binding,out var err))
                throw new Exception("Terrain bind "+err);
            CharacterAgent.Trace=Record;
            if (route.Name=="moving")
            {
                Submarine.LockX=false;
                sub.PhysicsBody.BodyType=FarseerPhysics.BodyType.Dynamic;
            }
        }
        if (route.Name=="moving") sub.Velocity=new Vector2(1,0);
        if (route.Name=="queue" && tick==156) crew[1].TeleportTo(Origin+new Vector2(-850,110));
        var progress=agent.Progress;
        float error=Vector2.Distance(actor.WorldPosition,Goal);
        bool arrived=progress.Arrived && progress.State==NavigationState.Holding && error<=12.01f &&
            actor.Submarine==(other??sub);
        stable=arrived?stable+1:0;
        if(stable<60 && tick<1260 && progress.State!=NavigationState.Failed) return false;
        float shift=(Origin-begin).Length();
        bool crossing=other==null || (sub.IsConnectedTo(other) && evidence.Contains("Operating") && !evidence.Contains("Swim"));
        bool ok=crossing && stable>=60 && !unsafeInput && writes.Count>0 && (route.Name!="moving" || shift>100);
        if(ok) completed++;
        log($"RESULT case={route.Name} ok={ok} state={progress.State} arrived={arrived} tick={tick} stable={stable} error={error} shift={shift} queued={queued} writes={writes.Count} unsafe={unsafeInput} states={string.Join(",",evidence)} reason={progress.Reason} position={actor.WorldPosition-Origin}");
        CharacterAgent.Trace=null;
        binding.Dispose();
        if(++index<routes.Length){Start();return false;}
        log($"DONE terrain completed={completed}/{routes.Length}");
        return true;
    }

    public ValueTask<ControlIntent> DecideAsync(ControlSnapshot input, CancellationToken token)
    {
        var m=input.Movement;
        return ValueTask.FromResult(new ControlIntent(new(m.Version,Motion.Navigate,default)
            {Goal=new(m.Goal,m.Version)},input.Epoch,Source:CombatSource.Vanilla));
    }
}
