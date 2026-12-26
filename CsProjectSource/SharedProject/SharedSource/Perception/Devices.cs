using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Perception;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RoomStatus = AdvancedAIFramework.Contracts.MonitorRow;
using X = Microsoft.Xna.Framework.Vector2;

namespace AdvancedAIFramework.Navigation;

/// <summary>Trusted simulation-side sensor for a selected or equipped item. Never called by a strategy.</summary>
public readonly record struct DeviceContext(AICharacter User, Item Device, EventScope Scope, long Epoch, long Step);
public interface IDeviceReader
{
    bool CanRead(in DeviceContext context);
    bool TryRead(in DeviceContext context, out string value);
}

public static class DeviceReaders
{
    private sealed record Registration(string Device,string Field,IDeviceReader Reader) : IDisposable
    {
        public void Dispose()
        {
            AgentRuntime.Registry.CheckThread();
            if (ReferenceEquals(active.GetValueOrDefault((Device,Field)),this))
            {
                active.Remove((Device,Field));
                Index(Device);
            }
        }
    }
    private static readonly Dictionary<(string,string),Registration> active = [];
    // Readers may unregister during a callback. Rebuild a stable iteration view only on changes.
    private static readonly Dictionary<string,Registration[]> readers = new(StringComparer.Ordinal);
    private static void Index(string id)
    {
        var entries = active.Values.Where(entry => entry.Device == id).ToArray();
        if (entries.Length == 0) readers.Remove(id);
        else readers[id] = entries;
    }

    public static IDisposable Register(string deviceIdentifier,string field,IDeviceReader reader)
    {
        AgentRuntime.Registry.CheckThread();
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceIdentifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(reader);
        var registration = new Registration(deviceIdentifier,field,reader);
        active.Add((deviceIdentifier,field),registration);
        Index(deviceIdentifier);
        return registration;
    }
    internal static void Clear()
    {
        readers.Clear();
        active.Clear();
    }
    internal static void Sample(AICharacter actor,Item device,EventScope scope,long epoch,long step,List<Reading> results)
    {
        if (readers.Count == 0) return;
        var id = device.Prefab.Identifier.Value;
        if (!readers.TryGetValue(id,out var entries)) return;
        var context = new DeviceContext(actor,device,scope,epoch,step);
        foreach (var entry in entries)
        {
            var key = (id,entry.Field);
            if (!ReferenceEquals(active.GetValueOrDefault(key),entry)) continue;
            try
            {
                if (entry.Reader.CanRead(context) && entry.Reader.TryRead(context,out string value) &&
                    value is { Length: > 0 and <= 256 } && !device.Removed && device.Condition > 0 &&
                    ReferenceEquals(active.GetValueOrDefault(key),entry) && entry.Reader.CanRead(context) &&
                    ReferenceEquals(active.GetValueOrDefault(key),entry) &&
                    (actor.HasEquippedItem(device) || actor.SelectedItem == device || actor.SelectedSecondaryItem == device))
                    results.Add(new(Source.Extension,id,entry.Field,value,step));
            }
            catch (Exception ex) { AgentRuntime.Registry.Log?.Invoke($"Sensor {id}.{entry.Field}: {ex.GetType().Name}"); }
        }
    }
}

public sealed partial class CharacterAgent
{
    private readonly List<Reading> samples = [];
    private readonly HashSet<Reading> prior = [];
    private readonly HashSet<Item> inspected = [];
    private static readonly CultureInfo invariant = CultureInfo.InvariantCulture;
    private sealed record Display(float Range,bool Medical,bool Debug);
    private static readonly ConditionalWeakTable<ItemPrefab,Display> screens = new();

    private static Display Hud(ItemPrefab prefab)
    {
        foreach (var hud in prefab.ConfigElement.GetChildElements("StatusHUD"))
            return new(hud.GetAttributeFloat("range",500),hud.GetAttributeBool("showtexts",true),
                hud.GetAttributeBool("debugwiring",false));
        return new(0,false,false);
    }

