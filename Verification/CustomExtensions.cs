using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AdvancedAIFramework.Navigation;
using Microsoft.Xna.Framework;
using Status = AdvancedAIFramework.Navigation.CustomDataStatus;

static partial class Program
{
    private sealed class Reading(Func<CustomDataValue> read) : CustomDataSource
    {
        public override CustomDataValue Read(in CustomDataContext context) => read();
    }

    private sealed class Device : ICustomActionProvider
    {
        public bool Validate(in CustomActionRequest r) => true;
        public ICustomActionExecution Create(in CustomActionRequest r) => throw new InvalidOperationException();
    }

    private static readonly CustomDataKey DataKey = new("example","scan",1);
    private static readonly CustomActionKey ActionKey = new("example","scan",1);
    private static readonly EventScope SampleScope = new(7,8,9);
    private static readonly CustomDataContext Frame = new(null!,SampleScope,10,4,90,3,null);
    private static readonly CustomActionId SampleId = new(new(ActionKey,1,SampleScope),10,1);
    private static CustomDataSnapshot Capture(params CustomDataKey[] keys)
    {
        Check(CustomDataSource.Capture([..keys],Frame,20,true,static ()=>true,out var snapshot),"capture");
        return snapshot;
    }

    private static void CustomExtensions()
    {
        int before = checks;
        var empty = default(ControlSnapshot);
        Check(empty.CustomActions.IsEmpty && empty.CustomData.GetStatus(DataKey)==Status.NotRequested &&
            !empty.CustomData.TryGetSignals(DataKey,out var values) && values.IsEmpty &&
            !empty.CustomData.TryGetText(DataKey,out var text) && text=="" &&
            !empty.CustomData.TryGetOrigin(DataKey,out var origin) && origin==default,"D-A01");
        static bool Throws(Action action)
        {
            try { action(); return false; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return true; }
        }
        foreach (var key in new CustomDataKey[]{default,new("","name",1),new("X","name",1),
            new("ok","!",1),new("ok","name",0),new(new string('a',65),"n",1)})
            Check(Throws(()=>CustomDataSource.Register(key,new Reading(()=>default))) &&
                Throws(()=>CustomActions.Register(new(key.Provider,key.Name,key.Version),new Device())),"D-A03");
        using (CustomDataSource.Register(new(new string('a',64),"x_0.y-z",1),new Reading(()=>default))) { }
        var keys = Enumerable.Range(1,16).Select(v=>new CustomDataKey("test","v",v)).ToImmutableArray();
        static ImmutableArray<CustomDataKey> Order(ImmutableArray<CustomDataKey> list) =>
            CustomProtocol.Keys(list,k=>(k.Provider,k.Name,k.Version),16);
        Check(Order([..keys.Reverse(),keys[0]]).SequenceEqual(keys) &&
            Throws(()=>Order([..keys,DataKey])),"D-A02 D-A03");
        using var other = CustomDataSource.Register(DataKey with { Version=2 },new Reading(()=>throw new Exception()));
        Check(Capture(DataKey).GetStatus(DataKey)==Status.Missing,"version");
        var old = CustomDataSource.Register(DataKey,new Reading(()=>default));
        var action = CustomActions.Register(ActionKey,new Device());
        var first = CustomActions.Registry.Find(ActionKey)!;
        Check(Throws(()=>CustomDataSource.Register(DataKey,new Reading(()=>default))) &&
            Throws(()=>CustomActions.Register(ActionKey,new Device())),"D-A04 A-A02");
        old.Dispose(); action.Dispose();
        using var replacement = CustomActions.Register(ActionKey,new Device());
        using var second = CustomActions.Register(ActionKey with { Version=2 },new Device());
        action.Dispose();
        Check(CustomActions.Registry.Find(ActionKey)!.Id!=first.Id,"replacement");
        CustomDataValue value=default;
        var healthy = DataKey with { Name="z" };
        using var ok = CustomDataSource.Register(healthy,new Reading(()=>CustomDataValue.Boolean(false)));
        using var data = CustomDataSource.Register(DataKey,new Reading(()=>value));
        old.Dispose();
        Check(Capture(DataKey).GetStatus(DataKey)==Status.Unavailable,"D-A05");
        value=CustomDataValue.Number(0);
        var number=Capture(DataKey,healthy);
        Check(number.TryGetNumber(DataKey,out var n) && n==0 && !number.TryGetBoolean(DataKey,out _) &&
            number.TryGetBoolean(healthy,out var flag) && !flag,"zero false");
        foreach(string t in new[]{"","123",new string('a',1024)})
        {
            value=CustomDataValue.Text(t);
            var read=Capture(DataKey);
            Check(read.TryGetText(DataKey,out text) && text==t && !read.TryGetNumber(DataKey,out n) && n==0,"text");
        }

        var valid=CustomSignal.Position(default,0,1,20);
        var signals = new[]{CustomSignal.Bearing(new(float.MaxValue,0),0,90),valid};
        value=CustomDataValue.Signals(ImmutableCollectionsMarshal.AsImmutableArray(signals)).WithOrigin(SampleId);
        var frozen=Capture(DataKey);
        signals[1]=default;
        Check(frozen.CapturedStep==90 && frozen.TryGetSignals(DataKey,out values) && values[0].Vector==Vector2.UnitX &&
            values[1]==valid && frozen.TryGetOrigin(DataKey,out origin) && origin==SampleId,"D-S02 D-S06");
        foreach (var bad in new[] { valid with { ObservedStep=19 },valid with { ObservedStep=91 },
            valid with { Kind=(CustomSignalKind)3 },valid with { Strength=float.NaN },valid with { Strength=2 },
            valid with { ErrorRadius=-1 },valid with { Vector=new(float.PositiveInfinity,0) },
            CustomSignal.Bearing(default,1,90),CustomSignal.Bearing(Vector2.UnitY,1,90) with { ErrorRadius=1 } })
        {
            value=CustomDataValue.Signals([valid,bad]);
            Check(Capture(DataKey).GetStatus(DataKey)==Status.Faulted,"D-S03");
        }
        foreach (var bad in new[]{CustomDataValue.Number(double.NaN),CustomDataValue.Number(double.PositiveInfinity),
            CustomDataValue.Text(null!),CustomDataValue.Text(new string('x',1025)),CustomDataValue.Signals(default),
            CustomDataValue.Signals([..Enumerable.Repeat(valid,33)]),CustomDataValue.Number(1).WithOrigin(default),
            CustomDataValue.Number(1).WithOrigin(SampleId with { Epoch=11 }),
            CustomDataValue.Number(1).WithOrigin(SampleId with { Action=SampleId.Action with { Scope=default } })})
        {
            value=bad;
            var read=Capture(DataKey,healthy);
            Check(read.GetStatus(DataKey)==Status.Faulted && read.GetStatus(healthy)==Status.Ready &&
                !read.TryGetSignals(DataKey,out values) && values.IsEmpty,"D-A06 J-05");
        }
        foreach(int count in new[]{0,1,32})
        {
            value=CustomDataValue.Signals([..Enumerable.Repeat(valid,count)]).WithOrigin(SampleId);
            var read=Capture(DataKey);
            Check(read.TryGetSignals(DataKey,out values) && values.Length==count && read.TryGetOrigin(DataKey,out _),"D-S04");
        }
        var third=DataKey with { Name="zz" };
        IDisposable? late=null;
        using var swap=CustomDataSource.Register(third,new Reading(()=>{
            data.Dispose();
            late=CustomDataSource.Register(DataKey,new Reading(()=>CustomDataValue.Number(7)));
            return CustomDataValue.Boolean(true);
        }));
        Check(Capture(DataKey,third).GetStatus(DataKey)==Status.Missing &&
            Capture(DataKey).TryGetNumber(DataKey,out n) && n==7 && frozen.TryGetSignals(DataKey,out _),"D-B06 D-B07");
        late!.Dispose();
        Check(!CustomDataSource.Capture([healthy,third],Frame,20,true,static ()=>false,out var cancelled) &&
            cancelled.GetStatus(healthy)==Status.NotRequested,"D-B09");
        Check(CustomDataSource.Capture([third],Frame,20,false,static ()=>false,out var inactive) &&
            inactive.GetStatus(third)==Status.Unavailable,"D-B08");
        CustomCommands();
        SensorLifecycle();
        var retained=Retention();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!retained.Item1.IsAlive && !retained.Item2.IsAlive,"D-C04 provider release");
        GC.KeepAlive(retained.Item3);
        Console.WriteLine($"PASS custom checks={checks-before}");
        if (Environment.GetEnvironmentVariable("AAF_BENCH_CUSTOM")=="1") Bench(keys);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference,WeakReference,IDisposable[]) Retention()
    {
        var a=new Device();
        var b=new Reading(()=>default);
        IDisposable[] leases=[CustomActions.Register(new("weak","key",1),a),CustomDataSource.Register(new("weak","key",1),b)];
        foreach(var lease in leases) lease.Dispose();
        return (new(a),new(b),leases);
    }

    private static void SensorLifecycle()
    {
        CustomDataKey a = new("device.a","reading",1), b = new("device.b","reading",1);
        var raw = new[] { CustomSignal.Position(new Vector2(9,3),5,.5f,70) };
        Func<CustomDataValue> read = () => CustomDataValue.Signals([]);
        using var first = CustomDataSource.Register(a,new Reading(()=>read()));
        using var second = CustomDataSource.Register(b,new Reading(()=>CustomDataValue.Signals(
            [CustomSignal.Bearing(-Vector2.UnitX,.3f,82),CustomSignal.Position(new Vector2(-5,2),0,1,90)])));
        Check(Capture(a).GetStatus(b)==Status.NotRequested,"D-A01 unsubscribed");
        Check(Capture(a).TryGetSignals(a,out var empty) && empty.IsEmpty,"D-S04 empty");
        read=()=>default;
        Check(Capture(a).GetStatus(a)==Status.Unavailable,"D-S04 offline");
        var previous=AdvancedAIFramework.API.AgentRuntime.Registry.Log;
        var diagnostics=new List<string>();
        try
        {
            AdvancedAIFramework.API.AgentRuntime.Registry.Log=diagnostics.Add;
            read=()=>throw new Exception("private payload");
            for(int i=0;i<3;i++) Check(Capture(a,b).GetStatus(a)==Status.Faulted,"D-S04 fault");
            Check(diagnostics.Count==1 && !diagnostics[0].Contains("private payload"),"D-A06 redacted and limited");
            read=()=>{Thread.Sleep(10);return CustomDataValue.Signals(ImmutableCollectionsMarshal.AsImmutableArray(raw));};
            var frozen=Capture(a,b);
            Check(diagnostics.Count==2 && diagnostics[1].Contains("fault=False"),"D-C04 slow callback");
            using var release = new ManualResetEventSlim();
            var worker=Task.Run(()=>
            {
                if (!release.Wait(3000)) return false;
                return frozen.TryGetSignals(a,out var left) && left.Single()==CustomSignal.Position(new(9,3),5,.5f,70) &&
                    frozen.TryGetSignals(b,out var right) && right.Length==2 && right[0].Vector==-Vector2.UnitX &&
                    right[1].Vector==new Vector2(-5,2) && right[1].ObservedStep==90;
            });
            raw[0]=default;
            first.Dispose();
            Check(Capture(a).GetStatus(a)==Status.Missing,"D-S04 removed");
            using var next=CustomDataSource.Register(a,new Reading(()=>CustomDataValue.Signals(
                [CustomSignal.Position(new(70,50),0,1,90)])));
            release.Set();
            Check(worker.GetAwaiter().GetResult() && Capture(a).TryGetSignals(a,out var changed) &&
                changed[0].Vector==new Vector2(70,50),"D-B07 D-S05 D-S06 frozen worker");
        }
        finally { AdvancedAIFramework.API.AgentRuntime.Registry.Log=previous; }

        IDisposable? self=null;
        CustomDataKey selfKey=new("self","item",1);
        self=CustomDataSource.Register(selfKey,new Reading(()=>{self!.Dispose();return CustomDataValue.Number(3);}));
        Check(Capture(selfKey).GetStatus(selfKey)==Status.Missing,"D-B06 unregister during read");
        var history=new EventHistory<CustomActionFeedback>(2);
        history.Reset(SampleScope);
        var cursor=history.Read().Next;
        for(int i=0;i<4;i++) history.Add(new(SampleId,null,i,8,CustomActionStatus.Running,0,0,""));
        var page=history.Read(cursor);
        Check(page.MissingFrom==1 && page.MissingThrough==2 && page.Events.Length==2,"A-A08 overflow");
        history.Reset(SampleScope with { Episode=10 });
        Check(history.Read(page.Next).ScopeChanged,"A-A08 stale cursor");
    }

    private static void CustomCommands()
    {
        var request=new CustomActionRequest(SampleId.Action,1,10,"x");
        var stop=new Intent(1,Motion.Stop,default);
        var valid=new ControlIntent(stop,10){Custom=request};
        Check(valid.ValidFor(10,false,null) && !valid.ValidFor(10,true,null) && !valid.ValidFor(10,false,"station") &&
            !valid.ValidFor(11,false,null) && !request.Valid(10) && request.Valid(9.99),"A-A06");
        foreach(var invalid in new[]{ request with { Payload=null! },request with { Payload=new string('a',1025) },
            request with { Sequence=0 },request with { Sequence=-1 },request with { ExpiresAt=double.NaN },
            request with { ExpiresAt=double.PositiveInfinity },request with { ItemId=1,Target=new CharacterRef(SampleScope,7,1) } })
            Check(!(valid with { Custom=invalid }).ValidFor(10,false,null),"A-A04");
        foreach(var invalid in new[]{valid with { Movement=stop with { Motion=Motion.Walk } },
            valid with { Movement=stop with { Interaction=Interaction.Select } },valid with { Movement=stop with { Crouch=true } },
            valid with { Order=ControlOrder.Return },valid with { Order=ControlOrder.Retake },
            valid with { Source=CombatSource.Vanilla },valid with { Source=CombatSource.Policy },
            valid with { Request=CombatRequest.Resupply(1,10) },valid with { Request=CombatRequest.TacticalReload(1,10) }})
            Check(!invalid.ValidFor(10,false,null),"A-B02");
        foreach(var mask in Enum.GetValues<InputResource>().Where(r=>(r & ~InputResource.Movement)!=0))
        {
            var a=new InputArbiter(mask);
            a.Navigate(false,null);
            Check(!a.TryAction(InputBehavior.Custom,InputResource.Hands) && a.ActionWrites==0 && a.Blocker==InputBehavior.External,"J-09 external");
        }
        foreach(int i in new[]{0,1,2,3})
        {
            var a=new InputArbiter(0);
            a.Navigate(i==1,i==2?(ushort)42:null);
            if(i==3) a.Operate(InputBehavior.Clearance);
            Check(a.TryAction(InputBehavior.Custom,InputResource.Hands)==(i==0),"J-09 arbitration");
        }
    }

    private static void Bench(ImmutableArray<CustomDataKey> keys)
    {
        foreach(var (count,hits) in new[]{(0,0),(1,-1),(1,0),(16,0),(1,1),(1,32),(16,32)})
        {
            var list=keys.Take(count).ToImmutableArray();
            var v=hits>0?CustomDataValue.Signals([..Enumerable.Repeat(CustomSignal.Position(default,0,1,90),hits)]):CustomDataValue.Number(1);
            var leases=hits<0?[]:list.Select(k=>CustomDataSource.Register(k,new Reading(()=>v))).ToArray();
            var times=new double[10000];
            Func<bool> live=static ()=>true;
            for(int i=0;i<2000;i++) CustomDataSource.Capture(list,Frame,20,true,live,out _);
            long allocated=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<times.Length;i++)
            {
                long start=Stopwatch.GetTimestamp();
                CustomDataSource.Capture(list,Frame,20,true,live,out _);
                times[i]=Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            }
            long bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
            Array.Sort(times);
            Console.WriteLine($"capture keys={count} signals={hits} B/op={bytes/(double)times.Length:F2} median_us={times[5000]:F2} p95_us={times[9500]:F2}");
            foreach(var lease in leases) lease.Dispose();
        }
    }
}
