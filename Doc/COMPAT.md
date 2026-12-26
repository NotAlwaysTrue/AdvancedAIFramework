# Navigation compatibility in the CharacterAgent preview

Recompile mods with AdvancedAIFramework.ReferenceAssemblies 3.0.0-preview.1 and the matching runtime built for Barotrauma 1.15.40.0. Replace character policies and their enrichers with the [isolated contracts and immutable observations](PERCEPTION.md). Rebuild consumers against the matching 3.0.0-preview.1 runtime. Record the actual provider, round, selection reason and service version when comparing runs. AAF contains the PFO bridge. AAF and its reference package have no static dependency on either PFO assembly. Install the runtime mods separately and load PFO above AAF, followed by the policy mod.

| Available provider | Selection | Supported work |
| --- | --- | --- |
| AAF alone | Built-in WayPoint graph | Ordinary character paths and costs, custom interpreters |
| PFO 2.1.1 | PFO session | Ordinary paths, exclusions, opt-in destruction, validation, repair, incremental search, estimates, mesh queries, passage metadata and V1 segment constraints |
| Third-party service | Exclusive registration | Check Provider, Capabilities and the corresponding optional interfaces |

Use matching builds of PFO and its Core assembly. The bridge requires segment constraints V1. Rebuild policy mods and templates together. Mixed versions are unsupported.

The updated PFO 2.1.1 and AAF 3.0.0-preview.1 sources add an optional `GroundedHullId` to validation and repair requests. Use matching local builds for this feature. The bridge detects the property at runtime. Earlier API 2 builds with segment constraints V1 still load but lack the additional deck checks. Use a fresh NuGet package directory for rebuilt packages with the same version.

CharacterAgent supplies the hull only on stable dry floor contact outside a docking transfer. PFO can reject a route after a deck change or an overshot stair landing. AAF repairs from the current position. A player-team controller reset cancels the prepared navigation input and causes a fresh route request on the next authorized navigation step. Point goals require entry into the destination hull. The PFO query checks airlock clearance, while AAF handles door interaction and steering.

A live PFO 2 session that loses its round binding enters recovery. AAF retries after 0.1, 0.2 and 0.4 seconds, then every 0.5 seconds up to NavigationServices.RecoveryTimeoutSeconds (default 5). A timeout is terminal for that recovery attempt. Do not switch an active task to a less capable provider. Read NavigationServices.SelectionReason and Version and discard results from previous registrations, rounds, episodes, goals or grants.

## Migrating a policy

* Implement Provider and Capabilities for INavigationService. Set NavigationCapabilities.None for a basic provider. Check NavigationServices.Supports before submitting restrictions. Never silently discard a refused passage or an explicit destructive requirement.
* Replace a single DeniedPassage with NavigationRequest.ExcludedPassages, an immutable list of passage IDs. A denied door may already be open. Exclusions apply to clearance as well as edge selection. Preserve DeniedFrame to require a newer snapshot.
* AAF positions remain in Microsoft.Xna.Framework.Vector2. The PFO 2 query contract uses System.Numerics.Vector2 and lives in PathFindingOverhaul.Core. Only direct PFO consumers need those references. For creatures and vessels set NavigationProfile.Kind and the appropriate sizes, bounds, vessel ID, docked bounds and safety margin.
* Use INavigationQueryService.QueryBatchAsync for ordered mixed requests. Set Kind, RequestId, Radius and MaxFaces. Inspect per-result status and truncation before relying on local mesh coverage. IRouteEstimationService distinguishes Complete, WorkPoint, Unknown and Unreachable. Treat RemainingUnknown as a request to replan after work. Require both task permission and a usable tool before choosing destructive work.
* KeepRoute requests an owned route handle. Use IRouteValidationService before advancing and IRouteRepairService for a replacement from the current position. Never advance beyond SafeThrough on failure. Dispose superseded handles including late results. IIncrementalNavigationService allows one slice at a time. Continue InProgress with the returned handle and cancel it on revocation.
* MissingMemberPolicy.RequireAll remains the group default. To isolate failures implement ILocalGroupRecovery, enable Independent and describe dependencies using DependsOn and SharedResource. OnActionsRevoked releases the affected leases. Unaffected leases keep their original deadline. Pause, expiry and unknown resource changes invalidate the group.
* Read CharacterAgent.Receipts and CombatEvents using Read(cursor). Save page.Next per consumer. Handle ScopeChanged and MissingFrom through MissingThrough before acting. Navigation completion reports arrival. Supply ITaskProgressReader.Read for business completion. A completed interaction alone cannot establish that an item is repaired.
* ObservePerception enables observer-scoped sightings and last-seen positions. ObservePrivileged requires EnablePrivilegedObservation and belongs only in authorized debugging tools. Set ReadCombatEquipment to supply weapon and ammunition readiness. Unknown firing or damage stays nullable. YieldToVanillaCombat lets the vanilla objective select threats and temporarily take control.

## Rollback

Restore a complete matching set of runtime mods, Core assembly and compiler packages. Rebuild dependent plugins. To disable intentional stops on ladders in this release, leave `EnableLadderFire` off on new agents.
