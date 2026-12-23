param([ValidateSet('controllerreset','custom','ladderbatch','ladder','fire','station','session','handoff','safety','terrain','dock','lifecycle','qualify','suite','inventory','reload','supply','weapons','subclasses','vce','melee','boundary','preset','expire','yieldlock','native','cancel','identity','stun','rebind','control','directed','crossing','once','mixed','swap','pure','parallel','hold','nav','rise','still','local','engage','slow','staticnav','yield','repair','cut','fault','timeout','slices','reservation','cutreset','revoke','transfer','pending')][string]$Mode='hold',[ValidateSet('None','First','Last','Absent')][string]$Examples='None',[switch]$Pfo,[ValidateSet('df456fe','ab8665f','942fd8f')][string]$Legacy)
$ErrorActionPreference='Stop'
$game=(Resolve-Path "$PSScriptRoot/Game").Path
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$exe=Join-Path $game Barotrauma.exe
if (Get-Process Barotrauma -ErrorAction SilentlyContinue | Where-Object Path -EQ $exe){throw 'Trial busy'}
$tag="$Mode-$(Get-Date -Format yyyyMMdd-HHmmss)"
$mods=Join-Path $game LocalMods
$probe="$mods/CombatTrial"
$names=@('AdvancedAIFramework')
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
if ($Mode -eq 'custom') {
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
if ($Mode -in 'fire','ladder','ladderbatch') {
 python "$PSScriptRoot/FireFixture.py" "$root/../AAF-PFO-NavLab/AAF-PFO-NavLab.sub" "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub"
 if ($LASTEXITCODE) { throw 'Unable to stage fire lanes' }
}
Copy-Item "$PSScriptRoot/Probe/bin/Client/CombatTrialClient.dll" $probe -Force
$null=New-Item -ItemType Directory -Force "$mods/TestLog"
Copy-Item "$PSScriptRoot/Diagnostics/bin/Client/TestLogClient.dll" "$mods/TestLog" -Force
Set-Content "$mods/TestLog/filelist.xml" '<ContentPackage name="TestLog"><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
Set-Content "$mods/TestLog/PluginInfo.xml" '<PluginInfos><MainAssemblyInfo assemblypath="%ModDir%/TestLogClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
$names=@('TestLog')+$names
Set-Content "$probe/filelist.xml" '<ContentPackage name="CombatTrial"><Dependency identifier="aaf" names="AdvancedAIFramework" order="Above" /><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
Set-Content "$probe/PluginInfo.xml" '<PluginInfos><MainAssemblyInfo assemblypath="%ModDir%/CombatTrialClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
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
$log="$game/trial.log"
Set-Content $log "RUN $tag Pfo=$Pfo Legacy=$Legacy" -Encoding ascii
$proc=Start-Process -WindowStyle Hidden -FilePath $exe -WorkingDirectory $game -ArgumentList '-skipintro' -PassThru -RedirectStandardOutput "$PSScriptRoot/$tag-out.log" -RedirectStandardError "$PSScriptRoot/$tag-err.log"
$end=(Get-Date).AddSeconds(265)
try{
 do{
 Start-Sleep -Seconds 1
 $proc.Refresh()
 if(!$proc.HasExited){ "$($proc.CPU) $($proc.WorkingSet64) $($proc.MainWindowTitle)" | Add-Content "$PSScriptRoot/$tag-monitor.log" }
 $done=Select-String -LiteralPath $log -Pattern '^(ERROR|DONE)' -Quiet
 }until($proc.HasExited -or $done -or (Get-Date) -gt $end)
}finally{
 if(!$proc.HasExited){Stop-Process -InputObject $proc; $proc.WaitForExit()}
 Copy-Item $log "$PSScriptRoot/$tag.log"
}
Get-Content $log -Tail 6
if(!(Select-String -LiteralPath $log -Pattern '^DONE' -Quiet)){Get-Content "$PSScriptRoot/$tag-out.log" -Tail 18;throw "Trial $tag failed"}
