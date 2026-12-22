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

## Input resources and ladder fire

A step grants movement and platform control first. Interaction and obstacle clearance take precedence over equipment, aim or attack. Gun handling requests the actual hand slots together with aiming, cursor and facing. A trigger additionally needs Shoot. A write conflicts with another write or a retained resource. Preserving the same secondary selection allows climbing and aiming to coexist. Movement steering writes facing only when targeting and external input leave it free. Read `ControlSnapshot.Input` or `CharacterAgent.LastInput` for the last submitted decision, resource masks, blocker and ladder phase. Use `RequestEvents` to confirm the component result.

Set `EnablePolicyCombat` and `EnableLadderFire` on a CharacterAgent. For a direction or point request also enable `EnableDirectedFire`. Send Motion.Navigate with the same goal version and a Policy attack. Preserve its sequence and deadline across policy updates. LadderFire in ControlCapabilities indicates configuration only. Eligibility requires a current, complete path from the built-in interpreter or a validated service supplying SegmentConstraints. Manual paths, custom waypoint interpretations, native combat, simplified physics, wet climbs and uncertain occupancy cannot authorize a pause.

The actor must already hold one loaded, non-charging firearm. A clear visual or directed shot can brake once per traversal of a dry ladder, away from exits and platforms. Two stable physical samples and an aiming step precede a trigger attempt. Stabilization is limited to 0.45 simulation seconds and the stop to 0.9 seconds. Loss of a valid request, ladder, clearance, exclusive passage or route ends the stop. The navigator keeps its route. A stopped step never extends a combat deadline.

## Character control

Bind an `IPolicy<ControlSnapshot, ControlIntent>`. Keep game objects on the simulation thread. An ordinary decision returns the authorized movement and the observed epoch. The default source is Off. Engagement and tactical reload requests preserve the assigned movement. An explicit resupply request gives the executor a separate trip to a locker.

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

Enable `EnablePolicyCombat` on a human binding. For character attacks, register candidates with `agent.TrackCharacter(character)` after binding. Select a visible token from `snapshot.Targets`. Calling `UntrackCharacter` retires the token. A new entity with the same numeric ID cannot inherit it.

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

### Directed shots and cover

The two extensions are independent and disabled by default. Both use policy combat on a human binding. A direction or point needs no tracked character. A covered character still needs a live token from this binding and episode.

```csharp
var agent = new CharacterAgent(bot)
{
    EnablePolicyCombat = true,
    EnableDirectedFire = true,
    EnableCoverFire = true,
    AllowedSensors = SensorKind.Visual | SensorKind.Thermal
};
```

Choose one request per decision. Keep the original value across repeated decisions for a single attempt. Use a new sequence for a new command, a changed aim or a renewed sustained order. Set the action lifetime and request expiry long enough to draw, load and charge the gun.

```csharp
var until = snapshot.SimulationTime + 2.5;
var shot = CombatRequest.FireDirection(++sequence, CombatAction.EngageOnce,
    new Vector2(1, 0), distance: 600, expiresAt: until);
// Alternatively, use a fixed point supplied by the policy.
var point = CombatRequest.FireAtPosition(++sequence, CombatAction.Engage,
    lastKnownWorldPosition, until);
return new ControlIntent(movement, snapshot.Epoch, Source: CombatSource.Policy, Request: shot);
```

Directions use world axes and move with the shooter's aim source. A point stays fixed in world space, including the origin. The direction must be finite and nonzero. The distance must be positive and at most 1,000 display units. A point outside that limit or too close to the barrel waits for movement. Directed shots reject character, sensor, penetration and supply payloads. Their feedback has no target ID. A wall or another character in the checked segment prevents firing. **The bullet can travel beyond that segment.** A shorter check distance does not shorten its range.

```csharp
// Select a hostile from the tracked contacts in this decision.
var covered = new CombatRequest(++sequence, CombatAction.Engage, contact.Target, until)
{
    AllowedSensors = SensorKind.Visual | SensorKind.Thermal,
    AllowPenetration = true
};
```

`Targets` and ordinary sight history stay visual. Each `Contacts` entry contains a tracked token, a `Sources` mask, the authorized world position and the simulation step. The executor checks the intersection of binding and request permissions, preferring visual sight. Thermal requires a working, equipped head wearable whose resolved StatusHUD configuration declares thermal goggles and a positive range. The range includes its boundary. Hidden thermal signatures cannot grant that source. The authority uses the prefab even on a dedicated server. Only `Visual` and `Thermal` are available for combat.

