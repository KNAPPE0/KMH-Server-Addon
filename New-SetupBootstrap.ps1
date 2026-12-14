# Writes colony-nexus-setup.ps1/.sh for one release, pinned to that release's x64 self-contained zips, and prints
# the one-line install commands with the scripts' own checksums.
# Usage: .\New-SetupBootstrap.ps1 [-ReleaseDir Releases] [-Version 1.4.1] [-BaseUrl https://.../releases/download]
param(
    [string]$ReleaseDir = (Join-Path $PSScriptRoot "Releases"),
    [string]$Version,
    [string]$BaseUrl = "https://github.com/KNAPPE0/KMH-Server-Addon/releases/download",
    [string]$Tag
)

$ErrorActionPreference = "Stop"

$csproj = Join-Path $PSScriptRoot "Source\KMHServerAddon.csproj"
if (-not $Version) {
    $m = Select-String -Path $csproj -Pattern "<Version>([^<]+)</Version>" -List
    if (-not $m) { throw "No <Version> in KMHServerAddon.csproj; pass -Version." }
    $Version = $m.Matches[0].Groups[1].Value
}
if (-not $Tag) {
    $t = Select-String -Path $csproj -Pattern "<ReleaseTag>([^<]+)</ReleaseTag>" -List
    $Tag = if ($t) { $t.Matches[0].Groups[1].Value } else { "v$Version" }
}
# Only this version's own release: a later build of it lives under v<version>-rel<n>, and the scripts must fetch from there.
if ($Tag -cnotmatch "^v$([regex]::Escape($Version))(-rel[0-9]+)?$") { throw "Release tag '$Tag' is not v$Version or v$Version-rel<n>." }
if ($BaseUrl -notmatch '^https://') { throw "The download address must be https: $BaseUrl" }

function Get-ZipSha256([string]$Rid) {
    $zip = Join-Path $ReleaseDir "KMH-ColonyNexus-ServerAddon-v$Version-$Rid-selfcontained.zip"
    if (-not (Test-Path $zip)) { throw "Missing $zip - build the release first." }
    return (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Write-Bootstrap([string]$Name, [string]$Sha, [string]$Token, [string]$NewLine) {
    $text = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot "Templates\setup\$Name")) -replace "`r`n", "`n"
    $text = $text.Replace("__VERSION__", $Version).Replace("__BASE_URL__", $BaseUrl.TrimEnd('/')).Replace("__TAG__", $Tag).Replace($Token, $Sha)
    if ($text -match '__[A-Z0-9_]+__') { throw "$Name still has a placeholder ($($Matches[0]))." }
    $out = Join-Path $ReleaseDir $Name
    [System.IO.File]::WriteAllText($out, $text.Replace("`n", $NewLine), (New-Object System.Text.UTF8Encoding $false))
    return (Get-FileHash $out -Algorithm SHA256).Hash.ToLowerInvariant()
}

$winSha = Write-Bootstrap "colony-nexus-setup.ps1" (Get-ZipSha256 "win-x64") "__SHA256_WIN__" "`r`n"
$linuxSha = Write-Bootstrap "colony-nexus-setup.sh" (Get-ZipSha256 "linux-x64") "__SHA256_LINUX__" "`n"
$base = "$($BaseUrl.TrimEnd('/'))/$Tag"

Write-Host "[setup] colony-nexus-setup.ps1  $winSha"
Write-Host "[setup] colony-nexus-setup.sh   $linuxSha"
Write-Host ""
Write-Host "Windows (PowerShell):"
Write-Host "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; `$f = `"`$env:TEMP\colony-nexus-setup.ps1`"; Invoke-WebRequest -UseBasicParsing $base/colony-nexus-setup.ps1 -OutFile `$f; if ((Get-FileHash `$f -Algorithm SHA256).Hash -ne '$winSha') { Remove-Item `$f; throw 'colony-nexus-setup.ps1 does not match the published checksum' }; powershell -NoProfile -ExecutionPolicy Bypass -File `$f"
Write-Host ""
Write-Host "Linux (bash):"
Write-Host "curl -fLO $base/colony-nexus-setup.sh && echo '$linuxSha  colony-nexus-setup.sh' | sha256sum -c - && bash colony-nexus-setup.sh"
