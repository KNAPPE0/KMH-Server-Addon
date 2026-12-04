# Colony Nexus server setup for Windows: downloads the server package, checks it against the checksum pinned
# below, and hands it to the setup wizard, which creates a new server or backs up and updates an existing one.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File colony-nexus-setup.ps1 [-Path <folder>] [-Package <zip>]
param(
    [string]$Path = (Join-Path $HOME 'ColonyNexusServer'),
    [string]$Package,
    [string]$Answers,
    [string]$RwtZip,
    [switch]$Unattended,
    [switch]$Help
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Version       = '__VERSION__'
$PackageName   = "KMH-ColonyNexus-ServerAddon-v$Version-win-x64-selfcontained.zip"
$PackageUrl    = "__BASE_URL__/v$Version/$PackageName"
$PackageSha256 = '__SHA256_WIN__'

function Write-Step([string]$Text) { Write-Host "[setup] $Text" }

function Stop-Setup([string]$Text) {
    Write-Host ""
    Write-Host "[setup] $Text" -ForegroundColor Red
    Write-Host "[setup] Nothing in your server folder was deleted."
    exit 1
}

# Relative paths resolve against the PowerShell location, not the process folder .NET would use.
function Resolve-Full([string]$P) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($P) }

if ($Help) {
    Write-Host "Usage: colony-nexus-setup.ps1 [-Path <server folder>] [-Package <downloaded zip>] [-Answers <file>] [-RwtZip <zip>] [-Unattended]"
    Write-Host "  -Path        where the server lives (default: $(Join-Path $HOME 'ColonyNexusServer'))"
    Write-Host "  -Package     use a $PackageName you already downloaded (it must match the pinned checksum)"
    Write-Host "  -Answers     a JSON file with the wizard's answers (setup-answers.example.json in the package)"
    Write-Host "  -RwtZip      a RimWorld Together server zip you already downloaded (the wizard checks it)"
    Write-Host "  -Unattended  take the default for every question the answers file leaves out"
    exit 0
}

Write-Host ""
Write-Host "Colony Nexus $Version server setup"
Write-Host ""

if ($PSVersionTable.PSEdition -eq 'Core' -and -not $IsWindows) { Stop-Setup "This script is for Windows. On Linux use colony-nexus-setup.sh." }
$arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
if ($arch -ne 'AMD64') { Stop-Setup "This computer is $arch. This setup supports 64-bit Intel/AMD (x64) computers, the only ones it is tested on. On other hardware, set up by hand: see 'Manual setup' in SETUP.txt." }

$Path = Resolve-Full $Path
$wizardArgs = @()
if ($Answers) { $wizardArgs += @('--answers', (Resolve-Full $Answers)) }
if ($RwtZip) { $wizardArgs += @('--rwt-zip', (Resolve-Full $RwtZip)) }
if ($Unattended) { $wizardArgs += '--yes' }

# The wizard decides between a new server and an update; this only refuses a folder that is clearly something else.
if ((Test-Path -LiteralPath $Path) -and @(Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1).Count -gt 0) {
    $known = 'KMHServerAddon.exe', 'RTServer.exe', 'Configs', 'KMH-Data', 'KMH-Data-Backups', '.colony-nexus-setup.json'
    if (-not @($known | Where-Object { Test-Path -LiteralPath (Join-Path $Path $_) }).Count) {
        Stop-Setup "$Path is not empty and holds no server. Choose an empty or new folder with -Path, or the folder of an existing server to update it."
    }
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("colony-nexus-setup-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    # Checked and unpacked from a copy in this run's own temporary folder, so nothing can swap it in between.
    $zip = Join-Path $work $PackageName
    if ($Package) {
        $given = Resolve-Full $Package
        if (-not (Test-Path -LiteralPath $given -PathType Leaf)) { Stop-Setup "No file at $given." }
        Write-Step "using $given"
        Copy-Item -LiteralPath $given -Destination $zip
    }
    else {
        Write-Step "downloading $PackageName (about 45 MB) from $PackageUrl"
        try {
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
            Invoke-WebRequest -UseBasicParsing -Uri $PackageUrl -OutFile "$zip.part"
        }
        catch { Stop-Setup "The download failed: $($_.Exception.Message). Check the internet connection and run this again." }
        Move-Item -LiteralPath "$zip.part" -Destination $zip
    }

    $got = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($got -ne $PackageSha256) {
        Remove-Item -LiteralPath $zip -Force
        Stop-Setup "The package does not match the checksum published with Colony Nexus $Version (got $got). It was not unpacked."
    }
    Write-Step "checksum verified ($got)"

    # The wizard runs from a staging copy inside the server folder, so it can replace the server's own files.
    $staging = Join-Path $Path "KMH-Data-Backups\.setup\staging-v$Version"
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $staging | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $staging)
    # The wizard checks the package against the same pinned checksum itself before it changes anything.
    & (Join-Path $staging 'KMHServerAddon.exe') setup install --dir $Path --package $zip --sha256 $PackageSha256 @wizardArgs
    $code = $LASTEXITCODE
    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    exit $code
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
