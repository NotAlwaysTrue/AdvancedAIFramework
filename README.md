# AdvancedAIFramework

AdvancedAIFramework (AAF) runs agents in Barotrauma using C#, .NET 8 and [BaroPlugin](https://github.com/NotAlwaysTrue/BaroPlugin/tree/e10e489b8991b565e7ce47877abc2c54ebfcd0ca). Decisions run in the local simulation in single player and on the server in multiplayer. AAF starts with no agents and leaves characters under their existing controllers. Your mod supplies the policy, training logic, character controls and navigation it needs.

- [Public interfaces](CsProjectSource/SharedProject/SharedSource/API/Contracts.cs) and [runtime API](CsProjectSource/SharedProject/SharedSource/API/AgentRuntime.cs)
- [Centralized decisions](GROUPS.md) and [group contracts](CsProjectSource/SharedProject/SharedSource/API/GroupContracts.cs)
- [Standalone mod template](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates) for character control and PathFindingOverhaul navigation

## Build and enable AAF

Place the repository in `Barotrauma/LocalMods/AdvancedAIFramework`. Run the following commands from the repository root. The project includes solutions for Windows, Linux and macOS. The commands below were tested on Windows with Barotrauma 1.15.38.1.

```powershell
dotnet build CsProjectSource/ClientProject/WindowsClient.csproj -c Release
dotnet build CsProjectSource/ServerProject/WindowsServer.csproj -c Release
```

The build generates `PluginInfo.xml` and deploys the assemblies to `bin/Windows/Client` and `bin/Windows/Server`. Enable AdvancedAIFramework in the mod list and look for `[AdvancedAIFramework] Loaded` in the console. Multiplayer clients and the server need matching content packages. The root `filelist.xml` loads only the framework.

### Create a standalone mod

The [template repository](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates) is a buildable BaroPlugin mod. Character control and the navigation adapter share one plugin. Configure NuGet sources for both reference packages as described in the template README.

To generate a separate project with a custom namespace, clone the template next to AAF. From the AAF directory, run the following commands.

```powershell
cd ..
dotnet new install ./AdvancedAIFramework.Templates
dotnet new aaf -n MyCrew
dotnet build MyCrew/CsProjectSource/ClientProject/WindowsClient.csproj -c Release
dotnet build MyCrew/CsProjectSource/ServerProject/WindowsServer.csproj -c Release
```

For Linux or macOS, replace `Windows` in the filenames with `Linux` or `Mac`. Enable AdvancedAIFramework and PathFinding Overhaul above MyCrew. AAF itself can run without PathFinding Overhaul.

Run `mycrew_walk <characterEntityId> <horizontalDistance>` in single player or on the server. Positive distances move right and negative distances move left. The agent holds position on arrival. Use `aaf_list` to find the binding ID and `mycrew_release <bindingId>` to return control. This policy walks in a straight line. The navigation adapter opens a session only when bound.

## Integrate AAF into a mod

Declare the dependency in your mod's `filelist.xml`. Load AAF first so the game can resolve types in the shared assembly.

```xml
<Dependency identifier="aaf" names="AdvancedAIFramework" order="Above" />
```

Add the package to the `ItemGroup` in `CsProjectSource/References.props`. Its MSBuild targets select one compiler reference using BaroPlugin's `PlatformName` and `BuildTarget` properties. Install AAF separately to play.

```xml
<PackageReference Include="AdvancedAIFramework.ReferenceAssemblies"
                  Version="1.1.0" PrivateAssets="all" />
```

The following example passes an integer snapshot to a policy. Compile it into your mod and call `Demo.Bind` on the simulation thread after a round starts. Check the binding with `aaf_list`. Call `AgentRuntime.UnbindOwner("ExampleAI")` when your mod unloads.

```csharp
using AdvancedAIFramework.API;
using System.Threading;
using System.Threading.Tasks;

sealed class Demo : IAgent<int, int>
{
    private int value;
    public bool IsValid => true;
    public void OnAttached(AgentContext context) => value = 0;
    public int Observe() => value;
    public void ApplyAction(int action) => value = action;
    public void OnDetached(AgentStopReason reason) { }

    sealed class Policy : IPolicy<int, int>
    {
        public ValueTask<int> DecideAsync(int observation, CancellationToken token)
            => ValueTask.FromResult(observation + 1);
    }

    public static BindError Bind(object target, out IAgentHandle? handle)
    {
        AgentRuntime.TryBind("ExampleAI", target, new Demo(), new Policy(),
            new AgentOptions { DecisionFrequency = 10 }, out handle, out var error);
        return error;
    }
}
```

### Lifecycle and threading

