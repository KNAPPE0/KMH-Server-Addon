# Runs the KMH server self-test suites OUTSIDE a real RWT server.
# Old loads the shipping launcher; New and RT load the embedded payloads.
# Usage: .\tools\server-selftest.ps1 [-Flavor Old|New|RT] [-RwtServer <matching RWT server build folder>] [-Configuration Debug]
param(
    [ValidateSet("Old", "New", "RT")]
    [string]$Flavor = "RT",
    [string]$RwtServer = "",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [int]$MinSuites = 135,
    [int]$MinChecks = 2527,
    # Checks (as "Suite: name") that may stay skipped: opt-in checks needing local data, named by the caller.
    [string[]]$AllowSkip = @()
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot

. (Join-Path $PSScriptRoot "kmh-addon-probe.ps1")
$p = Get-KmhAddonProbe -Repo $repo -Flavor $Flavor -RwtServer $RwtServer -Configuration $Configuration -Name "server"
$target = $p.Target; $probe = $p.Probe

$runner = Join-Path $PSScriptRoot "selftest-runner"
# Fails closed if anything under test tries to publish to the real directory - see KmhGlobalSafety.
$env:KMH_SELFTEST = "1"
$output = & dotnet run --project (Join-Path $runner "runner.csproj") -c Release -- $target @probe
$code = $LASTEXITCODE
Remove-Item Env:KMH_SELFTEST -ErrorAction SilentlyContinue
try { Remove-Item -LiteralPath $p.Staged -Recurse -Force -ErrorAction SilentlyContinue } catch { }
$output | ForEach-Object { Write-Host $_ }

# A green summary must not be able to mean "the RWT-backed suites did not run", nor that a check skipped.
$summary = $output | Where-Object { $_ -match '^suites:' } | Select-Object -Last 1
if (-not $summary) { Write-Host "  no suite summary - the run did not complete" -ForegroundColor Red; exit 4 }
if ($summary -notmatch 'suites:\s*(\d+) run,\s*(\d+) skipped\s*\|\s*checks:\s*(\d+) pass,\s*(\d+) fail,\s*(\d+) skipped') {
    Write-Host "  could not read the suite summary: $summary" -ForegroundColor Red; exit 4
}
$suites = [int]$Matches[1]; $skipped = [int]$Matches[2] + [int]$Matches[5]; $checks = [int]$Matches[3]
$named = @($output | Where-Object { $_ -match '^\s+SKIP\s\s' } | ForEach-Object { ($_ -replace '^\s+SKIP\s\s', '').Trim() })
$skipped -= @($named | Where-Object { $n = $_; @($AllowSkip | Where-Object { $_ -and $n.StartsWith($_, [StringComparison]::Ordinal) }).Count -gt 0 }).Count

if ($suites -lt $MinSuites -or $checks -lt $MinChecks -or $skipped -gt 0) {
    Write-Host ("  gate: expected at least $MinSuites suite(s) and $MinChecks check(s) with none skipped; " +
                "got $suites suite(s), $checks check(s), $skipped skipped.") -ForegroundColor Red
    Write-Host "  That usually means a probe path is missing, not that the code shrank."
    exit 5
}

exit $code
