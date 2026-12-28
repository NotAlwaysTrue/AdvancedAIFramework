using System.Numerics;
using AdvancedAIFramework.Compat.Pfo;
using AdvancedAIFramework.Navigation;
using PathFindingOverhaul;
using static PathFindingOverhaul.NavMeshQuery;

System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context,name) =>
{
    var path = Path.Combine(AppContext.BaseDirectory,name.Name+".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};

await Run();

static async Task Run()
{
    int checks = 0;
    void Check(bool ok,string name)
    {
        if (!ok) throw new Exception(name);
        checks++;
    }

    static QuerySnapshot Scene(params QFace[] faces)
    {
        var map = new QMap([new QPart(null)],faces);
        map.Index();
        return new QuerySnapshot(map,[QPose.Identity]);
    }

    static void Publish(QuerySnapshot map)
    {
        BeginFrame();
        EndFrame(map);
    }

    var offline = new NavQueryRequest { RequestId = 47 };
    Check((await QueryAsync(offline)).RequestId == 47,"single without session");
    Check((await QueryBatchAsync([offline,offline with { RequestId=48 }])) is
        [{ RequestId:47 },{ RequestId:48 }],"batch without session");
    Check((await BeginSearchAsync(offline,1)).Result.RequestId == 47,"search without session");

    using var session = OpenSession(new(2));
    using var service = new QueryService(new LiveQueries(typeof(NavMeshQuery).Assembly),Console.WriteLine);
    var crew = new NavigationProfile(new(12,24),new(12,24),default,12,0,true,false,false,true,true,40,"human");
    var plain = new NavigationRequest(crew,new(-80,0),new(80,0)) { Radius=0,KeepRoute=true,RequestId=47 };
    const NavTag walk = NavTag.Walk | NavTag.Floor;

    async Task<NavigationResult> Sliced(NavigationRequest request)
    {
        var step = await service.BeginSearchAsync(request,1,new(),default);
        while (step.Search != null) step = await service.ContinueSearchAsync(step.Search,1,default);
        return step.Result;
    }

    var left = new QFace(1,0,1,10,walk,new(-320,0),new(0,-160),new(0,160));
    var right = new QFace(2,0,1,11,walk,new(320,0),new(0,160),new(0,-160));
    left.Links = [new(1,new(new(0,-60),new(0,60)),default,20)];
    var closed = Scene(left,right);
    closed.Gates[20] = new(20,default,true,120,true,false,new(25,NavOperation.Manual,default,50,true),[]);
    Publish(closed);
    Publish(closed);
    var approach = plain with { AllowDoorWait=true };
    Check((await service.FindPathAsync(plain,default)).Status == NavigationStatus.Unreachable,"strict door");
    var partial = await Sliced(approach);
    using var waiting = partial.Route;
    Check(waiting != null && partial.IsPartial && partial.RequiresDoorWait && partial.DestructionTarget == null &&
        partial.Nodes[^1].Interaction is { PassageId:25, ObjectId:25 } && partial.Point?.X < 0,"wait on near side");
    Check((await service.ValidateRouteAsync(waiting!,0,approach,default)).Valid,"wait validation");
    Check((await service.CostsAsync([approach],default))[0].Status == NavigationStatus.Unreachable,"strict cost");
    Check((await service.EstimateRoutesAsync([approach],new(),default))[0] is
        { Reachability:AdvancedAIFramework.Navigation.Reachability.Unknown, RemainingUnknown:true, WorkPointCost:null },"wait estimate");
    Check((await service.FindPathAsync(approach with { ExcludedPassages=[25] },default)).Status ==
        NavigationStatus.Denied,"excluded door");
    var button = Scene(left,right);
    button.Gates[20] = closed.Gates[20] with { Controls=[new(30,NavOperation.Button,new(-30,0),32,true)] };
    Publish(button);
    var wired = await service.FindPathAsync(approach,default);
    using var wiredHandle = wired.Route;
    Check(!wired.IsPartial && wired.Nodes.Any(n=>n.Interaction?.Method==RouteOperation.Button),"wired door");
    Publish(closed.Apply(new SnapshotDelta { Open = { [20]=true } }));
    Check(!(await service.ValidateRouteAsync(waiting!,0,approach,default)).Valid,"opened invalidates wait");
    var open = await service.RepairRouteAsync(waiting!,0,approach,new(),default);
    using var opened = open.Result.Route;
    Check(open.Result is { IsPartial:false, Status:NavigationStatus.Success } && open.Result.Point==plain.End,"replan after trigger");

    var delayed = plain with { DeniedFrame=CurrentFrame, ExcludedPassages=[25] };
    var mixed = await service.QueryBatchAsync([delayed,plain with { RequestId=48, KeepRoute=false }],new(),default);
    Check(mixed is [{ Status:NavigationStatus.NotReady, RequestId:47 },{ Status:NavigationStatus.Success, RequestId:48 }],"compaction");
    DockingChanged();
    Check(!session.Ready,"invalidated snapshot");
    Check((await service.QueryBatchAsync([plain],new(),default))[0] is
        { Status:NavigationStatus.NotReady,RequestId:47 },"invalidated batch");
    Check((await Sliced(plain)) is { Status:NavigationStatus.NotReady, RequestId:47 },"invalidated search");
    Check((await service.ValidateRouteAsync(opened!,1,approach,default)) is
        { Status:NavigationStatus.NotReady,Valid:false,SafeThrough:0,SnapshotFrame:0 },"invalidated validation");
    Check((await service.RepairRouteAsync(opened!,0,approach,new(),default)).Result is
        { Status:NavigationStatus.NotReady,RequestId:47 },"invalidated repair");
    Check((await service.EstimateRoutesAsync([plain,plain],new(),default)).All(e =>
        e.Status==NavigationStatus.NotReady && e.RemainingUnknown),"invalidated estimates");
    Check((await service.ValidateRouteAsync(opened!,0,approach,new(true))).Status==NavigationStatus.Cancelled,"cancelled validation");

    var start = new Vector2(0,160);
    var end = Vector2.Zero;
    var high = new Vector2(52,160);
    var low = new Vector2(52,0);
    QLink climb = new(2,new(high,high),high);
    QLink drop = new(1,new(start,start),end,Action:NavAction.Drop,PlatformId:91);
    QuerySnapshot Decks(params QLink[] links)
    {
        var top = new QFace(10,0,1,1,NavTag.Platform|NavTag.Walk,new(-180,148),new(180,148),new(0,172));
        var bottom = new QFace(11,0,1,1,walk,new(-180,-12),new(180,-12),new(0,12));
        var ladder = new QFace(12,0,1,1,NavTag.Climb,new(50,-20),new(80,80),new(50,180),ladder:40);
        top.Links = links;
        bottom.Links = [new(2,new(low,low),low)];
        ladder.Links = [new(1,new(low,low),low),new(0,new(high,high),high)];
        var scene = Scene(top,bottom,ladder);
        scene.Ladders[40] = new(40,NavOperation.Ladder,new(52,80),40,true,HalfSize:new(20,100));
        return scene;
    }

    var down = plain with { Start=new(0,160),End=new(0,0) };
    var limited = down with { Profile=crew with { MaxSafeDrop=80 } };
    var forced = limited with { Profile=limited.Profile with { AllowForcedDrops=true } };
    var onlyDrop = Decks(drop);
    using var bytes = new MemoryStream();
    SnapshotWriter.Write(bytes,onlyDrop);
    bytes.Position=0;
    Publish(SnapshotReader.Read(bytes));
    Check(session.Ready,"new snapshot");
    Check((await Sliced(limited)).Status == NavigationStatus.Unreachable,"decline unsafe landing");
    var lastResort = await Sliced(forced);
    using var fall = lastResort.Route;
    Check(fall!=null && lastResort.Nodes.Any(n=>n.ForcedDrop && n.DropPlatformId==91),"forced drop and PFOS metadata");
    Check(!(await service.ValidateRouteAsync(fall!,0,limited,default)).Valid,"drop permission revoked");
    var exhausted = await service.QueryBatchAsync([down],new(MaxExpansions:1),default);
    Check(exhausted is [{ Status:NavigationStatus.BudgetExceeded, Route:null, RequestId:47 }],"shared drop budget");
    var invalidLimit = down with { Profile=crew with { MaxSafeDrop=float.NaN } };
    Check((await Sliced(invalidLimit)).Status==NavigationStatus.InvalidInput,"invalid drop limit");
    var ordinary = await Sliced(down);
    using var ordinaryHandle = ordinary.Route;
    Check(ordinary.Nodes.Any(n=>n.DropPlatformId==91 && !n.ForcedDrop),"only ordinary drop");
    Check((await service.ValidateRouteAsync(ordinaryHandle!,0,down,default)).Valid,"drop support");
    Publish(onlyDrop.Apply(new SnapshotDelta { RemovedItems={ [91]=true } }));
    Check(!(await service.ValidateRouteAsync(ordinaryHandle!,0,down,default)).Valid,"removed platform");
    Check((await Sliced(down)).Status==NavigationStatus.Unreachable,"removed platform search");
    foreach (var map in new[] { Decks(drop,climb),Decks(climb,drop) })
    {
        Publish(map);
        var full = await service.FindPathAsync(down,default);
        using var route = full.Route;
        Check(full.Nodes.Any(n=>n.Action==RouteAction.Climb) && full.Cost==264,"prefer ladder");
        var sliced = await Sliced(down);
        using var slicedRoute = sliced.Route;
        Check(sliced.Nodes.SequenceEqual(full.Nodes),"incremental parity");
        Check((await service.CostsAsync([down],default))[0].Cost == full.Cost,"cost parity");
        Check((await service.EstimateRoutesAsync([down],new(),default))[0].TravelDistance == full.Cost,"estimate parity");
        var repaired = await service.RepairRouteAsync(ordinaryHandle!,0,down,new(),default);
        using var replacement = repaired.Result.Route;
        Check(repaired.Result.Nodes.SequenceEqual(full.Nodes),"repair prefers new ladder");
    }

    // A lower-risk one-way landing outranks a shorter, permitted forced drop.
    var tiers = new SnapshotBuilder();
    tiers.Triangle(30,1,NavTag.Walk|NavTag.Platform,new(-200,148),new(200,148),new(0,172));
    tiers.Triangle(31,1,walk,new(-200,-12),new(200,-12),new(0,12));
    tiers.Triangle(32,1,NavTag.Walk|NavTag.Platform,new(-140,68),new(20,68),new(-60,92));
    tiers.PlatformDrop(0,1,start,end,91);
    tiers.PlatformDrop(0,2,new(-60,160),new(-60,80),92);
    tiers.PlatformDrop(2,1,new(-60,80),new(-60,0),93);
    Publish(tiers.Build());
    var safer = await Sliced(forced);
    using var saferHandle = safer.Route;
    Check(safer.Nodes.Where(n=>n.DropPlatformId.HasValue).Select(n=>n.DropPlatformId).SequenceEqual(
        new ushort?[] {92,93}),"ordinary before forced");
    var noOneWay = forced with { Profile=forced.Profile with { MaxSafePlatformDrop=60 } };
    var direct = await Sliced(noOneWay);
    using var directHandle = direct.Route;
    Check(direct.Nodes.Any(n=>n.ForcedDrop && n.DropPlatformId==91),"one-way limit");
    Publish(Decks(climb));
    var pet = down with { KeepRoute=false,Profile=crew with { Kind=NavigationActorKind.Creature,
        CanInteract=false,CanClimb=false,CanDescendShaft=true } };
    Check((await Sliced(pet)).Status==NavigationStatus.Success,"pet descends");
    Check((await Sliced(pet with { Start=pet.End, End=pet.Start })).Status==NavigationStatus.Unreachable,"no pet ascent");
    Check((await Sliced(pet with { Profile=pet.Profile with { CanDescendShaft=false } })).Status==
        NavigationStatus.Unreachable,"pet opt in");
    var hatch = Decks(climb with { Gate=50 });
    hatch.Gates[50] = new(50,high,false,100,true,false,new(51,NavOperation.Manual,high,50,true),[]);
    Publish(hatch);
    Check((await Sliced(pet)).Status==NavigationStatus.Unreachable,"closed pet hatch");
    Publish(hatch.Apply(new SnapshotDelta { Open={ [50]=true } }));
    Check((await Sliced(pet)).Status==NavigationStatus.Success,"open pet hatch");
    Check((await Sliced(pet with { ExcludedPassages=[51] })).Status==NavigationStatus.Unreachable,"excluded pet hatch");
    Console.WriteLine($"PASS PFO API 3 checks={checks}");
}
