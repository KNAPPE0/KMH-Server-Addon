# Builds Colony-Nexus-Server-Setup.exe for one release, pinned to that release's win-x64 self-contained zip (download
# address and SHA-256), and puts it beside the zips. Runs after New-SetupBootstrap.ps1 in release-all.ps1.
# Usage: .\New-SetupInstaller.ps1 [-ReleaseDir Releases] [-Version 1.4.1] [-BaseUrl https://.../releases/download]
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
if ($Tag -cnotmatch "^v$([regex]::Escape($Version))(-rel[0-9]+)?$") { throw "Release tag '$Tag' is not v$Version or v$Version-rel<n>." }
if ($BaseUrl -notmatch '^https://') { throw "The download address must be https: $BaseUrl" }

$name = "KMH-ColonyNexus-ServerAddon-v$Version-win-x64-selfcontained.zip"
$zip = Join-Path $ReleaseDir $name
if (-not (Test-Path $zip)) { throw "Missing $zip - build the release first." }
$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
$url = "$($BaseUrl.TrimEnd('/'))/$Tag/$name"

$proj = Join-Path $PSScriptRoot "Installer\ColonyNexusSetup.csproj"
$out = Join-Path $PSScriptRoot "Installer\bin\Release"
& dotnet build $proj -c Release -nologo -v q "-p:CnVersion=$Version" "-p:CnPackageUrl=$url" "-p:CnPackageSha256=$sha" "-p:Version=$Version" | Out-Host
if ($LASTEXITCODE -ne 0) { throw "The setup build failed." }
$exe = Join-Path $ReleaseDir "Colony-Nexus-Server-Setup.exe"
Copy-Item (Join-Path $out "Colony-Nexus-Server-Setup.exe") $exe -Force

# The pins are read back from the built file, so a stale build cannot slip through.
$bytes = [System.IO.File]::ReadAllBytes($exe)
$text = [System.Text.Encoding]::Unicode.GetString($bytes) + [System.Text.Encoding]::UTF8.GetString($bytes)
if (-not $text.Contains($sha)) { throw "The built setup does not carry the package checksum $sha." }
if (-not $text.Contains($url)) { throw "The built setup does not download from $url." }
$setupSha = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "[setup] Colony-Nexus-Server-Setup.exe  $setupSha  ($([math]::Round((Get-Item $exe).Length / 1KB)) KB, pinned to $name $($sha.Substring(0, 16))...)"
