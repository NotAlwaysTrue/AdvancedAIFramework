# Character policies in AAF 3

Use **3.0.0-preview.3** for the AAF runtime, AdvancedAIFramework.Contracts and AdvancedAIFramework.ReferenceAssemblies. In generated projects, update both package references to this version. Recompile both client and server plugins. The runtime targets Barotrauma 1.15.40.0.

## Assembly boundary

A strategy assembly targets net8.0 and references only .NET and the contract. Declare this property in each strategy project so the package's buildTransitive target rejects extra references with AAF3001.

```xml
<PropertyGroup>
  <TargetFramework>net8.0</TargetFramework>
  <AafPolicyProject>true</AafPolicyProject>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="AdvancedAIFramework.Contracts" Version="[3.0.0-preview.3]" PrivateAssets="all" />
</ItemGroup>
```

The host project references that project, the game libraries and the AAF reference package. Deploy the strategy as an ExtraAssemblyInfo in the host's PluginInfo.xml. AAF supplies the single contract DLL. The host registers the concrete strategy on the simulation thread. AAF checks the compiled reference list again. Keep helpers in the strategy project. Separate helper assemblies are rejected even if they have no game references.

```csharp
using AdvancedAIFramework.Contracts;

public sealed class Wait : ICharacterPolicy
{
    public ValueTask<ActionIntent> DecideAsync(ObservationFrame frame, CancellationToken token)
        => ValueTask.FromResult(new ActionIntent(Movement.Stop));
}
```

Host example using AdvancedAIFramework.API and AdvancedAIFramework.Navigation.

```csharp
var agent = new CharacterAgent(bot)
{
    Vision = new(3000, 150, Windows: true, Period: 3),
    AllowedSensors = SensorKind.Visual | SensorKind.Thermal,
    EnablePolicyCombat = true
};
if (CharacterPolicies.TryBind("Crew", bot, agent, new Wait(), new(), out var handle, out var error))
    agent.ReportOrder(new("investigate", "aft compartment"));
```

The ordinary character path rejects legacy generic binding and observation enrichers with RestrictedPolicyRequired. AgentRuntime still supports unrelated generic work. Old character types remain available to the host for execution, safety checks and diagnostics. Keep mod code that owns game objects, device readers, tasks and custom actions trusted. This is an assembly and data boundary within a shared process. It provides no sandbox for malicious plugins, dynamic loading or reflection.

## What a frame means

- **Scope** contains the round, binding and episode. StartEpisode and ResetEpisode create a fresh scope. EndEpisode also advances the scope for a restricted binding that continues deciding after the episode. Reset policy-owned memory when it changes. Retain facts and decide how to communicate them inside the strategy. AAF keeps transient sensor tracks and delivery state only.
- **Self** gives world position in display units, motion and control flags, skill, arrival and loaded rounds for held firearms when enabled. Automatic combat, supplies and the navigation service can act on host state. A real movement can be observed. Enemy IDs, private route costs, unseen inventory, damage, failure reasons and arbitrary custom return strings are excluded.
- **Knowledge** holds the starting rooms, doors and fixed equipment of the observer's main submarine. Positions are local to the named vessel. The host can append authorized MapPoint values using InitialKnowledge. Review injected facts. A docked vessel receives no automatic disclosure. Verify any later change through a sensor.
- **Contacts** contain a random member-local key, source, last sampled position, uncertainty and step. Enhanced vision checks distance, facing, cone, geometry and windows. EnvironmentVisible can further deny visibility. No automatic smoke or darkness model is assumed. Thermal goggles require a working equipped wearable and a target within configured range that permits thermal imaging. The 32-unit grid has a 23-unit error bound. A source change or loss ends the key. A past event never grants a current target.
- **Sounds** lists continuous cues. Delta contains onsets and actual projectile launches. Hearing uses the AI sound range, listener hearing, sector, room path distance and closed doors. Movement classification is conservative. Mixed cues remain unknown. Estimated range and bearing are quantized. The stored estimate stays fixed for the event. A gun launch is coalesced per weapon and simulation step.
- **Readings** are currently authorized samples with source, instrument or room, field, value and original observation step. Absence means unknown. Past readings in Delta need not be current. The medical scanner uses the nearest visible candidate as simulated focus, filtering through scanner thresholds. It does not reconstruct a player cursor.
  For status monitors use `frame.ReadingCount` and `frame.ReadingAt(index)` to count samples or inspect selected slots. Both use the same ordering and timestamps as `frame.Readings`. The full immutable array is still available and is built on first explicit access. The compact table contains only the rows of the authorized revision. It has no reference to game objects, previous values under a patch, or a mutable device. A `with` expression that assigns `Readings` replaces the compact table.
