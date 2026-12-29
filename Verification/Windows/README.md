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
& "$trial/Compat.ps1" -Mode api3 -Pfo
& "$trial/Compat.ps1" -Mode traversal -Pfo
& "$trial/Network.ps1" -Mode traversal
& "$trial/Compat.ps1" -Mode perception
& "$trial/Compat.ps1" -Mode perception -Pfo
& "$trial/Compat.ps1" -Mode perceptionworld
& "$trial/Compat.ps1" -Mode perceptionworld -Pfo
& "$trial/Compat.ps1" -Mode perceptiondock
& "$trial/Compat.ps1" -Mode safety
& "$trial/Compat.ps1" -Mode fire
& "$trial/Compat.ps1" -Mode suite
& "$trial/Compat.ps1" -Mode boundary
& "$trial/Compat.ps1" -Mode handoff
foreach ($order in 'First','Last','Absent') {
    & "$trial/Compat.ps1" -Mode perceptionexamples -Examples $order
}
& "$trial/Compat.ps1" -Mode perceptioncost
& "$trial/Compat.ps1" -Mode perceptioncost -Cost team
& "$trial/Compat.ps1" -Mode perceptioncost -Cost long
foreach ($load in 'barrage','panels','giant','combined','surge') {
    & "$trial/Compat.ps1" -Mode perceptioncost -Cost $load -CostWarmup 300 -CostSteps 1200 -CostRepeats 3
}
& "$trial/Network.ps1" -Mode perception -WayPoint -Clients 1
& "$trial/Network.ps1" -Mode perception -WayPoint -Clients 2
~~~

## AAF 3 contract trial

Build both Windows outputs of the framework and the template first. Use the sibling Templates checkout. The strategy in Verification/PolicyProbe is compiled separately with only the contract and .NET. The probe plugin owns the simulation setup. Do not copy a second contract DLL into its folder. The trial verifies rejection of legacy binding, shared batch delivery, contact loss, thermal revocation, medical focus, a registered extension, fresh team scopes, three wiring outputs, independent power and signal age for two operators receiving different values for the same room, a single actual shot and a restricted operation followed by movement. The game setup forces known test signals at the corresponding connection and selects the local instrument. It does not exercise autonomous equipment acquisition or manual UI input.

PerceptionBoundary runs after the equipment cases. It checks off-phase review, loss, pause, reset, ending an episode, explicit orders and AI control loss. The editor also removes and replaces a character with the same ID. A restricted strategy then waits for a release signal. Require twelve further simulation steps, nonzero skipped decisions and delivery of the order sent during that wait.

The API 3 trial suspends a real PFO search, resets the session, checks the stale request ID, then obtains and validates a new route after recovery. It uses the host navigation service directly.

The perceptionworld fixture substitutes a windowed door in the isolated copy. It tests the same door with and without window visibility and below the glass. The host supplies an AI sound in the next room, opens the door, moves an item out of a remote cabinet and changes a remote door. The trial finishes with a navigation command. For perceptiondock, compare the chart before and after a real docking and rebind. Docking generates extra hulls at runtime. They are absent from the initial chart. The examples trial requires both Windows builds of Patrol, Sensors and Sonar. It uses an equipped suit and handheld sonar with simulated readings. Absent loads Patrol alone.

The normal build also includes the migrated safety, fire, control, handoff, terrain and dock fixtures. The control suite uses a strategy in Verification/PolicyProbe. It follows explicitly marked lanes and locally remembered contact keys. The host still attempts stale commands to test rejection. The identity case revokes a tracked target and verifies immediate contact removal before new vision. The expire case uses a short binding action lifetime. The yieldlock handoff uses elapsed time because the internal navigation state is private. These timing cases differ from 2.x. Use a fresh editor process for each. Safety temporarily revokes authority, reloads content, exercises plugin disposal, tests failed patch installation, reinstalls and transfers control to a player. Require seven successful checks. Fire selects only a contact key reported inside the marked lane or uses a directed command. Require all 32 RESULT lines to say ok=True. Terminal combat reasons are host diagnostics.

### Simulation profiling

The perceptioncost default runs three short repetitions at each of 1, 8 and 32 observers. Each repetition allows 60 warm-up steps and measures 180 ticks. Dense and team use 32 observers with a shared batch policy or a centralized team policy. Long uses 32 observers and three repetitions with 1,800 warm-up and 7,200 measured steps each. At 60 Hz these are 30 and 120 seconds. The fixture maintains room oxygen to prevent attrition.

Stress modes run 32 observers at 10 Hz. Each run defaults to 300 warm-up and 1,200 measured steps, repeated three times. Keep both lengths divisible by 12 to align batches and shots. The pressure fixtures exercise the observer layer. They do not benchmark autonomous aiming, impact damage or a campaign.

