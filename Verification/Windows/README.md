# Isolated Windows trials

These sources are test-only. They expect a Windows Barotrauma installation with the game DLLs, both built mods and AAF-PFO-NavLab in LocalMods. Do not install the trial plugins in a player profile. Stage a fresh directory under the AAF checkout. The copied scripts edit the copied game configuration, save location and assembly approvals, start hidden processes, then stop only the test instances. Review the local plugin files before running. Network.ps1 uses the specified -Port and its successor (default 38258 and 38259), creates a private password and checks the test server loopback binding before connecting.

~~~powershell
$trial = '.local/JointTrial'
if (Test-Path $trial) { throw 'Archive the existing trial first' }
Copy-Item Verification/Windows $trial -Recurse
& "$trial/Prepare.ps1"
foreach ($name in 'Probe','Diagnostics','Solo','Network') {
    dotnet build "$trial/$name" -m:1 -c Release -p:BuildTarget=Client
    if ($LASTEXITCODE) { throw $name }
}
dotnet build "$trial/Network" -m:1 -c Release -p:BuildTarget=Server
if ($LASTEXITCODE) { throw 'Network server' }
& "$trial/Compat.ps1" -Mode nav
& "$trial/Compat.ps1" -Mode controllerreset -Pfo
foreach ($mode in 'nav','staticnav','repair','cut','yield','fault','pending','slices','reservation','cutreset','timeout','transfer','revoke') { & "$trial/Compat.ps1" -Mode $mode -Pfo }
& "$trial/Solo.ps1"
& "$trial/Network.ps1"
~~~

The `controllerreset` trial calls HumanAIController.Reset on a moving bot after the first validated route. It requires a new request and arrival at the original goal without a navigation failure.

## Custom data and action trials

After staging and building the trial plugins, run `& "$trial/Compat.ps1" -Mode custom`. The fixture checks reads, renewals, terminal receipts, equipment effects, callback failures, identity changes, batch decisions and group recovery. A pass requires the individual PASS markers and DONE custom. Build the sibling Templates device examples first for `-Examples First`, `-Examples Last` and `-Examples Absent`. These runs additionally bind the standalone patrol and check the sensor and device contracts across assemblies.

Run `& "$trial/Network.ps1" -Mode custom -WayPoint -Clients 2` for the local dedicated server trial. Both clients need a valid independent session. A one-client run covers the authority split only. It cannot establish two-client acceptance.

## Character control preview

Copy the complete Windows folder including ControlTrial.cs. Run the following from the same checkout after building the isolated plugins. The editor uses the first available non-player crew and the private server requests three bots. Swap requires three bots. For two-target comparisons keep the route fixed and exchange both the assigned target order and their initial positions.

~~~powershell
foreach ($mode in 'pure','control','directed','swap','crossing','once','parallel','yield','mixed') {
    & "$trial/Compat.ps1" -Mode $mode
    & "$trial/Compat.ps1" -Mode $mode -Pfo
}
foreach ($mode in 'pure','control','directed','swap','crossing','once','parallel','yield','mixed') {
    & "$trial/Network.ps1" -Mode $mode -WayPoint
    & "$trial/Network.ps1" -Mode $mode
}
~~~

For repeated runs, use suite (pure, control, preset, yield, yieldlock, parallel), melee
(crossing, once, directed, swap, mixed) and boundary (expire, cancel, identity, stun, rebind).
The editor creates a third NPC for melee, directed, crossing and swap if only two bots are available. Each case starts a fresh binding.
A batch still shares the world, equipment and physics. Repeat an ambiguous case in a fresh process.
CASE starts a segment, END closes an intermediate segment and DONE closes the process.
Use native for an unbound autonomous control. This still loads the framework.
Use a separate copy per concurrent process and select a distinct pair of ports.
The scripts propagate the selected loopback port to the client.

Use the standard build for these additional modes before compiling the qualification probes.

### Input conflicts and ladder fire

Stage the sibling Templates checkout as described above. The ladder probe compiles the example NavigatePolicy and ControlPolicy directly. From the AAF repository, run each command separately with the other isolated processes stopped.

~~~powershell
& "$trial/Compat.ps1" -Mode ladderbatch -Pfo
& "$trial/Compat.ps1" -Mode ladderbatch
& "$trial/Network.ps1" -Mode ladder
& "$trial/Network.ps1" -Mode ladder -WayPoint
& "$trial/Network.ps1" -Mode ladder -Clients 2
~~~

