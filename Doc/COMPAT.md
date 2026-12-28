# Navigation compatibility in the CharacterAgent preview

Recompile mods with AdvancedAIFramework.ReferenceAssemblies 3.0.0-preview.1 and the matching runtime built for Barotrauma 1.15.40.0. Replace character policies and their enrichers with the [isolated contracts and immutable observations](PERCEPTION.md). Rebuild consumers against the matching 3.0.0-preview.1 runtime. Record the actual provider, round, selection reason and service version when comparing runs. AAF contains the PFO bridge. AAF and its reference package have no static dependency on either PFO assembly. Install the runtime mods separately and load PFO above AAF, followed by the policy mod.

| Available provider | Selection | Supported work |
| --- | --- | --- |
| AAF alone | Built-in WayPoint graph | Ordinary character paths and costs, custom interpreters |
| PFO 2.1.1 | PFO session | Ordinary paths, exclusions, opt-in destruction, validation, repair, incremental search, estimates, mesh queries, passage metadata and V1 segment constraints |
| Third-party service | Exclusive registration | Check Provider, Capabilities and the corresponding optional interfaces |

Use matching builds of PFO and its Core assembly. The bridge requires segment constraints V1. Rebuild policy mods and templates together. Mixed versions are unsupported.

## Move from PFO API 2 to 3

AAF `3.0.0-preview.2` requires PFO API 3 for mesh queries. Install PFO `2.2.0` with API and Core `3.0.0-preview.2` above AAF. Rebuild host mods and policies with the matching AAF packages. Remove stale runtime DLLs from consumer mods. If an API 2 assembly is detected at startup, AAF selects its WayPoint fallback. Verify `NavigationServices.Current?.Provider == "PFO"` and `NavigationServices.SelectionReason` after the first snapshot.

| Previous assumption | API 3 migration |
| --- | --- |
| Every invalid validation needs a repair | Read `NavigationValidation.Status` first. On `NotReady`, stop and retry next frame without advancing the cursor. Repair only a successfully checked invalid route. |
| Every partial route has a destruction target | Handle `NavigationResult.RequiresDoorWait` separately. The final `RouteOperation.WaitForDoor` identifies the waiting point and door. Never select or cut a door for this operation. |
| The shortest platform drop wins | Non-drop routes take priority. Inspect `RouteNode.DropPlatformId` and `ForcedDrop`. The host must restore platform collision during descent. |
| A creature needs ladder access for every shaft | Opt in with `CanDescendShaft` only for walking creatures allowed to descend. This never authorizes climbing. |

Standalone queries default to strict routing. Check `NavigationCapabilities.DoorWait` before enabling `NavigationRequest.AllowDoorWait` on a humanoid FindPath. A waiting approach has unknown remaining reachability. Cost queries use complete paths. Preserve the request ID and all permissions through validation and repair. The bridge now binds each async method by its parameter types.

CharacterAgent enables door waits for supported humanoids by default. Set `EnableDoorWait = false` to require known controls. The agent waits up to five seconds at the approach, then excludes the unresponsive door for fifteen seconds or until it opens. An opening triggers a new query on a later snapshot. `AllowForcedDrops` and `EnablePetShaftDescent` are opt-in agent settings. Humanoid drop limits use gravity and impact tolerance. For manual requests set `NavigationProfile.MaxSafeDrop` and `MaxSafePlatformDrop` in display units. Check `NavigationCapabilities.DropPolicy` before relying on these limits.

`GroundedHullId` remains optional for callers. It is part of the required API 3 request contract.

CharacterAgent supplies the hull only on stable dry floor contact outside a docking transfer. PFO can reject a route after a deck change or an overshot stair landing. AAF repairs from the current position. A player-team controller reset cancels the prepared navigation input and causes a fresh route request on the next authorized navigation step. Point goals require entry into the destination hull. The PFO query checks airlock clearance, while AAF handles door interaction and steering.

A live PFO 3 session that loses its round binding enters recovery. AAF retries after 0.1, 0.2 and 0.4 seconds, then every 0.5 seconds up to NavigationServices.RecoveryTimeoutSeconds (default 5). A timeout is terminal for that recovery attempt. Do not switch an active task to a less capable provider. Read NavigationServices.SelectionReason and Version and discard results from previous registrations, rounds, episodes, goals or grants.

## Migrating a policy

* Implement Provider and Capabilities for INavigationService. Set NavigationCapabilities.None for a basic provider. Check NavigationServices.Supports before submitting restrictions. Never silently discard a refused passage or an explicit destructive requirement.
* Replace a single DeniedPassage with NavigationRequest.ExcludedPassages, an immutable list of passage IDs. A denied door may already be open. Exclusions apply to clearance as well as edge selection. Preserve DeniedFrame to require a newer snapshot.
* AAF positions remain in Microsoft.Xna.Framework.Vector2. The PFO 3 query contract uses System.Numerics.Vector2 and lives in PathFindingOverhaul.Core. Only direct PFO consumers need those references. For creatures and vessels set NavigationProfile.Kind and the appropriate sizes, bounds, vessel ID, docked bounds and safety margin.
* Use INavigationQueryService.QueryBatchAsync for ordered mixed requests. Set Kind, RequestId, Radius and MaxFaces. Inspect per-result status and truncation before relying on local mesh coverage. IRouteEstimationService distinguishes Complete, WorkPoint, Unknown and Unreachable. Treat RemainingUnknown as a request to replan after work. Require both task permission and a usable tool before choosing destructive work.
* KeepRoute requests an owned route handle. Use IRouteValidationService before advancing and IRouteRepairService for a replacement from the current position. Never advance beyond SafeThrough on failure. Dispose superseded handles including late results. IIncrementalNavigationService allows one slice at a time. Continue InProgress with the returned handle and cancel it on revocation.
* MissingMemberPolicy.RequireAll remains the group default. To isolate failures implement ILocalGroupRecovery, enable Independent and describe dependencies using DependsOn and SharedResource. OnActionsRevoked releases the affected leases. Unaffected leases keep their original deadline. Pause, expiry and unknown resource changes invalidate the group.
* Read CharacterAgent.Receipts and CombatEvents using Read(cursor). Save page.Next per consumer. Handle ScopeChanged and MissingFrom through MissingThrough before acting. Navigation completion reports arrival. Supply ITaskProgressReader.Read for business completion. A completed interaction alone cannot establish that an item is repaired.
* ObservePerception enables observer-scoped sightings and last-seen positions. ObservePrivileged requires EnablePrivilegedObservation and belongs only in authorized debugging tools. Set ReadCombatEquipment to supply weapon and ammunition readiness. Unknown firing or damage stays nullable. YieldToVanillaCombat lets the vanilla objective select threats and temporarily take control.

## Rollback

Restore a complete matching set of runtime mods, Core assembly and compiler packages. Rebuild dependent plugins. To disable intentional stops on ladders in this release, leave `EnableLadderFire` off on new agents.
