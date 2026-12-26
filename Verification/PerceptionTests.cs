using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Navigation;
using AdvancedAIFramework.Perception;
using PolicyProbe;

static partial class Program
{
    private sealed record ExplicitOrders(ImmutableArray<TeamTask> Tasks) : ITeamOrders
    {
        public long Lease(string name) => 4;
    }

    private static ControlSnapshot Capture(Inbox inbox, long id = 12)
    {
        var (delta, through, pending) = inbox.Read();
        var frame = new ObservationFrame(new(1,id,1),30,.5,new(default,true,false,false,0,false,false,[]),
            [new(Feature.FixedEquipment,"own","statusmonitor",default)],[],[],[],delta,default,[],null);
        return new ControlSnapshot(default,1,default,.5,default,[],default,default)
            { Delivery=new(frame,inbox,through,[],pending) };
    }

    private static void CheckPerception()
    {
        int start = checks;
        Check(CharacterPolicies.IsIsolated(typeof(Recorder)), "real policy references");
        Check(!CharacterPolicies.IsIsolated(typeof(Program)), "host prohibited");
        Check(typeof(ObservationFrame).Assembly.GetReferencedAssemblies().All(a =>
            a.Name!.StartsWith("System.",StringComparison.Ordinal)), "contract dependencies");
        Check(!typeof(Contact).GetProperties().Any(p=>p.Name is "Id" or "EntityId" or "Faction" or "Name"), "anonymous");
        var sight = new VisionSettings(100,90);
        Check(sight.Includes(new(90,0),1) && !sight.Includes(new(90,0),-1), "facing");
        Check(!sight.Includes(new(101,0),1) && !sight.Includes(new(10,11),1), "range angle");
        Check(sight.Includes(new(-10,10),-1) && sight.Windows && !sight.Includes(new(float.NaN,0),1), "boundary");
        var everyStep = sight with { Period=1 };
        Check(Enumerable.Range(1,32).All(id => everyStep.Discover(999,id)), "period one discovers immediately");
        Check(Enumerable.Range(1,32).All(id => Enumerable.Range(7,3).Count(step=>sight.Discover(step,id))==1),
            "every observer discovers once in each rolling period");
        Check(Enumerable.Range(7,3).All(step => Enumerable.Range(1,32).Count(id=>sight.Discover(step,id)) is 10 or 11),
            "spread simultaneous bindings over sight phases");
        Check(sight.Review(8,7,true) && !sight.Review(8,8,true) && !sight.Review(9,8,false) &&
            sight.Review(11,8,false), "fresh decisions count toward periodic review");
        long lastReview=-1;
        int reviews=0, discoveries=0;
        for (long step=0;step<600;step++)
        {
            if (sight.Discover(step,1)) discoveries++;
            if (sight.Review(step,lastReview,step%6==0)) { lastReview=step; reviews++; }
            if (step%6==0 && lastReview!=step) throw new Exception("stale delivery");
        }
        Check(reviews==200 && discoveries==200, "off-phase discovery never doubles tracking work");
        bool ok = true;
        for (int i=0;i<400;i++)
        {
            var p = new Vector2(i+3,2*i-10);
            var noise = Senses.Locate(default,p,p.Length(),1000,SoundClass.Unknown);
            ok &= Vector2.Distance(p,noise.Estimate)<=noise.ErrorRadius &&
                noise == Senses.Locate(default,p,p.Length(),1000,SoundClass.Unknown) &&
                Vector2.Distance(p,Senses.HeatSpot(p))<=23;
        }
        Check(ok,"acoustic and thermal error bounds");
        var sound = Senses.Locate(default,new(231,12),345,700,SoundClass.Gunshot);
        Check(sound.Estimate != new Vector2(231,12) && sound.ErrorRadius>0,"coarse sound");
        EventScope scope = new(1,12,1);
        var a=new Inbox(2);
        var b=new Inbox(2);
        a.Add(new(0,9,.15,Change.Sound,Source.Hearing,Sound:sound));
        var s=Capture(a);
        var recorder=new Recorder();
        var single=new AdvancedAIFramework.Perception.Single(recorder);
        var batch=new Batch(recorder);
        var team=new Team(recorder).For<ExplicitOrders>();
        Check(ReferenceEquals(((IRestricted)team).PolicyIdentity,((IRestricted)batch).PolicyIdentity),
            "shared policy identity across adapters");
        var cancelled=new CancellationToken(true);
        var group=new GroupSnapshot<ExplicitOrders,ControlSnapshot>(default,new([]),
            [new(new(12,1),1,s),new(new(13,1),1,Capture(b,13))]);
        group=group with { Orders=FrozenOrders.Capture(group.Global) };
        foreach (var attempt in new Action[] {
            ()=>single.DecideAsync(s,cancelled).GetAwaiter().GetResult(),
            ()=>batch.DecideBatchAsync([s],cancelled).GetAwaiter().GetResult(),
            ()=>team.DecideGroupAsync(group,cancelled).GetAwaiter().GetResult() })
        {
            try { attempt(); throw new Exception("lost cancellation"); }
            catch (OperationCanceledException) { }
            Check(a.Read().Delta.Events.Length==1 && recorder.Frames.IsEmpty,"cancel before invocation");
        }
        var hidden=s with { Combat=new(CombatSource.Policy,42,CombatStatus.Ended,CombatReason.InvalidTarget,733,2,3,10),
            Movement=new(7,default,new(100,90),false,false,45,44,55,"private"),
            LastTerminal=new(CombatSource.Policy,43,CombatStatus.Deferred,CombatReason.Occluded,565,2,3,10) };
        var normal=s.Delivery!.Frame;
        single.DecideAsync(hidden,default).GetAwaiter().GetResult();
        Check(recorder.Frames.TryDequeue(out var delivered) && delivered==normal &&
            delivered.Sounds.IsEmpty && delivered.Delta.Events.Single().Time==.15 &&
            delivered.Delta.Events.Single().Sound==sound,"hidden pair and short noise");
        Check(a.Read().Delta.Events.IsEmpty,"ack upon invocation");
        for (int i=1;i<=4;i++) a.Add(new(0,10+i,.2,Change.Order,Source.Command,Order:new("find","Alice")));
        var retry=Capture(a);
        var page=retry.Delivery!.Frame.Delta;
        Check(page.MissingFrom==2 && page.MissingThrough==3 && page.Events[0].Sequence==4,"overflow");
        Check(page.Events[0].Order!.Value.ReportedPosition==null,"no subject lookup");
        a.Add(new(0,17,.25,Change.Reading,Source.Monitor,Reading:new(Source.Monitor,"room","water","19",17)));
        batch.DecideBatchAsync([retry,Capture(b,13)],default).GetAwaiter().GetResult();
        var frames=recorder.Frames.ToArray();
        Check(recorder.BatchCalls==1 && frames.Length==2 && frames[1].Delta.Events.IsEmpty &&
            frames[1].Scope.Binding==13 && frames[0].Delta==page, "independent batch");
        recorder.Frames.Clear();
        group=group with { Members=[new(new(12,1),2,Capture(a)),new(new(13,1),2,Capture(b,13))] };
        team.DecideGroupAsync(group,default).GetAwaiter().GetResult();
        frames=recorder.Frames.ToArray();
        Check(recorder.TeamCalls==1 && frames[0].Delta.Events.Single().Reading?.Value=="19" &&
            frames[1].Delta.Events.IsEmpty,"team scope");
        var burst = new Inbox(2);
        for (int i=0; i<4; i++) burst.Add(new(0,i,0,Change.Sound,Source.Hearing,Sound:sound));
        burst.ReserveReadings(1114);
        for (int i=0; i<1114; i++) burst.Add(new(0,i,0,Change.Reading,Source.Monitor));
        var expanded=burst.Read();
        Check(expanded.Delta is { MissingFrom:1, MissingThrough:2 } && expanded.Delta.Events.Length==1116 &&
            expanded.Delta.Events[0].Sequence==3 && expanded.Delta.Events[^1].Sequence==1118,
            "batch growth retains the prior gap and the full new monitor");
        burst.Acknowledge(expanded.Through);
        burst.ReserveReadings(int.MaxValue);
        for (int i=0; i<2100; i++) burst.Add(new(0,i,0,Change.Sound,Source.Hearing,Sound:sound));
        var wrapped=burst.Read();
        Check(wrapped.Delta is { MissingFrom:1119, MissingThrough:1170 } && wrapped.Delta.Events.Length==2048 &&
            wrapped.Delta.Events.Select((e,i)=>e.Sequence==1171+i).All(v=>v) &&
            expanded.Delta.Events[0].Sequence==3, "bounded wrapped page remains immutable");
        var grouped = new Inbox();
        var levels = Enumerable.Range(0,1114)
            .Select(i=>new AdvancedAIFramework.Contracts.Reading(Source.Monitor,"annex "+i,"oxygen","75",21)).ToImmutableArray();
        grouped.Add(new(0,20,.4,Change.Sound,Source.Hearing,Sound:sound));
        grouped.AddReadings(21,.5,levels);
        grouped.Add(new(0,22,.6,Change.Order,Source.Command,Order:new("stay")));
        var frozen=Capture(grouped);
        try { single.DecideAsync(frozen,cancelled).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) {}
        var pendingPage=Capture(grouped);
        grouped.AddReadings(23,.7,levels);
        var fullPage=pendingPage.Delivery!.Receive().Delta;
        Check(fullPage.Events.Length==1116 && fullPage.Events[0].Sound==sound &&
            fullPage.Events[1].Reading==levels[0] && fullPage.Events[^1].Order?.Instruction=="stay" &&
            fullPage.Events[^2].Sequence==1115 && fullPage.Events[^2].Time==.5, "mixed batch, cancellation and later writes");
        var later=Capture(grouped).Delivery!.Receive().Delta;
        Check(later.Events.Length==1114 && later.Events[0].Sequence==1117 && later.Events[0].Step==23 &&
            later.Events[0].Reading?.Step==21 && later.MissingFrom==null, "batch retains original reading step");
        var partial=new Inbox();
        partial.AddReadings(21,.5,levels);
        partial.AddReadings(22,.6,levels);
        var clipped=Capture(partial).Delivery!.Receive().Delta;
        Check(clipped is { MissingFrom:1,MissingThrough:180 } && clipped.Events.Length==2048 &&
            clipped.Events[0].Reading==levels[180] && clipped.Events[^1].Sequence==2228 &&
            clipped.Events[^1].Step==22 && Capture(partial).Delivery!.Receive().Delta.Events.IsEmpty,
            "logical capacity clips inside the first segment");
        partial.AddReadings(23,.7,levels.AddRange(levels));
        var oversized=Capture(partial).Delivery!.Receive().Delta;
        Check(oversized is { MissingFrom:2229,MissingThrough:2408 } && oversized.Events[0].Reading==levels[180] &&
            oversized.Events[^1].Sequence==4456,"single oversized instrument batch");
        CheckSharedReadings(levels,sound);
        CheckDisplayChanges();
        a.Acknowledge(1);
        Check(a.Read().Delta.Events.IsEmpty && new Inbox().Read().Through==0,"stale ack and episode");
        var key=new ContactKey(Guid.NewGuid());
        var grant=new Grant(key,new(scope,42,1),SensorKind.Thermal);
        var action=new ActionIntent(Movement.Stop,Fire:new(Attack.Once,1,key,true));
        Check(s.Delivery.Translate(s,action).Request==null,"foreign or expired key");
        foreach (var kind in new[] { Attack.Once, Attack.Engage, Attack.Reload, Attack.Resupply })
        {
            var intent = new ActionIntent(Movement.Navigate,Fire:new(kind,1,Direction:Vector2.UnitX,Distance:90));
            var original = s.Delivery.Translate(s,intent).Request!.Value;
            var ledger = new CombatLedger();
            ledger.Submit(original,1,.5);
            ledger.End();
            var terminalFrame = s with { SimulationTime=4, LastRequest=(ledger.Last.Sequence,ledger.Last.ExpiresAt) };
            var repeated = s.Delivery.Translate(terminalFrame,intent).Request!.Value;
            Check(ledger.Accepts(repeated) && repeated==original, "terminal acknowledgement "+kind);
            ledger.Submit(repeated,6,4);
            Check(!ledger.Active && !ledger.Begin(42,4), "terminal request cannot restart "+kind);
            var next = s.Delivery.Translate(terminalFrame,intent with { Fire=intent.Fire with { Sequence=2 } }).Request!.Value;
            Check(next.ExpiresAt==6.5 && ledger.Accepts(next), "fresh request expiry "+kind);
        }
        var authorized=s.Delivery with { Grants=[grant] };
        Check(authorized.Translate(s,action).Request is { Authorization:var auth,AllowedSensors:SensorKind.Thermal }
            && auth==key,"thermal grant");
        Check(s.Delivery.Translate(s,new(Movement.Stop,Inspect:new(0,1,"signal_out"))).Inspect?.MapIndex==0,"map focus");
        try { s.Delivery.Translate(s,new(Movement.Stop,Inspect:new(1,1))); throw new Exception("invalid index"); }
        catch (InvalidOperationException) { Check(true,"reject unknown instrument"); }
        try { single.DecideAsync(default,default).GetAwaiter().GetResult(); throw new Exception("missing delivery"); }
        catch (InvalidOperationException) { Check(true,"no raw fallback"); }
        Console.WriteLine($"PASS perception checks={checks-start}");
        if (Environment.GetEnvironmentVariable("AAF_BENCH_PERCEPTION")=="1") BenchmarkDelivery();
    }

