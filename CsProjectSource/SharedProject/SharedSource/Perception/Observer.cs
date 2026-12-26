using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Perception;
using Barotrauma;
using Barotrauma.Items.Components;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FarseerPhysics.Dynamics;
using V = System.Numerics.Vector2;
using X = Microsoft.Xna.Framework.Vector2;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    public VisionSettings Vision { get; init; } = new();
    public ImmutableArray<MapPoint> InitialKnowledge { get; init; } = [];
    public Func<AICharacter,Character,bool>? EnvironmentVisible { get; init; }
    internal bool Restricted { get; set; }
    internal bool IsActor(object target) => ReferenceEquals(actor,target);

    /// <summary>Last sampled contacts for a local command interface. Does not advance event delivery.</summary>
    public ImmutableArray<Contact> ObservedContacts
    {
        get { RequireBinding(); return [..tracks.Values.Select(t => t.Contact)]; }
    }

    private readonly record struct Track(Contact Contact, CharacterRef Target, SensorKind Sensor);
    private readonly Dictionary<Character,Track> tracks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int,Item> instruments = [];
    private readonly List<Character> expired = [];
    private ImmutableArray<MapPoint> map = [];
    private ImmutableArray<Reading> readings = [];
    private ImmutableArray<Noise> sounds = [];
    private Inbox? inbox;
    private long lastDiscovery = -1, lastReview = -1;
    private Receipt lastFeedback;
    private long sampledStep = -1;
    private static V Point(X p) => new(p.X,p.Y);
    private void ClearPerception()
    {
        inbox = null;
        map = [];
        tracks.Clear();
        instruments.Clear();
        ViewedPort = null;
        expired.Clear();
        readings = [];
        sounds = [];
        lastFeedback = default;
        sampledStep = lastDiscovery = lastReview = -1;
        ClearHearing();
        ClearDevices();
    }

    private void ResetPerception()
    {
        ClearPerception();
        if (!Restricted) return;
        Vision.Validate();
        inbox = new();
        if (actor.IsOnPlayerTeam && charts.TryGetValue(actor.TeamID,out var chart))
        {
            map = chart.Points;
            foreach (var pair in chart.Instruments) instruments.Add(pair.Key,pair.Value);
        }
        if (!InitialKnowledge.IsDefaultOrEmpty) map = map.AddRange(InitialKnowledge);
    }

    private sealed record Chart(ImmutableArray<MapPoint> Points, Dictionary<int,Item> Instruments);
    private static readonly Dictionary<CharacterTeamType,Chart> charts = [];

    // Freeze the starting layout once, before crew can move or replace equipment.
    internal static void ClearCharts()
    {
        charts.Clear();
        monitorInputs.Clear();
        directDisplays.Clear();
        emitters.Clear();
        emitterStep = -1;
    }

    internal static void CaptureCharts()
    {
        foreach (var vessel in Submarine.MainSubs)
        {
            if (vessel == null || charts.ContainsKey(vessel.TeamID)) continue;
            var knowledge = ImmutableArray.CreateBuilder<MapPoint>();
            var devices = new Dictionary<int,Item>();
            string name = vessel.Info.Name;
            foreach (var hull in Hull.HullList)
                if (hull.Submarine == vessel)
                    knowledge.Add(new(Feature.Room,name,hull.RoomName,Point(hull.Position)));
            foreach (var gap in Gap.GapList)
                if (gap.Submarine == vessel && gap.ConnectedDoor != null)
                    knowledge.Add(new(Feature.Passage,name,"door",Point(gap.Position)));
            foreach (var item in Item.ItemList)
            {
                if (item.Submarine != vessel || item.ParentInventory != null || item.HiddenInGame ||
                    item.GetComponent<Holdable>() is { Attached:false } ||
                    item.body != null && item.body.BodyType != FarseerPhysics.BodyType.Static) continue;
                if (item.GetComponent<MiniMap>() != null || item.GetComponent<OxygenDetector>() != null ||
                    item.GetComponent<WaterDetector>() != null || item.GetComponent<MotionSensor>() != null)
                    devices.Add(knowledge.Count,item);
                knowledge.Add(new(Feature.FixedEquipment,name,item.Prefab.Identifier.Value,Point(item.Position)));
            }
            charts.Add(vessel.TeamID,new(knowledge.ToImmutable(),devices));
        }
    }

    /// <summary>Publish only the report as given. Do not resolve its subject to a live object.</summary>
    public void ReportOrder(Contracts.Order order)
    {
        RequireBinding();
        if (inbox == null || string.IsNullOrWhiteSpace(order.Instruction) ||
            order.ReportedPosition is V p && !float.IsFinite(p.LengthSquared())) throw new ArgumentException("Invalid order");
        inbox.Add(new(0,AgentRuntime.Registry.Step,AgentRuntime.Registry.Time,Change.Order,Source.Command,Order:order));
    }

    // Stack-local to a single synchronous pass. A visibility callback may
    // move either actor, so invalidate the entire pose before handing off.
    private struct SightPass
    {
        internal VisionSettings.Cone Cone;
        internal X Origin;
        internal float Facing;
        internal Eye? Eye;
        internal bool Ready;
        internal Fixture? Candidate;
    }

    private bool InSight(Character other)
    {
        SightPass pass=default;
        return InSight(other,ref pass,out _);
    }

    private bool InSight(Character other,ref SightPass pass,out X position)
    {
        position=default;
        if (other.InDetectable) return false;
        if (!pass.Ready)
        {
            pass.Cone=new(Vision);
            pass.Origin=actor.WorldPosition;
            pass.Facing=actor.AnimController.Dir;
            pass.Ready=true;
        }
        position=other.WorldPosition;
        if (!pass.Cone.Includes(Point(position-pass.Origin),pass.Facing)) return false;
        if (!CanSeeCharacter(pass.Eye ??= GetEye(),other,position,ref pass.Candidate)) return false;
        pass.Candidate=null;
        if (EnvironmentVisible==null) return true;
        pass=default;
        return EnvironmentVisible(actor,other);
    }

    private void SampleSight(bool discover, bool review)
    {
        long step = context.SimulationStep;
        if (discover) lastDiscovery = step;
        if (review) lastReview = step;
        // A host callback can mutate physics during iteration. In that case
        // always query the world and discard the previous hit before callbacks.
        if (EnvironmentVisible==null && Character.CharacterList.Count>=8 && (discover || tracks.Count>=5))
            // A dense review already has several targets. Query on its first
            // uncached ray instead of paying for two full world casts first.
            // Discovery alone may find nothing, so keep its adaptive threshold.
            castsUntilQuery=review && tracks.Count>=5 ? 1 : 3;
        try { ScanCharacters(step,discover,review); }
        finally
        {
            castsUntilQuery=0;
            completeQuery=false;
            localBlockers.Clear();
            sightBlocker=null;
            inspectedWall=null;
            wholeWallBlocks=false;
        }
    }

    private void ScanCharacters(long step,bool discover,bool review)
    {
        // Neighboring targets often share one obstruction. Retest its geometry on
        // each new segment and discard the candidate at the end of this pass.
        SightPass pass=default;
        int refreshed=0;
        if (Able && !returned)
        foreach (var other in Character.CharacterList)
        {
            if (other == actor) continue;
            // Do not copy a full Track for characters skipped by this phase.
            // Only update the same slot when no callback or insertion can
            // have changed the dictionary since the lookup.
            ref var slot=ref CollectionsMarshal.GetValueRefOrNullRef(tracks,other);
            bool known=!Unsafe.IsNullRef(ref slot);
            if (known ? !review || slot.Contact.Step == step : !discover) continue;
            if (other.Removed || !other.Enabled || other.IsDead) continue;
            var old=known ? slot : default;
            bool visual = InSight(other,ref pass,out var position);
            if (inbox == null) return;
            // A host visibility callback can revoke an existing contact.
            if (known && EnvironmentVisible != null && !tracks.ContainsKey(other)) continue;
            bool thermal = !visual && (AllowedSensors & SensorKind.Thermal) != 0 && ThermalNow(other);
            if (!visual && !thermal) continue;
            Source origin = visual ? Source.Vision : Source.Thermal;
            bool fresh = !known || old.Contact.Source != origin;
            if (fresh && known) Lost(inbox,context.SimulationStep,context.SimulationTime,old.Contact);
            var key = fresh ? new ContactKey(Guid.NewGuid()) : old.Contact.Key;
            var point = Point(visual && EnvironmentVisible==null ? position : other.WorldPosition);
            var contact = new Contact(key,origin,visual ? point : Senses.HeatSpot(point), visual ? 0 : 23,step);
            CharacterRef target = fresh ? TrackCharacter(other) : old.Target;
            var sensor = visual ? SensorKind.Visual : SensorKind.Thermal;
            if (known && !fresh && EnvironmentVisible==null) slot=new(contact,target,sensor);
            else tracks[other] = new(contact,target,sensor);
            refreshed++;
            if (fresh) inbox!.Add(new(0,step,context.SimulationTime,Change.Detected,origin,contact));
        }
        // A contact already marked with this step is skipped above, so a
        // complete pass counts each entry at most once, even for a repeated ID.
        if (!review || EnvironmentVisible==null && refreshed==tracks.Count) return;
        foreach (var (entity,track) in tracks)
            if (track.Contact.Step != step) expired.Add(entity);
        foreach (var entity in expired)
        {
            var target = tracks[entity].Target;
            // The numeric ID may already belong to a newly detected character.
            if (characters.TryGetValue(target.EntityId, out var current) && current.Token == target)
                characters.Remove(target.EntityId);
            RetireContact(entity, target);
        }
        expired.Clear();
    }

    private void RetireContact(Character entity, CharacterRef target)
    {
        issued.Remove(target);
        if (tracks.Remove(entity, out var track))
            Lost(inbox!,context.SimulationStep,context.SimulationTime,track.Contact);
    }

    private static void Lost(Inbox sink,long step,double time,Contact contact) =>
        sink.Add(new(0,step,time,Change.Lost,contact.Source,contact));

    private delegate bool RemoveTrack(Character entity,out Track track);

    internal static void PrepareSight()
    {
        // Prepare only the concrete bodies. Do not run an observer, query
        // physics, materialize a character, or invoke any visibility extension.
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.DeclaredOnly |
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic;
        foreach (var method in typeof(CharacterAgent).GetMethods(flags))
            if (method.Name is nameof(SampleSight) or nameof(ScanCharacters) or nameof(InSight) or
                nameof(CanSeeCharacter) or nameof(CanSeePoint) or nameof(GetEye) or nameof(SightClear) or
                nameof(BlocksRay) or nameof(SightHit) or nameof(AllSectionsBlock) or nameof(QuerySight) or
                nameof(CollectBlocker) or nameof(LocalSightClear) or nameof(WorldSightClear) or
                nameof(RetireContact) or nameof(CaptureRestricted) or nameof(SamplePerception) or
                nameof(SampleHearing) or nameof(SampleDevices))
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
    }

    internal static void PrepareObservationDelivery()
    {
        // Exercise only local values and a private inbox. Nothing is registered
        // with the world and no synthetic observation is ever sent to a policy.
        var sink=new Inbox();
        var noises=new List<Noise>();
        noises.Add(default);
        noises.Add(default);
        foreach (var noise in noises.ToArray()) sink.AddSound(1,0,noise);
        var display=new DisplayFrame([new("room",90,0)],1);
        sink.AddReadings(1,0,new Inbox.ReadingBatch(display));
        var (gap,through,pending)=sink.Read();
        _=display.Snapshot.Values;
        if (pending!=null)
            foreach (var e in pending.Expand(gap)) _=e.Reading;
        sink.Acknowledge(through);
        _=sink.Read(); // Trim acknowledged segments, including the first Dequeue.
    }

    // The first missed contact can occur long after all positive sight paths
    // are hot. Compile the exact closed generic overloads without touching
    // live collections, reading a world object or publishing a policy event.
    internal static void PrepareContactLoss()
    {
        var byId=new Dictionary<ushort,(Character Entity,CharacterRef Token)>();
        var grants=new HashSet<CharacterRef>();
        var byActor=new Dictionary<Character,Track>(ReferenceEqualityComparer.Instance);
        // A complete refresh skips the expiry loop, so even the enumerator
        // can first be compiled much later than the first successful scan.
        using var candidates=byActor.GetEnumerator();
        _=candidates.MoveNext();
        RuntimeHelpers.PrepareDelegate((Func<ushort,bool>)byId.Remove);
        RuntimeHelpers.PrepareDelegate((Func<CharacterRef,bool>)grants.Remove);
        RuntimeHelpers.PrepareDelegate((RemoveTrack)byActor.Remove);
        RuntimeHelpers.PrepareDelegate((Action<Inbox,long,double,Contact>)Lost);
        RuntimeHelpers.PrepareDelegate((Action<ObservationEvent>)new Inbox().Add);
    }

    private bool StillDetected(CombatRequest request)
    {
        if (request.Authorization is not { } key || Resolve(request.Target) is not { Enabled:true } target ||
            !tracks.TryGetValue(target,out var current) || current.Contact.Key != key ||
            (request.AllowedSensors & current.Sensor & AllowedSensors) == 0) return false;
        return current.Sensor == SensorKind.Visual ? InSight(target) : ThermalNow(target);
    }

    internal void SamplePerception(bool force = false)
    {
        RefreshScope();
        if (inbox == null) return;
        long step = context.SimulationStep;
        bool discover = lastDiscovery != step && Vision.Discover(step,context.Id);
        // A forced decision check also satisfies the periodic review. Never reuse an earlier
        // step's positive test for delivery. A new contact already has a current-step test.
        bool review = Vision.Review(step,lastReview,force);
        if (discover || review && tracks.Count != 0) SampleSight(discover, review);
        if (sampledStep == step || inbox == null) return;
        sampledStep = step;
        SampleHearing();
        SampleDevices();
    }

    private bool CaptureRestricted(out ControlSnapshot snapshot)
    {
        snapshot = default;
        if (!LiveBinding || inbox == null) return false;
        capturing = true;
        try
        {
            SamplePerception(true);
            if (!LiveBinding || inbox == null) return false;
            // Preserve only execution tokens needed to translate an action on the inference worker.
            var movementState = new Snapshot(version,default,default,false,false,null,null,0,"")
            {
                Progress = new() { Generation=Progress.Generation, GoalVersion=Progress.GoalVersion }
            };
            var grants = tracks.Count==0 ? Array.Empty<Grant>() : new Grant[tracks.Count];
            var visible = tracks.Count==0 ? Array.Empty<Contact>() : new Contact[tracks.Count];
            int seen=0,granted=0;
            foreach (var track in tracks.Values)
            {
                visible[seen++]=track.Contact;
                if ((track.Sensor & AllowedSensors) == 0) continue;
                grants[granted++]=new(track.Contact.Key,track.Target,track.Sensor);
            }
            if (granted!=grants.Length) Array.Resize(ref grants,granted);
            // Restricted operations carry a payload only. Combat uses observer-scoped grants directly.
            customGrants = allowedActions.IsEmpty ? [] : Directory(CustomActions.Registry.View);
            observedCustomDecision = context.DecisionId;
            var self = new SelfState(Point(actor.WorldPosition),Able,returned,Progress.Arrived,Skill,
                actor.AnimController.InWater,actor.IsClimbing,EnablePolicyCombat ? [..ObserveFirearms().Select(g => g.Ammo.LoadedRounds)] : []);
            var (delta,through,batch) = inbox.Read();
            var operation = lastCustom is { } end ? new OperationResult(
                new(end.Id.Action.Key.Provider,end.Id.Action.Key.Name,end.Id.Action.Key.Version),
                end.Id.Sequence,end.Status == CustomActionStatus.Succeeded) : (OperationResult?)null;
            var frame = new ObservationFrame(new(scope.Round,scope.Binding,scope.Episode),context.SimulationStep,
                context.SimulationTime,self,map,ImmutableCollectionsMarshal.AsImmutableArray(visible),readings,sounds,delta,lastFeedback,
                customGrants.IsEmpty ? [] : [..customGrants.Select(g => new Operation(g.Key.Provider,g.Key.Name,g.Key.Version))],operation);
            snapshot = new(movementState,epoch,owner,context.SimulationTime,default,[],default,default)
            {
                Returned=returned,CustomActions=customGrants,Delivery=new(frame,inbox,through,ImmutableCollectionsMarshal.AsImmutableArray(grants),batch,displayFrame),
                LastRequest=(ledger.Last.Sequence,ledger.Last.ExpiresAt),PendingOperation=executing?.Request
            };
            return true;
        }
        finally { capturing=false; }
    }

    private void RecordRestricted(CombatRequestFeedback value)
    {
        if (inbox == null || value.Source != CombatSource.Policy) return;
        // Hidden target failure, lost sensor and occlusion are indistinguishable to the observer.
        // Terminal reason and timing can reveal death, faction or an unseen obstacle.
        // Only acknowledge a submitted action and an observable execution.
        if (value.Status is not (CombatStatus.Executed or CombatStatus.Accepted)) return;
        var outcome = value.Status == CombatStatus.Executed ? Outcome.Performed : Outcome.Active;
        var receipt = new Receipt(value.Sequence,outcome);
        if (receipt == lastFeedback) return;
        lastFeedback = receipt;
        inbox.Add(new(0,context.SimulationStep,context.SimulationTime,Change.Feedback,Source.Self,Receipt:receipt));
    }
}