| Mode | Load |
| --- | --- |
| barrage | Eight synchronized ranged weapons launch every fourth simulation step. The fixture sets the cooldown before equip, loads a new round, calls Use, verifies the projectile and removes it before impact. The 120 launches per simulated second exercise the real sound hook. |
| panels | Each observer selects a powered status monitor with two direct readings per room. Each snapshot must contain both readings for every room on the vessel at the current step. |
| giant | StressFixture.py adds 512 isolated rooms and 2,048 junction boxes outside the occupied decks. This increases the number of map entities and AI targets without changing the connected navigation routes. |
| combined | Both pressure sources on the 557-room vessel. The test reports first-frame buffer overflow separately for comparisons to older builds. Check lost=0 on the optimized build. |
| surge | Combined load with all monitors first powered on during the measured interval, 16 remote oxygen values changing every step and one monitor periodically disabled. Check fresh readings, withdrawal and recovery. Keep at least 240 measured steps. To include two minutes of simulated load after a thirty-second warm-up, use -Cost surge -CostWarmup 1800 -CostSteps 7200 -CostRepeats 1. |

The firing probe measures the framework callback inside the game update, outside AgentRegistry.Tick. The CSV adds the two timings for the same step before computing framework percentiles. Launch setup, projectile creation and removal affect game time only. The surge probe additionally records MapEntity.UpdateAll, Character.UpdateAll and the framework plugin update. The plugin includes the registry. Do not add it to registry time. Event and action totals include warm-up and stop at the last delivered batch. Shot counts in the CSV cover measured steps only.

Use a single isolated game for timing comparisons. Keep the scripts, machine, map, seed, policy cadence, crew placement and Release configuration fixed. The profiler records registry and GameScreen.Update time separately and writes one CSV per repetition outside the timed steps. The latter includes other simulation work. It excludes rendering. Capture can include a nested vision review, so the component times do not sum to the registry total. A scan is a sampling pass, not necessarily a full discovery sweep. The LOS counter counts visibility helper calls inside those passes, including near-zero segments. Treat an UNAVAILABLE line as a missing counter. Allocation counts cover the simulation thread during the registry and instrumented launch callbacks. Policy worker allocations, including expansion of queued instrument readings, are excluded. GC counts cover the process. GC and delivery counters include warm-up. Keep the raw CSVs and check the distribution, active observers, missed decisions, faults, timeouts and event gaps alongside the DONE marker.

For detailed timing, run the same load with and without remote machinery. The box count is per annex and ranges from 0 to 4. Use a separate run for the visibility comparison.

~~~powershell
foreach ($boxes in 4,0) {
    & "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostProfile -CostBoxes $boxes -CostWarmup 600 -CostSteps 1800 -CostRepeats 2
}
& "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostVerifyRays -CostSteps 600 -CostRepeats 1
~~~

To stress simultaneous restarts, use -Cost surge -CostCycleAll -CostProfile -CostSteps 2400 -CostWarmup 300 -CostRepeats 1. All 32 displays first power on at measured step 31 and disconnect together for 18 steps every 300 steps. With this cadence, expect 768 revoked samples and 256 first samples after reconnection. Include the next five steps when totaling worker allocations per startup in case an expansion finishes after the corresponding simulation step.

CostProfile writes a second CSV with the same row order and a detail- prefix. Its probes add overhead, especially on short rays. Compare profiled runs with one another. Use the default probe for final timing.

- The three map intervals surround Powered.UpdatePower. In the current Windows client, Conditions is Item.UpdatePendingConditionUpdates. Items measures from its return to entry into MapEntity.UpdateAllProjSpecific. Client measures that call. Tail includes the remaining counters, entity spawning and hook overhead. Their sum equals the interval after power. The probe skips per-item hooks unless -CostItems is enabled.
- Map, power and item cycles use QueryThreadCycleTime on the calling simulation thread. A wall-time spike with unchanged cycles may involve descheduling. Frequency changes, blocking and managed pauses preclude a direct time conversion or an attribution to a specific item. Items pause is nested in map pause. First display is the first authorized direct sample during the step.
- Fire includes the entire launch fixture and the nested shot callback. Rays and display are parts of sight and device sampling respectively. The device_peak and display_peak intervals cover the longest single observer read and the longest direct display sample in a step. The two peaks can belong to different observers.
- Game and map bytes cover the calling thread in each interval. Expanded bytes count allocations inside Pending.Expand on policy workers. Process bytes are approximate. Worker, process and collection counters are deltas since the preceding update ended. An asynchronous batch may be counted on a later step.
- Pause measures changes in the runtime's cumulative GC pause counter during the update. Gap pause covers the interval since the previous update ended. Registry and map pause are nested samples. These counters cannot assign individual pauses to an allocation source.

### Correlating long updates with the Windows scheduler

Build the collector in the copied trial. Run the following commands in an elevated Windows PowerShell session that has permission to create kernel ETW sessions. The collector starts after the trial reports its simulation thread. It enables system-wide dispatcher and runtime providers temporarily, by default keeps only the target thread's switches and readiness, target process GC events and optional allocation samples, and stops its own sessions when the trial exits. It writes no raw ETL or stacks. Keep the output with the matching trial log.

~~~powershell
dotnet build "$trial/Trace" -c Release
& "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostProfile -CostTrace -CostSteps 7200 -CostWarmup 1800 -CostRepeats 1
$tag = (Get-Content "$trial/Game/trial.log" -First 1).Split()[1]
python "$trial/MeasureTrace.py" "$trial/$tag" -r 1
~~~