    private static void CheckSharedReadings(ImmutableArray<AdvancedAIFramework.Contracts.Reading> levels,Noise sound)
    {
        var item=new ObservationEvent(1,2,.5,Change.Sound,Source.Hearing,
            new Contact(new(Guid.NewGuid()),Source.Vision,default,0,2),sound,levels[0],new("move"),new(3,Outcome.Active));
        var edited=item with { Sequence=7, Sound=null, Reading=levels[1] };
        Check(edited.Sound==null && edited.Reading==levels[1] && item.Sound==sound &&
            item==(edited with { Sequence=1, Sound=sound, Reading=levels[0] }) &&
            item.GetHashCode()==(item with { Reading=levels[0] }).GetHashCode(),"payload value semantics and init");
        Check(System.Runtime.CompilerServices.Unsafe.SizeOf<ObservationEvent>()<=72,"compact event array element");
        var batch=new Inbox.ReadingBatch(levels);
        var boxes=Enumerable.Range(0,32).Select(_=>new Inbox()).ToArray();
        var frozen=new ControlSnapshot[boxes.Length];
        for (int i=0;i<boxes.Length;i++)
        {
            for (int j=0;j<i;j++) boxes[i].Add(new(0,j,0,Change.Order,Source.Command,Order:new(i.ToString())));
            boxes[i].AddReadings(40+i,i+.5,batch);
            frozen[i]=Capture(boxes[i],i+1);
            boxes[i].Add(new(0,100,1,Change.Sound,Source.Hearing,Sound:sound));
        }
        var pages=new EventDelta[boxes.Length];
        Parallel.For(0,boxes.Length,i=>pages[i]=frozen[i].Delivery!.Receive().Delta);
        Check(pages.Select((p,i)=>p.Events.Length==levels.Length+i && p.Events.Take(i).All(e=>e.Order?.Instruction==i.ToString())
            && p.Events.Skip(i).Select((e,j)=>e.Sequence==i+j+1 && e.Step==40+i && e.Time==i+.5 &&
                e.Reading==levels[j] && e.Order==null && e.Sound==null).All(v=>v)).All(v=>v),
            "concurrent shared readings keep private event sequences, timestamps and orders");
        Check(boxes.All(b=>b.Read().Delta.Events.Single().Sound==sound),"independent acknowledgement after shared expansion");
    }