The T1 fixture requests directed fire with a single projectile on a dry climb. Cases 0–9 ascend and 16–25 descend. Each must aim while stationary, execute once on the ladder, spend the round, confirm LastProjectile, resume and arrive. Cases 10–15 disable the feature, equip a charging weapon, expire the request, insert another climber into the corridor, drop the gun or inject external Use. Each must reach the goal without firing. Check the archived trace for the input decision and the component event. A passing batch ends with DONE ladderbatch. The smaller ladder mode runs one upward shot.

Network mode checks the authoritative server result and matching ammunition change on each connected observer. The two-client test requires a second game copy, sufficient disk space and two clients accepted by game authentication. A failed join leaves that test unverified.

### Directed fire and cover

Use a standard, non-qualification build including `FireTrial.cs` and Python 3. Run `& "$trial/Compat.ps1" -Mode fire` and `& "$trial/Network.ps1" -Mode fire -WayPoint` sequentially. Each script regenerates the private NavLab copy with two walls from `FireFixture.py`. Neither changes the installed submarine. Check the HUD field inventory, the native one-wall controls and the per-case attempt, ammunition, projectile hit-body, health and input assertions. The fixture adds revolver and round variants to the staged package so both peers use the same charge times and hit limits. Only the spare in the mixed stack has its limit reduced on the authority. Inspect observer health and authority separately. Health records alone cannot establish identical tracer rendering.

The last four cases temporarily instrument `PrepareCombat` and calls to `PickBodies`, `CheckVisibility` and `DoRayCast` inside it. They hold a three-second charge beyond a 1.8-second deadline. COST records the mean helper calls and thread allocations per step plus median and P95 microseconds after discarding the first 15 samples. These include probe overhead and exclude policy observation, rendering and the rest of the simulation.

### Weapon selection and attack checks

Run `& "$trial/Compat.ps1" -Mode supply` for 17 policy ammunition cases with the default action lifetime and no tracked enemy. Expect `DONE supply`. Check loose ammunition, swapping or keeping a partial magazine, empty and full guns, named and automatic lockers, cancellation, expiry, locked or depleted sources, lack of space, incompatible ammunition, two consecutive lockers, backpack storage and spare magazines. The probe verifies interaction range, item ownership and counts. It repeats terminal requests to check that they stay terminal.

Run `& "$trial/Compat.ps1" -Mode weapons` for the editor-only weapon checks. One stationary binding uses a fresh kit for each case. The probe fixes weapons and mechanical skills, disables target movement and restores health between cases. Expect eight successful RESULT records and DONE weapons. Empty and blocked revolvers must not fire. Dual revolvers must spend a single round on Once, repeated fire must spend two, and a revolver paired with a knife must shoot to the left without swinging. A cancelled coil rifle must retain its spear after charging starts. A completed charge must spend it once. The welding tool must use fuel over multiple steps. Review target health loss separately from activation counts. Every case checks the bystander's health and release of aim and shoot.

Run `& "$trial/Compat.ps1" -Mode inventory` for 25 editor cases. A stored priority 99 coil rifle scores 44 and must replace a ready 40 rifle but leave a ready 45 rifle equipped. With a simulated 1.5-second residual cooldown it scores 36 and must replace a 34 rifle but leave a 40 rifle equipped. The probe checks draw-to-shot times for cooldowns of 0, 0.5, 1 and 1.5 seconds plus 0.25 seconds of charge. At zero cooldown the 0.15-second equip rotation still brings the estimate to 0.4 seconds. The priority 70 test revolver should beat 49 but lose to 51.

Run `& "$trial/Compat.ps1" -Mode reload` for 16 isolated reload cases. Check for `DONE reload` and successful RESULT records. RELOAD measures simulation seconds between the transfer and first subsequent use. The cases cover loose ammunition, sustained fire, single and stacked magazines, a backpack, stored and dual guns, a coil rifle needing two supplies, incompatible or inaccessible supplies, preserving another gun's rounds, cancellation and full inventory. The probe checks the actual item owners, damage and attempt ledger.

Compare an empty versus full charge on the same held gun, two stored rifles, and dual revolvers with a test charge time of 0.25 or 0.5 seconds on the right. PRECHARGE records the native timer before the request. DRAW records simulation seconds from the equip event to first confirmed use.