Check the CLOCK thread and frequency against BEGIN and require zero lost events. The analyzer uses QPC throughout, checks coverage, joins phase start times to scheduling gaps and GC suspension windows, and writes joined- CSVs. Each off interval spans a switch-out to the matching switch-in. Ready covers a runnable or standby thread and the portion after an explicit ready event. Wait covers an observed waiting state until that event. Leave unmatched state time unclassified. GC spans runtime suspension request through restart completion, including the time to reach suspension. Outside is off-CPU time excluding the intersection with GC. Residual subtracts the union from elapsed time. It can include interrupts and other delays. Treat it as a sensitivity check. Use raw game time for percentiles.

For deeper attribution add -CostItems to a separate profiled run. The items- CSV groups each Item.Update inside the loop by prefab and records the worst single item with its start QPC. Counts include the stock vessel. For component detail it rotates through one in sixteen junction boxes. The sampled total includes all nested scopes. Some hooks may be inlined or unused. Check UNAVAILABLE lines. Avoid adding parent and child times or counting samples as exact allocation sizes. With -CostTrace this mode also enables CLR allocation ticks for the simulation thread. Compare timing only between runs using the same probe settings.

The optional AAF_NATIVE_POWER=1 process environment setting enables narrowly matched optimizations of the native Powered.Voltage getter and PowerTransfer.RefreshConnections. Use AAF_NATIVE_POWER=voltage to isolate the getter. It affects the entire game process, including devices outside AAF. It defaults to off. Set it on the test launcher before starting a **new** process and restore the original environment value afterwards. Run with -CostItems to compare the patched getter against the unmodified getter on detached test objects. Require VOLTAGE reference matches=2060 and, for the full optimization with annex boxes, CONNECTIONS reference matches=6. Without this flag the test only checks that the requested optimization is active. For the final timing comparison omit -CostProfile, -CostItems and -CostTrace.

#### Diagnosing simulation thread delays

Add `-CostWait` to a separate `-CostScheduling` capture for switch stacks and background GC events.
The isolated Trace collector uses more buffers in this mode. It writes runtime module offsets only
for DelayExecution switches of the target thread. Use the matching runtime PDB, including GUID and
age. Examine `return_frames` at the resuming switch as well as `frames`. Run MeasureTrace.py as below.
The step-delays file excludes inter-step sleeps. A background GC number identifies overlap with the
collection, while suspension_us measures suspension of managed execution. A zero suspension duration
does not exclude allocation throttling. Check the call stack before attributing a wait. This option
does not force collections. Keep diagnostic timings separate from comparison runs.

#### Comparing active and unloaded AAF

Copy the Comparison folder into the isolated trial alongside Probe. Build both variants there.
The lighter comparison probe uses the same game, map, character and firing timers for every run.
The Native and Fixed builds have no AAF reference and fail if the framework is loaded. Native runs
ordinary AI. Fixed suppresses the 32 test controllers to keep them near the panels. On binds the 32
agents to one shared batch recorder. Check RUNMODE, CLOCK, MEASURE, frame counts and DONE. Compare
range and native update counts, since roaming characters can change the amount of simulation work.

~~~powershell
foreach ($flag in 'true','false') {
    dotnet build "$trial/Comparison" -c Release -p:WithFramework=$flag
    if ($LASTEXITCODE) { throw 'Comparison build failed' }
}
# Use a fresh name for each build. Do all building before timing starts.
$label = 'SightRelease'
$frozen = New-Item -ItemType Directory "$trial/Builds/$label" -ErrorAction Stop
Copy-Item filelist.xml,PluginInfo.xml $frozen.FullName
New-Item -ItemType Directory "$frozen/bin" | Out-Null
Copy-Item bin/Windows "$frozen/bin/" -Recurse
$captures = foreach ($variant in 'Native','On','Fixed') {
    $settings = @{}
    if ($variant -eq 'On') { $settings.CostBuild = $label }
    & "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostProfile -CostTrace -CostScheduling -CostRepeats 1 -CostWarmup 600 -CostSteps 2880 -CostCompare $variant @settings | Out-Host
    $tag = (Get-Content "$trial/Game/trial.log" -First 1).Split()[1]
    "$trial/$tag"
}
python "$trial/CompareFramework.py" --strict @captures
~~~

Use CompareFramework.py with MeasureTrace.py and MeasureScheduling.py in the same directory and
NumPy 1.22 or newer. The metrics files contain microseconds except for step number, bytes, external
CPU percent and the filter flag. The matched rows use the same six-step indices in every run. Exclude
waves with identified build CPU activity, average external load at least 25%, or peak external load at
least 35% in an update or its full interval. Unclassified host activity still contributes to external
load. With --strict, any CPU activity of another Barotrauma client, DedicatedServer, or unclassified
dotnet host anywhere in the period also excludes that wave. Python processes (including pythonw,
PyPy and py) are checked across all CPUs as well. Rebuild Trace to generate both othergame and
python CSVs. Run analysis after the measurement. Older traces without these files cannot prove
strict isolation. Check BUILD hashes for the framework, contracts, map and probe. Use the same
On probe across releases and the same unloaded probe for Native and Fixed. The main column covers
the plugin update and shot callback. Sight is nested in plugin time. Controller and input hooks are
outside main. Report the retained count alongside unfiltered results. Match load and reverse test order on
replication. The observed game time covers GameScreen.Update including fixture shots, excluding
rendering and the pre-update driver.

