using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    // Owned by the simulation thread. Reuse the callback, never a visibility result.
    private Func<Fixture,Vector2,Vector2,float,float>? testSight;
    private Fixture? sightBlocker;
    private const Category Occluders = Physics.CollisionLevel | Physics.CollisionWall | Physics.CollisionRepairableWall;

    private float SightHit(Fixture fixture, Vector2 point, Vector2 normal, float fraction)
    {
        if (fixture.IsSensor || (fixture.CollisionCategories & Occluders)==0 || fixture.UserData is Hull)
            return -1;
        switch (fixture.Body.UserData)
        {
            case "ruinroom":
            case VineTile:
                return -1;
            case Structure wall:
                if (wall.IsPlatform || wall.StairDirection!=Direction.None || Vision.Windows && !wall.CastShadow)
                    return -1;
                int section=wall.FindSectionIndex(ConvertUnits.ToDisplayUnits(point));
                if (section>=0 && wall.SectionBodyDisabled(section)) return -1;
                break;
            case Item item when Vision.Windows && item.GetComponent<Door>() is { HasWindow:true } door:
                // LastPickedPosition belongs to a previous query until the ray finishes.
                if (door.IsPositionOnWindow(ConvertUnits.ToDisplayUnits(point))) return -1;
                break;
        }
        sightBlocker=fixture;
        return 0; // Any obstruction is sufficient. No nearest-hit search or global pick state.
    }

    // The immediately preceding obstruction is only a candidate. Retest this exact
    // segment and hit point (including windows and damaged wall sections). A miss
    // cannot establish visibility, so it always falls back to the full world ray.
    private bool BlocksRay(Fixture candidate,Vector2 start,Vector2 end)
    {
        if (candidate.Shape.ChildCount!=1) return false;
        var input=new RayCastInput { Point1=start, Point2=end, MaxFraction=1 };
        if (!candidate.RayCast(out var hit,ref input,0)) return false;
        var point=(1-hit.Fraction)*start+hit.Fraction*end;
        return SightHit(candidate,point,hit.Normal,hit.Fraction)==0;
    }

    private bool SightClear(Vector2 start,Vector2 end,ref Fixture? candidate)
    {
        if (Vector2.DistanceSquared(start,end)<0.01f) return true;
        sightBlocker=null;
        if (candidate==null || !BlocksRay(candidate,start,end))
            GameMain.World.RayCast(testSight ??= SightHit,start,end,Occluders);
        candidate=sightBlocker;
        sightBlocker=null;
        return candidate==null;
    }

    private bool CanSeePoint(ISpatialEntity eye,ISpatialEntity target,ref Fixture? candidate)
    {
        var delta=ConvertUnits.ToSimUnits(target.WorldPosition-eye.WorldPosition);
        if (!SightClear(eye.SimPosition,eye.SimPosition+delta,ref candidate)) return false;
        return eye.Submarine==target.Submarine || SightClear(target.SimPosition,target.SimPosition-delta,ref candidate);
    }

    // Check the center first and, for a detailed body, the two exposed silhouette extremes.
    private bool CanSeeCharacter(ISpatialEntity eye,Character target,ref Fixture? candidate)
    {
        if (CanSeePoint(eye,target,ref candidate)) return true;
        var anim=target.AnimController;
        if (anim.SimplePhysicsEnabled) return false;
        Vector2 origin=eye.WorldPosition, axis=target.WorldPosition-origin;
        float min=0, max=0;
        Limb? left=null, right=null;
        foreach (var limb in anim.Limbs)
        {
            if (limb==anim.MainLimb || limb.IsSevered || limb.Hidden) continue;
            var offset=limb.WorldPosition-origin;
            float side=axis.Y*offset.X-axis.X*offset.Y;
            if (side>max) { max=side; left=limb; }
            if (side<min) { min=side; right=limb; }
        }
        return left!=null && CanSeePoint(eye,left,ref candidate) || right!=null && CanSeePoint(eye,right,ref candidate);
    }
}
