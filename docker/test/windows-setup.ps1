# The Windows setup program from a release's own files, on a throwaway machine: the documents it shows are the ones
# the package ships, an unattended install succeeds, and the first start leaves everything public off and listens on
# both ports. Colony Nexus Global's address is sinkholed in the hosts file first, so nothing can reach it.
#
#   windows-setup.ps1 -Dist <folder with the release files> -Version 1.4.0 -RwtZip <Server-win-x64.zip> -Work <folder>
param([Parameter(Mandatory)][string]$Dist, [Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$RwtZip,
      [Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $Work | Out-Null
$setup = Join-Path $Dist "Colony-Nexus-Server-Setup.exe"
$package = Join-Path $Dist "KMH-ColonyNexus-ServerAddon-v$Version-win-x64-selfcontained.zip"

Add-Content -Path "$env:SystemRoot\System32\drivers\etc\hosts" -Value "127.0.0.1 global.knappe0.games"

# A window program: it writes its command-line output to --out, and Start-Process waits for it.
function Invoke-Setup([string[]]$Argv) {
    $log = Join-Path $Work ("setup-" + [guid]::NewGuid() + ".log")
    $p = Start-Process $setup -ArgumentList (@($Argv + "--out", $log) | ForEach-Object { '"' + $_ + '"' }) -PassThru -Wait -WindowStyle Hidden
    return @{ Code = $p.ExitCode; Text = $(if (Test-Path $log) { [IO.File]::ReadAllText($log) } else { "" }) }
}

Expand-Archive $package (Join-Path $Work "pkg")
$docs = @{ privacy = "PRIVACY.md"; security = "SECURITY.md"; license = "LICENSE"; notices = "THIRD-PARTY-NOTICES.txt" }
foreach ($k in $docs.Keys) {
    $r = Invoke-Setup @("--cli", "docs", "--doc", $k)
    $want = [IO.File]::ReadAllText((Join-Path $Work "pkg\$($docs[$k])")) -replace "`r`n", "`n"
    if ($r.Code -ne 0 -or ($r.Text -replace "`r`n", "`n").Trim() -ne $want.Trim()) { throw "--doc $k differs from the shipped $($docs[$k])" }
}
if ((Invoke-Setup @("--cli", "docs", "--doc", "terms")).Code -ne 2) { throw "an unknown document name was not refused" }
"PASS the documents inside the setup program are the shipped ones"

$answers = @{ rimworld = "1.7"; server = @{ name = "Colony Nexus CI"; description = ""; public = $false; telemetry = $false
              max_players = 8; password = $null; owner = "ci"; allow_all_mods = $true; game_port = 25555; api_port = 5099; local_only = $true }
              features = @{ economy = "Balanced"; global_identity = $false; discord = $false }; media = @{ install = $false } }
[IO.File]::WriteAllText((Join-Path $Work "answers.json"), ($answers | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding $false))
$dir = Join-Path $Work "server"
$r = Invoke-Setup @("--cli", "install", "--dir", $dir, "--package", $package, "--rwt-zip", $RwtZip, "--answers", (Join-Path $Work "answers.json"))
$r.Text -split "`n" | Select-Object -Last 40
# 3: installed, but the final check reported warnings, which the output above lists.
if ($r.Code -notin 0, 3) { throw "setup exited $($r.Code)" }
"PASS unattended install (exit $($r.Code))"

$p = Start-Process (Join-Path $dir "KMHServerAddon.exe") -WorkingDirectory $dir -PassThru -RedirectStandardOutput "$dir\first-start.log" -RedirectStandardError "$dir\first-start.err"
$deadline = (Get-Date).AddMinutes(5)
function Test-Listening { [bool](Select-String -Path "$dir\first-start.log" -Pattern "Listening for users" -Quiet -ErrorAction SilentlyContinue) }
while (-not ((Test-Path "$dir\KMH-Data\status.json") -and (Test-Listening)) -and (Get-Date) -lt $deadline -and -not $p.HasExited) { Start-Sleep 2 }
$problems = @()
if (-not (Test-Path "$dir\KMH-Data\status.json")) { $problems += "no status.json" }
if (-not (Test-Listening)) { $problems += "RimWorld Together never listened" }
$g = Get-Content "$dir\KMH-Data\Config\Global.json" -Raw | ConvertFrom-Json
if ($g.Enabled -or $g.BackendIdentity) { $problems += "Colony Nexus Global is on" }
$s = Get-Content "$dir\Configs\ServerConfig.json" -Raw | ConvertFrom-Json
if ($s.EnableServerBrowser -or $s.EnableServerTelemetry) { $problems += "public listing or telemetry is on" }
foreach ($port in 25555, 5099) { if (-not (Test-NetConnection 127.0.0.1 -Port $port -InformationLevel Quiet)) { $problems += "port $port closed" } }
if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
if ($problems) { Get-Content "$dir\first-start.log" -Tail 80; throw ($problems -join "; ") }
"PASS first start: Global, listing and telemetry off, both ports open"
