param([ValidateSet('traversal','api3','perceptionexamples','perceptionworld','perceptiondock','perceptioncost','perception','controllerreset','custombatch','custom','laddergroup','ladderbatch','ladder','fire','station','session','handoff','safety','terrain','dock','lifecycle','qualify','suite','inventory','reload','supply','weapons','subclasses','vce','melee','boundary','preset','expire','yieldlock','native','cancel','identity','stun','rebind','control','directed','crossing','once','mixed','swap','pure','parallel','hold','nav','rise','still','local','engage','slow','staticnav','yield','repair','cut','fault','timeout','slices','reservation','cutreset','revoke','transfer','pending')][string]$Mode='hold',[ValidateSet('None','First','Last','Absent')][string]$Examples='None',[switch]$Pfo,[ValidateSet('df456fe','ab8665f','942fd8f')][string]$Legacy,[ValidateSet('quick','long','dense','team','barrage','panels','giant','combined','surge')][string]$Cost='quick',
 [ValidateRange(60,18000)][int]$CostSteps=1200,[ValidateRange(60,3600)][int]$CostWarmup=300,
 [ValidateRange(1,5)][int]$CostRepeats=3,[switch]$CostProfile,[switch]$CostTrace,[switch]$CostItems,
 [ValidateSet('On','Native','Fixed')][string]$CostCompare,[ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$CostBuild,[switch]$CostScheduling,[switch]$CostWait,[switch]$CostPair,[ValidateRange(0,2)][int]$CostPriorityMatrix=0,[ValidateRange(1,32)][int]$CostPolicies=1,[ValidateRange(0,32)][int]$CostConcurrency=0,
 [ValidateRange(0,5000000)][int]$CostWork=0,[ValidateRange(0,32)][int]$CostPrefetch=0,[switch]$CostCompareRays,[switch]$CostCompareTargets,[switch]$CostCycleAll,[switch]$CostDisplayTrace,[switch]$CostClrTrace,[switch]$CostAllocationTrace,[switch]$CostSightTrace,[switch]$CostCompareReview,[switch]$CostVerifyRays,[ValidateRange(0,4)][int]$CostBoxes=4,
 [ValidateRange(-1,62)][int]$CostMainCpu=-1,[ValidateRange(0,[long]::MaxValue)][long]$CostWorkerMask=0,
 [ValidateRange(-1,18000)][int]$CostDrawEvery=-1,[switch]$CostPhases,
 [switch]$CostReviewStacks,[switch]$CostReviewDetail,[switch]$CostFullReadings,[switch]$CostVolley,[switch]$CostContactLoss)
$ErrorActionPreference='Stop'
if ($CostContactLoss -and (!$CostPhases -or !$CostClrTrace)) {throw 'Contact-loss diagnostics require -CostPhases and -CostClrTrace.'}
if (($CostReviewStacks -or $CostReviewDetail) -and (!$CostPhases -or $CostAllocationTrace -or $CostDisplayTrace -or $CostSightTrace -or $CostCompareReview -or $CostVerifyRays)) {
 throw 'Review diagnostics need per-phase timing, without other detailed sight or allocation hooks.'
}
if (($CostVolley -and !$CostCompare) -or ($CostFullReadings -and $CostCompare -ne 'On')) { throw 'Invalid comparison diagnostic mode.' }
if ($CostPhases -and ($CostCompare -ne 'On' -or !$CostTrace -or !$CostScheduling)) {
 throw 'Per-scan and shot attribution requires -CostCompare On -CostTrace -CostScheduling.'
}
if ($CostDisplayTrace -and $CostAllocationTrace) { throw 'Use separate display and allocation diagnostic runs.' }
if (($CostMainCpu -ge 0 -or $CostWorkerMask -or $CostDrawEvery -ge 0) -and !$CostCompare) {
 throw 'CPU affinity and draw controls require the isolated comparison probe.'
}
if (($CostMainCpu -ge 0) -ne ($CostWorkerMask -gt 0) -or
    ($CostMainCpu -ge 0 -and ($CostWorkerMask -band (1L -shl $CostMainCpu)))) {
 throw 'Set a main CPU and a separate, nonempty worker mask together.'
}
if ($CostDrawEvery -gt 0 -and ($CostSteps % $CostDrawEvery -or $CostWarmup % $CostDrawEvery)) {
 throw 'Draw periods must divide the warm-up and measurement lengths.'
}
if ($Mode -eq 'perceptioncost' -and $Cost -eq 'surge' -and $CostSteps -lt 240) {
 throw 'Surge needs at least 240 steps to verify power loss and recovery.'
}
if ($CostBuild -and ($Mode -ne 'perceptioncost' -or $CostCompare -in 'Native','Fixed' -or $Legacy)) {
 throw 'A frozen AAF build requires an enabled perceptioncost run.'
}
if ($CostCompareReview -and ($CostCompare -ne 'On' -or $CostSteps%48 -or $CostWarmup%48 -or $CostSightTrace -or $CostDisplayTrace -or $CostClrTrace -or $CostAllocationTrace)) {
 throw 'Review comparison needs On, complete 48-step cycles including warmup and no detailed traces.'
}
if (($CostDisplayTrace -or $CostClrTrace -or $CostAllocationTrace -or $CostSightTrace) -and $CostCompare -ne 'On') { throw 'Detailed trace requires the On comparison.' }
if ($CostCompare -and (!$CostScheduling -or $CostWait -or $CostItems -or $CostCompareRays -or $CostCompareTargets -or $Legacy -or $CostPriorityMatrix -or $CostPair -or $Pfo -or $CostWork -or $CostPolicies -ne 1 -or $CostConcurrency -or $CostPrefetch -or $CostBoxes -ne 4)) {
 throw 'Use the comparison probe with default surge scheduling settings.'
}
if ($CostWait -and !$CostScheduling) { throw 'CostWait requires CostScheduling.' }
if ($CostScheduling) {
 if ($CostPriorityMatrix -and ($CostPair -or $CostPolicies -ne 12 -or $CostConcurrency -or $CostPrefetch -or !$CostWork -or $CostSteps%2160 -or $CostWarmup%360)) {
  throw 'Priority matrix needs 12 policies, positive work, 2160-step cycles, warmup in multiples of 360 and no other scheduling overrides.'
 }
 if ($CostPair -and ($CostConcurrency -lt 1 -or $CostConcurrency -ge $CostPolicies -or !$CostWork -or $CostWarmup%60)) {
  throw 'CostPair requires a positive limit below the policy count, positive work and warmup divisible by 60.'
 }
 if ($Mode -ne 'perceptioncost' -or !$CostTrace -or $Cost -ne 'surge' -or $CostRepeats -ne 1 -or $CostSteps%240 -ne 0 -or $CostWarmup%12 -ne 0) {
  throw 'Use surge with -CostProfile -CostTrace -CostRepeats 1, steps divisible by 240 and warmup divisible by 12.'
 }
} elseif ($CostPriorityMatrix -or $CostPair -or $CostPolicies -ne 1 -or $CostConcurrency -or $CostWork -or $CostPrefetch) { throw 'Worker controls require -CostScheduling.' }
if ($CostItems -and !$CostProfile) { throw 'Item sampling requires -CostProfile.' }
if ($CostTrace) {
 if (!$CostProfile -or $CostWarmup -lt 300) { throw 'Tracing requires -CostProfile and at least 300 warm-up steps.' }
 $collector="$PSScriptRoot/Trace/bin/Release/net8.0-windows/SimTrace.exe"
 if (!(Test-Path -LiteralPath $collector)) { throw 'Build the isolated Trace project first.' }
}
if ($CostCycleAll -and ($Mode -ne 'perceptioncost' -or $Cost -ne 'surge')) { throw 'Use -CostCycleAll with surge.' }
if ($CostCompareTargets -and $CostCompareRays) { throw 'Choose a single ray comparison.' }
if (($CostCompareTargets -or $CostCompareRays) -and (!$CostProfile -or $CostSteps % 48 -ne 0)) {
 throw 'Paired ray timing requires -CostProfile and a multiple of 48 measured steps.'
}
if ($CostVerifyRays -and $CostCompare -and ($CostCompare -ne 'On' -or $CostAllocationTrace -or $CostSightTrace -or $CostCompareReview)) {
 throw 'Use a dedicated enabled comparison for ray verification.'
}
if ($CostProfile -and $CostVerifyRays -and !$CostCompare) { throw 'Time and verify rays in separate runs.' }
if (($CostProfile -or $CostVerifyRays) -and ($Mode -ne 'perceptioncost' -or $Cost -notin 'barrage','panels','giant','combined','surge')) {
 throw 'Ray checks and detailed profiling require a perception stress mode.'
}
if ($CostBoxes -ne 4 -and (!$CostProfile -or $Cost -notin 'giant','combined','surge')) {
 throw 'Box controls require a profiled large-map run.'
}
$game=(Resolve-Path "$PSScriptRoot/Game").Path
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$exe=Join-Path $game Barotrauma.exe
if (Get-Process Barotrauma -ErrorAction SilentlyContinue | Where-Object Path -EQ $exe){throw 'Trial busy'}
$tag="$Mode-$(Get-Date -Format yyyyMMdd-HHmmss)"
$mods=Join-Path $game LocalMods
$probe="$mods/CombatTrial"
$names=@('AdvancedAIFramework')
if ($CostCompare -in 'Native','Fixed') { $names=@() }
if ($Mode -eq 'perception') { $names += 'AdvancedAIFramework.Templates' }
if ($Mode -eq 'vce') { $names=@('Vanilla_Components_Expanded')+$names }
if($Pfo){$names=@('PathFindingOverhaul')+$names}
if ($Legacy) {
 $core=Join-Path $mods 'PathFindingOverhaul/bin/Windows/Client/PathFindingOverhaul.Core.dll'
 if(Test-Path -LiteralPath $core){
  $resolved=(Resolve-Path -LiteralPath $core).Path
  if($resolved -ne "$game\LocalMods\PathFindingOverhaul\bin\Windows\Client\PathFindingOverhaul.Core.dll"){throw 'Unexpected staging path'}
  Move-Item -LiteralPath $resolved -Destination (Join-Path $PSScriptRoot "$tag-Core.bak")
 }
}
foreach($name in $names){
 $base=if($name -eq 'PathFindingOverhaul' -and $Legacy){"$root/.local/Joint2/Legacy/$Legacy/PathFindingOverhaul"}else{"$root/../$name"}
 if($CostBuild -and $name -eq 'AdvancedAIFramework'){$base="$PSScriptRoot/Builds/$CostBuild"}
 if($Legacy -and $name -eq 'PathFindingOverhaul'){Write-Output "$Legacy $((Get-FileHash -LiteralPath "$base/bin/Windows/Client/PathFindingOverhaulClient.dll").Hash)"}
 $null=New-Item -ItemType Directory -Force "$mods/$name/bin/Windows/Client","$mods/$name/bin/Windows/Server"
 if(!$Legacy -or $name -eq "AdvancedAIFramework"){Copy-Item "$base/bin/Windows/Server/*.dll" "$mods/$name/bin/Windows/Server" -Force}
 Copy-Item "$base/filelist.xml","$base/PluginInfo.xml" "$mods/$name" -Force
 Copy-Item "$base/bin/Windows/Client/*" "$mods/$name/bin/Windows/Client" -Force
 if($name -eq 'Vanilla_Components_Expanded'){
  Copy-Item "$base/XML","$base/.Test" "$mods/$name" -Recurse -Force
 }elseif($name -eq 'PathFindingOverhaul'){
  $null=New-Item -ItemType Directory -Force "$mods/$name/Content/Texts"
  Copy-Item "$base/Content/Texts/English.xml" "$mods/$name/Content/Texts" -Force
 }
}
if ($Mode -in 'custom','perceptionexamples') {
 if ($Mode -eq 'perceptionexamples' -and $Examples -eq 'None') { throw 'Choose First, Last or Absent' }
 Set-Content "$game/custom-examples.txt" $Examples
 if ($Examples -ne 'None') {
  $extra = switch ($Examples) {
   'First' { 'Sensors','Sonar','Patrol' }
   'Last' { 'Patrol','Sonar','Sensors' }
   'Absent' { 'Patrol' }
  }
  foreach ($name in $extra) {
   $src="$root/../AdvancedAIFramework.Templates/Examples/CustomExtensions/$name"
   $pkg="$mods/$name"
   $null=New-Item -ItemType Directory -Force "$pkg/bin/Windows/Client","$pkg/bin/Windows/Server"
   Copy-Item "$src/filelist.xml","$src/PluginInfo.xml" $pkg -Force
   Copy-Item "$src/bin/Windows/Client/*.dll" "$pkg/bin/Windows/Client" -Force
   Copy-Item "$src/bin/Windows/Server/*.dll" "$pkg/bin/Windows/Server" -Force
   $names+=@($name)
  }
 }
}
$null=New-Item -ItemType Directory -Force $probe,"$mods/AAF-PFO-NavLab"
Copy-Item "$root/../AAF-PFO-NavLab/*" "$mods/AAF-PFO-NavLab" -Force
if ($Mode -eq 'traversal') {
 if (!$Pfo) { throw 'Use -Pfo for traversal' }
 python "$PSScriptRoot/TraversalFixture.py" "$root/../AAF-PFO-NavLab/AAF-PFO-NavLab.sub" "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub"
 if ($LASTEXITCODE) { throw 'Unable to stage traversal fixture' }
}
if ($Mode -in 'perceptiondock','dock') {
 $fixture="$PSScriptRoot/$tag.sub"
 python "$PSScriptRoot/DockFixture.py" "$root/../AAF-PFO-NavLab/AAF-PFO-NavLab.sub" $fixture
 if ($LASTEXITCODE) { throw 'Unable to stage docking ports' }
 Copy-Item -LiteralPath $fixture -Destination "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub" -Force
}
if ($Mode -eq 'perceptioncost' -and $Cost -in 'giant','combined','surge') {
 python "$PSScriptRoot/StressFixture.py" "$root/../AAF-PFO-NavLab/AAF-PFO-NavLab.sub" "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub" $CostBoxes
 if ($LASTEXITCODE) { throw 'Unable to stage large map' }
}
if ($Mode -eq 'perceptionworld') {
 python "$PSScriptRoot/PerceptionFixture.py" "$root/../AAF-PFO-NavLab/AAF-PFO-NavLab.sub" "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub"
 if ($LASTEXITCODE) { throw 'Unable to stage window' }
}
if ($Mode -in 'fire','ladder','laddergroup','ladderbatch') {
 python "$PSScriptRoot/FireFixture.py" "$root/../AAF-PFO-NavLab/AAF-PFO-NavLab.sub" "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub"
 if ($LASTEXITCODE) { throw 'Unable to stage fire lanes' }
}
if ($CostCompare) {
 $variant=($CostCompare -eq 'On').ToString().ToLowerInvariant()
 Copy-Item "$PSScriptRoot/Comparison/bin/$variant/CombatTrialClient.dll" $probe -Force
 Set-Content "$game/compare.txt" $CostCompare -Encoding ascii
} else { Copy-Item "$PSScriptRoot/Probe/bin/Client/CombatTrialClient.dll" $probe -Force }
$null=New-Item -ItemType Directory -Force "$mods/TestLog"
Copy-Item "$PSScriptRoot/Diagnostics/bin/Client/TestLogClient.dll" "$mods/TestLog" -Force
Set-Content "$mods/TestLog/filelist.xml" '<ContentPackage name="TestLog"><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
Set-Content "$mods/TestLog/PluginInfo.xml" '<PluginInfos><MainAssemblyInfo assemblypath="%ModDir%/TestLogClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
$names=@('TestLog')+$names
if($CostCompare -in 'Native','Fixed') {
 Set-Content "$probe/filelist.xml" '<ContentPackage name="CombatTrial"><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
 Set-Content "$probe/PluginInfo.xml" '<PluginInfos><MainAssemblyInfo assemblypath="%ModDir%/CombatTrialClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
} else {
Set-Content "$probe/filelist.xml" '<ContentPackage name="CombatTrial"><Dependency identifier="aaf" names="AdvancedAIFramework" order="Above" /><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
Copy-Item "$PSScriptRoot/Probe/bin/Client/PolicyProbe.dll" $probe -Force
Set-Content "$probe/PluginInfo.xml" '<PluginInfos><ExtraAssemblyInfo assemblypath="%ModDir%/PolicyProbe.dll" platforms="Windows" targets="Client" /><MainAssemblyInfo assemblypath="%ModDir%/CombatTrialClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
}
[xml]$config=Get-Content "$game/config_player.xml" -Raw
$list=$config.SelectSingleNode('/config/contentpackages/regularpackages')
$list.RemoveAll()
foreach ($name in ($names+@('CombatTrial','AAF-PFO-NavLab'))){
 $pkg=$config.CreateElement('package')
 $pkg.SetAttribute('path',"LocalMods/$name/filelist.xml")
 [void]$list.AppendChild($pkg)
}
$config.config.SetAttribute('pauseonfocuslost','false')
$config.config.SetAttribute('savedebugconsolelogs','true')
$config.config.graphicssettings.SetAttribute('displaymode','Windowed')
$config.config.graphicssettings.SetAttribute('width','1280')
$config.config.graphicssettings.SetAttribute('height','720')
$config.Save("$game/config_player.xml")
$approval=[xml]'<ApprovedAssemblies/>'
foreach($name in ($names+@('CombatTrial'))){
 foreach($asm in Get-ChildItem -File -Recurse -Filter '*.dll' -LiteralPath "$mods/$name"){
  $item=$approval.CreateElement('ApprovedAssembly')
  $item.SetAttribute('filePath',$asm.FullName.Replace('\','/'))
  $item.SetAttribute('hash',(Get-FileHash -LiteralPath $asm.FullName -Algorithm MD5).Hash)
  [void]$approval.DocumentElement.AppendChild($item)
 }
}
$approval.Save("$game/Data/approvedassemblies.xml")
Set-Content "$game/mode.txt" $Mode -Encoding ascii
if ($Mode -eq 'perceptioncost') { Set-Content "$game/perceptioncost.txt" "$Cost $tag $CostWarmup $CostSteps $CostRepeats $([int]$CostProfile.IsPresent) $CostBoxes $([int]$CostVerifyRays.IsPresent) $([int]$CostCompareRays.IsPresent) $([int]$CostCompareTargets.IsPresent) $([int]$CostCycleAll.IsPresent) $([int]$CostTrace.IsPresent) $([int]$CostItems.IsPresent) $([int]$CostScheduling.IsPresent) $CostPolicies $CostConcurrency $CostWork $CostPrefetch $([int]$CostPair.IsPresent) $CostPriorityMatrix $([int]$CostDisplayTrace.IsPresent) $([int]$CostSightTrace.IsPresent) $([int]$CostCompareReview.IsPresent) $([int]$CostAllocationTrace.IsPresent) $CostMainCpu $CostWorkerMask $CostDrawEvery $([int]$CostPhases.IsPresent) $([int]$CostReviewDetail.IsPresent) $([int]$CostFullReadings.IsPresent) $([int]$CostVolley.IsPresent) $([int]$CostContactLoss.IsPresent)" -Encoding ascii }
$log="$game/trial.log"
Set-Content $log "RUN $tag Pfo=$Pfo Legacy=$Legacy" -Encoding ascii
if ($Mode -eq 'perceptioncost') {
 $binary=if ($CostCompare -in 'Native','Fixed') { 'unloaded' } else {
  (Get-FileHash -Algorithm SHA256 -LiteralPath "$mods/AdvancedAIFramework/bin/Windows/Client/AdvancedAIFrameworkClient.dll").Hash
 }
 $fixture=(Get-FileHash -Algorithm SHA256 -LiteralPath "$probe/CombatTrialClient.dll").Hash
 $contract=if($binary -eq 'unloaded') { 'unloaded' } else {
  (Get-FileHash -Algorithm SHA256 -LiteralPath "$mods/AdvancedAIFramework/bin/Windows/Client/AdvancedAIFramework.Contracts.dll").Hash
 }
 $map=(Get-FileHash -Algorithm SHA256 -LiteralPath "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub").Hash
 Add-Content $log "BUILD framework=$binary probe=$fixture contracts=$contract build=$CostBuild map=$map" -Encoding ascii
}
$proc=Start-Process -WindowStyle Hidden -FilePath $exe -WorkingDirectory $game -ArgumentList '-skipintro' -PassThru -RedirectStandardOutput "$PSScriptRoot/$tag-out.log" -RedirectStandardError "$PSScriptRoot/$tag-err.log"
$end=(Get-Date).AddSeconds($(if ($Mode -eq 'perceptioncost') { [Math]::Max(1000,120+($CostSteps+$CostWarmup)*$CostRepeats/20) } else { 265 }))
$capture=$null
try{
 if ($CostTrace) {
  $capture=Start-Process -WindowStyle Hidden -FilePath $collector -WorkingDirectory $PSScriptRoot -ArgumentList @($proc.Id,$tag,[int]$CostItems.IsPresent,[int]$CostScheduling.IsPresent,[int]$CostWait.IsPresent,[int]($CostDisplayTrace -or $CostClrTrace -or $CostAllocationTrace),[int]$CostReviewStacks.IsPresent) -PassThru -RedirectStandardOutput "$PSScriptRoot/$tag-capture.log" -RedirectStandardError "$PSScriptRoot/$tag-capture-err.log"
 }
 do{
 Start-Sleep -Seconds 1
 $proc.Refresh()
 if(!$proc.HasExited){ "$($proc.CPU) $($proc.WorkingSet64) $($proc.MainWindowTitle)" | Add-Content "$PSScriptRoot/$tag-monitor.log" }
 $done=Select-String -LiteralPath $log -Pattern '^(ERROR|DONE)' -Quiet
 }until($proc.HasExited -or $done -or (Get-Date) -gt $end)
}finally{
 if(!$proc.HasExited){Stop-Process -InputObject $proc; $proc.WaitForExit()}
 Copy-Item $log "$PSScriptRoot/$tag.log"
 if ($capture -and (!$capture.WaitForExit(30000) -or $capture.ExitCode -ne 0)) {
  throw "Trace incomplete. Check $tag-capture.log and $tag-capture-err.log"
 }
}
Get-Content $log -Tail 6
if(!(Select-String -LiteralPath $log -Pattern '^DONE' -Quiet)){Get-Content "$PSScriptRoot/$tag-out.log" -Tail 18;throw "Trial $tag failed"}
