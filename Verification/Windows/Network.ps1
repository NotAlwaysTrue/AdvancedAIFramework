param([ValidateSet('traversal','perception','custom','ladder','ladderpair','fire','station','session','handoff','safety','terrain','dock','qualify','suite','melee','boundary','preset','expire','yieldlock','native','cancel','identity','stun','rebind','regression','pure','parallel','yield','control','directed','crossing','once','mixed','swap')][string]$Mode='regression',[switch]$WayPoint,[ValidateRange(1,2)][int]$Clients=1,[ValidateRange(1024,65534)][int]$Port=38258)
if ((Split-Path $PSScriptRoot -Leaf) -ne 'JointTrial' -or
    (Split-Path (Split-Path $PSScriptRoot -Parent) -Leaf) -ne '.local') {
    throw 'Run the staged copy in .local/JointTrial. See Verification/Windows/README.md.'
}
$ErrorActionPreference='Stop'
$game=(Resolve-Path "$PSScriptRoot/Game").Path
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$exe=Join-Path $game Barotrauma.exe
if (Get-Process Barotrauma,DedicatedServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -in @($exe,"$game\DedicatedServer.exe") }){throw 'Trial busy'}
if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveUdpListeners().Port |
    Where-Object { $_ -eq $Port -or $_ -eq $Port+1 }) { throw "Loopback port in use" }
