using AdvancedAIFramework.API;
using AdvancedAIFramework.Contracts;
using AdvancedAIFramework.Perception;
using Barotrauma;
using Barotrauma.Items.Components;
using System.Collections.Immutable;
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

    private bool InSight(Character other)
    {
        Fixture? candidate=null;
        return InSight(other,ref candidate);
    }

    private bool InSight(Character other,ref Fixture? candidate)
    {
        if (other.InDetectable || !Vision.Includes(Point(other.WorldPosition-actor.WorldPosition),actor.AnimController.Dir))
            return false;
        var anim = actor.AnimController;
        ISpatialEntity from = anim.SimplePhysicsEnabled ? actor :
            anim.GetLimb(LimbType.Head) ?? anim.GetLimb(LimbType.Torso) ?? anim.MainLimb;
        if (!CanSeeCharacter(from,other,ref candidate)) return false;
        // No candidate survives a host visibility callback, which may alter the world.
        candidate=null;
        return EnvironmentVisible == null || EnvironmentVisible(actor,other);
    }

    private void SampleSight(bool discover, bool review)
    {
        long step = context.SimulationStep;
        if (discover) lastDiscovery = step;
        if (review) lastReview = step;
        // Neighboring targets often share one obstruction. Retest its geometry on
        // each new segment and discard the candidate at the end of this pass.
        Fixture? candidate=null;
        if (Able && !returned)
        foreach (var other in Character.CharacterList)
        {
            if (other == actor || other.Removed || !other.Enabled || other.IsDead) continue;
            bool known = tracks.TryGetValue(other,out var old);
            if (known ? !review || old.Contact.Step == step : !discover) continue;
            bool visual = InSight(other,ref candidate);
            if (inbox == null) return;
            // A host visibility callback can revoke an existing contact.
            if (known && EnvironmentVisible != null && !tracks.ContainsKey(other)) continue;
            bool thermal = !visual && (AllowedSensors & SensorKind.Thermal) != 0 && ThermalNow(other);
            if (!visual && !thermal) continue;
            Source origin = visual ? Source.Vision : Source.Thermal;
            bool fresh = !known || old.Contact.Source != origin;
            if (fresh && known) Lost(old);
            var key = fresh ? new ContactKey(Guid.NewGuid()) : old.Contact.Key;
            var point = Point(other.WorldPosition);
            var contact = new Contact(key,origin,visual ? point : Senses.HeatSpot(point), visual ? 0 : 23,step);
            CharacterRef target = fresh ? TrackCharacter(other) : old.Target;
            var sensor = visual ? SensorKind.Visual : SensorKind.Thermal;
            tracks[other] = new(contact,target,sensor);
            if (fresh) inbox!.Add(new(0,step,context.SimulationTime,Change.Detected,origin,contact));
        }
        if (!review) return;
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
        if (tracks.Remove(entity, out var track)) Lost(track);
    }

    private void Lost(Track track) => inbox!.Add(new(0,context.SimulationStep,context.SimulationTime,
        Change.Lost,track.Contact.Source,track.Contact));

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
            var grants = tracks.Count==0 ? null : ImmutableArray.CreateBuilder<Grant>(tracks.Count);
            var visible = tracks.Count==0 ? null : ImmutableArray.CreateBuilder<Contact>(tracks.Count);
            foreach (var track in tracks.Values)
            {
                visible!.Add(track.Contact);
                if ((track.Sensor & AllowedSensors) == 0) continue;
                grants!.Add(new(track.Contact.Key,track.Target,track.Sensor));
            }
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
                context.SimulationTime,self,map,visible?.MoveToImmutable() ?? [],CurrentReadings,sounds,delta,lastFeedback,
                customGrants.IsEmpty ? [] : [..customGrants.Select(g => new Operation(g.Key.Provider,g.Key.Name,g.Key.Version))],operation);
            snapshot = new(movementState,epoch,owner,context.SimulationTime,default,[],default,default)
            {
                Returned=returned,CustomActions=customGrants,Delivery=new(frame,inbox,through,grants?.DrainToImmutable() ?? [],batch),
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
