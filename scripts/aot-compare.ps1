#!/usr/bin/env pwsh
# aot-compare.ps1 — build Typhon.Aot.Demo two ways (JIT and Native AOT) and report the deltas.
#
# The demo asserts its own correctness, so a run that prints RESULT: PASS has verified the engine end to end
# (schema registration, MVCC, WAL, indexed/scan/spatial queries, tick DAG, durability) in that configuration.
#
#   ./scripts/aot-compare.ps1                  # 300 ticks  — warm-up-dominated regime
#   ./scripts/aot-compare.ps1 -Ticks 3000      # 3000 ticks — longer run with tiered JIT warm-up
#   ./scripts/aot-compare.ps1 -Runs 5
#
# Install the native toolchain for your host. Short runs emphasize warm-up. Compare sustained throughput with longer runs.

[CmdletBinding()]
param(
    [ValidateRange(1, 2147483647)][int]$Ticks = 300,
    [ValidateRange(1, 2147483647)][int]$Runs = 3,
    [string]$Rid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $repo 'samples/Typhon.Aot.Demo/Typhon.Aot.Demo.csproj'
$outDir = Join-Path $repo 'samples/Typhon.Aot.Demo/bin/aot-compare'
$jitDir = Join-Path $outDir 'jit'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

Write-Host '== building JIT variant ==' -ForegroundColor Cyan
# PublishAot=true stamps IsDynamicCodeSupported=false into runtimeconfig.json even for a plain build, which would
# make the "JIT" baseline run with dynamic code disabled — same JIT, but exercising the AOT branches. Force it off
# so the baseline is a genuine, unconstrained CoreCLR run.
dotnet build $proj -c $Configuration -p:PublishAot=false --output $jitDir
if ($LASTEXITCODE) { throw "JIT build failed" }

Write-Host '== publishing Native AOT variant ==' -ForegroundColor Cyan
dotnet publish $proj -c $Configuration -r $Rid -p:IlcTreatWarningsAsErrors=true -p:ILLinkTreatWarningsAsErrors=true
if ($LASTEXITCODE) { throw "Native publish failed" }
$binary = if ($Rid -like "win-*") { "Typhon.Aot.Demo.exe" } else { "Typhon.Aot.Demo" }
$aotExe = Join-Path $repo "samples/Typhon.Aot.Demo/bin/$Configuration/net11.0/$Rid/publish/$binary"
if (-not (Test-Path $aotExe)) { throw "native binary not found at $aotExe" }
Write-Host ("native binary: {0:N1} MiB" -f ((Get-Item $aotExe).Length / 1MB))

function Invoke-Variant {
    param([string]$Tag, [string[]]$Cmd, [int]$Index)
    $json = Join-Path $outDir "$Tag-$Index.json"
    $commandArgs = @($Cmd | Select-Object -Skip 1) + @('--json', $json, '--ticks', "$Ticks")
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $Cmd[0] @commandArgs | Out-Null
    $sw.Stop()
    if ($LASTEXITCODE -ne 0) { throw "$Tag run $Index failed (exit $LASTEXITCODE)" }
    $r = Get-Content $json -Raw | ConvertFrom-Json
    if ($r.mode -ne $Tag -or $r.dynamicCodeSupported -ne ($Tag -eq 'jit') -or $r.failures -ne 0 -or $r.activeMs -le 0) {
        throw "Invalid $Tag result in $json"
    }
    [pscustomobject]@{
        WallMs = $sw.Elapsed.TotalMilliseconds
        OutsideMs = $sw.Elapsed.TotalMilliseconds - $r.totalMs
        P50 = $r.tickP50Ms
        P99 = $r.tickP99Ms
        Rss = $r.peakWorkingSetMb
        Allocated = $r.allocatedBytes / 1MB
        Thr = $r.updatesPerSecond / 1e6
    }
}

function Get-Medians($samples) {
    $median = {
        param($v)
        $sorted = @($v | Sort-Object)
        $mid = $sorted.Count -shr 1
        if ($sorted.Count % 2) { $sorted[$mid] } else { ($sorted[$mid - 1] + $sorted[$mid]) / 2 }
    }
    [pscustomobject]@{
        Wall = & $median ($samples.WallMs); Startup = & $median ($samples.OutsideMs)
        Allocated = & $median ($samples.Allocated)
        P50 = & $median ($samples.P50); P99 = & $median ($samples.P99)
        Rss = & $median ($samples.Rss); Thr = & $median ($samples.Thr)
    }
}

Write-Host "== running $Runs x $Ticks ticks ==" -ForegroundColor Cyan
$commands = @{ jit = @('dotnet', (Join-Path $jitDir 'Typhon.Aot.Demo.dll')); aot = @($aotExe) }
$samples = @{ jit = @(); aot = @() }
for ($i = 0; $i -lt $Runs; $i++) {
    $order = if ($i % 2) { 'aot', 'jit' } else { 'jit', 'aot' }
    foreach ($tag in $order) {
        $samples[$tag] += Invoke-Variant $tag $commands[$tag] $i
    }
}
$jit = Get-Medians $samples.jit
$aot = Get-Medians $samples.aot

Write-Host ''
Write-Host ("{0,-28}{1,12}{2,12}{3,13}" -f 'metric', 'JIT', 'AOT', 'AOT vs JIT')
Write-Host ('-' * 65)
foreach ($m in @(
    @{ Name = 'process wall clock (ms)'; Key = 'Wall'; F = 'N1' },
    @{ Name = 'outside workload (ms)';    Key = 'Startup'; F = 'N1' },
    @{ Name = 'tick p50 (ms)';           Key = 'P50';  F = 'N3' },
    @{ Name = 'tick p99 (ms)';           Key = 'P99';  F = 'N3' },
    @{ Name = 'active (M updates/s)';    Key = 'Thr';  F = 'N1' },
    @{ Name = 'managed allocations (MiB)'; Key = 'Allocated'; F = 'N1' },
    @{ Name = 'peak working set (MiB)';   Key = 'Rss';  F = 'N1' })) {
    $j = $jit.($m.Key)
    $a = $aot.($m.Key)
    $delta = if ($j -eq 0) { 'n/a' } else { '{0:+0.0;-0.0;0.0}%' -f (($a - $j) / $j * 100) }
    Write-Host ("{0,-28}{1,12}{2,12}{3,12}" -f $m.Name, $j.ToString($m.F), $a.ToString($m.F), $delta)
}
Write-Host ''
Write-Host 'Both variants PASSED every correctness assertion (a failure would have thrown above).' -ForegroundColor Green
