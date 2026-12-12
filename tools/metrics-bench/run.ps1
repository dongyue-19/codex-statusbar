[CmdletBinding()]
param(
    [ValidateSet('Both','Current','Report')]
    [string]$Mode = 'Current',
    [ValidateRange(1,10)]
    [int]$Rounds = 3,
    [string]$BaselineDll = '.\obj\metrics-baseline\CodexStatusbar.dll'
)
$ErrorActionPreference = 'Stop'
function Get-RunMedian([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    ($sorted[[math]::Floor(($sorted.Count - 1) / 2)] + $sorted[[math]::Floor($sorted.Count / 2)]) / 2
}
function Show-MetricReport([string]$Label) {
    $rows = foreach ($i in 1..$Rounds) {
        Get-Content -LiteralPath ".\obj\metrics-bench\$Label-$i.txt" -Encoding utf8 | ConvertFrom-Json
    }
    $version = @($rows | Where-Object version | Select-Object -ExpandProperty version -Unique)
    if ($version.Count -ne 1) { throw "Mixed or missing indicator build in $Label" }
    Write-Output "build $version"
    foreach ($case in 'idle','append','single','burst') {
        $set = @($rows | Where-Object mode -eq $case)
        if ($set.Count -ne $Rounds) { throw "Missing $case result for $Label" }
        if ($case -in @('idle','append')) {
            Write-Output ("{0} x{1} / CPU ms {2}, reader allocated B/check {3}, reader cycles/check {4}" -f
                $case,$set[0].count,(Get-RunMedian $set.cpu_ms),(Get-RunMedian $set.reader_bytes_per_poll),(Get-RunMedian $set.reader_cycles_per_poll))
        } else {
            $times = @($set | ForEach-Object { $_.raw_ms } | Sort-Object)
            $total = ($set.writes | Measure-Object -Sum).Sum
            Write-Output ("{0} / observed {1} of {2}, p50 {3:F3} ms, p95 {4:F3} ms, max {5:F3} ms" -f
                $case,$times.Count,$total,(Get-RunMedian $times),$times[[math]::Ceiling(0.95*$times.Count)-1],$times[-1])
        }
    }
}
Push-Location -LiteralPath (Join-Path $PSScriptRoot '..\..')
try {
    if ($Mode -ne 'Report') {
        $sdk = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        if ($Mode -eq 'Both' -and !(Test-Path -LiteralPath $BaselineDll -PathType Leaf)) {
            throw 'Supply a previous managed build with -BaselineDll, or use -Mode Current.'
        }
        & $sdk build .\src\CodexStatusbar\CodexStatusbar.csproj -c Release -r win-x64 --self-contained true --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw 'Statusbar build failed' }
        & $sdk build .\tools\metrics-bench\MetricsBench.csproj -c Release --artifacts-path .\obj\metrics-bench --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw 'Benchmark build failed' }
        $bench = '.\obj\metrics-bench\bin\MetricsBench\release\MetricsBench.dll'
        $targets = [ordered]@{orig=$BaselineDll;final='.\src\CodexStatusbar\bin\Release\net10.0-windows\win-x64\CodexStatusbar.dll'}
        foreach ($key in $targets.Keys) {
            if ($key -eq 'orig' -and $Mode -eq 'Current') { continue }
            $dll = $targets[$key]
            Get-FileHash -LiteralPath $dll | Select-Object -ExpandProperty Hash
            foreach ($i in 1..$Rounds) {
                $result = & $sdk $bench $dll
                if ($LASTEXITCODE -ne 0) { throw "$key trial $i failed" }
                $result | Set-Content -Encoding utf8 -LiteralPath ".\obj\metrics-bench\$key-$i.txt"
            }
        }
    }
    if ($Mode -eq 'Both' -or ($Mode -eq 'Report' -and (Test-Path -LiteralPath '.\obj\metrics-bench\orig-1.txt'))) {
        Show-MetricReport 'orig'
    }
    Show-MetricReport 'final'
} finally {
    Pop-Location
}
