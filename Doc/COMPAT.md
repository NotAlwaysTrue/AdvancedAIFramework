# AAF - Compat

Compatibility modules ship inside the AdvancedAIFramework content package. Enable AAF once on the server and clients. There is no separate compatibility package to install or enable.

## PathFinding Overhaul

When upgrading from a preview with a separate AAF navigation adapter, disable that adapter. To use PFO, enable PathFinding Overhaul above AdvancedAIFramework. The AAF manifest declares an optional dependency. AAF detects the enabled package and its loaded plugin at round start, then binds the public NavMeshQuery API. Without PFO, AAF uses the [built-in WayPoint service](NAVIGATION.md). Both backends use the same policy and route executor.

The server or local single-player host opens one PFO query session per round. Startup reports the two loaded module IDs and the detected `exclusion` and `destruction` capabilities. At round end AAF closes the session and reports cost and path request counts. Remote multiplayer clients never start a navigation session.

AAF 1.1.4 supports passage exclusion and obstacle clearance with PFO 1.1.11. The original PFO 1.1.10 release supports ordinary queries only. With that build, an allowed destruction mask still yields only ordinary routes. Requests requiring passage exclusion return `Denied` because the service cannot enforce the exclusion. AAF detects the new properties by their presence in the loaded plugin.

## Build and deploy

Compatibility code in `CsProjectSource/SharedProject/SharedSource/Compat/PFO` is compiled directly into the AAF main assembly. The standard AAF build and public compiler package do not require PFO source, libraries or NuGet packages.

From the AAF checkout, build the six runtime targets as follows.

```powershell
foreach ($os in 'Windows','Linux','Mac') {
    foreach ($side in 'Client','Server') {
        dotnet build "CsProjectSource/${side}Project/$os$side.csproj" -c Release
        if ($LASTEXITCODE) { throw "Build failed for $os $side" }
    }
}
```

Deploy the root `filelist.xml`, `PluginInfo.xml` and `bin` together in `LocalMods/AdvancedAIFramework`. Each runtime target uses one `AdvancedAIFramework{Client|Server}.dll`.

## Adding a module

Give each integration a separate `SharedSource/Compat/<name>` directory. Declare optional dependencies in the root filelist. Bind only public APIs from the enabled plugin and convert third-party data into AAF values inside the module. Keep references scoped to an authoritative round. Close subscriptions and outstanding work on round end, reload and loss of authority. An unavailable integration should leave the default service usable.

## Route identity

Call `CharacterAgent.TrackItem` for the original station item and every action object and passage
on a supplied route. On a door step the passage is the **door item**. Its linked gap is validated
separately. A ladder uses its own item ID in both fields. An interaction position denotes where the
character needs to stand. Node and goal positions are world display coordinates.

## Query behavior

* One session serves all owners during a round. It waits for a complete update before accepting requests.
  Each cost result corresponds to the same input index, including failures without a bound snapshot.
* A full route uses the same shape, species and abilities as candidate costs. AAF validates the initiating
  binding, task and request on the simulation thread. Query continuations retain value data only.
* After a refusal, wait for a frame newer than `DeniedFrame`. AAF passes `DeniedPassage` to
  `ExcludedPassageId` for both costs and paths. PFO computes the detour within one snapshot,
  including either end of a docking connection. An unreachable result with an exclusion maps
  to `Denied`. A stale entry in a cost batch returns `NotReady` at its own index.
* `CostsAsync` ranks complete routes only. `FindPathAsync` passes the requested
  `AllowedDestruction` mask. A budget failure returns `BudgetExceeded` without usable nodes.
  A later attempt uses a new snapshot.
* [Interior points and operations](NAVIGATION.md#moving-and-docked-submarines) follow their own vessel.
  With PFO enabled, AAF does not initialize its WayPoint service or built-in WayPoint interpreter.
  This applies to same-vessel and cross-vessel navigation, including PFO startup or session failures.
  A docked transfer requires a PFO route through the docking passage to the destination interior.
  The executor checks the entire path for outside detours before operating the first door.

## Overlapping surfaces and obstacles

PFO 1.1.11 projects character endpoints onto the nearest traversable face. Equal distances favor a room, then a submarine exterior, moving terrain and finally open water. AAF preserves the selected node's tags, face ID and owner IDs. The first local mesh face may belong to a different layer. See [PFO endpoint projection](https://github.com/NotAlwaysTrue/PathFindingOverhaul/blob/main/Docs/NavMeshQuery.md#endpoint-projection).

* On a node with `RouteTag.Exterior` and a null `HullId`, `SubmarineId` identifies the vessel that owns the mesh. A swimmer outside can follow this node. A character aboard a different vessel still fails the ownership check.
* A `Breach` node crosses an existing opening. A final `BreakDoor` node marks a working position. The target is in `NavigationResult.DestructionTarget`. The cost and endpoint of a partial route cover only the approach. See [obstacle clearance](NAVIGATION.md#obstacle-clearance) for the execution contract.
