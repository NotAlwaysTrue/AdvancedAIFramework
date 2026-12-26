using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System.Runtime.InteropServices;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    // Owned by the simulation thread. Reuse the callback, never a visibility result.
    private Func<Fixture,Vector2,Vector2,float,float>? testSight;
    private Fixture? sightBlocker;
    private Fixture? inspectedWall;
    private bool wholeWallBlocks;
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
        // Every segment still has to hit the exact fixture. Within this
        // callback-free pass only, a wall with no disabled section cannot
        // have a hole at a different hit point. Doors always use SightHit.
        if (wholeWallBlocks && candidate==inspectedWall) return true;
        var point=(1-hit.Fraction)*start+hit.Fraction*end;
        if (SightHit(candidate,point,hit.Normal,hit.Fraction)!=0) return false;
        if ((castsUntilQuery>0 || completeQuery) && candidate!=inspectedWall &&
            candidate.Body.UserData is Structure wall)
        {
            inspectedWall=candidate;
            wholeWallBlocks=AllSectionsBlock(wall);
        }
        return true;
    }

    private static bool AllSectionsBlock(Structure wall)
    {
        // Bound work per new candidate. Loaded damage can predate the
        // HasDamage flag, so check the actual sections, including section 0.
        int count=wall.SectionCount;
        if (count is <=0 or >32) return false;
        for (int i=0;i<count;i++)
            if (wall.SectionBodyDisabled(i)) return false;
        return true;
    }

    // One synchronous observer pass only. After several nearby world casts,
    // collect the potential blockers once, then intersect each segment exactly.
    // A partial query is never evidence that a target can be seen.
    private readonly record struct SightObstacle(Fixture Fixture,AABB Bounds);
    private readonly List<SightObstacle> localBlockers = [];
    private Func<Fixture,bool>? collectBlocker;
    private AABB sightBounds;
    private int castsUntilQuery;
    private bool completeQuery;

    private bool CollectBlocker(Fixture fixture)
    {
        if (fixture.IsSensor || (fixture.CollisionCategories & Occluders)==0 || fixture.UserData is Hull)
            return true;
        if (fixture.Body.UserData is "ruinroom" or VineTile ||
            fixture.Body.UserData is Structure wall &&
            (wall.IsPlatform || wall.StairDirection!=Direction.None || Vision.Windows && !wall.CastShadow))
            return true;
        if (fixture.Shape.ChildCount!=1 || localBlockers.Count>=24)
        {
            completeQuery=false;
            return false;
        }
        // Fixture proxies may be stale or enlarged. Use the current transform.
        fixture.Body.GetTransform(out var transform);
        fixture.Shape.ComputeAABB(out var bounds,ref transform,0);
        localBlockers.Add(new(fixture,bounds));
        return true;
    }

    private void QuerySight(Vector2 start)
    {
        // Bound the search to nearby decks in front of the observer.
        // Far targets, reverse rays and other points outside use the world.
        float front=actor.AnimController.Dir>0 ? 1 : -1;
        sightBounds=new AABB(start+new Vector2(4*front,0),12,8);
        completeQuery=true;
        GameMain.World.QueryAABB(collectBlocker ??= CollectBlocker,ref sightBounds);
    }

    private bool InsideSightBounds(Vector2 p) =>
        p.X>=sightBounds.LowerBound.X && p.X<=sightBounds.UpperBound.X &&
        p.Y>=sightBounds.LowerBound.Y && p.Y<=sightBounds.UpperBound.Y;

    private bool LocalSightClear(Vector2 start,Vector2 end,ref Fixture? candidate)
    {
        Vector2 lower=Vector2.Min(start,end), upper=Vector2.Max(start,end);
        foreach (ref readonly var obstacle in CollectionsMarshal.AsSpan(localBlockers))
        {
            var bounds=obstacle.Bounds;
            if (bounds.LowerBound.Y>upper.Y || bounds.UpperBound.Y<lower.Y ||
                bounds.LowerBound.X>upper.X || bounds.UpperBound.X<lower.X ||
                obstacle.Fixture==candidate || !BlocksRay(obstacle.Fixture,start,end)) continue;
            candidate=obstacle.Fixture;
            sightBlocker=null;
            return false;
        }
        candidate=null;
        return true;
    }

    private bool SightClear(Vector2 start,Vector2 end,ref Fixture? candidate)
    {
        if (Vector2.DistanceSquared(start,end)<0.01f) return true;
        if (candidate!=null && BlocksRay(candidate,start,end))
        {
            sightBlocker=null;
            return false;
        }
        if (castsUntilQuery>0 && --castsUntilQuery==0) QuerySight(start);
        if (completeQuery && InsideSightBounds(start) && InsideSightBounds(end))
            return LocalSightClear(start,end,ref candidate);
        return WorldSightClear(start,end,ref candidate);
    }

    private bool WorldSightClear(Vector2 start,Vector2 end,ref Fixture? candidate)
    {
        if (Vector2.DistanceSquared(start,end)<0.01f) return true;
        sightBlocker=null;
        GameMain.World.RayCast(testSight ??= SightHit,start,end,Occluders);
        candidate=sightBlocker;
        sightBlocker=null;
        return candidate==null;
    }

    private readonly record struct Eye(Vector2 Position,Vector2 SimPosition,Submarine? Submarine);
    private Eye GetEye()
    {
        var anim=actor.AnimController;
        ISpatialEntity from=anim.SimplePhysicsEnabled ? actor :
            anim.GetLimb(LimbType.Head) ?? anim.GetLimb(LimbType.Torso) ?? anim.MainLimb;
        return new(from.WorldPosition,from.SimPosition,from.Submarine);
    }

    private bool CanSeePoint(in Eye eye,ISpatialEntity target,Vector2 offset,ref Fixture? candidate)
    {
        var delta=ConvertUnits.ToSimUnits(offset);
        if (!SightClear(eye.SimPosition,eye.SimPosition+delta,ref candidate)) return false;
        if (eye.Submarine==target.Submarine) return true;
        var start=target.SimPosition;
        return SightClear(start,start-delta,ref candidate);
    }

    // Check the center first and, for a detailed body, the two exposed silhouette extremes.
    private bool CanSeeCharacter(in Eye eye,Character target,Vector2 position,ref Fixture? candidate)
    {
        Vector2 origin=eye.Position, axis=position-origin;
        if (CanSeePoint(eye,target,axis,ref candidate)) return true;
        var anim=target.AnimController;
        if (anim.SimplePhysicsEnabled) return false;
        var main=anim.MainLimb;
        float min=0, max=0;
        Limb? left=null, right=null;
        Vector2 leftOffset=default, rightOffset=default;
        foreach (var limb in anim.Limbs)
        {
            if (limb==main || limb.IsSevered || limb.Hidden) continue;
            var offset=limb.WorldPosition-origin;
            float side=axis.Y*offset.X-axis.X*offset.Y;
            if (side>max) { max=side; left=limb; leftOffset=offset; }
            if (side<min) { min=side; right=limb; rightOffset=offset; }
        }
        return left!=null && CanSeePoint(eye,left,leftOffset,ref candidate) ||
            right!=null && CanSeePoint(eye,right,rightOffset,ref candidate);
    }
}