- **Commands** arrive as Order events. Pass only the stated instruction, subject and optional explicit position. A name alone conveys no live coordinates. A station task is a host-supplied order. It must contain only disclosed data. Never embed a live entity lookup in a property or a task label.
- **Delta** has ascending event sequence numbers and original sampling time. Read snapshots independently of policy frequency. Each binding starts with a history limit of 256 events and one active policy consumer. Large instrument batches can grow the limit to 2,048 events for this scope. Ordinary audio traffic does not expand it. Consecutive sounds with the same step and timestamp can share a header. Each occurrence keeps its measured noise and sequence number, including equal sounds from different shots. Contiguous readings are queued as immutable batches. Each reading uses one sequence number, even when an overflow discards part of a batch. The policy worker reuses the frozen queue segments and prepares shared reading templates for authorized recipients. A delivered page retains no reference to its producer. Each observer keeps its own sequence, sampling times and loss interval. Use `foreach (var e in frame.Delta)` to visit every event in order without building an array. `frame.Delta.Events` remains an immutable array. When events are batched, the first array access materializes the observer's complete event list, so avoid it in hot loops. Group and individual bindings are mutually exclusive for a character. A diagnostic read cannot drain that buffer. Cancellation before invocation leaves the cursor intact. An invocation acknowledges the supplied range even if the action fails later. MissingFrom through MissingThrough is an inclusive loss interval. Resynchronize from the current frame.
- **Combat** reports the last accepted or performed request. Acceptance alone cannot establish continued authorization, target validity or a hit. AAF rechecks observation, identity and executor safety before acting. Terminal reasons remain in host diagnostics.

### Simulation cost and observation timing

VisionSettings.Period controls discovery in simulation steps. A binding scans for new characters on its assigned phase. At the default period of three, the initial frame can lack new contacts for up to two steps. Set Period to one for immediate discovery. A shorter appearance can be missed between scans.

AAF rechecks every tracked contact at least once per period and again before delivery if it has no current-step test. A decision check counts toward that period. Contact.Step equals the frame step for every current contact. The host's ObservedContacts property is only the last sample. Loss events retain the previous observation time and position. Authorization and weapon safety are checked again on execution. Within one synchronous scan, each ray can retest a recent obstruction at its own hit point. A miss, a window or a disabled wall section still requires checking the rest of the segment.

For groups, the observer can collect local wall fixtures once during a scan. This requires both endpoints inside the queried box, a complete result of up to 24 single-child fixtures and no EnvironmentVisible callback. The simulation still tests each segment against the current fixture geometry and evaluates windows and wall sections at the hit point. Longer rays, overflow and unsupported shapes fall back to the world ray. No visibility decision carries over to another segment. The eye and obstruction candidate are discarded before a host visibility callback and all local references are released at the end of the scan.

The simulation thread checks geometry against level, wall and repairable-wall fixtures. Transparent openings use the hit point from the ray itself. A valid blocking hit ends the query. A center ray can be followed by rays to exposed limb extremes, with separate coordinate spaces across vessels. EnvironmentVisible can restrict visibility further. Mods that patch only the game's high-level visibility helper should supply their additional restrictions through this callback.

Within a single scan without a host visibility callback, repeated intersections with the same intact wall can skip the section lookup after every section has been checked. Each ray still has to hit the fixture. Damaged walls with disabled sections, windows and doors retain the hit-point checks. The scan discards its candidate before returning.

