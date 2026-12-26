using AdvancedAIFramework.Contracts;
using System.Collections.Immutable;
using System.Numerics;

namespace PolicyProbe;

public enum LadderCase { Solo, Team10, Team4, Pair, Refresh, Redirect, Expire, Cancel, ExpireOnce }

// The same decision runs for the solo actor and the first team member.
public sealed class LadderPolicy(Vector2 goal, float originY, Vector2 direction, LadderCase test)
    : ICharacterPolicy, ITeamPolicy
{
    private ActionIntent Decide(ObservationFrame frame)
    {
        var move = new ActionIntent(Movement.Navigate,goal);
        if (!frame.Self.Climbing || frame.Self.Position.Y-originY is not (>700 and <1000) ||
            frame.Combat.Outcome == Outcome.Performed) return move;
        bool refresh = test is LadderCase.Refresh or LadderCase.Expire or LadderCase.Redirect;
        if (frame.Combat.Sequence > 0 && test == LadderCase.Cancel) return move;
        var aim = test == LadderCase.Redirect && frame.Combat.Sequence > 0 ? -direction : direction;
        return move with { Fire = new(refresh ? Attack.Engage : Attack.Once,
            refresh ? frame.Step : 1, Direction:aim, Distance:90) };
    }

    public ValueTask<ActionIntent> DecideAsync(ObservationFrame frame, CancellationToken token)
        => ValueTask.FromResult(Decide(frame));

    public ValueTask<ImmutableArray<ActionIntent>> DecideTeamAsync(TeamFrame team, CancellationToken token)
    {
        var shooter = Decide(team.Members[0]);
        if (test != LadderCase.Pair) return ValueTask.FromResult<ImmutableArray<ActionIntent>>([shooter]);
        var peer = team.Members[1];
        var work = new ActionIntent(Movement.Stop);
        if (shooter.Fire.Attack != Attack.None && peer.LastOperation == null)
            work = work with { Operation=new(peer.Operations.Single(),1,"sample") };
        return ValueTask.FromResult<ImmutableArray<ActionIntent>>([shooter,work]);
    }
}
