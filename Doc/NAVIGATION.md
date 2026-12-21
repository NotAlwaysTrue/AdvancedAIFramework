# Navigation for Barotrauma mods

AAF uses Barotrauma's WayPoint graph in single player and on the multiplayer server. It needs no extra mod for live navigation. Interior destinations move with their submarine. On a boat without connected path waypoints, queries can return `Unreachable`. A mod may still supply its own route or use basic movement.

## Choose how to move

| Input from your mod | Character setup | Policy action |
|---|---|---|
| Direction or posture | Bind a [CharacterAgent](../CsProjectSource/SharedProject/SharedSource/Navigation/CharacterAgent.cs) | `Walk`, `Swim`, `Climb`, `Drop` or `Stop` |
| Ordered world positions | Call `SetPath` | `FollowPath` |
| Route nodes with interactions | Track items and call `SetRoute` | `FollowRoute` with a goal |
| Fixed point or item | Track the original item if applicable | `Navigate` with a goal |

Use the [navigation contracts](../CsProjectSource/SharedProject/SharedSource/Navigation/Contracts.cs) for all four cases. Set up the character on the simulation thread. Read `snapshot.Movement.Progress` in the policy. A successful path query means the service found a route. Wait for `Progress.Arrived` to report arrival.

## Request a route

For normal execution a policy returns the same intent each decision while pursuing a fixed destination.

```csharp
var movement = new Intent(snapshot.Movement.Version, Motion.Navigate, default)
{
    Goal = new NavigationGoal(destination, goalVersion),
    Station = "workbench",
    ReservationVersion = leaseVersion,
    AllowReplan = true
};
return new ControlIntent(movement, snapshot.Epoch);
```

Use `AdvancedAIFramework.Navigation` for these types. Positions default to world coordinates in display units. Register any goal item with `CharacterAgent.TrackItem` on the simulation thread before binding. The framework validates the original entity and only drives the owning character while authorized.

## Character control

Bind an `IPolicy<ControlSnapshot, ControlIntent>`. Keep game objects on the simulation thread. An ordinary decision returns the authorized movement and the observed epoch. The default source is Off. Changing the combat request leaves the navigation generation and station lease alone.

```csharp
var m = snapshot.Movement;
var p = m.Progress;
var stop = new Intent(m.Version, Motion.Stop, default);
if (snapshot.Returned)
    return retake ? new ControlIntent(movement, snapshot.Epoch, ControlOrder.Retake)
                  : new ControlIntent(stop, snapshot.Epoch);
if (p.Arrived && p.GoalVersion == goalVersion)
    return new ControlIntent(stop, snapshot.Epoch, ControlOrder.Return)
        { ReturnCondition = new(p.Generation, p.GoalVersion) };
return new ControlIntent(movement, snapshot.Epoch);
```

An unconditional Return uses the same empty Stop without a condition. AAF releases its route and inputs, keeps the binding observable and increments the epoch. An accepted Retake starts a new generation. Pausing suspends observation and preserves the explicit return lock. A temporary combat yield has `Returned == false`. Check `LastControl.Previous` for the original navigation outcome and use a task progress reader for business completion.

Enable `EnablePolicyCombat` on a human binding. Register candidates with `agent.TrackCharacter(character)` after binding. Select a visible token from `snapshot.Targets`. Calling `UntrackCharacter` retires the token. A new entity with the same numeric ID cannot inherit it.

```csharp
var request = new CombatRequest(++sequence, AdvancedAIFramework.Navigation.CombatAction.Engage,
    chosenToken, snapshot.SimulationTime + 0.2);
return new ControlIntent(movement, snapshot.Epoch, Source: CombatSource.Policy, Request: request);
```

The policy executor checks both hands, ordinary inventory slots and one level of accessible carried storage for weapons suitable for the visible hostile. It ranks each positive `CombatPriority` by `CombatPriority / (1 + secondsUntilReady)`. A ready weapon keeps its full rating. Ties favor equipped items, then the right hand or the first stored candidate. Non-positive ratings stay unchanged.

For a stored gun or melee weapon, the native cooldown estimate is `max(remainingCooldown, min(Reload, 1 second))`. A weapon with a 0.5-second reload draws in 0.5 seconds when ready. If it still has 1.5 seconds of cooldown, the wait remains 1.5 seconds. Once equipped, the executor uses the live timer each step, including changes made by a plugin.

