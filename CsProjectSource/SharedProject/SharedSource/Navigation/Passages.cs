using Barotrauma;
using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public sealed partial class CharacterAgent
{
    public bool CoordinatePassages { get; init; }
    public static IPassageReservationService PassageReservations { get; set; } = new PassageCoordinator();
    private float queued;
    private ushort? reservation;
    private void ReleasePassage()
    {
        if (reservation.HasValue) PassageReservations.Release(actor.ID);
        reservation = null;
        queued = 0;
    }
    internal static bool Reevaluate(ref float queued,float dt) => (queued += dt) >= 5;
    internal static bool InCorridor(Vector2 point,Vector2 a,Vector2 b)
    {
        var delta = b-a;
        float u = Math.Clamp(Vector2.Dot(point-a,delta)/Math.Max(1,delta.LengthSquared()),0,1);
        return Vector2.DistanceSquared(point,a+delta*u) < 36*36;
    }
    private bool AwaitPassage(float dt)
    {
        if (!CoordinatePassages) return false;
        foreach (var passage in passages)
        {
            if (passage.Node < Progress.Node || passage.Node >= route.Length) continue;
            var bound = route[passage.Node];
            var shift = bound.Point.World-bound.Node.Position;
            var a = passage.Entrance+shift;
            var b = passage.Exit+shift;
            bool InPassage(Vector2 point) => InCorridor(point,a,b);
            if (reservation != passage.Id && Vector2.DistanceSquared(actor.WorldPosition,a) > 180*180 && !InPassage(actor.WorldPosition))
            { ReleasePassage(); return false; }
            if (reservation != passage.Id) { ReleasePassage(); reservation = passage.Id; }
            bool occupied = Character.CharacterList.Any(c => c != actor && !c.Removed && c.Enabled && InPassage(c.WorldPosition));
            bool inside = InPassage(actor.WorldPosition);
            if (inside) Trace?.Invoke($"inside actor={actor.ID} passage={passage.Id} step={context.SimulationStep} point={actor.WorldPosition} entrance={a} exit={b}");
            if (PassageReservations.Request(actor.ID,passage.Id,context.SimulationStep,occupied,inside))
            { queued = 0; return false; }
            Progress = Progress with { State = NavigationState.Queued, PassageId = passage.Id };
            if (Reevaluate(ref queued,dt))
            {
                Replan("Passage queue timeout",passage.Id);
                return true;
            }
            // Do not let waiting consume the locomotion stall budget.
            stalled = 0;
            return true;
        }
        ReleasePassage();
        return false;
    }
}
