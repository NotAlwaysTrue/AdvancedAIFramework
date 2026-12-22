namespace AdvancedAIFramework.Navigation;

[Flags]
public enum InputResource : ushort
{
    None = 0, MoveX = 1, MoveY = 2, Platform = 4, Crouch = 8, Facing = 16, Cursor = 32,
    Aim = 64, Shoot = 128, Use = 256, PrimarySelection = 512, SecondarySelection = 1024,
    LeftHand = 2048, RightHand = 4096, Inventory = 8192,
    Hands = LeftHand | RightHand, Selection = PrimarySelection | SecondarySelection,
    Movement = MoveX | MoveY | Platform, Targeting = Facing | Cursor | Aim
}

public enum InputBehavior : byte
{
    None, External, Navigation, Interaction, Clearance, Equipment, Aim, Attack, Vanilla, Steering, Custom
}

public enum InputBlock : byte
{
    None, Resources, Posture, Operation, Disabled, Segment, Traffic, Budget, Stabilizing,
    Equipment, Aiming, LostAuthority, MissingPhase
}

public enum LadderFirePhase : byte { None, Braking, Settling, Aiming, Firing, Resuming, Cooldown }

/// <summary>Input scheduling, not evidence of a projectile. See RequestEvents for component results.</summary>
public readonly record struct InputDecision(long Step, long Generation, long? Plan, long Sequence,
    InputBehavior Behavior, InputBehavior Blocker, InputResource Granted, InputResource Conflict,
    InputBlock Reason, LadderFirePhase LadderPhase, bool Stopped)
{
    public InputResource External { get; init; }
    public InputResource Navigation { get; init; }
    public InputResource Operation { get; init; }
    public InputResource Action { get; init; }
}

internal readonly record struct InputClaim(InputBehavior Owner, InputResource Writes,
    InputResource Preserves = 0, ushort? Secondary = null)
{
    public InputResource Conflict(InputClaim other)
    {
        var mask = (Writes & (other.Writes | other.Preserves)) | (Preserves & other.Writes);
        if (Secondary != other.Secondary)
            mask |= Preserves & other.Preserves & InputResource.SecondarySelection;
        return mask;
    }
}
