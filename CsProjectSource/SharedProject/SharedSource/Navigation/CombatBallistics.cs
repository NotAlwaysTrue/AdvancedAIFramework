using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    internal static bool CanPenetrate(int structures, int maxTargets, int maxStructures) =>
        structures < maxTargets && (maxStructures <= 0 || structures < maxStructures);

    // Only the inventory estimate shares a ray. Its endpoints are fixed for
    // this selection. Never cache a permission or reuse it for an actual shot.
    private readonly record struct ShotPath(CombatReason Failure, int Structures = 0, bool HitEnemy = false);

    private CombatReason EstimateShot(RangedWeapon gun, Character? enemy, Vector2 delta, ref ShotPath? estimate,
        List<ReloadMove>? moves = null)
    {
        var round = SelectedProjectile(gun);
        if (moves != null)
            foreach (var move in moves)
                if (move.ProvidesProjectile) { round = SupplyProjectile(gun, move.Supply); break; }
        var start = actor.AnimController.AimSourceSimPos;
        var end = (ledger.Last.Aim == AimMode.Direction ? start : actor.SimPosition) + ConvertUnits.ToSimUnits(delta);
        return CheckShot(gun, round, enemy, start, end, ref estimate);
    }

    private CombatReason HardLine(Vector2 start, Vector2 end, Character? enemy)
    {
        foreach (var body in Submarine.PickBodies(start, end, actor.AnimController.LimbBodies,
            Physics.CollisionWall | Physics.CollisionLevel | Physics.CollisionItemBlocking | Physics.CollisionCharacter,
            allowInsideFixture: true))
        {
            if (body.UserData is Gap or Hull or Holdable { CanPush: false }) continue;
            var person = body.UserData is Limb limb ? limb.character : body.UserData as Character;
            if (person == null) return CombatReason.Occluded;
            if (person != actor && person != enemy) return CombatReason.OccupiedReach;
        }
        return CombatReason.None;
    }

    private CombatReason CheckShot(RangedWeapon gun, Projectile? round, Character? enemy, Vector2 start, Vector2 end, ref ShotPath? estimate)
    {
        if (round is not { Item.Condition: > 0 }) return CombatReason.NoWeapon;
        float length = ConvertUnits.ToDisplayUnits(Vector2.Distance(start, end));
        if (!(length > 0) || round.Hitscan && !(length <= round.HitScanMaxRange)) return CombatReason.OutOfRange;
        if (!ledger.Last.AllowPenetration || enemy == null)
        {
            estimate ??= new(HardLine(start, end, enemy));
            return estimate.Value.Failure;
        }

        if (actor.Submarine == null || enemy.Submarine != actor.Submarine) return CombatReason.UnknownBallistics;
        estimate ??= TraceCover(round, start, end, enemy);
        var path = estimate.Value;
        if (path.Failure != CombatReason.None) return path.Failure;
        if (path.Structures > 0)
        {
            if (gun.ProjectileCount != 1 || !round.Hitscan || round.HitScanCount != 1 ||
                round.GetType() != typeof(Projectile) || round.DamageUser ||
                gun.GetType() != typeof(RangedWeapon) && !NativeLaunch(gun, round))
                return CombatReason.UnknownBallistics;
            if (!CanPenetrate(path.Structures, round.MaxTargetsToHit, round.MaxStructuresToHit))
                return CombatReason.InsufficientPenetration;
        }

        // Count at most one intended limb. If the ray misses even that limb,
        // assume the full remaining range is dangerous.
        if (path.HitEnemy && (round.MaxCharactersToHit == 1 || round.MaxTargetsToHit <= path.Structures + 1))
            return CombatReason.None;
        if (!round.Hitscan) return CombatReason.None;
        float range = Math.Min(round.HitScanMaxRange, Projectile.HitScanAbsoluteMaxRange);
        if (!float.IsFinite(range)) return CombatReason.UnknownBallistics;
        var beyond = start + (end - start) * (range / length);
        if (range > length && (HardLineCharacters(end, beyond, enemy) || OtherFrameOccupied(end, beyond)))
            return CombatReason.OccupiedReach;
        return CombatReason.None;
    }

    // The base Use calls the non-virtual base selector. An unknown launch
    // override or a different slot cannot be certified for penetration.
    private static bool NativeLaunch(RangedWeapon gun, Projectile round) =>
        gun.GetType().GetMethod(nameof(RangedWeapon.Use), [typeof(float), typeof(Character)])?.DeclaringType ==
            typeof(RangedWeapon) && gun.FindProjectile(false) == round;

    // Local Farseer rays do not include swimmers or occupants of another
    // submarine. Transform into each occupied frame before clearing the lane.
    private bool OtherFrameOccupied(Vector2 start, Vector2 end)
    {
        HashSet<Submarine?>? checkedFrames = null;
        foreach (var other in Character.CharacterList)
        {
            var sub = other.Submarine;
            if (sub == actor.Submarine || other.Removed || !other.Enabled || !(checkedFrames ??= []).Add(sub)) continue;
            var offset = (actor.Submarine?.SimPosition ?? default) - (sub?.SimPosition ?? default);
            if (HardLineCharacters(start + offset, end + offset, null)) return true;
        }
        return false;
    }

    private bool HardLineCharacters(Vector2 start, Vector2 end, Character? enemy)
    {
        foreach (var body in Submarine.PickBodies(start, end, actor.AnimController.LimbBodies,
                     Physics.CollisionCharacter, allowInsideFixture: true))
        {
            var person = body.UserData is Limb limb ? limb.character : body.UserData as Character;
            if (person != null && person != actor && person != enemy) return true;
        }
        return false;
    }

    private ShotPath TraceCover(Projectile round, Vector2 start, Vector2 end, Character enemy)
    {
        // Match the game's fixture filtering (including inside fixtures,
        // open doors and disabled sections) and its HashSet<Body> accounting.
        var hits = round.DoRayCast(start, end, actor.Submarine);
        if (hits.Count > 50) return new(CombatReason.UnknownBallistics);
        hits.Sort(static (a, b) => a.Fraction.CompareTo(b.Fraction));
        HashSet<Body>? structures = null;
        bool hitEnemy = false;
        foreach (var hit in hits)
        {
            var body = hit.Fixture.Body;
            switch (body.UserData)
            {
                case Limb { IsSevered: true }: continue;
                case Limb limb when limb.character == actor:
                case Character self when self == actor: continue;
                case Limb limb when limb.character == enemy:
                case Character other when other == enemy && enemy.AnimController.SimplePhysicsEnabled:
                    hitEnemy = true;
                    break;
                case Character other when other == enemy: break;
                case Limb or Character: return new(CombatReason.OccupiedReach);
                case Structure:
                case Item item when item.GetComponent<Door>() != null:
                    if (hit.Fraction == 0) return new(CombatReason.MuzzleBlocked);
                    if (!hitEnemy) (structures ??= []).Add(body);
                    break;
                default: return new(CombatReason.UnknownBallistics);
            }
        }
        return new(CombatReason.None, structures?.Count ?? 0, hitEnemy);
    }
}