Sound and device sampling run every simulation step. On large maps the simulation indexes candidate emitters once per step. Each listener still checks the source, current range, sector, rooms and doors. Gunshots are dispatched at launch. Direct status monitors can reuse the same immutable readings from the same vessel after checking interaction, power, required detectors and the current room values for each operator. Each direct display freezes room labels and numeric readings at sample time. The simulation records the number of reading events from the frozen room count. On delivery, the policy worker attaches a compact snapshot of that revision. Initial events can read individual slots. Accessing `Readings` or comparing mixed devices on the simulation thread can materialize the full array. Concurrent readers share the published result. A later delta retains only the changed labels, fields and numbers. Its original sampling step survives delayed delivery. A wired display reads only its own delivered signals for the fields that require detectors. Event sequences, access transitions and histories remain specific to each binding. Workers can share immutable reading payloads across authorized operators of the same direct display data. Event pages retain private sequence numbers and timestamps. When [JIT warmup](README.md#jit-warmup) is enabled, a background task prepares the display scan and water getter without reading the world. Two private room samples exercise full and partial display updates and never enter a live binding.

Sampling runs before dispatch. Keep EnvironmentVisible, device readers, order providers and custom executors small and synchronous. They run on the game thread. AAF dispatches ordinary policies to workers and polls completed work. A slow policy may skip decision opportunities while the simulation continues. It still receives any buffered events within the history limit.

### Optional native power optimization

Set the environment variable `AAF_NATIVE_POWER=1` before starting the game process to enable two optional native optimizations. `voltage` enables only the getter optimization. Leave the variable unset to use the game's original power logic. The setting is read at plugin initialization and affects the entire simulation, including equipment without observers. It does not grant policies any additional access.

The voltage getter uses the same live output connections, filter, and selector without constructing a LINQ iterator. Connection refresh reads each dirty bit with one dictionary lookup and preserves the original missing-entry branch. Each optimization checks for existing transpilers and a recognized method body. A skipped optimization emits a warning and does not prevent agent control from loading. Check compatibility with your own electrical mods before enabling it.

## Migration

| Previous character API | Strategy API | Host responsibility |
| --- | --- | --- |
| IPolicy of ControlSnapshot | ICharacterPolicy | CharacterPolicies.TryBind |
| IBatchPolicy | IBatchCharacterPolicy | Share one policy instance, return one action per frame in order |
| IGroupPolicy and enrichers | ITeamPolicy and TeamFrame | CharacterPolicies.TryCreateGroup and an ITeamOrders value with immutable Tasks and lease versions |
| CharacterRef or target ID | ContactKey from this frame | Use ReportOrder for explicit intelligence and ObservedContacts for command UI |
| Motion and NavigationGoal | ActionIntent with Stop, Walk, Navigate or FollowPath | SetPath for a supplied route, execute and recheck actual paths locally |
| CombatRequest | Fire with Once, Engage, Vanilla, Reload or Resupply | Configure combat, directed fire and penetration separately |
| CustomDataSource | Reading from IDeviceReader | Gate the instrument, authorize and dispose the reader |
| CustomActionRequest | OperationRequest from frame.Operations | Allow-list actions and validate requests, expose only success and sequence |

The team receives member frames together by default. Personal snapshots do not absorb teammate data. The policy owns any communication protocol. The example ranks explicit stations by distance, avoiding private dynamic route estimates. A member can act on its own current contact only. The host resolves and validates movement, station leases, firing and interactions.

## Interacting with instruments

Use a stopped ActionIntent with Inspect set to an index of a FixedEquipment point, an increasing sequence and an optional output port name. A null map index releases selection. A request does not grant a reading. The host verifies the original instrument, reach, operation and live selection. A host can also set ViewedPort during a wired interaction.

| Instrument | Access and output |
| --- | --- |
| Thermal headgear | Active wearable, condition, range and heat visibility. Anonymous contacts only. |
| Oxygen, water and motion detectors | Working electrical goggles, panel user, required tools, selected accessible item, matching output and recent signal. Typical ports are signal_out, water_% and state_out. |
| Status monitor | Selected, powered, intact hull-status display. Read its vessel only. Respect each detector requirement, linked rooms, input source and one-second expiry. Missing or invalid input is unavailable. |
| Medical HUD | Equipped working scanner, visible target, range, unobstructed focus and display thresholds. |
| Extensions | See [device readers and actions](CUSTOM.md). Sonar is a synthetic example. |

## Reproduction

Run `& ./NuGet/Pack.ps1`, `dotnet run --project Verification -c Release` and `& ./Verification/CheckPolicies.ps1`. The last command uses the installed Barotrauma.dll. Set AAF_BENCH_PERCEPTION=1 for the delivery microbenchmark. The [Windows fixture](../Verification/Windows/README.md) exercises the deployed assemblies in simulation. Verify the generated consumer in a fresh NuGet cache whenever rebuilding this preview under the same package version.
