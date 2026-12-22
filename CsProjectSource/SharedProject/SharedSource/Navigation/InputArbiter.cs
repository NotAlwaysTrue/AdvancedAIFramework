using R = AdvancedAIFramework.Navigation.InputResource;
using B = AdvancedAIFramework.Navigation.InputBehavior;

namespace AdvancedAIFramework.Navigation;

// Fixed slots encode precedence. A failed grant never leaves a partial hand, cursor or trigger claim.
internal struct InputArbiter
{
    private InputClaim external, navigation, operation, action, steering;
    public readonly R Granted => navigation.Writes | operation.Writes | action.Writes | steering.Writes;
    public readonly B Action => action.Owner;
    public readonly R External => external.Writes;
    public readonly R Movement => navigation.Writes | steering.Writes;
    public readonly R Operation => operation.Writes;
    public readonly R ActionWrites => action.Writes;
    public readonly bool AimFacing => (action.Writes & R.Facing) != 0;
    public B Blocker { get; private set; }
    public R Conflict { get; private set; }

    public InputArbiter(R occupied) => external = new(B.External,occupied);

    private bool Blocked(InputClaim owner, InputClaim request)
    {
        var conflict = owner.Conflict(request);
        if (conflict == 0) return false;
        Blocker = owner.Owner;
        Conflict = conflict;
        return true;
    }

    // Called in this order by the simulation thread. There is no registration order or heap queue.
    internal void Navigate(bool crouch, ushort? ladder)
    {
        navigation = new(B.Navigation, R.Movement | (crouch ? R.Crouch : 0),
            ladder.HasValue ? R.SecondarySelection : 0, ladder);
    }

    internal bool Operate(B behavior, InputResource release = R.None)
    {
        var request = release != R.None ? new InputClaim(behavior,release) :
            new InputClaim(behavior,R.Use | R.Selection | R.Hands | R.Inventory,R.Aim | R.Shoot);
        if (Blocked(external,request) || Blocked(navigation,request)) return false;
        operation = request;
        return true;
    }

    // All combat candidates need a free trigger, targeting and hands before
    // computing projectile paths or pausing the navigator. A probe never grants inputs.
    internal bool CombatAvailable(ushort? ladder)
    {
        var probe = new InputClaim(B.Attack,R.Targeting | R.Shoot | R.Hands,
            R.Inventory | R.Use | R.Selection,ladder);
        return !Blocked(external,probe) && !Blocked(navigation,probe) && !Blocked(operation,probe);
    }

    internal bool TryAction(B behavior, R hands, ushort? ladder = null)
    {
        var request = behavior switch
        {
            B.Custom => new InputClaim(behavior,R.Crouch | R.Targeting | R.Shoot | R.Use |
                R.Selection | R.Hands | R.Inventory),
            B.Equipment => new InputClaim(behavior,R.Hands | R.Inventory,R.Selection | R.Use | R.Aim | R.Shoot),
            B.Vanilla => new InputClaim(behavior,R.Targeting | R.Shoot | R.Hands | R.Inventory | R.Use,R.Selection),
            B.Aim or B.Attack => new InputClaim(behavior,R.Targeting | hands | (behavior == B.Attack ? R.Shoot : 0),
                R.Inventory | R.Use | R.Selection | (behavior == B.Aim ? R.Shoot : 0),ladder),
            _ => throw new ArgumentOutOfRangeException(nameof(behavior))
        };
        return action.Owner == B.None && !Blocked(external,request) && !Blocked(navigation,request) &&
            !Blocked(operation,request) && Accept(request);
    }

    private bool Accept(InputClaim request)
    {
        action = request;
        return true;
    }

    internal bool TrySteer()
    {
        if (((external.Writes | action.Writes | operation.Writes) & R.Facing) != 0) return false;
        steering = new(B.Steering,R.Facing);
        return true;
    }
}