    private static void CheckDisplayChanges()
    {
        var changes=new CharacterAgent.DisplayChanges();
        var rng=new Random(717);
        var old=new CharacterAgent.DisplayFrame([], -1);
        ImmutableArray<AdvancedAIFramework.Contracts.Reading> previous=[];
        bool same=true, frozen=true;
        for (int step=0;step<180;step++)
        {
            int rooms=step%17==0 ? 0 : 32+step/11;
            var states=ImmutableArray.CreateBuilder<CharacterAgent.RoomStatus>(rooms);
            var values=ImmutableArray.CreateBuilder<AdvancedAIFramework.Contracts.Reading>(rooms*2);
            for (int i=0;i<rooms;i++)
            {
                string label=(i%(step%8<4 ? 64 : 7)).ToString();
                int oxygen=rng.Next(4), water=rng.Next(4);
                states.Add(new(label,oxygen,water));
                values.Add(new(Source.Monitor,label,"oxygen",oxygen.ToString(),step));
                values.Add(new(Source.Monitor,label,"water",water.ToString(),step));
            }
            var next=new CharacterAgent.DisplayFrame(states.MoveToImmutable(),step);
            changes.Compare(old,next);
            var set=previous.Select(r=>r with { Step=0 }).ToHashSet();
            var expected=values.Where(r=>!set.Contains(r with { Step=0 }));
            same &= (changes.All ? next.Values : changes.Select(next)).SequenceEqual(expected);
            frozen &= old.Values.SequenceEqual(previous) && old.Values==old.Values;
            previous=values.MoveToImmutable();
            old=next;
        }
        Check(frozen,"deferred display preserves the sampled revision, timestamp and immutable array");
        var current=Enumerable.Range(0,old.Count).Select(i=>old.Room(i)).ToList();
        var later=old.Freeze(current,999,int.MaxValue,-1);
        changes.Compare(old,later);
        Check(changes.Indices.Count==0 && later.Values.SequenceEqual(previous.Select(r=>r with { Step=999 })) &&
            old.Values.SequenceEqual(previous),"same values on a later step produce fresh readings without new events");
        current[0]=new("different",40,51);
        var another=old.Freeze(current,999,0,0);
        Check(another.Values[0].Device=="different" && later.Values[0].Device==previous[0].Device,
            "same step display revisions cannot overwrite another operator's sample");
        Check(same,"display changes match set semantics through duplicate labels, rename, growth and removal");
        var sparse=another;
        var frozenFrames=new List<(CharacterAgent.DisplayFrame Frame,CharacterAgent.RoomStatus[] Values)>();
        for (int i=0;i<100;i++)
        {
            if (i%19==0) current.Add(new("added",1,2));
            if (i%23==0) current.RemoveAt(current.Count-1);
            int at=i%11==0 ? current.Count-1 : i%7;
            current[at]=new("room"+at,i,100-i);
            sparse=sparse.Freeze(current,1000+i,at,at);
            frozenFrames.Add((sparse,current.ToArray()));
            sparse=sparse.Freeze(current,1001+i,int.MaxValue,-1);
        }
        Check(frozenFrames.All(x=>x.Frame.Count==x.Values.Length &&
            x.Values.Select((value,i)=>x.Frame.Room(i)==value).All(match=>match)),
            "sparse display revisions preserve old values across resizing, rebasing and unchanged samples");
    }

