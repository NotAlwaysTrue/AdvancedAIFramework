# Navigation for Barotrauma mods

AAF uses Barotrauma's WayPoint graph in single player and on the multiplayer server. It needs no extra mod for live navigation. Interior destinations move with their submarine. On a boat without connected path waypoints, queries can return `Unreachable`. A mod may still supply its own route or use basic movement.

## Choose how to move

Use [the contract](PERCEPTION.md) in the strategy and retain the navigation service in the host. Use System.Numerics.Vector2 display units for policy positions.

| Goal | Strategy request | Simulation-side setup |
| --- | --- | --- |
| Stop or move | Movement.Stop or Movement.Walk with direction | The host owns character input |
| Supplied positions | Movement.FollowPath | Call CharacterAgent.SetPath with the ordered points |
| Explicit destination | Movement.Navigate with point | The selected service plans and rechecks movement |
| Station | Movement.Navigate with the declared task point and Station | A team master validates the reservation |

## Request a route

```csharp
return ValueTask.FromResult(new ActionIntent(Movement.Navigate, point));
```

Only Self.Arrived reports arrival. Keep path costs, item tracking, dynamic obstacles and reachability in the host. The executor can use live information. The remaining service notes describe privileged game integration and diagnostics.

## Door waits, platform drops and pet shafts

PFO 2.2.0 supplies API 3.0.0-preview.2. For host options and query flags see [the bridge migration guide](COMPAT.md#move-from-pfo-api-2-to-3).

When a sensor starts opening a door, CharacterAgent holds its position until the door and gap are clear. It requests a fresh route before crossing. A timeout excludes the passage temporarily. Platform drops check current support and velocity before release and restore platform collision below the departure surface.

To allow a walking pet without ladder ability to descend, construct `new CharacterAgent(pet) { EnablePetShaftDescent = true }`. This requires a traversable opening. The host controls hatch access separately. While descending through a narrow open hatch, a wide fish-type pet turns its collision capsule upright and falls under gravity. This option grants no ability to ascend.

In multiplayer the server owns the route and movement. Remote clients use the replicated platform release state, downward velocity and live open hatch to keep the capsule aligned during descent. The game does not transmit the host option itself. This posture adjustment can also apply to other non-player, non-climbing pets meeting the same physical conditions. It does not grant the client navigation authority.

## Input resources and ladder fire

A step grants movement and platform control first. Interaction and obstacle clearance take precedence over equipment, aim or attack. Gun handling requests the actual hand slots together with aiming, cursor and facing. A trigger additionally needs Shoot. A write conflicts with another write or a retained resource. Preserving the same secondary selection allows climbing and aiming to coexist. Movement steering writes facing only when targeting and external input leave it free. Read `ControlSnapshot.Input` or `CharacterAgent.LastInput` for the last submitted decision, resource masks, blocker and ladder phase. Use `RequestEvents` to confirm the component result.

Set `EnablePolicyCombat` and `EnableLadderFire` on a CharacterAgent. For a direction or point request also enable `EnableDirectedFire`. Send Motion.Navigate with the same goal version and a Policy attack. Preserve its sequence and deadline across policy updates. LadderFire in ControlCapabilities indicates configuration only. Eligibility requires a current, complete path from the built-in interpreter or a validated service supplying SegmentConstraints. Manual paths, custom waypoint interpretations, native combat, simplified physics, wet climbs and uncertain occupancy cannot authorize a pause.

The actor must already hold one loaded, non-charging firearm. A clear visual or directed shot can brake once per traversal of a dry ladder, away from exits and platforms. Two stable physical samples and an aiming step precede a trigger attempt. Stabilization is limited to 0.45 simulation seconds and the stop to 0.9 seconds. Loss of a valid request, ladder, clearance, exclusive passage or route ends the stop. The navigator keeps its route. A stopped step never extends a combat deadline.

A new team plan may continue a pause while the same actor retains control on the same route and ladder. Repeat the same Once request with its original sequence. Engage may refresh its sequence for the same attack. Changing aim, target or contact authorization ends the pause. Each simulation step still needs a valid current plan. The initial deadline, elapsed stop time and one-stop limit survive plan changes.

For Once, Engage, Reload and Resupply, repeating the latest unchanged request after completion or expiry keeps the original request identity. The action stays terminal and the accompanying movement can continue. Use a higher sequence to issue a new action. Reusing the old sequence with changed parameters still fails validation.

Set ActionLifetime long enough for braking and aiming. At 10 Hz the default three decision periods give 0.3 simulation seconds. A climb that needs 0.45 seconds to settle can legitimately time out under that limit. The laddergroup trial uses three seconds for successful cases, subject to the separate request deadline and the 0.9 second stop limit.

## Character control

Use CharacterPolicies.TryBind and report explicitly supplied orders. The runtime checks its internal control epoch and the current binding before executing each action. Use Ownership.Keep, Return, ReturnOnArrival and Retake. A returned member waits for retake. Stop renewing actions to let their authorization expire.

### Directed shots and cover

Use Fire with Attack.Once or Attack.Engage and one of a current ContactKey, an explicit point or a direction and distance. The agent must grant policy combat and any directed or cover-fire options. The executor rechecks target authorization, friendliness, occlusion, weapons and projectile safety. Thermal contacts require working equipment and expire with observation. Sequence numbers identify logical requests. Renew a pending single attempt with the same sequence. Only a new order gets a new sequence. A strategy receives acceptance or observable execution. Exact reasons, target identities and damage stay in the host.

### Policy requests for ammunition

Request Attack.Reload or Attack.Resupply. The executor selects and checks live supplies. A policy can see its own loaded rounds when enabled. Locker identities, routes and hidden quantities are unavailable. The details below refer to host navigation capabilities.

## Obstacle clearance

Destruction is disabled by default. For a standalone path query, set `NavigationRequest.AllowedDestruction`. On a successful result check `IsPartial` before using the endpoint. Check `RequiresDoorWait` first. A destructive approach ends at the working position for a single `DestructionTarget`. See [PFO API 3 migration](COMPAT.md#move-from-pfo-api-2-to-3) for terminal waits and platform drops. A later obstacle can still make the destination unreachable. Costs always describe complete routes.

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

When the API 3 bridge is active, AAF leaves the built-in WayPoint service and interpreter uninitialized. Both vessels need interior meshes prepared at round start. For a complete docked transfer the agent requires a PFO path with a `Dock` action and no sea, exterior or terrain nodes. It also checks that the projected interior destination belongs to the requested vessel. The agent rejects unsuitable routes before operating a door and retries within the existing query timeout. Standalone queries still describe all routes allowed by the profile, including swimming outside.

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
* [AAF - Compat](COMPAT.md) ships inside AAF and automatically registers the PFO adapter when a compatible API 3 provider is enabled. Changing providers advances `NavigationServices.Version`. Losing the PFO session leaves no WayPoint fallback. With PFO disabled, AAF uses the default service.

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