Check that a stored rifle replaces dual revolvers and an equipped two-handed rifle, a single-hand swap preserves the other hand, a score tie keeps the equipped gun, and a higher empty gun is skipped. The probe also covers empty hands, a gun in a backpack, insufficient stow space, dual ready revolvers and stored blade and tool subclasses. Verify the expected hand item, retained inventory, ammunition or fuel, damage and zero attempts on the equip step.

Run `& "$trial/Compat.ps1" -Mode subclasses` for eight editor cases with plugin components. The probe clones the item XML in memory and replaces the weapon component. It checks that base-type lookup returns the sole derived component. The blade, gun and torch overrides count calls to native Use. Check for damage, ammunition, fuel, blocked shots, charging and cancellation. A loaded vanilla paint sprayer is a negative control.

Run `& "$trial/Compat.ps1" -Mode vce` with the built sibling Vanilla_Components_Expanded mod for three additional editor cases. The probe uses the mod's actual SwitchableRangedWeapon and BackpackFedWeapon components on test revolvers. AMMO records the base and derived projectile queries separately. Verify one ordinary shot, one shot fed solely from the equipped backpack, and no attempt when the selected ammunition type is unavailable.

### Other modes

~~~powershell
foreach ($mode in 'terrain','handoff','station') {
    & "$trial/Compat.ps1" -Mode $mode
    & "$trial/Compat.ps1" -Mode $mode -Pfo
    & "$trial/Network.ps1" -Mode $mode -WayPoint
    & "$trial/Network.ps1" -Mode $mode
}
& "$trial/Compat.ps1" -Mode session -Pfo
& "$trial/Network.ps1" -Mode session
~~~

- Terrain covers an operated door, ladder, low beam, drop, swim, occupied passage and moving vessel. Check every RESULT for 60 stable steps within 12 display units, unique writes and deferred combat during conflicting movement. Require Queued with the PFO passage service. The WayPoint fixture checks arrival through the same corridor without reservation support.
- For dock, create a separate NavLab staging copy. Run `python Verification/Windows/DockFixture.py <original.sub> <new.sub>` and use the output as `AAF-PFO-NavLab.sub` in that copy only. Run dock on both sides with both providers. The probe creates the other boat before mesh capture. Require two connected boats, door operation, arrival on the destination vessel and no exterior swim detour. Keep the original map for other tests.
- Handoff forces a native ladder selection inside a real AI update. Check explicit retake, ascent, release and arrival. The next case changes allegiance after actual damage, places the second hostile ahead of the actor, keeping a ranged encounter at range, then requires damage on that target and 60 quiet steps after both become friendly. On the isolated server the observer starts at x = −400, clear of the line of fire. Verify the OBSERVER and CHANGE lines, then check both health drops on the client. This tests a visible replacement, with no guarantee of detection behind the actor.
- Station exercises Stop, a delayed query, Holding, arrival without holding and replanning with each source. Stop spare bots and place them outside the lane before setup. In the editor and on the isolated server the observer starts at x = −400, outside the swing area. Check the OBSERVER record. For Replanning the probe displaces a bot 140 units after real arrival. Only after the agent enters Replanning does the fixture delay the retry for 3.5 seconds using the existing backoff fields. Check DISPLACED and RETRY, a shot and hit in Replanning, then renewed arrival and 60 stable steps. The delay creates a measurable window for the test. It does not establish the duration of an ordinary replan. The test briefly postpones reading a real route result while the provider remains registered. Require a shot while stopped, subsequent damage within 30 steps, then stable position or route completion. For Policy cases STATIONKIT records whether a native update stowed the knife. The setup restores the same item on tick 124 if needed and keeps its actual cooldown. For VanillaWaiting the bot acquires the threat at rest on tick 136 and requests navigation at tick 180. Check WAITCONTACT for full health. The shot and damage must both occur during Waiting, before the ordinary query timeout. Count walking attacks separately.
- Session requires PFO. The test uses a real cutter and an oxygen tank. It resets the query pool during cutting, briefly withholds snapshots, checks recovery and arrival, then withholds them past the deadline on a fresh order. Require no WayPoint fallback and no additional commands for 90 steps after terminal failure.

The melee batch waits 120 steps with AI disabled during equipment setup. After binding, the bot holds Stop with combat Off for two seconds. The fixture checks whether the initial native update stowed its knife and equips the same item again during setup if necessary. WALKREADY verifies the held item and zero cooldown. Use the continuous floor 256 units above room B, centered between the ladder shafts. A route over the hatch in B can require crouching, which correctly defers a walking attack. Observe eight seconds for crossing and once, ten for directed, swap and mixed so the bot can return after a native sprint. Attack deadlines stay fixed. The policy supplies every directed attack request. Count all distinct route requests in the first ownership epoch. Require one query before Return, then verify a new generation on Retake. Check NoWeapon and actual HP deltas in each run. A DONE line alone only indicates termination.

