# Character data sources and actions

## Device readers in AAF 3

The [examples](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates/tree/main/Examples/CustomExtensions) show a synthetic suit sensor, handheld sonar action and independent patrol. Register an IDeviceReader in a trusted host with DeviceReaders.Register(deviceIdentifier, field, reader). Keep the returned handle and dispose it on unload. Check actual access in CanRead. TryRead must provide a current display value up to 256 characters and reject stale, unpowered or unauthorized data. The framework checks equipment or selection, item condition and registration. Only the resulting Reading reaches a strategy. Provider semantics require review.

Allow-list CustomActionKey on the agent. Choose an Operation from frame.Operations and submit an OperationRequest with a monotonic sequence while stopped. The result contains operation, sequence and success only. A separate authorized reader must deliver any sensor result. Review [the complete migration](PERCEPTION.md).

## Host internals from the previous interface

The following low-level data and executor types remain for host implementations and older white-box tests. The AAF 3 character strategy cannot subscribe to raw sources, return ControlIntent or read CustomDataSnapshot.

## Subscribe and authorize separately

```csharp
var signals = new CustomDataKey("example.sonar","signals",1);
var scan = new CustomActionKey("example.sonar","scan",1);
var agent = new CharacterAgent(bot)
{
    RequestedCustomData = [signals],
    AllowedCustomActions = [scan]
};
```

Both lists default to empty. Each provider and name must contain 1–64 lowercase ASCII letters, digits, dots, underscores or hyphens. Versions are positive integers. Keys match exactly. Document units, freshness, payload format and side effects. Increase the version when changing their meaning. Data and action keys have independent registries. A duplicate registration in the same registry throws and leaves the first registration intact.

Register during plugin initialization. Keep the returned handles and dispose each on unload. During a round make changes on the simulation thread. Registrations can span rounds. Disposing a handle only removes its own registration. Unbinding an owner does not remove its registrations. Do not retain live game objects or use callbacks to submit commands. Callbacks run synchronously in the authority process, so blocking work stalls simulation.

## Read a value

```csharp
sealed class Heat : CustomDataSource
{
    public override CustomDataValue Read(in CustomDataContext c) =>
        CustomDataValue.Number((c.SimulationTime * 10) % 100);
}

// Save the handle in the plugin.
registration = CustomDataSource.Register(new("example.suit","heat-percent",1),new Heat());
```

This example simulates heat. In a device mod read the current equipment and return `CustomDataValue.Unavailable` when absent. A callback must be read-only. Read only samples that the actor is entitled to see. Use `Number`, `Boolean`, `Text` or `Signals`. The per-binding limit is 16 distinct data keys. Text is limited to 1,024 UTF-16 units. Signal lists may contain up to 32 observations. A bearing is a finite nonzero world direction and gets normalized. A position is a finite world point with a nonnegative error radius in display units. Report strength in [0,1] and the original observation step from the current episode. Return an empty signal array for a completed scan with zero hits.

Each scheduled decision captures each distinct key at most once before enrichment. Public `Observe()` skips these reads. Use `with` in enrichers to preserve the snapshot. Batch elements and team members have their own values. Worker policies must use the immutable snapshot and avoid live game access.

| GetStatus | Meaning |
|---|---|
| NotRequested | The key was omitted, or this is a default or diagnostic snapshot |
| Missing | No matching registration survived capture |
| Unavailable | The actor is unavailable, control was returned or the device supplied no value |
| Faulted | This key threw or supplied an invalid value |
| Ready | A typed getter can retrieve the value |

Typed getters return false for missing or mismatched types. Zero, false and empty text are valid values. Custom observations never extend built-in target visibility, thermal contacts or penetration permissions.

## Request an operation

Implement `ICustomActionProvider` and register it with `CustomActions.Register`. Validate parameters without side effects. Create a fresh `ICustomActionExecution` per request. Tick can return Running, Succeeded or Failed with an integer code and short string. Check the device on every tick. Dispose only cleans up. A provider must not write movement, keys, selection or controller state itself. The framework cannot undo an effect a provider already produced.

```csharp
// In a per-binding policy, only when starting a new task.
var action = s.CustomActions.FirstOrDefault(a => a.Key == scan);
if (action == default) return Patrol(s);
pending = new CustomActionRequest(action, ++sequence, s.SimulationTime + 2, "short");
var stop = new Intent(s.Movement.Version, Motion.Stop, default);
return new ControlIntent(stop, s.Epoch) { Custom = pending };
```

Use the scheduled policy or team plan. Direct `ApplyAction` rejects custom requests. The actor must be a controlled human bot. Use Keep, a plain Stop and combat Off. Omit interactions, crouch, other requests and team resource claims. Payload and result are each limited to 1,024 UTF-16 units. Specify at most one visible tracked character or tracked interactable item. An ID in the payload grants no access.

Keep one increasing positive sequence per binding and episode across all custom actions. Save the **entire request** and send it unchanged on each renewal, including across team plans. Each grant expires at the earlier of the fixed request deadline and runtime authorization. A gap ends the request. A larger sequence replaces the old operation. A valid command with no custom request cancels it. Replaying a completed request cannot restart it. Retaking control does not reset the sequence.

Input contention or a missing input phase can defer a tick. Inspect `s.Input`, `s.Custom`, `s.LastCustomTerminal` and `agent.CustomActionEvents.Read(cursor)`. Check for a terminal result before a renewal. Remember which IDs you already consumed. Success holds Stop until the next valid command or expiry. An invalid submission cannot renew an existing grant. Provider exceptions are isolated and diagnostics omit payloads.

## Associate samples with a scan

A device can save `context.Id` from Tick alongside its actual samples. Later its data source returns `CustomDataValue.Signals(samples).WithOrigin(id)`. Scope cached values by actor identity, episode and epoch. Discard stale samples. A policy should require both a successful terminal receipt for the pending ID and `TryGetOrigin(signals, out var origin)` matching that ID before interpreting the scan. A new snapshot may still contain an older reading. Wait with an ordinary Stop for a bounded interval, then fall back. Keep the original sample step and uncertainty.

Only the simulation authority runs the callbacks. The device mod is responsible for synchronizing its game effects. Treat in-process providers as trusted code. Freeze data before handing it to a worker and recheck live permissions before producing any effect.
