# Navigation for Barotrauma mods

AAF uses Barotrauma's WayPoint graph in single player and on the multiplayer server. It needs no extra mod for live navigation. A human bot on a stationary submarine is the supported starting point. On a boat without connected path waypoints, queries can return `Unreachable`. A mod may still supply its own route or use basic movement.

## Choose how to move

| Input from your mod | Character setup | Policy action |
|---|---|---|
| Direction or posture | Bind a [CharacterAgent](../CsProjectSource/SharedProject/SharedSource/Navigation/CharacterAgent.cs) | `Walk`, `Swim`, `Climb`, `Drop` or `Stop` |
| Ordered world positions | Call `SetPath` | `FollowPath` |
| Route nodes with interactions | Track items and call `SetRoute` | `FollowRoute` with a goal |
| Fixed point or item | Track the original item if applicable | `Navigate` with a goal |

Use the [navigation contracts](../CsProjectSource/SharedProject/SharedSource/Navigation/Contracts.cs) for all four cases. Set up the character on the simulation thread. Read `snapshot.Progress` in the policy. A successful path query means the service found a route. Wait for `Progress.Arrived` to report arrival.

## Request a route

For normal execution a policy returns the same intent each decision while pursuing a fixed destination.

```csharp
return new Intent(snapshot.Version, Motion.Navigate, default)
{
    Goal = new NavigationGoal(destination, goalVersion),
    Station = "workbench",
    ReservationVersion = leaseVersion,
    AllowReplan = true
};
```

Use `AdvancedAIFramework.Navigation` for these types. Supply world positions in display units. Register any goal item with `CharacterAgent.TrackItem` on the simulation thread before binding. The framework validates the original entity and only drives the owning character while authorized.

For cost selection or preview, capture a value-only `NavigationRequest` using the character's profile, start and destination. Submit it through `NavigationServices.Current`. A mod can call the asynchronous methods from another thread using only these values. Keep the service version, round, target identity and decision generation with the request and recheck them before consuming results.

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
* The built-in service runs a separate character PathFinder on the simulation thread. It does not set an AI steering path, select an item or issue movement commands. It admits up to 256 outstanding requests. Each update starts at most eight searches and checks a two-millisecond time budget between them. A single synchronous search or interpreter may exceed this budget. Never wait synchronously for a queued request on the simulation thread.
* Handle temporary `NotReady` and `QueueFull` by retrying later. Cancellation returns `Cancelled`. Switching away drains pending built-in queries as `RoundEnded`. At round end the service is released. Stale requests cannot authorize actions in the next round.
* [AAF - Compat](COMPAT.md) ships inside AAF and automatically registers the PFO adapter when PathFinding Overhaul 1.1.7 is enabled. Registration takes priority over the default, and disposal restores it. Changing providers advances `NavigationServices.Version`. A query failure stays with the selected provider. With PFO disabled, AAF uses the default service. The same policy and execution contracts apply to both.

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
