#if CLIENT
using System.Diagnostics;
using Barotrauma;
using HarmonyLib;
using Barotrauma.Items.Components;

// Diagnostic only. Item and component probes perturb the inner loop, including
// inlining. Use a separate run without -CostItems for step timing comparisons.
internal sealed partial class PerceptionCost
{
    // Copy the unmodified game getter for differential checks. Run only before
    // warm-up, on detached test objects with no registration in the world.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static float OriginalVoltage(Powered instance) => throw new NotSupportedException();

    private void CheckVoltage()
    {
        timers.CreateReversePatcher(AccessTools.PropertyGetter(typeof(Powered),nameof(Barotrauma.Items.Components.Powered.Voltage)),
            new HarmonyLib.HarmonyMethod(typeof(PerceptionCost),nameof(OriginalVoltage))).Patch();
        static T Blank<T>() => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));
        var light=Blank<LightComponent>();
        void Set(string field,object value) => AccessTools.Field(typeof(Powered),field).SetValue(light,value);
        var outputs=new List<Connection>();
        Set("powerOuts",outputs);
        Set("powerConsumption",1f);
        Set("voltage",.375f);
        int tests=0;
        void Compare()
        {
            float a=OriginalVoltage(light), b=light.Voltage;
            if (BitConverter.SingleToInt32Bits(a)!=BitConverter.SingleToInt32Bits(b))
                throw new Exception($"Voltage mismatch {tests}: {a:R} vs {b:R}");
            tests++;
        }
        Compare();
        var port=Blank<Connection>();
        outputs.Add(port);
        Compare();
        var grid=Blank<GridInfo>();
        port.Grid=grid;
        foreach (float value in new[] { -0f, 0f, 1f, float.Epsilon, float.MinValue, float.MaxValue,
            float.PositiveInfinity, float.NegativeInfinity, float.NaN })
        {
            grid.Voltage=value;
            Compare();
        }
        var random=new Random(518);
        for (int i=0;i<512;i++)
        {
            outputs.Clear();
            for (int j=0;j<i%17;j++)
            {
                var output=Blank<Connection>();
                if (j%4!=0)
                {
                    output.Grid=Blank<GridInfo>();
                    output.Grid.Voltage=(random.NextSingle()-.5f)*1000;
                }
                outputs.Add(output);
            }
            Compare();
            grid.Voltage=random.NextSingle();
            outputs.Add(port);
            outputs.Add(port);
            Compare();
            Set("powerIn",port);
            Compare();
            Set("powerIn",null);
            port.Grid=null;
            Compare();
            port.Grid=grid;
        }
        Set("<PoweredByTinkering>k__BackingField",true);
        Compare();
        log($"VOLTAGE reference matches={tests}");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void OriginalRefresh(PowerTransfer instance) => throw new NotSupportedException();

    private void CheckConnections()
    {
        var box=Item.ItemList.FirstOrDefault(i=>i.Prefab.Identifier=="junctionbox" &&
            i.CurrentHull?.RoomName.StartsWith("Annex ")==true && i.Submarine==Submarine.MainSub);
        if (box==null) return; // Zero-box control.
        var transfer=box.GetComponent<PowerTransfer>();
        var ports=box.Connections;
        var method=AccessTools.Method(typeof(PowerTransfer),"RefreshConnections",Type.EmptyTypes);
        timers.CreateReversePatcher(method,new HarmonyMethod(typeof(PerceptionCost),nameof(OriginalRefresh))).Patch();
        var dirty=(Dictionary<Connection,bool>)AccessTools.Field(typeof(PowerTransfer),"connectionDirty").GetValue(transfer);
        var recipients=(Dictionary<Connection,HashSet<Connection>>)AccessTools.Field(typeof(PowerTransfer),
            "connectedRecipients").GetValue(transfer);
        // Only use a disconnected fixture box. Establish the same clean state
        // before testing missing, clean and dirty entries in different orders.
        void Reset(int seed)
        {
            foreach (var port in ports) dirty[port]=true;
            OriginalRefresh(transfer);
            for (int i=0;i<ports.Count;i++)
            {
                if (recipients[ports[i]].Any(other=>other.Item!=box)) throw new Exception("Expected isolated box");
                int mode=seed<3 ? seed : (seed+i)%3;
                if (mode==0) dirty.Remove(ports[i]);
                else dirty[ports[i]]=mode==2;
                recipients[ports[i]].Clear();
            }
        }
        for (int seed=0;seed<6;seed++)
        {
            Reset(seed);
            OriginalRefresh(transfer);
            var flags=new Dictionary<Connection,bool>(dirty);
            var sets=recipients.ToDictionary(p=>p.Key,p=>p.Value.ToHashSet());
            Reset(seed);
            method.Invoke(transfer,null);
            if (flags.Count!=dirty.Count || flags.Any(p=>!dirty.TryGetValue(p.Key,out bool bit) || bit!=p.Value) ||
                sets.Count!=recipients.Count || sets.Any(p=>!recipients[p.Key].SetEquals(p.Value)))
                throw new Exception($"Connection mismatch {seed}");
        }
        foreach (var port in ports) dirty[port]=true;
        OriginalRefresh(transfer);
        log($"CONNECTIONS reference matches=6 ports={ports.Count}");
    }

    private struct Cost
    {
        public int Calls;
        public long Time, Bytes;
        public void Add(long time,long bytes) { Calls++; Time+=time; Bytes+=bytes; }
        public override readonly string ToString() =>
            FormattableString.Invariant($"{Calls},{Us(Time):F2},{Bytes}");
    }
    private struct ItemFrame
    {
        public Cost Boxes, Monitors, Other, Sampled;
        public Cost Transfer, Signals, Refresh, Voltage, Panel, Repair, RepairClient, Effects, ComponentEffects, Sounds, NetPosition, Light, Match, Direct;
        public string Worst;
        public long WorstStart, WorstTime;
    }
    private static ItemFrame[] itemFrames;
    [ThreadStatic] private static ItemFrame itemFrame;
    [ThreadStatic] private static bool tracingItems;
    [ThreadStatic] private static bool samplingBox;

    private static void EnableItemTrace(Action<Type,string,string,string> hook)
    {
        itemFrames=new ItemFrame[samples.Length];
        hook(typeof(Item),"Update",nameof(ItemBegin),nameof(ItemEnd));
        hook(typeof(PowerTransfer),"Update",nameof(ComponentBegin),nameof(TransferEnd));
        hook(typeof(PowerTransfer),"SendSignals",nameof(ComponentBegin),nameof(SignalsEnd));
        hook(typeof(PowerTransfer),"RefreshConnections",nameof(ComponentBegin),nameof(RefreshEnd));
        hook(typeof(PowerTransfer),"UpdateOvervoltage",nameof(ComponentBegin),nameof(VoltageEnd));
        hook(typeof(ConnectionPanel),"Update",nameof(ComponentBegin),nameof(PanelEnd));
        hook(typeof(Repairable),"Update",nameof(ComponentBegin),nameof(RepairEnd));
        hook(typeof(Repairable),"UpdateProjSpecific",nameof(ComponentBegin),nameof(RepairClientEnd));
        hook(typeof(Item),"ApplyStatusEffects",nameof(ComponentBegin),nameof(EffectsEnd));
        hook(typeof(ItemComponent),"ApplyStatusEffects",nameof(ComponentBegin),nameof(ComponentEffectsEnd));
        hook(typeof(ItemComponent),"UpdateSounds",nameof(ComponentBegin),nameof(SoundsEnd));
        hook(typeof(LightComponent),"Update",nameof(ComponentBegin),nameof(LightEnd));
        hook(typeof(PropertyConditional),"Matches",nameof(ComponentBegin),nameof(MatchEnd));
        hook(typeof(PropertyConditional),"MatchesDirect",nameof(ComponentBegin),nameof(DirectEnd));
        hook(typeof(Item),"UpdateNetPosition",nameof(ComponentBegin),nameof(NetPositionEnd));
    }

    private static void ItemBegin(Item __instance,out (long Time,long Bytes,bool Sample) __state)
    {
        __state=default;
        if (!tracingItems) return;
        bool previous=samplingBox;
        samplingBox=__instance.Prefab.Identifier=="junctionbox" && ((itemFrame.Boxes.Calls+count*7)&15)==0;
        __state=(Stopwatch.GetTimestamp(),GC.GetAllocatedBytesForCurrentThread(),previous);
    }

    private static void ItemEnd(Item __instance,(long Time,long Bytes,bool Sample) __state)
    {
        if (__state.Time==0) return;
        long elapsed=Stopwatch.GetTimestamp()-__state.Time, bytes=GC.GetAllocatedBytesForCurrentThread()-__state.Bytes;
        var id=__instance.Prefab.Identifier;
        if (samplingBox) itemFrame.Sampled.Add(elapsed,bytes);
        samplingBox=__state.Sample;
        if (id=="junctionbox") itemFrame.Boxes.Add(elapsed,bytes);
        else if (id=="statusmonitor") itemFrame.Monitors.Add(elapsed,bytes);
        else itemFrame.Other.Add(elapsed,bytes);
        if (elapsed>itemFrame.WorstTime)
            (itemFrame.Worst,itemFrame.WorstStart,itemFrame.WorstTime)=(id.Value,__state.Time,elapsed);
    }

    private static void ComponentBegin(out (long Time,long Bytes) __state) =>
        __state=samplingBox ? (Stopwatch.GetTimestamp(),GC.GetAllocatedBytesForCurrentThread()) : default;
    private static void Record(ref Cost cost,(long Time,long Bytes) state)
    {
        if (state.Time!=0)
            cost.Add(Stopwatch.GetTimestamp()-state.Time,GC.GetAllocatedBytesForCurrentThread()-state.Bytes);
    }
    private static void TransferEnd((long,long) __state) => Record(ref itemFrame.Transfer,__state);
    private static void SignalsEnd((long,long) __state) => Record(ref itemFrame.Signals,__state);
    private static void RefreshEnd((long,long) __state) => Record(ref itemFrame.Refresh,__state);
    private static void VoltageEnd((long,long) __state) => Record(ref itemFrame.Voltage,__state);
    private static void PanelEnd((long,long) __state) => Record(ref itemFrame.Panel,__state);
    private static void RepairEnd((long,long) __state) => Record(ref itemFrame.Repair,__state);
    private static void RepairClientEnd((long,long) __state) => Record(ref itemFrame.RepairClient,__state);
    private static void EffectsEnd((long,long) __state) => Record(ref itemFrame.Effects,__state);
    private static void ComponentEffectsEnd((long,long) __state) => Record(ref itemFrame.ComponentEffects,__state);
    private static void SoundsEnd((long,long) __state) => Record(ref itemFrame.Sounds,__state);
    private static void NetPositionEnd((long,long) __state) => Record(ref itemFrame.NetPosition,__state);

    private static void LightEnd((long,long) __state) => Record(ref itemFrame.Light,__state);
    private static void MatchEnd((long,long) __state) => Record(ref itemFrame.Match,__state);
    private static void DirectEnd((long,long) __state) => Record(ref itemFrame.Direct,__state);

    private void WriteItems()
    {
        using var file=new StreamWriter(Path.Combine("..",$"items-{tag}-{crew.Count}-{repeat+1}.csv"));
        string[] names=["boxes","monitors","other","sampled","transfer","signals","refresh","voltage","panel","repair","repairclient","effects","componenteffects","sounds","netposition","light","match","direct"];
        file.WriteLine("worst,worst_qpc,worst_us,"+string.Join(",",names.Select(n=>$"{n}_calls,{n}_us,{n}_bytes")));
        foreach (ref readonly var f in itemFrames.AsSpan())
        {
            if (f.WorstStart==0) throw new Exception("No item samples");
            file.WriteLine(FormattableString.Invariant($"{f.Worst},{f.WorstStart},{Us(f.WorstTime):F2},{f.Boxes},{f.Monitors},{f.Other},{f.Sampled},{f.Transfer},{f.Signals},{f.Refresh},{f.Voltage},{f.Panel},{f.Repair},{f.RepairClient},{f.Effects},{f.ComponentEffects},{f.Sounds},{f.NetPosition},{f.Light},{f.Match},{f.Direct}"));
        }
    }
}
#endif