    private static void BenchmarkDelivery()
    {
        foreach (int count in new[] {1,8,32})
        {
            var sources=Enumerable.Range(1,count).Select(_=>new Inbox()).ToArray();
            var receiver=new Recorder();
            var batch=new Batch(receiver);
            var packets=new ControlSnapshot[count];
            var elapsed=new double[1000];
            long bytes=0;
            for(int i=-200;i<elapsed.Length;i++)
            {
                long allocation=GC.GetAllocatedBytesForCurrentThread();
                long start=Stopwatch.GetTimestamp();
                for(int j=0;j<count;j++)
                {
                    sources[j].Add(new(0,i,.2,Change.Sound,Source.Hearing,Sound:new()));
                    packets[j]=Capture(sources[j],j+1);
                }
                batch.DecideBatchAsync(packets,default).GetAwaiter().GetResult();
                while (receiver.Frames.TryDequeue(out _)) {}
                if (i<0) continue;
                elapsed[i]=Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                bytes+=GC.GetAllocatedBytesForCurrentThread()-allocation;
            }
            Array.Sort(elapsed);
            Console.WriteLine($"delivery only members={count} median={elapsed[499]}us p95={elapsed[949]}us p99={elapsed[989]}us B/member={bytes/count/elapsed.Length}");
        }
    }
}