    // Freeze the small numeric room snapshot at observation time. Only build
    // the full public array if this exact frame is delivered or compared as a
    // set. Different observers may hold different revisions within one step.
    // A changed slot owns just its label and number. Retaining a small delta
    // must not retain a full monitor frame while a slow worker catches up.
    internal readonly record struct MonitorSample(string Room,int Value,bool Water)
    {
        internal Reading ToReading(long step) =>
            new(Source.Monitor,Room,Water ? "water" : "oxygen",Value.ToString(invariant),step);
    }
    internal sealed class DisplayFrame(ImmutableArray<RoomStatus> rooms,long step)
    {
        // Keep at most one replacement interval over an immutable baseline.
        // No links to older frames, mutable rooms or arrays owned by a worker.
        private readonly ImmutableArray<RoomStatus> baseline=rooms;
        private readonly ImmutableArray<RoomStatus> patch=[];
        private readonly int offset;
        internal int Count => baseline.Length;

        private DisplayFrame(DisplayFrame old,long step,int start,ImmutableArray<RoomStatus> changes)
            : this(old.baseline,step) => (offset,patch)=(start,changes);

        internal DisplayFrame Freeze(List<RoomStatus> current,long now,int first,int last)
        {
            if (current.Count!=Count) return new([..current],now);
            if (first>last) return new(this,now,offset,patch);
            if (!patch.IsEmpty)
            {
                first=Math.Min(first,offset);
                last=Math.Max(last,offset+patch.Length-1);
            }
            // Rebase on broad changes. A narrow slice always includes all
            // earlier differences, even when a value changes back.
            int size=last-first+1;
            if (size>Count/2) return new([..current],now);
            return new(this,now,first,ImmutableArray.Create(
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(current).Slice(first,size)));
        }

        internal ref readonly RoomStatus Room(int index)
        {
            int i=index-offset;
            if ((uint)i<(uint)patch.Length) return ref patch.ItemRef(i);
            return ref baseline.ItemRef(index);
        }

        private MonitorSnapshot? snapshot;
        // One compact, current-only table for all recipients. A sparse frame
        // must not expose the superseded rows under its patch to the contract.
        internal MonitorSnapshot Snapshot
        {
            get
            {
                if (Volatile.Read(ref snapshot) is { } ready) return ready;
                var rows=baseline;
                if (!patch.IsEmpty)
                {
                    var copy=baseline.ToArray();
                    patch.AsSpan().CopyTo(copy.AsSpan(offset));
                    rows=ImmutableCollectionsMarshal.AsImmutableArray(copy);
                }
                var next=new MonitorSnapshot(rows,step);
                return Interlocked.CompareExchange(ref snapshot,next,null) ?? next;
            }
        }

        internal ImmutableArray<Reading> Values => Snapshot.Values;

        internal MonitorSample Sample(int index)
        {
            ref readonly var state=ref Room(index/2);
            bool water=(index&1)!=0;
            return new(state.Room,water ? state.Water : state.Oxygen,water);
        }

        internal Reading At(int index) => Sample(index).ToReading(step);

        // Delivery normally prepares the snapshot first. For a delayed or
        // clipped batch, convert just the requested slots of the old revision.
        internal Reading EventValue(int index) =>
            Volatile.Read(ref snapshot) is { } ready ? ready.At(index) : At(index);
    }

    // Only a fully self-contained display can share the immutable room values.
    // Validate the current vessel and every value on each call: a host callback
    // may change a room between two operators in the same simulation step.
    private sealed class DirectDisplay
    {
        private readonly List<RoomStatus> rooms = [];
        private readonly DisplayChanges changes = new();
        private Inbox.ReadingBatch? initial, updates;
        internal Inbox.ReadingBatch Initial => initial ??= new(Frame);
        internal Inbox.ReadingBatch? Updates => changes.All ? Initial :
            changes.Indices.Count==0 ? null : updates ??= new(changes.Select(Frame),step);
        private long step = -1;
        internal long Revision { get; private set; }
        internal DisplayFrame Frame { get; private set; } = new([], -1);

