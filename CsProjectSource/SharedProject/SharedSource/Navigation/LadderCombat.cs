using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System.Runtime.CompilerServices;
using F = AdvancedAIFramework.Navigation.RouteSegmentFlags;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    /// <summary>Allow one bounded stop per continuous ladder traversal for an equipped firearm.</summary>
    public bool EnableLadderFire { get; init; }

    // A replacement binding may not buy a new pause on the same ladder.
    private sealed class Visit { internal long Round; internal Item? Ladder; }
    private static readonly ConditionalWeakTable<Character,Visit> LadderVisits = new();
    private Item? pausedLadder;
    private RangedWeapon? pausedGun;
    private LadderFirePhase ladderPhase;
    private bool ladderReady;
    private long pauseStep, pauseRevision;
    private PauseGrant pauseGrant;
    private double pauseStart;
    private float previousY;
    private int stable;

    internal static bool InPauseRange(RouteSegmentConstraint segment,Vector2 a,Vector2 b,Vector2 pos,float tolerance)
    {
        if (segment.Flags != (F.Ladder | F.PauseCandidate) || segment.LadderId is not > 0 ||
            !(segment.PauseFrom >= 0 && segment.PauseTo <= 1 && segment.PauseFrom < segment.PauseTo)) return false;
        var d = b-a;
        float t = Vector2.Dot(pos-a,d)/d.LengthSquared();
        return t > segment.PauseFrom && t < segment.PauseTo &&
            Vector2.DistanceSquared(pos,a+t*d) <= tolerance*tolerance;
    }

    private void BindConstraints(NavigationResult result, INavigationService provider)
    {
        routeRevision++;
        constraints = [];
        constraintsUntil = 0;
        if (!EnableLadderFire || result.IsPartial || result.Status != NavigationStatus.Success ||
            (provider.Capabilities & NavigationCapabilities.SegmentConstraints) == 0 ||
            result.SegmentConstraints.IsDefaultOrEmpty || result.SegmentConstraints.Length != result.Nodes.Length) return;
        if (provider is VanillaNavigationService) constraintsUntil = double.PositiveInfinity;
        else if (result.Route == null || provider is not IRouteValidationService) return;
        for (int i=0; i<result.Nodes.Length; i++)
            if (result.SegmentConstraints[i].Node != i) return;
        constraints = result.SegmentConstraints;
    }

    // Follow advances within 18 units of an interior waypoint. During braking the
    // collider may still be on the preceding edge. Never bridge a gap or a landing.
    internal static bool ContinuousPause(RouteSegmentConstraint previous, RouteSegmentConstraint next) =>
        previous.Flags == (F.Ladder | F.PauseCandidate) && next.Flags == previous.Flags &&
        previous.LadderId is > 0 && previous.LadderId == next.LadderId &&
        previous.Node + 1 == next.Node && previous.PauseTo == 1 && next.PauseFrom == 0;

    private bool InLiveRange(int i)
    {
        var a = route[i-1].Point;
        var b = route[i].Point;
        var pos = actor.Position;
        float tolerance = Math.Max(20,profile.GroundedSize.X);
        if (InPauseRange(constraints[i],a.Local,b.Local,pos,tolerance)) return true;
        if (pausedLadder == null || i < 2 || !ContinuousPause(constraints[i-1],constraints[i])) return false;
        var p = route[i-2].Point;
        if (!p.Valid || p.Vessel != a.Vessel || (a.Local.Y-p.Local.Y)*(b.Local.Y-a.Local.Y) <= 0 ||
            Math.Abs(pos.Y-a.Local.Y) > 18) return false;
        return InPauseRange(constraints[i-1],p.Local,a.Local,pos,tolerance);
    }

    // A policy may refresh Engage, but cannot spend an old aiming window on a new target.
    internal static bool SameAttack(CombatRequest a, CombatRequest b) =>
        a == b || a.Action == CombatAction.Engage && a with { Sequence = b.Sequence, ExpiresAt = b.ExpiresAt } == b;

    // CanWrite and InputKey validate the current plan on every step. A new plan
    // may continue the same stop, but cannot renew its initial firing deadline.
    internal readonly record struct PauseGrant(CombatRequest Order, long Generation, long Epoch, double Deadline)
    {
        internal bool Allows(CombatRequest request, long generation, long epoch, double now) =>
            Generation == generation && Epoch == epoch && now < Deadline && SameAttack(Order,request);
    }

    private InputBlock LadderPermission()
    {
        int i = Progress.Node;
        if (!climbStep || task.Motion != Motion.Navigate || intent.Motion != Motion.Climb ||
            Progress.State != NavigationState.Climbing || actor.AnimController.SimplePhysicsEnabled ||
            actor.AnimController.InWater || actor.SelectedItem != null || !actor.IsClimbing || !actor.CanClimb ||
            intent.Interaction != Interaction.None || query != null || routeVersion != NavigationServices.Version ||
            context.SimulationTime >= constraintsUntil || i <= 0 || i >= constraints.Length || i > safeThrough ||
            selected is not { Removed: false } ladder || actor.SelectedSecondaryItem != ladder ||
            intent.Target != ladder.ID || !LiveItem(ladder.ID) || TrackedItem(ladder.ID) != ladder ||
            constraints[i].LadderId != ladder.ID || ladder.GetComponent<Ladder>() == null ||
            route[i-1].Point.Vessel != ladder.Submarine || route[i].Point.Vessel != ladder.Submarine ||
            actor.Submarine != ladder.Submarine || !route[i-1].Point.Valid || !route[i].Point.Valid ||
            !InLiveRange(i)) return InputBlock.Segment;

        if (pausedLadder != null)
        {
            if (ladder != pausedLadder || pauseRevision != routeRevision || pauseStep+1 != context.SimulationStep ||
                !pauseGrant.Allows(ledger.Last,generation,epoch,context.SimulationTime) ||
                context.SimulationTime-pauseStart >= .9 || ladderPhase == LadderFirePhase.Firing ||
                stable < 2 && context.SimulationTime-pauseStart >= .45) return InputBlock.Budget;
        }
        else if (LadderVisits.TryGetValue(actor,out var visit) && visit.Round == context.RoundId && visit.Ladder == ladder)
            return InputBlock.Budget;

        if (CoordinatePassages)
        {
            try
            {
                if (reservation != ladder.ID || PassageReservations is not IPassagePressure pressure ||
                    !pressure.TryGetWaitingCount(ladder.ID,actor.ID,out int count) || count != 0)
                    return InputBlock.Traffic;
            }
            catch (Exception) { return InputBlock.Traffic; }
            if (!CanWrite || stepKey != InputKey) return InputBlock.LostAuthority;
        }
        var rect = ladder.WorldRect;
        var here = actor.WorldPosition;
        float margin = Math.Max(24,profile.GroundedSize.Y*.5f);
        foreach (var wall in Structure.WallList)
        {
            if (!wall.IsPlatform || wall.Removed || wall.Submarine != actor.Submarine) continue;
            var bounds = wall.WorldRect;
            if (here.X >= bounds.X && here.X <= bounds.Right && Math.Abs(here.Y-bounds.Y) < margin)
                return InputBlock.Segment;
        }
        foreach (var other in Character.CharacterList)
        {
            if (other == actor || other.Removed || !other.Enabled || other.Submarine != actor.Submarine) continue;
            var p = other.WorldPosition;
            if (other.SelectedSecondaryItem == ladder ||
                Math.Abs(p.X-ladder.WorldPosition.X) < 48 && p.Y >= rect.Y-rect.Height-48 && p.Y <= rect.Y+48)
                return InputBlock.Traffic;
        }
        return InputBlock.None;
    }

    private WeaponChoice LadderWeapon(Character? enemy, Vector2 delta)
    {
        var request = ledger.Last;
        var inventory = actor.Inventory;
        if (request.AllowPenetration || enemy != null && activeSensor != SensorKind.Visual || inventory == null)
            return new(null,false,CombatReason.Conflict);
        var right = inventory.GetItemInLimbSlot(InvSlotType.RightHand);
        var left = inventory.GetItemInLimbSlot(InvSlotType.LeftHand);
        if (left != null && right != null && left != right ||
            (right ?? left)?.GetComponent<RangedWeapon>() is not { MaxChargeTime: <= 0, ReloadTimer: <= 0 } gun ||
            gun.Item.Condition <= 0 || !Loaded(gun) || pausedGun != null && gun != pausedGun)
        {
            inputBlock = InputBlock.Equipment;
            return new(null,false,CombatReason.NoWeapon);
        }
        float distance = delta.LengthSquared();
        if (!(distance <= GunRange*GunRange) || !WithinBarrelReach(gun,distance))
            return new(null,false,CombatReason.OutOfRange);
        ShotPath? path = null;
        var reason = EstimateShot(gun,enemy,delta,ref path);
        return new(gun,reason == CombatReason.None,reason);
    }

    private bool PreparePause(RangedWeapon gun)
    {
        ladderReady = false;
        pauseRequested = true;
        if (pausedLadder == null)
        {
            pausedGun = gun;
            ladderPhase = LadderFirePhase.Braking;
        }
        else
        {
            bool settled = Math.Abs(actor.AnimController.movement.Y) <= .01f &&
                Math.Abs(actor.Position.Y-previousY) < 1 && actor.AnimController.TargetMovement.Y == 0;
            if (ladderPhase == LadderFirePhase.Aiming && !settled) pauseRequested = false;
            stable = settled ? stable+1 : 0;
            if (stable >= 2)
            {
                ladderReady = ladderPhase == LadderFirePhase.Aiming;
                ladderPhase = LadderFirePhase.Aiming;
                if (!ladderReady) inputBlock = InputBlock.Aiming;
                return true;
            }
            ladderPhase = LadderFirePhase.Settling;
        }
        inputBlock = InputBlock.Stabilizing;
        PublishCombat(CombatStatus.Deferred,CombatReason.Conflict);
        return false;
    }

    private bool CommitPause(float dt)
    {
        if (!pauseRequested || policyFault || !CanWrite || inputs.Conflict != 0 ||
            ladderPhase != LadderFirePhase.Firing && (!ledger.Active || context.SimulationTime >= ledger.Deadline) ||
            !actor.IsClimbing || selected == null || actor.SelectedSecondaryItem != selected ||
            routeVersion != NavigationServices.Version || pausedLadder != null && context.SimulationTime-pauseStart+dt > .9)
        {
            EndLadderPause();
            return false;
        }
        if (pausedLadder == null)
        {
            pausedLadder = selected;
            var visit = LadderVisits.GetOrCreateValue(actor);
            visit.Round = context.RoundId;
            visit.Ladder = selected;
            pauseStart = context.SimulationTime;
            pauseRevision = routeRevision;
            pauseGrant = new(ledger.Last,generation,epoch,ledger.Deadline);
        }
        pauseStep = context.SimulationStep;
        previousY = actor.Position.Y;
        return true;
    }

    private float StallElapsed(float dt) =>
        pausedLadder != null && pauseStep+1 == context.SimulationStep && pauseRevision == routeRevision &&
        context.SimulationTime-pauseStart <= .9 ? 0 : dt;

    private void EndLadderPause()
    {
        ladderPhase = pausedLadder != null ? LadderFirePhase.Resuming :
            inputBlock == InputBlock.Budget && actor.IsClimbing ? LadderFirePhase.Cooldown : LadderFirePhase.None;
        pausedLadder = null;
        pausedGun = null;
        pauseGrant = default;
        stable = 0;
        ladderReady = pauseRequested = false;
    }
}