$tag="net-$Mode-$(Get-Date -Format yyyyMMdd-HHmmss)"
$mods=Join-Path $game LocalMods
$probe="$mods/JointNet"
$names=@('AdvancedAIFramework')
if(!$WayPoint){$names=@('PathFindingOverhaul')+$names}
elseif($Mode -eq 'regression'){throw 'The debug regression requires PFO.'}
Set-Content "$game/networkmode.txt" $Mode -Encoding ascii
foreach($name in $names){
 $base="$root/../$name"
 $null=New-Item -ItemType Directory -Force "$mods/$name/bin/Windows/Client","$mods/$name/bin/Windows/Server"
 Copy-Item "$base/bin/Windows/Server/*.dll" "$mods/$name/bin/Windows/Server" -Force
 Copy-Item "$base/filelist.xml","$base/PluginInfo.xml" "$mods/$name" -Force
 Copy-Item "$base/bin/Windows/Client/*" "$mods/$name/bin/Windows/Client" -Force
 if($name -eq 'PathFindingOverhaul'){
  $null=New-Item -ItemType Directory -Force "$mods/$name/Content/Texts"
  Copy-Item "$base/Content/Texts/English.xml" "$mods/$name/Content/Texts" -Force
 }
}
$null=New-Item -ItemType Directory -Force $probe,"$mods/AAF-PFO-NavLab"
Copy-Item "$root/../AAF-PFO-NavLab/*" "$mods/AAF-PFO-NavLab" -Force
if ($Mode -eq 'traversal') {
 if ($WayPoint) { throw 'Traversal requires PFO' }
 python "$PSScriptRoot/TraversalFixture.py" "$root/../AAF-PFO-NavLab/AAF-PFO-NavLab.sub" "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub"
 if ($LASTEXITCODE) { throw 'Unable to stage traversal fixture' }
}
if ($Mode -in 'fire','ladder','ladderpair') {
 python "$PSScriptRoot/FireFixture.py" "$root/../AAF-PFO-NavLab/AAF-PFO-NavLab.sub" "$mods/AAF-PFO-NavLab/AAF-PFO-NavLab.sub"
 if ($LASTEXITCODE) { throw 'Unable to stage fire lanes' }
}
foreach($side in 'Server','Client'){ Copy-Item "$PSScriptRoot/Network/bin/$side/JointNet$side.dll" $probe -Force }
Set-Content "$probe/filelist.xml" '<ContentPackage name="JointNet"><Dependency identifier="aaf" names="AdvancedAIFramework" order="Above" /><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
Copy-Item "$PSScriptRoot/Network/bin/Client/PolicyProbe.dll" $probe -Force
Set-Content "$probe/PluginInfo.xml" '<PluginInfos><ExtraAssemblyInfo assemblypath="%ModDir%/PolicyProbe.dll" platforms="Windows" targets="Client,Server" /><MainAssemblyInfo assemblypath="%ModDir%/JointNetServer.dll" platforms="Windows" targets="Server" /><MainAssemblyInfo assemblypath="%ModDir%/JointNetClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
[xml]$config=Get-Content "$game/config_player.xml" -Raw
$list=$config.SelectSingleNode('/config/contentpackages/regularpackages')
$list.RemoveAll()
foreach ($name in ($names+@('JointNet','AAF-PFO-NavLab'))){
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
foreach($name in ($names+@('JointNet'))){
 foreach($asm in Get-ChildItem -File -Recurse -Filter '*.dll' -LiteralPath "$mods/$name"){
  $item=$approval.CreateElement('ApprovedAssembly')
  $item.SetAttribute('filePath',$asm.FullName.Replace('\','/'))
  $item.SetAttribute('hash',(Get-FileHash -LiteralPath $asm.FullName -Algorithm MD5).Hash)
  [void]$approval.DocumentElement.AppendChild($item)
 }
}

$approval.Save("$game/Data/approvedassemblies.xml")
if ($Clients -eq 2) {
 if ($Mode -notin 'ladder','ladderpair','custom','perception','traversal') {throw 'Unsupported two-client trial'}
 $second=Join-Path $PSScriptRoot 'Observer'
 if (!(Test-Path $second)) {
    Copy-Item -LiteralPath $game -Destination $second -Recurse
 } else {
    Copy-Item "$game/LocalMods","$game/config_player.xml","$game/networkmode.txt" $second -Recurse -Force
 }
 [xml]$copy=Get-Content "$second/config_player.xml" -Raw
 $copy.config.SetAttribute('savepath',"$second/Data/Saves")
 $copy.Save("$second/config_player.xml")
 $approval.OuterXml.Replace($game.Replace('\','/'),$second.Replace('\','/')) | Set-Content "$second/Data/approvedassemblies.xml"
 Set-Content "$second/netClient.log" $tag
}
$pw=[guid]::NewGuid().ToString("N")
$processes=@()
function Start-LocalTrial([string]$exeName,[string]$arguments,[string]$dir=$game,[string]$label=$exeName){
 $info=[Diagnostics.ProcessStartInfo]::new("$dir/$exeName.exe")
 $info.UseShellExecute=$false
 $info.CreateNoWindow=$true
 $info.WindowStyle='Hidden'
 $info.RedirectStandardInput=$true
 $info.RedirectStandardOutput=$true
 $info.RedirectStandardError=$true
 $info.WorkingDirectory=$dir
 $info.Environment['JOINT_TEST_CLIENTS']=[string]$Clients
 $info.Environment['JOINT_TEST_NAME']="Joint$label"
 $info.Arguments=$arguments
 $info.Environment['JOINT_TEST_PASSWORD']=$pw
 $info.Environment['JOINT_TEST_PORT']=[string]$Port
 $proc=[Diagnostics.Process]::Start($info)
 return @{proc=$proc; output=$proc.StandardOutput.ReadToEndAsync(); errors=$proc.StandardError.ReadToEndAsync(); name=$label}
}
Set-Content "$game/netServer.log","$game/netClient.log" $tag
try {
 $server=Start-LocalTrial DedicatedServer "-name Joint -public false -upnp false -port $Port -queryport $($Port+1) -password $pw -simpleio"
 $processes+=$server
 $deadline=(Get-Date).AddSeconds(60)
 do {Start-Sleep -Milliseconds 500}until($server.proc.HasExited -or (Select-String "$game/netServer.log" -Pattern 'LOOPBACK 127.0.0.1|ERROR' -Quiet) -or (Get-Date) -gt $deadline)
 if(!(Select-String "$game/netServer.log" -Pattern 'LOOPBACK 127.0.0.1' -Quiet)){throw "No loopback confirmation"}
 $client=Start-LocalTrial Barotrauma "-skipintro"
 $processes+=$client
 if ($Clients -eq 2) {
  # Stagger lobby handshakes so both peers have independent join confirmations.
  $joinDeadline=(Get-Date).AddSeconds(40)
  do { Start-Sleep -Milliseconds 500 } until ($client.proc.HasExited -or (Select-String -LiteralPath "$game/netServer.log" -Pattern 'clients=1' -Quiet) -or (Get-Date) -gt $joinDeadline)
  $observer=Start-LocalTrial Barotrauma "-skipintro" $second 'Observer'
  $processes+=$observer
 }
 $deadline=(Get-Date).AddSeconds(230)
 # Only the probe emits a terminal marker after the timestamp. Forwarded console messages start with ERR.
 $terminal='^\d{2}:\d{2}:\d{2}\.\d{3} (ERROR|DONE)( |$)'
 do {Start-Sleep -Seconds 1}until($server.proc.HasExited -or $client.proc.HasExited -or ($Clients -eq 2 -and ($observer.proc.HasExited -or
 (Select-String "$second/netClient.log","$game/netClient.log" -Pattern "peer=False.*ServerListScreen" -Quiet))) -or (Select-String "$game/netServer.log","$game/netClient.log" -Pattern $terminal -CaseSensitive -Quiet) -or (Get-Date) -gt $deadline)
}finally{
 foreach($p in $processes){
  if(!$p.proc.HasExited){$p.proc.Kill();$p.proc.WaitForExit()}
  $p.output.Result.Replace($pw,'[redacted]')|Set-Content "$PSScriptRoot/$tag-$($p.name)-out.log"
  $p.errors.Result.Replace($pw,'[redacted]')|Set-Content "$PSScriptRoot/$tag-$($p.name)-err.log"
 }
 if ($Clients -eq 2) {Copy-Item "$second/netClient.log" "$PSScriptRoot/$tag-Observer.log"}
 foreach($side in 'Client','Server'){
  $log="$game/net$side.log"
  Copy-Item $log "$PSScriptRoot/$tag-$side.log"
  Get-Content $log -Tail 3
 }
}
if ($Mode -eq 'traversal') {
 $logs=@("$PSScriptRoot/$tag-Server.log","$PSScriptRoot/$tag-Client.log")
 if ($Clients -eq 2) { $logs+="$PSScriptRoot/$tag-Observer.log" }
 python "$PSScriptRoot/CheckTraversal.py" @logs
 if ($LASTEXITCODE) { throw "Traversal validation failed in $tag" }
}
if ($Mode -eq 'perception') {
 $result=Get-Content "$PSScriptRoot/$tag-Server.log" -Raw
 if ($result -notmatch 'PASS map order event scope loss reacquisition' -or $result -notmatch 'DONE perception') {
  throw "Incomplete perception trial in $tag"
 }
 $peers=@('Client')
 if ($Clients -eq 2) { $peers += 'Observer' }
 foreach ($peer in $peers) {
  $evidence=Get-Content "$PSScriptRoot/$tag-$peer.log" -Raw
  if ($evidence -match 'authority=True' -or $evidence -notmatch 'screen=GameScreen authority=False') {
   throw "Missing client authority evidence in $tag $peer"
  }
 }
}
if ($Mode -eq 'custom') {
 $result = Get-Content "$PSScriptRoot/$tag-Server.log" -Raw
 if ($result -notmatch '(?m)^\d\d:\d\d:\d\d\.\d+ DONE custom' -or $result -notmatch 'PASS scan .*effect=1 dispose=1 consumed=1') {
  throw "Incomplete custom trial in $tag"
 }
 $peers = @('Client')
 if ($Clients -eq 2) { $peers += 'Observer' }
 foreach ($peer in $peers) {
  $evidence = Get-Content "$PSScriptRoot/$tag-$peer.log" -Raw
  if ($evidence -match 'authority=True' -or $evidence -notmatch 'screen=GameScreen authority=False') {
   throw "Missing client authority evidence in $tag $peer"
  }
 }
}
if ($Mode -in 'ladder','ladderpair') {
 $result = Get-Content "$PSScriptRoot/$tag-Server.log" -Raw
 if ($result -notmatch '(?m)^\d\d:\d\d:\d\d\.\d+ DONE ladder .*pass=True .*projectile=True .*uses=1 attempts=1 spent=True state=Holding') {
  throw "Unconfirmed shot or incomplete navigation in $tag"
 }
 $peers = @('Client')
 if ($Clients -eq 2) { $peers += 'Observer' }
 foreach ($peer in $peers) {
  $evidence = Get-Content "$PSScriptRoot/$tag-$peer.log" -Raw
  if ($evidence -match 'authority=True' -or $evidence -notmatch 'authority=False' -or
      $evidence -notmatch '(?s)AMMO actor=(\d+) weapon=(\d+) rounds=1 .*?AMMO actor=\1 weapon=\2 rounds=0 ') {
   throw "Missing remote ammunition change or invalid client authority in $tag $peer"
  }
 }
}