The optional qualification build needs a matching sibling AdvancedAIFramework.Templates checkout.
Build it in a separate staged directory or rebuild with Qualification=false before the standard cases.
The qualification plugin uses temporary test-only patches to inject faults. Use it only in an isolated test session.

~~~powershell
foreach ($name in 'Probe','Network') {
    dotnet build "$trial/$name" -c Release -p:Qualification=true -p:BuildTarget=Client
    if ($LASTEXITCODE) { throw $name }
}
dotnet build "$trial/Network" -c Release -p:Qualification=true -p:BuildTarget=Server
if ($LASTEXITCODE) { throw 'Qualification server' }
& "$trial/Compat.ps1" -Mode qualify
& "$trial/Compat.ps1" -Mode qualify -Pfo
& "$trial/Compat.ps1" -Mode lifecycle
& "$trial/Compat.ps1" -Mode lifecycle -Pfo
& "$trial/Network.ps1" -Mode qualify -WayPoint
& "$trial/Network.ps1" -Mode qualify
& "$trial/Compat.ps1" -Mode safety
& "$trial/Compat.ps1" -Mode safety -Pfo
& "$trial/Network.ps1" -Mode safety -WayPoint
& "$trial/Network.ps1" -Mode safety
~~~

Safety checks content reload, revoked authority, unsupported controllers, plugin disposal, failed core patch installation, clean reinstallation and player takeover. Inspect all seven PROOF records, the player's assignment and the write counts on either side of takeover. These tests deliberately modify the isolated process for fault injection. Never load the qualification plugin in a real game.

Require nine successful CHECK lines per qualification run, both invalid dispatch counts rejected,
and the original owner back at the station after each transfer. Trace client position and climbing
when a lease is reacquired without arrival. The offline lifecycle fixture replaces an NPC with a
new one under the same numeric ID and temporarily places the test bot under player control.
Verify rejection of the stale request, one route query, and no new movement commands during takeover.

Run each applicable case at least three times for acceptance. Save failed starts. Inspect the server and observer logs for disconnects, missing entities and authority. Require an execution on a moving AAF step, subsequent displacement, the intended target's health change within 30 simulation steps and eventual arrival. For crossing expect OccupiedReach with no swing and unchanged health on both targets. For Once count distinct attempt steps. For mixed verify the Vanilla, Policy, Off and Vanilla sequence. Check that Return keeps the original progress, the stale action fails, pause preserves the lock, and Retake creates a fresh generation. A repeated Return must leave the control count at two including Retake. A temporary yield must resume after the threat is removed.

For legacy trials first build WindowsClient from each exact PFO revision in .local/Joint2/Legacy/<revision>/PathFindingOverhaul. Use -Mode nav -Pfo -Legacy with df456fe, ab8665f and 942fd8f in the fresh trial before staging any 2.0 PFO files. Do not stage duplicate packages with the same identifier. Keep logs for unsuccessful starts too.

Check the selected provider, actual route, door restrictions, legacy counters, receipt count and item condition in the timestamped logs. A DONE line means the probe finished. It does not guarantee success. Match the server and client records by UTC, round and actor ID. Authority must stay off on the network client. End-of-round counters must return to zero. A released bot may resume vanilla movement. The server reports the current vanilla objective during the pause. Check that client debug expiration falls between revocation and restoration. The staticnav probe compares the full ordinary observation and events for two hidden positions in the same simulation step, then compares the privileged coordinates.

The network fixture simulates entitlement changes at the private server's debug subscription check only. The client still uses the live subscription protocol. The server records actual passage entry from CharacterAgent before the third revocation. In solo mode the physics probe creates a temporary fast non-vessel fixture and removes it after checking both search windows. The session probes temporarily suspend snapshot publication after resetting the real query pool. Inspect RESET, STOP, AVAILABLE, OUTCOME and FAULT in each log and reject a run that never reached the requested phase.

For suite, verify SUITE clearLane=True before the first case. The observer starts at x = −400. Each spare bot starts at x = −720 with movement reset. Confirm BYSTANDER positions on the network client. A friendly that spawns on the target can legitimately prevent native fire. Keep the crossing test for intentional interference.