For guns and tools, the equip rotation runs alongside the cooldown. The estimate takes the longer of the two remaining times. A gun then needs its missing charge, including any charge lost while waiting. An aimed melee weapon needs the remaining swing wind-up to π/4 at 3 radians per second. A priority 99 coil rifle with a 1-second draw and a 0.25-second charge scores 44 while stored and 99 when fully charged and ready. Turning, muzzle alignment and line of fire are checked separately, so the shot can take longer.

An upgrade must fit the available hand slots. The executor tries an empty hand first, then replaces the weaker hand. A two-handed weapon needs both hands. If displaced items cannot be stowed safely, the executor skips that upgrade. A successful equip reports `Deferred` with reason `Equipping`. The executor respects native delays and checks aim and safety again before use. During cooldown or wind-up the other ready hand can attack without replacing the better weapon. The executor uses only the selected component. It does not fetch items from the world, pursue or switch targets.

* `MeleeWeapon` can wind up while closing. A swing needs sufficient reach, a clear arc and any required contents. A swing in progress blocks both hands.
* `RangedWeapon` needs a suitable loaded projectile and any other required contents. The default engagement limit is 1,000 display units. The executor waits through reload cooldown and drives native charging while the line of fire stays clear.
* `RepairTool` needs positive combat priority, a usable environment, sufficient range and any required fuel. This includes welding tools and flamers. Use `Engage` for sustained output.

An empty `RangedWeapon` can compete for selection when the actor carries supplies for all missing `Contained` requirements. AAF checks ordinary slots first, then one level of accessible carried storage. It respects item restrictions and target slots, skips locked storage and headsets, and leaves ammunition in other weapons alone. AAF equips a stored gun before loading it and checks supplies again in hand. A usable gun keeps its current ammunition.

Each reload inserts one item per missing requirement, such as a magazine, a loose round, or a spear and a battery together. A single replacement can trade slots with a depleted magazine. For stacked spares the actor needs room to stow the spent magazine. Without a safe destination the executor skips that reload. A successful transfer reports `Deferred / Reloading`. Cancelling the request leaves the loaded items in place.

Selection and execution both use `max(remainingCooldown, Reload)` for a reload. This overlaps the draw and shot timers. The live gun timer then counts down while the actor can aim or use the other hand. The executor checks projectile selection, charge and line of fire again before firing. Allow time for all these steps in the action and request deadlines.

Plugin subclasses are found through the base component type and receive the same native `Use` call. A ranged subclass that supplies a public instance `Projectile FindProjectile(bool triggerOnUseOnContainers)` controls ammo selection, including when the method is inherited from an intermediate class. AAF passes `false` during checks and respects a null result. The weapon still has to satisfy its configured contained-item requirements. A non-projectile subclass such as the vanilla paint sprayer stays ineligible.

Shots and tools wait for muzzle alignment and check for walls and intervening bodies up to the target. Spread, penetration, blast effects and later movement can still cause collateral damage. `Executed` records a swing start or successful component use. Damage requires separate evidence.

`EngageOnce` spends its single attempt at the swing, shot or tool activation. Equipping, reloading, aiming and charging do not consume it. `Engage` can try once per step. A new target or renewal needs a larger positive sequence. Repeating an identical request cannot extend its original action or group deadline. Return, cancellation and source changes end the request. Select [Vanilla](VANILLA-COMBAT.md) explicitly to enable native decisions.

Read `ControlEvents`, `RequestEvents`, `Receipts` and `CombatEvents` with independent cursors. Save each page's `Next`. On `ScopeChanged`, discard prior episode state. Record missing ranges before consuming retained events. Request sequence numbers and event cursor numbers are independent.

## Obstacle clearance

Destruction is disabled by default. For a standalone path query, set `NavigationRequest.AllowedDestruction`. On a successful result check `IsPartial` before using the endpoint. A partial path ends at the working position for a single `DestructionTarget`. A later obstacle can still make the destination unreachable. Costs always describe complete routes.

For `Motion.Navigate`, supply a simulation-thread handler when constructing the agent and opt in on each goal. For example, a mod that implements `UseValidatedTool` for doors and structural walls can use the following setup.

```csharp
var agent = new CharacterAgent(actor) { ClearObstacle = UseValidatedTool };
var goal = new NavigationGoal(destination, goalVersion)
{
    AllowedDestruction = NavigationDestruction.Door | NavigationDestruction.Wall
};
```

