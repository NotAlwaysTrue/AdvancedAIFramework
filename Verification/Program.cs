using System.Collections.Immutable;
using Microsoft.Xna.Framework;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using AdvancedAIFramework.Runtime;
using WeaponRank = AdvancedAIFramework.Navigation.CharacterAgent.WeaponRank;

static partial class Program
{
    private static int checks;
    static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        checks++;
    }

    sealed class Lease : IDisposable
    {
        public int Count;
        public void Dispose() => Interlocked.Increment(ref Count);
    }

    sealed class TestProvider(NavigationCapabilities flags) : INavigationService, IIncrementalNavigationService, IRouteRepairService
    {
        public string Provider => flags.ToString();
        public NavigationCapabilities Capabilities => flags;
        public long RoundId => 1;
        public long Frame => 1;
        public Task<NavigationCost[]> CostsAsync(IReadOnlyList<NavigationRequest> requests,CancellationToken token)
            => throw new InvalidOperationException("Do not submit unsupported work");
        public int Ordinary, Started, Resumed;
        public TaskCompletionSource<NavigationResult>? Delayed;
        public readonly Lease Search = new();
        public async Task<NavigationRepair> RepairRouteAsync(IDisposable route,int cursor,NavigationRequest request,
            NavigationBudget budget,CancellationToken token)
        {
            if(cursor!=3)throw new Exception("repair cursor lost");
            return new("Reconnected",await Delayed!.Task,50);
        }
        private NavigationResult Success() => new(NavigationStatus.Success,1,1,1) { Nodes=[new(default,1,0,RouteAction.Walk)] };
        public Task<NavigationResult> FindPathAsync(NavigationRequest request,CancellationToken token)
        {
            Ordinary++;
            return Delayed?.Task ?? Task.FromResult(Success());
        }
        public Task<NavigationSearch> BeginSearchAsync(NavigationRequest request,int slice,NavigationBudget budget,CancellationToken token)
        {
            Started++;
            return Task.FromResult(new NavigationSearch(new(NavigationStatus.InProgress,1,1,1),Search));
        }
        public Task<NavigationSearch> ContinueSearchAsync(IDisposable handle,int slice,CancellationToken token)
        {
            if (handle != Search) throw new InvalidOperationException("Changed search");
            Resumed++;
            Search.Dispose();
            return Task.FromResult(new NavigationSearch(Success(),null));
        }
    }

    static void Services()
    {
        var basic = new TestProvider(NavigationCapabilities.None);
        var enhanced = new TestProvider(NavigationCapabilities.Destruction | NavigationCapabilities.Exclusions | NavigationCapabilities.Incremental);
        var request = new NavigationRequest(default,default,default);
        Check(NavigationServices.Supports(basic,request),"ordinary provider");
        request = request with { ExcludedPassages = [411,414] };
        Check(!NavigationServices.Supports(basic,request),"provider exclusions");
        request = request with { AllowedDestruction = NavigationDestruction.Door };
        Check(NavigationServices.Supports(enhanced,request),"provider opt-in");
        bool suspended = false;
        NavigationServices.SetDefault(basic,value => suspended = value);
        long version = NavigationServices.Version;
        var key = new RouteKey(1,1,1,1,1,"work",1,1,1);
        using (var route = new RouteQuery(basic,key,request,2))
            Check(route.Read(basic,key)?.Status == NavigationStatus.Unsupported && basic.Ordinary == 0,"restrictions preserved");
        using (var route = new RouteQuery(basic,key,default,2))
            Check(!route.Incremental && route.Read(basic,key)?.Status == NavigationStatus.Success &&
                basic.Ordinary == 1 && basic.Started == 0,"basic path");
        basic.Delayed = new();
        var delayed = new RouteQuery(basic,key,default);
        var late = new Lease();
        delayed.Dispose();
        basic.Delayed.SetResult(new(NavigationStatus.Success,1,1,1) { Route=late });
        Check(SpinWait.SpinUntil(() => late.Count == 1,1000) &&
            delayed.Read(basic,key)?.Status == NavigationStatus.Cancelled,"late handle released");
        Console.WriteLine("PASS basic FindPathAsync, restrictions, late result disposal");
        using (NavigationServices.Register(enhanced))
        {
            Check(suspended && NavigationServices.Current == enhanced &&
                NavigationServices.Version > version,"preferred provider");
            using var route = new RouteQuery(enhanced,key,request,2);
            Check(route.Incremental && route.Read(enhanced,key) == null &&
                route.Read(enhanced,key)?.Status == NavigationStatus.Success &&
                enhanced.Started == 1 && enhanced.Resumed == 1 && enhanced.Ordinary == 0 &&
                enhanced.Search.Count == 1,"one incremental search");
            Console.WriteLine("PASS enhanced BeginSearchAsync, ContinueSearchAsync");
            try { NavigationServices.Register(basic); throw new Exception("Duplicate registration"); }
            catch (InvalidOperationException) { checks++; }
        }
        Check(!suspended && NavigationServices.Current == basic &&
            NavigationServices.Version >= version+2,"old results invalidated");
        NavigationServices.SetDefault(null,null);
    }

    static void History()
    {
        var history = new EventHistory<ActionReceipt>(16);
        var scope = new EventScope(1, 2, 3);
        history.Reset(scope);
        EventCursor cursor = default;
        for (int step = 1; step <= 64; step++)
        {
            history.Add(new(scope, 4, 5, (step+1)/2, 6, step, ActionKind.Task,
                step%2 == 0 ? ActionStage.Completed : ActionStage.Requested, null));
            if (step%8 != 0) continue;
            var page = history.Read(cursor);
            Check(page.Events.Length == 8 && page.Events.Count(e => e.Value.Result == ActionStage.Completed) == 4 &&
                page.Events.All(e => e.Sequence == e.Value.Frame) && page.MissingFrom == null, "2 Hz delivery");
            cursor = page.Next;
            Check(history.Read(cursor).Events.Length == 0, "independent cursor");
        }
        var gap = history.Read(new(scope, 1));
        Check(gap is { MissingFrom:2, MissingThrough:48, Earliest:49 }, "overrun");
        history.Reset(scope with { Episode = 4 });
        history.Add(default);
        Check(history.Read(cursor) is { ScopeChanged:true, Events.Length:0 }, "episode isolation");
        Check(history.Read().Events.Length == 1, "no old events");
        var combat = new EventHistory<CombatFeedback>(4);
        for (int i=0; i<8; i++) combat.Add(new(i,VanillaCombatState.Active,7,null,null,null,true,true));
        Check(combat.Read() is { Earliest:5, MissingThrough:4 } && combat.Read().Events.All(e =>
            e.Value.Fired == null && e.Value.Damage == null), "attempts do not imply hits");
    }

    static void Faults()
    {
        var wait = new RouteWait();
        for(int i=0;i<64;i++) wait.Advance(1f/16);
        Check(!wait.TimedOut(true) && wait.TimedOut(false) && RouteWait.RetryAt(0)*16==12,"G incremental >2s and F retry");
        var provider=new TestProvider(NavigationCapabilities.None);
        var key=new RouteKey(1,2,3,4,5,null,6,7,8);
        foreach(var next in new[]{key with {Generation=6},key with {Binding=3},key with {Episode=4},
            key with {Round=2},key with {Reservation=8},key with {Request=9},key with {GoalVersion=7}})
        {
            using var pending=new RouteQuery(provider,key,default);
            Check(pending.Read(provider,next)?.Status==NavigationStatus.Cancelled,"G stale identity");
        }
        foreach(bool repair in new[]{false,true})
        foreach(string change in new[]{"progress","reassign","revoke","round"})
        {
            provider.Delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var returned=new Lease();
            using var original=new Lease();
            var pending=new RouteQuery(provider,key,default,repair:repair?original:null,cursor:3);
            if(change=="revoke") pending.Dispose();
            provider.Delayed.SetResult(new(NavigationStatus.Success,1,1,1)
                {Route=returned,Nodes=[new(default,1,0,RouteAction.Walk)]});
            Check(SpinWait.SpinUntil(()=>pending.Completed,1000),"delayed completion");
            var value=pending.Read(change=="round"?null:provider,change=="reassign"?key with {Generation=6}:key);
            if(change=="progress") value?.Route?.Dispose();
            pending.Dispose();
            Check((value?.Status==NavigationStatus.Success)==(change=="progress") &&
                returned.Count==1,"G result ownership "+change);
            Console.WriteLine($"PASS G late repair={repair} change={change} status={value?.Status} releases={returned.Count}");
        }
        var obstacle=new NavigationDestructionTarget(NavigationDestruction.Door,414,null,default);
        Check(CharacterAgent.MayWork(1,1,true,true,obstacle,NavigationDestruction.Door,[]) &&
            !CharacterAgent.MayWork(1,2,true,true,obstacle,NavigationDestruction.Door,[]) &&
            !CharacterAgent.MayWork(1,1,false,true,obstacle,NavigationDestruction.Door,[]) &&
            !CharacterAgent.MayWork(1,1,true,false,obstacle,NavigationDestruction.Door,[]) &&
            !CharacterAgent.MayWork(1,1,true,true,obstacle,NavigationDestruction.None,[]) &&
            !CharacterAgent.MayWork(1,1,true,true,obstacle,NavigationDestruction.Door,[414]),"E authorization, tool, contact, exclusion");
        foreach(var reason in new[]{"death","loss of control","transfer","revoke"})
        {
            var q=new PassageCoordinator();
            q.Request(1,10,1,false,true);
            q.Release(1);
            for(int i=2;i<=16;i++)Check(!q.Request(2,10,i,true,false),"H physically blocked "+reason);
            Check(q.Request(2,10,17,false,false),"H clears without owner callback");
            q.Release(2);
            Check(q.Count==0,"H release");
            Console.WriteLine($"PASS H {reason} release=1 occupied=2..16 granted=17");
        }
        var pair=new PassageCoordinator();
        float queued=0;
        for(int tick=1;tick<=80;tick++)
        {
            Check(!pair.Request(1,10,tick,true,false) && !pair.Request(2,11,tick,true,false),"H adjacent wait");
            Check(CharacterAgent.Reevaluate(ref queued,1f/16)==(tick==80),"H five seconds");
        }
        pair.Release(1);pair.Release(2);
        Check(pair.Count==0 && CharacterAgent.InCorridor(new(0,25),default,new(0,50)) &&
            !CharacterAgent.InCorridor(new(100,25),default,new(0,50)),"H no stale queue");
        var previous = CharacterAgent.ObserveTarget(1,2,null,new(50,40),1);
        Sighting? Observe(float hiddenX,bool visible) =>
            CharacterAgent.ObserveTarget(1,2,previous,visible ? new(hiddenX,40) : null,2);
        Check(Observe(123,false)==Observe(789,false) && Observe(123,false) is {Visible:false,LastSeen:1} &&
            Observe(123,true)!=Observe(789,true) && CharacterAgent.ObserveTarget(1,2,null,null,2)==null,
            "I hidden position isolation");
        var combat=new EventHistory<CombatFeedback>(16);
        EventCursor cursor=default;
        for(int step=1;step<=64;step++)
        {
            combat.Add(new(step,VanillaCombatState.Active,7,null,null,null,true,step%2==0));
            if(step%8!=0)continue;
            var page=combat.Read(cursor);
            Check(page.Events.Length==8 && page.Events.Count(e=>e.Value.Shooting)==4 &&
                combat.Read(page.Next).Events.Length==0,"I 16 to 2 Hz combat");
            cursor=page.Next;
        }
        Console.WriteLine("PASS E F G H I contact and authority, 64 ticks, identity, adjacent wait and hidden sightings");
    }

    sealed class InferenceTestRequest(object key,Func<CancellationToken,Task> run,int timeoutMs=10000)
        : AdvancedAIFramework.Scheduling.Request(key,1,100,TimeSpan.FromMilliseconds(timeoutMs))
    {
        internal override bool Batchable => false;
        internal override Task Infer(AdvancedAIFramework.Scheduling.Request[] group,CancellationToken token) => run(token);
    }

    static void InferencePriority()
    {
        var registry=new AgentRegistry();
        var queue=registry.Queue;
        var original=Thread.CurrentThread.Priority;
        int main=Environment.CurrentManagedThreadId;
        foreach (bool lower in new[]{false,true})
        foreach (int ahead in new[]{0,1})
        {
            registry.Configure(new RuntimeOptions
                { MaxConcurrency=1, InferencePrefetch=ahead, LowerInferencePriority=lower });
            var expected=lower && OperatingSystem.IsWindows() ? ThreadPriority.BelowNormal : ThreadPriority.Normal;
            ThreadPriority? entry=null,after=null,failed=null;
            int worker=0;
            var pending=new InferenceTestRequest(new object(),async token=>
            {
                worker=Environment.CurrentManagedThreadId;
                entry=Thread.CurrentThread.Priority;
                // Always suspend. An already-completed task would still be
                // running inside the synchronous priority scope.
                await Task.Yield();
                after=Thread.CurrentThread.Priority;
            });
            var error=new InferenceTestRequest(new object(),token=>
            {
                failed=Thread.CurrentThread.Priority;
                throw new InvalidOperationException("priority test");
            });
            queue.Offer(pending);
            queue.Offer(error);
            queue.Dispatch();
            Check(pending.Work!.Completion.Wait(3000) && worker!=main && entry==expected &&
                Thread.CurrentThread.Priority==original,"worker-only priority at policy entry");
            Check(after==ThreadPriority.Normal,
                "worker priority does not follow an asynchronous continuation");
            queue.Dispatch();
            Check(error.Work!.Completion.Wait(3000) && failed==expected &&
                error.Work.Error is InvalidOperationException,"priority and failure delivery");
            queue.Prune();
            Check(queue.Running==0 && Thread.CurrentThread.Priority==original,"priority test drained");
        }
    }

    static void InferenceHandoff()
    {
        var registry=new AgentRegistry();
        var queue=registry.Queue;
        var settings=new RuntimeOptions { MaxConcurrency=1, InferencePrefetch=2 };
        try { registry.Configure(settings with { InferencePrefetch=-1 }); Check(false,"negative prefetch"); }
        catch (ArgumentOutOfRangeException) { Check(true,"invalid prefetch rejected"); }
        registry.Configure(settings);
        var key=new object();
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int main=Environment.CurrentManagedThreadId, entered=0, ran=0;
        var first=new InferenceTestRequest(key,_=>{ started.SetResult(); return release.Task; });
        var cancelled=new InferenceTestRequest(new object(),_=>{ Interlocked.Increment(ref entered); return Task.CompletedTask; });
        var next=new InferenceTestRequest(new object(),_=>
        {
            ran=Environment.CurrentManagedThreadId;
            throw new InvalidOperationException("test failure");
        });
        var same=new InferenceTestRequest(key,_=>Task.CompletedTask);
        foreach (var r in new[] { first,same,cancelled,next }) Check(queue.Offer(r),"admit test policy");
        queue.Dispatch();
        Check(started.Task.Wait(3000) && queue.Running==3 && queue.Waiting==1 && same.Work==null,
            "prefetch respects identity and does not block dispatch");
        first.Cancel();
        cancelled.Cancel();
        Check(cancelled.Work!.Completion.Wait(3000) && entered==0 && ran==0,
            "queued cancellation does not run, ignoring cancellation retains permit");
        release.SetResult();
        Check(next.Work!.Completion.Wait(3000) && ran!=0 && ran!=main && next.Work.Error is InvalidOperationException,
            "permit handoff without a simulation tick, exception recorded");
        Check(first.Work!.Completion.Wait(3000),"worker exits after release");
        queue.Dispatch();
        Check(same.Work!=null && same.Work.Completion.Wait(3000),"identity and permit released on failure");
        queue.Prune();
        Check(queue.Running==0 && queue.Waiting==0,"all prefetched work drained");
        var blocker=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy=new InferenceTestRequest(new object(),_=>blocker.Task);
        var expired=new InferenceTestRequest(new object(),_=>
        {
            Interlocked.Increment(ref entered);
            return Task.CompletedTask;
        },80);
        queue.Offer(busy);
        queue.Offer(expired);
        queue.Dispatch();
        Check(expired.Work!.Completion.Wait(3000) && expired.Work.TimedOut && entered==0,
            "inference timeout includes permit wait without entering policy");
        blocker.SetResult();
        Check(busy.Work!.Completion.Wait(3000),"permit holder finishes after waiter timeout");
        registry.Configure(new RuntimeOptions { MaxConcurrency=1 });
        var held=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a=new InferenceTestRequest(new object(),_=>held.Task);
        var b=new InferenceTestRequest(new object(),_=>Task.CompletedTask);
        queue.Offer(a);
        queue.Offer(b);
        queue.Dispatch();
        held.SetResult();
        Check(a.Work!.Completion.Wait(3000) && b.Work==null,"default admission remains tick based");
        queue.Dispatch();
        Check(b.Work!.Completion.Wait(3000),"next tick dispatches deferred work");
    }

    static void Queues()
    {
        var q = new PassageCoordinator();
        Check(!q.Request(9,10,1,false,false) && !q.Request(4,10,1,false,false), "collect contenders");
        Check(!q.Request(9,10,2,false,false) && q.Request(4,10,2,false,false), "stable tie");
        q.Release(4);
        Check(!q.Request(9,10,3,true,false), "physical occupant after revoke");
        Check(q.Request(9,10,4,false,false), "second grant");
        Check(q.Request(6,11,4,false,true), "allow exit");
        q.Release(9);
        q.Release(6);
        Check(q.Count == 0, "empty queues");
    }

    static void Groups(MissingMemberPolicy policy)
    {
        var registry = new AgentRegistry { Log = Console.WriteLine };
        registry.Begin();
        var master = new Master();
        Check(registry.CreateGroup("Verification",master,master,new() { MissingMemberPolicy=policy,
            DecisionFrequency=2,ActionLifetime=TimeSpan.FromSeconds(1) },out var group,out _,null), "group");
        var members = Enumerable.Range(0,4).Select(_ => new Member()).ToArray();
        foreach (var member in members)
            Check(group!.TryBind(new object(),member,out _,out _), "member");
        for(int i=0; i<100 && group!.Metrics.Committed==0; i++)
        {
            registry.Tick(.01f);
            Thread.Sleep(2);
        }
        Check(group!.Metrics.Committed == 1 && members.All(m=>m.Active),"first plan");
        Check(members.All(m => Math.Abs(m.Deadline - .41) < 1e-6), "shortened lifetime propagated");
        var plan = group.Context.ActivePlanId;
        members[0].Allowed = false;
        registry.Tick(.01f);
        Check(members.Take(3).All(m => !m.Active), "transitive revoke");
        if (policy == MissingMemberPolicy.Independent)
        {
            Check(master.Lost.Length == 3 && members[3].Active &&
                plan == group.Context.ActivePlanId, "unaffected action retained");
        }
        else Check(!members[3].Active && group.Context.ActivePlanId == null,"default atomic policy");
        registry.Authority = () => false;
        registry.Tick(.01f);
        Check(!members.Any(m => m.Active), "authority loss");
        registry.End(AgentStopReason.RoundEnded);
    }

    sealed class SlowCollection : IGroupObservationEnricher<int,int>
    {
        internal readonly TaskCompletionSource<ObservationResult<int>> First = new();
        public ValueTask<ObservationResult<int>> EnrichAsync(GroupSnapshot<int,int> snapshot,
            int budget, CancellationToken token) => new(First.Task);
    }

    static void NearExpiry(MissingMemberPolicy policy)
    {
        var registry=new AgentRegistry();
        registry.Begin();
        var master=new Master { Fault="late" };
        var collection=new SlowCollection();
        Check(registry.CreateGroup("Late",master,master,new() { MissingMemberPolicy=policy,
            DecisionFrequency=10,ActionLifetime=TimeSpan.FromSeconds(.19) },out var group,out _,collection),"late group");
        var member=new Member();
        Check(group!.TryBind(new object(),member,out _,out _),"late bind");
        for(int i=0;i<16;i++) registry.Tick(.01f);
        Check(!member.Active && member.Executions==0,"no speculative grant");
        collection.First.SetResult(new(ObservationStatus.Ready,1));
        for(int i=0;i<3 && !master.Checked;i++)
        {
            Thread.Sleep(10);
            registry.Tick(.01f);
        }
        Check(master.Checked && !member.Active && group.Metrics.Committed==0 && member.Executions==0,
            "near-expiry first grant deferred");
        for(int i=0;i<10 && !member.Active;i++)
        {
            Thread.Sleep(5);
            registry.Tick(.01f);
        }
        Check(member.Active && group.Metrics.Committed==1 && member.Deadline>.3,"fresh plan takes station");
        registry.End(AgentStopReason.RoundEnded);
    }

    static void FailedPlan(MissingMemberPolicy policy, string fault)
    {
        var registry = new AgentRegistry();
        registry.Begin();
        var master = new Master { Fault = fault };
        Check(registry.CreateGroup("Fault", master, master, new() { MissingMemberPolicy = policy,
            DecisionFrequency = 1, ActionLifetime = TimeSpan.FromSeconds(1) }, out var group, out _, null), "fault group");
        var members = Enumerable.Range(0,4).Select(_ => new Member()).ToArray();
        if (fault == "stage") members[1].Reject = true;
        foreach (var member in members)
            Check(group!.TryBind(new object(), member, out _, out _), "fault member");
        for (int i=0; i<35 && !master.Checked; i++)
        {
            registry.Tick(.01f);
            Thread.Sleep(2);
        }
        Check(master.Checked, "fault branch visited");
        bool partial = fault == "stage" && policy == MissingMemberPolicy.Independent;
        for (int i=0; i<members.Length; i++)
        {
            bool retained = partial && (i==0 || i==3);
            Check(members[i].Active == retained, $"{policy} {fault} member {i}");
            if (!retained) Check(members[i].Executions == 0, "no execution of rejected staging");
        }
        if (partial)
        {
            Check(master.Lost.Length==2, "failed member and shared partner revoked");
            Check(members[0].Deadline==members[3].Deadline && members[0].Deadline < .42, "no deadline extension");
        }
        else Check(group!.Context.ActivePlanId==null, "no failed plan retained");
        if (fault=="commit") Check(master.Released, "failed commit rolls back");
        registry.End(AgentStopReason.RoundEnded);
    }

    sealed class Series(int id) : IAgent<int,int>, IPolicy<int,int>
    {
        public bool IsValid => true;
        public int Observations, Last, Writes;
        public int Observe() => id*1000 + ++Observations;
        public void OnAttached(AgentContext context) { }
        public void ApplyAction(int value) { Last=value; Writes++; }
        public void OnActionInvalidated() { }
        public void OnDetached(AgentStopReason reason) { }
        public ValueTask<int> DecideAsync(int input,CancellationToken token) => ValueTask.FromResult(input);
    }

    sealed class Shared : IBatchPolicy<int,int>
    {
        public int Pairs;
        public ValueTask<int> DecideAsync(int input,CancellationToken token) => throw new Exception("unbatched");
        public ValueTask<IReadOnlyList<int>> DecideBatchAsync(IReadOnlyList<int> inputs,CancellationToken token)
        {
            if (inputs.Count==2) Pairs++;
            return ValueTask.FromResult(inputs);
        }
    }

    static void Inference(bool batched)
    {
        var registry = new AgentRegistry();
        registry.Begin();
        var shared = new Shared();
        Series[] agents = [new(1),new(2)];
        var handles = new List<IAgentHandle>();
        foreach (var agent in agents)
        {
            Check(registry.Bind<int,int>("Series", new object(), agent, batched ? shared : agent,
                new(), out var binding, out _, null), "series bind");
            handles.Add(binding!);
        }
        for (int i=1;i<=12;i++)
        {
            registry.Tick(.1f);
            for (int j=0;j<100 && agents.Any(a=>a.Writes<i);j++)
            {
                Thread.Sleep(1);
                registry.Tick(.0001f);
            }
            for (int j=0;j<2;j++)
            {
                Check(agents[j].Writes==i && agents[j].Last==(j+1)*1000+i,"fresh payload");
                Check(handles[j].Context.DecisionId==i, "fresh sequence");
            }
        }
        Check(shared.Pairs==(batched?12:0), "batch membership");
        registry.End(AgentStopReason.RoundEnded);
    }

    static void BatchReuse()
    {
        var registry = new AgentRegistry();
        registry.Begin();
        var policy = new Shared();
        var first = new Series(1);
        var other = new Series(2);
        Check(registry.Bind<int,int>("Batch",new object(),first,policy,new(),out var a,out _,null),"bind member one");
        Check(registry.Bind<int,int>("Batch",new object(),other,policy,new(),out var b,out _,null),"bind member two");
        var field = typeof(AgentInstance).GetField("Pending",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        AdvancedAIFramework.Scheduling.Request<int,int> Pending(IAgentHandle handle)
            => (AdvancedAIFramework.Scheduling.Request<int,int>)field.GetValue(handle)!;
        registry.Tick(.1f);
        var one = Pending(a!);
        var two = Pending(b!);
        var completed = one.Work!;
        Check(completed==two.Work && completed.Completion.Wait(3000),"completed shared batch");
        // The second member never consumes its result. Its cancellation must
        // leave the successful member eligible for the next decision.
        b!.Pause();
        registry.Tick(.1f);
        Check(ReferenceEquals(Pending(a!),one) && one.Sequence==2 && one.Work!=completed &&
            !one.Cancelled && two.Cancelled && first.Last==1001 && other.Writes==0,"only successful member reused");
        Check(one.Work!.Completion.Wait(3000),"next batch completes");
        registry.Tick(.0001f);
        Check(first.Last==1002 && one.Observation==0 && one.Action==0 && one.Work==null,"reused request cleared");
        b.Resume();
        registry.Tick(.1f);
        Check(!ReferenceEquals(Pending(b),two) && ReferenceEquals(Pending(a!),one),"cancelled member gets fresh request");
        Check(one.Work!.Completion.Wait(3000),"rejoined batch completes");
        registry.Tick(.0001f);
        Check(first.Last==1003 && other.Last==2002 && policy.Pairs==2,"fresh observations on rejoin");
        registry.End(AgentStopReason.RoundEnded);
    }

    static void MeleeSelection()
    {
        const float distanceSquared = 80 * 80;
        var ready = new CharacterAgent.MeleeOption(90, 10, 0, true, MathF.PI / 4);
        var preferred = ready with { Priority = 50 };
        var shortWeapon = preferred with { Reach = 60 };
        var normal = new WeaponRank(ready.Priority);
        float draw = WeaponRank.Cooldown(0, 1.5f, stored: true);
        var charge = new WeaponRank(99, WeaponRank.GunDelay(draw, .25f, 0));
        Check(draw == 1 && charge.Score == 44, "equip cap plus charge");
        Check(charge.Beats(new WeaponRank(40)) && !charge.Beats(new WeaponRank(45)), "priority offsets charge delay");
        Check(!charge.Beats(new WeaponRank(44)) && !normal.Beats(normal), "keep equipped score ties");
        Check(!ready.CanReplace(distanceSquared, charge) && preferred.CanReplace(distanceSquared, charge),
            "compare ready melee against adjusted gun score");
        Check(WeaponRank.Cooldown(.25f, .5f, stored: true) == .5f, "equip overlaps remaining cooldown");
        Check(WeaponRank.Cooldown(1.5f, 2, stored: true) == 1.5f, "preserve longer cooldown");
        Check(WeaponRank.Cooldown(.125f, 2, stored: false) == .125f, "no second draw in hand");
        Check(WeaponRank.GunDelay(0, 1, .75f) == .25f, "count remaining charge");
        Check(WeaponRank.GunDelay(.5f, 1, .75f) == 1.25f, "charge decays during cooldown");
        Check(WeaponRank.GunDelay(.5f, 1, .25f) == 1.5f, "charge cannot decay below zero");
        Check(WeaponRank.GunDelay(0, 1, 1) == 0, "full charge has no penalty");
        Check(WeaponRank.GunDelay(0, .25f, 0, .15f) == .4f, "zero reload still needs barrel rotation");
        Check(WeaponRank.GunDelay(.5f, .25f, 0, .15f) == .75f, "rotation overlaps cooldown");
        Check(WeaponRank.GunDelay(.5f, .25f, 0, .75f) == 1, "long rotation controls start of charge");
        Check(WeaponRank.SwingDelay(0, true, MathF.PI / 8) == MathF.PI / 24, "remaining wind-up");
        Check(WeaponRank.SwingDelay(.5f, false, 0) == .5f, "instant swing after cooldown");
        Check(!new WeaponRank(-5, 1).Beats(new WeaponRank(-5)), "delay cannot improve negative priority");
        Check(ready.CanReplace(distanceSquared, null), "first ready weapon");
        Check(preferred.CanReplace(distanceSquared, normal), "second hand wins on priority");
        Check(!ready.CanReplace(distanceSquared, new WeaponRank(preferred.Priority)), "higher priority retained");
        Check(!ready.CanReplace(distanceSquared, normal), "equal priority keeps hand order");
        Check(!(preferred with { Cooldown = .01f }).CanReplace(distanceSquared, normal), "do not wait for cooldown");
        Check(!(preferred with { Windup = .7f }).CanReplace(distanceSquared, normal), "do not wait for wind-up");
        Check((preferred with { RequiresAim = false, Windup = 0 }).CanReplace(distanceSquared, normal),
            "instant weapon needs no wind-up");
        Check(!shortWeapon.CanAim(distanceSquared, false) && shortWeapon.CanAim(distanceSquared, true),
            "wind up while approaching");
        Check(!shortWeapon.CanReplace(distanceSquared, normal), "early aim does not extend reach");
        Check(shortWeapon.CanReplace(60 * 60, normal), "recheck priority at contact");
        Check(CharacterAgent.OccupiedReach(default, new(50, 0), new(0, 120), ready.Reach) &&
            !CharacterAgent.OccupiedReach(default, new(50, 0), new(0, 120), shortWeapon.Reach),
            "shorter swing can clear a bystander");
    }

    static void AimAlignment()
    {
        var right = Microsoft.Xna.Framework.Vector2.UnitX;
        Check(CharacterAgent.Aligned(new(200, 0), right), "forward shot");
        Check(CharacterAgent.Aligned(new(-200, 0), -right), "left-facing shot");
        Check(!CharacterAgent.Aligned(new(-10, 0), right), "muzzle past target");
        Check(!CharacterAgent.Aligned(default, right), "no direction at muzzle");
        Check(!CharacterAgent.Aligned(new(40, 15), right), "turn before close shot");
        Check(CharacterAgent.Aligned(new(100, 25), right), "aim boundary");
        Check(!CharacterAgent.Aligned(new(900, 26), right), "limit lateral miss at range");
    }

    static void Control()
    {
        var stop = new Intent(1, Motion.Stop, default);
        var token = new CharacterRef(new(1, 1, 1), 4, 8);
        var request = new CombatRequest(7, CombatAction.EngageOnce, token, 4);
        var command = new ControlIntent(stop, 2, Source: CombatSource.Policy, Request: request);
        Check(command.ValidFor(2, false, null), "policy");
        var direction = CombatRequest.FireDirection(8, CombatAction.EngageOnce, new(3, 4), 500, 6);
        var point = CombatRequest.FireAtPosition(9, CombatAction.Engage, Vector2.Zero, 6);
        bool Valid(CombatRequest r) => (command with { Request = r }).ValidFor(2, false, "station");
        Check(Valid(direction) && !direction.NeedsEnemy && direction.Attacking &&
            Vector2.Distance(direction.Delta(new(50, 0)), new(300, 400)) < .01f, "direction translates");
        Check(Valid(point) && point.Delta(new(50, 0)) == new Vector2(-50, 0), "world origin stays fixed");
        Check(Valid(CombatRequest.FireDirection(9, CombatAction.Engage, new(float.MaxValue, 0), 1000, 6)),
            "normalize finite extreme");
        Check(Valid(request with { AllowedSensors = SensorKind.Thermal | SensorKind.Visual, AllowPenetration = true }),
            "covered request");
        foreach (var bad in new[] {
            direction with { AimVector = default }, direction with { Distance = float.NaN },
            direction with { Distance = 0 }, direction with { Distance = 1000.01f },
            direction with { AimVector = new(float.PositiveInfinity, 1) }, point with { AimVector = new(0, float.NaN) },
            point with { Distance = 1 }, point with { Target = token }, point with { SupplyId = 4 },
            point with { WeaponId = 4 }, point with { Amount = 2 }, point with { AllowPenetration = true },
            direction with { AllowedSensors = SensorKind.Thermal }, point with { Action = CombatAction.TacticalReload },
            point with { Action = CombatAction.Resupply }, point with { Aim = (AimMode)255 },
            request with { Target = default }, request with { AllowedSensors = (SensorKind)8 },
            request with { AllowedSensors = (SensorKind)4 },
            request with { AllowedSensors = SensorKind.Visual | (SensorKind)4 },
            request with { AllowedSensors = SensorKind.None }, request with { AimVector = Vector2.UnitY },
            CombatRequest.TacticalReload(9, 10) with { AllowPenetration = true } })
            Check(!Valid(bad), $"invalid combat payload {bad}");
        var shots = new CombatLedger();
        shots.Submit(direction, 5, 0);
        Check(!shots.Accepts(direction with { AimVector = Vector2.UnitX }) &&
            !shots.Accepts(point with { Sequence = direction.Sequence }), "same sequence cannot redirect");
        Check(shots.Begin(4, 1) && !shots.Begin(5, 2), "single directed attempt");
        shots.End();
        shots.Submit(direction, 6, 2);
        Check(!shots.Active, "cancelled shot cannot resume");
        Check(CharacterAgent.InThermalRange(3000, 9000000) && !CharacterAgent.InThermalRange(3000, 9000001)
            && !CharacterAgent.InThermalRange(0, 0) && !CharacterAgent.InThermalRange(float.NaN, 0),
            "thermal boundary and missing range");
        foreach (var (hits, total, cap, allowed) in new[] { (0,1,-1,true), (1,1,-1,false), (1,2,-1,true),
            (1,3,1,false), (2,3,2,false), (2,3,3,true), (2,3,0,true) })
            Check(CharacterAgent.CanPenetrate(hits, total, cap) == allowed, $"limits {hits}/{total}/{cap}");
        Check(!command.ValidFor(3, false, null), "old epoch");
        Check(!command.ValidFor(2, true, null), "return lock");
        Check(!(command with { Source = CombatSource.Vanilla }).ValidFor(2, false, null), "source conflict");
        Check(!(command with { Request = null }).ValidFor(2, false, null), "missing request");
        var tactical = command with { Request = CombatRequest.TacticalReload(8, 5, 13) };
        var supply = command with { Request = CombatRequest.Resupply(9, 10, 2, 13, 42) };
        Check(tactical.ValidFor(2, false, null) && supply.ValidFor(2, false, null), "targetless maintenance");
        Check(!(command with { Request = request with { WeaponId = 13 } }).ValidFor(2, false, null),
            "no inventory payload on attack");
        Check(!(supply with { Request = supply.Request!.Value with { Target = token } }).ValidFor(2, false, null),
            "no hostile on resupply");
        Check(!(tactical with { Request = tactical.Request!.Value with { SupplyId = 42 } }).ValidFor(2, false, null),
            "tactical reload cannot fetch");
        Check(!(supply with { Request = CombatRequest.Resupply(9, 10, 0) }).ValidFor(2, false, null),
            "positive supply count");
        Check(!supply.ValidFor(2, false, "station") && !supply.ValidFor(2, true, null), "no implicit station release");
        Check(!(supply with { Movement = stop with { Motion = Motion.Navigate } }).ValidFor(2, false, null),
            "supply owns one route");
        Check(!(supply with { Movement = stop with { Interaction = Interaction.Use } }).ValidFor(2, false, null),
            "supply conflicts with interaction");
        var supplyLedger = new CombatLedger();
        supplyLedger.Submit(supply.Request.Value, 8, 0);
        Check(!supplyLedger.Accepts(supply.Request.Value with { Amount = 3 }) &&
            !supplyLedger.Accepts(supply.Request.Value with { SupplyId = 43 }), "pin resupply amount and station");
        supplyLedger.Submit(supply.Request.Value, 9, 7);
        Check(supplyLedger.Deadline == 9, "renew an active trip");
        supplyLedger.Submit(supply.Request.Value, 12, 8);
        Check(supplyLedger.Deadline == 10, "trip still respects original expiry");
        supplyLedger.Submit(supply.Request.Value, 9.5, 9);
        supplyLedger.Submit(supply.Request.Value, 12, 9.5);
        Check(supplyLedger.Deadline == 9.5, "no renewal after a gap");
        supplyLedger.End();
        supplyLedger.Submit(supply.Request.Value, 12, 9.6);
        Check(!supplyLedger.Active, "exhausted supply request stays terminal");
        Check(!(command with { ReturnCondition = new(1, 1) }).ValidFor(2, false, null), "misplaced condition");
        foreach (double value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Check(!(command with { Request = request with { ExpiresAt = value } }).ValidFor(2, false, null), "invalid time");
        var release = new ControlIntent(stop, 2, ControlOrder.Return);
        Check(release.ValidFor(2, false, null) && release.ValidFor(2, true, null), "empty return");
        Check(!release.ValidFor(2, false, "station"), "lease on return");
        Check(!(release with { Movement = stop with { Sequence = 5 } }).ValidFor(2, false, null), "payload");
        var retake = new ControlIntent(stop, 3, ControlOrder.Retake);
        Check(!retake.ValidFor(3, false, null) && retake.ValidFor(3, true, null), "explicit retake");
        var ledger = new CombatLedger();
        ledger.Submit(request, 3, 0);
        ledger.Submit(request, 5, .5);
        Check(ledger.Deadline == 3 && ledger.Begin(1, 1), "first deadline and attempt");
        Check(!ledger.Begin(2, 2), "once even if unconfirmed");
        ledger.End();
        ledger.Submit(request, 6, 2);
        Check(!ledger.Active && ledger.Accepts(request), "duplicate acknowledgement");
        Check(!ledger.Accepts(request with { Sequence = 6 }), "old number");
        Check(!ledger.Accepts(request with { Target = token with { Revision = 9 } }), "same id new entity");
        var continuous = request with { Sequence = 8, Action = CombatAction.Engage };
        ledger.Submit(continuous, 8, 1);
        Check(ledger.Deadline == 4 && ledger.Begin(2, 1), "request cutoff");
        ledger.Confirm();
        ledger.Submit(continuous, 2, 1.75);
        Check(ledger.Executed == 2 && !ledger.Begin(2, 1.5) && !ledger.Begin(3, 2), "step and shortened cutoff");
        Check(!CharacterAgent.OccupiedReach(default, new(42, 0), new(-90, 0), 60), "distant rear bystander");
        Check(CharacterAgent.OccupiedReach(default, new(42, 0), new(-55, 0), 60), "near rear bystander");
        Check(CharacterAgent.OccupiedReach(default, new(42, 0), new(-35, 80), 60), "side swing clearance");
        Check(CharacterAgent.OccupiedReach(default, new(0, 0), new(-90, 0), 60), "overlap has no safe rear arc");
        Check(CharacterAgent.OccupiedReach(default, new(10, 0), new(40, 0), 60), "crossing character");
        Check(!CharacterAgent.OccupiedReach(default, new(10, 0), new(216, 0), 60), "separated targets");
        Check(CharacterAgent.CombatWindow(stop, NavigationState.Holding, false), "holding");
        Check(!CharacterAgent.CombatWindow(stop, NavigationState.Queued, false), "passage");
        Check(!CharacterAgent.CombatWindow(stop with { Crouch = true }, NavigationState.Following, false), "beam");
        Check(!CharacterAgent.CombatWindow(stop, NavigationState.Holding, true), "busy");
        Check(!CharacterAgent.CombatWindow(stop with { Motion = Motion.Swim }, NavigationState.Following, false), "swim");
    }

    static void LadderRenewal()
    {
        var original = CombatRequest.FireDirection(1,CombatAction.EngageOnce,Vector2.UnitX,90,3);
        var ledger = new CombatLedger();
        ledger.Submit(original,2,0);
        double cutoff = ledger.Deadline;
        var grant = new CharacterAgent.PauseGrant(original,7,2,cutoff);
        ledger.Submit(original,4,1);
        Check(ledger.Deadline == cutoff &&
            grant.Allows(ledger.Last,7,2,1),
            "renewed one-shot keeps its aiming window and original cutoff");
        Check(ledger.Begin(12,1), "renewed one-shot can fire");
        ledger.Submit(original,4,1.1);
        Check(!ledger.Begin(13,1.1), "renewal cannot grant a second trigger attempt");
        Check(!grant.Allows(original with { Sequence=2 },7,2,1),
            "a new one-shot cannot inherit the pause");

        var engage = original with { Action=CombatAction.Engage };
        var refresh = engage with { Sequence=2, ExpiresAt=6 };
        bool Continues(CombatRequest next,long generation=7,long epoch=2,double now=1) =>
            (grant with { Order=engage }).Allows(next,generation,epoch,now);
        Check(Continues(refresh), "continuous fire can refresh during a pause");
        Check(!Continues(refresh with { AimVector=Vector2.UnitY }), "cannot redirect a paused attack");
        Check(!Continues(refresh,generation:8), "new navigation generation cancels pause");
        Check(!Continues(refresh,epoch:3), "new control epoch cancels pause");
        Check(!Continues(refresh,now:cutoff) && !Continues(refresh,now:cutoff+.1),
            "fresh attack deadline cannot revive an expired pause");

        var target = new CharacterRef(new(1,1,1),4,8);
        var attack = new CombatRequest(1,CombatAction.Engage,target,3)
            { Authorization=new AdvancedAIFramework.Contracts.ContactKey(Guid.NewGuid()) };
        var tracked = attack with { Sequence=2 };
        bool Tracks(CombatRequest next) => (grant with { Order=attack }).Allows(next,7,2,1);
        Check(Tracks(tracked) && !Tracks(tracked with { Target=target with { Revision=9 } }),
            "a reused entity ID cannot inherit a pause");
        Check(!Tracks(tracked with { Authorization=null }), "lost contact grant cancels pause");
    }

    static void InputResources()
    {
        for (int bit=0; bit<14; bit++)
        {
            var r = (InputResource)(1 << bit);
            var write = new InputClaim(InputBehavior.Navigation,r);
            var hold = new InputClaim(InputBehavior.Attack,0,r);
            Check(write.Conflict(write) == r && hold.Conflict(hold) == 0, "resource ownership");
            Check(write.Conflict(hold) == r && hold.Conflict(write) == r, "resource symmetry");
        }

        var a = new InputArbiter();
        a.Navigate(false,null);
        Check(a.TryAction(InputBehavior.Attack,InputResource.RightHand) && !a.TrySteer(), "aim over steering");
        Check((a.Granted & InputResource.MoveX) != 0 && (a.Granted & InputResource.LeftHand) == 0, "one hand walk and shoot");
        Check(!a.TryAction(InputBehavior.Equipment,InputResource.Hands), "one action bundle");
        a = new(InputResource.RightHand);
        a.Navigate(false,null);
        Check(!a.TryAction(InputBehavior.Attack,InputResource.Hands) && a.Granted == InputResource.Movement &&
            a.Blocker == InputBehavior.External && a.Conflict == InputResource.RightHand, "atomic hands");
        foreach (var key in new[]{ InputResource.Use,InputResource.Aim,InputResource.Shoot })
        {
            a = new(key);
            a.Navigate(false,null);
            Check(!a.CombatAvailable(null) && !a.Operate(InputBehavior.Interaction), "external key preserved");
        }
        a = new();
        a.Navigate(false,3);
        Check(!a.CombatAvailable(4) && a.Conflict == InputResource.SecondarySelection, "other ladder");
        a = new();
        a.Navigate(false,3);
        Check(a.CombatAvailable(3) && a.TryAction(InputBehavior.Aim,InputResource.RightHand,3) &&
            !a.Granted.HasFlag(InputResource.Shoot), "preserve ladder");
        foreach (var action in new[]{InputBehavior.Interaction,InputBehavior.Clearance})
        {
            a = new();
            a.Navigate(false,null);
            Check(a.Operate(action) && !a.CombatAvailable(null) && a.Blocker == action, "operation precedes combat");
        }
        var c = new RouteSegmentConstraint(1,RouteSegmentFlags.Ladder | RouteSegmentFlags.PauseCandidate,3,.25f,.75f);
        bool Inside(RouteSegmentConstraint segment,float y, float x=0, float end=100) =>
            CharacterAgent.InPauseRange(segment,default,new(0,end),new(x,y),12);
        var engage = CombatRequest.FireDirection(1,CombatAction.Engage,Vector2.UnitX,90,3);
        var refresh = engage with { Sequence=2, ExpiresAt=5 };
        Check(CharacterAgent.SameAttack(engage,refresh) &&
            !CharacterAgent.SameAttack(engage,refresh with { AimVector=Vector2.UnitY }) &&
            !CharacterAgent.SameAttack(engage,refresh with { Action=CombatAction.EngageOnce }),
            "aiming window follows only the same attack");
        a = new(InputResource.PrimarySelection);
        a.Navigate(false,null);
        Check(!a.Operate(InputBehavior.Interaction) && a.Conflict == InputResource.PrimarySelection,
            "preserve external selection");
        a = new(InputResource.PrimarySelection | InputResource.Aim);
        a.Navigate(false,null);
        Check(a.Operate(InputBehavior.Interaction, InputResource.SecondarySelection) &&
            a.Operation == InputResource.SecondarySelection && !a.CombatAvailable(null),
            "release only our secondary selection");
        var before = c with { PauseTo=1 };
        var after = c with { Node=2, PauseFrom=0 };
        Check(CharacterAgent.ContinuousPause(before,after) &&
            !CharacterAgent.ContinuousPause(c,after) &&
            !CharacterAgent.ContinuousPause(before,after with { LadderId=4 }) &&
            !CharacterAgent.ContinuousPause(before,after with { Flags=RouteSegmentFlags.Transition }),
            "only continuous approved ladder edges can overlap");
        Check(Inside(c,50) && Inside(c,-50,end:-100), "both directions");
        Check(!Inside(c,25) && !Inside(c,75) && !Inside(c,50,13) && !Inside(c,0,end:0), "open bounds");
        Check(!Inside(c with { PauseFrom = float.NaN },50) && !Inside(c with { LadderId=null },50), "bad constraints");
        for (int flags=0;flags<128;flags++)
            Check(Inside(c with { Flags=(RouteSegmentFlags)flags },50) == (flags == 33), "positive authorization only");
        var traffic = new PassageCoordinator();
        Check(traffic.Request(3,9,1,false,true) && traffic.TryGetWaitingCount(9,3,out int none) && none==0,"alone");
        Check(!traffic.Request(4,9,2,true,false) && traffic.TryGetWaitingCount(9,3,out int count) && count==1,"queued");
        traffic.Release(3);
        Check(!traffic.TryGetWaitingCount(9,3,out _),"no stale owner");

        int granted = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0; i<100000; i++)
        {
            a = new();
            a.Navigate(false,3);
            if (a.CombatAvailable(3) && a.TryAction(InputBehavior.Attack,InputResource.Hands,3)) granted++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread()-start;
        Check(allocated == 0 && granted == 100000, "steady arbitration allocations");
        Console.WriteLine($"PASS G resource grants={granted} allocated={allocated}");
    }

    static void PfoBridge(string path)
    {
        var assembly = System.Reflection.Assembly.LoadFrom(Path.GetFullPath(path));
        using var bridge = new AdvancedAIFramework.Compat.Pfo.LiveQueries(assembly);
        var request = new NavigationRequest(new(new(12,24),new(12,24),default,12,0,true,true,false,true,true,32,"human"),
            new(5,10),new(15,10));
        var grounded = bridge.Input(request with { GroundedHullId = 42 });
        var property = grounded.GetType().GetProperty("GroundedHullId") ?? throw new MissingMemberException("GroundedHullId");
        Check(property.GetValue(grounded) is ushort id && id == 42,"PFO grounded hull");
        Check(property.GetValue(bridge.Input(request)) == null,"PFO no contact");
        Console.WriteLine("PASS PFO grounded hull and absent contact");
    }

    static void Main(string[] args)
    {
        if (args is ["--pfo",var path]) PfoBridge(path);
        CheckPerception();
        CustomExtensions();
        LadderRenewal();
        InputResources();
        MeleeSelection();
        AimAlignment();
        Control();
        History();
        Faults();
        Services();
        Queues();
        InferenceHandoff();
        InferencePriority();
        NearExpiry(MissingMemberPolicy.RequireAll);
        NearExpiry(MissingMemberPolicy.Independent);
        Inference(false);
        Inference(true);
        BatchReuse();
        Groups(MissingMemberPolicy.Independent);
        Groups(MissingMemberPolicy.RequireAll);
        foreach (var policy in new[]{MissingMemberPolicy.RequireAll, MissingMemberPolicy.Independent})
            foreach (string fault in new[]{"reject", "commit", "stage"}) FailedPlan(policy, fault);
        Console.WriteLine($"PASS {checks} checks: events, passage occupancy, group dependencies and authority");
    }

    sealed class Member : IAgent<int,int>, ISimulationAgent, IGroupActionValidator<int>, IStagedAction<int>
    {
        public bool Active, Allowed = true, Reject;
        public int Executions;
        public double Deadline;
        public bool Stage(GroupAction<int> assignment, double expires)
        {
            if (Reject) return false;
            Deadline = expires;
            Active = true;
            return true;
        }
        public bool StillAuthorized(GroupAction<int> assignment) => Allowed;
        public bool CanExecute(GroupAction<int> action) => Allowed;
        public bool IsValid => true;
        public int Observe() => 1;
        public void OnAttached(AgentContext context) { }
        public void ApplyAction(int action) => Active = true;
        public void OnActionInvalidated() => Active = false;
        public void OnSimulationStep(float dt) { Executions++; }
        public void OnDetached(AgentStopReason reason) => Active = false;
    }

    sealed class Master : IGroupAgent<int,int,int>, IGroupPolicy<int,int,int>, ILocalGroupRecovery
    {
        public string? Fault;
        public bool Checked, Released;
        public ImmutableArray<GroupMemberKey> Lost = [];
        public void OnActionsRevoked(long decision,ImmutableArray<GroupMemberKey> affected,GroupInvalidation reason)
            => Lost = affected;
        public bool IsValid => true;
        public long ResourceVersion => 1;
        public void OnAttached(GroupContext context) { }
        public int Observe() => 1;
        public void OnPlanCommitted(GroupPlan<int> plan)
        {
            if (Fault=="commit") throw new InvalidOperationException("Injected commit failure");
        }
        public bool ValidatePlan(GroupSnapshot<int,int> snapshot,GroupPlan<int> plan)
        {
            Checked = true;
            return Fault != "reject";
        }
        public void OnPlanInvalidated(long id,GroupInvalidation reason) => Released = true;
        public void OnDetached(AgentStopReason reason) { }
        public ValueTask<GroupPlan<int>> DecideGroupAsync(GroupSnapshot<int,int> input,CancellationToken token)
        {
            var m = input.Members;
            if (Fault=="late") return ValueTask.FromResult(new GroupPlan<int>(input.Frame,[new(m[0].Key,1,"desk")]));
            return ValueTask.FromResult(new GroupPlan<int>(input.Frame,[
                new(m[0].Key,1),
                new(m[1].Key,1) { DependsOn=[m[0].Key], SharedResource="pair" },
                new(m[2].Key,1) { SharedResource="pair" },new(m[3].Key,1)]) { ExpiresAt = input.Frame.SimulationTime + .4 });
        }
    }
}

static class RuntimeReferences
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Register()
    {
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context,name) =>
        {
            string path = Path.Combine(AppContext.BaseDirectory,name.Name+".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
    }
}
