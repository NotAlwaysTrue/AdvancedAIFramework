# Centralized group decisions

## Create a team

Use [AAF 3 contracts](PERCEPTION.md) for characters. The strategy implements ITeamPolicy. It receives a TeamFrame with an immutable array of member frames in roster order and an array of explicitly disclosed TeamTask records. Return one ActionIntent per member. An individual member gets no implicit copy of other members’ readings. Any communication or memory is strategy-owned.

```csharp
if (!CharacterPolicies.TryCreateGroup("Crew", master, new TeamPolicy(), new(),
        out var team, out var error)) return;
foreach (var bot in crew)
{
    var agent = new CharacterAgent(bot);
    if (team.TryBind(bot, agent, out _, out error)) continue;
    team.Dispose();
    return;
}
```

The simulation-side master implements IGroupAgent with an ITeamOrders snapshot. AAF copies the task declarations and lease versions before dispatch. Supply only authorized task names, points, priorities, eligibility and declared reservations. Members request an exclusive station by its name and supplied point. The master validates reservations and frees them on invalidation. Request Ownership.ReturnOnArrival when Self.Arrived is true. Returned members can request Ownership.Retake.

The standalone template demonstrates this interface. It ranks members by distance to the given point. Exact route estimates stay in the host. Generic non-character groups still use AgentRuntime.TryCreateGroup and can provide enrichers. These callbacks are excluded from normal character bindings.

## One round of decisions

1. The registry refreshes every member, including paused members. When due, the group freezes its running roster and captures the master and all members in one simulation step. A pending round skips later due points.
2. Optional member enrichers and the group enricher start synchronously with the base snapshot. Submit same-frame queries before yielding. Each member enricher reserves one query. The group enricher receives the remaining budget and must cap its own submissions. Keep payloads immutable, including nested collections. AAF cannot freeze game objects or mutable data supplied by a mod.
3. Required inputs must be non-null and ready. The simulation continues while the framework joins them. A skipped or cancelled input skips the round. An optional path cost can remain unknown inside a ready global observation. The character adapter supplies only the frozen order list and member observations.
4. One complete request joins the ordinary queue. A group uses one waiting position and one inference slot. `MaxBatchSize` does not divide it. The queue serializes calls to the same policy object even across groups and ordinary agents. Ignoring cancellation holds that slot and lock until the operation exits.
5. On the simulation thread AAF checks the frame, complete key set, expiry and exclusive claims. The optional member `IGroupActionValidator` checks current action eligibility. The master checks live ownership in `ValidatePlan`. Keep validation free of game writes.
6. AAF switches every member's `AgentContext.ActivePlanId`, calls `OnPlanCommitted` to replace reservations, delivers the keyed actions, then runs the first member's simulation callback. Use `OnPlanInvalidated` to free outstanding leases and `OnActionInvalidated` to clear inputs. A delivery or execution fault revokes the plan and triggers replanning. Interactions already performed in the game cannot be rolled back.

## Limits and cleanup

| Group option | Default | Meaning |
|---|---|---|
| `Mode` / `MissingMemberPolicy` | `Centralized` / `RequireAll` | The supported pair. Other enum values fail registration. |
| `DecisionFrequency` | 10 Hz | One simulation clock for the entire group. |
| `ActionLifetime` | Three periods | Starts at capture. A plan may shorten its own `ExpiresAt`. New failures or skips never extend the previous plan. |
| `CollectionTimeout` / `InferenceTimeout` | 500 ms each | Separate wall-clock deadlines. Waiting in the queue consumes simulation lifetime. |
| `MaxMembers` | 128 | Includes paused bindings. Excess registration returns `GroupFull`. |
| `MaxQueriesPerDecision` | 256 | Allows zero. Excess member enrichers return `QueryBudgetExceeded`. |
| `FailureThreshold` | 3 | Repeated collection or inference failures, timeouts and malformed plans stop the group. Transient skips and contention are counted separately. |

For groups with observation queries, a late first exclusive grant can miss every renewal opportunity. If three simulation updates or fewer remain for collection, admission and publication, AAF can defer that grant once and recapture in the normal queue rotation. This requires a missed period, no active plan, no scheduled renewal before expiry and a full lifetime covering at least one period plus those updates. The original deadline remains unchanged. A policy-shortened plan keeps its own deadline and skips this deferral.

Pause or dispose an individual binding to change the running roster. Use `team.Remove(bindingId)` to release a member. Membership, pause, resume and episode changes invalidate the old roster. A group pause retains bindings. A group reset revokes the plan and starts a fresh collection when running. Check `IsValid` and control ownership in the member. The master may also become invalid, which releases the entire group.

Dispose the group to return control and close its sessions. `AgentRuntime.UnbindOwner(owner)` also closes empty groups and returns the number of agent bindings released. Authority loss, round end, content reload and plugin unload stop all groups. Register anew for the next round. To switch to individual control, dispose the old group before calling `TryBind`.

Inspect `AgentRuntime.ListGroups()`, `FindGroup(id)`, `team.Members` and `team.Metrics`. The metrics separate published plans, rejected plans, skipped due points, cancellations, expirations and failures. Stage timings are wall-clock milliseconds. `LastObservationAgeMs` uses simulation time. A timeout can follow an earlier simulation expiry when an operation ignores cancellation.