#### Fixed CPU placement and draw cadence

These switches apply only to an isolated comparison client. Pick a logical
processor for the simulation thread and a nonempty mask for other game
threads on different physical cores. Exclude the simulation core's SMT sibling.
Verify the topology on the test host first. The example assumes paired logical
processors 0–15. It uses 14 for simulation and 2, 4, 6, 8, 10, 12 for workers.

~~~powershell
& "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostProfile -CostTrace -CostScheduling -CostRepeats 1 -CostWarmup 480 -CostSteps 2400 -CostCompare On -CostCycleAll -CostMainCpu 14 -CostWorkerMask 0x1554 -CostDrawEvery 6
$tag = (Get-Content "$trial/Game/trial.log" -First 1).Split()[1]
python Verification/Windows/CompareFramework.py --strict --main-cpu 14 --worker-mask 0x1554 "$trial/$tag"
~~~

Use the same settings for Native and On. The probe sets affinity at the start
of warm-up and refreshes individual thread masks 60 steps before measurement.
New threads can inherit the process mask. The analyzer checks ETW slices and
drops each six-step period containing a placement violation. Inspect ready
time separately because higher-priority tasks and interrupts can still run
on the pinned processor. No priorities or other processes are changed.

Omit `-CostDrawEvery` to preserve normal drawing. Zero suppresses the
`GameMain.Draw` body during warm-up and measurement. A positive value sets
a maximum of one draw in each group of that many simulation steps. It must
divide both lengths. Missed draws are never replayed. Check the DRAW line
for actual execution count, allocated bytes and elapsed QPC ticks. Do not
pool different cadences or interpret draw-suppressed runs as frame rates.

Add `-CostPhases` to both enabled builds to time each sight pass and shot
callback using the same QPC clock as the scheduler. The probe preallocates
its log and writes `-phases.csv` after the last step. CompareFramework reads
this file automatically. It checks timing totals, counts, ordering and
containment against the step log. Keep this file when copying a capture.

* `main_no_ready` removes the non-GC ready time in both plugin and shot
  windows. Older captures can subtract only `plugin_ready`.
* `main_residual` and `sight_residual` remove the union of off-CPU time
  and CLR pauses. The nested sight time is already in the plugin update.
* With fixed placement, `main_irq` and `sight_irq` count the union of
  DPC and ISR on the selected processor while the thread is scheduled
  outside GC. Use `main_net` and `sight_net` only on rows that passed the
  placement check. These estimates subtract the corresponding interrupt
  time from the residual. Report the original elapsed times too.

Use `-CostVerifyRays` with a separate On comparison to check every visibility
ray against a full world cast in the same physics state. The VERIFY line
reports comparison count, successful intact-wall shortcuts and mismatches.
Keep verification, allocation tracing and per-ray diagnostics out of formal timings.

#### Reading events and visibility

The On comparison policy visits every event via `foreach (var e in frame.Delta)`.
EVENTS counts deliveries including warm-up, monitor events and bytes allocated inside
Pending.Expand on the worker. Shared template construction is charged to the worker
that initializes it. PROCESS reports the approximate process-wide allocation delta
and generation collection counts **excluding** warm-up. Collection counts include
higher generations. Use the GC trace for pauses overlapping Update. Keep probe,
contract and map hashes fixed when comparing AAF builds.

Use -CostSightTrace in a separate On comparison to count calls to CanSeeCharacter,
SightClear, LocalSightClear, WorldSightClear and BlocksRay. The scans column is
available without detailed tracing. Compare the same six-step phases because
reviews and new target discovery have different schedules. Never pool per-ray
instrumentation with timing runs. Use -CostVerifyRays separately for correctness.

To compare the dense review threshold in a single process, add -CostCompareReview to
an On run with both warm-up and measurement in multiples of 48, for example 480
and 2400 steps. Keep the detailed traces off. Run
`python Verification/Windows/CompareReview.py "$trial/$tag"` on its capture.
Each 48-step cycle uses the third, first, first and third uncached ray respectively
as the query trigger in four consecutive 12-step blocks. This diagnostic only
overrides the threshold when a dense review is eligible. It preserves each
observer's current visibility checks, discovery schedule and device inputs.
The report discards an entire cycle if any step fails strict filtering. It shows
the mean difference and a paired 95% bootstrap interval resampling complete
cycles, plus separate empirical P99 values. Do not pool these runs with regular
On timings.

#### Sight review and volley diagnostics