        internal void Sample(Submarine vessel,long now)
        {
            if (rooms.Capacity==0)
            {
                int count=0;
                foreach (var room in Hull.HullList)
                    if (room.Submarine==vessel && !room.Removed) count++;
                rooms.EnsureCapacity(count);
            }
            // Match the existing rows in place. Never keep a span across a
            // resize, and still check every current value for each operator.
            var existing=CollectionsMarshal.AsSpan(rooms);
            int index = 0;
            int first=int.MaxValue, last=-1;
            foreach (var room in Hull.HullList)
            {
                if (room.Submarine != vessel || room.Removed) continue;
                string name=room.RoomName;
                int oxygen=(int)room.OxygenPercentage;
                int water=WaterDetector.GetWaterPercentage(room);
                if (index < existing.Length)
                {
                    ref var previous=ref existing[index];
                    if (previous.Oxygen!=oxygen || previous.Water!=water || previous.Room!=name)
                    {
                        previous=new(name,oxygen,water);
                        if (first>index) first=index;
                        last=index;
                    }
                }
                else
                {
                    existing=default;
                    rooms.Add(new(name,oxygen,water));
                }
                index++;
            }
            if (index < rooms.Count)
            {
                rooms.RemoveRange(index,rooms.Count - index);
            }
            if (last<0 && Frame.Count==index && step==now) return;
            Publish(now,first,last);
        }

        // Prepare the cold generic paths at plugin load using private data. Never
        // access the world, modify directDisplays or send a policy a synthetic frame.
        internal static void Prepare()
        {
            var screen=new DirectDisplay();
            // The world scan cannot be invoked here. Compile it and the
            // water getter without running either against a live submarine.
            RuntimeHelpers.PrepareDelegate((Action<Submarine,long>)screen.Sample);
            RuntimeHelpers.PrepareDelegate((Func<Hull,int>)WaterDetector.GetWaterPercentage);
            var sink=new Inbox();
            // Two rooms ensure that a one-room edit takes the narrow patch path.
            screen.rooms.Add(new("",0,0));
            screen.rooms.Add(new("other",0,0));
            screen.Publish(0,0,0);
            sink.AddReadings(0,0,screen.Initial);
            screen.rooms[0]=new("",1,0);
            screen.Publish(1,0,0);
            if (screen.Updates is { } update) sink.AddReadings(1,0,update);
            var (delta,_,batch)=sink.Read();
            batch?.Expand(delta);
        }

        private void Publish(long now,int first,int last)
        {
            var next=Frame.Freeze(rooms,now,first,last);
            if (last>=0 || Frame.Count!=rooms.Count)
            {
                changes.Compare(Frame,next,first,last);
                Revision++;
            }
            initial = updates = null;
            Frame = next;
            step = now;
        }
    }

    // Most updates keep the same layout. For a unique label, comparing its two
    // slots is equivalent to looking up the entire previous set. Preserve set
    // semantics for duplicate labels, renamed rooms, docking and removal.
    internal sealed class DisplayChanges
    {
        private readonly HashSet<string> names = new(StringComparer.Ordinal);
        private readonly HashSet<string> duplicates = new(StringComparer.Ordinal);
        private readonly HashSet<MonitorSample> previous = [];
        internal readonly List<int> Indices = [];
        internal bool All { get; private set; }

