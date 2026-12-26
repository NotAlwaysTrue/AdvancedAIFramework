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
        foreach (float angle in new[]{1f,90f,150f,180f,270f,359.9f,360f})
        {
            var settings=sight with { Angle=angle };
            var cone=new VisionSettings.Cone(settings);
            bool equal=true;
            for (int i=-360;i<=360;i++)
            {
                float radians=i*MathF.PI/360;
                var d=new Vector2(MathF.Cos(radians),MathF.Sin(radians))*(i%3==0 ? 101 : 80);
                float facing=i%2==0 ? 1 : -1;
                bool reference=d.LengthSquared()<=10000 && (angle==360 ||
                    d.X*MathF.Sign(facing)>=d.Length()*MathF.Cos(angle*MathF.PI/360)-.0001f);
                equal &= cone.Includes(d,facing)==reference;
            }
            Check(equal,"cached cone matches original distance and angle test");
        }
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
        foreach (int sectors in new[]{8,16})
        {
            bool same=true;
            float slice=MathF.Tau/sectors;
            for (int i=-512;i<=512;i++)
            {
                float radians=i*MathF.PI/512;
                var p=new Vector2(MathF.Cos(radians),MathF.Sin(radians));
                float quantized=MathF.Round(MathF.Atan2(p.Y,p.X)/slice)*slice;
                var reference=new Vector2(MathF.Cos(quantized),MathF.Sin(quantized));
                var actual=Senses.Locate(default,p,sectors==8 ? 501 : 500,1000,SoundClass.Unknown);
                same &= actual.Bearing==reference;
            }
            Check(same,"precomputed near and far bearings match signed angle quantization");
        }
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
        var streamed=new List<ObservationEvent>();
        foreach (var e in clipped) streamed.Add(e);
        Check(streamed.SequenceEqual(clipped.Events) && streamed[933].Step==21 && streamed[934].Step==22,
            "streaming preserves partial first segment and following timestamps");
        Check(clipped is { MissingFrom:1,MissingThrough:180 } && clipped.Events.Length==2048 &&
            clipped.Events[0].Reading==levels[180] && clipped.Events[^1].Sequence==2228 &&
            clipped.Events[^1].Step==22 && Capture(partial).Delivery!.Receive().Delta.Events.IsEmpty,
            "logical capacity clips inside the first segment");
        partial.AddReadings(23,.7,levels.AddRange(levels));
        var oversized=Capture(partial).Delivery!.Receive().Delta;
        Check(oversized is { MissingFrom:2229,MissingThrough:2408 } && oversized.Events[0].Reading==levels[180] &&
            oversized.Events[^1].Sequence==4456,"single oversized instrument batch");
        CheckSharedReadings(levels,sound);
        CheckSoundBursts(sound);
        CheckDisplayChanges();
        CheckDisplayDelivery();
        CheckQueuedPolicy();
        var prior=a.Read();
        CheckJitWarmup();
        var after=a.Read();
        Check(prior.Through==after.Through && prior.Delta.Events.SequenceEqual(after.Delta.Events),
            "JIT warmup is isolated from the active observer");
        if (Environment.GetEnvironmentVariable("AAF_BENCH_PERCEPTION")=="1") MeasureDisplayWave(sound);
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
        static long Sum(EventDelta page)
        {
            long value=0;
            foreach (var e in page) value+=e.Sequence;
            return value;
        }
        long sum=Sum(pages[0]);
        long start=GC.GetAllocatedBytesForCurrentThread();
        foreach (var page in pages) sum+=Sum(page);
        Check(GC.GetAllocatedBytesForCurrentThread()==start && sum>0,"direct event traversal is allocation free");
        var concurrent=new ImmutableArray<ObservationEvent>[32];
        Parallel.For(0,concurrent.Length,i=>concurrent[i]=pages[1].Events);
        var (array,from,through)=pages[1];
        var reset=pages[1] with { Events=[] };
        Check(concurrent.All(a=>a==array) && pages[1]==new EventDelta(array,from,through) &&
            Sum(reset)==0 && Sum(pages[1])==(long)array.Length*(array.Length+1)/2,
            "materialization preserves publication, deconstruction and record update");
        foreach (var page in pages)
        {
            int index=0;
            bool equal=true;
            foreach (var e in page) equal &= e==page.Events[index++];
            Check(equal && index==page.Events.Length,"mixed event stream differs from array");
        }
        if (Environment.GetEnvironmentVariable("AAF_BENCH_PERCEPTION")=="1")
        {
            long directBytes=0,directSum=0;
            foreach (bool flatten in new[]{false,true})
            {
                sum=0;
                long before=GC.GetAllocatedBytesForCurrentThread();
                for(int j=0;j<32;j++)
                foreach (var job in frozen)
                {
                    var delta=job.Delivery!.Batch!.Expand(job.Delivery.Frame.Delta);
                    if (flatten) _=delta.Events;
                    sum+=Sum(delta);
                }
                long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
                if (!flatten) (directBytes,directSum)=(bytes,sum);
                else Check(directSum==sum && directBytes<bytes/4,"shared delivery avoids per-recipient event arrays");
                Console.WriteLine($"shared events members=32 legacy={flatten} bytes/wave={bytes/32} sum={sum}");
            }
        }
        Check(pages.Select((p,i)=>p.Events.Length==levels.Length+i && p.Events.Take(i).All(e=>e.Order?.Instruction==i.ToString())
            && p.Events.Skip(i).Select((e,j)=>e.Sequence==i+j+1 && e.Step==40+i && e.Time==i+.5 &&
                e.Reading==levels[j] && e.Order==null && e.Sound==null).All(v=>v)).All(v=>v),
            "concurrent shared readings keep private event sequences, timestamps and orders");
        Check(boxes.All(b=>b.Read().Delta.Events.Single().Sound==sound),"independent acknowledgement after shared expansion");

        // Share one template across different cursor positions. The frozen
        // segments must remain usable when newer captures evict the queue.
        var shortBatch=new Inbox.ReadingBatch(levels.Slice(0,6));
        var cursor=new Inbox();
        cursor.AddReadings(8,.1,shortBatch);
        cursor.Add(new(0,9,.2,Change.Order,Source.Command,Order:new("hold")));
        cursor.AddReadings(10,.3,shortBatch);
        var all=Capture(cursor).Delivery!;
        cursor.Acknowledge(3);
        var suffix=Capture(cursor).Delivery!;
        for (int i=0;i<300;i++) cursor.Add(new(0,11,.4,Change.Sound,Source.Hearing,Sound:sound));
        var retry=new EventDelta[64];
        Parallel.For(0,retry.Length,i=>retry[i]=(i%2==0 ? all : suffix).Receive().Delta);
        Check(retry.Select((page,i)=>page.Events.Length==(i%2==0 ? 13 : 10) &&
            page.Events[0].Sequence==(i%2==0 ? 1 : 4) && page.Events[^7].Order?.Instruction=="hold" &&
            page.Events[^6].Reading==levels[0] && page.Events[^6].Time==.3 &&
            page.Events[^1].Sequence==13 && page.Events[^1].Reading==levels[5]).All(x=>x),
            "simultaneous replay preserves independent clipped ranges and short mixed tails");
        Check(cursor.Read().Delta is { MissingFrom:14,MissingThrough:57 },
            "stale concurrent delivery cannot acknowledge later events");

        // After priming a shared template, delivery may allocate its page
        // header, but must not duplicate a variable-length segment array.
        static long ExpansionBytes(Delivery job)
        {
            long before=GC.GetAllocatedBytesForCurrentThread();
            long total=0;
            for (int i=0;i<128;i++) total+=Sum(job.Batch!.Expand(job.Frame.Delta));
            long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
            if (total==0) throw new Exception("Empty allocation fixture");
            return bytes;
        }
        long one=ExpansionBytes(frozen[0].Delivery!);
        long many=ExpansionBytes(frozen[^1].Delivery!);
        Check(many<=128*192 && one<=128*192,"delivery allocation stays bounded for 1 and 32 segments");
    }

    private static void CheckSoundBursts(Noise sample)
    {
        var compact=new Inbox(5);
        var flat=new Inbox(5);
        void Sound(long step,double time,int i)
        {
            var noise=sample with { Strength=i, Category=(SoundClass)(i%3) };
            compact.AddSound(step,time,noise);
            flat.Add(new(0,step,time,Change.Sound,Source.Hearing,Sound:noise));
        }
        for (int i=0;i<9;i++) Sound(1,.1,i);
        // An older overflow stays lost when the first monitor increases capacity.
        compact.ReserveReadings(1114);
        flat.ReserveReadings(1114);
        Sound(1,.1,9);
        var retained=Capture(compact).Delivery!;
        var expected=Capture(flat).Delivery!.Receive().Delta;
        Check(expected.MissingThrough==4 && expected.Events.Length==6,
            "reference burst crosses capacity change");
        compact.Acknowledge(6);
        var partial=Capture(compact).Delivery!.Receive().Delta;
        Check(partial.Events.SequenceEqual(expected.Events.Skip(2)) && partial.MissingFrom==null,
            "cursor can clip a sound burst without a new gap");
        for (int i=0;i<70;i++) Sound(2,.2,i);
        Sound(2,.3,71);
        Sound(3,.3,72);
        var mixed=ImmutableArray.Create(new AdvancedAIFramework.Contracts.Reading(Source.Water,"A","level","25",5),
            new AdvancedAIFramework.Contracts.Reading(Source.Oxygen,"B","oxygen","63",6));
        foreach (var box in new[]{compact,flat})
        {
            box.AddReadings(4,.4,mixed);
            box.Add(new(0,5,.5,Change.Order,Source.Command,Order:new("wait")));
        }
        for (int i=0;i<8;i++) Sound(5,.5,i);
        var delta=Capture(compact).Delivery!.Receive().Delta;
        var reference=Capture(flat).Delivery!.Receive().Delta;
        var ordered=new List<ObservationEvent>();
        foreach (var value in delta) ordered.Add(value);
        Check(ordered.SequenceEqual(reference.Events) && delta.Events.SequenceEqual(ordered) &&
            ordered[72]==new ObservationEvent(83,4,.4,Change.Reading,Source.Water,Reading:mixed[0]) &&
            ordered[73].Source==Source.Oxygen && ordered[73].Reading==mixed[1] &&
            (ordered[72] with { Reading=null }).Reading==null &&
            (ordered[72] with { Order=new("test") }).Reading==mixed[0],
            "mixed readings retain value equality and distinct sources after consecutive salvos");
        for (int i=0;i<2500;i++) Sound(12,.9,i);
        var clipped=Capture(compact).Delivery!.Receive().Delta;
        var flatClipped=Capture(flat).Delivery!.Receive().Delta;
        Check(clipped.Events.SequenceEqual(flatClipped.Events) && clipped.MissingFrom==flatClipped.MissingFrom &&
            clipped.MissingThrough==flatClipped.MissingThrough && clipped.Events.Length==2048,
            "overflow can clip inside a retained burst");
        var retries=new EventDelta[32];
        Parallel.For(0,retries.Length,i=>retries[i]=retained.Receive().Delta);
        Check(retries.All(r=>r.Events.SequenceEqual(expected.Events) && r.MissingFrom==1 && r.MissingThrough==4)
            && compact.Read().Delta.Events.IsEmpty, "sound snapshots survive eviction, reuse and stale concurrent delivery");
    }

    // Freeze a burst and a first read together. Measure both sides of the
    // handoff, including the first shared template and all direct iterations.
    private static void MeasureDisplayWave(Noise sound)
    {
        var rooms=Enumerable.Range(0,557).Select(i=>new MonitorRow("room "+i,i%101,i%90)).ToImmutableArray();
        var boxes=Enumerable.Range(0,32).Select(_=>new Inbox()).ToArray();
        var jobs=new (EventDelta Delta,long Through,Inbox.Pending? Batch)[boxes.Length];
        long total=0,producer=0,consumer=0;
        for (int wave=-4;wave<32;wave++)
        {
            long start=GC.GetAllocatedBytesForCurrentThread();
            var display=new CharacterAgent.DisplayFrame(rooms,wave);
            var batch=new Inbox.ReadingBatch(display);
            for (int i=0;i<boxes.Length;i++)
            {
                var inbox=boxes[i];
                for (int j=0;j<16;j++)
                    inbox.AddSound(wave*2+j/8,wave,sound);
                inbox.AddReadings(wave,wave,batch);
                jobs[i]=inbox.Read();
            }
            long frozen=GC.GetAllocatedBytesForCurrentThread();
            for (int i=0;i<boxes.Length;i++)
            {
                var job=jobs[i];
                total+=display.Snapshot.Count;
                foreach (var e in job.Batch!.Expand(job.Delta)) total+=e.Sequence+e.Step;
                boxes[i].Acknowledge(job.Through);
            }
            long done=GC.GetAllocatedBytesForCurrentThread();
            if (wave<0) continue;
            producer+=frozen-start;
            consumer+=done-frozen;
        }
        Console.WriteLine($"first display members=32 producer={producer/32} consumer={consumer/32} sum={total}");
        Check(total==26497564416 && producer<=32*30000 && consumer<=32*130000,
            "32 first displays with two eight-shot bursts preserve totals within allocation bounds");
    }

    private sealed class DelayedBatch : IBatchCharacterPolicy
    {
        internal ImmutableArray<ObservationFrame> Seen;
        internal readonly TaskCompletionSource<ImmutableArray<ActionIntent>> Gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<ActionIntent> DecideAsync(ObservationFrame frame,CancellationToken token) =>
            throw new InvalidOperationException("expected a batch");
        public ValueTask<ImmutableArray<ActionIntent>> DecideBatchAsync(ImmutableArray<ObservationFrame> frames,CancellationToken token)
        {
            Seen=frames;
            return new(Gate.Task);
        }
    }

    private static void CheckJitWarmup()
    {
        static bool Finished(AdvancedAIFramework.Runtime.JitWarmup w) =>
            SpinWait.SpinUntil(()=>!w.Running,TimeSpan.FromSeconds(10));
        var directory=Directory.CreateTempSubdirectory("AAF-Jit-");
        try
        {
            var warnings=new List<string>();
            using var entered=new ManualResetEventSlim();
            using var release=new ManualResetEventSlim();
            int ran=0;
            var test=new AdvancedAIFramework.Runtime.JitWarmup(
                ()=>{ Interlocked.Increment(ref ran); entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); },
                ()=>Interlocked.Increment(ref ran));
            test.Start(directory.FullName,null,warnings.Add);
            Check(test.Enabled && entered.Wait(TimeSpan.FromSeconds(5)) && test.Running,"JIT defaults to background");
            test.Enable(true);
            test.Configure(false,warnings.Add);
            Check(!test.Enabled && test.Running && test.Status.Contains("stopping"),"JIT stop does not block");
            release.Set();
            Check(Finished(test) && ran==1,"stop before next JIT stage");
            var reload=new AdvancedAIFramework.Runtime.JitWarmup(()=>Interlocked.Increment(ref ran));
            reload.Start(directory.FullName,null,warnings.Add);
            Check(!reload.Enabled && !reload.Running && ran==1,"saved JIT off skips all stages");
            test.Configure(true,warnings.Add);
            Check(Finished(test) && ran==2 && test.Status.Contains("ready"),"JIT resumes once");
            test.Enable(true);
            Check(Finished(test) && ran==2 && warnings.Count==0,"JIT does not repeat");
            var off=new AdvancedAIFramework.Runtime.JitWarmup(()=>Interlocked.Increment(ref ran));
            off.Start(directory.FullName,"0",warnings.Add);
            Check(!off.Enabled && ran==2 && off.Status.Contains("environment"),"JIT override off");
            test.Configure(false,warnings.Add);
            var actual=new AdvancedAIFramework.Runtime.JitWarmup();
            actual.Start(directory.FullName,"1",warnings.Add);
            Check(Finished(actual) && actual.Status.Contains("ready stages=4/4"),"real JIT warmup "+actual.Status);
            var partial=new AdvancedAIFramework.Runtime.JitWarmup(()=>throw new NotSupportedException(),
                ()=>Interlocked.Increment(ref ran));
            partial.Start(directory.FullName,"true",warnings.Add);
            Check(Finished(partial) && partial.Status.Contains("partial") && ran==3,"optional JIT failure isolation");
            Check(AdvancedAIFramework.Runtime.JitWarmup.Parse(" ON ")==true &&
                AdvancedAIFramework.Runtime.JitWarmup.Parse("false")==false &&
                AdvancedAIFramework.Runtime.JitWarmup.Parse("invalid")==null,"JIT command options");
            var fallback=new AdvancedAIFramework.Runtime.JitWarmup(()=>Interlocked.Increment(ref ran));
            fallback.Start(directory.FullName,"invalid",warnings.Add);
            Check(!fallback.Enabled && ran==3 && warnings.Count==1,"invalid override uses saved JIT preference");
            var blocked=Path.Combine(directory.FullName,"not-a-directory");
            File.WriteAllText(blocked,"preserve");
            var session=new AdvancedAIFramework.Runtime.JitWarmup(()=>Interlocked.Increment(ref ran));
            session.Start(blocked,"0",warnings.Add);
            session.Configure(true,warnings.Add);
            Check(Finished(session) && session.Enabled && ran==4 && warnings.Count==2 &&
                File.ReadAllText(blocked)=="preserve","JIT save failure keeps in-session setting");
        }
        finally { directory.Delete(recursive:true); }
    }

    private static void CheckQueuedPolicy()
    {
        var inner=new DelayedBatch();
        var policy=new Batch(inner);
        var slots=Enumerable.Range(0,3).Select(i=>
            new AdvancedAIFramework.Scheduling.Request<ControlSnapshot,ControlIntent>(policy,1,1,TimeSpan.FromSeconds(1))
            { Observation=Capture(new(),i+1) with { Epoch=100+i } }).ToArray();
        slots[1].Cancel();
        var task=slots[0].Infer(slots,default);
        Check(!task.IsCompleted && inner.Seen.Length==2 && inner.Seen[1].Scope.Binding==3,
            "queued policy sees only live observations before await");
        slots[0].Cancel();
        inner.Gate.SetResult([new(Movement.Stop),new(Movement.Walk)]);
        task.GetAwaiter().GetResult();
        Check(slots[1].Action==default && slots[2].Action.Epoch==102 && slots[2].Action.Movement.Motion==Motion.Walk,
            "late cancellation never shifts siblings into another slot");
        slots[2].Observation=default;
        Check(inner.Seen[1].Scope.Binding==3,"retained public observations do not alias queue slots");
        var invalid=new DelayedBatch();
        invalid.Gate.SetResult([]);
        var r=new AdvancedAIFramework.Scheduling.Request<ControlSnapshot,ControlIntent>(new Batch(invalid),1,1,
            TimeSpan.FromSeconds(1)){Observation=Capture(new Inbox())};
        try { r.Infer([r],default).GetAwaiter().GetResult(); throw new Exception("missing size check"); }
        catch (InvalidOperationException) { Check(r.Action==default,"reject missing results before writes"); }
    }

    private static void CheckDisplayDelivery()
    {
        var rooms=Enumerable.Range(0,557).Select(i=>new MonitorRow("room "+i,i%101,i%90)).ToList();
        var original=new CharacterAgent.DisplayFrame([..rooms],31);
        var batch=new Inbox.ReadingBatch(original);
        var boxes=Enumerable.Range(0,32).Select(_=>new Inbox()).ToArray();
        var jobs=new Delivery[boxes.Length];
        for(int i=0;i<boxes.Length;i++)
        {
            boxes[i].AddReadings(31,.5,batch);
            jobs[i]=Capture(boxes[i],i+1).Delivery! with { Display=original };
        }
        rooms[0]=new("later",0,3);
        var later=original.Freeze(rooms,37,0,0);
        Check(jobs.All(j=>j.Frame.Readings.IsEmpty && j.Batch?.Count==1114),
            "pending direct display has only frozen room data and logical event count");
        var received=new ObservationFrame[boxes.Length];
        Parallel.For(0,jobs.Length,i=>received[i]=jobs[i].Receive());
        Check(received.All(f=>f.ReadingCount==1114 && f.ReadingAt(1113).Step==31 &&
            f.ReadingAt(0).Device=="room 0" && f.Display==original.Snapshot) && !original.Snapshot.Expanded,
            "count and individual samples never inflate a shared display");
        foreach(int bad in new[]{-1,1114})
        {
            try{received[0].ReadingAt(bad);throw new Exception("bad slot");}
            catch(IndexOutOfRangeException){Check(!original.Snapshot.Expanded,"index checked before conversion");}
        }
        var replacement=received[0] with { Readings=[new(Source.Monitor,"override","water","2",15)] };
        Check(replacement.ReadingCount==1 && replacement.ReadingAt(0).Step==15 && replacement.Display==null,
            "with replaces frozen monitor without retaining it");
        Parallel.For(0,received.Length,i=>{ _=received[i].Readings; });
        Check(received.Select((f,i)=>f.Scope.Binding==i+1 && f.Readings==received[0].Readings &&
            f.Readings.Length==1114 && f.Readings[0].Device=="room 0" && f.Delta.Events.Length==1114 &&
            f.Delta.Events.Select((e,j)=>e.Sequence==j+1 && e.Step==31 && e.Reading==f.Readings[j]).All(x=>x)).All(x=>x),
            "shared immutable display with observer-local sequence and full delta");
        var stable=Capture(boxes[0]).Delivery! with { Display=later };
        var one=stable.Receive();
        Check(one.ReadingAt(0).Device=="later" && one.ReadingAt(1).Value=="3" &&
            one.ReadingAt(2).Step==37 && !later.Snapshot.Expanded && received[0].ReadingAt(0).Device=="room 0",
            "an indexed patched revision retains its own sample step and cannot mutate a prior frame");
        Check(stable.Receive() is { Delta.Events.IsEmpty:true } frame && frame.Readings[0].Device=="later" &&
            frame.Readings.All(v=>v.Step==37),"delivery without pending events still publishes the right revision");
        Check(Capture(boxes[1]).Delivery!.Receive().Readings.IsEmpty,"off display never inherits previous readings");
        var giant=new CharacterAgent.DisplayFrame([..rooms,..rooms],50);
        boxes[2].AddReadings(50,.8,new Inbox.ReadingBatch(giant));
        var page=(Capture(boxes[2]).Delivery! with { Display=giant }).Receive();
        Check(page.Readings.Length==2228 && page.Delta is { MissingFrom:1115,MissingThrough:1294 } &&
            page.Delta.Events.Length==2048 && page.Delta.Events[0].Reading==page.Readings[180] &&
            page.Delta.Events[^1].Reading==page.Readings[^1],"large frozen display keeps full snapshot and bounded event tail");

        var changes=new CharacterAgent.DisplayChanges();
        changes.Compare(new([],0),original);
        changes.Compare(original,later);
        var compressed=new Inbox.ReadingBatch(changes.Select(later),37);
        boxes[3].AddReadings(44,1.25,compressed);
        var delayed=Capture(boxes[3]).Delivery!;
        changes.Compare(later,giant);
        var missed=delayed.Receive();
        Check(missed.Readings.IsEmpty && missed.Delta.Events.Length==2 &&
            missed.Delta.Events.Select((e,i)=>e.Step==44 && e.Time==1.25 &&
                e.Reading==later.At(i) && e.Reading?.Step==37).All(ok=>ok),
            "deferred monitor changes keep their own labels and sample steps after another revision");
        var largeChanges=new Inbox.ReadingBatch(Enumerable.Range(0,2228)
            .Select(i=>giant.Sample(i)).ToImmutableArray(),50);
        boxes[4].AddReadings(51,1.5,largeChanges);
        var suffix=Capture(boxes[4]).Delivery!.Receive().Delta;
        Check(suffix.Events.Length==2048 && suffix.MissingFrom==1115 && suffix.MissingThrough==1294 &&
            suffix.Events.Select((e,i)=>e.Step==51 && e.Reading==giant.At(180+i)).All(ok=>ok),
            "clipped numeric changes format only the retained slots");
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
            var states=ImmutableArray.CreateBuilder<MonitorRow>(rooms);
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
            same &= (changes.All ? next.Values.AsEnumerable() :
                changes.Select(next).Select(value=>value.ToReading(step))).SequenceEqual(expected);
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
        var ranged=new CharacterAgent.DisplayChanges();
        var reference=new CharacterAgent.DisplayChanges();
        var origin=new CharacterAgent.DisplayFrame([],0);
        var rows=Enumerable.Range(0,557).Select(i=>new MonitorRow(i.ToString(),0,0)).ToList();
        var initial=new CharacterAgent.DisplayFrame([..rows],1);
        ranged.Compare(origin,initial,int.MaxValue,-1);
        reference.Compare(origin,initial);
        bool equivalent=true;
        for (int tick=2;tick<=120;tick++)
        {
            int start=tick%9==0 ? 0 : rng.Next(rows.Count);
            int stop=Math.Min(start+tick%5,rows.Count-1);
            if (tick%19==0) rows.Add(new("annex",5,3));
            else if (tick%17==0) rows.RemoveAt(rows.Count-1);
            for (int j=start;j<=stop && j<rows.Count;j++)
                rows[j]=new(tick%9==0 ? "1" : j.ToString(),rng.Next(5),rng.Next(8));
            var frame=initial.Freeze(rows,tick,start,stop);
            ranged.Compare(initial,frame,start,stop);
            reference.Compare(initial,frame);
            equivalent &= ranged.All==reference.All && ranged.Select(frame).SequenceEqual(reference.Select(frame));
            initial=frame;
        }
        Check(equivalent,"bounded vs full display comparison across renames, duplicates and resizing");
        var sparse=another;
        var frozenFrames=new List<(CharacterAgent.DisplayFrame Frame,MonitorRow[] Values)>();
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
