if ((Split-Path $PSScriptRoot -Leaf) -ne 'JointTrial' -or
    (Split-Path (Split-Path $PSScriptRoot -Parent) -Leaf) -ne '.local') {
    throw 'Run the staged copy in .local/JointTrial. See Verification/Windows/README.md.'
}
$ErrorActionPreference='Stop'
$game=(Resolve-Path "$PSScriptRoot/Game").Path
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$exe=Join-Path $game Barotrauma.exe
if (Get-Process Barotrauma,DedicatedServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -in @($exe,"$game\DedicatedServer.exe") }){throw 'Trial busy'}
$tag="net-$(Get-Date -Format yyyyMMdd-HHmmss)"
$mods=Join-Path $game LocalMods
$probe="$mods/JointNet"
$names=@('AdvancedAIFramework')
$names=@('PathFindingOverhaul')+$names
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
foreach($side in 'Server','Client'){ Copy-Item "$PSScriptRoot/Network/bin/$side/JointNet$side.dll" $probe -Force }
Set-Content "$probe/filelist.xml" '<ContentPackage name="JointNet"><Dependency identifier="aaf" names="AdvancedAIFramework" order="Above" /><PluginInfo file="%ModDir%/PluginInfo.xml" /></ContentPackage>'
Set-Content "$probe/PluginInfo.xml" '<PluginInfos><MainAssemblyInfo assemblypath="%ModDir%/JointNetServer.dll" platforms="Windows" targets="Server" /><MainAssemblyInfo assemblypath="%ModDir%/JointNetClient.dll" platforms="Windows" targets="Client" /></PluginInfos>'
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
$pw=[guid]::NewGuid().ToString("N")
$processes=@()
function Start-LocalTrial([string]$exeName,[string]$arguments){
 $info=[Diagnostics.ProcessStartInfo]::new("$game/$exeName.exe")
 $info.UseShellExecute=$false
 $info.CreateNoWindow=$true
 $info.WindowStyle='Hidden'
 $info.RedirectStandardInput=$true
 $info.RedirectStandardOutput=$true
 $info.RedirectStandardError=$true
 $info.WorkingDirectory=$game
 $info.Arguments=$arguments
 $info.Environment['JOINT_TEST_PASSWORD']=$pw
 $proc=[Diagnostics.Process]::Start($info)
 return @{proc=$proc; output=$proc.StandardOutput.ReadToEndAsync(); errors=$proc.StandardError.ReadToEndAsync(); name=$exeName}
}
Set-Content "$game/netServer.log","$game/netClient.log" $tag
try {
 $server=Start-LocalTrial DedicatedServer "-name Joint -public false -upnp false -port 38258 -queryport 38259 -password $pw -simpleio"
 $processes+=$server
 $deadline=(Get-Date).AddSeconds(60)
 do {Start-Sleep -Milliseconds 500}until($server.proc.HasExited -or (Select-String "$game/netServer.log" -Pattern 'LOOPBACK 127.0.0.1|ERROR' -Quiet) -or (Get-Date) -gt $deadline)
 if(!(Select-String "$game/netServer.log" -Pattern 'LOOPBACK 127.0.0.1' -Quiet)){throw "No loopback confirmation"}
 $client=Start-LocalTrial Barotrauma "-skipintro"
 $processes+=$client
 $deadline=(Get-Date).AddSeconds(200)
 do {Start-Sleep -Seconds 1}until($server.proc.HasExited -or $client.proc.HasExited -or (Select-String "$game/netServer.log","$game/netClient.log" -Pattern ' ERROR | DONE' -Quiet) -or (Get-Date) -gt $deadline)
}finally{
 foreach($p in $processes){
  if(!$p.proc.HasExited){$p.proc.Kill();$p.proc.WaitForExit()}
  $p.output.Result.Replace($pw,'[redacted]')|Set-Content "$PSScriptRoot/$tag-$($p.name)-out.log"
  $p.errors.Result.Replace($pw,'[redacted]')|Set-Content "$PSScriptRoot/$tag-$($p.name)-err.log"
 }
 foreach($side in 'Client','Server'){
  $log="$game/net$side.log"
  Copy-Item $log "$PSScriptRoot/$tag-$side.log"
  Get-Content $log -Tail 3
 }
}