        // Sample has already checked every row. If the layout size is
        // unchanged, only slots inside its changed interval can differ.
        internal void Compare(DisplayFrame old,DisplayFrame next,int first=0,int last=int.MaxValue)
        {
            Indices.Clear();
            All=old.Count==0;
            bool layout=old.Count!=next.Count;
            bool ambiguous=false;
            if (!layout)
            {
                int end=Math.Min(last,next.Count-1);
                for (int i=first;i<=end;i++)
                {
                    ref readonly var before=ref old.Room(i);
                    ref readonly var after=ref next.Room(i);
                    if (before.Room!=after.Room) { layout=true; break; }
                    if (before.Oxygen==after.Oxygen && before.Water==after.Water) continue;
                    if (duplicates.Contains(after.Room)) ambiguous=true;
                    if (before.Oxygen!=after.Oxygen) Indices.Add(i*2);
                    if (before.Water!=after.Water) Indices.Add(i*2+1);
                }
            }
            if (layout)
            {
                names.Clear();
                names.EnsureCapacity(next.Count);
                duplicates.Clear();
                for (int i=0;i<next.Count;i++)
                {
                    var label=next.Room(i).Room;
                    if (!names.Add(label)) duplicates.Add(label);
                }
            }
            if (!All && (layout || ambiguous)) CompareSet(old,next);
        }

        private void CompareSet(DisplayFrame old,DisplayFrame next)
        {
            Indices.Clear();
            for (int i=0;i<old.Count*2;i++) previous.Add(old.Sample(i));
            for (int i=0;i<next.Count*2;i++)
                if (!previous.Contains(next.Sample(i))) Indices.Add(i);
            previous.Clear();
        }

        internal ImmutableArray<MonitorSample> Select(DisplayFrame frame)
        {
            var result=new MonitorSample[Indices.Count];
            for (int i=0;i<result.Length;i++) result[i]=frame.Sample(Indices[i]);
            return ImmutableCollectionsMarshal.AsImmutableArray(result);
        }
    }

    internal static void PrepareDisplays() => DirectDisplay.Prepare();
    private static readonly ConditionalWeakTable<Submarine,DirectDisplay> directDisplays = new();
    private DirectDisplay? currentDisplay, previousDisplay;
    private long previousRevision;
    private DisplayFrame? displayFrame;
    private ImmutableArray<Reading> CurrentReadings => displayFrame?.Values ?? readings;

    private void ClearDevices()
    {
        samples.Clear();
        inspected.Clear();
        prior.Clear();
        currentDisplay = previousDisplay = null;
        displayFrame = null;
        previousRevision = 0;
    }

    private void SampleDevices()
    {
        samples.Clear();
        inspected.Clear();
        currentDisplay = null;
        if (Able && !returned)
        {
            bool debug = false, medical = false;
            if (actor.Inventory != null)
            foreach (var device in actor.Inventory.AllItems)
            {
                if (device.Removed || device.Condition <= 0 || !actor.HasEquippedItem(device) || !inspected.Add(device)) continue;
                DeviceReaders.Sample(actor,device,scope,epoch,context.SimulationStep,samples);
                if (device.GetComponent<StatusHUD>() == null ||
                    device.GetComponent<Wearable>() is not { IsActive:true }) continue;
                var hud = screens.GetValue(device.Prefab,Hud);
                debug |= hud.Debug;
                if (hud.Medical && !medical && hud.Range > 0)
                    medical = ReadMedical(device,hud.Range);
            }
            if (actor.CanInteract)
            {
                ReadSelected(actor.SelectedItem,debug);
                if (actor.SelectedSecondaryItem != actor.SelectedItem) ReadSelected(actor.SelectedSecondaryItem,debug);
            }
        }
        if (inbox == null) return;
        var old = readings;
        var oldFrame = displayFrame;
        displayFrame = currentDisplay?.Frame;
        readings = displayFrame != null || samples.Count == 0 ? [] : [..samples];
        if (currentDisplay != null && previousDisplay == currentDisplay &&
            currentDisplay.Revision - previousRevision is 0 or 1)
        {
            if (previousRevision != currentDisplay.Revision && currentDisplay.Updates is { } changes)
                inbox.AddReadings(context.SimulationStep,context.SimulationTime,changes);
        }
        else if (oldFrame!=null ? oldFrame.Count==0 : old.IsEmpty)
        {
            if (currentDisplay!=null)
                inbox.AddReadings(context.SimulationStep,context.SimulationTime,currentDisplay.Initial);
            else
                inbox.AddReadings(context.SimulationStep,context.SimulationTime,readings);
        }
        else if (displayFrame!=null ? displayFrame.Count!=0 : !readings.IsEmpty)
        {
            // First access, an interruption, mixed instruments, or several changes
            // since this observer's last sample require a private comparison.
            var current = CurrentReadings;
            inbox.ReserveReadings(current.Length);
            foreach (var sample in oldFrame?.Values ?? old) prior.Add(sample with { Step = 0 });
            foreach (var sample in current)
                if (!prior.Contains(sample with { Step = 0 })) RecordReading(sample);
            prior.Clear();
        }
        previousDisplay = currentDisplay;
        previousRevision = currentDisplay?.Revision ?? 0;
    }