Build and copy both versions of the comparison plugin and the trace collector before testing.
Use the same probe and frozen client/contract pair for every repetition of one arm. Add
`-CostVolley` to all arms to record round creation, loading with aim input, gun use, removal
and the update windows of the map and characters. The use column excludes the nested AAF
shot callback. The analyzer validates counts, order and containment before subtracting it.
The `*_net` columns exclude the union of thread descheduling, CLR pauses and pinned-CPU
interrupts. `misc_net` is the remainder after the AAF update, shot callback, volley sections,
map and characters. Percentiles of these components need not sum to the step percentile.
With a fixed positive draw interval the draw CSV records the preceding step, duration window
and allocated bytes. Check the actual cadence and work before comparing runs.

For a **separate diagnostic** process, add `-CostReviewStacks` to an On run with `-CostPhases`.
Optionally add `-CostReviewDetail` to time nested methods. This changes the code being profiled.
Use ordinary comparison runs for latency. Select a performance core and disjoint worker mask
from the current machine topology. The values in this example apply only to a test host where
CPU 15 has CPU 14 as its sibling and the worker CPUs are 2, 4, 6, 8, 10 and 12.

~~~powershell
& "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostProfile -CostTrace -CostScheduling -CostRepeats 1 -CostWarmup 480 -CostSteps 1920 -CostCompare On -CostCycleAll -CostPhases -CostVolley -CostMainCpu 15 -CostWorkerMask 0x1554 -CostDrawEvery 0 -CostReviewStacks -CostReviewDetail
$tag = (Get-Content "$trial/Game/trial.log" -First 1).Split()[1]
python Verification/Windows/MeasureReview.py "$trial/$tag" --cpu 15 --mask 0x1554
~~~

The review CSV records exclusive ticks and call counts for each scan. Scan includes candidate
enumeration, eligibility, contact updates and expiry. Filter covers the visual eligibility test,
Body includes silhouette selection, and Index and Disabled cover section lookup and damage checks.
The inner CSV retains nested spans for up to 96 slow scans. The callers file contains representative
warm-up chains. Only the profile CSV records actual sampled execution, restricted to the trial
simulation thread. The collector resolves JIT ranges and selected runtime modules in memory.
Unresolved frames are marked with a question mark. A missing sample cannot identify the cause
of a short interval. No raw instruction addresses are exported.

The ordinary recorder counts rows using ReadingCount where supported, falling back to Readings.Length
on old contracts. Add `-CostFullReadings` to both On variants in a separate run to force the recorder
to request the complete table on the policy worker. This also checks the compatibility path.

For a targeted cold-path diagnostic, combine `-CostContactLoss`, `-CostClrTrace` and `-CostPhases`
on the surge fixture. On measured step 4 and every 120 steps after that, four test characters
are hidden from the plugin for a single update. The probe restores the flags it set, then checks
the recorder for loss events. Join main-thread JIT starts and method loads to scan intervals in
the same run. Keep these synthetic losses separate from ordinary latency comparisons.

To isolate JIT warmup, run that diagnostic twice in fresh processes with identical AAF and probe
hashes. Set the launching shell's `$env:AAF_JIT_WARMUP` to `'0'` for the first process and `'1'` for
the second. Restore the previous value afterwards. Confirm `WARMUP JIT=off stages=0/4` and
`WARMUP JIT=ready stages=4/4` in the two trial logs, and check that both report `LOSS` events.
Disabling warmup in an existing process cannot reverse earlier compilations. The fixture's
`-CostWarmup` controls simulation steps before timing and is independent of the JIT option.

#### Direct display startup

Add -CostCycleAll to each comparison run for simultaneous power loss and recovery on all 32 panels.
With a 480-step warm-up the first measured power-up is row 31. Power is then off on rows 151–168,
repeating every 300 steps. Check MEASURE, AAF frames and readings for equal workloads across On runs.
Check that the specific rows of interest survived strict filtering. Align periods before computing
quantiles, including when comparing startup and reconnection separately.

The compare CSV records plugin_qpc, plugin duration (QPC ticks) and plugin_bytes on the simulation
thread. CompareFramework.py reports plugin_gc, plugin_ready, plugin_wait and plugin_residual in
microseconds. These apply only to the plugin update. The shot callback is measured separately.
The residual removes the union of off-CPU and GC intervals. It still includes compilation on the thread.

For a separate On diagnostic run add -CostClrTrace to record allocation samples, GC initiator threads
and simulation-thread JIT and load events in the origins CSV. Use -CostDisplayTrace for the same CLR
events plus nested display timings and thread allocation deltas around the first power-up and recovery.
Patching those methods can trigger early compilation. Compare first-use JIT using -CostClrTrace alone.
Nested durations and byte counts overlap, and allocation ticks identify samples, not exact totals.
Use neither diagnostic flag in final comparison runs.

Use `-CostAllocationTrace` on a separate On run to reconcile the process counter
with allocations on the simulation thread. It enables the CLR trace and records
draw, inbox read, sound burst flush, compact display freeze (full display construction on older builds), delivery, expansion and
template spans in a preallocated buffer. Only flushes with nonzero allocation
are recorded. The trace rejects a full buffer that would drop samples. For a copied
trial log supply `--log PATH` to the analyzer.