The executor checks target eligibility and current perception before charging and firing. An obscured target needs both cover permissions. The physical barrel must remain clear. The supported penetration path uses one native hitscan projectile and one ray on the same submarine. AAF orders the native ray hits, counts distinct wall and door bodies, and requires the count to stay below the total and any positive structure limit. Held and stored guns compete on eligible ammunition. The live selector is checked again after a transfer and before use. An intervening character blocks the shot. A ray that can continue beyond the intended target checks the remaining hitscan range for bystanders, conservatively ignoring intervening cover there.

Physical projectiles, multiple shots, unknown stops, custom launch overrides and cross-submarine targets have no penetration approval. Unobstructed ordinary combat keeps its existing behavior. Spread, explosions and target motion can still cause a miss or collateral damage. Read `Sensor` and `WeaponId` on request feedback. Reasons include `SensorLost`, `OutOfRange`, `MuzzleBlocked`, `OccupiedReach`, `InsufficientPenetration` and `UnknownBallistics`. Only local test instrumentation exposes individual collision bodies.

### Policy requests for ammunition

`TacticalReload` and `Resupply` work without an enemy. Neither action fires. The policy decides when to request each action. `Engage` and `EngageOnce` still only reload a gun that cannot fire from its current contents.

`snapshot.Firearms` contains the held guns. Each entry has `WeaponId`, `Ammo` and `Spares`. Pass `gun.Ammo` as a single `AmmoState` value. Its `LoadedRounds` counts live loose rounds. Its `MagazinePercent` reports magazine condition from 0 to 100, or `null` when no magazine containing a projectile is observed. `Spares` counts compatible items carried separately. One magazine counts as one spare.

These values describe physical contents. A mod's projectile selector still determines whether it can fire. Supply a `weaponId` to choose a hand. Omitting it selects the eligible held gun with the highest combat priority. A request stays with that weapon and ends if the actor puts it away.

Create a request once per order and keep returning it until `snapshot.LastTerminal.Sequence` matches. Use the same sequence counter as attacks. For example, keep a nullable `CombatRequest? pending` field per binding and episode. Set `fetch` when the policy wants to collect two spare items. Clear the completed order before starting the next one.

```csharp
var stop = new Intent(snapshot.Movement.Version, Motion.Stop, default);
if (pending is { } active && snapshot.LastTerminal.Sequence == active.Sequence)
{
    pending = null;
    return new ControlIntent(stop, snapshot.Epoch);
}
if (pending == null)
{
    if (snapshot.Firearms.IsDefaultOrEmpty) return new ControlIntent(stop, snapshot.Epoch);
    var gun = snapshot.Firearms[0];
    pending = fetch
        ? CombatRequest.Resupply(++sequence, snapshot.SimulationTime + 15, amount: 2, weaponId: gun.WeaponId)
        : CombatRequest.TacticalReload(++sequence, snapshot.SimulationTime + 3, weaponId: gun.WeaponId);
}
return new ControlIntent(stop, snapshot.Epoch, Source: CombatSource.Policy, Request: pending);
```

- `TacticalReload` tops up a loose ammunition stack one round per eligible step, or exchanges a partial magazine for the fullest available matching magazine with more charge. It keeps the old magazine. An empty gun first uses the ordinary reload checks, including any required battery. The gun's cooldown applies after loading. This action also works alongside a walking or navigation intent.
- `Resupply` requires a plain Stop without a station lease or group resource. Give the request enough time for the trip. Keep submitting the same request before each action or plan expires. For this action only, consecutive authorizations can extend the trip up to its original `ExpiresAt`. A gap, cancellation or terminal result prevents a restart with that sequence. The policy should send its next movement after completion or cancellation.
- Pass `supplyId: cabinet.ID` using the ID of an item registered through `agent.TrackItem(cabinet)` on the simulation thread. Omit it to choose the nearest eligible locker on the actor's current friendly submarine by straight-line distance. An automatic trip can continue to another locker when stock runs out. An explicit trip stays with its designated source.
- The navigator approaches the source. The executor checks identity, position, access, visibility, interaction range and stock before taking ammunition. It takes one matching round or magazine per step into ordinary slots or an accessible carried mobile container. The requested amount counts additional items. Loading them into the gun is a separate action.

`Deferred / SeekingSupply` reports travel. `Executed / Reloading` and `Executed / Resupplying` report inventory operations. Read `WeaponId`, the source `TargetId` for a trip, and cumulative `Transferred` on feedback. Terminal reasons include `Completed`, `AlreadyLoaded`, `NoSupply`, `NoWeapon`, `NoSpace`, `Unreachable`, `Expired` and `Cancelled`. Partial transfers remain with the actor. Check the final count before requesting more.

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
