using System.Collections.Immutable;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

internal sealed class WayPointInterpreter : IRouteInterpreter<IReadOnlyList<WayPoint>>
{
    public bool TryInterpret(NavigationRequest request, IReadOnlyList<WayPoint> path, out ImmutableArray<RouteNode> nodes)
    {
        nodes = [];
        if (path.Count == 0 || path.Any(w => w == null || w.Removed || w.IsDisabled)) return false;
        var result = ImmutableArray.CreateBuilder<RouteNode>();
        var profile = request.Profile;
        var previous = request.Start;
        Item? climbing = null;
        float cost = 0;
        for (int i = 0; i <= path.Count; i++)
        {
            bool last = i == path.Count;
            var w = last ? path[^1] : path[i];
            var pos = last ? request.End : w.WorldPosition;
            var prior = i == 0 ? w : path[i - 1];
            var hull = last ? Hull.FindHull(pos) : w.CurrentHull;
            bool water = hull == null || hull.Surface > pos.Y - (hull.Submarine?.Position.Y ?? 0);
            var delta = pos - previous;
            bool stairs = (w.Stairs != null || prior.Stairs != null) && Math.Abs(delta.X) > 20;
            var ladder = Math.Abs(delta.Y) > 45 && Math.Abs(delta.X) < 42 && !stairs
                ? FindLadder(w, prior, pos, previous) : null;
            void Add(Vector2 target, RouteAction action, RouteTag tags, RouteInteraction? interaction = null)
            {
                cost += Vector2.Distance(previous, target);
                previous = target;
                var vessel = last ? hull?.Submarine : w.Submarine;
                result.Add(new(target, w.ID, tags, action, vessel?.ID, hull?.ID, interaction, cost));
            }

            if (ladder != null && (!water || !prior.IsInWater || w.ConnectedDoor != null))
            {
                if (!profile.CanClimb || !profile.CanInteract || ladder.NonInteractable) return false;
                if (climbing != ladder)
                {
                    var select = new Vector2(ladder.WorldPosition.X, previous.Y);
                    Add(select, RouteAction.Climb, RouteTag.Climb, new(RouteOperation.Ladder, select, ladder.ID, ladder.ID));
                }
                climbing = ladder;
            }
            else if (climbing != null)
            {
                Add(previous, water ? RouteAction.Swim : RouteAction.Walk, water ? RouteTag.Swim : RouteTag.Walk);
                climbing = null;
            }

            if (!last && w.ConnectedDoor is { } door)
            {
                if (door.Impassable || door.Item.ID == request.DeniedPassage) return false;
                if (!door.IsFullyOpen && !door.IsBroken)
                {
                    if (!profile.CanInteract || !Passage(door, previous, profile.InteractionRange, out var op)) return false;
                    Add(op.Position, RouteAction.Door, climbing != null ? RouteTag.Climb : RouteTag.Walk, op);
                }
            }
            if (climbing != null) Add(pos, RouteAction.Climb, RouteTag.Climb);
            else if (water && profile.CanSwim) Add(pos, RouteAction.Swim, RouteTag.Swim);
            else if (!profile.CanWalk) return false;
            else if (stairs) Add(pos, RouteAction.Stairs, RouteTag.Stairs | RouteTag.Walk);
            else if (delta.Y < -70 && Math.Abs(delta.X) < 48) Add(pos, RouteAction.Drop, RouteTag.Platform);
            else if (LowCeiling(w, previous, pos, profile))
            {
                if (!profile.CanCrouch) return false;
                Add(pos, RouteAction.Crouch, RouteTag.Walk | RouteTag.Floor);
            }
            else Add(pos, RouteAction.Walk, RouteTag.Walk | RouteTag.Floor);
        }
        if (climbing != null)
            result.Add(new(previous, 0, RouteTag.Walk, RouteAction.Walk,
                result[^1].SubmarineId, result[^1].HullId, Cost: cost));
        nodes = result.ToImmutable();
        return true;
    }

    private static Item? FindLadder(WayPoint w, WayPoint prior, Vector2 pos, Vector2 from)
    {
        if ((w.Ladders ?? prior.Ladders)?.Item is { } linked) return linked;
        foreach (var item in Item.ItemList)
        {
            if (item.Removed || item.Submarine != w.Submarine || Math.Abs(item.WorldPosition.X - pos.X) > 24 ||
                item.GetComponent<Ladder>() == null) continue;
            var r = item.WorldRect;
            if (Math.Max(pos.Y, from.Y) <= r.Y + 20 && Math.Min(pos.Y, from.Y) >= r.Y - r.Height - 20) return item;
        }
        return null;
    }

    private static bool LowCeiling(WayPoint w, Vector2 a, Vector2 b, NavigationProfile p)
    {
        if (Math.Abs(a.Y - b.Y) > 48) return false;
        float halfWidth = p.GroundedSize.X * .5f;
        // A waypoint's marker center can sit below the upright collider. On a deck use
        // the actual floor and character center height when checking head clearance.
        float center = Math.Min(a.Y, b.Y);
        if (w.CurrentHull is { } hull)
        {
            var room = hull.WorldRect;
            float upright = room.Y - room.Height + p.GroundCenterHeight;
            if (Math.Abs(center - upright) < p.GroundedSize.Y * .25f) center = upright;
        }
        foreach (var wall in Structure.WallList)
        {
            if (wall.Submarine != w.Submarine || wall.Removed || wall.IsPlatform || wall.StairDirection != Direction.None) continue;
            var rect = wall.WorldRect;
            float clearance = rect.Y - rect.Height - center;
            if (clearance > 0 && clearance < p.GroundedSize.Y * .5f + 3 &&
                rect.X < Math.Max(a.X, b.X) + halfWidth && rect.Right > Math.Min(a.X, b.X) - halfWidth) return true;
        }
        return false;
    }

    private static bool Passage(Door door, Vector2 from, float range, out RouteInteraction op)
    {
        op = default;
        if (range <= 0 || !float.IsFinite(range) || door.IsStuck || door.IsJammed) return false;
        var item = door.Item;
        var center = item.WorldPosition;
        var axis = door.IsHorizontal ? Vector2.UnitY : Vector2.UnitX;
        float side = Math.Sign(Vector2.Dot(from - center, axis));
        if (door.HasIntegratedButtons && door.ToggleWhenClicked && !item.NonInteractable)
        {
            var approach = center + axis * side * Math.Min(48, range * .6f);
            if (!door.IsHorizontal) approach.Y = from.Y;
            op = new(RouteOperation.Manual, approach, item.ID, item.ID);
            return true;
        }
        var button = item.GetConnectedComponents<Controller>().Where(c => !c.Item.Removed && !c.Item.NonInteractable &&
                !c.IsOutOfPower() && Vector2.Dot(c.Item.WorldPosition - center, axis) * side >= 0)
            .MinBy(c => Vector2.DistanceSquared(c.Item.WorldPosition, from));
        if (button == null) return false;
        var target = button.Item.WorldPosition;
        if (!door.IsHorizontal) target.Y = from.Y;
        op = new(RouteOperation.Button, target, button.Item.ID, item.ID);
        return true;
    }
}