The handler takes `(AICharacter actor, NavigationDestructionTarget target, float deltaTime)` and returns `ClearanceResult`. It runs once per authorized control tick at the working position, while `Progress.State` is `Clearing` and `Progress.Arrived` is false. Read `Progress.DestructionTarget` for the current plan. The handler receives the current world aim point on moving vessels. Check live permissions, tool, fuel, reach, line of sight and the exact target before acting. AAF does not apply damage itself.

* `Door` and `Item` identify the blocking item. `Wall` identifies the structure and zero-based section. For `LevelWall` and `LevelObject`, reacquire the live target at `AimPoint` because there is no entity ID.
* Return `Working` to continue or `Cleared` to wait for a newer snapshot and replan to the original goal. AAF limits work to 20 simulation seconds per goal and target, shared across sections of one wall. Targets without an ID share the limit per kind.
* Return `Denied` to exclude that door and replan, or stop for other targets. A missing handler, an ordinary WayPoint search or an interior docking transfer uses ordinary routes only.

## Moving and docked submarines

Call `agent.SetGoal(worldPosition)` once on the simulation thread. AAF finds the hull at that point and stores the position relative to its submarine. `SetGoal(item.WorldPosition, item)` uses the item's submarine and tracks the item. Return `new NavigationGoal(snapshot.Goal, snapshot.Version, snapshot.Target)` in the policy. Both `snapshot.Position` and `snapshot.Goal` are current world positions. Vessel movement alone keeps the same navigation generation.

When sending a goal through a delayed or group decision, capture a stable value on the simulation thread. For example, after tracking a locker, pass this goal to the policy.

```csharp
var goal = new NavigationGoal(locker.Position, goalVersion, locker.ID)
{
    SubmarineId = locker.Submarine?.ID
};
```

* With `NavigationGoal.SubmarineId`, supply the entity's local `Position` in display units. This includes the game's hidden submarine offset. To convert a world point, subtract `submarine.Position`. Keep the goal and its version stable until the assignment changes.
* An unconfigured `Navigate` goal without a frame binds to the hull at execution start. Use `SetWorldGoal(worldPoint)` or `new NavigationGoal(worldPoint, version) { WorldFixed = true }` for a fixed map location, including one currently inside a boat. Leave `SubmarineId` unset for that mode.
* `SetPath` and `SetRoute` take world positions at setup. Each node binds separately. A `RouteNode.SubmarineId` identifies the owner of a world point. An operation's approach point follows the interaction object. Moving the object within the boat, transferring it into inventory or replacing its ID invalidates the original interaction.
* At a docking passage, AAF uses Barotrauma's relative coordinate conversion to approach the next boat's route node. Losing the connection before transfer invalidates the route. PFO-backed `Navigate` stops with `Unreachable` if the boats disconnect. The built-in service replans and a supplied route obeys `AllowReplan`. A vessel-bound station requires arrival on its own boat.

Services receive world positions. Include vessel or hull IDs on interior nodes. By default AAF uses the vessel positions at submission to convert returned nodes. If a provider captures its nodes later, supply `NavigationResult.SubmarineOrigins` with each vessel's `Position` at capture, including the owners of interaction objects. The built-in WayPoint service refreshes execution endpoints when the queued search runs. Standalone cost and preview requests remain world snapshots.

When PFO is enabled, AAF leaves the built-in WayPoint service and interpreter uninitialized. Both vessels need interior meshes prepared at round start. For a docked transfer the agent requires a PFO path with a `Dock` action and no sea, exterior or terrain nodes. It also checks that the projected interior destination belongs to the requested vessel. The agent rejects unsuitable routes before operating a door and retries within the existing query timeout. Standalone queries still describe all routes allowed by the profile, including swimming outside.

## Cost selection and preview

Capture a value-only `NavigationRequest` using the character's profile, start and destination. Submit it through `NavigationServices.Current`. A mod can call the asynchronous methods from another thread using only these values. Keep the service version, round, target identity and decision generation with the request and recheck them before consuming results.

```csharp
long version = NavigationServices.Version;
var service = NavigationServices.Current;
if (service == null) return;
long round = service.RoundId;
var costs = await service.CostsAsync(requests, token).ConfigureAwait(false);
if (version != NavigationServices.Version || service != NavigationServices.Current ||
    round != service.RoundId || token.IsCancellationRequested) return;
// Check each status, round and frame before returning values to a policy.
```

