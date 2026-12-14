# Dot-sourced by server-selftest.ps1 and migration-harness.ps1: the flavour's addon build, its RWT server, the probe path.
function Get-KmhAddonProbe {
    param([string]$Repo, [string]$Flavor, [string]$RwtServer, [string]$Configuration, [string]$Name)

    switch ($Flavor) {
        "Old" { $target = Join-Path $Repo "Source\bin\$Configuration\net10.0\KMHServerAddon.dll"
                $defaultRwt = 'rwt-26.5.24.1\Source\Server\bin\Debug\net8.0' }
        "New" { $target = Join-Path $Repo "Source\bin\payload\KMHAddon.RTShared.dll"
                $defaultRwt = 'rwt-26.6.9.1\Server' }
        "RT"  { $target = Join-Path $Repo "Source\bin\payload\KMHAddon.RTServer.dll"
                $defaultRwt = 'rwt-RTServer\Server' }
    }

    if (-not (Test-Path $target)) {
        Write-Host "  addon assembly not built: $target" -ForegroundColor Yellow
        Write-Host "  build it first: dotnet build Source\KMHServerAddon.csproj -c $Configuration -p:RwtFlavor=$Flavor"
        exit 1
    }

    # A source edit after the build would run the old payload and report the new code green.
    $newest = Get-ChildItem (Join-Path $Repo "Source") -Recurse -Filter *.cs -File |
              Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($newest -and $newest.LastWriteTime -gt (Get-Item $target).LastWriteTime) {
        Write-Host "  stale build: $($newest.FullName.Substring($Repo.Length + 1)) is newer than $(Split-Path -Leaf $target) - rebuild flavour $Flavor first." -ForegroundColor Red
        exit 6
    }

    if (-not $RwtServer) { $RwtServer = Join-Path (Split-Path -Parent $Repo) $defaultRwt }
    $marker = if ($Flavor -eq "Old") { "GameServer.dll" } else { "RTShared.dll" }
    if (-not (Test-Path (Join-Path $RwtServer $marker))) {
        # Fatal, not a warning: without these the RWT-backed checks throw or vanish and the run still summarises green.
        Write-Host "  RWT server build for flavour ${Flavor} not found ($marker missing in '$RwtServer')." -ForegroundColor Red
        Write-Host "  Pass -RwtServer <folder>. Refusing to run against a missing server."
        exit 3
    }

    # Staged, not probed in place: RWT's repacked Newtonsoft.Json fails the strong-name check and takes the run down.
    # Unique per run: a previous run that died holding these files would otherwise block every later one.
    $staged = Join-Path ([IO.Path]::GetTempPath()) ("kmh-rwt-$Name-probe-" + $Flavor + "-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $staged | Out-Null
    Get-ChildItem -Path $RwtServer -Filter "*.dll" |
        Where-Object { $_.Name -ne "Newtonsoft.Json.dll" } |
        ForEach-Object { Copy-Item $_.FullName -Destination $staged -Force }

    $probe = @($staged)
    foreach ($d in @(
        (Join-Path $Repo "Source\bin\payload"),
        (Join-Path $Repo "Source\bin\$Configuration\net10.0"),
        (Join-Path $Repo "Source\KMH.Sdk.Server\bin\$Configuration\net8.0"))) {
        if (Test-Path $d) { $probe += $d }
    }
    # A clean release build leaves no loose dependencies, and a bare RWT runtime brings none.
    if ($env:KMH_EXTRA_PROBE -and (Test-Path $env:KMH_EXTRA_PROBE)) { $probe += $env:KMH_EXTRA_PROBE }

    $nugetJson = Join-Path $env:USERPROFILE ".nuget\packages\newtonsoft.json"
    $nj = Get-ChildItem -Path $nugetJson -Recurse -Filter "Newtonsoft.Json.dll" -File -ErrorAction SilentlyContinue |
          Where-Object { $_.FullName -match '\\lib\\net(standard2\.0|6\.0|8\.0)\\' } |
          Sort-Object FullName -Descending | Select-Object -First 1
    if ($nj) { $probe += $nj.Directory.FullName }
    else { Write-Host "  warn: no official Newtonsoft.Json.dll found in the NuGet cache" -ForegroundColor Yellow }

    return @{ Target = $target; Staged = $staged; Probe = $probe }
}