1. **Bind a target.** Use the simulation thread to register, inspect, pause, resume and release agents or manage episodes. Each target needs a stable object reference and can have only one binding. AAF rejects value types. Reusing an entity ID does not transfer a binding. Give each binding its own agent instance. Multiple agents can share a policy. Check `BindError` for target conflicts, duplicate agents, missing rounds, authority errors and initialization failures.
2. **Track the binding.** `OnAttached` receives a context with the binding ID, round generation, decision sequence, episode and simulation time. Lifecycle callbacks may run on the game thread that loads or ends a round. AAF checks `IsValid` each simulation step, even for paused agents. It releases the binding on entity removal, target invalidation, failure shutdown, round end, content reload or plugin unload. Register again in the next round.
3. **Collect a snapshot.** Return self-contained data from `Observe`. An optional `IObservationEnricher<T>` starts synchronously in the same step. Submit same-frame queries before the first await and use `ConfigureAwait(false)` for continuations. Only `Ready` observations reach the policy. Skips and cancellations leave the failure count unchanged. A failed observation, exception or timeout increments it. Successful action delivery resets it.
4. **Run the policy.** Background calls to `DecideAsync` may read the snapshot and your own inference state. Keep game objects out of snapshots, closures and policies. Avoid reading mutable `AgentContext` data on worker threads. AAF serializes calls to the same policy instance. Batch policies must return one result per input in the original order. Requests with different generic signatures or inference timeouts use separate batches. For recurrent models, include the binding ID in the snapshot and keep separate state for each binding.
5. **Apply actions.** AAF calls `ApplyAction` once per successful decision. Implement `ISimulationAgent` to receive `OnSimulationStep` each step while the action is valid. Its lifetime starts at observation time. Skips and failures do not extend it. Expiration, pause, episode changes and detachment trigger `OnActionInvalidated` once for any active action. Clear inputs and pending one-shot operations there. Pausing keeps the binding. Calling `Dispose()` releases it.
6. **Manage episodes.** Use `StartEpisode()`, `ResetEpisode()` and `EndEpisode()` to drive optional `IEpisodeAgent` callbacks. Reset advances the episode number and leaves the episode active. When stopping, AAF ends any open episode before calling `OnDetached`. Your mod controls any changes to the game world.

### Centralized decisions

Use `AgentRuntime.TryCreateGroup` when the policy needs a complete team snapshot or must assign a resource to one member. The master collects shared state. Every member keeps its own target, binding ID and episode. AAF joins the required inputs from one simulation step, schedules one policy call and validates the entire plan before delivering any actions. All members switch to the new plan before the first simulation callback.

The first release supports `Centralized` and `RequireAll`. Each group uses one queue position regardless of `MaxBatchSize`. See the [group guide](GROUPS.md) for an example, timing limits, validation and tests. The template adds `mycrew_team <horizontalDistance> <botId> <botId> ...` for a shared station in an open compartment.

### Scheduling and resource limits

| Setting | Default | Behavior |
|---|---|---|
| DecisionFrequency | 10 Hz | Uses simulation time. Skips missed intervals and intervals with a decision in flight. |
| ActionLifetime | 3 decision intervals | Accepts an explicit TimeSpan. |
| ObservationTimeout / InferenceTimeout | 500 ms each | Separate wall-clock limits. Observation queries consume no inference slots. |
| FailureThreshold | 3 | Stops only the agent that reaches this many consecutive failures. |
| QueueCapacity | 256 | Limits waiting requests. A full queue skips requests and rotates admission order. |
| MaxConcurrency | max(1, logical CPU count / 2) | Limits simultaneous policy calls. |
| MaxBatchSize | 32 | Limits the number of requests per batch for one policy. |

Set timing and failure limits with `AgentOptions` or `GroupOptions`. Change global limits with `AgentRuntime.Configure(new RuntimeOptions { ... })` when there are no bindings, groups or running tasks.

Each agent can have one decision in flight. When one member leaves a batch, AAF discards its result. The shared call is cancelled when all members leave or the batch times out. A task that ignores cancellation keeps its slot and exclusive access to the policy until it exits. Honor cancellation tokens to keep slots available. The game thread continues without waiting for those tasks. Keep synchronous callbacks short.

### Navigation and character control

[NavigationAgent](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates/blob/main/CsProjectSource/SharedProject/SharedSource/Navigation.cs) is a generic example that depends on PathFindingOverhaul (PFO). Pass the same instance to `TryBind` as both agent and enricher. The adapter uses `OpenSession`, `CurrentRoundId`, `CurrentFrame` and `QueryBatchAsync` from `PathFindingOverhaul.NavMeshQuery`. Start agents that require navigation only when the PFO package and API are available. Other mods can use AAF alone. Each navigation binding holds its own session lease. PFO shares snapshots and query workers across sessions.

The adapter preserves `NoProjection` and `Unreachable` as valid results. It skips a batch if PFO is still initializing, the queue is full or the query budget is exhausted. It discards cancelled results and results from the wrong round or frame. Invalid input and internal errors count as failures. Mixed batches retain their input order. If one item must be skipped, the whole batch is skipped. Navigation and inference use separate batches.

To cross a door, send a value snapshot and match the interaction ID in the returned path to a door in the observation. [CharacterAgent](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates/blob/main/CsProjectSource/SharedProject/SharedSource/CharacterAgent.cs) checks the original reference, permissions, distance, interaction state and character ownership again before acting. It can also follow waypoints supplied by your mod. If it stalls, it returns control and requests a new path through feedback. Your mod supplies any general pathfinding policy or submarine steering logic.

### Diagnostics

Run these commands in the local single-player or server console.

| Command | Result |
|---|---|
| `aaf_list` | Lists group and binding IDs, membership, owners, target types, reference tags and states. |
| `aaf_status` | Shows the round, simulation time, runtime settings and queue status. |
| `aaf_stats` | Shows global, group and binding counters and timings. |
| `aaf_info <id>` | Shows binding or group details and the last error or skip reason. |
| `aaf_pause <id>` | Cancels outstanding requests and pauses the agent or group. |
| `aaf_resume <id>` | Resumes the agent or group and collects a fresh observation. |

Code can inspect the same information through `AgentRuntime.List()`, `AgentRuntime.Find(id)`, `AgentRuntime.Metrics` and the handle's `Metrics` property. Global counters span all rounds since the plugin loaded.
