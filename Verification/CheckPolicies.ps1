# Compile two deliberately invalid projects in an isolated scratch directory.
param([string]$PackageCache, [string]$DependencySource)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
$dir=Join-Path $root ".local/PolicyChecks-$([Guid]::NewGuid().ToString('N'))"
$null=New-Item -ItemType Directory -Path $dir
$version=([xml](Get-Content "$root/NuGet/AdvancedAIFramework.ReferenceAssemblies.csproj" -Raw)).Project.PropertyGroup.PackageVersion
$restore=@('-p:NuGetAudit=false','--source',"$root/bin/Packages")
if ($DependencySource) { $restore+=@('--source',$DependencySource) }
if ($PackageCache) { $restore+="-p:RestorePackagesPath=$PackageCache" }
$game=(Resolve-Path "$root/../../Barotrauma.dll").Path
$helper="$dir/Helper"
$null=New-Item -ItemType Directory -Path $helper
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
  <ItemGroup><Reference Include="Barotrauma"><HintPath>$game</HintPath></Reference></ItemGroup>
</Project>
"@ | Set-Content "$helper/Helper.csproj"
'public class Helper { public static object Hidden() => typeof(Barotrauma.Character); }' | Set-Content "$helper/Helper.cs"
foreach ($test in 'Direct','Indirect') {
    $project="$dir/$test"
    $null=New-Item -ItemType Directory -Path $project
    $ref=if ($test -eq 'Direct') { "<Reference Include='Barotrauma'><HintPath>$game</HintPath></Reference>" }
         else { "<ProjectReference Include='../Helper/Helper.csproj' />" }
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net8.0</TargetFramework><AafPolicyProject>true</AafPolicyProject></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="AdvancedAIFramework.Contracts" Version="[$version]" />
    $ref
  </ItemGroup>
</Project>
"@ | Set-Content "$project/Invalid.csproj"
    $code=if ($test -eq 'Direct') { 'typeof(Barotrauma.Character)' } else { 'Helper.Hidden()' }
    "public class Invalid { public object Read() => $code; }" | Set-Content "$project/Invalid.cs"
    dotnet build "$project/Invalid.csproj" -c Release -m:1 @restore *> "$project/build.log"
    if (!$LASTEXITCODE -or !(Select-String -LiteralPath "$project/build.log" -SimpleMatch -Pattern 'AAF3001' -Quiet)) {
        throw "Expected AAF3001 for $test. Inspect $project/build.log"
    }
    Write-Output "PASS $test AAF3001"
}
