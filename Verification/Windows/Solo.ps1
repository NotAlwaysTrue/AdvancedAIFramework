if ((Split-Path $PSScriptRoot -Leaf) -ne 'JointTrial' -or
    (Split-Path (Split-Path $PSScriptRoot -Parent) -Leaf) -ne '.local') {
    throw 'Run the staged copy in .local/JointTrial. See Verification/Windows/README.md.'
}
$ErrorActionPreference='Stop'
$Pfo=$true;$Mode='solo';$Legacy=$null
$game=(Resolve-Path "$PSScriptRoot/Game").Path
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$exe=Join-Path $game Barotrauma.exe
if (Get-Process Barotrauma -ErrorAction SilentlyContinue | Where-Object Path -EQ $exe){throw 'Trial busy'}
$tag="$Mode-$(Get-Date -Format yyyyMMdd-HHmmss)"
$mods=Join-Path $game LocalMods
$probe="$mods/Solo"
$names=@()
if($Pfo){$names=@('PathFindingOverhaul')+$names}
foreach($name in $names){
 $base="$root/../$name"
 $null=New-Item -ItemType Directory -Force "$mods/$name/bin/Windows/Client","$mods/$name/bin/Windows/Server"
 Copy-Item "$base/bin/Windows/Server/*.dll" "$mods/$name/bin/Windows/Server" -Force
 Copy-Item "$base/filelist.xml","$base/PluginInfo.xml" "$mods/$name" -Force
 Copy-Item "$base/bin/Windows/Client/*" "$mods/$name/bin/Windows/Client" -Force
 if($name -ne 'AdvancedAIFramework'){
  $null=New-Item -ItemType Directory -Force "$mods/$name/Content/Texts"
  Copy-Item "$base/Content/Texts/English.xml" "$mods/$name/Content/Texts" -Force
 }
}
$null=New-Item -ItemType Directory -Force $probe,"$mods/AAF-PFO-NavLab"
Copy-Item "$root/../AAF-PFO-NavLab/*" "$mods/AAF-PFO-NavLab" -Force
Copy-Item "$PSScriptRoot/Solo/bin/Client/SoloClient.dll" $probe -Force
$null=New-Item -ItemType Directory -Force "$mods/TestLog"
Copy-Item "$PSScriptRoot/Diagnostics/bin/Client/TestLogClient.dll" "$mods/TestLog" -Force
Set-Content "$mods/TestLog/filelist.xml" '<ContentPackage name="TestLog"><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
Set-Content "$mods/TestLog/PluginInfo.xml" '<PluginInfos><MainAssemblyInfo assemblypath="%ModDir%/TestLogClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
$names=@('TestLog')+$names
Set-Content "$probe/filelist.xml" '<ContentPackage name="Solo"><Dependency identifier="pfo" names="PathFinding Overhaul" order="Above" /><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
Set-Content "$probe/PluginInfo.xml" '<PluginInfos><MainAssemblyInfo assemblypath="%ModDir%/SoloClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
[xml]$config=Get-Content "$game/config_player.xml" -Raw
$list=$config.SelectSingleNode('/config/contentpackages/regularpackages')
$list.RemoveAll()
foreach ($name in ($names+@('Solo','AAF-PFO-NavLab'))){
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
foreach($name in ($names+@('Solo'))){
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
$end=(Get-Date).AddSeconds(90)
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
