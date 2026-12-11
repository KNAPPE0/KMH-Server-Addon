# Release gate: every admission hook that keeps an unsigned login from acting must stop the server when RWT lacks it, in
# each package's launcher and both payloads it embeds. Throws unless all twelve packages pass.
# Usage: .\tools\Test-AdmissionHooks.ps1 [-ReleaseDir <folder>] [-Version <x.y.z.w>]
param(
    [string]$ReleaseDir = (Join-Path (Split-Path $PSScriptRoot -Parent) "Releases"),
    [string]$Version
)
$ErrorActionPreference = "Stop"
if (-not $Version) {
    $csproj = Join-Path (Split-Path $PSScriptRoot -Parent) "Source\KMHServerAddon.csproj"
    $Version = (Select-String -Path $csproj -Pattern "<Version>([^<]+)</Version>" -List).Matches[0].Groups[1].Value
}
$project = Join-Path $PSScriptRoot "admission-il-check\admission-il-check.csproj"
& dotnet build $project -c Release -v q -nologo | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE -ne 0) { throw "admission-il-check did not build." }
$tool = Join-Path $PSScriptRoot "admission-il-check\bin\Release\net10.0\admission-il-check.exe"
$rids = @('win-x64', 'win-x86', 'win-arm64', 'linux-x64', 'linux-arm', 'linux-arm64')
$zips = @(foreach ($r in $rids) { foreach ($s in @('', '-selfcontained')) { Join-Path $ReleaseDir "KMH-ColonyNexus-ServerAddon-v$Version-$r$s.zip" } })
$missing = @($zips | Where-Object { -not (Test-Path $_) })
if ($missing.Count -gt 0) { throw "Admission check: missing package(s): $(($missing | ForEach-Object { Split-Path $_ -Leaf }) -join ', ')" }
$out = @(& $tool @zips)
$code = $LASTEXITCODE
$out | ForEach-Object { Write-Host $_ }
if ($code -ne 0 -or $out[-1] -ne "IL REQUIRE PASS") { throw "Admission hooks are not all required in the packaged add-on (exit $code). Do not publish." }
Write-Host "[release] Admission hooks required in all $($zips.Count) packages (launcher and both payloads)." -ForegroundColor Green