    private void RecordReading(Reading sample)
    {
        inbox!.Add(new(0,context.SimulationStep,context.SimulationTime,Change.Reading,sample.Source,Reading:sample));
    }

    private bool ReadMedical(Item hud,float range)
    {
        Character? focus = null;
        float best = range*range;
        foreach (var (candidate,track) in tracks)
        {
            if (track.Contact.Source != Source.Vision || candidate.InDetectable || candidate.Removed ||
                candidate.IsDead || !candidate.Enabled) continue;
            float distance = X.DistanceSquared(actor.WorldPosition,candidate.WorldPosition);
            if (distance >= best || !InSight(candidate) || !ISpatialEntity.CheckVisibility(candidate,actor,false)) continue;
            best = distance;
            focus = candidate;
        }
        if (focus == null) return false;
        void Add(string field,string value) => samples.Add(new(Source.Medical,hud.Prefab.Identifier.Value,
            field,value,context.SimulationStep));
        Add("focus",tracks[focus].Contact.Key.Value.ToString("N"));
        Add("display",focus.Info?.DisplayName ?? focus.DisplayName);
        if (focus.IsUnconscious) Add("unconscious","1");
        if (focus.Stun > .01f) Add("stunned","1");
        if (focus.NeedsOxygen) Add("oxygen-band",Math.Clamp((int)MathF.Floor((1-focus.Oxygen/100)*4),0,3).ToString(invariant));
        if (focus.Bleeding > 0) Add("bleeding-band",Math.Clamp((int)(focus.Bleeding/25),0,3).ToString(invariant));
        foreach (var group in focus.CharacterHealth.GetAllAfflictions()
            .Where(a => a.Strength > 0 && a.Strength >= a.Prefab.ShowInHealthScannerThreshold)
            .GroupBy(a => a.Prefab))
            Add(group.Key.Name.Value,Math.Max(1,(int)group.Sum(a => a.Strength)).ToString(invariant));
        return true;
    }