~~~powershell
& "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostProfile -CostTrace -CostScheduling -CostRepeats 1 -CostWarmup 480 -CostSteps 2400 -CostCompare On -CostCycleAll -CostAllocationTrace
$tag = (Get-Content "$trial/Game/trial.log" -First 1).Split()[1]
python Verification/Windows/MeasureAllocations.py "$trial/$tag"
~~~

The byte totals cover all measured steps, including intervals between updates.
Discard contaminated captures when comparing these totals. Simulation includes
Update and the intervals between updates. The other-thread estimate subtracts
simulation from the approximate process counter. Receive includes Expand.
Expand includes template preparation. Snapshot and burst union bytes include
flushes that happen before the read and count nested flushes only once.
Use the same pinning settings in both runs. The analyzer reads the PIN lines.
These spans exclude warm-up, while the EVENTS log also counts warm-up.
GC request attribution uses the requesting thread and matching clock interval.
Allocation samples show types and counts. Neither identifies the specific
allocation responsible for a pause. Keep this probe out of timing comparisons.

#### Measuring inference and processor activity together

For the Windows offline surge test, add `-CostScheduling`. Run one game at a time. Use a multiple of 240 measured steps, a multiple of 12 warm-up steps (at least 300) and one repeat. Set both policy count and concurrency explicitly when comparing machines. The default settings use one shared recorder and the runtime's concurrency limit.

~~~powershell
& "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostProfile -CostTrace -CostScheduling -CostRepeats 1 -CostWarmup 600 -CostSteps 4800 -CostPolicies 12 -CostConcurrency 3 -CostPrefetch 9 -CostWork 800000
$tag = (Get-Content "$trial/Game/trial.log" -First 1).Split()[1]
python "$trial/MeasureTrace.py" "$trial/$tag"
python "$trial/MeasureScheduling.py" "$trial/$tag"
~~~

The second analyzer requires NumPy. Set `-CostPrefetch 0` for ordinary dispatch. The probe splits 32 observers among independent synchronous recorders. Extra computation runs once per batch in the middle two of every four 60-step blocks. It leaves actions unchanged. With `-CostWork 0` every block has the same workload. Check the job count, member count, timeouts, skipped decisions, lost events and discontinuities before comparing runs. Use the same map, probes and processor settings. Repeat comparisons under similar external CPU load.

For a same-process crossover, add `-CostPair` with positive work, a warm-up divisible by 60 and a concurrency limit below the policy count. This special probe applies the same extra computation to every batch. In each group of four 60-step blocks it uses full concurrency without prefetch in the first and last blocks, and the requested limit and prefetch in the middle two. The probe sets the internal queue options only between drained waves. A nonempty running set at a boundary invalidates the trial. Production configuration still requires an idle runtime with no bindings.

The collector also retains both switch participants' process names, process and thread IDs and dynamic priorities for switches involving the simulation thread. It records target process scheduling intervals, anonymous non-idle intervals and interrupt intervals per logical processor. Keep these diagnostic files local. Each little-endian activity record has an end QPC (int64), duration in ticks (int32), logical CPU (uint16) and kind (uint16, 0 for non-idle, 1 for DPC, 2 for ISR). The analyzer merges overlapping intervals before computing occupancy.

Use `-gaps.csv` for the first replacement and the last thread before resumption, possibly on a different processor. A worker label means its first time slice contains a recorded job. Only `direct_job_ready_us` counts the exact intersection of that job on the original CPU with main-thread readiness outside GC. It can include readiness after a voluntary wait. Filter state 1 or 3 to study runnable switch-outs. CPU contention elsewhere and driver causality cannot be inferred from this intersection alone. `-schedule.csv` aggregates these intersections per update in `direct_ready_us`. Its `last_job_us` measures time from update start until the last job from that decision step finishes. Filter to rows with jobs. This excludes action delivery. `other_cpu_pct` subtracts the game's scheduled intervals from busy time. It includes unresolved owners and interrupts during idle. Use `-workcpu.csv` for job execution slices and `-cpu.csv` for utilization, DPC and ISR occupancy across the measurement window.

#### Comparing inference concurrency and priority

Use a Windows offline client on an otherwise quiet machine. Build the framework, probe and collector first. Do not build, scan or run another trial during sampling. The following crossover keeps 12 independent synchronous policies busy. It rotates the concurrency cap (12, 6 or 3) and the worker's managed priority (Normal or BelowNormal during the synchronous call). The lower caps prefetch 6 and 9 extra batches respectively, so all configurations admit the same 12 frozen batches per decision. These comparisons include the cost of permit handoff.

~~~powershell
$prefixes = foreach ($order in 1,2) {
    & "$trial/Compat.ps1" -Mode perceptioncost -Cost surge -CostProfile -CostTrace -CostScheduling -CostRepeats 1 -CostSteps 6480 -CostWarmup 720 -CostPolicies 12 -CostWork 800000 -CostPriorityMatrix $order | Out-Host
    $tag = (Get-Content "$trial/Game/trial.log" -First 1).Split()[1]
    "$trial/$tag"
}
foreach ($prefix in $prefixes) {
    python "$trial/MeasureTrace.py" $prefix
    python "$trial/MeasureScheduling.py" $prefix
}
python "$trial/CompareScheduling.py" @prefixes --out "$trial/priority.csv"
~~~

