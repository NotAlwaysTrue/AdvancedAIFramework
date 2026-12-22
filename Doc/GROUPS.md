# Centralized group decisions

A group is a scheduling unit for agents that must decide together. A master observes shared state on the simulation thread. A background `IGroupPolicy` receives one [immutable snapshot](../CsProjectSource/SharedProject/SharedSource/API/GroupContracts.cs) with every running member. The members keep their own target bindings, receive one action each and perform any continuous work through `ISimulationAgent`.

## Return a station

In the template, call `master.SetOrder(bindingId, ControlOrder.Return)` to release the station on arrival. The master checks the complete movement, epoch and resource token against the frozen observation. A Return uses an empty Stop with its arrival condition and no lease. The station becomes available to the next observation after commit. Other valid leases keep their token. A returned member continues sending empty Keep actions until `ControlOrder.Retake` makes it eligible again. Template team commands authorize movement and handoff only.

The runtime passes the shortened plan expiry to each character. A committed transition can survive later member checks without authorizing its old epoch in a new plan. RequireAll invalidates the plan together. Independent recovery follows dependencies and shared resources. A lost optional combat target ends that request independently of station ownership.

## Create a team

This example belongs in the [AAF template](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates). It uses the template's `MasterAgent` and `TeamPolicy` with AAF's `CharacterAgent` from the [2.1.0-preview reference package](NuGet/README.md). Call it from the authority's simulation thread during an active round. Pass a shared reservation book when several teams compete for the same stations.

```csharp
using AdvancedAIFramework.API;
using AdvancedAIFramework.Navigation;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AAFExample;

static class CrewTeam
{
    public static BindError TryStart(string owner, AICharacter[] crew, Vector2 point,
        TeamReservations reservations, out IAgentGroupHandle<ControlSnapshot, ControlIntent>? team)
    {
        var master = new MasterAgent([new TeamTask("station", point)], reservations);
        var options = new GroupOptions
        {
            Mode = GroupMode.Centralized,
            MissingMemberPolicy = MissingMemberPolicy.RequireAll,
            DecisionFrequency = 10,
            MaxMembers = 100,
            MaxQueriesPerDecision = 150
        };
        if (!AgentRuntime.TryCreateGroup(owner, master, new TeamPolicy(), options,
                out team, out var error, master.Navigation)) return error;

        foreach (var bot in crew)
        {
            var agent = new CharacterAgent(bot);
            if (team.TryBind(bot, agent, out var member, out error))
            {
                master.Track(member.Id, () => agent.Progress);
                continue;
            }
            team.Dispose();
            team = null;
            return error;
        }
        return BindError.None;
    }
}
```

`AgentRuntime.CreateGroup` provides the same setup and throws if registration fails. A new group may have no members and performs no inference until it has a running member. The master has no target. Members share the ordinary target and agent-instance indices, so neither a second group nor a standalone binding can take an occupied target. Only a group's policy can supply actions to its members. An existing `IBatchPolicy` may still combine individually scheduled requests from different capture steps.

## Implement a policy

Build an action for every `GroupMemberKey`. The key contains a binding ID and an episode ID. Copy the entire `GroupFrame` into the plan. The frame includes the authority's round, group, decision, roster revision, capture step, simulation time, resource version and deadline. Member `DecisionId` values are local counters. Never reconstruct keys from game entity IDs.

```csharp
using AdvancedAIFramework.API;

sealed class Nearest : IGroupPolicy<int, int, bool>
{
    public ValueTask<GroupPlan<bool>> DecideGroupAsync(GroupSnapshot<int, int> input,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var best = input.Members.MinBy(m => (Math.Abs((long)m.Observation - input.Global), m.Key.BindingId));
        var plan = new GroupPlan<bool>(input.Frame,
            [.. input.Members.Select(m => new GroupAction<bool>(m.Key, m.Key == best.Key,
                m.Key == best.Key ? "station" : null))]);
        return ValueTask.FromResult(plan);
    }
}
```

Here the global observation is an integer station position. Each member reports an integer position. The closest member receives `true` and the exclusive station claim. The others receive `false`. Output order is arbitrary. A duplicate, extra or missing key, a null action, an invalid deadline or a duplicate exclusive resource cancels publication of the entire plan. Exclusive resource strings use ordinal comparison within a plan. The master owns capacity checks, live ownership and reservations across groups.

## One round of decisions

1. The registry refreshes every member, including paused members. When due, the group freezes its running roster and captures the master and all members in one simulation step. A pending round skips later due points.
2. Optional member enrichers and the group enricher start synchronously with the base snapshot. Submit same-frame queries before yielding. Each member enricher reserves one query. The group enricher receives the remaining budget and must cap its own submissions. Keep payloads immutable, including nested collections. AAF cannot freeze game objects or mutable data supplied by a mod.
3. Required inputs must be non-null and ready. The simulation continues while the framework joins them. A skipped or cancelled input skips the round. An optional path cost can remain unknown inside a ready global observation. The template checks the [navigation service](NAVIGATION.md) version, round and frame and maps each positional result back to a member and station.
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
