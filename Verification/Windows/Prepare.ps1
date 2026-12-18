if ((Split-Path $PSScriptRoot -Leaf) -ne 'JointTrial' -or
    (Split-Path (Split-Path $PSScriptRoot -Parent) -Leaf) -ne '.local') {
    throw 'Run the staged copy in .local/JointTrial. See Verification/Windows/README.md.'
}
$ErrorActionPreference = 'Stop'
$installed = (Resolve-Path -LiteralPath "$PSScriptRoot/../../../..").Path
$game = Join-Path $PSScriptRoot 'Game'
if (Test-Path -LiteralPath $game) { throw "Game already exists at $game" }
foreach ($name in 'Barotrauma.exe','DedicatedServer.exe','config_player.xml','Content','DLC','x64','Data') {
    if (!(Test-Path -LiteralPath (Join-Path $installed $name))) { throw "Missing $name in $installed" }
}
New-Item -ItemType Directory -Path $game | Out-Null
New-Item -ItemType Directory -Path "$game/Data/Saves","$game/Submarines","$game/LocalMods" -Force | Out-Null
Get-ChildItem -LiteralPath $installed -File |
    Where-Object { $_.Extension -in '.dll','.exe','.json','.pdb' -or $_.Name -eq 'hintmanager.xml' } |
    Copy-Item -Destination $game
Get-ChildItem -LiteralPath "$installed/Data" -File |
    Where-Object { $_.Name -in 'campaignsettings.xml','dlc_catalog.xml','forbiddenwordlist.txt','karmasettings.xml','languageoptions.xml','permissionpresets.xml','PublicKey.dat' } |
    Copy-Item -Destination "$game/Data"
foreach ($name in 'Content','DLC','x64') {
    Copy-Item -LiteralPath (Join-Path $installed $name) -Destination $game -Recurse -Force
}
[xml]$config = Get-Content -LiteralPath "$installed/config_player.xml" -Raw
$config.config.SetAttribute('savepath', "$game/Data/Saves")
$config.SelectSingleNode('/config/contentpackages/regularpackages').RemoveAll()
$config.Save("$game/config_player.xml")
Set-Content -LiteralPath "$game/steam_appid.txt" -Value '602960' -Encoding ascii