    private void ReadSelected(Item? item,bool debug)
    {
        if (item == null || item.Removed || item.Condition <= 0 || !actor.CanInteractWith(item,false) ||
            !item.IsInteractable(actor)) return;
        if (inspected.Add(item)) DeviceReaders.Sample(actor,item,scope,epoch,context.SimulationStep,samples);
        if (item.GetComponent<MiniMap>() is { HasPower:true,EnableHullStatus:true } monitor &&
            item.ConditionPercentage >= 100 && item.Submarine != null)
        {
            if (!monitor.RequireOxygenDetectors && !monitor.RequireWaterDetectors &&
                !debug && samples.Count == 0 && (actor.SelectedItem == null || actor.SelectedItem == item) &&
                (actor.SelectedSecondaryItem == null || actor.SelectedSecondaryItem == item))
            {
                currentDisplay = directDisplays.GetOrCreateValue(item.Submarine);
                currentDisplay.Sample(item.Submarine,context.SimulationStep);
                return;
            }
            ReadMonitor(monitor,item);
        }
        if (!debug || item.GetComponent<ConnectionPanel>() is not { } panel || panel.User != actor ||
            !panel.HasRequiredItems(actor,false) || item.Connections == null) return;
        Source? source = item.GetComponent<OxygenDetector>() != null ? Source.Oxygen :
            item.GetComponent<WaterDetector>() != null ? Source.Water :
            item.GetComponent<MotionSensor>() != null ? Source.Motion : null;
        if (source == null) return;
        foreach (var port in item.Connections)
        {
            if (!port.IsOutput || port.Name != ViewedPort) continue;
            var signal = port.LastSentSignal;
            if (signal.value is { Length: > 0 and <= 256 } && signal.TimeSinceCreated is >= 0 and < 1)
                samples.Add(new(source.Value,item.Prefab.Identifier.Value,port.Name,signal.value,context.SimulationStep));
        }
    }

    /// <summary>Terminal focus set by the host while operating a wiring panel. No port is read by default.</summary>
    public string? ViewedPort { get; set; }

    private readonly record struct MonitorValue(string? Value,double Time,long Step,long Round);
    private static readonly ConditionalWeakTable<Item,Dictionary<(Hull,bool),MonitorValue>> monitorInputs = new();

    // MiniMap.ReceiveSignal is client-only. Record the delivered signal per source room on both authorities.
    [HarmonyPatch(typeof(Connection),nameof(Connection.SendSignalIntoConnection))]
    private static class MonitorInput
    {
        [HarmonyPostfix]
        private static void Received(Signal __0,Connection __1)
        {
            if (__1.Name is not ("water_data_in" or "oxygen_data_in") || !AgentRuntime.IsRunning ||
                __0.source?.CurrentHull is not Hull room || __1.Item.GetComponent<MiniMap>() is not { IgnoreSignals:false }) return;
            bool water = __1.Name == "water_data_in";
            var cache = monitorInputs.GetOrCreateValue(__1.Item);
            void Store(Hull hull)
            {
                string? value = null;
                if (water && __0.source.GetComponent<WaterDetector>() != null)
                    value = WaterDetector.GetWaterPercentage(hull).ToString(invariant);
                if (!water && float.TryParse(__0.value,NumberStyles.Float,invariant,out float oxygen) && float.IsFinite(oxygen))
                    value = oxygen.ToString(invariant);
                cache[(hull,water)] = new(value,Timing.TotalTime,AgentRuntime.Registry.Step,AgentRuntime.Metrics.RoundId);
            }
            Store(room);
            foreach (var linked in room.linkedTo) if (linked is Hull hull) Store(hull);
        }
    }

    private void ReadMonitor(MiniMap screen, Item item)
    {
        monitorInputs.TryGetValue(item,out var cache);
        foreach (var room in Hull.HullList)
        {
            if (room.Submarine != item.Submarine || room.Removed) continue;
            Read(false,screen.RequireOxygenDetectors);
            Read(true,screen.RequireWaterDetectors);
            void Read(bool water,bool external)
            {
                string? value;
                long step = context.SimulationStep;
                if (external)
                {
                    if (cache == null || !cache.TryGetValue((room,water),out var sample) || sample.Round != scope.Round ||
                        Timing.TotalTime-sample.Time is < 0 or >= 1) return;
                    value = sample.Value;
                    step = sample.Step;
                }
                else value = water ? WaterDetector.GetWaterPercentage(room).ToString(invariant)
                    : ((int)room.OxygenPercentage).ToString(invariant);
                if (value != null) samples.Add(new(Source.Monitor,room.RoomName,water ? "water" : "oxygen",value,step));
            }
        }
    }
}
