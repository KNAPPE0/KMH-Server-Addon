# Drives the real config migration over real schema-3 KMH-Data trees, one process per case.
# One process each: the migration uses process-wide state, and "the next boot rolls it back" needs a real next process.
# Usage: .\tools\migration-harness.ps1 [-Flavor Old|New|RT] [-RwtServer <RWT server build folder>] [-Configuration Debug]
param(
    [ValidateSet("Old", "New", "RT")]
    [string]$Flavor = "RT",
    [string]$RwtServer = "",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot

. (Join-Path $PSScriptRoot "kmh-addon-probe.ps1")
$p = Get-KmhAddonProbe -Repo $repo -Flavor $Flavor -RwtServer $RwtServer -Configuration $Configuration -Name "migrate"
$target = $p.Target; $probe = $p.Probe

$harness = Join-Path $PSScriptRoot "migration-harness"

# Built once: `dotnet run` per case would rebuild and dominate the run. Its errors are shown, never swallowed.
$build = dotnet build (Join-Path $harness "harness.csproj") -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { $build | ForEach-Object { Write-Host $_ }; Write-Host "  harness build failed" -ForegroundColor Red; exit 4 }
$exe = Join-Path $harness "bin\Release\net10.0\migrate.dll"

$cases = @("happy", "backup-fail", "verify-fail", "journal-fail",
           "config-write-fail", "config-read-fail", "schema-fail", "crash-journal", "schema5-minutes")

$pass = 0; $fail = 0; $bad = @()
# Set and cleared around the cases only, so a run from an interactive shell leaves neither the flag nor the staging folder.
$env:KMH_SELFTEST = "1"
try {
    foreach ($case in $cases) {
        $out = & dotnet $exe $target $case @probe
        $out | ForEach-Object { Write-Host $_ }
        $summary = $out | Where-Object { $_ -match '^checks:' } | Select-Object -Last 1
        if (-not $summary -or $summary -notmatch 'checks:\s*(\d+) pass,\s*(\d+) fail') {
            Write-Host "  case '$case' did not report a summary" -ForegroundColor Red
            $bad += $case; continue
        }
        $pass += [int]$Matches[1]; $fail += [int]$Matches[2]
        if ([int]$Matches[2] -gt 0) { $bad += $case }
        Write-Host ""
    }
}
finally {
    Remove-Item Env:KMH_SELFTEST -ErrorAction SilentlyContinue
    try { Remove-Item -LiteralPath $p.Staged -Recurse -Force -ErrorAction SilentlyContinue } catch { }
}

Write-Host "=== migration harness ===" -ForegroundColor Cyan
Write-Host "cases: $($cases.Count) run   |   checks: $pass pass, $fail fail"

# A case that silently stopped asserting would otherwise read as green.
if ($pass -lt 56) {
    Write-Host "  gate: expected at least 56 checks; got $pass. A case stopped asserting." -ForegroundColor Red
    exit 5
}
if ($bad.Count -gt 0) {
    Write-Host "  FAILED: $($bad -join ', ')" -ForegroundColor Red
    exit 1
}
Write-Host "  RESULT: ALL PASS" -ForegroundColor Green
exit 0