The matrix probe sets natural deterioration speed to zero only for its synthetic status monitors. Native monitors may start losing condition after 120 seconds. Real power cycling, interaction, fresh readings and full condition are still checked. A trial with failed fixture checks is invalid.

One 360-step cycle has six 60-step blocks, one per condition. The order rotates over 2160 steps and is reversed in the second run. Use whole cycles of 2160 steps and multiples of 360 warm-up steps. The worker probe checks priority inside each batch and restoration on return. The analyzer checks actual overlap and rejects unexpected waves, priorities or incomplete captures. Check the trial log for completion and zero errors. Raw times include profiler overhead.

The collector also saves anonymous scheduled intervals of known build tools in `-buildcpu.csv`. It distinguishes recognized compiler and build activity from other dotnet hosts. CLI verbs are classified in memory. No command lines are saved. The `matched` subset removes a six-step decision wave if a known compiler or any dotnet host ran on any CPU during it, if other activity reached 35% in an update or its full interval, or if other activity averaged at least 25% over the wave. All five counterparts at the same position in that cycle are dropped too. This covers gaps between updates. Raw results retain every step. `no_build` removes classified builds only. `quiet` applies the same load screen independently. `controlled` excludes all six waves if any wave contains a classified build or exceeds the same load limits. Other dotnet hosts are counted against these limits. `low_host` is a paired sensitivity check that tolerates up to a tenth of one CPU of unclassified host activity. Never use it to claim a capture free of dotnet hosts. These thresholds are diagnostic choices. They do not eliminate unrecognized programs or control for every competing interrupt. Report the retained count. Collect more runs if matched samples are sparse.

#### Comparing visibility paths

For a paired comparison add -CostCompareRays to -CostProfile and use a multiple of 48 measured steps. Four consecutive 12-step blocks run full queries, candidate checks, candidate checks and full queries. Each block covers three volleys and two decisions in surge. The full path clears the candidate before every segment and disables the local fixture query in the same build. Pass --profile to MeasurePerception.py to join the files and summarize each path separately. Episodes such as the first monitor start still occur on a single step.

Use -CostCompareTargets in place of -CostCompareRays to retain the within-target optimization and compare clearing the candidate at each character against retaining it for one synchronous pass. Both paths in the target comparison disable the local query. The full_ray column marks the control blocks in either comparison. MeasurePerception.py --profile labels the paths according to the COMPARE log entry.

CostVerifyRays repeats each segment using the full world query with no candidate. On builds with the local query, require RAY FALLBACK for sensors, out-of-bounds endpoints, a local wall and overflow. In surge require nonzero checked, local and blocked counts and zero mismatches on the RAYS line. These checks include warm-up and are excluded from performance comparisons.

To recompute percentiles from the original per-step CSV files, supply the tagged logs in their staging directory. One row is written for each crew size and repetition. The script checks step counts and simulation timing coverage.

~~~powershell
$logs = Get-ChildItem "$trial/perceptioncost-*.log" | Where-Object {
    $_.Name -match '^perceptioncost-\d{8}-\d{6}\.log$' -and
        (Select-String -LiteralPath $_.FullName -Pattern '^DONE perceptioncost' -Quiet)
}
python Verification/Windows/MeasurePerception.py $logs.FullName > "$trial/performance.csv"
~~~

Require a DONE perception marker after all PASS lines. For a network trial require client evidence of GameScreen and authority=False for every requested peer. Two sessions must authenticate separately. Do not accept a single connection as a two-client result.

## Archived controller trials

The following sections document the 2.x baseline except for the migrated modes listed above. Many use privileged test fixtures and the old ordinary role binding. Run those versions with the matching older framework and templates. The production AAF 3 registry rejects that interface. Do not use an old PASS line as acceptance of a 3.x policy.

~~~powershell
& "$trial/Compat.ps1" -Mode nav
& "$trial/Compat.ps1" -Mode controllerreset -Pfo
foreach ($mode in 'nav','staticnav','repair','cut','yield','fault','pending','slices','reservation','cutreset','timeout','transfer','revoke') { & "$trial/Compat.ps1" -Mode $mode -Pfo }
& "$trial/Solo.ps1"
& "$trial/Network.ps1"
~~~

The `controllerreset` trial calls HumanAIController.Reset on a moving bot after the first validated route. It requires a new request and arrival at the original goal without a navigation failure.

## Restricted character trials

Run these modes in the staged Windows client with the current Contracts and PolicyProbe.

~~~powershell
& "$trial/Compat.ps1" -Mode controllerreset -Pfo
& "$trial/Compat.ps1" -Mode reload -Pfo
& "$trial/Compat.ps1" -Mode custombatch -Pfo
& "$trial/Compat.ps1" -Mode custombatch
~~~

