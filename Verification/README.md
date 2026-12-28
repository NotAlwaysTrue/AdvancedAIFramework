# Framework checks

To check the optional bridge against a freshly built PFO client and its sibling Core DLL, run `dotnet run --project Verification -c Release -- --pfo ../PathFindingOverhaul/bin/Windows/Client/PathFindingOverhaulClient.dll` from the AAF root.

Run `dotnet run --project Verification -c Release` with `AAF_BENCH_CUSTOM=1` to include the optional custom capture microbenchmark. A signal count of -1 selects a missing key. These timings cover synchronous data capture only. The Windows `custom` trial exercises live execution and group publication.

From the AAF checkout run dotnet run --project Verification -c Release. The suite uses the Windows game libraries from the parent Barotrauma directory. It covers history cursors, overflow, real RouteQuery dispatch against basic and incremental services, late handle disposal, passage occupancy, group dependency revocation and authority loss.

With the API 3 PFO checkout beside AAF, run `dotnet run --project Verification/Pfo -c Release` for the joint snapshot, door wait, platform, ladder, creature, and request-ID checks. The test links both source trees and supplies synthetic snapshots. Use the Windows game trials for physical landings and live doors. If the local game suites are installed, run the sibling PathFindingOverhaul/.local/Tests/Game/AafIntegration project for provider integration. For station assignment run AdvancedAIFramework.Templates/Verification. See [the migration guide](../Doc/COMPAT.md) for runtime selection and lease rules. In-game scenarios require a separate game copy and are outside these console checks.

[Windows scenarios and session faults](Windows/README.md) use a separate test profile. The console tests inject delayed ordinary and repair results, change route identity fields individually and verify ownership of every returned handle. Passage tests advance a 16 Hz clock through the five-second wait boundary. The observation checks compare sight records with fixed history and hidden positions, then change visibility as a positive control. Run the integration project for the live provider and the private network trial for client/server authority.
