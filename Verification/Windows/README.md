# Isolated Windows trials

These sources are test-only. They expect a Windows Barotrauma installation with the game DLLs, both built mods and AAF-PFO-NavLab in LocalMods. Do not install the trial plugins in a player profile. Stage a fresh directory under the AAF checkout. The copied scripts edit the copied game configuration, save location and assembly approvals, start hidden processes, then stop only the test instances. Review the local plugin files before running. Network.ps1 requires free UDP ports 38258 and 38259, creates a private password and checks the test server loopback binding before connecting.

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
foreach ($mode in 'nav','staticnav','repair','cut','yield','fault','pending','slices','reservation','cutreset','timeout','transfer','revoke') { & "$trial/Compat.ps1" -Mode $mode -Pfo }
& "$trial/Solo.ps1"
& "$trial/Network.ps1"
~~~

For legacy trials first build WindowsClient from each exact PFO revision in .local/Joint2/Legacy/<revision>/PathFindingOverhaul. Use -Mode nav -Pfo -Legacy with df456fe, ab8665f and 942fd8f in the fresh trial before staging any 2.0 PFO files. Do not stage duplicate packages with the same identifier. Keep logs for unsuccessful starts too.

Check the selected provider, actual route, door restrictions, legacy counters, receipt count and item condition in the timestamped logs. A DONE line means the probe finished. It does not guarantee success. Match the server and client records by UTC, round and actor ID. Authority must stay off on the network client. End-of-round counters must return to zero. A released bot may resume vanilla movement. The server reports the current vanilla objective during the pause. Check that client debug expiration falls between revocation and restoration. The staticnav probe compares the full ordinary observation and events for two hidden positions in the same simulation step, then compares the privileged coordinates.

The network fixture simulates entitlement changes at the private server's debug subscription check only. The client still uses the live subscription protocol. The server records actual passage entry from CharacterAgent before the third revocation. In solo mode the physics probe creates a temporary fast non-vessel fixture and removes it after checking both search windows. The session probes temporarily suspend snapshot publication after resetting the real query pool. Inspect RESET, STOP, AVAILABLE, OUTCOME and FAULT in each log and reject a run that never reached the requested phase.