* `CostsAsync` returns one entry per input in order. `FindPathAsync` returns immutable route nodes. Built-in costs sum the lengths of the interpreted segments in display units. Compare costs within one provider. On success `SubmitFrame` is the enqueue frame and `SnapshotFrame` the actual search frame. These can differ for each result in a batch.
* The built-in service searches the WayPoint graph directly on the simulation thread. It does not set an AI steering path, select an item or issue movement commands. It admits up to 256 outstanding requests. Each update starts at most eight searches and checks a two-millisecond time budget between them. A single synchronous search or interpreter may exceed this budget. Never wait synchronously for a queued request on the simulation thread.
* Handle temporary `NotReady` and `QueueFull` by retrying later. Cancellation returns `Cancelled`. Switching away drains pending built-in queries as `RoundEnded`. At round end the service is released. Stale requests cannot authorize actions in the next round.
* [AAF - Compat](COMPAT.md) ships inside AAF and automatically registers the PFO adapter when a compatible 2.0 provider is enabled. Changing providers advances `NavigationServices.Version`. Losing the PFO session leaves no WayPoint fallback. With PFO disabled, AAF uses the default service.

## Select a service

Use `NavigationServices.Register(service)` to supply an `INavigationService` for the round. There is one preferred slot shared with the PFO integration. A second registration throws `InvalidOperationException`. Dispose the registration when the round ends or your plugin unloads. The built-in service resumes when the slot becomes free. If you only need to translate path nodes, register an interpreter instead.

## Interpret an external path

Use `IRouteInterpreter<TPath>` when a mod owns a path format. No custom service, controller or Harmony patch is required. The following example accepts a mod's own list of walk targets.

```csharp
using AdvancedAIFramework.Navigation;
using Microsoft.Xna.Framework;
using System.Collections.Immutable;

public sealed record Patrol(ImmutableArray<Vector2> Points);

public sealed class PatrolReader : IRouteInterpreter<Patrol>
{
    public bool TryInterpret(NavigationRequest request, Patrol path, out ImmutableArray<RouteNode> nodes)
    {
        nodes = [];
        if (!request.Profile.CanWalk || path.Points.IsDefaultOrEmpty) return false;
        var steps = ImmutableArray.CreateBuilder<RouteNode>(path.Points.Length);
        foreach (var point in path.Points)
            steps.Add(new RouteNode(point, 0, RouteTag.Walk, RouteAction.Walk));
        nodes = steps.MoveToImmutable();
        return true;
    }
}
```

Store `RouteInterpreters.Register<Patrol>(new PatrolReader(), priority: 10)` in a field of the plugin and dispose the returned registration when unloading. Registrations persist across rounds. The following call belongs in an active single-player or server simulation update.

```csharp
if (RouteInterpreters.TryInterpret(request, patrol, out var nodes))
{
    agent.SetRoute(nodes);
    // Bind this agent to a policy returning Motion.FollowRoute with a goal at nodes[^1].Position.
}
```

Registration dispatch uses the exact generic path type. A higher priority runs first, with earlier registrations winning ties. Returning false, throwing an exception, or supplying empty or malformed nodes passes control to the next reader. Interpretation returns false outside the active simulation thread. Keep callbacks short, read-only and synchronous. Never retain game objects in worker tasks. AAF clears registrations on plugin unload.

The built-in query sends its real path through `RouteInterpreters.TryInterpret<IReadOnlyList<Barotrauma.WayPoint>>`. Register this exact type to customize waypoint interpretation. When every extension declines, AAF calls its built-in interpreter. Within a decorator, call `RouteInterpreters.TryInterpretDefault<IReadOnlyList<Barotrauma.WayPoint>>(request, path, out var nodes)` to reuse the standard door, hatch, ladder, swim and ground conversion without re-entering the registry. PFO supplies its own interpreted nodes.

For a supplied path, track the original interaction objects and passage items on the agent before binding. Door operations use the door **item** ID as the passage, including hatches. A button's object ID is separate. A ladder uses the same item ID for both. A position on an interaction node denotes the actor's approach point. Keep the final node within goal tolerance. Runtime access checks still apply and manual routes only replan if the intent enables `AllowReplan`.