The reset probe republishes its waypoint in world coordinates while the hull moves.
The reload fixture uses a currently visible contact in its fixed firing lane. Check all 16
RESULT lines and DONE reload, including cancellation and protection of the bystander.

The independent custombatch probe runs two actors at 20 Hz first through IBatchCharacterPolicy,
then through ITeamPolicy. Require a PASS for each phase followed by DONE custombatch.
The first phase must have positive batchCalls and zero teamCalls. The second must have
positive teamCalls and zero batchCalls. Both require singles=0 and singleMemberBatches=0.
Every callback must contain the two distinct scopes captured at bind time.
Each actor must execute its own sequences 1–20 and observe sequence 20 in its original
round, binding and episode. The probe checks the actor by reference, validates each
receipt against its own history and rejects gaps or scope changes. Expect 40 creations,
effects, disposals and successful terminal receipts per phase, with observed=2 and failures=0.
The separate legacy custom suite still uses generic character bindings and needs a port
for the rest of its scenarios.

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

Stage the sibling Templates checkout as described above. The ladder probe uses the isolated LadderPolicy in Verification/PolicyProbe through CharacterPolicies for both single and team decisions. From the AAF repository, run each command separately with the other isolated processes stopped.

~~~powershell
& "$trial/Compat.ps1" -Mode laddergroup -Pfo
& "$trial/Compat.ps1" -Mode laddergroup
& "$trial/Network.ps1" -Mode ladderpair -Clients 2
& "$trial/Compat.ps1" -Mode ladderbatch -Pfo
& "$trial/Compat.ps1" -Mode ladderbatch
& "$trial/Network.ps1" -Mode ladder
& "$trial/Network.ps1" -Mode ladder -WayPoint
& "$trial/Network.ps1" -Mode ladder -Clients 2
~~~

The T1 fixture requests directed fire with a single projectile on a dry climb. Cases 0–9 ascend and 16–25 descend. Each must aim while stationary, execute once on the ladder, spend the round, confirm LastProjectile, resume and arrive. Cases 10–15 disable the feature, equip a charging weapon, expire the request, insert another climber into the corridor, drop the gun or inject external Use. Each must reach the goal without firing. Check the archived trace for the input decision and the component event. A passing batch ends with DONE ladderbatch. The smaller ladder mode runs one upward shot.

### PFO traversal

Run `traversal -Pfo` in the isolated editor. The fixture modifies the staged NavLab submarine only. Require four passing RESULT lines and DONE traversal. All movement uses CharacterAgent with a restricted policy. The probe positions actors before each trial and samples their live hull, physical support and arrival during execution.

- `sensor` wires a motion detector to set_state on a door with no manual controls. Require a near-side wait route, an actual opening and arrival in the next room without a blocked state.
- `unresponsive` changes the detector to pets only. The human must wait at the door, time out and become blocked without entering.
- `platform` drains the test room and adds a one-way platform 240 units above a solid floor. Require the correct departure ID, an airborne interval, restored collisions, stable arrival and no damage.
- `pet` uses a walking mudraptor pet without ladder capability. The fixture opens the hatch after the closed query. Verify the capsule rotates at the opening and the pet reaches the lower deck without climbing. The pet never operates the hatch.

The controls also check strict routing, a 100-unit drop limit, a closed hatch, disabled descent and upward travel. Review the CONTROL lines before accepting the results.

#### Dedicated server and observers

Run `Network.ps1 -Mode traversal` after building both Network targets. Add `-Clients 2` only with two independently authenticated game sessions. The server owns CharacterAgent and runs the same four scenarios as the offline probe. It spawns the pet and opens the hatch through normal server events. Client probes only sample the local game scene. No probe messages transfer positions or outcomes between peers.

The runner calls `CheckTraversal.py` on the timestamped server and client logs. Match actor, hatch and door IDs. Check that only the server has authority, verify intermediate motion and door states, and compare the final 0.7 seconds to the server's settled local position, hull and vitality. The comparison uses the common machine clock, a position tolerance of 24 display units and a vitality tolerance of 1. The unresponsive case replicates the motion sensor's editable Target via the game property event. The pet case records SHAFT every simulation step near the hatch. On each peer at least three descending samples between 5 and 45 units above the sill must show a near-vertical capsule (absolute sine of the rotation below 0.4). Client samples also record pending network angles when available. A missing client or missing server result fails verification. This checks replicated simulation state on loopback. It cannot establish animation quality or behavior under WAN latency.

### Ladder groups

Require nine passing laddergroup results and DONE laddergroup. Solo, Team10, Team4, Pair and Refresh must each fire once and arrive. Team cases must span at least two distinct committed plans during the pause. Pair also runs a second member's 12-tick operation through at least two of those plans, with one effect and disposal. Refresh changes the Engage sequence while keeping the direction. Redirect and Cancel must stop without firing. Expire repeatedly refreshes Engage under a 0.3 second lease and must still respect the first cutoff. ExpireOnce repeats an expired one-shot under the same short lease. It must reach the goal without firing or replay rejection. The other group cases use a three-second lease. The network ladderpair case runs Pair alone.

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
