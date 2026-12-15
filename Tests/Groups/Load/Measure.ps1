param(
    [string] $BaselineSource,
    [string] $OutputDirectory,
    [ValidateRange(60, 360000)] [int] $Steps = 720,
    [ValidateRange(1, 50)] [int] $Repeats = 3
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
if (!$OutputDirectory) { $OutputDirectory = "$root/.local/GroupLoad-$(Get-Date -Format yyyyMMdd-HHmmss)" }
if (Test-Path -LiteralPath $OutputDirectory) { throw "Choose a new results folder ($OutputDirectory already exists)." }
$dir = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$variants = @('current', 'group')
$sources = @{ current = "$root/CsProjectSource/SharedProject/SharedSource" }
if ($BaselineSource) {
    $sources.original = (Resolve-Path -LiteralPath $BaselineSource).Path
    $variants = @('original') + $variants
}

function Get-Percentile95([double[]] $Values) {
    [array]::Sort($Values)
    [Math]::Round($Values[[int][Math]::Ceiling(.95 * $Values.Length) - 1], 4)
}

foreach ($kind in $sources.Keys) {
    $extra = @()
    if ($kind -eq 'original') { $extra = @("-p:BaselineSource=$($sources.original)") }
    Get-ChildItem "$($sources[$kind])/*/*.cs", "$PSScriptRoot/Program.cs", "$PSScriptRoot/Load.csproj" |
        Get-FileHash | Export-Csv "$dir/source-$kind.csv"
    dotnet build "$PSScriptRoot/Load.csproj" -c Release -m:1 -v:q @extra -o "$dir/$kind"
    if ($LASTEXITCODE) { throw "Cannot build $kind." }
}
dotnet --version | Set-Content -LiteralPath "$dir/sdk.txt"

foreach ($repeat in 1..$Repeats) {
    foreach ($members in 3, 100) {
        foreach ($batch in 2, 32) {
            # Rotate the three variants so no one variant always runs first.
            foreach ($index in 0..($variants.Length - 1)) {
                $variant = $variants[($index + $repeat - 1) % $variants.Length]
                $mode = if ($variant -eq 'group') { 'group' } else { 'batch' }
                $kind = if ($variant -eq 'original') { 'original' } else { 'current' }
                $file = "$dir/$repeat-$members-$batch-$variant.json"
                dotnet "$dir/$kind/Load.dll" $mode $members $batch $Steps | Set-Content -LiteralPath $file
                if ($LASTEXITCODE) { throw "Load failed ($file)." }
                $result = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
                if ($result.TickUs.Count -ne $Steps -or $result.Ages.Count -ne $result.applied -or
                    $result.StepsToApply.Count -ne $result.applied -or $result.pending -lt 0 -or
                    $result.mode -ne $mode) { throw "Invalid observations ($file)." }
                $row = [pscustomobject]@{
                    Run = $repeat
                    Members = $members
                    MaxBatchSize = $batch
                    Variant = $variant
                    Seconds = [Math]::Round($result.wall, 3)
                    Steps = $Steps
                    Calls = $result.calls
                    Captured = $result.Captured
                    Applied = $result.applied
                    Expired = $result.expired
                    Pending = $result.pending
                    ExpiredPct = [Math]::Round(100 * $result.expired / ($result.applied + $result.expired), 3)
                    Claims = $result.Claims
                    Conflicts = $result.Conflicts
                    P95LatencyMs = Get-Percentile95 $result.Ages
                    P95LatencySteps = Get-Percentile95 $result.StepsToApply
                    P95TickUs = Get-Percentile95 $result.TickUs
                    MeanTickUs = [Math]::Round(($result.TickUs | Measure-Object -Average).Average, 4)
                }
                $row | Export-Csv -LiteralPath "$dir/summary.csv" -Append
                Write-Output "$repeat $members/$batch $variant applied=$($row.Applied) expired=$($row.Expired) conflicts=$($row.Conflicts) p95=$($row.P95LatencyMs)ms tick=$($row.P95TickUs)us"
            }
        }
    }
}
Write-Output "Saved $dir"
