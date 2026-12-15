param([Parameter(Mandatory)] [string] $Directory)

$ErrorActionPreference = 'Stop'
$dir = (Resolve-Path -LiteralPath $Directory).Path
$rows = @(Import-Csv -LiteralPath "$dir/summary.csv")
if (!$rows.Count) { throw 'No completed measurements.' }
$runs = @($rows.Run | Sort-Object -Unique)
$variants = @($rows.Variant | Sort-Object -Unique)
$dimensions = @($rows | Group-Object Members, MaxBatchSize, Variant)
if ($dimensions.Count -ne 4 * $variants.Length) { throw 'Incomplete member and batch combinations.' }

function Get-PooledP95([double[]] $Values) {
    [array]::Sort($Values)
    [Math]::Round($Values[[int][Math]::Ceiling(.95 * $Values.Length) - 1], 4)
}

foreach ($dimension in $dimensions) {
    $first = $dimension.Group[0]
    if ($dimension.Count -ne $runs.Length -or @($dimension.Group.Run | Sort-Object -Unique).Count -ne $runs.Length) {
        throw "Incomplete or duplicate repeats for $($dimension.Name)."
    }
    $ages = [Collections.Generic.List[double]]::new()
    $steps = [Collections.Generic.List[double]]::new()
    $ticks = [Collections.Generic.List[double]]::new()
    $captured = $expired = $pending = $claims = $conflicts = $calls = 0L
    foreach ($row in $dimension.Group) {
        $file = "$dir/$($row.Run)-$($row.Members)-$($row.MaxBatchSize)-$($row.Variant).json"
        $sample = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
        if ($sample.count -ne [int]$row.Members -or $sample.batch -ne [int]$row.MaxBatchSize -or
            $sample.frames -ne [int]$row.Steps -or $sample.TickUs.Length -ne $sample.frames -or
            $sample.Ages.Length -ne $sample.applied -or $sample.StepsToApply.Length -ne $sample.applied -or
            $sample.Captured -ne $sample.applied + $sample.expired + $sample.pending -or $sample.pending -lt 0 -or
            $sample.mode -ne $(if ($row.Variant -eq 'group') { 'group' } else { 'batch' })) {
            throw "Invalid samples in $file."
        }
        foreach ($name in 'Captured','applied','expired','pending','Claims','Conflicts','calls') {
            if ($sample.$name -ne [long]$row.$name) { throw "Counter mismatch for $name in $file." }
        }
        $ages.AddRange([double[]]$sample.Ages)
        $steps.AddRange([double[]]$sample.StepsToApply)
        $ticks.AddRange([double[]]$sample.TickUs)
        $captured += $sample.Captured
        $expired += $sample.expired
        $pending += $sample.pending
        $claims += $sample.Claims
        $conflicts += $sample.Conflicts
        $calls += $sample.calls
    }
    [pscustomobject]@{
        Members = [int]$first.Members
        MaxBatchSize = [int]$first.MaxBatchSize
        Variant = $first.Variant
        Runs = $dimension.Count
        Steps = $ticks.Count
        Calls = $calls
        Captured = $captured
        Applied = $ages.Count
        Expired = $expired
        Pending = $pending
        ExpiredPct = [Math]::Round(100 * $expired / ($expired + $ages.Count), 3)
        Claims = $claims
        Conflicts = $conflicts
        P95LatencyMs = Get-PooledP95 $ages.ToArray()
        P95LatencySteps = Get-PooledP95 $steps.ToArray()
        P95TickUs = Get-PooledP95 $ticks.ToArray()
        MeanTickUs = [Math]::Round(($ticks | Measure-Object -Average).Average, 4)
    }
}
