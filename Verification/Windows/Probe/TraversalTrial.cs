using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using PolicyProbe;

internal static class TraversalTrial
{
    public static IEnumerator<int> Run(AICharacter[] crew,Vector2 origin,Action<string> log,bool network=false)
    {
        var service = NavigationServices.Current ?? throw new Exception("No provider");
        if (service.Provider!="PFO") throw new Exception("PFO required");
        var asm=AppDomain.CurrentDomain.GetAssemblies().Single(a=>a.GetName().Name==(network?"PathFindingOverhaulServer":"PathFindingOverhaulClient"));
        var version=asm.GetType("PathFindingOverhaul.NavMeshQuery",true)!.GetField("ApiVersion")!.GetRawConstantValue();
        log($"PFO runtime={asm.GetName().Version} api={version}");
        var sub=Submarine.MainSub;
        var doors=Item.ItemList.Where(i=>i.Submarine==sub && i.GetComponent<Door>()!=null);
        Door Find(Vector2 p)=>doors.MinBy(i=>Vector2.DistanceSquared(i.WorldPosition-origin,p)).GetComponent<Door>();
        var door=Find(new(512,104));
        var hatch=Find(new(0,-24));
        log($"PFO round={service.RoundId} door={door.Item.ID}@{door.Item.WorldPosition-origin} hatch={hatch.Item.ID}@{hatch.Item.WorldPosition-origin}");
        foreach (var c in Character.CharacterList.Where(c=>c!=crew[0] && (!network || c.IsOnPlayerTeam)))
        {
            if (c is AICharacter ai && ai.AIController!=null && !c.IsPlayer) ai.AIController.Enabled=false;
            c.TeleportTo(origin+new Vector2(-370,110));
            // Disabling a spare bot's AI does not clear its last movement command.
            c.AnimController.TargetMovement=Vector2.Zero;
            c.AnimController.Collider.ResetDynamics();
        }
        CharacterAgent.Trace = line=> { if (line.StartsWith("route")||line.StartsWith("query")) log(line); };
        int failed=0;
        foreach (var test in new[]{"sensor","unresponsive","platform","pet"})
        {
            bool unresponsive=test=="unresponsive";
            bool pet=test=="pet", drop=test=="platform", sensor=test=="sensor" || unresponsive;
            if(unresponsive)
            {
                var detector=Item.ItemList.Where(i=>i.Submarine==sub && i.GetComponent<MotionSensor>()!=null)
                    .MinBy(i=>Vector2.DistanceSquared(i.WorldPosition,door.Item.WorldPosition)).GetComponent<MotionSensor>();
                detector.Target=MotionSensor.TargetType.Pet;
                // The client's wiring simulation needs the same editable sensor property.
                if(network)
                    GameMain.NetworkMember.CreateEntityEvent(detector.Item,new Item.ChangePropertyEventData(
                        detector.SerializableProperties[nameof(MotionSensor.Target).ToIdentifier()],detector));
            }
            Vector2 start = origin+(pet ? new Vector2(170,54) : drop ? new(-1560,-225) : new(138,110));
            Vector2 goal = origin+(pet ? new Vector2(-190,-189) : drop ? new(-1440,-466) : new(820,110));
            if (pet)
            {
                crew[0].AIController.Enabled=false;
                crew[0].TeleportTo(origin+new Vector2(-800,110));
            }
            var a=pet ? (AICharacter)Character.Create("mudraptor_pet",start,"pfo3-pet",createNetworkEvent:network) : crew[0];
            a.KeepEnabledRegardlessOfDistanceFromPlayers=true;
            a.Enabled=true;
            a.TeleportTo(start);
            var anim=a.AnimController;
            anim.TargetMovement=Vector2.Zero;
            anim.Collider.ResetDynamics();
            a.AIController.Enabled=false;
            for(int i=0;i<65;i++)
            {
                if(pet) hatch.TrySetState(false,false,sendNetworkMessage:network);
                yield return 0;
            }
            var agent=new CharacterAgent(a){EnablePetShaftDescent=pet};
            agent.SetGoal(goal);
            Vector2 Pos()=>a.WorldPosition-origin;
            string Support()=> $"{anim.OnGround}/{(anim.floorFixture?.Body.UserData as Structure)?.ID}/{anim.IgnorePlatforms}";
            log($"BEGIN {test} id={a.ID} start={Pos()} goal={goal-origin} hull={a.CurrentHull?.ID} floor={Support()} profile={agent.Profile} open={door.IsOpen} hatch={hatch.IsOpen}");
            var input=new NavigationRequest(agent.Profile,a.WorldPosition,goal){AllowDoorWait=sensor,KeepRoute=true};
            async Task CheckDenied(string name,NavigationRequest request)
            {
                var check=await service.FindPathAsync(request with {KeepRoute=false},default);
                using var held=check.Route;
                if(check.Status is not (NavigationStatus.Unreachable or NavigationStatus.Denied))
                    throw new Exception($"{name} returned {check.Status}");
            }
            if(pet)
            {
                var shut=CheckDenied("closed hatch",input);
                while(!shut.IsCompleted) yield return 0;
                shut.GetAwaiter().GetResult();
                if(!hatch.IsFullyClosed) throw new Exception("Expected closed hatch");
                log("CONTROL closed hatch denied");
                for(int j=0;j<45;j++) { hatch.TrySetState(true,false,sendNetworkMessage:network); yield return 0; }
                if(!hatch.IsFullyOpen) throw new Exception("Expected open hatch");
                var disabled=CheckDenied("shaft disabled",input with {Profile=agent.Profile with {CanDescendShaft=false}});
                var upward=CheckDenied("ascent",input with {Start=goal,End=input.Start});
                while(!disabled.IsCompleted || !upward.IsCompleted) yield return 0;
                disabled.GetAwaiter().GetResult();
                upward.GetAwaiter().GetResult();
                log("CONTROL disabled shaft and ascent denied");
            }
            if(drop || sensor)
            {
                var denied=CheckDenied(test,drop ? input with {Profile=agent.Profile with {MaxSafeDrop=100,MaxSafePlatformDrop=100}} :
                    input with {AllowDoorWait=false});
                while(!denied.IsCompleted) yield return 0;
                denied.GetAwaiter().GetResult();
                log($"CONTROL {test} strict query denied");
            }
            var task=service.FindPathAsync(input,default);
            while(!task.IsCompleted) yield return 0;
            var result=task.GetAwaiter().GetResult();
            using var route=result.Route;
            log($"PATH {test} {result.Status} {string.Join(" ",result.Nodes.Select(n=>$"{n.Action}@{n.Position-origin}:{n.Interaction?.Method}/{n.DropPlatformId}"))}");
            log($"PASSAGES {test} {string.Join(" ",result.Passages.Select(p=>$"{p.Id}@{p.Node}"))}");
            bool planned=sensor ? result.RequiresDoorWait && result.Nodes[^1].Interaction?.PassageId==door.Item.ID :
                drop ? result.Nodes.Any(n=>n.DropPlatformId is ushort id && !n.ForcedDrop && (anim.floorFixture?.Body.UserData as Structure)?.ID==id) :
                result.Nodes.Any(n=>n.Action==RouteAction.Drop) && agent.Profile.CanDescendShaft &&
                result.Passages.Any(p=>p.Id==hatch.Item.ID) && !a.CanClimb;
            var goalHull=Hull.FindHull(goal);
            bool entered=false,airborne=false,arrived=false;
            float minAngle=float.MaxValue;
            bool blocked=false, closed=!door.IsOpen, opened=false, released=false, climbed=false;
            float health=a.Vitality;
            a.AIController.Enabled=true;
            if (!CharacterPolicies.TryBind("Traversal",a,agent,new ControlScenario("traversal",new(goal.X,goal.Y),0),
                new(){ActionLifetime=TimeSpan.FromSeconds(2)},out var handle,out var error))
                throw new Exception(error.ToString());
            using(handle)
            {
                int stable=0, waiting=0;
                bool timedOut=false;
                for(int i=0;i<650;i++)
                {
                    if(pet) hatch.TrySetState(true,false,sendNetworkMessage:network);
                    yield return 0;
                    var p=agent.Progress;
                    if(i%30==0) log($"STEP {test} {i} pos={Pos()} h={a.CurrentHull?.ID} rot={anim.Collider.Rotation:F1} floor={Support()} open={door.IsOpen} gap={door.LinkedGap.Open:F2} state={p.State}/{p.QueryStatus}/{p.Node} {p.Reason} {agent.Feedback}");
                    if(network && pet && Math.Abs(Pos().Y)<140 && Math.Abs(Pos().X)<65)
                        log(FormattableString.Invariant($"SHAFT id={a.ID} x={Pos().X:F2} y={Pos().Y:F2} angle={anim.Collider.Rotation:F2} drop={anim.IgnorePlatforms}"));
                    if(pet && Math.Abs(Pos().Y)<65 && Math.Abs(Pos().X)<50)
                        minAngle=Math.Min(minAngle,Math.Abs(anim.Collider.Rotation));
                    entered |= a.CurrentHull==goalHull;
                    airborne |= !anim.OnGround;
                    arrived |= p.Arrived;
                    if(p.Reason=="Waiting for door") waiting++;
                    timedOut |= p.Reason=="Door wait timeout";
                    blocked |= p.State==NavigationState.Blocked;
                    opened |= door.IsFullyOpen && door.LinkedGap.Open>.95f;
                    released |= anim.IgnorePlatforms;
                    climbed |= a.IsClimbing;
                    if(a.CurrentHull==goalHull && Vector2.Distance(a.WorldPosition,goal)<24 && anim.OnGround && !anim.IgnorePlatforms) stable++;
                    else stable=0;
                    if(stable>=18 && arrived || unresponsive && blocked) break;
                }
                bool pass=planned && entered && arrived && stable>=18 && a.Vitality>=health-.01f &&
                    (sensor ? closed && opened && !blocked : drop ? released && airborne : !climbed && airborne && minAngle<1.4f);
                if(unresponsive)
                    pass=planned && closed && !opened && !entered && !arrived && blocked && timedOut && waiting>=290;
                log($"RESULT {test} pass={pass} planned={planned} waiting={waiting} timeout={timedOut} pos={Pos()} stable={stable} arrived={arrived} airborne={airborne} minPetAngle={(pet?minAngle:0):F2} blocked={blocked} opened={opened} released={released} climbed={climbed} damage={health-a.Vitality}");
                if(!pass) failed++;
                // Give the actual remote clients time to sample the settled position before reusing the bot.
                if(network)
                {
                    for(int j=0;j<90;j++) yield return 0;
                    log(FormattableString.Invariant($"SETTLED {test} id={a.ID} x={Pos().X:F2} y={Pos().Y:F2} hull={a.CurrentHull?.ID} hp={a.Vitality:F2}"));
                }
            }
            for(int i=0;i<8;i++) yield return 0;
        }
        CharacterAgent.Trace=null;
        if(failed!=0)throw new Exception($"Failed {failed} traversal scenarios");
    }
}
